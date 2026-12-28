module Agentic.Tool.Registry

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

type WorkspaceHints = { Name: string option }

type WorkspaceEntry =
    { Path: string
      RegisteredAt: string
      Source: string
      Hints: WorkspaceHints }

type WorkspaceRegistry =
    { Version: int
      UpdatedAt: string
      Workspaces: WorkspaceEntry list }

let private jsonOpts =
    JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

/// Tests only: a per-flow state directory (AsyncLocal, so parallel tests never see each other's or the real one).
let private stateOverride = Threading.AsyncLocal<string option>()

let withStateDirectory (dir: string) (f: unit -> 'a) : 'a =
    let before = stateOverride.Value
    stateOverride.Value <- Some dir
    try f () finally stateOverride.Value <- before

let registryDirectory () =
    let fromEnv = Environment.GetEnvironmentVariable("AGENTIC_PIPELINE_HOME")
    if stateOverride.Value.IsSome then
        stateOverride.Value.Value
    elif not (String.IsNullOrWhiteSpace(fromEnv)) then
        fromEnv.Trim()
    else
        let xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
        if not (String.IsNullOrWhiteSpace(xdg)) then
            Path.Combine(xdg.Trim(), "agentic-pipeline")
        else
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentic-pipeline")

let registryPath () = Path.Combine(registryDirectory (), "workspace-registry.json")

// ---------------------------------------------------------------------------
// Per-user run state (D1 gate ledger, D2 run lock): `<state dir>/runs/<project-id>/<session>/<engine-run-id>.json`.
// It lives outside the project on purpose: the project's edit checks never cover it, and while an agent-step session
// is in progress the Claude Code hooks block the edit tools (`pre-edit`) and, heuristically, Bash commands (`pre-bash`)
// that reach it (D4). The per-user state directory is the one location outside the project the tool writes (registries.md "Path
// safety", exception); every write below stays inside it and refuses a link on any segment under `runs/`.
// ---------------------------------------------------------------------------

/// Root of the per-user run state.
let userRunsDirectory () = Path.Combine(registryDirectory (), "runs")

/// The folder of the plugin for Claude Code (spec 022 step 5a-3, `ChatPlugin`). It is written as the run state is.
let claudePluginDirectory () = Path.Combine(registryDirectory (), "claude-plugin")

let private isLinkEntry (p: string) =
    try
        let info: FileSystemInfo = if Directory.Exists p then DirectoryInfo(p) :> FileSystemInfo else FileInfo(p) :> FileSystemInfo
        info.Exists && (not (isNull info.LinkTarget) || info.Attributes.HasFlag FileAttributes.ReparsePoint)
    with _ -> false

let private problemBelow (what: string) (roots: string list) (path: string) : string option =
    let roots = roots |> List.map (fun r -> Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
    let full = Path.GetFullPath(path)
    let cmp = if OperatingSystem.IsLinux() then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase
    match roots |> List.tryFind (fun root -> full.StartsWith(root + string Path.DirectorySeparatorChar, cmp)) with
    | None -> Some $"{full} is not under {what} {roots.Head}"
    | Some root ->
        let rest = full.Substring(root.Length + 1).Split([| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |], StringSplitOptions.RemoveEmptyEntries)
        let mutable cur = root
        let mutable problem = if isLinkEntry root then Some $"{root} is a link" else None
        for seg in rest do
            cur <- Path.Combine(cur, seg)
            if problem.IsNone && isLinkEntry cur then problem <- Some $"{cur} is a link"
        problem

let private state = "the per-user run state"

/// Why a path under the per-user run state may not be written (a link on a segment, or not under `runs/` or the folder of the plugin), else None.
let userStateProblem (path: string) : string option = problemBelow state [ userRunsDirectory (); claudePluginDirectory () ] path

let private writeChecked (what: string) (problem: string -> string option) (path: string) (text: string) : Result<unit, string> =
    match problem path with
    | Some p -> Error $"refused to write {what}: {p}; nothing was written"
    | None ->
        try
            match Path.GetDirectoryName(path) with
            | null -> ()
            | dir -> Directory.CreateDirectory(dir) |> ignore
            match problem path with
            | Some p -> Error $"refused to write {what}: {p}; nothing was written"
            | None ->
                let tmp = path + ".tmp"
                File.WriteAllText(tmp, text)
                File.Move(tmp, path, true)
                Ok()
        with ex ->
            Error $"could not write {what} {path}: {ex.Message}"

/// Write one per-user run state file (temp file + move, so a crash never leaves half a file).
let writeUserState (path: string) (text: string) : Result<unit, string> = writeChecked state userStateProblem path text

let private deleteChecked (what: string) (problem: string -> string option) (path: string) : Result<unit, string> =
    match problem path with
    | Some p -> Error $"refused to delete from {what}: {p}; nothing was deleted"
    | None ->
        try
            if File.Exists path then File.Delete path
            Ok()
        with ex ->
            Error $"could not delete the file {path} of {what}: {ex.Message}"

/// Delete one per-user run state file (a probe-cache entry whose check failed). Refused on a link segment, like a write.
let deleteUserState (path: string) : Result<unit, string> = deleteChecked state userStateProblem path

// The same for a folder of code for the chats (`ChatPlugin`), which for Copilot lies in the settings folder of Copilot. A link to that
// folder itself or in it is refused; how the folders above it are linked is the matter of the human.

let private code = "the folder"
let codeProblem (folder: string) (path: string) : string option = problemBelow code [ folder ] path
let writeCode (folder: string) (path: string) (text: string) : Result<unit, string> = writeChecked code (codeProblem folder) path text
let deleteCode (folder: string) (path: string) : Result<unit, string> = deleteChecked code (codeProblem folder) path

/// Open a file to read it, also one another program holds open for writing (a log, a database). Never a pipe,
/// which would wait for somebody to write.
let openShared (path: string) : Stream =
    if PathSafety.isSpecialFile path then raise (IOException $"{path} is no regular file")
    new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

/// The text of a file that somebody else may be writing or replacing.
let readShared (path: string) : string =
    use reader = new StreamReader(openShared path)
    reader.ReadToEnd()

/// Secret scan (spec 019): copy one project file into a scan staging folder under the per-user run state. The source
/// must be a regular file (never a link: a link to a key outside the project is never copied); the destination is
/// refused on a link segment, like any per-user state write.
let stageUserFile (src: string) (dst: string) : Result<unit, string> =
    if isLinkEntry src || not (File.Exists src) || PathSafety.isSpecialFile src then Error $"{src} is not a regular file"
    else
        match userStateProblem dst with
        | Some p -> Error $"refused to stage into the per-user run state: {p}"
        | None ->
            try
                match Path.GetDirectoryName(dst) with
                | null -> ()
                | dir -> Directory.CreateDirectory(dir) |> ignore
                match userStateProblem dst with
                | Some p -> Error $"refused to stage into the per-user run state: {p}"
                | None ->
                    use from = openShared src
                    use into = File.Create dst
                    from.CopyTo into
                    Ok()
            with ex ->
                Error $"could not stage {src}: {ex.Message}"

/// Secret scan (spec 019): delete a scan staging folder (or report file) under the per-user run state; never follows a
/// link (a link inside is removed as a link).
let deleteUserStateTree (path: string) : unit =
    match userStateProblem path with
    | Some _ -> ()
    | None ->
        let rec del (p: string) =
            if isLinkEntry p then (try (if Directory.Exists p then Directory.Delete p else File.Delete p) with _ -> ())
            elif Directory.Exists p then
                for e in (try Directory.GetFileSystemEntries p with _ -> [||]) do del e
                (try Directory.Delete p with _ -> ())
            elif File.Exists p then (try File.Delete p with _ -> ())
        del path

/// Append one line to a per-user run state file (P1: the journal of the tool's own writes; several processes append,
/// so a line is one small append, never a rewrite).
let appendUserState (path: string) (line: string) : Result<unit, string> =
    match userStateProblem path with
    | Some p -> Error $"refused to write the per-user run state: {p}; nothing was written"
    | None ->
        try
            match Path.GetDirectoryName(path) with
            | null -> ()
            | dir -> Directory.CreateDirectory(dir) |> ignore
            match userStateProblem path with
            | Some p -> Error $"refused to write the per-user run state: {p}; nothing was written"
            | None ->
                File.AppendAllText(path, line + "\n")
                Ok()
        with ex ->
            Error $"could not write the per-user run state {path}: {ex.Message}"

/// Run `f` while this process holds the file `path` of the per-user run state open for itself alone. The system frees it
/// when the process ends, so a crash leaves nothing to clean up; the empty file stays. Waits up to `waitMs`. Ok None:
/// another process has it.
let withUserStateLock (path: string) (waitMs: int) (f: unit -> 'a) : Result<'a option, string> =
    match userStateProblem path with
    | Some p -> Error $"refused to lock in the per-user run state: {p}"
    | None ->
        let clock = Diagnostics.Stopwatch.StartNew()
        let rec take () : Result<FileStream option, string> =
            try
                Path.GetDirectoryName path |> Option.ofObj |> Option.iter (fun dir -> Directory.CreateDirectory dir |> ignore)
                Ok(Some(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)))
            with
            | :? UnauthorizedAccessException as ex -> Error $"could not lock {path}: {ex.Message}"
            | :? IOException when clock.ElapsedMilliseconds < int64 waitMs ->
                Threading.Thread.Sleep 50
                take ()
            | :? IOException -> Ok None
            | ex -> Error $"could not lock {path}: {ex.Message}"
        match take () with
        | Error e -> Error e
        | Ok None -> Ok None
        | Ok(Some held) ->
            use _ = held
            Ok(Some(f ()))

/// The path as the registry keeps it: absolute, no trailing separator.
let normalizePath (path: string) =
    try
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    with _ ->
        path

let private nowIso () = DateTime.UtcNow.ToString("o")

let emptyRegistry () : WorkspaceRegistry =
    { Version = 1
      UpdatedAt = nowIso ()
      Workspaces = [] }

/// The registry as stored (`RegisteredAt` is empty when the entry has none), or why the file cannot be read.
let tryLoad () : Result<WorkspaceRegistry, string> =
    let path = registryPath ()
    if not (File.Exists(path)) then
        Ok(emptyRegistry ())
    else
        try
            let root = JsonNode.Parse(File.ReadAllText(path)).AsObject()
            let version =
                if root.ContainsKey("version") && root["version"] <> null then
                    root["version"].GetValue<int>()
                else
                    1
            let updated =
                if root.ContainsKey("updated_at") && root["updated_at"] <> null then
                    root["updated_at"].ToString()
                else
                    nowIso ()
            let entries = ResizeArray<WorkspaceEntry>()
            if root.ContainsKey("workspaces") && root["workspaces"] <> null then
                for node in root["workspaces"].AsArray() do
                    let o = node.AsObject()
                    let p =
                        if o.ContainsKey("path") && o["path"] <> null then
                            o["path"].ToString()
                        else
                            ""
                    if not (String.IsNullOrWhiteSpace(p)) then
                        let registered =
                            if o.ContainsKey("registered_at") && o["registered_at"] <> null then
                                o["registered_at"].ToString()
                            else
                                ""
                        let source =
                            if o.ContainsKey("source") && o["source"] <> null then
                                o["source"].ToString()
                            else
                                "manual"
                        let name =
                            if o.ContainsKey("hints") && o["hints"] <> null then
                                let h = o["hints"].AsObject()
                                if h.ContainsKey("name") && h["name"] <> null then
                                    Some(h["name"].ToString())
                                else
                                    None
                            else
                                None
                        entries.Add(
                            { Path = normalizePath p
                              RegisteredAt = registered
                              Source = source
                              Hints = { Name = name } }
                        )
            Ok { Version = version; UpdatedAt = updated; Workspaces = entries |> Seq.toList }
        with ex ->
            Error ex.Message

let private stamped (reg: WorkspaceRegistry) : WorkspaceRegistry =
    { reg with Workspaces = reg.Workspaces |> List.map (fun w -> if w.RegisteredAt = "" then { w with RegisteredAt = nowIso () } else w) }

let load () : WorkspaceRegistry =
    match tryLoad () with
    | Ok reg -> stamped reg
    | Error _ -> emptyRegistry ()

let save (reg: WorkspaceRegistry) =
    let dir = registryDirectory ()
    Directory.CreateDirectory(dir) |> ignore
    let root = JsonObject()
    root["version"] <- JsonValue.Create(reg.Version)
    root["updated_at"] <- JsonValue.Create(nowIso ())
    let arr = JsonArray()
    for w in reg.Workspaces do
        let o = JsonObject()
        o["path"] <- JsonValue.Create(w.Path)
        o["registered_at"] <- JsonValue.Create(w.RegisteredAt)
        o["source"] <- JsonValue.Create(w.Source)
        let hints = JsonObject()
        match w.Hints.Name with
        | Some n when not (String.IsNullOrWhiteSpace(n)) -> hints["name"] <- JsonValue.Create(n)
        | _ -> ()
        o["hints"] <- hints
        arr.Add(o)
    root["workspaces"] <- arr
    PathSafety.replaceText (registryPath ()) (root.ToJsonString(jsonOpts))

/// Idempotent register: same path updates hints/source; no duplicate rows. Raises when the list is there and cannot be read: with
/// only this workspace in it, the others would be gone.
let register (path: string) (source: string) (hintName: string option) =
    let full = normalizePath path
    let name =
        match hintName with
        | Some n when not (String.IsNullOrWhiteSpace(n)) -> Some n
        | _ ->
            try
                Some(DirectoryInfo(full).Name)
            with _ ->
                None
    let reg =
        match tryLoad () with
        | Ok reg -> stamped reg
        | Error why -> raise (InvalidDataException $"{registryPath ()} cannot be read ({why}); nothing was written. Correct the file, or move it away to begin a new list")
    let updated =
        match reg.Workspaces |> List.tryFindIndex (fun w -> String.Equals(w.Path, full, StringComparison.OrdinalIgnoreCase)) with
        | Some i ->
            let existing = reg.Workspaces.[i]
            let entry =
                { existing with
                    Source = source
                    Hints = { Name = name } }
            { reg with
                Workspaces = reg.Workspaces |> List.mapi (fun idx w -> if idx = i then entry else w)
                UpdatedAt = nowIso () }
        | None ->
            let entry =
                { Path = full
                  RegisteredAt = nowIso ()
                  Source = source
                  Hints = { Name = name } }
            { reg with
                Workspaces = reg.Workspaces @ [ entry ]
                UpdatedAt = nowIso () }
    save updated
    updated
