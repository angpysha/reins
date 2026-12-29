module Agentic.Tool.Tests.MicroLaneTests

// Spec 025 FR-013 to FR-015: `micro` has one gate, the agent may open it by itself, and its gate says when the change became too large.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests

let private yamlOf (text: string) = match Verify.parseYamlText text with Ok root -> root | Error e -> failwith e

let private lanes () = (Lanes.discover (SkillMetaTests.realCatalogRoot ()) [] None).Lanes

[<Fact>]
let ``FR-013 micro has the one gate review-impl, after implement, where the spec is judged too`` () =
    let micro = lanes () |> List.find (fun l -> l.Lane = "micro")
    let text = File.ReadAllText(Path.Combine(micro.SourceDir, "workflow.yml"))
    Assert.Equal<string list>([ "review-impl" ], RunGuard.gatePlan (yamlOf text) |> List.map (fun g -> g.Id))
    Assert.DoesNotContain("spec_verdict", text)
    Assert.True(Steps.judgesSpecLate (yamlOf text) "review-impl")
    Assert.False(Steps.judgesSpecLate (yamlOf TestHelpers.twoGateMicro) "review-impl")
    Assert.False(Steps.judgesSpecLate (yamlOf TestHelpers.twoGateMicro) "review-spec")
    Assert.False(Steps.judgesSpecLate (yamlOf text) "no-such-gate")

[<Fact>]
let ``FR-014 only micro has self_start, and a registry without the field says no`` () =
    Assert.Equal<string list>([ "micro" ], lanes () |> List.filter (fun l -> l.SelfStart) |> List.map (fun l -> l.Lane))
    let root = Path.Combine(Path.GetTempPath(), "micro-lane-" + Guid.NewGuid().ToString("N"))
    try
        let read (fields: string) =
            write (Lanes.registryPath root) ("""{"lanes":[{"lane":"micro","workflow":"pipeline-micro"FIELDS}]}""".Replace("FIELDS", fields))
            (Lanes.tryReadRegistryLanes root).Value.Head.SelfStart
        Assert.False(read "")
        Assert.False(read ""","self_start":false""")
        Assert.False(read ""","self_start":"true" """)
        Assert.True(read ""","self_start":true""")
        // what the registry and `reins lanes` print is read back
        let micro = lanes () |> List.find (fun l -> l.Lane = "micro")
        write (Lanes.registryPath root) ($"""{{"lanes":[{(Roles.laneToJson micro).ToJsonString()}]}}""")
        Assert.True((Lanes.tryReadRegistryLanes root).Value.Head.SelfStart)
        let package = Path.Combine(root, "pipeline-micro")
        let laneYml = File.ReadAllText(Path.Combine(micro.SourceDir, "lane.yml"))
        write (Path.Combine(package, "workflow.yml")) TestHelpers.twoGateMicro
        write (Path.Combine(package, "lane.yml")) (laneYml.Replace("self_start: true", "self_start: maybe"))
        let errors = ResizeArray<string>()
        Assert.True((Lanes.parsePackage Lanes.Core root package errors).IsNone)
        Assert.Contains(errors, fun e -> e.Contains "field 'self_start' must be true or false (got 'maybe')")
    finally
        TestHelpers.deleteTree root

[<Fact>]
let ``FR-015 the warning counts files outside of tests, _code_agent and specs, from four on`` () =
    let beside = [ "_code_agent/s1/notes.md"; "specs/001-x/spec.md"; "tests/ATests.cs"; "src/a.spec.ts" ]
    Assert.Equal(None, Steps.selfStartWarning ([ "a.cs"; "b.cs"; "c.cs"; "c.cs" ] @ beside) [])
    let warning = (Steps.selfStartWarning ([ "a.cs"; "b.cs"; "c.cs"; "shop-api/src/latest.cs" ] @ beside) []).Value
    Assert.StartsWith("WARN ", warning)
    Assert.Contains("It changed 4 outside of tests, _code_agent/ and specs/: a.cs, b.cs, c.cs, shop-api/src/latest.cs.", warning)
    Assert.Contains("is not known: no git", (Steps.selfStartWarning [ "a.cs" ] [ "no git" ]).Value)

// ---- through `step next` and `step done` ---------------------------------------

let private sessionState (ws: string) (source: string) =
    write (at (Runs.sessionDir ws session) "state.json")
        ("""{"session":"s1","status":"in_progress","lane_status":"confirmed","flow":"full","lane_decision_source":"SOURCE","workflow":{"id":"wf","run_id":"r1","status":"paused"}}""".Replace("SOURCE", source))

let private selfStart (ws: string) =
    let path = Lanes.registryPath ws
    write path ((File.ReadAllText path).Replace("\"delivers_code\"", "\"self_start\":true,\"delivers_code\""))

let private engineAt (ws: string) (gate: string) =
    write (at ws ".specify/workflows/runs/r1/state.json")
        ("""{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"GATE","created_at":"2026-12-22T08:00:00Z","step_results":{"GATE":{"type":"gate","status":"paused"}}}""".Replace("GATE", gate))

let private gateOf (ws: string) : JsonObject =
    match Steps.nextWith false (nextOptions ws None) DateTime.UtcNow with
    | Ok r -> let card = Assert.Single r.Cards in card["gate"].AsObject()
    | Error e -> failwith $"step next was refused: {e.Message}"

let private messageOf (gate: JsonObject) = gate["message"].GetValue<string>()

let private gateStep = "  - id: implement\n    type: agent\n    role: implement\n  - id: review-impl\n    type: gate\n    message: \"Approve it.\"\n    options: [approve, reject]\n    verdict_input: impl_verdict\n"

[<Fact>]
let ``FR-014 step next refuses agent_self_start for a lane without self_start and hands out nothing`` () =
    workspaceWith Ignores table gateStep true (fun ws ->
        sessionState ws Steps.agentSelfStart
        match nextOf ws None false with
        | Ok keys -> failwith $"handed out {keys}"
        | Error e ->
            Assert.Contains("lane 'full' is not one an agent may confirm by itself", e)
            Assert.Contains("wait for the lane id they name", e)
        Assert.True((Runs.tryReadRun (Runs.sessionDir ws session) card1).IsNone)
        sessionState ws "human_override"
        dispatch ws)

/// The card of the gate after one card that changed two files of a listed repo and, in the workspace folder, `more` files and a test.
let private gateAfter (source: string) (more: int) (check: JsonObject -> unit) =
    workspaceWith Ignores table gateStep true (fun ws ->
        selfStart ws
        sessionState ws source
        setCards ws [ 1, [] ]
        dispatch ws
        write (at ws "shop-api/src/a.txt") "changed\n"
        write (at ws "shop-api/src/new.txt") "new\n"
        for i in 1..more do write (at ws $"src/more{i}.txt") "new\n"
        write (at ws "tests/a_test.py") "new\n"
        write (at ws "specs/001-x/spec.md") "# Spec\n"
        write (at ws ".specify/feature.json") """{"feature_directory":"specs/001-x"}"""
        accepted (doneWith ws card1 "")
        engineAt ws "review-impl"
        check (gateOf ws))

[<Fact>]
let ``FR-015 the gate of a lane the agent opened warns over four files, those of a listed repo too, and names the spec`` () =
    gateAfter Steps.agentSelfStart 2 (fun gate ->
        let message = messageOf gate
        Assert.StartsWith("Approve it.\n\nWARN the agent opened this lane by itself", message)
        Assert.Contains("It changed 4 outside of tests", message)
        for f in [ "shop-api/src/a.txt"; "shop-api/src/new.txt"; "src/more1.txt"; "src/more2.txt" ] do Assert.Contains(f, message)
        Assert.Equal("specs/001-x/spec.md", gate["show_file"].GetValue<string>()))

[<Fact>]
let ``FR-015 no warning for three files, nor for a lane that the human named`` () =
    gateAfter Steps.agentSelfStart 1 (fun gate -> Assert.Equal("Approve it.", messageOf gate))
    gateAfter "human_accepted_proposal" 5 (fun gate -> Assert.Equal("Approve it.", messageOf gate))

[<Fact>]
let ``FR-013 a run that began before keeps both gates of its own copy of the workflow`` () =
    workspaceWith Ignores table "" true (fun ws ->
        sessionState ws "human_accepted_proposal"
        let copy = at ws ".specify/workflows/runs/r1/workflow.yml"
        write copy TestHelpers.twoGateMicro
        match RunGuard.read ws session "r1" with
        | Ok(Some lock) -> Assert.Equal(Ok(), RunGuard.write ws { lock with Hash = (RunGuard.fileHash copy).Value; Gates = [ "review-spec"; "review-impl" ] })
        | other -> failwith $"no lock: {other}"
        engineAt ws "review-spec"
        Assert.Equal("Approve minimal spec before implement.", messageOf (gateOf ws))
        // the second gate is not handed out without the answer to the first
        engineAt ws "review-impl"
        match nextOf ws None false with
        | Ok keys -> failwith $"handed out {keys}"
        | Error e -> Assert.Contains("review-spec", e))
