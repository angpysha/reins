module Agentic.Tool.Tests.HooksTests

open System
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Hooks

let private preTool (tool: string) (file: string) (agent: bool) =
    let agentPart = if agent then ", \"agent_id\": \"a1\", \"agent_type\": \"developer\"" else ""
    $"{{\"hook_event_name\": \"PreToolUse\", \"session_id\": \"s\", \"cwd\": \"/p\", \"tool_name\": \"{tool}\", \"tool_input\": {{\"file_path\": \"{file}\"}}{agentPart}}}"

[<Fact>]
let ``parsePayload reads tool, file and subagent fields`` () =
    let p = parsePayload (preTool "Edit" "/p/src/x.fs" true)
    Assert.Equal(Some "Edit", p.ToolName)
    Assert.Equal(Some "/p/src/x.fs", p.FilePath)
    Assert.Equal(Some "a1", p.AgentId)
    Assert.Equal(Some "developer", p.AgentType)
    Assert.Equal(Some "/p", p.Cwd)

[<Fact>]
let ``parsePayload never throws on bad input`` () =
    Assert.Equal(emptyPayload, parsePayload "not json")
    Assert.Equal(emptyPayload, parsePayload "")
    Assert.Equal(emptyPayload, parsePayload "[1,2]")

[<Fact>]
let ``parsePayload reads notebook_path, command and tool_response`` () =
    let nb = parsePayload "{\"tool_name\":\"NotebookEdit\",\"tool_input\":{\"notebook_path\":\"/p/n.ipynb\"}}"
    Assert.Equal(Some "/p/n.ipynb", nb.FilePath)
    let failed = parsePayload "{\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ast-grep -p x\"},\"tool_response\":\"Error: boom\"}"
    Assert.Equal(Some "ast-grep -p x", failed.Command)
    Assert.Equal(Some false, failed.ToolOk)
    let okResp = parsePayload "{\"tool_name\":\"Write\",\"tool_response\":{\"filePath\":\"/p/a\",\"type\":\"create\"}}"
    Assert.Equal(Some true, okResp.ToolOk)
    let notOk = parsePayload "{\"tool_name\":\"Write\",\"tool_response\":{\"success\":false}}"
    Assert.Equal(Some false, notOk.ToolOk)

let private baseInput =
    { ToolName = Some "Edit"
      RelPath = Some "src/x.fs"
      Tracked = true
      IsSubagent = false
      AgentSessionInProgress = true
      NoticePending = false }

let private isBlock d = match d with Block _ -> true | Allow -> false

[<Fact>]
let ``main-session edit of tracked source during an agent-step session is blocked naming step next`` () =
    match preEditDecision baseInput with
    | Block msg ->
        Assert.Contains("src/x.fs", msg)
        Assert.Contains("agentic-tool step next", msg)
    | Allow -> Assert.Fail("expected a block")

[<Fact>]
let ``a subagent may edit; the main session may not, even while a run is dispatched`` () =
    Assert.Equal(Allow, preEditDecision { baseInput with IsSubagent = true })
    // Claude Code ignores the dispatched-run fallback (decision 2)
    Assert.True(isBlock (preEditDecision baseInput))

[<Fact>]
let ``hooks stand down with no agent-step session in progress`` () =
    let idle = { baseInput with AgentSessionInProgress = false }
    Assert.Equal(Allow, preEditDecision idle)
    Assert.Equal(Allow, preEditDecision { idle with NoticePending = true })
    Assert.Equal(Allow, preEditDecisionWithoutAgentField idle false)

[<Fact>]
let ``fallback for hosts without an agent field allows while a run is dispatched`` () =
    Assert.Equal(Allow, preEditDecisionWithoutAgentField baseInput true)
    Assert.True(isBlock (preEditDecisionWithoutAgentField baseInput false))
    Assert.True(isBlock (preEditDecisionWithoutAgentField { baseInput with NoticePending = true } true))

[<Fact>]
let ``a notice is raised only in the human's own session and with no legacy run in progress`` () =
    Assert.True(mayRaiseNotice false false)
    Assert.False(mayRaiseNotice true false)
    Assert.False(mayRaiseNotice false true)

[<Fact>]
let ``sessionKind: agent-step or legacy run in progress, finished runs and no run are not`` () =
    Assert.Equal(Steps.AgentStepsInProgress, Steps.sessionKind (Some true) (Some "paused"))
    Assert.Equal(Steps.LegacyInProgress, Steps.sessionKind (Some false) (Some "running"))
    for s in [ "completed"; "failed"; "aborted" ] do
        Assert.Equal(Steps.NotInProgress, Steps.sessionKind (Some true) (Some s))
    Assert.Equal(Steps.NotInProgress, Steps.sessionKind None (Some "paused"))
    Assert.Equal(Steps.NotInProgress, Steps.sessionKind (Some true) None)

[<Fact>]
let ``agentStepsGuarded: on for a running, paused (refused card), failed or aborted agent-step run; off when completed, legacy or no run`` () =
    for s in [ "paused"; "running"; "failed"; "aborted"; "FAILED"; "something-new" ] do
        Assert.True(Steps.agentStepsGuarded (Some true) (Some s), s)
    Assert.False(Steps.agentStepsGuarded (Some true) (Some "completed"))
    Assert.False(Steps.agentStepsGuarded (Some true) (Some "Completed"))
    Assert.False(Steps.agentStepsGuarded (Some false) (Some "failed"))
    Assert.False(Steps.agentStepsGuarded None (Some "failed"))
    Assert.False(Steps.agentStepsGuarded (Some true) None)
    // sessionKind keeps its meaning for the other hooks
    Assert.Equal(Steps.NotInProgress, Steps.sessionKind (Some true) (Some "failed"))

[<Fact>]
let ``no agent-step session, other tools, untracked, outside and exempt paths are never blocked`` () =
    // No switch since D: a project with only a run started before D (legacy steps) has no agent-step session.
    Assert.Equal(Allow, preEditDecision { baseInput with AgentSessionInProgress = false })
    Assert.Equal(Allow, preEditDecision { baseInput with ToolName = Some "Read" })
    Assert.Equal(Allow, preEditDecision { baseInput with ToolName = None })
    Assert.Equal(Allow, preEditDecision { baseInput with Tracked = false })
    Assert.Equal(Allow, preEditDecision { baseInput with RelPath = None })
    for p in [ "_code_agent/s/runs/implement/handoff.json"; "specs/014/spec.md"; "_code_agent/s/state.json"; "_code_agent/s/artifacts/tasks/T1/code-plan.md" ] do
        Assert.Equal(Allow, preEditDecision { baseInput with RelPath = Some p })
    // D: protected areas are blocked while an agent-step session is in progress, for anyone, tracked or not
    for p in [ "_code_agent/s/events.jsonl"; "_code_agent/s/runs.archive/r0/x/run.json"; ".agents/rules/x.mdc"; ".specify/workflows/runs/r1/workflow.yml"; ".specify/workflows/pipeline-micro/workflow.yml"
               "_code_agent/s/runs/implement/card.json"; "_code_agent/s/runs/implement/run.json"; ".git/hooks/pre-commit"; ".claude/settings.json"
               "pipeline.manifest.json"; ".mcp.json"; ".github/hooks/x.json"; ".SPECIFY/workflows/runs/r1/state.json" ] do
        Assert.True(isBlock (preEditDecision { baseInput with RelPath = Some p; Tracked = false; IsSubagent = true }), p)
        Assert.True(isBlock (preEditDecisionWithoutAgentField { baseInput with RelPath = Some p } true), p)
    // no session in progress: stand down
    Assert.Equal(Allow, preEditDecision { baseInput with RelPath = Some ".specify/workflows/runs/r1/workflow.yml"; AgentSessionInProgress = false })

[<Fact>]
let ``every edit tool is checked`` () =
    for t in [ "Edit"; "Write"; "MultiEdit"; "NotebookEdit" ] do
        Assert.True(isBlock (preEditDecision { baseInput with ToolName = Some t }), t)
    Assert.Equal("Edit|Write|MultiEdit|NotebookEdit", editMatcher)

[<Fact>]
let ``a pending notice blocks tracked edits even from a subagent, but not tool state`` () =
    let pending = { baseInput with NoticePending = true; IsSubagent = true }
    match preEditDecision pending with
    | Block msg -> Assert.Contains("agentic-tool workspace confirm", msg)
    | Allow -> Assert.Fail("expected a block")
    Assert.True(isBlock (preEditDecision { pending with RelPath = Some "specs/a.md" }))
    Assert.Equal(Allow, preEditDecision { pending with RelPath = Some "_code_agent/s/runs/k/handoff.json" })
    Assert.True(isBlock (preEditDecision { pending with RelPath = Some ".agents/x" }))
    Assert.Equal(Allow, preEditDecision { pending with Tracked = false })
    Assert.Equal(Allow, preEditDecision { pending with AgentSessionInProgress = false })

let private sources =
    [ { Id = "serena"; Layer = "query"; Exes = [ "serena" ] }
      { Id = "ast-grep"; Layer = "structural"; Exes = [ "ast-grep" ] }
      { Id = "host-search"; Layer = "fallback"; Exes = [] }
      { Id = "codesearch"; Layer = "semantic"; Exes = [ "codesearch" ] }
      { Id = "mcp-codebase-search"; Layer = "semantic"; Exes = [ "mcp-codebase-ingest" ] } ]

[<Fact>]
let ``layerOf maps MCP servers, Bash programs and host search to tools.yml layers`` () =
    Assert.Equal(Some "query", layerOf sources "mcp__serena__find_symbol" None)
    Assert.Equal(Some "query", layerOf sources "mcp__plugin_serena_serena__find_symbol" None)
    Assert.Equal(Some "semantic", layerOf sources "mcp__mcp_codebase_search__search" None)
    Assert.Equal(Some "structural", layerOf sources "Bash" (Some "ast-grep run -p 'foo($A)'"))
    Assert.Equal(Some "semantic", layerOf sources "Bash" (Some "  codesearch -q search token"))
    Assert.Equal(Some "fallback", layerOf sources "Grep" None)
    Assert.Equal(Some "fallback", layerOf sources "Glob" None)
    Assert.Equal(None, layerOf sources "Bash" (Some "dotnet build"))
    Assert.Equal(None, layerOf sources "Edit" None)
    Assert.Equal(None, layerOf sources "mcp__github__get_issue" None)

[<Fact>]
let ``layerSources takes code-search tools with a layer and their executables`` () =
    let t: Tools.ToolReq =
        { Id = "ast-grep"; Kind = "code-search"; Layer = Some "structural"; DefaultNeed = Tools.Optional; Rules = []
          AppliesIf = None; Platforms = []; Version = Some([ "ast-grep"; "--version" ], "x"); VersionRange = None
          Probe = Some(Tools.Argv([ "sg"; "--version" ], 0)); ProbeByHost = []; Fix = []; Source = "core" }
    let other = { t with Id = "pwsh"; Kind = "script-runtime"; Layer = None }
    match layerSources [ t; other ] with
    | [ s ] ->
        Assert.Equal("structural", s.Layer)
        Assert.Equal<string list>([ "ast-grep"; "sg" ], s.Exes)
    | xs -> Assert.Fail($"expected one source, got {xs.Length}")

let private runA = { SessionDir = "/p/_code_agent/s1"; Key = "implement"; Agent = "developer" }
let private runB = { SessionDir = "/p/_code_agent/s2"; Key = "specify"; Agent = "ba-analyst" }

[<Fact>]
let ``usageTargets: orchestrator calls are not logged`` () =
    let targets, amb = usageTargets emptyPayload [ runA ]
    Assert.Empty(targets)
    Assert.False(amb)

[<Fact>]
let ``usageTargets: single run, by agent type, else each run marked ambiguous`` () =
    let sub = { emptyPayload with AgentId = Some "a1" }
    Assert.Equal(([ runA ], false), usageTargets sub [ runA ])
    Assert.Equal(([ runA ], false), usageTargets { sub with AgentType = Some "developer" } [ runA; runB ])
    Assert.Equal(([ runA; runB ], true), usageTargets { sub with AgentType = Some "tester" } [ runA; runB ])
    Assert.Equal(([ runA; runB ], true), usageTargets sub [ runA; runB ])
    Assert.Equal(([], false), usageTargets sub [])

[<Fact>]
let ``usageLine has the data-model fields`` () =
    Assert.Equal("{\"at\":\"t\",\"tool\":\"Grep\",\"layer\":\"fallback\",\"ok\":true}", usageLine "t" "Grep" (Some "fallback") true false)
    Assert.Equal("{\"at\":\"t\",\"tool\":\"Edit\",\"ok\":false,\"ambiguous\":true}", usageLine "t" "Edit" None false true)

[<Fact>]
let ``toolSummary names failed required and optional tools`` () =
    let s = toolSummary (Some "2026-11-23T10:00:00Z") [ "specify", "required", "ok"; "br", "required", "not_installed"; "ast-grep", "optional", "not_installed" ]
    Assert.StartsWith("agentic-tool: REQUIRED TOOL FAILED", s)
    Assert.Contains("br (not_installed)", s)
    Assert.Contains("optional failed: ast-grep (not_installed)", s)
    Assert.Contains("ok 1/3", s)
    Assert.Contains("tools check", toolSummary None [])

[<Fact>]
let ``handle never throws and allows when there is no project`` () =
    let dir = Path.Combine(Path.GetTempPath(), "hooks-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    try
        let payload = preTool "Edit" (Path.Combine(dir, "x.fs")) false
        let quoted = Text.Json.JsonSerializer.Serialize(dir)
        let payload = payload.Replace("\"/p\"", quoted)
        let r = handle "pre-edit" payload DateTime.UtcNow
        Assert.Equal(0, r.Code)
        Assert.Equal(0, (handle "post-tool" "garbage" DateTime.UtcNow).Code)
        Assert.Equal(0, (handle "session-start" ("{\"cwd\":" + quoted + "}") DateTime.UtcNow).Code)
        Assert.Equal(0, (handle "no-such-event" "{}" DateTime.UtcNow).Code)
    finally
        Directory.Delete(dir, true)

// --- T048: hook entries in .claude/settings.json (Settings.mergeHooks) ---

let private specs = Settings.ourHookSpecs "^(Edit|Grep)$"

let private parse (s: string) = Text.Json.Nodes.JsonNode.Parse(s).AsObject()

let private userSettings =
    """{"permissions": {"allow": ["Bash(ls)"]}, "hooks": {"PreToolUse": [{"matcher": "Bash", "hooks": [{"type": "command", "command": "echo user"}]}]}}"""

let private nn (n: Text.Json.Nodes.JsonNode | null) : Text.Json.Nodes.JsonNode =
    match n with
    | null -> failwith "unexpected null node"
    | x -> x

let private commands (o:Text.Json.Nodes.JsonObject) (event: string) =
    match o["hooks"] with
    | :? Text.Json.Nodes.JsonObject as h ->
        match h[event] with
        | :? Text.Json.Nodes.JsonArray as groups ->
            [ for g in groups do
                  let go = (nn g).AsObject()
                  for x in (nn go.["hooks"]).AsArray() do
                      let xo = (nn x).AsObject()
                      yield (nn xo.["command"]).GetValue<string>() ]
        | _ -> []
    | _ -> []

[<Fact>]
let ``mergeHooks keeps the user entry and adds ours once`` () =
    let merged = Settings.mergeHooks (parse userSettings) specs
    Assert.Equal<string list>([ "echo user"; "agentic-tool hook pre-edit"; "agentic-tool hook pre-bash"; "agentic-tool hook pre-read" ], commands merged "PreToolUse")
    let preBash = (nn ((nn (nn merged.["hooks"]).["PreToolUse"]).AsArray().[2])).AsObject()
    Assert.Equal("Bash", (nn preBash.["matcher"]).GetValue<string>())
    Assert.Equal<string list>([ "agentic-tool hook post-tool" ], commands merged "PostToolUse")
    Assert.Equal<string list>([ "agentic-tool hook session-start" ], commands merged "SessionStart")
    Assert.Equal<string list>([ "agentic-tool hook prompt-submit" ], commands merged "UserPromptSubmit")
    let pre = (nn ((nn (nn merged.["hooks"]).["PreToolUse"]).AsArray().[1])).AsObject()
    Assert.Equal(Settings.editToolsMatcher, (nn pre.["matcher"]).GetValue<string>())
    Assert.Equal(Hooks.editMatcher, Settings.editToolsMatcher)
    Assert.Equal("Bash(ls)", (nn ((nn (nn merged.["permissions"]).["allow"]).AsArray().[0])).GetValue<string>())

[<Fact>]
let ``mergeHooks is idempotent`` () =
    let once = Settings.mergeHooks (parse userSettings) specs
    let twice = Settings.mergeHooks once specs
    Assert.Equal(once.ToJsonString(), twice.ToJsonString())

[<Fact>]
let ``mergeHooks with legacy removes ours and keeps the user entry`` () =
    let installed = Settings.mergeHooks (parse userSettings) specs
    let removed = Settings.mergeHooks installed []
    Assert.Equal((parse userSettings).ToJsonString(), removed.ToJsonString())

[<Fact>]
let ``mergeHooks drops a hooks object that only held ours, keeps other handlers of a shared group`` () =
    let ours = Settings.mergeHooks (parse "{}") specs
    Assert.Equal("{}", (Settings.mergeHooks ours []).ToJsonString())
    let shared =
        parse """{"hooks": {"PostToolUse": [{"hooks": [{"type": "command", "command": "agentic-tool hook post-tool --old"}, {"type": "command", "command": "my-logger"}]}]}}"""
    let merged = Settings.mergeHooks shared specs
    Assert.Equal<string list>([ "my-logger"; "agentic-tool hook post-tool" ], commands merged "PostToolUse")
    Assert.Equal("""{"hooks":{}}""", (Settings.mergeHooks (parse """{"hooks":{}}""") []).ToJsonString())

[<Fact>]
let ``update keeps the user hook and follows the switch for ours`` () =
    let dir = Path.Combine(Path.GetTempPath(), "hooks-upd-" + Guid.NewGuid().ToString("N"))
    let settingsPath = Path.Combine(dir, ".claude", "settings.json")
    Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)) |> ignore
    try
        File.WriteAllText(settingsPath, userSettings)
        Assert.True(Settings.applyClaudeHooks dir specs)
        Assert.False(Settings.applyClaudeHooks dir specs) // second apply: no change
        // update with the switch turned off: apply removes ours, enforce must not bring them back
        let backup = Settings.snapshot dir
        Assert.True(Settings.applyClaudeHooks dir [])
        let restored = Settings.enforce dir backup
        let after = parse (File.ReadAllText(settingsPath))
        Assert.Empty(restored)
        Assert.Equal<string list>([ "echo user" ], commands after "PreToolUse")
        Assert.Equal<string list>([], commands after "PostToolUse")
        // update with the switch on again: enforce keeps ours and the user's
        let backup2 = Settings.snapshot dir
        Assert.True(Settings.applyClaudeHooks dir specs)
        Assert.Empty(Settings.enforce dir backup2)
        let after2 = parse (File.ReadAllText(settingsPath))
        Assert.Equal<string list>([ "echo user"; "agentic-tool hook pre-edit"; "agentic-tool hook pre-bash"; "agentic-tool hook pre-read" ], commands after2 "PreToolUse")
    finally
        Directory.Delete(dir, true)

// --- decision 3: PostToolUse matcher from tools.yml data ---

let private req (id: string) (layer: string option) (exe: string option) (probe: Tools.Probe option) : Tools.ToolReq =
    { Id = id; Kind = (if layer.IsSome then "code-search" else "host-cli"); Layer = layer; DefaultNeed = Tools.Optional; Rules = []
      AppliesIf = None; Platforms = []; Version = exe |> Option.map (fun e -> [ e; "--version" ], "x"); VersionRange = None
      Probe = probe; ProbeByHost = []; Fix = []; Source = "core" }

[<Fact>]
let ``postToolMatcher covers edit tools, host search, code-search and the secret sources (spec 019)`` () =
    let tools =
        [ req "serena" (Some "query") (Some "serena") None
          req "host-search" (Some "fallback") None (Some(Tools.Builtin "always_ok"))
          req "mcp-codebase-search" (Some "semantic") None (Some(Tools.Argv([ "mcp-codebase-ingest"; "--help" ], 0)))
          req "pwsh" None (Some "pwsh") None ]
    let m = Apply.postToolMatcher tools
    Assert.Equal("^(Edit|Write|MultiEdit|NotebookEdit|Grep|Glob|Bash|Read|WebFetch|mcp__.*)$", m)
    let rx = Text.RegularExpressions.Regex(m)
    for name in [ "Edit"; "Grep"; "Bash"; "Read"; "WebFetch"; "mcp__serena__find_symbol"; "mcp__mcp_codebase_search__search"; "mcp__github__get_issue" ] do
        Assert.True(rx.IsMatch(name), name)
    for name in [ "TodoWrite"; "BashOutput"; "Task" ] do
        Assert.False(rx.IsMatch(name), name)

[<Fact>]
let ``postToolMatcher without code-search tools is the edit tools plus the secret sources`` () =
    Assert.Equal("^(Edit|Write|MultiEdit|NotebookEdit|Bash|Read|Grep|WebFetch|mcp__.*)$", Apply.postToolMatcher [ req "pwsh" None (Some "pwsh") None ])

[<Fact>]
let ``installed PostToolUse entry carries the matcher`` () =
    let merged = Settings.mergeHooks (parse "{}") (Settings.ourHookSpecs "^(Edit)$")
    let post = (nn ((nn (nn merged.["hooks"]).["PostToolUse"]).AsArray().[0])).AsObject()
    Assert.Equal("^(Edit)$", (nn post.["matcher"]).GetValue<string>())


// --- validation defects (T052 follow-up) ---

[<Fact>]
let ``an unparsable pre-edit payload fails closed only with a session in progress and a required tool failed`` () =
    Assert.False(payloadParses "not json")
    Assert.False(payloadParses "")
    Assert.True(payloadParses "{}")
    let blocked = unparsablePreEdit true [ "br" ]
    Assert.Equal(2, blocked.Code)
    Assert.Contains("br", blocked.Err)
    Assert.DoesNotContain("\n", blocked.Err)
    Assert.Equal(0, (unparsablePreEdit true []).Code)
    Assert.Equal(0, (unparsablePreEdit false [ "br" ]).Code)

[<Fact>]
let ``the engine's validation failure of a type agent lane is expected, any other is not`` () =
    Assert.True(Apply.engineRejectsCustomStepType true "Workflow validation failed:\n  - invalid step type")
    Assert.False(Apply.engineRejectsCustomStepType false "Workflow validation failed:\n  - missing id")
    Assert.False(Apply.engineRejectsCustomStepType true "specify: command crashed")
