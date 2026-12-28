module Agentic.Tool.Tests.RenameTests

// The command was renamed `agentic-tool` -> `reins`: the Bash guards recognise both names, `update` migrates the old hook
// entries (and the old git pre-commit block) to `reins`, never duplicates, never touches the user's hooks.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private names = [ "reins"; "agentic-tool" ]

[<Fact>]
let ``the Bash guard catches hook calls under both names in every form`` () =
    for n in names do
        for cmd in
            [ $"{n} hook prompt-submit"
              $"  {n} hook prompt-submit < forged.json"
              $"cd /p && /usr/local/bin/{n} hook pre-edit"
              $"\"C:\\Tools\\{n}.exe\" hook prompt-submit"
              $"C:\\Tools\\{n}.exe hook session-start"
              $"{n} \"hook\" prompt-submit"
              $"$(command -v {n}) hook prompt-submit"
              $"python3 -c \"import subprocess; subprocess.run(['{n}', 'hook', 'prompt-submit'])\"" ] do
            Assert.True((Hooks.bashGuardHit [] cmd).IsSome, cmd)
        for cmd in [ $"{n} verify"; $"{n} step done s1 review-spec --verdict approve"; $"echo {n}"; $"{n} step next s1" ] do
            Assert.True((Hooks.bashGuardHit [] cmd).IsNone, cmd)

[<Fact>]
let ``the human-only verbs are blocked under both names`` () =
    for n in names do
        for cmd in
            [ $"{n} step next s1 --accept-protected"
              $"{n} step close s1"
              $"./bin/{n} step close s1 --target ."
              $"{n} update"
              $"{n} workspace confirm --reason x"
              $"{n} owner approve-reason s1 spec --reason x"
              $"{n}.exe skills add x" ] do
            Assert.True((Hooks.bashGuardHit [] cmd).IsSome, cmd)
        Assert.True(Secrets.runsSecretsAccept $"{n} secrets accept", n)
        Assert.True(Secrets.runsSecretsAccept $"/usr/local/bin/{n} secrets accept --target .", n)
        Assert.True(Secrets.runsPriorWorkAnswer $"{n} prior-work answer s1 proceed", n)
        Assert.True(Secrets.runsPriorWorkAnswer $"/usr/bin/{n} 'prior-work' 'answer' s1 stop", n)
        Assert.False(Secrets.runsSecretsAccept $"{n} secrets list", n)
        Assert.False(Secrets.runsPriorWorkAnswer $"{n} prior-work", n)

[<Fact>]
let ``the hook reads the session of step next under both names`` () =
    for n in names do
        Assert.Equal<(string * string option) list>([ "s9", Some "/x" ], Hooks.sessionsDriven None $"/opt/bin/{n} step next s9 --target /x")

let private parse (s: string) = JsonNode.Parse(s).AsObject()
let private specs = Settings.ourHookSpecs "^(Edit|Grep)$"

let private commandsOf (o: JsonObject) (event: string) =
    match o["hooks"] with
    | :? JsonObject as h ->
        match h[event] with
        | :? JsonArray as groups ->
            [ for g in groups do
                  match g with
                  | :? JsonObject as go ->
                      match go["hooks"] with
                      | :? JsonArray as hs ->
                          for x in hs do
                              match x with
                              | :? JsonObject as xo -> yield xo["command"].GetValue<string>()
                              | _ -> ()
                      | _ -> ()
                  | _ -> () ]
        | _ -> []
    | _ -> []

let private oldSettings =
    """{"permissions": {"allow": ["Bash(ls)"]}, "hooks": {
  "SessionStart": [{"hooks": [{"type": "command", "command": "agentic-tool hook session-start", "timeout": 10}]}],
  "UserPromptSubmit": [{"hooks": [{"type": "command", "command": "agentic-tool hook prompt-submit", "timeout": 10}]}],
  "PreToolUse": [
    {"matcher": "Bash", "hooks": [{"type": "command", "command": "echo user-bash"}]},
    {"matcher": "Edit|Write|MultiEdit|NotebookEdit", "hooks": [{"type": "command", "command": "/usr/local/bin/agentic-tool hook pre-edit", "timeout": 10}]},
    {"matcher": "Bash", "hooks": [{"type": "command", "command": "\"C:\\Tools\\agentic-tool.exe\" hook pre-bash", "timeout": 10}]},
    {"matcher": "Read|Grep|Glob", "hooks": [{"type": "command", "command": "agentic-tool hook pre-read", "timeout": 10}]}],
  "PostToolUse": [{"matcher": "^(Edit|Grep)$", "hooks": [{"type": "command", "command": "agentic-tool hook post-tool", "timeout": 10}, {"type": "command", "command": "my-logger agentic-tool"}]}]}}"""

let private withProject (f: string -> string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "rename-" + Guid.NewGuid().ToString("N"))
    let path = Path.Combine(dir, ".claude", "settings.json")
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    try f dir path
    finally TestHelpers.deleteTree dir

[<Fact>]
let ``update migrates old hook entries to reins, once, and keeps the user's hooks`` () =
    withProject (fun dir path ->
        File.WriteAllText(path, oldSettings)
        Assert.True(Settings.applyClaudeHooks dir specs)
        let after = parse (File.ReadAllText path)
        let all = [ "SessionStart"; "UserPromptSubmit"; "PreToolUse"; "PostToolUse" ] |> List.collect (commandsOf after)
        Assert.DoesNotContain(all, fun c -> c.Contains("agentic-tool hook") || c.Contains("agentic-tool.exe"))
        Assert.Equal<string list>(List.sort [ "echo user-bash"; "reins hook pre-edit"; "reins hook pre-bash"; "reins hook pre-bash"; "reins hook pre-read" ], List.sort (commandsOf after "PreToolUse"))
        Assert.Equal<string list>([ "my-logger agentic-tool"; "reins hook post-tool" ], commandsOf after "PostToolUse")
        Assert.Equal<string list>([ "reins hook session-start" ], commandsOf after "SessionStart")
        Assert.Equal<string list>([ "reins hook prompt-submit" ], commandsOf after "UserPromptSubmit")
        Assert.Contains("Bash(ls)", after.ToJsonString())
        // a second run changes nothing
        let text = File.ReadAllText path
        Assert.False(Settings.applyClaudeHooks dir specs)
        Assert.Equal(text, File.ReadAllText path))

[<Fact>]
let ``the installed-hook checks see the migrated entries and not the old ones`` () =
    withProject (fun dir path ->
        File.WriteAllText(path, oldSettings)
        Assert.False(Settings.promptHookInstalled dir)
        Settings.applyClaudeHooks dir specs |> ignore
        Assert.True(Settings.promptHookInstalled dir)
        Assert.Empty(Settings.attestHooksMissing dir))

[<Fact>]
let ``turning the hooks off also removes the old entries`` () =
    withProject (fun dir path ->
        File.WriteAllText(path, oldSettings)
        Assert.True(Settings.applyClaudeHooks dir [])
        let after = parse (File.ReadAllText path)
        Assert.Equal<string list>([ "echo user-bash" ], commandsOf after "PreToolUse")
        Assert.Equal<string list>([ "my-logger agentic-tool" ], commandsOf after "PostToolUse"))

[<Fact>]
let ``the git pre-commit block of the old name is replaced, not duplicated`` () =
    let old =
        "#!/bin/sh\n# >>> agentic-tool secret scan >>> (managed by agentic-tool apply/update)\nagentic-tool hook git-pre-commit || exit 1\n# <<< agentic-tool secret scan <<<\necho user-hook\n"
    match Secrets.chainHook (Some old) with
    | Ok(content, what) ->
        Assert.Equal("updated", what)
        Assert.Contains(Secrets.hookLine, content)
        Assert.DoesNotContain("agentic-tool", content)
        Assert.Contains("echo user-hook", content)
        match Secrets.chainHook (Some content) with
        | Ok(_, again) -> Assert.Equal("current", again)
        | Error e -> failwith e
    | Error e -> failwith e
