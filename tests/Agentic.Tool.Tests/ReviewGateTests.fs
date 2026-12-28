module Agentic.Tool.Tests.ReviewGateTests

// Spec 017 increment D: verdict file, arv as the human review surface, review gate in the lane, delta re-review,
// must-verify summary (T019-T022, T036, T037). arv is never the real binary here: a fake records its argument lists.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.ReviewPackageTests

let private now = DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)

/// A fake arv: answers `wait` with `waitExit`, `show` with `showJson`; every argument list is recorded.
let private fakeArv (waitExit: int) (showJson: string) : ReviewArv.Arv * ResizeArray<string list> =
    let calls = ResizeArray<string list>()
    let run (argv: string list) (_: int) =
        calls.Add argv
        match argv with
        | "submit" :: _ -> Some 0, "submitted"
        | "wait" :: _ -> Some waitExit, ""
        | _ when List.contains "show" argv -> Some 0, showJson
        | _ when List.contains "gate" argv -> Some 0, """{"gate":"open","review":"arv-7","round":2,"reason":null,"next":"n"}"""
        | _ -> Some 1, "unexpected"
    { Installed = true; Run = run }, calls

let private noArv: ReviewArv.Arv = { Installed = false; Run = fun _ _ -> None, "" }

let private runArv (arv: ReviewArv.Arv) root (args: string list) =
    let o = new StringWriter()
    let e = new StringWriter()
    let code = ReviewCli.runFull (Some arv) (Some(None, "tracker none")) o e now root args
    code, o.ToString(), e.ToString()

let private openRound root =
    let c, _, _ = runArv noArv root [ "open"; "s1"; "--feature"; "specs/x" ]
    Assert.Equal(0, c)

let private showJson = """{"review":"arv-7","round":2,"verdict":"approved","summary":"s","threads":[],"next":"n"}"""

let private verdictFile root n = ReviewStore.verdictPath root "s1" n

// ---------------------------------------------------------------------------
// T019 / T036: the verdict file
// ---------------------------------------------------------------------------

[<Fact>]
let ``T019 review verdict writes verdict.json once per round and refuses a second`` () =
    withProject false (fun root ->
        openRound root
        let c, out, _ = runArv noArv root [ "verdict"; "s1"; "approved" ]
        Assert.Equal(0, c)
        Assert.Contains("verdict approved recorded for round 1 (source cli)", out)
        let v = (ReviewStore.readVerdict root "s1" 1).Value
        Assert.Equal("approved", v.Verdict)
        Assert.Equal("cli", v.Source)
        Assert.Equal(None, v.ArvReview)
        Assert.Equal(40, v.Head.Length)
        let c2, _, e2 = runArv noArv root [ "verdict"; "s1"; "changes_requested" ]
        Assert.Equal(1, c2)
        Assert.Contains("once per round", e2)
        Assert.Equal("approved", (ReviewStore.readVerdict root "s1" 1).Value.Verdict))

[<Fact>]
let ``T019 an unknown verdict word is refused and nothing is written`` () =
    withProject false (fun root ->
        openRound root
        let c, _, e = runArv noArv root [ "verdict"; "s1"; "lgtm" ]
        Assert.Equal(2, c)
        Assert.Contains("not a verdict", e)
        Assert.False(File.Exists(verdictFile root 1)))

[<Fact>]
let ``T036 fake arv approved gives a verdict file with source arv and the arv review and round`` () =
    withProject false (fun root ->
        openRound root
        let arv, calls = fakeArv 0 showJson
        let c, _, _ = runArv arv root [ "verdict"; "s1"; "--arv"; "--timeout"; "30" ]
        Assert.Equal(0, c)
        let v = (ReviewStore.readVerdict root "s1" 1).Value
        Assert.Equal("approved", v.Verdict)
        Assert.Equal("arv", v.Source)
        Assert.Equal(Some "arv-7", v.ArvReview)
        Assert.Equal(Some 2, v.ArvRound)
        Assert.Contains(calls, fun a -> a = [ "wait"; "--timeout"; "30" ])
        // never `init`, never a hook installation, and only the three subcommands
        for a in calls do
            Assert.DoesNotContain("init", a)
            Assert.Contains(ReviewArv.allowedCommands, fun cmd -> List.contains cmd a))

[<Fact>]
let ``T036 fake arv changes requested gives a changes_requested verdict file`` () =
    withProject false (fun root ->
        openRound root
        let arv, _ = fakeArv 2 """{"review":"arv-7","round":1,"verdict":"changes_requested"}"""
        let c, _, _ = runArv arv root [ "verdict"; "s1"; "--arv" ]
        Assert.Equal(0, c)
        let v = (ReviewStore.readVerdict root "s1" 1).Value
        Assert.Equal("changes_requested", v.Verdict)
        Assert.Equal(Some 1, v.ArvRound))

[<Fact>]
let ``T036 fake arv timeout writes no verdict file and exits 3`` () =
    withProject false (fun root ->
        openRound root
        let arv, _ = fakeArv 3 showJson
        let c, _, e = runArv arv root [ "verdict"; "s1"; "--arv"; "--timeout"; "5" ]
        Assert.Equal(3, c)
        Assert.Contains("timed out", e)
        Assert.False(File.Exists(verdictFile root 1)))

[<Fact>]
let ``T036 with arv absent the CLI path works and --arv is refused`` () =
    withProject false (fun root ->
        openRound root
        let c0, _, e0 = runArv noArv root [ "verdict"; "s1"; "--arv" ]
        Assert.Equal(1, c0)
        Assert.Contains("arv is not installed", e0)
        Assert.False(File.Exists(verdictFile root 1))
        let c, _, _ = runArv noArv root [ "verdict"; "s1"; "changes_requested" ]
        Assert.Equal(0, c)
        Assert.Equal("changes_requested", (ReviewStore.readVerdict root "s1" 1).Value.Verdict))

/// A fake arv whose human has approved, and whose `gate` ends with `exit` and says `reason`.
let private approvedArv (exit: int) (reason: string) : ReviewArv.Arv * ResizeArray<string list> =
    let inner, calls = fakeArv 0 showJson
    { inner with
        Run = fun argv ms ->
            if List.contains "gate" argv then
                calls.Add argv
                Some exit, (if exit = 1 then "" else "{\"gate\":\"x\",\"review\":\"r_1\",\"round\":1,\"reason\":\"" + reason + "\",\"next\":\"n\"}")
            else inner.Run argv ms },
    calls

[<Fact>]
let ``an approval in arv counts only while its gate is open, at the verdict and at the lane's gate`` () =
    withProject false (fun root ->
        openRound root
        for exit in [ 2; 1 ] do
            let arv, _ = approvedArv exit "files changed since round 1 was approved."
            let c, _, e = runArv arv root [ "verdict"; "s1"; "--arv" ]
            Assert.Equal(1, c)
            Assert.Contains((if exit = 2 then "files changed since round 1 was approved." else "arv gate"), e)
            Assert.False(File.Exists(verdictFile root 1))
        let arv, calls = approvedArv 0 ""
        let c, _, _ = runArv arv root [ "verdict"; "s1"; "--arv" ]
        Assert.Equal(0, c)
        Assert.Contains(calls, fun a -> a = [ "--format"; "json"; "gate" ])
        Assert.Equal(None, Steps.reviewGateRefusalWith arv root "s1" "review-final")
        let closed, _ = approvedArv 2 "files changed since round 1 was approved."
        Assert.Contains("files changed since round 1 was approved.", (Steps.reviewGateRefusalWith closed root "s1" "review-final").Value)
        Assert.Contains("arv is not installed", (Steps.reviewGateRefusalWith noArv root "s1" "review-final").Value))

[<Fact>]
let ``arv is not asked about work that its target branch already holds, since it would show nothing`` () =
    withProject false (fun root ->
        openRound root
        git root [ "checkout"; "-q"; "main" ]
        git root [ "merge"; "-q"; "--ff-only"; "feat" ]
        let arv, calls = approvedArv 0 ""
        let card = ReviewRequest.gateTextWith (Some arv) root "s1" "pipeline-short" true
        Assert.Contains("src/a.fs", card)
        Assert.Contains("reins review verdict s1 approved|changes_requested", card)
        for (offer: string) in [ "review submit s1"; "--arv" ] do Assert.DoesNotContain(offer, card)
        let c, out, _ = runArv arv root [ "submit"; "s1" ]
        Assert.Equal(0, c)
        Assert.Contains("reins review verdict s1 approved|changes_requested", out)
        let c, _, e = runArv arv root [ "verdict"; "s1"; "--arv" ]
        Assert.Equal(1, c)
        Assert.Contains("src/a.fs", e)
        Assert.Empty calls)

[<Fact>]
let ``arv gate is called only in its plain form`` () =
    let arv, calls = approvedArv 0 ""
    Assert.Equal(Ok(), ReviewArv.gate arv)
    Assert.Equal<string list>([ "--format"; "json"; "gate" ], List.exactlyOne (List.ofSeq calls))
    for argv in [ [ "gate"; "--hook" ]; [ "gate"; "--pre-push"; "origin"; "x" ]; [ "--format"; "json"; "gate"; "--hook" ] ] do
        Assert.True((ReviewArv.call arv argv 1000).IsError)

[<Fact>]
let ``T036 the arv wrapper refuses init and any other subcommand`` () =
    let arv, calls = fakeArv 0 showJson
    // submit, wait and show pass; the wrapper has no function for init, and Run is reached only through `call`
    Assert.True((ReviewArv.submit arv "msg").IsOk)
    Assert.Equal(ReviewArv.Approved, ReviewArv.wait arv None)
    Assert.True((ReviewArv.show arv).IsSome)
    Assert.Equal<string list list>([ [ "submit"; "-m"; "msg" ]; [ "wait" ]; [ "--format"; "json"; "show" ] ], List.ofSeq calls)
    Assert.Equal(ReviewArv.Failed "arv is not installed", ReviewArv.wait noArv None)

// ---------------------------------------------------------------------------
// T020 / T022: the review gate in the lane (SC-003)
// ---------------------------------------------------------------------------

let private catalog () = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()

let private laneGates (lane: string) =
    let l = (Lanes.discover (catalog ()) [] None).Lanes |> List.find (fun x -> x.Lane = lane)
    let text = File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml"))
    match Verify.parseYamlText text with
    | Ok root -> Steps.gateInfo root "review-final"
    | Error e -> failwith e

[<Fact>]
let ``T020 short, fast and full have a review gate that reads the verdict file; spike and micro have none`` () =
    for lane in [ "short"; "fast"; "full" ] do
        Assert.Equal(Some "review", (laneGates lane).Value.VerdictFile)
    for lane in [ "spike"; "micro" ] do
        let l = (Lanes.discover (catalog ()) [] None).Lanes |> List.find (fun x -> x.Lane = lane)
        let text = File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml"))
        Assert.DoesNotContain("verdict_file", text)

[<Fact>]
let ``SC-003 a review gate without a verdict file refuses step done; an approved verdict lets it pass`` () =
    withProject false (fun root ->
        let g = (laneGates "short").Value
        let refuse (answer: string) = Steps.reviewGateVerdictRefusal g None answer root "s1" "review-final"
        // no review round at all
        Assert.Contains("no review round and no verdict file", (refuse "approve").Value)
        openRound root
        // a round, no verdict file
        Assert.Contains("has no verdict file", (refuse "approve").Value)
        // reject is always possible: it aborts the run
        Assert.Equal(None, refuse "reject")
        // changes requested
        runArv noArv root [ "verdict"; "s1"; "changes_requested" ] |> ignore
        Assert.Contains("changes_requested", (refuse "approve").Value)
        // an answer already recorded in the ledger is not asked again
        Assert.Equal(None, Steps.reviewGateVerdictRefusal g (Some "approve") "approve" root "s1" "review-final")
        // a gate with no verdict_file is untouched
        Assert.Equal(None, Steps.reviewGateVerdictRefusal { g with VerdictFile = None } None "approve" root "s1" "review-spec")
        // a new round, approved
        openRound root
        runArv noArv root [ "verdict"; "s1"; "approved" ] |> ignore
        Assert.Equal(None, refuse "approve"))

[<Fact>]
let ``T020 the gate card says the verdict is missing, shows the summary, and names the verdict command`` () =
    withProject false (fun root ->
        Assert.Contains("no review round", ReviewRequest.gateText root "s1" "pipeline-short" false)
        openRound root
        let noArvText = ReviewRequest.gateText root "s1" "pipeline-short" false
        Assert.Contains("no verdict file, so approve is refused", noArvText)
        Assert.Contains("arv is not installed", noArvText)
        Assert.Contains("reins review verdict s1 approved|changes_requested", noArvText)
        Assert.Contains("## Must verify", noArvText)
        let arvText = ReviewRequest.gateTextWith (Some noArv) root "s1" "pipeline-short" true
        Assert.Contains("reins review submit s1", arvText)
        Assert.Contains("review verdict s1 --arv", arvText)
        runArv noArv root [ "verdict"; "s1"; "approved" ] |> ignore
        Assert.Contains("verdict approved", ReviewRequest.gateText root "s1" "pipeline-short" false))

[<Fact>]
let ``T022 verify fails for a lane whose review gate ignores the verdict file`` () =
    let lane (gate: string) =
        "inputs:\n  final_verdict: { type: string, default: \"\" }\nsteps:\n  - { id: implement, type: agent, role: implement }\n" + gate
        + "  - { id: closeout, type: agent, role: infra }\n"
    let check (gate: string) =
        match Verify.parseYamlText (lane gate) with
        | Ok root -> Verify.laneProblems true root []
        | Error e -> failwith e
    // a gate named review-code with no verdict_file, and one with another file
    Assert.Contains(check "  - { id: review-code, type: gate, options: [approve, reject], verdict_input: final_verdict }\n", fun p -> p.Contains("does not read the verdict file"))
    Assert.Contains(check "  - { id: review-final, type: gate, options: [approve, reject], verdict_input: final_verdict, verdict_file: other }\n", fun p -> p.Contains("does not read the verdict file"))
    // a gate that reads it passes
    Assert.DoesNotContain(check "  - { id: review-final, type: gate, options: [approve, reject], verdict_input: final_verdict, verdict_file: review }\n", fun p -> p.Contains("verdict file"))

[<Fact>]
let ``T022 the enforcement listing names FR-008 and the arv gap, as partial`` () =
    match Verify.loadRules (catalog ()) with
    | Some(Ok rules) ->
        let gate = rules |> List.find (fun r -> r.Id = "review-gate-needs-verdict-file")
        Assert.Equal(Some "full", gate.Enforcement)
        Assert.Contains("FR-008", gate.Text)
        let human = rules |> List.find (fun r -> r.Id = "review-verdict-by-human")
        Assert.Equal(Some "partial", human.Enforcement)
        Assert.Contains("cannot tell a human from an agent", human.Gap.Value)
        Assert.Contains("REST API", human.Gap.Value)
        Assert.Contains(rules, fun r -> r.Id = "arv-no-init-no-hooks")
    | other -> failwithf "rules did not load: %A" other

[<Fact>]
let ``T036 arv is an optional tool in core/tools.yml`` () =
    let text = File.ReadAllText(Path.Combine(catalog (), "core", "tools.yml"))
    Assert.Contains("- id: arv", text)
    let block = text.Substring(text.IndexOf "- id: arv")
    Assert.Contains("need: { default: optional }", block)
    Assert.Contains("never runs `arv init`", text)

// ---------------------------------------------------------------------------
// T021: delta re-review
// ---------------------------------------------------------------------------

[<Fact>]
let ``T021 the package after a changes_requested verdict holds only the later commits`` () =
    withProject false (fun root ->
        openRound root
        runArv noArv root [ "verdict"; "s1"; "changes_requested" ] |> ignore
        // a commit after the verdict
        File.WriteAllText(Path.Combine(root, "src", "c.fs"), "AFTER-VERDICT\n")
        let gitRun (args: string list) =
            let psi = ProcessStartInfo("git", WorkingDirectory = root, RedirectStandardOutput = true)
            for a in args do psi.ArgumentList.Add a
            use p = Process.Start psi
            p.StandardOutput.ReadToEnd() |> ignore
            p.WaitForExit()
        gitRun [ "add"; "src/c.fs" ]
        gitRun [ "commit"; "-q"; "-m"; "fix" ]
        let b = build root opts
        Assert.Equal(2, b.Round.Round)
        let diff = File.ReadAllText b.DiffFile
        Assert.Contains("AFTER-VERDICT", diff)
        Assert.DoesNotContain("CHANGED", diff)
        Assert.DoesNotContain("b1", diff)
        // an explicit --base still wins
        let full = build root { opts with Base = Some "main" }
        Assert.Contains("CHANGED", File.ReadAllText full.DiffFile)
        // after an approved round the next package is not a delta
        runArv noArv root [ "verdict"; "s1"; "approved" ] |> ignore
        let b3 = build root opts
        Assert.Contains("CHANGED", File.ReadAllText b3.DiffFile))

// ---------------------------------------------------------------------------
// T037: the must-verify list
// ---------------------------------------------------------------------------

let private setMustVerify (root: string) (items: string list) =
    let session = Runs.sessionDir root "s1"
    let arr = String.Join(",", items |> List.map (fun i -> "\"" + i + "\""))
    File.WriteAllText(
        Runs.handoffPath session "impl",
        "{\"result\":\"done\",\"summary\":\"" + summarySecret + "\",\"outputs\":{\"evidence\":\"EVIDENCE-BLOCK-TEXT\",\"must_verify\":[" + arr + "]}}"
    )

[<Fact>]
let ``T037 the summary has a Must verify section with agent and tool items`` () =
    withProject false (fun root ->
        setMustVerify root [ "Refund rule matches spec section 3"; "Assumed UTC for all timestamps" ]
        openRound root
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        let s = (ReviewRequest.summary root "s1" "short" r) |> Result.defaultWith failwith
        Assert.Contains("## Must verify", s)
        Assert.Contains("[agent] Refund rule matches spec section 3", s)
        Assert.Contains("[agent] Assumed UTC for all timestamps", s)
        // src/a.fs and src/b.fs changed and no test file changed
        Assert.Contains("[tool] source changed, no test file changed: src/a.fs", s)
        Assert.Contains("[tool] source changed, no test file changed: src/b.fs", s)
        // the same text goes to arv as the submit message
        let arv, calls = fakeArv 0 showJson
        let c, out, _ = runArv arv root [ "submit"; "s1"; "--lane"; "short" ]
        Assert.Equal(0, c)
        Assert.Contains("## Must verify", out)
        Assert.Contains(calls, fun a -> a.Head = "submit" && a.[1] = "-m" && a.[2].Contains "[agent] Refund rule matches spec section 3")
        // without arv it is printed as the gate card text
        let c2, out2, _ = runArv noArv root [ "submit"; "s1"; "--lane"; "short" ]
        Assert.Equal(0, c2)
        Assert.Contains("arv is not installed", out2)
        Assert.Contains("## Must verify", out2))

[<Fact>]
let ``T037 a protected file touched is a tool item`` () =
    withProject false (fun root ->
        File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), "{}\n")
        let psi = ProcessStartInfo("git", WorkingDirectory = root)
        psi.ArgumentList.Add "add"
        psi.ArgumentList.Add "-A"
        Process.Start(psi).WaitForExit()
        let psi2 = ProcessStartInfo("git", WorkingDirectory = root)
        for a in [ "commit"; "-q"; "-m"; "manifest" ] do psi2.ArgumentList.Add a
        Process.Start(psi2).WaitForExit()
        openRound root
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        let s = (ReviewRequest.summary root "s1" "short" r) |> Result.defaultWith failwith
        Assert.Contains("[tool] marked pipeline.manifest.json: access: ", s))

[<Fact>]
let ``T037 a sixth agent item in short is refused naming the limit, fast and full group per task`` () =
    withProject false (fun root ->
        setMustVerify root [ "a1"; "a2"; "a3"; "a4"; "a5" ]
        openRound root
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.True((ReviewRequest.summary root "s1" "short" r).IsOk)
        setMustVerify root [ "a1"; "a2"; "a3"; "a4"; "a5"; "a6" ]
        match ReviewRequest.summary root "s1" "short" r with
        | Error e ->
            Assert.Contains("at most 5", e)
            Assert.Contains("short", e)
        | Ok _ -> failwith "a sixth item was accepted"
        let c, _, e = runArv noArv root [ "submit"; "s1"; "--lane"; "short" ]
        Assert.Equal(1, c)
        Assert.Contains("at most 5", e)
        match ReviewRequest.summary root "s1" "fast" r with
        | Ok s ->
            Assert.Contains("### T009", s)
            Assert.Contains("[agent] a6", s)
            Assert.Contains("open AI-reviewer findings: 0", s)
        | Error e -> failwith e)

[<Fact>]
let ``T037 a rejected point touched again is a tool item`` () =
    withProject false (fun root ->
        openRound root
        let c, _, _ = runArv noArv root [ "findings"; "add"; "s1"; "--at"; "src/a.fs:3"; "--severity"; "major"; "--claim"; "null is not handled"; "--evidence"; "e"; "--suggest"; "s" ]
        Assert.Equal(0, c)
        let c2, _, _ = runArv noArv root [ "triage"; "s1"; "F001"; "reject"; "--reason"; "The caller checks null." ]
        Assert.Equal(0, c2)
        openRound root
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.Equal(2, r.Round)
        let s = (ReviewRequest.summary root "s1" "short" r) |> Result.defaultWith failwith
        Assert.Contains("[tool] a point you rejected is touched again: src/a.fs:3", s)
        Assert.Contains("The caller checks null.", s))

[<Fact>]
let ``T037 the reviewer package holds no must-verify text`` () =
    withProject true (fun root ->
        setMustVerify root [ "MUST-VERIFY-MARKER refund rule" ]
        let b = build root opts
        let all = Directory.GetFiles(Path.GetDirectoryName b.PackageFile, "*", SearchOption.AllDirectories) |> Array.map File.ReadAllText |> String.concat "\n"
        Assert.DoesNotContain("MUST-VERIFY-MARKER", all)
        Assert.DoesNotContain("Must verify", all)
        // and the card the reviewer is given does not carry it either
        Assert.DoesNotContain("MUST-VERIFY-MARKER", ReviewCli.reviewerCard root "s1" b.Round))

[<Fact>]
let ``T037 the handoff check refuses a must_verify that is not an array of strings`` () =
    let card: HandoffRules.CardInfo =
        { TaskId = None; RequiredOutputs = []; DeclaredFiles = []; Modules = []; KnownModules = None; DeliversCode = true }
    let check (outputs: string) =
        let raw = "{\"result\":\"done\",\"summary\":\"s\",\"artifacts\":[],\"outputs\":" + outputs + "}"
        (HandoffRules.check raw card (fun _ -> true) 1000 []).Reasons
    Assert.DoesNotContain(check "{\"must_verify\":[\"one\"]}", fun r -> r.Contains "must_verify")
    Assert.Contains(check "{\"must_verify\":\"one\"}", fun r -> r.Contains "must_verify is not an array")
    Assert.Contains(check "{\"must_verify\":[1]}", fun r -> r.Contains "must_verify[0]")

[<Fact>]
let ``T037 the review-request module is bound to the implement role and rules are in it`` () =
    let entries, errors = SkillMeta.load (catalog ()) None [] Roles.vocabulary
    Assert.Empty(errors |> List.filter (fun e -> e.Contains "review-request"))
    let m = entries |> List.find (fun e -> e.Name = "review-request")
    Assert.Equal<string list>([ "implement" ], m.AppliesTo)
    let text = File.ReadAllText(Path.Combine(catalog (), "core", "skills", "review-request", "SKILL.md"))
    for needle in [ "tests cannot prove"; "recall"; "at most 5"; "per task"; "never part of the AI reviewer's package" ] do
        Assert.Contains(needle, text)
