module Agentic.Tool.Evidence

// Spec 014 increment E2 (FR-051..FR-056): `work_kind` and the evidence block of an implement handoff.
//
// - `resolveWorkKind`: the kind of a task comes from the plan item (`work_kind`), else a `[fix]`-style marker in the task
//   line, else the step; an unknown or invalid value is "not fix" and the card says so.
// - `check`: the `step done` refusals. A `fix` task needs a complete block (symptom, reproduction, cause as file:line,
//   mechanism, alternatives ruled out, blast radius with how it was found, a test or the reason there is none). Any
//   task that cites a `file:line` or a symbol is checked: the file and line must exist; a symbol must be in the code map,
//   and with no usable map it is looked up by a labelled word search (`fallback`).
// The checks prove that the citations exist, not that the diagnosis is right (FR-056).

open System
open System.IO
open System.Text.RegularExpressions
open System.Text.Json.Nodes

let workKinds = [ "feature"; "fix"; "refactor"; "docs" ]

let private marker = Regex(@"(?<![A-Za-z0-9_])(?:\[(feature|fix|refactor|docs)\]|kind:(feature|fix|refactor|docs))(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)

/// The work kind of a card and, when it is not one of the four, a note for the card and brief. First hit wins: the plan
/// item's `work_kind`, a `[fix]` or `kind:fix` marker in the task title, the step's own `work_kind`.
let resolveWorkKind (itemKind: string option) (title: string option) (stepKind: string option) : string option * string option =
    let norm (s: string) = s.Trim().ToLowerInvariant()
    let fromTitle =
        title
        |> Option.bind (fun t ->
            let m = marker.Match t
            if m.Success then Some(norm (if m.Groups[1].Success then m.Groups[1].Value else m.Groups[2].Value)) else None)
    let nonBlank (o: string option) = o |> Option.filter (fun s -> s.Trim() <> "")
    let picked = nonBlank itemKind |> Option.orElse fromTitle |> Option.orElse (nonBlank stepKind)
    match picked with
    | Some k ->
        let k = norm k
        if List.contains k workKinds then Some k, None
        else None, Some(sprintf "work_kind '%s' is not one of %s: the task is treated as not `fix`" k (String.Join(" | ", workKinds)))
    | None ->
        None, Some "work_kind unknown: the task is treated as not `fix` (name it in the plan item as work_kind: fix | feature | refactor | docs)"

/// T120: the `fix` items of a tasks handoff's `parallel_tasks`, derived by the tool (never written by the agent: `fix_tasks`
/// is a reserved output name). An item is a fix when `resolveWorkKind` says so (its `work_kind`, else a `[fix]` marker in its
/// title); each is copied with `work_kind: "fix"` so the diagnose card of a marker-only item still carries the kind.
let fixTasksOf (parallelTasks: JsonNode | null) : JsonArray =
    let result = JsonArray()
    match parallelTasks with
    | :? JsonArray as items ->
        for n in items do
            match n with
            | :? JsonObject as o ->
                let str (k: string) =
                    match o[k] with
                    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, t -> Some t | _ -> None)
                    | _ -> None
                match resolveWorkKind (str "work_kind") (str "title") None with
                | Some "fix", _ ->
                    let copy = JsonNode.Parse(o.ToJsonString()) :?> JsonObject
                    copy["work_kind"] <- JsonValue.Create("fix")
                    result.Add(copy)
                | _ -> ()
            | _ -> ()
    | _ -> ()
    result

// ---------------------------------------------------------------------------
// The evidence block
// ---------------------------------------------------------------------------

type Mode =
    /// The diagnose run of a `fix` task: a diagnosis, no patch, so no test and no blast radius yet.
    | Diagnose
    | Implement

type Outcome =
    { Reasons: string list
      /// How the citations were checked: `map`, `map_stale` or `fallback`. None when nothing was cited and nothing was required.
      Basis: string option
      /// Why the basis is not `map`, for the run record and the report.
      Note: string option }

let noEvidence = { Reasons = []; Basis = None; Note = None }

let private text (o: JsonObject) (k: string) : string =
    match o[k] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s.Trim() | _ -> v.ToString().Trim())
    | _ -> ""

let private obj (o: JsonObject) (k: string) : JsonObject option =
    match o[k] with
    | :? JsonObject as x -> Some x
    | _ -> None

let private items (o: JsonObject) (k: string) : JsonNode list =
    match o[k] with
    | :? JsonArray as a -> a |> Seq.choose Option.ofObj |> Seq.toList
    | _ -> []

let private location = Regex(@"^(.+?):(\d+)(?:[-–]\d+)?$", RegexOptions.Compiled)

type Cite =
    { File: string
      Line: int
      Symbol: string option }

/// A citation is `"file:line"`, `"file:line-line"`, or an object `{file, line, symbol?}`.
let private parseCite (n: JsonNode) : Result<Cite, string> =
    match n with
    | :? JsonValue as v ->
        let s = (match v.TryGetValue<string>() with | true, x -> x | _ -> v.ToString()).Trim()
        let m = location.Match s
        if m.Success then Ok { File = m.Groups[1].Value.Trim(); Line = int m.Groups[2].Value; Symbol = None }
        else Error s
    | :? JsonObject as o ->
        let f = text o "file"
        let ln = match Int32.TryParse(text o "line") with | true, n -> n | _ -> 0
        let sym = text o "symbol"
        if f <> "" && ln > 0 then Ok { File = f; Line = ln; Symbol = (if sym = "" then None else Some sym) }
        else Error(if f = "" then "(no file)" else f + ":" + text o "line")
    | _ -> Error "(not a citation)"

/// A text with blanks is a list of repos with their commits, already short.
let private short (c: string) = if c.Length > 7 && not (c.Contains ' ') then c.Substring(0, 7) else c

let private shown (s: string) = s.Replace('\\', '/')

/// Pure over the file system: does `file:line` exist? Returns the problem or None.
let private citeProblem (project: string) (c: Cite) : string option =
    let rooted = Path.IsPathRooted c.File || c.File.Replace('\\', '/').Split('/') |> Array.contains ".."
    if rooted then Some "the path leaves the project; cite a project-relative path"
    else
        let p = Path.Combine(project, c.File)
        if not (File.Exists p) then Some "file not found"
        else
            try
                let n = File.ReadLines p |> Seq.length
                if c.Line < 1 || c.Line > n then Some(sprintf "line is outside the file (%d lines)" n) else None
            with _ -> Some "file cannot be read"

/// The last part of a dotted name, as a word of its own.
let private wordRx (name: string) = Regex(@"\b" + Regex.Escape(name.Split('.') |> Array.last) + @"\b")

/// Is the symbol in this very file? Error: the file cannot be read for it.
let private inFileItself (project: string) (file: string) (name: string) : Result<bool, string> =
    try
        let path = Path.Combine(project, file)
        if FileInfo(path).Length >= 5_000_000L then Error "is too large to be searched" else Ok((wordRx name).IsMatch(File.ReadAllText path))
    with ex -> Error $"cannot be read: {ex.Message}"

/// Also what of the files was left out of the search.
let private wordIn (project: string) (file: string option) (name: string) : bool * string list =
    let rx = wordRx name
    let inFile (rel: string) =
        try
            let p = Path.Combine(project, rel)
            File.Exists p && FileInfo(p).Length < 400_000L && rx.IsMatch(File.ReadAllText p)
        with _ -> false
    match file with
    | Some f when File.Exists(Path.Combine(project, f)) -> inFile f, []
    | _ -> CodeMap.existsInFiles project inFile

/// The evidence block of a handoff: the top-level `evidence` of the contract (data-model.md), else `outputs.evidence`, the
/// place the review package of spec 017 reads. The top-level block wins when both exist.
let blockOf (handoff: JsonObject) : JsonObject option =
    match handoff["evidence"] with
    | :? JsonObject as e -> Some e
    | _ ->
        match handoff["outputs"] with
        | :? JsonObject as out ->
            match out["evidence"] with
            | :? JsonObject as e -> Some e
            | _ -> None
        | _ -> None

/// The refusals of one handoff's evidence. `evidence` comes from `blockOf` (None when the handoff has none).
let check (project: string) (workKind: string option) (mode: Mode) (evidence: JsonObject option) : Outcome =
    let isFix = (workKind = Some "fix")
    let reasons = ResizeArray<string>()
    let missing (field: string) = reasons.Add $"missing_field: evidence.{field}"
    match evidence with
    | None when isFix ->
        missing "(the whole block)"
        { Reasons = List.ofSeq reasons; Basis = None; Note = None }
    | None -> noEvidence
    | Some e ->
        if isFix then
            for f in [ "symptom"; "reproduction"; "mechanism" ] do
                if text e f = "" then missing f
            if (items e "alternatives_ruled_out" @ items e "ruled_out") |> List.isEmpty then missing "alternatives_ruled_out"
            if mode = Implement then
                let by = obj e "blast_radius" |> Option.map (fun b -> text b "found_by") |> Option.defaultValue ""
                if by = "" then missing "blast_radius.found_by"
                elif by = "semantic" then
                    reasons.Add "semantic_only: evidence.blast_radius.found_by is 'semantic'; a semantic hit is a lead, confirm it with the map, query, structural or an exact search and say which: map | query | structural | fallback"
                elif not (List.contains by [ "map"; "query"; "structural"; "fallback" ]) then
                    reasons.Add $"bad_field: evidence.blast_radius.found_by is '{by}', one of map | query | structural | fallback"
                // data-model: test {before_fail, after_pass, ref} or {none_reason}; also {name} and a top-level no_test_reason.
                let hasTest =
                    obj e "test" |> Option.exists (fun t -> text t "name" <> "" || text t "ref" <> "" || text t "none_reason" <> "")
                    || text e "no_test_reason" <> ""
                if not hasTest then missing "test"
        // The cause: a root cause cited as file:line, required for `fix`.
        let cites = ResizeArray<Cite>()
        let addCite (label: string) (n: JsonNode) =
            match parseCite n with
            | Ok c -> cites.Add c
            | Error raw -> reasons.Add $"bad_citation: {label} '{raw}' is not file:line"
        // data-model: `cause[]` is a list of {file, line, symbol?}; one citation (a string or an object) is accepted too.
        match e["cause"] with
        | :? JsonArray as a when a.Count > 0 -> for n in a do (if not (isNull n) then addCite "evidence.cause" n)
        | :? JsonArray -> if isFix then reasons.Add "missing_field: evidence.cause (a root cause as file:line)"
        | null -> if isFix then reasons.Add "missing_field: evidence.cause (a root cause as file:line)"
        | n -> addCite "evidence.cause" n
        for n in items e "citations" do addCite "evidence.citations item" n
        // A semantic hit is a lead: a block that says it found the blast radius that way rests on nothing exact (a `fix` task is told above).
        if not (isFix && mode = Implement) && obj e "blast_radius" |> Option.map (fun b -> text b "found_by") = Some "semantic" then
            reasons.Add "semantic_only: evidence.blast_radius.found_by is 'semantic'; a semantic hit is a lead, confirm it with the map, query, structural or an exact search and say which: map | query | structural | fallback"
        // A citation found by the semantic layer is a lead until an exact search confirmed it (it must still pass the file:line checks).
        let unconfirmed (label: string) (n: JsonNode) =
            match n with
            | :? JsonObject as o when (text o "source").ToLowerInvariant() = "semantic" ->
                let by = (text o "confirmed_by").ToLowerInvariant()
                let file = text o "file"
                let line = text o "line"
                if not (List.contains by [ "map"; "query"; "structural"; "exact" ]) then
                    reasons.Add $"unconfirmed_semantic: {label} {file}:{line} came from the semantic layer; add confirmed_by: map | query | structural | exact (a semantic hit is never evidence by itself)"
            | _ -> ()
        for n in items e "citations" do unconfirmed "evidence.citations item" n
        match e["cause"] with
        | :? JsonArray as a -> for n in a do (if not (isNull n) then unconfirmed "evidence.cause" n)
        | null -> ()
        | n -> unconfirmed "evidence.cause" n
        let named =
            items e "symbols"
            |> List.choose (fun n ->
                match n with
                | :? JsonValue as v ->
                    match v.TryGetValue<string>() with
                    | true, s when s.Trim() <> "" -> Some(s.Trim(), (None: string option))
                    | _ -> None
                | _ -> None)
        let fromCites = cites |> Seq.choose (fun c -> c.Symbol |> Option.map (fun s -> s, Some c.File)) |> Seq.toList
        let symbols = (named @ fromCites) |> List.distinct
        for c in cites |> Seq.distinct do
            match citeProblem project c with
            | Some why -> reasons.Add $"bad_citation: {shown c.File}:{c.Line} ({why})"
            | None -> ()
        // Symbols: the map when there is one, else a labelled word search.
        let cfg = CodeMap.readConfig project
        let mutable stale = false
        let mutable fell = false
        let mutable noMapWhy = None
        let notFound (s: string) (file: string option) (why: string) =
            match wordIn project file s with
            | true, _ -> ()
            | false, [] -> reasons.Add $"unknown_symbol: {s} {why}"
            | false, notes -> reasons.Add $"""unknown_symbol: {s} {why}; {String.Join("; ", notes)}"""
        // Spec 021 FR-015: with a repo table nobody commits before the review. A file the session wrote is not in the map yet, or
        // the map holds its old text, so there the file itself is asked.
        let after = CodeMap.changedAfterMap project cfg
        let itself = ResizeArray<string>()
        let unsure = ResizeArray<string>()
        let stateOf (file: string) =
            match after with
            // spelled as on disk: git tells names apart that a disk without cases takes for one
            | Some a when File.Exists(Path.Combine(project, file)) -> a.Of(Repos.onDisk project (shown file))
            | _ -> CodeMap.AsMapped
        let changedFile (file: string) = match after with Some a -> (match a.Of file with CodeMap.ChangedSince _ -> true | _ -> false) | None -> false
        /// A changed file that holds the name; what is not known about the changes goes to `unsure`.
        let inChanged (s: string) =
            match after with
            | None -> None
            | Some a ->
                let files, notes = a.All.Force()
                unsure.AddRange notes
                files |> List.tryFind (fun f -> File.Exists(Path.Combine(project, f)) && inFileItself project f s = Ok true)
        for c in cites do
            match stateOf c.File with
            | CodeMap.ChangedSince _ -> itself.Add(shown c.File)
            | CodeMap.ChangeUnknown why -> unsure.Add why
            | CodeMap.AsMapped -> ()
        for (s, file) in symbols do
            // The last part of the name is what is looked for; an empty one would match every text.
            if String.IsNullOrWhiteSpace(s.Split('.') |> Array.last) then reasons.Add $"unknown_symbol: {s} has no name after the last dot, so there is nothing to look for"
            else
            match file |> Option.map (fun f -> f, stateOf f) with
            | Some(f, CodeMap.ChangedSince commit) ->
                match inFileItself project f s with
                | Ok true -> ()
                | Ok false -> reasons.Add $"unknown_symbol: {s} is not in {shown f} (the file changed after the code map was built, map commit {short commit}, so the file itself was read)"
                | Error why -> reasons.Add $"unknown_symbol: {s} was not looked for: {shown f} {why}"
            | Some(_, CodeMap.ChangeUnknown why) -> notFound s file $"has no word match ({why}, so the code map was not asked)"
            | _ ->
            match CodeMap.lookupSymbolBut changedFile project cfg s with
            | CodeMap.InMap fresh -> if not fresh then stale <- true
            // The cited file is as the map saw it: a file that changed elsewhere says nothing about it.
            | CodeMap.NotInMap(true, commit) when after.IsSome && file.IsSome ->
                reasons.Add $"unknown_symbol: {s} is not in the code map (map commit {short commit}), and {shown file.Value} has not changed since; cite the file that holds it, as file:line"
            | CodeMap.NotInMap(true, commit) when after.IsSome ->
                match inChanged s with
                | Some f -> itself.Add f
                | None when unsure.Count > 0 -> notFound s file $"is not in the code map (map commit {short commit}) and has no word match in the tree"
                | None -> reasons.Add $"unknown_symbol: {s} is not in the code map (map commit {short commit}), nor in a file that changed since; cite code that exists in the tree, as file:line"
            | CodeMap.NotInMap(true, commit) ->
                reasons.Add $"unknown_symbol: {s} is not in the code map (map commit {short commit}); cite code that exists in the tree, as file:line"
            | CodeMap.NotInMap(false, commit) ->
                // A stale map may predate the symbol: the working tree decides, and the check is labelled.
                stale <- true
                notFound s file $"is not in the stale code map (map commit {short commit}) and no word match in the tree"
            | CodeMap.NoMap why ->
                fell <- true
                noMapWhy <- Some why
                notFound s file $"not found by the fallback word search (no code map: {why})"
        let declaredFallback = (obj e "blast_radius" |> Option.map (fun b -> text b "found_by") = Some "fallback")
        let basis =
            if fell || declaredFallback then Some "fallback"
            elif stale || itself.Count > 0 || unsure.Count > 0 then Some "map_stale"
            elif symbols.IsEmpty && not isFix then None
            else
                // No symbol needed the map: the basis is the map only when a usable fresh map exists.
                match CodeMap.statusFor project cfg [ for c in cites -> c.File ] with
                | CodeMap.Built(_, _, false) -> Some "map"
                | CodeMap.Built(_, _, true) -> Some "map_stale"
                | _ -> Some "fallback"
        let note =
            match basis with
            | Some "fallback" ->
                let why = match noMapWhy with Some w -> $" ({w})" | None -> ""
                Some $"evidence relies on fallback results: no usable code map{why}; file:line citations were checked against the files, symbols by word search"
            | Some "map_stale" ->
                [ if stale || (itself.Count = 0 && unsure.Count = 0) then "evidence was checked against a stale code map"
                  if itself.Count > 0 then
                      let files = itself |> Seq.distinct |> Seq.toList
                      let more = if files.Length > 10 then $" and {files.Length - 10} more" else ""
                      $"""{files.Length} file(s) changed after the code map was built, so the files themselves were read and symbols looked for by word: {String.Join(", ", List.truncate 10 files)}{more}"""
                  yield! unsure |> Seq.distinct ]
                |> fun parts -> Some(String.Join("; ", parts))
            | _ -> None
        { Reasons = List.ofSeq reasons; Basis = basis; Note = note }

/// True for the refusal reasons this module produces (the human-stop line names the refused evidence for them).
let isEvidenceReason (reason: string) : bool =
    [ "missing_field: evidence"; "bad_citation:"; "unknown_symbol:"; "semantic_only:"; "unconfirmed_semantic:"; "bad_field: evidence"; "diagnose_changed_tracked_file:" ]
    |> List.exists (fun p -> reason.StartsWith(p, StringComparison.Ordinal))
