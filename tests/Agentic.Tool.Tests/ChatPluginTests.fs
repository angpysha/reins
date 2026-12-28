module Agentic.Tool.Tests.ChatPluginTests

// Spec 022 steps 5a-3 and 5b: the folders with the plugin for Claude Code and the canvas for Copilot. What they do is tested in
// web/claude-plugin and web/copilot-extension. Nothing here starts Claude Code or Copilot, and their folders are made up for each test.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private withState (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "chat-plugin-" + Guid.NewGuid().ToString "N")
    Directory.CreateDirectory root |> ignore
    let roots: UsageLogs.Roots = { Claude = Path.Combine(root, "claude", "projects"); Copilot = Path.Combine(root, "copilot", "session-state") }
    try Registry.withStateDirectory (Path.Combine(root, "state")) (fun () -> UsageLogs.withRoots roots (fun () -> f (Path.Combine(root, "state", "claude-plugin"))))
    finally Directory.Delete(root, true)

let private repoFolder () =
    let rec up (d: DirectoryInfo) = if File.Exists(Path.Combine(d.FullName, "claude-plugin", ".claude-plugin", "marketplace.json")) then Path.Combine(d.FullName, "claude-plugin") else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private filesIn (dir: string) =
    [ for f in Directory.GetFiles(dir, "*", EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = enum<FileAttributes> 0)) do
          // Finder leaves one where somebody looked, and it goes into no build
          if Path.GetFileName f <> ".DS_Store" then Path.GetRelativePath(dir, f).Replace('\\', '/') ] |> List.sort

let private setupWith (args: string list) : int * string * string =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Setup.runCli "" (Path.GetTempPath()) DateTime.UtcNow out err ("plugin" :: args)
    code, out.ToString(), err.ToString()

let private setup () = setupWith []
let private setupCopilot () = setupWith [ "--host"; "copilot" ]

/// The same for the canvas: `f` gets its folder.
let private withCopilot (f: string -> unit) = withState (fun _ -> f (Path.Combine(ChatFolders.copilotFolder (), "extensions", "reins")))

let private ok r = match r with Ok x -> x | Error e -> failwith e

[<Fact>]
let ``setup plugin writes the folder and says the two commands, and runs neither`` () =
    withState (fun folder ->
        Assert.Equal(None, ChatPlugin.differences ChatPlugin.claude)
        let code, out, err = setup ()
        Assert.Equal<int * string>((0, ""), (code, err))
        for part in [ folder; $"claude plugin marketplace add \"{folder}\""; "claude plugin install reins@reins"; "reins runs neither"; "Claude Code 2.1.331 or newer"; "/reload-plugins"; "claude plugin uninstall reins@reins" ] do Assert.Contains(part, out)
        // what lies in the repo without its tests, byte for byte
        let shipped = filesIn (repoFolder ()) |> List.filter (fun f -> not (f.StartsWith "reins/tests/"))
        Assert.Contains("reins/hooks/register.tsx", shipped)
        Assert.Equal<string list>(shipped, filesIn folder)
        for f in shipped do Assert.Equal<byte[]>(File.ReadAllBytes(Path.Combine(repoFolder (), f)), File.ReadAllBytes(Path.Combine(folder, f)))
        Assert.Contains("\">=2.1.331\"", File.ReadAllText(Path.Combine(folder, "reins", ".claude-plugin", "plugin.json"))) // the version that was just named
        Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.claude)
        // again: nothing is touched
        let at = DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        for f in shipped do File.SetLastWriteTimeUtc(Path.Combine(folder, f), at)
        let code, out, _ = setup ()
        Assert.Equal(0, code)
        Assert.Contains("up to date", out)
        for f in shipped do Assert.Equal(at, File.GetLastWriteTimeUtc(Path.Combine(folder, f))))

[<Fact>]
let ``update keeps the folder in step, and makes none`` () =
    withState (fun folder ->
        Assert.Empty(ChatPlugin.keep ())
        Assert.False(Directory.Exists folder)
        setup () |> ignore
        Assert.Empty(ChatPlugin.keep ())
        let file (p: string) = Path.Combine(folder, p)
        File.AppendAllText(file "reins/hooks/panel.ts", "\n// more")
        File.Delete(file "reins/hooks/hooks.json")
        // a folder that Claude Code would read without being told
        Directory.CreateDirectory(file "reins/skills/x") |> ignore
        File.WriteAllText(file "reins/skills/x/SKILL.md", "x")
        File.WriteAllText(file ".DS_Store", "x")
        Assert.Equal(Some [ "reins/hooks/hooks.json"; "reins/hooks/panel.ts"; "reins/skills/x/SKILL.md" ], ChatPlugin.differences ChatPlugin.claude)
        let line = ChatPlugin.keep () |> Assert.Single
        for part in [ "written now: reins/hooks/hooks.json, reins/hooks/panel.ts; taken away: reins/skills/x/SKILL.md"; "/reload-plugins" ] do Assert.Contains(part, line)
        Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.claude)
        Assert.False(File.Exists(file "reins/skills/x/SKILL.md")))

[<Fact>]
let ``setup says what it wrote and what it took away, and leaves to the human what stands in the way`` () =
    withState (fun folder ->
        setup () |> ignore
        let file (p: string) = Path.Combine(folder, p)
        File.WriteAllText(file "reins/more.ts", "x")
        let _, out, _ = setup ()
        Assert.Contains("(taken away: reins/more.ts)", out)
        Assert.DoesNotContain("written", out)
        File.Delete(file "reins/state.d.ts")
        File.WriteAllText(file "reins/more.ts", "x")
        let _, out, _ = setup ()
        Assert.Contains("(written now: reins/state.d.ts; taken away: reins/more.ts)", out)
        if Path.DirectorySeparatorChar = '/' then
            // a name like any other here, and no folder
            let odd = file @"reins/hooks\more.ts"
            File.WriteAllText(odd, "y")
            let before = ChatPlugin.otherContent ChatPlugin.claude
            File.WriteAllText(odd, "x")
            Assert.NotEqual<string>(before, ChatPlugin.otherContent ChatPlugin.claude)
            let _, out, _ = setup ()
            Assert.Contains(@"(taken away: reins/hooks\more.ts)", out)
            Assert.False(File.Exists odd)
            Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.claude)
        // a folder in place of a file, and a file in place of a folder: somebody may need what is there
        let refused (at: string) =
            let code, _, err = setup ()
            Assert.Equal(1, code)
            // Windows writes the place with its own separator
            let slashes (text: string) = text.Replace('\\', '/')
            for part in [ slashes (file at); "nothing was written"; "move it away yourself"; "run this again" ] do Assert.Contains(part, slashes err)
            for part in [ slashes (file at); "move it away yourself" ] do Assert.Contains(part, ChatPlugin.keep () |> Assert.Single |> slashes)
        File.Delete(file "reins/state.d.ts")
        Directory.CreateDirectory(file "reins/state.d.ts") |> ignore
        File.WriteAllText(file "reins/state.d.ts/notes.txt", "mine")
        refused "reins/state.d.ts"
        Assert.Equal("mine", File.ReadAllText(file "reins/state.d.ts/notes.txt"))
        Directory.Delete(file "reins/state.d.ts", true)
        Directory.Delete(file "reins/hooks", true)
        File.WriteAllText(file "reins/hooks", "mine")
        refused "reins/hooks"
        Assert.Equal("mine", File.ReadAllText(file "reins/hooks"))
        File.Delete(file "reins/hooks")
        Assert.Equal(0, (fun (code, _, _) -> code) (setup ())))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``nothing is written through a link`` () =
    if not (OperatingSystem.IsWindows()) then
        withState (fun folder ->
            setup () |> ignore
            let away = Path.Combine(Path.GetDirectoryName folder |> string, "away")
            Directory.Move(Path.Combine(folder, "reins", "hooks"), away)
            Directory.CreateSymbolicLink(Path.Combine(folder, "reins", "hooks"), away) |> ignore
            File.WriteAllText(Path.Combine(away, "panel.ts"), "mine")
            File.Delete(Path.Combine(folder, "reins", "state.d.ts"))
            Assert.Contains("reins/hooks", (ChatPlugin.differences ChatPlugin.claude).Value)
            let code, _, err = setup ()
            Assert.Equal(1, code)
            for part in [ "is a link"; "move it away yourself" ] do Assert.Contains(part, err)
            Assert.Equal("mine", File.ReadAllText(Path.Combine(away, "panel.ts")))
            Assert.False(File.Exists(Path.Combine(folder, "reins", "state.d.ts")))
            Assert.Contains("is a link", ChatPlugin.keep () |> Assert.Single))

[<Fact>]
let ``verify says when the folder is another one than this reins ships, and is silent without a folder`` () =
    withState (fun folder ->
        Assert.Empty(Verify.chatPluginFindings ())
        setup () |> ignore
        Assert.Equal(Verify.Pass, (Verify.chatPluginFindings () |> Assert.Single).Severity)
        File.AppendAllText(Path.Combine(folder, "reins", "hooks", "register.tsx"), "x")
        let f = Verify.chatPluginFindings () |> Assert.Single
        Assert.Equal(Verify.Warn, f.Severity)
        for part in [ folder; "reins/hooks/register.tsx"; "reins setup plugin" ] do Assert.Contains(part, f.Message))

[<Fact>]
let ``the canvas for Copilot goes into the folder of the extensions of the user, and Claude stays the default`` () =
    withCopilot (fun folder ->
        Assert.Equal(None, ChatPlugin.differences ChatPlugin.copilot)
        let code, out, err = setupCopilot ()
        Assert.Equal<int * string>((0, ""), (code, err))
        for part in [ folder; "The canvas for GitHub Copilot is in"; "It answers nothing"; "no command to run"; "/reins"; "1.0.71 or newer"; "delete the folder" ] do Assert.Contains(part, out)
        Assert.DoesNotContain("claude", out)
        let repo = Path.Combine(Path.GetDirectoryName(repoFolder ()) |> string, "copilot-extension", "reins")
        let shipped = filesIn repo
        Assert.Contains("extension.mjs", shipped)
        Assert.Equal<string list>(shipped, filesIn folder)
        for f in shipped do Assert.Equal<byte[]>(File.ReadAllBytes(Path.Combine(repo, f)), File.ReadAllBytes(Path.Combine(folder, f)))
        Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.copilot)
        Assert.Equal(None, ChatPlugin.differences ChatPlugin.claude)
        let _, out, _ = setupCopilot ()
        Assert.Contains("up to date", out)
        let _, out, _ = setupWith [ "--host"; "claude" ]
        Assert.Contains("claude plugin install reins@reins", out)
        Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.claude)
        for wrong in [ [ "--host"; "cursor" ]; [ "--host" ]; [ "copilot" ] ] do
            let code, _, err = setupWith wrong
            Assert.NotEqual(0, code)
            Assert.Contains("--host claude|copilot", err))

[<Fact>]
let ``update keeps the canvas in step and verify compares it, each beside the plugin for Claude Code`` () =
    withCopilot (fun folder ->
        setupCopilot () |> ignore
        Assert.Empty(ChatPlugin.keep ())
        File.AppendAllText(Path.Combine(folder, "server.mjs"), "// more")
        File.WriteAllText(Path.Combine(folder, "more.mjs"), "x")
        let f = Verify.chatPluginFindings () |> Assert.Single
        Assert.Equal(Verify.Warn, f.Severity)
        for part in [ folder; "more.mjs, server.mjs"; "reins setup plugin --host copilot" ] do Assert.Contains(part, f.Message)
        setup () |> ignore
        Assert.Equal<Verify.Severity list>([ Verify.Pass; Verify.Warn ], Verify.chatPluginFindings () |> List.map _.Severity)
        let line = ChatPlugin.keep () |> Assert.Single
        for part in [ "canvas for GitHub Copilot"; "written now: server.mjs; taken away: more.mjs"; "new session" ] do Assert.Contains(part, line)
        Assert.Equal<Verify.Severity list>([ Verify.Pass; Verify.Pass ], Verify.chatPluginFindings () |> List.map _.Severity))

[<Fact>]
let ``an extension of somebody else with that name is left alone`` () =
    withCopilot (fun folder ->
        for name, text in [ "extension.mjs", "// mine"; "notes.txt", "mine" ] do
            Directory.CreateDirectory folder |> ignore
            File.WriteAllText(Path.Combine(folder, name), text)
            Assert.Empty(ChatPlugin.keep ())
            Assert.Empty(Verify.chatPluginFindings ())
            let code, _, err = setupCopilot ()
            Assert.Equal(1, code)
            for part in [ folder; "nothing was written"; "move it away yourself" ] do Assert.Contains(part, err)
            Assert.Equal<string list>([ name ], filesIn folder)
            Assert.Equal(text, File.ReadAllText(Path.Combine(folder, name)))
            Directory.Delete(folder, true)
        Directory.CreateDirectory folder |> ignore // an empty one is nobody's
        Assert.Equal(0, (fun (code, _, _) -> code) (setupCopilot ())))

[<Fact>]
let ``a first write that was interrupted can be repaired`` () =
    withCopilot (fun folder ->
        let file (name: string) = Path.Combine(folder, name)
        // the file by which the folder is ours comes first: here the write of the next one fails
        Directory.CreateDirectory(file "extension.json.tmp") |> ignore
        let code, _, _ = setupCopilot ()
        Assert.Equal(1, code)
        Assert.Equal<string list>([ "extension.mjs" ], filesIn folder)
        Directory.Delete(file "extension.json.tmp")
        Assert.Contains("written now", ChatPlugin.keep () |> Assert.Single)
        Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.copilot)
        // only another file of ours, as an older reins could leave it; or the first one, not yet in its place
        let ours = File.ReadAllText(file "server.mjs")
        for name, text in [ "server.mjs", ours; "extension.mjs.tmp", (File.ReadAllText(file "extension.mjs")).Substring(0, 9); "extension.mjs.tmp", "" ] do
            Directory.Delete(folder, true)
            Directory.CreateDirectory folder |> ignore
            File.WriteAllText(file name, text)
            Assert.Equal(0, (fun (code, _, _) -> code) (setupCopilot ()))
            Assert.Equal(Some [], ChatPlugin.differences ChatPlugin.copilot)
        // an extension of somebody else stays theirs, whatever lies beside it
        File.WriteAllText(file "extension.mjs", "// mine")
        Assert.Equal(1, (fun (code, _, _) -> code) (setupCopilot ()))
        Assert.Equal("// mine", File.ReadAllText(file "extension.mjs")))

[<Fact>]
let ``the canvas is not written through a link in its place`` () =
    if not (OperatingSystem.IsWindows()) then
        withCopilot (fun folder ->
            let away = Path.Combine(ChatFolders.copilotFolder (), "away")
            Directory.CreateDirectory away |> ignore
            Directory.CreateDirectory(Path.GetDirectoryName folder |> string) |> ignore
            Directory.CreateSymbolicLink(folder, away) |> ignore
            let code, _, err = setupCopilot ()
            Assert.Equal(1, code)
            Assert.Contains("is a link", err)
            Assert.Empty(filesIn away))
