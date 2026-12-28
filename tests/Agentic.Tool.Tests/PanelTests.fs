module Agentic.Tool.Tests.PanelTests

// Spec 022 step 5a-2: `reins dashboard --open` and `reins panel --json`. No browser is opened here.

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json.Nodes
open System.Threading.Tasks
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.HubDataTests
open Agentic.Tool.Tests.QueueTests

// ---------------------------------------------------------------------------
// `reins dashboard --open`
// ---------------------------------------------------------------------------

let private freePort () : int =
    let l = new TcpListener(IPAddress.Loopback, 0)
    l.Start()
    let port = (l.LocalEndpoint :?> IPEndPoint).Port
    l.Stop()
    port

let private makeHome (root: string) : string =
    let home = Path.Combine(root, "home")
    write (Path.Combine(home, "webui", "index.html")) DashboardTests.page
    write (Path.Combine(home, "VERSION")) "9.9.9\n"
    home

/// Another program: it gives this answer to everybody.
let private stranger (address: IPAddress) (port: int) (answer: string) (f: unit -> unit) : unit =
    let l = new TcpListener(address, port)
    l.Start()
    let serve =
        Piped.onThread (fun () ->
            try
                while true do
                    use c = l.AcceptTcpClient()
                    let s = c.GetStream()
                    s.Read(Array.zeroCreate<byte> 8192, 0, 8192) |> ignore
                    s.Write(Encoding.UTF8.GetBytes answer)
            with _ -> ())
    try f () finally
        l.Stop()
        serve.Wait()

let private http (body: string) = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"

/// The command with a dashboard that runs in this process in place of one of its own.
type private Bench(root: string, hub: unit -> JsonObject) =
    let home = makeHome root
    let gate = obj ()
    let port = freePort ()
    let mutable servers: (Task * Threading.ManualResetEventSlim) list = []
    member val Shown = ConcurrentQueue<string>()
    member val Started = ConcurrentQueue<string list>()
    member val Browser = true with get, set
    /// What the one that is started ends with at once.
    member val Fails: string option = None with get, set
    member _.Port = port
    member _.Home = home
    member me.Start(args: string list) : OpenDashboard.Child =
        me.Started.Enqueue args
        let ended, stop = new Threading.ManualResetEventSlim(), new Threading.ManualResetEventSlim()
        if me.Fails.IsNone then
            let opts = Dashboard.parseArgs home args
            let work =
                Piped.onThread (fun () ->
                    Dashboard.runWith { Out = TextWriter.Null; Err = TextWriter.Null; Probes = probes; Asks = None; Wait = (fun _ announce _ -> announce (); stop.Wait()) } opts home |> ignore
                    ended.Set())
            Operators.lock gate (fun () -> servers <- (work :> Task, stop) :: servers)
        { Id = Environment.ProcessId; Began = Diagnostics.Process.GetCurrentProcess().StartTime
          Ended = (fun () -> if me.Fails.IsSome then me.Fails elif ended.IsSet then Some "ended" else None)
          Stop = stop.Set }
    member me.Run(args: string list) : int * string * string =
        let out, err = new StringWriter(), new StringWriter()
        let at: OpenDashboard.Surroundings =
            { Out = out; Err = err; Hub = hub; Show = (fun url -> me.Shown.Enqueue url; me.Browser); Start = me.Start; Wait = TimeSpan.FromMinutes 2.0 }
        let code = OpenDashboard.runWith at (Dashboard.parseArgs root ("--open" :: args @ [ "--port"; string port ])) home
        code, out.ToString(), err.ToString()
    member _.Stop() =
        for _, stop in servers do stop.Set()
        for work, _ in servers do work.Wait()
        servers <- []

let private bench (root: string) (hub: unit -> JsonObject) (f: Bench -> unit) : unit =
    let b = Bench(root, hub)
    try f b finally b.Stop()

let private noHub () : JsonObject = failwith "the document is not needed"

[<Fact>]
let ``a dashboard is known by what it says of itself on both addresses`` () =
    withRoot (fun root ->
        bench root noHub (fun b ->
            let port = b.Port
            let look () = OpenDashboard.look port
            let other (part: string) =
                match look () with
                | OpenDashboard.Other why -> Assert.Contains(part, why)
                | seen -> failwith $"{seen}"
            Assert.Equal(OpenDashboard.Nobody, look ())
            let page = $"HTTP/1.1 200 OK\r\nContent-Length: {DashboardTests.page.Length}\r\nConnection: close\r\n\r\n{DashboardTests.page}"
            // the page of ours, given out by another program; one of an older reins looks the same
            for answer in [ page; http "{}"; http "[]"; http """{"program":"reins dashboard"}"""; "nonsense" ] do
                stranger IPAddress.Loopback port answer (fun () -> other "does not say")
            // a browser may take either address
            if Socket.OSSupportsIPv6 then stranger IPAddress.IPv6Loopback port (http "{}") (fun () -> other "does not say")
            b.Start [ "--serve"; "--port"; string port ] |> ignore
            let rec wait (tries: int) = if look () = OpenDashboard.Nobody && tries > 0 then Threading.Thread.Sleep 100; wait (tries - 1)
            wait 600
            Assert.Equal(OpenDashboard.Ours "9.9.9", look ())
            // it shows other workspaces than this user of reins has
            Registry.withStateDirectory (Path.Combine(root, "another")) (fun () -> other "another list of workspaces")
            // the page and the document only, no way to end it
            Assert.Equal(405, (DashboardTests.send IPAddress.Loopback port "POST" "/api/about" [ "Host", $"localhost:{port}"; "Origin", $"http://localhost:{port}"; "Content-Type", "application/json" ] "").Code)))

[<Fact>]
let ``the dashboard is started once, also by two at once, and the page comes up in the browser`` () =
    withRoot (fun root ->
        bench root noHub (fun b ->
            let url = $"http://localhost:{b.Port}/"
            let both = [ for _ in 1..2 -> Piped.onThread (fun () -> b.Run []) ] |> List.map (fun t -> t.Result)
            for code, out, err in both do
                Assert.Equal((0, ""), (code, err))
                Assert.Contains(url, out)
                // how it is stopped, by the one that started it and by the other
                Assert.Contains((if OperatingSystem.IsWindows() then "taskkill /F /PID " else "kill ") + string Environment.ProcessId, out)
            Assert.Equal<string list>([ "--serve"; "--background"; "--port"; string b.Port ], (Assert.Single b.Started) |> List.truncate 4)
            Assert.Equal<string list>([ url; url ], List.ofSeq b.Shown)
            Assert.Single(both |> List.filter (fun (_, out, _) -> out.Contains "Started")) |> ignore
            // the page of a former version goes on when reins was updated
            write (Path.Combine(b.Home, "VERSION")) "10.0.0\n"
            let _, out, _ = b.Run []
            Assert.Contains("9.9.9", out)
            Assert.Contains("10.0.0", out)
            // no browser: the address is there to be opened by hand
            b.Browser <- false
            let code, _, err = b.Run []
            Assert.Equal(1, code)
            Assert.Contains(url, err)
            Assert.Single b.Started |> ignore))

[<Fact>]
let ``a dashboard that somebody else started is opened, and no process is named for it`` () =
    withRoot (fun root ->
        bench root noHub (fun b ->
            b.Start [ "--serve"; "--port"; string b.Port ] |> ignore
            let rec wait (tries: int) = if OpenDashboard.look b.Port = OpenDashboard.Nobody && tries > 0 then Threading.Thread.Sleep 100; wait (tries - 1)
            wait 600
            let code, out, err = b.Run []
            Assert.Equal((0, ""), (code, err))
            Assert.Contains("runs already", out)
            Assert.DoesNotContain("kill", out)
            Assert.Single b.Started |> ignore))

[<Fact>]
let ``nothing is opened where another program answers, or where the dashboard does not come up`` () =
    withRoot (fun root ->
        bench root noHub (fun b ->
            stranger IPAddress.Loopback b.Port (http "{}") (fun () ->
                let code, _, err = b.Run []
                Assert.Equal(1, code)
                Assert.Contains($"port {b.Port}", err)
                Assert.Contains("--port", err))
            Assert.Empty b.Started
            b.Fails <- Some "ERROR the dashboard page is not built"
            let code, _, err = b.Run []
            Assert.Equal(1, code)
            Assert.Contains("the dashboard page is not built", err)
            Assert.Empty b.Shown))

[<Fact>]
let ``an item of the queue is opened at its own page, and only one that is there`` () =
    withRoot (fun root ->
        let shop, plan = reviewWs root, Path.Combine(root, "plan ws")
        let out = new StringWriter()
        Assert.Equal(0, ReviewCli.runWith out out DateTime.UtcNow shop [ "open"; "s1"; "--base"; "main" ])
        setManifest plan "{}"
        paused plan "s2"
        writeLock plan (lock plan "s2" [ "review spec", "2026-11-01T09:00:00Z" ])
        let hub () = buildWith (Queue.probes probes) [ shop; plan ]
        let id (ws: string) = items (hub ()) "attention" |> List.find (fun i -> str i "workspace" = HubData.workspaceId ws) |> fun i -> str i "id"
        bench root hub (fun b ->
            let code, _, err = b.Run [ "00000000" ]
            Assert.Equal(1, code)
            Assert.Contains("no item", err)
            Assert.Empty b.Started
            Assert.Equal(0, (fun (code, _, _) -> code) (b.Run [ (id shop).ToUpperInvariant() ]))
            Assert.Equal(0, (fun (code, _, _) -> code) (b.Run [ id plan ]))
            let at (rest: string) = $"http://localhost:{b.Port}/#/w/{rest}"
            Assert.Equal<string list>([ at $"{HubData.workspaceId shop}/session/s1/review/1"; at $"{HubData.workspaceId plan}/session/s2/gate/review%%20spec" ], List.ofSeq b.Shown)
            for wrong in [ "http://evil.example/"; "../x"; "abc"; "1234567g"; "123456789" ] do
                Assert.Contains("no item of the queue", Assert.Throws<ArgumentException>(fun () -> Dashboard.parseArgs root [ "--open"; wrong ] |> ignore).Message)))

[<Fact>]
let ``what cannot be answered on a page is opened at its session, and a warning about the keys at the start`` () =
    let item (more: (string * string) list) =
        let o, hub = JsonObject(), JsonObject()
        for name, value in [ "id", "0a0a0a0a"; "kind", "gate"; "workspace", "w1"; "session", "s1"; "key", "final"; "how", "in the chat of the session: approve | reject"; "answer_recorded", "" ] @ more do o[name] <- JsonValue.Create value
        hub["workspaces"] <- JsonArray()
        hub["attention"] <- JsonArray(o)
        OpenDashboard.pageOf hub "0a0a0a0a"
    let session: Result<string, string> = Ok "#/w/w1/session/s1"
    Assert.Equal(Ok "#/w/w1/session/s1/gate/final", item [])
    for more in [ [ "kind", "failed" ]; [ "answer_recorded", "approve" ]; [ "how", "let the agent run reins review open s1, then" ]; [ "how", "in a terminal: reins review more s1; to end" ] ] do
        Assert.Equal(session, item more)
    Assert.Equal(Ok "#/", item [ "kind", "key_change"; "workspace", ""; "session", "" ])

// on Windows a started program takes no variables but those of its starter, so it cannot be given the state of this test
[<TestHelpers.NotOnWindowsFact("the started dashboard cannot be given a state folder of its own on Windows")>]
let ``the dashboard that is started goes on by itself, and ends with the command that was named`` () =
    withRoot (fun root ->
        let home, port = makeHome root, freePort ()
        // `makeHome` holds the page only, and the program asks for no more
        let host = match Environment.ProcessPath |> Option.ofObj with Some p when Path.GetFileNameWithoutExtension p = "dotnet" -> p | _ -> (Tools.resolveExecutable "dotnet").Value
        let start = OpenDashboard.start host [ Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll") ] home
        let started = ResizeArray<OpenDashboard.Child>()
        let run () =
            let out, err = new StringWriter(), new StringWriter()
            let at: OpenDashboard.Surroundings =
                { Out = out; Err = err; Hub = noHub; Show = (fun _ -> true); Start = (fun args -> let c = start args in started.Add c; c); Wait = TimeSpan.FromMinutes 5.0 }
            let code = OpenDashboard.runWith at (Dashboard.parseArgs root [ "--open"; "--port"; string port ]) home
            Assert.True((code = 0), err.ToString())
            out.ToString()
        try
            let first = run ()
            let child = Seq.exactlyOne started
            Assert.Contains($" {child.Id}", first)
            Assert.Contains($" {child.Id}", run ())
            Assert.Single started |> ignore
            if not (OperatingSystem.IsWindows()) then
                let sh (program: string) (args: string list) =
                    let psi = Diagnostics.ProcessStartInfo(program, RedirectStandardOutput = true)
                    for a in args do psi.ArgumentList.Add a
                    use p = Diagnostics.Process.Start psi
                    let out = p.StandardOutput.ReadToEnd()
                    p.WaitForExit()
                    out.Trim()
                // a group of its own: what ends the terminal or the program that asked does not end it
                Assert.Equal(string child.Id, sh "/bin/ps" [ "-o"; "pgid="; "-p"; string child.Id ])
                sh "/bin/kill" [ string child.Id ] |> ignore
                let rec wait (tries: int) = if (child.Ended()).IsNone && tries > 0 then Threading.Thread.Sleep 100; wait (tries - 1)
                wait 600
                Assert.True((child.Ended()).IsSome)
                Assert.Equal(OpenDashboard.Nobody, OpenDashboard.look port)
        finally
            for c in started do c.Stop())

// ---------------------------------------------------------------------------
// `reins panel --json`
// ---------------------------------------------------------------------------

let private panel (paths: string list) (root: string) (args: string list) : JsonObject =
    let out, err = new StringWriter(), new StringWriter()
    let code = Panel.runWith (fun () -> buildWith (Queue.probes probes) paths) (Some root) out err ("--json" :: args)
    Assert.Equal((0, ""), (code, err.ToString()))
    JsonNode.Parse(out.ToString()).AsObject()

let private runsIn (ws: string) (session: string) (chat: string) =
    Assert.Equal(Ok(), RunGuard.writeChatBinding ws session chat (DateTime.UtcNow.AddDays -3.0))

let private review (ws: string) (args: string list) =
    let out = new StringWriter()
    let code = ReviewCli.runWith out out DateTime.UtcNow ws args
    if code <> 0 then failwith $"{out}"

/// Everything that is kept, with its times.
let private kept (root: string) =
    [ for f in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories) -> f, File.GetLastWriteTimeUtc f ] |> List.sort, tree root

[<Fact>]
let ``the panel says what the session of the chat waits for, and writes nothing`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        write (Path.Combine(ws, "db", "drop.sql")) "DROP TABLE orders;\n"
        git ws [ "add"; "db" ]
        git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "third" ]
        review ws [ "open"; "s1"; "--base"; "main" ]
        runsIn ws "s1" "c1"
        let before = kept root
        let o = panel [ ws ] ws [ "--chat"; "C1" ]
        Assert.Equal<string list>([ "version"; "generated_at"; "read"; "row"; "workspace"; "session"; "waiting"; "items"; "more"; "warnings"; "problems" ], [ for KeyValue(name, _) in o -> name ])
        Assert.Equal(1, int o "version")
        Assert.Equal(DateTimeOffset.Parse(str o "generated_at", Globalization.CultureInfo.InvariantCulture).ToLocalTime().ToString("HH:mm", Globalization.CultureInfo.InvariantCulture), str o "read")
        Assert.Equal("Shop", str o "workspace")
        let s = sub o "session"
        Assert.Equal<string list>([ "name"; "state"; "steps"; "question"; "marks"; "usage" ], [ for KeyValue(name, _) in s -> name ])
        Assert.Equal<string * string>(("s1", "waiting on gate"), (str s "name", str s "state"))
        Assert.Equal<string list>([ "review-impl: waiting on gate" ], strings s "steps")
        let item = List.exactlyOne (items o "items")
        Assert.Equal<string list>([ "id"; "asked"; "workspace"; "session"; "since"; "later"; "here" ], [ for KeyValue(name, _) in item -> name ])
        Assert.Equal<string list>([ str item "id"; str item "asked" ], [ str (sub s "question") "id"; str (sub s "question") "asked" ])
        Assert.StartsWith("reins: s1 waits: review round 1", str o "row")
        // nobody listed the files: that is not the same as no mark
        Assert.Contains("not known", List.exactlyOne (strings s "marks"))
        // the question was shown to nobody by this
        Assert.Equal(before, kept root)
        review ws [ "parts"; "s1" ]
        let before = kept root
        let marks = strings (sub (panel [ ws ] ws [ "--chat"; "c1" ]) "session") "marks"
        Assert.Equal<string list>([ "1 of 3 files is marked"; "a destructive operation: db/drop.sql" ], marks)
        Assert.Equal(before, kept root))

[<Fact>]
let ``of the pace the panel says no more than the mark of the dashboard`` () =
    withRoot (fun root ->
        let ws = reviewWs root
        review ws [ "open"; "s1"; "--base"; "main" ]
        review ws [ "parts"; "s1" ]
        runsIn ws "s1" "c1"
        Pace.add
            { Id = "77777777"; At = "2026-12-01T03:33:00Z"; Workspace = Pace.workspaceOf ws; Main = Pace.workspaceOf ws; Commits = []; Session = "old"; Question = "review round 1"; Way = "chat"; Answer = "approved"
              Proven = true; Seconds = Some 4444.0; Lines = 5555; Opened = []; Before = 6666; Record = ""; Files = [ "src/a.txt", "x" ]; Hurried = "5555 lines, 4444 seconds"; ReadAt = ""; Asked = "" }
        let o = panel [ ws ] ws [ "--chat"; "c1" ]
        Assert.Contains("a file of it was approved in haste before", strings (sub o "session") "marks")
        for own in [ "4444"; "5555"; "6666"; "7777"; "03:33" ] do Assert.DoesNotContain(own, o.ToJsonString()))

[<Fact>]
let ``the row and the items put the session of the chat first, and leave a put-off question in the list only`` () =
    withRoot (fun root ->
        let ws (name: string) (day: int) =
            let ws = Path.Combine(root, name)
            setManifest ws $"{{\"project\":{{\"name\":\"{name}\"}}}}"
            paused ws "s1"
            writeLock ws (lock ws "s1" [ "review-spec", $"2026-11-0{day}T09:00:00Z" ])
            ws
        let all = [ for i in 1..7 -> ws $"w{i}" i ]
        let mine = List.last all
        runsIn mine "s1" "c7"
        let o = panel all mine [ "--chat"; "c7" ]
        Assert.Equal<string list>([ "w7"; "w1"; "w2"; "w3"; "w4" ], items o "items" |> List.map (fun i -> str i "workspace"))
        Assert.Equal<bool list>([ true; false; false; false; false ], items o "items" |> List.map (fun i -> i["here"].GetValue<bool>()))
        Assert.Equal((7, 2), (int o "waiting", int o "more"))
        Assert.Equal("reins: s1 waits: answer gate review-spec · 7 in the queue", str o "row")
        // another chat of the workspace, and none: the queue stays
        for args in [ [ "--chat"; "c8" ]; [] ] do
            let o = panel all mine args
            Assert.Null o["session"]
            Assert.Equal("w7", str o "workspace")
            Assert.Equal("w1", str (items o "items").Head "workspace")
            Assert.Equal("reins: w1 / s1 waits: answer gate review-spec · 7 in the queue", str o "row")
        // the human put them off: no row asks again
        let putOff (i: JsonObject) = Assert.Equal(Ok(), HubData.putOff (str i "id") { Until = None; Note = "tomorrow"; At = DateTime.UtcNow } DateTime.UtcNow)
        putOff (items o "items").Head
        let o = panel all mine [ "--chat"; "c7" ]
        Assert.StartsWith("reins: w1 / s1 waits", str o "row")
        Assert.Contains("tomorrow", str (items o "items").Head "later")
        let only = panel [ mine ] mine [ "--chat"; "c7" ]
        Assert.Null only["row"]
        Assert.Equal(1, int only "waiting")
        // a folder without reins has a queue as well
        let elsewhere = panel all (Path.Combine(root, "nowhere")) []
        Assert.Null elsewhere["workspace"]
        Assert.Equal(7, int elsewhere "waiting"))

[<Fact>]
let ``the chat of a card is in its session, with its own step`` () =
    withRoot (fun root ->
        let ws = Path.Combine(root, "shop")
        setManifest ws "{}"
        paused ws "s1"
        for key in [ "one"; "two" ] do step ws "s1" key t0 None
        let chat = "0b7c0d1e-1111-4222-8333-444455556666"
        match StepSessions.bind ws { Session = "s1"; Key = "two"; Mark = Attempts.newMark (); Host = Attempts.claude; Chat = chat; Folder = ws; At = DateTime.UtcNow; Refused = false } with
        | Ok _ -> ()
        | Error e -> failwith e
        let s = sub (panel [ ws ] ws [ "--chat"; chat ]) "session"
        Assert.Equal("s1", str s "name")
        Assert.StartsWith("two: ", List.exactlyOne (strings s "steps")))

[<Fact>]
let ``what cannot be read is said, and the panel takes nothing else`` () =
    withRoot (fun root ->
        let broken = Path.Combine(root, "broken")
        setManifest broken "{ not json"
        let o = panel [ broken; Path.Combine(root, "gone") ] root []
        Assert.Equal(2, (strings o "problems").Length)
        Assert.Contains("broken", (strings o "problems").Head)
        for args in [ []; [ "--chat"; "c1" ]; [ "--json"; "--chat" ]; [ "--json"; "x" ]; [ "--json"; "--chat"; "" ] ] do
            let out, err = new StringWriter(), new StringWriter()
            Assert.Equal(2, Panel.runWith noHub None out err args)
            Assert.Contains("usage: reins panel --json", err.ToString()))

/// Two workspaces with a session s1 each, and nothing that waits.
let private quiet (root: string) : string * string =
    let ws (name: string) =
        let ws = Path.Combine(root, name)
        setManifest ws $"{{\"project\":{{\"name\":\"{name}\"}}}}"
        paused ws "s1"
        writeLock ws (lock ws "s1" [])
        ws
    ws "shop", ws "other"

let private brokenFiles: (string * (string -> string)) list =
    [ "state.json", fun ws -> Path.Combine(ws, "_code_agent", "s1", "state.json")
      "r1.json", fun ws -> (RunGuard.lockPath ws "s1" "r1").Value ]

[<Fact>]
let ``a file of a session that cannot be read is no sign that nothing waits`` () =
    for name, file in brokenFiles do
        withRoot (fun root ->
            let mine, other = quiet root
            runsIn mine "s1" "c1"
            let look () = panel [ mine; other ] mine [ "--chat"; "c1" ]
            Assert.Null((look ())["row"])
            Assert.Empty(strings (look ()) "problems")
            // of another session: in the pane, and no row that would stay in every chat until somebody mends an old file
            let whole = File.ReadAllText(file other)
            File.WriteAllText(file other, "{")
            let o = look ()
            Assert.Null o["row"]
            let line = List.exactlyOne (strings o "problems")
            Assert.StartsWith("other / s1: ", line)
            Assert.Contains(name, line)
            File.WriteAllText(file other, whole)
            // of the session of this chat: the row as well
            writeLock mine (lock mine "s1" [ "review-spec", "2026-11-01T09:00:00Z" ])
            File.WriteAllText(file mine, "{")
            let o = look ()
            Assert.StartsWith("shop / s1: ", List.exactlyOne (strings o "problems"))
            Assert.StartsWith("reins: s1 could not be read in full: ", str o "row")
            Assert.Contains(name, str o "row")
            // beside what waits elsewhere
            writeLock other (lock other "s1" [ "review-spec", "2026-11-01T09:00:00Z" ])
            let row = str (look ()) "row"
            Assert.StartsWith("reins: other / s1 waits: answer gate review-spec", row)
            Assert.EndsWith("s1 could not be read in full", row))

[<Fact>]
let ``a value of another kind in such a file is named too`` () =
    for (name, file), key in [ brokenFiles[0], "run_id"; brokenFiles[0], "workflow"; brokenFiles[1], "gate"; brokenFiles[1], "issued_at"; brokenFiles[1], "open_gates" ] do
        for value in (if key = "workflow" then [ "[7]"; "-1" ] else [ """{"a":1}"""; "[7]"; "-1" ]) do
            withRoot (fun root ->
                let mine, _ = quiet root
                runsIn mine "s1" "c1"
                writeLock mine (lock mine "s1" [ "review-spec", "2026-11-01T09:00:00Z" ])
                let look () = panel [ mine ] mine [ "--chat"; "c1" ]
                Assert.Equal(1, int (look ()) "waiting")
                Assert.Empty(strings (look ()) "problems")
                let o = File.ReadAllText(file mine) |> JsonNode.Parse :?> JsonObject
                let holder = match key with "run_id" -> o["workflow"] | "open_gates" | "workflow" -> o | _ -> (o["open_gates"] :?> JsonArray)[0]
                holder[key] <- JsonNode.Parse value
                File.WriteAllText(file mine, o.ToJsonString())
                let o = look ()
                Assert.Equal(0, int o "waiting")
                Assert.Contains(name, List.exactlyOne (strings o "problems"))
                Assert.StartsWith("reins: s1 could not be read in full: ", str o "row"))

[<Fact>]
let ``long names leave the row its place for what waits`` () =
    withRoot (fun root ->
        let session = "s1-" + String.replicate 12 "long-name-"
        let ws = Path.Combine(root, "shop")
        let name = String.replicate 40 "a very long name " + "end"
        setManifest ws $"{{\"project\":{{\"name\":\"{name}\"}}}}"
        paused ws session
        writeLock ws (lock ws session [ "review-spec", "2026-11-01T09:00:00Z" ])
        runsIn ws session "c1"
        for chat in [ "c1"; "c2" ] do
            let row = str (panel [ ws ] ws [ "--chat"; chat ]) "row"
            Assert.True(row.Contains "waits: answer gate review-spec" && row.Length <= 120, row)
        // the end tells it from others that begin the same
        Assert.Contains("name end / s1-long", str (panel [ ws ] ws []) "row"))

[<Fact>]
let ``a line of the journal that was cut short is named, and hides nothing that waits`` () =
    withRoot (fun root ->
        let mine, _ = quiet root
        runsIn mine "s1" "c1"
        File.WriteAllText(Runs.eventsPath (Runs.sessionDir mine "s1"), "{\n")
        let o = panel [ mine ] mine [ "--chat"; "c1" ]
        Assert.Null o["row"]
        Assert.Contains("events.jsonl", List.exactlyOne (strings o "problems")))

[<Fact>]
let ``the words for the marks are read without making the patterns that find them`` () =
    // else each call of the panel, the queue and the page takes a third of a second more
    let words = typeof<MarkRules.Hit>.DeclaringType.GetFields()
    Assert.Equal<string list>([ "access"; "destructive"; "migration"; "structure" ], [ for f in words do if f.IsLiteral then f.Name ] |> List.sort)
