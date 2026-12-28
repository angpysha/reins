module Agentic.Tool.Tests.HostAdaptersTests

// T096 (spec 014 increment D): the switch is gone, the lanes run on agent steps, host adapters.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open YamlDotNet.RepresentationModel
open Agentic.Tool
open Agentic.Tool.Steps

let private obj (json: string) : JsonObject =
    match JsonNode.Parse(json) with
    | :? JsonObject as o -> o
    | _ -> failwith "not an object"

let private catalogRoot () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "catalog root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "skills.yml")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

let private laneWorkflow (lane: string) : YamlMappingNode =
    match Lanes.loadYamlRoot (Path.Combine(catalogRoot (), "core", "workflows", $"pipeline-{lane}", "workflow.yml")) with
    | Ok r -> r
    | Error e -> failwith e

// ---------------------------------------------------------------------------
// The switch is gone: install plan, hooks plan, legacy runs
// ---------------------------------------------------------------------------

[<Fact>]
let ``apply always installs the agent step type and removes every old variant file`` () =
    let plan = Apply.laneInstallPlan true [ "/p/.specify/workflows/pipeline-micro/workflow.agent.yml" ]
    Assert.True(plan.InstallAgentStep)
    Assert.Equal<string list>([ "/p/.specify/workflows/pipeline-micro/workflow.agent.yml" ], plan.RemoveVariants)
    Assert.False((Apply.laneInstallPlan false []).InstallAgentStep) // a catalog without the step type
    // no lane package ships the variant any more
    for d in Directory.GetDirectories(Path.Combine(catalogRoot (), "core", "workflows")) do
        Assert.False(File.Exists(Path.Combine(d, Apply.agentVariantFile)), d)

[<Fact>]
let ``hooks are planned for every project with a claude or a copilot host, never for cursor alone`` () =
    let calls = ref 0
    let matcher () =
        calls.Value <- calls.Value + 1
        "Edit|Write"
    let specs = Apply.hookSpecsFor [ "cursor"; "claude" ] matcher
    Assert.Equal(7, specs.Length)
    Assert.Contains(specs, fun (e, m, c) -> e = "PreToolUse" && m = Some "Bash" && c = "reins hook pre-bash")
    Assert.Contains(specs, fun (e, m, c) -> e = "PreToolUse" && m = Some "Read|Grep|Glob" && c = "reins hook pre-read")
    Assert.Contains(specs, fun (e, m, c) -> e = "PostToolUse" && m = Some "Edit|Write" && c = "reins hook post-tool")
    Assert.Equal<(string * string option * string) list>(specs, Apply.hookSpecsFor [ "copilot" ] matcher)
    Assert.Empty(Apply.hookSpecsFor [ "cursor" ] matcher)
    Assert.Empty(Apply.hookSpecsFor [] matcher)
    Assert.Equal(2, calls.Value) // tools.yml is read only when hooks are installed

[<Fact>]
let ``the manifest template has no dispatch switch and an empty hosts section`` () =
    let template = obj (File.ReadAllText(Path.Combine(catalogRoot (), "pipeline.manifest.template.json")))
    let orch = template["orchestration"].AsObject()
    Assert.False(orch.ContainsKey("dispatch"))
    Assert.True(orch.ContainsKey("hosts"))
    Assert.False(Verify.hasDispatchKey (Some template))
    Assert.True(Verify.hasDispatchKey (Some(obj """{"orchestration":{"dispatch":"agent-steps"}}""")))

[<Fact>]
let ``a run started before D (no agent step in its workflow) is still a legacy run`` () =
    let legacy =
        match Verify.parseYamlText "steps:\n  - id: specify\n    type: command\n    command: speckit.specify\n  - id: review\n    type: gate\n    message: ok\n    options: [approve, reject]\n" with
        | Ok r -> r
        | Error e -> failwith e
    Assert.True(isLegacy legacy)
    Assert.Equal(LegacyInProgress, sessionKind (Some(not (isLegacy legacy))) (Some "paused"))
    // every lane of the catalog is an agent-step lane, so a run started now is never legacy
    for lane in [ "spike"; "micro"; "short"; "fast"; "full" ] do
        let wf = laneWorkflow lane
        Assert.False(isLegacy wf, lane)
        Assert.True(Verify.usesAgentStep wf, lane)

[<Fact>]
let ``V9 fails a lane without an agent step and passes the catalog lanes`` () =
    let root = catalogRoot ()
    let packs = Directory.GetDirectories(Path.Combine(root, "packs")) |> Array.map Path.GetFileName |> Array.toList
    let lanes = (Lanes.discover root packs None).Lanes
    Assert.True(lanes.Length >= 5)
    let found = Verify.v9Findings lanes
    Assert.Equal<Verify.Severity list>([ Verify.Pass ], found |> List.map (fun f -> f.Severity))
    let dir = Path.Combine(Path.GetTempPath(), "agentic-v9-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try
        File.WriteAllText(Path.Combine(dir, "workflow.yml"), "steps:\n  - id: specify\n    type: shell\n    run: echo\n")
        let lane = { lanes.Head with SourceDir = dir; Lane = "old" }
        let f = Assert.Single(Verify.v9Findings [ lane ])
        Assert.Equal(Verify.Fail, f.Severity)
        Assert.Contains("no type: agent step", f.Message)
    finally
        Directory.Delete(dir, true)

// ---------------------------------------------------------------------------
// Lanes: typed required outputs, batch test placement, findings_from
// ---------------------------------------------------------------------------

[<Fact>]
let ``the lanes declare the typed outputs the tool checks`` () =
    for lane in [ "short"; "fast"; "full" ] do
        let wf = laneWorkflow lane
        let tasks = (stepConfig wf "tasks").RequiredOutputs
        Assert.Contains("parallel_tasks", tasks)
        Assert.Equal((lane = "full"), List.contains "touches_security" tasks)
        Assert.Equal<string list>([ "remaining" ], (stepConfig wf "converge").RequiredOutputs)
        Assert.Equal<string list>([ "remaining" ], (stepConfig wf "reconverge").RequiredOutputs)
        Assert.Equal<string list>([ "remaining" ], (stepConfig wf "converge-loop:reconverge:1").RequiredOutputs)
        // FR-096: the test step follows the implement fan-out (only the fan-in between)
        Assert.Equal(Some "implement", testedBatch (Some wf) "test")

[<Fact>]
let ``while loop ids resolve into the body like do-while`` () =
    let wf = Some(laneWorkflow "short")
    let fix2 = stepAddress wf "converge-loop:fix:1"
    Assert.Equal("fix", fix2.Template)
    Assert.Equal(Some "converge-loop", fix2.Loop)
    Assert.Equal(2, fix2.Iteration)
    let re3 = stepAddress wf "converge-loop:reconverge:2"
    Assert.Equal("reconverge", re3.Template)
    Assert.Equal(3, re3.Iteration)
    Assert.Equal("converge-loop__reconverge__2", keyOf "converge-loop:reconverge:2")
    Assert.Equal<string list>([ "reconverge"; "converge" ], (stepConfig (laneWorkflow "short") "converge-loop:fix:1").FindingsFrom)

[<Fact>]
let ``a fix step points at the review it must fix, per loop iteration`` () =
    for lane in [ "short"; "fast"; "full" ] do
        let wf = Some(laneWorkflow lane)
        Assert.Equal(Some "converge", findingsStepId wf "fix")
        Assert.Equal(Some "reconverge", findingsStepId wf "converge-loop:fix:1")
        Assert.Equal(Some "converge-loop:reconverge:1", findingsStepId wf "converge-loop:fix:2")
        Assert.Equal(Some "converge-loop:reconverge:2", findingsStepId wf "converge-loop:fix:3")
        Assert.Equal(None, findingsStepId wf "converge")
    Assert.Equal("converge-loop__reconverge__1", keyOf "converge-loop:reconverge:1")

[<Fact>]
let ``findings_from takes a scalar, a step before it in the body, and skips unknown ids`` () =
    let wf =
        match
            Verify.parseYamlText
                "steps:\n  - id: review\n    type: agent\n    role: review\n  - id: loop\n    type: do-while\n    condition: x\n    steps:\n      - id: check\n        type: agent\n        role: review\n      - id: fix\n        type: agent\n        role: implement\n        findings_from: check\n  - id: after\n    type: agent\n    role: implement\n    findings_from: [nope, review]\n"
        with
        | Ok r -> Some r
        | Error e -> failwith e
    Assert.Equal(Some "check", findingsStepId wf "fix") // before it in the body: same iteration
    Assert.Equal(Some "loop:check:1", findingsStepId wf "loop:fix:1")
    Assert.Equal(Some "review", findingsStepId wf "after")
    Assert.Equal(None, findingsStepId None "fix")

// ---------------------------------------------------------------------------
// Card and brief of an agent step with no command, and of a fix step
// ---------------------------------------------------------------------------

let private registry =
    obj """{"roles":{"test":{"agent":"tester","layer":"core","path":".agents/agents/tester.md","tier":"simple"}}}"""

let private enrichment (host: string) (model: string option) (extra: string list) : Enrichment =
    { Session = "s1"
      WorkflowId = "pipeline-short"
      EngineRunId = "r1"
      Host = host
      ProjectRoot = "/work/shop"
      ExtraArgs = extra
      Tag = HostAdapters.noTag
      Entry = (roleEntry registry "test").Value
      Tier = "simple"
      Model = model
      TaskId = None
      Inputs = []
      Config = emptyConfig
      RetryCap = 2
      BriefPath = "_code_agent/s1/runs/test/brief.md"
      HandoffPath = "_code_agent/s1/runs/test/handoff.json"
      WorkspaceId = None
      PlacedSkills = []
      ModulePaths = []
      ModuleIndex = None
      Iteration = None
      ItemIndex = None
      Batch = []
      Findings = None }

[<Fact>]
let ``an agent step with no command gets a valid card and a brief that dispatches by role`` () =
    let card = enrichCard (obj """{"step_id":"test","key":"test","role":"test","command":null}""") (enrichment "claude" (Some "haiku") [])
    Assert.Null(card["command"])
    Assert.Equal("tester", card["agent"].GetValue<string>())
    Assert.Equal("claude", card["host"].GetValue<string>())
    Assert.Equal("native-subagent", card["isolation"].GetValue<string>())
    let d = card["dispatch"].AsObject()
    Assert.Equal("tester", d["subagent_type"].GetValue<string>())
    Assert.Equal("haiku", d["model"].GetValue<string>())
    Assert.Null(d["argv"])
    let brief = renderBrief card 1 "claude" None None []
    Assert.Contains("- Role definition: .agents/agents/tester.md", brief)
    Assert.Contains("- Command to run: none; do the work of your role as the role definition says", brief)
    Assert.DoesNotContain("/speckit", brief)
    Assert.DoesNotContain("speckit.", brief)

[<Fact>]
let ``a fix card and brief name the handoff of the review to fix`` () =
    let e =
        { enrichment "claude" None [] with
            Findings = Some("converge-loop:reconverge:1", "converge-loop__reconverge__1", "_code_agent/s1/runs/converge-loop__reconverge__1/handoff.json") }
    let card = enrichCard (obj """{"step_id":"converge-loop:fix:2","key":"converge-loop__fix__2","role":"test"}""") e
    let f = card["findings_from"].AsObject()
    Assert.Equal("converge-loop__reconverge__1", f["key"].GetValue<string>())
    Assert.Equal("converge-loop:reconverge:1", f["step_id"].GetValue<string>())
    let brief = renderBrief card 1 "claude" None None []
    Assert.Contains("- Findings to fix: the review handoff of step converge-loop__reconverge__1 at _code_agent/s1/runs/converge-loop__reconverge__1/handoff.json", brief)
    // a re-issued card is enriched again: the old findings never survive from the stub
    let again = enrichCard card (enrichment "claude" None [])
    Assert.Null(again["findings_from"])

// ---------------------------------------------------------------------------
// Adapter table
// ---------------------------------------------------------------------------

let private bypassWords = [ "--yolo"; "--allow-all"; "--trust"; "--no-ask-user"; "--force"; "--dangerously"; "--approve-mcps"; "bypass" ]

[<Fact>]
let ``each host has its row: status, isolation, command file and model selection`` () =
    let row (h: string) = HostAdapters.adapterFor h
    Assert.Equal(HostAdapters.Proven, (row "claude").Status)
    Assert.Equal("native-subagent", (row "claude").Isolation)
    for h in [ "copilot"; "gemini"; "opencode" ] do
        Assert.Equal(HostAdapters.Unverified, (row h).Status)
        Assert.Equal("headless-session", (row h).Isolation)
        Assert.True((row h).ModelSelection, h)
    for h in [ "cursor"; "windsurf"; "codex"; "agents-md"; "manual"; "somethingelse" ] do
        Assert.Equal(HostAdapters.Unsupported, (row h).Status)
        Assert.Equal(None, HostAdapters.commandFile h (Some "speckit.implement"))
    Assert.Equal(Some ".claude/skills/speckit-implement/SKILL.md", HostAdapters.commandFile "claude" (Some "speckit.implement"))
    Assert.Equal(Some ".github/skills/speckit-implement/SKILL.md", HostAdapters.commandFile "copilot" (Some "speckit.implement"))
    Assert.Equal(Some ".gemini/commands/speckit.implement.toml", HostAdapters.commandFile "gemini" (Some "speckit.implement"))
    Assert.Equal(Some ".opencode/commands/speckit.implement.md", HostAdapters.commandFile "opencode" (Some "speckit.implement"))
    Assert.Equal(None, HostAdapters.commandFile "claude" None)
    Assert.Equal<string list>([ "claude"; "copilot"; "gemini"; "opencode" ], HostAdapters.hostsWithModelChoice ())

[<Fact>]
let ``default dispatch argv per headless host carries the fixed prompt and no bypass flag`` () =
    let prompt = HostAdapters.briefPrompt "_code_agent/s1/runs/test/brief.md" HostAdapters.noTag
    Assert.Equal("Read and follow the brief at _code_agent/s1/runs/test/brief.md. Write the handoff exactly where it says.", prompt)
    let argv h m = HostAdapters.dispatchArgv (HostAdapters.adapterFor h) "_code_agent/s1/runs/test/brief.md" HostAdapters.noTag "/work/shop" m []
    Assert.Equal<string list>([ "copilot"; "-p"; prompt; "-C"; "/work/shop"; "--model"; "gpt-5" ], argv "copilot" (Some "gpt-5"))
    Assert.Equal<string list>([ "copilot"; "-p"; prompt; "-C"; "/work/shop" ], argv "copilot" None)
    Assert.Equal<string list>([ "gemini"; "-p"; prompt; "-m"; "gemini-2.5-pro" ], argv "gemini" (Some "gemini-2.5-pro"))
    Assert.Equal<string list>([ "opencode"; "run"; prompt ], argv "opencode" None)
    Assert.Empty(argv "claude" (Some "haiku"))
    Assert.Empty(argv "cursor" None)
    for h in [ "claude"; "copilot"; "gemini"; "opencode" ] do
        let card = enrichCard (obj """{"step_id":"test","key":"test","role":"test"}""") (enrichment h (Some "m1") [])
        let text = card["dispatch"].ToJsonString().ToLowerInvariant()
        for w in bypassWords do
            Assert.DoesNotContain(w, text)
        for a in argv h (Some "m1") do
            Assert.False(HostAdapters.isBypassFlag a, $"{h}: {a}")

[<Fact>]
let ``a copilot card carries argv and cwd; extra_args are appended verbatim`` () =
    let card = enrichCard (obj """{"step_id":"test","key":"test","role":"test"}""") (enrichment "copilot" None [ "--allow-tool"; "shell(git:*)" ])
    Assert.Equal("copilot", card["host"].GetValue<string>())
    Assert.Equal("headless-session", card["isolation"].GetValue<string>())
    let d = card["dispatch"].AsObject()
    Assert.Equal("unverified", d["status"].GetValue<string>())
    Assert.Equal("/work/shop", d["cwd"].GetValue<string>())
    Assert.Null(d["subagent_type"])
    let argv = d["argv"].AsArray() |> Seq.map (fun n -> n.GetValue<string>()) |> Seq.toList
    Assert.Equal<string list>([ "--allow-tool"; "shell(git:*)" ], argv |> List.skip (argv.Length - 2))
    // the brief is the same on every host; only the command-file line differs
    let stub = obj """{"step_id":"implement","key":"implement","role":"test","command":"speckit.implement"}"""
    let onCopilot = renderBrief (enrichCard stub (enrichment "copilot" None [])) 1 "copilot" None None []
    let onClaude = renderBrief (enrichCard stub (enrichment "claude" None [])) 1 "claude" None None []
    Assert.Contains("file .github/skills/speckit-implement/SKILL.md", onCopilot)
    Assert.Equal(onClaude.Replace(".claude/skills/", ".github/skills/"), onCopilot)

[<Fact>]
let ``extra_args come from orchestration.hosts and a bypass flag there is a WARN naming it`` () =
    let manifest =
        Some(obj """{"orchestration":{"hosts":{"copilot":{"extra_args":["--allow-all-tools","--model-x",7,"--yolo"]},"gemini":{"extra_args":"--yolo"}}}}""")
    Assert.Equal<string list>([ "--allow-all-tools"; "--model-x"; "--yolo" ], HostAdapters.extraArgs manifest "copilot")
    Assert.Empty(HostAdapters.extraArgs manifest "gemini") // not a list
    Assert.Empty(HostAdapters.extraArgs None "copilot")
    for f in [ "--yolo"; "--allow-all-tools"; "--allow-all-paths"; "--trust-folder=."; "--no-ask-user"; "--dangerously-skip-permissions"; "-y"
               "--allow-tool"; "--allow-tools=shell"; "--yes"; "--no-sandbox" ] do
        Assert.True(HostAdapters.isBypassFlag f, f)
    for f in [ "--model"; "-p"; "shell(git:*)"; "-C"; "--approval-mode"; "--sandbox" ] do
        Assert.False(HostAdapters.isBypassFlag f, f)
    let found = Verify.hostFindings manifest [ "claude"; "copilot" ]
    Assert.True(found |> List.forall (fun f -> f.Severity = Verify.Warn))
    Assert.Contains(found, fun f -> f.Message.Contains("--allow-all-tools, --yolo") && f.Message.Contains("orchestration.hosts.copilot.extra_args"))
    Assert.Contains(found, fun f -> f.Message.StartsWith("host copilot: lane adapter unverified"))
    Assert.Empty(Verify.hostFindings None [ "claude" ])

[<Fact>]
let ``E11 approval flags with a value in the next argument; value-dependent ones say review`` () =
    let hits args = HostAdapters.bypassHits args |> List.map (fun h -> h.Shown, h.Certain)
    Assert.Equal<(string * bool) list>(
        [ "--allow-tool shell", true; "--approval-mode auto_edit", false; "--permission-mode acceptEdits", false; "--yes", true ],
        hits [ "--allow-tool"; "shell"; "--approval-mode"; "auto_edit"; "--permission-mode"; "acceptEdits"; "--yes" ])
    // asking modes pass; a yolo mode is certain; a missing value is a review
    Assert.Empty(hits [ "--approval-mode"; "default"; "--permission-mode=plan"; "--approval-mode=read-only" ])
    Assert.Equal<(string * bool) list>([ "--approval-mode=yolo", true ], hits [ "--approval-mode=yolo" ])
    Assert.Equal<(string * bool) list>([ "--permission-mode", false ], hits [ "--permission-mode"; "--model"; "x" ])
    // the sandbox: switched off is certain, switched on is fine
    Assert.Equal<(string * bool) list>([ "--sandbox disabled", true; "--no-sandbox", true ], hits [ "--sandbox"; "disabled"; "--no-sandbox" ])
    Assert.Empty(hits [ "--sandbox"; "-p"; "x" ])
    let manifest =
        Some(obj """{"orchestration":{"hosts":{"copilot":{"extra_args":["--allow-tool","shell","--approval-mode","auto_edit","--permission-mode","acceptEdits","--yes"]}}}}""")
    let found = Verify.hostFindings manifest [ "claude"; "copilot" ]
    Assert.Contains(found, fun f -> f.Message.Contains("approval-bypass flag(s) --allow-tool shell, --yes"))
    Assert.Contains(found, fun f -> f.Message.Contains("--approval-mode auto_edit, --permission-mode acceptEdits: review it"))

[<Fact>]
let ``E11 a reprinted card gets its dispatch from the current manifest`` () =
    let card = enrichCard (obj """{"step_id":"test","key":"test","role":"test"}""") (enrichment "copilot" None [])
    let manifest = Some(obj """{"orchestration":{"hosts":{"copilot":{"extra_args":["--allow-tool","shell(git:*)"]}}}}""")
    let fresh = refreshDispatch manifest "copilot" HostAdapters.noTag "/work/shop" None card
    let argv = (fresh["dispatch"]["argv"]).AsArray() |> Seq.map (fun n -> n.GetValue<string>()) |> Seq.toList
    Assert.Equal<string list>([ "--allow-tool"; "shell(git:*)" ], argv |> List.skip (argv.Length - 2))
    Assert.Equal(card["brief_path"].ToJsonString(), fresh["brief_path"].ToJsonString())
    // nothing changed: the same card
    Assert.Equal(card.ToJsonString(), (refreshDispatch None "copilot" HostAdapters.noTag "/work/shop" None card).ToJsonString())

// ---------------------------------------------------------------------------
// Lane host choice and the refusal (Q4)
// ---------------------------------------------------------------------------

[<Fact>]
let ``the lane host is the first proven host, else the first unverified one, unless lane_host forces one`` () =
    let pick hs = match HostAdapters.chooseLaneHost hs with Ok a -> a.Host | Error e -> "refused: " + e
    Assert.Equal("claude", pick [ "cursor"; "claude"; "copilot" ])
    // A1: a proven host wins over an earlier unverified one
    Assert.Equal("claude", pick [ "cursor"; "copilot"; "claude" ])
    Assert.Equal("claude", pick [ "copilot"; "claude" ])
    Assert.Equal("copilot", pick [ "cursor"; "copilot"; "gemini" ])
    let forced (m: string) hs =
        match HostAdapters.chooseLaneHostFor (Some(obj m)) hs with
        | Ok a -> a.Host
        | Error e -> "refused: " + e
    Assert.Equal("copilot", forced """{"orchestration":{"lane_host":"copilot"}}""" [ "copilot"; "claude" ])
    Assert.StartsWith("refused: orchestration.lane_host 'gemini' is not one of the manifest hosts", forced """{"orchestration":{"lane_host":"gemini"}}""" [ "copilot"; "claude" ])
    Assert.StartsWith("refused: orchestration.lane_host 'cursor' has no lane support", forced """{"orchestration":{"lane_host":"cursor"}}""" [ "cursor"; "claude" ])
    Assert.Contains(Verify.hostFindings (Some(obj """{"orchestration":{"lane_host":"gemini"}}""")) [ "claude" ], fun f -> f.Severity = Verify.Warn && f.Message.Contains("lane_host"))
    Assert.Equal<string list>([ "cursor"; "claude" ], manifestHosts (Some(obj """{"host":"x","hosts":["Cursor","claude","cursor"]}""")))
    Assert.Equal<string list>([ "copilot" ], manifestHosts (Some(obj """{"host":"copilot"}""")))
    Assert.Equal<string list>([ "claude" ], manifestHosts None)

[<Fact>]
let ``a cursor-only project is refused with one clear message`` () =
    match HostAdapters.chooseLaneHost [ "cursor" ] with
    | Ok a -> failwith $"expected a refusal, got {a.Host}"
    | Error msg ->
        Assert.StartsWith("lanes are not supported on host cursor; supported: claude; unverified: copilot, gemini, opencode", msg)
    Assert.True(Result.isError (HostAdapters.chooseLaneHost [ "cursor"; "windsurf"; "codex" ]))
    let warn = Assert.Single(Verify.hostFindings None [ "cursor" ])
    Assert.Equal(Verify.Warn, warn.Severity)

[<Fact>]
let ``step next on a cursor-only project refuses before anything starts`` () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-q4-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(Path.Combine(dir, "_code_agent", "s1")) |> ignore
    try
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), """{"host":"cursor","hosts":["cursor"]}""")
        let opts: NextOptions = { Project = dir; Session = "s1"; Spec = Some "fix it"; Retry = None; AcceptProtected = false; Fresh = false }
        match next opts DateTime.UtcNow with
        | Ok _ -> failwith "expected a refusal"
        | Error r -> Assert.StartsWith("lanes are not supported on host cursor", r.Message)
        // nothing was started: no engine run, no run records
        Assert.False(Directory.Exists(Path.Combine(dir, ".specify")))
        Assert.False(Directory.Exists(Path.Combine(dir, "_code_agent", "s1", "runs")))
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``the next line of a headless host says to run the argv without a shell`` () =
    let one = CardsPending [ { Key = "test"; Agent = "tester"; Model = None } ]
    let line = nextLineOn "copilot" "s1" one
    Assert.Contains("run its dispatch.argv as an argument list (no shell)", line)
    Assert.Contains("adapter unverified", line)
    Assert.Contains("reins step done s1 test", line)
    Assert.Equal(nextLine "s1" one, nextLineOn "claude" "s1" one)
    Assert.Contains("to subagent tester", nextLine "s1" one)
