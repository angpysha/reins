module Agentic.Tool.Tests.UsageTests

// Spec 020 stage 2: what the agents of a session spent (Usage.fs, UsageLogs.fs, UsageView.fs; contracts/usage-json.md).
// Every log here is written by the test. The folders of the hosts are replaced, so no chat of this machine is ever read.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.HubDataTests

// ---------------------------------------------------------------------------
// Logs
// ---------------------------------------------------------------------------

/// 2026-11-10 is a day with a price for every model used here.
let private start = DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc)
let private at (minutes: float) = start.AddMinutes minutes
let private iso (t: DateTime) = t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", Globalization.CultureInfo.InvariantCulture)

let private chatA = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa"
let private chatB = "bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb"
let private opus = "claude-opus-5-5"

let inline private (=>) (key: string) (value: 'a) : string * obj = key, box value

let private json (fields: (string * obj) list) : JsonObject =
    let o = JsonObject()
    for (k, v) in fields do
        o[k] <-
            match v with
            | :? JsonNode as n -> n
            | :? string as s -> JsonValue.Create s
            | :? int as i -> JsonValue.Create i
            | :? int64 as i -> JsonValue.Create i
            | :? bool as b -> JsonValue.Create b
            | _ -> null
    o

/// input, cache read, 5m write, 1h write, output
let private numbers (i: int, read: int, w5: int, w1: int, out: int) : (string * obj) list =
    [ "input_tokens" => i; "cache_read_input_tokens" => read; "cache_creation_input_tokens" => w5 + w1
      "cache_creation" => json [ "ephemeral_5m_input_tokens" => w5; "ephemeral_1h_input_tokens" => w1 ]; "output_tokens" => out ]

let private answerWith (id: string) (t: DateTime) (model: string) (usage: (string * obj) list) : string =
    let message = json [ "id" => id; "model" => model; "role" => "assistant"; "content" => JsonArray(json [ "type" => "text"; "text" => "done" ]); "usage" => json usage ]
    (json [ "type" => "assistant"; "timestamp" => iso t; "sessionId" => chatA; "message" => message ]).ToJsonString()

let private answer (id: string) (t: DateTime) (out: int) : string = answerWith id t opus (numbers (0, 0, 0, 0, out))

let private userText (t: DateTime) (text: string) : string =
    (json [ "type" => "user"; "timestamp" => iso t; "message" => json [ "role" => "user"; "content" => text ] ]).ToJsonString()

/// A message to an agent that is at work.
let private queued (t: DateTime) (text: string) : string =
    (json [ "type" => "attachment"; "timestamp" => iso t; "attachment" => json [ "type" => "queued_command"; "prompt" => text; "origin" => json [ "kind" => "coordinator" ] ] ]).ToJsonString()

let private prompt (mark: string) = $"Read and follow the brief at x/brief.md. Write the handoff exactly where it says. {Attempts.markText mark}"

/// What Copilot CLI writes for a call, and at the end of a chat.
let private record (id: string) (t: DateTime) (input: int) (read: int) (written: int) (out: int) (nano: int64) =
    let usage =
        json [ "model" => "gpt-6-luna"; "inputTokens" => input; "cacheReadTokens" => read; "cacheWriteTokens" => written; "outputTokens" => out; "reasoningTokens" => 1; "cost" => 1; "aiCreditsStatus" => "complete"
               "accounting" => json [ "usageId" => id ]; "copilotUsage" => json [ "totalNanoAiu" => nano ] ]
    (json [ "type" => "session.usage_record"; "id" => "e" + id; "timestamp" => iso t; "data" => json [ "usage" => usage ] ]).ToJsonString()

let private shutdown (t: DateTime) (out: int) =
    let metrics = json [ "requests" => json [ "count" => 3; "cost" => 1 ]; "usage" => json [ "inputTokens" => 100; "cacheReadTokens" => 60; "cacheWriteTokens" => 0; "outputTokens" => out; "reasoningTokens" => 0 ] ]
    (json [ "type" => "session.shutdown"; "timestamp" => iso t; "data" => json [ "modelMetrics" => json [ "gpt-6-luna" => metrics ] ] ]).ToJsonString()

type private Host =
    { Root: string
      Claude: string
      Copilot: string }

    member h.Chat(chat: string) = Path.Combine(h.Claude, "-work-shop", chat + ".jsonl")
    member h.Agent(chat: string, id: string) = Path.Combine(h.Claude, "-work-shop", chat, "subagents", $"agent-{id}.jsonl")
    member h.Events(chat: string) = Path.Combine(h.Copilot, chat, "events.jsonl")

let private lines (path: string) (xs: string list) = write path (String.Join("\n", xs) + "\n")
let private append (path: string) (xs: string list) = File.AppendAllText(path, String.Join("\n", xs) + "\n")

let private metaFile (h: Host) (chat: string) (id: string) = h.Agent(chat, id).Replace(".jsonl", ".meta.json")

let private writeMeta (h: Host) (chat: string) (id: string) (kind: string) (parent: string option) (description: string) =
    let meta = json [ "agentType" => kind; "description" => description ]
    parent |> Option.iter (fun p -> meta["parentAgentId"] <- JsonValue.Create p)
    write (metaFile h chat id) (meta.ToJsonString())

let private agentLog (h: Host) (chat: string) (id: string) (kind: string) (parent: string option) (xs: string list) =
    lines (h.Agent(chat, id)) xs
    writeMeta h chat id kind parent "a task"

let private withHost (f: Host -> string -> unit) =
    withRoot (fun root ->
        let h = { Root = root; Claude = Path.Combine(root, "claude", "projects"); Copilot = Path.Combine(root, "copilot", "session-state") }
        let ws = Path.Combine(root, "ws")
        setManifest ws """{"host":"claude","hosts":["claude"],"project":{"name":"shop"}}"""
        UsageLogs.withRoots { Claude = h.Claude; Copilot = h.Copilot } (fun () -> f h ws))

// ---------------------------------------------------------------------------
// Sessions
// ---------------------------------------------------------------------------

type private Try = { Mark: string; Out: DateTime; Done: DateTime option }

let private inChat (chat: string) : Attempts.Chat option = Some { Host = Attempts.claude; Id = chat }

/// A card with its attempts, as `step next` and `step done` leave them.
let private cardOn (host: string) (agentChat: string option) (chat: Attempts.Chat option) (ws: string) (session: string) (key: string) (agent: string) (tries: Try list) =
    let sdir = Runs.sessionDir ws session
    let isGate = agent = "human"
    let n: Runs.NewRun =
        { Key = key; Session = session; EngineRunId = Some "r1"; StepId = key; TaskId = None; Role = (if isGate then "gate" else "implement"); Agent = agent; AgentLayer = "core"
          Isolation = (if isGate then "human" else "native-subagent"); Host = host; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
    let run, _ = Runs.newRun tries.Head.Out n
    for (i, t) in List.indexed tries do
        Attempts.add t.Out chat { run with Attempt = i + 1 } host agent (if isGate then None else Some t.Mark) agentChat run.Extra
        t.Done |> Option.iter (fun d -> Attempts.markDone d chat run)
    Runs.writeRun sdir { run with State = RunState.Dispatched; Attempt = tries.Length; DispatchedAt = Some(Runs.utcStamp (List.last tries).Out) }

let private card = cardOn "claude" None

/// The session opened at `opened`. The time is put where a first collection keeps it: the creation time of a folder cannot
/// be set on Linux.
let private sessionAt (ws: string) (session: string) (opened: DateTime) =
    let sdir = Runs.sessionDir ws session
    write (Path.Combine(sdir, "state.json"))
        ("""{"created":"CREATED","status":"in_progress","workflow":{"id":"wf","run_id":"r1","status":"paused"}}""".Replace("CREATED", iso opened))
    write (Path.Combine(ws, ".specify", "workflows", "runs", "r1", "state.json")) """{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"x","error":null}"""
    let state = """{"version":1,"opened":"OPENED","logs":[]}""".Replace("OPENED", iso opened)
    Assert.True(Result.isOk (Registry.writeUserState (Usage.statePath ws session).Value state))

let private collect (ws: string) (session: string) : Usage.Document =
    match Usage.collect ws session (at 600.0) with
    | Ok(Usage.Written d) ->
        // what the others read is what was collected
        match Usage.read (Runs.sessionDir ws session) with
        | Usage.Collected stored -> Assert.Equal<Usage.RunUsage list>(d.Runs |> List.map (fun r -> r), stored.Runs); d
        | other -> failwith $"usage.json: {other}"
    | other -> failwith $"collect: {other}"

let private attemptsOf (d: Usage.Document) (key: string) = (d.Runs |> List.find (fun r -> r.Key = key)).Attempts
let private outputOf (a: Usage.AttemptUsage) = a.Amounts |> List.sumBy (fun x -> x.Output)
let private outputs (d: Usage.Document) (key: string) = attemptsOf d key |> List.map outputOf
let private links (d: Usage.Document) (key: string) = attemptsOf d key |> List.map (fun a -> Usage.linkName a.Link)
let private main (d: Usage.Document) = d.Orchestration |> List.sumBy (fun x -> x.Output)

let private m1, m2, m3, m4, m5 = "aaaaaaaaa2", "bbbbbbbbb3", "ccccccccc4", "ddddddddd5", "eeeeeeeee6"

/// Two parallel cards in one chat. `plan` was refused and sent on to the agent that was still running; it started an agent of
/// its own. Somebody started a developer outside reins, a second session works in the same chat, and the chat goes on after
/// both. Every output is another power of two, so a sum says which calls are in it.
let private busy (h: Host) (ws: string) =
    sessionAt ws "s1" (at 0.0)
    sessionAt ws "s2" (at 0.0)
    card (inChat chatA) ws "s1" "plan" "developer" [ { Mark = m1; Out = at 2.0; Done = Some(at 10.0) }; { Mark = m2; Out = at 11.0; Done = Some(at 20.0) } ]
    card (inChat chatA) ws "s1" "code" "developer" [ { Mark = m3; Out = at 2.0; Done = Some(at 12.0) } ]
    card (inChat chatA) ws "s1" "gate" "human" [ { Mark = ""; Out = at 21.0; Done = Some(at 30.0) } ]
    card (inChat chatA) ws "s2" "plan" "developer" [ { Mark = m4; Out = at 40.0; Done = Some(at 50.0) } ]
    agentLog h chatA "a1" "developer" None
        [ userText (at 2.1) (prompt m1); answer "msg_1" (at 3.0) 1; answer "msg_2" (at 9.0) 2
          queued (at 11.1) ("Refused. " + prompt m2); answer "msg_3" (at 12.0) 4 ]
    agentLog h chatA "a2" "developer" None [ userText (at 2.2) (prompt m3); answer "msg_4" (at 4.0) 8 ]
    agentLog h chatA "a3" "Explore" (Some "a1") [ userText (at 5.0) "Look at the tests"; answer "msg_5" (at 5.1) 16 ]
    agentLog h chatA "a4" "developer" None [ userText (at 6.0) "Something else"; answer "msg_6" (at 6.1) 32 ]
    agentLog h chatA "a5" "developer" None [ userText (at 40.1) (prompt m4); answer "msg_7" (at 41.0) 64 ]
    lines (h.Chat chatA)
        [ userText (at -30.0) "hello"; answer "msg_a" (at -20.0) 128; answer "msg_b" (at 1.0) 256
          // the mark stands in the main chat too: it says nothing about whose the calls there are
          userText (at 1.5) (prompt m1); answer "msg_c" (at 15.0) 512; answer "msg_d" (at 25.0) 1024; answer "msg_e" (at 35.0) 2048; answer "msg_f" (at 70.0) 4096 ]

[<Fact>]
let ``SC-006 parallel cards, a retry in a running agent and an agent outside reins: each card has its own calls only`` () =
    withHost (fun h ws ->
        busy h ws
        let d = collect ws "s1"
        // the agent that plan started counts for the attempt that started it
        Assert.Equal<int64 list>([ 1L + 2L + 16L; 4L ], outputs d "plan")
        Assert.Equal<int64 list>([ 8L ], outputs d "code")
        Assert.Equal<string list>([ "exact"; "exact" ], links d "plan")
        // from the start of the session to its last step command
        Assert.Equal(256L + 512L + 1024L, main d)
        Assert.Equal<string list>([ "code"; "plan" ], d.Runs |> List.map (fun r -> r.Key))
        Assert.Equal(1L + 2L + 4L + 8L + 16L + 256L + 512L + 1024L, (Usage.sumOf (Usage.allAmounts d)).Output)
        Assert.Empty d.Problems
        let other = collect ws "s2"
        Assert.Equal<int64 list>([ 64L ], outputs other "plan")
        Assert.Equal(2048L, main other))

[<Fact>]
let ``SC-007 collecting again, a resumed chat and a deleted log change no number`` () =
    withHost (fun h ws ->
        busy h ws
        let numbers (d: Usage.Document) = d.Runs, d.Orchestration
        let first = collect ws "s1"
        Assert.Equal(numbers first, numbers (collect ws "s1"))
        // the chat goes on in a new file with the old messages in it, under its new id; the session is continued there
        let copied = File.ReadAllLines(h.Chat chatA) |> Array.toList |> List.map (fun l -> l.Replace(chatA, chatB))
        lines (h.Chat chatB) (copied @ [ answer "msg_g" (at 80.0) 8192 ])
        agentLog h chatB "a1" "developer" None (File.ReadAllLines(h.Agent(chatA, "a1")) |> Array.toList)
        card (inChat chatB) ws "s1" "late" "developer" [ { Mark = m5; Out = at 90.0; Done = None } ]
        let resumed = collect ws "s1"
        Assert.Equal<Usage.RunUsage list>(first.Runs, resumed.Runs |> List.filter (fun r -> r.Key <> "late"))
        // what the chat did up to the new card is the session's work now, and the copies count once
        Assert.Equal(main first + 4096L + 8192L, main resumed)
        Directory.Delete(h.Claude, true)
        let gone = collect ws "s1"
        Assert.Equal(numbers resumed, numbers gone)
        Assert.Contains(gone.Problems, fun p -> p.Contains "log file(s) are gone")
        // the calls themselves are lost as well: the numbers of the file stay
        File.Delete (Usage.statePath ws "s1").Value
        let kept = collect ws "s1"
        let counted (d: Usage.Document) = d.Runs |> List.map (fun r -> r.Key, r.Attempts |> List.map (fun a -> a.Amounts)), d.Orchestration
        Assert.Equal(counted resumed, counted kept)
        Assert.Contains(kept.Problems, fun p -> p.Contains "earlier collection are kept"))

/// Every file below `dir` as one text.
let private everything (dir: string) = String.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories) |> Array.map (fun f -> f + "\n" + File.ReadAllText f))

let private cli (ws: string) (args: string list) : int * string =
    use out = new StringWriter()
    let code = UsageView.runCli ws (at 600.0) out out args
    code, out.ToString()

[<Fact>]
let ``SC-008 but for the short name of an agent no sentence of a chat is in usage.json, the per-user state, the hub document or any output`` () =
    withHost (fun h ws ->
        let secret = "The owner said: zebra lamp"
        let known = [ "zebra"; "owner said" ]
        busy h ws
        // a project folder is named after a path: that is private too
        let project = Path.Combine(h.Claude, "-work-zebra-project")
        Directory.Move(Path.Combine(h.Claude, "-work-shop"), project)
        let chat = Path.Combine(project, chatA + ".jsonl")
        let agent = Path.Combine(project, chatA, "subagents", "agent-a1.jsonl")
        let usage = json (numbers (1, 1, 1, 1, 1))
        for name in [ "speed"; "service_tier"; "inference_geo" ] do usage[name] <- JsonValue.Create secret
        let message (id: string) = json [ "id" => id; "model" => secret; "role" => secret; "stop_reason" => secret; "content" => JsonArray(json [ "type" => "text"; "text" => secret ], json [ "type" => "thinking"; "thinking" => secret ]); "usage" => usage.DeepClone() ]
        let odd (id: string) = json [ "type" => "assistant"; "timestamp" => iso (at 12.5); "cwd" => secret; "gitBranch" => secret; "slug" => secret; "requestId" => secret; "uuid" => secret; "message" => message id ]
        let damaged = """{"type":"assistant","message":{"usage":{},"content":"The owner said: zebra lamp" """
        let result = json [ "type" => "user"; "timestamp" => iso (at 5.0); "toolUseResult" => secret; "message" => json [ "content" => JsonArray(json [ "type" => "tool_result"; "content" => secret + Attempts.markText m1 ]) ] ]
        for (file, id) in [ chat, secret; agent, secret + "2" ] do append file [ (odd id).ToJsonString(); damaged; result.ToJsonString(); userText (at 5.0) secret; queued (at 5.0) secret; secret ]
        write (agent.Replace(".jsonl", ".meta.json")) (json [ "agentType" => secret; "description" => "Write the plan"; "prompt" => secret; "name" => secret; "parentAgentId" => secret ] |> string)
        // a file that is no log at all, named like one
        write (Path.Combine(project, chatA, "subagents", "agent-zebra lamp.jsonl")) secret
        setManifest ws """{"host":"claude","hosts":["claude"],"project":{"name":"shop"},"usage":{"limits":{"session_tokens":1,"session_usd":0.0001}}}"""
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 19L; 5L ], outputs d "plan")
        Assert.Contains(d.Problems, fun p -> p.StartsWith "2 damaged line(s)")
        // what is no type and no parent does not cost the agent its name
        Assert.Contains((attemptsOf d "plan").Head.Agents, fun a -> a.Title = Some "Write the plan" && a.Agent = "" && a.Parent.IsNone)
        let hub = build [ ws ]
        let _, collected = cli ws [ "collect" ]
        let _, table = cli ws [ "show"; "s1" ]
        let _, asJson = cli ws [ "show"; "s1"; "--json" ]
        let warnings = String.Join("\n", Usage.limitWarnings ws "s1")
        Assert.Contains("over usage.limits.session_tokens", warnings)
        for (what, text) in
            [ "the workspace", everything ws; "the per-user state", everything (Path.Combine(h.Root, "state")); "the hub document", hub.ToJsonString()
              "usage collect", collected; "usage show", table; "usage show --json", asJson; "the warnings", warnings ] do
            Assert.True(text.Length > 100, $"{what} is empty")
            for k in known do Assert.False(text.Contains(k, StringComparison.OrdinalIgnoreCase), $"{what} holds a sentence of the chat")
        // neither the ids of the chats nor the marks are shown to anybody
        for (what, text) in [ "the hub document", hub.ToJsonString(); "usage collect", collected; "usage show", table; "usage show --json", asJson ] do
            for id in [ chatA; m1; m3 ] do Assert.False(text.Contains id, $"{what} shows the id of a chat or a mark"))

[<Fact>]
let ``SC-008 the same for a Copilot chat`` () =
    withHost (fun h ws ->
        let secret = "The owner said: zebra lamp"
        sessionAt ws "s1" (at 0.0)
        cardOn "copilot" (Some chatB) (Some { Host = Attempts.copilot; Id = chatA }) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        let forged = (record secret (at 2.0) 100 60 10 5 1L).Replace("gpt-6-luna", secret).Replace("complete", secret)
        let texts = json [ "type" => "assistant.message"; "timestamp" => iso (at 2.0); "data" => json [ "content" => secret; "cwd" => secret ] ]
        let damaged = """{"type":"session.usage_record","data":{"x":"The owner said: zebra lamp" """
        for chat in [ chatA; chatB ] do
            lines (h.Events chat) [ texts.ToJsonString(); forged; damaged; secret; (shutdown (at 4.0) 6).Replace("gpt-6-luna", secret) ]
        // and one that has nothing but the total
        cardOn "copilot" (Some "dddddddd-4444-4444-8444-dddddddddddd") None ws "s1" "two" "developer" [ { Mark = m2; Out = at 1.0; Done = None } ]
        lines (h.Events "dddddddd-4444-4444-8444-dddddddddddd") [ (shutdown (at 4.0) 6).Replace("gpt-6-luna", secret) ]
        let d = collect ws "s1"
        Assert.Equal<(string * int64) list>([ "unknown", 5L; "unknown", 6L ], [ "one"; "two" ] |> List.collect (attemptsOf d) |> List.collect (fun a -> a.Amounts) |> List.map (fun a -> a.Model, a.Output))
        for text in [ everything ws; everything (Path.Combine(h.Root, "state")); (build [ ws ]).ToJsonString(); snd (cli ws [ "collect" ]); snd (cli ws [ "show" ]); snd (cli ws [ "show"; "--json" ]) ] do
            Assert.True(text.Length > 100)
            Assert.False(text.Contains("zebra", StringComparison.OrdinalIgnoreCase) || text.Contains("owner said", StringComparison.OrdinalIgnoreCase)))

// ---------------------------------------------------------------------------
// Links (FR-029)
// ---------------------------------------------------------------------------

[<Fact>]
let ``an agent without a mark is found by time when one card fits, and by nothing when two do`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "architect" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        card (inChat chatA) ws "s1" "two" "developer" [ { Mark = m2; Out = at 1.0; Done = Some(at 9.0) } ]
        card (inChat chatA) ws "s1" "three" "developer" [ { Mark = m3; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Chat chatA) [ answer "msg_m" (at 5.0) 128 ]
        agentLog h chatA "a1" "architect" None [ userText (at 2.0) "Do the design"; answer "msg_1" (at 3.0) 1 ]
        agentLog h chatA "a2" "developer" None [ userText (at 2.0) "Do the code"; answer "msg_2" (at 3.0) 2 ]
        // another type, and one started before any card
        agentLog h chatA "a3" "Explore" None [ userText (at 2.0) "Look around"; answer "msg_3" (at 3.0) 4 ]
        agentLog h chatA "a4" "architect" None [ userText (at 0.5) "Before the card"; answer "msg_4" (at 3.0) 8 ]
        let d = collect ws "s1"
        Assert.Equal<string list>([ "by_time"; "none"; "none" ], [ "one"; "two"; "three" ] |> List.collect (links d))
        Assert.Equal<int64 list>([ 1L ], outputs d "one")
        Assert.Contains("several cards", (attemptsOf d "two").Head.Why.Value)
        Assert.Equal(128L, main d)
        // a second architect at the same time: now nobody can say which one it was
        agentLog h chatA "a5" "architect" None [ userText (at 2.5) "Do the design"; answer "msg_5" (at 3.5) 16 ]
        Assert.Equal<string list>([ "none" ], links (collect ws "s1") "one"))

[<Fact>]
let ``an earlier time in state.json does not take in what the chat did before the session`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at -500.0)
        // the first collection: the folder was made just now, so only the first card says when the work began
        File.Delete (Usage.statePath ws "s1").Value
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Chat chatA) [ answer "msg_1" (at -400.0) 1; answer "msg_2" (at 0.5) 2; answer "msg_3" (at 5.0) 4 ]
        Assert.Equal(4L, main (collect ws "s1")))

[<Fact>]
let ``a card sent to a running agent without its mark takes the calls after the first card was done`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) }; { Mark = m2; Out = at 10.0; Done = Some(at 20.0) } ]
        agentLog h chatA "a1" "developer" None
            [ userText (at 1.1) (prompt m1); answer "msg_1" (at 3.0) 1; answer "msg_2" (at 9.5) 2; queued (at 10.1) "Try again"; answer "msg_3" (at 11.0) 4 ]
        let d = collect ws "s1"
        Assert.Equal<string list>([ "exact"; "by_time" ], links d "one")
        Assert.Equal<int64 list>([ 3L; 4L ], outputs d "one"))

[<Fact>]
let ``two marks in one message tell nothing, and a mark in a tool result or a summary is not a message`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        for (key, mark) in [ "one", m1; "two", m2; "three", m3 ] do card (inChat chatA) ws "s1" key "developer" [ { Mark = mark; Out = at 1.0; Done = None } ]
        agentLog h chatA "a1" "developer" None [ userText (at 1.1) (prompt m1 + prompt m2); answer "msg_1" (at 3.0) 1 ]
        let tool = json [ "type" => "user"; "timestamp" => iso (at 4.0); "message" => json [ "content" => JsonArray(json [ "type" => "tool_result"; "content" => prompt m1 ]) ] ]
        let summary = json [ "type" => "user"; "timestamp" => iso (at 4.0); "isCompactSummary" => true; "message" => json [ "content" => prompt m1 ] ]
        agentLog h chatA "a2" "developer" None [ userText (at 1.1) (prompt m3); tool.ToJsonString(); summary.ToJsonString(); answer "msg_2" (at 5.0) 2 ]
        let d = collect ws "s1"
        Assert.Equal<string list>([ "none"; "none"; "exact" ], [ "one"; "two"; "three" ] |> List.collect (links d))
        Assert.Equal<int64 list>([ 2L ], outputs d "three"))

[<Fact>]
let ``what cannot be known says why and is no zero`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card None ws "s1" "no-chat" "developer" [ { Mark = m1; Out = at 1.0; Done = None } ]
        card (inChat chatB) ws "s1" "no-log" "developer" [ { Mark = m2; Out = at 1.0; Done = None } ]
        cardOn "gemini" None (inChat chatA) ws "s1" "no-host" "developer" [ { Mark = m3; Out = at 1.0; Done = None } ]
        step ws "s1" "old" (at 1.0) None
        let d = collect ws "s1"
        let why key = (attemptsOf d key).Head.Why.Value
        Assert.Contains("chat of the attempt is not known", why "no-chat")
        Assert.Contains("log of the chat is not there", why "no-log")
        Assert.Contains("no usage that can be read", why "no-host")
        Assert.Contains("before usage was collected", why "old")
        let _, table = cli ws [ "show"; "s1" ]
        Assert.Contains("unavailable: the host chat", table)
        Assert.Contains("4 of 4 card(s) without complete data", table)
        // a session from before: nothing is written into it
        sessionAt ws "s0" (at 0.0)
        step ws "s0" "old" (at 1.0) None
        Assert.Equal(Ok Usage.NothingToCollect, Usage.collect ws "s0" (at 2.0))
        Assert.False(File.Exists(Usage.usagePath (Runs.sessionDir ws "s0"))))

/// A card as reins left it before it recorded attempts: `outs` are its dispatches, each but the last one refused.
let private oldCard (ws: string) (session: string) (key: string) (agent: string) (outs: DateTime list) (closed: DateTime) =
    let sdir = Runs.sessionDir ws session
    let n: Runs.NewRun =
        { Key = key; Session = session; EngineRunId = Some "r1"; StepId = key; TaskId = None; Role = "implement"; Agent = agent; AgentLayer = "core"
          Isolation = "native-subagent"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
    let run, _ = Runs.newRun outs.Head n
    Runs.writeRun sdir { run with State = RunState.Closed; Attempt = outs.Length; DispatchedAt = Some(Runs.utcStamp (List.last outs)); ClosedAt = Some(Runs.utcStamp closed) }
    let event (kind: string) (t: DateTime) = Journal.append (Runs.eventsPath sdir) { At = Runs.utcStamp t; Type = kind; Agent = Some agent; Payload = json [ "key" => key ] }
    for (i, t) in List.indexed outs do
        if i > 0 then event "handoff_rejected" t
        event "run_dispatched" t

let private seenIn (ws: string) (session: string) (chat: string) (t: DateTime) = Assert.True(Result.isOk (RunGuard.writeChatBinding ws session chat t))

let private answeredIn (ws: string) (session: string) (chat: string) (t: DateTime) =
    let a: RunGuard.Attestation = { RunId = "r1"; Gate = "g"; Verdict = "approve"; At = t.ToString "o"; PromptHash = ""; Chat = Some chat; From = None }
    Assert.True(Result.isOk (RunGuard.appendAnswer ws session a))

[<Fact>]
let ``a session from before attempts were recorded is found by the chat in the per-user state and the times in the journal`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        oldCard ws "s1" "plan" "architect" [ at 1.0; at 5.0 ] (at 8.0)
        // two cards of one agent type at the same time: nobody can tell
        oldCard ws "s1" "left" "developer" [ at 10.0 ] (at 20.0)
        oldCard ws "s1" "right" "developer" [ at 10.0 ] (at 20.0)
        agentLog h chatA "a1" "architect" None [ userText (at 1.1) "Read the brief"; answer "msg_1" (at 2.0) 1 ]
        agentLog h chatA "a2" "architect" None [ userText (at 5.1) "Read the brief"; answer "msg_2" (at 6.0) 2 ]
        agentLog h chatA "a3" "developer" None [ userText (at 10.1) "Read the brief"; answer "msg_3" (at 11.0) 4 ]
        agentLog h chatA "a4" "developer" None [ userText (at 10.2) "Read the brief"; answer "msg_4" (at 11.0) 8 ]
        lines (h.Chat chatA) [ answer "msg_a" (at 3.0) 16; answer "msg_b" (at 30.0) 32 ]
        Assert.Equal(Ok Usage.NothingToCollect, Usage.collect ws "s1" (at 2.0))
        seenIn ws "s1" chatA (at 10.0)
        let records () = Directory.GetFiles(Path.Combine(Runs.sessionDir ws "s1", "runs"), "run.json", SearchOption.AllDirectories) |> Array.sort |> Array.map File.ReadAllText
        let before = records ()
        let d = collect ws "s1"
        Assert.Equal<string list>([ "by_time"; "by_time" ], links d "plan")
        Assert.Equal<int64 list>([ 1L; 2L ], outputs d "plan")
        Assert.Equal<string list>([ "none"; "none" ], links d "left" @ links d "right")
        Assert.Contains("several cards or agents fit", (attemptsOf d "left").Head.Why.Value)
        Assert.Equal(16L, main d)
        let again = collect ws "s1"
        Assert.Equal((d.Runs, d.Orchestration), (again.Runs, again.Orchestration))
        Assert.Equal<string array>(before, records ())
        // the page and `usage show` have both attempts of the card that was refused once
        let sdir = Runs.sessionDir ws "s1"
        let shown = (UsageView.sessionUsage sdir (fst (Runs.listRuns sdir))).Document
        Assert.Equal<string list>([ "by_time"; "by_time" ], links shown "plan")
        Assert.Equal(d.Runs.Length, shown.Runs.Length))

[<Fact>]
let ``an old agent is found by the folder of its card in the prompt, and a long time in the first line changes nothing`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        let brief key = $"Read and follow the brief at /w/_code_agent/s1/runs/{key}/brief.md."
        // two at the same time, one refused and sent back to the same agent
        oldCard ws "s1" "left" "developer" [ at 10.0; at 15.0 ] (at 20.0)
        oldCard ws "s1" "right" "developer" [ at 10.0 ] (at 20.0)
        oldCard ws "s1" "review" "team-lead" [ at 21.0 ] (at 25.0)
        oldCard ws "s1" "docs" "tech-writer" [ at 30.0 ] (at 35.0)
        seenIn ws "s1" chatA (at 10.0)
        let stale = (json [ "type" => "attachment"; "timestamp" => iso (at -50.0); "attachment" => json [ "type" => "context" ] ]).ToJsonString()
        agentLog h chatA "a1" "developer" None
            [ stale; userText (at 10.1) (brief "left" + " See also _code_agent/s1/runs/right/handoff.json"); answer "msg_1" (at 11.0) 1; queued (at 15.1) ("Refused. " + brief "left"); answer "msg_2" (at 16.0) 2 ]
        agentLog h chatA "a2" "developer" None [ stale; userText (at 10.1) (brief "right"); answer "msg_3" (at 11.0) 4 ]
        // it names the card of somebody else, and is found by time
        agentLog h chatA "a3" "team-lead" None [ stale; userText (at 21.1) "Judge _code_agent/s1/runs/left/handoff.json"; answer "msg_4" (at 22.0) 8 ]
        agentLog h chatA "a4" "tech-writer" None [ stale; userText (at 30.1) "Write it"; answer "msg_5" (at 31.0) 16 ]
        let d = collect ws "s1"
        Assert.Equal<int64 list list>([ [ 1L; 2L ]; [ 4L ]; [ 8L ]; [ 16L ] ], [ "left"; "right"; "review"; "docs" ] |> List.map (outputs d))
        Assert.Equal<string list>([ "exact"; "exact"; "exact"; "by_time"; "by_time" ], [ "left"; "right"; "review"; "docs" ] |> List.collect (links d))
        Assert.All(d.Runs |> List.collect (fun r -> r.Attempts), fun a -> Assert.True a.Mark.IsNone)
        let again = collect ws "s1"
        Assert.Equal((d.Runs, d.Orchestration), (again.Runs, again.Orchestration)))

[<Fact>]
let ``an old agent that is told about the card of another one keeps its own, and only a hash of a name is kept`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        for key in [ "left"; "right" ] do oldCard ws "s1" key "developer" [ at 10.0 ] (at 20.0)
        seenIn ws "s1" chatA (at 10.0)
        agentLog h chatA "a1" "developer" None
            [ userText (at 10.1) "Do _code_agent/s1/runs/left/brief.md"; answer "msg_1" (at 11.0) 1
              queued (at 12.0) "It must fit _code_agent/s1/runs/right/handoff.json and _code_agent/zebra/runs/lamp/x"; answer "msg_2" (at 13.0) 2 ]
        agentLog h chatA "a2" "developer" None [ userText (at 10.1) "Do _code_agent/s1/runs/right/brief.md"; answer "msg_3" (at 11.0) 4; queued (at 12.0) "See _code_agent/zebra/runs/lamp/x"; answer "msg_4" (at 13.0) 8 ]
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 3L; 12L ], outputs d "left" @ outputs d "right")
        for text in [ everything ws; everything (Path.Combine(h.Root, "state")) ] do Assert.False(text.Contains "zebra" || text.Contains "lamp"))

[<Fact>]
let ``a message to a marked agent that names another card does not move its calls`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "new" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 20.0) } ]
        oldCard ws "s1" "old" "developer" [ at 2.0 ] (at 20.0)
        seenIn ws "s1" chatA (at 2.0)
        agentLog h chatA "a1" "developer" None [ userText (at 1.1) (prompt m1); answer "msg_1" (at 3.0) 1; queued (at 4.0) "Read _code_agent/s1/runs/old/brief.md"; answer "msg_2" (at 5.0) 2 ]
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 3L ], outputs d "new")
        Assert.Equal<string list>([ "none" ], links d "old"))

[<Fact>]
let ``an old card between two chats of its session has no known chat`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        oldCard ws "s1" "first" "architect" [ at 1.0 ] (at 4.0)
        oldCard ws "s1" "between" "developer" [ at 10.0 ] (at 14.0)
        oldCard ws "s1" "last" "tester" [ at 25.0 ] (at 28.0)
        answeredIn ws "s1" chatA (at 5.0)
        seenIn ws "s1" chatB (at 20.0)
        agentLog h chatA "a1" "architect" None [ answer "msg_1" (at 2.0) 1 ]
        agentLog h chatB "a2" "developer" None [ answer "msg_2" (at 11.0) 2 ]
        agentLog h chatB "a3" "tester" None [ answer "msg_3" (at 26.0) 4 ]
        let d = collect ws "s1"
        Assert.Equal<string list>([ "by_time"; "none"; "by_time" ], [ "first"; "between"; "last" ] |> List.collect (links d))
        Assert.Contains("chat of the attempt is not known", (attemptsOf d "between").Head.Why.Value))

[<Fact>]
let ``two old sessions in one chat do not count a call of it twice`` () =
    withHost (fun h ws ->
        for (session, from) in [ "s1", 0.0; "s2", 1.0 ] do
            sessionAt ws session (at from)
            oldCard ws session "plan" "architect" [ at (from + 2.0) ] (at (from + 10.0))
            seenIn ws session chatA (at (from + 2.0))
        lines (h.Chat chatA) [ answer "msg_a" (at 1.5) 1; answer "msg_b" (at 2.5) 2; answer "msg_c" (at 9.0) 4; answer "msg_d" (at 10.5) 8 ]
        Assert.Equal((5L, 10L), (main (collect ws "s1"), main (collect ws "s2"))))

[<Fact>]
let ``the calls of an earlier engine run of the session stay in its sum`` () =
    withHost (fun h ws ->
        busy h ws
        let before = collect ws "s1"
        let sdir = Runs.sessionDir ws "s1"
        Directory.CreateDirectory(Path.Combine(sdir, "runs.archive")) |> ignore
        Directory.Move(Path.Combine(sdir, "runs"), Path.Combine(sdir, "runs.archive", "r0"))
        card (inChat chatA) ws "s1" "plan" "developer" [ { Mark = m5; Out = at 60.0; Done = None } ]
        let d = collect ws "s1"
        let archived, current = d.Runs |> List.partition (fun r -> r.Archive = Some "r0")
        Assert.Equal<Usage.AttemptUsage list list>(before.Runs |> List.map (fun r -> r.Attempts), archived |> List.map (fun r -> r.Attempts))
        Assert.Equal<string list>([ "none" ], current |> List.collect (fun r -> r.Attempts |> List.map (fun a -> Usage.linkName a.Link)))
        Assert.Equal(main before, main d))

// ---------------------------------------------------------------------------
// Counting (FR-030)
// ---------------------------------------------------------------------------

let private one (h: Host) (ws: string) (xs: string list) : Usage.Document =
    sessionAt ws "s1" (at 0.0)
    card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = None } ]
    agentLog h chatA "a1" "developer" None (userText (at 1.1) (prompt m1) :: xs)
    collect ws "s1"

let private amounts (d: Usage.Document) = (attemptsOf d "one").Head.Amounts
let private single (d: Usage.Document) = Assert.Single(amounts d)

[<Fact>]
let ``one answer on several lines counts once with its last numbers, a synthetic one never`` () =
    withHost (fun h ws ->
        let lineOf out = answerWith "msg_1" (at 2.0) opus (numbers (10, 100, 20, 30, out) @ [ "output_tokens_details" => json [ "thinking_tokens" => out / 2 ] ])
        let d = one h ws [ lineOf 4; lineOf 50; lineOf 50; lineOf 7; answerWith "msg_2" (at 3.0) "<synthetic>" (numbers (9, 9, 9, 9, 9)) ]
        let a = single d
        Assert.Equal((1L, 10L, 100L, 50L, Some 30L, 50L, Some 25L), (a.Calls, a.Input, a.CacheRead, a.CacheWrite, a.CacheWrite1h, a.Output, a.Reasoning))
        // opus 5.5: 4 / 5 / 8 / 0.20 / 20 USD per million
        Assert.Equal(Some((10m * 4m + 100m * 0.2m + 20m * 5m + 30m * 8m + 50m * 20m) / 1_000_000m), a.Usd)
        Assert.Equal(Some "2026-09-22", a.PriceFrom))

[<Fact>]
let ``an advisor call counts at its own model, and the iterations go before numbers that leave them out`` () =
    withHost (fun h ws ->
        let part (kind: string) (model: string option) (n: int * int * int * int * int) =
            let o = json (("type", box kind) :: numbers n)
            model |> Option.iter (fun m -> o["model"] <- JsonValue.Create m)
            o
        let parts = JsonArray(part "message" None (1, 0, 0, 40, 10), part "advisor_message" (Some "claude-fable-5-2") (1000, 0, 0, 0, 100), part "message" None (2, 0, 0, 0, 20))
        // the top says nothing here, as in some real lines
        let d = one h ws [ answerWith "msg_1" (at 2.0) opus (numbers (0, 0, 0, 0, 0) @ [ "iterations" => parts ]) ]
        match amounts d |> List.sortBy (fun a -> a.Model) with
        | [ advisor; own ] ->
            Assert.Equal(("claude-fable-5-2", 1L, 1000L, 100L), (advisor.Model, advisor.Calls, advisor.Input, advisor.Output))
            Assert.Equal((opus, 2L, 3L, 40L, 30L), (own.Model, own.Calls, own.Input, own.CacheWrite, own.Output))
            Assert.Equal(Some((3m * 4m + 40m * 8m + 30m * 20m) / 1_000_000m), own.Usd)
        | other -> failwith $"{other}")

[<Fact>]
let ``reading goes on where it stopped: a half line waits, a shorter or replaced file is read again`` () =
    withHost (fun h ws ->
        let half = answer "msg_2" (at 3.0) 2
        let path = h.Agent(chatA, "a1")
        let d = one h ws [ answer "msg_1" (at 2.0) 1 ]
        Assert.Equal<int64 list>([ 1L ], outputs d "one")
        File.AppendAllText(path, half.Substring(0, 60))
        Assert.Equal<int64 list>([ 1L ], outputs (collect ws "s1") "one")
        let _, _, _, size, readTo, _ = (collect ws "s1").Sources |> List.exactlyOne
        Assert.Equal(size - 60L, readTo)
        // written with Windows line ends from here on
        File.AppendAllText(path, half.Substring 60 + "\r\n")
        Assert.Equal<int64 list>([ 3L ], outputs (collect ws "s1") "one")
        // the end of a long answer comes later than its first line
        append path [ answer "msg_2" (at 3.0) 32 ]
        Assert.Equal<int64 list>([ 33L ], outputs (collect ws "s1") "one")
        // another file under the same name: what was counted stays, and the new calls come to it
        lines path [ userText (at 1.1) (prompt m1); answer "msg_9" (at 4.0) 128; answer "msg_1" (at 2.0) 1 ]
        Assert.Equal<int64 list>([ 161L ], outputs (collect ws "s1") "one")
        // also one that is longer than the old one, with a call where the old one already was read
        let longer = userText (at 1.5) (String('x', 9000))
        lines path [ userText (at 1.1) (prompt m1); answer "msg_10" (at 4.0) 512; longer ]
        Assert.Equal<int64 list>([ 673L ], outputs (collect ws "s1") "one"))

[<Fact>]
let ``a long line and many blocks are read as they are`` () =
    withHost (fun h ws ->
        let filler = String('x', 3_000_000)
        let d = one h ws [ userText (at 1.5) filler; answer "msg_1" (at 2.0) 1; userText (at 2.5) filler; answer "msg_2" (at 3.0) 2 ]
        Assert.Equal<int64 list>([ 3L ], outputs d "one")
        let _, _, _, size, readTo, _ = d.Sources.Head
        Assert.Equal(size, readTo))

// ---------------------------------------------------------------------------
// Prices (FR-032)
// ---------------------------------------------------------------------------

let private table = match Pricing.shipped () with Ok t -> t | Error e -> failwith e

let private call (model: string) (day: string) (modifiers: Pricing.Modifier list) : Pricing.Call =
    { Model = model; Day = DateOnly.Parse(day, Globalization.CultureInfo.InvariantCulture); Input = 1_000_000L; CacheRead = 0L; Write5m = 0L; Write1h = 0L; Output = 0L; WebSearches = 0L; Modifiers = modifiers }

let private usd (c: Pricing.Call) = Pricing.priceOf table c |> Option.map fst

[<Fact>]
let ``a price goes by model, day, prompt length and modifier, and what the table does not know has none`` () =
    Assert.Equal(Some 4m, usd (call "claude-opus-5-6" "2026-12-22" []))
    Assert.Equal(None, usd (call "claude-opus-5-6" "2026-12-20" []))
    Assert.Equal(None, usd (call "claude-opus-9" "2026-12-22" []))
    // a dated id is the same model
    Assert.Equal(Some 1m, usd (call "claude-haiku-4-5-20251001" "2026-12-22" []))
    // the cache read of Sonnet 5.5 became cheaper on 2026-10-07
    let read day = usd { call "claude-sonnet-5-5" day [] with Input = 0L; CacheRead = 1_000_000L }
    Assert.Equal<decimal option list>([ Some 0.2m; Some 0.1m ], [ read "2026-10-06"; read "2026-10-07" ])
    // Haiku 5.5: the whole request costs more above 100,000 tokens of prompt, whatever they are made of
    let haiku input cached = usd { call "claude-haiku-5-5" "2026-12-22" [] with Input = input; CacheRead = cached; Output = 1_000_000L }
    Assert.Equal<decimal option list>([ Some 0.51m; Some 2.55m ], [ haiku 100_000L 0L; haiku 100_000L 1L |> Option.map (fun d -> Math.Round(d, 6)) ])
    Assert.Equal<decimal option list>([ Some 8m; Some 2m; Some 4.4m; None ], [ Pricing.Fast; Pricing.Batch; Pricing.UsOnly; Pricing.Unknown ] |> List.map (fun m -> usd (call "claude-opus-5-6" "2026-12-22" [ m ])))
    // fast mode raises the prices of the cache with it
    Assert.Equal(Some 0.4m, usd { call "claude-opus-5-6" "2026-12-22" [ Pricing.Fast ] with Input = 0L; CacheRead = 1_000_000L })
    Assert.Equal<decimal option list>([ None; None ], [ usd (call "claude-opus-4-8" "2026-12-22" [ Pricing.Fast ]); usd (call "claude-haiku-4-5" "2026-12-22" [ Pricing.UsOnly ]) ])
    Assert.Equal(Some 0.01m, usd { call "claude-opus-5-6" "2026-12-22" [] with Input = 0L; WebSearches = 1L })

[<Fact>]
let ``every price of the table is there, and the periods of a model do not repeat`` () =
    Assert.True(table.Models.Count >= 20)
    for KeyValue(name, m) in table.Models do
        Assert.False(m.Periods.IsEmpty, name)
        Assert.Equal(m.Periods.Length, m.Periods |> List.distinctBy (fun p -> p.ValidFrom) |> List.length)
        for p in m.Periods do
            for r in p.Rates :: (p.Above |> Option.map snd |> Option.toList) do
                // as the price page has them: 1.25 and 2 times the input for writing, less for reading
                Assert.True(r.Write5m = r.Input * 1.25m && r.Write1h = r.Input * 2m && r.CacheRead < r.Input && r.Output = r.Input * 5m, name)

[<Fact>]
let ``one call without a price makes the dollars of its sum unknown, and the tokens stay`` () =
    withHost (fun h ws ->
        let odd = answerWith "msg_2" (at 3.0) opus (numbers (1, 0, 0, 0, 2) @ [ "speed" => "warp" ])
        let quiet = answerWith "msg_4" (at 4.0) opus (numbers (0, 0, 0, 0, 8) @ [ "speed" => null; "inference_geo" => "not_available"; "service_tier" => "standard" ])
        let d = one h ws [ answer "msg_1" (at 2.0) 1; answerWith "msg_3" (at 3.0) "claude-next-1" (numbers (0, 0, 0, 0, 4)); quiet ]
        Assert.Equal<(string * int64 * bool) list>([ "claude-next-1", 4L, false; opus, 9L, true ], amounts d |> List.map (fun a -> a.Model, a.Output, a.Usd.IsSome))
        append (h.Agent(chatA, "a1")) [ odd ]
        let d = collect ws "s1"
        Assert.All(amounts d, fun a -> Assert.True(a.Usd.IsNone && a.PriceFrom.IsNone))
        Assert.Equal<int64 list>([ 15L ], outputs d "one")
        let s = Usage.sumOf (amounts d)
        Assert.Equal((None, 4L), (s.Usd, s.CallsWithoutUsd))
        let _, table = cli ws [ "show"; "s1" ]
        Assert.Contains("unavailable", table))

// ---------------------------------------------------------------------------
// Copilot CLI
// ---------------------------------------------------------------------------

[<Fact>]
let ``a headless Copilot run is its own chat: exact, cache taken out of the input, credits as logged`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        cardOn "copilot" (Some chatB) (Some { Host = Attempts.copilot; Id = chatA }) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Events chatB) [ record "u1" (at 2.0) 100 60 10 5 1_500_000_000L; record "u1" (at 2.0) 100 60 10 5 1_500_000_000L; record "u2" (at 3.0) 10 0 0 1 250_000_000L; shutdown (at 4.0) 6 ]
        lines (h.Events chatA) [ record "u3" (at 5.0) 7 0 0 7 1_000_000_000L; """{"type":"subagent.started"}"""; record "u4" (at 20.0) 7 0 0 7 1_000_000_000L ]
        let d = collect ws "s1"
        let a = single d
        Assert.Equal(("copilot", 2L, 40L, 60L, 10L, None, 6L), (a.Host, a.Calls, a.Input, a.CacheRead, a.CacheWrite, a.CacheWrite1h, a.Output))
        Assert.Equal((Some 1.75m, None), (a.Credits, a.Usd))
        // the interactive chat of the orchestrator, up to the last command
        let m = Assert.Single d.Orchestration
        Assert.Equal((7L, Some 1m), (m.Output, m.Credits))
        Assert.Contains(d.Problems, fun p -> p.Contains "started subagents")
        // credits and dollars are two numbers
        let s = Usage.sumOf (Usage.allAmounts d)
        Assert.Equal((Some 2.75m, None, 0L), (s.Credits, s.Usd, s.CallsWithoutUsd)))

[<Fact>]
let ``an older Copilot CLI logs a total only: tokens for a chat of its own, nothing for the orchestration, credits unknown`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        cardOn "copilot" (Some chatB) (Some { Host = Attempts.copilot; Id = chatA }) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Events chatB) [ shutdown (at 4.0) 6 ]
        lines (h.Events chatA) [ shutdown (at 5.0) 9 ]
        let d = collect ws "s1"
        let a = single d
        Assert.Equal((3L, 40L, 6L, None), (a.Calls, a.Input, a.Output, a.Credits))
        Assert.Empty d.Orchestration
        Assert.Contains(d.Problems, fun p -> p.Contains "logs only its total")
        Assert.Equal(3L, (Usage.sumOf (Usage.allAmounts d)).CallsWithoutCredits))

// ---------------------------------------------------------------------------
// Files that are not to be opened
// ---------------------------------------------------------------------------

[<Fact>]
let ``an id an agent wrote into a run record never leads out of the log folder`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = None } ]
        write (Path.Combine(h.Claude, "x.jsonl")) (answer "msg_1" (at 2.0) 1)
        let path = Runs.runPath (Runs.sessionDir ws "s1") "one"
        for bad in [ "../x"; "x"; "..\\\\x"; chatA + "/../x"; chatA + "\\u0000"; chatA + "\\n"; "*"; "" ] do
            File.WriteAllText(path, File.ReadAllText(path).Replace(chatA, bad))
            let run = match Runs.tryReadRun (Runs.sessionDir ws "s1") "one" with Some(Ok r) -> r | other -> failwith $"{other}"
            Assert.Equal(None, (Attempts.ofRun run).Head.Chat)
            Assert.Empty((collect ws "s1").Sources)
            card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = None } ]
        Assert.Empty(UsageLogs.filesOf { Host = "claude"; Id = "../x" })
        Assert.Empty(UsageLogs.filesOf { Host = "other"; Id = chatA }))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a link or a pipe in the log folder is not read`` () =
    if not (OperatingSystem.IsWindows()) then
        withHost (fun h ws ->
            sessionAt ws "s1" (at 0.0)
            card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
            let outside = Path.Combine(h.Root, "outside.jsonl")
            lines outside [ userText (at 1.1) (prompt m1); answer "msg_1" (at 2.0) 1 ]
            Directory.CreateDirectory(Path.GetDirectoryName(h.Agent(chatA, "a1"))) |> ignore
            File.CreateSymbolicLink(h.Chat chatA, outside) |> ignore
            File.CreateSymbolicLink(h.Agent(chatA, "a1"), outside) |> ignore
            use p = Process.Start(ProcessStartInfo("mkfifo", [ h.Agent(chatA, "a2") ]))
            p.WaitForExit()
            Assert.Equal(0, p.ExitCode)
            let folder = Path.Combine(h.Root, "elsewhere")
            lines (Path.Combine(folder, chatA + ".jsonl")) [ answer "msg_2" (at 2.0) 2 ]
            Directory.CreateSymbolicLink(Path.Combine(h.Claude, "-linked"), folder) |> ignore
            let d = collect ws "s1"
            Assert.Empty d.Sources
            Assert.Equal(0L, main d))

// ---------------------------------------------------------------------------
// Collecting next to `step done` (FR-027)
// ---------------------------------------------------------------------------

[<Fact>]
let ``every host with lane support gets the mark in the prompt, and only Copilot a chat id`` () =
    let id = "cccccccc-3333-4333-8333-cccccccccccc"
    let tag: HostAdapters.AttemptTag = { Mark = Some(Attempts.markText m1); Chat = Some id }
    let hosts = HostAdapters.table |> List.filter (fun a -> a.Status <> HostAdapters.Unsupported)
    Assert.Equal<string list>([ "claude"; "copilot"; "gemini"; "opencode" ], hosts |> List.map (fun a -> a.Host))
    for a in hosts do
        let sent (extra: string list) = (HostAdapters.dispatchObject a "developer" "x/brief.md" tag "/work" None extra).ToJsonString()
        Assert.Contains($"exactly where it says. [reins:{m1}]", sent [])
        Assert.Equal((a.Host = "copilot"), (sent []).Contains id)
        // the human's own choice of a chat goes first
        Assert.DoesNotContain(id, sent [ "--resume"; "x" ])
    // a human's --retry of a failed run starts at attempt 1 again: here the count goes on
    let extra = JsonObject()
    let run = { fst (Runs.newRun start { Key = "k"; Session = "s1"; EngineRunId = None; StepId = "k"; TaskId = None; Role = "implement"; Agent = "x"; AgentLayer = "core"; Isolation = "none"; Host = "claude"
                                         RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }) with Extra = extra }
    for n in [ 1; 2; 1 ] do Attempts.add start None { run with Attempt = n } "claude" "x" (Some(Attempts.newMark ())) None extra
    Assert.Equal<(int * int) list>([ 1, 1; 2, 2; 3, 1 ], Attempts.ofRun run |> List.map (fun a -> a.N, a.Attempt))
    let marks = [ for _ in 1..500 -> Attempts.newMark () ]
    Assert.Equal(500, marks |> List.distinct |> List.length)
    Assert.All(marks, fun m -> Assert.True(Attempts.isMark m && Attempts.marksIn (Attempts.markText m) = [ m ]))

/// The built tool in a process of its own, with the per-user state of the test workspace and no host unless `env` names one.
let private tool (ws: string) (env: (string * string) list) (args: string list) : int * string * string =
    let host = match Environment.ProcessPath |> Option.ofObj with Some p when Path.GetFileNameWithoutExtension p = "dotnet" -> p | _ -> (Tools.resolveExecutable "dotnet").Value
    let psi = ProcessStartInfo(host, WorkingDirectory = ws, RedirectStandardOutput = true, RedirectStandardError = true)
    psi.StandardOutputEncoding <- Text.UTF8Encoding(false)
    for a in Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll") :: args do psi.ArgumentList.Add a
    for (k, v) in ("AGENTIC_PIPELINE_HOME", Path.Combine(string (Path.GetDirectoryName ws), "state")) :: env do psi.Environment[k] <- v
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, out, err.Result

/// The attempts of a card, the prompt that goes to its agent and the chat id in its command line.
let private handedOut (ws: string) (key: string) : Attempts.Attempt list * string * string option =
    let run = RepoChecksTests.runOf ws key
    let card = JsonNode.Parse(File.ReadAllText(Path.Combine(Runs.runDir (Runs.sessionDir ws RepoChecksTests.session) key, "card.json"))).AsObject()
    let dispatch = sub card "dispatch"
    match dispatch["argv"] with
    | :? JsonArray as argv ->
        let words = argv |> Seq.map string |> Seq.toList
        let id = words |> List.tryFindIndex (fun w -> w = "--session-id") |> Option.map (fun i -> words[i + 1])
        Attempts.ofRun run, words |> List.find (fun w -> w.Contains Attempts.markPrefix), id
    | _ -> Attempts.ofRun run, str dispatch "prompt", None

[<Theory>]
[<InlineData("claude")>]
[<InlineData("copilot")>]
let ``step next to step done: a mark per attempt goes out with the card, and the usage is there after step done`` (host: string) =
    RepoChecksTests.workspaceWith RepoChecksTests.Ignores "" "" true (fun ws ->
        let root = Path.Combine(string (Path.GetDirectoryName ws), "hosts")
        let h = { Root = root; Claude = Path.Combine(root, "claude"); Copilot = Path.Combine(root, "copilot") }
        RepoChecksTests.setCards ws [ 1, [ "docs/one.md" ]; 2, [ "docs/two.md" ] ]
        write (Repos.manifestPath ws) ("""{"host":"HOST","hosts":["HOST"],"project":{"name":"shop"}}""".Replace("HOST", host))
        // Claude Code takes a run only when its gates are the human's own words
        match RunGuard.read ws RepoChecksTests.session "r1" with
        | Ok(Some l) when host = "claude" -> Assert.Equal(Ok(), RunGuard.write ws { l with Attest = RunGuard.attestHook })
        | _ -> ()
        let one, two = "fan__impl__1", "fan__impl__2"
        let chats = if host = "claude" then Some chatA, None else None, Some chatA
        let next (retry: string option) =
            match RepoChecksTests.nextOf ws retry false with
            | Ok keys -> keys
            | Error e -> failwith $"step next was refused: {e}"
        let finish (key: string) (artifacts: string) =
            write (Runs.handoffPath (Runs.sessionDir ws RepoChecksTests.session) key)
                ("""{"task_id":"T00N","result":"done","summary":"did it","artifacts":[ARTS],"modules_loaded":[],"outputs":{}}""".Replace("N", key.Substring(key.Length - 1)).Replace("ARTS", artifacts))
            match Steps.completeWith RepoChecksTests.fakeGitleaks (Some "gitleaks") { Project = ws; Session = RepoChecksTests.session; Key = key; Verdict = None } DateTime.UtcNow with
            | Ok r -> r.Reasons, r.Next
            | Error e -> failwith $"step done was refused without a record: {e.Message}"
        /// The host writes what the agent did.
        let work (key: string) (out: int) =
            let attempts, sent, chat = handedOut ws key
            let now = DateTime.UtcNow
            match chat with
            | Some id -> lines (h.Events id) [ record $"u{out}" now 0 0 0 out 1_000_000_000L ]
            | None -> agentLog h chatA $"a{out}" "developer" None [ userText now sent; answer $"msg_{out}" now out ]
            (List.last attempts).Mark.Value
        Attempts.withChats (fst chats) (snd chats) (fun () ->
            UsageLogs.withRoots { Claude = h.Claude; Copilot = h.Copilot } (fun () ->
                Assert.True(Set.isSubset (Set.ofList [ one; two ]) (Set.ofList (next None)))
                let first = handedOut ws one
                let attempts, sent, chat = first
                Assert.Equal(Some(host, chatA), attempts.Head.Chat |> Option.map (fun c -> c.Host, c.Id))
                Assert.EndsWith(Attempts.markText attempts.Head.Mark.Value, sent)
                Assert.Equal((host = "copilot"), chat.IsSome)
                Assert.Equal(chat, attempts.Head.AgentChat)
                // the same card again is the same attempt
                next None |> ignore
                Assert.Equal(first, handedOut ws one)
                let marks = [ work one 1; work two 2 ]
                // usage.json comes while the other card is out: it is the tool's own write
                Assert.Empty(fst (finish two ""))
                Usage.collectQuietly ws RepoChecksTests.session
                // refused below the cap: the orchestrator does what the next line says and gets the card with a new mark
                let refused, line = finish one "\"docs/missing.md\""
                Assert.NotEmpty refused
                Assert.Contains("run reins step next s1 to get card fan__impl__1 again (attempt 2", line)
                Usage.collectQuietly ws RepoChecksTests.session
                next None |> ignore
                let again, sent, chat2 = handedOut ws one
                Assert.Equal<int list>([ 1; 2 ], again |> List.map (fun a -> a.N))
                Assert.EndsWith(Attempts.markText again[1].Mark.Value, sent)
                Assert.True((chat2 <> chat) = chat.IsSome)
                let marks = work one 4 :: marks
                Assert.NotEmpty(fst (finish one "\"docs/missing.md\""))
                next (Some one) |> ignore
                let again, _, _ = handedOut ws one
                Assert.Equal<(int * int) list>([ 1, 1; 2, 2; 3, 3 ], again |> List.map (fun a -> a.N, a.Attempt))
                let marks = work one 8 :: marks
                Assert.Equal(4, marks |> List.distinct |> List.length)
                Assert.Empty(fst (finish one ""))
                Usage.collectQuietly ws RepoChecksTests.session
                match Usage.read (Runs.sessionDir ws RepoChecksTests.session) with
                | Usage.Collected d ->
                    Assert.Equal<int64 list>([ 1L; 4L; 8L ], outputs d one)
                    Assert.Equal<int64 list>([ 2L ], outputs d two)
                    Assert.Equal<string list>([ "exact"; "exact"; "exact" ], links d one)
                    // no report names a chat or a mark
                    let session = RepoChecksTests.session
                    let shown =
                        [ for args in [ [ "runs"; session; "--json" ]; [ "runs"; session ]; [ "runs"; "--snapshot" ]; [ "runs"; session; "--report" ]; [ "usage"; "show"; session ]; [ "usage"; "show"; "--json" ] ] do
                              let code, out, err = tool ws [] args
                              Assert.Equal(0, code)
                              yield String.Join(' ', args), out + err
                          yield "report.md", File.ReadAllText(Path.Combine(Runs.sessionDir ws session, "report.md"))
                          yield "the hub document", (build [ ws ]).ToJsonString() ]
                    for (what, text) in shown do
                        Assert.True((what = "runs s1 --report" || text.Contains one), $"{what} has no card")
                        for id in chatA :: Option.toList chat @ Option.toList chat2 @ marks do Assert.False(text.Contains id, $"{what} shows a chat or a mark")
                | other -> failwith $"{other}")))

[<Fact>]
let ``a collection that is out of time keeps what it read, and the next one goes on`` () =
    withHost (fun h ws ->
        busy h ws
        // the block that is being read is finished, the files after it wait
        let asked = ref 0
        let late () = Threading.Interlocked.Increment asked > 4
        match Usage.collectWith late 0 ws "s1" (at 600.0) with
        | Ok(Usage.Written d) ->
            Assert.Contains(d.Problems, fun p -> p.Contains "not read to the end yet")
            Assert.Equal(0L, main d)
        | other -> failwith $"{other}"
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 19L; 4L ], outputs d "plan")
        Assert.Equal(1792L, main d)
        Assert.Empty d.Problems)

[<Fact>]
let ``next to step done a held lock, a broken state and no session at all do no harm and take no time`` () =
    withHost (fun h ws ->
        busy h ws
        let sdir = Runs.sessionDir ws "s1"
        let clock = Stopwatch.StartNew()
        Usage.collectQuietly ws "no-such-session"
        Usage.collectQuietly ws "../s1"
        let lock = Path.Combine(sdir, Runs.usageLockName)
        let held = Runs.withLockAt lock None sdir (fun () -> DateTime.UtcNow) 0 (fun () -> Usage.collectQuietly ws "s1")
        Assert.Equal(Ok(), held)
        Assert.False(File.Exists(Usage.usagePath sdir))
        // a collection that ran out of time leaves its lock behind; its process is gone
        write lock """{"pid":999999999,"at":"2026-11-10T10:00:00Z","token":"t"}"""
        Usage.collectQuietly ws "s1"
        Assert.True(File.Exists(Usage.usagePath sdir))
        Registry.writeUserState (Usage.statePath ws "s1").Value "{ not json" |> ignore
        // the run record of another card is damaged, and usage.json is a folder
        write (Path.Combine(sdir, "runs", "broken", "run.json")) "{"
        Usage.collectQuietly ws "s1"
        File.Delete(Usage.usagePath sdir)
        Directory.CreateDirectory(Usage.usagePath sdir) |> ignore
        Usage.collectQuietly ws "s1"
        Assert.False(Directory.Exists(Runs.sessionDir ws "no-such-session"))
        Assert.True(clock.ElapsedMilliseconds < 6000L, $"{clock.ElapsedMilliseconds} ms"))

[<Fact>]
let ``the commands: step done leaves the usage and says the same when it cannot, step next and runs warn over a limit`` () =
    RepoChecksTests.workspaceWith RepoChecksTests.Ignores "" "" true (fun ws ->
        let top = string (Path.GetDirectoryName ws)
        let session, key = RepoChecksTests.session, "fan__impl__1"
        let sdir = Runs.sessionDir ws session
        let h = { Root = top; Claude = Path.Combine(top, "config", "projects"); Copilot = "" }
        RepoChecksTests.setCards ws [ 1, [ "docs/one.md" ] ]
        write (Repos.manifestPath ws) """{"host":"claude","hosts":["claude"],"project":{"name":"shop"},"usage":{"limits":{"session_tokens":1}}}"""
        match RunGuard.read ws session "r1" with
        | Ok(Some l) -> Assert.Equal(Ok(), RunGuard.write ws { l with Attest = RunGuard.attestHook })
        | other -> failwith $"{other}"
        let run (config: string) (args: string list) = tool ws [ "CLAUDE_CONFIG_DIR", config; "CLAUDE_CODE_SESSION_ID", chatA; "COPILOT_AGENT_SESSION_ID", "" ] args
        let config = Path.Combine(top, "config")
        let code, out, _ = run config [ "step"; "next"; session ]
        Assert.Equal(0, code)
        Assert.DoesNotContain("WARN usage", out)
        let attempts, sent, _ = handedOut ws key
        Assert.Equal(Some chatA, attempts.Head.Chat |> Option.map (fun c -> c.Id))
        let now = DateTime.UtcNow
        agentLog h chatA "a1" "developer" None [ userText now sent; answer "msg_1" now 64 ]
        // no handoff yet: refused, and the usage is collected all the same
        let healthy = run config [ "step"; "done"; session; key ]
        let (code, _, _) = healthy
        Assert.Equal(1, code)
        match Usage.read sdir with
        | Usage.Collected d -> Assert.Equal<int64 list>([ 64L ], outputs d key)
        | other -> failwith $"{other}"
        let warning = "WARN usage of session s1: 64 tokens, over usage.limits.session_tokens 1"
        let code, out, _ = run config [ "step"; "next"; session ]
        Assert.Equal(0, code)
        Assert.Contains(warning, out)
        let code, _, err = run config [ "runs"; session ]
        Assert.Equal(0, code)
        Assert.Contains(warning, err)
        // the log folder is a file, the state is damaged and the file cannot be written
        write (Path.Combine(top, "broken")) "x"
        File.WriteAllText((Usage.statePath ws session).Value, "{")
        File.Delete(Usage.usagePath sdir)
        Directory.CreateDirectory(Usage.usagePath sdir) |> ignore
        Assert.Equal(healthy, run (Path.Combine(top, "broken")) [ "step"; "done"; session; key ])
        Assert.True(Directory.Exists(Usage.usagePath sdir)))

[<Fact>]
let ``usage collect exits 2 when another collection is at work, and 1 when it cannot write`` () =
    withHost (fun h ws ->
        busy h ws
        let sdir = Runs.sessionDir ws "s1"
        let inside = Runs.withLockAt (Path.Combine(sdir, Runs.usageLockName)) None sdir (fun () -> DateTime.UtcNow) 0 (fun () -> cli ws [ "collect"; "s1" ])
        match inside with
        | Ok(code, text) ->
            Assert.Equal(2, code)
            Assert.Contains("session is locked", text)
        | Error e -> failwith e
        Directory.CreateDirectory(Path.Combine(Usage.usagePath sdir, "x")) |> ignore
        Assert.Equal(1, fst (cli ws [ "collect"; "s1" ])))

/// The files of a finished `step done` in the workspace of RepoChecksTests, for one card.
let private handIn (ws: string) (key: string) =
    write (Runs.handoffPath (Runs.sessionDir ws RepoChecksTests.session) key)
        ("""{"task_id":"T00N","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}""".Replace("N", key.Substring(key.Length - 1)))

/// Two cards of one batch in a Claude Code workspace.
let private withTwoCards (f: Host -> string -> unit) =
    RepoChecksTests.workspaceWith RepoChecksTests.Ignores "" "" true (fun ws ->
        let top = string (Path.GetDirectoryName ws)
        RepoChecksTests.setCards ws [ 1, [ "docs/one.md" ]; 2, [ "docs/two.md" ] ]
        write (Repos.manifestPath ws) """{"host":"claude","hosts":["claude"],"project":{"name":"shop"}}"""
        match RunGuard.read ws RepoChecksTests.session "r1" with
        | Ok(Some l) -> Assert.Equal(Ok(), RunGuard.write ws { l with Attest = RunGuard.attestHook })
        | other -> failwith $"{other}"
        f { Root = top; Claude = Path.Combine(top, "config", "projects"); Copilot = Path.Combine(top, "copilot") } ws)

[<Fact>]
let ``a usage.json that another step done wrote meanwhile, or whose write is not in the journal, refuses no card`` () =
    withTwoCards (fun h ws ->
        let session = RepoChecksTests.session
        Attempts.withChats (Some chatA) None (fun () ->
            UsageLogs.withRoots { Claude = h.Claude; Copilot = h.Copilot } (fun () ->
                let finish (key: string) =
                    handIn ws key
                    match Steps.completeWith RepoChecksTests.fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = key; Verdict = None } DateTime.UtcNow with
                    | Ok r -> r.Reasons
                    | Error e -> [ e.Message ]
                Assert.True(Result.isOk (RepoChecksTests.nextOf ws None false))
                Assert.Empty(finish "fan__impl__1")
                // the collection of the first card ends between the look of the second one into the journal and into the folder:
                // the file is there and the journal says nothing. A process that dies after the rename leaves the same
                Usage.collectQuietly ws session
                Assert.True(File.Exists(Usage.usagePath (Runs.sessionDir ws session)))
                let journal = Protected.journalPath ws
                let known = File.ReadAllLines journal
                File.WriteAllLines(journal, known |> Array.filter (fun l -> not (l.Contains Usage.fileName)))
                Assert.NotEqual(known.Length, (File.ReadAllLines journal).Length)
                // of a session with no card out too, where every other file counts
                write (Usage.usagePath (Runs.sessionDir ws "s2")) "{}"
                write (Usage.usagePath (Runs.sessionDir ws "s2") + ".tmp") "{}"
                Assert.Empty(finish "fan__impl__2")
                // nor does the next card see a change between the steps, also when the tool finds a file it did not write
                File.WriteAllText(Usage.usagePath (Runs.sessionDir ws session), "{}")
                Usage.collectQuietly ws session
                write (Usage.usagePath (Runs.sessionDir ws "s3")) "{}"
                match Protected.betweenStepsNow ws session DateTime.UtcNow with
                | Some(changes, _) -> Assert.Empty changes
                | None -> failwith "there is no baseline"
                // the write hook goes on refusing it
                Assert.True((Hooks.guardedArea $"_code_agent/{session}/{Usage.fileName}").IsSome))))

/// A folder with a gitleaks that finds nothing, for `PATH`; the real one where a script cannot stand in for it.
let private pathWithGitleaks (top: string) : string option =
    let path = Environment.GetEnvironmentVariable "PATH"
    if OperatingSystem.IsWindows() then (if (Tools.resolveExecutable "gitleaks").IsSome then Some path else None)
    else
        let file = Path.Combine(top, "bin", "gitleaks")
        write file "#!/bin/sh\nwhile [ $# -gt 0 ]; do\n  if [ \"$1\" = --report-path ]; then echo '[]' > \"$2\"; fi\n  shift\ndone\n"
        TestHelpers.makeProgram file
        Some(string (Path.GetDirectoryName file) + string Path.PathSeparator + path)

[<Fact>]
let ``two step done at once are both accepted, and each writes when its attempt ended`` () =
    withTwoCards (fun h ws ->
        match pathWithGitleaks h.Root with
        | None -> ()
        | Some path ->
            let session = RepoChecksTests.session
            let run (args: string list) = tool ws [ "PATH", path; "CLAUDE_CONFIG_DIR", Path.Combine(h.Root, "config"); "CLAUDE_CODE_SESSION_ID", chatA; "COPILOT_AGENT_SESSION_ID", "" ] args
            let code, _, err = run [ "step"; "next"; session ]
            Assert.True((code = 0), err)
            let keys = [ "fan__impl__1"; "fan__impl__2" ]
            let now = DateTime.UtcNow
            for (n, key) in List.indexed keys do
                let _, sent, _ = handedOut ws key
                agentLog h chatA $"a{n}" "developer" None [ userText now sent; answer $"msg_{n}" now (n + 1) ]
                handIn ws key
            // a main chat of some 10 MB: the first collection is at work while the second command looks at the files
            let filler = String('x', 5000)
            lines (h.Chat chatA) [ for n in 1..2000 -> (answer $"msg_m{n}" now 1).Replace("done", filler) ]
            let started = DateTime.UtcNow
            let both = keys |> List.map (fun key -> Threading.Tasks.Task.Run(fun () -> run [ "step"; "done"; session; key ]))
            for t in both do
                let code, out, err = t.Result
                Assert.True((code = 0), out + err)
            for key in keys do
                let a = Attempts.ofRun (RepoChecksTests.runOf ws key) |> List.exactlyOne
                Assert.True(a.DoneAt.Value >= started.AddSeconds -1.0 && a.DoneAt.Value <= DateTime.UtcNow, $"{a.DoneAt}")
                Assert.Equal(inChat chatA, a.DoneChat)
            Assert.Equal(0, (let (code, _, _) = run [ "usage"; "collect"; session ] in code))
            match Usage.read (Runs.sessionDir ws session) with
            | Usage.Collected d ->
                Assert.Equal<int64 list list>([ [ 1L ]; [ 2L ] ], keys |> List.map (outputs d))
                Assert.Equal(2000L, main d)
            | other -> failwith $"{other}")

[<Fact>]
let ``the lock of a collection is no file of the step that the secret scan reads`` () =
    withTwoCards (fun _ ws ->
        let session = RepoChecksTests.session
        let sdir = Runs.sessionDir ws session
        Attempts.withChats (Some chatA) None (fun () -> Assert.True(Result.isOk (RepoChecksTests.nextOf ws None false)))
        Threading.Thread.Sleep 1100
        for name in [ Runs.usageLockName; Usage.fileName; "note.txt" ] do write (Path.Combine(sdir, name)) "{}"
        let seen = ResizeArray<string>()
        let runner: Secrets.Runner =
            fun exe args cwd env timeout ->
                if args.Head = "dir" then seen.AddRange(Directory.GetFiles(cwd, "*", SearchOption.AllDirectories) |> Array.map (fun f -> string (Path.GetFileName f)))
                RepoChecksTests.fakeGitleaks exe args cwd env timeout
        match Steps.secretScanWith runner (Some "gitleaks") ws sdir "fan__impl__1" (RepoChecksTests.runOf ws "fan__impl__1") [] with
        | Secrets.Clean -> ()
        | other -> failwith $"{other}"
        Assert.Contains("note.txt", seen)
        for name in [ Runs.usageLockName; Usage.fileName ] do Assert.DoesNotContain(name, seen))

[<Fact>]
let ``the lock of a collection that takes far too long is stale, also when its process is alive; the one of a session is not`` () =
    withHost (fun h ws ->
        busy h ws
        let sdir = Runs.sessionDir ws "s1"
        let lock = Path.Combine(sdir, Runs.usageLockName)
        let heldFor (minutes: float) = """{"pid":PID,"at":"AT","token":"t"}""".Replace("PID", string Environment.ProcessId).Replace("AT", iso (DateTime.UtcNow.AddMinutes -minutes))
        write lock (heldFor 5.0)
        match Usage.collectWith (fun () -> false) 0 ws "s1" (at 600.0) with
        | Error e -> Assert.Contains("session is locked", e)
        | other -> failwith $"{other}"
        write lock (heldFor 60.0)
        Assert.Equal(1792L, main (collect ws "s1"))
        write (Runs.lockPath sdir) (heldFor 60.0)
        Assert.True(Result.isError (Runs.withSessionLock sdir (fun () -> DateTime.UtcNow) 0 ignore)))

// ---------------------------------------------------------------------------
// What was counted stays (SC-007)
// ---------------------------------------------------------------------------

/// The amounts alone: how an attempt was found may change.
let private counted (d: Usage.Document) = d.Runs |> List.map (fun r -> r.Key, r.Attempts |> List.map (fun a -> a.Amounts)), d.Orchestration
let private keptLine (d: Usage.Document) = d.Problems |> List.filter (fun p -> p.Contains "earlier collection are kept")

[<Fact>]
let ``with the state and the logs lost the numbers stay for good, through the archive, and later work comes to them`` () =
    withHost (fun h ws ->
        busy h ws
        let first = collect ws "s1"
        Directory.Delete(h.Claude, true)
        File.Delete (Usage.statePath ws "s1").Value
        for _ in 1..3 do
            let d = collect ws "s1"
            Assert.Equal(counted first, counted d)
            Assert.Equal<string list>([ "exact"; "exact" ], links d "plan")
            Assert.Contains("too low", Assert.Single(keptLine d))
        // a new engine run: the cards go to the archive, one with the same key begins
        let sdir = Runs.sessionDir ws "s1"
        Directory.CreateDirectory(Path.Combine(sdir, "runs.archive")) |> ignore
        Directory.Move(Path.Combine(sdir, "runs"), Path.Combine(sdir, "runs.archive", "r0"))
        let day = 24.0 * 60.0
        card (inChat chatA) ws "s1" "plan" "developer" [ { Mark = m5; Out = at (day + 1.0); Done = Some(at (day + 9.0)) } ]
        // the chat goes on in a new file: a little on the first day, and work on the next one
        lines (h.Chat chatA) [ answer "msg_x" (at 100.0) 1; answer "msg_y" (at day) 8192 ]
        agentLog h chatA "a9" "developer" None [ userText (at (day + 1.1)) (prompt m5); answer "msg_z" (at (day + 2.0)) 16384 ]
        for _ in 1..2 do
            let d = collect ws "s1"
            let archived, current = d.Runs |> List.partition (fun r -> r.Archive = Some "r0")
            Assert.Equal<Usage.Amount list list>(first.Runs |> List.collect (fun r -> r.Attempts |> List.map (fun a -> a.Amounts)), archived |> List.collect (fun r -> r.Attempts |> List.map (fun a -> a.Amounts)))
            Assert.Equal<int64 list>([ 16384L ], current |> List.collect (fun r -> r.Attempts |> List.map outputOf))
            Assert.Equal<(string * int64) list>([ "2026-11-10", 1792L; "2026-11-11", 8192L ], d.Orchestration |> List.map (fun a -> a.Day, a.Output))
            Assert.Single(keptLine d) |> ignore)

[<Fact>]
let ``with only the state lost everything is counted again, and nothing is kept`` () =
    withHost (fun h ws ->
        busy h ws
        // a card that is found by time, until a second agent fits it
        card (inChat chatA) ws "s1" "draw" "architect" [ { Mark = m5; Out = at 1.0; Done = Some(at 9.0) } ]
        agentLog h chatA "b1" "architect" None [ userText (at 2.0) "Do"; answer "msg_h" (at 3.0) 1 ]
        let first = collect ws "s1"
        File.Delete (Usage.statePath ws "s1").Value
        Assert.Equal<Usage.RunUsage list>(first.Runs, (collect ws "s1").Runs)
        agentLog h chatA "b2" "architect" None [ userText (at 2.5) "Do"; answer "msg_i" (at 3.5) 1 ]
        // the numbers that went were wrong, not lost
        Assert.Equal<string list>([ "none" ], links (collect ws "s1") "draw"))

[<Fact>]
let ``a session that was deleted and made again under the same name does not get the calls of the old one`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "old" "developer" [ { Mark = m1; Out = at 2.0; Done = Some(at 3.0) } ]
        agentLog h chatA "a1" "developer" None [ userText (at 2.1) (prompt m1); answer "msg_c" (at 2.5) 64 ]
        lines (h.Chat chatA) [ answer "msg_1" (at 1.0) 1; answer "msg_2" (at 30.0) 2; answer "msg_3" (at 85.0) 4 ]
        Assert.Equal(1L, main (collect ws "s1"))
        Directory.Delete(Runs.sessionDir ws "s1", true)
        write (Path.Combine(Runs.sessionDir ws "s1", "state.json")) ("""{"created":"CREATED","status":"in_progress"}""".Replace("CREATED", iso (at 60.0)))
        card (inChat chatA) ws "s1" "new" "developer" [ { Mark = m5; Out = at 80.0; Done = Some(at 90.0) } ]
        for _ in 1..2 do
            let d = collect ws "s1"
            Assert.Equal<string list>([ "new" ], d.Runs |> List.map (fun r -> r.Key))
            Assert.Equal(4L, main d)
            Assert.Empty(keptLine d))

[<Fact>]
let ``a session whose start is not known counts from its first card and says so`` () =
    withHost (fun h ws ->
        // the folder is newer than the first card: a copy, or a file system that does not keep when a folder was made
        sessionAt ws "s1" (at -500.0)
        File.Delete (Usage.statePath ws "s1").Value
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Chat chatA) [ answer "msg_1" (at 0.5) 2; answer "msg_2" (at 5.0) 4 ]
        for _ in 1..2 do
            let d = collect ws "s1"
            Assert.Equal(4L, main d)
            Assert.Contains(d.Problems, fun p -> p.Contains "start of the session is not known")
        sessionAt ws "s1" (at 0.0)
        let d = collect ws "s1"
        Assert.Equal(6L, main d)
        Assert.Empty d.Problems)

[<Fact>]
let ``a session whose state.json has a day only, or nothing, began when its folder was made`` () =
    // .NET on Linux does not know when a folder was made and gives its last change, which the lock of the collection is
    let known =
        let dir = Directory.CreateTempSubdirectory("reins-made-").FullName
        try
            let made = Directory.GetCreationTimeUtc dir
            Threading.Thread.Sleep 50
            File.WriteAllText(Path.Combine(dir, "a.txt"), "")
            Directory.GetCreationTimeUtc dir = made
        finally Directory.Delete(dir, true)
    for created in [ "\"created\":\"2026-12-20\","; "" ] do
        withHost (fun h ws ->
            write (Path.Combine(Runs.sessionDir ws "s1", "state.json")) ("{" + created + "\"status\":\"in_progress\"}")
            let now = DateTime.UtcNow
            card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = now.AddMinutes(if known then 3.0 else -3.0); Done = Some(now.AddMinutes 9.0) } ]
            lines (h.Chat chatA) [ answer "msg_1" (now.AddMinutes -5.0) 1; answer "msg_2" (now.AddMinutes 1.0) 2; answer "msg_3" (now.AddMinutes 5.0) 4 ]
            let d = collect ws "s1"
            Assert.Equal(6L, main d)
            // where it is not known, the first card stands for it, and that is said
            if known then Assert.Empty d.Problems
            else Assert.Contains("start of the session is not known", Assert.Single d.Problems))

// ---------------------------------------------------------------------------
// Each call once, in the right place (FR-029)
// ---------------------------------------------------------------------------

[<Fact>]
let ``an agent found by time stays found when its log is copied to a resumed chat or moved to another folder`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "architect" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        let log = [ userText (at 2.0) "Do"; answer "msg_1" (at 3.0) 1 ]
        agentLog h chatA "a1" "architect" None log
        let found (what: string) =
            let d = collect ws "s1"
            Assert.True((links d "one", outputs d "one") = ([ "by_time" ], [ 1L ]), $"""%s{what}: %A{attemptsOf d "one"}""")
        found "at first"
        // the chat is resumed as another one, where step done was called
        agentLog h chatB "a1" "architect" None log
        let run = match Runs.tryReadRun (Runs.sessionDir ws "s1") "one" with Some(Ok r) -> r | other -> failwith $"{other}"
        Attempts.markDone (at 9.0) (inChat chatB) run
        Runs.writeRun (Runs.sessionDir ws "s1") run
        found "copied to a resumed chat"
        // the project folder has another name now
        let moved = Path.Combine(h.Claude, "-moved")
        Directory.CreateDirectory(Path.Combine(moved, chatA, "subagents")) |> ignore
        for ending in [ ".jsonl"; ".meta.json" ] do File.Copy(h.Agent(chatA, "a1").Replace(".jsonl", ending), Path.Combine(moved, chatA, "subagents", "agent-a1" + ending))
        found "in two folders"
        Directory.Delete(Path.Combine(h.Claude, "-work-shop"), true)
        found "moved")

/// Two sessions in two chats: the second chat is the first one resumed, with its messages in it. What the first session has
/// is a power of two below 100, the second one the hundreds.
let private forked (h: Host) (ws: string) =
    for name in [ "s1"; "s2" ] do sessionAt ws name (at 0.0)
    card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 5.0; Done = Some(at 9.0) } ]
    card (inChat chatB) ws "s2" "one" "developer" [ { Mark = m2; Out = at 30.0; Done = Some(at 40.0) } ]
    // the last one comes after every command of the first session
    let old = [ answer "msg_a" (at 1.0) 1; answer "msg_b" (at 7.0) 2; answer "msg_c" (at 12.0) 100 ]
    lines (h.Chat chatA) old
    lines (h.Chat chatB) (old @ [ answer "msg_d" (at 20.0) 200 ])

[<Fact>]
let ``a call that two sessions have in their chats counts once, whichever collects first and however often`` () =
    for order in [ [ "s1"; "s2" ]; [ "s2"; "s1" ]; [ "s2"; "s2"; "s1" ]; [ "s1"; "s2"; "s1" ]; [ "s2"; "s1"; "s2"; "s1" ] ] do
        withHost (fun h ws ->
            forked h ws
            for name in order do collect ws name |> ignore
            let stored (name: string) = match Usage.read (Runs.sessionDir ws name) with Usage.Collected d -> main d | other -> failwith $"{other}"
            Assert.True((stored "s1", stored "s2") = (3L, 300L), $"""%s{String.Join(", ", order)}: {stored "s1"} and {stored "s2"}"""))

[<Fact>]
let ``the calls of a deleted session, or of one that saw none of them, are not looked at`` () =
    withHost (fun h ws ->
        forked h ws
        Assert.Equal((3L, 300L), (main (collect ws "s1"), main (collect ws "s2")))
        let stored (name: string) = match Usage.read (Runs.sessionDir ws name) with Usage.Collected d -> d | other -> failwith $"{other}"
        // out of time at any moment: what is not compared is told, and the numbers of the other session stay right
        let mutable told = 0
        for calls in 1..30 do
            for name in [ "s2"; "s1" ] do
                let asked = ref 0
                Assert.True(Result.isOk (Usage.collectWith (fun () -> Threading.Interlocked.Increment asked > calls) 0 ws name (at 600.0)))
                let skipped = (stored name).Problems |> List.exists (fun p -> p.Contains "not compared")
                if skipped then told <- told + 1
                Assert.True((skipped || main (stored "s2") = 300L) && main (stored "s1") = 3L, $"""{calls} {name}: {main (stored "s1")} {main (stored "s2")}""")
            collect ws "s2" |> ignore
        Assert.True((told > 0))
        // the file of the other session cannot be written: that is no trouble of this one
        write (Path.Combine(Usage.usagePath (Runs.sessionDir ws "s2") + ".tmp", "x")) ""
        File.WriteAllText(Usage.usagePath (Runs.sessionDir ws "s2"), File.ReadAllText(Usage.usagePath (Runs.sessionDir ws "s2")).Replace("300", "303"))
        Assert.Equal(3L, main (collect ws "s1"))
        Directory.Delete(Usage.usagePath (Runs.sessionDir ws "s2") + ".tmp", true)
        Directory.Delete(Runs.sessionDir ws "s1", true)
        Assert.Equal(303L, main (collect ws "s2")))

[<Fact>]
let ``a session that is deleted while another one is collected does not come back`` () =
    // whenever it happens during the collection of the first session
    for moment in 1..12 do
        withHost (fun h ws ->
            forked h ws
            for name in [ "s1"; "s2" ] do collect ws name |> ignore
            let other = Runs.sessionDir ws "s2"
            let asked = ref 0
            let late () =
                if Threading.Interlocked.Increment asked = moment then Directory.Delete(other, true)
                false
            Assert.True(Result.isOk (Usage.collectWith late 0 ws "s1" (at 600.0)))
            Assert.True((asked.Value < moment || not (Directory.Exists other)), $"deleted at {moment}: the folder is there again"))

[<Fact>]
let ``a headless agent that runs step done itself is not the orchestration`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        cardOn "copilot" (Some chatB) (Some { Host = Attempts.copilot; Id = chatB }) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Events chatB) [ record "u1" (at 2.0) 100 0 0 5 1_000_000_000L ]
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 5L ], outputs d "one")
        Assert.Empty d.Orchestration
        // the same when another session only names that chat
        sessionAt ws "s2" (at 0.0)
        cardOn "copilot" None (Some { Host = Attempts.copilot; Id = chatB }) ws "s2" "two" "developer" [ { Mark = m2; Out = at 3.0; Done = Some(at 9.0) } ]
        Assert.Empty (collect ws "s2").Orchestration
        // a chat with only a total asks for nothing then
        lines (h.Events chatB) [ shutdown (at 4.0) 6 ]
        Assert.Empty (collect ws "s1").Problems)

[<Fact>]
let ``calls of an agent whose parent is not known are told with their number`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        agentLog h chatA "a1" "developer" None [ userText (at 1.1) (prompt m1); answer "msg_1" (at 3.0) 1 ]
        // started by the main chat, which is known
        agentLog h chatA "a2" "Explore" None [ userText (at 3.1) "look"; answer "msg_2" (at 4.0) 2 ]
        Assert.Empty (collect ws "s1").Problems
        agentLog h chatA "a3" "Explore" (Some "gone") [ userText (at 3.1) "look"; answer "msg_3" (at 4.0) 4; answer "msg_4" (at 4.0) 4 ]
        // an agent of an agent that does not say of which
        agentLog h chatA "a4" "Explore" None [ userText (at 3.1) "look"; answer "msg_5" (at 4.0) 8 ]
        write (h.Agent(chatA, "a4").Replace(".jsonl", ".meta.json")) """{"agentType":"Explore","spawnDepth":2}"""
        // what one of them started, and calls from before the session or after its last command
        agentLog h chatA "a5" "Explore" (Some "a3") [ userText (at 3.2) "look"; answer "msg_6" (at 4.1) 16 ]
        agentLog h chatA "a6" "Explore" (Some "gone") [ userText (at -5.0) "look"; answer "msg_7" (at -4.0) 16; answer "msg_8" (at 50.0) 16 ]
        for _ in 1..2 do
            let d = collect ws "s1"
            Assert.Equal<int64 list>([ 1L ], outputs d "one")
            Assert.StartsWith("4 call(s) of 3 agent(s) that another agent started are not counted", Assert.Single d.Problems))

[<Fact>]
let ``a call that has no numbers or no id is no call with zero tokens`` () =
    withHost (fun h ws ->
        let part (kind: string) (fields: (string * obj) list) = json (("type", box kind) :: fields)
        let bad =
            [ answerWith "msg_2" (at 2.0) opus []
              answerWith "msg_3" (at 3.0) opus [ "prompt_tokens" => 5000; "completion_tokens" => 700 ]
              answerWith "msg_4" (at 3.0) opus [ "input_tokens" => 5 ]
              answerWith "msg_5" (at 3.0) opus [ "input_tokens" => "5"; "output_tokens" => 7 ]
              answerWith "msg_6" (at 3.0) opus (numbers (1, 1, 1, 1, 1) @ [ "iterations" => JsonArray(part "message" (numbers (1, 0, 0, 0, 1)), part "message" []) ])
              (answer "x" (at 3.0) 77).Replace("\"id\":\"x\",", "")
              (answer "msg_7" (at 3.0) 77).Replace("\"timestamp\"", "\"time\"") ]
        let d = one h ws (answer "msg_1" (at 2.0) 1 :: answerWith "msg_8" (at 3.0) "<synthetic>" [] :: bad)
        Assert.Equal((1L, 1L), (let a = single d in a.Calls, a.Output))
        Assert.StartsWith("7 line(s) with a call", Assert.Single d.Problems)
        // told as long as the file is there, and each line once
        Assert.StartsWith("7 line(s) with a call", Assert.Single (collect ws "s1").Problems)
        // Copilot, single calls and totals
        cardOn "copilot" (Some chatB) None ws "s1" "two" "developer" [ { Mark = m2; Out = at 1.0; Done = Some(at 9.0) } ]
        let good = record "u1" (at 2.0) 1 0 0 5 1_000_000L
        lines (h.Events chatB) [ good; (record "u2" (at 2.0) 1 0 0 5 1_000_000L).Replace("inputTokens", "input"); (record "u3" (at 2.0) 1 0 0 5 1_000_000L).Replace("timestamp", "time") ]
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 5L ], outputs d "two")
        Assert.StartsWith("9 line(s) with a call", Assert.Single d.Problems)
        cardOn "copilot" (Some "dddddddd-4444-4444-8444-dddddddddddd") None ws "s1" "three" "developer" [ { Mark = m3; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Events "dddddddd-4444-4444-8444-dddddddddddd") [ (shutdown (at 4.0) 6).Replace("outputTokens", "output") ]
        let d = collect ws "s1"
        Assert.Empty((attemptsOf d "three").Head.Amounts)
        Assert.StartsWith("10 line(s) with a call", Assert.Single d.Problems))

[<Fact>]
let ``an answer over midnight UTC keeps the day it began`` () =
    withHost (fun h ws ->
        let before, after = DateTime(2026, 11, 10, 23, 59, 58, DateTimeKind.Utc), DateTime(2026, 11, 11, 0, 0, 3, DateTimeKind.Utc)
        let d = one h ws [ answer "msg_1" before 1; answer "msg_1" after 50 ]
        Assert.Equal(("2026-11-10", 50L), (let a = single d in a.Day, a.Output))
        // also when the end of it is read later
        append (h.Agent(chatA, "a1")) [ answer "msg_1" (after.AddSeconds 5.0) 60; answer "msg_2" after 1 ]
        Assert.Equal<(string * int64) list>([ "2026-11-10", 60L; "2026-11-11", 1L ], amounts (collect ws "s1") |> List.map (fun a -> a.Day, a.Output)))

[<Fact>]
let ``a notice about a finished task is no message to the agent, although a mark stands in it`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        for (key, mark) in [ "one", m1; "two", m2 ] do card (inChat chatA) ws "s1" key "developer" [ { Mark = mark; Out = at 1.0; Done = None } ]
        let origin = json [ "kind" => "task-notification" ]
        let asUser = json [ "type" => "user"; "timestamp" => iso (at 3.0); "origin" => origin.DeepClone(); "message" => json [ "content" => prompt m2 ] ]
        let asCommand = json [ "type" => "attachment"; "timestamp" => iso (at 4.0); "attachment" => json [ "type" => "queued_command"; "prompt" => prompt m2; "origin" => origin.DeepClone() ] ]
        agentLog h chatA "a1" "developer" None
            [ userText (at 1.1) (prompt m1); answer "msg_1" (at 2.0) 1; asUser.ToJsonString(); answer "msg_2" (at 3.5) 2; asCommand.ToJsonString(); answer "msg_3" (at 5.0) 4 ]
        let d = collect ws "s1"
        Assert.Equal<int64 list>([ 7L ], outputs d "one")
        Assert.Equal<string list>([ "none" ], links d "two"))

[<Fact>]
let ``the name of a model shows no account and no resource of a cloud`` () =
    let cases =
        [ opus, opus
          "claude-opus-5-5[1m]", "claude-opus-5-5[1m]"
          "claude-haiku-4-5-20251001", "claude-haiku-4-5-20251001"
          "gpt-6-luna", "gpt-6-luna"
          "us.anthropic.claude-opus-5-5-20251101-v1:0", "claude-opus-5-5-20251101"
          "anthropic.claude-opus-5-5-v1", "claude-opus-5-5"
          "arn:aws:bedrock:us-east-1:123456789012:inference-profile/us.anthropic.claude-opus-5-5-v1:0", "claude-opus-5-5"
          "arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc123def456", "unknown"
          "arn:aws:sagemaker:us-east-1:123456789012:endpoint/team-claude-billing", "unknown"
          "claude-opus-5-5@20251101", "claude-opus-5-5@20251101"
          "projects/shop-prod-1/locations/us/publishers/anthropic/models/claude-opus-5-5@20251101", "claude-opus-5-5@20251101"
          "my-account-123456789012", "unknown"
          "claude-123456789012", "unknown"
          "arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/claude-shop-billing", "unknown"
          "application-inference-profile/abc", "unknown"
          "123456789012", "unknown" ]
    withHost (fun h ws ->
        let d = one h ws [ for (i, (raw, _)) in List.indexed cases -> answerWith $"msg_{i}" (at 2.0) raw (numbers (0, 0, 0, 0, 1)) ]
        Assert.Equal<(string * int64) list>(cases |> List.countBy snd |> List.map (fun (m, n) -> m, int64 n) |> List.sort, amounts d |> List.map (fun a -> a.Model, a.Output) |> List.sort)
        for text in [ everything ws; everything (Path.Combine(h.Root, "state")) ] do
            for part in [ "123456789012"; "shop-prod-1"; "shop-billing"; "arn:"; "abc123def456" ] do Assert.False(text.Contains part, part))

[<Fact>]
let ``a price of the Anthropic API is not given for a call through a cloud`` () =
    withHost (fun h ws ->
        let d = one h ws [ answerWith "msg_1" (at 2.0) "us.anthropic.claude-opus-5-5-v1:0" (numbers (1, 0, 0, 0, 1)) ]
        Assert.Equal((opus, None), (let a = single d in a.Model, a.Usd)))

[<Fact>]
let ``the run records of other sessions are read while somebody writes them`` () =
    withHost (fun h ws ->
        busy h ws
        // as another reins process holds it; only Windows minds
        use _held = new FileStream(Runs.runPath (Runs.sessionDir ws "s2") "plan", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite ||| FileShare.Delete)
        Assert.Equal(1792L, main (collect ws "s1")))

// ---------------------------------------------------------------------------
// The agents of an attempt (FR-038)
// ---------------------------------------------------------------------------

let private agentsIn (d: Usage.Document) (key: string) (attempt: int) = (attemptsOf d key |> List.item (attempt - 1)).Agents

/// Title, type, title of the parent, output.
let private shownAgents (agents: Usage.AgentUsage list) =
    let titleOf (id: string) = (agents |> List.find (fun a -> a.Id = id)).Title |> Option.defaultValue "-"
    agents |> List.map (fun a -> Option.defaultValue "-" a.Title, a.Agent, a.Parent |> Option.map titleOf, a.Amounts |> List.sumBy (fun x -> x.Output))

/// The amounts of the agents of every attempt make up those of the attempt.
let private addsUp (d: Usage.Document) =
    for r in d.Runs do
        for a in r.Attempts do
            let sum (xs: Usage.Amount list) =
                xs
                |> List.groupBy (fun x -> x.Day, x.Host, x.Model)
                |> List.map (fun (place, xs) ->
                    let n (f: Usage.Amount -> int64) = xs |> List.sumBy f
                    place, n (fun x -> x.Calls), n (fun x -> x.Input), n (fun x -> x.CacheRead), n (fun x -> x.CacheWrite), n (fun x -> x.Output), xs |> List.sumBy (fun x -> defaultArg x.Usd 0m), xs |> List.sumBy (fun x -> defaultArg x.Credits 0m))
                |> List.sort
            Assert.Equal<_ list>(sum a.Amounts, sum (a.Agents |> List.collect (fun g -> g.Amounts)))
            Assert.Equal<string list>(List.distinct (a.Agents |> List.map (fun g -> g.Id)), a.Agents |> List.map (fun g -> g.Id))
            for g in a.Agents do Assert.True(g.Parent |> Option.forall (fun p -> a.Agents |> List.exists (fun x -> x.Id = p)))

[<Fact>]
let ``the name of an agent is one short line in which nothing hides, and none when it looks like a secret`` () =
    let secret = "ghp_" + "a1B2c3D4e5F6g7H8i9J0k1L2m3N4o5P6q7R8"
    let some (s: string) = Some s
    let emoji = "\U0001F600"
    for raw, expected in
        [ "Write the plan", some "Write the plan"
          "  two\r\n\tlines \u2028 here ", some "two lines here"
          "bell\u0007 esc\u001b[31m", some "bell esc [31m"
          "a\u202Eb\u200Bc\u3164d\uFEFF", some "abcd"
          "", None
          " \n\u200B ", None
          "use " + secret, None
          // cut in two by a sign nobody sees, and beyond what is kept
          "use " + secret.Insert(12, "\u200B"), None
          String('x', 200) + " " + secret, None
          String('x', 120), some (String('x', 120))
          String('x', 121), some (String('x', 120))
          String('x', 119) + emoji, some (String('x', 119)) ] do
        Assert.Equal<string option>(expected, UsageLogs.titleOf raw)

[<Fact>]
let ``the agents of an attempt: who started whom, since when, and amounts that make up the attempt's`` () =
    withHost (fun h ws ->
        busy h ws
        writeMeta h chatA "a1" "developer" None "Plan it"
        writeMeta h chatA "a3" "Explore" (Some "a1") "Read\nthe tests"
        // a3 starts one that makes no call, which starts one that does, and one that starts nobody and makes none
        agentLog h chatA "b1" "Middle" (Some "a3") [ userText (at 5.5) "Go on" ]
        agentLog h chatA "b2" "Last" (Some "b1") [ userText (at 5.6) "Go on"; answerWith "msg_l" (at 5.7) "claude-haiku-4-5" (numbers (3, 5, 7, 11, 8192)) ]
        agentLog h chatA "b3" "Idle" (Some "a3") [ userText (at 5.6) "Go on" ]
        writeMeta h chatA "b1" "Middle" (Some "a3") "middle"
        writeMeta h chatA "b2" "Last" (Some "b1") "last"
        let d = collect ws "s1"
        addsUp d
        Assert.Equal<(string * string * string option * int64) list>(
            [ "Plan it", "developer", None, 3L; "Read the tests", "Explore", Some "Plan it", 16L; "middle", "Middle", Some "Read the tests", 0L; "last", "Last", Some "middle", 8192L ],
            shownAgents (agentsIn d "plan" 1))
        let first, again = agentsIn d "plan" 1, agentsIn d "plan" 2
        let times (a: Usage.AgentUsage) = Option.map iso a.From, Option.map iso a.To
        Assert.Equal<(string option * string option) list>(
            [ Some(iso (at 2.1)), Some(iso (at 9.0)); Some(iso (at 5.0)), Some(iso (at 5.1)); Some(iso (at 5.5)), None; Some(iso (at 5.6)), Some(iso (at 5.7)) ],
            first |> List.map times)
        // the retry in the same agent: the same id, since the message that brought it
        Assert.Equal<(string * string * string option * int64) list>([ "Plan it", "developer", None, 4L ], shownAgents again)
        Assert.Equal((first.Head.Id, (Some(iso (at 11.1)), Some(iso (at 12.0)))), (again.Head.Id, times again.Head))
        Assert.Matches("^[0-9a-f]{12}$", first.Head.Id))

[<Fact>]
let ``a parent that worked on another attempt, or that started itself, is none`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        card (inChat chatA) ws "s1" "two" "developer" [ { Mark = m2; Out = at 1.0; Done = Some(at 9.0) } ]
        agentLog h chatA "a1" "developer" None [ userText (at 1.1) (prompt m1); answer "msg_1" (at 3.0) 1 ]
        // the agent of one card started the one of the other
        agentLog h chatA "a2" "developer" (Some "a1") [ userText (at 2.0) (prompt m2); answer "msg_2" (at 3.0) 2 ]
        // a broken pair that names each other
        agentLog h chatA "a3" "developer" (Some "a4") [ userText (at 2.0) (prompt m2); answer "msg_3" (at 4.0) 4 ]
        agentLog h chatA "a4" "developer" (Some "a3") [ userText (at 2.1) (prompt m2); answer "msg_4" (at 4.0) 8 ]
        let d = collect ws "s1"
        addsUp d
        Assert.Equal<string option list>([ None ], agentsIn d "one" 1 |> List.map (fun a -> a.Parent))
        Assert.Equal<string option list>([ None; None; None ], agentsIn d "two" 1 |> List.map (fun a -> a.Parent)))

[<Fact>]
let ``an answer in the logs of two agents is the one's whose card is known, and counts once`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        card (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        agentLog h chatA "a1" "developer" None [ userText (at 1.0) "something"; answer "msg_1" (at 3.0) 1 ]
        agentLog h chatA "a2" "developer" None [ userText (at 1.1) (prompt m1); answer "msg_1" (at 3.0) 1; answer "msg_2" (at 4.0) 2 ]
        writeMeta h chatA "a2" "developer" None "mine"
        let d = collect ws "s1"
        addsUp d
        Assert.Equal<(string * string * string option * int64) list>([ "mine", "developer", None, 3L ], shownAgents (agentsIn d "one" 1)))

[<Fact>]
let ``a card in a session of its own: its main chat is its agent, and what that started hangs below it`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        cardOn "claude" (Some chatB) (inChat chatA) ws "s1" "one" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 9.0) } ]
        lines (h.Chat chatB) [ userText (at 1.1) (prompt m1); answer "msg_1" (at 2.0) 1 ]
        agentLog h chatB "c1" "Explore" None [ userText (at 3.0) "look"; answer "msg_2" (at 3.5) 2 ]
        agentLog h chatB "c2" "Explore" (Some "c1") [ userText (at 4.0) "look"; answer "msg_3" (at 4.5) 4 ]
        writeMeta h chatB "c1" "Explore" None "first"
        writeMeta h chatB "c2" "Explore" (Some "c1") "second"
        // the log says that another agent started it, and not which one
        agentLog h chatB "c3" "Explore" None [ userText (at 5.0) "look"; answer "msg_4" (at 5.5) 8 ]
        write (metaFile h chatB "c3") """{"agentType":"Explore","spawnDepth":2}"""
        let d = collect ws "s1"
        addsUp d
        let agents = agentsIn d "one" 1
        Assert.Equal<(string * string * int64) list>([ "-", "developer", 1L; "first", "Explore", 2L; "second", "Explore", 4L; "-", "Explore", 8L ], shownAgents agents |> List.map (fun (t, k, _, n) -> t, k, n))
        Assert.Equal<string option list>([ None; Some agents[0].Id; Some agents[1].Id; None ], agents |> List.map (fun a -> a.Parent))
        Assert.Equal((Some(iso (at 1.1)), Some(iso (at 2.0))), (Option.map iso agents[0].From, Option.map iso agents[0].To))
        // the id of the chat is nowhere in it
        Assert.DoesNotContain(chatB, (build [ ws ]).ToJsonString()))

[<Fact>]
let ``two Copilot chats are two agents, one each, and an attempt without data has none`` () =
    withHost (fun h ws ->
        sessionAt ws "s1" (at 0.0)
        for (key, chat, mark) in [ "one", chatA, m1; "two", chatB, m2 ] do
            cardOn "copilot" (Some chat) None ws "s1" key "developer" [ { Mark = mark; Out = at 1.0; Done = Some(at 9.0) } ]
            lines (h.Events chat) [ record ("u" + key) (at 2.0) 100 60 10 5 1_000_000_000L ]
        card None ws "s1" "none" "developer" [ { Mark = m3; Out = at 1.0; Done = None } ]
        let d = collect ws "s1"
        addsUp d
        let one, two = List.exactlyOne (agentsIn d "one" 1), List.exactlyOne (agentsIn d "two" 1)
        Assert.Equal(("developer", None, None), (one.Agent, one.Title, one.Parent))
        Assert.NotEqual<string>(one.Id, two.Id)
        Assert.Empty(agentsIn d "none" 1))

[<Fact>]
let ``a log that did not grow gets the name of its agent, and keeps it when the host deletes it`` () =
    withHost (fun h ws ->
        busy h ws
        collect ws "s1" |> ignore
        let titles () = agentsIn (collect ws "s1") "plan" 1 |> List.map (fun a -> a.Title)
        Assert.Equal<string option list>([ Some "a task"; Some "a task" ], titles ())
        // the state and the file as a reins from before the names wrote them
        let path = (Usage.statePath ws "s1").Value
        let state = JsonNode.Parse(File.ReadAllText path).AsObject()
        for l in items state "logs" do l.Remove "title" |> ignore
        File.WriteAllText(path, state.ToJsonString())
        let file = Usage.usagePath (Runs.sessionDir ws "s1")
        let usage = JsonNode.Parse(File.ReadAllText file).AsObject()
        for r in items usage "runs" do for a in items r "attempts" do a.Remove "agents" |> ignore
        File.WriteAllText(file, usage.ToJsonString())
        match Usage.read (Runs.sessionDir ws "s1") with
        | Usage.Collected old ->
            Assert.Empty(agentsIn old "plan" 1)
            Assert.Equal<int64 list>([ 19L; 4L ], outputs old "plan")
        | other -> failwith $"{other}"
        File.Delete(metaFile h chatA "a3")
        writeMeta h chatA "a1" "developer" None "Plan it"
        Assert.Equal<string option list>([ Some "Plan it"; None ], titles ())
        File.Delete(metaFile h chatA "a1")
        Assert.Equal<string option list>([ Some "Plan it"; None ], titles ())
        // neither the log nor the calls are there any more: the agents stay with the numbers
        let before = (collect ws "s1").Runs
        Directory.Delete(h.Claude, true)
        File.Delete path
        Assert.Equal<Usage.AgentUsage list list>(before |> List.collect (fun r -> r.Attempts |> List.map (fun a -> a.Agents)), (collect ws "s1").Runs |> List.collect (fun r -> r.Attempts |> List.map (fun a -> a.Agents))))

// ---------------------------------------------------------------------------
// Showing: hub document, table, limits (FR-033 to FR-036)
// ---------------------------------------------------------------------------

let private long (o: JsonObject) (key: string) = o[key].GetValue<int64>()

[<Fact>]
let ``the hub document has the usage of sessions, steps and attempts, and rows that add up to the total`` () =
    withHost (fun h ws ->
        busy h ws
        let empty = session (workspace (build [ ws ]) ws) "s1"
        Assert.Equal("not_collected", str (sub empty "usage") "state")
        Assert.Equal((2L, 2L), (long (sub empty "usage") "cards", long (sub empty "usage") "cards_without_data"))
        let updated = str empty "updated_at"
        collect ws "s1" |> ignore
        // collecting is no activity of the session, whenever it is done
        write (Path.Combine(Runs.sessionDir ws "s1", Runs.usageLockName)) "{}"
        for file in [ Usage.fileName; Runs.usageLockName ] do File.SetLastWriteTimeUtc(Path.Combine(Runs.sessionDir ws "s1", file), DateTime.UtcNow.AddHours 1.0)
        let w = workspace (build [ ws ]) ws
        let s = session w "s1"
        Assert.Equal(updated, str s "updated_at")
        let u = sub s "usage"
        Assert.Equal(("collected", 0L), (str u "state", long u "cards_without_data"))
        Assert.Equal(1823L, long (sub u "total") "output")
        Assert.Equal(4L, long (sub u "later_attempts") "output")
        let step key = items s "steps" |> List.find (fun x -> str x "key" = key)
        Assert.Null((step "gate")["usage"])
        Assert.Equal<(int64 * string * int64) list>(
            [ 1L, "exact", 19L; 2L, "exact", 4L ],
            items (step "plan") "usage" |> List.map (fun a -> long a "attempt", str a "link", items a "amounts" |> List.sumBy (fun x -> long x "output")))
        let all = sub w "usage"
        // s2 is not collected yet
        Assert.Equal((3L, 1L), (long all "cards", long all "cards_without_data"))
        let rows = items all "rows"
        Assert.Equal(long (sub all "total") "output", rows |> List.sumBy (fun r -> long r "output"))
        Assert.Equal<(string * string * bool * int64) list>(
            [ null, ".", false, 1792L; "developer", ".", false, 27L; "developer", ".", true, 4L ],
            rows |> List.map (fun r -> str r "agent", str r "repo", r["later_attempt"].GetValue<bool>(), long r "output"))
        Assert.All(rows, fun r -> Assert.Equal("2026-11-10", str r "day"))
        Assert.Equal<(string * int64 * int64) list>([ "2026-11-10", 3L, 1L ], items all "card_counts" |> List.map (fun c -> str c "day", long c "cards", long c "without_data"))
        // the dashboard reads this one file: with the logs gone it says the same
        Directory.Delete(h.Claude, true)
        Assert.Equal(all.ToJsonString(), (sub (workspace (build [ ws ]) ws) "usage").ToJsonString()))

/// The fields of an interface in contracts/hub-json.md, in order.
let private inContract (name: string) : string list =
    let text = File.ReadAllText(Path.Combine(checkout (), "specs", "020-project-dashboard", "contracts", "hub-json.md")).Replace("\r\n", "\n")
    let from = text.IndexOf($"interface {name} {{", StringComparison.Ordinal)
    Assert.True(from >= 0, $"no interface {name} in hub-json.md")
    let body = text.Substring(from, text.IndexOf("\n}", from, StringComparison.Ordinal) - from)
    [ for m in Text.RegularExpressions.Regex.Matches(body, "\n  ([a-z_]+): ") -> m.Groups[1].Value ]

[<Fact>]
let ``the usage in the hub document has the fields of its contract`` () =
    withHost (fun h ws ->
        busy h ws
        collect ws "s1" |> ignore
        // an earlier engine run too
        let sdir = Runs.sessionDir ws "s1"
        Directory.CreateDirectory(Path.Combine(sdir, "runs.archive", "r0")) |> ignore
        Directory.Move(Path.Combine(sdir, "runs", "code"), Path.Combine(sdir, "runs.archive", "r0", "code"))
        collect ws "s1" |> ignore
        let w = workspace (build [ ws ]) ws
        let s = session w "s1"
        let keys (o: JsonObject) = o |> Seq.map (fun (KeyValue(k, _)) -> k) |> Seq.toList
        let same (name: string) (o: JsonObject) = Assert.Equal<string list>(inContract name, keys o)
        let used, all = sub s "usage", sub w "usage"
        same "SessionUsage" used
        for key in [ "total"; "later_attempts" ] do same "Sum" (sub used key)
        same "WorkspaceUsage" all
        same "Sum" (sub all "total")
        Assert.NotEmpty(items all "rows")
        for r in items all "rows" do same "UsageRow" r
        let earlier = items used "earlier_cards" |> List.exactlyOne
        Assert.Equal<string list>([ "key"; "repo"; "attempts" ], keys earlier)
        let attempts = items earlier "attempts" @ (items s "steps" |> List.filter (fun x -> not (isNull x["usage"])) |> List.collect (fun x -> items x "usage"))
        Assert.Equal(3, attempts.Length)
        for a in attempts do same "AttemptUsage" a
        let agents = attempts |> List.collect (fun a -> items a "agents")
        Assert.Equal(4, agents.Length)
        for a in agents do same "AgentUsage" a
        for x in items used "orchestration" @ (attempts @ agents |> List.collect (fun a -> items a "amounts")) do same "UsageAmount" x
        Assert.Equal<string list>([ "day"; "repo"; "agent"; "cards"; "without_data" ], keys (items all "card_counts").Head)
        Assert.Equal<string list>(UsageLimits.limitKeys, keys (sub all "limits")))

[<Fact>]
let ``a card of a new engine run with an old key has no usage yet, and the old numbers stay with the earlier run`` () =
    withHost (fun h ws ->
        busy h ws
        collect ws "s1" |> ignore
        let sdir = Runs.sessionDir ws "s1"
        Directory.CreateDirectory(Path.Combine(sdir, "runs.archive")) |> ignore
        Directory.Move(Path.Combine(sdir, "runs"), Path.Combine(sdir, "runs.archive", "r0"))
        card (inChat chatA) ws "s1" "plan" "developer" [ { Mark = m5; Out = at 60.0; Done = None } ]
        let look () =
            let w = workspace (build [ ws ]) ws
            let s = session w "s1"
            let plan = items s "steps" |> List.find (fun x -> str x "key" = "plan")
            let attempts = items plan "usage"
            let u = sub s "usage"
            Assert.Equal<(string * int) list>([ "none", 0 ], attempts |> List.map (fun a -> str a "link", (items a "amounts").Length))
            Assert.Equal<string list>([ "code"; "plan" ], items u "earlier_cards" |> List.map (fun c -> str c "key"))
            Assert.Equal((3L, 1L, 1823L), (long u "cards", long u "cards_without_data", long (sub u "total") "output"))
            Assert.Equal(1823L + 0L, items (sub w "usage") "rows" |> List.sumBy (fun r -> long r "output"))
            str attempts.Head "why"
        Assert.Equal("not collected yet", look ())
        let _, table = cli ws [ "show"; "s1" ]
        Assert.Equal(3, table.Split '\n' |> Array.filter (fun l -> l.Contains "(earlier run)") |> Array.length)
        Assert.Contains("unavailable: not collected yet", table)
        // and collected it says the same, but for the reason
        collect ws "s1" |> ignore
        Assert.NotEqual<string>("not collected yet", look ())
        // a further attempt of a known card is not collected yet either
        card (inChat chatA) ws "s1" "plan" "developer" [ { Mark = m5; Out = at 60.0; Done = Some(at 61.0) }; { Mark = "fffffffff7"; Out = at 62.0; Done = None } ]
        let plan = items (session (workspace (build [ ws ]) ws) "s1") "steps" |> List.find (fun x -> str x "key" = "plan")
        Assert.Equal<int64 list>([ 1L; 2L ], items plan "usage" |> List.map (fun a -> long a "attempt"))
        Assert.Equal("not collected yet", str (List.item 1 (items plan "usage")) "why"))

[<Fact>]
let ``a page that stays open gets the usage that was collected meanwhile`` () =
    withHost (fun h ws ->
        busy h ws
        let reader = HubData.Reader probes
        let usage () = sub (session (workspace (reader.Build(input [ ws ])) ws) "s1") "usage"
        Assert.Equal("not_collected", str (usage ()) "state")
        collect ws "s1" |> ignore
        Assert.Equal(("collected", 1823L), (str (usage ()) "state", long (sub (usage ()) "total") "output")))

[<Fact>]
let ``a damaged usage.json counts as no data and says so`` () =
    withHost (fun h ws ->
        busy h ws
        collect ws "s1" |> ignore
        for bad in [ "{"; "[]"; """{"version":2}"""; "" ] do
            File.WriteAllText(Usage.usagePath (Runs.sessionDir ws "s1"), bad)
            let u = sub (session (workspace (build [ ws ]) ws) "s1") "usage"
            Assert.Equal(("damaged", 2L), (str u "state", long u "cards_without_data"))
            Assert.Contains(strings u "problems", fun p -> p.Contains "usage.json is damaged"))

[<Fact>]
let ``usage show names cards, agents, models, the orchestration and the total, and says what each number is`` () =
    withHost (fun h ws ->
        busy h ws
        let code, before = cli ws [ "show"; "s1" ]
        Assert.Equal(0, code)
        Assert.Contains("not collected (run: reins usage collect s1)", before)
        collect ws "s1" |> ignore
        let _, table = cli ws [ "show"; "s1" ]
        let row (start: string) = table.Split '\n' |> Array.find (fun l -> l.StartsWith(start, StringComparison.Ordinal))
        for part in [ "developer"; opus; "$0.00 estimated"; "measured" ] do Assert.Contains(part, row "plan")
        Assert.Contains("1,792", row "orchestration")
        Assert.Contains("1,823", row "total")
        Assert.Contains("later attempts, part of the total: 4 tokens", table)
        Assert.Contains("estimate at API list price, not a bill", table)
        let _, asJson = cli ws [ "show"; "s1"; "--json" ]
        let only = items (JsonNode.Parse(asJson).AsObject()) "sessions" |> List.exactlyOne
        Assert.Equal(1823L, long (sub (sub only "usage") "total") "output")
        Assert.Equal<(string list * int) list>(
            [ [ "show"; "nope" ], 2; [ "show"; "--what" ], 2; [ "collect"; "--json" ], 2; [], 2; [ "sum" ], 2; [ "show" ], 0; [ "collect" ], 0 ],
            [ [ "show"; "nope" ]; [ "show"; "--what" ]; [ "collect"; "--json" ]; []; [ "sum" ]; [ "show" ]; [ "collect" ] ] |> List.map (fun a -> a, fst (cli ws a))))

[<Fact>]
let ``verify names a limit that is written wrong, and the template has every limit at zero`` () =
    withHost (fun _ ws ->
        let found (usage: string) =
            setManifest ws ("""{"usage":USAGE}""".Replace("USAGE", usage))
            Verify.usageLimitFindings ws |> List.map (fun f -> f.Severity, f.Message)
        for quiet in [ "null"; "{}"; """{"limits":{}}"""; """{"limits":{"session_tokens":0}}""" ] do Assert.Empty(found quiet)
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], found """{"limits":{"session_usd":2.5}}""" |> List.map fst)
        for (wrong, part) in
            [ "[]", "usage must be an object"; """{"limits":5}""", "usage.limits must be an object"; """{"limits":{"session_usd":"5"}}""", "session_usd must be a number"
              """{"limits":{"session_tokens":-1}}""", "session_tokens must be 0"; """{"limits":{"tokens":5}}""", "usage.limits.tokens is not known" ] do
            let severity, text = Assert.Single(found wrong)
            Assert.Equal(Verify.Warn, severity)
            Assert.Contains(part, text)
        let template = JsonNode.Parse(File.ReadAllText(Path.Combine(checkout (), "pipeline.manifest.template.json"))).AsObject()
        Assert.Equal<string list>(UsageLimits.limitKeys, (sub (sub template "usage") "limits") |> Seq.map (fun (KeyValue(k, _)) -> k) |> Seq.toList)
        Assert.Equal((UsageLimits.noLimits, []), UsageLimits.limitsOf (Some template)))

[<Fact>]
let ``a limit warns, also in the attention list, says what is missing, and stops nothing`` () =
    withHost (fun h ws ->
        busy h ws
        step ws "s1" "old" (at 1.0) None
        let limits (text: string) = setManifest ws ("""{"host":"claude","hosts":["claude"],"usage":{"limits":LIMITS}}""".Replace("LIMITS", text))
        let attention () = items (build [ ws ]) "attention" |> List.filter (fun a -> str a "kind" = "usage_limit")
        collect ws "s1" |> ignore
        for quiet in [ "{}"; """{"session_tokens":1823,"session_usd":0}"""; """{"session_tokens":"many","session_credits":1}""" ] do
            limits quiet
            Assert.Empty(Usage.limitWarnings ws "s1")
            Assert.Empty(attention ())
        limits """{"session_tokens":1822,"session_usd":0.01}"""
        match Usage.limitWarnings ws "s1" with
        | [ tokens; usd ] ->
            Assert.StartsWith("WARN usage of session s1: 1,823 tokens, over usage.limits.session_tokens 1,822 (1 of 3 card(s) have no complete data, so it is more)", tokens)
            Assert.Contains("over usage.limits.session_usd $0.01", usd)
        | other -> failwith $"{other}"
        let item = attention () |> List.exactlyOne
        Assert.Equal(("s1", "."), (str item "session", str item "repo"))
        Assert.Contains("over usage.limits.session_tokens", str item "detail")
        // a finished session asks for nothing
        write (Path.Combine(ws, "_code_agent", "s1", "state.json")) """{"status":"closed","workflow":{"id":"wf","run_id":"r1","status":"completed"}}"""
        Assert.Empty(attention ()))

[<Fact>]
let ``the hub document of a hundred sessions with usage stays small enough`` () =
    withHost (fun h ws ->
        let names = [ for n in 1..100 -> $"2026-{n:D3}" ]
        for name in names do
            sessionAt ws name (at 0.0)
            for k in 1..12 do card (inChat chatA) ws name $"step-{k:D2}" "developer" [ { Mark = m1; Out = at 1.0; Done = Some(at 2.0) } ]
        // the size is asked here, not the speed: on a busy machine a hundred sessions may take longer than the page waits
        let patient = { probes with WorkspaceBudgetMs = 120_000 }
        let size () =
            let text = (buildWith patient [ ws ]).ToJsonString()
            Assert.DoesNotContain("did not answer in time", text)
            text.Length
        let before = size ()
        // one session as it is collected, with two models per card; the others get the same file
        let marks = [ for k in 1..12 -> "aaaaaaaa" + "bcdefghjkmnp".Substring(k - 1, 1) + "2" ]
        for (k, mark) in List.indexed marks do
            card (inChat chatA) ws names.Head $"step-{k + 1:D2}" "developer" [ { Mark = mark; Out = at 1.0; Done = Some(at 2.0) } ]
            let big = 12_345_678
            agentLog h chatA $"a{k}" "developer" None
                [ userText (at 1.1) (prompt mark); answerWith $"msg_{k}a" (at 3.0) opus (numbers (big, big, big, big, big)); answerWith $"msg_{k}b" (at 3.0) "claude-haiku-4-5" (numbers (big, big, big, big, big)) ]
        lines (h.Chat chatA) [ answer "msg_m" (at 1.5) 1 ]
        let d = collect ws names.Head
        Assert.Equal(24, d.Runs |> List.sumBy (fun r -> r.Attempts.Head.Amounts.Length))
        for name in names.Tail do File.Copy(Usage.usagePath (Runs.sessionDir ws names.Head), Usage.usagePath (Runs.sessionDir ws name))
        let after = size ()
        // measured: 0.94 MB without and 2.37 MB with the usage of 1,200 cards; an agent repeats the amounts of its attempt
        Assert.True(after - before < 1_900_000, $"{before} characters without usage, {after} with it"))
