module Agentic.Tool.Tests.StepsTests

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open YamlDotNet.RepresentationModel
open Agentic.Tool
open Agentic.Tool.RunState
open Agentic.Tool.Steps

let private obj (json: string) : JsonObject =
    match JsonNode.Parse(json) with
    | :? JsonObject as o -> o
    | _ -> failwith "not an object"

let private card (key: string) (stepId: string) : CardFile =
    { Key = key
      Card = obj $"""{{"run_id":"a76008ab","step_id":"{stepId}","key":"{key}","role":"implement","command":null,"retry_cap":null,"item":null,"inside_fan_out":true,"task":"implement item","handoff_path":"/abs/handoff.json"}}""" }

/// E5 shape (research "T024 re-run"): three fan-out items paused, current_step_id names only the last writer.
let private e5State =
    obj
        """{"run_id":"a76008ab","workflow_id":"e5-fan","status":"paused","current_step_id":"fan:impl:2","current_step_index":0,
            "step_results":{
              "fan":{"type":"fan-out","status":"paused","error":null},
              "fan:impl:0":{"type":"agent","status":"paused","output":{}},
              "fan:impl:1":{"type":"agent","status":"paused","output":{}},
              "fan:impl:2":{"type":"agent","status":"paused","output":{}},
              "pre":{"type":"shell","status":"completed"}},
            "error":null}"""

// --- engine state and pending set (FR-040) ---

[<Fact>]
let ``engine state parses run id, status, current step and per-step status`` () =
    let e = parseEngineState e5State
    Assert.Equal("a76008ab", e.RunId)
    Assert.Equal("paused", e.Status)
    Assert.Equal(Some "fan:impl:2", e.CurrentStepId)
    Assert.Equal("agent", e.Steps["fan:impl:0"].Type)
    Assert.Equal("completed", e.Steps["pre"].Status)
    Assert.Equal(None, e.Error)

[<Fact>]
let ``pending set is every card whose step is paused, not the current step id`` () =
    let e = parseEngineState e5State
    let cards = [ card "fan__impl__2" "fan:impl:2"; card "fan__impl__0" "fan:impl:0"; card "fan__impl__1" "fan:impl:1"; card "old" "gone" ]
    let pending = pendingCards e cards
    Assert.Equal<string list>([ "fan__impl__0"; "fan__impl__1"; "fan__impl__2" ], pending |> List.map (fun c -> c.Key))

[<Fact>]
let ``a completed step is not pending`` () =
    let e = parseEngineState e5State
    let done' = { e with Steps = e.Steps |> Map.add "fan:impl:1" { Type = "agent"; Status = "completed"; Error = None; Output = ""; ConditionResult = None } }
    let pending = pendingCards done' [ card "fan__impl__0" "fan:impl:0"; card "fan__impl__1" "fan:impl:1" ]
    Assert.Equal<string list>([ "fan__impl__0" ], pending |> List.map (fun c -> c.Key))

[<Fact>]
let ``resume only when paused and every pending card is closed or failed`` () =
    Assert.True(shouldResume "paused" [ Some Closed; Some Failed ])
    Assert.False(shouldResume "paused" [ Some Closed; Some Dispatched ])
    Assert.False(shouldResume "paused" [ Some Closed; None ])
    Assert.False(shouldResume "paused" [])
    Assert.False(shouldResume "completed" [ Some Closed ])
    Assert.True(isOpenCard (Some Rejected))
    Assert.True(isOpenCard (Some Stale))

[<Fact>]
let ``run keys and template ids follow the engine id forms`` () =
    Assert.Equal("fan__impl__2", keyOf "fan:impl:2")
    Assert.Equal("loop__implement__1", keyOf "loop:implement:1")
    Assert.Equal("implement", keyOf "implement")
    Assert.Equal("impl", templateStepId "fan:impl:2")
    Assert.Equal("implement", templateStepId "loop:implement:1")
    Assert.Equal("specify", templateStepId "specify")

[<Fact>]
let ``card inputs are the run inputs minus session, integration and gate verdicts`` () =
    let inputs = obj """{"session":"s1","spec":"specs/015-fix-login/spec.md","integration":"auto","spec_verdict":"","impl_verdict":"approve","plan":""}"""
    Assert.Equal<string list>([ "specs/015-fix-login/spec.md" ], cardInputs inputs)

[<Fact>]
let ``step config comes from the persisted workflow, nested bodies included`` () =
    let yaml =
        "steps:\n  - id: fan\n    type: fan-out\n    step:\n      id: impl\n      type: agent\n      role: implement\n      outputs: [code, tests]\n      required_outputs: [touches_security]\n  - id: specify\n    type: agent\n    role: requirements\n"
    let stream = YamlStream()
    stream.Load(new StringReader(yaml))
    let root = stream.Documents[0].RootNode :?> YamlMappingNode
    let c = stepConfig root "fan:impl:1"
    Assert.Equal<string list>([ "code"; "tests" ], c.Outputs)
    Assert.Equal<string list>([ "touches_security" ], c.RequiredOutputs)
    Assert.Equal(emptyConfig, stepConfig root "specify")
    Assert.Equal(emptyConfig, stepConfig root "missing")

// --- enrichment and brief (T037) ---

let private registry =
    obj
        """{"roles":{"implement":{"agent":"developer","layer":"core","path":".agents/agents/developer.md","tier":"simple"},
                     "review":{"agent":"team-lead","layer":"core","path":".agents/agents/team-lead.md"}}}"""

let private manifest =
    obj """{"host":"claude","orchestration":{"models":{"claude":{"simple":"haiku","strong":"opus"}}}}"""

[<Fact>]
let ``role entry, tier and model come from registry, run record and manifest`` () =
    let entry = (roleEntry registry "implement").Value
    Assert.Equal("developer", entry.Agent)
    Assert.Equal(Some "simple", entry.Tier)
    Assert.Equal(None, roleEntry registry "docs")
    Assert.Equal("simple", chooseTier None entry.Tier)
    Assert.Equal("strong", chooseTier (Some "strong") entry.Tier) // escalated tier in run.json wins
    Assert.Equal("strong", chooseTier None None)
    Assert.Equal(Some "haiku", modelFor (Some manifest) "claude" "simple")
    Assert.Equal(None, modelFor (Some manifest) "cursor" "simple")
    Assert.Equal(None, modelFor None "claude" "simple")

let private enrichment (model: string option) : Enrichment =
    { Session = "20261117-fix-login"
      WorkflowId = "pipeline-micro"
      EngineRunId = "16e9bad1"
      Host = "claude"
      ProjectRoot = "/p"
      ExtraArgs = []
      Tag = HostAdapters.noTag
      Entry = (roleEntry registry "implement").Value
      Tier = "simple"
      Model = model
      TaskId = Some "bd-12"
      Inputs = [ "specs/015-fix-login/spec.md" ]
      Config = { emptyConfig with Outputs = [ "code"; "tests" ] }
      RetryCap = 2
      BriefPath = "_code_agent/20261117-fix-login/runs/implement/brief.md"
      HandoffPath = "_code_agent/20261117-fix-login/runs/implement/handoff.json"
      WorkspaceId = None
      PlacedSkills = []
      ModulePaths = []
      ModuleIndex = None
      Iteration = None
      ItemIndex = None
      Batch = []
      Findings = None }

let private placedItem (agent: string) (kind: string) (name: string) : Agentic.Tool.Placement.Item =
    { Agent = agent; Kind = kind; Name = name; Layer = "catalog"; Source = $"core/skills/{name}"; Files = Map.empty; SourceDir = "" }

[<Fact>]
let ``resolvePlaced maps skills from the lock and modules under the agent folder`` () =
    let lockEntries =
        [ placedItem "developer" Agentic.Tool.Placement.kindSkill "swift-package"
          placedItem "developer" Agentic.Tool.Placement.kindSkill "api-local-test"
          placedItem "architect" Agentic.Tool.Placement.kindSkill "openapi-contract" ]
    let all (_: string) = true
    match resolvePlaced "developer" lockEntries [ "dev-phase" ] all with
    | Ok p ->
        Assert.Equal<string list>(
            [ ".agents/agents/developer/skills/api-local-test/SKILL.md"; ".agents/agents/developer/skills/swift-package/SKILL.md" ],
            p.Skills
        )
        Assert.Equal<string list>([ ".agents/agents/developer/modules/dev-phase/SKILL.md" ], p.ModulePaths)
        Assert.Equal(Some ".agents/agents/developer/modules/INDEX.md", p.Index)
    | Error e -> failwith $"unexpected refusal {e.Path}"
    let bare = obj """{"step_id":"x","key":"x","role":"implement"}"""
    let c = enrichCard bare { enrichment None with PlacedSkills = [ "a" ]; ModulePaths = [ "b" ]; ModuleIndex = Some "c" }
    let skillsNode = c["skills"].AsArray()
    let modulesNode = c["module_paths"].AsArray()
    Assert.Equal("a", skillsNode[0].GetValue<string>())
    Assert.Equal("b", modulesNode[0].GetValue<string>())
    Assert.Equal("c", c["module_index"].GetValue<string>())
    let empty = enrichCard bare (enrichment None)
    Assert.Equal(0, empty["skills"].AsArray().Count)
    Assert.False(empty.ContainsKey("module_index"))

[<Fact>]
let ``resolvePlaced refuses a module path under another agent's folder`` () =
    let all (_: string) = true
    match resolvePlaced "developer" [] [ "../architect/modules/x" ] all with
    | Error e ->
        Assert.Equal("outside", e.Why)
        Assert.Contains("..", e.Path)
    | Ok _ -> failwith "expected a refusal"
    // a lock entry naming another agent's folder through its name is refused too
    match resolvePlaced "developer" [ placedItem "developer" Agentic.Tool.Placement.kindSkill "../../architect/skills/x" ] [] all with
    | Error e -> Assert.Equal("outside", e.Why)
    | Ok _ -> failwith "expected a refusal"
    Assert.False(insideAgentFolder "developer" ".agents/agents/architect/modules/m/SKILL.md")
    Assert.True(insideAgentFolder "developer" ".agents/agents/developer/modules/m/SKILL.md")

[<Fact>]
let ``resolvePlaced refuses a missing module`` () =
    let none (_: string) = false
    match resolvePlaced "developer" [] [ "dev-phase" ] none with
    | Error e ->
        Assert.Equal("missing", e.Why)
        Assert.Equal(".agents/agents/developer/modules/dev-phase/SKILL.md", e.Path)
        Assert.Contains("card_refused", refusalMessage "implement" e)
    | Ok _ -> failwith "expected a refusal"
    // no modules, no skills: valid even with nothing on disk
    Assert.True((resolvePlaced "developer" [] [] none |> Result.isOk))

let private stub =
    obj """{"run_id":"16e9bad1","step_id":"implement","key":"implement","role":"implement","command":"speckit.implement","retry_cap":2,"item":null,"inside_fan_out":false,"task":null,"handoff_path":"/abs/x/handoff.json"}"""

[<Fact>]
let ``enriched card carries every contract field plus tier and model`` () =
    let c = enrichCard stub (enrichment (Some "haiku"))
    for field in
        [ "kind"; "key"; "step_id"; "run_id"; "session"; "workflow_id"; "role"; "command"; "item"; "inside_fan_out"; "task_id"
          "inputs"; "outputs"; "modules"; "retry_cap"; "agent"; "agent_layer"; "agent_path"; "brief_path"; "isolation"; "dispatch"
          "tier"; "model" ] do
        Assert.True(c.ContainsKey(field), $"missing {field}")
    Assert.Equal("agent", c["kind"].GetValue<string>())
    Assert.Equal("bd-12", c["task_id"].GetValue<string>())
    Assert.Equal("native-subagent", c["isolation"].GetValue<string>())
    let d = c["dispatch"].AsObject()
    Assert.Equal("claude", d["host"].GetValue<string>())
    Assert.Equal("developer", d["subagent_type"].GetValue<string>())
    Assert.Equal("haiku", d["model"].GetValue<string>())
    Assert.Equal("_code_agent/20261117-fix-login/runs/implement/handoff.json", c["handoff_path"].GetValue<string>())
    Assert.True(c.ContainsKey("task")) // stub fields outside the contract are kept

[<Fact>]
let ``no model in the manifest means no model field, never an error`` () =
    let c = enrichCard stub (enrichment None)
    Assert.False(c.ContainsKey("model"))
    Assert.False(c["dispatch"].AsObject().ContainsKey("model"))
    Assert.Equal("simple", c["tier"].GetValue<string>())

[<Fact>]
let ``re-enriching an enriched card drops a model that is no longer configured`` () =
    let first = enrichCard stub (enrichment (Some "haiku"))
    let again = enrichCard first { enrichment None with Tier = "strong" }
    Assert.False(again.ContainsKey("model"))
    Assert.Equal("strong", again["tier"].GetValue<string>())
    Assert.True(again.ContainsKey("task"))

[<Fact>]
let ``brief follows the template with paths and ids only`` () =
    let c = enrichCard stub (enrichment (Some "haiku"))
    let brief = renderBrief c 1 "claude" None None []
    let lines = brief.Split('\n')
    Assert.Equal("# Step implement — role implement (run 16e9bad1, session 20261117-fix-login, attempt 1/2)", lines[0])
    Assert.Contains("- Role definition: .agents/agents/developer.md", lines)
    Assert.Contains("- Command to run: speckit.implement — file .claude/skills/speckit-implement/SKILL.md (per host adapter)", lines)
    Assert.Contains("- Task: bd-12 (br show bd-12)", lines)
    Assert.Contains("- Inputs (read as needed): specs/015-fix-login/spec.md", lines)
    Assert.Contains("- Required modules: none", lines)
    Assert.Contains("- Output contract: code, tests; artifacts must exist on disk", lines)
    Assert.Contains(
        "- Write the handoff to: _code_agent/20261117-fix-login/runs/implement/handoff.json (schema below; ≤ 8 KB; summary ≤ 800 chars)",
        lines
    )
    Assert.Contains("- Do not edit state.json, events.jsonl, run.json or card.json.", lines)
    Assert.DoesNotContain("\r", brief)

[<Fact>]
let ``every brief carries the FR-101 wrong-workspace line and the workspace id when known`` () =
    let fixedLine = "- If this brief looks meant for another project or chat, stop and say so in the handoff instead of acting."
    let plain = renderBrief (enrichCard stub (enrichment None)) 1 "claude" None None []
    Assert.Contains(fixedLine, plain.Split('\n'))
    Assert.DoesNotContain("- Workspace:", plain)
    let withId = enrichCard stub { enrichment None with WorkspaceId = Some "0123456789abcdef" }
    Assert.Equal("0123456789abcdef", (match withId["workspace_id"] with null -> "" | n -> n.GetValue<string>()))
    let brief = renderBrief withId 1 "claude" None None []
    Assert.Contains(fixedLine, brief.Split('\n'))
    Assert.Contains("- Workspace: 0123456789abcdef", brief)

[<Fact>]
let ``workspaceMismatch refuses another id and ignores cards without one`` () =
    let withId = enrichCard stub { enrichment None with WorkspaceId = Some "aaaa" }
    Assert.True((workspaceMismatch withId "bbbb").IsSome)
    Assert.True((workspaceMismatch withId "aaaa").IsNone)
    Assert.True((workspaceMismatch (enrichCard stub (enrichment None)) "bbbb").IsNone)

[<Fact>]
let ``brief lists module index and project instructions only when present`` () =
    let c = enrichCard stub (enrichment None)
    let brief = renderBrief c 2 "claude" (Some ".agents/modules/implement.md") (Some ".agents/instructions/INDEX.md") []
    Assert.Contains(
        "- Required modules: none. Module index: .agents/modules/implement.md; project instructions: .agents/instructions/INDEX.md\n",
        brief
    )
    Assert.Contains("attempt 2/2", brief)
    let noCommand = enrichCard (obj """{"step_id":"x","key":"x","role":"implement"}""") (enrichment None)
    Assert.Contains("- Command to run: none; do the work of your role as the role definition says\n", renderBrief noCommand 1 "claude" None None [])

[<Fact>]
let ``command file follows the Claude Code adapter`` () =
    Assert.Equal(Some ".claude/skills/speckit-specify/SKILL.md", commandFile "claude" (Some "speckit.specify"))
    Assert.Equal(None, commandFile "cursor" (Some "speckit.specify"))
    Assert.Equal(None, commandFile "claude" None)

// --- budget line (T038) ---

[<Fact>]
let ``budget line has the contract shape for ok, warn and over`` () =
    Assert.Equal("budget: orchestrator 18400/30000 est_tokens (61%) ok", budgetLine (checkBudget 18400 30000))
    Assert.Equal("budget: orchestrator 21000/30000 est_tokens (70%) warn", budgetLine (checkBudget 21000 30000))
    Assert.Equal("budget: orchestrator 2520/2000 est_tokens (126%) over", budgetLine (checkBudget 2520 2000))

[<Fact>]
let ``budget events: none for ok, budget_warning for warn, budget_exceeded checkpoint_required for over`` () =
    Assert.Equal(None, budgetEvent "t" None (checkBudget 100 30000))
    let warn = (budgetEvent "t" (Some Budget.Ok) (checkBudget 21000 30000)).Value
    Assert.Equal("budget_warning", warn.Type)
    Assert.Equal(70, warn.Payload["pct"].GetValue<int>())
    let over = (budgetEvent "t" (Some Budget.Warn) (checkBudget 2520 2000)).Value
    Assert.Equal("budget_exceeded", over.Type)
    Assert.Equal("checkpoint_required", over.Payload["action"].GetValue<string>())
    Assert.Equal("orchestrator_tokens", over.Payload["budget"].GetValue<string>())
    Assert.Equal(2520, over.Payload["actual"].GetValue<int>())
    Assert.Equal(2000, over.Payload["limit"].GetValue<int>())

// --- next: line (Q-B9) ---

[<Fact>]
let ``next line for one card names key, subagent, model and the step done call`` () =
    let one = CardsPending [ { Key = "implement"; Agent = "developer"; Model = Some "haiku" } ]
    Assert.Equal(
        "next: dispatch card implement to subagent developer with model haiku (send its dispatch.prompt unchanged, also when the agent is already running), then run: reins step done s1 implement",
        nextLine "s1" one
    )
    let noModel = CardsPending [ { Key = "implement"; Agent = "developer"; Model = None } ]
    Assert.Contains("with the host default model", nextLine "s1" noModel)

[<Fact>]
let ``next line for a batch lists every key`` () =
    let cards = [ 0..2 ] |> List.map (fun i -> { Key = $"fan__impl__{i}"; Agent = "developer"; Model = None })
    let line = nextLine "s1" (CardsPending cards)
    Assert.StartsWith("next: dispatch cards fan__impl__0, fan__impl__1, fan__impl__2 ", line)
    Assert.EndsWith("then run reins step done s1 <key> for each", line)

[<Fact>]
let ``over budget means checkpoint before any dispatch; a finished run comes first`` () =
    let one = CardsPending [ { Key = "implement"; Agent = "developer"; Model = None } ]
    Assert.Equal(
        "next: checkpoint, then start a fresh session and run reins step next s1 --fresh",
        nextLine "s1" OverBudget
    )
    Assert.Equal("over", statusOf OverBudget)
    ignore one
    Assert.StartsWith("next: stop and tell the human the workflow completed", nextLine "s1" EngineCompleted)
    Assert.Equal(
        "next: stop and ask the human: step implement failed (boom); a retry is theirs to run in a terminal: reins step next s1 --retry implement",
        nextLine "s1" (EngineFailed(Some "implement", "boom"))
    )
    Assert.StartsWith("next: stop and tell the human the workflow was aborted", nextLine "s1" (EngineAborted "Gate rejected"))
    Assert.StartsWith("next: stop and ask the human: the engine is paused at step review-spec", nextLine "s1" (PausedWithoutCard "review-spec"))

[<Fact>]
let ``status words follow the contract`` () =
    Assert.Equal("pending", statusOf (CardsPending []))
    Assert.Equal("pending", statusOf (PausedWithoutCard "g"))
    Assert.Equal("completed", statusOf EngineCompleted)
    Assert.Equal("aborted", statusOf (EngineAborted ""))
    Assert.Equal("failed", statusOf (EngineFailed(None, "")))

// --- engine argv and output ---

[<Fact>]
let ``engine argv is a fixed template with session and spec as single arguments`` () =
    Assert.Equal<string list>(
        [ "workflow"; "run"; "pipeline-micro"; "-i"; "session=s1"; "-i"; "spec=Fix the \"login\" race; rm -rf /"; "--json" ],
        runArgv "pipeline-micro" "s1" "Fix the \"login\" race; rm -rf /"
    )
    Assert.Equal<string list>([ "workflow"; "resume"; "16e9bad1"; "--json" ], resumeArgv "16e9bad1")

[<Fact>]
let ``the first json object is found in merged process output`` () =
    let text = "Running step pre {not json}\n{\n  \"run_id\": \"7546d169\",\n  \"note\": \"a } inside\",\n  \"status\": \"paused\"\n}\n\nsome stderr"
    let o = (extractJsonObject text).Value
    Assert.Equal("7546d169", o["run_id"].GetValue<string>())
    Assert.Equal("paused", o["status"].GetValue<string>())
    Assert.Equal(None, extractJsonObject "Error: Workflow validation failed")


// --- budget per orchestrator session, events on change (A) ---

let private ev (at: string) (t: string) (key: string option) : Journal.JournalEvent =
    let p = JsonObject()
    match key with
    | Some k -> p["key"] <- JsonValue.Create(k)
    | None -> ()
    { At = at; Type = t; Agent = None; Payload = p }

[<Fact>]
let ``budget events are written only when the status changes`` () =
    Assert.Equal(None, budgetEvent "t" (Some Budget.Over) (checkBudget 2520 2000))
    Assert.Equal(None, budgetEvent "t" (Some Budget.Warn) (checkBudget 21000 30000))
    Assert.Equal("budget_exceeded", (budgetEvent "t" None (checkBudget 2520 2000)).Value.Type)
    Assert.Equal(None, budgetEvent "t" (Some Budget.Over) (checkBudget 10 30000)) // back to ok: no event

[<Fact>]
let ``the session baseline is the later of the last session start and the engine start`` () =
    let events =
        [ ev "2026-11-23T10:00:00Z" sessionStartedType None
          ev "2026-11-23T11:00:00Z" sessionStartedType None ]
    Assert.Equal("2026-11-23T11:00:00Z", sessionBaseline events "2026-11-23T09:00:00Z")
    Assert.Equal("2026-11-23T12:00:00Z", sessionBaseline events "2026-11-23T12:00:00Z")
    Assert.Equal("2026-11-23T09:00:00Z", sessionBaseline [] "2026-11-23T09:00:00Z")

[<Fact>]
let ``session load counts only cards and handoffs since the baseline, plus cards printed now`` () =
    let events =
        [ ev "2026-11-23T10:00:00Z" "run_dispatched" (Some "old")
          ev "2026-11-23T10:00:00Z" "run_closed" (Some "old")
          ev "2026-11-23T11:00:00Z" sessionStartedType None
          ev "2026-11-23T11:05:00Z" "run_dispatched" (Some "a")
          ev "2026-11-23T11:06:00Z" "run_closed" (Some "a") ]
    let since = sessionBaseline events ""
    let load = sessionLoad 1000 100 since events (fun _ -> 50) (fun _ -> 20) [ "a", 50, false; "b", 70, false ]
    // kernel 1000 + lane 100 + card a 50 (dispatch event; reprint not counted again) + card b 70 (printed now) + handoff a 20
    Assert.Equal(1240, load)
    // a card re-issued now counts again
    Assert.Equal(1290, sessionLoad 1000 100 since events (fun _ -> 50) (fun _ -> 20) [ "a", 50, true; "b", 70, false ])

// --- tool gate (T039) ---

[<Fact>]
let ``a failed required tool blocks, a failed optional one degrades, an override lets one through`` () =
    let checks =
        [ { Id = "specify"; Required = true; Status = "ok"; Fix = None }
          { Id = "fake-req"; Required = true; Status = "not_installed"; Fix = Some "install it" }
          { Id = "fake-opt"; Required = false; Status = "probe_failed"; Fix = None } ]
    let v = toolGate checks []
    Assert.Equal<string list>([ "fake-req" ], v.Blocked |> List.map (fun c -> c.Id))
    Assert.Equal<string list>([ "fake-opt" ], v.Degraded)
    let o = toolGate checks [ "fake-req", "waived for the demo" ]
    Assert.Empty(o.Blocked)
    Assert.Equal<string list>([ "fake-req"; "fake-opt" ], o.Degraded)
    Assert.Equal<(string * string) list>([ "fake-req", "waived for the demo" ], o.Overridden)
    Assert.Contains("required tool 'fake-req' is not_installed for step implement (role implement); fix (macos-arm64): install it", blockedMessage "macos-arm64" "implement" "implement" v.Blocked)

[<Fact>]
let ``a status file is fresh only inside the freshness window`` () =
    let now = DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc)
    Assert.True(statusFresh (Some "2026-11-23T11:30:00Z") 60 now)
    Assert.False(statusFresh (Some "2026-11-23T10:30:00Z") 60 now)
    Assert.False(statusFresh None 60 now)

// --- gates and legacy runs (T040) ---

let private yamlRoot (text: string) =
    let stream = YamlStream()
    stream.Load(new StringReader(text))
    stream.Documents[0].RootNode :?> YamlMappingNode

let private legacyMicro =
    yamlRoot
        "steps:\n  - id: specify\n    command: speckit.specify\n  - id: review-spec\n    type: gate\n    message: \"Approve minimal spec before implement.\"\n    options: [approve, reject]\n    on_reject: abort\n    verdict_input: spec_verdict\n    show_file: specs/demo/spec.md\n"

[<Fact>]
let ``gate fields come from the persisted workflow and a workflow without agent steps is legacy`` () =
    let g = (gateInfo legacyMicro "review-spec").Value
    Assert.Equal("Approve minimal spec before implement.", g.Message)
    Assert.Equal<string list>([ "approve"; "reject" ], g.Options)
    Assert.Equal(Some "spec_verdict", g.VerdictInput)
    Assert.Equal(Some "specs/demo/spec.md", g.ShowFile)
    Assert.Equal(None, gateInfo legacyMicro "specify")
    Assert.True(isLegacy legacyMicro)
    Assert.False(isLegacy (yamlRoot "steps:\n  - id: f\n    type: fan-out\n    step:\n      id: impl\n      type: agent\n      role: implement\n"))
    let card = gateCard "review-spec" "review-spec" "r1" "s1" "pipeline-micro" g
    Assert.Equal("gate", card["kind"].GetValue<string>())
    let gate = card["gate"].AsObject()
    Assert.Equal("specs/demo/spec.md", gate["show_file"].GetValue<string>())
    Assert.Equal(Some g, gateOfCard card)

[<Fact>]
let ``paused gates come from step results, with the current step as fallback`` () =
    let e =
        parseEngineState (obj """{"run_id":"r1","status":"paused","current_step_id":"review-spec","step_results":{"specify":{"type":"command","status":"completed"},"review-spec":{"type":"gate","status":"paused"}}}""")
    Assert.Equal<string list>([ "review-spec" ], pausedGates e (Some legacyMicro))
    let noType = { e with Steps = Map.empty }
    Assert.Equal<string list>([ "review-spec" ], pausedGates noType (Some legacyMicro))
    Assert.Empty(pausedGates noType None)

[<Fact>]
let ``gate cards are not agent cards in the pending set`` () =
    let e = parseEngineState (obj """{"run_id":"r1","status":"paused","step_results":{"review-spec":{"type":"gate","status":"paused"}}}""")
    let gate = { Key = "review-spec"; Card = obj """{"kind":"gate","key":"review-spec","step_id":"review-spec"}""" }
    Assert.Empty(pendingCards e [ gate ])

[<Fact>]
let ``gate next line asks the question with options and show_file`` () =
    let g = (gateInfo legacyMicro "review-spec").Value
    Assert.Equal(
        "next: show the human the gate card verbatim: \"Approve minimal spec before implement.\" (show them specs/demo/spec.md) Reply with one of: approve | reject. Wait for the human's answer in the chat (never answer for them), then run: reins step done s1 review-spec --verdict <their option>",
        nextLine "s1" (GatePending("review-spec", g))
    )
    Assert.Equal<string list>([ "workflow"; "resume"; "r1"; "-i"; "spec_verdict=approve"; "--json" ], gateResumeArgv "r1" "spec_verdict" "approve")

// --- step done (T041) ---

[<Fact>]
let ``done next line: human stop first, then finished engine, then re-issue, then open batch, else step next`` () =
    Assert.Equal(
        "next: run reins step next s1 to get card implement again (attempt 2, tier simple)",
        doneNextLine "s1" "implement" (Reissue(2, "simple", false)) [] "paused" None ""
    )
    Assert.Equal(
        "next: run reins step next s1 to get card implement again, escalated to tier strong (attempt 3)",
        doneNextLine "s1" "implement" (Reissue(3, "strong", true)) [] "paused" None ""
    )
    Assert.Equal(
        "next: stop and ask the human: step implement was refused at tier simple and again at tier strong (last reasons: missing_field: summary); no further card is issued; a retry is theirs to run in a terminal: reins step next s1 --retry implement",
        doneNextLine "s1" "implement" (HumanStop [ "missing_field: summary" ]) [] "failed" (Some "implement") "boom"
    )
    Assert.Equal(
        "next: wait for the open cards fan__impl__2; run reins step done s1 <key> as each agent returns",
        doneNextLine "s1" "fan__impl__0" NoRefusal [ "fan__impl__2" ] "paused" None ""
    )
    Assert.Equal("next: run reins step next s1", doneNextLine "s1" "implement" NoRefusal [] "paused" None "")
    Assert.StartsWith("next: stop and ask the human: step implement failed", doneNextLine "s1" "implement" NoRefusal [] "failed" (Some "implement") "boom")
    Assert.StartsWith("next: stop and tell the human the workflow completed", doneNextLine "s1" "x" NoRefusal [] "completed" None "")

[<Fact>]
let ``a refused handoff exits 1, an accepted one 0`` () =
    let d = { Key = "implement"; State = "rejected"; Attempt = 1; Reasons = [ "unparsable" ]; Resumed = false; EngineStatus = "paused"; Next = "" }
    Assert.Equal(1, doneExitCode d)
    Assert.Equal(0, doneExitCode { d with Reasons = []; State = "closed" })

// --- gap 4: applies_if ---

let private toolReq (appliesIf: (string * string) option) : Tools.ToolReq =
    { Id = "br"; Kind = "tracker-cli"; Layer = None; DefaultNeed = Tools.Required; Rules = []; AppliesIf = appliesIf
      Platforms = [ "macos-arm64" ]; Version = Some([ "br"; "--version" ], "(\\d+)"); VersionRange = None
      Probe = Some(Tools.Argv([ "br"; "capabilities" ], 0)); ProbeByHost = []; Fix = []; Source = "core/tools.yml" }

[<Fact>]
let ``a tool skipped by applies_if does not apply`` () =
    let beads = Some(obj """{"tracker":{"type":"beads"}}""")
    let none = Some(obj """{"tracker":{"type":"none"}}""")
    Assert.True(toolApplies beads "claude" (toolReq (Some("tracker.type", "beads"))))
    Assert.False(toolApplies none "claude" (toolReq (Some("tracker.type", "beads"))))
    Assert.False(toolApplies None "claude" (toolReq (Some("tracker.type", "beads"))))
    Assert.True(toolApplies none "claude" (toolReq None))
    Assert.False(toolApplies none "claude" { toolReq None with Probe = None; ProbeByHost = [ "cursor", Tools.Builtin "always_ok" ] })
    Assert.Equal(Some "beads", manifestText beads "tracker.type")

// --- T042: out-of-set diff ---

[<Fact>]
let ``porcelain paths include untracked files and the new side of a rename`` () =
    let text = " M src/a.fs\n?? docs/new.md\nR  old.fs -> src/new.fs\nA  _code_agent/s/x.json\n"
    Assert.Equal<string list>([ "src/a.fs"; "docs/new.md"; "src/new.fs"; "_code_agent/s/x.json" ], parsePorcelain text)

[<Fact>]
let ``changed files are the diff plus status paths not in the baseline, without _code_agent`` () =
    let changed = changedSince [ "dirty.txt" ] [ "src/a.fs" ] [ "dirty.txt"; "docs/x.md"; "_code_agent/s/runs/k/run.json" ]
    Assert.Equal<string list>([ "src/a.fs"; "docs/x.md" ], changed)

[<Fact>]
let ``step config carries task id, work kind and declared files`` () =
    let root =
        yamlRoot "steps:\n  - id: implement\n    type: agent\n    role: implement\n    task_id: bd-7\n    work_kind: fix\n    files: [src/]\n"
    let c = stepConfig root "implement"
    Assert.Equal(Some "bd-7", c.TaskId)
    Assert.Equal(Some "fix", c.WorkKind)
    Assert.Equal<string list>([ "src/" ], c.DeclaredFiles)
    let card = enrichCard stub { enrichment None with TaskId = None; Config = c }
    Assert.Equal("bd-7", card["task_id"].GetValue<string>())
    Assert.Equal("fix", card["work_kind"].GetValue<string>())

// --- Spec 014 E2: work_kind on the card, diagnose ---

let private fanStub (item: string) =
    obj ("""{"run_id":"r","step_id":"implement","key":"implement__0","role":"implement","retry_cap":2,"inside_fan_out":true,"item":""" + item + "}")

[<Fact>]
let ``E2 card takes work_kind from the plan item, then a marker in the task line, then the step`` () =
    let kindOf (c: System.Text.Json.Nodes.JsonObject) = match c["work_kind"] with null -> "" | n -> n.GetValue<string>()
    let fromItem = enrichCard (fanStub """{"id":"T5","title":"Repair the parser","work_kind":"fix"}""") (enrichment None)
    Assert.Equal("fix", kindOf fromItem)
    Assert.False(fromItem.ContainsKey "work_kind_note")
    let fromMarker = enrichCard (fanStub """{"id":"T6","title":"[fix] Repair the parser"}""") (enrichment None)
    Assert.Equal("fix", kindOf fromMarker)
    let fromStep = enrichCard (fanStub """{"id":"T7","title":"Add a verb"}""") { enrichment None with Config = { emptyConfig with WorkKind = Some "feature" } }
    Assert.Equal("feature", kindOf fromStep)
    // the item wins over the step
    let both = enrichCard (fanStub """{"id":"T8","title":"x","work_kind":"refactor"}""") { enrichment None with Config = { emptyConfig with WorkKind = Some "fix" } }
    Assert.Equal("refactor", kindOf both)

[<Fact>]
let ``E2 an unknown or invalid work_kind is treated as not fix and the card says so`` () =
    let unknown = enrichCard (fanStub """{"id":"T9","title":"Add a verb"}""") (enrichment None)
    Assert.False(unknown.ContainsKey "work_kind")
    Assert.Contains("treated as not `fix`", unknown["work_kind_note"].GetValue<string>())
    let bad = enrichCard (fanStub """{"id":"T9","title":"x","work_kind":"bugfix"}""") (enrichment None)
    Assert.False(bad.ContainsKey "work_kind")
    Assert.Contains("'bugfix' is not one of", bad["work_kind_note"].GetValue<string>())
    let brief = renderBrief bad 1 "claude" None None []
    Assert.Contains("Work kind: work_kind 'bugfix'", brief.Replace("\r\n", "\n"))

[<Fact>]
let ``E2 a diagnose step is read from the workflow and marked on the card`` () =
    let root =
        yamlRoot "steps:\n  - id: diagnose\n    type: agent\n    role: implement\n    work_kind: fix\n    diagnose: true\n"
    let c = stepConfig root "diagnose"
    Assert.True(c.Diagnose)
    let card = enrichCard stub { enrichment None with Config = c }
    Assert.True(card["diagnose"].GetValue<bool>())
    let brief = renderBrief card 1 "claude" None None []
    Assert.Contains("DIAGNOSE run", brief)

[<Fact>]
let ``E2 a diagnose run is refused for a tracked file it changed, not for untracked notes or the session folder`` () =
    let reasons =
        diagnoseReasonsOf [ "src/a.fs"; "notes/diag.md"; "_code_agent/s/runs/k/x.json" ] (Set.ofList [ "notes/diag.md" ])
    Assert.Equal<string list>([ "diagnose_changed_tracked_file: src/a.fs (a diagnose run reads and runs code but changes no tracked file; put the diagnosis in the handoff)" ], reasons)
    Assert.Empty(diagnoseReasonsOf [] Set.empty)

// --- T044: usage log ---

[<Fact>]
let ``usage checks: no log is unverified, a fix needs a query call unless degraded, live lookups must be recorded`` () =
    Assert.Equal(([], "unverified"), usageCheck "fix" false None None)
    let searchOnly = Some [ { Tool = "Grep"; Layer = Some "fallback"; Ok = true } ]
    let rs, v = usageCheck "fix" false searchOnly None
    Assert.Equal("true", v)
    Assert.StartsWith("no_code_intelligence_call", rs.Head)
    Assert.Equal<string list>([], fst (usageCheck "fix" true searchOnly None))
    let withQuery = Some [ { Tool = "serena"; Layer = Some "query"; Ok = true } ]
    Assert.Equal<string list>([], fst (usageCheck "fix" false withQuery (Some "query")))
    Assert.StartsWith("unverified_live_lookup", (fst (usageCheck "feature" false withQuery (Some "structural"))).Head)
    let parsed = parseUsage "{\"at\":\"t\",\"tool\":\"serena\",\"layer\":\"query\",\"ok\":true}\nnot json\n"
    Assert.Equal<UsageCall list>([ { Tool = "serena"; Layer = Some "query"; Ok = true } ], parsed)

// --- T045: tracker mirror ---

[<Fact>]
let ``tracker status must match the run result, and the CLI comes from the tool requirements`` () =
    Assert.True(Runs.trackerStatusMatches "done" "closed")
    Assert.False(Runs.trackerStatusMatches "done" "open")
    Assert.True(Runs.trackerStatusMatches "failed" "in_progress")
    Assert.False(Runs.trackerStatusMatches "failed" "closed")
    Assert.Equal(Some "open", Runs.parseTrackerStatus "[{\"id\":\"bd-1\",\"status\": \"open\"}]")
    Assert.Equal(None, Runs.parseTrackerStatus "no json")
    let t = Runs.trackerFor (Some "beads") [ toolReq (Some("tracker.type", "beads")) ]
    Assert.Equal(Some "br", t.Exe)
    Assert.Equal(None, (Runs.trackerFor (Some "github") [ toolReq (Some("tracker.type", "beads")) ]).Exe)

[<Fact>]
let ``artifact kinds for line budgets`` () =
    Assert.Equal("spec", artifactKind "specs/015-x/spec.md")
    Assert.Equal("tasks", artifactKind "specs/015-x/tasks.md")
    Assert.Equal("code", artifactKind "src/a.fs")

[<Fact>]
let ``a re-issued brief quotes the previous refusal and names degraded tools`` () =
    let c = enrichCard stub (enrichment None)
    c["degraded_tools"] <- JsonArray(JsonValue.Create("ast-grep"))
    let brief = renderBrief c 2 "claude" None None [ "missing_field: summary" ]
    Assert.Contains("- Previous handoff refused (attempt 1): missing_field: summary. Fix these in the new handoff.\n", brief)
    Assert.Contains("- Degraded: these tools are unavailable, work without them: ast-grep\n", brief)


// --- validation defects (T052 follow-up) ---

[<Fact>]
let ``a recorded dispatch baseline is kept, a skipped or absent one is not`` () =
    Assert.True(baselineRecorded (obj """{"dispatch_baseline":{"head":"abc","status":[]}}"""))
    Assert.False(baselineRecorded (obj """{"dispatch_baseline":{"skipped":"git failed"}}"""))
    Assert.False(baselineRecorded (obj "{}"))

[<Fact>]
let ``a gate answered with a different verdict is refused, the same verdict is idempotent`` () =
    let refusal = gateAnsweredDifferently "review-spec" (Some "approve") (Some "reject")
    Assert.True(refusal.IsSome)
    Assert.Contains("approve", refusal.Value)
    Assert.Equal(None, gateAnsweredDifferently "review-spec" (Some "approve") (Some "approve"))
    Assert.Equal(None, gateAnsweredDifferently "review-spec" None (Some "approve"))

[<Fact>]
let ``a brief over its budget is refused`` () =
    Assert.True((briefRefusal "implement" 3284 1500).IsSome)
    Assert.Equal(None, briefRefusal "implement" 1500 1500)

[<Fact>]
let ``a long or multi-line spec is refused`` () =
    Assert.True((specRefusal (String('x', 501))).IsSome)
    Assert.True((specRefusal "line one\nline two").IsSome)
    Assert.Contains("path", (specRefusal "a\nb").Value)
    Assert.Equal(None, specRefusal (String('x', 500)))
    Assert.Equal(None, specRefusal "add a login button")
