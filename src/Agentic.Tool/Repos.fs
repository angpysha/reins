module Agentic.Tool.Repos

// The workspace repo table (spec 021, FR-001 to FR-004): one reins install in the folder that holds several git
// repositories. `pipeline.manifest.json` lists them under `workspace.repos[]`; without that key the workspace is one
// repo, the folder itself, and nothing here has an effect.
//
// Reading is tolerant: a bad entry is a problem message, never an exception. Nothing in this module writes into a repo
// (FR-003): `add` and `remove` change the manifest only, detection reads folder names and `.git` entries, and the git
// state is read with `--no-optional-locks`. The one exception is `add --hook` (decision D2): it writes the pre-commit
// secret hook the human asked for, through functions the caller passes in (`HookTools`, Secrets.fs compiles later). Git
// itself writes through `writeGit`, for the worktrees of a session copy (Worktree.fs).

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

type Repo =
    { Id: string
      /// Relative to the workspace, `/` separators, no trailing slash.
      Path: string
      Role: string option
      Packs: string list
      /// Commands and target branch: None = the workspace's own value applies.
      Build: string option
      Test: string option
      Format: string option
      DependsOn: string list
      TargetBranch: string option }

type Problem =
    { /// Id of the repo it is about; None for the table as a whole or an entry without a usable id.
      Repo: string option
      Message: string
      /// The repo cannot be found or read as the table names it, so the checks of `step next` cannot cover it. Else the
      /// entry is wrong in something no check needs (an unknown `depends_on`, a bad id): a warning.
      Blocks: bool }

type Table = { Repos: Repo list; Problems: Problem list }

let private problem (repo: string option) (message: string) : Problem = { Repo = repo; Message = message; Blocks = false }
let private fault (repo: string option) (message: string) : Problem = { Repo = repo; Message = message; Blocks = true }

// ---------------------------------------------------------------------------
// Reading `workspace.repos[]`
// ---------------------------------------------------------------------------

/// Lower-case letters, digits and `-`, at most 40 characters: a URL segment as it is, and never `.`, the id the
/// dashboard gives an install without a table.
let private idRx = Regex(@"^[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant)

let isValidId (id: string) : bool = idRx.IsMatch id

/// Why `path` cannot be the path of a repo, by its text alone (`\` counts as a separator); None when it can.
let pathProblem (path: string) : string option =
    let p = path.Replace('\\', '/')
    let segments = p.Split('/')
    if String.IsNullOrWhiteSpace p then Some "path is empty"
    elif p |> Seq.exists Char.IsControl then Some "path holds a control character"
    elif p.StartsWith('/') || p = "~" || p.StartsWith("~/", StringComparison.Ordinal) || Regex.IsMatch(p, "^[A-Za-z]:") then
        Some $"path '{path}' is absolute; give it relative to the workspace"
    elif segments |> Array.contains ".." then Some $"path '{path}' leaves the workspace"
    elif segments |> Array.forall (fun s -> s = "" || s = ".") then Some $"path '{path}' is the workspace itself"
    else None

let private normalizeRel (path: string) : string =
    String.Join('/', path.Replace('\\', '/').Split('/') |> Array.filter (fun s -> s <> "" && s <> "."))

let private absolute (root: string) (rel: string) : string =
    Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)))

let private tryString (n: JsonNode | null) : string option =
    match n with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> Option.ofObj s
        | _ -> None
    | _ -> None

let private parseEntry (index: int) (node: JsonNode | null) : Repo option * Problem list =
    let where = $"workspace.repos[{index}]"
    match node with
    | :? JsonObject as o ->
        let id = tryString o["id"] |> Option.map (fun s -> s.Trim()) |> Option.filter (fun s -> s <> "")
        let label = match id with Some i -> $"repo '{i}'" | None -> where
        let problems = ResizeArray<Problem>()
        let add message = problems.Add(problem id $"{label}: {message}")
        let text (key: string) : string option =
            match o[key] with
            | null -> None
            | n ->
                match tryString n with
                | Some s when String.IsNullOrWhiteSpace s -> None
                | Some s -> Some(s.Trim())
                | None ->
                    add $"{key} must be a string"
                    None
        let texts (key: string) : string list =
            match o[key] with
            | null -> []
            | :? JsonArray as a ->
                let items = a |> Seq.map tryString |> Seq.toList
                if items |> List.exists Option.isNone then add $"{key} must hold strings only"
                items |> List.choose (fun s -> s) |> List.map (fun s -> s.Trim()) |> List.filter (fun s -> s <> "") |> List.distinct
            | _ ->
                add $"{key} must be a list of strings"
                []
        if id.IsNone then add "id is missing or not a string"
        let path = text "path"
        if path.IsNone && (isNull o["path"] || (tryString o["path"]).IsSome) then add "path is missing"
        match id, path with
        | Some i, Some p ->
            let role = text "role"
            if role |> Option.exists (fun r -> r.Contains('\n') || r.Contains('\r')) then add "role must be one line"
            let repo =
                { Id = i
                  Path = (if (pathProblem p).IsNone then normalizeRel p else p)
                  Role = role
                  Packs = texts "packs"
                  Build = text "build"
                  Test = text "test"
                  Format = text "format"
                  DependsOn = texts "depends_on"
                  TargetBranch = text "target_branch" }
            Some repo, List.ofSeq problems
        // no repo comes of it, so nobody would check it
        | _ -> None, [ for p in problems -> { p with Blocks = true } ]
    | _ -> None, [ fault None $"{where} must be an object with id and path" ]

let manifestPath (root: string) : string = Path.Combine(root, "pipeline.manifest.json")

/// Why the manifest does not say whether there is a repo table: it is there, but it is no JSON object. None without a file.
let manifestFault (root: string) : string option =
    Settings.fault root "pipeline.manifest.json"
    |> Option.map (fun f -> $"{f}, so it is not known whether the workspace lists repositories; correct the file, then run the command again")

let private emptyTable: Table = { Repos = []; Problems = [] }

/// The table of a manifest. No `workspace.repos` = an empty table with no problem.
let parse (manifest: JsonObject) : Table =
    try
        match manifest["workspace"] with
        | null -> emptyTable
        | :? JsonObject as w ->
            match w["repos"] with
            | null -> emptyTable
            | :? JsonArray as entries ->
                let parsed =
                    entries
                    |> Seq.mapi (fun i e ->
                        try parseEntry i e
                        with ex -> None, [ fault None $"workspace.repos[{i}] cannot be read: {ex.Message}" ])
                    |> Seq.toList
                { Repos = parsed |> List.choose fst; Problems = parsed |> List.collect snd }
            | _ -> { emptyTable with Problems = [ fault None "workspace.repos must be a list" ] }
        | _ -> { emptyTable with Problems = [ fault None "workspace must be an object with the key repos" ] }
    with ex -> // a key given twice is only found when the object is read
        { emptyTable with Problems = [ fault None $"workspace.repos cannot be read: {ex.Message}" ] }

/// The table of the workspace at `root`, without checks against the disk. No manifest = an empty table; one that cannot be
/// read is a problem that blocks, since a repo may be listed there.
let read (root: string) : Table =
    match Settings.tryParseObject (manifestPath root) with
    | Some m -> parse m
    | None -> { emptyTable with Problems = [ for f in Option.toList (manifestFault root) -> fault None f ] }

// ---------------------------------------------------------------------------
// Git folders
// ---------------------------------------------------------------------------

/// Where the path in a `.git` file of `folder` starts: git reads it from the real folder, also when `folder` is a link.
let private gitFileBase (folder: string) : string = if PathSafety.isLink folder then PathSafety.realPath folder else folder

/// What the `.git` entry of a folder says about it (the folder itself, never a parent).
type GitFolder =
    | NoGit
    /// A `.git` directory (or a `.git` file of `git init --separate-git-dir`).
    | MainFolder
    | LinkedWorktreeFolder
    | SubmoduleFolder
    /// A `.git` file that names no repository (its target is gone, or it is not a git file).
    | BrokenGitFile

let gitFolder (folder: string) : GitFolder =
    let dot = Path.Combine(folder, ".git")
    try
        if Directory.Exists dot then (if File.Exists(Path.Combine(dot, "HEAD")) then MainFolder else NoGit)
        elif File.Exists dot then
            let line = File.ReadLines dot |> Seq.tryHead |> Option.defaultValue ""
            if not (line.StartsWith("gitdir:", StringComparison.Ordinal)) then BrokenGitFile
            else
                let gitDir = Path.GetFullPath(Path.Combine(gitFileBase folder, line.Substring("gitdir:".Length).Trim()))
                let slashed = gitDir.Replace('\\', '/')
                if not (File.Exists(Path.Combine(gitDir, "HEAD"))) then BrokenGitFile
                elif File.Exists(Path.Combine(gitDir, "commondir")) then LinkedWorktreeFolder
                elif slashed.Contains("/modules/", StringComparison.Ordinal) then SubmoduleFolder
                else MainFolder
        else NoGit
    with _ ->
        BrokenGitFile

/// The git directory of the repository at `folder` (absolute): `<folder>/.git`, or the target of a `.git` file (a
/// submodule, `git init --separate-git-dir`). None when the `.git` entry is missing or names no folder.
let gitDirOf (folder: string) : string option =
    let dot = Path.Combine(folder, ".git")
    try
        if Directory.Exists dot then Some dot
        elif File.Exists dot then
            let line = File.ReadLines dot |> Seq.tryHead |> Option.defaultValue ""
            if line.StartsWith("gitdir:", StringComparison.Ordinal) then
                Some(Path.GetFullPath(Path.Combine(gitFileBase folder, line.Substring("gitdir:".Length).Trim())))
            else None
        else None
    with _ ->
        None

/// True when the folder itself is the top of a git working tree (also a linked worktree or a submodule).
let isGitRepository (folder: string) : bool =
    match gitFolder folder with
    | MainFolder
    | LinkedWorktreeFolder
    | SubmoduleFolder -> true
    | NoGit
    | BrokenGitFile -> false

/// The folder that holds what every worktree of a repository shares (hooks, config, `worktrees/`): the git directory, or
/// what its `commondir` names in a linked worktree.
let private commonDirOf (gitDir: string) : string =
    let named = Path.Combine(gitDir, "commondir")
    if File.Exists named then Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(named).Trim())) else gitDir

/// `commonDirOf` of the repository at `folder`.
let sharedGitDir (folder: string) : string option = try gitDirOf folder |> Option.map commonDirOf with _ -> None

/// True when `folder` is a linked worktree of the repository at `owner`: its `.git` file names an entry right under that
/// repository's own `worktrees/`, and the entry names this folder back. A clone, a submodule or a folder that only points
/// there is none.
let isWorktreeOf (owner: string) (folder: string) : bool =
    let same (a: string) (b: string) =
        let real (p: string) = (PathSafety.onDiskCase (PathSafety.realPath p)).Replace('\\', '/').TrimEnd('/')
        real a = real b
    try
        let dot = Path.Combine(folder, ".git")
        if not (File.Exists dot) || PathSafety.isLink dot || PathSafety.isLink folder then false
        else
            match gitDirOf folder, gitDirOf owner with
            | Some entry, Some ownerDir ->
                let common = commonDirOf ownerDir
                let back = Path.Combine(entry, "gitdir")
                File.Exists(Path.Combine(entry, "HEAD"))
                && File.Exists(Path.Combine(entry, "commondir"))
                && File.Exists back
                && same (Path.GetDirectoryName(entry.TrimEnd('/', '\\')) |> Option.ofObj |> Option.defaultValue "") (Path.Combine(common, "worktrees"))
                && same (commonDirOf entry) common
                && same (Path.GetFullPath(Path.Combine(entry, File.ReadAllText(back).Trim()))) dot
            | _ -> false
    with _ ->
        false

// ---------------------------------------------------------------------------
// Session copies (FR-020 to FR-029): a workspace made of linked worktrees
// ---------------------------------------------------------------------------

/// The main folder of the repository `root` is a linked worktree of; None when it is none, or when that repository has no
/// folder with a `.git` directory of its own (bare, or its git directory lies elsewhere).
let mainOf (root: string) : string option =
    try
        if gitFolder root <> LinkedWorktreeFolder then None
        else
            sharedGitDir root
            |> Option.bind (fun common -> if Path.GetFileName(common.TrimEnd('/', '\\')) = ".git" then Option.ofObj (Path.GetDirectoryName(common.TrimEnd('/', '\\'))) else None)
            |> Option.filter (fun main -> isWorktreeOf main root)
    with _ ->
        None

/// The project in whose folder a linked worktree keeps what it shares: `mainOf`, else `root` itself. Its links are checked
/// both ways, so a `.git` file somebody wrote opens no other folder.
let ownerOf (root: string) : string = mainOf root |> Option.defaultValue root

/// The workspace `root` is a session copy of: `mainOf`, and `reins` is installed there. Told by git alone, so a worktree
/// made by hand or by the host is one too.
let workspaceOfCopy (root: string) : string option = mainOf root |> Option.filter (fun main -> File.Exists(manifestPath main))

/// True when no segment of `rel` leads out of `root` through a link: the folder is the one at that place, and not another
/// one that can be reached there.
let isInPlace (root: string) (rel: string) : bool =
    try
        rel = ""
        || PathSafety.onDiskCase (PathSafety.realPath (absolute root rel)) = PathSafety.onDiskCase (absolute (PathSafety.realPath root) rel)
    with _ ->
        false

/// True when `rel` in the copy `root` is a linked worktree of the repository at the same place in the workspace.
let isCopyPart (root: string) (rel: string) : bool =
    match mainOf root with
    | Some main -> gitFolder (absolute main rel) = MainFolder && isInPlace root rel && isWorktreeOf (absolute main rel) (absolute root rel)
    | None -> false

/// One entry of a repository's `worktrees/`: its git directory, the folder it names, and why it is locked.
type WorktreeEntry = { GitDir: string; Folder: string; Locked: string option }

/// The linked worktrees of the repository at `main` as git knows them. None of the folders is looked at: one may lie on a
/// disk that is gone.
let worktreeEntries (main: string) : WorktreeEntry list =
    match sharedGitDir main with
    | None -> []
    | Some common ->
        [ for d in (try Directory.GetDirectories(Path.Combine(common, "worktrees")) |> Array.sort with _ -> [||]) do
              let named = Path.Combine(d, "gitdir")
              if File.Exists named then
                  let dot = Path.GetFullPath(Path.Combine(d, File.ReadAllText(named).Trim()))
                  let locked = Path.Combine(d, "locked")
                  { GitDir = d
                    Folder = Path.GetDirectoryName dot |> Option.ofObj |> Option.defaultValue dot
                    Locked = (if File.Exists locked then Some((File.ReadAllText locked).Trim()) else None) } ]

let private removalSuffix = ".being-removed"

/// The name a session copy has while it is deleted (`reins worktree remove`). No session name starts with a dot.
let removalName (folder: string) : string =
    match Path.GetDirectoryName folder with
    | null -> folder
    | parent -> Path.Combine(parent, $".{Path.GetFileName folder}{removalSuffix}")

/// The folder a copy had before it got its `removalName`. Its per-user state is kept under that name.
let nameBeforeRemoval (folder: string) : string =
    let name = string (Path.GetFileName folder)
    match Path.GetDirectoryName folder with
    | parent when not (isNull parent) && name.StartsWith '.' && name.EndsWith(removalSuffix, StringComparison.Ordinal) && name.Length > removalSuffix.Length + 1 ->
        Path.Combine(parent, name.Substring(1, name.Length - removalSuffix.Length - 1))
    | _ -> folder

/// The workspace `root` is, or is a copy of, and the folders of all its copies: sessions of all of them work on one product,
/// so what turns a guard on in one turns it on in all.
let workspaceAndCopies (root: string) : string list =
    let workspace = workspaceOfCopy root |> Option.defaultValue root
    let copies = try (if gitFolder workspace = MainFolder then worktreeEntries workspace |> List.map (fun e -> nameBeforeRemoval e.Folder) else []) with _ -> []
    workspace :: copies @ (if workspace = root then [] else [ root ])

/// The git directories of the submodules below a git directory (`modules/<name>`, also those of their own submodules).
let moduleDirs (gitDir: string) : string list =
    let found = ResizeArray<string>()
    let rec walk (depth: int) (dir: string) =
        if depth < 12 && found.Count < 300 then
            for d in (try Directory.GetDirectories dir |> Array.sort with _ -> [||]) do
                if not (PathSafety.isLink d) then
                    if File.Exists(Path.Combine(d, "HEAD")) then
                        found.Add d
                        walk (depth + 1) (Path.Combine(d, "modules"))
                    else walk (depth + 1) d // a name with a `/`
    walk 0 (Path.Combine(gitDir, "modules"))
    List.ofSeq found

// ---------------------------------------------------------------------------
// Validation
// ---------------------------------------------------------------------------

/// The real folder behind the place of a repo when that place itself is a link (a symbolic link, a junction); None for a
/// folder that is no link, and for a link that leads to no folder.
let linkedFolder (root: string) (rel: string) : string option =
    try
        let place = absolute root rel
        if not (PathSafety.isLink place) then None
        else Some(PathSafety.onDiskCase (PathSafety.realPath place)) |> Option.filter Directory.Exists
    with _ -> None

/// Why the link at the place of a repo is not one that may be listed (decision D6): it has to lead to the main folder of a
/// repository outside the workspace.
let private linkProblem (root: string) (rel: string) : string option =
    let bad (what: string) = Some $"path '{rel}' is a link {what}"
    if (workspaceOfCopy root).IsSome then
        bad "and this folder is a copy of the workspace, where every repo needs a worktree of its own; delete the link, then run in this folder: reins worktree add <session>"
    else
        match (try Some(PathSafety.onDiskCase (PathSafety.realPath (absolute root rel))) with _ -> None) with
        | None -> bad "that leads in a circle"
        | Some real ->
            let home = PathSafety.realPath root
            if File.Exists real then bad $"to a file ({real})"
            elif not (Directory.Exists real) then bad $"to {real}, which does not exist"
            elif PathSafety.isUnder home real then bad $"to a place inside the workspace ({real}); list the real folder"
            elif PathSafety.isUnder real home then bad $"to {real}, and the workspace lies in that folder"
            else
                match gitFolder real with
                | MainFolder -> None
                | LinkedWorktreeFolder -> bad $"to a linked worktree ({real}); link to the main folder of the repo"
                | SubmoduleFolder -> bad $"to a submodule ({real}), and only the main folder of a repository can be linked"
                | NoGit
                | BrokenGitFile -> bad $"to {real}, which is not a git repository"

/// Why the folder at `rel` cannot be a repo of the workspace, from the disk. A link on the way to it counts; the place itself
/// may be one (`linkProblem`).
let private folderProblem (root: string) (rel: string) : string option =
    let segments = rel.Split('/')
    let prefixes = [ for n in 1 .. segments.Length -> String.Join('/', segments |> Array.take n) ]
    let full = absolute root rel
    match prefixes |> List.tryFind (fun p -> PathSafety.isLink (absolute root p)) with
    | Some link when link = rel -> linkProblem root rel
    | Some link -> Some $"path '{rel}' goes through the link '{link}'; list the real folder"
    | None ->
        // `git worktree add` of the root leaves the listed repos out
        let missingInCopy () = (match mainOf root with Some main -> gitFolder (absolute main rel) = MainFolder | None -> false)
        let add = "this folder is a copy of the workspace and the repo is missing in it; add it with: reins worktree add <session>, run in this folder"
        if File.Exists full then Some $"path '{rel}' is a file, not a folder"
        elif not (Directory.Exists full) then
            Some(if missingInCopy () then $"path '{rel}' does not exist: {add}" else $"path '{rel}' does not exist")
        elif PathSafety.escapesProject root rel then Some $"path '{rel}' leaves the workspace"
        else
            match gitFolder full with
            | MainFolder
            | SubmoduleFolder -> None
            // decision D5: a session copy works in worktrees of the repos of its workspace, any other install in the repos
            | LinkedWorktreeFolder when isCopyPart root rel -> None
            | LinkedWorktreeFolder when (mainOf root).IsSome ->
                Some $"path '{rel}' is a linked worktree, but not of the repo at that place in the workspace this folder is a copy of"
            | LinkedWorktreeFolder -> Some $"path '{rel}' is a linked worktree; list the main folder of the repo"
            | NoGit when Seq.isEmpty (Directory.EnumerateFileSystemEntries full) && missingInCopy () -> Some $"path '{rel}' is empty: {add}"
            | NoGit
            | BrokenGitFile -> Some $"path '{rel}' is not a git repository"

/// Why `path` (relative to the workspace) is no usable repo now, from its text and the disk; None when it is one.
let pathFault (root: string) (path: string) : string option =
    pathProblem path |> Option.orElseWith (fun () -> folderProblem root path)

/// The way from `id` back to itself through `depends_on`, both ends included; None when there is none.
let private cycleOf (repos: Repo list) (id: string) : string list option =
    let next (i: string) = repos |> List.tryFind (fun r -> r.Id = i) |> Option.map (fun r -> r.DependsOn) |> Option.defaultValue []
    let seen = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    let rec walk (at: string) (trail: string list) =
        next at
        |> List.tryPick (fun d ->
            if d = id then Some(List.rev (d :: trail))
            elif seen.Add d then walk d (d :: trail)
            else None)
    walk id [ id ]

/// Every rule of the table (FR-001, FR-004): ids valid and unique; each path relative, inside the workspace, not inside
/// another listed repo, an existing folder or a link to one outside the workspace (`linkProblem`), a git repository and no
/// linked worktree (but for the parts of a session copy); no two links to one folder, or to one inside the other;
/// `depends_on` known and without a cycle.
let validate (root: string) (repos: Repo list) : Problem list =
    let sound = repos |> List.filter (fun r -> (pathProblem r.Path).IsNone)
    let inside (outer: Repo) (inner: Repo) = PathSafety.isUnder (absolute root outer.Path) (absolute root inner.Path)
    // a link leads out of the workspace, so only two links can share a folder
    let links = [ for (i, r) in List.indexed repos do if List.contains r sound then match linkedFolder root r.Path with Some real -> i, r, real | None -> () ]
    [ for (id, same) in repos |> List.groupBy (fun r -> r.Id) do
          if not (isValidId id) then
              yield problem (Some id) $"repo '{id}': the id must be 1 to 40 lower-case letters, digits or '-', starting with a letter or digit"
          if same.Length > 1 then yield problem (Some id) $"repo '{id}': the id is used by {same.Length} repos"
      for (i, r) in List.indexed repos do
          let at message = problem (Some r.Id) $"repo '{r.Id}': {message}"
          let blocked message = fault (Some r.Id) $"repo '{r.Id}': {message}"
          match pathProblem r.Path with
          | Some p -> yield blocked p
          | None ->
              for (j, other) in List.indexed repos do
                  if j <> i && List.contains other sound && inside other r then
                      if not (inside r other) then
                          yield blocked $"path '{r.Path}' is inside the listed repo '{other.Id}' ({other.Path})"
                      elif j < i then
                          yield blocked $"path '{r.Path}' is already listed as '{other.Id}'"
              for (_, _, real) in links |> List.filter (fun (j, _, _) -> j = i) do
                  for (j, other, there) in links do
                      if j <> i && not (inside other r) && PathSafety.isUnder there real then
                          if not (PathSafety.isUnder real there) then
                              yield blocked $"path '{r.Path}' is a link to a folder inside the listed repo '{other.Id}' ({there})"
                          elif j < i then
                              yield blocked $"path '{r.Path}' is a link to the folder that is listed as '{other.Id}' ({there})"
              match folderProblem root r.Path with
              | Some p -> yield blocked p
              | None -> ()
          for d in r.DependsOn do
              if not (repos |> List.exists (fun x -> x.Id = d)) then yield at $"depends_on names '{d}', which is not in the table"
          match cycleOf repos r.Id with
          | Some way -> yield at $"""depends_on forms a cycle: {String.Join(" -> ", way)}"""
          | None -> () ]
    |> List.distinct

/// The table with every problem: reading it and checking it against the disk.
let load (root: string) : Table =
    let t = read root
    { t with Problems = t.Problems @ validate root t.Repos }

/// Pack names `apply` knows, from the copy of the catalog's registry it leaves in the workspace; None without that file.
let private catalogPacks (root: string) : Set<string> option =
    Settings.tryParseObject (Path.Combine(root, ".agents", "packs", "registry.json"))
    |> Option.bind (fun o -> match o["packs"] with :? JsonObject as packs -> Some(packs |> Seq.map (fun kv -> kv.Key) |> Set.ofSeq) | _ -> None)

/// Packs that are installed: `apply` writes the names it was given to `packs`, one the catalog does not have too.
let installedPacks (root: string) : string list =
    let known = catalogPacks root
    match Settings.tryParseObject (manifestPath root) with
    | Some manifest ->
        match manifest["packs"] with
        | :? JsonArray as packs ->
            [ for p in packs do
                  match p with
                  | :? JsonValue as v ->
                      match v.TryGetValue<string>() with
                      | true, name when known |> Option.forall (fun k -> k.Contains name) -> name
                      | _ -> ()
                  | _ -> () ]
        | _ -> []
    | None -> []

/// The packs whose row in the catalog's registry names the skill `name`, in its skills or in a default command.
let packsWithSkill (root: string) (name: string) : string list =
    match Settings.tryParseObject (Path.Combine(root, ".agents", "packs", "registry.json")) |> Option.map (fun o -> o["packs"]) with
    | Some(:? JsonObject as packs) ->
        [ for KeyValue(pack, row) in packs do
              let text = if isNull row then "" else row.ToJsonString()
              if text.Contains($"\"{name}\"", StringComparison.Ordinal) || text.Contains($"/skills/{name}/", StringComparison.Ordinal) then pack ]
    | _ -> []

/// Repos without a test command of their own (FR-009): their cards and the test gate fall back to the workspace's, which
/// may test another repo or none. A warning of `verify`, `repos add` and `repos list` only.
let testWarnings (repos: Repo list) : Problem list =
    [ for r in repos do
          if r.Test.IsNone then
              problem (Some r.Id) $"repo '{r.Id}' has no test command of its own, so its cards and the test gate use test.command of the workspace, which may not cover it; set \"test\" of this repo in workspace.repos of pipeline.manifest.json (reins repos add takes --test)" ]

/// Packs a repo names that the workspace has not installed (FR-009): their skills and modules are in no agent folder. They
/// stop nothing, and `add` accepts them: the pack may be installed after the repo is listed.
let packProblems (root: string) (repos: Repo list) : Problem list =
    match repos |> List.filter (fun r -> not r.Packs.IsEmpty) with
    | [] -> []
    | named ->
        let installed = installedPacks root |> Set.ofList
        let asked = Lanes.manifestPacks root |> Set.ofList
        let known = catalogPacks root
        [ for r in named do
              for p in r.Packs do
                  if not (installed.Contains p) then
                      let fix =
                          if known |> Option.exists (fun k -> not (k.Contains p)) then
                              "the catalog has no pack of that name: correct it in pipeline.manifest.json (pack names: reins recommend --list)"
                          elif asked.Contains p then "it is in packs_extra already, so run: reins update"
                          else $"add \"{p}\" to packs_extra in pipeline.manifest.json, then run: reins update"
                      problem (Some r.Id) $"repo '{r.Id}': pack '{p}' is not installed in the workspace, so a card of this repo gets none of its skills and modules; {fix}" ]

// ---------------------------------------------------------------------------
// Which repo holds a file
// ---------------------------------------------------------------------------

/// `path` (relative to the workspace) in its spelling on disk, which is the one git uses (`API` in the table, `api` on disk).
let onDisk (root: string) (path: string) : string =
    try
        let top = PathSafety.onDiskCase root
        Path.GetRelativePath(top, PathSafety.onDiskCase (Path.Combine(root, path))).Replace('\\', '/')
    with _ ->
        path

/// The repos of the table whose path can be one, with their paths as on disk.
let listed (root: string) : Repo list =
    (read root).Repos
    |> List.filter (fun r -> (pathProblem r.Path).IsNone)
    |> List.map (fun r -> { r with Path = onDisk root r.Path })

/// A listed repo whose place in the workspace is a link, and the real folder it leads to. Files in it are named by their
/// path in the workspace all the same.
type LinkedRepo = { Repo: Repo; Real: string }

/// Those of `repos` that are links and may be listed. One the table must not have opens no folder.
let linkedOf (root: string) (repos: Repo list) : LinkedRepo list =
    [ for r in repos do
          if (pathProblem r.Path).IsNone then
              match linkedFolder root r.Path with
              | Some real when (folderProblem root r.Path).IsNone -> { Repo = r; Real = real }
              | _ -> () ]

let linked (root: string) : LinkedRepo list = linkedOf root (listed root)

/// The path in the workspace of a file in the real folder of a linked repo; None for any other. `real`: absolute, links
/// followed.
let throughLink (linked: LinkedRepo list) (real: string) : string option =
    linked
    |> List.tryFind (fun l -> PathSafety.isUnder l.Real real)
    |> Option.map (fun l ->
        match Path.GetRelativePath(l.Real, real).Replace('\\', '/') with
        | "." -> l.Repo.Path
        | rest -> l.Repo.Path + "/" + rest)

/// `throughLink` for a path as it is written, with the links inside the repo not followed: only the folders above are, up to the
/// one that is the real folder of a linked repo.
let throughLinkAsNamed (linked: LinkedRepo list) (full: string) : string option =
    if linked.IsEmpty then None
    else
        let rec above (d: string | null) = match d with null -> [] | d -> d :: above (Path.GetDirectoryName d)
        let realOf (d: string) = try PathSafety.onDiskCase (PathSafety.realPath d) with _ -> d
        above full
        |> List.rev
        |> List.tryPick (fun d ->
            let real = realOf d
            linked
            |> List.tryFind (fun l -> l.Real = real)
            |> Option.map (fun l -> (l.Repo.Path + "/" + Path.GetRelativePath(d, full).Replace(Path.DirectorySeparatorChar, '/'))))

/// The linked repo at whose place `rel` (relative to the workspace) lies, and the rest of the path in it.
let heldByLink (root: string) (linked: LinkedRepo list) (rel: string) : (LinkedRepo * string) option =
    if linked.IsEmpty || String.IsNullOrWhiteSpace rel then None
    else
        let full = absolute root rel
        linked
        |> List.tryFind (fun l -> PathSafety.isUnder (absolute root l.Repo.Path) full)
        |> Option.map (fun l -> l, (match Path.GetRelativePath(absolute root l.Repo.Path, full).Replace(Path.DirectorySeparatorChar, '/') with "." -> "" | rest -> rest))

/// `PathSafety.escapesProject` for a workspace with linked repos: what lies in one must stay in its real folder, everything else in
/// the workspace. The table is read once, when the first path is asked for.
let escapes (root: string) : string -> bool =
    let linked = lazy (linked root)
    fun rel ->
        try
            match heldByLink root linked.Value (rel.Replace('\\', '/')) with
            | Some(l, rest) -> PathSafety.escapesProject l.Real rest
            | None -> PathSafety.escapesProject root rel
        with _ -> true

/// `PathSafety.plainPlace` in the same way: the link of a listed repo is no link on the way.
let plainPlace (root: string) : string -> string option =
    let linked = lazy (linked root)
    fun rel ->
        match (try heldByLink root linked.Value rel with _ -> None) with
        | Some(l, rest) -> PathSafety.plainPlace l.Real rest
        | None -> PathSafety.plainPlace root rel

/// The repo that holds `path`, given relative to the workspace or absolute; None for a file of the workspace itself or
/// outside it. By text, at segment boundaries, with the case rule of `PathSafety.isUnder`; the longest path wins. Only
/// an absolute path that is not below `root` as written is resolved on disk (`/tmp` and `/private/tmp` on macOS, the real
/// folder of a linked repo).
let repoOf (root: string) (repos: Repo list) (path: string) : Repo option =
    let holding (rootSeen: string) (full: string) =
        repos
        |> List.filter (fun r -> (pathProblem r.Path).IsNone && PathSafety.isUnder (absolute rootSeen r.Path) full)
        |> List.sortByDescending (fun r -> r.Path.Length)
        |> List.tryHead
    try
        if String.IsNullOrWhiteSpace path then None
        elif not (Path.IsPathRooted path) then holding root (absolute root (path.Replace('\\', '/')))
        else
            let full = Path.GetFullPath path
            if PathSafety.isUnder (Path.GetFullPath root) full then holding root full
            else
                let real = PathSafety.realPath full
                holding (PathSafety.realPath root) real
                |> Option.orElseWith (fun () -> linkedOf root repos |> List.tryFind (fun l -> PathSafety.isUnder l.Real real) |> Option.map (fun l -> l.Repo))
    with _ ->
        None

// ---------------------------------------------------------------------------
// Detection (FR-002)
// ---------------------------------------------------------------------------

type SkipReason =
    | LinkedWorktree
    | Submodule
    | IgnoredFolder
    | Link
    | BrokenRepository

let skipReasonText (r: SkipReason) : string =
    match r with
    | LinkedWorktree -> "linked worktree"
    | Submodule -> "submodule"
    | IgnoredFolder -> "ignored tool folder"
    | Link -> "link to a git repository"
    | BrokenRepository -> "its .git file names no repository"

type Skipped = { Path: string; Reason: SkipReason }

type Detected =
    { /// Paths relative to the workspace, in walk order.
      Found: string list
      /// Those of `Found` that are links, with the real folder.
      Links: Map<string, string>
      Skipped: Skipped list }

/// Folders of tools and build output: never searched.
let ignoredFolders =
    Collections.Generic.HashSet<string>(
        [ ".git"; "node_modules"; "bin"; "obj"; ".agents"; ".claude"; ".cursor"; ".windsurf"; ".codex"; ".gemini"; ".opencode"
          "_code_agent"; ".specify"; ".beads"; ".vs"; ".vscode"; ".idea"; ".venv"; "__pycache__"; ".gradle"; ".codesearch.db" ],
        StringComparer.OrdinalIgnoreCase)

/// How many folder levels below the workspace are searched.
let maxDepth = 5

/// The checked-out submodules a repo names in `.gitmodules`, as paths relative to it (the file is read; no walk).
let private submodulesOf (repo: string) : string list =
    try
        let f = Path.Combine(repo, ".gitmodules")
        if not (File.Exists f) then []
        else
            File.ReadAllLines f
            |> Array.map (fun l -> Regex.Match(l, @"^\s*path\s*=\s*(.+?)\s*$"))
            |> Array.filter (fun m -> m.Success)
            |> Array.map (fun m -> m.Groups[1].Value)
            |> Array.filter (fun p -> (pathProblem p).IsNone && gitFolder (absolute repo p) <> NoGit)
            |> Array.map normalizeRel
            |> Array.toList
    with _ ->
        []

/// Git repositories below the workspace folder. A repo found is not searched further. A link is not followed, but it is found
/// when it may be listed (`linkProblem`) and is the only one to its folder; the one that is listed goes first.
let detect (root: string) : Detected =
    let found = ResizeArray<string>()
    let links = Collections.Generic.Dictionary<string, string>()
    let listedLinks = linked root
    let isAlias (path: string) (real: string) =
        [ for l in listedLinks do l.Repo.Path, l.Real
          for KeyValue(p, r) in links do p, r ]
        |> List.exists (fun (p, r) -> p <> path && (PathSafety.isUnder r real || PathSafety.isUnder real r))
    let skipped = ResizeArray<Skipped>()
    let skip path reason = skipped.Add { Path = path; Reason = reason }
    let rec walk (dir: string) (rel: string) (depth: int) =
        let children = try Directory.GetDirectories dir |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) with _ -> [||]
        for child in children do
            let name = Path.GetFileName child
            let path = if rel = "" then name else rel + "/" + name
            if PathSafety.isLink child then
                match linkedFolder root path with
                | Some real when not (ignoredFolders.Contains name) && (folderProblem root path).IsNone && not (isAlias path real) ->
                    found.Add path
                    links[path] <- real
                    for s in submodulesOf child do skip (path + "/" + s) Submodule
                | _ -> if isGitRepository child then skip path Link
            elif ignoredFolders.Contains name then (if name <> ".git" then skip path IgnoredFolder)
            else
                match gitFolder child with
                | MainFolder ->
                    found.Add path
                    for s in submodulesOf child do skip (path + "/" + s) Submodule
                | LinkedWorktreeFolder when isCopyPart root path -> found.Add path
                | LinkedWorktreeFolder -> skip path LinkedWorktree
                | SubmoduleFolder -> skip path Submodule
                | BrokenGitFile -> skip path BrokenRepository
                | NoGit -> if depth < maxDepth then walk child path (depth + 1)
    walk root "" 1
    { Found = List.ofSeq found; Links = links |> Seq.map (|KeyValue|) |> Map.ofSeq; Skipped = List.ofSeq skipped }

/// Git repositories below the workspace that belong to no listed repo (FR-004): those found, and submodules of the
/// workspace's own repository, whose changes the root's git reports by folder name only.
let unlisted (root: string) (repos: Repo list) (d: Detected) : string list =
    let submodules = d.Skipped |> List.filter (fun s -> s.Reason = Submodule) |> List.map (fun s -> s.Path)
    let insideFound (p: string) = d.Found |> List.exists (fun f -> PathSafety.isUnder (absolute root f) (absolute root p))
    d.Found @ (submodules |> List.filter (fun p -> not (insideFound p)))
    |> List.filter (fun p -> (repoOf root repos p).IsNone)

/// An id for the repo at `path` that is not in `taken`: the folder name, then the whole path, then a number.
let suggestId (taken: string list) (path: string) : string =
    let slug (s: string) =
        let t = Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')
        (if t.Length > 36 then t.Substring(0, 36).Trim('-') else t)
    let rel = normalizeRel path
    let name = match slug (rel.Substring(rel.LastIndexOf '/' + 1)) with "" -> "repo" | s -> s
    let whole = match slug rel with "" -> name | s -> s
    Seq.append [ name; whole ] (Seq.initInfinite (fun n -> $"{name}-{n + 2}"))
    |> Seq.find (fun c -> not (List.contains c taken))

// ---------------------------------------------------------------------------
// Git state of one repo (read-only)
// ---------------------------------------------------------------------------

type GitState =
    { /// None on a detached HEAD.
      Branch: string option
      /// First 7 characters of the commit; None before the first commit.
      Head: string option
      /// Changed and untracked files, ignored ones not counted.
      ChangedFiles: int
      ReadAt: DateTime }

let noGit = "git is not on PATH"

/// Tests only: the git of this flow (None: there is none) and the version it is taken for.
let private gitOverride = Threading.AsyncLocal<(string option * (int * int)) option>()

let withGit (exe: string option) (version: int * int) (f: unit -> 'a) : 'a =
    let before = gitOverride.Value
    gitOverride.Value <- Some(exe, version)
    try f () finally gitOverride.Value <- before

let gitExecutable () : string option =
    match gitOverride.Value with
    | Some(exe, _) -> exe
    | None -> Tools.resolveExecutable "git"

/// What git says about a failure in one line: the first one that is no advice (`hint:`), and for a folder of another owner
/// the command that allows it. Of a crash git says nothing, so the signal is named.
let failureLine (stderr: string) (code: int) : string =
    let lines = stderr.Split('\n') |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "" && not (l.StartsWith("hint:", StringComparison.Ordinal)))
    // 128 and 129 are git's own: a `fatal:` error and a wrong command line
    let killed = code >= 130 && code < 160
    match Array.tryHead lines with
    | None when killed -> $"git was stopped by signal {code - 128}"
    | None -> $"git exited with code {code}"
    | Some first when killed -> $"git was stopped by signal {code - 128}: {first}"
    | Some first ->
        match lines |> Array.tryFind (fun l -> l.Contains "safe.directory" && l <> first) with
        | Some fix -> $"{first}; to allow it, the human runs: {fix}"
        | None -> first

/// How long the output is waited for after git ended: a child of it can hold the pipe.
let outputWaitMs (timeoutMs: int) (spentMs: int64) : int = min 30_000 (max 5_000 (timeoutMs - int spentMs))

/// One git call with its environment changed by `env` ("" removes a variable); it reads `input`, and its stdout goes to `read`.
/// Killed after `timeoutMs`. Ok when it ends with one of `codes`: what `read` gave, and stderr (in English). `failed`: what is
/// said of another end, from stderr and the code.
let private execGitSaying (failed: string -> int -> string) (codes: int list) (input: byte array) (folder: string) (env: (string * string) list) (args: string list) (timeoutMs: int) (read: StreamReader -> 'a) : Result<'a * string, string> =
    match gitExecutable () with
    | None -> Error noGit
    | Some _ when not (Directory.Exists folder) -> Error $"there is no folder {folder}"
    | Some exe ->
        try
            let psi = ProcessStartInfo(exe)
            for a in args do psi.ArgumentList.Add a
            psi.UseShellExecute <- false
            psi.CreateNoWindow <- true
            psi.RedirectStandardInput <- true
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.StandardOutputEncoding <- Text.UTF8Encoding(false)
            psi.WorkingDirectory <- folder
            GitEnv.cleanGit psi
            psi.Environment["LC_ALL"] <- "C"
            for (k, v) in env do (if v = "" then psi.Environment.Remove k |> ignore else psi.Environment[k] <- v)
            match Process.Start psi with
            | null -> Error "git did not start"
            | proc ->
                use p = proc
                let clock = Stopwatch.StartNew()
                if input.Length = 0 then (try p.StandardInput.Close() with _ -> ())
                let out = Piped.onThread (fun () -> read p.StandardOutput)
                let err = Piped.text p.StandardError
                // its output is read already, so neither side waits for the other; a git that ends early closes the pipe
                if input.Length > 0 then
                    Piped.onThread (fun () -> try p.StandardInput.BaseStream.Write(input, 0, input.Length); p.StandardInput.Close() with _ -> ()) |> ignore
                if not (p.WaitForExit timeoutMs) then
                    (try p.Kill true with _ -> ())
                    Error "git took too long and was stopped"
                // a child of git can keep the pipe open, so there is an end to this too
                elif not (Threading.Tasks.Task.WaitAll([| out :> Threading.Tasks.Task; err |], outputWaitMs timeoutMs clock.ElapsedMilliseconds)) then
                    Error "the output of git could not be read to the end"
                elif not (List.contains p.ExitCode codes) then Error(failed err.Result p.ExitCode)
                else Ok(out.Result, err.Result)
        with ex ->
            Error ex.Message

let private execGitFed codes input folder env args timeoutMs read = execGitSaying failureLine codes input folder env args timeoutMs read

let private execGit (folder: string) (env: (string * string) list) (args: string list) (timeoutMs: int) (read: StreamReader -> 'a) : Result<'a * string, string> =
    execGitFed [ 0 ] [||] folder env args timeoutMs read

let private bytesOf (out: StreamReader) : byte array =
    use bytes = new MemoryStream()
    out.BaseStream.CopyTo bytes
    bytes.ToArray()

/// No index refresh on disk, no replaced objects, and no fsmonitor program or daemon started for a read. No setting of the
/// repository may make `git status` say less, here or in a submodule it looks into, or take a file for unchanged by its size and
/// time alone, or `git diff` of a folder leave out the rest.
let private readOnly =
    [ "--no-optional-locks"; "--no-replace-objects"
      "-c"; "core.fsmonitor=false"; "-c"; "core.checkStat=default"; "-c"; "core.trustctime=true"
      "-c"; "status.showUntrackedFiles=all"; "-c"; "diff.ignoreSubmodules=none"; "-c"; "diff.relative=false" ]

/// Git looks for a repository in `folder` and in no folder above it.
let private ownRepository (folder: string) : (string * string) list =
    // git stands in the real folder of a linked repo
    let real = try (if PathSafety.isLink folder then PathSafety.realPath folder else folder) with _ -> folder
    match Path.GetDirectoryName(Path.GetFullPath real) with
    | null -> []
    | parent -> [ "GIT_CEILING_DIRECTORIES", parent ]

/// git with an argument list in `folder`: stdout and what it warned about, or the reason it failed. Killed after
/// `timeoutMs`. Read-only as long as the command is, and never the repository of a parent folder.
let runGitWarned (folder: string) (args: string list) (timeoutMs: int) : Result<string * string, string> =
    execGit folder (ownRepository folder) (readOnly @ args) timeoutMs (fun out -> out.ReadToEnd())

/// `runGitWarned` without the warnings.
let runGit (folder: string) (args: string list) (timeoutMs: int) : Result<string, string> =
    runGitWarned folder args timeoutMs |> Result.map fst

/// git for a command that changes the repository at `folder` (`git worktree add` and `remove`): with the user's own settings
/// and hooks, but never the repository of a parent folder.
let writeGit (folder: string) (args: string list) (timeoutMs: int) : Result<string, string> =
    execGit folder (ownRepository folder @ GitEnv.gitConfigVariables (GitEnv.givenGitConfig ())) args timeoutMs (fun out -> out.ReadToEnd()) |> Result.map fst

/// A password in the address of a server.
let private hideLogin (text: string) : string = Text.RegularExpressions.Regex.Replace(text, @"://[^/\s@]+@", "://***@")

/// git for a command that asks a server (`git ls-remote`, `git push`), with the settings, the hooks and the login of the person. It
/// never asks for a password. Of a failure the first lines are given, since the server says more than one. `env` as in `runGitWith`.
let serverGit (env: (string * string) list) (folder: string) (args: string list) (timeoutMs: int) : Result<string, string> =
    let said (stderr: string) (code: int) =
        match stderr.Split '\n' |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "" && l <> "remote:" && not (l.StartsWith("hint:", StringComparison.Ordinal) || l.StartsWith("To ", StringComparison.Ordinal))) with
        | [||] -> failureLine stderr code
        | lines -> String.Join(" | ", Array.truncate 6 lines)
    execGitSaying said [ 0 ] [||] folder (ownRepository folder @ GitEnv.gitConfigVariables (GitEnv.givenGitConfig ()) @ [ "GIT_TERMINAL_PROMPT", "0" ] @ env) args timeoutMs (fun out -> out.ReadToEnd())
    |> Result.map fst
    |> Result.mapError hideLogin

/// For a command that has an index of its own: it is written whole, into its own file. With a split index git would write
/// the shared part beside the repository's own index, wherever `GIT_INDEX_FILE` points, and remove the expired ones there.
/// Of a sparse index git 2.49 crashes when a file is added with `--intent-to-add`; written whole, it does not.
let private wholeIndex = [ "-c"; "core.splitIndex=false"; "-c"; "splitIndex.sharedIndexExpire=never"; "-c"; "index.sparse=false" ]

/// `runGit` with variables of its own ("" removes one), for a read that needs an index or an object folder outside the repository.
let runGitWith (env: (string * string) list) (folder: string) (args: string list) (timeoutMs: int) : Result<string, string> =
    let own = if env |> List.exists (fun (k, v) -> k = "GIT_INDEX_FILE" && v <> "") then wholeIndex else []
    execGit folder (ownRepository folder @ env) (readOnly @ own @ args) timeoutMs (fun out -> out.ReadToEnd()) |> Result.map fst

let private foundVersion =
    lazy
        (match runGit (Directory.GetCurrentDirectory()) [ "version" ] 15_000 with
         | Error _ -> None
         | Ok text ->
             let m = Text.RegularExpressions.Regex.Match(text, @"(\d+)\.(\d+)")
             if m.Success then Some(int m.Groups[1].Value, int m.Groups[2].Value) else None)

/// The version of git as (major, minor); None when it cannot be told.
let gitVersion () : (int * int) option =
    match gitOverride.Value with
    | Some(_, version) -> Some version
    | None -> foundVersion.Force()

/// The start of the name of a temporary folder of `withIndexCopy` for this repository.
let indexCopyName (folder: string) : string =
    let hash = Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(Path.GetFullPath folder))
    $"reins-index-{(Convert.ToHexString hash).Substring(0, 12).ToLowerInvariant()}-"

/// Runs `f` with variables that give git a copy of the index in a temporary folder and an object folder there, for a
/// comparison with the files on disk: `git diff` refreshes the index of the repository, which is a write into it, and
/// `--no-optional-locks` does not stop that. The copy of a split index still names the shared part in the repository; git
/// sets the time of that file when it reads it, as every `git status` does, and changes nothing else. `added`: files that are not tracked and shall count as new in that copy.
let withIndexCopy (env: (string * string) list) (folder: string) (added: string list) (timeoutMs: int) (f: (string * string) list -> Result<'a, string>) : Result<'a, string> =
    let temp = Path.Combine(Path.GetTempPath(), indexCopyName folder + Guid.NewGuid().ToString("N"))
    // the user's temporary folder is outside the workspace on purpose
    let inTemp (write: unit -> unit) = PathSafety.withRoot (Path.GetTempPath()) write
    try
        try
            match runGitWith env folder [ "rev-parse"; "--git-path"; "index"; "--git-path"; "objects" ] timeoutMs with
            | Error e -> Error e
            | Ok out ->
                let at = out.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun p -> Path.GetFullPath(Path.Combine(folder, p.TrimEnd '\r')))
                let copy = Path.Combine(temp, "index")
                let names = Path.Combine(temp, "names")
                inTemp (fun () ->
                    PathSafety.SafeDir.CreateDirectory(Path.Combine(temp, "objects")) |> ignore
                    if File.Exists at[0] then PathSafety.SafeFile.Copy(at[0], copy)
                    PathSafety.SafeFile.WriteAllText(names, String.Join("\000", added)))
                // git unquotes a quoted entry; needed when the path holds the separator
                let alternate = "\"" + at[1].Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
                let env = env @ [ "GIT_INDEX_FILE", copy; "GIT_OBJECT_DIRECTORY", Path.Combine(temp, "objects"); "GIT_ALTERNATE_OBJECT_DIRECTORIES", alternate ]
                if added.IsEmpty then f env
                else
                    // a new file outside the folders of a sparse checkout is refused without it
                    let sparse = if gitVersion () |> Option.exists (fun v -> v >= (2, 34)) then [ "--sparse" ] else []
                    runGitWith (("GIT_LITERAL_PATHSPECS", "1") :: env) folder ([ "add"; "--intent-to-add" ] @ sparse @ [ "--pathspec-from-file=" + names; "--pathspec-file-nul" ]) timeoutMs
                    |> Result.bind (fun _ -> f env)
        with ex -> Error ex.Message
    finally
        (try (if Directory.Exists temp then inTemp (fun () -> PathSafety.deleteTree temp)) with _ -> ())

/// git in any folder for the repository `env` names (`GIT_DIR`, and what else the scanner is given).
let runGitFor (env: (string * string) list) (folder: string) (args: string list) (timeoutMs: int) : Result<string, string> =
    execGit folder env (readOnly @ args) timeoutMs (fun out -> out.ReadToEnd()) |> Result.map fst

/// The bytes of a blob of that repository.
let blobFor (env: (string * string) list) (folder: string) (blob: string) (timeoutMs: int) : Result<byte array, string> =
    execGit folder env (readOnly @ [ "cat-file"; "blob"; blob ]) timeoutMs bytesOf |> Result.map fst

/// `runGitWith` for a command that reads `input` and ends with 1 when it only found a difference, or nothing.
let runGitFed (env: (string * string) list) (folder: string) (args: string list) (input: string) (timeoutMs: int) : Result<string, string> =
    execGitFed [ 0; 1 ] (Text.Encoding.UTF8.GetBytes input) folder (ownRepository folder @ env) (readOnly @ args) timeoutMs (fun out -> out.ReadToEnd()) |> Result.map fst

/// Takes these files into the index `env` names as they are on disk, with the modes and the conversions of `git add`, so that the
/// index says what a commit of them would hold. `files`: relative to `folder`; one that is gone is taken out. The refresh comes
/// first: git renews the time of a stored object when it is given the same content again, and the repository is left as it is.
let intoIndex (env: (string * string) list) (folder: string) (files: string list) (timeoutMs: int) : Result<unit, string> =
    if files.IsEmpty then Ok()
    else
        execGitFed [ 0 ] (Text.Encoding.UTF8.GetBytes(String.Join("\000", files) + "\000")) folder (ownRepository folder @ env) (readOnly @ wholeIndex @ [ "update-index"; "-q"; "--unmerged"; "--refresh"; "--add"; "--remove"; "--replace"; "-z"; "--stdin" ]) timeoutMs (fun out -> out.ReadToEnd())
        |> Result.map ignore

/// Takes the sizes and times of these files out of the index `env` names, so that git reads them again: an edit of the same size
/// within the second of the last look, with the time put back, passes for no edit otherwise. Marks such as `skip-worktree` go too.
let readAgain (env: (string * string) list) (folder: string) (files: string list) (timeoutMs: int) : Result<unit, string> =
    if files.IsEmpty then Ok()
    else
        let asked = Set.ofList files
        runGitWith env folder [ "ls-files"; "-s"; "-z" ] timeoutMs
        |> Result.map (fun text ->
            // "<mode> <id> <stage>\t<path>"; a file in a conflict has other stages
            text.Split '\000' |> Array.filter (fun l -> match l.IndexOf '\t' with -1 -> false | i -> l[..i].EndsWith(" 0\t", StringComparison.Ordinal) && asked.Contains(l.Substring(i + 1))))
        |> Result.bind (fun rows ->
            if rows.Length = 0 then Ok()
            else
                // paths of `ls-files` are relative to the folder, those `--index-info` reads to the top of the repository
                runGitWith env folder [ "rev-parse"; "--show-prefix" ] timeoutMs
                |> Result.bind (fun prefix ->
                    let prefix = prefix.TrimEnd('\n', '\r')
                    let lines = rows |> Array.map (fun l -> let i = l.IndexOf '\t' in l[..i] + prefix + l.Substring(i + 1))
                    execGitFed [ 0 ] (Text.Encoding.UTF8.GetBytes(String.Join("\000", lines) + "\000")) folder (ownRepository folder @ env) (readOnly @ wholeIndex @ [ "update-index"; "-z"; "--index-info" ]) timeoutMs (fun out -> out.ReadToEnd())
                    |> Result.map ignore))

/// The hash and the bytes of many blobs with one call, in the order of `names` (`<commit>:<path>`, without a line break). None: there
/// is no such file.
let blobsFor (env: (string * string) list) (folder: string) (names: string list) (timeoutMs: int) : Result<(string * byte array) option list, string> =
    let read (all: byte array) =
        let rec go (from: int) (left: string list) (found: (string * byte array) option list) =
            match left with
            | [] -> List.rev found
            | _ :: rest ->
                let e = Array.IndexOf(all, 10uy, from)
                // "<hash> <kind> <size>"; or the name and "missing"
                let head = (Text.Encoding.UTF8.GetString(all, from, e - from)).Split ' '
                match (if head.Length = 3 then Int32.TryParse head[2] else (false, 0)) with
                | true, size when List.contains head[1] [ "blob"; "tree"; "commit"; "tag" ] ->
                    let found = (if head[1] = "blob" then Some(head[0], Array.sub all (e + 1) size) else None) :: found
                    go (e + 1 + size + 1) rest found
                | _ -> go (e + 1) rest (None :: found)
        go 0 names []
    if names.IsEmpty then Ok []
    else
        execGitFed [ 0 ] (Text.Encoding.UTF8.GetBytes(String.Join("\n", names) + "\n")) folder (ownRepository folder @ env) (readOnly @ [ "cat-file"; "--batch" ]) timeoutMs bytesOf
        |> Result.bind (fun (all, _) -> try Ok(read all) with ex -> Error $"the files git gave cannot be read: {ex.Message}")

/// `git status --porcelain=v2 --branch -z` as a state.
let private parseStatus (text: string) (readAt: DateTime) : GitState =
    let rec go (records: string list) (state: GitState) =
        match records with
        | [] -> state
        | r :: rest when r.StartsWith("# branch.oid ", StringComparison.Ordinal) ->
            let oid = r.Substring("# branch.oid ".Length)
            go rest { state with Head = (if oid = "(initial)" then None else Some(oid.Substring(0, min 7 oid.Length))) }
        | r :: rest when r.StartsWith("# branch.head ", StringComparison.Ordinal) ->
            let branch = r.Substring("# branch.head ".Length)
            go rest { state with Branch = (if branch = "(detached)" then None else Some branch) }
        // a rename: the next record is the old path
        | r :: _ :: rest when r.StartsWith("2 ", StringComparison.Ordinal) -> go rest { state with ChangedFiles = state.ChangedFiles + 1 }
        | r :: rest when r.StartsWith("1 ", StringComparison.Ordinal) || r.StartsWith("u ", StringComparison.Ordinal) || r.StartsWith("? ", StringComparison.Ordinal) ->
            go rest { state with ChangedFiles = state.ChangedFiles + 1 }
        | _ :: rest -> go rest state
    go (text.Split('\000') |> Array.toList) { Branch = None; Head = None; ChangedFiles = 0; ReadAt = readAt }

/// `gitState` with its time limit (milliseconds, for both git calls together).
let gitStateWithin (timeoutMs: int) (folder: string) : Result<GitState, string> =
    if not (Directory.Exists folder) then Error "the folder does not exist"
    elif not (isGitRepository folder) then Error "not a git repository"
    else
        let clock = Stopwatch.StartNew()
        // The path from the top of the working tree to here: anything but empty means git took a parent repository.
        match runGit folder [ "rev-parse"; "--show-prefix" ] timeoutMs with
        | Error e -> Error e
        | Ok prefix when prefix.Trim() <> "" -> Error "not a git repository of its own: git resolves it to a parent repository"
        | Ok _ ->
            let left = max 0 (timeoutMs - int clock.ElapsedMilliseconds)
            runGit folder [ "status"; "--porcelain=v2"; "--branch"; "-z"; "--untracked-files=all" ] left
            |> Result.map (fun text -> parseStatus text DateTime.UtcNow)

/// Branch, commit and number of changed files of the repo at `folder` (absolute), or the reason they are not known.
/// Read-only, at most about 5 seconds, and never the state of a parent repository.
let gitState (folder: string) : Result<GitState, string> = gitStateWithin 5_000 folder

/// `ids` and every repo they depend on, the direct ones first, over any number of steps (a cycle ends it).
let withDependencies (repos: Repo list) (ids: string list) : string list =
    let direct (id: string) = repos |> List.tryFind (fun r -> r.Id = id) |> Option.map (fun r -> r.DependsOn |> List.filter (fun d -> repos |> List.exists (fun x -> x.Id = d))) |> Option.defaultValue []
    let rec level (seen: string list) (now: string list) =
        match now |> List.collect direct |> List.distinct |> List.except seen with
        | [] -> seen
        | next -> level (seen @ next) next
    level ids ids

/// The absolute folder of a listed repo.
let folderOf (root: string) (repo: Repo) : string = absolute root repo.Path

// ---------------------------------------------------------------------------
// Changing the table: `workspace.repos` in the manifest, nothing else
// ---------------------------------------------------------------------------

let private stringArray (items: string list) : JsonArray =
    let a = JsonArray()
    for i in items do a.Add(JsonValue.Create i)
    a

let private entryJson (r: Repo) : JsonObject =
    let o = JsonObject()
    let text (key: string) (value: string option) = value |> Option.iter (fun v -> o[key] <- JsonValue.Create v)
    let texts (key: string) (values: string list) = if not values.IsEmpty then o[key] <- stringArray values
    o["id"] <- JsonValue.Create r.Id
    o["path"] <- JsonValue.Create r.Path
    text "role" r.Role
    texts "packs" r.Packs
    text "build" r.Build
    text "test" r.Test
    text "format" r.Format
    texts "depends_on" r.DependsOn
    text "target_branch" r.TargetBranch
    o

/// Reads the manifest, lets `change` edit the `repos` list and writes it back; an Error writes nothing.
let private changeTable (root: string) (change: JsonObject -> JsonArray -> Result<'a, string>) : Result<'a, string> =
    let path = manifestPath root
    match Settings.tryParseObject path with
    | None -> Error(manifestFault root |> Option.defaultValue "pipeline.manifest.json not found (run `reins install` first)")
    | Some manifest ->
        try
            let workspace =
                match manifest["workspace"] with
                | null -> Ok(JsonObject())
                | :? JsonObject as w -> Ok w
                | _ -> Error "workspace in pipeline.manifest.json is not an object; correct it by hand first"
            let repos =
                workspace
                |> Result.bind (fun w ->
                    match w["repos"] with
                    | null -> Ok(w, JsonArray())
                    | :? JsonArray as a -> Ok(w, a)
                    | _ -> Error "workspace.repos in pipeline.manifest.json is not a list; correct it by hand first")
            match repos with
            | Error e -> Error e
            | Ok(w, a) ->
                match change manifest a with
                | Error e -> Error e
                | Ok v ->
                    if isNull a.Parent then w["repos"] <- a
                    if isNull w.Parent then manifest["workspace"] <- w
                    Settings.writeObject path manifest
                    Ok v
        with ex ->
            Error ex.Message

/// Adds a repo to the table. Refused when it brings a problem the table did not have before (an older entry that is
/// broken already does not stand in the way). Returns the entry as written: the path in its spelling on disk, of a link its
/// own path and not where it leads.
let add (root: string) (repo: Repo) : Result<Repo, string> =
    match pathProblem repo.Path with
    | Some p -> Error p
    | None ->
        let onDisk =
            Path.GetRelativePath(PathSafety.onDiskCase root, PathSafety.onDiskCase (absolute root repo.Path)).Replace('\\', '/')
        let repo = { repo with Path = (if (pathProblem onDisk).IsNone then onDisk else normalizeRel repo.Path) }
        changeTable root (fun manifest entries ->
            let node = entryJson repo
            let listed = (parse manifest).Repos
            let before = validate root listed |> Set.ofList
            let after = snd (parseEntry entries.Count node) @ validate root (listed @ [ repo ])
            match after |> List.filter (fun p -> not (before.Contains p)) with
            | [] ->
                entries.Add node
                Ok repo
            | problems -> Error(String.Join("; ", problems |> List.map (fun p -> p.Message))))

/// Takes a repo out of the table; its folder is not touched. Refused while another repo depends on it.
let remove (root: string) (id: string) : Result<unit, string> =
    changeTable root (fun manifest entries ->
        let idOf (n: JsonNode | null) =
            match n with
            | :? JsonObject as o -> tryString o["id"] |> Option.map (fun s -> s.Trim())
            | _ -> None
        let at = entries |> Seq.indexed |> Seq.filter (fun (_, n) -> idOf n = Some id) |> Seq.map fst |> Seq.toList
        let listed = (parse manifest).Repos
        match at, listed |> List.filter (fun r -> r.Id <> id && List.contains id r.DependsOn) |> List.map (fun r -> r.Id) with
        | [], _ ->
            let known = if listed.IsEmpty then "none" else String.Join(", ", listed |> List.map (fun r -> r.Id))
            Error $"no repo '{id}' in the table (listed: {known})"
        | _, (_ :: _ as users) -> Error $"""repo '{id}' is named in depends_on of {String.Join(", ", users)}; change or remove those first"""
        | [ i ], [] ->
            entries.RemoveAt i
            Ok()
        | several, [] -> Error $"{several.Length} entries have the id '{id}'; correct pipeline.manifest.json by hand")

// ---------------------------------------------------------------------------
// CLI: reins repos detect | list | add | remove
// ---------------------------------------------------------------------------

/// The pre-commit secret hook of one repo folder (absolute) and what else `repos` asks modules that compile later, passed
/// in by the caller.
type HookTools =
    { /// Installs it: whether the hook is in place now, and the lines to print.
      Install: string -> bool * string list
      /// Why the commits of a repo cannot be scanned for secrets here (the workspace, the path of the repo).
      CannotScan: string -> string -> string option
      /// The agent cards that are out in the workspace now: session and key.
      CardsOut: string -> (string * string) list
      /// Whether it is installed, and one line about it.
      Status: string -> bool * string }

let private usage = "usage: reins repos detect [--json] | list [--json] | add <path> [--id X] [--role TEXT] [--packs a,b] [--build C] [--test C] [--format C] [--depends-on a,b] [--target-branch B] [--hook] | remove <id> [--target DIR] (see: reins help repos)"

let private jsonOptions =
    JsonSerializerOptions(WriteIndented = true, NewLine = "\n", Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

/// For a command in a text.
let quoted (s: string) = if s |> Seq.forall (fun c -> Char.IsLetterOrDigit c || "-_./".Contains c) then s else PipelineHome.quote s

/// (path, id it is listed under, id proposed for it) of every repo found.
let private proposal (listed: Repo list) (root: string) (d: Detected) : (string * string option * string) list =
    let same (path: string) (r: Repo) = (pathProblem r.Path).IsNone && PathSafety.isUnder (absolute root path) (folderOf root r)
    let mutable taken = listed |> List.map (fun r -> r.Id)
    [ for path in d.Found do
          match repoOf root listed path with
          | Some r when same path r -> yield path, Some r.Id, r.Id
          | _ ->
              let id = suggestId taken path
              taken <- id :: taken
              yield path, None, id ]

let private runDetect (root: string) (json: bool) (out: TextWriter) : int =
    let d = detect root
    let rows = proposal (read root).Repos root d
    if json then
        let o = JsonObject()
        let repos = JsonArray()
        for (path, listed, id) in rows do
            let r = JsonObject()
            r["id"] <- JsonValue.Create id
            r["path"] <- JsonValue.Create path
            r["listed"] <- JsonValue.Create listed.IsSome
            r["link_to"] <- (match d.Links.TryFind path with Some real -> JsonValue.Create real | None -> null)
            repos.Add r
        o["repos"] <- repos
        let skipped = JsonArray()
        for s in d.Skipped do
            let r = JsonObject()
            r["path"] <- JsonValue.Create s.Path
            r["reason"] <- JsonValue.Create(skipReasonText s.Reason)
            skipped.Add r
        o["skipped"] <- skipped
        out.WriteLine(o.ToJsonString jsonOptions)
    else
        out.WriteLine $"{rows.Length} git repo(s) below the workspace"
        for (path, listed, id) in rows do
            let link = match d.Links.TryFind path with Some real -> $" (a link to {real})" | None -> ""
            match listed with
            | Some i -> out.WriteLine $"- {path}{link}: listed as {i}"
            | None -> out.WriteLine $"- {path}{link}: not listed; add it with: reins repos add {quoted path} --id {id} --role \"<one line>\""
        for s in d.Skipped do
            if s.Reason <> IgnoredFolder then out.WriteLine $"skipped {s.Path} ({skipReasonText s.Reason})"
        match d.Skipped |> List.filter (fun s -> s.Reason = IgnoredFolder) |> List.map (fun s -> s.Path) with
        | [] -> ()
        | ignored -> out.WriteLine $"""not searched ({skipReasonText IgnoredFolder}): {String.Join(", ", ignored)}"""
    0

let private runList (hooks: HookTools option) (root: string) (json: bool) (out: TextWriter) (err: TextWriter) : int =
    let table = load root
    let table = { table with Problems = table.Problems @ packProblems root table.Repos @ testWarnings table.Repos }
    let hookOf (folder: string) (state: Result<GitState, string>) =
        match hooks, state with
        | Some h, Ok _ -> Some(h.Status folder)
        | _ -> None
    let linkTo (r: Repo) = if (pathProblem r.Path).IsNone then linkedFolder root r.Path else None
    let states =
        table.Repos
        |> List.toArray
        |> Array.Parallel.map (fun r ->
            let folder = folderOf root r
            let state = gitState folder
            r, state, hookOf folder state)
        |> Array.toList
    if json then
        let text (v: string option) : JsonNode | null = match v with Some s -> JsonValue.Create s | None -> null
        let messages (repo: string option) = table.Problems |> List.filter (fun p -> p.Repo = repo) |> List.map (fun p -> p.Message)
        let ids = table.Repos |> List.map (fun r -> r.Id)
        let o = JsonObject()
        let repos = JsonArray()
        for (r, state, hook) in states do
            let e = JsonObject()
            e["id"] <- JsonValue.Create r.Id
            e["path"] <- JsonValue.Create r.Path
            e["link_to"] <- text (linkTo r)
            e["role"] <- text r.Role
            e["packs"] <- stringArray r.Packs
            e["build"] <- text r.Build
            e["test"] <- text r.Test
            e["format"] <- text r.Format
            e["depends_on"] <- stringArray r.DependsOn
            e["target_branch"] <- text r.TargetBranch
            match state with
            | Ok s ->
                let g = JsonObject()
                g["branch"] <- text s.Branch
                g["head"] <- text s.Head
                g["changed_files"] <- JsonValue.Create s.ChangedFiles
                g["read_at"] <- JsonValue.Create(s.ReadAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", Globalization.CultureInfo.InvariantCulture))
                e["git"] <- g
                e["git_error"] <- null
            | Error reason ->
                e["git"] <- null
                e["git_error"] <- JsonValue.Create reason
            match hook with
            | Some(installed, _) -> e["pre_commit_hook"] <- JsonValue.Create installed
            | None -> ()
            e["problems"] <- stringArray (messages (Some r.Id))
            repos.Add e
        o["repos"] <- repos
        // problems of the table itself and of entries that could not be read
        o["problems"] <-
            table.Problems
            |> List.filter (fun p -> match p.Repo with Some i -> not (List.contains i ids) | None -> true)
            |> List.map (fun p -> p.Message)
            |> stringArray
        out.WriteLine(o.ToJsonString jsonOptions)
    else
        if table.Repos.IsEmpty && table.Problems.IsEmpty then
            out.WriteLine "no repos listed: the workspace is one repo, the folder itself (reins repos detect looks for others)"
        else
            out.WriteLine $"{table.Repos.Length} repo(s) in the workspace"
        for (r, state, hook) in states do
            let git =
                match state with
                | Ok s -> $"""{defaultArg s.Branch "(detached)"} {defaultArg s.Head "(no commit)"}, {s.ChangedFiles} changed file(s)"""
                | Error reason -> $"git state unknown: {reason}"
            let role = match r.Role with Some t -> $"; {t}" | None -> ""
            let deps = if r.DependsOn.IsEmpty then "" else $"""; depends on {String.Join(", ", r.DependsOn)}"""
            let scan =
                match hook with
                | Some(true, _) -> "; pre-commit secret hook"
                | Some(false, _) -> "; no pre-commit secret hook"
                | None -> ""
            let link = match linkTo r with Some real -> $", a link to {real}" | None -> ""
            out.WriteLine $"- {r.Id} ({r.Path}{link}): {git}{scan}{deps}{role}"
        for p in table.Problems do err.WriteLine $"WARN {p.Message}"
    0

let private addFlags = set [ "--id"; "--role"; "--packs"; "--build"; "--test"; "--format"; "--depends-on"; "--target-branch" ]

/// `reins repos …`. Exit 0 done, 1 refused (nothing written; with `--hook` also: the hook could not be installed), 2 bad
/// arguments.
let runCliWith (hooks: HookTools option) (cwd: string) (out: TextWriter) (err: TextWriter) (argv: string list) : int =
    let rec split (args: string list) (words: string list) (flags: Map<string, string>) =
        match args with
        | [] -> Ok(List.rev words, flags)
        | ("--json" | "--hook" as f) :: rest -> split rest words (Map.add f "" flags)
        | f :: rest when f = "--target" || addFlags.Contains f ->
            match rest with
            | v :: tail when not (v.StartsWith("--", StringComparison.Ordinal)) -> split tail words (Map.add f v flags)
            | _ -> Error $"missing value for {f}"
        | f :: _ when f.StartsWith("--", StringComparison.Ordinal) -> Error $"unknown argument {f}"
        | w :: rest -> split rest (w :: words) flags
    let bad (message: string) =
        err.WriteLine $"ERROR repos: {message} ({usage})"
        2
    let refused (verb: string) (message: string) =
        err.WriteLine $"ERROR repos {verb}: {message}; nothing was written"
        1
    match split argv [] Map.empty with
    | Error e -> bad e
    | Ok(words, flags) ->
        let root = Path.GetFullPath(Path.Combine(cwd, flags |> Map.tryFind "--target" |> Option.defaultValue "."))
        let given = flags |> Map.toList |> List.map fst |> List.filter (fun f -> f <> "--target")
        let only (allowed: string list) (run: unit -> int) =
            match given |> List.filter (fun f -> not (List.contains f allowed)) with
            | [] -> run ()
            | f :: _ -> bad $"{words.Head} does not take {f}"
        let json = flags.ContainsKey "--json"
        match words with
        | [ "detect" ] -> only [ "--json" ] (fun () -> runDetect root json out)
        | [ "list" ] -> only [ "--json" ] (fun () -> runList hooks root json out err)
        | [ "add"; path ] ->
            only ("--hook" :: Set.toList addFlags) (fun () ->
                // decision D2: only on the human's --hook, never by itself
                let installHook (r: Repo) =
                    match hooks with
                    | None ->
                        err.WriteLine "ERROR repos add: --hook is not available here; no hook was installed"
                        1
                    | Some h ->
                        let installed, lines = h.Install(folderOf root r)
                        for l in lines do (if installed then out else err).WriteLine $"{r.Id}: {l}"
                        if installed then 0 else 1
                let same (r: Repo) =
                    (pathProblem r.Path).IsNone && (pathProblem path).IsNone
                    && PathSafety.isUnder (absolute root path) (folderOf root r) && PathSafety.isUnder (folderOf root r) (absolute root path)
                let listed = (read root).Repos |> List.tryFind same
                match listed with
                // reins writes nothing through a link, and the hook would run for whoever else works in that folder
                | _ when flags.ContainsKey "--hook" && (pathFault root path).IsNone && (linkedFolder root path).IsSome ->
                    refused "add" $"path '{path}' is a link to {(linkedFolder root path).Value}, and reins installs no hook in a linked repo: it would also run for every other setup that uses that folder. Add the repo without --hook"
                | Some r when given = [ "--hook" ] ->
                    match pathFault root r.Path with
                    | Some p -> refused "add" p
                    | None -> installHook r
                | _ ->
                let text (flag: string) = flags |> Map.tryFind flag |> Option.map (fun s -> s.Trim()) |> Option.filter (fun s -> s <> "")
                let texts (flag: string) =
                    text flag
                    |> Option.map (fun s -> s.Split(',') |> Array.map (fun x -> x.Trim()) |> Array.filter (fun x -> x <> "") |> Array.distinct |> Array.toList)
                    |> Option.defaultValue []
                let id = text "--id" |> Option.defaultWith (fun () -> suggestId ((read root).Repos |> List.map (fun r -> r.Id)) path)
                let repo =
                    { Id = id
                      Path = path
                      Role = text "--role"
                      Packs = texts "--packs"
                      Build = text "--build"
                      Test = text "--test"
                      Format = text "--format"
                      DependsOn = texts "--depends-on"
                      TargetBranch = text "--target-branch" }
                match hooks |> Option.bind (fun h -> if (pathFault root path).IsNone then h.CannotScan root path else None) with
                | Some why -> refused "add" why
                | None ->
                match add root repo with
                | Ok r ->
                    out.WriteLine $"OK added repo '{r.Id}' ({r.Path}) to workspace.repos in pipeline.manifest.json"
                    match linkedFolder root r.Path with
                    | Some real -> out.WriteLine $"INFO {r.Path} is a link to {real}: what somebody else changes in that folder while a card is out counts as the change of the card; to work beside another setup, use a session copy (reins worktree add <session>)"
                    | None -> ()
                    for p in packProblems root [ r ] @ testWarnings [ r ] do err.WriteLine $"WARN {p.Message}"
                    for (session, key) in hooks |> Option.map (fun h -> h.CardsOut root) |> Option.defaultValue [] do
                        err.WriteLine $"WARN card {key} of session {session} is out and was dispatched without this repo, so step done will refuse it; its new start is: reins step next {session} --retry {key}"
                    if flags.ContainsKey "--hook" then installHook r else 0
                | Error e -> refused "add" e)
        | [ "remove"; id ] ->
            only [] (fun () ->
                match remove root id with
                | Ok() ->
                    out.WriteLine $"OK removed repo '{id}' from workspace.repos in pipeline.manifest.json; its folder is unchanged"
                    0
                | Error e -> refused "remove" e)
        | [] -> bad "no command given"
        | [ "add" ] -> bad "add needs the path of the repo, relative to the workspace"
        | [ "remove" ] -> bad "remove needs the id of the repo"
        | w :: _ -> bad $"""unexpected arguments '{String.Join(" ", words)}'"""

/// `runCliWith` without the hook functions: `--hook` is refused and `list` says nothing about hooks.
let runCli (cwd: string) (out: TextWriter) (err: TextWriter) (argv: string list) : int = runCliWith None cwd out err argv
