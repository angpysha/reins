module Agentic.Tool.LegacyCleanup

// Leftovers of installs made by an older tool (spec 014, fixes after T090: D1, D2, D11).
//
// Before increment C every catalog skill went to `.agents/skills/`, and `sync` projected skills, agents and rules
// into the host folders as links or, with one host, as real copies. After C a `run_only` skill, a module and a
// support folder that no `user_command` skill uses must not be host-visible, a dropped pack's skills must go,
// and host copies must be refreshed. A copy is tool-made when its hash equals the current catalog source, a
// version recorded in `core/migrations/history.yml` (History.fs) or (E3) the source in the previous `pipeline.home`
// (the value before `update` re-homed it, when that folder still exists); only tool-made copies are deleted.
// E3/E4: a catalog-named skill copy that is not tool-made is never kept in place and never deleted: it is moved to
// `.agents/custom/migrated/<n>/` (then `<n>-2`, ...), apply installs the current catalog version where it belongs,
// and one summary WARN lists every moved copy. Nothing scans `.agents/custom/` (V7 and the content checks).
//   canonical `.agents/skills/<n>`  tool-made: still wanted -> kept (files the catalog dropped are pruned), else
//                                   removed; not tool-made -> moved
//   host `<h>/skills/<n>` (real)    tool-made -> removed (sync links the current copy again when it is still wanted;
//                                   for a host that is not synced only when no longer wanted); not tool-made -> moved
//   host `<h>/skills/<n>` (link)    our link into `.agents/` whose target is gone -> removed
//   host `<h>/agents/<a>.md` (real) pack overlay sections stripped (user-edited ones to `.agents/instructions/`);
//                                   tool-made rest (a recorded core version plus the project's own local overlay)
//                                   -> removed for a synced host; else kept with the sections stripped (WARN)
//   host `<h>/rules/<r>` (real)     tool-made -> removed for a synced host
// A host folder that is itself a link (the legacy whole-folder link into `.agents/`) is skipped: its entries are
// the `.agents/` ones. Nothing is ever deleted through a link.

open System
open System.IO

/// Where a user-edited leftover that must not stay host-visible is moved (project layer, read by no host).
let migratedRoot (target: string) = Path.Combine(target, ".agents", "custom", "migrated")

type SkillDecision =
    | Keep
    | Remove
    /// Moved to `.agents/custom/migrated/` (one summary WARN for all moved copies); apply then installs the current
    /// catalog version where the catalog places it.
    | Move

/// Decision for one real skill folder (pure). `canonical` = it is in `.agents/skills/`; `known` = a catalog name
/// now or in a recorded version; `expected` = the install wants it in `.agents/skills/`; `toolMade` = its hash is
/// the current source, a recorded version or the previous `pipeline.home`'s source (E3); `mustLeave` = a current
/// `run_only` skill, module or host-less support folder (only for the record: a copy that is not tool-made moves
/// whatever its class); `hostSynced` = sync runs for that host now.
/// E3/E4: a catalog-named copy that matches no tool-made version is never kept in place (an old playbook would stay
/// host-visible) and never deleted (it may hold edits): it is moved.
let decideSkill (canonical: bool) (known: bool) (expected: bool) (toolMade: bool) (mustLeave: bool) (hostSynced: bool) : SkillDecision =
    ignore mustLeave
    if not known then Keep
    elif not toolMade then Move
    elif canonical then
        if expected then Keep else Remove
    elif expected && not hostSynced then Keep
    else Remove

type AgentCopy =
    { /// Host text with every pack overlay section removed.
      Stripped: string
      Removed: OverlayMigrate.RemovedSection list
      /// Every removed section is a catalog version or also in the project's `.agents/agents/<a>.md`, the rest is a
      /// recorded core version, and any `## local overlay` text is also in that project file.
      ToolMade: bool }

let private localHeading = "## local overlay"

let private norm (s: string) = s.Replace("\r\n", "\n").Trim()

/// Classify a host copy of an agent definition (pure). `agentsText` = the project's `.agents/agents/<a>.md`.
let classifyAgentCopy
    (overlayHashes: Set<string>)
    (packNames: string list)
    (coreHashes: Set<string>)
    (agentsText: string option)
    (hostText: string)
    : AgentCopy =
    let stripped, removed = OverlayMigrate.stripInstalled overlayHashes packNames hostText
    // A user-edited section is safe to drop from the host copy when the project file holds the same text (its own
    // migration moves it to `.agents/instructions/`).
    let inProject (sec: OverlayMigrate.RemovedSection) =
        match agentsText with
        | Some a -> (norm a).Contains(norm sec.Body)
        | None -> false
    let sectionsSafe =
        removed |> List.forall (fun s -> OverlayMigrate.classify overlayHashes s = OverlayMigrate.Catalog || inProject s)
    let core, local =
        match stripped.IndexOf(localHeading, StringComparison.Ordinal) with
        | i when i >= 0 -> stripped.Substring(0, i), Some(stripped.Substring i)
        | _ -> stripped, None
    let localOk =
        match local, agentsText with
        | None, _ -> true
        | Some l, Some a -> (norm a).Contains(norm l)
        | Some _, None -> false
    { Stripped = stripped
      Removed = removed
      ToolMade = sectionsSafe && coreHashes.Contains(History.agentHashOfText core) && localOk }

/// Host folder name and the extension pair its rules use (`.mdc` source, `.md` in claude and windsurf).
let hostLayouts : (string * string * string) list =
    [ "cursor", ".cursor", ""
      "claude", ".claude", ".md"
      "windsurf", ".windsurf", ".md" ]

let private isLink (path: string) =
    try
        let info: FileSystemInfo =
            if Directory.Exists path then DirectoryInfo(path) :> FileSystemInfo else FileInfo(path) :> FileSystemInfo
        not (isNull info.LinkTarget)
    with _ ->
        false

let private linkTargetFull (path: string) : string option =
    try
        let info: FileSystemInfo =
            if Directory.Exists path then DirectoryInfo(path) :> FileSystemInfo else FileInfo(path) :> FileSystemInfo
        match info.LinkTarget with
        | null -> None
        | t ->
            let parent = Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue "."
            Some(Path.GetFullPath(if Path.IsPathRooted t then t else Path.Combine(parent, t)))
    with _ ->
        None

/// Delete a link itself (never its target).
let private deleteLink (path: string) = PathSafety.deleteLink path

type Inputs =
    { Target: string
      Catalog: string
      History: History.Manifest
      /// Skill names the install wants in `.agents/skills/` (user_command core, enabled packs, project; host supports).
      Expected: Set<string>
      /// Current `run_only` skills, modules and host-less support folders of the whole catalog.
      MustLeave: Set<string>
      /// Hosts sync projects into now (`claude`, `cursor`, `windsurf`, ...).
      SyncedHosts: string list
      /// False when the host sync cannot run in this command (N2): host folders are then not touched at all.
      HostChanges: bool
      /// Every catalog pack name (overlay headings).
      PackNames: string list
      /// `core/migrations/pack-overlays.yml` hashes.
      OverlayHashes: Set<string>
      /// Writes a user-edited pack section of `<agent>` (shown path) to `.agents/instructions/`.
      MigrateSection: string -> string -> OverlayMigrate.RemovedSection -> unit
      /// E3: the manifest's `pipeline.home` before `update` re-homed it, when it differs from `Catalog` and still
      /// exists: a copy equal to that home's source of the skill is tool-made too.
      PreviousHome: string option
      Out: string -> unit
      Err: string -> unit }

let private rel (target: string) (p: string) = Path.GetRelativePath(target, p).Replace('\\', '/')

/// Move `src` under `.agents/custom/migrated/`, never overwriting: `<name>`, then `<name>-2`, ... Returns the
/// project-relative destination.
let moveToMigrated (target: string) (name: string) (src: string) : string =
    let root = migratedRoot target
    PathSafety.SafeDir.CreateDirectory root |> ignore
    let dest =
        Seq.initInfinite id
        |> Seq.map (fun i -> if i = 0 then Path.Combine(root, name) else Path.Combine(root, $"{name}-{i + 1}"))
        |> Seq.find (fun p -> not (Directory.Exists p) && not (File.Exists p))
    PathSafety.SafeDir.Move(src, dest)
    rel target dest

/// One copy moved to `.agents/custom/migrated/`: (skill name, where it was, where it is now), project-relative.
type Moved = { Name: string; From: string; To: string }

/// E4: the one summary WARN for every moved copy of a run (None when nothing moved).
let movedSummary (moved: Moved list) : string option =
    match moved with
    | [] -> None
    | ms ->
        let names = String.Join(", ", ms |> List.map (fun m -> m.Name) |> List.distinct)
        let shown = String.Join(", ", ms |> List.map (fun m -> $"{m.From} -> {m.To}/"))
        Some(
            $"WARN {ms.Length} skill copies ({names}) did not match any recorded version; your copies are in .agents/custom/migrated/ ({shown}) and the current catalog versions are installed where the catalog places them; if they held your edits, give a copy a name of your own in the `name:` line of its SKILL.md and re-add it with `agentic-tool skills add .agents/custom/migrated/<name> --roles <roles>`"
        )

let private moveCopy (inp: Inputs) (moved: ResizeArray<Moved>) (name: string) (path: string) =
    let from = rel inp.Target path
    let dest = moveToMigrated inp.Target name path
    moved.Add { Name = name; From = from; To = dest }

/// Files (relative, forward slashes) of `copy` that the current catalog source `source` no longer has.
/// Links are never entered (a linked folder or file counts as nothing), so nothing is removed through a link.
let staleFiles (source: string) (copy: string) : string list =
    let rec walk (root: string) (d: string) : string list =
        if not (Directory.Exists d) || isLink d then []
        else
            [ for f in Directory.GetFiles d do
                  if not (isLink f) then yield Path.GetRelativePath(root, f).Replace('\\', '/')
              for sub in Directory.GetDirectories d do
                  yield! walk root sub ]
    let files (d: string) = walk d d |> Set.ofList
    Set.difference (files copy) (files source) |> Set.toList |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))

/// Empty folders under `dir` (deepest first), never entering a link.
let rec private emptyDirsUnder (dir: string) : string list =
    [ for sub in Directory.GetDirectories dir do
          if not (isLink sub) then
              yield! emptyDirsUnder sub
              yield sub ]

/// A still-wanted tool-made canonical copy keeps files the catalog dropped (D moved
/// `sdlc-orchestrator/scripts|templates` to `sdlc-gates`), because apply copies over it: those files are removed (and
/// folders left empty). A copy that is not tool-made never gets here (it is moved, E3).
let private pruneStale (inp: Inputs) (name: string) (p: string) =
    match History.currentSkillDirs inp.Catalog name with
    | source :: _ ->
        let stale = staleFiles source p
        if not stale.IsEmpty then
            for f in stale do
                PathSafety.SafeFile.Delete(Path.Combine(p, f))
            // folders emptied by the removal, deepest first
            for d in emptyDirsUnder p do
                if Directory.Exists d && Directory.GetFileSystemEntries(d).Length = 0 then
                    PathSafety.SafeDir.Delete(d, false)
            inp.Out $"OK removed {stale.Length} file(s) from {rel inp.Target p} that the catalog no longer ships (made by an older apply)"
    | [] -> ()

/// Tree hashes a tool-made copy of `name` can have: the current catalog, its recorded versions and (E3) the source of
/// the previous `pipeline.home`, when that folder still exists.
let toolMadeHashes (inp: Inputs) (name: string) : Set<string> =
    let previous =
        match inp.PreviousHome with
        | Some h when Directory.Exists h -> History.currentSkillDirs h name |> List.map History.treeHash |> Set.ofList
        | _ -> Set.empty
    Set.union (History.skillHashes inp.Catalog inp.History name) previous

let private cleanSkillDir (inp: Inputs) (moved: ResizeArray<Moved>) (dir: string) (canonical: bool) (hostSynced: bool) =
    if Directory.Exists dir && not (isLink dir) then
        let agentsRoot = Path.GetFullPath(Path.Combine(inp.Target, ".agents")) + string Path.DirectorySeparatorChar
        let entries = Directory.GetFileSystemEntries dir |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        for p in entries do
            let name = Path.GetFileName p
            if isLink p then
                // Our link into .agents/ whose source is gone (the canonical copy was removed above): drop the link.
                match linkTargetFull p with
                | Some t when (t + string Path.DirectorySeparatorChar).StartsWith(agentsRoot, StringComparison.Ordinal)
                              && not (Directory.Exists t) && not (File.Exists t) ->
                    deleteLink p
                    inp.Out $"OK removed stale link {rel inp.Target p}"
                | _ -> ()
            elif Directory.Exists p then
                let known = (History.knownSkillNames inp.Catalog inp.History).Contains name
                if known then
                    let toolMade = (toolMadeHashes inp name).Contains(History.treeHash p)
                    match decideSkill canonical known (inp.Expected.Contains name) toolMade (inp.MustLeave.Contains name) hostSynced with
                    | Keep when canonical && inp.Expected.Contains name -> pruneStale inp name p
                    | Keep -> ()
                    | Remove ->
                        PathSafety.SafeDir.Delete(p, true)
                        inp.Out $"OK removed {rel inp.Target p} (a copy an older apply or sync made; not used here any more or relinked by sync)"
                    | Move -> moveCopy inp moved name p

let private cleanAgentDir (inp: Inputs) (hostName: string) (dir: string) (hostSynced: bool) =
    if Directory.Exists dir && not (isLink dir) then
        for f in Directory.GetFiles(dir, "*.md") |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
            let name = Path.GetFileNameWithoutExtension f
            let catalogAgent = History.knownAgent inp.Catalog inp.History name
            let agentsFile = Path.Combine(inp.Target, ".agents", "agents", name + ".md")
            // A catalog agent, or a project agent the old sync copied (its `.agents/agents/` file exists).
            if not (isLink f) && (catalogAgent || File.Exists agentsFile) then
                let text = File.ReadAllText f
                let agentsText = if File.Exists agentsFile then Some(File.ReadAllText agentsFile) else None
                let coreHashes =
                    if catalogAgent then
                        let previous =
                            match inp.PreviousHome with
                            | Some h when Directory.Exists h -> History.agentHashes h History.empty name
                            | _ -> Set.empty
                        Set.union (History.agentHashes inp.Catalog inp.History name) previous
                    else
                        // Project agent: tool-made when it equals the project file once both lose their pack sections.
                        match agentsText with
                        | Some a ->
                            let s, _ = OverlayMigrate.stripInstalled inp.OverlayHashes inp.PackNames a
                            let i = s.IndexOf(localHeading, StringComparison.Ordinal)
                            Set.singleton (History.agentHashOfText (if i >= 0 then s.Substring(0, i) else s))
                        | None -> Set.empty
                let c = classifyAgentCopy inp.OverlayHashes inp.PackNames coreHashes agentsText text
                for sec in c.Removed do
                    let inProject =
                        match agentsText with
                        | Some a -> (norm a).Contains(norm sec.Body)
                        | None -> false
                    if OverlayMigrate.classify inp.OverlayHashes sec = OverlayMigrate.UserEdited && not inProject then
                        inp.MigrateSection name (rel inp.Target f) sec
                if c.ToolMade && hostSynced then
                    PathSafety.SafeFile.Delete f
                    inp.Out $"OK removed host copy {rel inp.Target f} (made by an older sync; sync links .agents/agents/{name}.md)"
                else
                    if not c.Removed.IsEmpty then
                        PathSafety.SafeFile.WriteAllText(f, c.Stripped)
                        inp.Out $"OK removed the appended pack overlay section(s) from {rel inp.Target f}"
                    if not c.ToolMade then
                        inp.Err
                            $"WARN host copy {rel inp.Target f} differs from every catalog version of '{name}' (edited by hand?); kept, so {hostName} still reads it instead of .agents/agents/{name}.md. Move your text under '## local overlay' in .agents/agents/{name}.md, then delete the host copy and run agentic-tool sync"

let private cleanRuleDir (inp: Inputs) (dir: string) (hostExt: string) (hostSynced: bool) =
    if hostSynced && Directory.Exists dir && not (isLink dir) then
        for f in Directory.GetFiles dir |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
            if not (isLink f) then
                let file = Path.GetFileName f
                let source =
                    if hostExt <> "" && file.EndsWith(hostExt, StringComparison.Ordinal) then
                        file.Substring(0, file.Length - hostExt.Length) + ".mdc"
                    else
                        file
                let previous =
                    match inp.PreviousHome with
                    | Some h when Directory.Exists h -> History.ruleHashes h History.empty source
                    | _ -> Set.empty
                let hashes = Set.union (History.ruleHashes inp.Catalog inp.History source) previous
                if not hashes.IsEmpty && hashes.Contains(History.fileHash (File.ReadAllBytes f)) then
                    PathSafety.SafeFile.Delete f
                    inp.Out $"OK removed host copy {rel inp.Target f} (made by an older sync; sync links the current rule)"

/// Run every rule of the module header. `.agents/skills/` first, so host links that pointed at a removed copy are
/// seen as stale.
let run (inp: Inputs) : unit =
    let moved = ResizeArray<Moved>()
    cleanSkillDir inp moved (Path.Combine(inp.Target, ".agents", "skills")) true true
    for (host, root, ext) in (if inp.HostChanges then hostLayouts else []) do
        let synced = List.contains host inp.SyncedHosts
        let hostRoot = Path.Combine(inp.Target, root)
        if Directory.Exists hostRoot then
            cleanSkillDir inp moved (Path.Combine(hostRoot, "skills")) false synced
            cleanAgentDir inp host (Path.Combine(hostRoot, "agents")) synced
            cleanRuleDir inp (Path.Combine(hostRoot, "rules")) ext synced
    movedSummary (List.ofSeq moved) |> Option.iter inp.Err

/// Decision 3 after retest 2: a host entry name the tool manages, by kind folder (`skills`, `agents`, `rules`):
/// a name in the project's `.agents/<kind>/` or a catalog name (now or in a recorded version).
let managedHostEntry (target: string) (catalog: string) : string -> string -> bool =
    let history = History.load catalog
    let known = History.knownSkillNames catalog history
    fun kind name ->
        let agents = Path.Combine(target, ".agents", kind)
        match kind with
        | "skills" -> Directory.Exists(Path.Combine(agents, name)) || known.Contains name
        | "agents" ->
            name.EndsWith(".md", StringComparison.Ordinal)
            && (File.Exists(Path.Combine(agents, name)) || History.knownAgent catalog history (Path.GetFileNameWithoutExtension name))
        | "rules" ->
            let stem = Path.GetFileNameWithoutExtension name
            File.Exists(Path.Combine(agents, stem + ".mdc")) || not (History.ruleHashes catalog history (stem + ".mdc")).IsEmpty
        | _ -> false
