module Agentic.Tool.HubData

// The hub document behind `reins dashboard` (spec 020 FR-001 to FR-015, contracts/hub-json.md): every registered
// workspace with its repos, sessions, gate decisions and what waits for the human.
//
// Read-only: no file is written and no session lock is taken. The only processes started are the git reads of
// `Repos.gitState`. What cannot be read becomes a line in `problems` where it happened (FR-013), and work that may hang
// (a volume that is gone, a slow repo) has a time budget, so the document always arrives.

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

// ---------------------------------------------------------------------------
// JSON and time
// ---------------------------------------------------------------------------

let private text (s: string) : JsonNode | null = JsonValue.Create s
let private optText (s: string option) : JsonNode | null = match s with Some v -> JsonValue.Create v | None -> null
let private number (n: int) : JsonNode | null = JsonValue.Create n
let private flag (b: bool) : JsonNode | null = JsonValue.Create b

let private array (items: (JsonNode | null) seq) : JsonArray =
    let a = JsonArray()
    for i in items do a.Add i
    a

let private texts (items: string seq) : JsonArray = items |> Seq.map text |> array

let private object (fields: (string * (JsonNode | null)) list) : JsonObject =
    let o = JsonObject()
    for (k, v) in fields do o[k] <- v
    o

let private objects (items: JsonObject list) : JsonNode | null = items |> List.map (fun o -> o :> JsonNode | null) |> array :> (JsonNode | null)

let private asString (n: JsonNode | null) : string option =
    match n with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> s |> Option.ofObj |> Option.filter (fun x -> x.Trim() <> "")
        | _ -> None
    | _ -> None

let private strOf (o: JsonObject) (key: string) : string option = asString o[key]
let private objOf (o: JsonObject) (key: string) : JsonObject option = match o[key] with :? JsonObject as x -> Some x | _ -> None

let private stringsOf (o: JsonObject) (key: string) : string list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose asString |> Seq.toList
    | _ -> []

let private objectsOf (o: JsonObject) (key: string) : JsonObject list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonObject as x -> Some x | _ -> None) |> Seq.toList
    | _ -> []

let private parseTime (s: string) : DateTime option =
    match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AdjustToUniversal ||| Globalization.DateTimeStyles.AssumeUniversal) with
    | true, d -> Some d
    | _ -> None

let private optTime (t: DateTime option) : JsonNode | null = t |> Option.map Runs.utcStamp |> optText

/// Runs `f`; an exception becomes a line in `problems` and gives `fallback`.
let private attempt (problems: ResizeArray<string>) (what: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        problems.Add $"{what}: {ex.Message}"
        fallback

// ---------------------------------------------------------------------------
// Identity and place of a workspace
// ---------------------------------------------------------------------------

/// `Workspace.id`: the first 12 hex characters of SHA-256 of the path as the registry keeps it.
let workspaceId (path: string) : string =
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Registry.normalizePath path))).ToLowerInvariant().Substring(0, 12)

let private realPath (path: string) : string option = try Some(PathSafety.realPath path) with _ -> None

/// The temporary folders of this machine, links resolved.
let systemTemporaryRoots () : string list =
    let env (name: string) = Environment.GetEnvironmentVariable name |> Option.ofObj |> Option.filter (fun v -> v.Trim() <> "")
    let known =
        if OperatingSystem.IsWindows() then
            [ env "TEMP"
              env "TMP"
              env "LOCALAPPDATA" |> Option.map (fun d -> Path.Combine(d, "Temp"))
              env "SystemRoot" |> Option.map (fun d -> Path.Combine(d, "Temp")) ]
            |> List.choose id
        else
            [ "/tmp"; "/private/tmp"; "/var/folders" ]
    Path.GetTempPath() :: known |> List.choose realPath |> List.distinct

/// FR-014: `path` (links resolved) is a temporary folder or below one.
let isTemporary (roots: string list) (path: string) : bool = roots |> List.exists (fun r -> PathSafety.isUnder r path)

// ---------------------------------------------------------------------------
// Which repo a step belongs to (FR-002, FR-003)
// ---------------------------------------------------------------------------

/// The id of an install without a repo table: the workspace folder itself.
let selfRepo = "."

/// The one listed repo the declared files lie in, as the card of the step is routed (021 FR-006): files of the workspace
/// itself (`specs/`, `docs/`) do not count as a repo. None for no repo and for several.
let repoOfFiles (root: string) (repos: Repos.Repo list) (files: string list) : string option =
    match Routing.routeOf root (repos |> List.filter (fun r -> (Repos.pathProblem r.Path).IsNone)) files with
    | Routing.Repo r -> Some r.Id
    | _ -> None

// ---------------------------------------------------------------------------
// Status (FR-007, FR-010, FR-011)
// ---------------------------------------------------------------------------

type Rollup =
    | Unavailable
    | Failed
    | WaitingOnGate
    | InProgress
    | Idle

let rollupName (r: Rollup) : string =
    match r with
    | Unavailable -> "unavailable"
    | Failed -> "failed"
    | WaitingOnGate -> "waiting_on_gate"
    | InProgress -> "in_progress"
    | Idle -> "idle"

/// The first that applies, in the order of FR-010 (the order of the cases).
let firstOf (states: Rollup list) : Rollup = if states.IsEmpty then Idle else List.min states

/// What a session adds to the status of its workspace.
let sessionRollup (status: string) : Rollup =
    match status with
    | "failed" | "refused" -> Failed
    | "waiting_on_gate" -> WaitingOnGate
    | "in_progress" -> InProgress
    | _ -> Idle

// ---------------------------------------------------------------------------
// One session
// ---------------------------------------------------------------------------

type private Item =
    { Kind: string
      ItemRepo: string option
      ItemSession: string
      Key: string option
      Since: DateTime option
      Answer: string option
      Detail: string option
      /// What is asked, how to answer it (words or a command), and what stands still until then (spec 022 FR-006).
      Asked: string
      How: string
      Blocks: string
      /// Tells the item from a later one of the same gate or step: the engine run and the review round.
      Which: string
      Folder: string }

type private SessionFacts =
    { Name: string
      Json: JsonObject
      Status: string
      /// Idle for a legacy session, whatever its old engine run says.
      Rollup: Rollup
      Legacy: bool
      Secrets: int
      UpdatedAt: DateTime option
      /// Open cards: repo, key, state. Empty unless the session is live.
      Current: (string option * string * string) list
      /// Repo and state of each step that counts for a repo status.
      Routed: (string * Rollup) list
      Items: Item list
      /// What the agents spent, and the repo of a card (spec 020 stage 2).
      Usage: UsageView.SessionUsage * (Usage.RunUsage -> string option) }

/// Every field of a snapshot session with its value for "not known": an unreadable session still has them all.
let private sessionDefaults () : (string * (JsonNode | null)) list =
    [ "session", text ""; "status", text "none"; "session_status", null; "workflow_id", null; "engine_run_id", null; "engine_status", null
      "twin_status", null; "engine_error", null; "lock", text "none"; "attest", null; "legacy", flag false; "ended", null
      "current", array []; "steps", array []; "gates", array []; "secret_events", array []; "report", flag false; "runs_total", number 0
      "problems", array []; "updated_at", null; "repos", array []; "copy", null; "review", null; "usage", UsageView.sessionJson UsageLimits.noLimits UsageView.noUsage
      "tasks", null ]

/// The newest change of a session: the times it recorded, and its files (the report, the usage and the locks are no activity).
let private sessionChanged (folder: string) (view: RunView.SessionView) : DateTime option =
    let recorded =
        [ for e in view.Events do yield e.At
          for r in view.Runs do
              yield r.OpenedAt
              yield! Option.toList r.DispatchedAt
              yield! Option.toList r.ClosedAt
          match view.Lock with
          | Some l ->
              for g in l.Ledger do yield g.At
              for g in l.OpenGates do yield g.IssuedAt
          | None -> ()
          yield! objOf view.Json "ended" |> Option.bind (fun e -> strOf e "at") |> Option.toList
          for g in objectsOf view.Json "gates" do yield! Option.toList (strOf g "answer_at") ]
        |> List.choose parseTime
    let files =
        try
            Directory.GetFiles folder
            |> Array.filter (fun f -> match Path.GetFileName f with "report.md" | ".lock" | ".DS_Store" | "usage.json" | ".usage.lock" -> false | _ -> true)
            |> Array.map File.GetLastWriteTimeUtc
            |> Array.toList
        with _ -> []
    match recorded @ files with
    | [] -> (try Some(Directory.GetLastWriteTimeUtc folder) with _ -> None)
    | times -> Some(List.max times)

/// The repo of each run record: the one its card was routed to, else (a run from before routing) from the declared files on its card. Without a listed repo everything is the workspace's.
let private routes (root: string) (repos: Repos.Repo list) (folder: string) (runs: Runs.Run list) (problems: ResizeArray<string>) : Map<string, string> =
    if repos.IsEmpty then runs |> List.map (fun r -> r.Key, selfRepo) |> Map.ofList
    else
        runs
        |> List.choose (fun r ->
            match Runs.repoOfRun r |> Option.filter (fun id -> repos |> List.exists (fun x -> x.Id = id)) with
            | Some id -> Some(r.Key, id)
            | None ->
            attempt problems $"card of step {r.Key}" None (fun () ->
                let card = Path.Combine(Runs.runDir folder r.Key, "card.json")
                if not (File.Exists card) then None
                else
                    match JsonNode.Parse(File.ReadAllText card) with
                    | :? JsonObject as c -> repoOfFiles root repos (Steps.cardDeclaredFiles c) |> Option.map (fun id -> r.Key, id)
                    | _ -> None))
        |> Map.ofList

/// FR-012: what one session needs from the human. Only a run that is live, waiting or stopped asks for something.
let private itemsOf (folder: string) (review: JsonObject option) (name: string) (status: string) (view: RunView.SessionView) (repoOf: string -> string option) (gateRepo: string option) (changed: DateTime option) : Item list =
    let o = view.Json
    let run = strOf o "engine_run_id" |> Option.defaultValue ""
    let lane = strOf o "workflow_id" |> Option.map (fun w -> $" ({w})") |> Option.defaultValue ""
    let item =
        { Kind = ""; ItemRepo = gateRepo; ItemSession = name; Key = None; Since = None; Answer = None; Detail = None
          Asked = ""; How = ""; Blocks = $"the session{lane}"; Which = run; Folder = folder }
    let firstLine (s: string) =
        let l = HandoffRules.oneLine((s.Trim().Split '\n')[0])
        if l.Length > 160 then l.Substring(0, 157) + "..." else l
    let reviewItem (r: JsonObject) (approveWords: string) (item: Item) : Item =
        let round = r["round"].ToString()
        let files = match r["parts_total"] with :? JsonValue as n -> " (" + ReviewParts.counted (n.GetValue<int>()) "file" + ")" | _ -> ""
        let yes (key: string) = match r[key] with :? JsonValue as v -> v.GetValueKind() = JsonValueKind.True | _ -> false
        // the round as it stands: waiting for an answer, with one that does not count, approved, or with changes; the number of files is no other question
        let stands = strOf r "verdict" |> Option.orElseWith (fun () -> strOf r "verdict_problem" |> Option.bind (fun _ -> strOf r "verdict_from"))
        let item = { item with Which = $"""{run} {round} {defaultArg stands ""}""" }
        match strOf r "verdict" with
        | None
        | Some "unread" as verdict ->
            let asked = match r["unread"] with :? JsonValue as n when verdict.IsSome -> $"""review round {round}: {ReviewParts.counted (n.GetValue<int>()) "file"} unread""" | _ -> $"review round {round}{files}"
            { item with
                // the answer that was given does not count
                Asked = (if verdict.IsNone && (strOf r "verdict_problem").IsSome then $"answer review round {round} again: the answer to it does not count" else asked)
                // since the round waits: an answer that leaves files open makes it no younger, and the queue is oldest first
                Since = [ item.Since; strOf r "opened_at" |> Option.bind parseTime ] |> List.choose id |> List.sort |> List.tryLast
                Answer = (if yes "answer_waiting" then Some "review" else item.Answer)
                How =
                    let waits = ReviewStore.latestRound folder name |> Result.toOption
                    let number = waits |> Option.map (fun r -> r.Round) |> Option.defaultValue 0
                    let signedBefore = waits |> Option.exists (fun r -> (ReviewStore.provenBefore "chat" folder name r).IsSome)
                    let sign = waits |> Option.map (ReviewStore.signWord folder name) |> Option.defaultValue ""
                    if (ReviewStore.newRoundOnly folder name number).IsSome then $"in the chat of the session: let the agent run reins review open {name}, then answer the new round"
                    elif (ReviewStore.fromRecordCommand folder name number).IsSome then $"in a terminal, to put your signed answer back: {(ReviewStore.fromRecordCommand folder name number).Value}"
                    elif strOf o "attest" = Some RunGuard.attestHook && not signedBefore then
                        $"in the chat of the session: ask for reins review parts {name}, then answer in one message that starts with the line review"
                    else $"in a terminal: reins review parts {name}, then reins review answer {name} --round {round} -{sign}" }
        | Some "approved" -> { item with Asked = $"pass the gate: review round {round} is approved"; How = approveWords }
        | Some _ when yes "limit_reached" ->
            { item with
                Asked = $"review round {round} asks for changes, and the lane allows no more rounds"
                Which = item.Which + " limit"
                How = $"for one more round, in a terminal: reins review more {name}; to end the run, {approveWords}" }
        | Some v ->
            { item with
                Asked = $"review round {round} asks for changes"
                Answer = item.Answer |> Option.orElse (Some v)
                How = $"in the chat of the session: let the agent run reins step next {name}; the gate card says what comes next" }
    let engineStopped = match strOf o "engine_status" with Some("failed" | "aborted") -> true | _ -> false
    let gates () =
        view.OpenGates
        |> List.map (fun g ->
            let answer = objectsOf o "gates" |> List.tryFind (fun x -> strOf x "gate" = Some g.Gate) |> Option.bind (fun x -> strOf x "answer_recorded")
            let info = view.Workflow |> Option.bind (fun wf -> Steps.gateInfo wf g.Gate)
            let options = match g.Options with [] -> [ "approve"; "reject" ] | xs -> xs
            let words = $"""in the chat of the session: {String.Join(" | ", options)}"""
            let gate =
                { item with
                    Kind = "gate"; Key = Some g.Gate; Since = parseTime g.IssuedAt; Answer = answer
                    Asked = (match info |> Option.map (fun i -> firstLine i.Message) with Some m when m <> "" -> m | _ -> $"answer gate {g.Gate}")
                    How = words }
            // a round of this run, or approve is refused
            let opened () = match ReviewStore.rounds folder name with [] -> false | rounds -> not (ReviewStore.fromEarlierRun folder name (List.last rounds))
            match info |> Option.bind (fun i -> i.VerdictFile), review with
            | Some "review", _ when not (opened ()) ->
                { gate with How = $"in the chat of the session: let the agent run reins review open {name}, then answer the review; approve is refused before that" }
            | Some "review", Some r -> reviewItem r words gate
            | _ -> gate)
    match status with
    | "refused" ->
        [ { item with
              Kind = "refused"
              Asked = "the tool does not go on with this run"
              How = $"in a terminal: reins runs {name}"
              Since = view.Lock |> Option.bind (fun l -> parseTime l.CreatedAt)
              Detail = view.Lock |> Option.bind (fun l -> l.Reason) } ]
    | "failed" ->
        let refusedAt (key: string) =
            view.Events |> List.filter (fun e -> (e.Type = "run_failed" || e.Type = "handoff_rejected") && strOf e.Payload "key" = Some key) |> List.tryLast |> Option.map (fun e -> e.At)
        let overtaken =
            let over = ReviewParts.overtaken folder name
            view.Runs |> List.filter over |> List.map (fun r -> r.Key) |> Set.ofList
        let steps =
            objectsOf o "steps"
            |> List.filter (fun s -> strOf s "state" = Some "failed" && not (strOf s "key" |> Option.exists overtaken.Contains))
            |> List.map (fun s ->
                let key = strOf s "key" |> Option.defaultValue ""
                let since = [ strOf s "closed_at"; refusedAt key; strOf s "dispatched_at"; strOf s "opened_at" ] |> List.tryPick (fun t -> t |> Option.bind parseTime)
                { item with
                    Kind = "failed"; ItemRepo = repoOf key; Key = Some key; Since = since; Detail = strOf s "error"
                    // failed again after a retry: another failure
                    Which = $"""{run} {strOf s "closed_at" |> Option.orElse (refusedAt key) |> Option.defaultValue ""}"""
                    Asked = $"step {key} failed"
                    How = $"put the cause right, then in a terminal: reins step next {name} --retry {key}"
                    Blocks = (if engineStopped then item.Blocks else $"step {key} and what comes after it") })
        match steps with
        | [] ->
            let why = strOf o "engine_error" |> Option.orElse (strOf o "engine_status" |> Option.map (fun s -> $"the engine run is {s}"))
            [ { item with Kind = "failed"; Since = changed; Detail = why; Asked = "the run failed"; How = $"in a terminal: reins runs {name}" } ]
        | failed when engineStopped -> failed
        | failed -> failed @ gates () // a gate next to a failed step still waits
    | "waiting_on_gate" -> gates ()
    | _ -> []

/// Spec 023 FR-006: the sessions of cards that need the human.
let private sessionItems (folder: string) (name: string) (view: RunView.SessionView) (repoOf: string -> string option) (now: DateTime) : Item list =
    let quiet = lazy (RunView.staleAfter folder)
    [ for (key, s) in view.CardSessions do
          if not (File.Exists(Runs.handoffPath (Runs.sessionDir folder name) key)) then
              match StepSessions.asks name key quiet.Value s now with
              | Some(asked, how) ->
                  let mark = view.Runs |> List.tryFind (fun r -> r.Key = key) |> Option.bind (Attempts.currentMark >> fst) |> Option.defaultValue ""
                  { Kind = "session"; ItemRepo = repoOf key; ItemSession = name; Key = Some key; Since = s.Since; Answer = None; Detail = None
                    Asked = asked; How = how; Blocks = $"step {key} and what comes after it"
                    // the next question of the same session is another one
                    Which = $"""{mark} {StepSessions.stateName s.State} {s.Since |> Option.map Runs.utcStamp |> Option.defaultValue ""}"""; Folder = folder }
              | None -> () ]

/// What the tracker of a workspace says about the order of its issues. Read once for all its sessions, and only when a plan asks.
let private ordersOf (root: string) (tracker: string option) : Lazy<PlanTasks.Orders> =
    lazy (if tracker = Some "beads" then PlanTasks.trackerOrders root else PlanTasks.noOrders)

let private trackerIn (manifest: JsonObject) : string option = objOf manifest "tracker" |> Option.bind (fun t -> strOf t "type")

/// `Session.tasks` (FR-037): None without an accepted plan in the current engine run. Throws when that plan cannot be read.
let private tasksOf (root: string) (repos: Repos.Repo list) (orders: Lazy<PlanTasks.Orders>) (folder: string) (view: RunView.SessionView) (review: JsonObject option) (repoOf: string -> string option) (problems: ResizeArray<string>) : JsonObject list option =
    let o = view.Json
    let runId = strOf o "engine_run_id"
    let runs = if runId.IsNone then [] else view.Runs |> List.filter (fun r -> r.EngineRunId = runId)
    // the definition of the run says what a card is for; the card itself does when that is gone
    let card (key: string) = Settings.tryParseObject (Path.Combine(Runs.runDir folder key, "card.json"))
    let handsOverTasks (r: Runs.Run) =
        match view.Workflow with
        | Some wf -> List.contains "parallel_tasks" (Steps.stepConfig wf r.StepId).RequiredOutputs
        | None -> card r.Key |> Option.exists (fun c -> List.contains "parallel_tasks" (stringsOf c "required_outputs"))
    let isDiagnose (r: Runs.Run) =
        match view.Workflow with
        | Some wf -> (Steps.stepConfig wf r.StepId).Diagnose
        | None -> card r.Key |> Option.exists IssueLifecycle.isDiagnose
    match runs |> List.filter (fun r -> r.State = RunState.Closed && handsOverTasks r) |> List.tryLast with
    | None -> None
    | Some plan ->
    let handoff =
        match JsonNode.Parse(Registry.readShared (Runs.handoffPath folder plan.Key)) with
        | :? JsonObject as h -> h
        | _ -> failwith $"the handoff of {plan.Key} is not a JSON object"
    if not (match handoff["accepted"] with :? JsonValue as v -> v.GetValueKind() = JsonValueKind.True | _ -> false) then None
    else
        let items = match PlanTasks.itemsOf handoff with Ok items -> items | Error why -> failwith $"the handoff of {plan.Key}: {why}"
        let cards =
            runs
            |> List.choose (fun r -> r.TaskId |> Option.map (fun id -> id, (r, ({ Implements = r.Role = "implement" && not (isDiagnose r); State = r.State }: PlanTasks.Card))))
            |> List.groupBy fst
            |> List.map (fun (id, xs) -> id, List.map snd xs)
            |> Map.ofList
        let cardsOf (id: string) = cards.TryFind id |> Option.defaultValue []
        let isDone (id: string) = PlanTasks.isAccepted (cardsOf id |> List.map snd)
        let reviewGate = view.Workflow |> Option.bind Steps.reviewGateId
        let stand: PlanTasks.Stand =
            { HasReview = (if view.Workflow.IsSome then reviewGate.IsSome else review.IsSome)
              Approved =
                (reviewGate.IsSome && objectsOf o "gates" |> List.exists (fun g -> strOf g "gate" = reviewGate && strOf g "state" = Some "approved"))
                || (match review with
                    | Some r when strOf r "verdict" = Some "approved" -> not (ReviewStore.fromEarlierRun root (Path.GetFileName folder |> string) (r["round"].GetValue<int>()))
                    | _ -> false)
              Completed = strOf o "engine_status" = Some "completed" || strOf o "status" = Some "completed" }
        let tracker = if items.Length < 2 then PlanTasks.noOrders else attempt problems "order of the tasks" PlanTasks.noOrders (fun () -> orders.Value)
        if tracker.Cut then problems.Add "order of the tasks: the export of the tracker is too long, only its first part was read"
        let held = parseTime plan.OpenedAt |> Option.map (fun t -> PlanTasks.heldSince t view.Events) |> Option.defaultValue Map.empty
        let lookUp (m: Map<string, 'a list>) (id: string) = m.TryFind id |> Option.defaultValue []
        Some
            [ for item in items ->
                  let own = cardsOf item.Id
                  let waits = PlanTasks.waitsOf items (lookUp tracker.Of) (lookUp held) item.Id |> List.map (fun (id, why) -> id, why, not (isDone id))
                  let repo =
                      if repos.IsEmpty then Some selfRepo
                      else
                          own
                          |> List.tryPick (fun (r, c) -> if c.Implements then repoOf r.Key else None)
                          // an entry that would be refused is not looked up on disk
                          |> Option.orElseWith (fun () -> repoOfFiles root repos (item.Files |> List.filter (fun f -> (HandoffRules.fileEntryProblem f).IsNone)))
                  object
                      [ "id", text item.Id
                        "title", text item.Title
                        "files", texts item.Files
                        "repo", optText repo
                        "work_kind", optText item.WorkKind
                        "state", text (PlanTasks.stateOf stand (waits |> List.exists (fun (_, _, isOpen) -> isOpen)) (List.map snd own))
                        "waits_for", waits |> List.map (fun (id, why, isOpen) -> object [ "id", text id; "why", text (PlanTasks.whyName why); "open", flag isOpen ]) |> objects
                        "keys", texts (own |> List.map (fun (r, _) -> r.Key)) ] ]

let private readSession (root: string) (repos: Repos.Repo list) (limits: UsageLimits.Limits) (orders: Lazy<PlanTasks.Orders>) (now: DateTime) (name: string) : SessionFacts =
    let folder = Runs.sessionDir root name
    let view = RunView.read root name now
    let o = view.Json
    let problems = ResizeArray(stringsOf o "problems")
    for (key, value) in sessionDefaults () do
        if not (o.ContainsKey key) then o[key] <- value
    let gateRepo = if repos.IsEmpty then Some selfRepo else None
    let byKey = attempt problems "repos of the steps" Map.empty (fun () -> routes root repos folder view.Runs problems)
    let status = strOf o "status" |> Option.defaultValue "none"
    // The lane format from before agent steps: its engine run may say `paused` for ever, and nothing is running.
    let oldLane = match o["legacy"] with :? JsonValue as v -> v.GetValueKind() = JsonValueKind.True | _ -> false
    let rollup = if oldLane then Idle else sessionRollup status
    let steps = objectsOf o "steps"
    let cards = objectsOf o "current"
    let repoOfCard (c: JsonObject) = if strOf c "kind" = Some "gate" then gateRepo else strOf c "key" |> Option.bind byKey.TryFind
    for s in steps do s["repo"] <- strOf s "key" |> Option.bind byKey.TryFind |> optText
    for c in cards do c["repo"] <- optText (repoOfCard c)
    let named = List.map (fun s -> strOf s "repo") steps @ List.map (fun c -> strOf c "repo") cards |> List.choose id |> Set.ofList
    let ordered = if repos.IsEmpty then [ selfRepo ] else repos |> List.map (fun r -> r.Id) |> List.distinct
    o["repos"] <- texts (ordered |> List.filter named.Contains)
    let review = attempt problems "review" None (fun () -> ReviewParts.recorded root name (strOf o "workflow_id" |> Option.defaultValue ""))
    o["review"] <- Option.toObj review
    let changed = attempt problems "time of the last change" None (fun () -> sessionChanged folder view)
    o["updated_at"] <- optTime changed
    let current =
        if rollup = Idle then []
        else cards |> List.map (fun c -> strOf c "repo", defaultArg (strOf c "key") "", defaultArg (strOf c "state") "")
    // Nothing goes on in a run the tool refuses or the engine ended: an open step there is stuck, not in progress.
    let stuck = status = "refused" || (match strOf o "engine_status" with Some("failed" | "aborted") -> true | _ -> false)
    let routed =
        if rollup = Idle then []
        else
            [ for (repo, _, _) in current do
                  match repo with
                  | Some r -> yield r, (if stuck then Failed else InProgress)
                  | None -> ()
              for s in steps do
                  if strOf s "state" = Some "failed" then
                      match strOf s "repo" with
                      | Some r -> yield r, Failed
                      | None -> () ]
    let used = attempt problems "usage" UsageView.noUsage (fun () -> UsageView.sessionUsage folder view.Runs)
    for s in steps do s["usage"] <- strOf s "key" |> Option.map (UsageView.stepJson used) |> Option.toObj
    o["usage"] <- UsageView.sessionJson limits used
    o["tasks"] <- (match attempt problems "tasks of the plan" None (fun () -> tasksOf root repos orders folder view review byKey.TryFind problems) with Some tasks -> objects tasks | None -> null)
    let overLimit () =
        match Usage.overLimits limits used.Document with
        | [] -> []
        | over ->
            [ { Kind = "usage_limit"; ItemRepo = gateRepo; ItemSession = name; Key = None; Since = used.CollectedAt |> Option.bind parseTime; Answer = None
                Detail = Some(String.Join("; ", over)); Asked = "a warning: the session is over a usage limit"; How = "nothing to answer"; Blocks = "nothing"; Which = ""; Folder = root } ]
    let items =
        if rollup = Idle then []
        else attempt problems "attention" [] (fun () -> itemsOf root review name status view byKey.TryFind gateRepo changed)
             @ (if stuck then [] else attempt problems "sessions of cards" [] (fun () -> sessionItems root name view byKey.TryFind now))
             @ attempt problems "usage limits" [] overLimit
    // An earlier engine run has no step in the document: its card says the repo itself.
    let repoOfUsage (r: Usage.RunUsage) = (if r.Archive.IsNone then byKey.TryFind r.Key else None) |> Option.orElse r.Repo |> Option.orElse gateRepo
    o["problems"] <- texts problems
    { Name = name
      Json = o
      Status = status
      Rollup = rollup
      Legacy = oldLane || (status = "none" && (strOf o "session_status").IsSome)
      Secrets = (objectsOf o "secret_events").Length
      UpdatedAt = changed
      Current = current
      Routed = routed
      Items = items
      Usage = used, repoOfUsage }

/// A session that raised: every field, and the reason.
let private brokenSession (name: string) (reason: string) : SessionFacts =
    let o = object (sessionDefaults ())
    o["session"] <- text name
    o["problems"] <- texts [ reason ]
    { Name = name; Json = o; Status = "none"; Rollup = Idle; Legacy = false; Secrets = 0; UpdatedAt = None; Current = []; Routed = []; Items = []; Usage = UsageView.noUsage, (fun _ -> None) }

// ---------------------------------------------------------------------------
// Items the human put off (spec 022 FR-007): `runs/queue.json` of the per-user state
// ---------------------------------------------------------------------------

/// A mark on an item. It hides nothing and answers nothing.
type Later =
    { Until: DateTime option
      Note: string
      At: DateTime }

let laterPath () : string = Path.Combine(Registry.userRunsDirectory (), "queue.json")

/// The marks by item. A file that cannot be read holds none: the items are shown all the same.
let readLater () : Map<string, Later> =
    try
        if not (File.Exists(laterPath ())) then Map.empty
        else
            match JsonNode.Parse(Registry.readShared (laterPath ())) with
            | :? JsonObject as o ->
                [ for KeyValue(id, n) in o do
                      match n with
                      | :? JsonObject as x -> id, { Until = strOf x "until" |> Option.bind parseTime; Note = strOf x "note" |> Option.defaultValue ""; At = strOf x "at" |> Option.bind parseTime |> Option.defaultValue DateTime.MinValue }
                      | _ -> () ]
                |> Map.ofList
            | _ -> Map.empty
    with _ -> Map.empty

/// A mark whose time has come, or that is older than 90 days, is none any more.
let private inForce (now: DateTime) (l: Later) : bool = l.Until |> Option.forall (fun t -> t > now) && now - l.At < TimeSpan.FromDays 90.0

let private laterJson (l: Later) : JsonObject =
    object [ "until", optTime l.Until; "note", optText (if l.Note = "" then None else Some l.Note); "at", optTime (Some l.At) ]

/// Marks one item; marks that are over go. Error, and nothing written, when the marks are there and cannot be read.
let putOff (id: string) (mark: Later) (now: DateTime) : Result<unit, string> =
    let path = laterPath ()
    let add () =
        match Settings.readObject path with
        | Settings.JsonFile.Unreadable why -> Error $"{path} cannot be read ({why}); it holds what was put off before. Correct the file, or move it away to begin anew"
        | _ ->
            let marks = readLater () |> Map.filter (fun _ l -> inForce now l) |> Map.add id mark
            Registry.writeUserState path ((object [ for KeyValue(k, l) in marks -> k, laterJson l :> JsonNode | null ]).ToJsonString PipelineHome.jsonOptions + "\n")
    match Registry.withUserStateLock (path + ".lock") 5000 add with
    | Ok(Some r) -> r
    | Ok None -> Error "another command is writing the marks; try again"
    | Error e -> Error e

/// The same for an item as long as it asks the same question.
let private itemId (workspace: string) (i: Item) : string =
    let text = String.Join("\n", [ workspace; i.ItemSession; i.Kind; defaultArg i.Key ""; i.Which ])
    (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes text))).Substring(0, 8).ToLowerInvariant()

// ---------------------------------------------------------------------------
// One workspace, everything but git and the links between workspaces
// ---------------------------------------------------------------------------

type private RepoFacts =
    { Id: string
      RepoPath: string
      Role: string option
      RepoPacks: string list
      DependsOn: string list
      Folder: string
      Exists: bool
      RepoRealPath: string option
      RepoProblems: string list }

type private WorkspaceFacts =
    { RealPath: string option
      Availability: string
      ManifestName: string option
      Host: string list
      Tracker: string option
      Packs: string list
      Agents: string list
      Dispatch: string option
      SpecKit: string option
      Constitution: bool
      Vision: string option
      Shared: string list
      PerAgent: (string * string list) list
      Custom: string list
      Decisions: GateRecords.Decision list
      /// Empty when the folder is not there.
      Repos: RepoFacts list
      Sessions: SessionFacts list
      Limits: UsageLimits.Limits
      /// Spec 025.
      LaneOnly: bool
      Bypasses: (LaneOnly.Record * LaneOnly.Bypass) list
      /// The folders of the root's linked worktrees; not looked at yet.
      Worktrees: string list
      /// The workspace this folder is a session copy of.
      CopyOf: string option
      WorkspaceProblems: string list }

/// A session copy of a workspace (spec 021, FR-028). `Parts`: its repos, "" for the root's own worktree.
type private CopyFacts =
    { Copy: Worktree.Copy
      Parts: string list
      CopySessions: SessionFacts list }

let private noFacts (problem: string) : WorkspaceFacts =
    { RealPath = None; Availability = "path_unavailable"; ManifestName = None; Host = []; Tracker = None; Packs = []; Agents = []; Dispatch = None
      SpecKit = None; Constitution = false; Vision = None; Shared = []; PerAgent = []; Custom = []; Decisions = []; Repos = []; Sessions = []; Limits = UsageLimits.noLimits; LaneOnly = false; Bypasses = []; Worktrees = []; CopyOf = None
      WorkspaceProblems = [ problem ] }

let private folderNames (dir: string) : string list =
    if not (Directory.Exists dir) then []
    else
        Directory.GetDirectories dir
        |> Array.map (fun d -> string (Path.GetFileName d))
        |> Array.filter (fun n -> not (n.StartsWith '.'))
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList

/// The vision line of `PROJECT.md` (its first 40 lines): `Vision: ...`, or the first text below a `Vision` heading.
let private visionOf (root: string) : string option =
    let file = Path.Combine(root, "PROJECT.md")
    if not (File.Exists file) then None
    else
        let lines = File.ReadLines file |> Seq.truncate 40 |> Seq.map (fun l -> l.Trim()) |> Seq.toList
        let rec find (rest: string list) =
            match rest with
            | [] -> None
            | l :: tail ->
                let m = Regex.Match(l, @"^(#+\s*)?vision\s*(?<colon>:)?\s*(?<text>.*)$", RegexOptions.IgnoreCase)
                let heading = m.Groups[1].Success
                if not m.Success || not (heading || m.Groups["colon"].Success) then find tail
                elif m.Groups["text"].Value <> "" then Some m.Groups["text"].Value
                else
                    match tail |> List.tryFind (fun t -> t <> "") with
                    | Some t when not (t.StartsWith '#') -> Some t
                    | _ -> Some "Vision"
        find lines

/// The manifest: None when there is none, Error when it is not a JSON object.
let private readManifest (root: string) : Result<JsonObject option, string> =
    let file = Repos.manifestPath root
    if not (File.Exists file) then Ok None
    else
        try
            match JsonNode.Parse(File.ReadAllText file, documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)) with
            | :? JsonObject as o ->
                o.Count |> ignore // a key given twice is only found when the object is read
                Ok(Some o)
            | _ -> Error "it is not a JSON object"
        with ex -> Error ex.Message

let private newestFirst (a: SessionFacts) (b: SessionFacts) : int =
    match compare b.UpdatedAt a.UpdatedAt with
    | 0 -> String.CompareOrdinal(b.Name, a.Name)
    | c -> c

/// The sessions of one copy, read in its folder: their run locks and records lie there. None: no session copy.
let private readCopy (now: DateTime) (root: string) (folder: string) : CopyFacts option =
    Worktree.copyAt root folder
    |> Option.map (fun copy ->
        if copy.Problem.IsSome then { Copy = copy; Parts = []; CopySessions = [] }
        else
            let manifest = Settings.tryParseObject (Repos.manifestPath folder)
            let limits = (try fst (UsageLimits.limitsOf manifest) with _ -> UsageLimits.noLimits)
            let orders = ordersOf folder (try Option.bind trackerIn manifest with _ -> None)
            let repos = Repos.listed folder
            { Copy = copy
              Parts = "" :: Worktree.partsOf root folder
              CopySessions =
                Worktree.ownSessions root copy
                |> List.map (fun name ->
                    let s = try readSession folder repos limits orders now name with ex -> brokenSession name ex.Message
                    s.Json["copy"] <- text folder
                    s) })

let private readWorkspace (folderExists: string -> bool) (specifyOnPath: bool) (now: DateTime) (root: string) : WorkspaceFacts =
    if not (folderExists root) then { noFacts "The folder does not exist or cannot be read" with RealPath = realPath root }
    else
        let problems = ResizeArray<string>()
        let real = realPath root
        let manifest, broken =
            match readManifest root with
            | Ok m -> m, None
            | Error e -> None, Some e
        broken |> Option.iter (fun e -> problems.Add $"pipeline.manifest.json: {e}")
        let ask (fallback: 'a) (f: JsonObject -> 'a) = manifest |> Option.map (fun m -> attempt problems "pipeline.manifest.json" fallback (fun () -> f m)) |> Option.defaultValue fallback
        let packs = ask [] (fun m -> stringsOf m "packs")
        // The old hub showed the manifest status; only the one that asks for something is worth a line.
        if ask None (fun m -> strOf m "status") = Some "needs_adapt" then
            problems.Add "The setup is not finished (status needs_adapt in pipeline.manifest.json): run /pipeline-adapt in the host chat"
        PipelineHome.homeLines root |> List.iter problems.Add
        let table = ask { Repos.Table.Repos = []; Repos.Table.Problems = [] } (fun m -> let t = Repos.parse m in { t with Problems = t.Problems @ Repos.validate root t.Repos })
        let listed = table.Repos |> List.map (fun r -> r.Id) |> Set.ofList
        for p in table.Problems do
            if not (p.Repo |> Option.exists listed.Contains) then problems.Add p.Message
        let repos =
            if table.Repos.IsEmpty then
                [ { Id = selfRepo; RepoPath = "."; Role = None; RepoPacks = packs; DependsOn = []; Folder = root; Exists = true; RepoRealPath = None; RepoProblems = [] } ]
            else
                table.Repos
                |> List.map (fun r ->
                    let sound = (Repos.pathProblem r.Path).IsNone // else the path may lead anywhere: it is not looked at
                    let folder = if sound then Repos.folderOf root r else ""
                    let exists = sound && Directory.Exists folder
                    { Id = r.Id
                      RepoPath = r.Path
                      Role = r.Role
                      RepoPacks = r.Packs
                      DependsOn = r.DependsOn
                      Folder = folder
                      Exists = exists
                      RepoRealPath = (if exists then realPath folder else None)
                      RepoProblems = table.Problems |> List.filter (fun p -> p.Repo = Some r.Id) |> List.map (fun p -> p.Message) })
        let limits, wrong = ask (UsageLimits.noLimits, []) (fun m -> UsageLimits.limitsOf (Some m))
        for w in wrong do problems.Add $"pipeline.manifest.json: {w}"
        let tracker = ask None trackerIn
        let orders = ordersOf root tracker
        // every session with a review looks at the decision records
        let sessions, (decisions, unreadable) =
            GateRecords.readOnce root (fun () ->
                RunView.sessionNames root
                |> List.map (fun name -> try readSession root table.Repos limits orders now name with ex -> brokenSession name ex.Message)
                |> List.sortWith newestFirst,
                attempt problems "gate decisions" ([], []) (fun () -> GateRecords.readAll root))
        if not unreadable.IsEmpty then problems.Add $"""gate decisions: {unreadable.Length} record(s) cannot be read ({String.Join(", ", unreadable |> List.truncate 3)})"""
        let names (rel: string list) = attempt problems (String.Join('/', rel)) [] (fun () -> folderNames (Path.Combine(Array.ofList (root :: rel))))
        { RealPath = real
          Availability = (if broken.IsSome then "manifest_error" elif manifest.IsNone then "not_installed" else "ok")
          ManifestName = ask None (fun m -> objOf m "project" |> Option.bind (fun p -> strOf p "name") |> Option.filter (fun n -> n <> "REPLACE_ME"))
          Host = ask [] (fun m -> match stringsOf m "hosts" with [] -> Option.toList (strOf m "host") | hosts -> hosts)
          Tracker = tracker
          Packs = packs
          Agents = ask [] (fun m -> stringsOf m "agents")
          Dispatch = ask None (fun m -> objOf m "orchestration" |> Option.bind (fun x -> strOf x "dispatch"))
          // with a broken manifest it is not known whether Spec Kit is switched off
          SpecKit =
            (if broken.IsSome then None
             else attempt problems "Spec Kit" None (fun () -> Some(SpecKitReady.label (SpecKitReady.probeWith (fun () -> specifyOnPath) root))))
          Constitution = File.Exists(Path.Combine(root, ".specify", "memory", "constitution.md"))
          Vision = attempt problems "PROJECT.md" None (fun () -> visionOf root)
          Shared = names [ ".agents"; "skills" ]
          PerAgent = names [ ".agents"; "agents" ] |> List.map (fun a -> a, names [ ".agents"; "agents"; a; "skills" ]) |> List.filter (fun (_, s) -> not s.IsEmpty)
          Custom = names [ ".agents"; "custom"; "skills" ]
          Decisions = decisions
          Repos = repos
          Sessions = sessions
          Limits = limits
          LaneOnly = LaneOnly.isOn root
          Bypasses = LaneOnly.bypasses root
          Worktrees = attempt problems "session copies" [] (fun () -> Worktree.worktreeFolders root)
          CopyOf = attempt problems "session copies" None (fun () -> Repos.workspaceOfCopy root)
          WorkspaceProblems = List.ofSeq problems }

// ---------------------------------------------------------------------------
// Work that may hang
// ---------------------------------------------------------------------------

type private Started<'v> = { Work: Task<'v * DateTime>; mutable Delivered: bool }

/// Reads by key that may take long or never end. Each is started once and waited for within a budget; one that is late
/// goes on, is not started again and is picked up by a later document. With `keep` a result is used again while it is
/// younger than `maxAge`.
type private Reads<'v>(keep: bool, maxAge: TimeSpan) =
    let started = Dictionary<string, Started<'v>>()
    let usable (s: Started<'v>) =
        not s.Work.IsCompleted
        || (s.Work.IsCompletedSuccessfully && (keep || not s.Delivered) && DateTime.UtcNow - snd s.Work.Result < maxAge)

    member _.Collect(keys: string list, start: string -> Task<'v>, budgetMs: int) : Map<string, 'v> =
        let fresh =
            keys
            |> List.filter (fun k -> match started.TryGetValue k with | true, s -> not (usable s) | _ -> true)
            |> List.map (fun k ->
                let work = task {
                    let! v = start k
                    return v, DateTime.UtcNow
                }
                started[k] <- { Work = work; Delivered = false }
                work :> Task)
        // A read that was late before is not waited for: it would hold every document for the whole budget.
        try Task.WaitAll(Array.ofList fresh, budgetMs) |> ignore with _ -> ()
        keys
        |> List.choose (fun k ->
            let s = started[k]
            if s.Work.IsCompletedSuccessfully then
                s.Delivered <- true
                Some(k, fst s.Work.Result)
            else None)
        |> Map.ofList

// ---------------------------------------------------------------------------
// The document
// ---------------------------------------------------------------------------

/// What the document is made from; the caller reads the registry.
type Input =
    { /// The keys that sign the human's answers (spec 022 FR-022), or why they cannot be read.
      Keys: Result<Keys.Store, string>
      ToolVersion: string
      RegistryPath: string
      Entries: Registry.WorkspaceEntry list
      /// Workspaces shown although they are not registered (`--target`, `--detail`).
      Unregistered: string list
      Problems: string list }

/// How the machine is asked, and for how long. Tests replace parts of it.
type Probes =
    { TemporaryRoots: string list
      FolderExists: string -> bool
      SpecifyOnPath: unit -> bool
      GitState: string -> Result<Repos.GitState, string>
      /// For all workspaces together, and then for all git reads together. The page gives up after 30 seconds.
      WorkspaceBudgetMs: int
      /// For the session copies of all workspaces together, between the two.
      CopyBudgetMs: int
      GitBudgetMs: int }

let systemProbes () : Probes =
    { TemporaryRoots = systemTemporaryRoots ()
      FolderExists = Directory.Exists
      SpecifyOnPath = fun () -> (Tools.resolveExecutable "specify").IsSome
      GitState = Repos.gitState
      WorkspaceBudgetMs = 8_000
      CopyBudgetMs = 4_000
      GitBudgetMs = 4_000 }

/// Git reads that run at the same time.
let private gitParallel = 8

/// FR-006: at most one git read per repo in this time.
let private gitMaxAge = TimeSpan.FromSeconds 30.0

/// Builds hub documents and keeps the git states and late reads between them. One document is built at a time.
type Reader(probes: Probes) =
    let gate = obj ()
    let workspaces = Reads<WorkspaceFacts>(false, gitMaxAge)
    let copies = Reads<CopyFacts option>(false, gitMaxAge)
    let git = Reads<Result<Repos.GitState, string>>(true, gitMaxAge)
    let slots = new SemaphoreSlim(gitParallel)

    let startGit (folder: string) : Task<Result<Repos.GitState, string>> =
        task {
            do! slots.WaitAsync()
            try
                return! Task.Run(fun () -> try probes.GitState folder with ex -> Error ex.Message)
            finally
                slots.Release() |> ignore
        }

    let repoJson (install: string -> string option) (states: Map<string, Result<Repos.GitState, string>>) (facts: WorkspaceFacts) (status: Rollup) (r: RepoFacts) : JsonObject =
        let state, problem =
            if not r.Exists then None, None
            else
                match states.TryFind r.Folder with
                | Some(Ok s) -> Some s, None
                // the table check has said already that it is no git repository
                | Some(Error _) when r.RepoProblems |> List.exists (fun p -> p.Contains "is not a git repository") -> None, None
                | Some(Error e) -> None, Some $"git state not known: {e}"
                | None -> None, Some "git state not known yet: the read takes too long"
        let own =
            // only a repo that really lies in the workspace: two installs can then never contain each other
            match facts.RealPath, r.RepoRealPath with
            | Some outer, Some inner when PathSafety.isUnder outer inner && not (PathSafety.isUnder inner outer) -> install inner
            | _ -> None
        let mine = facts.Sessions |> List.collect (fun s -> s.Routed) |> List.filter (fun (id, _) -> id = r.Id) |> List.map snd
        object
            [ "id", text r.Id
              "path", text r.RepoPath
              "role", optText r.Role
              "packs", texts r.RepoPacks
              "depends_on", texts r.DependsOn
              "own_install", optText own
              "git",
              (match state with
               | Some s ->
                   object
                       [ "branch", optText s.Branch
                         "head", optText s.Head
                         "changed_files", number s.ChangedFiles
                         "read_at", text (Runs.utcStamp s.ReadAt) ]
                   :> JsonNode | null
               | None -> null)
              "status", text (rollupName (if not r.Exists then Unavailable elif r.Id = selfRepo then status else firstOf mine))
              "current",
              facts.Sessions
              |> List.collect (fun s -> s.Current |> List.filter (fun (id, _, _) -> id = Some r.Id) |> List.map (fun (_, key, state) -> s.Name, key, state))
              |> List.map (fun (session, key, state) -> object [ "session", text session; "key", text key; "state", text state ])
              |> objects
              "problems",
              texts (r.RepoProblems @ Option.toList problem) ]

    let copyJson (states: Map<string, Result<Repos.GitState, string>>) (facts: WorkspaceFacts) (c: CopyFacts) : JsonObject =
        object
            [ "path", text c.Copy.Path
              "session", optText c.Copy.Session
              "repos",
              c.Parts
              |> List.map (fun rel ->
                  let id = facts.Repos |> List.tryFind (fun r -> r.RepoPath = (if rel = "" then "." else rel)) |> Option.map (fun r -> r.Id)
                  let state = states.TryFind(if rel = "" then c.Copy.Path else Path.GetFullPath(Path.Combine(c.Copy.Path, rel)))
                  object
                      [ "path", text (if rel = "" then "." else rel)
                        "repo", optText id
                        "branch", optText (match state with Some(Ok s) -> s.Branch | _ -> None)
                        "changed_files", (match state with Some(Ok s) -> number s.ChangedFiles | _ -> null)
                        "problem", optText (match state with Some(Ok _) -> None | Some(Error e) -> Some $"git state not known: {e}" | None -> Some "git state not known yet: the read takes too long") ])
              |> objects
              "problem", optText c.Copy.Problem ]

    let workspaceJson (copies: CopyFacts list) (entry: Registry.WorkspaceEntry) (temporary: bool) (install: string -> string option) (states: Map<string, Result<Repos.GitState, string>>) (facts: WorkspaceFacts) : JsonObject =
        let status = if facts.Availability = "path_unavailable" then Unavailable else firstOf (facts.Sessions |> List.map (fun s -> s.Rollup))
        let count (f: SessionFacts -> bool) = facts.Sessions |> List.filter f |> List.length |> number
        let repos =
            match facts.Repos with
            | [] -> [ { Id = selfRepo; RepoPath = "."; Role = None; RepoPacks = []; DependsOn = []; Folder = ""; Exists = (status <> Unavailable); RepoRealPath = None; RepoProblems = [] } ]
            | rs -> rs
        let folder = match string (Path.GetFileName entry.Path) with "" -> entry.Path | n -> n
        object
            [ "id", text (workspaceId entry.Path)
              "name", text (facts.ManifestName |> Option.orElse entry.Hints.Name |> Option.defaultValue folder)
              "path", text entry.Path
              "registered_at", optTime (parseTime entry.RegisteredAt)
              "source", optText (if entry.Source = "" then None else Some entry.Source)
              "temporary", flag temporary
              "availability", text facts.Availability
              "status", text (rollupName status)
              "counts",
              object
                  [ "sessions", number facts.Sessions.Length
                    "in_progress", count (fun s -> s.Rollup = InProgress)
                    "waiting_on_gate", count (fun s -> s.Rollup = WaitingOnGate)
                    "failed", count (fun s -> s.Rollup = Failed)
                    "completed", count (fun s -> s.Status = "completed" || s.Status = "closed")
                    "legacy", count (fun s -> s.Legacy)
                    "secret_events", number (facts.Sessions |> List.sumBy (fun s -> s.Secrets)) ]
              "updated_at", optTime (facts.Sessions |> List.choose (fun s -> s.UpdatedAt) |> List.sortDescending |> List.tryHead)
              "host", texts facts.Host
              "tracker", optText facts.Tracker
              "packs", texts facts.Packs
              "agents", texts facts.Agents
              "dispatch", optText facts.Dispatch
              "spec_kit", optText facts.SpecKit
              "constitution", flag facts.Constitution
              "vision", optText facts.Vision
              "skills",
              object
                  [ "shared", texts facts.Shared
                    "agents", facts.PerAgent |> List.map (fun (a, s) -> object [ "agent", text a; "skills", texts s ]) |> objects
                    "custom", texts facts.Custom ]
              "gate_decisions",
              object
                  [ "count", number (GateRecords.current facts.Decisions).Length
                    "replaced", number (GateRecords.replacedBy facts.Decisions).Count
                    "per_gate",
                    GateRecords.countsPerGate facts.Decisions
                    |> List.map (fun (kind, gate, n, answers) ->
                        object [ "gate", text gate; "kind", text kind; "count", number n; "answers", object (answers |> List.map (fun (a, c) -> a, number c)) ])
                    |> objects ]
              "usage", UsageView.workspaceJson facts.Limits (if repos |> List.exists (fun r -> r.Id = selfRepo) then Some selfRepo else None) (facts.Sessions |> List.map (fun s -> s.Usage))
              "repos", repos |> List.map (fun r -> repoJson install states facts status r) |> objects
              "sessions", facts.Sessions |> List.map (fun s -> s.Json) |> objects
              "copies", copies |> List.map (copyJson states facts) |> objects
              "lane_only", flag facts.LaneOnly
              "bypasses",
              facts.Bypasses
              |> List.map (fun (r, b) ->
                  object
                      [ "chat", text (r.Chat.Substring(0, min 8 r.Chat.Length))
                        "host", optText r.Host
                        "begun", text b.Begun
                        "ended", optText b.Ended
                        "how", text b.How
                        "files_total", number (b.Files.Length + b.More)
                        "files", texts b.Files ])
              |> objects
              "problems", texts facts.WorkspaceProblems ]

    let attentionJson (marks: Map<string, Later>) (now: DateTime) (workspace: string) (i: Item) : JsonObject =
        let id = itemId workspace i
        object
            [ "id", text id
              "kind", text i.Kind
              "workspace", text workspace
              "repo", optText i.ItemRepo
              "session", text i.ItemSession
              "key", optText i.Key
              "since", optTime i.Since
              "answer_recorded", optText i.Answer
              "detail", optText i.Detail
              "asked", text i.Asked
              "how", text i.How
              "blocks", text i.Blocks
              "folder", text i.Folder
              "later", (marks.TryFind id |> Option.filter (inForce now) |> Option.map laterJson |> Option.toObj :> JsonNode | null) ]

    /// FR-022: a change of the keys is told, whoever made it. It belongs to no workspace and no session.
    let keyItems (now: DateTime) (keys: Keys.Store) : Item list =
        [ for e in Keys.recent now keys do
              { Kind = "key_change"; ItemRepo = None; ItemSession = ""; Key = (if e.Name = "" then None else Some e.Name); Since = parseTime e.At; Answer = None
                Detail = None; Asked = "a warning: " + Keys.eventText e
                How = "nothing, if it was you; else remove all keys in a terminal: reins key reset"
                Blocks = "nothing"; Which = e.What + e.At; Folder = "" } ]

    member _.Build(input: Input) : JsonObject =
        lock gate (fun () ->
            let now = DateTime.UtcNow
            let unregistered: Registry.WorkspaceEntry list =
                input.Unregistered |> List.map (fun p -> { Path = Registry.normalizePath p; RegisteredAt = ""; Source = ""; Hints = { Name = None } })
            let entries = input.Entries @ unregistered |> List.distinctBy (fun e -> workspaceId e.Path)
            let specify = lazy (probes.SpecifyOnPath())
            // a thread of its own: one that hangs on a dead volume takes none from the pool
            let apart (f: unit -> 'v) = Task.Factory.StartNew(f, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            let read (path: string) = apart (fun () -> try readWorkspace probes.FolderExists (specify.Force()) now path with ex -> { noFacts ex.Message with Availability = "ok" })
            let known = workspaces.Collect(entries |> List.map (fun e -> e.Path) |> List.distinct, read, probes.WorkspaceBudgetMs)
            let rows =
                entries
                |> List.map (fun e -> e, known.TryFind e.Path |> Option.defaultWith (fun () -> noFacts "The folder did not answer in time; it is tried again"))
            // FR-028: a copy is no workspace of its own. One that was registered before is shown under its workspace
            let shown (path: string) = rows |> List.exists (fun (_, f) -> f.CopyOf.IsNone && f.RealPath |> Option.exists (fun p -> PathSafety.isUnder p path && PathSafety.isUnder path p))
            let rows =
                rows
                |> List.choose (fun (e, f) ->
                    match f.CopyOf with
                    | Some workspace when shown workspace -> None
                    | Some workspace -> Some(e, { f with WorkspaceProblems = $"This folder is a session copy of the workspace {workspace}, which is not registered" :: f.WorkspaceProblems })
                    | None -> Some(e, f))
            let key (root: string) (folder: string) = root + "\000" + folder
            let found =
                let wanted = [ for (e, f) in rows do for folder in f.Worktrees do key e.Path folder, (e.Path, folder) ]
                let places = Map.ofList wanted
                let start (k: string) =
                    let root, folder = places[k]
                    apart (fun () ->
                        try readCopy now root folder
                        with ex -> Some { Copy = { Path = folder; Session = None; Condition = Worktree.FolderGone; Problem = Some ex.Message }; Parts = []; CopySessions = [] })
                copies.Collect(wanted |> List.map fst |> List.distinct, start, probes.CopyBudgetMs)
            let rows =
                rows
                |> List.map (fun (e, f) ->
                    let mine =
                        [ for folder in f.Worktrees do
                              match found.TryFind(key e.Path folder) with
                              | Some(Some c) -> c
                              | Some None -> () // a worktree without an install
                              | None -> { Copy = { Path = folder; Session = None; Condition = Worktree.FolderGone; Problem = Some "the folder did not answer in time; it is tried again" }; Parts = []; CopySessions = [] } ]
                    // a session is there once: the workspace's own folder first, but for the session a copy was made for
                    let theirs = mine |> List.collect (fun c -> c.CopySessions) |> List.distinctBy (fun s -> s.Name)
                    let names = theirs |> List.map (fun s -> s.Name) |> Set.ofList
                    let sessions = (f.Sessions |> List.filter (fun s -> not (names.Contains s.Name))) @ theirs |> List.sortWith newestFirst
                    e, (if theirs.IsEmpty then f else { f with Sessions = sessions }), mine)
            let folders =
                [ for (_, f, mine) in rows do
                      for r in f.Repos do if r.Exists then r.Folder
                      for c in mine do for rel in c.Parts do (if rel = "" then c.Copy.Path else Path.GetFullPath(Path.Combine(c.Copy.Path, rel))) ]
                |> List.distinct
            let states = git.Collect(folders, startGit, probes.GitBudgetMs)
            let install (self: string) (real: string) =
                rows
                |> List.tryFind (fun (e, f, _) -> e.Path <> self && f.RealPath |> Option.exists (fun p -> PathSafety.isUnder p real && PathSafety.isUnder real p))
                |> Option.map (fun (e, _, _) -> workspaceId e.Path)
            let temporary (e: Registry.WorkspaceEntry) (f: WorkspaceFacts) = isTemporary probes.TemporaryRoots (defaultArg f.RealPath e.Path)
            let attention =
                [ for i in (match input.Keys with Ok k -> keyItems now k | Error _ -> []) do yield "", i
                  for (e, f, _) in rows do
                      if not (temporary e f) then
                          for s in f.Sessions do
                              for i in s.Items do yield workspaceId e.Path, i ]
                |> List.sortBy (fun (_, i) -> i.Since |> Option.defaultValue DateTime.MaxValue) // stable: unknown last
            let marks = if attention.IsEmpty then Map.empty else readLater ()
            object
                [ "version", number 1
                  "generated_at", text (Runs.utcStamp now)
                  "tool_version", text input.ToolVersion
                  "registry_path", text input.RegistryPath
                  "workspaces", rows |> List.map (fun (e, f, mine) -> workspaceJson mine e (temporary e f) (install e.Path) states f) |> objects
                  "attention", attention |> List.map (fun (w, i) -> attentionJson marks now w i) |> objects
                  "keys", (match input.Keys with Ok k -> Keys.listJson k | Error _ -> JsonArray())
                  "problems", texts (input.Problems @ (match input.Keys with Ok _ -> [] | Error e -> [ e ])) ])
