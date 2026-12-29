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
      PreserveUser: bool option
      /// serena | codesearch | mcp-codebase-search | none (None = manifest, else serena)
      CodeSearch: string option
      NoMcp: bool }

let private log message = printfn "  %s" message

let private ok message =
    printfn "\u001b[32mOK\u001b[0m %s" message

let private warn message =
    eprintfn "\u001b[33mWARN\u001b[0m %s" message

let private fail message =
    eprintfn "\u001b[31mERROR\u001b[0m %s" message
    1

let private writeManifestStub (target: string) (pipelineHome: string) (hosts: string list) (codeSearch: string) (forceWrite: bool) =
    let manifestPath = Path.Combine(target, "pipeline.manifest.json")
    if File.Exists(manifestPath) && not forceWrite then
        warn "pipeline.manifest.json exists — keeping it (use --force to overwrite)"
    else
        let templatePath = Path.Combine(pipelineHome, "pipeline.manifest.template.json")
        match Settings.tryParseObject templatePath with
        | None -> raise (FileNotFoundException($"manifest template missing: {templatePath}"))
        | Some node ->
            let primary = match hosts with h :: _ -> h | [] -> "manual"
            node["project"].["name"] <- Text.Json.Nodes.JsonValue.Create(DirectoryInfo(target).Name)
            node["host"] <- Text.Json.Nodes.JsonValue.Create(primary)
            let arr = Text.Json.Nodes.JsonArray()
            for h in hosts do arr.Add(Text.Json.Nodes.JsonValue.Create(h))
            node["hosts"] <- arr
            node["code_search"].["primary"] <- Text.Json.Nodes.JsonValue.Create(codeSearch)
            node["spec_kit"].["integration"] <- Text.Json.Nodes.JsonValue.Create(if primary = "manual" then "cursor" else primary)
            Settings.writeObject manifestPath node
            ok "wrote pipeline.manifest.json (status: needs_adapt)"

/// Set selected manifest values after an update (explicit CLI intent wins over the backup).
let private setManifestValues (target: string) (values: (string list * Text.Json.Nodes.JsonNode) list) =
    let path = Path.Combine(target, "pipeline.manifest.json")
    match Settings.tryParseObject path with
    | None -> ()
    | Some node ->
        for (keys, value) in values do
            let mutable cur = node
            for k in keys |> List.take (keys.Length - 1) do
                match cur[k] with
                | :? Text.Json.Nodes.JsonObject as o -> cur <- o
                | _ ->
                    let o = Text.Json.Nodes.JsonObject()
                    cur[k] <- o
                    cur <- o
            cur[List.last keys] <- value
        Settings.writeObject path node

let private updateGitignore (target: string) =
    let gitignorePath = Path.Combine(target, ".gitignore")
    if not (File.Exists(gitignorePath)) then
        PathSafety.SafeFile.WriteAllText(gitignorePath, String.Empty)
    let lines = File.ReadAllLines(gitignorePath) |> Array.toList
    if not (lines |> List.contains "_code_agent/") then
        PathSafety.SafeFile.AppendAllText(gitignorePath, "_code_agent/" + Environment.NewLine)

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

    // user_command skills only: `spec-kit` is run_only since D (agent folders, placed by apply), never .agents/skills/
    for preSkill in [ "pipeline-adapt"; "pipeline-setup"; "project-intake"; "code-search"; "serena-install"; "codesearch-install" ] do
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

    PathSafety.SafeFile.WriteAllText(Path.Combine(target, ".agents", "pipeline.home"), pipelineHome + Environment.NewLine)

let private printNextSteps (hosts: string list) =
    let hostList = String.Join(",", hosts)
    printfn ""
    printfn "Next steps:"
    printfn "  1. In your IDE agent (%s) run the native skill:" hostList
    printfn "       /pipeline-adapt mode=init"
    printfn "     (greenfield: project-intake → PROJECT.md, then `reins recommend` + apply)"
    printfn "  2. Code discovery in layers: map slice → Serena MCP (query) → ast-grep → Grep/Glob/Read; semantic hits are leads (degraded mode is labelled, never a stop)."
    printfn "  3. Then: \"Run SDLC for: {your feature}\" (lane confirm → pipeline-* workflow)"
    printfn ""
    printfn "After upgrading reins (keeps manifest, IDE settings, user skills/agents/hooks/rules):"
    printfn "  reins update"
    printfn "Re-adapt only when stack/packs/PROJECT.md change: /pipeline-adapt mode=update"

let private parseCommonOptions (args: string array) =
    let mutable i = 0
    let mutable target = Directory.GetCurrentDirectory()
    let mutable host: string option = None
    let mutable forceWrite = false
    let mutable fromPath: string option = None
    let mutable preserveUser: bool option = None
    let mutable codeSearch: string option = None
    let mutable noMcp = false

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
        | "--code-search" ->
            if i + 1 >= args.Length then
                raise (ArgumentException("missing value for --code-search"))
            let v = args.[i + 1].ToLowerInvariant()
            if not (List.contains v Recommend.codeSearchBackends) then
                raise (ArgumentException($"--code-search must be one of: {csv (Recommend.codeSearchBackends)}"))
            codeSearch <- Some v
            i <- i + 2
        | "--no-mcp" ->
            noMcp <- true
            i <- i + 1
        | unknown ->
            raise (ArgumentException($"unknown arg: {unknown}"))

    { Target = target
      Host = host
      Force = forceWrite
      From = fromPath
      PreserveUser = preserveUser
      CodeSearch = codeSearch
      NoMcp = noMcp }

let private resolvedHostNames (options: CommonOptions) =
    resolveHosts options.Target options.Host |> List.map hostToString

/// N1 path safety: guard every write to the project root, and first remove links in `.agents/` and the host
/// folders that resolve outside the project, loop or point into themselves (PathSafety.fs).
let private safeStart (target: string) =
    if Directory.Exists target then
        PathSafety.setRoot target
        let catalog = try resolveTargetHome target with _ -> resolvePipelineHome ()
        PathSafety.repairLinks target (LegacyCleanup.managedHostEntry target catalog) (fun s -> eprintfn "%s" s) |> ignore

let private cmdSync (options: CommonOptions) (pipelineHome: string) =
    safeStart options.Target
    let scriptPath = resolvePipelineScript options.Target pipelineHome "sync-to-host"
    let hosts = String.Join(",", resolvedHostNames options)
    let exitCode =
        try
            runPipelineScript scriptPath $"-Target {quote options.Target} -AgentHost {quote hosts}"
        with ex ->
            eprintfn "ERROR %s" ex.Message
            1
    if exitCode = 0 then
        0
    else
        // N2: say what state the host folders are in and how to recover.
        eprintfn "WARN host sync failed: .claude/.cursor/.windsurf may lack some tool-made links or copies (nothing made by hand was removed; .agents/ is complete). Recover with: reins sync --target %s (needs a working pwsh 7), or run reins update again" (quote options.Target)
        fail "sync step failed"

/// Registry/footprint/tool checks (Verify.fs, need YAML) first, then the structural script.
/// Exit 1 when either fails; the script always runs so every problem is listed in one pass.
let private cmdVerify (options: CommonOptions) (pipelineHome: string) (session: string option) =
    let checkFails =
        try
            Verify.run options.Target
        with ex ->
            eprintfn "FAIL verify checks crashed: %s" ex.Message
            1
    // `verify --session S` (SC-011): run records against card.json files, in Runs.fs.
    let sessionFails =
        match session with
        | None -> 0
        | Some name ->
            try
                printfn "=== session %s: run records (SC-011) ===" name
                let findings = Runs.sessionFindings (Runs.sessionDir options.Target name) name DateTime.UtcNow
                for f in findings do Verify.printFinding f
                findings |> List.filter (fun f -> f.Severity = Verify.Fail) |> List.length
            with ex ->
                eprintfn "FAIL session check crashed: %s" ex.Message
                1
    let checkFails = checkFails + sessionFails
    let scriptPath = resolvePipelineScript options.Target pipelineHome "verify-pipeline"
    let pwshMissing = not (canRunPipelineScripts ())
    let scriptExit =
        if pwshMissing then
            // Decision 4 after retest 2: say exactly why verify fails without pwsh.
            eprintfn "FAIL verify fails until pwsh (PowerShell 7) is installed: the structural checks (verify-pipeline.ps1) cannot run, and the host sync cannot refresh .claude/.cursor/.windsurf, so host copies stay as an older sync left them (any host FAIL above is from that). Install pwsh, then run: reins update"
            1
        else
            runPipelineScript scriptPath $"{quote options.Target}"
    if checkFails > 0 then
        if pwshMissing then
            eprintfn "FAIL: %d check(s) failed; they stay failed until pwsh is installed and reins update has run" checkFails
        eprintfn "FAIL: %d registry/footprint/tool check(s) failed (see the checks section above)" checkFails
        1
    else
        scriptExit

let private manifestCodeSearch (target: string) =
    match Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json")) with
    | Some node ->
        match node["code_search"] with
        | :? Text.Json.Nodes.JsonObject as cs ->
            match cs["primary"] with
            | null -> None
            | v ->
                let s = v.GetValue<string>()
                if List.contains s Recommend.codeSearchBackends then Some s else None
        | _ -> None
    | None -> None

let private codeSearchBackend (options: CommonOptions) =
    options.CodeSearch
    |> Option.orElse (manifestCodeSearch options.Target)
    |> Option.defaultValue "serena"

/// Install + wire the code-search MCP for every host. MCP config writes are add-only.
let private runCodeSearchSetup (options: CommonOptions) (pipelineHome: string) (hosts: string list) =
    let mcpHosts = hosts |> List.filter (fun h -> h = "cursor" || h = "claude" || h = "windsurf")
    let backend = codeSearchBackend options
    let script skill file = Path.Combine(pipelineHome, "core", "skills", skill, "scripts", file)
    let runScript (path: string) (args: string) (label: string) =
        if File.Exists(path) then
            try
                if runPipelineScript path args = 0 then ok $"{label} ready"
                else warn $"{label} setup failed (non-fatal) — run the {label}-install skill manually later"
            with ex ->
                warn $"{label} setup skipped: {ex.Message}"
    if options.NoMcp then
        log "MCP setup skipped (--no-mcp)"
    else
        match backend with
        | "serena" ->
            let hostList = String.Join(",", mcpHosts)
            let mcp = if mcpHosts.IsEmpty then "" else $" -ConfigureMcp -Hosts {quote hostList}"
            runScript (script "serena-install" "install-serena.ps1") $"-Target {quote options.Target}{mcp}" "serena"
        | "codesearch" ->
            let path = script "codesearch-install" "install-codesearch.ps1"
            match mcpHosts with
            | [] -> runScript path $"-Target {quote options.Target} -AddToPath" "codesearch"
            | hs ->
                for h in hs do
                    runScript path $"-Target {quote options.Target} -AddToPath -ConfigureMcp -McpHost {h}" "codesearch"
        | "mcp-codebase-search" ->
            log "mcp-codebase-search: npm install -g @teknologika/mcp-codebase-search && mcp-codebase-ingest --path . --name <project>"
        | _ -> log "code search MCP: none (default tools only)"

let private isInstalled (target: string) =
    File.Exists(Path.Combine(target, ".agents", "pipeline.home"))
    && File.Exists(Path.Combine(target, "pipeline.manifest.json"))

/// Spec 016 FR-032: one line when the project has no memory yet and chat transcripts of it exist. Counts only; nothing is
/// imported, nothing runs in the background.
let private offerMemoryImport (target: string) =
    match MemoryImport.offerLine (ChatTranscripts.defaultAdapters ()) target with
    | Some line -> log line
    | None -> ()

let private registerWorkspace (target: string) (source: string) =
    try
        match Repos.workspaceOfCopy target with
        | Some workspace -> ok $"not registered: this folder is a session copy of the workspace {workspace}"
        | None ->
            Registry.register target source None |> ignore
            ok $"registered workspace in {Registry.registryPath ()}"
    with ex ->
        warn $"workspace registry: {ex.Message}"

let private cmdInstall (options: CommonOptions) (pipelineHome: string) =
    Settings.stopWhenUnreadable "install" options.Target [ "pipeline.manifest.json"; SpecKitBackup.stateFile ]
    safeStart options.Target
    let coreDir = Path.Combine(pipelineHome, "core")
    if not (Directory.Exists(coreDir)) then
        fail $"package core not found at {coreDir}"
    elif isInstalled options.Target && not options.Force then
        fail "pipeline already installed here — run 'reins update' (keeps settings), or 'install --force' to re-initialize"
    else
        // Existing repos may already have IDE/MCP settings: guard them like update does.
        let backup = Settings.snapshot options.Target
        minimalScaffold options.Target pipelineHome
        let hosts = projectHosts options.Target pipelineHome options.Host |> List.map hostToString
        let backend = codeSearchBackend options
        writeManifestStub options.Target pipelineHome hosts backend options.Force
        updateGitignore options.Target
        ok $"hosts: {csv (hosts)}"
        cmdSync options pipelineHome |> ignore
        runCodeSearchSetup options pipelineHome hosts
        let integration = SpecKitReady.integrationFromManifest options.Target (List.head (hosts @ [ "cursor" ]))
        SpecKitBackup.guarded options.Target (SpecKitReady.specifyRunner options.Target) (fun _ ->
            if SpecKitReady.tryInit options.Target integration <> 0 then
                warn "Spec Kit init incomplete — see messages above (cli_missing / init failure)"
            SpecKitPackages.syncProject options.Target pipelineHome hosts)
        for r in Settings.enforce options.Target backup do
            warn $"restored user setting changed during install: {r}"
        cmdSync options pipelineHome |> ignore // re-link after Spec Kit wrote its host files
        registerWorkspace options.Target "install"
        ok "install complete — run /pipeline-adapt in your IDE to extract the catalog"
        offerMemoryImport options.Target
        printNextSteps hosts
        0

/// `update` = refresh an existing install with the newer tool, as `install` + `apply` + `sync`
/// did before, but settings-safe: snapshot → refresh → restore user values → verify.
let private cmdUpdate (options: CommonOptions) (pipelineHome: string) =
    if not (isInstalled options.Target) then
        fail "no pipeline install found here — run 'reins install' first"
    else
        Apply.stopWhenUnreadable "update" options.Target
        safeStart options.Target
        // E3: the home the install was made from, read before minimalScaffold re-homes `.agents/pipeline.home`; its
        // sources count as tool-made when legacy copies are classified.
        let previousHome =
            try
                let f = Path.Combine(options.Target, ".agents", "pipeline.home")
                if File.Exists f then Some(File.ReadAllText(f).Trim()) |> Option.filter (fun s -> s <> "") else None
            with _ -> None
        let backup = Settings.snapshot options.Target
        ok $"settings backup: {Path.GetRelativePath(options.Target, backup.Root)} ({backup.Files.Length} file(s))"
        minimalScaffold options.Target pipelineHome
        let hosts = projectHosts options.Target pipelineHome options.Host |> List.map hostToString
        let recommendation = Path.Combine(options.Target, ".agents", "pipeline.recommendation.json")
        let applyExit =
            if File.Exists(recommendation) then
                let overlayFlags: OverlayPreserve.OverlayCliFlags =
                    { PreserveUser = options.PreserveUser; Force = options.Force }
                Apply.runApplyWith previousHome options.Target (resolveTargetHome options.Target) None options.Force overlayFlags options.Host
            else
                warn "no recommendation yet — skipping catalog apply (run /pipeline-adapt mode=init)"
                0
        if applyExit <> 0 then
            fail "apply step failed — settings backup kept"
        else
            let hadRecommendation = File.Exists(recommendation)
            let freshSpecKit = SpecKitReady.probe options.Target = SpecKitReady.NotInitialized
            // apply already does the sync, but only with a recommendation and an existing .specify/.
            if freshSpecKit || not hadRecommendation then
                SpecKitBackup.guarded options.Target (SpecKitReady.specifyRunner options.Target) (fun _ ->
                    if freshSpecKit then
                        SpecKitReady.tryInit options.Target (List.head (hosts @ [ "cursor" ])) |> ignore
                    SpecKitPackages.syncProject options.Target pipelineHome hosts)
            runCodeSearchSetup options pipelineHome hosts
            let restored = Settings.enforce options.Target backup
            match restored with
            | [] -> ok "settings preserved (no user values changed)"
            | items ->
                warn $"restored {items.Length} user setting(s) the refresh had changed:"
                for r in items do log r
                // `apply` chose the Spec Kit presets with the values it had written; the user's tracker decides.
                if items |> List.exists (fun r -> r.Contains("tracker", StringComparison.Ordinal)) then
                    SpecKitPackages.installFromListBestEffort options.Target pipelineHome
            // Explicit CLI intent is applied after the restore.
            let explicit =
                [ if options.Host.IsSome then
                      let arr = Text.Json.Nodes.JsonArray()
                      for h in hosts do arr.Add(Text.Json.Nodes.JsonValue.Create(h))
                      yield [ "hosts" ], (arr :> Text.Json.Nodes.JsonNode)
                      yield [ "host" ], (Text.Json.Nodes.JsonValue.Create(List.head (hosts @ [ "manual" ])) :> Text.Json.Nodes.JsonNode)
                  match options.CodeSearch with
                  | Some cs -> yield [ "code_search"; "primary" ], (Text.Json.Nodes.JsonValue.Create(cs) :> Text.Json.Nodes.JsonNode)
                  | None -> () ]
            if not explicit.IsEmpty then setManifestValues options.Target explicit
            let syncExit = cmdSync options pipelineHome
            registerWorkspace options.Target "update"
            for line in ChatPlugin.keep () do log line
            if syncExit <> 0 then syncExit
            else
                let code = cmdVerify options pipelineHome None
                offerMemoryImport options.Target
                code

let private cmdApply (options: CommonOptions) (pipelineHome: string) =
    Apply.stopWhenUnreadable "apply" options.Target
    // half of a workspace would come from another version
    match targetHome options.Target with
    | Removed _ -> raise (InvalidOperationException $"apply changed nothing: {(homeNote options.Target).Value}")
    | _ -> ()
    safeStart options.Target
    let home = resolveTargetHome options.Target
    let overlayFlags: OverlayPreserve.OverlayCliFlags =
        { PreserveUser = options.PreserveUser
          Force = options.Force }
    let exitCode = Apply.runApply options.Target home options.From options.Force overlayFlags options.Host
    if exitCode <> 0 then
        exitCode
    else
        let syncExit = cmdSync options pipelineHome
        if syncExit <> 0 then
            syncExit
        else
            cmdVerify options pipelineHome None

/// `reins lanes --doc [--write]` (T097, FR-017): print the generated §1 lane catalog and §5 phase flow of
/// `docs/reference/pipeline-flows.md` from the core lane packages of the catalog home; `--write` rewrites the marked
/// regions of that file in the catalog (guarded write; refused when the file or a marker is missing). Exit 0, 1 refused.
let private cmdLaneDoc (args: string list) =
    let mutable target = Directory.GetCurrentDirectory()
    let mutable write = false
    let rec parse (rest: string list) =
        match rest with
        | [] -> ()
        | "--doc" :: tail -> parse tail
        | "--write" :: tail -> write <- true; parse tail
        | "--target" :: value :: tail -> target <- normalizePath value; parse tail
        | other :: _ -> raise (ArgumentException($"unknown lanes --doc arg: {other} (usage: reins lanes --doc [--write] [--target DIR])"))
    parse args
    let catalog = LaneDocs.docCatalog resolveTargetHome target
    match LaneDocs.generate catalog with
    | Error e ->
        eprintfn "ERROR lanes --doc: %s" e
        1
    | Ok sections when not write ->
        Console.Out.Write(LaneDocs.renderDoc sections)
        0
    | Ok sections ->
        let path = LaneDocs.docPath catalog
        if not (File.Exists path) then
            eprintfn "ERROR lanes --doc --write: %s is not in the catalog %s; nothing was written (only a catalog checkout carries it)" LaneDocs.docRelPath catalog
            1
        else
            let current = File.ReadAllText path
            match LaneDocs.replaceRegions current sections with
            | Error e ->
                eprintfn "ERROR lanes --doc --write: %s %s; nothing was written (add the start and end markers around the section)" LaneDocs.docRelPath e
                1
            | Ok _ when (LaneDocs.drift current sections).IsEmpty ->
                printfn "OK %s is up to date (drift 0)" LaneDocs.docRelPath
                0
            | Ok updated ->
                PathSafety.withRoot catalog (fun () -> PathSafety.SafeFile.WriteAllText(path, updated))
                printfn "OK rewrote the generated regions (%s) of %s" (csv (sections |> List.map fst)) LaneDocs.docRelPath
                0

/// `reins lanes` — proposal-card data: `lanes[]` ordered by `order` plus `reply_with[]`.
/// Reads `.agents/registry.json`; without one (not applied yet) it discovers lanes live and says so.
/// Exit 0 with lanes, 2 when no lane resolves.
let private cmdLanes (args: string list) =
    let mutable target = Directory.GetCurrentDirectory()
    let mutable asJson = false
    let rec parse (rest: string list) =
        match rest with
        | [] -> ()
        | "--json" :: tail -> asJson <- true; parse tail
        | "--target" :: value :: tail -> target <- normalizePath value; parse tail
        | "--write" :: _ -> raise (ArgumentException("--write needs --doc (usage: reins lanes --doc --write)"))
        | other :: _ -> raise (ArgumentException($"unknown lanes arg: {other} (usage: reins lanes [--target DIR] [--json] | lanes --doc [--write] [--target DIR])"))
    parse args
    let source, lanes, discoveryErrors = Lanes.loadForTarget target
    let errors =
        match source with
        | Lanes.FromDiscovery -> discoveryErrors
        | Lanes.FromRegistry ->
            match Settings.tryParseObject (Lanes.registryPath target) with
            | Some reg ->
                match reg["errors"] with
                | :? Text.Json.Nodes.JsonArray as arr -> arr |> Seq.choose (fun n -> match n with null -> None | n -> Some(n.ToString())) |> Seq.toList
                | _ -> []
            | None -> []
    let root = Text.Json.Nodes.JsonObject()
    root["source"] <-
        Text.Json.Nodes.JsonValue.Create(
            match source with
            | Lanes.FromRegistry -> ".agents/registry.json"
            | Lanes.FromDiscovery -> "discovery (no .agents/registry.json; run reins apply)"
        )
    let lanesArr = Text.Json.Nodes.JsonArray()
    for l in lanes do lanesArr.Add(Roles.laneToJson l)
    root["lanes"] <- lanesArr
    let reply = Text.Json.Nodes.JsonArray()
    for l in lanes do reply.Add(Text.Json.Nodes.JsonValue.Create(l.Lane))
    root["reply_with"] <- reply
    let errs = Text.Json.Nodes.JsonArray()
    for e in errors do errs.Add(Text.Json.Nodes.JsonValue.Create(e))
    root["errors"] <- errs
    let json = root.ToJsonString(if asJson then jsonOptions else Text.Json.JsonSerializerOptions())
    printfn "%s" (if asJson then json else ToonEncode.encodeJsonString json)
    if lanes.IsEmpty then 2 else 0

let private printHelp () =
    printfn "reins — universal AI dev pipeline installer."
    printfn ""
    printfn "Usage: reins <command> [options]"
    printfn ""
    printfn "Commands:"
    for c in Help.commands do
        printfn "  %-17s %s" c.Name c.Summary
    printfn "  %-17s %s" "examples" "Common end-to-end workflows."
    printfn "  %-17s %s" "help <command>" "Options + examples for one command (same as: <command> --help)."
    printfn ""
    printfn "Quick examples:"
    printfn "  reins install --host cursor,claude      # first setup (then /pipeline-adapt mode=init in the IDE)"
    printfn "  reins update                            # after a tool upgrade — keeps your settings"
    printfn "  reins update --host cursor,claude       # add an IDE (relative links into .agents/)"
    printfn "  reins recommend --list                  # valid packs / features / agents"
    printfn "  reins verify                            # health check"
    printfn ""
    printfn "More: reins examples | reins help update | docs/reference/cli.md"

let private wantsHelp (args: string list) =
    args |> List.exists (fun a -> a = "--help" || a = "-h")

let private mainWith (argv: string array) : int =
    // P1: every write the tool makes through PathSafety is journaled (per-user state), so the protected-area check at
    // `step done` can tell the tool's own writes from an agent's.
    Protected.install ()
    // Hooks run on every host tool call: no catalog lookup before them, and they never throw (T046).
    match argv |> Array.toList with
    | "hook" :: rest when not (wantsHelp rest) -> Hooks.runCli rest
    | _ ->
    // Without --target a verb works on the nearest project above the current directory (like the hooks): the
    // root becomes the default `--target`. The working directory is left alone, so relative path arguments
    // keep resolving against the caller's directory.
    let argv = Runs.withDefaultTarget (Directory.GetCurrentDirectory()) (argv |> Array.toList) |> List.toArray
    // Path safety (one rule for every write): the project root of this command guards every file operation.
    let projectRoot =
        match argv |> Array.tryFindIndex (fun a -> a = "--target") with
        | Some i when i + 1 < argv.Length -> Path.GetFullPath argv[i + 1]
        | _ -> Runs.projectRootFrom (Directory.GetCurrentDirectory()) |> Option.defaultValue (Directory.GetCurrentDirectory())
    (try PathSafety.setRoot projectRoot with _ -> ())
    try
        let pipelineHome = resolvePipelineHome ()
        let notes =
            match List.ofArray argv with
            | ("install" | "update" | "apply") :: _ -> []
            // verify has a line of its own for that
            | "step" :: "next" :: _ | "tools" :: _ -> [ homeNote; toolsNote ]
            | _ -> [ homeNote ]
        for note in notes do (try note projectRoot with _ -> None) |> Option.iter (fun n -> eprintfn "WARN %s" n)

        match argv |> Array.toList with
        | [] ->
            printHelp ()
            0
        | ("-h" | "--help") :: _
        | [ "help" ] ->
            printHelp ()
            0
        | "help" :: name :: _
        | name :: ("--help" | "-h") :: _ when name <> "help" && (Help.tryFind name).IsSome ->
            match Help.tryFind name with
            | Some c ->
                Help.printCommand c
                0
            | None -> fail $"no help for '{name}' (try: reins help)"
        | "help" :: name :: _ -> fail $"unknown command: {name} (try: reins help)"
        | "examples" :: _ ->
            Help.printScenarios ()
            0
        | name :: rest when wantsHelp rest && (Help.tryFind name).IsSome && name <> "speckit-packages" ->
            Help.tryFind name |> Option.iter Help.printCommand
            0
        // P1: pwsh and `specify` write protected files too; what changed while an installer command ran is journaled.
        | "install" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            Protected.recordAround options.Target (fun () -> cmdInstall options pipelineHome)
        | "update" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            Protected.recordAround options.Target (fun () -> cmdUpdate options pipelineHome)
        | "recommend" :: rest ->
            Recommend.run pipelineHome rest
        | "apply" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            Protected.recordAround options.Target (fun () -> cmdApply options pipelineHome)
        | "sync" :: rest ->
            let options = parseCommonOptions (rest |> List.toArray)
            Protected.recordAround options.Target (fun () -> cmdSync options pipelineHome)
        | "verify" :: rest ->
            // `--session S` is verify's own flag; everything else is a common option.
            let rec split (xs: string list) (kept: string list) (session: string option) =
                match xs with
                | [] -> List.rev kept, session
                | "--session" :: v :: tail -> split tail kept (Some v)
                | [ "--session" ] -> raise (ArgumentException("missing value for --session"))
                | x :: tail -> split tail (x :: kept) session
            let common, session = split rest [] None
            let options = parseCommonOptions (common |> List.toArray)
            let readiness = SpecKitReady.probe options.Target
            printfn "Spec Kit readiness: %s" (SpecKitReady.label readiness)
            cmdVerify options pipelineHome session
        | "dashboard" :: rest ->
            let opts = Dashboard.parseArgs (Directory.GetCurrentDirectory()) rest
            if opts.Open then OpenDashboard.run opts pipelineHome else Dashboard.run AnswerWindow.forDashboard opts pipelineHome
        // Spec 022: what waits for the human in every workspace.
        | "queue" :: rest ->
            Queue.run pipelineHome (Directory.GetCurrentDirectory()) rest
        | "panel" :: rest ->
            Panel.run pipelineHome (Directory.GetCurrentDirectory()) rest
        // Spec 022 FR-022: the keys that sign the human's answers.
        | "key" :: rest ->
            KeyCli.run pipelineHome (Directory.GetCurrentDirectory()) rest
        // Spec 022 FR-030, FR-033: how fast the human answers.
        | "pace" :: "back" :: rest -> WayBack.run rest
        | "pace" :: rest -> Pace.run rest
        | "speckit-packages" :: rest ->
            SpecKitPackages.run pipelineHome rest
        | "lanes" :: rest when List.contains "--doc" rest ->
            cmdLaneDoc rest
        | "lanes" :: rest ->
            cmdLanes rest
        | "tools" :: rest ->
            Tools.runCli rest
        | "checkpoint" :: rest ->
            let code = Checkpoint.run rest
            // Spec 016 T017: a finished checkpoint step captures the session handoff when its file exists.
            // Checkpoint.fs compiles before Memory.fs, so the call is here, not there.
            if code = 0 then MemoryCapture.atCheckpoint (Directory.GetCurrentDirectory()) DateTime.UtcNow Console.Out Console.Error rest |> ignore
            code
        | "runs" :: rest when List.contains "--snapshot" rest ->
            // Read-only JSON for the dashboard: no session lock, no stale persistence, no writes (RunView.fs).
            RunView.runCli (rest |> List.filter (fun a -> a <> "--snapshot"))
        | "runs" :: rest when List.contains "--report" rest ->
            // Report.fs compiles after Runs.fs, so the flag is routed here rather than inside Runs.runCli.
            Report.runCli (rest |> List.filter (fun a -> a <> "--report"))
        | "runs" :: rest ->
            Runs.runCliWith Steps.runOrder Usage.limitWarnings rest
        | "step" :: rest ->
            Steps.runCli rest
        // Spec 020 stage 2: what the agents of a session spent.
        | "usage" :: rest ->
            UsageView.runCli (Directory.GetCurrentDirectory()) DateTime.UtcNow Console.Out Console.Error rest
        | "workspace" :: rest ->
            Workspace.runCli rest
        // Spec 021 step 1: the repo table of a workspace that holds several git repositories.
        | "repos" :: rest ->
            let hooks: Repos.HookTools =
                { Install = Secrets.installRepoHook
                  CannotScan = Secrets.cannotScanRepo
                  CardsOut = Runs.cardsOut
                  Status = fun folder -> let status, text = Secrets.preCommitStatus folder in status = "pass", text }
            Repos.runCliWith (Some hooks) (Directory.GetCurrentDirectory()) Console.Out Console.Error rest
        // Spec 021 step 5: one copy of the workspace per session, made of git worktrees.
        | "worktree" :: rest ->
            Worktree.runCli (Directory.GetCurrentDirectory()) Console.Out Console.Error rest
        // Spec 025: on, off, bypass and end are human-only; the pre-bash hook blocks them in every project.
        | "lane-only" :: rest ->
            LaneOnly.runCli (Directory.GetCurrentDirectory()) DateTime.UtcNow Console.Out Console.Error rest
        | "skills" :: rest ->
            // Like the other target verbs: without --target use the project above the current directory.
            let rest =
                if List.contains "--target" rest then
                    rest
                else
                    match Runs.projectRootFrom (Directory.GetCurrentDirectory()) with
                    | Some root -> rest @ [ "--target"; root ]
                    | None -> rest
            // D9: skills add/bind/remove end with the same host sync apply runs, so a user_command skill is
            // linked into .claude/skills, .cursor/skills at once.
            let sync (target: string) =
                let options =
                    { Target = target; Host = None; Force = false; From = None; PreserveUser = None; CodeSearch = None; NoMcp = true }
                try
                    cmdSync options pipelineHome
                with ex ->
                    eprintfn "WARN host sync failed (%s); run: reins sync --target %s" ex.Message (quote target)
                    1
            SkillsCli.runCli sync rest
        // Spec 019 (F2): human-only; the pre-bash hook blocks it from an agent's Bash in every project.
        | "secrets" :: "accept" :: rest ->
            let rec target (xs: string list) =
                match xs with
                | "--target" :: v :: _ -> Some v
                | _ :: t -> target t
                | [] -> None
            let t = target rest |> Option.map Path.GetFullPath |> Option.defaultValue projectRoot
            if not (File.Exists(Path.Combine(t, "pipeline.manifest.json"))) then
                fail $"secrets accept: {t} has no pipeline.manifest.json (run it in the project, or pass --target DIR)"
            else
                Secrets.acceptCli t DateTime.UtcNow
        | "secrets" :: _ -> fail "usage: reins secrets accept [--target DIR] (human-only: puts the edited .gitleaks.toml, .gitleaksignore and orchestration.secrets into effect)"
        | "memory" :: "import" :: rest ->
            let root = Runs.projectRootFrom (Directory.GetCurrentDirectory()) |> Option.defaultValue (Directory.GetCurrentDirectory())
            MemoryImport.run (ChatTranscripts.defaultAdapters ()) root DateTime.UtcNow Console.Out Console.Error rest
        | "memory" :: "add" :: rest when List.contains "--session-handoff" rest ->
            let rest = rest |> List.filter (fun a -> a <> "--session-handoff")
            let rec opts (m: Map<string, string>) (l: string list) =
                match l with
                | k :: v :: t when k.StartsWith "--" -> opts (Map.add k v m) t
                | _ :: t -> opts m t
                | [] -> m
            let o = opts Map.empty rest
            let root =
                o |> Map.tryFind "--target"
                |> Option.map Path.GetFullPath
                |> Option.orElse (Runs.projectRootFrom (Directory.GetCurrentDirectory()))
                |> Option.defaultValue (Directory.GetCurrentDirectory())
            MemoryCapture.runSessionHandoff root DateTime.UtcNow Console.Out Console.Error o
        | "memory" :: "summary" :: rest ->
            let root = Runs.projectRootFrom (Directory.GetCurrentDirectory()) |> Option.defaultValue (Directory.GetCurrentDirectory())
            MemorySummary.run root Console.Out Console.Error rest
        | "memory" :: (("add" | "list" | "show" | "edit" | "delete" | "reindex" | "proposals" | "accept" | "reject") :: _ as sub) ->
            let root = Runs.projectRootFrom (Directory.GetCurrentDirectory()) |> Option.defaultValue (Directory.GetCurrentDirectory())
            Memory.runMemory root DateTime.UtcNow Console.Out Console.Error sub
        | "recall" :: rest ->
            let root = Runs.projectRootFrom (Directory.GetCurrentDirectory()) |> Option.defaultValue (Directory.GetCurrentDirectory())
            Memory.runRecall root Console.Out Console.Error rest
        | "memory" :: _ -> fail "usage: reins memory add|list|show|edit|delete|reindex|summary|proposals|accept|reject|import (see: reins help memory)"
        | "owner" :: rest ->
            Owner.runCli rest
        | "review" :: rest ->
            ReviewCli.runCli rest
        // Spec 018 stage 1: read the gate decision records (the tool writes them at every human gate answer).
        | "gates" :: rest ->
            GateRecords.runCli (Directory.GetCurrentDirectory()) Console.Out Console.Error rest
        // Spec 008 setup agent (FR-009..017): detect, record a human decision, summary. Runs no install or update.
        | "setup" :: (("prereq" | "packs" | "doctor") as verb) :: rest ->
            SetupDoctor.runCli pipelineHome (Directory.GetCurrentDirectory()) Console.Out Console.Error verb rest
        | "setup" :: rest ->
            Setup.runCli pipelineHome (Directory.GetCurrentDirectory()) DateTime.UtcNow Console.Out Console.Error rest
        // Spec 016 FR-019 (Q-P11): the human's answer to the prior-work gate; the pre-bash hook blocks it from an agent's Bash.
        | "prior-work" :: rest ->
            MemoryPrior.runCli (Directory.GetCurrentDirectory()) DateTime.UtcNow Console.Out Console.Error rest
        // Spec 014 E1: the code map (FR-057, FR-060). `build` re-indexes the project into the per-user state; `status` shows staleness.
        | "map" :: rest ->
            let rec target (xs: string list) (acc: string list) (t: string option) =
                match xs with
                | "--target" :: v :: r -> target r acc (Some v)
                | x :: r -> target r (x :: acc) t
                | [] -> t, List.rev acc
            let t, args = target rest [] None
            let cwd = Directory.GetCurrentDirectory()
            let root =
                match t with
                | Some d -> Path.GetFullPath(Path.Combine(cwd, d))
                | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd
            CodeMap.runCli root Console.Out Console.Error args
        // Spec 014 plan item 2 / spec 016 T024: the optional semantic layer; the human picks the provider (`use`), leads only.
        | "semantic" :: rest ->
            let rec target (xs: string list) (acc: string list) (t: string option) =
                match xs with
                | "--target" :: v :: r -> target r acc (Some v)
                | x :: r -> target r (x :: acc) t
                | [] -> t, List.rev acc
            let t, args = target rest [] None
            let cwd = Directory.GetCurrentDirectory()
            let root =
                match t with
                | Some d -> Path.GetFullPath(Path.Combine(cwd, d))
                | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd
            Semantic.runCli root Console.Out Console.Error args
        | "toon" :: "encode" :: rest ->
            ToonEncode.runEncode rest
        | "version" :: _ ->
            printfn "%s (package %s)" (Dashboard.versionOf pipelineHome) (packageVersion ())
            0
        | command :: _ ->
            fail $"unknown command: {command} (try: install | update | recommend | apply | sync | verify | dashboard | speckit-packages | lanes | tools | checkpoint | queue | panel | pace | runs | step | usage | hook | key | workspace | repos | worktree | lane-only | skills | secrets | owner | review | gates | setup | prior-work | map | semantic | memory | recall | toon | version)"
    with
    | PathSafety.UnsafePath msg -> fail msg
    | :? ArgumentException as ex -> fail ex.Message
    | :? InvalidOperationException as ex -> fail ex.Message
    | :? FileNotFoundException as ex -> fail ex.Message
    | ex -> fail ex.Message

[<EntryPoint>]
let main argv =
    Tools.startNothingFromHere ()
    // AGENTIC_TOOL_TIMING=1: the whole command's time since process start, on stderr (off by default). Not for the
    // hooks, whose stderr is the host's block message.
    let isHook = argv.Length > 0 && argv[0] = "hook"
    try mainWith argv finally (if not isHook then Timing.total "process")
