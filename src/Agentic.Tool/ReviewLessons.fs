module Agentic.Tool.ReviewLessons

// arv 007 lessons as 016 memory (spec 017 increment D). An approved lesson is a file `.arv/lessons/<id>.md` (arv's
// contract lesson-file.md); `arv --format json lesson list` names them. `import` writes each one as a memory entry
// (origin human, state accepted, source_ref `arv-lesson:<id>`) so recall, the must-verify summary and the reviewer
// package can use it. The pipeline never proposes or approves a lesson: it only reads approved ones.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions

/// An approved lesson read from its file.
type LessonFile =
    { Id: string
      Title: string
      Count: int
      Body: string
      /// Extra header keys (`type`, `scope`, `scope_ref` may be added by hand; arv keeps unknown keys).
      Extra: Map<string, string>
      /// Files named by the occurrence lines, each once, in order.
      Files: string list }

let private lessonIdRx = Regex(@"^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant)

/// The lesson file format of contract lesson-file.md. Error: the file is "damaged" (no `---`, no closing `---`, no title,
/// or a count that is not a decimal integer >= 1).
let parseLessonFile (id: string) (text: string) : Result<LessonFile, string> =
    let lines = text.TrimStart('﻿').Replace("\r\n", "\n").Split('\n') |> Array.toList
    match lines with
    | "---" :: rest ->
        match List.tryFindIndex (fun l -> l = "---") rest with
        | None -> Error "the header is not closed with ---"
        | Some i ->
            let header, afterHeader = List.splitAt i rest
            let after = List.tail afterHeader
            let kv =
                header
                |> List.choose (fun l ->
                    match l.IndexOf ": " with
                    | -1 -> None
                    | c -> Some(l.Substring(0, c).Trim(), l.Substring(c + 2).Trim()))
            let get k = kv |> List.tryFind (fun (a, _) -> a = k) |> Option.map snd
            match get "title", get "count" with
            | None, _
            | Some "", _ -> Error "no title in the header"
            | Some title, countText ->
                match countText with
                | Some c when c <> "" && c |> Seq.forall Char.IsAsciiDigit && int64 c >= 1L ->
                    let occIdx = after |> List.tryFindIndexBack (fun l -> l = "## Occurrences")
                    let bodyLines, occLines =
                        match occIdx with
                        | Some j -> List.take j after, List.skip (j + 1) after
                        | None -> after, []
                    let files =
                        occLines
                        |> List.choose (fun l ->
                            if not (l.StartsWith "- ") then None
                            else
                                let parts = l.Substring(2).Split(' ', 4)
                                if parts.Length < 4 then None
                                else
                                    let tail = parts[3]
                                    match tail.LastIndexOf ':' with
                                    | -1 -> None
                                    | c -> Some(tail.Substring(0, c)))
                        |> List.distinct
                    let known = set [ "title"; "count"; "created"; "updated" ]
                    Ok
                        { Id = id
                          Title = title
                          Count = int (min (int64 Int32.MaxValue) (int64 countText.Value))
                          Body = String.Join("\n", bodyLines).Trim()
                          Extra = kv |> List.filter (fun (k, _) -> not (known.Contains k)) |> Map.ofList
                          Files = files }
                | _ -> Error "count is not a whole number of 1 or more"
    | _ -> Error "the file does not start with ---"

/// Where lesson files live, relative to the worktree root.
let lessonsDir = ".arv/lessons"

let private lessonPath (project: string) (id: string) = Path.Combine(project, ".arv", "lessons", id + ".md")

/// A `file` of `arv lesson list` is read only when it is `.arv/lessons/<id>.md` (a '/' path without `..`).
let private idOfFile (file: string) : string option =
    let f = file.Replace('\\', '/')
    if f.StartsWith(lessonsDir + "/", StringComparison.Ordinal) && f.EndsWith(".md", StringComparison.Ordinal) then
        let name = f.Substring(lessonsDir.Length + 1, f.Length - lessonsDir.Length - 1 - 3)
        if lessonIdRx.IsMatch name && name.Length <= 64 then Some name else None
    else
        None

/// Lessons named by `.arv/lessons/*.md` directly (arv absent or older than 007): (id, file) pairs.
let scanDir (project: string) : (string * string) list =
    let d = Path.Combine(project, ".arv", "lessons")
    if not (Directory.Exists d) then []
    else
        Directory.GetFiles(d, "*.md")
        |> Array.map Path.GetFileNameWithoutExtension
        |> Array.filter (fun n -> lessonIdRx.IsMatch n && n.Length <= 64)
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.map (fun n -> n, $"{lessonsDir}/{n}.md")
        |> List.ofArray

let sourceRefOf (lessonId: string) = $"arv-lesson:{lessonId}"
let private sourceRefPrefix = "arv-lesson:"

/// The memory entry id of a lesson: `arv-<id>`; a lesson id that would make it longer than 64 characters is cut and given
/// a hash of the full id, so two long ids never meet.
let entryIdOf (lessonId: string) : string =
    let full = "arv-" + lessonId
    if full.Length <= 64 then full
    else
        let h = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes lessonId)).Substring(0, 8).ToLowerInvariant()
        full.Substring(0, 55) + "-" + h

type ImportResult =
    | Imported of lessonId: string * entryId: string
    | AlreadyImported of lessonId: string
    | Refused of lessonId: string * reason: string

let private oneLine (s: string) = Regex.Replace(s.Trim(), @"\s+", " ")

/// The entry a lesson becomes. `type` is `decision` unless the file says `type: preference`; `scope` is `project` unless
/// the file says `scope: feature` (then `scope_ref` is needed). arv's format has no such keys, they are hand-added; an
/// unknown value is refused by the memory rules rather than guessed.
let entryOf (now: DateTime) (l: LessonFile) : Memory.Entry =
    let pick k d = Map.tryFind k l.Extra |> Option.filter (fun v -> v <> "") |> Option.defaultValue d
    let fields =
        [ "id", entryIdOf l.Id
          "type", pick "type" "decision"
          "scope", pick "scope" "project"
          "scope_ref", pick "scope_ref" ""
          "state", "accepted"
          "origin", "human"
          "author", "human"
          "date", now.ToString("yyyy-MM-dd")
          "source_ref", sourceRefOf l.Id
          "source_title", oneLine l.Title
          "source_files", String.Join(";", l.Files |> List.map (fun f -> (oneLine f).Replace(';', ',')))
          ]
        |> List.filter (fun (_, v) -> v <> "")
    { Fields = Map.ofList fields; Body = oneLine l.Body }

/// Write one lesson as an entry. Never writes the same lesson twice (same `source_ref`, or an entry with the same id).
/// A lesson that breaks the 016 limits (body 400 characters, two sentences) or the secret check is refused with the
/// reason and nothing is written; it is not shortened.
let importOne (root: string) (now: DateTime) (l: LessonFile) : ImportResult =
    let entries, _ = Memory.loadAll root
    let eid = entryIdOf l.Id
    if Memory.entryExists root eid || entries |> List.exists (fun e -> Memory.field "source_ref" e = sourceRefOf l.Id) then
        AlreadyImported l.Id
    else
        let e = entryOf now l
        if not (List.contains (Memory.field "type" e) [ "decision"; "preference" ]) then
            Refused(l.Id, $"""type '{Memory.field "type" e}' is not decision or preference""")
        elif not (List.contains (Memory.field "scope" e) [ "project"; "feature" ]) then
            Refused(l.Id, $"""scope '{Memory.field "scope" e}' is not project or feature""")
        else
            match Memory.tryWriteEntry root e with
            | Ok() -> Imported(l.Id, eid)
            | Error m -> Refused(l.Id, m)

/// Import every approved lesson. Source: `arv lesson list` when it answers, else the lesson files directly. Returns the
/// per-lesson results and notes (arv unavailable, skipped files).
let importAll (arv: ReviewArv.Arv) (project: string) (now: DateTime) : ImportResult list * string list =
    let root = project
    let fromArv = ReviewArv.lessonsList arv
    let sources, notes =
        match fromArv with
        | Ok(items, skipped) ->
            (items |> List.map (fun i -> i.Id, i.File)),
            (if skipped.IsEmpty then [] else [ "arv could not read: " + String.Join(", ", skipped) ])
        | Error why -> scanDir project, [ $"arv lesson list is not available ({why}); reading {lessonsDir}/ directly" ]
    let results =
        [ for id, file in sources do
            match idOfFile file with
            | None -> yield Refused(id, $"file '{file}' is not {lessonsDir}/<id>.md")
            | Some fid when fid <> id -> yield Refused(id, $"file '{file}' does not belong to lesson '{id}'")
            | Some _ ->
                let p = lessonPath project id
                if not (File.Exists p) then yield Refused(id, $"{file} is missing")
                else
                    match (try Ok(File.ReadAllText p) with e -> Error e.Message) with
                    | Error m -> yield Refused(id, $"cannot read {file}: {m}")
                    | Ok text ->
                        match parseLessonFile id text with
                        | Error m -> yield Refused(id, $"{file} is damaged: {m}")
                        | Ok l -> yield importOne root now l ]
    results, notes

// ---------------------------------------------------------------------------
// Use: the imported entries
// ---------------------------------------------------------------------------

/// Approved lessons that apply now: accepted, not superseded, `arv-lesson:` source, in scope for the feature.
let approved (root: string) (feature: string option) : Memory.Entry list =
    let entries, _ = Memory.loadAll root
    let sup = Memory.supersededBy entries
    entries
    |> List.filter (fun e ->
        (Memory.field "source_ref" e).StartsWith(sourceRefPrefix, StringComparison.Ordinal)
        && Memory.field "state" e = "accepted"
        && not (sup.ContainsKey(Memory.id e))
        && Memory.scopeEligible feature None e)

let titleOf (e: Memory.Entry) : string =
    match Memory.field "source_title" e with
    | "" -> Memory.field "source_ref" e
    | t -> t

/// The lessons whose occurrence lines name this file.
let covering (lessons: Memory.Entry list) (file: string) : Memory.Entry list =
    let f = file.Replace('\\', '/')
    lessons |> List.filter (fun e -> (Memory.field "source_files" e).Split(';') |> Array.exists (fun x -> x = f))

/// The lessons to propose that arv `show` lists, as the human reads them.
let proposalLines (reqs: ReviewArv.LessonRequest list) : string list =
    [ for r in reqs do
        let first = (r.Body.Split('\n') |> Array.tryHead |> Option.defaultValue "").Trim()
        let loc = if r.Lines = "" then r.File else $"{r.File}:{r.Lines}"
        yield $"{r.Thread} {loc}  {first}"
        match r.Note with
        | Some n -> yield $"    rejected before: {(n.Split('\n')[0]).Trim()}"
        | None -> () ]
