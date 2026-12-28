module Agentic.Tool.Tests.QueueTests

// Spec 022 step 1 (FR-006, FR-007, FR-015): `reins queue`, one list with the hub, the mark "later", and the review of a session
// in the hub document. Real temporary workspaces; the per-user state is redirected.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.HubDataTests

let queue (now: DateTime) (paths: string list) (args: string list) : int * string * string =
    let out, err = new StringWriter(), new StringWriter()
    let code = Queue.runWith (fun () -> buildWith (Queue.probes probes) paths) out err now args
    code, out.ToString(), err.ToString()

let private asJson (paths: string list) : JsonObject =
    match queue DateTime.UtcNow paths [ "--json" ] with
    | 0, out, _ -> JsonNode.Parse(out).AsObject()
    | code, _, err -> failwith $"{code}: {err}"

let private gateWs (root: string) (name: string) (since: string) : string =
    let ws = Path.Combine(root, name)
    setManifest ws $"{{\"project\":{{\"name\":\"{name}\"}}}}"
    paused ws "s1"
    writeLock ws (lock ws "s1" [ "review-spec", since ])
    ws

/// An open review gate whose workflow the run has a copy of, with the answers of `states` for the files of round 1.
let reviewWs (root: string) : string =
    let ws = Path.Combine(root, "shop")
    makeRepo ws
    setManifest ws """{"project":{"name":"Shop"}}"""
    paused ws "s1"
    write (Path.Combine(ws, ".specify", "workflows", "runs", "r1", "workflow.yml"))
        "schema_version: \"1.0\"\nworkflow:\n  id: pipeline-micro\nsteps:\n  - id: impl\n    type: agent\n    agent_role: implement\n    depends_on: []\n  - id: review-impl\n    type: gate\n    message: \"Final review.\"\n    options: [approve, reject]\n    verdict_input: v\n    verdict_file: review\n    on_reject: abort\n"
    writeLock ws (lock ws "s1" [ "review-impl", "2026-11-01T09:30:00Z" ])
    git ws [ "checkout"; "-q"; "-b"; "work" ]
    write (Path.Combine(ws, "src", "a.txt")) "one\ntwo\n"
    write (Path.Combine(ws, "src", "b.txt")) "b\n"
    git ws [ "add"; "src" ]
    git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "second" ]
    ws

let private review (ws: string) (args: string list) =
    let out, err = new StringWriter(), new StringWriter()
    let code = ReviewCli.runWith out err DateTime.UtcNow ws args
    if code <> 0 then failwith $"review {args.Head}: {code} {out}{err}"

let private answer (ws: string) (text: string) =
    let file = Path.Combine(Path.GetDirectoryName ws, "answer.txt")
    File.WriteAllText(file, text)
    review ws [ "answer"; "s1"; "--round"; string (List.max (ReviewStore.rounds ws "s1")); "--file"; file ]

[<Fact>]
let ``the queue is the attention list of the hub, oldest first, and a workspace that cannot be read does not break it`` () =
    withRoot (fun root ->
        let later, first = gateWs root "beta" "2026-11-02T09:00:00Z", gateWs root "alpha" "2026-11-01T09:00:00Z"
        let broken = Path.Combine(root, "broken")
        setManifest broken "{ not json"
        let paths = [ later; broken; Path.Combine(root, "gone"); first ]
        let o = asJson paths
        let found = items o "items"
        Assert.Equal<string list>([ "alpha"; "beta" ], found |> List.map (fun i -> str i "workspace_name"))
        Assert.Equal<string list>(items (build paths) "attention" |> List.map (fun i -> str i "id"), found |> List.map (fun i -> str i "id"))
        Assert.Equal(2, (items o "not_read").Length)
        let code, out, _ = queue DateTime.UtcNow paths []
        Assert.Equal(0, code)
        for (part: string) in
            [ "2 items wait for you"; "answer gate review-spec"; "in the chat of the session: approve | reject"; "the session (pipeline-micro)"; first; "not read: "; "broken" ] do
            Assert.Contains(part, out)
        Assert.True(out.IndexOf "alpha" < out.IndexOf "beta"))

[<Fact>]
let ``an item keeps its id between calls, and a gate of a later run has another one`` () =
    withRoot (fun root ->
        let ws = gateWs root "alpha" "2026-11-01T09:00:00Z"
        let id () = str (List.exactlyOne (items (asJson [ ws ]) "items")) "id"
        let first = id ()
        Assert.Matches("^[0-9a-f]{8}$", first)
        writeLock ws (lock ws "s1" [ "review-spec", "2026-11-05T09:00:00Z" ]) // handed out again
        Assert.Equal(first, id ())
        writeLock ws (lock ws "s1" [ "review-impl", "2026-11-05T09:00:00Z" ])
        Assert.NotEqual<string>(first, id ()))

[<Fact>]
let ``a mark is shown until its time, hides nothing, and is refused for a wrong time or item`` () =
    withRoot (fun root ->
        let ws = gateWs root "alpha" "2026-11-01T09:00:00Z"
        let before = tree ws
        let now = DateTime.UtcNow
        let item () = List.exactlyOne (items (build [ ws ]) "attention")
        let id = str (item ()) "id"
        Assert.Null((item ())["later"])
        let code, out, err = queue now [ ws ] [ "later"; id; "--until"; "2d"; "--note"; "after the\nrelease" ]
        Assert.True((code = 0), err)
        Assert.Contains("stays in the list", out)
        let mark = sub (item ()) "later"
        Assert.Equal("after the release", str mark "note")
        Assert.Equal(Runs.utcStamp (now.AddDays 2.0), str mark "until")
        let _, shown, _ = queue now [ ws ] []
        Assert.Contains("1 item waits for you", shown)
        Assert.Contains(": after the release", shown)
        for args, part in
            [ [ "later"; "00000000" ], "no item"
              [ "later"; id; "--until"; "2020-01-01" ], "not in the future"
              [ "later"; id; "--until"; "soon" ], "is no time"
              [ "later"; id; "--note"; String('x', 201) ], "200 are the limit"
              [ "later" ], "needs an item"
              [ "sooner" ], "unknown argument" ] do
            let code, _, err = queue now [ ws ] args
            Assert.NotEqual(0, code)
            Assert.Contains(part, err)
        // the last mark counts, and one whose time has come is gone
        Assert.Equal(Ok(), HubData.putOff id { Until = Some(now.AddMinutes -1.0); Note = "old"; At = now.AddDays -1.0 } now)
        Assert.Null((item ())["later"])
        // written long ago without a time: it ends by itself
        let old = "{\"" + id + "\":{\"until\":null,\"note\":\"x\",\"at\":\"" + Runs.utcStamp (now.AddDays -200.0) + "\"}}"
        File.WriteAllText(HubData.laterPath (), old)
        Assert.Null((item ())["later"])
        File.WriteAllText(HubData.laterPath (), "{ not json")
        Assert.Null((item ())["later"])
        Assert.Equal<(string * string) list>(before, tree ws))

[<Fact>]
let ``a time is a span or a date of this computer`` () =
    let now = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
    Assert.Equal(Ok(now.AddMinutes 30.0), Queue.parseUntil now "30m")
    Assert.Equal(Ok(now.AddHours 4.0), Queue.parseUntil now "4h")
    Assert.Equal(Ok(DateTime(2026, 12, 31, 9, 0, 0, DateTimeKind.Local).ToUniversalTime()), Queue.parseUntil now "2026-12-31 09:00")
    Assert.Equal(Ok(DateTime(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc)), Queue.parseUntil now "2026-12-31T09:00Z")
    for bad in [ ""; "0m"; "-4h"; "4"; "31.12.2026"; "99999d9" ] do Assert.True(Result.isError (Queue.parseUntil now bad), bad)

[<Fact>]
let ``a review by file: what is asked, the parts and comments in the session, and the answer that is recorded`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        let item () = List.exactlyOne (items (asJson [ ws ]) "items")
        let review1 () = sub (session (workspace (build [ ws ]) ws) "s1") "review"
        Assert.Equal("Final review.", str (item ()) "asked")
        Assert.Null((session (workspace (build [ ws ]) ws) "s1")["review"])
        review ws [ "open"; "s1"; "--base"; "main" ]
        let asked = item ()
        Assert.Equal("review round 1", str asked "asked")
        Assert.Contains("one message that starts with the line review", str asked "how")
        // the question is as old as the package, not as the gate
        Assert.True(DateTime.Parse(str asked "since").ToUniversalTime() > DateTime.UtcNow.AddMinutes -10.0)
        Assert.Null((review1 ())["parts"]) // nobody looked yet
        review ws [ "parts"; "s1" ]
        Assert.Equal("review round 1 (2 files)", str (item ()) "asked")
        Assert.Equal<string list>([ "open"; "open" ], items (review1 ()) "parts" |> List.map (fun p -> str p "state"))
        let question = str (item ()) "id"
        Assert.Equal(str asked "id", question) // the number of files is no other question
        answer ws "review\nchange src/a.txt:2 say three\nrest ok"
        let answered = item ()
        Assert.NotEqual<string>(question, str answered "id")
        Assert.Equal("changes_requested", str answered "answer_recorded")
        Assert.Contains("reins step next s1", str answered "how")
        let r = review1 ()
        Assert.Equal<string list>([ "1"; "changes_requested"; "terminal"; "false"; "false" ], [ for k in [ "round"; "verdict"; "verdict_from"; "answer_waiting"; "limit_reached" ] -> str r k ])
        Assert.Equal<string list>([ "changes"; "approved" ], items r "parts" |> List.map (fun p -> str p "state"))
        let c = List.exactlyOne (items r "comments")
        Assert.Equal<string list>([ "C1"; "change"; "src/a.txt"; "2"; "say three" ], [ for k in [ "id"; "kind"; "path"; "lines"; "text" ] -> str c k ])
        Assert.Null(c["reply"])
        let _, out, _ = queue DateTime.UtcNow [ ws ] []
        Assert.Contains("Nothing waits for you, 1 answered and not picked up yet", out)
        // a new round is a new question
        let old = str answered "id"
        review ws [ "open"; "s1"; "--base"; "main" ]
        Assert.NotEqual<string>(old, str (item ()) "id")
        Assert.Null((item ())["answer_recorded"])
        // the third round with changes is the last: the human is asked again
        answer ws "review\nchange 1 again\nrest ok"
        review ws [ "open"; "s1"; "--base"; "main" ]
        answer ws "review\nchange 1 and again\nrest ok"
        Assert.Null((item ())["answer_recorded"])
        Assert.Contains("reins review more s1", str (item ()) "how")
        review ws [ "more"; "s1" ]
        Assert.Equal("changes_requested", str (item ()) "answer_recorded"))

[<Fact>]
let ``the queue names a session with a file that cannot be read, and does not say that all is well`` () =
    for broken in [ (fun ws -> Path.Combine(ws, "_code_agent", "s1", "state.json")); (fun ws -> (RunGuard.lockPath ws "s1" "r1").Value) ] do
        withRoot (fun root ->
            let ws = gateWs root "alpha" "2026-11-01T09:00:00Z"
            File.WriteAllText(broken ws, "{")
            let problem = List.exactlyOne (strings (asJson [ ws ]) "problems")
            Assert.StartsWith("alpha / s1: ", problem)
            Assert.Contains(Path.GetFileName(broken ws), problem)
            let _, out, _ = queue DateTime.UtcNow [ ws ] []
            Assert.StartsWith("Nothing waits for you, and something could not be read", out)
            Assert.Contains("problem: " + problem, out)
            // a temporary workspace is left out here as its items are
            let o = Queue.asJson (buildWith { Queue.probes probes with TemporaryRoots = [ PathSafety.realPath root ] } [ ws ])
            Assert.Empty(strings o "problems"))

[<Fact>]
let ``files that are unread wait in the queue as a question to the human`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        let item () = List.exactlyOne (items (asJson [ ws ]) "items")
        review ws [ "open"; "s1"; "--base"; "main" ]
        review ws [ "parts"; "s1" ]
        let first = str (item ()) "id"
        let opened = DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc)
        File.SetLastWriteTimeUtc(ReviewStore.packagePath ws "s1" 1, opened)
        answer ws "review\nok 1\nrest unread"
        let i = item ()
        // it waits since the round was opened: the queue is oldest first, and an answer that leaves files open makes it no younger
        Assert.Equal("2026-12-20T08:00:00Z", str i "since")
        Assert.Equal("review round 1: 1 file unread", str i "asked")
        Assert.Contains("one message that starts with the line review", str i "how")
        Assert.Null i["answer_recorded"]
        // an answer was given, so it is a new question: "later" of the old one is over
        Assert.NotEqual<string>(first, str i "id")
        let r = sub (session (workspace (build [ ws ]) ws) "s1") "review"
        Assert.Equal<string list>([ "unread"; "1"; "false"; "false" ], [ for k in [ "verdict"; "unread"; "answer_waiting"; "limit_reached" ] -> str r k ])
        Assert.Equal<string list>([ "approved"; "unread" ], items r "parts" |> List.map (fun p -> str p "state"))
        let _, out, _ = queue DateTime.UtcNow [ ws ] []
        Assert.Contains("1 item waits for you", out)
        answer ws "review\nrest ok"
        Assert.Contains("approve | reject", str (item ()) "how"))

[<Fact>]
let ``an answer whose verdict file is lost waits in the queue as a new question with the way out`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        let item () = List.exactlyOne (items (asJson [ ws ]) "items")
        review ws [ "open"; "s1"; "--base"; "main" ]
        let first = str (item ()) "id"
        answer ws "review\nrest ok"
        let approved = str (item ()) "id"
        File.SetLastWriteTimeUtc(ReviewStore.packagePath ws "s1" 1, DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc))
        File.Delete(ReviewStore.verdictPath ws "s1" 1)
        let i = item ()
        Assert.Equal("2026-12-20T08:00:00Z", str i "since")
        Assert.Equal("answer review round 1 again: the answer to it does not count", str i "asked")
        Assert.Contains("reins review parts s1", str i "how")
        for earlier in [ first; approved ] do Assert.NotEqual<string>(earlier, str i "id")
        let dir = Runs.runDir (Runs.sessionDir ws "s1") (ReviewStore.fixKey 1 "")
        PathSafety.SafeDir.CreateDirectory dir |> ignore
        PathSafety.SafeFile.WriteAllText(Path.Combine(dir, "run.json"), """{"run_id":"x","key":"review-fix-1","role":"implement","state":"closed"}""")
        Assert.Contains("reins review open s1", str (item ()) "how"))

[<Fact>]
let ``a review gate without a round of this run says that the review is opened first`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        let how () = str (List.exactlyOne (items (asJson [ ws ]) "items")) "how"
        let first = "in the chat of the session: let the agent run reins review open s1, then answer the review; approve is refused before that"
        Assert.Equal(first, how ())
        Assert.Equal<string list>([ first ], items (build [ ws ]) "attention" |> List.map (fun i -> str i "how"))
        let _, out, _ = queue DateTime.UtcNow [ ws ] []
        Assert.Contains(first, out)
        review ws [ "open"; "s1"; "--base"; "main" ]
        Assert.NotEqual<string>(first, how ())
        review ws [ "verdict"; "s1"; "approved" ]
        Assert.Contains("approve | reject", how ())
        // the verdict of an earlier run of the session does not pass this gate
        RepoChecksTests.answeredIn "r0" ws
        Assert.Equal(first, how ()))

[<Fact>]
let ``a failed step is asked with its command, and a fix of an older round is not asked at all`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        step ws "s1" "implement" t0 None
        step ws "s1" (ReviewParts.fixKey 1 "") t0 None
        for key in [ "implement"; ReviewParts.fixKey 1 "" ] do failStep ws "s1" key "no"
        review ws [ "open"; "s1"; "--base"; "main" ]
        let failed () = items (asJson [ ws ]) "items" |> List.filter (fun i -> str i "kind" = "failed")
        Assert.Equal(2, (failed ()).Length)
        Assert.Contains("reins step next s1 --retry implement", failed () |> List.map (fun i -> str i "how") |> String.concat "\n")
        write (ReviewStore.roundPath ws "s1" 2) (File.ReadAllText(ReviewStore.roundPath ws "s1" 1))
        Assert.Equal<string list>([ "implement" ], failed () |> List.map (fun i -> str i "key"))
        failStep ws "s1" "implement" "no"
        let run = Runs.runPath (Runs.sessionDir ws "s1") "implement"
        File.WriteAllText(run, (File.ReadAllText run).Replace("\"failed\"", "\"closed\""))
        Assert.Empty(failed ())
        Assert.Equal("waiting_on_gate", str (session (workspace (build [ ws ]) ws) "s1") "status"))

[<Fact>]
let ``while a fix is being made the review gate does not wait for the human`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        step ws "s1" (ReviewParts.fixKey 1 "") DateTime.UtcNow None
        Assert.Equal("in_progress", str (session (workspace (build [ ws ]) ws) "s1") "status")
        Assert.Empty(items (asJson [ ws ]) "items"))
