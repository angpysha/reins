module Agentic.Tool.Tests.ChatTranscriptsTests

open System
open System.IO
open System.Security.Cryptography
open Xunit
open Agentic.Tool
open Agentic.Tool.ChatTranscripts

// All fixtures are invented: paths under a temp folder, ids and texts made up for the tests.

let private tmp () =
    let d = Path.Combine(Path.GetTempPath(), "chat-fixture-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    d

let private write (path: string) (content: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, content)

let private snapshot (root: string) =
    Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
    |> Seq.sort
    |> Seq.map (fun f -> f, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f)))
    |> Seq.toList

let private rec_ (kind: string) (cwd: string) (text: string) (extra: string) =
    $"{{\"type\":\"{kind}\",\"cwd\":\"{cwd}\",\"sessionId\":\"s-1\",\"timestamp\":\"2026-01-02T03:04:05Z\"{extra},\"message\":{{\"role\":\"{kind}\",\"content\":\"{text}\"}}}}"

let private blocks (cwd: string) =
    $"{{\"type\":\"assistant\",\"cwd\":\"{cwd}\",\"sessionId\":\"s-1\",\"message\":{{\"role\":\"assistant\",\"content\":[{{\"type\":\"thinking\",\"thinking\":\"x\"}},{{\"type\":\"text\",\"text\":\"block reply\"}}]}}}}"

let private proj = "/work/alpha"
let private j (p: string) = p.Replace("\\", "/")

let private claudeFixture (root: string) =
    let p = Path.Combine(root, "claude")
    write (Path.Combine(p, "-work-alpha", "a.jsonl"))
        (String.concat "\n"
            [ rec_ "user" "/work/alpha" "hello alpha" ""
              blocks "/work/alpha"
              "{\"type\":\"queue-operation\",\"operation\":\"enqueue\"}"
              "{\"type\":\"attachment\"}"
              "not json at all"
              rec_ "user" "/work/alpha" "side chat" ",\"isSidechain\":true" ])
    // worktree inside the project root
    write (Path.Combine(p, "-work-alpha-wt", "b.jsonl")) (rec_ "user" "/work/alpha/.claude/worktrees/x" "from worktree" "")
    // other project, and a lookalike prefix that is not inside the root
    write (Path.Combine(p, "-work-beta", "c.jsonl")) (rec_ "user" "/work/beta" "other" "")
    write (Path.Combine(p, "-work-alphabet", "d.jsonl")) (rec_ "user" "/work/alphabet" "lookalike" "")
    // relocated: first records are in the old cwd, a relocated record names the project
    write (Path.Combine(p, "-old", "e.jsonl"))
        (String.concat "\n"
            [ rec_ "user" "/old/place" "moved chat" ""
              "{\"type\":\"relocated\",\"relocatedCwd\":\"/work/alpha\"}" ])
    p

[<Fact>]
let ``claude adapter matches project, worktree and relocation, not other projects`` () =
    let root = tmp ()
    let p = claudeFixture root
    let r = (claudeAdapter p).Find proj
    let ids = r.Transcripts |> List.map (fun t -> t.Source) |> List.sort
    Assert.Equal<string list>([ "a.jsonl"; "b.jsonl"; "e.jsonl" ], ids)
    Assert.Equal(2, r.OtherProjects)

[<Fact>]
let ``claude adapter normalizes turns, skips sidechain and unknown records and counts them`` () =
    let root = tmp ()
    let p = claudeFixture root
    let a = (claudeAdapter p).Find proj |> fun r -> r.Transcripts |> List.find (fun t -> t.Source = "a.jsonl")
    Assert.Equal(1, a.Turns |> List.filter (fun t -> t.Role = Human) |> List.length)
    Assert.Equal(1, a.Turns |> List.filter (fun t -> t.Role = Agent) |> List.length)
    Assert.Equal("block reply", (a.Turns |> List.find (fun t -> t.Role = Agent)).Text)
    Assert.DoesNotContain(a.Turns, fun t -> t.Text = "side chat")
    Assert.Equal(4, a.Skipped) // queue-operation, attachment, bad json, sidechain
    Assert.Equal("s-1", a.Turns.Head.SessionId)
    Assert.Equal("claude", a.Turns.Head.Host)
    Assert.True(a.Turns.Head.Time.IsSome)
    Assert.False(a.FormatMismatch)

[<Fact>]
let ``claude transcript with nothing understood is a format mismatch`` () =
    let root = tmp ()
    let p = Path.Combine(root, "claude")
    write (Path.Combine(p, "-x", "z.jsonl")) "{\"foo\":1}\n{\"bar\":2}"
    let r = (claudeAdapter p).Find proj
    Assert.Single r.Transcripts |> ignore
    Assert.True(r.Transcripts.Head.FormatMismatch)
    Assert.Equal(2, r.Transcripts.Head.Skipped)

let private cliFixture (root: string) =
    let p = Path.Combine(root, "cli")
    let ev (t: string) (data: string) = $"{{\"type\":\"{t}\",\"data\":{data},\"id\":\"1\",\"parentId\":null,\"timestamp\":\"2026-02-03T04:05:06Z\"}}"
    write (Path.Combine(p, "sess-a", "workspace.yaml")) "id: sess-a\ncwd: /work/alpha/sub\ngit_root: /work/alpha\nbranch: main\n"
    write (Path.Combine(p, "sess-a", "events.jsonl"))
        (String.concat "\n"
            [ ev "session.start" "{\"sessionId\":\"sess-a\"}"
              ev "user.message" "{\"content\":\"cli question\"}"
              ev "assistant.message" "{\"content\":\"cli answer\",\"toolRequests\":[]}"
              ev "assistant.message" "{\"content\":\"\",\"toolRequests\":[{}]}"
              ev "tool.execution_start" "{}"
              ev "brand.new.event" "{}" ])
    write (Path.Combine(p, "sess-b", "workspace.yaml")) "id: sess-b\ncwd: /work/beta\ngit_root: /work/beta\n"
    write (Path.Combine(p, "sess-b", "events.jsonl")) (ev "user.message" "{\"content\":\"nope\"}")
    write (Path.Combine(p, "sess-c", "workspace.yaml")) "cwd: /work/alpha\n"
    write (Path.Combine(p, "sess-c", "events.jsonl")) "{\"weird\":true}"
    p

[<Fact>]
let ``copilot cli adapter matches by cwd or git root, reads turns, counts unknown events`` () =
    let root = tmp ()
    let cli = cliFixture root
    let r = (copilotAdapter cli (Path.Combine(root, "no-vscode"))).Find proj
    Assert.Equal(1, r.OtherProjects)
    let a = r.Transcripts |> List.find (fun t -> t.SessionId = "sess-a")
    Assert.Equal<string list>([ "cli question"; "cli answer" ], a.Turns |> List.map (fun t -> t.Text))
    Assert.Equal(1, a.Skipped)
    let c = r.Transcripts |> List.find (fun t -> t.Source = "events.jsonl" && t.FormatMismatch)
    Assert.True c.FormatMismatch

let private vscodeFixture (root: string) =
    let u = Path.Combine(root, "vscode")
    let ws (id: string) (folder: string) = write (Path.Combine(u, "workspaceStorage", id, "workspace.json")) $"{{\"folder\":\"file://{folder}\"}}"
    ws "w1" "/work/alpha"
    ws "w2" "/work/beta"
    write (Path.Combine(u, "workspaceStorage", "w1", "chatSessions", "one.json"))
        "{\"version\":3,\"sessionId\":\"one\",\"requests\":[{\"message\":{\"text\":\"vs question\",\"parts\":[]},\"response\":[{\"value\":\"vs \"},{\"kind\":\"toolInvocationSerialized\"},{\"value\":\"answer\"}],\"timestamp\":1757265269650},{\"response\":[]}]}"
    write (Path.Combine(u, "workspaceStorage", "w1", "chatSessions", "two.jsonl"))
        (String.concat "\n"
            [ "{\"kind\":0,\"v\":{\"version\":3,\"requests\":[]}}"
              "{\"kind\":2,\"k\":[\"requests\"],\"v\":[{\"message\":{\"text\":\"incremental q\"},\"response\":[],\"timestamp\":1757265269650}]}"
              "{\"kind\":2,\"k\":[\"requests\",0,\"response\"],\"v\":[{\"value\":\"incremental a\"}]}"
              "{\"kind\":1,\"k\":[\"inputState\",\"inputText\"],\"v\":\"\"}" ])
    write (Path.Combine(u, "workspaceStorage", "w1", "chatSessions", "bad.json")) "{\"something\":\"else\"}"
    write (Path.Combine(u, "workspaceStorage", "w2", "chatSessions", "other.json")) "{\"requests\":[]}"
    u

[<Fact>]
let ``copilot vscode adapter reads json and jsonl sessions of the matching workspace only`` () =
    let root = tmp ()
    let u = vscodeFixture root
    let r = (copilotAdapter (Path.Combine(root, "no-cli")) u).Find proj
    Assert.Equal(1, r.OtherProjects)
    let one = r.Transcripts |> List.find (fun t -> t.SessionId = "one")
    Assert.Equal<string list>([ "vs question"; "vs answer" ], one.Turns |> List.map (fun t -> t.Text))
    Assert.Equal(1, one.Skipped) // the request without a message
    let two = r.Transcripts |> List.find (fun t -> t.SessionId = "two")
    Assert.Equal<string list>([ "incremental q"; "incremental a" ], two.Turns |> List.map (fun t -> t.Text))
    let bad = r.Transcripts |> List.find (fun t -> t.SessionId = "bad")
    Assert.True bad.FormatMismatch

let private runCmd adapters args =
    use o = new StringWriter()
    use e = new StringWriter()
    let code = runWith adapters proj o e args
    code, o.ToString(), e.ToString()

[<Fact>]
let ``dry-run prints counts per host and a total, and --host filters`` () =
    let root = tmp ()
    let adapters =
        [ claudeAdapter (claudeFixture root)
          copilotAdapter (cliFixture root) (vscodeFixture root) ]
    let code, out, _ = runCmd adapters [ "--dry-run" ]
    Assert.Equal(0, code)
    Assert.Contains("[claude] 3 transcript(s)", out)
    Assert.Contains("[copilot]", out)
    Assert.Contains("FORMAT MISMATCH", out)
    Assert.Contains("total:", out)
    Assert.DoesNotContain("hello alpha", out) // never prints chat text
    let code2, out2, _ = runCmd adapters [ "--dry-run"; "--host"; "claude" ]
    Assert.Equal(0, code2)
    Assert.DoesNotContain("[copilot]", out2)
    let _, out3, _ = runCmd adapters [ "--dry-run"; "--host"; "copilot" ]
    Assert.DoesNotContain("[claude]", out3)

[<Fact>]
let ``without --dry-run it fails and an unknown host is an error`` () =
    let adapters = [ claudeAdapter "/nonexistent" ]
    let code, _, err = runCmd adapters [ "--host"; "claude" ]
    Assert.Equal(1, code)
    Assert.Contains("not implemented yet: only --dry-run is available", err)
    let code2, _, err2 = runCmd adapters [ "--dry-run"; "--host"; "cursor" ]
    Assert.Equal(1, code2)
    Assert.Contains("unknown --host", err2)

[<Fact>]
let ``fixture files are byte-identical after a run`` () =
    let root = tmp ()
    let adapters =
        [ claudeAdapter (claudeFixture root)
          copilotAdapter (cliFixture root) (vscodeFixture root) ]
    let before = snapshot root
    runCmd adapters [ "--dry-run" ] |> ignore
    Assert.Equal<(string * string) list>(before, snapshot root)

[<Fact>]
let ``help memory is listed`` () =
    Assert.True((Help.tryFind "memory").IsSome)
