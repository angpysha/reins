module Agentic.Tool.Placement

// Per-agent placement of `run_only` skills and instruction modules (spec 014 increment C, T064; decisions
// Q-C3, Q-C6, Q-C16).
//
// Targets, under `.agents/agents/<agent>/`: `skills/<name>/` for a skill (and a pack `support` folder),
// `modules/<name>/` for a module, `modules/INDEX.md` for the generated index. Real file copies only.
// Ownership: one central lock `.agents/placement.lock.json`, never inside a copy, so copy hashes equal source
// hashes. The plan is pure: expected items, the lock and a snapshot of the disk in, actions out.
//
// Paths in `Action` and in the disk snapshot are relative to `.agents/agents/`, forward slashes
// (`developer/skills/openapi-contract/SKILL.md`), on every platform.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.SkillMeta
open Agentic.Tool.Roles

let kindSkill = "skill"
let kindModule = "module"
let kindIndex = "index"
let kindSupport = "support"
/// `scripts/` of a `stable_scripts` skill at `.agents/scripts/<skill>/` (T068); not an agent folder, `Agent` is "".
let kindScript = "script"

/// One placed unit of one agent: a skill folder, a module folder, a support folder or the index file.
type Item =
    { Agent: string
      /// `skill` | `module` | `index` | `support`.
      Kind: string
      Name: string
      /// `catalog` | `vendored` | `project`.
      Layer: string
      /// Logical source, stable across machines (`core/skills/x`, `packs/p/skills/y`, `.agents/custom/skills/z`).
      Source: string
      /// File name relative to the item folder (forward slashes) → sha256 hex of the source bytes.
      Files: Map<string, string>
      /// Absolute source directory; "" for an item read from the lock and for the generated index. Not persisted.
      SourceDir: string }

type Lock = { Entries: Item list }

let emptyLock = { Entries = [] }

type Action =
    /// Expected file missing on disk: write it.
    | Copy of item: Item * rel: string
    /// Owned file whose bytes differ from the source; `handEdited` when it also differs from the lock hash.
    | Replace of item: Item * rel: string * handEdited: bool
    /// In the lock, no longer expected: delete. `handEdited` when the disk bytes differ from the lock hash.
    | RemoveOwned of path: string * handEdited: bool
    /// On disk, not in the lock: never deleted or overwritten.
    | ReportHandAdded of path: string

let lockPath (target: string) = Path.Combine(target, ".agents", "placement.lock.json")

/// Folder of an item relative to `.agents/agents/<agent>/`.
let itemDir (it: Item) =
    if it.Kind = kindModule then $"modules/{it.Name}"
    elif it.Kind = kindIndex then "modules"
    else $"skills/{it.Name}"

/// Path of one file of an item relative to `.agents/agents/`.
let filePath (it: Item) (rel: string) =
    if it.Kind = kindScript then $"../scripts/{it.Name}/{rel}" else $"{it.Agent}/{itemDir it}/{rel}"

let sha256Hex (bytes: byte[]) = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()

/// Every file under `dir` (recursive): relative forward-slash path → sha256 of the bytes. Empty for a missing dir.
let hashFiles (dir: string) : Map<string, string> =
    if not (Directory.Exists dir) then
        Map.empty
    else
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        |> Array.map (fun f ->
            let rel = Path.GetRelativePath(dir, f).Replace('\\', '/')
            rel, sha256Hex (File.ReadAllBytes f))
        |> Map.ofArray

/// Snapshot of `.agents/agents/<agent>/**` for every agent folder: path relative to `.agents/agents/` → sha256.
/// Files directly in `.agents/agents/` are agent definitions and are not part of any folder.
let scanDisk (agentsDir: string) : Map<string, string> =
    if not (Directory.Exists agentsDir) then
        Map.empty
    else
        Directory.GetDirectories agentsDir
        |> Array.collect (fun d ->
            let agent = Path.GetFileName d
            hashFiles d |> Map.toArray |> Array.map (fun (rel, h) -> $"{agent}/{rel}", h))
        |> Map.ofArray

/// Snapshot of `.agents/scripts/<name>/**` for the given skill names, keyed like `filePath` of a script item.
let scanScripts (agentsDir: string) (names: string list) : Map<string, string> =
    names
    |> List.distinct
    |> List.collect (fun n ->
        hashFiles (Path.Combine(agentsDir, "..", "scripts", n))
        |> Map.toList
        |> List.map (fun (rel, h) -> $"../scripts/{n}/{rel}", h))
    |> Map.ofList

/// Logical source of a skill folder: catalog-relative when under the catalog, else from `.agents/` on.
let sourceRel (catalog: string) (dir: string) =
    let full = dir.Replace('\\', '/')
    let cat = catalog.Replace('\\', '/').TrimEnd('/') + "/"
    if full.StartsWith(cat, StringComparison.OrdinalIgnoreCase) then full.Substring(cat.Length)
    else
        let i = full.IndexOf("/.agents/", StringComparison.Ordinal)
        if i >= 0 then full.Substring(i + 1) else full

let private roleMatches (roles: string list) (binding: RoleBinding) =
    match binding with
    | AllRoles -> true
    | RoleList rs -> rs |> List.exists (fun r -> List.contains r roles)

/// Expected placement: for every resolution winner (never a shadowed agent, never a `roles: []` agent: neither
/// wins a role) the union of the `run_only` skills bound to any of its roles or to `"*"`, the modules whose
/// `applies_to` meets its roles, and the `support` folders whose `used_by` names one of its placed skills.
/// `hashDir` maps a source directory to its file hashes (`hashFiles`, injectable for tests).
let expected
    (catalog: string)
    (entries: SkillEntry list)
    (resolution: Resolution)
    (hashDir: string -> Map<string, string>)
    : Item list =
    let winners =
        resolution.Roles
        |> List.groupBy (fun (_, a) -> a.Name)
        |> List.map (fun (name, rs) -> name, rs |> List.map fst)
        |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    let mk (agent: string) (kind: string) (e: SkillEntry) =
        { Agent = agent
          Kind = kind
          Name = e.Name
          Layer = e.Layer
          Source = sourceRel catalog e.SourceDir
          Files = hashDir e.SourceDir
          SourceDir = e.SourceDir }
    let parentOf (dir: string) = (Path.GetDirectoryName(dir.TrimEnd('/', '\\')) |> Option.ofObj |> Option.defaultValue "")
    [ for (agent, roles) in winners do
          let skills =
              entries
              |> List.filter (fun e ->
                  not (isModule e) && not e.Support && e.Apply && e.Class = classRunOnly && roleMatches roles e.Roles)
              |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
          let modules =
              entries
              |> List.filter (fun e -> isModule e && e.Apply && e.AppliesTo |> List.exists (fun r -> List.contains r roles))
              |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
          // A support folder goes only where a placed skill of the same skills folder names it in `used_by`.
          let support =
              entries
              |> List.filter (fun e ->
                  e.Support
                  && e.Apply
                  && skills |> List.exists (fun s -> List.contains s.Name e.UsedBy && parentOf s.SourceDir = parentOf e.SourceDir))
              |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
          for e in skills do yield mk agent kindSkill e
          for e in support do yield mk agent kindSupport e
          for e in modules do yield mk agent kindModule e ]

/// Stable copies (T068): `scripts/` of every `run_only` skill declared `stable_scripts: true`, whatever agent wins
/// a role (the path must not depend on a resolution). The skill's `catalog/` data folder is placed with them, as
/// `.agents/scripts/<skill>/catalog/`, so the stable copy is self-contained: its scripts look for the data only
/// relative to their own location (`catalog/` beside them here, `../catalog/` in the skill folder).
let expectedScripts (catalog: string) (entries: SkillEntry list) (hashDir: string -> Map<string, string>) : Item list =
    entries
    |> List.filter (fun e -> e.StableScripts && e.Apply && not (isModule e) && e.Class = classRunOnly)
    |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
    |> List.collect (fun e ->
        let scriptsDir = Path.Combine(e.SourceDir, "scripts")
        let scriptFiles = hashDir scriptsDir
        let dataDir = Path.Combine(e.SourceDir, "catalog")
        let dataFiles = hashDir dataDir
        [ if not scriptFiles.IsEmpty then
              yield
                  { Agent = ""
                    Kind = kindScript
                    Name = e.Name
                    Layer = e.Layer
                    Source = sourceRel catalog scriptsDir
                    Files = scriptFiles
                    SourceDir = scriptsDir }
          if not scriptFiles.IsEmpty && not dataFiles.IsEmpty then
              // Files are keyed `catalog/<rel>` and copied from the skill folder, so the target is `<skill>/catalog/<rel>`.
              yield
                  { Agent = ""
                    Kind = kindScript
                    Name = e.Name
                    Layer = e.Layer
                    Source = sourceRel catalog dataDir
                    Files = dataFiles |> Map.toList |> List.map (fun (k, v) -> "catalog/" + k, v) |> Map.ofList
                    SourceDir = e.SourceDir } ])

let private fileMap (items: Item list) : Map<string, Item * string * string> =
    [ for it in items do
          for KeyValue(rel, h) in it.Files do
              yield filePath it rel, (it, rel, h) ]
    |> Map.ofList

/// Plan the actions that bring the disk to `expected`, honouring the lock (see the module header).
/// Sorted by path; a file that is in neither the lock nor the expected set is only ever reported.
let plan (expectedItems: Item list) (lock: Lock) (disk: Map<string, string>) : Action list =
    let exp = fileMap expectedItems
    let owned = fileMap lock.Entries
    let actions = ResizeArray<string * Action>()
    for KeyValue(path, (item, rel, srcHash)) in exp do
        match Map.tryFind path disk with
        | None -> actions.Add(path, Copy(item, rel))
        | Some d when d = srcHash -> ()
        | Some d ->
            match Map.tryFind path owned with
            | Some(_, _, lockHash) -> actions.Add(path, Replace(item, rel, (d <> lockHash)))
            | None -> actions.Add(path, ReportHandAdded path)
    for KeyValue(path, (_, _, lockHash)) in owned do
        if not (exp.ContainsKey path) then
            match Map.tryFind path disk with
            | Some d -> actions.Add(path, RemoveOwned(path, (d <> lockHash)))
            | None -> ()
    for KeyValue(path, _) in disk do
        if not (exp.ContainsKey path) && not (owned.ContainsKey path) then
            actions.Add(path, ReportHandAdded path)
    actions
    |> Seq.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    |> Seq.map snd
    |> Seq.toList

/// The lock after the actions ran: every expected item, minus files that were only reported (a foreign file
/// sitting on an expected path stays untouched and is not ours).
let nextLock (expectedItems: Item list) (actions: Action list) : Lock =
    let reported =
        actions
        |> List.choose (function ReportHandAdded p -> Some p | _ -> None)
        |> Set.ofList
    let entries =
        expectedItems
        |> List.choose (fun it ->
            let files = it.Files |> Map.filter (fun rel _ -> not (reported.Contains(filePath it rel)))
            if files.IsEmpty && not it.Files.IsEmpty then None else Some { it with Files = files; SourceDir = "" })
    { Entries =
        entries
        |> List.sortWith (fun a b ->
            match String.CompareOrdinal(a.Agent, b.Agent) with
            | 0 ->
                match String.CompareOrdinal(a.Kind, b.Kind) with
                | 0 -> String.CompareOrdinal(a.Name, b.Name)
                | c -> c
            | c -> c) }

/// One line per action for the apply output.
let describe (a: Action) : string =
    match a with
    | Copy(it, rel) -> $"placed {filePath it rel}"
    | Replace(it, rel, true) ->
        $"WARN hand-edited copy {filePath it rel} replaced from {it.Source} (edits to tool-owned copies are overwritten; add your own content with: agentic-tool skills add <path>)"
    | Replace(it, rel, false) -> $"updated {filePath it rel}"
    | RemoveOwned(p, true) -> $"WARN removed hand-edited copy {p} (no longer placed for this agent)"
    | RemoveOwned(p, false) -> $"removed {p}"
    | ReportHandAdded p ->
        $"WARN hand-added {p} is not tool-owned; kept (to place your own skill for chosen roles use: agentic-tool skills add <path>)"

// ---------------------------------------------------------------------------
// Lock file
// ---------------------------------------------------------------------------

let private lockOptions = JsonSerializerOptions(WriteIndented = true, NewLine = "\n")

let lockToJson (lock: Lock) : string =
    let root = JsonObject()
    root["version"] <- JsonValue.Create(1)
    let arr = JsonArray()
    for it in lock.Entries do
        let o = JsonObject()
        o["agent"] <- JsonValue.Create(it.Agent)
        o["kind"] <- JsonValue.Create(it.Kind)
        o["name"] <- JsonValue.Create(it.Name)
        o["layer"] <- JsonValue.Create(it.Layer)
        o["source"] <- JsonValue.Create(it.Source)
        let files = JsonObject()
        for KeyValue(rel, h) in it.Files do
            files[rel] <- JsonValue.Create(h)
        o["files"] <- files
        arr.Add(o)
    root["entries"] <- arr
    root.ToJsonString(lockOptions) + "\n"

/// Read the lock; a missing or unreadable file gives the empty lock (every file is then hand-added: the safe side).
let readLock (path: string) : Lock =
    if not (File.Exists path) then
        emptyLock
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as root ->
                match root["entries"] with
                | :? JsonArray as arr ->
                    let str (o: JsonObject) (k: string) =
                        match o[k] with
                        | null -> ""
                        | v -> v.GetValue<string>()
                    let entries =
                        [ for n in arr do
                              match n with
                              | :? JsonObject as o ->
                                  let files =
                                      match o["files"] with
                                      | :? JsonObject as f -> [ for KeyValue(k, v) in f do if not (isNull v) then yield k, v.GetValue<string>() ] |> Map.ofList
                                      | _ -> Map.empty
                                  yield
                                      { Agent = str o "agent"
                                        Kind = str o "kind"
                                        Name = str o "name"
                                        Layer = str o "layer"
                                        Source = str o "source"
                                        Files = files
                                        SourceDir = "" }
                              | _ -> () ]
                    { Entries = entries }
                | _ -> emptyLock
            | _ -> emptyLock
        with _ ->
            emptyLock

/// Write the lock only when the text changes. Returns true when written.
let writeLock (path: string) (lock: Lock) : bool =
    let text = lockToJson lock
    let same = File.Exists path && File.ReadAllText path = text
    if same then
        false
    else
        PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue ".") |> ignore
        PathSafety.SafeFile.WriteAllText(path, text, UTF8Encoding(false))
        true

// ---------------------------------------------------------------------------
// Execution (file IO)
// ---------------------------------------------------------------------------

let private pruneEmptyDirs (agentsDir: string) =
    if Directory.Exists agentsDir then
        for agentDir in Directory.GetDirectories agentsDir do
            let rec prune (d: string) =
                for sub in Directory.GetDirectories d do
                    prune sub
                if Directory.GetFileSystemEntries(d).Length = 0 then
                    PathSafety.SafeDir.Delete d
            prune agentDir

/// Run the actions against `agentsDir` (`<project>/.agents/agents`). Files are real copies (no links).
/// `generated` gives the text of generated files (the index) by path relative to `agentsDir`; every other
/// copy comes from the item's `SourceDir`.
let execute (agentsDir: string) (generated: Map<string, string>) (actions: Action list) : unit =
    let dst (p: string) = Path.Combine(agentsDir, p.Replace('/', Path.DirectorySeparatorChar))
    let write (it: Item) (rel: string) =
        let p = filePath it rel
        let target = dst p
        PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName target |> Option.ofObj |> Option.defaultValue ".") |> ignore
        match Map.tryFind p generated with
        | Some text -> PathSafety.SafeFile.WriteAllText(target, text, UTF8Encoding(false))
        | None -> PathSafety.SafeFile.Copy(Path.Combine(it.SourceDir, rel.Replace('/', Path.DirectorySeparatorChar)), target, true)
    for a in actions do
        match a with
        | Copy(it, rel) -> write it rel
        | Replace(it, rel, _) -> write it rel
        | RemoveOwned(p, _) ->
            let f = dst p
            if File.Exists f then PathSafety.SafeFile.Delete f
        | ReportHandAdded _ -> ()
    pruneEmptyDirs agentsDir
