module Agentic.Tool.Tests.SetupTests

// Spec 008 setup agent (FR-009..FR-017, SC-006): detect, record, summary. Synthetic fixtures only: a catalog with one
// skill and a VERSION file, and temp projects. The per-user run state is a temp folder per test.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private gv<'T> (n: JsonNode) : 'T = n.GetValue<'T>()

let private now = DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc)

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private skillMd (name: string) (description: string) =
    $"---\nname: {name}\ndescription: {description}\n---\n# {name}\nBody of the skill.\n"

type private Fx = { Root: string; Catalog: string; Project: string }

let private withFx (f: Fx -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-setup-" + Guid.NewGuid().ToString("N"))
    try
        let catalog = Path.Combine(root, "catalog")
        write (Path.Combine(catalog, "VERSION")) "0.2.0\n"
        write (Path.Combine(catalog, "core", "skills.yml")) "version: 1\nskills:\n  - { name: catskill, class: user_command, roles: [], apply: true }\n  - { name: catother, class: run_only, roles: [implement], apply: true }\n"
        write (Path.Combine(catalog, "core", "skills", "catskill", "SKILL.md")) (skillMd "catskill" "A catalog skill")
        write (Path.Combine(catalog, "core", "skills", "catother", "SKILL.md")) (skillMd "catother" "Another catalog skill")
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () -> f { Root = root; Catalog = catalog; Project = project })
    finally
        deleteTree root

/// An installed project: manifest with the catalog version, `.agents/`, and the catalog copy of `catother` in `.claude/skills`.
let private install (fx: Fx) (version: string) =
    write (Path.Combine(fx.Project, "pipeline.manifest.json")) $"""{{"catalog_version":"{version}","hosts":["claude","copilot"]}}"""
    Directory.CreateDirectory(Path.Combine(fx.Project, ".agents")) |> ignore
    write (Path.Combine(fx.Project, ".claude", "skills", "catother", "SKILL.md")) (skillMd "catother" "Another catalog skill")

/// Two old skills (one named like a catalog skill) in `.claude/skills`, plus a skill already moved by update.
let private oldSkills (fx: Fx) =
    write (Path.Combine(fx.Project, ".claude", "skills", "my-notes", "SKILL.md")) (skillMd "my-notes" "My own note taking")
    write (Path.Combine(fx.Project, ".claude", "skills", "catskill", "SKILL.md")) (skillMd "catskill" "Edited copy of the catalog skill")
    write (Path.Combine(fx.Project, ".claude", "skills", "catskill", "extra.md")) "extra\n"

let private detect (fx: Fx) (folders: string list option) = Setup.detect fx.Catalog fx.Project folders

/// Every file of the project tree with its bytes' hash, `/` paths, ordinal order.
let private snapshot (dir: string) : (string * string) list =
    Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
    |> Array.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'), Placement.sha256Hex (File.ReadAllBytes f))
    |> Array.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    |> Array.toList

let private run (fx: Fx) (argv: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = Setup.runCli fx.Catalog fx.Project now o e argv
    code, o.ToString().Replace("\r\n", "\n"), e.ToString().Replace("\r\n", "\n")

let private decisions (fx: Fx) =
    let o, e = new StringWriter(), new StringWriter()
    let code = GateRecords.runDecisions o e fx.Project [ "--json"; "--target"; fx.Project ]
    Assert.Equal(0, code)
    JsonNode.Parse(o.ToString()).AsObject()

// ---------------------------------------------------------------------------
// FR-009: detect
// ---------------------------------------------------------------------------

[<Fact>]
let ``a fresh project: no install, install command for the v1 hosts, folders proposed and not scanned`` () =
    withFx (fun fx ->
        let d = detect fx None
        Assert.False d.Installed
        Assert.Equal("reins install --host claude,copilot", d.Command)
        Assert.Equal("needed", d.CommandState)
        Assert.Equal("default", d.HostSource)
        Assert.Empty d.OldSkills
        Assert.Empty d.Scanned
        Assert.Equal<string list>(Setup.proposedFolders, d.Proposed |> List.map fst)
        Assert.True(d.Proposed |> List.forall (fun (_, exists) -> not exists)))

[<Fact>]
let ``an existing install with old skills: name, description, tokens, collision, catalog copies skipped`` () =
    withFx (fun fx ->
        install fx "0.1.0"
        oldSkills fx
        // Spec Kit's own skill folders are never listed
        write (Path.Combine(fx.Project, ".claude", "skills", "speckit-plan", "SKILL.md")) (skillMd "speckit-plan" "Spec Kit plan")
        let d = detect fx (Some [ ".claude/skills"; ".github/skills" ])
        Assert.True d.Installed
        Assert.Equal("reins update --preserve-user", d.Command)
        Assert.Equal("needed", d.CommandState)
        Assert.Equal("0.1.0", d.ProjectCatalogVersion)
        Assert.Equal("0.2.0", d.ToolCatalogVersion)
        Assert.Equal<string list>([ ".claude/skills"; ".github/skills" ], d.Scanned)
        // catother is byte-identical to the catalog: not an old skill
        Assert.Equal(2, d.CatalogCopies)
        Assert.Equal<string list>([ "catskill"; "my-notes" ], d.OldSkills |> List.map (fun s -> s.Name))
        let cat = d.OldSkills |> List.find (fun s -> s.Name = "catskill")
        let own = d.OldSkills |> List.find (fun s -> s.Name = "my-notes")
        Assert.True cat.Collides
        Assert.False own.Collides
        Assert.Equal(".claude/skills/my-notes", own.Path)
        Assert.Equal("My own note taking", own.Description)
        Assert.True(own.EstTokens > 0)
        Assert.True(d.OldSkills |> List.forall (fun s -> s.State = "new"))
        // the JSON carries the same facts
        let j = Setup.detectJson d
        Assert.Equal(2, (j["old_skills_to_decide"] |> gv<int>))
        Assert.True((j["old_skills"].AsArray()[0]["collides_with_catalog"] |> gv<bool>)))

[<Fact>]
let ``a skill the human kept as own is not asked again`` () =
    withFx (fun fx ->
        install fx "0.2.0"
        oldSkills fx
        let sk = Path.Combine(fx.Project, ".claude", "skills", "my-notes")
        write (Path.Combine(sk, "SKILL.md")) "---\nname: my-notes\ndescription: My own note taking\ndisable-model-invocation: true\n---\n# my-notes\n"
        let ctx: SkillsCli.Ctx =
            { Target = fx.Project
              Catalog = fx.Catalog
              Term = { Interactive = false; ReadLine = fun () -> None }
              RunApply = fun () -> 0
              Out = ignore
              Err = ignore }
        Assert.Equal(0, SkillsCli.add ctx [ sk; "--class"; "user_command" ])
        let d = detect fx (Some [ ".claude/skills" ])
        Assert.Equal("kept_as_own", (d.OldSkills |> List.find (fun s -> s.Name = "my-notes")).State)
        Assert.Equal("new", (d.OldSkills |> List.find (fun s -> s.Name = "catskill")).State))

[<Fact>]
let ``folders outside the project are refused and never read`` () =
    withFx (fun fx ->
        install fx "0.2.0"
        // a skill outside the project that a careless scan would find
        write (Path.Combine(fx.Root, "outside", "leak", "SKILL.md")) (skillMd "leak" "outside the project")
        let named = [ "../outside"; Path.Combine(fx.Root, "outside"); "~/.claude/skills"; "C:\\Users\\x\\skills"; "a/../../outside"; "." ]
        let d = detect fx (Some named)
        Assert.Empty d.Scanned
        Assert.Empty d.OldSkills
        Assert.Equal(named.Length, d.Refused.Length)
        // a link inside the project that leads out is refused too (skipped where links cannot be made)
        let link = Path.Combine(fx.Project, "linked")
        let made = try Directory.CreateSymbolicLink(link, Path.Combine(fx.Root, "outside")) |> ignore; true with _ -> false
        if made then
            let d2 = detect fx (Some [ "linked" ])
            Assert.Empty d2.OldSkills
            Assert.Equal(1, d2.Refused.Length))

[<Fact>]
let ``detect writes nothing`` () =
    withFx (fun fx ->
        install fx "0.1.0"
        oldSkills fx
        let before = snapshot fx.Project
        detect fx (Some Setup.proposedFolders) |> ignore
        let code, _, _ = run fx [ "detect"; "--json"; "--folders"; ".claude/skills" ]
        Assert.Equal(0, code)
        Assert.Equal<(string * string) list>(before, snapshot fx.Project))

// ---------------------------------------------------------------------------
// FR-010: a lane session in progress
// ---------------------------------------------------------------------------

[<Fact>]
let ``a lane session in progress: the command is shown, human only, not run`` () =
    withFx (fun fx ->
        install fx "0.1.0"
        let lock: RunGuard.RunLock =
            { ProjectRoot = RunGuard.canonicalRoot fx.Project; Session = "s1"; RunId = "r1"; WorkflowId = "pipeline-micro"; Status = "locked"; Reason = None; Hash = "h"
              Gates = [ "review-spec" ]; Conditions = []; Ledger = []; CreatedAt = "t"; Attest = RunGuard.attestHook; GateWords = []; OpenGates = []; AllowlistOwner = None; OtherCode = None }
        Assert.Equal(Ok(), RunGuard.write fx.Project lock)
        let d = detect fx None
        Assert.Equal<(string * string) list>([ "s1", "r1" ], d.LaneSessions)
        Assert.Equal("shown_only", d.CommandState)
        let j = Setup.detectJson d
        Assert.True((j["lane_session"]["in_progress"] |> gv<bool>))
        Assert.True((j["install_step"]["human_only"] |> gv<bool>))
        Assert.Equal("reins update --preserve-user", (j["install_step"]["command"] |> gv<string>))
        let _, text, _ = run fx [ "detect" ]
        Assert.Contains("lane session IN PROGRESS", text)
        Assert.Contains("do not run it", text)
        // the run ends: the same project is no longer blocked
        RunGuard.markEnded fx.Project "s1" "r1" RunGuard.endedCompleted now |> ignore
        Assert.Equal("needed", (detect fx None).CommandState))

// ---------------------------------------------------------------------------
// FR-017: every decision is in the 018 store
// ---------------------------------------------------------------------------

[<Fact>]
let ``each recorded decision appears in gates decisions as kind setup, source chat`` () =
    withFx (fun fx ->
        install fx "0.1.0"
        oldSkills fx
        let rec' step answer extra =
            let code, _, err = run fx ([ "record"; "--step"; step; "--answer"; answer ] @ extra)
            Assert.True((code = 0), err)
        rec' "folders" "yes" [ "--reason"; "scan .claude/skills" ]
        rec' "update" "yes" []
        rec' "old-skill-my-notes" "keep" [ "--saw"; ".claude/skills/my-notes/SKILL.md"; "--recommended"; "keep: no catalog twin" ]
        rec' "old-skill-catskill" "catalog" [ "--reason"; "the catalog one is newer" ]
        let j = decisions fx
        Assert.Equal(4, (j["count"] |> gv<int>))
        let recs = j["records"].AsArray() |> Seq.map (fun n -> n.AsObject()) |> Seq.toList
        Assert.True(recs |> List.forall (fun r -> (r["gate_kind"] |> gv<string>) = "setup" && (r["source"] |> gv<string>) = "chat" && (r["record"] |> gv<string>) = "setup_decision"))
        let skill = recs |> List.find (fun r -> (r["gate"] |> gv<string>) = "setup-old-skill-my-notes")
        Assert.Equal("keep", (skill["answer"] |> gv<string>))
        Assert.Equal("keep: no catalog twin", (skill["recommendations"].AsArray()[0] |> gv<string>))
        let saw = (skill["saw"].AsArray()).[0].AsObject()
        Assert.Equal(".claude/skills/my-notes/SKILL.md", (saw["ref"] |> gv<string>))
        Assert.Equal(64, (saw["sha256"] |> gv<string>).Length)
        // the gate filter finds them by kind, and no chat text or skill body is in any record
        let o, e = new StringWriter(), new StringWriter()
        Assert.Equal(0, GateRecords.runDecisions o e fx.Project [ "--gate"; "setup"; "--target"; fx.Project ])
        Assert.Contains("4 gate decision record(s)", o.ToString())
        let all = Directory.GetFiles(GateRecords.recordsDir fx.Project) |> Array.map File.ReadAllText |> String.concat "\n"
        Assert.DoesNotContain("Body of the skill", all))

[<Fact>]
let ``record refuses an unknown step, a wrong answer and a file outside the project; a new answer supersedes`` () =
    withFx (fun fx ->
        install fx "0.1.0"
        oldSkills fx
        let code1, _, err1 = run fx [ "record"; "--step"; "deploy"; "--answer"; "yes" ]
        Assert.Equal(1, code1)
        Assert.Contains("unknown step", err1)
        let code2, _, err2 = run fx [ "record"; "--step"; "old-skill-x"; "--answer"; "yes" ]
        Assert.Equal(1, code2)
        Assert.Contains("keep | catalog | skip", err2)
        let code3, _, err3 = run fx [ "record"; "--step"; "install"; "--answer"; "yes"; "--saw"; "../outside.md" ]
        Assert.Equal(1, code3)
        Assert.Contains("outside the project", err3)
        let code4, _, _ = run fx [ "record"; "--step"; "install" ]
        Assert.Equal(2, code4)
        Assert.Empty(fst (GateRecords.readAll fx.Project))
        Assert.Equal(0, (let c, _, _ = run fx [ "record"; "--step"; "install"; "--answer"; "no" ] in c))
        Assert.Equal(0, (let c, _, _ = run fx [ "record"; "--step"; "install"; "--answer"; "yes" ] in c))
        let rs = fst (GateRecords.readAll fx.Project)
        Assert.Equal(2, rs.Length)
        let no = rs |> List.find (fun r -> r.Answer = "no")
        let yes = rs |> List.find (fun r -> r.Answer = "yes")
        Assert.Equal(no.Id, yes.Supersedes)
        Assert.Equal("", no.Supersedes))

[<Fact>]
let ``a secret in the reason is redacted before it is stored`` () =
    withFx (fun fx ->
        install fx "0.1.0"
        let secret = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"
        let code, _, _ = run fx [ "record"; "--step"; "tools"; "--answer"; "no"; "--reason"; "token " + secret ]
        Assert.Equal(0, code)
        let files = Directory.GetFiles(GateRecords.recordsDir fx.Project)
        Assert.DoesNotContain(secret, File.ReadAllText files[0])
        Assert.True((fst (GateRecords.readAll fx.Project)).Head.ReasonRedacted))

[<Fact>]
let ``the gate kind of a setup gate is setup`` () =
    Assert.Equal("setup", GateRecords.gateKindOf (Setup.gateOf "old-skill-a"))
    Assert.Equal("setup", GateRecords.gateKindOf "setup")
    Assert.Equal("other", GateRecords.gateKindOf "review-whatever")

// ---------------------------------------------------------------------------
// FR-015, SC-006: the second run changes nothing
// ---------------------------------------------------------------------------

[<Fact>]
let ``a second run on a set-up project asks nothing and changes nothing`` () =
    withFx (fun fx ->
        install fx "0.2.0"
        oldSkills fx
        let folders = Some [ ".claude/skills" ]
        let first = detect fx folders
        Assert.Equal(2, first.OldSkills.Length)
        for s in first.OldSkills do
            let step = "old-skill-" + Path.GetFileName s.Path
            let answer = if s.Collides then "catalog" else "keep"
            Assert.Equal(0, (let c, _, _ = run fx [ "record"; "--step"; step; "--answer"; answer ] in c))
        let before = snapshot fx.Project
        let second = detect fx folders
        // nothing left to ask, the install is in order, the project files are untouched
        Assert.Equal("in_order", second.CommandState)
        Assert.True(second.OldSkills |> List.forall (fun s -> s.State = "decided"))
        Assert.Equal<string list>([ "catalog"; "keep" ], second.OldSkills |> List.map (fun s -> s.Decision) |> List.sort)
        Assert.Equal(0, ((Setup.detectJson second)["old_skills_to_decide"] |> gv<int>))
        Assert.Equal<(string * string) list>(before |> List.filter (fun (p, _) -> not (p.Contains "gate-decisions")), snapshot fx.Project |> List.filter (fun (p, _) -> not (p.Contains "gate-decisions")))
        // no skill folder was deleted or edited by any step here
        Assert.True(File.Exists(Path.Combine(fx.Project, ".claude", "skills", "catskill", "extra.md"))))

[<Fact>]
let ``an install with no catalog version recorded is in order once the human's update is on record`` () =
    withFx (fun fx ->
        write (Path.Combine(fx.Project, "pipeline.manifest.json")) """{"hosts":["claude"]}"""
        Directory.CreateDirectory(Path.Combine(fx.Project, ".agents")) |> ignore
        Assert.Equal("needed", (detect fx None).CommandState)
        Assert.Equal(0, (let c, _, _ = run fx [ "record"; "--step"; "update"; "--answer"; "no" ] in c))
        Assert.Equal("needed", (detect fx None).CommandState)
        Assert.Equal(0, (let c, _, _ = run fx [ "record"; "--step"; "update"; "--answer"; "yes" ] in c))
        Assert.Equal("in_order", (detect fx None).CommandState))

// ---------------------------------------------------------------------------
// FR-015: summary
// ---------------------------------------------------------------------------

[<Fact>]
let ``summary lists every step, an unreported step is skip, a fail needs its next command and exits 1`` () =
    withFx (fun fx ->
        let code, text, _ = run fx [ "summary"; "--step"; "detect=ok"; "--step"; "install=ok"; "--step"; "chat-import=not-available-yet"; "--step"; "code-map=skip:brew install codebase-memory-mcp" ]
        Assert.Equal(0, code)
        let lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        Assert.Equal("Setup summary", lines.Head)
        Assert.Contains("- detect: ok", lines)
        Assert.Contains("- chat-import: not-available-yet", lines)
        Assert.Contains("- code-map: skip (brew install codebase-memory-mcp)", lines)
        Assert.Contains("- tools: skip (not reported)", lines)
        Assert.Equal(Setup.summarySteps.Length + 2, lines.Length)
        let failCode, failText, _ = run fx [ "summary"; "--step"; "tools=fail:brew install gitleaks" ]
        Assert.Equal(1, failCode)
        Assert.Contains("- tools: fail; next: brew install gitleaks", failText)
        Assert.Contains("1 failed step(s)", failText)
        // a fail without its command, an unknown step and an unknown status are bad arguments
        for bad in [ "tools=fail"; "nope=ok"; "tools=done" ] do
            let c, _, err = run fx [ "summary"; "--step"; bad ]
            Assert.Equal(2, c)
            Assert.Contains("setup:", err))

[<Fact>]
let ``a secret in a next command never reaches the summary`` () =
    withFx (fun fx ->
        let secret = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"
        let _, text, _ = run fx [ "summary"; "--step"; "tools=fail:login --token " + secret ]
        Assert.DoesNotContain(secret, text))

// ---------------------------------------------------------------------------
// The skill itself: a user_command skill, delivered to the v1 hosts, within the line budget
// ---------------------------------------------------------------------------

let private repoRoot () =
    let rec up (d: DirectoryInfo | null) =
        match d with
        | null -> failwith "repository root not found"
        | d when File.Exists(Path.Combine(d.FullName, "core", "skills.yml")) -> d.FullName
        | d -> up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

[<Fact>]
let ``the pipeline-setup skill is a user_command skill with the marker, Cursor is not a v1 host`` () =
    let root = repoRoot ()
    let entries, errors = SkillMeta.load root None [] Roles.vocabulary
    Assert.Empty errors
    let e = entries |> List.find (fun x -> x.Name = "pipeline-setup")
    Assert.Equal(SkillMeta.classUserCommand, e.Class)
    Assert.True e.Apply
    let fm = SkillsCli.readFrontmatterKeys (Path.Combine(root, "core", "skills", "pipeline-setup", "SKILL.md"))
    Assert.Equal("true", fm["disable-model-invocation"].Trim())
    Assert.Equal<string list>([ "claude"; "copilot" ], Setup.setupHosts)
    let text = File.ReadAllText(Path.Combine(root, "core", "skills", "pipeline-setup", "SKILL.md")).Replace("\r\n", "\n")
    Assert.True((text.Split('\n').Length <= 80), "the skill holds instructions only")
    // every command the skill shows exists in the CLI help
    for cmd in [ "setup"; "tools"; "skills"; "memory"; "map"; "verify" ] do
        Assert.True((Help.tryFind cmd).IsSome, cmd)

[<Fact>]
let ``latestOf follows the supersedes chain, not the file order of answers written in the same millisecond`` () =
    let at = DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc)
    let a = { GateRecords.basic "p" at "setup" "setup_decision" "setup:update" "" with Id = "zzz-first"; Answer = "no" }
    let b = { GateRecords.basic "p" at "setup" "setup_decision" "setup:update" "" with Id = "aaa-second"; Answer = "yes"; Supersedes = "zzz-first" }
    Assert.Equal(Some "yes", GateRecords.latestOf [ b; a ] |> Option.map (fun d -> d.Answer))
    Assert.Equal(Some "yes", GateRecords.latestOf [ a; b ] |> Option.map (fun d -> d.Answer))
