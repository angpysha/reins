open System
open System.IO
open Agentic.Tool
open Agentic.Tool.PipelineHome
open Agentic.Tool.HostDetect
open Agentic.Tool.HostProject

type CommonOptions =
    { Target: string
      Host: string option
      Force: bool
      From: string option
      /// Some true = --preserve-user; Some false = --discard-user; None = default preserve
      PreserveUser: bool option }

let private log message = printfn "  %s" message

let private ok message =
    printfn "\u001b[32mOK\u001b[0m %s" message

let private warn message =
    eprintfn "\u001b[33mWARN\u001b[0m %s" message

let private fail message =
    eprintfn "\u001b[31mERROR\u001b[0m %s" message
    1

let private writeManifestStub (target: string) (host: string) (forceWrite: bool) =
    let manifestPath = Path.Combine(target, "pipeline.manifest.json")
    if File.Exists(manifestPath) && not forceWrite then
        warn "pipeline.manifest.json exists — keeping it (use --force to overwrite)"
    else
        let templatePath = Path.Combine(resolvePipelineHome (), "pipeline.manifest.template.json")
        if File.Exists(templatePath) then
            let content = File.ReadAllText(templatePath).Replace("REPLACE_ME", DirectoryInfo(target).Name)
            File.WriteAllText(manifestPath, content)
        else
            let projectName = DirectoryInfo(target).Name
            File.WriteAllText(
                manifestPath,
                $"""{{
  "pipeline_version": "1",
  "status": "needs_adapt",
  "host": "{host}",
  "catalog_home": ".agents/pipeline.home",
  "recommendation": ".agents/pipeline.recommendation.json",
  "project": {{ "name": "{projectName}", "brief": "PROJECT.md", "default_lane": "full" }},
  "tracker": {{ "type": "beads", "prefix": "task" }},
  "pr": {{ "type": "manual", "org": "", "project": "", "repo": "", "target_branch": "main", "branch_prefix": {{ "feature": "feature/", "fix": "fix/", "chore": "chore/" }} }},
  "build": {{ "command": "" }},
  "test": {{
    "command": "",
    "filter": "",
    "results": {{
      "directory": "TestResults",
      "trx": "TestResults/test-results.trx",
      "cobertura": "TestResults/coverage/cobertura.xml",
      "summary": "TestResults/azure-devops-results.json"
    }}
  }},
  "format": {{ "command": "" }},
  "dotgraph": {{ "toolVersion": "0.3.0", "snapshot": ".dotgraph.json" }},
  "artifacts": {{
    "intake": "docs/sdlc/requirements/INTAKE-{{id}}.md",
    "requirements": "docs/sdlc/requirements/REQ-{{id}}-{{slug}}.md",
    "sdd": "docs/sdlc/design/SDD-{{id}}-{{slug}}.md",
    "tdd": "docs/sdlc/design/TDD-{{id}}-{{slug}}.md",
    "plan": "docs/sdlc/design/IMPLEMENTATION-PLAN-{{id}}.md",
    "adr": "docs/sdlc/adr/{{n}}-{{slug}}.md",
    "test_report": "docs/sdlc/test-reports/TEST-{{id}}-{{slug}}.md",
    "openapi": "docs/sdlc/api/OAPI-{{id}}-{{slug}}.yaml",
    "openapi_brief": "docs/sdlc/api/OAPI-{{id}}-{{slug}}-brief.md",
    "graphql": "docs/sdlc/api/GQL-{{id}}-{{slug}}.graphql",
    "graphql_brief": "docs/sdlc/api/GQL-{{id}}-{{slug}}-brief.md",
    "grpc_proto": "docs/sdlc/api/GRPC-{{id}}-{{slug}}.proto",
    "grpc_brief": "docs/sdlc/api/GRPC-{{id}}-{{slug}}-brief.md"
  }},
  "gates": {{
    "requirements": ".cursor/skills/sdlc-orchestrator/scripts/validate-requirements.ps1",
    "design": ".cursor/skills/sdlc-orchestrator/scripts/validate-design.ps1",
    "tasks": ".cursor/skills/sdlc-orchestrator/scripts/validate-tasks.ps1",
    "dev": ".cursor/skills/sdlc-orchestrator/scripts/run-dev-gate.ps1",
    "test": ".cursor/skills/sdlc-orchestrator/scripts/run-test-gate.ps1"
  }},
  "checkpoints": {{ "dir": "_code_agent" }},
  "packs": [],
  "packs_extra": [],
  "agents": [],
  "agents_extra": [],
  "agents_disable": [],
  "features": {{}},
  "code_search": {{ "primary": "codesearch", "codebase_name": "" }},
  "spec_kit": {{ "enabled": true, "integration": "{host}", "dir": ".specify", "specs_dir": "specs", "constitution": ".specify/memory/constitution.md" }}
}}"""
            )
        ok "wrote pipeline.manifest.json (status: needs_adapt)"

let private updateGitignore (target: string) =
    let gitignorePath = Path.Combine(target, ".gitignore")
    if not (File.Exists(gitignorePath)) then
        File.WriteAllText(gitignorePath, String.Empty)
    let lines = File.ReadAllLines(gitignorePath) |> Array.toList
    if not (lines |> List.contains "_code_agent/") then
        File.AppendAllText(gitignorePath, "_code_agent/" + Environment.NewLine)

let private minimalScaffold (target: string) (pipelineHome: string) =
    log $"minimal install into: {target}"

    let dirs =
        [ ".agents/scripts"
          "_code_agent"
          "docs/sdlc/requirements"
          "docs/sdlc/design"
          "docs/sdlc/test-reports"
          "docs/sdlc/adr" ]

    for dir in dirs do
        ensureDir (Path.Combine(target, dir))

    copyFileIfExists
        (Path.Combine(pipelineHome, "core", "SKILL.md"))
        (Path.Combine(target, ".agents", "SKILL.md"))

    for preSkill in [ "project-intake"; "spec-kit" ] do
        let skillSrc = Path.Combine(pipelineHome, "core", "skills", preSkill)
        let skillDst = Path.Combine(target, ".agents", "skills", preSkill)
        if Directory.Exists(skillSrc) then
            recCopyDirectory skillSrc skillDst

    ensureDir (Path.Combine(target, ".agents", "rules"))
    for preRule in [ "spec-kit.mdc"; "code-search.mdc"; "catalog-refresh.mdc"; "beads.mdc" ] do
        let ruleSrc = Path.Combine(pipelineHome, "core", "rules", preRule)
        let ruleDst = Path.Combine(target, ".agents", "rules", preRule)
        if File.Exists(ruleSrc) then
            copyFileIfExists ruleSrc ruleDst

    for name in [ "sync-to-host"; "verify-pipeline" ] do
        copyFileIfExists
            (Path.Combine(pipelineHome, "scripts", name + scriptExtension ()))
            (Path.Combine(target, ".agents", "scripts", name + scriptExtension ()))

    let libSrc = Path.Combine(pipelineHome, "scripts", "lib")
    let libDst = Path.Combine(target, ".agents", "scripts", "lib")
    if Directory.Exists(libSrc) then
        recCopyDirectory libSrc libDst

    File.WriteAllText(Path.Combine(target, ".agents", "pipeline.home"), pipelineHome + Environment.NewLine)

let private printNextSteps () =
    printfn ""
    printfn "Next steps:"
    printfn "  1. In your agent host, run: Run .agents adapt"
    printfn "       (greenfield: creates PROJECT.md via project-intake, then stack-selector + apply)"
    printfn "  2. Code discovery uses codesearch MCP → default tools."
    printfn "  3. Spec Kit: install ensures specify CLI + init when possible; or:"
    printfn "       uv tool install specify-cli --from git+https://github.com/github/spec-kit.git"
    printfn "       specify init . --integration cursor"
    printfn "  4. Dashboard hub: agentic-tool dashboard"
    printfn "  5. Then: \"Run SDLC for: {your feature}\" (lane confirm → pipeline-* workflow)"
    printfn ""
    printfn "Safe catalog refresh after updating agentic-tool (preserves user overlays by default):"
    printfn "  agentic-tool apply --target . && agentic-tool sync --host auto && agentic-tool verify"
    printfn "  (apply prompts to save user skills/agents/hooks/rules; default Y; use --discard-user to opt out)"
    printfn "Re-adapt only when stack/packs/PROJECT.md change: Run .agents adapt --update"

let private parseCommonOptions (args: string array) =
    let mutable i = 0
    let mutable target = Directory.GetCurrentDirectory()
    let mutable host: string option = None
    let mutable forceWrite = false
    let mutable fromPath: string option = None
    let mutable preserveUser: bool option = None

    while i < args.Length do
        match args.[i] with
        | "--target" ->
            if i + 1 >= args.Length then
                raise (ArgumentException("missing value for --target"))
            target <- normalizePath args.[i + 1]
            i <- i + 2
        | "--host" ->
            if i + 1 >= args.Length then
                raise (ArgumentException("missing value for --host"))
            host <- parseHostArg args.[i + 1]
            i <- i + 2
        | "--from" ->
            if i + 1 >= args.Length then
                raise (ArgumentException("missing value for --from"))
            fromPath <- Some(normalizePath args.[i + 1])
            i <- i + 2
        | "--force" ->
            forceWrite <- true
            i <- i + 1
        | "--preserve-user" ->
            if preserveUser = Some false then
                raise (ArgumentException("cannot combine --preserve-user and --discard-user"))
            preserveUser <- Some true
            i <- i + 1
        | "--discard-user" ->
            if preserveUser = Some true then
                raise (ArgumentException("cannot combine --preserve-user and --discard-user"))
            preserveUser <- Some false
            i <- i + 1
        | unknown ->
            raise (ArgumentException($"unknown arg: {unknown}"))

    { Target = target
      Host = host
      Force = forceWrite
      From = fromPath
      PreserveUser = preserveUser }

let private syncHostArg (options: CommonOptions) (target: string) =
    match options.Host with
    | Some "all" -> "all"
    | Some h -> h
    | None ->
        let hosts = detectHosts target
        if hosts.Length > 1 then "all" else primaryHost hosts

let private cmdSync (options: CommonOptions) (pipelineHome: string) =
    let scriptPath = resolvePipelineScript options.Target pipelineHome "sync-to-host"
    let host = syncHostArg options options.Target
    let exitCode = runPipelineScript scriptPath $"{quote options.Target} {quote host}"
    if exitCode = 0 then 0 else fail "sync step failed"

let private cmdVerify (options: CommonOptions) (pipelineHome: string) =
    let scriptPath = resolvePipelineScript options.Target pipelineHome "verify-pipeline"
    runPipelineScript scriptPath $"{quote options.Target}"

let private mcpHostForCodesearch (host: string) =
    match host with
    | "cursor"
    | "claude"
    | "windsurf" -> Some host
    | _ -> None

let private runCodesearchInstall (target: string) (pipelineHome: string) (detectedHost: string) =
    let scriptPath =
        Path.Combine(pipelineHome, "core", "skills", "codesearch-install", "scripts", "install-codesearch.ps1")

    if File.Exists(scriptPath) then
        log "checking codesearch (semantic search MCP)..."

        let mcpArgs =
            match mcpHostForCodesearch detectedHost with
            | Some h -> $" -ConfigureMcp -McpHost {h}"
            | None -> ""

        let args = $"-Target {quote target} -AddToPath{mcpArgs}"

        try
            let exitCode = runPipelineScript scriptPath args
            if exitCode = 0 then
                ok "codesearch ready"
            else
                warn "codesearch install failed (non-fatal) — run 'codesearch-install' skill manually later"
        with ex ->
            warn $"codesearch install skipped: {ex.Message}"

let private cmdInstall (options: CommonOptions) (pipelineHome: string) =
    let coreDir = Path.Combine(pipelineHome, "core")
    if not (Directory.Exists(coreDir)) then
        fail $"package core not found at {coreDir}"
    else
        minimalScaffold options.Target pipelineHome
        let detectedHost = projectHosts options.Target pipelineHome options.Host options.Force
        writeManifestStub options.Target detectedHost options.Force
        updateGitignore options.Target
        ok $"detected host: {detectedHost}"
        runCodesearchInstall options.Target pipelineHome detectedHost
        let integration = SpecKitReady.integrationFromManifest options.Target detectedHost
        let initExit = SpecKitReady.tryInit options.Target integration
        if initExit <> 0 then
            warn "Spec Kit init incomplete — see messages above (cli_missing / init failure)"
        try
            Registry.register options.Target "install" None |> ignore
            ok $"registered workspace in {Registry.registryPath ()}"
        with ex ->
            warn $"workspace registry: {ex.Message}"
        ok "install complete (adapt skill only — run '.agents adapt' to extract catalog)"
        printNextSteps ()
        0

let private cmdApply (options: CommonOptions) (pipelineHome: string) =
    let home = resolveTargetHome options.Target
    let overlayFlags: OverlayPreserve.OverlayCliFlags =
        { PreserveUser = options.PreserveUser
          Force = options.Force }
    let exitCode = Apply.runApply options.Target home options.From options.Force overlayFlags
    if exitCode <> 0 then
        exitCode
    else
        let syncExit = cmdSync options pipelineHome
        if syncExit <> 0 then
            syncExit
        else
            cmdVerify options pipelineHome

let private parseDashboardArgs (args: string list) : Dashboard.DashboardOptions =
    let mutable target = Directory.GetCurrentDirectory()
    let mutable port = 8765
    let mutable registerPath: string option = None
    let mutable smoke = false
    let mutable generateOnly = false
    let mutable serve = false
    let mutable detail: string option = None
    let mutable resumeRun: string option = None
    let mutable resumeInput = "spec_verdict=approve"
    let mutable i = 0
    let arr = args |> List.toArray
    while i < arr.Length do
        match arr.[i] with
        | "--target" ->
            if i + 1 >= arr.Length then raise (ArgumentException("missing value for --target"))
            target <- normalizePath arr.[i + 1]
            i <- i + 2
        | "--port" ->
            if i + 1 >= arr.Length then raise (ArgumentException("missing value for --port"))
            port <- int arr.[i + 1]
            i <- i + 2
        | "--register" ->
            if i + 1 >= arr.Length then raise (ArgumentException("missing value for --register"))
            registerPath <- Some(normalizePath arr.[i + 1])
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
            if i + 1 >= arr.Length then raise (ArgumentException("missing value for --detail"))
            detail <- Some(normalizePath arr.[i + 1])
            i <- i + 2
        | "--resume-run" ->
            if i + 1 >= arr.Length then raise (ArgumentException("missing value for --resume-run"))
            resumeRun <- Some arr.[i + 1]
            i <- i + 2
        | "--resume-input" ->
            if i + 1 >= arr.Length then raise (ArgumentException("missing value for --resume-input"))
            resumeInput <- arr.[i + 1]
            i <- i + 2
        | unknown -> raise (ArgumentException($"unknown dashboard arg: {unknown}"))
    { Target = target
      Port = port
      RegisterPath = registerPath
      Smoke = smoke
      GenerateOnly = generateOnly
      Serve = serve
      Detail = detail
      ResumeRun = resumeRun
      ResumeInput = resumeInput }

let private printHelp () =
    printfn "agentic-tool — universal AI dev pipeline installer."
    printfn ""
    printfn "Usage:"
    printfn "  agentic-tool install [--target DIR] [--host auto|cursor|claude|windsurf|codex|all|manual] [--force]"
    printfn "  agentic-tool apply   [--target DIR] [--from recommendation.json] [--force]"
    printfn "                       [--preserve-user | --discard-user]"
    printfn "  agentic-tool sync    [--target DIR] [--host ...]"
    printfn "  agentic-tool verify  [--target DIR]"
    printfn "  agentic-tool dashboard [--target DIR] [--port N] [--register PATH] [--smoke] [--generate-only] [--serve]"
    printfn "                         [--detail DIR] [--resume-run ID] [--resume-input key=value]"
    printfn "  agentic-tool speckit-packages list|install|update [--target DIR] [--file PATH] [--id ID]"
    printfn "  agentic-tool checkpoint <command> <session> [args...]"
    printfn "  agentic-tool toon encode [--file PATH | --stdin] [--stats]"
    printfn "  agentic-tool version"
    printfn ""
    printfn "Catalog lives in the tool package. apply preserves user-created skills, agents, hooks, and rules by default."
    printfn "Before overwriting, apply lists non-catalog overlays and asks [Y/n] (TTY); non-interactive defaults to preserve."
    printfn "  --preserve-user   keep user overlays (default)"
    printfn "  --discard-user    allow catalog to overwrite colliding user overlays"
    printfn "  --force           overwrite .hand-added collisions when discarding / taking catalog"
    printfn "speckit-packages: merge-only sync from speckit-tools/packages.yml (never prunes unlisted packages)."
    printfn "Dashboard: hub + workspace detail/sessions/workflow resume. Default writes HTML (use --serve to host)."

[<EntryPoint>]
let main argv =
    try
        let pipelineHome = resolvePipelineHome ()

        match argv |> Array.toList with
        | [] ->
            printHelp ()
            0
        | ("-h" | "--help" | "help") :: _ ->
            printHelp ()
            0
        | "install" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            cmdInstall options pipelineHome
        | "apply" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            cmdApply options pipelineHome
        | "sync" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            cmdSync options pipelineHome
        | "verify" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            let readiness = SpecKitReady.probe options.Target
            printfn "Spec Kit readiness: %s" (SpecKitReady.label readiness)
            cmdVerify options pipelineHome
        | "dashboard" :: rest ->
            let opts = parseDashboardArgs rest
            Dashboard.run opts pipelineHome
        | "speckit-packages" :: rest ->
            SpecKitPackages.run pipelineHome rest
        | "checkpoint" :: rest ->
            Checkpoint.run rest
        | "toon" :: "encode" :: rest ->
            ToonEncode.runEncode rest
        | "version" :: _ ->
            let versionFile = Path.Combine(pipelineHome, "VERSION")
            if File.Exists(versionFile) then
                printfn "%s" (File.ReadAllText(versionFile).Trim())
            else
                printfn "unknown"
            0
        | command :: _ ->
            fail $"unknown command: {command} (try: install | apply | sync | verify | dashboard | speckit-packages | checkpoint | toon | version)"
    with
    | :? ArgumentException as ex -> fail ex.Message
    | :? InvalidOperationException as ex -> fail ex.Message
    | :? FileNotFoundException as ex -> fail ex.Message
    | ex -> fail ex.Message
