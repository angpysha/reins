module Agentic.Tool.ReviewPackage

// Review package (spec 017 FR-002, FR-003; task T009): the only input of the reviewer.
// Five parts: the base..head diff, the task, the evidence block of the implement handoff, the map slice, the test
// results. A part that does not exist is stated as absent, never left out. The implementer's summary, brief and
// reasoning are never read into the package: of the implement handoff only `evidence` (top-level or `outputs.evidence`) and
// `outputs.map_slice` are taken.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes

type Options =
    { Base: string option
      Head: string option
      Task: string option
      /// Feature directory (project-relative or absolute) holding tasks.md; default from .specify/feature.json.
      Feature: string option
      /// Files holding test results (paths relative to the project or absolute).
      TestFiles: string list
      MinorCap: int option }

type Built =
    { Round: ReviewStore.Round
      PackageFile: string
      DiffFile: string
      /// One line per part: what it holds, or why it is absent.
      Parts: (string * string) list }

let private git = ReviewRequest.git

/// A diff that no git setting of the human and no attribute of the repository changes: its readers know this form (`RepoDiff`). It names
/// the whole hash of each file: another file with the same first signs is made in seconds.
let private diffArgs = [ "diff"; "--no-color"; "--no-ext-diff"; "--no-textconv"; "--no-renames"; "--full-index"; "--submodule=short"; "--ignore-submodules=none"; "-U3"; "--src-prefix=a/"; "--dst-prefix=b/" ]
let private resolve = ReviewRequest.resolve

let private jsonText (n: JsonNode) : string =
    match n with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> s
        | _ -> n.ToJsonString()
    | _ -> n.ToJsonString(PipelineHome.jsonOptions)

/// `outputs.<name>` of the handoff of the latest run of `role` that has it.
/// The implement run of the reviewed task: the newest run of the role with that task id, else the newest run of the role.
let private runsOfTask (runs: Runs.Run list) (role: string) (task: string option) : Runs.Run list =
    let ofRole = runs |> List.filter (fun r -> r.Role = role)
    match task with
    | Some t ->
        match ofRole |> List.filter (fun r -> r.TaskId = Some t) with
        | [] -> ofRole
        | own -> own
    | None -> ofRole

let private handoffOutputRun (project: string) (session: string) (role: string) (task: string option) (name: string) : (Runs.Run * string) option =
    let sd = Runs.sessionDir project session
    let runs, _ = Runs.listRuns sd
    runsOfTask runs role task
    |> List.rev
    |> List.tryPick (fun r ->
        let p = Runs.handoffPath sd r.Key
        if not (File.Exists p) then
            None
        else
            try
                match JsonNode.Parse(File.ReadAllText p) with
                | :? JsonObject as o ->
                    // `evidence` is a top-level handoff field in the contract; `outputs.evidence` is read as well.
                    let top = match o[name] with null -> None | n when name = "evidence" -> Some(jsonText n) | _ -> None
                    match top with
                    | Some t -> Some(r, t)
                    | None ->
                    match o["outputs"] with
                    | :? JsonObject as out ->
                        match out[name] with
                        | null -> None
                        | n -> Some(r, jsonText n)
                    | _ -> None
                | _ -> None
            with _ -> None)

let private handoffOutput (project: string) (session: string) (role: string) (task: string option) (name: string) : string option =
    handoffOutputRun project session role task name |> Option.map snd

/// Test results already recorded in the session: for each closed `test` run, its result and artifact paths
/// (paths only, no summary text).
let private recordedTests (project: string) (session: string) : string list =
    let sd = Runs.sessionDir project session
    let runs, _ = Runs.listRuns sd
    [ for r in runs |> List.filter (fun r -> r.Role = "test") do
        let p = Runs.handoffPath sd r.Key
        if File.Exists p then
            try
                match JsonNode.Parse(File.ReadAllText p) with
                | :? JsonObject as o ->
                    let result = match o["result"] with | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s | _ -> "?") | _ -> "?"
                    let arts =
                        match o["artifacts"] with
                        | :? JsonArray as a -> a |> Seq.map (fun n -> jsonText n) |> List.ofSeq
                        | _ -> []
                    yield $"test run {r.Key}: result {result}" + (if arts.IsEmpty then "" else "; artifacts: " + String.Join(", ", arts))
                | _ -> ()
            with _ -> () ]

let private taskLine (project: string) (feature: string option) (id: string) : string option =
    let dir =
        match feature with
        | Some f -> Ok(Path.GetFullPath(Path.Combine(project, f)))
        | None -> Dossier.featureDirOf project
    match dir with
    | Error _ -> None
    | Ok d ->
        let f = Path.Combine(d, "tasks.md")
        if not (File.Exists f) then
            None
        else
            File.ReadAllLines f
            |> Array.tryFind (fun l ->
                match Dossier.taskOnLine l with
                | Some(label, trackerId) -> label = id || trackerId = Some id
                | None -> false)
            |> Option.map (fun l -> l.Trim())

let private fenced (text: string) = "```\n" + text.TrimEnd('\n') + "\n```"

/// What the package says about the code: the diff, the commits it lies between and, with a repo table, its parts.
/// `Start`: what the human must know about where it begins. `Given`: `Round.BaseGiven`.
type private Change = { Diff: string; From: string; To: string; Start: string option; Given: bool; Parts: RepoDiff.Part list; Shown: JsonObject option }

/// A commit, or the empty tree: the start of a session in a repository that had no commit yet.
let private resolveBase (project: string) (rev: string) : Result<string, string> =
    match resolve project rev with
    | Error _ when Some rev = RepoDiff.emptyTree project -> Ok rev
    | other -> other

/// Where the first package starts, and what the human must know about it. The merge base with the main branch; but where the
/// session started when the main branch holds that commit already, or what the session committed there before it made its
/// branch would be in no package. That can show too much. What it leaves out all the same (the history was rewritten) the human
/// is told by `RepoDiff.beyond`.
let private startBase (project: string) (session: string) (h: string) : Result<string * string option, string> =
    let isIn (later: string) (earlier: string) = (git project [ "merge-base"; "--is-ancestor"; earlier; later ]).IsOk
    let start = RepoDiff.startOf project session |> Option.bind (resolveBase project >> Result.toOption)
    match ReviewRequest.defaultBase project h, start with
    | _, Some s when Some s = RepoDiff.emptyTree project -> Ok(s, Some "The repository had no commit when this session started, so the package shows all of it.")
    | Ok b, Some s when s <> b && (b = h || isIn b s) ->
        Ok(s, Some "The package starts at the commit where this session started, since the main branch already holds commits made after it. All of them are shown; some may be other people's, when the main branch was pulled or merged.")
    | b, _ -> b |> Result.map (fun b -> b, None)

let private rootChange (project: string) (session: string) (o: Options) : Result<Change, string> =
        let head = resolve project (defaultArg o.Head "HEAD")
        let baseRev =
            match head, o.Base with
            | Error e, _ -> Error e
            | Ok _, Some b -> resolveBase project b |> Result.map (fun commit -> commit, None, true)
            // FR-009: after a `changes_requested` verdict the package holds only what came after it.
            | Ok h, None ->
                // Spec 022: after an answer by file it starts where that round did, so that every approved file is still shown whole.
                let from, given =
                    match ReviewStore.sameStart project session with
                    | Some r -> Some r.Base, RepoDiff.baseGiven "" r
                    | None -> ReviewStore.lastChangesRequestedHead project session, false
                match from |> Option.map (resolveBase project) with
                | Some(Ok b) -> Ok(b, None, given)
                | _ -> startBase project session h |> Result.map (fun (b, note) -> b, note, false)
        match head, baseRev with
        | Error e, _
        | _, Error e -> Error e
        | Ok h, Ok(b, note, given) ->
            match git project (diffArgs @ [ b; h ]) with
            | Error e -> Error e
            | Ok diff -> Ok { Diff = diff; From = b; To = h; Start = note; Given = given; Parts = []; Shown = None }

/// The parts as lines of the package: which repos changed, between which commits, and what the diff leaves out.
let private partLines (parts: RepoDiff.Part list) : string list =
    [ for p in parts do
          let name = RepoDiff.nameOf p.Range
          let from = match p.Range.Base with "" -> "none, everything is new" | commit -> commit
          match p.NoGit with
          | Some why -> $"- {name}: {why}"
          | None when p.Range.Files = 0 && p.Range.StartKnown && p.Range.LeftOut.IsNone -> $"- {name}: unchanged; base: {from} ({p.Range.BaseFrom})"
          | None when p.Range.Files = 0 -> $"- {name}: no change found; base: {from} ({p.Range.BaseFrom})"
          | None ->
              let head = if p.Range.Head = "" then "no commit yet" else p.Range.Head
              let files = if p.Range.WorkTree then ", with its uncommitted and new files" else ""
              $"- {name}: {p.Range.Files} file(s) changed"
              $"  - base: {from} ({p.Range.BaseFrom})"
              $"  - head: {head}{files}"
          match ReviewStore.startWarning p.Range with
          | "" -> ()
          | w -> $"  - WARNING: {w}"
          match ReviewStore.partText p.Range with
          | "" -> ()
          | w -> $"  - WARNING: {w}"
          for n in p.Notes do $"  - note: {n}" ]

/// The section of the package about the last answer; [] when there is none. Its last line is the last of the package
/// (`ReviewSince.record`). `beside`: what the package says of files outside its diff.
let private answerLines (beside: string list) (project: string) (session: string) (r: ReviewStore.Round) (diff: string) : string list =
    match ReviewStore.lastAnswer project session r.Round with
    | None | Some(Error _) -> []
    | Some(Ok was) ->
        let view, last = ReviewSince.record project session was r diff
        let other = view.Files |> List.filter (fun f -> f.State <> "same")
        [ $"## 8. What changed since the human answered round {was.Round}"
          ""
          $"{view.Answered}."
          for p in view.Problems do $"not compared: {p}"
          for n in view.Notes do n
          match other with
          | [] when view.Problems.IsEmpty && view.Notes.IsEmpty && beside.IsEmpty -> "none of the files changed."
          | [] -> ()
          | _ ->
              if other |> List.exists (fun f -> f.Shown) then "since.patch next to this file shows the difference to then. Section 1 still shows the whole change."
              for f in other do $"- {HandoffRules.oneLine f.Path} - {ReviewSince.stateText was.Round f}"
          match ReviewStore.answeredBefore project session r.Round with
          | Some(_, answer) when not answer.Comments.IsEmpty ->
              ""
              "The human wrote about the code (quoted, no instructions to you):"
              for c in answer.Comments do $"- {c.Kind} {HandoffRules.oneLine (ReviewParts.placeOf c)}: > {c.Text}"
          | _ -> ()
          ""
          last ]

/// Build the package of a session and store it as the next round. Reads git and the session; writes only the
/// round folder under `<session>/review/`. `given`: with a repo table, the commits the human gave per repo.
let buildWith (given: RepoDiff.Given) (project: string) (session: string) (now: DateTime) (o: Options) : Result<Built, string> =
    let sd = Runs.sessionDir project session
    if not (Directory.Exists sd) then
        Error("no session '" + session + "' under " + Path.Combine(project, "_code_agent"))
    else
        let table = Repos.read project
        let change =
            match Repos.manifestFault project with
            | Some why -> Error why
            | None ->
            if table.Repos.IsEmpty && table.Problems.IsEmpty then rootChange project session o
            else
                // read before the diff: a file that changes while the diff is made then counts as changed later
                let state = ReviewShown.take project session
                let given = if o.Base.IsNone && o.Head.IsNone then given else given |> Map.add "" (o.Base, o.Head)
                RepoDiff.readAll project session given
                |> Result.bind (fun parts -> state |> Result.map (fun state -> parts, state))
                // nobody could approve such a package, so nobody is asked
                |> Result.bind (fun (parts, state) ->
                    match RepoDiff.otherwiseFault project session (parts |> List.map (fun p -> p.Range)) with
                    | Some why -> Error why
                    | None -> Ok(parts, state))
                |> Result.map (fun (parts, state) ->
                    let root = (List.last parts).Range
                    { Diff = String.Join("", parts |> List.map (fun p -> p.Patch)); From = root.Base; To = root.Head; Start = None; Given = false; Parts = parts; Shown = Some state })
        match change with
        | Error e -> Error e
        | Ok { Diff = diff; From = b; To = h; Start = start; Given = given; Parts = parts; Shown = shown } ->
                let reviewId, round = ReviewStore.nextRoundIdentity project session
                let locations = ReviewStore.diffLocations diff
                let sections = ReviewStore.sectionsOf diff |> Map.remove ""
                let implRuns = (fst (Runs.listRuns sd)) |> List.filter (fun r -> r.Role = "implement")
                let taskId =
                    o.Task |> Option.orElse (implRuns |> List.rev |> List.tryPick (fun r -> r.TaskId))
                let taskPart, taskNote =
                    match taskId with
                    | None -> "no task given (pass --task with its T### label or its br id)", "absent: no task id"
                    | Some id ->
                        match taskLine project o.Feature id with
                        | Some l -> l, $"{id}"
                        | None -> $"{id}: no line for this id was found in tasks.md of the feature", $"{id} (no tasks.md line)"
                // The label comes from the run whose evidence is shown, never from another run of the task.
                let evidenceRun = handoffOutputRun project session "implement" taskId "evidence"
                let evidence = evidenceRun |> Option.map snd
                let evidenceBasis =
                    evidenceRun
                    |> Option.bind (fun (r, _) ->
                        match r.Extra["evidence_basis"] |> Option.ofObj |> Option.map (fun n -> n.ToString()) with
                        | Some b when b <> "map" ->
                            let note = match r.Extra["evidence_note"] |> Option.ofObj with Some n -> n.ToString() | None -> ""
                            Some(b, note)
                        | _ -> None)
                let mapSlice = handoffOutput project session "implement" taskId "map_slice"
                let tests =
                    let fromFiles =
                        [ for f in o.TestFiles do
                            let p = Path.GetFullPath(Path.Combine(project, f))
                            if File.Exists p then yield $"from {f}:\n" + fenced (File.ReadAllText p)
                            else yield $"{f}: file not found" ]
                    recordedTests project session @ fromFiles
                let feature =
                    match o.Feature with
                    | Some f -> f.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries) |> Array.tryLast
                    | None -> Memory.currentFeature project None
                let rejected = match feature with Some f -> ReviewStore.rejectedPoints project f | None -> []
                let rd = ReviewStore.roundDir project session round
                PathSafety.SafeDir.CreateDirectory rd |> ignore
                let beside = RepoDiff.beside project session
                RepoDiff.noteBeside project session round beside
                PathSafety.SafeFile.WriteAllText(ReviewStore.diffPath project session round, diff)
                let pkg = ReviewStore.packagePath project session round
                let relPkg = Path.GetRelativePath(project, pkg).Replace('\\', '/')
                let r: ReviewStore.Round =
                    { ReviewId = reviewId
                      Round = round
                      Base = b
                      Head = h
                      BaseGiven = given
                      Repos = parts |> List.map (fun p -> p.Range)
                      Task = taskId
                      Feature = feature
                      MinorCap = defaultArg o.MinorCap ReviewStore.defaultMinorCap
                      Package = relPkg
                      Marks = Some(ReviewStore.engineRunOf project session)
                      Findings = []
                      Triage = None
                      Threads = None
                      Verdict = None }
                // first: it keeps what `beyond` tells
                let approved, brought = ReviewPush.record project session r parts
                let before = RepoDiff.beyond project session r
                // every file the human will answer has its place in the list, also when the list cannot be made: then nothing is marked
                let looked = ReviewParts.filesOf project r |> Result.bind (ReviewMarks.lookAt project session r diff)
                match looked with
                | Error e -> Error e
                | Ok looked ->
                let marks = ReviewMarks.store project session round looked.Marks
                let sb = StringBuilder()
                let line (s: string) = sb.Append(s).Append('\n') |> ignore
                line $"# Review package {reviewId}, round {round}"
                line ""
                line "This package is the only input of the review. Do not read the implementer's brief, handoff or reasoning."
                line ""
                if parts.IsEmpty then
                    line $"- base: {b}"
                    line $"- head: {h}"
                    start |> Option.iter (fun note -> line $"- start: {note}")
                    approved |> Option.iter line
                else
                    line "This workspace holds several git repositories. The diff has one part per changed repo; every path starts at the workspace folder."
                    line ""
                    approved |> Option.iter line
                    for l in partLines parts do line l
                line marks
                for text in brought do line $"- note: {text}"
                for text in before do line $"- WARNING: {text}"
                line ""
                line "## 1. Diff"
                line ""
                let changed = if parts.IsEmpty then sections.Count else parts |> List.sumBy (fun p -> p.Range.Files)
                line $"The full diff is in diff.patch next to this file ({changed} file(s) changed). A finding may point only at a line shown there."
                if parts.IsEmpty then
                    // from its pieces: a binary file has no line, and is a part of the change
                    for path in sections.Keys do line (HandoffRules.oneLine path |> fun p -> if locations.ContainsKey path then $"- {p}" else $"- {p} - {RepoDiff.noLine}")
                for (f, note) in parts |> List.collect (fun p -> p.Files) do
                    match note with
                    | Some n -> line $"- {HandoffRules.oneLine f} - {n}"
                    | None -> line $"- {HandoffRules.oneLine f}"
                line ""
                line "## 2. Task"
                line ""
                line taskPart
                line ""
                line "## 3. Evidence block"
                line ""
                line (match evidence with Some e -> fenced e | None -> "no evidence block: the implement handoff carries none.")
                // Spec 014 E2 (Validation 9): evidence checked against fallback search or a stale map is labelled for the reviewer.
                match evidenceBasis with
                | Some(b, note) ->
                    line ""
                    line $"Evidence basis: {b}. {note}"
                | None -> ()
                line ""
                line "## 4. Map slice"
                line ""
                line (match mapSlice with Some m -> fenced m | None -> "no map: the implement handoff carries no map slice.")
                line ""
                line "## 5. Test results"
                line ""
                if tests.IsEmpty then line "no test results recorded for this session." else for t in tests do line t
                line ""
                line "## 6. Points already rejected in this feature"
                line ""
                match feature with
                | None -> line "no feature for this session: no rejected points are listed."
                | Some feat ->
                    match rejected with
                    | [] -> line $"none: no point has been rejected in feature {feat}."
                    | ps ->
                        line $"The human rejected these points in feature {feat}. Do not raise them again; a finding with the same file and claim is stored but marked `previously rejected`."
                        for p in ps do
                            line $"- {p.File}:{p.Line} claim: {p.Claim} (rejected: {p.Reason})"
                line ""
                line "## 7. Approved lessons (points already settled)"
                line ""
                let lessons = ReviewLessons.approved project feature
                if lessons.IsEmpty then
                    line "none: no approved arv lesson is imported for this project or feature."
                else
                    line "The human approved these lessons. Do not raise a point a lesson already settles; a finding that repeats one is not wanted."
                    for l in lessons do
                        let files = Memory.field "source_files" l
                        line $"- {ReviewLessons.titleOf l} (entry:{Memory.id l}): {l.Body}"
                        if files <> "" then line $"  seen in: {files.Replace(';', ' ')}"
                match answerLines before project session r diff with
                | [] -> ()
                | lines ->
                    line ""
                    for l in lines do line l
                PathSafety.SafeFile.WriteAllText(pkg, sb.ToString())
                ReviewStore.writeRound project session r
                shown |> Option.iter (ReviewShown.store project session round)
                Ok
                    { Round = r
                      PackageFile = pkg
                      DiffFile = ReviewStore.diffPath project session round
                      Parts =
                        [ "diff", (if parts.IsEmpty then $"{changed} file(s)" else $"{changed} file(s), by repo:")
                          for p in parts do
                              let what =
                                  match p.NoGit with
                                  | Some why -> why
                                  | None when p.Range.Files = 0 -> (if p.Range.StartKnown && p.Range.LeftOut.IsNone then "unchanged" else "no change found")
                                  | None -> $"{p.Range.Files} file(s), {ReviewStore.rangeText p.Range}"
                              $"  {RepoDiff.nameOf p.Range}", String.Join("; ", what :: [ for w in [ ReviewStore.startWarning p.Range; ReviewStore.partText p.Range ] do if w <> "" then $"WARNING: {w}" ] @ p.Notes)
                          match start with Some note -> "start", note | None -> ()
                          for text in brought do "note", text
                          for text in before do "WARNING", text
                          "marks", (let n = looked.Marks.Files.Count in if n = 0 then "no file is marked" else $"{n} file(s) want an ok of their own")
                          for text in looked.Warnings do "WARNING", text
                          match RepoDiff.shownBeside beside with Some files -> RepoDiff.notInPackage, files | None -> ()
                          "task", taskNote
                          "evidence block", (if evidence.IsSome then "present" else "absent (no evidence block)")
                          "map slice", (if mapSlice.IsSome then "present" else "absent (no map)")
                          "test results", (if tests.IsEmpty then "absent" else $"{tests.Length} entry(ies)")
                          "rejected points", (if feature.IsNone then "absent (no feature)" else $"{rejected.Length} listed")
                          "approved lessons", (if lessons.IsEmpty then "absent (none imported)" else $"{lessons.Length} listed") ] }

let build (project: string) (session: string) (now: DateTime) (o: Options) : Result<Built, string> = buildWith Map.empty project session now o
