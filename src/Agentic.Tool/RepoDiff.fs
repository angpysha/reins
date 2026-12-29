module Agentic.Tool.RepoDiff

// Spec 021 FR-014: the diff of a workspace with a repo table, one part per listed repo and one for the workspace itself.
//
// - Nothing commits in a repo between a card and the review, so the diff goes from the base to the files on disk: commits,
//   uncommitted changes and new files. Only a head given by the human (`--head <id>=REV`) shows commits alone.
// - Base of a repo: what the human gave; the commit of the last `changes_requested` verdict; the commit the first card of
//   the session recorded; where its reflog says it was then; the merge base with its target branch. After the last one it is
//   not known what the session did, and the package says so.
// - A given head that leaves later work out makes the package a part of the change: that is counted and named, and
//   `ReviewShown.staleness` refuses to approve it.
// - What a commit would take from the index and the disk does not show is named, and so is what git was told not to look at,
//   and what lies uncommitted in a submodule or a clone inside the repo.
// - Every path is relative to the workspace. A repo that cannot be read is an error, never a missing part.
// - Nothing is written into a repo: git runs through `Repos.runGitWith` with a copy of its index (`Repos.withIndexCopy`).

open System
open System.Collections.Generic
open System.IO
open System.Text.Json.Nodes

let private limitMs = 60_000

let noLine = "no line of it is in the diff (binary or marked so by an attribute, empty, a change of its mode, or a name git writes in quotes); look at the file itself"

type Part =
    { Range: ReviewStore.RepoRange
      Patch: string
      /// Changed files, relative to the workspace, each with what the diff does not show of it.
      Files: (string * string option) list
      /// Every changed file, relative to its repository, as a commit of what this part shows would hold it (`entry`).
      Content: (string * string) list
      /// What the reader must know: files left out, repositories that are not looked into.
      Notes: string list
      /// Why the workspace itself has no part: it has no git.
      NoGit: string option }

/// A file that is not there.
let gone = "gone"

/// A file as a tree of git has it: its mode and its full blob id, "100644 <id>", or `gone`. From `--raw --no-abbrev -z`, also of a
/// merge commit (`-c`): path, before (of the first parent), after.
let entries (raw: string) : (string * string * string) list =
    let entry (mode: string) (id: string) = if mode.Trim('0') = "" then gone else $"{mode} {id}"
    let rec go (found: (string * string * string) list) (tokens: string list) =
        match tokens with
        | meta :: path :: rest when meta.StartsWith ':' ->
            let parents = meta.Length - meta.TrimStart(':').Length
            let facts = meta.TrimStart(':').Split ' '
            go ((path, entry facts[0] facts[parents + 1], entry facts[parents] facts[2 * parents + 1]) :: found) rest
        | _ :: rest -> go found rest
        | [] -> List.rev found
    go [] (raw.Split '\000' |> Array.toList)

/// The changed files of `--raw -z`, each with whether it is a submodule.
let changedOf (raw: string) : (bool * string) list =
    let rec go (found: (bool * string) list) (tokens: string list) =
        match tokens with
        | meta :: path :: rest when meta.StartsWith ':' -> go ((meta.Contains "160000", path) :: found) rest
        | _ -> List.rev found
    go [] (raw.Split '\000' |> Array.toList) |> List.distinctBy snd

/// Every blob a patch says it leads to is one of `entries`: the lines a human reads and the ids that are compared later are of the
/// same content.
let private namesIds (patch: string) (entries: string list) : bool =
    let ids = [ for e in entries do if e <> gone then e.Substring(e.IndexOf ' ' + 1) ]
    let short = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    // a line of a file has a sign or a space before it; a submodule with changes inside is at the same commit
    [ for m in Text.RegularExpressions.Regex.Matches(patch, @"^index [0-9a-f]+\.\.([0-9a-f]+)(?: (?!160000)\d+)?\r?$", Text.RegularExpressions.RegexOptions.Multiline) -> m.Groups[1].Value ]
    |> List.filter (fun id -> id.Trim('0') <> "" && short.Add id)
    |> function
       | [] -> true
       | named ->
           let sizes = named |> List.map String.length |> List.distinct
           let known = Collections.Generic.HashSet<string>([ for id in ids do for n in sizes do if id.Length >= n then id.Substring(0, n) ], StringComparer.Ordinal)
           named |> List.forall known.Contains

let nameOf (r: ReviewStore.RepoRange) : string = if r.Id = "" then "the workspace itself" else $"{r.Id} ({r.Path}/)"

let private text (o: JsonObject) (key: string) : string option =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

/// What is recorded about the moment the first card of the session went out.
type Start =
    { /// The entry of a baseline and the path it was recorded for; path "" is the workspace itself. Empty when that card has none.
      Entries: (string * JsonObject) list
      /// When the card was opened, to the second. None: the session has no card.
      At: DateTime option }

/// The first card of the session, archived runs included, and its own baseline: the one `--retry` replaced is kept in the
/// run as `first_baseline`. The baseline of any later card is not the start of the session.
let firstCard (project: string) (session: string) : Start =
    let runs =
        IssueLifecycle.allRuns (Runs.sessionDir project session)
        |> List.choose (fun (_, r) -> RunGuard.parseTime r.OpenedAt |> Option.map (fun at -> at, r))
        |> List.sortBy fst
    match runs with
    | [] -> { Entries = []; At = None }
    | (at, _) :: _ ->
        let entriesOf (b: JsonObject) =
            let root =
                match b["head"], text b "skipped" with
                | null, Some why when why.EndsWith("there is no commit yet", StringComparison.Ordinal) ->
                    let o = b.DeepClone().AsObject()
                    o["unborn"] <- JsonValue.Create true
                    [ "", o ]
                | null, _ -> []
                | _ -> [ "", b ]
            root @ (RepoChecks.recorded (Some b) |> Option.defaultValue Map.empty |> Map.toList)
        // Cards of one batch are opened in the same second, and with the same baseline. A card of a later batch can have that
        // second too, and then it is not known which was first: only what all of them recorded counts.
        let same =
            runs
            |> List.takeWhile (fun (t, _) -> t = at)
            |> List.choose (fun (_, r) ->
                [ "first_baseline"; "dispatch_baseline" ] |> List.tryPick (fun key -> match r.Extra[key] with :? JsonObject as b -> Some(Map.ofList (entriesOf b)) | _ -> None))
        let agreed (path: string, entry: JsonObject) =
            let all = same |> List.map (Map.tryFind path)
            let start (e: JsonObject) = text e "head", not (isNull e["unborn"])
            if all |> List.exists (function Some e -> start e <> start entry | None -> true) then None
            else
                let marks = all |> List.choose (Option.map RepoChecks.marksIn)
                let o = entry.DeepClone().AsObject()
                let dirty = JsonObject()
                for KeyValue(p, was) in List.head marks do
                    if marks |> List.forall (fun m -> Map.tryFind p m = Some was) then dirty[p] <- JsonValue.Create was
                o["dirty"] <- dirty
                Some(path, o)
        { Entries = (match same with [] -> [] | first :: _ -> Map.toList first |> List.choose agreed); At = Some at }

/// Where HEAD of the repository at `folder` was at `at`, by its own reflog: Some None = it had no commit. None: the reflog
/// does not reach back that far, has a gap, or cannot be trusted. Git writes the date of a commit, which anybody can give, as
/// the time of the entry: one time that goes backwards, anywhere, makes the whole of it untrusted. `head`: HEAD now.
let headAt (folder: string) (at: DateTime) (head: string option) : string option option =
    try
        let log = Repos.gitDirOf folder |> Option.map (fun d -> Path.Combine(d, "logs", "HEAD"))
        match log, head with
        | Some log, Some head when File.Exists log ->
            let line = Text.RegularExpressions.Regex @"^([0-9a-f]{40,64}) ([0-9a-f]{40,64}) .*> (\d+) [+-]\d{4}(?:\t(.*))?$"
            let read = File.ReadAllLines log |> Array.filter (fun l -> l.Trim() <> "") |> Array.map line.Match
            let entries = read |> Array.map (fun m -> m.Groups[1].Value, m.Groups[2].Value, (if m.Success then int64 m.Groups[3].Value else 0L), m.Groups[4].Value)
            let since = DateTimeOffset(at).ToUnixTimeSeconds()
            let time (_, _, t, _) = t
            let none (oid: string) = oid |> Seq.forall ((=) '0')
            if entries.Length = 0 || read |> Array.exists (fun m -> not m.Success) then None
            else
                // An entry of the same second counts as later: then a commit too many is shown, never one too few.
                let first = entries |> Array.tryFindIndex (fun e -> time e >= since)
                let from = defaultArg first (entries.Length - 1)
                // with the last entry before: HEAD may also have moved without a log between the two
                let unbroken = entries[(if first.IsSome then max 0 (from - 1) else from) ..] |> Array.pairwise |> Array.forall (fun ((_, a, _, _), (b, _, _, _)) -> a = b)
                let ends = (let (_, last, _, _) = Array.last entries in last = head)
                let ordered = entries |> Array.pairwise |> Array.forall (fun (a, b) -> time a <= time b)
                if not (unbroken && ends && ordered) then None
                else
                    match first with
                    // Written after `at` with an older time (a commit with a date of its own): not to be trusted.
                    | None when File.GetLastWriteTimeUtc log >= at -> None
                    | None -> Some(Some head)
                    | Some 0 ->
                        let (before, _, _, what) = entries[0]
                        if none before && what.StartsWith("commit (initial)", StringComparison.Ordinal) then Some None else None
                    | Some i ->
                        let (before, _, _, _) = entries[i]
                        Some(if none before then None else Some before)
        | _ -> None
    with _ -> None

/// Commits the human gave: repo id ("" is the workspace itself) -> (base, head).
type Given = Map<string, string option * string option>

let private read (project: string) (judged: string -> bool) (listed: Repos.Repo list) (given: Given) (keep: ReviewStore.Round option) (verdictHeads: (string * string * string) list) (first: Start) (repo: Repos.Repo option) : Result<Part, string> =
    let id = match repo with Some r -> r.Id | None -> ""
    let path = match repo with Some r -> r.Path | None -> ""
    let label = match repo with Some r -> $"repo '{r.Id}' ({r.Path})" | None -> "the workspace itself"
    let folder = match repo with Some r -> Repos.folderOf project r | None -> project
    let prefix = if path = "" then "" else path + "/"
    let hint = if id = "" then "--base REV" else $"--base {id}=REV"
    let ceiling = if repo.IsNone && Repos.gitFolder project = Repos.NoGit then [ "GIT_CEILING_DIRECTORIES", "" ] else []
    let gitWith env args = Repos.runGitWith (ceiling @ env) folder ([ "-c"; "core.quotepath=false" ] @ args) limitMs
    let git args = gitWith [] args
    let commitOf (rev: string) = git [ "rev-parse"; "--verify"; "--quiet"; rev + "^{commit}" ] |> Result.map (fun s -> s.Trim())
    let givenBase, givenHead = given |> Map.tryFind id |> Option.defaultValue (None, None)
    let fail (why: string) = Error $"{label}: {why}"
    // By id first: the repo can have another path in the table now.
    let recorded =
        let idOf (e: JsonObject) = text e "id"
        let found = if repo.IsNone then None else first.Entries |> List.tryFind (fun (_, e) -> idOf e = Some id)
        found |> Option.orElseWith (fun () -> first.Entries |> List.tryFind (fun (p, _) -> p = path)) |> Option.map snd
    let verdictHead =
        let pick (f: string * string * string -> bool) = verdictHeads |> List.tryFind f |> Option.map (fun (_, _, head) -> head)
        (if repo.IsNone then None else pick (fun (i, _, _) -> i = id)) |> Option.orElseWith (fun () -> pick (fun (_, p, _) -> p = path))
    /// After an answer by file the next round starts where that one did, so that an approved file still shows what was approved.
    let kept =
        let ranges = keep |> Option.map (fun r -> r.Repos |> List.filter (fun x -> x.BaseFrom <> "")) |> Option.defaultValue []
        (if repo.IsNone then None else ranges |> List.tryFind (fun x -> x.Id = id)) |> Option.orElseWith (fun () -> ranges |> List.tryFind (fun x -> x.Path = path))
    let build (now: RepoChecks.GitNow) : Result<Part, string> =
        let head =
            match givenHead with
            | Some rev -> commitOf rev |> Result.map Some |> Result.mapError (fun _ -> $"cannot resolve '{rev}' to a commit")
            | None -> Ok now.Head
        /// Some commit, or None for "everything is new"; the rule that gave it; whether the start of the session is known.
        let baseOf (givenBase: string option) (head: string option) : Result<string option * string * bool, string> =
            let known (commit: string) (from: string) =
                commitOf commit
                |> Result.map (fun c -> Some c, from, true)
                |> Result.mapError (fun _ -> $"its history does not hold the commit {commit}, {from} (another repository was put in its place, or its history was rewritten); say where the review starts: {hint}")
            match givenBase, verdictHead, recorded |> Option.map (fun e -> e, text e "head") with
            | Some rev, _, _ -> commitOf rev |> Result.map (fun c -> Some c, ReviewStore.givenWithBase, true) |> Result.mapError (fun _ -> $"cannot resolve '{rev}' to a commit")
            | None, _, _ when kept.IsSome && kept.Value.Base = "" -> Ok(None, kept.Value.BaseFrom, kept.Value.StartKnown)
            | None, _, _ when kept.IsSome -> known kept.Value.Base kept.Value.BaseFrom |> Result.map (fun (c, from, _) -> c, from, kept.Value.StartKnown)
            | None, Some commit, _ -> known commit "where the round with the last changes_requested verdict ended"
            | None, None, Some(_, Some commit) -> known commit "where it was when the first card of the session went out"
            | None, None, Some(entry, None) when not (isNull entry["unborn"]) -> Ok(None, "it had no commit when the first card of the session went out", true)
            | None, None, _ ->
                match head, first.At |> Option.bind (fun at -> headAt folder at now.Head) with
                | None, _ -> Ok(None, "it has no commit yet", true)
                | Some _, Some None -> Ok(None, "by its reflog it had no commit when the first card of the session went out", true)
                | Some _, Some(Some commit) when (commitOf commit |> Result.isOk) -> known commit "where it was by its reflog when the first card of the session went out"
                | Some h, _ ->
                    let own = repo |> Option.bind (fun r -> r.TargetBranch)
                    let workspace = Settings.tryParseObject (Repos.manifestPath project) |> Option.bind (fun m -> match m["pr"] with :? JsonObject as pr -> text pr "target_branch" | _ -> None)
                    let names = match own with Some b -> [ b ] | None -> Option.toList workspace @ [ "main"; "master" ] |> List.distinct
                    let mergeBase (branch: string) =
                        match git [ "merge-base"; h; branch; "--" ] with
                        | Ok b when b.Trim() <> "" -> Some(Some((b.Trim().Split '\n')[0]), $"the first card of the session did not record it, so the merge base with {branch}", false)
                        | _ -> None
                    match names |> List.collect (fun b -> [ b; "origin/" + b ]) |> List.tryPick mergeBase with
                    | Some b -> Ok b
                    | None -> Error $"""the first card of the session did not record where it was, and it has no merge base with {String.Join(" or ", names)}; say where the review starts: {hint}"""
        match head |> Result.bind (fun h -> baseOf givenBase h |> Result.map (fun b -> h, b)) with
        | Error e -> fail e
        | Ok(head, (baseCommit, from, startKnown)) ->
            let workTree = givenHead.IsNone
            let ours (p: string) = repo.IsSome || not (p.StartsWith("_code_agent/", StringComparison.Ordinal) || HandoffRules.isVolatile p || (Repos.repoOf project listed p).IsSome)
            // of what git does not track
            let isOurs (p: string) = ours p && not (ReviewShown.isLeftOver p)
            let fresh = [ for (code, p) in now.Entries do if code = "??" && isOurs p then p ]
            let nested, fresh = fresh |> List.partition (fun p -> p.EndsWith '/')
            // what lay there before the session, by the marks of its first card
            let marks = recorded |> Option.map RepoChecks.marksIn |> Option.defaultValue Map.empty |> Map.filter (fun p _ -> isOurs p)
            let same (p: string) =
                match Map.tryFind p marks with
                | Some was -> Secrets.contentMark (not (was.StartsWith("size:", StringComparison.Ordinal))) (Path.Combine(folder, p)) = Some was
                | None -> false
            let older, fresh = fresh |> List.partition same
            let gone = RepoChecks.goneUntracked folder marks now.Entries
            // only the files of the workspace, or all of a repo
            let only =
                if repo.IsSome then []
                else "." :: [ for p in "_code_agent" :: [ for r in listed -> r.Path ] -> $":(exclude,literal){p}" ]
            let namesOf (text: string) = text.Split '\000' |> Array.filter (fun p -> p <> "") |> Array.toList
            let count (range: string list) = git ([ "rev-list"; "--count" ] @ range @ [ "--" ] @ only) |> Result.map (fun n -> int (n.Trim()))
            /// With a head given: how many commits, and which files, lie between it and what is on disk.
            let leftOut =
                match givenHead, head with
                | Some _, Some shown ->
                    // not what the whole package leaves out as well: a clone inside it, and what lay there before
                    let counts (code: string, p: string) = ours p && not (code = "??" && (p.EndsWith '/' || ReviewShown.isLitter p || List.contains p older))
                    let uncommitted = (now.Entries |> List.filter counts |> List.map snd) @ gone
                    // on a branch without a commit there is only what is uncommitted
                    let last = defaultArg now.Head shown
                    let committed = if shown = last then Ok [] else git ([ "diff"; "--name-only"; "-z"; "--no-renames"; "--no-ext-diff"; "--relative"; "--ignore-submodules=none"; shown; last; "--" ] @ only) |> Result.map namesOf
                    match count [ $"{shown}..{last}" ], committed with
                    | Error e, _
                    | _, Error e -> Error e
                    | Ok commits, Ok files -> Ok(commits, List.distinct (files @ uncommitted))
                | _ -> Ok(0, [])
            /// With a base given: the commits between the start this session would have had and that base, and that start.
            let skipped =
                match givenBase, baseCommit with
                | Some _, Some given ->
                    match baseOf None head with
                    | Ok(start, from, true) when start <> Some given ->
                        let earlier = match start with None -> true | Some s -> git [ "merge-base"; "--is-ancestor"; s; given ] |> Result.isOk
                        if not earlier then None
                        else
                            match count [ (match start with Some s -> $"{s}..{given}" | None -> given) ] with
                            | Ok n when n > 0 -> Some(n, start, from)
                            | _ -> None
                    // not known, or it cannot be read: --base is the way out of that
                    | _ -> None
                | _ -> None
            let compare (leftOut: int * string list) (inside: (string * RepoChecks.GitNow) list) (index: RepoChecks.IndexNow) (env: (string * string) list) : Result<Part, string> =
                let from' = match baseCommit with Some c -> Ok c | None -> git [ "hash-object"; "-t"; "tree"; "--stdin" ] |> Result.map (fun s -> s.Trim())
                match from' with
                | Error e -> Error e
                | Ok start ->
                    let range = start :: (if workTree then [] else Option.toList head)
                    let diff (what: string list) =
                        gitWith env ([ "diff"; "--no-color"; "--no-ext-diff"; "--no-textconv"; "--no-renames"; "--relative"; "--full-index"; "--submodule=short"; "--ignore-submodules=none" ] @ what @ range @ [ "--" ] @ only)
                    let hidden = Set.ofList index.Hidden
                    // git takes the blob id of a file from the index when size and time fit, and its lines from the disk: both must
                    // be of the same content
                    let cleared =
                        if not workTree then Ok()
                        else
                            diff [ "--raw"; "-z" ]
                            |> Result.bind (fun raw ->
                                let files = [ for (p, _, _) in entries raw do p ] @ [ for (code, p) in now.Entries do if code <> "??" && ours p then p ]
                                Repos.readAgain (ceiling @ env) folder (files |> List.distinct |> List.filter (hidden.Contains >> not)) limitMs)
                    let patch = cleared |> Result.bind (fun () -> diff [ "-U3"; $"--src-prefix=a/{prefix}"; $"--dst-prefix=b/{prefix}" ])
                    let raw = cleared |> Result.bind (fun () -> diff [ "--raw"; "-z" ])
                    // last, since it changes the index: what a commit of all that would hold. What git was told not to look at stays
                    // as the index has it, which is what the diff shows.
                    let content =
                        raw
                        |> Result.bind (fun raw ->
                            let files = [ for (p, _, _) in entries raw do p ] @ [ for KeyValue(p, _) in index.Staged do if ours p then p ] @ List.filter ours index.Unmerged
                            if files.IsEmpty then Ok ""
                            else
                                (if workTree then Repos.intoIndex (ceiling @ env) folder (files |> List.distinct |> List.filter (hidden.Contains >> not)) limitMs else Ok())
                                |> Result.bind (fun () -> diff ([ "--raw"; "--no-abbrev"; "-z" ] @ (if workTree then [ "--cached" ] else []))))
                    match patch, raw, content with
                    | Error e, _, _
                    | _, Error e, _
                    | _, _, Error e -> Error e
                    | Ok patch, Ok raw, Ok content ->
                        let patch = if patch = "" || patch.EndsWith '\n' then patch else patch + "\n"
                        let shown = ReviewStore.diffLocations patch
                        if workTree && not (namesIds patch [ for (_, _, after) in entries content do after ]) then Error "a file changed while its diff was made; run it again" else
                        let changed = changedOf raw
                        let names = changed |> List.map snd |> Set.ofList
                        let conflict = "it has an unsolved merge conflict; look at the file itself"
                        let staged (p: string) =
                            match index.Staged.TryFind p with
                            | Some "-" -> Some "it is staged as deleted, but the file is on disk; a commit would take the deletion"
                            | Some _ -> Some "its staged content is not the one on disk, which is what this package shows; a commit would take the staged one"
                            | None -> None
                        let both (a: string option) (b: string option) = match a, b with Some a, Some b -> Some $"{a}; {b}" | a, None -> a | None, b -> b
                        let gone = if workTree then gone |> List.filter (names.Contains >> not) else []
                        let files =
                            [ for (link, p) in changed do
                                  let full = prefix + p
                                  let what =
                                      if link then Some "a submodule: only its commit is shown, its code is not in this package"
                                      elif List.contains p index.Unmerged then Some conflict
                                      elif not (shown.ContainsKey full) then Some noLine
                                      else None
                                  full, both what (staged p)
                              // changed in the index only: the diff to the disk has nothing about them
                              for KeyValue(p, _) in index.Staged do if ours p && not (names.Contains p) then prefix + p, staged p
                              // on disk as in the base, or in neither: the diff says nothing
                              for p in index.Unmerged do if ours p && not (names.Contains p) then prefix + p, Some conflict
                              for p in gone do
                                  prefix + p, Some "deleted; git did not track it, so its content cannot be shown (it lay there before the first card of the session)" ]
                        let mixed = [ for KeyValue(p, _) in marks do if names.Contains p && not (List.contains p fresh) then prefix + p ]
                        let list (ps: string list) = RepoChecks.shown 10 ps
                        let dirtyInside =
                            [ for (path, now) in inside do
                                  match now.Entries |> List.filter (fun (code, p) -> not (code = "??" && ReviewShown.isLitter p)) with
                                  | [] -> ()
                                  | es -> $"{path} ({es.Length} file(s): {RepoChecks.shown 3 (List.map snd es)})" ]
                        let ancestor =
                            match baseCommit, head with
                            | Some b, Some h when b <> h && givenBase.IsNone -> (git [ "merge-base"; "--is-ancestor"; b; h ] |> Result.isOk)
                            | _ -> true
                        Ok
                            { Range =
                                { Id = id; Path = path; Base = defaultArg baseCommit ""; Head = defaultArg head ""; BaseFrom = from; StartKnown = startKnown
                                  WorkTree = workTree; LeftOut = (match leftOut with (0, []) -> None | (commits, files) -> Some(commits, files.Length)); Files = files.Length; Changed = List.map fst files }
                              Patch = patch
                              Files = files
                              Content = [ for (p, _, after) in entries content do p, after ]
                              NoGit = None
                              Notes =
                                [ if not ancestor then "HEAD does not follow from the base (another branch, or a rewritten history), so the diff also shows what the two lines of history do not share"
                                  if not index.Hidden.IsEmpty then
                                      let there, absent = index.Hidden |> List.filter ours |> List.partition (fun p -> File.Exists(Path.Combine(folder, p)))
                                      if not (there.IsEmpty && absent.IsEmpty) then
                                          $"{there.Length + absent.Length} file(s) are marked assume-unchanged or skip-worktree ({absent.Length} of them not on disk), so git does not look at them on disk, and the diff has only what is committed or staged of them: {list (there @ absent |> List.map (fun p -> prefix + p))}"
                                  match skipped with
                                  | Some(n, start, from) ->
                                      let was = match start with Some s -> $"{s}, {from}" | None -> from
                                      $"--base leaves out {n} commit(s) made before it: without it the diff would start earlier ({was})"
                                  | None -> ()
                                  if not dirtyInside.IsEmpty then $"""git repositories inside it hold uncommitted or new files; what they are is not in this package, look at them there: {String.Join(", ", dirtyInside)}"""
                                  if not mixed.IsEmpty then $"{mixed.Length} file(s) had uncommitted changes before the first card of the session; these are in the diff too: {list mixed}"
                                  if not older.IsEmpty then $"{older.Length} untracked file(s) lay there before the first card of the session and have not changed since; they are not in the diff: {list (older |> List.map (fun p -> prefix + p))}"
                                  match [ for (code, p) in now.Entries do if code = "??" && ours p && ReviewShown.isLeftOver p then prefix + p ] with
                                  | [] -> ()
                                  | left -> $"left out: {left.Length} leftover file(s) of a write of reins that was cut off: {list left}"
                                  if not nested.IsEmpty then $"git repositories inside it that are not in the table; their code is not in this package: {list (nested |> List.map (fun p -> prefix + p))}"
                                  if not now.Loose.IsEmpty then $"recorded as repositories of their own, but without a usable .git, so git says nothing about their files: {list (now.Loose |> List.map (fun p -> prefix + p))}"
                                  match snd leftOut with
                                  | [] -> ()
                                  | files -> $"after the given head, not in the diff: {list (files |> List.map (fun p -> prefix + p))}" ] }
            // the index as it is, before the new files are added to the copy; with a head given, commits are compared, and only
            // what git was told not to look at counts
            let index = ReviewShown.indexOf project folder now |> Result.map (fun i -> if workTree then i else { i with Staged = Map.empty; Unmerged = [] })
            // before the diff: that also makes git read the submodules
            (match RepoChecks.inside project (fun p -> repo.IsNone && not (ours (p + "/"))) judged path now, index, leftOut with
             | Error e, _, _
             | _, Error e, _
             | _, _, Error e -> Error e
             | Ok inside, Ok index, Ok leftOut when workTree -> Repos.withIndexCopy ceiling folder fresh limitMs (compare leftOut inside index)
             | Ok inside, Ok index, Ok leftOut -> (try compare leftOut inside index [] with ex -> Error ex.Message))
            |> Result.mapError (fun e -> $"{label}: its diff could not be made: {e}")
    match repo with
    | Some _ -> RepoChecks.readNow project folder |> Result.mapError (fun e -> $"{label}: {e}") |> Result.bind build
    | None ->
        match ReviewShown.rootNow project with
        | Error e -> fail e
        | Ok(Some now) -> build now
        | Ok None when givenBase.IsSome || givenHead.IsSome -> Error "the workspace folder has no git, so --base REV and --head REV mean nothing here; give them per repo: --base <id>=REV"
        | Ok None ->
            Ok
                { Range = { Id = ""; Path = ""; Base = ""; Head = ""; BaseFrom = ""; StartKnown = true; WorkTree = false; LeftOut = None; Files = 0; Changed = [] }
                  Patch = ""; Files = []; Content = []; Notes = []; NoGit = Some "it has no git, so changes of its own files are not in this package" }

let private withoutTable (project: string) : bool = let t = Repos.read project in t.Repos.IsEmpty && t.Problems.IsEmpty

/// Spec 022: in a workspace without a repo table a package shows commits only. What there is beyond `head`: not a file that lay
/// there like this, not committed, before the first card of the session.
let private afterHead (project: string) (session: string) (head: string) : Result<ReviewShown.After, string> =
    ReviewShown.afterHead project head
    |> Result.map (fun after ->
        let marks = (firstCard project session).Entries |> List.tryFind (fst >> (=) "") |> Option.map (snd >> RepoChecks.marksIn) |> Option.defaultValue Map.empty
        let asBefore (p: string) =
            match marks.TryFind p with
            | Some was -> Secrets.contentMark (not (was.StartsWith("size:", StringComparison.Ordinal))) (Path.Combine(project, p)) = Some was
            | None -> false
        { after with Uncommitted = after.Uncommitted |> List.filter (asBefore >> not); Beside = after.Beside |> List.filter (asBefore >> not) })

/// The file that hides a file from git here alone. In a linked worktree `.git` is a file, and the list lies in the main repository.
let private excludeFile (project: string) : string =
    if File.Exists(Path.Combine(project, ".git")) then "the file that git rev-parse --git-path info/exclude names" else ".git/info/exclude"

/// What to do about files that are not committed: the way out of `git add -A` for a file that is not part of the work.
let private commitThem (project: string) : string =
    $"commit what belongs to the change; for a file that does not, the human can move it, or list it in {excludeFile project}"

/// Spec 022: the files that changed while the human signed, "" for none.
let changedMeanwhile (project: string) (files: string list) : string =
    if files.IsEmpty then ""
    else $"\n  changed: {RepoChecks.shown 20 files}\nAnswer again. A file that is not part of the work and that a program keeps writing, git leaves out when it is not tracked and the human lists it in {excludeFile project} (of its own repository)"

/// Why the package would not show what the fix changed: files without a commit. None with a repo table: there it shows them.
let uncommitted (project: string) (session: string) : string option =
    if not (withoutTable project) then None
    else
        match afterHead project session "HEAD" with
        | Error e -> Some $"whether the fix of the last round is committed is not known: {e}"
        | Ok { Uncommitted = [] } -> None
        | Ok after ->
            Some $"the fix of the last round is not committed, and this workspace has no repo table, so the package would not show it: {RepoChecks.shown 20 after.Uncommitted}. Now {commitThem project}; then run it again"

/// The files that the package leaves out without a refusal. [] with a repo table: there the package itself names such things.
let beside (project: string) (session: string) : string list =
    if not (withoutTable project) then []
    else match afterHead project session "HEAD" with Ok after -> after.Beside | Error _ -> []

let notInPackage = "not committed, not in this package"

/// So many of them are named. The others are only counted, so they do not count as seen.
let private namedAtMost = 50

/// Their names for the human; None when there are none.
let shownBeside (files: string list) : string option = if files.IsEmpty then None else Some(RepoChecks.shown namedAtMost files)

let besideLineOf (files: string list) : string option = shownBeside files |> Option.map (fun names -> $"{notInPackage}: {names}")

let besideLine (project: string) (session: string) : string option = besideLineOf (beside project session)

let private besidePath (project: string) (session: string) (round: int) = Path.Combine(ReviewStore.roundDir project session round, "beside.json")

/// (path, what it held), for every time they were named.
let private besideOf (project: string) (session: string) (round: int) : Set<string * string> =
    try
        match JsonNode.Parse(File.ReadAllText(besidePath project session round)) with
        | :? JsonArray as a -> set [ for n in a do match n with :? JsonObject as o -> defaultArg (text o "path") "", defaultArg (text o "mark") "" | _ -> () ]
        | _ -> Set.empty
    with _ -> Set.empty

/// A file and what it holds; "" for a folder and for a file too large to be compared by content.
let private heldBy (project: string) (path: string) : string * string =
    match Secrets.contentMark true (Path.Combine(project, path)) with
    | Some m when not (m.StartsWith("size:", StringComparison.Ordinal)) -> path, m
    | _ -> path, ""

/// The file held this, by its hash, when the human was told that round `round` does not show it.
let wasTold (project: string) (session: string) (round: int) (path: string) (content: byte array) : bool =
    (besideOf project session round).Contains(path, (Convert.ToHexString(Security.Cryptography.SHA256.HashData content)).ToLowerInvariant())

/// Keep what these files hold at the moment their names are shown for an answer: one that is committed later as it was then
/// does not cost a round.
let noteBeside (project: string) (session: string) (round: int) (files: string list) : unit =
    if not files.IsEmpty then
        let list = JsonArray()
        for (path, mark) in Set.union (besideOf project session round) (files |> List.truncate namedAtMost |> List.map (heldBy project) |> Set.ofList) do
            let o = JsonObject()
            // the path last: after a name like api-key.md a secret scanner would read the mark as a key
            o["mark"] <- JsonValue.Create mark
            o["path"] <- JsonValue.Create path
            list.Add o
        // without it such a commit costs a round, no more
        try PathSafety.SafeFile.WriteAllText(besidePath project session round, list.ToJsonString PipelineHome.jsonOptions + "\n") with _ -> ()

/// The files the human was not told about when the answer was given, as one line. Committing one of them costs a new round.
let untoldLine (project: string) (session: string) (round: ReviewStore.Round) : string option =
    let told = besideOf project session round.Round
    match beside project session |> List.filter (fun p -> not (told.Contains(heldBy project p))) with
    | [] -> None
    | files -> Some $"{notInPackage}, and new or changed since the list was shown: {RepoChecks.shown namedAtMost files}. Committing one of them needs a new round"

/// Why nobody has seen all of it: without a repo table, a file the session has not committed, or one committed after the
/// package was made. None with a repo table, where `ReviewShown.staleness` looks.
let unseen (project: string) (session: string) (round: ReviewStore.Round) : string option =
    if not (round.Repos.IsEmpty && withoutTable project) then None
    else
        match afterHead project session round.Head with
        | Error e -> Some $"whether the package of round {round.Round} shows everything is not known: {e}"
        | Ok after ->
            let told = lazy (besideOf project session round.Round)
            let asNamed (p: string) = let held = heldBy project p in snd held <> "" && told.Value.Contains held
            let committed = after.Committed |> List.filter (asNamed >> not)
            if committed.IsEmpty && after.Uncommitted.IsEmpty then None
            else
            let parts =
                [ if not committed.IsEmpty then $"{committed.Length} file(s) committed after it: {RepoChecks.shown 10 committed}"
                  if not after.Uncommitted.IsEmpty then $"{after.Uncommitted.Length} file(s) not committed: {RepoChecks.shown 10 after.Uncommitted}" ]
            let first = if after.Uncommitted.IsEmpty then "Nobody has seen this change; " else $"Nobody has seen this change; {commitThem project}; then "
            Some $"""the package of round {round.Round} does not show everything: {String.Join("; ", parts)}. {first}run reins review open {session} again, so that the package shows it"""

/// The tree without a file, by the hash the repository at `project` uses: what a repository without a commit starts from.
let emptyTree (project: string) : string option =
    Repos.runGitWith [] project [ "hash-object"; "-t"; "tree"; "--stdin" ] 60_000 |> Result.toOption |> Option.map (fun s -> s.Trim())

/// Where HEAD was when the first card of the session went out: a commit, or `emptyTree` when there was none yet. None: that is
/// not known.
let startOf (project: string) (session: string) : string option =
    match (firstCard project session).Entries |> List.tryFind (fst >> (=) "") with
    | Some(_, entry) when not (isNull entry["unborn"]) -> emptyTree project
    | Some(_, entry) -> text entry "head"
    | None -> None

/// Why an empty package may not be approved: it holds no commit at all, and the session has made some, or nobody knows. None
/// for one that starts at the head of an earlier round that was not empty: what came before it was shown there.
let emptyFor (project: string) (session: string) (round: ReviewStore.Round) : string option =
    if not (round.Repos.IsEmpty && withoutTable project && round.Base = round.Head) || ReviewStore.lastChangesRequestedHead project session = Some round.Head then None
    else
        match startOf project session with
        | Some start when start = round.Head -> None
        | start ->
            let why = if start.IsNone then "where the session started is not known, so whether there is a change is not either" else "the session has made commits, and this package leaves them out"
            Some $"""the package of round {round.Round} is empty: {why}. Run reins review open {session} --base {defaultArg start "<commit>"}, with the commit the work started from, and look at that package"""

/// The rounds before `before` that lead to this start, the last one first, each with where it started: one that starts where an
/// earlier one ended goes on from it. None from before a round whose answer does not count. `id`: the repository, "" for the workspace itself.
let rec chain (project: string) (session: string) (before: int) (id: string) (from: string) : (int * string) list =
    let endedThere (n: int, state: ReviewStore.State) =
        match state, ReviewStore.readRound project session n with
        | ReviewStore.Counts((v, _), _), Ok r when v.Verdict = "changes_requested" && not (ReviewStore.fromEarlierRun project session n) ->
            (if r.Repos.IsEmpty then [ "", r.Base, r.Head ] else [ for x in r.Repos -> x.Id, x.Base, x.Head ])
            |> List.tryPick (fun (i, b, h) -> if i = id && h = from then Some(n, b) else None)
        | _ -> None
    let earlier = ReviewStore.rounds project session |> List.filter (fun n -> n < before) |> List.rev |> Seq.map (fun n -> n, ReviewStore.stateOf project session n)
    match earlier |> Seq.takeWhile (fun (_, state) -> not state.IsDoesNotCount) |> Seq.tryPick endedThere with
    | Some(n, earlier) -> (n, earlier) :: chain project session n id earlier
    | None -> []

/// Where the first of these rounds started.
let private chainStart (project: string) (session: string) (before: int) (id: string) (from: string) : string =
    match chain project session before id from with
    | [] -> from
    | rounds -> snd (List.last rounds)

/// Was the base of this repository given with `--base`?
let baseGiven (id: string) (round: ReviewStore.Round) : bool =
    if round.Repos.IsEmpty then round.BaseGiven else round.Repos |> List.exists (fun r -> r.Id = id && r.BaseFrom = ReviewStore.givenWithBase)

/// Spec 022: a package can start later than the session: with `--base`, or after a rewritten history. One line for the human for
/// each repository in which files changed before that start: nobody sees them in this round. Where nobody knows the start of the
/// session, one that says so, when the commit was given: an agent can give it, and can make the reflog go away. And one when the
/// answer before this round counts for nothing. [] when there is nothing to say.
let leftOutBefore (project: string) (session: string) (round: ReviewStore.Round) : string list =
    let ranges (r: ReviewStore.Round) = if r.Repos.IsEmpty then [ "", "", r.Base, r.Head ] else [ for x in r.Repos -> x.Id, x.Path, x.Base, x.Head ]
    let first = lazy (firstCard project session)
    [ yield! Option.toList (ReviewStore.notCountedBefore project session round.Round)
      for (id, path, from, _) in ranges round do
          let folder = if path = "" then project else Path.Combine(project, path)
          let git (args: string list) = Repos.runGitWith (if id = "" then [ "GIT_CEILING_DIRECTORIES", "" ] else []) folder ([ "-c"; "core.quotepath=false" ] @ args) 60_000
          let entry =
              first.Value.Entries |> List.tryFind (fun (_, e) -> id <> "" && text e "id" = Some id)
              |> Option.orElseWith (fun () -> first.Value.Entries |> List.tryFind (fst >> (=) path)) |> Option.map snd
          let start =
              match entry with
              | Some e when not (isNull e["unborn"]) -> emptyTree folder
              | Some e -> text e "head"
              | None ->
                  // the repo came into the table later, or two cards of the first second do not agree: its reflog
                  let head () = git [ "rev-parse"; "--verify"; "--quiet"; "HEAD^{commit}" ] |> Result.toOption |> Option.map (fun s -> s.Trim())
                  first.Value.At |> Option.bind (fun at -> headAt folder at (head ())) |> Option.bind (function Some commit -> Some commit | None -> emptyTree folder)
          // "": everything is new, so nothing came before it
          let earlier = if from = "" then [] else chain project session round.Round id from
          let from = match earlier with [] -> from | _ -> snd (List.last earlier)
          let given () =
              match earlier with
              | [] -> baseGiven id round
              | _ -> ReviewStore.readRound project session (fst (List.last earlier)) |> Result.map (baseGiven id) |> Result.defaultValue false
          match start with
          // from the empty tree on it is everything
          | None when from <> "" && given () && Some from <> emptyTree folder ->
              let where, named = if id = "" then "", "" else $" in {id}", id + "="
              $"not known what was left out before {from.Substring(0, min 12 from.Length)}, the commit given with --base: neither a card nor the reflog says where the session started{where}; reins review open {session} --base {named}REV with an earlier commit shows more"
          | Some start when from <> "" && start <> from ->
              // the start of the session need not be in the history of the package any more; what both have was there before
              let common = git [ "merge-base"; start; from ] |> Result.toOption |> Option.map (fun s -> s.Trim()) |> Option.defaultValue start
              let prefix = if path = "" then "" else path + "/"
              match git [ "diff"; "--name-only"; "-z"; "--no-renames"; "--no-ext-diff"; "--ignore-submodules=none"; common; from; "--" ] with
              | Error e -> $"""whether files changed between the start of the session and the start of this package{(if id = "" then "" else $" in {id}")} is not known: {e}"""
              | Ok names ->
                  match names.Split '\000' |> Array.filter (fun f -> f <> "" && not (id = "" && f.StartsWith("_code_agent/", StringComparison.Ordinal))) |> List.ofArray with
                  | [] -> ()
                  | files ->
                      let others = if common = start then "" else " (after a merge or a rebase some may be other people's)"
                      $"""changed between the start of the session and the start of this package, so not shown, or not all of it: {RepoChecks.shown 20 [ for f in files -> prefix + f ]}{others}; reins review open {session} --base {(if id = "" then "" else id + "=")}{common} shows it all"""
          | _ -> () ]

/// The files on disk that git was told not to look at and that hold something else than git has of them, in one line for the human:
/// the diff of a round shows what git has, or what the disk held when git was told so after it was made.
let private notLookedAt (project: string) : string list =
    let own = ReviewShown.isReinsOwn project
    let listed = Repos.listed project
    let edits =
        [ for r in listed do RepoChecks.hiddenEdits (fun args -> Repos.runGit (Repos.folderOf project r) args limitMs) (Repos.folderOf project r) |> Result.map (List.map (fun p -> r.Path + "/" + p)) |> Result.mapError (fun e -> $"{r.Id}: {e}")
          // the workspace itself can have no git
          if (ReviewShown.rootGit project [ "rev-parse"; "--is-inside-work-tree" ]).IsOk then
              RepoChecks.hiddenEdits (ReviewShown.rootGit project) project |> Result.map (List.filter (fun p -> not (own p || (Repos.repoOf project listed p).IsSome))) ]
    [ match edits |> List.collect (Result.defaultValue []) with
      | [] -> ()
      | files -> $"git was told not to look at files (skip-worktree or assume-unchanged) that hold something else on disk than git has of them: {RepoChecks.shown 50 files}. A package made since then shows what git has of them, and no round shows both"
      for e in edits do
          match e with
          | Error e -> $"whether git was told not to look at files that changed on disk is not known: {e}"
          | Ok _ -> () ]

/// What the commits of a round hold that no diff shows, as `ReviewPush.record` found it when the round was opened.
let private toldAtOpen (project: string) (session: string) (round: ReviewStore.Round) : string list =
    try
        match JsonNode.Parse(File.ReadAllText(Path.Combine(ReviewStore.roundDir project session round.Round, "approved.json"))) with
        | :? JsonObject as o -> (match o["told"] with :? JsonArray as a -> [ for n in a do match n with null -> () | n -> n.ToString() ] | _ -> [])
        | _ -> []
    with _ -> []

/// What there is beside the diff of a round and stops no answer.
let beyond (project: string) (session: string) (round: ReviewStore.Round) : string list =
    leftOutBefore project session round @ toldAtOpen project session round @ notLookedAt project

/// The files that are committed with other content than the disk, and a line for each repository that has some.
let private foundOtherwise (project: string) (session: string) (ranges: ReviewStore.RepoRange list) : Result<string list * string list, string> =
    // what an earlier round showed and the human did not approve is committed content too
    let ranges = [ for r in ranges -> if r.Base = "" then r else { r with Base = chainStart project session Int32.MaxValue r.Id r.Base } ]
    ReviewShown.committedOtherwise project ranges
    |> Result.mapError (fun e -> $"whether files are committed with other content than what is on disk is not known: {e}")
    |> Result.map (fun found ->
        found |> List.collect snd,
        [ for range, files in found do
              let at = if range.Path = "" then "" else $" -C {Repos.quoted range.Path}"
              let look = if range.Base = "" then "show HEAD" else $"diff {range.Base.Substring(0, min 12 range.Base.Length)} HEAD"
              $"committed with other content than what is on disk, so a push would bring what this round does not show: {RepoChecks.shown 20 files}; to look at it: git{at} {look}" ])

/// Spec 022 FR-004: the files that are committed with other content than the disk, whose content a package shows, and a line for
/// each repository that has some, for the human. None without a repo table, where a package shows commits.
let committedOtherwise (project: string) (session: string) (ranges: ReviewStore.RepoRange list) : string list * string list =
    match foundOtherwise project session ranges with
    | Error e -> [], [ e ]
    | Ok found -> found

/// Why nobody can approve a package with these parts, and what the agent does about it.
let otherwiseFault (project: string) (session: string) (ranges: ReviewStore.RepoRange list) : string option =
    match foundOtherwise project session ranges with
    | Error e -> Some $"{e}. Nothing can be approved before git gives an answer there; when it does, run reins review open {session}"
    | Ok(_, []) -> None
    | Ok(_, lines) ->
        let given = match GitEnv.leftOutOf (GitEnv.givenGitConfig ()) with "" -> "" | names -> ". " + names
        Some $"""{String.Join(". ", lines)}. Commit what is on disk (solve a merge conflict first), then run reins review open {session}. When a commit hook refuses that, or changes the files so that this comes back, no work has to be lost: copy the files out of the repository, put them back to what is committed (git restore --source=HEAD --staged --worktree <file>, or delete the ones it does not have), open the round, and show the human the copy and what the hook says{given}"""

/// What the human must know about a round before the answer, beside what changed since the last one, and the files that are
/// committed otherwise.
let toKnow (project: string) (session: string) (round: ReviewStore.Round) : string list * string list =
    let files, lines = committedOtherwise project session round.Repos
    beyond project session round @ lines, files

/// Why the round is not what is there now, or not all that would go out. None without a repo table, where `unseen` looks.
let notAsShown (project: string) (session: string) (round: ReviewStore.Round) : string option =
    match List.choose id [ ReviewShown.staleness project session round; otherwiseFault project session round.Repos ] with
    | [] -> None
    | faults -> Some(String.Join(". ", faults))

/// What is asked at the review gate and before a verdict: is all of it what the human approved? One given in arv is judged by arv,
/// which compares the files on disk with those it showed.
let approvalFault (arv: ReviewArv.Arv) (source: string) (project: string) (session: string) (round: ReviewStore.Round) : string option =
    match notAsShown project session round with
    | Some why -> Some why
    | None when source = "arv" ->
        (match ReviewArv.gate arv with
         | Ok() -> None
         | Error why -> Some $"{why}. Run reins review open {session} and reins review submit {session} again, so that the human sees what is there now")
    | None -> unseen project session round

/// Every part in the order of the table, the workspace itself last; or every reason why there is no diff.
let readAll (project: string) (session: string) (given: Given) : Result<Part list, string> =
    match (Repos.load project).Problems |> List.filter (fun p -> p.Blocks) with
    | _ :: _ as faults -> Error(String.Join("; ", [ for p in faults -> $"workspace.repos: {p.Message}" ]) + " (correct the table: reins repos list, or put the folder right)")
    | [] ->
        let listed = Repos.listed project
        let keep = ReviewStore.sameStart project session
        let heads = if keep.IsSome then [] else ReviewStore.lastChangesRequestedHeads project session
        let first = firstCard project session
        let judged = ReviewShown.judgedBy project session
        let parts = (List.map Some listed @ [ None ]) |> List.map (read project judged listed given keep heads first)
        match parts |> List.choose (function Error e -> Some e | Ok _ -> None) with
        | [] -> Ok(parts |> List.choose Result.toOption)
        | problems -> Error(String.Join("; ", problems))
