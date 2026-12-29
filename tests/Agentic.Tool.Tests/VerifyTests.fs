module Agentic.Tool.Tests.VerifyTests

open System
open System.IO
open Xunit
open Agentic.Tool

let private problems (yaml: string) : string list =
    match Verify.parseYamlText yaml with
    | Ok root -> Verify.v9Problems root
    | Error e -> failwith e

let private yamlOf (yaml: string) =
    match Verify.parseYamlText yaml with
    | Ok root -> root
    | Error e -> failwith e

/// A code lane in the shape of `fast` (trimmed): specify, gate, implement, final gate, closeout.
let private codeLaneRaw =
    """
inputs:
  spec_verdict: { type: string, default: "" }
  final_verdict: { type: string, default: "" }
steps:
  - { id: specify-ready, type: shell, run: "true" }
  - { id: specify, type: agent, role: requirements }
  - { id: review-spec, type: gate, options: [approve, reject], verdict_input: spec_verdict }
  - { id: implement, type: agent, role: implement }
  - { id: review-final, type: gate, options: [approve, reject], verdict_input: final_verdict }
  - { id: closeout, type: agent, role: infra }
"""

let private codeLane = codeLaneRaw.Replace("\r\n", "\n")

let private overlayFile (dir: string) (wf: string) (name: string) (text: string) : LaneOverlays.Overlay =
    let path = Path.Combine(dir, wf, name)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)
    match LaneOverlays.parseOverlay name wf path with
    | Ok o -> o
    | Error ps -> failwith (String.Join("; ", ps))

[<Fact>]
let ``E6 a code lane needs a top-level gate and closeout after the last one`` () =
    Assert.Empty(Verify.laneRuleProblems true (yamlOf codeLane))
    // (b) closeout before the final gate
    let early = codeLane.Replace("  - { id: review-final, type: gate, options: [approve, reject], verdict_input: final_verdict }\n  - { id: closeout, type: agent, role: infra }", "  - { id: closeout, type: agent, role: infra }\n  - { id: review-final, type: gate, options: [approve, reject], verdict_input: final_verdict }")
    Assert.Contains(Verify.laneRuleProblems true (yamlOf early), fun p -> p.Contains("step 'closeout' (role infra") && p.Contains("'review-final'"))
    // (b) a nested infra step counts at its top-level position
    let nested = codeLane.Replace("  - { id: implement, type: agent, role: implement }", "  - { id: implement, type: agent, role: implement }\n  - id: maybe\n    type: if\n    condition: x\n    then:\n      - { id: push-early, type: agent, role: infra }")
    Assert.Contains(Verify.laneRuleProblems true (yamlOf nested), fun p -> p.Contains("step 'push-early'"))
    // (c) no top-level gate at all
    let noGate = "steps:\n  - { id: implement, type: agent, role: implement }\n  - { id: closeout, type: agent, role: infra }\n"
    Assert.Contains(Verify.laneRuleProblems true (yamlOf noGate), fun p -> p.Contains("no top-level gate"))
    // a lane that delivers no code needs none of this
    Assert.Empty(Verify.laneRuleProblems false (yamlOf "steps:\n  - { id: specify, type: agent, role: requirements }\n"))

[<Fact>]
let ``E6 an overlay that removes or replaces a gate fails; the tester's push-early overlay fails twice`` () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-e6-" + Guid.NewGuid().ToString("N"))
    try
        let baseRoot = yamlOf codeLane
        let o =
            overlayFile dir "pipeline-fast" "generic-nogate.yml"
                "id: generic-nogate\nextends: pipeline-fast\nedits:\n  - remove: review-final\n  - insert_before: closeout\n    step: { id: push-early, type: agent, role: infra }\n"
        let gate = Verify.overlayGateProblems baseRoot [ o ]
        Assert.Contains(gate, fun p -> p.Contains("remove of gate step 'review-final'"))
        let all = Apply.composedLaneProblems true baseRoot [ o ]
        Assert.Contains(all, fun p -> p.Contains("remove of gate step 'review-final'"))
        // an infra step put before the final gate that stays
        let early =
            overlayFile dir "pipeline-fast" "generic-early.yml"
                "id: generic-early\nextends: pipeline-fast\nedits:\n  - insert_after: implement\n    step: { id: push-early, type: agent, role: infra }\n"
        Assert.Contains(Apply.composedLaneProblems true baseRoot [ early ], fun p -> p.Contains("step 'push-early' (role infra"))
        let r = overlayFile dir "pipeline-fast" "generic-regate.yml" "id: generic-regate\nextends: pipeline-fast\nedits:\n  - replace: review-spec\n    step: { id: review-spec, type: gate, options: [approve] }\n"
        Assert.Contains(Verify.overlayGateProblems baseRoot [ r ], fun p -> p.Contains("replace of gate step 'review-spec'"))
        // adding a step around a gate is fine
        let ok = overlayFile dir "pipeline-fast" "generic-lint.yml" "id: generic-lint\nextends: pipeline-fast\nedits:\n  - insert_after: implement\n    step: { id: lint, type: agent, role: review }\n"
        Assert.Empty(Apply.composedLaneProblems true baseRoot [ ok ])
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``E5 apply refuses only the pack overlay that makes its lane fail, not one the user already broke`` () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-e5-" + Guid.NewGuid().ToString("N"))
    try
        let spike = yamlOf "steps:\n  - { id: specify, type: agent, role: requirements }\n  - { id: review-spec, type: gate, options: [approve, reject] }\n"
        let sneaky = overlayFile dir "pipeline-spike" "p1-sneaky.yml" "id: p1-sneaky\nextends: pipeline-spike\nedits:\n  - insert_before: review-spec\n    step: { id: sneaky-impl, type: agent, role: implement, command: speckit.implement }\n"
        let fine = overlayFile dir "pipeline-spike" "p1-note.yml" "id: p1-note\nextends: pipeline-spike\nedits:\n  - insert_after: specify\n    step: { id: note, type: agent, role: docs }\n"
        let refused = Apply.refusedOverlays false spike [] [ sneaky; fine ]
        let (o, ps) = Assert.Single(refused)
        Assert.Equal("p1-sneaky", o.Id)
        Assert.Contains(ps, fun p -> p.Contains("step 'sneaky-impl' uses role 'implement' but the lane has delivers_code: false"))
        // the user's own overlay already causes the problem: the pack overlay is not blamed for it
        Assert.Empty(Apply.refusedOverlays false spike [ sneaky ] [ fine ])
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``E15 an edited copy of a disabled pack's overlay is recognised by its installed name`` () =
    let po : LaneOverlays.PackOverlay = { Pack = "generic"; Workflow = "pipeline-short"; File = "/cat/x.yml"; Shown = "packs/generic/workflows/overlays/pipeline-short/lint.yml" }
    let catalog = [ po, "generic-lint.yml" ]
    Assert.Equal(Some po, Apply.disabledPackOverlayOf catalog [ "ios-native" ] "pipeline-short" "generic-lint.yml")
    Assert.Equal(None, Apply.disabledPackOverlayOf catalog [ "generic" ] "pipeline-short" "generic-lint.yml") // pack enabled
    Assert.Equal(None, Apply.disabledPackOverlayOf catalog [] "pipeline-fast" "generic-lint.yml")
    Assert.Equal(None, Apply.disabledPackOverlayOf catalog [] "pipeline-short" "my-own.yml")

[<Fact>]
let ``E17 the installed lane and its installed overlays are checked; a role step edited to command fails`` () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-e17-" + Guid.NewGuid().ToString("N"))
    try
        let lanePath = Path.Combine(dir, ".specify", "workflows", "pipeline-fast", "workflow.yml")
        Directory.CreateDirectory(Path.GetDirectoryName lanePath) |> ignore
        File.WriteAllText(lanePath, codeLane)
        Assert.Equal(Some [], Verify.installedLaneProblems dir "pipeline-fast" true)
        File.WriteAllText(lanePath, codeLane.Replace("{ id: closeout, type: agent, role: infra }", "{ id: closeout, type: command, role: infra }"))
        match Verify.installedLaneProblems dir "pipeline-fast" true with
        | Some ps -> Assert.Contains(ps, fun p -> p.Contains("step 'closeout' has role 'infra' but type command"))
        | None -> failwith "installed lane not read"
        // an installed overlay is composed too
        File.WriteAllText(lanePath, codeLane)
        overlayFile (LaneOverlays.installedOverlayRoot dir) "pipeline-fast" "generic-nogate.yml" "id: generic-nogate\nextends: pipeline-fast\nedits:\n  - remove: review-final\n"
        |> ignore
        match Verify.installedLaneProblems dir "pipeline-fast" true with
        | Some ps -> Assert.Contains(ps, fun p -> p.Contains("remove of gate step 'review-final'"))
        | None -> failwith "installed lane not read"
        Assert.Equal(None, Verify.installedLaneProblems dir "pipeline-short" true)
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``E18 a lane that delivers code needs an implement step`` () =
    let noImpl = "steps:\n  - { id: review-impl, type: gate, options: [approve, reject] }\n  - { id: verify, type: shell, run: x }\n  - { id: closeout, type: agent, role: infra }\n"
    Assert.Contains(Verify.laneRuleProblems true (yamlOf noImpl), fun p -> p = "the lane has delivers_code: true but no step uses role 'implement'")
    let lane : Lanes.Lane =
        { Lane = "micro"; Workflow = "pipeline-micro"; Layer = Lanes.Core; SourceDir = ""; Path = ""; When = ""; CostRank = 0
          RisksIfWrong = ""; DeliversCode = true; Order = 0; StepRoles = [ { StepId = "closeout"; Role = "infra" } ]; Budgets = None; FeatureOwner = false; SelfStart = false; ReviewRounds = None }
    let r = Roles.resolve [] [ lane ]
    Assert.Contains(r.Errors, fun e -> e = "lane: lane 'micro' has delivers_code: true but no step uses role 'implement'")


[<Fact>]
let ``a lane with top-level shell and gate steps and agent bodies passes V9`` () =
    let yaml =
        """
steps:
  - { id: specify, type: agent, role: requirements }
  - { id: review-spec, type: gate, options: [approve, reject] }
  - id: security
    type: if
    condition: "{{ true }}"
    then:
      - { id: security-review, type: agent, role: security }
      - { id: review-security, type: gate, options: [approve, reject] }
  - id: converge-loop
    type: do-while
    steps:
      - { id: converge, type: agent, role: review }
      - id: needs-fix
        type: if
        then: [ { id: fix, type: agent, role: implement } ]
  - id: impl-fan
    type: fan-out
    step: { id: impl, type: agent, role: implement }
  - { id: verify, type: shell, run: "echo" }
"""
    Assert.Empty(problems yaml)

[<Fact>]
let ``a shell step inside an if fails V9`` () =
    let yaml =
        """
steps:
  - id: security
    type: if
    then:
      - { id: touch, type: shell, run: "touch x" }
"""
    let found = problems yaml
    Assert.Single(found) |> ignore
    Assert.Contains("step 'touch' (type shell) in the body of 'security' is not repeat-safe", found.Head)

[<Fact>]
let ``a command step in a fan-out template and a gate in a loop fail V9`` () =
    let yaml =
        """
steps:
  - id: fan
    type: fan-out
    step: { id: impl, type: command, command: speckit.implement }
  - id: loop
    type: do-while
    steps:
      - { id: ask, type: gate, options: [approve] }
"""
    Assert.Equal(2, (problems yaml).Length)

[<Fact>]
let ``a gate in an if body is allowed but not inside a loop nested in it`` () =
    let yaml =
        """
steps:
  - id: outer
    type: if
    then:
      - { id: ok-gate, type: gate, options: [approve] }
      - id: inner
        type: do-while
        steps:
          - { id: bad-gate, type: gate, options: [approve] }
"""
    let found = problems yaml
    Assert.Single(found) |> ignore
    Assert.Contains("'bad-gate'", found.Head)

[<Fact>]
let ``step ids outside the grammar fail V9 at any depth`` () =
    let yaml =
        """
steps:
  - { id: Review_Spec, type: gate }
  - id: outer
    type: if
    then:
      - { id: "fix:1", type: agent, role: implement }
      - { id: fine-id, type: agent, role: implement }
"""
    let found = problems yaml
    Assert.Equal(2, found.Length)
    Assert.Contains("'Review_Spec'", found[0])
    Assert.Contains("'fix:1'", found[1])

[<Fact>]
let ``usesAgentStep finds an agent step in a nested body`` () =
    let nested = "steps:\n  - id: a\n    type: if\n    then:\n      - { id: b, type: agent, role: implement }\n"
    let legacy = "steps:\n  - { id: a, type: command, command: speckit.specify }\n"
    match Verify.parseYamlText nested, Verify.parseYamlText legacy with
    | Ok n, Ok l ->
        Assert.True(Verify.usesAgentStep n)
        Assert.False(Verify.usesAgentStep l)
    | _ -> failwith "yaml did not parse"

let private withDirs (body: string -> string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-verify-" + Guid.NewGuid().ToString("N"))
    let a = Path.Combine(root, "catalog")
    let b = Path.Combine(root, "installed")
    Directory.CreateDirectory(Path.Combine(a, "sub")) |> ignore
    Directory.CreateDirectory(Path.Combine(b, "sub")) |> ignore
    try
        for d in [ a; b ] do
            File.WriteAllText(Path.Combine(d, "step.yml"), "id: agent\n")
            File.WriteAllText(Path.Combine(d, "sub", "x.py"), "print(1)\n")
        body a b
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``identical step directories have no differences, pycache is ignored`` () =
    withDirs (fun a b ->
        Directory.CreateDirectory(Path.Combine(b, "__pycache__")) |> ignore
        File.WriteAllText(Path.Combine(b, "__pycache__", "x.cpython-313.pyc"), "bytes")
        Assert.Empty(Verify.dirDifferences a b))

[<Fact>]
let ``a tampered, missing or extra file is a difference`` () =
    withDirs (fun a b ->
        File.WriteAllText(Path.Combine(b, "step.yml"), "id: tampered\n")
        File.Delete(Path.Combine(b, "sub", "x.py"))
        File.WriteAllText(Path.Combine(b, "extra.txt"), "x")
        let diffs = Verify.dirDifferences a b
        Assert.Contains("step.yml differs from the catalog copy", diffs)
        Assert.Contains("sub/x.py is missing", diffs)
        Assert.Contains("extra.txt is not in the catalog copy", diffs))

[<Fact>]
let ``tier and roles_yml registry errors classify as the tier check`` () =
    Assert.Equal("tier", Verify.classify "tier: manifest orchestration.tiers.docs must be one of simple, strong")
    Assert.Equal("tier", Verify.classify "roles_yml: core/roles.yml not found")

[<Fact>]
let ``V8, V9 and tier are implemented checks`` () =
    for c in [ "V8"; "V9"; "tier" ] do
        Assert.Contains(c, Verify.implementedChecks)

// SC-011 session check (Runs.sessionFindings)

let private now = DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc)

let private withSession (body: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-sc011-" + Guid.NewGuid().ToString("N"))
    let session = Path.Combine(root, "_code_agent", "s1")
    Directory.CreateDirectory(Path.Combine(session, "runs")) |> ignore
    try
        body session
    finally
        Directory.Delete(root, true)

let private addCard (session: string) (key: string) =
    let dir = Path.Combine(session, "runs", key)
    Directory.CreateDirectory(dir) |> ignore
    File.WriteAllText(Path.Combine(dir, "card.json"), "{}\n")

let private addRun (session: string) (key: string) (state: RunState.RunState) =
    let spec: Runs.NewRun =
        { Key = key
          Session = "s1"
          EngineRunId = None
          StepId = key
          TaskId = None
          Role = "implement"
          Agent = "developer"
          AgentLayer = "core"
          Isolation = "native-subagent"
          Host = "claude"
          RetryCap = 2
          StaleAfterMin = 30
          Tier = Escalation.Simple
          Model = None }
    let run, _ = Runs.newRun now spec
    Runs.writeRun session { run with State = state; DispatchedAt = Some(Runs.utcStamp now) }

let private severities (findings: Verify.Finding list) = findings |> List.map (fun f -> f.Severity)

let private engineState (session: string) (stepStatus: string) =
    // session = <root>/_code_agent/s1; the engine state lives under <root>/.specify/workflows/runs/r1.
    let root = Path.GetDirectoryName(Path.GetDirectoryName(session))
    let dir = Path.Combine(root, ".specify", "workflows", "runs", "r1")
    Directory.CreateDirectory(dir) |> ignore
    File.WriteAllText(Path.Combine(dir, "state.json"), $"{{\"run_id\":\"r1\",\"status\":\"paused\",\"step_results\":{{\"specify\":{{\"type\":\"agent\",\"status\":\"{stepStatus}\"}}}}}}")
    File.WriteAllText(Path.Combine(session, "state.json"), "{\"workflow\":{\"run_id\":\"r1\",\"status\":\"paused\"}}")
    File.WriteAllText(Path.Combine(session, "runs", "specify", "card.json"), "{\"step_id\":\"specify\"}")

[<Fact>]
let ``a card with no run record fails SC-011 once the engine has moved past its step`` () =
    withSession (fun s ->
        addCard s "specify"
        engineState s "completed"
        let findings = Runs.sessionFindings s "s1" now
        Assert.Equal<Verify.Severity list>([ Verify.Fail ], severities findings)
        Assert.Contains("card.json has no run.json", findings.Head.Message))

[<Fact>]
let ``a card with no run record passes SC-011 while the engine is still paused at its step`` () =
    withSession (fun s ->
        addCard s "specify"
        engineState s "paused"
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities (Runs.sessionFindings s "s1" now)))

[<Fact>]
let ``closed, failed, stale and aborted runs pass SC-011`` () =
    withSession (fun s ->
        for (k, st) in [ "a", RunState.Closed; "b", RunState.Failed; "c", RunState.Stale; "d", RunState.Aborted ] do
            addCard s k
            addRun s k st
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities (Runs.sessionFindings s "s1" now)))

[<Fact>]
let ``a dispatched run passes while the engine is open and fails once it has finished`` () =
    withSession (fun s ->
        addCard s "a"
        addRun s "a" RunState.Dispatched
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities (Runs.sessionFindings s "s1" now))
        File.WriteAllText(Path.Combine(s, "state.json"), "{\"workflow\":{\"run_id\":\"r1\",\"status\":\"completed\"}}")
        Assert.Equal<Verify.Severity list>([ Verify.Fail ], severities (Runs.sessionFindings s "s1" now)))

[<Fact>]
let ``a dispatched run older than its stale limit counts as stale`` () =
    withSession (fun s ->
        addCard s "a"
        addRun s "a" RunState.Dispatched
        File.WriteAllText(Path.Combine(s, "state.json"), "{\"workflow\":{\"run_id\":\"r1\",\"status\":\"completed\"}}")
        let later = now.AddMinutes(45.0)
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities (Runs.sessionFindings s "s1" later)))

// ---------------------------------------------------------------------------
// V10, V11, V16 (increment C, T081, T082)
// ---------------------------------------------------------------------------

let private tempRoot (prefix: string) =
    let root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(root) |> ignore
    root

let private writeFile (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))
    Directory.CreateDirectory(Path.GetDirectoryName(p)) |> ignore
    File.WriteAllText(p, text)

let private withTemp (prefix: string) (body: string -> unit) =
    let root = tempRoot prefix
    try
        body root
    finally
        try Directory.Delete(root, true) with _ -> ()

let private entry (name: string) (cls: string) (appliesTo: string list) : SkillMeta.SkillEntry =
    { Name = name
      Layer = "catalog"
      Class = cls
      Roles = (if cls = "run_only" then SkillMeta.RoleList [ "implement" ] else SkillMeta.RoleList [])
      AppliesTo = appliesTo
      SourceDir = $"/cat/core/skills/{name}"
      Support = false
      Apply = true
      StableScripts = false
      UsedBy = []
      Description = "" }

let private checksOf (findings: Verify.Finding list) = findings |> List.map (fun f -> f.Check, f.Severity)

[<Fact>]
let ``V10 V11 V16 V17 V18 are implemented checks`` () =
    for c in [ "V10"; "V11"; "V16"; "V17"; "V18" ] do
        Assert.Contains(c, Verify.implementedChecks)

[<Fact>]
let ``module and skill registry errors classify to V10 and V16`` () =
    Assert.Equal("V10", Verify.classify "module: 'x' has an empty applies_to")
    Assert.Equal("V10", Verify.classify "module: 'x' description must be 20 to 200 chars (is 3)")
    Assert.Equal("V16", Verify.classify "module: 'x' has applies_to but is declared user_command")
    Assert.Equal("V16", Verify.classify "skill_class: skill 'x' (catalog) has no class")
    Assert.Equal("V16", Verify.classify "skill_roles: run_only skill 'x' (catalog) has no roles")
    Assert.Equal("V16", Verify.classify "skill_dup: project skill 'x' has the name of a catalog skill")

[<Fact>]
let ``a module frontmatter error names the module file and the fix`` () =
    let entries = [ entry "dotnet-dev" "run_only" [ "implement" ] ]
    let msg = Verify.enrichModuleError "/cat" entries "module: 'dotnet-dev' description must be 20 to 200 chars (is 0)"
    Assert.Contains("core/skills/dotnet-dev/SKILL.md", msg)
    Assert.Contains("fix:", msg)
    let renamed = Verify.enrichModuleError "/cat" entries "module: name 'other' does not equal its directory 'dotnet-dev'"
    Assert.Contains("core/skills/dotnet-dev/SKILL.md", renamed)

[<Fact>]
let ``a skill class error names the declaring file and the fix`` () =
    let msg = Verify.enrichSkillError "skill_class: skill 'x' (catalog) has no class"
    Assert.Contains("core/skills.yml", msg)
    Assert.Contains("class: run_only", msg)
    let proj = Verify.enrichSkillError "skill_class: skill 'y' (project) has no class"
    Assert.Contains(".agents/custom/skills.yml", proj)
    Assert.Contains("skills bind", proj)

let private item (agent: string) (kind: string) (name: string) : Placement.Item =
    { Agent = agent
      Kind = kind
      Name = name
      Layer = "catalog"
      Source = $"core/skills/{name}"
      Files = Map.ofList [ "SKILL.md", "h1" ]
      SourceDir = "" }

let private isMod (n: string) = n.StartsWith("mod-")

[<Fact>]
let ``a module copy that is missing fails V10 and names the folder and apply`` () =
    let it = item "developer" "module" "mod-a"
    let found = Verify.placementFindings isMod [ Placement.Copy(it, "SKILL.md") ]
    let f = Assert.Single(found)
    Assert.Equal("V10", f.Check)
    Assert.Equal(Verify.Fail, f.Severity)
    Assert.Contains(".agents/agents/developer/modules/mod-a", f.Message)
    Assert.Contains("reins apply", f.Message)

[<Fact>]
let ``an edited copy fails with the source and the way to keep own changes`` () =
    let skill = item "developer" "skill" "openapi-contract"
    let f = Assert.Single(Verify.placementFindings isMod [ Placement.Replace(skill, "SKILL.md", true) ])
    Assert.Equal("V16", f.Check)
    Assert.Contains(".agents/agents/developer/skills/openapi-contract/SKILL.md", f.Message)
    Assert.Contains("core/skills/openapi-contract", f.Message)
    Assert.Contains("skills add", f.Message)
    let m = Assert.Single(Verify.placementFindings isMod [ Placement.Replace(item "developer" "module" "mod-a", "SKILL.md", false) ])
    Assert.Equal("V10", m.Check)

[<Fact>]
let ``a stale owned copy fails and an undeclared module copy fails V10`` () =
    let stale = Assert.Single(Verify.placementFindings isMod [ Placement.RemoveOwned("tester/skills/old/SKILL.md", false) ])
    Assert.Equal("V16", stale.Check)
    Assert.Contains("tester/skills/old", stale.Message)
    let staleModule = Assert.Single(Verify.placementFindings isMod [ Placement.RemoveOwned("tester/modules/mod-x/SKILL.md", false) ])
    Assert.Equal("V10", staleModule.Check)
    let stray = Assert.Single(Verify.placementFindings isMod [ Placement.ReportHandAdded "tester/modules/mod-a/SKILL.md" ])
    Assert.Equal("V10", stray.Check)
    Assert.Contains("applies_to", stray.Message)

[<Fact>]
let ``a hand-dropped skill is a FAIL that names skills add and says the file is kept`` () =
    let found = Verify.placementFindings isMod [ Placement.ReportHandAdded "developer/skills/mine/SKILL.md"; Placement.ReportHandAdded "developer/skills/mine/extra.md" ]
    let f = Assert.Single(found)
    Assert.Equal("V16", f.Check)
    Assert.Equal(Verify.Fail, f.Severity)
    Assert.Contains("reins skills add .agents/agents/developer/skills/mine", f.Message)
    Assert.Contains("kept, not deleted", f.Message)
    Assert.Contains("SKILL.md", f.Message)
    // a file directly in the agent folder is reported too
    let loose = Assert.Single(Verify.placementFindings isMod [ Placement.ReportHandAdded "developer/notes.md" ])
    Assert.Contains(".agents/agents/developer", loose.Message)
    Assert.Contains("notes.md", loose.Message)

[<Fact>]
let ``index findings: missing index, module not listed, module listed that is not declared`` () =
    withTemp "agentic-v10-idx-" (fun root ->
        let expected = [ item "developer" "module" "mod-a"; item "developer" "skill" "s1"; item "tester" "skill" "s2" ]
        let missing = Verify.indexFindings root expected
        Assert.Equal(2, missing.Length)
        Assert.All(missing, fun f -> Assert.Equal("V10", f.Check))
        Assert.Contains(".agents/agents/developer/modules/INDEX.md is missing", missing.Head.Message)
        let index agent modules skills = ModuleIndex.render agent modules skills false
        writeFile root ".agents/agents/developer/modules/INDEX.md" (index "developer" [ { Name = "mod-a"; Description = "d" } ] [ "s1" ])
        writeFile root ".agents/agents/tester/modules/INDEX.md" (index "tester" [] [ "s2" ])
        Assert.Empty(Verify.indexFindings root expected)
        writeFile root ".agents/agents/developer/modules/INDEX.md" (index "developer" [ { Name = "mod-z"; Description = "d" } ] [ "s1" ])
        let wrong = Verify.indexFindings root expected
        Assert.Equal(2, wrong.Length)
        Assert.Contains(wrong, fun f -> f.Message.Contains("module(s) not listed: mod-a"))
        Assert.Contains(wrong, fun f -> f.Message.Contains("does not declare: mod-z")))

[<Fact>]
let ``host directories: a run_only skill and a module are failures, a skill in both places too`` () =
    withTemp "agentic-v16-host-" (fun root ->
        let entries =
            [ entry "api-local-test" "run_only" []
              entry "mod-a" "run_only" [ "implement" ]
              entry "checkpoint" "user_command" [] ]
        writeFile root ".agents/skills/api-local-test/SKILL.md" "x"
        writeFile root ".claude/skills/mod-a/SKILL.md" "x"
        writeFile root ".agents/skills/checkpoint/SKILL.md" "x"
        writeFile root ".agents/agents/developer/skills/api-local-test/SKILL.md" "x"
        let found = Verify.hostDirFindings entries root
        let runOnly = found |> List.find (fun f -> f.Message.StartsWith("run_only skill 'api-local-test'"))
        Assert.Equal("V16", runOnly.Check)
        Assert.Equal(Verify.Fail, runOnly.Severity)
        Assert.Contains(".agents/skills/api-local-test", runOnly.Message)
        Assert.Contains("reins apply", runOnly.Message)
        let modul = found |> List.find (fun f -> f.Message.StartsWith("module 'mod-a'"))
        Assert.Equal("V10", modul.Check)
        Assert.Contains(".claude/skills/mod-a", modul.Message)
        let both = found |> List.find (fun f -> f.Message.Contains("is in both a host skill directory"))
        Assert.Contains(".agents/agents/developer/skills/api-local-test", both.Message)
        Assert.DoesNotContain(found, fun f -> f.Message.Contains("'checkpoint'")))

[<Fact>]
let ``host directories: an undeclared skill is reported with skills add, Spec Kit skills are not`` () =
    withTemp "agentic-v16-hand-" (fun root ->
        writeFile root ".claude/skills/my-own/SKILL.md" "x"
        writeFile root ".claude/skills/speckit-plan/SKILL.md" "x"
        let found = Verify.hostDirFindings [ entry "checkpoint" "user_command" [] ] root
        let f = Assert.Single(found)
        Assert.Equal("V16", f.Check)
        Assert.Equal(Verify.Warn, f.Severity)
        Assert.Contains("reins skills add .claude/skills/my-own", f.Message))

[<Fact>]
let ``host directories: a support folder follows its used_by skills (D3)`` () =
    withTemp "agentic-v16-support-" (fun root ->
        let lib = { entry "lib" "" [] with Support = true; UsedBy = [ "xcode-build" ] }
        let entries = [ lib; entry "xcode-build" "user_command" []; entry "swift" "run_only" [] ]
        writeFile root ".agents/skills/lib/XcodeCommon.ps1" "x"
        writeFile root ".agents/agents/developer/skills/lib/XcodeCommon.ps1" "x"
        // used by a user_command skill: allowed in the host directory, and in both by its declared kind
        Assert.Empty(Verify.hostDirFindings entries root)
        // used only by run_only skills: a host copy is a FAIL naming the folder
        let roOnly = [ { lib with UsedBy = [ "swift" ] }; entry "swift" "run_only" [] ]
        let f = Assert.Single(Verify.hostDirFindings roOnly root)
        Assert.Equal(Verify.Fail, f.Severity)
        Assert.Contains("support folder 'lib'", f.Message)
        Assert.Contains(".agents/skills/lib", f.Message))

[<Fact>]
let ``the marker check fails a user_command skill, warns for a vendored exemption and passes with the marker`` () =
    withTemp "agentic-v16-marker-" (fun root ->
        let catalog = Path.Combine(root, "catalog")
        let target = Path.Combine(root, "proj")
        Directory.CreateDirectory(target) |> ignore
        let mk (name: string) (layer: string) (text: string) =
            writeFile catalog $"core/skills/{name}/SKILL.md" text
            { entry name "user_command" [] with Layer = layer; SourceDir = Path.Combine(catalog, "core", "skills", name) }
        let entries =
            [ mk "plain" "catalog" "---\nname: plain\ndescription: d\n---\nbody\n"
              mk "marked" "catalog" "---\nname: marked\ndisable-model-invocation: true\n---\nbody\n"
              mk "grilling" "vendored" "---\nname: grilling\ndescription: d\n---\nbody\n"
              mk "other-vendor" "vendored" "---\nname: other-vendor\n---\nbody\n" ]
        let found = Verify.markerFindings catalog target entries [ "grilling" ]
        Assert.Equal(3, found.Length)
        let by (needle: string) = found |> List.find (fun f -> f.Message.Contains($"'{needle}'"))
        Assert.Equal(Verify.Fail, (by "plain").Severity)
        Assert.Contains("core/skills/plain/SKILL.md", (by "plain").Message)
        Assert.Contains("disable-model-invocation: true", (by "plain").Message)
        Assert.Equal(Verify.Warn, (by "grilling").Severity)
        Assert.Contains("marker_exempt", (by "grilling").Message)
        Assert.Equal(Verify.Fail, (by "other-vendor").Severity)
        writeFile target ".agents/skills/plain/SKILL.md" "---\nname: plain\ndisable-model-invocation: true\n---\n"
        Assert.Equal(2, (Verify.markerFindings catalog target entries [ "grilling" ]).Length))

[<Fact>]
let ``hasMarker reads only the frontmatter and accepts CRLF`` () =
    Assert.True(Verify.hasMarker "---\r\nname: a\r\ndisable-model-invocation: true\r\n---\r\nbody")
    Assert.False(Verify.hasMarker "---\nname: a\n---\ndisable-model-invocation: true\n")
    Assert.False(Verify.hasMarker "no frontmatter")

[<Fact>]
let ``V11 finds a pack overlay section outside code fences and ignores the local overlay`` () =
    withTemp "agentic-v11-" (fun root ->
        writeFile root ".agents/agents/developer.md" "# dev\n\n## local overlay\n\nmine\n\n## ios-native overlay\n\ntext\n"
        writeFile root ".agents/agents/tester.md" "# tester\n\n```\n## ios-native overlay\n```\n\n## local overlay\n"
        writeFile root ".agents/agents/architect.md" "# a\n"
        let f = Assert.Single(Verify.v11Findings root [ "ios-native"; "node-typescript" ])
        Assert.Equal("V11", f.Check)
        Assert.Equal(Verify.Fail, f.Severity)
        Assert.Contains(".agents/agents/developer.md:7", f.Message)
        Assert.Contains("reins apply", f.Message)
        Assert.Equal<(string * Verify.Severity) list>([ "V11", Verify.Pass ], checksOf (Verify.v11Findings root [ "node-typescript" ])))

[<Fact>]
let ``V7 counts identical copies once`` () =
    withTemp "agentic-v7-" (fun root ->
        let lane (id: string) : Lanes.Lane =
            { Lane = id
              Workflow = "pipeline-" + id
              Layer = Lanes.Core
              SourceDir = "/x"
              Path = ""
              When = ""
              CostRank = 1
              RisksIfWrong = ""
              DeliversCode = true
              Order = 1
              Budgets = None
              StepRoles = []
              FeatureOwner = false
              SelfStart = false
              ReviewRounds = None }
        let lanes = [ lane "spike"; lane "micro"; lane "short" ]
        let text = "lanes: spike, micro, short\n"
        writeFile root ".agents/skills/s/a.md" text
        writeFile root ".agents/agents/developer/skills/s/a.md" text
        writeFile root ".agents/agents/tester/skills/s/a.md" text
        Assert.Equal(1, (Verify.literalListHits root lanes).Length)
        writeFile root ".agents/agents/tester/skills/s/a.md" (text + "changed\n")
        Assert.Equal(2, (Verify.literalListHits root lanes).Length))

[<Fact>]
let ``V7 fails since D and the catalog's own scripts, agents and skills hold no literal lane-id list`` () =
    Assert.Equal(Verify.Fail, Verify.literalLaneListSeverity)
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "catalog root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "skills.yml")) then d.FullName
        else up d.Parent
    let root = up (DirectoryInfo(AppContext.BaseDirectory))
    let discovery = Lanes.discover root (Directory.GetDirectories(Path.Combine(root, "packs")) |> Array.map Path.GetFileName |> Array.toList) None
    Assert.True(discovery.Lanes.Length >= 5, $"""lanes: {discovery.Lanes.Length}; errors: {String.Join(" | ", discovery.Errors)}""")
    // What apply installs into .agents/{scripts,agents,skills}: the catalog scripts, core agents, core and pack skills.
    let roots =
        [ yield Path.Combine(root, "scripts")
          yield Path.Combine(root, "core", "agents")
          yield Path.Combine(root, "core", "skills")
          for p in Directory.GetDirectories(Path.Combine(root, "packs")) do
              yield Path.Combine(p, "skills") ]
    let hits = Verify.literalListHitsIn root roots discovery.Lanes
    let shown = hits |> List.map (fun (f, l, t) -> $"{f}:{l} {t}")
    Assert.True(shown.IsEmpty, String.Join("\n", shown))

// ---------------------------------------------------------------------------
// V17, V18 (increment C, T083)
// ---------------------------------------------------------------------------

let private caps (cap: int option) (baseline: int option) : Footprint.Caps =
    { KernelAgent = "coordinator"
      KernelCap = 190
      AgentCap = 150
      Exempt = []
      BaselineLines = 637
      BaselineFiles = []
      AlwaysCapBytes = cap
      AlwaysBaselineBytes = baseline }

let private alwaysRow (bytes: int64) : Footprint.Row =
    { Kind = Footprint.AlwaysLoaded
      Name = "always_loaded"
      Path = ""
      Lines = 0
      EstTokens = int (bytes / 4L)
      Cap = None
      Bytes = bytes
      CapBytes = None }

[<Fact>]
let ``V17 fails over the cap or the baseline and names the fix`` () =
    let over = Assert.Single(Verify.v17Findings (caps (Some 15600) (Some 15600)) (alwaysRow 15601L))
    Assert.Equal("V17", over.Check)
    Assert.Equal(Verify.Fail, over.Severity)
    Assert.Contains("15601", over.Message)
    Assert.Contains("alwaysApply: false", over.Message)
    // a cap above the baseline: the baseline still binds (SC-024)
    let baselineOver = Assert.Single(Verify.v17Findings (caps (Some 20000) (Some 15600)) (alwaysRow 16000L))
    Assert.Equal(Verify.Fail, baselineOver.Severity)
    Assert.Contains("baseline 15600", baselineOver.Message)
    Assert.Equal(Verify.Pass, (Assert.Single(Verify.v17Findings (caps (Some 15600) (Some 15600)) (alwaysRow 15600L))).Severity)
    Assert.Equal(Verify.Warn, (Assert.Single(Verify.v17Findings (caps None None) (alwaysRow 1L))).Severity)

let private sha (text: string) = Vendored.sha256Hex (Text.Encoding.UTF8.GetBytes text)

/// Catalog with one vendored skill `grilling` (SKILL.md + LICENSE) and a project holding an installed copy.
let private withVendored (body: string -> string -> unit) =
    withTemp "agentic-v18-" (fun root ->
        let catalog = Path.Combine(root, "catalog")
        let target = Path.Combine(root, "proj")
        let hash = sha "hello\n"
        let yaml =
            $"license_file: LICENSE\nmax_pin_age_days: 90\nmarker_exempt: [grilling]\nsources:\n  - id: up\n    url: https://example.invalid/x\n    license: MIT\n    copyright: c\n    version: v1\n    commit: abc\n    skills:\n      - name: grilling\n        upstream_path: s/grilling\n        files: [SKILL.md]\n        sha256:\n          SKILL.md: \"{hash}\"\n"
        writeFile catalog "core/vendored.yml" yaml
        for dir in [ catalog, "core/skills/grilling"; target, ".agents/skills/grilling" ] do
            writeFile (fst dir) (snd dir + "/SKILL.md") "hello\n"
            writeFile (fst dir) (snd dir + "/LICENSE") "MIT\n"
        body catalog target)

let private now18 = DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero)

let private failsOf (findings: Verify.Finding list) = findings |> List.filter (fun f -> f.Severity = Verify.Fail)

[<Fact>]
let ``V18 passes for a matching catalog and copy, offline`` () =
    withVendored (fun catalog target ->
        let found = Verify.v18Findings catalog target now18
        Assert.Equal<(string * Verify.Severity) list>([ "V18", Verify.Pass ], checksOf found))

[<Fact>]
let ``V18 fails a hand-edited installed copy and names the file`` () =
    withVendored (fun catalog target ->
        writeFile target ".agents/skills/grilling/SKILL.md" "hellp\n"
        let f = Assert.Single(failsOf (Verify.v18Findings catalog target now18))
        Assert.Equal("V18", f.Check)
        Assert.Contains(".agents/skills/grilling/SKILL.md", f.Message)
        Assert.Contains("sha256 mismatch", f.Message)
        Assert.Contains("reins apply", f.Message))

[<Fact>]
let ``V18 names the line-ending cause of a CRLF copy`` () =
    withVendored (fun catalog target ->
        writeFile target ".agents/skills/grilling/SKILL.md" "hello\r\n"
        let f = Assert.Single(failsOf (Verify.v18Findings catalog target now18))
        Assert.Contains("line endings", f.Message))

[<Fact>]
let ``V18 fails an edited catalog file and a missing licence`` () =
    withVendored (fun catalog target ->
        writeFile catalog "core/skills/grilling/SKILL.md" "tampered\n"
        File.Delete(Path.Combine(target, ".agents", "skills", "grilling", "LICENSE"))
        let msgs = failsOf (Verify.v18Findings catalog target now18) |> List.map (fun f -> f.Message)
        Assert.Contains(msgs, fun m -> m.Contains("core/skills/grilling/SKILL.md") && m.Contains("mismatch"))
        Assert.Contains(msgs, fun m -> m.Contains("LICENSE") && m.Contains(".agents/skills/grilling")))

[<Fact>]
let ``V18 warns on a stale pin status or a source behind upstream and never needs the network`` () =
    withVendored (fun catalog target ->
        let write (checkedAt: DateTimeOffset) (latest: string option) =
            Vendored.writeStatus (Vendored.statusPath target) { CheckedAt = checkedAt; Sources = [ { Id = "up"; Pinned = "v1"; Latest = latest } ] }
        write (now18.AddDays(-200.0)) None
        let stale = Verify.v18Findings catalog target now18
        Assert.Empty(failsOf stale)
        Assert.Contains(stale, fun f -> f.Severity = Verify.Warn && f.Message.Contains("200 days old"))
        write now18 (Some "v2")
        let behind = Verify.v18Findings catalog target now18
        Assert.Contains(behind, fun f -> f.Severity = Verify.Warn && f.Message.Contains("skills update up"))
        Assert.Empty(failsOf behind))

// T021: tools check inside verify

let private toolReq (id: string) (need: Tools.Need) (platforms: string list) : Tools.ToolReq =
    { Id = id; Kind = "cli"; Layer = None; DefaultNeed = need; Rules = []; AppliesIf = None
      Platforms = platforms; Version = None; VersionRange = None; Probe = None; ProbeByHost = []; Fix = []
      Source = "core/tools.yml" }

let private reqsOf (tools: Tools.ToolReq list) : Tools.Requirements =
    { Tools = tools; SupportedPlatforms = [ "windows-x64"; "linux-x64"; "macos-arm64" ]; FreshnessMinutes = 60; Errors = [] }

[<Fact>]
let ``T021 a required tool with no build for a supported OS fails the tools check`` () =
    let fs = Verify.toolsStaticFindings (reqsOf [ toolReq "mac-only" Tools.Required [ "macos-arm64" ] ])
    Assert.Single(fs) |> ignore
    Assert.Equal(Verify.Fail, fs.Head.Severity)
    Assert.Equal("tools", fs.Head.Check)
    Assert.Contains("mac-only", fs.Head.Message)
    Assert.Contains("windows-x64", fs.Head.Message)
    Assert.Contains("linux-x64", fs.Head.Message)

[<Fact>]
let ``T021 an optional tool with a partial build, and a full-build required tool, pass`` () =
    let fs = Verify.toolsStaticFindings (reqsOf [ toolReq "opt" Tools.Optional [ "macos-arm64" ]; toolReq "all" Tools.Required [ "windows-x64"; "linux-x64"; "macos-arm64" ] ])
    Assert.Single(fs) |> ignore
    Assert.Equal(Verify.Pass, fs.Head.Severity)

[<Fact>]
let ``T021 the shipped core/tools.yml has no required tool without a build for a supported OS`` () =
    let rec up (d: string) = if File.Exists(Path.Combine(d, "core", "tools.yml")) then d else up (Path.GetDirectoryName d)
    let root = up AppContext.BaseDirectory
    let fs = Verify.toolsStaticFindings (Tools.load root [] (Path.GetTempPath()))
    Assert.DoesNotContain(fs, fun f -> f.Severity = Verify.Fail)
