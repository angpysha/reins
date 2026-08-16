module Agentic.Tool.Apply

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.PipelineHome

let private coreAgents =
    [ "coordinator"
      "ba-analyst"
      "architect"
      "team-lead"
      "developer"
      "tester"
      "security-reviewer"
      "devops"
      "tech-writer"
      "stack-selector" ]

let private alwaysSkills =
    [ "sdlc-orchestrator"
      "checkpoint"
      "code-search"
      "codesearch-install"
      "spec-kit"
      "branch-format"
      "tasks-beads"
      "spec-kit-packages"
      "design-context"
      "grill-with-docs"
      "grilling"
      "domain-modeling"
      "grill-me"
      "editorconfig-install"
      "project-intake"
      "openapi-contract"
      "graphql-contract"
      "grpc-contract"
      "api-local-test"
      "azure-devops-cli" ]

let private handAddedMarker = OverlayPreserve.handAddedMarker

let private isHandAddedSkill (skillDir: string) =
    File.Exists(Path.Combine(skillDir, handAddedMarker))

/// Package-owned = alwaysSkills ∪ pack skill directory names under applied packs.
let packageOwnedSkillNames (pipelineHome: string) (packNames: string list) =
    let owned = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    for s in alwaysSkills do
        owned.Add(s) |> ignore
    for packName in packNames do
        let skillsDir = Path.Combine(pipelineHome, "packs", packName, "skills")
        if Directory.Exists(skillsDir) then
            for d in Directory.GetDirectories(skillsDir) do
                owned.Add(Path.GetFileName(d)) |> ignore
    owned

/// Copy skill with preserve rules. Returns Some conflict only when discard/--force path still blocks.
let private tryCopyOwnedSkill
    (force: bool)
    (owned: System.Collections.Generic.HashSet<string>)
    (decision: OverlayPreserve.PreserveDecision)
    (artifacts: OverlayPreserve.UserArtifact list)
    (src: string)
    (dst: string)
    (skillName: string)
    =
    if not (Directory.Exists(src)) then
        None
    elif not (owned.Contains(skillName)) then
        // Not package-owned — never overwrite/delete hand-added trees
        None
    elif OverlayPreserve.shouldSkipCatalogWrite decision artifacts OverlayPreserve.Skill skillName force then
        None
    elif Directory.Exists(dst) && isHandAddedSkill dst && not force
         && decision.Mode = OverlayPreserve.Discard then
        // Discard without --force still respects .hand-added lock (legacy)
        Some $"skill conflict: '{skillName}' is marked .hand-added at {dst} (use --force to overwrite from catalog {src})"
    else
        recCopyDirectory src dst
        None

let private readJsonObject path =
    if File.Exists(path) then
        let json = File.ReadAllText(path)
        JsonDocument.Parse(json).RootElement
    else
        raise (FileNotFoundException($"File not found: {path}"))

let private getEnabledAgents (recRoot: JsonElement) =
    let agents = ResizeArray<string>()
    if recRoot.TryGetProperty("agents") |> fst then
        for item in recRoot.GetProperty("agents").EnumerateArray() do
            let name = item.GetProperty("name").GetString()
            let enabled =
                if item.TryGetProperty("enabled") |> fst then
                    item.GetProperty("enabled").GetBoolean()
                else
                    true
            if enabled && not (String.IsNullOrWhiteSpace(name)) then
                agents.Add(name)
    agents |> Seq.toList

let private getPackNames (recRoot: JsonElement) =
    let packs = ResizeArray<string>()
    if recRoot.TryGetProperty("packs") |> fst then
        for item in recRoot.GetProperty("packs").EnumerateArray() do
            let name = item.GetProperty("name").GetString()
            if not (String.IsNullOrWhiteSpace(name)) then packs.Add(name)
    packs |> Seq.toList

let private getPackFeatures (recRoot: JsonElement) (packName: string) =
    if recRoot.TryGetProperty("packs") |> fst then
        recRoot.GetProperty("packs").EnumerateArray()
        |> Seq.tryFind (fun item -> item.GetProperty("name").GetString() = packName)
        |> Option.bind (fun item ->
            if item.TryGetProperty("features") |> fst then
                Some(
                    item.GetProperty("features").EnumerateArray()
                    |> Seq.choose (fun f -> f.GetString() |> Option.ofObj)
                    |> Seq.toList
                )
            else
                None)
        |> Option.defaultValue []
    else
        []

let private appendOverlay (agentPath: string) (packName: string) (overlayPath: string) =
    if File.Exists(overlayPath) then
        let overlay = File.ReadAllText(overlayPath)
        let heading = $"{Environment.NewLine}{Environment.NewLine}## {packName} overlay{Environment.NewLine}{Environment.NewLine}"
        let marker = $"## {packName} overlay"
        let existing = if File.Exists(agentPath) then File.ReadAllText(agentPath) else ""
        if existing.Contains(marker) then
            ()
        else
            File.AppendAllText(agentPath, heading + overlay)

let private applyPack
    (target: string)
    (pipelineHome: string)
    (packName: string)
    (features: string list)
    (force: bool)
    (owned: System.Collections.Generic.HashSet<string>)
    (decision: OverlayPreserve.PreserveDecision)
    (artifacts: OverlayPreserve.UserArtifact list)
    (conflicts: ResizeArray<string>)
    =
    let packDir = Path.Combine(pipelineHome, "packs", packName)
    if not (Directory.Exists(packDir)) then
        ()
    else
        let rulesDir = Path.Combine(packDir, "rules")
        if Directory.Exists(rulesDir) then
            OverlayPreserve.copyRulesMerging
                rulesDir
                (Path.Combine(target, ".agents", "rules"))
                decision
                artifacts
                force

        let skillsDir = Path.Combine(packDir, "skills")
        if Directory.Exists(skillsDir) then
            for skillSrc in Directory.GetDirectories(skillsDir) do
                let skillName = Path.GetFileName(skillSrc)
                let skillDst = Path.Combine(target, ".agents", "skills", skillName)
                match tryCopyOwnedSkill force owned decision artifacts skillSrc skillDst skillName with
                | Some msg -> conflicts.Add(msg)
                | None -> ()

        let packJsonPath = Path.Combine(packDir, "pack.json")
        if File.Exists(packJsonPath) then
            let pack = readJsonObject packJsonPath
            if pack.TryGetProperty("agent_overlays") |> fst then
                for overlayAgent in pack.GetProperty("agent_overlays").EnumerateArray() do
                    let agentName = overlayAgent.GetString()
                    let overlayFile = Path.Combine(packDir, "agents", $"{agentName}.overlay.md")
                    let agentFile = Path.Combine(target, ".agents", "agents", $"{agentName}.md")
                    appendOverlay agentFile packName overlayFile

            if pack.TryGetProperty("optional_features") |> fst then
                let optional = pack.GetProperty("optional_features")
                for feature in features do
                    if optional.TryGetProperty(feature) |> fst then
                        let feat = optional.GetProperty(feature)
                        if feat.TryGetProperty("rules") |> fst then
                            for rule in feat.GetProperty("rules").EnumerateArray() do
                                let ruleName = rule.GetString()
                                let ruleFile = Path.Combine(rulesDir, $"{ruleName}.mdc")
                                let ruleDstName = $"{ruleName}.mdc"
                                if
                                    not (
                                        OverlayPreserve.shouldSkipCatalogWrite
                                            decision
                                            artifacts
                                            OverlayPreserve.Rule
                                            ruleDstName
                                            force
                                    )
                                then
                                    copyFileIfExists ruleFile (Path.Combine(target, ".agents", "rules", ruleDstName))
                        if feat.TryGetProperty("skills") |> fst then
                            for skill in feat.GetProperty("skills").EnumerateArray() do
                                let skillName = skill.GetString()
                                let skillSrc = Path.Combine(skillsDir, skillName)
                                let skillDst = Path.Combine(target, ".agents", "skills", skillName)
                                if Directory.Exists(skillSrc) then
                                    match tryCopyOwnedSkill force owned decision artifacts skillSrc skillDst skillName with
                                    | Some msg -> conflicts.Add(msg)
                                    | None -> ()

let private archiveAgents
    (target: string)
    (enabled: string list)
    (decision: OverlayPreserve.PreserveDecision)
    (artifacts: OverlayPreserve.UserArtifact list)
    =
    let archiveDir = Path.Combine(target, ".agents", "archive")
    ensureDir archiveDir
    let agentsDir = Path.Combine(target, ".agents", "agents")
    let enabledSet = System.Collections.Generic.HashSet<string>(enabled, StringComparer.OrdinalIgnoreCase)
    if Directory.Exists(agentsDir) then
        for file in Directory.GetFiles(agentsDir, "*.md") do
            let name = Path.GetFileNameWithoutExtension(file)
            if not (enabledSet.Contains(name)) then
                let preserveUserAgent =
                    match
                        artifacts
                        |> List.tryFind (fun a ->
                            a.Kind = OverlayPreserve.Agent
                            && StringComparer.OrdinalIgnoreCase.Equals(a.Name, name))
                    with
                    | Some art -> OverlayPreserve.shouldPreserveArtifact decision art
                    | None -> OverlayPreserve.isHandAddedMarkerPath file

                if not preserveUserAgent then
                    let dest = Path.Combine(archiveDir, Path.GetFileName(file))
                    if File.Exists(dest) then File.Delete(dest)
                    File.Move(file, dest)

let private gatePaths host =
    let prefix =
        match host with
        | "claude" -> ".claude/skills"
        | _ -> ".cursor/skills"
    let ext = scriptExtension ()
    {| requirements = $"{prefix}/sdlc-orchestrator/scripts/validate-requirements{ext}"
       design = $"{prefix}/sdlc-orchestrator/scripts/validate-design{ext}"
       tasks = $"{prefix}/sdlc-orchestrator/scripts/validate-tasks{ext}"
       dev = $"{prefix}/sdlc-orchestrator/scripts/run-dev-gate{ext}"
       test = $"{prefix}/sdlc-orchestrator/scripts/run-test-gate{ext}" |}

let private readCatalogVersion (pipelineHome: string) =
    let versionPath = Path.Combine(pipelineHome, "VERSION")
    if File.Exists(versionPath) then
        File.ReadAllText(versionPath).Trim()
    else
        "unknown"

let private jsonWriteOptions = JsonSerializerOptions(WriteIndented = true)

let private tryGetObjectProp (root: JsonElement) (name: string) =
    match root.TryGetProperty(name) with
    | true, el when el.ValueKind = JsonValueKind.Object -> Some el
    | _ -> None

let private tryGetStringProp (root: JsonElement) (name: string) =
    match root.TryGetProperty(name) with
    | true, el when el.ValueKind = JsonValueKind.String ->
        match el.GetString() with
        | null
        | "" -> None
        | s -> Some s
    | _ -> None

let private elementToNode (el: JsonElement) : JsonNode =
    JsonNode.Parse(el.GetRawText())

let private readTemplateRoot (pipelineHome: string) : JsonElement option =
    let templatePath = Path.Combine(pipelineHome, "pipeline.manifest.template.json")
    if File.Exists(templatePath) then
        Some(readJsonObject templatePath)
    else
        None

/// Resolve expected skill and rule names for a pack given enabled optional features.
/// Used by apply healthcheck consumers (verify-pipeline / lock writers).
let resolvePackExpectations (pipelineHome: string) (packName: string) (features: string list) =
    let packJsonPath = Path.Combine(pipelineHome, "packs", packName, "pack.json")
    if not (File.Exists(packJsonPath)) then
        {| skills = ([]: string list); rules = ([]: string list) |}
    else
        let pack = readJsonObject packJsonPath
        let baseSkills =
            match pack.TryGetProperty("skills") with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                arr.EnumerateArray()
                |> Seq.choose (fun s -> s.GetString() |> Option.ofObj)
                |> Seq.toList
            | _ -> []
        let baseRules =
            match pack.TryGetProperty("rules") with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                arr.EnumerateArray()
                |> Seq.choose (fun s -> s.GetString() |> Option.ofObj)
                |> Seq.toList
            | _ -> []
        let featureSkills, featureRules =
            match pack.TryGetProperty("optional_features") with
            | true, optional when optional.ValueKind = JsonValueKind.Object ->
                features
                |> List.fold
                    (fun (skillsAcc, rulesAcc) feature ->
                        match optional.TryGetProperty(feature) with
                        | true, feat when feat.ValueKind = JsonValueKind.Object ->
                            let sk =
                                match feat.TryGetProperty("skills") with
                                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                                    arr.EnumerateArray()
                                    |> Seq.choose (fun s -> s.GetString() |> Option.ofObj)
                                    |> Seq.toList
                                | _ -> []
                            let rl =
                                match feat.TryGetProperty("rules") with
                                | true, arr when arr.ValueKind = JsonValueKind.Array ->
                                    arr.EnumerateArray()
                                    |> Seq.choose (fun s -> s.GetString() |> Option.ofObj)
                                    |> Seq.toList
                                | _ -> []
                            (skillsAcc @ sk, rulesAcc @ rl)
                        | _ -> (skillsAcc, rulesAcc))
                    ([], [])
            | _ -> ([], [])
        {| skills = List.distinct (baseSkills @ featureSkills)
           rules = List.distinct (baseRules @ featureRules) |}

let private getPackOverlays (pipelineHome: string) (packName: string) =
    let packJsonPath = Path.Combine(pipelineHome, "packs", packName, "pack.json")
    if not (File.Exists(packJsonPath)) then
        []
    else
        let pack = readJsonObject packJsonPath
        match pack.TryGetProperty("agent_overlays") with
        | true, arr when arr.ValueKind = JsonValueKind.Array ->
            arr.EnumerateArray()
            |> Seq.choose (fun s -> s.GetString() |> Option.ofObj)
            |> Seq.toList
        | _ -> []

/// Write `.agents/pack.lock.json` from recommendation + resolved pack expectations (slice 2).
let private writePackLock (target: string) (pipelineHome: string) (recRoot: JsonElement) (packNames: string list) =
    let catalogVersion = readCatalogVersion pipelineHome
    let appliedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
    let packsArr = JsonArray()
    for packName in packNames do
        let features = getPackFeatures recRoot packName
        let expectations = resolvePackExpectations pipelineHome packName features
        let overlays = getPackOverlays pipelineHome packName
        let packObj = JsonObject()
        packObj["name"] <- JsonValue.Create(packName)
        let featuresArr = JsonArray()
        for f in features do
            featuresArr.Add(JsonValue.Create(f))
        packObj["features"] <- featuresArr
        let skillsArr = JsonArray()
        for s in expectations.skills do
            skillsArr.Add(JsonValue.Create(s))
        packObj["skills"] <- skillsArr
        let rulesArr = JsonArray()
        for r in expectations.rules do
            rulesArr.Add(JsonValue.Create(r))
        packObj["rules"] <- rulesArr
        let overlaysArr = JsonArray()
        for o in overlays do
            overlaysArr.Add(JsonValue.Create(o))
        packObj["overlays"] <- overlaysArr
        packsArr.Add(packObj)

    let lockRoot = JsonObject()
    lockRoot["catalog_version"] <- JsonValue.Create(catalogVersion)
    lockRoot["applied_at"] <- JsonValue.Create(appliedAt)
    lockRoot["packs"] <- packsArr
    lockRoot["hashes"] <- JsonObject()

    let lockDir = Path.Combine(target, ".agents")
    ensureDir lockDir
    let lockPath = Path.Combine(lockDir, "pack.lock.json")
    File.WriteAllText(lockPath, lockRoot.ToJsonString(jsonWriteOptions))

let private resolveSpecKit (existing: JsonElement) (template: JsonElement option) : JsonNode =
    match tryGetObjectProp existing "spec_kit" with
    | Some el -> elementToNode el
    | None ->
        match template with
        | Some t ->
            match tryGetObjectProp t "spec_kit" with
            | Some el -> elementToNode el
            | None ->
                JsonNode.Parse(
                    """{"enabled":true,"integration":"cursor","dir":".specify","specs_dir":"specs","constitution":".specify/memory/constitution.md"}"""
                )
        | None ->
            JsonNode.Parse(
                """{"enabled":true,"integration":"cursor","dir":".specify","specs_dir":"specs","constitution":".specify/memory/constitution.md"}"""
            )

let private resolveCodeSearch (existing: JsonElement) (template: JsonElement option) : JsonNode option =
    match tryGetObjectProp existing "code_search" with
    | Some el -> Some(elementToNode el)
    | None ->
        template
        |> Option.bind (fun t -> tryGetObjectProp t "code_search")
        |> Option.map elementToNode

let private resolveProject (existing: JsonElement) (fallbackName: string) : JsonObject =
    let name =
        match tryGetObjectProp existing "project" with
        | Some proj ->
            match tryGetStringProp proj "name" with
            | Some n when n <> "REPLACE_ME" -> n
            | _ -> fallbackName
        | None -> fallbackName
    let project = JsonObject()
    project["name"] <- JsonValue.Create(name)
    match tryGetObjectProp existing "project" with
    | Some proj ->
        match tryGetStringProp proj "brief" with
        | Some brief -> project["brief"] <- JsonValue.Create(brief)
        | None -> ()
        match tryGetStringProp proj "default_lane" with
        | Some lane -> project["default_lane"] <- JsonValue.Create(lane)
        | None -> project["default_lane"] <- JsonValue.Create("full")
        // Preserve any additional non-default project fields from the stub
        for prop in proj.EnumerateObject() do
            if prop.Name <> "name" && prop.Name <> "brief" && prop.Name <> "default_lane" then
                if isNull project[prop.Name] then
                    project[prop.Name] <- elementToNode prop.Value
    | None ->
        project["default_lane"] <- JsonValue.Create("full")
    project

let private stringPropOr (root: JsonElement) (path: string list) (fallback: string) =
    let rec walk (cur: JsonElement) (keys: string list) =
        match keys with
        | [] ->
            if cur.ValueKind = JsonValueKind.String then
                match cur.GetString() with
                | null -> fallback
                | s -> s
            else
                fallback
        | k :: rest ->
            match cur.TryGetProperty(k) with
            | true, next -> walk next rest
            | false, _ -> fallback
    walk root path

let private updateManifestReady (target: string) (pipelineHome: string) (recRoot: JsonElement) (host: string) (packs: string list) (agents: string list) =
    let manifestPath = Path.Combine(target, "pipeline.manifest.json")
    let existing =
        if File.Exists(manifestPath) then readJsonObject manifestPath else JsonDocument.Parse("{}").RootElement
    let template = readTemplateRoot pipelineHome

    let gates = gatePaths host
    let buildCmd =
        if recRoot.TryGetProperty("build") |> fst then
            recRoot.GetProperty("build").GetProperty("command").GetString()
        else
            stringPropOr existing [ "build"; "command" ] ""

    let testCmd =
        if recRoot.TryGetProperty("test") |> fst then
            recRoot.GetProperty("test").GetProperty("command").GetString()
        else
            stringPropOr existing [ "test"; "command" ] ""

    let formatCmd =
        if recRoot.TryGetProperty("format") |> fst then
            recRoot.GetProperty("format").GetProperty("command").GetString()
        else
            stringPropOr existing [ "format"; "command" ] ""

    let trackerType =
        if recRoot.TryGetProperty("tracker") |> fst then
            recRoot.GetProperty("tracker").GetProperty("type").GetString()
        else
            stringPropOr existing [ "tracker"; "type" ] "beads"

    let prType =
        if recRoot.TryGetProperty("pr") |> fst then
            recRoot.GetProperty("pr").GetProperty("type").GetString()
        else
            stringPropOr existing [ "pr"; "type" ] "manual"

    let projectName = DirectoryInfo(target).Name
    let lastRun = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
    let catalogVersion = readCatalogVersion pipelineHome

    let packsArr = JsonArray()
    for p in packs do
        packsArr.Add(JsonValue.Create(p))
    let agentsArr = JsonArray()
    for a in agents do
        agentsArr.Add(JsonValue.Create(a))

    let ready = JsonObject()
    ready["pipeline_version"] <- JsonValue.Create("1")
    ready["catalog_version"] <- JsonValue.Create(catalogVersion)
    ready["status"] <- JsonValue.Create("ready")
    ready["host"] <- JsonValue.Create(host)
    ready["catalog_home"] <- JsonValue.Create(".agents/pipeline.home")
    ready["recommendation"] <- JsonValue.Create(".agents/pipeline.recommendation.json")
    ready["project"] <- resolveProject existing projectName
    ready["tracker"] <- JsonNode.Parse($"""{{"type":"{trackerType}","prefix":"task"}}""")
    ready["pr"] <-
        JsonNode.Parse(
            $"""{{"type":"{prType}","org":"","project":"","repo":"","target_branch":"main","branch_prefix":{{"feature":"feature/","fix":"fix/","chore":"chore/"}}}}"""
        )
    ready["build"] <- JsonNode.Parse($"""{{"command":{JsonSerializer.Serialize(buildCmd)}}}""")
    ready["test"] <- JsonNode.Parse($"""{{"command":{JsonSerializer.Serialize(testCmd)}}}""")
    ready["format"] <- JsonNode.Parse($"""{{"command":{JsonSerializer.Serialize(formatCmd)}}}""")
    ready["dotgraph"] <- JsonNode.Parse("""{"toolVersion":"0.3.0","snapshot":".dotgraph.json"}""")
    ready["artifacts"] <-
        JsonNode.Parse(
            """{"intake":"docs/sdlc/requirements/INTAKE-{id}.md","requirements":"docs/sdlc/requirements/REQ-{id}-{slug}.md","sdd":"docs/sdlc/design/SDD-{id}-{slug}.md","tdd":"docs/sdlc/design/TDD-{id}-{slug}.md","plan":"docs/sdlc/design/IMPLEMENTATION-PLAN-{id}.md","adr":"docs/sdlc/adr/{n}-{slug}.md","test_report":"docs/sdlc/test-reports/TEST-{id}-{slug}.md","openapi":"docs/sdlc/api/OAPI-{id}-{slug}.yaml","openapi_brief":"docs/sdlc/api/OAPI-{id}-{slug}-brief.md","graphql":"docs/sdlc/api/GQL-{id}-{slug}.graphql","graphql_brief":"docs/sdlc/api/GQL-{id}-{slug}-brief.md","grpc_proto":"docs/sdlc/api/GRPC-{id}-{slug}.proto","grpc_brief":"docs/sdlc/api/GRPC-{id}-{slug}-brief.md"}"""
        )
    ready["gates"] <-
        JsonNode.Parse(
            $"""{{"requirements":"{gates.requirements}","design":"{gates.design}","tasks":"{gates.tasks}","dev":"{gates.dev}","test":"{gates.test}"}}"""
        )
    ready["checkpoints"] <- JsonNode.Parse("""{"dir":"_code_agent"}""")
    ready["packs"] <- packsArr
    ready["packs_extra"] <- JsonArray()
    ready["agents"] <- agentsArr
    ready["agents_extra"] <- JsonArray()
    ready["agents_disable"] <- JsonArray()
    ready["features"] <- JsonObject()
    // Preserve Spec Kit / code_search / project.brief per contracts/manifest-merge.md
    ready["spec_kit"] <- resolveSpecKit existing template
    match resolveCodeSearch existing template with
    | Some cs -> ready["code_search"] <- cs
    | None -> ()
    ready["adapt"] <-
        JsonNode.Parse($"""{{"last_run":"{lastRun}","catalog_version":"{catalogVersion}"}}""")

    File.WriteAllText(manifestPath, ready.ToJsonString(jsonWriteOptions))

let private trySpecifyWorkflowAdd (target: string) (packagePath: string) =
    try
        let psi =
            ProcessStartInfo(
                FileName = "specify",
                Arguments = $"workflow add {quote packagePath}",
                WorkingDirectory = target,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            )
        match Process.Start(psi) with
        | null -> false
        | proc ->
            use _ = proc
            let stdout = proc.StandardOutput.ReadToEnd()
            let stderr = proc.StandardError.ReadToEnd()
            proc.WaitForExit(120_000) |> ignore
            if not (String.IsNullOrWhiteSpace(stdout)) then printfn "%s" (stdout.TrimEnd())
            if not (String.IsNullOrWhiteSpace(stderr)) then eprintfn "%s" (stderr.TrimEnd())
            proc.ExitCode = 0
    with _ ->
        false

/// Install five lane packages via `specify workflow add` (registers workflow-registry.json).
/// Falls back to directory copy when CLI is unavailable so apply still ships YAML.
let private installLaneWorkflows (target: string) (pipelineHome: string) =
    let srcRoot = Path.Combine(pipelineHome, "core", "workflows")
    if not (Directory.Exists(srcRoot)) then
        ()
    else
        let names = [ "pipeline-spike"; "pipeline-micro"; "pipeline-short"; "pipeline-fast"; "pipeline-full" ]
        let dstRoot = Path.Combine(target, ".specify", "workflows")
        ensureDir dstRoot
        let mutable usedCli = false
        for name in names do
            let src = Path.Combine(srcRoot, name)
            if Directory.Exists(src) then
                if trySpecifyWorkflowAdd target src then
                    usedCli <- true
                else
                    let dst = Path.Combine(dstRoot, name)
                    recCopyDirectory src dst
                    printfn "WARN specify workflow add unavailable — copied %s into .specify/workflows/ (run: specify workflow add %s)" name src
        if usedCli then
            printfn "OK lane workflows registered via specify workflow add"

/// Best-effort Spec Kit package sync from packages.yml (merge-only). Warns; never hard-fails apply.
let private installSpecKitPackagesFromList (target: string) (pipelineHome: string) =
    SpecKitPackages.installFromListBestEffort target pipelineHome

let extractAssets
    (target: string)
    (pipelineHome: string)
    (recommendationPath: string)
    (force: bool)
    (overlayFlags: OverlayPreserve.OverlayCliFlags)
    =
    let recRoot = readJsonObject recommendationPath
    let enabledAgents = getEnabledAgents recRoot
    let packNames = getPackNames recRoot
    let ownedSkills = packageOwnedSkillNames pipelineHome packNames
    let ownedFull =
        OverlayPreserve.buildPackageOwned pipelineHome alwaysSkills coreAgents enabledAgents packNames
    let conflicts = ResizeArray<string>()
    let host =
        if recRoot.TryGetProperty("host") |> fst then
            recRoot.GetProperty("host").GetString()
        else
            "cursor"

    let artifacts, decision, stash = OverlayPreserve.runPreApply target ownedFull overlayFlags

    ensureDir (Path.Combine(target, ".agents", "agents"))
    ensureDir (Path.Combine(target, ".agents", "skills"))
    ensureDir (Path.Combine(target, ".agents", "rules"))
    ensureDir (Path.Combine(target, ".agents", "archive"))

    OverlayPreserve.copyRulesMerging
        (Path.Combine(pipelineHome, "core", "rules"))
        (Path.Combine(target, ".agents", "rules"))
        decision
        artifacts
        force

    copyFileIfExists
        (Path.Combine(pipelineHome, "core", "SKILL.md"))
        (Path.Combine(target, ".agents", "SKILL.md"))

    for scriptName in [ "sync-to-host"; "verify-pipeline"; "dashboard"; "session-ui" ] do
        let ext = scriptExtension ()
        copyFileIfExists
            (Path.Combine(pipelineHome, "scripts", scriptName + ext))
            (Path.Combine(target, ".agents", "scripts", scriptName + ext))

    let libSrc = Path.Combine(pipelineHome, "scripts", "lib")
    let libDst = Path.Combine(target, ".agents", "scripts", "lib")
    if Directory.Exists(libSrc) then
        recCopyDirectory libSrc libDst

    for agent in enabledAgents do
        let src = Path.Combine(pipelineHome, "core", "agents", $"{agent}.md")
        let dst = Path.Combine(target, ".agents", "agents", $"{agent}.md")
        if OverlayPreserve.shouldSkipCatalogWrite decision artifacts OverlayPreserve.Agent agent force then
            ()
        else
            let preserveLocal = decision.Mode = OverlayPreserve.Preserve
            OverlayPreserve.copyAgentPreservingLocal src dst preserveLocal

    // Custom agents that are not enabled/owned stay on disk (never deleted here).

    for skill in alwaysSkills do
        let src = Path.Combine(pipelineHome, "core", "skills", skill)
        let dst = Path.Combine(target, ".agents", "skills", skill)
        match tryCopyOwnedSkill force ownedSkills decision artifacts src dst skill with
        | Some msg -> conflicts.Add(msg)
        | None -> ()

    // Preserve hand-added / user-only skill dirs (names not in package_owned) — do not delete them

    copyFileIfExists
        (Path.Combine(pipelineHome, "core", "packs", "registry.json"))
        (Path.Combine(target, ".agents", "packs", "registry.json"))

    for packName in packNames do
        let features = getPackFeatures recRoot packName
        applyPack target pipelineHome packName features force ownedSkills decision artifacts conflicts

    installLaneWorkflows target pipelineHome
    installSpecKitPackagesFromList target pipelineHome

    archiveAgents target enabledAgents decision artifacts
    updateManifestReady target pipelineHome recRoot host packNames enabledAgents
    writePackLock target pipelineHome recRoot packNames

    match OverlayPreserve.runPostApplyRestore target decision artifacts stash with
    | Some err ->
        eprintfn "%s" err
        raise (InvalidOperationException(err))
    | None -> ()

    if conflicts.Count > 0 then
        for c in conflicts do
            eprintfn "ERROR %s" c
        raise (
            InvalidOperationException(
                $"Catalog refresh blocked by {conflicts.Count} skill conflict(s). Re-run with --force (and --discard-user if needed) to overwrite .hand-added skills."
            )
        )

let runApply
    (target: string)
    (pipelineHome: string)
    (fromPath: string option)
    (force: bool)
    (overlayFlags: OverlayPreserve.OverlayCliFlags)
    =
    let recommendationPath =
        match fromPath with
        | Some p -> p
        | None -> Path.Combine(target, ".agents", "pipeline.recommendation.json")

    if not (File.Exists(recommendationPath)) then
        raise (FileNotFoundException($"Recommendation not found: {recommendationPath}. Run '.agents adapt' first."))

    extractAssets target pipelineHome recommendationPath force overlayFlags
    printfn "OK applied recommendation from %s" recommendationPath
    // Auto-register workspace in machine-global hub registry
    try
        Agentic.Tool.Registry.register target "apply" None |> ignore
    with ex ->
        eprintfn "WARN registry register failed: %s" ex.Message
    0
