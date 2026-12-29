module Agentic.Tool.Tests.RoutingTests

// Spec 021 step 3 (FR-005 to FR-009, SC-001, SC-003, SC-005): which repo a card belongs to, what its brief says about it,
// and the checks of the plan. The workspace is the one of RepoChecksTests; the engine's files are written by the test.

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

/// A lane shaped like the shipped ones: requirements, plan, tasks, the tasks gate, one implement card per task.
let private workflow = """workflow:
  id: wf
steps:
  - id: specify
    type: agent
    role: requirements
  - id: plan
    type: agent
    role: design
  - id: cut
    type: agent
    role: planning
    required_outputs: [parallel_tasks]
  - id: analyze
    type: agent
    role: planning
  - id: ok-tasks
    type: gate
    message: "Review tasks before implement."
    options: [approve, reject]
    verdict_input: tasks_verdict
  - id: fan
    type: fan-out
    step:
      id: impl
      type: agent
      role: implement
  - id: ok-final
    type: gate
    message: "Approve delivery."
    options: [approve, reject]
    verdict_input: final_verdict
"""

/// The steps the engine waits at now: (step id, type, fields of the card stub).
let private setSteps (ws: string) (steps: (string * string * (string * JsonNode) list) list) =
    let sdir = Runs.sessionDir ws session
    for (id, kind, fields) in steps do
        if kind = "agent" then
            let key = id.Replace(":", "__")
            let o = JsonObject()
            o["key"] <- JsonValue.Create key
            o["step_id"] <- JsonValue.Create id
            for (k, v) in fields do o[k] <- v
            // journaled as the tool's own write: in a run the engine writes the stub while `step done` resumes it
            Directory.CreateDirectory(at sdir $"runs/{key}") |> ignore
            PathSafety.SafeFile.WriteAllText(at sdir $"runs/{key}/card.json", o.ToJsonString())
    let rows = String.Join(",", [ for (id, kind, _) in steps -> $"\"{id}\":{{\"type\":\"{kind}\",\"status\":\"paused\"}}" ])
    write (at ws ".specify/workflows/runs/r1/state.json")
        ("""{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"x","created_at":"2026-12-22T08:00:00Z","step_results":{""" + rows + "}}")

let private agentStep (id: string) (role: string) (more: (string * JsonNode) list) = id, "agent", ("role", JsonValue.Create role :> JsonNode) :: more

let private texts (items: string list) : JsonNode =
    let a = JsonArray()
    for i in items do a.Add(JsonValue.Create i)
    a

let private implStep (n: int) (files: string list) =
    let item = JsonObject()
    item["id"] <- JsonValue.Create $"T00{n}"
    item["title"] <- JsonValue.Create "Add the order total"
    item["files"] <- texts files
    agentStep $"fan:impl:{n}" "implement" [ "inside_fan_out", JsonValue.Create true; "item", item ]

let private registry =
    """{"roles":{
"requirements":{"agent":"ba-analyst","layer":"core","path":".agents/agents/ba-analyst.md","tier":"strong"},
"design":{"agent":"architect","layer":"core","path":".agents/agents/architect.md","tier":"strong"},
"planning":{"agent":"team-lead","layer":"core","path":".agents/agents/team-lead.md","tier":"strong"},
"implement":{"agent":"developer","layer":"core","path":".agents/agents/developer.md","tier":"simple"}},
"lanes":[{"lane":"full","workflow":"wf","layer":"core","path":"x","when":"x","delivers_code":true}]}"""

/// What `reins update` places for the developer: one skill and one module of each of two packs, and those of the core.
let private place (ws: string) =
    let entry (kind: string) (name: string) (source: string) =
        $"""{{"agent":"developer","kind":"{kind}","name":"{name}","layer":"catalog","source":"{source}","files":{{}}}}"""
    let items =
        [ "skill", "code-search", "core/skills/code-search"
          "skill", "dotnet-format", "packs/dotnet-minimal/skills/dotnet-format"
          "skill", "swift-package", "packs/ios-native/skills/swift-package"
          "module", "implement-steps", "core/skills/implement-steps"
          "module", "dotnet-minimal-developer", "packs/dotnet-minimal/skills/dotnet-minimal-developer"
          "module", "node-typescript-developer", "packs/node-typescript/skills/node-typescript-developer" ]
    write (at ws ".agents/placement.lock.json") ("{\"version\":1,\"entries\":[" + String.Join(",", [ for (k, n, s) in items -> entry k n s ]) + "]}")
    for (kind, name, _) in items do
        write (at ws (if kind = "skill" then ModuleIndex.skillPath "developer" name else ModuleIndex.modulePath "developer" name)) (name + "\n")
    write (at ws (ModuleIndex.indexPath "developer"))
        ("# Modules of developer\n\n## Modules\n\n" + String.Join("\n", [ for (k, n, _) in items do if k = "module" then $"- {n} — load it" ]) + "\n")

/// The manifest of a routed workspace: packs and commands of the workspace itself, and the repo table when there is one.
let private manifest (repos: string) =
    """{"host":"copilot","hosts":["copilot"],"project":{"name":"shop"},"packs":["dotnet-minimal","node-typescript"],
"build":{"command":"make build"},"test":{"command":"make test"},"format":{"command":"make format"}"""
    + (if repos = "" then "" else ",\"workspace\":{\"repos\":" + repos + "}") + "}"

let private changeLock (ws: string) (change: RunGuard.RunLock -> RunGuard.RunLock) =
    match RunGuard.read ws session "r1" with
    | Ok(Some lock) -> Assert.Equal(Ok(), RunGuard.write ws (change lock))
    | other -> failwith $"{other}"

/// The human approved the tasks gate through the tool (the guard lets nothing after a gate go out without it).
let private approveTasks (ws: string) =
    changeLock ws (fun l -> { l with Ledger = [ { Gate = "ok-tasks"; Verdict = "approve"; At = "2026-12-22T09:00:00Z"; Source = "step done" } ] })

let private routed (kind: Root) (repos: string) (f: string -> unit) =
    workspaceWith kind repos "" true (fun ws ->
        write (Repos.manifestPath ws) (manifest repos)
        write (at ws ".agents/registry.json") registry
        for agent in [ "ba-analyst"; "architect"; "team-lead"; "developer" ] do write (at ws $".agents/agents/{agent}.md") (agent + "\n")
        place ws
        write (at ws ".specify/workflows/runs/r1/workflow.yml") workflow
        // the run lock holds the hash of the workflow
        changeLock ws (fun l -> { l with Hash = (RunGuard.fileHash (at ws ".specify/workflows/runs/r1/workflow.yml")).Value })
        for old in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do Directory.Delete(old, true)
        f ws)

let private runFile (ws: string) (key: string) (name: string) = File.ReadAllText(at (Runs.sessionDir ws session) $"runs/{key}/{name}")
let private cardOf (ws: string) (key: string) : JsonObject = (JsonNode.Parse(runFile ws key "card.json")).AsObject()
let private briefOf (ws: string) (key: string) : string = runFile ws key "brief.md"

let private issue (ws: string) (keys: string list) =
    match nextOf ws None false with
    | Ok got -> Assert.Equal<string list>(List.sort keys, List.sort got)
    | Error e -> failwith $"step next was refused: {e}"

let private field (o: JsonObject) (name: string) : string = match o[name] with null -> null | v -> v.ToString()
let private rowsOf (o: JsonObject) (name: string) : JsonObject list = [ for r in o[name].AsArray() -> r.AsObject() ]

// ---------------------------------------------------------------------------
// SC-005: a workspace without a repo table
// ---------------------------------------------------------------------------

let private checkout () : string =
    let rec up (d: DirectoryInfo) = if Directory.Exists(at d.FullName "tests/Agentic.Tool.Tests/fixtures") then d.FullName else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

/// Text of a run with what differs per run (folder, workspace id, times, durations) replaced.
let private steady (ws: string) (text: string) : string =
    let card = cardOf ws "specify"
    let id = string card["workspace_id"]
    // on Windows: its line ends, and the folder as JSON writes it
    let t = text.Replace("\r\n", "\n").Replace(ws.Replace("\\", "\\\\"), "<ws>")
    let t = (t.Replace(ws, "<ws>")).Replace(id, "<id>")
    let t = Regex.Replace(t, @"\d{4}-\d\d-\d\dT[\d:.]+Z?", "<time>")
    // spec 020: another mark and chat id each time
    let t = Regex.Replace(t, @"\[reins:[2-9a-hjkmnp-z]{10}\]", "[reins:<mark>]")
    let t = Regex.Replace(t, @"\b[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\b", "<chat>")
    Regex.Replace(t, "\\b[0-9a-f]{40}\\b", "<commit>")

/// The run record; of the baseline only which fields it has, and not the count of protected files nor the chats of the
/// attempts (spec 020, UsageTests).
let private recordOf (ws: string) (key: string) : string =
    let o = (JsonNode.Parse(runFile ws key "run.json")).AsObject()
    o.Remove "protected_fingerprint" |> ignore
    Assert.True(o.Remove Attempts.field)
    match o["dispatch_baseline"] with
    | :? JsonObject as b -> o["dispatch_baseline"] <- texts [ for KeyValue(k, _) in b -> k ]
    | _ -> ()
    o.ToJsonString PipelineHome.jsonOptions

[<ShellFact>]
let ``SC-005 without a repo table cards, briefs, records and git calls are what they were before routing`` () =
    routed Ignores "" (fun ws ->
        let calls = at (Path.GetDirectoryName ws) "calls"
        let wrapper = at (Path.GetDirectoryName ws) "git"
        let real = (Tools.resolveExecutable "git").Value
        write wrapper $"#!/bin/sh\necho \"$*\" >> \"{calls}\"\nexec \"{real}\" \"$@\"\n"
        makeExecutable wrapper
        approveTasks ws
        let sdir = Runs.sessionDir ws session
        let keys = [ "specify"; "plan"; "cut"; "fan__impl__1" ]
        setSteps ws [ agentStep "specify" "requirements" []; agentStep "plan" "design" []; agentStep "cut" "planning" []; implStep 1 [ "src/a.txt"; "docs/" ] ]
        Repos.withGit (Some wrapper) (2, 50) (fun () ->
            issue ws keys
            write (Runs.handoffPath sdir "cut")
                """{"result":"done","summary":"plan","artifacts":[],"modules_loaded":[],"outputs":{"parallel_tasks":[{"id":"T001","title":"x","files":["src/a.txt","docs/"]}]}}"""
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "cut"; Verdict = None } DateTime.UtcNow with
            | Ok r -> accepted r
            | Error e -> failwith e.Message)
        let gitCalls = File.ReadAllLines calls |> Array.filter (fun l -> not (l.Contains " config --file ")) |> Array.length
        let board = match Runs.board sdir session DateTime.UtcNow with Ok(b, _) -> Runs.renderJson b + Runs.renderToon b | Error e -> failwith e
        let events = File.ReadAllLines(at sdir "events.jsonl") |> Array.map (fun l -> let e = (JsonNode.Parse l).AsObject() in string e["type"])
        let text =
            String.Join("\n",
                [ for k in keys do
                      yield $"== {k}/card.json"
                      yield runFile ws k "card.json"
                      yield $"== {k}/brief.md"
                      yield briefOf ws k
                      yield $"== {k}/run.json"
                      yield recordOf ws k
                  yield "== board"
                  yield board
                  yield "== events"
                  yield String.Join(" ", events)
                  // without the read of the git config, which is kept for the process
                  yield $"== git calls: {gitCalls}" ])
            |> steady ws
        // Written by the build before routing. A later change of the card, the brief or the record for every workspace changes it too.
        Assert.Equal((File.ReadAllText(at (checkout ()) "tests/Agentic.Tool.Tests/fixtures/routing-without-repos.txt")).Replace("\r\n", "\n").TrimEnd('\n'), text.TrimEnd('\n')))

/// Steps after the tasks gate whose cards declare no files.
let private addSteps (ws: string) (steps: (string * string) list) =
    let file = at ws ".specify/workflows/runs/r1/workflow.yml"
    let more = String.Join("", [ for (id, role) in steps -> $"  - id: {id}\n    type: agent\n    role: {role}\n" ])
    write file (workflow.Replace("  - id: ok-final\n", more + "  - id: ok-final\n"))
    changeLock ws (fun l -> { l with Hash = (RunGuard.fileHash file).Value })

[<Fact>]
let ``SC-005 without a repo table the brief of a card that declares no files is what it was`` () =
    routed Ignores "" (fun ws ->
        let m = (JsonNode.Parse(File.ReadAllText(Repos.manifestPath ws))).AsObject()
        m["gates"] <- JsonNode.Parse """{"dev":".agents/scripts/sdlc-gates/run-dev-gate.ps1","test":".agents/scripts/sdlc-gates/run-test-gate.ps1"}"""
        write (Repos.manifestPath ws) (m.ToJsonString())
        let role (r: string) = $"\"{r}\":{{\"agent\":\"developer\",\"layer\":\"core\",\"path\":\".agents/agents/developer.md\",\"tier\":\"simple\"}},"
        write (at ws ".agents/registry.json") (registry.Replace("\"roles\":{", "\"roles\":{" + role "test" + role "infra"))
        approveTasks ws
        let steps = [ "specify", "requirements"; "fix", "implement"; "test", "test"; "closeout", "infra" ]
        addSteps ws steps.Tail
        setSteps ws [ for (id, r) in steps -> agentStep id r [] ]
        issue ws (List.map fst steps)
        let text = String.Join("\n", [ for (id, _) in steps.Tail do yield $"== {id}/card.json"; yield runFile ws id "card.json"; yield $"== {id}/brief.md"; yield briefOf ws id ]) |> steady ws
        // written by the build before routing, as the text above
        Assert.Equal((File.ReadAllText(at (checkout ()) "tests/Agentic.Tool.Tests/fixtures/routing-without-repos-no-files.txt")).Replace("\r\n", "\n").TrimEnd('\n'), text.TrimEnd('\n')))

// ---------------------------------------------------------------------------
// FR-006: the repo of a card
// ---------------------------------------------------------------------------

/// Two repos next to each other below `apps/`, so a folder and a pattern can lie above both. `web` needs `shop-api`.
let private three =
    """[{"id":"shop-api","path":"shop-api","role":"Orders and payments API","packs":["dotnet-minimal"],"build":"dotnet build","test":"dotnet test"},
{"id":"web","path":"apps/web","role":"Web shop","packs":["node-typescript"],"depends_on":["shop-api"]},
{"id":"admin","path":"apps/admin","role":"Back office","depends_on":["web"]}]"""

let private withThree (kind: Root) (f: string -> unit) =
    routed kind table (fun ws ->
        makeRepo (at ws "apps/admin")
        write (Repos.manifestPath ws) (manifest three)
        f ws)

let private reposOf (ws: string) = (Repos.read ws).Repos

let private routeText (r: Routing.Route) =
    match r with
    | Routing.Workspace -> "-"
    | Routing.Repo r -> r.Id
    | Routing.Several rs -> String.Join("+", rs |> List.map (fun r -> r.Id))

[<Fact>]
let ``FR-006 the declared files name the repo, by file, folder and pattern`` () =
    withThree NoGit (fun ws ->
        for files, expected in
            [ [], "-"
              [ "docs/notes.md"; "specs/" ], "-"
              [ "shop-api/src/a.txt" ], "shop-api"
              [ "shop-api/src/a.txt"; "docs/notes.md" ], "shop-api"
              [ "shop-api" ], "shop-api"
              [ "SHOP-API/src/*.cs" ], "shop-api"
              [ "shop-api-old/a.cs" ], "-"
              [ "apps/readme.md" ], "-"
              [ "apps/*.md" ], "-"
              [ "docs**/a.md" ], "-"
              [ "shop-api/a.cs"; "apps/web/b.ts" ], "shop-api+web"
              // above repos: each one it reaches counts, or such an entry would pass by naming no repo
              [ "apps/" ], "web+admin"
              [ "apps" ], "web+admin"
              [ "apps/**" ], "web+admin"
              [ "apps/*/src/a.txt" ], "web+admin"
              [ "apps/w?b/src/a.txt" ], "web"
              [ "**/*.cs" ], "shop-api+web+admin"
              [ "*/src/**" ], "shop-api"
              [ "*/*/src/**" ], "shop-api+web+admin"
              [ "app**" ], "web+admin" ] do
            Assert.Equal((files, expected), (files, routeText (Routing.routeOf ws (reposOf ws) files)))
        if not (OperatingSystem.IsWindows()) then
            Directory.CreateSymbolicLink(at ws "api-link", at ws "shop-api") |> ignore
            Assert.Equal("shop-api", routeText (Routing.routeOf ws (reposOf ws) [ "api-link/src/a.txt" ])))

[<Fact>]
let ``FR-006 card, run record and board name the repo, and nobody can state another one`` () =
    withThree NoGit (fun ws ->
        approveTasks ws
        // the stub and the plan item both claim another repo
        let claim (step: string * string * (string * JsonNode) list) =
            let id, kind, fields = step
            for (k, v) in fields do if k = "item" then v["repo"] <- JsonValue.Create "admin"
            id, kind, ("repo", JsonValue.Create "admin" :> JsonNode) :: fields
        setSteps ws [ claim (implStep 1 [ "shop-api/src/a.txt" ]); claim (implStep 2 [ "docs/notes.md" ]); implStep 3 [ "apps/web/src/a.txt" ] ]
        issue ws [ "fan__impl__1"; "fan__impl__2"; "fan__impl__3" ]
        for key, expected in [ "fan__impl__1", Some "shop-api"; "fan__impl__2", None; "fan__impl__3", Some "web" ] do
            Assert.Equal(expected, Option.ofObj (field (cardOf ws key) "repo"))
            Assert.Equal(expected, Runs.repoOfRun (runOf ws key))
        match Runs.board (Runs.sessionDir ws session) session DateTime.UtcNow with
        | Error e -> failwith e
        | Ok(b, _) ->
            let board = (JsonNode.Parse(Runs.renderJson b)).AsObject()
            Assert.Equal<(string * bool) list>([ "shop-api", true; null, false; "web", true ], [ for r in rowsOf board "runs" -> field r "repo", r.ContainsKey "repo" ])
            Assert.DoesNotContain("repo", (Runs.renderToon b).Split('\n')[0])
        // a second step next prints the same card and writes nothing
        let before = runFile ws "fan__impl__1" "card.json"
        issue ws [ "fan__impl__1"; "fan__impl__2"; "fan__impl__3" ]
        Assert.Equal(before, runFile ws "fan__impl__1" "card.json"))

// ---------------------------------------------------------------------------
// FR-005: the repo table on the cards that plan the work
// ---------------------------------------------------------------------------

[<Fact>]
let ``FR-005 requirements, plan and tasks cards carry the table, an implement card does not`` () =
    withThree NoGit (fun ws ->
        approveTasks ws
        setSteps ws
            [ agentStep "specify" "requirements" []; agentStep "plan" "design" []; agentStep "cut" "planning" []; agentStep "analyze" "planning" []
              implStep 1 [ "shop-api/src/a.txt" ] ]
        issue ws [ "specify"; "plan"; "cut"; "analyze"; "fan__impl__1" ]
        for key in [ "specify"; "plan"; "cut"; "analyze" ] do
            let rows = rowsOf (cardOf ws key) "repos"
            Assert.Equal("""{"id":"web","path":"apps/web","role":"Web shop","depends_on":["shop-api"]}""", rows[1].ToJsonString())
            Assert.Equal(3, rows.Length)
            let brief = briefOf ws key
            Assert.Contains("  - shop-api in shop-api/: Orders and payments API\n", brief)
            Assert.Contains("  - web in apps/web/: Web shop (depends on shop-api)\n", brief)
            Assert.DoesNotContain("shortened", brief)
            Assert.True(brief.IndexOf("Handoff schema", StringComparison.Ordinal) > brief.IndexOf("  - web in", StringComparison.Ordinal))
            // FR-007: the agent that cuts the tasks knows the rule before it writes them
            Assert.Equal((key = "cut"), brief.Contains "One task, one repo")
            Assert.Null(field (cardOf ws key) "repo")
        Assert.Null(field (cardOf ws "fan__impl__1") "repos")
        Assert.DoesNotContain("Repos of this workspace", briefOf ws "fan__impl__1"))

[<Theory>]
[<InlineData("full")>]
[<InlineData("fast")>]
[<InlineData("short")>]
let ``FR-005 FR-008 the shipped lanes give the table to the steps that plan, and the order warning to the tasks gate`` (lane: string) =
    let workflow = match Lanes.loadYamlRoot (at (checkout ()) $"core/workflows/pipeline-{lane}/workflow.yml") with Ok wf -> wf | Error e -> failwith e
    let one: Repos.Repo = { Id = "shop-api"; Path = "shop-api"; Role = None; Packs = []; Build = None; Test = None; Format = None; DependsOn = []; TargetBranch = None }
    let carries (step: string) =
        let role = snd (Steps.resolveStep (Some workflow) step) |> Option.bind (fun s -> Lanes.tryScalar s "role")
        Routing.carriesTable [ one ] role.Value (Steps.stepConfig workflow step).RequiredOutputs
    for step in [ "specify"; "specify-after-prior-work"; "plan"; "tasks"; "analyze" ] do Assert.True(carries step, step)
    for step in [ "test"; "converge" ] do Assert.False(carries step, step)
    Assert.Equal(Some "tasks", Steps.tasksStepOfGate (Some workflow) "review-tasks")
    let gate = snd (Steps.resolveStep (Some workflow) "review-tasks")
    Assert.Equal(Some "abort", gate |> Option.bind (fun g -> Lanes.tryScalar g "on_reject"))
    for gate in [ "review-spec"; "review-plan"; "no-such-gate" ] do Assert.Equal(None, Steps.tasksStepOfGate (Some workflow) gate)

let private manyRepos (ws: string) (count: int) (role: string) : unit =
    let rows = [ for i in 1 .. count -> $"{{\"id\":\"service-{i}\",\"path\":\"services/service-{i}\",\"role\":\"{role}\"}}" ]
    for i in 1 .. count do makeRepo (at ws $"services/service-{i}")
    write (Repos.manifestPath ws) (manifest ("[" + String.Join(",", rows) + "]"))

[<Fact>]
let ``FR-005 long role texts are shortened and that is said, and no repo is left out`` () =
    routed NoGit table (fun ws ->
        manyRepos ws 12 (String.replicate 20 "Handles one part of the shop. ")
        setSteps ws [ agentStep "cut" "planning" [] ]
        issue ws [ "cut" ]
        let brief = briefOf ws "cut"
        for i in 1 .. 12 do Assert.Contains($"  - service-{i} in services/service-{i}/: Handles one part", brief)
        Assert.Contains("...\n", brief)
        Assert.Contains("The role texts are shortened to fit the brief budget; the full ones: reins repos list", brief)
        Assert.True(Budget.estTokens (Text.Encoding.UTF8.GetByteCount brief) <= Budget.defaultBriefTokens)
        // the card keeps the whole text
        let last = List.last (rowsOf (cardOf ws "cut") "repos")
        Assert.EndsWith("shop.", field last "role"))

[<Fact>]
let ``FR-005 a table too long for the brief refuses the card and says why, it is never cut`` () =
    let id (i: int) = $"service-with-a-name-that-is-long-{i:D2}"
    let repo i : Repos.Repo =
        { Id = id i; Path = $"services/{i}"; Role = Some "Handles one part"; Packs = []; Build = None; Test = None; Format = None; DependsOn = [ for j in 1 .. i - 1 -> id j ]; TargetBranch = None }
    let repos = [ for i in 1 .. 16 -> repo i ]
    let block = Routing.tableBlock repos true 100
    for r in repos do Assert.Contains($"  - {r.Id} in {r.Path}/", block)
    Assert.Contains("The role texts are left out to fit the brief budget", block)
    routed NoGit table (fun ws ->
        for r in repos do makeRepo (at ws r.Path)
        write (Repos.manifestPath ws) (manifest ("[" + String.Join(",", [ for r in repos -> $"{{\"id\":\"{r.Id}\",\"path\":\"{r.Path}\",\"depends_on\":{(texts r.DependsOn).ToJsonString()}}}" ]) + "]"))
        setSteps ws [ agentStep "cut" "planning" [] ]
        match nextOf ws None false with
        | Ok _ -> failwith "a brief over its budget went out"
        | Error e ->
            Assert.Contains("over the lane's brief_tokens 1500; no card issued", e)
            Assert.Contains("The table of the 16 listed repos alone takes about", e))

// ---------------------------------------------------------------------------
// FR-007, FR-008: the tasks of the plan
// ---------------------------------------------------------------------------

/// `step done` of the tasks step with these tasks; another card of the lane stays open, so the engine is not called.
let private cut (ws: string) (tasks: (string * string list) list) : Steps.DoneResult =
    let items = JsonArray()
    for (id, files) in tasks do
        let o = JsonObject()
        o["id"] <- JsonValue.Create id
        o["title"] <- JsonValue.Create "x"
        o["files"] <- texts files
        items.Add o
    write (Runs.handoffPath (Runs.sessionDir ws session) "cut")
        ("""{"result":"done","summary":"plan","artifacts":[],"modules_loaded":[],"outputs":{"parallel_tasks":""" + items.ToJsonString() + "}}")
    match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "cut"; Verdict = None } DateTime.UtcNow with
    | Ok r -> r
    | Error e -> failwith e.Message

let private atTasks (kind: Root) (f: string -> unit) =
    withThree kind (fun ws ->
        setSteps ws [ agentStep "cut" "planning" []; agentStep "analyze" "planning" [] ]
        issue ws [ "cut"; "analyze" ]
        f ws)

[<Fact>]
let ``FR-007 a task with files in two repos is refused, with both repos and what to do`` () =
    atTasks NoGit (fun ws ->
        let r = cut ws [ "T001", [ "shop-api/src/a.txt"; "docs/notes.md" ]; "T002", [ "shop-api/src/b.txt"; "apps/web/src/b.txt" ]; "T003", [ "apps/" ] ]
        Assert.Equal("rejected", r.State)
        let found = r.Reasons |> List.filter (fun x -> x.StartsWith "task_in_two_repos")
        Assert.Equal(2, found.Length)
        Assert.StartsWith("task_in_two_repos: task T002 names files in repo 'shop-api' (shop-api/src/b.txt) and repo 'web' (apps/web/src/b.txt); a task belongs to one repo: split it into one task per repo", found[0])
        Assert.StartsWith("task_in_two_repos: task T003 names files in repo 'web' (apps/) and repo 'admin' (apps/)", found[1])
        // the next attempt reads why, and the table is still there
        issue ws [ "cut"; "analyze" ]
        let brief = briefOf ws "cut"
        Assert.Contains("task T002 names files in repo 'shop-api'", brief)
        Assert.Contains("  - web in apps/web/", brief)
        accepted (cut ws [ "T001", [ "shop-api/src/a.txt"; "docs/notes.md" ]; "T002", [ "apps/web/src/b.txt" ]; "T003", [ "apps/admin/src/" ]; "T004", [ "docs/" ] ]))

/// The refusals alone would just fit the brief here; the room the table takes counts too.
[<Fact>]
let ``FR-007 a plan refused for many tasks goes out again, with the table and within the budget`` () =
    routed NoGit table (fun ws ->
        manyRepos ws 12 "Handles one part of the shop"
        setSteps ws [ agentStep "cut" "planning" []; agentStep "analyze" "planning" [] ]
        issue ws [ "cut"; "analyze" ]
        let files = [ for s in 1 .. 2 do for f in [ "a"; "b" ] -> $"services/service-{s}/src/" + String.replicate 80 f + ".txt" ]
        let r = cut ws [ for i in 1 .. 7 -> $"T{i:D3}", files ]
        Assert.Equal(7, r.Reasons |> List.filter (fun x -> x.StartsWith "task_in_two_repos") |> List.length)
        issue ws [ "cut"; "analyze" ]
        let brief = briefOf ws "cut"
        Assert.Contains("task_in_two_repos: task T001", brief)
        for i in 1 .. 12 do Assert.Contains($"  - service-{i} in services/service-{i}/", brief)
        Assert.True(Budget.estTokens (Text.Encoding.UTF8.GetByteCount brief) <= Budget.defaultBriefTokens))

[<Theory>]
[<InlineData("**/*.cs")>]
[<InlineData("apps/**")>]
[<InlineData("apps/*/src/")>]
[<InlineData("apps")>]
let ``FR-007 a pattern or folder above several repos does not pass by naming none`` (entry: string) =
    atTasks NoGit (fun ws -> has "task_in_two_repos: task T001 names files in repo " (cut ws [ "T001", [ entry ] ]).Reasons)

[<Fact>]
let ``FR-008 tasks before those of a repo they depend on give a warning at step done, an event and a line on the tasks gate`` () =
    atTasks NoGit (fun ws ->
        let r = cut ws [ "T001", [ "apps/admin/src/a.txt" ]; "T002", [ "docs/notes.md" ]; "T003", [ "shop-api/src/a.txt" ] ]
        accepted r
        // admin needs web, and web needs shop-api
        let text = "repo 'admin' depends on 'shop-api', but task(s) T001 of 'admin' stand before task(s) T003 of 'shop-api' in the list. The list is only the order in which cards are handed out: tasks of one batch can run at the same time"
        Assert.Contains("WARN order of tasks in 'cut': " + text, r.Next)
        let events = File.ReadAllLines(at (Runs.sessionDir ws session) "events.jsonl") |> Array.map (fun l -> (JsonNode.Parse l).AsObject())
        let e = events |> Array.filter (fun e -> field e "type" = "repo_order_warning") |> Array.exactlyOne
        Assert.Contains("\"key\":\"cut\",\"repo\":\"admin\",\"depends_on\":\"shop-api\",\"tasks\":[\"T001\"],\"before\":[\"T003\"]", e.ToJsonString())
        Assert.Contains("repo_order_warning", Report.sessionEventTypes)
        // the gate after the tasks shows it, the last gate does not
        let gate (id: string) =
            setSteps ws [ id, "gate", [] ]
            match Steps.nextWith false (nextOptions ws None) DateTime.UtcNow with
            | Ok r ->
                let card = List.exactlyOne r.Cards
                field (card["gate"].AsObject()) "message"
            | Error e -> failwith e.Message
        // reject does what the workflow says, and nothing redoes only the tasks step
        let reject (rule: string) =
            let file = at ws ".specify/workflows/runs/r1/workflow.yml"
            write file (workflow.Replace("    verdict_input: tasks_verdict\n", rule + "    verdict_input: tasks_verdict\n"))
            changeLock ws (fun l -> { l with Hash = (RunGuard.fileHash file).Value })
            let shown = gate "ok-tasks"
            Assert.StartsWith("Review tasks before implement.\n\n- WARNING order of tasks: " + text, shown)
            (shown.Split "\nApprove when the order is meant; ")[1]
        let abort = $"reject ends this run (on_reject: abort), and the work starts again from the first step of the lane: reins step next {session} --spec <task>; no command redoes only the tasks step."
        Assert.Equal(abort, reject "")
        Assert.Equal(abort, reject "    on_reject: abort\n")
        Assert.Equal("reject changes nothing: the gate asks again with the same tasks (on_reject: retry).", reject "    on_reject: retry\n")
        Assert.Equal("reject does not stop the run: it goes on with the steps after the gate (on_reject: skip).", reject "    on_reject: skip\n")
        match nextOf ws (Some "cut") false with
        | Ok _ -> failwith "a closed tasks step was started again"
        | Error e -> Assert.Contains("only a refused (rejected) or failed run can be retried", e)
        approveTasks ws
        Assert.Equal("Approve delivery.", gate "ok-final"))

[<Fact>]
let ``FR-008 a plan in the right order, or without depends_on between its repos, gives no warning`` () =
    withThree NoGit (fun ws ->
        let warn (tasks: (string * string list) list) = Routing.orderWarnings ws (reposOf ws) tasks |> List.map (fun w -> w.Repo, w.DependsOn, w.Early, w.Late)
        let t (n: int) (file: string) = $"T{n}", [ file ]
        Assert.Empty(warn [ t 1 "shop-api/a"; t 2 "apps/web/a"; t 3 "apps/admin/a" ])
        Assert.Empty(warn [ t 1 "docs/a"; t 2 "apps/web/a" ])
        Assert.Equal<(string * string * string list * string list) list>(
            [ "web", "shop-api", [ "T1"; "T3" ], [ "T2"; "T4" ] ],
            warn [ t 1 "apps/web/a"; t 2 "shop-api/a"; t 3 "apps/web/b"; t 4 "shop-api/b"; t 5 "apps/web/c" ])
        // a cycle has no right order (the table itself is reported for it)
        let cycle = reposOf ws |> List.map (fun r -> if r.Id = "shop-api" then { r with DependsOn = [ "web" ] } else r)
        Assert.Empty(Routing.orderWarnings ws cycle [ t 1 "apps/web/a"; t 2 "shop-api/a" ]))

// ---------------------------------------------------------------------------
// FR-009: the brief of a routed card, its packs and its agent
// ---------------------------------------------------------------------------

let private lineOf (brief: string) (start: string) : string = brief.Split('\n') |> Array.filter (fun l -> l.StartsWith start) |> Array.exactlyOne

[<Fact>]
let ``FR-009 the brief names folder, branch, packs, modules and commands, and other stacks are left out`` () =
    withThree NoGit (fun ws ->
        git (at ws "shop-api") [ "checkout"; "-q"; "-b"; "feature/total" ] |> ignore
        git (at ws "apps/web") [ "checkout"; "-q"; "--detach" ] |> ignore
        approveTasks ws
        setSteps ws [ implStep 1 [ "shop-api/src/a.txt" ]; implStep 2 [ "apps/web/src/a.txt" ]; implStep 3 [ "apps/admin/src/a.txt" ]; implStep 4 [ "docs/notes.md" ] ]
        issue ws [ for i in 1 .. 4 -> $"fan__impl__{i}" ]
        let skills (key: string) = 
            let card = cardOf ws key
            [ for s in card["skills"].AsArray() -> (s.ToString().Split '/')[4] ]
        let api = briefOf ws "fan__impl__1"
        Assert.StartsWith("- Repo: shop-api in shop-api/ (Orders and payments API), a git repository of its own, branch feature/total.", lineOf api "- Repo:")
        Assert.Equal("- Packs of the repo: dotnet-minimal. Their modules for you: dotnet-minimal-developer. Do not load the modules of other stacks: node-typescript-developer. Do not use the skills of other stacks: swift-package", lineOf api "- Packs of the repo:")
        // a command of the repo runs in the repo, one of the workspace in the workspace
        Assert.EndsWith("build: `dotnet build` in shop-api/; test: `dotnet test` in shop-api/; format: `make format` in the workspace folder (the repo sets none; this is the workspace's, and it may not cover this repo). Say in the summary of the handoff whether a command that may not cover this repo did", lineOf api "- Commands for this card")
        Assert.Equal<string list>([ "code-search"; "dotnet-format" ], skills "fan__impl__1")
        let web = briefOf ws "fan__impl__2"
        Assert.Contains("no branch (detached HEAD)", lineOf web "- Repo:")
        Assert.Contains("Do not load the modules of other stacks: dotnet-minimal-developer", web)
        Assert.Contains("build: `make build` in the workspace folder (the repo sets none; this is the workspace's, and it may not cover this repo)", web)
        Assert.Contains("Do not use the skills of other stacks: dotnet-format, swift-package", web)
        Assert.Equal<string list>([ "code-search" ], skills "fan__impl__2")
        // a repo that names no packs has those of the workspace, and nothing is left out
        let admin = briefOf ws "fan__impl__3"
        Assert.Equal("- Packs of the repo: dotnet-minimal, node-typescript. Their modules for you: dotnet-minimal-developer, node-typescript-developer", lineOf admin "- Packs of the repo:")
        Assert.Equal<string list>([ "code-search"; "dotnet-format"; "swift-package" ], skills "fan__impl__3")
        // a card of the workspace itself is not routed
        Assert.DoesNotContain("- Repo", briefOf ws "fan__impl__4"))

/// The manifest of `withThree` with the gate scripts `apply` names there.
let private setGates (ws: string) (dev: string) =
    let m = (JsonNode.Parse(File.ReadAllText(Repos.manifestPath ws))).AsObject()
    m["gates"] <- JsonNode.Parse("{\"dev\":\"" + dev + "\",\"test\":\".agents/scripts/sdlc-gates/run-test-gate.ps1\"}")
    write (Repos.manifestPath ws) (m.ToJsonString())

[<Fact>]
let ``the brief of a routed card names the gate scripts with its repo, but not a gate script of the user`` () =
    for dev, named in [ ".agents/scripts/sdlc-gates/run-dev-gate.ps1", true; "tools/my-gate.ps1", false ] do
        withThree NoGit (fun ws ->
            setGates ws dev
            approveTasks ws
            setSteps ws [ implStep 1 [ "shop-api/src/a.txt" ] ]
            issue ws [ "fan__impl__1" ]
            let brief = briefOf ws "fan__impl__1"
            Assert.Contains("- Commands for this card", brief)
            Assert.Equal(named, brief.Contains "- Gates of this card")
            Assert.Equal(named, brief.Contains "- Gates of this card, run in the workspace folder: `pwsh .agents/scripts/sdlc-gates/run-dev-gate.ps1 -Repo shop-api` (its build and a secret scan of the repo) and `pwsh .agents/scripts/sdlc-gates/run-test-gate.ps1 -Repo shop-api` (its tests)"))

[<Fact>]
let ``a card that declares no files gets every repo with its commands to choose from, and no repo field`` () =
    withThree NoGit (fun ws ->
        setGates ws ".agents/scripts/sdlc-gates/run-dev-gate.ps1"
        approveTasks ws
        let registryFile = at ws ".agents/registry.json"
        let extra = [ for role in [ "test"; "infra"; "review" ] -> $"\"{role}\":{{\"agent\":\"developer\",\"layer\":\"core\",\"path\":\".agents/agents/developer.md\",\"tier\":\"simple\"}}" ]
        write registryFile (File.ReadAllText(registryFile).Replace("\"roles\":{", "\"roles\":{" + String.Join(",", extra) + ","))
        let none (id: string) (role: string) = agentStep id role []
        addSteps ws [ "fix", "implement"; "test", "test"; "closeout", "infra"; "look", "review" ]
        setSteps ws [ none "fix" "implement"; none "test" "test"; none "closeout" "infra"; none "look" "review"; implStep 1 [ "docs/notes.md" ]; implStep 2 [ "shop-api/src/a.txt" ] ]
        issue ws [ "fix"; "test"; "closeout"; "look"; "fan__impl__1"; "fan__impl__2" ]
        for key in [ "fix"; "test"; "closeout" ] do
            let brief = briefOf ws key
            Assert.Contains("Find that out first, work in the folder of that repo with its commands, and prefer one repo", brief)
            Assert.Contains("\n  - shop-api in shop-api/: build `dotnet build`, test `dotnet test`\n  - web in apps/web/: no commands of its own\n  - admin in apps/admin/: no commands of its own\n", brief)
            Assert.Contains("`pwsh .agents/scripts/sdlc-gates/run-test-gate.ps1 -Repo <id>` (tests)", brief)
            Assert.False((cardOf ws key).ContainsKey "repo")
            Assert.Equal(None, Runs.repoOfRun (runOf ws key))
        // a review changes nothing; declared files say where the work is, in the workspace itself too
        for key in [ "look"; "fan__impl__1"; "fan__impl__2" ] do Assert.DoesNotContain("declares no files, so nothing says", briefOf ws key))

[<Fact>]
let ``the commands go before any repo when the choice does not fit the brief`` () =
    let repo (i: int) : Repos.Repo =
        { Id = $"service-{i}"; Path = $"services/{i}"; Role = None; Packs = []; Build = Some "make"; Test = Some("make test " + String.replicate 60 "--flag "); Format = None; DependsOn = []; TargetBranch = None }
    let repos = [ for i in 1 .. 12 -> repo i ]
    let said = "Commands are left out to fit the brief budget; all of them: reins repos list --json"
    let full, long, bare = Routing.choiceBlock repos None 5000, Routing.choiceBlock repos None 400, Routing.choiceBlock repos None 0
    Assert.DoesNotContain(said, full)
    Assert.Contains("  - service-12 in services/12/: build `make`, test (own command)\n", long)
    Assert.Contains("  - service-12 in services/12/: build (own command), test (own command)\n", bare)
    for block in [ long; bare ] do
        Assert.Contains(said, block)
        for r in repos do Assert.Contains($"  - {r.Id} in {r.Path}/: ", block)
    routed NoGit table (fun ws ->
        for r in repos do makeRepo (at ws r.Path)
        write (Repos.manifestPath ws) (manifest ("[" + String.Join(",", [ for r in repos -> $"{{\"id\":\"{r.Id}\",\"path\":\"{r.Path}\",\"build\":\"make\",\"test\":\"{r.Test.Value}\"}}" ]) + "]"))
        approveTasks ws
        addSteps ws [ "fix", "implement" ]
        setSteps ws [ agentStep "fix" "implement" [] ]
        issue ws [ "fix" ]
        let brief = briefOf ws "fix"
        Assert.Contains(said, brief)
        for r in repos do Assert.Contains($"  - {r.Id} in {r.Path}/: ", brief)
        Assert.True(Budget.estTokens (Text.Encoding.UTF8.GetByteCount brief) <= Budget.defaultBriefTokens))

[<Fact>]
let ``FR-009 a handoff that loaded a module of another stack is refused`` () =
    withThree NoGit (fun ws ->
        approveTasks ws
        setSteps ws [ implStep 1 [ "shop-api/src/a.txt" ]; implStep 2 [ "docs/notes.md" ] ]
        issue ws [ "fan__impl__1"; "fan__impl__2" ]
        let finish (modules: string) =
            write (Runs.handoffPath (Runs.sessionDir ws session) "fan__impl__1")
                ("""{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[MODS],"outputs":{}}""".Replace("MODS", modules))
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "fan__impl__1"; Verdict = None } DateTime.UtcNow with
            | Ok r -> r.Reasons
            | Error e -> failwith e.Message
        has "module_of_other_stack: node-typescript-developer (pack node-typescript), and this card works in repo 'shop-api' with the pack(s) dotnet-minimal" (finish "\"implement-steps\",\"node-typescript-developer\"")
        issue ws [ "fan__impl__1"; "fan__impl__2" ]
        Assert.Equal<string list>([], finish "\"implement-steps\",\"dotnet-minimal-developer\""))

/// The scripts and the pack list `reins update` installs, in the workspace of the test.
let private installScripts (ws: string) =
    write (at ws ".agents/packs/registry.json") (File.ReadAllText(at (checkout ()) "core/packs/registry.json"))
    for pack, skill in [ "dotnet-minimal", "dotnet-unit-tests"; "ios-native", "swift-lint"; "ios-native", "xcode-build" ] do
        write (at ws $".agents/skills/{skill}/scripts/{skill}.ps1") (File.ReadAllText(at (checkout ()) $"packs/{pack}/skills/{skill}/scripts/{skill}.ps1"))

[<Fact>]
let ``FR-009 a script of a pack in the workspace's command gets the folder of the repo, any other command is marked`` () =
    withThree NoGit (fun ws ->
        installScripts ws
        makeRepo (at ws "my app")
        let tests = "pwsh .agents/skills/dotnet-unit-tests/scripts/dotnet-unit-tests.ps1"
        let build = "pwsh .agents/skills/swift-lint/scripts/swift-lint.ps1 -Mode check && pwsh .agents/skills/xcode-build/scripts/xcode-build.ps1 -Platform iOS"
        let m = (JsonNode.Parse(manifest """[{"id":"api","path":"shop-api"},{"id":"app","path":"my app","packs":["ios-native"]},{"id":"web","path":"apps/web","packs":["node-typescript"],"test":"npm test"}]""")).AsObject()
        m["test"] <- (let o = JsonObject() in o["command"] <- JsonValue.Create tests; o)
        m["build"] <- (let o = JsonObject() in o["command"] <- JsonValue.Create build; o)
        m["format"] <- null
        write (Repos.manifestPath ws) (m.ToJsonString())
        approveTasks ws
        setSteps ws [ implStep 1 [ "shop-api/a.cs" ]; implStep 2 [ "my app/a.swift" ]; implStep 3 [ "apps/web/a.ts" ] ]
        issue ws [ "fan__impl__1"; "fan__impl__2"; "fan__impl__3" ]
        let commands (n: int) = (lineOf (briefOf ws $"fan__impl__{n}") "- Commands for this card").Split("a module names: ")[1]
        let mine (folder: string) = $"pwsh .agents/skills/swift-lint/scripts/swift-lint.ps1 -Folder {folder} -Mode check && pwsh .agents/skills/xcode-build/scripts/xcode-build.ps1 -Folder {folder} -Platform iOS"
        let here = "in the workspace folder (the repo sets none; this is the workspace's, for this repo)"
        let unsure = "in the workspace folder (the repo sets none; this is the workspace's, and it may not cover this repo)"
        let say = ". Say in the summary of the handoff whether a command that may not cover this repo did"
        let mineApi, mineApp = mine "shop-api", mine "'my app'"
        Assert.Equal($"build: `{mineApi}` {here}; test: `{tests} -Folder shop-api` {here}; format: none set", commands 1)
        // the tests are of another stack than the repo's
        Assert.Equal($"build: `{mineApp}` {here}; test: `{tests}` {unsure}; format: none set{say}", commands 2)
        Assert.Equal($"build: `{build}` {unsure}; test: `npm test` in apps/web/; format: none set{say}", commands 3)
        // the build and test scripts every agent reaches are named too, before the skills of its own folder
        let others (n: int) = (lineOf (briefOf ws $"fan__impl__{n}") "- Packs of the repo:").Split "Do not use the skills of other stacks: "
        Assert.Single(others 1) |> ignore
        Assert.StartsWith("dotnet-unit-tests, ", (others 2)[1])
        Assert.DoesNotContain("swift-lint", (others 2)[1])
        Assert.StartsWith("dotnet-unit-tests, swift-lint, ", (others 3)[1])
        // one part that takes no folder, or one that has a folder already: not known to cover the repo
        let takes (s: string) = s = "a.ps1"
        Assert.Equal(Some "pwsh a.ps1 -Folder x -Y; pwsh 'a.ps1' -Folder x", Routing.forFolder takes "x" "pwsh a.ps1 -Y; pwsh 'a.ps1'")
        for command in [ "pwsh a.ps1 && make"; "pwsh a.ps1 -Folder ."; "pwsh b.ps1"; "a.ps1x"; "" ] do Assert.Equal(None, Routing.forFolder takes "x" command))

[<Fact>]
let ``every script a pack runs takes the folder of a repo, by one rule`` () =
    let scripts = Directory.GetFiles(at (checkout ()) "packs", "*.ps1", SearchOption.AllDirectories)
    let runs = scripts |> Array.filter (fun f -> (f.Replace('\\', '/')).Contains "/scripts/")
    Assert.True(runs.Length >= 8)
    for f in runs do
        // what the brief and the gate look for, and the parameter the brief gives
        Assert.True(Routing.takesFolder (checkout ()) Routing.Workspace f, f)
        Assert.Contains("[string]$Folder = ''", File.ReadAllText f)
    let rule (f: string) =
        let t = (File.ReadAllText f).Replace("\r\n", "\n")
        match t.IndexOf "# The repo to work in (spec 021" with
        | -1 -> None
        | i -> Some(t.Substring(i, t.IndexOf("\n}\n", i) - i))
    Assert.Single(scripts |> Array.choose rule |> Array.distinct) |> ignore

[<Fact>]
let ``FR-009 a repo without its own test command is a warning of verify, repos list and repos add, and nothing more`` () =
    routed NoGit """[{"id":"shop-api","path":"shop-api","test":"dotnet test"}]""" (fun ws ->
        let run (args: string list) =
            use out = new StringWriter()
            use err = new StringWriter()
            Assert.Equal(0, Repos.runCli ws out err args)
            out.ToString(), err.ToString()
        let warned () = Verify.repoFindings ws |> List.filter (fun f -> f.Message.Contains "test command")
        Assert.Empty(warned ())
        let text = "repo 'web' has no test command of its own, so its cards and the test gate use test.command of the workspace, which may not cover it; set \"test\" of this repo in workspace.repos"
        Assert.Contains("WARN " + text, snd (run [ "add"; "apps/web"; "--id"; "web" ]))
        let f = List.exactlyOne (warned ())
        Assert.Equal((Verify.Warn, true), (f.Severity, f.Message.StartsWith text))
        Assert.Contains("WARN " + text, snd (run [ "list" ]))
        Assert.Contains("has no test command", fst (run [ "list"; "--json" ]))
        // step next does not say it at every call
        Assert.Empty(RepoChecks.tableWarnings ws)
        // the fix it names works
        write (Repos.manifestPath ws) ((File.ReadAllText(Repos.manifestPath ws)).Replace("\"id\": \"web\",", "\"id\": \"web\", \"test\": \"npm test\","))
        Assert.Empty(warned ()))

[<Fact>]
let ``the handoff schema says where paths count from, and a long role is shortened`` () =
    withThree NoGit (fun ws ->
        write (Repos.manifestPath ws) ((manifest three).Replace("Orders and payments API", String.replicate 9 "Orders and payments "))
        approveTasks ws
        setSteps ws [ implStep 1 [ "shop-api/src/a.txt" ]; implStep 2 [ "docs/notes.md" ]; agentStep "analyze" "planning" [] ]
        issue ws [ "fan__impl__1"; "fan__impl__2"; "analyze" ]
        for key in [ "fan__impl__1"; "fan__impl__2"; "analyze" ] do
            let schema = lineOf (briefOf ws key) "Handoff schema"
            Assert.Contains("\"artifacts\": [\"path from the workspace folder\"]", schema)
            Assert.DoesNotContain("repo-relative", briefOf ws key)
        Assert.StartsWith("- Repo: shop-api in shop-api/ (" + (String.replicate 4 "Orders and payments ").TrimEnd() + "...), a git repository", lineOf (briefOf ws "fan__impl__1") "- Repo:"))

let private doneOf (ws: string) (key: string) (handoff: string) : Steps.DoneResult =
    write (Runs.handoffPath (Runs.sessionDir ws session) key) handoff
    match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = key; Verdict = None } DateTime.UtcNow with
    | Ok r -> r
    | Error e -> failwith e.Message

let private didIt (n: int) (modules: string list) =
    let loaded = (texts modules).ToJsonString()
    "{\"task_id\":\"T00" + string n + "\",\"result\":\"done\",\"summary\":\"did it\",\"artifacts\":[],\"modules_loaded\":" + loaded + ",\"outputs\":{}}"

[<Fact>]
let ``FR-009 a module the step requires is never one of another stack`` () =
    withThree NoGit (fun ws ->
        let file = at ws ".specify/workflows/runs/r1/workflow.yml"
        write file (workflow.Replace("      role: implement\n", "      role: implement\n      modules: [node-typescript-developer]\n"))
        changeLock ws (fun l -> { l with Hash = (RunGuard.fileHash file).Value })
        approveTasks ws
        setSteps ws [ implStep 1 [ "shop-api/src/a.txt" ]; implStep 2 [ "docs/notes.md" ] ]
        issue ws [ "fan__impl__1"; "fan__impl__2" ]
        let brief = briefOf ws "fan__impl__1"
        Assert.Contains("- Required modules: node-typescript-developer", brief)
        Assert.DoesNotContain("Do not load the modules", brief)
        accepted (doneOf ws "fan__impl__1" (didIt 1 [ "node-typescript-developer" ])))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a file declared through a link into a repo is the card's, by where the link led at dispatch`` () =
    if not (OperatingSystem.IsWindows()) then
        withThree NoGit (fun ws ->
            let link (name: string) (target: string) =
                if File.Exists(at ws name) || Directory.Exists(at ws name) then File.Delete(at ws name)
                Directory.CreateSymbolicLink(at ws name, target) |> ignore
            link "api-link" (at ws "shop-api")
            // the plan with such a path is accepted, and so is the work
            setSteps ws [ agentStep "cut" "planning" []; agentStep "analyze" "planning" [] ]
            issue ws [ "cut"; "analyze" ]
            accepted (cut ws [ "T001", [ "api-link/new/x.txt" ] ])
            approveTasks ws
            setSteps ws [ implStep 1 [ "api-link/new/"; "docs/" ]; implStep 2 [ "apps/web/src/a.txt" ] ]
            issue ws [ "fan__impl__1"; "fan__impl__2" ]
            Assert.Equal("shop-api", field (cardOf ws "fan__impl__1") "repo")
            write (at ws "shop-api/new/x.txt") "1\n"
            // a sibling's file is still its own
            write (at ws "apps/web/src/a.txt") "changed\n"
            // a link moved by the step opens nothing: what lies behind it now is not the card's
            link "api-link" (at ws "apps/admin")
            write (at ws "apps/admin/new/y.txt") "1\n"
            let moved = doneOf ws "fan__impl__1" (didIt 1 [])
            Assert.Equal("rejected", moved.State)
            has "file_outside_declared_set: apps/admin/new/y.txt" moved.Reasons
            Assert.DoesNotContain(moved.Reasons, fun r -> r.Contains "shop-api/new/x.txt")
            link "api-link" (at ws "shop-api")
            Directory.Delete(at ws "apps/admin/new", true)
            write (at ws "shop-api/other.txt") "1\n"
            issue ws [ "fan__impl__1"; "fan__impl__2" ]
            has "file_outside_declared_set: shop-api/other.txt" (doneOf ws "fan__impl__1" (didIt 1 [])).Reasons
            File.Delete(at ws "shop-api/other.txt")
            issue ws [ "fan__impl__1"; "fan__impl__2" ]
            accepted (doneOf ws "fan__impl__1" (didIt 1 [])))

[<TestHelpers.NotOnWindowsTheory(TestHelpers.unixOnly)>]
[<InlineData("..", "outside the project")>]
[<InlineData(".agents", "protected")>]
[<InlineData("shop-api/.git", "protected")>]
let ``a link out of the workspace or into a protected area opens nothing to a card`` (target: string, why: string) =
    if not (OperatingSystem.IsWindows()) then
        withThree NoGit (fun ws ->
            Directory.CreateSymbolicLink(at ws "link", Path.GetFullPath(at ws target)) |> ignore
            approveTasks ws
            setSteps ws [ implStep 1 [ "link/x.txt" ] ]
            match nextOf ws None false with
            | Ok _ -> failwith "the card went out"
            | Error e ->
                Assert.Contains("card_refused: 'fan__impl__1' declares a file that is refused", e)
                Assert.Contains(why, e)
                Assert.False(File.Exists(at (Runs.sessionDir ws session) "runs/fan__impl__1/run.json")))

[<Fact>]
let ``FR-009 step next gives a routed card the agent of its stack, and the run names it after a refusal and a retry too`` () =
    withThree NoGit (fun ws ->
        let agent (name: string) (more: string) = "{\"name\":\"" + name + "\"," + more + ",\"roles\":[\"implement\"],\"enabled\":true,\"path\":\".agents/agents/" + name + ".md\"}"
        let core, net = agent "developer" "\"layer\":\"core\"", agent "net-dev" "\"layer\":\"pack\",\"pack\":\"dotnet-minimal\""
        let withPack = registry.Replace("{\"agent\":\"developer\",\"layer\":\"core\",", "{\"agent\":\"net-dev\",\"layer\":\"pack\",\"pack\":\"dotnet-minimal\",")
        let withPath = withPack.Replace(".agents/agents/developer.md", ".agents/agents/net-dev.md")
        write (at ws ".agents/registry.json") (withPath.Replace("\"lanes\":", "\"agents\":[" + core + "," + net + "],\"lanes\":"))
        write (at ws ".agents/agents/net-dev.md") "net\n"
        approveTasks ws
        setSteps ws [ implStep 1 [ "apps/web/src/a.txt" ]; implStep 2 [ "shop-api/src/a.txt" ]; implStep 3 [ "docs/notes.md" ] ]
        let keys = [ for i in 1 .. 3 -> $"fan__impl__{i}" ]
        issue ws keys
        let who (key: string) =
            let card, run = cardOf ws key, runOf ws key
            Assert.Equal((run.Agent, run.AgentLayer), (field card "agent", field card "agent_layer"))
            Assert.Equal($".agents/agents/{run.Agent}.md", field card "agent_path")
            let resolved =
                File.ReadAllLines(at (Runs.sessionDir ws session) "events.jsonl")
                |> Array.map (fun l -> (JsonNode.Parse l).AsObject())
                |> Array.filter (fun e -> field e "type" = "role_resolved" && field e "key" = key || (field e "type" = "role_resolved" && e.ToJsonString().Contains $"\"{key}\""))
                |> Array.last
            Assert.Contains($"\"agent\":\"{run.Agent}\"", resolved.ToJsonString())
            run.Agent
        Assert.Equal<string list>([ "developer"; "net-dev"; "net-dev" ], List.map who keys)
        // the table changes while the card is refused: the new card has another agent, and so has its run
        let packs (name: string) = write (Repos.manifestPath ws) ((manifest three).Replace("\"packs\":[\"node-typescript\"],\"depends_on\"", "\"packs\":[\"" + name + "\"],\"depends_on\""))
        let again (retry: string option) =
            match Steps.nextWith false { nextOptions ws retry with AcceptProtected = true } DateTime.UtcNow with
            | Ok _ -> ()
            | Error e -> failwith e.Message
        doneOf ws "fan__impl__1" "nope" |> ignore
        packs "dotnet-minimal"
        again (Some "fan__impl__1")
        Assert.Equal("net-dev", who "fan__impl__1")
        doneOf ws "fan__impl__1" "nope" |> ignore
        packs "node-typescript"
        issue ws keys
        Assert.Equal("developer", who "fan__impl__1")
        let dispatched = File.ReadAllLines(at (Runs.sessionDir ws session) "events.jsonl") |> Array.filter (fun l -> l.Contains "\"run_dispatched\"" && l.Contains "fan__impl__1") |> Array.last
        Assert.Contains("\"agent\":\"developer\"", dispatched)
        // a failed run that the human starts again (as `--retry` leaves it before the engine is resumed)
        let sdir = Runs.sessionDir ws session
        Runs.writeRun sdir { runOf ws "fan__impl__1" with State = RunState.Failed }
        let started = match Runs.retryRun sdir DateTime.UtcNow "fan__impl__1" with Ok r -> r | Error e -> failwith e
        started.Extra[Steps.claimAgain] <- JsonValue.Create true
        Runs.writeRun sdir started
        packs "dotnet-minimal"
        issue ws keys
        Assert.Equal("net-dev", who "fan__impl__1"))

[<Fact>]
let ``FR-009 the agent of another stack is replaced, a project agent and the core agent stay`` () =
    let agent (name: string) (layer: string) (enabled: bool) =
        let pack = if layer = "core" || layer = "project" then "" else $",\"pack\":\"{layer}\""
        let layer = if pack = "" then layer else "pack"
        let on = if enabled then "true" else "false"
        $"""{{"name":"{name}","layer":"{layer}"{pack},"roles":["implement"],"enabled":{on},"path":".agents/agents/{name}.md"}}"""
    let core, net, node = agent "developer" "core" true, agent "net-dev" "dotnet-minimal" true, agent "node-dev" "node-typescript" true
    let pick (winner: string) (all: string list) (packs: string list) =
        let registry = (JsonNode.Parse("{\"roles\":{\"implement\":" + winner.Replace("\"name\"", "\"agent\"") + "},\"agents\":[" + String.Join(",", all) + "]}")).AsObject()
        let repo: Repos.Repo = { Id = "web"; Path = "web"; Role = None; Packs = packs; Build = None; Test = None; Format = None; DependsOn = []; TargetBranch = None }
        match Routing.agentFor registry "implement" (Routing.Repo repo) with
        | Ok(Some a) -> a.Name
        | Ok None -> "winner"
        | Error e -> "error: " + e
    Assert.Equal("winner", pick core [ core ] [ "dotnet-minimal" ])
    Assert.Equal("winner", pick net [ core; net ] [ "dotnet-minimal" ])
    Assert.Equal("winner", pick net [ core; net ] [])
    Assert.Equal("developer", pick net [ core; net ] [ "node-typescript" ])
    Assert.Equal("node-dev", pick net [ core; net; node ] [ "node-typescript" ])
    Assert.Equal("node-dev", pick core [ core; net; node ] [ "node-typescript" ])
    Assert.Equal("developer", pick net [ core; net; agent "node-dev" "node-typescript" false ] [ "node-typescript" ])
    Assert.Equal("winner", pick (agent "mine" "project" true) [ core; net ] [ "node-typescript" ])
    Assert.StartsWith("error: the agent of role 'implement' comes from pack 'dotnet-minimal'", pick net [ net ] [ "node-typescript" ])

[<Fact>]
let ``FR-009 a pack that is not installed is named with its fix, by verify, repos and the brief, and stops nothing`` () =
    routed NoGit table (fun ws ->
        write (Repos.manifestPath ws) (manifest """[{"id":"shop-api","path":"shop-api","packs":["ios-native"]},{"id":"web","path":"apps/web","packs":["node-typescript"]}]""")
        let fix = "pack 'ios-native' is not installed in the workspace, so a card of this repo gets none of its skills and modules; add \"ios-native\" to packs_extra in pipeline.manifest.json, then run: reins update"
        Assert.Contains(fix, List.exactlyOne (RepoChecks.tableWarnings ws))
        let failed = Verify.repoFindings ws |> List.filter (fun f -> f.Severity = Verify.Fail)
        Assert.Contains(fix, (List.exactlyOne failed).Message)
        use out = new StringWriter()
        use err = new StringWriter()
        Assert.Equal(0, Repos.runCli ws out err [ "list" ])
        Assert.Contains("WARN repo 'shop-api': " + fix, err.ToString())
        approveTasks ws
        setSteps ws [ implStep 1 [ "shop-api/src/a.txt" ] ]
        issue ws [ "fan__impl__1" ]
        Assert.Contains("Not installed in the workspace, so without skills and modules: ios-native", briefOf ws "fan__impl__1"))

[<Fact>]
let ``FR-009 a pack name counts as installed only after an update and only when the catalog has it`` () =
    routed NoGit table (fun ws ->
        let warned (packs: string) (extra: string) =
            write (Repos.manifestPath ws) ("{\"packs\":" + packs + ",\"packs_extra\":" + extra + ",\"workspace\":{\"repos\":[{\"id\":\"shop-api\",\"path\":\"shop-api\",\"packs\":[\"ios-native\"]}]}}")
            Repos.packProblems ws (Repos.load ws).Repos |> List.map (fun p -> p.Message)
        Assert.Empty(warned "[\"ios-native\"]" "[]")
        Assert.EndsWith("it is in packs_extra already, so run: reins update", List.exactlyOne (warned "[]" "[\"ios-native\"]"))
        // `update` takes any name: a wrong one is in `packs` afterwards, and nothing was placed for it
        write (at ws ".agents/packs/registry.json") """{"packs":{"node-typescript":{}}}"""
        Assert.Contains("the catalog has no pack of that name", List.exactlyOne (warned "[\"ios-native\"]" "[\"ios-native\"]"))
        write (at ws ".agents/packs/registry.json") """{"packs":{"ios-native":{}}}"""
        Assert.Empty(warned "[\"ios-native\"]" "[]"))

// ---------------------------------------------------------------------------
// SC-001 and SC-003 up to the implement cards
// ---------------------------------------------------------------------------

[<Fact>]
let ``SC-001 SC-003 SC-004 a plan of two tasks goes through both repos to one review package, and they hold no reins file afterwards`` () =
    routed NoGit """[{"id":"shop-api","path":"shop-api"},{"id":"web","path":"apps/web","depends_on":["shop-api"]}]""" (fun ws ->
        let filesOf (repo: string) =
            Directory.GetFileSystemEntries(at ws repo, "*", SearchOption.AllDirectories)
            |> Array.map (fun f -> Path.GetRelativePath(at ws repo, f).Replace('\\', '/'))
            |> Array.filter (fun f -> not (f.StartsWith ".git/"))
            |> Array.sort
            |> Array.toList
        let before = filesOf "shop-api", filesOf "apps/web"
        // the tasks step (the engine would then ask the gate and make the cards; here the test writes its files)
        setSteps ws [ agentStep "cut" "planning" []; agentStep "analyze" "planning" [] ]
        issue ws [ "cut"; "analyze" ]
        let plan = [ "T001", [ "shop-api/src/total.txt" ]; "T002", [ "apps/web/src/total.txt" ] ]
        let r = cut ws plan
        accepted r
        Assert.DoesNotContain("WARN order", r.Next)
        approveTasks ws
        setSteps ws [ yield! [ for (i, (_, files)) in List.indexed plan -> implStep (i + 1) files ]; yield implStep 9 [ "docs/notes.md" ] ]
        issue ws [ "fan__impl__1"; "fan__impl__2"; "fan__impl__9" ]
        Assert.Equal<string list>([ "shop-api"; "web" ], [ for n in 1 .. 2 -> field (cardOf ws $"fan__impl__{n}") "repo" ])
        Assert.Equal(before, (filesOf "shop-api", filesOf "apps/web"))
        let finish (n: int) =
            write (Runs.handoffPath (Runs.sessionDir ws session) $"fan__impl__{n}")
                ("""{"task_id":"T00N","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"repo":"admin","outputs":{"repo":"admin"}}""".Replace("N", string n))
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = $"fan__impl__{n}"; Verdict = None } DateTime.UtcNow with
            | Ok r -> r
            | Error e -> failwith e.Message
        write (at ws "shop-api/src/total.txt") "1\n"
        // card 1 also reaches into the other repo
        write (at ws "apps/web/src/a.txt") "changed\n"
        let bad = finish 1
        Assert.Equal("rejected", bad.State)
        has "file_outside_declared_set: apps/web/src/a.txt" bad.Reasons
        has "it is in repo 'web', and this card works in repo 'shop-api'" bad.Reasons
        write (at ws "apps/web/src/a.txt") "one\n"
        issue ws [ "fan__impl__1"; "fan__impl__2"; "fan__impl__9" ]
        accepted (finish 1)
        write (at ws "apps/web/src/total.txt") "1\n"
        accepted (finish 2)
        // the handoffs claimed a repo; the record keeps the one of the files
        Assert.Equal<string option list>([ Some "shop-api"; Some "web" ], [ for n in 1 .. 2 -> Runs.repoOfRun (runOf ws $"fan__impl__{n}") ])
        Assert.Equal((fst before @ [ "src/total.txt" ], snd before @ [ "src/total.txt" ]), (filesOf "shop-api", filesOf "apps/web"))
        for repo in [ "shop-api"; "apps/web" ] do Assert.Equal("?? src/total.txt", git (at ws repo) [ "status"; "--porcelain"; "-uall" ])
        // the review: one package with both diffs, and a finding in each repo
        let o: ReviewPackage.Options = { Base = None; Head = None; Task = None; Feature = None; TestFiles = []; MinorCap = None }
        let built = match ReviewPackage.build ws session DateTime.UtcNow o with Ok b -> b | Error e -> failwith e
        let diff = File.ReadAllText built.DiffFile
        for repo in [ "shop-api"; "apps/web" ] do Assert.Contains($"+++ b/{repo}/src/total.txt\n@@ -0,0 +1 @@\n+1\n", diff)
        Assert.Equal<(string * int) list>([ "shop-api", 1; "web", 1; "", 0 ], [ for r in built.Round.Repos -> r.Id, r.Files ])
        for repo in [ "shop-api"; "apps/web" ] do
            let finding: ReviewStore.FindingInput = { Location = $"{repo}/src/total.txt:1"; Severity = "major"; Claim = "wrong"; Evidence = "read"; Suggest = "2" }
            match ReviewStore.addFinding ws session built.Round.Round DateTime.UtcNow finding with
            | Ok f -> Assert.Equal($"{repo}/src/total.txt", f.File)
            | Error e -> failwith (String.Join("; ", e))
        Assert.Equal((fst before @ [ "src/total.txt" ], snd before @ [ "src/total.txt" ]), (filesOf "shop-api", filesOf "apps/web"))
        for repo in [ "shop-api"; "apps/web" ] do Assert.Equal("?? src/total.txt", git (at ws repo) [ "status"; "--porcelain"; "-uall" ]))
