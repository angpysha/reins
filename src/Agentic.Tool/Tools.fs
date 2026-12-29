module Agentic.Tool.Tools

// Tool requirements and `reins tools check` (spec 014 FR-066, FR-067, FR-073, FR-074;
// contracts/agent-step-and-cli.md "Tool check and enforcement").
//
// Requirements are data: `<catalog>/core/tools.yml`, then `<catalog>/packs/<enabled>/tools.yml`,
// then `<project>/.agents/tools.yml`; a later layer replaces a tool with the same `id`.
// Every external call is an argument list started directly (never through sh/bash/cmd/pwsh), with
// stdin closed and a time box, so a hanging or stdin-reading tool cannot hang reins.

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.PipelineHome
open Agentic.Tool.Lanes

type Need =
    | Required
    | Optional

let needName (n: Need) =
    match n with
    | Required -> "required"
    | Optional -> "optional"

type NeedRule =
    { Lanes: string list option
      Roles: string list option
      WorkKinds: string list option
      Need: Need }

type Probe =
    | Argv of string list * int
    | Builtin of string

type ToolReq =
    { Id: string
      Kind: string
      Layer: string option
      DefaultNeed: Need
      Rules: NeedRule list
      AppliesIf: (string * string) option
      Platforms: string list
      Version: (string list * string) option
      VersionRange: string option
      Probe: Probe option
      ProbeByHost: (string * Probe) list
      Fix: (string * string) list
      /// File the winning declaration came from (for messages).
      Source: string }

type Requirements =
    { Tools: ToolReq list
      SupportedPlatforms: string list
      FreshnessMinutes: int
      Errors: string list }

type Status =
    | Ok
    | NotInstalled
    | NotAvailableOnOs
    | VersionOutOfRange
    | ProbeFailed

let statusName (s: Status) =
    match s with
    | Ok -> "ok"
    | NotInstalled -> "not_installed"
    | NotAvailableOnOs -> "not_available_on_os"
    | VersionOutOfRange -> "version_out_of_range"
    | ProbeFailed -> "probe_failed"

type ToolResult =
    { Id: string
      Need: Need
      Status: Status
      Version: string option
      ProbeText: string option
      Fix: string option
      Platforms: string list
      Detail: string option }

type Context =
    { Lane: string option
      Role: string option
      WorkKind: string option }

let emptyContext = { Lane = None; Role = None; WorkKind = None }

let private versionTimeoutMs = 10_000
let private probeTimeoutMs = 15_000

// ---------------------------------------------------------------------------
// Platform and executable lookup (no shell)
// ---------------------------------------------------------------------------

let private isWindows () = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)

/// OS id in tools.yml terms: windows-x64, linux-x64, macos-arm64, … (arch from the OS, not the process).
let currentOs () : string =
    let os =
        if isWindows () then "windows"
        elif RuntimeInformation.IsOSPlatform(OSPlatform.OSX) then "macos"
        elif RuntimeInformation.IsOSPlatform(OSPlatform.Linux) then "linux"
        else "unknown"
    let arch =
        match RuntimeInformation.OSArchitecture with
        | Architecture.X64 -> "x64"
        | Architecture.Arm64 -> "arm64"
        | Architecture.X86 -> "x86"
        | Architecture.Arm -> "arm"
        | other -> (string other).ToLowerInvariant()
    $"{os}-{arch}"

let private isExecutableFile (path: string) =
    File.Exists(path)
    && (isWindows ()
        || (try
                let mode = File.GetUnixFileMode(path)
                mode &&& (UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute ||| UnixFileMode.OtherExecute)
                <> UnixFileMode.None
            with _ ->
                false))

/// Resolve a command name against PATH (and PATHEXT on Windows, so npm `.cmd` shims are found).
/// A name containing a directory separator is taken as a path.
let resolveExecutable (name: string) : string option =
    if String.IsNullOrWhiteSpace(name) then
        None
    elif name.IndexOfAny([| '/'; '\\' |]) >= 0 then
        let full = Path.GetFullPath(name)
        if isExecutableFile full then Some full else None
    else
        let pathVar =
            match Environment.GetEnvironmentVariable("PATH") with
            | null -> ""
            | v -> v
        let dirs =
            pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun d -> d.Trim().Trim('"'))
            |> Array.filter (fun d -> d <> "")
        let exts =
            if isWindows () then
                let pathExt =
                    match Environment.GetEnvironmentVariable("PATHEXT") with
                    | null -> ".COM;.EXE;.BAT;.CMD"
                    | v when String.IsNullOrWhiteSpace(v) -> ".COM;.EXE;.BAT;.CMD"
                    | v -> v
                let listed = pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries) |> Array.toList
                if Path.HasExtension(name) then "" :: listed else listed
            else
                [ "" ]
        dirs
        |> Seq.collect (fun d -> exts |> Seq.map (fun e -> Path.Combine(d, name + e)))
        |> Seq.tryFind isExecutableFile

type RunResult =
    { ExitCode: int option
      Output: string
      TimedOut: bool
      /// It ended, and what it wrote could not be read to the end: a child of it still holds the pipe. `Output` lacks it.
      Cut: bool
      StartError: string option }

/// What is said of `Cut` where the output decides something.
let cutWords = "what it wrote could not be read to the end, since a program it started still runs"

let private isGit (exe: string) : bool = (string (Path.GetFileNameWithoutExtension exe)).Equals("git", StringComparison.OrdinalIgnoreCase)

let private notFromHere = "NoDefaultCurrentDirectoryInExePath"

/// Windows looks for a program given by its bare name in the current folder first, where a repository may have put a git.exe of its
/// own; this variable ends that (its value is not looked at, so it says whose it is). Every program `reins` starts inherits it, but
/// for the engine: the `shell` steps of a lane are commands of the user, and one may name a script that lies in the project.
let startNothingFromHere () =
    if isNull (Environment.GetEnvironmentVariable notFromHere) then Environment.SetEnvironmentVariable(notFromHere, "reins")

let private forCommandsOfTheUser (psi: ProcessStartInfo) =
    match psi.Environment.TryGetValue notFromHere with
    | true, "reins" -> psi.Environment.Remove notFromHere |> ignore
    | _ -> ()

let private isEngine (exe: string) : bool = (string (Path.GetFileNameWithoutExtension exe)).Equals("specify", StringComparison.OrdinalIgnoreCase)

/// Start `exe` with an argument list in `cwd`; stdin closed; killed (whole tree) after `timeoutMs`.
let runArgv (exe: string) (args: string list) (cwd: string) (timeoutMs: int) : RunResult =
    try
        let psi = ProcessStartInfo(exe)
        for a in args do psi.ArgumentList.Add(a)
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        if Directory.Exists(cwd) then psi.WorkingDirectory <- cwd
        psi.Environment["NO_COLOR"] <- "1"
        if isGit exe then GitEnv.cleanGit psi
        if isEngine exe then forCommandsOfTheUser psi
        match Process.Start(psi) with
        | null -> { ExitCode = None; Output = ""; TimedOut = false; Cut = false; StartError = Some "process did not start" }
        | proc ->
            use p = proc
            (try p.StandardInput.Close() with _ -> ())
            let out = Piped.text p.StandardOutput
            let err = Piped.text p.StandardError
            let exited = p.WaitForExit(timeoutMs)
            if not exited then
                (try p.Kill(true) with _ -> ())
            // A child that keeps the pipes open must not hang us either; the caller is told that the output is not whole.
            Threading.Tasks.Task.WaitAll([| out :> Threading.Tasks.Task; err |], 2000) |> ignore
            let text (t: Threading.Tasks.Task<string>) = if t.IsCompletedSuccessfully then t.Result else ""
            { ExitCode = (if exited then Some p.ExitCode else None)
              Output = text out + "\n" + text err
              TimedOut = not exited
              Cut = exited && not out.IsCompletedSuccessfully
              StartError = None }
    with ex ->
        { ExitCode = None; Output = ""; TimedOut = false; Cut = false; StartError = Some ex.Message }

/// Q7: stdout alone, decoded as UTF-8 on every OS (for NUL-separated `git -z` output: no stderr mixed in, no code
/// page). (exit code, stdout); None exit code when the process did not start or timed out.
let private runArgvStdoutWith (clean: bool) (strict: bool) (exe: string) (args: string list) (cwd: string) (timeoutMs: int) : int option * string =
    try
        let psi = ProcessStartInfo(exe)
        for a in args do psi.ArgumentList.Add(a)
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.StandardOutputEncoding <- Text.UTF8Encoding(false)
        if Directory.Exists(cwd) then psi.WorkingDirectory <- cwd
        if clean && isGit exe then GitEnv.cleanGit psi
        match Process.Start(psi) with
        | null -> None, ""
        | proc ->
            use p = proc
            (try p.StandardInput.Close() with _ -> ())
            let out = Piped.text p.StandardOutput
            let err = Piped.text p.StandardError
            let exited = p.WaitForExit(timeoutMs)
            if not exited then (try p.Kill(true) with _ -> ())
            if strict && exited then
                // The pipes can close a little after the process exits on a loaded runner. Wait for them, and never
                // report success with output that was not fully read: an empty stdout with exit 0 made
                // `git rev-parse` look like an empty commit id (flaky review tests on Windows CI).
                let drained = Threading.Tasks.Task.WaitAll([| out :> Threading.Tasks.Task; err |], 30_000)
                if drained && out.IsCompletedSuccessfully then Some p.ExitCode, out.Result else None, ""
            else
                // A child (such as a daemon a CLI starts) may keep the pipes open: do not hang on it.
                Threading.Tasks.Task.WaitAll([| out :> Threading.Tasks.Task; err |], 2000) |> ignore
                (if exited then Some p.ExitCode else None), (if out.IsCompletedSuccessfully then out.Result else "")
    with _ ->
        None, ""

/// Run a short-lived CLI (git) and read its stdout in full: a run whose output was not read to the end is a
/// failure (`None`), never an exit code with partial output.
let runArgvStdout (exe: string) (args: string list) (cwd: string) (timeoutMs: int) : int option * string =
    runArgvStdoutWith true true exe args cwd timeoutMs

/// git for a hook of git itself, and for what is installed as one: with the repository and the settings the hook was given.
let runArgvInHook (exe: string) (args: string list) (cwd: string) (timeoutMs: int) : int option * string =
    runArgvStdoutWith false true exe args cwd timeoutMs

/// For a CLI that may leave a child holding its pipes (a daemon it starts): waits at most 2 s for the pipes after
/// exit and returns the exit code with whatever output was read.
let runArgvStdoutLenient (exe: string) (args: string list) (cwd: string) (timeoutMs: int) : int option * string =
    runArgvStdoutWith true false exe args cwd timeoutMs

// ---------------------------------------------------------------------------
// tools.yml loading
// ---------------------------------------------------------------------------

let private parseNeed (s: string) =
    match s.Trim().ToLowerInvariant() with
    | "required" -> Some Required
    | "optional" -> Some Optional
    | _ -> None

let private stringOrList (m: YamlMappingNode) (key: string) : string list option =
    match tryNode m key with
    | Some(:? YamlScalarNode as s) -> s.Value |> Option.ofObj |> Option.map (fun v -> [ v ])
    | Some(:? YamlSequenceNode as seq) -> Some(seq.Children |> Seq.map scalarText |> Seq.filter (fun x -> x <> "") |> Seq.toList)
    | _ -> None

let private stringSeq (m: YamlMappingNode) (key: string) : string list =
    trySequence m key
    |> Option.map (fun s -> s.Children |> Seq.map scalarText |> Seq.filter (fun x -> x <> "") |> Seq.toList)
    |> Option.defaultValue []

let private parseProbe (where: string) (node: YamlMappingNode) (errors: ResizeArray<string>) : Probe option =
    match tryScalar node "builtin" with
    | Some b -> Some(Builtin b)
    | None ->
        match stringSeq node "argv" with
        | [] ->
            errors.Add($"tools: {where}: probe needs argv or builtin")
            None
        | argv ->
            let expect =
                match tryScalar node "expect_exit" |> Option.map Int32.TryParse with
                | Some(true, n) -> n
                | _ -> 0
            Some(Argv(argv, expect))

let private parseTool (source: string) (m: YamlMappingNode) (errors: ResizeArray<string>) : ToolReq option =
    match tryScalar m "id" with
    | None ->
        errors.Add($"tools: {source}: a tool has no id")
        None
    | Some id ->
        let where = $"{source} tool '{id}'"
        let defaultNeed, rules =
            match tryMapping m "need" with
            | None ->
                errors.Add($"tools: {where}: missing field 'need'")
                Optional, []
            | Some need ->
                let d =
                    match tryScalar need "default" |> Option.bind parseNeed with
                    | Some n -> n
                    | None ->
                        errors.Add($"tools: {where}: need.default must be required or optional")
                        Optional
                let rs =
                    trySequence need "rules"
                    |> Option.map (fun s ->
                        s.Children
                        |> Seq.choose (fun n ->
                            match n with
                            | :? YamlMappingNode as r ->
                                match tryScalar r "need" |> Option.bind parseNeed with
                                | Some n ->
                                    Some
                                        { Lanes = stringOrList r "lane"
                                          Roles = stringOrList r "role"
                                          WorkKinds = stringOrList r "work_kind"
                                          Need = n }
                                | None ->
                                    errors.Add($"tools: {where}: a need rule has no valid 'need'")
                                    None
                            | _ -> None)
                        |> Seq.toList)
                    |> Option.defaultValue []
                d, rs
        let appliesIf =
            tryScalar m "applies_if"
            |> Option.bind (fun c ->
                match c.IndexOf('=') with
                | i when i > 0 -> Some(c.Substring(0, i).Trim(), c.Substring(i + 1).Trim())
                | _ ->
                    errors.Add($"tools: {where}: applies_if must be '<manifest.path>=<value>'")
                    None)
        let platforms = stringSeq m "platforms"
        if platforms.IsEmpty then errors.Add($"tools: {where}: missing field 'platforms'")
        let version =
            tryMapping m "version"
            |> Option.bind (fun v ->
                match stringSeq v "argv", tryScalar v "regex" with
                | (_ :: _) as argv, Some rx -> Some(argv, rx)
                | _ ->
                    errors.Add($"tools: {where}: version needs argv and regex")
                    None)
        let probe = tryMapping m "probe" |> Option.bind (fun p -> parseProbe where p errors)
        let probeByHost =
            match tryMapping m "probe_by_host" with
            | Some h ->
                [ for KeyValue(k, v) in h.Children do
                      match v with
                      | :? YamlMappingNode as pm ->
                          match parseProbe $"{where} probe_by_host.{scalarText k}" pm errors with
                          | Some p -> yield scalarText k, p
                          | None -> ()
                      | _ -> () ]
            | None -> []
        if probe.IsNone && probeByHost.IsEmpty then errors.Add($"tools: {where}: missing field 'probe' (or 'probe_by_host')")
        let fix =
            match tryMapping m "fix" with
            | Some f -> [ for KeyValue(k, v) in f.Children -> scalarText k, scalarText v ]
            | None -> []
        Some
            { Id = id
              Kind = defaultArg (tryScalar m "kind") ""
              Layer = tryScalar m "layer"
              DefaultNeed = defaultNeed
              Rules = rules
              AppliesIf = appliesIf
              Platforms = platforms
              Version = version
              VersionRange = tryScalar m "version_range"
              Probe = probe
              ProbeByHost = probeByHost
              Fix = fix
              Source = source }

/// Load requirements: core, then enabled packs, then the project (`.agents/tools.yml`); same id replaces.
let load (catalog: string) (packs: string list) (target: string) : Requirements =
    let errors = ResizeArray<string>()
    let mutable supported: string list = []
    let mutable freshness = 60
    let files =
        [ yield Path.Combine(catalog, "core", "tools.yml"), "core/tools.yml", true
          for p in packs |> List.distinct |> List.sort do
              yield Path.Combine(catalog, "packs", p, "tools.yml"), $"packs/{p}/tools.yml", false
          yield Path.Combine(target, ".agents", "tools.yml"), ".agents/tools.yml", false ]
    let merged = Collections.Generic.List<ToolReq>()
    for (path, label, requiredFile) in files do
        if not (File.Exists(path)) then
            if requiredFile then errors.Add($"tools: {label} not found in catalog {catalog}")
        else
            match loadYamlRoot path with
            | Error e -> errors.Add($"tools: {label} does not parse: {e}")
            | Result.Ok root ->
                match stringSeq root "supported_platforms" with
                | [] -> ()
                | sp -> supported <- sp
                match tryScalar root "freshness_minutes" |> Option.map Int32.TryParse with
                | Some(true, n) when n > 0 -> freshness <- n
                | _ -> ()
                match trySequence root "tools" with
                | None -> errors.Add($"tools: {label}: missing 'tools' list")
                | Some seq ->
                    for n in seq.Children do
                        match n with
                        | :? YamlMappingNode as tm ->
                            match parseTool label tm errors with
                            | Some t ->
                                match merged.FindIndex(fun x -> x.Id = t.Id) with
                                | -1 -> merged.Add(t)
                                | i -> merged[i] <- t
                            | None -> ()
                        | _ -> ()
    { Tools = merged |> Seq.toList
      SupportedPlatforms = supported
      FreshnessMinutes = freshness
      Errors = errors |> Seq.toList }

// ---------------------------------------------------------------------------
// Need, applicability, version range
// ---------------------------------------------------------------------------

/// First rule whose present keys all match the context wins; else the default.
let needFor (ctx: Context) (t: ToolReq) : Need =
    let matches (values: string list option) (actual: string option) =
        match values with
        | None -> true
        | Some vs ->
            match actual with
            | Some a -> vs |> List.exists (fun v -> v.Equals(a, StringComparison.OrdinalIgnoreCase))
            | None -> false
    t.Rules
    |> List.tryFind (fun r -> matches r.Lanes ctx.Lane && matches r.Roles ctx.Role && matches r.WorkKinds ctx.WorkKind)
    |> Option.map (fun r -> r.Need)
    |> Option.defaultValue t.DefaultNeed

/// True when the tool can be required in some context (default or any rule).
let canBeRequired (t: ToolReq) =
    t.DefaultNeed = Required || t.Rules |> List.exists (fun r -> r.Need = Required)

let private manifestValue (target: string) (dotted: string) : string option =
    match Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json")) with
    | None -> None
    | Some root ->
        let mutable cur: JsonNode option = Some(root :> JsonNode)
        for k in dotted.Split('.') do
            cur <-
                match cur with
                | Some(:? JsonObject as o) ->
                    match o[k] with
                    | null -> None
                    | v -> Some v
                | _ -> None
        match cur with
        | Some(:? JsonValue as v) ->
            match v.TryGetValue<string>() with
            | true, s -> Option.ofObj s
            | _ -> Some(v.ToJsonString())
        | _ -> None

/// Whether an `applies_if` condition "<manifest.path>=<value>" holds for a project; no condition always holds.
let conditionHolds (target: string) (condition: (string * string) option) : bool =
    match condition with
    | None -> true
    | Some(path, value) ->
        match manifestValue target path with
        | Some v -> v.Equals(value, StringComparison.OrdinalIgnoreCase)
        | None -> false

/// `range` like ">=0.15.1", ">=1.0, <2", "0.16.4"; every comparator must hold.
let versionSatisfies (version: string) (range: string) : Result<bool, string> =
    match SpecKitReady.parseVersion version with
    | None -> Error $"cannot parse version '{version}'"
    | Some v ->
        let parts = range.Split([| ','; ' ' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        let checkOne (p: string) =
            let m = Regex.Match(p, @"^(>=|<=|==|=|>|<)?(.+)$")
            match SpecKitReady.parseVersion m.Groups[2].Value with
            | None -> Error $"cannot parse version range '{range}'"
            | Some bound ->
                let c = SpecKitReady.compareVersions v bound
                match m.Groups[1].Value with
                | ">=" -> Result.Ok(c >= 0)
                | ">" -> Result.Ok(c > 0)
                | "<=" -> Result.Ok(c <= 0)
                | "<" -> Result.Ok(c < 0)
                | _ -> Result.Ok(c = 0)
        parts
        |> List.fold (fun acc p -> match acc with Result.Ok true -> checkOne p | other -> other) (Result.Ok true)

// ---------------------------------------------------------------------------
// Check
// ---------------------------------------------------------------------------

let private primaryHost (target: string) =
    manifestValue target "host" |> Option.map (fun h -> h.ToLowerInvariant())

let private fixFor (os: string) (t: ToolReq) =
    match t.Fix |> List.tryFind (fun (k, _) -> k = os) with
    | Some(_, f) -> Some f
    | None -> Some $"no fix command declared for {os} in {t.Source}"

// ---------------------------------------------------------------------------
// Probe-result cache (per-user state, never the project)
//
// The version call and health probe of a tool whose check passed are kept for `probeCacheTtl` in
// `<per-user state>/runs/probe-cache/<sha>.json` (the tool-owned area outside the project where the run locks live;
// written through `Registry.writeUserState`, which refuses links). The key holds the tool's own build (version and
// module id), the OS, the project folder (a probe such as `codesearch doctor` reads it), the tool's declaration
// (version argv, regex and range, probe argv and expected exit) and, for every executable the checks start, the file
// the PATH lookup resolves to through links, its size and its last write time. Only a passing check is
// stored; a check that fails removes the entry, so a failure is never served from the cache. `tools check
// --no-cache` (and `verify`) run every probe and refresh the entries. What a stale entry can hide, for at most the
// TTL: a tool that broke, changed version or lost its index without its executable file changing (a dependency inside
// its own environment, credentials, a removed `.codesearch.db`). The tool gate then lets a card through that would have
// been blocked or marked degraded; the failure shows up when the tool is used. No lane, lock, ledger, attestation or
// protected-area check reads this cache.
// ---------------------------------------------------------------------------

type CacheMode =
    /// Serve a passing check from the cache while its entry is fresh.
    | UseCache
    /// Run every probe (`--no-cache`, `verify`); a passing check still refreshes its entry.
    | Refresh

let probeCacheTtl = TimeSpan.FromMinutes(10.0)

let probeCacheDir () = Path.Combine(Registry.userRunsDirectory (), "probe-cache")

let private toolBuild =
    lazy
        (let asm = typeof<Need>.Assembly
         let info =
             match asm.GetCustomAttributes(typeof<Reflection.AssemblyInformationalVersionAttribute>, false) with
             | [| :? Reflection.AssemblyInformationalVersionAttribute as a |] -> a.InformationalVersion
             | _ -> string (asm.GetName().Version)
         $"{info}+{asm.ManifestModule.ModuleVersionId}")

/// `<file the executable resolves to through links>|<size>|<last write ticks, UTC>`; None when unreadable. The link
/// PATH gave is not part of it: pwsh puts its own folder first on PATH for its children, so the same `pwsh` is found
/// under another name there.
let exeStamp (path: string) : string option =
    try
        let fi = FileInfo(path)
        let real =
            match fi.ResolveLinkTarget(true) with
            | null -> fi :> FileSystemInfo
            | t -> t
        real.Refresh()
        match real with
        | :? FileInfo as f when f.Exists -> Some $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}"
        | _ -> None
    with _ ->
        None

/// The cache key of one tool's checks (see above). `stamps`: `exeStamp` of every executable the checks start.
let probeCacheKey (target: string) (os: string) (t: ToolReq) (probe: Probe) (stamps: string list) : string =
    let sep = "\u001f"
    let probeText =
        match probe with
        | Argv(argv, expect) -> $"argv:{String.Join(sep, argv)}|{expect}"
        | Builtin b -> $"builtin:{b}"
    let versionText =
        match t.Version with
        | Some(argv, rx) -> $"{String.Join(sep, argv)}|{rx}"
        | None -> "-"
    let folder = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    String.Join(
        "\n",
        [ "probe-cache v1"; toolBuild.Value; os; folder; t.Id; versionText; defaultArg t.VersionRange "-"; probeText ] @ stamps
    )

let private cacheFile (key: string) =
    let hash = Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(key))
    Path.Combine(probeCacheDir (), Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 32) + ".json")

/// A fresh entry for `key`: (version, probe text). None when missing, unreadable, for another key, older than the TTL,
/// or dated after `now`.
let cacheLookup (key: string) (now: DateTime) : (string option * string) option =
    let path = cacheFile key
    try
        if not (File.Exists path) || (Registry.userStateProblem path).IsSome then
            None
        else
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o ->
                let str (k: string) =
                    match o[k] with
                    | :? JsonValue as v ->
                        match v.TryGetValue<string>() with
                        | true, s -> Option.ofObj s
                        | _ -> None
                    | _ -> None
                match str "key", str "checked_at", str "probe" with
                | Some k, Some at, Some probe when k = key ->
                    match DateTime.TryParse(at, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
                    | true, t ->
                        let age = now.ToUniversalTime() - t.ToUniversalTime()
                        if age >= TimeSpan.Zero && age <= probeCacheTtl then Some(str "version", probe) else None
                    | _ -> None
                | _ -> None
            | _ -> None
    with _ ->
        None

/// Store a passing check. Best effort: a write that fails only costs a probe next time.
let cacheStore (key: string) (now: DateTime) (version: string option) (probeText: string) : unit =
    let o = JsonObject()
    o["key"] <- JsonValue.Create(key)
    o["checked_at"] <- JsonValue.Create(now.ToUniversalTime().ToString("o"))
    match version with
    | Some v -> o["version"] <- JsonValue.Create(v)
    | None -> ()
    o["probe"] <- JsonValue.Create(probeText)
    Registry.writeUserState (cacheFile key) (o.ToJsonString() + "\n") |> ignore

/// Remove the entry of `key` (a check that failed). Best effort.
let cacheDrop (key: string) : unit =
    let path = cacheFile key
    if File.Exists path then Registry.deleteUserState path |> ignore

/// The cache in front of one tool's checks: a fresh entry → `fromCache version probeText`; else `checkNow ()`, stored
/// when it passed (status ok) and dropped when it did not.
let withProbeCache
    (mode: CacheMode)
    (key: string)
    (now: unit -> DateTime)
    (fromCache: string option -> string -> ToolResult)
    (checkNow: unit -> ToolResult)
    : ToolResult =
    match (if mode = UseCache then cacheLookup key (now ()) else None) with
    | Some(version, probeText) -> fromCache version probeText
    | None ->
        let r = checkNow ()
        if r.Status = Ok then cacheStore key (now ()) r.Version (defaultArg r.ProbeText "ok") else cacheDrop key
        r

/// Spec 019 (F1): builtin probe `gitleaks_scan`: proves the commands the tool uses work, not only `--help` (gitleaks
/// 8.19.0 shows `dir --help` but fails every `dir` run): a real `gitleaks dir` scan of an empty folder under the
/// per-user state, with the JSON report the tool reads, must exit 0 and write `[]`.
let gitleaksScanProbe () : Result<string, string> =
    match resolveExecutable "gitleaks" with
    | None -> Error "'gitleaks' not found on PATH"
    | Some exe ->
        let root = Path.Combine(Registry.userRunsDirectory (), "probe-scan", Guid.NewGuid().ToString("N"))
        let empty = Path.Combine(root, "empty")
        let report = Path.Combine(root, "report.json")
        try
            match Registry.writeUserState (Path.Combine(empty, ".keep")) "" with
            | Error e -> Error $"could not prepare the probe folder ({e})"
            | Result.Ok() ->
                let r =
                    runArgv exe [ "dir"; empty; "--no-banner"; "--exit-code"; "3"; "--report-format"; "json"; "--report-path"; report; "--log-level"; "error" ] root probeTimeoutMs
                let text = try (if File.Exists report then File.ReadAllText(report).Trim() else "") with _ -> ""
                match r.StartError, r.TimedOut, r.ExitCode with
                | Some e, _, _ -> Error $"could not start: {e}"
                | _, true, _ -> Error $"timed out after {probeTimeoutMs / 1000}s"
                | _, _, Some 0 when text = "[]" -> Result.Ok "ok (gitleaks dir scanned an empty folder)"
                | _, _, Some 0 -> Error "gitleaks dir exited 0 but did not write an empty JSON report"
                | _, _, Some code -> Error $"gitleaks dir of an empty folder exited {code} (expected 0); this gitleaks cannot run the scans reins needs"
                | _ -> Error "no exit code"
        finally
            Registry.deleteUserStateTree root

/// The interpreter Spec Kit's scripts take, with its leading arguments: `python3`, then `python`, then `py -3`, the first
/// that runs as Python 3 (`_python3_command` of `common.sh`, `Get-Python3Command` of `common.ps1`, specify 0.16.4).
/// `common.ps1` takes a `python3` on PATH without starting it, so on Windows, where that script is used, this does too.
let specKitPython (find: string -> string option) (cwd: string) : (string * string list) option =
    [ "python3", []; "python", []; "py", [ "-3" ] ]
    |> List.tryPick (fun (name, lead) ->
        find name
        |> Option.filter (fun exe ->
            (isWindows () && name = "python3")
            || (runArgv exe (lead @ [ "-c"; "import sys; raise SystemExit(sys.version_info.major != 3)" ]) cwd probeTimeoutMs).ExitCode = Some 0)
        |> Option.map (fun exe -> exe, lead))

/// Builtin probe `python_yaml` (spec 011): once a project has a Spec Kit preset, Spec Kit's scripts read its `preset.yml`
/// with PyYAML, and `setup-tasks.sh`, `setup-plan.sh` and their PowerShell twins stop without it. Error: what is wrong,
/// and the command for the interpreter that was found. A Python marked as managed (Homebrew, Debian; PEP 668) refuses a
/// plain `pip install`; `--user --break-system-packages` installs into the user's own folder and leaves its packages alone.
let pythonYamlProbe (find: string -> string option) (target: string) : Result<string, string * string option> =
    let presets = Path.Combine(target, ".specify", "presets")
    if not (Directory.Exists presets && Directory.GetDirectories presets |> Array.exists (fun d -> File.Exists(Path.Combine(d, "preset.yml")))) then
        Result.Ok "ok (no Spec Kit preset, not needed)"
    else
        match specKitPython find target with
        | None -> Error("no Python 3 on PATH (python3, python or py -3); Spec Kit's scripts need one with PyYAML", None)
        | Some(exe, lead) ->
            let script =
                "import os, sysconfig\ntry:\n import yaml\n print('yaml')\nexcept ImportError:\n print('managed' if os.path.exists(os.path.join(sysconfig.get_path('stdlib'), 'EXTERNALLY-MANAGED')) else 'plain')"
            let code, out = runArgvStdout exe (lead @ [ "-c"; script ]) target probeTimeoutMs
            let command flags = String.Join(" ", [ (if exe.Contains ' ' then "\"" + exe + "\"" else exe) ] @ lead @ [ "-m"; "pip"; "install" ] @ flags @ [ "pyyaml" ])
            let missing = $"{exe} has no PyYAML; Spec Kit's scripts stop without it when a preset is installed"
            match code, out.Trim() with
            | Some 0, "yaml" -> Result.Ok $"ok ({exe} imports yaml)"
            | Some 0, "managed" -> Error(missing, Some(command [ "--user"; "--break-system-packages" ]))
            | Some 0, "plain" -> Error(missing, Some(command []))
            | _ -> Error($"{exe} did not run", None)

/// Check one tool. None when it does not apply to this target (applies_if false, or no probe for the host).
/// `supported`: tools.yml `supported_platforms`. On a host OS outside it (e.g. macos-x64, linux-arm64)
/// the per-tool platform lists say nothing about that OS, so the platform verdict is skipped there and
/// presence/version/probe decide (the report flags the host OS as unsupported).
/// `mode`: the probe-result cache (see "Probe-result cache"). The checks of a tool with no version range start the
/// version call and the probe together (the probe runs either way then; the outcome is the same as one after the other).
let checkToolWith (mode: CacheMode) (target: string) (os: string) (supported: string list) (ctx: Context) (t: ToolReq) : ToolResult option =
    let applies = conditionHolds target t.AppliesIf
    let probe =
        match t.Probe with
        | Some p -> Some p
        | None ->
            primaryHost target
            |> Option.bind (fun h -> t.ProbeByHost |> List.tryFind (fun (k, _) -> k = h) |> Option.map snd)
    if not applies || probe.IsNone then
        None
    else
        let need = needFor ctx t
        let mk status version probeText detail =
            { Id = t.Id
              Need = need
              Status = status
              Version = version
              ProbeText = probeText
              Fix = (if status = Ok || status = NotAvailableOnOs then None else fixFor os t)
              Platforms = t.Platforms
              Detail = detail }
        let result status version probeText detail = Some(mk status version probeText detail)
        if List.contains os supported && not (List.contains os t.Platforms) then
            result NotAvailableOnOs None None (Some $"no build for {os}; provider ships {csv t.Platforms}")
        else
            let exeName =
                match t.Version, probe with
                | Some(argv, _), _ -> Some(List.head argv)
                | None, Some(Argv(argv, _)) -> Some(List.head argv)
                | _ -> None
            let exe = exeName |> Option.map (fun n -> n, resolveExecutable n)
            match exe with
            | Some(name, None) -> result NotInstalled None None (Some $"'{name}' not found on PATH")
            | _ ->
                let resolve (argv: string list) =
                    match resolveExecutable (List.head argv) with
                    | Some path -> Some(path, List.tail argv)
                    | None -> None
                // A probe that knows a better command than tools.yml (which interpreter, which flags) puts it here.
                let mutable probeFix: string option = None
                // Health probe: a real trivial call, not only "binary exists".
                let runProbe () : Result<string, string> =
                    match probe with
                    | Some(Builtin "always_ok") -> Result.Ok "ok (builtin)"
                    | Some(Builtin "gitleaks_scan") -> gitleaksScanProbe ()
                    | Some(Builtin "python_yaml") ->
                        pythonYamlProbe resolveExecutable target
                        |> Result.mapError (fun (problem, command) ->
                            probeFix <- command
                            problem)
                    | Some(Builtin other) -> Error $"unknown builtin probe '{other}'"
                    | Some(Argv(argv, expect)) ->
                        match resolve argv with
                        | None -> Error $"'{List.head argv}' not found on PATH"
                        | Some(path, args) ->
                            let r = runArgv path args target probeTimeoutMs
                            match r.StartError, r.TimedOut, r.ExitCode with
                            | Some e, _, _ -> Error $"could not start: {e}"
                            | _, true, _ -> Error $"timed out after {probeTimeoutMs / 1000}s"
                            | _, _, Some code when code = expect -> Result.Ok "ok"
                            | _, _, Some code -> Error $"exit {code} (expected {expect})"
                            | _ -> Error "no exit code"
                    | None -> Error "no probe"
                let checkNow () : ToolResult =
                    // With no version range the probe runs whatever the version says: start both at once.
                    let early =
                        match t.VersionRange, t.Version, probe with
                        | None, Some _, Some(Argv _) ->
                            Some(Threading.Tasks.Task.Factory.StartNew((fun () -> runProbe ()), Threading.Tasks.TaskCreationOptions.LongRunning))
                        | _ -> None
                    // Version
                    let version, versionProblem =
                        match t.Version with
                        | None -> None, None
                        | Some(argv, rx) ->
                            match resolve argv with
                            | None -> None, Some $"'{List.head argv}' not found on PATH"
                            | Some(path, args) ->
                                let r = runArgv path args target versionTimeoutMs
                                if r.TimedOut then
                                    None, Some $"version call timed out after {versionTimeoutMs / 1000}s"
                                else
                                    let m = Regex.Match(r.Output, rx)
                                    if m.Success && m.Groups.Count > 1 then Some m.Groups[1].Value, None
                                    else None, Some "version not readable from output"
                    let rangeProblem =
                        match t.VersionRange, version with
                        | Some range, Some v ->
                            match versionSatisfies v range with
                            | Result.Ok true -> None
                            | Result.Ok false -> Some $"version {v} outside {range}"
                            | Error e -> Some e
                        | Some range, None -> Some(defaultArg versionProblem $"version unknown; required {range}")
                        | None, _ -> None
                    match rangeProblem with
                    | Some problem -> mk VersionOutOfRange version None (Some problem)
                    | None ->
                        let probeOutcome =
                            match early with
                            | Some task -> task.GetAwaiter().GetResult()
                            | None -> runProbe ()
                        match probeOutcome with
                        | Result.Ok text -> mk Ok version (Some text) None
                        | Error e ->
                            let failed = mk ProbeFailed version (Some "failed") (Some e)
                            { failed with Fix = probeFix |> Option.orElse failed.Fix }
                // The cache only fronts checks that start an executable whose file can be stamped.
                let exes =
                    [ match t.Version with
                      | Some(argv, _) -> yield List.head argv
                      | None -> ()
                      match probe with
                      | Some(Argv(argv, _)) -> yield List.head argv
                      | _ -> () ]
                    |> List.distinct
                let stamps =
                    exes |> List.map (fun n -> resolveExecutable n |> Option.bind exeStamp)
                match probe with
                | Some p when not stamps.IsEmpty && stamps |> List.forall Option.isSome ->
                    let key = probeCacheKey target os t p (stamps |> List.choose id)
                    let fromCache version (probeText: string) = mk Ok version (Some $"{probeText} (cached)") None
                    Some(withProbeCache mode key (fun () -> DateTime.UtcNow) fromCache checkNow)
                | _ -> Some(checkNow ())

/// `checkToolWith UseCache`.
let checkTool (target: string) (os: string) (supported: string list) (ctx: Context) (t: ToolReq) : ToolResult option =
    checkToolWith UseCache target os supported ctx t

/// `git rev-parse --short HEAD` in the target (argument list); None outside a repo or without git.
let private gitCommit (target: string) =
    match resolveExecutable "git" with
    | None -> None
    | Some git ->
        let r = runArgv git [ "rev-parse"; "--short"; "HEAD" ] target 5000
        match r.ExitCode with
        | Some 0 ->
            let s = r.Output.Trim()
            let first = s.Split('\n')[0]
            if s = "" then None else Some(first.Trim())
        | _ -> None

type Report =
    { CheckedAt: DateTime
      Commit: string option
      Os: string
      /// False when the host OS is not in tools.yml `supported_platforms` (platform verdicts skipped).
      OsSupported: bool
      Lane: string option
      Results: ToolResult list
      Errors: string list }

let statusPath (target: string) = Path.Combine(target, ".agents", "tools.status.json")

/// Check every tool. The tools are independent, so each is checked on its own thread (results keep the tools.yml
/// order); `mode` is the probe-result cache.
let runWith (mode: CacheMode) (catalog: string) (packs: string list) (target: string) (ctx: Context) : Report =
    let reqs = Timing.time "tools.load" (fun () -> load catalog packs target)
    let os = currentOs ()
    let checkedAt = DateTime.UtcNow
    let checks =
        reqs.Tools
        |> List.map (fun t ->
            Threading.Tasks.Task.Factory.StartNew(
                (fun () -> Timing.time $"tools.check {t.Id}" (fun () -> checkToolWith mode target os reqs.SupportedPlatforms ctx t)),
                Threading.Tasks.TaskCreationOptions.LongRunning
            ))
    let commit = Timing.time "tools.gitCommit" (fun () -> gitCommit target)
    let results = Timing.time "tools.checks" (fun () -> checks |> List.choose (fun task -> task.GetAwaiter().GetResult()))
    { CheckedAt = checkedAt
      Commit = commit
      Os = os
      OsSupported = List.contains os reqs.SupportedPlatforms
      Lane = ctx.Lane
      Results = results
      Errors = reqs.Errors }

/// `runWith UseCache` (`step next`, `tools check`).
let run (catalog: string) (packs: string list) (target: string) (ctx: Context) : Report = runWith UseCache catalog packs target ctx

let toJson (r: Report) : JsonObject =
    let root = JsonObject()
    root["checked_at"] <- JsonValue.Create(r.CheckedAt.ToString("yyyy-MM-ddTHH:mm:ssZ"))
    match r.Commit with
    | Some c -> root["commit"] <- JsonValue.Create(c)
    | None -> root["commit"] <- null
    root["os"] <- JsonValue.Create(r.Os)
    if not r.OsSupported then root["os_supported"] <- JsonValue.Create(false)
    match r.Lane with
    | Some l -> root["lane"] <- JsonValue.Create(l)
    | None -> ()
    let tools = JsonArray()
    for t in r.Results do
        let o = JsonObject()
        o["id"] <- JsonValue.Create(t.Id)
        o["need"] <- JsonValue.Create(needName t.Need)
        o["status"] <- JsonValue.Create(statusName t.Status)
        t.Version |> Option.iter (fun v -> o["version"] <- JsonValue.Create(v))
        t.ProbeText |> Option.iter (fun p -> o["probe"] <- JsonValue.Create(p))
        t.Fix |> Option.iter (fun f -> o["fix"] <- JsonValue.Create(f))
        if t.Status = NotAvailableOnOs then
            let arr = JsonArray()
            for p in t.Platforms do arr.Add(JsonValue.Create(p))
            o["platforms"] <- arr
        t.Detail |> Option.iter (fun d -> o["detail"] <- JsonValue.Create(d))
        tools.Add(o)
    root["tools"] <- tools
    if not r.Errors.IsEmpty then
        let errs = JsonArray()
        for e in r.Errors do errs.Add(JsonValue.Create(e))
        root["errors"] <- errs
    root

let statusIgnoreEntry = ".agents/tools.status.json"

/// The status file is machine- and time-specific, so it must not be committed.
/// Only an existing .gitignore is amended: a check never creates one.
let private ignoreStatusFile (target: string) =
    let gitignorePath = Path.Combine(target, ".gitignore")
    if File.Exists(gitignorePath) then
        let text = File.ReadAllText(gitignorePath)
        let listed =
            text.Split([| '\n' |])
            |> Array.exists (fun l -> l.Trim().TrimStart('/') = statusIgnoreEntry)
        if not listed then
            let prefix = if text.Length = 0 || text.EndsWith("\n") then "" else Environment.NewLine
            PathSafety.SafeFile.AppendAllText(gitignorePath, prefix + statusIgnoreEntry + Environment.NewLine)

let writeStatus (target: string) (r: Report) =
    ensureDir (Path.Combine(target, ".agents"))
    PathSafety.SafeFile.WriteAllText(statusPath target, (toJson r).ToJsonString(jsonOptions) + Environment.NewLine)
    ignoreStatusFile target

let requiredFailures (r: Report) =
    r.Results |> List.filter (fun t -> t.Need = Required && t.Status <> Ok)

/// Compact table; fix commands under the table for tools that are not ok.
let printTable (r: Report) =
    let commit = defaultArg r.Commit "none"
    printfn "  tools check: os %s, commit %s%s" r.Os commit (match r.Lane with Some l -> $", lane {l}" | None -> "")
    if not r.OsSupported then
        printfn "  WARN host OS %s is not in supported_platforms (core/tools.yml); per-tool platform lists not applied" r.Os
    let idW = r.Results |> List.map (fun t -> t.Id.Length) |> List.fold max 4
    let stW = r.Results |> List.map (fun t -> (statusName t.Status).Length) |> List.fold max 6
    printfn "  %-*s %-8s %-*s %-12s %s" idW "tool" "need" stW "status" "version" "probe"
    for t in r.Results do
        printfn
            "  %-*s %-8s %-*s %-12s %s"
            idW
            t.Id
            (needName t.Need)
            stW
            (statusName t.Status)
            (defaultArg t.Version "-")
            (match t.ProbeText, t.Detail with
             | Some p, Some d -> $"{p}: {d}"
             | Some p, None -> p
             | None, Some d -> d
             | None, None -> "-")
    for t in r.Results |> List.filter (fun t -> t.Fix.IsSome) do
        printfn "  fix %s (%s): %s" t.Id r.Os t.Fix.Value

/// Static data checks for `verify` (FR-074): a tool that can be required must ship a build for every
/// supported OS. Returns messages naming the tool and the missing OS ids.
let staticErrors (reqs: Requirements) : string list =
    [ yield! reqs.Errors
      for t in reqs.Tools do
          if canBeRequired t then
              let missing = reqs.SupportedPlatforms |> List.filter (fun os -> not (List.contains os t.Platforms))
              if not missing.IsEmpty then
                  yield $"tools: tool '{t.Id}' ({t.Source}) can be required but has no build for supported OS {csv missing}" ]

// ---------------------------------------------------------------------------
// CLI: reins tools check [--target DIR] [--lane L] [--json]
// ---------------------------------------------------------------------------

let runCli (args: string list) : int =
    match args with
    | "check" :: rest ->
        let mutable target = Directory.GetCurrentDirectory()
        let mutable lane: string option = None
        let mutable asJson = false
        let mutable mode = UseCache
        let rec parse (xs: string list) =
            match xs with
            | [] -> ()
            | "--json" :: tail -> asJson <- true; parse tail
            | "--no-cache" :: tail -> mode <- Refresh; parse tail
            | "--target" :: v :: tail -> target <- normalizePath v; parse tail
            | "--lane" :: v :: tail -> lane <- Some v; parse tail
            | other :: _ -> raise (ArgumentException($"unknown tools check arg: {other} (usage: reins tools check [--target DIR] [--lane L] [--json] [--no-cache])"))
        parse rest
        let laneIds = Timing.time "tools.laneIds" (fun () -> laneIdsFor target)
        match lane with
        | Some l when not laneIds.IsEmpty && not (List.contains l laneIds) ->
            eprintfn "ERROR --lane must be a lane id from the lane registry: %s" (bars laneIds)
            2
        | _ ->
            let catalog = resolveTargetHome target
            let report = runWith mode catalog (manifestPacks target) target { emptyContext with Lane = lane }
            writeStatus target report
            if asJson then
                printfn "%s" ((toJson report).ToJsonString(jsonOptions))
            else
                printTable report
                for e in report.Errors do eprintfn "ERROR %s" e
                printfn "  status file: %s" (Path.GetRelativePath(target, statusPath target).Replace('\\', '/'))
            match requiredFailures report with
            | [] when report.Errors.IsEmpty -> 0
            | failed ->
                for t in failed do
                    eprintfn "ERROR required tool '%s' is %s — fix (%s): %s" t.Id (statusName t.Status) report.Os (defaultArg t.Fix "-")
                1
    | _ ->
        eprintfn "usage: reins tools check [--target DIR] [--lane L] [--json] [--no-cache]"
        2
