module Agentic.Tool.ReviewCli

// `reins review open <session>` and `review findings list|show|add <session>` (spec 017 FR-001, FR-002,
// FR-004; task T010). The tool builds the package and prints the card; it never starts a host session and never
// dispatches a run (Q-R1, decided 2026-12-16). The human pastes the card into a new, separate chat.

open System
open System.IO
open System.Text.Json.Nodes

let private usage =
    "usage: reins review open <session> [--base REV|ID=REV]... [--head REV|ID=REV]... [--task T###] [--feature DIR] [--tests FILE]... [--minor-cap N] [--target DIR]\n"
    + "       reins review findings list <session> [--round N] [--json] [--target DIR]\n"
    + "       reins review findings show <session> <id> [--round N] [--target DIR]\n"
    + "       reins review triage <session> list | <finding|OR-id> accept | reject --reason TEXT | discuss --message TEXT [--author NAME] [--round N] [--target DIR]\n"
    + "       reins review submit <session> [--round N] [--lane short|fast|full] [--target DIR]\n"
    + "       reins review verdict <session> approved | changes_requested [--round N] [--sign [--key NAME]] [--target DIR]\n"
    + "       reins review verdict <session> --arv [--timeout SECONDS] [--round N] [--target DIR]\n"
    + "       reins review parts <session> [--round N] [--json] [--target DIR]\n"
    + "       reins review answer <session> [--round N] [--target DIR]\n"
    + "       reins review answer <session> --round N (--file FILE | -) [--sign [--key NAME]] [--target DIR]\n"
    + "       reins review answer <session> --from-record [--target DIR]\n"
    + "       reins review more <session> [--target DIR]\n"
    + "       reins review diagram <session> [<number>[:<from>-<to>]]... \"<what to show>\" [--round N | --gate ID] [--target DIR]\n"
    + "       reins review diagram <session> [--target DIR]\n"
    + "       reins review push [<session>] [--branch NAME] [--target DIR]\n"
    + "       reins review lessons import [--target DIR]\n"
    + "       reins review findings add <session> --at FILE:LINE --severity blocker|major|minor|question --claim TEXT --evidence TEXT --suggest TEXT [--round N] [--target DIR]"

/// The card the human pastes into a new chat. The package is the only input it names.
let reviewerCard (project: string) (session: string) (r: ReviewStore.Round) : string =
    let sb = Text.StringBuilder()
    let line (s: string) = sb.Append(s).Append('\n') |> ignore
    line "--- reviewer card (paste into a NEW chat, not the implementer's) ---"
    line "role: review    tier: strong    run: its own session"
    line $"review: {r.ReviewId}    round: {r.Round}    session: {session}"
    line $"package: {r.Package}"
    line "input: the package is your only input. Read nothing else of this session: not the implementer's brief, handoff, summary or notes."
    line "limit: this chat can still read the repository; staying inside the package is an instruction, not something the tool enforces."
    line "task: judge the change in the package and write findings. Read .agents/skills/review-findings/SKILL.md first."
    line "write each finding with:"
    line $"  reins review findings add {session} --round {r.Round} --at FILE:LINE --severity blocker|major|minor|question --claim \"...\" --evidence \"...\" --suggest \"...\""
    line "A finding whose FILE:LINE is not in diff.patch or whose evidence is empty is refused and nothing is stored."
    if not r.Repos.IsEmpty then line "The workspace holds several git repositories: FILE starts at the workspace folder, as in diff.patch (for example <repo folder>/src/a.cs:12)."
    line $"At most {r.MinorCap} minor findings. You do not decide the verdict; the human does."
    line "--- end of card ---"
    sb.ToString().TrimEnd('\n')

/// Status words after a finding in `list` and `show`: previously rejected (T017), triage decision, thread size.
let private statusOf (r: ReviewStore.Round) (f: ReviewStore.Finding) : string list =
    let tri = ReviewStore.triageOf r
    [ match f.PrevRejected with
      | Some p -> yield $"previously rejected: {p.Reason} (was {p.From})"
      | None -> ()
      match Map.tryFind f.Id tri with
      | Some t when t.Decision = "accept" ->
          match t.Task with
          | Some id -> yield $"accepted, fix task {id}"
          | None -> yield "accepted, open fix item"
      | Some t ->
          let why = defaultArg t.Reason ""
          yield $"rejected: {why}"
      | None -> ()
      let n = (ReviewStore.threadOf r f.Id).Length
      if n > 0 then yield $"thread: {n} message(s)" ]

let private findingLine (r: ReviewStore.Round) (f: ReviewStore.Finding) =
    let st = statusOf r f
    $"{f.Id}  {f.Severity,-8} {f.File}:{f.Line}  {f.Claim}" + (if st.IsEmpty then "" else "  [" + String.Join("; ", st) + "]")

type private Common =
    { Target: string option
      Round: int option
      Json: bool
      Rest: string list }

let rec private common (args: string list) (acc: Common) : Result<Common, string> =
    match args with
    | [] -> Ok { acc with Rest = List.rev acc.Rest }
    | "--target" :: v :: r -> common r { acc with Target = Some v }
    | "--round" :: v :: r ->
        match Int32.TryParse v with
        | true, n when n > 0 -> common r { acc with Round = Some n }
        | _ -> Error $"--round needs a positive number, got '{v}'"
    | "--json" :: r -> common r { acc with Json = true }
    | x :: r -> common r { acc with Rest = x :: acc.Rest }

let private projectOf (cwd: string) (c: Common) : string =
    match c.Target with
    | Some t -> Path.GetFullPath(Path.Combine(cwd, t))
    | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd

let private pickRound (project: string) (session: string) (c: Common) : Result<ReviewStore.Round, string> =
    match c.Round with
    | Some n -> ReviewStore.readRound project session n
    | None -> ReviewStore.latestRound project session

let private flag (name: string) (args: string list) : string option * string list =
    let rec go (xs: string list) (found: string option) (acc: string list) =
        match xs with
        | n :: v :: r when n = name -> go r (Some v) acc
        | x :: r -> go r found (x :: acc)
        | [] -> found, List.rev acc
    go args None []

let private flagAll (name: string) (args: string list) : string list * string list =
    let rec go (xs: string list) (found: string list) (acc: string list) =
        match xs with
        | n :: v :: r when n = name -> go r (found @ [ v ]) acc
        | x :: r -> go r found (x :: acc)
        | [] -> found, List.rev acc
    go args [] []

/// Store one verdict file and say where. 0 stored, 1 refused (nothing written). `sign`: the human signs it first.
let private writeAndReport (sign: Steps.Sign option) (arv: ReviewArv.Arv) (out: TextWriter) (err: TextWriter) (now: DateTime) (project: string) (session: string) (r: ReviewStore.Round) (v: string) (source: string) (arvReview: string option) (arvRound: int option) : int =
    let verdict (source: string) : ReviewStore.VerdictRecord =
        { Verdict = v
          Source = source
          ReviewId = r.ReviewId
          Round = r.Round
          ArvReview = arvReview
          ArvRound = arvRound
          Head = ReviewStore.headCommit project |> Option.defaultValue ""
          At = Runs.utcStamp now }
    // Spec 017 FR-011, SC-006 (T031): a verdict is not written while a run that produced the assessed artifacts is in progress.
    // the agent takes one from arv while it waits there; the others are typed or signed by the human
    let over = Steps.notWaitedFor (sign.IsSome || source <> "arv") project session
    match Independence.verdictRefusalsBut over (Runs.sessionDir project session) with
    | refusals when not refusals.IsEmpty ->
        for r in refusals do err.WriteLine $"review verdict: {r}"
        1
    | _ ->
    // Spec 021 FR-014: nobody approves what the package did not show. `changes_requested` may always be given.
    let fault () = RepoDiff.approvalFault arv source project session r |> Option.orElseWith (fun () -> RepoDiff.emptyFor project session r)
    // FR-029: a verdict for the whole round is no answer to a marked file
    let unmarked = if v = "approved" then ReviewParts.marksUnanswered project session r else Ok None
    match (if v = "approved" then fault () else None) with
    | Some why ->
        err.WriteLine $"review verdict: approved is refused: {why}. changes_requested can be given for this round"
        1
    | None when unmarked.IsError ->
        err.WriteLine "review verdict: approved is refused, and nothing was stored:"
        for why in Result.defaultValue [] (match unmarked with Error lines -> Ok lines | Ok _ -> Ok []) do err.WriteLine $"  - {why}"
        1
    | None when (ReviewParts.fixIsOut project session r).IsSome ->
        err.WriteLine $"review verdict: {(ReviewParts.fixIsOut project session r).Value}"
        1
    | None when not (ReviewStore.unreadIn project session r.Round).IsEmpty ->
        // one word for all of it would pass over what the human said of each file
        err.WriteLine $"review verdict: {ReviewStore.unreadText (ReviewStore.unreadIn project session r.Round)} in round {r.Round}, which was answered file by file, so it goes on file by file: reins review answer {session} --round {r.Round} --file FILE{ReviewStore.signWord project session r}; the list: reins review parts {session}. Nothing was stored"
        1
    | None when sign.IsSome && (ReviewStore.readVerdict project session r.Round).IsSome ->
        err.WriteLine $"review verdict: round {r.Round} already has a verdict; the first answer counts, and nothing was signed"
        1
    | None ->
    let clock = Diagnostics.Stopwatch.StartNew()
    let gate = Steps.reviewGateOf project session |> Option.defaultValue "review"
    let subject () = ReviewParts.subject project session gate r (ReviewAnswer.lines r.Round v [] [])
    // while the human read, the files may have changed
    let still () =
        match Independence.verdictRefusalsBut over (Runs.sessionDir project session) |> List.tryHead |> Option.orElseWith (fun () -> if v = "approved" then fault () else None) with
        | Some why -> Error why
        | None when v = "approved" && (ReviewParts.marksUnanswered project session r) <> unmarked -> Error "the marks of the round changed while you were signing"
        | None when (ReviewStore.readVerdict project session r.Round).IsSome -> Error ReviewParts.answeredMeanwhile
        | None -> Ok(subject ())
    match (match sign with Some sign -> sign (subject ()) still |> Result.map Some | None -> Ok None) with
    | Error e ->
        err.WriteLine $"review verdict: not signed, nothing was stored: {e}"
        1
    | Ok proof ->
    let source = match proof with Some(p, _) -> p.Way | None -> source
    let untold = if v = "approved" then RepoDiff.untoldLine project session r else None
    let record () = ReviewParts.recordWhole project session now gate r v source proof
    match (if proof.IsSome then None else ReviewStore.provenBefore source project session r) with
    | Some why ->
        err.WriteLine $"review verdict: nothing was stored: {why}"
        1
    | None ->
    match (try Ok(ReviewStore.setAside project session r.Round) with ex -> Error ex.Message) with
    | Error e ->
        err.WriteLine $"review verdict: nothing was stored: the verdict that does not count could not be put aside: {e}"
        1
    | Ok() ->
    let written = ref (Ok None)
    // a signature must not get lost: without its record there is no verdict
    let first () =
        (if proof.IsSome then record () |> Result.mapError ReviewParts.noRecord |> Result.map Ok else ReviewParts.recordUnsigned project session r source record)
        |> Result.map (fun w -> written.Value <- w)
    match ReviewStore.writeAnswerAfter first "" None [ for x in r.Repos do if x.Head <> "" then x.Path, x.Head ] project session (verdict source) with
    | Error e ->
        err.WriteLine $"review verdict: {e}"
        match written.Value with
        | Ok(Some _ as kept) -> err.WriteLine $"review verdict: {(if proof.IsSome then GateRecords.recordedOnly else GateRecords.unsignedOnly) kept}"
        | _ -> ()
        1
    | Ok() ->
    match ReviewStore.storedFault project session r.Round with
    | Some why ->
        err.WriteLine $"review verdict: the verdict does not count: {why}"
        1
    | None ->
        let rel = Path.GetRelativePath(project, ReviewStore.verdictPath project session r.Round).Replace('\\', '/')
        out.WriteLine $"verdict {v} recorded for round {r.Round} (source {source}): {rel}"
        untold |> Option.iter out.WriteLine
        unmarked |> Result.toOption |> Option.flatten |> Option.iter out.WriteLine
        match written.Value with
        | Ok written -> GateRecords.replaced written |> Option.iter (fun w -> err.WriteLine $"WARN {w}")
        | Error e -> err.WriteLine $"WARN the decision record could not be written: {e}"
        let parts = if v = "approved" then ReviewParts.listOf project session r |> Result.defaultValue [] else []
        // when somebody answered in arv is not known here
        let at = if source = "arv" then None else Some(now + (if proof.IsSome then clock.Elapsed else TimeSpan.Zero))
        Pace.record now (fun () ->
            { ReviewParts.paceAnswer project session r (if source = "arv" then "arv" else "terminal") v [ for p in parts -> p.Path ] [] with
                Proven = proof.IsSome
                At = at
                Shown = (if proof.IsSome then Some now else None)
                Record = (match written.Value with Ok(Some(id, _)) -> id | _ -> "") })
        |> Option.iter (fun h -> for line in Pace.belowAnswer (ReviewParts.paceTold (ReviewParts.wayBack project session v) parts h) do out.WriteLine line)
        0

/// The lane of a session: `--lane`, else the flow in its state.json.
let private laneOfSession (project: string) (session: string) (given: string option) : string =
    match given with
    | Some l -> l
    | None ->
        try
            match JsonNode.Parse(File.ReadAllText(Path.Combine(Runs.sessionDir project session, "state.json"))) with
            | :? JsonObject as o ->
                let pick (k: string) = match o[k] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None
                pick "flow" |> Option.orElse (pick "lane") |> Option.defaultValue ""
            | _ -> ""
        with _ -> ""

/// What happens after an answer by file.
let private nextAfter (project: string) (session: string) (round: int) (verdict: string) : string =
    let run = ReviewParts.engineRunOf project session
    let workflow = GateRecords.laneOfSession project session
    // no fix is given out after the gate: the step that is at work there makes the changes
    if verdict = ReviewAnswer.unread then
        $"next: nothing for an agent to do. {ReviewStore.unreadText (ReviewStore.unreadIn project session round)}; the human reads them and answers round {round} again (reins review parts {session}). A new round is needed only when a file changes"
    elif Steps.reviewGatePassed project session then
        if verdict = "approved" then $"next: the step after the gate goes on, with reins review push {session}"
        else $"next: the step after the gate makes the changes and commits them, then: reins review open {session}"
    elif verdict = "approved" then
        let again = if (ReviewParts.askedIn project session).IsSome then $"run reins step next {session} and show the gate again; " else ""
        $"next: this does not pass the gate; {again}the human answers the gate itself with approve or reject"
    elif run = "" then $"next: have the changes made, then: {ReviewParts.openAgain project session}"
    elif ReviewParts.mayFix project session run (ReviewParts.roundLimit project workflow) round then $"next: reins step next {session} (it gives out the fix)"
    else
        $"next: the limit of {ReviewParts.roundLimit project workflow} review rounds is reached, so no fix is given out. The human decides: review it again as it is ({ReviewParts.openAgain project session}), answer the gate with reject, or allow one more round in a terminal: reins review more {session}"

/// Spec 022 FR-034: a hurried approval in the chat lets `lost` happen. What the agent reads before `next`, which is the usual next
/// line: the facts of `reins`, the questions, and how the human takes it back.
let private questionsFirst (project: string) (session: string) (verdict: string) (lost: ReviewParts.Part list) (next: string) : string =
    let again = ReviewParts.openAgain project session
    let after = next.Substring("next: ".Length)
    let gate = if Steps.reviewGatePassed project session then None else Steps.reviewGateOf project session
    let word (gate: string) = $"reins step done {session} {gate} --verdict V --asked answered, or --asked skipped"
    let anew = $"When the questions are over, and not before: run reins step next {session} again"
    let until = "until then nothing the human types in this chat counts for a gate"
    // the fix comes with the same command
    let goOn = if after.StartsWith($"reins step next {session}", StringComparison.Ordinal) then "" else $". Then: {after}"
    String.Join(
        "\n",
        [ "next: before anything else, talk with the human about what this approval lets happen. It may not be possible to take it back"
          for p in List.truncate 3 lost do
              $"  {Pace.quoted p.Path}"
              for what, said in ReviewMarks.threeLines p.Marks do $"    {what}: {Proof.visible said}"
          if lost.Length > 3 then $"  and {lost.Length - 3} more: reins review parts {session}"
          "Ask at most three questions, one at a time, each in a plain message of its own and not in a dialog: what is lost, whether it can be undone and how, whether there is a copy. They are about what follows from the change and not about its code. Look up first what is not known here. One word of the human (skip) ends it. Write their answers down nowhere."
          match verdict, gate with
          | "approved", Some gate ->
              $"When they do not want it any more, there are two ways, in this order: a new round opens the files again (run {again}, then reins review parts {session}, and the human sends review with change N TEXT or unread N below it), or they answer the gate with reject, which ends more than this change."
              $"{anew}, then show the gate, and wait for the option itself; {until}. After it: {word gate}"
          | "approved", None ->
              $"When they do not want it any more, a new round opens the files again: {again}"
              $"{anew}; {until}{goOn}"
          | _ ->
              $"When they do not want it any more, they say so with the next list, by change N TEXT or unread N."
              $"{anew}; {until}{goOn}"
              match gate with
              | Some gate -> $"When the gate is answered later: {word gate}"
              | None -> () ])

/// Why a new package must wait for the fix of the last round, or None: a card of it is still out, or, without a repo table,
/// what it changed is not committed, and the package would not show it.
let private fixNotReady (project: string) (session: string) : string option =
    let runs = fst (Runs.listRuns (Runs.sessionDir project session))
    match ReviewParts.fixesOut project session runs with
    | _ :: _ as fixes -> Some $"""the fix of the last round is not finished ({String.Join(", ", [ for r in fixes -> r.Key ])}); see: reins step next {session}"""
    | [] ->
        let over = ReviewParts.overtaken project session
        if not (runs |> List.exists (fun r -> (ReviewParts.ofFixKey r.Key).IsSome && not (over r))) then None
        else
        RepoDiff.uncommitted project session

/// The changes of the last round that no card made, or that a card left without an answer: the next round does not ask for them
/// again.
let private leftOpen (project: string) (session: string) : string list =
    match ReviewStore.latestVerdict project session with
    | Some(r, Some _) ->
        match ReviewStore.readAnswer project session r.Round with
        | Some a when ReviewParts.verdictOf a.Parts a.Comments = "changes_requested" && a.EngineRun <> "" && a.EngineRun = ReviewParts.engineRunOf project session ->
            let name (c: ReviewStore.Comment) = $"{c.Id} {HandoffRules.oneLine (ReviewParts.placeOf c)}"
            let never, some =
                ReviewParts.unanswered project session r.Round a
                |> List.partition (fun (c, _) -> ReviewParts.reposFor a c |> List.forall (fun repo -> (Runs.tryReadRun (Runs.sessionDir project session) (ReviewParts.fixKey r.Round repo)).IsNone))
            [ if not never.IsEmpty then
                  $"the changes the human asked for in round {r.Round} were not given out ({RepoChecks.shown 5 [ for c, _ in never -> name c ]}): reins step next {session} gives them out, but only before a new round is opened. When nobody made them, the human asks for them again in the new round"
              if not some.IsEmpty then
                  let owed = [ for c, repos in some -> $"{name c}: {ReviewParts.notAnsweredBy (List.map ReviewParts.repoName repos)}" ]
                  $"changes of round {r.Round} have no answer from every fix ({RepoChecks.shown 5 owed}). The new round does not ask for them again; when nobody made them, the human does" ]
        | _ -> []
    | _ -> []

/// Why round `r` takes no answer: a newer one is open, it has one that ends it, or a new answer to it would do nothing.
let takesNone (project: string) (session: string) (r: ReviewStore.Round) : string option =
    let newest = ReviewStore.rounds project session |> List.fold max r.Round
    if r.Round <> newest then Some $"round {newest} is open now, not round {r.Round}; its list has other numbers. Show it with: reins review parts {session}"
    else
        ReviewStore.settled project session r.Round
        |> Option.map (fun v -> $"round {r.Round} {ReviewParts.answeredAlready project session v}; the first answer counts. A new round: reins review open {session}")
        |> Option.orElseWith (fun () -> ReviewParts.fixIsOut project session r)

type Answered =
    { Outcome: ReviewParts.Outcome
      /// None: not signed.
      Key: string option
      /// Spec 022 FR-031: that it looks hurried, for the terminal it was given in, and for the window of the dashboard when that did not
      /// say it before the signature. In the chat the hook said it.
      Hurried: string list
      Next: string }

let private gateOf (project: string) (session: string) : string = Steps.reviewGateOf project session |> Option.defaultValue "review"

/// The answer `text` to round `r`. `way`: `chat` | `terminal` | `dashboard`, where it was given; `inChat`: the message it is, read once,
/// so that the one whose sender is looked up is the one that is stored.
let private answerText (inChat: ReviewParts.ChatAnswer option) (sign: Steps.Sign option) (way: string) (now: DateTime) (project: string) (session: string) (r: ReviewStore.Round) (text: string) : Result<Answered, ReviewParts.Refusal> =
    let no (why: string) = Error(ReviewParts.refusal [ why ])
    match takesNone project session r with
    | Some why -> no why
    | None when ReviewParts.answerHead text |> Option.forall (fun s -> s <> "" && s <> session) -> no $"the first line of an answer is the word review (or: review {session})"
    | None ->
        let clock = Diagnostics.Stopwatch.StartNew()
        let gate = gateOf project session
        // read again after the signature: the round, the files and the answer must still be the ones that were signed
        let planNow () = ReviewParts.plan (Steps.notWaitedFor true project session) project session r text
        let subjectOf (p: ReviewParts.Plan) = ReviewParts.subject project session gate r (ReviewParts.signedLines r p)
        let signed (p: ReviewParts.Plan) =
            match sign with
            | None -> Ok(p, None)
            | Some sign ->
                sign (subjectOf p) (fun () ->
                    if (ReviewStore.settled project session r.Round).IsSome then Error ReviewParts.answeredMeanwhile
                    else
                        match planNow () with
                        | Error x -> Error(String.Join("; ", x.Reasons @ x.ToAdd))
                        | Ok again when again.Over <> p.Over -> Error ReviewStore.answeredMeanwhile
                        | Ok again -> Ok(subjectOf again))
                |> Result.map (fun s -> p, Some s)
                |> Result.mapError (fun e -> ReviewParts.refusal [ e ])
        planNow ()
        // nothing stands between the signature and the store: what must be known of the time before it is read here
        |> Result.map (fun p -> p, ReviewParts.newlyApproved project session r p.Answers)
        |> Result.bind (fun (p, approved) ->
            match inChat with
            | Some answer when sign.IsNone -> ReviewParts.sentByHuman project session r approved answer |> Result.map (fun unknown -> p, approved, unknown) |> Result.mapError (fun why -> ReviewParts.refusal [ why ])
            | _ -> Ok(p, approved, None))
        |> Result.bind (fun (p, approved, unknown) -> signed p |> Result.map (fun (p, proof) -> p, proof, approved, unknown))
        |> Result.bind (fun (p, proof, approved, unknown) ->
            // the message came earlier than this command
            let at = inChat |> Option.bind (fun a -> RunGuard.parseTime a.At) |> Option.defaultValue (now + (if proof.IsSome then clock.Elapsed else TimeSpan.Zero))
            ReviewParts.storeKept (inChat |> Option.map (fun a -> a, unknown.IsNone)) project session now r gate (if way = "chat" then way else "terminal") proof p
            |> Result.map (fun o ->
                unknown |> Option.iter (eprintfn "WARN %s")
                // the text to sign in a terminal shows the answer; the dashboard asks for it before the human signs
                let shown = if proof.IsSome && way = "terminal" then Some now else None
                let parts = lazy (ReviewParts.listOf project session r |> Result.defaultValue [])
                let lost = lazy (if way <> "chat" then [] else parts.Value |> List.filter (fun x -> List.contains x.Path approved && ReviewMarks.isDestructive x.Marks))
                let left = [ for x in p.Answers do if x.State <> "approved" then x.Path ]
                let haste =
                    Pace.record now (fun () ->
                        { ReviewParts.paceAnswer project session r way p.Verdict approved p.Comments with
                            Proven = (way = "chat" || proof.IsSome); At = Some at; Shown = shown; Record = o.Record; Destroys = not lost.Value.IsEmpty
                            Left = left
                            Earlier = (if left.IsEmpty then [] else GateRecords.answersTo session r.ReviewId r.Round (fst (GateRecords.readAll project)) |> List.map (fun d -> d.Id) |> List.filter ((<>) o.Record)) })
                let next = nextAfter project session o.Round o.Verdict
                let hurried, next =
                    match haste with
                    | None -> [], next
                    | Some h ->
                        try
                            (if way = "chat" then [] else Pace.belowAnswer (ReviewParts.paceTold (ReviewParts.wayBack project session o.Verdict) parts.Value h)),
                            (if lost.Value.IsEmpty then next
                             else
                                 // first, so that no answer to a question is taken for one to a gate
                                 match ReviewParts.noteAsks project session r.Round inChat now with
                                 | Ok() -> questionsFirst project session o.Verdict lost.Value next
                                 | Error e ->
                                     eprintfn "WARN no questions are asked about what this approval lets happen: %s" e
                                     next)
                        with ex ->
                            eprintfn "WARN the answer counts, but what there is to say of its haste is missing: %s" (HandoffRules.oneLine ex.Message)
                            [], next
                { Outcome = o; Key = proof |> Option.map (fun (s, _) -> s.Key); Hurried = hurried; Next = next }))

let private outcomeLine (a: Answered) (origin: string) : string =
    let from = match a.Key with Some key -> $"signed with {key}" | None -> $"from {origin}"
    let after = if a.Outcome.After = "" then "" else $"; it goes on from your answer of {a.Outcome.After} and takes its place"
    $"verdict {a.Outcome.Verdict} recorded for round {a.Outcome.Round} ({from}): {a.Outcome.Counts}; {a.Outcome.File}{after}"

/// How to see the files again, when the package does not show what is there now.
let private showAgain (project: string) (session: string) : string =
    $"open the review again, so that the package shows what is there now: {ReviewParts.openAgain project session}, then reins review parts {session}"

/// An answer by file with a signature, as `review answer --round N --file F --sign` takes it, under the lock of the session. Ok:
/// what was recorded, a line for each point.
let answerReview (sign: Steps.Sign) (project: string) (session: string) (round: int) (text: string) : Result<Answered * string list, Steps.NotDone> =
    match ReviewStore.readRound project session round with
    | Error e -> Error(Steps.No e)
    | Ok r ->
        match Runs.withSessionLock (Runs.sessionDir project session) (fun () -> DateTime.UtcNow) Runs.lockWaitMs (fun () -> answerText None (Some sign) "dashboard" DateTime.UtcNow project session r text) with
        | Error busy -> Error(Steps.Busy busy)
        | Ok(Error x) ->
            let why = String.Join("\n", x.Reasons @ x.ToAdd @ (if x.ShowAgain then [ showAgain project session ] else []))
            Error(if x.Recorded then Steps.No("the answer does not count: " + why) else Steps.No why)
        | Ok(Ok a) -> Ok(a, [ outcomeLine a ""; yield! Option.toList a.Outcome.Untold; yield! a.Outcome.Warning |> Option.map (fun w -> $"WARN {w}") |> Option.toList ])

/// Spec 022: `review parts`, `review answer` and `review more`.
let private byFile (sign: Steps.Sign option) (out: TextWriter) (err: TextWriter) (now: DateTime) (project: string) (c: Common) (verb: string) (session: string) (file: string option) : int =
    let refused (why: string) =
        err.WriteLine $"review {verb}: {why}"
        1
    match pickRound project session c with
    | Error e -> refused e
    | Ok r ->
        match ReviewParts.listOf project session r with
        | Error e -> refused e
        | Ok parts ->
            let newest = ReviewStore.rounds project session |> List.fold max r.Round
            match verb, ReviewStore.settled project session r.Round with
            | "answer", _ when (takesNone project session r).IsSome -> refused (takesNone project session r).Value
            | "answer", None when file.IsSome && c.Round.IsNone ->
                refused $"it needs --round N, the round of the list the numbers come from; reins review parts {session} shows that of round {newest}"
            | "parts", _ when c.Json ->
                out.WriteLine((ReviewParts.toJson project session r (Some parts)).ToJsonString PipelineHome.jsonOptions)
                0
            | "parts", verdict ->
                let isNewest = r.Round = newest
                let beside = if isNewest then RepoDiff.beside project session else []
                let before, otherwise = if isNewest then RepoDiff.toKnow project session r else [], []
                match (if not isNewest then ReviewParts.noteOlder project session r.Round elif verdict.IsNone then ReviewParts.noteShown project session now r (before @ Option.toList (RepoDiff.besideLineOf beside)) parts else Ok()) with
                | Error e -> refused $"what is shown could not be recorded, so an answer in the chat would not count: {e}"
                | Ok() ->
                    // told before the answer, so it counts as seen; after it the names are only shown. `noteShown` can drop an answer
                    let haste =
                        if not isNewest || verdict.IsSome then []
                        else
                            let question, content = ReviewParts.paceOf r
                            Pace.noteShown now project session question content
                            Pace.hurriedOnce now project session question content [ for p in parts -> p.Path ]
                    if isNewest && verdict.IsNone && not (ReviewParts.isAnswered project session r) then RepoDiff.noteBeside project session r.Round beside
                    for l in ReviewParts.render (if isNewest && verdict.IsNone then ReviewSince.read project session r |> Option.map (ReviewSince.committedOtherwise otherwise) else None) (before @ haste) beside project session r parts do out.WriteLine l
                    0
            | "more", Some v when v.Verdict = "changes_requested" ->
                match ReviewParts.engineRunOf project session with
                | "" -> refused $"session {session} has no engine run, so there is no limit to raise"
                | _ when (ReviewStore.readAnswer project session r.Round).IsNone ->
                    refused $"round {r.Round} was answered for the whole round, so no fix is given out and no limit counts. Have the changes made, then: {ReviewParts.openAgain project session}"
                | run when ReviewParts.mayFix project session run (ReviewParts.roundLimit project (GateRecords.laneOfSession project session)) r.Round ->
                    refused $"the limit is not reached: the fix of round {r.Round} is given out by reins step next {session}"
                | run ->
                    match ReviewParts.allowMore project session run r.Round now with
                    | Error e -> refused e
                    | Ok() ->
                        let payload = JsonObject()
                        payload["round"] <- JsonValue.Create r.Round
                        Runs.appendEvents (Runs.sessionDir project session) [ { At = Runs.utcStamp now; Type = "review_round_allowed"; Agent = Some "human"; Payload = payload } ]
                        match ReviewParts.recordMore project session now (gateOf project session) r.Round with
                        | Error e -> err.WriteLine $"WARN the decision record could not be written: {e}"
                        | Ok _ -> ()
                        out.WriteLine $"one more round is allowed after round {r.Round}; next: reins step next {session}"
                        0
            | "more", None when (ReviewStore.notCounted project session r.Round).IsSome -> refused (ReviewStore.notCounted project session r.Round).Value
            | "more", _ -> refused $"round {r.Round} did not end with changes_requested, so there is nothing to fix"
            | _ ->
                let inChat = if file.IsNone then Some(ReviewParts.chatAnswer project session r parts) else None
                let origin, text =
                    match file with
                    | None -> "chat", inChat.Value |> Result.map (fun a -> a.Text)
                    | Some "-" ->
                        // UTF-8 whatever the terminal's settings say: the answer holds names of files
                        use input = new StreamReader(Console.OpenStandardInput(), Text.UTF8Encoding false)
                        "terminal", Ok(input.ReadToEnd())
                    | Some f -> "terminal", (try Ok(File.ReadAllText f) with ex -> Error $"{f} cannot be read: {ex.Message}")
                match text with
                | Error e -> refused e
                | Ok text ->
                    match answerText (inChat |> Option.bind Result.toOption) sign origin now project session r text with
                    | Error x ->
                        err.WriteLine(if x.Recorded then "review answer: the answer does not count:" else "review answer: nothing was stored:")
                        for why in x.Reasons @ x.ToAdd do err.WriteLine $"  - {why}"
                        // typed or piped in, it is nowhere else
                        if file = Some "-" then
                            err.WriteLine "your answer, as you gave it:"
                            err.WriteLine(text.TrimEnd())
                        if x.ShowAgain then err.WriteLine(showAgain project session)
                        1
                    | Ok a ->
                        out.WriteLine(outcomeLine a origin)
                        a.Outcome.Untold |> Option.iter out.WriteLine
                        a.Outcome.Warning |> Option.iter (fun w -> err.WriteLine $"WARN {w}")
                        for line in a.Hurried do out.WriteLine line
                        out.WriteLine a.Next
                        0

/// `review answer --from-record`
let private putBack (out: TextWriter) (err: TextWriter) (project: string) (c: Common) (session: string) : int =
    match pickRound project session c |> Result.bind (fun r -> (match takesNone project session r with Some why when (ReviewStore.readVerdict project session r.Round).IsNone -> Error why | _ -> ReviewParts.putBack project session r) |> Result.map (fun x -> r, x)) with
    | Error e ->
        err.WriteLine $"review answer: {e}"
        1
    | Ok(r, (d, key)) ->
        out.WriteLine $"the verdict of round {r.Round} was made again from the record {Proof.visible d.Id} of your answer of {Proof.visible d.At} (signed with {Proof.visible key}): {d.Answer}. Nothing new was answered"
        out.WriteLine(nextAfter project session r.Round d.Answer)
        0

/// `arvOverride`: the arv used instead of the one on PATH (tests use a fake). `trackerOverride`: a creator and the
/// note naming the tracker, used instead of the project's own tracker (tests). `signer`: the terminal and the programs of `--sign`.
let runSigned (signer: Signing.At option) (arvOverride: ReviewArv.Arv option) (trackerOverride: (ReviewTriage.CreateTask option * string) option) (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    let fail (m: string) =
        err.WriteLine m
        2
    /// `--sign [--key NAME]`, and the other arguments. Error: `--key` without `--sign`.
    let signFlags (args: string list) : Result<Steps.Sign option, unit> * string list =
        let key, rest = flag "--key" args
        match List.contains "--sign" rest, key with
        | false, Some _ -> Error(), rest
        | false, None -> Ok None, rest
        | true, _ -> Ok(Some(Signing.answer (signer |> Option.defaultWith Signing.real) key)), rest |> List.filter (fun a -> a <> "--sign")
    try
        match argv with
        | "open" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review open: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let ids = (Repos.read project).Repos |> List.map (fun r -> r.Id)
                // With a repo table `<id>=REV` is about that repo; without one a value is a revision, whatever it holds.
                let perRepo (name: string) (args: string list) =
                    let values, rest = if ids.IsEmpty then (let v, r = flag name args in Option.toList v, r) else flagAll name args
                    let own, plain = values |> List.partition (fun v -> ids |> List.exists (fun id -> v.StartsWith(id + "=", StringComparison.Ordinal)))
                    own |> List.map (fun v -> let i = v.IndexOf '=' in v.Substring(0, i), v.Substring(i + 1)) |> Map.ofList, List.tryLast plain, rest
                let bases, baseRev, a1 = perRepo "--base" c.Rest
                let heads, head, a2 = perRepo "--head" a1
                let given: RepoDiff.Given = [ for id in ids do if bases.ContainsKey id || heads.ContainsKey id then id, (bases.TryFind id, heads.TryFind id) ] |> Map.ofList
                let task, a3 = flag "--task" a2
                let feature, a4 = flag "--feature" a3
                let tests, a5 = flagAll "--tests" a4
                let cap, a6 = flag "--minor-cap" a5
                match a6, cap |> Option.map Int32.TryParse with
                | _, Some(false, _)
                | _, Some(true, 0) -> fail "review open: --minor-cap needs a positive number"
                | [ session ], capParsed ->
                    let opts: ReviewPackage.Options =
                        { Base = baseRev
                          Head = head
                          Task = task
                          Feature = feature
                          TestFiles = tests
                          MinorCap = capParsed |> Option.map snd }
                    // Spec 022: a package made while the changes of the last round are being made would show half of them.
                    let dropped = leftOpen project session
                    match (match fixNotReady project session with None -> ReviewPackage.buildWith given project session now opts | Some why -> Error why) with
                    | Error e ->
                        err.WriteLine $"review open: {e}"
                        1
                    | Ok b ->
                        out.WriteLine $"package: {b.Round.Package}"
                        let state = Path.GetRelativePath(project, ReviewStore.roundPath project session b.Round.Round).Replace('\\', '/')
                        out.WriteLine $"state: {state}"
                        for name, what in b.Parts do
                            out.WriteLine $"  {name}: {what}"
                        out.WriteLine ""
                        out.WriteLine(reviewerCard project session b.Round)
                        out.WriteLine ""
                        out.WriteLine $"next: the agent runs reins review parts {session} and shows the human the list to answer file by file"
                        for why in dropped do err.WriteLine $"WARN {why}"
                        0
                | _ -> fail $"review open: expected one session name\n{usage}"
        | "diagram" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review diagram: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let gate, more = flag "--gate" c.Rest
                let refused (why: string) =
                    err.WriteLine $"review diagram: {Proof.visible why}"
                    1
                match more with
                | [] -> fail $"review diagram: expected a session name\n{usage}"
                | [ session ] when c.Round.IsNone && gate.IsNone ->
                    match ReviewDiagrams.read project session with
                    | Error e -> refused e
                    | Ok items ->
                        out.WriteLine(ReviewDiagrams.show session items)
                        0
                | session :: wish ->
                    match ReviewDiagrams.prepare project session c.Round gate wish now with
                    | Error e -> refused e
                    | Ok(text, warnings) ->
                        for l in text.Split '\n' do out.WriteLine(Proof.visible l)
                        out.WriteLine ""
                        out.WriteLine $"next: when the file is there, run reins review diagram {session} and show the human what it says"
                        for w in warnings do err.WriteLine $"WARN {Proof.visible w}"
                        0
        | "submit" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review submit: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let lane, more = flag "--lane" c.Rest
                match more with
                | [ session ] ->
                    match pickRound project session c with
                    | Error e ->
                        err.WriteLine e
                        1
                    | Ok r ->
                        let laneName = laneOfSession project session lane
                        match ReviewRequest.summary project session laneName r with
                        | Error e ->
                            err.WriteLine $"review submit: {e}"
                            1
                        | Ok text ->
                            let arv = arvOverride |> Option.defaultWith (fun () -> ReviewArv.real project)
                            let notInArv = if arv.Installed || ReviewStore.changesRepos r then ReviewRequest.notInArv project r else None
                            if notInArv.IsSome then
                                out.WriteLine $"--- review request ({notInArv.Value}: read this and the diff it names, then give the verdict with the tool) ---"
                                out.WriteLine text
                                out.WriteLine ""
                                out.WriteLine $"next: the human runs, in a terminal: {ReviewStore.wholeCommand project session r}"
                                out.WriteLine "--- end of review request ---"
                                0
                            elif arv.Installed then
                                match ReviewArv.submit arv text with
                                | Ok o ->
                                    out.WriteLine $"arv: submitted round {r.Round} for review (the summary below is the message)"
                                    if o <> "" then out.WriteLine o
                                    out.WriteLine text
                                    out.WriteLine ""
                                    out.WriteLine $"next: the human reviews in arv; then run: reins review verdict {session} --arv"
                                    0
                                | Error e ->
                                    err.WriteLine $"review submit: {e}"
                                    1
                            else
                                out.WriteLine "--- review request (arv is not installed: read this, then give the verdict with the tool) ---"
                                out.WriteLine text
                                out.WriteLine ""
                                out.WriteLine $"next: the human runs, in a terminal: {ReviewStore.wholeCommand project session r}"
                                out.WriteLine "--- end of review request ---"
                                0
                | _ -> fail $"review submit: expected one session name\n{usage}"
        | "verdict" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review verdict: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let sign, rest = signFlags c.Rest
                let isSigned = match sign with Ok(Some _) -> true | _ -> false
                let timeout, more = flag "--timeout" rest
                let viaArv = List.contains "--arv" more
                let more = more |> List.filter (fun x -> x <> "--arv")
                let timeoutSec =
                    match timeout |> Option.map Int32.TryParse with
                    | Some(true, n) when n > 0 -> Ok(Some n)
                    | Some _ -> Error "--timeout needs a positive number of seconds"
                    | None -> Ok None
                let arv = arvOverride |> Option.defaultWith (fun () -> ReviewArv.real project)
                let recordVerdict (project: string) (session: string) (r: ReviewStore.Round) (v: string) (source: string) (arvReview: string option) (arvRound: int option) =
                    writeAndReport (sign |> Result.toOption |> Option.flatten) arv out err now project session r v source arvReview arvRound
                match viaArv, more, timeoutSec with
                | _, _, Error e -> fail $"review verdict: {e}"
                | _ when sign.IsError -> fail $"review verdict: --key names the key for --sign\n{usage}"
                | true, _, _ when isSigned -> fail $"review verdict: --arv takes the verdict from arv, so there is nothing to sign\n{usage}"
                | false, [ session; v ], _ when List.contains v ReviewStore.verdictValues ->
                    match pickRound project session c with
                    | Error e ->
                        err.WriteLine e
                        1
                    | Ok r -> recordVerdict project session r v "cli" None None
                | false, [ _; v ], _ ->
                    let more = if v = ReviewAnswer.unread then "; unread is said of files: reins review answer" else ""
                    fail $"review verdict: '{v}' is not a verdict (approved | changes_requested{more})\n{usage}"
                | true, [ session ], Ok secs ->
                    if not arv.Installed then
                        let sign = match pickRound project session c with Ok r -> ReviewStore.signWord project session r | Error _ -> ""
                        err.WriteLine $"review verdict: arv is not installed; the human gives the verdict in a terminal: reins review verdict <session> approved|changes_requested{sign}"
                        1
                    else
                        match pickRound project session c with
                        | Error e ->
                            err.WriteLine e
                            1
                        | Ok r when ReviewStore.changesRepos r ->
                            err.WriteLine $"review verdict: {ReviewRequest.arvSeesOne}, so a verdict given there does not cover it; the human gives it in a terminal: {ReviewStore.wholeCommand project session r}"
                            1
                        | Ok r ->
                        match ReviewRequest.arvLeavesOut project r with
                        | Some why ->
                            err.WriteLine $"review verdict: {why}; the human answers file by file (reins review parts {session}), or in a terminal: {ReviewStore.wholeCommand project session r}"
                            1
                        | None ->
                            let finish (v: string) =
                                let shown = ReviewArv.show arv
                                let code = recordVerdict project session r v "arv" (shown |> Option.bind (fun s -> s.Review)) (shown |> Option.bind (fun s -> s.Round))
                                // Marked threads still waiting for a lesson proposal: told to the human, never proposed here.
                                match shown with
                                | Some s when not s.Lessons.IsEmpty -> out.WriteLine((ReviewRequest.lessonsBlock s.Lessons).TrimStart('\n'))
                                | _ -> ()
                                code
                            match ReviewArv.wait arv secs with
                            | ReviewArv.Approved -> finish "approved"
                            | ReviewArv.ChangesRequested -> finish "changes_requested"
                            | ReviewArv.TimedOut ->
                                err.WriteLine "review verdict: arv wait timed out; no verdict file was written. Run the command again when the human has answered."
                                3
                            | ReviewArv.Failed m ->
                                err.WriteLine $"review verdict: {m}"
                                1
                | _ -> fail $"review verdict: expected <session> approved | changes_requested, or <session> --arv\n{usage}"
        | ("parts" | "answer" | "more" as verb) :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review {verb}: {e}\n{usage}"
            | Ok c ->
                let sign, rest = signFlags c.Rest
                let isSigned = match sign with Ok(Some _) -> true | _ -> false
                let file, more = flag "--file" rest
                let file, more = if List.contains "-" more then Some "-", List.filter ((<>) "-") more else file, more
                let back, more = List.contains "--from-record" more, List.filter ((<>) "--from-record") more
                match more with
                | [ session ] when back && verb = "answer" && file.IsNone && not isSigned && not sign.IsError && not c.Json -> putBack out err (projectOf cwd c) c session
                | _ when back -> fail $"review {verb}: --from-record goes only with: reins review answer <session>\n{usage}"
                | _ when sign.IsError || (isSigned && (verb <> "answer" || file.IsNone)) ->
                    fail $"review {verb}: --sign goes with an answer given in the terminal: --file FILE or -\n{usage}"
                | [ session ] when (verb = "parts" || (verb = "answer" || c.Round.IsNone) && not c.Json) && (verb = "answer" || file.IsNone) ->
                    let file = file |> Option.map (fun f -> if f = "-" then f else Path.GetFullPath(Path.Combine(cwd, f)))
                    byFile (sign |> Result.toOption |> Option.flatten) out err now (projectOf cwd c) c verb session file
                | _ -> fail $"review {verb}: expected one session name\n{usage}"
        | "push" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review push: {e}\n{usage}"
            | Ok c when c.Round.IsNone && not c.Json && (let _, names = flag "--branch" c.Rest in names.Length < 2 && not (names |> List.exists (fun n -> n.StartsWith '-'))) ->
                let project = projectOf cwd c
                let branch, names = flag "--branch" c.Rest
                let pushOf (session: string) : ReviewPush.Outcome =
                    match Steps.approvedToGoOut project session with
                    | Error(true, why) -> ReviewPush.nothingToCompare why
                    | Error(false, why) -> { Code = 1; Lines = [ why; "nothing was pushed" ] }
                    | Ok round -> ReviewPush.push project session now round branch
                let outcome =
                    match names, Steps.comparedSessions project with
                    | [ session ], _
                    | _, [ session ] -> pushOf session
                    | _, [] -> ReviewPush.nothingToCompare "no session with a review gate is at work here"
                    | _, several -> { Code = 1; Lines = [ $"""several sessions with a review gate are at work here, so name the one that pushes: {String.Join(", ", several)}"""; "nothing was pushed" ] }
                for l in outcome.Lines do (if outcome.Code = 0 then out else err).WriteLine((if outcome.Code = 0 then "" else "review push: ") + l)
                outcome.Code
            | Ok _ -> fail $"review push: expected at most one session name\n{usage}"
        | "lessons" :: "import" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review lessons import: {e}\n{usage}"
            | Ok c when not c.Rest.IsEmpty -> fail $"review lessons import: unexpected argument '{c.Rest.Head}'\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let arv = arvOverride |> Option.defaultWith (fun () -> ReviewArv.real project)
                let results, notes = ReviewLessons.importAll arv project now
                for n in notes do
                    out.WriteLine $"note: {n}"
                let mutable imported = 0
                let mutable already = 0
                let mutable refused = 0
                for r in results do
                    match r with
                    | ReviewLessons.Imported(l, e) ->
                        imported <- imported + 1
                        out.WriteLine $"imported {l} as entry {e}"
                    | ReviewLessons.AlreadyImported l ->
                        already <- already + 1
                        out.WriteLine $"already imported {l}"
                    | ReviewLessons.Refused(l, why) ->
                        refused <- refused + 1
                        err.WriteLine $"review lessons import: refused {l}: {why}. Nothing was written for it; edit the lesson file in arv's .arv/lessons/ and run again."
                out.WriteLine $"lessons: {imported} imported, {already} already imported, {refused} refused"
                if refused > 0 then 1 else 0
        | "triage" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review triage: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let reason, t1 = flag "--reason" c.Rest
                let message, t2 = flag "--message" t1
                let author, t3 = flag "--author" t2
                let finish (r: Result<string, string>) =
                    match r with
                    | Ok m ->
                        out.WriteLine m
                        0
                    | Error e ->
                        err.WriteLine $"review triage: {e}"
                        1
                match t3 with
                | [ session; "list" ] ->
                    for l in ReviewTriage.listLines project session do out.WriteLine l
                    0
                | [ session; fid; "accept" ] when ReviewTriage.isRequestId fid ->
                    let creator, note = trackerOverride |> Option.defaultWith (fun () -> ReviewTriage.detectTracker project)
                    ReviewTriage.acceptRequest project session fid now creator note |> Result.map snd |> finish
                | [ session; fid; "reject" ] when ReviewTriage.isRequestId fid -> ReviewTriage.rejectRequest project session fid now (defaultArg reason "") |> Result.map snd |> finish
                | [ session; fid; "discuss" ] when ReviewTriage.isRequestId fid ->
                    ReviewTriage.discussRequest project session fid now (defaultArg author "human") (defaultArg message "")
                    |> Result.map (fun n -> $"thread {fid}: {n} message(s); the request stays open")
                    |> finish
                | [ session; fid; "accept" ] ->
                    let creator, note = trackerOverride |> Option.defaultWith (fun () -> ReviewTriage.detectTracker project)
                    ReviewTriage.accept project session c.Round fid now creator note |> Result.map snd |> finish
                | [ session; fid; "reject" ] -> ReviewTriage.reject project session c.Round fid now (defaultArg reason "") |> Result.map snd |> finish
                | [ session; fid; "discuss" ] ->
                    ReviewTriage.discuss project session c.Round fid now (defaultArg author "human") (defaultArg message "")
                    |> Result.map (fun n -> $"thread {fid}: {n} message(s); the finding stays open")
                    |> finish
                | _ -> fail $"review triage: expected <session> list | <session> <finding|OR-id> accept | reject | discuss\n{usage}"
        | "findings" :: sub :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review findings: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                match sub, c.Rest with
                | "list", [ session ] ->
                    match pickRound project session c with
                    | Error e ->
                        err.WriteLine e
                        1
                    | Ok r ->
                        if c.Json then
                            let j = ReviewStore.toJson r
                            let tri = (match j["triage"] with :? JsonObject as t -> t | _ -> JsonObject())
                            let th = (match j["threads"] with :? JsonObject as t -> t | _ -> JsonObject())
                            for n in (j["findings"] :?> JsonArray) do
                                let o = n :?> JsonObject
                                let id = o["id"].GetValue<string>()
                                match tri[id] with
                                | :? JsonObject as t -> o["triage"] <- t.DeepClone()
                                | _ -> ()
                                match th[id] with
                                | :? JsonArray as t -> o["thread"] <- t.DeepClone()
                                | _ -> ()
                            out.WriteLine(j["findings"].ToJsonString(PipelineHome.jsonOptions))
                        else
                            out.WriteLine $"review {r.ReviewId} round {r.Round}: {r.Findings.Length} finding(s)"
                            for f in r.Findings do
                                out.WriteLine(findingLine r f)
                            let open' = ReviewStore.triageOf r |> Map.filter (fun _ t -> t.Decision = "accept" && t.OpenFix) |> Map.keys |> List.ofSeq
                            if not open'.IsEmpty then
                                let names = String.Join(", ", open')
                                out.WriteLine $"open fix items (accepted, no tracker task): {names}"
                        0
                | "show", [ session; id ] ->
                    match pickRound project session c with
                    | Error e ->
                        err.WriteLine e
                        1
                    | Ok r ->
                        match r.Findings |> List.tryFind (fun f -> f.Id = id) with
                        | None ->
                            err.WriteLine $"no finding {id} in round {r.Round}"
                            1
                        | Some f ->
                            out.WriteLine $"{f.Id} {f.Severity} {f.File}:{f.Line}"
                            out.WriteLine $"claim: {f.Claim}"
                            out.WriteLine $"evidence: {f.Evidence}"
                            out.WriteLine $"suggested change: {f.Suggest}"
                            for st in statusOf r f do
                                out.WriteLine $"status: {st}"
                            for m in ReviewStore.threadOf r f.Id do
                                out.WriteLine $"thread {m.At} {m.Author}: {m.Text}"
                            0
                | "add", session :: more ->
                    let at, m1 = flag "--at" more
                    let sev, m2 = flag "--severity" m1
                    let claim, m3 = flag "--claim" m2
                    let ev, m4 = flag "--evidence" m3
                    let sug, m5 = flag "--suggest" m4
                    if not m5.IsEmpty then
                        fail $"review findings add: unexpected {String.Join(' ', m5)}\n{usage}"
                    else
                        match pickRound project session c with
                        | Error e ->
                            err.WriteLine e
                            1
                        | Ok r ->
                            let input: ReviewStore.FindingInput =
                                { Location = defaultArg at ""
                                  Severity = defaultArg sev ""
                                  Claim = defaultArg claim ""
                                  Evidence = defaultArg ev ""
                                  Suggest = defaultArg sug "" }
                            match ReviewStore.addFinding project session r.Round now input with
                            | Ok f ->
                                out.WriteLine $"stored {f.Id} ({f.Severity}) {f.File}:{f.Line}"
                                0
                            | Error reasons ->
                                err.WriteLine "finding refused; nothing was stored:"
                                for x in reasons do
                                    err.WriteLine $"  {x}"
                                1
                | _ -> fail usage
        | _ -> fail usage
    with
    | :? ArgumentException as ex -> fail $"review: {ex.Message}"

let runFull (arvOverride: ReviewArv.Arv option) (trackerOverride: (ReviewTriage.CreateTask option * string) option) (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    runSigned None arvOverride trackerOverride out err now cwd argv

let runWithTracker (trackerOverride: (ReviewTriage.CreateTask option * string) option) (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    runFull None trackerOverride out err now cwd argv

let runWith (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    runWithTracker None out err now cwd argv

let runCli (argv: string list) : int =
    runWith Console.Out Console.Error DateTime.UtcNow (Directory.GetCurrentDirectory()) argv
