module Agentic.Tool.Worktree

// Spec 021 step 5 (FR-021 to FR-029): a session copy is a folder with the layout of the workspace, made of linked git
// worktrees: the root's own, and one of each listed repo at the same place in it. `add` makes one, `list` shows them,
// `remove` moves the sessions back into the workspace and takes the worktrees away.
//
// - What is a copy is told by git (`Repos.workspaceOfCopy`); `copy.json` in the per-user state of the copy keeps the
//   session it was made for and how far a `remove` got. Only with it the allowlist of the workspace counts there.
// - `remove` looks, moves, gives the folder another name, looks again and only then deletes: what is written into the copy
//   meanwhile is found, and the old name is free, so nothing is written to it unseen.
// - Git makes and forgets the worktrees. Never `--force`, never a folder or branch `add` did not make itself; a branch is
//   never deleted but the new one of an `add` that failed, and only while it still names the commit it was made on.
// - Per-user state, keyed by the folder: new in a copy, except the accepted allowlist, which is the workspace's
//   (`Secrets.allowlistOwner`). Gate records and memory lie in the main folder (`Repos.ownerOf`). `remove` brings the run
//   locks, the recorded answers, the ended runs and the usage of the sessions back; the prints and the baseline are of the
//   folder that is gone, and are made anew.

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// Making a worktree writes every file of a repo.
let private makeLimitMs = 600_000
let private readLimitMs = 60_000

let private sessionRx = Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant)

let private real (path: string) : string = try PathSafety.onDiskCase (PathSafety.realPath path) with _ -> Path.GetFullPath path
let private slashed (path: string) : string = path.Replace('\\', '/')
let private under (root: string) (rel: string) : string = if rel = "" then root else Path.GetFullPath(Path.Combine(root, rel))
let private nul (text: string) : string list = text.Split('\000') |> Array.filter (fun s -> s <> "") |> Array.toList
let private read (folder: string) (args: string list) = Repos.runGit folder args readLimitMs
let private names (n: int) (items: string list) = RepoChecks.shown n items
let private labelOf (rel: string) = if rel = "" then "the workspace folder" else rel

// ---------------------------------------------------------------------------
// The copies of a workspace (read only)
// ---------------------------------------------------------------------------

/// How far a `remove` has got, by content: what it moved is compared again before anything is deleted, also by the call
/// after one that was cut short.
type Removal =
    { /// The sessions and engine runs it moved to the workspace: their files with a mark of the content (`treeOf`).
      Sessions: Map<string, Map<string, string>>
      Runs: Map<string, Map<string, string>>
      /// Every check has passed and the deletion has begun: what is missing in the copy was deleted by it.
      Deleting: bool }

/// What `add` keeps about a copy, in the copy's per-user state.
type Note =
    { Session: string
      /// The branch of an `add` that has not come to its end.
      Making: string option
      Removing: Removal option }

let private asideOf = Repos.removalName
let private originalOf = Repos.nameBeforeRemoval

let private stateDirOf (folder: string) = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId folder)
let private notePath (folder: string) = Path.Combine(stateDirOf (originalOf folder), "copy.json")

let private readNote (folder: string) : Note option =
    try
        match Settings.tryParseObject (notePath folder) with
        | Some o ->
            let text (n: JsonNode | null) = match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None
            let marks (n: JsonNode | null) =
                match n with
                | :? JsonObject as o -> Map.ofSeq (seq { for KeyValue(f, v) in o do match text v with Some m -> yield f, m | None -> () })
                | _ -> Map.empty
            let trees (n: JsonNode | null) = match n with :? JsonObject as o -> Map.ofSeq (seq { for KeyValue(name, v) in o -> name, marks v }) | _ -> Map.empty
            text o["session"]
            |> Option.map (fun s ->
                { Session = s
                  Making = text o["making"]
                  Removing =
                    (match o["removing"] with
                     | :? JsonObject as r ->
                         Some
                             { Sessions = trees r["sessions"]
                               Runs = trees r["runs"]
                               Deleting = (match r["deleting"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false) }
                     | _ -> None) })
        | None -> None
    with _ -> None

let private writeNote (workspace: string) (folder: string) (note: Note) : Result<unit, string> =
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["workspace"] <- JsonValue.Create workspace
    o["folder"] <- JsonValue.Create(originalOf folder)
    o["session"] <- JsonValue.Create note.Session
    note.Making |> Option.iter (fun branch -> o["making"] <- JsonValue.Create branch)
    note.Removing
    |> Option.iter (fun r ->
        let trees (all: Map<string, Map<string, string>>) =
            let t = JsonObject()
            for KeyValue(name, marks) in all do
                let m = JsonObject()
                for KeyValue(file, mark) in marks do m[file] <- JsonValue.Create mark
                t[name] <- m
            t
        let x = JsonObject()
        x["sessions"] <- trees r.Sessions
        x["runs"] <- trees r.Runs
        x["deleting"] <- JsonValue.Create r.Deleting
        o["removing"] <- x)
    Registry.writeUserState (notePath folder) (o.ToJsonString() + "\n")

type private Entry = Repos.WorktreeEntry
let private entriesOf = Repos.worktreeEntries

type Condition =
    | Whole
    /// An `add` was cut short: repos may be missing.
    | HalfMade
    /// A `remove` was cut short after it had renamed the folder.
    | BeingRemoved
    /// Git does not know the folder as its worktree any more.
    | Broken
    | FolderGone

type Copy =
    { /// The folder it lies in now.
      Path: string
      /// The session it was made for; None when nothing says so.
      Session: string option
      Condition: Condition
      /// What is wrong, with the way out; None when it is whole. Nothing in it is read then.
      Problem: string option }

let private quote (path: string) = PipelineHome.quote path

let private samePath (a: string) (b: string) = (real a |> slashed).TrimEnd('/') = (real b |> slashed).TrimEnd('/')

/// The sessions with a folder in `folder`.
let sessionsIn (folder: string) : string list =
    (try Directory.GetDirectories(Path.Combine(folder, "_code_agent")) with _ -> [||])
    |> Array.map (fun d -> string (Path.GetFileName d))
    |> Array.filter (fun n -> not (n.StartsWith '.'))
    |> Array.sort
    |> Array.toList

/// Where the copies of a workspace go: `worktrees.dir` of the manifest (relative to the workspace), else the folder
/// `<workspace>.sessions` next to it. Second: it is the default.
let copiesFolder (workspace: string) : Result<string * bool, string> =
    let full = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    let fallback () =
        match Path.GetDirectoryName full with
        | null -> Error "the workspace is the top folder of a disk, so no folder lies next to it; set worktrees.dir in pipeline.manifest.json"
        | parent -> Ok(Path.Combine(parent, Path.GetFileName full + ".sessions"), true)
    match Repos.manifestFault workspace with
    | Some fault -> Error fault
    | None ->
    match Settings.tryParseObject (Repos.manifestPath workspace) |> Option.map (fun m -> m["worktrees"]) with
    | None
    | Some null -> fallback ()
    | Some(:? JsonObject as w) ->
        match w["dir"] with
        | null -> fallback ()
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, dir when not (String.IsNullOrWhiteSpace dir) -> 
                let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
                Ok(Path.GetFullPath(if dir.StartsWith "~/" then Path.Combine(home, dir.Substring 2) else Path.Combine(full, dir)), false)
            | _ -> Error "worktrees.dir in pipeline.manifest.json must be the path of a folder"
        | _ -> Error "worktrees.dir in pipeline.manifest.json must be the path of a folder"
    | Some _ -> Error "worktrees in pipeline.manifest.json must be an object with the key dir"

/// The session a copy is for: what `add` noted, else the folder's name when a session in it has it, else its only session
/// the workspace does not have, else the folder's name when it lies where `add` makes the copies.
let private sessionOf (workspace: string) (folder: string) : string option =
    match readNote folder with
    | Some n -> Some n.Session
    | None ->
        let folder' = originalOf folder
        let own = sessionsIn folder |> List.except (sessionsIn workspace)
        let name = string (Path.GetFileName folder')
        let whereAddMakesThem () =
            match copiesFolder workspace, Path.GetDirectoryName folder' with
            | Ok(dir, _), parent when not (isNull parent) -> samePath dir parent && sessionRx.IsMatch name
            | _ -> false
        if List.contains name own then Some name
        else
            match own with
            | [ one ] -> Some one
            | [] when whereAddMakesThem () -> Some name
            | _ -> None

/// Nothing is left of a worktree but, after a `remove` that was cut short at its very end, an empty folder.
let private isGone (folder: string) : bool =
    not (Directory.Exists folder) || (try Seq.isEmpty (Directory.EnumerateFileSystemEntries folder) with _ -> false)

/// The folders of the root's linked worktrees as git knows them. None of them is looked at: one may lie on a disk that is
/// gone. Also a folder that is gone and that only the repos still have worktrees in (`git worktree remove --force` of the
/// root's own leaves those).
let worktreeFolders (workspace: string) : string list =
    let entries (folder: string) = try entriesOf folder |> List.map (fun e -> e.Folder) with _ -> []
    if Repos.gitFolder workspace <> Repos.MainFolder then []
    else
        [ yield! entries workspace
          for r in Repos.listed workspace do
              for folder in entries (Repos.folderOf workspace r) do
                  if (slashed folder).EndsWith("/" + r.Path, StringComparison.Ordinal) then
                      let top = folder.Substring(0, folder.Length - r.Path.Length - 1)
                      if isGone top then yield top ]
        |> List.distinct

/// Delete the folder the copies lay in when nothing is left in it. It lies next to the workspace, not in it.
let private dropIfEmpty (dir: string) : unit =
    try
        if Directory.Exists dir && Seq.isEmpty (Directory.EnumerateFileSystemEntries dir) then
            PathSafety.unobserved (fun () -> PathSafety.withRoot dir (fun () -> PathSafety.SafeDir.Delete dir))
    with _ -> ()

/// The renamed folder of a copy that lay at `folder`: it has the name, and its `.git` names an entry of the workspace. A
/// folder somebody else gave that name is none.
let private renamedOf (workspace: string) (folder: string) : string option =
    let aside = asideOf folder
    try
        if aside = folder || not (Directory.Exists aside) || PathSafety.isLink aside then None
        else
            match Repos.gitDirOf aside, Repos.sharedGitDir workspace with
            | Some entry, Some common when File.Exists(Path.Combine(entry, "HEAD")) && samePath (Path.GetDirectoryName(entry) |> Option.ofObj |> Option.defaultValue "") (Path.Combine(common, "worktrees")) ->
                Some aside
            | _ -> None
    with _ -> None

/// The command that ends an `add` that was cut short.
let private repairCommand (folder: string) (session: string) (branch: string) : string =
    $"cd {quote folder} && reins worktree add {session}" + (if branch = session then "" else $" --branch {branch}")

/// A worktree of the root as a session copy, `folder` as git names it: any that holds a manifest, however it was made, and
/// one `add` noted (a `remove` that was cut short may have deleted its manifest already). One whose folder is gone counts
/// when `add` made it.
let copyAt (workspace: string) (folder: string) : Copy option =
    let original = originalOf folder
    let note = readNote original
    let sessionText = note |> Option.map (fun n -> n.Session) |> Option.defaultValue "<session>"
    let copy (path: string) (condition: Condition) (problem: string option) = Some { Path = path; Session = sessionOf workspace path; Condition = condition; Problem = problem }
    match renamedOf workspace original with
    | Some aside -> copy aside BeingRemoved (Some $"it was being removed when the command was cut short; run it again: reins worktree remove {sessionText}")
    | None when isGone folder ->
        note
        |> Option.bind (fun n ->
            match n.Removing with
            | Some r when r.Deleting -> copy folder FolderGone (Some $"it is removed but for what git lists; to end it: reins worktree remove {n.Session}")
            | _ -> copy folder FolderGone (Some $"the folder is gone or cannot be reached; it may have been moved, or lie on a disk that is not there now. If it is really gone, the human runs: reins worktree remove {n.Session} --folder-gone"))
    | None when not (File.Exists(Repos.manifestPath folder)) && note.IsNone -> None
    | None when Repos.isWorktreeOf workspace folder ->
        match note |> Option.bind (fun n -> n.Making) with
        | Some branch -> copy folder HalfMade (Some $"it was not made to the end; to complete it: {repairCommand folder sessionText branch}")
        | None -> copy folder Whole None
    | None when Directory.Exists(Path.Combine(folder, ".git")) ->
        copy folder Broken (Some $"another repository lies in this folder; move it somewhere else, then see reins worktree list")
    | None ->
        copy folder Broken (Some $"its .git file is missing or damaged, so git does not know it any more; repair it, nothing in the folder is changed by that: git -C {quote workspace} worktree repair")

/// The session copies of the workspace at `workspace`. No git is run.
let copiesOf (workspace: string) : Copy list = worktreeFolders workspace |> List.choose (copyAt workspace)

/// The sessions of a copy that are not (also) the workspace's: one that came with the commit is shown there, and one that a
/// `remove` cut short has moved already.
let ownSessions (workspace: string) (copy: Copy) : string list =
    let moved = match readNote copy.Path |> Option.bind (fun n -> n.Removing) with Some r -> [ for KeyValue(s, _) in r.Sessions -> s ] | None -> []
    sessionsIn copy.Path
    |> List.filter (fun s ->
        let there = Directory.Exists(Runs.sessionDir workspace s)
        not there || (Some s = copy.Session && not (List.contains s moved)))

/// The repos of a copy that are its own worktrees: those of its table and those of the workspace's.
let partsOf (workspace: string) (copy: string) : string list =
    [ for r in Repos.listed workspace @ Repos.listed copy do r.Path ]
    |> List.distinct
    |> List.filter (Repos.isCopyPart copy)

/// Listed repos a copy never got: nothing lies at their place and git has no worktree for it. A worktree of the root that
/// a person or an older tool made is like that, and so is one whose `add` was killed before there was a note.
let unmadeRepos (workspace: string) (copy: Copy) : string list =
    [ for r in Repos.listed workspace do
          let main = Repos.folderOf workspace r
          let place = under copy.Path r.Path
          if isGone place && Repos.gitFolder main = Repos.MainFolder && not (entriesOf main |> List.exists (fun e -> samePath e.Folder place)) then r.Path ]

/// The words for it, with the command that adds them; None when nothing is missing.
let private unmadeText (workspace: string) (copy: Copy) : string option =
    match unmadeRepos workspace copy with
    | [] -> None
    | repos ->
        let session = copy.Session |> Option.defaultValue "<session>"
        let branch = match Repos.gitState copy.Path with Ok { Branch = Some b } -> b | _ -> session
        Some $"""it has no worktree of {String.Join(", ", repos)}; to add them: {repairCommand copy.Path session branch}"""

// ---------------------------------------------------------------------------
// Git, with writes
// ---------------------------------------------------------------------------

let private change (folder: string) (args: string list) : Result<string, string> = Repos.writeGit folder args makeLimitMs

let private branchRef (branch: string) = "refs/heads/" + branch

let private refCommit (folder: string) (name: string) : string option =
    read folder [ "rev-parse"; "--verify"; "--quiet"; name + "^{commit}" ] |> Result.toOption |> Option.map (fun s -> s.Trim()) |> Option.filter (fun s -> s <> "")

/// `git status` of one working tree as (code, path), new files one by one. Not `RepoChecks.readNow`: that leaves out the
/// worktrees of other sessions, and here a worktree somebody made inside the copy is work that would be lost. A nested
/// repository is one entry that ends in `/`.
let private statusOf (folder: string) : Result<(string * string) list, string> =
    read folder [ "status"; "--porcelain=v2"; "--branch"; "-z"; "--untracked-files=all"; "--no-renames" ]
    |> Result.bind (fun text ->
        match RepoChecks.parseStatus text with
        | Some now -> Ok now.Entries
        | None -> Error "the output of git status was not understood")

/// Files git ignores; a nested repository is one entry that ends in `/`.
let private ignoredIn (folder: string) : Result<string list, string> =
    read folder [ "ls-files"; "--others"; "--ignored"; "--exclude-standard"; "-z" ] |> Result.map nul

/// A worktree of a copy: `Place` in it ("" is the root), and the repo in the workspace it belongs to.
type private Part = { Place: string; Repo: string; Folder: string; Entry: Entry }

/// Has git forget a worktree whose folder is gone.
let private forgetEntry (p: Part) : Result<unit, string> =
    change p.Repo [ "worktree"; "remove"; p.Entry.Folder ] |> Result.map ignore |> Result.mapError (fun e -> $"git did not forget the worktree {p.Folder}: {e}")

/// Deletes the folder of a worktree of the copy at `root` and has git forget it. The checks are done; what git does not track
/// goes first and `.git` last, so a call that was cut short, or that met a file it cannot delete, finds a worktree again in
/// which nothing is new. (`git worktree remove` alone refuses a repository that records others,
/// and `--force` would skip its checks too.) A link on the way to it leads out of the copy: nothing is deleted then.
let private drop (root: string) (p: Part) : Result<unit, string> =
    try
        if not (Directory.Exists p.Folder) then forgetEntry p
        elif not (Repos.isInPlace root p.Place) then Error $"{p.Folder} is reached through a link, so it is not deleted"
        else
            let dot = Path.Combine(p.Folder, ".git")
            // the journal of the tool's writes is one of a project; this folder lies outside any
            PathSafety.unobserved (fun () ->
                PathSafety.withRoot root (fun () ->
                    match read p.Folder [ "ls-files"; "--others"; "-z" ] with
                    | Error e when Path.Exists dot -> failwith e
                    | Error _ -> ()
                    | Ok text ->
                        // a `.gitignore` among them may be all that says that the others are ignored
                        let ignores, files = nul text |> List.partition (fun f -> ("/" + f).EndsWith("/.gitignore", StringComparison.Ordinal))
                        for f in files @ ignores do PathSafety.deleteTree (Path.Combine(p.Folder, f))
                    for e in Directory.GetFileSystemEntries p.Folder do if e <> dot then PathSafety.deleteTree e
                    PathSafety.deleteTree p.Folder))
            forgetEntry p
    with ex -> Error $"{p.Folder} could not be deleted: {ex.Message} (close what has it open, or make it writable; then run the command again)"

// ---------------------------------------------------------------------------
// Trees: compare and copy
// ---------------------------------------------------------------------------

/// The files of a folder with a mark of their content, links by their target. Path separators are `/`.
let private treeOf (folder: string) : Map<string, string> =
    let found = Dictionary<string, string>()
    let rec walk (dir: string) =
        for e in Directory.GetFileSystemEntries dir do
            let rel = slashed (Path.GetRelativePath(folder, e))
            if PathSafety.isLink e then found[rel] <- "link:" + defaultArg (PathSafety.linkTarget e) "?"
            elif Directory.Exists e then walk e
            else
                use stream = Registry.openShared e
                found[rel] <- Convert.ToHexString(SHA256.HashData stream)
    if Directory.Exists folder then walk folder
    found |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq

let private nameOf (rel: string) = rel.Substring(rel.LastIndexOf '/' + 1)

/// Files the desktop makes in the folders it shows.
let private isOfDesktop (rel: string) = List.contains (nameOf rel) [ ".DS_Store"; "Thumbs.db"; "desktop.ini" ]

/// The lock files of a session folder say nothing once the process is gone.
let private isLockFile (rel: string) = nameOf rel = ".lock" || nameOf rel = Runs.usageLockName || isOfDesktop rel

/// What `there` lacks of `here`, or holds with another content.
let private lacking (here: string) (there: string) : string list =
    let target = treeOf there
    [ for KeyValue(p, mark) in treeOf here do if not (isLockFile p) && target.TryFind p <> Some mark then p ]

// ---------------------------------------------------------------------------
// add
// ---------------------------------------------------------------------------

type AddOptions =
    { Root: string
      Session: string
      Branch: string option
      From: string option }

/// Folders of the workspace root whose files a copy needs (FR-023): `reins` wrote them, for the hosts of the manifest, and
/// git carries them over only when they are committed.
let private ownFiles (root: string) : string list =
    [ "pipeline.manifest.json"; ".agents"; ".specify" ]
    @ [ for h in Steps.manifestHosts (Settings.tryParseObject (Repos.manifestPath root)) do
            if h = "copilot" then yield! [ ".github/agents"; ".github/skills"; ".github/hooks"; ".github/prompts" ]
            elif List.contains ("." + h) Protected.hostDirs then yield "." + h ]

/// Files that may hold a key: nobody is told to commit one. The settings of a host hold one only in `env`.
let private mayHoldKey (root: string) (path: string) : bool =
    let name = path.Substring(path.LastIndexOf '/' + 1).ToLowerInvariant()
    name = "mcp.json" || name = ".mcp.json" || name.StartsWith ".env" || name.EndsWith "local-config.yml"
    || (name = "settings.json" && (match Settings.tryParseObject (Path.Combine(root, path)) with Some o -> o.ContainsKey "env" | None -> true))

/// Files below them that belong to one folder or one session, or that `reins` makes anew. Not in a commit by design.
let private notNeeded (path: string) : bool =
    let k = HandoffRules.pathKey path
    HandoffRules.isVolatile path
    || [ ".specify/workflows/runs/"; ".agents/memory/"; ".codesearch.db/" ] |> List.exists (fun d -> k.StartsWith(d, StringComparison.Ordinal))
    || k = ".specify/feature.json"
    || k = ".agents/pipeline.home"
    || k.EndsWith("/.ds_store", StringComparison.Ordinal)
    || k.Contains "/node_modules/"
    || k.Contains "/__pycache__/"

/// Tells the files `reins` wrote below `ownFiles` from those of the human, by its own records: the placement lock, the
/// manifests of Spec Kit, the registry, and what the package holds. Where a record is missing or cannot be read, a file in
/// the folder it is about counts as written by `reins`: a missing record must not turn a file the copy needs into a remark.
let private writtenByReins (root: string) : string -> bool =
    let key (path: string) = HandoffRules.pathKey(path.Replace(".agents/agents/../", ".agents/"))
    let agents = Path.Combine(root, ".agents")
    let lockPath = Placement.lockPath root
    let lockRead = (Settings.tryParseObject lockPath).IsSome
    let placed = [ for item in (Placement.readLock lockPath).Entries do for KeyValue(f, _) in item.Files -> ".agents/agents/" + Placement.filePath item f ]
    let manifests = try Directory.GetFiles(Path.Combine(root, ".specify", "integrations"), "*.manifest.json") |> Array.toList with _ -> []
    let specifyRead = not manifests.IsEmpty && manifests |> List.forall (fun m -> (Settings.tryParseObject m).IsSome)
    let generated = manifests |> List.collect (fun m -> (string (Path.GetFileName m)).Replace(".manifest.json", "") |> SpecKitReady.integrationFiles root)
    let registry = Settings.tryParseObject (Path.Combine(agents, "registry.json"))
    let rec paths (n: JsonNode | null) : string list =
        match n with
        | :? JsonObject as o ->
            [ for KeyValue(k, v) in o do
                  match v with
                  | :? JsonValue as x when k = "path" -> yield! (match x.TryGetValue<string>() with | true, s -> [ s ] | _ -> [])
                  | _ -> yield! paths v ]
        | :? JsonArray as a -> [ for x in a do yield! paths x ]
        | _ -> []
    let skills =
        registry
        |> Option.map (fun r -> [ for p in paths r["skills"] -> (string (Path.GetFileName(p.TrimEnd '/'))).ToLowerInvariant() ] |> Set.ofList)
        |> Option.defaultValue Set.empty
    let package = try Some(PipelineHome.resolveTargetHome root) with _ -> None
    let packaged (folders: string -> string list) (name: string) =
        match package with
        | None -> true
        | Some home -> folders home |> List.exists (fun d -> Path.Exists(Path.Combine(d, name)))
    let packs (home: string) (kind: string) = (try Directory.GetDirectories(Path.Combine(home, "packs")) |> Array.toList with _ -> []) |> List.map (fun p -> Path.Combine(p, kind))
    let extensions =
        try package |> Option.map (fun home -> [ for e in SpecKitPackages.loadPackageFile (SpecKitPackages.defaultPackagesFile home) do if e.Kind = "extension" then e.Id.ToLowerInvariant() ])
        with _ -> None
    let known = HashSet<string>(placed @ generated @ (registry |> Option.map paths |> Option.defaultValue []) |> List.map key, StringComparer.Ordinal)
    let single =
        [ "pipeline.manifest.json"; ".agents/registry.json"; ".agents/pack.lock.json"; ".agents/placement.lock.json"; ".agents/pipeline.recommendation.json"; ".agents/skill.md"
          ".specify/extensions.yml" ]
        @ [ for h in Protected.hostDirs do for f in [ "settings.json"; "hooks.json" ] -> h + "/" + f ]
    let rec wrote (path: string) : bool =
        let k = key path
        let parts = k.Split '/'
        let below (folder: string) = k.StartsWith(folder, StringComparison.Ordinal)
        known.Contains k
        || List.contains k single
        || (if below ".agents/agents/" then not lockRead
            elif below ".agents/scripts/" then not lockRead || (package.IsSome && packaged (fun home -> [ Path.Combine(home, "scripts") ]) (k.Substring ".agents/scripts/".Length))
            elif below ".agents/skills/" then registry.IsNone || skills.Contains parts[2] || packaged (fun home -> Path.Combine(home, "core", "skills") :: packs home "skills") parts[2]
            elif below ".agents/rules/" then packaged (fun home -> Path.Combine(home, "core", "rules") :: packs home "rules") parts[2]
            elif below ".agents/packs/" then true
            elif below ".specify/extensions/" then parts.Length < 4 || (match extensions with Some ids -> List.contains parts[2] ids | None -> true)
            elif below ".specify/" then not specifyRead
            elif parts.Length > 2 && parts[2].StartsWith("speckit", StringComparison.Ordinal) then true
            elif parts.Length > 2 && List.contains parts[1] [ "agents"; "rules"; "skills" ] then
                // the hosts read links to (on Windows, copies of) what lies in `.agents`
                let stem = Path.GetFileNameWithoutExtension parts[2]
                (try Directory.GetFileSystemEntries(Path.Combine(agents, parts[1])) with _ -> [||])
                |> Array.map (fun e -> string (Path.GetFileName e))
                |> Array.exists (fun n -> n.Equals(parts[2], StringComparison.OrdinalIgnoreCase) || (string (Path.GetFileNameWithoutExtension n)).Equals(stem, StringComparison.OrdinalIgnoreCase) && wrote $".agents/{parts[1]}/{n}")
            else false)
    wrote

/// The files of `reins` in the root that `commit` does not hold as they are now, and the files next to them that stay where
/// they are: the ignored ones `reins` did not write, which are ignored on purpose, and new ones that may hold a key.
let private notCommitted (root: string) (commit: string) : Result<string list * string list, string> =
    let ownFiles = ownFiles root
    let there = ownFiles |> List.filter (fun p -> let f = Path.Combine(root, p) in File.Exists f || Directory.Exists f)
    let list (args: string list) = if there.IsEmpty then Ok [] else read root ([ "ls-files"; "--others" ] @ args @ [ "-z"; "--" ] @ there) |> Result.map nul
    let changed = read root ([ "diff"; "--name-only"; "-z"; "--no-renames"; "--no-ext-diff"; commit; "--" ] @ ownFiles) |> Result.map nul
    match changed, list [ "--exclude-standard" ], list [ "--ignored"; "--exclude-standard" ] with
    | Error e, _, _
    | _, Error e, _
    | _, _, Error e -> Error $"git failed in the workspace folder: {e}"
    | Ok a, Ok b, Ok ignored ->
        let needed (files: string list) = files |> List.filter (notNeeded >> not)
        let keysNew, fresh = needed b |> List.partition (mayHoldKey root)
        let keys, ignored = needed ignored |> List.partition (mayHoldKey root)
        let own, others = if ignored.IsEmpty then [], [] else ignored |> List.partition (writtenByReins root)
        Ok(needed a @ fresh @ own |> List.distinct, keysNew @ keys @ others |> List.filter (fun p -> not (p.EndsWith '/')))

/// The command that opens the host of the workspace in a folder.
let private openCommand (folder: string) : string =
    let manifest = Settings.tryParseObject (Repos.manifestPath folder)
    let hosts = Steps.manifestHosts manifest
    let host = match HostAdapters.chooseLaneHostFor manifest hosts with Ok a -> a.Host | Error _ -> List.tryHead hosts |> Option.defaultValue "claude"
    let start = match host with "claude" | "copilot" | "gemini" | "opencode" -> host | "cursor" | "windsurf" -> host + " ." | _ -> ""
    $"cd {PipelineHome.quote folder}" + (if start = "" then "" else " && " + start)

/// One worktree to make: the folder of the repo in the workspace and the commit.
type private Plan = { Rel: string; Main: string; Commit: string }

/// Makes the worktrees one after the other. When one fails, what this call made is taken back, newest first, and nothing
/// else: a worktree only while git finds no change in it, its branch only while it names the commit it was made on. The root
/// stays while a worktree in it does, and then the reasons say how to go on by hand.
let private make (at: string -> unit) (target: string) (branch: string) (session: string) (workspace: string) (plans: Plan list) : Result<unit, string list> =
    let made = Stack<Plan>()
    let undo () : string list =
        let left = ResizeArray<string>()
        let kept = ResizeArray<Plan>()
        for p in made do
            let folder = under target p.Rel
            let own (path: string) = p.Rel = "" && plans |> List.exists (fun x -> x.Rel = path.TrimEnd '/')
            if p.Rel = "" && kept.Count > 0 then kept.Add p
            else
                let taken =
                    match entriesOf p.Main |> List.tryFind (fun e -> samePath e.Folder folder), statusOf folder with
                    | None, _ -> Ok()
                    | _, Error e -> Error e
                    | Some entry, Ok changes when changes |> List.forall (snd >> own) -> drop target { Place = p.Rel; Repo = p.Main; Folder = folder; Entry = entry }
                    | _ -> Error "there are files in it that git did not put there (a hook of the repo?)"
                match taken with
                | Error e ->
                    kept.Add p
                    left.Add $"{folder} could not be taken away again: {e}"
                | Ok() ->
                    match change p.Main [ "update-ref"; "-d"; branchRef branch; p.Commit ] with
                    | Error e -> left.Add $"the branch {branch} in {p.Main} is left: {e}"
                    | Ok _ -> ()
        if kept.Count > 0 then
            let branches = String.Join("; ", [ for p in kept -> $"git -C {quote p.Main} branch -d {branch}" ])
            left.Add
                $"""left as they are, each on its branch {branch}: {String.Join(", ", [ for p in kept -> under target p.Rel ])}. By hand: remove the cause and complete the copy with {repairCommand target session branch}; or give it up, in the workspace {workspace}: reins worktree remove {session} (it names what is in the way), then {branches}"""
        List.ofSeq left
    let rec go (rest: Plan list) =
        match rest with
        | [] -> Ok()
        | p :: tail ->
            let folder = under target p.Rel
            match change p.Main [ "worktree"; "add"; "--quiet"; "--no-track"; "-b"; branch; folder; p.Commit ] with
            | Ok _ ->
                made.Push p
                at $"made {p.Rel}"
                go tail
            | Error e ->
                // git makes the branch before the folder. The branch was not there before (`add` looked), so it is this call's
                let own =
                    if Directory.Exists folder && (entriesOf p.Main |> List.exists (fun x -> samePath x.Folder folder)) then
                        made.Push p
                        []
                    elif (refCommit p.Main (branchRef branch)) = Some p.Commit then
                        (match change p.Main [ "update-ref"; "-d"; branchRef branch; p.Commit ] with
                         | Ok _ -> []
                         | Error e -> [ $"the branch {branch} in {p.Main} is left: {e}" ])
                    else []
                Error($"{labelOf p.Rel}: git worktree add failed: {e}" :: own @ undo ())
    go plans

/// Names of the `.env*` files of a repo that git does not carry over. Names only: nothing here opens one.
let private envFiles (folder: string) (rel: string) : string list =
    match read folder [ "ls-files"; "--others"; "-z"; "--"; ":(glob)**/.env*"; ":(exclude,glob)**/node_modules/**" ] with
    | Ok text -> nul text |> List.filter (fun p -> not (p.EndsWith '/')) |> List.map (fun p -> if rel = "" then p else rel + "/" + p)
    | Error _ -> []

/// The session folder of the workspace goes along when no run was started there: the coordinator makes it before the first
/// card, and that card is what sends the session into a copy. Copied and compared first, then taken away.
let private takeSessionAlong (workspace: string) (copy: string) (session: string) : Result<bool, string> =
    let from, into = Runs.sessionDir workspace session, Runs.sessionDir copy session
    if not (Directory.Exists from) || Directory.Exists into then Ok false
    else
        try
            PathSafety.withRoot copy (fun () -> PathSafety.copyTree from into)
            match lacking from into with
            | [] ->
                PathSafety.withRoot workspace (fun () -> PathSafety.deleteTree from)
                Ok true
            | missing -> Error $"""the session folder {from} was not copied whole ({names 5 missing}); it stays where it is"""
        with ex -> Error $"the session folder {from} could not be moved: {ex.Message}"

/// Why the session of that name in the workspace cannot go into a copy.
let private sessionFault (workspace: string) (session: string) : string option =
    let folder = Runs.sessionDir workspace session
    let locks = match RunGuard.lockPath workspace session "x" |> Option.bind (fun p -> Option.ofObj (Path.GetDirectoryName p)) with Some d -> RunGuard.lockRunIdsIn d | None -> []
    let hasRuns = [ "runs"; "runs.archive" ] |> List.exists (fun d -> let p = Path.Combine(folder, d) in Directory.Exists p && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries p)))
    if not (Directory.Exists folder) then None
    elif hasRuns || not locks.IsEmpty then Some $"session '{session}' already works in {workspace} (it has a run there), so it stays there; take another session name for the copy"
    else
        match read workspace [ "--literal-pathspecs"; "ls-files"; "-z"; "--"; "_code_agent/" + session ] with
        | Ok text when text <> "" -> Some $"the folder _code_agent/{session} is committed in the workspace; take another session name for the copy"
        | _ -> None

let private noGitText = "the workspace folder is no git repository of its own, so no copy of it can be made (spec 021, FR-029); one session at a time works in it"

/// What stands in the way of a copy, whatever its name: the root, the table, the repos.
let private workspaceFaults (workspace: string) (listed: Repos.Repo list) : string list =
    let table = Repos.load workspace
    [ match Repos.gitFolder workspace with
      | Repos.MainFolder when Directory.Exists(Path.Combine(workspace, ".git")) -> ()
      | Repos.MainFolder -> yield "the git directory of the workspace lies elsewhere (its .git is a file), so a copy of it would not be known as one"
      | _ -> yield noGitText
      for p in table.Problems do if p.Blocks then yield $"workspace.repos: {p.Message}"
      for r in listed do
          let folder = Repos.folderOf workspace r
          match Repos.gitFolder folder with
          | Repos.SubmoduleFolder -> yield $"repo '{r.Id}' is a submodule of the workspace, and those get no worktree of their own in this version (spec 021, FR-029); one session at a time works in this workspace"
          | Repos.MainFolder when not (Directory.Exists(Path.Combine(folder, ".git"))) -> yield $"the git directory of repo '{r.Id}' lies elsewhere (its .git is a file), so it gets no worktree"
          | _ -> () ]

/// Listed repos whose place is a link in the commit a copy is made of: the copy would get the link, and work in the folder it
/// leads to instead of a worktree of its own.
let private committedLinks (commit: string) (workspace: string) (listed: Repos.Repo list) : string list =
    [ for r in listed do
          match read workspace [ "--literal-pathspecs"; "ls-tree"; "-z"; "--full-tree"; commit; "--"; r.Path ] with
          | Ok text when text.StartsWith("120000 ", StringComparison.Ordinal) ->
              yield $"repo '{r.Id}' is a link that is committed in the workspace, so a copy would get the link and share the folder behind it. Take it out of git (git rm --cached {quote r.Path}), name it in .gitignore and commit that; then run this command again"
          | Ok _ -> ()
          | Error e -> yield $"it is not known whether the workspace has {r.Path} in git: {e}" ]

/// The commit a new worktree starts from.
let private startOf (from: string option) (rel: string) (main: string) : Result<Plan, string> =
    match from, refCommit main (defaultArg from "HEAD") with
    | _, Some c -> Ok { Rel = rel; Main = main; Commit = c }
    | Some f, None -> Error $"{labelOf rel}: {f} names no commit there"
    | None, None -> Error $"{labelOf rel} has no commit yet, so no worktree can be made of it"

let private branchFaults (branch: string) (mains: (string * string) list) : string list =
    match mains with
    | [] -> []
    | (_, first) :: _ ->
        match read first [ "check-ref-format"; "--branch"; branch ] with
        | Error _ -> [ $"'{branch}' is no name git takes for a branch; give one with --branch" ]
        | Ok _ ->
            [ for (rel, main) in mains do
                  match read main [ "show-ref"; "--verify"; "--quiet"; branchRef branch ] with
                  | Ok _ -> $"{labelOf rel} has a branch '{branch}' already; give another name with --branch"
                  | Error _ -> () ]

let private uncommittedText (workspace: string) (rels: string list) : string list =
    [ for rel in rels do
          match Repos.gitState (under workspace rel) with
          | Ok s when s.ChangedFiles > 0 -> $"{labelOf rel} ({s.ChangedFiles} file(s))"
          | Ok _ -> ()
          | Error e -> $"{labelOf rel} (not known: {e})" ]

/// The lines after a copy was made or completed.
let private report (workspace: string) (copy: string) (session: string) (branch: string) (rels: string list) (along: bool) (ignored: string list) : string list =
    let dirty = uncommittedText workspace ("" :: (Repos.listed workspace |> List.map (fun r -> r.Path)))
    let env = [ for rel in "" :: (Repos.listed workspace |> List.map (fun r -> r.Path)) do yield! envFiles (under workspace rel) rel ] |> List.distinct
    [ $"OK copy of the workspace for session {session}: {copy}"
      $"""   new branch {branch} in {String.Join(", ", rels |> List.map labelOf)}"""
      if along then $"   the session folder _code_agent/{session} moved into it"
      if not dirty.IsEmpty then $"""WARN uncommitted work of the workspace is not in the copy: {String.Join(", ", dirty)}"""
      "INFO ignored files are not in the copy: installed packages, build output, secrets. Install what the work needs there."
      if not ignored.IsEmpty then $"INFO files next to those of reins that are not in the copy (ignored in the workspace, or they may hold a key); the human copies what is needed: {names 10 ignored}"
      if not env.IsEmpty then $"INFO .env files that stay in the workspace; the human copies what is needed: {names 20 env}"
      $"next: tell the human to open a new chat in that folder, for session {session}: {openCommand copy}" ]

/// The empty folders of the install, such as `docs/sdlc`: git does not hold them, and `verify` asks for some.
let private emptyFolders (workspace: string) (copy: string) : unit =
    let rec walk (dir: string) : unit =
        let rel = slashed (Path.GetRelativePath(workspace, dir))
        if not (PathSafety.isLink dir) && not (notNeeded (rel + "/")) then
            if Seq.isEmpty (Directory.EnumerateFileSystemEntries dir) then PathSafety.SafeDir.CreateDirectory(Path.Combine(copy, rel)) |> ignore
            else for d in Directory.GetDirectories dir do walk d
    PathSafety.withRoot copy (fun () ->
        PathSafety.SafeDir.CreateDirectory(Path.Combine(copy, "_code_agent")) |> ignore
        for top in [ ".agents"; ".specify"; "docs/sdlc" ] do
            let dir = Path.Combine(workspace, top)
            if Directory.Exists dir then walk dir)

/// What a new copy needs besides its files.
let private settle (workspace: string) (copy: string) (session: string) (now: DateTime) : Result<bool, string> =
    // no run of the copy is older than the tool: none counts as one from before agent steps
    match RunGuard.ensureMarker copy now with
    | Error e -> Error e
    | Ok _ ->
    emptyFolders workspace copy
    // it names the installed package on this machine, and is often ignored
    let home = Path.Combine(".agents", "pipeline.home")
    if File.Exists(Path.Combine(workspace, home)) && not (File.Exists(Path.Combine(copy, home))) then
        PathSafety.withRoot copy (fun () ->
            PathSafety.SafeDir.CreateDirectory(Path.Combine(copy, ".agents")) |> ignore
            PathSafety.SafeFile.Copy(Path.Combine(workspace, home), Path.Combine(copy, home)))
    writeNote workspace copy { Session = session; Making = None; Removing = None } |> Result.bind (fun () -> takeSessionAlong workspace copy session)

/// The manifests of the workspace and of a copy and what `reins` noted of it, those that are there and cannot be read. Which
/// repos have a worktree in the copy, and what an earlier call has done, is not known then.
let private unreadable (workspace: string) (copy: string) : string list =
    [ for root in List.distinct [ workspace; copy ] do
          match Settings.fault root "pipeline.manifest.json" with
          | Some f -> $"{root}: {f}; correct the file, then run the command again"
          | None -> ()
      match Settings.readObject (notePath copy) with
      | Settings.JsonFile.Unreadable why -> $"{notePath copy} cannot be read ({why}); it holds what reins noted of this copy. Correct the file, then run the command again"
      | _ -> () ]

/// FR-024: the listed repos a linked worktree of the root lacks.
let private complete (workspace: string) (copy: string) (o: AddOptions) (now: DateTime) : Result<string list, string list> =
    match unreadable workspace copy with
    | _ :: _ as faults -> Error faults
    | [] ->
    let note = readNote copy
    match note |> Option.map (fun n -> n.Session) with
    | Some other when not (PathSafety.sameName copy other o.Session) ->
        Error [ $"this folder is the copy of session '{other}'; for '{o.Session}' run reins worktree add {o.Session} in the workspace: {workspace}" ]
    | _ ->
        let branch = o.Branch |> Option.orElse (note |> Option.bind (fun n -> n.Making)) |> Option.defaultValue o.Session
        let isEmpty (folder: string) = not (File.Exists folder) && (not (Directory.Exists folder) || Seq.isEmpty (Directory.EnumerateFileSystemEntries folder))
        let listed = Repos.listed copy
        let missing = listed |> List.filter (fun r -> isEmpty (Repos.folderOf copy r))
        // the note below changes whose allowlist counts here, and no run goes on under another one than it began with
        let running = if note.IsSome then [] else Steps.openRuns copy
        let faults =
            [ for s in running |> List.map (fun r -> r.Session) |> List.distinct do
                  yield $"session '{s}' has a run in this folder that is not over, and this command would change whose secret allowlist counts in it. Let it end; or the human ends it, then the lane starts again: reins step close {s}; reins worktree add {o.Session}; reins step next {s} --spec <task>"
              for r in listed do
                  let main = Repos.folderOf workspace r
                  if PathSafety.isLink (Repos.folderOf copy r) then
                      yield $"{Repos.folderOf copy r} is a link, so work on repo '{r.Id}' here would change the folder behind it, and not a worktree of this copy. Delete the link here (when it is committed, take it out of git: git rm --cached {quote r.Path}, name it in .gitignore and commit that); then run this command again"
                  elif List.contains r missing then
                      match Repos.gitFolder main with
                      | Repos.MainFolder when Directory.Exists(Path.Combine(main, ".git")) -> ()
                      | Repos.SubmoduleFolder -> yield $"repo '{r.Id}' is a submodule of the workspace, and those get no worktree of their own in this version (spec 021, FR-029)"
                      | _ -> yield $"repo '{r.Id}' is not in the workspace {workspace}, so no worktree of it can be made"
              yield! branchFaults branch [ for r in missing -> r.Path, Repos.folderOf workspace r ]
              yield! Option.toList (sessionFault workspace o.Session) ]
        let plans = if faults.IsEmpty then missing |> List.map (fun r -> startOf o.From r.Path (Repos.folderOf workspace r)) else []
        match faults @ (plans |> List.choose (fun p -> match p with Error e -> Some e | Ok _ -> None)) with
        | _ :: _ as faults -> Error faults
        | [] ->
            make ignore copy branch o.Session workspace (plans |> List.choose Result.toOption)
            |> Result.bind (fun () ->
                // a session may work here: these files are the tool's, and no change of an agent
                PathSafety.withRoot copy (fun () -> for r in missing do Protected.observe true (Path.Combine(Repos.folderOf copy r, ".git")))
                match settle workspace copy o.Session now with
                | Error e -> Error [ e ]
                | Ok along when missing.IsEmpty ->
                    Ok
                        [ $"OK this folder is a copy of the workspace {workspace} already, and has every listed repo: {copy}"
                          if along then $"   the session folder _code_agent/{o.Session} moved into it"
                          $"next: work here in a chat that was opened in this folder: {openCommand copy}" ]
                | Ok along -> Ok(report workspace copy o.Session branch (missing |> List.map (fun r -> r.Path)) along []))

/// `reins worktree add`: the lines to print, or every reason why nothing was made.
let addWatched (at: string -> unit) (o: AddOptions) (now: DateTime) : Result<string list, string list> =
    let root = real o.Root
    if not (sessionRx.IsMatch o.Session) || o.Session.EndsWith '.' || o.Session.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) then
        Error [ $"'{o.Session}' is no session name a folder and a branch can have (letters, digits, '_', '-' and '.', not at the end)" ]
    elif not (File.Exists(Repos.manifestPath root)) then Error [ $"there is no pipeline.manifest.json in {root}; run this in the workspace" ]
    elif (Repos.gitExecutable ()).IsNone then Error [ Repos.noGit ]
    else
    match Repos.gitFolder root, Repos.workspaceOfCopy root with
    | Repos.LinkedWorktreeFolder, Some workspace -> complete (real workspace) root o now
    | Repos.LinkedWorktreeFolder, None -> Error [ "this folder is a linked worktree of a repository in whose main folder reins is not installed" ]
    | _ ->
        let listed = Repos.listed root
        match workspaceFaults root listed with
        | _ :: _ as faults -> Error faults
        | [] ->
            let branch = defaultArg o.Branch o.Session
            let mains = ("", root) :: [ for r in listed -> r.Path, Repos.folderOf root r ]
            let plans = mains |> List.map (fun (rel, main) -> startOf o.From rel main)
            let place = copiesFolder root |> Result.map (fun (dir, _) -> Path.Combine(dir, o.Session))
            // a copy of that name which somebody has to look at first: its own words, and nothing about its branches
            let half =
                match place with
                | Ok target ->
                    copiesOf root
                    |> List.tryFind (fun c -> samePath (originalOf c.Path) target)
                    |> Option.bind (fun c -> (if c.Condition = Whole then unmadeText root c else c.Problem) |> Option.map (fun why -> c, why))
                | Error _ -> None
            match half with
            | Some(c, why) -> Error [ $"there is a copy for session '{o.Session}' already: {c.Path}: {why}" ]
            | None ->
            let held = plans.Head |> Result.toOption |> Option.map (fun p -> notCommitted root p.Commit)
            let faults =
                [ for p in plans do match p with Error e -> yield e | Ok _ -> ()
                  match plans.Head with Ok p -> yield! committedLinks p.Commit root listed | Error _ -> ()
                  yield! branchFaults branch mains
                  match place with
                  | Error e -> yield e
                  | Ok target ->
                      if Directory.Exists target || File.Exists target then
                          yield $"{target} is there already; reins worktree list shows the copies. Take another session name, or have the human look at that folder"
                      let holds (outer: string) = PathSafety.isUnder (real outer) (real target)
                      for r in listed do if holds (Repos.folderOf root r) then yield $"{target} lies inside the repo '{r.Id}'; change worktrees.dir in pipeline.manifest.json"
                      if holds (Path.Combine(root, ".git")) then yield $"{target} lies inside .git; change worktrees.dir in pipeline.manifest.json"
                  yield! Option.toList (sessionFault root o.Session)
                  match held with
                  | None
                  | Some(Ok([], _)) -> ()
                  | Some(Error e) -> yield e
                  | Some(Ok(files, _)) ->
                      let where = match o.From with Some f -> $" to {f}" | None -> ""
                      yield $"a copy holds what is committed, and these files of reins are not (or not as they are now): {names 10 files}. The human commits them{where}, then this command is run again" ]
            match faults, place with
            | _ :: _, _ -> Error faults
            | [], Error e -> Error [ e ]
            | [], Ok target ->
                let parent = Path.GetDirectoryName target |> Option.ofObj |> Option.defaultValue target
                let parentWasThere = Directory.Exists parent
                // first, so that a call that is cut short leaves a copy that says what it is
                match writeNote root (real target) { Session = o.Session; Making = Some branch; Removing = None } with
                | Error e -> Error [ e ]
                | Ok() ->
                match make at target branch o.Session root (plans |> List.choose Result.toOption) with
                | Error e ->
                    if isGone target then Registry.deleteUserStateTree (notePath (real target))
                    if not parentWasThere then dropIfEmpty parent
                    Error e
                | Ok() ->
                    let copy = real target
                    match settle root copy o.Session now with
                    | Error e -> Error [ $"the copy {copy} was made, but {e}" ]
                    | Ok along -> Ok(report root copy o.Session branch (mains |> List.map fst) along (match held with Some(Ok(_, ignored)) -> ignored | _ -> []))

/// One `add` or `remove` of a workspace at a time: the second would look at what the first is about to change. The lock goes
/// with the process.
let private oneAtATime (folder: string) (f: unit -> Result<string list, string list>) : Result<string list, string list> =
    let workspace = let here = real folder in Repos.workspaceOfCopy here |> Option.map real |> Option.defaultValue here
    if not (File.Exists(Repos.manifestPath workspace)) then f ()
    else
        match Registry.withUserStateLock (Path.Combine(stateDirOf workspace, "worktree.lock")) 3000 f with
        | Ok(Some result) -> result
        | Ok None -> Error [ "another reins worktree add or remove works in this workspace now; run the command again when it has ended" ]
        | Error e -> Error [ e ]

let add (o: AddOptions) (now: DateTime) = oneAtATime o.Root (fun () -> addWatched ignore o now)

// ---------------------------------------------------------------------------
// list
// ---------------------------------------------------------------------------

type PartState =
    { Rel: string
      Git: Result<Repos.GitState, string>
      /// Commits that no other branch holds, here or on a server as last fetched.
      OnlyHere: int option }

type CopyState =
    { Copy: Copy
      Parts: PartState list
      /// `openRuns` of the folder, and its sessions.
      Open: Steps.OpenRun list
      Sessions: string list }

let private onlyHere (folder: string) (branch: string option) : int option =
    let others = match branch with Some b -> [ $"--exclude={b}"; "--branches"; "--remotes"; "--tags" ] | None -> [ "--branches"; "--remotes"; "--tags" ]
    match read folder ([ "rev-list"; "--count"; "HEAD"; "--not" ] @ others) with
    | Ok n -> (match Int32.TryParse(n.Trim()) with | true, v -> Some v | _ -> None)
    | Error _ -> None

let stateOf (workspace: string) (copy: Copy) : CopyState =
    if copy.Problem.IsSome then { Copy = copy; Parts = []; Open = []; Sessions = [] }
    else
        { Copy = copy
          Parts =
            [ for rel in "" :: partsOf workspace copy.Path do
                  let folder = under copy.Path rel
                  let git = Repos.gitState folder
                  { Rel = rel; Git = git; OnlyHere = (match git with Ok s -> onlyHere folder s.Branch | Error _ -> None) } ]
          Open = Steps.openRuns copy.Path
          Sessions = ownSessions workspace copy }

let private stateText (s: CopyState) : string =
    match s.Copy.Problem, s.Open with
    | Some p, _ -> p
    | None, [] -> "no open run"
    | None, runs -> String.Join("; ", runs |> List.map Steps.describeOpenRun)

let private listText (workspace: string) (states: CopyState list) : string list =
    [ if states.IsEmpty then "no copies of this workspace (reins worktree add <session> makes one)"
      for s in states do
          let session = defaultArg s.Copy.Session "?"
          $"{session}: {s.Copy.Path}"
          $"  state: {stateText s}"
          if s.Copy.Problem.IsNone then
              match unmadeText workspace s.Copy with
              | Some why -> $"  {why}"
              | None -> ()
          for p in s.Parts do
              match p.Git with
              | Ok g ->
                  let branch = match g.Branch with Some b -> $"branch {b}" | None -> "no branch (detached HEAD)"
                  let only = match p.OnlyHere with Some n -> $"{n}" | None -> "?"
                  $"  {labelOf p.Rel}: {branch}, {g.ChangedFiles} uncommitted file(s), {only} commit(s) in no other branch"
              | Error e -> $"  {labelOf p.Rel}: {e}" ]

let private listJson (workspace: string) (states: CopyState list) : JsonObject =
    let text (s: string option) : JsonNode | null = match s with Some v -> JsonValue.Create v | None -> null
    let o = JsonObject()
    o["workspace"] <- JsonValue.Create workspace
    let copies = JsonArray()
    for s in states do
        let c = JsonObject()
        c["session"] <- text s.Copy.Session
        c["path"] <- JsonValue.Create s.Copy.Path
        c["open"] <- JsonValue.Create(not s.Open.IsEmpty)
        c["state"] <- JsonValue.Create(stateText s)
        let sessions = JsonArray()
        for x in s.Sessions do sessions.Add(JsonValue.Create x)
        c["sessions"] <- sessions
        c["problem"] <- text s.Copy.Problem
        let repos = JsonArray()
        for p in s.Parts do
            let r = JsonObject()
            r["path"] <- JsonValue.Create(if p.Rel = "" then "." else p.Rel)
            match p.Git with
            | Ok g ->
                r["branch"] <- text g.Branch
                r["changed_files"] <- JsonValue.Create g.ChangedFiles
            | Error e -> r["problem"] <- JsonValue.Create e
            r["commits_only_here"] <- (match p.OnlyHere with Some n -> JsonValue.Create n :> JsonNode | None -> null)
            repos.Add r
        c["repos"] <- repos
        copies.Add c
    o["copies"] <- copies
    o

// ---------------------------------------------------------------------------
// remove
// ---------------------------------------------------------------------------

/// Folders that a command makes again: their files are no loss.
let private builtFolders =
    Repos.ignoredFolders
    |> Seq.filter (fun n -> not (List.contains n [ ".agents"; ".claude"; ".cursor"; ".windsurf"; ".codex"; ".gemini"; ".opencode"; "_code_agent"; ".specify"; ".beads"; ".vscode"; ".idea" ]))
    |> fun names -> HashSet<string>(Seq.append names [ "dist"; "build"; "target"; "coverage"; ".next"; ".nuxt"; ".dart_tool"; ".pytest_cache"; ".mypy_cache"; ".session-ui"; "Pods"; "DerivedData" ], StringComparer.OrdinalIgnoreCase)

/// Settings and secrets of the human, wherever they lie.
let private isEnv (path: string) : bool = (nameOf path).StartsWith(".env", StringComparison.OrdinalIgnoreCase)

/// Only for files: a repository below such a folder has commits of its own.
let private isBuilt (path: string) : bool =
    let segments = path.TrimEnd('/').Split '/'
    not (isEnv path)
    && (segments |> Array.truncate (if path.EndsWith '/' then segments.Length else segments.Length - 1) |> Array.exists builtFolders.Contains
        || isOfDesktop path)

let private sessionsPrefix = "_code_agent/"
let private enginePrefix = ".specify/workflows/runs/"

/// The session (or engine run) a path of the root belongs to.
let private partAfter (prefix: string) (path: string) : string option =
    if not (path.StartsWith(prefix, StringComparison.Ordinal)) then None
    else
        match path.Substring(prefix.Length).Split '/' with
        | parts when parts.Length > 1 && parts[0] <> "" -> Some parts[0]
        | _ -> None

/// Files that point one folder at its feature, or that the tool makes anew.
let private isFolderState (path: string) : bool =
    let k = HandoffRules.pathKey path
    k = ".specify/feature.json" || k = ".agents/pipeline.home" || HandoffRules.isVolatile path || k.StartsWith(".codesearch.db/", StringComparison.Ordinal)

let private sameFile (a: string) (b: string) : bool =
    try File.Exists a && File.Exists b && not (PathSafety.isLink a) && FileInfo(a).Length = FileInfo(b).Length && Secrets.fileSha a = Secrets.fileSha b
    with _ -> false

/// What git was in the middle of in a worktree.
let private underway (gitDir: string) : string option =
    [ "rebase-merge", "a rebase"; "rebase-apply", "a rebase"; "MERGE_HEAD", "a merge"; "CHERRY_PICK_HEAD", "a cherry-pick"; "REVERT_HEAD", "a revert"; "BISECT_LOG", "a bisect" ]
    |> List.tryFind (fun (f, _) -> let p = Path.Combine(gitDir, f) in File.Exists p || Directory.Exists p)
    |> Option.map snd

/// `.gitignore` of the root when all that is new in it are lines `reins` adds by itself (the first card of a session does).
let private onlyOwnIgnores (folder: string) : bool =
    let lines (text: string) = text.Split '\n' |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> "") |> Set.ofArray
    let own = Set.ofList (Tools.statusIgnoreEntry :: Apply.ignoreEntries)
    match read folder [ "show"; "HEAD:.gitignore" ] with
    | Error _ -> false
    | Ok was ->
        try
            let was, now = lines was, lines (File.ReadAllText(Path.Combine(folder, ".gitignore")))
            Set.isSubset was now && Set.isSubset (now - was) own
        with _ -> false

/// Folders the index records as a commit of another repository that have a repository of their own on disk. Git status says
/// nothing about one that is at that commit, whatever branches it has. Submodules git made here keep theirs in `modules`.
let private recordedRepos (p: Part) : Result<string list, string> =
    read p.Folder [ "ls-files"; "-s"; "-z" ]
    |> Result.map (fun text ->
        [ for l in nul text do
              if l.StartsWith("160000 ", StringComparison.Ordinal) then
                  let path = l.Substring(l.IndexOf '\t' + 1)
                  let folder = Path.Combine(p.Folder, path)
                  if Path.Exists(Path.Combine(folder, ".git")) then
                      let ofGit = Repos.gitDirOf folder |> Option.exists (fun d -> PathSafety.isUnder (real (Path.Combine(p.Entry.GitDir, "modules"))) (real d))
                      if not ofGit then path + "/" ])

/// Bare repositories among ignored files: git lists what is in them file by file.
let private bareRepos (folder: string) (files: string list) : string list =
    [ for f in files do
          if f.EndsWith("/HEAD", StringComparison.Ordinal) then
              let dir = f.Substring(0, f.Length - "/HEAD".Length)
              let full = Path.Combine(folder, dir)
              if Directory.Exists(Path.Combine(full, "objects")) && Directory.Exists(Path.Combine(full, "refs")) then dir + "/" ]

/// Tells whether a file is the one that was looked at before.
let private stampOf (path: string) : string =
    try
        if PathSafety.isLink path then "link:" + defaultArg (PathSafety.linkTarget path) "?"
        else let f = FileInfo path in $"{f.Length}:{f.LastWriteTimeUtc.Ticks}"
    with _ -> "?"

/// Why the worktree of one repo cannot go, and the ignored files that would be lost with it, each with its `stampOf`. `moving`: the sessions that
/// go to the workspace, `parts` the listed repos in the root. `resumed`: an earlier `remove` was cut short here after every check, so deleted files are its own.
let private lossesOf (moving: string -> bool) (resumed: bool) (parts: string list) (p: Part) : string list * (string * string) list =
    let shown (path: string) = if p.Place = "" then path else p.Place + "/" + path
    let ofRoot = p.Place = ""
    let goesAlong (path: string) = ofRoot && ((partAfter sessionsPrefix path |> Option.exists moving) || (partAfter enginePrefix path).IsSome || isFolderState path)
    let isPart (path: string) = ofRoot && List.contains (path.TrimEnd '/') parts
    let isNested (path: string) = path.EndsWith '/'
    let modules = Path.Combine(p.Entry.GitDir, "modules")
    match statusOf p.Folder, ignoredIn p.Folder, Repos.gitState p.Folder, RepoChecks.hiddenEdits (read p.Folder) p.Folder, recordedRepos p with
    | Error e, _, _, _, _
    | _, Error e, _, _, _
    | _, _, Error e, _, _
    | _, _, _, Error e, _
    | _, _, _, _, Error e -> [ $"{labelOf p.Place} cannot be read: {e}" ], []
    | Ok entries, Ok ignored, Ok git, Ok hidden, Ok recorded ->
        let dirty =
            entries
            |> List.filter (fun (code, path) -> (isNested path || not (goesAlong path)) && not (isPart path) && not (ofRoot && path = ".gitignore" && onlyOwnIgnores p.Folder) && not (code = "??" && isOfDesktop path) && not (resumed && (code = ".D" || code = " D")))
            |> List.map snd
        // `--drop-ignored` is for files: a repository in there has commits of its own, also below a build folder
        let bare = bareRepos p.Folder (ignored |> List.filter (goesAlong >> not))
        let nested = (ignored |> List.filter isNested) @ recorded @ bare |> List.filter (isPart >> not) |> List.distinct
        let lost =
            [ for path in ignored do
                  if not (isNested path) && not (isPart path) && not (isBuilt path) && not (goesAlong path) && not (sameFile (Path.Combine(p.Folder, path)) (Path.Combine(p.Repo, path))) then shown path, stampOf (Path.Combine(p.Folder, path)) ]
        let faults =
            [ match p.Entry.Locked with
              | Some why ->
                  let reason = if why = "" then "" else $" ({HandoffRules.oneLine why})"
                  yield $"the worktree of {labelOf p.Place} is locked{reason}; the human unlocks it: git -C {PipelineHome.quote p.Repo} worktree unlock {PipelineHome.quote p.Folder}"
              | None -> ()
              match underway p.Entry.GitDir with
              | Some what -> yield $"{labelOf p.Place} is in the middle of {what}; end or abort it"
              | None -> ()
              if resumed && not dirty.IsEmpty then yield $"{labelOf p.Place} has files that are new or changed since its deletion began ({names 8 (dirty |> List.map shown)}); move them somewhere else, then run the command again"
              elif not dirty.IsEmpty then yield $"{labelOf p.Place} has uncommitted work ({names 8 (dirty |> List.map shown)}); commit it, or put it somewhere else"
              if not hidden.IsEmpty then yield $"{labelOf p.Place} has changes git was told not to look at, with skip-worktree or assume-unchanged ({names 8 (hidden |> List.map shown)}); put them somewhere else, or end the mark (git update-index --no-skip-worktree --no-assume-unchanged <file>) and commit them"
              if not nested.IsEmpty then yield $"{labelOf p.Place} holds a repository of its own ({names 5 (nested |> List.map shown)}); move it somewhere else"
              if git.Branch.IsNone then
                  match onlyHere p.Folder None with
                  | Some 0 -> ()
                  | Some n -> yield $"{labelOf p.Place} is on no branch and has {n} commit(s) that no branch holds; keep them with: git -C {PipelineHome.quote p.Folder} switch -c <name>"
                  | None -> yield $"{labelOf p.Place} is on no branch, and it is not known whether a branch holds its commits"
              if Directory.Exists modules && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries modules)) then
                  yield $"{labelOf p.Place} has submodules checked out, and their commits lie only in this copy; push what is needed, then: git -C {PipelineHome.quote p.Folder} submodule deinit --all, and delete {modules}" ]
        faults, lost

/// Copies one folder to the workspace: under another name first, then compared, then renamed. Nothing when the workspace
/// has all of it already (an earlier call was cut short).
let private moveIn (at: string -> unit) (workspace: string) (from: string) (into: string) : Result<unit, string> =
    if (Directory.Exists into) && (lacking from into).IsEmpty then Ok()
    elif Directory.Exists into then Error $"{into} is there already with another content"
    else
        let incoming = Path.Combine(Path.GetDirectoryName into |> Option.ofObj |> Option.defaultValue workspace, $".incoming-{Path.GetFileName into}")
        try
            PathSafety.withRoot workspace (fun () ->
                PathSafety.deleteTree incoming
                PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName into |> Option.ofObj |> Option.defaultValue workspace) |> ignore
                PathSafety.copyTree from incoming
                at $"copied _code_agent/{Path.GetFileName into}"
                for f in Directory.GetFiles(incoming, "*", SearchOption.AllDirectories) do
                    if isLockFile (slashed f) then PathSafety.SafeFile.Delete f
                match lacking from incoming with
                | [] ->
                    PathSafety.SafeDir.Move(incoming, into)
                    Ok()
                | missing ->
                    PathSafety.deleteTree incoming
                    let links, others = missing |> List.partition (fun f -> PathSafety.isLink (Path.Combine(from, f)))
                    let why =
                        [ if not links.IsEmpty then $"links are not copied: {names 5 links}"
                          if not others.IsEmpty then $"changed while it was copied: {names 5 others} (something still works there)" ]
                    Error $"""{from} could not be copied whole; {String.Join("; ", why)}""")
        with ex -> Error $"{from} could not be copied to the workspace: {ex.Message}"

/// The per-user state of a session that is over: its run locks (now of the workspace), its recorded answers, which runs
/// ended, and what its usage was counted from.
let private moveState (workspace: string) (copy: string) (session: string) (now: DateTime) : Result<unit, string> =
    let folderOf (root: string) = RunGuard.lockPath root session "x" |> Option.bind (fun p -> Option.ofObj (Path.GetDirectoryName p))
    match folderOf copy, folderOf workspace with
    | Some from, Some into when Directory.Exists from ->
        let runs = RunGuard.lockRunIdsIn from
        let results =
            [ for r in runs do
                  match RunGuard.read copy session r with
                  | Ok(Some l) -> RunGuard.write workspace { l with ProjectRoot = RunGuard.canonicalRoot workspace; AllowlistOwner = RunGuard.allowlistOwner workspace }
                  | Ok None -> Ok()
                  | Error e -> Error e
              for name in [ yield! runs |> List.map (fun r -> r + ".answers.json"); "session.ended.json"; "session.usage.json" ] do
                  let file = Path.Combine(from, name)
                  if File.Exists file then Registry.writeUserState (Path.Combine(into, name)) (File.ReadAllText file) ]
        match results |> List.tryPick (fun r -> match r with Error e -> Some e | Ok() -> None) with
        | Some e -> Error e
        | None ->
            // Spec 018 T015: a gate still open leaves a record, as with `step close`
            for r in runs do
                match RunGuard.read workspace session r with
                | Ok(Some l) -> (try ReviewParts.recordAbandoned copy workspace now session l "closed" |> ignore with _ -> ())
                | _ -> ()
            // an aborted run keeps its lock until a restart: in the workspace it would keep the Bash guard on for good
            // and in the copy the ones that are open after this are new
            for r in runs do for f in [ workspace; copy ] do RunGuard.markEnded f session r RunGuard.endedReleased now |> ignore
            Ok()
    | _ -> Ok()

type RemoveOptions =
    { Workspace: string
      Session: string
      /// The human has seen the names of the ignored files that go with the copy.
      DropIgnored: bool
      /// The human says that a folder which is away is really gone.
      FolderGone: bool }

/// The copy a session name means: the one made for it, or the one that holds a session of that name.
let private find (workspace: string) (session: string) : Result<Copy, string> =
    let copies = copiesOf workspace
    let same (a: string) = PathSafety.sameName workspace a session
    let holds (c: Copy) = sessionsIn c.Path |> List.exists same
    match copies |> List.filter (fun c -> c.Session |> Option.exists same) with
    | [ one ] -> Ok one
    | [] ->
        match copies |> List.filter (fun c -> holds c && not (Directory.Exists(Runs.sessionDir workspace session))) with
        | [ one ] -> Ok one
        | [] -> Error $"there is no copy for session '{session}' (reins worktree list shows them)"
        | many -> Error $"""more than one copy holds a session '{session}': {String.Join(", ", many |> List.map (fun c -> c.Path))}"""
    | many -> Error $"""more than one copy is for session '{session}': {String.Join(", ", many |> List.map (fun c -> c.Path))}"""

/// The commit a worktree entry is on when that is no branch, and how many commits up to it no branch, tag or server has.
let private heldByNobody (p: Part) : (string * string) option =
    let head = try (File.ReadAllText(Path.Combine(p.Entry.GitDir, "HEAD"))).Trim() with _ -> ""
    if head.StartsWith("ref:", StringComparison.Ordinal) then None
    elif head = "" then Some("?", "its HEAD cannot be read")
    else
        match read p.Repo [ "rev-list"; "--count"; head; "--not"; "--branches"; "--remotes"; "--tags" ] with
        | Ok n when n.Trim() = "0" -> None
        | Ok n -> Some(head, $"{n.Trim()} commit(s) that no branch holds")
        | Error e -> Some(head, $"it is not known whether a branch holds its commits: {e}")

/// Why git may not forget a worktree whose folder is away, whatever the human says about the folder.
let private entryFaults (p: Part) : string list =
    [ match p.Entry.Locked with
      | Some _ ->
          yield $"the folder {p.Folder} is gone or cannot be reached, and its worktree is locked: it may lie on a disk that is not there now. If it is really gone, the human runs: git -C {quote p.Repo} worktree unlock {quote p.Entry.Folder}"
      | None -> ()
      match heldByNobody p with
      | Some(hash, why) -> yield $"the worktree {p.Folder} is on no branch, at commit {hash}: {why}. Git would delete them with the entry; keep them on a branch first: git -C {quote p.Repo} branch <name> {hash}"
      | None -> () ]

/// What is lost with a folder that is away, as far as its entry says: named before the human says that it is gone.
let private awayText (parts: Part list) : string =
    let known =
        [ for p in parts do
              let shown (path: string) = if p.Place = "" then path else p.Place + "/" + path
              match read p.Repo [ $"--git-dir={p.Entry.GitDir}"; "diff"; "--cached"; "--name-only"; "--no-ext-diff"; "-z" ] with
              | Ok text when text <> "" -> yield $"staged in {labelOf p.Place}: {names 8 (nul text |> List.map shown)}"
              | _ -> ()
              match underway p.Entry.GitDir with
              | Some what -> yield $"{labelOf p.Place} is in the middle of {what}"
              | None -> () ]
    let repair = String.Join("; ", [ for p in parts -> $"git -C {quote p.Repo} worktree repair <new place>" + (if p.Place = "" then "" else "/" + p.Place) ])
    let also = if known.IsEmpty then "" else $""" Known to be in it: {String.Join("; ", known)}."""
    $"it may have been moved, or lie on a disk that is not there now: bring it back to its place, or, when it was moved for good, tell git: {repair}.{also} Uncommitted work and the session in it are lost when git forgets it. Only when it is really gone, the human runs the command again with --folder-gone"

/// A copy whose folder is gone: only the entries in git are left.
let private forget (workspace: string) (copy: Copy) (o: RemoveOptions) : Result<string list, string list> =
    let original = originalOf copy.Path
    let inCopy (folder: string) = [ original; asideOf original ] |> List.exists (fun c -> PathSafety.isUnder c folder)
    let mains = ("", workspace) :: [ for r in Repos.listed workspace -> r.Path, Repos.folderOf workspace r ]
    let entries =
        [ for (rel, main) in List.rev mains do
              for e in entriesOf main do
                  if inCopy e.Folder && isGone e.Folder then { Place = rel; Repo = main; Folder = e.Folder; Entry = e } ]
    let removal = readNote original |> Option.bind (fun n -> n.Removing)
    let ownDoing = removal |> Option.exists (fun r -> r.Deleting)
    let faults =
        [ yield! entries |> List.collect entryFaults
          if not ownDoing && not o.FolderGone then
              yield $"the folder {copy.Path} is gone or cannot be reached; {awayText entries}"
              match RunGuard.openLocks original with
              | [] -> ()
              | locks -> yield $"""a run of it is not over: {String.Join(", ", locks |> List.map (fun (s, r) -> $"{s} ({r})"))}""" ]
    match faults with
    | _ :: _ -> Error faults
    | [] ->
        match entries |> List.map (drop copy.Path) |> List.choose (fun r -> match r with Error e -> Some e | Ok() -> None) with
        | _ :: _ as faults -> Error faults
        | [] ->
            for f in [ original; asideOf original ] do Registry.deleteUserStateTree (stateDirOf f)
            match copiesFolder workspace, Path.GetDirectoryName original with
            | Ok(dir, true), parent when not (isNull parent) && samePath dir parent -> dropIfEmpty dir
            | _ -> ()
            match removal with
            | Some r when ownDoing ->
                let sessions = [ for KeyValue(s, _) in r.Sessions -> s ]
                Ok [ $"""OK copy removed: {original} (an earlier call had moved {String.Join(", ", sessions)} to the workspace); its branches are kept""" ]
            | _ -> Ok [ $"OK the folder {original} was gone already; git no longer lists its worktrees. Its branches are kept, and what the folder alone held (the session folder, uncommitted work) is lost" ]

/// What is in a copy, and why it cannot go.
type private Look =
    { /// The repos before the folder they lie in.
      Parts: Part list
      /// Listed repos whose folder is away, with the entry git still has.
      Gone: Part list
      Moving: string list
      Runs: string list
      Faults: string list
      /// Ignored files that would be lost, with a stamp.
      Lost: (string * string) list }

let private engineRun (root: string) (run: string) = Path.Combine(root, ".specify", "workflows", "runs", run)

/// Every check, on the copy at `place` (its folder, or the renamed one). `moved`: its sessions are in the workspace, so one
/// that is not among `removal` arrived since. `only`: the repos whose files are looked at. Reads only.
let private look (workspace: string) (copy: Copy) (place: string) (removal: Removal option) (moved: bool) (only: string -> bool) (o: RemoveOptions) : Look =
    let original = originalOf place
    let deleting = removal |> Option.exists (fun r -> r.Deleting)
    let rels = partsOf workspace place
    let entryOf (rel: string) =
        entriesOf (under workspace rel)
        |> List.tryFind (fun e -> samePath e.Folder (under place rel) || samePath e.Folder (under original rel))
        |> Option.map (fun e -> { Place = rel; Repo = under workspace rel; Folder = under place rel; Entry = e })
    let parts = (rels |> List.sortDescending) @ [ "" ] |> List.filter only |> List.choose entryOf
    // a repo that is listed but no worktree of the workspace's: its folder is gone, or something else lies there
    let others = [ for r in Repos.listed workspace @ Repos.listed place do r.Path ] |> List.distinct |> List.except rels
    let strangers = others |> List.filter (fun rel -> not (isGone (under place rel)))
    let gone = others |> List.filter (fun rel -> isGone (under place rel)) |> List.choose entryOf
    let tracked = read place [ "ls-files"; "-z"; "--"; "_code_agent" ] |> Result.map nul |> Result.defaultValue [] |> Set.ofList
    // sessions that came with the commit and are as committed stay in the branch; every other one goes to the workspace
    let changedSessions =
        match statusOf place with
        | Ok entries -> entries |> List.choose (fun (_, p) -> partAfter sessionsPrefix p) |> Set.ofList
        | Error _ -> Set.empty
    let isOwn (s: string) =
        Some s = copy.Session || changedSessions.Contains s || not (tracked |> Set.exists (fun p -> p.StartsWith(sessionsPrefix + s + "/", StringComparison.Ordinal)))
    let moving = sessionsIn place |> List.filter isOwn
    let runs = [ for d in (try Directory.GetDirectories(engineRun place "" ) |> Array.sort with _ -> [||]) -> string (Path.GetFileName d) ]
    // what the copy holds and the workspace does not: changed in the copy since the move, or gone in the workspace since. The
    // numbers of the usage are counted again wherever somebody asks for them
    let later (marks: Map<string, string>) (from: string) (into: string) =
        let there = treeOf into
        [ for KeyValue(f, mark) in treeOf from do
              if not (isLockFile f) && f <> "usage.json" && there.TryFind f <> Some mark then
                  if marks.TryFind f <> Some mark then f, true
                  elif not (there.ContainsKey f) then f, false ]
        |> List.partition snd
    let laterFault (what: string) (marks: Map<string, string> option) (from: string) (into: string) =
        match marks with
        | Some marks when Directory.Exists into ->
            let changed, gone = later marks from into
            let copyThem = $"Copy them from {from} to {into}, then run the command again"
            [ if not changed.IsEmpty then
                  $"these files of {what} changed in the copy after it was moved to the workspace: {names 5 (List.map fst changed)}" + (if deleting then ". " + copyThem else "")
              if not gone.IsEmpty then
                  $"these files of {what} are gone in the workspace since it was moved there: {names 5 (List.map fst gone)}. The copy has them. " + (if deleting then copyThem else "Run the command again") ]
        | Some _ when moved -> [ $"{what} is not in the workspace any more, where it was moved to" ]
        | None when moved -> [ $"{what} arrived in the copy while it was being removed" ]
        | _ when Directory.Exists into && not (lacking from into).IsEmpty -> [ $"the workspace has {into} already, and it is not this one; compare the two and rename one of them" ]
        | _ -> []
    let losses = parts |> List.map (lossesOf (fun s -> List.contains s moving) deleting (rels @ others))
    let lost = losses |> List.collect snd
    let faults =
        [ for r in Steps.openRunsOf original place @ (if place = original then [] else Steps.openRuns place) do
              yield $"{Steps.describeOpenRun r} is not over; let it end, or the human ends it: cd {quote original} && reins step close {r.Session}"
          for s in moving do
              let into = Runs.sessionDir workspace s
              yield! laterFault $"session '{s}'" (removal |> Option.bind (fun r -> r.Sessions.TryFind s)) (Runs.sessionDir place s) into
              if not (Directory.Exists into) && not (RunGuard.openLocksOf workspace s).IsEmpty then
                  yield $"the workspace has an open run of a session '{s}'; the human ends it: reins step close {s}"
          for r in runs do
              yield! laterFault $"engine run {r}" (removal |> Option.bind (fun x -> x.Runs.TryFind r)) (engineRun place r) (engineRun workspace r)
          for rel in strangers do
              if Repos.isInPlace place rel then
                  yield $"{under place rel} is not a worktree of the repo at {under workspace rel}, or that repo is gone, so what it holds is not known to be safe; move it somewhere else"
              else yield $"{under place rel} is reached through a link, so it is another folder and not this copy's; delete the link"
          for p in gone do
              yield! entryFaults p
              if not deleting && not o.FolderGone then yield $"the folder {p.Folder} is gone or cannot be reached; {awayText [ p ]}"
          yield! losses |> List.collect fst
          if not lost.IsEmpty && not o.DropIgnored then
              yield $"these ignored files are only in the copy and would be lost: {names 10 (lost |> List.map fst)}. The human copies what is needed, then runs the command again with --drop-ignored" ]
    { Parts = parts; Gone = gone; Moving = moving; Runs = runs; Faults = faults; Lost = lost }

/// Has git write the place of the worktrees of a copy anew: their folder was renamed. Only those in the copy itself.
let private tellGit (workspace: string) (place: string) : Result<unit, string> =
    let rels = "" :: [ for r in Repos.listed workspace @ Repos.listed place do r.Path ] |> List.distinct
    let own (rel: string) =
        let main, folder = under workspace rel, under place rel
        File.Exists(Path.Combine(folder, ".git"))
        && Repos.isInPlace place rel
        && (match Repos.gitDirOf folder, Repos.sharedGitDir main with
            | Some entry, Some common -> samePath (Path.GetDirectoryName entry |> Option.ofObj |> Option.defaultValue "") (Path.Combine(common, "worktrees"))
            | _ -> false)
    rels
    |> List.filter own
    |> List.fold (fun result rel -> result |> Result.bind (fun () -> change (under workspace rel) [ "worktree"; "repair"; under place rel ] |> Result.map ignore)) (Ok())

let private rename (at: string -> unit) (from: string) (into: string) : Result<unit, string> =
    try
        at "renaming"
        let parent = Path.GetDirectoryName from |> Option.ofObj |> Option.defaultValue from
        PathSafety.unobserved (fun () -> PathSafety.withRoot parent (fun () -> PathSafety.SafeDir.Rename(from, into)))
        Ok()
    with
    | (:? IOException | :? UnauthorizedAccessException | PathSafety.UnsafePath _) as ex -> Error ex.Message

/// Takes back out of the workspace what an unfinished removal has moved there. A folder is deleted there only when it is
/// what was moved and the copy at `place` still holds every file of it; else it stays in both. What is left, and the words
/// for it.
let private takeBack (workspace: string) (place: string) (removal: Removal) : Removal option * string list =
    let stays (rel: string) (marks: Map<string, string>) =
        let there, here = under workspace rel, under place rel
        let holds (all: Map<string, string>) (some: Map<string, string>) = some |> Map.forall (fun f mark -> isLockFile f || all.TryFind f = Some mark)
        if not (Directory.Exists there) then false
        elif Repos.isInPlace place rel && holds marks (treeOf there) && holds (treeOf here) marks then
            PathSafety.withRoot workspace (fun () -> PathSafety.deleteTree there)
            false
        else true
    let left =
        { removal with
            Sessions = removal.Sessions |> Map.filter (fun s marks -> stays (sessionsPrefix + s) marks)
            Runs = removal.Runs |> Map.filter (fun r marks -> stays (enginePrefix + r) marks) }
    let both = [ for KeyValue(s, _) in left.Sessions -> sessionsPrefix + s ] @ [ for KeyValue(r, _) in left.Runs -> enginePrefix + r ]
    (if both.IsEmpty then None else Some left),
    [ if not both.IsEmpty then
          $"""{String.Join(", ", both)} stays in both {originalOf place} and {workspace}: an earlier call copied it to the workspace, and the two are not the same any more. Where a file differs, put the content to keep in both, and copy to the workspace what only the copy has; then run the command again. What only the workspace has stays there""" ]

/// `reins worktree remove`: the lines to print, or every reason why nothing was removed. `at` is called between the phases,
/// for the tests.
let removeWatched (at: string -> unit) (o: RemoveOptions) (now: DateTime) : Result<string list, string list> =
    let workspace = real o.Workspace
    match Repos.workspaceOfCopy workspace with
    | _ when Repos.gitVersion () |> Option.exists (fun v -> v < (2, 30)) -> Error [ "reins worktree remove needs git 2.30 or newer (it uses git worktree repair with a path); update git, then run the command again. Nothing was changed" ]
    | Some main -> Error [ $"this folder is itself a copy; run it in the workspace: cd {quote main} && reins worktree remove {o.Session}" ]
    | None ->
    match find workspace o.Session with
    | Error e -> Error [ e ]
    | Ok copy when not (unreadable workspace copy.Path).IsEmpty -> Error(unreadable workspace copy.Path)
    | Ok({ Condition = FolderGone } as copy) -> forget workspace copy o
    | Ok({ Condition = Broken } as copy) -> Error [ $"""{copy.Path}: {defaultArg copy.Problem ""}""" ]
    | Ok copy ->
        let original = originalOf copy.Path
        let aside = asideOf original
        let wasRenamed = copy.Condition = BeingRemoved
        let before = readNote original
        let session = copy.Session |> Option.defaultValue o.Session
        let note (removal: Removal option) = writeNote workspace original { Session = session; Making = before |> Option.bind (fun n -> n.Making); Removing = removal }
        let earlier = before |> Option.bind (fun n -> n.Removing)
        let deletingAlready = earlier |> Option.exists (fun r -> r.Deleting)
        /// Undoes what can be undone and says why; the reasons come first.
        let giveBack (place: string) (removal: Removal option) (reasons: string list) : Result<string list, string list> =
            if deletingAlready then Error(reasons @ [ $"what is left of the copy stays in {place}" ])
            else
            let returned =
                if place = original then []
                elif not (isGone original) then
                    [ $"the copy lies in {place} and stays there, because {original} was made again while it was being removed. Nothing of either was deleted: look at {original}, move it somewhere else, then run the command again" ]
                else
                    dropIfEmpty original
                    match rename ignore place original |> Result.bind (fun () -> tellGit workspace original) with
                    | Ok() -> []
                    | Error e -> [ $"the copy lies in {place} now and could not get its name back: {e}" ]
            match returned, removal with
            | [], Some r ->
                let left, both = takeBack workspace original r
                note left |> ignore
                Error((if place = original then reasons else reasons |> List.map (fun text -> text.Replace(aside, original))) @ both)
            | _ -> Error(reasons @ returned)
        let recreated (place: string) =
            if place = original || isGone original then [] else [ $"{original} was made again while the copy was being removed" ]
        match (if wasRenamed then tellGit workspace copy.Path else Ok()) with
        | Error e -> Error [ $"git does not take {copy.Path} for the worktree it is: {e}" ]
        | Ok() ->
        let first = look workspace copy copy.Path earlier false (fun _ -> true) o
        match recreated copy.Path @ first.Faults with
        | _ :: _ as faults -> giveBack copy.Path earlier faults
        | [] ->
            let feature = Settings.tryParseObject (Path.Combine(copy.Path, ".specify", "feature.json"))
            let branches = [ for p in List.rev first.Parts do match Repos.gitState p.Folder with Ok { Branch = Some b } -> yield $"{labelOf p.Place}: {b}" | _ -> () ]
            let known (trees: (Removal -> Map<string, Map<string, string>>)) (name: string) = earlier |> Option.exists (fun r -> (trees r).ContainsKey name)
            let sessions = first.Moving |> List.filter (fun s -> not (known (fun r -> r.Sessions) s && Directory.Exists(Runs.sessionDir workspace s)))
            let runs = first.Runs |> List.filter (fun r -> not (known (fun x -> x.Runs) r && Directory.Exists(engineRun workspace r)))
            // the numbers as they are now: the logs of a chat may be gone by the next look
            if not wasRenamed then for s in sessions do if not (Directory.Exists(Runs.sessionDir workspace s)) then Usage.collect original s now |> ignore
            let removal =
                let before = earlier |> Option.defaultValue { Sessions = Map.empty; Runs = Map.empty; Deleting = false }
                { before with
                    Sessions = sessions |> List.fold (fun m s -> Map.add s (treeOf (Runs.sessionDir copy.Path s)) m) before.Sessions
                    Runs = runs |> List.fold (fun m r -> Map.add r (treeOf (engineRun copy.Path r)) m) before.Runs }
            let rec run (steps: (unit -> Result<unit, string>) list) =
                match steps with
                | [] -> Ok()
                | step :: rest -> step () |> Result.bind (fun () -> run rest)
            let moves =
                [ fun () -> note (Some removal)
                  for r in runs do fun () -> moveIn ignore workspace (engineRun copy.Path r) (engineRun workspace r)
                  for s in sessions do fun () -> moveIn at workspace (Runs.sessionDir copy.Path s) (Runs.sessionDir workspace s) ]
            match run moves with
            | Error e -> giveBack copy.Path (Some removal) [ $"nothing of the copy was removed: {e}" ]
            | Ok() ->
            at "moved"
            // the other name: a program that knows the old one now makes a new folder and does not write into this one unseen
            let place =
                if wasRenamed then Ok copy.Path
                elif Path.Exists aside then Error [ $"{aside} is there already, and the copy gets that name while it is removed; look at that folder and move it somewhere else" ]
                else
                    match rename at original aside with
                    | Error _ -> Ok original
                    | Ok() ->
                        at "renamed"
                        match tellGit workspace aside with
                        | Ok() -> Ok aside
                        | Error e ->
                            match giveBack aside (Some removal) [ $"git does not take the renamed folder for the worktree it is: {e}" ] with
                            | Error reasons -> Error reasons
                            | Ok _ -> Error []
            match place with
            | Error reasons when Directory.Exists original -> giveBack original (Some removal) reasons
            | Error reasons -> Error reasons
            | Ok place ->
            /// What was not there when the human was asked.
            let newLosses (now: (string * string) list) =
                match now |> List.except first.Lost with
                // without the flag they are named already
                | _ when not o.DropIgnored -> []
                | [] -> []
                | files -> [ $"these ignored files are new or changed since the first look: {names 10 (files |> List.map fst)}" ]
            let second = look workspace copy place (Some removal) true (fun _ -> true) o
            match recreated place @ second.Faults @ newLosses second.Lost with
            | _ :: _ as faults -> giveBack place (Some removal) ((if deletingAlready then [] else [ "nothing was removed, because the copy changed while the command ran" ]) @ faults)
            | [] ->
            at "checked"
            let settled = [ for s in second.Moving @ (RunGuard.openLocks original |> List.map fst) |> List.distinct do fun () -> moveState workspace original s now
                            fun () -> note (Some { removal with Deleting = true }) ]
            match run settled with
            | Error e -> Error [ $"the sessions are in the workspace, but nothing was deleted yet: {e}. The copy lies in {place}; run the command again" ]
            | Ok() ->
            // each folder is looked at again right before it goes. What arrives after that look, in a folder that has no name any
            // program knows, is the one window that stays (spec 021)
            let after = Some { removal with Deleting = true }
            let deleteOne (p: Part) () : Result<unit, string> =
                let left = look workspace copy place after true ((=) p.Place) o
                match recreated place @ left.Faults @ newLosses left.Lost, left.Parts with
                | [], [ now ] -> drop place now |> Result.map (fun () -> at $"deleted {p.Place}")
                | [], _ -> Error $"{p.Folder} is no worktree git knows any more"
                | faults, _ -> Error(String.Join("; ", faults))
            match run [ for p in second.Gone do (fun () -> drop place p)
                        for p in second.Parts do deleteOne p ] with
            | Error e -> Error [ $"the sessions are in the workspace, but the copy is not gone yet; what is left of it stays in {place}: {e}" ]
            | Ok() ->
                for f in [ original; aside ] do Registry.deleteUserStateTree (stateDirOf f)
                match copiesFolder workspace, Path.GetDirectoryName original with
                | Ok(dir, true), parent when not (isNull parent) && samePath dir parent -> dropIfEmpty dir
                | _ -> ()
                let moving = [ for KeyValue(s, _) in removal.Sessions -> s ]
                Ok
                    [ $"OK copy removed: {original}"
                      if not moving.IsEmpty then $"""   back in the workspace: {String.Join(", ", moving |> List.map (fun s -> sessionsPrefix + s))}"""
                      if not branches.IsEmpty then $"""   the branches are kept: {String.Join(", ", branches)}"""
                      match feature |> Option.bind (fun f -> match f["feature_directory"] with :? JsonValue as v -> Some(v.ToString()) | _ -> None) with
                      | Some dir -> $"   the feature it worked on: {dir} (.specify/feature.json of the workspace is as it was)"
                      | None -> ()
                      if not first.Lost.IsEmpty then $"   ignored files that went with it: {names 10 (first.Lost |> List.map fst)}" ]

let remove (o: RemoveOptions) (now: DateTime) = oneAtATime o.Workspace (fun () -> removeWatched ignore o now)

// ---------------------------------------------------------------------------
// Command line
// ---------------------------------------------------------------------------

let private usage =
    "usage: reins worktree add <session> [--branch NAME] [--from COMMIT] [--target DIR] | list [--json] [--target DIR] | remove <session> [--drop-ignored] [--folder-gone] [--target DIR] (see: reins help worktree)"

let private parse (values: string list) (flags: string list) (args: string list) : Result<string list * Map<string, string>, string> =
    let rec go (args: string list) (plain: string list) (found: Map<string, string>) =
        match args with
        | [] -> Ok(List.rev plain, found)
        | f :: v :: rest when List.contains f values && not (v.StartsWith "--") -> go rest plain (found.Add(f, v))
        | f :: _ when List.contains f values -> Error $"missing value for {f}"
        | f :: rest when List.contains f flags -> go rest plain (found.Add(f, ""))
        | f :: _ when f.StartsWith '-' -> Error $"unknown argument: {f}"
        | p :: rest -> go rest (p :: plain) found
    go args [] Map.empty

/// `reins worktree ...`. Exit 0, or 1 with every reason on stderr.
let runCli (cwd: string) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let fail (reasons: string list) =
        for r in reasons do err.WriteLine $"ERROR {r}"
        1
    let targetOf (found: Map<string, string>) = found.TryFind "--target" |> Option.map PipelineHome.normalizePath |> Option.defaultValue cwd
    let print (result: Result<string list, string list>) =
        match result with
        | Ok lines ->
            for l in lines do out.WriteLine l
            0
        | Error reasons -> fail reasons
    match args with
    | "add" :: rest ->
        match parse [ "--branch"; "--from"; "--target" ] [] rest with
        | Error e -> fail [ $"{e} ({usage})" ]
        | Ok([ session ], found) -> add { Root = targetOf found; Session = session; Branch = found.TryFind "--branch"; From = found.TryFind "--from" } DateTime.UtcNow |> print
        | Ok _ -> fail [ $"worktree add takes one <session> ({usage})" ]
    | "remove" :: rest ->
        match parse [ "--target" ] [ "--drop-ignored"; "--folder-gone" ] rest with
        | Error e -> fail [ $"{e} ({usage})" ]
        | Ok([ session ], found) -> remove { Workspace = targetOf found; Session = session; DropIgnored = found.ContainsKey "--drop-ignored"; FolderGone = found.ContainsKey "--folder-gone" } DateTime.UtcNow |> print
        | Ok _ -> fail [ $"worktree remove takes one <session> ({usage})" ]
    | "list" :: rest ->
        match parse [ "--target" ] [ "--json" ] rest with
        | Error e -> fail [ $"{e} ({usage})" ]
        | Ok([], found) ->
            let here = real (targetOf found)
            let workspace = Repos.workspaceOfCopy here |> Option.map real |> Option.defaultValue here
            let states = copiesOf workspace |> List.map (stateOf workspace)
            if found.ContainsKey "--json" then out.WriteLine((listJson workspace states).ToJsonString PipelineHome.jsonOptions)
            else
                if Repos.gitFolder workspace <> Repos.MainFolder then out.WriteLine noGitText
                for l in listText workspace states do out.WriteLine l
            0
        | Ok _ -> fail [ $"worktree list takes no name ({usage})" ]
    | [] -> fail [ $"missing subcommand ({usage})" ]
    | sub :: _ -> fail [ $"unknown worktree subcommand: {sub} ({usage})" ]
