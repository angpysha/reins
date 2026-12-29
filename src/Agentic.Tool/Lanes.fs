module Agentic.Tool.Lanes

// Lane package discovery (spec 014, contracts/registries.md "Lane package").
//
// A lane package is a directory holding both `workflow.yml` and `lane.yml`, found in three layers:
//   core    <catalog>/core/workflows/*/
//   pack    <catalog>/packs/<enabled>/workflows/*/
//   project <project>/.agents/workflows/*/
// The same `lane` id resolves project > pack > core. Problems are collected as error strings
// (stable prefixes: `lane:` for a bad package, `lane_dup:` for duplicate ids) instead of being thrown.

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.PipelineHome

type Layer =
    | Core
    | Pack of string
    | Project

let layerName (layer: Layer) =
    match layer with
    | Core -> "core"
    | Pack _ -> "pack"
    | Project -> "project"

let layerRank (layer: Layer) =
    match layer with
    | Core -> 0
    | Pack _ -> 1
    | Project -> 2

type Budgets =
    { OrchestratorTokens: int option
      BriefTokens: int option
      HandoffTokens: int option
      ArtifactLines: (string * int) list }

/// One agent-executed step (`role:` present) found in a lane's workflow.yml, nested bodies included.
type StepRole = { StepId: string; Role: string }

type Lane =
    { Lane: string
      Workflow: string
      Layer: Layer
      /// Absolute path of the package directory in its source layer.
      SourceDir: string
      /// Project-relative installed path, forward slashes: `.specify/workflows/<workflow>`.
      Path: string
      When: string
      CostRank: int
      RisksIfWrong: string
      DeliversCode: bool
      Order: int
      Budgets: Budgets option
      StepRoles: StepRole list
      /// Spec 017 FR-022: the lane has a feature owner (`feature_owner` in lane.yml; absent means false).
      FeatureOwner: bool
      /// Spec 025 FR-014: the agent may confirm the lane by itself (`self_start` in lane.yml; absent means false).
      SelfStart: bool
      /// Spec 022 FR-014: how many review rounds may ask for changes before the human must decide (`review_rounds`; None: 3).
      ReviewRounds: int option }

type Discovery =
    { /// Resolved lanes (one per id, highest layer wins), ordered by `order` then lane id.
      Lanes: Lane list
      /// Every lane package that parsed, all layers, before resolution.
      Packages: Lane list
      Errors: string list }

let private laneIdPattern = Regex("^[a-z][a-z0-9-]*$", RegexOptions.Compiled)

let private budgetKeys = [ "orchestrator_tokens"; "brief_tokens"; "handoff_tokens"; "artifact_lines" ]

// ---------------------------------------------------------------------------
// YAML helpers (RepresentationModel keeps scalars typed as text, so ints parse exactly)
// ---------------------------------------------------------------------------

let loadYamlRoot : string -> Result<YamlMappingNode, string> = PipelineHome.loadYamlRoot

let tryNode (m: YamlMappingNode) (key: string) : YamlNode option =
    let k = YamlScalarNode(key) :> YamlNode
    match m.Children.TryGetValue(k) with
    | true, v -> Some v
    | _ -> None

let tryScalar (m: YamlMappingNode) (key: string) : string option =
    match tryNode m key with
    | Some(:? YamlScalarNode as s) -> s.Value |> Option.ofObj
    | _ -> None

let tryMapping (m: YamlMappingNode) (key: string) : YamlMappingNode option =
    match tryNode m key with
    | Some(:? YamlMappingNode as v) -> Some v
    | _ -> None

let trySequence (m: YamlMappingNode) (key: string) : YamlSequenceNode option =
    match tryNode m key with
    | Some(:? YamlSequenceNode as v) -> Some v
    | _ -> None

/// Text of a scalar node (mapping keys); "" for null.
let scalarText (n: YamlNode) : string =
    match n with
    | :? YamlScalarNode as s ->
        match s.Value with
        | null -> ""
        | v -> v
    | other -> string other

let private relSlash (root: string) (path: string) =
    Path.GetRelativePath(root, path).Replace('\\', '/')

// ---------------------------------------------------------------------------
// Parsing
// ---------------------------------------------------------------------------

/// Collect `role:` of every step, walking `steps`, `then`, `else` and fan-out `step` bodies.
let rec private collectStepRoles (steps: YamlSequenceNode) (acc: ResizeArray<StepRole>) =
    for item in steps.Children do
        match item with
        | :? YamlMappingNode as step ->
            match tryScalar step "role" with
            | Some role ->
                acc.Add({ StepId = defaultArg (tryScalar step "id") ""; Role = role })
            | None -> ()
            for key in [ "steps"; "then"; "else" ] do
                trySequence step key |> Option.iter (fun s -> collectStepRoles s acc)
            match tryNode step "step" with
            | Some(:? YamlMappingNode as inner) ->
                let one = YamlSequenceNode()
                one.Add(inner)
                collectStepRoles one acc
            | _ -> ()
        | _ -> ()

let private parseBudgets (pkg: string) (m: YamlMappingNode) (errors: ResizeArray<string>) : Budgets =
    let positive (key: string) (node: YamlNode) =
        match node with
        | :? YamlScalarNode as s ->
            match Int32.TryParse(s.Value) with
            | true, n when n > 0 -> Some n
            | _ ->
                errors.Add($"lane: {pkg}: budgets.{key} must be a positive integer (got '{s.Value}')")
                None
        | _ ->
            errors.Add($"lane: {pkg}: budgets.{key} must be a positive integer")
            None
    for KeyValue(k, _) in m.Children do
        let name = scalarText k
        if not (List.contains name budgetKeys) then
            errors.Add($"lane: {pkg}: budgets.{name} is not a known budget key ({csv budgetKeys})")
    let intKey key = tryNode m key |> Option.bind (positive key)
    let artifactLines =
        match tryNode m "artifact_lines" with
        | Some(:? YamlMappingNode as al) ->
            [ for KeyValue(k, v) in al.Children do
                  let kind = scalarText k
                  match positive $"artifact_lines.{kind}" v with
                  | Some n -> yield kind, n
                  | None -> () ]
            |> List.sortBy fst
        | Some _ ->
            errors.Add($"lane: {pkg}: budgets.artifact_lines must be a mapping of kind: lines")
            []
        | None -> []
    { OrchestratorTokens = intKey "orchestrator_tokens"
      BriefTokens = intKey "brief_tokens"
      HandoffTokens = intKey "handoff_tokens"
      ArtifactLines = artifactLines }

/// Parse one lane package directory. `None` when it is not a package (missing either file) or
/// when a required field is missing/invalid (the problem is added to `errors`).
let parsePackage (layer: Layer) (layerRoot: string) (dir: string) (errors: ResizeArray<string>) : Lane option =
    let lanePath = Path.Combine(dir, "lane.yml")
    let workflowPath = Path.Combine(dir, "workflow.yml")
    if not (File.Exists(lanePath) && File.Exists(workflowPath)) then
        None
    else
        let pkg = relSlash layerRoot dir
        let pkgLabel = $"{layerName layer} {pkg}"
        match loadYamlRoot lanePath with
        | Error e ->
            errors.Add($"lane: {pkgLabel}: lane.yml does not parse: {e}")
            None
        | Ok m ->
            let before = errors.Count
            let required (key: string) =
                match tryScalar m key with
                | Some v when not (String.IsNullOrWhiteSpace(v)) -> Some v
                | _ ->
                    errors.Add($"lane: {pkgLabel}: missing field '{key}'")
                    None
            let intField (key: string) (minValue: int option) =
                required key
                |> Option.bind (fun v ->
                    match Int32.TryParse(v) with
                    | true, n when (match minValue with Some lo -> n >= lo | None -> true) -> Some n
                    | _ ->
                        let bound = match minValue with Some lo -> " >= " + string lo | None -> ""
                        errors.Add($"lane: {pkgLabel}: field '{key}' must be an integer{bound} (got '{v}')")
                        None)
            let laneId = required "lane"
            let workflow = required "workflow"
            let whenText = required "when"
            let costRank = intField "cost_rank" (Some 1)
            let risks = required "risks_if_wrong"
            let order = intField "order" None
            let deliversCode =
                required "delivers_code"
                |> Option.bind (fun v ->
                    match v.ToLowerInvariant() with
                    | "true" -> Some true
                    | "false" -> Some false
                    | _ ->
                        errors.Add($"lane: {pkgLabel}: field 'delivers_code' must be true or false (got '{v}')")
                        None)
            let optionalFlag (key: string) =
                match tryScalar m key with
                | None -> false
                | Some v ->
                    match v.ToLowerInvariant() with
                    | "true" -> true
                    | "false" -> false
                    | _ ->
                        errors.Add($"lane: {pkgLabel}: field '{key}' must be true or false (got '{v}')")
                        false
            let featureOwner = optionalFlag "feature_owner"
            let selfStart = optionalFlag "self_start"
            let reviewRounds = if (tryScalar m "review_rounds").IsNone then None else intField "review_rounds" (Some 1)
            laneId
            |> Option.iter (fun id ->
                if not (laneIdPattern.IsMatch(id)) then
                    errors.Add($"lane: {pkgLabel}: field 'lane' '{id}' must match ^[a-z][a-z0-9-]*$"))
            whenText |> Option.iter (fun w -> if w.Length > 160 then errors.Add($"lane: {pkgLabel}: field 'when' exceeds 160 chars"))
            risks |> Option.iter (fun r -> if r.Length > 200 then errors.Add($"lane: {pkgLabel}: field 'risks_if_wrong' exceeds 200 chars"))
            let budgets =
                match tryNode m "budgets" with
                | Some(:? YamlMappingNode as b) -> Some(parseBudgets pkgLabel b errors)
                | Some _ ->
                    errors.Add($"lane: {pkgLabel}: budgets must be a mapping")
                    None
                | None -> None
            let stepRoles = ResizeArray<StepRole>()
            match loadYamlRoot workflowPath with
            | Error e -> errors.Add($"lane: {pkgLabel}: workflow.yml does not parse: {e}")
            | Ok wf ->
                let wfId = tryMapping wf "workflow" |> Option.bind (fun w -> tryScalar w "id")
                match workflow, wfId with
                | Some w, Some id when w <> id ->
                    errors.Add($"lane: {pkgLabel}: field 'workflow' '{w}' does not equal workflow.id '{id}' in workflow.yml")
                | Some _, None -> errors.Add($"lane: {pkgLabel}: workflow.yml has no workflow.id")
                | _ -> ()
                trySequence wf "steps" |> Option.iter (fun s -> collectStepRoles s stepRoles)
            if errors.Count > before then
                None
            else
                match laneId, workflow, whenText, costRank, risks, order, deliversCode with
                | Some id, Some wf, Some w, Some cr, Some r, Some o, Some dc ->
                    Some
                        { Lane = id
                          Workflow = wf
                          Layer = layer
                          SourceDir = dir
                          Path = $".specify/workflows/{wf}"
                          When = w
                          CostRank = cr
                          RisksIfWrong = r
                          DeliversCode = dc
                          Order = o
                          Budgets = budgets
                          StepRoles = stepRoles |> Seq.toList
                          FeatureOwner = featureOwner
                          SelfStart = selfStart
                          ReviewRounds = reviewRounds }
                | _ -> None

let private packageDirs (root: string) =
    if Directory.Exists(root) then
        Directory.GetDirectories(root) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Array.toList
    else
        []

/// Discover lane packages across core, enabled packs and the project; resolve project > pack > core.
let discover (catalog: string) (packs: string list) (project: string option) : Discovery =
    let errors = ResizeArray<string>()
    let scan (layer: Layer) (layerRoot: string) (workflowsRoot: string) =
        packageDirs workflowsRoot |> List.choose (fun d -> parsePackage layer layerRoot d errors)
    let core = scan Core catalog (Path.Combine(catalog, "core", "workflows"))
    let packLanes =
        packs
        |> List.distinct
        |> List.sort
        |> List.collect (fun p -> scan (Pack p) catalog (Path.Combine(catalog, "packs", p, "workflows")))
    let projectLanes =
        match project with
        | Some root -> scan Project root (Path.Combine(root, ".agents", "workflows"))
        | None -> []
    let all = core @ packLanes @ projectLanes
    // Same id twice in one layer (packs count as one layer) is an error; neither copy wins.
    let duplicates =
        all
        |> List.groupBy (fun l -> layerRank l.Layer, l.Lane)
        |> List.filter (fun (_, ls) -> ls.Length > 1)
    for ((_, id), ls) in duplicates do
        let where = ls |> List.map (fun l -> relSlash (if l.Layer = Project then defaultArg project catalog else catalog) l.SourceDir)
        errors.Add($"lane_dup: lane '{id}' is declared {ls.Length} times in layer {layerName ls.Head.Layer}: {csv where}")
    let dupKeys = duplicates |> List.map fst |> Set.ofList
    let resolved =
        all
        |> List.filter (fun l -> not (dupKeys.Contains(layerRank l.Layer, l.Lane)))
        |> List.groupBy (fun l -> l.Lane)
        |> List.map (fun (_, ls) -> ls |> List.maxBy (fun l -> layerRank l.Layer))
    // Two winners installing to the same `.specify/workflows/<workflow>` would overwrite each other.
    for (wf, ls) in resolved |> List.groupBy (fun l -> l.Workflow) |> List.filter (fun (_, ls) -> ls.Length > 1) do
        errors.Add($"lane_dup: workflow '{wf}' is used by lanes {csv (ls |> List.map (fun l -> l.Lane) |> List.sort)}")
    { Lanes = resolved |> List.sortWith (fun a b -> match compare a.Order b.Order with 0 -> String.CompareOrdinal(a.Lane, b.Lane) | c -> c)
      Packages = all
      Errors = errors |> Seq.toList }

// ---------------------------------------------------------------------------
// Registry read side (lanes only; Roles.fs writes the file)
// ---------------------------------------------------------------------------

let registryPath (target: string) = Path.Combine(target, ".agents", "registry.json")

/// Lanes as listed in `.agents/registry.json` (no budgets / step roles: the file does not carry them).
let tryReadRegistryLanes (target: string) : Lane list option =
    let path = registryPath target
    if not (File.Exists(path)) then
        None
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText(path))
            match doc.RootElement.TryGetProperty("lanes") with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                let str (el: JsonElement) (k: string) =
                    match el.TryGetProperty(k) with
                    | true, v when v.ValueKind = JsonValueKind.String -> defaultArg (v.GetString() |> Option.ofObj) ""
                    | _ -> ""
                let num (el: JsonElement) (k: string) =
                    match el.TryGetProperty(k) with
                    | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt32()
                    | _ -> 0
                let flag (el: JsonElement) (k: string) =
                    match el.TryGetProperty(k) with
                    | true, v -> v.ValueKind = JsonValueKind.True
                    | _ -> false
                let layer (el: JsonElement) =
                    match str el "layer" with
                    | "project" -> Project
                    | "pack" -> Pack(str el "pack")
                    | _ -> Core
                arr.EnumerateArray()
                |> Seq.filter (fun el -> el.ValueKind = JsonValueKind.Object)
                |> Seq.map (fun el ->
                    { Lane = str el "lane"
                      Workflow = str el "workflow"
                      Layer = layer el
                      SourceDir = ""
                      Path = str el "path"
                      When = str el "when"
                      CostRank = num el "cost_rank"
                      RisksIfWrong = str el "risks_if_wrong"
                      DeliversCode = flag el "delivers_code"
                      Order = num el "order"
                      Budgets = None
                      StepRoles = []
                      FeatureOwner = flag el "feature_owner"
                      SelfStart = flag el "self_start"
                      ReviewRounds = None })
                |> Seq.filter (fun l -> l.Lane <> "")
                |> Seq.toList
                |> Some
            | _ -> None
        with _ ->
            None

/// Enabled packs as recorded in the target manifest (`packs` written by apply, plus `packs_extra`).
let manifestPacks (target: string) : string list =
    match Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json")) with
    | Some node ->
        let strings (key: string) =
            match node[key] with
            | :? System.Text.Json.Nodes.JsonArray as arr ->
                arr
                |> Seq.choose (fun x ->
                    match x with
                    | :? System.Text.Json.Nodes.JsonValue as v ->
                        match v.TryGetValue<string>() with
                        | true, s ->
                            match s with
                            | null -> None
                            | s when String.IsNullOrWhiteSpace(s) -> None
                            | s -> Some s
                        | _ -> None
                    | _ -> None)
                |> Seq.toList
            | _ -> []
        (strings "packs" @ strings "packs_extra") |> List.distinct
    | None -> []

type LaneSource =
    | FromRegistry
    | FromDiscovery

/// Lanes for a target: `.agents/registry.json` when present, else live discovery against the
/// target's catalog (`.agents/pipeline.home`, else the tool's own catalog) and manifest packs.
/// Never throws; discovery errors are returned alongside.
let loadForTarget (target: string) : LaneSource * Lane list * string list =
    match tryReadRegistryLanes target with
    | Some lanes -> FromRegistry, lanes, []
    | None ->
        try
            let catalog = resolveTargetHome target
            let d = discover catalog (manifestPacks target) (Some target)
            FromDiscovery, d.Lanes, d.Errors
        with ex ->
            FromDiscovery, [], [ $"lane: discovery failed: {ex.Message}" ]

/// Lane ids in display order for `target` (empty when none can be resolved).
let laneIdsFor (target: string) : string list =
    let _, lanes, _ = loadForTarget target
    lanes |> List.map (fun l -> l.Lane)
