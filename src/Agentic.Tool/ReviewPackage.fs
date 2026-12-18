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

let private git (project: string) (args: string list) : Result<string, string> =
    match Tools.resolveExecutable "git" with
    | None -> Error "git is not on PATH"
    | Some exe ->
        match Tools.runArgvStdout exe ([ "-c"; "core.quotepath=false" ] @ args) project 60_000 with
        | Some 0, out -> Ok out
        | Some code, _ -> Error $"git {String.Join(' ', args |> List.truncate 2)} exited {code}"
        | None, _ -> Error "git did not start or timed out"

let private resolve (project: string) (rev: string) : Result<string, string> =
    git project [ "rev-parse"; "--verify"; "--quiet"; rev + "^{commit}" ]
    |> Result.map (fun s -> s.Trim())
    |> Result.mapError (fun _ -> $"cannot resolve '{rev}' to a commit")

/// Default base: the merge base of HEAD with main or master.
let private defaultBase (project: string) (head: string) : Result<string, string> =
    let tryBranch (b: string) =
        match resolve project b with
        | Ok _ -> (match git project [ "merge-base"; head; b ] with Ok s when s.Trim() <> "" -> Some(s.Trim()) | _ -> None)
        | Error _ -> None
    match tryBranch "main" |> Option.orElse (tryBranch "master") with
    | Some b -> Ok b
    | None -> Error "no --base given and no merge base with main or master was found"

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
                let m = Text.RegularExpressions.Regex.Match(l, @"^\s*- (?:\[[ xX]\] )?(T\d+)\b")
                m.Success && m.Groups[1].Value = id)
            |> Option.map (fun l -> l.Trim())

let private fenced (text: string) = "```\n" + text.TrimEnd('\n') + "\n```"

/// Build the package of a session and store it as the next round. Reads git and the session; writes only the
/// round folder under `<session>/review/`.
let build (project: string) (session: string) (now: DateTime) (o: Options) : Result<Built, string> =
    let sd = Runs.sessionDir project session
    if not (Directory.Exists sd) then
        Error("no session '" + session + "' under " + Path.Combine(project, "_code_agent"))
    else
        let head = resolve project (defaultArg o.Head "HEAD")
        let baseRev =
            match head, o.Base with
            | Error e, _ -> Error e
            | Ok _, Some b -> resolve project b
            // FR-009: after a `changes_requested` verdict the package holds only what came after it.
            | Ok h, None ->
                match ReviewStore.lastChangesRequestedHead project session |> Option.map (resolve project) with
                | Some(Ok b) -> Ok b
                | _ -> defaultBase project h
        match head, baseRev with
        | Error e, _
        | _, Error e -> Error e
        | Ok h, Ok b ->
            match git project [ "diff"; "--no-color"; "--no-ext-diff"; "--no-renames"; "-U3"; b; h ] with
            | Error e -> Error e
            | Ok diff ->
                let reviewId, round = ReviewStore.nextRoundIdentity project session
                let locations = ReviewStore.diffLocations diff
                let implRuns = (fst (Runs.listRuns sd)) |> List.filter (fun r -> r.Role = "implement")
                let taskId =
                    o.Task |> Option.orElse (implRuns |> List.rev |> List.tryPick (fun r -> r.TaskId))
                let taskPart, taskNote =
                    match taskId with
                    | None -> "no task given (pass --task T###)", "absent: no task id"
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
                PathSafety.SafeFile.WriteAllText(ReviewStore.diffPath project session round, diff)
                let sb = StringBuilder()
                let line (s: string) = sb.Append(s).Append('\n') |> ignore
                line $"# Review package {reviewId}, round {round}"
                line ""
                line "This package is the only input of the review. Do not read the implementer's brief, handoff or reasoning."
                line ""
                line $"- base: {b}"
                line $"- head: {h}"
                line ""
                line "## 1. Diff"
                line ""
                line $"The full diff is in diff.patch next to this file ({locations.Count} file(s) changed). A finding may point only at a line shown there."
                for kv in locations |> Map.toList do
                    line $"- {fst kv}"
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
                let pkg = ReviewStore.packagePath project session round
                PathSafety.SafeFile.WriteAllText(pkg, sb.ToString())
                let relPkg = Path.GetRelativePath(project, pkg).Replace('\\', '/')
                let r: ReviewStore.Round =
                    { ReviewId = reviewId
                      Round = round
                      Base = b
                      Head = h
                      Task = taskId
                      Feature = feature
                      MinorCap = defaultArg o.MinorCap ReviewStore.defaultMinorCap
                      Package = relPkg
                      Findings = []
                      Triage = None
                      Threads = None
                      Verdict = None }
                ReviewStore.writeRound project session r
                Ok
                    { Round = r
                      PackageFile = pkg
                      DiffFile = ReviewStore.diffPath project session round
                      Parts =
                        [ "diff", $"{locations.Count} file(s)"
                          "task", taskNote
                          "evidence block", (if evidence.IsSome then "present" else "absent (no evidence block)")
                          "map slice", (if mapSlice.IsSome then "present" else "absent (no map)")
                          "test results", (if tests.IsEmpty then "absent" else $"{tests.Length} entry(ies)")
                          "rejected points", (if feature.IsNone then "absent (no feature)" else $"{rejected.Length} listed")
                          "approved lessons", (if lessons.IsEmpty then "absent (none imported)" else $"{lessons.Length} listed") ] }
