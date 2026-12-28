module Agentic.Tool.ReviewMarks

// Spec 022 step 4 (FR-028, FR-029, FR-034): the files of a round that want an approval of their own.
//
// - A mark is a kind, a reason, a line and who set it: a rule of `reins` (`MarkRules`), a rule of the human (`review.marks` in the
//   manifest), the handoff of an agent, or a finding of the reviewer.
// - `review open` writes `marks.json` and the package names its hash, so nobody changes them afterwards. A finding is written after
//   the package, so its mark is made from round.json each time; it is bound by the hash of the list and by the signed line.
// - A round whose package names no marks was opened by an older build: nobody looked, and everything about it stays as it was.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes

type Mark =
    { Kind: string
      /// For a destructive one of `reins` what is lost.
      Why: string
      /// The first line that shows it; 0: the name of the file does.
      Line: int
      /// How many places show it.
      Count: int
      /// `reins` | `rule` | `agent` | `finding`
      By: string
      /// The number of the rule, the card, or the id of the finding; "" for `reins`.
      From: string
      /// Destructive, set by `reins`: the way back.
      Back: string }

let destructive = MarkRules.destructive
let private finding = "finding"

/// In the order they are shown: what cannot be taken back first.
let kinds = [ destructive; MarkRules.access; "money"; "business logic"; MarkRules.migration; MarkRules.structure; finding ]

/// Those a human or an agent can set.
let givenKinds = HandoffRules.markKinds

let private order (kind: string) = kinds |> List.tryFindIndex ((=) kind) |> Option.defaultValue kinds.Length

/// The kinds of a file, as they are signed.
let kindsOf (marks: Mark list) : string list = marks |> List.map (fun m -> m.Kind) |> List.distinct |> List.sortBy order

let isDestructive (marks: Mark list) : bool = marks |> List.exists (fun m -> m.Kind = destructive)

/// Files with the marks `marks` come in this order: the destructive ones, the other marked ones, the rest.
let rank (kinds: string list) : int = if List.contains destructive kinds then 0 elif kinds.IsEmpty then 2 else 1

/// One mark as the human reads it.
let textOf (m: Mark) : string =
    let where =
        [ if m.Line > 0 then $"line {m.Line}"
          if m.Count > 1 then $"{m.Count} places"
          if m.By = "rule" then $"your rule {m.From}" ]
    let said =
        match m.By with
        | "agent" -> $"says the agent of card {m.From}: {m.Why}"
        | "finding" -> $"{m.From}: {m.Why}"
        | _ -> m.Why
    $"{m.Kind}: {HandoffRules.oneLine said}" + (if where.IsEmpty then "" else $""" ({String.Join(", ", where)})""")

/// The same where a line has to hold several. What an agent wrote can be long; what `reins` found says itself how much it left out.
let shortText (m: Mark) : string = if m.By = "reins" then textOf m else Proof.cut (textOf m)

let notKnown = "not known"

/// What the human reads before a destructive change, first and in this order: what is lost, the way back, a copy. `reins` sees no
/// backup, so it never says that there is one, or that there is none.
let threeLines (marks: Mark list) : (string * string) list =
    if not (isDestructive marks) then []
    else
        let own = marks |> List.filter (fun m -> m.Kind = destructive && m.By = "reins")
        let joined (f: Mark -> string) = match own |> List.map f |> List.filter (fun s -> s <> "") |> List.distinct with [] -> notKnown | xs -> String.Join("; ", xs)
        [ "what is lost", (if own.IsEmpty then notKnown + ": no rule of reins found it, only the mark says so" else joined (fun m -> m.Why))
          "the way back", joined (fun m -> m.Back)
          "a copy", notKnown ]

// ---------------------------------------------------------------------------
// The rules of the human
// ---------------------------------------------------------------------------

/// One entry of `review.marks`. Keys that are not known here (`from`, say) do not matter.
type Rule =
    { Number: int
      Files: string
      Text: string option
      Kind: string
      Why: string
      Off: bool }

let private str (o: JsonObject) (key: string) : string = match o[key] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s |> Option.ofObj |> Option.defaultValue "" | _ -> "") | _ -> ""

let private rulesIn (manifest: JsonNode | null) : JsonNode option =
    match manifest with
    | :? JsonObject as o -> (match o["review"] with :? JsonObject as r -> Option.ofObj r["marks"] | _ -> None)
    | _ -> None

/// The rules that can be used, and what is wrong with the others.
let rulesOf (marks: JsonNode option) : Rule list * string list =
    match marks with
    | None -> [], []
    | Some(:? JsonArray as list) ->
        let read =
            [ for i, n in Seq.indexed list do
                  let number = i + 1
                  let no (why: string) = Error $"your rule {number} in review.marks is not used: {why}"
                  match n with
                  | :? JsonObject as o ->
                      let files, kind, why = (str o "files").Trim(), (str o "kind").Trim(), (str o "why").Trim()
                      let off = match o["off"] with :? JsonValue as v -> v.GetValueKind() = Text.Json.JsonValueKind.True | _ -> false
                      if files = "" then no "it names no files"
                      elif not (List.contains kind givenKinds) then no $"""its kind '{HandoffRules.oneLine kind}' is none of {String.Join(", ", givenKinds)}"""
                      elif why = "" then no "it gives no reason (why)"
                      elif off && kind = destructive then no "a destructive mark is not taken away by a rule"
                      elif not (isNull o["text"]) && (str o "text").Trim() = "" then no "its text is empty"
                      else Ok { Number = number; Files = files; Text = (match str o "text" with "" -> None | t -> Some t); Kind = kind; Why = why; Off = off }
                  | _ -> no "it is no object" ]
        List.choose Result.toOption read, read |> List.choose (function Error e -> Some e | Ok _ -> None)
    | Some _ -> [], [ "review.marks in the manifest is no list, so none of your rules is used" ]

// ---------------------------------------------------------------------------
// What the agents marked
// ---------------------------------------------------------------------------

let private object (path: string) : JsonObject option =
    try (match JsonNode.Parse(File.ReadAllText path) with :? JsonObject as o -> Some o | _ -> None) with _ -> None

/// `outputs.marks` of every implement card of the session: the card, the file, the kind and the reason.
let agentMarks (project: string) (session: string) : (string * string * string * string) list =
    let sd = Runs.sessionDir project session
    [ for r in fst (Runs.listRuns sd) do
          if r.Role = "implement" && File.Exists(Runs.handoffPath sd r.Key) then
              match object (Runs.handoffPath sd r.Key) |> Option.bind (fun o -> match o["outputs"] with :? JsonObject as out -> Some out["marks"] | _ -> None) with
              | Some(:? JsonArray as list) ->
                  for n in list |> Seq.truncate HandoffRules.maxMarks do
                      match n with
                      | :? JsonObject as o when str o "file" <> "" && List.contains (str o "kind") givenKinds && (str o "why").Trim() <> "" ->
                          defaultArg r.TaskId r.Key, HandoffRules.pathKey (str o "file"), str o "kind", HandoffRules.oneLine ((str o "why").Trim())
                      | _ -> ()
              | _ -> () ]

// ---------------------------------------------------------------------------
// Looking at a round
// ---------------------------------------------------------------------------

let private limitMs = 60_000

/// A larger file is not read.
let private maxRead = 2_000_000L

type private Content =
    | Text of string
    | Absent
    /// Not text, too large, or no file.
    | Closed

let private contentOf (bytes: byte array) : Content =
    if int64 bytes.Length > maxRead then Closed
    else
        // git takes a text of two bytes a letter for no text; a database tool writes SQL like that
        let starts (mark: byte list) = bytes.Length >= mark.Length && List.ofArray bytes[.. mark.Length - 1] = mark
        if starts [ 0xFFuy; 0xFEuy ] then Text(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2))
        elif starts [ 0xFEuy; 0xFFuy ] then Text(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2))
        elif Array.contains 0uy bytes then Closed
        else Text(Encoding.UTF8.GetString bytes)

/// A changed file of the round.
type private File' =
    { /// As the round lists it.
      Path: string
      /// Relative to its repository.
      InRepo: string
      /// Relative to the workspace: the paths of the rules and of the cards.
      Local: string
      Piece: string }

type private Place = { Folder: string; Env: (string * string) list; Base: string; Head: string; OnDisk: bool }

let private blobs (p: Place) (commit: string) (names: string list) : Result<Content list, string> =
    if commit = "" then Ok(names |> List.map (fun _ -> Absent))
    else
        let asked = names |> List.filter (fun n -> not (n.Contains '\n'))
        Repos.blobsFor p.Env p.Folder [ for n in asked -> $"{commit}:{n}" ] limitMs
        |> Result.map (fun found ->
            let found = List.zip asked found |> dict
            [ for n in names -> match found.TryGetValue n with | true, Some(_, bytes) -> contentOf bytes | true, None -> Absent | _ -> Closed ])

let private onDisk (project: string) (path: string) : Content =
    let full = Path.Combine(project, path)
    try
        if PathSafety.isLink full || Directory.Exists full then Closed
        elif not (File.Exists full) then Absent
        elif FileInfo(full).Length > maxRead then Closed
        else contentOf (File.ReadAllBytes full)
    with _ -> Closed

let private header (piece: string) (word: string) : bool =
    let head = match piece.IndexOf "\n@@ " with -1 -> piece | i -> piece.Substring(0, i)
    head.Contains("\n" + word, StringComparison.Ordinal)

/// More than one reason in one line, the first ones by name.
let private together (whys: string list) : string =
    let whys = List.distinct whys
    String.Join("; ", List.truncate 3 whys) + (if whys.Length > 3 then $"; and {whys.Length - 3} more" else "")

/// All that is lost: one that is left out is one that nobody decides about.
let private everyLoss (whys: string list) : string =
    let whys = List.distinct whys
    String.Join("; ", List.truncate 50 whys) + (if whys.Length > 50 then $"; and {whys.Length - 50} more, all of them in the file" else "")

let private ofReins (kind: string) (why: string) : Mark = { Kind = kind; Why = why; Line = 0; Count = 0; By = "reins"; From = ""; Back = "" }

/// The marks of the rules of `reins` for the files of one repository, those that were looked at by their name only, and those with
/// more places than are looked at. `exists`: a file is there; `undoes`: it is, and does something.
let private look (project: string) (p: Place) (exists: File' -> string -> bool) (undoes: File' -> string -> bool) (files: File' list) : Result<(File' * Mark list) list * string list * string list, string> =
    let names (fs: File' list) = fs |> List.map (fun f -> f.InRepo)
    (if p.OnDisk then Ok(files |> List.map (fun f -> onDisk project f.Local)) else blobs p p.Head (names files))
    |> Result.bind (fun now ->
        let now = List.zip files now
        let found = [ for f, c in now -> f, c, (match c with Text t -> MarkRules.inText f.Path t | _ -> MarkRules.nothing) ]
        // only what can have a mark is compared with how it was
        let asked = [ for f, c, x in found do match c with Text t when not (x.Hits.IsEmpty && x.Undoing.IsEmpty) || not (MarkRules.dependencies f.Path t).IsEmpty -> f | _ -> () ]
        blobs p p.Base (names asked)
        |> Result.map (fun before ->
            let before = dict (List.zip (names asked) before)
            let was (f: File') = match before.TryGetValue f.InRepo with | true, Text t -> t | _ -> ""
            [ for f, c, x in found do
                  let isRemoved = c.IsAbsent || header f.Piece "deleted file mode "
                  let isNew = not isRemoved && header f.Piece "new file mode "
                  let added = MarkRules.addedBy f.Piece |> List.map fst |> Set.ofList
                  let old = lazy (MarkRules.inText f.Path (was f))
                  let brought (now: MarkRules.Hit list) (then': MarkRules.Found -> MarkRules.Hit list) = if now.IsEmpty then [] else MarkRules.brought added (then' old.Value) now
                  let hits, undoing = brought x.Hits (fun o -> o.Hits), brought x.Undoing (fun o -> o.Undoing)
                  // a file that only undoes a migration runs when somebody goes back
                  let undone = MarkRules.undoes f.InRepo |> List.tryFind (exists f)
                  let losses = hits |> List.filter (fun h -> h.Kind = destructive)
                  let hits = if undone.IsSome then hits |> List.filter (fun h -> h.Kind <> destructive) else hits
                  let byName = MarkRules.byName f.Path f.InRepo isNew isRemoved |> List.map (fun (kind, why) -> if isRemoved then kind, why + "; the file is removed, git still has it" else kind, why)
                  let more =
                      [ match undone with
                        | Some up when not losses.IsEmpty -> MarkRules.migration, $"by its name it undoes {up}: when somebody runs it, this is lost: {everyLoss [ for h in losses -> h.Why ]}"
                        | _ -> ()
                        match undoing |> List.filter (fun h -> h.Kind = destructive) with
                        | [] -> ()
                        | hs -> MarkRules.migration, $"when somebody undoes it, this is lost: {everyLoss [ for h in hs -> h.Why ]}"
                        match c with
                        | Text t ->
                            match MarkRules.newDependencies f.Path (was f) t with
                            | [] -> ()
                            | xs -> MarkRules.structure, $"a new dependency or version: {together xs}"
                        | _ -> () ]
                  let back =
                      // it says what was found, never that it works
                      let unchecked = "is there; reins did not check that it undoes this"
                      match x.HasUndo with
                      | _ when losses.IsEmpty -> if isNew then notKnown else "the settings from before are in git"
                      | Some true -> $"a part named down {unchecked}"
                      | None -> notKnown
                      | Some false when MarkRules.isMigration f.Path || MarkRules.isSql f.Path ->
                          match MarkRules.undoFiles f.InRepo |> List.tryFind (undoes f) with
                          | Some file -> $"the file {file} {unchecked}"
                          | None -> "no way back found"
                      | Some false -> notKnown
                  let named = byName @ more
                  f,
                  [ for kind in kinds do
                        let hs = hits |> List.filter (fun h -> h.Kind = kind)
                        match [ for k, why in named do if k = kind then why ] @ [ for h in hs -> h.Why ] with
                        | [] -> ()
                        | whys -> { ofReins kind ((if kind = destructive then everyLoss else together) whys) with Line = (if hs.IsEmpty then 0 else hs |> List.map (fun h -> h.From) |> List.min); Count = hs.Length; Back = (if kind = destructive then back else "") } ] ],
            [ for f, c, _ in found do if c.IsClosed && MarkRules.isCode f.Path then f.Path ],
            [ for f, _, x in found do if x.Cut then f.Path ]))

/// What a round knows of its marks.
type Marks =
    { /// By the path of the file.
      Files: Map<string, Mark list>
      /// What the human must know about how they were made.
      Notes: string list }

/// What `review open` found: the marks, and what it warns of.
type Looked = { Marks: Marks; Warnings: string list }

let private manifestName = "pipeline.manifest.json"

let private parsed (c: Content) : JsonNode option =
    match c with
    | Text t -> rulesIn (try JsonNode.Parse t with _ -> null)
    | _ -> None

let private same (a: JsonNode option) (b: JsonNode option) = JsonNode.DeepEquals(Option.toObj a, Option.toObj b)

let private paths (n: int) (ps: string list) : string = RepoChecks.shown n (ps |> List.map HandoffRules.oneLine)

/// Where the workspace itself was at the start of the first round of this engine run. A round can start where the one before it
/// ended, or at a commit somebody named, and what this work changed in the rules counts in none of them.
let private rulesStart (project: string) (session: string) (r: ReviewStore.Round) : string =
    let first =
        ReviewStore.rounds project session
        |> List.filter (fun n -> n < r.Round)
        |> List.tryPick (fun n -> match ReviewStore.readRound project session n with Ok x when x.Marks = r.Marks -> Some x | _ -> None)
        |> Option.defaultValue r
    match first.Repos |> List.tryFind (fun x -> x.Id = "") with
    | Some x -> x.Base
    | None -> first.Base

/// Looks at the files of round `r`, whose diff is `diff`. `files`: id of the repo and path of each.
let lookAt (project: string) (session: string) (r: ReviewStore.Round) (diff: string) (files: (string * string) list) : Result<Looked, string> =
    let sections = ReviewStore.sectionsOf diff
    let ceiling = match Repos.gitFolder project with Repos.NoGit -> [ "GIT_CEILING_DIRECTORIES", "" ] | _ -> []
    let hasTable = not r.Repos.IsEmpty
    // the list of a workspace without a table starts at the top of its repository, which can be a folder above it
    let prefix = if hasTable then "" else Repos.runGitWith ceiling project [ "rev-parse"; "--show-prefix" ] limitMs |> Result.map (fun s -> s.Trim()) |> Result.defaultValue ""
    let place (id: string) : Place * string =
        match r.Repos |> List.tryFind (fun x -> x.Id = id) with
        | Some x -> { Folder = (if x.Path = "" then project else Path.Combine(project, x.Path)); Env = (if x.Path = "" then ceiling else []); Base = x.Base; Head = x.Head; OnDisk = x.WorkTree }, (if x.Path = "" then "" else x.Path + "/")
        | None -> { Folder = project; Env = ceiling; Base = r.Base; Head = r.Head; OnDisk = false }, ""
    let all =
        [ for id, path in files do
              let _, folder = place id
              let without (start: string) = if start <> "" && path.StartsWith(start, StringComparison.Ordinal) then path.Substring start.Length else path
              id, { Path = path; InRepo = without folder; Local = without prefix; Piece = sections.TryFind path |> Option.defaultValue "" } ]
    let listed = set [ for _, f in all do if not (header f.Piece "deleted file mode ") then f.Path ]
    let folderOf (f: File') = f.Path.Substring(0, f.Path.Length - f.InRepo.Length)
    let exists (f: File') (inRepo: string) = listed.Contains(folderOf f + inRepo) || File.Exists(Path.Combine(project, folderOf f + inRepo))
    let undoes (f: File') (inRepo: string) =
        exists f inRepo && (match onDisk project (folderOf f + inRepo) with Text t -> MarkRules.undoesSomething inRepo t | _ -> true)
    let found =
        all
        |> List.groupBy fst
        |> List.map (fun (id, fs) -> look project (fst (place id)) exists undoes (List.map snd fs))
    match found |> List.tryPick (function Error e -> Some e | Ok _ -> None) with
    | Some e -> Error $"the files of the round could not be read for their marks: {e}"
    | None ->
    let found = found |> List.choose Result.toOption
    let own = found |> List.collect (fun (marks, _, _) -> marks)
    let closed = found |> List.collect (fun (_, closed, _) -> closed)
    let inPart = found |> List.collect (fun (_, _, inPart) -> inPart)
    // the rules as they were at the start, so that a change by this work counts for nothing here
    let root, _ = place ""
    let isManifest (f: File') = HandoffRules.pathKey f.Local = manifestName
    let manifestAt (commit: string) = if commit = "" then Ok Absent else blobs root commit [ $"./{manifestName}" ] |> Result.map List.head
    let start = rulesStart project session r
    let before = manifestAt start
    let nowDisk = onDisk project manifestName
    let isInRound = all |> List.exists (fun (_, f) -> isManifest f)
    // without it in the round nothing changed it since the start of the round
    let mayDiffer = isInRound || start <> root.Base
    let atHead = lazy (if mayDiffer then manifestAt root.Head else before)
    let rules, asOnDisk =
        match before with
        | Ok(Text _ as t) -> parsed t, false
        // this work brought it: it works from the next session on
        | Ok Absent when isInRound || (match atHead.Value with Ok Absent -> false | _ -> true) -> None, false
        | _ -> parsed nowDisk, (parsed nowDisk).IsSome
    let changedRules =
        not asOnDisk
        && mayDiffer
        && (match (if root.OnDisk then Ok nowDisk else atHead.Value) with
            | Ok now -> not (same rules (parsed now))
            | Error _ -> true)
    let rules, problems = rulesOf rules
    let off, on = rules |> List.partition (fun x -> x.Off)
    let fits (x: Rule) (f: File') = HandoffRules.declaredMatch x.Files f.Local
    let agents = agentMarks project session
    let marked =
        [ for f, marks in own do
              let kept = marks |> List.filter (fun m -> m.Kind = destructive || not (off |> List.exists (fun x -> x.Kind = m.Kind && fits x f)))
              let added = lazy (MarkRules.addedBy f.Piece)
              f, marks |> List.filter (fun m -> not (List.contains m kept)),
              [ yield! kept
                if changedRules && isManifest f then ofReins MarkRules.access "it changes your rules for these marks; they count from the next session on"
                for x in on do
                    if fits x f then
                        let of' (line: int) (count: int) = { ofReins x.Kind x.Why with By = "rule"; From = string x.Number; Line = line; Count = count }
                        match x.Text with
                        | None -> of' 0 0
                        | Some text ->
                            let wanted = (MarkRules.visible text).Normalize NormalizationForm.FormC
                            match added.Value |> List.filter (fun (_, l) -> ((MarkRules.visible l).Normalize NormalizationForm.FormC).Contains(wanted, StringComparison.OrdinalIgnoreCase)) with
                            | [] -> ()
                            | (line, _) :: _ as hits -> of' line hits.Length
                for card, file, kind, why in agents do
                    if file = HandoffRules.pathKey f.Local then { ofReins kind why with By = "agent"; From = card } ] ]
    let byRule =
        [ for x in on do
              match [ for f, _, ms in marked do if ms |> List.exists (fun m -> m.By = "rule" && m.From = string x.Number) then f.Path ] with
              | [] -> ()
              | ps -> x, ps ]
    let ruled = byRule |> List.collect snd |> List.distinct
    let notes =
        [ if asOnDisk then
              if start = "" then "your rules in review.marks count as they are on disk: the workspace folder has no git, so nothing says how they were when this work started"
              else $"your rules in review.marks count as they are on disk: {manifestName} is not in git"
          match before with
          | Error e -> $"how your rules in review.marks were when this work started could not be read ({e}), so they count as they are on disk"
          | Ok _ -> ()
          if changedRules && not isInRound then
              $"your rules in review.marks were changed by this work before this round, and that change is not in this package: look at {manifestName}. The rules count as they were at the start, and the new ones from the next session on"
          yield! problems
          for x in off do
              match [ for f, taken, _ in marked do if taken |> List.exists (fun m -> m.Kind = x.Kind) && fits x f then f.Path ] with
              | [] -> ()
              | ps -> $"your rule {x.Number} ({x.Files}: {HandoffRules.oneLine x.Why}) took away {ps.Length} mark(s) of the kind {x.Kind}: {paths 5 ps}"
          if not closed.IsEmpty then $"looked at by their name only, since they are no text or larger than {maxRead / 1_000_000L} MB: {paths 5 closed}"
          if not inPart.IsEmpty then $"not all of it was looked at, since one rule found more places than it follows: {paths 5 inPart}" ]
    Ok
        { Marks = { Files = Map.ofList [ for f, _, ms in marked do if not ms.IsEmpty then f.Path, ms ]; Notes = notes }
          Warnings =
            [ yield! problems
              if files.Length >= 5 && ruled.Length * 3 > files.Length then
                  let of' = [ for x, ps in byRule |> List.sortByDescending (fun (_, ps) -> ps.Length) -> $"rule {x.Number} ({x.Files}: {HandoffRules.oneLine x.Why}): {ps.Length}" ]
                  $"""your rules in review.marks mark {ruled.Length} of {files.Length} files, more than a third. When so much is marked, a mark says little: {String.Join("; ", of')}""" ] }

// ---------------------------------------------------------------------------
// marks.json
// ---------------------------------------------------------------------------

let marksPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "marks.json")

/// The package only names the file. What an agent says about its own work is in there, and a reviewer judges without it (017).
let private lineStart = "- marks for the human, no input of the review: marks.json next to this file, sha256 "

let private hashOf (bytes: byte array) : string = (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes)).ToLowerInvariant()

let markJson (m: Mark) : JsonObject =
    let o = JsonObject()
    for key, value in [ "kind", m.Kind; "why", m.Why; "by", m.By; "from", m.From; "back", m.Back ] do if value <> "" then o[key] <- JsonValue.Create value
    if m.Line > 0 then o["line"] <- JsonValue.Create m.Line
    if m.Count > 0 then o["count"] <- JsonValue.Create m.Count
    o

let markOf (o: JsonObject) : Mark =
    let num (key: string) = match o[key] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> n | _ -> 0) | _ -> 0
    { Kind = str o "kind"; Why = str o "why"; By = str o "by"; From = str o "from"; Back = str o "back"; Line = num "line"; Count = num "count" }

let marksIn (node: JsonNode | null) : Mark list = match node with :? JsonArray as a -> [ for n in a do match n with :? JsonObject as o -> markOf o | _ -> () ] | _ -> []

let markList (marks: Mark list) : JsonArray = JsonArray([| for m in marks -> markJson m :> JsonNode | null |])

/// Writes the marks of a round. The line that names them in the package.
let store (project: string) (session: string) (round: int) (m: Marks) : string =
    let o = JsonObject()
    o["v"] <- JsonValue.Create 1
    o["notes"] <- JsonArray([| for n in m.Notes -> JsonValue.Create n :> JsonNode | null |])
    let files = JsonObject()
    for KeyValue(path, marks) in m.Files do files[path] <- markList marks
    o["files"] <- files
    let bytes = Encoding.UTF8.GetBytes(o.ToJsonString PipelineHome.jsonOptions + "\n")
    PathSafety.SafeFile.WriteAllBytes(marksPath project session round, bytes)
    lineStart + hashOf bytes

/// The marks of the findings that count: a blocker or a major one that the human did not reject.
let private ofFindings (r: ReviewStore.Round) : (string * Mark) list =
    let triage = ReviewStore.triageOf r
    [ for f in r.Findings do
          if List.contains f.Severity [ "blocker"; "major" ] && not (triage.TryFind f.Id |> Option.exists (fun t -> t.Decision = "reject")) then
              let claim = HandoffRules.oneLine f.Claim
              f.File, { Kind = finding; Why = $"""{f.Severity}, {(if claim.Length > 300 then claim.Substring(0, 300) + "..." else claim)}"""; Line = f.Line; Count = 0; By = finding; From = f.Id; Back = "" } ]

/// The marks of round `r` now. None: an older `reins` opened it, and nobody looked. Error: marks.json is not the one the package
/// names, or neither is there although round.json says that they were made.
let read (project: string) (session: string) (r: ReviewStore.Round) : Result<Marks, string> option =
    let named = try File.ReadLines(ReviewStore.packagePath project session r.Round) |> Seq.tryFind (fun l -> l.StartsWith(lineStart, StringComparison.Ordinal)) with _ -> None
    match named, (try Some(File.ReadAllBytes(marksPath project session r.Round)) with _ -> None) with
    | None, None when r.Marks.IsNone -> None
    | Some line, Some bytes when line = lineStart + hashOf bytes ->
        let o = match (try JsonNode.Parse(Encoding.UTF8.GetString bytes) with _ -> null) with :? JsonObject as o -> o | _ -> JsonObject()
        let stored = match o["files"] with :? JsonObject as fs -> [ for KeyValue(path, ms) in fs -> path, marksIn ms ] | _ -> []
        let all = [ for path, ms in stored do for m in ms -> path, m ] @ ofFindings r
        Some(
            Ok
                { Files = all |> List.groupBy fst |> List.map (fun (path, ms) -> path, ms |> List.map snd |> List.sortBy (fun m -> order m.Kind)) |> Map.ofList
                  Notes = (match o["notes"] with :? JsonArray as a -> [ for n in a do if not (isNull n) then n.ToString() ] | _ -> []) }
        )
    | _ -> Some(Error $"the marks of round {r.Round} are not the ones its package names; open the review again: reins review open {session}")

/// What the list says once, above the files.
let notMarked = "not marked: no rule found anything; that does not say it is safe"
let nobodyLooked = "no marks: an older reins opened this round, so nobody looked for marks; reins review open looks"
