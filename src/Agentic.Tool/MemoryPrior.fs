module Agentic.Tool.MemoryPrior

// Spec 016 increment E (FR-017..FR-020, T032, T035): the prior-work check of a lane.
//
// Before the first requirements card, `recall` runs over every source with the request text. The top hits go into the
// brief by path (never pasted), and the shown hits are stored on the card. The requirements handoff then judges each
// shown hit (`prior_work[]`, checked in HandoffRules). A `duplicate` or `conflicts` verdict opens the lane gate
// `prior-work`; the human answers it with `reins prior-work answer <session> stop|extend|proceed` (Q-P11,
// decided 2026-12-17), which writes `_code_agent/<session>/prior-work/answer.json` and one `decision` entry. The gate
// reads that file the way the review gate reads `verdict.json` (017 FR-008). Q-P10: short, fast and full only.

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Text.Json.Nodes

let answers = [ "stop"; "extend"; "proceed" ]
let verdicts = [ "duplicate"; "extends"; "conflicts"; "unrelated" ]

/// A hit that was shown to the requirements role: where it is, when it changed and what state it is in.
type Shown =
    { Source: string
      Path: string
      Heading: string
      Date: string
      Status: string }

/// What the check found: the hits shown (after the brief budget) and how many candidates each provider returned (FR-020).
type Check =
    { Shown: Shown list
      Candidates: (string * int) list
      /// Spec 016 T024: labelled leads of an optional semantic provider ("path:line"). They are hints only: they are not
      /// in `Shown`, so the handoff does not have to judge them and a verdict on them cannot stop the lane.
      Leads: string list
      /// The semantic state when a provider is chosen (`fresh`, `stale`, ...), with its label; None when no provider.
      LeadsNote: string option }

/// Hits shown at most (FR-017: "top hits").
let maxShown = 5
/// Candidates counted per provider.
let candidateCap = 50
let private queryChars = 1500

/// The recall query: the request text. A request that is a path to a file inside the project is read (first chars).
let queryOf (project: string) (inputs: string list) : string =
    let one (s: string) =
        let p = try Path.GetFullPath(Path.Combine(project, s)) with _ -> ""
        if p <> "" && File.Exists p && p.StartsWith(Path.GetFullPath project, StringComparison.Ordinal) then
            try
                let t = File.ReadAllText p
                if t.Length > queryChars then t.Substring(0, queryChars) else t
            with _ -> s
        else s
    let q = String.Join(" ", inputs |> List.map one)
    if q.Length > queryChars then q.Substring(0, queryChars) else q

let private git (project: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        try
            let psi = ProcessStartInfo(FileName = exe, WorkingDirectory = project, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
            for a in args do psi.ArgumentList.Add a
            GitEnv.cleanGit psi
            use p = Process.Start psi
            let out = p.StandardOutput.ReadToEnd()
            if p.WaitForExit 5000 && p.ExitCode = 0 then Some(out.Trim()) else None
        with _ -> None

let private statusRx = Regex(@"^\s*(?:[-*]\s*)?\*{0,2}Status\*{0,2}\s*:\s*\*{0,2}\s*(.+?)\s*$", RegexOptions.Multiline ||| RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

/// Date (last commit of the file, else its last write) and status of a document hit.
let private docFacts (project: string) (path: string) : string * string =
    let full = Path.Combine(project, path)
    let date =
        match git project [ "log"; "-1"; "--format=%cs"; "--"; path ] with
        | Some d when d <> "" -> d
        | _ -> try File.GetLastWriteTimeUtc(full).ToString("yyyy-MM-dd") with _ -> "-"
    let text = try File.ReadAllText full with _ -> ""
    let status =
        match statusRx.Match text with
        | m when m.Success -> m.Groups.[1].Value.Trim()
        | _ ->
            // A spec with no Status line: the progress of its tasks.md says how far the work went.
            let tasks = Path.Combine(Path.GetDirectoryName full |> Option.ofObj |> Option.defaultValue "", "tasks.md")
            if File.Exists tasks then
                let t = try File.ReadAllText tasks with _ -> ""
                let done' = Regex.Matches(t, @"^\s*- \[[xX]\]", RegexOptions.Multiline).Count
                let all = done' + Regex.Matches(t, @"^\s*- \[ \]", RegexOptions.Multiline).Count
                if all = 0 then "-" else $"tasks {done'}/{all} done"
            else "-"
    date, status

let private shownOf (project: string) (f: Memory.Found) : Shown =
    match f.Indexed with
    | Some d ->
        let e = d.Entry
        let v k = match Memory.field k e with "" -> "-" | s -> s
        { Source = f.Source; Path = Memory.entryDocPath (Memory.id e); Heading = v "type"; Date = v "date"; Status = v "state" }
    | None ->
        let date, status = if f.Source = "run_handoff" || f.Source = "session_handoff" then docFacts project f.Path |> fun (d, _) -> d, "-" else docFacts project f.Path
        { Source = f.Source; Path = f.Path; Heading = f.Heading; Date = date; Status = status }

let private line (s: Shown) : string =
    $"- {s.Path} ({s.Source}, {s.Heading}) date={s.Date} status={s.Status}"

let private leadLine (l: string) : string = $"  - [semantic] {l} (lead only, not judged: confirm with an exact search)"

let private tokens (t: string) = Budget.estTokens (Encoding.UTF8.GetByteCount t)

let private noneLine (candidates: int) =
    $"- Possible prior work: none found ({candidates} candidates from full-text search over specs, plans, tasks, ADRs, glossary, entries and handoffs). Write outputs.prior_work = [] and outputs.prior_work_stop = false."

let private handoffRule =
    "  Judge each hit by business meaning, not wording. Handoff: outputs.prior_work = one item per hit above {path, verdict: duplicate|extends|conflicts|unrelated, reason: one line in business terms}; outputs.prior_work_stop = true when any verdict is duplicate or conflicts. When it is true, write NO spec files: the human decides first (stop, extend or proceed)."

/// FR-017: the "possible prior work" block of the requirements brief, and the hits it shows. `room` is what is left of
/// `brief_tokens`; hits that do not fit are dropped, lowest ranked first, and the number dropped is stated.
let rec block (check: Check) (room: int) : string * Shown list =
    let text, kept = blockCore check room
    let used = if text = "" then 0 else tokens text
    let head = match check.LeadsNote with Some n when text <> "" -> [ $"  ({n})" ] | _ -> []
    let leadLines = [ for l in check.Leads -> leadLine l ]
    let rec take (acc: string list) (u: int) (rest: string list) =
        match rest with
        | l :: tl when u + tokens (l + "\n") <= room -> take (l :: acc) (u + tokens (l + "\n")) tl
        | _ -> List.rev acc
    let extra = take [] (used + (head |> List.sumBy (fun h -> tokens (h + "\n")))) leadLines
    if text = "" || (head.IsEmpty && extra.IsEmpty) then text, kept
    else text + String.Join("\n", head @ extra) + "\n", kept

and private blockCore (check: Check) (room: int) : string * Shown list =
    let cands = check.Candidates |> List.sumBy snd
    if check.Shown.IsEmpty then
        let t = noneLine cands + "\n"
        (if tokens t <= room then t else ""), []
    else
        let header = "- Possible prior work (earlier work that may already cover this request; read the file, do not copy it):"
        let fixed' = tokens (header + "\n" + handoffRule + "\n")
        let rec take (acc: Shown list) (used: int) (rest: Shown list) =
            match rest with
            | s :: tl when used + tokens (line s + "\n") <= room -> take (s :: acc) (used + tokens (line s + "\n")) tl
            | _ -> List.rev acc, rest.Length
        let kept, dropped = take [] fixed' check.Shown
        if kept.IsEmpty then
            let t = noneLine cands + "\n"
            (if tokens t <= room then t else ""), []
        else
            let more = if dropped > 0 then [ $"  ({dropped} more not listed: brief budget)" ] else []
            String.Join("\n", header :: (kept |> List.map line) @ more @ [ handoffRule ]) + "\n", kept

/// FR-017/FR-020: the check. Recall over every source (FR-014) with the request text; one hit per path, best first; the
/// session's own handoffs are not prior work. Only the `fulltext` provider exists today; `semantic` is reported only
/// when a provider returns candidates, which none does yet.
let rec run (project: string) (session: string) (inputs: string list) : Check = runExcluding project session inputs []

/// `run` without the files the step itself wrote in an earlier attempt (`excluded`, project-relative): on a retry the brief must
/// not offer the run's own spec as "prior work" (the agent could judge it a duplicate of itself and stop the lane).
and runExcluding (project: string) (session: string) (inputs: string list) (excluded: string list) : Check =
    let query = queryOf project inputs
    let own = $"_code_agent/{session}/"
    let excludedSet = excluded |> List.map (fun p -> p.Replace('\\', '/').TrimStart('.', '/')) |> Set.ofList
    let found =
        try
            if query.Trim() = "" then []
            else Memory.recallSources project None (Some session) false None query None None false candidateCap
        with _ -> []
    let found =
        found
        |> List.filter (fun f ->
            let p = f.Path.Replace('\\', '/')
            not (p.StartsWith(own, StringComparison.Ordinal)) && not (excludedSet.Contains(p.TrimStart('.', '/'))))
    let shown =
        found
        |> List.map (shownOf project)
        |> List.distinctBy (fun s -> s.Path)
        |> List.truncate maxShown
    // Spec 016 T024: an optional semantic provider adds leads (fresh index only), at most 3, labelled and never judged.
    let leads = if query.Trim() = "" then Semantic.leads project "" 0 else Semantic.leads project query 3
    let known = shown |> List.map (fun s -> s.Path) |> Set.ofList
    let sem =
        leads.Items
        |> List.filter (fun c -> not (known.Contains c.Path))
        |> List.map (fun c -> if c.Line <> "" then c.Path + ":" + c.Line else c.Path)
    let cands = [ yield "fulltext", found.Length; if leads.State <> "off" then yield "semantic", leads.Items.Length ]
    { Shown = shown; Candidates = cands; Leads = sem; LeadsNote = Semantic.stateLabel leads }

// ---------------------------------------------------------------------------
// The card and the handoff: what was shown
// ---------------------------------------------------------------------------

let shownToJson (s: Shown) : JsonObject =
    let o = JsonObject()
    o["path"] <- JsonValue.Create s.Path
    o["source"] <- JsonValue.Create s.Source
    o["heading"] <- JsonValue.Create s.Heading
    o["date"] <- JsonValue.Create s.Date
    o["status"] <- JsonValue.Create s.Status
    o

let private str (o: JsonObject) (k: string) = match o[k] with | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s | _ -> "") | _ -> ""

let shownOfJson (o: JsonObject) : Shown =
    { Source = str o "source"; Path = str o "path"; Heading = str o "heading"; Date = str o "date"; Status = str o "status" }

/// The card fields of a check: `prior_work_shown[]` and `prior_work_candidates{provider: n}`.
let putOnCard (card: JsonObject) (check: Check) (shown: Shown list) : unit =
    let arr = JsonArray()
    for s in shown do arr.Add(shownToJson s)
    card["prior_work_shown"] <- arr
    let c = JsonObject()
    for (p, n) in check.Candidates do c[p] <- JsonValue.Create n
    card["prior_work_candidates"] <- c
    // Leads are stored apart from `prior_work_shown`: the handoff judges the shown hits only.
    if not check.Leads.IsEmpty then
        let l = JsonArray()
        for x in check.Leads do l.Add(JsonValue.Create x)
        card["prior_work_leads"] <- l

/// The hits shown on a card, or None when the card has no prior-work check.
let shownOnCard (card: JsonObject) : Shown list option =
    match card["prior_work_shown"] with
    | :? JsonArray as a -> Some(a |> Seq.choose (fun n -> match n with :? JsonObject as o -> Some(shownOfJson o) | _ -> None) |> Seq.toList)
    | _ -> None

let candidatesOnCard (card: JsonObject) : (string * int) list =
    match card["prior_work_candidates"] with
    | :? JsonObject as o ->
        o |> Seq.choose (fun kv -> match kv.Value with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> Some(kv.Key, n) | _ -> None) | _ -> None) |> Seq.toList
    | _ -> []

// ---------------------------------------------------------------------------
// The gate answer (Q-P11)
// ---------------------------------------------------------------------------

let answerDir (project: string) (session: string) : string = Path.Combine(Runs.sessionDir project session, "prior-work")
let answerPath (project: string) (session: string) : string = Path.Combine(answerDir project session, "answer.json")

type AnswerRecord = { Answer: string; Source: string; Entry: string; Cited: string list; At: string }

/// The recorded answer. None: no file, or a file that is not a valid answer (it never counts as one).
let readAnswer (project: string) (session: string) : AnswerRecord option =
    let p = answerPath project session
    if not (File.Exists p) then None
    else
        try
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o when List.contains (str o "answer") answers ->
                let cited = match o["cited"] with | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None) |> Seq.toList | _ -> []
                Some { Answer = str o "answer"; Source = str o "source"; Entry = str o "entry"; Cited = cited; At = str o "at" }
            | _ -> None
        with _ -> None

/// Why the `prior-work` gate (`verdict_file: prior_work`) cannot pass `answer` (the gate verdict) now, or None.
/// `reject` always passes the file check (the human refuses the lane). `approve` needs the human's answer `extend` or
/// `proceed`; `stop` and no answer both refuse it.
let gateRefusal (project: string) (session: string) (key: string) : string option =
    match readAnswer project session with
    | None ->
        Some $"prior-work gate '{key}': no answer file for session '{session}', so it cannot pass (the human decides: reins prior-work answer {session} stop|extend|proceed)"
    | Some a when a.Answer = "stop" ->
        Some $"prior-work gate '{key}': the human answered stop, so approve is refused; answer reject to end the lane (or the human gives a new answer: reins prior-work answer {session} extend|proceed)"
    | Some _ -> None

/// Those of `artifacts` that the earlier card of the step did not list as prior work: a step may name an old file it only read.
let notListedBefore (card: JsonObject option) (artifacts: string list) : string list =
    let plain (p: string) = (HandoffRules.pathKey p)
    let listed = set [ for s in card |> Option.bind shownOnCard |> Option.defaultValue [] -> plain s.Path ]
    artifacts |> List.filter (fun a -> not (listed.Contains(plain a)))

/// The hits the gate shows the human: those of the newest requirements card that carries a prior-work check.
let shownOfSession (project: string) (session: string) : Shown list =
    let runs = Path.Combine(Runs.sessionDir project session, "runs")
    if not (Directory.Exists runs) then []
    else
        Directory.GetDirectories runs
        |> Array.choose (fun d ->
            let c = Path.Combine(d, "card.json")
            if File.Exists c then
                try
                    match JsonNode.Parse(File.ReadAllText c) with
                    | :? JsonObject as o -> shownOnCard o |> Option.map (fun s -> File.GetLastWriteTimeUtc c, s)
                    | _ -> None
                with _ -> None
            else None)
        |> Array.sortBy fst
        |> Array.tryLast
        |> Option.map snd
        |> Option.defaultValue []

/// The hits the requirements handoff judged `duplicate` or `conflicts`, newest requirements run first: what the gate
/// shows the human (path, date, status) and what the decision entry cites.
let flaggedOfSession (project: string) (session: string) : Shown list =
    let runs = Path.Combine(Runs.sessionDir project session, "runs")
    if not (Directory.Exists runs) then []
    else
        let withHandoff =
            Directory.GetDirectories runs
            |> Array.choose (fun d ->
                let h = Path.Combine(d, "handoff.json")
                let c = Path.Combine(d, "card.json")
                if File.Exists h && File.Exists c then
                    try
                        match JsonNode.Parse(File.ReadAllText h), JsonNode.Parse(File.ReadAllText c) with
                        | (:? JsonObject as ho), (:? JsonObject as co) when (shownOnCard co).IsSome -> Some(File.GetLastWriteTimeUtc h, ho, co)
                        | _ -> None
                    with _ -> None
                else None)
            |> Array.sortBy (fun (t, _, _) -> t)
            |> Array.tryLast
        match withHandoff with
        | None -> []
        | Some(_, ho, co) ->
            let shown = shownOnCard co |> Option.defaultValue []
            let flagged =
                match ho["outputs"] with
                | :? JsonObject as outs ->
                    match outs["prior_work"] with
                    | :? JsonArray as a ->
                        a |> Seq.choose (fun n -> match n with :? JsonObject as o when List.contains (str o "verdict") [ "duplicate"; "conflicts" ] -> Some(str o "path") | _ -> None) |> Seq.toList
                    | _ -> []
                | _ -> []
            shown |> List.filter (fun s -> List.contains s.Path flagged)

/// T035: the decision entry for an answer, with the earlier work cited (paths in the `cites` field and in the body).
let decisionEntry (session: string) (now: DateTime) (answer: string) (cited: Shown list) (feature: string option) : Memory.Entry =
    let id = $"prior-work-{now:yyyyMMddHHmmss}-{answer}"
    let paths = cited |> List.map (fun s -> s.Path) |> List.truncate 3
    let what =
        match answer with
        | "stop" -> "stopped the lane"
        | "extend" -> "chose to extend the earlier work"
        | _ -> "chose to proceed anyway"
    let where = if paths.IsEmpty then "earlier work" else String.Join(", ", paths)
    let scope, scopeRef = match feature with Some f -> "feature", f | None -> "project", ""
    { Fields =
        [ yield "id", id
          yield "type", "decision"
          yield "scope", scope
          if scopeRef <> "" then yield "scope_ref", scopeRef
          yield "state", "accepted"
          yield "origin", "human"
          yield "author", "human"
          yield "date", now.ToString("yyyy-MM-dd")
          yield "session", session
          if not paths.IsEmpty then yield "cites", String.Join(", ", paths) ]
        |> Map.ofList
      Body = $"Prior-work check: the human {what} after the check found {where}." }

/// `reins prior-work answer <session> stop|extend|proceed`: write the answer file and the decision entry.
/// 0 done, 1 refused (nothing written).
let runAnswer (project: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (session: string) (answer: string) : int =
    let dir = Runs.sessionDir project session
    if not (List.contains answer answers) then
        err.WriteLine $"prior-work answer: '{answer}' is not an answer (stop | extend | proceed)"
        1
    elif not (Directory.Exists dir) then
        err.WriteLine $"prior-work answer: no session '{session}' under _code_agent/"
        1
    else
        let shown = shownOfSession project session
        let flagged = flaggedOfSession project session
        if shown.IsEmpty then
            err.WriteLine $"prior-work answer: session '{session}' has no requirements card with a prior-work check, so there is nothing to answer"
            1
        else
            let cited = if flagged.IsEmpty then shown else flagged
            let entry = decisionEntry session now answer cited (Memory.currentFeature project None)
            match Memory.tryWriteEntry project entry with
            | Error e ->
                err.WriteLine $"prior-work answer: the decision entry was refused ({e}); no answer was recorded"
                1
            | Ok() ->
                let o = JsonObject()
                o["answer"] <- JsonValue.Create answer
                o["source"] <- JsonValue.Create "cli"
                o["entry"] <- JsonValue.Create(Memory.id entry)
                let c = JsonArray()
                for s in cited do c.Add(JsonValue.Create s.Path)
                o["cited"] <- c
                o["at"] <- JsonValue.Create(Runs.utcStamp now)
                try
                    PathSafety.SafeDir.CreateDirectory(answerDir project session) |> ignore
                    let path = answerPath project session
                    let tmp = path + ".tmp"
                    PathSafety.SafeFile.WriteAllText(tmp, o.ToJsonString(PipelineHome.jsonOptions) + "\n")
                    PathSafety.SafeFile.Move(tmp, path, true)
                    // Spec 018 FR-001: one decision record per answer; a failed write never undoes the answer.
                    let prev = GateRecords.latestFor project "prior_work_answer" session "prior-work"
                    let d =
                        { GateRecords.basic project now session "prior_work_answer" "prior-work" (GateRecords.laneOfSession project session) with
                            Saw = shown |> List.map (fun s -> match GateRecords.sawFile project (Path.Combine(project, s.Path)) with Some x -> x | None -> { Ref = s.Path.Replace('\\', '/'); Sha256 = "" })
                            Recommendations = [ $"prior-work check: {shown.Length} earlier work shown, {flagged.Length} judged duplicate or conflicts" ]
                            Answer = answer
                            Supersedes = prev |> Option.map (fun p -> p.Id) |> Option.defaultValue "" }
                    match GateRecords.write project d with
                    | Ok _ -> ()
                    | Error e -> err.WriteLine $"WARN prior-work answer: the decision record could not be written ({e})"
                    out.WriteLine $"prior-work answer {answer} recorded: {Path.GetRelativePath(project, path).Replace('\\', '/')} (decision entry {Memory.id entry})"
                    match answer with
                    | "stop" -> out.WriteLine "next: the human replies reject at the prior-work gate to end the lane"
                    | _ -> out.WriteLine "next: the human replies approve at the prior-work gate; the requirements step then runs again and writes the spec"
                    0
                with ex ->
                    err.WriteLine $"prior-work answer: the answer file could not be written: {ex.Message}"
                    1

/// The gate card text: the earlier work the human decides about.
let gateMessage (project: string) (session: string) : string =
    let flagged = flaggedOfSession project session
    let items = if flagged.IsEmpty then shownOfSession project session else flagged
    let list = items |> List.map (fun s -> $"{s.Path} (date {s.Date}, status {s.Status})") |> String.concat "; "
    $"The request may repeat or contradict earlier work: {list}. The human answers with: reins prior-work answer {session} stop|extend|proceed, then replies approve (extend or proceed) or reject (stop)."

let usage = "usage: reins prior-work answer <session> stop | extend | proceed [--target DIR]   (human-only)"

let runCli (cwd: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let rec target (xs: string list) (acc: string list) (t: string option) =
        match xs with
        | "--target" :: v :: r -> target r acc (Some v)
        | x :: r -> target r (x :: acc) t
        | [] -> t, List.rev acc
    let t, rest = target args [] None
    let project =
        match t with
        | Some d -> Path.GetFullPath(Path.Combine(cwd, d))
        | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd
    match rest with
    | [ "answer"; session; a ] -> runAnswer project now out err session a
    | _ ->
        err.WriteLine usage
        2
