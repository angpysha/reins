module Agentic.Tool.Tests.LaneInvariantTests

// Increment D, second fix round: the positive lane invariants I1-I4 (one shared check for verify, apply and step
// next), path safety of declared files (R4, R5, R13) and the other R-items of the retest.

open System
open System.IO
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
    let root = Path.Combine(Path.GetTempPath(), "agentic-inv-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try
        f root
    finally
        try Directory.Delete(root, true) with _ -> ()

/// Symlinks need a privilege on Windows: a test that needs one skips that part when it cannot make one.
let private tryLink (link: string) (target: string) (isDir: bool) : bool =
    try
        Directory.CreateDirectory(Path.GetDirectoryName link) |> ignore
        if isDir then Directory.CreateSymbolicLink(link, target) |> ignore
        else File.CreateSymbolicLink(link, target) |> ignore
        true
    with _ ->
        false

/// The text between `- id: <from>` and `- id: <upto>` (top-level steps of a catalog lane).
let private cut (text: string) (from: string) (upto: string) =
    let t = text.Replace("\r\n", "\n")
    let i = t.IndexOf($"  - id: {from}\n")
    let j = t.IndexOf($"  - id: {upto}\n")
    Assert.True(i >= 0 && j > i, $"{from}..{upto} not found")
    t.Substring(0, i), t.Substring(i, j - i), t.Substring(j)

let private overlay (dir: string) (wf: string) (name: string) (text: string) : LaneOverlays.Overlay =
    let path = Path.Combine(dir, wf, name)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)
    match LaneOverlays.parseOverlay name wf path with
    | Ok o -> o
    | Error ps -> failwith (String.Join("; ", ps))

let private fastProblems (overlays: LaneOverlays.Overlay list) =
    Verify.laneProblems true (yamlOf (sourceText "fast")) overlays

/// A project with the catalog `fast` lane installed (and optionally edited).
let private installFast (root: string) (text: string) =
    let p = Path.Combine(root, ".specify", "workflows", "pipeline-fast", "workflow.yml")
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

// ---------------------------------------------------------------------------
// I3 on the catalog lanes and on hand-made lane shapes
// ---------------------------------------------------------------------------

[<Fact>]
let ``I3 the catalog's five lanes pass the shared lane check`` () =
    let lanes = lanesOf ()
    Assert.Equal(5, lanes.Length)
    for l in lanes do
        let ps = Verify.laneProblems l.DeliversCode (yamlOf (sourceText l.Lane)) []
        Assert.True(ps.IsEmpty, l.Lane + ": " + String.Join("; ", ps))
    for l in lanes |> List.filter (fun l -> l.DeliversCode) do
        let _, g = (Verify.finalGateOf (yamlOf (sourceText l.Lane))).Value
        Assert.Equal(Some(if l.Lane = "micro" then "review-impl" else "review-final"), Lanes.tryScalar g "id")

[<Fact>]
let ``I3 R2 a code lane that loses its final gate fails in every shape (shell, if false, deleted)`` () =
    let text = sourceText "fast"
    let head, final, tail = cut text "review-final" "closeout"
    // b) the final gate becomes a shell step: review-test is now the last gate, and code changes after it
    let asShell = head + "  - id: review-final\n    type: shell\n    run: \"true\"\n\n" + tail
    let ps = Verify.laneProblems true (yamlOf asShell) []
    Assert.Contains(ps, fun p -> p.Contains("runs after the final gate 'review-test'"))
    Assert.Contains(ps, fun p -> p.Contains("comes after the final gate 'review-test'"))
    // c) wrapped in `if: false`
    let indented = final.TrimEnd('\n').Split('\n') |> Array.map (fun l -> if l.Trim() = "" then l else "    " + l) |> String.concat "\n"
    let wrapped = head + "  - id: final-wrap\n    type: if\n    condition: \"{{ false }}\"\n    then:\n" + indented + "\n\n" + tail
    Assert.Contains(Verify.laneProblems true (yamlOf wrapped) [], fun p -> p.Contains("after the final gate 'review-test'"))
    // d) deleted
    Assert.Contains(Verify.laneProblems true (yamlOf (head + tail)) [], fun p -> p.Contains("after the final gate 'review-test'"))
    // a) the same rule applies to a project lane package (apply refuses to install it, step next to start it)
    Assert.NotEmpty(Verify.laneProblems true (yamlOf (head + tail)) [])

[<Fact>]
let ``I3 rules after and before the final gate`` () =
    let lane (extra: string) =
        "inputs:\n  final_verdict: { type: string, default: \"\" }\n"
        + "steps:\n  - { id: specify, type: agent, role: requirements }\n  - { id: implement, type: agent, role: implement }\n"
        + "  - { id: review-final, type: gate, message: m, options: [approve, reject], verdict_input: final_verdict }\n"
        + extra
        + "  - { id: verify, type: shell, run: x }\n  - { id: closeout, type: agent, role: infra }\n"
    Assert.Empty(Verify.laneProblems true (yamlOf (lane "")) [])
    // implement after the final gate (R6 a)
    Assert.Contains(Verify.laneProblems true (yamlOf (lane "  - { id: late, type: agent, role: implement }\n")) [], fun p -> p.Contains("step 'late' (role implement"))
    // a review agent after the final gate
    Assert.Contains(Verify.laneProblems true (yamlOf (lane "  - { id: late, type: agent, role: review }\n")) [], fun p -> p.Contains("step 'late' (type agent, role review) comes after the final gate"))
    // an if container after the final gate, even with only infra inside (h19)
    Assert.Contains(
        Verify.laneProblems true (yamlOf (lane "  - id: push-cond\n    type: if\n    condition: x\n    then:\n      - { id: push, type: agent, role: infra }\n")) [],
        fun p -> p.Contains("step 'push-cond' (type if) comes after the final gate"))
    // infra before the final gate at any depth
    let early = "steps:\n  - { id: implement, type: agent, role: implement }\n  - id: l\n    type: while\n    condition: x\n    steps:\n      - { id: push, type: agent, role: infra }\n  - { id: review-final, type: gate, options: [approve, reject] }\n  - { id: closeout, type: agent, role: infra }\n"
    Assert.Contains(Verify.laneProblems true (yamlOf early) [], fun p -> p.Contains("step 'push' (role infra"))
    // the final gate's on_reject: skip is not a gate
    let skip = "steps:\n  - { id: implement, type: agent, role: implement }\n  - { id: review-final, type: gate, options: [approve, reject], on_reject: skip }\n  - { id: closeout, type: agent, role: infra }\n"
    Assert.Contains(Verify.laneProblems true (yamlOf skip) [], fun p -> p.Contains("on_reject: skip"))

[<Fact>]
let ``I3 R7 R10 roles, commands and the engine's own refusals`` () =
    let one (step: string) (delivers: bool) =
        let gate = "  - { id: review-final, type: gate, options: [approve, reject] }\n  - { id: closeout, type: agent, role: infra }\n"
        Verify.laneProblems delivers (yamlOf ("steps:\n  - { id: implement, type: agent, role: implement }\n" + step + gate)) []
    // R7: the implement command under another role, in a code lane and in a lane without code
    Assert.Contains(one "  - { id: sneaky, type: agent, role: review, command: speckit.implement }\n" true, fun p -> p.Contains("only a role implement step may run it"))
    let spike = "steps:\n  - { id: specify, type: agent, role: requirements }\n  - { id: sneaky2, type: agent, role: review, command: speckit.implement }\n  - { id: review-spec, type: gate, options: [approve, reject] }\n"
    Assert.Contains(Verify.laneProblems false (yamlOf spike) [], fun p -> p.Contains("step 'sneaky2' runs command speckit.implement but the lane has delivers_code: false"))
    // R10: role case, agent without role, gate options the engine refuses
    Assert.Contains(one "  - { id: x, type: agent, role: INFRA }\n" true, fun p -> p.Contains("role 'INFRA', which is not a role of the vocabulary"))
    Assert.Contains(one "  - { id: x, type: agent, agent: devops }\n" true, fun p -> p.Contains("agent step 'x' has no role"))
    Assert.Contains(one "  - { id: g1, type: gate, options: [approve], on_reject: continue }\n" true, fun p -> p.Contains("gate 'g1': on_reject 'continue'"))
    Assert.Contains(one "  - { id: g2, type: gate, options: [approve] }\n" true, fun p -> p.Contains("gate 'g2': on_reject abort but its options have no reject"))
    Assert.Contains(one "  - { id: g3, type: gate, options: [] }\n" true, fun p -> p.Contains("gate 'g3': options must be a non-empty list"))

// ---------------------------------------------------------------------------
// I2 overlays against the base lane (R3, R6, gate keeping)
// ---------------------------------------------------------------------------

[<Fact>]
let ``I2 R3 removing or replacing a container that holds a gate fails`` () =
    withTemp (fun dir ->
        let h6 = overlay dir "pipeline-fast" "h6.yml" "id: h6\nextends: pipeline-fast\nedits:\n  - remove: converge-escalation\n"
        let ps = fastProblems [ h6 ]
        Assert.Contains(ps, fun p -> p.Contains("remove of type if step 'converge-escalation' (it holds gate(s) review-converge)"))
        Assert.Contains(ps, fun p -> p.Contains("gate 'review-converge' of the base lane is not in the composed lane"))
        let h5 = overlay dir "pipeline-fast" "h5.yml" "id: h5\nextends: pipeline-fast\nedits:\n  - replace: converge-escalation\n    step: { id: converge-escalation, type: shell, run: \"true\" }\n"
        let ps5 = fastProblems [ h5 ]
        Assert.Contains(ps5, fun p -> p.Contains("replace of type if step 'converge-escalation'"))
        Assert.Contains(ps5, fun p -> p.Contains("brings step 'converge-escalation' of type shell")))

[<Fact>]
let ``I2 R6 an implement step after the final gate and a shell step before it both fail`` () =
    withTemp (fun dir ->
        let h11 = overlay dir "pipeline-fast" "h11.yml" "id: h11\nextends: pipeline-fast\nedits:\n  - insert_after: review-final\n    step: { id: late-impl, type: agent, role: implement, command: speckit.implement }\n"
        Assert.Contains(fastProblems [ h11 ], fun p -> p.Contains("step 'late-impl' (role implement or command speckit.implement) runs after the final gate 'review-final'"))
        let h2b = overlay dir "pipeline-fast" "h2b.yml" "id: h2b\nextends: pipeline-fast\nedits:\n  - insert_before: review-final\n    step: { id: push-mark, type: shell, run: \"git push\" }\n"
        Assert.Contains(fastProblems [ h2b ], fun p -> p.Contains("brings step 'push-mark' of type shell; an overlay may insert only agent and gate steps"))
        // a gate after the final gate would make an implement step between the two pass: refused
        let late = overlay dir "pipeline-fast" "late.yml" "id: late\nextends: pipeline-fast\nedits:\n  - insert_after: review-final\n    step: { id: late-impl, type: agent, role: implement }\n  - insert_before: closeout\n    step: { id: review-late, type: gate, message: m, options: [approve, reject] }\n"
        Assert.Contains(fastProblems [ late ], fun p -> p.Contains("final gate is 'review-late', not the base lane's final gate 'review-final'")))

[<Fact>]
let ``I2 a legitimate overlay that inserts one agent step mid-lane passes; base agent steps may be replaced`` () =
    withTemp (fun dir ->
        let ok = overlay dir "pipeline-fast" "lint.yml" "id: lint\nextends: pipeline-fast\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review, retry_cap: 2 }\n"
        Assert.Empty(fastProblems [ ok ])
        let swap = overlay dir "pipeline-fast" "swap.yml" "id: swap\nextends: pipeline-fast\nedits:\n  - replace: reanalyze\n    step: { id: reanalyze, type: agent, role: review }\n"
        Assert.Empty(fastProblems [ swap ])
        // a replaced gate in the overlay layer of the same id, options changed: refused
        let weak = overlay dir "pipeline-fast" "weak.yml" "id: weak\nextends: pipeline-fast\nedits:\n  - replace: review-final\n    step: { id: review-final, type: gate, message: m, options: [approve], on_reject: skip }\n"
        let ps = fastProblems [ weak ]
        Assert.Contains(ps, fun p -> p.Contains("replace of gate step 'review-final'"))
        Assert.Contains(ps, fun p -> p.Contains("gate 'review-final' changed")))

[<Fact>]
let ``I2 compose follows the engine: the winning edit of an anchor decides, a remove drops its inserts`` () =
    withTemp (fun dir ->
        let baseRoot = yamlOf "steps:\n  - { id: a, type: agent, role: implement }\n  - { id: b, type: agent, role: review }\n"
        let ids (root: YamlDotNet.RepresentationModel.YamlMappingNode) = LaneOverlays.allIds root
        // priority 5 wins over 10 (applied last): its insert keeps b even though the priority-10 overlay removes it
        let rm = overlay dir "wf" "rm.yml" "id: rm\nextends: wf\npriority: 10\nedits:\n  - remove: b\n"
        let ins = overlay dir "wf" "ins.yml" "id: ins\nextends: wf\npriority: 5\nedits:\n  - insert_after: b\n    step: { id: c, type: agent, role: docs }\n"
        Assert.Equal(5, ins.Priority)
        Assert.Equal<string list>([ "a"; "b"; "c" ], ids (fst (LaneOverlays.compose baseRoot [ rm; ins ])))
        // remove wins: the inserts on that anchor go too
        let rm2 = overlay dir "wf" "rm2.yml" "id: rm2\nextends: wf\npriority: 1\nedits:\n  - remove: b\n"
        Assert.Equal<string list>([ "a" ], ids (fst (LaneOverlays.compose baseRoot [ ins; rm2 ]))))

[<Fact>]
let ``I2 overlays are parsed the way the engine parses them`` () =
    withTemp (fun dir ->
        let write (name: string) (text: string) =
            let p = Path.Combine(dir, "pipeline-fast", name)
            Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
            File.WriteAllText(p, text)
            LaneOverlays.parseOverlay name "pipeline-fast" p
        // h10: a quoted "false" is not a boolean: the engine refuses the overlay
        match write "h10.yml" "id: h10\nextends: pipeline-fast\nenabled: \"false\"\nedits:\n  - remove: review-final\n" with
        | Error ps -> Assert.Contains(ps, fun p -> p.Contains("enabled must be a YAML boolean"))
        | Ok _ -> failwith "h10 parsed"
        // h10b: `no` is YAML 1.1 false: disabled, skipped before validation
        match write "h10b.yml" "id: h10b\nextends: pipeline-fast\nenabled: no\nedits:\n  - remove: review-final\n" with
        | Ok o -> Assert.False(o.Enabled)
        | Error ps -> failwith (String.Join("; ", ps))
        // h18: one edit with two operations
        match write "h18.yml" "id: h18\nextends: pipeline-fast\nedits:\n  - insert_after: converge\n    remove: review-final\n    step: { id: x1, type: agent, role: review }\n" with
        | Error ps -> Assert.Contains(ps, fun p -> p.Contains("more than one operation"))
        | Ok _ -> failwith "h18 parsed"
        // D3 (Q3): a priority that is not a plain decimal integer is refused (PyYAML would read 010, 0x10, 1:30 as
        // other numbers); a plain one and none at all pass
        for bad in [ "high"; "010"; "0x10"; "1:30"; "1_0"; "+5"; "\"5\""; "0"; "1.5"; "-3" ] do
            match write "p.yml" ("id: p\nextends: pipeline-fast\npriority: " + bad + "\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review }\n") with
            | Error ps -> Assert.Contains(ps, fun p -> p.Contains("must be a plain decimal integer"))
            | Ok _ -> failwith $"priority {bad} parsed"
        match write "p.yml" "id: p\nextends: pipeline-fast\npriority: 12\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review }\n" with
        | Ok o -> Assert.Equal(12, o.Priority)
        | Error ps -> failwith (String.Join("; ", ps))
        match write "p.yml" "id: p\nextends: pipeline-fast\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review }\n" with
        | Ok o -> Assert.Equal(10, o.Priority)
        | Error ps -> failwith (String.Join("; ", ps)))

[<Fact>]
let ``I2 R1 an overlay folder that differs in case, names no workflow or holds a mis-named file is a FAIL, never ignored`` () =
    withTemp (fun root ->
        installFast root (sourceText "fast")
        let ovRoot = LaneOverlays.installedOverlayRoot root
        let upper = Path.Combine(ovRoot, "PIPELINE-FAST")
        Directory.CreateDirectory upper |> ignore
        File.WriteAllText(Path.Combine(upper, "h20.yml"), "id: h20-case-dir\nextends: pipeline-fast\nedits:\n  - remove: review-final\n")
        // the engine on a case-insensitive file system reads PIPELINE-FAST for pipeline-fast; the check composes it too
        match Verify.installedLaneProblems root "pipeline-fast" true with
        | Some ps ->
            Assert.Contains(ps, fun p -> p.Contains("differs in case from lane workflow 'pipeline-fast'"))
            Assert.Contains(ps, fun p -> p.Contains("remove of gate step 'review-final'"))
        | None -> failwith "not installed"
        let fast = laneOf "fast"
        Assert.Contains(Verify.v9InstalledFindings root [ fast ], fun f -> f.Severity = Verify.Fail && f.Message.Contains("differs in case"))
        // a folder that names no workflow, and an upper-case extension the engine does not read
        Directory.Delete(upper, true)
        let typo = Path.Combine(ovRoot, "pipline-fast")
        Directory.CreateDirectory typo |> ignore
        File.WriteAllText(Path.Combine(typo, "x.yml"), "id: x\nextends: pipline-fast\nedits:\n  - remove: review-final\n")
        let exact = Path.Combine(ovRoot, "pipeline-fast")
        Directory.CreateDirectory exact |> ignore
        File.WriteAllText(Path.Combine(exact, "y.YML"), "id: y\nextends: pipeline-fast\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review }\n")
        let fs = Verify.v9InstalledFindings root [ fast ] |> List.filter (fun f -> f.Severity = Verify.Fail) |> List.map (fun f -> f.Message)
        Assert.Contains(fs, fun m -> m.Contains("overlays/pipline-fast/ is not the id of an installed workflow"))
        Assert.Contains(fs, fun m -> m.Contains("y.YML: the engine reads only files ending in lowercase .yml")))

// ---------------------------------------------------------------------------
// I1 installed catalog lanes are tool-owned; I4 project lane packages
// ---------------------------------------------------------------------------

[<Fact>]
let ``I1 an installed catalog lane that differs from the catalog fails; line endings do not count`` () =
    withTemp (fun root ->
        let fast = laneOf "fast"
        let text = sourceText "fast"
        installFast root (text.Replace("\n", "\r\n"))
        Assert.Equal(Some [], Verify.installedLaneCheck root [ fast ] fast)
        // E17 class: any hand edit, here one that keeps every lane rule
        installFast root (text.Replace("Approve fast-lane delivery.", "ok"))
        match Verify.installedLaneCheck root [ fast ] fast with
        | Some ps -> Assert.Contains("installed lane fast differs from the catalog; run `agentic-tool update`", ps)
        | None -> failwith "not installed"
        Assert.Contains(Verify.v9InstalledFindings root [ fast ], fun f -> f.Severity = Verify.Fail && f.Message = Verify.differsFromCatalog "fast")
        // R2 b-d on the installed copy: I1 and I3 both refuse
        let head, _, tail = cut text "review-final" "closeout"
        installFast root (head + tail)
        match Verify.installedLaneCheck root [ fast ] fast with
        | Some ps ->
            Assert.Contains(Verify.differsFromCatalog "fast", ps)
            Assert.Contains(ps, fun p -> p.Contains("after the final gate 'review-test'"))
        | None -> failwith "not installed")

[<Fact>]
let ``I4 a project lane package that overrides a catalog lane id is checked like any lane; an orphan copy is reported`` () =
    withTemp (fun root ->
        let text = sourceText "fast"
        let head, _, tail = cut text "review-final" "closeout"
        let pkg = Path.Combine(root, ".agents", "workflows", "pipeline-fast")
        Directory.CreateDirectory pkg |> ignore
        File.Copy(Path.Combine((laneOf "fast").SourceDir, "lane.yml"), Path.Combine(pkg, "lane.yml"))
        File.WriteAllText(Path.Combine(pkg, "workflow.yml"), head + tail)
        let d = Lanes.discover (catalog ()) [] (Some root)
        let fast = d.Lanes |> List.find (fun l -> l.Lane = "fast")
        Assert.Equal(Lanes.Project, fast.Layer)
        let fs = Verify.v9Findings d.Lanes
        Assert.Contains(fs, fun f -> f.Severity = Verify.Fail && f.Message.Contains("fast/workflow.yml") && f.Message.Contains("after the final gate 'review-test'"))
        // installed as it was: step next's check reads the package source too
        installFast root (head + tail)
        match Verify.installedLaneCheck root d.Lanes fast with
        | Some ps -> Assert.Contains(ps, fun p -> p.StartsWith(".agents/workflows/pipeline-fast/workflow.yml:"))
        | None -> failwith "not installed"
        // R16: a lane copy that is no resolved lane
        let orphan = Path.Combine(root, ".specify", "workflows", "pipeline-mylane")
        Directory.CreateDirectory orphan |> ignore
        File.WriteAllText(Path.Combine(orphan, "workflow.yml"), "steps: []\n")
        File.WriteAllText(Path.Combine(orphan, "lane.yml"), "lane: mylane\n")
        Assert.Equal<string list>([ "pipeline-mylane" ], Verify.orphanLaneFolders root d.Lanes)
        Assert.Contains(Verify.v9InstalledFindings root d.Lanes, fun f -> f.Severity = Verify.Warn && f.Message.Contains("pipeline-mylane")))

// ---------------------------------------------------------------------------
// Paths in handoffs (R4, R5, R13)
// ---------------------------------------------------------------------------

[<Fact>]
let ``R13 R5 lexical file rules: aliases, variables, URLs, encodings and format characters are refused`` () =
    for bad in [ "src/a.txt "; " src/a.txt"; "src/a."; "src./a.txt"; "src /a.txt"; "$HOME/x"; "file:///etc/passwd"; "src/%2e%2e/x"; "src/a:b" ] do
        Assert.Equal(Some "alias", HandoffRules.fileEntryProblem bad)
    Assert.Equal(Some "format character", HandoffRules.fileEntryProblem "src/‮a.txt")
    Assert.Equal(Some "format character", HandoffRules.fileEntryProblem "src/‎a.txt")
    for ok in [ "src/a.txt"; "src/./a.txt"; "./src//a.txt"; "src/"; "src/**/*.fs"; ".github/x.yml" ] do
        Assert.Equal(None, HandoffRules.fileEntryProblem ok)
    Assert.Equal("src/a.txt", HandoffRules.normalizePath "./src/./a.txt")
    Assert.Equal("src/a.txt", HandoffRules.normalizePath "src//a.txt")
    Assert.Equal("src/", HandoffRules.normalizePath "src\\")

[<Fact>]
let ``R5 overlap holds every path variant of one file, case-insensitively`` () =
    let variants = [ "src/a.txt"; "src/./a.txt"; "SRC/A.txt"; "src//a.txt" ]
    for a in variants do
        for b in variants do
            Assert.True(HandoffRules.entriesOverlap a b, $"{a} vs {b}")
    Assert.True(HandoffRules.entriesOverlap "SRC/**/*.TXT" "src/x/a.txt")
    let cards: Steps.BatchCard list =
        variants |> List.mapi (fun i f -> { Key = $"k{i}"; TaskId = $"T{i + 1}"; Files = [ f ]; Out = false })
    let chosen, held = Steps.serializeBatch cards
    Assert.Equal(1, chosen.Length)
    Assert.Equal(3, held.Length)

[<Fact>]
let ``R13 task ids start with a letter or digit; titles refuse format characters`` () =
    for bad in [ "."; ".."; "-"; "-x"; ".x" ] do
        Assert.False(HandoffRules.taskIdPattern.IsMatch bad, bad)
    for ok in [ "T1"; "1"; "a.b-c_d" ] do
        Assert.True(HandoffRules.taskIdPattern.IsMatch ok, ok)
    let json = """[{"id":"T1","title":"x‮y","files":["src/a.txt"]},{"id":"..","title":"t","files":["src/b.txt"]}]"""
    let rs = HandoffRules.typedOutputReasons "parallel_tasks" HandoffRules.TaskList true (JsonNode.Parse json)
    Assert.Contains(rs, fun r -> r.Contains("title has a Unicode format or bidi character"))
    Assert.Contains(rs, fun r -> r.Contains("item 1 id must match"))

[<Fact>]
let ``R4 a declared file or artifact that leaves the project through a link is refused`` () =
    withTemp (fun root ->
        let proj = Path.Combine(root, "proj")
        let outside = Path.Combine(root, "sentinel")
        Directory.CreateDirectory(Path.Combine(proj, "src")) |> ignore
        Directory.CreateDirectory outside |> ignore
        if tryLink (Path.Combine(proj, "linkout")) outside true then
            Assert.True(PathSafety.escapesProject proj "linkout/x.txt")
            Assert.True(PathSafety.escapesProject proj "linkout/")
            Assert.True(PathSafety.escapesProject proj "linkout/**/*.fs")
            Assert.True(PathSafety.escapesProject proj "./linkout//x.txt")
            Assert.False(PathSafety.escapesProject proj "src/a.txt")
            Assert.False(PathSafety.escapesProject proj "**/*.fs")
            // a link inside the project that stays inside is fine
            if tryLink (Path.Combine(proj, "srclink")) (Path.Combine(proj, "src")) true then
                Assert.False(PathSafety.escapesProject proj "srclink/a.txt")
            let escapes = PathSafety.escapesProject proj
            let handoff = """{"result":"done","summary":"s","artifacts":["src","linkout/x.txt"],"modules_loaded":[],"outputs":{"parallel_tasks":[{"id":"T1","title":"t","files":["linkout/x.txt"]}]}}"""
            let card: HandoffRules.CardInfo =
                { TaskId = None; RequiredOutputs = [ "parallel_tasks" ]; DeclaredFiles = [ "linkout/" ]; Modules = []; KnownModules = None; DeliversCode = true }
            let v = HandoffRules.checkWith escapes handoff card (fun _ -> true) 0 []
            Assert.Contains(v.Reasons, fun r -> r = "invalid_field: artifacts: linkout/x.txt (file outside the project (through a link))")
            Assert.Contains(v.Reasons, fun r -> r.Contains("item 0 (T1) file outside the project (through a link): linkout/x.txt"))
            Assert.Contains(v.Reasons, fun r -> r.StartsWith("declared_file_outside_project: linkout/"))
            // the pure check (no file system) does not see it
            Assert.DoesNotContain((HandoffRules.check handoff card (fun _ -> true) 0 []).Reasons, fun r -> r.Contains("through a link")))

// ---------------------------------------------------------------------------
// R9, R11, R12, R14, R15
// ---------------------------------------------------------------------------

[<Fact>]
let ``R9 a project agent without roles is a WARN treated as roles []; a catalog agent without roles still FAILs`` () =
    withTemp (fun root ->
        let cat = Path.Combine(root, "cat")
        let proj = Path.Combine(root, "proj")
        Directory.CreateDirectory(Path.Combine(cat, "core", "agents")) |> ignore
        Directory.CreateDirectory(Path.Combine(proj, ".agents", "agents")) |> ignore
        File.WriteAllText(Path.Combine(cat, "core", "agents", "tester.md"), "---\nname: tester\n---\nbody\n")
        File.WriteAllText(Path.Combine(proj, ".agents", "agents", "my-agent.md"), "---\nname: my-agent\n---\nbody\n")
        let agents, errors = Roles.discoverAgents cat [] (Some proj) None []
        let mine = agents |> List.find (fun a -> a.Name = "my-agent")
        Assert.Equal(Some [], mine.Roles)
        let warn = errors |> List.find (fun e -> e.Contains("'my-agent'"))
        Assert.StartsWith("roles_default:", warn)
        Assert.Contains(".agents/agents/my-agent.md", warn)
        Assert.Equal("V3warn", Verify.classify warn)
        let fail = errors |> List.find (fun e -> e.Contains("'tester'"))
        Assert.Equal("V3", Verify.classify fail))

[<Fact>]
let ``R11 a dispatched run whose lane host changed moves to the new host`` () =
    let run: Runs.Run =
        { Key = "specify"; Session = "s"; EngineRunId = Some "e"; StepId = "specify"; TaskId = None; Role = "requirements"
          Agent = "ba-analyst"; AgentLayer = "core"; Isolation = "headless-session"; Host = "copilot"; State = RunState.Dispatched
          Attempt = 1; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; StartTier = Escalation.Strong; Model = None
          Refusals = 0; Escalations = []; StoppedForHuman = false; OpenedAt = "t"; DispatchedAt = Some "t"; ClosedAt = None
          Result = None; Artifacts = []; ModulesLoaded = []; GateOutcome = None; Error = None; Degraded = false; DegradedTools = []
          Overrides = []; Extra = JsonObject() }
    match Steps.hostMove run "claude" with
    | Some moved ->
        Assert.Equal("claude", moved.Host)
        Assert.Equal(HostAdapters.nativeSubagent, moved.Isolation)
        Assert.Equal(RunState.Dispatched, moved.State)
        Assert.Equal(1, moved.Attempt)
    | None -> failwith "no move"
    Assert.Equal(None, Steps.hostMove run "copilot")
    Assert.Equal(None, Steps.hostMove run " CoPilot ")

[<Fact>]
let ``R12 copilot --add-dir is a review item, cursor -f a bypass, -f elsewhere is not`` () =
    let hits host args = HostAdapters.bypassHitsFor host args |> List.map (fun h -> h.Shown, h.Certain)
    Assert.Equal<(string * bool) list>([ "--add-dir /", false ], hits "copilot" [ "--add-dir"; "/" ])
    Assert.Equal<(string * bool) list>([ "-f", true ], hits "cursor" [ "-f" ])
    Assert.Equal<(string * bool) list>([ "--force", true ], hits "cursor" [ "--force" ])
    Assert.Empty(hits "opencode" [ "-f"; "notes.md" ])
    Assert.Equal<(string * bool) list>([ "--allowedTools Bash", false ], hits "claude" [ "--allowedTools"; "Bash" ])

[<Fact>]
let ``R14 a lane_host that is not a string is refused, null and a string are not`` () =
    let manifest (json: string) = Some(JsonNode.Parse(json).AsObject())
    match HostAdapters.chooseLaneHostFor (manifest """{"orchestration":{"lane_host":5}}""") [ "claude" ] with
    | Error msg -> Assert.Contains("must be a host name (a string), not 5", msg)
    | Ok _ -> failwith "accepted"
    Assert.True(Result.isOk (HostAdapters.chooseLaneHostFor (manifest """{"orchestration":{"lane_host":null}}""") [ "claude" ]))
    Assert.True(Result.isOk (HostAdapters.chooseLaneHostFor (manifest """{"orchestration":{"lane_host":"claude"}}""") [ "claude" ]))
    Assert.Contains(Verify.hostFindings (manifest """{"orchestration":{"lane_host":[1]}}""") [ "claude" ], fun f -> f.Severity = Verify.Warn && f.Message.Contains("lane_host must be"))

[<Fact>]
let ``R15 a managed host link that resolves outside FAILs; a user's folder link is kept`` () =
    withTemp (fun root ->
        let orig = Path.Combine(root, "orig")
        let proj = Path.Combine(root, "copy")
        Directory.CreateDirectory(Path.Combine(orig, ".agents", "agents")) |> ignore
        File.WriteAllText(Path.Combine(orig, ".agents", "agents", "tester.md"), "x")
        Directory.CreateDirectory(Path.Combine(proj, ".claude", "agents")) |> ignore
        if tryLink (Path.Combine(proj, ".claude", "agents", "tester.md")) (Path.Combine(orig, ".agents", "agents", "tester.md")) false then
            let fs = Verify.hostLinkFindings proj
            Assert.Contains(fs, fun f -> f.Severity = Verify.Fail && f.Message.StartsWith(".claude/agents/tester.md ->"))
            File.Delete(Path.Combine(proj, ".claude", "agents", "tester.md"))
        // a user-made whole-folder link `.claude/agents -> <elsewhere>` is never deleted
        Directory.Delete(Path.Combine(proj, ".claude", "agents"))
        Directory.CreateDirectory(Path.Combine(orig, ".claude", "agents")) |> ignore
        if tryLink (Path.Combine(proj, ".claude", "agents")) (Path.Combine(orig, ".claude", "agents")) true then
            let warns = ResizeArray<string>()
            let fixes = PathSafety.repairLinks proj (fun _ _ -> true) warns.Add
            Assert.Empty(fixes)
            Assert.True(PathSafety.isLink (Path.Combine(proj, ".claude", "agents")))
            Assert.Contains(warns, fun w -> w.Contains("kept user link .claude/agents")))

[<Fact>]
let ``T020 the review gate of short, fast and full is the final gate, reads the verdict file and cannot be skipped; spike and micro have none`` () =
    for id in [ "short"; "fast"; "full" ] do
        let text = sourceText id
        let root = yamlOf text
        Assert.Empty(Verify.reviewGateProblems root)
        let _, g = (Verify.finalGateOf root).Value
        Assert.Equal(Some "review-final", Lanes.tryScalar g "id")
        Assert.Equal(Some "review", Lanes.tryScalar g "verdict_file")
        // a lane that stops reading the verdict file is refused, in the real workflow text
        let weak = text.Replace("verdict_file: review", "verdict_file: other")
        Assert.NotEqual<string>(text, weak)
        Assert.Contains(Verify.reviewGateProblems (yamlOf weak), fun p -> p.Contains("does not read the verdict file"))
    for id in [ "spike"; "micro" ] do
        Assert.DoesNotContain("verdict_file: review", sourceText id)
