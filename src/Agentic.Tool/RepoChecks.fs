module Agentic.Tool.RepoChecks

// Spec 021, step 2 (FR-010 to FR-012, FR-016): what `step next` records about the git repositories inside the workspace
// folder, and what `step done` finds changed in them: the repos of the table, and every nested repository the root (or one
// of those repos) names or records as a submodule. The workspace's own repository (the root) is read with the same
// functions, by Steps.fs.
//
// - The baseline of a card gets an object `repos` (empty when there is none):
//   repo path -> { listed, id, real, head | unborn, status, dirty, loose, shallow }. `real` is there for a linked repo only:
//   the folder its link led to. `step done` refuses when it leads to another one, or is no link any more.
// - A linked worktree of the repository around it or of a listed repo is no nested repository: another session works
//   there. Nor are the volatile folders of the hosts (`HandoffRules.volatileEntries`) a part of any repository.
// - Paths are relative to the workspace, whatever repository holds them.
// - A repository that cannot be read is a problem, never an empty answer: `baseline` refuses the dispatch, `changes`
//   returns it in `Problems`, and the caller refuses the handoff.
// - Nothing here writes: git runs through `Repos.runGit` (no optional locks, no fsmonitor, no parent repository).

open System
open System.Collections.Generic
open System.IO
open System.Text.Json.Nodes
open System.Threading.Tasks

/// Time limit of one git call.
let private gitLimitMs = 30_000

/// How many repos are read at the same time.
let private parallelRepos = 4

/// Nested repositories in nested repositories: how deep and how many are followed. More is a problem, not a pass.
let maxNesting = 5
let maxRepos = 300

/// The content of this many dirty files of a repository is hashed at dispatch; the others are known by size and time.
let private maxHashed = 2000

let private inParallel (f: 'a -> 'b) (items: 'a list) : 'b list =
    match items with
    | []
    | [ _ ] -> List.map f items
    | _ ->
        let input = List.toArray items
        let output = Array.zeroCreate input.Length
        Parallel.For(0, input.Length, ParallelOptions(MaxDegreeOfParallelism = parallelRepos), fun i -> output[i] <- f input[i]) |> ignore
        List.ofArray output

// ---------------------------------------------------------------------------
// One repository now
// ---------------------------------------------------------------------------

type GitNow =
    { /// None before the first commit.
      Head: string option
      /// (XY code, `??` for an untracked file; path relative to the repo). A nested repository ends in `/` or is a gitlink.
      Entries: (string * string) list
      /// The submodules the index records and that are checked out.
      Links: string list
      /// Those whose folder holds files and no usable `.git`: git says nothing about these files.
      Loose: string list
      /// The commits whose parents this clone does not have (`.git/shallow`).
      Shallow: string list }

/// `git status --porcelain=v2 --branch -z`. The path is the last field, so it may hold blanks and line breaks.
let parseStatus (text: string) : GitNow option =
    let rec go (records: string list) (head: string option option) (entries: (string * string) list) =
        let field (n: int) (r: string) = let parts = r.Split(' ', n) in (parts[1], parts[n - 1])
        match records with
        | [] -> head |> Option.map (fun h -> { Head = h; Entries = List.rev entries; Links = []; Loose = []; Shallow = [] })
        | r :: rest when r.StartsWith("# branch.oid ", StringComparison.Ordinal) ->
            let oid = r.Substring("# branch.oid ".Length)
            go rest (Some(if oid = "(initial)" then None else Some oid)) entries
        | r :: rest when r.StartsWith("1 ", StringComparison.Ordinal) -> go rest head (field 9 r :: entries)
        | r :: rest when r.StartsWith("u ", StringComparison.Ordinal) -> go rest head (field 11 r :: entries)
        // not asked for (--no-renames), but a rename would be its new and its old path
        | r :: old :: rest when r.StartsWith("2 ", StringComparison.Ordinal) ->
            let code, path = field 10 r
            go rest head ((code, old) :: (code, path) :: entries)
        | r :: rest when r.StartsWith("? ", StringComparison.Ordinal) -> go rest head (("??", r.Substring 2) :: entries)
        | _ :: rest -> go rest head entries
    go (text.Split('\000') |> Array.toList) None []

let private git (folder: string) (args: string list) = Repos.runGit folder args gitLimitMs

/// A path git names in `folder` that is itself a git repository (a submodule, a nested clone).
let private isNested (folder: string) (path: string) : bool =
    try
        let full = Path.Combine(folder, path.TrimEnd('/'))
        let dot = Path.Combine(full, ".git")
        Directory.Exists full && not (PathSafety.isLink full) && (Directory.Exists dot || File.Exists dot)
    with _ ->
        false

/// `isNested`, and its `.git` names a repository.
let private isRepository (folder: string) (path: string) : bool = isNested folder path && Repos.isGitRepository (Path.Combine(folder, path.TrimEnd '/'))

let private onDisk (project: string) (path: string) : string = Repos.onDisk project path

let private listedRepos (project: string) : Repos.Repo list = Repos.listed project

/// The folders whose linked worktrees are not read: the workspace and its listed repos.
let private worktreeOwners (project: string) : string list = project :: [ for r in listedRepos project -> Path.Combine(project, r.Path) ]

/// A linked worktree of the repository at `folder` or of one of `owners`.
let private isWorktree (owners: string list) (folder: string) (path: string) : bool =
    let full = Path.Combine(folder, path.TrimEnd('/'))
    File.Exists(Path.Combine(full, ".git")) && (folder :: owners |> List.exists (fun o -> Repos.isWorktreeOf o full))

/// A folder that is not empty (not a link to one).
let private holdsFiles (folder: string) : bool =
    Directory.Exists folder && not (PathSafety.isLink folder) && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries folder))

let private shallowOf (folder: string) : string list =
    match Repos.sharedGitDir folder |> Option.map (fun d -> Path.Combine(d, "shallow")) with
    | Some f when File.Exists f -> File.ReadAllLines f |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "") |> Array.toList
    | _ -> []

/// `now` with what counts of a repository: no volatile folder of a host, no linked worktree; `index` (`ls-files --stage -z`)
/// names the submodules.
let private counted (owners: string list) (folder: string) (index: string) (now: GitNow) : GitNow =
    let ours (p: string) = not (HandoffRules.isVolatile p) && not (isWorktree owners folder p)
    let links =
        index.Split '\000'
        |> Array.filter (fun e -> e.StartsWith("160000 ", StringComparison.Ordinal))
        |> Array.map (fun e -> e.Substring(e.IndexOf '\t' + 1))
        |> Array.distinct
        |> Array.filter ours
        |> Array.toList
    { now with
        Entries = now.Entries |> List.filter (fun (code, p) -> not (HandoffRules.isVolatile p) && (code <> "??" || ours p))
        Links = links |> List.filter (isRepository folder)
        Loose = links |> List.filter (fun p -> not (isRepository folder p) && holdsFiles (Path.Combine(folder, p)))
        Shallow = shallowOf folder }

/// A submodule is read on its own, so here only the commit recorded for it counts.
let private statusArgs = [ "status"; "--porcelain=v2"; "--branch"; "--no-ahead-behind"; "-z"; "--untracked-files=all"; "--ignore-submodules=dirty"; "--no-renames" ]

/// The part of a larger repository that lies in `folder`, paths relative to it. `git`: a call that may ask the repository
/// above the folder.
let readPart (project: string) (git: string list -> Result<string, string>) (folder: string) : Result<GitNow, string> =
    match git [ "rev-parse"; "--show-prefix" ], git (statusArgs @ [ "--"; "." ]), git [ "ls-files"; "--stage"; "-z" ] with
    | Error e, _, _
    | _, Error e, _
    | _, _, Error e -> Error $"git failed: {e}"
    | Ok prefix, Ok text, Ok index ->
        // git names them from the top of the repository
        let prefix = prefix.TrimEnd('\n', '\r')
        match parseStatus text with
        | None -> Error "the output of git status was not understood"
        | Some now ->
            let here = now.Entries |> List.choose (fun (code, p) -> if p.StartsWith(prefix, StringComparison.Ordinal) && p.Length > prefix.Length then Some(code, p.Substring prefix.Length) else None)
            Ok(counted (worktreeOwners project) folder index { now with Entries = here })

let private readOnce (owners: string list) (folder: string) : Result<GitNow, string> =
    if not (Repos.isGitRepository folder) then Error "it is not a git repository (any more): its .git entry is missing or names none"
    else
        // Both are empty only when git takes this very folder as the top of its working tree.
        match git folder [ "rev-parse"; "--show-cdup"; "--show-prefix" ] with
        | Error e -> Error $"git failed: {e}"
        | Ok where when where.Trim() <> "" -> Error "git takes another folder as its working tree"
        | Ok _ ->
            match Repos.runGitWarned folder statusArgs gitLimitMs, git folder [ "ls-files"; "--stage"; "-z" ] with
            | Error e, _ -> Error $"git status failed: {e}"
            | _, Error e -> Error $"git ls-files failed: {e}"
            | Ok(text, warnings), Ok index ->
                match warnings.Split '\n' |> Array.tryFind (fun l -> l.Contains "could not open directory"), parseStatus text with
                | Some unread, _ -> Error $"git {unread.Trim()} (make the folder readable, or ignore it)"
                | None, None -> Error "the output of git status was not understood"
                | None, Some now -> Ok(counted owners folder index now)

/// What git's index holds and the files on disk do not show, for a reader of a diff that goes to the disk.
type IndexNow =
    { /// Files whose staged content is not the one on disk: path -> the staged blob (`-`: staged as deleted).
      Staged: Map<string, string>
      /// Files with an unsolved merge conflict.
      Unmerged: string list
      /// Files marked assume-unchanged or skip-worktree: `git status` and `git diff` report no change in them.
      Hidden: string list }

/// `now`: `readNow` of the same repository. `git`: how git is called there.
let indexNowBy (git: string -> string list -> Result<string, string>) (folder: string) (now: GitNow) : Result<IndexNow, string> =
    let conflict (code: string) = code.Contains 'U' || code = "AA" || code = "DD"
    let there (p: string) = let f = Path.Combine(folder, p) in File.Exists f || Directory.Exists f || PathSafety.isLink f
    let named = now.Entries |> List.filter (fun (_, p) -> not (p.EndsWith '/'))
    let apart =
        named
        |> List.filter (fun (c, p) -> c <> "??" && not (conflict c) && c.Length = 2 && c[0] <> '.' && (c[1] <> '.' || (c[0] = 'D' && there p)))
        |> List.map snd
        |> Set.ofList
    let staged =
        if apart.IsEmpty then Ok Map.empty
        else
            git folder [ "ls-files"; "--stage"; "-z" ]
            |> Result.map (fun text ->
                let blobs =
                    [ for e in text.Split '\000' do
                          let tab = e.IndexOf '\t'
                          if tab > 0 && apart.Contains(e.Substring(tab + 1)) then
                              let meta = e.Substring(0, tab).Split ' '
                              e.Substring(tab + 1), meta[0] + " " + meta[1] ]
                    |> Map.ofList
                apart |> Seq.map (fun p -> p, defaultArg (blobs.TryFind p) "-") |> Map.ofSeq)
    match staged, git folder [ "ls-files"; "-v"; "-z" ] with
    | Error e, _
    | _, Error e -> Error $"git ls-files failed: {e}"
    | Ok staged, Ok tags ->
        Ok
            { Staged = staged
              Unmerged = named |> List.filter (fst >> conflict) |> List.map snd |> List.distinct
              // `S`: skip-worktree; a small letter: assume-unchanged
              Hidden = [ for e in tags.Split '\000' do if e.Length > 2 && (e[0] = 'S' || Char.IsLower e[0]) then e.Substring 2 ] }

/// Files that differ from the index although git was told not to look at them (`skip-worktree`, `assume-unchanged`): git
/// status and git diff say nothing about these. A missing one is no loss (a sparse checkout leaves files out that way).
let hiddenEdits (read: string list -> Result<string, string>) (folder: string) : Result<string list, string> =
    let names (text: string) = text.Split '\000' |> Array.filter ((<>) "") |> Array.toList
    let on (paths: string list) (args: string list) = read ([ "--literal-pathspecs" ] @ args @ [ "--" ] @ paths)
    let mark (path: string) = Path.Combine(folder, path)
    let compare (paths: string list) : Result<string list, string> =
        on paths [ "ls-files"; "-s"; "-z" ]
        |> Result.map (fun text -> names text |> List.map (fun l -> let tab = l.IndexOf '\t' in l.Substring(tab + 1), (l.Substring(0, tab).Split ' ')))
        |> Result.bind (fun index ->
            let links, files = index |> List.partition (fun (p, _) -> PathSafety.isLink (mark p))
            let changedLinks =
                [ for (p, facts) in links do
                      if facts[0] <> "120000" || (read [ "cat-file"; "blob"; facts[1] ] |> Result.toOption) <> PathSafety.linkTarget (mark p) then p ]
            if files.IsEmpty then Ok changedLinks
            else
                on (files |> List.map fst) [ "hash-object" ]
                |> Result.bind (fun text ->
                    let hashes = text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun h -> h.Trim()) |> Array.toList
                    if hashes.Length <> files.Length then Error "git hash-object did not answer for every file"
                    else Ok(changedLinks @ [ for ((p, facts), hash) in List.zip files hashes do if facts[0] = "120000" || facts[1] <> hash then p ])))
    read [ "ls-files"; "-v"; "-z" ]
    |> Result.bind (fun text ->
        names text
        |> List.filter (fun l -> l.Length > 2 && (l[0] = 'S' || Char.IsLower l[0]))
        |> List.map (fun l -> l.Substring 2)
        |> List.filter (fun p -> File.Exists(mark p) || PathSafety.isLink (mark p))
        |> List.chunkBySize 200
        |> List.fold (fun found paths -> found |> Result.bind (fun f -> compare paths |> Result.map (fun more -> f @ more))) (Ok []))

let indexNow (folder: string) (now: GitNow) : Result<IndexNow, string> = indexNowBy git folder now

/// Twice before it counts as a failure: a refusal costs an agent run, and a busy machine passes.
let private twice (f: unit -> Result<'a, string>) : Result<'a, string> =
    match f () with
    | Ok v -> Ok v
    | Error _ when (Repos.gitExecutable ()).IsNone -> Error Repos.noGit
    | Error _ -> f ()

/// The repository at `folder`, the workspace itself or one inside it.
let readNow (project: string) (folder: string) : Result<GitNow, string> =
    twice (fun () -> try readOnce (worktreeOwners project) folder with ex -> Error ex.Message)

let noGitText = "git is not on PATH, so the repositories of the workspace cannot be checked; install git or put it on PATH, then run the command again"

let private nestedIn (owners: string list) (folder: string) (paths: string list) : string list =
    paths
    // git ends the name of an untracked one with `/`; a gitlink without a usable `.git` is `Loose`
    |> List.filter (fun p -> isNested folder p && (p.EndsWith '/' || isRepository folder p) && not (HandoffRules.isVolatile p) && not (isWorktree owners folder p))
    |> List.map (fun p -> p.TrimEnd('/'))
    |> List.distinct

/// `rel` in the repo at `path` (both `/`), relative to the workspace.
let private join (path: string) (rel: string) = path + "/" + rel

let private folderOf (project: string) (path: string) = Path.Combine(project, path)

// ---------------------------------------------------------------------------
// The baseline of a card
// ---------------------------------------------------------------------------

let private str (o: JsonObject) (key: string) : string option =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

let private strs (o: JsonObject) (key: string) : string list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> Seq.toList
    | _ -> []

let private array (items: string list) : JsonArray =
    let a = JsonArray()
    for i in items do a.Add(JsonValue.Create i)
    a

/// What each of these files holds now (`Secrets.contentMark`), for a comparison at `step done`.
let marksOf (folder: string) (paths: string list) : JsonObject =
    let marks = JsonObject()
    paths
    |> List.distinct
    |> List.iteri (fun i p -> Secrets.contentMark (i < maxHashed) (Path.Combine(folder, p)) |> Option.iter (fun m -> marks[p] <- JsonValue.Create m))
    marks

/// What the baseline of any repository holds besides its commit and status.
let recordMore (o: JsonObject) (now: GitNow) : unit =
    o["loose"] <- array now.Loose
    o["shallow"] <- array now.Shallow

/// `id`: of a listed repo. It finds the entry again when the repo gets another path in the table. `real`: where the link of a
/// linked repo led when it was read.
let private entryOf (folder: string) (id: string option) (real: string option) (now: GitNow) : JsonObject =
    let o = JsonObject()
    o["listed"] <- JsonValue.Create id.IsSome
    id |> Option.iter (fun i -> o["id"] <- JsonValue.Create i)
    real |> Option.iter (fun r -> o["real"] <- JsonValue.Create r)
    match now.Head with
    | Some h -> o["head"] <- JsonValue.Create h
    | None -> o["unborn"] <- JsonValue.Create true
    o["status"] <- array (now.Entries |> List.map snd)
    o["dirty"] <- marksOf folder (now.Entries |> List.map snd)
    recordMore o now
    o

/// The repos recorded in a card's baseline: path -> entry. None when a build without repo checks dispatched the card.
let recorded (baseline: JsonObject option) : Map<string, JsonObject> option =
    match baseline |> Option.map (fun b -> b["repos"]) with
    | Some(:? JsonObject as repos) ->
        repos |> Seq.choose (fun (KeyValue(path, n)) -> match n with :? JsonObject as o -> Some(path, o) | _ -> None) |> Map.ofSeq |> Some
    | _ -> None

/// The baseline holds at least one repo.
let recordsRepos (baseline: JsonObject option) : bool = recorded baseline |> Option.exists (fun r -> not r.IsEmpty)

let private labelOf (listed: Repos.Repo list) (path: string) : string =
    match listed |> List.tryFind (fun r -> r.Path = path) with
    | Some r when r.Id <> path -> $"repo '{r.Id}' ({HandoffRules.oneLine path})"
    | Some r -> $"repo '{r.Id}'"
    | None -> $"nested git repository {HandoffRules.oneLine path}"

/// Mistakes of the table that stop no check.
let tableWarnings (project: string) : string list =
    let table = Repos.load project
    [ for p in table.Problems @ Repos.packProblems project table.Repos do
          if not p.Blocks then $"workspace.repos: {p.Message}" ]

/// The `repos` object of a card dispatched now, or every reason why there is none. `root`: the workspace's own repository
/// now; its nested repositories get an entry too, and so do those inside a listed repo.
let baseline (project: string) (root: GitNow option) : Result<JsonObject, string list> =
    let table = Repos.load project
    match table.Problems |> List.filter (fun p -> p.Blocks) with
    | _ :: _ as faults ->
        Error [ for p in faults -> $"workspace.repos: {p.Message} (correct the table: reins repos list, reins repos remove <id>, or put the folder right)" ]
    | [] when not table.Repos.IsEmpty && (Repos.gitExecutable ()).IsNone -> Error [ noGitText ]
    | [] ->
        let listed = listedRepos project
        let owners = worktreeOwners project
        let entries = JsonObject()
        let problems = ResizeArray<string>()
        let seen = HashSet<string>(StringComparer.Ordinal)
        let nested (folder: string) (now: GitNow) = nestedIn owners folder (now.Links @ (now.Entries |> List.map snd))
        let rec level (depth: int) (items: (string * string option) list) =
            match items |> List.filter (fun (path, _) -> seen.Add path) with
            | [] -> ()
            | _ when depth > maxNesting || seen.Count > maxRepos ->
                problems.Add $"more than {maxRepos} git repositories, or more than {maxNesting} levels of them inside each other, are below the workspace; ignore or move those that do not belong to it"
            | items ->
                let read =
                    items
                    |> inParallel (fun (path, id) ->
                        let folder = folderOf project path
                        // before the state is read: a link changed in between is then found at step done
                        let real = Repos.linkedFolder project path
                        match Secrets.cannotScanRepo project path with
                        | Some why -> path, Error why
                        | None -> path, readNow project folder |> Result.map (fun now -> entryOf folder id real now, nested folder now))
                for (path, r) in read do
                    match r with
                    | Ok(entry, _) -> entries[path] <- entry
                    | Error why ->
                        let fix =
                            if listed |> List.exists (fun x -> x.Path = path) then "put the repository right, or take it out of the table: reins repos remove <id>"
                            else "put the repository right, remove it, or ignore it in the repository around it"
                        problems.Add $"{labelOf listed path}: {why} ({fix})"
                level (depth + 1) [ for (path, r) in read do match r with Ok(_, inside) -> yield! inside |> List.map (fun n -> join path n, None) | Error _ -> () ]
        level 0 ((listed |> List.map (fun r -> r.Path, Some r.Id)) @ (match root with Some now -> nested project now |> List.map (fun p -> p, None) | None -> []))
        if problems.Count > 0 then Error(List.ofSeq problems) else Ok entries

/// Listed repos a recorded baseline says nothing about: the repo was added while the card was out, or an older build
/// dispatched it.
let unrecorded (project: string) (baseline: JsonObject option) : Repos.Repo list =
    let known = recorded baseline |> Option.defaultValue Map.empty |> Map.toList |> List.map (fst >> onDisk project)
    listedRepos project |> List.filter (fun r -> not (List.contains r.Path known))

// ---------------------------------------------------------------------------
// What changed since
// ---------------------------------------------------------------------------

/// The root's own view, read by the caller; None when the root has no usable git.
type RootView =
    { /// The commit of the root at dispatch; None when none was recorded.
      Base: string option
      /// Status paths at dispatch.
      Before: string list
      /// Changed by commits since, the status now with its codes, and the checked-out submodules now.
      Committed: string list
      Now: (string * string) list
      Links: string list }

/// One repository inside the workspace whose changes were read.
type RepoState =
    { /// Relative to the workspace.
      Path: string
      Listed: bool
      /// The commit it is compared with; None when everything in it is new.
      Base: string option
      Head: string option }

type Changes =
    { /// Changed, new and deleted files of every nested repository, relative to the workspace; also a file dirty at
      /// dispatch whose content changed since.
      Files: string list
      /// Those of `Files` git does not track.
      Untracked: Set<string>
      /// For the secret scan only: untracked at dispatch and changed again (a log that grows), and files of which it is not
      /// known whether the step changed them.
      Unsure: string list
      /// Files of `Files` whose name cannot be passed on as a path (a backslash outside Windows, bytes that are no UTF-8):
      /// they could not be scanned.
      BadNames: string list
      Repos: RepoState list
      /// Repositories that could not be checked, each with the reason.
      Problems: Problem list }

/// `Listed`: the repo is in the table, so taking it out is a way on.
and Problem = { Text: string; Listed: bool }

/// A name that cannot be passed on as a path: `BadNames`.
let isBadName (path: string) : bool = path.Contains '\uFFFD' || (path.Contains '\\' && not (OperatingSystem.IsWindows()))

let noChanges: Changes = { Files = []; Untracked = Set.empty; Unsure = []; BadNames = []; Repos = []; Problems = [] }

type private Base =
    | Recorded of JsonObject
    /// The commit the repository around it recorded for it at dispatch; None: it did not exist then.
    | Commit of string option
    | Unknown of string

type private Item =
    { ItemPath: string
      ItemListed: bool
      ItemBase: Base
      /// The repository around it does not track it.
      Foreign: bool }

type private Read =
    { State: RepoState
      /// Relative to the repo.
      Changed: string list
      New: Set<string>
      Doubt: string list
      Around: RootView }

let private nul (text: string) = text.Split('\000') |> Array.filter (fun s -> s <> "") |> Array.toList

let private short (commit: string) = commit.Substring(0, min 7 commit.Length)

/// Names changed between the baseline commit and HEAD.
let committed (folder: string) (baseCommit: string option) (head: string option) : Result<string list, string> =
    let all (commit: string) = git folder [ "ls-tree"; "-r"; "-z"; "--name-only"; "--full-tree"; commit ] |> Result.map nul
    match baseCommit, head with
    | None, None -> Ok []
    | Some b, Some h when b = h -> Ok []
    | None, Some h -> all h
    | Some b, _ ->
        match git folder [ "cat-file"; "-e"; b + "^{commit}" ] with
        | Error _ -> Error $"it does not contain the commit {short b} the card was dispatched on (another repository was put in its place, or its history was removed)"
        | Ok _ ->
            match head with
            | None -> all b
            | Some h -> git folder [ "diff"; "--name-only"; "-z"; "--no-renames"; "--no-ext-diff"; "--ignore-submodules=none"; b; h; "--" ] |> Result.map nul

/// Submodule folders that lost their `.git` since dispatch, as problems. `before`: the baseline.
let looseProblems (before: JsonObject) (now: GitNow) : string list =
    let was = strs before "loose"
    [ for p in now.Loose do
          // no list: a baseline of an older build
          if not (isNull before["loose"]) && not (List.contains p was) then
              $"{HandoffRules.oneLine p} is recorded as a repository of its own, but its folder holds files and no usable .git, so git says nothing about them (bring its .git back, or empty the folder)" ]

/// Why commits of the step cannot be seen: `.git/shallow` names one of them, so what lies before it is missing. (`git fetch
/// --unshallow` and a boundary in older history hide none.)
let cutShort (folder: string) (before: JsonObject) (baseCommit: string option) (now: GitNow) : string option =
    match before["shallow"], now.Head with
    | :? JsonArray, Some head ->
        match now.Shallow |> List.except (strs before "shallow") with
        | [] -> None
        | added ->
            let range = match baseCommit with Some b -> $"{b}..{head}" | None -> head
            match git folder [ "-c"; "core.commitGraph=false"; "rev-list"; range; "--" ] with
            | Error e -> Some $"its new commits could not be read: {e}"
            | Ok text ->
                let own = text.Split '\n' |> Set.ofArray
                if added |> List.exists own.Contains then
                    Some "its history was cut short inside the commits made since the card was dispatched (.git/shallow), so not all of them can be scanned; git fetch --unshallow brings them back"
                else None
    | _ -> None

/// Which files dirty at dispatch have another content now: (changed, not known), relative to `folder`. A tracked one counts
/// as changed; one that git does not track is only scanned. `marks`: `marksOf` at dispatch. `table`: the workspace has a
/// repo table, and then a file git did not track and that is gone counts as changed: git itself says nothing about it.
let private changedAgain (table: bool) (folder: string) (marks: Map<string, string>) (now: (string * string) list) : string list * string list =
    let codes = now |> List.map (fun (c, p) -> p, c) |> Map.ofList
    let judged =
        [ for KeyValue(p, was) in marks do
              let mark = Secrets.contentMark (not (was.StartsWith("size:", StringComparison.Ordinal))) (Path.Combine(folder, p))
              if mark <> Some was then
                  match mark, Map.tryFind p codes with
                  | None, _
                  | _, Some "??" -> p, false
                  | Some "missing", None when not table -> ()
                  | _ -> p, true ]
    let changed, unsure = judged |> List.partition snd
    List.map fst changed, List.map fst unsure

/// The files of `marks` (`marksOf` at dispatch) that git did not track and that are gone: no status and no diff names them.
let goneUntracked (folder: string) (marks: Map<string, string>) (now: (string * string) list) : string list =
    let named = now |> List.map snd |> Set.ofList
    [ for KeyValue(p, was) in marks do
          if was <> "missing" && not (named.Contains p) && Secrets.contentMark false (Path.Combine(folder, p)) = Some "missing" then p ]

/// The marks a baseline (of the root or of a repo) recorded.
let marksIn (entry: JsonObject) : Map<string, string> =
    match entry["dirty"] with
    | :? JsonObject as d -> d |> Seq.choose (fun (KeyValue(p, _)) -> str d p |> Option.map (fun h -> p, h)) |> Map.ofSeq
    | _ -> Map.empty

/// The programs a repository's own config gives git to run on files when it is read.
let private programsOf (folder: string) : Result<string list, string> =
    let names (args: string list) =
        git folder ([ "config" ] @ args @ [ "--includes"; "--name-only"; "--list"; "-z" ])
        |> Result.map (fun text -> nul text |> List.filter (fun n -> n = "core.fsmonitor" || n.StartsWith("filter.", StringComparison.Ordinal)))
    let ofWorktree =
        match Repos.gitDirOf folder |> Option.map (fun d -> Path.Combine(d, "config.worktree")) with
        | Some f when File.Exists f -> names [ "--file"; f ]
        | _ -> Ok []
    match names [ "--local" ], ofWorktree with
    | Ok a, Ok b -> Ok(List.distinct (a @ b))
    | Error e, _
    | _, Error e -> Error e

/// Why git must not run in a repository nobody has judged yet: `git status` runs the filters of the repository it reads.
let private programsFault (folder: string) : string option =
    match programsOf folder with
    | Ok [] -> None
    | Ok names -> Some $"""its own config names programs git would run on its files ({String.Join(", ", names)}); take the settings or the repository away"""
    | Error e -> Some $"git failed: {e}"

/// The git repositories below the one at `path` ("" is the workspace itself), at any depth and with what they hold now: the
/// submodules it records and the clones it does not track, found as `baseline` and `changes` find them. `now`: that
/// repository now. `skip`: one that is read elsewhere or does not count. `judged`: one git may read without a look at its
/// config first. Paths are relative to the workspace. One that cannot be read is an error.
let inside (project: string) (skip: string -> bool) (judged: string -> bool) (path: string) (now: GitNow) : Result<(string * GitNow) list, string> =
    let owners = worktreeOwners project
    let below (path: string) (now: GitNow) =
        nestedIn owners (if path = "" then project else folderOf project path) (now.Links @ (now.Entries |> List.map snd))
        |> List.map (fun p -> if path = "" then p else join path p)
        |> List.filter (skip >> not)
    let rec level (depth: int) (found: (string * GitNow) list) (paths: string list) =
        match paths with
        | [] -> Ok(List.rev found)
        | _ when depth > maxNesting || found.Length + paths.Length > maxRepos ->
            Error $"more than {maxRepos} git repositories, or more than {maxNesting} levels of them inside each other, are below it; ignore or move those that do not belong to it"
        | _ ->
            let read =
                paths
                |> inParallel (fun p ->
                    let folder = folderOf project p
                    match (if judged p then None else programsFault folder) with
                    | Some why -> p, Error $"no card has recorded it, and {why}"
                    | None -> p, readNow project folder)
            match read |> List.choose (fun (p, r) -> match r with Error e -> Some $"nested git repository {HandoffRules.oneLine p}: {e}" | Ok _ -> None) with
            | [] ->
                let read = read |> List.choose (fun (p, r) -> match r with Ok now -> Some(p, now) | Error _ -> None)
                level (depth + 1) (List.rev read @ found) [ for (p, now) in read do yield! below p now ]
            | problems -> Error(String.Join("; ", problems))
    level 1 [] (below path now)

/// Why the folder at the place of a repo is not the one the card was dispatched on: a link that is new, gone or leads to
/// another folder now. A baseline of an older build holds no link, and in it none could be listed. A linked repo that was
/// taken out of the table has no consent any more, and its files could not be scanned.
let private movedFault (project: string) (item: Item) (entry: JsonObject) : string option =
    let same (a: string) (b: string) = PathSafety.isUnder a b && PathSafety.isUnder b a
    match str entry "real", Repos.linkedFolder project item.ItemPath with
    | None, None -> None
    | None, Some now -> Some $"it is a link to {now} now, and it was none when the card was dispatched"
    | Some was, None -> Some $"it was a link to {was} when the card was dispatched, and it is no link to a folder now"
    | Some was, Some now when not (same was now) -> Some $"its link led to {was} when the card was dispatched, and it leads to {now} now"
    | Some was, Some _ when not item.ItemListed -> Some $"it is a link to {was} and was taken out of the table after the card was dispatched"
    | Some _, Some _ -> None

let private readItem (table: bool) (project: string) (owners: string list) (item: Item) : Result<Read, string> =
    let folder = folderOf project item.ItemPath
    let recordedHead, before, dirty =
        match item.ItemBase with
        | Recorded o ->
            str o "head",
            strs o "status",
            marksIn o
        | Commit c -> c, [], Map.empty
        | Unknown _ -> None, [], Map.empty
    let refused =
        match item.ItemBase with
        | Unknown why -> Some why
        | Recorded o when recordedHead.IsNone && isNull o["unborn"] -> Some "the baseline recorded for it at dispatch cannot be used"
        // A folder swapped for a link, or a link that leads elsewhere now, would show the files of another place.
        | Recorded o when (movedFault project item o).IsSome -> movedFault project item o
        | _ when item.ItemListed -> Repos.pathFault project item.ItemPath
        // git status runs the filters of the repository it reads: not those of one the step brought.
        | Commit _ when Repos.isGitRepository folder ->
            programsFault folder |> Option.map (fun why -> if why.StartsWith("git failed", StringComparison.Ordinal) then why else $"it appeared after the card was dispatched, and {why}")
        | _ -> None
    match refused with
    | Some why -> Error why
    | None ->
    twice (fun () ->
        match readOnce owners folder with
        | Error e -> Error e
        | Ok now ->
            let hidden =
                match item.ItemBase with
                | Recorded o -> looseProblems o now @ Option.toList (cutShort folder o recordedHead now)
                | _ ->
                    let nothing = JsonObject()
                    nothing["loose"] <- JsonArray()
                    looseProblems nothing now
            match hidden, committed folder recordedHead now.Head with
            | why :: _, _ -> Error why
            | _, Error e -> Error e
            | [], Ok names ->
                let names = names |> List.filter (HandoffRules.isVolatile >> not)
                let was = Set.ofList before
                let paths = now.Entries |> List.map snd
                let again, unsure = changedAgain table folder dirty now.Entries
                Ok
                    { State = { Path = item.ItemPath; Listed = item.ItemListed; Base = recordedHead; Head = now.Head }
                      Changed = names @ (paths |> List.filter (fun p -> not (was.Contains p))) @ again |> List.distinct
                      New =
                        (if item.Foreign then Set.ofList (names @ paths)
                         else now.Entries |> List.filter (fun (c, _) -> c = "??") |> List.map snd |> Set.ofList)
                      Doubt = unsure @ (paths |> List.filter (fun p -> was.Contains p && not (dirty.ContainsKey p) && not (isNested folder p)))
                      Around = { Base = recordedHead; Before = before; Committed = names; Now = now.Entries; Links = now.Links } })

/// The commit the repository at `folder` recorded for its nested repository at `path` in `baseCommit`.
let private gitlinkOf (folder: string) (baseCommit: string option) (path: string) : Base =
    match baseCommit with
    | None -> Commit None
    | Some b ->
        match twice (fun () -> git folder [ "--literal-pathspecs"; "ls-tree"; "-z"; "--full-tree"; b; "--"; path ]) with
        | Error e -> Unknown $"the commit recorded for it at dispatch could not be read: {e}"
        | Ok text ->
            match (text.Split('\t')[0]).Split(' ') with
            | [| "160000"; "commit"; commit |] -> Commit(Some commit)
            | _ -> Commit None

/// Everything that changed inside the repos of the table, the repos the baseline records (also one taken out of the table
/// since) and every nested repository the root or one of those names now. `baseline` is the `dispatch_baseline` of the run.
/// `untouchable`: a repository (its path) git must not read because what it runs there was changed; the caller refuses for it.
/// A card of a build without these checks, in a workspace without a table, is judged as that build did: nothing here.
let changes (project: string) (baseline: JsonObject option) (untouchable: string -> bool) (root: RootView option) : Changes =
    let listed = listedRepos project
    match listed, recorded baseline with
    | [], None -> noChanges
    | _, before ->
    let known = before |> Option.defaultValue Map.empty |> Map.toList |> List.map (fun (path, o) -> onDisk project path, o) |> Map.ofList
    let owners = worktreeOwners project
    let isListed (path: string) = listed |> List.exists (fun r -> r.Path = path)
    let seen = HashSet<string>(StringComparer.Ordinal)
    let reads = ResizeArray<Read>()
    let problems = ResizeArray<Problem>()
    /// Nested repositories named by the repository at `path` ("" = the root) that are not read yet.
    let nestedOf (path: string) (view: RootView) : Item list =
        let folder = if path = "" then project else folderOf project path
        let here (p: string) = if path = "" then p else join path p
        let before = view.Before |> List.map (fun p -> p.TrimEnd('/')) |> Set.ofList
        let untracked = view.Now |> List.filter (fun (c, _) -> c = "??") |> List.map (fun (_, p) -> p.TrimEnd('/')) |> Set.ofList
        nestedIn owners folder (view.Links @ view.Committed @ (view.Now |> List.map snd))
        |> List.filter (fun p -> not (seen.Contains(here p)))
        |> List.map (fun p ->
            { ItemPath = here p
              ItemListed = false
              Foreign = untracked.Contains p
              ItemBase =
                if before.Contains p then Unknown "it had changes when the card was dispatched, and what they were was not recorded (for example by an older reins)"
                else gitlinkOf folder view.Base p })
    let rec level (depth: int) (items: Item list) =
        match items |> List.filter (fun i -> seen.Add i.ItemPath && not (untouchable i.ItemPath)) with
        | [] -> ()
        | _ when depth > maxNesting || seen.Count > maxRepos ->
            problems.Add { Text = $"more than {maxRepos} git repositories, or more than {maxNesting} levels of them inside each other, are below the workspace, so not all of them could be checked"; Listed = false }
        | items ->
            let read = items |> inParallel (fun i -> i, (try readItem (not listed.IsEmpty) project owners i with ex -> Error ex.Message))
            for (i, r) in read do
                match r with
                | Ok x -> reads.Add x
                | Error why -> problems.Add { Text = $"{labelOf listed i.ItemPath}: {why}"; Listed = isListed i.ItemPath }
            level (depth + 1) [ for (_, r) in read do match r with Ok x -> yield! nestedOf x.State.Path x.Around | Error _ -> () ]
    let first =
        [ for r in listed do
              { ItemPath = r.Path
                ItemListed = true
                Foreign = false
                ItemBase =
                  match Map.tryFind r.Path known with
                  | Some o -> Recorded o
                  | None -> Unknown "no baseline was recorded for it at dispatch (it was added to the table while the card was out, or the card is from an older reins)" }
          for KeyValue(path, o) in known do
              // One that was not listed and is gone or lost its .git: the repository around it judges what is left.
              let wasListed = match o["listed"] with :? JsonValue as v -> (v.GetValueKind() = Text.Json.JsonValueKind.True) | _ -> false
              if not (isListed path) && (wasListed || Repos.isGitRepository (folderOf project path)) then
                  { ItemPath = path; ItemListed = false; Foreign = false; ItemBase = Recorded o } ]
    // The listed and recorded ones are known before the root names any, so the root's own entry for one adds nothing.
    if not first.IsEmpty && (Repos.gitExecutable ()).IsNone then { noChanges with Problems = [ { Text = noGitText; Listed = false } ] }
    else
    level 0 first
    root |> Option.iter (fun view -> level 1 (nestedOf "" view))
    let all (f: Read -> string seq) = [ for r in reads do for p in f r do join r.State.Path p ]
    let files = all (fun r -> r.Changed) |> List.distinct
    let paths = reads |> Seq.map (fun r -> r.State.Path) |> Set.ofSeq
    { Files = files |> List.filter (fun p -> not (paths.Contains(p.TrimEnd('/'))) || not (files |> List.exists (fun f -> f.StartsWith(p.TrimEnd('/') + "/", StringComparison.Ordinal) && f <> p)))
      Untracked = all (fun r -> r.New) |> Set.ofList
      Unsure = all (fun r -> r.Doubt) |> List.distinct
      BadNames = files |> List.filter isBadName
      Repos = reads |> Seq.map (fun r -> r.State) |> Seq.toList
      Problems = List.ofSeq problems }

/// The root's changed paths without its entries for nested repositories whose files are in `c`. An entry stays when no file
/// inside changed: then only the commit recorded for the repository moved, and that is a change of the root.
let withoutNested (c: Changes) (rootPaths: string list) : string list =
    let read = c.Repos |> List.map (fun r -> r.Path) |> Set.ofList
    rootPaths
    |> List.filter (fun p ->
        let path = p.TrimEnd('/')
        not (read.Contains path && c.Files |> List.exists (fun f -> f.StartsWith(path + "/", StringComparison.Ordinal))))

/// The repository of `c` that holds a workspace-relative path (the innermost one), with the path inside it.
let holding (c: Changes) (path: string) : (RepoState * string) option =
    c.Repos
    |> List.filter (fun r -> path.StartsWith(r.Path + "/", StringComparison.Ordinal))
    |> List.sortByDescending (fun r -> r.Path.Length)
    |> List.tryHead
    |> Option.map (fun r -> r, path.Substring(r.Path.Length + 1))

/// The text of a file at the baseline commit of the repository that holds it; None when it did not exist there.
let baselineText (project: string) (repo: RepoState) (rel: string) : string option =
    repo.Base
    |> Option.bind (fun b -> git (folderOf project repo.Path) [ "show"; "--no-ext-diff"; "--no-textconv"; $"{b}:{rel}" ] |> Result.toOption)

/// A path that is a git repository of its own and is not among those read.
let notRead (project: string) (c: Changes) (path: string) : bool =
    isNested project path && not (c.Repos |> List.exists (fun r -> r.Path = path.TrimEnd('/')))

// ---------------------------------------------------------------------------
// Which repos a card works in
// ---------------------------------------------------------------------------

/// Q9 (IO): a declared entry with its literal folder part resolved through in-project links (the wildcard tail and a
/// trailing `/` kept). In a linked repo the links are followed below its real folder, and the path keeps the place of the repo in
/// front. An entry that leaves the project or that repo, or cannot be resolved, is returned normalised as it was.
let canonicalEntry (project: string) : string -> string =
    let linked = lazy (Repos.linked project)
    fun entry ->
    let n = HandoffRules.normalizePath entry
    try
        let trail = if n.EndsWith("/") then "/" else ""
        let segs = n.TrimEnd('/').Split('/')
        let literal = segs |> Array.takeWhile (fun s -> not (s.Contains('*') || s.Contains('?') || s.Contains('[')))
        if literal.Length = 0 then n
        else
            let held = Repos.heldByLink project linked.Value (String.Join('/', literal))
            let rootReal = match held with Some(l, _) -> l.Real | None -> PathSafety.realPath project
            let start = match held with Some(l, rest) -> Path.Combine(l.Real, rest) | None -> Path.Combine(Array.append [| project |] literal)
            let real = PathSafety.onDiskCase (PathSafety.realPath start)
            if not (PathSafety.isUnder rootReal real) then n
            else
                let relReal =
                    match held with
                    | Some(l, _) -> Repos.throughLink [ l ] real |> Option.defaultValue n
                    | None -> Path.GetRelativePath(PathSafety.onDiskCase rootReal, real).Replace('\\', '/')
                let tail = segs |> Array.skip literal.Length
                String.Join("/", Array.append [| relReal |] tail) + trail
    with _ -> n

/// The listed repos a set of declared entries names files in, and the one function that answers this (FR-006): a file, a
/// folder and a pattern inside a repo name that repo; a folder or a pattern above repos (`apps/`, `*/src/**`) names every
/// repo it reaches. Links inside the workspace are followed; names compare as `HandoffRules.pathKey`.
let reposOfEntries (project: string) (listed: Repos.Repo list) (entries: string list) : Repos.Repo list =
    let names (entry: string) (r: Repos.Repo) =
        let e = (HandoffRules.normalizePath entry).TrimEnd('/').Split('/')
        let p = r.Path.Split('/')
        let wild (s: string) = s.Contains '*' || s.Contains '?'
        let rec go (i: int) =
            if i = p.Length then true
            elif i >= e.Length then true // a folder that holds the repo
            // A `**` before the repo's own depth reaches into every repo below what stands before it.
            elif e[i].Contains "**" then
                let before = e[i].Substring(0, e[i].IndexOfAny [| '*'; '?' |])
                (HandoffRules.pathKey (String.Join("/", p[i..]))).StartsWith(HandoffRules.pathKey before, StringComparison.Ordinal)
            elif wild e[i] then HandoffRules.globMatch e[i] p[i] && go (i + 1)
            else HandoffRules.pathKey e[i] = HandoffRules.pathKey p[i] && go (i + 1)
        go 0
    if listed.IsEmpty then []
    else
        let entries = entries |> List.map (canonicalEntry project)
        listed |> List.filter (fun r -> entries |> List.exists (fun e -> names e r))

/// Uncommitted files of a repo as the baseline taken now records them, relative to the workspace.
let uncommitted (project: string) (repos: JsonObject option) (repo: Repos.Repo) : string list =
    let path = onDisk project repo.Path
    match repos |> Option.map (fun o -> o[path]) with
    | Some(:? JsonObject as entry) -> strs entry "status" |> List.map (fun p -> join path p)
    | _ -> []

/// A bounded list for a message: at most `n` names, one line each.
let shown (n: int) (paths: string list) : string =
    let text = String.Join(", ", paths |> List.truncate n |> List.map HandoffRules.oneLine)
    if paths.Length > n then $"{text} and {paths.Length - n} more" else text
