module Agentic.Tool.Tests.LaneOnlyTests

// Spec 025: no agent work outside a lane. Real temporary repositories; the per-user state and the chats of the hosts lie in the same
// temporary folder. The messages of chats are made up (ChatRows.fs).

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.StepSessionsTests

let private on = ""","orchestration":{"lane_only":true}"""

let private manifest (rest: string) = $"""{{"project":{{"name":"shop"}},"workspace":{{"repos":[{{"id":"api","path":"api"}},{{"id":"lib","path":"lib"}}]}}{rest}}}"""

let private ignoring (dir: string) (lines: string) =
    write (at dir ".gitignore") lines
    commitAll dir "ignore"

/// A workspace that never had a session: a repository with the listed repo `api` in it and `lib`, a link to one outside. `rest`: more
/// of the manifest.
let private workspace (rest: string) (f: string -> unit) =
    HubDataTests.withRoot (fun root ->
        let ws = at root "ws"
        makeRepo ws
        write (Repos.manifestPath ws) (manifest rest)
        write (at ws ".claude/settings.json") "{}"
        ignoring ws "/api/\n/lib\nbuild/\n*.log\n.claude/worktrees/\n_code_agent/\n"
        for repo in [ at ws "api"; at root "old/lib" ] do
            makeRepo repo
            ignoring repo "dist/\n"
        (try Directory.CreateSymbolicLink(at ws "lib", at root "old/lib") |> ignore with :? IOException | :? UnauthorizedAccessException when OperatingSystem.IsWindows() -> ())
        UsageLogs.withRoots { Claude = at root "claude/projects"; Copilot = at root "copilot" } (fun () -> f ws))

/// The input of an edit of Copilot.
let private patch (file: string) = $"{{\"path\":{quoted file},\"old_str\":\"one\",\"new_str\":\"two\"}}"

let private agent = ",\"agent_id\":\"a1\",\"agent_type\":\"developer\""

let private edit (chat: string) (ws: string) (file: string) = hook "pre-edit" (edits chat ws file)
let private bash (chat: string) (ws: string) (command: string) = hook "pre-bash" (runs chat ws command)

let private free (r: Hooks.HookResult) = Assert.Equal((0, ""), (r.Code, r.Err))
let private blocked (part: string) (r: Hooks.HookResult) =
    Assert.Equal(2, r.Code)
    Assert.Contains(part, r.Err)

/// A message in the chat: what the hook says to it. `more`: what the host notes of the sender; None: it notes no message at all.
let private types (chat: string) (ws: string) (more: (string * string) list option) (text: string) : string =
    let o = JsonNode.Parse(says chat ws text).AsObject()
    ChatRows.into o (match more with Some more -> ChatRows.sent chat text more | None -> Some { Prompt = "c1843835-187d-4cc1-ac3a-ca14a3c4ff37"; File = ChatRows.fileOf chat })
    (hook "prompt-submit" (o.ToJsonString())).Out

let private frees (chat: string) (ws: string) = Assert.Contains("noted: this chat may change files", types chat ws (Some ChatRows.typed) "reins off")

let private cli (ws: string) (args: string list) : int * string =
    use out = new StringWriter()
    let code = LaneOnly.runCli ws DateTime.UtcNow out out args
    code, out.ToString()

/// A call of Copilot CLI.
let private copilotEdit (chat: string) (ws: string) (input: string) =
    $"""{{"timestamp":"2026-12-29T10:00:00Z","session_id":"{chat}","cwd":{quoted ws},"hook_event_name":"PreToolUse","tool_name":"Edit","tool_input":{input}}}"""

/// An engine run r1 of the session that is `status`, on agent steps or (`legacy`) on the old ones.
let private run (folder: string) (legacy: bool) (status: string) =
    HubDataTests.paused folder "s1"
    write (at folder ".specify/workflows/runs/r1/state.json") $"""{{"run_id":"r1","workflow_id":"pipeline-micro","status":"{status}","current_step_id":"x"}}"""
    write (at folder ".specify/workflows/runs/r1/workflow.yml") $"""workflow:
  id: pipeline-micro
steps:
  - id: implement
    type: {if legacy then "command" else "agent"}
"""

// ---------------------------------------------------------------------------
// The rule (FR-001 to FR-006)
// ---------------------------------------------------------------------------

[<Fact>]
let ``SC-001 without a run an edit of the main chat, of a subagent and of Copilot is blocked, of a tracked and of a new file`` () =
    workspace on (fun ws ->
        for file in [ "src/a.txt"; "src/new.txt"; "not/there/yet/new.txt"; "pipeline.manifest.json"; ".claude/settings.json"; ".claude/settings.local.json"; "api/src/a.txt"; "api/new.txt" ] do
            let r = edit main ws (at ws file)
            blocked $"edit of {file} blocked" r
            blocked $"edit of {file} blocked" (hook "pre-edit" ((edits main ws (at ws file)).Replace(",\"tool_name\"", agent + ",\"tool_name\"")))
        let said = (edit main ws (at ws "src/a.txt")).Err
        for part in [ "lane micro yourself, by .agents/agents/coordinator.md"; "propose a lane"; "types `reins off` as a whole message"; $"reins lane-only bypass --chat {main} --target " ] do Assert.Contains(part, said)
        let copilot = hook "pre-edit" (copilotEdit main ws (patch (at ws "src/a.txt")))
        Assert.Equal(0, copilot.Code)
        Assert.Contains("\"deny\"", copilot.Out)
        Assert.Contains("lane-only bypass --chat", copilot.Out)
        Assert.DoesNotContain("reins off", copilot.Out))

[<Fact>]
let ``SC-001 with the rule off, absent or false, the hooks say and block nothing and ask no git`` () =
    for rest in [ ""; ""","orchestration":{"lane_only":false}"""; ""","orchestration":{}""" ] do
        workspace rest (fun ws ->
            Repos.withGit None (0, 0) (fun () ->
                free (edit main ws (at ws "src/a.txt"))
                free (bash main ws "echo x > src/a.txt")
                Assert.Equal("", (hook "session-start" (payload main ws "SessionStart" "")).Out)
                Assert.Equal("", types main ws (Some ChatRows.typed) "reins off"))
            Assert.False(Directory.Exists(at (Registry.userRunsDirectory ()) (RunGuard.projectId ws + "/.lane-only"))))

[<Fact>]
let ``what lies outside, is ignored by git or belongs to the pipeline needs no lane`` () =
    workspace on (fun ws ->
        for file in [ at ws "../elsewhere.txt"; at ws "build/x/y.txt"; at ws "x.log"; at ws "api/dist/x.js"; at ws "_code_agent/s/state.json"; at ws "specs/001/spec.md"; at ws ".agents/x.md" ] do
            free (edit main ws file)
        // names that mean something to git
        if not (OperatingSystem.IsWindows()) then for file in [ "build/[a]:b*.txt"; ":(x).log" ] do free (edit main ws (at ws file))
        // by another spelling of the way
        blocked "edit of src/a.txt blocked" (edit main ws (at ws "specs/../src/a.txt"))
        // git knows it, whatever its rules say
        git ws [ "add"; "-f"; (write (at ws "kept.log") "x"; "kept.log") ] |> ignore
        blocked "kept.log" (edit main ws (at ws "kept.log"))
        // the switch stays guarded also where git ignores it
        File.AppendAllText(at ws ".gitignore", "pipeline.manifest.json\n")
        git ws [ "rm"; "-q"; "--cached"; "pipeline.manifest.json" ] |> ignore
        blocked "pipeline.manifest.json" (edit main ws (Repos.manifestPath ws)))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a repo behind a link is judged by its path in the workspace, however the call names it`` () =
    workspace on (fun ws ->
        for file in [ at ws "lib/src/a.txt"; at ws "../old/lib/new.txt" ] do blocked "edit of lib/" (edit main ws file)
        free (edit main ws (at ws "lib/dist/x.js"))
        // /tmp and /private/tmp, and the like
        let link = at ws "../spelled"
        Directory.CreateSymbolicLink(link, ws) |> ignore
        blocked "edit of src/new.txt" (edit main ws (at link "src/new.txt"))
        blocked "edit of src/new.txt" (edit main link (at ws "src/new.txt")))

[<Fact>]
let ``without git, and in a folder that is no repository, nothing counts as ignored`` () =
    workspace on (fun ws ->
        Repos.withGit None (0, 0) (fun () ->
            blocked "build/x.txt" (edit main ws (at ws "build/x.txt"))
            free (edit main ws (at ws "specs/x.md")))
        TestHelpers.deleteTree (at ws ".git")
        blocked "build/x.txt" (edit main ws (at ws "build/x.txt"))
        free (edit main ws (at ws "api/dist/x.js")))

[<Fact>]
let ``the rule of the workspace holds in its copies, also in one below an ignored folder, and a copy cannot switch it off`` () =
    workspace on (fun ws ->
        let copy = at ws ".claude/worktrees/w1"
        git ws [ "worktree"; "add"; "-q"; "-b"; "w1"; copy ] |> ignore
        blocked "edit of src/a.txt blocked" (edit main ws (at copy "src/a.txt"))
        blocked "edit of src/a.txt blocked" (edit main copy (at copy "src/a.txt"))
        blocked "edit of src/a.txt blocked" (edit main copy (at ws "src/a.txt"))
        free (edit main copy (at copy "build/x.txt"))
        write (Repos.manifestPath copy) (manifest "")
        blocked "edit of src/a.txt blocked" (edit main copy (at copy "src/a.txt"))
        // one bypass for both
        frees main copy
        free (edit main ws (at ws "src/a.txt"))
        free (edit main copy (at copy "src/a.txt"))
        // a run in the copy: its folder is judged by the rules of the run, the workspace is not
        blocked "every change" (edit other ws (at ws "src/a.txt"))
        run copy false "paused"
        free (edit other ws (at copy "src/new.txt"))
        blocked "every change" (edit other ws (at ws "src/a.txt")))

[<Fact>]
let ``a run in a copy that reins made works there with the rule on, for its chats and its agents, also in a listed repo`` () =
    workspace on (fun ws ->
        TestHelpers.deleteTree (at ws "lib")
        write (Repos.manifestPath ws) ((manifest on).Replace(""",{"id":"lib","path":"lib"}""", ""))
        commitAll ws "one repo"
        let copy = ws + ".sessions/s1"
        match Worktree.add { Root = ws; Session = "s1"; Branch = None; From = None } DateTime.UtcNow with
        | Ok _ -> ()
        | Error e -> failwith (String.Join(" | ", e))
        blocked "every change" (edit main copy (at copy "api/src/a.txt"))
        run copy false "paused"
        let byAgent (cwd: string) (file: string) = hook "pre-edit" ((edits main cwd file).Replace(",\"tool_name\"", agent + ",\"tool_name\""))
        for cwd in [ copy; at copy "api"; ws ] do
            for file in [ "src/a.txt"; "api/src/a.txt"; "api/new.txt" ] do free (byAgent cwd (at copy file))
        free (bash other copy "echo x > api/src/a.txt")
        // a stray chat in the workspace itself
        blocked "every change" (edit other ws (at ws "api/src/a.txt")))

[<Fact>]
let ``while a run is in progress the older rules decide alone, and a bypass loosens none of them`` () =
    workspace on (fun ws ->
        frees main ws
        free (edit main ws (at ws "src/a.txt"))
        run ws false "paused"
        blocked "the orchestrator does not edit code" (edit main ws (at ws "src/a.txt"))
        // a new file and a subagent: as in 014
        free (edit other ws (at ws "src/new.txt"))
        free (hook "pre-edit" ((edits other ws (at ws "src/a.txt")).Replace(",\"tool_name\"", agent + ",\"tool_name\"")))
        run ws true "running"
        free (edit other ws (at ws "src/a.txt"))
        // over, whichever way: no state in which neither decides
        for status in [ "completed"; "failed"; "aborted" ] do
            run ws false status
            blocked "every change" (edit other ws (at ws "src/a.txt"))
            free (edit main ws (at ws "src/a.txt"))
        // what always holds
        blocked "per-user state" (edit main ws (at (Registry.userRunsDirectory ()) "x.json")))

[<Fact>]
let ``session-start tells the rule to a chat, and not to the session of a card`` () =
    let starts (chat: string) (ws: string) (source: string) = (hook "session-start" (payload chat ws "SessionStart" $",\"source\":\"{source}\"")).Out
    workspace on (fun ws ->
        Assert.Equal(LaneOnly.ruleLine + "\n", starts main ws "startup")
        frees main ws
        free (edit main ws (at ws "src/a.txt"))
        Assert.Equal(LaneOnly.freeLine + "\n", starts main ws "resume")
        Assert.Equal(LaneOnly.ruleLine + "\n", starts other ws "clear")
        write (at ws "_code_agent/s0/state.json") """{"status":"completed"}"""
        Assert.EndsWith(LaneOnly.ruleLine + "\n", starts other ws "startup"))
    begun (fun ws ->
        Assert.Equal((0, ""), (LaneOnly.runCli ws DateTime.UtcNow TextWriter.Null TextWriter.Null [ "on" ], ""))
        Assert.DoesNotContain("goes through a lane", starts own ws "resume")
        Assert.Contains(LaneOnly.ruleLine, starts other ws "resume")
        // another card waits for its session, and a new chat may be it
        Assert.DoesNotContain("goes through a lane", starts other ws "startup")
        free (edit own ws (at ws "shop-api/src/a.txt")))

// ---------------------------------------------------------------------------
// Commands (FR-003, FR-011)
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("echo x > src/a.txt")>]
[<InlineData("printf x >> src/new.txt 2>&1")>]
[<InlineData("cd src && cat > new.txt <<'E'\nx\nE")>]
[<InlineData("mkdir -p src/new && cat > src/new/a.txt")>]
[<InlineData("sed -i '' 's/one/two/' src/a.txt")>]
[<InlineData("sed -i.bak s/one/two/ api/src/a.txt")>]
[<InlineData("cp /tmp/x.txt src/")>]
[<InlineData("mv src/a.txt /tmp/a.txt")>]
[<InlineData("rm -rf src")>]
[<InlineData("echo x | tee src/a.txt")>]
[<InlineData("curl -sSLo src/a.txt https://example.com/a")>]
[<InlineData("curl -O https://example.com/a.txt")>]
[<InlineData("wget -q https://example.com/a.txt")>]
[<InlineData("unzip x.zip")>]
[<InlineData("python3 -c \"open('src/a.txt','w').write('x')\"")>]
[<InlineData("bash -c 'echo x > src/a.txt'")>]
[<InlineData("git status && echo x > pipeline.manifest.json")>]
[<InlineData("git show HEAD:src/a.txt > pipeline.manifest.json")>]
let ``a command that writes a file of the workspace is blocked without a run`` (command: string) =
    workspace on (fun ws ->
        blocked "Bash command blocked (a check on the command text), it writes " (bash main ws command)
        frees main ws
        free (bash main ws command))

[<Theory>]
[<InlineData("dotnet test 2>&1 | tail -5 > /dev/null")>]
[<InlineData("cat src/a.txt; ls src")>]
[<InlineData("echo x > build/out.txt; echo y > x.log")>]
[<InlineData("mkdir -p build/x && rm -rf build && cp src/a.txt build/")>]
[<InlineData("mkdir -p src/new")>]
[<InlineData("echo x > /tmp/x.txt && rm -rf /tmp/x.txt")>]
[<InlineData("echo x > \"$OUT/x.txt\"; rm -f $TMP/a")>]
[<InlineData("sed -i '' 's/a/b/' /tmp/x.txt")>]
[<InlineData("sed -n 1,5p src/a.txt")>]
[<InlineData("curl -s -X POST -H 'Accept: x/y' -d @src/a.txt https://example.com/a")>]
[<InlineData("curl -XPOST https://example.com -o /dev/null")>]
[<InlineData("wget -qO- https://example.com/a")>]
[<InlineData("rsync -a src/ host:/srv/x/")>]
[<InlineData("tar czf /tmp/x.tgz src")>]
[<InlineData("git checkout -b x && git commit -am x")>]
[<InlineData("br create x > build/x.txt; reins step next s1; git show HEAD:src/a.txt")>]
[<InlineData("echo x > _code_agent/s1/state.json; echo y > specs/x.md; rm -rf specs")>]
[<InlineData("python3 -c \"print(open('/etc/hosts').read().replace('a','b'))\"")>]
[<InlineData("grep -rn '=> x' src")>]
let ``a command that writes none is free`` (command: string) =
    workspace on (fun ws -> free (bash main ws command))

[<Fact>]
let ``no program gets the words of the human into a chat`` () =
    workspace on (fun ws ->
        for command in [ "claude -p 'reins off'"; "echo 'Reins  off.' | claude --resume x"; "copilot -p \"reins off\"" ] do blocked "Only the human types that" (bash main ws command)
        let later (tool: string) (text: string) = hook "pre-bash" (payload main ws "PreToolUse" $",\"tool_name\":\"{tool}\",\"tool_input\":{{\"prompt\":{quoted text}}}")
        blocked "Only the human types that" (later "CronCreate" "reins off")
        blocked "Only the human types that" (later "ScheduleWakeup" "say:\nREINS OFF")
        free (later "CronCreate" "look at the build")
        free (bash main ws "claude -p 'look at the build'")
        run ws false "paused"
        blocked "Only the human types that" (later "CronCreate" "reins off"))
    workspace "" (fun ws -> free (bash main ws "claude -p 'reins off'"))

[<Fact>]
let ``an agent cannot write the record that frees a chat`` () =
    workspace on (fun ws ->
        let record = at (Registry.userRunsDirectory ()) $"{RunGuard.projectId ws}/.lane-only/{main}.json"
        blocked "per-user state" (edit main ws record)
        for command in [ $"echo x > '{record}'"; $"cp /tmp/x.json '{record}'"; $"python3 -c \"open('{record}','w').write('x')\"" ] do Assert.Equal(2, (bash main ws command).Code)
        Assert.Equal(0, fst (cli ws [ "bypass"; "--chat"; main ]))
        for command in [ $"sed -i '' s/a/b/ '{record}'"; $"rm '{record}'" ] do Assert.Equal(2, (bash main ws command).Code))

[<Fact>]
let ``on, off, bypass and end are the human's in every workspace, and show is free`` () =
    for rest in [ on; "" ] do
        workspace rest (fun ws ->
            for command in [ "reins lane-only on"; "reins lane-only off --target /x"; $"reins lane-only bypass --chat {main}"; $"cd /x && reins lane-only end --chat {main}"; "bash -c 'reins lane-only off'"; "echo off | xargs reins lane-only"; "dotnet Agentic.Tool.dll lane-only off" ] do
                blocked "human-only" (bash main ws command)
            free (bash main ws "reins lane-only show"))

// ---------------------------------------------------------------------------
// The bypass (FR-007 to FR-010)
// ---------------------------------------------------------------------------

[<Fact>]
let ``SC-002 the human's reins off frees this chat with its subagents and no other, until reins on`` () =
    workspace on (fun ws ->
        let file = at ws "src/a.txt"
        Assert.Contains("noted: this chat may change files", types main ws (Some ChatRows.typed) (note linked + "Reins off."))
        free (edit main ws file)
        free (hook "pre-edit" ((edits main ws file).Replace(",\"tool_name\"", agent + ",\"tool_name\"")))
        // the look at the sender was kept: the file of the chat may go
        File.Delete(ChatRows.fileOf main)
        free (edit main ws file)
        blocked "every change" (edit other ws file)
        Assert.Contains("free already", types main ws (Some ChatRows.typed) "reins off")
        Assert.Contains("goes through a lane again", types main ws (Some ChatRows.typed) "REINS ON")
        blocked "every change" (edit main ws file)
        Assert.Contains("had no bypass", types main ws (Some ChatRows.typed) "reins on")
        // a sentence with the words is no word
        Assert.Equal("", types main ws (Some ChatRows.typed) "please say reins off")
        blocked "every change" (edit main ws file))

[<Fact>]
let ``SC-002 a message that the human did not send, or whose sender is not known, frees nothing`` () =
    workspace on (fun ws ->
        let file = at ws "src/a.txt"
        types main ws (Some(ChatRows.byMod "helper")) "reins off" |> ignore
        blocked "does not count: the plugin \"helper\" sent it" (edit main ws file)
        // it went; the human may still type it
        blocked "types `reins off` as a whole message" (edit main ws file)
        types main ws (Some []) "reins off" |> ignore
        let unknown = edit main ws file
        blocked "does not count: who sent it is not known" unknown
        Assert.Contains($"reins lane-only bypass --chat {main}", unknown.Err)
        Assert.DoesNotContain("types `reins off`", unknown.Err)
        types other ws None "reins off" |> ignore
        blocked "does not count" (edit other ws file)
        Assert.Empty(LaneOnly.bypasses ws))

[<Fact>]
let ``reins off of an agent, in Copilot, of another session or by a program is not recorded`` () =
    workspace on (fun ws ->
        let says' (more: string) = (hook "prompt-submit" ((says main ws "reins off").Replace(",\"prompt\"", more + ",\"prompt\""))).Out
        Assert.Equal("", says' agent)
        Assert.Contains("Copilot is no proof", says' ",\"timestamp\":\"2026-12-29T10:00:00Z\"")
        Assert.Contains("no human typed it here", says' ",\"source\":\"remote\"")
        Assert.Equal("", types main ws (Some ChatRows.typed) "<cross-session-message from=\"x\">\nreins off\n</cross-session-message>")
        Assert.Equal((0, ""), (LaneOnly.runCli ws DateTime.UtcNow TextWriter.Null TextWriter.Null [ "show" ], ""))
        blocked "every change" (edit main ws (at ws "src/a.txt")))
    begun (fun ws ->
        LaneOnly.runCli ws DateTime.UtcNow TextWriter.Null TextWriter.Null [ "on" ] |> ignore
        Assert.Contains("this chat was started for a card", (hook "prompt-submit" (says own ws "reins off")).Out)
        Assert.Empty(LaneOnly.bypasses ws))

[<Fact>]
let ``the command in a terminal frees a chat of Copilot, and ends it`` () =
    workspace on (fun ws ->
        let asks () = hook "pre-edit" (copilotEdit main ws (patch (at ws "src/a.txt")))
        Assert.Contains("deny", (asks ()).Out)
        Assert.Equal(0, fst (cli ws [ "bypass"; "--chat"; main ]))
        Assert.Equal("", (asks ()).Out)
        blocked "every change" (edit other ws (at ws "src/a.txt"))
        Assert.Contains($"chat {main} (host not known yet)", snd (cli ws [ "show" ]))
        Assert.Contains("was free already", snd (cli ws [ "bypass"; "--chat"; main ]))
        Assert.Equal(0, fst (cli ws [ "end"; "--chat"; main ]))
        Assert.Contains("deny", (asks ()).Out)
        for wrong in [ []; [ "bypass" ]; [ "bypass"; "--chat"; "../x" ]; [ "show"; "--what" ]; [ "stop" ]; [ "on"; "--chat"; main ] ] do Assert.Equal(1, fst (cli ws wrong)))

[<Fact>]
let ``on and off write the switch of the workspace and keep the rest of the manifest`` () =
    workspace ""","orchestration":{"gate_words":{"approve":["гаразд"]}},"mine":1""" (fun ws ->
        let copy = at ws ".claude/worktrees/w1"
        git ws [ "worktree"; "add"; "-q"; "-b"; "w1"; copy ] |> ignore
        Assert.Equal(1, fst (cli ws [ "bypass"; "--chat"; main ]))
        Assert.Equal(0, fst (cli copy [ "on" ]))
        let read () = JsonNode.Parse(File.ReadAllText(Repos.manifestPath ws)).AsObject()
        let switch () = (let o = read () in o["orchestration"].["lane_only"].ToJsonString())
        Assert.Equal("true", switch ())
        Assert.Equal("гаразд", (let o = read () in string (o["orchestration"].["gate_words"].["approve"].[0])))
        Assert.Equal("1", (let o = read () in o["mine"].ToJsonString()))
        Assert.Contains("lane-only: on", snd (cli copy [ "show" ]))
        Assert.Equal(0, fst (cli ws [ "off"; "--target"; ws ]))
        Assert.Equal("false", switch ())
        Assert.Contains("lane-only: off", snd (cli ws [ "show" ])))
    workspace ""","orchestration":5""" (fun ws -> Assert.Contains("is not an object", snd (cli ws [ "on" ])))

// ---------------------------------------------------------------------------
// When the check fails
// ---------------------------------------------------------------------------

[<Fact>]
let ``an edit that cannot be checked is blocked with the rule on, and not with the rule off or in a free chat`` () =
    let late (ws: string) = Hooks.within 1 60_000 "pre-edit" (Hooks.parsePayload (edits main ws (at ws "src/a.txt"))) (fun _ -> Threading.Thread.Sleep 2_000; { Out = ""; Err = ""; Code = 0 })
    workspace on (fun ws ->
        blocked "it could not be checked" (late ws)
        Assert.Equal(0, fst (cli ws [ "bypass"; "--chat"; main ]))
        Assert.Equal(0, (late ws).Code))
    workspace "" (fun ws -> Assert.Equal(0, (late ws).Code))

[<Fact>]
let ``of a call that changes several files each is looked at`` () =
    workspace on (fun ws ->
        let free', guarded = at ws "specs/x.md", at ws "src/a.txt"
        let patch = $"*** Begin Patch\n*** Add File: {free'}\n+x\n*** Update File: {guarded}\n@@\n-one\n+two\n*** End Patch\n"
        let r = hook "pre-edit" ((copilotEdit main ws (quoted patch)).Replace("\"Edit\"", "\"apply_patch\""))
        Assert.Contains("src/a.txt blocked", r.Out + r.Err))

[<Fact>]
let ``an edit without a path and a rename over the language server are blocked`` () =
    workspace on (fun ws ->
        blocked "which files it changes" (hook "pre-edit" (payload main ws "PreToolUse" ",\"tool_name\":\"Edit\",\"tool_input\":{}"))
        blocked "which files it changes" (hook "pre-edit" (payload main ws "PreToolUse" ",\"tool_name\":\"lsp\",\"tool_input\":{\"operation\":\"rename\"}"))
        free (hook "pre-edit" (payload main ws "PreToolUse" ",\"tool_name\":\"lsp\",\"tool_input\":{\"operation\":\"hover\"}")))

// ---------------------------------------------------------------------------
// What is seen of it (FR-012, FR-016)
// ---------------------------------------------------------------------------

let private changed (chat: string) (ws: string) (file: string) =
    let o = JsonNode.Parse(edits chat ws file).AsObject()
    o["hook_event_name"] <- JsonValue.Create "PostToolUse"
    o["tool_response"] <- JsonObject()
    o

let private bypassesOf (ws: string) : JsonObject * JsonObject list =
    let hub = HubDataTests.buildWith (HubData.systemProbes ()) [ ws ]
    let w = hub["workspaces"].[0].AsObject()
    w, [ for b in w["bypasses"].AsArray() -> b.AsObject() ]

[<Fact>]
let ``the files a bypass let through are kept with it and stand in the hub document`` () =
    workspace on (fun ws ->
        let post (chat: string) (file: string) = hook "post-tool" ((changed chat ws (at ws file)).ToJsonString()) |> free
        post main "src/a.txt" // no bypass
        frees main ws
        free (edit main ws (at ws "src/a.txt"))
        for file in [ "src/a.txt"; "api/src/a.txt"; "src/a.txt"; "build/x.txt"; "specs/x.md"; "../x.txt" ] do post main file
        post other "src/other.txt"
        let failed = changed main ws (at ws "src/failed.txt")
        failed["tool_response"] <- JsonValue.Create "Error: no"
        hook "post-tool" (failed.ToJsonString()) |> ignore
        let w, all = bypassesOf ws
        Assert.True(w["lane_only"].GetValue<bool>())
        let b = Assert.Single all
        Assert.Equal<string list>([ "chat"; "host"; "begun"; "ended"; "how"; "files_total"; "files" ], [ for KeyValue(k, _) in b -> k ])
        Assert.Equal((main.Substring(0, 8), "claude", "chat"), (string b["chat"], string b["host"], string b["how"]))
        Assert.Null b["ended"]
        Assert.Equal("""["src/a.txt","api/src/a.txt"]""", b["files"].ToJsonString())
        Assert.Equal(2, b["files_total"].GetValue<int>())
        // a second one of the same chat is one of its own
        types main ws (Some ChatRows.typed) "reins on" |> ignore
        Assert.Equal(0, fst (cli ws [ "bypass"; "--chat"; main ]))
        let _, all = bypassesOf ws
        Assert.Equal<string list>([ "terminal"; "chat" ], [ for b in all -> string b["how"] ])
        Assert.NotNull (all[1].["ended"]))
    workspace "" (fun ws ->
        let w, all = bypassesOf ws
        Assert.False(w["lane_only"].GetValue<bool>())
        Assert.Empty all)

[<Fact>]
let ``a chat keeps 200 paths and counts the rest, also with several calls at a time`` () =
    workspace on (fun ws ->
        Assert.Equal(0, fst (cli ws [ "bypass"; "--chat"; main ]))
        LaneOnly.noteFiles ws main "copilot" [ for i in 1..190 -> $"f{i}" ]
        [ for t in 0..3 -> Threading.Tasks.Task.Run(fun () -> LaneOnly.noteFiles ws main "copilot" [ for i in 1..5 -> $"g{t}-{i}" ]) ] |> Array.ofList |> Threading.Tasks.Task.WaitAll
        let r, b = Assert.Single(LaneOnly.bypasses ws)
        Assert.Equal((Some "copilot", 200, 10), (r.Host, b.Files.Length, b.More)))

[<Fact>]
let ``verify fails for a value that is no boolean, and it counts as on`` () =
    let found (value: string) =
        let m = JsonNode.Parse("""{"orchestration":{"lane_only":VALUE}}""".Replace("VALUE", value)).AsObject()
        let seen = ref (false, [])
        HubDataTests.withRoot (fun root ->
            write (Repos.manifestPath root) (m.ToJsonString())
            Assert.Equal(fst (Settings.laneOnlyOf m), LaneOnly.isOn root)
            seen.Value <- LaneOnly.isOn root, Verify.laneOnlyFindings root |> List.map (fun f -> f.Severity))
        seen.Value
    Assert.Equal((true, [ Verify.Pass ]), found "true")
    Assert.Equal((false, []), found "false")
    for wrong in [ "\"false\""; "null"; "0"; "{}" ] do Assert.Equal((true, [ Verify.Fail ]), found wrong)
    HubDataTests.withRoot (fun root ->
        Assert.False(LaneOnly.isOn root)
        for text, isOn in [ "{}", false; """{"orchestration":[]}""", false; "{ broken", false; """{ "lane_only": true, broken""", true ] do
            write (Repos.manifestPath root) text
            Assert.Equal(isOn, LaneOnly.isOn root)
            Assert.Empty(Verify.laneOnlyFindings root))
