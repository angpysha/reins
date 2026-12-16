module Agentic.Tool.Tests.DossierTests

open System
open System.IO
open Xunit
open Agentic.Tool

let private specText =
    String.Join(
        "\n",
        [ "# Spec"
          ""
          "## User Scenarios"
          ""
          "### User Story 1 - First (Priority: P1)"
          ""
          "**Acceptance Scenarios**:"
          ""
          "1. **Given** a, **When** b, **Then** c."
          "   continued line."
          "2. **Given** d, **When** e, **Then** f."
          ""
          "### User Story 2 - Second (Priority: P2)"
          ""
          "**Acceptance Scenarios**:"
          ""
          "1. **Given** g, **When** h, **Then** i."
          ""
          "## Requirements"
          ""
          "- **FR-001**: The tool MUST do x (see FR-009 in prose)."
          "- **FR-002a**: The tool MUST do y."
          ""
          "## Success criteria"
          ""
          "- **SC-001**: x works."
          "" ]
    )

let private tasksText = "# Tasks\n\n- [ ] T001 first\n- [x] T002 second\n- T003 third\n"

let private completeDossier =
    String.Join(
        "\n",
        [ "# Dossier"
          "## Request"
          "- the human asked for x"
          "## Goal and scope"
          "- x works; y is out of scope"
          "## Coverage"
          "- FR-001: does x"
          "- FR-002a: does y"
          "- SC-001: x works"
          "- AS-1.1: a then c"
          "- AS-1.2: d then f"
          "- AS-2.1: g then i"
          "- T001: first"
          "- T002: second"
          "- T003: third"
          "" ]
    )

let private feature (spec: string option) (tasks: string option) (dossier: string option) (f: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-dossier-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    try
        spec |> Option.iter (fun t -> File.WriteAllText(Path.Combine(dir, "spec.md"), t))
        tasks |> Option.iter (fun t -> File.WriteAllText(Path.Combine(dir, "tasks.md"), t))
        dossier |> Option.iter (fun t -> File.WriteAllText(Path.Combine(dir, "dossier.md"), t))
        f dir
    finally
        Directory.Delete(dir, true)

let private run (dir: string) (extra: string list) =
    use o = new StringWriter()
    use e = new StringWriter()
    let code = Dossier.runWith o e dir ("--feature" :: "." :: extra)
    code, o.ToString(), e.ToString()

/// Record the hashes through the tool itself, as the owner would.
let private accepted dir =
    let _, out, _ = run dir [ "--write-hashes" ]
    Assert.Contains("hashes recorded", out)

[<Fact>]
let ``expected ids come from the spec and the tasks`` () =
    let ids = Dossier.specIds specText |> List.map (fun e -> e.Id)
    Assert.Equal<string list>([ "AS-1.1"; "AS-1.2"; "AS-2.1"; "FR-001"; "FR-002a"; "SC-001" ], List.sort ids)
    Assert.Equal<string list>([ "T001"; "T002"; "T003" ], Dossier.taskIds tasksText |> List.map (fun e -> e.Id))

[<Fact>]
let ``a complete dossier is accepted once the hashes are recorded`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        let code0, out0, _ = run dir []
        Assert.Equal(1, code0)
        Assert.Contains("stale: spec.md", out0)
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(0, code)
        Assert.Contains("result: accepted", out)
        Assert.Contains("unknown: 0", out)
        // the sources section is the only thing written
        Assert.StartsWith(completeDossier.TrimEnd('\n'), File.ReadAllText(Path.Combine(dir, "dossier.md"))))

[<Theory>]
[<InlineData("FR-001")>]
[<InlineData("SC-001")>]
[<InlineData("AS-2.1")>]
[<InlineData("T002")>]
let ``a missing id is refused and named`` (id: string) =
    let without = String.Join("\n", completeDossier.Split('\n') |> Array.filter (fun l -> not (l.StartsWith $"- {id}:")))
    feature (Some specText) (Some tasksText) (Some without) (fun dir ->
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains($"missing: 1 id(s): {id}", out)
        Assert.Contains("result: refused", out))

[<Fact>]
let ``an empty item counts as missing`` () =
    feature (Some specText) None (Some(completeDossier.Replace("- FR-001: does x", "- FR-001:"))) (fun dir ->
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("FR-001", out)
        Assert.DoesNotContain("T001,", out))

[<Fact>]
let ``unknown items count as listed and are counted`` () =
    let d = completeDossier.Replace("- AS-2.1: g then i", "- AS-2.1: unknown: what is h?").Replace("- T003: third", "- T003: UNKNOWN")
    feature (Some specText) (Some tasksText) (Some d) (fun dir ->
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(0, code)
        Assert.Contains("unknown: 2 (AS-2.1, T003)", out))

[<Fact>]
let ``a changed spec makes the dossier stale and names the file`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        File.AppendAllText(Path.Combine(dir, "spec.md"), "\n- **FR-003**: new.\n")
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("stale: spec.md (content changed)", out)
        Assert.DoesNotContain("stale: tasks.md", out)
        Assert.Contains("missing: 1 id(s): FR-003", out))

[<Fact>]
let ``unchanged files with only a changed tasks file are stale for tasks`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        File.WriteAllText(Path.Combine(dir, "tasks.md"), tasksText.Replace("first", "1st"))
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("result: stale", out)
        Assert.Contains("stale: tasks.md", out)
        Assert.DoesNotContain("stale: spec.md", out))

[<Fact>]
let ``a plan or tasks file created after the dossier makes it stale`` () =
    feature (Some specText) None (Some(completeDossier.Replace("- T001: first\n- T002: second\n- T003: third\n", ""))) (fun dir ->
        accepted dir
        File.WriteAllText(Path.Combine(dir, "plan.md"), "# Plan\n")
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("stale: plan.md (not recorded in the dossier)", out))

[<Fact>]
let ``a spec without acceptance scenarios and a feature without tasks work`` () =
    let spec = "# Spec\n\n## Requirements\n\n- **FR-001**: x.\n\n## Success criteria\n\n- **SC-001**: y.\n"
    let dossier = "# Dossier\n\n## Request\n\nx\n\n## Goal and scope\n\ny\n\n## Coverage\n\n- FR-001: x\n- SC-001: y\n"
    feature (Some spec) None (Some dossier) (fun dir ->
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(0, code)
        Assert.Contains("expected: 2 (requirements 1, criteria 1, scenarios 0, tasks 0)", out))

[<Fact>]
let ``no dossier is refused with every id missing and nothing is written`` () =
    feature (Some specText) None None (fun dir ->
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("dossier.md: not found", out)
        Assert.Contains("FR-001", out)
        Assert.False(File.Exists(Path.Combine(dir, "dossier.md"))))

[<Fact>]
let ``the check alone writes nothing`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        let before = File.ReadAllText(Path.Combine(dir, "dossier.md"))
        run dir [] |> ignore
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, "dossier.md"))))

[<Fact>]
let ``write-hashes replaces only the sources section and is repeatable`` () =
    feature (Some specText) (Some tasksText) (Some(completeDossier + "## Sources\n\n- spec.md: sha256:00\n\n## Risks\n- none\n")) (fun dir ->
        accepted dir
        let once = File.ReadAllText(Path.Combine(dir, "dossier.md"))
        accepted dir
        Assert.Equal(once, File.ReadAllText(Path.Combine(dir, "dossier.md")))
        Assert.Contains("## Risks\n- none", once)
        Assert.DoesNotContain("sha256:00\n", once))

[<Fact>]
let ``feature directory defaults to the one in .specify feature.json`` () =
    feature (Some specText) None (Some "# D\n") (fun dir ->
        let root = Path.Combine(dir, "root")
        Directory.CreateDirectory(Path.Combine(root, ".specify")) |> ignore
        File.WriteAllText(Path.Combine(root, ".specify", "feature.json"), "{\"feature_directory\":\"..\"}")
        use o = new StringWriter()
        use e = new StringWriter()
        let code = Dossier.runWith o e root []
        Assert.Equal(1, code)
        Assert.Contains("FR-001", o.ToString())
        let code2 = Dossier.runWith o e (Path.Combine(dir, "nowhere")) []
        Assert.Equal(2, code2))

[<Fact>]
let ``bad arguments exit 2`` () =
    feature (Some specText) None None (fun dir ->
        let code, _, err = run dir [ "--bogus" ]
        Assert.Equal(2, code)
        Assert.Contains("usage", err)
        let code2, _, _ = run dir [ "--write-hashes" ]
        Assert.Equal(2, code2))

// Spec 017 T003: sections and line budget

let private dossierWith (sections: (string * string list) list) (coverage: string list) =
    String.Join(
        "\n",
        [ for name, body in sections do
              yield $"## {name}"
              yield! body
          yield "## Coverage"
          yield! coverage
          yield "" ]
    )

let private coverageLines = (completeDossier.Split('\n') |> Array.filter (fun l -> l.StartsWith "- " && l.Contains ":") |> List.ofArray)

[<Fact>]
let ``a dossier parses into its sections`` () =
    let text =
        "# D\n## Request\n- r\n## Goal and scope\n- g\n## Coverage\n- FR-001: x\n## Decisions and preferences\n## Prior work\n## Open questions\n## Risks\n- k\n## Sources\n- spec.md: sha256:00\n"
    let secs = Dossier.sections (text.Split('\n'))
    Assert.Equal<string list>(
        [ "Request"; "Goal and scope"; "Coverage"; "Decisions and preferences"; "Prior work"; "Open questions"; "Risks"; "Sources" ],
        secs |> List.map fst
    )
    Assert.Equal<string list>([ "- r" ], secs.Head |> snd |> Array.filter (fun l -> l <> "") |> List.ofArray)
    Assert.Empty(Dossier.sectionProblems (text.Split('\n')))

[<Theory>]
[<InlineData("Request")>]
[<InlineData("Goal and scope")>]
[<InlineData("Coverage")>]
let ``a missing or empty required section is refused and named`` (name: string) =
    let others = [ "Request", [ "- r" ]; "Goal and scope", [ "- g" ] ] |> List.filter (fun (n, _) -> n <> name)
    let cov = if name = "Coverage" then [] else coverageLines
    let mk body = dossierWith (others @ (if name = "Coverage" then [] else []) @ body) cov
    // missing: the heading is absent
    let missing = if name = "Coverage" then String.Join("\n", [ "## Request"; "- r"; "## Goal and scope"; "- g"; "" ]) else mk []
    feature (Some specText) (Some tasksText) (Some missing) (fun dir ->
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains($"section: '{name}' is missing or empty", out)
        Assert.Contains("result: refused", out))
    // empty: the heading is there with nothing under it
    let empty =
        if name = "Coverage" then String.Join("\n", [ "## Request"; "- r"; "## Goal and scope"; "- g"; "## Coverage"; "" ])
        else mk [ name, [ "" ] ]
    feature (Some specText) (Some tasksText) (Some empty) (fun dir ->
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains($"section: '{name}' is missing or empty", out))

[<Fact>]
let ``the other sections may be empty`` () =
    feature (Some specText) (Some tasksText) (Some(completeDossier + "## Decisions and preferences\n## Risks\n")) (fun dir ->
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(0, code)
        Assert.DoesNotContain("section:", out))

let private lane (dir: string) (limit: int option) =
    let pkg = Path.Combine(dir, ".specify", "workflows", "pipeline-x")
    Directory.CreateDirectory pkg |> ignore
    let al = match limit with Some n -> $"  artifact_lines: {{ spec: 100, dossier: {n} }}\n" | None -> "  artifact_lines: { spec: 100 }\n"
    File.WriteAllText(
        Path.Combine(pkg, "lane.yml"),
        "lane: x\nworkflow: pipeline-x\nwhen: \"w\"\ncost_rank: 30\nrisks_if_wrong: \"r\"\ndelivers_code: true\norder: 30\nbudgets:\n" + al
    )
    File.WriteAllText(Path.Combine(pkg, "workflow.yml"), "workflow:\n  id: pipeline-x\nsteps: []\n")

[<Fact>]
let ``a dossier over the lane budget is flagged but not refused, and Sources does not count`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        lane dir (Some 12)
        accepted dir
        let lines = File.ReadAllText(Path.Combine(dir, "dossier.md")).Split('\n')
        // the file with its Sources section is longer than the dossier proper
        Assert.True(lines.Length > Dossier.dossierLineCount lines)
        let code, out, _ = run dir []
        Assert.Equal(0, code)
        Assert.Contains("over the limit of 12", out)
        Assert.Contains("result: accepted", out)
        lane dir (Some 500)
        let _, out2, _ = run dir []
        Assert.DoesNotContain("over the limit", out2)
        Assert.Contains("of 500 lines", out2))

[<Fact>]
let ``without a lane budget the dossier limit is 200`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        let _, out, _ = run dir []
        Assert.Contains("of 200 lines", out)
        lane dir None
        let _, out2, _ = run dir []
        Assert.Contains("of 200 lines", out2)
        Assert.Equal(200, Dossier.dossierLimit dir))

// Spec 017 T004: memory entries are expected

let private entry (id: string) (typ: string) (scope: string) (scopeRef: string) (state: string) (supersedes: string) : Memory.Entry =
    let fields =
        [ "id", id; "type", typ; "scope", scope; "scope_ref", scopeRef; "state", state; "origin", "human"; "author", "human"
          "date", "2026-12-16"; "supersedes", supersedes ]
        |> List.filter (fun (_, v) -> v <> "")
        |> Map.ofList
    { Fields = fields; Body = "the project uses x" }

let private withMemory (dir: string) (entries: Memory.Entry list) =
    let d = Memory.entriesDir dir
    Directory.CreateDirectory d |> ignore
    for e in entries do
        File.WriteAllText(Path.Combine(d, Memory.id e + ".md"), Memory.render e)

[<Fact>]
let ``an accepted project decision is expected and its omission is refused by id`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        withMemory dir [ entry "dec-x" "decision" "project" "" "accepted" "" ]
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("memory entries expected: 1", out)
        Assert.Contains("missing: 1 id(s): dec-x", out)
        // a line that only repeats the id does not carry the meaning
        let path = Path.Combine(dir, "dossier.md")
        File.WriteAllText(path, File.ReadAllText(path).Replace("- T003: third", "- T003: third\n- dec-x: dec-x"))
        let _, out2, _ = run dir []
        Assert.Contains("missing: 1 id(s): dec-x", out2)
        // a line with the meaning in words covers it (the Coverage section is not last, so insert before Sources)
        let text = File.ReadAllText(Path.Combine(dir, "dossier.md"))
        File.WriteAllText(Path.Combine(dir, "dossier.md"), text.Replace("- T003: third", "- T003: third\n- dec-x: the project uses x"))
        accepted dir
        let code3, out3, _ = run dir []
        Assert.Equal(0, code3)
        Assert.Contains("result: accepted", out3))

[<Fact>]
let ``preference and open_question entries are expected, and so is a feature entry of this feature`` () =
    feature (Some specText) None (Some completeDossier) (fun dir ->
        let name = Path.GetFileName dir
        withMemory
            dir
            [ entry "pref-a" "preference" "project" "" "accepted" ""
              entry "q-a" "open_question" "project" "" "accepted" ""
              entry "dec-f" "decision" "feature" name "accepted" "" ]
        let _, out, _ = run dir []
        Assert.Contains("memory entries expected: 3", out)
        Assert.Contains("missing: ", out)
        Assert.Contains("dec-f", out)
        Assert.Contains("pref-a", out)
        Assert.Contains("q-a", out))

[<Fact>]
let ``proposed, rejected, superseded, fact, session and other-feature entries are not expected`` () =
    feature (Some specText) None (Some completeDossier) (fun dir ->
        withMemory
            dir
            [ entry "e-proposed" "decision" "project" "" "proposed" ""
              entry "e-rejected" "decision" "project" "" "rejected" ""
              entry "e-old" "decision" "project" "" "accepted" ""
              entry "e-new" "decision" "project" "" "accepted" "e-old"
              entry "e-fact" "fact" "project" "" "accepted" ""
              entry "e-session" "decision" "session" "s1" "accepted" ""
              entry "e-other" "decision" "feature" "999-other" "accepted" "" ]
        let _, out, _ = run dir []
        // only e-new is expected
        Assert.Contains("memory entries expected: 1", out)
        Assert.Contains("e-new", out)
        for id in [ "e-proposed"; "e-rejected"; "e-old"; "e-fact"; "e-session"; "e-other" ] do
            Assert.DoesNotContain(id, out))

[<Fact>]
let ``with no memory directory the check works as before and the prior-work notice is printed`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        let code, out, _ = run dir []
        Assert.Equal(0, code)
        Assert.Contains("memory entries expected: 0", out)
        Assert.Contains("notice: prior-work hits are not checked yet", out)
        Assert.Contains("expected: 9 (requirements 2, criteria 1, scenarios 3, tasks 3)", out))

// Spec 017 T006: per-id staleness

[<Fact>]
let ``editing one requirement names only that id`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        File.WriteAllText(Path.Combine(dir, "spec.md"), specText.Replace("MUST do y.", "MUST do y differently."))
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("stale: spec.md (content changed) [changed: FR-002a];", out)
        Assert.DoesNotContain("new:", out)
        Assert.DoesNotContain("removed:", out)
        Assert.DoesNotContain("stale: tasks.md", out)
        Assert.Contains("result: stale", out))

[<Fact>]
let ``adding a requirement names it as new`` () =
    feature (Some specText) (Some tasksText) (Some(completeDossier + "- FR-003: new one\n")) (fun dir ->
        accepted dir
        File.WriteAllText(Path.Combine(dir, "spec.md"), specText.Replace("## Success criteria", "- **FR-003**: added.\n\n## Success criteria"))
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("stale: spec.md (content changed) [new: FR-003];", out)
        Assert.DoesNotContain("[changed:", out))

[<Fact>]
let ``removing a requirement names it as removed`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        File.WriteAllText(Path.Combine(dir, "spec.md"), specText.Replace("- **SC-001**: x works.\n", ""))
        let code, out, _ = run dir []
        Assert.Equal(1, code)
        Assert.Contains("stale: spec.md (content changed) [removed: SC-001];", out))

[<Fact>]
let ``a changed task line names that task id`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        File.WriteAllText(Path.Combine(dir, "tasks.md"), tasksText.Replace("second", "2nd"))
        let _, out, _ = run dir []
        Assert.Contains("stale: tasks.md (content changed) [changed: T002];", out)
        Assert.DoesNotContain("stale: spec.md", out))

[<Fact>]
let ``write-hashes records short hashes per id and the check is stable`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        accepted dir
        let text = File.ReadAllText(Path.Combine(dir, "dossier.md"))
        Assert.Matches(@"- spec\.md: sha256:[0-9a-f]{64}\n(  - [A-Z0-9.-]+: [0-9a-f]{8}\n)*  - FR-001: [0-9a-f]{8}\n", text)
        Assert.Matches(@"- tasks\.md: sha256:[0-9a-f]{64}\n  - T001: [0-9a-f]{8}\n", text)
        // the id lines in Sources are not coverage: an id with no coverage line stays missing
        let without = text.Replace("- FR-001: does x\n", "")
        File.WriteAllText(Path.Combine(dir, "dossier.md"), without)
        let _, out, _ = run dir []
        Assert.Contains("missing: 1 id(s): FR-001", out))

[<Fact>]
let ``an old-format Sources section still parses and is stale at file level`` () =
    feature (Some specText) (Some tasksText) (Some completeDossier) (fun dir ->
        let sp = Path.Combine(dir, "spec.md")
        let tp = Path.Combine(dir, "tasks.md")
        let old =
            completeDossier + $"## Sources\n\n- spec.md: sha256:{Dossier.hashOf sp}\n- tasks.md: sha256:{Dossier.hashOf tp}\n"
        File.WriteAllText(Path.Combine(dir, "dossier.md"), old)
        let lines = old.Split('\n')
        Assert.Equal(2, (Dossier.recordedHashes lines).Count)
        let code, out, _ = run dir []
        // plan.md does not exist, so nothing else is stale
        Assert.Equal(0, code)
        File.WriteAllText(sp, specText.Replace("MUST do y.", "MUST do z."))
        let code2, out2, _ = run dir []
        Assert.Equal(1, code2)
        Assert.Contains("stale: spec.md (content changed);", out2)
        Assert.DoesNotContain("[changed:", out2)
        ignore out)


// FR-023

let private agent (name: string) (roles: string list option) : Roles.Agent =
    { Name = name; Layer = Lanes.Core; SourcePath = $"core/agents/{name}.md"; Path = $".agents/agents/{name}.md"; Roles = roles }

[<Fact>]
let ``only feature-owner may declare owner and it declares nothing else`` () =
    Assert.Empty(Roles.ownerExclusivityErrors [ agent "feature-owner" (Some [ "owner" ]); agent "developer" (Some [ "implement" ]); agent "coordinator" (Some []) ])
    let other = Roles.ownerExclusivityErrors [ agent "feature-owner" (Some [ "owner" ]); agent "team-lead" (Some [ "planning"; "owner" ]) ]
    Assert.Single(other) |> ignore
    Assert.Contains("'team-lead' (core) declares 'owner'", other.Head)
    let mixed = Roles.ownerExclusivityErrors [ agent "feature-owner" (Some [ "owner"; "review" ]) ]
    Assert.Single(mixed) |> ignore
    Assert.Contains("declares 'review'", mixed.Head)
    // a project agent cannot take the role either
    let res = Roles.resolve [ { agent "feature-owner" (Some [ "owner" ]) with Layer = Lanes.Core }; { agent "my-owner" (Some [ "owner" ]) with Layer = Lanes.Project } ] []
    Assert.Contains(res.Errors, fun e -> e.StartsWith "owner_role:" && e.Contains "'my-owner'")

[<Fact>]
let ``the catalog feature-owner agent declares exactly owner`` () =
    let rec up (d: string) = if File.Exists(Path.Combine(d, "core", "roles.yml")) then d else up (Path.GetDirectoryName d)
    let root = up AppContext.BaseDirectory
    match Roles.readFrontmatterRoles (Path.Combine(root, "core", "agents", "feature-owner.md")) with
    | Ok(Some roles) -> Assert.Equal<string list>([ "owner" ], roles)
    | other -> failwithf "unexpected %A" other
    let names = Roles.coreAgentNames root
    for n in names |> List.filter (fun n -> n <> "feature-owner") do
        match Roles.readFrontmatterRoles (Path.Combine(root, "core", "agents", n + ".md")) with
        | Ok(Some roles) -> Assert.DoesNotContain("owner", roles)
        | _ -> ()
