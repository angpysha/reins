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
            let out = p.StandardOutput.ReadToEndAsync()
            let err = p.StandardError.ReadToEndAsync()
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

let headCommit (project: string) : string option =
    match git project [ "rev-parse"; "HEAD" ] with
    | Some s when s <> "" -> Some(s.Split('\n').[0].Trim())
    | _ -> None

let private isDirty (project: string) : bool =
    match git project [ "status"; "--porcelain"; "-uno" ] with
    | Some s -> s <> ""
    | None -> false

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
let build (project: string) (cfg: Config) (p: Provider) : Result<Stamp, string> =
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
            let head = headCommit project |> Option.defaultValue "unknown"
            let dirty = isDirty project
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

type Freshness =
    | NoProvider of string
    | NotBuilt
    | Built of Stamp * head: string option * stale: bool

let status (project: string) (cfg: Config) : Freshness =
    match resolveProvider project cfg with
    | Error why -> NoProvider why
    | Ok _ ->
        match readStamp (storeDir project cfg) with
        | None -> NotBuilt
        | Some s ->
            let head = headCommit project
            Built(s, head, (head <> Some s.Commit || s.ProviderVersion <> cfg.Version))

let private shown (path: string) = path.Replace('\\', '/')

/// The lines `map status` prints.
let statusLines (project: string) (cfg: Config) : string list =
    match status project cfg with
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
      Missing: string list }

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
      Missing = missing }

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
    let body = String.Join("\n", [ seeds; files; callers; deps; caveatBlock ])
    let text = frontMatter m truncated + "\n# Map slice: " + title + "\n" + body
    { Text = text; Tokens = tokens text; Truncated = truncated }

// ---------------------------------------------------------------------------
// Fallback slice (provider: fallback): word matches in the project's text files, files only
// ---------------------------------------------------------------------------

let private codeExtensions =
    set [ ".fs"; ".fsx"; ".fsi"; ".cs"; ".vb"; ".ts"; ".tsx"; ".js"; ".jsx"; ".mjs"; ".py"; ".go"; ".rs"; ".java"; ".kt"; ".rb"; ".php"; ".c"; ".h"; ".cpp"; ".hpp"; ".cc"; ".swift"; ".scala"; ".ps1"; ".sh"; ".md"; ".yml"; ".yaml"; ".json" ]

let private skipDirs = set [ ".git"; "node_modules"; "bin"; "obj"; ".venv"; "dist"; "build"; "target"; "_code_agent" ]

/// Tracked files (git), else a bounded walk. Sorted, `/` separators, project-relative.
let projectFiles (project: string) : string list =
    let viaGit =
        match git project [ "ls-files"; "-z" ] with
        | Some s when s <> "" -> Some(s.Split([| '\000' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
        | _ -> None
    match viaGit with
    | Some files -> files |> List.map (fun f -> f.Replace('\\', '/')) |> List.sort
    | None ->
        let acc = ResizeArray<string>()
        let rec walk (dir: string) (depth: int) =
            if depth < 12 && acc.Count < 20000 then
                for f in Directory.GetFiles dir |> Array.sort do
                    acc.Add((Path.GetRelativePath(project, f)).Replace('\\', '/'))
                for d in Directory.GetDirectories dir |> Array.sort do
                    if not (skipDirs.Contains(Path.GetFileName d)) then walk d (depth + 1)
        (try walk project 0 with _ -> ())
        acc |> Seq.toList |> List.sort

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

/// Files (not the declared ones) that mention one of the words, most mentions first. Bounded: 4000 files of 300 KB.
let wordMatches (project: string) (declared: string list) (words: string list) : (string * int) list =
    if words.IsEmpty then []
    else
        let rx = Regex(@"\b(?:" + String.Join("|", words |> List.map Regex.Escape) + @")\b", RegexOptions.Compiled)
        projectFiles project
        |> List.filter (fun f -> codeExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && not (List.contains f declared))
        |> List.truncate 4000
        |> List.choose (fun f ->
            try
                let p = Path.Combine(project, f)
                if File.Exists p && FileInfo(p).Length < 300_000L then
                    let n = rx.Matches(File.ReadAllText p).Count
                    if n > 0 then Some(f, n) else None
                else None
            with _ -> None)
        |> List.sortBy (fun (f, n) -> -n, f)
        |> List.truncate 60

/// Pure: fallback slice data. No callers are known without a map.
let assembleFallback (declared: string list) (words: string list) (matches: (string * int) list) : SliceData =
    { Seeds = words |> List.map (fun w -> { Name = w; Kind = "word"; File = String.Join(", ", declared |> List.truncate 3); Line = "" })
      Files = declared |> List.map (fun f -> f, 0)
      Callers = []
      Dependents = matches
      Missing = [] }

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

/// The slice for one implement card, within `budget` tokens (the caller passes the lesser of the manifest's budget and
/// the room the brief has left). Never raises and never blocks: any provider problem gives the labelled fallback.
/// A stale map is rebuilt under `rebuild: on_head_change`, else labelled stale.
let sliceFor (project: string) (title: string) (declared: string list) (named: string list) (budget: int) : SliceInfo option =
    let cfg0 = readConfig project
    let cfg = { cfg0 with SliceBudget = budget }
    let head = headCommit project |> Option.defaultValue "unknown"
    let fallback reason = if cfg.Fallback = "none" then None else Some(fallbackSlice project cfg title declared named budget reason head)
    try
        match resolveProvider project cfg with
        | Error why -> fallback why
        | Ok p ->
            let store = storeDir project cfg
            let stamp0 = readStamp store
            let fresh (s: Stamp) = head <> "unknown" && s.Commit = head && s.ProviderVersion = cfg.Version
            let mutable rebuilt = false
            let mutable failure: string option = None
            let stamp =
                match stamp0 with
                | Some s when fresh s -> Some s
                | other when cfg.Rebuild = "on_head_change" ->
                    match build project cfg p with
                    | Ok s ->
                        rebuilt <- true
                        Some s
                    | Error e ->
                        failure <- Some $"rebuild failed: {e}"
                        None
                | Some s -> Some s // manual: labelled stale below
                | None -> None
            match stamp with
            | None -> fallback (defaultArg failure "no map built (run `reins map build`)")
            | Some s ->
                let stale = not (fresh s)
                let seedFiles = declared |> List.filter queryable
                if seedFiles.IsEmpty then fallback "the task declares no file the provider can be asked about"
                else
                    let named = named |> List.filter (fun n -> Regex.IsMatch(n, @"^[A-Za-z_][A-Za-z0-9_.']*$"))
                    match symbolsIn p s.ProjectName seedFiles with
                    | Error e -> fallback e
                    | Ok symbols ->
                        let edgeResults = cfg.Edges |> List.map (edgesInto p s.ProjectName seedFiles)
                        match edgeResults |> List.tryPick (function Error e -> Some e | _ -> None) with
                        | Some e -> fallback e
                        | None ->
                            let edges = edgeResults |> List.collect (function Ok es -> es | _ -> [])
                            let data = assemble seedFiles named symbols edges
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

/// Pure: rank and cut. A candidate matched by more distinct terms ranks first; ties by path then symbol, so the order is stable.
let rankCandidates (terms: string list) (max: int) (found: Candidate list) : Candidate list * int =
    let score (c: Candidate) =
        let hay = (c.Symbol + " " + c.Path).ToLowerInvariant()
        terms |> List.filter (fun t -> hay.Contains t) |> List.length
    let distinct = found |> List.distinctBy (fun c -> c.Path, c.Symbol)
    let kept = distinct |> List.filter (fun c -> score c > 0) |> List.sortBy (fun c -> -(score c), c.Path, c.Symbol)
    List.truncate max kept, kept.Length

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

/// The word-search fallback: definitions (and file names) in the project's code files that contain a term.
/// Bounded like `wordMatches`: 4000 files of 300 KB.
let fallbackCandidates (project: string) (terms: string list) : Candidate list =
    if terms.IsEmpty then []
    else
        projectFiles project
        |> List.filter (fun f -> codeExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
        |> List.truncate 4000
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
            byName @ defs)

/// Existing code that may already do the job: the map's symbols whose name or path matches a task term, else (no usable
/// map) the labelled word search. Never raises and never blocks. The declared files are searched as well: code that the
/// task will change may already hold the function. `max` is the lane's N (manifest `code_intel.map.reuse_candidates`).
let reuseCandidates (project: string) (task: string) (max: int) : CandidateSet =
    let cfg = readConfig project
    let terms = reuseTerms task
    let ofFallback (note: string option) =
        if cfg.Fallback = "none" then
            { Provider = "none"; Terms = terms; Items = []; Found = 0; Note = Some "no search ran: code_intel.map.fallback is none and no usable map" }
        else
            let items, found = rankCandidates terms max (fallbackCandidates project terms)
            { Provider = "fallback"; Terms = terms; Items = items |> List.map (withWhy terms); Found = found; Note = note }
    if terms.IsEmpty then
        { Provider = "none"; Terms = []; Items = []; Found = 0; Note = Some "the task text has no term to search for" }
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

let lookupSymbol (project: string) (cfg: Config) (cited: string) : SymbolLookup =
    // `Module.name` or `Type.member` is looked up by its last segment, the name the map stores.
    let name = (cited.Split('.') |> Array.last)
    if not (queryableName name) then NoMap "the symbol name has characters a map query does not take"
    else
        match status project cfg with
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
                    let found = rows |> List.exists (fun r -> cell r [ "name"; "n.name" ] = name)
                    if found then InMap(not stale) else NotInMap(not stale, stamp.Commit)

// ---------------------------------------------------------------------------
// Symbol samples for the code-style card (spec 008 FR-021)
// ---------------------------------------------------------------------------

/// Up to `cap` symbols of the built map (name, kind, file), files in `/` form, sorted by file then name (ordinal). Read-only.
/// Error when there is no usable map; the caller falls back to a plain scan.
let mapSymbols (project: string) (cfg: Config) (cap: int) : Result<Sym list, string> =
    match status project cfg with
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
