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

let private sensitiveRx =
    Text.RegularExpressions.Regex(@"(^|/)(\.env[^/]*|[^/]*\.(pem|key|pfx|p12)|id_rsa[^/]*|[^/]*(secret|credential|password|token)s?[^/]*|[^/]*auth[^/]*)$", Text.RegularExpressions.RegexOptions.IgnoreCase)

/// Items the tool computes from the round's diff (changed files and their lines). Fixed wording, no judgement.
let toolItems (project: string) (feature: string option) (locations: Map<string, Set<int>>) : string list =
    let files = locations |> Map.toList |> List.map fst
    [ for f in files do
        match HandoffRules.protectedAreaOf f with
        | Some a -> yield $"[tool] protected area touched: {f} ({a})"
        | None -> if sensitiveRx.IsMatch(f.Replace('\\', '/')) then yield $"[tool] sensitive file touched: {f} (name suggests secrets, keys or auth)"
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
        let locations = if File.Exists dp then ReviewStore.diffLocations (File.ReadAllText dp) else Map.empty
        let tool = toolItems project r.Feature locations
        let sb = Text.StringBuilder()
        let line (s: string) = sb.Append(s).Append('\n') |> ignore
        line $"# Review request: session {session}, round {r.Round}"
        line ""
        line $"- review: {r.ReviewId}"
        line $"- change: {r.Base} .. {r.Head} ({locations.Count} file(s))"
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
        if tool.IsEmpty then line "[tool] nothing flagged: no protected or sensitive file, no source without a test, no rejected point touched again, no approved lesson covering a changed file"
        let settled = ReviewLessons.approved project r.Feature
        if not settled.IsEmpty then
            line ""
            line "Approved lessons already settle these points; they are not asked again (agentic-tool recall shows them):"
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

/// The gate card text (from the review state; read again at every `step next`). `arv`: the arv whose `show` names the
/// lessons to propose (None: none).
let gateTextWith (arv: ReviewArv.Arv option) (project: string) (session: string) (workflowId: string) (arvInstalled: bool) : string =
    let lane = laneOfWorkflow workflowId
    let how =
        if arvInstalled then
            $"arv is installed: agentic-tool review submit {session} opens the review in arv (the summary below is its message); when you are done there, agentic-tool review verdict {session} --arv records your verdict. Without arv: agentic-tool review verdict {session} approved|changes_requested."
        else
            $"arv is not installed: read the summary below, then agentic-tool review verdict {session} approved|changes_requested."
    let lessons () =
        match arv with
        | Some a when arvInstalled -> (match ReviewArv.show a with Some sh -> lessonsBlock sh.Lessons | None -> "")
        | _ -> ""
    match ReviewStore.latestVerdict project session with
    | None ->
        $"REVIEW GATE: no review round for session {session} yet and no verdict file, so approve is refused. Run: agentic-tool review open {session} (in lane short this only records the round; no AI reviewer is started). Then {how}"
    | Some(r, None) ->
        let head =
            $"REVIEW GATE: round {r.Round} has no verdict file, so approve is refused. {how}"
        let body = match summary project session lane r with Ok s -> s | Error e -> e
        head + "\n\n" + body + lessons ()
    | Some(r, Some v) when v.Verdict = "approved" ->
        $"REVIEW GATE: round {r.Round} verdict approved (source {v.Source}, {v.At}). Reply approve to pass the gate, or reject to abort the run." + lessons ()
    | Some(r, Some v) ->
        $"REVIEW GATE: round {r.Round} verdict changes_requested (source {v.Source}, {v.At}); approve is refused. Have the changes made and commit them, run agentic-tool review open {session} (the package then holds only the later commits), and record a new verdict; or reply reject to abort the run."

/// The gate card text with the real arv (when installed) asked for the lessons to propose. Same signature as before.
let gateText (project: string) (session: string) (workflowId: string) (arvInstalled: bool) : string =
    gateTextWith (if arvInstalled then Some(ReviewArv.real project) else None) project session workflowId arvInstalled
