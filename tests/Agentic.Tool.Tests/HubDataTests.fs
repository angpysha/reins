module Agentic.Tool.Tests.HubDataTests

// Spec 020: the hub document (HubData.fs, contracts/hub-json.md), on real temporary workspaces and git repositories.
// The per-user state is redirected with Registry.withStateDirectory, so the real registry is never read.

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Threading
open Xunit
open Agentic.Tool

// ---------------------------------------------------------------------------
// Workspaces on disk (also used by DashboardTests)
// ---------------------------------------------------------------------------

/// The checkout: the test output has a copy of the catalog, but not `web/`.
let checkout () : string =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "checkout root not found"
        elif Directory.Exists(Path.Combine(d.FullName, "web", "src")) then d.FullName
        else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let git (dir: string) (args: string list) =
    let psi = ProcessStartInfo("git", WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true)
    for a in args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    p.StandardOutput.ReadToEnd() |> ignore
    p.WaitForExit()
    if p.ExitCode <> 0 then failwithf "git %s failed: %s" (String.Join(' ', args)) err.Result

let write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let makeRepo (dir: string) =
    write (Path.Combine(dir, "src", "a.txt")) "one\n"
    git dir [ "init"; "-q"; "-b"; "main" ]
    git dir [ "add"; "-A" ]
    git dir [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "first" ]

/// A temporary folder with a per-user state of its own.
let withRoot (f: string -> unit) =
    // spelled as the registry spells it (Windows runners have a short name such as RUNNER~1 in the temp path)
    let root = Registry.normalizePath (Path.Combine(Path.GetTempPath(), "hub-" + Guid.NewGuid().ToString("N")))
    Directory.CreateDirectory root |> ignore
    try Registry.withStateDirectory (Path.Combine(root, "state")) (fun () -> f root)
    finally TestHelpers.deleteTree root

let setManifest (ws: string) (text: string) = write (Path.Combine(ws, "pipeline.manifest.json")) text

let t0 = DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc)

/// A session whose engine run r1 is paused.
let paused (ws: string) (session: string) =
    write (Path.Combine(ws, "_code_agent", session, "state.json")) """{"status":"in_progress","workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}"""
    write (Path.Combine(ws, ".specify", "workflows", "runs", "r1", "state.json")) """{"run_id":"r1","workflow_id":"pipeline-micro","status":"paused","current_step_id":"x","error":null}"""

/// A dispatched step with a card that declares `files` (None = a card without the field, as before 014 had it).
let step (ws: string) (session: string) (key: string) (at: DateTime) (files: string list option) =
    let sdir = Runs.sessionDir ws session
    let n: Runs.NewRun =
        { Key = key; Session = session; EngineRunId = Some "r1"; StepId = key; TaskId = None; Role = "implement"; Agent = "developer"; AgentLayer = "core"
          Isolation = "none"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
    Assert.True(Result.isOk (Runs.openRun sdir at n))
    Assert.True(Result.isOk (Runs.dispatchRun sdir at key))
    let card = JsonObject()
    card["kind"] <- JsonValue.Create "agent"
    files |> Option.iter (fun fs -> card["declared_files"] <- JsonArray(fs |> List.map (fun f -> JsonValue.Create f :> JsonNode) |> Array.ofList))
    write (Path.Combine(Runs.runDir sdir key, "card.json")) (card.ToJsonString())

let failStep (ws: string) (session: string) (key: string) (error: string) =
    let file = Runs.runPath (Runs.sessionDir ws session) key
    let run = JsonNode.Parse(File.ReadAllText file).AsObject()
    run["state"] <- JsonValue.Create "failed"
    run["error"] <- JsonValue.Create error
    run["closed_at"] <- JsonValue.Create "2026-11-01T11:00:00Z"
    File.WriteAllText(file, run.ToJsonString())

let lock (ws: string) (session: string) (openGates: (string * string) list) : RunGuard.RunLock =
    { ProjectRoot = RunGuard.canonicalRoot ws; Session = session; RunId = "r1"; WorkflowId = "pipeline-micro"; Status = "locked"; Reason = None; Hash = "h"
      Gates = [ "review-spec"; "review-impl" ]; Conditions = []; Ledger = []; CreatedAt = "2026-11-01T08:00:00Z"; Attest = RunGuard.attestHook; GateWords = []
      OpenGates = openGates |> List.map (fun (g, at) -> { Gate = g; Options = [ "approve"; "reject" ]; IssuedAt = at; Chat = Some "c1" })
      AllowlistOwner = None; OtherCode = None }

let writeLock (ws: string) (l: RunGuard.RunLock) = Assert.Equal(Ok(), RunGuard.write ws l)

// ---------------------------------------------------------------------------
// Reading the document
// ---------------------------------------------------------------------------

/// Nothing is temporary, or every test workspace would be left out of the attention list. And there is time, also on a busy machine:
/// a test about a limit of time sets its own.
let probes: HubData.Probes = { HubData.systemProbes () with TemporaryRoots = []; WorkspaceBudgetMs = 60_000; CopyBudgetMs = 60_000; GitBudgetMs = 60_000 }

let entry (path: string) : Registry.WorkspaceEntry = { Path = path; RegisteredAt = "2026-11-03T09:00:00Z"; Source = "install"; Hints = { Name = None } }

let input (paths: string list) : HubData.Input =
    { ToolVersion = "1.2.3"; RegistryPath = "registry.json"; Entries = paths |> List.map entry; Unregistered = []; Problems = []; Keys = Keys.read () }

let buildWith (p: HubData.Probes) (paths: string list) : JsonObject = HubData.Reader(p).Build(input paths)
let build (paths: string list) : JsonObject = buildWith probes paths

let str (o: JsonObject) (key: string) : string = match o[key] with null -> null | v -> v.ToString()
let int (o: JsonObject) (key: string) : int = o[key].GetValue<int>()
let sub (o: JsonObject) (key: string) : JsonObject = o[key].AsObject()
let items (o: JsonObject) (key: string) : JsonObject list = o[key].AsArray() |> Seq.map (fun n -> n.AsObject()) |> Seq.toList
let strings (o: JsonObject) (key: string) : string list = o[key].AsArray() |> Seq.map string |> Seq.toList
let workspace (hub: JsonObject) (path: string) = items hub "workspaces" |> List.find (fun w -> str w "path" = path)
let repo (w: JsonObject) (id: string) = items w "repos" |> List.find (fun r -> str r "id" = id)
let session (w: JsonObject) (name: string) = items w "sessions" |> List.find (fun s -> str s "session" = name)

/// Every file under `dir`, `.git` included, with the hash of its bytes.
let tree (dir: string) : (string * string) list =
    Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
    |> Array.map (fun f -> Path.GetRelativePath(dir, f), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f)))
    |> Array.sort
    |> Array.toList

let private twoRepos = """{"status":"ready","hosts":["claude"],"project":{"name":"Shop"},"packs":["node-typescript"],"workspace":{"repos":[
  {"id":"api","path":"shop-api","role":"Orders API","packs":["dotnet-minimal"]},
  {"id":"web","path":"shop-web","depends_on":["api"]}]}}"""

/// A workspace of two repos: a step running in `api`, a step on specs, and an open gate.
let shop (root: string) : string =
    let ws = Path.Combine(root, "shop")
    makeRepo (Path.Combine(ws, "shop-api"))
    makeRepo (Path.Combine(ws, "shop-web"))
    setManifest ws twoRepos
    paused ws "s1"
    step ws "s1" "implement" DateTime.UtcNow (Some [ "shop-api/src/a.txt"; "docs/notes.md" ])
    step ws "s1" "specify" DateTime.UtcNow (Some [ "specs/001/spec.md" ])
    writeLock ws (lock ws "s1" [ "review-spec", "2026-11-01T09:30:00.1234567Z" ])
    ws

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

[<Fact>]
let ``SC-001: a gate and a running step give the workspace, the repos and the attention list their status`` () =
    withRoot (fun root ->
        let ws = shop root
        let hub = build [ ws ]
        let w = workspace hub ws
        Assert.Equal("waiting_on_gate", str w "status")
        Assert.Equal("Shop", str w "name")
        let api, web = repo w "api", repo w "web"
        Assert.Equal("in_progress", str api "status")
        Assert.Equal("idle", str web "status")
        Assert.Equal<string list>([ "implement" ], items api "current" |> List.map (fun c -> str c "key"))
        Assert.Equal("main", str (sub api "git") "branch")
        Assert.Equal<string list>([ "api" ], strings web "depends_on")
        let s = session w "s1"
        Assert.Equal<string list>([ "api" ], strings s "repos")
        // a step on specs and a gate name no repo (FR-003)
        Assert.Equal<(string * string) list>(
            [ "implement", "api"; "review-spec", null; "specify", null ],
            items s "current" |> List.map (fun c -> str c "key", str c "repo") |> List.sort)
        let a = List.exactlyOne (items hub "attention")
        Assert.Equal<string list>([ "gate"; "review-spec"; "2026-11-01T09:30:00Z"; str w "id" ], [ str a "kind"; str a "key"; str a "since"; str a "workspace" ])
        Assert.Null(a["repo"])
        Assert.Null(a["answer_recorded"]))

[<Fact>]
let ``SC-002: building the document changes no file of the workspace, its repos or the per-user state`` () =
    withRoot (fun root ->
        let ws = shop root
        // a touched file makes git want to refresh its index
        File.SetLastWriteTimeUtc(Path.Combine(ws, "shop-api", "src", "a.txt"), DateTime.UtcNow.AddMinutes 1.0)
        write (Path.Combine(ws, "shop-web", "new.txt")) "x"
        let before = tree root
        let hub = build [ ws ]
        Assert.Equal<(string * string) list>(before, tree root)
        Assert.Equal(1, int (sub (repo (workspace hub ws) "web") "git") "changed_files"))

[<Fact>]
let ``SC-003: an install without a repo table is one workspace with one repo that owns every step and gate`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "plain")
        makeRepo ws
        setManifest ws """{"status":"ready","host":"cursor","project":{"name":"Plain"},"tracker":{"type":"beads"},"packs":["generic"],"agents":["developer"]}"""
        write (Path.Combine(ws, "PROJECT.md")) "# Plain\n\n## Vision\n\nOne plain thing\n"
        write (Path.Combine(ws, ".specify", "memory", "constitution.md")) "x"
        write (Path.Combine(ws, ".agents", "skills", "shared-one", "SKILL.md")) "x"
        write (Path.Combine(ws, ".agents", "agents", "developer", "skills", "for-developer", "SKILL.md")) "x"
        write (Path.Combine(ws, ".agents", "custom", "skills", "my-own", "SKILL.md")) "x"
        paused ws "s1"
        step ws "s1" "specify" DateTime.UtcNow (Some [ "specs/001/spec.md" ])
        writeLock ws (lock ws "s1" [ "review-spec", "2026-11-01T09:30:00Z" ])
        let hub = build [ ws ]
        let w = workspace hub ws
        let r = List.exactlyOne (items w "repos")
        Assert.Equal(".", str r "id")
        Assert.Equal<string list>([ "generic" ], strings r "packs")
        Assert.Equal(str w "status", str r "status")
        Assert.Equal<string list>([ "specify"; "review-spec" ], items r "current" |> List.map (fun c -> str c "key"))
        Assert.Equal<string list>([ "." ], strings (session w "s1") "repos")
        Assert.Equal(".", str (List.exactlyOne (items hub "attention")) "repo")
        // what the old hub and detail page showed
        Assert.Equal<string list>([ "cursor" ], strings w "host")
        Assert.Equal<string list>([ "developer" ], strings w "agents")
        Assert.Equal<string list>([ "Plain"; "beads"; "true"; "One plain thing" ], [ str w "name"; str w "tracker"; str w "constitution"; str w "vision" ])
        let skills = w["skills"].AsObject()
        Assert.Equal<string list>([ "shared-one" ], strings skills "shared")
        Assert.Equal<string list>([ "my-own" ], strings skills "custom")
        let mine = List.exactlyOne (items skills "agents")
        Assert.Equal("developer", str mine "agent")
        Assert.Equal<string list>([ "for-developer" ], strings mine "skills")
        let s = session w "s1"
        Assert.Equal<string list>([ "pipeline-micro"; "r1"; "paused"; "paused" ], [ str s "workflow_id"; str s "engine_run_id"; str s "engine_status"; str s "twin_status" ]))

[<Fact>]
let ``SC-005: a missing path, a broken manifest and an old session give three rows`` () =
    withRoot (fun root ->
        let missing, broken, old = Path.Combine(root, "gone"), Path.Combine(root, "broken"), Path.Combine(root, "old")
        setManifest broken "{ not json"
        setManifest old """{"project":{"name":"REPLACE_ME"}}"""
        write (Path.Combine(old, "_code_agent", "s0", "state.json")) """{"status":"in_progress"}"""
        write (Path.Combine(old, "_code_agent", "bad", "state.json")) "{ not json"
        let hub = build [ missing; broken; old ]
        Assert.Equal<string list>([ missing; broken; old ], items hub "workspaces" |> List.map (fun w -> str w "path"))
        let m, b, o = workspace hub missing, workspace hub broken, workspace hub old
        Assert.Equal<string list>([ "path_unavailable"; "unavailable"; "unavailable" ], [ str m "availability"; str m "status"; str (repo m ".") "status" ])
        Assert.NotEmpty(strings m "problems")
        Assert.Equal<string list>([ "manifest_error"; "idle" ], [ str b "availability"; str b "status" ])
        Assert.Contains(strings b "problems", fun p -> p.StartsWith "pipeline.manifest.json: ")
        // a legacy session is shown with its status and never counts as running (FR-011)
        Assert.Equal("old", str o "name")
        Assert.Equal<string list>([ "none"; "in_progress" ], [ str (session o "s0") "status"; str (session o "s0") "session_status" ])
        Assert.Equal("idle", str o "status")
        Assert.Equal(1, int (sub o "counts") "legacy")
        Assert.Contains(strings (session o "bad") "problems", fun p -> p.Contains "state.json")
        Assert.Empty(items hub "attention"))

[<Fact>]
let ``a folder without an install is not_installed and a missing repo is unavailable on its own`` () =
    withRoot (fun root ->
        let bare, ws = Path.Combine(root, "bare"), Path.Combine(root, "ws")
        Directory.CreateDirectory bare |> ignore
        makeRepo (Path.Combine(ws, "shop-api"))
        setManifest ws twoRepos
        let hub = build [ bare; ws ]
        Assert.Equal<string list>([ "not_installed"; "idle" ], [ str (workspace hub bare) "availability"; str (workspace hub bare) "status" ])
        let web = repo (workspace hub ws) "web"
        Assert.Equal("unavailable", str web "status")
        Assert.Null(web["git"])
        Assert.NotEmpty(strings web "problems")
        Assert.Equal("idle", str (workspace hub ws) "status"))

[<Fact>]
let ``the rollup takes the first status that applies`` () =
    let all = [ HubData.Unavailable; HubData.Failed; HubData.WaitingOnGate; HubData.InProgress; HubData.Idle ]
    Assert.Equal<string list>([ "unavailable"; "failed"; "waiting_on_gate"; "in_progress"; "idle" ], all |> List.map HubData.rollupName)
    for i in 0 .. all.Length - 1 do Assert.Equal(all[i], HubData.firstOf (List.rev (List.skip i all)))
    Assert.Equal(HubData.Idle, HubData.firstOf [])
    for status, expected in [ "failed", HubData.Failed; "refused", HubData.Failed; "waiting_on_gate", HubData.WaitingOnGate; "in_progress", HubData.InProgress
                              "completed", HubData.Idle; "closed", HubData.Idle; "released", HubData.Idle; "superseded", HubData.Idle; "none", HubData.Idle ] do
        Assert.Equal(expected, HubData.sessionRollup status)

[<Fact>]
let ``a failed step is one attention item of its repo and the other repo goes on`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "shop")
        makeRepo (Path.Combine(ws, "shop-api"))
        makeRepo (Path.Combine(ws, "shop-web"))
        setManifest ws twoRepos
        paused ws "s1"
        step ws "s1" "fan__0" DateTime.UtcNow (Some [ "shop-api/src/a.txt" ])
        step ws "s1" "fan__1" DateTime.UtcNow (Some [ "shop-web/src/a.txt" ])
        failStep ws "s1" "fan__0" "tests failed"
        let hub = build [ ws ]
        let w = workspace hub ws
        Assert.Equal<string list>([ "failed"; "failed"; "in_progress" ], [ str w "status"; str (repo w "api") "status"; str (repo w "web") "status" ])
        Assert.Equal(1, int (sub w "counts") "failed")
        Assert.Equal(0, int (sub w "counts") "in_progress")
        let a = List.exactlyOne (items hub "attention")
        Assert.Equal<string list>([ "failed"; "api"; "s1"; "fan__0"; "2026-11-01T11:00:00Z"; "tests failed" ], [ for k in [ "kind"; "repo"; "session"; "key"; "since"; "detail" ] -> str a k ]))

[<Fact>]
let ``attention holds refusals and recorded answers, oldest first, and nothing of a finished session`` () =
    withRoot (fun root ->
        let ws (name: string) =
            let p = Path.Combine(root, name)
            setManifest p "{}"
            paused p "s1"
            p
        let refused, answered, closed = ws "refused", ws "answered", ws "closed"
        writeLock refused { lock refused "s1" [] with Status = "refused"; Reason = Some "a gate is missing"; CreatedAt = "2026-11-02T08:00:00Z" }
        writeLock answered (lock answered "s1" [ "review-spec", DateTime.UtcNow.AddMinutes(-10.0).ToString "o" ])
        let reply: RunGuard.Attestation = { RunId = "r1"; Gate = "review-spec"; Verdict = "approve"; At = DateTime.UtcNow.AddMinutes(-5.0).ToString "o"; PromptHash = "x"; Chat = Some "c1"; From = None }
        Assert.Equal(Ok(), RunGuard.appendAnswer answered "s1" reply)
        // closed with a gate left open
        writeLock closed (lock closed "s1" [ "review-spec", "2026-11-01T09:30:00Z" ])
        write (Path.Combine(closed, "_code_agent", "s1", "state.json")) """{"status":"closed","workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}"""
        let hub = build [ answered; closed; refused ]
        let found = items hub "attention"
        Assert.Equal<string list>([ "refused"; "gate" ], found |> List.map (fun a -> str a "kind"))
        Assert.Equal("a gate is missing", str found[0] "detail")
        Assert.Equal("2026-11-02T08:00:00Z", str found[0] "since")
        Assert.Equal("approve", str found[1] "answer_recorded")
        let c = workspace hub closed
        Assert.Equal("idle", str c "status")
        Assert.Equal(1, int (sub c "counts") "completed")
        Assert.Empty(items (repo c ".") "current"))

[<Fact>]
let ``a workspace below a temporary folder is marked, links resolved, and leaves the attention list`` () =
    withRoot (fun root ->
        let temp = Path.Combine(root, "tmp")
        let inside, beside = Path.Combine(temp, "try"), Path.Combine(root, "tmp-other")
        for ws in [ inside; beside ] do
            setManifest ws "{}"
            paused ws "s1"
            writeLock ws (lock ws "s1" [ "review-spec", "2026-11-01T09:30:00Z" ])
        let hub = buildWith { probes with TemporaryRoots = [ PathSafety.realPath temp ] } [ inside; beside ]
        Assert.Equal("true", str (workspace hub inside) "temporary")
        Assert.Equal("false", str (workspace hub beside) "temporary")
        Assert.Equal<string list>([ HubData.workspaceId beside ], items hub "attention" |> List.map (fun a -> str a "workspace"))
        // the system roots: the folder of this test is below one of them, whatever way it is spelled
        Assert.True(HubData.isTemporary (HubData.systemTemporaryRoots ()) (PathSafety.realPath root))
        if not (OperatingSystem.IsWindows()) then
            Assert.True(HubData.isTemporary (HubData.systemTemporaryRoots ()) (PathSafety.realPath "/tmp/x"))
            Assert.False(HubData.isTemporary (HubData.systemTemporaryRoots ()) "/tmpfiles/x"))

[<Fact>]
let ``a listed repo with an install of its own points at its workspace, which keeps its sessions`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "shop")
        let api = Path.Combine(ws, "shop-api")
        makeRepo api
        makeRepo (Path.Combine(ws, "shop-web"))
        setManifest ws twoRepos
        setManifest api """{"project":{"name":"Api"}}"""
        paused api "own"
        let hub = build [ ws; api ]
        let w = workspace hub ws
        Assert.Equal(HubData.workspaceId api, str (repo w "api") "own_install")
        Assert.Null(str (repo w "web") "own_install")
        Assert.Equal("own", str (List.exactlyOne (items (workspace hub api) "sessions")) "session")
        // an install without a table never points at itself
        Assert.Null(str (repo (workspace hub api) ".") "own_install"))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``the workspace id is the start of the SHA-256 of the path as the registry keeps it`` () =
    if not (OperatingSystem.IsWindows()) then
        // the ids of web/src/fixtures/hub.json are made the same way
        Assert.Equal("466b826e7c6a", HubData.workspaceId "/Users/you/work/shop")
        Assert.Equal("466b826e7c6a", HubData.workspaceId "/Users/you/work/x/../shop/")

[<Fact>]
let ``the repo of a step comes from its declared files and is never guessed`` () =
    let root = Path.Combine(Path.GetTempPath(), "ws")
    let r (id: string) (path: string) : Repos.Repo =
        { Id = id; Path = path; Role = None; Packs = []; Build = None; Test = None; Format = None; DependsOn = []; TargetBranch = None }
    let repos = [ r "api" "shop-api"; r "lib" "libs/core" ]
    for files, expected in
        [ [ "shop-api/src/a.cs"; "shop-api/tests/" ], Some "api"
          [ "shop-api/src/**/*.cs" ], Some "api"
          [ "shop-api/a.cs"; "docs/x.md" ], Some "api" // files of the workspace itself are no repo (021 FR-007)
          [ "shop-api/a.cs"; "libs/core/b.cs" ], None
          [ "specs/1/spec.md" ], None
          [ "shop-api-old/a.cs" ], None
          [ "libs/" ], Some "lib" // above one repo: the card may change that repo, and no other one
          [ "libs/"; "shop-api/a.cs" ], None
          [ "shop-api/a.cs"; "*/*/b.cs" ], None
          [], None ] do
        Assert.Equal(expected, HubData.repoOfFiles root repos files)

[<Fact>]
let ``the repo a card was routed to goes before its declared files, unless the table no longer has it`` () =
    withRoot (fun root ->
        let ws = shop root
        let file = Runs.runPath (Runs.sessionDir ws "s1") "implement"
        for recorded, expected in [ "web", "web"; "gone", "api" ] do
            let run = JsonNode.Parse(File.ReadAllText file).AsObject()
            run["repo"] <- JsonValue.Create recorded
            File.WriteAllText(file, run.ToJsonString())
            let s = session (workspace (build [ ws ]) ws) "s1"
            for list in [ "steps"; "current" ] do
                Assert.Equal(expected, str (items s list |> List.find (fun c -> str c "key" = "implement")) "repo"))

[<Fact>]
let ``a step without declared files on its card names no repo`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "shop")
        makeRepo (Path.Combine(ws, "shop-api"))
        makeRepo (Path.Combine(ws, "shop-web"))
        setManifest ws twoRepos
        paused ws "s1"
        step ws "s1" "implement" DateTime.UtcNow None
        step ws "s1" "nocard" DateTime.UtcNow None
        File.Delete(Path.Combine(Runs.runDir (Runs.sessionDir ws "s1") "nocard", "card.json"))
        let w = workspace (build [ ws ]) ws
        Assert.All(items (session w "s1") "steps", fun s -> Assert.Null(s["repo"]))
        Assert.Equal<string list>([ "in_progress"; "idle"; "idle" ], [ str w "status"; str (repo w "api") "status"; str (repo w "web") "status" ]))

[<Fact>]
let ``secret events show rule, file and line only`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "plain")
        setManifest ws "{}"
        write (Path.Combine(ws, "_code_agent", "s1", "events.jsonl"))
            ("""{"at":"2026-11-01T10:05:00Z","type":"secret_seen","payload":{"tool":"Bash","rule":"generic-api-key","value":"MUST-NOT-APPEAR"}}""" + "\n"
             + """{"at":"2026-11-01T10:06:00Z","type":"secret_detected","payload":{"key":"implement","findings":[{"file":"src/a.cs","line":12,"rule":"aws-access-token","extra":"MUST-NOT-APPEAR"}]}}""" + "\n")
        let hub = build [ ws ]
        Assert.DoesNotContain("MUST-NOT-APPEAR", hub.ToJsonString())
        Assert.Equal(2, int (sub (workspace hub ws) "counts") "secret_events"))

[<Fact>]
let ``git is read once in 30 seconds, and a slow repo does not hold the document`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "shop")
        makeRepo (Path.Combine(ws, "shop-api"))
        makeRepo (Path.Combine(ws, "shop-web"))
        setManifest ws twoRepos
        let reads = Collections.Concurrent.ConcurrentQueue<string>()
        use release = new ManualResetEventSlim(false)
        let state (folder: string) : Result<Repos.GitState, string> =
            reads.Enqueue(Path.GetFileName folder)
            if folder.EndsWith "shop-web" then release.Wait()
            Ok { Branch = Some "main"; Head = None; ChangedFiles = 0; ReadAt = DateTime.UtcNow }
        // long enough for the quick repo on a busy machine
        let reader = HubData.Reader { probes with GitState = state; GitBudgetMs = 5_000 }
        let first = workspace (reader.Build(input [ ws ])) ws
        Assert.Equal("main", str (sub (repo first "api") "git") "branch")
        Assert.Null(str (repo first "web") "git")
        Assert.Contains(strings (repo first "web") "problems", fun p -> p.Contains "takes too long")
        // the late read is not started again and not waited for again
        let clock = Stopwatch.StartNew()
        reader.Build(input [ ws ]) |> ignore
        Assert.True(clock.ElapsedMilliseconds < 4_500L, $"{clock.ElapsedMilliseconds} ms")
        release.Set()
        Assert.True(SpinWait.SpinUntil((fun () -> not (isNull (str (repo (workspace (reader.Build(input [ ws ])) ws) "web") "git"))), 10_000))
        Assert.Equal<string list>([ "shop-api"; "shop-web" ], reads |> Seq.sort |> Seq.toList))

[<Fact>]
let ``a folder that does not answer is one unavailable row, and the others arrive`` () =
    withRoot (fun root ->
        let dead, alive = Path.Combine(root, "dead"), Path.Combine(root, "alive")
        setManifest dead """{"project":{"name":"Dead"}}"""
        setManifest alive "{}"
        use release = new ManualResetEventSlim(false)
        let asked = ref 0
        let exists (path: string) =
            if path = dead then
                Interlocked.Increment asked |> ignore
                release.Wait()
            Directory.Exists path
        let reader = HubData.Reader { probes with FolderExists = exists; WorkspaceBudgetMs = 5_000 }
        for _ in 1..2 do
            let hub = reader.Build(input [ dead; alive ])
            Assert.Equal<string list>([ "path_unavailable"; "ok" ], [ str (workspace hub dead) "availability"; str (workspace hub alive) "availability" ])
            Assert.Contains(strings (workspace hub dead) "problems", fun p -> p.Contains "in time")
        Assert.Equal(1, asked.Value)
        release.Set()
        Assert.True(SpinWait.SpinUntil((fun () -> str (workspace (reader.Build(input [ dead; alive ])) dead) "name" = "Dead"), 10_000)))

// ---------------------------------------------------------------------------
// The tasks of the plan (FR-037)
// ---------------------------------------------------------------------------

/// The engine run r1 with the definition of the full lane.
let private fullLane (ws: string) =
    paused ws "s1"
    write (Path.Combine(ws, ".specify", "workflows", "runs", "r1", "workflow.yml")) (File.ReadAllText(Path.Combine(checkout (), "core", "workflows", "pipeline-full", "workflow.yml")))

/// The run record of a step of the lane, in `state`.
let private record (ws: string) (engineRun: string) (stepId: string) (role: string) (task: string option) (state: RunState.RunState) =
    let sdir = Runs.sessionDir ws "s1"
    let n: Runs.NewRun =
        { Key = Steps.keyOf stepId; Session = "s1"; EngineRunId = Some engineRun; StepId = stepId; TaskId = task; Role = role; Agent = "developer"; AgentLayer = "core"
          Isolation = "none"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
    let run, _ = Runs.newRun t0 n
    Runs.writeRun sdir { run with State = state; DispatchedAt = Some(Runs.utcStamp t0) }

let private planOf (ws: string) (engineRun: string) (accepted: bool) (tasks: string) =
    record ws engineRun "tasks" "planning" None RunState.Closed
    write (Runs.handoffPath (Runs.sessionDir ws "s1") "tasks") ("""{"accepted":ACCEPTED,"result":"done","outputs":{"parallel_tasks":TASKS}}""".Replace("ACCEPTED", (if accepted then "true" else "false")).Replace("TASKS", tasks))

/// Tasks with these ids; each may change a file of its own.
let private plan (ws: string) (ids: string list) =
    planOf ws "r1" true ("[" + String.Join(",", ids |> List.map (fun id -> """{"id":"ID","title":"Do ID","files":["src/ID.cs"]}""".Replace("ID", id))) + "]")

let private implementStep (n: int) = $"implement:task:{n}"
let private cardFor (ws: string) (n: int) (task: string) (state: RunState.RunState) = record ws "r1" (implementStep n) "implement" (Some task) state

let private heldBack (ws: string) (at: DateTime) (task: string) (by: string) (dependency: bool) =
    let held: Steps.HeldCard = { Key = "k-" + task; TaskId = task; HeldBy = by; HeldByKey = "k-" + by; Overlap = (if dependency then None else Some("src/x.cs", "src/x.cs")) }
    for e in Steps.serializedEvents (Runs.utcStamp at) [] [ held ] do Journal.append (Runs.eventsPath (Runs.sessionDir ws "s1")) e

let private one (ws: string) : JsonObject = session (workspace (build [ ws ]) ws) "s1"
let private tasksIn (ws: string) : JsonObject list = items (one ws) "tasks"
let private states (ws: string) : string list = tasksIn ws |> List.map (fun t -> str t "state")
let private waits (ws: string) (id: string) : (string * string * string) list =
    items (tasksIn ws |> List.find (fun t -> str t "id" = id)) "waits_for" |> List.map (fun w -> str w "id", str w "why", str w "open")

let private withPlain (manifest: string) (f: string -> unit) =
    withRoot (fun root ->
        let ws = Path.Combine(root, "plain")
        setManifest ws manifest
        fullLane ws
        f ws)

[<Fact>]
let ``FR-037 a session has no tasks before a plan is accepted, and says so when the plan cannot be read`` () =
    withPlain "{}" (fun ws ->
        let nothing () =
            let s = one ws
            Assert.True(s.ContainsKey "tasks")
            Assert.Null s["tasks"]
            strings s "problems" |> List.filter (fun p -> p.StartsWith "tasks of the plan")
        Assert.Empty(nothing ())
        // handed in, and refused or not looked at yet
        planOf ws "r1" false """[{"id":"T1","title":"One","files":["a"]}]"""
        Assert.Empty(nothing ())
        plan ws [ "T1" ]
        record ws "r1" "tasks" "planning" None RunState.Dispatched
        Assert.Empty(nothing ())
        // the plan of an earlier engine run
        planOf ws "r0" true """[{"id":"T1","title":"One","files":["a"]}]"""
        Assert.Empty(nothing ())
        for bad in [ "7"; "null"; """[{"title":"no id"}]"""; "[1]" ] do
            planOf ws "r1" true bad
            Assert.Single(nothing ()) |> ignore
        write (Runs.handoffPath (Runs.sessionDir ws "s1") "tasks") "{ not json"
        Assert.Single(nothing ()) |> ignore
        planOf ws "r1" true "[]"
        Assert.Empty(tasksIn ws)
        // a session that cannot be read has the field too
        write (Path.Combine(ws, "_code_agent", "bad", "state.json")) "{ not json"
        Assert.True((session (workspace (build [ ws ]) ws) "bad").ContainsKey "tasks"))

[<Fact>]
let ``FR-037 a task has what the plan says, the keys of its cards and a state`` () =
    withPlain "{}" (fun ws ->
        planOf ws "r1" true
            """[{"id":"T1","title":"One","files":["src/a.cs","src/b.cs"],"work_kind":"Feature"},{"id":"T2","title":"[fix] Two","files":["src/c.cs"]},{"id":"T3","files":["src/d.cs"],"work_kind":"odd"}]"""
        record ws "r1" "diagnose:diagnose-task:0" "implement" (Some "T2") RunState.Closed
        cardFor ws 1 "T2" RunState.Dispatched
        let all = tasksIn ws
        Assert.Equal<string list>([ "id"; "title"; "files"; "repo"; "work_kind"; "state"; "waits_for"; "keys" ], all.Head |> Seq.map (fun (KeyValue(k, _)) -> k) |> Seq.toList)
        Assert.Equal<(string * string * string * string * string) list>(
            [ "T1", "One", ".", "feature", "ready"; "T2", "[fix] Two", ".", "fix", "in_progress"; "T3", "", ".", null, "ready" ],
            all |> List.map (fun t -> str t "id", str t "title", str t "repo", str t "work_kind", str t "state"))
        Assert.Equal<string list>([ "src/a.cs"; "src/b.cs" ], strings all[0] "files")
        Assert.Empty(strings all[0] "keys")
        let inSteps = items (one ws) "steps" |> List.filter (fun s -> str s "task" = "T2") |> List.map (fun s -> str s "key")
        Assert.Equal(2, inSteps.Length)
        Assert.Equal<string list>(inSteps, strings all[1] "keys"))

[<Fact>]
let ``FR-037 the implement card gives the state, and a diagnosis alone has done nothing yet`` () =
    withPlain "{}" (fun ws ->
        plan ws [ "T1" ]
        let diagnose = record ws "r1" "diagnose:diagnose-task:0" "implement" (Some "T1")
        diagnose RunState.Dispatched
        Assert.Equal<string list>([ "in_progress" ], states ws)
        diagnose RunState.Failed
        Assert.Equal<string list>([ "failed" ], states ws)
        diagnose RunState.Closed
        Assert.Equal<string list>([ "ready" ], states ws)
        for state, expected in
            [ RunState.Opened, "in_progress"; RunState.Dispatched, "in_progress"; RunState.Rejected, "in_progress"; RunState.Stale, "in_progress"
              RunState.Failed, "failed"; RunState.Closed, "in_review"; RunState.Aborted, "ready" ] do
            cardFor ws 0 "T1" state
            Assert.Equal<string list>([ expected ], states ws))

[<Fact>]
let ``FR-037 an accepted task is in review until the human approves, the run completes, or when the lane has no review`` () =
    withPlain "{}" (fun ws ->
        plan ws [ "T1"; "T2" ]
        cardFor ws 0 "T1" RunState.Closed
        let definition = Path.Combine(ws, ".specify", "workflows", "runs", "r1", "workflow.yml")
        Assert.Equal<string list>([ "in_review"; "ready" ], states ws)
        // an answer to another gate is none to the review
        let entry (gate: string) (verdict: string) : RunGuard.LedgerEntry = { (Unchecked.defaultof<RunGuard.LedgerEntry>) with Gate = gate; Verdict = verdict; At = "2026-11-01T09:00:00Z"; Source = "" }
        let answered (gate: string) (verdict: string) = writeLock ws { lock ws "s1" [] with Gates = [ "review-tasks"; "review-final" ]; Ledger = [ entry gate verdict ] }
        answered "review-tasks" "approve"
        Assert.Equal<string list>([ "in_review"; "ready" ], states ws)
        answered "review-final" "reject"
        Assert.Equal<string list>([ "in_review"; "ready" ], states ws)
        answered "review-final" "approve"
        Assert.Equal<string list>([ "done"; "ready" ], states ws)
        writeLock ws (lock ws "s1" [])
        // the verdict of a round of this run, before the gate is passed
        ReviewStore.writeRound ws "s1"
            { ReviewId = "review-1"; Round = 1; Base = ""; Head = ""; BaseGiven = false; Repos = []; Task = None; Feature = None; MinorCap = 5; Package = "package.md"; Marks = None
              Findings = []; Triage = None; Threads = None; Verdict = None }
        let file = ReviewStore.verdictPath ws "s1" 1
        let verdict (word: string) (run: string) =
            let part: ReviewStore.PartAnswer = { Number = 1; Path = "src/T1.cs"; Repo = ""; State = (if word = "approved" then "approved" else "changes"); ApprovedIn = None; Rest = false; Own = false; Marks = [] }
            let comments: ReviewStore.Comment list = if word = "approved" then [] else [ { Id = "C1"; Kind = "change"; Path = "src/T1.cs"; Repo = ""; Lines = "1"; Text = "x" } ]
            let answer: ReviewStore.Answer = { Parts = [ part ]; Comments = comments; Origin = "chat"; Attestation = "human-attested"; EngineRun = "r1" }
            Assert.Equal(Ok(), ReviewStore.writeVerdictOf (Some answer) [] ws "s1"
                { Verdict = word; Source = "chat"; ReviewId = "review-1"; Round = 1; ArvReview = None; ArvRound = None; Head = ""; At = "2026-11-01T10:00:00Z" })
            // it is written for the run of now
            let o = JsonNode.Parse(File.ReadAllText file).AsObject()
            Assert.Equal("r1", str o "engine_run")
            o["engine_run"] <- JsonValue.Create run
            File.WriteAllText(file, o.ToJsonString())
        let forget () = File.Delete file
        verdict "changes_requested" "r1"
        Assert.Equal<string list>([ "in_review"; "ready" ], states ws)
        forget ()
        verdict "approved" "r0"
        Assert.Equal<string list>([ "in_review"; "ready" ], states ws)
        forget ()
        verdict "approved" "r1"
        Assert.Equal<string list>([ "done"; "ready" ], states ws)
        forget ()
        Assert.Equal<string list>([ "in_review"; "ready" ], states ws)
        // a lane without a review
        let lane = File.ReadAllText definition
        File.WriteAllText(definition, lane.Replace("verdict_file: review", "show_file: x.md"))
        Assert.Equal<string list>([ "done"; "ready" ], states ws)
        File.WriteAllText(definition, lane)
        // the run came to its end: what was never done is still not done
        write (Path.Combine(ws, ".specify", "workflows", "runs", "r1", "state.json")) """{"run_id":"r1","workflow_id":"pipeline-full","status":"completed","error":null}"""
        Assert.Equal<string list>([ "done"; "ready" ], states ws))

/// An issue of beads that waits for others.
let private issue (id: string) (kind: string) (on: string list) : string =
    let deps = on |> List.map (fun x -> """{"issue_id":"ID","depends_on_id":"ON","type":"KIND","created_by":"x"}""".Replace("ID", id).Replace("ON", x).Replace("KIND", kind))
    """{"id":"ID","title":"x","status":"open","dependencies":[DEPS]}""".Replace("ID", id).Replace("DEPS", String.Join(",", deps))

[<Fact>]
let ``FR-037 the order comes from the exported issues of beads, and a task waits until the other one is accepted`` () =
    withPlain """{"tracker":{"type":"beads"}}""" (fun ws ->
        plan ws [ "T1"; "T2"; "T3"; "T4" ]
        Assert.Equal<string list>([ "ready"; "ready"; "ready"; "ready" ], states ws)
        write (Path.Combine(ws, ".beads", "issues.jsonl"))
            (String.Join("\n",
                [ issue "T2" "blocks" [ "T1"; "outside"; "T2"; "T1" ]; """{"id":"T3","dependencies":[{"depends_on_id":"T1" """; "depends_on_id"; "[\"depends_on_id\"]"; ""
                  """{"id":"T3","dependencies":["depends_on_id",{"depends_on_id":7,"issue_id":"T3","type":"blocks"}]}"""
                  issue "T3" "waits-for" [ "T2" ]; issue "T3" "conditional-blocks" [ "T1" ]; issue "T4" "parent-child" [ "T1" ]; issue "outside" "blocks" [ "T1" ] ]))
        Assert.Equal<(string * string * string) list>([ "T1", "tracker", "true" ], waits ws "T2")
        Assert.Equal<(string * string * string) list>([ "T1", "tracker", "true"; "T2", "tracker", "true" ], waits ws "T3")
        Assert.Empty(waits ws "T4")
        Assert.Equal<string list>([ "ready"; "waiting"; "waiting"; "ready" ], states ws)
        // being worked on is not enough
        cardFor ws 0 "T1" RunState.Dispatched
        Assert.Equal<string list>([ "in_progress"; "waiting"; "waiting"; "ready" ], states ws)
        cardFor ws 0 "T1" RunState.Closed
        Assert.Equal<(string * string * string) list>([ "T1", "tracker", "false" ], waits ws "T2")
        Assert.Equal<string list>([ "in_review"; "ready"; "waiting"; "ready" ], states ws)
        // the same file says nothing to a workspace with another tracker
        setManifest ws """{"tracker":{"type":"none"}}"""
        Assert.Empty(waits ws "T3"))

[<Fact>]
let ``FR-037 the order comes from a card that was held back, but not from one of an earlier engine run`` () =
    withPlain """{"tracker":{"type":"beads"}}""" (fun ws ->
        plan ws [ "T1"; "T2"; "T3" ]
        heldBack ws (t0.AddHours -1.0) "T3" "T2" false
        Assert.Empty(waits ws "T3")
        heldBack ws (t0.AddMinutes 5.0) "T2" "T1" false
        heldBack ws (t0.AddMinutes 5.0) "T3" "T1" true
        heldBack ws (t0.AddMinutes 5.0) "T3" "outside" false
        Assert.Equal<(string * string * string) list>([ "T1", "files", "true" ], waits ws "T2")
        Assert.Equal<(string * string * string) list>([ "T1", "tracker", "true" ], waits ws "T3")
        // held for its files, and the tracker says the same: one entry
        write (Path.Combine(ws, ".beads", "issues.jsonl")) (issue "T2" "blocks" [ "T1" ])
        Assert.Equal<(string * string * string) list>([ "T1", "tracker", "true" ], waits ws "T2"))

[<Fact>]
let ``FR-037 the export of the tracker is read up to a limit, and that is said`` () =
    withPlain """{"tracker":{"type":"beads"}}""" (fun ws ->
        plan ws [ "T1"; "T2"; "T3" ]
        let file = Path.Combine(ws, ".beads", "issues.jsonl")
        write file (issue "T2" "blocks" [ "T1" ] + "\n" + String(' ', PlanTasks.maxExportBytes) + "\n" + issue "T3" "blocks" [ "T1" ] + "\n")
        let s = one ws
        Assert.Contains(strings s "problems", fun p -> p.StartsWith "order of the tasks" && p.Contains "too long")
        Assert.Equal<int list>([ 0; 1; 0 ], items s "tasks" |> List.map (fun t -> (items t "waits_for").Length)))

[<Fact>]
let ``FR-037 the repo of a task is the one of its card, else the one its files lie in`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "shop")
        for r in [ "shop-api"; "shop-web" ] do makeRepo (Path.Combine(ws, r))
        setManifest ws twoRepos
        fullLane ws
        planOf ws "r1" true
            """[{"id":"T1","title":"a","files":["shop-api/a.cs"]},{"id":"T2","title":"b","files":["shop-api/a.cs","shop-web/b.ts"]},{"id":"T3","title":"c","files":["docs/x.md"]},{"id":"T4","title":"d","files":["shop-api/a.cs","../../out"]},{"id":"T5","title":"e","files":["shop-api/a.cs"]}]"""
        cardFor ws 4 "T5" RunState.Dispatched
        let file = Runs.runPath (Runs.sessionDir ws "s1") (Steps.keyOf (implementStep 4))
        let run = JsonNode.Parse(File.ReadAllText file).AsObject()
        run["repo"] <- JsonValue.Create "web"
        File.WriteAllText(file, run.ToJsonString())
        Assert.Equal<string list>([ "api"; null; null; "api"; "web" ], tasksIn ws |> List.map (fun t -> str t "repo")))

// ---------------------------------------------------------------------------
// Contract parity (T006)
// ---------------------------------------------------------------------------

/// Field sets seen per object type of the contract.
let private shapes (hub: JsonObject) : (string * Set<string>) list =
    let keys (o: JsonObject) = o |> Seq.map (fun (KeyValue(k, _)) -> k) |> Set.ofSeq
    let child (o: JsonObject) (key: string) = match o[key] with :? JsonObject as x -> [ x ] | _ -> []
    let sums (o: JsonObject) (names: string list) = [ for n in names -> "Sum", keys (sub o n) ]
    let amounts (o: JsonObject) (key: string) = [ for x in items o key -> "UsageAmount", keys x ]
    let attempts (o: JsonObject) (key: string) =
        [ for x in items o key do
              yield "AttemptUsage", keys x
              yield! amounts x "amounts"
              for a in items x "agents" do
                  yield "AgentUsage", keys a
                  yield! amounts a "amounts" ]
    [ yield "Hub", keys hub
      for k in items hub "keys" do yield "SigningKey", keys k
      for a in items hub "attention" do
          yield "Attention", keys a
          for l in child a "later" do yield "Later", keys l
      for w in items hub "workspaces" do
          yield "Workspace", keys w
          yield "Counts", keys (sub w "counts")
          yield "Skills", keys (sub w "skills")
          for a in items (sub w "skills") "agents" do yield "AgentSkills", keys a
          yield "GateDecisions", keys (sub w "gate_decisions")
          for g in items (sub w "gate_decisions") "per_gate" do yield "GateDecisionCount", keys g
          let used = sub w "usage"
          yield "WorkspaceUsage", keys used
          yield! sums used [ "total" ]
          yield "UsageLimits", keys (sub used "limits")
          for r in items used "rows" do yield "UsageRow", keys r
          for c in items used "card_counts" do yield "CardCount", keys c
          for r in items w "repos" do
              yield "Repo", keys r
              for g in child r "git" do yield "GitState", keys g
              for c in items r "current" do yield "RepoCurrent", keys c
          for s in items w "sessions" do
              yield "Session", keys s
              for e in child s "ended" do yield "Ended", keys e
              for r in child s "review" do
                  yield "Review", keys r
                  if not (isNull r["parts"]) then for p in items r "parts" do yield "ReviewPart", keys p
                  for c in items r "comments" do
                      yield "ReviewComment", keys c
                      for x in child c "reply" do yield "ReviewReply", keys x
              if not (isNull s["tasks"]) then
                  for t in items s "tasks" do
                      yield "Task", keys t
                      for x in items t "waits_for" do yield "TaskWait", keys x
              for c in items s "current" do yield "CurrentCard", keys c
              for x in items s "steps" do
                  yield "Step", keys x
                  for c in child x "session" do yield "CardSession", keys c
                  if not (isNull x["usage"]) then yield! attempts x "usage"
              let used = sub s "usage"
              yield "SessionUsage", keys used
              yield! sums used [ "total"; "later_attempts" ]
              yield! amounts used "orchestration"
              for c in items used "earlier_cards" do
                  yield "EarlierCard", keys c
                  yield! attempts c "attempts"
              for g in items s "gates" do yield "Gate", keys g ]

/// Secret events leave absent fields out, so they are compared as the union per event type.
let private secretFields (hub: JsonObject) : Set<string> =
    [ for w in items hub "workspaces" do
          for s in items w "sessions" do
              for e in items s "secret_events" do
                  for KeyValue(k, _) in e do yield k ]
    |> Set.ofList

[<Fact>]
let ``T006: the web fixture and the document have the same fields, object type by object type`` () =
    let fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(checkout (), "web", "src", "fixtures", "hub.json"))).AsObject()
    withRoot (fun root ->
        let ws = shop root
        write (Path.Combine(ws, ".agents", "agents", "developer", "skills", "one", "SKILL.md")) "x"
        let decision = { GateRecords.basic ws t0 "s1" "gate_verdict" "review-spec" "pipeline-micro" with Answer = "approve" }
        Assert.True(Result.isOk (GateRecords.write ws decision))
        // a finished session, one that cannot be read, and every kind of secret event
        write (Path.Combine(ws, "_code_agent", "s2", "state.json")) """{"workflow":{"id":"pipeline-micro","run_id":"r2","status":"completed"}}"""
        Assert.Equal(Ok(), RunGuard.markEnded ws "s2" "r2" RunGuard.endedCompleted t0)
        write (Path.Combine(ws, "_code_agent", "s3", "state.json")) "{ not json"
        write (Path.Combine(ws, "_code_agent", "s2", "events.jsonl"))
            ("""{"at":"2026-11-01T10:05:00Z","type":"secret_seen","agent":"developer","payload":{"tool":"Bash","rule":"r"}}""" + "\n"
             + """{"at":"2026-11-01T10:06:00Z","type":"secret_detected","agent":"developer","payload":{"key":"k","findings":[{"file":"a","line":1,"rule":"r","commit":"c"}]}}""" + "\n"
             + """{"at":"2026-11-01T10:07:00Z","type":"secret_scan_failed","agent":"developer","payload":{"key":"k","reason":"x"}}""" + "\n")
        // a plan of which one task waits for the other
        plan ws [ "T1"; "T2" ]
        write (Path.Combine(Runs.runDir (Runs.sessionDir ws "s1") "tasks", "card.json")) """{"kind":"agent","required_outputs":["parallel_tasks"]}"""
        heldBack ws (t0.AddMinutes 5.0) "T2" "T1" false
        // a card of this and one of an earlier engine run, with a call of each and one of the main chat
        let sdir = Runs.sessionDir ws "s1"
        let chat: Attempts.Chat = { Host = Attempts.claude; Id = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa" }
        let logs = Path.Combine(root, "claude", "-shop", chat.Id)
        let now = DateTime.UtcNow
        let call (id: string) = """{"type":"assistant","timestamp":"AT","message":{"id":"ID","model":"claude-opus-5-5","usage":{"input_tokens":1,"output_tokens":1}}}""".Replace("AT", now.ToString "o").Replace("ID", id)
        let agent (key: string) =
            let run = Assert.IsType<Runs.Run>(match Runs.tryReadRun sdir key with Some(Ok r) -> box r | _ -> null)
            let mark = Attempts.newMark ()
            Attempts.add now (Some chat) run "claude" "developer" (Some mark) None run.Extra
            Attempts.markDone (now.AddMinutes 1.0) (Some chat) run
            Runs.writeRun sdir run
            write (Path.Combine(logs, "subagents", $"agent-{key}.jsonl"))
                ("""{"type":"user","timestamp":"AT","message":{"content":"MARK"}}""".Replace("AT", now.ToString "o").Replace("MARK", Attempts.markText mark) + "\n" + call key + "\n")
        for key in [ "implement"; "specify" ] do agent key
        write (logs + ".jsonl") (call "main" + "\n")
        Directory.CreateDirectory(Path.Combine(sdir, "runs.archive", "r0")) |> ignore
        Directory.Move(Path.Combine(sdir, "runs", "specify"), Path.Combine(sdir, "runs.archive", "r0", "specify"))
        UsageLogs.withRoots { Claude = Path.Combine(root, "claude"); Copilot = Path.Combine(root, "copilot") } (fun () ->
            Assert.True(match Usage.collect ws "s1" now with Ok(Usage.Written _) -> true | _ -> false))
        // the card is out in a session of its own
        let outRun = Runs.runPath sdir "implement"
        let o = JsonNode.Parse(File.ReadAllText outRun).AsObject()
        o["state"] <- JsonValue.Create "dispatched"
        (Seq.last (o[Attempts.field].AsArray())).["way"] <- JsonValue.Create HostAdapters.sessionWay
        File.WriteAllText(outRun, o.ToJsonString())
        // a review answered by file, whose fix answered the change, and an item that was put off
        ReviewStore.writeRound ws "s2"
            { ReviewId = "review-1"; Round = 1; Base = ""; Head = ""; BaseGiven = false; Repos = []; Task = None; Feature = None; MinorCap = 5; Package = "package.md"; Marks = None
              Findings = []; Triage = None; Threads = None; Verdict = None }
        let answer: ReviewStore.Answer =
            { Parts = [ { Number = 1; Path = "shop-api/src/a.txt"; Repo = "api"; State = "changes"; ApprovedIn = None; Rest = false; Own = false; Marks = [] } ]
              Comments = [ { Id = "C1"; Kind = "change"; Path = "shop-api/src/a.txt"; Repo = "api"; Lines = "1"; Text = "x" } ]
              Origin = "chat"; Attestation = "human-attested"; EngineRun = "r2" }
        Assert.Equal(Ok(), ReviewStore.writeVerdictOf (Some answer) [] ws "s2"
            { Verdict = "changes_requested"; Source = "chat"; ReviewId = "review-1"; Round = 1; ArvReview = None; ArvRound = None; Head = ""; At = "2026-11-01T10:00:00Z" })
        let fix = ReviewParts.fixKey 1 "api"
        step ws "s2" fix t0 None
        let fixRun = Runs.runPath (Runs.sessionDir ws "s2") fix
        File.WriteAllText(fixRun, (File.ReadAllText fixRun).Replace("\"dispatched\"", "\"closed\""))
        write (Runs.handoffPath (Runs.sessionDir ws "s2") fix) """{"result":"done","outputs":{"review_changes":[{"id":"C1","done":true,"where":"a.txt:1"}]}}"""
        let key: Keys.Key =
            { Name = "mac"; Added = "2026-11-01T10:00:00Z"
              Kind = Keys.Passkey { CredentialId = "AQ"; Algorithm = -7; PublicKey = [| 1uy |]; SignCount = 0u; Aaguid = Guid.Empty.ToString(); Synced = false } }
        Assert.True((Keys.addKey now Keys.empty key (Some 8765) "").IsOk)
        let marked = str (items (build [ ws ]) "attention").Head "id"
        Assert.Equal(Ok(), HubData.putOff marked { Until = None; Note = ""; At = now } now)
        let hub = build [ ws; Path.Combine(root, "gone") ]
        let expected = shapes fixture |> List.groupBy fst |> List.map (fun (t, xs) -> t, xs |> List.map snd |> List.distinct) |> Map.ofList
        let actual = shapes hub |> List.groupBy fst |> List.map (fun (t, xs) -> t, xs |> List.map snd |> List.distinct) |> Map.ofList
        Assert.Equal<string list>(expected |> Map.toList |> List.map fst, actual |> Map.toList |> List.map fst)
        for KeyValue(t, sets) in expected do
            let show (xs: Set<string> list) = xs |> List.map (fun s -> String.Join(",", s)) |> String.concat " | "
            Assert.True(sets.Length = 1, $"{t} in web/src/fixtures/hub.json has objects with different fields: {show sets}")
            Assert.True(actual[t].Length = 1, $"{t} in the document has objects with different fields: {show actual[t]}")
            let missing, extra = sets.Head - actual[t].Head, actual[t].Head - sets.Head
            Assert.True(missing.IsEmpty && extra.IsEmpty, $"{t}: only in the fixture [{show [ missing ]}], only in the document [{show [ extra ]}]")
        Assert.Equal<string list>(Set.toList (secretFields fixture), Set.toList (secretFields hub)))
