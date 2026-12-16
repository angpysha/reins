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
    let dossier = "# Dossier\n\n## Coverage\n\n- FR-001: x\n- SC-001: y\n"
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
