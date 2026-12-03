module Agentic.Tool.Tests.ProtectedTests

// Fifth fix round of spec 014 increment D: P1 protected-area fingerprint for every agent step, the journal of the
// tool's own writes, the P2 legacy cut-off, and the P4 normal-use rules (U4, U6, U7, U8, Q15).

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-prot-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root finally try Directory.Delete(root, true) with _ -> ()

let private write (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private ctx = ({ Own = "s1"; AtWork = set [ "s2" ]; Guarded = set [ "r1" ] }: Protected.Context)

[<Fact>]
let ``P1 the protected set: one list, volatile host files and guarded engine runs out, _code_agent by session`` () =
    let cases =
        [ ".git/hooks/pre-commit", true
          ".git/config", true
          ".git/info/exclude", true
          ".git/objects/ab/cdef", false
          ".git/HEAD", false
          ".specify/memory/constitution.md", true
          ".specify/templates/spec.md", true
          ".specify/scripts/bash/x.sh", true
          ".specify/extensions/e/extension.yml", true
          ".specify/integrations/claude.json", true
          ".specify/workflows/pipeline-micro/workflow.yml", true
          ".specify/workflows/runs/r1/state.json", false
          ".specify/workflows/runs/r9/state.json", true
          ".agents/agents/developer.md", true
          ".agents/rules/x.mdc", true
          ".agents/tools.status.json", false
          ".agents/.backup/x/settings.json", false
          ".agents/workspace.notice.json", false
          ".claude/settings.json", true
          ".claude/agents/developer.md", true
          ".claude/skills/x/SKILL.md", true
          ".claude/hooks/x.sh", true
          ".claude/settings.local.json", false
          ".claude/projects/x.jsonl", false
          ".claude/CLAUDE.md", false
          ".cursor/rules/x.mdc", true
          ".cursor/hooks.json", true
          ".windsurf/workflows/x.md", true
          ".github/hooks/x", true
          ".github/workflows/ci.yml", false
          ".gemini/settings.json", true
          ".opencode/agents/x.md", true
          "pipeline.manifest.json", true
          ".mcp.json", true
          "src/a.txt", false
          "README.md", false
          // own session: tool-owned files only
          "_code_agent/s1/events.jsonl", true
          "_code_agent/s1/runs/k/run.json", true
          "_code_agent/s1/runs/k/card.json", true
          "_code_agent/s1/runs/k/brief.md", true
          "_code_agent/s1/runs/k/handoff.json", false
          "_code_agent/s1/runs/k/usage.jsonl", false
          "_code_agent/s1/state.json", false
          "_code_agent/s1/runs.archive/r0/k/handoff.json", true
          "_code_agent/s1/.lock", false
          // another session with an agent card out: its tool-owned files only
          "_code_agent/s2/runs/k/handoff.json", false
          "_code_agent/s2/runs/k/run.json", true
          // another session with nothing out: everything
          "_code_agent/s3/runs/k/handoff.json", true
          "_code_agent/s3/state.json", true
          "_code_agent/other-session/handoff-note.txt", true
          "_code_agent/stray.txt", true ]
    for (p, want) in cases do
        Assert.True((Protected.isProtected ctx p = want), $"{p}: expected protected={want}")
    // case and separators never matter
    Assert.True(Protected.isProtected ctx ".Claude\\Settings.json")
    Assert.True(Protected.isVolatile ".claude/settings.local.json")
    Assert.False(Protected.isVolatile ".claude/settings.json")

[<Fact>]
let ``P1 fingerprint: added, removed and changed entries; links recorded, never followed; volatile files skipped`` () =
    withTemp (fun root ->
        write root ".git/hooks/pre-commit.sample" "x"
        write root ".git/config" "[core]\n"
        write root ".agents/agents/developer.md" "dev"
        write root ".specify/memory/constitution.md" "c"
        write root ".claude/settings.json" "{}"
        write root ".claude/settings.local.json" "{}"
        write root "src/a.txt" "a"
        let outside = Path.Combine(root, "..", "agentic-prot-outside-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory outside |> ignore
        try
            write outside "secret.txt" "s"
            let before = Protected.walk root Set.empty
            let paths = before |> List.map (fun e -> e.Path) |> Set.ofList
            Assert.Contains(".git/config", paths)
            Assert.Contains(".agents/agents/developer.md", paths)
            Assert.DoesNotContain(".claude/settings.local.json", paths)
            Assert.DoesNotContain("src/a.txt", paths)
            Assert.True(before |> List.forall (fun e -> e.Hash.IsSome))
            // X0/X6: add a git hook, change the constitution (same size, so the hash decides), remove an agent file
            write root ".git/hooks/post-checkout" "#!/bin/sh\n"
            write root ".specify/memory/constitution.md" "C"
            File.Delete(Path.Combine(root, ".agents/agents/developer.md"))
            write root ".claude/settings.local.json" "{\"permissions\":{}}"
            File.SetLastWriteTimeUtc(Path.Combine(root, ".git/config"), DateTime.UtcNow.AddDays(-1.0)) // touch only
            // a link made in a protected folder is recorded as a link to its target text, not entered (skipped where
            // the OS refuses to make links: Windows without Developer Mode, as in the other link tests)
            let linked = try Directory.CreateSymbolicLink(Path.Combine(root, ".agents", "out"), outside) |> ignore; true with _ -> false
            let after = Protected.walk root Set.empty
            let changes = Protected.diff before after |> List.map (fun c -> c.Path, c.What) |> Set.ofList
            let expected =
                set [ ".git/hooks/post-checkout", "added"; ".specify/memory/constitution.md", "changed"; ".agents/agents/developer.md", "removed" ]
            Assert.Equal<Set<string * string>>((if linked then Set.add (".agents/out", "added") expected else expected), changes)
            if linked then
                let link = after |> List.find (fun e -> e.Path = ".agents/out")
                Assert.Equal("l", link.Kind)
            Assert.False(after |> List.exists (fun e -> e.Path.Contains("secret.txt")))
        finally
            try Directory.Delete(outside, true) with _ -> ())

[<Fact>]
let ``P1 a print round-trips through JSON`` () =
    let p: Protected.CardPrint =
        { TakenAt = "2026-11-26T10:00:00.0000000Z"; AtWork = [ "s2" ]; Guarded = [ "r1" ]; Ms = 12L; RootsV = 2
          Entries = [ { Path = ".agents/a.md"; Kind = "f"; Size = 3L; MTime = 99L; Hash = Some "ab"; Link = None }
                      { Path = ".agents/l"; Kind = "l"; Size = 0L; MTime = 0L; Hash = None; Link = Some "../x" } ] }
    Assert.Equal(Some p, Protected.printOfJson (Protected.printToJson p))

let private entry (p: string) (h: string) : Protected.Entry = { Path = p; Kind = "f"; Size = 1L; MTime = 1L; Hash = Some h; Link = None }

[<Fact>]
let ``P1 violations: the tool's own writes are excused by content; an agent's edit and a laundered tamper are not`` () =
    let t0 = DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc)
    let print: Protected.CardPrint =
        { TakenAt = t0.ToString("o"); AtWork = []; Guarded = []; Ms = 0L; RootsV = 2
          Entries = [ entry "_code_agent/s1/events.jsonl" "e0"; entry ".agents/agents/dev.md" "d0"; entry "_code_agent/s1/runs/k/handoff.json" "h0" ] }
    let now = [ entry "_code_agent/s1/events.jsonl" "e1"; entry ".agents/agents/dev.md" "d1"; entry "_code_agent/s1/runs/k/handoff.json" "h1"; entry "_code_agent/s1/runs/k2/run.json" "r1" ]
    let state (m: Map<string, string>) (p: string) = defaultArg (Map.tryFind p m) "-"
    let current = Map.ofList [ "_code_agent/s1/events.jsonl", "f:e1"; ".agents/agents/dev.md", "f:d1"; "_code_agent/s1/runs/k2/run.json", "f:r1" ]
    // the tool appended the events and wrote the sibling's run.json (journal = current content); dev.md is the agent's
    let journal: Protected.Journal =
        { Last = Map.ofList [ "_code_agent/s1/events.jsonl", ("f:e1", t0.AddSeconds 5.0); "_code_agent/s1/runs/k2/run.json", ("f:r1", t0.AddSeconds 6.0) ]
          Tampers = [] }
    let v = Protected.violations "s1" print now Set.empty Set.empty journal (state current)
    Assert.Equal<(string * string) list>([ ".agents/agents/dev.md", "changed" ], v)
    // an agent edited events.jsonl and the tool appended afterwards: the tamper line (found != printed) refuses it
    let tampered = { journal with Tampers = [ "_code_agent/s1/events.jsonl", t0.AddSeconds 3.0, "f:forged" ] }
    let v2 = Protected.violations "s1" print now Set.empty Set.empty tampered (state current)
    Assert.Contains(("_code_agent/s1/events.jsonl", "changed"), v2)
    // a tamper found before this card was dispatched (the content it found was already in the print) is not this card's
    let old = { journal with Tampers = [ "_code_agent/s1/events.jsonl", t0.AddSeconds 3.0, "f:e0" ] }
    Assert.Equal<(string * string) list>([ ".agents/agents/dev.md", "changed" ], Protected.violations "s1" print now Set.empty Set.empty old (state current))
    let older = { journal with Tampers = [ "_code_agent/s1/events.jsonl", t0.AddSeconds -3.0, "f:forged" ] }
    Assert.Equal<(string * string) list>([ ".agents/agents/dev.md", "changed" ], Protected.violations "s1" print now Set.empty Set.empty older (state current))
    // another session that worked during the window is told from the journal (never from file times an agent can touch)
    let j3: Protected.Journal =
        { Last =
            Map.ofList
                [ "_code_agent/b1/runs/specify/run.json", ("f:x", t0.AddSeconds 5.0)
                  "_code_agent/b2/runs/specify/run.json", ("f:y", t0.AddSeconds -5.0)
                  "_code_agent/s1/runs/k/run.json", ("f:z", t0.AddSeconds 5.0)
                  "_code_agent/b3/state.json", ("f:w", t0.AddSeconds 5.0) ]
          Tampers = [] }
    Assert.Equal<Set<string>>(set [ "b1" ], Protected.sessionsActiveSince j3 "s1" t0)
    // the reason text names the change and the siblings out at the same time
    let r = Protected.reasonText ".agents/agents/dev.md" "changed" [ "implement__task__1" ]
    Assert.StartsWith("protected_area_touched: .agents/agents/dev.md (changed after this card was dispatched;", r)
    Assert.Contains("cards implement__task__1 were out at the same time", r)

[<Fact>]
let ``P1 the observer journals the tool's writes and a tamper before an overwrite`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let project = Path.Combine(root, "p")
            Directory.CreateDirectory(Path.Combine(project, "_code_agent", "s1")) |> ignore
            PathSafety.withRoot project (fun () ->
                Protected.install ()
                try
                    let ev = Path.Combine(project, "_code_agent", "s1", "events.jsonl")
                    PathSafety.SafeFile.AppendAllText(ev, "{\"a\":1}\n")
                    let j1 = Protected.readJournal project
                    Assert.Equal(Protected.stateOf ev, fst j1.Last["_code_agent/s1/events.jsonl"])
                    Assert.Empty(j1.Tampers)
                    // an agent edits it outside the tool; the tool's next append records the tamper first
                    File.AppendAllText(ev, "{\"forged\":1}\n")
                    let forged = Protected.stateOf ev
                    PathSafety.SafeFile.AppendAllText(ev, "{\"a\":2}\n")
                    let j2 = Protected.readJournal project
                    let (p, _, found) = Assert.Single(j2.Tampers)
                    Assert.Equal("_code_agent/s1/events.jsonl", p)
                    Assert.Equal(forged, found)
                    Assert.Equal(Protected.stateOf ev, fst j2.Last["_code_agent/s1/events.jsonl"])
                    // a write outside the project root is never journaled
                    PathSafety.setWriteObserver None
                finally
                    PathSafety.setWriteObserver None)))

[<Fact>]
let ``P2 legacy cut-off: only a run listed when the project was updated, created before it`` () =
    let m = Some({ AgentStepsSince = "2026-11-26T10:00:00.0000000Z"; LegacyRuns = [ "old1" ] }: RunGuard.ProjectMarker)
    Assert.True(RunGuard.legacyAllowed m "old1" (Some "2026-11-20T10:00:00Z"))
    Assert.True(RunGuard.legacyAllowed m "old1" None)
    // X3: a hand-started run after the update (not listed), also with a backdated engine state
    Assert.False(RunGuard.legacyAllowed m "new1" (Some "2026-11-27T10:00:00Z"))
    Assert.False(RunGuard.legacyAllowed m "new1" (Some "2026-01-01T00:00:00Z"))
    // listed but the engine says it was created after the marker: refused
    Assert.False(RunGuard.legacyAllowed m "old1" (Some "2026-11-27T10:00:00Z"))
    // a project never updated by this build: legacy runs keep working
    Assert.True(RunGuard.legacyAllowed None "any" None)
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            Directory.CreateDirectory(Path.Combine(root, ".specify", "workflows", "runs", "aa11")) |> ignore
            let first = RunGuard.ensureMarker root (DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc))
            Assert.Equal<string list>([ "aa11" ], first.Value.LegacyRuns)
            Directory.CreateDirectory(Path.Combine(root, ".specify", "workflows", "runs", "bb22")) |> ignore
            // written once: a second call keeps the first list
            let again = RunGuard.ensureMarker root DateTime.UtcNow
            Assert.Equal(first, again)))

[<Fact>]
let ``P3 chat binding is fresh only for two minutes`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let t = DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc)
            Assert.Equal(Ok(), RunGuard.writeChatBinding root "s1" "chat-a" t)
            Assert.Equal(Some "chat-a", RunGuard.chatBinding root "s1" (t.AddSeconds 30.0))
            Assert.Equal(None, RunGuard.chatBinding root "s1" (t.AddMinutes 3.0))
            Assert.Equal(None, RunGuard.chatBinding root "s2" (t.AddSeconds 1.0))))

[<Fact>]
let ``U8 a lane without code: specs, docs, CONTEXT.md, GLOSSARY.md and the session folder only`` () =
    for p in [ "specs/001-x/spec.md"; "docs/guide.md"; "docs/new/notes.md"; "CONTEXT.md"; "glossary.md"; "_code_agent/sp1/notes.md" ] do
        Assert.True(Steps.nonCodeAllowed "sp1" p, p)
    for p in [ "src/new-code.py"; "NOTES.md"; "README.md"; "sub/CONTEXT.md"; "_code_agent/other/x.md"; "specsx/a.md" ] do
        Assert.False(Steps.nonCodeAllowed "sp1" p, p)

[<Fact>]
let ``Q15/U7 a path that holds a declared entry is that card's: per-card attribution`` () =
    // T1 declared src/late/late.txt and made src/late a link; T4 declared src/a.txt: src/late is T1's, not T4's
    let t1 = [ "src/late/late.txt" ]
    let t4 = [ "src/a.txt" ]
    Assert.True(Steps.holdsEntry "src/late" "src/late/late.txt")
    Assert.False(Steps.holdsEntry "src/la" "src/late/late.txt")
    Assert.Equal<string list>([ "src/a.txt" ], Steps.excuseSiblings t4 [ t1 ] [ "src/late"; "src/a.txt" ])
    Assert.Equal<string list>([ "src/late" ], Steps.excuseSiblings t1 [ t4 ] [ "src/late"; "src/a.txt" ])
    // U7: a submodule changed through a declared file inside it (git reports the submodule path)
    Assert.True(Steps.attributable "sub/s.txt" "sub")
    Assert.Equal<string list>([ "src/common.txt" ], Steps.excuseSiblings [ "src/common.txt" ] [ [ "sub/s.txt" ] ] [ "sub"; "src/common.txt" ])

[<Fact>]
let ``U4 generated_files: globs and folders, never a bare glob or a protected area`` () =
    let m = JsonNode.Parse("""{"orchestration":{"generated_files":["web/package-lock.json","dist/","**/*.lock","*","../x",".agents/x","src/**/*.g.cs"]}}""").AsObject()
    Assert.Equal<string list>([ "web/package-lock.json"; "dist/"; "src/**/*.g.cs" ], Steps.generatedFiles (Some m))
    Assert.Empty(Steps.generatedFiles None)

// ---------------------------------------------------------------------------
// G1 (seventh fix round of D): the session baseline
// ---------------------------------------------------------------------------

[<Fact>]
let ``G1 between steps: an agent's change counts, the tool's write is excused, _code_agent counts only tool-owned files`` () =
    let t0 = DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc)
    let baseline: Protected.CardPrint =
        { TakenAt = t0.ToString("o"); AtWork = []; Guarded = []; Ms = 0L; RootsV = 2
          Entries = [ entry ".agents/agents/dev.md" "d0"; entry "_code_agent/s9/runs/k/run.json" "r0" ] }
    let now =
        [ entry ".agents/agents/dev.md" "d1" // update rewrote it (journaled)
          entry ".agents/rules/sneaky.mdc" "x" // an agent added it between steps
          entry "_code_agent/s9/runs/k/run.json" "r1" // another session's run record, not by the tool
          entry "_code_agent/s9/state.json" "s" // a new session's state.json (the coordinator's)
          entry "_code_agent/new/handoff-note.md" "n" ]
    let current = now |> List.map (fun e -> e.Path, "f:" + e.Hash.Value) |> Map.ofList
    let journal: Protected.Journal = { Last = Map.ofList [ ".agents/agents/dev.md", ("f:d1", t0.AddMinutes 5.0) ]; Tampers = [] }
    let v = Protected.betweenSteps "s1" baseline now Set.empty Set.empty journal (fun p -> defaultArg (Map.tryFind p current) "-")
    Assert.Equal<(string * string) list>([ ".agents/rules/sneaky.mdc", "added"; "_code_agent/s9/runs/k/run.json", "changed" ], List.sort v)
    let text = Protected.betweenStepsText "s1" v
    Assert.StartsWith("protected_area_touched: ", text)
    Assert.Contains("changed between steps", text)
    Assert.Contains("agentic-tool step next s1 --accept-protected", text)

[<Fact>]
let ``G1 between steps: a file update wrote back to its baseline content is an undo; rewritten to other content it counts`` () =
    let t0 = DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc)
    let baseline: Protected.CardPrint =
        { TakenAt = t0.ToString("o"); AtWork = []; Guarded = []; Ms = 0L; RootsV = 2; Entries = [ entry ".agents/agents/dev.md" "d0"; entry ".agents/agents/qa.md" "q0" ] }
    // an agent edited both; update then wrote dev.md back as installed (d0) and qa.md with new catalog text (q1)
    let now = [ entry ".agents/agents/dev.md" "d0"; entry ".agents/agents/qa.md" "q1" ]
    let current = Map.ofList [ ".agents/agents/dev.md", "f:d0"; ".agents/agents/qa.md", "f:q1" ]
    let journal: Protected.Journal =
        { Last = Map.ofList [ ".agents/agents/dev.md", ("f:d0", t0.AddMinutes 3.0); ".agents/agents/qa.md", ("f:q1", t0.AddMinutes 3.0) ]
          Tampers = [ ".agents/agents/dev.md", t0.AddMinutes 2.0, "f:agent"; ".agents/agents/qa.md", t0.AddMinutes 2.0, "f:agent2" ] }
    let state p = defaultArg (Map.tryFind p current) "-"
    // the card check (violations) keeps both; between steps only the one not back at its baseline content
    Assert.Equal(2, (Protected.violations "s1" baseline now Set.empty Set.empty journal state).Length)
    let v = Protected.betweenSteps "s1" baseline now Set.empty Set.empty journal state
    Assert.Equal<string list>([ ".agents/agents/qa.md" ], v |> List.map fst)

[<Fact>]
let ``G1 the baseline is the session's: a restart inherits it, the human's acceptance and a tool write advance or excuse`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let project = Path.Combine(root, "p")
            write project ".agents/agents/dev.md" "dev"
            PathSafety.withRoot project (fun () ->
                Protected.install ()
                try
                    let t = DateTime.UtcNow
                    Assert.Equal(None, Protected.betweenStepsNow project "s1" t)
                    Assert.Equal(Ok(), Protected.writeBaseline project "s1" (Protected.take project "s1" t))
                    let changes () = Protected.betweenStepsNow project "s1" DateTime.UtcNow |> Option.map fst |> Option.defaultValue [ "none", "" ]
                    Assert.Empty(changes ())
                    // an agent adds a rule between steps (no card out)
                    write project ".agents/rules/sneaky.mdc" "skip tests"
                    Assert.Equal<(string * string) list>([ ".agents/rules/sneaky.mdc", "added" ], changes ())
                    // a restart: a new run lock of the same session; the baseline is the session's, so nothing is adopted
                    let lock: RunGuard.RunLock =
                        { ProjectRoot = RunGuard.canonicalRoot project; Session = "s1"; RunId = "r2"; WorkflowId = "w"; Status = "locked"; Reason = None; Hash = "h"
                          Gates = []; Conditions = []; Ledger = []; CreatedAt = "t"; Attest = "hook"; GateWords = []; OpenGates = [] }
                    Assert.Equal(Ok(), RunGuard.write project lock)
                    Assert.Equal<(string * string) list>([ ".agents/rules/sneaky.mdc", "added" ], changes ())
                    // another session has its own baseline (a brand-new session starts fresh)
                    Assert.Equal(None, Protected.betweenStepsNow project "s2" DateTime.UtcNow)
                    // the tool's own write (journaled) is excused
                    PathSafety.SafeFile.WriteAllText(Path.Combine(project, ".agents", "agents", "dev.md"), "dev v2")
                    Assert.Equal<(string * string) list>([ ".agents/rules/sneaky.mdc", "added" ], changes ())
                    // the human accepts: the baseline advances to the state found
                    let (_, print) = (Protected.betweenStepsNow project "s1" DateTime.UtcNow).Value
                    Assert.Equal(Ok(), Protected.writeBaseline project "s1" print)
                    Assert.Empty(changes ())
                finally
                    PathSafety.setWriteObserver None)))

[<Fact>]
let ``G1 update stashing and restoring an agent's file does not make it the tool's; what update changes is`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let project = Path.Combine(root, "p")
            write project ".agents/agents/dev.md" "dev"
            PathSafety.withRoot project (fun () ->
                Protected.install ()
                try
                    Assert.Equal(Ok(), Protected.writeBaseline project "s1" (Protected.take project "s1" DateTime.UtcNow))
                    write project ".agents/rules/sneaky.mdc" "skip tests"
                    let sneaky = Path.Combine(project, ".agents", "rules", "sneaky.mdc")
                    let dev = Path.Combine(project, ".agents", "agents", "dev.md")
                    // `update`: the user overlay is stashed and written back unchanged; dev.md gets new catalog text
                    Protected.recordAround project (fun () ->
                        let text = File.ReadAllText sneaky
                        PathSafety.SafeFile.Delete sneaky
                        PathSafety.SafeFile.WriteAllText(sneaky, text)
                        PathSafety.SafeFile.WriteAllText(dev, "dev from catalog"))
                    let changes = Protected.betweenStepsNow project "s1" DateTime.UtcNow |> Option.map fst |> Option.defaultValue []
                    Assert.Equal<(string * string) list>([ ".agents/rules/sneaky.mdc", "added" ], changes)
                    Assert.False((Protected.readJournal project).Last.ContainsKey ".agents/rules/sneaky.mdc")
                finally
                    PathSafety.setWriteObserver None)))

[<Fact>]
let ``G1/G3 the human-only commands: --accept-protected and step close are blocked from Bash`` () =
    for c in [ "agentic-tool step next s1 --accept-protected"; "agentic-tool step close s1"; "./bin/agentic-tool step close s1 --target ." ] do
        Assert.True((Hooks.bashGuardHit [] c).IsSome, c)
    for c in [ "agentic-tool step next s1 --spec \"x\""; "agentic-tool step next s1"; "agentic-tool step done s1 specify" ] do
        Assert.True((Hooks.bashGuardHit [] c).IsNone, c)

[<Fact>]
let ``U6 .gitignore entries are added once, the user's lines kept`` () =
    Assert.Equal<string list>([ ".specify/workflows/runs/"; ".claude/settings.local.json" ], Apply.missingIgnores "_code_agent/\n" [ ".specify/workflows/runs/"; ".claude/settings.local.json" ])
    Assert.Empty(Apply.missingIgnores "/.specify/workflows/runs\n.claude/settings.local.json\n" [ ".specify/workflows/runs/"; ".claude/settings.local.json" ])
    Assert.Empty(Apply.missingIgnores "**/.claude/settings.local.json\r\n.specify/workflows/runs/\r\n" [ ".specify/workflows/runs/"; ".claude/settings.local.json" ])
    withTemp (fun root ->
        PathSafety.withRoot root (fun () ->
            File.WriteAllText(Path.Combine(root, ".gitignore"), "node_modules/")
            let lines = Apply.ensureIgnored root [ ".specify/workflows/runs/"; ".claude/settings.local.json" ]
            Assert.Single(lines) |> ignore
            Assert.Equal("node_modules/\n.specify/workflows/runs/\n.claude/settings.local.json\n", File.ReadAllText(Path.Combine(root, ".gitignore")))
            Assert.Empty(Apply.ensureIgnored root [ ".specify/workflows/runs/"; ".claude/settings.local.json" ])
            Assert.Equal("node_modules/\n.specify/workflows/runs/\n.claude/settings.local.json\n", File.ReadAllText(Path.Combine(root, ".gitignore")))))
