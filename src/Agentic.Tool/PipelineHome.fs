module Agentic.Tool.PipelineHome

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open YamlDotNet.RepresentationModel

let jsonOptions = System.Text.Json.JsonSerializerOptions(WriteIndented = true)

let csv (items: string seq) = String.Join(", ", items)
let bars (items: string seq) = String.Join(" | ", items)

let normalizePath (path: string) =
    Path.GetFullPath(path)

let loadYamlRoot (path: string) : Result<YamlMappingNode, string> =
    // the read of a pipe would wait for good
    if PathSafety.isSpecialFile path then Error "it is no regular file" else
    try
        use reader = new StreamReader(path)
        let stream = YamlStream()
        stream.Load(reader)
        if stream.Documents.Count = 0 then
            Error "empty document"
        else
            match stream.Documents[0].RootNode with
            | :? YamlMappingNode as m -> Ok m
            | _ -> Error "root is not a mapping"
    with ex ->
        Error ex.Message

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
    | envHome when Directory.Exists envHome -> normalizePath envHome
    | envHome -> raise (InvalidOperationException $"AI_PIPELINE_HOME is {envHome}, and there is no such folder. Set it to the package root, or unset it")

/// The version of the package that runs, with what stands after a `-`: 0.11.1-beta.5.1. The catalog version is in `VERSION`.
let packageVersion () : string =
    let asm = Reflection.Assembly.GetExecutingAssembly()
    match asm.GetCustomAttributes(typeof<Reflection.AssemblyInformationalVersionAttribute>, false) with
    | [| :? Reflection.AssemblyInformationalVersionAttribute as a |] -> a.InformationalVersion.Split('+')[0]
    | _ -> string (asm.GetName().Version)

/// Where the rules a workspace is checked by lie, by its `.agents/pipeline.home`.
type TargetHome =
    /// There, or not recorded: then that of the `reins` that runs.
    | Home of string
    /// It was the folder of this version in a tool store, and an update of the tool removed it.
    | Removed of version: string
    /// It is another folder, which somebody chose, and it is gone. The folder, or why it is not known.
    | Gone of string

/// `<any>/.store/reins/<version>/…`: where `dotnet tool` unpacks the package, which was `Agentic.Tool` before.
let private storeRx = Text.RegularExpressions.Regex(@"[\\/]\.store[\\/](?:reins|agentic\.tool)[\\/]([^\\/]+)", Text.RegularExpressions.RegexOptions.IgnoreCase)

/// What the tool check of a card goes by (Tools.fs), below a folder of reins.
let private toolRules (home: string) : string = Path.Combine(home, "core", "tools.yml")

let targetHome (target: string) : TargetHome =
    let agentsHome = FileInfo(Path.Combine(target, ".agents", "pipeline.home"))
    // a link to nothing and a folder in its place are not the same as none
    if not (agentsHome.Exists || not (isNull agentsHome.LinkTarget) || Directory.Exists agentsHome.FullName) then Home(resolvePipelineHome ())
    else
        // one line: it is shown to the human and to the agent
        match (try (if PathSafety.isSpecialFile agentsHome.FullName then None else Some((File.ReadAllText(agentsHome.FullName).Trim().Split '\n')[0] |> String.filter (Char.IsControl >> not))) with _ -> None) with
        | None -> Gone "the file cannot be read"
        | Some "" -> Gone "it names none"
        | Some home ->
            let store = storeRx.Match home
            // a file in use can keep a part of a removed version
            if store.Success && not (File.Exists(toolRules home)) then Removed store.Groups[1].Value
            elif Directory.Exists home then Home home
            else Gone home

/// Why the rules of a workspace are not there, or not those it was installed with. The first is an error, the second a warning
/// for the human: the rules of the `reins` that runs are used then.
let homeFault (target: string) : string option =
    match targetHome target with
    | Gone home -> Some $"the folder of reins that .agents/pipeline.home names is not there: {home}, so the rules of this workspace are not known. Put it back, or run reins update, which records the reins that runs"
    | _ -> None

let homeNote (target: string) : string option =
    match targetHome target with
    | Removed version ->
        let used = resolvePipelineHome ()
        let isOwn = findPipelineHomeFrom (DirectoryInfo AppContext.BaseDirectory) |> Option.exists (fun own -> Path.TrimEndingDirectorySeparator own = Path.TrimEndingDirectorySeparator used)
        let rules = if isOwn then $"the rules of the one that runs ({packageVersion ()}) are used" else $"the rules in {used} are used, the folder AI_PIPELINE_HOME names"
        Some $"this workspace was installed by another reins ({version}), which is not there any more, so {rules}. reins update brings the workspace in step"
    | _ -> None

/// Why no tool is checked before a card goes out: nothing else would say so. Only for the commands that check tools.
let toolsNote (target: string) : string option =
    let withoutRules (home: string) : string option =
        let file = toolRules home
        let effect = "so no tool is checked before a card goes out. Correct that, or run reins update, which records the reins that runs"
        if not (File.Exists file) then Some $"there is no core/tools.yml in {home}, the folder of reins this workspace goes by, {effect}"
        else
            match loadYamlRoot file |> Result.map (fun root -> root.Children.TryGetValue(YamlScalarNode "tools")) with
            | Ok(true, (:? YamlSequenceNode)) -> None
            | Ok _ -> Some $"{file} cannot be read (it has no list 'tools'), {effect}"
            | Error why -> Some $"{file} cannot be read ({String.filter (Char.IsControl >> not) why}), {effect}"
    match targetHome target with
    | Home home -> withoutRules home
    | Removed _ -> withoutRules (resolvePipelineHome ())
    | Gone _ -> None

/// All of it, for the start of a session, the dashboard and the panel.
let homeLines (target: string) : string list =
    try [ homeFault; homeNote; toolsNote ] |> List.choose (fun f -> f target) with ex -> [ ex.Message ]

/// The folder with the rules of a workspace. Fails when it is one that somebody chose and that is gone: a check without its rules
/// would pass in silence.
let resolveTargetHome (target: string) : string =
    match targetHome target with
    | Home home -> home
    | Removed _ -> resolvePipelineHome ()
    | Gone _ -> raise (InvalidOperationException (homeFault target).Value)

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
        runProcess "sh" $"-c \"command -v {name} >/dev/null 2>&1\"" = 0

let private shellForScript (scriptPath: string) =
    if commandExists "pwsh" then
        "pwsh", $"-NoProfile -File {quote scriptPath}"
    elif commandExists "powershell" then
        "powershell", $"-NoProfile -File {quote scriptPath}"
    else
        raise (InvalidOperationException("PowerShell Core (pwsh) is required. Install: https://aka.ms/powershell"))

/// True when a PowerShell to run the pipeline scripts (`sync-to-host`) is on PATH.
let canRunPipelineScripts () = commandExists "pwsh" || commandExists "powershell"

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
            PathSafety.SafeDir.CreateDirectory(targetDir) |> ignore
        PathSafety.SafeFile.Copy(sourcePath, targetPath, true)

let rec recCopyDirectory (sourceDir: string) (targetDir: string) =
    if not (Directory.Exists(sourceDir)) then
        ()
    else
        PathSafety.SafeDir.CreateDirectory(targetDir) |> ignore
        for file in Directory.GetFiles(sourceDir) do
            let fileName = Path.GetFileName(file)
            PathSafety.SafeFile.Copy(file, Path.Combine(targetDir, fileName), true)
        for directory in Directory.GetDirectories(sourceDir) do
            let dirName = Path.GetFileName(directory)
            recCopyDirectory directory (Path.Combine(targetDir, dirName))

let ensureDir (path: string) =
    PathSafety.SafeDir.CreateDirectory(path) |> ignore

/// N2: true when the host sync can run for `target` now: PowerShell is on PATH and the catalog's
/// `sync-to-host.ps1 -Check` (a dry run, no writes) exits 0. Nothing destructive happens in a host folder otherwise.
/// Memoised per target and host list for one process.
let private syncChecks = Collections.Concurrent.ConcurrentDictionary<string, bool>()

let syncCanRun (pipelineHome: string) (target: string) (hosts: string list) : bool =
    let hostCsv = String.Join(",", hosts)
    syncChecks.GetOrAdd(
        target + "|" + hostCsv,
        fun _ ->
            canRunPipelineScripts ()
            && (let script = Path.Combine(pipelineHome, "scripts", "sync-to-host" + scriptExtension ())
                File.Exists script
                && (try runPipelineScript script $"-Target {quote target} -AgentHost {quote hostCsv} -Check" = 0 with _ -> false))
    )
