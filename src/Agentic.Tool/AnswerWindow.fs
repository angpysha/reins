module Agentic.Tool.AnswerWindow

// Spec 022 step 3: a window that takes one signed answer.
//
// - The dashboard has a known address, and a program that had it before may still show its own page there. So the signature is
//   made at another address: a random port, on both loopback addresses, for one answer and at most ten minutes.
// - Asking for a window is no answer, and stores nothing. The command of the answer runs up to the signature, so what it would
//   refuse is refused before anybody signs, and the window shows the text it would have signed.
// - After the signature the same command runs again, from the start, and gets the signature. It is the one that `--sign` in a
//   terminal calls, so there is no second way to an answer. What changed since makes another text, and that is refused.
// - It runs on a thread of its own: a gate resumes the engine, and the dashboard must not stand still for that.

open System
open System.Diagnostics
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

type Ask =
    | Gate of gate: string * verdict: string
    /// The answer as in a terminal: the line `review`, then a line for each point.
    | Review of round: int * answer: string

type Opened = { Port: int; Expires: DateTime }

/// How many may wait for a signature at once.
let maxOpen = 4

/// Without a sign of its page a window closes. A browser wakes a page in the background once a minute.
let private silence = TimeSpan.FromMinutes 3.0

/// After this time without a sign of its page a window gives its place to another answer, when all places are taken. A browser
/// wakes a page in the background once a minute at most, so a shorter time would take the window of a human who only looks at
/// another tab; the half minute more is for a slow computer. A page that was never opened gets the same time: the human can
/// open it by its link, when the browser blocked the tab.
let private unseen = TimeSpan.FromSeconds 90.0

/// A window from the app that was closed without an answer is named in the next one for this time. A program can close the window of the
/// human and ask for another answer, whose tab then comes to the front.
let private recent = TimeSpan.FromMinutes 5.0

/// The least time between two calls of the browser for the app.
let private betweenTabs = TimeSpan.FromSeconds 5.0

type private Phase =
    /// `problem`: why the last signature was not taken yet, "" for none.
    | Waiting of problem: string
    | Storing
    /// `chat`: the words to send to the agent, None when it has nothing to do.
    | Done of lines: string list * chat: string option
    | Refused of lines: string list
    | Closed

/// One answer by the command a terminal calls. Ok: what was recorded, and the words for the chat. `told`: the window said before the
/// signature that it looks hurried.
let private give (sign: Steps.Sign) (told: bool) (project: string) (session: string) (ask: Ask) : Result<string list * string option, Steps.NotDone> =
    let key = ref ""
    let sign: Steps.Sign = fun subject still -> sign subject still |> Result.map (fun s -> key.Value <- (fst s).Key; s)
    let next = Some $"I gave the answer in the dashboard. Go on with: reins step next {session}"
    PathSafety.withRoot project (fun () ->
        match ask with
        | Review(round, text) ->
            ReviewCli.answerReview sign project session round text
            |> Result.map (fun (a, lines) -> lines @ (if told then [] else a.Hurried) @ [ a.Next ], (if a.Outcome.Verdict = "changes_requested" then next else None))
        | Gate(gate, verdict) ->
            let at = DateTime.UtcNow
            let recorded () = $"{verdict} is recorded for gate {gate} (signed with {key.Value})" :: (if told then [] else Option.toList (Pace.keptSince at project session $"gate {gate}"))
            match Steps.answerGate sign project session gate verdict with
            | Ok d -> Ok(recorded () @ d.Reasons @ [ d.Next ], (if List.contains d.EngineStatus [ "aborted"; "completed"; "failed" ] then None else next))
            | Error(Steps.Recorded why) -> Ok(recorded () @ [ $"The run did not go on: {why}" ], next)
            | Error e -> Error e)

let private whyNot (e: Steps.NotDone) : string = match e with Steps.Busy why | Steps.No why | Steps.Recorded why -> why

let private node (s: string) : JsonNode = JsonValue.Create s

let private array (items: JsonNode seq) : JsonArray = JsonArray([| for i in items -> i |])

/// The answer in words: how many files are approved and by which words, and every comment.
let private reviewWords (project: string) (session: string) (round: int) (answer: string) : Result<JsonObject * ReviewStore.Round * ReviewParts.Plan, string> =
    ReviewStore.readRound project session round
    |> Result.bind (fun r ->
        ReviewParts.plan (Steps.notWaitedFor true project session) project session r answer
        |> Result.mapError (fun x -> String.Join("; ", x.Reasons @ x.ToAdd))
        |> Result.map (fun p ->
            let o = JsonObject()
            let counts = ReviewAnswer.counts round p.Answers |> Map.ofList
            let files = JsonObject()
            let marked = p.Answers |> List.filter (fun a -> a.State = "approved" && a.ApprovedIn = Some round && not a.Marks.IsEmpty) |> List.length
            for name, n in [ "changes", counts["changes"]; "marked", marked; "ok", counts["approved"] - counts["kept"] - ReviewParts.byRest p.Answers - marked; "rest", ReviewParts.byRest p.Answers; "kept", counts["kept"]; "unread", counts.TryFind ReviewAnswer.unread |> Option.defaultValue 0 ] do files[name] <- JsonValue.Create n
            o["kind"] <- node "review"
            o["round"] <- JsonValue.Create round
            o["verdict"] <- node p.Verdict
            o["files"] <- files
            o["notes"] <- array [ for n in fst (RepoDiff.toKnow project session r) @ (ReviewSince.read project session r |> Option.map (fun v -> v.Notes) |> Option.defaultValue []) -> node (Proof.visible n) ]
            o["comments"] <-
                array
                    [ for c in p.Comments do
                          let x = JsonObject()
                          for name, value in [ "id", c.Id; "kind", c.Kind; "place", ReviewParts.placeOf c; "text", c.Text ] do x[name] <- node (Proof.visible value)
                          x ]
            o, r, p))

/// Spec 022 FR-031, for the page of the window alone: the sentence on this answer, and nothing of the list or the pattern.
let private hurriedJson (told: Pace.Told) : JsonNode =
    let o = JsonObject()
    o["why"] <- node told.Why
    o["places"] <-
        array
            [ for path, why in told.Places do
                  let x = JsonObject()
                  x["path"] <- node (Proof.visible path)
                  x["why"] <- node (Proof.visible why)
                  x ]
    o

type private Window(project: string, session: string, ask: Ask, what: JsonObject, issued: Proof.Issued, numbers: Proof.Numbers, code: Result<ReviewShown.CodeNow list, string>, now: unit -> DateTime) =
    let gate = obj ()
    let mutable phase = Waiting ""
    let mutable seen = now ()
    let mutable opened = false
    let mutable closed = None
    let mutable work: Task = Task.CompletedTask

    let passkeys (store: Keys.Store) = [ for k in store.Keys do match k.Kind with Keys.Passkey p -> k.Name, p | Keys.Ssh _ -> () ]

    /// What the command gets for its signature. It runs after the human signed, so the subject is what is there now.
    let handOver (a: Proof.Assertion) (origin: string) (at: DateTime) : Steps.Sign =
        fun subject _ ->
            let text (n: string) = Proof.signedText n subject
            Keys.read ()
            |> Result.bind (fun store ->
                let keys = passkeys store
                numbers.Spend(issued.Number, at, text)
                |> Result.bind (fun i -> Proof.checkPasskey origin (List.map snd keys) i.Text a)
                |> Result.mapError (function
                    | Proof.AnswerChanged ->
                        let files = match ask with Gate _ -> RepoDiff.changedMeanwhile project (ReviewShown.codeChanged code (ReviewShown.codeNow project session)) | Review _ -> ""
                        "what the answer is given to changed while you were signing, so the signature is for something else:\n  " + String.Join("\n  ", Proof.changedLines issued.Text (text issued.Number)) + files
                    | why -> Proof.textOf why)
                |> Result.bind (fun used ->
                    let name = keys |> List.find (fun (_, k) -> k.CredentialId = used.CredentialId) |> fst
                    Keys.noteCount used
                    |> Result.map (fun _ ->
                        ({ Way = "passkey"; Key = name; PublicKey = Proof.base64Url used.PublicKey; Text = issued.Text; Signature = Proof.signatureOfPasskey a }: Proof.Signed), subject.Shown)))

    let store (a: Proof.Assertion) (origin: string) (at: DateTime) =
        let next =
            try
                match give (handOver a origin at) (not (isNull what["hurried"])) project session ask with
                | Ok(lines, chat) -> Done(lines, chat)
                // the number is not used up, so the same window takes another signature
                | Error(Steps.Busy why) -> Waiting $"{why} Nothing was stored; sign again."
                | Error e -> Refused [ whyNot e ]
            with ex -> Refused [ ex.Message ]
        lock gate (fun () ->
            seen <- now ()
            phase <- next)

    member val Port = 0 with get, set
    member val Stop: unit -> unit = ignore with get, set

    member _.Counts = lock gate (fun () -> match phase with Waiting _ | Storing -> true | _ -> false)

    member _.FromApp = what.ContainsKey "from_app"

    /// When it was closed without an answer, and what it was, for the human.
    member me.ClosedAt : (DateTime * string) option =
        let answer = (string what["verdict"]).Replace('_', ' ')
        lock gate (fun () -> closed |> Option.map (fun at -> at, Proof.visible $"{me.For} ({answer})"))

    /// The workspace and the session, for the human.
    member _.For = Proof.visible $"{IO.Path.GetFileName(IO.Path.TrimEndingDirectorySeparator project)} / {session}"

    /// Since when nobody looked, for a window that may give up its place: never opened first, then the one seen longest ago.
    member _.Idle() : (bool * DateTime) option =
        lock gate (fun () ->
            match phase with
            | Waiting _ when now () - seen > unseen -> Some(opened, seen)
            | _ -> None)

    /// Gives up its place, unless its page was seen in the meantime. The page can still ask what became of it.
    member me.GiveUp() : bool =
        lock gate (fun () ->
            if me.Idle().IsNone then false
            else
                phase <- Refused [ $"Nobody had looked at this window for {int unseen.TotalSeconds} seconds, and another answer took the place. Nothing was stored. Ask for a new window in the dashboard; your draft is still there." ]
                true)

    member _.Shown(touched: bool) : JsonObject =
        lock gate (fun () ->
            if touched then
                seen <- now ()
                opened <- true
            let o = what.DeepClone().AsObject()
            let state, problem, lines, chat =
                match phase with
                | Waiting problem -> "waiting", problem, [], None
                | Storing -> "storing", "", [], None
                | Done(lines, chat) -> "done", "", lines, chat
                | Refused lines -> "refused", "", lines, None
                | Closed -> "closed", "", [], None
            o["state"] <- node state
            o["problem"] <- node problem
            o["lines"] <- array [ for l in lines -> node l ]
            o["chat"] <- (match chat with Some c -> node c | None -> null)
            o["text"] <- node issued.Text
            o["known"] <- array [ for (_, k) in (match Keys.read () with Ok s -> passkeys s | Error _ -> []) -> node k.CredentialId ]
            o["expires"] <- node (Runs.utcStamp issued.Expires)
            o)

    /// A signature that is wrong in itself is refused and uses nothing up, or any program could close the window of the human.
    member me.Sign(a: Proof.Assertion) : Result<unit, string> =
        lock gate (fun () ->
            let at = now ()
            match phase with
            | Waiting _ when at > issued.Expires -> Error(Proof.textOf Proof.Expired)
            | Waiting _ ->
                let origin = Keys.origin me.Port
                Keys.read ()
                |> Result.bind (fun s -> Proof.checkPasskey origin (passkeys s |> List.map snd) issued.Text a |> Result.mapError Proof.textOf)
                |> function
                    // a key that was taken away meanwhile ends the window, as every other change does
                    | Error why when (match Keys.read () with Ok s -> not (passkeys s).IsEmpty | Error _ -> true) -> Error why
                    | _ ->
                        phase <- Storing
                        work <- Task.Factory.StartNew((fun () -> store a origin at), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                        Ok()
            | Storing -> Error "a signature was handed over already; it is being looked at"
            | Done _ | Refused _ | Closed -> Error "this window is used up; ask for a new one in the dashboard")

    member _.Close() = lock gate (fun () -> match phase with Waiting _ -> phase <- Closed; closed <- Some(now ()) | _ -> ())

    /// The time is over, or nobody looks at it: true when its server can go.
    member _.Over() : bool =
        lock gate (fun () ->
            let at = now ()
            match phase with
            | Storing -> false
            | Waiting _ when at > issued.Expires ->
                phase <- Refused [ "The time is over and nothing was stored. Ask for a new window in the dashboard; your draft is still there." ]
                false
            | _ -> at - seen > silence)

    member _.Work = lock gate (fun () -> work)

let private routesOf (w: Window) : Dashboard.Route list =
    let route (path: string) (verb: string) (f: JsonObject -> Result<JsonObject, int * string>) : Dashboard.Route = { Path = path; Method = verb; AtLocalhost = true; Answer = fun a -> f a.Body }
    [ route "/api/answer" "GET" (fun _ -> Ok(w.Shown true))
      route "/api/answer" "POST" (fun o -> w.Sign(KeyDesk.assertionOf o) |> Result.map (fun () -> w.Shown true) |> Result.mapError (fun why -> 409, why))
      route "/api/answer/close" "POST" (fun _ -> w.Close(); Ok(JsonObject())) ]

/// The windows of one dashboard. `page`: the page every one of them shows.
type Windows(page: string, now: unit -> DateTime) =
    let gate = obj ()
    let mutable all: Window list = []
    let mutable stopped = false
    /// The windows from the app that were closed without an answer, and when the browser was called last.
    let mutable closedBefore: (DateTime * string) list = []
    let mutable lastTab = DateTime.MinValue

    let sweep () =
        let over, rest = all |> List.partition (fun w -> w.Over())
        all <- rest
        closedBefore <- closedBefore @ [ for w in over do if w.FromApp then yield! Option.toList w.ClosedAt ] |> List.filter (fun (at, _) -> now () - at < recent)
        for w in over do w.Stop()

    /// Room for one more window. `give`: the place is needed now, not only asked for.
    /// `pane`: asked for in the pane of the app, where an agent can ask too: one at a time.
    let rec room (give: bool) (pane: bool) : Result<unit, string> =
        let taken = all |> List.filter (fun w -> w.Counts)
        let idle = taken |> List.choose (fun w -> w.Idle() |> Option.map (fun i -> i, w)) |> List.sortBy fst |> List.map snd
        match taken |> List.tryFind (fun w -> pane && w.FromApp), idle with
        | Some w, _ when not (List.contains w idle) ->
            // not replaced by the new one: a program could then put another answer in front of the human with one request
            Error $"A window that was asked for in the app is open already, for {w.For}. Answer it, or open this address in your browser and choose Close without an answer, then sign again: {Keys.origin w.Port}/#/sign\nWhen nobody looks at it, it makes room after {int unseen.TotalSeconds} seconds."
        | None, _ when pane && now () - lastTab < betweenTabs ->
            Error $"A window was opened in your browser {int (now () - lastTab).TotalSeconds} seconds ago. Sign again in some seconds."
        | Some w, _ when give -> w.GiveUp() |> ignore; room give pane
        | None, _ when taken.Length < maxOpen -> Ok()
        | None, [] ->
            let names = String.Join(", ", taken |> List.map (fun w -> w.For) |> List.distinct)
            Error $"{maxOpen} windows are in use already, for: {names}\nAnswer or close one of them. One that nobody looks at makes room after {int unseen.TotalSeconds} seconds. In a terminal it always works: reins review answer <session> --round N - --sign, or reins step done <session> <gate> --verdict <answer> --sign"
        | None, w :: _ when give && not (w.GiveUp()) -> room give pane
        | _ -> Ok()

    let openNow (project: string) (session: string) (ask: Ask) (seen: string option) (from: (string * string) option) (pane: bool) : Result<Opened, string> =
        let hasPasskey (s: Keys.Store) = s.Keys |> List.exists (fun k -> match k.Kind with Keys.Passkey _ -> true | Keys.Ssh _ -> false)
        sweep ()
        match Keys.read () with
        | Error e -> Error e
        | _ when stopped -> Error "the dashboard is ending"
        | Ok s when not (hasPasskey s) -> Error "there is no passkey that signs your answers; add one in a terminal: reins key add passkey"
        | Ok _ ->
        match room false pane with
        | Error e -> Error e
        | Ok() ->
            // up to the signature, which is not given: every check runs and nothing is stored
            let subject = ref None
            let result = give (fun s _ -> subject.Value <- Some s; Error "looked at") true project session ask
            match subject.Value, result with
            | None, Error e -> Error(whyNot e)
            | None, Ok _ -> Error "this answer needs no signature"
            | Some s, _ ->
                let words =
                    match ask with
                    | Gate(id, verdict) ->
                        let o = JsonObject()
                        for name, value in [ "kind", "gate"; "gate", id; "verdict", verdict ] do o[name] <- node value
                        Steps.hurriedAtGate project session id verdict "dashboard" (now ()) |> Option.iter (fun t -> o["hurried"] <- hurriedJson t)
                        Ok(o, (Steps.gateView project session id |> Result.map AnswerView.seenOfGate))
                    | Review(round, answer) ->
                        reviewWords project session round answer
                        |> Result.bind (fun (o, r, p) ->
                            // the words and the text come from two looks
                            if ReviewParts.signedLines r p <> s.Answer then Error "the files changed just now; try again"
                            else
                                let parts = ReviewParts.listOf project session r
                                Pace.foresee (now ()) (fun () ->
                                    { ReviewParts.paceAnswer project session r "dashboard" p.Verdict (ReviewParts.newlyApproved project session r p.Answers) p.Comments with Proven = true; At = Some(now ()) })
                                // the page has its own words for what can be done before the signature
                                |> Option.iter (fun h -> o["hurried"] <- hurriedJson (ReviewParts.paceTold "" (Result.defaultValue [] parts) h))
                                Ok(o, (parts |> Result.map (AnswerView.seenOfReview project session r))))
                match words with
                | Error e -> Error e
                | Ok(_, Error e) -> Error e
                | Ok(_, Ok there) when seen |> Option.exists ((<>) there) -> Error "what is shown for this answer changed since you loaded the page. Look at it again; your draft is kept"
                | Ok(what, _) ->
                    let numbers = Proof.Numbers()
                    let issued = numbers.Issue(now (), Signing.life, (fun n -> Proof.signedText n s))
                    match Signing.secretIn issued.Text with
                    | Some why -> Error why
                    | None ->
                        let question = match ask with Gate _ -> s.Question | Review(round, _) -> $"Review, round {round}"
                        for name, value in [ "question", question; "workspace", s.Workspace; "session", s.Session ] do what[name] <- node (Proof.visible value)
                        if pane then
                            what["from_app"] <- JsonValue.Create true
                            let closed = closedBefore @ (all |> List.filter (fun w -> w.FromApp) |> List.choose (fun w -> w.ClosedAt)) |> List.filter (fun (at, _) -> now () - at < recent)
                            if not closed.IsEmpty then
                                what["closed_before"] <- array [ for at, name in closed |> List.sortByDescending fst |> List.truncate 3 -> node $"A window for {name} was closed {int (now () - at).TotalSeconds} seconds ago without an answer" ]
                        from |> Option.iter (fun (address, id) -> what["dashboard"] <- node address; what["workspace_id"] <- node id)
                        let code = match ask with Gate _ -> ReviewShown.codeNow project session | Review _ -> Ok []
                        let w = Window(project, session, ask, what, issued, numbers, code, now)
                        room true pane
                        |> Result.bind (fun () -> Dashboard.Server.StartAnywhere(page, None, routesOf w))
                        |> Result.map (fun server ->
                            w.Port <- server.Port
                            w.Stop <- server.Stop
                            all <- w :: all
                            if pane then lastTab <- now ()
                            { Port = server.Port; Expires = issued.Expires })

    /// Asks for a window. `seen`: what the page showed, when a page asks (`AnswerView.seenOf…`). `from`: the address of the dashboard
    /// and its id of the workspace, for the way back. `pane`: the page in the pane of the desktop app asks.
    member _.Open(project: string, session: string, ask: Ask, seen: string option, ?from: string * string, ?pane: bool) : Result<Opened, string> =
        lock gate (fun () -> openNow project session ask seen from (defaultArg pane false))

    /// Those that wait for a signature or store one.
    member _.Waiting : int = lock gate (fun () -> all |> List.filter (fun w -> w.Counts) |> List.length)

    /// Takes away the ones whose time is over.
    member _.Sweep() = lock gate sweep

    /// An answer that is being stored is waited for; all others are gone.
    /// `say`: told when there is one.
    member _.Stop(say: string -> unit) =
        let ws = lock gate (fun () -> stopped <- true; all)
        for w in ws do w.Close()
        if ws |> List.exists (fun w -> w.Counts) then
            say "An answer is being stored; the dashboard ends when that is done. Ctrl+C again ends it at once: then look at the queue, and when the item still waits, answer it again."
        for w in ws do (try w.Work.Wait() with _ -> ())
        for w in ws do w.Stop()

// ---------------------------------------------------------------------------
// The requests of the dashboard
// ---------------------------------------------------------------------------

/// Opens an address in the browser of the human. False, or an exception, where that cannot be.
let inBrowser (url: string) : bool =
    match Process.Start(ProcessStartInfo(url, UseShellExecute = true)) with
    | null -> true // Windows gave it to a browser that runs
    | started ->
        use p = started
        not (p.WaitForExit 3000) || p.ExitCode = 0 // some openers go on as long as the browser

/// What the dashboard answers beside its page and the hub, and how to end it. `page`: the page of a window; `hub`: the document;
/// `openUrl`: opens an address in the browser of the human.
let forDashboardWith (now: unit -> DateTime) (openUrl: string -> bool) (page: string) (hub: unit -> JsonObject) : Dashboard.Route list * ((string -> unit) -> unit) =
    let windows = Windows(page, now)
    let timer = new Timer((fun _ -> try windows.Sweep() with _ -> ()), null, TimeSpan.FromSeconds 5.0, TimeSpan.FromSeconds 5.0)
    let textIn (o: JsonObject) (key: string) = match o[key] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None
    let numberIn (o: JsonObject) (key: string) = match o[key] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> Some n | _ -> None) | _ -> None
    let noSession = Error(404, "No such session.")
    let read (path: string) (f: string -> string -> Map<string, string> -> Result<JsonObject, int * string>) : Dashboard.Route =
        { Path = path; Method = "GET"; AtLocalhost = false
          Answer =
            fun a ->
                match a.Query.TryFind "workspace", a.Query.TryFind "session" with
                | Some w, Some s -> (match a.FolderOf w s with Some folder -> f folder s a.Query | None -> noSession)
                | _ -> noSession }
    let number (q: Map<string, string>) (key: string) = q.TryFind key |> Option.bind (fun v -> match Int32.TryParse(v, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with | true, n -> Some n | _ -> None)
    let seen (q: Map<string, string>) = q.TryFind "seen" |> Option.defaultValue ""
    let changes (q: Map<string, string>) = q.TryFind "changes" |> Option.defaultValue ""
    let missing = Error(404, "The request names no such thing.")
    // Spec 022 FR-030: what the human looks at here, for `reins pace`. `path`: the file that was opened.
    let looked (question: string, content: string) (folder: string) (s: string) (path: string option) =
        match path with
        | None -> Pace.noteShown DateTime.UtcNow folder s question content
        | Some path -> Pace.noteOpened DateTime.UtcNow folder s question content path
    let textOf (o: JsonObject) = match textIn o "kind" with Some "text" -> textIn o "path" | _ -> None
    let lookedAtRound (folder: string) (s: string) (round: int option) (path: string option) =
        match round |> Option.map (ReviewStore.readRound folder s) with
        | Some(Ok r) when (ReviewCli.takesNone folder s r).IsNone -> looked (ReviewParts.paceOf r) folder s path
        | _ -> ()
    let lookedAtGate (folder: string) (s: string) (gate: string) (path: string option) =
        match Steps.gateView folder s gate with
        | Ok g when g.Answered.IsNone -> looked ($"gate {gate}", Steps.paceContent g.Question g.Shown) folder s path
        | _ -> ()
    /// Tells `f` what was given out.
    let noting (f: JsonObject -> unit) (answer: Result<JsonObject, int * string>) = Result.iter f answer; answer
    let opened (note: string option -> unit) = noting (fun o -> if (textOf o).IsSome then note (textOf o))
    [ read "/api/review" (fun folder s q ->
          match q.ContainsKey "round", number q "round" with
          | true, None -> missing
          | _, round -> AnswerView.review folder s round |> noting (fun o -> lookedAtRound folder s (numberIn o "round") None))
      read "/api/review/change" (fun folder s q ->
          match number q "round", number q "part", q.TryFind "view" with
          | Some round, Some part, (None | Some "since" as view) -> AnswerView.change folder s round part view.IsSome (changes q) |> opened (lookedAtRound folder s (Some round))
          | _ -> missing)
      read "/api/review/file" (fun folder s q ->
          match number q "round", number q "part" with
          | Some round, Some part -> AnswerView.whole folder s round part (changes q) |> opened (lookedAtRound folder s (Some round))
          | _ -> missing)
      read "/api/gate" (fun folder s q -> match q.TryFind "gate" with Some g -> AnswerView.gate folder s g |> noting (fun _ -> lookedAtGate folder s g None) | None -> missing)
      read "/api/gate/file" (fun folder s q ->
          match q.TryFind "gate", number q "file" with
          | Some g, Some n -> AnswerView.file folder s g n (seen q) |> opened (lookedAtGate folder s g)
          | _ -> missing)
      read "/api/diagrams" (fun folder s _ -> AnswerView.diagrams folder s)
      { Path = "/api/window"; Method = "POST"; AtLocalhost = false
        Answer =
          fun a ->
              let ask =
                  match textIn a.Body "gate", textIn a.Body "verdict", numberIn a.Body "round", textIn a.Body "answer" with
                  | Some g, Some v, None, None -> Some(Gate(g, v))
                  | None, None, Some round, Some answer -> Some(Review(round, answer))
                  | _ -> None
              match ask, textIn a.Body "workspace", textIn a.Body "session" with
              | Some ask, Some w, Some s ->
                  match a.FolderOf w s with
                  | None -> noSession
                  | Some folder ->
                      let pane = match a.Body["own_browser"] with :? JsonValue as v -> v.GetValueKind() = JsonValueKind.True | _ -> false
                      windows.Open(folder, s, ask, textIn a.Body "seen", (a.From, w), pane)
                      |> Result.map (fun opened ->
                          let o = JsonObject()
                          o["port"] <- JsonValue.Create opened.Port
                          o["expires"] <- node (Runs.utcStamp opened.Expires)
                          // The page in the pane of the desktop app asks for it. The address is made here, of nothing in the request.
                          if pane then o["in_browser"] <- JsonValue.Create(try openUrl $"{Keys.origin opened.Port}/#/sign" with _ -> false)
                          o)
                      |> Result.mapError (fun why -> 409, why)
              | _ -> Error(400, "A window needs workspace, session, and either gate and verdict or round and answer.") }
      { Path = "/api/later"; Method = "POST"; AtLocalhost = false
        Answer =
          fun a ->
              match Queue.later hub DateTime.UtcNow (defaultArg (textIn a.Body "item") "") (textIn a.Body "until") (textIn a.Body "note") with
              | Ok _ -> Ok(JsonObject())
              | Error(Queue.Wrong why) -> Error(400, why)
              | Error(Queue.NotThere why) -> Error(404, why)
              | Error(Queue.NotWritten why) -> Error(409, why) } ],
    fun say ->
        timer.Dispose()
        windows.Stop say

let forDashboard (page: string) (hub: unit -> JsonObject) = forDashboardWith (fun () -> DateTime.UtcNow) inBrowser page hub
