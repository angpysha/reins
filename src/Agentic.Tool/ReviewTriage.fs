module Agentic.Tool.ReviewTriage

// Triage of review findings (spec 017 FR-005, FR-006, FR-007; tasks T014-T016).
// `accept` returns the finding to the lane as a fix task in the tracker (`br`) or, with no tracker, as an open fix
// item in the review state. `reject` needs a reason and becomes a 016 `decision` entry (Q-R4). `discuss` appends to
// a thread and leaves the finding open. The tool cannot tell a human from an agent: triage is human-only by
// instruction (core/enforcement.yml, row `review-triage-human-only`).

open System
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// Creates a fix task: `title` and `notes` in, the task id out. A function so tests use a fake.
type CreateTask = string -> string -> Result<string, string>

/// The tracker of the project, from `tracker.type` in pipeline.manifest.json and the `tracker-cli` tool of
/// tools.yml (never a literal command name). Some creator when the tracker is `beads` and its CLI is installed; None
/// otherwise, with a note saying why (printed, never an error).
let detectTracker (project: string) : CreateTask option * string =
    let kind =
        try
            let p = Path.Combine(project, "pipeline.manifest.json")
            if File.Exists p then
                match JsonNode.Parse(File.ReadAllText p) with
                | :? JsonObject as o ->
                    match o["tracker"] with
                    | :? JsonObject as t ->
                        match t["type"] with
                        | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when s.Trim() <> "" -> Some(s.Trim()) | _ -> None)
                        | _ -> None
                    | _ -> None
                | _ -> None
            else
                None
        with _ -> None
    match kind with
    | None -> None, "no tracker in pipeline.manifest.json"
    | Some "none" -> None, "tracker none"
    | Some t when not (t.Equals("beads", StringComparison.OrdinalIgnoreCase)) -> None, $"tracker {t} has no fix-task support yet"
    | Some t ->
        let catalog = try PipelineHome.resolveTargetHome project with _ -> project
        let tracker = Runs.trackerFor (Some t) (Tools.load catalog (Lanes.manifestPacks project) project).Tools
        match tracker.Exe |> Option.bind Tools.resolveExecutable with
        | None ->
            let name = defaultArg tracker.Exe "br"
            None, $"tracker CLI {name} is not installed"
        | Some exe ->
            let create (title: string) (notes: string) : Result<string, string> =
                let r = Tools.runArgv exe [ "create"; "--title"; title; "--description"; notes; "--type"; "task"; "--silent" ] project Runs.trackerTimeoutMs
                match r.ExitCode with
                | Some 0 ->
                    let id = r.Output.Split('\n') |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "") |> Array.tryLast
                    match id with
                    | Some i -> Ok i
                    | None -> Error(if r.Cut then $"the task is made, but {Tools.cutWords}" else "the tracker printed no task id")
                | Some code -> Error $"create exited {code}"
                | None -> Error(if r.TimedOut then "tracker call timed out" else defaultArg r.StartError "tracker call failed")
            Some create, "tracker br"

let private flat (s: string) = Regex.Replace(s, @"\s+", " ").Trim()

/// Claim text made safe for a 016 body: one line, no sentence boundary of its own.
let private claimText (s: string) = Regex.Replace(flat s, @"[.!?][""')\]]*\s+(?=[\p{Lu}\p{Nd}])", "; ")

/// Body of the entry of a rejection (Q-R4): the reason first, then the location and the claim, shortened with an
/// ellipsis to fit the body limit. The reason is never shortened.
let entryBody (reason: string) (location: string) (claim: string) : string =
    let reason = flat reason
    let claim = claimText claim
    let prefix = reason + $" (rejected at {location}: "
    let avail = Memory.maxBody - prefix.Length - 1
    if avail >= 4 then
        let c = if claim.Length <= avail then claim else claim.Substring(0, avail - 3).TrimEnd() + "..."
        prefix + c + ")"
    else
        let short = reason + $" (rejected at {location})"
        if short.Length <= Memory.maxBody then short else reason

let private newEntryId (now: DateTime) =
    $"m-{now:yyyyMMdd}-{Convert.ToHexString(Security.Cryptography.RandomNumberGenerator.GetBytes 3).ToLowerInvariant()}"

let private pick (project: string) (session: string) (round: int option) : Result<ReviewStore.Round, string> =
    match round with
    | Some n -> ReviewStore.readRound project session n
    | None -> ReviewStore.latestRound project session

let private findFinding (r: ReviewStore.Round) (id: string) : Result<ReviewStore.Finding, string> =
    match r.Findings |> List.tryFind (fun f -> f.Id = id) with
    | Some f -> Ok f
    | None -> Error $"no finding {id} in round {r.Round}"

let private notDecided (r: ReviewStore.Round) (id: string) : Result<unit, string> =
    match ReviewStore.triageOf r |> Map.tryFind id with
    | Some t -> Error $"{id} is already triaged ({t.Decision}ed); a decision is not changed here"
    | None -> Ok()

/// `accept`: a fix task through the tracker when there is one, else an open fix item. Never fails for a missing or
/// failing tracker: the finding is accepted and the note says why there is no task.
let accept (project: string) (session: string) (round: int option) (findingId: string) (now: DateTime) (creator: CreateTask option) (trackerNote: string) : Result<ReviewStore.TriageRecord * string, string> =
    match pick project session round with
    | Error e -> Error e
    | Ok r ->
        match findFinding r findingId |> Result.bind (fun f -> notDecided r findingId |> Result.map (fun () -> f)) with
        | Error e -> Error e
        | Ok f ->
            let title = $"Fix {f.Id} ({f.Severity}) {f.File}:{f.Line}: {flat f.Claim}"
            let title = if title.Length > 200 then title.Substring(0, 197) + "..." else title
            let notes = $"Review finding {f.Id} of review {r.ReviewId} round {r.Round}, session {session}. Claim: {flat f.Claim} Suggested change: {flat f.Suggest}"
            let taskId, note =
                match creator with
                | None -> None, $"no fix task created ({trackerNote}); {f.Id} is an open fix item in the review state"
                | Some c ->
                    match (try c title notes with ex -> Error ex.Message) with
                    | Ok id -> Some id, $"fix task {id} created for {f.Id}"
                    | Error e -> None, $"no fix task created (tracker call failed: {e}); {f.Id} is an open fix item in the review state"
            let t: ReviewStore.TriageRecord =
                { Decision = "accept"; Reason = None; At = Runs.utcStamp now; Task = taskId; OpenFix = taskId.IsNone; MemoryEntry = None }
            ReviewStore.writeRound project session (ReviewStore.setTriage r findingId t)
            Ok(t, note)

/// `reject`: a reason is required; the point becomes an accepted `decision` entry of the feature in 016. Refused,
/// with nothing stored, when the reason is empty, too long for a body, or holds a secret.
let reject (project: string) (session: string) (round: int option) (findingId: string) (now: DateTime) (reason: string) : Result<ReviewStore.TriageRecord * string, string> =
    if String.IsNullOrWhiteSpace reason then
        Error "reject needs a reason: --reason TEXT"
    else
        match pick project session round with
        | Error e -> Error e
        | Ok r ->
            match findFinding r findingId |> Result.bind (fun f -> notDecided r findingId |> Result.map (fun () -> f)) with
            | Error e -> Error e
            | Ok f ->
                let feature = r.Feature |> Option.orElse (Memory.currentFeature project None)
                let scope, scopeRef = match feature with Some d -> "feature", d | None -> "project", ""
                let id = newEntryId now
                let entry: Memory.Entry =
                    { Fields =
                        [ yield "id", id
                          yield "type", "decision"
                          yield "scope", scope
                          if scopeRef <> "" then yield "scope_ref", scopeRef
                          yield "state", "accepted"
                          yield "origin", "human"
                          yield "author", "human"
                          yield "date", now.ToString("yyyy-MM-dd")
                          yield "session", session ]
                        |> Map.ofList
                      Body = entryBody reason $"{f.File}:{f.Line}" f.Claim }
                // The reason alone must be a valid entry body: it is never shortened to make room.
                let reasonOnly = { entry with Body = flat reason }
                let problems = Memory.validate reasonOnly
                if not problems.IsEmpty then
                    Error $"the reason is not accepted as a memory entry: {problems.Head}"
                else
                    match Memory.tryWriteEntry project entry with
                    | Error e -> Error $"the reason is not accepted as a memory entry: {e}"
                    | Ok() ->
                        if File.Exists(Memory.indexFile project) then Memory.reindexAll project |> ignore
                        let t: ReviewStore.TriageRecord =
                            { Decision = "reject"; Reason = Some(flat reason); At = Runs.utcStamp now; Task = None; OpenFix = false; MemoryEntry = Some id }
                        ReviewStore.writeRound project session (ReviewStore.setTriage r findingId t)
                        let where' = if scopeRef = "" then scope else scope + " " + scopeRef
                        Ok(t, $"rejected {f.Id}; memory entry {id} ({where'})")

/// `discuss`: append a message to the thread of the finding; the finding stays open.
let discuss (project: string) (session: string) (round: int option) (findingId: string) (now: DateTime) (author: string) (message: string) : Result<int, string> =
    if String.IsNullOrWhiteSpace message then
        Error "discuss needs a message: --message TEXT"
    else
        match pick project session round with
        | Error e -> Error e
        | Ok r ->
            match findFinding r findingId with
            | Error e -> Error e
            | Ok _ ->
                let who = if String.IsNullOrWhiteSpace author then "human" else flat author
                let r2 = ReviewStore.addThreadMessage r findingId { Author = who; At = Runs.utcStamp now; Text = message.Trim() }
                ReviewStore.writeRound project session r2
                Ok((ReviewStore.threadOf r2 findingId).Length)

// ---------------------------------------------------------------------------
// Owner requests (spec 017 T028, FR-020): the changes the feature owner wants, triaged like findings
// ---------------------------------------------------------------------------
// A `wanted_changes` row of an owner assessment is not a finding of a review round (it has no line in the diff and the
// owner's files may lie outside it), so it is listed and triaged here under its own id (`OR-<gate>-<n>`). The human
// accepts it (a fix task through the same tracker path), rejects it with a reason (a 016 `decision` entry) or discusses
// it. Each decision is also a record of the 018 store (kind `owner_request`).

/// An id of an owner request (`OR-final-1`), not of a finding (`F-1`).
let isRequestId (id: string) : bool = id.StartsWith("OR-", StringComparison.Ordinal)

let private findRequest (project: string) (session: string) (id: string) : Result<Owner.OwnerRequest, string> =
    let kept = Path.GetRelativePath(project, Owner.requestsPath project session).Replace('\\', '/')
    match Settings.fault project kept, Owner.ownerRequests project session |> List.tryFind (fun r -> r.Id = id) with
    // the decisions on the other requests would be written over
    | Some why, _ -> Error $"nothing was decided: {why}; put the file right or take it away"
    | None, Some r -> Ok r
    | None, None ->
        let known = Owner.ownerRequests project session |> List.map (fun r -> r.Id)
        Error(if known.IsEmpty then $"no owner request {id}: the latest owner assessments of session '{session}' want no change" else $"""no owner request {id} (known: {String.Join(", ", known)})""")

let private requestNotDecided (project: string) (session: string) (r: Owner.OwnerRequest) : Result<Owner.RequestState, string> =
    let st = Owner.requestState project session r
    match st.Triage with
    | Some t -> Error $"{r.Id} is already triaged ({t.Decision}ed); a decision is not changed here"
    | None -> Ok st

/// Spec 018: the decision as a record of the store. A failed write never undoes the decision; the note says so.
let private recordRequest (project: string) (session: string) (now: DateTime) (r: Owner.OwnerRequest) (answer: string) (reason: string) : string =
    let sug = if r.Suggest = "" then "" else $" (suggested: {r.Suggest})"
    let d =
        { GateRecords.basic project now session "owner_request" (Owner.gateIdOf r.Gate) (GateRecords.laneOfSession project session) with
            Saw = (GateRecords.sawFile project (Path.Combine(project, r.Assessment)) |> Option.orElse (GateRecords.sawFile project r.Assessment) |> Option.toList)
            Recommendations = [ $"owner ({r.Gate}, run {r.Run}) wants a change in {r.File}: {r.Claim}{sug}" ]
            Answer = answer
            Reason = reason }
    match GateRecords.write project d with
    | Ok _ -> ""
    | Error e -> $"; WARN the decision record could not be written ({e})"

let acceptRequest (project: string) (session: string) (id: string) (now: DateTime) (creator: CreateTask option) (trackerNote: string) : Result<ReviewStore.TriageRecord * string, string> =
    match findRequest project session id |> Result.bind (fun r -> requestNotDecided project session r |> Result.map (fun st -> r, st)) with
    | Error e -> Error e
    | Ok(r, st) ->
        let title = $"Owner request {r.Id} ({r.Gate} gate) {r.File}: {flat r.Claim}"
        let title = if title.Length > 200 then title.Substring(0, 197) + "..." else title
        let notes = $"Change the feature owner wants ({r.Id}), assessment {r.Assessment} (run {r.Run}), session {session}. File: {r.File}. Claim: {flat r.Claim} Suggested change: {flat r.Suggest}"
        let taskId, note =
            match creator with
            | None -> None, $"no fix task created ({trackerNote}); {r.Id} is an open fix item in the review state"
            | Some c ->
                match (try c title notes with ex -> Error ex.Message) with
                | Ok tid -> Some tid, $"fix task {tid} created for {r.Id}"
                | Error e -> None, $"no fix task created (tracker call failed: {e}); {r.Id} is an open fix item in the review state"
        let t: ReviewStore.TriageRecord =
            { Decision = "accept"; Reason = None; At = Runs.utcStamp now; Task = taskId; OpenFix = taskId.IsNone; MemoryEntry = None }
        Owner.writeRequestState project session r { st with Triage = Some t }
        let warn = recordRequest project session now r "accept" ""
        Ok(t, note + warn)

let rejectRequest (project: string) (session: string) (id: string) (now: DateTime) (reason: string) : Result<ReviewStore.TriageRecord * string, string> =
    if String.IsNullOrWhiteSpace reason then
        Error "reject needs a reason: --reason TEXT"
    else
        match findRequest project session id |> Result.bind (fun r -> requestNotDecided project session r |> Result.map (fun st -> r, st)) with
        | Error e -> Error e
        | Ok(r, st) ->
            let feature = Memory.currentFeature project None
            let scope, scopeRef = match feature with Some d -> "feature", d | None -> "project", ""
            let eid = newEntryId now
            let entry: Memory.Entry =
                { Fields =
                    [ yield "id", eid
                      yield "type", "decision"
                      yield "scope", scope
                      if scopeRef <> "" then yield "scope_ref", scopeRef
                      yield "state", "accepted"
                      yield "origin", "human"
                      yield "author", "human"
                      yield "date", now.ToString("yyyy-MM-dd")
                      yield "session", session ]
                    |> Map.ofList
                  Body = entryBody reason r.File r.Claim }
            let problems = Memory.validate { entry with Body = flat reason }
            if not problems.IsEmpty then
                Error $"the reason is not accepted as a memory entry: {problems.Head}"
            else
                match Memory.tryWriteEntry project entry with
                | Error e -> Error $"the reason is not accepted as a memory entry: {e}"
                | Ok() ->
                    if File.Exists(Memory.indexFile project) then Memory.reindexAll project |> ignore
                    let t: ReviewStore.TriageRecord =
                        { Decision = "reject"; Reason = Some(flat reason); At = Runs.utcStamp now; Task = None; OpenFix = false; MemoryEntry = Some eid }
                    Owner.writeRequestState project session r { st with Triage = Some t }
                    let warn = recordRequest project session now r "reject" reason
                    let where' = if scopeRef = "" then scope else scope + " " + scopeRef
                    Ok(t, $"rejected {r.Id}; memory entry {eid} ({where'}){warn}")

let discussRequest (project: string) (session: string) (id: string) (now: DateTime) (author: string) (message: string) : Result<int, string> =
    if String.IsNullOrWhiteSpace message then
        Error "discuss needs a message: --message TEXT"
    else
        match findRequest project session id with
        | Error e -> Error e
        | Ok r ->
            let st = Owner.requestState project session r
            let who = if String.IsNullOrWhiteSpace author then "human" else flat author
            let st2 = { st with Thread = st.Thread @ [ { Author = who; At = Runs.utcStamp now; Text = message.Trim() } ] }
            Owner.writeRequestState project session r st2
            Ok st2.Thread.Length

/// The lines of `review triage <session> list`: the open blocker, major and other findings of the latest round with their
/// triage state, then the owner requests with theirs.
let listLines (project: string) (session: string) : string list =
    let statusOf (t: ReviewStore.TriageRecord option) (thread: int) =
        let s =
            match t with
            | Some t when t.Decision = "accept" -> (match t.Task with Some id -> $"accepted, fix task {id}" | None -> "accepted, open fix item")
            | Some t -> "rejected: " + defaultArg t.Reason ""
            | None -> "open"
        if thread > 0 then $"{s}; thread {thread} message(s)" else s
    [ match ReviewStore.latestRound project session with
      | Ok r ->
          yield $"review {r.ReviewId} round {r.Round}: {r.Findings.Length} finding(s)"
          let tri = ReviewStore.triageOf r
          for f in r.Findings do
              yield $"  {f.Id}  {f.Severity,-8} {f.File}:{f.Line}  {f.Claim}  [{statusOf (Map.tryFind f.Id tri) (ReviewStore.threadOf r f.Id).Length}]"
      | Error _ -> yield "no review round"
      let reqs = Owner.ownerRequests project session
      yield $"owner requests: {reqs.Length} (changes the feature owner wants; they are not diff findings)"
      for q in reqs do
          let st = Owner.requestState project session q
          let sug = if q.Suggest = "" then "" else $" (suggested: {q.Suggest})"
          yield $"  {q.Id}  owner ({q.Gate} gate) {q.File}  {q.Claim}{sug}  [{statusOf st.Triage st.Thread.Length}]" ]
