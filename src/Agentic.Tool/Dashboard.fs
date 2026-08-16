module Agentic.Tool.Dashboard

open System
open System.Diagnostics
open System.IO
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
      Detail: string option
      ResumeRun: string option
      ResumeInput: string }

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
            let parts = ResizeArray<string>()
            parts.Add("-NoProfile")
            parts.Add("-File")
            parts.Add(script)
            parts.Add("-RepoRoot")
            parts.Add(opts.Target)
            parts.Add("-Port")
            parts.Add(string opts.Port)
            if opts.Smoke then parts.Add("-Smoke")
            if opts.GenerateOnly then parts.Add("-GenerateOnly")
            if opts.Serve then parts.Add("-Serve")
            match opts.Detail with
            | Some d ->
                parts.Add("-Detail")
                parts.Add(d)
            | None -> ()
            match opts.ResumeRun with
            | Some rid ->
                parts.Add("-ResumeRun")
                parts.Add(rid)
                parts.Add("-ResumeInput")
                parts.Add(opts.ResumeInput)
            | None -> ()
            let args =
                String.Join(" ", parts |> Seq.map (fun a -> if a.Contains(" ") then $"\"{a}\"" else a))
            let psi =
                ProcessStartInfo(
                    FileName = "pwsh",
                    Arguments = args,
                    UseShellExecute = false
                )
            match Process.Start(psi) with
            | null ->
                eprintfn "ERROR failed to start pwsh for dashboard"
                2
            | proc ->
                use _ = proc
                proc.WaitForExit()
                proc.ExitCode
