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

let registryDirectory () =
    let fromEnv = Environment.GetEnvironmentVariable("AGENTIC_PIPELINE_HOME")
    if not (String.IsNullOrWhiteSpace(fromEnv)) then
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

/// Tests only: a per-flow state directory (AsyncLocal, so parallel tests never see each other's or the real one).
let private stateOverride = Threading.AsyncLocal<string option>()

let withStateDirectory (dir: string) (f: unit -> 'a) : 'a =
    let before = stateOverride.Value
    stateOverride.Value <- Some dir
    try f () finally stateOverride.Value <- before

/// Root of the per-user run state.
let userRunsDirectory () =
    match stateOverride.Value with
    | Some d -> Path.Combine(d, "runs")
    | None -> Path.Combine(registryDirectory (), "runs")

let private isLinkEntry (p: string) =
    try
        let info: FileSystemInfo = if Directory.Exists p then DirectoryInfo(p) :> FileSystemInfo else FileInfo(p) :> FileSystemInfo
        info.Exists && (not (isNull info.LinkTarget) || info.Attributes.HasFlag FileAttributes.ReparsePoint)
    with _ -> false

/// Why a path under the per-user run state may not be written (a link on a segment, or not under `runs/`), else None.
let userStateProblem (path: string) : string option =
    let root = Path.GetFullPath(userRunsDirectory ()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    let full = Path.GetFullPath(path)
    let cmp = if OperatingSystem.IsLinux() then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase
    if not (full.StartsWith(root + string Path.DirectorySeparatorChar, cmp)) then
        Some $"{full} is not under the per-user run state {root}"
    else
        let rest = full.Substring(root.Length + 1).Split([| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |], StringSplitOptions.RemoveEmptyEntries)
        let mutable cur = root
        let mutable problem = if isLinkEntry root then Some $"{root} is a link" else None
        for seg in rest do
            cur <- Path.Combine(cur, seg)
            if problem.IsNone && isLinkEntry cur then problem <- Some $"{cur} is a link"
        problem

/// Write one per-user run state file (temp file + move, so a crash never leaves half a file).
let writeUserState (path: string) (text: string) : Result<unit, string> =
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
                let tmp = path + ".tmp"
                File.WriteAllText(tmp, text)
                File.Move(tmp, path, true)
                Ok()
        with ex ->
            Error $"could not write the per-user run state {path}: {ex.Message}"

/// Delete one per-user run state file (a probe-cache entry whose check failed). Refused on a link segment, like a write.
let deleteUserState (path: string) : Result<unit, string> =
    match userStateProblem path with
    | Some p -> Error $"refused to delete from the per-user run state: {p}; nothing was deleted"
    | None ->
        try
            if File.Exists path then File.Delete path
            Ok()
        with ex ->
            Error $"could not delete the per-user run state file {path}: {ex.Message}"

/// Secret scan (spec 019): copy one project file into a scan staging folder under the per-user run state. The source
/// must be a regular file (never a link: a link to a key outside the project is never copied); the destination is
/// refused on a link segment, like any per-user state write.
let stageUserFile (src: string) (dst: string) : Result<unit, string> =
    if isLinkEntry src || not (File.Exists src) then Error $"{src} is not a regular file"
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
                    File.Copy(src, dst, true)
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

let private normalizePath (path: string) =
    try
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    with _ ->
        path

let private nowIso () = DateTime.UtcNow.ToString("o")

let emptyRegistry () : WorkspaceRegistry =
    { Version = 1
      UpdatedAt = nowIso ()
      Workspaces = [] }

let load () : WorkspaceRegistry =
    let path = registryPath ()
    if not (File.Exists(path)) then
        emptyRegistry ()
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
                                nowIso ()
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
            { Version = version; UpdatedAt = updated; Workspaces = entries |> Seq.toList }
        with _ ->
            emptyRegistry ()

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
    File.WriteAllText(registryPath (), root.ToJsonString(jsonOpts))

/// Idempotent register: same path updates hints/source; no duplicate rows.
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
    let reg = load ()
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
