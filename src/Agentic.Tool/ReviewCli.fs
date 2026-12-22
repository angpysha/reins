module Agentic.Tool.ReviewCli

// `reins review open <session>` and `review findings list|show|add <session>` (spec 017 FR-001, FR-002,
// FR-004; task T010). The tool builds the package and prints the card; it never starts a host session and never
// dispatches a run (Q-R1, decided 2026-12-16). The human pastes the card into a new, separate chat.

open System
open System.IO
open System.Text.Json.Nodes

let private usage =
    "usage: reins review open <session> [--base REV] [--head REV] [--task T###] [--feature DIR] [--tests FILE]... [--minor-cap N] [--target DIR]\n"
    + "       reins review findings list <session> [--round N] [--json] [--target DIR]\n"
    + "       reins review findings show <session> <id> [--round N] [--target DIR]\n"
    + "       reins review triage <session> list | <finding|OR-id> accept | reject --reason TEXT | discuss --message TEXT [--author NAME] [--round N] [--target DIR]\n"
    + "       reins review submit <session> [--round N] [--lane short|fast|full] [--target DIR]\n"
    + "       reins review verdict <session> approved | changes_requested [--round N] [--target DIR]\n"
    + "       reins review verdict <session> --arv [--timeout SECONDS] [--round N] [--target DIR]\n"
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

/// Store one verdict file and say where. 0 stored, 1 refused (nothing written).
let private writeAndReport (out: TextWriter) (err: TextWriter) (now: DateTime) (project: string) (session: string) (r: ReviewStore.Round) (v: string) (source: string) (arvReview: string option) (arvRound: int option) : int =
    let record: ReviewStore.VerdictRecord =
        { Verdict = v
          Source = source
          ReviewId = r.ReviewId
          Round = r.Round
          ArvReview = arvReview
          ArvRound = arvRound
          Head = ReviewStore.headCommit project |> Option.defaultValue ""
          At = Runs.utcStamp now }
    // Spec 017 FR-011, SC-006 (T031): a verdict is not written while a run that produced the assessed artifacts is in progress.
    match Independence.verdictRefusals (Runs.sessionDir project session) with
    | refusals when not refusals.IsEmpty ->
        for r in refusals do err.WriteLine $"review verdict: {r}"
        1
    | _ ->
    match ReviewStore.writeVerdict project session record with
    | Ok() ->
        let rel = Path.GetRelativePath(project, ReviewStore.verdictPath project session r.Round).Replace('\\', '/')
        out.WriteLine $"verdict {v} recorded for round {r.Round} (source {source}): {rel}"
        0
    | Error e ->
        err.WriteLine $"review verdict: {e}"
        1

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

/// `arvOverride`: the arv used instead of the one on PATH (tests use a fake). `trackerOverride`: a creator and the
/// note naming the tracker, used instead of the project's own tracker (tests).
let runFull (arvOverride: ReviewArv.Arv option) (trackerOverride: (ReviewTriage.CreateTask option * string) option) (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    let fail (m: string) =
        err.WriteLine m
        2
    try
        match argv with
        | "open" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review open: {e}\n{usage}"
            | Ok c ->
                let baseRev, a1 = flag "--base" c.Rest
                let head, a2 = flag "--head" a1
                let task, a3 = flag "--task" a2
                let feature, a4 = flag "--feature" a3
                let tests, a5 = flagAll "--tests" a4
                let cap, a6 = flag "--minor-cap" a5
                match a6, cap |> Option.map Int32.TryParse with
                | _, Some(false, _)
                | _, Some(true, 0) -> fail "review open: --minor-cap needs a positive number"
                | [ session ], capParsed ->
                    let project = projectOf cwd c
                    let opts: ReviewPackage.Options =
                        { Base = baseRev
                          Head = head
                          Task = task
                          Feature = feature
                          TestFiles = tests
                          MinorCap = capParsed |> Option.map snd }
                    match ReviewPackage.build project session now opts with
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
                        0
                | _ -> fail $"review open: expected one session name\n{usage}"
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
                            if arv.Installed then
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
                                out.WriteLine $"next: the human runs: reins review verdict {session} approved|changes_requested"
                                out.WriteLine "--- end of review request ---"
                                0
                | _ -> fail $"review submit: expected one session name\n{usage}"
        | "verdict" :: rest ->
            match common rest { Target = None; Round = None; Json = false; Rest = [] } with
            | Error e -> fail $"review verdict: {e}\n{usage}"
            | Ok c ->
                let project = projectOf cwd c
                let timeout, more = flag "--timeout" c.Rest
                let viaArv = List.contains "--arv" more
                let more = more |> List.filter (fun x -> x <> "--arv")
                let timeoutSec =
                    match timeout |> Option.map Int32.TryParse with
                    | Some(true, n) when n > 0 -> Ok(Some n)
                    | Some _ -> Error "--timeout needs a positive number of seconds"
                    | None -> Ok None
                let recordVerdict (project: string) (session: string) (r: ReviewStore.Round) (v: string) (source: string) (arvReview: string option) (arvRound: int option) =
                    writeAndReport out err now project session r v source arvReview arvRound
                match viaArv, more, timeoutSec with
                | _, _, Error e -> fail $"review verdict: {e}"
                | false, [ session; v ], _ when List.contains v ReviewStore.verdictValues ->
                    match pickRound project session c with
                    | Error e ->
                        err.WriteLine e
                        1
                    | Ok r -> recordVerdict project session r v "cli" None None
                | false, [ _; v ], _ -> fail $"review verdict: '{v}' is not a verdict (approved | changes_requested)\n{usage}"
                | true, [ session ], Ok secs ->
                    let arv = arvOverride |> Option.defaultWith (fun () -> ReviewArv.real project)
                    if not arv.Installed then
                        err.WriteLine "review verdict: arv is not installed; give the verdict with: reins review verdict <session> approved|changes_requested"
                        1
                    else
                        match pickRound project session c with
                        | Error e ->
                            err.WriteLine e
                            1
                        | Ok r ->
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

let runWithTracker (trackerOverride: (ReviewTriage.CreateTask option * string) option) (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    runFull None trackerOverride out err now cwd argv

let runWith (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    runWithTracker None out err now cwd argv

let runCli (argv: string list) : int =
    runWith Console.Out Console.Error DateTime.UtcNow (Directory.GetCurrentDirectory()) argv
