module Agentic.Tool.Dossier

// Feature dossier knowledge check (spec 017 FR-013, FR-014, FR-016, FR-024; SC-004, SC-005).
// The tool computes the expected id list from spec.md and tasks.md, never from what the owner declares, and
// compares it with `dossier.md`. Format: specs/017-local-review/contracts/dossier.md.
// Read-only, except `--write-hashes`, which rewrites only the `## Sources` section of dossier.md.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions

type ItemKind =
    | Requirement
    | Criterion
    | Scenario
    | Task
    | MemoryEntry

type Expected = { Id: string; Kind: ItemKind }

type Coverage =
    | Covered
    | Unknown
    | Missing

/// Source documents whose hashes the dossier records (FR-016), in report order.
let sourceFiles = [ "spec.md"; "plan.md"; "tasks.md" ]

let private reqRe = Regex(@"^\s*[-*]\s+\*\*((?:FR|SC)-\d+[a-z]?)\b", RegexOptions.Compiled)
let private storyRe = Regex(@"^#{2,4}\s+User Story\s+(\d+[a-z]?)\b", RegexOptions.Compiled)
let private headingRe = Regex(@"^#{1,6}\s", RegexOptions.Compiled)
let private scenarioHeadRe = Regex(@"^\**\s*Acceptance Scenarios?\b", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)
let private numberedRe = Regex(@"^\s{0,3}(\d+)\.\s", RegexOptions.Compiled)
let private labelRe = Regex(@"^\*\*[^*]+\*\*\s*:?\s*$", RegexOptions.Compiled)
/// A task line of a hand-made `tasks.md` (`- [ ] T012 [P] [US1] Text`) and of one rendered from `br` (spec 011:
/// "- [ ] T012 [P] `<br id>` Text"). Older rendered files have `[P]` before the label.
let private taskRe =
    Regex(
        @"^\s*[-*]\s+(?:\[[ xX]\]\s+)?(?:\[P\]\s+)?(T\d+)\b(?:\s+\[P\])?(?:\s+`([A-Za-z0-9][A-Za-z0-9._]*(?:-[A-Za-z0-9._]+)+)`)?",
        RegexOptions.Compiled
    )

/// The `T###` label of a task line, and the `br` id when the line has one.
let taskOnLine (line: string) : (string * string option) option =
    let m = taskRe.Match line
    if m.Success then Some(m.Groups[1].Value, (if m.Groups[2].Success then Some m.Groups[2].Value else None)) else None

/// The notice `Render-TasksFromBr.ps1` (skill tasks-beads) puts into the `tasks.md` it writes, in its present and its
/// earlier wording.
let private renderedRe = Regex(@"^> \*\*Authority:\*\* beads rust \(`br`\)", RegexOptions.Compiled ||| RegexOptions.Multiline)

/// The text of a `tasks.md` that was rendered from `br`, not written by hand.
let isRendered (tasks: string) : bool = renderedRe.IsMatch tasks

let private stateRe = Regex(@"^(\s*[-*]\s+)(?:\[[ xX]\]\s+)?(?:\[P\]\s+)?(T\d+)\b(?:\s+\[P\])?", RegexOptions.Compiled)

/// A task line rendered from `br` (it has a `br` id) without its checkbox and `[P]`: they follow the state of the issue,
/// not what the task is. Any other line as it is.
let private withoutState (line: string) : string =
    match taskOnLine line with
    | Some(_, Some _) -> stateRe.Replace(line, "$1$2", 1)
    | _ -> line

/// The text of the item that starts on line `lineNo` (1-based): that line and the indented lines after it that continue it,
/// whitespace collapsed. A blank line, a heading or the next list or numbered item ends it.
let private itemText (lines: string[]) (lineNo: int) : string =
    let continues (l: string) =
        l.Trim() <> "" && Char.IsWhiteSpace l[0] && not (reqRe.IsMatch l || taskRe.IsMatch l || numberedRe.IsMatch l || headingRe.IsMatch l)
    let tail = lines |> Array.skip lineNo |> Array.takeWhile continues
    Regex.Replace(String.Join(" ", Array.append [| lines[lineNo - 1] |] tail), @"\s+", " ").Trim()

/// Requirement (`FR-###`), success criterion (`SC-###`) and acceptance scenario ids of a spec, in file order.
/// A requirement or criterion is a list item that starts with its bold id (`- **FR-001**`); a mention in prose does not count.
/// A scenario is a numbered item under `**Acceptance Scenarios**` inside a `User Story N` section; its id is `AS-<story>.<n>`
/// (story 1, item 2 is `AS-1.2`). A spec without such a list yields no scenario.
let specItems (spec: string) : (Expected * string) list =
    let found = ResizeArray<Expected * string>()
    let seen = Collections.Generic.HashSet<string>()
    let all = spec.Replace("\r\n", "\n").Split('\n')
    let lineNo = ref 0
    let add id kind = if seen.Add id then found.Add(({ Id = id; Kind = kind }, itemText all lineNo.Value))
    let mutable story: string option = None
    let mutable inScenarios = false
    for line in all do
        lineNo.Value <- lineNo.Value + 1
        let sm = storyRe.Match line
        if sm.Success then
            story <- Some sm.Groups[1].Value
            inScenarios <- false
        elif headingRe.IsMatch line then
            inScenarios <- false
            // a new top-level section ends the story; a sub-heading inside a story does not
            if line.StartsWith "## " || line.StartsWith "# " then story <- None
        elif scenarioHeadRe.IsMatch line then
            inScenarios <- story.IsSome
        elif labelRe.IsMatch line then
            inScenarios <- false
        else
            let rm = reqRe.Match line
            if rm.Success then
                let id = rm.Groups[1].Value
                add id (if id.StartsWith "FR-" then Requirement else Criterion)
            elif inScenarios && story.IsSome then
                let nm = numberedRe.Match line
                if nm.Success then add $"AS-{story.Value}.{nm.Groups[1].Value}" Scenario
    List.ofSeq found

let specIds (spec: string) : Expected list = specItems spec |> List.map fst

/// Task ids (`T###`) of a tasks.md with the text of each task line, in file order: list items, with or without a checkbox.
/// Of a rendered file the text has no checkbox and no `[P]`.
let taskItems (tasks: string) : (Expected * string) list =
    let all = tasks.Replace("\r\n", "\n").Split('\n') |> if isRendered tasks then Array.map withoutState else id
    let seen = Collections.Generic.HashSet<string>()
    [ for i in 0 .. all.Length - 1 do
          match taskOnLine all[i] with
          | Some(label, _) when seen.Add label -> yield { Id = label; Kind = Task }, itemText all (i + 1)
          | _ -> () ]

let taskIds (tasks: string) : Expected list = taskItems tasks |> List.map fst

/// `T###` label -> `br` id, for a tasks.md rendered from `br`: a dossier may name a task by either.
let private trackerIds (featureDir: string) : Map<string, string> =
    let tasks = Path.Combine(featureDir, "tasks.md")
    if not (File.Exists tasks) then
        Map.empty
    else
        File.ReadAllLines tasks
        |> Array.choose taskOnLine
        |> Array.choose (fun (label, id) -> id |> Option.map (fun i -> label, i))
        |> Map.ofArray

/// Expected list of the files of a feature directory (FR-014). `spec.md` is required; `tasks.md` only once it exists.
/// Each id comes with the text of its item, for the per-id hashes (FR-016).
let itemsOf (featureDir: string) : Result<(Expected * string) list, string> =
    let spec = Path.Combine(featureDir, "spec.md")
    if not (File.Exists spec) then
        Error $"no spec.md in {featureDir}"
    else
        let tasks = Path.Combine(featureDir, "tasks.md")
        let t = if File.Exists tasks then taskItems (File.ReadAllText tasks) else []
        Ok(specItems (File.ReadAllText spec) @ t)

let expectedOf (featureDir: string) : Result<Expected list, string> =
    itemsOf featureDir |> Result.map (List.map fst)

/// Memory entries the dossier must cover (spec 017 T004): accepted `decision`, `preference` and `open_question` entries that
/// no accepted entry supersedes, with scope `project`, or scope `feature` and `scope_ref` equal to the feature directory
/// name. Session-scope entries never count. Entries are read through `Memory.loadAll`; no memory directory gives none.
let memoryExpected (root: string) (featureName: string) : Expected list =
    let entries, _ = Memory.loadAll root
    let superseded = Memory.supersededBy entries
    entries
    |> List.filter (fun e ->
        List.contains (Memory.field "type" e) [ "decision"; "preference"; "open_question" ]
        && Memory.field "state" e = "accepted"
        && not (superseded.ContainsKey(Memory.id e))
        && (match Memory.field "scope" e with
            | "project" -> true
            | "feature" -> Memory.field "scope_ref" e = featureName
            | _ -> false))
    |> List.map (fun e -> { Id = Memory.id e; Kind = MemoryEntry })

/// A `tasks.md` rendered from `br` without what changes when an issue is claimed or closed: checkboxes, `[P]` and the list
/// of the tasks that may start now. A file written by hand as it is.
let private withoutTaskStates (tasks: string) : string =
    if not (isRendered tasks) then
        tasks
    else
        let mutable inParallel = false
        String.Join(
            "\n",
            [ for line in tasks.Split '\n' do
                  if line.StartsWith("## ", StringComparison.Ordinal) then inParallel <- line.TrimEnd() = "## Parallel execution"
                  if not inParallel then yield withoutState line ]
        )

/// Content hash recorded in the dossier: SHA-256 of the file with CRLF read as LF, so Windows and macOS agree. Of a rendered
/// `tasks.md` the state of the issues is left out, so that work on the tasks does not make the dossier stale.
let hashOf (path: string) : string =
    let text = File.ReadAllText(path).Replace("\r\n", "\n") |> fun t -> if Path.GetFileName path = "tasks.md" then withoutTaskStates t else t
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes text)).ToLowerInvariant()

let currentHashes (featureDir: string) : (string * string option) list =
    sourceFiles
    |> List.map (fun f ->
        let p = Path.Combine(featureDir, f)
        f, (if File.Exists p then Some(hashOf p) else None))

/// Short content hash of one item's text (first 8 hex digits of its SHA-256).
let idHash (text: string) : string =
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes text)).ToLowerInvariant().Substring(0, 8)

/// Per-id hashes of the current files, per file: the ids of `spec.md` and `tasks.md` with the hash of the text of each.
/// `plan.md` stays file-level.
let currentIdHashes (featureDir: string) : (string * (string * string) list) list =
    match itemsOf featureDir with
    | Error _ -> []
    | Ok items ->
        [ "spec.md", items |> List.filter (fun (e, _) -> e.Kind <> Task) |> List.map (fun (e, t) -> e.Id, idHash t)
          "tasks.md", items |> List.filter (fun (e, _) -> e.Kind = Task) |> List.map (fun (e, t) -> e.Id, idHash t) ]

let private itemRe (id: string) =
    Regex($@"^\s*[-*]\s+\**{Regex.Escape id}\**\s*[:—–-]\s*(.*)$", RegexOptions.Compiled)

/// How the dossier treats one id. A line `- <id>: unknown` (optionally followed by `: reason` or ` - reason`) lists it as
/// unknown; any other non-empty text after the id covers it; an empty line, a text that is only the id again, or no line leaves
/// it missing (a memory entry is machine-local, so its line must say what it means, not only name it).
let coverageOf (dossierLines: string[]) (id: string) : Coverage =
    let re = itemRe id
    let texts = dossierLines |> Array.choose (fun l -> let m = re.Match l in if m.Success then Some(m.Groups[1].Value.Trim()) else None)
    let isUnknown (t: string) = Regex.IsMatch(t, @"^unknown\b", RegexOptions.IgnoreCase)
    let justTheId (t: string) = String.Equals(t.Trim('*', '`', ' '), id, StringComparison.OrdinalIgnoreCase)
    let nonEmpty = texts |> Array.filter (fun t -> t <> "" && not (justTheId t))
    if nonEmpty.Length = 0 then Missing
    elif nonEmpty |> Array.exists (isUnknown >> not) then Covered
    else Unknown

let private sourcesHeader = "## Sources"
let private hashLineRe = Regex(@"^\s*[-*]\s+(spec\.md|plan\.md|tasks\.md)\s*:\s*sha256:([0-9a-fA-F]+)\s*$", RegexOptions.Compiled)
let private idHashLineRe = Regex(@"^\s+[-*]\s+([A-Za-z0-9][A-Za-z0-9.-]*)\s*:\s*([0-9a-fA-F]{8})\s*$", RegexOptions.Compiled)

/// Hashes the dossier records, from its `## Sources` section only: per file, and per id under the file's line.
let recordedAll (dossierLines: string[]) : Map<string, string> * Map<string, Map<string, string>> =
    let mutable inSources = false
    let mutable current: string option = None
    let mutable files = Map.empty
    let mutable ids: Map<string, Map<string, string>> = Map.empty
    for l in dossierLines do
        if l.StartsWith "## " then
            inSources <- l.TrimEnd() = sourcesHeader
            current <- None
        elif inSources then
            let m = hashLineRe.Match l
            if m.Success then
                files <- files.Add(m.Groups[1].Value, m.Groups[2].Value.ToLowerInvariant())
                current <- Some m.Groups[1].Value
            else
                let im = idHashLineRe.Match l
                match current with
                | Some f when im.Success ->
                    let prev = ids.TryFind f |> Option.defaultValue Map.empty
                    ids <- ids.Add(f, prev.Add(im.Groups[1].Value, im.Groups[2].Value.ToLowerInvariant()))
                | _ -> ()
    files, ids

let recordedHashes (dossierLines: string[]) : Map<string, string> = fst (recordedAll dossierLines)

/// Files whose current content differs from the recorded hash (FR-016). A file with no recorded hash that now exists
/// (tasks.md written after the dossier), a recorded file that is gone, and a dossier with no hash for spec.md all count.
let changedSources (recorded: Map<string, string>) (current: (string * string option) list) : (string * string) list =
    [ for f, cur in current do
        match recorded.TryFind f, cur with
        | Some r, Some c when r <> c -> yield f, "content changed"
        | Some _, None -> yield f, "file removed"
        | None, Some _ -> yield f, (if recorded.IsEmpty then "no hash recorded in the dossier" else "not recorded in the dossier")
        | _ -> () ]

/// Which ids of one file changed since the dossier recorded them.
type IdChanges = { Changed: string list; New: string list; Removed: string list }

/// Compare recorded and current per-id hashes. `None` when the dossier recorded no ids for the file (a dossier written before
/// per-id hashes): the report then stays at file level.
let idChanges (recorded: Map<string, string>) (current: (string * string) list) : IdChanges option =
    if recorded.IsEmpty then
        None
    else
        let cur = Map.ofList current
        Some
            { Changed = [ for id, h in current do match recorded.TryFind id with Some r when r <> h -> yield id | _ -> () ]
              New = [ for id, _ in current do if not (recorded.ContainsKey id) then yield id ]
              Removed = [ for KeyValue(id, _) in recorded do if not (cur.ContainsKey id) then yield id ] |> List.sort }

/// A stale source: the file, why, and, when the dossier recorded per-id hashes, which ids changed, are new or were removed.
type StaleSource = { File: string; Why: string; Ids: IdChanges option }

/// The level-2 sections of a dossier, in order: heading text (trimmed) and the lines below it up to the next level-2 heading.
let sections (dossierLines: string[]) : (string * string[]) list =
    let result = ResizeArray<string * ResizeArray<string>>()
    for l in dossierLines do
        if l.StartsWith "## " then result.Add((l.Substring(3).Trim(), ResizeArray<string>()))
        elif result.Count > 0 then (snd result[result.Count - 1]).Add l
    [ for n, b in result -> n, b.ToArray() ]

/// Sections the dossier must have, non-empty (FR-013); the others may be empty.
let requiredSections = [ "Request"; "Goal and scope"; "Coverage" ]

/// Required sections that are missing or have no non-blank line.
let sectionProblems (dossierLines: string[]) : string list =
    let secs = sections dossierLines
    requiredSections
    |> List.filter (fun r ->
        not (
            secs
            |> List.exists (fun (n, body) ->
                String.Equals(n, r, StringComparison.OrdinalIgnoreCase) && body |> Array.exists (fun l -> l.Trim() <> ""))
        ))

/// Dossier lines outside `## Sources`, which hold hashes and not coverage.
let private withoutSources (lines: string[]) : string[] =
    let mutable inSources = false
    [| for l in lines do
           if l.StartsWith "## " then inSources <- l.TrimEnd() = sourcesHeader
           if not inSources then yield l |]

/// Line budget of the dossier (FR-024): the lines of the file outside `## Sources`.
let dossierLineCount (dossierLines: string[]) : int =
    let body = withoutSources dossierLines
    if body.Length > 0 && body[body.Length - 1] = "" then body.Length - 1 else body.Length

/// The limit used when no lane budget can be resolved.
let defaultDossierLines = 200

/// `dossier` line limit from the lane packages installed under `.specify/workflows` of the project: the value the lanes that
/// declare it agree on. None declared, or lanes that disagree, give `defaultDossierLines`.
let dossierLimit (project: string) : int =
    let dir = Path.Combine(project, ".specify", "workflows")
    let limits =
        if not (Directory.Exists dir) then
            []
        else
            [ for d in Directory.GetDirectories dir do
                  let errors = ResizeArray<string>()
                  match Lanes.parsePackage Lanes.Project project d errors with
                  | Some lane ->
                      match lane.Budgets |> Option.bind (fun b -> b.ArtifactLines |> List.tryFind (fun (k, _) -> k = "dossier")) with
                      | Some(_, n) -> yield n
                      | None -> ()
                  | None -> () ]
            |> List.distinct
    match limits with
    | [ n ] -> n
    | _ -> defaultDossierLines

type Result' =
    { Expected: Expected list
      Memory: Expected list
      Missing: string list
      Unknowns: string list
      Stale: StaleSource list
      SectionProblems: string list
      Lines: int
      LineLimit: int
      DossierFound: bool }

/// `root` is the project root the memory entries and lane packages are read from; the feature name for `feature`-scope
/// entries is the name of the feature directory.
let evaluateIn (root: string) (featureDir: string) : Result<Result', string> =
    match expectedOf featureDir with
    | Error e -> Error e
    | Ok expected ->
        let memory = memoryExpected root (Path.GetFileName(featureDir.TrimEnd('/', '\\')))
        let all = expected @ memory
        let dossier = Path.Combine(featureDir, "dossier.md")
        let limit = dossierLimit root
        if not (File.Exists dossier) then
            Ok
                { Expected = expected
                  Memory = memory
                  Missing = all |> List.map (fun e -> e.Id)
                  Unknowns = []
                  Stale = []
                  SectionProblems = []
                  Lines = 0
                  LineLimit = limit
                  DossierFound = false }
        else
            let lines = File.ReadAllText(dossier).Replace("\r\n", "\n").Split('\n')
            let body = withoutSources lines
            let trackerId = trackerIds featureDir
            let cov =
                all
                |> List.map (fun e ->
                    match coverageOf body e.Id, (if e.Kind = Task then trackerId.TryFind e.Id else None) with
                    | Missing, Some id -> e.Id, coverageOf body id
                    | c, _ -> e.Id, c)
            let files, ids = recordedAll lines
            let curIds = currentIdHashes featureDir |> Map.ofList
            let stale =
                changedSources files (currentHashes featureDir)
                |> List.map (fun (f, why) ->
                    let detail =
                        match why, curIds.TryFind f with
                        | "content changed", Some cur -> idChanges (ids.TryFind f |> Option.defaultValue Map.empty) cur
                        | _ -> None
                    { File = f; Why = why; Ids = detail })
            Ok
                { Expected = expected
                  Memory = memory
                  Missing = cov |> List.filter (fun (_, c) -> c = Missing) |> List.map fst
                  Unknowns = cov |> List.filter (fun (_, c) -> c = Unknown) |> List.map fst
                  Stale = stale
                  SectionProblems = sectionProblems lines
                  Lines = dossierLineCount lines
                  LineLimit = limit
                  DossierFound = true }

let evaluate (featureDir: string) : Result<Result', string> = evaluateIn featureDir featureDir

/// The `## Sources` section for the current hashes (files that do not exist are not listed). Under the line of `spec.md` and
/// `tasks.md`, one indented line per expected id with the short hash of its text; `plan.md` has a file-level hash only.
let sourcesSection (hashes: (string * string option) list) (idHashes: (string * (string * string) list) list) : string list =
    [ yield sourcesHeader
      yield ""
      for f, h in hashes do
          match h with
          | Some h ->
              yield $"- {f}: sha256:{h}"
              for id, ih in idHashes |> List.filter (fun (n, _) -> n = f) |> List.collect snd do
                  yield $"  - {id}: {ih}"
          | None -> ()
      yield "" ]

/// Replace (or append) the `## Sources` section, leaving the rest of the dossier byte for byte as it was.
let withSources
    (dossierText: string)
    (hashes: (string * string option) list)
    (idHashes: (string * (string * string) list) list)
    : string =
    let lines = dossierText.Replace("\r\n", "\n").Split('\n') |> List.ofArray
    let idx = lines |> List.tryFindIndex (fun l -> l.TrimEnd() = sourcesHeader)
    let section = sourcesSection hashes idHashes
    let result =
        match idx with
        | Some i ->
            let after = lines |> List.skip (i + 1) |> List.tryFindIndex (fun l -> l.StartsWith "## ")
            let tail = match after with Some a -> lines |> List.skip (i + 1 + a) | None -> []
            (lines |> List.take i) @ section @ tail
        | None ->
            let body = lines |> List.rev |> List.skipWhile (fun l -> l.Trim() = "") |> List.rev
            body @ [ "" ] @ section
    String.Join("\n", result).TrimEnd('\n') + "\n"

let featureDirOf (target: string) : Result<string, string> =
    let f = Path.Combine(target, ".specify", "feature.json")
    if not (File.Exists f) then
        Error $"no --feature given and {f} does not exist"
    else
        try
            use doc = Text.Json.JsonDocument.Parse(File.ReadAllText f)
            match doc.RootElement.TryGetProperty "feature_directory" with
            | true, v when v.ValueKind = Text.Json.JsonValueKind.String -> Ok(Path.GetFullPath(Path.Combine(target, v.GetString())))
            | _ -> Error $"{f} has no feature_directory"
        with ex -> Error $"{f} does not parse: {ex.Message}"

let private csv (xs: string list) = String.Join(", ", xs)

/// `owner check [--feature DIR] [--target DIR] [--write-hashes]`. Exit 0 accepted, 1 refused or stale, 2 bad arguments.
let runWith (out: TextWriter) (err: TextWriter) (cwd: string) (argv: string list) : int =
    let rec parse (args: string list) (feature: string option) (target: string option) (write: bool) =
        match args with
        | [] -> Ok(feature, target, write)
        | "--write-hashes" :: r -> parse r feature target true
        | "--feature" :: v :: r -> parse r (Some v) target write
        | "--target" :: v :: r -> parse r feature (Some v) write
        | a :: _ -> Error $"unexpected argument '{a}'"
    match parse argv None None false with
    | Error e ->
        err.WriteLine $"owner check: {e} (usage: reins owner check [--feature DIR] [--target DIR] [--write-hashes])"
        2
    | Ok(feature, target, write) ->
        let target = Path.GetFullPath(defaultArg target cwd)
        let dir =
            match feature with
            | Some f -> Ok(Path.GetFullPath(Path.Combine(target, f)))
            | None -> featureDirOf target
        match dir with
        | Error e ->
            err.WriteLine $"owner check: {e}"
            2
        | Ok dir ->
            let dossier = Path.Combine(dir, "dossier.md")
            let recorded =
                if not write then
                    Ok()
                elif not (File.Exists dossier) then
                    Error $"--write-hashes: {dossier} does not exist; write the dossier first"
                elif not (File.Exists(Path.Combine(dir, "spec.md"))) then
                    Error $"--write-hashes: no spec.md in {dir}"
                else
                    PathSafety.SafeFile.WriteAllText(dossier, withSources (File.ReadAllText dossier) (currentHashes dir) (currentIdHashes dir))
                    out.WriteLine "hashes recorded in the ## Sources section of dossier.md"
                    Ok()
            match recorded with
            | Error e ->
                err.WriteLine $"owner check: {e}"
                2
            | Ok() ->
                match evaluateIn target dir with
                | Error e ->
                    err.WriteLine $"owner check: {e}"
                    2
                | Ok r ->
                    let count k = r.Expected |> List.filter (fun e -> e.Kind = k) |> List.length
                    out.WriteLine $"owner check: {dir}"
                    out.WriteLine
                        $"expected: {r.Expected.Length} (requirements {count Requirement}, criteria {count Criterion}, scenarios {count Scenario}, tasks {count Task})"
                    out.WriteLine $"memory entries expected: {r.Memory.Length}"
                    out.WriteLine "notice: prior-work hits are not checked yet (spec 016 increment E is not built)"
                    if not r.DossierFound then out.WriteLine "dossier.md: not found"
                    for sec in r.SectionProblems do
                        out.WriteLine $"section: '{sec}' is missing or empty in dossier.md"
                    if r.DossierFound then
                        if r.Lines > r.LineLimit then
                            out.WriteLine $"budget: dossier.md has {r.Lines} lines (without ## Sources), over the limit of {r.LineLimit} (artifact_lines.dossier); shorten it"
                        else
                            out.WriteLine $"budget: dossier.md {r.Lines} of {r.LineLimit} lines"
                    let unknownIds = if r.Unknowns.IsEmpty then "" else " (" + csv r.Unknowns + ")"
                    out.WriteLine $"unknown: {r.Unknowns.Length}{unknownIds}"
                    for st in r.Stale do
                        let detail =
                            match st.Ids with
                            | Some c ->
                                let part label ids = if List.isEmpty ids then [] else [ $" [{label}: {csv ids}]" ]
                                let parts = part "changed" c.Changed @ part "new" c.New @ part "removed" c.Removed
                                if parts.IsEmpty then " [no expected id changed]" else String.Join("", parts)
                            | None -> ""
                        out.WriteLine $"stale: {st.File} ({st.Why}){detail}; rebuild the dossier for it, then run: reins owner check --write-hashes"
                    if not r.Missing.IsEmpty then out.WriteLine $"missing: {r.Missing.Length} id(s): {csv r.Missing}"
                    match r.Missing, r.SectionProblems, r.Stale with
                    | [], [], [] ->
                        out.WriteLine "result: accepted"
                        0
                    | m, sp, _ ->
                        out.WriteLine(if not m.IsEmpty || not sp.IsEmpty then "result: refused" else "result: stale")
                        1

let runCli (argv: string list) : int =
    match argv with
    | "check" :: rest -> runWith Console.Out Console.Error (Directory.GetCurrentDirectory()) rest
    | _ ->
        eprintfn "usage: reins owner check [--feature DIR] [--target DIR] [--write-hashes]"
        2
