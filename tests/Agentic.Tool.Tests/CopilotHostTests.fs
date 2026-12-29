module Agentic.Tool.Tests.CopilotHostTests

// Spec 023 FR-015, FR-017, FR-018: the hooks of .claude/settings.json when Copilot runs them. The payloads are those Copilot CLI
// 1.0.114 sent in the offline trial, with the folder replaced.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests

let private chat = "5ee0ddee-88e3-4a3a-b52a-9d1595be07a1"

/// A payload as recorded; CWD stands for the folder of the chat.
let private recorded (cwd: string) (text: string) : string =
    text.Replace("CWD", (JsonValue.Create cwd).ToJsonString().Trim('"'))

let private quoted (text: string) = (JsonValue.Create text).ToJsonString()

let private writes (path: string) (text: string) =
    """{"hook_event_name":"PreToolUse","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:37.417Z","cwd":"CWD","tool_use_id":"call_6","tool_name":"Write","tool_input":{"path":PATH,"file_text":TEXT}}"""
        .Replace("PATH", quoted path).Replace("TEXT", quoted text)

let private edits (path: string) (before: string) (after: string) =
    """{"hook_event_name":"PreToolUse","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:37.206Z","cwd":"CWD","tool_use_id":"call_5","tool_name":"Edit","tool_input":{"path":PATH,"old_str":OLD,"new_str":NEW}}"""
        .Replace("PATH", quoted path).Replace("OLD", quoted before).Replace("NEW", quoted after)

/// The edit tool of the Codex models: one text for all files.
let private patches (lines: string list) =
    """{"hook_event_name":"PreToolUse","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:14:04.291Z","cwd":"CWD","tool_use_id":"call_0","tool_name":"Edit","tool_input":PATCH}"""
        .Replace("PATCH", quoted (String.Join("\n", [ "*** Begin Patch" ] @ lines @ [ "*** End Patch"; "" ])))

let private reads (tool: string) (input: string) =
    """{"hook_event_name":"PreToolUse","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:36.439Z","cwd":"CWD","tool_use_id":"call_2","tool_name":"TOOL","tool_input":INPUT}"""
        .Replace("TOOL", tool).Replace("INPUT", input)

let private runs (command: string) =
    """{"hook_event_name":"PreToolUse","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:37.610Z","cwd":"CWD","tool_use_id":"call_7","tool_name":"Bash","tool_input":{"command":COMMAND,"description":"d"}}"""
        .Replace("COMMAND", quoted command)

let private gave (output: string) =
    """{"hook_event_name":"PostToolUse","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:37.726Z","cwd":"CWD","tool_use_id":"call_7","tool_name":"Bash","tool_input":{"command":"cat a.txt","description":"d"},"tool_result":{"result_type":"success","text_result_for_llm":OUTPUT}}"""
        .Replace("OUTPUT", quoted output)

let private says (prompt: string) =
    """{"hook_event_name":"UserPromptSubmit","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:35.906Z","cwd":"CWD","prompt":PROMPT}"""
        .Replace("PROMPT", quoted prompt)

let private starts =
    """{"hook_event_name":"SessionStart","session_id":"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1","timestamp":"2026-12-26T16:13:35.892Z","cwd":"CWD","source":"new","initial_prompt":"go"}"""

/// The same call from an agent that Copilot started itself.
let private fromAgent (payload: string) =
    payload.Replace("\"cwd\":\"CWD\",", "\"cwd\":\"CWD\",\"agent_id\":\"a165171f-b8ec-4017-a1b9-6ca7482ac91f\",\"agent_type\":\"task\",\"parent_agent_id\":\"5ee0ddee-88e3-4a3a-b52a-9d1595be07a1\",")

let private hook (event: string) (cwd: string) (payload: string) = Hooks.handleIn 60_000 event (recorded cwd payload) DateTime.UtcNow

let private field (r: Hooks.HookResult) (name: string) : string =
    match JsonNode.Parse(r.Out).AsObject()[name] with
    | null -> ""
    | v -> v.GetValue<string>()

/// Of the form for a tool call that Claude Code and Copilot both understand.
let private decision (r: Hooks.HookResult) (name: string) : string =
    match JsonNode.Parse(r.Out).AsObject()["hookSpecificOutput"] with
    | :? JsonObject as o -> (match o[name] with null -> "" | v -> v.GetValue<string>())
    | _ -> ""

/// Copilot lets the call through and says nothing.
let private passes (r: Hooks.HookResult) = Assert.Equal(({ Out = ""; Err = ""; Code = 0 }: Hooks.HookResult), r)

/// With another exit code than 0 Copilot reads nothing of what the hook wrote.
let private denied (part: string) (r: Hooks.HookResult) =
    Assert.Equal(0, r.Code)
    Assert.NotEqual<string>("", r.Out)
    Assert.Equal("PreToolUse", decision r "hookEventName")
    Assert.Equal("deny", decision r "permissionDecision")
    Assert.Contains(part, decision r "permissionDecisionReason")

let private token = "ghp_" + "A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8"

let private folder (f: string -> unit) =
    let top = Registry.normalizePath (Path.Combine(Path.GetTempPath(), "copilot-" + Guid.NewGuid().ToString "N"))
    let ws = Path.Combine(top, "ws")
    write (at ws "pipeline.manifest.json") """{"host":"claude","hosts":["claude"]}"""
    try Registry.withStateDirectory (Path.Combine(top, "state")) (fun () -> f ws)
    finally TestHelpers.deleteTree top

let private running (f: string -> unit) = workspaceWith Ignores table "" true (fun ws -> dispatch ws; f ws)

[<Fact>]
let ``a block of an edit reaches Copilot as a denial with the reason, and Claude Code gets what it got`` () =
    folder (fun ws ->
        let r = hook "pre-edit" ws (writes (at ws "src/a.txt") $"key = {token}\n")
        denied "edit of src/a.txt blocked: the new text contains what looks like a secret" r
        Assert.Equal("", r.Err)
        let claude =
            """{"session_id":"s","transcript_path":"/t.jsonl","cwd":"CWD","permission_mode":"default","hook_event_name":"PreToolUse","tool_name":"Write","tool_input":{"file_path":PATH,"content":TEXT}}"""
                .Replace("PATH", quoted (at ws "src/a.txt")).Replace("TEXT", quoted $"key = {token}\n")
        let same = hook "pre-edit" ws claude
        Assert.Equal(2, same.Code)
        Assert.Equal("", same.Out)
        Assert.Equal(decision r "permissionDecisionReason", same.Err)
        // what a hook says beside a call that goes through is no denial
        passes (hook "pre-edit" ws (writes (at ws "src/a.txt") "plain\n")))

/// A payload with one more or one missing field, as another version may send it.
let private otherForms : (string -> string) list =
    [ fun p -> p.Replace("\"cwd\":\"CWD\"", "\"cwd\":\"CWD\",\"transcript_path\":\"/t.jsonl\"")
      fun p -> p.Replace("\"cwd\":\"CWD\"", "\"cwd\":\"CWD\",\"permission_mode\":\"default\"")
      fun p -> p.Replace("\"timestamp\":\"2026-12-26T", "\"timestamp\":1798301617,\"was\":\"2026-12-26T") ]

[<Fact>]
let ``the names of Copilot are read whatever else the payload holds`` () =
    let without (p: string) = Text.RegularExpressions.Regex.Replace(p, "\"timestamp\":\"[^\"]+\",", "")
    folder (fun ws ->
        write (at ws ".env") "KEY=1\n"
        write (at ws "src/a.txt") "one\ntwo\n"
        let bad =
            [ "pre-edit", "allowlist files", writes (at ws ".gitleaksignore") "x"
              "pre-edit", "looks like a secret", writes "src/a.txt" token
              "pre-edit", "looks like a secret", edits "src/a.txt" "one" token
              "pre-edit", "allowlist files", patches [ "*** Delete File: .gitleaksignore" ]
              "pre-read", "protected secret file", reads "Read" "{\"path\":\".env\"}"
              "pre-read", "protected secret file", reads "Grep" "{\"pattern\":\"KEY\",\"paths\":[\"src\",\".env\"]}" ]
        for event, part, payload in bad do
            for form in otherForms do denied part (hook event ws (form payload))
            // nothing says that Copilot sent it: blocked in the form of Claude Code, which stops the call in both
            let r = hook event ws (without payload)
            Assert.Equal((2, ""), (r.Code, r.Out))
            Assert.Contains(part, r.Err)
        // names of both in one call
        denied "allowlist files" (hook "pre-edit" ws (reads "Write" "{\"file_path\":\"src/a.txt\",\"path\":\".gitleaksignore\",\"file_text\":\"x\"}"))
        denied "looks like a secret" (hook "pre-edit" ws (reads "Write" $"{{\"file_path\":\"src/a.txt\",\"file_text\":\"{token}\"}}")))
    running (fun ws ->
        let file = at ws "apps/web/src/a.txt"
        for form in otherForms do denied "edit of tracked source" (hook "pre-edit" ws (form (edits file "a" "b"))))

[<Fact>]
let ``an edit whose file cannot be told is blocked while a run is open`` () =
    let odd =
        [ reads "Edit" "{\"input\":\"x\"}"; reads "Write" "{}"; reads "Edit" "\"no patch\""; reads "apply_patch" "{\"input\":\"x\"}"; reads "Write" "{\"path\":[\"a\"]}" ]
    running (fun ws ->
        for p in odd do denied "which file it changes cannot be told" (hook "pre-edit" ws p))
    folder (fun ws -> for p in odd do passes (hook "pre-edit" ws p))

[<Fact>]
let ``the names of Copilot reach every check of an edit`` () =
    folder (fun ws ->
        let manifest = """{"host":"claude","orchestration":{"secrets":{"allow":{"paths":[]}}}}"""
        write (at ws "pipeline.manifest.json") manifest
        write (at ws "src/a.txt") $"one\nold = {token}\n"
        denied "looks like a secret" (hook "pre-edit" ws (edits (at ws "src/b.txt") "one" token))
        // a value that is there already is not new
        passes (hook "pre-edit" ws (edits (at ws "src/a.txt") $"old = {token}" $"old = {token} # note"))
        denied "allowlist files" (hook "pre-edit" ws (writes (at ws ".gitleaksignore") "x"))
        // a path of the chat's own folder
        denied "allowlist files" (hook "pre-edit" (at ws "src") (writes "../.gitleaksignore" "x"))
        denied "edit of src/a.txt blocked" (hook "pre-edit" (at ws "src") (writes "a.txt" ("new " + token.Replace("A1b2", "Z9y8"))))
        denied "orchestration.secrets" (hook "pre-edit" ws (writes (at ws "pipeline.manifest.json") """{"host":"claude"}"""))
        denied "orchestration.secrets" (hook "pre-edit" ws (edits (at ws "pipeline.manifest.json") "\"paths\":[]" "\"paths\":[\"**\"]"))
        passes (hook "pre-edit" ws (edits (at ws "pipeline.manifest.json") "\"host\":\"claude\"" "\"host\":\"copilot\""))
        let state = Path.Combine(string (Path.GetDirectoryName ws), "state")
        denied "the per-user state" (hook "pre-edit" ws (writes (Path.Combine(state, "runs", "p", "s1", "r1.answers.json")) "{}"))
        denied "the decision records" (hook "pre-edit" ws (writes (at ws ".agents/gate-decisions/x.json") "{}")))

[<Fact>]
let ``the edit guard of an open run knows the file, the agent and the chat of the card`` () =
    running (fun ws ->
        let file = at ws "apps/web/src/a.txt"
        let main = edits file "a" "b"
        denied "edit of tracked source apps/web/src/a.txt" (hook "pre-edit" ws main)
        passes (hook "pre-edit" ws (fromAgent main))
        // the chat that a card was started in, by the id reins gave it
        let card = (Attempts.ofRun (runOf ws card1) |> List.last).AgentChat.Value
        passes (hook "pre-edit" ws (main.Replace(chat, card)))
        for from in [ fromAgent; (fun p -> p.Replace(chat, card)) ] do
            denied ".git/" (hook "pre-edit" ws (from (writes (at ws "apps/web/.git/hooks/pre-commit") "x")))
            denied "a file only reins writes" (hook "pre-edit" ws (from (writes (at ws "_code_agent/s1/runs/fan__impl__1/run.json") "{}")))
        // a card that is closed gives its chat nothing any more
        Assert.True(Result.isOk (Runs.abortRun (Runs.sessionDir ws session) card1))
        denied "was the session of card fan__impl__1" (hook "pre-edit" ws (main.Replace(chat, card))))

[<Fact>]
let ``a patch is checked file by file`` () =
    folder (fun ws ->
        write (at ws "src/a.txt") "one\ntwo\n"
        write (at ws ".gitleaksignore") "x\n"
        passes (hook "pre-edit" ws (patches [ "*** Add File: n.txt"; "+x"; "*** Update File: src/a.txt"; "@@"; " one"; "-two"; "+three" ]))
        let harmless = [ "*** Add File: n.txt"; "+x" ]
        denied "edit of src/a.txt blocked: the new text contains" (hook "pre-edit" ws (patches (harmless @ [ "*** Update File: src/a.txt"; "@@"; "-two"; $"+{token}" ])))
        denied "edit of k.txt blocked: the new text contains" (hook "pre-edit" ws (patches (harmless @ [ "*** Add File: k.txt"; $"+{token}" ])))
        for lines in
            [ [ "*** Delete File: .gitleaksignore" ]
              // a header may stand after blanks where no text of a file can stand
              [ "  *** Delete File: .gitleaksignore  " ]
              [ "*** Update File: .gitleaksignore"; "@@"; "-x"; "+y" ]
              [ "*** Update File: src/a.txt"; "*** Move to: .gitleaksignore"; "@@"; "-two"; "+y" ]
              [ "*** Update File: .gitleaksignore"; "*** Move to: b.txt"; "@@"; "-x"; "+y" ]
              // the line after the header of a change is trimmed
              [ "*** Update File: src/a.txt"; " *** Move to: .gitleaksignore"; "@@"; "-two"; "+y" ]
              [ "*** Update File: src/a.txt"; "\t*** Move to: .gitleaksignore"; "@@"; "-two"; "+y" ]
              [ "*** Update File: src/a.txt"; "\u00a0*** Move to: .gitleaksignore \t"; "@@"; "-two"; "+y" ]
              // a lone CR ends a line too
              [ "*** Add File: m.txt"; "+x\r*** Delete File: .gitleaksignore" ]
              [ "*** Add File: m.txt\r+x\r\n*** Update File: .gitleaksignore\r@@\r-x\r+y" ] ] do
            denied "allowlist files" (hook "pre-edit" ws (patches (harmless @ lines)))
        // a line of the file that only looks like a header
        passes (hook "pre-edit" ws (patches [ "*** Update File: src/a.txt"; "@@"; " *** Delete File: .gitleaksignore"; "-two"; "+three" ]))
        passes (hook "pre-edit" ws (patches [ "*** Update File: src/a.txt"; "@@"; " *** Move to: .gitleaksignore"; "-two"; "+three" ]))
        passes (hook "pre-edit" ws (patches [ "*** Add File: doc.md"; "+*** Delete File: .gitleaksignore" ])))
    running (fun ws ->
        denied "edit of tracked source apps/web/src/a.txt" (hook "pre-edit" ws (patches [ "*** Add File: apps/web/n.txt"; "+x"; "*** Delete File: apps/web/src/a.txt" ]))
        denied "edit of tracked source apps/web/src/a.txt" (hook "pre-edit" ws (patches [ "*** Add File: apps/web/n.txt"; "+x\r*** Delete File: apps/web/src/a.txt" ])))

[<Fact>]
let ``the time to read a patch grows with its length and not faster`` () =
    let text (n: int) = "*** Begin Patch\n*** Update File: src/a.txt\n" + String.replicate n "@@\n x\n-y\n+z\n" + "*** End Patch\n"
    let read (n: int) =
        let t = text n
        let watch = Diagnostics.Stopwatch.StartNew()
        let f = CopilotHost.patchFiles t |> Assert.Single
        Assert.Equal(n, f.Edits.Length)
        watch.Elapsed.TotalSeconds
    read 1_000 |> ignore
    // sixteen times the length took 200 times as long; a busy computer is no reason to fail
    let small = List.min [ for _ in 1..3 -> read 10_000 ]
    let large = List.min [ for _ in 1..3 -> read 160_000 ]
    Assert.True(large < 1.0 + small * 80.0, $"{small} s, {large} s")

[<Fact>]
let ``a patch of the manifest must show what it does to the settings for secrets`` () =
    folder (fun ws ->
        let manifest = "{\n  \"host\": \"claude\",\n  \"orchestration\": {\n    \"secrets\": {\n      \"allow\": []\n    }\n  }\n}\n"
        write (at ws "pipeline.manifest.json") manifest
        let patch (lines: string list) = hook "pre-edit" ws (patches ("*** Update File: pipeline.manifest.json" :: "@@" :: lines))
        passes (patch [ "-  \"host\": \"claude\","; "+  \"host\": \"copilot\"," ])
        denied "it changes orchestration.secrets" (patch [ "-      \"allow\": []"; "+      \"allow\": [\"*\"]" ])
        // Copilot also takes lines that differ in blanks, and puts text without old lines at the end
        for lines in [ [ "-          \"allow\": []"; "+      \"allow\": [\"*\"]" ]; [ "+x" ] ] do denied "cannot be told" (patch lines)
        denied "it changes orchestration.secrets" (hook "pre-edit" ws (patches [ "*** Delete File: pipeline.manifest.json" ]))
        denied "cannot be told" (hook "pre-edit" ws (patches [ "*** Update File: other.json"; "*** Move to: pipeline.manifest.json" ]))
        // line ends of Windows are no difference
        write (at ws "pipeline.manifest.json") (manifest.Replace("\n", "\r\n"))
        passes (patch [ " {"; "-  \"host\": \"claude\","; "+  \"host\": \"copilot\"," ]))

[<Fact>]
let ``a protected file is not read, whatever name its path has`` () =
    folder (fun ws ->
        write (at ws ".env") "KEY=1\n"
        write (at ws "src/a.txt") "a\n"
        let env, src = quoted (at ws ".env"), quoted (at ws "src")
        denied "protected secret file" (hook "pre-read" ws (reads "Read" $"{{\"path\":{env}}}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Read" "{\"path\":\".env\",\"view_range\":[1,1]}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Grep" $"{{\"pattern\":\"KEY\",\"paths\":{env},\"output_mode\":\"content\"}}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Grep" $"{{\"pattern\":\"KEY\",\"paths\":[{src},{env}]}}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Glob" $"{{\"pattern\":\"*\",\"paths\":[{src},{env}]}}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Grep" $"{{\"pattern\":\"KEY\",\"paths\":{src},\"glob\":\".env*\"}}"))
        // one text is split at its blanks, also inside a list
        denied "protected secret file" (hook "pre-read" ws (reads "Grep" "{\"pattern\":\"KEY\",\"paths\":\"src .env\"}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Grep" "{\"pattern\":\"KEY\",\"paths\":[\"src .env\"]}"))
        denied "protected secret file" (hook "pre-read" ws (reads "Glob" "{\"pattern\":\"*\",\"paths\":\".env  src\"}"))
        write (at ws "my docs/.env") "KEY=1\n"
        denied "protected secret file" (hook "pre-read" ws (reads "Grep" "{\"pattern\":\"KEY\",\"paths\":\"my docs/.env\"}"))
        passes (hook "pre-read" ws (reads "Read" $"{{\"path\":{src}}}"))
        passes (hook "pre-read" ws (reads "Grep" $"{{\"pattern\":\"KEY\",\"paths\":[{src}]}}"))
        passes (hook "pre-read" ws (reads "Grep" "{\"pattern\":\"KEY\"}")))

[<Fact>]
let ``a command is blocked with the reason, and a secret in its output is told to the agent`` () =
    folder (fun ws ->
        denied "Bash command blocked" (hook "pre-bash" ws (runs $"curl -H 'x: {token}' localhost"))
        passes (hook "pre-bash" ws (runs "cat a.txt"))
        let r = hook "post-tool" ws (gave $"key {token}\n<shellId: 0 completed with exit code 0>")
        Assert.Equal(0, r.Code)
        Assert.Contains("the output of Bash contains what looks like a secret", field r "additionalContext")
        Assert.DoesNotContain(token, r.Out)
        passes (hook "post-tool" ws (gave "nothing")))
    running (fun ws -> denied "Bash command blocked: it" (hook "pre-bash" ws (runs "reins hook prompt-submit")))

/// The gate of run r1 waits for the word of the chat that showed it, `shownIn`.
let private withGate (shownIn: string option) (f: string -> RunGuard.RunLock -> unit) =
    folder (fun ws ->
        HubDataTests.paused ws "s1"
        let l = HubDataTests.lock ws "s1" [ "review-spec", DateTime.UtcNow.AddMinutes(-1.0).ToString "o" ]
        let l = { l with OpenGates = l.OpenGates |> List.map (fun g -> { g with Chat = shownIn }) }
        HubDataTests.writeLock ws l
        f ws l)

[<Fact>]
let ``an answer in a chat of Copilot is no proof: it is not recorded, and the hook says where to answer`` () =
    withGate (Some chat) (fun ws l ->
        for prompt in [ "approve"; "s1 review-spec approve" ] do
            let r = hook "prompt-submit" ws (says prompt)
            Assert.Equal(0, r.Code)
            let told = field r "additionalContext"
            Assert.Contains("nothing was recorded from this message", told)
            Assert.Contains("gate review-spec of session s1", told)
            Assert.Contains("--sign", told)
            Assert.DoesNotContain("recorded your answer", told)
        Assert.Empty(RunGuard.readAnswers ws "s1" "r1")
        Assert.True(Result.isError (Steps.verdictSource (Some l) None (fun () -> RunGuard.readAnswers ws "s1" "r1") "review-spec" "approve"))
        // an agent is told nothing of it
        Assert.DoesNotContain("--sign", (hook "prompt-submit" ws (fromAgent (says "approve"))).Out)
        // where no answer is bound to a chat there is nothing to say, and the answer stays unattested as before
        HubDataTests.writeLock ws { l with Attest = RunGuard.attestNone }
        Assert.DoesNotContain("--sign", (hook "prompt-submit" ws (says "approve")).Out)
        Assert.Equal(Ok "unattested", Steps.verdictSource (Some { l with Attest = RunGuard.attestNone }) None (fun () -> []) "review-spec" "approve"))

[<Fact>]
let ``an answer in another form of the payload of Copilot is still none`` () =
    withGate (Some chat) (fun ws _ ->
        for form in otherForms do Assert.Contains("nothing was recorded", (hook "prompt-submit" ws (form (says "approve"))).Out)
        Assert.Empty(RunGuard.readAnswers ws "s1" "r1"))

[<Fact>]
let ``a chat of Copilot does not take a gate over from the chat of the human`` () =
    withGate (Some "chat-main") (fun ws _ ->
        let now = DateTime.UtcNow
        Assert.Equal(Ok(), RunGuard.writeChatBinding ws "s1" "chat-main" now)
        passes (hook "pre-bash" ws (runs "reins step next s1"))
        Assert.Equal(Some "chat-main", RunGuard.chatBinding ws "s1" now))

[<Fact>]
let ``what is said beside a message or at the start reaches the agent of Copilot`` () =
    withGate None (fun ws _ ->
        for r, part in [ hook "prompt-submit" ws (says "hello"), "workspace: ws"; hook "session-start" ws starts, "reins" ] do
            Assert.Equal(0, r.Code)
            Assert.Contains(part, field r "additionalContext")
        // a message with a secret does not go out: Copilot knows this form
        let r = hook "prompt-submit" ws (says $"use {token}")
        Assert.Equal("block", field r "decision")
        Assert.Contains("your message was not sent", field r "reason"))

[<Fact>]
let ``an edit that cannot be checked in time is blocked on Copilot while a run is open, and passes otherwise`` () =
    use never = new Threading.ManualResetEventSlim()
    let slow (ws: string) (text: string) =
        let p = Hooks.parsePayload (recorded ws text)
        Hooks.within 1 60_000 "pre-edit" p (fun _ -> never.Wait(); { Out = ""; Err = ""; Code = 0 }) |> Hooks.answerOf p
    let one = [ "*** Add File: a.txt"; "+a" ]
    try
        running (fun ws ->
            for text in [ patches one; patches (one @ [ "*** Add File: b.txt"; "+b" ]); writes "a.txt" "a" ] do
                denied "the edit could not be checked" (slow ws text)
            // Claude Code: as before
            let claude = $"{{\"session_id\":\"s\",\"transcript_path\":\"/t.jsonl\",\"cwd\":\"CWD\",\"tool_name\":\"Write\",\"tool_input\":{{\"file_path\":\"a.txt\",\"content\":\"a\"}}}}"
            Assert.Equal((0, ""), (let r = slow ws claude in r.Code, r.Out)))
        folder (fun ws -> Assert.Equal("", (slow ws (patches one)).Out))
    finally never.Set()

[<Fact>]
let ``step next says beside a card for Copilot why no hook runs in its session`` () =
    folder (fun ws ->
        let config = at ws "home/config.json"
        let trust (folders: string list) = write config ("// managed by the program\n{\n \"trustedFolders\": [" + String.Join(",", folders |> List.map quoted) + "]\n}")
        let says () = CopilotHost.hooksWarning config ws "copilot" true |> Option.defaultValue ""
        Assert.Contains("no hook of reins checks what Copilot does here", says ())
        Assert.True(Settings.applyClaudeHooks ws (Settings.ourHookSpecs "Bash"))
        // Copilot never ran here, a broken file, and another folder
        Assert.Contains($"does not list {ws} as a trusted folder", says ())
        write config "{broken"
        Assert.Contains("trusted folder", says ())
        for no in [ []; [ at ws "sub" ]; [ ws + "-other" ]; [ "" ] ] do
            trust no
            Assert.Contains("trusted folder", says ())
        for yes in [ ws; string (Path.GetDirectoryName ws) ] do
            trust [ at ws "sub"; yes ]
            Assert.Equal("", says ())
        Assert.Equal(None, CopilotHost.hooksWarning config (at ws "home") "claude" true)
        Assert.Equal(None, CopilotHost.hooksWarning config (at ws "home") "copilot" false)
        // Copilot takes a linked worktree for its checkout
        makeRepo (at ws "main")
        git (at ws "main") [ "worktree"; "add"; "-q"; at ws "copy" ] |> ignore
        trust [ at ws "main" ]
        Assert.True(CopilotHost.trusts config (at ws "copy"))
        trust [ at ws "copy" ]
        Assert.False(CopilotHost.trusts config (at ws "main")))

[<Fact>]
let ``step next prints that line with the card`` () =
    running (fun ws ->
        let psi = Diagnostics.ProcessStartInfo((Tools.resolveExecutable "dotnet").Value, WorkingDirectory = ws, RedirectStandardOutput = true, RedirectStandardError = true)
        for a in [ Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll"); "step"; "next"; session ] do psi.ArgumentList.Add a
        let top = string (Path.GetDirectoryName ws)
        for name, place in [ "AGENTIC_PIPELINE_HOME", "state"; "HOME", "home"; "USERPROFILE", "home"; "COPILOT_HOME", "copilot"; "CLAUDE_CONFIG_DIR", "claude" ] do
            psi.Environment[name] <- Path.Combine(top, place)
        use p = Diagnostics.Process.Start psi
        let err = p.StandardError.ReadToEndAsync()
        let out = p.StandardOutput.ReadToEnd()
        p.WaitForExit()
        Assert.True((p.ExitCode = 0), out + err.Result)
        Assert.Contains("WARN no hook of reins checks what Copilot does here", out))
