module Agentic.Tool.Memory

// Spec 016, first slice: the entry store (FR-001, FR-008, FR-010, FR-011, FR-034), the derived full-text index (FR-002)
// and `recall` (FR-005). No model, no daemon. Entries are the only source of truth; the index can be deleted at any time.
//
// Entry file `.agents/memory/entries/<id>.md`: a `---` front matter of `key: value` lines (one line each), then the body.
// Index `.agents/memory/index/index.json`: derived; carries a hash of all entry files and is rebuilt when it differs.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions

let types = [ "decision"; "fact"; "dead_end"; "preference"; "open_question" ]
let scopes = [ "project"; "feature"; "session" ]
let states = [ "accepted"; "proposed"; "rejected" ]
let origins = [ "handoff"; "human"; "chat_import" ]
let authors = [ "human"; "agent" ]

/// Keys in the order they are written. Anything else in a hand-edited file is kept after these.
let private knownKeys =
    [ "id"; "type"; "scope"; "scope_ref"; "state"; "origin"; "author"; "date"; "session"; "run"; "commit"
      "chat_host"; "chat_session"; "chat_turn"; "supersedes"; "superseded_by"; "topic"; "conflicts_with" ]

let maxBody = 400
let maxSentences = 2

type Entry = { Fields: Map<string, string>; Body: string }

let field (key: string) (e: Entry) : string = e.Fields |> Map.tryFind key |> Option.defaultValue ""
let id (e: Entry) = field "id" e

/// FR-034 / Q-P5 (decided 2026-12-16): the one place that says where the memory lives. In a linked git worktree it is the
/// MAIN checkout's `.agents/memory/` (found through the worktree's `commondir`, git's common directory), so every worktree
/// of a project shares one memory; in a normal checkout, a submodule or a non-git directory it is `<root>/.agents/memory/`.
let memoryOwner (root: string) : string =
    try
        let dotGit = Path.Combine(root, ".git")
        if not (File.Exists dotGit) then root
        else
            let first = File.ReadAllLines dotGit |> Array.tryHead |> Option.defaultValue ""
            if not (first.StartsWith "gitdir:") then root
            else
                let gitDir = Path.GetFullPath(Path.Combine(root, first.Substring(7).Trim()))
                let cd = Path.Combine(gitDir, "commondir")
                if not (File.Exists cd) then root // a submodule: its git dir is its own
                else
                    let common = Path.GetFullPath(Path.Combine(gitDir, (File.ReadAllText cd).Trim())).TrimEnd(Path.DirectorySeparatorChar)
                    if Path.GetFileName common = ".git" then Path.GetDirectoryName common else root
    with _ -> root

let memoryDir (root: string) = Path.Combine(memoryOwner root, ".agents", "memory")
let entriesDir (root: string) = Path.Combine(memoryDir root, "entries")
let indexDir (root: string) = Path.Combine(memoryDir root, "index")
let indexFile (root: string) = Path.Combine(indexDir root, "index.json")

// ---------------------------------------------------------------------------
// Format (pure)
// ---------------------------------------------------------------------------

let render (e: Entry) : string =
    let sb = StringBuilder()
    sb.Append("---\n") |> ignore
    let extra = e.Fields |> Map.toList |> List.map fst |> List.filter (fun k -> not (List.contains k knownKeys)) |> List.sort
    for k in knownKeys @ extra do
        match Map.tryFind k e.Fields with
        | Some v when v <> "" -> sb.Append(k).Append(": ").Append(v).Append('\n') |> ignore
        | _ -> ()
    sb.Append("---\n").Append(e.Body.Trim()).Append('\n') |> ignore
    sb.ToString()

let parse (text: string) : Result<Entry, string> =
    let lines = text.Replace("\r\n", "\n").Split('\n') |> Array.toList
    match lines with
    | "---" :: rest ->
        match List.tryFindIndex (fun l -> l = "---") rest with
        | None -> Error "front matter is not closed with ---"
        | Some i ->
            let fm, body = List.splitAt i rest
            let fields =
                fm
                |> List.filter (fun l -> l.Trim() <> "")
                |> List.map (fun l ->
                    match l.IndexOf(':') with
                    | -1 -> None
                    | c -> Some(l.Substring(0, c).Trim(), l.Substring(c + 1).Trim()))
            if fields |> List.exists Option.isNone then Error "a front matter line is not 'key: value'"
            else Ok { Fields = fields |> List.choose Operators.id |> Map.ofList; Body = (String.concat "\n" (List.tail body)).Trim() }
    | _ -> Error "file does not start with ---"

let private idRx = Regex(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)

let private oneOf (name: string) (allowed: string list) (v: string) =
    if List.contains v allowed then None
    else Some $"""{name} '{v}' is not valid (use: {String.concat " | " allowed})"""

let private sentenceEnd = Regex(@"[.!?][""')\]]*\s+(?=[\p{Lu}\p{Nd}])", RegexOptions.CultureInvariant)

/// Sentences of a body. A sentence ends at `.`, `!` or `?` followed by whitespace and an uppercase letter or a digit, or at
/// the end of the text; dots in paths, file names, versions and abbreviations (`.agents/memory`, `v1.2`, `e.g. x`) do not count.
let sentenceCount (body: string) : int =
    let t = body.Trim()
    if t = "" then 0 else 1 + sentenceEnd.Matches(t).Count

/// Every rule of the Entry table, except the secret check (separate so its message never carries text).
let validate (e: Entry) : string list =
    let f k = field k e
    [ if not (idRx.IsMatch(f "id")) then Some "id is missing or not [a-z0-9_-]"
      oneOf "type" types (f "type")
      oneOf "scope" scopes (f "scope")
      oneOf "state" states (f "state")
      oneOf "origin" origins (f "origin")
      oneOf "author" authors (f "author")
      (if (f "scope" = "feature" || f "scope" = "session") && f "scope_ref" = "" then
           Some $"""scope {f "scope"} needs --scope-ref (which {f "scope"} it belongs to)"""
       else None)
      (if f "date" = "" then Some "date is missing" else None)
      (if f "origin" = "chat_import" && (f "chat_host" = "" || f "chat_session" = "" || f "chat_turn" = "") then
           Some "origin chat_import needs --chat-host, --chat-session and --chat-turn"
       else None)
      (if f "supersedes" <> "" && f "supersedes" = f "id" then Some "an entry cannot supersede itself" else None)
      (if e.Body.Trim() = "" then Some "body is empty"
       elif e.Body.Trim().Length > maxBody then Some $"body is longer than {maxBody} characters (keep it to one or two sentences)"
       elif sentenceCount e.Body > maxSentences then Some $"body has {sentenceCount e.Body} sentences (keep it to one or two)"
       else None)
      (if e.Fields |> Map.exists (fun _ v -> v.Contains '\n' || v.Contains '\r') then Some "a field value has a line break" else None) ]
    |> List.choose (function Some m -> Some m | None -> None)

/// FR-011: built-in secret rules over every field and the body. Returns "rule on line N" texts, never matched text.
let secretHits (e: Entry) : string =
    let text = (e.Fields |> Map.toList |> List.map (fun (k, v) -> $"{k}: {v}") |> String.concat "\n") + "\n" + e.Body
    Secrets.scan text |> Secrets.describeHits

// ---------------------------------------------------------------------------
// Store
// ---------------------------------------------------------------------------

/// Every write of the memory: from a linked worktree it goes into the main folder, and there only into the memory folder.
let inStore (root: string) (f: unit -> 'a) : 'a = PathSafety.withFolder (Repos.ownerOf root) (memoryDir root) f

let private ensureDirs (root: string) =
    let m = memoryDir root
    if not (Directory.Exists m) then
        PathSafety.createDir m
        // FR-034: the directory ignores itself, so no project-level file changes.
        PathSafety.writeAllText (Path.Combine(m, ".gitignore")) "# Written by reins: memory stays on this machine (spec 016 FR-034).\n*\n"
    PathSafety.createDir (entriesDir root)

let private entryPath (root: string) (id: string) = Path.Combine(entriesDir root, id + ".md")

/// Entries in id order, plus the files that could not be read as entries (name, reason).
let loadAll (root: string) : Entry list * (string * string) list =
    let dir = entriesDir root
    if not (Directory.Exists dir) then [], []
    else
        let results =
            Directory.GetFiles(dir, "*.md")
            |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> Array.map (fun f ->
                let name = Path.GetFileName f
                match parse (File.ReadAllText f) with
                | Error m -> Error(name, m)
                | Ok e ->
                    match validate e with
                    | [] when id e + ".md" = name -> Ok e
                    | [] -> Error(name, "id does not match the file name")
                    | m :: _ -> Error(name, m))
            |> Array.toList
        (results |> List.choose (function Ok e -> Some e | _ -> None) |> List.sortWith (fun a b -> String.CompareOrdinal(id a, id b))),
        (results |> List.choose (function Error x -> Some x | _ -> None))

/// id -> id of the (smallest-id) accepted entry that supersedes it. Derived, so deleting or rejecting the newer entry
/// brings the older one back.
let supersededBy (entries: Entry list) : Map<string, string> =
    entries
    |> List.filter (fun e -> field "state" e = "accepted" && field "supersedes" e <> "")
    |> List.fold (fun (m: Map<string, string>) e -> if m.ContainsKey(field "supersedes" e) then m else m.Add(field "supersedes" e, id e)) Map.empty

/// Keeps the `superseded_by` mark in each entry file equal to the derived value (FR-008: the old entry stays, marked).
let private syncMarks (root: string) =
    let entries, _ = loadAll root
    let sup = supersededBy entries
    for e in entries do
        let want = Map.tryFind (id e) sup |> Option.defaultValue ""
        if field "superseded_by" e <> want then
            let fields = if want = "" then Map.remove "superseded_by" e.Fields else Map.add "superseded_by" want e.Fields
            inStore root (fun () -> PathSafety.writeAllText (entryPath root (id e)) (render { e with Fields = fields }))

let private writeEntry (root: string) (e: Entry) =
    inStore root (fun () ->
        ensureDirs root
        PathSafety.writeAllText (entryPath root (id e)) (render e))
    syncMarks root

// ---------------------------------------------------------------------------
// Index (derived)
// ---------------------------------------------------------------------------

let tokenize (text: string) : string list = MemoryDocs.tokenize text

let private fingerprint (root: string) : string =
    let dir = entriesDir root
    let files = if Directory.Exists dir then Directory.GetFiles(dir, "*.md") |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) else [||]
    use sha = SHA256.Create()
    for f in files do
        let b = Encoding.UTF8.GetBytes(Path.GetFileName f + "\n")
        sha.TransformBlock(b, 0, b.Length, null, 0) |> ignore
        let c = File.ReadAllBytes f
        sha.TransformBlock(c, 0, c.Length, null, 0) |> ignore
    sha.TransformFinalBlock([||], 0, 0) |> ignore
    Convert.ToHexString sha.Hash

let private sectionsNode (recs: MemoryDocs.Record list) : JsonArray =
    JsonArray(recs |> List.map (fun r -> MemoryDocs.toJson r :> JsonNode) |> List.toArray)

/// The document-section records already in the index file (none when it is missing or unreadable).
let private readStoredSections (root: string) : MemoryDocs.Record list =
    try
        let n = JsonNode.Parse(File.ReadAllText(indexFile root)).AsObject()
        let s = n["sections"]
        if isNull s then [] else s.AsArray() |> Seq.map MemoryDocs.ofJson |> Seq.toList
    with _ -> []

// ---------------------------------------------------------------------------
// Handoffs as index sources (T021): found on disk, so a rebuild gives the same records
// ---------------------------------------------------------------------------

/// Where a session handoff file is by convention: `_code_agent/<session>/session-handoff.json`. `checkpoint` and `memory add
/// --session-handoff` use it; a file elsewhere is captured as entries but is not indexed (a rebuild could not find it).
let sessionHandoffPath (session: string) : string = $"_code_agent/{session}/session-handoff.json"

let private strOf (n: JsonNode | null) : string =
    match n with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s | _ -> "")
    | _ -> ""

/// A session handoff file is indexed only when `memory add --session-handoff` would accept it: every item passes the Entry
/// table rules and the secret scan. A refused file is never indexed (its tokens would carry what was refused).
let private sessionHandoffOk (text: string) : bool =
    try
        let items =
            match JsonNode.Parse text with
            | :? JsonArray as a -> Some a
            | :? JsonObject as o -> (match o["memory"] with :? JsonArray as a -> Some a | _ -> None)
            | _ -> None
        match items with
        | None -> false
        | Some a ->
            a
            |> Seq.forall (fun n ->
                match n with
                | :? JsonObject as o ->
                    let f (k: string) = (strOf o[k]).Trim()
                    let e =
                        { Fields =
                            [ "id", "x"; "type", f "type"; "scope", f "scope"; "scope_ref", f "scope_ref"; "state", "accepted"; "origin", "handoff"
                              "author", "agent"; "date", "2000-01-01" ]
                            |> List.filter (fun (_, v) -> v <> "") |> Map.ofList
                          Body = f "body" }
                    validate e = [] && secretHits e = ""
                | _ -> false)
    with _ -> false

/// Handoff files of the project as index sections: an accepted run handoff (`_code_agent/*/runs/*/handoff.json` with
/// `accepted: true`, which only `step done` stamps; a refused one is moved to `handoff.rejected.N.json`) and a valid session
/// handoff. A file with a secret in it is skipped. The index holds tokens, the path and a hash; the text stays in the file.
let handoffSections (root: string) : MemoryDocs.Section list =
    let ordinal (xs: string[]) = xs |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Array.toList
    let base' = Path.Combine(root, "_code_agent")
    let rel (p: string) = Path.GetRelativePath(root, p).Replace('\\', '/')
    let read (p: string) = try Some(File.ReadAllText p) with _ -> None
    let clean (t: string) = (Secrets.scan t |> Secrets.describeHits) = ""
    if not (Directory.Exists base') then []
    else
        [ for sdir in ordinal (Directory.GetDirectories base') do
              let sh = Path.Combine(sdir, "session-handoff.json")
              if File.Exists sh && not (PathSafety.isLink sh) then
                  match read sh with
                  | Some t when clean t && sessionHandoffOk t ->
                      match MemoryDocs.handoffSection "session_handoff" (rel sh) t with
                      | Some s -> yield s
                      | None -> ()
                  | _ -> ()
              let runs = Path.Combine(sdir, "runs")
              if Directory.Exists runs then
                  for rdir in ordinal (Directory.GetDirectories runs) do
                      let h = Path.Combine(rdir, "handoff.json")
                      if File.Exists h && not (PathSafety.isLink h) then
                          match read h with
                          | Some t when clean t ->
                              let accepted =
                                  try
                                      match JsonNode.Parse t with
                                      | :? JsonObject as o ->
                                          match o["accepted"] with
                                          | :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false)
                                          | _ -> false
                                      | _ -> false
                                  with _ -> false
                              if accepted then
                                  match MemoryDocs.handoffSection "run_handoff" (rel h) t with
                                  | Some s -> yield s
                                  | None -> ()
                          | _ -> () ]

/// Every section the index holds besides entries: documents and handoffs.
let private scanAll (root: string) : MemoryDocs.Section list = MemoryDocs.scan root @ handoffSections root

/// What a rebuild did: entries indexed, entry files skipped, document sections in the index, the sections that were
/// (re-)indexed because they are new or their hash changed (`path#heading`), and stored sections that were dropped.
type ReindexResult = { Entries: int; Skipped: int; Sections: int; Reindexed: string list; Dropped: int }

/// Rebuilds the index from the entry files and the project's documents. A document section whose hash is unchanged keeps its
/// record (T022). The index holds the tokens of a section, never its text (Q-P7).
let reindexAll (root: string) : ReindexResult =
    let stored = readStoredSections root
    let entries, bad = loadAll root
    let sup = supersededBy entries
    let docs = JsonArray()
    for e in entries do
        let fields = JsonObject()
        for kv in e.Fields do
            fields[kv.Key] <- JsonValue.Create kv.Value
        if sup.ContainsKey(id e) then fields["superseded_by"] <- JsonValue.Create sup[id e]
        let tf = JsonObject()
        let terms = tokenize (e.Body + " " + field "type" e + " " + field "scope_ref" e)
        for (t, n) in terms |> List.countBy Operators.id |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b)) do
            tf[t] <- JsonValue.Create n
        let d = JsonObject()
        d["fields"] <- fields
        d["body"] <- JsonValue.Create e.Body
        d["len"] <- JsonValue.Create terms.Length
        d["tf"] <- tf
        docs.Add d
    let recs, reindexed, dropped = MemoryDocs.sync stored (scanAll root)
    let root' = JsonObject()
    root'["fingerprint"] <- JsonValue.Create(fingerprint root)
    root'["docs"] <- docs
    root'["sections"] <- sectionsNode recs
    inStore root (fun () ->
        ensureDirs root
        PathSafety.createDir (indexDir root)
        PathSafety.writeAllText (indexFile root) (root'.ToJsonString()))
    { Entries = entries.Length; Skipped = bad.Length; Sections = recs.Length; Reindexed = reindexed; Dropped = dropped }

/// Read-only: `none` (no entry files), `absent` (entries but no index), `fresh` or `stale` (the entry files changed since the
/// index was built), and the number of entries.
let indexStatus (root: string) : string * int =
    let entries, _ = loadAll root
    if entries.IsEmpty then "none", 0
    elif not (File.Exists(indexFile root)) then "absent", entries.Length
    else
        try
            let n = JsonNode.Parse(File.ReadAllText(indexFile root)).AsObject()
            (if n["fingerprint"].GetValue<string>() = fingerprint root then "fresh" else "stale"), entries.Length
        with _ -> "stale", entries.Length

/// Rebuilds the index from the entry files. Returns (entries indexed, files skipped).
let reindex (root: string) : int * int =
    let r = reindexAll root
    r.Entries, r.Skipped

type Doc = { Entry: Entry; SupersededBy: string; Tf: Map<string, int>; Len: int }

/// The index: entry documents and document-section records. Rebuilds first when the index is missing, unreadable or does
/// not match the entry files; otherwise the sections are checked against the files by hash and only changed ones are
/// re-indexed (T022).
let loadIndexAll (root: string) : Doc list * MemoryDocs.Record list =
    let read () =
        try
            let n = JsonNode.Parse(File.ReadAllText(indexFile root)).AsObject()
            if n["fingerprint"].GetValue<string>() <> fingerprint root then None
            else
                let docs =
                    n["docs"].AsArray()
                    |> Seq.map (fun d ->
                        let fields = d["fields"].AsObject() |> Seq.map (fun kv -> kv.Key, kv.Value.GetValue<string>()) |> Map.ofSeq
                        { Entry = { Fields = fields |> Map.remove "superseded_by"; Body = d["body"].GetValue<string>() }
                          SupersededBy = Map.tryFind "superseded_by" fields |> Option.defaultValue ""
                          Tf = d["tf"].AsObject() |> Seq.map (fun kv -> kv.Key, kv.Value.GetValue<int>()) |> Map.ofSeq
                          Len = d["len"].GetValue<int>() })
                    |> Seq.toList
                let stored = readStoredSections root
                let recs, reindexed, dropped = MemoryDocs.sync stored (scanAll root)
                if not reindexed.IsEmpty || dropped > 0 then
                    n["sections"] <- sectionsNode recs
                    inStore root (fun () -> PathSafety.writeAllText (indexFile root) (n.ToJsonString()))
                Some(docs, recs)
        with _ -> None
    match (if File.Exists(indexFile root) then read () else None) with
    | Some r -> r
    | None ->
        reindexAll root |> ignore
        (read ()) |> Option.defaultValue ([], [])

/// The entry documents of the index.
let loadIndex (root: string) : Doc list = fst (loadIndexAll root)

type Hit = { Doc: Doc; Score: float }

/// One result of `recall`: an entry (`Indexed` is Some) or a document section (`Heading` is its heading). `Check` lists the
/// cited files of an entry that changed since its commit (FR-009).
type Found =
    { Source: string
      Path: string
      Heading: string
      Score: float
      Indexed: Doc option
      Check: string list
      /// Q-P8: the higher-authority hits this one explicitly disagrees with (empty when none). The hit stays in the result.
      Conflict: string list }

/// Q-P8 (decided 2026-12-18): two hits disagree only through an explicit link: an entry names the other in `supersedes` or
/// `conflicts_with` (an entry id, a document path, or `path#heading`), or two entries share a `topic` key with different
/// bodies. No model and no guessing. The higher source in the authority order wins; the lower one is the loser. Between two
/// entries (same authority) the older one (date, then id) loses. Returns (loser key, winner key, winner label); a key is
/// `entry:<id>` or `<path>#<heading>`.
let private linkList (v: string) : string list =
    v.Split(',') |> Array.map (fun x -> x.Trim()) |> Array.filter (fun x -> x <> "") |> Array.toList

let linkedConflicts (entries: Entry list) (secs: MemoryDocs.Record list) : (string * string * string) list =
    let key (e: Entry) = $"entry:{id e}"
    let older (a: Entry) (b: Entry) =
        // true when a is older than b
        match String.CompareOrdinal(field "date" a, field "date" b) with
        | 0 -> String.CompareOrdinal(id a, id b) < 0
        | c -> c < 0
    let byId = entries |> List.map (fun e -> id e, e) |> Map.ofList
    let secKey (r: MemoryDocs.Record) = $"{r.Path}#{r.Heading}"
    let pairEntries (a: Entry) (b: Entry) =
        if id a = id b then []
        elif older a b then [ key a, key b, key b ] else [ key b, key a, key a ]
    [ for e in entries do
          for t in linkList (field "supersedes" e) do
              match Map.tryFind t byId with
              | Some o -> yield key o, key e, key e
              | None -> ()
          for t in linkList (field "conflicts_with" e) do
              match Map.tryFind t byId with
              | Some o -> yield! pairEntries e o
              | None ->
                  let hit (r: MemoryDocs.Record) = t = r.Path || t = secKey r
                  for r in secs |> List.filter hit do
                      if MemoryDocs.authority r.Source <= MemoryDocs.authority "entry" then yield key e, secKey r, t
                      else yield secKey r, key e, key e
      for (_, grp) in entries |> List.filter (fun e -> field "topic" e <> "") |> List.groupBy (field "topic") do
          let newest = grp |> List.reduce (fun a b -> if older a b then b else a)
          for o in grp do
              if id o <> id newest && o.Body.Trim() <> newest.Body.Trim() then yield key o, key newest, key newest ]
    |> List.distinct

/// FR-005. BM25-like: sum over query terms of idf * tf/(tf + 1.2 * len/avgLen), over entries and (when `withDocs`) document
/// sections as one corpus. Ties break on authority (spec, plan, ADR > entries > handoffs), then on id or path, so the order
/// is stable. Document sections are always eligible; scope, type and state filters are about entries, so they drop documents.
let private recallCore (withDocs: bool) (scopeOk: Entry -> bool) (root: string) (query: string) (scope: string option) (typ: string option) (all: bool) (limit: int) (srcs: string list option) : Found list =
    let docs, secs0 = loadIndexAll root
    let secs = if withDocs then secs0 else []
    let terms = tokenize query |> List.distinct
    let lens = (docs |> List.map (fun d -> d.Len)) @ (secs |> List.map (fun s -> s.Len))
    let n = float lens.Length
    let avg = if lens.IsEmpty then 1.0 else max 1.0 (lens |> List.averageBy float)
    let tfs = (docs |> List.map (fun d -> d.Tf)) @ (secs |> List.map (fun s -> s.Tf))
    let df t = tfs |> List.sumBy (fun m -> if m.ContainsKey t then 1 else 0) |> float
    let dfs = terms |> List.map (fun t -> t, df t)
    let scoreOf (tfm: Map<string, int>) (len: int) =
        dfs
        |> List.sumBy (fun (t, d) ->
            match Map.tryFind t tfm with
            | None -> 0.0
            | Some tf ->
                let f = float tf
                Math.Log(1.0 + (n - d + 0.5) / (d + 0.5)) * f / (f + 1.2 * float len / avg))
    let wanted s = srcs.IsNone || List.contains s srcs.Value
    let eligible (d: Doc) =
        (all || (field "state" d.Entry = "accepted" && d.SupersededBy = ""))
        && (scope.IsNone || Some(field "scope" d.Entry) = scope)
        && scopeOk d.Entry
        && (typ.IsNone || Some(field "type" d.Entry) = typ)
    let fromEntries =
        if not (wanted "entry") then []
        else
            docs
            |> List.filter eligible
            |> List.map (fun d -> { Source = "entry"; Path = id d.Entry; Heading = ""; Score = Math.Round(scoreOf d.Tf d.Len, 6); Indexed = Some d; Check = []; Conflict = [] })
    let fromDocs =
        if scope.IsSome || typ.IsSome then []
        else
            secs
            |> List.filter (fun s -> wanted s.Source)
            |> List.map (fun s -> { Source = s.Source; Path = s.Path; Heading = s.Heading; Score = Math.Round(scoreOf s.Tf s.Len, 6); Indexed = None; Check = []; Conflict = [] })
    let top =
        fromEntries @ fromDocs
        |> List.filter (fun h -> h.Score > 0.0)
        |> List.sortWith (fun a b ->
            match compare b.Score a.Score with
            | 0 ->
                match compare (MemoryDocs.authority a.Source) (MemoryDocs.authority b.Source) with
                | 0 ->
                    match String.CompareOrdinal(a.Path, b.Path) with
                    | 0 -> String.CompareOrdinal(a.Heading, b.Heading)
                    | c -> c
                | c -> c
            | c -> c)
        |> List.truncate limit
    let cache = Collections.Generic.Dictionary<string, string list option>()
    // Q-P8: explicit links only. Partners are looked up among every live entry and every section, not only the shown hits.
    let live = docs |> List.filter (fun d -> all || (field "state" d.Entry = "accepted" && d.SupersededBy = "")) |> List.map (fun d -> d.Entry)
    let marks = linkedConflicts live secs0 |> List.groupBy (fun (l, _, _) -> l) |> Map.ofList
    let keyOf (h: Found) = if h.Source = "entry" then $"entry:{h.Path}" else $"{h.Path}#{h.Heading}"
    let marked =
        top
        |> List.map (fun h ->
            let h = match h.Indexed with
                    | Some d -> { h with Check = MemoryDocs.checkFiles root cache (field "commit" d.Entry) d.Entry.Body @ MemoryDocs.checkRepoFiles root (field "repo_files" d.Entry) d.Entry.Body |> List.distinct }
                    | None -> h
            match Map.tryFind (keyOf h) marks with
            | Some ws -> { h with Conflict = ws |> List.map (fun (_, _, label) -> label) |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)) }
            | None -> h)
    // A marked hit never ranks above the hit it loses to: move it right after that winner when the winner is shown.
    let order = Collections.Generic.List<Found>(marked)
    for h in marked |> List.filter (fun h -> not h.Conflict.IsEmpty) do
        let winners = marks[keyOf h] |> List.map (fun (_, w, _) -> w)
        let at = order.FindIndex(fun x -> keyOf x = keyOf h)
        let wAt = winners |> List.map (fun w -> order.FindIndex(fun x -> keyOf x = w)) |> List.fold max -1
        if wAt > at then
            order.RemoveAt at
            order.Insert(wAt, h)
    List.ofSeq order

let private recallWith (scopeOk: Entry -> bool) (root: string) (query: string) (scope: string option) (typ: string option) (all: bool) (limit: int) : Hit list =
    recallCore false scopeOk root query scope typ all limit None
    |> List.choose (fun f -> f.Indexed |> Option.map (fun d -> { Doc = d; Score = f.Score }))

/// No scope resolution: every scope is eligible (what `--all-scopes` asks for).
let recall (root: string) (query: string) (scope: string option) (typ: string option) (all: bool) (limit: int) : Hit list =
    recallWith (fun _ -> true) root query scope typ all limit

/// Q-P3 (decided 2026-12-16): `project` entries are always eligible; a `feature` entry only when its `scope_ref` is the
/// current feature (`feature`, else the last segment of `feature_directory` in `<target>/.specify/feature.json`); a
/// `session` entry only when `session` is given and equals its `scope_ref`.
let currentFeature (target: string) (feature: string option) : string option =
    match feature with
    | Some f when f.Trim() <> "" -> Some(f.Trim())
    | _ ->
        try
            let p = Path.Combine(target, ".specify", "feature.json")
            if not (File.Exists p) then None
            else
                let d = (JsonNode.Parse(File.ReadAllText p)).["feature_directory"].GetValue<string>()
                d.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries) |> Array.tryLast
        with _ -> None

let scopeEligible (feature: string option) (session: string option) (e: Entry) : bool =
    match field "scope" e with
    | "feature" -> feature.IsSome && field "scope_ref" e = feature.Value
    | "session" -> session.IsSome && field "scope_ref" e = session.Value
    | _ -> true

/// FR-005 with scope resolution (T011).
let recallResolved (root: string) (feature: string option) (session: string option) (query: string) (scope: string option) (typ: string option) (all: bool) (limit: int) : Hit list =
    recallWith (scopeEligible (currentFeature root feature) session) root query scope typ all limit

/// FR-014/FR-015: recall over entries and documents, optionally limited to some sources. `allScopes` skips scope resolution
/// for entries. Entry hits carry `Check` (FR-009).
let recallSources (root: string) (feature: string option) (session: string option) (allScopes: bool) (srcs: string list option) (query: string) (scope: string option) (typ: string option) (all: bool) (limit: int) : Found list =
    let scopeOk = if allScopes then (fun _ -> true) else scopeEligible (currentFeature root feature) session
    recallCore true scopeOk root query scope typ all limit srcs

// ---------------------------------------------------------------------------
// CLI
// ---------------------------------------------------------------------------

exception private Usage of string

let private newId (now: DateTime) =
    $"m-{now:yyyyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes 3).ToLowerInvariant()}"

/// `--key value` options and positional words. Only the listed keys take a value.
let private parseOpts (valued: string list) (flags: string list) (args: string list) : Map<string, string> * string list =
    let rec go (xs: string list) (m: Map<string, string>) (pos: string list) =
        match xs with
        | [] -> m, List.rev pos
        | k :: v :: t when List.contains k valued -> go t (Map.add k v m) pos
        | [ k ] when List.contains k valued -> raise (Usage $"missing value for {k}")
        | k :: t when List.contains k flags -> go t (Map.add k "true" m) pos
        | k :: _ when k.StartsWith "--" -> raise (Usage $"unknown option: {k}")
        | w :: t -> go t m (w :: pos)
    go args Map.empty []

let private oneLine (s: string) = let s = s.Replace('\n', ' ') in if s.Length > 90 then s.Substring(0, 87) + "..." else s

let private describe (e: Entry) (supBy: string) =
    let scope = if field "scope_ref" e <> "" then $"""{field "scope" e}:{field "scope_ref" e}""" else field "scope" e
    let sup = if supBy <> "" then $" superseded-by={supBy}" else ""
    $"""{id e}  {field "type" e}  {scope}  {field "state" e}{sup}"""

let private provenance (e: Entry) =
    [ "origin", "origin"; "author", "author"; "date", "date"; "session", "session"; "run", "run"; "commit", "commit"
      "chat_host", "chat_host"; "chat_session", "chat_session"; "chat_turn", "chat_turn" ]
    |> List.choose (fun (l, k) -> match field k e with "" -> None | v -> Some $"{l}={v}")
    |> String.concat " "

/// FR-006/FR-007 (T028): the stable citation of an entry, and its file path as docs name it.
let citation (entryId: string) : string = $"entry:{entryId}"
let entryDocPath (entryId: string) : string = $".agents/memory/entries/{entryId}.md"

/// Whether the store holds at least one entry file. Cheap: no index is read or built (a brief for a project without memory
/// must not create `.agents/memory/`).
let hasEntries (root: string) : bool =
    let dir = entriesDir root
    Directory.Exists dir && (Directory.EnumerateFiles(dir, "*.md") |> Seq.isEmpty |> not)

/// T028 (SC-003): one line for an entry in a brief: citation, path, then author, origin, date, run or commit, and the
/// `check` state (`ok`, or the cited files that changed since its commit). It never carries the body.
let briefEntryLine (f: Found) : string =
    match f.Indexed with
    | None -> ""
    | Some d ->
        let e = d.Entry
        let val' k = match field k e with "" -> "-" | v -> v
        let where = match field "run" e, field "commit" e with | "", "" -> "run=-" | "", c -> $"commit={c}" | r, _ -> $"run={r}"
        let unknown, changed = f.Check |> List.partition (fun c -> c.EndsWith(" " + MemoryDocs.notChecked, StringComparison.Ordinal))
        let check =
            if f.Check.IsEmpty then "ok"
            else
                String.concat "; " [ if not changed.IsEmpty then yield "changed: " + String.concat ", " changed
                                     yield! unknown ]
        $"""- {citation (id e)} {entryDocPath (id e)} ({field "type" e}, {field "scope" e}) author={val' "author"} origin={val' "origin"} date={val' "date"} {where} check={check}"""

/// T029: SHA-256 (hex) of the question with its whitespace collapsed; the text itself is never stored.
let questionHash (question: string) : string =
    let norm = Regex.Replace(question.Trim(), @"\s+", " ")
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes norm)).ToLowerInvariant()

/// T029 + Q-P13 (decided 2026-12-18): the `recall_asked` event. `question_id` is the exact id of the question: the key the
/// caller gave with `--question-id`, else the question hash. A question is a repeat (`repeat: true`) when a `recall_asked`
/// event with the same `question_id` already exists in the session's journal, or an entry with that id (the same key)
/// exists. A rephrased question is not detected. `stale_ids` are the entry hits whose cited files changed (`check`).
let recallAskedEvent (now: DateTime) (question: string) (questionId: string) (repeat: bool) (hit: bool) (entryIds: string list) (staleIds: string list) : Journal.JournalEvent =
    let p = JsonObject()
    p["question_hash"] <- JsonValue.Create(questionHash question)
    p["question_id"] <- JsonValue.Create(questionId)
    p["repeat"] <- JsonValue.Create(repeat)
    p["hit"] <- JsonValue.Create(hit)
    let arr (xs: string list) =
        let a = JsonArray()
        for i in xs do a.Add(JsonValue.Create(i))
        a
    p["entry_ids"] <- arr entryIds
    p["stale_ids"] <- arr staleIds
    { At = Runs.utcStamp now; Type = "recall_asked"; Agent = None; Payload = p }

/// Q-P13: is this question id a repeat, given the events already in the session journal and the entries on disk?
let isRepeatedQuestion (root: string) (events: Journal.JournalEvent list) (questionId: string) : bool =
    let seen =
        events
        |> List.exists (fun e ->
            e.Type = "recall_asked" && (match e.Payload["question_id"] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, x -> x = questionId | _ -> false) | _ -> false))
    seen || (idRx.IsMatch questionId && File.Exists(entryPath root questionId))

let private projectRoot (defaultTarget: string) (opts: Map<string, string>) =
    let r = opts |> Map.tryFind "--target" |> Option.defaultValue defaultTarget |> Path.GetFullPath
    if not (Directory.Exists r) then raise (Usage $"target directory not found: {r}")
    r

let private findEntry (root: string) (idArg: string) : Entry =
    if not (idRx.IsMatch idArg) then raise (Usage $"not a valid entry id: {idArg}")
    let p = entryPath root idArg
    if not (File.Exists p) then raise (Usage $"no entry {idArg}")
    match parse (File.ReadAllText p) with
    | Ok e -> e
    | Error m -> raise (Usage $"entry {idArg} is unreadable: {m}")

/// With a repo table: what the cited files of the repos hold now (021 FR-015), to be compared at recall. Not for an entry
/// taken from an old chat, which speaks of the files as they were then.
let private withFileMarks (root: string) (e: Entry) : Entry =
    match (if field "origin" e = "chat_import" then "" else MemoryDocs.repoFileMarks root e.Body) with
    | "" -> { e with Fields = Map.remove "repo_files" e.Fields }
    | marks -> { e with Fields = Map.add "repo_files" marks e.Fields }

let private checkAndWrite (root: string) (e: Entry) =
    match validate e with
    | m :: _ -> raise (Usage m)
    | [] ->
        match secretHits e with
        | "" -> ()
        | hits -> raise (Usage $"refused: the entry matches secret rule(s): {hits}. Nothing was written; remove the secret and retry (the matched text is not shown).")
        if field "supersedes" e <> "" && not (File.Exists(entryPath root (field "supersedes" e))) then
            raise (Usage $"""--supersedes: no entry {field "supersedes" e}""")
        writeEntry root e

let private valueKeys =
    [ "--type", "type"; "--scope", "scope"; "--scope-ref", "scope_ref"; "--state", "state"; "--origin", "origin"; "--author", "author"
      "--date", "date"; "--session", "session"; "--run", "run"; "--commit", "commit"; "--supersedes", "supersedes"
      "--chat-host", "chat_host"; "--chat-session", "chat_session"; "--chat-turn", "chat_turn"
      "--topic", "topic"; "--conflicts-with", "conflicts_with" ]

let private runAdd (root: string) (out: TextWriter) (opts: Map<string, string>) (now: DateTime) =
    let get k = Map.tryFind k opts
    let origin = get "--origin" |> Option.defaultValue "human"
    let defaults =
        [ "id", newId now; "scope", "project"; "state", "accepted"; "origin", origin
          "author", (if origin = "human" then "human" else "agent"); "date", now.ToString("yyyy-MM-dd") ]
    let given = valueKeys |> List.choose (fun (o, k) -> get o |> Option.map (fun v -> k, v.Trim()))
    let fields = Map.ofList (defaults @ given)
    let body = get "--body" |> Option.defaultWith (fun () -> raise (Usage "memory add needs --body TEXT"))
    let e = { Fields = fields; Body = body }
    if field "type" e = "" then raise (Usage "memory add needs --type (decision | fact | dead_end | preference | open_question)")
    checkAndWrite root (withFileMarks root e)
    out.WriteLine $"added {id e}"

let private runEdit (root: string) (out: TextWriter) (opts: Map<string, string>) (idArg: string) =
    let old = findEntry root idArg
    let mutable e = old
    for (o, k) in valueKeys do
        match Map.tryFind o opts with
        | Some v when k <> "supersedes" || true -> e <- { e with Fields = (if v.Trim() = "" then Map.remove k e.Fields else Map.add k (v.Trim()) e.Fields) }
        | _ -> ()
    match Map.tryFind "--body" opts with
    | Some b -> e <- (if b = e.Body then e else withFileMarks root { e with Body = b })
    | None -> ()
    if e = old then raise (Usage "memory edit: nothing to change (give --body, --type, --scope, --scope-ref, --state, ...)")
    checkAndWrite root e
    out.WriteLine $"edited {idArg}"

let private entriesFiltered (root: string) (opts: Map<string, string>) =
    let check name allowed =
        match Map.tryFind name opts with
        | Some v when not (List.contains v allowed) -> raise (Usage $"""{name} '{v}' is not valid (use: {String.concat " | " allowed})""")
        | v -> v
    let sc = check "--scope" scopes
    let ty = check "--type" types
    let st = check "--state" states
    let entries, bad = loadAll root
    entries
    |> List.filter (fun e -> (sc.IsNone || Some(field "scope" e) = sc) && (ty.IsNone || Some(field "type" e) = ty) && (st.IsNone || Some(field "state" e) = st))
    |> fun l -> l, bad


// ---------------------------------------------------------------------------
// Review of proposals (T042): proposed entries stay out of `recall` until a human accepts them
// ---------------------------------------------------------------------------

/// Marks for the proposals view (T043): the same explicit-link rule as `recall` (Q-P8), over the live accepted entries and
/// the proposals, against every document section. proposal id -> labels of what it loses to.
let proposalConflicts (root: string) : Map<string, string list> =
    let entries, _ = loadAll root
    let sup = supersededBy entries
    let live = entries |> List.filter (fun e -> (field "state" e = "accepted" && not (sup.ContainsKey(id e))) || field "state" e = "proposed")
    let secs = loadIndexAll root |> snd
    linkedConflicts live secs
    |> List.groupBy (fun (l, _, _) -> l)
    |> List.map (fun (l, ws) -> l.Replace("entry:", ""), ws |> List.map (fun (_, _, label) -> label) |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
    |> Map.ofList

let private reviewProposals (root: string) (out: TextWriter) =
    let entries, _ = loadAll root
    let marks = proposalConflicts root
    let proposed = entries |> List.filter (fun e -> field "state" e = "proposed")
    for e in proposed do
        let conf = match Map.tryFind (id e) marks with Some ws -> $"""  CONFLICTING with {String.concat ", " ws}""" | None -> ""
        let sup = if field "supersedes" e <> "" then $"""  supersedes {field "supersedes" e}""" else ""
        let head = describe e ""
        out.WriteLine(head + sup + conf)
        out.WriteLine("  " + provenance e)
        out.WriteLine $"  {e.Body.Replace('\n', ' ')}"
    out.WriteLine $"{proposed.Length} proposals"

let private setProposalState (root: string) (out: TextWriter) (verb: string) (newState: string) (ids: string list) (all: bool) =
    let entries, _ = loadAll root
    let proposed = entries |> List.filter (fun e -> field "state" e = "proposed")
    let targets =
        if all then
            if not ids.IsEmpty then raise (Usage $"memory {verb}: give ids or --all, not both")
            proposed
        else
            if ids.IsEmpty then raise (Usage $"usage: reins memory {verb} <id>... | --all [--target DIR]")
            ids |> List.map (fun i ->
                match entries |> List.tryFind (fun e -> id e = i) with
                | None -> raise (Usage $"no entry {i}")
                | Some e when field "state" e <> "proposed" ->
                    let st = field "state" e
                    raise (Usage $"{i} is not a proposal (state {st})")
                | Some e -> e)
    for e in targets do
        checkAndWrite root { e with Fields = Map.add "state" newState e.Fields }
        out.WriteLine $"{newState} {id e}"
    out.WriteLine $"{targets.Length} {newState}"

/// `memory add|list|show|edit|delete|reindex`. Returns the exit code.
let runMemory (defaultTarget: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    try
        let valued = (valueKeys |> List.map fst) @ [ "--body"; "--target" ]
        match args with
        | "add" :: rest ->
            let opts, pos = parseOpts valued [] rest
            if not pos.IsEmpty then raise (Usage $"unexpected argument: {pos.Head}")
            runAdd (projectRoot defaultTarget opts) out opts now
            0
        | "edit" :: rest ->
            let opts, pos = parseOpts valued [] rest
            match pos with
            | [ i ] -> runEdit (projectRoot defaultTarget opts) out opts i; 0
            | _ -> raise (Usage "usage: reins memory edit <id> [--body T] [--type T] [--scope S] [--scope-ref R] [--state S] [...]")
        | "list" :: rest ->
            let opts, _ = parseOpts [ "--scope"; "--type"; "--state"; "--target" ] [] rest
            let root = projectRoot defaultTarget opts
            let all, _ = loadAll root
            let sup = supersededBy all
            let shown, bad = entriesFiltered root opts
            for e in shown do
                out.WriteLine $"""{describe e (Map.tryFind (id e) sup |> Option.defaultValue "")}  {oneLine e.Body}"""
            for (f, m) in bad do
                err.WriteLine $"WARN {f}: {m} (ignored)"
            out.WriteLine $"{shown.Length} entries"
            0
        | "show" :: rest ->
            let opts, pos = parseOpts [ "--target" ] [] rest
            match pos with
            | [ i ] ->
                let root = projectRoot defaultTarget opts
                let e = findEntry root i
                let all, _ = loadAll root
                out.WriteLine(describe e (Map.tryFind (id e) (supersededBy all) |> Option.defaultValue ""))
                out.WriteLine(provenance e)
                if field "supersedes" e <> "" then out.WriteLine $"""supersedes={field "supersedes" e}"""
                out.WriteLine e.Body
                0
            | _ -> raise (Usage "usage: reins memory show <id> [--target DIR]")
        | "delete" :: rest ->
            let opts, pos = parseOpts [ "--target" ] [ "--force" ] rest
            match pos with
            | [ i ] ->
                let root = projectRoot defaultTarget opts
                findEntry root i |> ignore
                // FR-008: an entry another entry supersedes is not deleted by accident; --force also cleans the pointer.
                let all, _ = loadAll root
                let pointing = all |> List.filter (fun o -> id o <> i && field "supersedes" o = i)
                if not pointing.IsEmpty then
                    let names = pointing |> List.map id |> String.concat ", "
                    if not (Map.containsKey "--force" opts) then
                        raise (Usage $"{i} is superseded by {names} (its supersedes points here); delete {names} first, or use --force to delete {i} and drop that reference")
                    for o in pointing do
                        inStore root (fun () -> PathSafety.writeAllText (entryPath root (id o)) (render { o with Fields = Map.remove "supersedes" o.Fields }))
                inStore root (fun () -> PathSafety.deleteFile (entryPath root i))
                syncMarks root
                out.WriteLine $"deleted {i}"
                0
            | _ -> raise (Usage "usage: reins memory delete <id> [--force] [--target DIR]")
        | "proposals" :: rest ->
            let opts, _ = parseOpts [ "--target" ] [] rest
            reviewProposals (projectRoot defaultTarget opts) out
            0
        | ("accept" | "reject" as verb) :: rest ->
            let opts, pos = parseOpts [ "--target" ] [ "--all" ] rest
            setProposalState (projectRoot defaultTarget opts) out verb (if verb = "accept" then "accepted" else "rejected") pos (Map.containsKey "--all" opts)
            0
        | "reindex" :: rest ->
            let opts, _ = parseOpts [ "--target" ] [] rest
            let r = reindexAll (projectRoot defaultTarget opts)
            out.WriteLine(
                $"indexed {r.Entries} entries"
                + (if r.Skipped > 0 then $", skipped {r.Skipped} unreadable" else "")
                + (if r.Sections > 0 || r.Dropped > 0 then $", {r.Sections} document sections ({r.Reindexed.Length} re-indexed, {r.Dropped} dropped)" else ""))
            0
        | _ -> raise (Usage "usage: reins memory add|list|show|edit|delete|reindex|proposals|accept|reject|import ...")
    with Usage m ->
        err.WriteLine $"ERROR {m}"
        1

/// `recall <query> [--source S] [--scope S] [--type T] [--limit N] [--all] [--feature REF] [--session REF] [--all-scopes] [--target DIR]`.
/// Every hit starts with `[source]`; a document hit is `[spec] path § heading` with the first words of the section, read from
/// the file now; an entry hit is the entry line, plus `check: files` when a cited file changed since its commit.
let runRecall (defaultTarget: string) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    try
        let opts, pos = parseOpts [ "--scope"; "--type"; "--limit"; "--target"; "--feature"; "--session"; "--source"; "--before-ask"; "--question-id" ] [ "--all"; "--all-scopes" ] args
        let beforeAsk = Map.tryFind "--before-ask" opts
        if beforeAsk.IsSome && (Map.tryFind "--session" opts |> Option.defaultValue "").Trim() = "" then
            raise (Usage "recall --before-ask needs --session REF (the event goes to that session's events.jsonl)")
        let query = match beforeAsk with Some q -> (q :: pos) |> String.concat " " | None -> String.concat " " pos
        if query.Trim() = "" then raise (Usage "usage: reins recall <query> | --before-ask <question> [--question-id KEY] [--source S] [--scope S] [--type T] [--limit N] [--all] [--feature REF] [--session REF] [--all-scopes] [--target DIR]")
        let check name allowed =
            match Map.tryFind name opts with
            | Some v when not (List.contains v allowed) -> raise (Usage $"""{name} '{v}' is not valid (use: {String.concat " | " allowed})""")
            | v -> v
        let sc = check "--scope" scopes
        let ty = check "--type" types
        let src = check "--source" MemoryDocs.sources |> Option.map List.singleton
        let limit =
            match Map.tryFind "--limit" opts with
            | None -> 5
            | Some v -> match Int32.TryParse v with | true, n when n > 0 -> n | _ -> raise (Usage "--limit must be a positive number")
        let root = projectRoot defaultTarget opts
        let hits =
            recallSources root (Map.tryFind "--feature" opts) (Map.tryFind "--session" opts) (Map.containsKey "--all-scopes" opts) src query sc ty (Map.containsKey "--all" opts) limit
        for h in hits do
            match h.Indexed with
            | Some d ->
                let flag = if h.Check.IsEmpty then "" else $"""  check: {String.concat ", " h.Check}"""
                let conf = if h.Conflict.IsEmpty then "" else $"""  CONFLICTING with {String.concat ", " h.Conflict}"""
                out.WriteLine $"[entry] {describe d.Entry d.SupersededBy}{flag}{conf}"
                out.WriteLine $"  {provenance d.Entry}"
                out.WriteLine $"  {d.Entry.Body.Replace('\n', ' ')}"
            | None ->
                let conf = if h.Conflict.IsEmpty then "" else $"""  CONFLICTING with {String.concat ", " h.Conflict}"""
                out.WriteLine $"[{h.Source}] {h.Path} § {h.Heading}{conf}"
                match MemoryDocs.sectionText root h.Path h.Heading with
                | Some t when t.Trim() <> "" ->
                    let flat = Regex.Replace(t, @"\s+", " ")
                    out.WriteLine $"  {oneLine flat}"
                | _ -> ()
        out.WriteLine $"{hits.Length} hits"
        // T029 (FR-007): the question was asked after this recall; record that in the session's journal.
        match beforeAsk with
        | Some q ->
            let session = Map.find "--session" opts |> fun v -> v.Trim()
            let ids = hits |> List.choose (fun h -> h.Indexed |> Option.map (fun d -> id d.Entry))
            let path = Runs.eventsPath (Runs.sessionDir root session)
            let qid = match Map.tryFind "--question-id" opts with Some k when k.Trim() <> "" -> k.Trim() | _ -> questionHash q
            let earlier = if File.Exists path then fst (Journal.readAll path) else []
            let repeat = isRepeatedQuestion root earlier qid
            let stale = hits |> List.choose (fun h -> match h.Indexed with Some d when not h.Check.IsEmpty -> Some(id d.Entry) | _ -> None)
            if repeat then out.WriteLine $"repeated question: id {qid} was already asked or is an entry key"
            Journal.append path (recallAskedEvent DateTime.UtcNow q qid repeat (not hits.IsEmpty) ids stale)
        | None -> ()
        0
    with Usage m ->
        err.WriteLine $"ERROR {m}"
        1

// ---------------------------------------------------------------------------
// Helpers for programmatic writers (increment B: MemoryCapture). Added at the end; nothing above uses them.
// ---------------------------------------------------------------------------

/// Whether an entry with this id exists on disk.
let entryExists (root: string) (entryId: string) : bool = idRx.IsMatch entryId && File.Exists(entryPath root entryId)

/// Validate (Entry table, then secrets) and write one entry; nothing is written on an error. The message never carries matched text.
let tryWriteEntry (root: string) (e: Entry) : Result<unit, string> =
    let e = withFileMarks root e
    match validate e with
    | m :: _ -> Error m
    | [] ->
        match secretHits e with
        | "" -> writeEntry root e; Ok()
        | hits -> Error $"matches secret rule(s): {hits}"

// ---------------------------------------------------------------------------
// Import metrics (T049, FR-033): counts only, never chat text
// ---------------------------------------------------------------------------

/// Project-level journal of `memory import` runs (git-ignored with the rest of `.agents/memory/`).
let importJournalPath (root: string) : string = Path.Combine(memoryDir root, "import", "events.jsonl")

let private intOf (n: JsonNode | null) : int =
    match n with
    | :? JsonValue as v -> (match v.TryGetValue<int>() with | true, i -> i | _ -> 0)
    | _ -> 0

/// One `memory_import_totals` event for the report: sums over the import journal, and the live state of the entries that
/// came from chats. None when nothing was ever imported. Host counts come from `memory_import` events (transcripts read,
/// human and agent turns), the rest from `memory_import` and `memory_import_collected`.
let importTotalsEvent (root: string) : Journal.JournalEvent option =
    let path = importJournalPath root
    if not (File.Exists path) then None
    else
        let es, _ = Journal.readAll path
        let imports = es |> List.filter (fun e -> e.Type = "memory_import")
        let collected = es |> List.filter (fun e -> e.Type = "memory_import_collected")
        if imports.IsEmpty && collected.IsEmpty then None
        else
            let hosts = Collections.Generic.SortedDictionary<string, int * int * int>(StringComparer.Ordinal)
            for e in imports do
                match e.Payload["hosts"] with
                | :? JsonObject as h ->
                    for kv in h do
                        match kv.Value with
                        | :? JsonObject as o ->
                            let (t, hu, ag) = match hosts.TryGetValue kv.Key with | true, v -> v | _ -> (0, 0, 0)
                            hosts[kv.Key] <- (t + intOf o["transcripts"], hu + intOf o["human"], ag + intOf o["agent"])
                        | _ -> ()
                | _ -> ()
            let sum (events: Journal.JournalEvent list) (k: string) = events |> List.sumBy (fun e -> intOf e.Payload[k])
            let entries, _ = loadAll root
            let fromChats = entries |> List.filter (fun e -> field "origin" e = "chat_import")
            let count st = fromChats |> List.filter (fun e -> field "state" e = st) |> List.length
            let p = JsonObject()
            let h = JsonObject()
            for kv in hosts do
                let (t, hu, ag) = kv.Value
                let o = JsonObject()
                o["transcripts"] <- JsonValue.Create t
                o["human"] <- JsonValue.Create hu
                o["agent"] <- JsonValue.Create ag
                h[kv.Key] <- o
            p["hosts"] <- h
            p["skipped"] <- JsonValue.Create(sum imports "skipped")
            p["mismatches"] <- JsonValue.Create(sum imports "mismatches")
            p["proposed"] <- JsonValue.Create(sum collected "proposed")
            p["accepted"] <- JsonValue.Create(count "accepted")
            p["rejected"] <- JsonValue.Create(count "rejected")
            p["pending"] <- JsonValue.Create(count "proposed")
            p["spans_removed"] <- JsonValue.Create(sum imports "spans_removed" + sum collected "spans_removed")
            Some { At = Runs.utcStamp DateTime.UtcNow; Type = "memory_import_totals"; Agent = None; Payload = p }
