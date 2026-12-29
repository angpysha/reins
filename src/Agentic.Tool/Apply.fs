module Agentic.Tool.Apply

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.PipelineHome

/// Core skills `apply` installs: every catalog or vendored skill of `core/skills.yml` with `apply: true`
/// (SkillMeta, T062). Modules (`applies_to`) and support folders are never part of it.
let private coreSkillEntries (pipelineHome: string) : SkillMeta.SkillEntry list =
    let entries, _ = SkillMeta.load pipelineHome None [] Roles.vocabulary
    entries
    |> List.filter (fun e ->
        e.Apply && not e.Support && not (SkillMeta.isModule e) && e.Layer <> "project" && e.Class <> "")

/// Names of every core skill `apply` installs, whatever its class: they stay package-owned (never stashed as user content).
let private alwaysSkillNames (pipelineHome: string) : string list =
    coreSkillEntries pipelineHome |> List.map (fun e -> e.Name)

/// Names of every catalog skill, also `apply: false` ones (`pipeline-adapt`, `serena-install` are placed by
/// `install`, not by `apply`): never counted as user overlays.
let private catalogSkillNames (pipelineHome: string) : string list =
    let entries, _ = SkillMeta.load pipelineHome None [] Roles.vocabulary
    entries
    |> List.filter (fun e -> not e.Support && not (SkillMeta.isModule e) && e.Layer <> "project" && e.Class <> "")
    |> List.map (fun e -> e.Name)

/// Core skills that live in the host skill directory `.agents/skills/` (`user_command`). `run_only` skills
/// are placed per agent instead (Placement, T065).
let private coreHostSkillNames (pipelineHome: string) : string list =
    coreSkillEntries pipelineHome
    |> List.filter (fun e -> e.Class = SkillMeta.classUserCommand)
    |> List.map (fun e -> e.Name)

let private normDir (p: string) =
    Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

/// Source directories (catalog core and enabled packs) of the skills that belong in `.agents/skills/`: declared
/// `user_command` skills and support folders a `user_command` skill uses. `run_only` skills and modules go to agent
/// folders only; a pack skill folder no skills.yml declares is never installed (D10).
let private hostSourceDirs (pipelineHome: string) (packNames: string list) : string list =
    let entries, _ = SkillMeta.load pipelineHome None packNames Roles.vocabulary
    entries
    |> List.filter (fun e ->
        e.Layer <> "project"
        && ((not e.Support && not (SkillMeta.isModule e) && e.Class = SkillMeta.classUserCommand)
            || (e.Support && SkillMeta.supportInHost entries e)))
    |> List.map (fun e -> normDir e.SourceDir)

let private handAddedMarker = OverlayPreserve.handAddedMarker

let private isHandAddedSkill (skillDir: string) =
    File.Exists(Path.Combine(skillDir, handAddedMarker))

/// Package-owned = core skills of core/skills.yml ∪ pack skill directory names under applied packs.
let packageOwnedSkillNames (pipelineHome: string) (packNames: string list) =
    let owned = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    for s in alwaysSkillNames pipelineHome do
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
        // Rarely reached since E3: an edited catalog-named copy is moved to .agents/custom/migrated/ before this point.
        Some $"skill conflict: '{skillName}' is marked .hand-added at {dst} and --discard-user was given without --force; nothing was changed. Keep it (run without --discard-user), or re-run with --discard-user --force to install the catalog copy {src} (move your copy to .agents/custom/ first if you want to keep it)"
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
    (hostDirs: Collections.Generic.HashSet<string>)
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
                // only declared host skills: run_only skills and modules are placed per agent, undeclared folders never
                if hostDirs.Contains(normDir skillSrc) then
                    match tryCopyOwnedSkill force owned decision artifacts skillSrc skillDst skillName with
                    | Some msg -> conflicts.Add(msg)
                    | None -> ()

        let packJsonPath = Path.Combine(packDir, "pack.json")
        if File.Exists(packJsonPath) then
            let pack = readJsonObject packJsonPath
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
                                if Directory.Exists(skillSrc) && hostDirs.Contains(normDir skillSrc) then
                                    match tryCopyOwnedSkill force owned decision artifacts skillSrc skillDst skillName with
                                    | Some msg -> conflicts.Add(msg)
                                    | None -> ()

/// Place `run_only` skills and modules into the folders of the role winners (T065). Real copies, owned
/// through `.agents/placement.lock.json`; a file that is not in the lock is reported and never touched.
let private placePerAgent (target: string) (pipelineHome: string) (registry: Roles.RegistryBuild) =
    let agentsDir = Path.Combine(target, ".agents", "agents")
    // D12: a bound project skill whose source folder is gone is never dropped silently.
    for e in registry.Skills do
        match SkillMeta.missingProjectSource e with
        | Some msg -> eprintfn "WARN %s; its tool-placed copies are removed" msg
        | None -> ()
    let placed = Placement.expected pipelineHome registry.Skills registry.Resolution Placement.hashFiles
    let scripts = Placement.expectedScripts pipelineHome registry.Skills Placement.hashFiles
    // One generated index per winner (T072), as a lock entry of kind `index`.
    let descriptions =
        registry.Skills
        |> List.filter SkillMeta.isModule
        |> List.map (fun e -> e.Name, e.Description)
        |> Map.ofList
    let hasInstructions = File.Exists(Path.Combine(target, ".agents", "instructions", "INDEX.md"))
    let winners =
        registry.Resolution.Roles |> List.map (fun (_, a) -> a.Name) |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
    let generated = Collections.Generic.Dictionary<string, string>()
    let indexItems =
        [ for agent in winners do
              let its = placed |> List.filter (fun i -> i.Agent = agent)
              let modules =
                  its
                  |> List.filter (fun i -> i.Kind = Placement.kindModule)
                  |> List.map (fun i -> ({ Name = i.Name; Description = Map.tryFind i.Name descriptions |> Option.defaultValue "" } : ModuleIndex.IndexModule))
              let skills = its |> List.filter (fun i -> i.Kind = Placement.kindSkill) |> List.map (fun i -> i.Name)
              let text = ModuleIndex.render agent modules skills hasInstructions
              let it : Placement.Item =
                  { Agent = agent
                    Kind = Placement.kindIndex
                    Name = "INDEX"
                    Layer = "catalog"
                    Source = "generated"
                    Files = Map.ofList [ "INDEX.md", Placement.sha256Hex (Text.UTF8Encoding(false).GetBytes text) ]
                    SourceDir = "" }
              generated[Placement.filePath it "INDEX.md"] <- text
              yield it ]
    let items = placed @ scripts @ indexItems
    let lock = Placement.readLock (Placement.lockPath target)
    let scriptNames =
        (scripts @ lock.Entries) |> List.filter (fun i -> i.Kind = Placement.kindScript) |> List.map (fun i -> i.Name)
    let disk =
        Placement.scanScripts agentsDir scriptNames
        |> Map.fold (fun acc k v -> Map.add k v acc) (Placement.scanDisk agentsDir)
    let actions = Placement.plan items lock disk
    Placement.execute agentsDir (generated |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq) actions
    Placement.writeLock (Placement.lockPath target) (Placement.nextLock items actions) |> ignore
    let changed =
        actions |> List.filter (function Placement.ReportHandAdded _ -> false | _ -> true)
    for a in actions do
        match a with
        | Placement.ReportHandAdded _ -> eprintfn "%s" (Placement.describe a)
        | Placement.Replace(_, _, true)
        | Placement.RemoveOwned(_, true) -> eprintfn "%s" (Placement.describe a)
        | _ -> ()
    printfn
        "OK placed %d item(s) for %d agent(s) under .agents/agents/ (%d file change(s))"
        items.Length
        (items |> List.map (fun i -> i.Agent) |> List.filter (fun a -> a <> "") |> List.distinct |> List.length)
        changed.Length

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
                    if File.Exists(dest) then PathSafety.SafeFile.Delete(dest)
                    PathSafety.SafeFile.Move(file, dest)

/// Gate scripts run from the stable copy of the `sdlc-gates` skill (`stable_scripts: true`, T095), placed by
/// `Placement.expectedScripts` at `.agents/scripts/sdlc-gates/` whatever agent wins a role.
let private defaultGates () =
    let ext = scriptExtension ()
    let prefix = ".agents/scripts/sdlc-gates"
    [ "requirements", $"{prefix}/validate-requirements{ext}"
      "design", $"{prefix}/validate-design{ext}"
      "tasks", $"{prefix}/validate-tasks{ext}"
      "dev", $"{prefix}/run-dev-gate{ext}"
      "test", $"{prefix}/run-test-gate{ext}" ]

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

/// Write `.agents/pack.lock.json` from recommendation + resolved pack expectations (slice 2).
let private writePackLock (target: string) (pipelineHome: string) (packFeatures: string -> string list) (packNames: string list) =
    let catalogVersion = readCatalogVersion pipelineHome
    let appliedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
    let packsArr = JsonArray()
    for packName in packNames do
        let features = packFeatures packName
        let expectations = resolvePackExpectations pipelineHome packName features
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
        packsArr.Add(packObj)

    let lockRoot = JsonObject()
    lockRoot["catalog_version"] <- JsonValue.Create(catalogVersion)
    lockRoot["applied_at"] <- JsonValue.Create(appliedAt)
    lockRoot["packs"] <- packsArr
    lockRoot["hashes"] <- JsonObject()

    let lockDir = Path.Combine(target, ".agents")
    ensureDir lockDir
    let lockPath = Path.Combine(lockDir, "pack.lock.json")
    PathSafety.SafeFile.WriteAllText(lockPath, lockRoot.ToJsonString(jsonWriteOptions))

let private recString (recEl: JsonElement) (path: string list) =
    let rec walk (cur: JsonElement) keys =
        match keys with
        | [] ->
            if cur.ValueKind = JsonValueKind.String then
                match cur.GetString() with
                | null -> None
                | v -> Some v
            else None
        | (k: string) :: rest ->
            if cur.ValueKind <> JsonValueKind.Object then None
            else
                match cur.TryGetProperty(k) with
                | true, next -> walk next rest
                | _ -> None
    walk recEl path

let private getObj (node: JsonObject) (key: string) =
    match node[key] with
    | :? JsonObject as o -> o
    | _ ->
        let o = JsonObject()
        node[key] <- o
        o

let rec private getPathString (node: JsonObject) (path: string list) =
    match path with
    | [] -> None
    | [ k ] ->
        match node[k] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s -> Some s
            | _ -> None
        | _ -> None
    | k :: rest ->
        match node[k] with
        | :? JsonObject as o -> getPathString o rest
        | _ -> None

let rec private setPathString (node: JsonObject) (path: string list) (value: string) =
    match path with
    | [] -> ()
    | [ k ] -> node[k] <- JsonValue.Create(value)
    | k :: rest -> setPathString (getObj node k) rest value

let private sha256Text (text: string) =
    use sha = System.Security.Cryptography.SHA256.Create()
    "sha256:" + Convert.ToHexString(sha.ComputeHash(Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant()

let private stringArray (items: string list) =
    let arr = JsonArray()
    for i in items do arr.Add(JsonValue.Create(i))
    arr

/// Merge apply results INTO the existing manifest (never rebuild it):
/// - tool-owned keys (catalog_version, status, host/hosts, packs, agents, adapt) are set;
/// - recommendation values (build/test/format/tracker/pr/lane/spec_kit) win only when the
///   recommendation changed since the last apply (re-adapt) or the manifest value is empty;
/// - every other user value is kept; missing keys are filled from the template.
let private updateManifestReady
    (target: string)
    (pipelineHome: string)
    (recRoot: JsonElement)
    (recText: string)
    (hosts: string list)
    (packs: string list)
    (agents: string list)
    =
    let manifestPath = Path.Combine(target, "pipeline.manifest.json")
    let node = Settings.tryParseObject manifestPath |> Option.defaultWith (fun () -> JsonObject())
    let recHash = sha256Text recText
    let recChanged = getPathString node [ "adapt"; "recommendation_hash" ] <> Some recHash

    let fromRec (manifestPath: string list) (recPath: string list) =
        match recString recRoot recPath with
        | Some v ->
            let current = getPathString node manifestPath
            if recChanged || String.IsNullOrWhiteSpace(defaultArg current "") then
                setPathString node manifestPath (Recommend.canonicalSkillPath v)
        | None -> ()

    fromRec [ "build"; "command" ] [ "build"; "command" ]
    fromRec [ "test"; "command" ] [ "test"; "command" ]
    fromRec [ "format"; "command" ] [ "format"; "command" ]
    fromRec [ "tracker"; "type" ] [ "tracker"; "type" ]
    fromRec [ "pr"; "type" ] [ "pr"; "type" ]
    fromRec [ "pr"; "target_branch" ] [ "pr"; "target_branch" ]
    fromRec [ "project"; "default_lane" ] [ "default_lane" ]
    fromRec [ "spec_kit"; "integration" ] [ "spec_kit"; "integration" ]
    match recString recRoot [ "code_search_primary" ] with
    | Some v when String.IsNullOrWhiteSpace(defaultArg (getPathString node [ "code_search"; "primary" ]) "") ->
        setPathString node [ "code_search"; "primary" ] v
    | _ -> ()

    match getPathString node [ "project"; "name" ] with
    | Some n when n <> "REPLACE_ME" && n <> "" -> ()
    | _ -> setPathString node [ "project"; "name" ] (DirectoryInfo(target).Name)

    // Gates: migrate only our own earlier defaults (host-specific copies, and the `.agents/skills/sdlc-orchestrator/
    // scripts/` path used before D) to the stable `sdlc-gates` path. A path the user chose is kept.
    let gates = getObj node "gates"
    let preD (path: string) = path.Replace(".agents/scripts/sdlc-gates/", ".agents/skills/sdlc-orchestrator/scripts/")
    for (key, path) in defaultGates () do
        match getPathString gates [ key ] with
        | None
        | Some "" -> gates[key] <- JsonValue.Create(path)
        | Some existing when Recommend.canonicalSkillPath existing = path -> gates[key] <- JsonValue.Create(path)
        | Some existing when Recommend.canonicalSkillPath existing = preD path -> gates[key] <- JsonValue.Create(path)
        | Some _ -> ()

    let catalogVersion = readCatalogVersion pipelineHome
    node["pipeline_version"] <- JsonValue.Create("1")
    node["catalog_version"] <- JsonValue.Create(catalogVersion)
    node["status"] <- JsonValue.Create("ready")
    node["host"] <- JsonValue.Create(match hosts with h :: _ -> h | [] -> "manual")
    node["hosts"] <- stringArray hosts
    node["catalog_home"] <- JsonValue.Create(".agents/pipeline.home")
    node["recommendation"] <- JsonValue.Create(".agents/pipeline.recommendation.json")
    node["packs"] <- stringArray packs
    node["agents"] <- stringArray agents
    let adapt = getObj node "adapt"
    adapt["last_run"] <- JsonValue.Create(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
    adapt["catalog_version"] <- JsonValue.Create(catalogVersion)
    adapt["recommendation_hash"] <- JsonValue.Create(recHash)

    match Settings.tryParseObject (Path.Combine(pipelineHome, "pipeline.manifest.template.json")) with
    | Some template -> Settings.fillMissing node template
    | None -> ()

    Settings.writeObject manifestPath node

/// User overrides kept in the manifest: packs_extra, agents_extra, agents_disable, features.
let private readManifestOverrides (target: string) =
    let node = Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json"))
    let strings (key: string) =
        match node |> Option.map (fun n -> n[key]) with
        | Some(:? JsonArray as arr) ->
            arr |> Seq.choose (fun x -> match x with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None) |> Seq.toList
        | _ -> []
    let features =
        match node |> Option.map (fun n -> n["features"]) with
        | Some(:? JsonObject as o) ->
            [ for KeyValue(pack, v) in o do
                  match v with
                  | :? JsonArray as arr -> yield pack, (arr |> Seq.choose (fun x -> if isNull x then None else Some(x.GetValue<string>())) |> Seq.toList)
                  | _ -> () ]
        | _ -> []
    {| PacksExtra = strings "packs_extra"
       AgentsExtra = strings "agents_extra"
       AgentsDisable = strings "agents_disable"
       Features = features |}

/// The engine's `workflow add` validates built-in step types only, so it rejects a lane that has
/// `type: agent` steps. True when the lane source holds such a step and the engine output is a validation
/// failure: that is expected, not an error.
let engineRejectsCustomStepType (hasAgentStep: bool) (engineOutput: string) : bool =
    hasAgentStep && engineOutput.Contains("Workflow validation failed", StringComparison.OrdinalIgnoreCase)

let private laneHasAgentStep (src: string) : bool =
    // Only the file `workflow add` validates: a variant that is copied afterwards never reaches it.
    [ "workflow.yml" ]
    |> List.exists (fun f ->
        let path = Path.Combine(src, f)
        File.Exists(path) && Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path), @"(?m)^\s*(-\s*)?type:\s*[""']?agent[""']?\s*$"))

let private trySpecifyWorkflowAdd (target: string) (packagePath: string) : bool * string =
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
        | null -> false, ""
        | proc ->
            use _ = proc
            let stdout = proc.StandardOutput.ReadToEnd()
            let stderr = proc.StandardError.ReadToEnd()
            proc.WaitForExit(120_000) |> ignore
            let ok = proc.ExitCode = 0
            // Output is shown by the caller: on a failure it may be the expected agent-type rejection.
            if ok || not (engineRejectsCustomStepType (laneHasAgentStep packagePath) (stdout + stderr)) then
                if not (String.IsNullOrWhiteSpace(stdout)) then printfn "%s" (stdout.TrimEnd())
                if not (String.IsNullOrWhiteSpace(stderr)) then eprintfn "%s" (stderr.TrimEnd())
            ok, stdout + stderr
    with _ ->
        false, ""

/// The agent-step variant file of a lane package before D (T028). Since D `workflow.yml` is the only lane file;
/// an installed copy of the old variant is removed on apply.
let agentVariantFile = "workflow.agent.yml"

/// What apply does with the lane step type and an old variant file (pure; T096: no switch any more).
type LaneInstallPlan =
    { /// `.specify/workflows/steps/agent/` is (re)installed from `speckit-tools/steps/agent/`.
      InstallAgentStep: bool
      /// Installed `<workflow>/workflow.agent.yml` files to delete.
      RemoveVariants: string list }

/// The step type is installed whenever the catalog ships it; every installed variant file goes.
let laneInstallPlan (catalogHasAgentStep: bool) (installedVariants: string list) : LaneInstallPlan =
    { InstallAgentStep = catalogHasAgentStep; RemoveVariants = installedVariants }

/// The entries apply writes into `.claude/settings.json` (T096): ours for every project whose hosts include claude, or copilot,
/// which reads that file too (spec 023 FR-017); add-only next to the user's; none (ours removed) otherwise. The hooks stand down unless an agent-step session is in progress.
let hookSpecsFor (hosts: string list) (postToolMatcher: unit -> string) : (string * string option * string) list =
    if List.contains "claude" hosts || List.contains "copilot" hosts then Settings.ourHookSpecs (postToolMatcher ()) else []

/// `hookSpecsFor`, and what only some projects need (spec 023): the state of the sessions of cards, and the language server
/// tool of Copilot, which can change files.
let hookSpecsOf (hosts: string list) (manifest: JsonObject option) (postToolMatcher: unit -> string) : (string * string option * string) list =
    match hookSpecsFor hosts postToolMatcher with
    | [] -> []
    | specs ->
        specs
        @ (if List.contains "copilot" hosts then [ "PreToolUse", Some "lsp", "reins hook pre-edit" ] else [])
        @ (if List.contains "claude" hosts && HostAdapters.usesSessions manifest then Settings.sessionHookSpecs else [])

/// Writes them, or takes ours away. The lines to print, none when the file is as it should be.
let installHooks (target: string) (hosts: string list) (manifest: JsonObject option) (postToolMatcher: unit -> string) : string list =
    let specs = hookSpecsOf hosts manifest postToolMatcher
    let wrote = Settings.applyClaudeHooks target specs
    if not specs.IsEmpty && (Settings.hooksSwitchedOff hosts target).IsSome then
        [ $"WARN the hooks of reins stand in .claude/settings.json, but disableAllHooks is true in {(Settings.hooksSwitchedOff hosts target).Value}, so none of them runs and nothing checks what an agent edits and runs" ]
    elif not wrote then []
    elif specs.IsEmpty then [ "OK removed reins hooks from .claude/settings.json (no claude or copilot host)" ]
    elif List.contains "claude" hosts then [ "OK Claude Code hooks (reins hook ...) in .claude/settings.json" ]
    else [ "OK hooks for Copilot (reins hook ...) in .claude/settings.json: the file has the name of Claude Code, and Copilot reads that file too, in a folder it trusts; without them nothing checks what it edits and runs" ]

/// What apply does with pack lane overlays (pure; T098). `expected`: (pack overlay source, installed path) of the
/// enabled packs' valid overlays for resolved lanes. `installed`: overlay files now in `.specify/workflows/overlays/`.
/// `sameAsCatalogOverlay file` is true when the file's bytes equal an overlay any catalog pack ships (so the tool made
/// it). Returns (copies to make, files to delete): a stale tool-made copy goes, a user's own overlay stays.
let laneOverlayPlan
    (expected: (string * string) list)
    (installed: string list)
    (sameBytes: string -> string -> bool)
    (sameAsCatalogOverlay: string -> bool)
    : (string * string) list * string list =
    let norm (p: string) = Path.GetFullPath(p)
    let wanted = expected |> List.map (snd >> norm) |> Set.ofList
    let copies = expected |> List.filter (fun (src, dst) -> not (File.Exists dst) || not (sameBytes src dst))
    let deletes = installed |> List.filter (fun f -> not (wanted.Contains(norm f)) && sameAsCatalogOverlay f)
    copies, deletes

/// Install the overlays of the enabled packs (`packs/<pack>/workflows/overlays/<workflow>/*.yml`) into the engine's
/// overlay folder `.specify/workflows/overlays/<workflow>/<id>.yml`, where `specify workflow run|resolve` composes them
/// onto the lane (T098, FR-019). An overlay that does not parse, lacks the `<pack>-` id prefix or extends no resolved
/// lane is not installed (WARN; `verify` V9 FAILs it). A copy the tool made for a pack no longer enabled is removed.
/// E5 (pure): the lane rule problems of `baseRoot` composed with `overlays` (compose, gate protection, lane rules).
let composedLaneProblems (deliversCode: bool) (baseRoot: YamlDotNet.RepresentationModel.YamlMappingNode) (overlays: LaneOverlays.Overlay list) : string list =
    Verify.laneProblems deliversCode baseRoot overlays

/// E5 (pure): the pack overlays whose addition makes their lane fail the lane rules. `kept` = overlays that stay in
/// the lane anyway (the user's own); a problem they already cause is not blamed on a pack overlay. Returns
/// (overlay, new problems) for each refused one.
let refusedOverlays
    (deliversCode: bool)
    (baseRoot: YamlDotNet.RepresentationModel.YamlMappingNode)
    (kept: LaneOverlays.Overlay list)
    (candidates: LaneOverlays.Overlay list)
    : (LaneOverlays.Overlay * string list) list =
    let baseline = composedLaneProblems deliversCode baseRoot kept |> Set.ofList
    [ for o in candidates do
          let added = composedLaneProblems deliversCode baseRoot (kept @ [ o ]) |> List.filter (fun p -> not (baseline.Contains p))
          if not added.IsEmpty then yield o, added ]

/// E15 (pure): the catalog pack overlay (of a pack that is not enabled) whose installed name an installed file
/// `<wf>/<fileName>` has. `catalog` = (pack overlay, its installed file name). The caller has already seen that the
/// file's bytes differ from every catalog overlay (so the user edited it).
let disabledPackOverlayOf
    (catalog: (LaneOverlays.PackOverlay * string) list)
    (enabledPacks: string list)
    (wf: string)
    (fileName: string)
    : LaneOverlays.PackOverlay option =
    catalog
    |> List.tryPick (fun (po, name) ->
        if not (List.contains po.Pack enabledPacks) && po.Workflow = wf && String.Equals(name, fileName, StringComparison.Ordinal) then Some po
        else None)

let private installLaneOverlays (target: string) (pipelineHome: string) (packNames: string list) (lanes: Lanes.Lane list) : string list =
    let laneWorkflows = lanes |> List.map (fun l -> l.Workflow)
    let root = LaneOverlays.installedOverlayRoot target
    let shownOf (dst: string) = Path.GetRelativePath(target, dst).Replace('\\', '/')
    let valid =
        [ for po in LaneOverlays.packOverlays pipelineHome packNames do
              match LaneOverlays.packOverlayProblems po with
              | Some o, [] when List.contains po.Workflow laneWorkflows ->
                  yield po, o, Path.Combine(root, po.Workflow, LaneOverlays.installedName o)
              | Some _, [] -> printfn "WARN %s extends '%s', which is not the workflow of a resolved lane; not installed" po.Shown po.Workflow
              | _, ps -> for p in ps do printfn "WARN %s; not installed (reins verify V9)" p ]
    let catalogPacks =
        let d = Path.Combine(pipelineHome, "packs")
        if Directory.Exists d then Directory.GetDirectories(d) |> Array.map (fun p -> Path.GetFileName(p) |> string) |> Array.toList else []
    let catalogOverlays = LaneOverlays.packOverlays pipelineHome catalogPacks
    let catalogBytes = catalogOverlays |> List.map (fun po -> File.ReadAllBytes po.File)
    let sameBytes (a: string) (b: string) = (File.ReadAllBytes a) = (File.ReadAllBytes b)
    let fromCatalog (f: string) =
        let bytes = File.ReadAllBytes f
        catalogBytes |> List.exists (fun c -> c = bytes)
    let installed = LaneOverlays.overlayFiles root |> List.map snd
    let norm (p: string) = Path.GetFullPath p
    let wantedAll = valid |> List.map (fun (_, _, dst) -> norm dst) |> Set.ofList
    // E5: a pack overlay that makes its lane fail the lane rules is not installed (FAIL; apply exits non-zero).
    let refused =
        [ for l in lanes do
              let mine = valid |> List.filter (fun (po, _, _) -> po.Workflow = l.Workflow)
              if not mine.IsEmpty then
                  match Lanes.loadYamlRoot (Path.Combine(l.SourceDir, "workflow.yml")) with
                  | Error _ -> () // verify V9 reports a lane that does not parse
                  | Ok baseRoot ->
                      let kept =
                          installed
                          |> List.filter (fun f -> Path.GetFileName(Path.GetDirectoryName f |> string) = l.Workflow)
                          |> List.filter (fun f -> not (wantedAll.Contains(norm f)) && not (fromCatalog f))
                          |> List.choose (fun f ->
                              match LaneOverlays.parseOverlay (shownOf f) l.Workflow f with
                              | Ok o -> Some o
                              | Error _ -> None)
                      for (o, problems) in refusedOverlays l.DeliversCode baseRoot kept (mine |> List.map (fun (_, o, _) -> o)) do
                          let po, _, dst = mine |> List.find (fun (_, x, _) -> x.Id = o.Id)
                          yield po, dst, problems ]
    let refusedDst = refused |> List.map (fun (_, dst, _) -> norm dst) |> Set.ofList
    let failures =
        [ for (po, _, problems) in refused do
              yield $"""{po.Shown} makes lane '{po.Workflow}' fail V9 and is not installed: {String.Join("; ", problems)}""" ]
    for f in failures do eprintfn "FAIL %s" f
    let expected = valid |> List.filter (fun (_, _, dst) -> not (refusedDst.Contains(norm dst))) |> List.map (fun (po, _, dst) -> po.File, dst)
    let copies, deletes = laneOverlayPlan expected installed sameBytes fromCatalog
    for (src, dst) in copies do
        match Path.GetDirectoryName(dst) with
        | null -> ()
        | dir -> PathSafety.SafeDir.CreateDirectory(dir) |> ignore
        PathSafety.SafeFile.Copy(src, dst, true)
        printfn "OK installed lane overlay %s" (shownOf dst)
    for f in deletes do
        PathSafety.SafeFile.Delete(f)
        if refusedDst.Contains(norm f) then printfn "OK removed lane overlay %s (refused: it makes its lane fail V9)" (shownOf f)
        else printfn "OK removed lane overlay %s (its pack is no longer enabled)" (shownOf f)
    // E15: a user-edited copy of an overlay whose pack is not enabled stays (never deleted) and is still composed.
    let catalogNames =
        catalogOverlays
        |> List.choose (fun po ->
            match LaneOverlays.packOverlayProblems po with
            | Some o, _ -> Some(po, LaneOverlays.installedName o)
            | None, _ -> None)
    for f in installed do
        if File.Exists f && not (wantedAll.Contains(norm f)) && not (fromCatalog f) then
            let wf = Path.GetFileName(Path.GetDirectoryName f |> string)
            match disabledPackOverlayOf catalogNames packNames wf (Path.GetFileName f) with
            | Some po ->
                eprintfn
                    "WARN %s is an edited copy of pack '%s''s overlay (%s), whose pack is not enabled; kept, and it is still active in lane '%s'. Delete it to drop it, or rename its id to make it your own"
                    (shownOf f) po.Pack po.Shown wf
            | None -> ()
    failures

/// Install the resolved lane packages (core, enabled packs, project `.agents/workflows/`; see Lanes.discover)
/// via `specify workflow add` (registers workflow-registry.json). Falls back to a directory copy into
/// `.specify/workflows/<workflow>` when the CLI is unavailable so apply still ships YAML.
let private installLaneWorkflows (target: string) (pipelineHome: string) (packNames: string list) =
    let discovery = Lanes.discover pipelineHome packNames (Some target)
    // A catalog without any lane.yml yet (pre-014 data) still ships its core workflow packages.
    let packages =
        if not discovery.Lanes.IsEmpty then
            discovery.Lanes |> List.map (fun l -> l.Workflow, l.SourceDir)
        else
            let coreRoot = Path.Combine(pipelineHome, "core", "workflows")
            if Directory.Exists(coreRoot) then
                Directory.GetDirectories(coreRoot)
                |> Array.filter (fun d -> File.Exists(Path.Combine(d, "workflow.yml")))
                |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
                |> Array.map (fun d -> Path.GetFileName(d), d)
                |> Array.toList
            else
                []
    // I3/I4: a lane package (above all a project one, `.agents/workflows/<id>/`) that fails the lane check is not
    // installed (FAIL; the verify that ends apply FAILs it too, so apply exits 1). An installed copy stays as it was.
    let laneFailures =
        [ for l in discovery.Lanes do
              match Verify.lanePackageProblems true l with
              | [] -> ()
              | ps -> yield l.Workflow, $"""lane '{l.Lane}' ({Lanes.layerName l.Layer} {Verify.laneSourceShown l}) fails the lane check and is not installed: {String.Join("; ", ps)} ({Verify.laneSourceRemedy l})""" ]
    for (_, f) in laneFailures do eprintfn "FAIL %s" f
    let refusedWorkflows = laneFailures |> List.map fst |> Set.ofList
    // I4/Q8: a project or pack lane package that overrides a lane id of a lower layer is named (only when it passes).
    for l in discovery.Lanes |> List.filter (fun l -> l.Layer <> Lanes.Core && not (refusedWorkflows.Contains l.Workflow)) do
        match discovery.Packages |> List.tryFind (fun p -> p.Lane = l.Lane && p.Layer <> l.Layer && (p.Layer = Lanes.Core || l.Layer = Lanes.Project)) with
        | Some p -> printfn "INFO %s lane package %s overrides the %s lane '%s' (it passes the same lane check, I4)" (Lanes.layerName l.Layer) (Verify.laneSourceShown l) (Lanes.layerName p.Layer) l.Lane
        | None -> ()
    // R16: a project lane package the previous apply installed (registry.json lists it as layer project) and that is
    // gone now: its copy under `.specify/workflows/` is removed; when the id now resolves to a catalog lane, the old
    // copy is removed first so the catalog lane is installed clean.
    let previousProject =
        Lanes.tryReadRegistryLanes target
        |> Option.defaultValue []
        |> List.filter (fun l -> l.Layer = Lanes.Project && LaneOverlays.overlayIdPattern.IsMatch l.Workflow && not (LaneOverlays.reservedWorkflowIds.Contains l.Workflow))
    for old in previousProject do
        let stillProject = discovery.Lanes |> List.exists (fun l -> l.Workflow = old.Workflow && l.Layer = Lanes.Project)
        let dir = Path.Combine(target, ".specify", "workflows", old.Workflow)
        if not stillProject && Directory.Exists dir && not (refusedWorkflows.Contains old.Workflow) then
            PathSafety.SafeDir.Delete(dir, true)
            let now = discovery.Lanes |> List.exists (fun l -> l.Workflow = old.Workflow)
            if now then printfn "OK removed .specify/workflows/%s (its project lane package is gone; the catalog lane is installed in its place)" old.Workflow
            else printfn "OK removed .specify/workflows/%s (its project lane package .agents/workflows/ was deleted)" old.Workflow
    let packages = packages |> List.filter (fun (wf, _) -> not (refusedWorkflows.Contains wf))
    if not packages.IsEmpty then
        let dstRoot = Path.Combine(target, ".specify", "workflows")
        ensureDir dstRoot
        let mutable usedCli = false
        for (workflow, src) in packages do
            let dst = Path.Combine(dstRoot, workflow)
            let added, output = trySpecifyWorkflowAdd target src
            if added then
                usedCli <- true
            else
                recCopyDirectory src dst
                if engineRejectsCustomStepType (laneHasAgentStep src) output then
                    printfn "OK %s: has type: agent steps; the engine's workflow add does not validate custom step types, so the tool installed the lane itself" workflow
                else
                    printfn "WARN specify workflow add unavailable — copied %s into .specify/workflows/ (run: specify workflow add %s)" workflow src
        if usedCli then
            printfn "OK lane workflows registered via specify workflow add"
    // Since D every lane runs on agent steps (T096): the `agent` step type is always installed, and the variant
    // file an install made before D may hold is removed (the lane's workflow.yml is the agent-step lane).
    let stepDst = Path.Combine(target, ".specify", "workflows", "steps", "agent")
    let stepSrc = Path.Combine(pipelineHome, "speckit-tools", "steps", "agent")
    let wfRoot = Path.Combine(target, ".specify", "workflows")
    let variants =
        if Directory.Exists(wfRoot) then
            Directory.GetDirectories(wfRoot)
            |> Array.map (fun d -> Path.Combine(d, agentVariantFile))
            |> Array.filter File.Exists
            |> Array.sort
            |> Array.toList
        else
            []
    let plan = laneInstallPlan (Directory.Exists(stepSrc)) variants
    for v in plan.RemoveVariants do
        PathSafety.SafeFile.Delete(v)
        printfn "OK removed %s (the lane's workflow.yml runs on agent steps since D)" (Path.GetRelativePath(target, v).Replace('\\', '/'))
    if plan.InstallAgentStep then
        if Directory.Exists(stepDst) then PathSafety.SafeDir.Delete(stepDst, true)
        recCopyDirectory stepSrc stepDst
        printfn "OK installed the agent step type into .specify/workflows/steps/agent/"
    (laneFailures |> List.map snd) @ installLaneOverlays target pipelineHome packNames discovery.Lanes

/// PostToolUse matcher (follow-up decision 3), from tools.yml data: the edit tools, the host search tools
/// when a `host-search` code-search tool is declared, `Bash` when a code-search tool names an executable,
/// and MCP tools whose server name contains a code-search tool id (`-` matches `-` or `_`). Anchored regex.
let postToolMatcher (tools: Tools.ToolReq list) : string =
    let cs = tools |> List.filter (fun t -> t.Kind = "code-search" && t.Layer.IsSome)
    let hasExe (t: Tools.ToolReq) =
        t.Version.IsSome
        || (match t.Probe with Some(Tools.Argv(_ :: _, _)) -> true | _ -> false)
        || not t.ProbeByHost.IsEmpty
    let names =
        [ yield! Settings.editToolsMatcher.Split('|')
          if cs |> List.exists (fun t -> t.Id = "host-search") then yield! Settings.hostSearchTools
          if cs |> List.exists hasExe then yield "Bash" ]
    // Spec 019: the tools whose output can carry secret material (the post-tool hook warns on a built-in pattern hit).
    let secretSources = [ "Bash"; "Read"; "Grep"; "WebFetch" ] |> List.filter (fun n -> not (List.contains n names))
    "^(" + String.Join("|", names @ secretSources @ [ "mcp__.*" ]) + ")$"

/// Write one user-edited pack overlay section of `agent` (found in `shown`, a project-relative path) to
/// `.agents/instructions/migrated-<pack>-<agent>.md` and list that file in the instructions index (T080).
let private migrateSection (target: string) (pipelineHome: string) (agent: string) (shown: string) (sec: OverlayMigrate.RemovedSection) =
        let instrDir = Path.Combine(target, ".agents", "instructions")
        let addIndexRow (file: string) (row: string) =
            let indexPath = Path.Combine(instrDir, "INDEX.md")
            let text =
                if File.Exists indexPath then
                    File.ReadAllText indexPath
                else
                    let tpl = Path.Combine(pipelineHome, "core", "skills", "agent-reconcile", "templates", "INDEX.md")
                    if File.Exists tpl then File.ReadAllText tpl else "# Project instructions\n\n| File | Audience | Summary |\n|------|----------|---------|\n"
            if not (text.Contains file) then
                let eol = if text.Contains "\r\n" then "\r\n" else "\n"
                let lines = text.Replace("\r\n", "\n").Split('\n') |> Array.filter (fun l -> not (l.StartsWith("| _(add rows")))
                let lastRow = lines |> Array.tryFindIndexBack (fun l -> l.StartsWith "|")
                let updated =
                    match lastRow with
                    | Some i -> Array.concat [ lines[0..i]; [| row |]; lines[i + 1 ..] ]
                    | None -> Array.append lines [| row |]
                PathSafety.SafeFile.WriteAllText(indexPath, String.Join(eol, updated))
        let rel, row = OverlayMigrate.migratedFile sec.Pack agent
        let dst = Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar))
        ensureDir instrDir
        let block = $"## {sec.Pack} overlay (migrated from {shown})\n\n{sec.Body}\n"
        if File.Exists dst then
            let prev = File.ReadAllText dst
            if not (prev.Contains sec.Body) then PathSafety.SafeFile.WriteAllText(dst, prev.TrimEnd() + "\n\n" + block)
        else
            PathSafety.SafeFile.WriteAllText(dst, $"# Migrated {sec.Pack} overlay edits for {agent}\n\nUser-edited text of a pack overlay that apply no longer appends. Review it and merge what is still needed.\n\n" + block)
        addIndexRow (Path.GetFileName dst) row
        eprintfn "WARN user-edited '## %s overlay' section of %s moved to %s (review and merge)" sec.Pack shown rel

let private catalogPackDirs (pipelineHome: string) =
    let packsRoot = Path.Combine(pipelineHome, "packs")
    if Directory.Exists packsRoot then
        Directory.GetDirectories packsRoot |> Array.map Path.GetFileName |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Array.toList
    else
        []

let private overlayHashes (pipelineHome: string) =
    OverlayMigrate.loadCatalogHashes (Path.Combine(pipelineHome, "core", "migrations", "pack-overlays.yml"))

/// Overlay migration (T080, FR-037): the former overlay append step left `## <pack> overlay` sections in installed
/// agent files, also after the user's `## local overlay`. Strip them from every `.agents/agents/*.md`; text the
/// user edited goes to `.agents/instructions/migrated-<pack>-<agent>.md` (listed in the instructions index).
let private migrateInstalledOverlays (target: string) (pipelineHome: string) =
    let agentsDir = Path.Combine(target, ".agents", "agents")
    let packNames = catalogPackDirs pipelineHome
    if Directory.Exists agentsDir && not packNames.IsEmpty then
        let hashes = overlayHashes pipelineHome
        for file in Directory.GetFiles(agentsDir, "*.md") |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
            let content = File.ReadAllText file
            let stripped, removed = OverlayMigrate.stripInstalled hashes packNames content
            if not removed.IsEmpty then
                PathSafety.SafeFile.WriteAllText(file, stripped)
                let agent = Path.GetFileNameWithoutExtension file
                for sec in removed do
                    match OverlayMigrate.classify hashes sec with
                    | OverlayMigrate.Catalog ->
                        printfn "OK removed the appended '## %s overlay' section from .agents/agents/%s.md (now the %s-* module)" sec.Pack agent sec.Pack
                    | OverlayMigrate.UserEdited -> migrateSection target pipelineHome agent $".agents/agents/{agent}.md" sec

/// Leftovers of an install made before increment C (D1, D2, D11; LegacyCleanup.fs): `run_only` skills, modules and
/// host-less support folders in host skill directories, skills of dropped packs, and host copies made by the old
/// copy-mode sync. Runs before the user-artifact detection, so removed leftovers are never stashed and restored.
let private cleanLegacy (target: string) (pipelineHome: string) (previousHome: string option) (packNames: string list) (hosts: string list) =
    let allPacks = catalogPackDirs pipelineHome
    let all, _ = SkillMeta.load pipelineHome None allPacks Roles.vocabulary
    let mustLeave =
        all
        |> List.filter (fun e ->
            (not e.Support && e.Class = SkillMeta.classRunOnly) || SkillMeta.isModule e || (e.Support && not (SkillMeta.supportInHost all e)))
        |> List.map (fun e -> e.Name)
        |> Set.ofList
    let mine, _ = SkillMeta.load pipelineHome (Some target) packNames Roles.vocabulary
    let expected =
        mine
        |> List.filter (fun e ->
            (not e.Support && not (SkillMeta.isModule e) && e.Class = SkillMeta.classUserCommand)
            || (e.Support && SkillMeta.supportInHost mine e))
        |> List.map (fun e -> e.Name)
        |> Set.ofList
    // A host copy is removed only when sync can link it again in this command; without PowerShell sync cannot
    // run, so every host keeps its copies (pack sections are still stripped) and the user is told.
    // N2: and only when a dry run of the sync (`sync-to-host.ps1 -Check`, no writes) passes now.
    let syncable = syncCanRun pipelineHome target hosts
    if not syncable then
        eprintfn "WARN the host sync cannot run here (PowerShell missing or its dry check failed), so the host folders are left as they are; fix pwsh, then run: reins update"
    // D14: whole-folder links the old sync made for a host that is not installed now (exact pattern only).
    PathSafety.removeOldHostFolderLinks target hosts (fun s -> printfn "%s" s) (fun s -> eprintfn "%s" s)
    LegacyCleanup.run
        { Target = target
          Catalog = pipelineHome
          History = History.load pipelineHome
          Expected = expected
          MustLeave = mustLeave
          SyncedHosts = hosts
          HostChanges = syncable
          PackNames = allPacks
          OverlayHashes = overlayHashes pipelineHome
          MigrateSection = fun agent shown sec -> migrateSection target pipelineHome agent shown sec
          PreviousHome =
            previousHome
            |> Option.filter (fun h -> Directory.Exists h && not (String.Equals(Path.GetFullPath h, Path.GetFullPath pipelineHome, StringComparison.Ordinal)))
          Out = fun s -> printfn "%s" s
          Err = fun s -> eprintfn "%s" s }

/// N3: the errors that must stop apply before any change (SkillMeta of the catalog, enabled packs and the project).
let validateBeforeChanges (pipelineHome: string) (target: string) (packNames: string list) : string list =
    let _, errors = SkillMeta.load pipelineHome (Some target) packNames Roles.vocabulary
    errors

/// Skill names the user-artifact detection must not offer as overlays: every catalog name (any pack, also
/// recorded versions) and the project's own skills of `.agents/custom/skills.yml` (tool-known, D16).
let toolKnownSkillNames (target: string) (pipelineHome: string) : string list =
    let project, _ = SkillMeta.load pipelineHome (Some target) [] Roles.vocabulary
    (History.knownSkillNames pipelineHome (History.load pipelineHome) |> Set.toList)
    @ (project |> List.filter (fun e -> e.Layer = "project") |> List.map (fun e -> e.Name))

let extractAssets
    (target: string)
    (pipelineHome: string)
    (previousHome: string option)
    (recommendationPath: string)
    (force: bool)
    (overlayFlags: OverlayPreserve.OverlayCliFlags)
    (hostArg: string option)
    =
    // N1: guard the project root and drop links that leave it before anything is read or written.
    PathSafety.setRoot target
    PathSafety.repairLinks target (LegacyCleanup.managedHostEntry target pipelineHome) (fun s -> eprintfn "%s" s) |> ignore
    let recText = File.ReadAllText(recommendationPath)
    let recRoot = readJsonObject recommendationPath
    let overrides = readManifestOverrides target
    let coreAgents = Recommend.coreAgents pipelineHome
    let disabled = Collections.Generic.HashSet<string>(overrides.AgentsDisable, StringComparer.OrdinalIgnoreCase)
    let enabledAgents =
        getEnabledAgents recRoot @ overrides.AgentsExtra
        |> List.distinct
        |> List.filter (fun a -> not (disabled.Contains(a)))
    // Catalog agents are copied from core/; unknown names stay in the manifest for
    // user-authored `.agents/agents/<name>.md` files (never hard-fail update/apply).
    let catalogAgents = enabledAgents |> List.filter (fun a -> List.contains a coreAgents)
    let customAgents = enabledAgents |> List.filter (fun a -> not (List.contains a coreAgents))
    for name in customAgents do
        eprintfn
            "WARN recommendation agents: unknown agent '%s' (kept). Run /agent-reconcile to map a catalog replacement or extract .agents/instructions/"
            name
    if not customAgents.IsEmpty then
        eprintfn "WARN hint: pwsh .agents/skills/agent-reconcile/scripts/list-custom-agents.ps1"
    let packNames = (getPackNames recRoot @ overrides.PacksExtra) |> List.distinct
    let packFeatures packName =
        let fromManifest =
            overrides.Features |> List.tryFind (fun (p, _) -> p = packName) |> Option.map snd |> Option.defaultValue []
        (getPackFeatures recRoot packName @ fromManifest) |> List.distinct
    let ownedSkills = packageOwnedSkillNames pipelineHome packNames
    let hostSet = Collections.Generic.HashSet<string>(hostSourceDirs pipelineHome packNames, StringComparer.OrdinalIgnoreCase)
    let ownedFull =
        OverlayPreserve.buildPackageOwned
            pipelineHome
            (catalogSkillNames pipelineHome @ toolKnownSkillNames target pipelineHome)
            coreAgents
            catalogAgents
            packNames
    let conflicts = ResizeArray<string>()
    let hosts =
        let fromRec () =
            let arr =
                match recRoot.TryGetProperty("hosts") with
                | true, a when a.ValueKind = JsonValueKind.Array -> a.EnumerateArray() |> Seq.choose (fun e -> e.GetString() |> Option.ofObj) |> Seq.toList
                | _ -> []
            if not arr.IsEmpty then arr
            else
                match recRoot.TryGetProperty("host") with
                | true, h when h.ValueKind = JsonValueKind.String -> [ h.GetString() ]
                | _ -> []
        match hostArg with
        | Some _ -> HostDetect.resolveHosts target hostArg |> List.map HostDetect.hostToString
        | None ->
            match HostDetect.hostsFromManifest target with
            | [] ->
                match fromRec () with
                | [] -> HostDetect.detectHosts target |> List.map HostDetect.hostToString
                | r -> r
            | m -> m |> List.map HostDetect.hostToString

    // N3: validation first, then changes. A skill metadata error (catalog, enabled packs, project skills.yml) stops
    // apply before anything is removed or written. Agent/role resolution errors are reported after apply (they
    // depend on the agent files apply writes).
    match validateBeforeChanges pipelineHome target packNames with
    | [] -> ()
    | errors ->
        for e in errors do eprintfn "ERROR %s" e
        raise (InvalidOperationException($"apply stopped before any change: {errors.Length} skill metadata error(s); fix them, then run apply again"))
    cleanLegacy target pipelineHome previousHome packNames hosts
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

    for scriptName in [ "sync-to-host"; "verify-pipeline"; "dashboard"; "session-ui"; "tools-check" ] do
        let ext = scriptExtension ()
        copyFileIfExists
            (Path.Combine(pipelineHome, "scripts", scriptName + ext))
            (Path.Combine(target, ".agents", "scripts", scriptName + ext))

    let libSrc = Path.Combine(pipelineHome, "scripts", "lib")
    let libDst = Path.Combine(target, ".agents", "scripts", "lib")
    if Directory.Exists(libSrc) then
        recCopyDirectory libSrc libDst

    migrateInstalledOverlays target pipelineHome

    for agent in catalogAgents do
        let src = Path.Combine(pipelineHome, "core", "agents", $"{agent}.md")
        let dst = Path.Combine(target, ".agents", "agents", $"{agent}.md")
        if OverlayPreserve.shouldSkipCatalogWrite decision artifacts OverlayPreserve.Agent agent force then
            ()
        else
            let preserveLocal = decision.Mode = OverlayPreserve.Preserve
            OverlayPreserve.copyAgentPreservingLocal src dst preserveLocal

    // Custom / unknown agents listed in the recommendation stay enabled in the manifest;
    // existing `.agents/agents/<name>.md` files are never deleted here.

    for skill in coreHostSkillNames pipelineHome do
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
        let features = packFeatures packName
        applyPack target pipelineHome packName features force ownedSkills decision artifacts conflicts hostSet


    let overlayFailures = installLaneWorkflows target pipelineHome packNames

    archiveAgents target enabledAgents decision artifacts
    updateManifestReady target pipelineHome recRoot recText hosts packNames enabledAgents
    // Hooks (T048, T096): ours only, add-only; a project whose hosts read the file no more loses ours (the user's entries stay).
    for line in installHooks target hosts (Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json"))) (fun () -> postToolMatcher (Tools.load pipelineHome packNames target).Tools) do
        printfn "%s" line
    writePackLock target pipelineHome packFeatures packNames

    match OverlayPreserve.runPostApplyRestore target decision artifacts stash with
    | Some err ->
        eprintfn "%s" err
        raise (InvalidOperationException(err))
    | None -> ()

    // Spec Kit, every host first, then the presets and their text in each host's commands. After the manifest is written
    // (the tracker decides which presets apply) and after the restore above. Warns; never hard-fails apply.
    SpecKitPackages.syncProject target pipelineHome hosts

    // Restored user agents come back from the stash as they were: strip their appended pack sections too.
    migrateInstalledOverlays target pipelineHome
    // After restore: user agents brought back into .agents/agents/ take part in role resolution.
    let nonNull (items: (string | null) list) : string list =
        [ for i in items do
              match i with
              | null -> ()
              | s -> yield s ]
    let registry =
        Roles.writeRegistry pipelineHome target (nonNull packNames) (Some(nonNull enabledAgents)) (nonNull overrides.AgentsDisable)
    printfn
        "OK wrote .agents/registry.json (%d lane(s), %d role(s), %d error(s))"
        registry.Discovery.Lanes.Length
        registry.Resolution.Roles.Length
        registry.Errors.Length
    // R9: a project agent without `roles:` (roles_default) is reported once, by the verify that ends apply/update.
    for e in registry.Errors |> List.filter (fun e -> not (e.StartsWith("roles_default:", StringComparison.Ordinal))) do
        eprintfn "WARN registry %s" e
    placePerAgent target pipelineHome registry

    if conflicts.Count > 0 then
        for c in conflicts do
            eprintfn "ERROR %s" c
        raise (
            InvalidOperationException(
                $"Catalog refresh blocked by {conflicts.Count} .hand-added skill conflict(s) under --discard-user (see ERROR above); nothing of yours was deleted. Run without --discard-user to keep them, or with --discard-user --force to install the catalog copies."
            )
        )
    // E5: a refused pack overlay was printed as FAIL and not copied. Apply does not stop here (sync and, in update,
    // the settings restore still run); the verify that ends apply/update FAILs V9 on that overlay, so the command
    // exits non-zero like any other FAIL.
    if not overlayFailures.IsEmpty then
        eprintfn "FAIL apply refused %d lane package(s) or pack lane overlay(s) that fail the lane check (see FAIL above); fix the lane package or disable the pack, then run apply again" overlayFailures.Length

/// U6 (pure): the entries of `wanted` a `.gitignore` text does not list yet (a line equal to the entry, a leading `/`
/// and trailing `/` ignored, or a `**/` form).
let missingIgnores (gitignore: string) (wanted: string list) : string list =
    let norm (s: string) = s.Trim().TrimStart('/').TrimEnd('/').Replace("**/", "")
    let lines = gitignore.Replace("\r\n", "\n").Split('\n') |> Array.map norm |> Set.ofArray
    wanted |> List.filter (fun w -> not (lines.Contains(norm w)))

/// U6: add (never remove or reorder) the entries of `wanted` that the project's git does not ignore yet. An entry git
/// already ignores (another pattern, the user's global ignore) is left out. Returns the lines to print.
let ensureIgnored (target: string) (wanted: string list) : string list =
    try
        let path = Path.Combine(target, ".gitignore")
        let text = if File.Exists path then File.ReadAllText path else ""
        let ignoredByGit (entry: string) =
            match Tools.resolveExecutable "git" with
            | Some git when Directory.Exists(Path.Combine(target, ".git")) || File.Exists(Path.Combine(target, ".git")) ->
                let probe = if entry.EndsWith("/") then entry + "x" else entry
                (Tools.runArgv git [ "check-ignore"; "-q"; "--no-index"; "--"; probe ] target 5000).ExitCode = Some 0
            | _ -> false
        // an exception (`!`) goes with its line, and never into a file that ignores the same by a line of its own
        let isException (e: string) = e.StartsWith('!')
        let missing = missingIgnores text wanted
        let lines = missing |> List.filter (fun e -> not (isException e || ignoredByGit e))
        let hasLine (e: string) = let line = e.Substring(1).TrimEnd '/' in List.contains line lines || (missingIgnores text [ line ]).IsEmpty
        let add = missing |> List.filter (fun e -> List.contains e lines || (isException e && hasLine e))
        if add.IsEmpty then []
        else
            let prefix = if text.Length = 0 || text.EndsWith("\n") then "" else "\n"
            PathSafety.SafeFile.AppendAllText(path, prefix + String.Join("\n", add) + "\n")
            [ $"""OK .gitignore: added {String.Join(", ", add)} (engine run state and local host settings are never committed)""" ]
    with ex -> [ $"WARN .gitignore not updated: {ex.Message}" ]

/// U6 + spec 016 FR-034: what `apply` and `update` keep out of git.
let ignoreEntries =
    [ ".specify/workflows/runs/"; ".claude/settings.local.json"; ".agents/memory/"; ".codesearch.db/"
      // what a write that was cut off leaves (`PathSafety.becomes`); it can hold the keys of `.mcp.json`
      "*.json." + String('?', 32) + ".tmp"
      // a folder with such a name is somebody's
      "!*.json." + String('?', 32) + ".tmp/" ]

/// `apply` and `update` read these and write them back: one that is there and cannot be read stops them before the first write.
let stopWhenUnreadable (verb: string) (target: string) : unit =
    Settings.stopWhenUnreadable verb target (Settings.jsonSettings @ [ SpecKitBackup.stateFile ])
    RunGuard.markerFault target |> Option.iter (fun e -> raise (InvalidOperationException $"{verb} stopped before any change: {e}"))

/// `runApply` for `update`: `previousHome` is the project's `pipeline.home` before update re-homed it (E3).
let runApplyWith
    (previousHome: string option)
    (target: string)
    (pipelineHome: string)
    (fromPath: string option)
    (force: bool)
    (overlayFlags: OverlayPreserve.OverlayCliFlags)
    (hostArg: string option)
    =
    stopWhenUnreadable "apply" target
    let recommendationPath =
        match fromPath with
        | Some p -> p
        | None -> Path.Combine(target, ".agents", "pipeline.recommendation.json")

    if not (File.Exists(recommendationPath)) then
        raise (FileNotFoundException($"Recommendation not found: {recommendationPath}. Run /pipeline-adapt (or reins recommend) first."))

    match Recommend.validateFile pipelineHome recommendationPath with
    | [] -> ()
    | errors ->
        for e in errors do eprintfn "ERROR recommendation %s" e
        raise (InvalidOperationException($"Invalid recommendation ({errors.Length} error(s)). Fix it with: reins recommend ..."))

    // P2 (X3): the legacy cut-off of this project, written once: runs on disk now stay resumable as legacy runs; any
    // run without a lock started later is refused.
    match RunGuard.ensureMarker target DateTime.UtcNow with
    | Error e -> raise (InvalidOperationException e)
    | Ok _ -> ()
    extractAssets target pipelineHome previousHome recommendationPath force overlayFlags hostArg
    // U6: engine run state and Claude Code's local settings are never committed (and `git clean -fd` keeps them).
    for line in ensureIgnored target ignoreEntries do printfn "%s" line
    // Spec 019: the git pre-commit secret scan, for every host (a user's hook is chained, never overwritten; a hook
    // manager or core.hooksPath is left alone with a WARN and the line to add).
    for line in Secrets.installPreCommit target do
        if line.StartsWith("WARN", StringComparison.Ordinal) then eprintfn "%s" line else printfn "%s" line
    // Spec 019 (F2): the first snapshot of the human's allowlist, after the manifest is written; an existing snapshot is
    // never refreshed here (only `reins secrets accept`, run by the human, does that).
    for line in Secrets.ensureSnapshot target (if previousHome.IsSome then "update" else "apply") DateTime.UtcNow do
        if line.StartsWith("WARN", StringComparison.Ordinal) then eprintfn "%s" line else printfn "%s" line
    printfn "OK applied recommendation from %s" recommendationPath
    // Auto-register workspace in machine-global hub registry
    try
        // spec 021 (FR-028): a session copy is no workspace of its own, its sessions are shown under its workspace
        // `update` does it itself, at its end
        if previousHome.IsNone && (Repos.workspaceOfCopy target).IsNone then Agentic.Tool.Registry.register target "apply" None |> ignore
    with ex ->
        eprintfn "WARN registry register failed: %s" ex.Message
    0

let runApply
    (target: string)
    (pipelineHome: string)
    (fromPath: string option)
    (force: bool)
    (overlayFlags: OverlayPreserve.OverlayCliFlags)
    (hostArg: string option)
    =
    runApplyWith None target pipelineHome fromPath force overlayFlags hostArg
