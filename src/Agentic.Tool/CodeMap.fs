module Agentic.Tool.CodeMap

// Spec 014 increment E1: the code `map` layer (FR-057, FR-059, FR-060, FR-062, FR-063).
//
// The provider is codebase-memory-mcp, called only as `codebase-memory-mcp cli <tool> <flags>` with an argument list:
// never as an MCP server, never its `install`, `update` or `uninstall` verbs (they edit client configs and the binary).
// The provider is a record of functions (as `ReviewArv.Arv`), so tests need no binary. The map lives in the per-user
// state, keyed by the worktree's own path: the project's `.agents/` and `_code_agent/` are protected areas, and a map is
// stamped with one HEAD, so two worktrees at different commits must not share a store.
//
// Nothing here may block a card: every provider failure ends in the `rg-words` fallback slice, labelled.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open YamlDotNet.RepresentationModel

// ---------------------------------------------------------------------------
// Manifest keys (code_intel.map.*)
// ---------------------------------------------------------------------------

/// The release the slice cutting is validated against (research.md "Increment E spike"). A manifest may pin another one.
let pinnedVersion = "0.13.0"
let providerName = "codebase-memory-mcp"

type Config =
    { Provider: string
      Version: string
      Path: string option
      Languages: string list
      Rebuild: string
      SliceBudget: int
      Edges: string list
      Fallback: string
      /// Spec 016 FR-021: the most candidates the "Possible existing code" block of an implement brief lists.
      ReuseCandidates: int }

/// A project with no `code_intel.map` block has no provider: it still gets the labelled fallback slice.
let defaultConfig =
    { Provider = "none"
      Version = pinnedVersion
      Path = None
      Languages = []
      Rebuild = "on_head_change"
      SliceBudget = 1500
      Edges = [ "CALLS"; "USAGE" ]
      Fallback = "rg-words"
      ReuseCandidates = 5 }

// ---- small helpers ----
let private exitText (code: int option) = match code with Some c -> string c | None -> "none or timeout"
let private boolText (b: bool) = if b then "true" else "false"

let private providers = [ providerName; "none" ]
let private rebuilds = [ "on_head_change"; "manual" ]
let private fallbacks = [ "rg-words"; "none" ]
let private edgeName = Regex(@"^[A-Z][A-Z_]{1,30}$", RegexOptions.Compiled)

let private mapNode (project: string) : JsonObject option =
    match Settings.tryParseObject (Path.Combine(project, "pipeline.manifest.json")) with
    | Some root ->
        match root["code_intel"] with
        | :? JsonObject as ci ->
            match ci["map"] with
            | :? JsonObject as m -> Some m
            | _ -> None
        | _ -> None
    | None -> None

let private str (n: JsonObject) (key: string) : string option =
    match n[key] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s when not (String.IsNullOrWhiteSpace s) -> Some(s.Trim())
        | _ -> None
    | _ -> None

let private strList (n: JsonObject) (key: string) : string list option =
    match n[key] with
    | :? JsonArray as a ->
        Some(
            a
            |> Seq.choose (fun x ->
                match x with
                | :? JsonValue as v ->
                    match v.TryGetValue<string>() with
                    | true, s when not (String.IsNullOrWhiteSpace s) -> Some(s.Trim())
                    | _ -> None
                | _ -> None)
            |> Seq.toList
        )
    | _ -> None

/// `code_intel.map.*` with defaults, and the problems found (an unknown value is reported and the default used).
let readConfigChecked (project: string) : Config * string list =
    match mapNode project with
    | None -> defaultConfig, []
    | Some m ->
        let problems = ResizeArray<string>()
        let oneOf key (allowed: string list) (dflt: string) =
            match str m key with
            | None -> dflt
            | Some v when List.contains v allowed -> v
            | Some v ->
                let list = String.Join(" | ", allowed)
                problems.Add($"code_intel.map.{key} is '{v}'; allowed: {list}")
                dflt
        let budget =
            match m["slice_budget_tokens"] with
            | :? JsonValue as v ->
                match v.TryGetValue<int>() with
                | true, n when n >= 100 && n <= 20000 -> n
                | _ ->
                    problems.Add("code_intel.map.slice_budget_tokens must be a whole number from 100 to 20000")
                    defaultConfig.SliceBudget
            | _ -> defaultConfig.SliceBudget
        let edges =
            match strList m "edges" with
            | Some es when not es.IsEmpty && es |> List.forall edgeName.IsMatch -> es |> List.distinct
            | Some _ ->
                problems.Add("code_intel.map.edges must list edge names such as CALLS and USAGE")
                defaultConfig.Edges
            | None -> defaultConfig.Edges
        let reuse =
            match m["reuse_candidates"] with
            | :? JsonValue as v ->
                match v.TryGetValue<int>() with
                | true, n when n >= 1 && n <= 20 -> n
                | _ ->
                    problems.Add("code_intel.map.reuse_candidates must be a whole number from 1 to 20")
                    defaultConfig.ReuseCandidates
            | _ -> defaultConfig.ReuseCandidates
        { Provider = oneOf "provider" providers defaultConfig.Provider
          Version = defaultArg (str m "version") defaultConfig.Version
          Path = str m "path"
          Languages = defaultArg (strList m "languages") [] |> List.map (fun l -> l.ToLowerInvariant())
          Rebuild = oneOf "rebuild" rebuilds defaultConfig.Rebuild
          SliceBudget = budget
          Edges = edges
          Fallback = oneOf "fallback" fallbacks defaultConfig.Fallback
          ReuseCandidates = reuse },
        List.ofSeq problems

let readConfig (project: string) : Config = fst (readConfigChecked project)

// ---------------------------------------------------------------------------
// Provider (a record of functions; the real one starts the binary)
// ---------------------------------------------------------------------------

/// `Run argv timeoutMs`: argv without the program name; (exit code, stdout). None exit code: did not start or timed out.
type Provider =
    { Name: string
      Installed: bool
      Version: unit -> string option
      Run: string list -> int -> int option * string }

let private runWithEnv (exe: string) (args: string list) (cwd: string) (env: (string * string) list) (timeoutMs: int) : int option * string =
    try
        let psi = Diagnostics.ProcessStartInfo(exe)
        for a in args do psi.ArgumentList.Add a
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.StandardOutputEncoding <- UTF8Encoding(false)
        if Directory.Exists cwd then psi.WorkingDirectory <- cwd
        for (k, v) in env do psi.Environment[k] <- v
        match Diagnostics.Process.Start psi with
        | null -> None, ""
        | proc ->
            use p = proc
            (try p.StandardInput.Close() with _ -> ())
            let out = Piped.text p.StandardOutput
            let err = Piped.text p.StandardError
            let exited = p.WaitForExit timeoutMs
            if not exited then (try p.Kill true with _ -> ())
            Tasks.Task.WaitAll([| out :> Tasks.Task; err |], 2000) |> ignore
            (if exited then Some p.ExitCode else None), (if out.IsCompletedSuccessfully then out.Result else "")
    with _ -> None, ""

/// The only calls this tool makes: `cli index_repository | list_projects | query_graph`. Everything else (`install`,
/// `update`, `uninstall`, `config`, `daemon`, the MCP server mode) is refused before it reaches the program.
let allowedArgv (argv: string list) : bool =
    let rec afterFlags (xs: string list) = match xs with | "--quiet" :: r -> afterFlags r | r -> r
    match argv with
    | "cli" :: rest ->
        match afterFlags rest with
        | ("index_repository" | "list_projects" | "query_graph") :: _ -> true
        | _ -> false
    | [ "--version" ] -> true
    | _ -> false

/// The real binary on PATH, working on `store` (its `CBM_CACHE_DIR`). Absent: `Installed = false`.
let real (project: string) (store: string) : Provider =
    match Tools.resolveExecutable providerName with
    | Some exe ->
        { Name = providerName
          Installed = true
          Version =
            fun () ->
                let code, out = runWithEnv exe [ "--version" ] project [] 10_000
                match code with
                | Some 0 ->
                    let m = Regex.Match(out, @"(\d+\.\d+\.\d+)")
                    if m.Success then Some m.Groups[1].Value else None
                | _ -> None
          Run = fun argv timeoutMs -> if allowedArgv argv then runWithEnv exe argv project [ "CBM_CACHE_DIR", store ] timeoutMs else None, "" }
    | None -> { Name = providerName; Installed = false; Version = (fun () -> None); Run = fun _ _ -> None, "" }

let private providerOverride = new AsyncLocal<Provider option>()

/// Tests: run `f` with `p` as the provider of every call made in it (this thread and its async continuations only).
let withProvider (p: Provider) (f: unit -> 'a) : 'a =
    let old = providerOverride.Value
    providerOverride.Value <- Some p
    try f () finally providerOverride.Value <- old

let private shaHex (s: string) =
    use h = SHA256.Create()
    Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes s)).ToLowerInvariant()

/// Where the map of this project (this worktree) is: `code_intel.map.path` when set, else the per-user state.
let storeDir (project: string) (cfg: Config) : string =
    match cfg.Path with
    | Some p -> Path.GetFullPath(Path.Combine(project, p))
    | None ->
        let key = (Path.GetFullPath project).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        let key = if OperatingSystem.IsLinux() then key else key.ToLowerInvariant()
        Path.Combine(Registry.userRunsDirectory (), "maps", (shaHex key).Substring(0, 16))

let stampPath (store: string) = Path.Combine(store, "map.stamp.json")

/// The provider to use, or why there is none. An installed binary of another version than the pin is not used: the
/// slice cutting is validated against one release only.
let resolveProvider (project: string) (cfg: Config) : Result<Provider, string> =
    if cfg.Provider <> providerName then
        Error "code_intel.map.provider is none"
    else
        let p =
            match providerOverride.Value with
            | Some o -> o
            | None -> real project (storeDir project cfg)
        if not p.Installed then Error $"{providerName} is not installed (not found on PATH)"
        else
            match p.Version() with
            | Some v when v = cfg.Version -> Ok p
            | Some v -> Error $"{providerName} {v} is installed, the manifest pins {cfg.Version}"
            | None -> Error $"{providerName} did not report a version"

// ---------------------------------------------------------------------------
// git (argument lists, in the directory the command runs in: a linked worktree has its own HEAD)
// ---------------------------------------------------------------------------

let private git (project: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        match Tools.runArgvStdout exe args project 15_000 with
        | Some 0, out -> Some(out.Trim())
        | _ -> None

/// git with an argument list in one fixed folder: its trimmed output, None when it failed.
type private Reader = string list -> string option

let private headBy (read: Reader) : string option =
    match read [ "rev-parse"; "HEAD" ] with
    | Some s when s <> "" -> Some(s.Split('\n').[0].Trim())
    | _ -> None

let headCommit (project: string) : string option = headBy (git project)

let private dirtyBy (read: Reader) : bool =
    match read [ "status"; "--porcelain"; "-uno" ] with
    | Some s -> s <> ""
    | None -> false

// ---------------------------------------------------------------------------
// The repositories of a workspace (spec 021 FR-015). Without a repo table there is one, the project itself, and nothing
// below runs. With a table each repo has a map, a store and a stamp of its own: a commit in one makes only its map stale.
// ---------------------------------------------------------------------------

/// One repository whose code is mapped and searched.
type Part =
    { /// None: the workspace itself, without its listed repos.
      Repo: Repos.Repo option
      Folder: string
      /// What stands before its paths to make them relative to the workspace: `<path>/`, or nothing.
      Prefix: string }

/// The listed repos in the order of the table, then the workspace itself; empty without a table.
let partsOf (project: string) : Part list =
    match Repos.listed project with
    | [] -> []
    | repos ->
        [ for r in repos -> { Repo = Some r; Folder = Repos.folderOf project r; Prefix = r.Path + "/" } ]
        @ [ { Repo = None; Folder = project; Prefix = "" } ]

let partName (p: Part) : string = match p.Repo with Some r -> r.Id | None -> "the workspace itself"

let private reposOf (parts: Part list) : Repos.Repo list = parts |> List.choose (fun p -> p.Repo)

/// The part that holds a path given relative to the workspace.
let private partOf (project: string) (parts: Part list) (path: string) : Part option =
    let repo = Repos.repoOf project (reposOf parts) path
    parts |> List.tryFind (fun p -> p.Repo = repo)

/// A repo is read as the checks of `step done` read it: nothing is written into it and no parent repository is taken for it.
let private readerOf (p: Part) : Reader =
    if p.Repo.IsNone then git p.Folder
    else fun args -> Repos.runGit p.Folder args 30_000 |> Result.toOption |> Option.map (fun s -> s.Trim())

/// The settings of one part. A folder the manifest names for the map holds one store per part (`_workspace` is no repo id).
let private configOf (project: string) (cfg: Config) (p: Part) : Config =
    { cfg with Path = cfg.Path |> Option.map (fun path -> Path.GetFullPath(Path.Combine(project, path, (match p.Repo with Some r -> r.Id | None -> "_workspace")))) }

// ---------------------------------------------------------------------------
// Stamp
// ---------------------------------------------------------------------------

type Stamp =
    { Commit: string
      ProviderVersion: string
      BuiltAt: string
      ProjectName: string
      Dirty: bool }

let readStamp (store: string) : Stamp option =
    try
        match JsonNode.Parse(File.ReadAllText(stampPath store)) with
        | :? JsonObject as o ->
            let s (k: string) = match o[k] with | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, x -> x | _ -> "") | _ -> ""
            let c = s "commit"
            if c = "" then None
            else
                Some
                    { Commit = c
                      ProviderVersion = s "provider_version"
                      BuiltAt = s "built_at"
                      ProjectName = s "project"
                      Dirty = (match o["dirty"] with | :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false) }
        | _ -> None
    with _ -> None

let private underStateMaps (store: string) =
    let root = Path.Combine(Registry.userRunsDirectory (), "maps")
    (Path.GetFullPath store).StartsWith(Path.GetFullPath root + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)

/// Write one file of the map store: the per-user state through the registry's guarded writer (a link on the path is
/// refused), a `code_intel.map.path` inside the project through PathSafety.
let private writeStoreFile (store: string) (path: string) (text: string) =
    if underStateMaps store then
        match Registry.writeUserState path text with
        | Ok() -> ()
        | Error e -> failwith e
    else
        PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName path) |> ignore
        PathSafety.SafeFile.WriteAllText(path, text)

let private writeStamp (store: string) (s: Stamp) =
    let o = JsonObject()
    o["commit"] <- JsonValue.Create s.Commit
    o["provider"] <- JsonValue.Create providerName
    o["provider_version"] <- JsonValue.Create s.ProviderVersion
    o["built_at"] <- JsonValue.Create s.BuiltAt
    o["project"] <- JsonValue.Create s.ProjectName
    o["dirty"] <- JsonValue.Create s.Dirty
    writeStoreFile store (stampPath store) (o.ToJsonString(JsonSerializerOptions(WriteIndented = true)) + "\n")

// ---------------------------------------------------------------------------
// Reading the provider's JSON (tolerant: columns+rows, an array of objects, or an object holding one)
// ---------------------------------------------------------------------------

let private cellText (n: JsonNode) : string =
    match n with
    | null -> ""
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> s
        | _ -> v.ToJsonString().Trim('"')
    | other -> other.ToJsonString()

/// Rows of a `--format json` answer as column-name -> text maps. Unreadable text: Error.
let parseRows (text: string) : Result<Map<string, string> list, string> =
    let start = text.IndexOfAny [| '{'; '[' |]
    if start < 0 then Error "no JSON in the answer"
    else
        try
            let rec fromObjectArray (a: JsonArray) =
                a
                |> Seq.choose (fun x ->
                    match x with
                    | :? JsonObject as o -> Some(o |> Seq.map (fun kv -> kv.Key, cellText kv.Value) |> Map.ofSeq)
                    | _ -> None)
                |> Seq.toList
            let rec fromNode (n: JsonNode) : Map<string, string> list option =
                match n with
                | :? JsonObject as o ->
                    match o["columns"], o["rows"] with
                    | (:? JsonArray as cols), (:? JsonArray as rows) ->
                        let names = cols |> Seq.map cellText |> Seq.toList
                        rows
                        |> Seq.map (fun r ->
                            match r with
                            | :? JsonArray as cells -> List.zip (List.truncate cells.Count names) (cells |> Seq.map cellText |> Seq.truncate names.Length |> Seq.toList) |> Map.ofList
                            | :? JsonObject as ro -> ro |> Seq.map (fun kv -> kv.Key, cellText kv.Value) |> Map.ofSeq
                            | _ -> Map.empty)
                        |> Seq.toList
                        |> Some
                    | _ ->
                        o
                        |> Seq.tryPick (fun kv ->
                            match kv.Value with
                            | :? JsonArray as a when a.Count > 0 && (a[0] :? JsonObject) -> Some(fromObjectArray a)
                            | :? JsonObject as inner -> fromNode inner
                            | _ -> None)
                | :? JsonArray as a -> Some(fromObjectArray a)
                | _ -> None
            match fromNode (JsonNode.Parse(text.Substring start, documentOptions = JsonDocumentOptions(AllowTrailingCommas = true))) with
            | Some rows -> Ok rows
            | None -> Ok []
        with ex -> Error $"unreadable JSON: {ex.Message}"

let private cell (row: Map<string, string>) (names: string list) : string =
    names |> List.tryPick (fun n -> Map.tryFind n row) |> Option.defaultValue ""

// ---------------------------------------------------------------------------
// Build and status
// ---------------------------------------------------------------------------

let private projectNamesOf (text: string) : string list =
    match parseRows text with
    | Ok rows -> rows |> List.map (fun r -> cell r [ "name"; "project" ]) |> List.filter (fun n -> n <> "")
    | Error _ -> []

/// A clean rebuild (FR-060 decision 2026-12-17): the old store is removed first, then the project is indexed and the
/// stamp written. A store outside the per-user state is wiped only when it is empty or holds an earlier map.
let private buildBy (read: Reader) (project: string) (cfg: Config) (p: Provider) : Result<Stamp, string> =
    let store = storeDir project cfg
    let wipeable =
        not (Directory.Exists store)
        || underStateMaps store
        || File.Exists(stampPath store)
        || (Directory.EnumerateFileSystemEntries store |> Seq.isEmpty)
    if not wipeable then
        Error $"{store.Replace('\\', '/')} is not empty and holds no map; build refuses to wipe it (set code_intel.map.path to an empty folder)"
    else
        try
            if Directory.Exists store then
                if underStateMaps store then Registry.deleteUserStateTree store else PathSafety.SafeDir.Delete(store, true)
            // the folder exists before the provider starts (it is created by this marker, through the guarded writer)
            writeStoreFile store (Path.Combine(store, "map-store.txt")) "map store of reins (spec 014 E1); `reins map build` rewrites it\n"
            let head = headBy read |> Option.defaultValue "unknown"
            let dirty = dirtyBy read
            match p.Run [ "cli"; "--quiet"; "index_repository"; "--repo-path"; project ] 600_000 with
            | Some 0, _ ->
                match p.Run [ "cli"; "--quiet"; "list_projects"; "--format"; "json" ] 60_000 with
                | Some 0, out ->
                    match projectNamesOf out with
                    | [] -> Error "the project was indexed but list_projects names no project"
                    | name :: _ ->
                        let stamp =
                            { Commit = head
                              ProviderVersion = cfg.Version
                              BuiltAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                              ProjectName = name
                              Dirty = dirty }
                        writeStamp store stamp
                        Ok stamp
                | code, _ -> Error $"list_projects failed (exit {exitText code})"
            | code, _ -> Error $"index_repository failed (exit {exitText code})"
        with ex -> Error ex.Message

let build (project: string) (cfg: Config) (p: Provider) : Result<Stamp, string> = buildBy (git project) project cfg p

type Freshness =
    | NoProvider of string
    | NotBuilt
    | Built of Stamp * head: string option * stale: bool

let private statusBy (read: Reader) (project: string) (cfg: Config) : Freshness =
    match resolveProvider project cfg with
    | Error why -> NoProvider why
    | Ok _ ->
        match readStamp (storeDir project cfg) with
        | None -> NotBuilt
        | Some s ->
            let head = headBy read
            Built(s, head, (head <> Some s.Commit || s.ProviderVersion <> cfg.Version))

/// Why a part can have no map; None when it can. A map is stamped with a commit, so a folder without git has none.
let private noMapOf (p: Part) : string option =
    match p.Repo with
    | Some r when not (Repos.isGitRepository p.Folder) -> Some $"repo '{r.Id}' ({r.Path}) is not a git repository, so it has no map"
    | Some _ -> None
    | None -> if (headBy (readerOf p)).IsNone then Some "the workspace folder has no git, so its own files have no map" else None

let private partStatus (project: string) (cfg: Config) (p: Part) : Freshness =
    match noMapOf p with
    | Some why -> NoProvider why
    | None -> statusBy (readerOf p) p.Folder (configOf project cfg p)

/// The map of these parts taken together: as good as the worst of them.
let private together (states: Freshness list) : Freshness =
    match states |> List.tryFind (function NoProvider _ -> true | _ -> false), states |> List.tryFind (function NotBuilt -> true | _ -> false) with
    | Some s, _
    | None, Some s -> s
    | None, None -> states |> List.tryFind (function Built(_, _, stale) -> stale | _ -> false) |> Option.orElse (List.tryHead states) |> Option.defaultValue NotBuilt

/// The state of the map; with a repo table, of the maps of the parts that hold `files` (no file: of every listed repo).
let statusFor (project: string) (cfg: Config) (files: string list) : Freshness =
    match partsOf project with
    | [] -> statusBy (git project) project cfg
    | parts ->
        match files |> List.choose (partOf project parts) |> List.distinct with
        | [] -> parts |> List.filter (fun p -> p.Repo.IsSome)
        | held -> held
        |> List.map (partStatus project cfg)
        |> together

let status (project: string) (cfg: Config) : Freshness = statusFor project cfg []

let private shown (path: string) = path.Replace('\\', '/')

let private staleText = "`reins map build` or rebuild: on_head_change"

/// `map status` with a repo table: one line per part.
let private partLines (project: string) (cfg: Config) (parts: Part list) : string list =
    [ $"map provider: {providerName} {cfg.Version}; one map per repo"
      for p in parts do
          let where = match p.Repo with Some r -> $"{r.Id} ({r.Path}/)" | None -> partName p
          let store = shown (storeDir p.Folder (configOf project cfg p))
          match partStatus project cfg p with
          | NoProvider why -> $"map of {where}: none ({why}); its files are found by the labelled word search"
          | NotBuilt -> $"map of {where}: not built (run `reins map build`)"
          | Built(s, head, stale) ->
              let dirty = if s.Dirty then " (working tree had uncommitted changes)" else ""
              let head = defaultArg head "unknown"
              (if stale then $"map of {where}: stale, built at {s.Commit}{dirty}, HEAD is {head} ({staleText}); store {store}"
               else $"map of {where}: fresh, built at {s.Commit}{dirty}; store {store}") ]

/// The lines `map status` prints.
let statusLines (project: string) (cfg: Config) : string list =
    let parts = partsOf project
    match (if parts.IsEmpty then None else Some(resolveProvider project cfg)) with
    | Some(Ok _) -> partLines project cfg parts
    | known ->
    match (match known with Some(Error why) -> NoProvider why | _ -> statusBy (git project) project cfg) with
    | NoProvider why ->
        [ $"map: no provider ({why}); implement cards get the labelled fallback slice (provider: fallback)"
          "install: see `reins tools check` (codebase-memory-mcp: download the pinned release, check its checksum; never its install verb)" ]
    | NotBuilt ->
        [ $"map provider: {providerName} {cfg.Version}"
          $"map store: {shown (storeDir project cfg)}"
          "map: not built (run `reins map build`)" ]
    | Built(s, head, stale) ->
        let dirtyNote = if s.Dirty then " (working tree had uncommitted changes)" else ""
        let headText = defaultArg head "unknown"
        [ $"map provider: {providerName} {s.ProviderVersion} (pinned {cfg.Version})"
          $"map store: {shown (storeDir project cfg)}"
          $"map commit: {s.Commit}{dirtyNote}"
          $"head commit: {headText}"
          (if stale then "stale: the map was built at another commit; `reins map build` or rebuild: on_head_change" else "fresh: map commit equals HEAD") ]

/// `reins map build|status [--target DIR]` (the caller resolves the project). Exit 0 with no provider.
let runCli (project: string) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let cfg, problems = readConfigChecked project
    for pr in problems do err.WriteLine $"WARN {pr}"
    match args with
    | [ "status" ] ->
        for l in statusLines project cfg do out.WriteLine l
        0
    | [ "build" ] ->
        match resolveProvider project cfg with
        | Error why ->
            out.WriteLine $"map: nothing built: {why}"
            0
        | Ok _ when not (partsOf project).IsEmpty ->
            [ for part in partsOf project do
                  let own = configOf project cfg part
                  match noMapOf part, resolveProvider part.Folder own with
                  // only the workspace itself may go without one
                  | Some why, _ when part.Repo.IsNone -> out.WriteLine $"map of {partName part}: not built: {why}"
                  | Some why, _
                  | None, Error why ->
                      err.WriteLine $"ERROR map build: {partName part}: {why}"
                      1
                  | None, Ok p ->
                      match buildBy (readerOf part) part.Folder own p with
                      | Ok s -> out.WriteLine $"map of {partName part}: built at {s.Commit} with {providerName} {s.ProviderVersion}; store {shown (storeDir part.Folder own)}"
                      | Error e ->
                          err.WriteLine $"ERROR map build: {partName part}: {e}"
                          1 ]
            |> List.fold max 0
        | Ok p ->
            match build project cfg p with
            | Ok s ->
                out.WriteLine $"map: built at {s.Commit} with {providerName} {s.ProviderVersion}; store {shown (storeDir project cfg)}"
                0
            | Error e ->
                err.WriteLine $"ERROR map build: {e}"
                1
    | _ ->
        err.WriteLine "usage: reins map build | status [--target DIR]"
        2

// ---------------------------------------------------------------------------
// Slice: data, queries, rendering (cut by ranking to a token budget)
// ---------------------------------------------------------------------------

type Sym = { Name: string; Kind: string; File: string; Line: string }
type Edge = { From: Sym; ToName: string; ToFile: string; EdgeType: string }

type SliceData =
    { Seeds: Sym list
      /// Seed files with the number of symbols they define, most first.
      Files: (string * int) list
      Callers: Edge list
      Dependents: (string * int) list
      Missing: string list
      /// Spec 021: a header and its lines for each repo the card's repo depends on. Empty without a repo table.
      Related: (string * string list) list }

let sym (name: string) (kind: string) (file: string) (line: string) : Sym = { Name = name; Kind = kind; File = file; Line = line }
let edge (fromSym: Sym) (toName: string) (toFile: string) (edgeType: string) : Edge = { From = fromSym; ToName = toName; ToFile = toFile; EdgeType = edgeType }

let private tokens (s: string) = Budget.estTokens (Encoding.UTF8.GetByteCount s)

let private lit (s: string) = "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'"

/// Files the queries may name: plain project-relative paths without a quote, newline or backslash.
let private queryable (f: string) = f <> "" && not (f.Contains "'" || f.Contains "\\" || f.Contains "\n" || f.Contains "\r" || f.Contains "\"")

let private fileFilter (var: string) (files: string list) =
    "(" + String.Join(" OR ", files |> List.map (fun f -> $"{var}.file_path = {lit f}")) + ")"

let private cleanKind (s: string) = Regex.Replace(s, @"[\[\]""' ]", "")

let private cypher (p: Provider) (projectName: string) (q: string) : Result<Map<string, string> list, string> =
    match p.Run [ "cli"; "--quiet"; "query_graph"; "--project"; projectName; "--query"; q; "--format"; "json" ] 60_000 with
    | Some 0, out -> parseRows out
    | code, _ -> Error $"query_graph failed (exit {exitText code})"

let private symbolsIn (p: Provider) (name: string) (files: string list) : Result<Sym list, string> =
    let filterN = fileFilter "n" files
    let q =
        $"MATCH (n:Function|Method|Class|Interface|Type|Struct|Enum|Module) WHERE {filterN} RETURN n.name AS name, labels(n) AS kind, n.file_path AS file, n.start_line AS line LIMIT 600"
    cypher p name q
    |> Result.map (fun rows ->
        rows
        |> List.map (fun r -> { Name = cell r [ "name"; "n.name" ]; Kind = cleanKind (cell r [ "kind"; "labels(n)" ]); File = cell r [ "file"; "n.file_path" ]; Line = cell r [ "line"; "n.start_line" ] })
        |> List.filter (fun s -> s.Name <> "" && s.File <> ""))

let private edgesInto (p: Provider) (name: string) (files: string list) (edge: string) : Result<Edge list, string> =
    let filterB = fileFilter "b" files
    let q =
        $"MATCH (a)-[r:{edge}]->(b) WHERE {filterB} RETURN a.name AS caller, a.file_path AS caller_file, a.start_line AS caller_line, b.name AS target, b.file_path AS target_file LIMIT 400"
    cypher p name q
    |> Result.map (fun rows ->
        rows
        |> List.map (fun r ->
            { From = { Name = cell r [ "caller"; "a.name" ]; Kind = ""; File = cell r [ "caller_file"; "a.file_path" ]; Line = cell r [ "caller_line"; "a.start_line" ] }
              ToName = cell r [ "target"; "b.name" ]
              ToFile = cell r [ "target_file"; "b.file_path" ]
              EdgeType = edge })
        |> List.filter (fun e -> e.From.Name <> "" && e.ToName <> ""))

/// Pure: the slice data from the symbols of the seed files, the edges into those files and the named symbols.
let assemble (seedFiles: string list) (named: string list) (symbols: Sym list) (edges: Edge list) : SliceData =
    let inSeedFile (f: string) = List.contains f seedFiles
    let namedSet = Set.ofList named
    let seeds =
        if named.IsEmpty then symbols |> List.truncate 40
        else symbols |> List.filter (fun s -> namedSet.Contains s.Name)
    let missing = named |> List.filter (fun n -> not (symbols |> List.exists (fun s -> s.Name = n)))
    let isSeed (name: string) (file: string) = seeds |> List.exists (fun s -> s.Name = name && s.File = file)
    // A caller that is itself defined in the seed file at the same line as the target is a self edge; edges are distinct.
    let direct =
        edges
        |> List.filter (fun e -> isSeed e.ToName e.ToFile && not (e.From.Name = e.ToName && e.From.File = e.ToFile))
        // the same caller reached by CALLS and by USAGE is one line: [CALLS+USAGE]
        |> List.groupBy (fun e -> e.From, e.ToName, e.ToFile)
        |> List.map (fun ((f, n, tf), es) -> { From = f; ToName = n; ToFile = tf; EdgeType = String.Join("+", es |> List.map (fun e -> e.EdgeType) |> List.distinct |> List.sort) })
        |> List.sortBy (fun e -> (if inSeedFile e.From.File then 1 else 0), e.From.File, e.From.Name, e.ToName, e.EdgeType)
    let dependents =
        edges
        |> List.filter (fun e -> not (inSeedFile e.From.File) && e.From.File <> "")
        |> List.countBy (fun e -> e.From.File)
        |> List.sortBy (fun (f, n) -> -n, f)
    { Seeds = seeds
      Files = seedFiles |> List.map (fun f -> f, symbols |> List.filter (fun s -> s.File = f) |> List.length) |> List.sortBy (fun (f, n) -> -n, f)
      Callers = direct
      Dependents = dependents
      Missing = missing
      Related = [] }

type Meta =
    { MapProvider: string
      ProviderVersion: string
      MapCommit: string
      HeadCommit: string
      Stale: bool
      Languages: string list
      Budget: int
      /// Lines under "Caveats".
      Caveats: string list }

type Rendered = { Text: string; Tokens: int; Truncated: bool }

let private frontMatter (m: Meta) (truncated: bool) =
    let langs = "[" + String.Join(", ", m.Languages) + "]"
    String.Join(
        "\n",
        [ "---"
          $"map_provider: {m.MapProvider}"
          $"map_provider_version: {m.ProviderVersion}"
          $"map_commit: {m.MapCommit}"
          $"head_commit: {m.HeadCommit}"
          $"stale: {boolText m.Stale}"
          "approximate: true"
          $"languages: {langs}"
          $"budget_tokens: {m.Budget}"
          $"truncated: {boolText truncated}"
          "---" ]
    )

let private symLine (s: Sym) =
    let at = if s.Line = "" then s.File else $"{s.File}:{s.Line}"
    let kind = if s.Kind = "" then "" else $" ({s.Kind})"
    $"- {at} `{s.Name}`{kind}"

let private edgeLine (e: Edge) =
    let at = if e.From.Line = "" then e.From.File else $"{e.From.File}:{e.From.Line}"
    // the provider names a file-level reference (a module's top level, a using or open) by the file itself
    let baseName = e.From.File.Substring(e.From.File.LastIndexOf('/') + 1)
    let who = if e.From.Name = e.From.File || e.From.Name = baseName then "(module level)" else e.From.Name
    $"- {who} ({at}) -> {e.ToName} [{e.EdgeType}]"

/// Render in rank order: seeds, files, direct callers, dependents, caveats. Items are added while the whole file stays
/// within `m.Budget` tokens; the cut sections end with a "(n more not listed)" line and `truncated` is true. The front
/// matter, the title and the caveats are never cut (they say what the slice is).
let render (title: string) (m: Meta) (d: SliceData) : Rendered =
    let caveatBlock = "## Caveats\n" + String.Join("\n", m.Caveats |> List.map (fun c -> "- " + c)) + "\n"
    let fixedHead = frontMatter m true + "\n# Map slice: " + title + "\n"
    let mutable used = tokens fixedHead + tokens caveatBlock
    let mutable truncated = false
    let section (header: string) (items: string list) (emptyLine: string) =
        let head = $"## {header}\n"
        // each section keeps room for its own "(n more not listed)" line
        used <- used + tokens head + (if items.IsEmpty then 0 else 14)
        let kept = ResizeArray<string>()
        let mutable stop = false
        for it in items do
            let t = tokens (it + "\n") + (if stop then 0 else 0)
            if not stop && used + t <= m.Budget then
                kept.Add it
                used <- used + t
            else stop <- true
        let dropped = items.Length - kept.Count
        if dropped > 0 then truncated <- true
        let body =
            if items.IsEmpty then emptyLine + "\n"
            else String.Join("\n", kept) + (if kept.Count > 0 then "\n" else "") + (if dropped > 0 then $"({dropped} more not listed: slice budget)\n" else "")
        head + body
    let seeds = section "Seeds" (d.Seeds |> List.map symLine) "- (no symbol found for the declared files)"
    let files = section "Files (ranked)" (d.Files |> List.map (fun (f, n) -> $"- {f} — {n} symbol(s)")) "- (none)"
    let callers = section "Callers (direct, CALLS+USAGE)" (d.Callers |> List.map edgeLine) "- (none found)"
    let deps = section "Dependents (files that reference the seed files)" (d.Dependents |> List.map (fun (f, n) -> $"- {f} — {n} reference(s)")) "- (none found)"
    let related = d.Related |> List.map (fun (header, items) -> section header items "- (it defines no name that the task or the declared files use)")
    let body = String.Join("\n", [ seeds; files; callers; deps ] @ related @ [ caveatBlock ])
    let text = frontMatter m truncated + "\n# Map slice: " + title + "\n" + body
    { Text = text; Tokens = tokens text; Truncated = truncated }

// ---------------------------------------------------------------------------
// Fallback slice (provider: fallback): word matches in the project's text files, files only
// ---------------------------------------------------------------------------

let private codeExtensions =
    set [ ".fs"; ".fsx"; ".fsi"; ".cs"; ".vb"; ".ts"; ".tsx"; ".js"; ".jsx"; ".mjs"; ".py"; ".go"; ".rs"; ".java"; ".kt"; ".rb"; ".php"; ".c"; ".h"; ".cpp"; ".hpp"; ".cc"; ".swift"; ".scala"; ".ps1"; ".sh"; ".md"; ".yml"; ".yaml"; ".json" ]

let private skipDirs = set [ ".git"; "node_modules"; "bin"; "obj"; ".venv"; "dist"; "build"; "target"; "_code_agent" ]

/// Files below `project` by a bounded walk; a folder `leaveOut` names (relative, `/`) is not entered.
let private walked (project: string) (leaveOut: string -> bool) : string list =
    let acc = ResizeArray<string>()
    let rel (p: string) = (Path.GetRelativePath(project, p)).Replace('\\', '/')
    let rec walk (dir: string) (depth: int) =
        if depth < 12 && acc.Count < 20000 then
            for f in Directory.GetFiles dir |> Array.sort do acc.Add(rel f)
            for d in Directory.GetDirectories dir |> Array.sort do
                if not (skipDirs.Contains(Path.GetFileName d)) && not (leaveOut (rel d)) then walk d (depth + 1)
    (try walk project 0 with _ -> ())
    acc |> Seq.toList

/// Tracked files (git), else a bounded walk. `/` separators, project-relative.
let private rootFiles (project: string) (leaveOut: string -> bool) : string list =
    match git project [ "ls-files"; "-z" ] with
    | Some s when s <> "" -> s.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList |> List.map (fun f -> f.Replace('\\', '/')) |> List.filter (leaveOut >> not)
    | _ -> walked project leaveOut

/// The files of one part, relative to the workspace. In a repo also the new ones it does not ignore: nothing commits there
/// before the review, so a file the last card made is not tracked yet.
let private partFiles (parts: Part list) (p: Part) : Result<string list, string> =
    match p.Repo with
    | None -> rootFiles p.Folder (fun f -> reposOf parts |> List.exists (fun r -> f = r.Path || f.StartsWith(r.Path + "/", StringComparison.Ordinal))) |> List.sort |> Ok
    | Some r ->
        if not (Repos.isGitRepository p.Folder) then Error $"repo '{r.Id}' ({r.Path}) is not a git repository"
        else
            Repos.runGit p.Folder [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ] 30_000
            |> Result.mapError (fun e -> $"repo '{r.Id}' ({r.Path}) could not be read: {e}")
            |> Result.map (fun text ->
                text.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries)
                // `folder/`: a repository inside the repo
                |> Array.filter (fun f -> not (f.EndsWith '/'))
                |> Array.distinct
                |> Array.map (fun f -> p.Prefix + f)
                |> Array.sort
                |> Array.toList)

/// Tracked files (git), else a bounded walk. Sorted, `/` separators, project-relative. With a repo table the files of every
/// listed repo, by its own ignore rules, and those of the workspace itself; and why a repo is missing from them.
let projectFilesWithNotes (project: string) : string list * string list =
    match partsOf project with
    | [] -> rootFiles project (fun _ -> false) |> List.sort, []
    | parts ->
        let read = parts |> List.map (partFiles parts)
        read |> List.collect (function Ok fs -> fs | Error _ -> []) |> List.sort, read |> List.choose (function Error e -> Some e | Ok _ -> None)

let projectFiles (project: string) : string list = fst (projectFilesWithNotes project)

let private isCode (f: string) = codeExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())

/// Code a map can have symbols of: not notes and settings.
let private isProgram (f: string) = isCode f && not (List.contains (Path.GetExtension(f).ToLowerInvariant()) [ ".md"; ".yml"; ".yaml"; ".json" ])

/// Files of one part (relative to the workspace) that are new or changed since `commit`, committed or not: what a map built
/// at that commit says about them may be wrong. Error when git cannot tell.
let private changedSince (project: string) (parts: Part list) (p: Part) (commit: string) : Result<Set<string>, string> =
    // the workspace can be a folder of a larger repository
    let env = if p.Repo.IsNone && Repos.gitFolder p.Folder = Repos.NoGit then [ "GIT_CEILING_DIRECTORIES", "" ] else []
    let git args = Repos.runGitWith env p.Folder args 30_000
    let names (text: string) = text.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList
    let read =
        git [ "rev-parse"; "--show-prefix" ]
        |> Result.bind (fun above ->
            let above = above.TrimEnd('\r', '\n')
            git [ "status"; "--porcelain=v1"; "-z"; "--untracked-files=all"; "--no-renames"; "--ignore-submodules=dirty"; "--"; "." ]
            |> Result.bind (fun status ->
                git [ "diff"; "--name-only"; "-z"; "--no-renames"; "--no-ext-diff"; "--ignore-submodules=none"; commit; "HEAD"; "--"; "." ]
                |> Result.map (fun diff ->
                    [ for f in names diff @ (names status |> List.filter (fun e -> e.Length > 3) |> List.map (fun e -> e.Substring 3)) do
                          if f.StartsWith(above, StringComparison.Ordinal) then
                              let f = p.Prefix + f.Substring above.Length
                              if partOf project parts f = Some p then f ]
                    |> Set.ofList)))
    read |> Result.mapError (fun e -> $"which files of {partName p} changed since the map was built is not known: {e}")

/// What a map says about one file of the workspace.
type AfterMap =
    /// The file is as it was at the commit of the map, or no map covers it.
    | AsMapped
    | ChangedSince of mapCommit: string
    | ChangeUnknown of string

/// The files that are not what the maps of the repos describe. Read once, when first asked for.
type ChangedFiles =
    { Of: string -> AfterMap
      /// Those a map can have symbols of, and why some may be missing.
      All: Lazy<string list * string list> }

/// With a repo table: nothing commits in a repo before the review, so its map does not know what the session wrote. None
/// without a table, where a map is as old as HEAD says.
let changedAfterMap (project: string) (cfg: Config) : ChangedFiles option =
    match partsOf project with
    | [] -> None
    | parts ->
        let read =
            [ for p in parts ->
                  p,
                  lazy
                      (match noMapOf p with
                       | Some _ -> None
                       | None -> readStamp (storeDir p.Folder (configOf project cfg p)) |> Option.map (fun s -> s.Commit, changedSince project parts p s.Commit)) ]
        Some
            { Of =
                fun file ->
                    match partOf project parts file |> Option.bind (fun p -> read |> List.tryFind (fun (x, _) -> x = p)) |> Option.bind (fun (_, l) -> l.Force()) with
                    | None -> AsMapped
                    | Some(commit, Ok files) -> if files.Contains(String.Join('/', file.Replace('\\', '/').Split('/') |> Array.filter (fun x -> x <> "" && x <> "."))) then ChangedSince commit else AsMapped
                    | Some(_, Error why) -> ChangeUnknown why
              All =
                lazy
                    (let known = read |> List.choose (fun (_, l) -> l.Force()) |> List.map snd
                     known |> List.collect (function Ok files -> files |> Set.toList |> List.filter isProgram | Error _ -> []), known |> List.choose (function Error e -> Some e | Ok _ -> None)) }

/// At most `cap` items in all: every group gets an equal share, and what a small one leaves goes to the others.
let shareCap (cap: int) (groups: 'a list list) : 'a list list =
    let taken = Array.create groups.Length 0
    let mutable left = cap
    let mutable waiting = groups.Length
    for (i, size) in groups |> List.mapi (fun i g -> i, g.Length) |> List.sortBy snd do
        taken[i] <- min size (left / waiting)
        left <- left - taken[i]
        waiting <- waiting - 1
    groups |> List.mapi (fun i g -> List.truncate taken[i] g)

/// How many files a word search reads.
let maxSearched = 4000

/// The files a word search reads: at most `maxSearched` of those `keep` takes. With a repo table the limit is shared, so
/// no repo is left out whole; what was not read is in the notes. `only`: these parts (None: all).
let private searched (project: string) (only: Part list option) (keep: string -> bool) : string list * string list =
    match partsOf project with
    | [] -> projectFiles project |> List.filter keep |> List.truncate maxSearched, []
    | parts ->
        let parts' = defaultArg only parts
        let read = parts' |> List.map (fun p -> p, partFiles parts p |> Result.map (List.filter keep))
        let files = read |> List.map (fun (_, r) -> match r with Ok fs -> fs | Error _ -> [])
        let kept = shareCap maxSearched files
        List.concat kept,
        [ yield! read |> List.choose (fun (_, r) -> match r with Error e -> Some e | Ok _ -> None)
          for ((p, _), all, some) in List.zip3 read files kept do
              if some.Length < all.Length then yield $"only {some.Length} of the {all.Length} files of {partName p} were searched" ]

/// True when a file of the workspace (or of a listed repo) satisfies `test`; at most `maxSearched` are tried.
/// Also what of the search was left out.
let existsInFiles (project: string) (test: string -> bool) : bool * string list =
    let files, notes = searched project None (fun _ -> true)
    List.exists test files, notes

let private definitionName =
    Regex(@"\b(?:let(?:\s+(?:rec|private|inline|internal|mutable))*|type|member|def|function|class|interface|struct|enum|fn|func|trait)\s+([A-Za-z_][A-Za-z0-9_]{3,})", RegexOptions.Compiled)

/// Words to look for: the named symbols, else the names the declared files define (first 8, distinct).
let fallbackWords (project: string) (declared: string list) (named: string list) : string list =
    if not named.IsEmpty then named |> List.distinct |> List.truncate 8
    else
        declared
        |> List.collect (fun f ->
            try
                let p = Path.Combine(project, f)
                if File.Exists p && FileInfo(p).Length < 400_000L then
                    definitionName.Matches(File.ReadAllText p) |> Seq.map (fun m -> m.Groups[1].Value) |> Seq.toList
                else []
            with _ -> [])
        |> List.distinct
        |> List.truncate 8

/// `among`: the files that count.
let private wordMatchesAmong (among: string -> bool) (project: string) (only: Part list option) (declared: string list) (words: string list) : (string * int) list * string list =
    if words.IsEmpty then [], []
    else
        let rx = Regex(@"\b(?:" + String.Join("|", words |> List.map Regex.Escape) + @")\b", RegexOptions.Compiled)
        let files, notes = searched project only (fun f -> isCode f && among f && not (List.contains f declared))
        files
        |> List.choose (fun f ->
            try
                let p = Path.Combine(project, f)
                if File.Exists p && FileInfo(p).Length < 300_000L then
                    let n = rx.Matches(File.ReadAllText p).Count
                    if n > 0 then Some(f, n) else None
                else None
            with _ -> None)
        |> List.sortBy (fun (f, n) -> -n, f)
        |> List.truncate 60,
        notes

let private wordMatchesIn = wordMatchesAmong (fun _ -> true)

/// Files (not the declared ones) that mention one of the words, most mentions first. Bounded: 4000 files of 300 KB.
let wordMatches (project: string) (declared: string list) (words: string list) : (string * int) list =
    fst (wordMatchesIn project None declared words)

/// Pure: fallback slice data. No callers are known without a map.
let assembleFallback (declared: string list) (words: string list) (matches: (string * int) list) : SliceData =
    { Seeds = words |> List.map (fun w -> { Name = w; Kind = "word"; File = String.Join(", ", declared |> List.truncate 3); Line = "" })
      Files = declared |> List.map (fun f -> f, 0)
      Callers = []
      Dependents = matches
      Missing = []
      Related = [] }

// ---------------------------------------------------------------------------
// The slice for a card
// ---------------------------------------------------------------------------

type SliceInfo =
    { Text: string
      Tokens: int
      Provider: string
      Stale: bool
      Truncated: bool
      MapCommit: string
      HeadCommit: string
      Rebuilt: bool
      /// Why the fallback was used (None when the map was).
      FallbackReason: string option }

let private extensionLanguage =
    [ ".fs", "fsharp"; ".fsx", "fsharp"; ".fsi", "fsharp"; ".cs", "csharp"; ".vb", "vb"; ".ts", "typescript"; ".tsx", "typescript"
      ".js", "javascript"; ".jsx", "javascript"; ".mjs", "javascript"; ".py", "python"; ".go", "go"; ".rs", "rust"; ".java", "java"
      ".kt", "kotlin"; ".rb", "ruby"; ".php", "php"; ".c", "c"; ".h", "c"; ".cpp", "cpp"; ".cc", "cpp"; ".hpp", "cpp"; ".swift", "swift"; ".scala", "scala" ]
    |> Map.ofList

/// Language ids of the given files, distinct, in order of first appearance.
let private filesLanguages (files: string list) : string list =
    files |> List.choose (fun f -> Map.tryFind (Path.GetExtension(f).ToLowerInvariant()) extensionLanguage) |> List.distinct

let private mapCaveats (stale: bool) (dirty: bool) =
    [ "approximate: names are resolved by name, not by type; calls through an interface, same-named locals and record fields named like a type can be wrong or missing"
      "confirm callers with a live `query` or `structural` lookup before changing a public signature or deleting a symbol (FR-061); the slice is orientation, not evidence"
      yield! (if stale then [ "STALE: the map was built at another commit than HEAD; treat names and lines as hints" ] else [])
      yield! (if dirty then [ "the map was built from a working tree with uncommitted changes" ] else []) ]

let private fallbackCaveats (reason: string) =
    [ $"no map: {reason}"
      "word matches only (file list, no callers, no line numbers); names that are common words give false hits"
      "confirm callers with a live `query` or `structural` lookup before changing a public signature or deleting a symbol (FR-061)"
      "degraded mode: cite the search you ran as evidence" ]

let private metaOf (cfg: Config) provider version mapCommit head stale budget caveats =
    { MapProvider = provider
      ProviderVersion = version
      MapCommit = mapCommit
      HeadCommit = head
      Stale = stale
      Languages = cfg.Languages
      Budget = budget
      Caveats = caveats }

let private fallbackSlice (project: string) (cfg: Config) (title: string) (declared: string list) (named: string list) (budget: int) (reason: string) (head: string) : SliceInfo =
    let words = fallbackWords project declared named
    let data = assembleFallback declared words (wordMatches project declared words)
    let m = { metaOf cfg "fallback" "rg-words" "none" head true budget (fallbackCaveats reason) with Languages = (if cfg.Languages.IsEmpty then filesLanguages declared else cfg.Languages) }
    // `stale` has no meaning without a map; the label is "fallback", so the flag says false.
    let r = render title { m with Stale = false } data
    { Text = r.Text; Tokens = r.Tokens; Provider = "fallback"; Stale = false; Truncated = r.Truncated; MapCommit = "none"; HeadCommit = head; Rebuilt = false; FallbackReason = Some reason }

/// The map to cut from, now: rebuilt when it is stale and the manifest says so. Also whether it is fresh and was rebuilt.
let private mapNow (read: Reader) (project: string) (cfg: Config) (p: Provider) (head: string) : Result<Stamp * bool * bool, string> =
    let fresh (s: Stamp) = head <> "unknown" && s.Commit = head && s.ProviderVersion = cfg.Version
    match readStamp (storeDir project cfg) with
    | Some s when fresh s -> Ok(s, true, false)
    | _ when cfg.Rebuild = "on_head_change" ->
        match buildBy read project cfg p with
        | Ok s -> Ok(s, fresh s, true)
        | Error e -> Error $"rebuild failed: {e}"
    | Some s -> Ok(s, false, false) // manual: labelled stale
    | None -> Error "no map built (run `reins map build`)"

/// Symbols of these files and the edges into them, from one map.
let private seedsAndEdges (p: Provider) (cfg: Config) (name: string) (files: string list) : Result<Sym list * Edge list, string> =
    match symbolsIn p name files with
    | Error e -> Error e
    | Ok symbols ->
        let edgeResults = cfg.Edges |> List.map (edgesInto p name files)
        match edgeResults |> List.tryPick (function Error e -> Some e | _ -> None) with
        | Some e -> Error e
        | None -> Ok(symbols, edgeResults |> List.collect (function Ok es -> es | _ -> []))

let private identifiers (named: string list) = named |> List.filter (fun n -> Regex.IsMatch(n, @"^[A-Za-z_][A-Za-z0-9_.']*$"))

/// Names the task says and names the declared files use: what the code of another repo is looked up by. At most 150.
let private usedNames (project: string) (declared: string list) (named: string list) : string list =
    let inFiles =
        declared
        |> List.collect (fun f ->
            try
                let p = Path.Combine(project, f)
                if File.Exists p && FileInfo(p).Length < 400_000L then
                    Regex.Matches(File.ReadAllText p, @"[A-Za-z_][A-Za-z0-9_]{3,}") |> Seq.map (fun m -> m.Value) |> Seq.toList
                else []
            with _ -> [])
    (named @ inFiles) |> List.filter (fun n -> Regex.IsMatch(n, @"^[A-Za-z_][A-Za-z0-9_]*$")) |> List.distinct |> List.truncate 150

/// The slice of a card in a workspace with a repo table: the parts that hold the declared files first, then what they use
/// of the repos those depend on. Other repos are left out. Only the maps of these repos are read or rebuilt.
let private partSlice (project: string) (cfg: Config) (parts: Part list) (title: string) (declared: string list) (named: string list) (budget: int) : SliceInfo option =
    let home = declared |> List.choose (partOf project parts) |> List.distinct
    let repos = reposOf parts
    let homeIds = home |> List.choose (fun p -> p.Repo) |> List.map (fun r -> r.Id)
    let dependencies = Repos.withDependencies repos homeIds |> List.except homeIds |> List.map (fun id -> parts |> List.find (fun p -> p.Repo |> Option.exists (fun r -> r.Id = id)))
    let headOf (p: Part) = headBy (readerOf p) |> Option.defaultValue "unknown"
    let mapped (p: Part) =
        match noMapOf p with
        | Some why -> Error why
        | None ->
            let own = configOf project cfg p
            resolveProvider p.Folder own
            |> Result.bind (fun provider ->
                let head = headOf p
                mapNow (readerOf p) p.Folder own provider head
                |> Result.mapError (fun e -> $"{partName p}: {e}")
                |> Result.map (fun (stamp, fresh, rebuilt) -> provider, stamp, head, fresh, rebuilt))
    let short (commit: string) = commit.Substring(0, min 7 commit.Length)
    // a row of the workspace's own map that lies in a listed repo belongs to the map of that repo
    let toWorkspace (p: Part) (file: string) =
        let file = p.Prefix + file.Replace('\\', '/')
        if partOf project parts file = Some p then Some file else None
    let names = lazy (usedNames project declared named)
    let definitionsOf (f: string) =
        try
            let full = Path.Combine(project, f)
            if File.Exists full && FileInfo(full).Length < 300_000L then
                definitionName.Matches(File.ReadAllText full) |> Seq.map (fun m -> m.Groups[1].Value) |> Seq.distinct |> Seq.toList
            else []
        with _ -> []
    let related (p: Part) =
        let repo = p.Repo.Value
        let byName (syms: Sym list) =
            let order = names.Value |> List.mapi (fun i n -> n, i) |> Map.ofList
            syms |> List.filter (fun x -> order.ContainsKey x.Name) |> List.distinct |> List.sortBy (fun x -> order[x.Name], x.File, x.Line) |> List.truncate 30
        let header (what: string) = $"Used of {repo.Id} ({repo.Path}/), a repo it depends on ({what})"
        let inFiles (among: string -> bool) =
            let files, notes = searched project (Some [ p ]) (fun f -> isCode f && among f)
            let known = Set.ofList names.Value
            files |> List.collect (fun f -> definitionsOf f |> List.filter known.Contains |> List.map (fun n -> sym n "" f "")), notes
        let search (why: string) =
            let found, notes = inFiles (fun _ -> true)
            header (String.Join("; ", $"word search, no map: {why}" :: notes)), byName found |> List.map symLine
        match mapped p with
        | Error why -> search why
        | Ok(provider, stamp, _, fresh, _) ->
            if names.Value.IsEmpty then header $"map commit {short stamp.Commit}", []
            else
                let cond = String.Join(" OR ", names.Value |> List.map (fun n -> $"n.name = {lit n}"))
                let q = $"MATCH (n:Function|Method|Class|Interface|Type|Struct|Enum|Module) WHERE {cond} RETURN n.name AS name, labels(n) AS kind, n.file_path AS file, n.start_line AS line LIMIT 200"
                match cypher provider stamp.ProjectName q with
                | Error why -> search why
                | Ok rows ->
                    let syms = rows |> List.choose (fun r -> toWorkspace p (cell r [ "file"; "n.file_path" ]) |> Option.map (sym (cell r [ "name"; "n.name" ]) (cleanKind (cell r [ "kind"; "labels(n)" ]))) |> Option.map (fun make -> make (cell r [ "line"; "n.start_line" ])))
                    let label = if fresh then "" else ", STALE"
                    // what the session wrote there and nobody committed is not in the map
                    match changedSince project parts p stamp.Commit |> Result.map (Set.filter isProgram) with
                    | Ok changed when changed.IsEmpty -> header $"map commit {short stamp.Commit}{label}", byName syms |> List.map symLine
                    | Ok changed ->
                        let found, notes = inFiles changed.Contains
                        header (String.Join("; ", $"map commit {short stamp.Commit}{label}" :: $"{changed.Count} file(s) changed since then, searched by word" :: notes)),
                        byName ((syms |> List.filter (fun x -> not (changed.Contains x.File))) @ found) |> List.map symLine
                    | Error why -> header $"map commit {short stamp.Commit}{label}; {why}", byName syms |> List.map symLine
    let heads () = String.Join(", ", (match home with [] -> parts | _ -> home) |> List.map (fun p -> match home with [ _ ] -> headOf p | _ -> $"{partName p} {short (headOf p)}"))
    let fallback (reason: string) =
        if cfg.Fallback = "none" then None
        else
            let words = fallbackWords project declared named
            let only = match home with [] -> None | _ -> Some home
            let matches, notes = wordMatchesIn project only declared words
            let data = { assembleFallback declared words matches with Related = dependencies |> List.map related }
            let head = heads ()
            let m = { metaOf cfg "fallback" "rg-words" "none" head false budget (fallbackCaveats reason @ notes) with Languages = (if cfg.Languages.IsEmpty then filesLanguages declared else cfg.Languages) }
            let r = render title m data
            Some { Text = r.Text; Tokens = r.Tokens; Provider = "fallback"; Stale = false; Truncated = r.Truncated; MapCommit = "none"; HeadCommit = head; Rebuilt = false; FallbackReason = Some reason }
    try
        let seeds = declared |> List.filter queryable
        if home.IsEmpty || seeds.IsEmpty then fallback "the task declares no file the provider can be asked about"
        else
            let one (p: Part) =
                mapped p
                |> Result.bind (fun (provider, stamp, head, fresh, rebuilt) ->
                    let own = seeds |> List.filter (fun f -> partOf project parts f = Some p) |> List.map (fun f -> f.Substring p.Prefix.Length)
                    (if own.IsEmpty then Ok([], []) else seedsAndEdges provider cfg stamp.ProjectName own)
                    |> Result.map (fun (symbols, edges) ->
                        let symbols = symbols |> List.choose (fun x -> toWorkspace p x.File |> Option.map (fun f -> { x with File = f }))
                        let edges =
                            edges
                            |> List.choose (fun e ->
                                match toWorkspace p e.From.File, toWorkspace p e.ToFile with
                                | Some from, Some target ->
                                    // a file-level reference is named by the file itself
                                    let name = if e.From.Name = e.From.File then from else e.From.Name
                                    Some { e with From = { e.From with File = from; Name = name }; ToFile = target }
                                | _ -> None)
                        p, stamp, head, fresh, rebuilt, symbols, edges))
            let read = home |> List.map one
            match read |> List.tryPick (function Error e -> Some e | Ok _ -> None) with
            | Some why -> fallback why
            | None ->
                let read = read |> List.choose Result.toOption
                let symbols = read |> List.collect (fun (_, _, _, _, _, s, _) -> s)
                let edges = read |> List.collect (fun (_, _, _, _, _, _, e) -> e)
                // What the session wrote and nobody committed: the maps do not have it, so these files are searched by word.
                let since = read |> List.map (fun (p, stamp, _, _, _, _, _) -> changedSince project parts p stamp.Commit)
                let unknown = since |> List.choose (function Error e -> Some e | Ok _ -> None)
                let changed = since |> List.choose Result.toOption |> Set.unionMany |> Set.filter isProgram
                let changedSection =
                    if changed.IsEmpty then []
                    else
                        let found, notes = wordMatchesAmong changed.Contains project (Some home) declared (fallbackWords project declared named)
                        let own =
                            [ for f in declared do
                                  if changed.Contains f then
                                      let defined = match definitionsOf f with [] -> "" | ns -> $"""; it defines {String.Join(", ", ns |> List.truncate 12)}"""
                                      $"- {f} (declared{defined})" ]
                        let rest = found |> List.map (fun (f, n) -> $"- {f} — {n} reference(s)")
                        let named' = declared @ List.map fst found |> Set.ofList
                        let other = [ for f in changed do if not (named'.Contains f) then $"- {f}" ]
                        [ String.Join("; ", "Changed since the commit of the map (word search, not in the sections above)" :: notes), own @ rest @ other ]
                let data = { assemble seeds (identifiers named) symbols edges with Related = changedSection @ (dependencies |> List.map related) }
                let stale = read |> List.exists (fun (_, _, _, fresh, _, _, _) -> not fresh)
                let dirty = read |> List.exists (fun (_, stamp, _, _, _, _, _) -> stamp.Dirty)
                let commit =
                    match read with
                    | [ (_, stamp, _, _, _, _, _) ] -> stamp.Commit
                    | _ -> String.Join(", ", read |> List.map (fun (p, stamp, _, _, _, _, _) -> $"{partName p} {short stamp.Commit}"))
                let head = heads ()
                let names = String.Join(", ", home |> List.map partName)
                let caveats = mapCaveats stale dirty @ [ $"one map per repo: callers are those inside {names}; callers in other repos are not listed" ]
                              @ (if changed.IsEmpty then [] else [ $"{changed.Count} file(s) are new or changed since the commit of the map; what the map says about them may be wrong" ])
                              @ unknown
                let version = match read with (_, stamp, _, _, _, _, _) :: _ -> stamp.ProviderVersion | [] -> cfg.Version
                let m = { metaOf cfg providerName version commit head stale budget caveats with Languages = (if cfg.Languages.IsEmpty then filesLanguages seeds else cfg.Languages) }
                let r = render title m data
                Some { Text = r.Text; Tokens = r.Tokens; Provider = providerName; Stale = stale; Truncated = r.Truncated; MapCommit = commit; HeadCommit = head; Rebuilt = read |> List.exists (fun (_, _, _, _, rebuilt, _, _) -> rebuilt); FallbackReason = None }
    with ex -> fallback $"provider error: {ex.Message}"

/// The slice for one implement card, within `budget` tokens (the caller passes the lesser of the manifest's budget and
/// the room the brief has left). Never raises and never blocks: any provider problem gives the labelled fallback.
/// A stale map is rebuilt under `rebuild: on_head_change`, else labelled stale.
let sliceFor (project: string) (title: string) (declared: string list) (named: string list) (budget: int) : SliceInfo option =
    let cfg0 = readConfig project
    let cfg = { cfg0 with SliceBudget = budget }
    match partsOf project with
    | _ :: _ as parts -> partSlice project cfg parts title declared named budget
    | [] ->
    let head = headCommit project |> Option.defaultValue "unknown"
    let fallback reason = if cfg.Fallback = "none" then None else Some(fallbackSlice project cfg title declared named budget reason head)
    try
        match resolveProvider project cfg with
        | Error why -> fallback why
        | Ok p ->
            match mapNow (git project) project cfg p head with
            | Error why -> fallback why
            | Ok(s, fresh, rebuilt) ->
                let stale = not fresh
                let seedFiles = declared |> List.filter queryable
                if seedFiles.IsEmpty then fallback "the task declares no file the provider can be asked about"
                else
                    match seedsAndEdges p cfg s.ProjectName seedFiles with
                    | Error e -> fallback e
                    | Ok(symbols, edges) ->
                        let data = assemble seedFiles (identifiers named) symbols edges
                        let m = metaOf cfg providerName s.ProviderVersion s.Commit head stale budget (mapCaveats stale s.Dirty)
                        let m = { m with Languages = (if cfg.Languages.IsEmpty then filesLanguages seedFiles else cfg.Languages) }
                        let r = render title m data
                        Some { Text = r.Text; Tokens = r.Tokens; Provider = providerName; Stale = stale; Truncated = r.Truncated; MapCommit = s.Commit; HeadCommit = head; Rebuilt = rebuilt; FallbackReason = None }
    with ex -> fallback $"provider error: {ex.Message}"

/// Backticked names in a task text (`resolvePlacedChecked`, `Steps.prepareAgent` -> the last dotted part).
let namedSymbols (task: string) : string list =
    Regex.Matches(task, "`([A-Za-z_][A-Za-z0-9_.']*)`")
    |> Seq.map (fun m -> let n = m.Groups[1].Value in n.Substring(n.LastIndexOf('.') + 1))
    |> Seq.filter (fun n -> n <> "")
    |> Seq.distinct
    |> Seq.truncate 8
    |> Seq.toList

// ---------------------------------------------------------------------------
// Possible existing code (spec 016 FR-021, T037)
// ---------------------------------------------------------------------------

/// One piece of existing code that may already do the job: where it is, what it is called, and why it matched.
type Candidate =
    { Path: string
      Symbol: string
      Kind: string
      Line: string
      Why: string }

/// What the check found. `Provider` is `codebase-memory-mcp` or `fallback` (the labelled word search); `Note` says why
/// the fallback was used or that nothing could be searched; `Found` counts every candidate before the cut to the lane's N.
type CandidateSet =
    { Provider: string
      Terms: string list
      Items: Candidate list
      Found: int
      Note: string option }

let private stopWords =
    set [ "add"; "the"; "and"; "for"; "with"; "from"; "into"; "that"; "this"; "when"; "then"; "make"; "must"; "should"; "task"; "file"; "files"
          "code"; "test"; "tests"; "support"; "update"; "change"; "using"; "used"; "uses"; "each"; "every"; "new"; "all"; "its"; "are"; "not"
          "can"; "has"; "have"; "does"; "only"; "also"; "than"; "per"; "any"; "one"; "two"; "let"; "type"; "module"; "function"; "implement"; "write"
          "create"; "build"; "need"; "needs"; "which"; "where"; "what"; "about"; "after"; "before"; "over"; "such"; "like"; "more"; "most"; "some" ]

/// Pure: the terms to look for, from the task text and the names the task says in backticks. Words of 4+ letters, a
/// camelCase or snake_case name is split into its words as well as kept whole; lower case, distinct, at most 12.
let reuseTerms (task: string) : string list =
    let named = namedSymbols task
    let words =
        Regex.Matches(task, @"[A-Za-z][A-Za-z0-9]*")
        |> Seq.collect (fun m ->
            let w = m.Value
            let parts = Regex.Matches(w, @"[A-Z]?[a-z0-9]+|[A-Z]+(?![a-z])") |> Seq.map (fun x -> x.Value) |> Seq.toList
            if parts.Length > 1 then w :: parts else [ w ])
        |> Seq.toList
    (named @ words)
    |> List.map (fun w -> w.ToLowerInvariant())
    |> List.filter (fun w -> w.Length >= 4 && not (stopWords.Contains w))
    |> List.distinct
    |> List.truncate 12

/// `rankCandidates`; between two of the same score the one of the lower `group` comes first.
let rankBy (group: Candidate -> int) (terms: string list) (max: int) (found: Candidate list) : Candidate list * int =
    let score (c: Candidate) =
        let hay = (c.Symbol + " " + c.Path).ToLowerInvariant()
        terms |> List.filter (fun t -> hay.Contains t) |> List.length
    let distinct = found |> List.distinctBy (fun c -> c.Path, c.Symbol)
    let kept = distinct |> List.filter (fun c -> score c > 0) |> List.sortBy (fun c -> -(score c), group c, c.Path, c.Symbol)
    List.truncate max kept, kept.Length

/// Pure: rank and cut. A candidate matched by more distinct terms ranks first; ties by path then symbol, so the order is stable.
let rankCandidates (terms: string list) (max: int) (found: Candidate list) : Candidate list * int = rankBy (fun _ -> 0) terms max found

let private whyOf (terms: string list) (c: Candidate) =
    let nameHit = terms |> List.filter (fun t -> c.Symbol.ToLowerInvariant().Contains t)
    let pathHit = terms |> List.filter (fun t -> c.Path.ToLowerInvariant().Contains t && not (List.contains t nameHit))
    match nameHit, pathHit with
    | [], [] -> "name"
    | n, [] -> "name matches " + String.Join(", ", n)
    | [], p -> "path matches " + String.Join(", ", p)
    | n, p -> "name matches " + String.Join(", ", n) + "; path matches " + String.Join(", ", p)

let private withWhy (terms: string list) (c: Candidate) = { c with Why = whyOf terms c }

/// Symbols of the whole graph whose name contains a term (one query, case variants of each term).
let private symbolsNamed (p: Provider) (name: string) (terms: string list) : Result<Sym list, string> =
    let variants =
        terms
        |> List.collect (fun t -> [ t; t.Substring(0, 1).ToUpperInvariant() + t.Substring 1 ])
        |> List.filter (fun t -> Regex.IsMatch(t, @"^[A-Za-z0-9]+$"))
        |> List.distinct
    if variants.IsEmpty then Ok []
    else
        let cond = String.Join(" OR ", variants |> List.map (fun t -> $"n.name CONTAINS {lit t}"))
        let q =
            $"MATCH (n:Function|Method|Class|Interface|Type|Struct|Enum|Module) WHERE {cond} RETURN n.name AS name, labels(n) AS kind, n.file_path AS file, n.start_line AS line LIMIT 400"
        cypher p name q
        |> Result.map (fun rows ->
            rows
            |> List.map (fun r -> { Name = cell r [ "name"; "n.name" ]; Kind = cleanKind (cell r [ "kind"; "labels(n)" ]); File = cell r [ "file"; "n.file_path" ]; Line = cell r [ "line"; "n.start_line" ] })
            |> List.filter (fun s -> s.Name <> "" && s.File <> ""))

let private fallbackCandidatesIn (project: string) (only: Part list option) (among: string -> bool) (terms: string list) : Candidate list * string list =
    if terms.IsEmpty then [], []
    else
        let files, notes = searched project only (fun f -> isCode f && among f)
        files
        |> List.collect (fun f ->
            let byName =
                let stem = Path.GetFileNameWithoutExtension(f).ToLowerInvariant()
                if terms |> List.exists (fun t -> stem.Contains t) then [ { Path = f; Symbol = ""; Kind = "file"; Line = ""; Why = "" } ] else []
            let defs =
                try
                    let p = Path.Combine(project, f)
                    if File.Exists p && FileInfo(p).Length < 300_000L then
                        let text = File.ReadAllText p
                        definitionName.Matches text
                        |> Seq.filter (fun m -> let n = m.Groups[1].Value.ToLowerInvariant() in terms |> List.exists (fun t -> n.Contains t))
                        |> Seq.map (fun m ->
                            let line = 1 + (text.Substring(0, m.Index) |> Seq.filter (fun c -> c = '\n') |> Seq.length)
                            { Path = f; Symbol = m.Groups[1].Value; Kind = "definition"; Line = string line; Why = "" })
                        |> Seq.toList
                    else []
                with _ -> []
            byName @ defs),
        notes

/// The word-search fallback: definitions (and file names) in the project's code files that contain a term.
/// Bounded like `wordMatches`: 4000 files of 300 KB.
let fallbackCandidates (project: string) (terms: string list) : Candidate list = fst (fallbackCandidatesIn project None (fun _ -> true) terms)

/// `reuseCandidatesFor` in a workspace with a repo table: the map of every part that has one, the word search in the others.
let private partCandidates (project: string) (cfg: Config) (parts: Part list) (declared: string list) (terms: string list) (max: int) : CandidateSet =
    let fromMap (p: Part) : Result<Candidate list * bool, string> =
        try
            match noMapOf p with
            | Some why -> Error why
            | None ->
                let own = configOf project cfg p
                resolveProvider p.Folder own
                |> Result.bind (fun provider ->
                    match readStamp (storeDir p.Folder own) with
                    | None -> Error "no map built (run `reins map build`)"
                    | Some s ->
                        symbolsNamed provider s.ProjectName terms
                        |> Result.map (fun syms ->
                            [ for x in syms do
                                  let file = p.Prefix + x.File.Replace('\\', '/')
                                  // else it is in a listed repo, which has a map of its own
                                  if partOf project parts file = Some p then { Path = file; Symbol = x.Name; Kind = x.Kind; Line = x.Line; Why = "" } ],
                            headBy (readerOf p) <> Some s.Commit || s.ProviderVersion <> cfg.Version))
        with ex -> Error $"provider error: {ex.Message}"
    let read = parts |> List.map (fun p -> p, fromMap p)
    let without = read |> List.choose (fun (p, r) -> match r with Error why -> Some(p, why) | Ok _ -> None)
    let found, searchNotes = if cfg.Fallback = "none" || without.IsEmpty then [], [] else fallbackCandidatesIn project (Some(List.map fst without)) (fun _ -> true) terms
    // Files the maps do not describe any more, or not yet: what they hold is found by word.
    let changed, unknown = match changedAfterMap project cfg with Some c -> c.All.Force() | None -> [], []
    let mapped = read |> List.choose (fun (p, r) -> if Result.isOk r then Some p else None)
    let changed = changed |> List.filter (fun f -> (partOf project parts f |> Option.exists (fun p -> List.contains p mapped))) |> Set.ofList
    let foundChanged, changedNotes = if changed.IsEmpty || cfg.Fallback = "none" then [], [] else fallbackCandidatesIn project (Some mapped) changed.Contains terms
    let ofMaps = read |> List.collect (fun (_, r) -> match r with Ok(cs, _) -> cs | Error _ -> []) |> List.filter (fun c -> cfg.Fallback = "none" || not (changed.Contains c.Path))
    let all = ofMaps @ foundChanged @ found
    let home = declared |> List.choose (partOf project parts) |> List.choose (fun p -> p.Repo) |> List.map (fun r -> r.Id) |> List.distinct
    let near = Repos.withDependencies (reposOf parts) home
    let group (c: Candidate) =
        match Repos.repoOf project (reposOf parts) c.Path with
        | Some r when List.contains r.Id home -> 0
        | Some r when List.contains r.Id near -> 1
        | Some _ -> 2
        | None -> if home.IsEmpty && not declared.IsEmpty then 0 else 2
    let items, count = rankBy group terms max all
    let names (ps: Part list) = String.Join(", ", ps |> List.map partName)
    let stale = read |> List.choose (fun (p, r) -> match r with Ok(_, true) -> Some p | _ -> None)
    let notes =
        [ for (why, ps) in without |> List.groupBy snd do
              if cfg.Fallback = "none" then $"not searched: {names (List.map fst ps)} ({why})"
              elif without.Length = parts.Length then why
              else $"word search in {names (List.map fst ps)} ({why})"
          if not changed.IsEmpty then
              let list = String.Join(", ", changed |> Seq.truncate 10) + (if changed.Count > 10 then $" and {changed.Count - 10} more" else "")
              let how = if cfg.Fallback = "none" then "not searched" else "searched by word"
              $"changed since the map was built, {how}: {list}"
          yield! unknown @ changedNotes
          if not stale.IsEmpty then $"the map is STALE (built for another commit): {names stale}"
          yield! searchNotes ]
    { Provider = (if without.Length < parts.Length then providerName elif cfg.Fallback = "none" then "none" else "fallback")
      Terms = terms
      Items = items |> List.map (withWhy terms)
      Found = count
      Note = (if notes.IsEmpty then None else Some(String.Join("; ", notes))) }

/// Existing code that may already do the job: the map's symbols whose name or path matches a task term, else (no usable
/// map) the labelled word search. Never raises and never blocks. The declared files are searched as well: code that the
/// task will change may already hold the function. `max` is the lane's N (manifest `code_intel.map.reuse_candidates`).
/// `declared`: the files of the card; with a repo table the code of their repo stands before that of the repos it depends
/// on and of the others, when it matches as well.
let reuseCandidatesFor (project: string) (declared: string list) (task: string) (max: int) : CandidateSet =
    let cfg = readConfig project
    let terms = reuseTerms task
    let parts = partsOf project
    let ofFallback (note: string option) =
        if cfg.Fallback = "none" then
            { Provider = "none"; Terms = terms; Items = []; Found = 0; Note = Some "no search ran: code_intel.map.fallback is none and no usable map" }
        else
            let items, found = rankCandidates terms max (fallbackCandidates project terms)
            { Provider = "fallback"; Terms = terms; Items = items |> List.map (withWhy terms); Found = found; Note = note }
    if terms.IsEmpty then
        { Provider = "none"; Terms = []; Items = []; Found = 0; Note = Some "the task text has no term to search for" }
    elif not parts.IsEmpty then partCandidates project cfg parts declared terms max
    else
        try
            match resolveProvider project cfg with
            | Error why -> ofFallback (Some why)
            | Ok p ->
                match readStamp (storeDir project cfg) with
                | None -> ofFallback (Some "no map built (run `reins map build`)")
                | Some s ->
                    match symbolsNamed p s.ProjectName terms with
                    | Error e -> ofFallback (Some e)
                    | Ok syms ->
                        let cands = syms |> List.map (fun x -> { Path = x.File.Replace('\\', '/'); Symbol = x.Name; Kind = x.Kind; Line = x.Line; Why = "" })
                        let items, found = rankCandidates terms max cands
                        let head = headCommit project |> Option.defaultValue "unknown"
                        let stale = not (head <> "unknown" && s.Commit = head && s.ProviderVersion = cfg.Version)
                        { Provider = providerName
                          Terms = terms
                          Items = items |> List.map (withWhy terms)
                          Found = found
                          Note = (if stale then Some "the map is STALE (built for another commit)" else None) }
        with ex -> ofFallback (Some $"provider error: {ex.Message}")

// ---------------------------------------------------------------------------
// Coverage (FR-062)
// ---------------------------------------------------------------------------

let reuseCandidates (project: string) (task: string) (max: int) : CandidateSet = reuseCandidatesFor project [] task max

/// Languages of the project's files with their file counts, most first. Generated and vendored folders are skipped.
let projectLanguages (project: string) : (string * int) list =
    projectFiles project
    |> List.filter (fun f -> not (f.Split('/') |> Array.exists (fun seg -> skipDirs.Contains seg)))
    |> List.choose (fun f -> Map.tryFind (Path.GetExtension(f).ToLowerInvariant()) extensionLanguage)
    |> List.countBy id
    |> List.sortBy (fun (l, n) -> -n, l)

/// `languages` of every tool in core/tools.yml, by tool id and layer.
let toolLanguages (catalog: string) : (string * string * string list) list =
    match Lanes.loadYamlRoot (Path.Combine(catalog, "core", "tools.yml")) with
    | Error _ -> []
    | Ok root ->
        match Lanes.trySequence root "tools" with
        | None -> []
        | Some seq ->
            [ for n in seq.Children do
                  match n with
                  | :? YamlMappingNode as t ->
                      let id = Lanes.tryScalar t "id" |> Option.defaultValue ""
                      let layer = Lanes.tryScalar t "layer" |> Option.defaultValue ""
                      let langs =
                          match Lanes.trySequence t "languages" with
                          | Some s -> s.Children |> Seq.map Lanes.scalarText |> Seq.map (fun x -> x.ToLowerInvariant()) |> Seq.toList
                          | None -> []
                      if id <> "" && not langs.IsEmpty then yield id, layer, langs
                  | _ -> () ]

type Coverage =
    { Language: string
      Files: int
      Layers: string list }

/// Pure: which of `map` and `query` cover each language. `toolsByLayer` is (tool id, layer, languages) and
/// `available id` says the tool is present; the manifest's `languages` replaces the map provider's own list.
let coverage (cfg: Config) (langs: (string * int) list) (tools: (string * string * string list) list) (available: string -> bool) : Coverage list =
    let covers layer (language: string) =
        tools
        |> List.exists (fun (id, l, ls) ->
            l = layer
            && available id
            && (if layer = "map" then cfg.Provider <> "none" && id = providerName else true)
            && (if layer = "map" && not cfg.Languages.IsEmpty then List.contains language cfg.Languages else List.contains language ls))
    langs
    |> List.map (fun (l, n) ->
        { Language = l
          Files = n
          Layers = [ if covers "map" l then yield "map"
                     if covers "query" l then yield "query" ] })

// ---------------------------------------------------------------------------
// Symbol lookup for evidence checks (spec 014 E2, FR-053)
// ---------------------------------------------------------------------------

type SymbolLookup =
    /// The map names the symbol; `fresh` is false when the map was built at another commit than HEAD.
    | InMap of fresh: bool
    | NotInMap of fresh: bool * mapCommit: string
    /// No usable map (no provider, not built, or the query failed): the caller falls back to a labelled word search.
    | NoMap of string

/// Looks one symbol name up in the built map. The provider's rows are filtered by exact name here, so a provider that
/// ignores the filter cannot make an invented name look present.
let private queryableName (n: string) = Regex.IsMatch(n, @"^[A-Za-z_][A-Za-z0-9_]*$")

let private lookupIn (state: Freshness) (project: string) (cfg: Config) (name: string) (ours: string -> bool) : SymbolLookup =
        match state with
        | NoProvider why -> NoMap why
        | NotBuilt -> NoMap "the map is not built (run: reins map build)"
        | Built(stamp, _, stale) ->
            match resolveProvider project cfg with
            | Error why -> NoMap why
            | Ok p ->
                let q =
                    $"MATCH (n) WHERE n.name = {lit name} RETURN n.name AS name, labels(n) AS kind, n.file_path AS file, n.start_line AS line LIMIT 50"
                match cypher p stamp.ProjectName q with
                | Error why -> NoMap why
                | Ok rows ->
                    let found = rows |> List.exists (fun r -> cell r [ "name"; "n.name" ] = name && ours (cell r [ "file"; "n.file_path" ]))
                    if found then InMap(not stale) else NotInMap(not stale, stamp.Commit)

/// `skip`: files whose rows do not count, because they changed since the map was built.
let lookupSymbolBut (skip: string -> bool) (project: string) (cfg: Config) (cited: string) : SymbolLookup =
    // `Module.name` or `Type.member` is looked up by its last segment, the name the map stores.
    let name = (cited.Split('.') |> Array.last)
    if not (queryableName name) then NoMap "the symbol name has characters a map query does not take"
    else
        match partsOf project with
        | [] -> lookupIn (statusBy (git project) project cfg) project cfg name (fun _ -> true)
        | parts ->
            // Found in one repo is found. Not found counts only when every repo has a map; the files of the workspace itself
            // are searched by word when it has no git.
            let answers =
                parts
                |> List.map (fun p -> p, lookupIn (partStatus project cfg p) p.Folder (configOf project cfg p) name (fun f -> let f = p.Prefix + f.Replace('\\', '/') in partOf project parts f = Some p && not (skip f)))
            let found = answers |> List.choose (fun (_, a) -> match a with InMap fresh -> Some fresh | _ -> None)
            let without = answers |> List.choose (fun (p, a) -> match a with NoMap why -> Some $"{partName p}: {why}" | _ -> None)
            if not found.IsEmpty then InMap(List.contains true found)
            elif not without.IsEmpty then NoMap(String.Join("; ", without))
            else
                let missing = answers |> List.choose (fun (p, a) -> match a with NotInMap(fresh, commit) -> Some(fresh, $"{partName p} {commit.Substring(0, min 7 commit.Length)}") | _ -> None)
                NotInMap(missing |> List.forall fst, String.Join(", ", missing |> List.map snd))

let lookupSymbol (project: string) (cfg: Config) (cited: string) : SymbolLookup = lookupSymbolBut (fun _ -> false) project cfg cited

// ---------------------------------------------------------------------------
// Symbol samples for the code-style card (spec 008 FR-021)
// ---------------------------------------------------------------------------

/// Up to `cap` symbols of the built map (name, kind, file), files in `/` form, sorted by file then name (ordinal). Read-only.
/// Error when there is no usable map; the caller falls back to a plain scan.
let private mapSymbolsIn (state: Freshness) (project: string) (cfg: Config) (cap: int) : Result<Sym list, string> =
    match state with
    | NoProvider why -> Error why
    | NotBuilt -> Error "the map is not built (run: reins map build)"
    | Built(stamp, _, _) ->
        match resolveProvider project cfg with
        | Error why -> Error why
        | Ok p ->
            let q =
                $"MATCH (n:Function|Method|Class|Interface|Type|Struct|Enum|Module) RETURN n.name AS name, labels(n) AS kind, n.file_path AS file, n.start_line AS line LIMIT {max 1 (min cap 2000)}"
            cypher p stamp.ProjectName q
            |> Result.map (fun rows ->
                rows
                |> List.map (fun r ->
                    { Name = cell r [ "name"; "n.name" ]
                      Kind = cleanKind (cell r [ "kind"; "labels(n)" ])
                      File = (cell r [ "file"; "n.file_path" ]).Replace('\\', '/')
                      Line = cell r [ "line"; "n.start_line" ] })
                |> List.filter (fun s -> s.Name <> "" && s.File <> "")
                |> List.sortWith (fun a b -> match String.CompareOrdinal(a.File, b.File) with 0 -> String.CompareOrdinal(a.Name, b.Name) | c -> c))

let mapSymbols (project: string) (cfg: Config) (cap: int) : Result<Sym list, string> =
    match partsOf project with
    | [] -> mapSymbolsIn (statusBy (git project) project cfg) project cfg cap
    | parts ->
        // the workspace itself holds specs and settings; its code, when it has some, counts when it has a map
        let parts' = parts |> List.filter (fun p -> p.Repo.IsSome || (noMapOf p).IsNone)
        let read =
            parts'
            |> List.map (fun p ->
                mapSymbolsIn (partStatus project cfg p) p.Folder (configOf project cfg p) (max 1 (cap / parts'.Length))
                |> Result.mapError (fun why -> $"{partName p}: {why}")
                |> Result.map (List.choose (fun x -> let f = p.Prefix + x.File in if partOf project parts f = Some p then Some { x with File = f } else None)))
        match read |> List.tryPick (function Error e -> Some e | Ok _ -> None) with
        | Some why -> Error why
        | None -> Ok(read |> List.collect (function Ok xs -> xs | Error _ -> []))

/// Definition names found by a plain scan of `files` (project-relative), file by file, no model and no map. Names are 4+ characters.
let scanSymbols (project: string) (files: string list) (perFile: int) : Sym list =
    files
    |> List.collect (fun f ->
        try
            let p = Path.Combine(project, f)
            if File.Exists p && FileInfo(p).Length < 200_000L then
                definitionName.Matches(File.ReadAllText p)
                |> Seq.map (fun m -> m.Groups[1].Value)
                |> Seq.distinct
                |> Seq.truncate perFile
                |> Seq.map (fun n -> sym n "def" f "")
                |> Seq.toList
            else []
        with _ -> [])

/// The language id of a file by its extension (None for a file that is not source code).
let languageOfFile (file: string) : string option = Map.tryFind (Path.GetExtension(file).ToLowerInvariant()) extensionLanguage

/// Source files of the project (tracked, generated and vendored folders skipped), `/` paths, sorted.
let sourceFiles (project: string) : string list =
    projectFiles project
    |> List.filter (fun f -> not (f.Split('/') |> Array.exists (fun seg -> skipDirs.Contains seg)))
    |> List.filter (fun f -> (languageOfFile f).IsSome)
