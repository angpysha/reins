module Agentic.Tool.Tests.DashboardTests

// Spec 020: `reins dashboard` itself (Dashboard.fs): the generated page, the server on 127.0.0.1, the text output and
// the script that calls it. A stub page stands in for web/dist, so no test needs Node.

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.HubDataTests

let page = "<!doctype html><title>stub $& $1</title>" + Dashboard.dataBlock + "<p>end</p>"

/// A tool home with a page.
let private makeHome (root: string) : string =
    let home = Path.Combine(root, "home")
    write (Path.Combine(home, "webui", "index.html")) page
    write (Path.Combine(home, "VERSION")) "9.9.9\n"
    home

/// Runs the command in-process; exit code, stdout, stderr.
let runIn (visit: Dashboard.Server -> unit) (home: string) (opts: Dashboard.DashboardOptions) : int * string * string =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Dashboard.runWith { Out = out; Err = err; Probes = probes; Asks = None; Wait = (fun server announce _ -> announce (); visit server) } opts home
    code, out.ToString(), err.ToString()

let private run (home: string) (args: string list) = runIn (fun _ -> failwith "not a server run") home (Dashboard.parseArgs home args)

/// The data a generated page holds.
let private dataOf (html: string) : JsonObject =
    let m = Regex.Match(html, "<script id=\"reins-data\" type=\"application/json\">(.*?)</script>", RegexOptions.Singleline)
    Assert.True m.Success
    JsonNode.Parse(m.Groups[1].Value).AsObject()

// ---------------------------------------------------------------------------
// The generated page
// ---------------------------------------------------------------------------

[<Fact>]
let ``the generated page is the built page with the data inside, and the only file written`` () =
    withRoot (fun root ->
        let home, ws = makeHome root, shop root
        write (Path.Combine(ws, "_code_agent", "s1", "report.md")) "# Report </script><script>alert(1)</script> & more\n"
        setManifest ws ((File.ReadAllText(Path.Combine(ws, "pipeline.manifest.json"))).Replace("\"Shop\"", "\"</script><script>alert(2)</script>\""))
        let before = tree root
        let code, out, err = run home [ "--target"; ws; "--generate-only" ]
        Assert.Equal<int * string>((0, ""), (code, err))
        let file = Path.Combine(ws, ".session-ui", "index.html")
        Assert.Contains($"Wrote {file}", out)
        Assert.Equal<string list>([ Path.GetRelativePath(root, file) ], tree root |> List.except before |> List.map fst)
        let html = File.ReadAllText file
        // the stub before and after the block is unchanged ($& is no replacement pattern), and no data ends the element
        Assert.StartsWith("<!doctype html><title>stub $& $1</title><script id=\"reins-data\"", html)
        Assert.EndsWith("</script><p>end</p>", html)
        Assert.Equal(1, Regex.Matches(html, "</script>").Count)
        Assert.DoesNotContain("<script>alert", html)
        Assert.Contains("\\u003c/script\\u003e", html)
        Assert.Contains("\\u0026 more", html)
        let data = dataOf html
        let w = List.exactlyOne (items (sub data "hub") "workspaces")
        Assert.Equal("</script><script>alert(2)</script>", str w "name")
        Assert.Equal("9.9.9", str (sub data "hub") "tool_version")
        Assert.Equal("# Report </script><script>alert(1)</script> & more\n", str (sub data "reports") (str w "id" + "/s1")))

[<Fact>]
let ``without a built page only the commands that need it stop, and name the build command`` () =
    withRoot (fun root ->
        let home, ws = Path.Combine(root, "home"), Path.Combine(root, "ws")
        write (Path.Combine(home, "VERSION")) "1.0.0"
        setManifest ws "{}"
        for args in [ [ "--generate-only" ]; [ "--serve" ]; [] ] do
            let code, _, err = run home ([ "--target"; ws ] @ args)
            Assert.Equal(2, code)
            Assert.Contains("npm run build", err)
        Assert.False(Directory.Exists(Path.Combine(ws, ".session-ui")))
        let code, out, _ = run home [ "--target"; ws; "--json" ]
        Assert.Equal(0, code)
        Assert.Equal(1, int (JsonNode.Parse(out).AsObject()) "version")
        let code, out, _ = run home [ "--target"; ws; "--smoke" ]
        Assert.Equal(0, code)
        Assert.EndsWith("SMOKE OK", out.TrimEnd())
        // the checkout page is taken when there is no packaged one, and a page that is not ours is refused
        write (Path.Combine(home, "web", "dist", "index.html")) "<p>no block</p>"
        let code, _, err = run home [ "--target"; ws ]
        Assert.Equal(2, code)
        Assert.Contains("exactly one empty data block", err)
        write (Path.Combine(home, "webui", "index.html")) page
        Assert.Equal(Some(Path.Combine(home, "webui", "index.html")), Dashboard.findPage home))

[<Fact>]
let ``registered workspaces and an unregistered target are both in the document`` () =
    withRoot (fun root ->
        let home, a, b = makeHome root, Path.Combine(root, "a"), Path.Combine(root, "b")
        for ws in [ a; b ] do setManifest ws "{}"
        let code, out, _ = run home [ "--register"; a ]
        Assert.Equal(0, code)
        Assert.Contains("OK registered workspace", out)
        let paths (args: string list) =
            let _, out, _ = run home args
            items (JsonNode.Parse(out).AsObject()) "workspaces" |> List.map (fun w -> str w "path", isNull (str w "registered_at"))
        Assert.Equal<(string * bool) list>([ a, false; b, true ], paths [ "--json"; "--target"; b ])
        Assert.Equal<(string * bool) list>([ a, false ], paths [ "--json"; "--target"; a + string Path.DirectorySeparatorChar ])
        // the current folder without an install is no workspace
        Assert.Equal<(string * bool) list>([ a, false ], paths [ "--json" ])
        // an unreadable registry is said, and the target still shown
        File.WriteAllText(Registry.registryPath (), "{ not json")
        let _, out, _ = run home [ "--json"; "--target"; b ]
        let hub = JsonNode.Parse(out).AsObject()
        Assert.Contains("cannot be read", List.exactlyOne (strings hub "problems"))
        Assert.Equal(b, str (List.exactlyOne (items hub "workspaces")) "path"))

[<Fact>]
let ``launch puts the dashboard into the list of servers of the app, and changes nothing else in the file`` () =
    withRoot (fun root ->
        let home, ws = makeHome root, Path.Combine(root, "a")
        setManifest ws "{}"
        let file = Path.Combine(ws, ".claude", "launch.json")
        let launch () = run home [ "--launch"; "--target"; ws ]
        let entries () = items (JsonNode.Parse(File.ReadAllText file).AsObject()) "configurations"
        let isOurs (e: JsonObject) =
            Assert.Equal(("reins dashboard", "reins"), (str e "name", str e "runtimeExecutable"))
            Assert.Equal<string list>([ "dashboard"; "--serve"; "--port"; "8765" ], strings e "runtimeArgs")
            Assert.Equal((8765, true), (e["port"].GetValue<int>(), e["autoPort"].GetValue<bool>()))
        // no file
        let code, out, _ = launch ()
        Assert.Equal(0, code)
        isOurs (List.exactlyOne (entries ()))
        Assert.False(JsonNode.Parse(File.ReadAllText file).["autoVerify"].GetValue<bool>())
        for said in [ file; "Dev servers"; "autoVerify"; ".git/info/exclude" ] do Assert.Contains(said, out)
        // a second time, and under another name of the human
        let before = File.ReadAllText file
        let code, out, _ = launch ()
        Assert.Equal((0, before), (code, File.ReadAllText file))
        Assert.Contains("there already", out)
        for own in [ """{"name":"mine","runtimeExecutable":"/opt/bin/reins","runtimeArgs":["dashboard","--serve","--port","9000"],"port":9000}"""
                     """{"name":"mine","runtimeExecutable":"sh","runtimeArgs":["-c","reins dashboard --serve"],"port":8765}""" ] do
            let text = $"""{{"configurations":[{own}]}}"""
            File.WriteAllText(file, text)
            let code, out, _ = launch ()
            Assert.Equal((0, text), (code, File.ReadAllText file))
            Assert.Contains("mine", out)
        // a file of the human: every sign of it stays, whatever its form
        let web = """{"name":"web","runtimeExecutable":"npm","runtimeArgs":["run","dev ]"],"port":3000,"env":{"configurations":"[]"}}"""
        for start, rest in
            [ $"{{\n  \"version\": \"0.0.1\",\n  \"configurations\": [\n    {web}", "\n  ],\n  \"other\": [1, 2.50]\n}\n"
              $"{{\r\n\t\"configurations\": [\r\n\t\t{web}", "\r\n\t]\r\n}"
              $"\uFEFF{{ \"autoVerify\": true, \"configurations\":[ {web}", " ] }"
              "{\"configurations\":[", "]}"
              "{\n  \"configurations\": [", "\n  ]\n}" ] do
            File.WriteAllText(file, start + rest)
            let code, out, _ = launch ()
            let text = Encoding.UTF8.GetString(File.ReadAllBytes file) // ReadAllText would take the mark at the start away
            Assert.Equal(0, code)
            Assert.StartsWith(start.TrimStart('\uFEFF'), text.TrimStart('\uFEFF'))
            Assert.Equal(start.StartsWith '\uFEFF', text.StartsWith '\uFEFF')
            Assert.EndsWith(rest.TrimStart(), text)
            if start.Contains "\r\n" then Assert.DoesNotContain("\n", text.Replace("\r\n", ""))
            isOurs (List.last (entries ()))
            Assert.Equal((if start.Contains web then 2 else 1), (entries ()).Length)
            Assert.Contains("autoVerify", out) // on, or on by default
        File.WriteAllText(file, """{"autoVerify":false,"configurations":[]}""")
        let _, out, _ = launch ()
        Assert.DoesNotContain("autoVerify", out))

[<Fact>]
let ``launch writes nothing where it could lose something, and gives the entry to paste`` () =
    withRoot (fun root ->
        let home, ws = makeHome root, Path.Combine(root, "a")
        setManifest ws "{}"
        let file = Path.Combine(ws, ".claude", "launch.json")
        Directory.CreateDirectory(Path.GetDirectoryName file) |> ignore
        for text in [ "{\n  // mine\n  \"configurations\": []\n}"; "{\"configurations\":[1,]}"; "{\"configurations\":[],\"configurations\":[]}"; "{\"configurations\":{}}"
                      "{}"; "[]"; ""; "{\"configurations\":["; "{\"configurations\":[{\"name\":\"reins dashboard\",\"runtimeExecutable\":\"npm\"}]}" ] do
            File.WriteAllText(file, text)
            let code, out, err = run home [ "--launch"; "--target"; ws ]
            Assert.Equal((1, text), (code, File.ReadAllText file))
            Assert.Contains("nothing was written", err)
            Assert.Contains("\"runtimeExecutable\": \"reins\"", out)
        // it is there already, in a file with comments
        let there = "{\n  // mine\n  \"configurations\": [\n    { \"name\": \"board\", \"runtimeExecutable\": \"reins\", \"runtimeArgs\": [\"dashboard\", \"--serve\"], },\n  ]\n}"
        File.WriteAllText(file, there)
        let code, out, _ = run home [ "--launch"; "--target"; ws ]
        Assert.Equal((0, there), (code, File.ReadAllText file))
        Assert.Contains("board", out)
        Assert.DoesNotContain("runtimeExecutable", out)
        // no workspace, no file
        let other = Path.Combine(root, "other")
        Directory.CreateDirectory other |> ignore
        let code, _, err = run home [ "--launch"; "--target"; other ]
        Assert.Equal(1, code)
        Assert.Contains("no workspace of reins", err)
        Assert.False(Directory.Exists(Path.Combine(other, ".claude"))))

[<Fact>]
let ``smoke and detail text come from the document, an own install inside its workspace`` () =
    withRoot (fun root ->
        let home, ws = makeHome root, shop root
        let api = Path.Combine(ws, "shop-api")
        setManifest api "{}"
        for p in [ ws; api ] do Registry.register p "install" None |> ignore
        let _, out, _ = run home [ "--smoke"; "--target"; ws ]
        Assert.Contains("Workspaces: 2", out)
        Assert.Contains($"\n- {ws} | waiting_on_gate | skills= | stack=node-typescript | constitution=not set | spec_kit=", out.Replace("\r\n", "\n"))
        Assert.Contains($"    - {api} (its own install) | idle", out)
        Assert.DoesNotContain($"\n- {api}", out)
        Assert.Contains("run: s1: waiting on gate", out)
        let code, out, _ = run home [ "--detail"; ws; "--smoke"; "--target"; ws ]
        Assert.Equal(0, code)
        Assert.Contains("name:         Shop", out)
        Assert.Contains("  - s1  run=waiting on gate  twin=pipeline-micro/r1(paused)", out)
        Assert.EndsWith("DETAIL SMOKE OK", out.TrimEnd())
        Assert.Equal(1, (let code, _, _ = run home [ "--detail"; Path.Combine(root, "gone"); "--target"; ws ] in code)))

// ---------------------------------------------------------------------------
// report.md
// ---------------------------------------------------------------------------

[<Fact>]
let ``a report is cut at 64 KB between two characters, and a link out of the session folder is refused`` () =
    withRoot (fun root ->
        let file (session: string) = Path.Combine(root, "_code_agent", session, "report.md")
        let limit = 64 * 1024
        for lead in 0..3 do
            // four bytes a character: the limit falls inside one for three of the four offsets
            write (file "long") (String('a', lead) + String.replicate 20_000 "\U0001F600")
            let text = (Dashboard.readReport root "long").Value
            let size = Encoding.UTF8.GetByteCount text
            Assert.True(size <= limit && size > limit - 4)
            Assert.DoesNotContain("\uFFFD", text)
        write (file "exact") (String('b', limit))
        Assert.Equal(limit, (Dashboard.readReport root "exact").Value.Length)
        Assert.Equal(None, Dashboard.readReport root "missing")
        write (Path.Combine(root, "secret.txt")) "outside"
        Directory.CreateDirectory(Path.Combine(root, "_code_agent", "linked")) |> ignore
        let made = try File.CreateSymbolicLink(file "linked", Path.Combine(root, "secret.txt")) |> ignore; true with _ -> false // Windows without the right
        if made then
            Assert.True(File.Exists(file "linked"))
            Assert.Equal(None, Dashboard.readReport root "linked"))

// ---------------------------------------------------------------------------
// The server
// ---------------------------------------------------------------------------

let private startServer (build: unit -> JsonObject) : Dashboard.Server =
    match Dashboard.Server.Start(0, page, build) with
    | Ok s -> s
    | Error e -> failwith e

let private withServer (build: unit -> JsonObject) (f: Dashboard.Server -> unit) =
    let server = startServer build
    try f server finally server.Stop()

type Reply = { Code: int; Head: string; Body: string }

/// Sends the bytes as they are and reads until the server closes.
let private raw (port: int) (request: string) : Reply =
    use client = new TcpClient()
    client.Connect(IPAddress.Loopback, port)
    client.ReceiveTimeout <- 120_000
    let stream = client.GetStream()
    stream.Write(Encoding.Latin1.GetBytes request)
    use all = new MemoryStream()
    stream.CopyTo all
    let text = Encoding.UTF8.GetString(all.ToArray())
    let cut = text.IndexOf "\r\n\r\n"
    { Code = Int32.Parse(text.Substring(9, 3)); Head = text.Substring(0, cut); Body = text.Substring(cut + 4) }

let private ask (server: Dashboard.Server) (verb: string) (target: string) : Reply =
    raw server.Port $"{verb} {target} HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n\r\n"

let header (r: Reply) (name: string) : string =
    r.Head.Split("\r\n") |> Array.tryFind (fun l -> l.StartsWith(name + ": ", StringComparison.OrdinalIgnoreCase)) |> Option.map (fun l -> l.Substring(name.Length + 2)) |> Option.defaultValue ""

let emptyHub () = build []

[<Fact>]
let ``the routes answer with the page, the document and the security headers`` () =
    withRoot (fun root ->
        let ws = shop root
        withServer (fun () -> build [ ws ]) (fun server ->
            let before = tree root
            let home = ask server "GET" "/"
            Assert.Equal(200, home.Code)
            Assert.Equal(page, home.Body)
            Assert.Equal("text/html; charset=utf-8", header home "Content-Type")
            let hub = ask server "GET" "/api/hub"
            Assert.Equal(200, hub.Code)
            Assert.Equal("application/json; charset=utf-8", header hub "Content-Type")
            Assert.Equal("Shop", str (List.exactlyOne (items (JsonNode.Parse(hub.Body).AsObject()) "workspaces")) "name")
            let policy = Regex.Match(File.ReadAllText(Path.Combine(checkout (), "web", "plugins", "singleFile.ts")), "export const CSP =\\s*\"([^\"]+)\"").Groups[1].Value
            Assert.NotEqual<string>("", policy)
            for r in [ home; hub; ask server "GET" "/nothing" ] do
                // the page's own policy, and what only a header can say
                Assert.Equal(policy + "; frame-ancestors 'none'", header r "Content-Security-Policy")
                Assert.Equal<string list>([ "no-store"; "nosniff"; "no-referrer"; "close" ], [ "Cache-Control"; "X-Content-Type-Options"; "Referrer-Policy"; "Connection" ] |> List.map (header r))
                Assert.DoesNotContain("Access-Control", r.Head)
            for target in [ "/nothing"; "/index.html"; "/api/hub/"; "/API/HUB"; "/../etc/passwd"; "//api/hub" ] do
                Assert.Equal(404, (ask server "GET" target).Code)
            Assert.Equal<(string * string) list>(before, tree root)))

[<Fact>]
let ``HEAD has the headers of GET and no body, other methods are refused`` () =
    withServer emptyHub (fun server ->
        for target in [ "/"; "/nothing" ] do
            let get, head = ask server "GET" target, ask server "HEAD" target
            Assert.Equal<int * string * string>((get.Code, get.Head, ""), (head.Code, head.Head, head.Body))
            Assert.Equal(string (Encoding.UTF8.GetByteCount get.Body), header head "Content-Length")
        for verb in [ "POST"; "PUT"; "DELETE"; "OPTIONS"; "PATCH"; "get" ] do
            let r = raw server.Port $"{verb} /api/hub HTTP/1.1\r\nHost: localhost:{server.Port}\r\nContent-Length: 5\r\n\r\nhello"
            Assert.Equal(405, r.Code)
            Assert.Equal("GET, HEAD", header r "Allow"))

[<Fact>]
let ``a request for another host is refused`` () =
    withServer emptyHub (fun server ->
        let p = server.Port
        let hosts (lines: string list) = (raw p ("GET / HTTP/1.1\r\n" + String.Join("", lines |> List.map (fun l -> l + "\r\n")) + "\r\n")).Code
        for ok in [ $"Host: 127.0.0.1:{p}"; $"Host: localhost:{p}"; $"host:LOCALHOST:{p}" ] do Assert.Equal(200, hosts [ ok ])
        for bad in [ [ "Host: evil.example" ]; [ $"Host: evil.example:{p}" ]; [ "Host: 127.0.0.1" ]; [ $"Host: 127.0.0.1:{p + 1}" ]; [ $"Host: localhost.evil.example:{p}" ]; []
                     [ $"Host: localhost:{p}"; "Host: evil.example" ] ] do
            Assert.Equal(403, hosts bad)
        Assert.Equal(400, (raw p "nonsense\r\n\r\n").Code)
        Assert.Equal(431, (raw p ("GET / HTTP/1.1\r\nX: " + String('x', 17_000) + "\r\n\r\n")).Code))

[<Fact>]
let ``a report is found only by names of the document`` () =
    withRoot (fun root ->
        let ws = shop root
        write (Path.Combine(ws, "_code_agent", "s1", "report.md")) "the report é"
        write (Path.Combine(root, "report.md")) "outside"
        write (Path.Combine(ws, "report.md")) "outside"
        let id = HubData.workspaceId ws
        withServer (fun () -> build [ ws ]) (fun server ->
            let r = ask server "GET" $"/api/report?workspace={id}&session=s1"
            Assert.Equal<int * string * string>((200, "the report é", "text/plain; charset=utf-8"), (r.Code, r.Body, header r "Content-Type"))
            for query in
                [ ""; $"?workspace={id}"; "?session=s1"; "?workspace=000000000000&session=s1"; $"?workspace={id}&session=s2"; $"?workspace={id}&session=.."
                  $"?workspace={id}&session=../s1"; $"?workspace={id}&session=..%%2F_code_agent%%2Fs1"; $"?workspace={id}&session=.%%2Fs1"; $"?workspace={id}&session=s1%%2F"
                  $"?workspace={id}&session=s1%%00"; $"?workspace={id}&session=..%%5Cs1"; $"?workspace={Uri.EscapeDataString ws}&session=s1"; $"?workspace={id}&session=" ] do
                let r = ask server "GET" ("/api/report" + query)
                Assert.Equal(404, r.Code)
                Assert.DoesNotContain("outside", r.Body)))

[<Fact>]
let ``parallel requests share one read of the workspaces`` () =
    let calls = ref 0
    use release = new ManualResetEventSlim(false)
    let shared = Dashboard.SharedRead(fun () -> release.Wait(); Interlocked.Increment calls)
    let first = shared.Get()
    for _ in 1..5 do Assert.Same(first, shared.Get())
    release.Set()
    Assert.Equal(1, first.Result)
    Assert.Equal(2, shared.Get().Result)

[<Fact>]
let ``the page is served while the document is being made`` () =
    use started = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    withServer (fun () -> started.Set(); release.Wait(); emptyHub ()) (fun server ->
        let pending = Task.Run(fun () -> (ask server "GET" "/api/hub").Code)
        started.Wait()
        Assert.Equal(200, (ask server "GET" "/").Code)
        release.Set()
        Assert.Equal(200, pending.Result))

[<Fact>]
let ``broken clients and a failing document do not end the server`` () =
    let fail = ref true
    withServer (fun () -> if fail.Value then failwith "disk on fire" else emptyHub ()) (fun server ->
        for part in [ ""; "GET / HT"; $"GET /api/hub HTTP/1.1\r\nHost: localhost:{server.Port}\r\n\r\n" ] do
            use client = new TcpClient()
            client.Connect(IPAddress.Loopback, server.Port)
            client.LingerState <- LingerOption(true, 0) // closes with a reset
            client.GetStream().Write(Encoding.Latin1.GetBytes part)
        let r = ask server "GET" "/api/hub"
        Assert.Equal(500, r.Code)
        Assert.Contains("disk on fire", r.Body)
        fail.Value <- false
        Assert.Equal(200, (ask server "GET" "/api/hub").Code))

[<Fact>]
let ``serving goes on while a workspace is broken, and writes nothing`` () =
    withRoot (fun root ->
        let home, ws, bad = makeHome root, shop root, Path.Combine(root, "bad")
        setManifest bad "{}"
        for p in [ ws; bad; Path.Combine(root, "gone") ] do Registry.register p "install" None |> ignore
        let before = tree root
        let port = ref 0
        let states = ResizeArray<string>()
        let visit (server: Dashboard.Server) =
            port.Value <- server.Port
            let state () =
                let hub = JsonNode.Parse((ask server "GET" "/api/hub").Body).AsObject()
                String.Join(" ", items hub "workspaces" |> List.map (fun w -> str w "availability"))
            states.Add(state ())
            File.WriteAllText(Path.Combine(bad, "pipeline.manifest.json"), "{ broken")
            states.Add(state ())
            File.WriteAllText(Path.Combine(bad, "pipeline.manifest.json"), "{}")
        let code, out, err = runIn visit home { Dashboard.parseArgs home [ "--serve"; "--target"; ws ] with Port = Some 0 }
        Assert.Equal<int * string>((0, ""), (code, err))
        Assert.Contains($"http://localhost:{port.Value}/", out)
        Assert.Equal<string list>([ "ok ok path_unavailable"; "ok manifest_error path_unavailable" ], List.ofSeq states)
        Assert.Equal<(string * string) list>(before, tree root))

/// One request to `address`, with these headers and this body.
let send (address: IPAddress) (port: int) (verb: string) (target: string) (headers: (string * string) list) (body: string) : Reply =
    use client = new TcpClient(address.AddressFamily)
    client.Connect(address, port)
    client.ReceiveTimeout <- 120_000
    let stream = client.GetStream()
    let head = String.Join("", [ for n, v in headers -> $"{n}: {v}\r\n" ])
    stream.Write(Encoding.UTF8.GetBytes $"{verb} {target} HTTP/1.1\r\n{head}\r\n{body}")
    use all = new MemoryStream()
    stream.CopyTo all
    let text = Encoding.UTF8.GetString(all.ToArray())
    let cut = text.IndexOf "\r\n\r\n"
    { Code = Int32.Parse(text.Substring(9, 3)); Head = text.Substring(0, cut); Body = text.Substring(cut + 4) }

let private takes (address: IPAddress) (port: int) : bool =
    let l = new TcpListener(address, port)
    try
        try l.Start(); true
        with :? SocketException -> false
    finally l.Stop()

/// `f` until it is true, for up to 5 s. On macOS a socket is closed for child processes only a moment after it is made, so a
/// `git` that another test starts in that moment gets a copy, and the port stays in use until that `git` ends.
let private soon (f: unit -> bool) : bool = Threading.SpinWait.SpinUntil(f, 5_000)

[<Fact>]
let ``the server holds localhost on both addresses`` () =
    if Socket.OSSupportsIPv6 then
        withServer emptyHub (fun server ->
            Assert.Equal(None, server.Notice)
            for address in [ IPAddress.Loopback; IPAddress.IPv6Loopback ] do
                Assert.Equal(200, (send address server.Port "GET" "/" [ "Host", $"localhost:{server.Port}" ] "").Code)
                Assert.False(takes address server.Port))
        // another program has ::1: then we do not take 127.0.0.1 either
        // a port the system gives for ::1 can be in use on 127.0.0.1 by a program of this computer
        let rec freeOnBoth (tries: int) =
            let l = new TcpListener(IPAddress.IPv6Loopback, 0)
            l.Start()
            if tries > 1 && not (takes IPAddress.Loopback (l.LocalEndpoint :?> IPEndPoint).Port) then
                l.Stop()
                freeOnBoth (tries - 1)
            else l
        let other = freeOnBoth 20
        try
            let port = (other.LocalEndpoint :?> IPEndPoint).Port
            let mutable why = ""
            // `takes` had 127.0.0.1 before
            soon (fun () ->
                match Dashboard.Server.Start(port, page, emptyHub) with
                | Error e ->
                    why <- e
                    not (e.Contains "on 127.0.0.1")
                | Ok s ->
                    s.Stop()
                    failwith "started beside another program on ::1")
            |> ignore
            Assert.Contains($"port {port} on ::1 is already in use", why)
            Assert.True(soon (fun () -> takes IPAddress.Loopback port))
        finally other.Stop()

[<Fact>]
let ``without IPv6 the server holds 127.0.0.1 and says so, and any other reason ends it`` () =
    let listen (why: SocketError) (address: IPAddress) (port: int) =
        if address = IPAddress.IPv6Loopback then raise (SocketException(LanguagePrimitives.EnumToValue why))
        let l = new TcpListener(address, port)
        l.Start()
        l
    for why in [ SocketError.AddressFamilyNotSupported; SocketError.AddressNotAvailable ] do
        match Dashboard.listenBoth (listen why) 0 with
        | Ok([ l ], Some note) ->
            l.Stop()
            Assert.Contains("no IPv6", note)
        | other -> failwith $"{other}"
    for why in [ SocketError.AddressAlreadyInUse; SocketError.AccessDenied ] do
        match Dashboard.listenBoth (listen why) 0 with
        | Error e -> Assert.Contains("::1", e)
        | Ok(ls, _) -> failwith $"{ls.Length} listeners"

[<Fact>]
let ``the desk for a passkey is there only while reins key serves the page, and answers its own page alone`` () =
    let now = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
    let desk = KeyDesk.Desk(fun () -> now)
    let request: KeyDesk.Request = { Id = "r1"; Kind = "sign"; Name = "mac"; Text = "the text"; Challenge = [| 1uy; 2uy |]; Known = [ "k1" ]; Expires = now.AddMinutes 1.0 }
    match Dashboard.Server.StartWith(0, page, Some emptyHub, Dashboard.deskRoutes desk) with
    | Error e -> failwith e
    | Ok server ->
        try
            let p = server.Port
            let body = """{"id":"r1","signature":"é"}"""
            let own = [ "Host", $"localhost:{p}"; "Origin", $"http://localhost:{p}"; "Content-Type", "application/json"; "Content-Length", string (Encoding.UTF8.GetByteCount body) ]
            let without (name: string) = own |> List.filter (fun (n, _) -> n <> name)
            let post (headers: (string * string) list) = (send IPAddress.Loopback p "POST" "/api/key" headers body).Code
            let get (host: string) = send IPAddress.Loopback p "GET" "/api/key" [ "Host", host ] ""
            Assert.Equal("""{"request":null}""", (get $"localhost:{p}").Body)
            Assert.Equal(409, post own) // nothing is asked
            desk.Put(Some request)
            Assert.Equal("""{"request":{"id":"r1","kind":"sign","name":"mac","text":"the text","challenge":"AQI","known":["k1"]}}""", (get $"localhost:{p}").Body)
            Assert.Equal(403, (get $"127.0.0.1:{p}").Code)
            for headers in
                [ without "Origin"
                  ("Origin", "http://localhost:1") :: without "Origin"
                  ("Origin", $"http://127.0.0.1:{p}") :: without "Origin"
                  ("Origin", $"https://localhost:{p}") :: without "Origin"
                  ("Origin", "null") :: without "Origin"
                  ("Origin", $"http://localhost:{p}") :: own
                  without "Content-Type"
                  ("Content-Type", "text/plain") :: without "Content-Type"
                  ("Content-Type", "application/jsonx") :: without "Content-Type"
                  ("Host", $"127.0.0.1:{p}") :: without "Host" ] do
                Assert.Equal(403, post headers)
            Assert.Equal(413, post (("Content-Length", "70000") :: without "Content-Length"))
            let twice = """{"id":"r1","id":"r2"}"""
            Assert.Equal(400, (send IPAddress.Loopback p "POST" "/api/key" (("Content-Length", string twice.Length) :: without "Content-Length") twice).Code)
            Assert.Equal(None, desk.Result())
            Assert.Equal(200, post own)
            Assert.Equal("é", string (desk.Result().Value["signature"]))
            Assert.Equal("""{"request":null}""", (get $"localhost:{p}").Body)
            Assert.Equal(409, post own)
            Assert.Equal(405, (send IPAddress.Loopback p "POST" "/api/hub" own body).Code)
        finally server.Stop()

[<Fact>]
let ``a browser that asks for a service worker gets one that takes itself away, whatever its address`` () =
    withServer emptyHub (fun server ->
        let p = server.Port
        let ask (host: string) (target: string) (more: (string * string) list) = send IPAddress.Loopback p "GET" target ([ "Host", $"{host}:{p}" ] @ more) ""
        for target in [ "/sw.js"; "/"; "/api/hub"; "/deep/worker.js?v=1" ] do
            let r = ask "localhost" target [ "Service-Worker", "script" ]
            Assert.Equal((200, "text/javascript; charset=utf-8", "no-store"), (r.Code, header r "Content-Type", header r "Cache-Control"))
            Assert.Equal("/", header r "Service-Worker-Allowed")
            for part in [ "skipWaiting"; "clients.claim"; "registration.unregister"; "navigate" ] do Assert.Contains(part, r.Body)
        // not for another site, and the page itself is asked for without that header
        Assert.Equal(403, (ask "evil.example" "/sw.js" [ "Service-Worker", "script" ]).Code)
        Assert.Equal(404, (ask "localhost" "/sw.js" []).Code))

[<Fact>]
let ``the dashboard has no desk, and a request that names another page as its origin is refused`` () =
    withServer emptyHub (fun server ->
        let p = server.Port
        let from (origin: string) (verb: string) (target: string) = (send IPAddress.Loopback p verb target [ "Host", $"localhost:{p}"; "Origin", origin ] "").Code
        Assert.Equal(404, from $"http://localhost:{p}" "GET" "/api/key")
        Assert.Equal(405, from $"http://localhost:{p}" "POST" "/api/key")
        for ok in [ $"http://localhost:{p}"; $"http://127.0.0.1:{p}" ] do Assert.Equal(200, from ok "GET" "/api/hub")
        for bad in [ "http://evil.example"; "null"; $"http://localhost:{p + 1}"; $"https://localhost:{p}" ] do Assert.Equal(403, from bad "GET" "/api/hub"))

[<Fact>]
let ``a port in use is a clear message and exit code 1`` () =
    withRoot (fun root ->
        let home, ws = makeHome root, Path.Combine(root, "ws")
        setManifest ws "{}"
        withServer emptyHub (fun server ->
            let code, _, err = run home [ "--serve"; "--port"; string server.Port; "--target"; ws ]
            Assert.Equal(1, code)
            Assert.Contains($"port {server.Port} on 127.0.0.1 is already in use", err)
            Assert.Contains("--port", err)))

// ---------------------------------------------------------------------------
// The real process and the script
// ---------------------------------------------------------------------------

let private toolDll = typeof<HubData.Input>.Assembly.Location

let private start (exe: string) (args: string list) (env: (string * string) list) (cwd: string) : Process =
    let psi = ProcessStartInfo(exe, WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
    for a in args do psi.ArgumentList.Add a
    for (k, v) in env do psi.Environment[k] <- v
    Process.Start psi

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``Ctrl+C ends the server with exit code 0`` () =
    if not (OperatingSystem.IsWindows()) then
        withRoot (fun root ->
            let home, ws = makeHome root, Path.Combine(root, "ws")
            setManifest ws "{}"
            let port = (let l = new TcpListener(IPAddress.Loopback, 0) in l.Start(); let p = (l.LocalEndpoint :?> IPEndPoint).Port in l.Stop(); p)
            // a shell script starts its background jobs with SIGINT ignored; that is inherited, and such a server goes on, as after nohup
            let exe, first =
                match Tools.resolveExecutable "perl" with
                | Some perl -> perl, [ "-e"; "$SIG{INT} = 'DEFAULT'; exec @ARGV or die $!"; "dotnet" ]
                | None -> "dotnet", []
            use p = start exe (first @ [ toolDll; "dashboard"; "--serve"; "--port"; string port; "--target"; ws ]) [ "AI_PIPELINE_HOME", home; "AGENTIC_PIPELINE_HOME", Path.Combine(root, "state") ] ws
            try
                // at once: whoever reads the address can already stop it
                Assert.Contains($"http://localhost:{port}/", p.StandardOutput.ReadLine())
                use kill = start "kill" [ "-INT"; string p.Id ] [] ws
                kill.WaitForExit()
                Assert.True(p.WaitForExit 30_000, "still running after SIGINT")
                Assert.Equal(0, p.ExitCode)
                Assert.Contains("Stopped", p.StandardOutput.ReadToEnd())
            finally
                if not p.HasExited then p.Kill true)

[<Fact>]
let ``scripts/dashboard.ps1 calls the tool, and never a tool that calls it back`` () =
    match Tools.resolveExecutable "pwsh" with
    | None -> Console.Error.WriteLine("SKIP dashboard.ps1 test: pwsh is not installed")
    | Some pwsh ->
        withRoot (fun root ->
            let home, ws = makeHome root, Path.Combine(root, "ws")
            setManifest ws "{}"
            let script = Path.Combine(checkout (), "scripts", "dashboard.ps1")
            let env =
                [ "AGENTIC_TOOL_EXE", (Tools.resolveExecutable "dotnet").Value; "AGENTIC_TOOL_DLL", toolDll
                  "AI_PIPELINE_HOME", home; "AGENTIC_PIPELINE_HOME", Path.Combine(root, "state") ]
            let call (args: string list) (more: (string * string) list) =
                use p = start pwsh ([ "-NoProfile"; "-File"; script ] @ args) (env @ more) ws
                let err = p.StandardError.ReadToEndAsync()
                let out = p.StandardOutput.ReadToEnd()
                p.WaitForExit()
                p.ExitCode, out, err.Result
            let code, out, _ = call [ "-RepoRoot"; ws; "-Smoke" ] []
            Assert.Equal(0, code)
            Assert.Contains("SMOKE OK", out)
            let code, _, _ = call [ "-RepoRoot"; ws; "-GenerateOnly" ] []
            Assert.Equal(0, code)
            Assert.True(File.Exists(Path.Combine(ws, ".session-ui", "index.html")))
            let code, _, err = call [ "-Smoke" ] [ "REINS_DASHBOARD_SCRIPT", "1" ]
            Assert.Equal(2, code)
            Assert.Contains("older than the dashboard script", err))
