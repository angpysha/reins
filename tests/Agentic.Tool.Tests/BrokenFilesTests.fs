module Agentic.Tool.Tests.BrokenFilesTests

// A JSON file that is there and cannot be read is not the same as none: who writes it back would lose what it holds, and a
// step that takes it for missing gives a card more than it has.

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.StepSessionsTests

/// The two ways a file breaks: a key given twice (any JSON reader but ours may take it), and a text that is no JSON.
let private breaks: (string * (string -> string)) list =
    [ "is given twice", fun text -> "{\n  \"note\": 1,\n  \"note\": 2," + text.TrimStart().Substring 1
      "line ", fun text -> text.TrimEnd().Substring(0, text.TrimEnd().Length - 1) ]

/// Every file below `root` with a hash of what is in it. Git's own files change with every look.
let private filesOf (root: string) : Map<string, string> =
    Directory.GetFiles(root, "*", SearchOption.AllDirectories)
    |> Array.map (fun f -> Path.GetRelativePath(root, f).Replace('\\', '/'), f)
    |> Array.filter (fun (rel, _) -> not (("/" + rel).Contains "/.git/") && not (rel.EndsWith ".lock"))
    |> Array.map (fun (rel, f) -> rel, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f)))
    |> Map.ofArray

/// The built tool in a process of its own, with a state folder and a home of its own, and what else `env` sets. No `claude` can be
/// found.
let toolWith (env: (string * string) list) (state: string) (folder: string) (args: string list) : int * string =
    let host = match Environment.ProcessPath |> Option.ofObj with Some p when Path.GetFileNameWithoutExtension p = "dotnet" -> p | _ -> (Tools.resolveExecutable "dotnet").Value
    let psi = ProcessStartInfo(host, WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true)
    for a in Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll") :: args do psi.ArgumentList.Add a
    let home = Directory.CreateDirectory(Path.Combine(state, "home")).FullName
    let git = (Tools.resolveExecutable "git").Value |> Path.GetDirectoryName |> string
    let path = if OperatingSystem.IsWindows() then git else String.Join(":", [ git; "/usr/bin"; "/bin" ])
    for k, v in
        [ "AGENTIC_PIPELINE_HOME", state; "HOME", home; "USERPROFILE", home; "CLAUDE_CONFIG_DIR", Path.Combine(home, ".claude"); "COPILOT_HOME", Path.Combine(home, ".copilot")
          "PATH", path ] @ env do
        psi.Environment[k] <- v
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, out + err.Result

let private tool = toolWith []

module private SafeWrite =
    let replace (path: string) (text: string) = PathSafety.SafeFile.Replace(path, text)

[<Fact>]
let ``a file that cannot be read is told from none, with the place in it`` () =
    let dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "broken-" + Guid.NewGuid().ToString "N")).FullName
    try
        let fault (text: string) =
            write (at dir "x.json") text
            Assert.True((Settings.tryParseObject (at dir "x.json")).IsNone)
            Settings.fault dir "x.json"
        Assert.Equal(None, Settings.fault dir "x.json")
        for text, why in
            [ "{\"a\":1,\n \"b\":{\"c\":1,\n\"d\":[{\"c\":2}],\n \"c\":2}}", "line 4: the key \"c\" is given twice in one object"
              "{\"a\":1,\"\\u0061\":2}", "line 1: the key \"a\" is given twice in one object"
              "// é\n{\"é\":1,\n// more\n\"\\u001b[31m\":1,\"\\u001b[31m\":2}", "line 4: the key \"[31m\" is given twice in one object"
              "{\n \"a\":1,\n \"b\" 2}", "line 3: "
              "", "it is empty"
              " \n", "it is empty"
              "[1]", "it holds no JSON object"
              "null", "it holds no JSON object" ] do
            match fault text with
            | Some f -> Assert.StartsWith($"x.json cannot be read ({why}", f)
            | None -> failwith $"read: {text}"
        write (at dir "x.json") "// a note\n{\"a\":{\"x\":1},\"b\":[{\"x\":1},{\"x\":2}],}"
        Assert.Equal(None, Settings.fault dir "x.json")
        Assert.True((Settings.tryParseObject (at dir "x.json")).IsSome)
    finally
        TestHelpers.deleteTree dir

[<Fact>]
let ``a manifest that cannot be read is a problem of the repo table that blocks, not a workspace without repos`` () =
    workspaceWith Ignores table "" true (fun ws ->
        let sound = File.ReadAllText(Repos.manifestPath ws)
        for why, broken in breaks do
            write (Repos.manifestPath ws) (broken sound)
            let t = Repos.read ws
            Assert.Empty t.Repos
            let p = Assert.Single t.Problems
            Assert.True(p.Blocks, p.Message)
            Assert.Contains("pipeline.manifest.json cannot be read (", p.Message)
            Assert.Contains(why, p.Message)
            Assert.Contains(Verify.repoFindings ws, fun f -> f.Severity = Verify.Fail && f.Message.Contains "pipeline.manifest.json cannot be read")
            Assert.True((Worktree.copiesFolder ws).IsError)
        File.Delete(Repos.manifestPath ws)
        Assert.Empty((Repos.read ws).Problems))

/// What `step next` and `step done` go by, as files of the workspace.
let private stepFiles =
    let sdir = $"_code_agent/{session}"
    [ "pipeline.manifest.json"; ".agents/registry.json"; sdir + "/state.json"; sdir + "/overrides.json"; sdir + $"/runs/{card1}/card.json"; sdir + $"/runs/{card1}/run.json"
      ".specify/workflows/runs/r1/state.json"; ".specify/workflows/runs/r1/inputs.json" ]

[<Fact>]
let ``step next and step done stop at a file they cannot read, name it, and go on when it is right again`` () =
    for file in stepFiles do
        claude "" (fun ws ->
            let path = at ws file
            if file.EndsWith "overrides.json" || file.EndsWith "inputs.json" then write path "{}\n"
            dispatch ws
            let sound = File.ReadAllBytes path
            write (Runs.handoffPath (Runs.sessionDir ws session) card1) """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}"""
            for why, broken in breaks do
                // what a card without the table could do unseen
                write path (broken (File.ReadAllText path))
                write (at ws "apps/web/src/other.txt") "x"
                let before = filesOf ws
                let step (name: string) (text: string) =
                    Assert.Contains($"{file} cannot be read (", text)
                    Assert.Contains(why, text)
                    let changed = filesOf ws |> Map.filter (fun f h -> before.TryFind f <> Some h) |> Map.keys |> List.ofSeq
                    Assert.True(changed.IsEmpty && (filesOf ws).Count = before.Count, $"{name} with {file}: {changed}")
                match nextOf ws None false with
                | Error e -> step "next" e
                | Ok keys -> failwith $"{file} ({why}): cards {keys}"
                match (try Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = card1; Verdict = None } DateTime.UtcNow with e -> failwith $"{file} ({why}): {e}") with
                | Error e -> step "done" e.Message
                | Ok r -> failwith $"{file} ({why}): {r}"
                File.Delete(at ws "apps/web/src/other.txt")
                File.WriteAllBytes(path, sound)
            Assert.True((nextOf ws None false).IsOk)
            let r = finish ws
            Assert.True((r.State = "closed"), $"{file}: {r}"))

[<Fact>]
let ``an override is not written over a file that cannot be read`` () =
    claude "" (fun ws ->
        write (at ws ".agents/pipeline.home") (PipelineHome.resolvePipelineHome ())
        let path = Path.Combine(Runs.sessionDir ws session, "overrides.json")
        for why, broken in breaks do
            write path (broken "{\"pending\":[{\"tool\":\"serena\",\"reason\":\"by the human\",\"at\":\"2026-12-26T10:00:00Z\"}]}")
            let before = File.ReadAllText path
            match Steps.addOverride ws session "serena" "a reason" DateTime.UtcNow with
            | Error e -> Assert.Contains(why, e.Message)
            | Ok _ -> failwith "written"
            Assert.Equal(before, File.ReadAllText path))

[<Fact>]
let ``step next, step done and verify name a settings file with hooks that cannot be read`` () =
    claude "" (fun ws ->
        dispatch ws
        for file in [ ".claude/settings.json"; ".claude/settings.local.json" ] do
            let path = at ws file
            let sound = if File.Exists path then File.ReadAllText path else "{\"permissions\":{\"allow\":[\"Bash(ls)\"]}}"
            for why, broken in breaks do
                write path (broken sound)
                let before = File.ReadAllText path
                for args in [ [ "step"; "next"; session ]; [ "step"; "done"; session; card1 ]; [ "verify" ] ] do
                    let _, text = tool (Path.Combine(string (Path.GetDirectoryName ws), "state")) ws args
                    Assert.Contains($"{file} cannot be read (", text)
                    Assert.Contains(why, text)
                    Assert.Equal(before, File.ReadAllText path)
            write path sound)

[<Fact>]
let ``no run starts while it is not known whether the hooks are there`` () =
    claude "" (fun ws ->
        let path = at ws ".claude/settings.json"
        Assert.Equal(None, Steps.hooksRefusal ws "claude")
        write path ((snd breaks.Head) (File.ReadAllText path))
        Assert.Contains(".claude/settings.json cannot be read (", (Steps.hooksRefusal ws "claude").Value))

[<Fact>]
let ``apply and update stop before the first write at a file they would write back`` () =
    let top = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "broken-" + Guid.NewGuid().ToString "N")).FullName)
    let ws, state = Path.Combine(top, "ws"), Path.Combine(top, "state")
    try
        write (at ws "pipeline.manifest.json") """{"host":"claude","hosts":["claude"],"project":{"name":"shop"},"workspace":{"repos":[]},"mine":{"kept":true}}"""
        write (at ws ".agents/pipeline.home") (PipelineHome.resolvePipelineHome ())
        write (at ws ".claude/settings.json") "{\"permissions\":{\"allow\":[\"Bash(ls)\"]}}"
        write (at ws ".claude/settings.local.json") "{\"permissions\":{\"allow\":[\"Bash(cat)\"]}}"
        write (at ws SpecKitBackup.stateFile) "{\"backup\":\".agents/.backup/20261226T100000Z\"}"
        // the state of a session is not theirs: it stays as it is
        write (at ws "_code_agent/s1/state.json") "{\"flow\":1,\"flow\":2}"
        let code, text = tool state ws [ "recommend"; "--packs"; "dotnet-minimal"; "--hosts"; "claude"; "--tracker"; "none"; "--test"; "true"; "--build"; "true" ]
        Assert.True((code = 0), text)
        for file in [ "pipeline.manifest.json"; ".claude/settings.json"; ".claude/settings.local.json"; ".agents/pipeline.recommendation.json"; SpecKitBackup.stateFile ] do
            let sound = File.ReadAllText(at ws file)
            for why, broken in breaks do
                write (at ws file) (broken sound)
                let before = filesOf ws
                for args in [ [ "apply" ]; [ "apply"; "--preserve-user" ]; [ "update" ] ] do
                    let code, text = tool state ws args
                    let named = $"{args} with {file}: {text}"
                    let changed = filesOf ws |> Map.filter (fun f h -> before.TryFind f <> Some h) |> Map.keys |> List.ofSeq
                    Assert.True(changed.IsEmpty && (filesOf ws).Count = before.Count, $"written: {changed}. {named}")
                    Assert.True((code = 1), named)
                    Assert.True(text.Contains $"{args.Head} stopped before any change" && text.Contains $"{file} cannot be read (" && text.Contains why, named)
            write (at ws file) sound
        // the file that says which runs are older than agent steps lies in the per-user state
        let marker = Registry.withStateDirectory state (fun () -> RunGuard.markerPath ws)
        write marker "{\"version\":1,"
        let before = filesOf ws
        for args in [ [ "apply" ]; [ "update" ] ] do
            let code, text = tool state ws args
            let changed = filesOf ws |> Map.filter (fun f h -> before.TryFind f <> Some h) |> Map.keys |> List.ofSeq
            Assert.True((changed.IsEmpty && (filesOf ws).Count = before.Count), $"written: {changed}. {args}: {text}")
            Assert.True((code = 1 && text.Contains $"{args.Head} stopped before any change" && text.Contains $"{marker} cannot be read ("), $"{args}: {text}")
        File.Delete marker
        // install would write a manifest of its own over it
        let sound = File.ReadAllText(at ws "pipeline.manifest.json")
        write (at ws "pipeline.manifest.json") ((snd breaks.Head) sound)
        let before = filesOf ws
        let code, text = tool state ws [ "install"; "--force"; "--no-mcp" ]
        Assert.True((code = 1 && text.Contains "install stopped before any change" && text.Contains "pipeline.manifest.json cannot be read ("), text)
        Assert.True((before = filesOf ws))
        write (at ws "pipeline.manifest.json") sound
        File.Delete(at ws SpecKitBackup.stateFile)
        // what stops nothing: settings with nothing in them, also of a host that is not used, and a list of workspaces of this
        // computer that cannot be read
        for file, text in [ ".cursor/mcp.json", ""; ".windsurf/mcp.json", " \n"; ".claude/settings.local.json", "// nothing yet\n" ] do write (at ws file) text
        let list = Path.Combine(state, "workspace-registry.json")
        write list "{\"workspaces\":["
        for args in [ [ "apply" ]; [ "update"; "--no-mcp" ] ] do
            // it ends with an error all the same: there is no PowerShell on this PATH
            let _, text = tool state ws args
            Assert.Contains("OK applied recommendation", text)
            Assert.DoesNotContain("stopped before", text)
            for file in [ ".cursor/mcp.json"; ".windsurf/mcp.json"; "settings.local.json" ] do Assert.DoesNotContain($"{file} c", text)
            let warned = text.Split '\n' |> Array.filter (fun l -> l.Contains "workspace-registry.json")
            Assert.True((warned.Length = 1 && warned[0].Contains "cannot be read ("), text)
            Assert.Equal("{\"workspaces\":[", File.ReadAllText list)
        // what a step says about the registry of the project holds
        write (at ws ".agents/registry.json") "{"
        tool state ws [ "update"; "--no-mcp" ] |> ignore
        Assert.Equal(None, Settings.fault ws ".agents/registry.json")
    finally
        TestHelpers.deleteTree top

[<Fact>]
let ``settings that could not be read before an install are named with the place of the copy`` () =
    let ws = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "broken-" + Guid.NewGuid().ToString "N")).FullName
    try
        for _, broken in breaks do
            write (at ws "pipeline.manifest.json") (broken "{\"mine\":1}")
            let backup = Settings.snapshot ws
            write (at ws "pipeline.manifest.json") "{\"status\":\"needs_adapt\"}"
            let said = ResizeArray<string>()
            Assert.Empty(Settings.enforceSaying said.Add ws backup)
            let line = Assert.Single said
            Assert.Contains("pipeline.manifest.json could not be read before (", line)
            Assert.Contains(Path.Combine(backup.Root, "pipeline.manifest.json"), line)
            Assert.Equal(broken "{\"mine\":1}", File.ReadAllText(Path.Combine(backup.Root, "pipeline.manifest.json")))
    finally
        TestHelpers.deleteTree ws

[<Fact>]
let ``a checkpoint does not write over a state file it cannot read`` () =
    let ws = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "broken-" + Guid.NewGuid().ToString "N")).FullName
    try
        let path = at ws "_code_agent/s1/state.json"
        for text in [ "{\"flow\":\"a\",\"flow\":\"b\"}"; "{\"flow\":"; "[1]" ] do
            write path text
            let e = Assert.ThrowsAny<exn>(fun () -> Checkpoint.writeWorkflowTwin ws "s1" "w" "r1" "running" |> ignore)
            Assert.Contains("cannot be read (", e.Message)
            Assert.Equal(text, File.ReadAllText path)
    finally
        TestHelpers.deleteTree ws

let private withFolder (f: string -> unit) =
    let dir = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "broken-" + Guid.NewGuid().ToString "N")).FullName)
    try f dir finally TestHelpers.deleteTree dir

[<Fact>]
let ``a file that somebody is just writing is read once more`` () =
    withFolder (fun dir ->
        let path = at dir "x.json"
        write path ""
        match Settings.readObjectWith (fun () -> write path "{\"a\":1}") path with
        | Settings.JsonFile.Object o -> Assert.True(o.ContainsKey "a")
        | other -> failwith $"{other}"
        let waited = ref 0
        write path "{"
        match Settings.readObjectWith (fun () -> waited.Value <- waited.Value + 1) path with
        | Settings.JsonFile.Unreadable _ -> Assert.Equal(1, waited.Value)
        | other -> failwith $"{other}"
        // a sound one, and none, are not waited for
        write path "{}"
        for file in [ path; at dir "none.json" ] do Settings.readObjectWith (fun () -> failwith "waited") file |> ignore)

[<Fact>]
let ``a JSON file is replaced as a whole, a link stays a link and the rights stay`` () =
    withFolder (fun dir ->
        let path = at dir "x.json"
        write path "{\"old\":true}"
        let names () = Directory.GetFiles dir |> Array.map Path.GetFileName |> Array.sort |> List.ofArray
        if not (OperatingSystem.IsWindows()) then
            // who has it open reads the old one to its end
            use reader = new StreamReader(Registry.openShared path)
            Settings.writeObject path (System.Text.Json.Nodes.JsonObject())
            Assert.Equal("{\"old\":true}", reader.ReadToEnd())
            for mode in [ UnixFileMode.UserRead ||| UnixFileMode.UserWrite; UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.GroupWrite ||| UnixFileMode.OtherRead ||| UnixFileMode.UserExecute ] do
                File.SetUnixFileMode(path, mode)
                Settings.writeObject path (System.Text.Json.Nodes.JsonObject())
                Assert.Equal(mode, File.GetUnixFileMode path)
            // a file nobody may write is still refused, and a folder nobody may write in still holds files one may
            File.SetUnixFileMode(path, UnixFileMode.UserRead)
            Assert.ThrowsAny<exn>(fun () -> SafeWrite.replace path "no") |> ignore
            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            let mode = File.GetUnixFileMode dir
            File.SetUnixFileMode(dir, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
            try SafeWrite.replace path "in place" finally File.SetUnixFileMode(dir, mode)
            Assert.Equal("in place", File.ReadAllText path)
            // a link, also one whose target is not there yet
            Directory.CreateDirectory(Path.Combine(dir, "elsewhere")) |> ignore
            for target in [ "x.json"; "elsewhere/new.json" ] do
                let link = at dir ("link-" + Path.GetFileName target)
                File.CreateSymbolicLink(link, target) |> ignore
                SafeWrite.replace link "through the link"
                Assert.True(PathSafety.isLink link)
                Assert.Equal("through the link", File.ReadAllText(at dir target))
            Assert.Equal<string list>([ "link-new.json"; "link-x.json"; "x.json" ], names ())
        else
            SafeWrite.replace path "new"
            Assert.Equal("new", File.ReadAllText path)
            Assert.Equal<string list>([ "x.json" ], names ()))

[<Fact>]
let ``an empty settings file stops nothing and is no warning, but the manifest does`` () =
    withFolder (fun dir ->
        for text in [ ""; " \n\t"; "\uFEFF"; "// nothing yet\n"; "/* \"disableAllHooks\": true */\n// \"hooks\"" ] do
            for file in [ ".cursor/mcp.json"; ".windsurf/mcp.json"; ".mcp.json"; ".claude/settings.json"; ".claude/settings.local.json" ] do write (at dir file) text
            Apply.stopWhenUnreadable "apply" dir
            Assert.Empty(Settings.unreadableHooks [ "claude"; "copilot" ] dir)
            Assert.Equal(None, Settings.hooksSwitchedOff [ "claude" ] dir)
            Assert.Equal(None, Settings.hooksOfLocal (at dir ".claude/settings.local.json"))
            let backup = Settings.snapshot dir
            let said = ResizeArray<string>()
            Assert.Empty(Settings.enforceSaying said.Add dir backup)
            Assert.Empty said
            Assert.True(Settings.applyClaudeHooks dir Settings.sessionHookSpecs)
            Assert.Empty(Settings.sessionHooksMissing dir)
            // a run asks for the hooks, and not for a file to be corrected
            write (at dir ".claude/settings.json") text
            Assert.Contains("are not in .claude/settings.json", (Steps.hooksRefusal dir "claude").Value)
            write (at dir "pipeline.manifest.json") text
            Assert.Contains("pipeline.manifest.json cannot be read (it is empty)", (Assert.ThrowsAny<exn>(fun () -> Apply.stopWhenUnreadable "apply" dir)).Message)
            File.Delete(at dir "pipeline.manifest.json")
        // text beside a comment is not nothing
        for text in [ "// a\n{"; "/* open"; "/" ] do
            write (at dir ".cursor/mcp.json") text
            Assert.ThrowsAny<exn>(fun () -> Apply.stopWhenUnreadable "apply" dir) |> ignore)

[<Fact>]
let ``what to do about a broken file is said by who writes it`` () =
    for file, way in
        [ ".agents/registry.json", "run reins update, which writes it anew"
          $"_code_agent/{session}/runs/{card1}/card.json", $"put it back from a backup, or end the session with reins step close {session}"
          $"_code_agent/{session}/runs/{card1}/run.json", $"put it back from a backup, or end the session with reins step close {session}"
          "pipeline.manifest.json", "correct the file" ] do
        claude "" (fun ws ->
            dispatch ws
            write (at ws file) "{"
            match nextOf ws None false with
            | Error e ->
                Assert.Contains(way, e)
                Assert.Equal((file = "pipeline.manifest.json"), e.Contains "correct the file")
            | Ok keys -> failwith $"{file}: {keys}")

[<Fact>]
let ``a broken card of a run that is closed stops the session only while its step waits`` () =
    claude "" (fun ws ->
        dispatch ws
        let sdir = Runs.sessionDir ws session
        // an earlier step, over and done
        let old = "earlier"
        let run = Runs.readRun sdir card1 |> Result.toOption |> Option.get
        Runs.writeRun sdir { run with Key = old; StepId = old; State = RunState.Closed }
        let card = Path.Combine(Runs.runDir sdir old, "card.json")
        write card "{"
        Assert.True((nextOf ws None false).IsOk)
        Runs.writeRun sdir { run with Key = old; StepId = old; State = RunState.Dispatched }
        Assert.Contains("/earlier/card.json cannot be read (", (match nextOf ws None false with Error e -> e | Ok k -> failwith $"{k}"))
        // closed, and the engine did not go on yet: without the card nobody would know
        Runs.writeRun sdir { run with State = RunState.Closed }
        Runs.writeRun sdir { run with Key = old; StepId = old; State = RunState.Closed }
        write (Path.Combine(Runs.runDir sdir card1, "card.json")) "{"
        Assert.Contains($"/{card1}/card.json cannot be read (", (match nextOf ws None false with Error e -> e | Ok k -> failwith $"{k}")))

[<Fact>]
let ``a list of workspaces that cannot be read is not written over`` () =
    withFolder (fun dir ->
        Registry.withStateDirectory (Path.Combine(dir, "state")) (fun () ->
            Registry.register "/tmp/one" "manual" None |> ignore
            let path = Registry.registryPath ()
            for text in [ "{\"workspaces\":["; ""; "[1]"; "{\"workspaces\":3}" ] do
                File.WriteAllText(path, text)
                let e = Assert.ThrowsAny<exn>(fun () -> Registry.register "/tmp/two" "apply" None |> ignore)
                Assert.Contains($"{path} cannot be read (", e.Message)
                Assert.Equal(text, File.ReadAllText path)))

[<Fact>]
let ``secrets accept takes no manifest it cannot read for one without rules`` () =
    withFolder (fun dir ->
        Registry.withStateDirectory (Path.Combine(dir, "state")) (fun () ->
            let ws = Path.Combine(dir, "ws")
            let sound = "{\"orchestration\":{\"secrets\":{\"protected_files\":[\"conf/*.priv\"]}}}"
            write (at ws "pipeline.manifest.json") sound
            Assert.Equal(0, Secrets.acceptCli ws DateTime.UtcNow)
            let kept () = filesOf (Path.Combine(dir, "state"))
            let before = kept ()
            for _, broken in breaks do
                write (at ws "pipeline.manifest.json") (broken sound)
                Assert.Equal(1, Secrets.acceptCli ws DateTime.UtcNow)
                match Secrets.takeSnapshot ws "apply" DateTime.UtcNow with
                | Error e -> Assert.Contains("pipeline.manifest.json cannot be read (", e)
                | Ok lines -> failwith $"{lines}"
                Assert.True((before = kept ()))))

[<Fact>]
let ``answers and marks are not written over a file that cannot be read, and marks given at once all stay`` () =
    withFolder (fun dir ->
        Registry.withStateDirectory (Path.Combine(dir, "state")) (fun () ->
            let now = DateTime.UtcNow
            let answer gate : RunGuard.Attestation = { RunId = "r1"; Gate = gate; Verdict = "approve"; At = now.ToString "o"; PromptHash = "x"; Chat = None; From = None }
            let mark: HubData.Later = { Until = None; Note = "tomorrow"; At = now }
            Assert.Equal(Ok(), RunGuard.appendAnswer dir "s1" (answer "g1"))
            Assert.Equal(Ok(), HubData.putOff "item" mark now)
            for path, again in
                [ (RunGuard.answersPath dir "s1" "r1").Value, fun () -> RunGuard.appendAnswer dir "s1" (answer "g2")
                  HubData.laterPath (), fun () -> HubData.putOff "other" mark now ] do
                let sound = File.ReadAllText path
                for _, broken in breaks do
                    File.WriteAllText(path, broken sound)
                    match again () with
                    | Error e -> Assert.Contains($"{path} cannot be read (", e)
                    | Ok() -> failwith "written"
                    Assert.Equal(broken sound, File.ReadAllText path)
                File.WriteAllText(path, sound)
                Assert.Equal(Ok(), again ())
            Assert.Equal(2, (RunGuard.readAnswers dir "s1" "r1").Length)
            let all = System.Collections.Concurrent.ConcurrentBag<Result<unit, string>>()
            let state = Registry.registryDirectory ()
            Threading.Tasks.Parallel.For(0, 20, fun i -> Registry.withStateDirectory state (fun () -> all.Add(HubData.putOff $"at once {i}" mark now))) |> ignore
            Assert.All(all, fun r -> Assert.Equal(Ok(), r))
            Assert.Equal(22, (HubData.readLater ()).Count)))

/// All that `step next` and `step done` say while something is broken; nothing is given out or taken in.
let private stops (ws: string) : string list =
    write (Runs.handoffPath (Runs.sessionDir ws session) card1) """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}"""
    [ (match nextOf ws None false with Error e -> e | Ok keys -> failwith $"cards {keys}")
      (match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = card1; Verdict = None } DateTime.UtcNow with Error e -> e.Message | Ok r -> failwith $"{r}") ]

[<Fact>]
let ``without the file of the older runs no step goes on, and what may be put in its place is said`` () =
    claude "" (fun ws ->
        dispatch ws
        let path = RunGuard.markerPath ws
        let sound = File.ReadAllText path
        for text in [ sound.Substring(0, sound.Length / 2); ""; "{\"version\":1}" ] do
            File.WriteAllText(path, text)
            // a run that somebody made meanwhile is no older one
            write (at ws ".specify/workflows/runs/forged/state.json") "{}"
            for said in stops ws do
                Assert.Contains($"{path} cannot be read (", said)
                Assert.Contains("\"legacy_runs\": []", said)
            File.Delete(at ws ".specify/workflows/runs/forged/state.json")
            Directory.Delete(at ws ".specify/workflows/runs/forged")
            Assert.Equal(text, File.ReadAllText path)
        // closing the session does not help, and it says so
        Assert.Contains($"{path} cannot be read (", Steps.closeSession ws "another" DateTime.UtcNow)
        // what is said is enough, and makes no run an older one
        let content = System.Text.RegularExpressions.Regex.Match((stops ws).Head, "\\{ *\"agent_steps_since\"[^}]*\\}").Value
        File.WriteAllText(path, content)
        Assert.Equal(Ok [], RunGuard.readMarker ws |> Result.map (fun m -> m.Value.LegacyRuns))
        Assert.False(RunGuard.legacyAllowed (RunGuard.readMarker ws |> Result.toOption |> Option.flatten) "forged" None)
        Assert.True((nextOf ws None false).IsOk)
        Assert.DoesNotContain("cannot be read", Steps.closeSession ws "another" DateTime.UtcNow)
        let r = finish ws
        Assert.True((r.State = "closed"), $"{r}"))

[<Fact>]
let ``a released run stays released when the file that says so breaks`` () =
    claude "" (fun ws ->
        dispatch ws
        let now = DateTime.UtcNow
        Assert.Contains("released run lock(s): r1", Steps.closeSession ws session now)
        let path = (RunGuard.endedPath ws session).Value
        let sound = File.ReadAllText path
        for text in [ sound.Substring(0, sound.Length / 2); ""; "{\"version\":1}" ] do
            File.WriteAllText(path, text)
            for said in stops ws do Assert.Contains($"{path} cannot be read (", said)
            match Steps.checkLock ws (Runs.sessionDir ws session) "r1" now with
            | Error e -> Assert.Contains($"{path} cannot be read (", e)
            | Ok l -> failwith $"{l}"
            match RunGuard.markEnded ws session "r2" RunGuard.endedCompleted now with
            | Error e -> Assert.Contains($"{path} cannot be read (", e)
            | Ok() -> failwith "written"
            // the guard goes on, and nobody says that it is off
            let closed = Steps.closeSession ws session now
            Assert.Contains($"{path} cannot be read (", closed)
            Assert.DoesNotContain("released run lock(s)", closed)
            Assert.DoesNotContain("is off", closed)
            Assert.Equal(text, File.ReadAllText path)
        // also when no lock is left that it could end
        for lock in RunGuard.openLocksOf ws session do File.Delete((RunGuard.lockPath ws session lock).Value)
        Assert.Empty(RunGuard.openLocksOf ws session)
        let closed = Steps.closeSession ws session now
        Assert.Contains($"{path} cannot be read (", closed)
        Assert.DoesNotContain("OK session", closed))

[<Fact>]
let ``a session whose list of ended runs is gone can be ended again`` () =
    claude "" (fun ws ->
        dispatch ws
        let now = DateTime.UtcNow
        Steps.closeSession ws session now |> ignore
        let path = (RunGuard.endedPath ws session).Value
        // away with it, and the session is ended again
        File.Delete path
        Assert.Contains("released run lock(s): r1", Steps.closeSession ws session now)
        Assert.Empty(RunGuard.openLocksOf ws session))

[<Fact>]
let ``what a write that was cut off leaves is taken for the file it was to become`` () =
    let left (path: string) = path + ".0123456789abcdef0123456789abcdef.tmp"
    let ctx: Protected.Context = { Own = "s1"; AtWork = Set.empty; Guarded = Set.empty }
    for path, isProtected in
        [ ".agents/workspace.notice.json", false; ".agents/registry.json", true
          "_code_agent/s1/state.json", false; "_code_agent/other/state.json", true; "_code_agent/s1/runs/k/card.json", false; "src/a.json", false ] do
        Assert.Equal((path, isProtected), (path, Protected.isProtected ctx (left path)))
    Assert.True(HandoffRules.isVolatile (left ".agents/workspace.notice.json"))
    Assert.False(HandoffRules.isVolatile ".agents/workspace.notice.json.tmp")
    // the guard of the files with secrets
    let cfg = { Secrets.emptyConfig with ProtectedFiles = [ ".mcp.json" ] }
    for path, expected in [ ".mcp.json", true; left ".mcp.json", true; left "conf/credentials.json", true; left "package.json", false; "credentials.json.tmp", false ] do
        Assert.Equal((path, expected), (path, (Secrets.protectedFileOf cfg path).IsSome))
    withFolder (fun dir ->
        git dir [ "init"; "-q" ] |> ignore
        Apply.ensureIgnored dir Apply.ignoreEntries |> ignore
        for file in [ left ".mcp.json"; left "pipeline.manifest.json"; left "deep/x.json"; "notes.tmp"; "x.json.tmp" ] do write (at dir file) "{}"
        let seen = git dir [ "status"; "--porcelain"; "-uall" ]
        Assert.DoesNotContain("0123456789abcdef", seen)
        for file in [ "notes.tmp"; "x.json.tmp" ] do Assert.Contains(file, seen)
        // a folder with such a name is no leftover
        write (at dir (left "folder.json" + "/a.txt")) "a"
        Assert.Contains(left "folder.json" + "/a.txt", git dir [ "status"; "--porcelain"; "-uall" ])
        // once is enough
        Assert.Empty(Apply.ensureIgnored dir Apply.ignoreEntries))
    // the exception comes alone where its line is there already, and not at all where the human ignores the same by another one
    let line = "*.json." + String('?', 32) + ".tmp"
    for before, exceptions in [ line, 1; "*.tmp", 0; line + "\n!" + line + "/", 1 ] do
        withFolder (fun dir ->
            git dir [ "init"; "-q" ] |> ignore
            write (at dir ".gitignore") (before + "\n")
            Apply.ensureIgnored dir Apply.ignoreEntries |> ignore
            let lines = File.ReadAllLines(at dir ".gitignore")
            Assert.Equal((before, exceptions), (before, lines |> Array.filter (fun l -> l.StartsWith '!') |> Array.length))
            Assert.True(lines |> Array.filter ((=) line) |> Array.length <= 1))

[<Fact>]
let ``a review does not show what a write that was cut off left, and shows it when git has it`` () =
    let left = "docs/x.json.0123456789abcdef0123456789abcdef.tmp"
    ReviewPartsTests.twoRepos (fun ws ->
        write (at ws left) "{\"key\":\"k\"}\n"
        ReviewPartsTests.ok ws [ "open"; session ] |> ignore
        let package () = String.Join("\n", [ for f in Directory.GetFiles(ReviewStore.roundDir ws session (List.max (ReviewStore.rounds ws session)), "*.md") -> File.ReadAllText f ])
        Assert.Contains($"left out: 1 leftover file(s) of a write of reins that was cut off: {left}", package ())
        let names () = [ for p in ReviewPartsTests.partsNow ws -> p.Path ]
        Assert.Contains("docs/more.md", names ())
        Assert.DoesNotContain(left, names ())
        Assert.DoesNotContain("0123456789abcdef", File.ReadAllText(ReviewStore.diffPath ws session (List.max (ReviewStore.rounds ws session))))
        git ws [ "add"; "-f"; left ] |> ignore
        ReviewPartsTests.ok ws [ "open"; session ] |> ignore
        Assert.Contains(left, names ())
        Assert.DoesNotContain("leftover", package ()))

[<Fact>]
let ``a rename that fails is a write in place when the file is there, and an error when it is not`` () =
    withFolder (fun dir ->
        let path = at dir "x.json"
        let fails (_: string) (_: string) : unit = raise (IOException "somebody looks into it")
        write path "old"
        PathSafety.replaceTextWith fails path "new"
        Assert.Equal("new", File.ReadAllText path)
        Assert.Throws<IOException>(fun () -> PathSafety.replaceTextWith fails (at dir "none.json") "new") |> ignore
        Assert.Equal<string list>([ "x.json" ], [ for f in Directory.GetFileSystemEntries dir -> string (Path.GetFileName f) ]))
