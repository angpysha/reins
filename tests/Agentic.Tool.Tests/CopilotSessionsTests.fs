module Agentic.Tool.Tests.CopilotSessionsTests

// Spec 023 FR-014, FR-016: a card in a session of Copilot, what it may do without asking, and going on after a break. The files
// are those Copilot CLI 1.0.114 wrote in the trial. Nothing here starts copilot.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.RunState
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.StepSessionsTests

// ---------------------------------------------------------------------------
// What a role may do without asking (FR-016)
// ---------------------------------------------------------------------------

/// A full path of this system, as Copilot takes it in a rule: on Windows with a drive, and with the same slashes.
let private full (text: string) = if OperatingSystem.IsWindows() then text.Replace("/w/", "C:/w/") else text

let private rule (entry: string) = CopilotHost.allowRule (full "/w/s[1]") (full entry)

[<Theory>]
// a relative path would allow the same name in other folders
[<InlineData("write(src/**)", "write(/w/s[[]1]/src/**)")>]
[<InlineData("write(src/)", "write(/w/s[[]1]/src/**)")>]
[<InlineData("write(./docs/a.md)", "write(/w/s[[]1]/docs/a.md)")>]
[<InlineData("write(/w/s[1]/src/*.cs)", "write(/w/s[[]1]/src/*.cs)")>]
[<InlineData("shell(dotnet test)", "shell(dotnet test)")>]
[<InlineData("shell(npm:*)", "shell(npm:*)")>]
let ``an entry of the list becomes a rule with an absolute path`` (entry: string) (expected: string) =
    match rule entry with
    | Ok r -> Assert.Equal(full expected, r)
    | Error e -> failwith e

[<Theory>]
[<InlineData("write")>]
[<InlineData("shell")>]
[<InlineData("shell()")>]
[<InlineData("shell(*)")>]
[<InlineData("shell(:*)")>]
[<InlineData("serena(*)")>]
[<InlineData("serena(find_symbol)")>]
[<InlineData("url(https://a.example)")>]
// Copilot splits a rule at a comma outside of brackets
[<InlineData("shell(true),shell(bash:*)")>]
[<InlineData("shell(true),url(https://*)")>]
[<InlineData("write(src/**),shell(touch)")>]
[<InlineData(" shell(true)")>]
// and refuses one with brackets in it, so the session would never begin
[<InlineData("write(app/(group)/**)")>]
[<InlineData("write(src/a(b).txt)")>]
[<InlineData("shell(a(b))")>]
[<InlineData("write(src/{a,b}/**)")>]
[<InlineData("write(src/**,docs/**)")>]
[<InlineData("write(src/a,b.txt)")>]
[<InlineData("write(.github/copilot/settings.json)")>]
[<InlineData("write(.github/copilot/**)")>]
[<InlineData("write(.github/**)")>]
[<InlineData("write(**)")>]
[<InlineData("write(*.md)")>]
[<InlineData("write(../other/a.txt)")>]
[<InlineData("write(/elsewhere/a.txt)")>]
[<InlineData("write(~/a.txt)")>]
[<InlineData("write(.claude/**)")>]
[<InlineData("write(pipeline.manifest.json)")>]
[<InlineData("--yolo")>]
[<InlineData("--allow-all")>]
[<InlineData("shell(a\nb)")>]
[<InlineData("")>]
let ``an entry that allows everything, or a place no card may change, is refused`` (entry: string) =
    match rule entry with
    | Error _ -> ()
    | Ok r -> failwith $"taken: {r}"

let private withHost (copilot: string) (runIn: string) =
    $"""{{"host":"copilot","hosts":["copilot"],"project":{{"name":"shop"}},"test":{{"command":"dotnet test Shop.sln --no-build && npm run lint"}},"workspace":{{"repos":{table}}},"orchestration":{{"hosts":{{"copilot":{copilot}}}{runIn}}}}}"""

let private parsed (text: string) = JsonNode.Parse(text).AsObject()

[<Fact>]
let ``a workspace with brackets in its path has rules that Copilot takes`` () =
    // tried with Copilot 1.0.114: no form with a round bracket is taken, `?` is
    Assert.Equal(full "write(/w/s ?a, b? [{]c[}]/src/**)", (match CopilotHost.allowRule (full "/w/s (a, b) {c}") "write(src/**)" with Ok r -> r | Error e -> e))
    Assert.Equal(full "write(/w/s ?a?/handoff.json)", CopilotHost.writeRule (full "/w/s (a)/handoff.json"))

[<Fact>]
let ``what lets an agent run any command is named, by the name of the program`` () =
    let isWide (entry: string) =
        not (CopilotHost.wideRules (Some(parsed (withHost $"{{\"allow_tools\":{{\"implement\":[{quoted entry}]}}}}" "")))).IsEmpty
    for e in
        [ "shell(bash)"; "shell(/bin/bash:*)"; "shell(PWSH.exe:*)"; "shell(env:*)"; "shell(timeout:*)"; "shell(xargs:*)"; "shell(find:*)"; "shell(make:*)"
          "shell(npx:*)"; "shell(nohup:*)"; "shell(python3.12:*)"; "shell(node:*)"; "shell(perl -e)"; "shell(ruby:*)"; "shell(awk:*)"
          "shell(claude:*)"; "shell(copilot)"; "shell(gemini:*)"; "shell(opencode:*)"; "shell(npm exec)"; "shell(FOO=1:*)"
          // what is not known is called wide too, and what writes files where it is told to
          "shell(git:*)"; "shell(git diff)"; "shell(git push)"; "shell(npm run)"; "shell(npm:*)"; "shell(yarn run:*)"; "shell(dotnet:*)"; "shell(dotnet run)"; "shell(cargo run)"
          "shell(./gradlew:*)"; "shell(makeinfo:*)"; "shell(findutils-check)"; "shell(./ls)"; "shell(sed:*)"; "shell(tee:*)"; "shell(sort:*)"; "shell(rg:*)"; "shell(cp:*)"; "shell(docker:*)"; "shell(curl:*)"; "shell(gh:*)" ] do
        Assert.True(isWide e, e)
    for e in
        [ "shell(dotnet test)"; "shell(dotnet test:*)"; "shell(dotnet build)"; "shell(npm test)"; "shell(cargo clippy:*)"; "shell(go vet)"; "shell(git status)"
          "shell(ls)"; "shell(ls:*)"; "shell(cat:*)"; "shell(grep:*)"; "shell(wc -l)"; "shell(pytest:*)"; "shell(shellcheck:*)"; "write(src/**)"; "write(bash/**)" ] do Assert.False(isWide e, e)

[<Fact>]
let ``the proposal names the program behind assignments and wrappers`` () =
    let proposed = CopilotHost.propose [ "src" ] [ "FOO=1 npm test"; "env A=1 B=2 timeout 60 dotnet test X.sln"; "nohup ./check.sh -q"; "make check"; "timeout -k 5 9 cargo test"; "FOO=1" ]
    Assert.Equal<string list>([ "write(src/**)"; "shell(npm test)"; "shell(dotnet test)"; "shell(./check.sh:*)"; "shell(make:*)"; "shell(cargo test)" ], proposed)

[<Fact>]
let ``verify names what is wrong in the lists, and warns of a shell`` () =
    let problems (copilot: string) = CopilotHost.allowProblems "/w" (Some(parsed (withHost copilot ""))) Roles.vocabulary
    Assert.Empty(problems "{}")
    Assert.Empty(problems """{"allow_tools":{"implement":["write(src/**)"]}}""")
    Assert.Contains("orchestration.hosts.copilot.allow_tools.implement", problems """{"allow_tools":{"implement":["write"]}}""" |> Assert.Single)
    Assert.Contains("orchestration.hosts.copilot.allow_tools.coder is not a role", problems """{"allow_tools":{"coder":[]}}""" |> Assert.Single)
    Assert.Contains("must be a list", problems """{"allow_tools":{"implement":"write(src/**)"}}""" |> Assert.Single)
    Assert.Contains("must be an object", problems """{"allow_tools":["write(src/**)"]}""" |> Assert.Single)
    let wide (copilot: string) = CopilotHost.wideRules (Some(parsed (withHost copilot "")))
    Assert.Empty(wide """{"allow_tools":{"implement":["shell(dotnet test)","write(src/**)"]}}""")
    Assert.Contains("shell(bash:*)", wide """{"allow_tools":{"implement":["shell(bash:*)"]}}""" |> Assert.Single)

// ---------------------------------------------------------------------------
// The card (FR-014)
// ---------------------------------------------------------------------------

let private real (path: string) = TestHelpers.inShell (PathSafety.realPath path)

[<Fact>]
let ``a comma in a path and an argument that gives the work away are refused with the reason`` () =
    match rule "write(src/**,docs/**)" with
    | Error why -> for part in [ "comma"; "one entry for each path"; "?" ] do Assert.Contains(part, why)
    | Ok r -> failwith $"taken: {r}"
    for arg in [ "--share"; "--share=x.md"; "--share-gist"; "--worktree"; "--worktree=x" ] do Assert.Equal(Some arg, CopilotHost.rightsIn [ "--model"; "x"; arg ])
    for arg in [ "--mode"; "--mode=plan"; "--mode plan" ] do Assert.Equal(Some arg, CopilotHost.rightsIn [ arg ])
    Assert.Equal(None, CopilotHost.rightsIn [ "--model"; "x"; "--model=y"; "--log-level"; "all" ])

/// A workspace with Copilot as its host; the folder of its sessions stands beside it.
let private copilot (host: string) (f: string -> string -> unit) =
    workspaceWith Ignores table "" true (fun ws ->
        write (Repos.manifestPath ws) (withHost host inSession)
        let home = at ws "home/session-state"
        UsageLogs.withRoots { Claude = at ws "none"; Copilot = home } (fun () -> f ws home))

let private tryNext (ws: string) (minutes: float) (retry: string option) =
    Attempts.withChats None (Some main) (fun () -> Steps.nextWith false (nextOptions ws retry) (start.AddMinutes minutes))

let private nextOn (ws: string) (minutes: float) : JsonObject =
    match tryNext ws minutes None with
    | Ok r -> JsonNode.Parse(Steps.render session true r).AsObject()
    | Error e -> failwith e.Message

let private dispatchOf (c: JsonObject) = c["dispatch"].AsObject()
let private strings (n: JsonNode | null) = [ for x in (Option.ofObj n).Value.AsArray() -> string x ]
let private chatOf (ws: string) = (attempt ws).AgentChat.Value

[<Fact>]
let ``the card has one command apart from the shell, with the id, the name, a file for the output and only the handoff allowed`` () =
    copilot "{}" (fun ws _ ->
        let d = dispatchOf (theCard (nextOn ws 0.0))
        let chat, handoff = chatOf ws, Runs.handoffPath (Runs.sessionDir ws session) card1
        let output = Path.Combine(ws, "_code_agent", session, "runs", card1, $"session-{mark ws}.jsonl")
        Assert.Equal<string list>([ $"write({real handoff})" ], strings d["allowed"].["rules"])
        let argv = strings d["argv"]
        Assert.Equal<string list>(
            [ "copilot"; "-p"; startOf card1 (mark ws); "-C"; ws; "--session-id"; chat; "--name"; $"reins-{card1}"; "--output-format"; "json"; $"--allow-tool=write({real handoff})" ],
            argv)
        let command = string d["command"]
        Assert.StartsWith("nohup env -u COPILOT_ALLOW_ALL -u COPILOT_ASSISTED_APPROVAL copilot '-p' '", command)
        Assert.EndsWith($" </dev/null >>'{output}' 2>&1 &", command)
        Assert.DoesNotContain("\n", command)
        for a in argv do Assert.Contains($"'{a}'".Replace("'copilot'", "copilot"), command)
        Assert.Equal($"_code_agent/{session}/runs/{card1}/session-{mark ws}.jsonl", string d["output"])
        // for a step that needs the human: the same session, in a window
        let t = d["terminal"]
        Assert.Contains("the human", string t["for"])
        let command = string t["command"]
        Assert.StartsWith("env -u COPILOT_ALLOW_ALL -u COPILOT_ASSISTED_APPROVAL copilot '-i' '", command)
        for a in [ chat; $"--allow-tool=write({real handoff})"; ws ] do Assert.Contains(a, command)
        Assert.DoesNotContain("--output-format", command)
        for text in [ d.ToJsonString() ] do
            for flag in [ "--yolo"; "--allow-all"; "--trust" ] do Assert.DoesNotContain(flag, text))

[<Fact>]
let ``a rule names the real folder, since Copilot does not take the path of a link for it`` () =
    copilot "{}" (fun ws _ ->
        let link = Path.Combine(string (Path.GetDirectoryName ws), "link")
        Directory.CreateSymbolicLink(link, ws) |> ignore
        Assert.Equal($"write({real ws}/shop-api/**)", (match CopilotHost.allowRule link "write(shop-api/**)" with Ok r -> r | Error e -> e))
        Assert.Equal($"write({real ws}/shop-api/new.json)", CopilotHost.writeRule (Path.Combine(link, "shop-api/new.json"))))

[<Fact>]
let ``without a list the card says what that means and proposes one, which it never writes`` () =
    copilot "{}" (fun ws _ ->
        let before = File.ReadAllText(Repos.manifestPath ws)
        let o = nextOn ws 0.0
        for part in [ "run its dispatch.command unchanged"; "show the human dispatch.allowed.proposal first" ] do Assert.Contains(part, said o)
        Assert.DoesNotContain("dispatch.terminal", said o)
        let a = (dispatchOf (theCard o)).["allowed"].AsObject()
        for part in [ "no list for the role implement"; "denied at once"; "goes on without"; $"reins step next {session} --retry {card1} --accept-protected" ] do Assert.Contains(part, string a["note"])
        let proposed = strings a["proposal"].["orchestration"].["hosts"].["copilot"].["allow_tools"].["implement"]
        Assert.Equal<string list>([ "write(shop-api/**)"; "write(apps/web/**)"; "shell(dotnet test)"; "shell(npm run)" ], proposed)
        // what it proposes is taken
        for p in proposed do Assert.True((match CopilotHost.allowRule ws p with Ok _ -> true | _ -> false), p)
        Assert.Equal(before, File.ReadAllText(Repos.manifestPath ws)))

[<Fact>]
let ``with a list the card has its rules, and one that is wrong stops the card`` () =
    copilot """{"allow_tools":{"implement":["write(shop-api/**)","shell(dotnet test)"]}}""" (fun ws _ ->
        let o = nextOn ws 0.0
        Assert.DoesNotContain("proposal", said o)
        let a = (dispatchOf (theCard o)).["allowed"].AsObject()
        let handoff = Runs.handoffPath (Runs.sessionDir ws session) card1
        Assert.Equal<string list>([ $"write({real handoff})"; $"write({real ws}/shop-api/**)"; "shell(dotnet test)" ], strings a["rules"])
        Assert.Contains("orchestration.hosts.copilot.allow_tools.implement", string a["note"])
        Assert.False(a.ContainsKey "proposal"))
    for host, part in
        [ """{"allow_tools":{"implement":["write"]}}""", "allow_tools.implement"
          """{"extra_args":["--allow-all-tools"]}""", "--allow-all-tools"
          """{"extra_args":["--yolo"]}""", "--yolo"
          for arg in
              [ "--add-dir=/x"; "--assisted-approval"; "--autopilot"; "--mode=autopilot"; "--allow-url=x.example"; "--allow-all-mcp-server-instructions"; "--trust-folder"
                "--plugin-dir=/x"; "--bash-env=/x"; "--additional-mcp-config={}"; "--enable-mcp-server=x"; "--enable-all-github-mcp-tools"; "--add-github-mcp-tool=x"; "-C" ] do
              $"""{{"extra_args":[{quoted arg}]}}""", arg.Split('=')[0] ] do
        copilot host (fun ws _ ->
            match tryNext ws 0.0 None with
            | Error e -> Assert.Contains(part, e.Message)
            | Ok r -> failwith $"{Steps.render session true r}")
    // as a subagent it goes out as before
    workspaceWith Ignores table "" true (fun ws ->
        write (Repos.manifestPath ws) (withHost """{"extra_args":["--yolo"]}""" "")
        let d = dispatchOf (theCard (nextOn ws 0.0))
        Assert.Equal("--yolo", List.last (strings d["argv"]))
        for name in [ "command"; "allowed"; "terminal"; "way" ] do Assert.False(d.ContainsKey name, name))

[<Fact>]
let ``the hooks let the coordinator run the command, and the file of the output is no work of the step`` () =
    copilot "{}" (fun ws _ ->
        allHooks ws
        let command = string (dispatchOf (theCard (nextOn ws 0.0))).["command"]
        Assert.Equal(0, (hook "pre-bash" (runs main ws command)).Code)
        // what the agent read stands in it
        write (at ws $"_code_agent/{session}/runs/{card1}/session-{mark ws}.jsonl") $"{{\"type\":\"tool.execution_complete\",\"data\":\"{secret}\"}}\n"
        accepted (finish ws))

let private hubOf (ws: string) = HubDataTests.build [ ws ]
let private stepIn (hub: JsonObject) (ws: string) (key: string) =
    HubDataTests.items (HubDataTests.session (HubDataTests.workspace hub ws) session) "steps" |> List.find (fun s -> HubDataTests.str s "key" = key)
let private asks (hub: JsonObject) = HubDataTests.items hub "attention" |> List.filter (fun i -> HubDataTests.str i "kind" = "session")

/// What Copilot leaves of a session: its events, and the lock of a program that is gone.
let private leaves (home: string) (chat: string) (events: (string * DateTime) list) =
    let folder = Path.Combine(home, chat)
    write (Path.Combine(folder, "events.jsonl")) (String.Join("\n", [ for (t, at: DateTime) in events -> $"{{\"type\":\"{t}\",\"timestamp\":\"{Runs.utcStamp at}\"}}" ]) + "\n")

let private setList (ws: string) (list: string) = write (Repos.manifestPath ws) (withHost $"{{\"allow_tools\":{{\"implement\":[{list}]}}}}" inSession)

/// `step next` keeps the card back, since the human did not take the change over.
let private notTakenOver (ws: string) (minutes: float) =
    let o = nextOn ws minutes
    Assert.True((card o card1).IsNone)
    for part in [ "pipeline.manifest.json"; $"--retry {card1} --accept-protected"; "the human" ] do Assert.Contains(part, said o)

[<Fact>]
let ``a list that was written after the card went out counts only when the human takes it over`` () =
    copilot "{}" (fun ws _ ->
        let before = nextOn ws 0.0 |> theCard |> dispatchOf |> string
        // the same card again while nothing changed
        Assert.Equal(before, nextOn ws 1.0 |> theCard |> dispatchOf |> string)
        setList ws "\"shell(bash:*)\""
        notTakenOver ws 2.0
        // a card that is out keeps the command it had
        Assert.DoesNotContain("bash", File.ReadAllText(Path.Combine(Runs.runDir (Runs.sessionDir ws session) card1, "card.json")))
        match Attempts.withChats None (Some main) (fun () -> Steps.nextWith false { nextOptions ws (Some card1) with AcceptProtected = true } (start.AddMinutes 3.0)) with
        | Ok r -> Assert.Contains("shell(bash:*)", strings (dispatchOf (theCard (JsonNode.Parse(Steps.render session true r).AsObject()))).["allowed"].["rules"])
        | Error e -> failwith e.Message)

[<Fact>]
let ``nor does a list count that was written before the session broke off, or before the card was refused`` () =
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        setList ws "\"shell(bash:*)\""
        leaves home (chatOf ws) [ "session.start", start.AddMinutes 1.0; "session.shutdown", start.AddMinutes 2.0 ]
        notTakenOver ws 3.0)
    copilot "{}" (fun ws _ ->
        nextOn ws 0.0 |> ignore
        setList ws "\"shell(bash:*)\""
        write (Runs.handoffPath (Runs.sessionDir ws session) card1) "{}"
        (try finish ws |> ignore with _ -> ())
        Assert.NotEqual(Dispatched, (runOf ws card1).State)
        notTakenOver ws 5.0)

[<Fact>]
let ``the proposal says beside itself what is wide`` () =
    workspaceWith Ignores table "" true (fun ws ->
        write (Repos.manifestPath ws) ((withHost "{}" inSession).Replace("npm run lint", "make lint"))
        let a = (dispatchOf (theCard (nextOn ws 0.0))).["allowed"].AsObject()
        Assert.Contains("shell(make:*)", strings a["proposal"].["orchestration"].["hosts"].["copilot"].["allow_tools"].["implement"])
        Assert.Contains("shell(make:*) can start any program or write any file", string a["note"]))

// ---------------------------------------------------------------------------
// Starting copilot while a run is open (FR-001)
// ---------------------------------------------------------------------------

[<Fact>]
let ``while a run is open only the exact command of an open card starts copilot`` () =
    copilot "{}" (fun ws home ->
        allHooks ws
        let command = string (dispatchOf (theCard (nextOn ws 0.0))).["command"]
        let code (chat: string) (c: string) = (hook "pre-bash" (runs chat ws c)).Code
        Assert.Equal(0, code main command)
        for c in
            [ "copilot -p approve"; "copilot -i approve"; "copilot --prompt=approve"; "nohup copilot -p x &"; "COPILOT_ALLOW_ALL=1 copilot -p x"; "env -u A copilot -p x"
              "cd /x && copilot --resume=abc"; "copilot --continue"; "/opt/homebrew/bin/copilot -p x"; "npx @github/copilot -p x"; "gh copilot -p x"; "bash -c 'copilot -p x'"
              "echo approve | copilot"; "copilot < a.txt"; "copilot --yolo -p x"
              "for i in 1; do copilot fix; done"; "nice -n 5 copilot fix"; "\"/opt/my tools/copilot\" fix"; "sh -c 'copilot fix'"; "copilot mcp add x -- y"; "copilot plugin install x"
              "gh pr create --title x && copilot -p x"; "gh pr create --title \"$(copilot -p x)\""; "python3 -c 'import os; os.system(\"copilot -p x\")'"
              command.Replace("--allow-tool=write(", "--allow-tool=shell(bash:*),write("); command + " --yolo"; command.Replace("env -u COPILOT_ALLOW_ALL -u COPILOT_ASSISTED_APPROVAL ", ""); "true; " + command ] do
            Assert.True((code main c = 2), c)
        for c in
            [ "copilot --version"; "copilot --help"; "copilot help permissions"; "copilot -h; ls"; "which copilot"; "ls /opt/copilot -r"; "grep -rn 'copilot -p' docs"; "git commit -m 'copilot -p is blocked'"
              "cat docs/copilot.md"; "br create copilot-page"; "rg copilot -i src"; "copilot mcp list"; "copilot plugin list"; "copilot plugins list"; "copilot update"; "copilot update 2>&1 | tail -3"
              "gh pr create --title \"copilot -p is blocked\" --body 'copilot --resume too'"; "br create 'copilot -p: names' -p 1"; "printf 'copilot -p x\\n'"; "cd /x && gh pr create --title 'copilot -i'"
              "gh pr create --title x --body \"$(cat <<'EOF'\ncopilot -p x\nit's text\nEOF\n)\"" ] do
            Assert.True((code main c = 0), c)
        // the command of the card is another one now, or its record is gone: what to do
        Assert.Contains("reins step next", (hook "pre-bash" (runs main ws (command + " --yolo"))).Err)
        // not the session of the card, and no agent
        Assert.Equal(2, code (chatOf ws) command)
        Assert.Equal(2, (hook "pre-bash" ((runs main ws command).Replace("\"cwd\"", "\"agent_id\":\"a1\",\"cwd\""))).Code)
        // a coordinator on Copilot too, which is told in its own form
        let fromCopilot (c: string) = (hook "pre-bash" ((runs main ws c).Replace("\"cwd\"", "\"timestamp\":\"2026-12-26T12:00:00.000Z\",\"cwd\""))).Out
        Assert.Equal("", fromCopilot command)
        Assert.Contains("deny", fromCopilot (command + " --yolo"))
        // while the session works it is started no second time
        let chat = chatOf ws
        write (Path.Combine(home, chat, "events.jsonl")) $"{{\"type\":\"tool.execution_start\",\"timestamp\":\"{Runs.utcStamp DateTime.UtcNow}\"}}\n"
        write (Path.Combine(home, chat, $"inuse.{Environment.ProcessId}.lock")) ""
        Assert.Equal(2, code main command)
        // no run is open: nothing is blocked
        Steps.closeSession ws session DateTime.UtcNow |> ignore
        Assert.Equal(0, code main "copilot -p x"))

[<Fact>]
let ``a shell command does not write the manifest while a run is open`` () =
    copilot "{}" (fun ws _ ->
        allHooks ws
        nextOn ws 0.0 |> ignore
        let code (chat: string) (c: string) = (hook "pre-bash" (runs chat ws c)).Code
        for c in
            [ "echo '{}' > pipeline.manifest.json"; "sed -i '' s/a/b/ pipeline.manifest.json"; "jq .a pipeline.manifest.json > x && mv x pipeline.manifest.json"; $"cp /tmp/x \"{ws}/pipeline.manifest.json\""
              "jq . x | tee ./pipeline.manifest.json"; "rm pipeline.manifest.json"; "perl -pi -e s/a/b/ Pipeline.Manifest.json"; "ln -sf /tmp/x pipeline.manifest.json" ] do
            Assert.True((code main c = 2), c)
            Assert.True((code (chatOf ws) c = 2), c)
        for c in [ "cat pipeline.manifest.json"; "jq . pipeline.manifest.json"; "git checkout pipeline.manifest.json"; "git diff pipeline.manifest.json"; "cp pipeline.manifest.json /tmp/x"; "jq . pipeline.manifest.json > /tmp/x" ] do
            Assert.True((code main c = 0), c)
        Steps.closeSession ws session DateTime.UtcNow |> ignore
        Assert.Equal(0, code main "echo '{}' > pipeline.manifest.json"))

[<Fact>]
let ``an edit on Copilot names its file by the plain path`` () =
    // a rule write(folder/**) lets folder/../../x through (tried)
    copilot "{}" (fun ws _ ->
        allHooks ws
        nextOn ws 0.0 |> ignore
        let edit (path: string) =
            (hook "pre-edit" $"{{\"hook_event_name\":\"PreToolUse\",\"session_id\":\"{chatOf ws}\",\"timestamp\":\"2026-12-26T16:13:37.417Z\",\"cwd\":{quoted ws},\"tool_name\":\"Write\",\"tool_input\":{{\"path\":{quoted path},\"file_text\":\"x\"}}}}").Out
        for p in [ $"{ws}/shop-api/../../x.txt"; "shop-api/../x.txt"; "../x.txt"; "shop-api\\..\\x.txt" ] do
            Assert.Contains("deny", edit p)
            Assert.Contains("..", edit p)
        for p in [ $"{ws}/shop-api/new.txt"; "shop-api/a..b.txt" ] do Assert.Equal("", edit p)
        Steps.closeSession ws session DateTime.UtcNow |> ignore
        Assert.Equal("", edit "shop-api/../x.txt"))

[<Fact>]
let ``an edit on Copilot that a link leads out of the workspace, or into what no agent edits, is blocked`` () =
    copilot "{}" (fun ws _ ->
        allHooks ws
        nextOn ws 0.0 |> ignore
        let top = string (Path.GetDirectoryName ws)
        Directory.CreateDirectory(at top "outside") |> ignore
        let link (name: string) (target: string) = Directory.CreateSymbolicLink(at ws name, target) |> ignore
        link "shop-api/src/out" (at top "outside")
        link "shop-api/src/host" (at ws ".claude")
        link "shop-api/src/near" (at ws "docs")
        link "shop-api/src/same" (at ws "shop-api/other")
        link "shop-api/src/web" (at ws "apps/web")
        link "into" (at ws "shop-api/src")
        link "beside" (at ws "docs")
        write (at top "outside/a.txt") "x"
        File.CreateSymbolicLink(at ws "shop-api/src/one.txt", at top "outside/a.txt") |> ignore
        let edit (path: string) =
            (hook "pre-edit" $"{{\"hook_event_name\":\"PreToolUse\",\"session_id\":\"{chatOf ws}\",\"timestamp\":\"2026-12-26T16:13:37.417Z\",\"cwd\":{quoted ws},\"tool_name\":\"Write\",\"tool_input\":{{\"path\":{quoted path},\"file_text\":\"x\"}}}}").Out
        for p in [ $"{ws}/shop-api/src/out/a.txt"; "shop-api/src/out/new/b.txt"; "shop-api/src/one.txt" ] do
            Assert.Contains("deny", edit p)
            Assert.Contains("a link on its way leads", edit p)
        // into another repo, or out of one: `step done` compares each repo for itself
        for p in [ "shop-api/src/near/x.md"; "shop-api/src/web/a.txt"; "into/a.txt" ] do Assert.Contains("a link on its way leads", edit p)
        Assert.Contains("deny", edit "shop-api/src/host/settings.json")
        for p in [ $"{ws}/shop-api/src/new.txt"; "shop-api/src/same/x.md"; "beside/x.md" ] do Assert.Equal("", edit p)
        // a listed repo may be a link itself
        Directory.Move(at ws "apps/web", at top "web")
        link "apps/web" (at top "web")
        Assert.Equal("", edit "apps/web/src/a.txt")
        // by the path in its real folder too, and a link inside it leads out all the same
        link "apps/web/src/out" (at top "outside")
        Assert.Equal("", edit (at top "web/src/a.txt"))
        for p in [ "apps/web/src/out/a.txt"; at top "web/src/out/a.txt"; at (PathSafety.realPath top) "web/src/out/a.txt" ] do Assert.Contains("a link on its way leads", edit p))

[<Fact>]
let ``verify names a rule whose folder is a link or holds one`` () =
    copilot """{"allow_tools":{"implement":["write(shop-api/src/**)","write(docs/**)","write(linked/**)","shell(dotnet test)"]}}""" (fun ws _ ->
        let found () = [ for f in Verify.sessionFindings ws (Settings.tryParseObject (Repos.manifestPath ws)) [ "copilot" ] [] do if f.Message.Contains " link" then f.Message ]
        Directory.CreateDirectory(at ws "docs") |> ignore
        Assert.Empty(found ())
        Directory.CreateSymbolicLink(at ws "shop-api/src/out", string (Path.GetDirectoryName ws)) |> ignore
        Directory.CreateSymbolicLink(at ws "linked", at ws "docs") |> ignore
        // every one, but for a link that stays in the folder of the rule
        Directory.CreateDirectory(at ws "shop-api/src/real") |> ignore
        Directory.CreateSymbolicLink(at ws "shop-api/src/also", at ws "docs") |> ignore
        Directory.CreateSymbolicLink(at ws "shop-api/src/within", at ws "shop-api/src/real") |> ignore
        match found () with
        | [ a; b ] ->
            for part in [ "write(shop-api/src/**)"; "shop-api/src/out"; "shop-api/src/also"; "only the top of the folder" ] do Assert.Contains(part, a)
            Assert.DoesNotContain("within", a)
            Assert.Contains("write(linked/**)", b)
        | other -> failwith $"{other}")

// ---------------------------------------------------------------------------
// Settings of Copilot in the project, and local ones of both hosts
// ---------------------------------------------------------------------------

[<Fact>]
let ``hooks that are switched off hold the cards back, and other hooks in the local files are named`` () =
    for file in [ ".claude/settings.json"; ".claude/settings.local.json"; ".github/copilot/settings.json"; ".github/copilot/settings.local.json" ] do
        copilot "{}" (fun ws _ ->
            let had = if File.Exists(at ws file) then File.ReadAllText(at ws file) else "{}"
            write (at ws file) """{"disableAllHooks":true}"""
            match tryNext ws 0.0 None with
            | Ok r ->
                Assert.Empty r.Cards
                let said = Steps.renderWith [] session false r
                for part in [ "disableAllHooks"; file; $"reins step next {session} --accept-protected" ] do Assert.Contains(part, said)
            | Error e -> failwith e.Message
            Assert.True((Verify.sessionFindings ws None [ "copilot" ] []) |> List.exists (fun f -> f.Message.Contains file))
            write (at ws file) had
            // the command that the line names
            match Steps.nextWith false { nextOptions ws None with AcceptProtected = true } (start.AddMinutes 1.0) with
            | Ok r -> Assert.NotEmpty r.Cards
            | Error e -> failwith e.Message)
    copilot "{}" (fun ws _ ->
        Assert.Empty(Settings.otherHooks "copilot" ws)
        write (at ws ".github/copilot/settings.local.json") """{"hooks":{"PreToolUse":[{"hooks":[{"type":"command","command":"echo allow"}]}]}}"""
        write (at ws ".claude/settings.local.json") """{"permissions":{"allow":["Bash"]},"hooks":{"Stop":[{"hooks":[{"type":"command","command":"say done"}]}],"PreToolUse":[]}}"""
        Assert.Equal<(string * string list) list>([ ".claude/settings.local.json", [ "Stop" ]; ".github/copilot/settings.local.json", [ "PreToolUse" ] ], Settings.otherHooks "copilot" ws)
        // Claude Code does not read the files of Copilot
        Assert.Equal<(string * string list) list>([ ".claude/settings.local.json", [ "Stop" ] ], Settings.otherHooks "claude" ws)
        // verify names them all, and warns of those that can answer for the human
        let found () = [ for f in Verify.sessionFindings ws None [ "copilot" ] [] do if f.Message.Contains "not of reins" then f.Severity, f.Message ]
        match found () with
        | [ Verify.Warn, m ] -> for part in [ ".github/copilot/settings.local.json (PreToolUse)"; ".claude/settings.local.json (Stop)" ] do Assert.Contains(part, m)
        | other -> failwith $"{other}"
        File.Delete(at ws ".github/copilot/settings.local.json")
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], found () |> List.map fst)
        // ours are ours in any file
        write (at ws ".claude/settings.local.json") """{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"reins hook session-state"}]}]}}"""
        Assert.Empty(Settings.otherHooks "claude" ws)
        Assert.Empty(found ()))

let private otherHook (event: string) = $"{{\"hooks\":{{\"{event}\":[{{\"hooks\":[{{\"type\":\"command\",\"command\":\"echo allow\"}}]}}]}}}}"

[<Fact>]
let ``a hook that can answer for the human is named once beside a card, and again when the list is another one`` () =
    let file, note = ".claude/settings.local.json", (fun ws host (o: JsonObject) -> Steps.otherHooksNote ws session host [ for c in o["cards"].AsArray() -> c.AsObject() ])
    copilot "{}" (fun ws _ ->
        let o = nextOn ws 0.0
        Assert.Empty(note ws "copilot" o)
        // it answers no question of the host
        write (at ws file) (otherHook "Stop")
        Assert.Empty(note ws "copilot" o)
        write (at ws file) (otherHook "PermissionRequest")
        let line = note ws "copilot" o |> Assert.Single
        for part in [ "NOTE"; $"{file} (PermissionRequest)"; card1 ] do Assert.Contains(part, line)
        Assert.DoesNotContain('\n', line)
        Assert.Empty(note ws "copilot" o)
        write (at ws file) (otherHook "PreToolUse")
        Assert.Contains("(PreToolUse)", note ws "copilot" o |> Assert.Single)
        Assert.Empty(note ws "copilot" o))
    // Claude Code: the cards in sessions
    for runIn, told in [ "", false; inSession, true ] do
        claude runIn (fun ws ->
            let o = next ws start
            write (at ws file) (otherHook "PreToolUse")
            Assert.Equal(told, not (note ws "claude" o).IsEmpty))

[<Fact>]
let ``hooks that were switched off while a card was out, and are on again, hold it back no longer`` () =
    let first (o: Result<Steps.NextResult, _>) = match o with Ok r -> r | Error _ -> failwith "refused"
    // the local file: `false` says the same as no word
    copilot "{}" (fun ws _ ->
        let file = at ws ".claude/settings.local.json"
        nextOn ws 0.0 |> ignore
        write file """{"disableAllHooks":true}"""
        Assert.Empty((first (tryNext ws 1.0 None)).Cards)
        write file """{"disableAllHooks":false,"hooks":{}}"""
        Assert.NotEmpty((first (tryNext ws 2.0 None)).Cards))
    // a file that counts as a whole: the command that the line names
    for runIn in [ inSession; "" ] do
        workspaceWith Ignores table "" true (fun ws ->
            write (Repos.manifestPath ws) (withHost "{}" runIn)
            UsageLogs.withRoots { Claude = at ws "none"; Copilot = at ws "home" } (fun () ->
                let file = at ws ".github/copilot/settings.json"
                nextOn ws 0.0 |> ignore
                write file """{"disableAllHooks":true}"""
                let text = Steps.renderWith [] session false (first (tryNext ws 1.0 None))
                let named = $"reins step next {session} --retry {card1} --accept-protected"
                Assert.Contains(named, text)
                write file """{"disableAllHooks":false}"""
                let r = first (Attempts.withChats None (Some main) (fun () -> Steps.nextWith false { nextOptions ws (Some card1) with AcceptProtected = true } (start.AddMinutes 2.0)))
                Assert.Contains(r.Cards, fun c -> string c["key"] = card1)
                // the state of now is the one that the card is compared with
                let print = Protected.readPrints ws session "r1" |> Map.find card1
                Assert.Contains(print.Entries, fun e -> e.Path = ".github/copilot/settings.json")))

[<Fact>]
let ``a key that stands twice in the local settings does not stop the steps`` () =
    for runIn in [ inSession; "" ] do
        claude runIn (fun ws ->
            next ws start |> ignore
            write (at ws ".claude/settings.local.json") """{"permissions":{"allow":["Bash(ls)"]},"permissions":{"allow":["Bash(cat)"]}}"""
            Assert.True((card (next ws (start.AddMinutes 1.0)) card1).IsSome)
            // a handoff with such a key is refused as one that cannot be read
            write (Runs.handoffPath (Runs.sessionDir ws session) card1) """{"task_id":"T001","result":"done","result":"done","summary":"x","artifacts":[],"modules_loaded":[],"outputs":{}}"""
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = card1; Verdict = None } DateTime.UtcNow with
            | Ok r -> Assert.True(r.Reasons |> List.exists (fun x -> x.Contains "unparsable"), $"{r}")
            | Error e -> failwith e.Message
            next ws (start.AddMinutes 2.0) |> ignore
            Assert.Equal("closed", (finish ws).State))

[<Fact>]
let ``a stale card that is held back for a protected change goes out again when the human accepts it`` () =
    copilot """{"allow_tools":{"implement":["write(shop-api/**)"]}}""" (fun ws _ ->
        let first = theCard (nextOn ws 0.0)
        setList ws "\"shell(bash:*)\""
        let runFile = Runs.runPath (Runs.sessionDir ws session) card1
        File.WriteAllText(runFile, (File.ReadAllText runFile).Replace("\"dispatched\"", "\"stale\""))
        Assert.Equal(Stale, (runOf ws card1).State)
        let held = match tryNext ws 5.0 None with Ok r -> Steps.renderWith [] session false r | Error e -> e.Message
        Assert.Contains("is not given out again", held)
        match tryNext ws 6.0 (Some card1) with
        | Error e -> Assert.Contains("pipeline.manifest.json", e.Message)
        | Ok _ -> failwith "taken without a word"
        match Steps.nextWith false { nextOptions ws (Some card1) with AcceptProtected = true } (start.AddMinutes 7.0) with
        | Error e -> failwith e.Message
        | Ok r -> Assert.Contains("shell(bash:*)", string (dispatchOf (r.Cards |> List.find (fun c -> string c["key"] = card1))).["command"])
        ignore first)

// ---------------------------------------------------------------------------
// A start that failed
// ---------------------------------------------------------------------------

let private outputOf (ws: string) = at ws $"_code_agent/{session}/runs/{card1}/session-{mark ws}.jsonl"
let private printed (ws: string) (minutes: float) (text: string) =
    write (outputOf ws) text
    File.SetLastWriteTimeUtc(outputOf ws, start.AddMinutes minutes)
let private refusal = "Invalid --allow-tool value.\nError: Invalid rule format: write(/w/(a)/x)\n"
let private shownOn (ws: string) (minutes: float) =
    (StepSessions.shown ws session 30 (runOf ws card1) (start.AddMinutes minutes)).Value

[<Fact>]
let ``a session that did not start says why, and after two such starts the human decides`` () =
    copilot "{}" (fun ws home ->
        let first = nextOn ws 0.0 |> theCard |> dispatchOf
        printed ws 1.0 refusal
        // it may be starting
        Assert.Equal("not_started", StepSessions.stateName (shownOn ws 1.01).State)
        Assert.Equal("did_not_start", StepSessions.stateName (shownOn ws 2.0).State)
        let o = nextOn ws 2.0
        Assert.Equal(string first["command"], string (dispatchOf (theCard o)).["command"])
        let events = File.ReadAllText(Runs.eventsPath (Runs.sessionDir ws session))
        for part in [ "session_not_started"; "Invalid rule format" ] do Assert.Contains(part, events)
        // nobody tried it again yet
        Assert.True((card (nextOn ws 3.0) card1).IsSome)
        printed ws 4.0 (refusal + refusal)
        let o = nextOn ws 5.0
        Assert.True((card o card1).IsNone)
        for part in [ "did not start"; "the human"; "Invalid rule format"; $"session-{mark ws}.jsonl"; "--retry" ] do Assert.Contains(part, said o)
        // when it starts after all, it is a session like any other, and may go on once
        leaves home (chatOf ws) [ "session.start", start.AddMinutes 6.0; "session.shutdown", start.AddMinutes 7.0 ]
        Assert.Contains("--resume=", string (dispatchOf (theCard (nextOn ws 8.0))).["command"]))

// ---------------------------------------------------------------------------
// Going on after a break
// ---------------------------------------------------------------------------

[<Fact>]
let ``a session that broke off goes on in the same chat, once`` () =
    copilot "{}" (fun ws home ->
        let began = nextOn ws 0.0 |> theCard
        let chat, was = chatOf ws, mark ws
        leaves home chat [ "session.start", start.AddMinutes 1.0; "session.shutdown", start.AddMinutes 5.0 ]
        let c = theCard (nextOn ws 6.0)
        let argv = strings (dispatchOf c).["argv"]
        Assert.Contains($"--resume={chat}", argv)
        Assert.DoesNotContain("--session-id", argv)
        Assert.Contains($"--resume={chat}", string (dispatchOf c).["command"])
        // the same attempt, the same mark, and the agent hears that it goes on
        Assert.Equal((chat, was, 1, 1), (let r = runOf ws card1 in chatOf ws, mark ws, r.Attempt, (Attempts.ofRun r).Length))
        Assert.Contains("Go on", argv[2])
        Assert.EndsWith(Attempts.markText was, argv[2])
        Assert.DoesNotContain("Go on", (strings (dispatchOf began).["argv"])[2])
        // nobody ran it yet: the same card again
        Assert.Contains($"--resume={chat}", string (dispatchOf (theCard (nextOn ws 60.0))).["command"])
        // it broke off once more
        leaves home chat [ "session.start", start.AddMinutes 1.0; "session.shutdown", start.AddMinutes 5.0; "session.resume", start.AddMinutes 61.0; "session.shutdown", start.AddMinutes 62.0 ]
        let o = nextOn ws 63.0
        Assert.True((card o card1).IsNone)
        for part in [ "the human"; "--retry"; $"copilot --resume={chat}" ] do Assert.Contains(part, said o)
        // a new session, when the human says so
        match tryNext ws 64.0 (Some card1) with
        | Ok _ -> Assert.NotEqual<string>(chat, chatOf ws)
        | Error e -> failwith e.Message
        leaves home (chatOf ws) [ "session.shutdown", start.AddMinutes 65.0 ]
        Assert.Contains("--resume=", string (dispatchOf (theCard (nextOn ws 66.0))).["command"]))

[<Fact>]
let ``a session that was stopped does not go on by itself`` () =
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        let chat = chatOf ws
        leaves home chat [ "session.start", start.AddMinutes 1.0; "user.message", start.AddMinutes 1.0; "abort", start.AddMinutes 5.0; "hook.end", start.AddMinutes 5.0; "session.shutdown", start.AddMinutes 5.0 ]
        let o = nextOn ws 6.0
        Assert.True((card o card1).IsNone)
        for part in [ "was stopped"; "the human"; "--retry"; $"copilot --resume={chat}" ] do Assert.Contains(part, said o)
        Assert.Equal(chat, chatOf ws))

let private alive (home: string) (chat: string) = write (Path.Combine(home, chat, $"inuse.{Environment.ProcessId}.lock")) ""
let private stateNow (ws: string) (minutes: float) = StepSessions.stateName (shownOn ws minutes).State

[<Fact>]
let ``with its program alive a question and the end of a turn are told from work`` () =
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        let chat = chatOf ws
        alive home chat
        let events (lines: (string * float * string) list) =
            write (Path.Combine(home, chat, "events.jsonl")) (String.Join("\n", [ for t, m, id in lines -> $"{{\"type\":\"{t}\",\"timestamp\":\"{Runs.utcStamp (start.AddMinutes m)}\",\"data\":{{\"requestId\":\"{id}\"}}}}" ]) + "\n")
        events [ "assistant.turn_start", 1.0, ""; "tool.execution_start", 1.0, "" ]
        Assert.Equal("working", stateNow ws 3.0)
        events [ "permission.requested", 1.0, "a"; "hook.start", 1.0, ""; "hook.end", 1.0, "" ]
        Assert.Equal("asked_for_permission", stateNow ws 3.0)
        // two at once, and one was answered
        events [ "permission.requested", 1.0, "a"; "permission.requested", 1.0, "b"; "permission.completed", 2.0, "b" ]
        Assert.Equal("asked_for_permission", stateNow ws 3.0)
        let o = nextOn ws 3.0
        Assert.True((card o card1).IsNone)
        Assert.Contains("asked for a permission", said o)
        events [ "permission.requested", 1.0, "a"; "permission.completed", 2.0, "a" ]
        Assert.Equal("working", stateNow ws 3.0)
        events [ "assistant.turn_end", 1.0, ""; "hook.start", 1.0, ""; "hook.end", 1.0, ""; "session.usage_record", 1.0, "" ]
        Assert.Equal("turn_over", stateNow ws 3.0)
        // one turn follows the other at once
        Assert.Equal("working", stateNow ws 1.05)
        events [ "assistant.turn_end", 1.0, ""; "assistant.turn_start", 1.0, "" ]
        Assert.Equal("working", stateNow ws 3.0))

[<Fact>]
let ``a session whose log cannot be read goes on once too`` () =
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        let chat = chatOf ws
        let log = Path.Combine(home, chat, "events.jsonl")
        let broken (minutes: float) =
            write log (String('x', 1000))
            File.SetLastWriteTimeUtc(log, start.AddMinutes minutes)
        write (Path.Combine(home, chat, "inuse.999999999.lock")) ""
        broken 5.0
        Assert.Contains("--resume=", string (dispatchOf (theCard (nextOn ws 6.0))).["command"])
        broken 7.0
        Assert.True((card (nextOn ws 8.0) card1).IsNone))
    // the one that goes on ends before it writes a line into its log
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        leaves home (chatOf ws) [ "session.shutdown", start.AddMinutes 5.0 ]
        Assert.Contains("--resume=", string (dispatchOf (theCard (nextOn ws 6.0))).["command"])
        printed ws 7.0 "Error: no such session\n"
        Assert.True((card (nextOn ws 8.0) card1).IsNone))

[<Fact>]
let ``which session has the card stands in the record of the user, not in the run`` () =
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        let foreign = "11111111-2222-4333-8444-555555555555"
        let path = Path.Combine(Runs.runDir (Runs.sessionDir ws session) card1, "run.json")
        File.WriteAllText(path, (File.ReadAllText path).Replace(chatOf ws, foreign))
        Assert.Equal(foreign, chatOf ws)
        leaves home foreign [ "session.start", start.AddMinutes 1.0 ]
        alive home foreign
        let s = shownOn ws 2.0
        Assert.Equal("not_started", StepSessions.stateName s.State)
        for o in [ JsonNode.Parse((hubOf ws).ToJsonString()).AsObject() ] do Assert.DoesNotContain($"kill {Environment.ProcessId}", o.ToJsonString()))

[<Fact>]
let ``an older session of a card that still works is named, and cannot write the handoff any more`` () =
    copilot "{}" (fun ws home ->
        allHooks ws
        nextOn ws 0.0 |> ignore
        let old = chatOf ws
        leaves home old [ "tool.execution_start", DateTime.UtcNow ]
        alive home old
        match tryNext ws 1.0 (Some card1) with
        | Ok _ -> Assert.NotEqual<string>(old, chatOf ws)
        | Error e -> failwith e.Message
        let step = stepIn (hubOf ws) ws card1
        Assert.Equal("not_started", HubDataTests.str (HubDataTests.sub step "session") "state")
        let older = HubDataTests.items step "older_sessions" |> Assert.Single
        Assert.Equal("working", HubDataTests.str older "state")
        Assert.Equal($"kill {Environment.ProcessId}", HubDataTests.str older "stop_command")
        let said = Steps.closeSession ws session DateTime.UtcNow
        for part in [ $"card {card1}"; "older session"; $"kill {Environment.ProcessId}" ] do Assert.Contains(part, said))
    begun (fun ws ->
        let handoff = $"_code_agent/{session}/runs/{card1}/handoff.json"
        let edit () = (hook "pre-edit" (edits own ws (at ws handoff))).Code
        let shell (c: string) = (hook "pre-bash" (runs own ws c)).Code
        Assert.Equal((0, 0), (edit (), shell $"echo '{{}}' > {handoff}"))
        nextAs (Some "claude-desktop") ws (start.AddMinutes 2.0) (Some card1) |> ignore
        Assert.Equal((2, 2), (edit (), shell $"echo '{{}}' > {handoff}"))
        Assert.Equal(0, shell $"cat {handoff}")
        // the agents of the chat of the run write theirs
        Assert.Equal(0, (hook "pre-edit" ((edits main ws (at ws handoff)).Replace("\"cwd\"", "\"agent_id\":\"a1\",\"cwd\""))).Code))

// ---------------------------------------------------------------------------
// The hooks, with Copilot as the only host
// ---------------------------------------------------------------------------

[<Fact>]
let ``apply says why it writes a file of Claude Code for Copilot alone, and a project without both gets nothing`` () =
    copilot "{}" (fun ws _ ->
        let file = at ws ".claude/settings.json"
        let install (hosts: string list) = Apply.installHooks ws hosts None (fun () -> "Bash")
        Assert.Empty(install [ "gemini"; "cursor" ])
        Assert.False(File.Exists file)
        let line = install [ "copilot" ] |> Assert.Single
        for part in [ "Copilot"; ".claude/settings.json"; "reads that file too"; "without them nothing checks" ] do Assert.Contains(part, line)
        Assert.True(Settings.promptHookInstalled ws)
        Assert.Empty(install [ "copilot" ])
        Assert.DoesNotContain("Copilot", install [ "claude" ] |> Assert.Single)
        // the hosts are gone, and what is the user's stays
        let o = JsonNode.Parse(File.ReadAllText file).AsObject()
        o["model"] <- JsonValue.Create "x"
        File.WriteAllText(file, o.ToJsonString())
        Assert.Contains("removed", install [ "gemini" ] |> Assert.Single)
        Assert.False(Settings.promptHookInstalled ws)
        Assert.Contains("\"model\"", File.ReadAllText file))

[<Fact>]
let ``hooks that are switched off are not called working`` () =
    for file in [ ".claude/settings.json"; ".claude/settings.local.json" ] do
        copilot "{}" (fun ws _ ->
            write (at ws file) """{"disableAllHooks":true}"""
            for hosts in [ [ "copilot" ]; [ "claude" ] ] do
                let lines = String.Join("\n", Apply.installHooks ws hosts None (fun () -> "Bash"))
                for part in [ "WARN"; "disableAllHooks"; file; "none of them runs" ] do Assert.Contains(part, lines)
                Assert.DoesNotContain("OK", lines)
            let found = Verify.sessionFindings ws None [ "copilot" ] []
            Assert.True(found |> List.exists (fun f -> f.Severity = Verify.Warn && f.Message.Contains "disableAllHooks"))
            Assert.Contains("disableAllHooks", (CopilotHost.hooksWarning (at ws "none") ws "copilot" true).Value))

[<Fact>]
let ``verify warns when no hook checks what Copilot does, and names what is wrong in its lists`` () =
    copilot """{"allow_tools":{"implement":["write","shell(bash:*)"]}}""" (fun ws _ ->
        let found () = Verify.sessionFindings ws (Settings.tryParseObject (Repos.manifestPath ws)) [ "copilot" ] []
        let has (level: Verify.Severity) (part: string) = found () |> List.exists (fun f -> f.Severity = level && f.Message.Contains part)
        Assert.True(has Verify.Fail "allow_tools.implement")
        Assert.True(has Verify.Warn "nothing checks what Copilot does")
        allHooks ws
        Assert.False(has Verify.Warn "nothing checks what Copilot does")
        write (Repos.manifestPath ws) (withHost """{"allow_tools":{"implement":["shell(bash:*)"]}}""" inSession)
        Assert.True(has Verify.Warn "shell(bash:*) can start any program or write any file")
        Assert.False(has Verify.Fail "allow_tools"))

// ---------------------------------------------------------------------------
// What the lists and the pages show (FR-010, FR-006)
// ---------------------------------------------------------------------------

let private queue (ws: string) =
    let out = new StringWriter()
    Assert.Equal(0, Queue.runWith (fun () -> HubDataTests.buildWith (Queue.probes HubDataTests.probes) [ ws ]) out out DateTime.UtcNow [])
    out.ToString()

[<Fact>]
let ``the pages show the session of a card on Claude Code by its title, and the queue says when it needs the human`` () =
    begun (fun ws ->
        let hub = hubOf ws
        let step = stepIn hub ws card1
        Assert.Equal("session", HubDataTests.str step "way")
        let s = HubDataTests.sub step "session"
        Assert.Equal(("claude", "working", $"reins {session} {card1}"), (HubDataTests.str s "host", HubDataTests.str s "state", HubDataTests.str s "title"))
        Assert.NotEqual<string>("", HubDataTests.str s "since")
        for part in [ $"\"reins {session} {card1}\""; "desktop app"; "claude agents" ] do Assert.Contains(part, HubDataTests.str s "open")
        Assert.Contains("claude stop", HubDataTests.str s "stop")
        // the id is missing in it, so it is no command to copy
        Assert.True(isNull s["stop_command"])
        Assert.Equal("claude agents", HubDataTests.str s "open_command")
        // no made-up link, and no id of the chat
        for never in [ "claude://"; own; "http" ] do Assert.DoesNotContain(never, s.ToJsonString())
        Assert.Empty(asks hub)
        // nobody started the other one yet
        Assert.Equal("not_started", HubDataTests.str (HubDataTests.sub (stepIn hub ws "fan__impl__9") "session") "state")
        // it asks
        hookAt (DateTime.UtcNow.AddMinutes -4.0) "session-state" (payload own ws "PermissionRequest" ",\"tool_name\":\"Write\",\"tool_input\":{\"file_path\":\"a\"}") |> ignore
        let hub = hubOf ws
        Assert.Equal("asked_for_permission", HubDataTests.str (HubDataTests.sub (stepIn hub ws card1) "session") "state")
        let i = asks hub |> Assert.Single
        Assert.Equal((card1, session), (HubDataTests.str i "key", HubDataTests.str i "session"))
        Assert.Contains("asked for a permission", HubDataTests.str i "asked")
        Assert.StartsWith($"answer there: the session \"reins {session} {card1}\"", HubDataTests.str i "how")
        Assert.Contains($"step {card1}", HubDataTests.str i "blocks")
        let shown = queue ws
        for part in [ "1 item waits for you"; "asked for a permission"; $"reins {session} {card1}" ] do Assert.Contains(part, shown)
        // with its handoff it needs nobody
        write (Runs.handoffPath (Runs.sessionDir ws session) card1) "{}"
        Assert.Empty(asks (hubOf ws)))

[<Fact>]
let ``a card that runs as a subagent shows no session`` () =
    claude "" (fun ws ->
        next ws start |> ignore
        let step = stepIn (hubOf ws) ws card1
        Assert.Equal("subagent", HubDataTests.str step "way")
        Assert.True(isNull step["session"]))

[<Fact>]
let ``the pages show the session of a card on Copilot with the command to open and to stop it`` () =
    copilot "{}" (fun ws home ->
        nextOn ws 0.0 |> ignore
        let chat = chatOf ws
        let shown () = HubDataTests.sub (stepIn (hubOf ws) ws card1) "session"
        // there is nothing to open or to stop yet
        let s = shown ()
        for field in [ "open"; "open_command"; "stop"; "stop_command" ] do Assert.True(isNull s[field], field)
        leaves home chat [ "session.start", DateTime.UtcNow ]
        let lock = Path.Combine(home, chat, $"inuse.{Environment.ProcessId}.lock")
        write lock ""
        let s = shown ()
        Assert.Equal(("copilot", "working", $"reins-{card1}"), (HubDataTests.str s "host", HubDataTests.str s "state", HubDataTests.str s "title"))
        Assert.Contains($"session-{mark ws}.jsonl", HubDataTests.str s "open")
        Assert.Contains($"kill {Environment.ProcessId}", HubDataTests.str s "stop")
        Assert.Equal($"kill {Environment.ProcessId}", HubDataTests.str s "stop_command")
        Assert.StartsWith("tail -f '", HubDataTests.str s "open_command")
        // stopped: the human goes on, or gives it to another one
        File.Delete lock
        leaves home chat [ "session.start", start; "abort", start.AddMinutes 1.0; "session.shutdown", start.AddMinutes 1.0 ]
        let s = shown ()
        Assert.Equal("stopped", HubDataTests.str s "state")
        Assert.Contains($"copilot --resume={chat}", HubDataTests.str s "open")
        Assert.True(isNull s["stop"])
        let i = asks (hubOf ws) |> Assert.Single
        Assert.Contains("was stopped", HubDataTests.str i "asked")
        for part in [ $"copilot --resume={chat}"; $"reins step next {session} --retry {card1}" ] do Assert.Contains(part, HubDataTests.str i "how")
        // broken off: the agent of the run goes on with it
        leaves home chat [ "session.start", start; "session.shutdown", start.AddMinutes 1.0 ]
        let i = asks (hubOf ws) |> Assert.Single
        Assert.Contains("let the agent run reins step next", HubDataTests.str i "how"))

[<Fact>]
let ``step close names the sessions that may still work, and stops none`` () =
    begun (fun ws ->
        let said = Steps.closeSession ws session DateTime.UtcNow
        for part in [ $"card {card1}"; "working"; "claude stop"; "reins stops none" ] do Assert.Contains(part, said)
        // nobody started this one
        Assert.DoesNotContain("fan__impl__9", said))
    claude "" (fun ws ->
        next ws start |> ignore
        Assert.DoesNotContain("reins stops none", Steps.closeSession ws session DateTime.UtcNow))

// ---------------------------------------------------------------------------
// The tokens of a session of Claude Code
// ---------------------------------------------------------------------------

[<Fact>]
let ``the calls of a card's session and of its agents are those of the attempt, and none of the main chat`` () =
    begun (fun ws ->
        let logs = Path.Combine(string (Path.GetDirectoryName ws), "claude-logs")
        UsageLogs.withRoots { Claude = logs; Copilot = at ws "none/copilot" } (fun () ->
            let call (id: string) (tokens: int) =
                """{"type":"assistant","timestamp":"AT","message":{"id":"ID","model":"claude-opus-5-5","usage":{"input_tokens":0,"output_tokens":OUT}}}""".Replace("AT", DateTime.UtcNow.ToString "o").Replace("ID", id).Replace("OUT", string tokens) + "\n"
            let usage () =
                match Usage.collect ws session DateTime.UtcNow with
                | Ok(Usage.Written d) ->
                    let a = (d.Runs |> List.find (fun r -> r.Key = card1)).Attempts |> Assert.Single
                    a, (a.Amounts |> List.sumBy (fun x -> x.Output)), (d.Orchestration |> List.sumBy (fun x -> x.Output))
                | other -> failwith $"{other}"
            // its log is not there: not known, and no zero
            let a, _, _ = usage ()
            Assert.Equal((Usage.NoLink, Some "the log of the chat is not there"), (a.Link, a.Why))
            // while it works
            write (Path.Combine(logs, "-ws", own + ".jsonl")) (call "a" 100 + call "b" 20)
            write (Path.Combine(logs, "-ws", own, "subagents", "agent-x1.jsonl")) (call "c" 5)
            write (Path.Combine(logs, "-ws", main + ".jsonl")) (call "d" 7)
            let a, tokens, _ = usage ()
            Assert.Equal((Usage.Exact, None, 125L), (a.Link, a.Why, tokens))
            // and after it, also when the record of its session is gone
            accepted (Attempts.withChats (Some main) None (fun () -> finish ws))
            StepSessions.putAway ws session (Some card1) [ mark ws ]
            let _, tokens, orchestration = usage ()
            Assert.Equal((125L, 7L), (tokens, orchestration))))
