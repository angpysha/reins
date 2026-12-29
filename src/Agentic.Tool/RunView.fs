module Agentic.Tool.RunView

// Read-only run snapshot for the dashboard (spec 014): `reins runs --snapshot [<session>] [--target DIR]`.
//
// One JSON document with every session of the project (or the one named): run status, the open card(s), one row per
// run record, the gates of the session's engine run with their state, the secret events (rule, file and line only;
// never a value) and whether `report.md` exists. Unlike `runs`, `runs --json` and `runs --report` it takes no session
// lock, never persists `stale` (the effective state is computed in memory) and writes nothing: not in the project,
// not in the per-user state (which it only reads, and which may be missing or read-only). Old sessions with none of
// the tracking files give a session object with status `none` and empty lists.

open System
open System.Globalization
open System.IO
open System.Text.Json.Nodes
open Agentic.Tool.RunState
open Agentic.Tool.Escalation
open Agentic.Tool.Journal

let private text (s: string) : JsonNode | null = JsonValue.Create(s)

let private optText (s: string option) : JsonNode | null =
    match s with
    | Some v -> JsonValue.Create(v)
    | None -> null

let private strOf (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> Option.ofObj s
        | _ -> None
    | _ -> None

let private intOf (o: JsonObject) (name: string) : int option =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<int>() with
        | true, n -> Some n
        | _ -> None
    | _ -> None

let private tryParseObject = Settings.tryParseObject

let private parseTime (s: string) : DateTime option =
    match DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal ||| DateTimeStyles.AssumeUniversal) with
    | true, d -> Some d
    | _ -> None

/// Event types listed as secret events. Only whitelisted payload fields are copied (`secretEventRows`).
let secretEventTypes = set [ "secret_seen"; "secret_detected"; "secret_scan_failed" ]

/// Secret events as flat rows: `secret_detected` gives one row per finding. Only at, type, agent, tool, rule, key,
/// file, line, commit and reason are copied; every other payload field is dropped (a value never reaches the output).
let secretEventRows (events: JournalEvent list) : JsonObject list =
    let row (e: JournalEvent) (fields: (string * JsonNode | null) list) =
        let o = JsonObject()
        o["at"] <- text e.At
        o["type"] <- text e.Type
        match e.Agent with
        | Some a -> o["agent"] <- text a
        | None -> ()
        for (k, v) in fields do
            match v with
            | null -> ()
            | v -> o[k] <- v
        o
    let lineOf (o: JsonObject) : JsonNode | null =
        match intOf o "line" with
        | Some n -> JsonValue.Create(n)
        | None -> optText (strOf o "line")
    [ for e in events do
          if secretEventTypes.Contains e.Type then
              let p = e.Payload
              match e.Type with
              | "secret_detected" ->
                  let findings =
                      match p["findings"] with
                      | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonObject as x -> Some x | _ -> None) |> Seq.toList
                      | _ -> []
                  if findings.IsEmpty then
                      yield row e [ "key", optText (strOf p "key") ]
                  else
                      for f in findings do
                          yield
                              row e
                                  [ "key", optText (strOf p "key")
                                    "file", optText (strOf f "file")
                                    "line", lineOf f
                                    "rule", optText (strOf f "rule")
                                    "commit", optText (strOf f "commit") ]
              | "secret_scan_failed" -> yield row e [ "key", optText (strOf p "key"); "reason", optText (strOf p "reason") ]
              | _ -> yield row e [ "tool", optText (strOf p "tool"); "rule", optText (strOf p "rule") ] ]

/// Gate state of one gate of the locked plan (pure): `approved` / `rejected` from the ledger (a verdict that is one of
/// the gate's reject options rejects), `pending` for an issued card with no verdict, else `not reached`.
let gateState (rejectOptions: string list) (verdict: string option) (issued: bool) : string =
    match verdict with
    | Some v when rejectOptions |> List.exists (fun o -> String.Equals(o, v, StringComparison.OrdinalIgnoreCase)) -> "rejected"
    | Some _ -> "approved"
    | None when issued -> "pending"
    | None -> "not reached"

/// Overall status of a session (pure), first match wins: the tool recorded the run ended (`completed`, `superseded`,
/// `released`); the session was closed; the run lock was refused; the engine or a run failed; a gate waits for the
/// human; the engine completed; a run or engine run is in progress; else `none` (nothing to show).
let sessionStatus
    (ended: string option)
    (sessionClosed: bool)
    (lockStatus: string option)
    (engineStatus: string option)
    (anyFailed: bool)
    (openGates: int)
    (pendingRuns: int)
    (hasEngineRun: bool)
    : string =
    match ended with
    | Some how -> how
    | None when sessionClosed -> "closed"
    | None when lockStatus = Some "refused" -> "refused"
    | None when (match engineStatus with Some("failed" | "aborted") -> true | _ -> false) || anyFailed -> "failed"
    | None when openGates > 0 -> "waiting_on_gate"
    | None when engineStatus = Some "completed" -> "completed"
    | None when pendingRuns > 0 || hasEngineRun -> "in_progress"
    | None -> "none"

let private isPending (s: RunState) =
    match s with
    | Opened | Dispatched | Rejected | Stale -> true
    | Closed | Failed | Aborted -> false

let private plainName = Text.RegularExpressions.Regex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$")

/// One session as it was read once: the snapshot, and what it was made from (the dashboard needs times and reasons
/// the snapshot does not print).
type SessionView =
    { Json: JsonObject
      Runs: Runs.Run list
      Lock: RunGuard.RunLock option
      /// The gates that wait for the human. The review gate waits for the agent while a fix is being made (spec 022).
      OpenGates: RunGuard.OpenGate list
      /// The definition the run was started with.
      Workflow: YamlDotNet.RepresentationModel.YamlMappingNode option
      Events: JournalEvent list
      /// Spec 023: the sessions of the cards that are out, by key.
      CardSessions: (string * StepSessions.Shown) list }

/// The stale time of a project, for what waits on a session.
let staleAfter (project: string) : int = Steps.staleAfterOf (tryParseObject (Path.Combine(project, ".agents", "registry.json")))

let private sessionJson (s: StepSessions.Shown) : JsonObject =
    let o = JsonObject()
    o["host"] <- text s.Host
    o["state"] <- text (StepSessions.stateName s.State)
    o["since"] <- optText (s.Since |> Option.map Runs.utcStamp)
    o["why"] <- optText (match s.State with StepSessions.Ended(why, _) | StepSessions.DidNotStart(why, _) | StepSessions.Unknown why -> Some why | _ -> None)
    o["title"] <- text s.Title
    for name, how in [ "open", s.Open; "stop", s.Stop ] do
        o[name] <- optText (how |> Option.map (fun h -> h.Text))
        o[name + "_command"] <- optText (how |> Option.bind (fun h -> h.Command))
    o

/// Reads one session directory. Never throws: a problem is recorded in `problems`.
let read (project: string) (name: string) (now: DateTime) : SessionView =
    let sdir = Runs.sessionDir project name
    let o = JsonObject()
    let problems = JsonArray()
    let mutable view = { Json = o; Runs = []; Lock = None; OpenGates = []; Workflow = None; Events = []; CardSessions = [] }
    o["session"] <- text name
    try
        let statePath = Path.Combine(sdir, "state.json")
        let state = tryParseObject statePath
        if state.IsNone && File.Exists statePath then problems.Add(text "state.json cannot be read as a JSON object")
        let wf = state |> Option.bind (fun s -> match s["workflow"] with :? JsonObject as w -> Some w | _ -> None)
        // A run id that is not a plain name is never used as a path (state.json is a project file).
        let runId = wf |> Option.bind (fun w -> strOf w "run_id") |> Option.filter (fun id -> plainName.IsMatch id)
        // a value of another kind would let the gates of the run vanish without a word
        if state |> Option.exists (fun s -> not (isNull s["workflow"])) && wf.IsNone || runId.IsNone && wf |> Option.exists (fun w -> match w["run_id"] with null -> false | id -> string id <> "") then
            problems.Add(text "state.json does not name its engine run in a way that can be read")
        let workflowId = wf |> Option.bind (fun w -> strOf w "id")
        let engineDir = runId |> Option.map (fun id -> Path.Combine(project, ".specify", "workflows", "runs", id))
        let engine = engineDir |> Option.bind (fun d -> tryParseObject (Path.Combine(d, "state.json")))
        let engineStatus = engine |> Option.bind (fun e -> strOf e "status")
        let workflowDef =
            engineDir
            |> Option.bind (fun d ->
                let p = Path.Combine(d, "workflow.yml")
                if File.Exists p then (match Lanes.loadYamlRoot p with Ok w -> Some w | Error _ -> None) else None)
        let lock, lockState =
            match runId with
            | None -> None, "none"
            | Some id ->
                match RunGuard.read project name id with
                | Ok(Some l) ->
                    RunGuard.openGatesNotRead project name l |> Option.iter (text >> problems.Add)
                    Some l, l.Status
                | Ok None -> None, "none"
                | Error e ->
                    problems.Add(text e)
                    None, "unreadable"
        let ended = runId |> Option.bind (fun id -> RunGuard.readEnded project name |> Map.tryFind id)
        let runs, runProblems = Runs.listRuns sdir
        for p in runProblems do problems.Add(text p)
        let order = Steps.runOrder sdir
        let runs = Runs.inExecutionOrder order runs
        let effective (r: Runs.Run) = Runs.effectiveRunState now (File.Exists(Runs.handoffPath sdir r.Key)) r
        let events, malformed = Journal.readAll (Runs.eventsPath sdir)
        if not malformed.IsEmpty then problems.Add(text $"events.jsonl: {malformed.Length} malformed line(s) skipped")
        let answers = match lock, runId with Some _, Some id -> RunGuard.readAnswers project name id | _ -> []
        let openGates =
            let reviewGate = if not (ReviewParts.fixesOut project name runs).IsEmpty then workflowDef |> Option.bind Steps.reviewGateId else None
            lock |> Option.map RunGuard.openGatesOf |> Option.defaultValue [] |> List.filter (fun g -> Some g.Gate <> reviewGate)
        let cardSessions =
            // no card runs in a session in most projects
            if runs |> List.exists (fun r -> r.State = Dispatched && StepSessions.isSession r) then
                let quiet = staleAfter project
                runs |> List.choose (fun r -> StepSessions.shown project name quiet r now |> Option.map (fun s -> r.Key, s))
            else []
        let olderOf (r: Runs.Run) = if StepSessions.isSession r || (Attempts.ofRun r).Length > 1 then StepSessions.stillWorking project name 30 r now else []
        view <- { view with Runs = runs; Lock = lock; OpenGates = openGates; Workflow = workflowDef; Events = events; CardSessions = cardSessions }
        let overtaken = ReviewParts.overtaken project name
        let refusalsOf (r: Runs.Run) =
            max r.Refusals (events |> List.filter (fun e -> e.Type = "handoff_rejected" && strOf e.Payload "key" = Some r.Key) |> List.length)
        let status =
            sessionStatus
                (ended |> Option.map fst)
                (state |> Option.bind (fun s -> strOf s "status") = Some "closed")
                (lock |> Option.map (fun l -> l.Status))
                engineStatus
                (runs |> List.exists (fun r -> effective r = Failed && not (overtaken r)))
                openGates.Length
                (runs |> List.filter (fun r -> isPending (effective r) && not (overtaken r)) |> List.length)
                (engine.IsSome)
        o["status"] <- text status
        o["session_status"] <- optText (state |> Option.bind (fun s -> strOf s "status"))
        o["workflow_id"] <- optText workflowId
        o["engine_run_id"] <- optText runId
        o["engine_status"] <- optText engineStatus
        o["twin_status"] <- optText (wf |> Option.bind (fun w -> strOf w "status"))
        o["engine_error"] <- optText (engine |> Option.bind (fun e -> strOf e "error"))
        o["lock"] <- text lockState
        o["attest"] <- optText (lock |> Option.map (fun l -> l.Attest))
        o["legacy"] <- JsonValue.Create(lock.IsNone && engine.IsSome && (workflowDef |> Option.map Steps.isLegacy |> Option.defaultValue false))
        match ended with
        | Some(how, at) ->
            let x = JsonObject()
            x["how"] <- text how
            x["at"] <- text at
            o["ended"] <- x
        | None -> o["ended"] <- null
        // Open cards: runs still out, then gates waiting for the human.
        let current = JsonArray()
        for r in runs do
            let s = effective r
            if isPending s && not (overtaken r) then
                let x = JsonObject()
                x["kind"] <- text "agent"
                x["key"] <- text r.Key
                x["step_id"] <- text r.StepId
                x["role"] <- text r.Role
                x["agent"] <- text r.Agent
                x["state"] <- text (stateName s)
                current.Add(x)
        for g in openGates do
            let x = JsonObject()
            x["kind"] <- text "gate"
            x["key"] <- text g.Gate
            x["step_id"] <- text g.Gate
            x["role"] <- text "human"
            x["agent"] <- text ""
            x["state"] <- text "waiting on gate"
            current.Add(x)
        o["current"] <- current
        let steps = JsonArray()
        for r in runs do
            let x = JsonObject()
            x["key"] <- text r.Key
            x["step_id"] <- text r.StepId
            x["task"] <- optText r.TaskId
            x["role"] <- text r.Role
            x["agent"] <- text r.Agent
            x["tier"] <- text (tierName r.Tier)
            x["state"] <- text (stateName (effective r))
            x["attempt"] <- JsonValue.Create(r.Attempt)
            x["refusals"] <- JsonValue.Create(refusalsOf r)
            x["opened_at"] <- text r.OpenedAt
            x["dispatched_at"] <- optText r.DispatchedAt
            x["closed_at"] <- optText r.ClosedAt
            let duration =
                match r.ClosedAt |> Option.bind parseTime, (r.DispatchedAt |> Option.orElse (Some r.OpenedAt)) |> Option.bind parseTime with
                | Some c, Some s when c >= s -> Some(int (c - s).TotalSeconds)
                | _ -> None
            match duration with
            | Some d -> x["duration_s"] <- JsonValue.Create(d)
            | None -> x["duration_s"] <- null
            x["result"] <- optText r.Result
            x["gate_outcome"] <- optText r.GateOutcome
            x["error"] <- optText r.Error
            // how the last attempt runs, or ran (spec 023); a gate and a run from before have none
            x["way"] <- optText (Attempts.ofRun r |> List.tryLast |> Option.filter (fun a -> a.Mark.IsSome) |> Option.map (fun a -> a.Way))
            x["session"] <- (cardSessions |> List.tryFind (fun (key, _) -> key = r.Key) |> Option.map (snd >> sessionJson) |> Option.toObj)
            let older = JsonArray()
            for s in olderOf r do older.Add(sessionJson s)
            x["older_sessions"] <- older
            steps.Add(x)
        o["steps"] <- steps
        // Gates: the locked plan (or, without a lock, the gates of the run copy), each with its state.
        let plan = workflowDef |> Option.map RunGuard.gatePlan |> Option.defaultValue []
        let gateIds =
            match lock with
            | Some l when not l.Gates.IsEmpty -> l.Gates
            | _ -> plan |> List.map (fun g -> g.Id)
        let gates = JsonArray()
        for id in gateIds do
            let rejects = plan |> List.tryFind (fun g -> g.Id = id) |> Option.map (fun g -> g.RejectOptions) |> Option.defaultValue [ "reject" ]
            let entry = lock |> Option.bind (fun l -> l.Ledger |> List.filter (fun e -> e.Gate = id) |> List.tryLast)
            let issued = lock |> Option.map (fun l -> l.OpenGates |> List.exists (fun g -> g.Gate = id)) |> Option.defaultValue false
            let x = JsonObject()
            x["gate"] <- text id
            x["state"] <- text (gateState rejects (entry |> Option.map (fun e -> e.Verdict)) issued)
            x["verdict"] <- optText (entry |> Option.map (fun e -> e.Verdict))
            x["source"] <- optText (entry |> Option.map (fun e -> if e.Source = "" then "step done" else e.Source))
            x["at"] <- optText (entry |> Option.map (fun e -> e.At))
            // The human's answer recorded by the prompt hook and not yet consumed by the tool (the typed word itself
            // is not stored, only the option it maps to).
            let pending =
                match lock, entry with
                | Some l, None -> RunGuard.attestationFor l answers id
                | _ -> None
            x["answer_recorded"] <- optText (pending |> Option.map (fun a -> a.Verdict))
            x["answer_at"] <- optText (pending |> Option.map (fun a -> a.At))
            gates.Add(x)
        o["gates"] <- gates
        let secrets = JsonArray()
        for r in secretEventRows events do secrets.Add(r)
        o["secret_events"] <- secrets
        o["report"] <- JsonValue.Create(File.Exists(Path.Combine(sdir, "report.md")))
        o["runs_total"] <- JsonValue.Create(runs.Length)
    with ex ->
        problems.Add(text ex.Message)
        match o["status"] with
        | null -> o["status"] <- text "none"
        | _ -> ()
    o["problems"] <- problems
    view

/// The snapshot of one session directory. Never throws: a problem is recorded in `problems`.
let session (project: string) (name: string) (now: DateTime) : JsonObject = (read project name now).Json

/// Session folders of a project (not dot-named), by name.
let sessionNames (project: string) : string list =
    let dir = Path.Combine(project, "_code_agent")
    try
        if Directory.Exists dir then
            Directory.GetDirectories dir
            |> Array.choose (fun d -> Path.GetFileName(d) |> Option.ofObj)
            |> Array.filter (fun n -> not (n.StartsWith(".")))
            |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> Array.toList
        else []
    with _ -> []

let snapshot (project: string) (only: string option) (now: DateTime) : JsonObject =
    let o = JsonObject()
    o["version"] <- JsonValue.Create(1)
    o["project"] <- text project
    o["generated_at"] <- text (Runs.utcStamp now)
    let arr = JsonArray()
    let names =
        match only with
        | Some n -> [ n ]
        | None -> sessionNames project
    for n in names do arr.Add(session project n now)
    o["sessions"] <- arr
    o

let private usage = "usage: reins runs --snapshot [<session>] [--target DIR]"

/// `reins runs --snapshot [<session>] [--target DIR]` (the flag is removed by the caller). Read only. Exit 0, or
/// 2 for bad arguments or an unknown session.
let runCli (args: string list) : int =
    let mutable target = Directory.GetCurrentDirectory()
    let mutable only: string option = None
    let mutable bad: string option = None
    let rec parse (xs: string list) =
        match xs with
        | [] -> ()
        | "--target" :: v :: tail -> target <- PipelineHome.normalizePath v; parse tail
        | "--target" :: [] -> bad <- Some "missing value for --target"
        | ("--json" | "--report") :: _ -> bad <- Some "--snapshot is always JSON and cannot be combined with --json or --report"
        | flag :: _ when flag.StartsWith("--") -> bad <- Some $"unknown runs arg: {flag}"
        | name :: tail when only.IsNone -> only <- Some name; parse tail
        | extra :: _ -> bad <- Some $"unexpected argument: {extra}"
    parse args
    match bad, only with
    | Some msg, _ ->
        eprintfn "ERROR %s (%s)" msg usage
        2
    | None, Some name when not (plainName.IsMatch name) || not (Directory.Exists(Runs.sessionDir target name)) ->
        eprintfn "ERROR no session '%s' under %s" name (Path.Combine(target, "_code_agent"))
        2
    | None, _ ->
        let json = (snapshot target only DateTime.UtcNow).ToJsonString(PipelineHome.jsonOptions)
        Console.Out.Write(json.Replace("\r\n", "\n") + "\n")
        0
