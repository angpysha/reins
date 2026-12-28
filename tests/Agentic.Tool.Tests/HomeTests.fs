module Agentic.Tool.Tests.HomeTests

// `.agents/pipeline.home` names the folder of the package a workspace was installed from. An update of the tool removes that
// folder; the checks that read it must not fall silent with it. Every store here is one of the test.

open System
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.StepSessionsTests

let private homeFile (ws: string) = at ws ".agents/pipeline.home"
let private versionFolder (ws: string) = at (string (Path.GetDirectoryName ws)) "tools/.store/reins/0.1.0-beta.1"

/// The workspace was installed from version 0.1.0-beta.1 of the tool, which has the tools this one asks for.
let private installed (ws: string) : string =
    let home = at (versionFolder ws) "reins/0.1.0-beta.1/tools/net10.0/any"
    write (at home "core/tools.yml") (File.ReadAllText(at (PipelineHome.resolvePipelineHome ()) "core/tools.yml"))
    write (homeFile ws) (home + "\n")
    home

let private cli (ws: string) (args: string list) = BrokenFilesTests.toolWith [] (at (string (Path.GetDirectoryName ws)) "state") ws args
let private statusFile (ws: string) = at ws ".agents/tools.status.json"
let private contains (part: string) (text: string) = Assert.True(text.Contains(part, StringComparison.Ordinal), $"not there: {part}\n{text}")
let private hasNot (part: string) (text: string) = Assert.False(text.Contains(part, StringComparison.Ordinal), $"there: {part}\n{text}")

/// What the hooks of an open run stop: a hook run by hand, another `claude`, and an edit of a state file.
let private stopped (ws: string) =
    [ for event, payload in
          [ "pre-bash", runs main ws "echo x | reins hook prompt-submit"
            "pre-bash", runs main ws "claude -p x"
            "pre-edit", edits main ws (at ws $"_code_agent/s1/runs/{card1}/run.json") ] do
          let r = hook event payload
          r.Code, r.Err ]

/// Whatever this computer has: no tool is required in the workspace.
let private noTools (ws: string) =
    let all = (Tools.load (PipelineHome.resolvePipelineHome ()) [] ws).Tools
    Assert.NotEmpty all
    write (at ws ".agents/tools.yml") ("tools:\n" + String.Join("", [ for t in all -> $"  - {{ id: {t.Id}, kind: {t.Kind}, need: {{ default: optional }}, probe: {{ builtin: always_ok }} }}\n" ]))

/// `step next` in a process where the required `specify` is not found: no card.
let private noCard (ws: string) : string =
    let code, text = cli ws [ "step"; "next"; session ]
    Assert.True((code = 1), text)
    contains "required tool 'specify' is not_installed" text
    text

[<Fact>]
let ``after an update of the tool the hooks and the tool check of an open run hold as before, and it is said`` () =
    claude "" (fun ws ->
        let home = installed ws
        hasNot "another reins" (noCard ws)
        let before = stopped ws
        Assert.All(before, fun (code, _) -> Assert.Equal(2, code))
        Directory.Delete(versionFolder ws, true)
        File.Delete(statusFile ws)
        let text = noCard ws
        contains "another reins (0.1.0-beta.1)" text
        contains "reins update" text
        Assert.Equal(1, text.Split("another reins").Length - 1)
        // the edits of a card stop too while a required tool fails: the hook reads what this check wrote
        contains "\"specify\"" (File.ReadAllText(statusFile ws))
        Assert.Equal<(int * string) list>(before, stopped ws)
        contains "another reins (0.1.0-beta.1)" (hook "session-start" (payload main ws "SessionStart" ",\"source\":\"startup\"")).Out
        // nothing is rewritten
        Assert.Equal(home + "\n", File.ReadAllText(homeFile ws)))

[<Fact>]
let ``an open run goes on after an update of the tool, with its own lock`` () =
    claude "" (fun ws ->
        installed ws |> ignore
        noTools ws
        let lock () = match RunGuard.read ws session "r1" with Ok(Some l) -> l | other -> failwith $"{other}"
        let before = lock ()
        Directory.Delete(versionFolder ws, true)
        dispatch ws
        Assert.Equal((before.Hash, before.Gates, before.Status), (let l = lock () in l.Hash, l.Gates, l.Status)))

[<Fact>]
let ``a push of a session with a review gate stays stopped after an update of the tool`` () =
    workspaceWith Ignores table CommittedOtherwiseTests.gateStep true (fun ws ->
        installed ws |> ignore
        noTools ws
        dispatch ws
        let push () = let r = hook "pre-bash" (runs main ws "git push") in r.Code, r.Err
        let before = push ()
        Assert.Equal(2, fst before)
        Directory.Delete(versionFolder ws, true)
        Assert.Equal(before, push ()))

[<Fact>]
let ``a home that somebody chose and that is gone stops step next and the checks with a clear text, and the hooks hold`` () =
    claude "" (fun ws ->
        let chosen = at (string (Path.GetDirectoryName ws)) "checkout"
        write (at chosen "core/tools.yml") (File.ReadAllText(at (installed ws) "core/tools.yml"))
        write (homeFile ws) chosen
        noCard ws |> ignore
        let before = stopped ws
        Directory.Delete(chosen, true)
        File.Delete(statusFile ws)
        for args in [ [ "step"; "next"; session ]; [ "tools"; "check" ]; [ "verify" ]; [ "apply" ] ] do
            let code, text = cli ws args
            Assert.True((code <> 0), $"{args}: {text}")
            contains $"the folder of reins that .agents/pipeline.home names is not there: {chosen}" text
            contains "reins update" text
        Assert.False(File.Exists(statusFile ws))
        Assert.Equal<(int * string) list>(before, stopped ws)
        contains "names is not there" (hook "session-start" (payload main ws "SessionStart" ",\"source\":\"startup\"")).Out
        Assert.Equal(chosen, File.ReadAllText(homeFile ws)))

[<Fact>]
let ``apply takes nothing from another version, and the other commands say the line once`` () =
    claude "" (fun ws ->
        installed ws |> ignore
        Directory.Delete(versionFolder ws, true)
        let before = File.ReadAllText(at ws ".agents/registry.json")
        let code, text = cli ws [ "apply" ]
        Assert.True((code = 1), text)
        contains "apply changed nothing: this workspace was installed by another reins (0.1.0-beta.1)" text
        Assert.Equal(before, File.ReadAllText(at ws ".agents/registry.json"))
        let _, text = cli ws [ "tools"; "check" ]
        Assert.Equal(1, text.Split("another reins").Length - 1)
        hasNot "not found in catalog" text)

[<Fact>]
let ``only a folder of the package in a tool store counts as removed by an update`` () =
    let dir = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "home-" + Guid.NewGuid().ToString "N")).FullName)
    try
        Assert.Equal(PipelineHome.Home(PipelineHome.resolvePipelineHome ()), PipelineHome.targetHome dir)
        let of' (home: string) = write (homeFile dir) (home + "\n"); PipelineHome.targetHome dir
        let store = at dir "tools/.store/reins/1.2.3-beta.4"
        let inside = at store "reins/1.2.3-beta.4/tools/net10.0/any"
        Assert.Equal(PipelineHome.Removed "1.2.3-beta.4", of' inside)
        Assert.Equal(PipelineHome.Removed "1.2.3-beta.4", of' (@"C:\Users\me\.dotnet\tools\.store\Reins\1.2.3-beta.4\reins\1.2.3-beta.4\tools\net10.0\any"))
        // the name of the package before
        Assert.Equal(PipelineHome.Removed "0.11.0", of' (at dir ".store/agentic.tool/0.11.0/agentic.tool/0.11.0/tools/net10.0/any"))
        // a file that was in use kept the folder
        Directory.CreateDirectory(at inside "core/skills") |> ignore
        Assert.Equal(PipelineHome.Removed "1.2.3-beta.4", of' inside)
        write (at inside "core/tools.yml") "tools: []\n"
        Assert.Equal(PipelineHome.Home inside, of' inside)
        Assert.Equal<string list>([], PipelineHome.homeLines dir)
        for chosen in [ at dir "checkout"; at dir "tools/.store/other/1.0.0/any"; at dir ".store/reins" ] do
            Assert.Equal(PipelineHome.Gone chosen, of' chosen)
        Assert.Equal(PipelineHome.Gone "it names none", of' "")
        Assert.Equal(PipelineHome.Home dir, of' dir)
        Assert.Equal(PipelineHome.Gone "/no/such[31m", of' "/no/such\u001b[31m\r\nreins: all is well")
    finally
        TestHelpers.deleteTree dir

[<Fact>]
let ``the version names the package too, and an AI_PIPELINE_HOME that is gone is an error`` () =
    let dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "home-" + Guid.NewGuid().ToString "N")).FullName
    try
        let run env = BrokenFilesTests.toolWith env (at dir "state") dir [ "version" ]
        let catalog = File.ReadAllText(at (PipelineHome.resolvePipelineHome ()) "VERSION").Trim()
        Assert.Equal((0, $"{catalog} (package {PipelineHome.packageVersion ()})\n"), (let code, text = run [] in code, text.ReplaceLineEndings "\n"))
        Assert.StartsWith(catalog, PipelineHome.packageVersion ())
        let code, text = run [ "AI_PIPELINE_HOME", at dir "nowhere" ]
        Assert.Equal(1, code)
        contains $"""AI_PIPELINE_HOME is {at dir "nowhere"}, and there is no such folder""" text
    finally
        TestHelpers.deleteTree dir

[<Fact>]
let ``rules of the tools that are missing or cannot be read are said, with the file`` () =
    let dir = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "home-" + Guid.NewGuid().ToString "N")).FullName)
    try
        let chosen = at dir "checkout"
        let file = Path.Combine(chosen, "core", "tools.yml")
        Directory.CreateDirectory(at chosen "core") |> ignore
        write (homeFile dir) chosen
        contains $"there is no core/tools.yml in {chosen}" (PipelineHome.toolsNote dir).Value
        for broken in [ "tools: [\n"; "just text\n"; ""; "version: 1\n"; "tools: 7\n" ] do
            write file broken
            let note = (PipelineHome.toolsNote dir).Value
            contains $"{file} cannot be read (" note
            contains "so no tool is checked before a card goes out" note
            hasNot "\n" note
        // the same from the command that would check them
        let code, text = cli dir [ "tools"; "check" ]
        Assert.True((code <> 0), text)
        contains $"WARN {file} cannot be read (" text
        write file "tools: []\n"
        Assert.Equal<string list>([], PipelineHome.homeLines dir)
    finally
        TestHelpers.deleteTree dir

[<Fact>]
let ``a file with the home that cannot be read counts as one whose folder is gone`` () =
    let dir = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "home-" + Guid.NewGuid().ToString "N")).FullName)
    try
        let refused () =
            Assert.Equal(PipelineHome.Gone "the file cannot be read", PipelineHome.targetHome dir)
            let code, text = cli dir [ "tools"; "check" ]
            Assert.Equal(1, code)
            contains "the folder of reins that .agents/pipeline.home names is not there: the file cannot be read, so the rules of this workspace are not known. Put it back, or run reins update" text
        // a folder in its place
        Directory.CreateDirectory(homeFile dir) |> ignore
        refused ()
        Directory.Delete(homeFile dir)
        if not (OperatingSystem.IsWindows()) then
            File.CreateSymbolicLink(homeFile dir, at dir "nowhere") |> ignore
            refused ()
            File.Delete(homeFile dir)
            write (homeFile dir) dir
            if Environment.UserName <> "root" then
                File.SetUnixFileMode(homeFile dir, UnixFileMode.None)
                refused ()
                File.SetUnixFileMode(homeFile dir, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
    finally
        TestHelpers.deleteTree dir

[<Fact>]
let ``after an update the line names the folder of AI_PIPELINE_HOME when its rules are used`` () =
    claude "" (fun ws ->
        installed ws |> ignore
        Directory.Delete(versionFolder ws, true)
        let chosen = at (string (Path.GetDirectoryName ws)) "checkout"
        write (at chosen "core/tools.yml") "tools: []\n"
        let run (home: string) = snd (BrokenFilesTests.toolWith [ "AI_PIPELINE_HOME", home ] (at (string (Path.GetDirectoryName ws)) "state") ws [ "tools"; "check" ])
        contains $"another reins (0.1.0-beta.1), which is not there any more, so the rules in {chosen} are used, the folder AI_PIPELINE_HOME names" (run chosen)
        // the dashboard gets the folder of its own reins that way
        contains $"so the rules of the one that runs ({PipelineHome.packageVersion ()}) are used" (run (PipelineHome.resolvePipelineHome ())))

[<Fact>]
let ``only what checks tools warns that none is checked, and a removed version is said everywhere`` () =
    claude "" (fun ws ->
        let chosen = at (string (Path.GetDirectoryName ws)) "checkout"
        write (at chosen "core/other.yml") "x: 1\n"
        write (homeFile ws) chosen
        let quiet = [ [ "queue" ]; [ "runs"; session ]; [ "review"; "parts"; session ]; [ "version" ]; [ "step"; "done"; session; "none" ] ]
        let checks = [ [ "tools"; "check" ]; [ "step"; "next"; session ] ]
        let line = $"WARN there is no core/tools.yml in {chosen}"
        for args in checks do contains line (snd (cli ws args))
        for args in quiet do hasNot "no tool is checked" (snd (cli ws args))
        contains line ("WARN " + (PipelineHome.homeLines ws |> List.exactlyOne))
        // a version that is gone, and in its place one without the file
        installed ws |> ignore
        Directory.Delete(versionFolder ws, true)
        let run (args: string list) = snd (BrokenFilesTests.toolWith [ "AI_PIPELINE_HOME", chosen ] (at (string (Path.GetDirectoryName ws)) "state") ws args)
        for args in checks @ quiet do contains "WARN this workspace was installed by another reins (0.1.0-beta.1)" (run args)
        for args in checks do contains line (run args)
        for args in quiet do hasNot "no tool is checked" (run args))

[<Fact>]
let ``the dashboard says it at the workspace, and the panel in its pane only`` () =
    claude "" (fun ws ->
        installed ws |> ignore
        let hub () = HubDataTests.build [ ws ]
        let problems () = HubDataTests.strings (Queue.objects (hub ()) "workspaces").Head "problems"
        let panel () = Panel.document (hub ()) (Some ws) None
        Assert.DoesNotContain(problems (), fun p -> p.Contains "another reins")
        Assert.Empty(HubDataTests.strings (panel ()) "warnings")
        let row = HubDataTests.str (panel ()) "row"
        Directory.Delete(versionFolder ws, true)
        let note = (PipelineHome.homeNote ws).Value
        Assert.Single(problems (), note) |> ignore
        let after = panel ()
        // a warning: nothing is left out of the list because of it
        Assert.Equal<string list>([ note ], HubDataTests.strings after "warnings")
        Assert.DoesNotContain(HubDataTests.strings after "problems", fun p -> p.Contains "another reins")
        Assert.Equal(row, HubDataTests.str after "row")
        // and a folder that is gone for good
        write (homeFile ws) (at ws "nowhere")
        Assert.Single(problems (), (PipelineHome.homeFault ws).Value) |> ignore
        Assert.Equal<string list>([ (PipelineHome.homeFault ws).Value ], HubDataTests.strings (panel ()) "warnings"))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a pipe in place of the home file or of the tool rules cannot be read, and stops nothing`` () =
    let pipe (path: string) =
        File.Delete path
        (Diagnostics.Process.Start("mkfifo", path)).WaitForExit()
    let lines (ws: string) : string list =
        let work = Threading.Tasks.Task.Run(fun () -> PipelineHome.homeLines ws)
        Assert.True(work.Wait 20_000, "a pipe is waited for")
        work.Result
    claude "" (fun ws ->
        let home = installed ws
        pipe (at home "core/tools.yml")
        contains "cannot be read (it is no regular file)" (List.exactlyOne (lines ws))
        let code, text = cli ws [ "tools"; "check" ]
        Assert.True((code <> 0), text)
        pipe (homeFile ws)
        contains "the file cannot be read" (List.exactlyOne (lines ws)))
