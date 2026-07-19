module Agentic.Tool.Apply

open System
open System.IO
open System.Text.Json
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

let private alwaysSkills = [ "sdlc-orchestrator"; "checkpoint"; "code-search"; "codesearch-install"; "spec-kit"; "grill-with-docs"; "grilling"; "domain-modeling"; "grill-me"; "editorconfig-install"; "project-intake"; "openapi-contract"; "graphql-contract"; "grpc-contract"; "api-local-test"; "azure-devops-cli" ]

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

let private applyPack (target: string) (pipelineHome: string) (packName: string) (features: string list) =
    let packDir = Path.Combine(pipelineHome, "packs", packName)
    if not (Directory.Exists(packDir)) then
        ()
    else
        let rulesDir = Path.Combine(packDir, "rules")
        if Directory.Exists(rulesDir) then
            recCopyDirectory rulesDir (Path.Combine(target, ".agents", "rules"))

        let skillsDir = Path.Combine(packDir, "skills")
        if Directory.Exists(skillsDir) then
            recCopyDirectory skillsDir (Path.Combine(target, ".agents", "skills"))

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
                                copyFileIfExists ruleFile (Path.Combine(target, ".agents", "rules", $"{ruleName}.mdc"))
                        if feat.TryGetProperty("skills") |> fst then
                            for skill in feat.GetProperty("skills").EnumerateArray() do
                                let skillName = skill.GetString()
                                let skillSrc = Path.Combine(skillsDir, skillName)
                                if Directory.Exists(skillSrc) then
                                    recCopyDirectory skillSrc (Path.Combine(target, ".agents", "skills", skillName))

let private archiveAgents (target: string) (enabled: string list) =
    let archiveDir = Path.Combine(target, ".agents", "archive")
    ensureDir archiveDir
    let agentsDir = Path.Combine(target, ".agents", "agents")
    if Directory.Exists(agentsDir) then
        for file in Directory.GetFiles(agentsDir, "*.md") do
            let name = Path.GetFileNameWithoutExtension(file)
            if not (List.contains name enabled) then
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

let private updateManifestReady (target: string) (pipelineHome: string) (recRoot: JsonElement) (host: string) (packs: string list) (agents: string list) =
    let manifestPath = Path.Combine(target, "pipeline.manifest.json")
    let existing =
        if File.Exists(manifestPath) then readJsonObject manifestPath else JsonDocument.Parse("{}").RootElement

    let gates = gatePaths host
    let buildCmd =
        if recRoot.TryGetProperty("build") |> fst then
            recRoot.GetProperty("build").GetProperty("command").GetString()
        elif existing.TryGetProperty("build") |> fst then
            existing.GetProperty("build").GetProperty("command").GetString()
        else
            ""

    let testCmd =
        if recRoot.TryGetProperty("test") |> fst then
            recRoot.GetProperty("test").GetProperty("command").GetString()
        elif existing.TryGetProperty("test") |> fst then
            existing.GetProperty("test").GetProperty("command").GetString()
        else
            ""

    let formatCmd =
        if recRoot.TryGetProperty("format") |> fst then
            recRoot.GetProperty("format").GetProperty("command").GetString()
        elif existing.TryGetProperty("format") |> fst then
            existing.GetProperty("format").GetProperty("command").GetString()
        else
            ""

    let trackerType =
        if recRoot.TryGetProperty("tracker") |> fst then
            recRoot.GetProperty("tracker").GetProperty("type").GetString()
        else
            "beads"

    let prType =
        if recRoot.TryGetProperty("pr") |> fst then
            recRoot.GetProperty("pr").GetProperty("type").GetString()
        else
            "manual"

    let projectName =
        if existing.TryGetProperty("project") |> fst then
            existing.GetProperty("project").GetProperty("name").GetString()
        else
            DirectoryInfo(target).Name

    let packsJson = packs |> List.map (fun p -> $"\"{p}\"") |> String.concat ", "
    let agentsJson = agents |> List.map (fun a -> $"\"{a}\"") |> String.concat ", "
    let lastRun = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
    let catalogVersion = readCatalogVersion pipelineHome

    let content =
        $"""
{{
  "pipeline_version": "1",
  "catalog_version": "{catalogVersion}",
  "status": "ready",
  "host": "{host}",
  "catalog_home": ".agents/pipeline.home",
  "recommendation": ".agents/pipeline.recommendation.json",
  "project": {{ "name": "{projectName}", "default_lane": "full" }},
  "tracker": {{ "type": "{trackerType}", "prefix": "task" }},
  "pr": {{ "type": "{prType}", "org": "", "project": "", "repo": "", "target_branch": "main", "branch_prefix": {{ "feature": "feature/", "fix": "fix/", "chore": "chore/" }} }},
  "build": {{ "command": "{buildCmd}" }},
  "test": {{ "command": "{testCmd}" }},
  "format": {{ "command": "{formatCmd}" }},
  "dotgraph": {{ "toolVersion": "0.3.0", "snapshot": ".dotgraph.json" }},
  "artifacts": {{
    "intake": "docs/sdlc/requirements/INTAKE-{{id}}.md",
    "requirements": "docs/sdlc/requirements/REQ-{{id}}-{{slug}}.md",
    "sdd": "docs/sdlc/design/SDD-{{id}}-{{slug}}.md",
    "tdd": "docs/sdlc/design/TDD-{{id}}-{{slug}}.md",
    "plan": "docs/sdlc/design/IMPLEMENTATION-PLAN-{{id}}.md",
    "adr": "docs/sdlc/adr/{{n}}-{{slug}}.md",
    "test_report": "docs/sdlc/test-reports/TEST-{{id}}-{{slug}}.md",
    "openapi": "docs/sdlc/api/OAPI-{{id}}-{{slug}}.yaml",
    "openapi_brief": "docs/sdlc/api/OAPI-{{id}}-{{slug}}-brief.md",
    "graphql": "docs/sdlc/api/GQL-{{id}}-{{slug}}.graphql",
    "graphql_brief": "docs/sdlc/api/GQL-{{id}}-{{slug}}-brief.md",
    "grpc_proto": "docs/sdlc/api/GRPC-{{id}}-{{slug}}.proto",
    "grpc_brief": "docs/sdlc/api/GRPC-{{id}}-{{slug}}-brief.md"
  }},
  "gates": {{
    "requirements": "{gates.requirements}",
    "design": "{gates.design}",
    "tasks": "{gates.tasks}",
    "dev": "{gates.dev}",
    "test": "{gates.test}"
  }},
  "checkpoints": {{ "dir": "_code_agent" }},
  "packs": [{packsJson}],
  "packs_extra": [],
  "agents": [{agentsJson}],
  "agents_extra": [],
  "agents_disable": [],
  "features": {{}},
  "graphify": {{ "out": "graphify-out" }},
  "adapt": {{ "last_run": "{lastRun}", "catalog_version": "{catalogVersion}" }}
}}
"""
    File.WriteAllText(manifestPath, content)

let extractAssets (target: string) (pipelineHome: string) (recommendationPath: string) =
    let recRoot = readJsonObject recommendationPath
    let enabledAgents = getEnabledAgents recRoot
    let packNames = getPackNames recRoot
    let host =
        if recRoot.TryGetProperty("host") |> fst then
            recRoot.GetProperty("host").GetString()
        else
            "cursor"

    ensureDir (Path.Combine(target, ".agents", "agents"))
    ensureDir (Path.Combine(target, ".agents", "skills"))
    ensureDir (Path.Combine(target, ".agents", "rules"))
    ensureDir (Path.Combine(target, ".agents", "archive"))

    recCopyDirectory (Path.Combine(pipelineHome, "core", "rules")) (Path.Combine(target, ".agents", "rules"))

    copyFileIfExists
        (Path.Combine(pipelineHome, "core", "SKILL.md"))
        (Path.Combine(target, ".agents", "SKILL.md"))

    for scriptName in [ "sync-to-host"; "verify-pipeline" ] do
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
        copyFileIfExists src dst

    for skill in alwaysSkills do
        let src = Path.Combine(pipelineHome, "core", "skills", skill)
        let dst = Path.Combine(target, ".agents", "skills", skill)
        recCopyDirectory src dst

    copyFileIfExists
        (Path.Combine(pipelineHome, "core", "packs", "registry.json"))
        (Path.Combine(target, ".agents", "packs", "registry.json"))

    for packName in packNames do
        let features = getPackFeatures recRoot packName
        applyPack target pipelineHome packName features

    archiveAgents target enabledAgents
    updateManifestReady target pipelineHome recRoot host packNames enabledAgents

let runApply (target: string) (pipelineHome: string) (fromPath: string option) =
    let recommendationPath =
        match fromPath with
        | Some p -> p
        | None -> Path.Combine(target, ".agents", "pipeline.recommendation.json")

    if not (File.Exists(recommendationPath)) then
        raise (FileNotFoundException($"Recommendation not found: {recommendationPath}. Run '.agents adapt' first."))

    extractAssets target pipelineHome recommendationPath
    printfn "OK applied recommendation from %s" recommendationPath
    0
