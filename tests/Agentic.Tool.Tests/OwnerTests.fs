module Agentic.Tool.Tests.OwnerTests

// Spec 017 increment E: the feature owner in the lanes (T023-T029). The engine is not run here: the pure rules and the
// files the tool reads and writes are tested; the end-to-end trace (T030) was run by hand on a fixture outside the repo.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private now = DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc)
let private catalog () = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()

let private specText =
    "# Spec\n\n### User Story 1 - First (Priority: P1)\n\n**Acceptance Scenarios**:\n\n1. **Given** a, **When** b, **Then** c.\n2. **Given** d, **When** e, **Then** f.\n\n## Requirements\n\n- **FR-001**: The tool MUST do x.\n"

let private dossierText =
    "# Dossier\n## Request\n- asked x\n## Goal and scope\n- x\n## Coverage\n- FR-001: does x\n- AS-1.1: a then c\n- AS-1.2: d then f\n"

/// A project with `specs/x` (spec, dossier, hashes recorded) and `.specify/feature.json`.
let private withFeature (dossier: string) (f: string -> string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "owner-" + Guid.NewGuid().ToString("N"))
    let dir = Path.Combine(root, "specs", "x")
    Directory.CreateDirectory dir |> ignore
    Directory.CreateDirectory(Path.Combine(root, ".specify")) |> ignore
    try
        File.WriteAllText(Path.Combine(root, ".specify", "feature.json"), """{"feature_directory": "specs/x"}""")
        File.WriteAllText(Path.Combine(dir, "spec.md"), specText)
        File.WriteAllText(Path.Combine(dir, "dossier.md"), dossier)
        use o = new StringWriter()
        use e = new StringWriter()
        Dossier.runWith o e root [ "--write-hashes" ] |> ignore
        f root dir
    finally
        Directory.Delete(root, true)

let private assessment (gate: string) (rows: (string * string * string) list) (final: string option) : JsonObject =
    let a = JsonObject()
    a["gate"] <- JsonValue.Create gate
    let arr = JsonArray()
    for (id, st, ev) in rows do
        let r = JsonObject()
        r["id"] <- JsonValue.Create id
        r["status"] <- JsonValue.Create st
        r["evidence"] <- JsonValue.Create ev
        arr.Add r
    a["scenarios"] <- arr
    let d = JsonObject()
    d["asked_but_absent"] <- JsonArray()
    d["present_but_not_asked"] <- JsonArray()
    a["drift"] <- d
    match final with
    | Some j -> a["verdict_read"] <- JsonNode.Parse j
    | None -> ()
    a

let private goodRows = [ "AS-1.1", "met", "src/a.fs:3"; "AS-1.2", "not met", "no test covers it" ]

let private handoff (a: JsonObject) : JsonObject option =
    let o = JsonObject()
    let outs = JsonObject()
    outs["assessment"] <- a.DeepClone()
    o["outputs"] <- outs
    Some o

let private ownerCard (gate: string) (final: bool) : JsonObject =
    let c = JsonObject()
    c["role"] <- JsonValue.Create "owner"
    c["owner_gate"] <- JsonValue.Create gate
    if final then c["review_verdict_file"] <- JsonValue.Create "_code_agent/s1/review/round-1/verdict.json"
    c

let private reasons root (card: JsonObject) (a: JsonObject) = Steps.ownerHandoffReasons root "s1" card (handoff a)

// ---------------------------------------------------------------------------
// T023: lane data
// ---------------------------------------------------------------------------

let private rules () =
    match OwnerLane.loadRules (catalog ()) with
    | Some(Ok r) -> r
    | _ -> failwith "core/feature-owner.yml missing or broken"

let private laneRoot (lane: string) =
    let l = (Lanes.discover (catalog ()) [] None).Lanes |> List.find (fun x -> x.Lane = lane)
    match Verify.parseYamlText (File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml"))) with
    | Ok r -> l, r
    | Error e -> failwith e

[<Fact>]
let ``T023 verify fails for short with feature_owner false and for micro with true`` () =
    let short, sroot = laneRoot "short"
    let micro, mroot = laneRoot "micro"
    Assert.True(short.FeatureOwner)
    Assert.False(micro.FeatureOwner)
    Assert.Empty(OwnerLane.laneProblems (rules ()) "short" true sroot)
    Assert.Empty(OwnerLane.laneProblems (rules ()) "micro" false mroot)
    Assert.Contains(OwnerLane.laneProblems (rules ()) "short" false sroot, fun p -> p.Contains "must declare feature_owner: true")
    Assert.Contains(OwnerLane.laneProblems (rules ()) "micro" true mroot, fun p -> p.Contains "must declare feature_owner: false")

[<Fact>]
let ``T023 the catalog lanes pass the verify finding and no lane id is written in the lane code`` () =
    let lanes = (Lanes.discover (catalog ()) [] None).Lanes
    Assert.Equal<string list>([ "fast"; "full"; "micro"; "short"; "spike" ], lanes |> List.map (fun l -> l.Lane) |> List.sort)
    let ownerLanes = lanes |> List.filter (fun l -> l.FeatureOwner) |> List.map (fun l -> l.Lane) |> List.sort
    Assert.Equal<string list>([ "fast"; "full"; "short" ], ownerLanes)
    let rec up (d: string) = if Directory.Exists(Path.Combine(d, "src", "Agentic.Tool")) then d else up (Path.GetDirectoryName d)
    let src = Path.Combine(up AppContext.BaseDirectory, "src", "Agentic.Tool")
    for f in [ "Lanes.fs"; "OwnerLane.fs"; "Owner.fs" ] do
        let text = File.ReadAllText(Path.Combine(src, f))
        for id in [ "short"; "fast"; "full"; "spike"; "micro" ] do
            Assert.DoesNotContain($"\"{id}\"", text)

[<Fact>]
let ``T025 short, fast and full have an owner step before each of the four gates; spike and micro have none`` () =
    for lane in [ "short"; "fast"; "full" ] do
        let _, root = laneRoot lane
        Assert.Empty(OwnerLane.laneProblems (rules ()) lane true root)
        let ids = Lanes.trySequence root "steps" |> Option.get |> Seq.choose (fun n -> match n with :? YamlDotNet.RepresentationModel.YamlMappingNode as m -> Lanes.tryScalar m "id" | _ -> None) |> Seq.toList
        for g in [ "spec"; "plan"; "tasks"; "final" ] do
            Assert.True(List.findIndex ((=) $"owner-{g}") ids < List.findIndex ((=) $"review-{g}") ids, $"{lane} {g}")
    for lane in [ "spike"; "micro" ] do
        let l, _ = laneRoot lane
        Assert.DoesNotContain("role: owner", File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml")))

[<Fact>]
let ``T025 an owner step missing before a gate, or nested in an if, is a lane problem`` () =
    let yaml (body: string) = match Verify.parseYamlText ("steps:\n" + body) with Ok r -> r | Error e -> failwith e
    let gates = "  - { id: review-spec, type: gate }\n  - { id: review-plan, type: gate }\n  - { id: review-tasks, type: gate }\n  - { id: review-final, type: gate }\n"
    let ps = OwnerLane.laneProblems (rules ()) "x" true (yaml gates)
    Assert.Equal(4, ps.Length)
    let nested = "  - { id: i, type: if, then: [ { id: owner-spec, type: agent, role: owner, owner_gate: spec } ] }\n"
    Assert.Contains(OwnerLane.laneProblems (rules ()) "x" true (yaml (nested + gates)), fun p -> p.Contains "inside an if")

// ---------------------------------------------------------------------------
// T024: assignment, owner card
// ---------------------------------------------------------------------------

[<Fact>]
let ``T024 the owner is assigned once, with an event, for a lane with feature_owner`` () =
    withFeature dossierText (fun root _ ->
        Directory.CreateDirectory(Path.Combine(root, ".agents")) |> ignore
        let lane (id: string) (owner: bool) =
            $"""{{"lane":"{id}","workflow":"pipeline-{id}","layer":"core","path":"p","cost_rank":1,"order":1,"delivers_code":true,"feature_owner":{(if owner then "true" else "false")},"when":"w","risks_if_wrong":"r"}}"""
        File.WriteAllText(Path.Combine(root, ".agents", "registry.json"), $"""{{"lanes":[{lane "a" true},{lane "b" false}]}}""")
        Steps.assignOwner root "s1" (Some "b") None now
        Assert.False(File.Exists(Owner.assignmentPath root "s1"))
        Steps.assignOwner root "s1" (Some "a") None now
        Assert.True(File.Exists(Owner.assignmentPath root "s1"))
        Assert.Equal(Some "feature-owner", Owner.assignedAgent root "s1")
        Steps.assignOwner root "s1" (Some "a") None now
        let events = File.ReadAllLines(Runs.eventsPath (Runs.sessionDir root "s1")) |> Array.filter (fun l -> l.Contains "owner_assigned")
        Assert.Single events |> ignore)

[<Fact>]
let ``T024 an owner card carries the dossier path, the only declared file, and the gate`` () =
    withFeature dossierText (fun root _ ->
        let short, wf = laneRoot "short"
        ignore short
        let card = JsonObject()
        Assert.True((Steps.ownerCardFields root "s1" (Some wf) "owner-tasks" card).IsOk)
        Assert.Equal(Some "specs/x/dossier.md", Some(card["dossier"].GetValue<string>()))
        Assert.Equal<string list>([ "specs/x/dossier.md" ], [ for n in card["declared_files"].AsArray() -> n.GetValue<string>() ])
        Assert.Equal("tasks", card["owner_gate"].GetValue<string>())
        Assert.Null(card["review_verdict_file"])
        let brief = Steps.renderBrief card 1 "claude" None None []
        Assert.Contains("Dossier: specs/x/dossier.md", brief)
        Assert.Contains("Start from it, not from chat history", brief))

[<Fact>]
let ``T029 the final-gate owner card lists the verdict file path`` () =
    withFeature dossierText (fun root _ ->
        let _, wf = laneRoot "short"
        let card = JsonObject()
        Steps.ownerCardFields root "s1" (Some wf) "owner-final" card |> ignore
        Assert.Equal("_code_agent/s1/review/round-1/verdict.json", card["review_verdict_file"].GetValue<string>())
        Assert.Contains("Review verdict to read: _code_agent/s1/review/round-1/verdict.json", Steps.renderBrief card 1 "claude" None None []))

[<Fact>]
let ``T024 an owner card is refused when the feature directory is unknown`` () =
    let root = Path.Combine(Path.GetTempPath(), "owner-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try
        let _, wf = laneRoot "short"
        match Steps.ownerCardFields root "s1" (Some wf) "owner-spec" (JsonObject()) with
        | Error m -> Assert.Contains("feature directory", m)
        | Ok() -> Assert.Fail "expected a refusal"
    finally
        Directory.Delete(root, true)

// ---------------------------------------------------------------------------
// T026: refusals of an owner handoff
// ---------------------------------------------------------------------------

[<Fact>]
let ``T026 a valid assessment with a dossier the check accepts has zero reasons`` () =
    withFeature dossierText (fun root _ -> Assert.Empty(reasons root (ownerCard "tasks" false) (assessment "tasks" goodRows None)))

[<Fact>]
let ``T026 refused when owner check fails and the missing id is named`` () =
    withFeature (dossierText.Replace("- FR-001: does x\n", "")) (fun root _ ->
        let rs = reasons root (ownerCard "tasks" false) (assessment "tasks" goodRows None)
        Assert.Contains(rs, fun r -> r.StartsWith "owner_check_refused" && r.Contains "FR-001"))

[<Fact>]
let ``T026 refused when the dossier is stale`` () =
    withFeature dossierText (fun root dir ->
        File.AppendAllText(Path.Combine(dir, "spec.md"), "- **FR-002**: new.\n")
        let rs = reasons root (ownerCard "tasks" false) (assessment "tasks" goodRows None)
        Assert.Contains(rs, fun r -> r.StartsWith "dossier_stale" && r.Contains "spec.md"))

[<Fact>]
let ``T026 refused while an unknown is open and not accepted; the human verb lifts it`` () =
    let d = dossierText.Replace("- AS-1.2: d then f", "- AS-1.2: unknown: what is e?")
    withFeature d (fun root dir ->
        let card = ownerCard "tasks" false
        let a = assessment "tasks" goodRows None
        Assert.Contains(reasons root card a, fun r -> r.StartsWith "open_unknown" && r.Contains "AS-1.2")
        // T027: no reason, and an id that is not an unknown, are refused
        Assert.True((Owner.acceptUnknown root "s1" dir "AS-1.2" " " now).IsError)
        Assert.True((Owner.acceptUnknown root "s1" dir "FR-001" "why" now).IsError)
        Assert.True((Owner.acceptUnknown root "s1" dir "AS-1.2" "out of scope for this release" now).IsOk)
        Assert.Equal("out of scope for this release", (Owner.readAccepted root "s1").Head.Reason)
        Assert.Empty(reasons root card a))

[<Fact>]
let ``T026 the assessment schema: one test per refusal`` () =
    withFeature dossierText (fun root _ ->
        let card = ownerCard "tasks" false
        let has (needle: string) (rs: string list) = Assert.Contains(rs, fun r -> r.StartsWith "owner_assessment" && r.Contains needle)
        has "no row for acceptance scenario(s) AS-1.2" (reasons root card (assessment "tasks" [ "AS-1.1", "met", "x" ] None))
        has "status 'done'" (reasons root card (assessment "tasks" [ "AS-1.1", "done", "x"; "AS-1.2", "met", "y" ] None))
        has "evidence is empty" (reasons root card (assessment "tasks" [ "AS-1.1", "met", " "; "AS-1.2", "met", "y" ] None))
        has "not acceptance scenarios" (reasons root card (assessment "tasks" (goodRows @ [ "AS-9.9", "met", "z" ]) None))
        has "gate must be 'tasks'" (reasons root card (assessment "plan" goodRows None))
        let noDrift = assessment "tasks" goodRows None
        noDrift.Remove "drift" |> ignore
        has "drift must be" (reasons root card noDrift)
        has "outputs.assessment is missing" (Steps.ownerHandoffReasons root "s1" card (Some(JsonObject()))))

[<Fact>]
let ``T029 the final-gate assessment records the verdict it read, and the tool compares it with the file`` () =
    withFeature dossierText (fun root _ ->
        let card = ownerCard "final" true
        let none = assessment "final" goodRows (Some """{"round":0,"verdict":"none"}""")
        Assert.Empty(reasons root card none)
        Assert.Contains(reasons root card (assessment "final" goodRows None), fun r -> r.Contains "verdict_read is required")
        // a verdict file exists: the assessment must name its round and verdict
        let ok r = match r with Ok v -> v | Error e -> failwith e
        Directory.CreateDirectory(ReviewStore.roundDir root "s1" 1) |> ignore
        File.WriteAllText(ReviewStore.roundPath root "s1" 1, """{"review_id":"r","round":1,"base":"b","head":"h","task":"","minor_cap":3,"package":"p","findings":[]}""")
        let v: ReviewStore.VerdictRecord = { Verdict = "approved"; Source = "cli"; ReviewId = "r"; Round = 1; ArvReview = None; ArvRound = None; Head = "h"; At = "t" }
        ReviewStore.writeVerdict root "s1" v |> ok
        Assert.Equal(Some(1, "approved"), Owner.verdictState root "s1")
        Assert.Contains(reasons root card none, fun r -> r.Contains "no verdict file yet" || r.Contains "verdict_read")
        Assert.Empty(reasons root card (assessment "final" goodRows (Some """{"round":1,"verdict":"approved"}""")))
        Assert.Contains(reasons root card (assessment "final" goodRows (Some """{"round":1,"verdict":"changes_requested"}""")), fun r -> r.Contains "holds round 1 approved")
        Assert.Equal("_code_agent/s1/review/round-1/verdict.json", Owner.verdictFileFor root "s1"))

[<Fact>]
let ``T026 an accepted assessment is stored per gate with the run records, next to the verdict file`` () =
    withFeature dossierText (fun root dir ->
        let a = assessment "tasks" goodRows None
        let path = Owner.storeAssessment root "s1" "tasks" "owner-tasks" dir a now
        Assert.Equal("_code_agent/s1/review/owner/tasks/owner-tasks.json", path)
        let stored = JsonNode.Parse(File.ReadAllText(Path.Combine(root, path))).AsObject()
        let run = stored["run"].GetValue<string>()
        Assert.Equal("owner-tasks", run)
        let asm = stored["assessment"].AsObject()
        let rows = asm["scenarios"].AsArray()
        let row1 = rows[1].AsObject()
        let status = row1["status"].GetValue<string>()
        Assert.Equal("not met", status)
        let src = stored["sources"].AsObject()
        Assert.NotNull(src["spec.md"]))

// ---------------------------------------------------------------------------
// T027, T028
// ---------------------------------------------------------------------------

[<Fact>]
let ``T027 owner accept-unknown is a human-only command: the Bash guard blocks it for an agent run`` () =
    Assert.True((Hooks.bashGuardHit [] "reins owner accept-unknown s1 AS-1.1 --reason because").IsSome)
    Assert.True((Hooks.bashGuardHit [] "reins owner check").IsNone)

[<Fact>]
let ``T027 the owner-dossier module is bound to the owner role and says recall first`` () =
    let text = File.ReadAllText(Path.Combine(catalog (), "core", "skills", "owner-dossier", "SKILL.md"))
    Assert.Contains("applies_to: [owner]", text)
    let recall = text.IndexOf "reins recall"
    let ask = text.IndexOf "ask the human"
    Assert.True(recall > 0 && recall < ask)

[<Fact>]
let ``T027 the CLI verb refuses an unknown that is not open and exits 1`` () =
    let d = dossierText.Replace("- AS-1.2: d then f", "- AS-1.2: unknown: what is e?")
    withFeature d (fun root _ ->
        use o = new StringWriter()
        use e = new StringWriter()
        Assert.Equal(1, Owner.runAccept o e root [ "s1"; "FR-001"; "--reason"; "x" ])
        Assert.Equal(1, Owner.runAccept o e root [ "s1"; "AS-1.2"; "--reason"; " " ])
        Assert.Equal(0, Owner.runAccept o e root [ "s1"; "AS-1.2"; "--reason"; "ok" ])
        Assert.Equal(2, Owner.runAccept o e root [ "s1" ]))

[<Fact>]
let ``T028 a diff to anything but dossier.md is outside the owner's declared set and names the file`` () =
    withFeature dossierText (fun root _ ->
        let card = JsonObject()
        let _, wf = laneRoot "short"
        Steps.ownerCardFields root "s1" (Some wf) "owner-spec" card |> ignore
        let declared = [ for n in card["declared_files"].AsArray() -> n.GetValue<string>() ]
        let check, outside = HandoffRules.outOfSetFiles declared [ "specs/x/dossier.md"; "specs/x/spec.md" ]
        Assert.Equal<string list>([ "specs/x/spec.md" ], outside)
        ignore check)

[<Fact>]
let ``T026 the kernel line cap holds for the coordinator`` () =
    let lines = File.ReadAllText(Path.Combine(catalog (), "core", "agents", "coordinator.md")).Split('\n').Length - 1
    Assert.True(lines <= 190, $"coordinator.md has {lines} lines")

[<Fact>]
let ``T014 review triage is a human-only command: the Bash guard blocks it for an agent run`` () =
    Assert.True((Hooks.bashGuardHit [] "reins review triage F-1 reject --reason because").IsSome)
    // the list decides nothing
    for free in [ "reins review triage s1 list"; "reins review triage s1 list | head"; "reins review triage s1 list; ls" ] do
        Assert.True((Hooks.bashGuardHit [] free).IsNone, free)
    for closed in [ "reins review triage s1 list; reins review triage s1 F-1 accept"; "reins review triage s1 list\nreins review triage s1 OR-final-1 accept"; "reins review triage s1 list accept"; "reins review triage list F-1 accept" ] do
        Assert.True((Hooks.bashGuardHit [] closed).IsSome, closed)
    Assert.True((Hooks.bashGuardHit [] "reins review findings list s1").IsNone)

[<Fact>]
let ``T028 a change the owner wants is a wanted_changes finding: validated, stored and shown for the human`` () =
    withFeature dossierText (fun root dir ->
        let card = ownerCard "tasks" false
        let withWanted (items: JsonNode list) =
            let a = assessment "tasks" goodRows None
            a["wanted_changes"] <- JsonArray(items |> List.toArray)
            a
        let item (file: string) (claim: string) =
            let o = JsonObject()
            o["file"] <- JsonValue.Create file
            o["claim"] <- JsonValue.Create claim
            o["suggestion"] <- JsonValue.Create "state the expiry"
            o :> JsonNode
        Assert.Empty(reasons root card (withWanted [ item "specs/x/spec.md" "AS-1.2 has no expiry rule" ]))
        Assert.Contains(reasons root card (withWanted [ item "specs/x/spec.md" "  " ]), fun r -> r.Contains "needs claim")
        Assert.Contains(reasons root card (withWanted [ item "" "c" ]), fun r -> r.Contains "needs file")
        Assert.Contains(reasons root card (withWanted [ JsonValue.Create "x" ]), fun r -> r.Contains "wanted_changes must be")
        Owner.storeAssessment root "s1" "tasks" "owner-tasks" dir (withWanted [ item "specs/x/spec.md" "AS-1.2 has no expiry rule" ]) now |> ignore
        let stored = (Owner.latestAssessment root "s1" "tasks").Value
        Assert.Equal<string list>([ "specs/x/spec.md: AS-1.2 has no expiry rule (suggested: state the expiry)" ], stored.Wanted)
        Assert.Contains("changes the owner wants", Owner.positionsText root "s1" "tasks" false))
