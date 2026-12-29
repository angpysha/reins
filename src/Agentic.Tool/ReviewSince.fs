module Agentic.Tool.ReviewSince

// Spec 022 FR-013: what became of every file since the human's last answer. `review open` makes the comparison once and keeps it
// in the folder of the round: `since.patch`, and `since.json` with what happened to each file.
//
// It may say too much and never too little: what is not certain is said to be so, and the page opens the whole change.
// - A difference is made of what the two packages showed of a file: the same base and the change on it, then and now.
// - Only the disk can say that a file is as it was: `same` and `back` are said when it agrees, not when a diff is silent.
// - The old diff counts only while its hash is the one the record of the last answer names, and of a signed answer only a record
//   whose signature holds. When that is not so, or a repository starts at another commit, nothing is compared, and it is said why.
// - A file made again from its base and its change must have the hash git wrote into the diff, and so must what the difference was
//   made of: attributes and settings of a person can hide lines from git.
// - The last line of the package names the hash of `since.json`, which names that of `since.patch`. So a signature, which names the
//   package, covers the comparison too, and one that was altered alone is not shown.

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json.Nodes

let private limitMs = 60_000

/// `State`, and what proves it:
/// - `same`: both diffs show the same change of it, and the disk holds what it held then.
/// - `changed`, `deleted`, `restored` (deleted then, there again now): the two diffs show it with other content or another mode.
/// - `new`: that round did not list it.
/// - `not_shown`: both diffs show the same, and the disk does not: a submodule, what is staged, what git was told not to look at.
/// - `back`: this round does not list it, and the disk holds what was there before the whole change.
/// - `unlisted`: this round does not list it, and the disk holds something else than before the whole change.
/// - `unknown`: none of these is certain; `Note` says why.
type File =
    { Path: string
      Repo: string
      State: string
      /// `since.patch` has its difference, all of it.
      Shown: bool
      /// What else there is to know: why it is not compared or not shown, a change of its mode.
      Note: string
      /// The file git takes for the same one under another name: the new one of a `deleted` or `back` one, the old one of a `new` one. "" else.
      Other: string
      /// The whole change is what to look at first: the human did not deal with this file by itself, or the difference is not all there is.
      Whole: bool
      /// What the last answer says of it, when it is no `ok` of its own: what of it is not approved, or only by `rest ok`. "" else.
      Said: string }

type View =
    { /// The round of the last answer.
      Round: int
      /// How that answer was given.
      Answered: string
      /// Why something is not compared.
      Problems: string list
      /// What the human must know before the next answer: what is in no diff.
      Notes: string list
      /// All files of this round and of that one.
      Files: File list }

let private hashOf (bytes: byte[]) : string = (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes)).ToLowerInvariant()
let private starts (start: string) (s: string) = s.StartsWith(start, StringComparison.Ordinal)

// ---------------------------------------------------------------------------
// A patch, file by file
// ---------------------------------------------------------------------------

let private isText (section: string) = section.Contains("\n@@ ", StringComparison.Ordinal)

/// Git shows no line of it. "GIT binary patch" comes only with --binary, which no package asks for.
let isBinary (section: string) : bool = not (isText section) && section.Contains("\nBinary files ", StringComparison.Ordinal)

let private submodule = "160000"

/// The mode and the hash of the file before and after a change; "" for the mode of a file that is not there, `?` when it is not said.
type private Ends = { Mode: string * string; Hash: string * string }

let private endsOf (section: string) : Ends =
    let one (piece: string) =
        let head = piece.Split '\n' |> Array.takeWhile (starts "@@ " >> not)
        let after (start: string) = head |> Array.tryFind (starts start) |> Option.map (fun l -> l.Substring start.Length)
        let index = after "index " |> Option.map (fun l -> l.Split ' ') |> Option.defaultValue [||]
        let hashes = match (if index.Length = 0 then [||] else index[0].Split "..") with [| a; b |] -> a, b | _ -> "", ""
        // only a submodule in which nothing but files changed has lines and no line `index`
        let both = if index.Length > 1 then index[1] elif index.Length = 0 && isText piece then submodule else "?"
        { Mode =
            (match after "new file mode ", after "deleted file mode ", after "old mode ", after "new mode " with
             | Some m, _, _, _ -> "", m
             | _, Some m, _, _ -> m, ""
             | _, _, Some a, Some b -> a, b
             | _ -> both, both)
          Hash = hashes }
    let all = ReviewStore.pieces section |> List.map one
    let first, last = List.head all, List.last all
    { Mode = fst first.Mode, snd last.Mode; Hash = fst first.Hash, snd last.Hash }

/// Rounds of before name only the first signs of a hash, and another file with the same ones is made in seconds. Zeros stand for no file.
let private isWholeHash (hash: string) : bool = hash.Length = 40 || hash.Length = 64 || Seq.forall ((=) '0') hash

/// Git shows no line of the file, and one of the two rounds names only the first signs of its hash: nothing says that it is the same.
let private saysTooLittle (a: string) (b: string) : bool =
    isBinary a && isBinary b && not ([ a; b ] |> List.forall (fun s -> isWholeHash (snd (endsOf s).Hash)))

/// The same change of the same base. Its lines say so, and for a file without lines the whole hash.
let private isSame (a: string) (b: string) : bool =
    let rest (s: string) = s.Split '\n' |> Array.filter (starts "index " >> not)
    let agree (x: string) (y: string) = x.StartsWith(y, StringComparison.Ordinal) || y.StartsWith(x, StringComparison.Ordinal)
    not (saysTooLittle a b)
    && (a = b
        || rest a = rest b
           && (let x, y = endsOf a, endsOf b
               x.Hash <> ("", "") && y.Hash <> ("", "") && agree (fst x.Hash) (fst y.Hash) && agree (snd x.Hash) (snd y.Hash)))

/// The same file after the change, as far as the hashes say, whatever lines git shows of it.
let private endsAlike (a: string) (b: string) : bool =
    let x, y = endsOf a, endsOf b
    let hash, other = snd x.Hash, snd y.Hash
    hash <> "" && other <> "" && snd x.Mode = snd y.Mode && (hash.StartsWith(other, StringComparison.Ordinal) || other.StartsWith(hash, StringComparison.Ordinal))

let private isSubmodule (section: string) : bool = let a, b = (endsOf section).Mode in a = submodule || b = submodule

// ---------------------------------------------------------------------------
// Then and now, made again
// ---------------------------------------------------------------------------

/// A file that is compared: the bytes at its base (None: it was not there) and its change then and now.
type private Pair = { Name: string; Base: byte[] option; Then: string option; Now: string option }

let private isThere (f: string) : bool = File.Exists f || PathSafety.isLink f

/// The bytes of a file, of a link the text it holds.
let private bytesAt (f: string) : byte[] = if PathSafety.isLink f then Encoding.UTF8.GetBytes(string (FileInfo f).LinkTarget) else File.ReadAllBytes f

/// The names git has for these bytes, in a repository with the older and with the newer kind of hash.
let private blobNames (bytes: byte[]) : string seq =
    seq {
        let blob = Array.append (Encoding.ASCII.GetBytes $"blob {bytes.Length}\000") bytes
        Convert.ToHexStringLower(Security.Cryptography.SHA1.HashData blob)
        Convert.ToHexStringLower(Security.Cryptography.SHA256.HashData blob)
    }

/// Git names these bytes by this hash, of which a round of before has only the first signs.
let private isBlob (hash: string) (bytes: byte[]) : bool =
    hash <> "" && blobNames bytes |> Seq.exists (fun n -> n.StartsWith(hash, StringComparison.OrdinalIgnoreCase))

let private withoutReturns (bytes: byte[]) : byte[] = [| for i in 0 .. bytes.Length - 1 do if not (bytes[i] = 13uy && i + 1 < bytes.Length && bytes[i + 1] = 10uy) then bytes[i] |]

/// The bytes, or the same without Windows line ends, when git names them by this hash.
let private named (hash: string) (bytes: byte[]) : byte[] option =
    let without = lazy (withoutReturns bytes)
    if isBlob hash bytes then Some bytes elif isBlob hash without.Value then Some without.Value else None

/// Git's whole hash of the file before and after the change of `section`; zeros stand for no file. None: the diff does not say it, or it is a submodule.
let private wholeHash (side: string * string -> string) (section: string) : string option =
    let hash = side (endsOf section).Hash
    if hash = "" || not (isWholeHash hash) || isSubmodule section then None else Some hash
let hashBefore = wholeHash fst
let hashAfter = wholeHash snd

/// All names git can have for the file on the disk: as it is, and without Windows line ends.
let namesOnDisk (bytes: byte[]) : string list =
    [ yield! blobNames bytes
      if Array.contains 13uy bytes then yield! blobNames (withoutReturns bytes) ]

/// The bytes as they are after the change of `section`, or why these are not. A setting of git can write Windows line ends to the
/// disk that the repository does not have; then they are the ones without.
let shownBytes (section: string) (bytes: byte[]) : Result<byte[], string> =
    let hash = snd (endsOf section).Hash
    if hash = "" then Error "stands in the diff without lines and without a hash: only its mode changed"
    elif not (isWholeHash hash) then Error "stands in the diff of this older round with only the first signs of git's hash, which another file can have too; a new round has the whole hash"
    else named hash bytes |> Option.map Ok |> Option.defaultValue (Error "on disk is not the one the diff was made of, by git's hash")

/// The difference of each pair, and the pairs git takes for one file under two names (old, new). A file that cannot be made again,
/// or whose difference is not made of exactly these bytes, is in neither. Everything is written in a temporary folder.
let private differences (pairs: Pair list) : Map<string, string> * (string * string) list =
    let temp = Path.Combine(Path.GetTempPath(), "reins-since-" + Guid.NewGuid().ToString("N"))
    let inTemp (write: unit -> 'a) = PathSafety.withRoot (Path.GetTempPath()) write
    let sideThen, sideNow = Path.Combine(temp, "a"), Path.Combine(temp, "b")
    let put (folder: string) (path: string) (bytes: byte[]) =
        let f = Path.Combine(folder, path)
        PathSafety.SafeDir.CreateDirectory(string (Path.GetDirectoryName f)) |> ignore
        PathSafety.SafeFile.WriteNew(f, bytes)
    let drop (folder: string) (path: string) =
        let f = Path.Combine(folder, path)
        if isThere f then PathSafety.SafeFile.Delete f
    /// Without the attributes of the person and of the system: `* text=auto` there hides line ends that changed.
    let git (folder: string) (args: string list) =
        Repos.runGitFed [ "GIT_ATTR_NOSYSTEM", "1" ] folder ([ "-c"; "core.quotepath=false"; "-c"; "core.autocrlf=false"; "-c"; $"""core.attributesFile={Path.Combine(temp, "none")}""" ] @ args) "" limitMs
    /// All that fits is applied; false: git could not read the changes. What did not fit is found by its hash.
    let apply (folder: string) (changes: string list) : bool =
        let file = Path.Combine(temp, "patch")
        changes.IsEmpty
        || (PathSafety.SafeFile.WriteAllText(file, String.Join("", changes))
            (git folder [ "apply"; "--reject"; "--whitespace=nowarn"; "-p1"; file ]).IsOk)
    /// Only zeros: there is no file.
    let isAt (folder: string) (path: string) (hash: string) : bool =
        let f = Path.Combine(folder, path)
        if hash |> Seq.forall ((=) '0') then not (isThere f) else isThere f && isBlob hash (bytesAt f)
    let holds (folder: string) (path: string) (change: string option) : bool =
        match change |> Option.map (fun c -> snd (endsOf c).Hash) with
        | None | Some "" -> true
        | Some hash -> isAt folder path hash
    /// Git made the difference of these very files, and changed nothing of them before.
    let isWhole (path: string) (difference: string) : bool =
        match (endsOf difference).Hash with
        // only the mode changed
        | "", "" -> File.ReadAllBytes(Path.Combine(sideThen, path)).AsSpan().SequenceEqual(ReadOnlySpan(File.ReadAllBytes(Path.Combine(sideNow, path))))
        | a, b -> a <> "" && b <> "" && isAt sideThen path a && isAt sideNow path b
    if pairs.IsEmpty then Map.empty, []
    else
    try
        try
            inTemp (fun () ->
                for d in [ sideThen; sideNow ] do PathSafety.SafeDir.CreateDirectory d |> ignore
                let sides = [ sideThen, (fun p -> p.Then); sideNow, (fun p -> p.Now) ]
                let start (p: Pair) =
                    try
                        for folder, _ in sides do p.Base |> Option.iter (put folder p.Name)
                        true
                    with _ -> false
                let there, failed = pairs |> List.partition start
                for side, change in sides do
                    if not (apply side (List.choose change there)) then
                        for p in there do apply side (Option.toList (change p)) |> ignore
                let good, bad = there |> List.partition (fun p -> sides |> List.forall (fun (side, change) -> holds side p.Name (change p)))
                let names = HashSet [ for p in good -> p.Name ]
                for side, _ in sides do
                    for p in bad @ failed do drop side p.Name
                    // what did not fit, as git leaves it
                    for p in bad do if not (names.Contains(p.Name + ".rej")) then drop side (p.Name + ".rej")
                if good.IsEmpty then Map.empty, []
                else
                    /// Of a file that is only on one side git names that side twice.
                    let named (piece: string) =
                        let first = ReviewStore.firstLine piece
                        let both = first.Substring "diff --git ".Length
                        let x = both.Substring(0, both.Length / 2)
                        let on (side: string) = if x.StartsWith '"' then $"\"{side}{x.Substring 2}" else side + x.Substring 1
                        $"""diff --git {on "a"} {on "b"}{piece.Substring first.Length}"""
                    let diff (args: string list) = git temp ([ "diff"; "--no-index"; "--full-index"; "--no-color"; "--no-ext-diff"; "--no-textconv" ] @ args @ [ "a"; "b" ]) |> Result.defaultValue ""
                    let patch = diff [ "--no-renames"; "-U3"; "--src-prefix="; "--dst-prefix=" ] |> ReviewStore.pieces |> List.map named |> String.concat ""
                    let renames =
                        [ for r in (diff [ "-M"; "--diff-filter=R"; "--name-status"; "-z" ]).Split '\000' |> Array.chunkBySize 3 do
                              if r.Length = 3 && starts "a/" r[1] && starts "b/" r[2] then r[1].Substring 2, r[2].Substring 2 ]
                    ReviewStore.sectionsOf patch |> Map.filter (fun path difference -> names.Contains path && isWhole path difference), renames)
        with _ -> Map.empty, []
    finally
        (try (if Directory.Exists temp then inTemp (fun () -> PathSafety.deleteTree temp)) with _ -> ())

// ---------------------------------------------------------------------------
// The comparison
// ---------------------------------------------------------------------------

let private repoOf (r: ReviewStore.Round) (repo: string) : (string * string) option =
    if r.Repos.IsEmpty then (if repo = "" then Some("", r.Base) else None)
    else r.Repos |> List.tryFind (fun x -> x.Id = repo) |> Option.map (fun x -> x.Path, x.Base)

/// The diff of a round that was answered, when it is the one the record of the answer names.
let answeredDiff (project: string) (session: string) (was: ReviewStore.Round) : Result<string, string> =
    let file = ReviewStore.diffPath project session was.Round
    match (try Ok(File.ReadAllBytes file) with ex -> Error ex.Message) with
    | Error e -> Error $"the diff of round {was.Round} cannot be read: {e}"
    | Ok bytes ->
        let now = GateRecords.sawBytes project file bytes
        let recorded = [ for d, _ in Option.toList (ReviewStore.recordOf project session was) do for s in d.Saw do if s.Ref = now.Ref then s ]
        if recorded.IsEmpty then Error $"no record of your answer to round {was.Round} says which diff it was given to"
        elif List.contains now recorded then Ok(Encoding.UTF8.GetString bytes)
        else Error $"the diff of round {was.Round} is not the one you answered"

/// How the last answer was given, and why that is a reason to look at the whole change again.
let private answerOf (project: string) (session: string) (round: int) : string * string option =
    let way = if (ReviewStore.readAnswer project session round).IsSome then "file by file" else "for the whole round"
    let proof, doubt =
        match ReviewStore.signature project session round with
        | GateRecords.Valid key -> $"is signed with {Proof.visible key}", None
        | GateRecords.NotChecked why -> $"says that it is signed, which could not be checked: {why}", Some $"the signature of the answer to round {round} could not be checked, so every file opens with the whole change"
        | _ ->
            "is not signed",
            ReviewStore.rounds project session
            |> List.filter (fun n -> n < round && (ReviewStore.signature project session n).IsValid)
            |> List.tryLast
            |> Option.map (fun n -> $"the answer to round {n} was signed and the one to round {round} is not, so nothing proves that it is yours; every file opens with the whole change")
    $"the answer to round {round} was given {way} and {proof}", doubt

/// Whether the human dealt with this file by itself in the last answer, with `ok`, `change` or `remark`, and what is true of the
/// rest of it: "" after an `ok`. An approval that was kept counts as it was given, in the round it is from.
let private dealtWith (project: string) (session: string) (round: int) : string * string -> bool * string =
    let answers = Dictionary<int, ReviewStore.Answer option>()
    let answerTo (n: int) =
        match answers.TryGetValue n with
        | true, x -> x
        | _ ->
            let x = ReviewStore.readAnswer project session n
            answers[n] <- x
            x
    fun (repo, path) ->
        let partIn (n: int) = answerTo n |> Option.bind (fun a -> a.Parts |> List.tryFind (fun p -> p.Repo = repo && p.Path = path))
        let wrote (kind: string) (n: int) = answerTo n |> Option.exists (fun a -> a.Comments |> List.exists (fun c -> c.Kind = kind && c.Repo = repo && c.Path = path))
        match answerTo round, partIn round with
        | None, _ -> false, $"The answer to round {round} was for the whole round, so this file was not approved by itself"
        | _, None -> false, $"The answer to round {round} says nothing of this file"
        // `ReviewParts.listOf` says it, also where nothing is compared
        | _, Some p when p.State = ReviewAnswer.unread -> false, ""
        | _, Some p when p.State <> "approved" && wrote "change" round -> true, $"You asked for a change here in round {round}; the rest of this file is not approved yet"
        | _, Some p ->
            // how it was approved is said only in the round it is from
            let at = defaultArg p.ApprovedIn round
            match partIn at with
            | Some p when p.State = "approved" && p.Rest ->
                match List.tryFind (wrote "remark") [ round; at ] with
                | Some n -> true, $"You wrote a remark here in round {n}; the rest of this file was approved only by “rest ok”, in round {at}"
                | None -> false, $"This file was approved only by “rest ok”, in round {at}"
            | Some p when p.State = "approved" -> true, ""
            | _ -> false, $"How this file was approved in round {at} is not known"

/// What the disk holds of a file against what was there before the whole change.
type private Disk =
    | AsBefore
    /// Not tracked then either, so there is nothing to show of what was taken back.
    | AsBeforeUntracked
    | NotAsBefore of string
    | NotSure of string

let private unlisted = "not in this round, and not as before the change"
let private stillThere = "it still lies on disk"
let private notLooked = "git was told not to look at it (skip-worktree or assume-unchanged)"

/// A repository of a round: where its files are, how a path of the round is named in it, and the commit the round starts from.
type private Place =
    { Folder: string
      Env: (string * string) list
      Commit: string
      /// What stands before its paths in the round.
      Prefix: string
      /// git leaves files out because of the given head.
      Part: bool
      Index: RepoChecks.IndexNow
      /// What lay there, not committed, before the first card of the session.
      Before: Map<string, string> }

let private placesOf (project: string) (session: string) (r: ReviewStore.Round) : string -> Result<Place, string> option =
    let first = lazy (RepoDiff.firstCard project session)
    let text (o: JsonObject) (key: string) = match o[key] with null -> "" | v -> v.ToString()
    let build (id: string) (path: string) (commit: string) (part: bool) =
        let env = if id = "" then [ "GIT_CEILING_DIRECTORIES", "" ] else []
        let here = if path = "" then project else Path.Combine(project, path)
        // without a table the paths begin at the top of the repository, which can lie above the workspace
        let top = if r.Repos.IsEmpty then Repos.runGitWith env project [ "rev-parse"; "--show-toplevel" ] limitMs |> Result.map (fun s -> s.Trim()) |> Result.defaultValue project else here
        let inside = if r.Repos.IsEmpty && not (Repos.isGitRepository project) then Path.GetRelativePath(PathSafety.realPath top, PathSafety.realPath project).Replace('\\', '/') + "/" else ""
        let down (p: string) = inside + p
        let now = if id = "" then ReviewShown.rootNow project else RepoChecks.readNow project here |> Result.map Some
        let entry = first.Value.Entries |> List.tryFind (fun (_, e) -> id <> "" && text e "id" = id) |> Option.orElseWith (fun () -> first.Value.Entries |> List.tryFind (fst >> (=) path))
        now
        |> Result.bind (function
            | Some now -> ReviewShown.indexOf project here now
            | None -> Ok { Staged = Map.empty; Unmerged = []; Hidden = [] }) // no git
        |> Result.map (fun index ->
            { Folder = top; Env = env; Commit = commit; Prefix = (if path = "" then "" else path + "/"); Part = part
              Index = { Staged = Map.ofSeq [ for KeyValue(p, blob) in index.Staged -> down p, blob ]; Unmerged = List.map down index.Unmerged; Hidden = List.map down index.Hidden }
              Before = entry |> Option.map (snd >> RepoChecks.marksIn) |> Option.defaultValue Map.empty |> Map.toList |> List.map (fun (p, m) -> down p, m) |> Map.ofList })
    let known = Dictionary<string, Result<Place, string> option>()
    fun id ->
        match known.TryGetValue id with
        | true, x -> x
        | _ ->
            let x =
                if r.Repos.IsEmpty then (if id = "" then Some(build "" "" r.Base false) else None)
                else r.Repos |> List.tryFind (fun x -> x.Id = id) |> Option.map (fun x -> build id x.Path x.Base (x.LeftOut.IsSome || not x.WorkTree && x.Head <> ""))
            known[id] <- x
            x

/// The disk against the start of the round, for files of one repository with the mode they had there (None: not known).
let private onDiskNow (place: Place) (blobs: (string * byte[]) option list) (files: (string * string option) list) : Disk list =
    let bare (p: string) = if p.StartsWith '"' then "./" + p else p
    let looked =
        [ for (name, mode), blob in List.zip files blobs do
              let f = Path.Combine(place.Folder, name)
              // where the case of a name does not count, a file under the same name in other letters is another one
              let real = Repos.onDisk place.Folder name
              let there = isThere f && not (real <> name && real.Equals(name, StringComparison.OrdinalIgnoreCase))
              name, f,
              (match mode, blob with
               | Some m, _ when m = submodule -> Choice1Of2(NotSure "it is a repository of its own")
               | Some m, None when m <> "" && m <> "?" -> Choice1Of2(NotSure "git does not find what was there before the change")
               | _, None when not there -> Choice1Of2 AsBefore
               | _, None ->
                   match place.Before.TryFind name with
                   | Some was when Secrets.contentMark (not (starts "size:" was)) f = Some was -> Choice1Of2 AsBeforeUntracked
                   | _ -> Choice1Of2(NotAsBefore stillThere)
               | _, Some _ when not there -> Choice1Of2(NotAsBefore "it is not on disk")
               | _, Some(hash, bytes) ->
                   let link = PathSafety.isLink f
                   let otherKind = match mode with Some m when m <> "?" -> (m = "120000") <> link || (not link && not (OperatingSystem.IsWindows()) && (m = "100755") <> (File.GetUnixFileMode f).HasFlag UnixFileMode.UserExecute) | _ -> false
                   if otherKind then Choice1Of2(NotAsBefore stillThere)
                   elif (bytesAt f).AsSpan().SequenceEqual(ReadOnlySpan bytes) then Choice1Of2 AsBefore
                   elif link then Choice1Of2(NotAsBefore stillThere)
                   else Choice2Of2 hash) ]
    // other bytes can still be what git would store as the same file: line ends, a filter
    let asked = [ for name, _, d in looked do match d with Choice2Of2 _ -> name | Choice1Of2 _ -> () ]
    let stored =
        if asked.IsEmpty then Map.empty
        else
            match Repos.runGitFed place.Env place.Folder [ "hash-object"; "--stdin-paths" ] (String.Join("\n", List.map bare asked) + "\n") limitMs with
            | Ok out when (out.TrimEnd().Split '\n').Length = asked.Length -> List.zip asked (List.ofArray (out.TrimEnd().Split '\n')) |> Map.ofList
            | _ -> Map.empty
    [ for name, _, d in looked ->
          match d with
          | Choice1Of2 d -> d
          | Choice2Of2 hash -> if stored.TryFind name = Some hash then AsBefore else NotAsBefore stillThere ]

/// What became of the files between the round of the last answer and `r`, whose diff is `diff`.
let private compare (project: string) (session: string) (was: ReviewStore.Round) (r: ReviewStore.Round) (diff: string) : View * Map<string, string> =
    let nameOf (repo: string) = match repoOf r repo |> Option.orElse (repoOf was repo) with Some(path, _) when repo <> "" -> $"{repo} ({path}/)" | _ -> "the workspace itself"
    let old = answeredDiff project session was
    let before, now = ReviewStore.sectionsOf (Result.defaultValue "" old), ReviewStore.sectionsOf diff
    /// (repo, path). Without a table a diff names every file.
    let filesOf (x: ReviewStore.Round) (sections: Map<string, string>) =
        if x.Repos.IsEmpty then [ for path in sections.Keys do if path <> "" then "", path ] else [ for y in x.Repos do for path in y.Changed -> y.Id, path ]
    let files, wasFiles = filesOf r now, filesOf was before
    let all = List.distinct (files @ wasFiles)
    let problem =
        let at = Dictionary<string, string option>()
        fun repo ->
            match at.TryGetValue repo with
            | true, x -> x
            | _ ->
                let x =
                    match old, repoOf was repo, repoOf r repo with
                    | Error e, _, _ -> Some e
                    | _ when was.Repos.IsEmpty <> r.Repos.IsEmpty -> Some $"the table of repositories came or went since round {was.Round}"
                    | _, Some a, Some b when a = b -> None
                    | _, Some a, Some b when fst a = fst b -> Some $"{nameOf repo}: this round starts at another commit than round {was.Round}, so it shows more or less of every file"
                    | _ -> Some $"{nameOf repo}: it is not at the same place in the table of repositories as in round {was.Round}"
                at[repo] <- x
                x
    let wasListed, isListed = HashSet wasFiles, HashSet files
    let places = placesOf project session r
    let place (repo: string) = match places repo with Some(Ok p) -> Some p | _ -> None
    let inPlace (p: Place) (path: string) = path.Substring p.Prefix.Length
    /// What was there before the whole change, by git, with one call for each repository. A file that is missing here is not known.
    let bases =
        let wanted = [ for f in all do if not (wasListed.Contains f && isListed.Contains f && (match before.TryFind(snd f), now.TryFind(snd f) with Some a, Some b -> a = b | _ -> false)) then f ]
        [ for repo, asked in wanted |> List.groupBy fst do
              match place repo with
              | None -> ()
              | Some p ->
                  let paths = asked |> List.map snd |> List.filter (fun path -> not (path.Contains '\n'))
                  match (if p.Commit = "" then Ok(paths |> List.map (fun _ -> None)) else Repos.blobsFor p.Env p.Folder [ for path in paths -> $"{p.Commit}:./{inPlace p path}" ] limitMs) with
                  | Ok blobs -> for path, blob in List.zip paths blobs do (repo, path), blob
                  | Error _ -> () ]
        |> Map.ofList
    /// Of the files this round does not list.
    let disk =
        [ for repo, asked in [ for f in all do if not (isListed.Contains f) then f ] |> List.groupBy fst do
              match places repo with
              | None -> ()
              | Some(Error e) -> for f in asked do f, NotSure e
              | Some(Ok p) ->
                  let known, others = asked |> List.partition bases.ContainsKey
                  let modeOf (path: string) = if (problem repo).IsNone then before.TryFind path |> Option.map (fun c -> fst (endsOf c).Mode) else None
                  for f, d in List.zip known (onDiskNow p [ for f in known -> bases[f] ] [ for (_, path) in known -> inPlace p path, modeOf path ]) do f, d
                  for f in others do f, NotSure "git does not say what was there before the change" ]
        |> Map.ofList
    let ignored =
        [ for repo, asked in [ for KeyValue(f, d) in disk do if d.IsNotAsBefore then f ] @ files |> List.groupBy fst do
              match place repo with
              | Some p ->
                  match Repos.runGitFed p.Env p.Folder [ "check-ignore"; "-z"; "--stdin" ] (String.Join("", [ for (_, path) in asked -> inPlace p path + "\000" ])) limitMs with
                  | Ok out -> for name in out.Split '\000' do if name <> "" then repo, p.Prefix + name
                  | Error _ -> ()
              | None -> () ]
        |> HashSet
    /// Why git does not say it, as far as that is known.
    let because (repo: string, path: string) : string =
        match place repo with
        | Some p when List.contains (inPlace p path) p.Index.Hidden -> notLooked
        | _ when ignored.Contains(repo, path) -> "git ignores it now"
        | Some p when p.Part -> "the given head leaves it out"
        | _ -> ""
    let join (texts: string list) = String.Join("; ", texts |> List.filter ((<>) ""))
    let otherThanShown = "the disk holds something else than what this round shows"
    /// `exactly`: also line ends that git itself writes so in all lines, as on Windows.
    let isAsShown (exactly: bool) (repo: string) (path: string) : bool =
        match place repo, now.TryFind path |> Option.map endsOf with
        | Some p, Some { Mode = (_, mode); Hash = (_, hash) } when mode <> "" && mode <> submodule && hash <> "" ->
            let f = Path.Combine(p.Folder, inPlace p path)
            isThere f
            && (let bytes = bytesAt f
                isBlob hash bytes
                || (not exactly
                    && (let text = Encoding.Latin1.GetString bytes
                        let unix = text.Replace("\r\n", "\n")
                        text.Length - unix.Length = (unix |> Seq.filter ((=) '\n') |> Seq.length) && isBlob hash (Encoding.Latin1.GetBytes unix))))
        | _ -> true
    let changedOnDisk = ReviewShown.since true project session was
    let onDisk (repo: string) (path: string) = changedOnDisk (match repoOf was repo with Some(p, _) -> p | None -> "") path
    let nothingOfIt = "the diffs of the two rounds show nothing of it"
    let state (repo: string, path: string) : string * string =
        let notShown =
            lazy
                (let p = place repo
                 match before.TryFind path, p with
                 | Some c, _ when isSubmodule c -> "only its commit is in the diff, and files in it changed"
                 | _, Some p when p.Index.Staged.ContainsKey(inPlace p path) -> "what is staged of it is not what lies on disk"
                 | _ when not (isAsShown true repo path) -> join [ otherThanShown; because (repo, path) ]
                 | _ -> "what is on disk, staged or committed of it is not what it was then")
        let asOnDisk (silent: string * string) =
            match onDisk repo path with
            | ReviewShown.Same -> "same", ""
            | ReviewShown.Changed -> "not_shown", notShown.Value
            | ReviewShown.NotKnown why -> "unknown", why
            | ReviewShown.NotCompared -> silent
        match (problem repo).IsSome, wasListed.Contains(repo, path), isListed.Contains(repo, path) with
        | failed, true, false ->
            match disk.TryFind(repo, path) with
            | Some(NotAsBefore why) -> "unlisted", join [ why; because (repo, path) ]
            | Some(NotSure why) -> "unknown", $"it is not in this round, and whether it is as before the change is not known: {why}"
            | Some(AsBefore | AsBeforeUntracked) when not failed -> "back", ""
            | _ -> "unknown", ""
        | true, _, _ -> "unknown", ""
        | _, false, _ -> "new", ""
        | _ ->
            match before.TryFind path, now.TryFind path with
            | Some a, Some b when isSame a b -> asOnDisk (if isSubmodule a then "unknown", "nothing says whether files in it changed" else "same", "")
            | Some a, Some b when endsAlike a b && saysTooLittle a b -> "unknown", $"git shows no line of it, and the diff of round {was.Round} names only the first signs of git's hash of it"
            | Some a, Some b when endsAlike a b -> "unknown", "git shows it in another way than then: an attribute, a setting or its start changed"
            | Some a, Some b when not (isAsShown false repo path) && onDisk repo path = ReviewShown.Same -> "unknown", "git shows something else of it than then, and the disk holds what it held then"
            | Some a, Some b -> (if snd (endsOf b).Mode = "" then "deleted" elif snd (endsOf a).Mode = "" then "restored" else "changed"), ""
            | None, None -> asOnDisk ("unknown", nothingOfIt)
            | _ -> "unknown", "only one of the two rounds shows what changed in it"
    let states = [ for f in all -> f, state f ]
    let canApply (change: string option) =
        match change with
        | None -> true
        | Some c -> not (isBinary c) && not (isSubmodule c)
    let differ, renames =
        [ for f, (state, _) in states do
              let path = snd f
              if List.contains state [ "changed"; "deleted"; "restored"; "new"; "back" ] && bases.ContainsKey f && disk.TryFind f <> Some AsBeforeUntracked then
                  let a, b = before.TryFind path, now.TryFind path
                  // a file the diff should show and does not is not made again
                  let known = (state = "new" || a.IsSome) && (state = "back" || b.IsSome)
                  if known && canApply a && canApply b then { Name = path; Base = Option.map snd bases[f]; Then = (if state = "new" then None else a); Now = (if state = "back" then None else b) } ]
        |> differences
    let answered, doubt = answerOf project session was.Round
    let dealt = dealtWith project session was.Round
    /// Listed as deleted, and not gone.
    let notGone =
        [ for (repo, path) in files do
              match place repo, now.TryFind path with
              | Some p, Some c when snd (endsOf c).Mode = "" && Repos.onDisk p.Folder (inPlace p path) = inPlace p path && isThere (Path.Combine(p.Folder, inPlace p path)) -> repo, path
              | _ -> () ]
        |> HashSet
    let entry ((repo, path), (state, why)) : File =
        let shown = differ.ContainsKey path
        let sections = List.choose id [ before.TryFind path; now.TryFind path ]
        let modes =
            // a new and a deleted file have theirs in the difference
            match state, before.TryFind path, now.TryFind path with
            | "changed", Some a, Some b -> Some(snd (endsOf a).Mode, snd (endsOf b).Mode)
            | "back", Some a, _ -> Some(snd (endsOf a).Mode, fst (endsOf a).Mode)
            | _ -> None
        let mode = match modes with Some(a, b) when a <> b && a <> "?" && b <> "?" && a <> "" && b <> "" -> $"its mode changed from {a} to {b}" | _ -> ""
        let other =
            match state with
            | "deleted" | "back" -> renames |> List.tryFind (fst >> (=) path) |> Option.map snd
            | "new" | "restored" -> renames |> List.tryFind (snd >> (=) path) |> Option.map fst
            | _ -> None
        let note =
            if why <> "" then why
            elif shown then (if differ[path].Contains("\nold mode ", StringComparison.Ordinal) then "" else mode)
            elif not (List.contains state [ "changed"; "deleted"; "restored"; "new"; "back" ]) then mode
            elif mode <> "" then mode
            elif disk.TryFind(repo, path) = Some AsBeforeUntracked then "it lay there before the session too, and was not committed"
            elif sections |> List.exists isSubmodule then "a repository of its own: only its commit is in the diff"
            elif sections |> List.exists isBinary then "git shows no line of it: it is not text, or an attribute (-diff) says so"
            else "its difference is not shown, since it is not certain that it would be all of it"
        /// What a commit or the disk has beside the change that is shown.
        let beside =
            match place repo with
            | _ when state = "not_shown" || not (isListed.Contains(repo, path)) -> ""
            | _ when notGone.Contains(repo, path) -> join [ stillThere; because (repo, path) ]
            | _ when not (isAsShown false repo path) -> join [ (if state = "same" then "both rounds show the same of it, and the disk holds something else" else otherThanShown); because (repo, path) ]
            | Some p when p.Index.Staged.ContainsKey(inPlace p path) -> "what is staged of it is not what lies on disk"
            | _ -> ""
        let byItself, said = if wasListed.Contains(repo, path) && isListed.Contains(repo, path) then dealt (repo, path) else true, ""
        { Path = path; Repo = repo; State = state; Shown = shown; Note = join [ note; beside ]; Other = defaultArg other ""; Whole = (not byItself || beside <> "" || doubt.IsSome); Said = said }
    let entries = List.map entry states
    /// One line for the files with the same reason.
    let named (what: string) (of': (string * string) list) =
        [ for why, fs in of' |> List.groupBy snd -> $"""{what}: {RepoChecks.shown 50 (List.map fst fs)}{(if why = "" then "" else $" ({why})")}""" ]
    { Round = was.Round
      Answered = answered
      Problems = all |> List.map fst |> List.distinct |> List.choose problem |> List.distinct
      Notes =
        [ yield! Option.toList doubt
          yield! named unlisted [ for f in entries do if f.State = "unlisted" then f.Path, f.Note ]
          for (repo, path), d in Map.toList disk do
              match d with
              | NotSure why -> $"not in this round, and whether it is as before the change is not known: {HandoffRules.oneLine path} ({why})"
              | _ -> ()
          yield! named otherThanShown [ for f in entries do if isListed.Contains(f.Repo, f.Path) && not (notGone.Contains(f.Repo, f.Path)) && not (isAsShown false f.Repo f.Path) then f.Path, because (f.Repo, f.Path) ]
          yield! named "listed as deleted, and not gone" [ for f in entries do if notGone.Contains(f.Repo, f.Path) then f.Path, join [ stillThere; because (f.Repo, f.Path) ] ]
          for repo in List.distinct (List.map fst all) do
              match places repo with
              | Some(Error e) -> $"{nameOf repo}: whether files are staged, or git was told not to look at some, is not known: {e}"
              | _ -> () ]
      Files = entries },
    differ

// ---------------------------------------------------------------------------
// The files of the round
// ---------------------------------------------------------------------------

let patchPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "since.patch")
let private viewPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "since.json")

let private lastLine = "since.json next to this file holds this list as data, sha256 "
/// The last line of a package that has a comparison.
let private namedBy (hash: string) : string = lastLine + hash

/// Stands for the answer a comparison was made with.
let private verdictHash (project: string) (session: string) (round: int) : string = try hashOf (File.ReadAllBytes(ReviewStore.verdictPath project session round)) with _ -> ""

/// Makes the comparison for round `r` before its package is written, and keeps it. The list of files that belongs into the
/// package, the last line of that package, and the comparison.
let record (project: string) (session: string) (was: ReviewStore.Round) (r: ReviewStore.Round) (diff: string) : View * string =
    let view, differ = compare project session was r diff
    let patch = Encoding.UTF8.GetBytes(String.Join("", [ for f in view.Files do match differ.TryFind f.Path with Some d -> d | None -> () ]))
    PathSafety.SafeFile.WriteAllBytes(patchPath project session r.Round, patch)
    let o = JsonObject()
    o["round"] <- JsonValue.Create view.Round
    o["answered"] <- JsonValue.Create view.Answered
    o["verdict_sha256"] <- JsonValue.Create(verdictHash project session view.Round)
    o["patch_sha256"] <- JsonValue.Create(hashOf patch)
    for key, lines in [ "problems", view.Problems; "notes", view.Notes ] do o[key] <- JsonArray([| for l in lines -> JsonValue.Create l :> JsonNode | null |])
    o["files"] <-
        JsonArray(
            [| for f in view.Files ->
                   let x = JsonObject()
                   for key, value in [ "path", f.Path; "repo", f.Repo; "state", f.State; "note", f.Note; "other", f.Other; "said", f.Said ] do x[key] <- JsonValue.Create value
                   for key, value in [ "shown", f.Shown; "whole", f.Whole ] do x[key] <- JsonValue.Create value
                   x :> JsonNode | null |])
    let data = Encoding.UTF8.GetBytes(o.ToJsonString PipelineHome.jsonOptions)
    PathSafety.SafeFile.WriteAllBytes(viewPath project session r.Round, data)
    view, namedBy (hashOf data)

let private str (o: JsonNode) (key: string) : string = match o[key] with null -> "" | v -> v.ToString()

type private Data = { View: View; Patch: string; Verdict: string }

/// The comparison of a round as it is kept. None: nobody answered before it. Error: it is not what the package names.
let private readData (project: string) (session: string) (r: ReviewStore.Round) (last: Result<ReviewStore.Round, string> option) : Result<Data, string> option =
    let text = try File.ReadAllText(ReviewStore.packagePath project session r.Round) with _ -> ""
    let named = text.TrimEnd().Split '\n' |> Array.last
    let file = viewPath project session r.Round
    match (try Some(File.ReadAllBytes file) with _ -> None) with
    | Some bytes when named = namedBy (hashOf bytes) ->
        try
            match JsonNode.Parse(Encoding.UTF8.GetString bytes) with
            | :? JsonObject as o ->
                let list (key: string) = match o[key] with :? JsonArray as a -> [ for x in a do match x with null -> () | x -> x ] | _ -> []
                let files =
                    [ for f in list "files" ->
                          { Path = str f "path"; Repo = str f "repo"; State = str f "state"; Shown = (str f "shown" = "true"); Note = str f "note"; Other = str f "other"
                            Whole = (str f "whole" <> "false"); Said = str f "said" } ]
                Some(
                    Ok
                        { View = { Round = ReviewAnswer.intOf o "round"; Answered = str o "answered"; Problems = [ for p in list "problems" -> p.ToString() ]; Notes = [ for n in list "notes" -> n.ToString() ]; Files = files }
                          Patch = str o "patch_sha256"
                          Verdict = str o "verdict_sha256" })
            | _ -> Some(Error "since.json cannot be read")
        with ex -> Some(Error $"since.json cannot be read: {ex.Message}")
    | Some _ -> Some(Error "since.json is not the one the package of this round names")
    | None when starts lastLine named -> Some(Error "since.json is not there any more")
    // a round that was opened before `reins` kept it
    | None when last.IsSome -> Some(Error "it was not compared when this round was opened")
    | None -> None

/// What is shown of it: a comparison that cannot be trusted is a problem and not a missing one. None also when the last answer counts
/// for nothing: then `ReviewStore.notCountedBefore` says so, and that nothing is compared.
let read (project: string) (session: string) (r: ReviewStore.Round) : View option =
    let last = ReviewStore.lastAnswer project session r.Round
    let failed (round: int) (why: string) = Some { Round = round; Answered = ""; Problems = [ why ]; Notes = []; Files = [] }
    match last, readData project session r last with
    | Some(Error _), _
    | _, None -> None
    | Some(Ok was), Some(Ok d) when was.Round = d.View.Round && verdictHash project session was.Round = d.Verdict -> Some d.View
    | _, Some(Ok d) -> failed d.View.Round $"the answer it was compared with is not the last one any more, or not what it was; to compare again: reins review open {session}"
    | last, Some(Error e) -> failed (match last with Some(Ok was) -> was.Round | _ -> 0) e

/// The comparison as it must be shown while these files are committed with other content than the disk holds: what goes out of
/// them is neither as it was nor as before the change.
let committedOtherwise (files: string list) (v: View) : View =
    let files = HashSet files
    { v with
        Files =
            [ for f in v.Files do
                  if not (files.Contains f.Path) then f
                  else
                      { f with
                          State = (match f.State with "same" -> "not_shown" | "back" -> "unlisted" | state -> state)
                          Note = (if f.Note = "" then "" else f.Note + "; ") + "it is committed with other content than what is on disk"
                          Whole = true } ] }

/// The differences, from the bytes whose hash `since.json` names.
let patchOf (project: string) (session: string) (r: ReviewStore.Round) : Result<Map<string, string>, string> =
    match readData project session r None, (try Ok(File.ReadAllBytes(patchPath project session r.Round)) with ex -> Error ex.Message) with
    | None, _ -> Error "nothing was answered before this round"
    | Some(Error e), _ -> Error e
    | _, Error e -> Error $"since.patch cannot be read: {e}"
    | Some(Ok d), Ok bytes when hashOf bytes <> d.Patch -> Error "since.patch is not the one the package of this round names"
    | _, Ok bytes -> Ok(ReviewStore.sectionsOf (Encoding.UTF8.GetString bytes))

/// What happened to a file, in words; "" for one that is as it was.
let stateText (round: int) (f: File) : string =
    let said =
        match f.State with
        | "same" -> ""
        | "changed" -> $"changed since round {round}"
        | "deleted" -> $"deleted since round {round}" + (if f.Other = "" then "" else $", or renamed to {HandoffRules.oneLine f.Other}")
        | "restored" -> $"deleted in round {round}, and there again now"
        | "new" -> $"not in round {round}" + (if f.Other = "" then "" else $"; it looks like {HandoffRules.oneLine f.Other} under a new name")
        | "not_shown" -> $"changed since round {round}, but the difference does not show it"
        | "unlisted" -> unlisted
        | "back" -> "back as it was before the change" + (if f.Other = "" then "" else $", or renamed to {HandoffRules.oneLine f.Other}")
        | _ -> $"not compared with round {round}"
    match said, f.Note with
    | "", note -> note
    | said, "" -> said
    | said, note -> $"{said}; {note}"
