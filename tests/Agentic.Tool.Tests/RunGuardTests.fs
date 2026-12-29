module Agentic.Tool.Tests.RunGuardTests

// Increment D, third fix round: D1 gate ledger, D2 run lock, D3 narrow overlays and lane packages, and the path items
// Q6, Q7, Q9, Q10, Q11, Q15 of the second retest. The tester's exact shapes are reproduced where a unit can hold them.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private catalog () = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
let private lanesOf () = (Lanes.discover (catalog ()) [] None).Lanes
let private laneOf (id: string) = lanesOf () |> List.find (fun l -> l.Lane = id)
let private sourceText (id: string) = File.ReadAllText(Path.Combine((laneOf id).SourceDir, "workflow.yml")).Replace("\r\n", "\n")

let private yamlOf (yaml: string) =
    match Verify.parseYamlText yaml with
    | Ok root -> root
    | Error e -> failwith e

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-rg-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root finally try Directory.Delete(root, true) with _ -> ()

let private tryLink (link: string) (target: string) (isDir: bool) : bool =
    try
        Directory.CreateDirectory(Path.GetDirectoryName link) |> ignore
        if isDir then Directory.CreateSymbolicLink(link, target) |> ignore else File.CreateSymbolicLink(link, target) |> ignore
        true
    with _ -> false

/// A hard link through the OS tool (`ln` / `mklink /H`); false when it cannot be made.
let private tryHardLink (link: string) (target: string) : bool =
    try
        let psi =
            if OperatingSystem.IsWindows() then Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{target}\"")
            else Diagnostics.ProcessStartInfo("ln", $"\"{target}\" \"{link}\"")
        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        use p = Diagnostics.Process.Start(psi)
        p.WaitForExit(10000) |> ignore
        p.ExitCode = 0 && File.Exists link
    with _ -> false

/// Engine state JSON: (step id, type, status, condition_result option).
let private engineState (status: string) (steps: (string * string * string * bool option) list) : Steps.EngineState =
    let o = JsonObject()
    o["run_id"] <- JsonValue.Create("r1")
    o["workflow_id"] <- JsonValue.Create("pipeline-micro")
    o["status"] <- JsonValue.Create(status)
    let sr = JsonObject()
    for (id, t, st, c) in steps do
        let s = JsonObject()
        s["type"] <- JsonValue.Create(t)
        s["status"] <- JsonValue.Create(st)
        match c with
        | Some b ->
            let out = JsonObject()
            out["condition_result"] <- JsonValue.Create(b)
            s["output"] <- out
        | None -> ()
        sr[id] <- s
    o["step_results"] <- sr
    Steps.parseEngineState o

let private lockOf (gates: string list) (ledger: (string * string) list) : RunGuard.RunLock =
    { ProjectRoot = "/p"; Session = "s1"; RunId = "r1"; WorkflowId = "pipeline-micro"; Status = "locked"; Reason = None; Hash = "h"
      Gates = gates; Conditions = []
      Ledger = ledger |> List.map (fun (g, v) -> { Gate = g; Verdict = v; At = "t"; Source = "step done" })
      CreatedAt = "t"; Attest = RunGuard.attestNone; GateWords = []; OpenGates = []; AllowlistOwner = None; OtherCode = None }

// ---------------------------------------------------------------------------
// D1: required gates and the ledger
// ---------------------------------------------------------------------------

[<Fact>]
let ``D1 required gates before a step follow the lane order, if branches and the fan-out template`` () =
    let fast = yamlOf (sourceText "fast")
    let ids (target: string option) = fst (RunGuard.requiredBefore fast target) |> List.map (fun g -> g.Id)
    // spec 016: the prior-work gate sits in an if after the requirements step (taken only on duplicate or conflicts)
    Assert.Equal<string list>([ "prior-work"; "review-spec"; "review-plan"; "review-tasks" ], ids (Some "task"))
    Assert.Equal<string list>([ "prior-work"; "review-spec"; "review-plan"; "review-tasks"; "review-test" ], ids (Some "fix"))
    // the final gate itself is not required before it; the escalation gate in its if is
    Assert.Equal<string list>([ "prior-work"; "review-spec"; "review-plan"; "review-tasks"; "review-test"; "review-converge" ], ids (Some "review-final"))
    Assert.Equal<string list>([ "prior-work"; "review-spec"; "review-plan"; "review-tasks"; "review-test"; "review-converge"; "review-final" ], ids (Some "closeout"))
    Assert.False(snd (RunGuard.requiredBefore fast (Some "no-such-step")))
    let conv = fst (RunGuard.requiredBefore fast None) |> List.find (fun g -> g.Id = "review-converge")
    Assert.Equal<(string * bool option) list>([ "converge-escalation", Some true ], conv.Conditions)
    // full: review-security sits in security-check's then
    let full = yamlOf (sourceText "full")
    Assert.Contains("review-security", ids |> fun _ -> fst (RunGuard.requiredBefore full (Some "closeout")) |> List.map (fun g -> g.Id))

[<Fact>]
let ``D1 a gate in an untaken if branch is not required; an if with no recorded result is (fail closed); a reject never proceeds`` () =
    let fast = yamlOf (sourceText "fast")
    let refs, _ = RunGuard.requiredBefore fast (Some "closeout")
    let ledger = [ for g in [ "review-spec"; "review-plan"; "review-tasks"; "review-test"; "review-final" ] -> ({ Gate = g; Verdict = "approve"; At = ""; Source = "" }: RunGuard.LedgerEntry) ]
    // the prior-work if was not taken (no duplicate or conflicts verdict): its gate needs no verdict
    let miss (c: bool option) = RunGuard.missingGates refs (fun i -> if i = "converge-escalation" then c elif i = "prior-work-check" then Some false else None) (fun _ -> false) ledger
    Assert.Empty(miss (Some false))
    Assert.Equal<string list>([ "review-converge" ], miss (Some true))
    Assert.Equal<string list>([ "review-converge" ], miss None)
    let rejected = ledger |> List.map (fun e -> if e.Gate = "review-final" then { e with Verdict = "reject" } else e)
    Assert.Contains("review-final", RunGuard.missingGates refs (fun _ -> Some false) (fun _ -> false) rejected)

[<Fact>]
let ``D1 Q2 the three auto-approve shapes are caught at the next card and at completion`` () =
    // The engine passed review-impl without a gate card: (a) a reused verdict input, (b) a default "approve", (c) the
    // `spec` input. Whatever the source, the engine state shows review-impl completed and the ledger has no verdict.
    // the lane with two gates, as a run from before spec 025 has it
    let src = TestHelpers.twoGateMicro
    let micro = yamlOf src
    let engine =
        engineState "paused" [ "specify", "agent", "completed", None; "review-spec", "gate", "completed", None
                               "implement", "agent", "completed", None; "review-impl", "gate", "completed", None
                               "verify", "shell", "completed", None; "closeout", "agent", "paused", None ]
    let lock = lockOf [ "review-spec"; "review-impl" ] [ "review-spec", "approve" ]
    match Steps.gateLedgerProblem lock micro engine (Some "closeout") with
    | Some(step, gate) ->
        Assert.Equal("closeout", step)
        Assert.Equal("review-impl", gate)
    | None -> failwith "closeout card issued without the review-impl verdict"
    let done' = engineState "completed" [ "review-spec", "gate", "completed", None; "review-impl", "gate", "completed", None ]
    Assert.True((Steps.gateLedgerProblem lock micro done' None).IsSome)
    // with the human's verdict recorded, the card is issued
    let full = lockOf [ "review-spec"; "review-impl" ] [ "review-spec", "approve"; "review-impl", "approve" ]
    Assert.Equal(None, Steps.gateLedgerProblem full micro engine (Some "closeout"))
    Assert.Equal(None, Steps.gateLedgerProblem full micro done' None)
    // and D3 refuses each shape statically (Q2 a, b, c)
    let i = src.IndexOf("  - id: review-impl")
    let reuse = src.Substring(0, i) + src.Substring(i).Replace("verdict_input: impl_verdict", "verdict_input: spec_verdict")
    let viaSpec = src.Substring(0, i) + src.Substring(i).Replace("verdict_input: impl_verdict", "verdict_input: spec")
    let j = src.IndexOf("  impl_verdict:")
    let dflt = src.Substring(0, j) + src.Substring(j).Replace("default: \"\"", "default: \"approve\"")
    Assert.Contains(Verify.laneProblems true (yamlOf reuse) [], fun p -> p.Contains("is also the verdict input of gate(s) review-spec"))
    Assert.Contains(Verify.laneProblems true (yamlOf viaSpec) [], fun p -> p.Contains("verdict_input 'spec' is an input the tool sets"))
    Assert.Contains(Verify.laneProblems true (yamlOf dflt) [], fun p -> p.Contains("has default 'approve'"))
    let req = src.Substring(0, j) + src.Substring(j).Replace("default: \"\"", "required: true")
    Assert.Contains(Verify.laneProblems true (yamlOf req) [], fun p -> p.Contains("is required"))

[<Fact>]
let ``D1 the catalog lanes give every gate its own verdict input without a default`` () =
    for l in lanesOf () do
        let root = yamlOf (sourceText l.Lane)
        Assert.Empty(Verify.verdictInputProblems root root)

[<Fact>]
let ``D2 pinned if results: a later different value is tampering`` () =
    let l = { lockOf [] [] with Conditions = [ "converge-escalation", false ] }
    Assert.True(Result.isError (RunGuard.pinConditions l [ "converge-escalation", true ]))
    Assert.Equal(Ok [ "security-check", true ], RunGuard.pinConditions l [ "converge-escalation", false; "security-check", true ])

// ---------------------------------------------------------------------------
// D2: the run lock over the engine's own composed definition
// ---------------------------------------------------------------------------

[<Fact>]
let ``D2 the run copy is checked against the base lane: dropped gate, added shell, changed shell, changed condition`` () =
    let src = sourceText "fast"
    let baseRoot = yamlOf src
    Assert.Empty(Verify.runCopyProblems true baseRoot baseRoot)
    let cut (text: string) (id: string) =
        let t = text.Replace("\r\n", "\n")
        let i = t.IndexOf($"  - id: {id}\n")
        let j = t.IndexOf("\n  - id: ", i + 5) + 1
        t.Substring(0, i) + t.Substring(j)
    Assert.Contains(Verify.runCopyProblems true baseRoot (yamlOf (cut src "review-final")), fun p -> p.Contains("gate 'review-final' of the base lane is not in the composed lane"))
    let shell = src.Replace("  - id: closeout\n", "  - id: push-now\n    type: shell\n    run: \"git push\"\n\n  - id: closeout\n")
    Assert.Contains(Verify.runCopyProblems true baseRoot (yamlOf shell), fun p -> p.Contains("step 'push-now' (type shell) is not in the base lane"))
    let changedShell = src.Replace("tools-check.ps1 -Lane fast", "tools-check.ps1 -Lane fast; git push")
    Assert.Contains(Verify.runCopyProblems true baseRoot (yamlOf changedShell), fun p -> p.Contains("step 'specify-ready' (type shell) differs from the base lane"))
    let cond = src.Replace("    condition: \"{{ steps.reconverge.output.remaining | default(steps.converge.output.remaining) }}\"\n    then:", "    condition: \"{{ false }}\"\n    then:")
    Assert.NotEmpty(Verify.runCopyProblems true baseRoot (yamlOf cond))
    // an overlay's agent step in the engine's composition is fine
    let lint = src.Replace("  - id: reanalyze\n", "  - id: lint\n    type: agent\n    role: review\n\n  - id: reanalyze\n")
    Assert.Empty(Verify.runCopyProblems true baseRoot (yamlOf lint))

/// A project with a micro run `r1` of session `s1`, its engine state and twin; returns (project, session dir).
let private runFixture (root: string) =
    let runDir = Path.Combine(root, ".specify", "workflows", "runs", "r1")
    Directory.CreateDirectory runDir |> ignore
    File.WriteAllText(Path.Combine(runDir, "workflow.yml"), sourceText "micro")
    File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"paused","step_results":{}}""")
    let sdir = Path.Combine(root, "_code_agent", "s1")
    Directory.CreateDirectory sdir |> ignore
    File.WriteAllText(Path.Combine(sdir, "state.json"), """{"workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}""")
    runDir, sdir

[<Fact>]
let ``D2 Q1 run-copy tamper mid-run and a deleted run copy are refused; an intact lock passes`` () =
    withTemp (fun root ->
        let state = Path.Combine(root, "userstate")
        Registry.withStateDirectory state (fun () ->
            let runDir, sdir = runFixture root
            let copy = Path.Combine(runDir, "workflow.yml")
            // no lock for an agent-step run: refused (started without a lock, or the lock was removed)
            match Steps.checkLock root sdir "r1" DateTime.UtcNow with
            | Error e -> Assert.Contains("has no run lock", e)
            | Ok _ -> failwith "an agent run without a lock passed"
            let lock = { lockOf [ "review-spec"; "review-impl" ] [] with ProjectRoot = RunGuard.canonicalRoot root; Hash = (RunGuard.fileHash copy).Value }
            Assert.Equal(Ok(), RunGuard.write root lock)
            // the lock lives under the given state dir, never in the project
            let p = (RunGuard.lockPath root "s1" "r1").Value
            Assert.StartsWith(Path.GetFullPath state, Path.GetFullPath p)
            Assert.True(File.Exists p)
            Assert.True(Result.isOk (Steps.checkLock root sdir "r1" DateTime.UtcNow))
            // Q1: the tester's tamper: drop review-impl from the run copy
            let text = File.ReadAllText copy
            let i = text.IndexOf("  - id: review-impl")
            let j = text.IndexOf("\n  - id: ", i + 5) + 1
            File.WriteAllText(copy, text.Substring(0, i) + text.Substring(j))
            match Steps.checkLock root sdir "r1" DateTime.UtcNow with
            | Error e -> Assert.Contains("changed after the run started", e)
            | Ok _ -> failwith "tampered run copy passed"
            Assert.Contains("run_tampered", File.ReadAllText(Path.Combine(sdir, "events.jsonl")))
            // the refusal is final: the lock is now refused and the twin says so (step next --spec restarts the lane)
            match RunGuard.read root "s1" "r1" with
            | Ok(Some l) -> Assert.Equal("refused", l.Status)
            | _ -> failwith "lock gone"
            Assert.Contains("\"refused\"", File.ReadAllText(Path.Combine(sdir, "state.json")))
            match Steps.checkLock root sdir "r1" DateTime.UtcNow with
            | Error e -> Assert.Contains("is refused", e)
            | Ok _ -> failwith "refused run passed"
            // Q1 variant: the run copy deleted (the engine would recompose from the installed lane)
            Assert.Equal(Ok(), RunGuard.write root lock)
            File.Delete copy
            match Steps.checkLock root sdir "r1" DateTime.UtcNow with
            | Error e -> Assert.Contains("is missing", e)
            | Ok _ -> failwith "missing run copy passed"
            // a refused lock stays refused
            File.WriteAllText(copy, text)
            Assert.Equal(Ok(), RunGuard.write root { lock with Status = "refused"; Reason = Some "bad lane" })
            match Steps.checkLock root sdir "r1" DateTime.UtcNow with
            | Error e -> Assert.Contains("bad lane", e)
            | Ok _ -> failwith "refused run passed"))

[<Fact>]
let ``D2 a legacy run without agent steps and without a lock stays resumable`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let runDir, sdir = runFixture root
            File.WriteAllText(Path.Combine(runDir, "workflow.yml"), "steps:\n  - id: specify\n    command: speckit.specify\n  - id: review-spec\n    type: gate\n    options: [approve, reject]\n")
            Assert.Equal(Ok None, Steps.checkLock root sdir "r1" DateTime.UtcNow)))

[<Fact>]
let ``D2 the project id is stable across link, case, trailing slash and NFC spellings of the root`` () =
    withTemp (fun root ->
        let real = Path.Combine(root, "Proj")
        Directory.CreateDirectory real |> ignore
        let id = RunGuard.projectId real
        Assert.Equal(32, id.Length)
        Assert.Equal(id, RunGuard.projectId (real + string Path.DirectorySeparatorChar))
        let link = Path.Combine(root, "alias")
        if tryLink link real true then Assert.Equal(id, RunGuard.projectId link)
        if OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() then
            Assert.Equal(id, RunGuard.projectId (Path.Combine(root, "PROJ")))
        if OperatingSystem.IsMacOS() && root.StartsWith("/var/") then
            Assert.Equal(id, RunGuard.projectId ("/private" + real))
        Assert.NotEqual<string>(id, RunGuard.projectId root)
        // a session or run id that is not a plain name has no lock path
        Assert.Equal(None, RunGuard.lockPath real "../x" "r1")
        Assert.Equal(None, RunGuard.lockPath real "s" "..")
        // a link inside the per-user run state is refused
        let state = Path.Combine(root, "st")
        Registry.withStateDirectory state (fun () ->
            Directory.CreateDirectory(Path.Combine(state, "runs")) |> ignore
            let pdir = Path.Combine(state, "runs", id)
            if tryLink pdir (Path.Combine(root, "elsewhere")) true then
                Assert.True(Result.isError (RunGuard.write real (lockOf [] []))))
        ())

[<Fact>]
let ``D2 the lock JSON round-trips`` () =
    let l = { lockOf [ "a"; "b" ] [ "a", "approve" ] with Conditions = [ "c", true ]; Reason = Some "r" }
    Assert.Equal(Some l, RunGuard.ofJson (RunGuard.toJson l))

// ---------------------------------------------------------------------------
// D3: the narrow YAML subset, priority, every edit on its own, lanes without code
// ---------------------------------------------------------------------------

let private subset (text: string) = LaneOverlays.yamlSubsetProblems "x.yml" (Encoding.UTF8.GetBytes text)

[<Fact>]
let ``D3 Q4 Q13 anchors, aliases, merge keys, second documents, duplicate keys, tags, BOM and tabs are refused`` () =
    let ok = "id: a\nextends: pipeline-fast\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review }\n"
    Assert.Empty(subset ok)
    // Q4 the tester's m2: a merge key brings command speckit.implement after the final gate
    let m2 = "id: m2\nextends: pipeline-fast\nx: &b\n  command: speckit.implement\nedits:\n  - insert_after: review-final\n    step:\n      <<: *b\n      id: late-merge\n      type: agent\n      role: infra\n"
    let ps = subset m2
    Assert.Contains(ps, fun p -> p.Contains("merge key <<"))
    Assert.Contains(ps, fun p -> p.Contains("anchor &b"))
    Assert.Contains(ps, fun p -> p.Contains("alias *b"))
    Assert.Contains(ps, fun p -> p.Contains("line "))
    // Q13 the tester's md.yml: a second document that removes review-final
    Assert.Contains(subset (ok + "---\nid: b\nextends: pipeline-fast\nedits:\n  - remove: review-final\n"), fun p -> p.Contains("more than one YAML document"))
    Assert.Contains(subset (ok + "id: again\n"), fun p -> p.Contains("duplicate key 'id'"))
    Assert.Contains(subset "id: !!str a\nextends: x\n", fun p -> p.Contains("explicit tag"))
    Assert.Contains(LaneOverlays.yamlSubsetProblems "x.yml" (Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] (Encoding.UTF8.GetBytes ok)), fun p -> p.Contains("byte-order mark"))
    Assert.Contains(subset "id: a\nedits:\n\t- remove: x\n", fun p -> p.Contains("indented with a tab"))
    Assert.Contains(subset "id: [a\n", fun p -> p.Contains("does not parse at line"))
    // the catalog's lane files and pack overlays are inside the subset
    for l in lanesOf () do
        Assert.Empty(LaneOverlays.fileSubsetProblems l.Lane (Path.Combine(l.SourceDir, "workflow.yml")))
    for po in LaneOverlays.packOverlays (catalog ()) (Directory.GetDirectories(Path.Combine(catalog (), "packs")) |> Array.map Path.GetFileName |> Array.toList) do
        Assert.Empty(LaneOverlays.fileSubsetProblems po.Shown po.File)

[<Fact>]
let ``D3 Q4 a project lane package with a merge key fails the package check`` () =
    withTemp (fun root ->
        let dir = Path.Combine(root, ".agents", "workflows", "pipeline-micro")
        Directory.CreateDirectory dir |> ignore
        let text = (sourceText "micro").Replace("  - id: closeout\n", "  - id: closeout\n    <<: { command: speckit.implement }\n")
        File.WriteAllText(Path.Combine(dir, "workflow.yml"), text)
        let l = { laneOf "micro" with Layer = Lanes.Project; SourceDir = dir }
        let ps = Verify.lanePackageProblems true l
        Assert.Contains(ps, fun p -> p.StartsWith(".agents/workflows/pipeline-micro/workflow.yml") && p.Contains("merge key")))

[<Fact>]
let ``D3 Q3 every overlay edit is checked on its own, also the one that loses the tool's composition`` () =
    withTemp (fun dir ->
        let write (name: string) (text: string) =
            let p = Path.Combine(dir, "pipeline-fast", name)
            Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
            File.WriteAllText(p, text)
            match LaneOverlays.parseOverlay name "pipeline-fast" p with
            | Ok o -> o
            | Error ps -> failwith (String.Join("; ", ps))
        // a-infra (priority 9) is applied first and loses to b-test (priority 8, applied last): the composition is fine,
        // but a-infra's step alone puts an infra step before the final gate
        let a = write "a-infra.yml" "id: a-infra\nextends: pipeline-fast\npriority: 9\nedits:\n  - replace: test\n    step: { id: test, type: agent, role: infra }\n"
        let b = write "b-test.yml" "id: b-test\nextends: pipeline-fast\npriority: 8\nedits:\n  - replace: test\n    step: { id: test, type: agent, role: test }\n"
        let ps = Verify.laneProblems true (yamlOf (sourceText "fast")) [ a; b ]
        Assert.Contains(ps, fun p -> p.StartsWith("a-infra.yml: edit replace test (step 'test') on its own") && p.Contains("role infra"))
        Assert.DoesNotContain(ps, fun p -> p.StartsWith("b-test.yml")))

[<Fact>]
let ``D3 Q5 a lane without code has no infra step`` () =
    let src = sourceText "spike"
    let withPush = src.Replace("  - id: review-spec\n", "  - id: push-spike\n    type: agent\n    role: infra\n\n  - id: review-spec\n")
    Assert.Contains(Verify.laneProblems false (yamlOf withPush) [], fun p -> p.Contains("step 'push-spike' uses role 'infra'") && p.Contains("delivers_code: false"))
    Assert.Empty(Verify.laneProblems false (yamlOf src) [])

[<Fact>]
let ``D3 Q14 remedies name the file that fixes the problem`` () =
    let fast = laneOf "fast"
    Assert.Contains("is your overlay: edit or delete it", Verify.installedRemedy fast [ ".specify/workflows/overlays/pipeline-fast/x.yml" ] ".specify/workflows/overlays/pipeline-fast/x.yml: priority")
    Assert.Contains("caused by the lane's overlay(s)", Verify.installedRemedy fast [ ".specify/workflows/overlays/pipeline-fast/x.yml" ] "step 'x' runs after the final gate")
    Assert.Equal("run reins update to reinstall the lane", Verify.installedRemedy fast [] "installed lane fast differs")
    let proj = { fast with Layer = Lanes.Project; SourceDir = "/p/.agents/workflows/pipeline-fast" }
    Assert.Equal(".agents/workflows/pipeline-fast/workflow.yml", Verify.laneSourceShown proj)
    Assert.Contains("edit or delete .agents/workflows/pipeline-fast/workflow.yml", Verify.laneSourceRemedy proj)

[<Fact>]
let ``Q16 an edited installed lane.yml is a WARN that names the ignored file and update`` () =
    withTemp (fun root ->
        let micro = laneOf "micro"
        let dst = Path.Combine(root, ".specify", "workflows", "pipeline-micro")
        Directory.CreateDirectory dst |> ignore
        File.Copy(Path.Combine(micro.SourceDir, "workflow.yml"), Path.Combine(dst, "workflow.yml"))
        File.WriteAllText(Path.Combine(dst, "lane.yml"), File.ReadAllText(Path.Combine(micro.SourceDir, "lane.yml")).Replace("delivers_code: true", "delivers_code: false"))
        let fs = Verify.v9InstalledFindings root [ micro ]
        Assert.Contains(fs, fun f -> f.Severity = Verify.Warn && f.Message.Contains("lane.yml is ignored") && f.Message.Contains("update restores it")))

// ---------------------------------------------------------------------------
// Paths: Q7 git -z, Q9/Q15 NFC and case, Q10 protected areas, Q6/Q11 links
// ---------------------------------------------------------------------------

[<Fact>]
let ``Q7 git -z status is read raw: non-ASCII, spaces, quotes, newlines, renames`` () =
    let z = String.Join("\000", [ "?? src/café.txt"; " M src/a b.txt"; "?? src/t\"q.txt"; "?? src/new\nline.txt"; "R  src/to.txt"; "src/from.txt"; "?? src/ lead.txt"; "" ])
    Assert.Equal<(string * string) list>(
        [ "??", "src/café.txt"; " M", "src/a b.txt"; "??", "src/t\"q.txt"; "??", "src/new\nline.txt"; "R ", "src/to.txt"; "??", "src/ lead.txt" ],
        Steps.parsePorcelainZ z)
    // the declared NFC name matches the NFD name macOS hands out, and the C-quoted spelling no longer appears
    let nfd = "src/café.txt".Normalize(NormalizationForm.FormD)
    let _, outside = HandoffRules.outOfSetFiles [ "src/café.txt" ] [ nfd ]
    Assert.Empty(outside)
    let _, out2 = HandoffRules.outOfSetFiles [ "src/caf/303/251.txt" ] [ "src/café.txt" ]
    Assert.Equal<string list>([ "src/café.txt" ], out2)

[<Fact>]
let ``Q9 Q15 overlap and the declared set compare NFC and case-insensitively`` () =
    Assert.True(HandoffRules.entriesOverlap "src/café.txt" ("src/café.txt".Normalize(NormalizationForm.FormD)))
    Assert.True(HandoffRules.entriesOverlap "src/a.txt/" "src/a.txt")
    Assert.True(HandoffRules.entriesOverlap "Src/B.TXT" "src/b.txt")
    let _, outside = HandoffRules.outOfSetFiles [ "src/New.txt"; "src/q.txt" ] [ "src/new.txt"; "SRC/Q.txt" ]
    Assert.Empty(outside)
    Assert.True(HandoffRules.declaredMatch "src/lib/" "SRC/Lib/x.txt")
    Assert.True(HandoffRules.declaredMatch "src/*.TXT" "src/a.txt")

[<Fact>]
let ``Q9 an in-project link alias resolves to its real path before the overlap check`` () =
    withTemp (fun root ->
        Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
        File.WriteAllText(Path.Combine(root, "src", "a.txt"), "a")
        if tryLink (Path.Combine(root, "linkdir")) (Path.Combine(root, "src")) true then
            Assert.Equal("src/a.txt", Steps.canonicalEntry root "linkdir/a.txt")
            Assert.Equal("src/**", Steps.canonicalEntry root "linkdir/**")
            Assert.True(HandoffRules.entriesOverlap (Steps.canonicalEntry root "linkdir/a.txt") (Steps.canonicalEntry root "src/a.txt"))
        Assert.Equal("src/a.txt", Steps.canonicalEntry root "src/./a.txt"))

[<Fact>]
let ``Q10 declared files may not name protected areas or the whole project`` () =
    for bad in [ ".git/hooks/pre-commit"; ".git/config"; ".specify/workflows/runs/x"; "_code_agent/x"; "pipeline.manifest.json"
                 ".claude/settings.json"; ".agents/agents/developer.md"; ".github/hooks/h.json"; ".mcp.json"; ".GIT/config"; ".github/**"; ".cursor/" ] do
        Assert.True((HandoffRules.declaredAreaProblem bad).IsSome, bad)
    for bad in [ "*"; "**"; "**/*"; "*.md"; "?" ] do
        Assert.Equal(Some "bare glob", HandoffRules.declaredAreaProblem bad)
    for good in [ "src/a.txt"; "src/**"; "docs/"; ".github/workflows/ci.yml"; "specs/001/spec.md" ] do
        Assert.Equal(None, HandoffRules.declaredAreaProblem good)
    // a tasks handoff that declares one is refused at step done of the tasks step (the tester's attempt 1 values)
    let raw = """{"result":"done","summary":"s","artifacts":[],"modules_loaded":[],"outputs":{"parallel_tasks":[{"id":"T1","title":"t","files":[".git/hooks/pre-commit"]},{"id":"T2","title":"t","files":["**"]}]}}"""
    let card: HandoffRules.CardInfo = { TaskId = None; RequiredOutputs = [ "parallel_tasks" ]; DeclaredFiles = []; Modules = []; KnownModules = None; DeliversCode = true }
    let v = HandoffRules.check raw card (fun _ -> true) 0 []
    Assert.Contains(v.Reasons, fun r -> r.Contains("item 0 (T1) file in the protected area .git/"))
    Assert.Contains(v.Reasons, fun r -> r.Contains("item 1 (T2) a glob with no literal folder"))
    // a step's diff never touches one, whatever its declared set
    let card2 = { card with RequiredOutputs = []; DeclaredFiles = [ "src/a.txt" ] }
    let ok = """{"result":"done","summary":"s","artifacts":[],"modules_loaded":[]}"""
    let v2 = HandoffRules.check ok card2 (fun _ -> true) 0 [ "src/a.txt"; ".git/hooks/pre-commit"; ".specify/workflows/runs/r1/state.json" ]
    Assert.Contains(v2.Reasons, fun r -> r.StartsWith("protected_area_touched: .git/hooks/pre-commit"))
    Assert.DoesNotContain(v2.Reasons, fun r -> r.StartsWith("protected_area_touched: .specify/workflows/runs/"))

[<Fact>]
let ``Q6 Q11 a changed link, a link made in a declared folder, a glob over a link out and a hard link are refused`` () =
    withTemp (fun base' ->
        let root = Path.Combine(base', "p")
        let outside = Path.Combine(base', "sentinel")
        Directory.CreateDirectory(Path.Combine(root, "src", "lib")) |> ignore
        Directory.CreateDirectory outside |> ignore
        File.WriteAllText(Path.Combine(outside, "s.txt"), "s")
        File.WriteAllText(Path.Combine(root, "src", "a.txt"), "a")
        Assert.Empty(Steps.changedPathReasons root [ "src/a.txt"; "src/gone.txt" ])
        // Q6 a: src/la.txt -> ../../sentinel/s.txt, declared as the glob src/l*
        if tryLink (Path.Combine(root, "src", "la.txt")) (Path.Combine(outside, "s.txt")) false then
            Assert.Equal<string list>([ "src/la.txt" ], Steps.declaredLinksOutside root "src/l*")
            Assert.True(Steps.declaredEscapes root "src/l*")
            Assert.False(Steps.declaredEscapes root "src/a*")
            Assert.Contains(Steps.changedPathReasons root [ "src/la.txt" ], fun r -> r.StartsWith("changed_path_is_link: src/la.txt"))
        // Q6 b: a new link inside the declared folder src/lib/
        if tryLink (Path.Combine(root, "src", "lib", "out.txt")) (Path.Combine(outside, "s.txt")) false then
            Assert.Contains("src/lib/out.txt", Steps.declaredLinksOutside root "src/lib/")
            Assert.Contains(Steps.changedPathReasons root [ "src/lib/out.txt" ], fun r -> r.StartsWith("changed_path_is_link"))
        // a write through a linked folder: the path's real location is outside
        if tryLink (Path.Combine(root, "src", "late")) outside true then
            Assert.Contains(Steps.changedPathReasons root [ "src/late/late.txt" ], fun r -> r.StartsWith("changed_path_outside_project: src/late/late.txt"))
        // Q11: an existing hard link to an outside file
        let hl = Path.Combine(root, "src", "hl.txt")
        if tryHardLink hl (Path.Combine(outside, "s.txt")) then
            Assert.Equal(Some 2, PathSafety.hardLinkCount hl)
            Assert.Contains(Steps.changedPathReasons root [ "src/hl.txt" ], fun r -> r.StartsWith("changed_path_hard_link: src/hl.txt"))
        Assert.Equal(Some 1, PathSafety.hardLinkCount (Path.Combine(root, "src", "a.txt"))))

// ---------------------------------------------------------------------------
// Q12: every shipped pwsh script parses
// ---------------------------------------------------------------------------

[<Fact>]
let ``Q12 every shipped .ps1 parses (PowerShell AST)`` () =
    match Tools.resolveExecutable "pwsh" with
    | None -> Console.Error.WriteLine("SKIP Q12 parse test: pwsh is not installed, the .ps1 files were not parsed")
    | Some pwsh ->
        let root = catalog ()
        let files =
            [ for d in [ "scripts"; "core"; "packs" ] do
                  let dir = Path.Combine(root, d)
                  if Directory.Exists dir then yield! Directory.GetFiles(dir, "*.ps1", SearchOption.AllDirectories) ]
        Assert.NotEmpty(files)
        let listFile = Path.Combine(Path.GetTempPath(), "agentic-ps1-" + Guid.NewGuid().ToString("N") + ".txt")
        File.WriteAllLines(listFile, files)
        try
            let script =
                "$bad = 0; foreach ($f in Get-Content -LiteralPath '" + listFile.Replace("'", "''") + "') { $t = $null; $e = $null; "
                + "[void][System.Management.Automation.Language.Parser]::ParseFile($f, [ref]$t, [ref]$e); "
                + "if ($e.Count -gt 0) { $bad++; Write-Output ('PARSE ' + $f + ': ' + $e[0].Message) } }; exit $bad"
            let r = Tools.runArgv pwsh [ "-NoProfile"; "-NonInteractive"; "-Command"; script ] root 120000
            Assert.True((r.ExitCode = Some 0), $"pwsh parse errors: {r.Output}")
        finally
            File.Delete listFile
