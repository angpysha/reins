module Agentic.Tool.Tests.IndependenceTests

// Spec 017 increment F: independence (T031, T034), the human's reason to approve over a `not met` (T032) and the
// disagreement card (T033), with the Q-R12 storage (one file per accepted owner run).

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private now = DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc)
let private ok r = match r with Ok v -> v | Error e -> failwith e
let private catalog () = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "indep-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), "{}")
    try f root finally Agentic.Tool.Tests.TestHelpers.deleteTree root

let private newRun (key: string) (role: string) : Runs.NewRun =
    { Key = key; Session = "s1"; EngineRunId = None; StepId = key; TaskId = None; Role = role; Agent = "a"; AgentLayer = "core"
      Isolation = "native-subagent"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }

let private sdir (root: string) = Runs.sessionDir root "s1"

/// A run record: opened at `minute`, dispatched, and closed `done` with `artifacts` unless `live`.
let private addRun (root: string) (minute: int) (key: string) (role: string) (artifacts: string list) (live: bool) =
    let s = sdir root
    Directory.CreateDirectory s |> ignore
    let t = now.AddMinutes(float minute)
    Runs.openRun s t (newRun key role) |> ok |> ignore
    Runs.dispatchRun s t key |> ok |> ignore
    if not live then Runs.closeRun s t key "done" artifacts [] None |> ok |> ignore

let private handoffWith (artifacts: string list) (withAssessment: bool) : JsonObject =
    let o = JsonObject()
    o["artifacts"] <- JsonArray(artifacts |> List.map (fun a -> JsonValue.Create a :> JsonNode) |> List.toArray)
    if withAssessment then
        let outs = JsonObject()
        outs["assessment"] <- JsonObject()
        o["outputs"] <- outs
    o

let private cardOf (role: string) (gate: string option) : JsonObject =
    let c = JsonObject()
    c["role"] <- JsonValue.Create role
    match gate with Some g -> c["owner_gate"] <- JsonValue.Create g | None -> ()
    c

// ---------------------------------------------------------------------------
// T031 provenance and the refusals
// ---------------------------------------------------------------------------

[<Fact>]
let ``T031 provenance comes from the artifacts of closed runs, by file name and role`` () =
    withTemp (fun root ->
        addRun root 1 "spec-run" "requirements" [ "specs/x/spec.md" ] false
        addRun root 2 "plan-run" "planning" [ "specs/x/plan.md"; "specs/x/tasks.md" ] false
        addRun root 3 "impl-run" "implement" [ "src/a.fs"; "specs/x/dossier.md" ] false
        addRun root 4 "owner-run" "owner" [ "specs/x/dossier.md" ] false
        addRun root 5 "impl-live" "implement" [] true
        let ps = Independence.producers (sdir root) None
        let kinds (k: string) = ps |> List.find (fun p -> p.Run = k) |> fun p -> p.Kinds
        Assert.Equal<Independence.Kind list>([ Independence.Spec ], kinds "spec-run")
        Assert.Equal<Independence.Kind list>([ Independence.Plan; Independence.Tasks ], kinds "plan-run")
        Assert.Equal<Independence.Kind list>([ Independence.Code ], kinds "impl-run")
        // the owner's dossier is nobody's artifact; an unfinished run has produced nothing on record
        Assert.DoesNotContain(ps, fun p -> p.Run = "owner-run" || p.Run = "impl-live"))

[<Fact>]
let ``T031 a planning run that writes an owner assessment is refused, naming the run`` () =
    withTemp (fun root ->
        addRun root 1 "plan-run" "planning" [ "specs/x/plan.md" ] false
        let r = Steps.independenceReasons (sdir root) (cardOf "planning" None) "plan-run" (Some(handoffWith [ "specs/x/plan.md" ] true))
        Assert.Contains(r, fun m -> m.Contains "'plan-run'" && m.Contains "wrote an owner assessment")
        // an owner run that lists the plan among its artifacts is refused as its producer
        let o = Steps.independenceReasons (sdir root) (cardOf "owner" (Some "plan")) "owner-plan" (Some(handoffWith [ "specs/x/plan.md" ] true))
        Assert.Contains(o, fun m -> m.Contains "'owner-plan'" && m.Contains "produced (or is producing) the plan"))

[<Fact>]
let ``T031 an owner run that produced nothing is accepted, and a human-written artifact has no producing run (Q-R7)`` () =
    withTemp (fun root ->
        // spec.md and tasks.md were written by the human: no run lists them
        addRun root 1 "impl-run" "implement" [ "src/a.fs" ] false
        let o = Steps.independenceReasons (sdir root) (cardOf "owner" (Some "tasks")) "owner-tasks" (Some(handoffWith [ "specs/x/dossier.md" ] true))
        Assert.Empty o
        // the same run may assess the spec although the code exists: the spec gate assesses the spec only
        Assert.Empty(Independence.assessmentRefusals (sdir root) "spec" "impl-run" "implement" [])
        Assert.Empty(Independence.producers (sdir root) None |> List.filter (fun p -> List.contains Independence.Spec p.Kinds)))

[<Fact>]
let ``T031 the implement run writing a verdict is refused naming the run; a review run may`` () =
    withTemp (fun root ->
        addRun root 1 "impl-run" "implement" [ "src/a.fs" ] false
        addRun root 2 "impl-fix" "implement" [] true // an implement run in progress is producing code
        let refused = Independence.verdictRefusals (sdir root)
        Assert.Contains(refused, fun m -> m.Contains "'impl-fix'" && m.Contains "role implement")
        // a review run in progress produced nothing: no refusal
        Runs.closeRun (sdir root) now "impl-fix" "done" [] [] None |> ok |> ignore
        addRun root 3 "review-run" "review" [] true
        Assert.Empty(Independence.verdictRefusals (sdir root)))

[<Fact>]
let ``T031 review verdict through the CLI is refused while an implement run is in progress`` () =
    withTemp (fun root ->
        Directory.CreateDirectory(ReviewStore.roundDir root "s1" 1) |> ignore
        File.WriteAllText(ReviewStore.roundPath root "s1" 1, """{"review_id":"r","round":1,"base":"b","head":"h","task":"","minor_cap":3,"package":"p","findings":[]}""")
        addRun root 1 "impl-fix" "implement" [] true
        use o = new StringWriter()
        use e = new StringWriter()
        let code = ReviewCli.runWith o e now root [ "verdict"; "s1"; "approved"; "--target"; root ]
        Assert.Equal(1, code)
        Assert.Contains("'impl-fix'", e.ToString())
        Assert.False(File.Exists(ReviewStore.verdictPath root "s1" 1))
        // the implement run ended: the human's verdict is written
        Runs.closeRun (sdir root) now "impl-fix" "done" [ "src/a.fs" ] [] None |> ok |> ignore
        use o2 = new StringWriter()
        use e2 = new StringWriter()
        Assert.Equal(0, ReviewCli.runWith o2 e2 now root [ "verdict"; "s1"; "approved"; "--target"; root ])
        Assert.True(File.Exists(ReviewStore.verdictPath root "s1" 1)))

// ---------------------------------------------------------------------------
// T034 SC-006 over every combination
// ---------------------------------------------------------------------------

[<Fact>]
let ``T034 SC-006 no assessment or verdict is written by the run that produced the assessed artifact, over every combination`` () =
    let writers = [ "implement"; "review"; "owner" ]
    // each subset of the three runs also produced the documents (spec, plan, tasks); the implement run always produced the code
    let subsets = [ for mask in 0..7 -> writers |> List.indexed |> List.filter (fun (i, _) -> mask &&& (1 <<< i) <> 0) |> List.map snd ]
    let mutable checkedCount = 0
    for docs in subsets do
        withTemp (fun root ->
            let artifactsOf (role: string) =
                [ if role = "implement" then yield "src/a.fs"
                  if List.contains role docs then yield! [ "specs/x/spec.md"; "specs/x/plan.md"; "specs/x/tasks.md" ] ]
            writers |> List.iteri (fun i role -> addRun root (i + 1) $"{role}-run" role (artifactsOf role) false)
            let ps = Independence.producers (sdir root) None
            for w in writers do
                let key = $"{w}-run"
                for gate in [ "spec"; "plan"; "tasks"; "final" ] do
                    let produced = (List.contains w docs) || (w = "implement" && gate = "final")
                    let refused = (Independence.assessmentRefusals (sdir root) gate key w (artifactsOf w)) |> List.isEmpty |> not
                    Assert.Equal(produced, refused)
                    checkedCount <- checkedCount + 1
                let producedAny = List.contains w docs || w = "implement"
                let verdictRefused = Independence.refusals "verdict" ps [ key ] Independence.verdictAssesses |> List.isEmpty |> not
                Assert.Equal(producedAny, verdictRefused)
                checkedCount <- checkedCount + 1)
    Assert.Equal(8 * 3 * 5, checkedCount)

// ---------------------------------------------------------------------------
// Q-R12: one file per accepted run
// ---------------------------------------------------------------------------

let private rows (statuses: (string * string) list) =
    let a = JsonObject()
    a["gate"] <- JsonValue.Create "tasks"
    a["scenarios"] <- JsonArray(statuses |> List.map (fun (id, st) -> (let r = JsonObject() in r["id"] <- JsonValue.Create id; r["status"] <- JsonValue.Create st; r["evidence"] <- JsonValue.Create "src/a.fs:1"; r :> JsonNode)) |> List.toArray)
    let d = JsonObject()
    d["asked_but_absent"] <- JsonArray([| JsonValue.Create "sign out" :> JsonNode |])
    d["present_but_not_asked"] <- JsonArray()
    a["drift"] <- d
    a :> JsonNode

let private store (root: string) (gate: string) (key: string) (minute: int) (statuses: (string * string) list) =
    Owner.storeAssessment root "s1" gate key (Path.Combine(root, "specs", "x")) (rows statuses) (now.AddMinutes(float minute))

[<Fact>]
let ``Q-R12 each accepted owner run keeps its own file and the reader takes the latest by acceptance time`` () =
    withTemp (fun root ->
        let p1 = store root "tasks" "owner-tasks" 1 [ "AS-1.1", "not met" ]
        let p2 = store root "tasks" "owner-tasks-2" 5 [ "AS-1.1", "met" ]
        Assert.Equal("_code_agent/s1/review/owner/tasks/owner-tasks.json", p1)
        Assert.Equal("_code_agent/s1/review/owner/tasks/owner-tasks-2.json", p2)
        // the same run key again does not overwrite the first file
        let p3 = store root "tasks" "owner-tasks" 9 [ "AS-1.1", "not met" ]
        Assert.Equal("_code_agent/s1/review/owner/tasks/owner-tasks-3.json", p3)
        Assert.Equal(3, Directory.GetFiles(Owner.assessmentDir root "s1" "tasks").Length)
        let all = Owner.assessmentsOf root "s1" "tasks"
        Assert.Equal<string list>([ "owner-tasks"; "owner-tasks-2"; "owner-tasks" ], all |> List.map (fun a -> a.Run))
        let latest = (Owner.latestAssessment root "s1" "tasks").Value
        Assert.Equal(p3, latest.File)
        Assert.Equal<string list>([ "AS-1.1" ], latest.NotMet)
        // another gate is separate
        Assert.True((Owner.latestAssessment root "s1" "plan").IsNone))

// ---------------------------------------------------------------------------
// T032 the human's reason
// ---------------------------------------------------------------------------

let private reasonRefusal (root: string) (gate: string) (_answer: string) (_recorded: string option) =
    Owner.reasonRefusal gate (Owner.latestAssessment root "s1" gate) (Owner.readReason root "s1" gate) "s1" $"review-{gate}"

[<Fact>]
let ``T032 approve over a not met needs the human's reason, which becomes a decision entry; a newer assessment needs a new one`` () =
    withTemp (fun root ->
        store root "tasks" "owner-tasks" 1 [ "AS-1.1", "met"; "AS-1.2", "not met" ] |> ignore
        Assert.Contains("approve needs the human's reason", (reasonRefusal root "tasks" "approve" None).Value)
        Assert.Contains("owner approve-reason s1 tasks --reason", (reasonRefusal root "tasks" "approve" None).Value)
        // no reason, a bad gate and a gate without a not met are refused by the verb, nothing written
        Assert.True((Owner.approveReason root "s1" "tasks" "  " now |> Result.isError))
        Assert.True((Owner.approveReason root "s1" "nope" "why" now |> Result.isError))
        Assert.True((Owner.approveReason root "s1" "plan" "why" now |> Result.isError))
        Assert.True((Owner.readReason root "s1" "tasks").IsNone)
        let msg = Owner.approveReason root "s1" "tasks" "AS-1.2 ships in the next release." now |> ok
        Assert.Contains("decision entry", msg)
        Assert.Equal(None, reasonRefusal root "tasks" "approve" None)
        // the decision entry exists, written by the human
        let entries, _ = Memory.loadAll root
        let d = entries |> List.find (fun e -> Memory.field "type" e = "decision" && (Memory.id e).StartsWith "owner-approve-tasks")
        Assert.Equal("human", Memory.field "origin" d)
        Assert.Contains("AS-1.2", d.Body)
        Assert.Contains("next release", d.Body)
        // a later assessment (new run) makes the reason stale
        store root "tasks" "owner-tasks-2" 10 [ "AS-1.1", "met"; "AS-1.2", "not met" ] |> ignore
        Assert.Contains("not for the latest assessment", (reasonRefusal root "tasks" "approve" None).Value)
        // a clean assessment needs no reason
        store root "tasks" "owner-tasks-3" 20 [ "AS-1.1", "met"; "AS-1.2", "met" ] |> ignore
        Assert.Equal(None, reasonRefusal root "tasks" "approve" None))

[<Fact>]
let ``T032 the gate refusal covers approve only, only at an owner gate, and not an answer already recorded`` () =
    withTemp (fun root ->
        let l = (Lanes.discover (catalog ()) [] None).Lanes |> List.find (fun x -> x.Lane = "short")
        let wfo = Some(ok (Verify.parseYamlText (File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml")))))
        store root "tasks" "owner-tasks" 1 [ "AS-1.1", "not met" ] |> ignore
        let refuse (gate: string) (answer: string) (recorded: string option) = Steps.ownerGateRefusal wfo gate recorded answer root "s1" gate
        Assert.Contains("needs the human's reason", (refuse "review-tasks" "approve" None).Value)
        Assert.Equal(None, refuse "review-tasks" "reject" None)
        Assert.Equal(None, refuse "review-tasks" "approve" (Some "approve"))
        // a gate that follows no owner step is not asked
        Assert.Equal(None, refuse "prior-work" "approve" None)
        // the final gate also reads the verdict file
        Assert.Equal(Some("final", true), Steps.ownerGateOfGateStep wfo "review-final")
        Assert.Equal(Some("tasks", false), Steps.ownerGateOfGateStep wfo "review-tasks"))

[<Fact>]
let ``T032 owner approve-reason is a human-only command for the Bash guard`` () =
    Assert.True((Hooks.bashGuardHit [] "agentic-tool owner approve-reason s1 tasks --reason because").IsSome)
    Assert.True((Hooks.bashGuardHit [] "agentic-tool owner check").IsNone)

[<Fact>]
let ``T032 the CLI verb exits 1 when there is no assessment and 0 when it records the reason`` () =
    withTemp (fun root ->
        use o = new StringWriter()
        use e = new StringWriter()
        Assert.Equal(1, Owner.runApproveReason o e now root [ "s1"; "tasks"; "--reason"; "x" ])
        store root "tasks" "owner-tasks" 1 [ "AS-1.1", "not met" ] |> ignore
        Assert.Equal(2, Owner.runApproveReason o e now root [ "s1" ])
        Assert.Equal(1, Owner.runApproveReason o e now root [ "s1"; "tasks" ])
        Assert.Equal(0, Owner.runApproveReason o e now root [ "s1"; "tasks"; "--reason"; "Covered by the next release." ])
        Assert.Contains("_code_agent/s1/review/owner/reasons/tasks.json", o.ToString()))

// ---------------------------------------------------------------------------
// T033 disagreement
// ---------------------------------------------------------------------------

let private verdict (root: string) (round: int) (v: string) =
    Directory.CreateDirectory(ReviewStore.roundDir root "s1" round) |> ignore
    File.WriteAllText(ReviewStore.roundPath root "s1" round, $"""{{"review_id":"r","round":{round},"base":"b","head":"h","task":"","minor_cap":3,"package":"p","findings":[]}}""")
    let rec_: ReviewStore.VerdictRecord = { Verdict = v; Source = "cli"; ReviewId = "r"; Round = round; ArvReview = None; ArvRound = None; Head = "h"; At = "2026-12-17T12:00:00Z" }
    ReviewStore.writeVerdict root "s1" rec_ |> ok

[<Fact>]
let ``T033 an approved verdict and a not met print both positions in one card and the gate still refuses approve`` () =
    withTemp (fun root ->
        store root "final" "owner-final" 1 [ "AS-1.1", "met"; "AS-1.2", "not met" ] |> ignore
        verdict root 1 "approved"
        let card = Owner.positionsText root "s1" "final" true
        Assert.Contains("DISAGREEMENT", card)
        Assert.Contains("neither resolves it", card)
        // one line carries both: the owner's header and the reviewer's header side by side
        Assert.Contains(card.Split('\n'), fun l -> l.Contains "FEATURE OWNER" && l.Contains "| REVIEWER")
        Assert.Contains("not met 1 (AS-1.2)", card)
        Assert.Contains("verdict approved", card)
        // the lane does not advance: approve is refused for the missing reason, reject is not
        Assert.True((Owner.reasonRefusal "final" (Owner.latestAssessment root "s1" "final") (Owner.readReason root "s1" "final") "s1" "review-final").IsSome)
        // changes_requested and a clean assessment also differ
        store root "final" "owner-final-2" 5 [ "AS-1.1", "met"; "AS-1.2", "met" ] |> ignore
        verdict root 2 "changes_requested"
        Assert.Contains("DISAGREEMENT", Owner.positionsText root "s1" "final" true)
        // agreement is a recommendations block without the word
        verdict root 3 "approved"
        let agree = Owner.positionsText root "s1" "final" true
        Assert.DoesNotContain("DISAGREEMENT", agree)
        Assert.Contains("RECOMMENDATIONS", agree)
        // a gate before the final one shows the owner alone
        store root "plan" "owner-plan" 1 [ "AS-1.1", "met" ] |> ignore
        let alone = Owner.positionsText root "s1" "plan" false
        Assert.Contains("RECOMMENDATION of the feature owner", alone)
        Assert.Equal("", Owner.positionsText root "s1" "spec" false))
