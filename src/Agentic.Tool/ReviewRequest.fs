module Agentic.Tool.ReviewRequest

// What the human is given at the review gate (spec 017 T037, decided 2026-12-16): a summary with a fixed
// `## Must verify` section. Two labelled sources: `[agent]` items from the implement handoff's optional
// `outputs.must_verify[]`, and `[tool]` items the tool computes from the diff (protected or sensitive files touched,
// changed source files with no changed test, points the human rejected earlier in this feature touched again).
// The list goes to the human only: the reviewer package never reads it (ReviewPackage.fs reads only `evidence` and
// `map_slice` of the handoff). The same summary is the `arv submit -m` message and, without arv, the gate card.

open System
open System.IO
open System.Text.Json.Nodes

/// `short` has the human as its only reviewer: the list stays short enough to be read.
let shortAgentLimit = 5

type AgentItem = { Task: string option; Text: string }

/// The lane name of a workflow id (`pipeline-short` -> `short`).
let laneOfWorkflow (workflowId: string) : string =
    if workflowId.StartsWith("pipeline-", StringComparison.Ordinal) then workflowId.Substring 9 else workflowId

let private oneLine (s: string) = Text.RegularExpressions.Regex.Replace(s.Trim(), @"\s+", " ")

/// `outputs.must_verify` of every implement run's handoff, oldest first; a string, or an object with `item`/`text`.
/// A run with no such output adds nothing.
let agentItems (project: string) (session: string) : AgentItem list =
    let sd = Runs.sessionDir project session
    let runs, _ = Runs.listRuns sd
    [ for r in runs |> List.filter (fun r -> r.Role = "implement") do
        let p = Runs.handoffPath sd r.Key
        if File.Exists p then
            let items =
                try
                    match JsonNode.Parse(File.ReadAllText p) with
                    | :? JsonObject as o ->
                        match o["outputs"] with
                        | :? JsonObject as out ->
                            match out["must_verify"] with
                            | :? JsonArray as a ->
                                [ for n in (a |> Seq.map (fun (x: JsonNode | null) -> x) |> List.ofSeq) do
                                    match n with
                                    | :? JsonValue as v ->
                                        match v.TryGetValue<string>() with
                                        | true, s when s.Trim() <> "" -> yield oneLine s
                                        | _ -> ()
                                    | :? JsonObject as ob ->
                                        let pick (k: string) = match ob[k] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s | _ -> "") | _ -> ""
                                        let t = [ pick "item"; pick "text" ] |> List.tryFind (fun x -> x.Trim() <> "")
                                        match t with
                                        | Some t -> yield oneLine t
                                        | None -> ()
                                    | _ -> () ]
                            | _ -> []
                        | _ -> []
                    | _ -> []
                with _ -> []
            for t in items do
                yield { Task = r.TaskId; Text = t } ]

let private sourceExt = set [ ".fs"; ".fsx"; ".cs"; ".ts"; ".tsx"; ".js"; ".jsx"; ".py"; ".go"; ".rs"; ".java"; ".kt"; ".swift"; ".ps1"; ".sh"; ".rb"; ".php"; ".dart"; ".cpp"; ".c"; ".h" ]

let isTestFile (path: string) : bool =
    let p = path.Replace('\\', '/').ToLowerInvariant()
    let name = Path.GetFileName p
    p.Split('/') |> Array.exists (fun s -> s = "test" || s = "tests" || s = "__tests__" || s = "spec" || s.EndsWith(".tests") || s.EndsWith(".test"))
    || name.Contains "test" || name.Contains ".spec."

let isSourceFile (path: string) : bool = sourceExt.Contains(Path.GetExtension(path).ToLowerInvariant()) && not (isTestFile path)

/// The marks of a round as items of the summary, the destructive ones first. A round without any was opened by an older `reins`:
/// then the names of the files are looked at here, as that one did. Error: they cannot be read.
let markItems (project: string) (session: string) (r: ReviewStore.Round) (files: string list) : string list =
    let marks =
        match ReviewMarks.read project session r with
        | Some(Ok m) -> m.Files
        | Some(Error _) | None ->
            Map.ofList [ for f in files -> f, [ for kind, why in MarkRules.byName f f false false -> ({ Kind = kind; Why = why; Line = 0; Count = 0; By = "reins"; From = ""; Back = "" }: ReviewMarks.Mark) ] ]
    [ for f, ms in Map.toList marks |> List.sortBy (fun (f, ms) -> ReviewMarks.rank (ReviewMarks.kindsOf ms), f) do
          for m in ms -> $"""[{(if m.By = "agent" then "agent" else "tool")}] marked {f}: {ReviewMarks.textOf m}"""
      match ReviewMarks.read project session r with
      | Some(Error e) -> $"[tool] {e}"
      | _ -> () ]

/// Items the tool computes from the round's changed files and the lines of its diff. Fixed wording, no judgement. `marks`: `markItems`.
let toolItems (marks: string list) (project: string) (feature: string option) (files: string list) (locations: Map<string, Set<int>>) : string list =
    [ yield! marks
      // With a repo table each repo is judged alone: a changed test in one says nothing about the code of another.
      let repos = Repos.listed project
      let groups = if repos.IsEmpty then [ files ] else files |> List.groupBy (fun f -> Repos.repoOf project repos f |> Option.map (fun r -> r.Id)) |> List.map snd
      for files in groups do
          let sources = files |> List.filter isSourceFile
          if not sources.IsEmpty && not (files |> List.exists isTestFile) then
              for f in sources do
                  yield $"[tool] source changed, no test file changed: {f}"
      // An approved arv lesson (imported by `review lessons import`) names this file: the point it settles is not asked again.
      let lessons = ReviewLessons.approved project feature
      for f in files do
          for l in ReviewLessons.covering lessons f do
              yield $"[tool] an approved lesson covers this file: {f} (lesson {Memory.id l} \"{ReviewLessons.titleOf l}\"); do not raise a point it settles"
      match feature with
      | Some feat ->
          for p in ReviewStore.rejectedPoints project feat do
              match Map.tryFind p.File locations with
              | Some lines when lines.Contains p.Line ->
                  yield $"[tool] a point you rejected is touched again: {p.File}:{p.Line} \"{oneLine p.Claim}\" (rejected in {p.Session} round {p.Round} {p.FindingId}: {oneLine p.Reason})"
              | _ -> ()
      | None -> () ]

let private openFindings (r: ReviewStore.Round) : int =
    let tri = ReviewStore.triageOf r
    r.Findings |> List.filter (fun f -> not (tri.ContainsKey f.Id)) |> List.length

/// The summary given to the human. Error: `short` with more than five `[agent]` items (refused, nothing is built).
/// Reads the round's diff.patch; the round must exist.
let summary (project: string) (session: string) (lane: string) (r: ReviewStore.Round) : Result<string, string> =
    let agent = agentItems project session
    if lane = "short" && agent.Length > shortAgentLimit then
        Error $"lane short allows at most {shortAgentLimit} [agent] must-verify items, the implement handoff(s) give {agent.Length}; keep only what tests cannot prove (module review-request)"
    else
        let dp = ReviewStore.diffPath project session r.Round
        let diff = if File.Exists dp then File.ReadAllText dp else ""
        let locations = ReviewStore.diffLocations diff
        // Every file of the package counts, also one the diff shows no line of (binary, empty) or that is staged only.
        let files = [ for path in (ReviewStore.sectionsOf diff).Keys do if path <> "" then path ] @ (r.Repos |> List.collect (fun x -> x.Changed)) |> List.distinct |> List.sort
        let tool = toolItems (markItems project session r files) project r.Feature files locations
        let sb = Text.StringBuilder()
        let line (s: string) = sb.Append(s).Append('\n') |> ignore
        line $"# Review request: session {session}, round {r.Round}"
        line ""
        line $"- review: {r.ReviewId}"
        if r.Repos.IsEmpty then line $"- change: {r.Base} .. {r.Head} ({files.Length} file(s))"
        else
            for x in r.Repos do
                let name = if x.Id = "" then "the workspace itself" else $"{x.Id} ({x.Path}/)"
                let unsure = String.Join("", [ for w in [ ReviewStore.startWarning x; ReviewStore.partText x ] do if w <> "" then $"; {w}" ])
                if x.Files > 0 then line $"- change in {name}: {ReviewStore.rangeText x} ({x.Files} file(s)){unsure}"
                elif x.BaseFrom <> "" then line (if unsure = "" then $"- no change in {name}" else $"- no change found in {name}{unsure}")
            line $"- diff: {ReviewStore.diffPath project session r.Round |> fun p -> Path.GetRelativePath(project, p).Replace('\\', '/')}"
        match r.Task with
        | Some t -> line $"- task: {t}"
        | None -> ()
        if lane = "fast" || lane = "full" then line $"- open AI-reviewer findings: {openFindings r}"
        line ""
        line "## Must verify"
        line ""
        line "What tests cannot prove. Everything else the tests cover."
        line ""
        let renderAgent (items: AgentItem list) = for i in items do line $"[agent] {i.Text}"
        if lane = "fast" || lane = "full" then
            let tasks = agent |> List.map (fun i -> i.Task) |> List.distinct
            for t in tasks do
                let title = defaultArg t "(no task id)"
                line $"### {title}"
                renderAgent (agent |> List.filter (fun i -> i.Task = t))
            if tasks.IsEmpty then line "[agent] none given by the implement handoffs"
        else
            renderAgent agent
            if agent.IsEmpty then line "[agent] none given by the implement handoff"
        for t in tool do
            line t
        if tool.IsEmpty then line "[tool] nothing flagged: no file is marked, no source without a test, no rejected point touched again, no approved lesson covering a changed file"
        let settled = ReviewLessons.approved project r.Feature
        if not settled.IsEmpty then
            line ""
            line "Approved lessons already settle these points; they are not asked again (reins recall shows them):"
            for l in settled do
                line $"[lesson] {ReviewLessons.titleOf l} (entry:{Memory.id l})"
        Ok(sb.ToString().TrimEnd('\n'))

/// "Lessons to propose": threads the human marked in arv as lessons, waiting for a proposal (arv `show` lessons table).
/// Empty when there are none. The pipeline never proposes or approves a lesson: the agent proposes in arv's own review
/// (`arv lesson propose`), the human approves in arv's UI.
let lessonsBlock (reqs: ReviewArv.LessonRequest list) : string =
    if reqs.IsEmpty then ""
    else
        let rows = ReviewLessons.proposalLines reqs |> List.map (fun l -> "  " + l)
        "\n\nLessons to propose (" + string reqs.Length + " thread(s) you marked in arv; this tool proposes and approves nothing: have the agent run arv lesson propose <thread> in arv, then approve in arv):\n" + String.Join("\n", rows)

/// Why arv is not used for a round with changes in listed repos (spec 021): it would show an empty or a partial change.
let arvSeesOne = "arv shows one git repository, and this change lies in the repos of the workspace"

let git (project: string) (args: string list) : Result<string, string> =
    match Tools.resolveExecutable "git" with
    | None -> Error "git is not on PATH"
    | Some exe ->
        match Tools.runArgvStdout exe ([ "--no-replace-objects"; "-c"; "core.quotepath=false"; "-c"; "diff.relative=false" ] @ args) project 60_000 with
        | Some 0, out -> Ok out
        | Some code, _ -> Error $"git {String.Join(' ', args |> List.truncate 2)} exited {code}"
        | None, _ -> Error "git did not start or timed out"

let resolve (project: string) (rev: string) : Result<string, string> =
    git project [ "rev-parse"; "--verify"; "--quiet"; rev + "^{commit}" ]
    |> Result.map (fun s -> s.Trim())
    |> Result.mapError (fun _ -> $"cannot resolve '{rev}' to a commit")

/// Default base: the merge base of HEAD with main or master.
let defaultBase (project: string) (head: string) : Result<string, string> =
    let tryBranch (b: string) =
        match resolve project b with
        | Ok _ -> (match git project [ "merge-base"; head; b ] with Ok s when s.Trim() <> "" -> Some(s.Trim()) | _ -> None)
        | Error _ -> None
    match tryBranch "main" |> Option.orElse (tryBranch "master") with
    | Some b -> Ok b
    | None -> Error "no --base given and no merge base with main or master was found"

/// Why arv would not show all of the round: it compares with the main branch, and that already holds some of the work.
let arvLeavesOut (project: string) (round: ReviewStore.Round) : string option =
    match (if round.Repos.IsEmpty then defaultBase project round.Head else Error "") with
    // from the same commit, or from an earlier one: arv shows all of it, or more
    | Ok b when b <> round.Base && not (git project [ "merge-base"; "--is-ancestor"; b; round.Base ]).IsOk ->
        match git project [ "diff"; "--name-only"; "--no-renames"; "--ignore-submodules=none"; round.Base; b ] with
        | Ok names when names.Trim() = "" -> None
        | Ok names ->
            let files = names.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
            Some $"arv compares with the main branch, and that already holds changes of this round, so arv does not show them ({RepoChecks.shown 10 files})"
        | Error e -> Some $"arv compares with the main branch, and whether that shows all of this round is not known: {e}"
    | _ -> None

/// Why this round is not reviewed in arv, or None.
let notInArv (project: string) (round: ReviewStore.Round) : string option =
    if ReviewStore.changesRepos round then Some arvSeesOne else arvLeavesOut project round

/// The gate card text (from the review state; read again at every `step next`). `arv`: the arv whose `show` names the
/// lessons to propose (None: none).
let gateTextWith (arv: ReviewArv.Arv option) (project: string) (session: string) (workflowId: string) (arvInstalled: bool) : string =
    let lane = laneOfWorkflow workflowId
    let several = match ReviewStore.latestRound project session with Ok r -> ReviewStore.changesRepos r | Error _ -> not (Repos.read project).Repos.IsEmpty
    let without =
        if several then Some arvSeesOne
        elif not arvInstalled then None
        else match ReviewStore.latestRound project session with Ok r -> arvLeavesOut project r | Error _ -> None
    // the round that waits; a new one takes any answer
    let waits = match ReviewStore.latestRound project session with Ok r when not (ReviewStore.fromEarlierRun project session r.Round) -> Some r | _ -> None
    let sign = match waits with Some r -> ReviewStore.signWord project session r | None -> ""
    let answer =
        match waits with
        | Some r when (ReviewStore.provenBefore "chat" project session r).IsSome -> $"the human answers in a terminal, since the round has a signed answer: reins review answer {session} --round {r.Round} --file FILE --sign (the first line is review"
        | _ -> "the human answers in one message that starts with the line review (then"
    let whole =
        $"answer file by file: the agent runs reins review parts {session} and shows the list, and {answer} for example ok N for file number N, change N:12 TEXT, remark N TEXT, change all TEXT for the whole change, unread N, rest ok). For the whole round at once the human, in a terminal: reins review verdict {session} approved|changes_requested{sign}"
    let how =
        if without.IsSome then
            $"{without.Value}: read the summary below and the diff it names, then {whole}."
        elif arvInstalled && sign = "" then
            $"arv is installed: reins review submit {session} opens the review in arv (the summary below is its message); when you are done there, reins review verdict {session} --arv records your verdict. Without arv: {whole}."
        else
            (if arvInstalled then "" else "arv is not installed: ") + $"read the summary below, then {whole}."
    let lessons () =
        match arv with
        // a round over several repositories is never in arv, and asking makes arv write its folder into the workspace: a
        // file the package did not show, so nobody could approve the round
        | Some a when arvInstalled && without.IsNone -> (match ReviewArv.show a with Some sh -> lessonsBlock sh.Lessons | None -> "")
        | _ -> ""
    // after an answer by file the next package starts where this one did, and says what changed since
    let byFile = match ReviewStore.latestRound project session with Ok r -> (ReviewStore.readAnswer project session r.Round).IsSome | Error _ -> false
    let redo =
        if byFile then
            let first = if several then "" else " and commit them"
            $"Have the changes made{first}, run reins review open {session} (the package shows the whole change again and names what changed since this answer; approvals of files that did not change are kept)"
        elif several then $"Have the changes made, run reins review open {session} (the package then holds what changed since the commits of this round; work that was not committed then is shown again)"
        else $"Have the changes made and commit them, run reins review open {session} (the package then holds only the later commits)"
    match ReviewStore.latestVerdict project session with
    | None ->
        $"REVIEW GATE: no review round for session {session} yet and no verdict file, so approve is refused. Run: reins review open {session} (in lane short this only records the round; no AI reviewer is started). Then {how}"
    | Some(r, None) ->
        let head =
            match ReviewStore.notCountedWith $": {how}" project session r.Round with
            | Some why -> $"REVIEW GATE: approve is refused. {why}"
            | None -> $"REVIEW GATE: round {r.Round} has no verdict file, so approve is refused. {how}"
        let body = match summary project session lane r with Ok s -> s | Error e -> e
        head + "\n\n" + body + lessons ()
    | Some(r, Some _) when ReviewStore.fromEarlierRun project session r.Round ->
        $"REVIEW GATE: the verdict of round {r.Round} was given in an earlier run of this session, so approve is refused. Run: reins review open {session}. Then {how}"
    | Some(r, Some v) when v.Verdict = ReviewAnswer.unread ->
        // a line that is copied approves no destructive file, and none at all when nobody knows which ones are
        let example =
            let known = match ReviewMarks.read project session r with Some(Ok m) -> Some m.Files | None -> Some Map.empty | Some(Error _) -> None
            ReviewStore.unreadIn project session r.Round
            |> List.tryFind (fun p -> known |> Option.exists (fun files -> not (files.TryFind p.Path |> Option.exists ReviewMarks.isDestructive)))
            |> Option.map (fun p -> string p.Number)
            |> Option.defaultValue "N"
        $"REVIEW GATE: {ReviewStore.unreadText (ReviewStore.unreadIn project session r.Round)} in round {r.Round} (source {ReviewStore.sourceShown project session v}, {v.At}), so approve is refused. Nothing is to do for an agent, and no new round is needed unless a file changes. The human reads these files and answers the same round again; what was approved stays approved: the agent runs reins review parts {session} and shows the list, and {answer} for example ok {example}). Or reply reject to abort the run."
    | Some(r, Some v) when v.Verdict = "approved" ->
        $"REVIEW GATE: round {r.Round} verdict approved (source {ReviewStore.sourceShown project session v}, {v.At}). Reply approve to pass the gate, or reject to abort the run." + lessons ()
    | Some(r, Some v) ->
        $"REVIEW GATE: round {r.Round} verdict {v.Verdict} (source {ReviewStore.sourceShown project session v}, {v.At}); approve is refused. {redo}, and record a new verdict; or reply reject to abort the run."

/// The gate card text with the real arv (when installed) asked for the lessons to propose. Same signature as before.
let gateText (project: string) (session: string) (workflowId: string) (arvInstalled: bool) : string =
    gateTextWith (if arvInstalled then Some(ReviewArv.real project) else None) project session workflowId arvInstalled
