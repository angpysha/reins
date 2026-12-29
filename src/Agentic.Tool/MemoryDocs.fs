module Agentic.Tool.MemoryDocs

// Spec 016 increment C (FR-009, FR-013..FR-016): documents as index sources, split by heading.
//
// Q-P7 (decided 2026-12-16): the derived index may hold the TOKENS of a section plus its path, heading and a content hash.
// It never holds the section text; the text shown for a hit is read from the file at recall time.
// This module comes before Memory.fs: it has no dependency on entries, and Memory.fs uses it for the index and `recall`.

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// FR-014. `run_handoff` and `session_handoff` are indexed by `Memory.handoffSections` (T021).
let sources = [ "spec"; "plan"; "tasks"; "glossary"; "adr"; "run_handoff"; "session_handoff"; "entry" ]

/// Order of authority for ties (FR-015): spec, plan, ADR (and the glossary) > tasks > entries > handoffs. Lower is stronger.
let authority (source: string) : int =
    match source with
    | "spec" | "plan" | "adr" | "glossary" -> 0
    | "tasks" -> 1
    | "entry" -> 2
    | _ -> 3

let tokenize (text: string) : string list =
    Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+") |> Array.filter (fun t -> t.Length > 1) |> Array.toList

// ---------------------------------------------------------------------------
// Sections (pure)
// ---------------------------------------------------------------------------

/// A section as it is in the file. `Text` lives in memory only; it is never written to the index.
type Section = { Source: string; Path: string; Heading: string; Hash: string; Text: string }

/// What the index keeps for a section: no text (Q-P7).
type Record = { Source: string; Path: string; Heading: string; Hash: string; Len: int; Tf: Map<string, int> }

let private headingRx = Regex(@"^ {0,3}#{1,6}\s+(.+?)\s*#*\s*$", RegexOptions.CultureInvariant)
let private fenceRx = Regex(@"^ {0,3}(```|~~~)", RegexOptions.CultureInvariant)

let private hashOf (heading: string) (text: string) : string =
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(heading + "\n" + text))).ToLowerInvariant()

/// Splits a Markdown text by heading. Text before the first heading is the section `(top)` when it is not blank. Headings
/// inside code fences do not split. A repeated heading gets ` (2)`, ` (3)` ... so a label identifies one section of a file.
let splitSections (text: string) : (string * string) list =
    let lines = text.Replace("\r\n", "\n").Split('\n')
    let result = ResizeArray<string * ResizeArray<string>>()
    let mutable fenced = false
    let mutable current: (string * ResizeArray<string>) option = None
    let top = ResizeArray<string>()
    let flush () =
        match current with
        | Some c -> result.Add c
        | None -> ()
    for line in lines do
        if fenceRx.IsMatch line then fenced <- not fenced
        let m = if fenced then Match.Empty else headingRx.Match line
        if m.Success then
            flush ()
            current <- Some(m.Groups.[1].Value.Trim(), ResizeArray<string>())
        else
            match current with
            | Some(_, body) -> body.Add line
            | None -> top.Add line
    flush ()
    let all =
        [ if top |> Seq.exists (fun l -> l.Trim() <> "") then yield ("(top)", String.Join("\n", top).Trim())
          for (h, b) in result -> (h, String.Join("\n", b).Trim()) ]
    let seen = Collections.Generic.Dictionary<string, int>()
    all
    |> List.map (fun (h, b) ->
        let n = (match seen.TryGetValue h with | true, k -> k | _ -> 0) + 1
        seen[h] <- n
        (if n = 1 then h else $"{h} ({n})"), b)

/// Project files that are documents, as (source, relative path with `/`). The glossary is the root `GLOSSARY.md`
/// (the format of the domain-modeling skill); a project without one has no glossary source and nothing is said about it.
let discover (root: string) : (string * string) list =
    let files (dir: string) (pattern: string) =
        if Directory.Exists dir then Directory.GetFiles(dir, pattern) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Array.toList else []
    let rel (p: string) = Path.GetRelativePath(root, p).Replace('\\', '/')
    [ let specs = Path.Combine(root, "specs")
      if Directory.Exists specs then
          for d in Directory.GetDirectories specs |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
              for (name, src) in [ "spec.md", "spec"; "plan.md", "plan"; "tasks.md", "tasks" ] do
                  let p = Path.Combine(d, name)
                  if File.Exists p then yield (src, rel p)
      let g = Path.Combine(root, "GLOSSARY.md")
      if File.Exists g then yield ("glossary", "GLOSSARY.md")
      for f in files (Path.Combine(root, "docs", "adr")) "*.md" -> ("adr", rel f) ]

let private readSafe (p: string) = try Some(File.ReadAllText p) with _ -> None

/// Every section of every document of the project, in a fixed order.
let scan (root: string) : Section list =
    [ for (src, path) in discover root do
          match readSafe (Path.Combine(root, path)) with
          | None -> ()
          | Some text ->
              for (h, b) in splitSections text -> { Source = src; Path = path; Heading = h; Hash = hashOf h b; Text = b } ]

/// Heading of the one record a handoff file has (T021): a handoff is one unit, not split by heading.
let handoffHeading = "(handoff)"

let private jsonStrings (n: JsonNode | null) : string list =
    let rec go (key: string) (n: JsonNode | null) : string list =
        match n with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s when key <> "accepted" -> [ s ]
            | _ -> []
        | :? JsonArray as a -> a |> Seq.toList |> List.collect (go key)
        | :? JsonObject as o -> o |> Seq.toList |> List.collect (fun kv -> go kv.Key kv.Value)
        | _ -> []
    go "" n

/// T021: a handoff file as one section. Its tokens come from the string values of the JSON (not the key names); the hash
/// is of the whole file, so a changed file is re-indexed under the same path and never indexed twice. Text that is not
/// JSON is not a handoff: None.
let handoffSection (source: string) (path: string) (rawText: string) : Section option =
    try
        match JsonNode.Parse rawText with
        | :? JsonObject as o ->
            Some { Source = source; Path = path; Heading = handoffHeading; Hash = hashOf handoffHeading rawText; Text = String.Join("\n", jsonStrings o) }
        | _ -> None
    with _ -> None

/// The text of one section, read from the file now (the index holds none of it).
let sectionText (root: string) (path: string) (heading: string) : string option =
    match readSafe (Path.Combine(root, path)) with
    | None -> None
    | Some text when heading = handoffHeading -> Some text
    | Some text -> splitSections text |> List.tryFind (fun (h, _) -> h = heading) |> Option.map snd

let private toRecord (s: Section) : Record =
    let terms = tokenize (s.Heading + " " + s.Text)
    { Source = s.Source; Path = s.Path; Heading = s.Heading; Hash = s.Hash; Len = terms.Length
      Tf = terms |> List.countBy id |> Map.ofList }

/// T022: keeps the stored record of a section whose hash is unchanged and builds a new one for a section that is new or
/// changed. Records of sections that no longer exist are dropped (a renamed heading is a new section and a dropped one).
/// Returns the records in file order, the labels `path#heading` that were re-indexed, and how many records were dropped.
let sync (stored: Record list) (current: Section list) : Record list * string list * int =
    let byKey = stored |> List.map (fun r -> (r.Path, r.Heading), r) |> Map.ofList
    let built =
        current
        |> List.map (fun s ->
            match Map.tryFind (s.Path, s.Heading) byKey with
            | Some r when r.Hash = s.Hash && r.Source = s.Source -> r, None
            | _ -> toRecord s, Some $"{s.Path}#{s.Heading}")
    let live = current |> List.map (fun s -> s.Path, s.Heading) |> Set.ofList
    let dropped = stored |> List.filter (fun r -> not (live.Contains(r.Path, r.Heading))) |> List.length
    built |> List.map fst, built |> List.choose snd, dropped

let toJson (r: Record) : JsonObject =
    let tf = JsonObject()
    for (t, n) in r.Tf |> Map.toList |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)) do
        tf[t] <- JsonValue.Create n
    let o = JsonObject()
    o["source"] <- JsonValue.Create r.Source
    o["path"] <- JsonValue.Create r.Path
    o["heading"] <- JsonValue.Create r.Heading
    o["hash"] <- JsonValue.Create r.Hash
    o["len"] <- JsonValue.Create r.Len
    o["tf"] <- tf
    o

let ofJson (n: JsonNode) : Record =
    { Source = n["source"].GetValue<string>(); Path = n["path"].GetValue<string>(); Heading = n["heading"].GetValue<string>()
      Hash = n["hash"].GetValue<string>(); Len = n["len"].GetValue<int>()
      Tf = n["tf"].AsObject() |> Seq.map (fun kv -> kv.Key, kv.Value.GetValue<int>()) |> Map.ofSeq }

// ---------------------------------------------------------------------------
// `check` (FR-009), git read-only
// ---------------------------------------------------------------------------

let private pathRx = Regex(@"[A-Za-z0-9_.\-]+(?:/[A-Za-z0-9_.\-]+)*\.[A-Za-z0-9]{1,8}", RegexOptions.CultureInvariant)

/// Files an entry cites: path-like words of its body (`src/Foo.fs`, `Foo.fs`), `./` stripped, trailing dots removed.
let citedFiles (body: string) : string list =
    pathRx.Matches body
    |> Seq.map (fun m -> (let v = m.Value.TrimEnd('.') in if v.StartsWith "./" then v.Substring 2 else v))
    |> Seq.distinct
    |> Seq.toList

/// Files (relative to `root`) that differ between `commit` and the working tree, or None when `root` is not in a git
/// repository, git is missing, or the commit is unknown. Only read-only git commands are run.
let changedSince (root: string) (commit: string) : string list option =
    try
        let psi = ProcessStartInfo("git", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
        for a in [ "-C"; root; "diff"; "--name-only"; "--no-renames"; "--relative"; commit; "--" ] do
            psi.ArgumentList.Add a
        GitEnv.cleanGit psi
        psi.Environment["GIT_OPTIONAL_LOCKS"] <- "0"
        psi.Environment["GIT_TERMINAL_PROMPT"] <- "0"
        use p = Process.Start psi
        let out = Piped.text p.StandardOutput
        Piped.text p.StandardError |> ignore
        if not (p.WaitForExit 10000) then
            (try p.Kill() with _ -> ())
            None
        elif p.ExitCode <> 0 then None
        else Piped.within 30_000 out |> Option.map (fun s -> s.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
    with _ -> None

/// The cited files of an entry that changed since its commit. Empty when the entry has no commit, cites nothing, or there is no git.
let checkFiles (root: string) (cache: Collections.Generic.Dictionary<string, string list option>) (commit: string) (body: string) : string list =
    if commit.Trim() = "" then []
    else
        let cited = citedFiles body
        if cited.IsEmpty then []
        else
            let changed =
                match cache.TryGetValue commit with
                | true, c -> c
                | _ ->
                    let c = changedSince root commit
                    cache[commit] <- c
                    c
            match changed with
            | None -> []
            | Some files -> cited |> List.filter (fun c -> List.contains c files)

/// The end of a line of `checkRepoFiles` about a file that could not be checked.
let notChecked = "not checked"

/// What a file holds now, in 16 characters; "none" when it is not there. None when it cannot be read.
let private contentMark (path: string) : string option =
    try
        if File.Exists path then
            use s = File.OpenRead path
            Some((Convert.ToHexString(SHA256.HashData s)).Substring(0, 16).ToLowerInvariant())
        else Some "none"
    with _ -> None

let private citedInRepos (root: string) (body: string) : string list =
    match Repos.listed root with
    | [] -> []
    | listed -> citedFiles body |> List.filter (fun f -> (Repos.repoOf root listed f).IsSome)

/// Spec 021 (FR-015): the field `repo_files` of an entry, `<mark>:<path>` with blanks between them, for each cited file that
/// lies in a listed repo. A cited path holds neither (see `pathRx`). "" when there is none, and without a repo table.
let repoFileMarks (root: string) (body: string) : string =
    String.Join(" ", citedInRepos root body |> List.choose (fun f -> contentMark (Path.Combine(root, f)) |> Option.map (fun m -> $"{m}:{f}")))

/// The cited files of listed repos that hold something else than when the entry was written, by their `repo_files`. Git is not
/// asked: it does not know the files that nobody committed yet. A file without a mark is named as not checked.
let checkRepoFiles (root: string) (marks: string) (body: string) : string list =
    let marks = marks.Split(' ', StringSplitOptions.RemoveEmptyEntries)
    [ for file in citedInRepos root body do
          match marks |> Array.tryFind (fun m -> m.EndsWith(":" + file, StringComparison.Ordinal)), contentMark (Path.Combine(root, file)) with
          | Some was, Some now -> if was <> $"{now}:{file}" then file
          | _ -> $"{file} {notChecked}" ]
