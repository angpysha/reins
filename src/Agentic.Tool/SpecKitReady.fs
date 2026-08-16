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
                    Arguments = $"init . --integration {integration}",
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
                    eprintfn "ERROR specify init failed (exit %d). Initialize manually: specify init . --integration %s" proc.ExitCode integration
                    proc.ExitCode
        with ex ->
            eprintfn "ERROR specify init: %s" ex.Message
            2
