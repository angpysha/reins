module Agentic.Tool.Runs

// Run records and the tracking board for dynamic agent dispatch (spec 014, contracts/run-tracking.md).
//
// `runs/<key>/run.json` is written only here, through `RunState` (transitions), `Escalation` (what a
// refusal leads to) and `Journal` (events). The transition functions are pure: time and the refusal
// limits are inputs. The IO functions below them read and write one run record and append its events.
// Callers hold the session lock (`withSessionLock`) around every read-modify-write.
//
// Paths (all built with Path.Combine, files written with "\n"):
//   <project>/_code_agent/<session>/runs/<key>/run.json
//   <project>/_code_agent/<session>/events.jsonl
//   <project>/_code_agent/<session>/.lock

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Threading
open Agentic.Tool.RunState
open Agentic.Tool.Escalation
open Agentic.Tool.Journal

// ---------------------------------------------------------------------------
// Records
// ---------------------------------------------------------------------------

type EscalationRecord =
    { At: string
      From: string
      To: string
      Refusals: int }

type Run =
    { Key: string
      Session: string
      EngineRunId: string option
      StepId: string
      TaskId: string option
      Role: string
      Agent: string
      AgentLayer: string
      Isolation: string
      Host: string
      State: RunState
      Attempt: int
      RetryCap: int
      StaleAfterMin: int
      /// Tier the run is at now; `StartTier` is where the step began (decides retry_cap vs escalation).
      Tier: Tier
      StartTier: Tier
      Model: string option
      /// Consecutive refusals for this step key (Escalation.nextCount).
      Refusals: int
      Escalations: EscalationRecord list
      StoppedForHuman: bool
      OpenedAt: string
      DispatchedAt: string option
      ClosedAt: string option
      Result: string option
      Artifacts: string list
      ModulesLoaded: string list
      GateOutcome: string option
      Error: string option
      Degraded: bool
      DegradedTools: string list
      Overrides: (string * string) list
      /// Fields this module does not own (`metrics`, `tracker`, `code_intel`, `usage_verified`, the
      /// dispatch baseline, ...). Kept as they are on read and written after the known fields.
      Extra: JsonObject }

/// Input for `newRun`: what `step next` knows when it opens a run.
type NewRun =
    { Key: string
      Session: string
      EngineRunId: string option
      StepId: string
      TaskId: string option
      Role: string
      Agent: string
      AgentLayer: string
      Isolation: string
      Host: string
      RetryCap: int
      StaleAfterMin: int
      Tier: Tier
      Model: string option }

// ---------------------------------------------------------------------------
// Paths
// ---------------------------------------------------------------------------

let sessionDir (project: string) (session: string) : string =
    Path.Combine(project, "_code_agent", session)

/// The project of a verb run without `--target`: the nearest directory at or above `start` that holds
/// pipeline.manifest.json (the way the hooks find it). None when there is none.
let projectRootFrom (start: string) : string option =
    let rec up (d: DirectoryInfo | null) =
        match d with
        | null -> None
        | d when File.Exists(Path.Combine(d.FullName, "pipeline.manifest.json")) -> Some d.FullName
        | d -> up d.Parent
    try up (DirectoryInfo(start)) with _ -> None

/// Verbs that take `--target` and otherwise default to the current directory.
let private targetVerbs = set [ "update"; "apply"; "sync"; "verify"; "recommend"; "dashboard"; "lanes"; "tools"; "runs"; "step"; "workspace"; "repos"; "usage"; "worktree"; "lane-only" ]

/// Without `--target`, append the project root found above `cwd` as the target (never changes the working
/// directory). No manifest, another verb, or already at the root: the arguments are returned unchanged.
let withDefaultTarget (cwd: string) (args: string list) : string list =
    match args with
    | verb :: _ when targetVerbs.Contains verb && not (List.contains "--target" args) && not (List.contains "--help" args) && not (List.contains "-h" args) ->
        match projectRootFrom cwd with
        | Some root when root <> cwd -> args @ [ "--target"; root ]
        | _ -> args
    | _ -> args

let private checkKey (key: string) =
    if String.IsNullOrWhiteSpace(key) || key.Contains('/') || key.Contains('\\') || key.Contains("..") then
        raise (ArgumentException($"invalid run key '{key}'"))

let runDir (session: string) (key: string) : string =
    checkKey key
    Path.Combine(session, "runs", key)

let runPath (session: string) (key: string) : string = Path.Combine(runDir session key, "run.json")
let handoffPath (session: string) (key: string) : string = Path.Combine(runDir session key, "handoff.json")
let eventsPath (session: string) : string = Path.Combine(session, "events.jsonl")
let lockPath (session: string) : string = Path.Combine(session, ".lock")

/// Held while the usage of a session is collected (spec 020), so that no `step` command waits for it.
let usageLockName = ".usage.lock"

/// Far longer than any collection: the longest one measured, over 163 chats, took seconds.
let usageLockMaxAge = TimeSpan.FromMinutes 10.0

let utcStamp (d: DateTime) : string =
    d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)

let private parseTime (s: string) : DateTime option =
    match DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal ||| DateTimeStyles.AssumeUniversal) with
    | true, d -> Some d
    | _ -> None

// ---------------------------------------------------------------------------
// run.json <-> Run
// ---------------------------------------------------------------------------

let private knownKeys =
    set [ "key"; "session"; "engine_run_id"; "step_id"; "task_id"; "role"; "agent"; "agent_layer"; "isolation"; "host"
          "state"; "attempt"; "retry_cap"; "stale_after_min"; "tier"; "start_tier"; "model"; "refusals"; "escalations"
          "stopped_for_human"; "opened_at"; "dispatched_at"; "closed_at"; "result"; "artifacts"; "modules_loaded"
          "gate_outcome"; "error"; "degraded"; "degraded_tools"; "overrides" ]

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

let private boolOf (o: JsonObject) (name: string) : bool =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<bool>() with
        | true, b -> b
        | _ -> false
    | _ -> false

let private strList (o: JsonObject) (name: string) : string list =
    match o[name] with
    | :? JsonArray as arr ->
        arr
        |> Seq.choose (fun n ->
            match n with
            | :? JsonValue as v ->
                match v.TryGetValue<string>() with
                | true, s -> Option.ofObj s
                | _ -> None
            | _ -> None)
        |> Seq.toList
    | _ -> []

let private objList (o: JsonObject) (name: string) : JsonObject list =
    match o[name] with
    | :? JsonArray as arr -> arr |> Seq.choose (fun n -> match n with :? JsonObject as x -> Some x | _ -> None) |> Seq.toList
    | _ -> []

/// Parse a run record. A missing `tier` / `start_tier` reads as `strong`: records written before tiers
/// existed keep today's retry_cap behaviour.
let ofJson (o: JsonObject) : Result<Run, string> =
    let need (name: string) = strOf o name
    match need "key", need "state" with
    | None, _ -> Error "run.json has no key"
    | _, None -> Error "run.json has no state"
    | Some key, Some stateText ->
        match tryParseState stateText with
        | None -> Error $"run.json state '{stateText}' is not a run state"
        | Some state ->
            let tierOf name = need name |> Option.bind tryParseTier |> Option.defaultValue Strong
            let extra = JsonObject()
            for KeyValue(k, v) in o |> Seq.toList do
                if not (knownKeys.Contains(k)) then
                    extra[k] <- (match v with | null -> null | n -> n.DeepClone())
            Ok
                { Key = key
                  Session = defaultArg (need "session") ""
                  EngineRunId = need "engine_run_id"
                  StepId = defaultArg (need "step_id") ""
                  TaskId = need "task_id"
                  Role = defaultArg (need "role") ""
                  Agent = defaultArg (need "agent") ""
                  AgentLayer = defaultArg (need "agent_layer") ""
                  Isolation = defaultArg (need "isolation") ""
                  Host = defaultArg (need "host") ""
                  State = state
                  Attempt = defaultArg (intOf o "attempt") 1
                  RetryCap = defaultArg (intOf o "retry_cap") 2
                  StaleAfterMin = defaultArg (intOf o "stale_after_min") 30
                  Tier = tierOf "tier"
                  StartTier = tierOf "start_tier"
                  Model = need "model"
                  Refusals = defaultArg (intOf o "refusals") 0
                  Escalations =
                    objList o "escalations"
                    |> List.map (fun e ->
                        { At = defaultArg (strOf e "at") ""
                          From = defaultArg (strOf e "from") ""
                          To = defaultArg (strOf e "to") ""
                          Refusals = defaultArg (intOf e "refusals") 0 })
                  StoppedForHuman = boolOf o "stopped_for_human"
                  OpenedAt = defaultArg (need "opened_at") ""
                  DispatchedAt = need "dispatched_at"
                  ClosedAt = need "closed_at"
                  Result = need "result"
                  Artifacts = strList o "artifacts"
                  ModulesLoaded = strList o "modules_loaded"
                  GateOutcome = need "gate_outcome"
                  Error = need "error"
                  Degraded = boolOf o "degraded"
                  DegradedTools = strList o "degraded_tools"
                  Overrides =
                    objList o "overrides"
                    |> List.map (fun e -> defaultArg (strOf e "tool") "", defaultArg (strOf e "reason") "")
                  Extra = extra }

let private stringArray (items: string seq) : JsonArray =
    let arr = JsonArray()
    for s in items do arr.Add(JsonValue.Create(s))
    arr

/// Field order: identity, state, tier fields, times, results, then the fields Runs does not own.
let toJson (r: Run) : JsonObject =
    let o = JsonObject()
    let put (name: string) (value: string) = o[name] <- JsonValue.Create(value)
    let putOpt (name: string) (value: string option) =
        match value with
        | Some v -> put name v
        | None -> ()
    put "key" r.Key
    put "session" r.Session
    putOpt "engine_run_id" r.EngineRunId
    put "step_id" r.StepId
    putOpt "task_id" r.TaskId
    put "role" r.Role
    put "agent" r.Agent
    put "agent_layer" r.AgentLayer
    put "isolation" r.Isolation
    put "host" r.Host
    put "state" (stateName r.State)
    o["attempt"] <- JsonValue.Create(r.Attempt)
    o["retry_cap"] <- JsonValue.Create(r.RetryCap)
    o["stale_after_min"] <- JsonValue.Create(r.StaleAfterMin)
    put "tier" (tierName r.Tier)
    put "start_tier" (tierName r.StartTier)
    putOpt "model" r.Model
    o["refusals"] <- JsonValue.Create(r.Refusals)
    let esc = JsonArray()
    for e in r.Escalations do
        let x = JsonObject()
        x["at"] <- JsonValue.Create(e.At)
        x["from"] <- JsonValue.Create(e.From)
        x["to"] <- JsonValue.Create(e.To)
        x["refusals"] <- JsonValue.Create(e.Refusals)
        esc.Add(x)
    o["escalations"] <- esc
    o["stopped_for_human"] <- JsonValue.Create(r.StoppedForHuman)
    put "opened_at" r.OpenedAt
    putOpt "dispatched_at" r.DispatchedAt
    putOpt "closed_at" r.ClosedAt
    putOpt "result" r.Result
    o["artifacts"] <- stringArray r.Artifacts
    o["modules_loaded"] <- stringArray r.ModulesLoaded
    putOpt "gate_outcome" r.GateOutcome
    putOpt "error" r.Error
    o["degraded"] <- JsonValue.Create(r.Degraded)
    o["degraded_tools"] <- stringArray r.DegradedTools
    let ov = JsonArray()
    for (tool, reason) in r.Overrides do
        let x = JsonObject()
        x["tool"] <- JsonValue.Create(tool)
        x["reason"] <- JsonValue.Create(reason)
        ov.Add(x)
    o["overrides"] <- ov
    for KeyValue(k, v) in r.Extra |> Seq.toList do
        o[k] <- (match v with | null -> null | n -> n.DeepClone())
    o

// ---------------------------------------------------------------------------
// Pure transitions. Each returns the new record and the events to journal.
// ---------------------------------------------------------------------------

let private payload (fields: (string * JsonNode | null) list) : JsonObject =
    let o = JsonObject()
    for (k, v) in fields do o[k] <- v
    o

let private text (s: string) : JsonNode | null = JsonValue.Create(s)
let private number (n: int) : JsonNode | null = JsonValue.Create(n)

let private event (now: DateTime) (r: Run) (eventType: string) (fields: (string * JsonNode | null) list) : JournalEvent =
    { At = utcStamp now
      Type = eventType
      Agent = (if String.IsNullOrWhiteSpace(r.Agent) then None else Some r.Agent)
      Payload = payload fields }

/// A new record in state `opened`, attempt 1, with the `run_opened` event.
let newRun (now: DateTime) (n: NewRun) : Run * JournalEvent list =
    let run =
        { Key = n.Key
          Session = n.Session
          EngineRunId = n.EngineRunId
          StepId = n.StepId
          TaskId = n.TaskId
          Role = n.Role
          Agent = n.Agent
          AgentLayer = n.AgentLayer
          Isolation = n.Isolation
          Host = n.Host
          State = Opened
          Attempt = 1
          RetryCap = n.RetryCap
          StaleAfterMin = n.StaleAfterMin
          Tier = n.Tier
          StartTier = n.Tier
          Model = n.Model
          Refusals = 0
          Escalations = []
          StoppedForHuman = false
          OpenedAt = utcStamp now
          DispatchedAt = None
          ClosedAt = None
          Result = None
          Artifacts = []
          ModulesLoaded = []
          GateOutcome = None
          Error = None
          Degraded = false
          DegradedTools = []
          Overrides = []
          Extra = JsonObject() }
    let fields =
        [ yield "key", text run.Key
          yield "step_id", text run.StepId
          match run.TaskId with
          | Some t -> yield "task_id", text t
          | None -> ()
          yield "role", text run.Role
          yield "agent", text run.Agent
          yield "isolation", text run.Isolation ]
    run, [ event now run "run_opened" fields ]

let private dispatched (now: DateTime) (run: Run) (state: RunState) (attempt: int) : Run * JournalEvent list =
    let r = { run with State = state; Attempt = attempt; DispatchedAt = Some(utcStamp now) }
    r, [ event now r "run_dispatched" [ "key", text r.Key; "attempt", number r.Attempt; "host", text r.Host ] ]

/// `step next` hands the card out: opened -> dispatched, rejected | stale -> dispatched with attempt + 1.
let dispatch (now: DateTime) (run: Run) : Result<Run * JournalEvent list, string> =
    transition run.State run.Attempt StepNext |> Result.map (fun (s, a) -> dispatched now run s a)

/// Human `step next --retry <key>` on a `failed` run: attempt back to 1. The refusal count, the tier and the
/// human stop start over (the contracts do not say; without it a stopped step would stop again at once).
let retry (now: DateTime) (run: Run) : Result<Run * JournalEvent list, string> =
    transition run.State run.Attempt Retry
    |> Result.map (fun (s, a) ->
        dispatched
            now
            { run with Refusals = 0; Tier = run.StartTier; StoppedForHuman = false; Error = None; Result = None }
            s
            a)

/// `step done` accepted a handoff with `result = done`. A second call on a `closed` run changes nothing.
let close
    (now: DateTime)
    (result: string)
    (artifacts: string list)
    (modulesLoaded: string list)
    (gateOutcome: string option)
    (run: Run)
    : Result<Run * JournalEvent list, string> =
    if run.State = Closed then
        Ok(run, [])
    else
        transition run.State run.Attempt DoneValid
        |> Result.map (fun (s, a) ->
            let r =
                { run with
                    State = s
                    Attempt = a
                    Refusals = nextCount run.Refusals true
                    ClosedAt = Some(utcStamp now)
                    Result = Some result
                    Artifacts = artifacts
                    ModulesLoaded = modulesLoaded
                    GateOutcome = gateOutcome }
            r,
            [ event now r "run_closed" [ "key", text r.Key; "result", text result; "artifacts", stringArray artifacts; "modules_loaded", stringArray modulesLoaded ] ])

/// `step done` refused the handoff (invalid, or `failed` / `blocked`). `Escalation.decide` picks what follows:
/// retry at the same tier (`rejected`), escalate to `strong` (`rejected`, tier changes, `run_escalated`),
/// or fail the run (`failed`; `human_stop` too when the escalation is used up).
let refuse
    (now: DateTime)
    (escalateAfter: int)
    (strongAttempts: int)
    (reasons: string list)
    (run: Run)
    : Result<Run * JournalEvent list, string> =
    let refusals = nextCount run.Refusals false
    let outcome = decide run.StartTier run.Tier refusals run.Attempt run.RetryCap escalateAfter strongAttempts
    let capReached =
        match outcome with
        | ForcedFailed | StopForHuman -> true
        | RetrySameTier | EscalateToStrong -> false
    transition run.State run.Attempt (DoneRefused capReached)
    |> Result.map (fun (s, a) ->
        let r = { run with State = s; Attempt = a; Refusals = refusals }
        let rejected =
            event now r "handoff_rejected" [ "key", text r.Key; "attempt", number r.Attempt; "reasons", stringArray reasons ]
        let errorText = String.Join("; ", reasons)
        match outcome with
        | RetrySameTier -> r, [ rejected ]
        | EscalateToStrong ->
            let esc = { At = utcStamp now; From = tierName r.Tier; To = tierName Strong; Refusals = refusals }
            let r2 = { r with Tier = Strong; Escalations = r.Escalations @ [ esc ] }
            r2,
            [ rejected
              event now r2 "run_escalated" [ "step", text r2.StepId; "from", text esc.From; "to", text esc.To; "refusals", number refusals ] ]
        | ForcedFailed ->
            let r2 = { r with Error = Some errorText }
            r2, [ rejected; event now r2 "run_failed" [ "key", text r2.Key; "attempt", number r2.Attempt; "error", text errorText ] ]
        | StopForHuman ->
            let reason =
                $"escalation used up: {refusals} refusal(s) (escalate_after {escalateAfter}, strong_attempts {strongAttempts})"
            let r2 = { r with Error = Some errorText; StoppedForHuman = true }
            r2,
            [ rejected
              event now r2 "human_stop" [ "step", text r2.StepId; "reason", text reason ]
              event now r2 "run_failed" [ "key", text r2.Key; "attempt", number r2.Attempt; "error", text errorText ] ])

/// The engine aborted the run (gate reject). No event type exists for it in data-model.md.
let abort (run: Run) : Result<Run, string> =
    transition run.State run.Attempt Abort |> Result.map (fun (s, a) -> { run with State = s; Attempt = a })

let private minutesSince (since: string option) (now: DateTime) : float option =
    since |> Option.bind parseTime |> Option.map (fun t -> (now - t).TotalMinutes)

/// The state to show: `stale` for a `dispatched` run with no handoff older than `StaleAfterMin`.
let effectiveRunState (now: DateTime) (handoffPresent: bool) (run: Run) : RunState =
    match run.DispatchedAt |> Option.bind parseTime with
    | Some t -> effectiveState run.State handoffPresent t now run.StaleAfterMin
    | None -> run.State

/// Persist `stale` the first time it is observed, with one `run_stale` event. Later calls see the stored
/// `stale` state and return the record unchanged with no event.
let observeStale (now: DateTime) (handoffPresent: bool) (run: Run) : Run * JournalEvent list =
    if run.State = Dispatched && effectiveRunState now handoffPresent run = Stale then
        match transition run.State run.Attempt MarkStale with
        | Ok(s, a) ->
            let r = { run with State = s; Attempt = a }
            let age = minutesSince run.DispatchedAt now |> Option.defaultValue 0.0 |> floor |> int
            r, [ event now r "run_stale" [ "key", text r.Key; "age_min", number age ] ]
        | Error _ -> run, []
    else
        run, []

// ---------------------------------------------------------------------------
// run.json IO
// ---------------------------------------------------------------------------

let private lf (s: string) = s.Replace("\r\n", "\n")

/// Write `run.json` (via a temp file, then a move) with "\n" line ends.
let writeRunAt (path: string) (run: Run) : unit =
    PathSafety.SafeDir.CreateDirectory(string (Path.GetDirectoryName path)) |> ignore
    let tmp = path + ".tmp"
    let json = (toJson run).ToJsonString(PipelineHome.jsonOptions)
    PathSafety.SafeFile.WriteAllText(tmp, lf json + "\n")
    PathSafety.SafeFile.Move(tmp, path, true)

let writeRun (session: string) (run: Run) : unit = writeRunAt (runPath session run.Key) run

let tryReadRunAt (path: string) : Result<Run, string> option =
    if not (File.Exists(path)) then
        None
    else
        try
            match JsonNode.Parse(Registry.readShared path) with
            | :? JsonObject as o -> Some(ofJson o |> Result.mapError (fun e -> $"{path}: {e}"))
            | _ -> Some(Error $"{path}: not a json object")
        with ex ->
            Some(Error $"{path}: {ex.Message}")

let tryReadRun (session: string) (key: string) : Result<Run, string> option = tryReadRunAt (runPath session key)

let readRun (session: string) (key: string) : Result<Run, string> =
    match tryReadRun session key with
    | Some r -> r
    | None -> Error $"no run record for key '{key}' ({runPath session key})"

let appendEvents (session: string) (events: JournalEvent list) : unit =
    for e in events do append (eventsPath session) e

let private save (session: string) (run: Run, events: JournalEvent list) : Run =
    writeRun session run
    appendEvents session events
    run

/// Every readable run record under `runs/`, oldest first (opened_at, then key), plus one message per
/// record that could not be read (a run is never dropped silently).
let listRuns (session: string) : Run list * string list =
    let dir = Path.Combine(session, "runs")
    if not (Directory.Exists(dir)) then
        [], []
    else
        let runs = ResizeArray<Run>()
        let problems = ResizeArray<string>()
        for d in Directory.GetDirectories(dir) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
            let key = Path.GetFileName(d)
            match tryReadRun session key with
            | Some(Ok r) -> runs.Add(r)
            | Some(Error e) -> problems.Add(e)
            | None -> ()
        (runs |> Seq.sortWith (fun a b -> match String.CompareOrdinal(a.OpenedAt, b.OpenedAt) with 0 -> String.CompareOrdinal(a.Key, b.Key) | c -> c) |> Seq.toList),
        (problems |> Seq.toList)

/// The keys of the runs whose record cannot be read.
let unreadRuns (session: string) : string list =
    let dir = Path.Combine(session, "runs")
    if not (Directory.Exists dir) then []
    else
        [ for d in Directory.GetDirectories dir do string (Path.GetFileName d) ]
        |> List.filter (fun key -> match tryReadRun session key with Some(Error _) -> true | _ -> false)
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))

/// What the record says of the files that were handed over is a list of texts. `Artifacts` leaves out what is none.
let isArtifactsRead (session: string) (run: Run) : bool =
    try
        match JsonNode.Parse(Registry.readShared (runPath session run.Key)) with
        | :? JsonObject as o when o.ContainsKey "artifacts" -> (match o["artifacts"] with :? JsonArray as a -> a.Count = run.Artifacts.Length | _ -> false)
        | o -> o :? JsonObject
    with _ -> false

/// The agent cards that are out in any session of a project: session and key.
let cardsOut (project: string) : (string * string) list =
    [ for dir in (try Directory.GetDirectories(Path.Combine(project, "_code_agent")) |> Array.sort with _ -> [||]) do
          for r in (try fst (listRuns dir) with _ -> []) do
              if (r.State = Dispatched || r.State = Stale) && r.Isolation <> "human" then (string (Path.GetFileName dir), r.Key) ]

/// Open a run: writes `run.json` in state `opened` and emits `run_opened`. An existing record is an error
/// (re-issuing a card reuses the record, FR-029).
let openRun (session: string) (now: DateTime) (n: NewRun) : Result<Run, string> =
    match tryReadRun session n.Key with
    | Some _ -> Error $"run '{n.Key}' already exists; re-issue it with dispatch instead of opening a new record"
    | None -> Ok(save session (newRun now n))

let private update (session: string) (key: string) (f: Run -> Result<Run * JournalEvent list, string>) : Result<Run, string> =
    readRun session key |> Result.bind f |> Result.map (save session)

let dispatchRun (session: string) (now: DateTime) (key: string) : Result<Run, string> =
    update session key (dispatch now)

let retryRun (session: string) (now: DateTime) (key: string) : Result<Run, string> =
    update session key (retry now)

let closeRun
    (session: string)
    (now: DateTime)
    (key: string)
    (result: string)
    (artifacts: string list)
    (modulesLoaded: string list)
    (gateOutcome: string option)
    : Result<Run, string> =
    update session key (close now result artifacts modulesLoaded gateOutcome)

let refuseRun
    (session: string)
    (now: DateTime)
    (escalateAfter: int)
    (strongAttempts: int)
    (key: string)
    (reasons: string list)
    : Result<Run, string> =
    update session key (refuse now escalateAfter strongAttempts reasons)

let abortRun (session: string) (key: string) : Result<Run, string> =
    readRun session key |> Result.bind abort |> Result.map (fun r -> writeRun session r; r)

/// Read a run and persist `stale` when it just became stale (one `run_stale` event).
let observeStaleRun (session: string) (now: DateTime) (key: string) : Result<Run, string> =
    update session key (fun r -> Ok(observeStale now (File.Exists(handoffPath session key)) r))

// ---------------------------------------------------------------------------
// Session lock (FR-016: one writer)
// ---------------------------------------------------------------------------

/// How long `withSessionLock` waits for a held lock before giving up (decision Q-B10).
let lockWaitMs = 5000

/// Age after which a lock with no readable holder pid (unreadable, half-written, pid missing or <= 0) is
/// stale. A lock whose holder pid is alive is never stale, so `step next` may hold it across an engine
/// resume of any length; a lock whose holder pid is gone is stale at once.
let lockStaleAfter = TimeSpan.FromMinutes 10.0

type LockInfo =
    { Pid: int option
      At: DateTime
      Token: string }

let private pidAlive (pid: int) : bool =
    try
        use p = Process.GetProcessById(pid)
        not p.HasExited
    with _ ->
        false

/// Pure rule: a live holder pid is never stale; a known pid that is gone is stale at once; a lock with no
/// usable pid (None or <= 0) is stale once it is older than `lockStaleAfter`.
let isLockStale (info: LockInfo) (isAlive: int -> bool) (now: DateTime) : bool =
    match info.Pid with
    | Some pid when pid > 0 -> not (isAlive pid)
    | _ -> now - info.At > lockStaleAfter

let private readLock (path: string) : LockInfo option =
    try
        let text = File.ReadAllText(path)
        match JsonNode.Parse(text) with
        | :? JsonObject as o ->
            let at = strOf o "at" |> Option.bind parseTime
            Some
                { Pid = intOf o "pid"
                  At = defaultArg at (File.GetLastWriteTimeUtc(path))
                  Token = defaultArg (strOf o "token") "" }
        | _ -> Some { Pid = None; At = File.GetLastWriteTimeUtc(path); Token = "" }
    with
    | :? FileNotFoundException -> None
    | :? DirectoryNotFoundException -> None
    | _ ->
        // Unreadable or half-written: judged by file age only.
        try Some { Pid = None; At = File.GetLastWriteTimeUtc(path); Token = "" } with _ -> None

let private tryCreateLock (path: string) (info: LockInfo) : bool =
    try
        use fs = PathSafety.SafeFile.CreateNewForWrite(path)
        let o = JsonObject()
        o["pid"] <- JsonValue.Create(info.Pid |> Option.defaultValue 0)
        o["at"] <- JsonValue.Create(utcStamp info.At)
        o["token"] <- JsonValue.Create(info.Token)
        let bytes = UTF8Encoding(false).GetBytes(o.ToJsonString() + "\n")
        fs.Write(bytes, 0, bytes.Length)
        true
    with :? IOException ->
        false

let private releaseLock (path: string) (token: string) : unit =
    try
        match readLock path with
        | Some held when held.Token = token -> PathSafety.SafeFile.Delete(path)
        | _ -> ()
    with _ ->
        ()

/// `withSessionLock` with the lock file `path`. `maxAge`: a lock older than this is stale although its process is alive (it
/// hangs, or the number belongs to another process by now).
let withLockAt (path: string) (maxAge: TimeSpan option) (session: string) (now: unit -> DateTime) (waitMs: int) (f: unit -> 'a) : Result<'a, string> =
    PathSafety.SafeDir.CreateDirectory(session) |> ignore
    let me = { Pid = Some Environment.ProcessId; At = now (); Token = Guid.NewGuid().ToString("N") }
    let sw = Stopwatch.StartNew()
    let mutable acquired = false
    let mutable gaveUp = false
    let mutable holder: LockInfo option = None
    while not acquired && not gaveUp do
        if tryCreateLock path me then
            acquired <- true
        else
            match readLock path with
            | Some info when isLockStale info pidAlive (now ()) || maxAge |> Option.exists (fun m -> (now () - info.At).Duration() > m) ->
                // Remove only the lock we judged stale, not one a faster waiter just created.
                match readLock path with
                | Some again when again.Token = info.Token -> (try PathSafety.SafeFile.Delete(path) with _ -> ())
                | _ -> ()
            | other ->
                holder <- other
                if sw.ElapsedMilliseconds >= int64 waitMs then gaveUp <- true else Thread.Sleep(25)
    if acquired then
        try
            Ok(f ())
        finally
            releaseLock path me.Token
    else
        let who =
            match holder with
            | Some h ->
                let pid = match h.Pid with Some p -> string p | None -> "unknown"
                $"held by pid {pid} since {utcStamp h.At}"
            | None -> "held by another writer"
        Error $"session is locked ({path}): {who}. Waited {waitMs / 1000}s. Retry; if no reins process is running, delete the lock file."

/// Somebody holds this lock now, and is not a process that ended.
let isHeld (path: string) : bool = match readLock path with Some info -> not (isLockStale info pidAlive DateTime.UtcNow) | None -> false

/// Run `f` while holding `_code_agent/<s>/.lock`. Waits up to `waitMs` for a lock held by another writer,
/// then returns Error (the caller exits 2). The lock is released on every exit path (normal return and
/// exception). `now` is the clock used for the stale rule; the wait itself uses a real stopwatch.
let withSessionLock (session: string) (now: unit -> DateTime) (waitMs: int) (f: unit -> 'a) : Result<'a, string> =
    withLockAt (lockPath session) None session now waitMs f

// ---------------------------------------------------------------------------
// Tracker mirror (FR-031, run-tracking.md "Tracker mirror"): beads only in B; never fails the caller
// ---------------------------------------------------------------------------

/// The project's tracker: manifest `tracker.type` and the tracker CLI from the tool requirements (the
/// `tracker-cli` tool whose `applies_if` names that type), never a literal command name.
type Tracker =
    { Type: string
      Exe: string option }

/// Expected tracker status for a run result: `done` ↔ closed; anything else ↔ not closed.
let trackerStatusMatches (result: string) (status: string) : bool =
    let closed = status.Equals("closed", StringComparison.OrdinalIgnoreCase)
    if result = "done" then closed else not closed

/// Status from `<tracker> show <id> --json` output (an object or an array of objects with `status`).
let parseTrackerStatus (output: string) : string option =
    let m = Text.RegularExpressions.Regex.Match(output, "\"status\"\\s*:\\s*\"([^\"]+)\"")
    if m.Success then Some m.Groups[1].Value else None

let trackerFor (manifestTrackerType: string option) (tools: Tools.ToolReq list) : Tracker =
    match manifestTrackerType with
    | None -> { Type = "none"; Exe = None }
    | Some t ->
        let exe =
            tools
            |> List.tryFind (fun x -> x.Kind = "tracker-cli" && (match x.AppliesIf with Some(path, v) -> path = "tracker.type" && v.Equals(t, StringComparison.OrdinalIgnoreCase) | None -> false))
            |> Option.bind (fun x ->
                match x.Version, x.Probe with
                | Some(argv, _), _ -> List.tryHead argv
                | None, Some(Tools.Argv(argv, _)) -> List.tryHead argv
                | _ -> None)
        { Type = t; Exe = exe }

let trackerTimeoutMs = 10_000

/// All the time `checkTaskIds` may take, whatever the number of ids.
let taskIdsTimeoutMs = 30_000

/// The JSON value that starts at `start`, and how many bytes it takes. Throws when there is none.
let private jsonAt (bytes: byte[]) (start: int) : JsonNode option * int =
    let mutable reader = System.Text.Json.Utf8JsonReader(ReadOnlySpan(bytes, start, bytes.Length - start))
    let node = JsonNode.Parse(&reader) |> Option.ofObj
    node, int reader.BytesConsumed

/// The JSON values in the output of a CLI, one after the other; text between them is left out (stderr is joined to stdout,
/// and `br` prints a second object with the error there).
let jsonValues (output: string) : JsonNode list =
    let bytes = Text.Encoding.UTF8.GetBytes output
    let rec from (start: int) (found: JsonNode list) =
        match Array.FindIndex(bytes, start, (fun b -> b = byte '[' || b = byte '{')) with
        | -1 -> List.rev found
        | i ->
            let parsed =
                try
                    match jsonAt bytes i with
                    | Some node, used -> Some(node, used)
                    | None, _ -> None
                with _ -> None
            match parsed with
            | Some(node, used) -> from (i + used) (node :: found)
            | None -> from (i + 1) found
    from 0 []

/// The form of a `br` id. An id comes from a plan or a card, and `br` would read one that starts with `-` as an option.
let isIssueId (id: string) : bool = Text.RegularExpressions.Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z")

/// Spec 011: the ids a tasks step reports, against `br`. The first list holds the reasons to refuse; the second value says
/// why the check could not be made (the ids are then not judged). Another tracker than `beads`: no call, no reason.
/// One `br show` asks for all ids and answers in their order. One unknown id makes it answer nothing but that id
/// (br 0.2.10), so the call is made again without it, until `taskIdsTimeoutMs` is over. `br show` also finds an issue by a
/// part of its id, but a card and `tasks.md` need the whole one. A closed issue is accepted, a deleted one or an epic is not.
let checkTaskIds (tracker: Tracker) (project: string) (ids: string list) : string list * string option =
    let ids = List.distinct ids
    if tracker.Type <> "beads" || ids.IsEmpty then
        [], None
    else
        match tracker.Exe |> Option.bind Tools.resolveExecutable with
        | None ->
            let name = defaultArg tracker.Exe "(none in tools.yml)"
            [], Some $"tracker CLI {name} not found"
        | Some exe ->
            let clock = Diagnostics.Stopwatch.StartNew()
            let text (n: JsonNode | null) (name: string) =
                match n with
                | :? JsonObject as o ->
                    match o[name] with
                    | :? JsonValue as v when v.GetValueKind() = System.Text.Json.JsonValueKind.String -> v.GetValue<string>()
                    | _ -> ""
                | _ -> ""
            let judge (id: string) (issue: JsonNode | null) =
                match text issue "id" with
                | whole when whole <> id -> Some $"unknown_task_id: {id} is not a whole id; the issue is {whole}: write that in outputs.parallel_tasks"
                | _ when text issue "status" = "tombstone" ->
                    Some $"deleted_task_id: the issue {id} was deleted in `br`: leave it out of outputs.parallel_tasks, or create a new issue, and render tasks.md again"
                | _ when text issue "issue_type" = "epic" ->
                    Some $"epic_task_id: {id} is an epic, not a task: write the ids of its tasks in outputs.parallel_tasks"
                | _ -> None
            // The engine hands out a few cards of a batch at a time, in the order of the plan: a task that waits for one
            // further down could hold all of them.
            let outOfOrder (id: string) (issue: JsonNode | null) =
                let later = ids |> List.skipWhile ((<>) id) |> Set.ofList
                match issue with
                | :? JsonObject as o ->
                    match o["dependencies"] with
                    | :? JsonArray as deps ->
                        deps
                        |> Seq.tryFind (fun d ->
                            List.contains (text d "dependency_type") [ "blocks"; "conditional-blocks"; "waits-for" ]
                            && not (List.contains (text d "status") [ "closed"; "tombstone" ])
                            && text d "id" <> id && later.Contains(text d "id"))
                        |> Option.map (fun d ->
                            let blocker = text d "id"
                            $"task_order: {id} waits for {blocker} in `br`, but {blocker} comes later in outputs.parallel_tasks: list a task after the ones it waits for")
                    | _ -> None
                | _ -> None
            let notFound (id: string) =
                $"unknown_task_id: `br show {id}` finds no issue. The id of a task is the id `br create` printed, not a T001 label: create the issue if there is none, render tasks.md again, and write its id in outputs.parallel_tasks"
            let rec ask (left: string list) (missing: string list) : string list * string option =
                let missingReasons () = ids |> List.filter (fun i -> List.contains i missing) |> List.map notFound
                let remaining = taskIdsTimeoutMs - int clock.ElapsedMilliseconds
                if left.IsEmpty then missingReasons (), None
                elif remaining <= 0 then missingReasons (), Some $"the tracker did not answer for all ids in {taskIdsTimeoutMs / 1000} s"
                else
                    let r = Tools.runArgv exe ([ "show" ] @ left @ [ "--json" ]) project (min trackerTimeoutMs remaining)
                    match r.ExitCode, List.tryHead (jsonValues r.Output) with
                    | Some 0, Some(:? JsonArray as issues) when issues.Count = left.Length && issues |> Seq.forall (fun i -> text i "id" <> "") ->
                        let bad = List.zip left (List.ofSeq issues) |> List.choose (fun (id, issue) -> judge id issue |> Option.orElse (outOfOrder id issue) |> Option.map (fun why -> id, why))
                        let byId = Map.ofList bad
                        (ids |> List.choose (fun i -> if List.contains i missing then Some(notFound i) else byId.TryFind i)), None
                    | Some 0, _ -> missingReasons (), Some(if r.Cut then $"`br show`: {Tools.cutWords}" else "`br show` did not print one issue for each id")
                    | Some code, answer ->
                        let searched =
                            match answer with
                            | Some(:? JsonObject as o) ->
                                match o["error"] with
                                | :? JsonObject as e when text e "code" = "ISSUE_NOT_FOUND" -> Some(text e["context"] "searched_id")
                                | _ -> None
                            | _ -> None
                        match searched with
                        | Some id when List.contains id left -> ask (List.filter ((<>) id) left) (id :: missing)
                        | _ -> missingReasons (), Some $"`br show` exited {code}"
                    | None, _ -> missingReasons (), Some(if r.TimedOut then "the tracker call timed out" else defaultArg r.StartError "the tracker call failed")
            // An id that `br` could read as an option is not asked for.
            let wellFormed, malformed = ids |> List.partition isIssueId
            ask wellFormed malformed

/// Write what the tracker said about the issue of a run into `run.tracker` (in `Extra`), and the `tracker_mirror` event.
let recordMirror (tracker: Tracker) (now: DateTime) (taskId: string) (ok: bool) (status: string option) (detail: string) (run: Run) : Run * JournalEvent list =
    let t = JsonObject()
    t["type"] <- JsonValue.Create(tracker.Type)
    t["id"] <- JsonValue.Create(taskId)
    t["mirrored"] <- JsonValue.Create(ok)
    t["detail"] <- JsonValue.Create(detail)
    let extra = run.Extra.DeepClone().AsObject()
    extra["tracker"] <- t
    let r = { run with Extra = extra }
    r,
    [ event now r "tracker_mirror" [ "key", text r.Key; "tracker", text tracker.Type; "task_id", text taskId; "status", (match status with Some s -> text s | None -> null); "ok", JsonValue.Create(ok) ] ]

/// `mirrorTracker` with the time the call may take.
let mirrorTrackerWithin (timeoutMs: int) (tracker: Tracker) (project: string) (now: DateTime) (result: string option) (run: Run) : Run * JournalEvent list =
    match tracker.Type, run.TaskId with
    | "beads", Some taskId ->
        let status, detail =
            try
                match tracker.Exe |> Option.bind Tools.resolveExecutable with
                | None ->
                    let name = defaultArg tracker.Exe "(none in tools.yml)"
                    None, $"tracker CLI {name} not found"
                | Some _ when not (isIssueId taskId) -> None, "it has not the form of a br id"
                | Some _ when timeoutMs <= 0 -> None, "the tracker was not asked: the calls before took too long"
                | Some exe ->
                    let r = Tools.runArgv exe [ "show"; taskId; "--json" ] project timeoutMs
                    match r.ExitCode, parseTrackerStatus r.Output with
                    | Some 0, Some s -> Some s, $"status {s}"
                    | Some 0, None -> None, (if r.Cut then Tools.cutWords else "no status in the tracker output")
                    | Some code, _ -> None, $"show {taskId} exited {code}"
                    | None, _ -> None, (if r.TimedOut then "tracker call timed out" else defaultArg r.StartError "tracker call failed")
            with ex ->
                None, ex.Message
        let ok =
            match status, result with
            | Some s, Some res -> trackerStatusMatches res s
            | Some _, None -> true
            | None, _ -> false
        let fullDetail =
            match result with
            | Some res when not ok && status.IsSome ->
                let expected = if res = "done" then "closed" else "not closed"
                $"{detail}, expected {expected} for result {res}"
            | _ -> detail
        recordMirror tracker now taskId ok status fullDetail run
    | _ -> run, []

/// Check the tracker for a run with a task id: at `run_opened` (`result` None: the task must exist) and
/// at close or fail (`result` Some: its status must match). Writes `run.tracker` (in `Extra`) and returns
/// the `tracker_mirror` event. Skipped (no call) for `none`, other tracker types (D), or no task id.
let mirrorTracker (tracker: Tracker) (project: string) (now: DateTime) (result: string option) (run: Run) : Run * JournalEvent list =
    mirrorTrackerWithin trackerTimeoutMs tracker project now result run

/// What the last tracker check of a run found wrong, for the human (spec 011 T039): the task id and the reason. None when
/// it was in order or not made.
let mirrorProblem (run: Run) : (string * string) option =
    match run.Extra["tracker"] with
    | :? JsonObject as t ->
        let field (k: string) = match t[k] with :? JsonValue as v -> string v | _ -> ""
        match t["mirrored"] with
        | :? JsonValue as v when v.GetValueKind() = System.Text.Json.JsonValueKind.False -> Some(field "id", field "detail")
        | _ -> None
    | _ -> None

let mirrorWarning (run: Run) : string option =
    mirrorProblem run
    |> Option.map (fun (id, detail) -> $"WARN the tracker does not match the run '{run.Key}': task {id}: {detail}. Tell the human; look at it with: br show {id}")

// ---------------------------------------------------------------------------
// Tracking board: `reins runs <session> [--json]`
// ---------------------------------------------------------------------------

/// The repo `step next` put in the run record of a routed card (spec 021 FR-006).
let repoOfRun (r: Run) : string option =
    match r.Extra["repo"] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, id -> Option.ofObj id | _ -> None)
    | _ -> None

type BoardRow =
    { Key: string
      Task: string
      Role: string
      Agent: string
      State: string
      Attempt: int
      Age: string
      /// Spec 021 FR-006: the repo the card is routed to; None in a workspace without repos and for a card of the workspace itself.
      Repo: string option }

type Board =
    { Session: string
      EngineRunId: string
      EngineStatus: string
      Pending: int
      Rows: BoardRow list }

/// "41m", "131m": whole minutes, never negative.
let formatAge (span: TimeSpan) : string =
    let m = int (floor span.TotalMinutes)
    $"{max 0 m}m"

/// Time in the current state: since `closed_at` when there is one, else since `dispatched_at`, else
/// since `opened_at` (the contract shows an age but does not say since when).
let private ageOf (now: DateTime) (r: Run) : string =
    let since = r.ClosedAt |> Option.orElse r.DispatchedAt |> Option.orElse (Some r.OpenedAt)
    match since |> Option.bind parseTime with
    | Some t -> formatAge (now - t)
    | None -> "-"

let private isPending (s: RunState) : bool =
    match s with
    | Opened | Dispatched | Rejected | Stale -> true
    | Closed | Failed | Aborted -> false

/// Engine status from the session twin (`state.json` `workflow.status`), "unknown" when absent.
let private twinStatus (session: string) : string option * string =
    let path = Path.Combine(session, "state.json")
    try
        if File.Exists(path) then
            match JsonNode.Parse(File.ReadAllText(path)) with
            | :? JsonObject as o ->
                match o["workflow"] with
                | :? JsonObject as wf -> strOf wf "run_id", defaultArg (strOf wf "status") "unknown"
                | _ -> None, "unknown"
            | _ -> None, "unknown"
        else
            None, "unknown"
    with _ ->
        None, "unknown"

/// Engine statuses after which no run of the session can still be open.
let private engineFinished = set [ "completed"; "failed"; "aborted"; "cancelled" ]

/// SC-011 (`reins verify --session S`): every `card.json` under `runs/` has a `run.json` whose state
/// is `closed`, `failed`, `stale` or `aborted`, or which is part of the batch still open (`opened`,
/// `dispatched`, `rejected` while the engine run has not finished). Read only: nothing is persisted.
let sessionFindings (session: string) (name: string) (now: DateTime) : Verify.Finding list =
    let make severity message : Verify.Finding = { Check = "SC011"; Severity = severity; Message = message }
    // A card without a run record is a dispatch without a record only when the engine has moved past its
    // step (completed or failed). A refused card, or the open batch, has no run record and passes.
    let engineMovedPast (key: string) : bool =
        try
            let readObj (path: string) =
                if File.Exists(path) then (match JsonNode.Parse(File.ReadAllText(path)) with :? JsonObject as o -> Some o | _ -> None) else None
            let runId =
                readObj (Path.Combine(session, "state.json"))
                |> Option.bind (fun o -> match o["workflow"] with :? JsonObject as wf -> strOf wf "run_id" | _ -> None)
            let stepId =
                readObj (Path.Combine(runDir session key, "card.json")) |> Option.bind (fun c -> strOf c "step_id") |> Option.defaultValue key
            let project = Path.GetDirectoryName(Path.GetDirectoryName(session.TrimEnd(Path.DirectorySeparatorChar)))
            match runId |> Option.bind (fun id -> readObj (Path.Combine(project, ".specify", "workflows", "runs", id, "state.json"))) with
            | Some st ->
                match st["step_results"] with
                | :? JsonObject as sr ->
                    match sr[stepId] with
                    | :? JsonObject as r -> (match strOf r "status" with Some("completed" | "failed") -> true | _ -> false)
                    | _ -> false
                | _ -> false
            | None -> false
        with _ -> false
    if not (Directory.Exists(session)) then
        [ make Verify.Fail $"no session '{name}' ({session})" ]
    else
        let runsDir = Path.Combine(session, "runs")
        let keys =
            if Directory.Exists(runsDir) then
                Directory.GetDirectories(runsDir)
                |> Array.filter (fun d -> File.Exists(Path.Combine(d, "card.json")))
                |> Array.map Path.GetFileName
                |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
                |> Array.toList
            else
                []
        let _, engineStatus = twinStatus session
        let finished = engineFinished.Contains(engineStatus)
        let problems =
            [ for key in keys do
                  match tryReadRun session key with
                  | None when engineMovedPast key -> yield make Verify.Fail $"{key}: card.json has no run.json (dispatch without a run record)"
                  | None -> ()
                  | Some(Error e) -> yield make Verify.Fail $"{key}: {e}"
                  | Some(Ok r) ->
                      match effectiveRunState now (File.Exists(handoffPath session key)) r with
                      | Closed | Failed | Stale | Aborted -> ()
                      | pending when finished ->
                          yield make Verify.Fail $"{key}: run is {stateName pending} but the engine run is {engineStatus}"
                      | _ -> () ]
        match problems with
        | [] ->
            [ make Verify.Pass $"{keys.Length} card(s) under runs/, each with a run record closed, failed, stale or aborted, or in the open batch (engine {engineStatus})" ]
        | ps -> ps

/// E10: runs in engine execution order: by `order` (step order keys, Steps.runOrder), then opened time, then key
/// (a run with no key sorts after those that have one). Stable.
let inExecutionOrder (order: Map<string, int list>) (runs: Run list) : Run list =
    let keyOf (r: Run) = Map.tryFind r.Key order |> Option.defaultValue [ Int32.MaxValue ]
    runs
    |> List.sortWith (fun a b ->
        match compare (keyOf a) (keyOf b) with
        | 0 ->
            match String.CompareOrdinal(a.OpenedAt, b.OpenedAt) with
            | 0 -> String.CompareOrdinal(a.Key, b.Key)
            | c -> c
        | c -> c)

/// Build the board for a session, rows in execution order (`order`, E10). Takes the session lock: a run that just
/// became stale is persisted (state `stale` plus one `run_stale` event) the first time it is seen here.
let rec board (session: string) (name: string) (now: DateTime) : Result<Board * string list, string> =
    boardWith Map.empty session name now

and boardWith (order: Map<string, int list>) (session: string) (name: string) (now: DateTime) : Result<Board * string list, string> =
    withSessionLock session (fun () -> now) lockWaitMs (fun () ->
        let runs, problems = listRuns session
        let runs = inExecutionOrder order runs
        let observed =
            runs
            |> List.map (fun r ->
                let updated, events = observeStale now (File.Exists(handoffPath session r.Key)) r
                if not events.IsEmpty then
                    save session (updated, events) |> ignore
                updated)
        let twinId, status = twinStatus session
        let engineId =
            observed
            |> List.tryPick (fun r -> r.EngineRunId)
            |> Option.orElse twinId
            |> Option.defaultValue "none"
        let rows =
            observed
            |> List.map (fun r ->
                { Key = r.Key
                  Task = defaultArg r.TaskId ""
                  Role = r.Role
                  Agent = r.Agent
                  State = stateName r.State
                  Attempt = r.Attempt
                  Age = ageOf now r
                  Repo = repoOfRun r })
        { Session = name
          EngineRunId = engineId
          EngineStatus = status
          Pending = observed |> List.filter (fun r -> isPending r.State) |> List.length
          Rows = rows },
        problems)

/// A TOON cell: quoted only when it holds a delimiter, a quote, or edge whitespace (empty stays empty).
let private cell (s: string) : string =
    if s.Contains(',') || s.Contains('"') || s <> s.Trim() || s.Contains('\n') then
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\""
    else
        s

/// The board exactly as run-tracking.md shows it.
let renderToon (b: Board) : string =
    let sb = StringBuilder()
    sb.Append($"runs[{b.Rows.Length}]{{key,task,role,agent,state,attempt,age}}:\n") |> ignore
    for r in b.Rows do
        sb.Append($"  {cell r.Key},{cell r.Task},{cell r.Role},{cell r.Agent},{r.State},{r.Attempt},{r.Age}\n") |> ignore
    sb.Append($"engine: {b.EngineRunId} {b.EngineStatus} pending={b.Pending}\n") |> ignore
    sb.ToString()

let renderJson (b: Board) : string =
    let o = JsonObject()
    o["session"] <- JsonValue.Create(b.Session)
    let engine = JsonObject()
    engine["run_id"] <- JsonValue.Create(b.EngineRunId)
    engine["status"] <- JsonValue.Create(b.EngineStatus)
    engine["pending"] <- JsonValue.Create(b.Pending)
    o["engine"] <- engine
    let rows = JsonArray()
    for r in b.Rows do
        let x = JsonObject()
        x["key"] <- JsonValue.Create(r.Key)
        x["task"] <- JsonValue.Create(r.Task)
        x["role"] <- JsonValue.Create(r.Role)
        x["agent"] <- JsonValue.Create(r.Agent)
        x["state"] <- JsonValue.Create(r.State)
        x["attempt"] <- JsonValue.Create(r.Attempt)
        x["age"] <- JsonValue.Create(r.Age)
        r.Repo |> Option.iter (fun id -> x["repo"] <- JsonValue.Create id)
        rows.Add(x)
    o["runs"] <- rows
    lf (o.ToJsonString(PipelineHome.jsonOptions)) + "\n"

let private usage = "usage: reins runs <session> [--target DIR] [--json]"

/// `reins runs <session> [--target DIR] [--json]`. Exit 2: unknown session, bad arguments, or the
/// session lock is held by another writer for more than 5 s.
let rec runCli (args: string list) : int = runCliWith (fun _ -> Map.empty) (fun _ _ -> []) args

/// `runCli` with the step order of a session directory (Steps.runOrder, which compiles after this module; E10) and the WARN
/// lines of a project and session (Usage.limitWarnings, spec 020 FR-036), which go to stderr as the others do.
and runCliWith (orderOf: string -> Map<string, int list>) (warningsOf: string -> string -> string list) (args: string list) : int =
    let mutable target = Directory.GetCurrentDirectory()
    let mutable asJson = false
    let mutable session: string option = None
    let mutable bad: string option = None
    let rec parse (xs: string list) =
        match xs with
        | [] -> ()
        | "--json" :: tail -> asJson <- true; parse tail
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
                match boardWith (orderOf dir) dir name DateTime.UtcNow with
                | Error msg ->
                    eprintfn "ERROR %s" msg
                    2
                | Ok(b, problems) ->
                    Console.Out.Write(if asJson then renderJson b else renderToon b)
                    for p in problems do eprintfn "WARN unreadable run record: %s" p
                    for w in warningsOf target name do eprintfn "%s" w
                    0
        with ex ->
            eprintfn "ERROR %s" ex.Message
            2
