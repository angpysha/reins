module Agentic.Tool.Steps

// `reins step next` (spec 014, contracts/agent-step-and-cli.md "Orchestrator CLI").
//
// The tool drives the Spec Kit workflow engine (`specify workflow run|resume`, argv lists only) and hands the
// orchestrator one result per call: the pending step cards, one `budget:` line and one `next:` line that says
// what the orchestrator does next. The orchestrator never calls `specify` itself (D6).
//
// Pure parts take data and are unit-tested (StepsTests.fs): engine state parsing, the pending set (FR-040),
// card enrichment and the brief, the budget line, the `next:` line, argv templates. The IO part below them
// reads the session twin, the engine `state.json`, the registry and the manifest, and writes cards, briefs,
// run records (through Runs) and events (through Journal), all under the session lock.
//
// Seams for later tasks: `gateCards` (T040), `reissueCard` for rejected/stale runs (T041, T043), the tool gate
// before `issueCard` (T039). `step done` is not here yet (T041).

open System
open System.IO
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.RunState
open Agentic.Tool.Escalation
open Agentic.Tool.Journal

// ---------------------------------------------------------------------------
// JSON helpers
// ---------------------------------------------------------------------------

let private nonBlank (s: string | null) : string option =
    match s with
    | null -> None
    | s when String.IsNullOrWhiteSpace(s) -> None
    | s -> Some s

let private jstr (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> nonBlank s
        | _ -> None
    | _ -> None

let private jint (o: JsonObject) (name: string) : int option =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<int>() with
        | true, n -> Some n
        | _ -> None
    | _ -> None

let private jobj (o: JsonObject) (name: string) : JsonObject option =
    match o[name] with
    | :? JsonObject as x -> Some x
    | _ -> None

let cardIsDiagnose (card: JsonObject) : bool =
    card["diagnose"] |> Option.ofObj |> Option.map (fun n -> n.ToString()) = Some "true"

/// The cards whose diff is read even when they declare no files: a diagnose run (it must change nothing) and the implement
/// run of a `fix` task (its diff is read for the shallow-fix signals).
let cardNeedsDiff (card: JsonObject) : bool =
    cardIsDiagnose card
    || (jstr card "role" = Some "implement" && jstr card "work_kind" = Some "fix")

let private jstrList (o: JsonObject) (name: string) : string list =
    match o[name] with
    | :? JsonArray as arr ->
        arr
        |> Seq.choose (fun n ->
            match n with
            | :? JsonValue as v ->
                match v.TryGetValue<string>() with
                | true, s -> nonBlank s
                | _ -> None
            | _ -> None)
        |> Seq.toList
    | _ -> []

let private strArray (items: string seq) : JsonArray =
    let arr = JsonArray()
    for s in items do arr.Add(JsonValue.Create(s))
    arr

let private tryParseObject (path: string) : JsonObject option =
    try
        if File.Exists(path) then
            match JsonNode.Parse(File.ReadAllText(path)) with
            | :? JsonObject as o -> Some o
            | _ -> None
        else
            None
    with _ ->
        None

let private lf (s: string) = s.Replace("\r\n", "\n")

/// Cards and results keep quotes and non-ASCII text readable (`'` not `'`); output is never HTML.
let private indented =
    JsonSerializerOptions(WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let private compact = JsonSerializerOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let private writeText (path: string) (text: string) =
    match nonBlank (Path.GetDirectoryName(path)) with
    | Some dir -> PathSafety.SafeDir.CreateDirectory(dir) |> ignore
    | None -> ()
    PathSafety.SafeFile.WriteAllText(path, lf text)

let private writeJson (path: string) (o: JsonObject) =
    writeText path ((o.ToJsonString(indented)) + "\n")

/// Project-relative path with forward slashes (what cards and briefs carry).
let private rel (project: string) (path: string) : string =
    Path.GetRelativePath(project, path).Replace('\\', '/')

// ---------------------------------------------------------------------------
// Engine state (pure)
// ---------------------------------------------------------------------------

type EngineStep =
    { Type: string
      Status: string
      Error: string option
      /// `output.stdout` then `output.stderr` of a shell step ("" when absent).
      Output: string
      /// `output.condition_result` of an `if` step (research D spike (d)); None for other steps.
      ConditionResult: bool option }

type EngineState =
    { RunId: string
      WorkflowId: string
      Status: string
      CurrentStepId: string option
      /// step id (engine form: `implement`, `fan:impl:2`, `loop:implement:1`) → type and status.
      Steps: Map<string, EngineStep>
      Error: string option
      /// `created_at` as `yyyy-MM-ddTHH:mm:ssZ` ("" when absent): the start of the engine run.
      CreatedAt: string }

/// Parse the engine's `.specify/workflows/runs/<id>/state.json`.
let parseEngineState (o: JsonObject) : EngineState =
    let steps =
        match jobj o "step_results" with
        | Some sr ->
            sr
            |> Seq.choose (fun (KeyValue(id, node)) ->
                match node with
                | :? JsonObject as s ->
                    let output =
                        match jobj s "output" with
                        | Some o -> String.Join("\n", [ jstr o "stdout"; jstr o "stderr" ] |> List.choose (fun x -> x))
                        | None -> ""
                    let condition =
                        match jobj s "output" |> Option.map (fun o -> o["condition_result"]) with
                        | Some(:? JsonValue as v) ->
                            match v.GetValueKind() with
                            | JsonValueKind.True -> Some true
                            | JsonValueKind.False -> Some false
                            | _ -> None
                        | _ -> None
                    Some(id, { Type = defaultArg (jstr s "type") ""; Status = defaultArg (jstr s "status") ""; Error = jstr s "error"; Output = output; ConditionResult = condition })
                | _ -> None)
            |> Map.ofSeq
        | None -> Map.empty
    { RunId = defaultArg (jstr o "run_id") ""
      WorkflowId = defaultArg (jstr o "workflow_id") ""
      Status = defaultArg (jstr o "status") "unknown"
      CurrentStepId = jstr o "current_step_id"
      Steps = steps
      Error = jstr o "error"
      CreatedAt =
        match jstr o "created_at" with
        | Some s ->
            match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AdjustToUniversal) with
            | true, d -> Runs.utcStamp d
            | _ -> ""
        | None -> "" }

/// Run key of an engine step id, as the shipped `agent` step derives it (`fan:impl:2` → `fan__impl__2`).
let keyOf (stepId: string) : string =
    let k = Regex.Replace(stepId, "[^A-Za-z0-9_-]", "__")
    if k = "" then "_" else k

/// Template step id in the workflow YAML for an engine step id: `fan:impl:2` → `impl`,
/// `loop:implement:1` → `implement`, `implement` → `implement`.
let templateStepId (stepId: string) : string =
    let parts = stepId.Split(':')
    if parts.Length >= 3 then parts[parts.Length - 2] else stepId

// ---------------------------------------------------------------------------
// Pending set (pure, FR-040)
// ---------------------------------------------------------------------------

type CardFile = { Key: string; Card: JsonObject }

/// Every agent card whose `step_results[step_id].status` is `paused` in the engine state, ordered by key.
/// Never derived from `current_step_id` (research E5: it names only the last writer). Gate cards (written by
/// `step next`, `kind: gate`) are not agent cards and are left out.
let pendingCards (engine: EngineState) (cards: CardFile list) : CardFile list =
    cards
    |> List.filter (fun c -> jstr c.Card "kind" <> Some "gate")
    |> List.filter (fun c ->
        match jstr c.Card "step_id" with
        | Some id ->
            match Map.tryFind id engine.Steps with
            | Some s -> s.Status = "paused"
            | None -> false
        | None -> false)
    |> List.sortWith (fun a b -> String.CompareOrdinal(a.Key, b.Key))

/// A pending card is open until its run is closed or failed (handoff stamped, engine not resumed yet).
/// No run record yet counts as open.
let isOpenCard (state: RunState option) : bool =
    match state with
    | Some(Closed | Failed | Aborted) -> false
    | _ -> true

/// Contract step 2: resume when the engine is paused, the pending set is not empty, and no card is open.
/// A pause with no pending agent card is a gate (or another step type) and is not resumed here.
let shouldResume (engineStatus: string) (pendingStates: RunState option list) : bool =
    engineStatus = "paused" && not pendingStates.IsEmpty && pendingStates |> List.forall (isOpenCard >> not)

/// Card inputs from the engine run inputs (`inputs.json` `inputs{}`): every non-empty string input except
/// `session`, `integration` and the `*_verdict` gate inputs, in file order. In micro this is the spec.
let cardInputs (inputs: JsonObject) : string list =
    inputs
    |> Seq.choose (fun (KeyValue(k, v)) ->
        if k = "session" || k = "integration" || k.EndsWith("_verdict") then
            None
        else
            match v with
            | :? JsonValue as x ->
                match x.TryGetValue<string>() with
                | true, s -> nonBlank s
                | _ -> None
            | _ -> None)
    |> Seq.toList

// ---------------------------------------------------------------------------
// Step config from the run's persisted workflow.yml (pure over YAML)
// ---------------------------------------------------------------------------

type StepConfig =
    { Outputs: string list
      RequiredOutputs: string list
      Modules: string list
      /// `task_id` of the step (tracker id), when the workflow names one.
      TaskId: string option
      /// `work_kind` (feature | fix | refactor | docs); the usage-log checks run only with one (Q-B8).
      WorkKind: string option
      /// `diagnose: true` (spec 014 E2): the step is the diagnose run of a `fix` task; it changes no tracked file.
      Diagnose: bool
      /// FR-095 declared file set: `declared_files`, else the step input `files` (Q-B3).
      DeclaredFiles: string list
      /// `findings_from` (T096): step id(s) whose latest handoff holds the findings this step must fix, in
      /// order of preference (a scalar or a list).
      FindingsFrom: string list }

let emptyConfig =
    { Outputs = []; RequiredOutputs = []; Modules = []; TaskId = None; WorkKind = None; Diagnose = false; DeclaredFiles = []; FindingsFrom = [] }

let rec private findStep (steps: YamlSequenceNode) (id: string) : YamlMappingNode option =
    steps.Children
    |> Seq.tryPick (fun item ->
        match item with
        | :? YamlMappingNode as step ->
            if Lanes.tryScalar step "id" = Some id then
                Some step
            else
                let nested =
                    [ "steps"; "then"; "else" ]
                    |> List.tryPick (fun k -> Lanes.trySequence step k |> Option.bind (fun s -> findStep s id))
                match nested with
                | Some s -> Some s
                | None ->
                    match Lanes.tryNode step "step" with
                    | Some(:? YamlMappingNode as inner) ->
                        let one = YamlSequenceNode()
                        one.Add(inner)
                        findStep one id
                    | _ -> None
        | _ -> None)

/// Where an engine step id sits in the workflow (research "D entry spikes" (b)): iteration 1 plain,
/// iteration N >= 2 `<loop>:<id>:<N-1>`, a fan-out child `<fan>:<template>:<i>`, inside a loop from
/// iteration 2 `<loop>:<fan>:<N-1>:<template>:<i>`. Steps inside an `if` keep their plain id.
type StepAddress =
    { StepId: string
      /// Id of the step definition in the workflow YAML.
      Template: string
      /// Enclosing `do-while`/`while` when the id carries an iteration (N >= 2 only).
      Loop: string option
      /// 1-based loop iteration (1 for the first iteration and outside loops).
      Iteration: int
      /// Fan-out parent of a fan-out child.
      FanOut: string option
      /// 0-based item index of a fan-out child.
      ItemIndex: int option }

let private plainAddress (stepId: string) =
    { StepId = stepId; Template = templateStepId stepId; Loop = None; Iteration = 1; FanOut = None; ItemIndex = None }

let private stepTypeOf (m: YamlMappingNode) = Lanes.tryScalar m "type" |> Option.defaultValue ""

let private isLoopType (t: string) = t = "do-while" || t = "while"

let private templateOf (m: YamlMappingNode) : YamlMappingNode option =
    match Lanes.tryNode m "step" with
    | Some(:? YamlMappingNode as inner) -> Some inner
    | _ -> None

let private natural (s: string) : int option =
    match Int32.TryParse(s, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
    | true, n -> Some n
    | _ -> None

/// The step id's address and its definition in the workflow (None when not found). The id is walked
/// against the YAML (loop body, fan-out template), so two templates with the same id in different loops
/// resolve to their own definition; anything else falls back to a deep search by template id.
let resolveStep (workflow: YamlMappingNode option) (stepId: string) : StepAddress * YamlMappingNode option =
    let root = workflow |> Option.bind (fun wf -> Lanes.trySequence wf "steps")
    let deep (id: string) = root |> Option.bind (fun s -> findStep s id)
    let inBody (parent: YamlMappingNode) (id: string) = Lanes.trySequence parent "steps" |> Option.bind (fun s -> findStep s id)
    let templateNamed (fan: YamlMappingNode) (id: string) =
        templateOf fan |> Option.filter (fun t -> Lanes.tryScalar t "id" = Some id)
    let fallback () = plainAddress stepId, deep (templateStepId stepId)
    let parts = stepId.Split(':')
    match parts with
    | [| _ |] -> plainAddress stepId, deep stepId
    | [| first; middle; last |] ->
        match deep first, natural last with
        | Some s0, Some n when stepTypeOf s0 = "fan-out" && (templateNamed s0 middle).IsSome ->
            { plainAddress stepId with Template = middle; FanOut = Some first; ItemIndex = Some n }, templateNamed s0 middle
        | Some s0, Some n when isLoopType (stepTypeOf s0) && (inBody s0 middle).IsSome ->
            { plainAddress stepId with Template = middle; Loop = Some first; Iteration = n + 1 }, inBody s0 middle
        | _ -> fallback ()
    | [| loop; fan; iter; template; index |] ->
        let resolved =
            deep loop
            |> Option.filter (fun l -> isLoopType (stepTypeOf l))
            |> Option.bind (fun l -> inBody l fan)
            |> Option.filter (fun f -> stepTypeOf f = "fan-out")
            |> Option.bind (fun f -> templateNamed f template)
        match resolved, natural iter, natural index with
        | Some def, Some n, Some i ->
            { plainAddress stepId with Template = template; Loop = Some loop; Iteration = n + 1; FanOut = Some fan; ItemIndex = Some i }, Some def
        | _ -> fallback ()
    | _ -> fallback ()

/// The address of an engine step id (see `resolveStep`).
let stepAddress (workflow: YamlMappingNode option) (stepId: string) : StepAddress = fst (resolveStep workflow stepId)

/// E10 (pure): the engine execution order of a run key's step, for the runs board and the report: the step's position
/// in the workflow (top-level index, then the index inside a body; `else` after `then`), with the loop iteration right
/// after the index of the enclosing loop, and the fan-out item index last. A step not in the workflow sorts last.
let stepOrderKey (workflow: YamlMappingNode option) (stepId: string) : int list =
    let address = stepAddress workflow stepId
    let children (m: YamlMappingNode) : (int * YamlMappingNode) list =
        let seqOf (k: string) (offset: int) =
            match Lanes.trySequence m k with
            | Some s ->
                s.Children
                |> Seq.choose (fun n -> match n with :? YamlMappingNode as c -> Some c | _ -> None)
                |> Seq.mapi (fun j c -> offset + j, c)
                |> Seq.toList
            | None -> []
        seqOf "steps" 0 @ seqOf "then" 0 @ seqOf "else" 500 @ (templateOf m |> Option.map (fun t -> [ 0, t ]) |> Option.defaultValue [])
    // A fan-out child is found through its own fan-out step (two fan-outs may share a template id).
    let target = defaultArg address.FanOut address.Template
    let rec find (items: (int * YamlMappingNode) list) : (int * YamlMappingNode) list option =
        items
        |> List.tryPick (fun (i, m) ->
            if Lanes.tryScalar m "id" = Some target then
                match address.FanOut, templateOf m with
                | Some _, Some t -> Some [ (i, m); (0, t) ]
                | _ -> Some [ i, m ]
            else find (children m) |> Option.map (fun rest -> (i, m) :: rest))
    let top =
        workflow
        |> Option.bind (fun wf -> Lanes.trySequence wf "steps")
        |> Option.map (fun s -> s.Children |> Seq.choose (fun n -> match n with :? YamlMappingNode as c -> Some c | _ -> None) |> Seq.indexed |> Seq.toList)
        |> Option.defaultValue []
    match find top with
    | None -> [ Int32.MaxValue ]
    | Some path ->
        let last = List.length path - 1
        [ for (n, (i, m)) in List.indexed path do
              yield i
              if n < last && isLoopType (stepTypeOf m) then yield address.Iteration
          match address.ItemIndex with
          | Some k -> yield k
          | None -> () ]

/// The fan-out batch a child id belongs to: the id without its trailing `:<template>:<i>` (`fan`,
/// `loop:fan:1`). None for a step that is not a fan-out child.
let batchOf (address: StepAddress) : string option =
    match address.FanOut, address.ItemIndex with
    | Some _, Some _ ->
        let parts = address.StepId.Split(':')
        Some(String.Join(":", parts |> Array.take (parts.Length - 2)))
    | _ -> None

/// `outputs`, `required_outputs` and `modules` of the step that produced `stepId`, from a workflow root.
let stepConfig (workflow: YamlMappingNode) (stepId: string) : StepConfig =
    let list (m: YamlMappingNode) (key: string) =
        match Lanes.trySequence m key with
        | Some s -> s.Children |> Seq.map Lanes.scalarText |> Seq.filter (fun x -> x <> "") |> Seq.toList
        | None -> []
    match snd (resolveStep (Some workflow) stepId) with
    | Some step ->
        let declared =
            match list step "declared_files" with
            | [] -> list step "files"
            | xs -> xs
        { Outputs = list step "outputs"
          RequiredOutputs = list step "required_outputs"
          Modules = list step "modules"
          TaskId = Lanes.tryScalar step "task_id" |> Option.bind nonBlank
          WorkKind = Lanes.tryScalar step "work_kind" |> Option.bind nonBlank
          Diagnose = (Lanes.tryScalar step "diagnose" |> Option.exists (fun v -> v.Trim().ToLowerInvariant() = "true"))
          DeclaredFiles = declared
          FindingsFrom =
            match list step "findings_from" with
            | [] -> Lanes.tryScalar step "findings_from" |> Option.bind nonBlank |> Option.toList
            | xs -> xs }
    | None -> emptyConfig

// ---------------------------------------------------------------------------
// Control flow (pure, T094): skipped `if` bodies, fan-out items, overlap check, batch test step
// ---------------------------------------------------------------------------

/// One agent or gate step the engine did not run because its `if` took the other branch.
type Skip =
    { IfId: string
      Condition: string
      ConditionResult: bool
      StepId: string
      StepType: string }

let rec private agentAndGateSteps (steps: YamlSequenceNode) : (string * string) list =
    steps.Children
    |> Seq.toList
    |> List.collect (fun item ->
        match item with
        | :? YamlMappingNode as m ->
            let own =
                match Lanes.tryScalar m "id", stepTypeOf m with
                | Some id, ("agent" | "gate" as t) -> [ id, t ]
                | _ -> []
            let nested = [ "steps"; "then"; "else" ] |> List.collect (fun k -> Lanes.trySequence m k |> Option.map agentAndGateSteps |> Option.defaultValue [])
            let template =
                match templateOf m with
                | Some t ->
                    let one = YamlSequenceNode()
                    one.Add(t)
                    agentAndGateSteps one
                | None -> []
            own @ nested @ template
        | _ -> [])

/// Agent and gate steps in the untaken branch of every completed `if` (`then` when `condition_result` is
/// false, `else` when it is true), in engine-id then workflow order.
let skippedSteps (workflow: YamlMappingNode option) (engine: EngineState) : Skip list =
    engine.Steps
    |> Map.toList
    |> List.choose (fun (id, s) ->
        if s.Type = "if" && s.Status = "completed" then s.ConditionResult |> Option.map (fun c -> id, c) else None)
    |> List.collect (fun (ifId, result) ->
        match snd (resolveStep workflow ifId) with
        | Some def ->
            let body = Lanes.trySequence def (if result then "else" else "then")
            let condition = Lanes.tryScalar def "condition" |> Option.defaultValue ""
            body
            |> Option.map agentAndGateSteps
            |> Option.defaultValue []
            |> List.map (fun (sid, t) -> { IfId = ifId; Condition = condition; ConditionResult = result; StepId = sid; StepType = t })
        | None -> [])

/// `step_skipped` events for skips not yet recorded for this engine run (idempotent across `step next`).
let skipEvents (at: string) (engineRunId: string) (prior: JournalEvent list) (skips: Skip list) : JournalEvent list =
    let seen =
        prior
        |> List.filter (fun e -> e.Type = "step_skipped" && jstr e.Payload "engine_run_id" = Some engineRunId)
        |> List.choose (fun e -> match jstr e.Payload "if_id", jstr e.Payload "step_id" with Some i, Some s -> Some(i, s) | _ -> None)
        |> Set.ofList
    skips
    |> List.filter (fun s -> not (seen.Contains(s.IfId, s.StepId)))
    |> List.distinctBy (fun s -> s.IfId, s.StepId)
    |> List.map (fun s ->
        let p = JsonObject()
        p["key"] <- JsonValue.Create(keyOf s.StepId)
        p["step_id"] <- JsonValue.Create(s.StepId)
        p["step_type"] <- JsonValue.Create(s.StepType)
        p["engine_run_id"] <- JsonValue.Create(engineRunId)
        p["if_id"] <- JsonValue.Create(s.IfId)
        p["condition"] <- JsonValue.Create(s.Condition)
        p["condition_result"] <- JsonValue.Create(s.ConditionResult)
        let branch = if s.ConditionResult then "else" else "then"
        let word = if s.ConditionResult then "true" else "false"
        p["reason"] <- JsonValue.Create($"if '{s.IfId}' took the other branch ({s.Condition} was {word}); its {branch} body did not run")
        { At = at; Type = "step_skipped"; Agent = None; Payload = p })

/// The engine-provided fan-out item of a card (`item` object: `id`, `title`, `files[]`), if any.
type FanItem =
    { Id: string option
      Title: string option
      Files: string list
      /// `work_kind` of the plan item (spec 014 E2).
      WorkKind: string option }

let fanItem (card: JsonObject) : FanItem option =
    let flagged =
        match card["inside_fan_out"] with
        | :? JsonValue as v -> v.GetValueKind() <> JsonValueKind.False
        | _ -> true
    match card["item"] with
    | :? JsonObject as item when flagged -> Some { Id = jstr item "id"; Title = jstr item "title"; Files = jstrList item "files"; WorkKind = jstr item "work_kind" }
    | _ -> None

/// One open card of a fan-out batch for the overlap check (FR-094).
type BatchCard =
    { Key: string
      TaskId: string
      Files: string list
      /// Already handed out (a run record that is not closed, failed or aborted): never held back.
      Out: bool }

/// A card held back because its declared files overlap a card that is out or offered now.
type HeldCard =
    { Key: string
      TaskId: string
      HeldBy: string
      HeldByKey: string
      Overlap: string * string }

/// FR-094, SC-027: the largest prefix-greedy subset of a batch (cards out first, then item order) whose
/// declared file sets do not overlap; every other card is held with the task it waits for.
let serializeBatch (cards: BatchCard list) : BatchCard list * HeldCard list =
    let ordered = (cards |> List.filter (fun c -> c.Out)) @ (cards |> List.filter (fun c -> not c.Out))
    let chosen, held =
        ordered
        |> List.fold
            (fun (chosen: BatchCard list, held: HeldCard list) c ->
                if c.Out then
                    chosen @ [ c ], held
                else
                    match chosen |> List.tryPick (fun o -> HandoffRules.filesOverlap c.Files o.Files |> Option.map (fun pair -> o, pair)) with
                    | Some(o, pair) -> chosen, held @ [ { Key = c.Key; TaskId = c.TaskId; HeldBy = o.TaskId; HeldByKey = o.Key; Overlap = pair } ]
                    | None -> chosen @ [ c ], held)
            ([], [])
    chosen, held

/// `batch_serialized` events for held cards not yet recorded (one per held key and blocker).
let serializedEvents (at: string) (prior: JournalEvent list) (held: HeldCard list) : JournalEvent list =
    let seen =
        prior
        |> List.filter (fun e -> e.Type = "batch_serialized")
        |> List.choose (fun e -> match jstr e.Payload "key", jstr e.Payload "held_by_key" with Some k, Some b -> Some(k, b) | _ -> None)
        |> Set.ofList
    held
    |> List.filter (fun h -> not (seen.Contains(h.Key, h.HeldByKey)))
    |> List.map (fun h ->
        let p = JsonObject()
        p["key"] <- JsonValue.Create(h.Key)
        p["task_id"] <- JsonValue.Create(h.TaskId)
        p["held_by"] <- JsonValue.Create(h.HeldBy)
        p["held_by_key"] <- JsonValue.Create(h.HeldByKey)
        p["tasks"] <- strArray [ h.HeldBy; h.TaskId ]
        p["files"] <- strArray [ fst h.Overlap; snd h.Overlap ]
        { At = at; Type = "batch_serialized"; Agent = None; Payload = p })

/// The order of a card inside its batch: its item index (numeric, so `__10` comes after `__2`).
let private itemOrder (workflow: YamlMappingNode option) (c: CardFile) : int * string =
    let id = defaultArg (jstr c.Card "step_id") c.Key
    defaultArg (stepAddress workflow id).ItemIndex Int32.MaxValue, c.Key

/// Split pending agent cards into the ones to offer and the held ones. Cards outside a fan-out batch
/// pass through. `runState` gives a card's run state (None: no run record yet).
let rec planBatches
    (workflow: YamlMappingNode option)
    (runState: CardFile -> RunState option)
    (pending: CardFile list)
    : CardFile list * HeldCard list =
    planBatchesWith id workflow runState pending

/// `planBatches` with each declared entry mapped first by `canon` (Q9: an in-project link alias resolved to its real
/// path, so `linkdir/a.txt` and `src/a.txt` are seen as one file).
and planBatchesWith
    (canon: string -> string)
    (workflow: YamlMappingNode option)
    (runState: CardFile -> RunState option)
    (pending: CardFile list)
    : CardFile list * HeldCard list =
    let batchKey (c: CardFile) = batchOf (stepAddress workflow (defaultArg (jstr c.Card "step_id") c.Key))
    let heldAll =
        pending
        |> List.choose (fun c -> batchKey c |> Option.map (fun b -> b, c))
        |> List.groupBy fst
        |> List.collect (fun (_, members) ->
            let open' =
                members
                |> List.map snd
                |> List.filter (fun c -> isOpenCard (runState c))
                |> List.sortBy (itemOrder workflow)
            if open'.Length < 2 then
                []
            else
                let asBatch (c: CardFile) : BatchCard =
                    let item = fanItem c.Card
                    let files =
                        match item |> Option.map (fun i -> i.Files) with
                        | Some(_ :: _ as fs) -> fs
                        | _ -> jstrList c.Card "declared_files"
                    { Key = c.Key
                      TaskId = item |> Option.bind (fun i -> i.Id) |> Option.orElse (jstr c.Card "task_id") |> Option.defaultValue c.Key
                      Files = files |> List.map canon
                      Out = (runState c).IsSome }
                snd (serializeBatch (open' |> List.map asBatch)))
    let heldKeys = heldAll |> List.map (fun h -> h.Key) |> Set.ofList
    pending |> List.filter (fun c -> not (heldKeys.Contains c.Key)), heldAll

let rec private siblingsOf (steps: YamlSequenceNode) (id: string) : (YamlMappingNode list * int) option =
    let items = steps.Children |> Seq.choose (fun n -> match n with :? YamlMappingNode as m -> Some m | _ -> None) |> Seq.toList
    match items |> List.tryFindIndex (fun m -> Lanes.tryScalar m "id" = Some id) with
    | Some i -> Some(items, i)
    | None ->
        items
        |> List.tryPick (fun m -> [ "steps"; "then"; "else" ] |> List.tryPick (fun k -> Lanes.trySequence m k |> Option.bind (fun s -> siblingsOf s id)))

/// FR-096: the fan-out batch an agent step tests. The step must follow a `fan-out` in its sequence, with
/// only `fan-in` steps between them. Returns the batch prefix of the same iteration (`fan`, `loop:fan:1`).
let testedBatch (workflow: YamlMappingNode option) (stepId: string) : string option =
    let address = stepAddress workflow stepId
    if address.FanOut.IsSome then
        None
    else
        workflow
        |> Option.bind (fun wf -> Lanes.trySequence wf "steps")
        |> Option.bind (fun s -> siblingsOf s address.Template)
        |> Option.bind (fun (items, i) ->
            items
            |> List.take i
            |> List.rev
            |> List.skipWhile (fun m -> stepTypeOf m = "fan-in")
            |> List.tryHead
            |> Option.filter (fun m -> stepTypeOf m = "fan-out")
            |> Option.bind (fun m -> Lanes.tryScalar m "id"))
        |> Option.map (fun fan ->
            match address.Loop with
            | Some loop when address.Iteration >= 2 -> $"{loop}:{fan}:{address.Iteration - 1}"
            | _ -> fan)

/// The `do-while`/`while` step whose body holds `id` as a direct child: (loop id, body step ids in order).
let rec private enclosingLoop (steps: YamlSequenceNode) (id: string) : (string * string list) option =
    steps.Children
    |> Seq.choose (fun n -> match n with :? YamlMappingNode as m -> Some m | _ -> None)
    |> Seq.tryPick (fun m ->
        let direct =
            if isLoopType (stepTypeOf m) then
                Lanes.trySequence m "steps"
                |> Option.map (fun body ->
                    body.Children
                    |> Seq.choose (fun n -> match n with :? YamlMappingNode as b -> Lanes.tryScalar b "id" | _ -> None)
                    |> Seq.toList)
                |> Option.filter (List.contains id)
                |> Option.bind (fun ids -> Lanes.tryScalar m "id" |> Option.map (fun l -> l, ids))
            else
                None
        match direct with
        | Some d -> Some d
        | None -> [ "steps"; "then"; "else" ] |> List.tryPick (fun k -> Lanes.trySequence m k |> Option.bind (fun s -> enclosingLoop s id)))

/// The engine step id of `id` in iteration `n` (1-based) of `loop`: plain in iteration 1, `<loop>:<id>:<n-1>` after.
let iterationStepId (loop: string) (id: string) (n: int) : string = if n <= 1 then id else $"{loop}:{id}:{n - 1}"

/// `findings_from` (T096): the engine step id whose handoff holds the findings `stepId` must fix. Candidates are
/// tried in order. A candidate in the same loop body resolves to this iteration when it comes before the step in
/// the body, else to the previous iteration (none in iteration 1: the next candidate is tried). A candidate
/// outside the loop resolves to its plain id. `fix` with `[reconverge, converge]`: `converge` in iteration 1,
/// `reconverge` in iteration 2, `<loop>:reconverge:<N-2>` in iteration N >= 3.
let findingsStepId (workflow: YamlMappingNode option) (stepId: string) : string option =
    let address, def = resolveStep workflow stepId
    let root = workflow |> Option.bind (fun wf -> Lanes.trySequence wf "steps")
    let candidates =
        match def, workflow with
        | Some _, Some wf -> (stepConfig wf stepId).FindingsFrom
        | _ -> []
    let loop = root |> Option.bind (fun r -> enclosingLoop r address.Template)
    let exists (id: string) = root |> Option.bind (fun r -> findStep r id) |> Option.isSome
    candidates
    |> List.tryPick (fun c ->
        match loop with
        | Some(l, body) when List.contains c body ->
            let self = body |> List.findIndex ((=) address.Template)
            let other = body |> List.findIndex ((=) c)
            let n = if other < self then address.Iteration else address.Iteration - 1
            if n >= 1 then Some(iterationStepId l c n) else None
        | _ when exists c -> Some c
        | _ -> None)

/// FR-095 inside a parallel batch: siblings share one working tree, so a changed path that a sibling of the
/// same batch declares, whose set does not overlap this card's (it may run alongside), is that sibling's
/// work and not this card's. A sibling that overlaps never runs alongside, so its paths are not excused.
/// Q15/U7 (pure): a changed path that holds a declared entry: the entry lies under it (git reports a submodule, or a
/// link that replaced a declared folder, by that path).
let holdsEntry (path: string) (entry: string) : bool =
    let p = (HandoffRules.pathKey path).TrimEnd('/')
    let e = HandoffRules.pathKey entry
    p <> "" && e.StartsWith(p + "/", StringComparison.Ordinal)

/// A declared entry covers a changed path, or the path holds it (see `holdsEntry`).
let attributable (entry: string) (path: string) : bool = HandoffRules.declaredMatch entry path || holdsEntry path entry

let excuseSiblings (own: string list) (siblings: string list list) (changed: string list) : string list =
    let alongside = siblings |> List.filter (fun s -> not s.IsEmpty && (HandoffRules.filesOverlap own s).IsNone)
    changed
    |> List.filter (fun p ->
        own |> List.exists (fun e -> attributable e p)
        || not (alongside |> List.exists (List.exists (fun e -> attributable e p))))

/// U8 (pure): what a step of a lane that delivers no code may change or create: `specs/**`, `docs/**`, the top-level
/// `CONTEXT.md` and `GLOSSARY.md`, and its own session folder.
let nonCodeAllowed (session: string) (path: string) : bool =
    let k = HandoffRules.pathKey path
    k.StartsWith("specs/", StringComparison.Ordinal)
    || k.StartsWith("docs/", StringComparison.Ordinal)
    || k = "context.md"
    || k = "glossary.md"
    || k.StartsWith("_code_agent/" + HandoffRules.pathKey session + "/", StringComparison.Ordinal)

let nonCodeAllowedText =
    "the lane delivers no code: a step may change or create only files under specs/ and docs/, the top-level CONTEXT.md and GLOSSARY.md, and its session folder"

/// U4: `orchestration.generated_files` of the manifest (globs or folders, e.g. lock files).
let generatedFiles (manifest: JsonObject option) : string list =
    manifest
    |> Option.bind (fun m -> jobj m "orchestration")
    |> Option.map (fun o -> jstrList o "generated_files")
    |> Option.defaultValue []
    // The same rules as a declared file: no bare glob (`**` would switch the check off), no protected area.
    |> List.filter (fun g -> (HandoffRules.fileEntryProblem g).IsNone && (HandoffRules.declaredAreaProblem g).IsNone)

/// Declared files of a batch card: the enriched `declared_files`, else the stub item's `files`.
let cardDeclaredFiles (card: JsonObject) : string list =
    match jstrList card "declared_files" with
    | [] -> fanItem card |> Option.map (fun i -> i.Files) |> Option.defaultValue []
    | xs -> xs

/// Task ids of a batch, in item order: the item `id`, else the card `task_id`, else the key.
let batchTaskIds (workflow: YamlMappingNode option) (batch: string) (cards: CardFile list) : string list =
    cards
    |> List.filter (fun c -> batchOf (stepAddress workflow (defaultArg (jstr c.Card "step_id") c.Key)) = Some batch)
    |> List.sortBy (itemOrder workflow)
    |> List.map (fun c ->
        fanItem c.Card |> Option.bind (fun i -> i.Id) |> Option.orElse (jstr c.Card "task_id") |> Option.defaultValue c.Key)
    |> List.distinct

/// FR-096: the event when the test step after a batch reports `result: failed`; the failure belongs to the
/// whole batch, not to one task.
let batchFailedEvent (at: string) (key: string) (attempt: int) (batch: string list) : JournalEvent =
    let p = JsonObject()
    p["key"] <- JsonValue.Create(key)
    p["attempt"] <- JsonValue.Create(attempt)
    p["batch"] <- strArray batch
    p["reason"] <- JsonValue.Create($"""the combined test run after the batch failed; attributed to tasks {String.Join(", ", batch)}""")
    { At = at; Type = "batch_test_failed"; Agent = None; Payload = p }

// ---------------------------------------------------------------------------
// Card enrichment and brief (pure, T037)
// ---------------------------------------------------------------------------

/// `registry.json` `roles{role}`.
type RoleEntry =
    { Agent: string
      Layer: string
      Path: string
      Tier: string option }

let roleEntry (registry: JsonObject) (role: string) : RoleEntry option =
    jobj registry "roles"
    |> Option.bind (fun roles -> jobj roles role)
    |> Option.bind (fun r ->
        match jstr r "agent", jstr r "path" with
        | Some agent, Some path ->
            Some { Agent = agent; Layer = defaultArg (jstr r "layer") ""; Path = path; Tier = jstr r "tier" }
        | _ -> None)

/// Escalated tier from `run.json` first, then the registry tier, else `strong` (data-model: a record
/// without a tier reads as strong).
let chooseTier (runTier: string option) (registryTier: string option) : string =
    runTier |> Option.orElse registryTier |> Option.defaultValue "strong"

/// Manifest `orchestration.models.{host}.{tier}`; None when absent (the card then has no `model`).
let modelFor (manifest: JsonObject option) (host: string) (tier: string) : string option =
    manifest
    |> Option.bind (fun m -> jobj m "orchestration")
    |> Option.bind (fun o -> jobj o "models")
    |> Option.bind (fun ms -> jobj ms host)
    |> Option.bind (fun h -> jstr h tier)

/// Command file of a `/speckit.*` command on the host, from the adapter table (HostAdapters.fs, T096):
/// `speckit.implement` → claude `.claude/skills/speckit-implement/SKILL.md`, copilot `.github/skills/...`.
let commandFile (host: string) (command: string option) : string option = HostAdapters.commandFile host command

type Enrichment =
    { Session: string
      WorkflowId: string
      EngineRunId: string
      /// The lane host (HostAdapters.chooseLaneHost); its adapter row gives `isolation` and `dispatch`.
      Host: string
      /// Absolute project root: the working directory of a headless run.
      ProjectRoot: string
      /// Manifest `orchestration.hosts.<host>.extra_args` (opt-in, appended verbatim to a headless argv).
      ExtraArgs: string list
      Entry: RoleEntry
      Tier: string
      Model: string option
      TaskId: string option
      Inputs: string list
      Config: StepConfig
      RetryCap: int
      /// Project-relative, forward slashes.
      BriefPath: string
      HandoffPath: string
      /// Workspace id the card is issued in (FR-100, T054).
      WorkspaceId: string option
      /// Placed `run_only` skill paths of the dispatched agent (T074), all under its own folder.
      PlacedSkills: string list
      /// Paths of the step's `modules[]` under the agent's own folder (T074).
      ModulePaths: string list
      /// The agent's own `modules/INDEX.md`, when it exists.
      ModuleIndex: string option
      /// Loop iteration (1-based) when the step id carries one (T094).
      Iteration: int option
      /// Fan-out item index of a fan-out child (T094).
      ItemIndex: int option
      /// FR-096: task ids of the fan-out batch this step tests (empty: not a batch test step).
      Batch: string list
      /// `findings_from` resolved (T096): engine step id, run key and project-relative handoff path of the review
      /// whose findings this step fixes.
      Findings: (string * string * string) option }

/// What `step next` resolved under `.agents/agents/<agent>/` for one card (T074, FR-102).
type Placed =
    { Skills: string list
      ModulePaths: string list
      Index: string option }

let emptyPlaced = { Skills = []; ModulePaths = []; Index = None }

/// `card_refused` payload: the path that broke FR-102 and why.
type PlacedRefusal =
    { Path: string
      /// `outside` (not under the agent's folder) or `missing` (under it, not on disk).
      Why: string }

/// True when `path` is a file path under `.agents/agents/<agent>/` with no `.` or `..` segment.
let insideAgentFolder (agent: string) (path: string) : bool =
    let p = path.Replace('\\', '/')
    p.StartsWith($".agents/agents/{agent}/", StringComparison.Ordinal)
    && agent <> ""
    && not (agent.Contains('/') || agent.Contains("..") || agent.Contains('\\'))
    && not (p.Split('/') |> Array.exists (fun seg -> seg = ".." || seg = "." || seg = ""))

/// FR-102 (pure): the skill paths of `agent` from the placement lock and the module paths of the step
/// config, each checked to sit under the agent's own folder, to stay there once links are followed (`resolvesInside`,
/// D6) and to exist. The first violation refuses.
let resolvePlacedChecked
    (agent: string)
    (lockEntries: Placement.Item list)
    (modules: string list)
    (exists: string -> bool)
    (resolvesInside: string -> bool)
    : Result<Placed, PlacedRefusal> =
    let skills =
        lockEntries
        |> List.filter (fun it -> it.Agent = agent && it.Kind = Placement.kindSkill)
        |> List.map (fun it -> ModuleIndex.skillPath agent it.Name)
        |> List.distinct
        |> List.sort
    let modulePaths = modules |> List.map (fun m -> ModuleIndex.modulePath agent m)
    let bad =
        (skills @ modulePaths)
        |> List.tryPick (fun p ->
            if not (insideAgentFolder agent p) then Some { Path = p; Why = "outside" }
            elif not (exists p) then Some { Path = p; Why = "missing" }
            elif not (resolvesInside p) then Some { Path = p; Why = "outside" }
            else None)
    match bad with
    | Some b -> Error b
    | None ->
        let index = ModuleIndex.indexPath agent
        Ok { Skills = skills; ModulePaths = modulePaths; Index = (if exists index then Some index else None) }

/// `resolvePlacedChecked` without the link check (tests of the path rules).
let resolvePlaced (agent: string) (lockEntries: Placement.Item list) (modules: string list) (exists: string -> bool) =
    resolvePlacedChecked agent lockEntries modules exists (fun _ -> true)

/// Follow every link on the way from `root` along the project-relative `rel`; the final absolute path. The root
/// itself is not resolved, so a project under a linked folder (`/tmp` on macOS) compares like for like.
let followLinks (root: string) (rel: string) : string =
    let mutable cur = root
    for seg in rel.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries) do
        let next = Path.Combine(cur, seg)
        let target =
            try
                let info: FileSystemInfo =
                    if Directory.Exists next then DirectoryInfo(next) :> FileSystemInfo else FileInfo(next) :> FileSystemInfo
                match info.ResolveLinkTarget(true) with
                | null -> None
                | t -> Some(Path.GetFullPath t.FullName)
            with _ -> None
        cur <- defaultArg target (Path.GetFullPath next)
    cur

/// True when `rel` (under `.agents/agents/<agent>/`) still lies in that folder once links are followed (D6).
let resolvesInsideAgent (project: string) (agent: string) (rel: string) : bool =
    let folder = followLinks project $".agents/agents/{agent}"
    let sep = string Path.DirectorySeparatorChar
    (followLinks project rel).StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + sep, StringComparison.Ordinal)

/// `step done` refusal when the agent's `modules/INDEX.md` is gone but the lock places modules for it (D7).
let missingIndexMessage (agent: string) : string =
    $"{ModuleIndex.indexPath agent} is missing, so the modules_loaded of the handoff cannot be checked; run: reins update (it regenerates the index), then run step done again"

/// D7 (pure): refuse `step done` when the lock places modules for `agent` and its index is missing.
let missingIndexRefusal (agent: string) (lockEntries: Placement.Item list) (indexExists: bool) : string option =
    if not indexExists && insideAgentFolder agent (ModuleIndex.indexPath agent)
       && lockEntries |> List.exists (fun i -> i.Agent = agent && i.Kind = Placement.kindModule) then
        Some(missingIndexMessage agent)
    else
        None

let refusalMessage (key: string) (r: PlacedRefusal) : string =
    let detail = if r.Why = "outside" then "outside the agent's folder" else "not found"
    $"card_refused: '{key}' lists a path that is {detail}: {r.Path} (reason: path_outside_agent_folder); run: reins update"

let private enrichedFields =
    set [ "kind"; "key"; "step_id"; "run_id"; "session"; "workflow_id"; "workspace_id"; "role"; "command"; "item"; "inside_fan_out"; "task_id"
          "inputs"; "outputs"; "required_outputs"; "modules"; "skills"; "module_paths"; "module_index"; "retry_cap"; "tier"; "model"; "agent"; "agent_layer"
          "agent_path"; "brief_path"; "handoff_path"; "isolation"; "dispatch"; "degraded"; "degraded_tools"
          "declared_files"; "work_kind"; "work_kind_note"; "diagnose"; "iteration"; "item_index"; "batch"; "findings_from"; "host"; "map_slice"; "diagnosis_handoff" ]

/// The enriched card (contract "Step card" plus `tier` and `model`). Stub fields not in the contract
/// (`task`, ...) are kept after the contract fields.
let enrichCard (stub: JsonObject) (e: Enrichment) : JsonObject =
    let o = JsonObject()
    let put (k: string) (v: JsonNode | null) = o[k] <- v
    let text (s: string) : JsonNode | null = JsonValue.Create(s)
    let optText (s: string option) : JsonNode | null = match s with Some v -> JsonValue.Create(v) | None -> null
    let stubNode (k: string) : JsonNode | null =
        match stub[k] with
        | null -> null
        | n -> n.DeepClone()
    let key = defaultArg (jstr stub "key") ""
    put "kind" (text "agent")
    put "key" (text key)
    put "step_id" (text (defaultArg (jstr stub "step_id") key))
    put "run_id" (text e.EngineRunId)
    put "session" (text e.Session)
    put "workflow_id" (text e.WorkflowId)
    match e.WorkspaceId with
    | Some w -> put "workspace_id" (text w)
    | None -> ()
    put "role" (optText (jstr stub "role"))
    put "command" (optText (jstr stub "command"))
    put "item" (stubNode "item")
    put "inside_fan_out" (match stub["inside_fan_out"] with null -> (JsonValue.Create(false) :> JsonNode) | n -> n.DeepClone())
    // T094: a fan-out child takes its task, task id and declared files from the engine-provided item.
    let item = fanItem stub
    put "task_id" (optText (e.TaskId |> Option.orElse (item |> Option.bind (fun i -> i.Id)) |> Option.orElse e.Config.TaskId))
    match item with
    | Some { Title = Some t; Id = Some id } -> put "task" (text $"{id}: {t}")
    | Some { Title = Some t } -> put "task" (text t)
    | _ -> ()
    match e.Iteration with
    | Some n -> put "iteration" (JsonValue.Create(n))
    | None -> ()
    match e.ItemIndex with
    | Some n -> put "item_index" (JsonValue.Create(n))
    | None -> ()
    if not e.Batch.IsEmpty then put "batch" (strArray e.Batch)
    match e.Findings with
    | Some(stepId, runKey, handoff) ->
        let f = JsonObject()
        f["step_id"] <- JsonValue.Create(stepId)
        f["key"] <- JsonValue.Create(runKey)
        f["handoff_path"] <- JsonValue.Create(handoff)
        put "findings_from" f
    | None -> ()
    // Spec 014 E2 (FR-051): the plan item's kind, else a marker in the task line, else the step's; unknown = not `fix`, said on the card.
    let kind, kindNote = Evidence.resolveWorkKind (item |> Option.bind (fun i -> i.WorkKind)) (item |> Option.bind (fun i -> i.Title)) e.Config.WorkKind
    match kind with
    | Some k -> put "work_kind" (text k)
    | None -> ()
    if jstr stub "role" = Some "implement" || e.Config.Diagnose then
        match kindNote with
        | Some n -> put "work_kind_note" (text n)
        | None -> ()
    if e.Config.Diagnose then put "diagnose" (JsonValue.Create(true))
    put "inputs" (strArray e.Inputs)
    put "outputs" (strArray e.Config.Outputs)
    if not e.Config.RequiredOutputs.IsEmpty then put "required_outputs" (strArray e.Config.RequiredOutputs)
    let declared =
        match item with
        | Some { Files = _ :: _ as files } -> files
        | _ -> e.Config.DeclaredFiles
    if not declared.IsEmpty then put "declared_files" (strArray declared)
    put "modules" (strArray e.Config.Modules)
    put "skills" (strArray e.PlacedSkills)
    if not e.ModulePaths.IsEmpty then put "module_paths" (strArray e.ModulePaths)
    match e.ModuleIndex with
    | Some p -> put "module_index" (text p)
    | None -> ()
    put "retry_cap" (JsonValue.Create(e.RetryCap))
    put "tier" (text e.Tier)
    match e.Model with
    | Some m -> put "model" (text m)
    | None -> ()
    put "agent" (text e.Entry.Agent)
    put "agent_layer" (text e.Entry.Layer)
    put "agent_path" (text e.Entry.Path)
    put "brief_path" (text e.BriefPath)
    put "handoff_path" (text e.HandoffPath)
    let adapter = HostAdapters.adapterFor e.Host
    put "host" (text adapter.Host)
    put "isolation" (text adapter.Isolation)
    put "dispatch" (HostAdapters.dispatchObject adapter e.Entry.Agent e.BriefPath e.ProjectRoot e.Model e.ExtraArgs)
    // A re-issued card is enriched again from its own earlier enrichment: fields this function owns are
    // never copied back (a model that is gone now must not survive from the old card).
    for KeyValue(k, v) in stub |> Seq.toList do
        if not (o.ContainsKey(k)) && not (enrichedFields.Contains(k)) then
            o[k] <- (match v with null -> null | n -> n.DeepClone())
    o

/// E11 (pure): the card with `host`, `isolation` and `dispatch` recomputed for `host` from the current manifest
/// (`orchestration.hosts.<host>.extra_args`), keeping the run's model. Used when `step next` reprints a card.
let refreshDispatch (manifest: JsonObject option) (host: string) (projectRoot: string) (model: string option) (card: JsonObject) : JsonObject =
    let o = card.DeepClone().AsObject()
    let adapter = HostAdapters.adapterFor host
    let agent = defaultArg (jstr card "agent") ""
    let brief = defaultArg (jstr card "brief_path") ""
    o["host"] <- JsonValue.Create(adapter.Host)
    o["isolation"] <- JsonValue.Create(adapter.Isolation)
    o["dispatch"] <- HostAdapters.dispatchObject adapter agent brief projectRoot model (HostAdapters.extraArgs manifest host)
    o

/// FR-100: a card (and its brief) issued in another workspace is refused. A card with no `workspace_id`
/// (issued before T054) is not a mismatch.
let workspaceMismatch (card: JsonObject) (current: string) : string option =
    match jstr card "workspace_id" with
    | Some w when w <> current ->
        let key = defaultArg (jstr card "key") "?"
        Some $"card '{key}' was issued in workspace {w}, but this is workspace {current}: run it in the workspace it came from (reins workspace card)"
    | _ -> None

let private itemText (card: JsonObject) : string option =
    match card["item"] with
    | null -> None
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> Option.ofObj s
        | _ -> Some(v.ToJsonString())
    | n -> Some(n.ToJsonString())

/// FR-101 for every subagent (follow-up decision 5): one fixed line in every brief.
let wrongWorkspaceBriefLine =
    "- If this brief looks meant for another project or chat, stop and say so in the handoff instead of acting."

/// The `/speckit.*` command of a card whose host command file is not on disk in the project (F2): the brief then
/// names the command only. None when the card has no such command or the file exists.
let missingCommandFile (fileExists: string -> bool) (host: string) (card: JsonObject) : (string * string) option =
    let command = jstr card "command"
    match command, commandFile host command with
    | Some c, Some f when not (fileExists f) -> Some(c, f)
    | _ -> None

/// One WARN line for `step next` when any offered card's command file is missing (printed once per call).
let commandFileWarning (fileExists: string -> bool) (host: string) (cards: JsonObject list) : string option =
    match cards |> List.choose (missingCommandFile fileExists host) |> List.distinct with
    | [] -> None
    | missing ->
        let shown = String.Join(", ", missing |> List.map (fun (c, f) -> $"{c} ({f})"))
        Some $"WARN command file(s) not installed for host {host}: {shown}; the brief names the command only (fix: reins update re-initialises Spec Kit for the host)"

/// `brief.md` from the contract template. Paths and ids only; no file is read here. `refused` holds the
/// reasons of the previous attempt's refusal (same step's retry only, contract "Brief"). `commandFileExists`
/// tells whether a project-relative command file is on disk (F2); `renderBrief` assumes it is.
let rec renderBrief
    (card: JsonObject)
    (attempt: int)
    (host: string)
    (moduleIndex: string option)
    (instructionsIndex: string option)
    (refused: string list)
    : string =
    renderBriefWith (fun _ -> true) card attempt host moduleIndex instructionsIndex refused

and renderBriefWith
    (commandFileExists: string -> bool)
    (card: JsonObject)
    (attempt: int)
    (host: string)
    (moduleIndex: string option)
    (instructionsIndex: string option)
    (refused: string list)
    : string =
    let s (k: string) = defaultArg (jstr card k) ""
    let joinOr (empty: string) (xs: string list) = if xs.IsEmpty then empty else String.Join(", ", xs)
    let sb = StringBuilder()
    // E2 (defence in depth): a value from a handoff (task id, title, file, refusal reason) never starts a new line.
    let line (t: string) = sb.Append(HandoffRules.oneLine t).Append('\n') |> ignore
    let cap = defaultArg (jint card "retry_cap") 0
    line $"""# Step {s "step_id"} — role {s "role"} (run {s "run_id"}, session {s "session"}, attempt {attempt}/{cap})"""
    line "You are running in isolation. You have no access to the orchestrator conversation."
    match jstr card "workspace_id" with
    | Some w -> line $"- Workspace: {w} (refused when run in another workspace)"
    | None -> ()
    line $"""- Role definition: {s "agent_path"}"""
    let command = jstr card "command"
    match command, commandFile host command with
    | Some c, Some f when commandFileExists f -> line $"- Command to run: {c} — file {f} (per host adapter)"
    | Some c, Some _ -> line $"- Command to run: {c} (command name only: its command file for host {host} is not installed in this project)"
    | Some c, None -> line $"- Command to run: {c}"
    | None, _ -> line "- Command to run: none; do the work of your role as the role definition says"
    match jstr card "task_id" with
    | Some t -> line $"- Task: {t} (br show {t})"
    | None -> ()
    match itemText card with
    | Some i -> line $"- Item: {i}"
    | None -> ()
    match jstrList card "declared_files" with
    | [] -> ()
    | files -> line $"""- Files you may change (changes outside are refused): {String.Join(", ", files)}"""
    // Spec 014 E2 (FR-051, FR-052): what a `fix` task must prove, or why the task is not treated as one.
    match jstr card "work_kind", cardIsDiagnose card with
    | Some "fix", true ->
        line "- Work kind: fix, DIAGNOSE run: read and run code, change no tracked file; hand back the top-level evidence object (symptom, reproduction, cause as file:line, mechanism, ruled_out)"
    | Some "fix", false ->
        line "- Work kind: fix. The top-level evidence object is required: symptom, reproduction, cause (file:line), mechanism, ruled_out, blast_radius{found_by: map|query|structural|fallback}, test{ref} or {none_reason}; a citation to a missing file:line or a symbol absent from the code map is refused (module implement-evidence)"
    | Some k, _ -> line $"- Work kind: {k}. Cite the map or search you used; evidence is checked only when you cite file:line or a symbol"
    | None, _ ->
        match jstr card "work_kind_note" with
        | Some n -> line $"- Work kind: {n}"
        | None -> ()
    match jstr card "diagnosis_handoff" with
    | Some d -> line $"- Diagnosis: {d} (the accepted diagnose run of this task; read its evidence, check it against the code, extend it with blast_radius and the test; do not start from nothing)"
    | None -> ()
    match jstr card "dossier" with
    | Some d ->
        line $"""- Dossier: {d}. Start from it, not from chat history; reins owner check must accept it before you assess (module owner-dossier)"""
        line $"""- Assessment: gate {s "owner_gate"}; put outputs.assessment in the handoff (schema in module owner-dossier). You are read-only: write nothing but the dossier"""
    | None -> ()
    match jstr card "review_verdict_file" with
    | Some v -> line $"""- Review verdict to read: {v} (when it exists); record what you read in assessment.verdict_read"""
    | None -> ()
    match jstrList card "batch" with
    | [] -> ()
    | tasks -> line $"""- Batch under test: tasks {String.Join(", ", tasks)}; report a failure for the batch as a whole"""
    match jobj card "findings_from" with
    | Some f ->
        let k = defaultArg (jstr f "key") ""
        let h = defaultArg (jstr f "handoff_path") ""
        line $"- Findings to fix: the review handoff of step {k} at {h} (its summary, artifacts and outputs)"
    | None -> ()
    match jstrList card "degraded_tools" with
    | [] -> ()
    | tools -> line $"""- Degraded: these tools are unavailable, work without them: {String.Join(", ", tools)}"""
    match refused with
    | [] -> ()
    | reasons -> line $"""- Previous handoff refused (attempt {attempt - 1}): {String.Join("; ", reasons)}. Fix these in the new handoff."""
    line $"""- Inputs (read as needed): {joinOr "none" (jstrList card "inputs")}"""
    let modules = sb.Append(HandoffRules.oneLine $"""- Required modules: {joinOr "none" (jstrList card "modules")}""")
    match moduleIndex with
    | Some p -> modules.Append(HandoffRules.oneLine $". Module index: {p}") |> ignore
    | None -> ()
    match instructionsIndex with
    | Some p -> modules.Append(HandoffRules.oneLine $"; project instructions: {p}") |> ignore
    | None -> ()
    modules.Append('\n') |> ignore
    line $"""- Output contract: {joinOr "none declared" (jstrList card "outputs")}; artifacts must exist on disk"""
    match jstrList card "required_outputs" with
    | [] -> ()
    | keys -> line $"""- Required keys in handoff outputs: {String.Join(", ", keys)}"""
    line $"""- Write the handoff to: {s "handoff_path"} (schema below; ≤ 8 KB; summary ≤ 800 chars)"""
    line "- Do not edit state.json, events.jsonl, run.json or card.json."
    line wrongWorkspaceBriefLine
    line ""
    line "Handoff schema: {\"result\": \"done\" | \"failed\" | \"blocked\", \"summary\": \"≤ 800 chars\", \"artifacts\": [\"repo-relative path\"], \"modules_loaded\": [\"module name\"], \"task_id\": \"the card task_id, when it has one\", \"outputs\": {}, \"memory\": [optional: {\"type\", \"body\" (1-2 sentences), \"scope\", \"scope_ref\"}]}. Never write \"accepted\"."
    sb.ToString()

// ---------------------------------------------------------------------------
// Budget (pure, T038, FR-046)
// ---------------------------------------------------------------------------

type BudgetCheck =
    { Used: int
      Limit: int
      Pct: int
      Status: Budget.BudgetStatus }

let checkBudget (used: int) (limit: int) : BudgetCheck =
    { Used = used; Limit = limit; Pct = Budget.percent used limit; Status = Budget.status used limit }

let budgetLine (b: BudgetCheck) : string =
    $"budget: orchestrator {b.Used}/{b.Limit} est_tokens ({b.Pct}%%) {Budget.statusName b.Status}"

let parseBudgetStatus (s: string) : Budget.BudgetStatus option =
    match s with
    | "ok" -> Some Budget.Ok
    | "warn" -> Some Budget.Warn
    | "over" -> Some Budget.Over
    | _ -> None

/// The event for a status change: `budget_warning` on a change to `warn`, `budget_exceeded
/// {action: checkpoint_required}` on a change to `over`. None when the status is the previous call's
/// status, or `ok`.
let budgetEvent (at: string) (previous: Budget.BudgetStatus option) (b: BudgetCheck) : JournalEvent option =
    if previous = Some b.Status then
        None
    else
        let payload (extra: (string * JsonNode) list) =
            let p = JsonObject()
            p["budget"] <- JsonValue.Create("orchestrator_tokens")
            p["actual"] <- JsonValue.Create(b.Used)
            p["limit"] <- JsonValue.Create(b.Limit)
            for (k, v) in extra do p[k] <- v
            p
        match b.Status with
        | Budget.Ok -> None
        | Budget.Warn -> Some { At = at; Type = "budget_warning"; Agent = None; Payload = payload [ "pct", JsonValue.Create(b.Pct) ] }
        | Budget.Over ->
            Some { At = at; Type = "budget_exceeded"; Agent = None; Payload = payload [ "action", JsonValue.Create("checkpoint_required") ] }

/// Event a fresh orchestrator session writes once (`step next --fresh`, later the session-start hook).
let sessionStartedType = "orchestrator_session_started"

let private payloadKey (e: JournalEvent) : string option = jstr e.Payload "key"

/// Start of the current orchestrator session: the later of the last `orchestrator_session_started` event
/// and the engine run start. Stamps are `yyyy-MM-ddTHH:mm:ssZ`, so ordinal order is time order.
let sessionBaseline (events: JournalEvent list) (engineStart: string) : string =
    events
    |> List.filter (fun e -> e.Type = sessionStartedType)
    |> List.map (fun e -> e.At)
    |> List.fold (fun acc a -> if String.CompareOrdinal(a, acc) > 0 then a else acc) engineStart

/// Orchestrator load of one orchestrator session (FR-046): kernel + lane card + one card per
/// `run_dispatched` since `since` + every card handed out now (`isNew`) + every card reprinted now that
/// is not among the dispatched ones + one handoff per `run_closed` since `since`.
let sessionLoad
    (kernel: int)
    (laneCard: int)
    (since: string)
    (events: JournalEvent list)
    (cardTokens: string -> int)
    (handoffTokens: string -> int)
    (printing: (string * int * bool) list)
    : int =
    let recent = events |> List.filter (fun e -> String.CompareOrdinal(e.At, since) >= 0)
    let keysOf (t: string) = recent |> List.filter (fun e -> e.Type = t) |> List.choose payloadKey
    let dispatched = keysOf "run_dispatched"
    let printedNow =
        printing |> List.filter (fun (k, _, isNew) -> isNew || not (List.contains k dispatched)) |> List.map (fun (_, n, _) -> n)
    Budget.orchestratorLoad kernel laneCard ((dispatched |> List.map cardTokens) @ printedNow) (keysOf "run_closed" |> List.map handoffTokens)

// ---------------------------------------------------------------------------
// Tool gate (pure, T039, FR-068, FR-071)
// ---------------------------------------------------------------------------

type ToolCheck =
    { Id: string
      Required: bool
      Status: string
      Fix: string option }

type ToolVerdict =
    { /// Failed `required` tools with no override: no card.
      Blocked: ToolCheck list
      /// Failed optional tools plus overridden required ones: the run is `degraded`.
      Degraded: string list
      /// Overrides used by this run (tool, reason); each is consumed.
      Overridden: (string * string) list }

let toolGate (checks: ToolCheck list) (overrides: (string * string) list) : ToolVerdict =
    let failed = checks |> List.filter (fun c -> c.Status <> "ok")
    let overridden =
        failed
        |> List.filter (fun c -> c.Required)
        |> List.choose (fun c -> overrides |> List.tryFind (fun (t, _) -> t = c.Id))
    let isOverridden (c: ToolCheck) = overridden |> List.exists (fun (t, _) -> t = c.Id)
    { Blocked = failed |> List.filter (fun c -> c.Required && not (isOverridden c))
      Degraded = failed |> List.filter (fun c -> not c.Required || isOverridden c) |> List.map (fun c -> c.Id)
      Overridden = overridden }

/// A status file is reused while `checked_at` is within `freshness_minutes`.
let statusFresh (checkedAt: string option) (freshnessMinutes: int) (now: DateTime) : bool =
    match checkedAt with
    | Some s ->
        match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AdjustToUniversal ||| Globalization.DateTimeStyles.AssumeUniversal) with
        | true, t -> (now - t).TotalMinutes >= 0.0 && (now - t).TotalMinutes <= float freshnessMinutes
        | _ -> false
    | None -> false

/// Manifest value at a dotted path (`tracker.type`), as text.
let manifestText (manifest: JsonObject option) (dotted: string) : string option =
    let rec walk (node: JsonNode | null) (keys: string list) =
        match keys, node with
        | [], (:? JsonValue as v) ->
            match v.TryGetValue<string>() with
            | true, s -> nonBlank s
            | _ -> Some(v.ToJsonString())
        | k :: rest, (:? JsonObject as o) -> walk o[k] rest
        | _ -> None
    match manifest with
    | Some m -> walk m (dotted.Split('.') |> Array.toList)
    | None -> None

/// Whether a tool is checked at all for this project, as `Tools.checkTool` decides: `applies_if` holds and
/// there is a probe (or one for the host). A tool that does not apply never forces a new check.
let toolApplies (manifest: JsonObject option) (host: string) (t: Tools.ToolReq) : bool =
    let applies =
        match t.AppliesIf with
        | None -> true
        | Some(path, value) ->
            match manifestText manifest path with
            | Some v -> v.Equals(value, StringComparison.OrdinalIgnoreCase)
            | None -> false
    applies && (t.Probe.IsSome || t.ProbeByHost |> List.exists (fun (h, _) -> h = host.ToLowerInvariant()))

// ---------------------------------------------------------------------------
// Out-of-set diff (pure, T042, FR-095, Q-B3)
// ---------------------------------------------------------------------------

/// Paths of `git status --porcelain=v1 --untracked-files=all` (renames: the new path). Untracked count.
let parsePorcelain (text: string) : string list =
    text.Replace("\r\n", "\n").Split('\n')
    |> Array.filter (fun l -> l.Length > 3 && l[2] = ' ')
    |> Array.map (fun l ->
        let p = l.Substring(3)
        match p.IndexOf(" -> ", StringComparison.Ordinal) with
        | i when i >= 0 -> p.Substring(i + 4)
        | _ -> p)
    |> Array.map (fun p -> p.Trim().Trim('"'))
    |> Array.filter (fun p -> p <> "")
    |> Array.toList

/// Q7: entries of `git status --porcelain=v1 -z` as (XY code, path). Paths are raw bytes (never C-quoted, never
/// trimmed: a name may start or end with a space); a rename or copy gives the new path, and its original path (the
/// next NUL field) is skipped.
let parsePorcelainZ (text: string) : (string * string) list =
    let fields = text.Split('\000')
    let rec go (i: int) (acc: (string * string) list) =
        if i >= fields.Length then List.rev acc
        else
            let f = fields[i]
            if f.Length < 4 || f[2] <> ' ' then go (i + 1) acc
            else
                let code = f.Substring(0, 2)
                let skip = if code[0] = 'R' || code[0] = 'C' then 2 else 1
                go (i + skip) ((code, f.Substring(3)) :: acc)
    go 0 []

/// Changed at done = `git diff --name-only <baseline>..HEAD` plus status paths not in the baseline status
/// list; `_code_agent/` excluded. A file already dirty at dispatch is not seen (known limit, Q-B3).
let changedSince (baselineStatus: string list) (diffNames: string list) (statusNow: string list) : string list =
    let norm (p: string) = HandoffRules.normalizePath p
    let before = baselineStatus |> List.map norm |> Set.ofList
    (diffNames |> List.map norm) @ (statusNow |> List.map norm |> List.filter (fun p -> not (before.Contains p)))
    |> List.filter (fun p -> p <> "" && not (p.StartsWith("_code_agent/", StringComparison.Ordinal)))
    // The wrong-workspace guard's own state files are tool state, not part of the run's diff (T054).
    |> List.filter (fun p -> not (List.contains p Workspace.stateFiles))
    |> List.distinct

// ---------------------------------------------------------------------------
// Usage log (pure, T044, FR-070, Q-B8)
// ---------------------------------------------------------------------------

type UsageCall = { Tool: string; Layer: string option; Ok: bool }

/// `runs/<key>/usage.jsonl` lines `{at, tool, layer?, ok}`; unreadable lines are skipped.
let parseUsage (text: string) : UsageCall list =
    text.Replace("\r\n", "\n").Split('\n')
    |> Array.choose (fun l ->
        if String.IsNullOrWhiteSpace(l) then None
        else
            try
                match JsonNode.Parse(l) with
                | :? JsonObject as o ->
                    let ok =
                        match o["ok"] with
                        | :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false)
                        | _ -> false
                    Some { Tool = defaultArg (jstr o "tool") ""; Layer = jstr o "layer"; Ok = ok }
                | _ -> None
            with _ -> None)
    |> Array.toList

/// Only for a card with `work_kind`. No log: no reason, `unverified`. With a log: a `fix` card needs one
/// successful `query`/`structural` call unless the run is degraded; a live-lookup claim
/// (`evidence.blast_radius.found_by` = query | structural) needs a successful call of that layer.
/// Returns the refusal reasons and the `usage_verified` value (`true` or `unverified`).
let usageCheck (workKind: string) (degraded: bool) (log: UsageCall list option) (foundBy: string option) : string list * string =
    match log with
    | None -> [], "unverified"
    | Some calls ->
        let has (layer: string) = calls |> List.exists (fun c -> c.Ok && c.Layer = Some layer)
        let reasons =
            [ if workKind = "fix" && not degraded && not (has "query" || has "structural") then
                  yield "no_code_intelligence_call: a fix run needs a recorded query or structural call (or a degraded run)"
              match foundBy with
              | Some layer when (layer = "query" || layer = "structural") && not (has layer) ->
                  yield $"unverified_live_lookup: blast_radius.found_by {layer} has no recorded {layer} call"
              | _ -> () ]
        reasons, "true"

let blockedMessage (os: string) (key: string) (role: string) (blocked: ToolCheck list) : string =
    let one (c: ToolCheck) =
        let fix = defaultArg c.Fix "-"
        $"required tool '{c.Id}' is {c.Status} for step {key} (role {role}); fix ({os}): {fix}"
    String.Join("; ", blocked |> List.map one)

// ---------------------------------------------------------------------------
// Gates and legacy runs (pure over YAML, T040)
// ---------------------------------------------------------------------------

type GateInfo =
    { Message: string
      Options: string list
      VerdictInput: string option
      ShowFile: string option
      /// `review`: the gate resumes on approve only with an `approved` verdict file of the review round (spec 017 FR-008).
      VerdictFile: string option }

/// A `gate` step's fields from the run's persisted `workflow.yml` (research E7: the CLI JSON omits `show_file`).
let gateInfo (workflow: YamlMappingNode) (stepId: string) : GateInfo option =
    match snd (resolveStep (Some workflow) stepId) with
    | Some step when Lanes.tryScalar step "type" = Some "gate" ->
        Some
            { Message = defaultArg (Lanes.tryScalar step "message") ""
              Options =
                match Lanes.trySequence step "options" with
                | Some s -> s.Children |> Seq.map Lanes.scalarText |> Seq.filter (fun x -> x <> "") |> Seq.toList
                | None -> []
              VerdictInput = Lanes.tryScalar step "verdict_input"
              ShowFile = Lanes.tryScalar step "show_file"
              VerdictFile = Lanes.tryScalar step "verdict_file" }
    | _ -> None

/// Gate steps the engine is paused at; the current step as a fallback when it is a gate in the workflow.
let pausedGates (engine: EngineState) (workflow: YamlMappingNode option) : string list =
    let fromState =
        engine.Steps
        |> Map.toList
        |> List.filter (fun (_, s) -> s.Type = "gate" && s.Status = "paused")
        |> List.map fst
    match fromState, engine.CurrentStepId, workflow with
    | [], Some id, Some wf when engine.Status = "paused" && (gateInfo wf id).IsSome -> [ id ]
    | ids, _, _ -> List.sort ids

let rec private hasAgent (steps: YamlSequenceNode) : bool =
    steps.Children
    |> Seq.exists (fun item ->
        match item with
        | :? YamlMappingNode as step ->
            Lanes.tryScalar step "type" = Some "agent"
            || [ "steps"; "then"; "else" ] |> List.exists (fun k -> Lanes.trySequence step k |> Option.exists hasAgent)
            || (match Lanes.tryNode step "step" with
                | Some(:? YamlMappingNode as inner) ->
                    let one = YamlSequenceNode()
                    one.Add(inner)
                    hasAgent one
                | _ -> false)
        | _ -> false)

/// A legacy run (started before B, FR-025): its persisted workflow has no `agent` step.
let isLegacy (workflow: YamlMappingNode) : bool =
    not (Lanes.trySequence workflow "steps" |> Option.exists hasAgent)

/// Gate card: `{kind: gate, gate{message, options, verdict_input, show_file}}` instead of the agent fields.
let gateCard (key: string) (stepId: string) (runId: string) (session: string) (workflowId: string) (g: GateInfo) : JsonObject =
    let o = JsonObject()
    let opt (s: string option) : JsonNode | null = match s with Some v -> JsonValue.Create(v) | None -> null
    o["kind"] <- JsonValue.Create("gate")
    o["key"] <- JsonValue.Create(key)
    o["step_id"] <- JsonValue.Create(stepId)
    o["run_id"] <- JsonValue.Create(runId)
    o["session"] <- JsonValue.Create(session)
    o["workflow_id"] <- JsonValue.Create(workflowId)
    let gate = JsonObject()
    gate["message"] <- JsonValue.Create(g.Message)
    gate["options"] <- strArray g.Options
    gate["verdict_input"] <- opt g.VerdictInput
    gate["show_file"] <- opt g.ShowFile
    gate["verdict_file"] <- opt g.VerdictFile
    // D4: what the human types in the chat to answer (the hook records it on Claude Code).
    gate["reply"] <- JsonValue.Create("Reply with one of: " + String.Join(" | ", g.Options))
    o["gate"] <- gate
    o

let gateOfCard (card: JsonObject) : GateInfo option =
    match jstr card "kind", jobj card "gate" with
    | Some "gate", Some g ->
        Some { Message = defaultArg (jstr g "message") ""; Options = jstrList g "options"; VerdictInput = jstr g "verdict_input"; ShowFile = jstr g "show_file"; VerdictFile = jstr g "verdict_file" }
    | _ -> None

// ---------------------------------------------------------------------------
// `next:` lines (pure, decision Q-B9)
// ---------------------------------------------------------------------------

type IssuedCard =
    { Key: string
      Agent: string
      Model: string option }

type Outcome =
    | CardsPending of IssuedCard list
    | GatePending of key: string * gate: GateInfo
    /// The budget is `over`: nothing was handed out (FR-046).
    | OverBudget
    | PausedWithoutCard of stepId: string
    | EngineCompleted
    | EngineAborted of error: string
    | EngineFailed of key: string option * error: string
    | EngineOther of status: string

/// Result status of `step next`: `pending | over | completed | aborted | failed`, else the engine word.
let statusOf (o: Outcome) : string =
    match o with
    | CardsPending _
    | GatePending _
    | PausedWithoutCard _ -> "pending"
    | OverBudget -> "over"
    | EngineCompleted -> "completed"
    | EngineAborted _ -> "aborted"
    | EngineFailed _ -> "failed"
    | EngineOther s -> s

let private doneCmd (session: string) (key: string) = $"reins step done {session} {key}"

let private terminalLine (session: string) (engineStatus: string) (failedKey: string option) (error: string) : string option =
    match engineStatus, failedKey with
    | "completed", _ -> Some "next: stop and tell the human the workflow completed; there is nothing to dispatch"
    | "aborted", _ -> Some $"next: stop and tell the human the workflow was aborted ({error}); start again only on their request"
    | "failed", Some key ->
        Some $"next: stop and ask the human: step {key} failed ({error}); a retry is theirs to run in a terminal: reins step next {session} --retry {key}"
    | "failed", None -> Some $"next: stop and ask the human: the workflow failed ({error})"
    | _ -> None

/// One line telling the orchestrator its next action after `step next` on `host` (its adapter row): a native
/// subagent gets the card's subagent and model, a headless host the card's `dispatch.argv`, run without a shell.
let nextLineOn (host: string) (session: string) (o: Outcome) : string =
    let withModel (m: string option) = match m with Some x -> $"model {x}" | None -> "the host default model"
    let adapter = HostAdapters.adapterFor host
    let headless = adapter.Isolation = HostAdapters.headlessSession
    let status = if adapter.Status = HostAdapters.Proven then "" else $", adapter {HostAdapters.statusName adapter.Status}"
    match o with
    | CardsPending [ c ] when headless ->
        $"next: start card {c.Key} as a separate {host} session: run its dispatch.argv as an argument list (no shell) in the project root{status}, then run: {doneCmd session c.Key}"
    | CardsPending(_ :: _ as cards) when headless ->
        let keys = String.Join(", ", cards |> List.map (fun c -> c.Key))
        let each = doneCmd session "<key>"
        $"next: start cards {keys} as separate {host} sessions: run each card's dispatch.argv as an argument list (no shell) in the project root{status}, then run {each} for each"
    | _ ->
    match o with
    | EngineCompleted -> (terminalLine session "completed" None "").Value
    | EngineAborted err -> (terminalLine session "aborted" None err).Value
    | EngineFailed(key, err) -> (terminalLine session "failed" key err).Value
    | EngineOther s -> $"next: stop and ask the human: the engine reports status '{s}'"
    | OverBudget -> $"next: checkpoint, then start a fresh session and run reins step next {session} --fresh"
    | CardsPending [ c ] ->
        $"next: dispatch card {c.Key} to subagent {c.Agent} with {withModel c.Model}, then run: {doneCmd session c.Key}"
    | CardsPending(_ :: _ as cards) ->
        let keys = String.Join(", ", cards |> List.map (fun c -> c.Key))
        let each = doneCmd session "<key>"
        $"next: dispatch cards {keys} (in parallel if you can; subagent and model per card), then run {each} for each"
    | GatePending(key, g) ->
        let show = match g.ShowFile with Some f -> $" (show them {f})" | None -> ""
        let opts = String.Join(" | ", g.Options)
        $"next: show the human the gate card verbatim: \"{g.Message}\"{show} Reply with one of: {opts}. Wait for the human's answer in the chat (never answer for them), then run: {doneCmd session key} --verdict <their option>"
    | CardsPending [] -> "next: stop and ask the human: the engine is paused and no card was issued"
    | PausedWithoutCard step -> $"next: stop and ask the human: the engine is paused at step {step} and no card was issued for it"

/// `nextLineOn` for Claude Code (the native subagent host).
let nextLine (session: string) (o: Outcome) : string = nextLineOn "claude" session o

/// FR-094: the `next:` line when cards of the batch are held back for overlapping files.
let heldSuffix (line: string) (session: string) (held: HeldCard list) : string =
    match held with
    | [] -> line
    | hs ->
        let each = HandoffRules.oneLine (String.Join(", ", hs |> List.map (fun h -> $"{h.Key} (waits for {h.HeldBy})")))
        $"{line}; do not dispatch the held cards {each}: their files overlap; once those runs are closed run reins step next {session} to get them"

/// How a refusal ended, for the `next:` line after `step done`.
type RefusalNext =
    | NoRefusal
    /// Re-issue: next attempt, the tier of the next card, and whether it was just escalated.
    | Reissue of attempt: int * tier: string * escalated: bool
    /// Escalation used up (decision Q-B2): no further card; the last reasons.
    | HumanStop of reasons: string list
    /// A step that started at `strong` reached `retry_cap` on refusals (spec 014 E2: evidence refusals): no further card.
    | CapReached of reasons: string list

/// The line after `step done`: a human stop first, then a finished engine run, then a re-issue, then the
/// open cards of the batch, else the next `step next`.
let doneNextLine
    (session: string)
    (key: string)
    (refusal: RefusalNext)
    (waiting: string list)
    (engineStatus: string)
    (failedKey: string option)
    (error: string)
    : string =
    match refusal with
    | HumanStop reasons ->
        let last = String.Join("; ", reasons)
        let evidenceNote =
            if reasons |> List.exists Evidence.isEvidenceReason then
                " the refused evidence is in the run folder (handoff.json and handoff.rejected.N.json) for the human to read;"
            else ""
        $"next: stop and ask the human: step {key} was refused at tier simple and again at tier strong (last reasons: {last}); no further card is issued;{evidenceNote} a retry is theirs to run in a terminal: reins step next {session} --retry {key}"
    | CapReached reasons ->
        let last = String.Join("; ", reasons)
        let evidenceNote =
            if reasons |> List.exists Evidence.isEvidenceReason then
                " the refused evidence is in the run folder (handoff.json and handoff.rejected.N.json) for the human to read;"
            else ""
        $"next: stop and ask the human: step {key} reached its retry cap (last reasons: {last}); no further card is issued;{evidenceNote} a retry is theirs to run in a terminal: reins step next {session} --retry {key}"
    | _ ->
    match terminalLine session engineStatus failedKey error with
    | Some line -> line
    | None ->
        match refusal with
        | Reissue(n, tier, true) ->
            $"next: run reins step next {session} to get card {key} again, escalated to tier {tier} (attempt {n})"
        | Reissue(n, tier, false) -> $"next: run reins step next {session} to get card {key} again (attempt {n}, tier {tier})"
        | _ when not waiting.IsEmpty ->
            let keys = String.Join(", ", waiting)
            let each = doneCmd session "<key>"
            $"next: wait for the open cards {keys}; run {each} as each agent returns"
        | _ -> $"next: run reins step next {session}"

// ---------------------------------------------------------------------------
// Engine argv (pure, FR-022: fixed templates plus registry and session values, no shell)
// ---------------------------------------------------------------------------

let runArgv (workflowId: string) (session: string) (spec: string) : string list =
    [ "workflow"; "run"; workflowId; "-i"; $"session={session}"; "-i"; $"spec={spec}"; "--json" ]

let resumeArgv (runId: string) : string list = [ "workflow"; "resume"; runId; "--json" ]

/// Gate verdict: `resume <run> -i <verdict_input>=<verdict> --json` (research E1).
let gateResumeArgv (runId: string) (verdictInput: string) (verdict: string) : string list =
    [ "workflow"; "resume"; runId; "-i"; $"{verdictInput}={verdict}"; "--json" ]

/// First complete JSON object in a process output (stdout and stderr are merged by `Tools.runArgv`).
let extractJsonObject (text: string) : JsonObject option =
    let rec scan (start: int) =
        if start < 0 || start >= text.Length then
            None
        else
            let mutable depth = 0
            let mutable inString = false
            let mutable escaped = false
            let mutable stop = -1
            let mutable i = start
            while stop < 0 && i < text.Length do
                let c = text[i]
                if inString then
                    if escaped then escaped <- false
                    elif c = '\\' then escaped <- true
                    elif c = '"' then inString <- false
                elif c = '"' then inString <- true
                elif c = '{' then depth <- depth + 1
                elif c = '}' then
                    depth <- depth - 1
                    if depth = 0 then stop <- i
                i <- i + 1
            let parsed =
                if stop < 0 then
                    None
                else
                    try
                        match JsonNode.Parse(text.Substring(start, stop - start + 1)) with
                        | :? JsonObject as o -> Some o
                        | _ -> None
                    with _ ->
                        None
            match parsed with
            | Some o -> Some o
            | None -> scan (text.IndexOf('{', start + 1))
    scan (text.IndexOf('{'))

// ---------------------------------------------------------------------------
// IO: engine calls
// ---------------------------------------------------------------------------

/// Time limit of an engine call on a run with `agent` steps (only shell steps run inside it).
let engineTimeoutMs = 30 * 60 * 1000

/// A legacy run's `command` steps stream a whole agent run (R8), so its run and resume calls have no time
/// limit (-1: wait for exit). The lock holder's pid stays alive, so the session lock is never stale meanwhile.
let legacyTimeoutMs = -1

let private engineRunsDir (project: string) = Path.Combine(project, ".specify", "workflows", "runs")

let private engineRunIds (project: string) : Set<string> =
    let dir = engineRunsDir project
    if Directory.Exists(dir) then Directory.GetDirectories(dir) |> Array.map Path.GetFileName |> Set.ofArray else Set.empty

/// Run `specify` with an argv list in the project; returns the merged output.
let private callEngine (project: string) (args: string list) (timeoutMs: int) : Result<string, string> =
    match Tools.resolveExecutable "specify" with
    | None -> Error "specify is not on PATH (Spec Kit CLI; see: reins tools check)"
    | Some exe ->
        let r = Tools.runArgv exe args project timeoutMs
        match r.StartError with
        | Some e -> Error $"specify did not start: {e}"
        | None when r.TimedOut -> Error $"specify {String.Join(' ', args |> List.truncate 3)} timed out after {timeoutMs / 60000} min"
        | None -> Ok(r.Output.Trim())

let private readEngineState (project: string) (runId: string) : Result<EngineState, string> =
    let path = Path.Combine(engineRunsDir project, runId, "state.json")
    match tryParseObject path with
    | Some o -> Ok(parseEngineState o)
    | None -> Error $"engine run state not found or unreadable: {rel project path}"

let private loadWorkflow (path: string) : YamlMappingNode option =
    match Lanes.loadYamlRoot path with
    | Ok wf -> Some wf
    | Error _ -> None

let private persistedWorkflow (project: string) (runId: string) =
    loadWorkflow (Path.Combine(engineRunsDir project, runId, "workflow.yml"))

/// What a pipeline session is doing now, for the host hooks (follow-up decision 1): an engine run in
/// progress whose persisted workflow has a `type: agent` step, one with only legacy steps, or neither.
type SessionKind =
    | AgentStepsInProgress
    | LegacyInProgress
    | NotInProgress

let private terminalEngine = set [ "completed"; "failed"; "aborted" ]

/// Pure: `workflowHasAgent` None = no persisted workflow; `engineStatus` None = no engine state.
let sessionKind (workflowHasAgent: bool option) (engineStatus: string option) : SessionKind =
    match workflowHasAgent, engineStatus with
    | Some _, Some s when terminalEngine.Contains(s.ToLowerInvariant()) -> NotInProgress
    | Some true, Some _ -> AgentStepsInProgress
    | Some false, Some _ -> LegacyInProgress
    | _ -> NotInProgress

/// The kind of one session directory: its state.json twin `workflow.run_id`, the engine's persisted
/// workflow.yml and state.json for that run. Never throws.
let sessionKindOf (project: string) (sessionDir: string) : SessionKind =
    try
        let runId =
            tryParseObject (Path.Combine(sessionDir, "state.json"))
            |> Option.bind (fun s -> jobj s "workflow")
            |> Option.bind (fun w -> jstr w "run_id")
        match runId with
        | None -> NotInProgress
        | Some id ->
            let status = readEngineState project id |> Result.toOption |> Option.map (fun e -> e.Status)
            sessionKind (persistedWorkflow project id |> Option.map (isLegacy >> not)) status
    with _ ->
        NotInProgress

/// Pure, for the pre-bash guard only (fix after retest 4): an agent-step run whose remedy is still the human's. On
/// while the persisted workflow has a `type: agent` step and the engine state is anything but `completed`: in
/// progress (paused or running, also with a refused card), `failed` (the human's `--retry`) or `aborted` (a gate
/// reject; the human restarts). An unknown status counts as on. Off with no persisted workflow, no engine state, a
/// legacy run or a completed one. `sessionKind` keeps its meaning for the other hooks.
let agentStepsGuarded (workflowHasAgent: bool option) (engineStatus: string option) : bool =
    match workflowHasAgent, engineStatus with
    | Some true, Some s -> s.ToLowerInvariant() <> "completed"
    | _ -> false

/// `agentStepsGuarded` of one session directory, read as `sessionKindOf` reads it. Never throws (false on error).
let agentStepsGuardedOf (project: string) (sessionDir: string) : bool =
    try
        let runId =
            tryParseObject (Path.Combine(sessionDir, "state.json"))
            |> Option.bind (fun s -> jobj s "workflow")
            |> Option.bind (fun w -> jstr w "run_id")
        match runId with
        | None -> false
        | Some id ->
            let status = readEngineState project id |> Result.toOption |> Option.map (fun e -> e.Status)
            agentStepsGuarded (persistedWorkflow project id |> Option.map (isLegacy >> not)) status
    with _ ->
        false

let private timeoutFor (workflow: YamlMappingNode option) =
    match workflow with
    | Some wf when isLegacy wf -> legacyTimeoutMs
    | _ -> engineTimeoutMs

/// `specify workflow run …`. Agent runs: the run id comes from the JSON, a new run directory is the fallback.
/// Legacy runs: stdout is never parsed (R8); the new run directory names the run.
let private startEngine (project: string) (workflowId: string) (session: string) (spec: string) : Result<string, string> =
    let installed = loadWorkflow (Path.Combine(project, ".specify", "workflows", workflowId, "workflow.yml"))
    let legacy = installed |> Option.exists isLegacy
    let before = engineRunIds project
    match Protected.recordEngineCards project session (fun () -> callEngine project (runArgv workflowId session spec) (timeoutFor installed)) with
    | Error e -> Error e
    | Ok output ->
        let fromJson = if legacy then None else extractJsonObject output |> Option.bind (fun o -> jstr o "run_id")
        let fromDir =
            match Set.toList (Set.difference (engineRunIds project) before) with
            | [ one ] -> Some one
            | _ -> None
        match fromJson |> Option.orElse fromDir with
        | Some id -> Ok id
        | None -> Error $"specify workflow run {workflowId} did not start a run: {output}"

// ---------------------------------------------------------------------------
// IO: run lock and gate ledger (D1, D2; RunGuard.fs). The lock is the authority on what the engine runs, the ledger on
// which gates a human answered. Both live outside the project (per-user state).
// ---------------------------------------------------------------------------

let private runCopyPath (project: string) (runId: string) = Path.Combine(engineRunsDir project, runId, "workflow.yml")

let private sessionNameOf (sdir: string) = Path.GetFileName(sdir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))

/// The recovery line of every lock refusal: a new run, the old run's cards archived as on any restart.
let restartHint (session: string) =
    $"restart the lane with reins step next {session} --spec <task> (a new engine run from the lane's first step, every gate is asked again; this run's cards are archived and it is never resumed; artifacts already written, such as the spec, plan and tasks under specs/ and the session folder, stay on disk)"

/// Append a guard event once per identical payload (a refused `step next` repeated by the orchestrator logs it once).
let private guardEvent (sdir: string) (now: DateTime) (t: string) (fields: (string * string) list) =
    let p = JsonObject()
    for (k, v) in fields do p[k] <- JsonValue.Create(v)
    let prior, _ = readAll (Runs.eventsPath sdir)
    let same (e: JournalEvent) = e.Type = t && fields |> List.forall (fun (k, v) -> jstr e.Payload k = Some v)
    if not (prior |> List.exists same) then
        Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = t; Agent = None; Payload = p } ]

/// A D1/D2 refusal found on a locked run is final: the lock is rewritten `refused` with the reason (so the next
/// `step next --spec` restarts the lane instead of keeping the run) and the session twin is marked `refused` (the board,
/// dashboard and session UI never show such a run as completed).
let private markRefused (project: string) (sdir: string) (runId: string) (reason: string) =
    match RunGuard.read project (sessionNameOf sdir) runId with
    | Ok(Some l) ->
        if l.Status = "locked" then RunGuard.write project { l with Status = "refused"; Reason = Some reason } |> ignore
        Checkpoint.writeWorkflowTwin project (sessionNameOf sdir) l.WorkflowId runId "refused" |> ignore
    | _ -> ()

/// D2: the lock of a run and the integrity of the engine's run copy. Ok (Some lock): locked and unchanged. Ok None: a
/// legacy run (no agent step, started before D, never locked) — resumable as before. Error: refused or tampered (the
/// event is written; the message names the file and the recovery).
let checkLock (project: string) (sdir: string) (runId: string) (now: DateTime) : Result<RunGuard.RunLock option, string> =
    let session = sessionNameOf sdir
    let copy = runCopyPath project runId
    let shown = rel project copy
    let tampered (why: string) =
        guardEvent sdir now "run_tampered" [ "engine_run_id", runId; "file", shown; "reason", why ]
        markRefused project sdir runId why
        Error $"run {runId} refused: {why}; no card is issued and the engine is not resumed. {restartHint session}"
    match RunGuard.read project session runId with
    | Error e -> tampered e
    | Ok(Some l) when l.Status <> "locked" ->
        Error $"""run {runId} is refused: {defaultArg l.Reason "the engine's composed lane failed the lane check"}; no card is issued and the engine is not resumed. {restartHint session}"""
    | Ok(Some l) ->
        match RunGuard.fileHash copy with
        | None -> tampered $"the engine's run copy {shown} is missing (the engine would recompose the lane from the installed files)"
        | Some h when h <> l.Hash -> tampered $"the engine's run copy {shown} changed after the run started (it no longer matches the run lock)"
        | Some _ ->
            // G3: a run the human released with `step close` is never resumed (the guard is off for it).
            match Map.tryFind runId (RunGuard.readEnded project session) with
            | Some(how, at) when how = RunGuard.endedReleased ->
                Error $"run {runId} was released by the human with reins step close {session} ({at}); no card is issued and the engine is not resumed. {restartHint session}"
            | _ -> Ok(Some l)
    | Ok None ->
        // U6: a lock of this session and run under another project id: the project folder was moved or copied.
        let moved =
            match RunGuard.lockElsewhere project session runId with
            | Some other -> $" The run lock was made for the project at {other}: the project folder was probably moved or copied since the run started; move it back there to continue the run, or restart here."
            | None -> " If the project folder was moved or copied since the run started, move it back to continue the run."
        match persistedWorkflow project runId with
        | Some wf when isLegacy wf ->
            // P2 (X3): a legacy run without a lock only when it existed before this project was updated to agent steps.
            let created = readEngineState project runId |> Result.toOption |> Option.map (fun e -> e.CreatedAt) |> Option.filter (fun c -> c <> "")
            if RunGuard.legacyAllowed (RunGuard.readMarker project) runId created then Ok None
            else
                guardEvent sdir now "run_refused" [ "engine_run_id", runId; "reason", "not started by reins" ]
                let since = RunGuard.readMarker project |> Option.map (fun m -> m.AgentStepsSince) |> Option.defaultValue "?"
                Error $"run {runId} is refused: not started by reins (it has no run lock and is not one of the runs that existed when this project was updated to agent steps, {since}); no card is issued and the engine is not resumed.{moved} {restartHint session}"
        | Some _ ->
            guardEvent sdir now "run_refused" [ "engine_run_id", runId; "reason", "no run lock" ]
            Error $"run {runId} runs agent steps but has no run lock in the per-user state (it was not started by this tool, or its lock was removed); no card is issued.{moved} {restartHint session}"
        | None -> tampered $"the engine's run copy {shown} is missing or does not parse"

/// D2 right after `specify workflow run`: read the engine's own composed definition, check it against the base lane of
/// the same id (Verify.runCopyProblems) and pin its hash and gate plan in the lock. Error: the run is refused (lock
/// written with status refused, event `run_refused`, the engine run is left paused and never resumed by the tool).
/// D4: the attest mode of a new run on `laneHost`: `hook` when it is Claude Code and our prompt-submit hook is installed
/// in the project's `.claude/settings.json`, else `none` (verdicts are recorded `unattested`). Pinned in the lock.
let attestModeFor (project: string) (laneHost: string) : string =
    if laneHost = "claude" && Settings.promptHookInstalled project then RunGuard.attestHook else RunGuard.attestNone

/// P2 (X1): on lane host `claude` a run starts (also a restart after a refusal) and a gate verdict is taken only while
/// the attestation hooks are installed. None = fine.
let hooksRefusal (project: string) (laneHost: string) : string option =
    match laneHost, Settings.attestHooksMissing project with
    | "claude", (_ :: _ as missing) ->
        Some $"""the reins hooks that record the human's gate answers are not in .claude/settings.json (missing: {String.Join("; ", missing)}); the human runs `reins apply` in a terminal to reinstall the hooks, then this command is run again"""
    | _ -> None

/// Spec 019: a run starts only with gitleaks on PATH (every step done scans with it) and, on lane host `claude`, with the
/// secret-protection hooks installed (pre-edit, pre-read, post-tool; prompt-submit and pre-bash are required above).
let secretStartRefusal (project: string) (laneHost: string) : string option =
    let hooks = if laneHost = "claude" then Settings.secretHooksMissing project else []
    match Secrets.gitleaksExe (), hooks with
    | None, _ ->
        Some $"no engine run is started: gitleaks is not on PATH; every step done scans the step's files for secrets with it. The human installs gitleaks >= {Secrets.gitleaksMinVersion} (skill gitleaks-install; reins tools check shows the fix), then this command is run again"
    | _, (_ :: _ as missing) ->
        Some $"""no engine run is started: the reins secret-protection hooks are not in .claude/settings.json (missing: {String.Join("; ", missing)}); the human runs `reins apply` in a terminal to reinstall the hooks, then this command is run again"""
    | _ -> None

/// P2 (X9): a run on lane host `claude` whose lock is not pinned `attest: hook` (an older lock shape, or a run started
/// without the hooks) is refused. None = fine.
let attestRefusal (laneHost: string) (lock: RunGuard.RunLock) (session: string) : string option =
    if laneHost = "claude" && lock.Attest <> RunGuard.attestHook then
        Some $"run {lock.RunId} is refused: it was started without gate attestation (its run lock is not pinned attest: hook) on lane host claude, so its gate verdicts cannot be shown to be the human's; no card is issued. {restartHint session}"
    else None

let private lockNewRun (project: string) (sdir: string) (workflowId: string) (runId: string) (baseLane: Lanes.Lane option) (attest: string) (gateWords: (string * string list) list) (now: DateTime) : Result<unit, string> =
    let session = sessionNameOf sdir
    let copy = runCopyPath project runId
    let problems =
        match baseLane with
        | None -> [ $"no lane with workflow '{workflowId}' to compare the run with" ]
        | Some l ->
            match Lanes.loadYamlRoot (Path.Combine(l.SourceDir, "workflow.yml")), Lanes.loadYamlRoot copy with
            | Error e, _ -> [ $"the base lane {Verify.laneSourceShown l} does not parse: {e}" ]
            | _, Error e -> [ $"the engine's run copy {rel project copy} does not parse: {e}" ]
            | Ok baseRoot, Ok runCopy -> Verify.runCopyProblems l.DeliversCode baseRoot runCopy
    let gates =
        match Lanes.loadYamlRoot copy with
        | Ok wf -> RunGuard.gatePlan wf |> List.map (fun g -> g.Id)
        | Error _ -> []
    let reason = if problems.IsEmpty then None else Some $"""the engine's composed lane {rel project copy} fails the lane check: {String.Join("; ", problems)}"""
    let lock: RunGuard.RunLock =
        { ProjectRoot = RunGuard.canonicalRoot project
          Session = session
          RunId = runId
          WorkflowId = workflowId
          Status = (if problems.IsEmpty then "locked" else "refused")
          Reason = reason
          Hash = defaultArg (RunGuard.fileHash copy) ""
          Gates = gates
          Conditions = []
          Ledger = []
          CreatedAt = Runs.utcStamp now
          Attest = attest
          GateWords = gateWords
          OpenGates = [] }
    let written = RunGuard.write project lock
    match reason, written with
    | _, Error e ->
        guardEvent sdir now "run_refused" [ "engine_run_id", runId; "reason", e ]
        Error $"run {runId} refused: the run lock could not be written ({e}), so the run cannot be guarded. {restartHint session}"
    | Some r, Ok() ->
        guardEvent sdir now "run_refused" [ "engine_run_id", runId; "reason", r ]
        Checkpoint.writeWorkflowTwin project session workflowId runId "refused" |> ignore
        Error $"run {runId} refused: {r}. Fix the lane or its overlays, then {restartHint session}"
    | None, Ok() -> Ok()

/// D4 on restart: the old run's lock loses its open gates and its answers file is emptied. Best effort, never throws.
let clearRunAnswers (project: string) (session: string) (oldRunId: string) =
    try
        if oldRunId <> "" then
            match RunGuard.read project session oldRunId with
            | Ok(Some l) when not l.OpenGates.IsEmpty -> RunGuard.write project { l with OpenGates = [] } |> ignore
            | _ -> ()
            match RunGuard.answersPath project session oldRunId with
            | Some p when File.Exists p -> Registry.writeUserState p ((RunGuard.answersToJson []).ToJsonString() + "\n") |> ignore
            | _ -> ()
    with _ -> ()

/// D1: the `if` results of the engine state pinned into the lock (a later different value is tampering).
let private pinConditions (project: string) (sdir: string) (lock: RunGuard.RunLock) (engine: EngineState) (now: DateTime) : Result<RunGuard.RunLock, string> =
    let seen =
        engine.Steps |> Map.toList |> List.choose (fun (id, s) -> if s.Type = "if" then s.ConditionResult |> Option.map (fun c -> id, c) else None)
    match RunGuard.pinConditions lock seen with
    | Error why ->
        guardEvent sdir now "run_tampered" [ "engine_run_id", lock.RunId; "file", rel project (Path.Combine(engineRunsDir project, lock.RunId, "state.json")); "reason", why ]
        RunGuard.write project { lock with Status = "refused"; Reason = Some why } |> ignore
        Checkpoint.writeWorkflowTwin project (sessionNameOf sdir) lock.WorkflowId lock.RunId "refused" |> ignore
        Error $"run {lock.RunId} refused: {why}; no card is issued. {restartHint (sessionNameOf sdir)}"
    | Ok [] -> Ok lock
    | Ok fresh ->
        let l = { lock with Conditions = lock.Conditions @ fresh }
        RunGuard.write project l |> Result.map (fun () -> l)

/// D1 (pure over the locked definition and the engine state): the first required gate before `stepId` (an engine step
/// id; None = the whole run) that has no proceeding verdict in the ledger, plus every gate the engine shows completed
/// without a ledger verdict. Some(message) = refuse.
let gateLedgerProblem (lock: RunGuard.RunLock) (workflow: YamlMappingNode) (engine: EngineState) (stepId: string option) : (string * string) option =
    let target =
        stepId |> Option.map (fun id -> let a = stepAddress (Some workflow) id in defaultArg a.FanOut a.Template)
    let refs, found = RunGuard.requiredBefore workflow target
    let conditionOf (ifId: string) = engine.Steps |> Map.tryFind ifId |> Option.bind (fun s -> s.ConditionResult)
    let ran (gid: string) = engine.Steps |> Map.containsKey gid
    let passedUnrecorded =
        engine.Steps
        |> Map.toList
        |> List.filter (fun (id, s) -> s.Type = "gate" && s.Status = "completed" && (RunGuard.verdictOf lock id).IsNone)
        |> List.map fst
    let shownStep = defaultArg stepId "(run completed)"
    match target, found with
    | Some t, false -> Some(shownStep, $"step '{t}' is not in the locked lane")
    | _ ->
        match passedUnrecorded @ RunGuard.missingGates refs conditionOf ran lock.Ledger with
        | g :: _ -> Some(shownStep, g)
        | [] -> None

/// D1 refusal with its `gate_missing {step, gate}` event; the run is marked refused.
let private gateMissing (project: string) (sdir: string) (now: DateTime) (runId: string) (step: string, gate: string) : string =
    guardEvent sdir now "gate_missing" [ "engine_run_id", runId; "step", step; "gate", gate ]
    markRefused project sdir runId $"gate '{gate}' was passed without a human verdict in the tool's gate ledger (at {step})"
    if gate.StartsWith("step '") then
        $"run {runId} refused at {step}: {gate}; no card is issued. {restartHint (sessionNameOf sdir)}"
    else
        $"run {runId} refused at {step}: gate '{gate}' has no human verdict recorded by the tool (the engine passed it without a gate card: a default, a reused or smuggled verdict input, or an edited run); no card is issued. {restartHint (sessionNameOf sdir)}"

/// Resume and wait for exit; the outcome is read from `state.json` afterwards, never from stdout. The run lock is
/// checked right before every resume (the engine re-reads its run copy on each one).
let private resumeWith (project: string) (sdir: string) (runId: string) (args: string list) : Result<unit, string> =
    match checkLock project sdir runId DateTime.UtcNow with
    | Error e -> Error e
    | Ok _ ->
        // P1: the card stubs the engine writes for its next paused agent steps are the tool's writes.
        Timing.time "engine.resume" (fun () ->
            Protected.recordEngineCards project (sessionNameOf sdir) (fun () -> callEngine project args (timeoutFor (persistedWorkflow project runId))))
        |> Result.map ignore

let private engineResumed (now: DateTime) (engine: EngineState) (pending: int) : JournalEvent =
    let p = JsonObject()
    p["engine_run_id"] <- JsonValue.Create(engine.RunId)
    p["status"] <- JsonValue.Create(engine.Status)
    p["pending"] <- JsonValue.Create(pending)
    { At = Runs.utcStamp now; Type = "engine_resumed"; Agent = None; Payload = p }

// ---------------------------------------------------------------------------
// IO: session, registry, cards, budgets, overrides
// ---------------------------------------------------------------------------

type private Twin =
    { WorkflowId: string option
      RunId: string option
      Status: string option }

type private SessionState =
    { ConfirmedLane: string option
      Twin: Twin }

let private readSession (sdir: string) : SessionState =
    let state = tryParseObject (Path.Combine(sdir, "state.json"))
    let lane =
        state
        |> Option.bind (fun s ->
            if jstr s "lane_status" = Some "confirmed" then jstr s "flow" |> Option.orElse (jstr s "lane") else None)
    let wf = state |> Option.bind (fun s -> jobj s "workflow")
    { ConfirmedLane = lane
      Twin =
        { WorkflowId = wf |> Option.bind (fun w -> jstr w "id")
          RunId = wf |> Option.bind (fun w -> jstr w "run_id")
          Status = wf |> Option.bind (fun w -> jstr w "status") } }

let private readCards (sdir: string) : CardFile list =
    let dir = Path.Combine(sdir, "runs")
    if not (Directory.Exists(dir)) then
        []
    else
        Directory.GetDirectories(dir)
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.choose (fun d ->
            tryParseObject (Path.Combine(d, "card.json")) |> Option.map (fun c -> { Key = Path.GetFileName(d); Card = c }))
        |> Array.toList

/// Move `runs/` to `runs.archive/<old_run_id>/` so a new engine run does not complete on old handoffs.
let private archiveRuns (sdir: string) (oldRunId: string) : string option =
    let runs = Path.Combine(sdir, "runs")
    if Directory.Exists(runs) && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries(runs))) then
        let root = Path.Combine(sdir, "runs.archive")
        PathSafety.SafeDir.CreateDirectory(root) |> ignore
        let wanted = Path.Combine(root, oldRunId)
        let dest =
            if Directory.Exists(wanted) then wanted + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") else wanted
        PathSafety.SafeDir.Move(runs, dest)
        Some dest
    else
        None

let private oldRunIdOf (sdir: string) (twin: Twin) : string =
    match twin.RunId with
    | Some id -> id
    | None ->
        readCards sdir
        |> List.tryPick (fun c -> jstr c.Card "run_id")
        |> Option.defaultValue ("unknown-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"))

/// Lane budgets from the installed package (`.specify/workflows/<workflow>/lane.yml`); the registry does
/// not carry them. Missing package → None (core defaults).
let private laneBudgets (project: string) (workflowId: string) : Lanes.Budgets option =
    let dir = Path.Combine(project, ".specify", "workflows", workflowId)
    let errors = ResizeArray<string>()
    Lanes.parsePackage Lanes.Project project dir errors |> Option.bind (fun lane -> lane.Budgets)

let private fileTokens (path: string) : int =
    if File.Exists(path) then Budget.estTokens (int (FileInfo(path).Length)) else 0

let private jsonTokens (o: JsonObject) : int =
    Budget.estTokens (Encoding.UTF8.GetByteCount(o.ToJsonString(indented) + "\n"))

let private budgetStatePath (sdir: string) = Path.Combine(sdir, "budget.json")

let private previousBudgetStatus (sdir: string) : Budget.BudgetStatus option =
    tryParseObject (budgetStatePath sdir) |> Option.bind (fun o -> jstr o "orchestrator_status") |> Option.bind parseBudgetStatus

let private saveBudgetStatus (sdir: string) (now: DateTime) (b: BudgetCheck) =
    let o = JsonObject()
    o["orchestrator_status"] <- JsonValue.Create(Budget.statusName b.Status)
    o["used"] <- JsonValue.Create(b.Used)
    o["limit"] <- JsonValue.Create(b.Limit)
    o["at"] <- JsonValue.Create(Runs.utcStamp now)
    writeJson (budgetStatePath sdir) o

/// Mark the start of a fresh orchestrator session (`step next --fresh`; the session-start hook, T046, calls
/// this too). The orchestrator load counts cards and handoffs from here on.
let startOrchestratorSession (sessionDir: string) (now: DateTime) : unit =
    Runs.appendEvents sessionDir [ { At = Runs.utcStamp now; Type = sessionStartedType; Agent = None; Payload = JsonObject() } ]

let private overridesPath (sdir: string) = Path.Combine(sdir, "overrides.json")

/// Pending one-run overrides (`step override`), oldest first: (tool, reason).
let private readOverrides (sdir: string) : (string * string) list =
    match tryParseObject (overridesPath sdir) with
    | Some o ->
        match o["pending"] with
        | :? JsonArray as arr ->
            arr
            |> Seq.choose (fun n ->
                match n with
                | :? JsonObject as x ->
                    match jstr x "tool", jstr x "reason" with
                    | Some t, Some r -> Some(t, r)
                    | _ -> None
                | _ -> None)
            |> Seq.toList
        | _ -> []
    | None -> []

let private writeOverrides (sdir: string) (now: DateTime) (items: (string * string) list) =
    let o = JsonObject()
    let arr = JsonArray()
    for (t, r) in items do
        let x = JsonObject()
        x["tool"] <- JsonValue.Create(t)
        x["reason"] <- JsonValue.Create(r)
        x["at"] <- JsonValue.Create(Runs.utcStamp now)
        arr.Add(x)
    o["pending"] <- arr
    writeJson (overridesPath sdir) o

// ---------------------------------------------------------------------------
// IO: preparing and committing cards
// ---------------------------------------------------------------------------

type private Context =
    { Project: string
      SessionDir: string
      Session: string
      WorkflowId: string
      LaneId: string option
      Engine: EngineState
      Registry: JsonObject option
      Manifest: JsonObject option
      Host: string
      StaleAfterMin: int
      Inputs: string list
      Workflow: YamlMappingNode option
      Tracker: Runs.Tracker
      WorkspaceId: string
      /// P1: the protected-area fingerprint, taken once per `step next` when the first card is dispatched.
      Print: Lazy<Protected.CardPrint>
      Now: DateTime }

/// The tracker of a project: manifest `tracker.type` plus the tracker CLI from the tool requirements.
let private trackerOf (project: string) (manifest: JsonObject option) : Runs.Tracker =
    let kind = manifestText manifest "tracker.type"
    match kind with
    | None
    | Some "none" -> { Type = "none"; Exe = None }
    | _ ->
        let catalog = try PipelineHome.resolveTargetHome project with _ -> project
        Runs.trackerFor kind (Tools.load catalog (Lanes.manifestPacks project) project).Tools

// --- git (T042): argv calls only; any failure is a reason to skip the check, never a crash ---

let private git (project: string) (args: string list) : Result<string, string> =
    match Tools.resolveExecutable "git" with
    | None -> Error "git is not on PATH"
    | Some exe ->
        let r = Tools.runArgv exe args project 30_000
        match r.ExitCode with
        | Some 0 -> Ok r.Output
        | Some code -> Error $"git {String.Join(' ', args |> List.truncate 2)} exited {code}"
        | None -> Error(if r.TimedOut then "git timed out" else defaultArg r.StartError "git did not start")

/// Q7: git output read raw (`-z`, NUL-separated, never C-quoted; `core.quotepath=false`), stdout alone as UTF-8.
let private gitRaw (project: string) (args: string list) : Result<string, string> =
    match Tools.resolveExecutable "git" with
    | None -> Error "git is not on PATH"
    | Some exe ->
        match Tools.runArgvStdout exe ([ "-c"; "core.quotepath=false" ] @ args) project 30_000 with
        | Some 0, out -> Ok out
        | Some code, _ -> Error $"git {String.Join(' ', args |> List.truncate 2)} exited {code}"
        | None, _ -> Error "git did not start or timed out"

let private gitStatusEntries (project: string) =
    gitRaw project [ "status"; "--porcelain=v1"; "-z"; "--untracked-files=all" ] |> Result.map parsePorcelainZ

let private gitStatusPaths (project: string) = gitStatusEntries project |> Result.map (List.map snd)

/// Q6: every on-disk entry a declared entry covers (a glob's matches under its literal folder, a folder's whole tree),
/// walked without ever entering a link, that is a link resolving outside the project. At most 20000 entries are walked.
let declaredLinksOutside (project: string) (entry: string) : string list =
    try
        let n = HandoffRules.normalizePath entry
        let isDir = n.EndsWith("/")
        let segs = n.TrimEnd('/').Split('/')
        let literal = segs |> Array.takeWhile (fun s -> not (s.Contains('*') || s.Contains('?') || s.Contains('[')))
        let wild = literal.Length < segs.Length
        if not wild && not isDir && not (Directory.Exists(Path.Combine(project, n))) then []
        else
            let start = Path.Combine(Array.append [| project |] literal)
            if not (Directory.Exists start) || PathSafety.isLink start then []
            else
                let found = ResizeArray<string>()
                let mutable budget = 20000
                let rec walk (dir: string) =
                    for e in (try Directory.EnumerateFileSystemEntries(dir) |> Seq.toArray with _ -> [||]) do
                        budget <- budget - 1
                        if budget > 0 then
                            let r = rel project e
                            let covered = not wild || HandoffRules.declaredMatch n r
                            if PathSafety.isLink e then
                                if covered && PathSafety.escapesProject project r then found.Add r
                            elif Directory.Exists e then walk e
                walk start
                found |> Seq.toList
    with _ -> []

/// Q9 (IO): a declared entry with its literal folder part resolved through in-project links (the wildcard tail and a
/// trailing `/` kept). An entry that leaves the project or cannot be resolved is returned normalised as it was.
let canonicalEntry (project: string) (entry: string) : string =
    let n = HandoffRules.normalizePath entry
    try
        let trail = if n.EndsWith("/") then "/" else ""
        let segs = n.TrimEnd('/').Split('/')
        let literal = segs |> Array.takeWhile (fun s -> not (s.Contains('*') || s.Contains('?') || s.Contains('[')))
        if literal.Length = 0 then n
        else
            let rootReal = PathSafety.realPath project
            let real = PathSafety.onDiskCase (PathSafety.realPath (Path.Combine(Array.append [| project |] literal)))
            if not (PathSafety.isUnder rootReal real) then n
            else
                let relReal = Path.GetRelativePath(PathSafety.onDiskCase rootReal, real).Replace('\\', '/')
                let tail = segs |> Array.skip literal.Length
                String.Join("/", Array.append [| relReal |] tail) + trail
    with _ -> n

/// R4 + Q6: a declared entry leads out of the project: its literal part through a link, or any on-disk match.
let declaredEscapes (project: string) (entry: string) : bool =
    PathSafety.escapesProject project entry || not (declaredLinksOutside project entry).IsEmpty

/// Q6/Q11 (IO): the reasons a changed path of a step is refused, whatever its declared set: it is a link (made or
/// changed by the step), its real path (deepest existing ancestor) is outside the project, or it is a regular file
/// with a second hard link.
let changedPathReasons (project: string) (changed: string list) : string list =
    [ for p in changed |> List.distinct do
          let full = Path.Combine(project, p)
          if PathSafety.isLink full then yield $"changed_path_is_link: {HandoffRules.oneLine p} (a link written or changed by the step; replace it with a real file)"
          elif PathSafety.escapesProject project p then yield $"changed_path_outside_project: {HandoffRules.oneLine p} (resolves outside the project through a link)"
          else
              match PathSafety.hardLinkCount full with
              | Some n when n > 1 -> yield $"changed_path_hard_link: {HandoffRules.oneLine p} ({n} names; the other may be outside the project)"
              | _ -> () ]

/// U7: `rel` is a git submodule (a folder with its own `.git`).
let isSubmodule (project: string) (rel: string) : bool =
    try
        let d = Path.Combine(project, rel.TrimEnd('/'))
        Directory.Exists d && not (PathSafety.isLink d) && (File.Exists(Path.Combine(d, ".git")) || Directory.Exists(Path.Combine(d, ".git")))
    with _ -> false

/// True when a run's `extra` already holds a usable dispatch baseline (FR-095): it is kept across re-issued
/// attempts and escalation, and re-recorded only after a human `--retry`.
let baselineRecorded (extra: JsonObject) : bool =
    match extra["dispatch_baseline"] with
    | :? JsonObject as b -> (jstr b "skipped").IsNone
    | _ -> false

/// Dispatch baseline (Q-B3): `git rev-parse HEAD` plus the `git status --porcelain` path list.
let private gitBaseline (project: string) : JsonObject =
    let o = JsonObject()
    match git project [ "rev-parse"; "HEAD" ], gitStatusPaths project with
    | Ok head, Ok paths ->
        let first = head.Trim().Split('\n')[0]
        o["head"] <- JsonValue.Create(first.Trim())
        o["status"] <- strArray paths
        // Spec 019: the content hash of every file already dirty at dispatch, so step done also scans such a file when
        // the step changed it again (the FR-095 diff does not see it, Q-B3).
        let dirty = JsonObject()
        for p in paths |> List.filter (fun p -> not (p.StartsWith("_code_agent/", StringComparison.Ordinal))) |> List.truncate 2000 do
            let full = Path.Combine(project, p)
            if (try File.Exists full && not (PathSafety.isLink full) && FileInfo(full).Length <= 5L * 1024L * 1024L with _ -> false) then
                match Secrets.fileSha full with
                | Some h -> dirty[HandoffRules.normalizePath p] <- JsonValue.Create(h)
                | None -> ()
        o["dirty"] <- dirty
    | Error e, _
    | _, Error e -> o["skipped"] <- JsonValue.Create($"not a git repository or git failed: {e}")
    o

/// Changed files since the baseline and the untracked ones among them, or the reason the check is skipped.
let private gitChanged (project: string) (baseline: JsonObject option) : Result<string list * Set<string>, string> =
    match baseline with
    | None -> Error "no dispatch baseline in run.json"
    | Some b ->
        match jstr b "skipped", jstr b "head" with
        | Some reason, _ -> Error reason
        | None, None -> Error "dispatch baseline has no head"
        | None, Some head ->
            match gitRaw project [ "diff"; "--name-only"; "-z"; $"{head}..HEAD" ], gitStatusEntries project with
            | Ok diff, Ok now ->
                let names = diff.Split('\000') |> Array.filter (fun s -> s <> "") |> Array.toList
                let untracked = now |> List.filter (fun (c, _) -> c = "??") |> List.map (fun (_, p) -> HandoffRules.normalizePath p) |> Set.ofList
                Ok(changedSince (jstrList b "status") names (now |> List.map snd), untracked)
            | Error e, _
            | _, Error e -> Error e

/// Spec 014 E2 (FR-052, FR-053): the evidence check of one handoff against its card. Only a `done` handoff of an implement
/// or diagnose card is checked; the card's `work_kind` decides whether the block is required (`fix`) or only checked (any
/// block that cites a file:line or a symbol).
let evidenceOutcomeOf (project: string) (card: JsonObject) (parsed: JsonObject option) (resultField: string option) : Evidence.Outcome =
    let isDiagnose = cardIsDiagnose card
    if resultField = Some "done" && (jstr card "role" = Some "implement" || isDiagnose) then
        let ev = parsed |> Option.bind Evidence.blockOf
        Evidence.check project (jstr card "work_kind") (if isDiagnose then Evidence.Diagnose else Evidence.Implement) ev
    else Evidence.noEvidence

/// Spec 014 T122 (FR-053): the shallow-fix signals of the diff since the dispatch baseline, judged against the handoff's
/// justifications. `changed` is the step's own set (the same filter as the declared-files check). IO: reads git and the new files.
let shallowOutcomeOf (project: string) (baseline: JsonObject option) (changed: string list) (untracked: Set<string>) (evidence: JsonObject option) : ShallowFix.Outcome =
    match baseline |> Option.bind (fun b -> jstr b "head") with
    | None -> ShallowFix.noOutcome
    | Some head ->
        let catalog = try PipelineHome.resolveTargetHome project with _ -> project
        let signals, _ = ShallowFix.load catalog (Lanes.manifestPacks project) project
        let tracked = changed |> List.filter (fun p -> not (untracked.Contains p))
        let fromDiff =
            if tracked.IsEmpty then []
            else
                match gitRaw project ([ "-c"; "core.quotepath=false"; "diff"; "-U0"; "--no-color"; "--no-ext-diff"; "--no-renames"; head; "--" ] @ tracked) with
                | Ok text -> ShallowFix.parseDiff text
                | Error _ -> []
        let fromNew =
            [ for p in changed do
                  if untracked.Contains p then
                      let full = Path.Combine(project, p)
                      if File.Exists full && FileInfo(full).Length <= 300_000L then
                          yield ShallowFix.ofNewFile p (try File.ReadAllText full with _ -> "") ]
        ShallowFix.judge (ShallowFix.compute signals (fromDiff @ fromNew)) (ShallowFix.justificationsOf evidence)

/// Spec 014 E2 (FR-051): refusal reasons of a diagnose run for the changed files since its dispatch. Untracked files (its
/// own notes) and the session folder are allowed; a tracked file that changed is not.
let diagnoseReasonsOf (changed: string list) (untracked: Set<string>) : string list =
    changed
    |> List.filter (fun p -> not (untracked.Contains p) && not (p.StartsWith("_code_agent/", StringComparison.Ordinal)))
    |> List.sort
    |> List.map (fun p -> $"diagnose_changed_tracked_file: {HandoffRules.oneLine p} (a diagnose run reads and runs code but changes no tracked file; put the diagnosis in the handoff)")

/// A card ready to print. `Commit` writes card, brief, run record and events; None when it is already on disk.
type private Prepared =
    { Issued: IssuedCard
      Card: JsonObject
      Gate: GateInfo option
      Commit: (unit -> unit) option }

let private textNode (s: string) : JsonNode | null = JsonValue.Create(s)

let private event (ctx: Context) (t: string) (agent: string option) (fields: (string * JsonNode | null) list) : JournalEvent =
    let p = JsonObject()
    for (k, v) in fields do p[k] <- v
    { At = Runs.utcStamp ctx.Now; Type = t; Agent = agent; Payload = p }

/// Tool statuses for one card (FR-068): `.agents/tools.status.json` while fresh, else a new check with the
/// card's lane and role (written back). `need` always comes from the card's lane and role.
let private toolChecks (ctx: Context) (role: string) (workKind: string option) : ToolCheck list =
    let catalog = try PipelineHome.resolveTargetHome ctx.Project with _ -> ctx.Project
    let packs = Lanes.manifestPacks ctx.Project
    let reqs = Tools.load catalog packs ctx.Project
    let tctx: Tools.Context = { Lane = ctx.LaneId; Role = Some role; WorkKind = workKind }
    let statusesOf (file: JsonObject) =
        match file["tools"] with
        | :? JsonArray as arr ->
            arr
            |> Seq.choose (fun n ->
                match n with
                | :? JsonObject as t -> jstr t "id" |> Option.map (fun id -> id, (defaultArg (jstr t "status") "unknown", jstr t "fix"))
                | _ -> None)
            |> Map.ofSeq
        | _ -> Map.empty
    // Fresh = inside the window and no tool that is required for this card is missing from the file
    // (a requirement added after the last check must be checked, not skipped).
    // A requirements file edited after the check makes the status file stale too.
    let requirementsChangedAfter (checkedAt: string option) =
        let sources =
            [ yield Path.Combine(catalog, "core", "tools.yml")
              for p in packs do yield Path.Combine(catalog, "packs", p, "tools.yml")
              yield Path.Combine(ctx.Project, ".agents", "tools.yml") ]
        match checkedAt |> Option.map (fun s -> DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AdjustToUniversal ||| Globalization.DateTimeStyles.AssumeUniversal)) with
        | Some(true, t) -> sources |> List.exists (fun f -> File.Exists(f) && File.GetLastWriteTimeUtc(f) > t.AddSeconds(1.0))
        | _ -> true
    let fresh =
        tryParseObject (Tools.statusPath ctx.Project)
        |> Option.filter (fun f -> statusFresh (jstr f "checked_at") reqs.FreshnessMinutes ctx.Now)
        |> Option.filter (fun f -> not (requirementsChangedAfter (jstr f "checked_at")))
        |> Option.map (fun f -> f, statusesOf f)
        |> Option.filter (fun (_, byId) ->
            reqs.Tools
            |> List.forall (fun t ->
                byId.ContainsKey t.Id || Tools.needFor tctx t <> Tools.Required || not (toolApplies ctx.Manifest ctx.Host t)))
    match fresh with
    | Some(_, byId) ->
        reqs.Tools
        |> List.choose (fun t ->
            Map.tryFind t.Id byId
            |> Option.map (fun (status, fix) -> { Id = t.Id; Required = (Tools.needFor tctx t = Tools.Required); Status = status; Fix = fix }))
    | None ->
        let report = Tools.run catalog packs ctx.Project tctx
        Tools.writeStatus ctx.Project report
        report.Results
        |> List.map (fun r -> { Id = r.Id; Required = (r.Need = Tools.Required); Status = Tools.statusName r.Status; Fix = r.Fix })

let private lastRefusal (sdir: string) (key: string) : string list =
    let events, _ = readAll (Runs.eventsPath sdir)
    events
    |> List.filter (fun e -> e.Type = "handoff_rejected" && payloadKey e = Some key)
    |> List.tryLast
    |> Option.map (fun e -> jstrList e.Payload "reasons")
    |> Option.defaultValue []

/// Spec 016 FR-017: the step key `prior_work` of a workflow step: `check` (the requirements step that runs the prior-work
/// check) or `answered` (the requirements step that runs again after the human answered the prior-work gate).
let priorWorkMode (workflow: YamlMappingNode option) (stepId: string) : string option =
    match snd (resolveStep workflow stepId) with
    | Some step -> Lanes.tryScalar step "prior_work"
    | None -> None

/// Spec 016 FR-021: the step key `reuse_check: check` of an implement step: its brief lists possible existing code and its
/// handoff states reuse | extend | new per task.
let reuseCheckMode (workflow: YamlMappingNode option) (stepId: string) : string option =
    match snd (resolveStep workflow stepId) with
    | Some step -> Lanes.tryScalar step "reuse_check"
    | None -> None

/// Spec 016 FR-006 (T027): the one line a brief carries when no in-scope entry is listed. Short and fixed.
let memoryNoneLine = "- Memory: no in-scope entries (reins recall <query>)."

/// T027: the recall query for a card, from its task text and step, with no model call.
let memoryBriefQuery (card: JsonObject) : string =
    [ "task"; "step_id"; "role"; "command"; "task_id" ]
    |> List.choose (jstr card)
    |> fun parts -> String.Join(" ", parts @ jstrList card "inputs" @ jstrList card "declared_files")

/// T027/T028: the memory part of a brief. `found` is ranked best first; entries are listed by path with provenance and
/// `check`, never pasted. `room` is what is left of `brief_tokens` after the card: entries that do not fit are dropped,
/// lowest ranked first, and the card is never touched. Empty string when not even the short line fits.
let memoryBlock (found: Memory.Found list) (room: int) : string =
    let tokens (t: string) = Budget.estTokens (Encoding.UTF8.GetByteCount t)
    let lines = found |> List.map Memory.briefEntryLine |> List.filter (fun l -> l <> "")
    if lines.IsEmpty then (if tokens (memoryNoneLine + "\n") <= room then memoryNoneLine + "\n" else "")
    else
        let header = "- Memory (cite as entry:<id>; read the file, do not copy it):"
        let rec take (acc: string list) (used: int) (rest: string list) =
            match rest with
            | l :: tl when used + tokens (l + "\n") <= room -> take (l :: acc) (used + tokens (l + "\n")) tl
            | _ -> List.rev acc, rest.Length
        let kept, dropped = take [] (tokens (header + "\n")) lines
        let more = if dropped > 0 then [ $"  ({dropped} more not listed: brief budget)" ] else []
        let all = if kept.IsEmpty then [] else header :: kept
        match all with
        | [] -> if tokens (memoryNoneLine + "\n") <= room then memoryNoneLine + "\n" else ""
        | _ ->
            let withMore = all @ more
            let text = String.Join("\n", withMore) + "\n"
            if tokens text <= room then text else String.Join("\n", all) + "\n"

/// T027: the recall for a card, entries only, in the rules of `recall` (project always, feature entries of the current
/// feature, session entries of this session; accepted and not superseded). Nothing is read when the store is empty.
let private memoryFound (project: string) (session: string) (card: JsonObject) : Memory.Found list =
    try
        if not (Memory.hasEntries project) then []
        else Memory.recallSources project None (Some session) false (Some [ "entry" ]) (memoryBriefQuery card) None None false 5
    with _ -> []

/// Insert the memory block before the handoff schema line, so the schema stays last.
let withMemoryBlock (brief: string) (block: string) : string =
    if block = "" then brief
    else
        match brief.IndexOf("\nHandoff schema:", StringComparison.Ordinal) with
        | -1 -> brief + block
        | i -> brief.Substring(0, i + 1) + block + brief.Substring(i + 1)

/// FR-006: the brief with its memory block, within what the card leaves of `briefLimit`; the card text is never touched.
let briefWithMemory (project: string) (session: string) (card: JsonObject) (brief: string) (briefLimit: int) : string =
    let cardTokens = Budget.estTokens (Encoding.UTF8.GetByteCount(brief))
    withMemoryBlock brief (memoryBlock (memoryFound project session card) (briefLimit - cardTokens))

/// FR-045: the refusal text when a rendered brief is over the lane's `brief_tokens`, else None.
let briefRefusal (key: string) (estTokens: int) (limit: int) : string option =
    if estTokens > limit then
        Some $"brief for '{key}' is about {estTokens} tokens, over the lane's brief_tokens {limit}; no card issued. Pass long input as a file path (--spec <path>), not as text"
    else None

/// FR-013/FR-045: `--spec` is a short task line or a path. Longer than 500 characters or multi-line: refused.
let specRefusal (spec: string) : string option =
    if spec.Length > 500 || spec.Contains('\n') || spec.Contains('\r') then
        Some "--spec is too long or has line breaks (limit: 500 characters, one line); write the text to a file and pass its path: --spec <path>"
    else None

/// E8: when a run is opened, a `handoff.json` already in its folder (written while the card was held, or planted) is
/// moved to `handoff.preexisting.<n>.json`, as refused and failed handoffs are moved aside; returns the new path.
let setAsidePreexisting (sessionDir: string) (key: string) : string option =
    let handoff = Runs.handoffPath sessionDir key
    if File.Exists(handoff) then
        let dir = Runs.runDir sessionDir key
        let n = Seq.initInfinite ((+) 1) |> Seq.find (fun i -> not (File.Exists(Path.Combine(dir, $"handoff.preexisting.{i}.json"))))
        let dest = Path.Combine(dir, $"handoff.preexisting.{n}.json")
        PathSafety.SafeFile.Move(handoff, dest)
        Some dest
    else
        None

/// Enrich an agent card behind the tool gate. Blocked by a failed required tool → Error (no card).
// ---------------------------------------------------------------------------
// Feature owner (spec 017 FR-012, FR-017, FR-024; T024, T026, T028, T029)
// ---------------------------------------------------------------------------

/// Assign the owner of a session whose confirmed lane has `feature_owner: true`, before its first card (FR-012). Written once.
let assignOwner (project: string) (session: string) (confirmedLane: string option) (registry: JsonObject option) (now: DateTime) : unit =
    match confirmedLane with
    | None -> ()
    | Some lane ->
        let _, lanes, _ = Lanes.loadForTarget project
        if lanes |> List.exists (fun l -> l.Lane = lane && l.FeatureOwner) then
            let agent =
                registry
                |> Option.bind (fun r -> roleEntry r Roles.ownerRole)
                |> Option.map (fun e -> e.Agent)
                |> Option.defaultValue Roles.ownerAgent
            Owner.assign project session lane agent now |> ignore

/// The owner gate of an owner step and whether the human gate after it reads the review verdict (`verdict_file`),
/// from the run's workflow. None when the step is not an owner step.
let ownerGateInfo (workflow: YamlMappingNode option) (stepId: string) : (string * bool) option =
    match workflow, snd (resolveStep workflow stepId) with
    | Some wf, Some step ->
        match OwnerLane.ownerGateOf step with
        | None -> None
        | Some gate ->
            let top = match Lanes.trySequence wf "steps" with Some s -> [ for c in s.Children do match c with :? YamlMappingNode as m -> yield m | _ -> () ] | None -> []
            let after = top |> List.skipWhile (fun m -> Lanes.tryScalar m "id" <> Some stepId) |> List.skip 1
            let reads =
                after |> List.tryFind (fun m -> Lanes.tryScalar m "type" = Some "gate")
                |> Option.exists (fun g -> (Lanes.tryScalar g "verdict_file").IsSome)
            Some(gate, reads)
    | _ -> None

/// The owner gate whose assessment a human gate step shows, and whether that gate also reads the review verdict: the
/// nearest top-level owner step before the gate step, with no other gate between them. None for any other gate.
let ownerGateOfGateStep (workflow: YamlMappingNode option) (gateStepId: string) : (string * bool) option =
    match workflow with
    | None -> None
    | Some wf ->
        let top = match Lanes.trySequence wf "steps" with Some s -> [ for c in s.Children do match c with :? YamlMappingNode as m -> yield m | _ -> () ] | None -> []
        match top |> List.tryFindIndex (fun m -> Lanes.tryScalar m "id" = Some gateStepId && Lanes.tryScalar m "type" = Some "gate") with
        | None -> None
        | Some gi ->
            let gateStep = top[gi]
            top
            |> List.take gi
            |> List.rev
            |> List.takeWhile (fun m -> Lanes.tryScalar m "type" <> Some "gate")
            |> List.tryPick (fun m -> OwnerLane.ownerGateOf m)
            |> Option.map (fun g -> g, (Lanes.tryScalar gateStep "verdict_file") |> Option.exists (fun v -> v <> "prior_work"))

/// The gate whose reason an `approve` at gate step `gateStepId` needs (spec 017 Q-R9, spec 018 T012): the owner gate of
/// the step, or `prior-work` for a gate that reads the prior-work answer. None for any other gate.
let reasonGateOfGateStep (workflow: YamlMappingNode option) (gateStepId: string) : string option =
    match ownerGateOfGateStep workflow gateStepId with
    | Some(gate, _) -> Some gate
    | None ->
        let isPriorWork =
            match workflow with
            | None -> false
            | Some wf ->
                let top = match Lanes.trySequence wf "steps" with Some s -> [ for c in s.Children do match c with :? YamlMappingNode as m -> yield m | _ -> () ] | None -> []
                // the prior-work gate sits inside an `if`: look through nested steps too
                let rec all (ms: YamlMappingNode list) : YamlMappingNode list =
                    ms @ (ms |> List.collect (fun m -> [ "then"; "else"; "steps" ] |> List.collect (fun k -> match Lanes.trySequence m k with Some sq -> all [ for c in sq.Children do match c with :? YamlMappingNode as x -> yield x | _ -> () ] | None -> [])))
                all top |> List.exists (fun m -> Lanes.tryScalar m "id" = Some gateStepId && Lanes.tryScalar m "type" = Some "gate" && Lanes.tryScalar m "verdict_file" = Some "prior_work")
        if isPriorWork then Some "prior-work" else None

/// `approve` against a recommendation needs the human's reason, given with `owner approve-reason`: over a `not met`
/// scenario (spec 017 FR-018, Q-R9), an open blocker or major finding at the final gate, or earlier work judged duplicate
/// or conflicts (spec 018 T012). `reject`, a gate already answered and a gate with no reason gate are not asked.
let ownerGateRefusal (workflow: YamlMappingNode option) (gateStepId: string) (recorded: string option) (answer: string) (project: string) (session: string) (key: string) : string option =
    if recorded.IsSome || answer = "reject" then None
    else
        match reasonGateOfGateStep workflow gateStepId with
        | None -> None
        | Some gate -> Owner.againstRefusal project session gate key

/// Spec 017 FR-011 (T031): a handoff with an assessment is written by an owner run that did not produce what it
/// assesses; any other role's handoff carries no assessment. A refusal names the run.
let independenceReasons (sessionDir: string) (card: JsonObject) (key: string) (parsed: JsonObject option) : string list =
    let role = defaultArg (jstr card "role") ""
    let hasAssessment = parsed |> Option.bind (fun o -> jobj o "outputs") |> Option.exists (fun x -> not (isNull x["assessment"]))
    let artifacts = parsed |> Option.map (fun o -> jstrList o "artifacts") |> Option.defaultValue []
    if role = Roles.ownerRole then
        match jstr card "owner_gate" with
        | Some gate -> Independence.assessmentRefusals sessionDir gate key role artifacts
        | None -> []
    elif hasAssessment then
        [ $"independence: run '{key}' (role {role}) wrote an owner assessment; only the owner role does, and only a run that produced none of the assessed artifacts (spec 017 FR-011)" ]
    else []

/// The fields an owner card carries: the dossier path, the gate, the only file it may change (read-only, T028) and, at
/// the gate that reads the review verdict, the verdict file path (T029). Error when the feature directory is unknown.
let ownerCardFields (project: string) (session: string) (workflow: YamlMappingNode option) (stepId: string) (card: JsonObject) : Result<unit, string> =
    match Dossier.featureDirOf project with
    | Error e -> Error $"card_refused: the owner card needs the feature directory ({e}); the specify step writes .specify/feature.json"
    | Ok dir ->
        let dossier = Path.GetRelativePath(project, Path.Combine(dir, "dossier.md")).Replace('\\', '/')
        card["dossier"] <- JsonValue.Create(dossier)
        card["declared_files"] <- strArray [ dossier ]
        match ownerGateInfo workflow stepId with
        | Some(gate, reads) ->
            card["owner_gate"] <- JsonValue.Create(gate)
            if reads then card["review_verdict_file"] <- JsonValue.Create(Owner.verdictFileFor project session)
        | None -> ()
        Ok()

/// Why an owner handoff is refused (T026): the dossier check, a stale dossier, an open unknown, the assessment schema.
/// Empty for a handoff that is not `done` (it is refused for its result anyway). Pure over what it reads from disk.
let ownerHandoffReasons (project: string) (session: string) (card: JsonObject) (parsed: JsonObject option) : string list =
    match jstr card "owner_gate" with
    | None -> [ "owner_assessment: the card has no owner_gate; the owner step needs owner_gate in workflow.yml" ]
    | Some gate ->
        match Dossier.featureDirOf project |> Result.bind (fun dir -> Dossier.evaluateIn project dir |> Result.map (fun r -> dir, r)) with
        | Error e -> [ $"owner_check_refused: {e}" ]
        | Ok(_, r) ->
            let accepted = Owner.readAccepted project session |> List.map (fun a -> a.Id)
            let scenarios = r.Expected |> List.filter (fun e -> e.Kind = Dossier.Scenario) |> List.map (fun e -> e.Id)
            let assessment = parsed |> Option.bind (fun o -> jobj o "outputs") |> Option.bind (fun x -> x["assessment"] |> Option.ofObj)
            Owner.dossierProblems r accepted
            @ Owner.assessmentProblems gate scenarios (jstr card "review_verdict_file").IsSome (Owner.verdictState project session) (match assessment with Some a -> a | None -> null)

/// Spec 014 E1 (FR-059, FR-060): the map slice of an implement card. The slice is a file the brief names; its tokens count
/// toward `brief_tokens`, and it is cut to the room the rest of the brief leaves, so it never makes the brief too big.
/// Returns the brief with the reference line, and the slice to write (path-independent text and its facts).
let mapSliceFor (project: string) (card: JsonObject) (brief: string) (briefLimit: int) (slicePath: string) : string * CodeMap.SliceInfo option =
    let tokensOf (t: string) = Budget.estTokens (Encoding.UTF8.GetByteCount t)
    let cfg = CodeMap.readConfig project
    let room = briefLimit - tokensOf brief - 70
    if room < 120 then brief, None
    else
        let title = defaultArg (jstr card "task") (defaultArg (jstr card "task_id") (defaultArg (jstr card "key") "task"))
        let declared = jstrList card "declared_files"
        let named = CodeMap.namedSymbols (defaultArg (jstr card "task") "")
        match CodeMap.sliceFor project title declared named (min cfg.SliceBudget room) with
        | None -> brief, None
        | Some s ->
            let label =
                if s.Provider = "fallback" then "fallback: word search, no callers"
                elif s.Stale then $"{s.Provider}, STALE"
                else s.Provider
            let line =
                $"- Map slice (approximate; {label}; map commit {s.MapCommit}): {slicePath}; orientation for callers and dependents, not evidence; confirm with a live query before changing a public signature (FR-061).\n"
            let withLine = withMemoryBlock brief line
            if tokensOf withLine + s.Tokens > briefLimit then brief, None else withLine, Some s

/// Spec 014 FR-063: whether the `query` layer (Serena) is usable for this card, from the tool check (a failed optional
/// tool is in `degraded`). Recorded in the run's metrics.
let queryAvailability (catalog: string) (degraded: string list) : string =
    let queryTools = CodeMap.toolLanguages catalog |> List.filter (fun (_, layer, _) -> layer = "query") |> List.map (fun (id, _, _) -> id)
    if queryTools.IsEmpty then "unknown"
    elif queryTools |> List.exists (fun id -> not (List.contains id degraded)) then "available"
    else "unavailable"

/// The work kind of a card file as the tool gate sees it: the plan item, a marker in the task line, else the step's kind.
let workKindOfStub (stepKind: string option) (stub: JsonObject) : string option =
    let item = fanItem stub
    fst (Evidence.resolveWorkKind (item |> Option.bind (fun i -> i.WorkKind)) (item |> Option.bind (fun i -> i.Title)) stepKind)

/// T120: the accepted handoff of the diagnose run of the same task, when the card is the implement run of a `fix` task.
/// Project-relative; None for any other card or when no diagnose run of that task was accepted.
let diagnosisHandoffFor (project: string) (sdir: string) (card: JsonObject) : string option =
    match jstr card "task_id", jstr card "work_kind" with
    | Some t, Some "fix" when not (cardIsDiagnose card) ->
        readCards sdir
        |> List.filter (fun c -> cardIsDiagnose c.Card && jstr c.Card "task_id" = Some t)
        |> List.tryPick (fun c ->
            let h = Runs.handoffPath sdir c.Key
            match tryParseObject h with
            | Some o when (match o["accepted"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false) ->
                Some(rel project h)
            | _ -> None)
    | _ -> None

let private prepareAgent
    (ctx: Context)
    (cf: CardFile)
    (entry: RoleEntry)
    (run: Runs.Run)
    (transitionEvents: JournalEvent list)
    (refused: string list)
    : Result<Prepared, string> =
    let key = cf.Key
    let role = defaultArg (jstr cf.Card "role") ""
    let overrides = readOverrides ctx.SessionDir
    // Spec 014 E2: the tool gate sees the card's resolved work kind (plan item, task-line marker, step), so a `fix` task in
    // the full and fast lanes needs the `query` tool (core/tools.yml rule on serena).
    let gateKind =
        workKindOfStub (match ctx.Workflow with Some wf -> (stepConfig wf (defaultArg (jstr cf.Card "step_id") key)).WorkKind | None -> None) cf.Card
    let verdict = toolGate (Timing.time "card.toolChecks" (fun () -> toolChecks ctx role gateKind)) overrides
    if not verdict.Blocked.IsEmpty then
        Error(blockedMessage (Tools.currentOs ()) key role verdict.Blocked)
    else
        let tier = tierName run.Tier
        let model = modelFor ctx.Manifest ctx.Host tier
        let runDir = Runs.runDir ctx.SessionDir key
        let briefPath = Path.Combine(runDir, "brief.md")
        let stepId = defaultArg (jstr cf.Card "step_id") key
        let config = match ctx.Workflow with Some wf -> stepConfig wf stepId | None -> emptyConfig
        let address = stepAddress ctx.Workflow stepId
        let batch =
            match testedBatch ctx.Workflow stepId with
            | Some b -> batchTaskIds ctx.Workflow b (readCards ctx.SessionDir)
            | None -> []
        // T074 (FR-102): skills and modules come only from the dispatched agent's own folder.
        let placedResult =
            resolvePlacedChecked
                entry.Agent
                (Placement.readLock (Placement.lockPath ctx.Project)).Entries
                config.Modules
                (fun p -> File.Exists(Path.Combine(ctx.Project, p)))
                (resolvesInsideAgent ctx.Project entry.Agent)
        match placedResult with
        | Error bad ->
            let prior, _ = readAll (Runs.eventsPath ctx.SessionDir)
            let already =
                prior |> List.exists (fun e -> e.Type = "card_refused" && payloadKey e = Some key)
            if not already then
                Runs.appendEvents
                    ctx.SessionDir
                    [ event ctx "card_refused" None
                          [ "key", textNode key
                            "reason", textNode "path_outside_agent_folder"
                            "path", textNode bad.Path ] ]
            Error(refusalMessage key bad)
        | Ok placed ->
        let e =
            { Session = ctx.Session
              WorkflowId = ctx.WorkflowId
              EngineRunId = ctx.Engine.RunId
              Host = ctx.Host
              ProjectRoot = ctx.Project
              ExtraArgs = HostAdapters.extraArgs ctx.Manifest ctx.Host
              Entry = entry
              Tier = tier
              Model = model
              TaskId = jstr cf.Card "task_id"
              Inputs = ctx.Inputs
              Config = config
              RetryCap = run.RetryCap
              BriefPath = rel ctx.Project briefPath
              HandoffPath = rel ctx.Project (Runs.handoffPath ctx.SessionDir key)
              WorkspaceId = Some ctx.WorkspaceId
              PlacedSkills = placed.Skills
              ModulePaths = placed.ModulePaths
              ModuleIndex = placed.Index
              Iteration = (if address.Loop.IsSome then Some address.Iteration else None)
              ItemIndex = address.ItemIndex
              Batch = batch
              Findings =
                findingsStepId ctx.Workflow stepId
                |> Option.map (fun fid ->
                    let fkey = keyOf fid
                    fid, fkey, rel ctx.Project (Runs.handoffPath ctx.SessionDir fkey)) }
        let card = enrichCard cf.Card e
        diagnosisHandoffFor ctx.Project ctx.SessionDir card |> Option.iter (fun d -> card["diagnosis_handoff"] <- JsonValue.Create(d))
        let ownerCard = if role = Roles.ownerRole then ownerCardFields ctx.Project ctx.Session ctx.Workflow stepId card else Ok()
        match ownerCard with
        | Error msg -> Error msg
        | Ok() ->
        // E1: a declared file set (step `declared_files`/`files`, or a fan-out item's `files`) is project-relative.
        // R4/R5/R13: lexical rules first, then the file system (a link that leaves the project); stored normalised.
        let declaredProblem (f: string) =
            match HandoffRules.fileEntryProblem f with
            | Some code -> Some(HandoffRules.fileProblemText code)
            | None when (HandoffRules.declaredAreaProblem f).IsSome -> Some(HandoffRules.fileProblemText (HandoffRules.declaredAreaProblem f).Value)
            | None when declaredEscapes ctx.Project f -> Some(HandoffRules.fileProblemText "link")
            | None -> None
        match jstrList card "declared_files" |> List.tryPick (fun f -> declaredProblem f |> Option.map (fun why -> f, why)) with
        | Some(bad, why) ->
            // U9: when a link on disk makes the entry leave the project, the fix is to remove that link.
            let links =
                if why = HandoffRules.fileProblemText "link" then
                    let inside = declaredLinksOutside ctx.Project bad
                    let own =
                        // The literal part itself (or one of its folders) may be the link.
                        let segs = (HandoffRules.normalizePath bad).TrimEnd('/').Split('/')
                        [ for i in 1 .. segs.Length do
                              let rel = String.Join("/", segs |> Array.take i)
                              if PathSafety.isLink (Path.Combine(ctx.Project, rel)) then yield rel ]
                    (own @ inside) |> List.distinct
                else []
            let fix =
                match links with
                | [] -> "fix the workflow step or the tasks handoff"
                | ls -> $"""remove the link {String.Join(", ", ls |> List.map HandoffRules.oneLine)} (it leads outside the project), then run reins step next again; or fix the tasks handoff"""
            Error $"card_refused: '{key}' declares a file that is refused ({why}): {HandoffRules.oneLine (HandoffRules.withoutFormatChars bad)} (declared files are plain project-relative paths with no '..' segment that stay inside the project; {fix})"
        | None ->
        match jstrList card "declared_files" with
        | [] -> ()
        | fs -> card["declared_files"] <- strArray (fs |> List.map HandoffRules.normalizePath |> List.distinct)
        if not verdict.Degraded.IsEmpty then
            card["degraded"] <- JsonValue.Create(true)
            card["degraded_tools"] <- strArray verdict.Degraded
        let existsRel (relPath: string) =
            if File.Exists(Path.Combine(ctx.Project, relPath)) then Some relPath else None
        let brief =
            renderBriefWith
                (fun f -> File.Exists(Path.Combine(ctx.Project, f)))
                card
                run.Attempt
                ctx.Host
                placed.Index
                (existsRel ".agents/instructions/INDEX.md")
                refused
        let briefLimit =
            laneBudgets ctx.Project ctx.WorkflowId |> Option.bind (fun b -> b.BriefTokens) |> Option.defaultValue Budget.defaultBriefTokens
        // Spec 016 FR-017 (T032): the requirements card of a lane with `prior_work: check` lists possible prior work, by path,
        // within the budget; the hits shown are stored on the card (card.json) and the check is one event.
        let brief, priorEvents =
            match priorWorkMode ctx.Workflow stepId with
            | Some "check" ->
                // A retry never lists what this step wrote itself in an earlier attempt (its refused or failed handoffs' artifacts).
                let earlier =
                    if Directory.Exists runDir then
                        Directory.GetFiles(runDir, "handoff*.json")
                        |> Array.toList
                        |> List.collect (fun f -> match tryParseObject f with Some o -> jstrList o "artifacts" | None -> [])
                    else []
                let check = MemoryPrior.runExcluding ctx.Project ctx.Session ctx.Inputs earlier
                let room = briefLimit - Budget.estTokens (Encoding.UTF8.GetByteCount(brief))
                let block, shown = MemoryPrior.block check room
                MemoryPrior.putOnCard card check shown
                let cands = JsonObject()
                for (pr, n) in check.Candidates do cands[pr] <- JsonValue.Create(n)
                withMemoryBlock brief block,
                [ event ctx "prior_work_checked" None [ "key", textNode key; "shown", JsonValue.Create(shown.Length); "candidates", cands ] ]
            | Some "answered" ->
                match MemoryPrior.readAnswer ctx.Project ctx.Session with
                | Some a ->
                    let cited = String.Join(", ", a.Cited)
                    withMemoryBlock brief $"- Prior-work answer: the human answered {a.Answer} for {cited} (decision entry {a.Entry}). Write the spec now; when the answer is extend, build on that earlier work and cite it.\n", []
                | None -> brief, []
            | _ -> brief, []
        // Spec 016 FR-021 (T037): an implement card of a lane with `reuse_check: check` lists existing code that may already
        // do the job (map symbols, else the labelled word search); the shown candidates are stored on the card.
        let brief, reuseEvents =
            match reuseCheckMode ctx.Workflow stepId with
            | Some "check" when role = "implement" ->
                let cfg = CodeMap.readConfig ctx.Project
                let task = String.Join(" ", [ yield defaultArg (jstr card "task") ""; for f in jstrList card "declared_files" -> Path.GetFileNameWithoutExtension f ])
                let set = CodeMap.reuseCandidates ctx.Project task cfg.ReuseCandidates
                // Spec 014 plan item 2: semantic leads (fresh index only), merged and labelled [semantic]; absent or stale is said.
                let leads = Semantic.leads ctx.Project task cfg.ReuseCandidates
                let set = Semantic.mergeReuse leads set cfg.ReuseCandidates
                card["semantic"] <- (let o = JsonObject() in o["provider"] <- JsonValue.Create(leads.Provider); o["state"] <- JsonValue.Create(leads.State); o["model"] <- JsonValue.Create(leads.Model); o :> JsonNode)
                let room = briefLimit - Budget.estTokens (Encoding.UTF8.GetByteCount(brief))
                let block, shown = ReuseCheck.block set room
                ReuseCheck.putOnCard card set shown
                withMemoryBlock brief block,
                [ event ctx "reuse_check_listed" None
                      [ "key", textNode key
                        "provider", textNode set.Provider
                        "found", JsonValue.Create(set.Found)
                        "shown", JsonValue.Create(shown.Length) ] ]
            | _ -> brief, []
        // FR-006: entries fit into what the card leaves of the budget; the card is never dropped for them.
        let brief = briefWithMemory ctx.Project ctx.Session card brief briefLimit
        // Spec 014 E1 (FR-059): implement cards carry a map slice, counted in the brief's tokens.
        let slicePath = Path.Combine(runDir, "map-slice.md")
        let brief, slice =
            if role = "implement" then mapSliceFor ctx.Project card brief briefLimit (rel ctx.Project slicePath)
            else brief, None
        let briefTokens = Budget.estTokens (Encoding.UTF8.GetByteCount(brief)) + (match slice with Some s -> s.Tokens | None -> 0)
        if slice.IsSome then card["map_slice"] <- JsonValue.Create(rel ctx.Project slicePath)
        match briefRefusal key briefTokens briefLimit with
        | Some msg ->
            // FR-045: no brief over its budget is issued; no run is opened; the event is written once.
            let prior, _ = readAll (Runs.eventsPath ctx.SessionDir)
            let already =
                prior |> List.exists (fun e ->
                    e.Type = "budget_exceeded" && payloadKey e = Some key && jstr e.Payload "action" = Some "brief_refused")
            if not already then
                Runs.appendEvents
                    ctx.SessionDir
                    [ event ctx "budget_exceeded" None
                          [ "key", textNode key
                            "budget", textNode "brief_tokens"
                            "actual", JsonValue.Create(briefTokens)
                            "limit", JsonValue.Create(briefLimit)
                            "action", textNode "brief_refused" ] ]
            Error msg
        | None ->
        let metrics =
            match run.Extra["metrics"] with
            | :? JsonObject as m -> m.DeepClone().AsObject()
            | _ -> JsonObject()
        metrics["brief_est_tokens"] <- JsonValue.Create(briefTokens)
        // FR-063: which code-intelligence layers this run had. `query` is recorded for every agent card.
        let intel = JsonObject()
        intel["query"] <- JsonValue.Create(queryAvailability (try PipelineHome.resolveTargetHome ctx.Project with _ -> ctx.Project) verdict.Degraded)
        match slice with
        | Some sl ->
            intel["map"] <- JsonValue.Create(sl.Provider)
            let m = JsonObject()
            m["provider"] <- JsonValue.Create(sl.Provider)
            m["stale"] <- JsonValue.Create(sl.Stale)
            m["truncated"] <- JsonValue.Create(sl.Truncated)
            m["tokens"] <- JsonValue.Create(sl.Tokens)
            m["map_commit"] <- JsonValue.Create(sl.MapCommit)
            m["head_commit"] <- JsonValue.Create(sl.HeadCommit)
            match sl.FallbackReason with
            | Some why -> m["fallback_reason"] <- JsonValue.Create(why)
            | None -> ()
            metrics["map_slice"] <- m
        | None -> if role = "implement" then intel["map"] <- JsonValue.Create("none")
        // Spec 014 plan item 2: the semantic layer of this run (leads only): provider, state, model when the provider reports it.
        match card["semantic"] with
        | :? JsonObject as sc when (match sc["provider"] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, p -> p <> "none" | _ -> false) | _ -> false) ->
            let sem = JsonObject()
            for k in [ "provider"; "state"; "model" ] do sem[k] <- (match sc[k] with null -> JsonValue.Create("") :> JsonNode | n -> n.DeepClone())
            intel["semantic"] <- sem
        | _ -> ()
        metrics["code_intel"] <- intel
        match metrics["modules"] with
        | null -> metrics["modules"] <- JsonArray()
        | _ -> ()
        let extra = run.Extra.DeepClone().AsObject()
        extra["metrics"] <- metrics
        // T094: where the step sits in the control flow, and the batch a test step covers (FR-096).
        for k in [ "iteration"; "item_index"; "batch" ] do
            match card[k] with
            | null -> extra.Remove(k) |> ignore
            | n -> extra[k] <- n.DeepClone()
        let finalRun =
            { run with
                TaskId = jstr card "task_id"
                Model = model
                Degraded = not verdict.Degraded.IsEmpty
                DegradedTools = verdict.Degraded
                Overrides = run.Overrides @ verdict.Overridden
                Extra = extra }
        let resolved =
            event ctx "role_resolved" (Some entry.Agent) [ "key", textNode key; "role", textNode role; "agent", textNode entry.Agent; "layer", textNode entry.Layer ]
        let overrideEvents =
            verdict.Overridden
            |> List.map (fun (tool, reason) -> event ctx "check_overridden" (Some entry.Agent) [ "key", textNode key; "tool", textNode tool; "reason", textNode reason ])
        let commit () =
            // FR-095 dispatch baseline. Recorded at the FIRST dispatch of the step key and kept across re-issues and
            // escalation; only a human `--retry` clears it. Spec 019: every agent card gets it (step done scans the files
            // the step changed for secrets); the FR-095 check itself still runs only for a card with a declared set or in
            // a lane that delivers no code (D3, Q5).
            if not (baselineRecorded finalRun.Extra) then
                finalRun.Extra["dispatch_baseline"] <- Timing.time "card.gitBaseline" (fun () -> gitBaseline ctx.Project)
            // P1: the protected-area fingerprint, at the first dispatch of the key for every role and lane (kept across
            // re-issues, escalation and a plain --retry; taken again after --retry --accept-protected), in the per-user state.
            match Timing.time "card.ensurePrint" (fun () -> Protected.ensurePrint ctx.Project ctx.Session ctx.Engine.RunId key (fun () -> ctx.Print.Force())) with
            | Some p ->
                let fp = JsonObject()
                fp["entries"] <- JsonValue.Create(p.Entries.Length)
                fp["ms"] <- JsonValue.Create(p.Ms)
                fp["taken_at"] <- JsonValue.Create(p.TakenAt)
                finalRun.Extra["protected_fingerprint"] <- fp
            | None -> ()
            // Tracker mirror at run_opened (FR-031): the task must exist; never blocks the card.
            let opening = transitionEvents |> List.exists (fun e -> e.Type = "run_opened")
            // E8: a handoff that is on disk before its run is opened (planted while the card was held) is never
            // accepted: it is moved aside, as refused and failed handoffs are.
            let setAside =
                match (if opening then setAsidePreexisting ctx.SessionDir key else None) with
                | Some dest ->
                    [ event ctx "handoff_set_aside" None
                          [ "key", textNode key
                            "path", textNode (rel ctx.Project dest)
                            "reason", textNode "a handoff existed before the run was opened; only a handoff written after dispatch is accepted" ] ]
                | None -> []
            let mirrored, mirrorEvents =
                if opening then Runs.mirrorTracker ctx.Tracker ctx.Project ctx.Now None finalRun else finalRun, []
            writeJson (Path.Combine(runDir, "card.json")) card
            writeText briefPath brief
            let sliceEvents =
                match slice with
                | Some sl ->
                    writeText slicePath sl.Text
                    [ event ctx "map_slice_written" None
                          [ "key", textNode key
                            "provider", textNode sl.Provider
                            "stale", JsonValue.Create(sl.Stale)
                            "truncated", JsonValue.Create(sl.Truncated)
                            "tokens", JsonValue.Create(sl.Tokens)
                            "rebuilt", JsonValue.Create(sl.Rebuilt) ] ]
                | None -> []
            Runs.writeRun ctx.SessionDir mirrored
            Runs.appendEvents ctx.SessionDir ((resolved :: transitionEvents) @ setAside @ overrideEvents @ mirrorEvents @ priorEvents @ reuseEvents @ sliceEvents)
            if not verdict.Overridden.IsEmpty then
                // One run only: the override is used up by this card.
                let used = verdict.Overridden |> List.map fst
                writeOverrides ctx.SessionDir ctx.Now (overrides |> List.filter (fun (t, _) -> not (List.contains t used)))
        Ok { Issued = { Key = key; Agent = entry.Agent; Model = model }; Card = card; Gate = None; Commit = Some commit }

let private resolveRole (ctx: Context) (cf: CardFile) : Result<RoleEntry, string> =
    let role = defaultArg (jstr cf.Card "role") ""
    match ctx.Registry |> Option.bind (fun r -> roleEntry r role) with
    | Some entry -> Ok entry
    | None ->
        let stepId = defaultArg (jstr cf.Card "step_id") cf.Key
        Error $"role '{role}' of step '{stepId}' has no agent in .agents/registry.json (run: reins update)"

/// R11 (pure): a dispatched run whose lane host is no longer `host`: the run moved to the new host (host and
/// isolation from the adapter row; state, attempt and baseline unchanged). None when the host is the same.
let hostMove (run: Runs.Run) (host: string) : Runs.Run option =
    let adapter = HostAdapters.adapterFor host
    if run.Host = "" || String.Equals(run.Host, adapter.Host, StringComparison.OrdinalIgnoreCase) then None
    else Some { run with Host = adapter.Host; Isolation = adapter.Isolation }

/// One pending agent card. A `dispatched` run is printed as stored with no write (a repeated `step next`
/// is a no-op); a run past its stale age is persisted `stale` (one `run_stale`) and re-issued. A closed or
/// failed run whose step is still paused (a sibling of the batch is open) prints nothing.
let private prepareAgentCard (ctx: Context) (retried: string option) (cf: CardFile) : Result<Prepared option, string> =
    let stepId = defaultArg (jstr cf.Card "step_id") cf.Key
    let config = match ctx.Workflow with Some wf -> stepConfig wf stepId | None -> emptyConfig
    match Runs.tryReadRun ctx.SessionDir cf.Key with
    | Some(Error e) -> Error e
    | None ->
        resolveRole ctx cf
        |> Result.bind (fun entry ->
            let tier = chooseTier None entry.Tier |> tryParseTier |> Option.defaultValue Strong
            let n: Runs.NewRun =
                { Key = cf.Key
                  Session = ctx.Session
                  EngineRunId = Some ctx.Engine.RunId
                  StepId = stepId
                  TaskId =
                    jstr cf.Card "task_id"
                    |> Option.orElse (fanItem cf.Card |> Option.bind (fun i -> i.Id))
                    |> Option.orElse config.TaskId
                  Role = defaultArg (jstr cf.Card "role") ""
                  Agent = entry.Agent
                  AgentLayer = entry.Layer
                  Isolation = (HostAdapters.adapterFor ctx.Host).Isolation
                  Host = ctx.Host
                  RetryCap = defaultArg (jint cf.Card "retry_cap") 2
                  StaleAfterMin = ctx.StaleAfterMin
                  Tier = tier
                  Model = modelFor ctx.Manifest ctx.Host (tierName tier) }
            let opened, openEvents = Runs.newRun ctx.Now n
            Runs.dispatch ctx.Now opened
            |> Result.bind (fun (r, dispatchEvents) -> prepareAgent ctx cf entry r (openEvents @ dispatchEvents) [])
            |> Result.map Some)
    | Some(Ok run) ->
        let observed, staleEvents = Runs.observeStale ctx.Now (File.Exists(Runs.handoffPath ctx.SessionDir cf.Key)) run
        if not staleEvents.IsEmpty then
            Runs.writeRun ctx.SessionDir observed
            Runs.appendEvents ctx.SessionDir staleEvents
        match observed.State with
        | Opened | Rejected | Stale ->
            // Re-issue on the same record, attempt + 1 (FR-029). `observed.Tier` carries an escalated tier
            // (T043), so the card gets the strong model.
            let refused = if observed.State = Rejected then lastRefusal ctx.SessionDir cf.Key else []
            resolveRole ctx cf
            |> Result.bind (fun entry ->
                Runs.dispatch ctx.Now observed |> Result.bind (fun (r, events) -> prepareAgent ctx cf entry r events refused))
            |> Result.map Some
        | Dispatched when retried = Some cf.Key ->
            // `--retry` already moved the run to dispatched (attempt 1): rewrite card and brief.
            resolveRole ctx cf |> Result.bind (fun entry -> prepareAgent ctx cf entry observed [] []) |> Result.map Some
        | Dispatched when (hostMove observed ctx.Host).IsSome ->
            // R11: the lane host changed since the card was dispatched. The card is issued again for the new host:
            // run.json (host, isolation; state stays dispatched), card.json and brief.md are rewritten together, and a
            // `host_changed` event says so (a session the old host started for this card is stale; do not use it).
            match workspaceMismatch cf.Card ctx.WorkspaceId with
            | Some msg -> Error msg
            | None ->
                let adapter = HostAdapters.adapterFor ctx.Host
                let moved = (hostMove observed ctx.Host).Value
                let changed =
                    event ctx "host_changed" (Some observed.Agent)
                        [ "key", textNode cf.Key
                          "from", textNode observed.Host
                          "to", textNode adapter.Host
                          "isolation", textNode adapter.Isolation ]
                resolveRole ctx cf
                |> Result.bind (fun entry -> prepareAgent ctx cf entry moved [ changed ] [])
                |> Result.map Some
        | Dispatched ->
            match workspaceMismatch cf.Card ctx.WorkspaceId with
            | Some msg -> Error msg
            | None ->
                // E11: a reprinted card carries the dispatch of the current manifest (extra_args, model), not the
                // one it was first issued with; card.json is rewritten only when that changed.
                let card = refreshDispatch ctx.Manifest ctx.Host ctx.Project observed.Model cf.Card
                if card.ToJsonString() <> cf.Card.ToJsonString() then
                    writeJson (Path.Combine(Runs.runDir ctx.SessionDir cf.Key, "card.json")) card
                Ok(Some { Issued = { Key = cf.Key; Agent = observed.Agent; Model = observed.Model }; Card = card; Gate = None; Commit = None })
        | Closed | Failed | Aborted -> Ok None

/// A gate waits for a human: its run is opened with a long stale age so a slow human is not marked stale.
let gateStaleAfterMin = 7 * 24 * 60

/// One paused gate (T040): gate card from the persisted workflow, run record opened and dispatched.
let private prepareGateCard (ctx: Context) (stepId: string) : Result<Prepared, string> =
    let key = keyOf stepId
    match ctx.Workflow |> Option.bind (fun wf -> gateInfo wf stepId) with
    | None -> Error $"gate step '{stepId}' is not in the run's persisted workflow.yml"
    | Some g ->
        // A review gate shows the state of the review (verdict file, must-verify summary), read again at every `step next`.
        let g =
            match g.VerdictFile with
            | Some "prior_work" -> { g with Message = g.Message + "\n\n" + MemoryPrior.gateMessage ctx.Project ctx.Session }
            | Some _ ->
                let arv = (Tools.resolveExecutable "arv").IsSome
                { g with Message = g.Message + "\n\n" + ReviewRequest.gateText ctx.Project ctx.Session ctx.WorkflowId arv }
            | None -> g
        // Spec 017 FR-018, FR-019 (T032, T033): the owner's assessment (and, at the final gate, the verdict) as
        // recommendations; side by side with the disagreement named when they differ. The gate still waits for the human.
        let g =
            match ownerGateOfGateStep ctx.Workflow stepId with
            | Some(ownerGate, reads) ->
                let text = Owner.positionsText ctx.Project ctx.Session ownerGate reads
                if text = "" then g else { g with Message = g.Message + "\n\n" + text }
            | None -> g
        let card = gateCard key stepId ctx.Engine.RunId ctx.Session ctx.WorkflowId g
        let issued = { Key = key; Agent = "human"; Model = None }
        let cardPath = Path.Combine(Runs.runDir ctx.SessionDir key, "card.json")
        let commitWith (r: Runs.Run) (events: JournalEvent list) () =
            writeJson cardPath card
            Runs.writeRun ctx.SessionDir r
            Runs.appendEvents ctx.SessionDir events
        match Runs.tryReadRun ctx.SessionDir key with
        | Some(Error e) -> Error e
        | None ->
            let n: Runs.NewRun =
                { Key = key
                  Session = ctx.Session
                  EngineRunId = Some ctx.Engine.RunId
                  StepId = stepId
                  TaskId = None
                  Role = "gate"
                  Agent = "human"
                  AgentLayer = ""
                  Isolation = "human"
                  Host = ctx.Host
                  RetryCap = 1
                  StaleAfterMin = gateStaleAfterMin
                  Tier = Strong
                  Model = None }
            let opened, openEvents = Runs.newRun ctx.Now n
            Runs.dispatch ctx.Now opened
            |> Result.map (fun (r, events) -> { Issued = issued; Card = card; Gate = Some g; Commit = Some(commitWith r (openEvents @ events)) })
        | Some(Ok run) ->
            match run.State with
            | Dispatched -> Ok { Issued = issued; Card = card; Gate = Some g; Commit = None }
            | Opened | Stale | Rejected ->
                Runs.dispatch ctx.Now run
                |> Result.map (fun (r, events) -> { Issued = issued; Card = card; Gate = Some g; Commit = Some(commitWith r events) })
            | s -> Error $"gate run '{key}' is {stateName s} with no verdict to resume with, but the engine is still paused at it"

/// P1 + U4: the protected changes made since a card was dispatched. A plain `--retry` keeps the card's fingerprint and
/// refuses while there are any (they are listed); `--retry KEY --accept-protected` (the human edited the manifest, say)
/// takes them over as the human's: `protected_changes_accepted {key, paths}`, and the card is fingerprinted again at
/// the re-issue. `--retry` is a human-only command: the pre-bash hook blocks it from Bash while a session is in progress.
let private protectedOnRetry (project: string) (sdir: string) (runId: string) (key: string) (accept: bool) (now: DateTime) : Result<unit, string> =
    let session = sessionNameOf sdir
    match Map.tryFind key (Protected.readPrints project session runId) with
    | None -> Ok()
    | Some print ->
        let guarded = Protected.guardedRuns project
        let journal = Protected.readJournal project
        let since = RunGuard.parseTime print.TakenAt |> Option.defaultValue DateTime.MinValue
        let atWork = Set.union (Protected.sessionsAtWork project session) (Protected.sessionsActiveSince journal session since)
        let changes =
            Protected.violations session print (Protected.walk project guarded) atWork guarded journal (fun p -> Protected.stateOf (Path.Combine(project, p)))
        let paths = changes |> List.map fst
        match paths, accept with
        | [], _ -> Ok()
        | _, false ->
            Error $"""--retry {key}: protected file(s) changed since the card was dispatched: {String.Join(", ", paths |> List.map HandoffRules.oneLine)}; nothing was retried. Undo the change(s) (git checkout, or delete what was added); if the human made them on purpose, the human runs in a terminal: reins step next {session} --retry {key} --accept-protected"""
        | _, true ->
            Protected.dropPrint project session runId key
            eprintfn "NOTE --retry %s --accept-protected: the protected change(s) made since the card was dispatched are accepted as the human's: %s" key (String.Join(", ", paths))
            let p = JsonObject()
            p["key"] <- JsonValue.Create(key)
            p["paths"] <- strArray paths
            Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = "protected_changes_accepted"; Agent = Some "human"; Payload = p } ]
            Ok()

/// `--retry KEY` (human only): move the cap-stamped handoff aside and reset the run to attempt 1.
let private retryRun (project: string) (sdir: string) (runId: string) (now: DateTime) (key: string) (acceptProtected: bool) : Result<bool, string> =
    match Runs.tryReadRun sdir key with
    | None -> Error $"--retry {key}: no run record for that key"
    | Some(Error e) -> Error e
    | Some(Ok run) when run.State = Rejected ->
        // U4: a refused (not yet failed) run: the git baseline is taken again when the card is issued again now, so a
        // file the human changed meanwhile is not counted against the step.
        protectedOnRetry project sdir runId key acceptProtected now
        |> Result.map (fun () ->
            if run.Extra.Remove("dispatch_baseline") then Runs.writeRun sdir run
            false)
    | Some(Ok run) when run.State <> Failed -> Error $"--retry {key}: the run is {stateName run.State}; only a refused (rejected) or failed run can be retried"
    | Some(Ok _) ->
        match protectedOnRetry project sdir runId key acceptProtected now with
        | Error e -> Error e
        | Ok() ->
        let handoff = Runs.handoffPath sdir key
        if File.Exists(handoff) then
            let dir = Runs.runDir sdir key
            let n = Seq.initInfinite ((+) 1) |> Seq.find (fun i -> not (File.Exists(Path.Combine(dir, $"handoff.failed.{i}.json"))))
            PathSafety.SafeFile.Move(handoff, Path.Combine(dir, $"handoff.failed.{n}.json"))
        Runs.retryRun sdir now key
        |> Result.map (fun r ->
            // A human retry starts the step afresh: the baseline is taken again at the next dispatch.
            if r.Extra.Remove("dispatch_baseline") then Runs.writeRun sdir r
            true)

let private failedKey (engine: EngineState) : string option =
    engine.Steps
    |> Map.toList
    |> List.tryPick (fun (id, s) -> if s.Type = "agent" && s.Status = "failed" then Some(keyOf id) else None)

/// The engine error plus what a failed non-agent step (the `specify-ready` shell step) printed: its last `FAIL `
/// line, else its last non-empty output line (D4). The engine itself records only "exited with code 1".
let failureText (engine: EngineState) : string =
    let err = defaultArg engine.Error "no error recorded"
    let explained =
        engine.Steps
        |> Map.toList
        |> List.tryPick (fun (id, s) ->
            if s.Type <> "agent" && s.Status = "failed" && s.Output.Trim() <> "" then
                let lines =
                    s.Output.Replace("\r\n", "\n").Split('\n') |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "")
                let pick =
                    match lines |> Array.tryFindBack (fun l -> l.StartsWith("FAIL ", StringComparison.Ordinal)) with
                    | Some l -> l
                    | None -> Array.last lines
                Some $"step '{id}': {pick}"
            else
                None)
    match explained with
    | Some e -> $"{err} {e}"
    | None -> err

let private stateOfCard (sdir: string) (cf: CardFile) : RunState option =
    match Runs.tryReadRun sdir cf.Key with
    | Some(Ok r) -> Some r.State
    | _ -> None

/// Resume once when the engine is paused and no card of the batch is open (`engine_resumed`). Returns
/// whether it resumed and the engine state afterwards.
let private resumeIfBatchDone (project: string) (sdir: string) (runId: string) (now: DateTime) : Result<bool * EngineState, string> =
    readEngineState project runId
    |> Result.bind (fun engine ->
        let pending = pendingCards engine (readCards sdir)
        if shouldResume engine.Status (pending |> List.map (stateOfCard sdir)) then
            resumeWith project sdir runId (resumeArgv runId)
            |> Result.bind (fun () -> readEngineState project runId)
            |> Result.map (fun e ->
                Runs.appendEvents sdir [ engineResumed now e (pendingCards e (readCards sdir)).Length ]
                true, e)
        else
            Ok(false, engine))

/// T094: one `step_skipped` event per agent or gate step in an untaken `if` branch, once per engine run.
let private recordSkips (sdir: string) (now: DateTime) (engine: EngineState) (workflow: YamlMappingNode option) : unit =
    match skippedSteps workflow engine with
    | [] -> ()
    | skips ->
        let prior, _ = readAll (Runs.eventsPath sdir)
        match skipEvents (Runs.utcStamp now) engine.RunId prior skips with
        | [] -> ()
        | evs -> Runs.appendEvents sdir evs

/// A gate the engine is still paused at while the tool's ledger already holds the human's verdict (the verdict was
/// recorded, the resume did not happen): resume with the LEDGER verdict (D1). A gate run.json in the project that says
/// `closed` is never enough: an agent can write that file.
let private resumeAnsweredGate (project: string) (sdir: string) (runId: string) (now: DateTime) (engine: EngineState) : Result<EngineState, string> =
    let workflow = persistedWorkflow project runId
    let lock = RunGuard.read project (sessionNameOf sdir) runId |> Result.toOption |> Option.flatten
    let answered =
        pausedGates engine workflow
        |> List.tryPick (fun stepId ->
            let run = match Runs.tryReadRun sdir (keyOf stepId) with Some(Ok r) when r.State = Closed -> Some r | _ -> None
            // A legacy run (never locked) keeps its old recovery from the run record.
            let verdict =
                match lock with
                | Some l -> RunGuard.verdictOf l stepId
                | None -> run |> Option.bind (fun r -> r.GateOutcome)
            match run, verdict, workflow |> Option.bind (fun wf -> gateInfo wf stepId) with
            | Some _, Some v, Some { VerdictInput = Some input } -> Some(input, v)
            | _ -> None)
    match answered with
    | None -> Ok engine
    | Some(input, verdict) ->
        resumeWith project sdir runId (gateResumeArgv runId input verdict)
        |> Result.bind (fun () -> readEngineState project runId)
        |> Result.map (fun e ->
            Runs.appendEvents sdir [ engineResumed now e (pendingCards e (readCards sdir)).Length ]
            e)

/// E9 (pure): `run_aborted` once per engine run, when the tool observes the engine `aborted`; `cause` names the gate
/// key whose verdict aborted it, when known.
let abortEvents (at: string) (prior: JournalEvent list) (engine: EngineState) (cause: string option) : JournalEvent list =
    let seen = prior |> List.exists (fun e -> e.Type = "run_aborted" && jstr e.Payload "engine_run_id" = Some engine.RunId)
    if engine.Status <> "aborted" || seen then []
    else
        let p = JsonObject()
        p["engine_run_id"] <- JsonValue.Create(engine.RunId)
        p["error"] <- JsonValue.Create(defaultArg engine.Error "no error recorded")
        match cause with
        | Some k -> p["key"] <- JsonValue.Create(k)
        | None -> ()
        [ { At = at; Type = "run_aborted"; Agent = None; Payload = p } ]

/// E9 (pure): `gate_rejected {key, gate_id, verdict}` for a `reject` verdict, or any verdict after which the engine
/// aborted.
let gateRejectedEvent (at: string) (key: string) (gateId: string) (verdict: string) (engineStatus: string) : JournalEvent option =
    if verdict = "reject" || engineStatus = "aborted" then
        let p = JsonObject()
        p["key"] <- JsonValue.Create(key)
        p["gate_id"] <- JsonValue.Create(gateId)
        p["verdict"] <- JsonValue.Create(verdict)
        Some { At = at; Type = "gate_rejected"; Agent = Some "human"; Payload = p }
    else None

let private recordAbort (sdir: string) (now: DateTime) (engine: EngineState) (cause: string option) =
    let prior, _ = readAll (Runs.eventsPath sdir)
    match abortEvents (Runs.utcStamp now) prior engine cause with
    | [] -> ()
    | evs -> Runs.appendEvents sdir evs

/// Spec 018 T015: the engine run was aborted while a gate had no verdict in the ledger: that gate is recorded as
/// abandoned (never as a reject the human did not give). Once per run and gate; never throws.
let private recordAbandonedOnAbort (project: string) (session: string) (now: DateTime) (engine: EngineState) =
    if engine.Status = "aborted" then
        try
            match RunGuard.read project session engine.RunId with
            | Ok(Some l) -> GateCapture.recordAbandoned project now session l "engine_aborted" |> ignore
            | _ -> ()
        with _ -> ()

// ---------------------------------------------------------------------------
// `step next`
// ---------------------------------------------------------------------------

type NextOptions =
    { Project: string
      Session: string
      Spec: string option
      Retry: string option
      /// P1: with `--retry`, take over the protected changes made since the card was dispatched as the human's.
      AcceptProtected: bool
      Fresh: bool }

type NextResult =
    { Outcome: Outcome
      EngineRunId: string
      Cards: JsonObject list
      /// FR-094: batch cards held back because their declared files overlap an offered or dispatched card.
      Held: HeldCard list
      Budget: BudgetCheck
      /// The lane host the cards are dispatched on (HostAdapters.chooseLaneHost).
      Host: string }

/// Why the tool refused to act. Exit 1 (contract: 0 a result, 1 refused, 2 session lock not obtained).
type Refusal = { Message: string }

let private refused (msg: string) = Error { Message = msg }

/// Hosts of the manifest in order: `hosts[]`, else `host`; neither (or no manifest): `claude`, the default before D.
let manifestHosts (manifest: JsonObject option) : string list =
    let fromArray =
        manifest
        |> Option.bind (fun m -> match m["hosts"] with :? JsonArray as a -> Some a | _ -> None)
        |> Option.map (fun a ->
            a
            |> Seq.choose (fun n ->
                match n with
                | :? JsonValue as v ->
                    match v.TryGetValue<string>() with
                    | true, x -> nonBlank x
                    | _ -> None
                | _ -> None)
            |> Seq.map (fun x -> x.Trim().ToLowerInvariant())
            |> Seq.distinct
            |> Seq.toList)
        |> Option.defaultValue []
    match fromArray with
    | [] ->
        match manifest |> Option.bind (fun m -> jstr m "host") |> Option.bind nonBlank with
        | Some h -> [ h.Trim().ToLowerInvariant() ]
        | None -> [ "claude" ]
    | hs -> hs

/// A new engine run of a session whose `state.json` has a closed status (`step close`, or any status
/// `Workspace.openSessions` drops) reopens it: `status: in_progress` (the tool's journaled write) and a
/// `session_reopened {engine_run_id, was}` event, so the hooks (gate answers, the card, the Bash guard's project-file
/// reading, the session header) see the restarted run. Returns the status it replaced, None when the session was open.
let reopenSession (project: string) (session: string) (runId: string) (now: DateTime) : string option =
    let sdir = Runs.sessionDir project session
    let statePath = Path.Combine(sdir, "state.json")
    match tryParseObject statePath with
    | Some s ->
        match jstr s "status" with
        | Some was when Workspace.isClosedStatus was ->
            s["status"] <- JsonValue.Create("in_progress")
            s["updated_at"] <- JsonValue.Create(Runs.utcStamp now)
            writeJson statePath s
            let p = JsonObject()
            p["engine_run_id"] <- JsonValue.Create(runId)
            p["was"] <- JsonValue.Create(was)
            Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = "session_reopened"; Agent = None; Payload = p } ]
            Some was
        | _ -> None
    | None -> None

/// One `step next`. Call it under the session lock.
let next (opts: NextOptions) (now: DateTime) : Result<NextResult, Refusal> =
    let project = opts.Project
    let sdir = Runs.sessionDir project opts.Session
    let session = readSession sdir
    let registry = tryParseObject (Lanes.registryPath project)
    let manifest = tryParseObject (Path.Combine(project, "pipeline.manifest.json"))
    match opts.Spec |> Option.bind specRefusal with
    | Some msg -> refused msg
    | None ->
    // Q4 (T096): lanes run only on a host with an adapter row that is proven or unverified; a Cursor-only project
    // (also one with a run started before D) is refused before anything starts or resumes.
    match HostAdapters.chooseLaneHostFor manifest (manifestHosts manifest) with
    | Error msg -> refused msg
    | Ok laneHost ->
    // FR-099: no card while a wrong-workspace notice is unanswered.
    match Workspace.pendingMessage project with
    | Some msg -> refused msg
    | None ->
    if opts.Fresh then startOrchestratorSession sdir now
    // P2 (X3): the legacy cut-off of this project, written once (apply/update write it too).
    RunGuard.ensureMarker project now |> ignore
    let workflowOfLane () =
        match session.ConfirmedLane with
        | None -> refused $"session '{opts.Session}' has no confirmed lane (state.json lane_status=confirmed and flow); confirm a lane first"
        | Some lane ->
            let _, lanes, _ = Lanes.loadForTarget project
            match lanes |> List.tryFind (fun l -> l.Lane = lane) with
            | Some l -> Ok l.Workflow
            | None -> refused $"lane '{lane}' is not in the lane registry (see: reins lanes)"
    // E5: an engine run starts only on a lane whose installed composed workflow (base + installed overlays) passes the
    // lane rules; checked before anything is archived or started. A run already in progress is not blocked.
    // I1-I4: the same lane check `verify` runs (Verify.installedLaneCheck): the installed catalog lane equals the
    // catalog, the installed overlays are found as the engine finds them and keep every gate, and the composed lane
    // has its final gate with only closeout and shell steps after it. Live discovery gives the lane's source and layer.
    let liveLanes () =
        Timing.time "next.liveLanes" (fun () ->
        let live =
            try
                (Lanes.discover (PipelineHome.resolveTargetHome project) (Lanes.manifestPacks project) (Some project)).Lanes
            with _ -> []
        let _, registered, _ = Lanes.loadForTarget project
        if live.IsEmpty then registered else live)
    let laneRefusal (workflowId: string) : string option =
        Timing.time "next.laneRefusal" (fun () ->
        let lanes = liveLanes ()
        let lane =
            lanes |> List.tryFind (fun l -> l.Workflow = workflowId)
            |> Option.orElse (lanes |> List.tryFind (fun l -> Some l.Lane = session.ConfirmedLane))
        let name = lane |> Option.map (fun l -> l.Lane) |> Option.defaultValue workflowId
        let problems =
            match lane with
            | Some l when l.Workflow = workflowId -> Verify.installedLaneCheck project lanes l
            | _ ->
                let delivers = lane |> Option.exists (fun l -> l.DeliversCode)
                Verify.installedLaneProblems project workflowId delivers
        match problems with
        | Some(_ :: _ as ps) ->
            let overlays =
                let found, _ = Verify.scanProjectOverlays project (lanes |> List.map (fun l -> l.Workflow))
                found |> List.filter (fun (wf, o) -> wf = workflowId && o.Enabled) |> List.map (fun (_, o) -> o.Source)
            let remedy =
                match lane with
                | Some l -> Verify.installedRemedy l overlays (String.Join("; ", ps))
                | None -> "fix the lane or its overlays in .specify/workflows/"
            Some $"""lane '{name}' ({workflowId}) as installed fails V9, so no engine run is started: {String.Join("; ", ps)}. Remedy: {remedy}; then reins verify"""
        | _ -> None)
    let start (workflowId: string) (oldRunId: string) =
        match opts.Spec, laneRefusal workflowId, hooksRefusal project laneHost.Host with
        | None, _, _ -> refused "starting the workflow needs --spec TEXT"
        | Some _, Some msg, _ -> refused msg
        | Some _, None, Some msg -> refused $"no engine run is started: {msg}"
        | Some _, None, None when (secretStartRefusal project laneHost.Host).IsSome -> refused (secretStartRefusal project laneHost.Host).Value
        | Some spec, None, None ->
            archiveRuns sdir oldRunId |> ignore
            // D4: a restart closes the old run's open gates and drops its recorded answers.
            clearRunAnswers project opts.Session oldRunId
            match Timing.time "next.engine.run" (fun () -> startEngine project workflowId opts.Session spec) with
            | Error e -> refused e
            | Ok runId ->
                Checkpoint.writeWorkflowTwin project opts.Session workflowId runId "running" |> ignore
                // D2: validate and pin what the engine actually composed, before any card. D4: pin the attest mode.
                let attest = attestModeFor project laneHost.Host
                let locked = Timing.time "next.lockNewRun" (fun () -> lockNewRun project sdir workflowId runId (liveLanes () |> List.tryFind (fun l -> l.Workflow = workflowId)) attest (RunGuard.gateWordsOf manifest) now)
                // G3: once the new run's lock is on disk, every earlier open lock of this session is superseded.
                match RunGuard.read project opts.Session runId with
                | Ok(Some _) ->
                    for old in RunGuard.openLocksOf project opts.Session do
                        if old <> runId then RunGuard.markEnded project opts.Session old RunGuard.endedSuperseded now |> ignore
                | _ -> ()
                match locked with
                | Error e -> refused e
                | Ok() ->
                    // A restart of a session the human closed (`step close`) reopens it; else its gates are never answered.
                    match reopenSession project opts.Session runId now with
                    | Some was -> eprintfn "NOTE session %s reopened (status was %s) for the new engine run %s" opts.Session was runId
                    | None -> ()
                    // G1: the session baseline is taken when its first agent-step run is locked; a restart keeps it.
                    Timing.time "next.sessionBaseline" (fun () ->
                        if (Protected.readBaseline project opts.Session).IsNone then
                            Protected.writeBaseline project opts.Session (Protected.take project opts.Session now) |> ignore)
                    Ok(workflowId, runId)
    // 1. Start, restart, retry or keep the run.
    let begun =
        match session.Twin.RunId with
        | None -> workflowOfLane () |> Result.bind (fun wf -> start wf (oldRunIdOf sdir session.Twin))
        | Some runId ->
            let workflowId =
                session.Twin.WorkflowId |> Option.orElse (workflowOfLane () |> Result.toOption) |> Option.defaultValue ""
            match readEngineState project runId with
            | Error e -> refused e
            | Ok engine when (engine.Status = "completed" || engine.Status = "aborted") && opts.Spec.IsSome ->
                // Explicit restart (twin rule 3): a finished run plus a new --spec.
                start workflowId runId
            | Ok _ ->
                let guarded =
                    checkLock project sdir runId now
                    |> Result.bind (fun l -> match l |> Option.bind (fun x -> attestRefusal laneHost.Host x opts.Session) with Some m -> Error m | None -> Ok l)
                match guarded with
                // D2 recovery: a refused or tampered run is restarted with a new --spec (never resumed).
                | Error _ when opts.Spec.IsSome -> start workflowId runId
                | Error e -> refused e
                | Ok _ ->
                match opts.Retry with
                | Some key ->
                    retryRun project sdir runId now key opts.AcceptProtected
                    |> Result.bind (fun resume -> if resume then resumeWith project sdir runId (resumeArgv runId) else Ok())
                    |> Result.mapError (fun e -> { Message = e })
                    |> Result.map (fun () -> workflowId, runId)
                | None -> Ok(workflowId, runId)
    match begun with
    | Error e -> Error e
    | Ok(workflowId, runId) ->
    // Spec 017 FR-012 (T024): the feature owner of an owner lane is assigned once, before the first card of the session.
    assignOwner project opts.Session session.ConfirmedLane registry now
    // 2. Crash recovery: paused with every pending card closed or failed (stamped, not resumed), or at a
    //    gate whose run already holds the verdict: resume once.
    match Timing.time "next.resumeIfDone" (fun () -> resumeIfBatchDone project sdir runId now |> Result.bind (fun (_, e) -> resumeAnsweredGate project sdir runId now e)) with
    | Error e -> refused e
    | Ok engine ->
    if session.Twin.RunId <> Some runId || session.Twin.Status <> Some engine.Status then
        Checkpoint.writeWorkflowTwin project opts.Session workflowId runId engine.Status |> ignore
    let workflow = persistedWorkflow project runId
    // D2 after the resumes: the run copy still matches the lock, and the engine's `if` results are pinned.
    let lockNow =
        match Timing.time "next.checkLock" (fun () -> checkLock project sdir runId now) with
        | Error e -> Error e
        | Ok None -> Ok None
        | Ok(Some l) -> pinConditions project sdir l engine now |> Result.map Some
    match lockNow |> Result.bind (fun l -> match l |> Option.bind (fun x -> attestRefusal laneHost.Host x opts.Session) with Some m -> Error m | None -> Ok l) with
    | Error e -> refused e
    | Ok lock ->
    // D1: no card (and no "completed") while a gate before it has no human verdict in the tool's ledger.
    let ledgerCheck (stepId: string option) =
        match lock, workflow with
        | Some l, Some wf -> gateLedgerProblem l wf engine stepId |> Option.map (gateMissing project sdir now runId)
        | _ -> None
    recordSkips sdir now engine workflow
    recordAbort sdir now engine None
    recordAbandonedOnAbort project opts.Session now engine
    let ctx: Context =
        { Project = project
          SessionDir = sdir
          Session = opts.Session
          WorkflowId = workflowId
          LaneId = session.ConfirmedLane
          Engine = engine
          Registry = registry
          Manifest = manifest
          Host = laneHost.Host
          StaleAfterMin =
            registry |> Option.bind (fun r -> jobj r "orchestration") |> Option.bind (fun o -> jint o "stale_after_min") |> Option.defaultValue 30
          Inputs =
            tryParseObject (Path.Combine(engineRunsDir project, runId, "inputs.json"))
            |> Option.bind (fun o -> jobj o "inputs")
            |> Option.map cardInputs
            |> Option.defaultValue []
          Workflow = workflow
          Tracker = trackerOf project manifest
          WorkspaceId = Workspace.currentId project
          Print =
            lazy
                (Protected.compactJournal project now
                 Protected.take project opts.Session now)
          Now = now }
    // 3. Pending set; agent cards first, gate cards when no agent card is pending (legacy runs: gates only).
    let paused = engine.Status = "paused"
    // FR-094 (T094): open cards of one fan-out batch whose declared files overlap are offered one after
    // the other; a held card opens no run, so the engine is not resumed until it has run too.
    let agentPending, held =
        if paused then planBatchesWith (canonicalEntry project) workflow (fun cf -> stateOfCard sdir cf) (pendingCards engine (readCards sdir)) else [], []
    let ledgerRefusal =
        match engine.Status with
        | "completed" -> ledgerCheck None
        | _ ->
            let steps =
                (agentPending |> List.choose (fun cf -> jstr cf.Card "step_id"))
                @ (if paused && agentPending.IsEmpty then pausedGates engine workflow else [])
            match steps with
            | [] -> None // no card is issued
            | xs -> xs |> List.tryPick (fun s -> ledgerCheck (Some s))
    match ledgerRefusal with
    | Some msg -> refused msg
    | None ->
    // G3: the tool saw this run complete with every gate in its ledger: the run lock no longer keeps the guard on.
    if engine.Status = "completed" && lock.IsSome then RunGuard.markEnded project opts.Session runId RunGuard.endedCompleted now |> ignore
    // G1: a card's first dispatch (an agent card without a print, or a gate card not yet issued), in this run or a
    // restarted one, is compared with the session baseline; `--accept-protected` (human only) takes the changes over.
    let firstDispatch =
        let prints = Protected.readPrints project opts.Session runId
        let agentFirst =
            agentPending
            |> List.exists (fun cf ->
                not (prints.ContainsKey cf.Key)
                && (match stateOfCard sdir cf with Some Closed | Some Failed | Some Aborted -> false | _ -> true))
        let gateFirst =
            paused && agentPending.IsEmpty
            && pausedGates engine workflow
               |> List.exists (fun id -> match Runs.tryReadRun sdir (keyOf id) with Some(Ok r) -> r.State <> Dispatched && r.State <> Closed | _ -> true)
        agentFirst || gateFirst
    let baselineRefusal =
        if lock.IsNone || not (firstDispatch || opts.AcceptProtected) then None
        else
            match Timing.time "next.betweenSteps" (fun () -> Protected.betweenStepsNow project opts.Session now) with
            | None ->
                // A session started by an older build: its baseline is taken now.
                Protected.writeBaseline project opts.Session (Protected.take project opts.Session now) |> ignore
                None
            | Some([], _) -> None
            | Some(changes, print) when opts.AcceptProtected ->
                let paths = changes |> List.map fst
                Protected.writeBaseline project opts.Session print |> ignore
                eprintfn "NOTE --accept-protected: the protected change(s) made between steps are accepted as the human's: %s" (String.Join(", ", paths))
                let p = JsonObject()
                p["scope"] <- JsonValue.Create("between_steps")
                p["engine_run_id"] <- JsonValue.Create(runId)
                p["paths"] <- strArray paths
                Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = "protected_changes_accepted"; Agent = Some "human"; Payload = p } ]
                None
            | Some(changes, _) ->
                let paths = changes |> List.map fst
                let prior, _ = readAll (Runs.eventsPath sdir)
                let same (e: JournalEvent) =
                    e.Type = "protected_area_touched" && jstr e.Payload "engine_run_id" = Some runId && jstr e.Payload "scope" = Some "between_steps"
                    && jstrList e.Payload "paths" = paths
                if not (prior |> List.exists same) then
                    let p = JsonObject()
                    p["engine_run_id"] <- JsonValue.Create(runId)
                    p["scope"] <- JsonValue.Create("between_steps")
                    p["paths"] <- strArray paths
                    Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = "protected_area_touched"; Agent = None; Payload = p } ]
                Some(Protected.betweenStepsText opts.Session changes)
    match baselineRefusal with
    | Some msg -> refused msg
    | None ->
    let collect (items: 'a list) (f: 'a -> Result<Prepared option, string>) =
        let results = items |> List.map f
        match results |> List.choose (function Error e -> Some e | Ok _ -> None) with
        | [] -> Ok(results |> List.choose (function Ok p -> p | Error _ -> None))
        | errors -> Error(String.Join("; ", errors))
    let prepared =
        Timing.time "next.prepare" (fun () ->
        collect agentPending (prepareAgentCard ctx opts.Retry)
        |> Result.bind (fun agents ->
            if not agents.IsEmpty || not paused then Ok agents
            else collect (pausedGates engine workflow) (prepareGateCard ctx >> Result.map Some)))
    match prepared with
    | Error e -> refused e
    | Ok cards ->
    // 4. Budget before anything is opened or dispatched (FR-046).
    let registryLanes = registry |> Option.bind (fun r -> match r["lanes"] with null -> None | n -> Some n)
    let events, _ = readAll (Runs.eventsPath sdir)
    let load =
        sessionLoad
            (fileTokens (Path.Combine(project, ".agents", "agents", "coordinator.md")))
            (match registryLanes with Some l -> Budget.estTokens (Encoding.UTF8.GetByteCount(l.ToJsonString())) | None -> 0)
            (sessionBaseline events engine.CreatedAt)
            events
            (fun k -> fileTokens (Path.Combine(Runs.runDir sdir k, "card.json")))
            (fun k -> fileTokens (Runs.handoffPath sdir k))
            (cards |> List.map (fun p -> p.Issued.Key, jsonTokens p.Card, p.Commit.IsSome))
    let limit =
        laneBudgets project workflowId |> Option.bind (fun b -> b.OrchestratorTokens) |> Option.defaultValue Budget.defaultOrchestratorTokens
    let budget = checkBudget load limit
    match budgetEvent (Runs.utcStamp now) (previousBudgetStatus sdir) budget with
    | Some ev -> Runs.appendEvents sdir [ ev ]
    | None -> ()
    saveBudgetStatus sdir now budget
    let over = budget.Status = Budget.Over && not cards.IsEmpty
    // 5. Commit (run records opened and dispatched before the cards are printed, FR-029) unless over.
    if not over then
        for p in cards do p.Commit |> Option.iter (fun c -> Timing.time "next.commit" c)
        match serializedEvents (Runs.utcStamp now) events held with
        | [] -> ()
        | evs -> Runs.appendEvents sdir evs
        // D4: each gate card issued opens its gate in the lock once (a repeated `step next` keeps the first issued_at,
        // so an answer the human already gave stays valid).
        // P3 (X5): the card is bound to the chat whose Bash call ran this `step next` (pre-bash hook), when seen. A card
        // shown again from another chat moves there and needs an answer given after that.
        match lock with
        | Some l ->
            let chat = RunGuard.chatBinding project opts.Session now
            let stamp = now.ToUniversalTime().ToString("o")
            let issuedGates =
                cards
                |> List.choose (fun p ->
                    match p.Gate, jstr p.Card "step_id" with
                    | Some g, Some id when (RunGuard.verdictOf l id).IsNone -> Some(id, g.Options)
                    | _ -> None)
            let opens =
                [ for og in l.OpenGates do
                      match issuedGates |> List.tryFind (fun (id, _) -> id = og.Gate) with
                      | Some _ when chat.IsSome && og.Chat <> chat -> yield { og with Chat = chat; IssuedAt = stamp }
                      | _ -> yield og
                  for (id, options) in issuedGates do
                      if not (l.OpenGates |> List.exists (fun x -> x.Gate = id)) then
                          yield ({ Gate = id; Options = options; IssuedAt = stamp; Chat = chat }: RunGuard.OpenGate) ]
            if opens <> l.OpenGates then RunGuard.write project { l with OpenGates = opens } |> ignore
        | None -> ()
    let outcome =
        match engine.Status with
        | "paused" when over -> OverBudget
        | "paused" ->
            match cards |> List.filter (fun p -> p.Gate.IsNone), cards |> List.tryPick (fun p -> p.Gate |> Option.map (fun g -> p.Issued.Key, g)) with
            | (_ :: _ as agents), _ -> CardsPending(agents |> List.map (fun p -> p.Issued))
            | [], Some(key, g) -> GatePending(key, g)
            | [], None -> PausedWithoutCard(defaultArg engine.CurrentStepId "?")
        | "completed" -> EngineCompleted
        | "aborted" -> EngineAborted(defaultArg engine.Error "no error recorded")
        | "failed" -> EngineFailed(failedKey engine, failureText engine)
        | other -> EngineOther other
    Ok
        { Outcome = outcome
          EngineRunId = runId
          Cards = (if over then [] else cards |> List.map (fun p -> p.Card))
          Held = (if over then [] else held)
          Budget = budget
          Host = laneHost.Host }

// ---------------------------------------------------------------------------
// `step done` (T041)
// ---------------------------------------------------------------------------

type DoneOptions =
    { Project: string
      Session: string
      Key: string
      Verdict: string option }

type DoneResult =
    { Key: string
      State: string
      Attempt: int
      Reasons: string list
      Resumed: bool
      EngineStatus: string
      Next: string }

/// Artifact kind for the line budget: `spec.md`, `plan.md`, `tasks.md` by file name, anything else `code`.
let artifactKind (path: string) : string =
    match Path.GetFileName(path).ToLowerInvariant() with
    | "spec.md" -> "spec"
    | "plan.md" -> "plan"
    | "tasks.md" -> "tasks"
    | _ -> "code"

/// Escalation limits from the registry (`orchestration`, from core/roles.yml): escalate_after, strong_attempts.
let private escalationLimits (project: string) : int * int =
    let o = tryParseObject (Lanes.registryPath project) |> Option.bind (fun r -> jobj r "orchestration")
    (o |> Option.bind (fun x -> jint x "escalate_after") |> Option.defaultValue 2),
    (o |> Option.bind (fun x -> jint x "strong_attempts") |> Option.defaultValue 1)

let private writeHandoff (path: string) (o: JsonObject) = writeJson path o

let private nextFree (dir: string) (prefix: string) (start: int) =
    Seq.initInfinite (fun i -> i + start) |> Seq.find (fun i -> not (File.Exists(Path.Combine(dir, $"{prefix}.{i}.json"))))

let private withExtra (r: Runs.Run) (fields: (string * JsonNode | null) list) : Runs.Run =
    let extra = r.Extra.DeepClone().AsObject()
    for (k, v) in fields do extra[k] <- v
    { r with Extra = extra }

/// Spec 017 FR-008, SC-003: why a review gate (`verdict_file: review`) cannot pass now, or None. Only an `approved`
/// verdict file of the newest review round lets the gate pass; the tool writes that file, never the agent's handoff.
let reviewGateRefusal (project: string) (session: string) (key: string) : string option =
    match ReviewStore.latestVerdict project session with
    | None ->
        Some $"review gate '{key}': no review round and no verdict file for session '{session}', so it cannot pass (run: reins review open {session}, then the human gives the verdict: reins review verdict {session} approved|changes_requested)"
    | Some(r, None) ->
        Some $"review gate '{key}': round {r.Round} has no verdict file, so it cannot pass (the human gives the verdict: reins review verdict {session} approved|changes_requested, or --arv)"
    | Some(r, Some v) when v.Verdict <> "approved" ->
        Some $"review gate '{key}': the verdict of round {r.Round} is {v.Verdict}, so approve is refused; make the changes and open a new round (reins review open {session}), or answer reject"
    | Some _ -> None

/// What `step done` asks of a gate answer: a review gate (`verdict_file`) with no recorded answer yet, answered with
/// anything but `reject`, needs the approved verdict file. None for any other gate or answer.
let reviewGateVerdictRefusal (g: GateInfo) (recorded: string option) (answer: string) (project: string) (session: string) (key: string) : string option =
    if recorded.IsNone && answer <> "reject" then
        match g.VerdictFile with
        | Some "prior_work" -> MemoryPrior.gateRefusal project session key // spec 016 Q-P11: the human's stop|extend|proceed
        | Some _ -> reviewGateRefusal project session key
        | None -> None
    else None

/// A gate already answered with a different verdict: the refusal text naming the recorded one. The same
/// verdict again stays idempotent (None).
let gateAnsweredDifferently (key: string) (recorded: string option) (verdict: string option) : string option =
    match recorded, verdict with
    | Some r, Some v when r <> v ->
        Some $"gate '{key}' was already answered with verdict '{r}'; '{v}' is refused (a recorded verdict is final)"
    | _ -> None

/// D4 (pure): the ledger `source` of a gate verdict, or Error with the human's latest answer (None: no answer since the
/// card was issued) when the run is pinned `attest: hook` and that answer is not `verdict`. A gate whose verdict is
/// already in the ledger (`recorded`) needs no answer (a repeated `step done` stays idempotent); a legacy run (no lock)
/// keeps `step done`.
let verdictSource
    (lock: RunGuard.RunLock option)
    (recorded: string option)
    (answers: unit -> RunGuard.Attestation list)
    (gate: string)
    (verdict: string)
    : Result<string, RunGuard.Attestation option> =
    match lock with
    | Some l when recorded.IsNone && l.Attest = RunGuard.attestHook ->
        match RunGuard.attestationFor l (answers ()) gate with
        | Some a when a.Verdict = verdict -> Ok "human-attested"
        | found -> Error found
    | Some _ when recorded.IsNone -> Ok "unattested"
    | _ -> Ok "step done"

/// D4: the refusal of `step done --verdict` without the human's own answer.
let unattestedMessage (gate: string) (options: string list) (verdict: string) (found: RunGuard.Attestation option) : string =
    let opts = String.Join(" | ", options)
    match found with
    | Some a ->
        $"the human's answer recorded for gate {gate} is '{a.Verdict}', not '{verdict}'; run step done with --verdict {a.Verdict}, or the human replies again with one of: {opts}"
    | None -> $"no human answer recorded for gate {gate}; the human must reply {opts} in the chat"

/// `delivers_code` of the session's lane (by lane id, else by workflow id) from the registry lanes; an
/// unknown lane delivers no code, so a required `parallel_tasks` may then be empty.
let laneDeliversCode (lanes: Lanes.Lane list) (lane: string option) (workflowId: string) : bool =
    lanes
    |> List.tryFind (fun l -> Some l.Lane = lane)
    |> Option.orElse (lanes |> List.tryFind (fun l -> l.Workflow = workflowId && workflowId <> ""))
    |> Option.exists (fun l -> l.DeliversCode)

let private deliversCode (project: string) (lane: string option) (workflowId: string) : bool =
    laneDeliversCode (Lanes.tryReadRegistryLanes project |> Option.defaultValue []) lane workflowId

/// FR-096: the batch a run tests, from its run record (`batch`, written at dispatch).
let runBatch (run: Runs.Run) : string list =
    match run.Extra["batch"] with
    | :? JsonArray as arr ->
        arr
        |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> nonBlank s | _ -> None) | _ -> None)
        |> Seq.toList
    | _ -> []

// ---------------------------------------------------------------------------
// Secret scan at step done (spec 019)
// ---------------------------------------------------------------------------

/// Files under `dir` (links never entered or listed), project-relative, at most `cap`.
let private filesUnder (project: string) (dir: string) (skipDir: string -> bool) (keep: string -> bool) (cap: int) : string list =
    let acc = ResizeArray<string>()
    let rec walk (d: string) =
        for e in (try Directory.GetFileSystemEntries d |> Array.sort with _ -> [||]) do
            if acc.Count < cap && not (PathSafety.isLink e) then
                if Directory.Exists e then (if not (skipDir e) then walk e)
                elif File.Exists e && keep e then acc.Add(rel project e)
    if Directory.Exists dir && not (PathSafety.isLink dir) then walk dir
    acc |> Seq.toList

/// Names in a run folder that are not this attempt's agent output.
let private notStepOutput (name: string) =
    List.contains name Protected.toolOwnedSessionFiles
    || name = "usage.jsonl"
    || name.EndsWith(".tmp", StringComparison.Ordinal)
    || name.StartsWith("handoff.rejected.", StringComparison.Ordinal)
    || name.StartsWith("handoff.preexisting.", StringComparison.Ordinal)
    || name.StartsWith("handoff.failed.", StringComparison.Ordinal)

/// Spec 019: what step done scans for secrets: the files the step changed or created in the project (the FR-095 change
/// set, also when no file set is declared, plus a file already dirty at dispatch whose content changed since), the
/// handoff's artifacts, and the step's own session files (its run folder; other files of the session folder written
/// after the dispatch). A card dispatched by an older build (no baseline): every dirty and untracked file. Returns the
/// paths and the baseline head.
let secretScanSet (project: string) (sdir: string) (key: string) (run: Runs.Run) (artifacts: string list) : string list * string option =
    let baseline =
        match run.Extra["dispatch_baseline"] with
        | :? JsonObject as b when (jstr b "skipped").IsNone -> Some b
        | _ -> None
    let statusNow =
        gitStatusEntries project
        |> Result.map (List.map (fun (_, p) -> HandoffRules.normalizePath p))
        |> Result.defaultValue []
        |> List.filter (fun p -> not (p.StartsWith("_code_agent/", StringComparison.Ordinal)))
    let changed, head =
        match baseline with
        | Some b ->
            let fromDiff = match gitChanged project (Some b) with Ok(files, _) -> files | Error _ -> statusNow
            let dirty = match b["dirty"] with :? JsonObject as d -> d | _ -> JsonObject()
            let before = jstrList b "status" |> List.map HandoffRules.normalizePath |> Set.ofList
            let again =
                statusNow
                |> List.filter (fun p ->
                    before.Contains p
                    && (match jstr dirty p with
                        | Some h -> Secrets.fileSha (Path.Combine(project, p)) <> Some h
                        | None -> true))
            fromDiff @ again, jstr b "head"
        | None -> statusNow, None
    let runFolder = filesUnder project (Runs.runDir sdir key) (fun _ -> false) (fun f -> not (notStepOutput (Path.GetFileName f))) 2000
    let since =
        run.DispatchedAt |> Option.orElse (Some run.OpenedAt) |> Option.bind RunGuard.parseTime
    let sessionFiles =
        match since with
        | None -> []
        | Some t ->
            let skipDir (d: string) =
                let n = Path.GetFileName d
                n = "runs" || n = "runs.archive"
            let keep (f: string) =
                let n = Path.GetFileName f
                not (notStepOutput n) && n <> ".lock" && n <> "state.json"
                && (try File.GetLastWriteTimeUtc f >= t.ToUniversalTime() with _ -> false)
            filesUnder project sdir skipDir keep 2000
    let arts = artifacts |> List.filter (fun a -> a <> "" && not (Path.IsPathRooted a) && not (a.Contains("..")))
    (changed @ arts @ runFolder @ sessionFiles) |> List.map HandoffRules.normalizePath |> List.distinct, head

/// Spec 019: run gitleaks over the scan set (and over the commits since the baseline head, when the step committed).
/// Inline `gitleaks:allow` markers count only on a line that was already in the file at the baseline commit. A finding
/// in the scanned files counts only when it is new relative to the baseline commit (`Secrets.isNewFinding`); one in the
/// step's own session files (`_code_agent/`) always counts. The history scan is not filtered.
let secretScanWith (runner: Secrets.Runner) (exe: string option) (project: string) (sdir: string) (key: string) (run: Runs.Run) (artifacts: string list) : Secrets.ScanOutcome =
    let paths, head = secretScanSet project sdir key run artifacts
    let isSession (relPath: string) = relPath.StartsWith("_code_agent/", StringComparison.Ordinal)
    let baselineLines = Collections.Generic.Dictionary<string, Set<string> option>()
    // The line keys of the file at the baseline commit; None when it did not exist there (or no baseline head).
    let baselineOf (relPath: string) : Set<string> option =
        match head with
        | None -> None
        | Some h ->
            match baselineLines.TryGetValue relPath with
            | true, s -> s
            | _ ->
                let s =
                    match gitRaw project [ "show"; $"{h}:./{relPath}" ] with
                    | Ok text -> Some(Secrets.baselineKeys text)
                    | Error _ -> None
                baselineLines[relPath] <- s
                s
    let honour (relPath: string) (line: string) =
        if isSession relPath then false
        else
            match baselineOf relPath with
            | Some keys -> keys.Contains(Secrets.lineKey line)
            | None -> false
    let workLines = Collections.Generic.Dictionary<string, string[]>()
    let lineOf (relPath: string) (n: int) : string option =
        let lines =
            match workLines.TryGetValue relPath with
            | true, l -> l
            | _ ->
                let l =
                    try
                        let full = Path.Combine(project, relPath)
                        if File.Exists full && not (PathSafety.isLink full) then File.ReadAllLines full else [||]
                    with _ -> [||]
                workLines[relPath] <- l
                l
        if n >= 1 && n <= lines.Length then Some lines[n - 1] else None
    let files = Secrets.scanFiles runner exe project paths honour |> Secrets.newOnly isSession baselineOf lineOf
    let history =
        match head, git project [ "rev-parse"; "HEAD" ] with
        | Some h, Ok now when now.Trim() <> "" && (now.Trim().Split('\n')[0]).Trim() <> h -> Some(Secrets.scanHistory runner exe project h)
        | _ -> None
    match files, history with
    | Secrets.ScannerMissing, _
    | _, Some Secrets.ScannerMissing -> Secrets.ScannerMissing
    | Secrets.ScanFailed w, _
    | _, Some(Secrets.ScanFailed w) -> Secrets.ScanFailed w
    | Secrets.Findings a, Some(Secrets.Findings b) -> Secrets.Findings(a @ b)
    | Secrets.Findings a, _ -> Secrets.Findings a
    | _, Some(Secrets.Findings b) -> Secrets.Findings b
    | _ -> Secrets.Clean

let complete (opts: DoneOptions) (now: DateTime) : Result<DoneResult, Refusal> =
    let project = opts.Project
    let sdir = Runs.sessionDir project opts.Session
    let session = readSession sdir
    let manifest = tryParseObject (Path.Combine(project, "pipeline.manifest.json"))
    let key = opts.Key
    let result (run: Runs.Run) (reasons: string list) (resumed: bool) (engine: EngineState) (nextText: string) =
        { Key = key
          State = stateName run.State
          Attempt = run.Attempt
          Reasons = reasons
          Resumed = resumed
          EngineStatus = engine.Status
          Next = nextText }
    // Cards of the batch still out with an agent. A card the engine just wrote (no run record yet) is not
    // waited for: `step next` hands it out.
    let waitingFor (engine: EngineState) =
        pendingCards engine (readCards sdir)
        |> List.filter (fun cf -> stateOfCard sdir cf = Some Dispatched)
        |> List.map (fun cf -> cf.Key)
    let lineFor (refusal: RefusalNext) (engine: EngineState) =
        doneNextLine opts.Session key refusal (waitingFor engine) engine.Status (failedKey engine) (defaultArg engine.Error "no error recorded")
    let syncTwin (runId: string) (engine: EngineState) =
        // T094: a resume here may carry the engine past an `if` up to `completed`, with no `step next` after it.
        recordSkips sdir now engine (persistedWorkflow project runId)
        if session.Twin.Status <> Some engine.Status then
            Checkpoint.writeWorkflowTwin project opts.Session (defaultArg session.Twin.WorkflowId engine.WorkflowId) runId engine.Status |> ignore
    match session.Twin.RunId with
    | None -> refused $"session '{opts.Session}' has no engine run (run: reins step next {opts.Session} --spec TEXT)"
    | Some runId ->
    match Runs.tryReadRun sdir key, readEngineState project runId with
    | None, _ -> refused $"no run record for key '{key}' in session '{opts.Session}' (see: reins runs {opts.Session})"
    | Some(Error e), _
    | _, Error e -> refused e
    | Some(Ok run), Ok engine ->
    // D2: the run copy must still match the lock before anything is accepted. P2: on lane host claude only a run
    // pinned `attest: hook`.
    let laneHost =
        match HostAdapters.chooseLaneHostFor manifest (manifestHosts manifest) with
        | Ok h -> h.Host
        | Error _ -> ""
    match Timing.time "done.checkLock" (fun () -> checkLock project sdir runId now) |> Result.bind (fun l -> match l |> Option.bind (fun x -> attestRefusal laneHost x opts.Session) with Some m -> Error m | None -> Ok l) with
    | Error e -> refused e
    | Ok lock ->
    let lockedWorkflow = persistedWorkflow project runId
    // D1: the gates before this step need their human verdicts in the ledger.
    let ledgerRefusal (stepId: string) =
        match lock, lockedWorkflow with
        | Some l, Some wf -> gateLedgerProblem l wf engine (Some stepId) |> Option.map (gateMissing project sdir now runId)
        | _ -> None
    // D1: the tool never reports a run completed while a required gate has no verdict in the ledger.
    let completionRefusal (after: EngineState) =
        let fresh = RunGuard.read project opts.Session runId |> Result.toOption |> Option.flatten
        let problem =
            match lock, fresh, lockedWorkflow with
            | Some _, Some l, Some wf when after.Status = "completed" -> gateLedgerProblem l wf after None |> Option.map (gateMissing project sdir now runId)
            | Some _, None, _ when after.Status = "completed" -> Some $"run {runId}: the run lock disappeared during step done; the run is not reported completed. {restartHint opts.Session}"
            | _ -> None
        // G3: completed with every gate in the ledger: the run lock no longer keeps the guard on.
        if problem.IsNone && after.Status = "completed" && lock.IsSome then
            RunGuard.markEnded project opts.Session runId RunGuard.endedCompleted now |> ignore
        problem
    let card = tryParseObject (Path.Combine(Runs.runDir sdir key, "card.json")) |> Option.defaultValue (JsonObject())
    match gateOfCard card with
    | Some cardGate ->
        // Gate key: close with the verdict and resume with -i <verdict_input>=V. D1: the gate, its options and its
        // verdict input come from the locked definition and the engine's paused gate, never from card.json or
        // run.json (project files an agent can write); the ledger entry is written before the engine sees the verdict.
        let gateId = run.StepId
        let g =
            match lock, lockedWorkflow |> Option.bind (fun wf -> gateInfo wf gateId) with
            | Some _, Some info -> Some info
            | Some _, None -> None
            | None, info -> info |> Option.orElse (Some cardGate) // legacy run: as before
        let recorded =
            match lock with
            | Some l -> RunGuard.verdictOf l gateId
            | None -> run.GateOutcome
        let atGate = pausedGates engine lockedWorkflow |> List.contains gateId
        match g with
        | None -> refused $"gate '{key}': step '{gateId}' is not a gate of the locked lane"
        | Some g ->
        let options = String.Join(" | ", g.Options)
        match run.State, opts.Verdict, g.VerdictInput with
        | _, _, _ when (gateAnsweredDifferently key recorded opts.Verdict).IsSome ->
            refused (gateAnsweredDifferently key recorded opts.Verdict).Value
        | Closed, _, _ -> Ok(result run [] false engine (lineFor NoRefusal engine))
        | _, None, _ -> refused $"gate '{key}' needs --verdict ({options})"
        | _, Some v, _ when not (List.contains v g.Options) -> refused $"verdict '{v}' is not an option of gate '{key}' ({options})"
        | _, _, None -> refused $"gate '{key}' has no verdict_input in the persisted workflow.yml"
        | _, Some _, Some _ when lock.IsSome && not atGate ->
            refused $"gate '{key}': the engine is not paused at gate '{gateId}' (run: reins step next {opts.Session})"
        | _, Some _, Some _ when (ledgerRefusal gateId).IsSome -> refused (ledgerRefusal gateId).Value
        // Spec 017 FR-008, SC-003: a review gate passes (any option but reject) only on an approved verdict file.
        | _, Some v, Some _ when (reviewGateVerdictRefusal g recorded v project opts.Session key).IsSome ->
            refused (reviewGateVerdictRefusal g recorded v project opts.Session key).Value
        // Spec 017 FR-018, Q-R9: approve over a `not met` scenario needs the human's reason (owner approve-reason).
        | _, Some v, Some _ when (ownerGateRefusal lockedWorkflow gateId recorded v project opts.Session key).IsSome ->
            refused (ownerGateRefusal lockedWorkflow gateId recorded v project opts.Session key).Value
        // P2 (X1): a hook removed mid-run: no verdict is taken until it is back.
        | _, Some _, Some _ when recorded.IsNone && lock |> Option.exists (fun l -> l.Attest = RunGuard.attestHook) && (hooksRefusal project "claude").IsSome ->
            guardEvent sdir now "verdict_unattested" [ "engine_run_id", runId; "gate", gateId; "reason", "hooks missing" ]
            let why = (hooksRefusal project "claude").Value
            refused $"gate '{key}': {why}"
        | _, Some v, Some input ->
            // D4: on a run pinned `attest: hook` the verdict must be the human's own answer, recorded by the
            // prompt-submit hook after this gate's card was issued; it is consumed by the ledger entry below.
            let attestCheck : Result<string, string> =
                let answers () = RunGuard.readAnswers project opts.Session runId
                match verdictSource lock recorded answers gateId v with
                | Ok source -> Ok source
                | Error found ->
                    let seen = match found with Some a -> a.Verdict | None -> "none"
                    guardEvent sdir now "verdict_unattested" [ "engine_run_id", runId; "gate", gateId; "verdict", v; "human_answer", seen ]
                    Error(unattestedMessage gateId g.Options v found)
            match attestCheck with
            | Error msg -> refused msg
            | Ok source ->
            let ledgerWritten =
                match lock with
                | Some l when recorded.IsNone ->
                    let entry: RunGuard.LedgerEntry = { Gate = gateId; Verdict = v; At = Runs.utcStamp now; Source = source }
                    RunGuard.write project { l with Ledger = l.Ledger @ [ entry ]; OpenGates = l.OpenGates |> List.filter (fun og -> og.Gate <> gateId) }
                | _ -> Ok()
            match ledgerWritten with
            | Error e -> refused $"gate '{key}': the verdict could not be recorded in the gate ledger ({e}); nothing was passed to the engine"
            | Ok() ->
            // Spec 018 FR-001: one decision record per human gate answer, beside the ledger entry. A failed write never
            // blocks the gate (the ledger holds the verdict); it is a guard event.
            if recorded.IsNone then
                let lane = match lock with Some l -> l.WorkflowId | None -> defaultArg (jstr card "workflow_id") ""
                match GateCapture.recordVerdict project now opts.Session lane gateId key runId v source (ownerGateOfGateStep lockedWorkflow gateId) (g.VerdictFile = Some "prior_work") with
                | Ok _ -> ()
                | Error e -> guardEvent sdir now "gate_decision_record_failed" [ "engine_run_id", runId; "gate", gateId; "reason", e ]
            match (if run.State = Closed then Ok(run, []) else Runs.close now "done" [] [] (Some v) run) with
            | Error e -> refused e
            | Ok(closed, events) ->
                Runs.writeRun sdir closed
                Runs.appendEvents sdir events
                match resumeWith project sdir runId (gateResumeArgv runId input v) |> Result.bind (fun () -> readEngineState project runId) with
                | Error e -> refused e
                | Ok after ->
                    let gateId = defaultArg (jstr card "step_id") key
                    Runs.appendEvents
                        sdir
                        ([ engineResumed now after (pendingCards after (readCards sdir)).Length ]
                         @ (gateRejectedEvent (Runs.utcStamp now) key gateId v after.Status |> Option.toList))
                    recordAbort sdir now after (Some key)
                    recordAbandonedOnAbort project opts.Session now after
                    syncTwin runId after
                    match completionRefusal after with
                    | Some msg -> refused msg
                    | None -> Ok(result closed [] true after (lineFor NoRefusal after))
    | None ->
    if opts.Verdict.IsSome then refused $"--verdict is only for gate keys; '{key}' is an agent card"
    else
    match workspaceMismatch card (Workspace.currentId project) with
    | Some msg -> refused msg
    | None ->
    match run.State with
    | Closed -> Ok(result run [] false engine (lineFor NoRefusal engine)) // idempotent: no write, no event
    | Dispatched
    | Stale ->
        let handoffPath = Runs.handoffPath sdir key
        match ledgerRefusal run.StepId with
        | Some msg -> refused msg
        | None ->
        if not (File.Exists(handoffPath)) then
            refused $"no handoff yet for '{key}' ({rel project handoffPath}); dispatch the card and wait for the agent"
        else
        let raw = File.ReadAllText(handoffPath)
        let parsed = try (match JsonNode.Parse(raw) with :? JsonObject as o -> Some o | _ -> None) with _ -> None
        let budgets = laneBudgets project engine.WorkflowId |> Option.orElse (laneBudgets project (defaultArg session.Twin.WorkflowId ""))
        let handoffLimit = budgets |> Option.bind (fun b -> b.HandoffTokens) |> Option.defaultValue Budget.defaultHandoffTokens
        // T042 (FR-095): changed files since the dispatch baseline; any git problem skips the check.
        let declaredRaw = jstrList card "declared_files"
        // D3 (Q5): a lane that delivers no code is checked with an implicit declared set (specs/ and the session folder).
        let laneIsCode = deliversCode project session.ConfirmedLane engine.WorkflowId
        let changed, untracked, skipReason =
            if declaredRaw.IsEmpty && laneIsCode && not (cardNeedsDiff card) then [], Set.empty, Some "no declared_files on the card"
            else
                match Timing.time "done.gitChanged" (fun () -> gitChanged project (match run.Extra["dispatch_baseline"] with :? JsonObject as b -> Some b | _ -> None)) with
                | Ok(files, untr) -> files, untr, None
                | Error reason -> [], Set.empty, Some reason
        // U5/P1: host volatile files (`.claude/settings.local.json`, …) and files whose content is what the tool itself
        // last wrote are not the step's; paths in the P1 protected roots are judged by the fingerprint check below.
        let journal = Protected.readJournal project
        let byTool (p: string) =
            match Map.tryFind (Protected.key p) journal.Last with
            | Some(st, _) -> st = Protected.stateOf (Path.Combine(project, p))
            | None -> false
        let changed = changed |> List.filter (fun p -> not (Protected.isVolatile p) && not (Protected.inRoots p) && not (byTool p))
        let nonCodeReasons =
            if laneIsCode || skipReason.IsSome then []
            else
                [ for p in changed do
                      if not (nonCodeAllowed opts.Session p) then
                          yield $"non_code_lane_changed_file: {HandoffRules.oneLine p} ({nonCodeAllowedText})" ]
        let markDirs = HandoffRules.markDirectories (fun p -> Directory.Exists(Path.Combine(project, p)))
        let declared = if skipReason.IsSome then [] else markDirs declaredRaw
        // T094: paths of a parallel sibling in the same fan-out batch are not this card's (FR-094/FR-095).
        let changed =
            if declared.IsEmpty then changed
            else
                let wf = persistedWorkflow project runId
                let batchOfCard (c: JsonObject) (k: string) = batchOf (stepAddress wf (defaultArg (jstr c "step_id") k))
                match batchOfCard card key with
                | None -> changed
                | Some b ->
                    let siblings =
                        readCards sdir
                        |> List.filter (fun cf -> cf.Key <> key && batchOfCard cf.Card cf.Key = Some b)
                        |> List.map (fun cf -> markDirs (cardDeclaredFiles cf.Card))
                    excuseSiblings declared siblings changed
        // Q6/Q11: every changed or new path of the step (a parallel sibling's own paths excused), whatever its declared set.
        let pathReasons = if skipReason.IsSome then [] else changedPathReasons project changed
        // U4: files a tool generates (manifest `orchestration.generated_files`) are never out of the declared set; a
        // path that holds one of this card's declared entries (a submodule, U7; a link, reported below) is the card's.
        let generated = generatedFiles manifest
        let changedForSet =
            changed
            |> List.filter (fun p -> not (generated |> List.exists (fun g -> HandoffRules.declaredMatch g p)))
            |> List.filter (fun p -> not (declared |> List.exists (fun e -> holdsEntry p e)))
        // P1: the protected-area fingerprint of the card's dispatch against now, for every role and lane.
        let siblingsOut =
            let runs, _ = Runs.listRuns sdir
            runs
            |> List.filter (fun r -> r.Key <> key && (r.State = Dispatched || r.State = Stale) && r.Isolation <> "human")
            |> List.map (fun r -> r.Key)
        // G1: the state this check verified becomes the session baseline when the handoff is accepted.
        let protectedReasons, verifiedPrint =
            Timing.time "done.protectedCheck" (fun () ->
            match Map.tryFind key (Protected.readPrints project opts.Session runId) with
            | None -> [ Protected.unverifiedText ], None
            | Some print ->
                let guardedNow = Protected.guardedRuns project
                let nowEntries = Protected.walk project guardedNow
                let since = RunGuard.parseTime print.TakenAt |> Option.defaultValue DateTime.MinValue
                let atWorkHere = Protected.sessionsAtWork project opts.Session
                let atWork = Set.union atWorkHere (Protected.sessionsActiveSince journal opts.Session since)
                let reasons =
                    Protected.violations opts.Session print nowEntries atWork guardedNow journal (fun p -> Protected.stateOf (Path.Combine(project, p)))
                    |> List.map (fun (p, what) -> Protected.reasonText p what siblingsOut)
                let verified: Protected.CardPrint =
                    { TakenAt = now.ToUniversalTime().ToString("o"); AtWork = atWorkHere |> Set.toList; Guarded = guardedNow |> Set.toList; Entries = nowEntries; Ms = 0L; RootsV = Protected.rootsVersion }
                reasons, Some verified)
        // Spec 019: gitleaks over what the step changed and its own session files. A missing or failing scanner refuses
        // without counting an attempt (the agent cannot fix it); a finding is a refusal like any other (attempt + 1).
        let artifactsOfHandoff = parsed |> Option.map (fun o -> jstrList o "artifacts") |> Option.defaultValue []
        let secretOutcome =
            Timing.time "done.secretScan" (fun () -> secretScanWith Secrets.realRunner (Secrets.gitleaksExe ()) project sdir key run artifactsOfHandoff)
        let scanProblem =
            match secretOutcome with
            | Secrets.ScannerMissing -> Some("gitleaks is not on PATH", Secrets.unavailableText)
            | Secrets.ScanFailed why -> Some(why, Secrets.failedText why)
            | _ -> None
        match scanProblem with
        | Some(why, msg) ->
            let p = JsonObject()
            p["key"] <- JsonValue.Create(key)
            p["reason"] <- JsonValue.Create(why)
            Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = "secret_scan_failed"; Agent = None; Payload = p } ]
            refused (String.Join("\n", msg :: Secrets.allowlistReason project))
        | None ->
        let secretReasons, secretEvents =
            match secretOutcome with
            | Secrets.Findings fs ->
                Secrets.findingReasons fs @ Secrets.allowlistReason project,
                [ { At = Runs.utcStamp now; Type = "secret_detected"; Agent = None; Payload = Secrets.findingsPayload key fs } ]
            | _ -> [], []
        // T075 (FR-036): module names known to the dispatched agent's own index; no index = no check.
        let knownModules =
            jstr card "agent"
            |> Option.filter (fun a -> insideAgentFolder a (ModuleIndex.indexPath a))
            |> Option.bind (fun a ->
                let p = Path.Combine(project, ModuleIndex.indexPath a)
                if File.Exists(p) then Some(ModuleIndex.moduleNames (File.ReadAllText(p))) else None)
        // D7: an agent the lock gives modules must have its index; without it any module name would pass.
        match jstr card "agent" |> Option.bind (fun a -> missingIndexRefusal a (Placement.readLock (Placement.lockPath project)).Entries knownModules.IsSome) with
        | Some msg -> refused msg
        | None ->
        let info: HandoffRules.CardInfo =
            { TaskId = jstr card "task_id"
              RequiredOutputs = jstrList card "required_outputs"
              DeclaredFiles = declared
              Modules = jstrList card "modules"
              KnownModules = knownModules
              DeliversCode = deliversCode project session.ConfirmedLane engine.WorkflowId }
        let exists (p: string) = File.Exists(Path.Combine(project, p)) || Directory.Exists(Path.Combine(project, p))
        // R4: artifacts, parallel_tasks files and the declared set are also resolved through the file system.
        let verdict =
            // Spec 016 FR-018: the hits shown on the requirements card; each needs an item in outputs.prior_work.
            let shownPaths = MemoryPrior.shownOnCard card |> Option.map (List.map (fun (s: MemoryPrior.Shown) -> s.Path))
            let v = HandoffRules.checkWithPrior shownPaths (declaredEscapes project) raw info exists handoffLimit changedForSet
            let hint (r: string) =
                if r.StartsWith("file_outside_declared_set: ", StringComparison.Ordinal)
                   && (HandoffRules.protectedAreaOf (r.Substring("file_outside_declared_set: ".Length))).IsNone then
                    let p = r.Substring("file_outside_declared_set: ".Length)
                    let sub = if isSubmodule project p then $"; {p} is a git submodule: declare its path ({p}/) to change files in it" else ""
                    $"{r} (not in the card's declared files{sub}; a file a tool generates belongs in orchestration.generated_files of pipeline.manifest.json; if the human changed this file, a retry is theirs to run in a terminal: reins step next {opts.Session} --retry {key})"
                else r
            let isOwner = jstr card "role" = Some Roles.ownerRole
            let ownerHint (r: string) =
                if isOwner && r.StartsWith("file_outside_declared_set: ", StringComparison.Ordinal) then
                    r + " (the feature owner is read-only: it writes nothing but dossier.md; a change it wants is a finding for the human)"
                else r
            { v with Reasons = v.Reasons |> List.map (hint >> ownerHint) }
        // T044 (FR-070): only for a card with work_kind.
        let usageReasons, usageVerified =
            match jstr card "work_kind" with
            | None -> [], None
            | Some kind ->
                let logPath = Path.Combine(Runs.runDir sdir key, "usage.jsonl")
                let log = if File.Exists(logPath) then Some(parseUsage (File.ReadAllText(logPath))) else None
                let foundBy =
                    parsed
                    |> Option.bind Evidence.blockOf
                    |> Option.bind (fun e -> jobj e "blast_radius")
                    |> Option.bind (fun b -> jstr b "found_by")
                let rs, v = usageCheck kind run.Degraded log foundBy
                rs, Some v
        let resultField = parsed |> Option.bind (fun o -> jstr o "result")
        // Spec 014 E2 (FR-052, FR-053, FR-055): evidence of a done implement or diagnose run. A `fix` task needs a complete
        // block; any block that cites file:line or a symbol is checked. Refusals count as attempts, so the cap sends
        // the run to the human with the refused evidence (the handoff and handoff.rejected.N.json stay in the run folder).
        let isDiagnose = cardIsDiagnose card
        let evidenceOutcome = evidenceOutcomeOf project card parsed resultField
        // A diagnose run changes no tracked source (FR-051); untracked files (its own notes) and the session folder are allowed.
        // T123: the same filtered set as the declared-files check (`changed`: host volatile files, files the tool itself wrote,
        // protected roots and a parallel sibling's paths are not this run's; files a tool generates are not either).
        let ownChanged = changed |> List.filter (fun p -> not (generated |> List.exists (fun g -> HandoffRules.declaredMatch g p)))
        let diagnoseReasons =
            if isDiagnose && resultField = Some "done" && skipReason.IsNone then diagnoseReasonsOf ownChanged untracked
            else []
        // T122 (FR-053): the shallow-fix signals of the diff of a `fix` implement run; each needs a justification.
        let shallow =
            if resultField = Some "done" && not isDiagnose && jstr card "role" = Some "implement" && jstr card "work_kind" = Some "fix" && skipReason.IsNone then
                shallowOutcomeOf project (match run.Extra["dispatch_baseline"] with :? JsonObject as b -> Some b | _ -> None) ownChanged untracked
                    (parsed |> Option.bind Evidence.blockOf)
            else ShallowFix.noOutcome
        // R4: when the FR-095 diff is skipped (no git), the declared set is still resolved through the file system.
        let linkReasons =
            if not declared.IsEmpty then []
            else
                [ for d in declaredRaw do
                      if declaredEscapes project d then
                          yield $"""declared_file_outside_project: {HandoffRules.oneLine d} ({HandoffRules.fileProblemText "link"})""" ]
        // Spec 016 FR-003/FR-004: every `memory[]` item passes the Entry table rules and the secret scan before the handoff
        // is accepted; an invalid item refuses the handoff and nothing is written.
        let memProvenance: MemoryCapture.Provenance =
            { Session = opts.Session
              Run = key
              Commit = (match git project [ "rev-parse"; "HEAD" ] with Ok h -> Some((h.Trim().Split('\n')[0]).Trim()) | Error _ -> None) }
        let memoryReasons =
            match parsed, verdict.Reasons with
            | Some o, [] ->
                MemoryCapture.handoffProblems (now.ToString("yyyy-MM-dd")) memProvenance o |> List.map (fun m -> "invalid_memory: " + m)
            | _ -> []
        // Spec 017 FR-014, FR-015, FR-016, FR-017 (T026): an owner handoff is accepted only with a dossier the check accepts,
        // not stale, with no open unknown, and a complete assessment.
        let ownerReasons =
            if jstr card "role" = Some Roles.ownerRole && resultField = Some "done" && verdict.Reasons.IsEmpty then
                ownerHandoffReasons project opts.Session card parsed
            else []
        let independence =
            if resultField = Some "done" && verdict.Reasons.IsEmpty then independenceReasons sdir card key parsed else []
        let reasons =
            verdict.Reasons
            @ independence
            @ ownerReasons
            @ memoryReasons
            @ linkReasons
            @ nonCodeReasons
            @ pathReasons
            @ protectedReasons
            @ secretReasons
            @ usageReasons
            @ evidenceOutcome.Reasons
            @ shallow.Reasons
            @ diagnoseReasons
            @ (if parsed |> Option.exists (fun o -> o.ContainsKey("accepted")) then [ "agent_wrote_accepted: only step done stamps accepted" ] else [])
            @ (match resultField with
               | Some r when r <> "done" && verdict.Reasons.IsEmpty -> [ $"result: {r}" ]
               | _ -> [])
        let recordChecks (r: Runs.Run) =
            withExtra
                r
                [ yield "files_check", JsonValue.Create(HandoffRules.filesCheckName verdict.FilesCheck)
                  match skipReason with
                  | Some why -> yield "files_check_reason", JsonValue.Create(why)
                  | None -> ()
                  match evidenceOutcome.Basis with
                  | Some b -> yield "evidence_basis", JsonValue.Create(b)
                  | None -> ()
                  match evidenceOutcome.Note with
                  | Some n -> yield "evidence_note", JsonValue.Create(n)
                  | None -> ()
                  // T122: what the diff showed and the justifications that answered it (an accepted run has all answered).
                  if not shallow.Hits.IsEmpty then
                      let o = JsonObject()
                      o["found"] <- JsonArray(shallow.Hits |> List.map (fun h -> JsonValue.Create(h.Signal) :> JsonNode) |> List.toArray)
                      o["justified"] <-
                          JsonArray(
                              shallow.Justified
                              |> List.map (fun j ->
                                  let e = JsonObject()
                                  e["signal"] <- JsonValue.Create(j.Signal)
                                  e["reason"] <- JsonValue.Create(j.Reason)
                                  e :> JsonNode)
                              |> List.toArray
                          )
                      yield "shallow_signals", (o :> JsonNode)
                  match usageVerified with
                  | Some "true" -> yield "usage_verified", JsonValue.Create(true)
                  | Some v -> yield "usage_verified", JsonValue.Create(v)
                  | None -> () ]
        let handoffTokens = Budget.estTokens (Encoding.UTF8.GetByteCount(raw))
        let tracker = trackerOf project manifest
        if reasons.IsEmpty then
            // Accepted: stamp, close with metrics, artifact line budgets, then resume if the batch is done.
            let o = parsed.Value
            o["accepted"] <- JsonValue.Create(true)
            // T120: the tool, not the agent, lists the `fix` items of a tasks handoff; the diagnose fan-out reads this.
            match o["outputs"] with
            | :? JsonObject as outs when outs.ContainsKey "parallel_tasks" -> outs["fix_tasks"] <- Evidence.fixTasksOf outs["parallel_tasks"]
            | _ -> ()
            let artifacts = jstrList o "artifacts"
            let modulesLoaded = jstrList o "modules_loaded"
            let laneLines = budgets |> Option.map (fun b -> Map.ofList b.ArtifactLines) |> Option.defaultValue Map.empty
            let lineCounts =
                artifacts
                |> List.filter (fun a -> File.Exists(Path.Combine(project, a)))
                |> List.map (fun a -> a, File.ReadAllLines(Path.Combine(project, a)).Length)
            let warnings =
                lineCounts
                |> List.choose (fun (a, n) ->
                    let kind = artifactKind a
                    match Budget.artifactLineLimit laneLines kind with
                    | Some limit when n > limit ->
                        let p = JsonObject()
                        p["key"] <- JsonValue.Create(key)
                        p["budget"] <- JsonValue.Create($"artifact_lines.{kind}")
                        p["artifact"] <- JsonValue.Create(a)
                        p["actual"] <- JsonValue.Create(n)
                        p["limit"] <- JsonValue.Create(limit)
                        p["pct"] <- JsonValue.Create(Budget.percent n limit)
                        Some { At = Runs.utcStamp now; Type = "budget_warning"; Agent = None; Payload = p }
                    | _ -> None)
            match Runs.close now "done" artifacts modulesLoaded None run with
            | Error e -> refused e
            | Ok(closed, events) ->
                let metrics =
                    match closed.Extra["metrics"] with
                    | :? JsonObject as m -> m.DeepClone().AsObject()
                    | _ -> JsonObject()
                metrics["handoff_est_tokens"] <- JsonValue.Create(handoffTokens)
                let al = JsonObject()
                for (a, n) in lineCounts do al[a] <- JsonValue.Create(n)
                metrics["artifact_lines"] <- al
                metrics["host_tokens"] <- null
                metrics["budget_status"] <- JsonValue.Create(Budget.statusName (Budget.status handoffTokens handoffLimit))
                let checkedRun = withExtra (recordChecks closed) [ "metrics", metrics ]
                // T045: tracker status must match the result; a mismatch is recorded, never a failure.
                let mirrored, mirrorEvents = Runs.mirrorTracker tracker project now (Some "done") checkedRun
                writeHandoff handoffPath o
                let mutable assessmentEvents: Journal.JournalEvent list = []
                // Spec 017 FR-024 (T026): the accepted assessment is stored per gate with the run records, by the tool.
                match jstr card "owner_gate", jobj o "outputs" |> Option.bind (fun x -> x["assessment"] |> Option.ofObj), Dossier.featureDirOf project with
                | Some gate, Some assessment, Ok dir when jstr card "role" = Some Roles.ownerRole ->
                    Owner.storeAssessment project opts.Session gate key dir assessment now |> ignore
                    // Spec 017 FR-021 (T035): the metrics of the run report read this event, not the assessment files.
                    assessmentEvents <- [ Owner.assessmentStoredEvent project dir gate key assessment now ]
                | _ -> ()
                Runs.writeRun sdir mirrored
                Runs.appendEvents sdir (events @ warnings @ mirrorEvents @ assessmentEvents)
                // Spec 016 FR-003, T021: only an accepted handoff writes entries (idempotent by run key and item index) and is indexed once.
                let memoryLine =
                    let cap =
                        manifestText manifest "memory.session_cap"
                        |> Option.bind (fun t -> match Int32.TryParse t with | true, n when n > 0 -> Some n | _ -> None)
                        |> Option.defaultValue MemoryCapture.defaultCap
                    MemoryCapture.acceptRun project (now.ToString("yyyy-MM-dd")) cap memProvenance o
                Protected.dropPrint project opts.Session runId key
                match lock, verifiedPrint with
                | Some _, Some vp -> Protected.writeBaseline project opts.Session vp |> ignore
                | _ -> ()
                match resumeIfBatchDone project sdir runId now with
                | Error e -> refused e
                | Ok(resumed, after) ->
                    syncTwin runId after
                    match completionRefusal after with
                    | Some msg -> refused msg
                    | None -> Ok(result mirrored [] resumed after (memoryLine + lineFor NoRefusal after))
        else
            // T043: Escalation.decide through Runs.refuse — a step starting at simple escalates to strong
            // after escalate_after refusals and stops for the human after strong_attempts more; a step
            // starting at strong keeps retry_cap.
            let escalateAfter, strongAttempts = escalationLimits project
            match Runs.refuse now escalateAfter strongAttempts reasons run with
            | Error e -> refused e
            | Ok(r, events) ->
                let r = recordChecks r
                let budgetEvents =
                    if reasons |> List.exists (fun x -> x.StartsWith("over_handoff_tokens")) then
                        let p = JsonObject()
                        p["key"] <- JsonValue.Create(key)
                        p["budget"] <- JsonValue.Create("handoff_tokens")
                        p["actual"] <- JsonValue.Create(handoffTokens)
                        p["limit"] <- JsonValue.Create(handoffLimit)
                        p["action"] <- JsonValue.Create("handoff_refused")
                        [ { At = Runs.utcStamp now; Type = "budget_exceeded"; Agent = None; Payload = p } ]
                    else
                        []
                let r, mirrorEvents =
                    if r.State = Failed then
                        // Cap reached or human stop: stamp accepted and force result failed; the engine then fails.
                        let o = defaultArg parsed (JsonObject())
                        o["result"] <- JsonValue.Create("failed")
                        o["accepted"] <- JsonValue.Create(true)
                        writeHandoff handoffPath o
                        Runs.mirrorTracker tracker project now (Some "failed") r
                    else
                        let dir = Runs.runDir sdir key
                        let n = nextFree dir "handoff.rejected" run.Attempt
                        PathSafety.SafeFile.Move(handoffPath, Path.Combine(dir, $"handoff.rejected.{n}.json"))
                        r, []
                // FR-096 (T094): a failed test run after a fan-out batch is the batch's failure, not one task's.
                let batch = runBatch run
                let events, batchEvents =
                    if resultField = Some "failed" && not batch.IsEmpty then
                        let tagged =
                            events
                            |> List.map (fun e ->
                                if payloadKey e = Some key then
                                    let p = e.Payload.DeepClone().AsObject()
                                    p["batch"] <- strArray batch
                                    { e with Payload = p }
                                else e)
                        tagged, [ batchFailedEvent (Runs.utcStamp now) key run.Attempt batch ]
                    else
                        events, []
                Runs.writeRun sdir r
                Runs.appendEvents sdir (secretEvents @ events @ budgetEvents @ batchEvents @ mirrorEvents)
                let resumedAfter =
                    if r.State = Failed then resumeIfBatchDone project sdir runId now else Ok(false, engine)
                let refusal =
                    if r.StoppedForHuman then HumanStop reasons
                    elif r.State = Failed && reasons |> List.exists Evidence.isEvidenceReason then CapReached reasons
                    elif r.State = Rejected then Reissue(r.Attempt + 1, tierName r.Tier, r.Tier <> run.Tier)
                    else NoRefusal
                match resumedAfter with
                | Error e -> refused e
                | Ok(resumed, after) ->
                    syncTwin runId after
                    match completionRefusal after with
                    | Some msg -> refused msg
                    | None -> Ok(result r reasons resumed after (lineFor refusal after))
    | other ->
        refused $"run '{key}' is {stateName other}; only a dispatched or stale run takes a handoff (run: reins step next {opts.Session})"

// ---------------------------------------------------------------------------
// `step override` (T039)
// ---------------------------------------------------------------------------

/// Record a one-run override of a failed tool. The next card whose gate it unblocks uses it up and gets a
/// `check_overridden {key, tool, reason}` event.
let addOverride (project: string) (session: string) (tool: string) (reason: string) (now: DateTime) : Result<string, Refusal> =
    let sdir = Runs.sessionDir project session
    let catalog = try PipelineHome.resolveTargetHome project with _ -> project
    let reqs = Tools.load catalog (Lanes.manifestPacks project) project
    if String.IsNullOrWhiteSpace(reason) then
        refused "step override needs --reason TEXT"
    elif not (reqs.Tools |> List.exists (fun t -> t.Id = tool)) then
        let ids = String.Join(", ", reqs.Tools |> List.map (fun t -> t.Id))
        refused $"unknown tool '{tool}' (tools: {ids})"
    else
        let pending = readOverrides sdir |> List.filter (fun (t, _) -> t <> tool)
        writeOverrides sdir now (pending @ [ tool, reason ])
        Ok $"override: {tool} is accepted for the next run that needs it (reason: {reason})\nnext: run reins step next {session}"

/// `runs --report` (D1/D2): what the tool's own record says about the session's engine run. Empty = every gate the
/// engine passed has the human's verdict in the ledger and the run copy matches the lock (or a legacy run). Never throws.
let ledgerFindings (project: string) (sdir: string) : string list =
    try
        let session = readSession sdir
        match session.Twin.RunId with
        | None -> []
        | Some runId ->
            match readEngineState project runId, RunGuard.read project (sessionNameOf sdir) runId with
            | Error e, _ -> [ e ]
            | _, Error e -> [ e ]
            | Ok engine, Ok None ->
                match persistedWorkflow project runId with
                | Some wf when isLegacy wf ->
                    if RunGuard.legacyAllowed (RunGuard.readMarker project) runId (Some engine.CreatedAt |> Option.filter (fun c -> c <> "")) then []
                    else [ $"run {runId} has no run lock and was not started by reins (it is not one of the runs that existed when this project was updated to agent steps): no gate of it is the human's" ]
                | _ -> [ $"run {runId} has agent steps but no run lock in the per-user state: no gate of it is proven to be the human's" ]
            | Ok engine, Ok(Some l) ->
                let copy = runCopyPath project runId
                if l.Status <> "locked" then [ $"""run {runId} was refused at start: {defaultArg l.Reason "-"}""" ]
                elif RunGuard.fileHash copy <> Some l.Hash then [ $"run {runId}: the engine's run copy {rel project copy} is missing or changed since the run started" ]
                else
                    match persistedWorkflow project runId with
                    | None -> [ $"run {runId}: the run copy does not parse" ]
                    | Some wf ->
                        let unrecorded =
                            engine.Steps
                            |> Map.toList
                            |> List.filter (fun (id, s) -> s.Type = "gate" && s.Status = "completed" && (RunGuard.verdictOf l id).IsNone)
                            |> List.map (fun (id, _) -> $"gate '{id}' was passed by the engine with no human verdict in the tool's gate ledger")
                        let missing =
                            if engine.Status = "completed" then
                                let refs, _ = RunGuard.requiredBefore wf None
                                let cond (i: string) = engine.Steps |> Map.tryFind i |> Option.bind (fun s -> s.ConditionResult)
                                RunGuard.missingGates refs cond (fun g -> engine.Steps.ContainsKey g) l.Ledger
                                |> List.map (fun g -> $"run {runId} is completed in the engine but required gate '{g}' has no human verdict in the tool's gate ledger: not a valid completion")
                            else []
                        (unrecorded @ missing) |> List.distinct
    with ex -> [ $"gate ledger not readable: {ex.Message}" ]

/// P2 (X3, `runs --report`): the session's current engine run is a legacy run (no lock, legacy steps, allowed by the
/// cut-off): its gates are not attested and not in any ledger. Never throws.
let ledgerIsLegacy (project: string) (sdir: string) : string option =
    try
        match (readSession sdir).Twin.RunId with
        | Some runId ->
            match RunGuard.read project (sessionNameOf sdir) runId, persistedWorkflow project runId with
            | Ok None, Some wf when isLegacy wf -> Some runId
            | _ -> None
        | None -> None
    with _ -> None

/// D4 (`runs --report`): the ledger of the session's current engine run as (gate, verdict, source). Never throws.
let ledgerEntries (project: string) (sdir: string) : (string * string * string) list =
    try
        match (readSession sdir).Twin.RunId with
        | Some runId ->
            match RunGuard.read project (sessionNameOf sdir) runId with
            | Ok(Some l) -> l.Ledger |> List.map (fun e -> e.Gate, e.Verdict, (if e.Source = "" then "step done" else e.Source))
            | _ -> []
        | None -> []
    with _ -> []

/// D4 (`hook prompt-submit`, the human's own message): the open gates of the project's runs pinned `attest: hook`
/// (each open session's current engine run), the answer the prompt gives recorded in the per-user state, and the lines
/// the hook adds to its card. Never throws (an internal error gives no line).
let promptGates (project: string) (prompt: string) (chat: string option) (now: DateTime) : string list =
    try
        let targets =
            [ for sdir in Workspace.openSessions project do
                  let session = sessionNameOf sdir
                  match (readSession sdir).Twin.RunId with
                  | Some runId ->
                      match RunGuard.read project session runId with
                      | Ok(Some l) when l.Status = "locked" && l.Attest = RunGuard.attestHook ->
                          let answers = RunGuard.readAnswers project session runId
                          for og in RunGuard.openGatesOf l do
                              yield ({ Session = session; RunId = runId; Open = og; Words = l.GateWords; Pending = RunGuard.latestAnswer l answers og.Gate }: RunGuard.OpenTarget)
                      | _ -> ()
                  | None -> () ]
        let outcome = RunGuard.decidePrompt targets chat now prompt
        // Answers and withdrawals are written before the card shows them.
        let at = now.ToUniversalTime().ToString("o")
        let write (t: RunGuard.OpenTarget) (verdict: string) =
            let a: RunGuard.Attestation =
                { RunId = t.RunId; Gate = t.Open.Gate; Verdict = verdict; At = at; PromptHash = RunGuard.promptHash prompt; Chat = chat }
            RunGuard.appendAnswer project t.Session a
        let errors =
            [ for (t, v) in outcome.Records do
                  match write t v with
                  | Ok() -> ()
                  | Error e -> yield $"reins: your answer could not be recorded ({e})"
              for (t, _) in outcome.Withdrawals do
                  match write t "" with
                  | Ok() -> ()
                  | Error e -> yield $"reins: your earlier answer could not be withdrawn ({e}); answer again with just one option" ]
        if errors.IsEmpty then outcome.Lines else errors
    with _ -> []

/// E10: the execution-order key (`stepOrderKey`) of every run of a session, read from the persisted workflow of each
/// run's engine run (`_code_agent/<s>` sits two levels under the project). Never throws.
let runOrder (sessionDir: string) : Map<string, int list> =
    try
        let project = Path.GetDirectoryName(Path.GetDirectoryName(sessionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) |> string) |> string
        let runs, _ = Runs.listRuns sessionDir
        let cache = Collections.Generic.Dictionary<string, YamlMappingNode option>()
        let workflowOf (id: string) =
            match cache.TryGetValue id with
            | true, w -> w
            | _ ->
                let w = persistedWorkflow project id
                cache[id] <- w
                w
        runs
        |> List.map (fun r -> r.Key, stepOrderKey (r.EngineRunId |> Option.bind workflowOf) r.StepId)
        |> Map.ofList
    with _ ->
        Map.empty

// ---------------------------------------------------------------------------
// Rendering and CLI
// ---------------------------------------------------------------------------

let private resultObject (r: NextResult) : JsonObject =
    let o = JsonObject()
    o["status"] <- JsonValue.Create(statusOf r.Outcome)
    o["engine_run_id"] <- JsonValue.Create(r.EngineRunId)
    let cards = JsonArray()
    for c in r.Cards do cards.Add(c.DeepClone())
    o["cards"] <- cards
    if not r.Held.IsEmpty then
        let held = JsonArray()
        for h in r.Held do
            let x = JsonObject()
            x["key"] <- JsonValue.Create(h.Key)
            x["task_id"] <- JsonValue.Create(h.TaskId)
            x["held"] <- JsonValue.Create(true)
            x["held_by"] <- JsonValue.Create(h.HeldBy)
            x["held_by_key"] <- JsonValue.Create(h.HeldByKey)
            x["files"] <- strArray [ fst h.Overlap; snd h.Overlap ]
            held.Add(x)
        o["held"] <- held
    match r.Outcome with
    | EngineAborted err
    | EngineFailed(_, err) -> o["error"] <- JsonValue.Create(err)
    | PausedWithoutCard step -> o["paused_at"] <- JsonValue.Create(step)
    | _ -> ()
    o

let private emit (asJson: bool) (o: JsonObject) (tail: string list) (jsonTail: (string * string) list) : string =
    if asJson then
        for (k, v) in jsonTail do o[k] <- JsonValue.Create(v)
        lf (o.ToJsonString(indented)) + "\n"
    else
        let toon = (lf (ToonEncode.encodeJsonString (o.ToJsonString(compact)))).TrimEnd()
        toon + "\n" + String.Join("\n", tail) + "\n"

/// TOON (default) or JSON. TOON ends with the `budget:` line, then the `next:` line; JSON carries both fields.
let rec render (session: string) (asJson: bool) (r: NextResult) : string = renderWith [] session asJson r

/// `render` with WARN lines (F2: a missing command file): TOON prints them before the `budget:` line, JSON carries
/// them as `warnings`.
and renderWith (warnings: string list) (session: string) (asJson: bool) (r: NextResult) : string =
    let budget = budgetLine r.Budget
    let nextText = heldSuffix (nextLineOn r.Host session r.Outcome) session r.Held
    let o = resultObject r
    if asJson && not warnings.IsEmpty then o["warnings"] <- strArray warnings
    emit asJson o (warnings @ [ budget; nextText ]) [ "budget", budget; "next", nextText ]

let renderDone (asJson: bool) (d: DoneResult) : string =
    let o = JsonObject()
    let run = JsonObject()
    run["key"] <- JsonValue.Create(d.Key)
    run["state"] <- JsonValue.Create(d.State)
    run["attempt"] <- JsonValue.Create(d.Attempt)
    o["run"] <- run
    o["reasons"] <- strArray d.Reasons
    o["resumed"] <- JsonValue.Create(d.Resumed)
    o["next_status"] <- JsonValue.Create(d.EngineStatus)
    emit asJson o [ d.Next ] [ "next", d.Next ]

// ---------------------------------------------------------------------------
// `step close` (G3, seventh fix round of D): the human ends a session (also an abandoned one)
// ---------------------------------------------------------------------------

/// The human closes a session: every open run lock of it is recorded `released` in the per-user state (the Bash guard
/// and the pre-edit state blocks go off once no lock of the project is open), its open gates and recorded answers are
/// cleared, and, when the session folder still has its `state.json`, it is marked `status: closed` with a
/// `session_closed {released}` event. Human only (the pre-bash hook blocks it from Bash while the guard is on). Works
/// without the session folder (an agent may have deleted it); never recreates it.
let closeSession (project: string) (session: string) (now: DateTime) : string =
    let released = RunGuard.openLocksOf project session
    // Spec 018 T015: a gate still open when the human closes the session is recorded as abandoned, before its answers are cleared.
    let abandoned =
        [ for r in released do
              match RunGuard.read project session r with
              | Ok(Some l) -> yield! (try GateCapture.recordAbandoned project now session l "closed" with _ -> [])
              | _ -> () ]
    for r in released do
        RunGuard.markEnded project session r RunGuard.endedReleased now |> ignore
        clearRunAnswers project session r
    let sdir = Runs.sessionDir project session
    let statePath = Path.Combine(sdir, "state.json")
    let marked =
        match tryParseObject statePath with
        | Some s ->
            s["status"] <- JsonValue.Create("closed")
            writeJson statePath s
            let p = JsonObject()
            p["released"] <- strArray released
            p["gates_abandoned"] <- JsonValue.Create(abandoned.Length)
            Runs.appendEvents sdir [ { At = Runs.utcStamp now; Type = "session_closed"; Agent = Some "human"; Payload = p } ]
            true
        | None -> false
    let runs = if released.IsEmpty then "no open run lock" else $"""released run lock(s): {String.Join(", ", released)}"""
    let runs = if abandoned.IsEmpty then runs else runs + $"; {abandoned.Length} open gate(s) recorded as abandoned (reins gates decisions)"
    let state = if marked then $"{rel project statePath} status: closed" else "no state.json to mark (the session folder is gone or unreadable)"
    let left = RunGuard.openLocks project
    let guard =
        if left.IsEmpty then "the reins Bash guard of this project is off"
        else $"""other sessions still hold open run locks ({String.Join(", ", left |> List.map fst |> List.distinct)}), so the Bash guard stays on"""
    $"OK session {session} closed: {runs}; {state}; {guard}\n"

let private usage =
    "usage: reins step next <session> [--spec TEXT] [--retry KEY] [--accept-protected] [--fresh] [--target DIR] [--json] | "
    + "step done <session> <key> [--verdict V] [--target DIR] [--json] | step override <session> <tool> --reason TEXT [--target DIR] | "
    + "step close <session> [--target DIR]"

let private validSession = Regex("^[A-Za-z0-9_][A-Za-z0-9_.-]*$")

/// Print a refusal: the reason on stderr and the `next:` line on stdout.
let private refuse (code: int) (msg: string) : int =
    eprintfn "ERROR %s" msg
    printfn "next: stop and ask the human: %s" msg
    code

type private Parsed =
    { Positional: string list
      Values: Map<string, string>
      Flags: Set<string> }

let private parseArgs (valueFlags: string list) (boolFlags: string list) (xs: string list) : Result<Parsed, string> =
    let rec go (xs: string list) (acc: Parsed) =
        match xs with
        | [] -> Ok { acc with Positional = List.rev acc.Positional }
        | f :: v :: tail when List.contains f valueFlags -> go tail { acc with Values = acc.Values.Add(f, v) }
        | f :: [] when List.contains f valueFlags -> Error $"missing value for {f}"
        | f :: tail when List.contains f boolFlags -> go tail { acc with Flags = acc.Flags.Add(f) }
        | f :: _ when f.StartsWith("--") -> Error $"unknown argument: {f}"
        | p :: tail -> go tail { acc with Positional = p :: acc.Positional }
    go xs { Positional = []; Values = Map.empty; Flags = Set.empty }

/// Exit code of `step done`: 1 when the handoff was refused (the refusal is recorded), else 0.
let doneExitCode (d: DoneResult) : int = if d.Reasons.IsEmpty then 0 else 1

/// Run `body` for a session under its lock. Exit 0 with a result, 1 when the tool refused, 2 when the lock
/// was not obtained.
let private withSession (target: string) (name: string) (body: string -> Result<string * int, Refusal>) : int =
    if not (validSession.IsMatch(name)) then
        refuse 1 $"invalid session name '{name}'"
    else
        let sdir = Runs.sessionDir target name
        if not (File.Exists(Path.Combine(sdir, "state.json"))) then
            let root = Path.Combine(target, "_code_agent")
            refuse 1 $"no session '{name}' under {root} (state.json missing)"
        else
            match Runs.withSessionLock sdir (fun () -> DateTime.UtcNow) Runs.lockWaitMs (fun () -> body sdir) with
            | Error lockMsg -> refuse 2 lockMsg
            | Ok(Error r) -> refuse 1 r.Message
            | Ok(Ok(text, code)) ->
                Console.Out.Write(text)
                code

/// `reins step next|done|override …`.
let runCli (args: string list) : int =
    try
        let targetOf (p: Parsed) =
            match p.Values.TryFind "--target" with
            | Some t -> PipelineHome.normalizePath t
            | None -> Directory.GetCurrentDirectory()
        match args with
        | "next" :: rest ->
            match parseArgs [ "--spec"; "--retry"; "--target" ] [ "--json"; "--fresh"; "--accept-protected" ] rest with
            | Error e -> refuse 1 $"{e} ({usage})"
            | Ok p ->
                match p.Positional with
                | [ name ] ->
                    let target = targetOf p
                    let opts: NextOptions =
                        { Project = target
                          Session = name
                          Spec = p.Values.TryFind "--spec"
                          Retry = p.Values.TryFind "--retry"
                          AcceptProtected = p.Flags.Contains "--accept-protected"
                          Fresh = p.Flags.Contains "--fresh" }
                    withSession target name (fun _ ->
                        Timing.time "step.next" (fun () -> next opts DateTime.UtcNow)
                        |> Result.map (fun r ->
                            let warnings =
                                commandFileWarning (fun f -> File.Exists(Path.Combine(target, f))) r.Host r.Cards |> Option.toList
                            renderWith warnings name (p.Flags.Contains "--json") r, 0))
                | _ -> refuse 1 $"step next takes one <session> ({usage})"
        | "done" :: rest ->
            match parseArgs [ "--verdict"; "--target" ] [ "--json" ] rest with
            | Error e -> refuse 1 $"{e} ({usage})"
            | Ok p ->
                match p.Positional with
                | [ name; key ] ->
                    let target = targetOf p
                    let opts: DoneOptions = { Project = target; Session = name; Key = key; Verdict = p.Values.TryFind "--verdict" }
                    withSession target name (fun _ ->
                        // A refused handoff is recorded and reported, and exits 1 (plan B Validation 3).
                        Timing.time "step.done" (fun () -> complete opts DateTime.UtcNow)
                        |> Result.map (fun d -> renderDone (p.Flags.Contains "--json") d, doneExitCode d))
                | _ -> refuse 1 $"step done takes <session> <key> ({usage})"
        | "override" :: rest ->
            match parseArgs [ "--reason"; "--target" ] [] rest with
            | Error e -> refuse 1 $"{e} ({usage})"
            | Ok p ->
                match p.Positional with
                | [ name; tool ] ->
                    let target = targetOf p
                    withSession target name (fun _ ->
                        addOverride target name tool (defaultArg (p.Values.TryFind "--reason") "") DateTime.UtcNow
                        |> Result.map (fun s -> s + "\n", 0))
                | _ -> refuse 1 $"step override takes <session> <tool> --reason TEXT ({usage})"
        | "close" :: rest ->
            match parseArgs [ "--target" ] [] rest with
            | Error e -> refuse 1 $"{e} ({usage})"
            | Ok p ->
                match p.Positional with
                | [ name ] when validSession.IsMatch name ->
                    let target = targetOf p
                    let sdir = Runs.sessionDir target name
                    if Directory.Exists sdir then
                        match Runs.withSessionLock sdir (fun () -> DateTime.UtcNow) Runs.lockWaitMs (fun () -> closeSession target name DateTime.UtcNow) with
                        | Error lockMsg -> refuse 2 lockMsg
                        | Ok text -> Console.Out.Write(text); 0
                    else
                        Console.Out.Write(closeSession target name DateTime.UtcNow)
                        0
                | [ name ] -> refuse 1 $"invalid session name '{name}'"
                | _ -> refuse 1 $"step close takes one <session> ({usage})"
        | [] -> refuse 1 $"missing subcommand ({usage})"
        | sub :: _ -> refuse 1 $"unknown step subcommand: {sub} ({usage})"
    with ex ->
        refuse 1 ex.Message
