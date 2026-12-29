module Agentic.Tool.Semantic

// Spec 014 plan item 2 and spec 016 T024: the optional semantic layer. The human picks ONE provider
// (`code_intel.semantic.provider`: none | codesearch | mcp-codebase-search; the default is none: no semantic layer).
// Both providers run with their default embedding model; the model name is recorded when the provider reports it.
//
// A semantic hit is a LEAD, never evidence: it is listed as `[semantic]` next to the full-text candidates of the brief, and
// an evidence block that rests on it alone is refused (Evidence.check). The provider is called only through a guarded argv
// list (`allowedArgv`): its install, config-editing, serve, clear, hooks and model verbs are never run.
//
// The provider is a record of functions (as `CodeMap.Provider`), so tests need no binary. The stamp (commit, provider,
// version, model, time) lives in the per-user state, one per worktree; the index itself lives where the provider keeps it
// (`.codesearch.db/` in the project: kept out of git; mcp-codebase-search: its own folder under the user's home).

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

let codesearchName = "codesearch"
let mcpName = "mcp-codebase-search"
let providerNames = [ "none"; codesearchName; mcpName ]

/// What the human sees for each choice (setup step, `semantic status`).
let describe (name: string) : string =
    match name with
    | "codesearch" -> "codesearch: a local Rust binary (flupkede/codesearch), offline, vector + full-text, default model"
    | "mcp-codebase-search" -> "mcp-codebase-search: an npm package (@teknologika/mcp-codebase-search), offline, default model"
    | _ -> "none: no semantic layer (the default); full-text candidates only"

// ---------------------------------------------------------------------------
// Manifest key: code_intel.semantic.provider
// ---------------------------------------------------------------------------

type Config = { Provider: string }

let private ignoredLimitWarning = "code_intel.semantic.build_timeout_minutes is ignored: `reins semantic build` has no time limit (stop it with Ctrl+C); remove the key"

let readConfigChecked (project: string) : Config * string list =
    let none = { Provider = "none" }
    let node =
        match Settings.tryParseObject (Path.Combine(project, "pipeline.manifest.json")) with
        | Some root ->
            match root["code_intel"] with
            | :? JsonObject as ci -> (match ci["semantic"] with :? JsonObject as s -> Some s | _ -> None)
            | _ -> None
        | None -> None
    match node with
    | None -> none, []
    | Some s ->
        // an old manifest may still carry the retired limit: a one-line warning, never an error
        let minutesProblems = if s.ContainsKey "build_timeout_minutes" then [ ignoredLimitWarning ] else []
        match s["provider"] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, p when List.contains (p.Trim()) providerNames -> { Provider = p.Trim() }, minutesProblems
            | true, p ->
                none, ("code_intel.semantic.provider is '" + p + "'; allowed: " + String.Join(" | ", providerNames)) :: minutesProblems
            | _ -> none, "code_intel.semantic.provider must be a string" :: minutesProblems
        | _ -> none, minutesProblems

let readConfig (project: string) : Config = fst (readConfigChecked project)

/// Sets `code_intel.semantic.provider` in the project manifest (the human chose it). Other keys are kept.
let setProvider (project: string) (provider: string) : Result<unit, string> =
    if not (List.contains provider providerNames) then
        Error("unknown provider '" + provider + "' (one of: " + String.Join(", ", providerNames) + ")")
    else
        let path = Path.Combine(project, "pipeline.manifest.json")
        match Settings.tryParseObject path with
        | None -> Error(Settings.fault project "pipeline.manifest.json" |> Option.defaultValue "pipeline.manifest.json not found (run `reins install` first)")
        | Some root ->
            try
                let ci =
                    match root["code_intel"] with
                    | :? JsonObject as o -> o
                    | _ ->
                        let o = JsonObject()
                        root["code_intel"] <- o
                        o
                let sem =
                    match ci["semantic"] with
                    | :? JsonObject as o -> o
                    | _ ->
                        let o = JsonObject()
                        ci["semantic"] <- o
                        o
                sem["provider"] <- JsonValue.Create provider
                Settings.writeObject path root
                Ok()
            with ex -> Error ex.Message

// ---------------------------------------------------------------------------
// Language coverage: which project languages a provider does not index (shown before the choice)
// ---------------------------------------------------------------------------

type LanguageSupport =
    | Covered
    | NotCovered
    | Unverified

/// What is known about a provider and a language id (the ids of `CodeMap.projectLanguages`).
/// codesearch 1.7.9 (checked on macOS, 2026-12-22): a folder of F# files gave 1 chunk (the manifest), a Python folder was indexed;
/// it publishes no language list, so every other language is `Unverified`.
/// mcp-codebase-search 0.1.19: its README lists TypeScript, JavaScript, Python, Go, Zig, Java, C#, Svelte, HTML, CSS, YAML, Markdown.
let languageSupport (provider: string) (language: string) : LanguageSupport =
    match provider with
    | "codesearch" -> (match language with "fsharp" -> NotCovered | "python" -> Covered | _ -> Unverified)
    | "mcp-codebase-search" ->
        (match language with
         | "typescript" | "javascript" | "python" | "go" | "java" | "csharp" -> Covered
         | _ -> NotCovered)
    | _ -> Unverified

/// The warning for one provider: the project languages it does not index, with their file counts. Empty for `none`
/// or when every project language is covered or unverified-and-absent.
let coverageLines (project: string) (provider: string) : string list =
    if provider = "none" then []
    else
        let langs = CodeMap.projectLanguages project
        let pick sup = langs |> List.filter (fun (l, _) -> languageSupport provider l = sup)
        let show (xs: (string * int) list) = String.Join(", ", xs |> List.map (fun (l, n) -> $"{l} ({n} files)"))
        [ match pick NotCovered with
          | [] -> ()
          | gaps -> yield $"WARNING: {provider} does not index: {show gaps}. It gives no semantic leads for those files."
          match pick Unverified with
          | [] -> ()
          | unk -> yield $"note: {provider} support is not verified for: {show unk}."
          match pick Covered with
          | [] -> ()
          | ok -> yield $"{provider} covers: {show ok}." ]

/// Text recorded with the human's choice in `setup record --step semantic`: the gaps, or empty.
let coverageNote (project: string) (provider: string) : string =
    coverageLines project provider
    |> List.filter (fun l -> l.StartsWith "WARNING")
    |> String.concat " "

// ---------------------------------------------------------------------------
// Provider (a record of functions; the real one starts the binary) and the guard
// ---------------------------------------------------------------------------

/// `Run argv stdin timeoutMs`: argv WITH the program name first; (exit code, stdout). None exit code: did not start or timed out.
type Provider =
    { Name: string
      Installed: bool
      Version: unit -> string option
      Run: string list -> string option -> int -> int option * string }

let private projectName = Regex(@"^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.Compiled)
let private digits = Regex(@"^\d{1,3}$", RegexOptions.Compiled)

/// The JSON-RPC lines this tool sends to the mcp-codebase-search server: handshake and read-only search/list calls only.
let private allowedStdin (stdin: string option) : bool =
    match stdin with
    | None -> false
    | Some text ->
        try
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
            |> Array.forall (fun line ->
                match JsonNode.Parse line with
                | :? JsonObject as o ->
                    let m = match o["method"] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s | _ -> "") | _ -> ""
                    match m with
                    | "initialize" | "notifications/initialized" -> true
                    | "tools/call" ->
                        match o["params"] with
                        | :? JsonObject as p ->
                            match p["name"] with
                            | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, n -> n = "search_codebases" || n = "list_codebases" | _ -> false)
                            | _ -> false
                        | _ -> false
                    | _ -> false
                | _ -> false)
        with _ -> false

/// The only calls this tool makes. Everything else (`setup`, `serve`, `mcp`, `clear`, `hooks`, `cache`, `groups`, `remote`,
/// `--model`, `--store`, npm installs, the manager) is refused before it reaches a program.
let allowedArgv (provider: string) (argv: string list) (stdin: string option) : bool =
    match provider, argv with
    | "codesearch", [ "codesearch"; "--version" ] -> true
    | "codesearch", [ "codesearch"; "-q"; "index"; "." ] -> true
    | "codesearch", [ "codesearch"; "-q"; "stats" ] -> true
    | "codesearch", [ "codesearch"; "-q"; "search"; "--json"; "--max-results"; n; "--create-index=false"; "--"; q ] -> digits.IsMatch n && q <> ""
    | "mcp-codebase-search", [ "mcp-codebase-ingest"; "--path"; p; "--name"; n ] -> p <> "" && not (p.StartsWith "-") && projectName.IsMatch n
    | "mcp-codebase-search", [ "mcp-codebase-ingest"; "--path"; p; "--name"; n; "--rescan" ] -> p <> "" && not (p.StartsWith "-") && projectName.IsMatch n
    | "mcp-codebase-search", [ "mcp-codebase-search" ] -> allowedStdin stdin
    | _ -> false

let private runProcess (exe: string) (args: string list) (cwd: string) (stdin: string option) (stopWhen: (string -> bool) option) (timeoutMs: int) : int option * string =
    try
        let psi = ProcessStartInfo(exe)
        for a in args do psi.ArgumentList.Add a
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.StandardOutputEncoding <- UTF8Encoding(false)
        if Directory.Exists cwd then psi.WorkingDirectory <- cwd
        match Process.Start psi with
        | null -> None, ""
        | proc ->
            use p = proc
            let sb = StringBuilder()
            let err = Piped.text p.StandardError
            (match stdin with
             | Some text -> (try p.StandardInput.Write text; p.StandardInput.Flush() with _ -> ())
             | None -> (try p.StandardInput.Close() with _ -> ()))
            let reader =
                Piped.onThread (fun () ->
                    let mutable stop = false
                    while not stop do
                        let line = p.StandardOutput.ReadLine()
                        if isNull line then stop <- true
                        else
                            sb.AppendLine line |> ignore
                            match stopWhen with
                            | Some f when f line -> stop <- true
                            | _ -> ())
            let finished = reader.Wait(timeoutMs)
            (try p.StandardInput.Close() with _ -> ())
            let exited = p.WaitForExit(if finished then 3000 else 1)
            if not exited then (try p.Kill true with _ -> ())
            Threading.Tasks.Task.WaitAll([| err :> Threading.Tasks.Task |], 1000) |> ignore
            let out = lock sb (fun () -> sb.ToString())
            if finished && stopWhen.IsSome then Some 0, out
            elif exited then Some p.ExitCode, out
            else None, out
    with _ -> None, ""

let private packageVersion (exe: string) : string option =
    try
        let real = match File.ResolveLinkTarget(exe, true) with null -> exe | t -> t.FullName
        let pkg = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName real)), "package.json")
        match JsonNode.Parse(File.ReadAllText pkg) with
        | :? JsonObject as o -> (match o["version"] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None)
        | _ -> None
    with _ -> None

/// The real binary on PATH. Absent: `Installed = false`.
let real (project: string) (name: string) : Provider =
    let exeName = if name = codesearchName then "codesearch" else "mcp-codebase-ingest"
    match Tools.resolveExecutable exeName with
    | None -> { Name = name; Installed = false; Version = (fun () -> None); Run = fun _ _ _ -> None, "" }
    | Some exe ->
        { Name = name
          Installed = true
          Version =
            fun () ->
                if name = codesearchName then
                    let code, out = runProcess exe [ "--version" ] project None None 10_000
                    match code with
                    | Some 0 ->
                        let m = Regex.Match(out, @"codesearch v?(\d+\.\d+\.\d+)")
                        if m.Success then Some m.Groups[1].Value else None
                    | _ -> None
                else packageVersion exe
          Run =
            fun argv stdin timeoutMs ->
                if not (allowedArgv name argv stdin) then None, ""
                else
                    let program = argv.Head
                    let args = argv.Tail
                    let target =
                        if program = exeName then Some exe
                        else Tools.resolveExecutable program
                    match target with
                    | None -> None, ""
                    | Some t ->
                        let stop = if program = "mcp-codebase-search" then Some(fun (l: string) -> l.Contains "\"id\":2" || l.Contains "\"id\": 2") else None
                        runProcess t args project stdin stop timeoutMs }

let private providerOverride = new Threading.AsyncLocal<Provider option>()

/// Tests: run `f` with `p` as the provider of every call made in it.
let withProvider (p: Provider) (f: unit -> 'a) : 'a =
    let old = providerOverride.Value
    providerOverride.Value <- Some p
    try f () finally providerOverride.Value <- old

let resolveProvider (project: string) (cfg: Config) : Result<Provider, string> =
    if cfg.Provider = "none" then Error "code_intel.semantic.provider is none"
    else
        let p =
            match providerOverride.Value with
            | Some o -> o
            | None -> real project cfg.Provider
        if p.Name <> cfg.Provider then Error $"the provider is {p.Name}, the manifest says {cfg.Provider}"
        elif not p.Installed then Error $"{cfg.Provider} is not installed (not found on PATH; see `reins tools check` for the install line)"
        else Ok p

// ---------------------------------------------------------------------------
// Stamp (per-user state, one per worktree)
// ---------------------------------------------------------------------------

type Stamp =
    { Commit: string
      Provider: string
      ProviderVersion: string
      Model: string
      BuiltAt: string
      Name: string
      Dirty: bool }

let private shaHex (s: string) =
    use h = SHA256.Create()
    Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes s)).ToLowerInvariant()

let private keyOf (project: string) =
    let key = (Path.GetFullPath project).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    if OperatingSystem.IsLinux() then key else key.ToLowerInvariant()

let storeDir (project: string) : string = Path.Combine(Registry.userRunsDirectory (), "semantic", (shaHex (keyOf project)).Substring(0, 16))
let stampPath (project: string) = Path.Combine(storeDir project, "semantic.stamp.json")

/// The name the index of this worktree has in mcp-codebase-search (lower case, one per worktree path).
let indexName (project: string) : string =
    let leaf = Path.GetFileName((Path.GetFullPath project).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
    let clean = Regex.Replace(leaf.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')
    let clean = if clean = "" then "project" else clean
    (if clean.Length > 40 then clean.Substring(0, 40).Trim('-') else clean) + "-" + (shaHex (keyOf project)).Substring(0, 8)

let readStamp (project: string) : Stamp option =
    try
        match JsonNode.Parse(File.ReadAllText(stampPath project)) with
        | :? JsonObject as o ->
            let s (k: string) = match o[k] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, x -> x | _ -> "") | _ -> ""
            if s "commit" = "" then None
            else
                Some
                    { Commit = s "commit"
                      Provider = s "provider"
                      ProviderVersion = s "provider_version"
                      Model = s "model"
                      BuiltAt = s "built_at"
                      Name = s "name"
                      Dirty = (match o["dirty"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false) }
        | _ -> None
    with _ -> None

let private writeStamp (project: string) (s: Stamp) =
    let o = JsonObject()
    o["commit"] <- JsonValue.Create s.Commit
    o["provider"] <- JsonValue.Create s.Provider
    o["provider_version"] <- JsonValue.Create s.ProviderVersion
    o["model"] <- JsonValue.Create s.Model
    o["built_at"] <- JsonValue.Create s.BuiltAt
    o["name"] <- JsonValue.Create s.Name
    o["dirty"] <- JsonValue.Create s.Dirty
    match Registry.writeUserState (stampPath project) (o.ToJsonString(JsonSerializerOptions(WriteIndented = true)) + "\n") with
    | Ok() -> ()
    | Error e -> failwith e

let private exitText (code: int option) = match code with Some c -> string c | None -> "none or timeout"

let private modelRx = Regex(@"(?im)^\W*model\s*[:=]\s*(.+?)\s*(?:\(\d+\s*dims\))?\s*$", RegexOptions.Compiled)

/// The model name a provider printed, when it did (codesearch prints `Model: <name> (<n> dims)`). Empty when not reported.
let modelOf (text: string) : string =
    let m = modelRx.Match text
    if m.Success then m.Groups[1].Value.Trim() else ""

// ---------------------------------------------------------------------------
// Build, status
// ---------------------------------------------------------------------------

/// codesearch keeps its index in the project; git must not see it.
let private ignoreIndex (project: string) (name: string) : string list =
    if name = codesearchName then Apply.ensureIgnored project [ ".codesearch.db/" ] else []

let private rootGit (project: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | Some g -> (match Tools.runArgvStdout g args project 15_000 with | Some 0, o -> Some o | _ -> None)
    | None -> None

/// Nothing is written into a listed repo, and no parent repository answers for it.
let private repoGit (project: string) (r: Repos.Repo) (args: string list) : string option =
    Repos.runGit (Repos.folderOf project r) args 15_000 |> Result.toOption

/// The commit the index is built for. With a repo table (spec 021) the one index of the workspace holds the code of several
/// repositories, so it is the commits of all: a new commit in any of them makes the index stale. A repo that cannot be read
/// counts as unknown.
let private headOf (project: string) : string option =
    match Repos.listed project with
    | [] -> CodeMap.headCommit project
    | listed ->
        let one (r: Repos.Repo) =
            match Repos.runGit (Repos.folderOf project r) [ "rev-parse"; "--verify"; "--quiet"; "HEAD^{commit}" ] 15_000 with
            | Ok h -> $"{r.Id} {h.Trim()}"
            | Error _ -> $"{r.Id} unknown"
        let own = match CodeMap.headCommit project with Some h -> [ "workspace " + h ] | None -> []
        Some(String.Join(", ", own @ List.map one listed))

/// Said with every use of the index in a workspace with a repo table.
let private reposNote (project: string) : string option =
    if (Repos.listed project).IsEmpty then None
    else Some "one index for the whole workspace: when a .gitignore of the workspace names a repo, or the repo is a link, the provider may have left that repo out"

let build (project: string) (cfg: Config) (p: Provider) : Result<Stamp, string> =
    try
        // no time limit: the build runs until the provider exits (Ctrl+C stops it)
        let limitMs = Threading.Timeout.Infinite
        let head = headOf project |> Option.defaultValue "unknown"
        let dirtyIn (git: string list -> string option) = match git [ "status"; "--porcelain"; "-uno" ] with Some o -> o.Trim() <> "" | None -> false
        let dirty = dirtyIn (rootGit project) || Repos.listed project |> List.exists (fun r -> dirtyIn (repoGit project r))
        let name = indexName project
        let result =
            if cfg.Provider = codesearchName then
                match p.Run [ "codesearch"; "-q"; "index"; "." ] None limitMs with
                | Some 0, out -> Ok(modelOf out)
                | None, _ -> Error "codesearch index did not run to the end (it could not start or was stopped); nothing was recorded"
                | code, _ -> Error $"codesearch index failed (exit {exitText code})"
            else
                let rescan = (match readStamp project with Some s -> s.Provider = mcpName && s.Name = name | None -> false)
                let argv = [ "mcp-codebase-ingest"; "--path"; project; "--name"; name ] @ (if rescan then [ "--rescan" ] else [])
                match p.Run argv None limitMs with
                | Some 0, out -> Ok(modelOf out)
                | None, _ -> Error "mcp-codebase-ingest did not run to the end (it could not start or was stopped); nothing was recorded"
                | code, _ -> Error $"mcp-codebase-ingest failed (exit {exitText code})"
        match result with
        | Error e -> Error e
        | Ok model ->
            let stamp =
                { Commit = head
                  Provider = cfg.Provider
                  ProviderVersion = defaultArg (p.Version()) ""
                  Model = model
                  BuiltAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                  Name = name
                  Dirty = dirty }
            writeStamp project stamp
            ignoreIndex project cfg.Provider |> ignore
            Ok stamp
    with ex -> Error ex.Message

type Freshness =
    | Off
    | NoProvider of string
    | NotBuilt
    | Built of Stamp * head: string option * stale: bool

let status (project: string) (cfg: Config) : Freshness =
    if cfg.Provider = "none" then Off
    else
        match resolveProvider project cfg with
        | Error why -> NoProvider why
        | Ok _ ->
            match readStamp project with
            | None -> NotBuilt
            | Some s ->
                let head = headOf project
                Built(s, head, (head <> Some s.Commit || s.Provider <> cfg.Provider))

let private shown (path: string) = path.Replace('\\', '/')

let private scoreText (x: float) = x.ToString("0.00", Globalization.CultureInfo.InvariantCulture)

// ---------------------------------------------------------------------------
// Search: parsing the provider's JSON, leads
// ---------------------------------------------------------------------------

type Hit = { Path: string; Line: int; EndLine: int; Score: float option }

let private pick (o: JsonObject) (keys: string list) : JsonNode option =
    keys |> List.tryPick (fun k -> match o[k] with null -> None | n -> Some n)

let private asText (n: JsonNode) : string =
    match n with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> s | _ -> v.ToJsonString().Trim('"'))
    | _ -> ""

let private asInt (n: JsonNode option) : int =
    match n with
    | Some x -> (match Int32.TryParse(asText x) with | true, v -> v | _ -> (match Double.TryParse(asText x, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with | true, d -> int d | _ -> 0))
    | None -> 0

/// The project-relative form of a hit path, or None when it leaves the project.
let relativeTo (project: string) (path: string) : string option =
    let p = path.Replace('\\', '/').Trim()
    let root = (Path.GetFullPath project).Replace('\\', '/').TrimEnd('/') + "/"
    let rel =
        if p.StartsWith(root, StringComparison.OrdinalIgnoreCase) then p.Substring root.Length
        elif p.StartsWith "./" then p.Substring 2
        else p
    if rel = "" || rel.StartsWith "/" || Regex.IsMatch(rel, @"^[A-Za-z]:") || rel.Split('/') |> Array.contains ".." then None else Some rel

let private hitOf (project: string) (o: JsonObject) : Hit option =
    let path = pick o [ "path"; "file"; "file_path"; "filePath"; "filepath"; "filename" ] |> Option.map asText |> Option.defaultValue ""
    match relativeTo project path with
    | None -> None
    | Some rel ->
        let line = asInt (pick o [ "start_line"; "startLine"; "line"; "line_start"; "line_number"; "lineStart" ])
        let endLine = asInt (pick o [ "end_line"; "endLine"; "line_end"; "lineEnd" ])
        let score =
            pick o [ "score"; "similarityScore"; "similarity"; "relevance" ]
            |> Option.bind (fun n -> match Double.TryParse(asText n, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with | true, d -> Some d | _ -> None)
        Some { Path = rel; Line = (if line < 1 then 1 else line); EndLine = endLine; Score = score }

/// The text an mcp-codebase-search answer carries: the `content[].text` of the JSON-RPC response with id 2.
let private unwrapMcp (text: string) : string =
    let lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    let fromLine (l: string) =
        try
            match JsonNode.Parse l with
            | :? JsonObject as o when (match o["id"] with null -> false | n -> asText n = "2") ->
                match o["result"] with
                | :? JsonObject as r ->
                    match r["content"] with
                    | :? JsonArray as c -> c |> Seq.tryPick (fun x -> match x with :? JsonObject as co -> (match co["text"] with null -> None | t -> Some(asText t)) | _ -> None)
                    | _ -> None
                | _ -> None
            | _ -> None
        with _ -> None
    match lines |> Array.tryPick fromLine with
    | Some t -> t
    | None -> text

/// Hits of a provider answer: tolerant (an array of objects, or an object holding one, as `results` or `hits`).
let parseHits (project: string) (text: string) : Result<Hit list, string> =
    let body = unwrapMcp text
    let start = body.IndexOfAny [| '{'; '[' |]
    if start < 0 then Error "no JSON in the answer"
    else
        try
            let rec find (n: JsonNode) : Hit list option =
                match n with
                | :? JsonArray as a when a.Count = 0 -> Some []
                | :? JsonArray as a when (a[0] :? JsonObject) -> Some(a |> Seq.choose (fun x -> match x with :? JsonObject as o -> hitOf project o | _ -> None) |> Seq.toList)
                | :? JsonObject as o ->
                    match [ "results"; "hits"; "matches"; "items" ] |> List.tryPick (fun k -> match o[k] with :? JsonArray as a -> find a | _ -> None) with
                    | Some r -> Some r
                    | None -> o |> Seq.tryPick (fun kv -> match kv.Value with :? JsonObject as inner -> find inner | _ -> None)
                | _ -> None
            match find (JsonNode.Parse(body.Substring start, documentOptions = JsonDocumentOptions(AllowTrailingCommas = true))) with
            | Some hits -> Ok hits
            | None -> Ok []
        with ex -> Error $"unreadable JSON: {ex.Message}"

let private mcpRequest (tool: string) (args: JsonObject) : string =
    let msg (id: int option) (m: string) (p: JsonObject) =
        let o = JsonObject()
        o["jsonrpc"] <- JsonValue.Create "2.0"
        id |> Option.iter (fun i -> o["id"] <- JsonValue.Create i)
        o["method"] <- JsonValue.Create m
        o["params"] <- p
        o.ToJsonString()
    let init = JsonObject()
    init["protocolVersion"] <- JsonValue.Create "2024-11-05"
    init["capabilities"] <- JsonObject()
    let ci = JsonObject()
    ci["name"] <- JsonValue.Create "reins"
    ci["version"] <- JsonValue.Create "1"
    init["clientInfo"] <- ci
    let call = JsonObject()
    call["name"] <- JsonValue.Create tool
    call["arguments"] <- args
    String.Join("\n", [ msg (Some 1) "initialize" init; msg None "notifications/initialized" (JsonObject()); msg (Some 2) "tools/call" call ]) + "\n"

let private searchRequest (name: string) (query: string) (limit: int) : string =
    let args = JsonObject()
    args["query"] <- JsonValue.Create query
    args["codebaseName"] <- JsonValue.Create name
    args["maxResults"] <- JsonValue.Create limit
    mcpRequest "search_codebases" args

/// The read-only `list_codebases` call: which codebases the provider has ingested (name, path, timestamps).
let private listRequest () : string = mcpRequest "list_codebases" (JsonObject())

/// Runs one search through the guarded argv. Needs a provider that resolves; the caller checks freshness.
let search (project: string) (cfg: Config) (p: Provider) (query: string) (limit: int) : Result<Hit list, string> =
    let q = query.Replace('\r', ' ').Replace('\n', ' ').Trim()
    let q = if q.Length > 400 then q.Substring(0, 400) else q
    if q = "" then Ok []
    else
        let limit = max 1 (min 50 limit)
        let code, out =
            if cfg.Provider = codesearchName then
                p.Run [ "codesearch"; "-q"; "search"; "--json"; "--max-results"; string limit; "--create-index=false"; "--"; q ] None 120_000
            else
                let name = (match readStamp project with Some s when s.Name <> "" -> s.Name | _ -> indexName project)
                p.Run [ "mcp-codebase-search" ] (Some(searchRequest name q limit)) 120_000
        match code with
        | Some 0 -> parseHits project out |> Result.map (List.distinctBy (fun h -> h.Path, h.Line) >> List.truncate limit)
        | c -> Error $"{cfg.Provider} search failed (exit {exitText c})"

// ---------------------------------------------------------------------------
// Leads for the briefs
// ---------------------------------------------------------------------------

/// What the semantic layer gave one brief. `State`: off | fresh | stale | unavailable | not-built | error.
type Leads =
    { Provider: string
      State: string
      Model: string
      Items: CodeMap.Candidate list
      Note: string option }

let private leadsOff = { Provider = "none"; State = "off"; Model = ""; Items = []; Note = None }

/// Semantic candidates for a query: only from a FRESH index (built at HEAD by the chosen provider). Never raises, never blocks.
/// Each is a lead (`Kind = "semantic"`): a path and a line, no symbol.
let leads (project: string) (query: string) (limit: int) : Leads =
    let cfg = readConfig project
    if cfg.Provider = "none" then leadsOff
    else
        try
            let degraded (state: string) (why: string) = { Provider = cfg.Provider; State = state; Model = ""; Items = []; Note = Some why }
            match status project cfg with
            | Off -> leadsOff
            | NoProvider why -> degraded "unavailable" $"semantic {cfg.Provider} is unavailable ({why}); no semantic leads"
            | NotBuilt -> degraded "not-built" $"semantic {cfg.Provider} index not built here (run `reins semantic status` to detect an index built elsewhere, or `reins semantic build --print` for the command); no semantic leads"
            | Built(s, _, true) -> { degraded "stale" $"semantic {cfg.Provider} index is STALE (built for another commit); no semantic leads" with Model = s.Model }
            | Built(s, _, false) ->
                match resolveProvider project cfg with
                | Error why -> degraded "unavailable" why
                | Ok p ->
                    match search project cfg p query limit with
                    | Error e -> { degraded "error" $"semantic {cfg.Provider} search failed ({e}); no semantic leads" with Model = s.Model }
                    | Ok hits ->
                        let items =
                            hits
                            |> List.map (fun h ->
                                let score = match h.Score with Some x -> ", score " + scoreText x | None -> ""
                                ({ Path = h.Path; Symbol = ""; Kind = "semantic"; Line = string h.Line; Why = $"lead only{score}: confirm with an exact search" }: CodeMap.Candidate))
                        { Provider = cfg.Provider; State = "fresh"; Model = s.Model; Items = items; Note = reposNote project }
        with ex -> { Provider = cfg.Provider; State = "error"; Model = ""; Items = []; Note = Some $"semantic error: {ex.Message}; no semantic leads" }

/// The label of a leads state for the brief and the report.
let stateLabel (l: Leads) : string option =
    match l.State with
    | "off" -> None
    | "fresh" -> Some("[semantic] " + l.Provider + ", fresh" + (if l.Model <> "" then ", model " + l.Model else "") + (match l.Note with Some n -> "; " + n | None -> ""))
    | other -> Some(defaultArg l.Note $"semantic {l.Provider}: {other}")

/// Merge the leads into the full-text candidates of a reuse check: the full-text candidates keep the first slots, the leads
/// take the rest, at least one slot when there are leads, at most half. A path already listed is not repeated.
let mergeReuse (l: Leads) (set: CodeMap.CandidateSet) (max: int) : CodeMap.CandidateSet =
    match stateLabel l with
    | None -> set
    | Some label ->
        let note = match set.Note with Some n -> Some(n + "; " + label) | None -> Some label
        let listed = set.Items |> List.map (fun c -> c.Path) |> Set.ofList
        let fresh = l.Items |> List.filter (fun c -> not (listed.Contains c.Path))
        let slots = if fresh.IsEmpty then 0 else Math.Max(1, Math.Min(fresh.Length, max / 2))
        let text = List.truncate (max - slots) set.Items
        let sem = List.truncate (max - text.Length) fresh
        { set with Items = text @ sem; Found = set.Found + fresh.Length; Note = note }

// ---------------------------------------------------------------------------
// An index that already exists (read-only detection) and the manual build command
// ---------------------------------------------------------------------------

type IndexState =
    | Fresh
    | Stale
    | ExistsUnknown
    | Absent

let stateText (s: IndexState) =
    match s with
    | Fresh -> "fresh"
    | Stale -> "stale"
    | ExistsUnknown -> "exists, freshness unknown"
    | Absent -> "absent"

let stateKey (s: IndexState) =
    match s with
    | Fresh -> "fresh"
    | Stale -> "stale"
    | ExistsUnknown -> "exists-unknown"
    | Absent -> "absent"

/// What the provider's own read calls say about this project. `Basis` says what the verdict rests on.
/// `FromProvider`: fresh by the provider's timestamp while the reins stamp is missing or older (the stamp is then written).
type Detection =
    { State: IndexState
      Basis: string
      IndexName: string
      IndexedAt: DateTimeOffset option
      IndexModel: string
      Head: string option
      LastChange: DateTimeOffset option
      TreeDirty: bool
      StampCommit: string option
      FromProvider: bool
      Notes: string list }

let private isoUtc (t: DateTimeOffset) = t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")

let private parseTime (text: string) : DateTimeOffset option =
    match DateTimeOffset.TryParse(text, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AssumeUniversal) with
    | true, t -> Some t
    | _ -> None

let private jsonString (o: JsonObject) (key: string) : string =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, x -> x | _ -> v.ToJsonString().Trim('"'))
    | _ -> ""

let private porcelainRx = Regex(@"^\s*[MADRCUT?!]{1,2}\s+(.+)$", RegexOptions.Compiled)

/// The last change to tracked files: the HEAD commit time, or the write time of a tracked file with uncommitted changes, whichever is later.
let private lastChangeIn (folder: string) (git: string list -> string option) : DateTimeOffset option * bool =
    let commitTime =
        git [ "log"; "-1"; "--format=%ct" ]
        |> Option.bind (fun o -> match Int64.TryParse(o.Trim()) with | true, sec -> Some(DateTimeOffset.FromUnixTimeSeconds sec) | _ -> None)
    let changed =
        match git [ "status"; "--porcelain"; "-uno" ] with
        | Some o ->
            o.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            |> Array.choose (fun l ->
                let m = porcelainRx.Match(l.TrimEnd('\r'))
                if not m.Success then None
                else
                    let rest = m.Groups[1].Value
                    let path = (match rest.LastIndexOf " -> " with | -1 -> rest | i -> rest.Substring(i + 4)).Trim('"')
                    let full = Path.Combine(folder, path)
                    Some(if File.Exists full then Some(DateTimeOffset(File.GetLastWriteTimeUtc full, TimeSpan.Zero)) else None))
            |> Array.toList
        | None -> []
    let times = (commitTime :: changed) |> List.choose id
    (if times.IsEmpty then None else Some(List.max times)), not changed.IsEmpty

/// With a repo table the last change of all listed repos and the workspace itself.
let private lastChange (project: string) : DateTimeOffset option * bool =
    let read = lastChangeIn project (rootGit project) :: [ for r in Repos.listed project -> lastChangeIn (Repos.folderOf project r) (repoGit project r) ]
    let times = read |> List.choose fst
    (if times.IsEmpty then None else Some(List.max times)), read |> List.exists snd

type private Found = { FName: string; FAt: DateTimeOffset option; FModel: string; FPartial: bool }

/// codesearch: `.codesearch.db/` in the project, its own `metadata.json` (indexed_at, model_name, partial), confirmed by `stats`.
let private findCodesearch (project: string) (p: Provider) : Found option =
    let db = Path.Combine(project, ".codesearch.db")
    if not (Directory.Exists db) then None
    else
        let _, statsOut = p.Run [ "codesearch"; "-q"; "stats" ] None 30_000
        if statsOut.Contains "No database found" then None
        else
            let meta = Path.Combine(db, "metadata.json")
            let at, model, partial =
                try
                    match JsonNode.Parse(File.ReadAllText meta) with
                    | :? JsonObject as o ->
                        parseTime (jsonString o "indexed_at"), jsonString o "model_name",
                        (match o["partial"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false)
                    | _ -> None, "", false
                with _ -> None, "", false
            Some { FName = ""; FAt = at; FModel = model; FPartial = partial }

let private samePath (a: string) (b: string) =
    let n (x: string) = x.Replace('\\', '/').TrimEnd('/')
    String.Equals(n a, n b, if OperatingSystem.IsLinux() then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase)

/// mcp-codebase-search: `list_codebases` over stdio, matched to this project by path first, then by name (the reins stamp name or the worktree name).
let private findMcp (project: string) (p: Provider) (stampName: string option) : Result<Found option, string> =
    match p.Run [ "mcp-codebase-search" ] (Some(listRequest ())) 60_000 with
    | Some 0, out ->
        try
            let body = unwrapMcp out
            let start = body.IndexOf '{'
            if start < 0 then Error "list_codebases gave no JSON"
            else
                let entries =
                    match JsonNode.Parse(body.Substring start) with
                    | :? JsonObject as o -> (match o["codebases"] with :? JsonArray as a -> a |> Seq.choose (fun x -> match x with :? JsonObject as e -> Some e | _ -> None) |> Seq.toList | _ -> [])
                    | _ -> []
                let full = Path.GetFullPath project
                let names = [ yield indexName project; yield! Option.toList stampName ]
                let byPath = entries |> List.tryFind (fun e -> jsonString e "path" <> "" && samePath (jsonString e "path") full)
                let byName = entries |> List.tryFind (fun e -> List.contains (jsonString e "name") names)
                match (match byPath with Some e -> Some e | None -> byName) with
                | None -> Ok None
                | Some e ->
                    let times = [ jsonString e "lastIngested"; jsonString e "lastRescanChangedAt" ] |> List.choose (fun t -> if t = "" then None else parseTime t)
                    Ok(Some { FName = jsonString e "name"; FAt = (if times.IsEmpty then None else Some(List.max times)); FModel = ""; FPartial = false })
        with ex -> Error $"list_codebases unreadable: {ex.Message}"
    | c, _ -> Error("list_codebases failed (exit " + exitText c + ")")

/// Read-only: what exists for this project at the provider, and whether it is fresh. Never builds, never writes (see `syncStamp`).
let detect (project: string) (cfg: Config) (p: Provider) : Detection =
    let head = headOf project
    let change, dirty = lastChange project
    let stamp = readStamp project |> Option.filter (fun s -> s.Provider = cfg.Provider)
    let none : Detection =
        { State = Absent; Basis = ""; IndexName = indexName project; IndexedAt = None; IndexModel = ""; Head = head; LastChange = change
          TreeDirty = dirty; StampCommit = stamp |> Option.map (fun s -> s.Commit); FromProvider = false; Notes = Option.toList (reposNote project) }
    let found, readNote =
        if cfg.Provider = codesearchName then findCodesearch project p, None
        else
            match findMcp project p (stamp |> Option.map (fun s -> s.Name)) with
            | Ok f -> f, None
            | Error e -> None, Some e
    match found, readNote with
    | None, Some why ->
        // the provider could not be asked: say so; a reins stamp is the only trace
        match stamp with
        | Some s -> { none with State = ExistsUnknown; Basis = $"only the reins stamp (commit {s.Commit}); the provider's list could not be read: {why}" }
        | None -> { none with State = Absent; Basis = $"the provider's list could not be read: {why}" }
    | None, None ->
        let where = if cfg.Provider = codesearchName then "no .codesearch.db in the project (or `codesearch stats` finds no database)" else "list_codebases has no codebase with this project's path or name"
        { none with Basis = where; Notes = none.Notes @ (if stamp.IsSome then [ "a reins stamp exists but the index is gone; it is ignored" ] else []) }
    | Some f, _ ->
        let name = if f.FName <> "" then f.FName else none.IndexName
        let model = if f.FModel <> "" then f.FModel else (match stamp with Some s -> s.Model | None -> "")
        let withIdx (st: IndexState) (basis: string) (fromProvider: bool) : Detection =
            { none with State = st; Basis = basis; IndexName = name; IndexedAt = f.FAt; IndexModel = model; FromProvider = fromProvider }
        let providerWord = if cfg.Provider = codesearchName then ".codesearch.db/metadata.json indexed_at" else "list_codebases lastIngested"
        let stampFresh = (match stamp, head with | Some s, Some h -> s.Commit = h && s.Name = name | _ -> false)
        if f.FPartial then withIdx Stale "the provider marks the index as partial (.codesearch.db/metadata.json)" false
        elif stampFresh then withIdx Fresh $"reins stamp: built at HEAD {head.Value}" false
        else
            match f.FAt, change with
            | Some t, Some lc when t >= lc -> withIdx Fresh $"provider timestamp: {providerWord} {isoUtc t} is not older than the last change to tracked files {isoUtc lc}" true
            | Some t, Some lc -> withIdx Stale $"provider timestamp: {providerWord} {isoUtc t} is older than the last change to tracked files {isoUtc lc}" false
            | _ ->
                match stamp with
                | Some s -> withIdx Stale ("reins stamp: built at commit " + s.Commit + ", HEAD is " + defaultArg head "unknown") false
                | None -> withIdx ExistsUnknown "the index exists but neither the provider nor a reins stamp gives a time or commit" false

/// After an index built outside `reins semantic build` was found fresh by the provider's timestamp, the reins stamp is written from
/// that check (commit = HEAD), so `step next` can use the leads. Returns the lines to show. Writes nothing for any other state.
let syncStamp (project: string) (cfg: Config) (p: Provider) (d: Detection) : string list =
    match d.State, d.Head with
    | Fresh, Some head when d.FromProvider ->
        let stamp : Stamp =
            { Commit = head
              Provider = cfg.Provider
              ProviderVersion = defaultArg (p.Version()) ""
              Model = d.IndexModel
              BuiltAt = (match d.IndexedAt with Some t -> isoUtc t | None -> DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
              Name = d.IndexName
              Dirty = d.TreeDirty }
        writeStamp project stamp
        $"reins stamp: written from this check (the index was built outside `reins semantic build`; commit {head})" :: ignoreIndex project cfg.Provider
    | _ -> []

type OsKind =
    | Windows
    | MacOs
    | Linux

let osName (o: OsKind) = match o with Windows -> "windows" | MacOs -> "macos" | Linux -> "linux"
let currentOs () = if OperatingSystem.IsWindows() then Windows elif OperatingSystem.IsMacOS() then MacOs else Linux

/// What the human runs, for one OS: the shell, the lines (a `cd` into the project, then the provider's own command), and notes.
type BuildCommand = { Os: OsKind; Shell: string; Directory: string; Lines: string list; Notes: string list }

let private quoteFor (os: OsKind) (text: string) =
    match os with
    | Windows -> "'" + text.Replace("'", "''") + "'"
    | _ -> "'" + text.Replace("'", "'\\''") + "'"

/// The exact command of a manual build. `existing`: the name of an index of this project that already exists (mcp-codebase-search:
/// the build then rescans that codebase). The path is shown with `/` on every OS. Runs nothing.
let buildCommand (os: OsKind) (project: string) (cfg: Config) (existing: string option) : BuildCommand =
    let dir = (Path.GetFullPath project).Replace('\\', '/')
    let dir = if dir.Length > 1 then dir.TrimEnd('/') else dir
    let cd = match os with Windows -> "Set-Location -LiteralPath " + quoteFor os dir | _ -> "cd " + quoteFor os dir
    let shell = match os with Windows -> "PowerShell" | _ -> "sh (bash or zsh)"
    let cmd, notes =
        if cfg.Provider = codesearchName then
            "codesearch -q index .",
            [ "The index goes to `.codesearch.db/` in the project; `reins semantic status` adds it to .gitignore once it confirms the build." ]
        else
            let name = defaultArg existing (indexName project)
            let rescan = if existing.IsSome then " --rescan" else ""
            $"mcp-codebase-ingest --path {quoteFor os dir} --name {name}{rescan}",
            [ "The index lives in the provider's own folder under your home; nothing is written to the project." ]
    let common =
        [ "A large project can take more than 8 minutes and 3 GB of memory or more (measured with codesearch on a large repository)."
          "Run it yourself in your own terminal: there is no time limit (Ctrl+C stops it); `reins semantic build` has none either."
          "When it has finished, run `reins semantic status` to confirm." ]
    { Os = os; Shell = shell; Directory = dir; Lines = [ cd; cmd ]; Notes = notes @ common }

let printLines (b: BuildCommand) (provider: string) : string list =
    [ yield $"semantic build for {provider}: run these lines in your own terminal ({b.Shell}, {osName b.Os}); reins runs nothing here"
      for l in b.Lines do yield "  " + l
      for n in b.Notes do yield "note: " + n ]

let private printJson (b: BuildCommand) (provider: string) : string =
    let o = JsonObject()
    o["provider"] <- JsonValue.Create provider
    o["os"] <- JsonValue.Create(osName b.Os)
    o["shell"] <- JsonValue.Create b.Shell
    o["directory"] <- JsonValue.Create b.Directory
    let a = JsonArray()
    for l in b.Lines do a.Add(JsonValue.Create l)
    o["commands"] <- a
    let n = JsonArray()
    for l in b.Notes do n.Add(JsonValue.Create l)
    o["notes"] <- n
    o["runs_nothing"] <- JsonValue.Create true
    o.ToJsonString(JsonSerializerOptions(WriteIndented = true))

/// The setup agent's branch for a state: fresh skips the build; every other state shows the printed command to the human.
let setupAction (s: IndexState) : string * string =
    match s with
    | Fresh -> "skip-existing", "reins setup record --step semantic-build --answer skip-existing"
    | _ -> "manual-build", "reins semantic build --print"

let private statusJson (project: string) (cfg: Config) (kind: string) (why: string) (d: Detection option) (written: bool) : string =
    let o = JsonObject()
    o["provider"] <- JsonValue.Create cfg.Provider
    o["state"] <- JsonValue.Create(match d with Some x -> stateKey x.State | None -> kind)
    match d with
    | None -> if why <> "" then o["reason"] <- JsonValue.Create why
    | Some x ->
        o["state_text"] <- JsonValue.Create(stateText x.State)
        o["basis"] <- JsonValue.Create x.Basis
        o["index_name"] <- JsonValue.Create x.IndexName
        x.IndexedAt |> Option.iter (fun t -> o["indexed_at"] <- JsonValue.Create(isoUtc t))
        if x.IndexModel <> "" then o["model"] <- JsonValue.Create x.IndexModel
        x.Head |> Option.iter (fun h -> o["head"] <- JsonValue.Create h)
        x.StampCommit |> Option.iter (fun c -> o["stamp_commit"] <- JsonValue.Create c)
        x.LastChange |> Option.iter (fun t -> o["last_change"] <- JsonValue.Create(isoUtc t))
        o["stamp_written"] <- JsonValue.Create written
        let action, cmd = setupAction x.State
        o["setup_action"] <- JsonValue.Create action
        o["next"] <- JsonValue.Create cmd
        let n = JsonArray()
        for l in x.Notes do n.Add(JsonValue.Create l)
        o["notes"] <- n
    o.ToJsonString(JsonSerializerOptions(WriteIndented = true))

/// `semantic status`: read-only against the provider; the only write is the reins stamp of an index built outside reins that is fresh.
let statusRun (project: string) (cfg: Config) (json: bool) (out: TextWriter) : int =
    let emit (kind: string) (lines: string list) (why: string) =
        if json then out.WriteLine(statusJson project cfg kind why None false)
        else for l in lines do out.WriteLine l
        0
    if cfg.Provider = "none" then
        emit "off" [ "semantic: none (default): no semantic layer; candidates are full-text only"; "choose: `reins semantic use codesearch|mcp-codebase-search`" ] "provider is none"
    else
        match resolveProvider project cfg with
        | Error why ->
            emit "unavailable" [ $"semantic provider: {cfg.Provider}"; $"semantic: unavailable ({why}); candidates are full-text only (DEGRADED: no semantic leads)" ] why
        | Ok p ->
            let d = detect project cfg p
            let extra = syncStamp project cfg p d
            if json then out.WriteLine(statusJson project cfg "" "" (Some d) (not extra.IsEmpty))
            else
                let version = defaultArg (p.Version()) ""
                out.WriteLine(($"semantic provider: {cfg.Provider} {version}").TrimEnd())
                out.WriteLine $"semantic index: {stateText d.State}"
                out.WriteLine $"basis: {d.Basis}"
                if cfg.Provider = mcpName && d.State <> Absent then out.WriteLine $"index name: {d.IndexName}"
                d.IndexedAt |> Option.iter (fun t -> out.WriteLine $"indexed at: {isoUtc t} (by the provider)")
                if d.State <> Absent then out.WriteLine("semantic model: " + (if d.IndexModel = "" then "not reported by the provider (default model)" else d.IndexModel))
                out.WriteLine("head commit: " + defaultArg d.Head "unknown")
                d.LastChange |> Option.iter (fun t -> out.WriteLine $"last change to tracked files: {isoUtc t}")
                for n in d.Notes do out.WriteLine $"note: {n}"
                for l in extra do out.WriteLine l
                match d.State with
                | Fresh -> out.WriteLine "next: nothing to build; leads come from this index"
                | Stale -> out.WriteLine "next: the index is older than the project: `reins semantic build --print` shows the command for you to run in your own terminal, then `reins semantic status` again"
                | ExistsUnknown -> out.WriteLine "next: freshness cannot be read: `reins semantic build --print` shows the command for you to run if you want a rebuild, then `reins semantic status` again"
                | Absent -> out.WriteLine "next: `reins semantic build --print` shows the command for you to run in your own terminal, then `reins semantic status` again"
            0

// ---------------------------------------------------------------------------
// CLI: reins semantic build | status | search <query> [--limit N] [--json] | use <provider>
// ---------------------------------------------------------------------------

let private usage = "usage: reins semantic build [--print [--os windows|macos|linux] [--json]] | status [--json] | coverage | use none|codesearch|mcp-codebase-search | search <query> [--limit N] [--json] [--target DIR]"

let private jsonLines (items: Hit list) (model: string) (provider: string) : string =
    let o = JsonObject()
    o["provider"] <- JsonValue.Create provider
    o["model"] <- JsonValue.Create model
    o["lead_only"] <- JsonValue.Create true
    let a = JsonArray()
    for h in items do
        let x = JsonObject()
        x["path"] <- JsonValue.Create h.Path
        x["line"] <- JsonValue.Create h.Line
        h.Score |> Option.iter (fun s -> x["score"] <- JsonValue.Create s)
        a.Add x
    o["hits"] <- a
    o.ToJsonString(JsonSerializerOptions(WriteIndented = true))

/// `reins semantic ...` (the caller resolves the project). Exit 0 with no provider.
let runCli (project: string) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let cfg, problems = readConfigChecked project
    for pr in problems do err.WriteLine $"WARN {pr}"
    match args with
    | "status" :: rest when rest = [] || rest = [ "--json" ] ->
        let json = (rest = [ "--json" ])
        let code = statusRun project cfg json out
        if not json then for l in coverageLines project cfg.Provider do out.WriteLine l
        code
    | [ "coverage" ] ->
        let langs = CodeMap.projectLanguages project
        out.WriteLine("project languages: " + (if langs.IsEmpty then "none recognised" else String.Join(", ", langs |> List.map (fun (l, n) -> $"{l} ({n})"))))
        for name in providerNames |> List.filter (fun n -> n <> "none") do
            out.WriteLine(name + ":")
            match coverageLines project name with
            | [] -> out.WriteLine "  no language gap known for this project"
            | ls -> for l in ls do out.WriteLine("  " + l)
        0
    | [ "use"; name ] ->
        match setProvider project name with
        | Ok() ->
            out.WriteLine $"semantic: code_intel.semantic.provider is now {name}. {describe name}"
            for l in coverageLines project name do out.WriteLine l
            0
        | Error e ->
            err.WriteLine $"ERROR semantic use: {e}"
            1
    | "build" :: rest when List.contains "--print" rest ->
        let rec parse (xs: string list) (os: OsKind) (json: bool) : (OsKind * bool) option =
            match xs with
            | [] -> Some(os, json)
            | "--print" :: r -> parse r os json
            | "--json" :: r -> parse r os true
            | "--os" :: v :: r ->
                (match v with
                 | "windows" -> parse r Windows json
                 | "macos" -> parse r MacOs json
                 | "linux" -> parse r Linux json
                 | _ -> None)
            | _ -> None
        match parse rest (currentOs ()) false with
        | None ->
            err.WriteLine usage
            2
        | Some(os, json) ->
            if cfg.Provider = "none" then
                out.WriteLine "semantic: nothing to print: code_intel.semantic.provider is none"
                0
            else
                // read-only: an index of this project that already exists (its name, for a rescan) is looked up through the provider's list
                let existing =
                    match resolveProvider project cfg with
                    | Ok p when cfg.Provider = mcpName ->
                        let d = detect project cfg p
                        if d.State = Absent then None else Some d.IndexName
                    | _ -> None
                let b = buildCommand os project cfg existing
                if json then out.WriteLine(printJson b cfg.Provider)
                else for l in printLines b cfg.Provider do out.WriteLine l
                0
    | [ "build" ] ->
        match resolveProvider project cfg with
        | Error why ->
            out.WriteLine $"semantic: nothing built: {why}"
            0
        | Ok p ->
            err.WriteLine $"semantic: building with {cfg.Provider}; there is no time limit, Ctrl+C stops it (a large project can take more than 8 minutes and 3 GB of memory)"
            let started = DateTime.UtcNow
            // a line a minute, so a quiet provider does not look hung
            use beat =
                new Threading.Timer(
                    (fun _ -> lock err (fun () -> err.WriteLine $"semantic: still running ({int (DateTime.UtcNow - started).TotalMinutes} min); Ctrl+C stops it")),
                    null, 60_000, 60_000)
            match build project cfg p with
            | Ok s ->
                let model = if s.Model = "" then "model not reported (provider default)" else $"model {s.Model}"
                out.WriteLine(($"semantic: built at {s.Commit} with {s.Provider} {s.ProviderVersion}; {model}").Replace("  ", " "))
                for l in ignoreIndex project cfg.Provider do out.WriteLine l
                0
            | Error e ->
                err.WriteLine $"ERROR semantic build: {e}"
                1
    | "search" :: rest ->
        let rec parse (xs: string list) (words: string list) (limit: int) (json: bool) =
            match xs with
            | "--limit" :: n :: r -> (match Int32.TryParse n with | true, v when v >= 1 && v <= 50 -> parse r words v json | _ -> None)
            | "--json" :: r -> parse r words limit true
            | w :: r -> parse r (w :: words) limit json
            | [] -> Some(String.Join(" ", List.rev words), limit, json)
        match parse rest [] 10 false with
        | None | Some("", _, _) ->
            err.WriteLine usage
            2
        | Some(query, limit, json) ->
            match status project cfg with
            | Off ->
                out.WriteLine "semantic: none: no semantic layer chosen"
                0
            | NoProvider why ->
                out.WriteLine $"semantic: unavailable: {why}"
                0
            | NotBuilt ->
                out.WriteLine "semantic: index not built (run `reins semantic build`)"
                0
            | Built(s, _, stale) ->
                match resolveProvider project cfg with
                | Error why ->
                    out.WriteLine $"semantic: unavailable: {why}"
                    0
                | Ok p ->
                    match search project cfg p query limit with
                    | Error e ->
                        err.WriteLine $"ERROR semantic search: {e}"
                        1
                    | Ok hits ->
                        if json then out.WriteLine(jsonLines hits s.Model s.Provider)
                        else
                            let staleText = if stale then " (STALE index)" else ""
                            out.WriteLine $"semantic leads from {s.Provider}{staleText}: leads only, confirm each with an exact file:line before citing it"
                            for h in hits do
                                let score = match h.Score with Some x -> " score " + scoreText x | None -> ""
                                out.WriteLine $"[semantic] {shown h.Path}:{h.Line}{score}"
                            if hits.IsEmpty then out.WriteLine "(no hits)"
                        0
    | _ ->
        err.WriteLine usage
        2
