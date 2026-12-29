module Agentic.Tool.ReviewShown

// Spec 021 FR-014: is what the review package showed still what lies in the workspace?
//
// With a repo table the diff goes to the files on disk, so a change after `reins review open` that nobody commits would
// be approved unseen. `review open` therefore stores what every repo holds, and `review verdict approved` and the review
// gate compare it. Without a repo table a package shows commits, and only `afterHead` runs, for an approval.
//
// - Compared are the files, not the commits: work committed exactly as it was shown is still what was shown.
// - What `reins` itself writes in the workspace folder between the package and the gate is left out (`isReinsOwn`), and a
//   file whose content is what `reins` last wrote there, by its journal. So are the files a desktop writes into any folder.
// - What lies in the submodules and in the clones inside a repo counts too, found as `step done` finds them.
// - A round whose package shows only a part (`--head`) cannot be approved at all.
// - Nothing is written into a repo: git runs through `Repos.runGit`.

open System
open System.IO
open System.Text.Json.Nodes

let private limitMs = 60_000

/// How many files of a repo are compared by their content; the others by size and time: an edit that keeps both is not seen,
/// and a file written again as it was counts as changed.
let private maxHashed = 2000

let shownPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "shown.json")

/// git in the workspace folder; when that is a folder of a larger repository, only the `.git` above it can answer, and the
/// repo functions never ask a parent.
let private rootEnv (project: string) = match Repos.gitFolder project with Repos.NoGit -> [ "GIT_CEILING_DIRECTORIES", "" ] | _ -> []
let rootGit (project: string) (args: string list) : Result<string, string> = Repos.runGitWith (rootEnv project) project args limitMs

/// Those of `paths` that git ignores, given and returned as they stand in `folder`: a repository of the table, or None for the workspace.
let ignoredIn (project: string) (folder: string option) (paths: string list) : Result<Set<string>, string> =
    let env, at = match folder with Some f -> [], f | None -> rootEnv project, project
    Repos.runGitFed env at [ "check-ignore"; "-z"; "--stdin" ] (String.Join("", [ for p in paths -> p + "\000" ])) limitMs
    |> Result.map (fun out -> out.Split '\000' |> Set.ofArray)

/// Without a repo table the names of a round start at the top of the repository, which can be a folder above the workspace: the part
/// of them that leads to the workspace. "" else.
let above (project: string) (r: ReviewStore.Round) : string =
    if r.Repos.IsEmpty then rootGit project [ "rev-parse"; "--show-prefix" ] |> Result.map (fun s -> s.Trim()) |> Result.defaultValue "" else ""

/// The state of the workspace itself: its own repository, or the one it is a folder of. None: no git.
let rootNow (project: string) : Result<RepoChecks.GitNow option, string> =
    match Repos.gitFolder project with
    | Repos.NoGit ->
        match rootGit project [ "rev-parse"; "--verify"; "--quiet"; "HEAD^{commit}" ] with
        | Error e when e = Repos.noGit -> Error e
        | Error _ -> Ok None
        | Ok _ -> RepoChecks.readPart project (rootGit project) project |> Result.map Some
    | _ -> RepoChecks.readNow project project |> Result.map Some

/// What the index of a repository holds beside the disk; `folder` may be a folder of a larger one.
let indexOf (project: string) (folder: string) (now: RepoChecks.GitNow) : Result<RepoChecks.IndexNow, string> =
    if Repos.isGitRepository folder then RepoChecks.indexNow folder now
    else RepoChecks.indexNowBy (fun _ args -> rootGit project args) folder now

/// What a write of `reins` that was cut off left of a JSON file. Not tracked, it is no change anybody made, and it can hold keys.
let isLeftOver (path: string) : bool = PathSafety.becomes path |> Option.exists (fun p -> p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))

/// The files a desktop writes into any folder it shows, by themselves, and those. Not tracked, they are no change anybody made.
let isLitter (path: string) : bool =
    match (path.Substring(path.LastIndexOf '/' + 1)).ToLowerInvariant() with
    | ".ds_store" | "thumbs.db" | "desktop.ini" -> true
    | _ -> isLeftOver path

// ---------------------------------------------------------------------------
// The workspace's own part
// ---------------------------------------------------------------------------

/// The tracker writes its files whichever card is out.
let usesBeads (project: string) : bool =
    match Settings.tryParseObject (Repos.manifestPath project) |> Option.map (fun m -> m["tracker"]) with
    | Some(:? JsonObject as t) -> (match t["type"] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s = "beads" | _ -> false) | _ -> false)
    | _ -> false

/// Files of the workspace folder that change in normal use between the package and the gate: session files, memory, the
/// engine's run state, the page of `reins dashboard`, the tracker and the `tasks.md` rendered from it, and the dossier, which the feature owner writes
/// after the verdict (it is judged by `reins owner check`).
let isReinsOwn (project: string) : string -> bool =
    let beads = usesBeads project
    let under = [ "_code_agent/"; ".agents/memory/"; ".specify/workflows/runs/"; ".codesearch.db/" ] @ (if beads then [ ".beads/" ] else [])
    let rendered (p: string) = try Dossier.isRendered (File.ReadAllText(Path.Combine(project, p))) with _ -> false
    fun p ->
        HandoffRules.isVolatile p
        || p = ".session-ui/index.html" // `reins dashboard`
        || under |> List.exists (fun u -> p.StartsWith(u, StringComparison.Ordinal))
        || (p.StartsWith("specs/", StringComparison.Ordinal)
            && (p.EndsWith("/dossier.md", StringComparison.Ordinal) || (beads && p.EndsWith("/tasks.md", StringComparison.Ordinal) && rendered p)))

let private ignoreFile = ".gitignore"

/// `.gitignore` of the workspace without the lines `reins` adds to it: at a revision, in the index (""), or on disk (None).
let private ignoreMark (project: string) (rev: string option) : string =
    let own = Apply.ignoreEntries @ [ "_code_agent/"; ".agents/tools.status.json" ] |> List.map (fun l -> l.Trim('/')) |> Set.ofList
    let mark (text: string) =
        let lines = text.Split '\n' |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "" && not (own.Contains(l.Trim '/')))
        let hash = Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(String.Join("\n", lines)))
        "text:" + (Convert.ToHexString hash).ToLowerInvariant()
    let path = Path.Combine(project, ignoreFile)
    match rev with
    | None -> mark (if File.Exists path then File.ReadAllText path else "")
    // no such file there, or no git: as an empty one
    | Some rev -> mark (rootGit project [ "show"; "--no-textconv"; $"{rev}:./{ignoreFile}" ] |> Result.defaultValue "")

let private ignoreNow (project: string) : (string * string) list =
    [ "disk", ignoreMark project None; "index", ignoreMark project (Some ""); "head", ignoreMark project (Some "HEAD") ]

/// The disk has other lines than then, or the index or the last commit has got lines that are not those of the disk.
let private ignoreChanged (project: string) (was: JsonObject option) : bool =
    let now = ignoreNow project
    let disk = snd now.Head
    now |> List.exists (fun (place, mark) ->
        let before = was |> Option.bind (fun w -> match w[place] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None)
        before <> Some mark && (place = "disk" || mark <> disk))

// ---------------------------------------------------------------------------
// What a repository holds
// ---------------------------------------------------------------------------

type private State =
    { Head: string option
      /// Files git reports as changed, new or marked to be ignored in place -> what they hold.
      Files: Map<string, string>
      /// Those git reports as changed or new.
      Dirty: Set<string>
      /// Those of `Dirty` that are not tracked and that a desktop writes by itself.
      Litter: Set<string>
      /// The repositories inside it that were read, relative to the workspace.
      Inside: string list }

let private unknown = "unknown"

/// What lies on disk at `path`: its content and whether it can be run, or the commit of a repository.
let private markOf (hash: bool) (path: string) : string =
    try
    match Secrets.contentMark hash path with
    | Some m ->
        let runs = not (OperatingSystem.IsWindows()) && m <> "missing" && not (PathSafety.isLink path) && (File.GetUnixFileMode path).HasFlag UnixFileMode.UserExecute
        if runs then m + " x" else m
    | None when Directory.Exists path ->
        (match Repos.runGit path [ "rev-parse"; "--verify"; "--quiet"; "HEAD^{commit}" ] limitMs with
         | Ok head -> "commit:" + head.Trim()
         | Error _ -> "folder")
    | None -> unknown
    with _ -> unknown

let private withIndex (index: RepoChecks.IndexNow) (path: string) (mark: string) : string =
    let staged = match index.Staged.TryFind path with Some blob -> $" staged:{blob}" | None -> ""
    mark + staged + (if List.contains path index.Unmerged then " conflict" else "")

type private Place =
    { Id: string
      Path: string
      Folder: string
      /// The files of this repository that count.
      Covers: string -> bool
      Now: unit -> Result<RepoChecks.GitNow option, string>
      /// Names changed between two commits.
      Committed: string option -> string option -> Result<string list, string> }

let private namesIn (text: string) : string list = text.Split '\000' |> Array.filter (fun p -> p <> "") |> Array.toList

/// The listed repos and the workspace itself (id and path "").
let private places (project: string) : Place list =
    let listed = Repos.listed project
    let own = isReinsOwn project
    // of a larger repository only the files of this folder count
    let committedHere (before: string option) (head: string option) =
        if Repos.isGitRepository project then RepoChecks.committed project before head
        else
            match before, head with
            | Some b, Some h when b <> h ->
                rootGit project [ "diff"; "--name-only"; "-z"; "--relative"; "--no-renames"; "--no-ext-diff"; "--ignore-submodules=none"; b; h; "--"; "." ]
                |> Result.map namesIn
            | None, Some h -> rootGit project [ "ls-tree"; "-r"; "-z"; "--name-only"; h ] |> Result.map namesIn
            | _ -> Ok []
    [ for r in listed do
          let folder = Repos.folderOf project r
          { Id = r.Id; Path = r.Path; Folder = folder; Covers = (fun _ -> true); Now = (fun () -> RepoChecks.readNow project folder |> Result.map Some)
            Committed = RepoChecks.committed folder }
      { Id = ""; Path = ""; Folder = project; Now = (fun () -> rootNow project); Committed = committedHere
        Covers = fun p -> p <> ignoreFile && not (own p) && (Repos.repoOf project listed p).IsNone } ]

/// The state of one place with that of every repository inside it. `judged`: git may read this one without a look at its
/// config (`RepoChecks.inside`). `hashed`: compare this file by content.
let private stateOf (project: string) (place: Place) (judged: string -> bool) (hashed: string -> bool) (now: RepoChecks.GitNow) : Result<State, string> =
    let relative (path: string) = if place.Path = "" then path else path.Substring(place.Path.Length + 1)
    /// What the repository at `at` (relative to the place, "" or with a `/` at its end) holds: (file, mark, dirty, litter)
    let filesOf (at: string) (now: RepoChecks.GitNow) =
        let folder = Path.Combine(place.Folder, at)
        indexOf project folder now
        |> Result.map (fun index ->
            let covers (p: string) = place.Covers(at + p)
            let dirty = now.Entries |> List.filter (snd >> covers) |> List.distinctBy snd
            let there (p: string) = let f = Path.Combine(folder, p) in File.Exists f || Directory.Exists f || PathSafety.isLink f
            let hidden = index.Hidden |> List.filter (fun p -> covers p && there p)
            let mark (p: string) = withIndex index p (markOf (hashed (at + p)) (Path.Combine(folder, p)))
            [ for (code, p) in dirty do at + p, mark p, true, (code = "??" && isLitter p)
              for p in hidden do at + p, mark p, false, false ])
    match RepoChecks.inside project (fun p -> not (place.Covers(relative p + "/"))) judged place.Path now with
    | Error e -> Error e
    | Ok inside ->
        let read = ("", now) :: [ for (path, now) in inside -> relative path + "/", now ] |> List.map (fun (at, now) -> filesOf at now)
        match read |> List.tryPick (function Error e -> Some e | Ok _ -> None) with
        | Some e -> Error e
        | None ->
            let files = read |> List.collect (function Ok fs -> fs | Error _ -> [])
            Ok
                { Head = now.Head
                  Files = files |> List.map (fun (p, mark, _, _) -> p, mark) |> Map.ofList
                  Dirty = files |> List.choose (fun (p, _, dirty, _) -> if dirty then Some p else None) |> Set.ofList
                  Litter = files |> List.choose (fun (p, _, _, litter) -> if litter then Some p else None) |> Set.ofList
                  Inside = List.map fst inside }

let private array (items: string seq) : JsonArray = JsonArray([| for i in items -> JsonValue.Create i :> JsonNode | null |])

/// Whether git may read a repository inside another one without a look at its config: a card of the session recorded it, so
/// `step next` and `step done` read it already; or no card recorded any, and then nothing says that a step brought it.
let judgedBy (project: string) (session: string) : string -> bool =
    let all =
        [ for (_, r) in IssueLifecycle.allRuns (Runs.sessionDir project session) do
              for key in [ "first_baseline"; "dispatch_baseline" ] do
                  match r.Extra[key] with
                  | :? JsonObject as b -> yield! RepoChecks.recorded (Some b) |> Option.toList
                  | _ -> () ]
    let known = all |> Seq.collect (fun m -> m.Keys) |> Set.ofSeq
    fun path -> all.IsEmpty || known.Contains path

/// What the workspace holds now, to be stored with the package. Taken before the diff is made: a file that changes in
/// between then counts as changed.
let take (project: string) (session: string) : Result<JsonObject, string> =
    let repos = JsonArray()
    let problems = ResizeArray<string>()
    let judged = judgedBy project session
    for place in places project do
        let name = if place.Id = "" then "the workspace itself" else $"repo '{place.Id}' ({place.Path})"
        let entry = JsonObject()
        entry["id"] <- JsonValue.Create place.Id
        entry["path"] <- JsonValue.Create place.Path
        match place.Now() with
        | Error e -> problems.Add $"{name}: {e}"
        | Ok None -> repos.Add entry
        | Ok(Some now) ->
            let left = ref maxHashed
            let byContent (_: string) =
                left.Value <- left.Value - 1
                left.Value >= 0
            match stateOf project place judged byContent now with
            | Error e -> problems.Add $"{name}: {e}"
            | Ok state ->
                entry["head"] <- JsonValue.Create(defaultArg state.Head "")
                let files = JsonObject()
                for KeyValue(p, mark) in state.Files do files[p] <- JsonValue.Create mark
                entry["files"] <- files
                entry["litter"] <- array state.Litter
                entry["inside"] <- array state.Inside
                repos.Add entry
    if problems.Count > 0 then Error(String.Join("; ", problems))
    else
        let o = JsonObject()
        o["at"] <- JsonValue.Create(DateTime.UtcNow.ToString "o")
        let ignored = JsonObject()
        for (place, mark) in ignoreNow project do ignored[place] <- JsonValue.Create mark
        o[ignoreFile] <- ignored
        o["repos"] <- repos
        Ok o

// ---------------------------------------------------------------------------
// The comparison
// ---------------------------------------------------------------------------

let private str (o: JsonObject) (key: string) : string option =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

let private names (o: JsonObject) (key: string) : Set<string> =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose (function :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> Set.ofSeq
    | _ -> Set.empty

/// The mark says only the size and the time of a file, or nothing.
let private isWeak (mark: string) : bool = mark.Contains("size:", StringComparison.Ordinal) || mark.StartsWith(unknown, StringComparison.Ordinal)

let private storedFiles (was: JsonObject) : Map<string, string> =
    match was["files"] with
    | :? JsonObject as f -> [ for KeyValue(p, _) in f do match str f p with Some m -> p, m | None -> () ] |> Map.ofList
    | _ -> Map.empty

/// The code as a signature at a gate names it (spec 022 FR-019), by the same look as a review package takes: the workspace and
/// every listed repo.
type CodeNow =
    { Name: string
      Path: string
      /// None: no git; "": no commit yet.
      Head: string option
      /// What is not committed -> what it holds.
      Files: Map<string, string> }

let codeNow (project: string) (session: string) : Result<CodeNow list, string> =
    take project session
    |> Result.map (fun state ->
        [ for repo in (match state["repos"] with :? JsonArray as a -> Seq.toList a | _ -> []) do
              match repo with
              | :? JsonObject as repo ->
                  let id, path = defaultArg (str repo "id") "", defaultArg (str repo "path") ""
                  let litter = names repo "litter"
                  let ignore =
                      match state[ignoreFile] with
                      | :? JsonObject as o when id = "" && [ "disk"; "index" ] |> List.exists (fun place -> str o place <> str o "head") -> [ ignoreFile, defaultArg (str o "disk") "" + (defaultArg (str o "index") "") ]
                      | _ -> []
                  { Name = (if id = "" then "the workspace itself" else $"{id} ({path}/)")
                    Path = path
                    Head = str repo "head"
                    Files = ignore @ Map.toList (storedFiles repo |> Map.filter (fun p _ -> not (litter.Contains p))) |> Map.ofList }
              | _ -> () ])

/// A line for each: the last commit, and one hash over all that is not committed.
let codeLines (code: Result<CodeNow list, string>) : string list =
    match code with
    | Error why -> [ $"not known: {why}" ]
    | Ok code ->
        [ for c in code do
              match c.Head with
              | None -> $"no git  {c.Name}"
              | Some head ->
                  let held = String.Join('\000', [ for KeyValue(p, mark) in c.Files do yield p; yield mark ])
                  let rest = if held = "" then "all committed" else (Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes held))).ToLowerInvariant()
                  $"""{(if head = "" then "no commit" else head)}  {rest}  {c.Name}""" ]

/// The files that are not in both the same, relative to the workspace. A commit in between changes the list too.
let codeChanged (was: Result<CodeNow list, string>) (now: Result<CodeNow list, string>) : string list =
    match was, now with
    | Ok was, Ok now ->
        [ for a in was do
              for b in now do
                  if a.Path = b.Path then
                      for p in Seq.append a.Files.Keys b.Files.Keys |> Seq.distinct |> Seq.sort do
                          if a.Files.TryFind p <> b.Files.TryFind p then (if a.Path = "" then p else $"{a.Path}/{p}") ]
    | _ -> []

/// The files of one place that are not what was stored for it. `strict`: one that a desktop writes counts too.
let private changedFiles (strict: bool) (project: string) (place: Place) (was: JsonObject) : Result<string list, string> =
    match place.Now() with
    | Error e -> Error $"it cannot be read: {e}"
    | Ok None -> if (str was "head").IsNone then Ok [] else Error "it had a git repository when the package was made and has none now"
    | Ok(Some _) when (str was "head").IsNone -> Error "it had no git repository when the package was made and has one now"
    | Ok(Some now) ->
        let stored = storedFiles was
        let byContent (p: string) = match stored.TryFind p with Some m -> not (m.Contains("size:", StringComparison.Ordinal)) | None -> false
        let before = str was "head" |> Option.filter (fun h -> h <> "")
        let litterThen, insideThen = names was "litter", names was "inside"
        match stateOf project place insideThen.Contains byContent now, place.Committed before now.Head with
        | Error e, _ -> Error e
        | _, Error e -> Error e
        | Ok state, Ok committed ->
            let committed = committed |> List.filter place.Covers |> Set.ofList
            let differs (p: string) =
                match stored.TryFind p, state.Files.TryFind p with
                | None, None when not (committed.Contains p) -> false
                | a, b when not strict && not (committed.Contains p) && (a.IsNone || litterThen.Contains p) && (b.IsNone || state.Litter.Contains p) -> false
                | None, _ -> true
                // committed since, and not as on disk or not to be looked at: the commit can hold something else
                | Some a, Some b -> a <> b || a.StartsWith(unknown, StringComparison.Ordinal) || committed.Contains p
                // no change is reported any more: committed, taken back or gone
                | Some a, None -> a <> markOf (byContent p) (Path.Combine(place.Folder, p))
            Ok(Seq.concat [ stored.Keys :> seq<string>; state.Files.Keys; committed ] |> Seq.distinct |> Seq.filter differs |> Seq.sort |> Seq.toList)

/// The same without what `reins` itself wrote into the workspace folder.
let private changedIn (project: string) (at: DateTime) (place: Place) (was: JsonObject) : Result<string list, string> =
    changedFiles false project place was
    |> Result.map (fun changed ->
            if place.Id <> "" || changed.IsEmpty then changed
            else
                // content `reins` itself wrote after the package was made
                let journal = Protected.readJournal project
                let byTool (p: string) =
                    match Map.tryFind (Protected.key p) journal.Last with
                    | Some(state, written) -> written > at && state = Protected.stateOf (Path.Combine(project, p))
                    | None -> false
                changed |> List.filter (byTool >> not))

/// What a file holds now against what it held when the package of a round was made (spec 022 FR-004, FR-013).
type Since =
    | Same
    | Changed
    /// `reins` writes it itself between the package and the gate, or the workspace is a folder of a larger repository: nothing
    /// says whether it changed.
    | NotCompared
    /// Its repository cannot be compared.
    | NotKnown of string

let private storedAt (o: JsonObject) : DateTime = str o "at" |> Option.bind RunGuard.parseTime |> Option.defaultValue DateTime.MaxValue

/// `since carried project session round repo path`: `repo` is the path of the listed repo ("" for the workspace itself), `path`
/// the file relative to the workspace. Every repository is read once. `carried`: the answer decides whether an approval of that
/// round still counts in a later one, so a file that is known only by its size and time is not known, and one that `reins` or
/// a desktop wrote is a change. Without it the files are compared as `staleness` does.
let since (carried: bool) (project: string) (session: string) (round: ReviewStore.Round) : string -> string -> Since =
    let now = lazy (places project)
    let stored = lazy (try (match JsonNode.Parse(File.ReadAllText(shownPath project session round.Round)) with :? JsonObject as o -> Some o | _ -> None) with _ -> None)
    let compare (repo: string) : string -> Since =
        let place = now.Value |> List.tryFind (fun p -> p.Path = repo)
        let prefix = if repo = "" then "" else repo + "/"
        let unlike (changed: string list) (p: string) = changed |> List.exists (fun c -> c = p || c.StartsWith(p + "/", StringComparison.Ordinal))
        match place with
        | None -> fun _ -> NotKnown "it is not in the repo table now"
        | Some _ when round.Repos.IsEmpty && now.Value.Length > 1 -> fun _ -> NotKnown "the workspace had no repo table then"
        | Some _ when round.Repos.IsEmpty && not (Repos.isGitRepository project) -> fun _ -> NotCompared
        | Some place when round.Repos.IsEmpty ->
            // the package showed two commits, so anything uncommitted is not what it showed
            let was = JsonObject()
            was["head"] <- JsonValue.Create round.Head
            match changedFiles carried project { place with Covers = (fun _ -> true) } was with
            | Error e -> fun _ -> NotKnown e
            | Ok changed -> fun p -> if unlike changed p then Changed else Same
        | Some place ->
            let was =
                match stored.Value |> Option.map (fun o -> o["repos"]) with
                | Some(:? JsonArray as a) ->
                    a |> Seq.tryPick (function :? JsonObject as x when str x "id" = Some place.Id && str x "path" = Some place.Path -> Some x | _ -> None)
                | _ -> None
            match was, Repos.manifestFault project with
            | _, Some why -> fun _ -> NotKnown why
            | None, None -> fun _ -> NotKnown "nothing was stored about it when the package was made"
            | Some was, None ->
                let changed = lazy (if carried then changedFiles true project place was else changedIn project (storedAt stored.Value.Value) place was)
                let weak = if carried then storedFiles was |> Map.filter (fun _ mark -> isWeak mark) else Map.empty
                fun p ->
                    let p = if p.StartsWith(prefix, StringComparison.Ordinal) then p.Substring prefix.Length else p
                    if repo = "" && p = ignoreFile then
                        if ignoreChanged project (match stored.Value.Value[ignoreFile] with :? JsonObject as i -> Some i | _ -> None) then Changed else Same
                    elif not (place.Covers p) then NotCompared
                    else
                        match changed.Value with
                        | Error e -> NotKnown e
                        | Ok changed when unlike changed p -> Changed
                        | Ok _ when weak.ContainsKey p -> NotKnown "it is too large, or one of too many files, to be compared by content, so only its size and time are known"
                        | Ok _ -> Same
    let seen = Collections.Generic.Dictionary<string, string -> Since>()
    fun repo path ->
        match seen.TryGetValue repo with
        | true, f -> f path
        | _ ->
            let f = try compare repo with ex -> (fun _ -> NotKnown ex.Message)
            seen[repo] <- f
            f path

/// What a workspace without a repo table holds that a package up to a commit does not.
type After =
    { /// Files committed after it.
      Committed: string list
      /// Files that are not committed.
      Uncommitted: string list
      /// Not committed either, and let through: a new file in `specs/` is a document of the lane, which has a gate of its own
      /// and is often committed at the end, and an untracked folder is a repository of its own. The human is told their names.
      Beside: string list }

/// A workspace without a repo table, whose packages show the commits between two: what there is beyond `head`. What `reins`
/// writes itself, a desktop or arv does not count, and what is not committed not when it is the installation
/// (`Protected.roots`): no step may change it, and whether it is committed is up to the team.
let afterHead (project: string) (head: string) : Result<After, string> =
    match rootNow project with
    | Error e -> Error e
    | Ok None -> Ok { Committed = []; Uncommitted = []; Beside = [] }
    | Ok(Some now) ->
        let place = places project |> List.last
        let journal = lazy (Protected.readJournal project)
        let byTool (p: string) =
            match Map.tryFind (Protected.key p) journal.Value.Last with
            | Some(state, _) -> state = Protected.stateOf (Path.Combine(project, p))
            | None -> false
        let counts (p: string) = place.Covers p && not (p.StartsWith(".arv/", StringComparison.Ordinal))
        let ignoreAt = ignoreMark project
        let committedIgnore = ignoreAt (Some "HEAD")
        place.Committed (Some head) now.Head
        |> Result.map (fun committed ->
            let entries = now.Entries |> List.distinctBy snd |> List.filter (fun (code, p) -> counts p && not (code = "??" && isLitter p))
            let beside, files = entries |> List.partition (fun (code, p) -> code = "??" && (p.EndsWith '/' || p.StartsWith("specs/", StringComparison.Ordinal)))
            let asOnDisk (p: string) = not (now.Entries |> List.exists (fun (_, e) -> e = p))
            { Committed =
                [ if ignoreAt (Some head) <> committedIgnore then ignoreFile
                  yield! committed |> List.filter (fun p -> counts p && not (asOnDisk p && byTool p)) ]
              Uncommitted =
                [ if ignoreAt None <> committedIgnore || ignoreAt (Some "") <> committedIgnore then ignoreFile
                  for (_, p) in files do if not (Protected.inRoots p || byTool p) then p ]
              Beside = List.map snd beside })

/// Why the round cannot be approved: the workspace is not what its package showed. None when it is, and always None for a
/// round without a repo table in a workspace without one.
let staleness (project: string) (session: string) (round: ReviewStore.Round) : string option =
    let table = Repos.read project
    let parts = round.Repos |> List.filter (fun r -> r.LeftOut.IsSome)
    if round.Repos.IsEmpty && table.Repos.IsEmpty && table.Problems.IsEmpty then None
    elif not parts.IsEmpty then
        let left (r: ReviewStore.RepoRange) =
            let commits, files = r.LeftOut.Value
            $"""{(if r.Id = "" then "the workspace itself" else $"{r.Id} ({r.Path}/)")}: {commits} commit(s) and {files} file(s) after the given head are left out"""
        Some $"""the package of round {round.Round} showed only a part: {String.Join("; ", List.map left parts)}; run reins review open {session} again without --head, so that the package shows everything"""
    else
        let again = $"run reins review open {session} again, so that the package shows what is there now"
        let stored =
            try (match JsonNode.Parse(File.ReadAllText(shownPath project session round.Round)) with :? JsonObject as o -> Some o | _ -> None) with _ -> None
        match Repos.manifestFault project, stored with
        | Some why, _ -> Some why
        | None, None -> Some $"round {round.Round} does not say what its package showed (it was opened by an older reins, or before the workspace had a repo table); {again}"
        | None, Some o ->
            let was =
                match o["repos"] with
                | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonObject as x -> Some x | _ -> None) |> Seq.toList
                | _ -> []
            let at = storedAt o
            let now = places project
            let key (id: string) (path: string) = id, path
            let known = was |> List.map (fun x -> key (defaultArg (str x "id") "") (defaultArg (str x "path") ""), x) |> Map.ofList
            let nowKeys = now |> List.map (fun p -> key p.Id p.Path) |> Set.ofList
            let name (id: string, path: string) = if id = "" then "the workspace itself" else $"{id} ({path}/)"
            let lines =
                [ for p in now do
                      match known.TryFind(key p.Id p.Path) with
                      | None -> $"{name (p.Id, p.Path)} is in the repo table now and was not there"
                      | Some x ->
                          match changedIn project at p x with
                          | Error e -> $"{name (p.Id, p.Path)}: {e}"
                          | Ok files ->
                              let files = if p.Id = "" && ignoreChanged project (match o[ignoreFile] with :? JsonObject as i -> Some i | _ -> None) then ignoreFile :: files else files
                              if not files.IsEmpty then
                                  let prefix = if p.Path = "" then "" else p.Path + "/"
                                  $"{name (p.Id, p.Path)}: {files.Length} file(s): {RepoChecks.shown 10 (files |> List.map (fun f -> prefix + f))}"
                  for KeyValue(k, _) in known do
                      if not (nowKeys.Contains k) then $"{name k} was in the repo table and is not there now" ]
            if lines.IsEmpty then None
            else Some $"""the workspace is not what the package of round {round.Round} showed: {String.Join("; ", lines)}. Nobody has seen this change; {again}"""

/// Files of which the last commit holds something else than the disk, for the parts of a package that show the disk: a push
/// would bring what nobody was shown. What the last commit has as the start of the part is ordinary work that is not committed
/// yet. As git compares them for the package too, so a file it was told not to look at is as the index has it.
let committedOtherwise (project: string) (ranges: ReviewStore.RepoRange list) : Result<(ReviewStore.RepoRange * string list) list, string> =
    let env = match Repos.gitFolder project with Repos.NoGit -> [ "GIT_CEILING_DIRECTORIES", "" ] | _ -> []
    let filesOf (place: Place) (range: ReviewStore.RepoRange) (now: RepoChecks.GitNow) : Result<string list, string> =
        place.Committed (Option.ofObj range.Base |> Option.filter (fun b -> b <> "")) now.Head
        |> Result.bind (fun committed ->
            let asked = committed |> List.filter place.Covers |> Set.ofList
            if asked.IsEmpty then Ok []
            else
                let untracked = [ for (code, p) in now.Entries do if code = "??" && asked.Contains p then p ]
                let env = if place.Id = "" then env else []
                indexOf project place.Folder now
                |> Result.bind (fun index ->
                  Repos.withIndexCopy env place.Folder untracked limitMs (fun env ->
                    Repos.readAgain env place.Folder (Set.toList (asked - Set.ofList (index.Hidden @ untracked))) limitMs
                    |> Result.bind (fun () ->
                      // files changed inside a submodule are in no commit of this repository
                      Repos.runGitWith env place.Folder [ "-c"; "core.quotepath=false"; "diff"; "--name-only"; "-z"; "--relative"; "--no-renames"; "--no-ext-diff"; "--ignore-submodules=dirty"; "HEAD"; "--"; "." ] limitMs)))
                |> Result.map (namesIn >> List.filter asked.Contains))
        |> Result.map (fun files ->
            if place.Id <> "" then files
            else
                let at (rev: string option) = ignoreMark project rev
                let committed = at (Some "HEAD")
                // of a part without a start everything is new; no commit has this name
                let before = at (Some(if range.Base = "" then String('0', 40) else range.Base))
                if committed <> before && committed <> at None then ignoreFile :: files else files)
    let results =
        [ for place in places project do
              match ranges |> List.tryFind (fun r -> r.Id = place.Id && r.Path = place.Path) with
              | Some range when range.WorkTree ->
                  let name = if place.Id = "" then "the workspace itself" else $"{place.Id} ({place.Path}/)"
                  match place.Now() with
                  | Ok(Some now) when now.Head.IsSome ->
                      let prefix = if place.Path = "" then "" else place.Path + "/"
                      match filesOf place range now with
                      | Ok [] -> ()
                      | Ok files -> Ok(range, files |> List.map (fun f -> prefix + f))
                      | Error e -> Error $"{name}: {e}"
                  | Ok _ -> ()
                  | Error e -> Error $"{name}: {e}"
              | _ -> () ]
    match results |> List.choose (function Error e -> Some e | Ok _ -> None) with
    | [] -> Ok(results |> List.choose Result.toOption)
    | faults -> Error(String.Join("; ", faults))

/// Store what `take` read next to the package.
let store (project: string) (session: string) (round: int) (state: JsonObject) : unit =
    PathSafety.SafeFile.WriteAllText(shownPath project session round, state.ToJsonString(PipelineHome.jsonOptions) + "\n")
