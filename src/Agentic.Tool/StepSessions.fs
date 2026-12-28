module Agentic.Tool.StepSessions

// Spec 023: cards that run in a session of the host of their own. Which session has a card is kept in the per-user state, where
// no agent writes: `<state>/runs/<project>/<session>/steps/<mark>.json`, and beside it `<mark>.last`, the last sign of life the
// hooks saw. For Copilot `reins` chooses the id; Claude Code gives one of its own, so there the first message with the mark of an
// open card binds the session (FR-002). A session that was refused has `<mark>-<chat>.json`: it is no chat of the human either.
// All are read here and nowhere else.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Agentic.Tool.RunState

// That a chat is, or was, the session of a card stands apart, for good: an empty file with its id as the name in
// `<state>/runs/<project>/.card-chats/`. The rest goes when the run is put away.

type Binding =
    { Session: string
      Key: string
      Mark: string
      Host: string
      Chat: string
      /// The folder the card works in.
      Folder: string
      At: DateTime
      /// The chat brought the mark and did not get the card.
      Refused: bool }

let private stepsDir (root: string) (session: string) : string option =
    RunGuard.chatPath root session |> Option.bind (Path.GetDirectoryName >> Option.ofObj) |> Option.map (fun d -> Path.Combine(d, "steps"))

/// No name of a session begins with a dot.
let private cardChatPath (root: string) (chat: string) : string option =
    match RunGuard.chatPath root "x" |> Option.bind (Path.GetDirectoryName >> Option.ofObj) |> Option.bind (Path.GetDirectoryName >> Option.ofObj) with
    | Some project when Attempts.isChatId chat -> Some(Path.Combine(project, ".card-chats", chat.ToLowerInvariant()))
    | _ -> None

/// The chat was given a card in this folder once, or refused one. It answers no gate for good (FR-002).
let isCardChat (root: string) (chat: string) : bool = cardChatPath root chat |> Option.exists File.Exists

let private str (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

let private isTrue (o: JsonObject) (name: string) : bool =
    match o[name] with
    | :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false)
    | _ -> false

let private readJson (path: string) : JsonObject option =
    try
        if File.Exists path then (match JsonNode.Parse(Registry.readShared path) with :? JsonObject as o -> Some o | _ -> None) else None
    with _ -> None

let private readBinding (path: string) : Binding option =
    readJson path
    |> Option.bind (fun o ->
        match str o "session", str o "key", str o "mark", str o "host", str o "chat", str o "folder", str o "at" |> Option.bind RunGuard.parseTime with
        | Some session, Some key, Some mark, Some host, Some chat, Some folder, Some at when Attempts.isMark mark && Attempts.isChatId chat ->
            Some { Session = session; Key = key; Mark = mark; Host = host; Chat = chat; Folder = folder; At = at; Refused = isTrue o "refused" }
        | _ -> None)

let sameChat (a: string) (b: string) = String.Equals(a, b, StringComparison.OrdinalIgnoreCase)

type Record =
    | NoRecord
    | Record of Binding
    /// It is there and does not say whose the card is.
    | Unreadable

let private recordOf (root: string) (session: string) (mark: string) : Record =
    match (if Attempts.isMark mark then stepsDir root session else None) with
    | None -> NoRecord
    | Some dir ->
        let path = Path.Combine(dir, mark + ".json")
        match readBinding path with
        | Some b -> Record b
        | None -> if File.Exists path then Unreadable else NoRecord

/// The session that has the card of `mark`.
let bindingOf (root: string) (session: string) (mark: string) : Binding option =
    match recordOf root session mark with
    | Record b -> Some b
    | _ -> None

let private write (path: string) (b: Binding) : Result<unit, string> =
    let o = JsonObject()
    for name, value in
        [ "session", b.Session; "key", b.Key; "mark", b.Mark; "host", b.Host; "chat", b.Chat; "folder", b.Folder; "at", b.At.ToUniversalTime().ToString "o" ] do
        o[name] <- JsonValue.Create value
    if b.Refused then o["refused"] <- JsonValue.Create true
    match cardChatPath b.Folder b.Chat with
    | None -> Error "chat id refused"
    | Some id -> Registry.writeUserState id "" |> Result.bind (fun () -> Registry.writeUserState path (o.ToJsonString() + "\n"))

/// Give the card of a mark to a chat. The first one gets it; the answer says whose it is now.
let bind (root: string) (b: Binding) : Result<Binding, string> =
    match stepsDir root b.Session with
    | None -> Error "session name refused"
    | Some dir ->
        let give () =
            match recordOf root b.Session b.Mark with
            | Record there -> Ok there
            | Unreadable -> Error "the record of its session cannot be read"
            | NoRecord -> write (Path.Combine(dir, b.Mark + ".json")) b |> Result.map (fun () -> b)
        match Registry.withUserStateLock (Path.Combine(dir, "bind.lock")) 1_000 give with
        | Ok(Some r) -> r
        | Ok None -> Error "another hook holds the record"
        | Error e -> Error e

/// The cards a chat was given in this folder, or refused, the newest first, as long as their run is there.
let ofChat (root: string) (chat: string) : Binding list =
    try
        match (if isCardChat root chat then stepsDir root "x" else None) |> Option.bind (Path.GetDirectoryName >> Option.ofObj) |> Option.bind (Path.GetDirectoryName >> Option.ofObj) with
        | Some project when Directory.Exists project ->
            [ for s in Directory.GetDirectories project do
                  let steps = Path.Combine(s, "steps")
                  if Directory.Exists steps then
                      for f in Directory.GetFiles(steps, "*.json") do
                          match readBinding f with
                          | Some b when sameChat b.Chat chat -> b
                          | _ -> () ]
            |> List.sortByDescending (fun b -> b.At)
        | _ -> []
    with _ -> []

let private startPath (root: string) (session: string) (mark: string) : string option =
    if Attempts.isMark mark then stepsDir root session |> Option.map (fun d -> Path.Combine(d, mark + ".start")) else None

/// The command that starts the session of a card, as the card has it now: the shell guard lets no other one through.
let noteStart (root: string) (session: string) (mark: string) (command: string) : unit =
    startPath root session mark |> Option.iter (fun p -> Registry.writeUserState p command |> ignore)

/// Take away the records of the sessions of these marks and of this card. The chats in them.
let private take (root: string) (session: string) (key: string option) (marks: string list) : string list =
    match stepsDir root session with
    | Some dir when Directory.Exists dir ->
        let files = Directory.GetFiles dir |> Array.toList
        let ofKey = files |> List.choose (fun f -> readBinding f |> Option.filter (fun b -> Some b.Key = key) |> Option.map (fun b -> b.Mark))
        let marks = marks @ ofKey |> List.distinct
        [ for f in files do
              if marks |> List.exists (fun m -> (string (Path.GetFileName f)).StartsWith(m, StringComparison.Ordinal)) then
                  match readBinding f with
                  | Some b -> b.Chat
                  | None -> ()
                  Registry.deleteUserStateTree f ]
        |> List.distinct
    | _ -> []

/// With the run they belong to. Their chats answer no gate all the same.
let putAway (root: string) (session: string) (key: string option) (marks: string list) : unit = take root session key marks |> ignore

/// The human says that a chat was taken for the session of a card by mistake. The chats that are ordinary ones again.
let forget (root: string) (session: string) (key: string) (marks: string list) : string list =
    let chats = take root session (Some key) marks
    // one may still have a card of another session
    for c in chats do if (ofChat root c).IsEmpty then cardChatPath root c |> Option.iter Registry.deleteUserStateTree
    chats |> List.filter (isCardChat root >> not)

/// The same for one chat, whatever is left of its card. The cards it had or was refused.
let forgetChat (root: string) (chat: string) : Binding list =
    let had = ofChat root chat
    for b in had do
        stepsDir root b.Session
        |> Option.iter (fun d -> for f in Directory.GetFiles(d, b.Mark + "*") do if readBinding f |> Option.exists (fun b -> sameChat b.Chat chat) then Registry.deleteUserStateTree f)
    cardChatPath root chat |> Option.iter Registry.deleteUserStateTree
    had

// ---------------------------------------------------------------------------
// The cards of the open sessions
// ---------------------------------------------------------------------------

let private lastAttempt (run: Runs.Run) = Attempts.ofRun run |> List.tryLast

/// The card of a run is one for a session of its own.
let isSession (run: Runs.Run) : bool = lastAttempt run |> Option.exists (fun a -> a.Way = HostAdapters.sessionWay)

let private runsOfOpen (root: string) : (string * Runs.Run) list =
    [ for dir in Workspace.openSessions root do
          for r in fst (Runs.listRuns dir) do string (Path.GetFileName dir), r ]

let private real (path: string) = PathSafety.onDiskCase (PathSafety.realPath path)

/// The card a chat works on now: its own by the record above, still out, and the chat stands in the folder of the card. Such a
/// chat counts as an agent (FR-009), on every host.
let worksOn (root: string) (chat: string option) (cwd: string option) : Binding option =
    match chat, cwd with
    | Some chat, Some cwd ->
        ofChat root chat
        |> List.tryFind (fun b ->
            let isOut =
              not b.Refused
              &&
                match Runs.tryReadRun (Runs.sessionDir root b.Session) b.Key with
                | Some(Ok r) -> r.State = Dispatched && fst (Attempts.currentMark r) = Some b.Mark
                | _ -> false
            isOut
            && (try
                    let here = real cwd
                    // the shell can name the real folder of a linked repo
                    PathSafety.isUnder (real b.Folder) here || (Repos.throughLink (Repos.linked b.Folder) here).IsSome
                with _ -> false))
    | _ -> None

/// A chat that hands cards out, or that a gate waits in, never becomes the session of a card, whatever its messages quote.
let handsOut (root: string) (chat: string) : bool =
    let isThis (c: string option) = c |> Option.exists (sameChat chat)
    Workspace.openSessions root
    |> List.map (Path.GetFileName >> string)
    |> List.exists (fun session ->
        isThis (RunGuard.lastChat root session)
        || RunGuard.openLocksOf root session
           |> List.exists (fun run -> match RunGuard.read root session run with Ok(Some l) -> l.OpenGates |> List.exists (fun g -> isThis g.Chat) | _ -> false))
    || runsOfOpen root |> List.exists (fun (_, r) -> Attempts.ofRun r |> List.exists (fun a -> isThis (a.Chat |> Option.map (fun c -> c.Id))))

/// A card of a session waits for its host session to begin.
let awaits (root: string) (session: string) : bool =
    fst (Runs.listRuns (Runs.sessionDir root session))
    |> List.exists (fun r ->
        r.State = Dispatched && isSession r && r.Host = Attempts.claude
        && (match fst (Attempts.currentMark r) with Some m -> recordOf root session m = NoRecord | None -> false))

/// Some card is out in a session of Claude Code.
let areOut (root: string) (session: string) : bool =
    fst (Runs.listRuns (Runs.sessionDir root session)) |> List.exists (fun r -> r.State = Dispatched && isSession r && r.Host = Attempts.claude)

/// What the first message of a chat with marks in it means.
type Arrival =
    /// Nothing for this chat.
    | Nothing
    /// The chat has this card now.
    | Arrived of Binding
    /// The chat is not the session of the card, with the reason.
    | Refused of string
    /// The message names the card, and is not what starts its session.
    | Names of string

/// The way out for the human when a chat is no session of a card.
let byMistake (chat: string) : string = $"If that is a mistake, the human makes it an ordinary chat again in a terminal: reins step forget --chat {chat}"

let private stopHere (chat: string) =
    $"Do not work on it here: say so to the human and stop. No message here answers a gate or a review from now on; the human uses another chat for that. {byMistake chat}"

let private briefOf (root: string) (session: string) (key: string) : string =
    Path.GetRelativePath(root, Path.Combine(Runs.runDir (Runs.sessionDir root session) key, "brief.md")).Replace('\\', '/')

/// What the desktop app puts before the words of `start_session` (trial of 2026-12-26).
let private appFrame = "Background (from the session that started this one):\n"

/// The message starts the session of the card and says nothing else: the text alone, as in a terminal, or in the frame of the
/// app after `Task:`. A message that only holds the text, whoever wrote it, does not.
let isStart (start: string) (prompt: string) : bool =
    let t = prompt.Replace("\r\n", "\n").Trim()
    let task = "\n\nTask:\n" + start
    t = start
    || (t.StartsWith(appFrame, StringComparison.Ordinal)
        && (match t.IndexOf(task, StringComparison.Ordinal) with
            | -1 -> false
            | at -> let rest = t.Substring(at + task.Length) in rest = "" || rest.StartsWith("\n\n", StringComparison.Ordinal)))

/// A message of a session of Claude Code with the mark of a card in it (FR-002): the first one binds it, since its id is not
/// known before. Whatever another session sent is no first message of a card: it would turn the chat of a human into one.
let arrive (root: string) (chat: string) (prompt: string) (now: DateTime) : Arrival =
    match Attempts.marksIn prompt with
    | [] -> Nothing
    | marks ->
        let message = RunGuard.messageOf prompt
        let starts (folder: string) (session: string) (key: string) (mark: string) =
            match message with
            | RunGuard.Words text -> isStart (HostAdapters.briefPrompt (briefOf folder session key) { Mark = Some(Attempts.markText mark); Chat = None }) text
            | _ -> false
        let isCard = isCardChat root chat
        let had = ofChat root chat
        let refuse (session: string) (key: string) (mark: string) (why: string) =
            let b = { Session = session; Key = key; Mark = mark; Host = Attempts.claude; Chat = chat; Folder = root; At = now; Refused = true }
            stepsDir root session |> Option.iter (fun d -> write (Path.Combine(d, $"{mark}-{chat.ToLowerInvariant()}.json")) b |> ignore)
            Refused $"reins: {why} {stopHere chat}"
        let has (r: Runs.Run) (mark: string) = Attempts.ofRun r |> List.exists (fun a -> a.Mark = Some mark && a.Way = HostAdapters.sessionWay && a.Host = Attempts.claude)
        let find (folder: string) =
            runsOfOpen folder |> List.tryPick (fun (session, r) -> marks |> List.tryFind (has r) |> Option.map (fun m -> session, r, m))
        match find root with
        // it goes on with its own card
        | Some(_, _, mark) when had |> List.exists (fun b -> b.Mark = mark && not b.Refused) -> Nothing
        | Some(session, r, mark) when not (starts root session r.Key mark) ->
            let why =
                match message with
                | RunGuard.Foreign what -> $"holds {what}"
                | RunGuard.Unclear | RunGuard.OnlyNotes -> "holds a part of a note of the app, or notes on both sides"
                | RunGuard.Words _ -> "is not its start text"
            // the chat that hands cards out quotes them all the time
            if isCard || handsOut root chat then Nothing
            else Names $"reins: this message names the mark of card {r.Key} of session {session}, but {why}, so this chat is an ordinary one and not the session of the card."
        | Some(session, r, _) when handsOut root chat ->
            Names $"reins: this is the start text of card {r.Key} of session {session}, but this chat hands cards out itself or shows a gate, so it is not the session of the card."
        | Some(session, r, mark) when isCard && not (had |> List.exists (fun b -> b.Mark = mark)) ->
            let was = match had with b :: _ -> $"card {b.Key} of session {b.Session}" | [] -> "another card"
            Refused $"reins: this chat was started for {was}, and a card takes a new session, so card {r.Key} of session {session} is not given to it. {stopHere chat}"
        | Some(session, r, mark) when r.State = Dispatched && fst (Attempts.currentMark r) = Some mark ->
            match bind root { Session = session; Key = r.Key; Mark = mark; Host = Attempts.claude; Chat = chat; Folder = root; At = now; Refused = false } with
            | Ok b when sameChat b.Chat chat -> Arrived b
            | Ok _ -> refuse session r.Key mark $"card {r.Key} of session {session} already has a session of its own, and this chat is another one."
            | Error e -> refuse session r.Key mark $"this chat could not be noted as the session of card {r.Key} ({e})."
        | Some(session, r, mark) -> refuse session r.Key mark $"the card {r.Key} of session {session} that this message starts is not open any more."
        | None ->
            // a host that put the session into a copy of the folder (FR-008)
            (try Repos.workspaceAndCopies root with _ -> [])
            |> List.filter (fun f -> RunGuard.projectId f <> RunGuard.projectId root)
            |> List.tryPick (fun f -> find f |> Option.filter (fun (session, r, mark) -> starts f session r.Key mark) |> Option.map (fun (session, r, mark) -> f, session, r.Key, mark))
            |> function
                | Some(folder, session, key, mark) -> refuse session key mark $"card {key} of session {session} works in {folder}, and this chat stands in {root}, where nothing of it would be seen."
                | None -> Nothing

// ---------------------------------------------------------------------------
// The state of a session (FR-007): one pure function per host
// ---------------------------------------------------------------------------

type State =
    /// No session has the card yet.
    | NotStarted
    /// Copilot: a start wrote something, and there is no session. The last line of it, and when.
    | DidNotStart of string * DateTime
    /// With the last sign of life.
    | Working of DateTime
    /// It asked then. No hook runs when the human refuses or stops it there, so whether it still waits is not known.
    | AskedForPermission of DateTime
    /// Claude Code: the turn is over. The human may go on in the same chat, so this is no end for sure.
    | TurnOver of DateTime
    /// Copilot: its program ended then, with the reason.
    | Ended of string * DateTime
    /// Copilot: somebody stopped it, and nothing was said to it since.
    | Stopped of DateTime
    /// Nothing tells. The human decides.
    | Unknown of string

let stateName (s: State) : string =
    match s with
    | NotStarted -> "not_started"
    | DidNotStart _ -> "did_not_start"
    | Working _ -> "working"
    | AskedForPermission _ -> "asked_for_permission"
    | TurnOver _ -> "turn_over"
    | Ended _ -> "ended"
    | Stopped _ -> "stopped"
    | Unknown _ -> "unknown"

/// What the hooks see of a session of Claude Code.
type Sign =
    /// A message or a call of a tool.
    | Busy
    /// PermissionRequest, or Notification `permission_prompt`. Any later sign ends it.
    | Permission
    /// Stop.
    | Turn

let private signName (s: Sign) = match s with Busy -> "busy" | Permission -> "permission" | Turn -> "turn_over"

/// No sign for so long says nothing: the app may be closed, or a command takes long.
let claudeState (quietMin: int) (bound: DateTime option) (last: (Sign * DateTime) option) (now: DateTime) : State =
    match bound, last with
    | None, _ -> NotStarted
    | Some _, Some(Permission, at) -> AskedForPermission at
    | Some _, Some(Turn, at) -> TurnOver at
    | Some at, _ ->
        let at = match last with Some(_, t) -> t | None -> at
        if (now - at).TotalMinutes > float quietMin then Unknown $"no sign of it for more than {quietMin} minutes (the last one at {Runs.utcStamp at})" else Working at

/// Who holds a file `inuse.<pid>.lock` of Copilot. A pid is given again, so a program that began after the file was written is
/// another one.
type Holder =
    | Alive
    | Gone
    | NotTold

let holderOf (lockAt: DateTime) (started: Result<DateTime option, unit>) : Holder =
    match started with
    | Error() -> NotTold
    | Ok None -> Gone
    // the clock of a file and of a process differ a little
    | Ok(Some t) -> if t > lockAt.AddSeconds 2.0 then Gone else Alive

/// One turn follows another at once, so a program that waits is told by a while without an event.
let private quietSeconds = 10.0

/// `folder`: its folder is there. `last`: the type and time of the last event it wrote that says something of its state;
/// `abort` when it was stopped, `permission.requested` while a question is open.
let copilotState (folder: bool) (holders: Holder list) (last: (string * DateTime) option) (now: DateTime) : State =
    if not folder then NotStarted
    elif List.contains Alive holders then
        match last with
        | Some("permission.requested", at) -> AskedForPermission at
        | Some(("assistant.turn_end" | "abort" | "session.error"), at) when (now - at).TotalSeconds > quietSeconds -> TurnOver at
        | Some(_, at) -> Working at
        | None -> Working now
    elif List.contains NotTold holders then Unknown "whether its program still runs cannot be told"
    else
        match last with
        | Some("abort", at) -> Stopped at
        | Some(("session.shutdown" | "session.error") as how, at) -> Ended(how, at)
        | _ when not holders.IsEmpty -> Ended("its program is gone", (match last with Some(_, at) -> at | None -> now))
        | _ -> Unknown "it wrote no end, and no program holds it"

// --- what is read for them ---

let private lastPath (root: string) (b: Binding) : string option = stepsDir root b.Session |> Option.map (fun d -> Path.Combine(d, b.Mark + ".last"))

let private lastSign (root: string) (b: Binding) : (Sign * DateTime) option =
    lastPath root b
    |> Option.bind readJson
    |> Option.bind (fun o ->
        match [ Busy; Permission; Turn ] |> List.tryFind (fun s -> Some(signName s) = str o "sign"), str o "at" |> Option.bind RunGuard.parseTime with
        | Some s, Some at -> Some(s, at)
        | _ -> None)

let private modelsIn (o: JsonObject) : string list =
    match o["models"] with
    | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> Seq.toList
    | _ -> []

/// A hook ran in a chat: a sign of life of the card it has. `model`: the one the chat itself works with, when the hook says so.
let noteWith (root: string) (chat: string option) (sign: Sign) (model: string option) (now: DateTime) : unit =
    match chat |> Option.map (ofChat root >> List.filter (fun b -> not b.Refused)) with
    | Some(b :: _) when b.Host = Attempts.claude ->
        let o = JsonObject()
        let before = lastPath root b |> Option.bind readJson |> Option.map modelsIn |> Option.defaultValue []
        let models = JsonArray()
        for m in before @ Option.toList model |> List.distinct |> List.truncate 10 do models.Add(JsonValue.Create m)
        if models.Count > 0 then o["models"] <- models
        o["sign"] <- JsonValue.Create(signName sign)
        o["at"] <- JsonValue.Create(now.ToUniversalTime().ToString "o")
        lastPath root b |> Option.iter (fun p -> Registry.writeUserState p (o.ToJsonString() + "\n") |> ignore)
    | _ -> ()

let note (root: string) (chat: string option) (sign: Sign) (now: DateTime) : unit = noteWith root chat sign None now

/// The session of the card worked with another model than the card names. Only full names are compared: the manifest may say
/// `haiku`, and which one that is the host decides. `[1m]` and a date at the end are the same model.
let otherModel (root: string) (session: string) (run: Runs.Run) : string option =
    let plain (m: string) = Regex.Replace(m.Trim().ToLowerInvariant(), @"(-\d{8})?(\[1m\])?\z", "")
    match run.Model, lastAttempt run with
    | Some asked, Some { Mark = Some mark; Way = way; Host = host } when way = HostAdapters.sessionWay && host = Attempts.claude && (plain asked).StartsWith("claude-", StringComparison.Ordinal) ->
        match bindingOf root session mark |> Option.bind (lastPath root) |> Option.bind readJson |> Option.map modelsIn |> Option.defaultValue [] |> List.filter (fun m -> plain m <> plain asked) with
        | [] -> None
        | others -> Some $"""card {run.Key} asks for the model {asked}, and its session worked with {String.Join(", ", others)}"""
    | _ -> None

let private startedAt (pid: int) : Result<DateTime option, unit> =
    try
        use p = Process.GetProcessById pid
        Ok(Some(p.StartTime.ToUniversalTime()))
    with
    | :? ArgumentException | :? InvalidOperationException -> Ok None
    | _ -> Error()

/// The type and time of the last whole line of a log of Copilot. A session that is stopped writes `abort`, and then its end
/// like any other one: `abort` when nothing was said to it after that. What hooks and the count of tokens write after the end of
/// a turn says nothing here. A log that cannot be read counts with the time of its file.
let private lastEvent (path: string) : (string * DateTime) option =
    try
        use s = Registry.openShared path
        s.Seek(-(min s.Length 262_144L), SeekOrigin.End) |> ignore
        use r = new StreamReader(s)
        let lines =
            r.ReadToEnd().Split '\n'
            |> Seq.rev
            |> Seq.choose (fun line ->
                try
                    match JsonNode.Parse line with
                    | :? JsonObject as o ->
                        let request = match o["data"] with :? JsonObject as d -> str d "requestId" | _ -> None
                        str o "type"
                        |> Option.filter (fun t -> not (t.StartsWith("hook.", StringComparison.Ordinal) || t = "session.usage_record"))
                        |> Option.map (fun t -> (t, str o "timestamp" |> Option.bind RunGuard.parseTime |> Option.defaultValue (File.GetLastWriteTimeUtc path)), request)
                    | _ -> None
                with _ -> None)
            |> Seq.toList
        let events = List.map fst lines
        let answered = lines |> List.choose (fun ((t, _), id) -> if t = "permission.completed" then id else None) |> Set.ofList
        // a question of a turn that is over waits no more
        let question =
            lines
            |> List.takeWhile (fun ((t, _), _) -> t <> "assistant.turn_end" && t <> "abort" && t <> "user.message")
            |> List.tryPick (fun (e, id) -> if fst e = "permission.requested" && not (id |> Option.exists answered.Contains) then Some e else None)
        match events, question with
        | [], _ -> Some("", File.GetLastWriteTimeUtc path)
        | (("session.shutdown" | "session.error"), _) :: _, _ | _, None ->
            let name, at = events.Head
            match events |> List.tryPick (fun (t, _) -> if t = "abort" || t = "user.message" then Some t else None) with
            | Some "abort" -> Some("abort", at)
            | _ -> Some(name, at)
        | _, asked -> asked
    with _ -> if File.Exists path then Some("", File.GetLastWriteTimeUtc path) else None

/// The programs that hold a session of Copilot, or did.
let private locksOf (folder: string) : (int * Holder) list =
    [ for f in (try Directory.GetFiles(folder, "inuse.*.lock") with _ -> [||]) do
          let m = Regex.Match(string (Path.GetFileName f), @"\Ainuse\.(\d{1,9})\.lock\z")
          if m.Success then
              let pid = int m.Groups[1].Value
              pid, holderOf (File.GetLastWriteTimeUtc f) (startedAt pid) ]

/// What a session of Copilot prints, one JSON object per line. It holds what the agent read, so it is no output of the step.
let outputFile (mark: string) : string = $"session-{mark}.jsonl"

let isOutputFile (name: string) : bool = Regex.IsMatch(name, @"\Asession-[2-9a-hjkmnp-z]{10}\.jsonl\z")

let private outputPath (root: string) (session: string) (key: string) (mark: string) : string =
    Path.Combine(Runs.runDir (Runs.sessionDir root session) key, outputFile mark)

/// The last line that Copilot printed there, and when; None when it printed nothing.
let private lastPrinted (path: string) : (string * DateTime) option =
    try
        if not (File.Exists path) || FileInfo(path).Length = 0L then None
        else
            use s = Registry.openShared path
            s.Seek(-(min s.Length 4096L), SeekOrigin.End) |> ignore
            use r = new StreamReader(s)
            let line = r.ReadToEnd().Split '\n' |> Array.map (fun l -> l.Trim()) |> Array.filter ((<>) "") |> Array.tryLast |> Option.defaultValue "" |> HandoffRules.oneLine
            Some((if line.Length > 200 then line.Substring(0, 200) + "…" else line), File.GetLastWriteTimeUtc path)
    with _ -> None

let private readCopilot (output: string) (chat: string) (now: DateTime) : State =
    let folder = Path.Combine((UsageLogs.roots ()).Copilot, chat)
    let printed = lastPrinted output
    if not (Directory.Exists folder) then
        match printed with
        // it may be starting
        | Some(line, at) when (now - at).TotalSeconds > quietSeconds -> DidNotStart(line, at)
        | _ -> NotStarted
    else
        // one that went on and ended before it wrote into its log ended all the same
        let later (at: DateTime) = match printed with Some(_, t) when t > at -> t | _ -> at
        match copilotState true (List.map snd (locksOf folder)) (lastEvent (Path.Combine(folder, "events.jsonl"))) now with
        | Ended(how, at) -> Ended(how, later at)
        | Stopped at -> Stopped(later at)
        | state -> state

/// The state of the session of an attempt. Whose it is stands in the per-user state: `run.json` could name any chat.
let private stateOfAttempt (root: string) (session: string) (quietMin: int) (key: string) (a: Attempts.Attempt) (now: DateTime) : State =
    match a.Mark with
    | None -> Unknown "its card has no mark"
    | Some mark ->
        match recordOf root session mark with
        | Unreadable -> Unknown "the record of its session cannot be read"
        | NoRecord -> NotStarted
        | Record b when b.Host = Attempts.copilot -> readCopilot (outputPath root session key mark) b.Chat now
        | Record b -> claudeState quietMin (Some b.At) (lastSign root b) now

/// The state of the session of the card that is out.
let stateOf (root: string) (session: string) (quietMin: int) (run: Runs.Run) (now: DateTime) : State =
    match lastAttempt run with
    | Some a -> stateOfAttempt root session quietMin run.Key a now
    | None -> Unknown "its card has no mark"

/// What `step next` does with a card that is out in a session.
type Turn =
    /// The same card once more: no session has it.
    | Same
    /// The card is not given out; what to say instead.
    | Wait of string
    /// The same card goes on in the same session, with the reason.
    | Resume of string
    /// No session began although somebody started one: the same card once more, with the reason.
    | StartAgain of string
    /// A new card for a new session, with the reason. It is no failure of the agent.
    | Again of string

/// `takesBack`: how long a session whose turn is over stays the one of the card, since the human may go on there. `ended`: how
/// many sessions before this one ended without a handoff, in a row. After two the human decides, or it could go on for ever.
/// `once`: when the card went out again to go on in its session, or after a start that failed; each happens once.
let decide (session: string) (key: string) (look: string) (takesBack: int) (ended: int) (once: DateTime option) (hasHandoff: bool) (state: State) (now: DateTime) : Turn =
    let retry = $"reins step next {session} --retry {key}"
    let again (why: string) =
        if ended < 1 then Again why
        else
            Wait $"card {key}: two sessions in a row ended without a handoff (the last one: {why}). Tell the human, who decides. {look} One more session, in a terminal: {retry}; or a subagent: take the role of the card out of orchestration.run_in, and then in a terminal: {retry} --accept-protected"
    match state with
    | _ when hasHandoff -> Wait $"card {key} has its handoff: run reins step done {session} {key}"
    | NotStarted -> Same
    | Working at -> Wait $"card {key} works in its own session (last sign {Runs.utcStamp at}); start nothing for it and wait. {look}"
    | AskedForPermission at ->
        Wait $"card {key}: its session asked for a permission {max 0 (int (now - at).TotalMinutes)} min ago; whether it still waits is not known. Tell the human, who answers or goes on in that session. {look} To give the card to a new session, in a terminal: {retry}"
    | TurnOver at when (now - at).TotalMinutes <= float takesBack ->
        Wait $"card {key}: the turn of its session ended at {Runs.utcStamp at} without a handoff. Tell the human, who can go on there. {look} After {takesBack} minutes step next gives the card to a new session; at once in a terminal: {retry}"
    | TurnOver at -> again $"its turn ended at {Runs.utcStamp at} without a handoff"
    // nobody went on with it yet
    | DidNotStart(_, at) | Ended(_, at) | Stopped at when once |> Option.exists (fun r -> at <= r) -> Same
    | DidNotStart(line, _) when once.IsNone -> StartAgain $"Copilot printed: {line}"
    | DidNotStart(line, _) -> Wait $"card {key}: its session did not start, two times now (Copilot printed: {line}). Tell the human, who decides. {look} To give the card to a new session, in a terminal: {retry}"
    | Stopped at -> Wait $"card {key}: its session was stopped at {Runs.utcStamp at} without a handoff, so it does not go on by itself. Tell the human, who decides. {look} To give the card to a new session, in a terminal: {retry}"
    | Ended(how, _) when once.IsNone -> Resume $"the session ended without a handoff ({how})"
    | Ended(how, _) -> Wait $"card {key}: its session ended without a handoff, went on, and ended without one again ({how}). Tell the human, who decides. {look} To give the card to a new session, in a terminal: {retry}"
    | Unknown why -> Wait $"card {key}: what its session does is not known ({why}). Tell the human, who decides. {look} To give the card to a new session, in a terminal: {retry}"

// ---------------------------------------------------------------------------
// The card (FR-004)
// ---------------------------------------------------------------------------

/// What tells the program of a chat of Claude Code, as its hooks have it: CLAUDE_CODE_ENTRYPOINT. Tests give their own.
let private entryOverride = Threading.AsyncLocal<string option option>()

let withEntry (entry: string option) (f: unit -> 'a) : 'a =
    let before = entryOverride.Value
    entryOverride.Value <- Some entry
    try f () finally entryOverride.Value <- before

let entry () : string option =
    entryOverride.Value |> Option.defaultWith (fun () -> Environment.GetEnvironmentVariable "CLAUDE_CODE_ENTRYPOINT" |> Option.ofObj)

type Forms = { Desktop: bool; Terminal: bool }

/// Not known: both, and the card says which is for what.
let formsFor (entry: string option) : Forms =
    match entry with
    | Some "claude-desktop" -> { Desktop = true; Terminal = false }
    | Some "cli" -> { Desktop = false; Terminal = true }
    | _ -> { Desktop = true; Terminal = true }

/// The terminal form was built from the documentation and never run. Delete this line when it was tried.
let terminalNotTried = "not tried yet with a real claude"

/// `claude auth status` says who is signed in in the terminal, which is not the sign-in of the desktop app.
let private signInOverride = Threading.AsyncLocal<(unit -> Result<unit, string>) option>()

let withSignIn (check: unit -> Result<unit, string>) (f: unit -> 'a) : 'a =
    let before = signInOverride.Value
    signInOverride.Value <- Some check
    try f () finally signInOverride.Value <- before

/// The answer of `claude auth status` (pure).
let isSignedIn (output: string) : bool =
    try
        match JsonNode.Parse(output.Substring(output.IndexOf '{', output.LastIndexOf '}' - output.IndexOf '{' + 1)) with
        | :? JsonObject as o -> (match o["loggedIn"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false)
        | _ -> false
    with _ -> false

let signedIn (project: string) : Result<unit, string> =
    match signInOverride.Value with
    | Some check -> check ()
    | None ->
        match Tools.resolveExecutable "claude" with
        | None -> Error "claude is not on PATH: the human installs Claude Code for the terminal"
        | Some exe ->
            let r = Tools.runArgv exe [ "auth"; "status" ] project 10_000
            if isSignedIn r.Output then Ok()
            elif r.Cut then Error $"whether claude in the terminal is signed in is not known: {Tools.cutWords}"
            else Error "claude in the terminal is not signed in (the sign-in of the desktop app does not count there): the human runs claude auth login in a terminal"

let private shellQuoted (s: string) = "'" + s.Replace("'", "'\\''") + "'"

/// The whole command of the terminal form, for the Bash tool of the coordinator. An option and its value are one word, so no
/// value can become an option. The setting keeps the session in this folder (FR-008).
let terminalCommand (root: string) (briefPath: string) (mark: string) (model: string option) (key: string) : string =
    let words =
        [ yield $"--name=reins-{key}"
          yield """--settings={"worktree":{"bgIsolation":"none"}}"""
          match model with
          | Some m -> yield $"--model={m}"
          | None -> ()
          yield HostAdapters.briefPrompt briefPath { Mark = Some(Attempts.markText mark); Chat = None } ]
    $"cd {shellQuoted root} && claude --bg " + String.Join(" ", words |> List.map shellQuoted)

/// The title a card gives its session in the desktop app. The hooks do not tell the id the app has for it, so this is how the
/// human finds it.
let titleOf (session: string) (key: string) : string =
    let title = $"reins {session} {key}"
    if title.Length > 59 then title.Substring(0, 59) else title

/// `start_session` wants it, at least 80 characters.
let private background =
    "This session works on one card of a run of reins in this folder. All it needs stands in the brief that the task names. The human follows the run in the chat that started this session."

/// The arguments of the tool `start_session` of the desktop app, unchanged.
let private desktopArguments (root: string) (briefPath: string) (mark: string) (model: string option) (session: string) (key: string) : JsonObject =
    let handle = Regex.Replace(key.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim '-'
    let cut (n: int) (s: string) = if s.Length > n then s.Substring(0, n) else s
    let o = JsonObject()
    // the human asked for it: `orchestration.run_in` in the manifest
    o["initiation"] <- JsonValue.Create "user_asked"
    o["context"] <- JsonValue.Create "fresh"
    o["title"] <- JsonValue.Create(titleOf session key)
    o["name"] <- JsonValue.Create((cut 13 handle).Trim('-') + "-" + mark)
    o["cwd"] <- JsonValue.Create root
    o["use_worktree"] <- JsonValue.Create false
    model |> Option.iter (fun m -> o["model"] <- JsonValue.Create m)
    o["prompt"] <- JsonValue.Create(HostAdapters.briefPrompt briefPath { Mark = Some(Attempts.markText mark); Chat = None })
    o["background"] <- JsonValue.Create background
    o

let private refusedByApp =
    "The app starts no session in a turn that no message of the human began. Then say so to the human and wait for their next message; start no subagent instead."

/// `dispatch` of a card that runs in a session of Claude Code.
let dispatchObject (forms: Forms) (signIn: unit -> Result<unit, string>) (root: string) (briefPath: string) (mark: string) (model: string option) (session: string) (key: string) : JsonObject =
    let d = JsonObject()
    d["host"] <- JsonValue.Create Attempts.claude
    d["isolation"] <- JsonValue.Create HostAdapters.hostSession
    d["way"] <- JsonValue.Create HostAdapters.sessionWay
    if forms.Desktop then
        let x = JsonObject()
        x["for"] <- JsonValue.Create "a chat of the Claude desktop app"
        x["tool"] <- JsonValue.Create "start_session"
        x["why"] <- JsonValue.Create $"the human set orchestration.run_in in pipeline.manifest.json, so that cards of this role run in a session of their own; that is why initiation is user_asked"
        x["arguments"] <- desktopArguments root briefPath mark model session key
        x["when_refused"] <- JsonValue.Create refusedByApp
        d["desktop"] <- x
    if forms.Terminal then
        let x = JsonObject()
        x["for"] <- JsonValue.Create "Claude Code in a terminal"
        x["note"] <- JsonValue.Create terminalNotTried
        match signIn () with
        | Ok() -> x["command"] <- JsonValue.Create(terminalCommand root briefPath mark model key)
        | Error needs -> x["needs"] <- JsonValue.Create $"{needs}, and then: reins step next {session}"
        d["terminal"] <- x
    d

/// `allowed` of a card for Copilot (FR-016): the rules, and what it means that there are no others.
let private allowedObject (session: string) (key: string) (role: string) (rules: string list) (list: string list option) (proposal: string list) : JsonObject =
    let texts (xs: string list) = JsonArray([| for x in xs -> JsonValue.Create x :> JsonNode |])
    let a = JsonObject()
    a["rules"] <- texts rules
    let denied = "Nobody can answer in such a session, so what is not allowed is denied at once, and Copilot goes on without it."
    match list with
    | Some _ -> a["note"] <- JsonValue.Create $"The handoff file, and the list {CopilotHost.allowKey role} of the manifest. {denied}"
    | None ->
        let says = $"The manifest has no list for the role {role} ({CopilotHost.allowKey role}), so only the handoff file may be written. {denied} A card that has to change files or to run commands cannot do its work then."
        if proposal.IsEmpty then a["note"] <- JsonValue.Create says
        else
            let wide = match proposal |> List.filter CopilotHost.isWide with [] -> "" | es -> $""" Wide in it: {String.Join(", ", es |> List.map CopilotHost.wideText)}; say so to the human."""
            a["note"] <- JsonValue.Create $"{says}{wide} Show the human the proposal before you start it; the human writes it into pipeline.manifest.json or not, never you. The manifest is a protected file, so after that the human runs in a terminal: reins step next {session} --retry {key} --accept-protected, which gives the card out again with the list."
            let inside (name: string) (value: JsonNode) = let o = JsonObject() in o[name] <- value; o
            a["proposal"] <- inside "orchestration" (inside "hosts" (inside "copilot" (inside "allow_tools" (inside role (texts proposal)))))
    a

/// `dispatch` of a card that runs in a session of Copilot (FR-014): the command for the shell, apart from it, so that its end is
/// not the end of the session; and the same in a window, for a step that needs the human. `resume`: the session has begun.
let copilotObject (root: string) (briefPath: string) (session: string) (key: string) (role: string) (mark: string) (chat: string) (resume: bool) (model: string option) (extra: string list) (list: string list option) (proposal: string list) : JsonObject =
    let sdir = Runs.sessionDir root session
    let prompt = HostAdapters.briefPrompt briefPath { Mark = Some(Attempts.markText mark); Chat = None }
    let prompt = if resume then $"Go on with this card: your session broke off before the handoff was written. {prompt}" else prompt
    let rules = CopilotHost.writeRule (Runs.handoffPath sdir key) :: defaultArg list [] |> List.distinct
    let words (flag: string) (output: string list) =
        [ flag; prompt; "-C"; root ]
        @ (if resume then [ $"--resume={chat}" ] else [ "--session-id"; chat; "--name"; $"reins-{key}" ])
        @ output
        @ (match model with Some m -> [ "--model"; m ] | None -> [])
        @ extra
        @ [ for r in rules -> $"--allow-tool={r}" ]
    let quoted (args: string list) = String.Join(" ", args |> List.map shellQuoted)
    let headless = words "-p" [ "--output-format"; "json" ]
    let output = outputPath root session key mark
    // set in the environment each of the two would allow what the list does not
    let copilot = "env -u COPILOT_ALLOW_ALL -u COPILOT_ASSISTED_APPROVAL copilot"
    let d = JsonObject()
    d["host"] <- JsonValue.Create Attempts.copilot
    d["isolation"] <- JsonValue.Create HostAdapters.hostSession
    d["way"] <- JsonValue.Create HostAdapters.sessionWay
    model |> Option.iter (fun m -> d["model"] <- JsonValue.Create m)
    d["command"] <- JsonValue.Create $"nohup {copilot} {quoted headless} </dev/null >>{shellQuoted output} 2>&1 &"
    d["argv"] <- JsonArray([| for x in "copilot" :: headless -> JsonValue.Create x :> JsonNode |])
    d["cwd"] <- JsonValue.Create root
    d["output"] <- JsonValue.Create(Path.GetRelativePath(root, output).Replace('\\', '/'))
    d["allowed"] <- allowedObject session key role rules list proposal
    let t = JsonObject()
    t["for"] <- JsonValue.Create "a step that needs the human: the human runs it in a terminal in place of the command, and answers there"
    let interactive = words "-i" []
    t["command"] <- JsonValue.Create $"{copilot} {quoted interactive}"
    d["terminal"] <- t
    d

/// The commands that may start a session now, with the host: of the cards that are out and that no session works on (FR-001,
/// FR-004).
let startCommands (root: string) : (string * string) list =
    [ for (session, r) in runsOfOpen root do
          match lastAttempt r with
          | Some { Mark = Some mark; Host = host } when host = Attempts.claude && r.State = Dispatched && isSession r && recordOf root session mark = NoRecord ->
              let brief = briefOf root session r.Key
              // the folder as the card spells it, when it is this one
              match (lastAttempt r).Value.Folder with
              | Some folder when real folder = real root -> host, terminalCommand folder brief mark r.Model r.Key
              | _ -> ()
          | Some { Mark = Some mark; Host = host } when host = Attempts.copilot && r.State = Dispatched && isSession r ->
              match stateOf root session 30 r DateTime.UtcNow, startPath root session mark with
              | (NotStarted | DidNotStart _ | Ended _ | Stopped _), Some path when File.Exists path -> host, File.ReadAllText path
              | _ -> ()
          | _ -> () ]

/// The session of the last attempt goes into its record. Claude Code gives the id only when the session has begun.
let noteChat (root: string) (session: string) (run: Runs.Run) (extra: JsonObject) : unit =
    match lastAttempt run with
    | Some { Mark = Some mark; AgentChat = None; Way = way } when way = HostAdapters.sessionWay ->
        bindingOf root session mark |> Option.iter (fun b -> Attempts.setAgentChat b.Chat extra)
    | _ -> ()

// ---------------------------------------------------------------------------
// What is shown of a session (FR-006, FR-010)
// ---------------------------------------------------------------------------

/// How the human does something with a session: in words, and the command alone when there is one that can be copied.
type HowTo = { Text: string; Command: string option }

let private inTerminal (command: string) : HowTo = { Text = $"in a terminal: {command}"; Command = Some command }

/// How the human opens the session of an attempt; None when there is none to open.
let private openHow (root: string) (session: string) (key: string) (a: Attempts.Attempt) (state: State) : HowTo option =
    match state, a.Mark |> Option.bind (bindingOf root session) with
    | NotStarted, _ -> None
    | DidNotStart _, _ -> a.Mark |> Option.map (fun mark -> inTerminal $"cat {shellQuoted (outputPath root session key mark)}")
    | Working _, Some b when b.Host = Attempts.copilot -> Some(inTerminal $"tail -f {shellQuoted (outputPath root session key b.Mark)}")
    // its program runs, and a second one on the same session is asked about, which nobody should allow
    | (AskedForPermission _ | TurnOver _), Some b when b.Host = Attempts.copilot -> Some { Text = "the terminal window where it runs"; Command = None }
    | _, Some b when b.Host = Attempts.copilot -> Some(inTerminal $"copilot --resume={b.Chat}")
    | _ when a.Host = Attempts.copilot -> None
    | _ -> Some { Text = $"the session \"{titleOf session key}\" in the list of the desktop app; or in a terminal: claude agents"; Command = Some "claude agents" }

/// The programs of Copilot that hold the session.
let private programsOf (chat: string) : int list =
    locksOf (Path.Combine((UsageLogs.roots ()).Copilot, chat)) |> List.choose (fun (pid, holder) -> if holder = Alive then Some pid else None)

let lookAt (root: string) (session: string) (run: Runs.Run) (state: State) : string =
    match lastAttempt run |> Option.bind (fun a -> openHow root session run.Key a state) with
    | Some how -> $"To look, {how.Text}."
    | None -> ""

/// The session of a card that is out, for the board, the dashboard and the queue.
type Shown =
    { Host: string
      State: State
      /// Since when it is in this state; for one that works its last sign.
      Since: DateTime option
      Title: string
      /// None: there is nothing to open.
      Open: HowTo option
      /// None: there is nothing to stop, or no program is known.
      Stop: HowTo option }

let private showAttempt (root: string) (session: string) (quietMin: int) (run: Runs.Run) (a: Attempts.Attempt) (now: DateTime) : Shown =
    let state = stateOfAttempt root session quietMin run.Key a now
    let isCopilot = a.Host = Attempts.copilot
    { Host = a.Host
      State = state
      Since =
        (match state with
         | Working at | AskedForPermission at | TurnOver at | Ended(_, at) | Stopped at | DidNotStart(_, at) -> Some at
         | NotStarted -> run.DispatchedAt |> Option.bind RunGuard.parseTime
         | Unknown _ -> None)
      Title = (if isCopilot then $"reins-{run.Key}" else titleOf session run.Key)
      Open = openHow root session run.Key a state
      Stop =
        (match state with
         | NotStarted | DidNotStart _ | Ended _ | Stopped _ -> None
         | _ when not isCopilot -> Some { Text = "in that session of the desktop app; or in a terminal: claude stop, with its id from claude agents"; Command = None }
         | _ ->
             match a.Mark |> Option.bind (bindingOf root session) |> Option.map (fun b -> programsOf b.Chat) |> Option.defaultValue [] with
             | [] -> None
             | pids -> Some(inTerminal $"""kill {String.Join(" ", pids)}""")) }

let shown (root: string) (session: string) (quietMin: int) (run: Runs.Run) (now: DateTime) : Shown option =
    if run.State <> Dispatched || not (isSession run) then None
    else lastAttempt run |> Option.map (fun a -> showAttempt root session quietMin run a now)

/// The sessions of a run that are not the one of a card that is out, and still work: of an older attempt, or of a card that is
/// done. What a session of Claude Code did last is not told for one whose turn is over, so it is left out.
let stillWorking (root: string) (session: string) (quietMin: int) (run: Runs.Run) (now: DateTime) : Shown list =
    let attempts = Attempts.ofRun run |> List.filter (fun a -> a.Way = HostAdapters.sessionWay)
    let current = if run.State = Dispatched then lastAttempt run |> Option.map (fun a -> a.N) else None
    [ for a in attempts do
          if Some a.N <> current then
              let s = showAttempt root session quietMin run a now
              match s.State with
              | Working _ | AskedForPermission _ -> s
              | TurnOver _ when s.Host = Attempts.copilot -> s
              | _ -> () ]

/// What the human is asked about it and how it goes on, or None when it needs nobody. `quietMin`: so long a card may wait for
/// its session to begin.
let asks (session: string) (key: string) (quietMin: int) (s: Shown) (now: DateTime) : (string * string) option =
    let step = $"in the chat of the run: let the agent run reins step next {session}"
    let opened = match s.Open with Some how -> how.Text | None -> "its files"
    let another = $"for a new session, in a terminal: reins step next {session} --retry {key}"
    match s.State with
    | Working _ -> None
    | NotStarted when s.Since |> Option.forall (fun at -> (now - at).TotalMinutes <= float quietMin) -> None
    | NotStarted -> Some($"nobody has started the session of card {key}", $"{step}, and start it as the card says")
    | DidNotStart(line, _) -> Some($"the session of card {key} did not start: Copilot printed {line}", $"look: {opened}; then {step}, which gives the card out once more; or {another}")
    | AskedForPermission _ -> Some($"the session of card {key} asked for a permission; whether it still waits is not known", $"answer there: {opened}")
    | TurnOver _ -> Some($"the turn of the session of card {key} ended without a handoff", $"go on there: {opened}; or {step}")
    | Ended _ -> Some($"the session of card {key} ended without a handoff", $"{step}, which goes on with it once; or {another}")
    | Stopped _ -> Some($"the session of card {key} was stopped without a handoff", $"go on there: {opened}; or {another}")
    | Unknown why -> Some($"what the session of card {key} does is not known: {why}", $"look: {opened}; or {another}")

let private sayOf (key: string) (which: string) (s: Shown) : string =
    let look = match s.Open with Some how -> $" To look, {how.Text}." | None -> ""
    let stop = match s.Stop with Some how -> $" To stop it, {how.Text}." | None -> ""
    $"The {which} of card {key} may still be at work (state: {stateName s.State}), and reins stops none.{look}{stop}"

/// The sessions of a run that may still work, one line each: of the card that is out, of its older attempts, and after it.
let mayStillWork (root: string) (session: string) (run: Runs.Run) (now: DateTime) : string list =
    [ match shown root session 30 run now with
      | Some({ State = Working _ | AskedForPermission _ | TurnOver _ | Unknown _ } as s) -> sayOf run.Key "session" s
      | _ -> ()
      for s in stillWorking root session 30 run now do sayOf run.Key (if run.State = Dispatched then "older session" else "session") s ]

/// The same of all cards, for `step close`, which stops none.
let mayWork (root: string) (session: string) (now: DateTime) : string list =
    fst (Runs.listRuns (Runs.sessionDir root session)) |> List.collect (fun r -> mayStillWork root session r now)
