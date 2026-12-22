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

/// `BuildTimeoutMinutes`: `code_intel.semantic.build_timeout_minutes` (default 10, 1..120).
type Config = { Provider: string; BuildTimeoutMinutes: int }

let defaultBuildTimeoutMinutes = 10

let readConfigChecked (project: string) : Config * string list =
    let none = { Provider = "none"; BuildTimeoutMinutes = defaultBuildTimeoutMinutes }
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
        let minutes, minutesProblems =
            match s["build_timeout_minutes"] with
            | null -> defaultBuildTimeoutMinutes, []
            | :? JsonValue as v ->
                match v.TryGetValue<int>() with
                | true, m when m >= 1 && m <= 120 -> m, []
                | _ -> defaultBuildTimeoutMinutes, [ "code_intel.semantic.build_timeout_minutes must be a whole number from 1 to 120; using " + string defaultBuildTimeoutMinutes ]
            | _ -> defaultBuildTimeoutMinutes, [ "code_intel.semantic.build_timeout_minutes must be a number; using " + string defaultBuildTimeoutMinutes ]
        let none = { none with BuildTimeoutMinutes = minutes }
        match s["provider"] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, p when List.contains (p.Trim()) providerNames -> { none with Provider = p.Trim() }, minutesProblems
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
        | None -> Error "pipeline.manifest.json not found or not valid JSON (run `reins install` first)"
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
            let err = p.StandardError.ReadToEndAsync()
            (match stdin with
             | Some text -> (try p.StandardInput.Write text; p.StandardInput.Flush() with _ -> ())
             | None -> (try p.StandardInput.Close() with _ -> ()))
            let reader =
                Threading.Tasks.Task.Run(fun () ->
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

/// A build that did not finish in the manifest's limit: stopped, labelled, with the next command (never a hang).
let private timeoutText (cfg: Config) (what: string) : string =
    $"{what} did not finish within {cfg.BuildTimeoutMinutes} minutes and was stopped (limit: code_intel.semantic.build_timeout_minutes in pipeline.manifest.json). The index was not recorded, so the semantic layer stays off (no leads). Next: raise the limit and run `reins semantic build` again, or `reins semantic use none`."

let build (project: string) (cfg: Config) (p: Provider) : Result<Stamp, string> =
    try
        let limitMs = cfg.BuildTimeoutMinutes * 60_000
        let head = CodeMap.headCommit project |> Option.defaultValue "unknown"
        let dirty = (match Tools.resolveExecutable "git" with
                     | Some g -> (match Tools.runArgvStdout g [ "status"; "--porcelain"; "-uno" ] project 15_000 with | Some 0, o -> o.Trim() <> "" | _ -> false)
                     | None -> false)
        let name = indexName project
        let result =
            if cfg.Provider = codesearchName then
                match p.Run [ "codesearch"; "-q"; "index"; "." ] None limitMs with
                | Some 0, out -> Ok(modelOf out)
                | None, _ -> Error(timeoutText cfg "codesearch index")
                | code, _ -> Error $"codesearch index failed (exit {exitText code})"
            else
                let rescan = (match readStamp project with Some s -> s.Provider = mcpName && s.Name = name | None -> false)
                let argv = [ "mcp-codebase-ingest"; "--path"; project; "--name"; name ] @ (if rescan then [ "--rescan" ] else [])
                match p.Run argv None limitMs with
                | Some 0, out -> Ok(modelOf out)
                | None, _ -> Error(timeoutText cfg "mcp-codebase-ingest")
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
                let head = CodeMap.headCommit project
                Built(s, head, (head <> Some s.Commit || s.Provider <> cfg.Provider))

let private shown (path: string) = path.Replace('\\', '/')

let private scoreText (x: float) = x.ToString("0.00", Globalization.CultureInfo.InvariantCulture)

let statusLines (project: string) (cfg: Config) : string list =
    match status project cfg with
    | Off -> [ "semantic: none (default): no semantic layer; candidates are full-text only"; "choose: `reins semantic use codesearch|mcp-codebase-search`" ]
    | NoProvider why -> [ $"semantic provider: {cfg.Provider}"; $"semantic: unavailable ({why}); candidates are full-text only (DEGRADED: no semantic leads)" ]
    | NotBuilt -> [ $"semantic provider: {cfg.Provider}"; "semantic: not built (run `reins semantic build`); candidates are full-text only" ]
    | Built(s, head, stale) ->
        [ $"semantic provider: {s.Provider} {s.ProviderVersion}".TrimEnd()
          "semantic model: " + (if s.Model = "" then "not reported by the provider (default model)" else s.Model)
          $"semantic commit: {s.Commit}" + (if s.Dirty then " (working tree had uncommitted changes)" else "")
          "head commit: " + defaultArg head "unknown"
          (if stale then "stale: the index was built at another commit or by another provider; leads are not used until `reins semantic build`"
           else "fresh: index commit equals HEAD") ]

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

let private searchRequest (name: string) (query: string) (limit: int) : string =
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
    let args = JsonObject()
    args["query"] <- JsonValue.Create query
    args["codebaseName"] <- JsonValue.Create name
    args["maxResults"] <- JsonValue.Create limit
    let call = JsonObject()
    call["name"] <- JsonValue.Create "search_codebases"
    call["arguments"] <- args
    String.Join("\n", [ msg (Some 1) "initialize" init; msg None "notifications/initialized" (JsonObject()); msg (Some 2) "tools/call" call ]) + "\n"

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
            | NotBuilt -> degraded "not-built" $"semantic {cfg.Provider} index not built (run `reins semantic build`); no semantic leads"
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
                        { Provider = cfg.Provider; State = "fresh"; Model = s.Model; Items = items; Note = None }
        with ex -> { Provider = cfg.Provider; State = "error"; Model = ""; Items = []; Note = Some $"semantic error: {ex.Message}; no semantic leads" }

/// The label of a leads state for the brief and the report.
let stateLabel (l: Leads) : string option =
    match l.State with
    | "off" -> None
    | "fresh" -> Some("[semantic] " + l.Provider + ", fresh" + (if l.Model <> "" then ", model " + l.Model else ""))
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
// CLI: reins semantic build | status | search <query> [--limit N] [--json] | use <provider>
// ---------------------------------------------------------------------------

let private usage = "usage: reins semantic build | status | coverage | use none|codesearch|mcp-codebase-search | search <query> [--limit N] [--json] [--target DIR]"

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
    | [ "status" ] ->
        for l in statusLines project cfg do out.WriteLine l
        for l in coverageLines project cfg.Provider do out.WriteLine l
        0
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
    | [ "build" ] ->
        match resolveProvider project cfg with
        | Error why ->
            out.WriteLine $"semantic: nothing built: {why}"
            0
        | Ok p ->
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
