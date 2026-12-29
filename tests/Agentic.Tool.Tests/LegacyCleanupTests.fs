module Agentic.Tool.Tests.LegacyCleanupTests

// Fixes after T090: history manifest (D1, D2, D11), legacy leftovers, and the minor defects D4 to D17.

open System
open System.IO
open System.Text
open Xunit
open Agentic.Tool

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-legacy-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try
        f root
    finally
        try Directory.Delete(root, true) with _ -> ()

/// Symlinks need a privilege on Windows: a test that needs one returns false and skips that part.
let private tryLink (link: string) (target: string) (isDir: bool) : bool =
    try
        Directory.CreateDirectory(Path.GetDirectoryName link) |> ignore
        if isDir then Directory.CreateSymbolicLink(link, target) |> ignore
        else File.CreateSymbolicLink(link, target) |> ignore
        true
    with _ ->
        false

// ---------------------------------------------------------------------------
// History hashes (the generator scripts/gen-history.ps1 must give the same values)
// ---------------------------------------------------------------------------

[<Fact>]
let ``tree hash test vector matches the generator (CRLF as LF, ordinal order)`` () =
    withTemp (fun root ->
        let dir = Path.Combine(root, "tv")
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(dir).FullName, "a.txt"), Encoding.ASCII.GetBytes "x\r\ny\n")
        write (Path.Combine(dir, "sub", "b.md")) "hello"
        write (Path.Combine(dir, "Z.txt")) "B"
        // pwsh -File scripts/gen-history.ps1 -HashDir <dir> printed this value for the same three files.
        Assert.Equal("159bde8be4ff2e45864004db015fa9ef19370e8fce60d9ece8911ffd45671c6e", History.treeHash dir)
        // The LF file hash equals the hash of the LF bytes.
        Assert.Equal(History.fileHash (Encoding.ASCII.GetBytes "x\ny\n"), History.fileHash (Encoding.ASCII.GetBytes "x\r\ny\n")))

[<Fact>]
let ``agent hash ignores CRLF, BOM and surrounding blank lines`` () =
    let a = History.agentHash (Encoding.UTF8.GetBytes "﻿# dev\r\n\r\nbody\r\n\r\n")
    Assert.Equal(History.agentHashOfText "# dev\n\nbody", a)
    Assert.Equal(OverlayMigrate.hashBody "# dev\n\nbody", a)

[<Fact>]
let ``the committed history manifest records the 0.9.0 catalog and loads`` () =
    let root = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
    let m = History.load root
    for name in [ "openapi-contract"; "azure-devops-cli"; "lib"; "swift-package"; "checkpoint" ] do
        Assert.True(m.Skills.ContainsKey name, $"history has no versions of {name}")
    Assert.True(m.Agents.ContainsKey "developer")
    Assert.True(m.Rules.ContainsKey "spec-kit.mdc")
    // a name the catalog shipped stays known even when no current source has it
    Assert.True((History.knownSkillNames root m).Contains "openapi-contract")

// ---------------------------------------------------------------------------
// Decisions (pure)
// ---------------------------------------------------------------------------

[<Fact>]
let ``decideSkill: canonical leftovers, host copies and unknown names`` () =
    let d = LegacyCleanup.decideSkill
    // canonical .agents/skills/<n>
    Assert.Equal(LegacyCleanup.Keep, d true true true true false true) // still wanted, tool-made: apply refreshes it
    Assert.Equal(LegacyCleanup.Remove, d true true false true true true) // run_only leftover, tool-made
    Assert.Equal(LegacyCleanup.Move, d true true false false true true) // run_only leftover, user-edited
    // E3/E4: a catalog-named copy that matches no tool-made version is never kept in place, never deleted: moved
    Assert.Equal(LegacyCleanup.Move, d true true false false false true) // dropped pack, not tool-made
    Assert.Equal(LegacyCleanup.Move, d true true true false false true) // still wanted, not tool-made: apply reinstalls
    Assert.Equal(LegacyCleanup.Keep, d true false false false false true) // not a catalog name: the user's
    // host copies
    Assert.Equal(LegacyCleanup.Remove, d false true true true false true) // synced host: sync relinks it
    Assert.Equal(LegacyCleanup.Keep, d false true true true false false) // host not synced: keep its copy
    Assert.Equal(LegacyCleanup.Remove, d false true false true true false) // not wanted anywhere
    Assert.Equal(LegacyCleanup.Move, d false true false false true true)
    Assert.Equal(LegacyCleanup.Move, d false true true false false true) // not tool-made user_command copy
    Assert.Equal(LegacyCleanup.Keep, d false false true false false true) // not a catalog name

[<Fact>]
let ``classifyAgentCopy: old core plus catalog pack sections is tool-made, an edit is not`` () =
    let body = "# ios overlay\n\nuse xcodebuild"
    let hashes = Set.singleton (OverlayMigrate.hashBody body)
    let core = "---\nname: dev\n---\n# Developer\n\nold core text\n"
    let coreHashes = Set.singleton (History.agentHashOfText core)
    let host = core + "\n## ios overlay\n\n" + body + "\n"
    let c = LegacyCleanup.classifyAgentCopy hashes [ "ios" ] coreHashes None host
    Assert.True c.ToolMade
    Assert.DoesNotContain("## ios overlay", c.Stripped)
    // the project's own local overlay text is also in .agents/agents/dev.md: still tool-made
    let withLocal = host + "\n## local overlay\n\nmine\n"
    Assert.True (LegacyCleanup.classifyAgentCopy hashes [ "ios" ] coreHashes (Some("x\n## local overlay\n\nmine")) withLocal).ToolMade
    Assert.False (LegacyCleanup.classifyAgentCopy hashes [ "ios" ] coreHashes (Some "x") withLocal).ToolMade
    // an edited core line or an edited pack section
    Assert.False (LegacyCleanup.classifyAgentCopy hashes [ "ios" ] coreHashes None (host.Replace("old core", "my core"))).ToolMade
    let edited = host.Replace("use xcodebuild", "use xcodebuild, my edit")
    let e = LegacyCleanup.classifyAgentCopy hashes [ "ios" ] coreHashes None edited
    Assert.False e.ToolMade
    Assert.DoesNotContain("## ios overlay", e.Stripped)
    Assert.Equal(OverlayMigrate.UserEdited, OverlayMigrate.classify hashes e.Removed.Head)
    // ... unless the project file holds the same edited section (its migration keeps the text)
    Assert.True (LegacyCleanup.classifyAgentCopy hashes [ "ios" ] coreHashes (Some edited) edited).ToolMade

// ---------------------------------------------------------------------------
// LegacyCleanup.run on a project made by an older tool
// ---------------------------------------------------------------------------

[<Fact>]
let ``legacy cleanup removes tool-made leftovers, moves edited run_only copies and keeps user content`` () =
    withTemp (fun root ->
        let cat = Path.Combine(root, "cat")
        let proj = Path.Combine(root, "proj")
        let skill (dir: string) (text: string) = write (Path.Combine(dir, "SKILL.md")) text
        // catalog now (v2) and a recorded old version (v1)
        skill (Path.Combine(cat, "core", "skills", "ro")) "ro v2\n"
        skill (Path.Combine(cat, "core", "skills", "rox")) "rox v2\n"
        skill (Path.Combine(cat, "core", "skills", "uc")) "uc v2\n"
        write (Path.Combine(cat, "core", "agents", "dev.md")) "# dev v2\n"
        write (Path.Combine(cat, "core", "rules", "r.mdc")) "rule v2\n"
        skill (Path.Combine(root, "v1", "ro")) "ro v1\n"
        skill (Path.Combine(root, "v1", "uc")) "uc v1\n"
        let h (d: string) = History.treeHash (Path.Combine(root, "v1", d))
        write
            (History.manifestPath cat)
            ("version: 1\nskills:\n  ro:\n    - " + h "ro" + "\n  uc:\n    - " + h "uc"
             + "\nagents:\n  dev:\n    - " + History.agentHashOfText "# dev v1" + "\nrules:\n  r.mdc:\n    - "
             + History.fileHash (Encoding.UTF8.GetBytes "rule v1\n") + "\n")
        // project
        skill (Path.Combine(proj, ".agents", "skills", "ro")) "ro v1\n"
        skill (Path.Combine(proj, ".agents", "skills", "rox")) "rox EDITED by me\n"
        skill (Path.Combine(proj, ".agents", "skills", "uc")) "uc v1\n"
        skill (Path.Combine(proj, ".agents", "skills", "mine")) "my own skill\n"
        skill (Path.Combine(proj, ".claude", "skills", "uc")) "uc v1\n"
        skill (Path.Combine(proj, ".cursor", "skills", "uc")) "uc v1\n"
        let overlay = "# p overlay\n\npack text"
        write (Path.Combine(proj, ".agents", "agents", "dev.md")) ("# dev v1\n\n## p overlay\n\n" + overlay + "\n")
        write (Path.Combine(proj, ".claude", "agents", "dev.md")) ("# dev v1\n\n## p overlay\n\n" + overlay + "\n")
        write (Path.Combine(proj, ".cursor", "agents", "dev.md")) ("# dev v1\n\n## p overlay\n\n" + overlay + "\n")
        write (Path.Combine(proj, ".windsurf", "agents", "dev.md")) ("# dev v1 with my edit\n\n## p overlay\n\n" + overlay + "\n")
        write (Path.Combine(proj, ".claude", "rules", "r.md")) "rule v1\n"
        write (Path.Combine(proj, ".claude", "rules", "own.md")) "my rule\n"
        let linked = tryLink (Path.Combine(proj, ".claude", "skills", "ro")) (Path.Combine("..", "..", ".agents", "skills", "ro")) true
        let out = ResizeArray<string>()
        let err = ResizeArray<string>()
        let migrated = ResizeArray<string>()
        LegacyCleanup.run
            { Target = proj
              Catalog = cat
              History = History.load cat
              Expected = set [ "uc" ]
              MustLeave = set [ "ro"; "rox" ]
              SyncedHosts = [ "claude"; "windsurf" ]
              HostChanges = true
              PackNames = [ "p" ]
              OverlayHashes = Set.singleton (OverlayMigrate.hashBody overlay)
              MigrateSection = fun agent shown _ -> migrated.Add($"{agent}:{shown}")
              PreviousHome = None
              Out = out.Add
              Err = err.Add }
        let exists (rel: string) = Directory.Exists(Path.Combine(proj, rel)) || File.Exists(Path.Combine(proj, rel))
        Assert.False(exists ".agents/skills/ro") // tool-made run_only leftover
        Assert.False(exists ".agents/skills/rox") // moved, not deleted
        Assert.Equal("rox EDITED by me\n", File.ReadAllText(Path.Combine(proj, ".agents", "custom", "migrated", "rox", "SKILL.md")))
        Assert.Contains(err, fun l -> l.Contains(".agents/skills/rox -> .agents/custom/migrated/rox/") && l.Contains("reins skills add") && l.Contains("name:"))
        Assert.True(exists ".agents/skills/uc") // wanted: apply refreshes it
        Assert.True(exists ".agents/skills/mine") // not a catalog name
        Assert.False(exists ".claude/skills/uc") // synced host: sync links it again
        Assert.True(exists ".cursor/skills/uc") // cursor is not synced: its copy stays
        if linked then Assert.False(Path.Exists(Path.Combine(proj, ".claude", "skills", "ro")) || exists ".claude/skills/ro")
        Assert.False(exists ".claude/agents/dev.md") // tool-made copy of a synced host
        let cursorDev = File.ReadAllText(Path.Combine(proj, ".cursor", "agents", "dev.md"))
        Assert.DoesNotContain("## p overlay", cursorDev) // kept (not synced), sections stripped
        let windsurfDev = File.ReadAllText(Path.Combine(proj, ".windsurf", "agents", "dev.md"))
        Assert.Contains("with my edit", windsurfDev) // user-edited: kept
        Assert.DoesNotContain("## p overlay", windsurfDev)
        Assert.Contains(err, fun l -> l.Contains(".windsurf/agents/dev.md") && l.Contains("kept"))
        Assert.Empty migrated // the pack section is a catalog version
        Assert.False(exists ".claude/rules/r.md")
        Assert.True(exists ".claude/rules/own.md"))

/// A catalog of the D shape (spec-kit run_only, sdlc-orchestrator without scripts/templates) with the pre-D
/// versions recorded in history, and a project installed before D.
let private preDFixture (root: string) (editSpecKit: bool) (editOrchestrator: bool) =
    let cat = Path.Combine(root, "cat")
    let proj = Path.Combine(root, "proj")
    let skill (dir: string) (text: string) = write (Path.Combine(dir, "SKILL.md")) text
    skill (Path.Combine(cat, "core", "skills", "spec-kit")) "spec-kit v2\n"
    skill (Path.Combine(cat, "core", "skills", "sdlc-orchestrator")) "orchestrator v2\n"
    let old = Path.Combine(root, "v1")
    skill (Path.Combine(old, "spec-kit")) "spec-kit v1\n"
    skill (Path.Combine(old, "sdlc-orchestrator")) "orchestrator v1\n"
    write (Path.Combine(old, "sdlc-orchestrator", "scripts", "run-dev-gate.ps1")) "gate v1\n"
    write (Path.Combine(old, "sdlc-orchestrator", "templates", "plan.md")) "template v1\n"
    let h (d: string) = History.treeHash (Path.Combine(old, d))
    write (History.manifestPath cat) ("version: 1\nskills:\n  spec-kit:\n    - " + h "spec-kit" + "\n  sdlc-orchestrator:\n    - " + h "sdlc-orchestrator" + "\n")
    let copy (name: string) =
        for f in Directory.GetFiles(Path.Combine(old, name), "*", SearchOption.AllDirectories) do
            let dst = Path.Combine(proj, ".agents", "skills", name, Path.GetRelativePath(Path.Combine(old, name), f))
            write dst (File.ReadAllText f)
    copy "spec-kit"
    copy "sdlc-orchestrator"
    if editSpecKit then write (Path.Combine(proj, ".agents", "skills", "spec-kit", "SKILL.md")) "spec-kit EDITED\n"
    if editOrchestrator then write (Path.Combine(proj, ".agents", "skills", "sdlc-orchestrator", "scripts", "run-dev-gate.ps1")) "my gate\n"
    let out = ResizeArray<string>()
    let err = ResizeArray<string>()
    LegacyCleanup.run
        { Target = proj
          Catalog = cat
          History = History.load cat
          Expected = set [ "sdlc-orchestrator" ]
          MustLeave = set [ "spec-kit" ]
          SyncedHosts = [ "claude" ]
          HostChanges = true
          PackNames = []
          OverlayHashes = Set.empty
          MigrateSection = fun _ _ _ -> ()
          PreviousHome = None
          Out = out.Add
          Err = err.Add }
    proj, out, err

[<Fact>]
let ``update after D removes the tool-made spec-kit copy and the orchestrator's old scripts and templates`` () =
    withTemp (fun root ->
        let proj, out, err = preDFixture root false false
        let at (rel: string) = Path.Combine(proj, ".agents", "skills", rel)
        Assert.False(Directory.Exists(at "spec-kit"))
        Assert.True(File.Exists(at "sdlc-orchestrator/SKILL.md")) // still wanted: apply refreshes it
        Assert.False(Directory.Exists(at "sdlc-orchestrator/scripts"))
        Assert.False(Directory.Exists(at "sdlc-orchestrator/templates"))
        Assert.Contains(out, fun l -> l.Contains(".agents/skills/sdlc-orchestrator") && l.Contains("2 file(s)"))
        Assert.Empty(err))

[<Fact>]
let ``update after D moves an edited spec-kit and an edited orchestrator copy, with one summary WARN`` () =
    withTemp (fun root ->
        let proj, _, err = preDFixture root true true
        let at (rel: string) = Path.Combine(proj, ".agents", "skills", rel)
        let migrated (rel: string) = Path.Combine(proj, ".agents", "custom", "migrated", rel)
        Assert.False(Directory.Exists(at "spec-kit"))
        Assert.Equal("spec-kit EDITED\n", File.ReadAllText(migrated "spec-kit/SKILL.md"))
        // E3: the edited orchestrator (old scripts and templates included) leaves the shared folder whole, never
        // deleted; apply then installs the current catalog version there.
        Assert.False(Directory.Exists(at "sdlc-orchestrator"))
        Assert.Equal("my gate\n", File.ReadAllText(migrated "sdlc-orchestrator/scripts/run-dev-gate.ps1"))
        Assert.True(File.Exists(migrated "sdlc-orchestrator/templates/plan.md"))
        // E4: one summary WARN, no per-skill "edited by hand?" line
        let w = Assert.Single(err)
        Assert.StartsWith("WARN 2 skill copies (", w)
        Assert.Contains("did not match any recorded version", w)
        Assert.Contains("migrated/spec-kit", w)
        Assert.Contains("migrated/sdlc-orchestrator", w)
        Assert.DoesNotContain("edited by hand", w))

[<Fact>]
let ``E3 a copy equal to the previous pipeline.home's source is tool-made, so it is removed or pruned silently`` () =
    withTemp (fun root ->
        let cat = Path.Combine(root, "cat")
        let old = Path.Combine(root, "oldhome")
        let proj = Path.Combine(root, "proj")
        let skill (dir: string) (text: string) = write (Path.Combine(dir, "SKILL.md")) text
        // current catalog: no history at all
        skill (Path.Combine(cat, "core", "skills", "sdlc-orchestrator")) "orchestrator v2\n"
        skill (Path.Combine(cat, "core", "skills", "spec-kit")) "spec-kit v2\n"
        skill (Path.Combine(cat, "packs", "p", "skills", "openapi-contract")) "openapi v2\n"
        // the home the old install was made from (a build whose hashes history.yml never recorded)
        skill (Path.Combine(old, "core", "skills", "sdlc-orchestrator")) "orchestrator v1\n"
        write (Path.Combine(old, "core", "skills", "sdlc-orchestrator", "templates", "intake.md")) "micro short fast full spike\n"
        skill (Path.Combine(old, "core", "skills", "spec-kit")) "spec-kit v1\n"
        skill (Path.Combine(old, "packs", "p", "skills", "openapi-contract")) "openapi v1\n"
        for name, src in [ "sdlc-orchestrator", Path.Combine(old, "core", "skills", "sdlc-orchestrator")
                           "spec-kit", Path.Combine(old, "core", "skills", "spec-kit")
                           "openapi-contract", Path.Combine(old, "packs", "p", "skills", "openapi-contract") ] do
            for f in Directory.GetFiles(src, "*", SearchOption.AllDirectories) do
                write (Path.Combine(proj, ".agents", "skills", name, Path.GetRelativePath(src, f))) (File.ReadAllText f)
        let run (previous: string option) =
            let out = ResizeArray<string>()
            let err = ResizeArray<string>()
            LegacyCleanup.run
                { Target = proj
                  Catalog = cat
                  History = History.load cat
                  Expected = set [ "sdlc-orchestrator"; "openapi-contract" ]
                  MustLeave = set [ "spec-kit" ]
                  SyncedHosts = [ "claude" ]
                  HostChanges = true
                  PackNames = [ "p" ]
                  OverlayHashes = Set.empty
                  MigrateSection = fun _ _ _ -> ()
                  PreviousHome = previous
                  Out = out.Add
                  Err = err.Add }
            out, err
        let out, err = run (Some old)
        let at (rel: string) = Path.Combine(proj, ".agents", "skills", rel)
        Assert.Empty(err)
        Assert.False(Directory.Exists(at "spec-kit")) // tool-made run_only leftover: removed
        Assert.True(File.Exists(at "sdlc-orchestrator/SKILL.md")) // still wanted: apply refreshes it
        Assert.False(Directory.Exists(at "sdlc-orchestrator/templates")) // dropped files pruned
        Assert.True(File.Exists(at "openapi-contract/SKILL.md"))
        Assert.False(Directory.Exists(Path.Combine(proj, ".agents", "custom")))
        Assert.Contains(out, fun l -> l.Contains("removed .agents/skills/spec-kit"))
        // the same copies with no previous home (it is gone): moved, one WARN, nothing deleted
        Directory.Delete(at "sdlc-orchestrator", true)
        write (at "sdlc-orchestrator/SKILL.md") "orchestrator v1\n"
        write (at "sdlc-orchestrator/templates/intake.md") "micro short fast full spike\n"
        let _, err2 = run None
        let w = Assert.Single(err2)
        Assert.Contains("2 skill copies (openapi-contract, sdlc-orchestrator)", w)
        Assert.True(File.Exists(Path.Combine(proj, ".agents", "custom", "migrated", "sdlc-orchestrator", "templates", "intake.md")))
        Assert.True(File.Exists(Path.Combine(proj, ".agents", "custom", "migrated", "openapi-contract", "SKILL.md")))
        Assert.False(Directory.Exists(at "sdlc-orchestrator"))
        // V7 never reads .agents/custom/: the moved templates are no literal-list hit
        let lanes : Lanes.Lane list =
            [ for id in [ "micro"; "short"; "fast"; "full"; "spike" ] ->
                  { Lane = id; Workflow = "pipeline-" + id; Layer = Lanes.Core; SourceDir = ""; Path = ""; When = ""; CostRank = 0
                    RisksIfWrong = ""; DeliversCode = true; Order = 0; StepRoles = []; Budgets = None; FeatureOwner = false; SelfStart = false; ReviewRounds = None } ]
        Assert.Empty(Verify.literalListHits proj lanes))

[<Fact>]
let ``moveToMigrated never overwrites an earlier moved copy`` () =
    withTemp (fun proj ->
        write (Path.Combine(proj, "a", "x", "SKILL.md")) "1"
        write (Path.Combine(proj, "b", "x", "SKILL.md")) "2"
        Assert.Equal(".agents/custom/migrated/x", LegacyCleanup.moveToMigrated proj "x" (Path.Combine(proj, "a", "x")))
        Assert.Equal(".agents/custom/migrated/x-2", LegacyCleanup.moveToMigrated proj "x" (Path.Combine(proj, "b", "x")))
        Assert.Equal("1", File.ReadAllText(Path.Combine(proj, ".agents", "custom", "migrated", "x", "SKILL.md"))))

// ---------------------------------------------------------------------------
// Minor defects
// ---------------------------------------------------------------------------

[<Fact>]
let ``D13 local overlay at EOF without a final newline stays byte-identical`` () =
    let local = "## local overlay\r\n\r\nmine\r\n## user second\r\nlast line without newline"
    let merged = OverlayPreserve.mergeLocalOverlay "# catalog\n\nbody\n" ("# old\n\n" + local)
    Assert.EndsWith("\n\n" + local, merged)
    Assert.StartsWith("# catalog\n\nbody\n", merged)
    // idempotent: merging again gives the same bytes
    Assert.Equal(merged, OverlayPreserve.mergeLocalOverlay "# catalog\n\nbody\n" merged)

[<Fact>]
let ``D17 enforce puts the user's bytes back when only the formatting changed`` () =
    withTemp (fun proj ->
        let file = Path.Combine(proj, ".claude", "settings.json")
        let mine = "{\"permissions\": {\"allow\": [\"Bash(ls)\"]}, \"hooks\": {}}\n"
        write file mine
        let backup = Settings.snapshot proj
        // a step re-serialises the same JSON with another layout
        File.WriteAllText(file, "{\n  \"permissions\": {\n    \"allow\": [\n      \"Bash(ls)\"\n    ]\n  },\n  \"hooks\": {}\n}")
        Assert.Empty(Settings.enforce proj backup)
        Assert.Equal(mine, File.ReadAllText file))

[<Fact>]
let ``D4 a failed shell step shows its own FAIL line`` () =
    let state =
        Text.Json.Nodes.JsonNode.Parse(
            """{"run_id":"r1","status":"failed","error":"Shell command exited with code 1.","step_results":{"specify-ready":{"type":"shell","status":"failed","error":"Shell command exited with code 1.","output":{"exit_code":1,"stdout":"ERROR unknown command: tools\nFAIL the reins binary on PATH has no 'tools' command\n","stderr":""}}}}"""
        )
    let e = Steps.parseEngineState (state :?> Text.Json.Nodes.JsonObject)
    let text = Steps.failureText e
    Assert.Contains("Shell command exited with code 1.", text)
    Assert.Contains("step 'specify-ready': FAIL the reins binary on PATH has no 'tools' command", text)
    Assert.Contains(text, Steps.nextLine "s1" (Steps.EngineFailed(None, text)))

[<Fact>]
let ``D6 a module path that is a link into another agent's folder does not resolve inside`` () =
    withTemp (fun proj ->
        write (Path.Combine(proj, ".agents", "agents", "architect", "modules", "design", "SKILL.md")) "x"
        write (Path.Combine(proj, ".agents", "agents", "developer", "modules", "own", "SKILL.md")) "y"
        Assert.True(Steps.resolvesInsideAgent proj "developer" ".agents/agents/developer/modules/own/SKILL.md")
        let link = Path.Combine(proj, ".agents", "agents", "developer", "modules", "linkmod")
        if tryLink link (Path.Combine("..", "..", "architect", "modules", "design")) true then
            Assert.False(Steps.resolvesInsideAgent proj "developer" ".agents/agents/developer/modules/linkmod/SKILL.md")
            let r =
                Steps.resolvePlacedChecked
                    "developer"
                    []
                    [ "linkmod" ]
                    (fun p -> File.Exists(Path.Combine(proj, p)))
                    (Steps.resolvesInsideAgent proj "developer")
            match r with
            | Error bad -> Assert.Equal("outside", bad.Why)
            | Ok _ -> failwith "a linked module path must be refused"
            let f = Assert.Single(Verify.agentFolderLinkFindings proj)
            Assert.Equal(Verify.Fail, f.Severity)
            Assert.Contains("developer/modules/linkmod", f.Message))

[<Fact>]
let ``D7 step done needs the index when the lock places modules`` () =
    let item kind : Placement.Item =
        { Agent = "developer"; Kind = kind; Name = "m"; Layer = "catalog"; Source = "core/skills/m"; Files = Map.empty; SourceDir = "" }
    match Steps.missingIndexRefusal "developer" [ item Placement.kindModule ] false with
    | Some msg ->
        Assert.Contains(".agents/agents/developer/modules/INDEX.md", msg)
        Assert.Contains("reins update", msg)
    | None -> failwith "expected a refusal"
    Assert.True((Steps.missingIndexRefusal "developer" [ item Placement.kindModule ] true).IsNone)
    Assert.True((Steps.missingIndexRefusal "developer" [ item Placement.kindSkill ] false).IsNone)

[<Fact>]
let ``D9 apply then sync; a failed sync names the command`` () =
    let err = ResizeArray<string>()
    let synced = ref 0
    Assert.Equal(0, SkillsCli.applyThenSync (fun () -> 0) (fun () -> synced.Value <- synced.Value + 1; 0) err.Add "/p")
    Assert.Equal(1, synced.Value)
    Assert.Equal(1, SkillsCli.applyThenSync (fun () -> 0) (fun () -> 1) err.Add "/p")
    Assert.Contains(err, fun l -> l.Contains("reins sync --target"))
    Assert.Equal(2, SkillsCli.applyThenSync (fun () -> 2) (fun () -> failwith "no sync after a failed apply") err.Add "/p")

[<Fact>]
let ``D10 a module applies_to with an unknown role is a module error naming the role`` () =
    withTemp (fun cat ->
        write (Path.Combine(cat, "core", "skills.yml")) "version: 1\nskills: []\n"
        write
            (Path.Combine(cat, "core", "skills", "mod-x", "SKILL.md"))
            "---\nname: mod-x\ndescription: Load when testing module role checks here\napplies_to: [implement, wizard]\n---\nbody\n"
        let entries, errors = SkillMeta.load cat None [] Roles.vocabulary
        let e = Assert.Single(errors)
        Assert.StartsWith("module: 'mod-x'", e)
        Assert.Contains("'wizard'", e)
        Assert.True(SkillMeta.isModule (entries |> List.find (fun x -> x.Name = "mod-x"))))

[<Fact>]
let ``D8 and D12 project skill findings`` () =
    withTemp (fun proj ->
        let src = Path.Combine(proj, ".agents", "custom", "skills")
        write (Path.Combine(src, "uc", "SKILL.md")) "---\nname: uc\ndescription: d\napplies_to: [implement]\n---\n"
        let mk name cls : SkillMeta.SkillEntry =
            { Name = name; Layer = "project"; Class = cls; Roles = SkillMeta.RoleList []; AppliesTo = []
              SourceDir = Path.Combine(src, name); Support = false; Apply = true; StableScripts = false; UsedBy = []; Description = "" }
        let found = Verify.projectSkillFindings [ mk "uc" "user_command"; mk "gone" "run_only" ]
        let uc = found |> List.find (fun f -> f.Message.Contains("'uc'"))
        Assert.Equal(Verify.Fail, uc.Severity)
        Assert.Contains("applies_to", uc.Message)
        let gone = found |> List.find (fun f -> f.Message.Contains("'gone'"))
        Assert.Equal(Verify.Warn, gone.Severity)
        Assert.Contains("reins skills remove gone", gone.Message)
        Assert.True(SkillMeta.hasAppliesTo (Path.Combine(src, "uc", "SKILL.md"))))

[<Fact>]
let ``D11 a catalog skill of a pack that is not enabled is not called hand-dropped`` () =
    withTemp (fun proj ->
        write (Path.Combine(proj, ".agents", "skills", "xcode-build", "SKILL.md")) "x"
        let f = Assert.Single(Verify.hostDirFindingsWith (fun n -> n = "xcode-build") [] proj)
        Assert.Equal(Verify.Warn, f.Severity)
        Assert.DoesNotContain("hand-dropped", f.Message)
        Assert.Contains("reins update", f.Message))

[<Fact>]
let ``D5 module and skill copies in shared folders are flagged`` () =
    withTemp (fun proj ->
        let m : SkillMeta.SkillEntry =
            { Name = "mod-a"; Layer = "catalog"; Class = "run_only"; Roles = SkillMeta.RoleList [ "implement" ]; AppliesTo = [ "implement" ]
              SourceDir = "/cat/core/skills/mod-a"; Support = false; Apply = true; StableScripts = false; UsedBy = []; Description = "d" }
        write (Path.Combine(proj, ".agents", "modules", "mod-a", "SKILL.md")) "x"
        write (Path.Combine(proj, ".agents", "scripts", "mod-a", "SKILL.md")) "x"
        write (Path.Combine(proj, ".agents", "scripts", "openapi-contract", "validate.ps1")) "x"
        write (Path.Combine(proj, ".agents", "scripts", "openapi-contract", "extra.txt")) "x"
        write (Path.Combine(proj, ".agents", "scripts", "lib", "PipelineScripts.ps1")) "x"
        let found = Verify.sharedFolderFindings [ m ] proj (Map.ofList [ "openapi-contract", set [ "validate.ps1" ] ])
        Assert.Equal(2, found |> List.filter (fun f -> f.Check = "V10" && f.Severity = Verify.Fail) |> List.length)
        Assert.Contains(found, fun f -> f.Message.Contains(".agents/modules/mod-a"))
        Assert.Contains(found, fun f -> f.Message.Contains(".agents/scripts/mod-a"))
        Assert.Contains(found, fun f -> f.Severity = Verify.Warn && f.Message.Contains("extra.txt"))
        Assert.DoesNotContain(found, fun f -> f.Message.Contains("scripts/lib")))

[<Fact>]
let ``D16 the project's own skills are tool-known, never offered as overlays`` () =
    withTemp (fun root ->
        let cat = Path.Combine(root, "cat")
        write (Path.Combine(cat, "core", "skills.yml")) "version: 1\nskills: []\n"
        let proj = Path.Combine(root, "proj")
        write (Path.Combine(proj, ".agents", "custom", "skills.yml")) "version: 1\nskills:\n  - { name: uc-ok, class: user_command, roles: [] }\n"
        Assert.Contains("uc-ok", Apply.toolKnownSkillNames proj cat))

[<Fact>]
let ``V11 also reads the host agent folders`` () =
    withTemp (fun proj ->
        write (Path.Combine(proj, ".agents", "agents", "developer.md")) "# dev\n"
        write (Path.Combine(proj, ".claude", "agents", "developer.md")) "# dev\n\n## ios overlay\n\nx\n"
        let hits = Verify.v11Hits proj [ "ios" ]
        let (file, line, pack) = Assert.Single(hits)
        Assert.Equal(".claude/agents/developer.md", file)
        Assert.Equal(3, line)
        Assert.Equal("ios", pack))

[<Fact>]
let ``D10 a skill folder that is neither declared nor a readable module is an error`` () =
    withTemp (fun cat ->
        write (Path.Combine(cat, "core", "skills.yml")) "version: 1\nskills: []\n"
        // an empty SKILL.md (no frontmatter, so no applies_to): T090 A5 wrote such a file by accident
        write (Path.Combine(cat, "packs", "p", "skills", "broken-mod", "SKILL.md")) ""
        write (Path.Combine(cat, "packs", "p", "skills.yml")) "version: 1\nskills: []\n"
        let _, errors = SkillMeta.load cat None [ "p" ] Roles.vocabulary
        let e = Assert.Single(errors)
        Assert.StartsWith("skill_class: skill folder 'broken-mod' (packs/p/skills/broken-mod)", e))

[<Fact>]
let ``D13 a stripped tail section leaves the kept text's own line end, not a CRLF from elsewhere`` () =
    let body = "# p overlay\n\npack"
    let content = "## local overlay\r\nmine\r\nlast line\n\n## p overlay\n\n" + body + "\n"
    let stripped, removed = OverlayMigrate.stripInstalled (Set.singleton (OverlayMigrate.hashBody body)) [ "p" ] content
    Assert.Single(removed) |> ignore
    Assert.Equal("## local overlay\r\nmine\r\nlast line\n", stripped)

// ---------------------------------------------------------------------------
// N1 path safety (PathSafety.fs)
// ---------------------------------------------------------------------------

let private treeOf (dir: string) =
    Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories)
    |> Array.map (fun p -> Path.GetRelativePath(dir, p), (if File.Exists p then File.ReadAllText p else "<dir>"))
    |> Array.sort

[<Fact>]
let ``N1 a whole-folder link into another project is removed, never written through`` () =
    withTemp (fun root ->
        let other = Path.Combine(root, "orig")
        let proj = Path.Combine(root, "copy")
        write (Path.Combine(other, ".agents", "skills", "lib", "x.ps1")) "orig"
        Directory.CreateDirectory(Path.Combine(proj, ".claude")) |> ignore
        if tryLink (Path.Combine(proj, ".claude", "skills")) (Path.Combine(other, ".agents", "skills")) true then
            let before = treeOf other
            let warns = ResizeArray<string>()
            let fixes = PathSafety.repairLinks proj (fun _ _ -> true) warns.Add
            Assert.Single(fixes) |> ignore
            Assert.Contains(warns, fun w -> w.Contains(".claude/skills") && w.Contains("outside the project"))
            Assert.False(PathSafety.isLink (Path.Combine(proj, ".claude", "skills")))
            Assert.True(Directory.Exists(Path.Combine(proj, ".claude", "skills"))) // rebuilt as a real, empty folder
            Assert.Equal<(string * string)[]>(before, treeOf other))

[<Fact>]
let ``N1 the write guard refuses a path whose parent resolves outside the project, also through a link chain`` () =
    withTemp (fun root ->
        let outside = Path.Combine(root, "outside")
        let proj = Path.Combine(root, "proj")
        Directory.CreateDirectory outside |> ignore
        Directory.CreateDirectory(Path.Combine(proj, ".agents")) |> ignore
        let a = Path.Combine(proj, ".agents", "a")
        let b = Path.Combine(proj, ".agents", "b")
        if tryLink b outside true && tryLink a b true then
            Assert.Equal(PathSafety.realPath outside, PathSafety.realPath a)
            PathSafety.setRoot proj
            try
                Assert.Throws<PathSafety.UnsafePath>(fun () -> PathSafety.writeAllText (Path.Combine(a, "f.txt")) "x") |> ignore
                Assert.Throws<PathSafety.UnsafePath>(fun () -> PathSafety.SafeDir.CreateDirectory(Path.Combine(a, "d")) |> ignore) |> ignore
                // inside the project works
                PathSafety.writeAllText (Path.Combine(proj, ".agents", "ok.txt")) "ok"
                // deleting the link deletes the link only
                PathSafety.SafeDir.Delete(a, true)
                Assert.True(Directory.Exists outside)
            finally
                PathSafety.clearRoot ()
            Assert.Empty(Directory.GetFileSystemEntries outside))

[<Fact>]
let ``N1 recursive delete never traverses a link (junction-like reparse point counts as a link)`` () =
    withTemp (fun root ->
        let outside = Path.Combine(root, "keep")
        write (Path.Combine(outside, "precious.txt")) "keep me"
        let dir = Path.Combine(root, "proj", "tree")
        write (Path.Combine(dir, "a.txt")) "a"
        let link = Path.Combine(dir, "sub", "toKeep")
        if tryLink link outside true then
            Assert.True(DirectoryInfo(link).Attributes.HasFlag FileAttributes.ReparsePoint)
            Assert.True(PathSafety.isLink link)
            PathSafety.deleteTree dir
            Assert.False(Directory.Exists dir)
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(outside, "precious.txt"))))

[<Fact>]
let ``N1 a self-looping link and a link into itself are found and removed`` () =
    withTemp (fun proj ->
        Directory.CreateDirectory(Path.Combine(proj, ".claude", "skills")) |> ignore
        let loop = Path.Combine(proj, ".claude", "skills", "lib")
        let into = Path.Combine(proj, ".claude")
        Directory.CreateDirectory(Path.Combine(proj, ".claude-real", "x")) |> ignore
        if tryLink loop "lib" true then
            Assert.Throws<PathSafety.UnsafePath>(fun () -> PathSafety.realPath (Path.Combine(loop, "f")) |> ignore) |> ignore
            let fixes = PathSafety.repairLinks proj (fun _ _ -> true) ignore
            Assert.Contains(fixes, fun f -> f.Link = loop && f.Reason.StartsWith("loops"))
            Assert.False(PathSafety.isLink loop)
        if tryLink (Path.Combine(proj, ".cursor")) (Path.Combine(proj, ".cursor", "inner")) true then
            Assert.True((PathSafety.classifyLink (PathSafety.realPath proj) (Path.Combine(proj, ".cursor"))).IsSome)
        ignore into)

[<Fact>]
let ``D14 only the old sync's whole-folder link of a host that is not installed is removed`` () =
    withTemp (fun proj ->
        Directory.CreateDirectory(Path.Combine(proj, ".agents", "agents")) |> ignore
        Directory.CreateDirectory(Path.Combine(proj, ".agents", "skills")) |> ignore
        Directory.CreateDirectory(Path.Combine(proj, ".windsurf")) |> ignore
        Directory.CreateDirectory(Path.Combine(proj, "mine")) |> ignore
        let a = Path.Combine(proj, ".windsurf", "agents")
        let s = Path.Combine(proj, ".windsurf", "skills")
        if tryLink a (Path.Combine(proj, ".agents", "agents")) true && tryLink s (Path.Combine(proj, "mine")) true then
            let warns = ResizeArray<string>()
            PathSafety.removeOldHostFolderLinks proj [ "claude"; "cursor" ] ignore warns.Add
            Assert.False(Path.Exists a || PathSafety.isLink a)
            Assert.True(PathSafety.isLink s) // not the old pattern: left, WARN
            Assert.Contains(warns, fun w -> w.Contains(".windsurf/skills"))
            // an installed host keeps its links
            Directory.CreateDirectory(Path.Combine(proj, ".cursor")) |> ignore
            let c = Path.Combine(proj, ".cursor", "agents")
            if tryLink c (Path.Combine(proj, ".agents", "agents")) true then
                PathSafety.removeOldHostFolderLinks proj [ "cursor" ] ignore ignore
                Assert.True(PathSafety.isLink c))

[<Fact>]
let ``N3 a support folder without used_by stops apply before any change`` () =
    withTemp (fun root ->
        let cat = Path.Combine(root, "cat")
        write (Path.Combine(cat, "core", "skills.yml")) "version: 1\nskills: []\n"
        write (Path.Combine(cat, "packs", "p", "skills.yml")) "version: 1\nskills:\n  - { name: lib, support: true }\n"
        let errors = Apply.validateBeforeChanges cat (Path.Combine(root, "proj")) [ "p" ]
        Assert.Contains(errors, fun e -> e.Contains("'lib'") && e.Contains("used_by")))

[<Fact>]
let ``every shipped lane passes the lane rules, micro runs verify before closeout`` () =
    let root = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
    let discovery = Lanes.discover root [] None
    Assert.NotEmpty(discovery.Lanes)
    for l in discovery.Lanes do
        match Lanes.loadYamlRoot (Path.Combine(l.SourceDir, "workflow.yml")) with
        | Ok r ->
            let ps = Verify.laneRuleProblems l.DeliversCode r
            Assert.True(ps.IsEmpty, l.Lane + ": " + String.Join("; ", ps))
        | Error e -> failwith e
    let micro = File.ReadAllText(Path.Combine(root, "core", "workflows", "pipeline-micro", "workflow.yml"))
    Assert.True(micro.IndexOf("id: review-impl") < micro.IndexOf("id: verify") && micro.IndexOf("id: verify") < micro.IndexOf("id: closeout"))

[<Fact>]
let ``E16 a user's link with a name the tool does not manage is never removed, even when it resolves outside`` () =
    withTemp (fun root ->
        let orig = Path.Combine(root, "orig")
        let proj = Path.Combine(root, "copy")
        write (Path.Combine(orig, ".agents", "skills", "checkpoint", "SKILL.md")) "x"
        Directory.CreateDirectory(Path.Combine(proj, ".claude", "skills")) |> ignore
        let mine = Path.Combine(proj, ".claude", "skills", "abs-link")
        let oldSync = Path.Combine(proj, ".claude", "skills", "checkpoint")
        let named = Path.Combine(proj, ".claude", "skills", "openapi-contract")
        if tryLink mine (Path.Combine(orig, ".agents", "skills", "checkpoint")) true
           && tryLink oldSync (Path.Combine(orig, ".agents", "skills", "checkpoint")) true
           && tryLink named (Path.Combine(orig, "somewhere")) true then
            let managed (kind: string) (name: string) = kind = "skills" && (name = "checkpoint" || name = "openapi-contract")
            let warns = ResizeArray<string>()
            let fixes = PathSafety.repairLinks proj managed warns.Add
            Assert.True(PathSafety.isLink mine) // not a managed name: untouched, no message
            Assert.DoesNotContain(warns, fun w -> w.Contains("abs-link"))
            Assert.False(PathSafety.isLink oldSync) // the old sync's link of a catalog name: removed
            Assert.Contains(fixes, fun f -> f.Link = oldSync)
            Assert.True(PathSafety.isLink named) // a catalog name, but not the old sync's target: left, WARN
            Assert.Contains(warns, fun w -> w.Contains(".claude/skills/openapi-contract") && w.Contains("left as is")))

[<Fact>]
let ``E13 the on-disk spelling of a path is used on a case-insensitive file system`` () =
    withTemp (fun root ->
        write (Path.Combine(root, "src", "a.txt")) "a"
        let upper = Path.Combine(root, "SRC", "A.txt")
        let real = PathSafety.onDiskCase upper
        if File.Exists upper then
            // case-insensitive (macOS default, Windows): the spelling the directory lists
            Assert.Equal(Path.Combine(PathSafety.onDiskCase root, "src", "a.txt"), real)
        else
            Assert.Equal(Path.GetFullPath upper, real)
        // a path that does not exist keeps its tail
        Assert.EndsWith(Path.Combine("src", "new", "B.txt"), PathSafety.onDiskCase (Path.Combine(root, "src", "new", "B.txt"))))

[<Fact>]
let ``E13 only a file system that gives the stored name is asked for it, folder by folder`` () =
    withTemp (fun root ->
        let root = PathSafety.onDiskCase root
        write (Path.Combine(root, "mnt", "src", "a.txt")) "a"
        // the volume at mnt answers with the spelling it was asked with, as ExFAT and FAT do; what is above it does not
        let onVolume (p: string) = p.StartsWith(Path.Combine(root, "mnt"), StringComparison.OrdinalIgnoreCase)
        let stored (p: string) = if onVolume p then Path.GetFileName p |> Option.ofObj else PathSafety.storedName p
        let asked = Path.Combine(root, "mnt", "SRC", "A.txt")
        if File.Exists asked then
            let spelled (gives: string -> bool) = PathSafety.onDiskCaseWith gives stored asked
            Assert.Equal(asked, spelled (fun _ -> true)) // the fault this is about
            Assert.Equal(Path.Combine(root, "mnt", "src", "a.txt"), spelled (fun p -> not (onVolume p) && PathSafety.givesStoredNames p))
        Assert.False(PathSafety.givesStoredNames (Path.Combine(root, "not-there")))
        if OperatingSystem.IsMacOS() then
            Assert.False(PathSafety.givesStoredNames "/dev") // devfs: neither of the two
            Assert.Equal(List.contains (DriveInfo(root).DriveFormat) [ "apfs"; "hfs" ], PathSafety.givesStoredNames root)
        else Assert.False(PathSafety.givesStoredNames root))

[<Fact>]
let ``core/enforcement.yml names only checks verify implements`` () =
    let root = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
    match Verify.loadRules root with
    | Some(Ok rules) -> Assert.Empty(Verify.ruleFindings rules)
    | other -> failwith $"enforcement.yml did not load: {other}"
