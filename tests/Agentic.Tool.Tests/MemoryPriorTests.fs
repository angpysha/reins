module Agentic.Tool.Tests.MemoryPriorTests

// Spec 016 increment E: the prior-work check (T032-T036). Fixtures are temp folders; the real catalog is read for lane files.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private now = DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc)

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-pw-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root finally try Directory.Delete(root, true) with _ -> ()

let private write (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

/// A project with one completed feature: spec (with a Status line) and a tasks file with every task done.
let private project (root: string) =
    write root "pipeline.manifest.json" "{}"
    write root "specs/001-invoice-export/spec.md" "# Invoice export\n\n**Status**: Complete\n\n## Overview\n\nA customer exports invoices as PDF files and downloads them.\n"
    write root "specs/001-invoice-export/tasks.md" "# Tasks\n\n- [x] T001 Render the invoice\n- [x] T002 Download button\n"
    write root "specs/002-login/spec.md" "# Login\n\n## Overview\n\nA user signs in with a password.\n"

let private catalog () = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()

// ---------------------------------------------------------------------------
// T032: the check, the brief block, the card
// ---------------------------------------------------------------------------

[<Fact>]
let ``T032 a request that matches a completed spec lists it with path, date and status`` () =
    withTemp (fun root ->
        project root
        let check = MemoryPrior.run root "s1" [ "let customers download their invoices as PDF files" ]
        Assert.Contains(check.Shown, fun s -> s.Path = "specs/001-invoice-export/spec.md" && s.Status = "Complete" && s.Date <> "" && s.Date <> "-")
        let text, shown = MemoryPrior.block check 2000
        Assert.Contains("specs/001-invoice-export/spec.md", text)
        Assert.Contains("status=Complete", text)
        Assert.Contains("prior_work_stop", text)
        Assert.NotEmpty shown
        // one hit per path, and a spec with no Status line shows its task progress
        let tasks = MemoryPrior.run root "s1" [ "invoice PDF download render" ]
        Assert.Equal(tasks.Shown.Length, (tasks.Shown |> List.distinctBy (fun s -> s.Path)).Length))

// First end-to-end run (014 E2 tails): after a refused attempt that wrote the spec, the retry's brief listed that spec as prior work,
// and a requirements agent could judge its own output "duplicate" and stop the lane.
[<Fact>]
let ``a retry never lists the files the step itself wrote in an earlier attempt`` () =
    withTemp (fun root ->
        project root
        write root "specs/003-invoice-pdf/spec.md" "# Invoice PDF\n\n## Overview\n\nA customer downloads invoices as PDF files.\n"
        let request = [ "let customers download their invoices as PDF files" ]
        let first = MemoryPrior.run root "s1" request
        Assert.Contains(first.Shown, fun s -> s.Path = "specs/003-invoice-pdf/spec.md")
        let retry = MemoryPrior.runExcluding root "s1" request [ "specs/003-invoice-pdf/spec.md" ]
        Assert.DoesNotContain(retry.Shown, fun s -> s.Path = "specs/003-invoice-pdf/spec.md")
        // other prior work stays, and a path spelled with ./ or a backslash is the same path
        Assert.Contains(retry.Shown, fun s -> s.Path = "specs/001-invoice-export/spec.md")
        let spelled = MemoryPrior.runExcluding root "s1" request [ ".\\specs\\003-invoice-pdf\\spec.md" ]
        Assert.DoesNotContain(spelled.Shown, fun s -> s.Path = "specs/003-invoice-pdf/spec.md"))

[<Fact>]
let ``T032 a request with no match says so`` () =
    withTemp (fun root ->
        project root
        let check = MemoryPrior.run root "s1" [ "zyxwv qwertyuiop" ]
        Assert.Empty check.Shown
        let text, shown = MemoryPrior.block check 2000
        Assert.Contains("none found", text)
        Assert.Contains("prior_work = []", text)
        Assert.Empty shown)

[<Fact>]
let ``T032 hits that do not fit the brief budget are dropped, lowest ranked first, and the card stores only the shown`` () =
    withTemp (fun root ->
        project root
        let check = MemoryPrior.run root "s1" [ "invoice login password PDF user customer" ]
        Assert.True(check.Shown.Length >= 2)
        let room = [ 1..3000 ] |> List.tryFind (fun r -> (snd (MemoryPrior.block check r)).Length = 1)
        Assert.True(room.IsSome, "a budget that fits exactly one hit")
        let small, shown = MemoryPrior.block check room.Value
        Assert.Equal(1, shown.Length)
        Assert.Equal(check.Shown.Head.Path, shown.Head.Path)
        Assert.Contains("more not listed", small)
        let card = JsonObject()
        MemoryPrior.putOnCard card check shown
        Assert.Equal<string list>(shown |> List.map (fun s -> s.Path), (MemoryPrior.shownOnCard card).Value |> List.map (fun s -> s.Path)))

[<Fact>]
let ``T032 the request may be a path to a file in the project`` () =
    withTemp (fun root ->
        project root
        write root "request.md" "Customers want to download invoices as PDF files."
        let q = MemoryPrior.queryOf root [ "request.md" ]
        Assert.Contains("invoices", q)
        Assert.Equal("plain words", MemoryPrior.queryOf root [ "plain words" ]))

[<Fact>]
let ``T032 the session's own handoffs are not prior work`` () =
    withTemp (fun root ->
        project root
        write root "_code_agent/s1/session-handoff.json" """{"summary":"customers download invoices as PDF files"}"""
        let check = MemoryPrior.run root "s1" [ "customers download invoices as PDF files" ]
        Assert.DoesNotContain(check.Shown, fun s -> s.Path.StartsWith "_code_agent/s1/"))

// ---------------------------------------------------------------------------
// T033: prior_work[] in the handoff
// ---------------------------------------------------------------------------

let private card required : HandoffRules.CardInfo =
    { TaskId = None; RequiredOutputs = required; DeclaredFiles = []; Modules = []; KnownModules = None; DeliversCode = false }

let private handoff (outputs: string) =
    $"""{{ "result": "done", "summary": "ok", "artifacts": [], "modules_loaded": [], "outputs": {outputs} }}"""

let private reasons (shown: string list) (outputs: string) (changed: string list) =
    (HandoffRules.checkWithPrior (Some shown) (fun _ -> false) (handoff outputs) (card [ "prior_work"; "prior_work_stop" ]) (fun _ -> true) 5000 changed).Reasons

let private shown2 = [ "specs/001/spec.md"; "docs/adr/0001.md" ]

[<Fact>]
let ``T033 a valid handoff has zero reasons, also when a verdict is duplicate and the lane stops`` () =
    Assert.Empty(reasons shown2 """{ "prior_work": [ {"path":"specs/001/spec.md","verdict":"unrelated","reason":"Different area."}, {"path":"docs/adr/0001.md","verdict":"extends","reason":"Builds on it."} ], "prior_work_stop": false }""" [])
    Assert.Empty(reasons shown2 """{ "prior_work": [ {"path":"specs/001/spec.md","verdict":"duplicate","reason":"Same export, other words."}, {"path":"docs/adr/0001.md","verdict":"unrelated","reason":"n/a"} ], "prior_work_stop": true }""" [])
    // no hit shown: an empty list is the whole answer
    Assert.Empty(reasons [] """{ "prior_work": [], "prior_work_stop": false }""" [])

[<Fact>]
let ``T033 a shown hit with no item is refused and named`` () =
    let r = reasons shown2 """{ "prior_work": [ {"path":"specs/001/spec.md","verdict":"unrelated","reason":"x"} ], "prior_work_stop": false }""" []
    Assert.Equal<string list>([ "prior_work_missing: docs/adr/0001.md (a hit shown in the brief has no item in prior_work)" ], r)

[<Fact>]
let ``T033 a verdict outside the four is refused`` () =
    let r = reasons [ "a.md" ] """{ "prior_work": [ {"path":"a.md","verdict":"similar","reason":"x"} ], "prior_work_stop": false }""" []
    Assert.Contains(r, fun x -> x.Contains "verdict 'similar' is not duplicate | extends | conflicts | unrelated")

[<Theory>]
[<InlineData("\"reason\":\"\"")>]
[<InlineData("\"reason\":\"   \"")>]
[<InlineData("\"other\":1")>]
let ``T033 an empty or missing reason is refused`` (reasonField: string) =
    let r = reasons [ "a.md" ] ($"""{{ "prior_work": [ {{"path":"a.md","verdict":"unrelated",{reasonField}}} ], "prior_work_stop": false }}""") []
    Assert.Contains(r, fun x -> x.Contains "reason")

[<Fact>]
let ``T033 prior_work_stop must match the verdicts, and a stopping handoff writes no spec`` () =
    let dup = """{ "prior_work": [ {"path":"a.md","verdict":"conflicts","reason":"Contradicts the ADR."} ], "prior_work_stop": false }"""
    Assert.Contains(reasons [ "a.md" ] dup [], fun x -> x.StartsWith "prior_work_stop_mismatch")
    let ok = """{ "prior_work": [ {"path":"a.md","verdict":"unrelated","reason":"x"} ], "prior_work_stop": true }"""
    Assert.Contains(reasons [ "a.md" ] ok [], fun x -> x.StartsWith "prior_work_stop_mismatch")
    let stop = """{ "prior_work": [ {"path":"a.md","verdict":"duplicate","reason":"Same."} ], "prior_work_stop": true }"""
    Assert.Contains(reasons [ "a.md" ] stop [ "specs/003-x/spec.md" ], fun x -> x.StartsWith "prior_work_stop_wrote_spec: specs/003-x/spec.md")
    Assert.Empty(reasons [ "a.md" ] stop [ "notes.md" ])

[<Fact>]
let ``T033 an item for a hit that was not shown, and a repeated item, are refused`` () =
    let r = reasons [ "a.md" ] """{ "prior_work": [ {"path":"a.md","verdict":"unrelated","reason":"x"}, {"path":"a.md","verdict":"unrelated","reason":"x"}, {"path":"z.md","verdict":"unrelated","reason":"x"} ], "prior_work_stop": false }""" []
    Assert.Contains(r, fun x -> x.StartsWith "prior_work_unknown_hit: z.md")
    Assert.Contains(r, fun x -> x.StartsWith "prior_work_duplicate_item: a.md")

[<Fact>]
let ``T033 prior_work missing or not a list is refused; a card without the output is untouched`` () =
    let missing = (HandoffRules.checkWithPrior (Some [ "a.md" ]) (fun _ -> false) (handoff """{ "prior_work_stop": false }""") (card [ "prior_work"; "prior_work_stop" ]) (fun _ -> true) 5000 []).Reasons
    Assert.Equal<string list>([ "missing_output: prior_work" ], missing)
    Assert.Contains(reasons [] """{ "prior_work": "none", "prior_work_stop": false }""" [], fun x -> x.Contains "not a list")
    Assert.Empty((HandoffRules.checkWith (fun _ -> false) (handoff "{}") (card []) (fun _ -> true) 5000 []).Reasons)

// ---------------------------------------------------------------------------
// T034, T035: the gate, the answer, the decision entry
// ---------------------------------------------------------------------------

/// A session whose requirements run was issued with `shown` and answered with a handoff judging `verdict`.
let private session (root: string) (verdict: string) =
    let dir = "_code_agent/s1/runs/specify"
    let card = JsonObject()
    MemoryPrior.putOnCard card { Shown = []; Candidates = [ "fulltext", 3 ]; Leads = []; LeadsNote = None } [ { Source = "spec"; Path = "specs/001-invoice-export/spec.md"; Heading = "Overview"; Date = "2026-12-01"; Status = "Complete" } ]
    write root (dir + "/card.json") (card.ToJsonString())
    write root (dir + "/handoff.json") (handoff $"""{{ "prior_work": [ {{"path":"specs/001-invoice-export/spec.md","verdict":"{verdict}","reason":"Same export."}} ], "prior_work_stop": true }}""")

let private answer (root: string) (a: string) =
    let o = new StringWriter()
    let e = new StringWriter()
    let c = MemoryPrior.runAnswer root now o e "s1" a
    c, o.ToString(), e.ToString()

[<Fact>]
let ``T034 the gate needs the human's answer: none and stop refuse approve, extend and proceed pass, reject always passes`` () =
    withTemp (fun root ->
        project root
        session root "duplicate"
        let g: Steps.GateInfo = { Message = "m"; Options = [ "approve"; "reject" ]; VerdictInput = Some "prior_work_verdict"; ShowFile = None; VerdictFile = Some "prior_work" }
        let refuse (a: string) = Steps.reviewGateVerdictRefusal g None a root "s1" "prior-work"
        Assert.Contains("no answer file", (refuse "approve").Value)
        Assert.Equal(None, refuse "reject")
        Assert.Equal(0, (let c, _, _ = answer root "stop" in c))
        Assert.Contains("answered stop", (refuse "approve").Value)
        Assert.Equal(None, refuse "reject")
        Assert.Equal(0, (let c, _, _ = answer root "extend" in c))
        Assert.Equal(None, refuse "approve")
        Assert.Equal(0, (let c, _, _ = answer root "proceed" in c))
        Assert.Equal(None, refuse "approve")
        // an answer already in the ledger is not asked again
        Assert.Equal(None, Steps.reviewGateVerdictRefusal g (Some "approve") "approve" root "s1" "prior-work"))

[<Fact>]
let ``T034 a garbage answer file is no answer`` () =
    withTemp (fun root ->
        project root
        write root "_code_agent/s1/prior-work/answer.json" """{"answer":"maybe"}"""
        Assert.Equal(None, MemoryPrior.readAnswer root "s1")
        write root "_code_agent/s1/prior-work/answer.json" "not json"
        Assert.Equal(None, MemoryPrior.readAnswer root "s1"))

[<Theory>]
[<InlineData("stop")>]
[<InlineData("extend")>]
[<InlineData("proceed")>]
let ``T035 each answer writes a decision entry that cites the earlier work, with provenance`` (a: string) =
    withTemp (fun root ->
        project root
        session root "duplicate"
        let c, out, _ = answer root a
        Assert.Equal(0, c)
        Assert.Contains("prior-work answer " + a, out)
        let entries = fst (Memory.loadAll root)
        let e = entries |> List.find (fun e -> Memory.field "id" e = $"prior-work-20261217120000-{a}")
        Assert.Equal("decision", Memory.field "type" e)
        Assert.Equal("accepted", Memory.field "state" e)
        Assert.Equal("human", Memory.field "origin" e)
        Assert.Equal("human", Memory.field "author" e)
        Assert.Equal("s1", Memory.field "session" e)
        Assert.Equal("2026-12-17", Memory.field "date" e)
        Assert.Equal("specs/001-invoice-export/spec.md", Memory.field "cites" e)
        Assert.Contains("specs/001-invoice-export/spec.md", e.Body)
        let rec' = (MemoryPrior.readAnswer root "s1").Value
        Assert.Equal(a, rec'.Answer)
        Assert.Equal("cli", rec'.Source)
        Assert.Equal(Memory.id e, rec'.Entry)
        Assert.Equal<string list>([ "specs/001-invoice-export/spec.md" ], rec'.Cited)
        // the entry is found by recall
        let hits = Memory.recallSources root None (Some "s1") true (Some [ "entry" ]) "prior-work check invoice" None None false 5
        Assert.NotEmpty hits)

[<Fact>]
let ``T035 a bad answer, a missing session and a session with no check write nothing`` () =
    withTemp (fun root ->
        project root
        session root "duplicate"
        let c, _, e = answer root "maybe"
        Assert.Equal(1, c)
        Assert.Contains("not an answer", e)
        Assert.False(File.Exists(MemoryPrior.answerPath root "s1"))
        let o, er = new StringWriter(), new StringWriter()
        Assert.Equal(1, MemoryPrior.runAnswer root now o er "nope" "stop")
        Directory.CreateDirectory(Path.Combine(root, "_code_agent/s2")) |> ignore
        Assert.Equal(1, MemoryPrior.runAnswer root now o er "s2" "stop")
        Assert.Contains("nothing to answer", er.ToString())
        Assert.Empty(fst (Memory.loadAll root)))

[<Fact>]
let ``T034 the gate card shows the earlier work with date and status`` () =
    withTemp (fun root ->
        project root
        session root "duplicate"
        let m = MemoryPrior.gateMessage root "s1"
        Assert.Contains("specs/001-invoice-export/spec.md (date 2026-12-01, status Complete)", m)
        Assert.Contains("reins prior-work answer s1 stop|extend|proceed", m))

[<Fact>]
let ``T034 reins prior-work answer is blocked from an agent's Bash in any spelling`` () =
    for c in [ "reins prior-work answer s1 proceed"; "dotnet Agentic.Tool.dll prior-work answer s1 stop"; "/usr/bin/reins prior-work answer s1 extend --target x"; "echo hi && reins prior-work answer s1 stop"
               "reins 'prior-work' 'answer' s1 stop" ] do
        Assert.True(Secrets.runsPriorWorkAnswer c, c)
    for c in [ "reins prior-work"; "reins recall prior work"; "reins step next s1"; "echo prior-work answer" ] do
        Assert.False(Secrets.runsPriorWorkAnswer c, c)

// ---------------------------------------------------------------------------
// T034: the lanes (Q-P10: short, fast, full only)
// ---------------------------------------------------------------------------

let private laneText (lane: string) =
    let l = (Lanes.discover (catalog ()) [] None).Lanes |> List.find (fun x -> x.Lane = lane)
    File.ReadAllText(Path.Combine(l.SourceDir, "workflow.yml"))

[<Fact>]
let ``T034 short, fast and full carry the prior-work check and gate; spike and micro are untouched`` () =
    for lane in [ "short"; "fast"; "full" ] do
        let text = laneText lane
        Assert.Contains("prior_work: check", text)
        Assert.Contains("verdict_file: prior_work", text)
        Assert.Contains("required_outputs: [prior_work, prior_work_stop]", text)
        match Verify.parseYamlText text with
        | Ok root ->
            Assert.True(Verify.hasPriorWorkGate root, lane)
            Assert.Empty(Verify.laneProblems true root [])
        | Error e -> failwith e
    for lane in [ "spike"; "micro" ] do
        let text = laneText lane
        Assert.DoesNotContain("prior_work", text)
        Assert.DoesNotContain("prior-work", text)

[<Fact>]
let ``T034 the step key prior_work is read from the persisted workflow`` () =
    match Verify.parseYamlText (laneText "short") with
    | Ok root ->
        Assert.Equal(Some "check", Steps.priorWorkMode (Some root) "specify")
        Assert.Equal(Some "answered", Steps.priorWorkMode (Some root) "specify-after-prior-work")
        Assert.Equal(None, Steps.priorWorkMode (Some root) "plan")
        let g = (Steps.gateInfo root "prior-work").Value
        Assert.Equal(Some "prior_work", g.VerdictFile)
        Assert.Equal<string list>([ "approve"; "reject" ], g.Options)
    | Error e -> failwith e

[<Fact>]
let ``T036 the requirements role runs at tier strong`` () =
    let text = File.ReadAllText(Path.Combine(catalog (), "core", "roles.yml"))
    Assert.Matches(@"(?m)^\s*requirements:\s*strong\b", text)

[<Fact>]
let ``a retry leaves out what the step wrote, not an old file its handoff names`` () =
    let shown: MemoryPrior.Shown list = [ { Source = "spec"; Path = "specs/001-old/spec.md"; Heading = "Old"; Date = "2026-01-01"; Status = "done" } ]
    let card = JsonObject()
    MemoryPrior.putOnCard card { Shown = shown; Candidates = [ "spec", 1 ]; Leads = []; LeadsNote = None } shown
    let named = [ "specs/001-old/spec.md"; "./specs/001-old/spec.md"; "specs/003-new/spec.md" ]
    Assert.Equal<string list>([ "specs/003-new/spec.md" ], MemoryPrior.notListedBefore (Some card) named)
    Assert.Equal<string list>(named, MemoryPrior.notListedBefore None named)
