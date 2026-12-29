module Agentic.Tool.Tests.GateTailsTests

// Spec 018 T012, T013, T015 and spec 017 T028: a reason for every answer against a recommendation, the gates that never
// got a verdict, and the owner's wanted changes in `review triage`. Fixtures are synthetic temp folders.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private now = DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc)
let private ok r = match r with Ok v -> v | Error e -> failwith e
let private catalog () = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "gate-tails-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), "{}")
    try f root finally deleteTree root

let private write (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private records (root: string) = GateRecords.readAll root |> fst

let private lane (name: string) =
    let l = (Lanes.discover (catalog ()) [] None).Lanes |> List.find (fun x -> x.Lane = name)
    Some(ok (Verify.parseYamlText (File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml")))))

let private assessment (root: string) (gate: string) (key: string) (minute: int) (notMet: bool) (wanted: (string * string * string) list) =
    let a = JsonObject()
    a["gate"] <- JsonValue.Create gate
    let row = JsonObject()
    row["id"] <- JsonValue.Create "AS-1"
    row["status"] <- JsonValue.Create(if notMet then "not met" else "met")
    row["evidence"] <- JsonValue.Create "src/a.fs:1"
    a["scenarios"] <- JsonArray([| row :> JsonNode |])
    let d = JsonObject()
    d["asked_but_absent"] <- JsonArray()
    d["present_but_not_asked"] <- JsonArray()
    a["drift"] <- d
    a["wanted_changes"] <-
        JsonArray(
            wanted
            |> List.map (fun (f, c, s) ->
                let w = JsonObject()
                w["file"] <- JsonValue.Create f
                w["claim"] <- JsonValue.Create c
                w["suggestion"] <- JsonValue.Create s
                w :> JsonNode)
            |> List.toArray
        )
    Owner.storeAssessment root "s1" gate key (Path.Combine(root, "specs", "x")) a (now.AddMinutes(float minute)) |> ignore

let private finding (id: string) (sev: string) : ReviewStore.Finding =
    { Id = id; File = "src/a.fs"; Line = 3; Severity = sev; Claim = "claim " + id; Evidence = "e"; Suggest = "s"; At = "2026-12-22T08:00:00Z"; PrevRejected = None }

let private round (root: string) (n: int) (fs: ReviewStore.Finding list) =
    let r: ReviewStore.Round =
        { ReviewId = "rev"; Round = n; Base = "b"; Head = "h"; Task = None; Feature = Some "x"; MinorCap = 3; Package = "p"
          Findings = fs; Triage = None; Threads = None; Verdict = None; BaseGiven = false; Repos = []; Marks = None }
    ReviewStore.writeRound root "s1" r

let private cmd (root: string) (session: string) (gate: string) = $"reins owner approve-reason {session} {gate} --reason TEXT"

// ---------------------------------------------------------------------------
// T012 + T013: an open blocker or major finding at the final gate
// ---------------------------------------------------------------------------

[<Fact>]
let ``T012 approve over an open major finding needs the human's reason, naming the exact command`` () =
    withTemp (fun root ->
        let wf = lane "short"
        round root 1 [ finding "F001" "major"; finding "F002" "minor" ]
        let refuse (answer: string) (recorded: string option) = Steps.ownerGateRefusal wf "review-final" recorded answer root "s1" "review-final"
        let msg = (refuse "approve" None).Value
        Assert.Contains("F001", msg)
        Assert.DoesNotContain("F002", msg)
        Assert.Contains(cmd root "s1" "final", msg)
        // reject, and an answer already recorded, are never asked
        Assert.Equal(None, refuse "reject" None)
        Assert.Equal(None, refuse "approve" (Some "approve"))
        // an empty reason is refused and nothing is written
        Assert.True((Owner.approveReason root "s1" "final" "  " now |> Result.isError))
        Assert.True((Owner.readReason root "s1" "final").IsNone)
        Owner.approveReason root "s1" "final" "F001 is a known limit of the export; tracked for the next release." now |> ok |> ignore
        Assert.Equal(None, refuse "approve" None)
        // a new round with another open finding is not covered by the old reason
        round root 2 [ finding "F001" "major"; finding "F003" "blocker" ]
        Assert.Contains("F003", (refuse "approve" None).Value))

[<Fact>]
let ``T012 a minor finding, a question and a finding the human rejected need no reason`` () =
    withTemp (fun root ->
        let wf = lane "short"
        round root 1 [ finding "F001" "minor"; finding "F002" "question" ]
        Assert.Equal(None, Steps.ownerGateRefusal wf "review-final" None "approve" root "s1" "review-final")
        Assert.True((Owner.approveReason root "s1" "final" "why" now |> Result.isError))
        round root 2 [ finding "F001" "major" ]
        let r = ReviewStore.latestRound root "s1" |> ok
        let t: ReviewStore.TriageRecord = { Decision = "reject"; Reason = Some "not a defect"; At = "t"; Task = None; OpenFix = false; MemoryEntry = None }
        ReviewStore.writeRound root "s1" (ReviewStore.setTriage r "F001" t)
        Assert.Equal(None, Steps.ownerGateRefusal wf "review-final" None "approve" root "s1" "review-final"))

[<Fact>]
let ``a finding of an earlier round that nobody triaged is named at the final gate, and asks for no reason`` () =
    withTemp (fun root ->
        let shown () = Owner.positionsText root "s1" "final" true
        round root 1 [ finding "F001" "blocker"; finding "F002" "major"; finding "F003" "minor" ]
        round root 2 []
        for part in [ "round 1"; "F001"; "F002"; "src/a.fs:3"; "claim F001"; "is not known"; "reins review triage s1" ] do Assert.Contains(part, shown ())
        Assert.DoesNotContain("F003", shown ())
        // whether it is fixed cannot be told
        Assert.Equal(None, Steps.ownerGateRefusal (lane "short") "review-final" None "approve" root "s1" "review-final")
        // one the human decided on, and one the reviewer names again
        let r = ReviewStore.readRound root "s1" 1 |> ok
        let t: ReviewStore.TriageRecord = { Decision = "reject"; Reason = Some "not a defect"; At = "t"; Task = None; OpenFix = false; MemoryEntry = None }
        ReviewStore.writeRound root "s1" (ReviewStore.setTriage r "F001" t)
        Assert.DoesNotContain("F001", shown ())
        round root 3 [ { finding "F009" "major" with Claim = "Claim  f002" } ]
        Assert.Equal("", shown ())
        // no other gate, and it stands beside an assessment too
        round root 3 []
        Assert.Equal("", Owner.positionsText root "s1" "plan" false)
        assessment root "final" "owner-final" 1 false []
        Assert.Contains("RECOMMENDATION", shown ())
        Assert.Contains("F002", shown ())
        let saw = GateCapture.recordVerdict root now "s1" "pipeline-short" "review-final" "review-final" "run-1" "approve" "human-attested" (Some("final", true)) false |> ok
        Assert.True saw.IsSome
        Assert.Contains("F002", String.Join(" ", (records root |> List.exactlyOne).Recommendations)))

[<Fact>]
let ``T012 a not met and an open finding together need one reason that covers both`` () =
    withTemp (fun root ->
        let wf = lane "short"
        assessment root "final" "owner-final" 1 true []
        round root 1 [ finding "F001" "blocker" ]
        let refuse () = Steps.ownerGateRefusal wf "review-final" None "approve" root "s1" "review-final"
        Assert.Contains("not met", (refuse ()).Value)
        Owner.approveReason root "s1" "final" "Both are accepted for this release." now |> ok |> ignore
        Assert.Equal(None, refuse ())
        let r = (Owner.readReason root "s1" "final").Value
        Assert.Equal(2, r.Covers.Length))

[<Fact>]
let ``T013 the answer against a recommendation writes one human decision entry with the reason, after the secret scan`` () =
    withTemp (fun root ->
        write root ".specify/feature.json" """{"feature_directory":"specs/x"}"""
        round root 1 [ finding "F001" "major" ]
        let msg = Owner.approveReason root "s1" "final" "The limit is documented in the spec." now |> ok
        Assert.Contains("decision entry", msg)
        let entries, _ = Memory.loadAll root
        let e = Assert.Single entries
        Assert.Equal("decision", Memory.field "type" e)
        Assert.Equal("human", Memory.field "origin" e)
        Assert.Equal("accepted", Memory.field "state" e)
        Assert.Equal("feature", Memory.field "scope" e)
        Assert.Contains("F001", e.Body)
        Assert.Contains("documented in the spec", e.Body)
        // a reason holding a secret is refused: no entry, no reason file, no record
        let before = (records root).Length
        let secret = "ghp_" + "x9Kq2LmZ7vB4nR8tY1wC5eH3jU6aD0fGsPoI"
        Assert.True((Owner.approveReason root "s1" "final" $"use key {secret} for the export" (now.AddMinutes 1.0) |> Result.isError))
        Assert.Equal(1, (fst (Memory.loadAll root)).Length)
        Assert.Equal(before, (records root).Length))

[<Fact>]
let ``T012 the approve-reason record names the findings and the answer against a recommendation`` () =
    withTemp (fun root ->
        round root 1 [ finding "F001" "major" ]
        Owner.approveReason root "s1" "final" "Known limit." now |> ok |> ignore
        let r = records root |> List.find (fun d -> d.Record = "approve_reason")
        Assert.Equal("review-final", r.Gate)
        Assert.Equal("approve_against_recommendation", r.Answer)
        Assert.Equal("Known limit.", r.Reason)
        Assert.Contains(r.Recommendations, fun x -> x.Contains "F001"))

// ---------------------------------------------------------------------------
// T012: prior work judged duplicate or conflicts
// ---------------------------------------------------------------------------

let private priorWorkFixture (root: string) =
    write root "specs/001-old/spec.md" "# Old\nSame export.\n"
    let shown: MemoryPrior.Shown list = [ { Source = "spec"; Path = "specs/001-old/spec.md"; Heading = "Old"; Date = "2026-01-01"; Status = "done" } ]
    let card = JsonObject()
    MemoryPrior.putOnCard card { Shown = shown; Candidates = [ "spec", 1 ]; Leads = []; LeadsNote = None } shown
    write root "_code_agent/s1/runs/specify/card.json" (card.ToJsonString())
    write root "_code_agent/s1/runs/specify/handoff.json" """{"outputs":{"prior_work":[{"path":"specs/001-old/spec.md","verdict":"duplicate","reason":"Same export."}],"prior_work_stop":true}}"""

[<Fact>]
let ``T012 approve over a duplicate prior-work verdict needs a reason; the refusal names the command`` () =
    withTemp (fun root ->
        priorWorkFixture root
        let wf = lane "full"
        let refuse (answer: string) = Steps.ownerGateRefusal wf "prior-work" None answer root "s1" "gate-3"
        let msg = (refuse "approve").Value
        Assert.Contains("specs/001-old/spec.md", msg)
        Assert.Contains(cmd root "s1" "prior-work", msg)
        Assert.Equal(None, refuse "reject")
        Owner.approveReason root "s1" "prior-work" "The old spec covers only the CSV export; this is the PDF one." now |> ok |> ignore
        Assert.Equal(None, refuse "approve")
        let r = records root |> List.find (fun d -> d.Record = "approve_reason")
        Assert.Equal("prior-work", r.Gate)
        Assert.Equal("prior_work", r.GateKind)
        let entries, _ = Memory.loadAll root
        Assert.Contains(entries, fun e -> Memory.field "type" e = "decision" && Memory.field "origin" e = "human" && e.Body.Contains "PDF one"))

[<Fact>]
let ``T012 prior work judged unrelated or extends needs no reason`` () =
    withTemp (fun root ->
        priorWorkFixture root
        write root "_code_agent/s1/runs/specify/handoff.json" """{"outputs":{"prior_work":[{"path":"specs/001-old/spec.md","verdict":"extends","reason":"Builds on it."}],"prior_work_stop":false}}"""
        Assert.Equal(None, Steps.ownerGateRefusal (lane "full") "prior-work" None "approve" root "s1" "gate-3")
        Assert.True((Owner.approveReason root "s1" "prior-work" "why" now |> Result.isError)))

[<Fact>]
let ``T012 the gate verdict record carries the prior-work reason`` () =
    withTemp (fun root ->
        priorWorkFixture root
        Owner.approveReason root "s1" "prior-work" "Different export." now |> ok |> ignore
        GateCapture.recordVerdict root now "s1" "pipeline-full" "prior-work" "gate-3" "run-1" "approve" "human-attested" None true |> ok |> ignore
        let v = records root |> List.find (fun d -> d.Record = "gate_verdict")
        Assert.Equal("Different export.", v.Reason)
        Assert.Equal("approve", v.Answer))

// ---------------------------------------------------------------------------
// T012: the owner approve-reason keeps working, and the guard covers both command names
// ---------------------------------------------------------------------------

[<Fact>]
let ``T012 owner approve-reason still takes a not met, and refuses a gate with nothing to approve over`` () =
    withTemp (fun root ->
        assessment root "tasks" "owner-tasks" 1 true []
        Owner.approveReason root "s1" "tasks" "AS-1 ships next." now |> ok |> ignore
        Assert.Equal(None, Owner.againstRefusal root "s1" "tasks" "review-tasks")
        Assert.True((Owner.approveReason root "s1" "nope" "x" now |> Result.isError))
        Assert.True((Owner.approveReason root "s1" "plan" "x" now |> Result.isError))
        use o = new StringWriter()
        use e = new StringWriter()
        Assert.Equal(1, Owner.runApproveReason o e now root [ "s1"; "final"; "--reason"; "x" ])
        Assert.Contains("owner approve-reason", e.ToString()))

[<Fact>]
let ``T012 the Bash guard blocks owner approve-reason under reins and agentic-tool, for every reason gate`` () =
    for exe in [ "reins"; "agentic-tool"; "./bin/reins"; "/usr/local/bin/agentic-tool"; "agentic-tool.exe" ] do
        for gate in Owner.reasonGateNames do
            Assert.True((Hooks.bashGuardHit [] $"{exe} owner approve-reason s1 {gate} --reason because").IsSome, $"{exe} {gate}")
    Assert.True((Hooks.bashGuardHit [] "agentic-tool owner check").IsNone)

// ---------------------------------------------------------------------------
// T015: gates that never reach step done
// ---------------------------------------------------------------------------

let private lockOf (root: string) (opens: RunGuard.OpenGate list) : RunGuard.RunLock =
    { ProjectRoot = RunGuard.canonicalRoot root; Session = "s1"; RunId = "r1"; WorkflowId = "pipeline-short"; Status = "locked"
      Reason = None; Hash = "h"; Gates = [ "review-spec"; "review-final" ]; Conditions = []
      Ledger = [ { Gate = "review-spec"; Verdict = "approve"; At = "t"; Source = "human-attested" } ]
      CreatedAt = "t"; Attest = RunGuard.attestHook; GateWords = []; OpenGates = opens; AllowlistOwner = None; OtherCode = None }

let private openGate (gate: string) : RunGuard.OpenGate = { Gate = gate; Options = [ "approve"; "reject" ]; IssuedAt = now.AddMinutes(-30.0).ToString("o"); Chat = None }

[<Fact>]
let ``T015 step close with a gate open records it as closed, never as approve or reject`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            write root "_code_agent/s1/state.json" """{"status":"active"}"""
            Assert.Equal(Ok(), RunGuard.write root (lockOf root [ openGate "review-final"; openGate "review-spec" ]))
            let text = Steps.closeSession root "s1" now
            Assert.Contains("1 open gate(s) recorded as abandoned", text)
            let r = Assert.Single(records root)
            Assert.Equal("gate_abandoned", r.Record)
            Assert.Equal("review-final", r.Gate)
            Assert.Equal("closed_unanswered", r.Answer)
            Assert.Equal("r1", r.EngineRun)
            Assert.Equal("not_applicable", r.Attestation)
            Assert.NotEqual("approve", r.Answer)
            Assert.NotEqual("reject", r.Answer)
            Assert.Contains("no verdict reached the gate ledger", String.Join(" ", r.Recommendations))
            // no verdict record exists, and the report counts it under its own answer
            Assert.DoesNotContain(records root, fun d -> d.Record = "gate_verdict")
            Assert.Contains("closed_unanswered 1", String.Join("\n", GateRecords.countLines (records root)))))

[<Fact>]
let ``T015 a chat word the hook saw but step done never took is kept as a note, not as the answer`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            write root "_code_agent/s1/state.json" """{"status":"active"}"""
            // spec 023 FR-013: a word counts only from the chat that shows the gate
            let l = lockOf root [ { openGate "review-final" with Chat = Some "c1" } ]
            Assert.Equal(Ok(), RunGuard.write root l)
            let a: RunGuard.Attestation = { RunId = "r1"; Gate = "review-final"; Verdict = "approve"; At = now.AddMinutes(-5.0).ToString("o"); PromptHash = "x"; Chat = Some "c1"; From = None }
            Assert.Equal(Ok(), RunGuard.appendAnswer root "s1" a)
            Steps.closeSession root "s1" now |> ignore
            let r = Assert.Single(records root)
            Assert.Equal("closed_answer_not_passed", r.Answer)
            Assert.Contains("'approve' was seen by the hook but never passed to step done", String.Join(" ", r.Recommendations))))

[<Fact>]
let ``T015 an engine abort with a gate open records it once, and a gate with a verdict is not recorded`` () =
    withTemp (fun root ->
        write root "_code_agent/s1/state.json" """{"status":"active"}"""
        let l = lockOf root [ openGate "review-final"; openGate "review-spec" ]
        let first = GateCapture.recordAbandoned root now "s1" l "engine_aborted"
        Assert.Equal(1, first.Length)
        Assert.Empty(GateCapture.recordAbandoned root now "s1" l "engine_aborted")
        let r = Assert.Single(records root)
        Assert.Equal("engine_aborted_unanswered", r.Answer)
        Assert.Equal("review-final", r.Gate))

// ---------------------------------------------------------------------------
// T028: the owner's wanted changes in review triage
// ---------------------------------------------------------------------------

let private triage (root: string) (tracker: (ReviewTriage.CreateTask option * string)) (args: string list) =
    let o = new StringWriter()
    let e = new StringWriter()
    let code = ReviewCli.runWithTracker (Some tracker) o e now root ("triage" :: args)
    code, o.ToString(), e.ToString()

let private wantedFixture (root: string) =
    write root ".specify/feature.json" """{"feature_directory":"specs/x"}"""
    assessment root "final" "owner-final" 1 false [ "specs/x/spec.md", "The export format is not stated.", "Add the format to FR-2."; "specs/x/tasks.md", "No task covers sign out.", "" ]

[<Fact>]
let ``T028 wanted changes are listed as owner requests, apart from the findings`` () =
    withTemp (fun root ->
        wantedFixture root
        round root 1 [ finding "F001" "major" ]
        let code, out, _ = triage root (None, "tracker none") [ "s1"; "list" ]
        Assert.Equal(0, code)
        Assert.Contains("F001", out)
        Assert.Contains("owner requests: 2", out)
        Assert.Contains("OR-final-1", out)
        Assert.Contains("OR-final-2", out)
        Assert.Contains("specs/x/spec.md", out)
        Assert.Contains("(suggested: Add the format to FR-2.)", out)
        // the requests are not findings of the round
        Assert.Single((ReviewStore.latestRound root "s1" |> ok).Findings) |> ignore)

[<Fact>]
let ``T028 accept creates a fix task through the tracker path and records the decision in the 018 store`` () =
    withTemp (fun root ->
        wantedFixture root
        let made = ResizeArray<string * string>()
        let creator: ReviewTriage.CreateTask = fun title notes -> made.Add((title, notes)); Ok "br-7"
        let code, out, _ = triage root (Some creator, "tracker br") [ "s1"; "OR-final-1"; "accept" ]
        Assert.Equal(0, code)
        Assert.Contains("fix task br-7 created for OR-final-1", out)
        let title, notes = Assert.Single made
        Assert.Contains("OR-final-1", title)
        Assert.Contains("Add the format to FR-2.", notes)
        let r = records root |> List.find (fun d -> d.Record = "owner_request")
        Assert.Equal("accept", r.Answer)
        Assert.Equal("review-final", r.Gate)
        Assert.Equal("final", r.GateKind)
        Assert.Contains(r.Recommendations, fun x -> x.Contains "specs/x/spec.md")
        // decided: a second decision is refused, and the list shows the task
        let c2, _, e2 = triage root (Some creator, "tracker br") [ "s1"; "OR-final-1"; "reject"; "--reason"; "changed my mind" ]
        Assert.Equal(1, c2)
        Assert.Contains("already triaged", e2)
        let _, list, _ = triage root (None, "tracker none") [ "s1"; "list" ]
        Assert.Contains("accepted, fix task br-7", list))

[<Fact>]
let ``T028 accept with no tracker leaves an open fix item, not an error`` () =
    withTemp (fun root ->
        wantedFixture root
        let code, out, _ = triage root (None, "tracker none") [ "s1"; "OR-final-2"; "accept" ]
        Assert.Equal(0, code)
        Assert.Contains("open fix item", out)
        let _, list, _ = triage root (None, "tracker none") [ "s1"; "list" ]
        Assert.Contains("accepted, open fix item", list))

[<Fact>]
let ``T028 reject needs a reason and becomes a decision entry and a record`` () =
    withTemp (fun root ->
        wantedFixture root
        let c0, _, e0 = triage root (None, "tracker none") [ "s1"; "OR-final-1"; "reject" ]
        Assert.Equal(1, c0)
        Assert.Contains("reason", e0)
        Assert.Empty(records root)
        let code, out, _ = triage root (None, "tracker none") [ "s1"; "OR-final-1"; "reject"; "--reason"; "The format is in the plan already." ]
        Assert.Equal(0, code)
        Assert.Contains("memory entry", out)
        let e = Assert.Single(fst (Memory.loadAll root))
        Assert.Equal("decision", Memory.field "type" e)
        Assert.Equal("human", Memory.field "origin" e)
        Assert.StartsWith("The format is in the plan already. (rejected at specs/x/spec.md:", e.Body)
        let r = records root |> List.find (fun d -> d.Record = "owner_request")
        Assert.Equal("reject", r.Answer)
        Assert.Equal("The format is in the plan already.", r.Reason))

[<Fact>]
let ``T028 discuss keeps a thread and leaves the request open; an unknown id is refused`` () =
    withTemp (fun root ->
        wantedFixture root
        let code, out, _ = triage root (None, "tracker none") [ "s1"; "OR-final-1"; "discuss"; "--message"; "Which format?"; "--author"; "andrii" ]
        Assert.Equal(0, code)
        Assert.Contains("1 message(s)", out)
        triage root (None, "tracker none") [ "s1"; "OR-final-1"; "discuss"; "--message"; "CSV." ] |> ignore
        let req = Owner.ownerRequests root "s1" |> List.find (fun r -> r.Id = "OR-final-1")
        let st = Owner.requestState root "s1" req
        Assert.Equal(2, st.Thread.Length)
        Assert.Equal("andrii", st.Thread.Head.Author)
        Assert.True(st.Triage.IsNone)
        Assert.Empty(records root)
        let c2, _, e2 = triage root (None, "tracker none") [ "s1"; "OR-final-9"; "accept" ]
        Assert.Equal(1, c2)
        Assert.Contains("no owner request OR-final-9", e2))

[<Fact>]
let ``T028 a decision belongs to the row it was made for: a different claim after a new assessment is open again`` () =
    withTemp (fun root ->
        wantedFixture root
        triage root (None, "tracker none") [ "s1"; "OR-final-1"; "accept" ] |> ignore
        assessment root "final" "owner-final-2" 10 false [ "specs/x/spec.md", "The export is slow.", "" ]
        let req = Owner.ownerRequests root "s1" |> List.exactlyOne
        Assert.True((Owner.requestState root "s1" req).Triage.IsNone))

[<Fact>]
let ``T028 the gate card points at review triage and review triage stays a human-only command`` () =
    withTemp (fun root ->
        wantedFixture root
        let card = Owner.positionsText root "s1" "final" false
        Assert.Contains("reins review triage s1 list", card)
    )
    for exe in [ "reins"; "agentic-tool" ] do
        Assert.True((Hooks.bashGuardHit [] $"{exe} review triage s1 OR-final-1 accept").IsSome)
