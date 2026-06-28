module Agentic.Tool.PipelineHome

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices

let jsonOptions = System.Text.Json.JsonSerializerOptions(WriteIndented = true)

let normalizePath (path: string) =
    Path.GetFullPath(path)

let rec findPipelineHomeFrom (startDir: DirectoryInfo) =
    let coreDir = Path.Combine(startDir.FullName, "core")
    if Directory.Exists(coreDir) then
        Some startDir.FullName
    else
        match startDir.Parent with
        | null -> None
        | parent -> findPipelineHomeFrom parent

let resolvePipelineHome () =
    match Environment.GetEnvironmentVariable("AI_PIPELINE_HOME") with
    | null
    | "" ->
        let baseDir = DirectoryInfo(AppContext.BaseDirectory)
        match findPipelineHomeFrom baseDir with
        | Some home -> home
        | None ->
            raise (
                InvalidOperationException(
                    "Unable to resolve pipeline home. Set AI_PIPELINE_HOME to the package root."
                )
            )
    | envHome when String.IsNullOrWhiteSpace(envHome) ->
        let baseDir = DirectoryInfo(AppContext.BaseDirectory)
        match findPipelineHomeFrom baseDir with
        | Some home -> home
        | None ->
            raise (
                InvalidOperationException(
                    "Unable to resolve pipeline home. Set AI_PIPELINE_HOME to the package root."
                )
            )
    | envHome -> normalizePath envHome

let resolveTargetHome (target: string) =
    let agentsHome = Path.Combine(target, ".agents", "pipeline.home")
    if File.Exists(agentsHome) then
        File.ReadAllText(agentsHome).Trim()
    else
        resolvePipelineHome ()

let runProcess (fileName: string) (arguments: string) =
    let psi = ProcessStartInfo()
    psi.FileName <- fileName
    psi.Arguments <- arguments
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- false
    psi.RedirectStandardError <- false

    let p = Process.Start(psi)
    if isNull p then
        raise (InvalidOperationException($"Failed to start process: {fileName}"))
    else
        use proc = p
        proc.WaitForExit()
        proc.ExitCode

let quote (value: string) = "\"" + value.Replace("\"", "\\\"") + "\""

/// Pipeline scripts are PowerShell Core (.ps1) on all platforms.
let scriptExtension () = ".ps1"

let private commandExists (name: string) =
    if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
        not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PATH")))
        && (
            try
                runProcess "where.exe" name = 0
            with _ ->
                false
        )
    else
        runProcess "sh" $"-c \"command -v {name}\"" = 0

let private shellForScript (scriptPath: string) =
    if commandExists "pwsh" then
        "pwsh", $"-NoProfile -File {quote scriptPath}"
    elif commandExists "powershell" then
        "powershell", $"-NoProfile -File {quote scriptPath}"
    else
        raise (InvalidOperationException("PowerShell Core (pwsh) is required. Install: https://aka.ms/powershell"))

/// Resolve `sync-to-host` / `verify-pipeline` (base name, no extension).
let resolvePipelineScript (target: string) (pipelineHome: string) (baseName: string) =
    let fileName = baseName + scriptExtension ()
    let fromTarget = Path.Combine(target, ".agents", "scripts", fileName)
    if File.Exists(fromTarget) then
        fromTarget
    else
        let fromPipeline = Path.Combine(pipelineHome, "scripts", fileName)
        if File.Exists(fromPipeline) then
            fromPipeline
        else
            raise (FileNotFoundException($"'{fileName}' not found."))

let runPipelineScript (scriptPath: string) (arguments: string) =
    let fileName, prefixArgs = shellForScript scriptPath
    runProcess fileName $"{prefixArgs} {arguments}"

let copyFileIfExists (sourcePath: string) (targetPath: string) =
    if File.Exists(sourcePath) then
        let targetDir = Path.GetDirectoryName(targetPath)
        if not (String.IsNullOrWhiteSpace(targetDir)) then
            Directory.CreateDirectory(targetDir) |> ignore
        File.Copy(sourcePath, targetPath, true)

let rec recCopyDirectory (sourceDir: string) (targetDir: string) =
    if not (Directory.Exists(sourceDir)) then
        ()
    else
        Directory.CreateDirectory(targetDir) |> ignore
        for file in Directory.GetFiles(sourceDir) do
            let fileName = Path.GetFileName(file)
            File.Copy(file, Path.Combine(targetDir, fileName), true)
        for directory in Directory.GetDirectories(sourceDir) do
            let dirName = Path.GetFileName(directory)
            recCopyDirectory directory (Path.Combine(targetDir, dirName))

let ensureDir (path: string) =
    Directory.CreateDirectory(path) |> ignore
