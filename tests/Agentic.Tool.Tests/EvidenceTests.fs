module Agentic.Tool.Tests.EvidenceTests

// Spec 014 increment E2 (FR-051..FR-056): work_kind and the evidence refusals of `step done`. The code map provider is a
// fake record (synthetic answers, as in CodeMapTests); no test needs the real codebase-memory-mcp. Temp git projects are
// removed with TestHelpers.deleteTree.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private run (cwd: string) (args: string list) =
    match Tools.resolveExecutable "git" with
    | Some git ->
        let r = Tools.runArgv git args cwd 30_000
        if r.ExitCode <> Some 0 then failwith $"git {String.Join(' ', args)} failed: {r.Output}"
    | None -> failwith "git is not installed"

let private commit (dir: string) (msg: string) =
    run dir [ "add"; "-A" ]
    run dir [ "-c"; "user.name=t"; "-c"; "user.email=t@example.test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; msg ]

/// A temp git project: src/Core.fs has 3 lines and defines `resolvePlaced` and `helperValue`.
let private withProject (manifest: string) (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-e2-" + Guid.NewGuid().ToString("N"))
    let dir = Path.Combine(root, "proj")
    Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
    try
        run dir [ "init"; "-q" ]
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), manifest)
        File.WriteAllText(Path.Combine(dir, "src", "Core.fs"), "module Core\nlet resolvePlaced x = x + 1\nlet helperValue = 2\n")
        commit dir "first"
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () -> f dir)
    finally
        deleteTree root

let private mapManifest = """{"code_intel":{"map":{"provider":"codebase-memory-mcp","version":"0.13.0","rebuild":"manual"}}}"""

/// The map knows `resolvePlaced` and `helperValue` only.
let private fake: CodeMap.Provider =
    { Name = "codebase-memory-mcp"
      Installed = true
      Version = fun () -> Some "0.13.0"
      Run =
        fun argv _ ->
            match argv with
            | "cli" :: "--quiet" :: "index_repository" :: _ -> Some 0, "{}"
            | "cli" :: "--quiet" :: "list_projects" :: _ -> Some 0, """{"projects":[{"name":"fake-proj"}]}"""
            | "cli" :: "--quiet" :: "query_graph" :: _ ->
                Some 0, """{"columns":["name","kind","file","line"],"rows":[["resolvePlaced","[\"Function\"]","src/Core.fs","2"],["helperValue","[\"Function\"]","src/Core.fs","3"]]}"""
            | _ -> None, "" }

let private build (dir: string) =
    Assert.Equal(0, CodeMap.runCli dir (new StringWriter()) (new StringWriter()) [ "build" ])

let private ev (json: string) : JsonObject option = Some(JsonNode.Parse(json) :?> JsonObject)

/// A complete evidence block of a `fix` task; `cause` and `extra` are spliced in.
let private fixEvidence (cause: string) (extra: string) =
    ev (
        """{"symptom":"resolvePlaced returns the wrong value for 0","reproduction":"dotnet test --filter Core: fails with 1 expected 0",
            "cause":""" + cause + """,
            "mechanism":"the +1 is applied before the zero guard, so 0 becomes 1",
            "alternatives_ruled_out":["the caller passes a bad input: the test calls it directly"],
            "blast_radius":{"found_by":"query","callers":["src/Use.fs:2"]},
            "test":{"name":"Core.zero","failed_before":true,"passes_after":true}""" + extra + "}"
    )

let private good = "\"src/Core.fs:2\""

// ---------------------------------------------------------------------------
// work_kind
// ---------------------------------------------------------------------------

[<Fact>]
let ``work_kind: the item wins, then a marker in the task line, then the step`` () =
    Assert.Equal((Some "fix", None), Evidence.resolveWorkKind (Some "fix") (Some "x") (Some "feature"))
    Assert.Equal((Some "fix", None), Evidence.resolveWorkKind None (Some "T3 [fix] Repair") (Some "feature"))
    Assert.Equal((Some "docs", None), Evidence.resolveWorkKind None (Some "T3 kind:docs write") None)
    Assert.Equal((Some "refactor", None), Evidence.resolveWorkKind None (Some "T3 Move code") (Some "Refactor"))

[<Fact>]
let ``work_kind: unknown or invalid is not fix and says so`` () =
    let kind, note = Evidence.resolveWorkKind None (Some "T3 Add a verb") None
    Assert.Equal(None, kind)
    Assert.Contains("treated as not `fix`", note.Value)
    let kind2, note2 = Evidence.resolveWorkKind (Some "bugfix") None None
    Assert.Equal(None, kind2)
    Assert.Contains("'bugfix'", note2.Value)
    // a word that only contains the kind is not a marker
    Assert.Equal(None, fst (Evidence.resolveWorkKind None (Some "T3 prefix handling and fixture") None))

// ---------------------------------------------------------------------------
// Refusals: a fix task needs complete evidence
// ---------------------------------------------------------------------------

[<Fact>]
let ``fix: a complete block with real citations is accepted (no map: labelled fallback)`` () =
    withProject "{}" (fun dir ->
        let o = Evidence.check dir (Some "fix") Evidence.Implement (fixEvidence good ""","symbols":["resolvePlaced"]""")
        Assert.Empty o.Reasons
        Assert.Equal(Some "fallback", o.Basis)
        Assert.Contains("fallback", o.Note.Value))

[<Fact>]
let ``fix: a complete block against a fresh map is accepted and not labelled`` () =
    withProject mapManifest (fun dir ->
        CodeMap.withProvider fake (fun () ->
            build dir
            let o = Evidence.check dir (Some "fix") Evidence.Implement (fixEvidence good ""","symbols":["resolvePlaced","Core.helperValue"]""")
            Assert.Empty o.Reasons
            Assert.Equal(Some "map", o.Basis)
            Assert.Equal(None, o.Note)))

[<Fact>]
let ``fix: no evidence block at all is refused`` () =
    withProject "{}" (fun dir ->
        let o = Evidence.check dir (Some "fix") Evidence.Implement None
        Assert.Equal<string list>([ "missing_field: evidence.(the whole block)" ], o.Reasons))

[<Fact>]
let ``fix: no reproduction is refused`` () =
    withProject "{}" (fun dir ->
        let e = (fixEvidence good "").Value
        e.Remove "reproduction" |> ignore
        let o = Evidence.check dir (Some "fix") Evidence.Implement (Some e)
        Assert.Equal<string list>([ "missing_field: evidence.reproduction" ], o.Reasons))

[<Fact>]
let ``fix: no root cause or a cause without file:line is refused`` () =
    withProject "{}" (fun dir ->
        let none = (fixEvidence good "").Value
        none.Remove "cause" |> ignore
        let o1 = Evidence.check dir (Some "fix") Evidence.Implement (Some none)
        Assert.Contains(o1.Reasons, fun r -> r.StartsWith "missing_field: evidence.cause")
        let o2 = Evidence.check dir (Some "fix") Evidence.Implement (fixEvidence "\"src/Core.fs\"" "")
        Assert.Contains(o2.Reasons, fun r -> r.StartsWith "bad_citation:" && r.Contains "not file:line")
        let mech = (fixEvidence good "").Value
        mech["mechanism"] <- JsonValue.Create "  "
        let o3 = Evidence.check dir (Some "fix") Evidence.Implement (Some mech)
        Assert.Equal<string list>([ "missing_field: evidence.mechanism" ], o3.Reasons))

[<Fact>]
let ``fix: no alternatives, no blast radius method and no test are each refused`` () =
    withProject "{}" (fun dir ->
        let e = (fixEvidence good "").Value
        e.Remove "alternatives_ruled_out" |> ignore
        e.Remove "blast_radius" |> ignore
        e.Remove "test" |> ignore
        let o = Evidence.check dir (Some "fix") Evidence.Implement (Some e)
        Assert.Contains("missing_field: evidence.alternatives_ruled_out", o.Reasons)
        Assert.Contains("missing_field: evidence.blast_radius.found_by", o.Reasons)
        Assert.Contains("missing_field: evidence.test", o.Reasons)
        // a recorded reason why no test is possible is accepted
        let e2 = (fixEvidence good "").Value
        e2.Remove "test" |> ignore
        e2["no_test_reason"] <- JsonValue.Create "the failure needs a hardware clock"
        Assert.Empty((Evidence.check dir (Some "fix") Evidence.Implement (Some e2)).Reasons))

[<Fact>]
let ``diagnose: needs the diagnosis fields but no test and no blast radius`` () =
    withProject "{}" (fun dir ->
        let e = (fixEvidence good "").Value
        e.Remove "test" |> ignore
        e.Remove "blast_radius" |> ignore
        Assert.Empty((Evidence.check dir (Some "fix") Evidence.Diagnose (Some e)).Reasons)
        e.Remove "reproduction" |> ignore
        Assert.Equal<string list>([ "missing_field: evidence.reproduction" ], (Evidence.check dir (Some "fix") Evidence.Diagnose (Some e)).Reasons))

// ---------------------------------------------------------------------------
// Refusals: citations that do not exist (any task)
// ---------------------------------------------------------------------------

[<Fact>]
let ``a cited file that does not exist is refused`` () =
    withProject "{}" (fun dir ->
        let o = Evidence.check dir (Some "fix") Evidence.Implement (fixEvidence "\"src/Missing.fs:2\"" "")
        Assert.Equal<string list>([ "bad_citation: src/Missing.fs:2 (file not found)" ], o.Reasons))

[<Fact>]
let ``a cited line past the end of the file is refused`` () =
    withProject "{}" (fun dir ->
        let o = Evidence.check dir (Some "fix") Evidence.Implement (fixEvidence "{\"file\":\"src/Core.fs\",\"line\":99}" "")
        Assert.Equal<string list>([ "bad_citation: src/Core.fs:99 (line is outside the file (3 lines))" ], o.Reasons))

[<Fact>]
let ``a citation outside the project is refused`` () =
    withProject "{}" (fun dir ->
        let o = Evidence.check dir (Some "feature") Evidence.Implement (ev """{"citations":["../outside.txt:1"]}""")
        Assert.Contains(o.Reasons, fun r -> r.StartsWith "bad_citation:" && r.Contains "leaves the project"))

[<Fact>]
let ``a task that is not fix needs no evidence, and a bad citation in what it gives is still refused`` () =
    withProject "{}" (fun dir ->
        let none = Evidence.check dir (Some "feature") Evidence.Implement None
        Assert.Empty none.Reasons
        Assert.Equal(None, none.Basis)
        let unknown = Evidence.check dir None Evidence.Implement None
        Assert.Empty unknown.Reasons
        let bad = Evidence.check dir (Some "refactor") Evidence.Implement (ev """{"citations":["src/Core.fs:40"]}""")
        Assert.Equal(1, bad.Reasons.Length)
        let okc = Evidence.check dir (Some "refactor") Evidence.Implement (ev """{"citations":["src/Core.fs:3"]}""")
        Assert.Empty okc.Reasons)

[<Fact>]
let ``a symbol absent from the map is refused, also for a task that is not fix`` () =
    withProject mapManifest (fun dir ->
        CodeMap.withProvider fake (fun () ->
            build dir
            let o = Evidence.check dir (Some "feature") Evidence.Implement (ev """{"symbols":["inventedThing"]}""")
            Assert.Equal<string list>([ $"unknown_symbol: inventedThing is not in the code map (map commit {(CodeMap.readStamp (CodeMap.storeDir dir (CodeMap.readConfig dir))).Value.Commit.Substring(0, 7)}); cite code that exists in the tree, as file:line" ], o.Reasons)))

[<Fact>]
let ``with no map a symbol is checked by the labelled word search`` () =
    withProject "{}" (fun dir ->
        let missing = Evidence.check dir (Some "feature") Evidence.Implement (ev """{"symbols":["inventedThing"]}""")
        Assert.Single(missing.Reasons) |> ignore
        Assert.Contains("fallback word search", missing.Reasons[0])
        Assert.Equal(Some "fallback", missing.Basis)
        let found = Evidence.check dir (Some "feature") Evidence.Implement (ev """{"symbols":["Core.resolvePlaced"]}""")
        Assert.Empty found.Reasons
        Assert.Equal(Some "fallback", found.Basis)
        Assert.Contains("evidence relies on fallback results", found.Note.Value))

[<Theory>]
[<InlineData "{}">]
[<InlineData "map">]
let ``a symbol that ends in a dot names nothing and is not found`` (manifest: string) =
    withProject (if manifest = "map" then mapManifest else manifest) (fun dir ->
        CodeMap.withProvider fake (fun () ->
            if manifest = "map" then build dir
            for block in [ """{"symbols":["Core."]}"""; """{"cause":[{"file":"src/Core.fs","line":1,"symbol":"Core."}]}""" ] do
                let o = Evidence.check dir (Some "feature") Evidence.Implement (ev block)
                Assert.Equal<string list>([ "unknown_symbol: Core. has no name after the last dot, so there is nothing to look for" ], o.Reasons)))

[<Fact>]
let ``a stale map is labelled and the working tree decides for a symbol it does not know`` () =
    withProject mapManifest (fun dir ->
        CodeMap.withProvider fake (fun () ->
            build dir
            File.WriteAllText(Path.Combine(dir, "src", "New.fs"), "module New\nlet addedLater = 1\n")
            commit dir "second"
            let o = Evidence.check dir (Some "feature") Evidence.Implement (ev """{"symbols":["addedLater"]}""")
            Assert.Empty o.Reasons
            Assert.Equal(Some "map_stale", o.Basis)
            let gone = Evidence.check dir (Some "feature") Evidence.Implement (ev """{"symbols":["inventedThing"]}""")
            Assert.Single(gone.Reasons) |> ignore
            Assert.Contains("stale code map", gone.Reasons[0])))

[<Fact>]
let ``blast radius found by fallback labels the evidence even with a map`` () =
    withProject mapManifest (fun dir ->
        CodeMap.withProvider fake (fun () ->
            build dir
            let e = (fixEvidence good "").Value
            e["blast_radius"] <- JsonNode.Parse("""{"found_by":"fallback","callers":["src/Use.fs:2"]}""")
            let o = Evidence.check dir (Some "fix") Evidence.Implement (Some e)
            Assert.Empty o.Reasons
            Assert.Equal(Some "fallback", o.Basis)))

// ---------------------------------------------------------------------------
// The refusal cap, the report and the review package label
// ---------------------------------------------------------------------------

let private newRun: Runs.NewRun =
    { Key = "impl"
      Session = "s1"
      EngineRunId = None
      StepId = "impl"
      TaskId = Some "T1"
      Role = "implement"
      Agent = "a"
      AgentLayer = "core"
      Isolation = "native-subagent"
      Host = "claude"
      RetryCap = 2
      StaleAfterMin = 30
      Tier = Escalation.Strong
      Model = None }

/// Refuses a dispatched run until it is failed; returns the run and every event the refusals wrote.
let private refuseToCap (session: string) (tier: Escalation.Tier) (reasons: string list) =
    let now = DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc)
    let opened = match Runs.openRun session now { newRun with Tier = tier } with Ok x -> x | Error e -> failwith e
    let mutable r = match Runs.dispatch now opened with Ok(x, _) -> x | Error e -> failwith e
    let events = ResizeArray<Journal.JournalEvent>()
    let mutable steps = 0
    while r.State <> RunState.Failed && steps < 10 do
        match Runs.refuse now 2 1 reasons r with
        | Ok(next, evs) ->
            events.AddRange evs
            r <- next
            steps <- steps + 1
            if r.State = RunState.Rejected then r <- (match Runs.dispatch now r with Ok(x, _) -> x | Error e -> failwith e)
        | Error e -> failwith e
    r, List.ofSeq events

let private withTempDir (prefix: string) (f: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try f dir finally deleteTree dir

[<Fact>]
let ``refusals up to the cap stop the run for the human (simple start) and the line names the refused evidence`` () =
    withTempDir "agentic-e2-cap-" (fun session ->
        let reasons = [ "missing_field: evidence.reproduction" ]
        let r, events = refuseToCap session Escalation.Simple reasons
        Assert.Equal(RunState.Failed, r.State)
        Assert.True(r.StoppedForHuman)
        Assert.Contains(events, fun e -> e.Type = "human_stop")
        Assert.Contains("missing_field: evidence.reproduction", r.Error.Value)
        let line = Steps.doneNextLine "s1" "impl" (Steps.HumanStop reasons) [] "failed" (Some "impl") "boom"
        Assert.Contains("no further card is issued", line)
        Assert.Contains("the refused evidence is in the run folder", line)
        // a refusal that is not about evidence keeps the original line
        let plain = Steps.doneNextLine "s1" "impl" (Steps.HumanStop [ "missing_field: summary" ]) [] "failed" (Some "impl") "boom"
        Assert.DoesNotContain("refused evidence", plain))

[<Fact>]
let ``refusals up to the retry cap of a strong start fail the run and the line stops for the human`` () =
    withTempDir "agentic-e2-cap2-" (fun session ->
        let reasons = [ "bad_citation: src/Gone.fs:1 (file not found)" ]
        let r, events = refuseToCap session Escalation.Strong reasons
        Assert.Equal(RunState.Failed, r.State)
        Assert.False(r.StoppedForHuman)
        Assert.Contains(events, fun e -> e.Type = "run_failed")
        let line = Steps.doneNextLine "s1" "impl" (Steps.CapReached reasons) [] "failed" (Some "impl") "boom"
        Assert.Contains("reached its retry cap", line)
        Assert.Contains("no further card is issued", line)
        Assert.Contains("the refused evidence is in the run folder", line)
        Assert.Contains("bad_citation: src/Gone.fs:1", line))

[<Fact>]
let ``the report names every run whose evidence relies on fallback or a stale map`` () =
    let now = DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc)
    let session = Path.Combine(Path.GetTempPath(), "agentic-e2-rep-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory session |> ignore
    try
        let runWith (key: string) (basis: string) =
            let r = match Runs.openRun session now { newRun with Key = key; StepId = key } with Ok x -> x | Error e -> failwith e
            let extra = r.Extra.DeepClone().AsObject()
            extra["evidence_basis"] <- JsonValue.Create basis
            extra["evidence_note"] <- JsonValue.Create "evidence relies on fallback results: no usable code map"
            { r with Extra = extra }
        let text = String.Join("\n", Report.evidenceSection [ runWith "a" "fallback"; runWith "b" "map_stale"; runWith "c" "map" ])
        Assert.Contains("## Evidence", text)
        Assert.Contains("`a`: evidence relies on **fallback** results (degraded)", text)
        Assert.Contains("`b`: evidence checked against a STALE code map", text)
        Assert.Contains("`c`: evidence checked against the code map", text)
        Assert.Empty(Report.evidenceSection [])
    finally
        deleteTree session

// ---------------------------------------------------------------------------
// The check `step done` runs on a handoff against its card (Steps.evidenceOutcomeOf)
// ---------------------------------------------------------------------------

let private obj (json: string) = JsonNode.Parse(json) :?> JsonObject

let private handoffWith (evidenceJson: string option) =
    let ev = match evidenceJson with Some e -> ",\"outputs\":{\"evidence\":" + e + "}" | None -> ""
    Some(obj ("{\"result\":\"done\",\"summary\":\"fixed\",\"artifacts\":[\"src/Core.fs\"]" + ev + "}"))

[<Fact>]
let ``a fix task cannot close without complete evidence, and closes with it`` () =
    withProject "{}" (fun dir ->
        let card = obj """{"role":"implement","work_kind":"fix","task_id":"T1"}"""
        // no evidence
        let none = Steps.evidenceOutcomeOf dir card (handoffWith None) (Some "done")
        Assert.NotEmpty none.Reasons
        // incomplete: the symptom is there, nothing else
        let partial = Steps.evidenceOutcomeOf dir card (handoffWith (Some """{"symptom":"it fails"}""")) (Some "done")
        Assert.Contains("missing_field: evidence.reproduction", partial.Reasons)
        Assert.Contains("missing_field: evidence.mechanism", partial.Reasons)
        Assert.Contains(partial.Reasons, fun r -> r.StartsWith "missing_field: evidence.cause")
        // complete
        let full = Steps.evidenceOutcomeOf dir card (handoffWith (Some((fixEvidence good "").Value.ToJsonString()))) (Some "done")
        Assert.Empty full.Reasons)

[<Fact>]
let ``evidence is checked only for a done handoff of an implement or diagnose card`` () =
    withProject "{}" (fun dir ->
        let fixCard = obj """{"role":"implement","work_kind":"fix"}"""
        Assert.Empty((Steps.evidenceOutcomeOf dir fixCard (handoffWith None) (Some "failed")).Reasons)
        let review = obj """{"role":"review","work_kind":"fix"}"""
        Assert.Empty((Steps.evidenceOutcomeOf dir review (handoffWith None) (Some "done")).Reasons)
        // a card with no work_kind is not fix: no evidence needed, and what it cites is still checked
        let unknown = obj """{"role":"implement"}"""
        Assert.Empty((Steps.evidenceOutcomeOf dir unknown (handoffWith None) (Some "done")).Reasons)
        let bad = Steps.evidenceOutcomeOf dir unknown (handoffWith (Some """{"citations":["src/Gone.fs:1"]}""")) (Some "done")
        Assert.Single bad.Reasons |> ignore
        // a diagnose card is checked as a diagnosis
        let diag = obj """{"role":"implement","work_kind":"fix","diagnose":true}"""
        let e = (fixEvidence good "").Value
        e.Remove "test" |> ignore
        e.Remove "blast_radius" |> ignore
        Assert.Empty((Steps.evidenceOutcomeOf dir diag (handoffWith (Some(e.ToJsonString()))) (Some "done")).Reasons))

[<Fact>]
let ``a blast radius method that is not one of the four is refused`` () =
    withProject "{}" (fun dir ->
        let e = (fixEvidence good "").Value
        e["blast_radius"] <- JsonNode.Parse("""{"found_by":"guessing","items":["src/Use.fs:2"]}""")
        let o = Evidence.check dir (Some "fix") Evidence.Implement (Some e)
        Assert.Equal<string list>([ "bad_field: evidence.blast_radius.found_by is 'guessing', one of map | query | structural | fallback" ], o.Reasons))

[<Fact>]
let ``the block is read from the top-level evidence of the contract, else from outputs.evidence, with the data-model names`` () =
    withProject "{}" (fun dir ->
        let dm =
            obj """{"result":"done","evidence":{"symptom":"s","reproduction":"r","cause":[{"file":"src/Core.fs","line":2,"symbol":"resolvePlaced"}],
                    "mechanism":"m","ruled_out":["x"],"blast_radius":{"items":["src/Use.fs:2"],"found_by":"structural"},
                    "test":{"before_fail":true,"after_pass":true,"ref":"Core.zero"}}}"""
        let card = obj """{"role":"implement","work_kind":"fix"}"""
        Assert.Empty((Steps.evidenceOutcomeOf dir card (Some dm) (Some "done")).Reasons)
        Assert.True((Evidence.blockOf dm).IsSome)
        let viaOutputs = obj """{"result":"done","outputs":{"evidence":{"symptom":"s"}}}"""
        Assert.True((Evidence.blockOf viaOutputs).IsSome)
        Assert.Equal(None, Evidence.blockOf (obj """{"result":"done"}"""))
        // the none_reason form of the test field
        let noTest = obj """{"result":"done","evidence":{"symptom":"s","reproduction":"r","cause":[{"file":"src/Core.fs","line":2}],"mechanism":"m","ruled_out":["x"],"blast_radius":{"found_by":"map"},"test":{"none_reason":"needs hardware"}}}"""
        Assert.Empty((Steps.evidenceOutcomeOf dir card (Some noTest) (Some "done")).Reasons))

[<Fact>]
let ``the tool gate sees the work kind of the plan item, so a fix task needs the query tool`` () =
    let stub = obj """{"role":"implement","inside_fan_out":true,"item":{"id":"T1","title":"Repair it","work_kind":"fix"}}"""
    Assert.Equal(Some "fix", Steps.workKindOfStub None stub)
    Assert.Equal(None, Steps.workKindOfStub None (obj """{"role":"implement","inside_fan_out":true,"item":{"id":"T1","title":"Add it"}}"""))
    let reqs = Tools.load (AppContext.BaseDirectory) [] (Path.GetTempPath())
    let serena = reqs.Tools |> List.find (fun t -> t.Id = "serena")
    let need kind = Tools.needFor { Lane = Some "fast"; Role = Some "implement"; WorkKind = kind } serena
    Assert.Equal(Tools.Required, need (Some "fix"))
    Assert.NotEqual(Tools.Required, need None)

[<Fact>]
let ``a plan item may carry work_kind, a value outside the four kinds is refused`` () =
    let reasons (json: string) = HandoffRules.typedOutputReasons "parallel_tasks" HandoffRules.TaskList true (JsonNode.Parse json)
    Assert.Empty(reasons """[{"id":"T1","title":"Repair","files":["src/Core.fs"],"work_kind":"fix"}]""")
    Assert.Empty(reasons """[{"id":"T1","title":"Repair","files":["src/Core.fs"]}]""")
    let bad = reasons """[{"id":"T1","title":"Repair","files":["src/Core.fs"],"work_kind":"bugfix"}]"""
    Assert.Single bad |> ignore
    Assert.Contains("work_kind must be one of feature | fix | refactor | docs", bad[0])
