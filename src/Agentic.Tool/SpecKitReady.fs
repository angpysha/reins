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
            let out = p.StandardOutput.ReadToEndAsync()
            let err = p.StandardError.ReadToEndAsync()
            if not (p.WaitForExit(15000)) then
                (try p.Kill(true) with _ -> ())
                None
            else
                (out.Result + "\n" + err.Result)
                |> parseVersion
                |> Option.map (fun parts -> String.Join(".", parts))
    with _ ->
        None

let private isInitialized (target: string) =
    let specifyDir = Path.Combine(target, ".specify")
    Directory.Exists(specifyDir)
    && (Directory.Exists(Path.Combine(specifyDir, "templates"))
        || Directory.Exists(Path.Combine(specifyDir, "workflows"))
        || File.Exists(Path.Combine(specifyDir, "memory", "constitution.md")))

let private specKitEnabled (target: string) =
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

let probe (target: string) : Readiness =
    if not (specKitEnabled target) then
        DegradedDisabled
    elif not (trySpecifyVersion ()) then
        CliMissing
    elif not (isInitialized target) then
        NotInitialized
    else
        Ok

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
        try
            let psi =
                ProcessStartInfo(
                    FileName = "specify",
                    // --force: our scaffold already created files; init merges (settings are guarded by the caller)
                    Arguments = $"init --here --force --integration {integrationKey integration}",
                    WorkingDirectory = target,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                )
            use proc = Process.Start(psi)
            if isNull proc then
                eprintfn "ERROR failed to start specify init"
                2
            else
                let stdout = proc.StandardOutput.ReadToEnd()
                let stderr = proc.StandardError.ReadToEnd()
                proc.WaitForExit()
                if not (String.IsNullOrWhiteSpace(stdout)) then printfn "%s" stdout
                if not (String.IsNullOrWhiteSpace(stderr)) then eprintfn "%s" stderr
                if proc.ExitCode = 0 then
                    printfn "OK Spec Kit initialized (integration=%s)" integration
                    0
                else
                    eprintfn "ERROR specify init failed (exit %d). Initialize manually: specify init --here --force --integration %s" proc.ExitCode (integrationKey integration)
                    proc.ExitCode
        with ex ->
            eprintfn "ERROR specify init: %s" ex.Message
            2

let private installedIntegrations (target: string) =
    let path = Path.Combine(target, ".specify", "integration.json")
    if not (File.Exists(path)) then
        []
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText(path))
            match doc.RootElement.TryGetProperty("installed_integrations") with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                arr.EnumerateArray() |> Seq.choose (fun e -> e.GetString() |> Option.ofObj) |> Seq.toList
            | _ ->
                match doc.RootElement.TryGetProperty("integration") with
                | true, v when v.ValueKind = JsonValueKind.String -> [ v.GetString() ]
                | _ -> []
        with _ ->
            []

/// Multi-IDE: install a Spec Kit integration per host (additive; never switches the default).
let ensureIntegrations (target: string) (hosts: string list) =
    if probe target = Ok then
        let installed = installedIntegrations target
        for host in hosts |> List.filter (fun h -> h <> "manual" && h <> "agents-md") do
            let key = integrationKey host
            if not (List.contains key installed || List.contains host installed) then
                try
                    let psi =
                        ProcessStartInfo(
                            FileName = "specify",
                            Arguments = $"integration install {key}",
                            WorkingDirectory = target,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        )
                    use proc = Process.Start(psi)
                    let _ = proc.StandardOutput.ReadToEnd()
                    let err = proc.StandardError.ReadToEnd()
                    proc.WaitForExit()
                    if proc.ExitCode = 0 then
                        printfn "OK Spec Kit integration installed: %s" key
                    else
                        eprintfn "WARN specify integration install %s failed (exit %d): %s" key proc.ExitCode (err.Trim())
                with ex ->
                    eprintfn "WARN specify integration install %s: %s" key ex.Message
