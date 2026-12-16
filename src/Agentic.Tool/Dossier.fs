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
let private taskRe = Regex(@"^\s*[-*]\s+(?:\[[ xX]\]\s+)?(T\d+)\b", RegexOptions.Compiled)

/// Requirement (`FR-###`), success criterion (`SC-###`) and acceptance scenario ids of a spec, in file order.
/// A requirement or criterion is a list item that starts with its bold id (`- **FR-001**`); a mention in prose does not count.
/// A scenario is a numbered item under `**Acceptance Scenarios**` inside a `User Story N` section; its id is `AS-<story>.<n>`
/// (story 1, item 2 is `AS-1.2`). A spec without such a list yields no scenario.
let specIds (spec: string) : Expected list =
    let found = ResizeArray<Expected>()
    let seen = Collections.Generic.HashSet<string>()
    let add id kind = if seen.Add id then found.Add { Id = id; Kind = kind }
    let mutable story: string option = None
    let mutable inScenarios = false
    for line in spec.Replace("\r\n", "\n").Split('\n') do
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

/// Task ids (`T###`) of a tasks.md: list items, with or without a checkbox.
let taskIds (tasks: string) : Expected list =
    tasks.Replace("\r\n", "\n").Split('\n')
    |> Array.choose (fun l -> let m = taskRe.Match l in if m.Success then Some m.Groups[1].Value else None)
    |> Array.distinct
    |> Array.map (fun id -> { Id = id; Kind = Task })
    |> List.ofArray

/// Expected list of a feature directory (FR-014). `spec.md` is required; `tasks.md` only once it exists.
let expectedOf (featureDir: string) : Result<Expected list, string> =
    let spec = Path.Combine(featureDir, "spec.md")
    if not (File.Exists spec) then
        Error $"no spec.md in {featureDir}"
    else
        let tasks = Path.Combine(featureDir, "tasks.md")
        let t = if File.Exists tasks then taskIds (File.ReadAllText tasks) else []
        Ok(specIds (File.ReadAllText spec) @ t)

/// Content hash recorded in the dossier: SHA-256 of the file with CRLF read as LF, so Windows and macOS agree.
let hashOf (path: string) : string =
    let text = File.ReadAllText(path).Replace("\r\n", "\n")
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes text)).ToLowerInvariant()

let currentHashes (featureDir: string) : (string * string option) list =
    sourceFiles
    |> List.map (fun f ->
        let p = Path.Combine(featureDir, f)
        f, (if File.Exists p then Some(hashOf p) else None))

let private itemRe (id: string) =
    Regex($@"^\s*[-*]\s+\**{Regex.Escape id}\**\s*[:—–-]\s*(.*)$", RegexOptions.Compiled)

/// How the dossier treats one id. A line `- <id>: unknown` (optionally followed by `: reason` or ` - reason`) lists it as
/// unknown; any other non-empty text after the id covers it; an empty line or no line leaves it missing.
let coverageOf (dossierLines: string[]) (id: string) : Coverage =
    let re = itemRe id
    let texts = dossierLines |> Array.choose (fun l -> let m = re.Match l in if m.Success then Some(m.Groups[1].Value.Trim()) else None)
    let isUnknown (t: string) = Regex.IsMatch(t, @"^unknown\b", RegexOptions.IgnoreCase)
    let nonEmpty = texts |> Array.filter (fun t -> t <> "")
    if nonEmpty.Length = 0 then Missing
    elif nonEmpty |> Array.exists (isUnknown >> not) then Covered
    else Unknown

let private sourcesHeader = "## Sources"
let private hashLineRe = Regex(@"^\s*[-*]\s+(spec\.md|plan\.md|tasks\.md)\s*:\s*sha256:([0-9a-fA-F]+)\s*$", RegexOptions.Compiled)

/// Hashes the dossier records, from its `## Sources` section only.
let recordedHashes (dossierLines: string[]) : Map<string, string> =
    let mutable inSources = false
    let mutable acc = Map.empty
    for l in dossierLines do
        if l.StartsWith "## " then inSources <- l.TrimEnd() = sourcesHeader
        elif inSources then
            let m = hashLineRe.Match l
            if m.Success then acc <- acc.Add(m.Groups[1].Value, m.Groups[2].Value.ToLowerInvariant())
    acc

/// Files whose current content differs from the recorded hash (FR-016). A file with no recorded hash that now exists
/// (tasks.md written after the dossier), a recorded file that is gone, and a dossier with no hash for spec.md all count.
let changedSources (recorded: Map<string, string>) (current: (string * string option) list) : (string * string) list =
    [ for f, cur in current do
        match recorded.TryFind f, cur with
        | Some r, Some c when r <> c -> yield f, "content changed"
        | Some _, None -> yield f, "file removed"
        | None, Some _ -> yield f, (if recorded.IsEmpty then "no hash recorded in the dossier" else "not recorded in the dossier")
        | _ -> () ]

type Result' =
    { Expected: Expected list
      Missing: string list
      Unknowns: string list
      Stale: (string * string) list
      DossierFound: bool }

let evaluate (featureDir: string) : Result<Result', string> =
    match expectedOf featureDir with
    | Error e -> Error e
    | Ok expected ->
        let dossier = Path.Combine(featureDir, "dossier.md")
        if not (File.Exists dossier) then
            Ok { Expected = expected; Missing = expected |> List.map (fun e -> e.Id); Unknowns = []; Stale = []; DossierFound = false }
        else
            let lines = File.ReadAllText(dossier).Replace("\r\n", "\n").Split('\n')
            let cov = expected |> List.map (fun e -> e.Id, coverageOf lines e.Id)
            Ok
                { Expected = expected
                  Missing = cov |> List.filter (fun (_, c) -> c = Missing) |> List.map fst
                  Unknowns = cov |> List.filter (fun (_, c) -> c = Unknown) |> List.map fst
                  Stale = changedSources (recordedHashes lines) (currentHashes featureDir)
                  DossierFound = true }

/// The `## Sources` section for the current hashes (files that do not exist are not listed).
let sourcesSection (hashes: (string * string option) list) : string list =
    [ yield sourcesHeader
      yield ""
      for f, h in hashes do
          match h with
          | Some h -> yield $"- {f}: sha256:{h}"
          | None -> ()
      yield "" ]

/// Replace (or append) the `## Sources` section, leaving the rest of the dossier byte for byte as it was.
let withSources (dossierText: string) (hashes: (string * string option) list) : string =
    let lines = dossierText.Replace("\r\n", "\n").Split('\n') |> List.ofArray
    let idx = lines |> List.tryFindIndex (fun l -> l.TrimEnd() = sourcesHeader)
    let section = sourcesSection hashes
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
        err.WriteLine $"owner check: {e} (usage: agentic-tool owner check [--feature DIR] [--target DIR] [--write-hashes])"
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
                    PathSafety.SafeFile.WriteAllText(dossier, withSources (File.ReadAllText dossier) (currentHashes dir))
                    out.WriteLine "hashes recorded in the ## Sources section of dossier.md"
                    Ok()
            match recorded with
            | Error e ->
                err.WriteLine $"owner check: {e}"
                2
            | Ok() ->
                match evaluate dir with
                | Error e ->
                    err.WriteLine $"owner check: {e}"
                    2
                | Ok r ->
                    let count k = r.Expected |> List.filter (fun e -> e.Kind = k) |> List.length
                    out.WriteLine $"owner check: {dir}"
                    out.WriteLine
                        $"expected: {r.Expected.Length} (requirements {count Requirement}, criteria {count Criterion}, scenarios {count Scenario}, tasks {count Task})"
                    if not r.DossierFound then out.WriteLine "dossier.md: not found"
                    let unknownIds = if r.Unknowns.IsEmpty then "" else " (" + csv r.Unknowns + ")"
                    out.WriteLine $"unknown: {r.Unknowns.Length}{unknownIds}"
                    for f, why in r.Stale do
                        out.WriteLine $"stale: {f} ({why}); rebuild the dossier for it, then run: agentic-tool owner check --write-hashes"
                    if not r.Missing.IsEmpty then out.WriteLine $"missing: {r.Missing.Length} id(s): {csv r.Missing}"
                    match r.Missing, r.Stale with
                    | [], [] ->
                        out.WriteLine "result: accepted"
                        0
                    | m, s ->
                        out.WriteLine(if not m.IsEmpty then "result: refused" else "result: stale")
                        1

let runCli (argv: string list) : int =
    match argv with
    | "check" :: rest -> runWith Console.Out Console.Error (Directory.GetCurrentDirectory()) rest
    | _ ->
        eprintfn "usage: agentic-tool owner check [--feature DIR] [--target DIR] [--write-hashes]"
        2
