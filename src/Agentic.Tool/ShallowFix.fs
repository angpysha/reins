module Agentic.Tool.ShallowFix

// Spec 014 increment E2, T122 (FR-053, SC-016, plan Validation 3): shallow-fix signals.
//
// A signal is DATA, not code: `core/shallow-signals.yml` (the default), `packs/<pack>/shallow-signals.yml` for every enabled
// pack, and `.agents/shallow-signals.yml` of the project. The same `id` in a later layer replaces the earlier one (project
// over pack over core), so a project can also switch a signal off with `enabled: false`.
//
//   signals:
//     - id: assertion_removed            # stable, [a-z0-9_]+ ; the name a justification cites
//       description: one line for the refusal
//       detect: removed_line | added_line | deleted_file | only_tests_changed
//       scope: any | test | source       # which changed files count (default any)
//       pattern: '<regex>'               # removed_line / added_line; .NET regex, ordinal, 1 s match limit
//
// The signals are computed by the tool from the diff since the card's dispatch baseline. They make a shallow fix visible and
// make it cost a stated reason; they do not prove the fix is deep (FR-056). A heuristic can be wrong in both directions: a
// hit is answered with a justification, never with a weaker guard.

open System
open System.IO
open System.Text.RegularExpressions
open System.Text.Json.Nodes

type Detect =
    | RemovedLine
    | AddedLine
    | DeletedFile
    | OnlyTestsChanged

type Scope =
    | AnyFile
    | TestFile
    | SourceFile

type Signal =
    { Id: string
      Description: string
      Detect: Detect
      Scope: Scope
      Pattern: string
      Enabled: bool }

/// One changed file of a diff: its added and removed lines (without the +/- marker), no context.
type FileChange =
    { Path: string
      Deleted: bool
      Added: string list
      Removed: string list }

type Hit =
    { Signal: string
      Description: string
      /// At most 3 `path: excerpt` lines.
      Where: string list }

// ---------------------------------------------------------------------------
// Test files
// ---------------------------------------------------------------------------

let private testFolder = Regex(@"(?i:(^|/)(tests?|__tests__|spec|specs)/)", RegexOptions.CultureInvariant ||| RegexOptions.Compiled)
let private testDotted = Regex(@"(?i:(^|/)([^/]*[._-])?(tests?|spec)\.[A-Za-z0-9]+$)", RegexOptions.CultureInvariant ||| RegexOptions.Compiled)
let private testCamel = Regex(@"(^|/)[^/]*[a-z0-9](Tests?|Specs?)\.[A-Za-z0-9]+$", RegexOptions.CultureInvariant ||| RegexOptions.Compiled)
let private testPrefix = Regex(@"(?i:(^|/)test_[^/]*$)", RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

/// A path that holds tests: a `test`/`tests`/`__tests__`/`spec` folder, `FooTests.cs`, `foo.test.ts`, `foo_test.go`,
/// `test_foo.py`, `foo.spec.ts`. Matched on the project-relative path.
let isTestPath (path: string) : bool =
    let p = path.Replace('\\', '/')
    testFolder.IsMatch p || testDotted.IsMatch p || testCamel.IsMatch p || testPrefix.IsMatch p

let private inScope (scope: Scope) (path: string) =
    match scope with
    | AnyFile -> true
    | TestFile -> isTestPath path
    | SourceFile -> not (isTestPath path)

// ---------------------------------------------------------------------------
// Reading the data
// ---------------------------------------------------------------------------

let private idPattern = Regex(@"^[a-z0-9_]{1,48}$", RegexOptions.Compiled)

let private parseDetect (s: string) =
    match s.Trim().ToLowerInvariant() with
    | "removed_line" -> Some RemovedLine
    | "added_line" -> Some AddedLine
    | "deleted_file" -> Some DeletedFile
    | "only_tests_changed" -> Some OnlyTestsChanged
    | _ -> None

let private parseScope (s: string) =
    match s.Trim().ToLowerInvariant() with
    | ""
    | "any" -> Some AnyFile
    | "test" -> Some TestFile
    | "source" -> Some SourceFile
    | _ -> None

let private regexOk (pattern: string) =
    pattern.Trim() <> ""
    && (try Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds 1.0) |> ignore; true with _ -> false)

/// Signals of one YAML file, and a problem line per entry that could not be used (the entry is skipped, never guessed).
let loadFile (path: string) : Signal list * string list =
    if not (File.Exists path) then [], []
    elif PathSafety.isSpecialFile path then [], [ $"{Path.GetFileName path} is no regular file" ]
    else
        let name = Path.GetFileName path
        match Lanes.loadYamlRoot path with
        | Error e -> [], [ $"{name}: {e}" ]
        | Ok root ->
            match Lanes.trySequence root "signals" with
            | None -> [], []
            | Some seq ->
                let problems = ResizeArray<string>()
                let signals =
                    [ for n in seq.Children do
                          match n with
                          | :? YamlDotNet.RepresentationModel.YamlMappingNode as m ->
                              let get k = Lanes.tryScalar m k |> Option.defaultValue ""
                              let id = (get "id").Trim()
                              let detect = parseDetect (get "detect")
                              let scope = parseScope (get "scope")
                              let pattern = get "pattern"
                              let needsPattern = detect = Some RemovedLine || detect = Some AddedLine
                              if not (idPattern.IsMatch id) then problems.Add $"{name}: a signal id must match [a-z0-9_]{{1,48}} ('{id}')"
                              elif detect.IsNone then problems.Add $"{name}: signal {id} has no valid detect (removed_line | added_line | deleted_file | only_tests_changed)"
                              elif scope.IsNone then problems.Add $"{name}: signal {id} has an unknown scope"
                              elif needsPattern && not (regexOk pattern) then problems.Add $"{name}: signal {id} has a missing or invalid pattern"
                              else
                                  yield
                                      { Id = id
                                        Description = (match get "description" with "" -> id | d -> d)
                                        Detect = detect.Value
                                        Scope = scope.Value
                                        Pattern = pattern
                                        Enabled = (get "enabled").Trim().ToLowerInvariant() <> "false" }
                          | _ -> () ]
                signals, List.ofSeq problems

/// The signal list of a project: core default, then every enabled pack, then the project's own file; a later layer replaces an
/// earlier signal with the same id. Problems of unusable entries are returned too.
let load (catalog: string) (packs: string list) (project: string) : Signal list * string list =
    let files =
        [ yield Path.Combine(catalog, "core", "shallow-signals.yml")
          for p in packs |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
              yield Path.Combine(catalog, "packs", p, "shallow-signals.yml")
          yield Path.Combine(project, ".agents", "shallow-signals.yml") ]
    let loaded = files |> List.map loadFile
    let order = ResizeArray<string>()
    let mutable byId = Map.empty<string, Signal>
    for s in loaded |> List.collect fst do
        if not (byId.ContainsKey s.Id) then order.Add s.Id
        byId <- Map.add s.Id s byId
    [ for id in order do
          let s = byId[id]
          if s.Enabled then yield s ], loaded |> List.collect snd

// ---------------------------------------------------------------------------
// The diff
// ---------------------------------------------------------------------------

/// Parse `git diff -U0 --no-color` output into changed files. Pure. The path is the new path, or the old one for a deleted
/// file. A binary file has no lines.
let parseDiff (text: string) : FileChange list =
    let lines = text.Replace("\r\n", "\n").Split('\n')
    let result = ResizeArray<FileChange>()
    let mutable path = ""
    let mutable oldPath = ""
    let mutable deleted = false
    let mutable added = ResizeArray<string>()
    let mutable removed = ResizeArray<string>()
    let mutable inFile = false
    let mutable inHunk = false
    let flush () =
        if inFile && path <> "" then
            result.Add { Path = path; Deleted = deleted; Added = List.ofSeq added; Removed = List.ofSeq removed }
        path <- ""
        oldPath <- ""
        deleted <- false
        added <- ResizeArray()
        removed <- ResizeArray()
        inFile <- false
        inHunk <- false
    let unprefix (p: string) =
        let p = p.Trim().Trim('"')
        if p.StartsWith("a/", StringComparison.Ordinal) || p.StartsWith("b/", StringComparison.Ordinal) then p.Substring 2 else p
    for l in lines do
        if l.StartsWith("diff --git ", StringComparison.Ordinal) then
            flush ()
            inFile <- true
            // `diff --git a/x b/x`: the b side is the path unless a later header says otherwise.
            let rest = l.Substring 11
            let i = rest.LastIndexOf(" b/", StringComparison.Ordinal)
            if i > 0 then
                path <- unprefix (rest.Substring(i + 1))
                oldPath <- unprefix (rest.Substring(0, i))
        elif inFile && not inHunk && l.StartsWith("deleted file mode", StringComparison.Ordinal) then deleted <- true
        elif inFile && not inHunk && l.StartsWith("+++ ", StringComparison.Ordinal) then
            if l.Trim() = "+++ /dev/null" then
                deleted <- true
                path <- oldPath
        elif inFile && l.StartsWith("@@", StringComparison.Ordinal) then inHunk <- true
        elif inFile && inHunk && l.StartsWith("+", StringComparison.Ordinal) then added.Add(l.Substring 1)
        elif inFile && inHunk && l.StartsWith("-", StringComparison.Ordinal) then removed.Add(l.Substring 1)
    flush ()
    List.ofSeq result

/// A new, untracked file counts as a change that only adds lines (`git diff` does not list it).
let ofNewFile (path: string) (content: string) : FileChange =
    { Path = path; Deleted = false; Added = content.Replace("\r\n", "\n").Split('\n') |> List.ofArray; Removed = [] }

// ---------------------------------------------------------------------------
// The signals
// ---------------------------------------------------------------------------

let private excerpt (s: string) =
    let t = s.Trim()
    if t.Length > 90 then t.Substring(0, 90) + "..." else t

/// The signals a diff shows. Pure. Order: the order of the signal list.
let compute (signals: Signal list) (changes: FileChange list) : Hit list =
    let mk (s: Signal) (where: string list) =
        { Signal = s.Id; Description = s.Description; Where = where |> List.truncate 3 }
    [ for s in signals do
          match s.Detect with
          | DeletedFile ->
              let hits = changes |> List.filter (fun c -> c.Deleted && inScope s.Scope c.Path) |> List.map (fun c -> c.Path)
              if not hits.IsEmpty then yield mk s hits
          | RemovedLine
          | AddedLine ->
              let rx = Regex(s.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds 1.0)
              let pick (c: FileChange) = if s.Detect = RemovedLine then c.Removed else c.Added
              let hits =
                  [ for c in changes do
                        // A deleted file's lines belong to the "deleted_file" signals, not to a removed assertion.
                        if inScope s.Scope c.Path && not (s.Detect = RemovedLine && c.Deleted) then
                            for l in pick c do
                                if (try rx.IsMatch l with :? RegexMatchTimeoutException -> false) then yield $"{c.Path}: {excerpt l}" ]
              if not hits.IsEmpty then yield mk s hits
          | OnlyTestsChanged ->
              let files = changes |> List.map (fun c -> c.Path)
              if not files.IsEmpty && files |> List.forall isTestPath then yield mk s files ]

// ---------------------------------------------------------------------------
// Justifications and refusals
// ---------------------------------------------------------------------------

/// A justification of the handoff: `evidence.justifications[]` = `{signal, reason}`; the reason is a sentence, not a word.
type Justification = { Signal: string; Reason: string }

let minReasonChars = 12

/// The usable justifications of an evidence block (an entry without a signal id or with a too short reason is not one).
let justificationsOf (evidence: JsonObject option) : Justification list =
    match evidence |> Option.bind (fun e -> match e["justifications"] with :? JsonArray as a -> Some a | _ -> None) with
    | None -> []
    | Some arr ->
        [ for n in arr do
              match n with
              | :? JsonObject as o ->
                  let str (k: string) =
                      match o[k] with
                      | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s.Trim() | _ -> "")
                      | _ -> ""
                  let sg, r = str "signal", str "reason"
                  if sg <> "" && r.Length >= minReasonChars then yield { Signal = sg; Reason = r }
              | _ -> () ]

/// Outcome of a handoff against the signals: the refusal reasons (one `shallow_signal:<id>` per unjustified hit), the hits
/// and the justifications that answered one of them (these are recorded with the run).
type Outcome =
    { Reasons: string list
      Hits: Hit list
      Justified: Justification list }

let noOutcome = { Reasons = []; Hits = []; Justified = [] }

let judge (hits: Hit list) (justifications: Justification list) : Outcome =
    let answered (h: Hit) = justifications |> List.tryFind (fun j -> j.Signal = h.Signal)
    { Reasons =
        [ for h in hits do
              if (answered h).IsNone then
                  let where = if h.Where.IsEmpty then "" else " (" + String.Join("; ", h.Where) + ")"
                  yield
                      $"shallow_signal:{h.Signal}: {h.Description}{where}; if it is intended, add evidence.justifications[{{signal: \"{h.Signal}\", reason: \"...\"}}] and say why this is still a fix of the cause" ]
      Hits = hits
      Justified = hits |> List.choose answered }
