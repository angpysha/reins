module Agentic.Tool.Dashboard

// `agentic-tool dashboard`: thin launcher of scripts/dashboard.ps1 (workspace hub and per-workspace pages).
//
// The dashboard is read-only with respect to runs (spec 014): it never resumes an engine run, never supplies a gate
// verdict and never writes a session file or the per-user run state. Run data comes from the read-only
// `agentic-tool runs --snapshot` (RunView.fs); the script is told how to call this same binary through
// AGENTIC_TOOL_EXE / AGENTIC_TOOL_DLL.

open System
open System.Diagnostics
open System.IO
open System.Reflection
open Agentic.Tool.PipelineHome
open Agentic.Tool.Registry

let private findDashboardScript (pipelineHome: string) =
    let candidates =
        [ Path.Combine(pipelineHome, "scripts", "dashboard.ps1")
          Path.Combine(pipelineHome, "scripts", "session-ui.ps1") ]
    candidates |> List.tryFind File.Exists

type DashboardOptions =
    { Target: string
      Port: int
      RegisterPath: string option
      Smoke: bool
      GenerateOnly: bool
      Serve: bool
      Detail: string option }

/// The refusal of the removed resume flags (`--resume-run`, `--resume-input`): the dashboard does not advance runs.
let resumeRemovedMessage =
    "dashboard --resume-run/--resume-input were removed: the dashboard is read-only and never resumes a run or supplies a gate verdict. "
    + "A gate is answered by the human in the host chat with the gate word (e.g. approve or reject); the run is advanced only by: agentic-tool step next <session>"

/// Parse `agentic-tool dashboard` arguments. Raises ArgumentException (exit 1 with the message) on a bad argument,
/// including the removed resume flags.
let parseArgs (cwd: string) (args: string list) : DashboardOptions =
    let mutable target = cwd
    let mutable port = 8765
    let mutable registerPath: string option = None
    let mutable smoke = false
    let mutable generateOnly = false
    let mutable serve = false
    let mutable detail: string option = None
    let mutable i = 0
    let arr = args |> List.toArray
    let value (flag: string) =
        if i + 1 >= arr.Length then raise (ArgumentException($"missing value for {flag}"))
        arr.[i + 1]
    while i < arr.Length do
        match arr.[i] with
        | "--target" ->
            target <- normalizePath (value "--target")
            i <- i + 2
        | "--port" ->
            let v = value "--port"
            match Int32.TryParse v with
            | true, n when n > 0 && n < 65536 -> port <- n
            | _ -> raise (ArgumentException($"--port needs a number from 1 to 65535, got '{v}'"))
            i <- i + 2
        | "--register" ->
            registerPath <- Some(normalizePath (value "--register"))
            i <- i + 2
        | "--smoke" ->
            smoke <- true
            i <- i + 1
        | "--generate-only" ->
            generateOnly <- true
            i <- i + 1
        | "--serve" ->
            serve <- true
            i <- i + 1
        | "--detail" ->
            detail <- Some(normalizePath (value "--detail"))
            i <- i + 2
        | "--resume-run"
        | "--resume-input" -> raise (ArgumentException(resumeRemovedMessage))
        | unknown -> raise (ArgumentException($"unknown dashboard arg: {unknown}"))
    { Target = target
      Port = port
      RegisterPath = registerPath
      Smoke = smoke
      GenerateOnly = generateOnly
      Serve = serve
      Detail = detail }

/// How the script calls this binary again: the process path, plus the entry assembly when the process is the
/// `dotnet` host (`dotnet Agentic.Tool.dll`).
let private selfInvocation () : string option * string option =
    let exe = Environment.ProcessPath |> Option.ofObj
    let isHost =
        match exe with
        | Some p ->
            let n = Path.GetFileNameWithoutExtension(p)
            n.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        | None -> false
    let dll =
        if isHost then
            Assembly.GetEntryAssembly() |> Option.ofObj |> Option.map (fun a -> a.Location) |> Option.filter (fun l -> l <> "")
        else None
    exe, dll

let run (opts: DashboardOptions) (pipelineHome: string) =
    match opts.RegisterPath with
    | Some p ->
        let full = Path.GetFullPath(p)
        register full "manual" None |> ignore
        printfn "OK registered workspace: %s" full
        printfn "  registry: %s" (registryPath ())
        0
    | None ->
        match findDashboardScript pipelineHome with
        | None ->
            eprintfn "ERROR dashboard script not found under %s/scripts/" pipelineHome
            2
        | Some script ->
            let psi = ProcessStartInfo(FileName = "pwsh", UseShellExecute = false)
            for a in [ "-NoProfile"; "-File"; script; "-RepoRoot"; opts.Target; "-Port"; string opts.Port ] do
                psi.ArgumentList.Add(a)
            if opts.Smoke then psi.ArgumentList.Add("-Smoke")
            if opts.GenerateOnly then psi.ArgumentList.Add("-GenerateOnly")
            if opts.Serve then psi.ArgumentList.Add("-Serve")
            match opts.Detail with
            | Some d ->
                psi.ArgumentList.Add("-Detail")
                psi.ArgumentList.Add(d)
            | None -> ()
            let exe, dll = selfInvocation ()
            match exe with
            | Some e -> psi.Environment["AGENTIC_TOOL_EXE"] <- e
            | None -> ()
            match dll with
            | Some d -> psi.Environment["AGENTIC_TOOL_DLL"] <- d
            | None -> ()
            match Process.Start(psi) with
            | null ->
                eprintfn "ERROR failed to start pwsh for dashboard"
                2
            | proc ->
                use _ = proc
                proc.WaitForExit()
                proc.ExitCode
