module Agentic.Tool.Tests.GateRecordsTests

// Spec 018 stage 1 (FR-001..FR-005): one decision record per human gate answer, in git's common directory.
// Fixtures are synthetic temp folders; the git ones are real repositories with a linked worktree.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private now = DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc)
let private ok r = match r with Ok v -> v | Error e -> failwith e

let private tmp () =
    let d = Path.Combine(Path.GetTempPath(), "gate-rec-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    File.WriteAllText(Path.Combine(d, "pipeline.manifest.json"), "{}")
    d

let private withTemp (f: string -> unit) =
    let root = tmp ()
    try f root finally deleteTree root

let private write (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private runGit (cwd: string) (args: string list) =
    let r = Tools.runArgv "git" args cwd 30000
    Assert.True((r.ExitCode = Some 0), "git " + String.concat " " args + " failed: " + r.Output)
    r

let private gitRepo () =
    let r = tmp ()
    runGit r [ "init"; "-q" ] |> ignore
    runGit r [ "config"; "user.email"; "t@example.com" ] |> ignore
    runGit r [ "config"; "user.name"; "t" ] |> ignore
    runGit r [ "add"; "-A" ] |> ignore
    runGit r [ "commit"; "-q"; "-m"; "init" ] |> ignore
    r

let private all (root: string) = GateRecords.readAll root |> fst

/// A feature with spec, plan and tasks, so the gates have artifacts to hash.
let private feature (root: string) =
    write root ".specify/feature.json" """{"feature_directory":"specs/001-x"}"""
    write root "specs/001-x/spec.md" "# Spec\r\nA user exports a file.\r\n"
    write root "specs/001-x/plan.md" "# Plan\n"
    write root "specs/001-x/tasks.md" "# Tasks\n- [ ] T001 a\n"

let private verdictRec (root: string) (lane: string) (gate: string) (engineRun: string) (answer: string) (attest: string) (owner: (string * bool) option) (prior: bool) =
    GateCapture.recordVerdict root now "s1" lane gate ("gate-" + gate) engineRun answer attest owner prior |> ok

// ---------------------------------------------------------------------------
// T-G1: the gate kinds and the source
// ---------------------------------------------------------------------------

[<Fact>]
let ``gate kinds come from the gate id and the source from the attestation`` () =
    Assert.Equal("spec", GateRecords.gateKindOf "review-spec")
    Assert.Equal("plan", GateRecords.gateKindOf "review-plan")
    Assert.Equal("tasks", GateRecords.gateKindOf "review-tasks")
    Assert.Equal("final", GateRecords.gateKindOf "review-final")
    Assert.Equal("prior_work", GateRecords.gateKindOf "prior-work")
    Assert.Equal("review", GateRecords.gateKindOf "review-converge")
    Assert.Equal("review", GateRecords.gateKindOf "review-security")
    Assert.Equal("other", GateRecords.gateKindOf "review-test")
    Assert.Equal("other", GateRecords.gateKindOf "review-impl")
    Assert.Equal("chat", GateRecords.sourceOfAttestation "human-attested")
    Assert.Equal("cli", GateRecords.sourceOfAttestation "unattested")

[<Fact>]
let ``every gate kind of every lane leaves one record per answer, with the lane, source and attestation`` () =
    withTemp (fun root ->
        feature root
        let gates =
            [ "pipeline-short", "review-spec"; "pipeline-short", "review-plan"; "pipeline-short", "review-tasks"
              "pipeline-full", "review-converge"; "pipeline-full", "review-security"; "pipeline-short", "prior-work"
              "pipeline-short", "review-final"; "pipeline-fast", "review-test"
              // spike and micro take part too (Q5)
              "pipeline-spike", "review-spec"; "pipeline-micro", "review-impl" ]
        gates |> List.iteri (fun i (lane, gate) ->
            let attest = if i % 2 = 0 then "human-attested" else "unattested"
            Assert.True((verdictRec root lane gate $"run-{i}" "approve" attest None false).IsSome))
        let rs = all root
        Assert.Equal(gates.Length, rs.Length)
        Assert.Equal<string list>(gates |> List.map snd |> List.sort, rs |> List.map (fun r -> r.Gate) |> List.sort)
        for r in rs do
            Assert.Equal("gate_verdict", r.Record)
            Assert.Equal("001-x", r.Feature)
            Assert.Equal("s1", r.Session)
            Assert.Equal("approve", r.Answer)
            Assert.Equal(GateRecords.sourceOfAttestation r.Attestation, r.Source)
            Assert.Contains(r.Lane, gates |> List.map fst)
        Assert.Contains(rs, fun r -> r.Lane = "pipeline-spike" && r.Gate = "review-spec")
        Assert.Contains(rs, fun r -> r.Lane = "pipeline-micro" && r.Gate = "review-impl")
        Assert.Equal(5, rs |> List.filter (fun r -> r.Source = "chat") |> List.length)
        // what the human saw: references with `/` and hashes of the feature files, never their text
        let r0 = rs |> List.find (fun r -> r.Gate = "review-spec" && r.Lane = "pipeline-short")
        let spec = r0.Saw |> List.find (fun s -> s.Ref = "specs/001-x/spec.md")
        Assert.Equal(64, spec.Sha256.Length)
        Assert.DoesNotContain("exports a file", File.ReadAllText(Path.Combine(GateRecords.recordsDir root, r0.Id + ".json"))))

[<Fact>]
let ``the same answer again is a record of its own when its sender or its run is another`` () =
    withTemp (fun root ->
        let first = { GateRecords.basic root now "s1" "review_answer" "review" "full" with Answer = "unread"; Source = "chat"; Attestation = "human-attested"; EngineRun = "r1" }
        GateRecords.write root first |> ok |> ignore
        let again (d: GateRecords.Decision) = GateRecords.append root [ first ] { d with Id = first.Id + "2" } |> ok |> Option.map (snd >> Option.map (fun older -> older.Id))
        Assert.Equal(None, again { first with At = "2026-12-18T10:00:00Z" })
        for other in [ { first with Attestation = GateRecords.senderUnknown }; { first with EngineRun = "r2" } ] do
            Assert.Equal(Some(Some first.Id), again other)
            File.Delete(Path.Combine(GateRecords.recordsDir root, first.Id + "2.json")))

[<Fact>]
let ``a repeated step done for the same run and gate adds no second record`` () =
    withTemp (fun root ->
        Assert.True((verdictRec root "pipeline-short" "review-spec" "run-1" "approve" "unattested" None false).IsSome)
        Assert.True((verdictRec root "pipeline-short" "review-spec" "run-1" "approve" "unattested" None false).IsNone)
        Assert.Equal(1, (all root).Length)
        // another run of the same gate (a restart) is another decision
        Assert.True((verdictRec root "pipeline-short" "review-spec" "run-2" "reject" "unattested" None false).IsSome)
        Assert.Equal(2, (all root).Length))

// ---------------------------------------------------------------------------
// T-G2: recommendations and references at the final gate
// ---------------------------------------------------------------------------

let private assessment (root: string) =
    let a = JsonObject()
    a["gate"] <- JsonValue.Create "final"
    let rows = JsonArray()
    for (id, st) in [ "AS-1", "met"; "AS-2", "not met" ] do
        let r = JsonObject()
        r["id"] <- JsonValue.Create id
        r["status"] <- JsonValue.Create st
        r["evidence"] <- JsonValue.Create "src/a.fs:1"
        rows.Add r
    a["scenarios"] <- rows
    let d = JsonObject()
    d["asked_but_absent"] <- JsonArray()
    d["present_but_not_asked"] <- JsonArray()
    a["drift"] <- d
    Owner.storeAssessment root "s1" "final" "owner-final" (Path.Combine(root, "specs", "001-x")) a now |> ignore

let private reviewVerdict (root: string) (v: string) =
    Directory.CreateDirectory(ReviewStore.roundDir root "s1" 1) |> ignore
    File.WriteAllText(ReviewStore.roundPath root "s1" 1, """{"review_id":"r","round":1,"base":"b","head":"h","task":"T001","minor_cap":3,"package":"p","findings":[]}""")
    let rec_: ReviewStore.VerdictRecord = { Verdict = v; Source = "cli"; ReviewId = "r"; Round = 1; ArvReview = None; ArvRound = None; Head = "h"; At = "2026-12-18T08:00:00Z" }
    ReviewStore.writeVerdict root "s1" rec_ |> ok

[<Fact>]
let ``the final gate record holds the owner assessment, the reviewer verdict, the reason and the hashes`` () =
    withTemp (fun root ->
        feature root
        assessment root
        reviewVerdict root "approved"
        Owner.approveReason root "s1" "final" "AS-2 ships next release." now |> ok |> ignore
        verdictRec root "pipeline-short" "review-final" "run-9" "approve" "human-attested" (Some("final", true)) false |> ignore
        let r = all root |> List.find (fun r -> r.Record = "gate_verdict")
        Assert.Equal("final", r.GateKind)
        Assert.Equal("T001", r.Task)
        Assert.Equal("chat", r.Source)
        Assert.Equal("AS-2 ships next release.", r.Reason)
        Assert.Contains(r.Recommendations, fun x -> x.Contains "not met AS-2")
        Assert.Contains(r.Recommendations, fun x -> x.Contains "verdict approved")
        Assert.Contains(r.Saw, fun s -> s.Ref.EndsWith "verdict.json" && not (s.Ref.Contains "\\") && s.Sha256.Length = 64)
        Assert.Contains(r.Saw, fun s -> s.Ref.Contains "owner" && s.Sha256.Length = 64)
        // the approve-reason answer is a record of its own, with the reason and the not met in its recommendation
        let ar = all root |> List.find (fun r -> r.Record = "approve_reason")
        Assert.Equal("review-final", ar.Gate)
        Assert.Equal("cli", ar.Source)
        Assert.Equal("not_applicable", ar.Attestation)
        Assert.Equal("AS-2 ships next release.", ar.Reason))

[<Fact>]
let ``a second approve-reason is a new record that names the first (FR-003)`` () =
    withTemp (fun root ->
        feature root
        assessment root
        Owner.approveReason root "s1" "final" "First reason." now |> ok |> ignore
        Owner.approveReason root "s1" "final" "Second reason." (now.AddMinutes 1.0) |> ok |> ignore
        let rs = all root |> List.filter (fun r -> r.Record = "approve_reason")
        Assert.Equal(2, rs.Length)
        Assert.Equal("", rs[0].Supersedes)
        Assert.Equal(rs[0].Id, rs[1].Supersedes)
        Assert.Equal("First reason.", rs[0].Reason))

// ---------------------------------------------------------------------------
// T-G3: prior-work answer
// ---------------------------------------------------------------------------

[<Fact>]
let ``prior-work answer writes a record, and a later answer supersedes it`` () =
    withTemp (fun root ->
        write root "specs/001-invoice/spec.md" "# Invoice\n\n## Overview\n\nExports invoices.\n"
        let card = JsonObject()
        MemoryPrior.putOnCard card { Shown = []; Candidates = [ "fulltext", 1 ]; Leads = []; LeadsNote = None } [ { Source = "spec"; Path = "specs/001-invoice/spec.md"; Heading = "Overview"; Date = "2026-12-01"; Status = "Complete" } ]
        write root "_code_agent/s1/runs/specify/card.json" (card.ToJsonString())
        write root "_code_agent/s1/state.json" """{"workflow":{"id":"pipeline-short"}}"""
        let o, e = new StringWriter(), new StringWriter()
        Assert.Equal(0, MemoryPrior.runAnswer root now o e "s1" "proceed")
        Assert.Equal(0, MemoryPrior.runAnswer root (now.AddMinutes 2.0) o e "s1" "stop")
        let rs = all root
        Assert.Equal(2, rs.Length)
        Assert.All(rs, fun r ->
            Assert.Equal("prior_work_answer", r.Record)
            Assert.Equal("prior_work", r.GateKind)
            Assert.Equal("pipeline-short", r.Lane)
            Assert.Equal("cli", r.Source))
        Assert.Equal<string list>([ "proceed"; "stop" ], rs |> List.map (fun r -> r.Answer))
        Assert.Equal(rs[0].Id, rs[1].Supersedes)
        Assert.Contains(rs[0].Saw, fun s -> s.Ref = "specs/001-invoice/spec.md" && s.Sha256.Length = 64)
        // a refused answer writes no record
        Assert.Equal(1, MemoryPrior.runAnswer root now o e "s1" "maybe")
        Assert.Equal(2, (all root).Length))

// ---------------------------------------------------------------------------
// T-G4: no secrets, append-only
// ---------------------------------------------------------------------------

[<Fact>]
let ``a reason with a secret is stored redacted and the secret is nowhere in the file`` () =
    withTemp (fun root ->
        let secret = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"
        let d = { GateRecords.basic root now "s1" "gate_verdict" "review-spec" "pipeline-short" with Answer = "approve"; Reason = "use token " + secret + " for it" }
        let name = GateRecords.write root d |> ok
        let text = File.ReadAllText(Path.Combine(GateRecords.recordsDir root, name))
        Assert.DoesNotContain(secret, text)
        let r = (all root).Head
        Assert.True r.ReasonRedacted
        Assert.Contains("[redacted:", r.Reason)
        Assert.Empty(Secrets.scan r.Reason)
        // a clean reason is kept as written, on one line
        let clean, red = GateRecords.cleanReason "Fine.\r\nSecond line."
        Assert.Equal("Fine.  Second line.", clean)
        Assert.False red)

[<Fact>]
let ``a record is created once and never rewritten`` () =
    withTemp (fun root ->
        let d = { GateRecords.basic root now "s1" "gate_verdict" "review-spec" "pipeline-short" with Answer = "approve" }
        GateRecords.write root d |> ok |> ignore
        Assert.True((GateRecords.write root { d with Answer = "reject" } |> Result.isError))
        Assert.Equal<string list>([ "approve" ], all root |> List.map (fun r -> r.Answer)))

// ---------------------------------------------------------------------------
// T-G5: the common directory and the worktree
// ---------------------------------------------------------------------------

[<Fact>]
let ``records live in the git common directory, are never committed, and survive removing the worktree`` () =
    let main = gitRepo ()
    let wt = Path.Combine(Path.GetTempPath(), "gate-wt-" + Guid.NewGuid().ToString("N"))
    try
        runGit main [ "worktree"; "add"; "-q"; "-b"; "side"; wt ] |> ignore
        File.WriteAllText(Path.Combine(wt, "pipeline.manifest.json"), "{}")
        Assert.True(File.Exists(Path.Combine(wt, ".git")))
        // an answer given in the worktree and one in the main checkout land in one store
        let fromWt = { GateRecords.basic wt now "s1" "gate_verdict" "review-spec" "pipeline-short" with Answer = "approve" }
        PathSafety.withRoot wt (fun () -> GateRecords.write wt fromWt) |> ok |> ignore
        let fromMain = { GateRecords.basic main now "s2" "gate_verdict" "review-plan" "pipeline-fast" with Answer = "reject" }
        GateRecords.write main fromMain |> ok |> ignore
        Assert.EndsWith(".git/agentic/gate-decisions", RunGuard.canonicalRoot (GateRecords.storeDir wt))
        Assert.Equal(RunGuard.canonicalRoot (GateRecords.storeDir main), RunGuard.canonicalRoot (GateRecords.storeDir wt))
        Assert.False(Directory.Exists(Path.Combine(wt, ".agents")))
        Assert.Equal(2, (all wt).Length)
        // never committed: git sees nothing, in either checkout
        Assert.Equal("", (runGit main [ "status"; "--porcelain"; "--untracked-files=all" ]).Output.Trim())
        // remove the worktree: the records stay
        runGit main [ "worktree"; "remove"; "--force"; wt ] |> ignore
        Assert.False(Directory.Exists wt)
        let left = all main
        Assert.Equal<string list>([ "review-plan"; "review-spec" ], left |> List.map (fun r -> r.Gate) |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
    finally
        deleteTree wt
        deleteTree main

[<Fact>]
let ``a project that is not a git repository keeps the store under agents`` () =
    withTemp (fun root ->
        let d = { GateRecords.basic root now "s1" "gate_verdict" "review-spec" "pipeline-short" with Answer = "approve" }
        GateRecords.write root d |> ok |> ignore
        Assert.True(Directory.Exists(Path.Combine(root, ".agents", "gate-decisions", "records")))
        Assert.Equal(1, (all root).Length))

// ---------------------------------------------------------------------------
// T-G6: reading
// ---------------------------------------------------------------------------

let private seed (root: string) =
    let mk (at: DateTime) gate answer source =
        let d = { GateRecords.basic root at "s1" "gate_verdict" gate "pipeline-short" with Answer = answer; Source = source; Attestation = (if source = "chat" then "human-attested" else "unattested"); Reason = (if answer = "reject" then "Too broad." else "") }
        GateRecords.write root d |> ok |> ignore
    mk now "review-spec" "approve" "chat"
    mk (now.AddDays 1.0) "review-spec" "reject" "cli"
    mk (now.AddDays 2.0) "review-final" "approve" "chat"

let private cli (root: string) (args: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let c = GateRecords.runCli root o e ("decisions" :: args)
    c, o.ToString().Replace("\r\n", "\n"), e.ToString()

[<Fact>]
let ``gates decisions lists the records with counts per gate and filters by gate, kind and date`` () =
    withTemp (fun root ->
        seed root
        let c, out, _ = cli root []
        Assert.Equal(0, c)
        Assert.Contains("3 gate decision record(s)", out)
        Assert.Contains("- gate `review-final` (kind final): 1 decision(s): approve 1", out)
        Assert.Contains("- gate `review-spec` (kind spec): 2 decision(s): approve 1, reject 1", out)
        Assert.Contains("[cli, unattested] - Too broad.", out)
        let _, byId, _ = cli root [ "--gate"; "review-final" ]
        Assert.Contains("1 gate decision record(s)", byId)
        let _, byKind, _ = cli root [ "--gate"; "spec" ]
        Assert.Contains("2 gate decision record(s)", byKind)
        let _, since, _ = cli root [ "--since"; "2026-12-19" ]
        Assert.Contains("2 gate decision record(s)", since)
        let bad1, _, _ = cli root [ "--since"; "nonsense" ]
        let bad2, _, _ = cli root [ "--bogus" ]
        Assert.Equal(2, bad1)
        Assert.Equal(2, bad2))

[<Fact>]
let ``gates decisions --json prints counts and every record`` () =
    withTemp (fun root ->
        seed root
        let c, out, _ = cli root [ "--json"; "--gate"; "review-spec" ]
        Assert.Equal(0, c)
        let j = JsonNode.Parse(out).AsObject()
        let cnt: int = j["count"].GetValue()
        Assert.Equal(2, cnt)
        Assert.Equal(2, j["records"].AsArray().Count)
        let perGate = j["per_gate"].AsArray()
        let g0 = perGate[0].AsObject()
        let kind: string = g0["gate_kind"].GetValue()
        Assert.Equal("spec", kind)
        let answers = g0["answers"].AsObject()
        let rej: int = answers["reject"].GetValue()
        Assert.Equal(1, rej)
        let recsArr = j["records"].AsArray()
        let r1 = recsArr[1].AsObject()
        let src: string = r1["source"].GetValue()
        Assert.Equal("cli", src))

[<Fact>]
let ``the run report section counts the decisions of the session and is empty for a session with none`` () =
    withTemp (fun root ->
        Assert.Empty(GateRecords.reportSection root "s1")
        seed root
        let sec = GateRecords.reportSection root "s1" |> String.concat "\n"
        Assert.StartsWith("## Gate decisions", sec)
        Assert.Contains("3 decision record(s) for this session (source: chat 2, cli 1)", sec)
        Assert.Contains("- gate `review-spec` (kind spec): 2 decision(s)", sec)
        Assert.Empty(GateRecords.reportSection root "other"))

[<Fact>]
let ``an unreadable record file is reported and does not hide the others`` () =
    withTemp (fun root ->
        seed root
        File.WriteAllText(Path.Combine(GateRecords.recordsDir root, "broken.json"), "{ not json")
        let recs, problems = GateRecords.readAll root
        Assert.Equal(3, recs.Length)
        Assert.Equal<string list>([ "broken.json" ], problems)
        let _, _, err = cli root []
        Assert.Contains("WARN unreadable decision record: broken.json", err))
