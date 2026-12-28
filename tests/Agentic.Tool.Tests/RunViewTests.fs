module Agentic.Tool.Tests.RunViewTests

// The read-only run snapshot behind the dashboard (`reins runs --snapshot`, RunView.fs) and the removal of the
// dashboard's resume path (spec 014: the dashboard never advances a run or supplies a gate verdict).

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-runview-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root finally try Directory.Delete(root, true) with _ -> ()

/// Every file under `dir` with the SHA-256 of its bytes (relative path -> hash).
let private tree (dir: string) : Map<string, string> =
    if not (Directory.Exists dir) then Map.empty
    else
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        |> Array.map (fun f -> Path.GetRelativePath(dir, f), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f)))
        |> Map.ofArray

let private event (at: string) (t: string) (payload: string) =
    $"{{\"at\":\"{at}\",\"type\":\"{t}\",\"payload\":{payload}}}"

/// A project with session s1 on engine run r1 (micro lane copy, paused), one agent run dispatched long ago (so it
/// is stale), secret events, a run lock whose ledger approved review-spec and whose review-impl card is open with the
/// human's answer recorded, and an old-style session s0 with only an events.jsonl line of the older log format.
let private fixture (root: string) (f: string -> string -> unit) =
    let state = Path.Combine(root, "userstate")
    Registry.withStateDirectory state (fun () ->
        let project = Path.Combine(root, "p")
        Directory.CreateDirectory project |> ignore
        File.WriteAllText(Path.Combine(project, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
        let micro = (Lanes.discover (SkillMetaTests.realCatalogRoot ()) [] None).Lanes |> List.find (fun l -> l.Lane = "micro")
        let runDir = Path.Combine(project, ".specify", "workflows", "runs", "r1")
        Directory.CreateDirectory runDir |> ignore
        File.Copy(Path.Combine(micro.SourceDir, "workflow.yml"), Path.Combine(runDir, "workflow.yml"))
        File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"paused","current_step_id":"review-impl","step_results":{}}""")
        let sdir = Path.Combine(project, "_code_agent", "s1")
        Directory.CreateDirectory sdir |> ignore
        File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"active","workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}""")
        let t0 = DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc)
        let n: Runs.NewRun =
            { Key = "implement"; Session = "s1"; EngineRunId = Some "r1"; StepId = "implement"; TaskId = None; Role = "implementer"
              Agent = "dotnet-dev"; AgentLayer = "core"; Isolation = "none"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30
              Tier = Escalation.Strong; Model = None }
        Assert.True(Result.isOk (Runs.openRun sdir t0 n))
        Assert.True(Result.isOk (Runs.dispatchRun sdir t0 "implement"))
        let lines =
            [ event "2026-11-01T10:05:00Z" "secret_seen" """{"tool":"Bash","rule":"generic-api-key","value":"MUST-NOT-APPEAR"}"""
              event "2026-11-01T10:06:00Z" "secret_detected" """{"key":"implement","findings":[{"file":"src/a.cs","line":12,"rule":"aws-access-token","extra":"MUST-NOT-APPEAR"}]}"""
              event "2026-11-01T10:07:00Z" "secret_scan_failed" """{"key":"implement","reason":"gitleaks is not on PATH"}""" ]
        File.AppendAllText(Path.Combine(sdir, "events.jsonl"), String.Join("\n", lines) + "\n")
        let issued = DateTime.UtcNow.AddMinutes(-10.0)
        let lock: RunGuard.RunLock =
            { ProjectRoot = RunGuard.canonicalRoot project; Session = "s1"; RunId = "r1"; WorkflowId = "pipeline-micro"; Status = "locked"
              Reason = None; Hash = "h"; Gates = [ "review-spec"; "review-impl" ]; Conditions = []
              Ledger = [ { Gate = "review-spec"; Verdict = "approve"; At = "2026-11-01T09:00:00Z"; Source = "human-attested" } ]
              CreatedAt = "2026-11-01T08:00:00Z"; Attest = RunGuard.attestHook; GateWords = []
              OpenGates = [ { Gate = "review-impl"; Options = [ "approve"; "reject" ]; IssuedAt = issued.ToString("o"); Chat = Some "c1" } ]
              AllowlistOwner = None; OtherCode = None }
        Assert.Equal(Ok(), RunGuard.write project lock)
        let answer: RunGuard.Attestation =
            { RunId = "r1"; Gate = "review-impl"; Verdict = "reject"; At = DateTime.UtcNow.AddMinutes(-5.0).ToString("o"); PromptHash = "x"; Chat = Some "c1"; From = None }
        Assert.Equal(Ok(), RunGuard.appendAnswer project "s1" answer)
        let old = Path.Combine(project, "_code_agent", "s0")
        Directory.CreateDirectory old |> ignore
        File.WriteAllText(Path.Combine(old, "events.jsonl"), """{"ts":"2026-01-01","phase":"spec","step":"x"}""" + "\n")
        f project state)

let private sessionOf (snap: JsonObject) (name: string) : JsonObject =
    (snap["sessions"] :?> JsonArray) |> Seq.map (fun n -> n :?> JsonObject) |> Seq.find (fun s -> s["session"].GetValue<string>() = name)

let private str (o: JsonObject) (k: string) = match o[k] with null -> null | n -> n.GetValue<string>()

[<Fact>]
let ``snapshot shows status, stale steps, gates and secret events and writes nothing`` () =
    withTemp (fun root ->
        fixture root (fun project state ->
            let before = tree project, tree state
            let snap = RunView.snapshot project None DateTime.UtcNow
            Assert.Equal<Map<string, string> * Map<string, string>>(before, (tree project, tree state))
            Assert.False(File.Exists(Path.Combine(project, "_code_agent", "s1", ".lock")), "no session lock")
            let s1 = sessionOf snap "s1"
            Assert.Equal("waiting_on_gate", str s1 "status")
            Assert.Equal("locked", str s1 "lock")
            let step = (s1["steps"] :?> JsonArray)[0] :?> JsonObject
            Assert.Equal("implement", str step "key")
            Assert.Equal("stale", str step "state")
            Assert.Equal(1, step["attempt"].GetValue<int>())
            // run.json still says dispatched: stale is shown, never persisted
            Assert.Contains("\"dispatched\"", File.ReadAllText(Path.Combine(project, "_code_agent", "s1", "runs", "implement", "run.json")))
            let gates = (s1["gates"] :?> JsonArray) |> Seq.map (fun n -> n :?> JsonObject) |> Seq.toList
            Assert.Equal<string list>([ "review-spec"; "review-impl" ], gates |> List.map (fun g -> str g "gate"))
            Assert.Equal("approved", str gates[0] "state")
            Assert.Equal("human-attested", str gates[0] "source")
            Assert.Equal("pending", str gates[1] "state")
            Assert.Equal("reject", str gates[1] "answer_recorded")
            let current = (s1["current"] :?> JsonArray) |> Seq.map (fun n -> n :?> JsonObject) |> Seq.toList
            Assert.Contains(current, fun c -> str c "kind" = "gate" && str c "key" = "review-impl")
            let secrets = (s1["secret_events"] :?> JsonArray) |> Seq.map (fun n -> n :?> JsonObject) |> Seq.toList
            Assert.Equal(3, secrets.Length)
            Assert.Contains(secrets, fun e -> str e "type" = "secret_detected" && str e "file" = "src/a.cs" && e["line"].GetValue<int>() = 12 && str e "rule" = "aws-access-token")
            Assert.Contains(secrets, fun e -> str e "type" = "secret_seen" && str e "tool" = "Bash" && str e "rule" = "generic-api-key")
            Assert.DoesNotContain("MUST-NOT-APPEAR", snap.ToJsonString())
            Assert.False(s1["report"].GetValue<bool>())))

[<Fact>]
let ``an old session with only an events.jsonl renders as none with empty lists`` () =
    withTemp (fun root ->
        fixture root (fun project _ ->
            let s0 = sessionOf (RunView.snapshot project None DateTime.UtcNow) "s0"
            Assert.Equal("none", str s0 "status")
            for k in [ "steps"; "gates"; "secret_events"; "current" ] do
                Assert.Empty(s0[k] :?> JsonArray)
            Assert.Empty(s0["problems"] :?> JsonArray)))

[<Fact>]
let ``snapshot works with no per-user state at all`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "missing-state")) (fun () ->
            let sdir = Path.Combine(root, "p", "_code_agent", "s1")
            Directory.CreateDirectory sdir |> ignore
            File.WriteAllText(Path.Combine(sdir, "state.json"), """{"workflow":{"id":"w","run_id":"../../etc","status":"paused"}}""")
            let s1 = sessionOf (RunView.snapshot (Path.Combine(root, "p")) None DateTime.UtcNow) "s1"
            // a run id that is not a plain name is ignored, not used as a path
            Assert.Null(s1["engine_run_id"])
            Assert.Equal("none", str s1 "status")
            Assert.False(Directory.Exists(Path.Combine(root, "missing-state")))))

[<Fact>]
let ``the run report lists secret events with rule, file and line only`` () =
    let ev (t: string) (payload: string) : Journal.JournalEvent =
        { At = "2026-11-01T10:00:00Z"; Type = t; Agent = None; Payload = JsonNode.Parse(payload).AsObject() }
    let text =
        Report.render
            { Session = "s1"; Runs = []; BriefLimit = 100; HandoffLimit = 100; StepOrder = Map.empty
              Events =
                [ ev "secret_seen" """{"tool":"Bash","rule":"generic-api-key","value":"MUST-NOT-APPEAR"}"""
                  ev "secret_detected" """{"key":"implement","findings":[{"file":"src/a.cs","line":12,"rule":"aws-access-token","extra":"MUST-NOT-APPEAR"}]}""" ] }
    Assert.Contains("`secret_seen` tool=Bash rule=generic-api-key", text)
    Assert.Contains("`secret_detected` key=implement findings=src/a.cs:12 (aws-access-token)", text)
    Assert.DoesNotContain("MUST-NOT-APPEAR", text)

[<Fact>]
let ``session status and gate state rules`` () =
    Assert.Equal("released", RunView.sessionStatus (Some "released") true None (Some "paused") true 1 1 true)
    Assert.Equal("closed", RunView.sessionStatus None true None None false 0 0 false)
    Assert.Equal("refused", RunView.sessionStatus None false (Some "refused") (Some "paused") false 0 0 true)
    Assert.Equal("failed", RunView.sessionStatus None false (Some "locked") (Some "aborted") false 0 0 true)
    Assert.Equal("failed", RunView.sessionStatus None false (Some "locked") (Some "paused") true 0 0 true)
    Assert.Equal("waiting_on_gate", RunView.sessionStatus None false (Some "locked") (Some "paused") false 1 0 true)
    Assert.Equal("completed", RunView.sessionStatus None false (Some "locked") (Some "completed") false 0 0 true)
    Assert.Equal("in_progress", RunView.sessionStatus None false None None false 0 1 false)
    Assert.Equal("none", RunView.sessionStatus None false None None false 0 0 false)
    Assert.Equal("rejected", RunView.gateState [ "reject" ] (Some "Reject") true)
    Assert.Equal("approved", RunView.gateState [ "reject" ] (Some "approve") false)
    Assert.Equal("pending", RunView.gateState [ "reject" ] None true)
    Assert.Equal("not reached", RunView.gateState [ "reject" ] None false)

[<Fact>]
let ``dashboard --resume-run and --resume-input are refused with the step next pointer`` () =
    for args in [ [ "--resume-run"; "r1" ]; [ "--resume-input"; "spec_verdict=approve" ]; [ "--generate-only"; "--resume-run"; "r1" ] ] do
        let ex = Assert.Throws<ArgumentException>(fun () -> Dashboard.parseArgs "/w" args |> ignore)
        Assert.Contains("never resumes a run", ex.Message)
        Assert.Contains("reins step next <session>", ex.Message)
        Assert.Contains("host chat", ex.Message)
    let o = Dashboard.parseArgs "/w" [ "--generate-only"; "--port"; "9000"; "--serve"; "--smoke" ]
    Assert.True(o.GenerateOnly && o.Serve && o.Smoke)
    Assert.Equal(Some 9000, o.Port)
    Assert.Throws<ArgumentException>(fun () -> Dashboard.parseArgs "/w" [ "--port"; "x" ] |> ignore) |> ignore

[<Fact>]
let ``the dashboard scripts and help have no resume path`` () =
    let root = SkillMetaTests.realCatalogRoot ()
    for name in [ "dashboard.ps1"; "session-ui.ps1"; Path.Combine("lib", "RunView.ps1") ] do
        let text = File.ReadAllText(Path.Combine(root, "scripts", name))
        for bad in [ "/resume"; "workflow resume"; "spec_verdict"; "-ResumeRun"; "Write-SafeText -ProjectRoot $Root -Path $statePath" ] do
            Assert.False(text.Contains(bad), $"{name} contains '{bad}'")
    let help = Help.tryFind "dashboard" |> Option.get
    let all = String.Join("\n", help.Usage @ (help.Options |> List.map fst) @ (help.Examples |> List.map snd))
    Assert.DoesNotContain("--resume-run", all)
    Assert.Contains("--snapshot", String.Join("\n", (Help.tryFind "runs" |> Option.get).Usage))
