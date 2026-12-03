module Agentic.Tool.Footprint

// Static footprint (spec 014 FR-049, check V15). Caps and the recorded pre-014 baseline come from
// `<catalog>/core/footprint.yml`. Lines are counted like `wc -l` (number of '\n'), so the numbers are
// the same on Windows (CRLF) and macOS; est_tokens = bytes / 4.
//
// Agent definitions are measured at their source (catalog `core/agents`, `packs/<p>/agents`, or the
// project's own `.agents/agents/<name>.md`), not the installed copy: installed catalog agents carry
// appended `## <pack> overlay` sections until increment C moves overlays into modules.

open System
open System.IO
open Agentic.Tool.Lanes

type Caps =
    { KernelAgent: string
      KernelCap: int
      AgentCap: int
      Exempt: string list
      BaselineLines: int
      BaselineFiles: (string * int) list
      /// `always_loaded.cap_bytes` and `.baseline_bytes` (FR-081, T073); None when the block is absent.
      AlwaysCapBytes: int option
      AlwaysBaselineBytes: int option }

type Kind =
    | Kernel
    | AgentDefinition
    | LanePackage
    | ModuleIndex
    | AlwaysLoaded

let kindName (k: Kind) =
    match k with
    | Kernel -> "kernel"
    | AgentDefinition -> "agent"
    | LanePackage -> "lane"
    | ModuleIndex -> "module_index"
    | AlwaysLoaded -> "always_loaded"

type Row =
    { Kind: Kind
      Name: string
      /// Display path (catalog- or project-relative, forward slashes).
      Path: string
      Lines: int
      EstTokens: int
      Cap: int option
      /// Bytes measured (all rows); `CapBytes` caps the always-loaded row only (T073).
      Bytes: int64
      CapBytes: int option }

let isOver (r: Row) =
    match r.Cap with
    | Some cap -> r.Lines > cap
    | None -> false

let footprintPath (catalog: string) = Path.Combine(catalog, "core", "footprint.yml")

/// Load caps and baseline. Error names the file and the missing field.
let loadCaps (catalog: string) : Result<Caps, string> =
    let path = footprintPath catalog
    if not (File.Exists(path)) then
        Error $"core/footprint.yml not found in catalog {catalog}"
    else
        match loadYamlRoot path with
        | Error e -> Error $"core/footprint.yml does not parse: {e}"
        | Ok root ->
            let intOf (m: YamlDotNet.RepresentationModel.YamlMappingNode) (key: string) =
                tryScalar m key
                |> Option.bind (fun v ->
                    match Int32.TryParse(v) with
                    | true, n when n > 0 -> Some n
                    | _ -> None)
            let kernel = tryMapping root "kernel"
            let agentDef = tryMapping root "agent_definition"
            let baseline = tryMapping root "baseline_pre_014"
            let always = tryMapping root "always_loaded"
            let kernelAgent = kernel |> Option.bind (fun k -> tryScalar k "agent")
            let kernelCap = kernel |> Option.bind (fun k -> intOf k "cap_lines")
            let agentCap = agentDef |> Option.bind (fun a -> intOf a "cap_lines")
            let exempt =
                agentDef
                |> Option.bind (fun a -> trySequence a "exempt")
                |> Option.map (fun s -> s.Children |> Seq.map scalarText |> Seq.filter (fun x -> x <> "") |> Seq.toList)
                |> Option.defaultValue []
            let baselineLines = baseline |> Option.bind (fun b -> intOf b "total_lines")
            let baselineFiles =
                baseline
                |> Option.bind (fun b -> trySequence b "files")
                |> Option.map (fun s ->
                    s.Children
                    |> Seq.choose (fun n ->
                        match n with
                        | :? YamlDotNet.RepresentationModel.YamlMappingNode as f ->
                            match tryScalar f "path", intOf f "lines" with
                            | Some p, Some l -> Some(p, l)
                            | _ -> None
                        | _ -> None)
                    |> Seq.toList)
                |> Option.defaultValue []
            match kernelAgent, kernelCap, agentCap, baselineLines with
            | Some ka, Some kc, Some ac, Some bl ->
                Ok
                    { KernelAgent = ka
                      KernelCap = kc
                      AgentCap = ac
                      Exempt = exempt
                      BaselineLines = bl
                      BaselineFiles = baselineFiles
                      AlwaysCapBytes = always |> Option.bind (fun a -> intOf a "cap_bytes")
                      AlwaysBaselineBytes = always |> Option.bind (fun a -> intOf a "baseline_bytes") }
            | None, _, _, _ -> Error "core/footprint.yml: missing field 'kernel.agent'"
            | _, None, _, _ -> Error "core/footprint.yml: missing or non-positive field 'kernel.cap_lines'"
            | _, _, None, _ -> Error "core/footprint.yml: missing or non-positive field 'agent_definition.cap_lines'"
            | _ -> Error "core/footprint.yml: missing or non-positive field 'baseline_pre_014.total_lines'"

/// (lines, bytes) of a file; lines = count of '\n', exactly what `wc -l` reports (footprint.yml unit).
let measure (path: string) : int * int64 =
    let bytes = File.ReadAllBytes(path)
    let lines = bytes |> Array.sumBy (fun b -> if b = 10uy then 1 else 0)
    lines, int64 bytes.Length

let private row (kind: Kind) (name: string) (display: string) (files: string list) (cap: int option) =
    let existing = files |> List.filter File.Exists
    let lines, bytes =
        existing |> List.fold (fun (l, b) f -> let fl, fb = measure f in l + fl, b + fb) (0, 0L)
    { Kind = kind
      Name = name
      Path = display
      Lines = lines
      EstTokens = int (bytes / 4L)
      Cap = cap
      Bytes = bytes
      CapBytes = None }

let private display (root: string) (path: string) =
    Path.GetRelativePath(root, path).Replace('\\', '/')

/// Frontmatter mapping of a markdown text, or None.
let private frontmatter (text: string) : YamlDotNet.RepresentationModel.YamlMappingNode option =
    let t = text.Replace("\r\n", "\n")
    if not (t.StartsWith("---\n", StringComparison.Ordinal)) then
        None
    else
        let e = t.IndexOf("\n---", 4, StringComparison.Ordinal)
        if e < 0 then
            None
        else
            try
                let ys = YamlDotNet.RepresentationModel.YamlStream()
                ys.Load(new StringReader(t.Substring(4, e - 4)))
                match ys.Documents[0].RootNode with
                | :? YamlDotNet.RepresentationModel.YamlMappingNode as m -> Some m
                | _ -> None
            with _ ->
                None

/// FR-081 (pure): bytes always in the model context. A rule counts whole when its frontmatter has
/// `alwaysApply: true`; a host-visible skill counts its `description` only (Q-C17: marked or not).
let alwaysLoadedBytes (ruleTexts: string list) (skillTexts: string list) : int64 =
    let utf8 (s: string) = int64 (Text.Encoding.UTF8.GetByteCount(s))
    let rules =
        ruleTexts
        |> List.filter (fun t -> frontmatter t |> Option.bind (fun m -> tryScalar m "alwaysApply") = Some "true")
        |> List.sumBy utf8
    let skills =
        skillTexts
        |> List.sumBy (fun t ->
            match frontmatter t |> Option.bind (fun m -> tryScalar m "description") with
            | Some d -> utf8 (d.Trim())
            | None -> 0L)
    rules + skills

/// The always-loaded row of an installed target: `.agents/rules/*.mdc` and `.agents/skills/*/SKILL.md`.
let alwaysLoadedRow (caps: Caps) (target: string) : Row =
    let read (f: string) = try Some(File.ReadAllText(f)) with _ -> None
    let rulesDir = Path.Combine(target, ".agents", "rules")
    let skillsDir = Path.Combine(target, ".agents", "skills")
    let rules =
        if Directory.Exists(rulesDir) then Directory.GetFiles(rulesDir, "*.mdc") |> Array.toList |> List.choose read else []
    let skills =
        if Directory.Exists(skillsDir) then
            Directory.GetDirectories(skillsDir)
            |> Array.toList
            |> List.map (fun d -> Path.Combine(d, "SKILL.md"))
            |> List.filter File.Exists
            |> List.choose read
        else
            []
    let bytes = alwaysLoadedBytes rules skills
    { Kind = AlwaysLoaded
      Name = "always_loaded"
      Path = ".agents/rules (alwaysApply) + .agents/skills (descriptions)"
      Lines = 0
      EstTokens = int (bytes / 4L)
      Cap = None
      Bytes = bytes
      CapBytes = caps.AlwaysCapBytes }

/// True when the always-loaded row exceeds its byte cap (checked by V17 from T083, not by V15).
let isOverBytes (r: Row) =
    match r.CapBytes with
    | Some cap -> r.Bytes > int64 cap
    | None -> false

/// T073: one row per agent that has `.agents/agents/<agent>/modules/INDEX.md` (reported, not capped).
let moduleIndexRows (target: string) : Row list =
    let dir = Path.Combine(target, ".agents", "agents")
    if Directory.Exists(dir) then
        Directory.GetDirectories(dir)
        |> Array.sortWith (fun x y -> String.CompareOrdinal(Path.GetFileName(x), Path.GetFileName(y)))
        |> Array.toList
        |> List.map (fun d -> d, Path.Combine(d, "modules", "INDEX.md"))
        |> List.filter (fun (_, f) -> File.Exists(f))
        |> List.map (fun (d, f) -> row ModuleIndex (Path.GetFileName(d)) (display target f) [ f ] None)
    else
        []

/// Static footprint for a target: kernel, every agent definition taking part in resolution,
/// every resolved lane package (workflow.yml + lane.yml), each per-agent module index and the
/// always-loaded row.
let compute (catalog: string) (target: string) (caps: Caps) (b: Roles.RegistryBuild) : Row list =
    let rootFor (layer: Layer) = if layer = Project then target else catalog
    let agents = b.Resolution.Agents |> List.sortBy (fun a -> layerRank a.Layer, a.Name)
    // Kernel: the highest-layer definition of the kernel agent name.
    let kernelRows =
        agents
        |> List.filter (fun a -> a.Name = caps.KernelAgent)
        |> List.sortByDescending (fun a -> layerRank a.Layer)
        |> List.truncate 1
        |> List.map (fun a -> row Kernel a.Name (display (rootFor a.Layer) a.SourcePath) [ a.SourcePath ] (Some caps.KernelCap))
    let agentRows =
        agents
        |> List.filter (fun a -> a.Name <> caps.KernelAgent)
        |> List.map (fun a ->
            let cap = if List.contains a.Name caps.Exempt then None else Some caps.AgentCap
            row AgentDefinition a.Name (display (rootFor a.Layer) a.SourcePath) [ a.SourcePath ] cap)
    let laneRows =
        b.Discovery.Lanes
        |> List.map (fun l ->
            let files = [ Path.Combine(l.SourceDir, "workflow.yml"); Path.Combine(l.SourceDir, "lane.yml") ]
            row LanePackage l.Lane (display (rootFor l.Layer) l.SourceDir) files None)
    kernelRows @ agentRows @ laneRows @ moduleIndexRows target @ [ alwaysLoadedRow caps target ]

/// Compact table in the verify output style.
let printTable (caps: Caps) (rows: Row list) =
    let nameW = rows |> List.map (fun r -> r.Name.Length) |> List.fold max 4
    let pathW = rows |> List.map (fun r -> r.Path.Length) |> List.fold max 4
    printfn "  %-12s %-*s %-*s %6s %9s %5s" "kind" nameW "name" pathW "path" "lines" "est_tok" "cap"
    for r in rows do
        let cap = match r.Cap with Some c -> string c | None -> "-"
        let mark = if isOver r || isOverBytes r then "  OVER" else ""
        printfn "  %-12s %-*s %-*s %6d %9d %5s%s" (kindName r.Kind) nameW r.Name pathW r.Path r.Lines r.EstTokens cap mark
    for r in rows |> List.filter (fun r -> r.Kind = AlwaysLoaded) do
        let cap = match r.CapBytes with Some c -> string c | None -> "-"
        let baseline = match caps.AlwaysBaselineBytes with Some b -> string b | None -> "-"
        printfn "  always loaded: %d bytes (~%d tokens), cap %s bytes, baseline %s bytes" r.Bytes r.EstTokens cap baseline
    let kernel = rows |> List.filter (fun r -> r.Kind = Kernel) |> List.sumBy (fun r -> r.Lines)
    printfn
        "  baseline pre-014 (recorded): %d lines (%s); kernel now: %d lines"
        caps.BaselineLines
        (caps.BaselineFiles |> List.map (fun (p, l) -> $"{Path.GetFileName(p)} {l}") |> String.concat " + ")
        kernel
