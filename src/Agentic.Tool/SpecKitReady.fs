module Agentic.Tool.SpecKitReady

open System
open System.Diagnostics
open System.IO
open System.Text.Json

type Readiness =
    | Ok
    | CliMissing
    | NotInitialized
    | DegradedDisabled

let label =
    function
    | Ok -> "ok"
    | CliMissing -> "cli_missing"
    | NotInitialized -> "not_initialized"
    | DegradedDisabled -> "degraded_disabled"

let private trySpecifyVersion () =
    try
        let psi =
            ProcessStartInfo(
                FileName = "specify",
                Arguments = "version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            )
        use proc = Process.Start(psi)
        if isNull proc then
            false
        else
            proc.WaitForExit(15000) |> ignore
            proc.ExitCode = 0
    with _ ->
        false

// ---------------------------------------------------------------------------
// Version parsing (spec 014 V6: `specify --version` inside `speckit_verified {min,max}`)
// ---------------------------------------------------------------------------

/// First dotted numeric version in `text` ("specify 0.16.4" → [0; 16; 4]); pre-release/build suffixes ignored.
let parseVersion (text: string) : int list option =
    let m = Text.RegularExpressions.Regex.Match(text, @"(\d+)(?:\.(\d+))+")
    if not m.Success then
        None
    else
        m.Value.Split('.')
        |> Array.map (fun p ->
            match Int32.TryParse(p) with
            | true, n -> Some n
            | _ -> None)
        |> Array.fold (fun acc x -> match acc, x with Some xs, Some n -> Some(xs @ [ n ]) | _ -> None) (Some [])

/// Numeric compare; missing trailing parts count as 0 (0.16 = 0.16.0).
let compareVersions (a: int list) (b: int list) : int =
    let len = max a.Length b.Length
    let pad (xs: int list) = xs @ List.replicate (len - xs.Length) 0
    List.compareWith compare (pad a) (pad b)

/// Inclusive range check; Error when a bound or the version does not parse.
let versionInRange (version: string) (lo: string) (hi: string) : Result<bool, string> =
    match parseVersion version, parseVersion lo, parseVersion hi with
    | Some v, Some l, Some h -> Result.Ok(compareVersions v l >= 0 && compareVersions v h <= 0)
    | None, _, _ -> Result.Error $"cannot parse version '{version}'"
    | _ -> Result.Error $"cannot parse speckit_verified range '{lo}'..'{hi}'"

/// `specify --version` output version (argument list, no shell, 15 s cap). None when the CLI is missing.
let cliVersion () : string option =
    try
        let psi =
            ProcessStartInfo(
                FileName = "specify",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            )
        psi.ArgumentList.Add("--version")
        match Process.Start(psi) with
        | null -> None
        | proc ->
            use p = proc
            let out = Piped.text p.StandardOutput
            let err = Piped.text p.StandardError
            if not (p.WaitForExit(15000)) then
                (try p.Kill(true) with _ -> ())
                None
            else
                ([ out; err ] |> List.choose (Piped.within 5_000) |> String.concat "\n")
                |> parseVersion
                |> Option.map (fun parts -> String.Join(".", parts))
    with _ ->
        None

let isInitialized (target: string) =
    let specifyDir = Path.Combine(target, ".specify")
    Directory.Exists(specifyDir)
    && (Directory.Exists(Path.Combine(specifyDir, "templates"))
        || Directory.Exists(Path.Combine(specifyDir, "workflows"))
        || File.Exists(Path.Combine(specifyDir, "memory", "constitution.md")))

let specKitEnabled (target: string) =
    let manifest = Path.Combine(target, "pipeline.manifest.json")
    if not (File.Exists(manifest)) then
        true
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText(manifest))
            let root = doc.RootElement
            if root.TryGetProperty("spec_kit") |> fst then
                let sk = root.GetProperty("spec_kit")
                if sk.TryGetProperty("enabled") |> fst then
                    sk.GetProperty("enabled").GetBoolean()
                else
                    true
            else
                true
        with _ ->
            true

/// Readiness of `target`, given how to find out whether the CLI is there (the dashboard starts no process for it).
let probeWith (cliPresent: unit -> bool) (target: string) : Readiness =
    if not (specKitEnabled target) then
        DegradedDisabled
    elif not (cliPresent ()) then
        CliMissing
    elif not (isInitialized target) then
        NotInitialized
    else
        Ok

let probe (target: string) : Readiness = probeWith trySpecifyVersion target

let integrationFromManifest (target: string) (fallback: string) =
    let manifest = Path.Combine(target, "pipeline.manifest.json")
    if not (File.Exists(manifest)) then
        fallback
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText(manifest))
            let root = doc.RootElement
            if root.TryGetProperty("spec_kit") |> fst then
                let sk = root.GetProperty("spec_kit")
                if sk.TryGetProperty("integration") |> fst then
                    let v = sk.GetProperty("integration").GetString()
                    if String.IsNullOrWhiteSpace(v) then fallback else v
                elif root.TryGetProperty("host") |> fst then
                    let h = root.GetProperty("host").GetString()
                    if String.IsNullOrWhiteSpace(h) then fallback else h
                else
                    fallback
            elif root.TryGetProperty("host") |> fst then
                let h = root.GetProperty("host").GetString()
                if String.IsNullOrWhiteSpace(h) then fallback else h
            else
                fallback
        with _ ->
            fallback

/// Pipeline host name → Spec Kit integration key.
let integrationKey (host: string) =
    match host.ToLowerInvariant() with
    | "cursor" -> "cursor-agent"
    | other -> other

type Runner = SpecKitBackup.Runner

let specifyRunner (target: string) : Runner =
    fun args ->
        try
            let psi =
                ProcessStartInfo(
                    FileName = "specify",
                    WorkingDirectory = target,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                )
            for a in args do psi.ArgumentList.Add a
            // One message per line: rich wraps at the terminal width otherwise.
            psi.Environment["NO_COLOR"] <- "1"
            psi.Environment["COLUMNS"] <- "240"
            match Process.Start(psi) with
            | null -> false, "failed to start specify"
            | proc ->
                use p = proc
                let out = Piped.text p.StandardOutput
                let err = Piped.text p.StandardError
                if not (p.WaitForExit(180_000)) then
                    (try p.Kill(true) with _ -> ())
                    false, "specify timed out after 180 s"
                else
                    let text = ([ out; err ] |> List.choose (Piped.within 5_000) |> List.map (fun s -> s.Trim()) |> String.concat "\n").Trim()
                    p.ExitCode = 0, (if text = "" && p.ExitCode <> 0 then $"specify exit {p.ExitCode}" else text)
        with ex ->
            false, ex.Message

/// Attempt specify init when enabled and not initialized. Returns 0 on success/skip, non-zero on hard failure.
let tryInit (target: string) (integration: string) =
    match probe target with
    | DegradedDisabled ->
        printfn "Spec Kit disabled in manifest — skip init"
        0
    | Ok ->
        printfn "Spec Kit already initialized"
        0
    | CliMissing ->
        eprintfn "ERROR Spec Kit CLI not installed (cli_missing). Install specify-cli, then re-run."
        2
    | NotInitialized ->
        // --force: our scaffold already created files; init merges (settings are guarded by the caller, `speckit` files of
        // an earlier Spec Kit by the copy).
        match SpecKitBackup.guarded target (specifyRunner target) (fun run -> run [ "init"; "--here"; "--force"; "--integration"; integrationKey integration ]) with
        | true, output ->
            if output <> "" then printfn "%s" output
            printfn "OK Spec Kit initialized (integration=%s)" integration
            0
        | false, output ->
            eprintfn "ERROR specify init failed. Initialize manually: specify init --here --force --integration %s\n%s" (integrationKey integration) output
            2

let private integrationState (target: string) : (string list * string option) =
    let path = Path.Combine(target, ".specify", "integration.json")
    if not (File.Exists(path)) then
        [], None
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText(path))
            let active =
                match doc.RootElement.TryGetProperty("integration") with
                | true, v when v.ValueKind = JsonValueKind.String -> Option.ofObj (v.GetString())
                | _ -> None
            match doc.RootElement.TryGetProperty("installed_integrations") with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                (arr.EnumerateArray() |> Seq.choose (fun e -> e.GetString() |> Option.ofObj) |> Seq.toList), active
            | _ -> Option.toList active, active
        with _ ->
            [], None

let installedIntegrations (target: string) = fst (integrationState target)

/// The one integration Spec Kit registers presets for (its "default").
let activeIntegration (target: string) = snd (integrationState target)

/// Hosts Spec Kit has no integration for: they read `.agents/` or AGENTS.md and get no `speckit` command files.
let private withoutIntegration = set [ "manual"; "agents-md"; "windsurf" ]

let hasIntegration (host: string) = not (withoutIntegration.Contains(host.ToLowerInvariant()))

/// The files Spec Kit recorded for an integration, relative to the project, `/` separated.
let integrationFiles (target: string) (key: string) : string list =
    let path = Path.Combine(target, ".specify", "integrations", key + ".manifest.json")
    try
        use doc = JsonDocument.Parse(File.ReadAllText(path))
        [ for f in doc.RootElement.GetProperty("files").EnumerateObject() do
              yield f.Name.Replace('\\', '/') ]
    with _ ->
        []

/// Folders `specify integration install <key>` writes `speckit` commands to, for the hosts reins knows.
let commandFolders (key: string) =
    match key with
    | "claude" -> [ ".claude/skills"; ".claude/commands" ]
    | "cursor-agent" -> [ ".cursor/skills"; ".cursor/commands" ]
    | "codex" -> [ ".agents/skills" ]
    | "copilot" -> [ ".github/skills"; ".github/agents"; ".github/prompts" ]
    | "gemini" -> [ ".gemini/commands" ]
    | "opencode" -> [ ".opencode/commands"; ".opencode/command" ]
    | _ -> []

/// `speckit` command files that are already in the folders of an integration that is not installed.
let private leftovers (target: string) (key: string) =
    [ for folder in commandFolders key do
          let dir = Path.Combine(target, folder)
          if Directory.Exists dir then
              for e in Directory.GetFileSystemEntries dir do
                  let name = Path.GetFileName e
                  if name.StartsWith("speckit-", StringComparison.Ordinal) || name.StartsWith("speckit.", StringComparison.Ordinal) then
                      yield folder + "/" + name ]

/// Lines of a `specify` message on one line, without the list of customised shared files it repeats on every call.
let oneLine (message: string) =
    let text = String.Join(" ", message.Split('\n') |> Array.map (fun l -> l.Trim()) |> Array.filter (fun l -> l <> ""))
    if text.Length > 700 then text.Substring(0, 700) + " ..." else text

/// Install a Spec Kit integration for each host that has none, and bring back the files of a host whose `speckit`
/// commands were all deleted. Additive: the active integration stays.
///
/// `integration install K --force` skips one check only, "all integrations are multi-install safe" (specify 0.16.4,
/// `_install_commands.py`): shared files are kept, the host's own files are written. Those are written over existing
/// ones with and without the option, so the call is made only when the host has no `speckit` files yet. `integration
/// upgrade K` never gets `--force`: with it Spec Kit overwrites shared templates and scripts the user changed.
let ensureIntegrationsWith (run: Runner) (target: string) (hosts: string list) : unit =
    SpecKitBackup.guarded target run
    <| fun run ->
    let installed = installedIntegrations target
    for key in hosts |> List.filter (fun h -> h <> "manual" && h <> "agents-md") |> List.map integrationKey |> List.distinct do
        if not (List.contains key installed) then
            match leftovers target key with
            | first :: _ as found ->
                eprintfn
                    "WARN Spec Kit integration %s not installed: %d `speckit` file(s) are already there (%s, ...) and the install would overwrite them. Move them away if you do not need them, or accept that and run: specify integration install %s --force"
                    key found.Length first key
            | [] ->
                match run [ "integration"; "install"; key ] with
                | true, _ -> printfn "OK Spec Kit integration installed: %s" key
                | false, refusal when refusal.Contains("--force", StringComparison.Ordinal) ->
                    match run [ "integration"; "install"; key; "--force" ] with
                    | true, _ -> printfn "OK Spec Kit integration installed: %s (next to %s)" key (String.Join(", ", installed))
                    | false, message -> eprintfn "WARN specify integration install %s --force failed: %s" key (oneLine message)
                | false, message -> eprintfn "WARN specify integration install %s failed: %s" key (oneLine message)
        else
            let files = integrationFiles target key
            let missing = files |> List.filter (fun f -> not (File.Exists(Path.Combine(target, f))))
            if not missing.IsEmpty then
                match run [ "integration"; "upgrade"; key ] with
                | true, _ -> printfn "OK Spec Kit integration %s: restored %d missing file(s)" key missing.Length
                | false, message ->
                    eprintfn
                        "WARN Spec Kit integration %s: %d file(s) are missing (%s, ...) and `specify integration upgrade %s` refused to restore them: %s"
                        key missing.Length missing.Head key (oneLine message)

let ensureIntegrations (target: string) (hosts: string list) =
    if probe target = Ok then ensureIntegrationsWith (specifyRunner target) target hosts
