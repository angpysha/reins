module Agentic.Tool.Recommend

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.PipelineHome
open Agentic.Tool.HostDetect

/// Core agent names, scanned from `<catalog>/core/agents/*.md`.
let coreAgents (pipelineHome: string) = Roles.coreAgentNames pipelineHome

let codeSearchBackends = [ "serena"; "codesearch"; "mcp-codebase-search"; "none" ]
let private trackers = [ "beads"; "azure-devops"; "github"; "none" ]
let private prTypes = [ "manual"; "github"; "azure-devops" ]
let private confidences = [ "high"; "medium"; "low" ]

let private splitList (value: string) =
    value.Split([| ',' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun s -> s.Trim())
    |> Array.filter (fun s -> s <> "")
    |> Array.distinct
    |> Array.toList

let availablePacks (pipelineHome: string) =
    let dir = Path.Combine(pipelineHome, "packs")
    if Directory.Exists(dir) then
        Directory.GetDirectories(dir)
        |> Array.filter (fun d -> File.Exists(Path.Combine(d, "pack.json")))
        |> Array.map Path.GetFileName
        |> Array.sort
        |> Array.toList
    else
        []

let private packFeatures (pipelineHome: string) (pack: string) =
    let path = Path.Combine(pipelineHome, "packs", pack, "pack.json")
    try
        use doc = JsonDocument.Parse(File.ReadAllText(path))
        match doc.RootElement.TryGetProperty("optional_features") with
        | true, o when o.ValueKind = JsonValueKind.Object -> o.EnumerateObject() |> Seq.map (fun p -> p.Name) |> Seq.toList
        | _ -> []
    with _ ->
        []

let private packDefaults (pipelineHome: string) (pack: string) : JsonObject option =
    let path = Path.Combine(pipelineHome, "packs", pack, "pack.json")
    match Settings.tryParseObject path with
    | Some o ->
        match o["manifest_defaults"] with
        | :? JsonObject as d -> Some(d.DeepClone().AsObject())
        | _ -> None
    | None -> None

/// Host-specific skill paths in catalog defaults are rewritten to the canonical `.agents/skills/`.
let canonicalSkillPath (value: string) =
    if isNull value then value
    else value.Replace(".cursor/skills/", ".agents/skills/").Replace(".claude/skills/", ".agents/skills/")

let private oneOf (field: string) (allowed: string list) (value: string) (errors: ResizeArray<string>) =
    if not (List.contains value allowed) then
        errors.Add($"{field}: '{value}' is not one of {bars (allowed)}")

let private strProp (el: JsonElement) (path: string list) =
    let rec walk (cur: JsonElement) keys =
        match keys with
        | [] -> if cur.ValueKind = JsonValueKind.String then cur.GetString() |> Option.ofObj else None
        | k :: rest ->
            if cur.ValueKind <> JsonValueKind.Object then None
            else
                match cur.TryGetProperty(k: string) with
                | true, next -> walk next rest
                | _ -> None
    walk el path

/// Strict validation of `.agents/pipeline.recommendation.json`. Returns human-readable errors.
let validate (pipelineHome: string) (recEl: JsonElement) : string list =
    let errors = ResizeArray<string>()
    let packs = availablePacks pipelineHome
    match recEl.TryGetProperty("packs") with
    | true, arr when arr.ValueKind = JsonValueKind.Array ->
        if arr.GetArrayLength() = 0 then errors.Add("packs: at least one pack is required")
        for item in arr.EnumerateArray() do
            match strProp item [ "name" ] with
            | None -> errors.Add("packs[]: missing name")
            | Some name when not (List.contains name packs) ->
                errors.Add($"packs: unknown pack '{name}' (available: {csv (packs)})")
            | Some name ->
                let known = packFeatures pipelineHome name
                match item.TryGetProperty("features") with
                | true, fs when fs.ValueKind = JsonValueKind.Array ->
                    for f in fs.EnumerateArray() do
                        let fname = f.GetString()
                        if not (List.contains fname known) then
                            errors.Add($"packs.{name}.features: unknown feature '{fname}' (available: {csv (known)})")
                | _ -> ()
    | _ -> errors.Add("packs: required array")
    match recEl.TryGetProperty("agents") with
    | true, arr when arr.ValueKind = JsonValueKind.Array ->
        for item in arr.EnumerateArray() do
            match strProp item [ "name" ] with
            // Unknown names are allowed: users may keep custom agents and create
            // `.agents/agents/<name>.md` manually. apply/update warns and skips catalog copy.
            | Some _ -> ()
            | None -> errors.Add("agents[]: missing name")
    | _ -> ()
    match recEl.TryGetProperty("hosts") with
    | true, arr when arr.ValueKind = JsonValueKind.Array ->
        for h in arr.EnumerateArray() do
            if (h.GetString() |> Option.ofObj |> Option.bind tryParseHostKind).IsNone then
                errors.Add($"hosts: unknown host '{h.GetString()}'")
    | _ -> ()
    strProp recEl [ "host" ] |> Option.iter (fun h -> if (tryParseHostKind h).IsNone then errors.Add($"host: unknown host '{h}'"))
    strProp recEl [ "tracker"; "type" ] |> Option.iter (fun v -> oneOf "tracker.type" trackers v errors)
    strProp recEl [ "pr"; "type" ] |> Option.iter (fun v -> oneOf "pr.type" prTypes v errors)
    strProp recEl [ "confidence" ] |> Option.iter (fun v -> oneOf "confidence" confidences v errors)
    strProp recEl [ "code_search_primary" ] |> Option.iter (fun v -> oneOf "code_search_primary" codeSearchBackends v errors)
    errors |> Seq.toList

/// Agent names in the recommendation that are not in the catalog core set.
let unknownAgents (pipelineHome: string) (recEl: JsonElement) : string list =
    let known = coreAgents pipelineHome
    match recEl.TryGetProperty("agents") with
    | true, arr when arr.ValueKind = JsonValueKind.Array ->
        arr.EnumerateArray()
        |> Seq.choose (fun item -> strProp item [ "name" ])
        |> Seq.filter (fun name -> not (List.contains name known))
        |> Seq.distinct
        |> Seq.toList
    | _ -> []

let validateFile (pipelineHome: string) (path: string) =
    use doc = JsonDocument.Parse(File.ReadAllText(path))
    validate pipelineHome doc.RootElement

type private Args =
    { mutable Target: string
      mutable Packs: string list
      mutable Features: (string * string list) list
      mutable Agents: string list
      mutable Hosts: string option
      mutable Build: string option
      mutable Test: string option
      mutable Format: string option
      mutable Tracker: string
      mutable Pr: string
      mutable TargetBranch: string
      mutable CodeSearch: string option
      mutable Lane: string option
      mutable Confidence: string
      mutable Signals: string list
      mutable DryRun: bool }

let private usage =
    """Usage: agentic-tool recommend --packs P1[,P2] [options]
  --packs LIST          required; pack names from the catalog (see: agentic-tool recommend --list)
  --features P:F1+F2    optional pack features (repeatable), e.g. dotnet-minimal:native-aot
  --agents LIST         default: all core agents
  --hosts LIST          cursor,claude,windsurf,codex,copilot,gemini,opencode (default: manifest hosts or detection)
  --build CMD | --test CMD | --format CMD   default: first pack manifest_defaults
  --tracker beads|azure-devops|github|none  (default beads)
  --pr manual|github|azure-devops           (default manual)
  --target-branch NAME                      (default main)
  --code-search serena|codesearch|mcp-codebase-search|none
  --lane ID              lane id from the lane registry (project.default_lane; see: agentic-tool lanes)
  --confidence high|medium|low              (default medium)
  --signal TEXT          detected signal for the report (repeatable)
  --target DIR | --dry-run | --list"""

/// `agentic-tool recommend` — the only writer of pipeline.recommendation.json. The adapt skill
/// supplies values; this command validates them strictly and writes deterministic JSON.
let run (pipelineHome: string) (argv: string list) =
    let a =
        { Target = Directory.GetCurrentDirectory(); Packs = []; Features = []; Agents = []; Hosts = None
          Build = None; Test = None; Format = None; Tracker = "beads"; Pr = "manual"; TargetBranch = "main"
          CodeSearch = None; Lane = None; Confidence = "medium"; Signals = []; DryRun = false }
    let mutable list = false
    let rec parse (args: string list) =
        match args with
        | [] -> ()
        | "--list" :: rest -> list <- true; parse rest
        | "--dry-run" :: rest -> a.DryRun <- true; parse rest
        | flag :: value :: rest when flag.StartsWith("--") ->
            match flag with
            | "--target" -> a.Target <- normalizePath value
            | "--packs" -> a.Packs <- splitList value
            | "--features" ->
                match value.Split(':', 2) with
                | [| pack; feats |] -> a.Features <- a.Features @ [ pack.Trim(), feats.Split('+', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun s -> s.Trim()) |> Array.toList ]
                | _ -> raise (ArgumentException($"--features expects PACK:F1+F2 (got '{value}')"))
            | "--agents" -> a.Agents <- splitList value
            | "--hosts" -> a.Hosts <- parseHostArg value
            | "--build" -> a.Build <- Some value
            | "--test" -> a.Test <- Some value
            | "--format" -> a.Format <- Some value
            | "--tracker" -> a.Tracker <- value
            | "--pr" -> a.Pr <- value
            | "--target-branch" -> a.TargetBranch <- value
            | "--code-search" -> a.CodeSearch <- Some value
            | "--lane" -> a.Lane <- Some value
            | "--confidence" -> a.Confidence <- value
            | "--signal" -> a.Signals <- a.Signals @ [ value ]
            | other -> raise (ArgumentException($"unknown recommend arg: {other}\n{usage}"))
            parse rest
        | other :: _ -> raise (ArgumentException($"unknown or incomplete recommend arg: {other}\n{usage}"))
    parse argv

    if list then
        printfn "packs:"
        for p in availablePacks pipelineHome do
            let feats = packFeatures pipelineHome p
            let suffix = if feats.IsEmpty then "" else $"  (features: {csv (feats)})"
            printfn "  %s%s" p suffix
        printfn "agents: %s" (csv (coreAgents pipelineHome))
        printfn "lanes: %s" (csv (Lanes.laneIdsFor a.Target))
        printfn "code-search: %s" (csv (codeSearchBackends))
        0
    elif a.Packs.IsEmpty then
        eprintfn "ERROR --packs is required\n%s" usage
        2
    else
        let errors = ResizeArray<string>()
        a.Lane
        |> Option.iter (fun v ->
            let laneIds = Lanes.laneIdsFor a.Target
            if laneIds.IsEmpty then
                errors.Add($"lane: '{v}' cannot be checked — no lane packages found (run agentic-tool lanes --target {a.Target})")
            elif not (List.contains v laneIds) then
                errors.Add($"lane: '{v}' is not one of {bars (laneIds)}"))
        for (pack, _) in a.Features do
            if not (List.contains pack a.Packs) then errors.Add($"features: pack '{pack}' is not in --packs")

        let hosts =
            resolveHosts a.Target a.Hosts |> List.filter (fun h -> h <> Manual) |> List.map hostToString
        let agents = if a.Agents.IsEmpty then coreAgents pipelineHome else a.Agents
        let defaults = packDefaults pipelineHome a.Packs.Head
        let defaultCmd (key: string) =
            defaults
            |> Option.bind (fun (d: JsonObject) -> match d[key] with :? JsonObject as o -> Option.ofObj (o["command"]) | _ -> None)
            |> Option.map (fun n -> canonicalSkillPath (n.GetValue<string>()))
            |> Option.defaultValue ""

        let root = JsonObject()
        root["schema_version"] <- JsonValue.Create("2")
        root["generated_by"] <- JsonValue.Create("agentic-tool recommend")
        root["project_brief"] <- JsonValue.Create("PROJECT.md")
        root["code_search_source"] <- JsonValue.Create(defaultArg a.CodeSearch "serena")
        root["code_search_primary"] <- JsonValue.Create(defaultArg a.CodeSearch "serena")
        let signals = JsonArray()
        for s in a.Signals do signals.Add(JsonValue.Create(s))
        root["detected_signals"] <- signals
        let packsArr = JsonArray()
        for p in a.Packs do
            let o = JsonObject()
            o["name"] <- JsonValue.Create(p)
            let fa = JsonArray()
            for (_, fs) in a.Features |> List.filter (fun (pk, _) -> pk = p) do
                for f in fs do fa.Add(JsonValue.Create(f))
            o["features"] <- fa
            packsArr.Add(o)
        root["packs"] <- packsArr
        let agentsArr = JsonArray()
        for ag in agents do
            let o = JsonObject()
            o["name"] <- JsonValue.Create(ag)
            o["enabled"] <- JsonValue.Create(true)
            agentsArr.Add(o)
        root["agents"] <- agentsArr
        root["tracker"] <- JsonNode.Parse($"""{{"type":{JsonSerializer.Serialize(a.Tracker)},"prefix":"task"}}""")
        root["pr"] <- JsonNode.Parse($"""{{"type":{JsonSerializer.Serialize(a.Pr)},"target_branch":{JsonSerializer.Serialize(a.TargetBranch)}}}""")
        root["host"] <- JsonValue.Create(if hosts.IsEmpty then "manual" else hosts.Head)
        let hostsArr = JsonArray()
        for h in hosts do hostsArr.Add(JsonValue.Create(h))
        root["hosts"] <- hostsArr
        let cmd (v: string option) key = JsonNode.Parse($"""{{"command":{JsonSerializer.Serialize(defaultArg v (defaultCmd key))}}}""")
        root["build"] <- cmd a.Build "build"
        root["test"] <- cmd a.Test "test"
        root["format"] <- cmd a.Format "format"
        a.Lane |> Option.iter (fun l -> root["default_lane"] <- JsonValue.Create(l))
        root["spec_kit"] <- JsonNode.Parse($"""{{"enabled":true,"integration":{JsonSerializer.Serialize(if hosts.IsEmpty then "cursor" else hosts.Head)}}}""")
        root["confidence"] <- JsonValue.Create(a.Confidence)

        use doc = JsonDocument.Parse(root.ToJsonString())
        errors.AddRange(validate pipelineHome doc.RootElement)
        if errors.Count > 0 then
            for e in errors do eprintfn "ERROR %s" e
            2
        else
            let json = root.ToJsonString(JsonSerializerOptions(WriteIndented = true))
            if a.DryRun then
                printfn "%s" json
            else
                let path = Path.Combine(a.Target, ".agents", "pipeline.recommendation.json")
                ensureDir (Path.GetDirectoryName(path))
                PathSafety.SafeFile.WriteAllText(path, json + Environment.NewLine)
                printfn "OK wrote %s" path
            0
