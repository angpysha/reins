module Agentic.Tool.Report

// Run report for dynamic agent dispatch (spec 014 FR-048, contracts/run-tracking.md):
// `reins runs <session> --report` writes `_code_agent/<session>/report.md`.
//
// `render` is a pure function from run records and journal events to text. Same input gives the same
// bytes, with "\n" line ends. The report has no prose: a Mermaid flowchart (state and budget classes), a
// Mermaid xychart-beta (est. tokens per step against the budget), one table with at most one row per
// step, and a list of session-level events. Only `runCli` touches the disk.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open Agentic.Tool.RunState
open Agentic.Tool.Escalation
open Agentic.Tool.Journal
open Agentic.Tool.Runs

type ReportInput =
    { Session: string
      Runs: Run list
      Events: JournalEvent list
      /// Brief and handoff limits in est_tokens (lane budgets or the core defaults).
      BriefLimit: int
      HandoffLimit: int
      /// E10: engine execution order key per run key (Steps.runOrder); runs without one sort last, by opened time.
      StepOrder: Map<string, int list> }

// ---------------------------------------------------------------------------
// Escaping
// ---------------------------------------------------------------------------

/// Text for a quoted Mermaid label: quotes, brackets and other syntax characters become entity codes.
let mermaidLabel (s: string) : string =
    let sb = StringBuilder()
    for c in s do
        match c with
        | '#' -> sb.Append("#35;") |> ignore
        | '"' -> sb.Append("#quot;") |> ignore
        | '[' -> sb.Append("#91;") |> ignore
        | ']' -> sb.Append("#93;") |> ignore
        | '(' -> sb.Append("#40;") |> ignore
        | ')' -> sb.Append("#41;") |> ignore
        | '{' -> sb.Append("#123;") |> ignore
        | '}' -> sb.Append("#125;") |> ignore
        | '<' -> sb.Append("#lt;") |> ignore
        | '>' -> sb.Append("#gt;") |> ignore
        | '|' -> sb.Append("#124;") |> ignore
        | ';' -> sb.Append("#59;") |> ignore
        | '\\' -> sb.Append("#92;") |> ignore
        | '`' -> sb.Append("#96;") |> ignore
        | '\n' | '\r' | '\t' -> sb.Append(' ') |> ignore
        | c -> sb.Append(c) |> ignore
    sb.ToString()

/// Mermaid node id: `s<index>_<key>` with every character outside [A-Za-z0-9] replaced by `_`. The index keeps
/// ids unique when two keys sanitise to the same text.
let nodeId (index: int) (key: string) : string =
    let clean = String(key |> Seq.map (fun c -> if Char.IsAsciiLetterOrDigit(c) then c else '_') |> Seq.toArray)
    $"s{index}_{clean}"

/// Text inside the quotes of an xychart title or axis entry (no entity codes there).
let chartText (s: string) : string =
    s.Replace('"', '\'').Replace('[', '(').Replace(']', ')').Replace('\n', ' ').Replace('\r', ' ')

/// A table cell: `|` escaped, line breaks flattened, empty shown as `-`.
let tableCell (s: string) : string =
    let t = s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Trim()
    if t = "" then "-" else t

// ---------------------------------------------------------------------------
// Reading run records and events
// ---------------------------------------------------------------------------

let private nodeText (n: JsonNode | null) : string option =
    match n with
    | null -> None
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> Option.ofObj s
        | _ -> Some(v.ToJsonString())
    | other -> Some(other.ToJsonString())

let private payloadText (e: JournalEvent) (name: string) : string option = nodeText e.Payload[name]

let private payloadInt (e: JournalEvent) (name: string) : int option =
    match e.Payload[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<int>() with
        | true, n -> Some n
        | _ -> None
    | _ -> None

let private metricInt (r: Run) (name: string) : int option =
    match r.Extra["metrics"] with
    | :? JsonObject as m ->
        match m[name] with
        | :? JsonValue as v ->
            match v.TryGetValue<int>() with
            | true, n -> Some n
            | _ -> None
        | _ -> None
    | _ -> None

let private isBudgetEvent (e: JournalEvent) : bool = e.Type.StartsWith("budget_")

/// Budget events that name this run (`key` in the payload): handoff refusals, artifact line warnings.
let private keyedBudgetEvents (events: JournalEvent list) (r: Run) : JournalEvent list =
    events |> List.filter (fun e -> isBudgetEvent e && payloadText e "key" = Some r.Key)

let private briefTokens (r: Run) : int = defaultArg (metricInt r "brief_est_tokens") 0

/// Handoff size: the accepted handoff's metric, else the size of the handoff a `budget_exceeded` refused.
let private handoffTokens (events: JournalEvent list) (r: Run) : int =
    match metricInt r "handoff_est_tokens" with
    | Some n -> n
    | None ->
        keyedBudgetEvents events r
        |> List.filter (fun e -> e.Type = "budget_exceeded" && payloadText e "budget" = Some "handoff_tokens")
        |> List.choose (fun e -> payloadInt e "actual")
        |> List.fold max 0

let private rank (s: Budget.BudgetStatus) : int =
    match s with
    | Budget.Ok -> 0
    | Budget.Warn -> 1
    | Budget.Over -> 2

/// Worst budget status of a step: brief and handoff against their limits, and every keyed budget event.
let runBudget (i: ReportInput) (r: Run) : Budget.BudgetStatus =
    let fromEvents =
        keyedBudgetEvents i.Events r
        |> List.map (fun e -> if e.Type = "budget_exceeded" then Budget.Over else Budget.Warn)
    let statuses =
        [ Budget.status (briefTokens r) i.BriefLimit
          Budget.status (handoffTokens i.Events r) i.HandoffLimit ]
        @ fromEvents
    statuses |> List.fold (fun worst s -> if rank s > rank worst then s else worst) Budget.Ok

let private refusalCount (events: JournalEvent list) (r: Run) : int =
    let seen = events |> List.filter (fun e -> e.Type = "handoff_rejected" && payloadText e "key" = Some r.Key) |> List.length
    max seen r.Refusals

// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

let private stateClasses =
    [ "opened", "fill:#eeeeee,stroke:#999999,color:#000000"
      "dispatched", "fill:#cfe8ff,stroke:#2b6cb0,color:#000000"
      "rejected", "fill:#ffe2b8,stroke:#c05621,color:#000000"
      "stale", "fill:#fff3b0,stroke:#b7791f,color:#000000"
      "closed", "fill:#c6f6d5,stroke:#2f855a,color:#000000"
      "failed", "fill:#fed7d7,stroke:#c53030,color:#000000"
      "aborted", "fill:#e2e8f0,stroke:#4a5568,color:#000000" ]

let private orderRuns (order: Map<string, int list>) (runs: Run list) : Run list = inExecutionOrder order runs

/// E9: a gate row shows its verdict next to the state (`closed (reject)`).
let private stateText (r: Run) : string =
    match r.GateOutcome with
    | Some v -> $"{stateName r.State} ({v})"
    | None -> stateName r.State

let private flowchart (i: ReportInput) (runs: Run list) : string list =
    [ yield "```mermaid"
      yield "flowchart LR"
      match runs with
      | [] -> yield "    none[\"no runs\"]"
      | _ ->
          for idx in 0 .. runs.Length - 1 do
              let r = runs[idx]
              let budget = runBudget i r
              let budgetPart =
                  match budget with
                  | Budget.Ok -> ""
                  | b -> $" / budget {Budget.statusName b}"
              let line2 = $"{stateText r} / {tierName r.Tier} / attempt {r.Attempt}{budgetPart}"
              yield $"    {nodeId idx r.Key}[\"{mermaidLabel r.Key}<br/>{mermaidLabel line2}\"]:::{stateName r.State}"
          for idx in 1 .. runs.Length - 1 do
              yield $"    {nodeId (idx - 1) runs[idx - 1].Key} --> {nodeId idx runs[idx].Key}"
      for (name, style) in stateClasses do
          yield $"    classDef {name} {style}"
      yield "    classDef budgetWarn stroke:#d69e2e,stroke-width:4px"
      yield "    classDef budgetOver stroke:#e53e3e,stroke-width:4px,stroke-dasharray:4 2"
      for (status, cls) in [ Budget.Warn, "budgetWarn"; Budget.Over, "budgetOver" ] do
          let ids =
              [ for idx in 0 .. runs.Length - 1 do
                    if runBudget i runs[idx] = status then yield nodeId idx runs[idx].Key ]
          let idList = String.Join(",", ids)
          if not ids.IsEmpty then yield $"    class {idList} {cls}"
      yield "```" ]

let private roundUp (n: int) : int = ((max n 1) + 99) / 100 * 100

let private tokenChart (i: ReportInput) (runs: Run list) : string list =
    let budget = i.BriefLimit + i.HandoffLimit
    let labels, tokens =
        match runs with
        | [] -> [ "none" ], [ 0 ]
        | _ -> runs |> List.map (fun r -> r.Key), runs |> List.map (fun r -> briefTokens r + handoffTokens i.Events r)
    let quoted = labels |> List.map (fun l -> "\"" + chartText l + "\"")
    let top = roundUp (max budget (List.max tokens))
    let xs = String.Join(", ", quoted)
    let bars = String.Join(", ", tokens)
    let budgets = String.Join(", ", tokens |> List.map (fun _ -> budget))
    [ "```mermaid"
      "xychart-beta"
      "    title \"Est. tokens per step: bar = brief + handoff, line = budget\""
      $"    x-axis [{xs}]"
      $"    y-axis \"est_tokens\" 0 --> {top}"
      $"    bar [{bars}]"
      $"    line [{budgets}]"
      "```" ]

let private joined (items: string list) : string = String.Join("; ", items)

let private escalationText (r: Run) : string =
    joined
        [ for e in r.Escalations -> $"{e.From}->{e.To} after {e.Refusals} refusal(s)"
          if r.StoppedForHuman then yield "human_stop" ]

let private degradedText (r: Run) : string =
    if not r.DegradedTools.IsEmpty then String.Join(", ", r.DegradedTools)
    elif r.Degraded then "yes"
    else ""

let private extraText (r: Run) (name: string) : string =
    nodeText r.Extra[name] |> Option.defaultValue ""

let private budgetEventText (e: JournalEvent) : string =
    let parts =
        [ yield e.Type
          match payloadText e "budget" with
          | Some b -> yield b
          | None -> ()
          match payloadInt e "actual", payloadInt e "limit" with
          | Some a, Some l -> yield $"{a}/{l}"
          | _ -> ()
          match payloadInt e "pct" with
          | Some p -> yield $"{p}%%"
          | None -> ()
          match payloadText e "action" with
          | Some a -> yield a
          | None -> () ]
    String.Join(" ", parts)

/// FR-096: the task ids of the batch a test step covers (`run.json` `batch[]`), comma-joined.
let batchText (r: Run) : string =
    match r.Extra["batch"] with
    | :? JsonArray as a -> String.Join(", ", a |> Seq.choose nodeText)
    | _ -> ""

let private table (i: ReportInput) (runs: Run list) : string list =
    // The `batch` column only when some run covers a batch (T096).
    let withBatch = runs |> List.exists (fun r -> batchText r <> "")
    let header =
        [ "step"; "state"; "role"; "agent"; "tier"; "model"; "attempts"; "refusals"; "escalation"; "degraded tools"
          "overrides"; "usage_verified"; "files_check"; "budget" ]
        @ (if withBatch then [ "batch" ] else [])
    let row (r: Run) =
        [ r.Key
          stateText r
          r.Role
          r.Agent
          tierName r.Tier
          defaultArg r.Model ""
          string r.Attempt
          string (refusalCount i.Events r)
          escalationText r
          degradedText r
          joined [ for (tool, reason) in r.Overrides -> (if reason = "" then tool else $"{tool}: {reason}") ]
          extraText r "usage_verified"
          extraText r "files_check"
          joined (keyedBudgetEvents i.Events r |> List.map budgetEventText) ]
        @ (if withBatch then [ batchText r ] else [])
    let line (cells: string list) = "| " + String.Join(" | ", cells |> List.map tableCell) + " |"
    [ yield line header
      yield "|" + String.Join("|", header |> List.map (fun _ -> " --- ")) + "|"
      for r in runs do
          yield line (row r) ]

/// Session events listed under "## Events" (besides the budget events). D control flow (T094/T096): a skipped
/// `if` body, a batch card held for overlapping files, a failed batch test. E9: a rejected gate, an aborted engine
/// run, every refused handoff, and a handoff set aside because it existed before its run was opened (E8).
let sessionEventTypes =
    set [ "human_stop"; "check_overridden"; "workspace_confirmed"; "step_skipped"; "batch_serialized"; "card_not_issued"; "batch_test_failed"
          "gate_rejected"; "run_aborted"; "handoff_rejected"; "handoff_set_aside"; "host_changed"
          "gate_missing"; "run_refused"; "run_tampered"; "verdict_unattested"; "protected_changes_accepted"
          // Spec 011: the tracker could not say whether the ids of the plan exist.
          "task_ids_unchecked"
          // Spec 023 FR-007: the session of a card ended without a handoff, and the card went to a new one.
          "session_ended"; "session_resumed"; "way_changed"
          // Spec 021 FR-008: tasks of a repo stand before those of one it depends on.
          "repo_order_warning"
          // Spec 019 (rule ids, files and lines only; never a value).
          "secret_detected"; "secret_scan_failed"; "secret_seen" ]

let private isSessionEvent (e: JournalEvent) : bool = sessionEventTypes.Contains(e.Type) || isBudgetEvent e

/// Payload fields a secret event may show (spec 019: rule ids, files and lines only). Any other field, also one added
/// to events.jsonl by hand, is left out of the report so a value can never be printed.
let private secretFields = set [ "key"; "tool"; "rule"; "reason" ]

let private findingText (n: JsonNode | null) : string option =
    match n with
    | :? JsonObject as f ->
        let get (k: string) = nodeText f[k] |> Option.defaultValue "?"
        let commit = match nodeText f["commit"] with Some c -> $", in commit {c}" | None -> ""
        let file, line, rule = get "file", get "line", get "rule"
        Some $"{file}:{line} ({rule}{commit})"
    | _ -> None

let private eventLine (e: JournalEvent) : string =
    let isSecret = e.Type.StartsWith("secret_")
    let fields =
        [ for KeyValue(k, v) in e.Payload |> Seq.toList do
              if isSecret && k = "findings" then
                  match v with
                  | :? JsonArray as a -> yield "findings=" + String.Join("; ", a |> Seq.choose findingText)
                  | _ -> ()
              elif isSecret && not (secretFields.Contains k) then
                  ()
              else
                  match nodeText v with
                  | Some t -> yield $"{k}={t.Replace('\n', ' ').Replace('\r', ' ')}"
                  | None -> () ]
    let detail = if fields.IsEmpty then "" else " " + String.Join(" ", fields)
    $"- {e.At} `{e.Type}`{detail}"

let private eventList (events: JournalEvent list) : string list =
    match events |> List.filter isSessionEvent with
    | [] -> [ "- (none)" ]
    | es -> es |> List.map eventLine

/// Spec 016 FR-020 (T036): one line per prior-work check: the hits shown, the candidates each provider returned, and the
/// tier of the requirements run that judged them (decision: `strong`, 014 FR-088). Empty when no check ran.
let priorWorkSection (events: JournalEvent list) (runs: Runs.Run list) : string list =
    let checks = events |> List.filter (fun e -> e.Type = "prior_work_checked")
    if checks.IsEmpty then []
    else
        [ yield "## Prior-work check"
          yield ""
          for e in checks do
              let key = nodeText e.Payload["key"] |> Option.defaultValue "?"
              let shown = nodeText e.Payload["shown"] |> Option.defaultValue "0"
              let cands =
                  match e.Payload["candidates"] with
                  | :? JsonObject as o -> o |> Seq.choose (fun kv -> nodeText kv.Value |> Option.map (fun n -> $"{kv.Key}={n}")) |> Seq.toList
                  | _ -> []
              let semantic = if cands |> List.exists (fun c -> c.StartsWith "semantic=") then [] else [ "semantic=not configured" ]
              let tier =
                  match runs |> List.tryFind (fun r -> r.Key = key) with
                  | Some r -> Escalation.tierName r.Tier
                  | None -> "unknown"
              let providers = String.Join(", ", cands @ semantic)
              yield $"- `{key}`: {shown} hit(s) shown; candidates per provider: {providers}; requirements run tier: {tier}"
          yield "" ]

/// Spec 016 FR-012 (T048, Q-P13): the recall metrics of a session from its `recall_asked` events: how many recalls ran before
/// a question and how many found something, how many questions were repeated (exact id match, decided 2026-12-18), and how
/// many cited entries carried a `check` flag (a cited file changed since the entry's commit). Empty when no such event.
/// Limit: only recalls run with `--before-ask` leave an event, so a brief's memory block is not counted here.
let memorySection (events: JournalEvent list) : string list =
    let asked = events |> List.filter (fun e -> e.Type = "recall_asked")
    if asked.IsEmpty then []
    else
        let flag (e: JournalEvent) (name: string) = nodeText e.Payload[name] = Some "true"
        let count (e: JournalEvent) (name: string) = match e.Payload[name] with :? JsonArray as a -> a.Count | _ -> 0
        let hits = asked |> List.filter (fun e -> flag e "hit") |> List.length
        let repeats = asked |> List.filter (fun e -> flag e "repeat") |> List.length
        let stale = asked |> List.sumBy (fun e -> count e "stale_ids")
        [ "## Memory"
          ""
          $"- recall before asking: {asked.Length} question(s), {hits} with a hit"
          $"- repeated questions (same question id): {repeats}"
          $"- stale (`check`) entries cited: {stale}"
          "" ]

/// Spec 016 FR-033 (T049): the import metrics, from the `memory_import_totals` event the report command adds (project-wide:
/// the import has no session). Per host: transcripts and turns read; records skipped; entries proposed, accepted, rejected;
/// secret spans removed. Empty when nothing was imported.
let importSection (events: JournalEvent list) : string list =
    match events |> List.tryFind (fun e -> e.Type = "memory_import_totals") with
    | None -> []
    | Some e ->
        let n (o: JsonNode | null) = nodeText o |> Option.defaultValue "0"
        let p (k: string) = n e.Payload[k]
        [ yield "## Chat import"
          yield ""
          match e.Payload["hosts"] with
          | :? JsonObject as hs ->
              for kv in hs do
                  match kv.Value with
                  | :? JsonObject as o ->
                      let t, h, a = n o["transcripts"], n o["human"], n o["agent"]
                      yield $"- {kv.Key}: {t} transcript(s), {h} human turn(s), {a} agent turn(s)"
                  | _ -> ()
          | _ -> ()
          yield "- records skipped: " + p "skipped" + "; format mismatches: " + p "mismatches"
          yield "- entries proposed: " + p "proposed" + " (accepted " + p "accepted" + ", rejected " + p "rejected" + ", waiting " + p "pending" + ")"
          yield "- secret spans removed: " + p "spans_removed"
          yield "" ]

/// Spec 011 T039: the runs whose issue in the tracker does not match them (not found, or not closed after a finished run).
let trackerSection (runs: Runs.Run list) : string list =
    let problems = runs |> List.choose (fun r -> Runs.mirrorProblem r |> Option.map (fun (id, detail) -> r.Key, id, detail))
    // Spec 011: the issue of a failed run is neither closed nor released.
    let kept =
        runs
        |> List.choose (fun r ->
            match r.TaskId, r.Extra["tracker"] with
            | Some id, (:? System.Text.Json.Nodes.JsonObject) when r.State = RunState.Failed && r.Role = "implement" -> Some(r.Key, id)
            | _ -> None)
    if problems.IsEmpty && kept.IsEmpty then []
    else
        [ yield "## Tracker"
          yield ""
          if not problems.IsEmpty then
              yield "The issue in the tracker does not match the run:"
              yield ""
              for (key, id, detail) in problems do yield $"- `{key}`: task {id}: {detail.Replace('\n', ' ').Replace('\r', ' ')}"
              yield ""
          if not kept.IsEmpty then
              yield "The run failed, and its issue stays claimed and open:"
              yield ""
              for (key, id) in kept do yield $"- `{key}`: task {id}"
              yield "" ]

/// Spec 014 E1 (FR-060, FR-063, SC-018): per run, the code-intelligence layers it had. A run without `query` is in
/// degraded mode; a stale map slice and a fallback slice are labelled. Empty when no run recorded the layers.
let codeIntelSection (runs: Runs.Run list) : string list =
    let rows =
        runs
        |> List.choose (fun r ->
            match r.Extra["metrics"] with
            | :? JsonObject as m ->
                match m["code_intel"] with
                | :? JsonObject as ci ->
                    let query = nodeText ci["query"] |> Option.defaultValue "unknown"
                    let mapText =
                        match m["map_slice"] with
                        | :? JsonObject as ms ->
                            let provider = nodeText ms["provider"] |> Option.defaultValue "?"
                            let flags =
                                [ if nodeText ms["stale"] = Some "true" then yield "STALE"
                                  if provider = "fallback" then yield "fallback: word search, no callers"
                                  if nodeText ms["truncated"] = Some "true" then yield "truncated" ]
                            let commit = nodeText ms["map_commit"] |> Option.defaultValue "none"
                            let head = nodeText ms["head_commit"] |> Option.defaultValue "unknown"
                            let tags = if flags.IsEmpty then "" else " [" + String.Join(", ", flags) + "]"
                            $"map slice {provider}{tags} (map commit {commit}, HEAD {head})"
                        | _ -> "no map slice"
                    let mode = if query = "unavailable" then " **degraded mode**: structural claims rest on fallback search" else ""
                    let semText =
                        match ci["semantic"] with
                        | :? JsonObject as sm ->
                            let prov = nodeText sm["provider"] |> Option.defaultValue "?"
                            let state = nodeText sm["state"] |> Option.defaultValue "?"
                            let model = nodeText sm["model"] |> Option.defaultValue ""
                            let flag = if state = "fresh" then "[semantic] leads only" else $"**degraded**: {state}, no semantic leads"
                            let modelText = if model <> "" then ", model " + model else ""
                            $"; semantic {prov} ({flag}{modelText})"
                        | _ -> ""
                    let text = $"- `{r.Key}`: query {query};{mode} {mapText}{semText}"
                    Some(text.Replace(";  ", "; "))
                | _ -> None
            | _ -> None)
    if rows.IsEmpty then [] else [ yield "## Code intelligence"; yield ""; yield! rows; yield "" ]

/// Spec 014 E2 (FR-053, Validation 9): per run that handed in evidence, how its citations were checked. A basis other than
/// the fresh map is labelled, so a reader names every run whose evidence rests on fallback search or a stale map.
let evidenceSection (runs: Runs.Run list) : string list =
    let rows =
        runs
        |> List.choose (fun r ->
            match r.Extra["evidence_basis"] |> Option.ofObj |> Option.map (fun n -> n.ToString()) with
            | Some "map" -> Some $"- `{r.Key}`: evidence checked against the code map"
            | Some "map_stale" -> Some $"- `{r.Key}`: evidence checked against a STALE code map"
            | Some b ->
                let note = r.Extra["evidence_note"] |> Option.ofObj |> Option.map (fun n -> ": " + n.ToString()) |> Option.defaultValue ""
                Some $"- `{r.Key}`: evidence relies on **{b}** results (degraded){note}"
            | None -> None)
    if rows.IsEmpty then [] else [ yield "## Evidence"; yield ""; yield! rows; yield "" ]

/// Spec 017 FR-021 (T035): the five review metrics, counted from the session events.
type ReviewMetrics =
    { KnowledgeCheckRefusals: int
      UnknownsFound: int
      QuestionsAsked: int
      ScenariosNotMet: int
      HumanOverrides: int }

let private idsOf (text: string) : string list =
    text.Split([| ','; ' ' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList

/// Pure. Knowledge-check refusals: refused handoffs with an `owner_check_refused` reason. Unknowns found: distinct ids
/// open in a refusal (`open_unknown:`), in a stored assessment's dossier, or accepted as unknown. Questions asked of the
/// human: `recall_asked` events (a question asked after `recall`, 016 FR-007). Scenarios `not met`: distinct ids in
/// the latest stored assessment of each gate. Human overrides: a failed tool skipped (`check_overridden`), an unknown
/// accepted, an approve reason over a `not met`, protected changes accepted.
let reviewMetrics (events: JournalEvent list) : ReviewMetrics =
    let reasonsOf (e: JournalEvent) =
        match e.Payload["reasons"] with
        | :? JsonArray as a -> [ for n in a do match nodeText n with | Some t -> yield t | None -> () ]
        | _ -> []
    let rejected = events |> List.filter (fun e -> e.Type = "handoff_rejected")
    let refusals =
        rejected |> List.filter (fun e -> reasonsOf e |> List.exists (fun r -> r.StartsWith("owner_check_refused", StringComparison.Ordinal)))
    let openInRefusals =
        rejected
        |> List.collect reasonsOf
        |> List.collect (fun r ->
            let tag = "open_unknown:"
            let i = r.IndexOf(tag, StringComparison.Ordinal)
            if r.StartsWith("owner_check_refused", StringComparison.Ordinal) && i >= 0 then
                let rest = r.Substring(i + tag.Length)
                let cut = rest.IndexOfAny([| ';'; '(' |])
                idsOf (if cut >= 0 then rest.Substring(0, cut) else rest)
            else [])
    let stored = events |> List.filter (fun e -> e.Type = "owner_assessment_stored")
    let accepted = events |> List.filter (fun e -> e.Type = "unknown_accepted") |> List.choose (fun e -> payloadText e "id")
    let fromStored = stored |> List.collect (fun e -> payloadText e "unknowns" |> Option.map idsOf |> Option.defaultValue [])
    let unknowns = openInRefusals @ fromStored @ accepted |> List.distinct
    let latestPerGate =
        stored
        |> List.groupBy (fun e -> payloadText e "gate" |> Option.defaultValue "")
        |> List.map (fun (_, es) -> es |> List.sortWith (fun a b -> String.CompareOrdinal(a.At, b.At)) |> List.last)
    let notMet =
        latestPerGate
        |> List.collect (fun e -> payloadText e "not_met" |> Option.map idsOf |> Option.defaultValue [] |> List.map (fun id -> (payloadText e "gate" |> Option.defaultValue "") + "/" + id))
        |> List.distinct
    let overrides =
        events |> List.filter (fun e -> List.contains e.Type [ "check_overridden"; "unknown_accepted"; "approve_reason_recorded"; "protected_changes_accepted" ])
    { KnowledgeCheckRefusals = refusals.Length
      UnknownsFound = unknowns.Length
      QuestionsAsked = events |> List.filter (fun e -> e.Type = "recall_asked") |> List.length
      ScenariosNotMet = notMet.Length
      HumanOverrides = overrides.Length }

/// "## Review metrics": shown only when at least one count is above zero.
let reviewMetricsSection (events: JournalEvent list) : string list =
    let m = reviewMetrics events
    if m.KnowledgeCheckRefusals + m.UnknownsFound + m.QuestionsAsked + m.ScenariosNotMet + m.HumanOverrides = 0 then []
    else
        [ "## Review metrics"
          ""
          $"- Knowledge-check refusals: {m.KnowledgeCheckRefusals}"
          $"- Unknowns found: {m.UnknownsFound}"
          $"- Questions asked of the human: {m.QuestionsAsked}"
          $"- Scenarios not met: {m.ScenariosNotMet}"
          $"- Human overrides: {m.HumanOverrides}"
          "" ]

/// The whole report. Pure: the same input gives the same text, "\n" line ends, one trailing newline.
let render (i: ReportInput) : string =
    let runs = orderRuns i.StepOrder i.Runs
    let lines =
        [ yield $"# Run report: {i.Session}"
          yield ""
          yield "## Flow"
          yield ""
          yield! flowchart i runs
          yield ""
          yield "## Tokens"
          yield ""
          yield! tokenChart i runs
          yield ""
          yield "## Steps"
          yield ""
          yield! table i runs
          yield ""
          yield "## Events"
          yield ""
          yield! eventList i.Events
          let tracker = trackerSection runs
          if not tracker.IsEmpty then
              yield ""
              yield! tracker
          let prior = priorWorkSection i.Events runs
          if not prior.IsEmpty then
              yield ""
              yield! prior
          let mem = memorySection i.Events
          if not mem.IsEmpty then
              yield ""
              yield! mem
          let imp = importSection i.Events
          if not imp.IsEmpty then
              yield ""
              yield! imp
          let intel = codeIntelSection runs
          if not intel.IsEmpty then
              yield ""
              yield! intel
          let evid = evidenceSection runs
          if not evid.IsEmpty then
              yield ""
              yield! evid
          let metrics = reviewMetricsSection i.Events
          if not metrics.IsEmpty then
              yield ""
              yield! metrics ]
    String.Join("\n", lines) + "\n"

// ---------------------------------------------------------------------------
// CLI: reins runs <session> --report [--target DIR]
// ---------------------------------------------------------------------------

let private usage = "usage: reins runs <session> --report [--target DIR]"

/// Workflow id of the session: the twin in `state.json`, else the first card that names one.
let private workflowIdOf (session: string) : string option =
    let fromTwin =
        try
            let path = Path.Combine(session, "state.json")
            if File.Exists(path) then
                match JsonNode.Parse(File.ReadAllText(path)) with
                | :? JsonObject as o ->
                    match o["workflow"] with
                    | :? JsonObject as wf -> nodeText wf["id"]
                    | _ -> None
                | _ -> None
            else
                None
        with _ ->
            None
    let fromCard () =
        let runsDir = Path.Combine(session, "runs")
        if Directory.Exists(runsDir) then
            Directory.GetDirectories(runsDir)
            |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> Array.tryPick (fun d ->
                try
                    let card = Path.Combine(d, "card.json")
                    if File.Exists(card) then
                        match JsonNode.Parse(File.ReadAllText(card)) with
                        | :? JsonObject as o -> nodeText o["workflow_id"] |> Option.filter (fun s -> s <> "")
                        | _ -> None
                    else
                        None
                with _ ->
                    None)
        else
            None
    fromTwin |> Option.orElse (fromCard ())

/// Brief and handoff limits: the lane package's `budgets`, else the core defaults.
let private limitsFor (project: string) (session: string) : int * int =
    let budgets =
        workflowIdOf session
        |> Option.bind (fun wf ->
            let dir = Path.Combine(project, ".specify", "workflows", wf)
            Lanes.parsePackage Lanes.Project project dir (ResizeArray<string>()) |> Option.bind (fun lane -> lane.Budgets))
    let pick (f: Lanes.Budgets -> int option) (fallback: int) =
        budgets |> Option.bind f |> Option.defaultValue fallback
    pick (fun b -> b.BriefTokens) Budget.defaultBriefTokens, pick (fun b -> b.HandoffTokens) Budget.defaultHandoffTokens

let runCli (args: string list) : int =
    let mutable target = Directory.GetCurrentDirectory()
    let mutable session: string option = None
    let mutable bad: string option = None
    let rec parse (xs: string list) =
        match xs with
        | [] -> ()
        | "--json" :: _ -> bad <- Some "--report cannot be combined with --json"
        | "--target" :: v :: tail -> target <- PipelineHome.normalizePath v; parse tail
        | "--target" :: [] -> bad <- Some "missing value for --target"
        | flag :: _ when flag.StartsWith("--") -> bad <- Some $"unknown runs arg: {flag}"
        | name :: tail when session.IsNone -> session <- Some name; parse tail
        | extra :: _ -> bad <- Some $"unexpected argument: {extra}"
    parse args
    match bad, session with
    | Some msg, _ ->
        eprintfn "ERROR %s (%s)" msg usage
        2
    | None, None ->
        eprintfn "ERROR missing <session> (%s)" usage
        2
    | None, Some name ->
        try
            let dir = sessionDir target name
            if not (Directory.Exists(dir)) then
                eprintfn "ERROR no session '%s' under %s" name (Path.Combine(target, "_code_agent"))
                2
            else
                // Same observation as `runs`: a run that just became stale is persisted before it is reported.
                match board dir name DateTime.UtcNow with
                | Error msg ->
                    eprintfn "ERROR %s" msg
                    2
                | Ok(_, boardProblems) ->
                    let runs, problems = listRuns dir
                    let events, malformed = Journal.readAll (eventsPath dir)
                    let events = events @ (Memory.importTotalsEvent target |> Option.toList)
                    let briefLimit, handoffLimit = limitsFor target dir
                    let text =
                        render
                            { Session = name
                              Runs = runs
                              Events = events
                              BriefLimit = briefLimit
                              HandoffLimit = handoffLimit
                              StepOrder = Steps.runOrder dir }
                    // D1/D2: the tool's own gate ledger and run lock (per-user state), flagged in the report.
                    let ledger = Steps.ledgerFindings target dir
                    // D4: each verdict with its source (human-attested, unattested, or `step done` before D4).
                    let entries =
                        Steps.ledgerEntries target dir
                        |> List.map (fun (g, v, s) -> $"- gate `{g}`: {v} (source: {s})")
                    // P2 (X3): a legacy run has no ledger; the report never claims one for it.
                    let legacy = Steps.ledgerIsLegacy target dir
                    let text =
                        text.TrimEnd() + "\n\n## Gate ledger\n\n"
                        + (if entries.IsEmpty then "" else String.Join("\n", entries) + "\n\n")
                        + (match ledger, legacy with
                           | [], Some runId ->
                               $"Run {runId} is a legacy run (started before agent steps, no run lock): its gates are not attested and are not in the tool's gate ledger.\n"
                           | [], None -> "Every gate the engine passed has the human's verdict in the tool's gate ledger.\n"
                           | _ -> String.Join("\n", ledger |> List.map (fun l -> "- FLAG " + l)) + "\n")
                    // Spec 018 FR-001: the decision records of this session, counted per gate.
                    let text =
                        match GateRecords.reportSection target name with
                        | [] -> text
                        | sec -> text.TrimEnd() + "\n\n" + String.Join("\n", sec) + "\n"
                    for l in ledger do eprintfn "WARN %s" l
                    let path = Path.Combine(dir, "report.md")
                    let tmp = path + ".tmp"
                    PathSafety.SafeFile.WriteAllText(tmp, text.Replace("\r\n", "\n"), UTF8Encoding(false))
                    PathSafety.SafeFile.Move(tmp, path, true)
                    printfn "wrote %s (%d run(s), %d event line(s) read)" path runs.Length events.Length
                    for p in boardProblems @ problems |> List.distinct do eprintfn "WARN unreadable run record: %s" p
                    for m in malformed do eprintfn "WARN events.jsonl line %d skipped: %s" m.LineNo m.Reason
                    0
        with ex ->
            eprintfn "ERROR %s" ex.Message
            2
