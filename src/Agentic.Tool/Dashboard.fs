module Agentic.Tool.Dashboard

// `reins dashboard` (spec 020): the hub document (HubData.fs) as JSON, as text, inside one generated page, or served
// on localhost.
//
// The dashboard itself takes no answer and starts nothing (spec 014). It writes `.session-ui/index.html` of the target
// (`--generate-only`, the default), the registry entry of `--register` and that of `--launch` (LaunchEntry.fs). The served page can ask for a window that takes one
// signed answer, and put an item off (spec 022 step 3, AnswerWindow.fs); `--open` is OpenDashboard.fs; this module only knows such requests as `Route`s.

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Agentic.Tool.PipelineHome
open Agentic.Tool.Registry

// ---------------------------------------------------------------------------
// Arguments
// ---------------------------------------------------------------------------

type DashboardOptions =
    { Target: string
      /// False when the target is only the current folder.
      TargetGiven: bool
      /// None: the address that was kept with the first passkey, else 8765.
      Port: int option
      RegisterPath: string option
      Json: bool
      Smoke: bool
      GenerateOnly: bool
      Serve: bool
      Launch: bool
      /// Spec 022 step 5a-2: bring the page up in the browser, and at which item of the queue (OpenDashboard.fs).
      Open: bool
      Item: string option
      /// Leave the terminal it was started from; what `--open` starts runs so.
      Background: bool
      Detail: string option }

/// The refusal of the removed resume flags (`--resume-run`, `--resume-input`): the dashboard does not advance runs.
let resumeRemovedMessage =
    "dashboard --resume-run/--resume-input were removed: the dashboard never resumes a run because of an argument and never gives a gate verdict of its own. "
    + "A gate is answered by the human, in the host chat with the gate word (e.g. approve or reject) or signed with a passkey on the page of reins dashboard --serve; the run is advanced by: reins step next <session>"

/// Parse `reins dashboard` arguments. Raises ArgumentException (exit 1 with the message) on a bad argument,
/// including the removed resume flags.
let parseArgs (cwd: string) (args: string list) : DashboardOptions =
    let rec parse (rest: string list) (o: DashboardOptions) =
        match rest with
        | [] -> o
        | [ ("--target" | "--port" | "--register" | "--detail") as flag ] -> raise (ArgumentException($"missing value for {flag}"))
        | "--target" :: v :: tail -> parse tail { o with Target = normalizePath v; TargetGiven = true }
        | "--port" :: v :: tail ->
            match Int32.TryParse v with
            | true, n when n > 0 && n < 65536 -> parse tail { o with Port = Some n }
            | _ -> raise (ArgumentException($"--port needs a number from 1 to 65535, got '{v}'"))
        | "--register" :: v :: tail -> parse tail { o with RegisterPath = Some(normalizePath v) }
        | "--detail" :: v :: tail -> parse tail { o with Detail = Some(normalizePath v) }
        | "--json" :: tail -> parse tail { o with Json = true }
        | "--smoke" :: tail -> parse tail { o with Smoke = true }
        | "--generate-only" :: tail -> parse tail { o with GenerateOnly = true }
        | "--serve" :: tail -> parse tail { o with Serve = true }
        | "--launch" :: tail -> parse tail { o with Launch = true }
        | "--background" :: tail -> parse tail { o with Background = true }
        | "--open" :: v :: tail when not (v.StartsWith '-') ->
            if RegularExpressions.Regex.IsMatch(v, @"\A[0-9a-fA-F]{8}\z") then parse tail { o with Open = true; Item = Some(v.ToLowerInvariant()) }
            else raise (ArgumentException($"'{HandoffRules.oneLine v}' is no item of the queue; reins queue shows them, each with its id first"))
        | "--open" :: tail -> parse tail { o with Open = true }
        | ("--resume-run" | "--resume-input") :: _ -> raise (ArgumentException(resumeRemovedMessage))
        | unknown :: _ -> raise (ArgumentException($"unknown dashboard arg: {unknown}"))
    parse
        args
        { Target = cwd
          TargetGiven = false
          Port = None
          RegisterPath = None
          Json = false
          Smoke = false
          GenerateOnly = false
          Serve = false
          Launch = false
          Open = false
          Item = None
          Background = false
          Detail = None }

// ---------------------------------------------------------------------------
// The page
// ---------------------------------------------------------------------------

/// The one place of the built page that takes data (contracts/hub-json.md, "Page data").
let dataBlock = """<script id="reins-data" type="application/json">null</script>"""

/// The built page: shipped in the package, or built in a checkout.
let findPage (home: string) : string option =
    [ Path.Combine(home, "webui", "index.html"); Path.Combine(home, "web", "dist", "index.html") ] |> List.tryFind File.Exists

/// One line, every character as it is but `<`, `>` and `&`, which could end the script element.
let private compact = JsonSerializerOptions(Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let escapeForScript (json: string) : string =
    json.Replace("<", "\\u003c").Replace(">", "\\u003e").Replace("&", "\\u0026")

/// The page with `data` in its data block. Error when the page does not hold exactly one empty block.
let embed (page: string) (data: JsonObject) : Result<string, string> =
    let at = page.IndexOf(dataBlock, StringComparison.Ordinal)
    if at < 0 || page.IndexOf(dataBlock, at + 1, StringComparison.Ordinal) >= 0 then
        Error "the page does not hold exactly one empty data block (reins-data)"
    else
        let filled = dataBlock.Replace("null", escapeForScript (data.ToJsonString compact))
        Ok(String.Concat(page.AsSpan(0, at), filled, page.AsSpan(at + dataBlock.Length)))

// ---------------------------------------------------------------------------
// report.md
// ---------------------------------------------------------------------------

let private reportLimit = 64 * 1024

/// The first 64 KB of `report.md`, cut between two characters. None when there is none, or when it is a link that
/// leads out of the session folder.
let readReport (workspace: string) (session: string) : string option =
    try
        let folder = Runs.sessionDir workspace session
        let file = Path.Combine(folder, "report.md")
        if not (File.Exists file) || not (PathSafety.isUnder (PathSafety.realPath folder) (PathSafety.realPath file)) then None
        else
            use h = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            let bytes = Array.zeroCreate<byte> (reportLimit + 1)
            let rec fill (got: int) =
                match RandomAccess.Read(h, Span<byte>(bytes, got, bytes.Length - got), int64 got) with
                | 0 -> got
                | n -> if got + n = bytes.Length then got + n else fill (got + n)
            let got = fill 0
            let rec boundary (n: int) = if n > 0 && (bytes[n] &&& 0xC0uy) = 0x80uy then boundary (n - 1) else n
            let length = if got > reportLimit then boundary reportLimit else got
            Some(Encoding.UTF8.GetString(bytes, 0, length).TrimStart('\uFEFF'))
    with _ ->
        None

let private str (o: JsonObject) (key: string) : string =
    match o[key] with
    | null -> ""
    | v -> v.ToString()

let private items (o: JsonObject) (key: string) : JsonObject list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonObject as x -> Some x | _ -> None) |> Seq.toList
    | _ -> []

let private list (o: JsonObject) (key: string) : string list =
    match o[key] with
    | :? JsonArray as a -> a |> Seq.map string |> Seq.toList
    | _ -> []

/// The folder every session in the document lies in (the workspace, or its session copy), by workspace id and session name.
let private sessionsOf (hub: JsonObject) : Map<string * string, string> =
    [ for w in items hub "workspaces" do
          for s in items w "sessions" do
              yield (str w "id", str s "session"), (match str s "copy" with "" -> str w "path" | copy -> copy) ]
    |> Map.ofList

/// `{ hub, reports }`: what the generated page holds.
let snapshotOf (hub: JsonObject) : JsonObject =
    let reports = JsonObject()
    for KeyValue((workspace, session), path) in sessionsOf hub do
        readReport path session |> Option.iter (fun t -> reports[$"{workspace}/{session}"] <- JsonValue.Create t)
    let o = JsonObject()
    o["hub"] <- hub
    o["reports"] <- reports
    o

// ---------------------------------------------------------------------------
// Server
//
// HTTP/1.1 over a plain TcpListener on the loopback address. HttpListener was not taken: on Windows it goes through
// http.sys, which may ask for admin rights to bind 127.0.0.1 and answers a foreign `Host` itself.
// ---------------------------------------------------------------------------

/// The policy of the page's own meta tag (web/plugins/singleFile.ts), and `frame-ancestors`, which only a header can say.
let contentSecurityPolicy =
    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'"

/// `Allow`: the methods of a path that was asked with another one.
type private Answer = { Status: int; ContentType: string; Body: byte[]; Allow: string }

let private answer (status: int) (contentType: string) (body: string) : Answer =
    { Status = status; ContentType = contentType + "; charset=utf-8"; Body = Encoding.UTF8.GetBytes body; Allow = "GET, HEAD" }

/// Spec 022: a program that had this port before may have left a service worker in the browser, and that shows its own page at
/// our address. The browser asks the server for a newer script when such a page is opened, past the worker, with the header
/// `Service-Worker: script`. It gets this one: it takes over, takes itself away and loads the open pages from here. With a new
/// query, or the same address with a `#` in it would not be loaded again. We have no worker of our own.
let private workerThatLeaves =
    "self.addEventListener('install', () => self.skipWaiting())\n"
    + "self.addEventListener('activate', (e) => e.waitUntil((async () => {\n"
    + "  await self.clients.claim()\n"
    + "  await self.registration.unregister()\n"
    + "  for (const c of await self.clients.matchAll({ type: 'window' })) await c.navigate('/?again=' + Date.now() + new URL(c.url).hash).catch(() => {})\n"
    + "})()))\n"

let private plain (status: int) (body: string) : Answer = answer status "text/plain" (body + "\n")

let private reasonOf (status: int) : string =
    match status with
    | 200 -> "OK"
    | 400 -> "Bad Request"
    | 403 -> "Forbidden"
    | 404 -> "Not Found"
    | 405 -> "Method Not Allowed"
    | 409 -> "Conflict"
    | 413 -> "Content Too Large"
    | 431 -> "Request Header Fields Too Large"
    | _ -> "Internal Server Error"

let private maxHead = 16 * 1024

/// The longest is an answer to a review: 20,000 characters.
let private maxBody = 64 * 1024

/// Everything up to the empty line, and what came after it; Error 431 when it is too long, None when the client is gone.
let private readHead (stream: NetworkStream) (ct: CancellationToken) : Task<Result<string * byte[], int> option> =
    task {
        let buffer = Array.zeroCreate<byte> maxHead
        let mutable got = 0
        let mutable result: Result<string * byte[], int> option voption = ValueNone
        while result.IsNone do
            let! n = stream.ReadAsync(buffer.AsMemory(got), ct)
            got <- got + n
            let text = Encoding.Latin1.GetString(buffer, 0, got)
            let fin = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)
            if fin >= 0 then result <- ValueSome(Some(Ok(text.Substring(0, fin), buffer[fin + 4 .. got - 1])))
            elif n = 0 then result <- ValueSome None
            elif got = buffer.Length then result <- ValueSome(Some(Error 431))
        return result.Value
    }

/// The rest of the body of `length` bytes; None when the client is gone.
let private readBody (stream: NetworkStream) (first: byte[]) (length: int) (ct: CancellationToken) : Task<byte[] option> =
    task {
        let body = Array.zeroCreate<byte> length
        let mutable got = min first.Length length
        Array.blit first 0 body 0 got
        let mutable more = true
        while more && got < length do
            let! n = stream.ReadAsync(body.AsMemory(got), ct)
            got <- got + n
            more <- n > 0
        return if got = length then Some body else None
    }

type private Request =
    { Method: string
      Path: string
      Query: Map<string, string>
      /// By name in lower case; a header that came twice has two values.
      Headers: Map<string, string list> }

    /// The value of a header that came once.
    member r.One(name: string) : string option = match r.Headers.TryFind name with Some [ v ] -> Some v | _ -> None

let private parseRequest (head: string) : Request option =
    let lines = head.Split("\r\n")
    match lines[0].Split(' ') with
    | [| verb; target; version |] when version.StartsWith("HTTP/1.", StringComparison.Ordinal) && target.StartsWith '/' ->
        let headers =
            lines
            |> Array.skip 1
            |> Array.choose (fun l -> match l.IndexOf ':' with i when i > 0 -> Some(l.Substring(0, i).ToLowerInvariant(), l.Substring(i + 1).Trim()) | _ -> None)
            |> Array.groupBy fst
            |> Array.map (fun (name, values) -> name, [ for _, v in values -> v ])
        let path, query =
            match target.IndexOf '?' with
            | -1 -> target, ""
            | i -> target.Substring(0, i), target.Substring(i + 1)
        let decode (s: string) = Uri.UnescapeDataString(s.Replace('+', ' '))
        let pairs =
            query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun p -> match p.IndexOf '=' with -1 -> decode p, "" | i -> decode (p.Substring(0, i)), decode (p.Substring(i + 1)))
        Some { Method = verb; Path = path; Query = Map.ofArray pairs; Headers = Map.ofArray headers }
    | _ -> None

type Asked =
    { Query: Map<string, string>
      /// Empty for a GET.
      Body: JsonObject
      /// The address of the page that asks; "" for a GET.
      From: string
      /// The folder a session works in, by the id of its workspace and its name; None: the hub knows no such session.
      FolderOf: string -> string -> string option }

/// What a server answers beside the page and the hub.
type Route =
    { Path: string
      /// `GET` (and HEAD) | `POST`
      Method: string
      /// Only at `localhost`: a passkey cannot belong to an IP address.
      AtLocalhost: bool
      /// Error: the status and why.
      Answer: Asked -> Result<JsonObject, int * string> }

/// The request that `reins key` puts on the desk, for the page it serves.
let deskRoutes (desk: KeyDesk.Desk) : Route list =
    [ { Path = "/api/key"; Method = "GET"; AtLocalhost = true; Answer = fun _ -> Ok(desk.Shown()) }
      { Path = "/api/key"; Method = "POST"; AtLocalhost = true; Answer = fun a -> desk.HandOver a.Body |> Result.map (fun () -> JsonObject()) |> Result.mapError (fun why -> 409, why) } ]

type private Current = { Json: byte[]; Sessions: Map<string * string, string> }

/// One running call of `make` for everyone who asks while it runs; the next `Get` after it ended starts a new one.
type SharedRead<'T>(make: unit -> 'T) =
    let gate = obj ()
    let mutable running: Task<'T> option = None

    member _.Get() : Task<'T> =
        lock gate (fun () ->
            match running with
            | Some t when not t.IsCompleted -> t
            | _ ->
                let t = Task.Run make
                running <- Some t
                t)

/// FR-020 of spec 022: `localhost` is 127.0.0.1 and ::1, and a browser may take either. With one of them another program can
/// take the other on the same port and show its own page at the true address. So the port is held on both, or not at all.
/// Without IPv6 on this computer there is no ::1 that anybody could take, and 127.0.0.1 is enough: Ok with a note.
/// `listen` starts one listener (tests replace it).
let listenBoth (listen: IPAddress -> int -> TcpListener) (port: int) : Result<TcpListener list * string option, string> =
    let start (address: IPAddress) (port: int) = try Ok(listen address port) with :? SocketException as ex -> Error ex
    let failed (address: string) (port: int) (ex: SocketException) =
        if ex.SocketErrorCode = SocketError.AddressAlreadyInUse then
            Error $"port {port} on {address} is already in use; stop the other program or choose another port with --port N"
        else Error $"cannot listen on {address}, port {port}: {ex.Message}; choose another port with --port N"
    let rec take (tries: int) =
        match start IPAddress.Loopback port with
        | Error ex -> failed "127.0.0.1" port ex
        | Ok v4 ->
            let taken = (v4.LocalEndpoint :?> IPEndPoint).Port
            match start IPAddress.IPv6Loopback taken with
            | Ok v6 -> Ok([ v4; v6 ], None)
            | Error ex when List.contains ex.SocketErrorCode [ SocketError.AddressFamilyNotSupported; SocketError.ProtocolFamilyNotSupported; SocketError.ProtocolNotSupported; SocketError.AddressNotAvailable ] ->
                Ok([ v4 ], Some "This computer has no IPv6, so the page is on 127.0.0.1 only; no other program can take localhost over ::1 either.")
            | Error ex ->
                v4.Stop()
                if port = 0 && tries > 0 then take (tries - 1) else failed "::1" taken ex
    take 20

let private listenOn (address: IPAddress) (port: int) : TcpListener =
    let listener = new TcpListener(address, port)
    try
        if OperatingSystem.IsWindows() then listener.ExclusiveAddressUse <- true // else another program could take the same port
        listener.Start()
        listener
    with _ ->
        listener.Dispose()
        reraise ()

/// A running server of the page. `build` gives the hub document, None where there is none; parallel requests share one call of it.
/// Without `routes` it only reads.
type Server private (listeners: TcpListener list, notice: string option, page: string, build: (unit -> JsonObject) option, routes: Route list) =
    let port = (listeners.Head.LocalEndpoint :?> IPEndPoint).Port
    let stopping = new CancellationTokenSource()
    let mutable last: Current option = None

    let shared =
        SharedRead(fun () ->
            let hub = match build with Some build -> build () | None -> JsonObject()
            let c = { Json = Encoding.UTF8.GetBytes(hub.ToJsonString compact); Sessions = sessionsOf hub }
            last <- Some c
            c)

    let current () = shared.Get()

    /// Both names are only looked up in the document, never used as a path of their own.
    let folderOf (workspace: string) (session: string) : Task<string option> =
        task {
            match last with
            | Some c when c.Sessions.ContainsKey((workspace, session)) -> return c.Sessions.TryFind((workspace, session))
            | _ ->
                let! c = current ()
                return c.Sessions.TryFind((workspace, session))
        }

    /// `host` as a browser names this server; the port 80 is left out.
    let own (host: string) = if port = 80 then [ $"{host}:80"; host ] else [ $"{host}:{port}" ]
    let isOwn (host: string) (value: string) = own host |> List.exists (fun x -> x.Equals(value, StringComparison.OrdinalIgnoreCase))
    let isOwnPage (host: string) (origin: string) = own host |> List.exists (fun x -> "http://" + x = origin)

    let atRoute (here: Route list) (r: Request) (body: byte[]) : Task<Answer> =
        let wanted = if r.Method = "HEAD" then "GET" else r.Method
        let run (route: Route) (o: JsonObject) =
            Task.Run(fun () ->
                match route.Answer { Query = r.Query; Body = o; From = (if wanted = "POST" then defaultArg (r.One "origin") "" else ""); FolderOf = fun w s -> (folderOf w s).Result } with
                | Ok o -> answer 200 "application/json" (o.ToJsonString compact)
                | Error(status, why) -> plain status why)
        match here |> List.tryFind (fun x -> x.Method = wanted) with
        | None -> Task.FromResult { plain 405 "This path does not take this method." with Allow = String.Join(", ", [ for x in here do if x.Method = "GET" then yield! [ "GET"; "HEAD" ] else yield x.Method ]) }
        | Some x when x.AtLocalhost && not (r.One "host" |> Option.exists (isOwn "localhost")) ->
            Task.FromResult(plain 403 $"Open the page at {Keys.origin port}: a passkey cannot belong to an IP address.")
        | Some x when wanted = "GET" -> run x (JsonObject())
        // a page always sends its origin with a POST, so one without it is no page
        | Some x when not (r.One "origin" |> Option.exists (fun o -> isOwnPage "localhost" o || (not x.AtLocalhost && isOwnPage "127.0.0.1" o))) ->
            Task.FromResult(plain 403 "Only the page of this server may do this.")
        | Some _ when not (r.One "content-type" |> Option.exists (fun t -> t = "application/json" || t.StartsWith("application/json;", StringComparison.Ordinal))) ->
            Task.FromResult(plain 403 "The content type must be application/json.")
        | Some x ->
            // the parser reads a text only when it is asked for: one that is none (half of a sign) must fail here, not in a route
            let rec readAll (n: JsonNode | null) =
                match n with
                | :? JsonObject as o -> for KeyValue(_, x) in o do readAll x
                | :? JsonArray as a -> for x in a do readAll x
                | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>() |> ignore
                | _ -> ()
            let read () =
                match JsonNode.Parse(ReadOnlySpan<byte> body, documentOptions = JsonDocumentOptions(AllowDuplicateProperties = false)) with
                | :? JsonObject as o -> readAll o; Some o
                | _ -> None
            match (try read () with :? JsonException | :? InvalidOperationException -> None) with
            | None -> Task.FromResult(plain 400 "The body is no JSON object.")
            | Some o -> run x o

    let respond (r: Request) (body: byte[]) : Task<Answer> =
        task {
            let here = routes |> List.filter (fun x -> x.Path = r.Path)
            if not (r.One "host" |> Option.exists (fun h -> isOwn "127.0.0.1" h || isOwn "localhost" h)) then
                return plain 403 "This server answers only on its own address."
            elif r.Headers.ContainsKey "origin" && not (r.One "origin" |> Option.exists (fun o -> isOwnPage "127.0.0.1" o || isOwnPage "localhost" o)) then
                return plain 403 "This server answers only to its own page."
            elif r.One "service-worker" = Some "script" then return answer 200 "text/javascript" workerThatLeaves
            elif not here.IsEmpty then return! atRoute here r body
            elif r.Method <> "GET" && r.Method <> "HEAD" then return plain 405 "Only GET and HEAD are answered here."
            else
                match r.Path with
                | "/" -> return answer 200 "text/html" page
                | "/api/hub" when build.IsSome ->
                    let! c = current ()
                    return { answer 200 "application/json" "" with Body = c.Json }
                | "/api/report" ->
                    match r.Query.TryFind "workspace", r.Query.TryFind "session" with
                    | Some w, Some s ->
                        let! folder = folderOf w s
                        match folder |> Option.bind (fun path -> readReport path s) with
                        | Some text -> return answer 200 "text/plain" text
                        | None -> return plain 404 "No such report."
                    | _ -> return plain 404 "No such report."
                | _ -> return plain 404 "Not found."
        }

    let send (stream: NetworkStream) (withBody: bool) (a: Answer) (ct: CancellationToken) : Task =
        task {
            let head =
                [ $"HTTP/1.1 {a.Status} {reasonOf a.Status}"
                  $"Content-Type: {a.ContentType}"
                  $"Content-Length: {a.Body.Length}"
                  "Cache-Control: no-store"
                  $"Content-Security-Policy: {contentSecurityPolicy}"
                  "X-Content-Type-Options: nosniff"
                  "X-Frame-Options: DENY"
                  "Referrer-Policy: no-referrer"
                  "Cross-Origin-Resource-Policy: same-origin"
                  // a window for an answer and the page that asked for it cannot reach into each other
                  "Cross-Origin-Opener-Policy: same-origin"
                  if a.Status = 405 then $"Allow: {a.Allow}"
                  // our only script; else a worker for the whole address whose script lay in a folder keeps the old one
                  if a.ContentType.StartsWith("text/javascript", StringComparison.Ordinal) then "Service-Worker-Allowed: /"
                  "Connection: close" ]
            let headBytes = Encoding.Latin1.GetBytes(String.Join("\r\n", head) + "\r\n\r\n")
            do! stream.WriteAsync(ReadOnlyMemory(if withBody then Array.append headBytes a.Body else headBytes), ct)
        }

    let serve (client: TcpClient) : Task =
        task {
            use client = client
            try
                client.NoDelay <- true
                let stream = client.GetStream()
                use reading = CancellationTokenSource.CreateLinkedTokenSource stopping.Token
                reading.CancelAfter 10_000 // a client that connects and says nothing
                let! head = readHead stream reading.Token
                match head with
                | None -> ()
                | Some head ->
                    let request = match head with Ok(h, _) -> parseRequest h | Error _ -> None
                    let length = request |> Option.bind (fun r -> r.One "content-length") |> Option.map Int32.TryParse
                    let! a =
                        task {
                            match head, request with
                            | Error status, _ -> return plain status "The request is too long."
                            | _, None -> return plain 400 "The request cannot be read."
                            | Ok(_, first), Some r ->
                                try
                                    match length with
                                    | Some(true, n) when n > maxBody && r.Method = "POST" -> return plain 413 "The request is too long."
                                    | Some(true, n) when n > 0 && r.Method = "POST" ->
                                        match! readBody stream first n reading.Token with
                                        | Some body -> return! respond r body
                                        | None -> return plain 400 "The request ended early."
                                    | _ -> return! respond r [||]
                                with ex ->
                                    return plain 500 $"The dashboard failed: {ex.Message}"
                        }
                    use writing = CancellationTokenSource.CreateLinkedTokenSource stopping.Token
                    writing.CancelAfter 30_000
                    do! send stream (request |> Option.forall (fun r -> r.Method <> "HEAD")) a writing.Token
                    client.Client.Shutdown SocketShutdown.Send
                    if a.Status >= 400 then
                        // read what is left of the request: closing before would reset the connection and lose the answer
                        use rest = new CancellationTokenSource(500)
                        let buffer = Array.zeroCreate<byte> 4096
                        let mutable more = true
                        while more do
                            let! n = stream.ReadAsync(buffer.AsMemory(), rest.Token)
                            more <- n > 0
            with _ ->
                () // the client went away; nobody is left to tell
        }

    let accept (listener: TcpListener) : Task =
        task {
            while not stopping.IsCancellationRequested do
                try
                    let! client = listener.AcceptTcpClientAsync stopping.Token
                    serve client |> ignore
                with
                | :? OperationCanceledException -> ()
                | _ -> do! Task.Delay 50 // out of handles, or a client gone before it was accepted
        }

    member _.Port = port
    member _.Url = $"http://localhost:{port}/"
    /// What the human should know about the addresses, when it is not as usual.
    member _.Notice = notice

    member _.Stop() =
        stopping.Cancel()
        for l in listeners do l.Stop()

    /// Holds 127.0.0.1 and ::1. Error with the reason when the port cannot be had; port 0 takes a free one.
    static member StartWith(port: int, page: string, build: (unit -> JsonObject) option, routes: Route list) : Result<Server, string> =
        listenBoth listenOn port
        |> Result.map (fun (listeners, notice) ->
            let server = Server(listeners, notice, page, build, routes)
            server.Run()
            server)

    static member Start(port: int, page: string, build: unit -> JsonObject) : Result<Server, string> = Server.StartWith(port, page, Some build, [])

    /// On a port that no program can foresee, above those a browser refuses. The system would give them out in turn on some
    /// computers.
    static member StartAnywhere(page: string, build: (unit -> JsonObject) option, routes: Route list) : Result<Server, string> =
        let rec start (tries: int) =
            match Server.StartWith(Security.Cryptography.RandomNumberGenerator.GetInt32(20_000, 65_536), page, build, routes) with
            | Error _ when tries > 0 -> start (tries - 1) // taken by another program
            | r -> r
        start 20

    member private _.Run() = for l in listeners do accept l |> ignore

// ---------------------------------------------------------------------------
// Text
// ---------------------------------------------------------------------------

let private orDash (s: string) = if s = "" then "—" else s
let private label (status: string) = match status with "" | "none" -> "—" | s -> s.Replace('_', ' ')
let private csvOf (o: JsonObject) (key: string) = String.Join(",", list o key)
let private skillsOf (w: JsonObject) = match w["skills"] with :? JsonObject as s -> csvOf s "shared" | _ -> ""
let private constitutionOf (w: JsonObject) = if str w "constitution" = "true" then "present" else "not set"

/// What the old hub called the status of a row: why it cannot be read, else the rollup.
let private stateOf (w: JsonObject) = match str w "availability" with "ok" -> str w "status" | why -> why

/// `<session>: <status> · <open cards>` of the newest session with run data.
let private runLine (w: JsonObject) : string =
    match items w "sessions" |> List.tryFind (fun s -> str s "status" <> "none") with
    | None -> "—"
    | Some s ->
        let cards = items s "current" |> List.map (fun c -> match str c "role" with "" -> str c "key" | role -> str c "key" + $" ({role})")
        let open' = if cards.IsEmpty then "" else " · " + String.Join(", ", cards)
        $"""{str s "session"}: {label (str s "status")}{open'}"""

let private workflowLine (w: JsonObject) : string option =
    items w "sessions"
    |> List.tryFind (fun s -> str s "engine_run_id" <> "")
    |> Option.map (fun s -> $"""{str s "workflow_id"} run={str s "engine_run_id"} status={str s "twin_status"} session={str s "session"}""")

let private repoLine (r: JsonObject) : string =
    let git =
        match r["git"] with
        | :? JsonObject as g ->
            let branch = match str g "branch" with "" -> "(detached)" | b -> b
            $"""{branch} {str g "head"}, {str g "changed_files"} changed file(s)"""
        | _ -> "git state unknown"
    $"""{str r "id"} ({str r "path"}): {str r "status"}, {git}"""

/// `--smoke`: one row per workspace; an install that is a repo of another workspace is shown inside it (FR-005).
let writeSmoke (out: TextWriter) (hub: JsonObject) : unit =
    let all = items hub "workspaces"
    let byId = all |> List.map (fun w -> str w "id", w) |> Map.ofList
    let inside = all |> List.collect (fun w -> items w "repos") |> List.map (fun r -> str r "own_install") |> List.filter (fun i -> i <> "") |> Set.ofList
    let rec row (indent: string) (note: string) (w: JsonObject) =
        out.WriteLine $"""{indent}- {str w "path"}{note} | {stateOf w} | skills={skillsOf w} | stack={csvOf w "packs"} | constitution={constitutionOf w} | spec_kit={orDash (str w "spec_kit")}"""
        workflowLine w |> Option.iter (fun l -> out.WriteLine $"{indent}  workflow: {l}")
        out.WriteLine $"{indent}  run: {runLine w}"
        out.WriteLine $"""{indent}  sessions: {(items w "sessions").Length}"""
        for p in list w "problems" do out.WriteLine $"{indent}  problem: {p}"
        for r in items w "repos" do
            if str r "id" <> HubData.selfRepo then out.WriteLine $"{indent}  repo: {repoLine r}"
            for p in list r "problems" do out.WriteLine $"{indent}  problem: {p}"
            match byId.TryFind(str r "own_install") with
            | Some own -> row (indent + "    ") " (its own install)" own
            | None -> ()
    out.WriteLine $"""Registry: {str hub "registry_path"}"""
    for p in list hub "problems" do out.WriteLine $"problem: {p}"
    out.WriteLine $"Workspaces: {all.Length}"
    for w in all do
        if not (inside.Contains(str w "id")) then row "" "" w

/// `--detail`: one workspace.
let writeDetail (out: TextWriter) (w: JsonObject) : unit =
    let line (name: string) (value: string) = out.WriteLine((name + ":").PadRight 14 + value)
    let sessions = items w "sessions"
    out.WriteLine "=== Workspace detail ==="
    line "path" (str w "path")
    line "name" (str w "name")
    line "status" (stateOf w)
    line "managed" (string (match str w "availability" with "ok" | "manifest_error" -> true | _ -> false))
    line "spec_kit" (str w "spec_kit")
    line "constitution" (constitutionOf w)
    line "host" (csvOf w "host")
    line "tracker" (str w "tracker")
    line "stack" (csvOf w "packs")
    line "agents" (csvOf w "agents")
    line "skills" (skillsOf w)
    if str w "vision" <> "" then line "vision" (str w "vision")
    for r in items w "repos" do line "repo" (repoLine r)
    line "workflow" (workflowLine w |> Option.defaultValue "—")
    line "run" (runLine w)
    line "sessions" (string sessions.Length)
    for s in sessions do
        let twin = if str s "engine_run_id" = "" then "—" else $"""{str s "workflow_id"}/{str s "engine_run_id"}({str s "twin_status"})"""
        let state = match str s "status", str s "session_status" with ("" | "none"), old when old <> "" -> $"— (legacy: {old})" | st, _ -> label st
        out.WriteLine $"""  - {str s "session"}  run={state}  twin={twin}"""
    for p in list w "problems" @ (items w "repos" |> List.collect (fun r -> list r "problems")) do line "problem" p
    line "next" "read-only view; a gate is answered by the human in the host chat; a run advances with: reins step next <session>"

// ---------------------------------------------------------------------------
// Command
// ---------------------------------------------------------------------------

/// What `run` takes from its surroundings; tests replace it.
type Surroundings =
    { Out: TextWriter
      Err: TextWriter
      Probes: HubData.Probes
      /// What the served page can ask for: made of the page and the hub, with how to end it before the server stops. That gets
      /// the way to tell the human why the end takes a moment.
      Asks: (string -> (unit -> JsonObject) -> Route list * ((string -> unit) -> unit)) option
      /// Blocks while the server runs; calls the second argument, which says the address, as soon as it can be stopped, and the
      /// third, which ends everything, when it is to stop.
      Wait: Server -> (unit -> unit) -> (unit -> unit) -> unit }

/// Until Ctrl+C or a termination signal. The first one ends the dashboard in order; the next one ends the process, as it does
/// where nobody listens.
let private untilStopped (_: Server) (announce: unit -> unit) (finish: unit -> unit) : unit =
    use stop = new ManualResetEventSlim()
    let onSignal (c: Runtime.InteropServices.PosixSignalContext) =
        if not stop.IsSet then
            c.Cancel <- true
            stop.Set()
    use _int = Runtime.InteropServices.PosixSignalRegistration.Create(Runtime.InteropServices.PosixSignal.SIGINT, onSignal)
    use _term = Runtime.InteropServices.PosixSignalRegistration.Create(Runtime.InteropServices.PosixSignal.SIGTERM, onSignal)
    announce ()
    stop.Wait()
    finish ()

let versionOf (home: string) : string =
    let file = Path.Combine(home, "VERSION")
    if File.Exists file then File.ReadAllText(file).Trim() else "unknown"

/// The drafts of the human belong to the address, so it stays the same one.
let portOf (opts: DashboardOptions) : int =
    opts.Port |> Option.orElse (match Keys.read () with Ok s -> s.Port | Error _ -> None) |> Option.defaultValue Keys.defaultPort

let program = "reins dashboard"
let aboutPath = "/api/about"

/// What a dashboard says of itself, for `--open` (spec 022 step 5a-2). Any program can say the same, so it proves nothing.
let private about (home: string) : Route =
    let version, registry = versionOf home, registryPath ()
    { Path = aboutPath; Method = "GET"; AtLocalhost = false
      Answer =
        fun _ ->
            let o = JsonObject()
            for name, value in [ "program", program; "tool_version", version; "registry_path", registry ] do o[name] <- JsonValue.Create value
            Ok o }

module private Native =
    [<System.Runtime.InteropServices.DllImport("libc", EntryPoint = "setsid", SetLastError = true)>]
    extern int setsid()

/// A session copy stands for its workspace (spec 021, FR-028).
let ofWorkspace (folder: string) : string = Repos.workspaceOfCopy folder |> Option.map Registry.normalizePath |> Option.defaultValue folder

/// A target that is not registered is shown too; the current folder only when it has an install, or when the registry is empty.
let private shows (opts: DashboardOptions) (entries: WorkspaceEntry list) : bool = opts.TargetGiven || entries.IsEmpty || File.Exists(Repos.manifestPath opts.Target)

let countsTarget (opts: DashboardOptions) : bool = shows opts (match tryLoad () with Ok reg -> reg.Workspaces | Error _ -> [])

/// The registry and the target as input of the document.
let inputOf (opts: DashboardOptions) (home: string) : HubData.Input =
    let entries, problems =
        match tryLoad () with
        | Ok reg -> reg.Workspaces, []
        | Error e -> [], [ $"the registry {registryPath ()} cannot be read: {e}" ]
    let target = if shows opts entries then [ opts.Target ] else []
    let known (p: string) = entries |> List.exists (fun e -> String.Equals(e.Path, Registry.normalizePath p, StringComparison.OrdinalIgnoreCase))
    { ToolVersion = versionOf home
      RegistryPath = registryPath ()
      Entries = entries
      Keys = Keys.read ()
      Unregistered = target @ Option.toList opts.Detail |> List.map ofWorkspace |> List.filter (known >> not)
      Problems = problems }

let runWith (at: Surroundings) (opts: DashboardOptions) (home: string) : int =
    let reader = HubData.Reader at.Probes
    let hub () = reader.Build(inputOf opts home)
    let withPage (f: string -> int) : int =
        match findPage home with
        | Some file -> f (File.ReadAllText file)
        | None ->
            at.Err.WriteLine
                $"""ERROR the dashboard page is not built: neither {Path.Combine(home, "webui", "index.html")} nor {Path.Combine(home, "web", "dist", "index.html")} exists. Build it in the checkout with: cd web && npm ci && npm run build"""
            2
    let generate () =
        withPage (fun page ->
            match embed page (snapshotOf (hub ())) with
            | Error e ->
                at.Err.WriteLine $"ERROR {e}; build it again with: cd web && npm run build"
                2
            | Ok html ->
                let file = Path.Combine(opts.Target, ".session-ui", "index.html")
                PathSafety.withRoot opts.Target (fun () ->
                    PathSafety.SafeDir.CreateDirectory(Path.Combine(opts.Target, ".session-ui")) |> ignore
                    PathSafety.SafeFile.WriteAllText(file, html))
                at.Out.WriteLine $"Wrote {file}"
                if not opts.GenerateOnly then at.Out.WriteLine "Open it in a browser, or run: reins dashboard --serve (a page that refreshes itself)"
                0)
    let serve () =
        withPage (fun page ->
            let routes, endAsks = match at.Asks with Some f -> f page hub | None -> [], ignore
            let say (text: string) =
                at.Out.WriteLine text
                at.Out.Flush()
            // away from the terminal and the group of the program that started it; it stays where it leads a group itself
            if opts.Background && not (OperatingSystem.IsWindows()) then (try Native.setsid () |> ignore with _ -> ())
            match Server.StartWith(portOf opts, page, Some hub, about home :: routes) with
            | Error e ->
                endAsks ignore
                at.Err.WriteLine $"ERROR {e}"
                1
            | Ok server ->
                let announce () =
                    server.Notice |> Option.iter at.Out.WriteLine
                    at.Out.WriteLine $"Serving the dashboard on {server.Url} (Ctrl+C to stop)"
                    at.Out.Flush()
                let mutable ended = false
                let finish () =
                    if not ended then
                        ended <- true
                        endAsks say
                        server.Stop()
                try at.Wait server announce finish
                finally finish ()
                at.Out.WriteLine "Stopped"
                0)
    let launch () =
        match Repos.workspaceOfCopy opts.Target with
        | Some main ->
            at.Err.WriteLine $"ERROR {opts.Target} is a session copy of the workspace {main}; put the entry there: reins dashboard --launch --target {main}"
            1
        | None when not (File.Exists(Repos.manifestPath opts.Target)) ->
            at.Err.WriteLine $"ERROR no workspace of reins in {opts.Target}; run it in the folder of the workspace, or name that with --target"
            1
        | None ->
            let file, outcome = LaunchEntry.add opts.Target
            let use' = "In the desktop app of Claude, in a session of this folder: Dev servers in the browser pane starts it and opens the page."
            let git = "Git shares this file with the others of the project once it is committed. To keep it to yourself, add the line .claude/launch.json to .git/info/exclude before that."
            match outcome with
            | LaunchEntry.Made ->
                for line in [ $"Wrote {file} with the entry \"reins dashboard\"."; use'; "\"autoVerify\" is false in it, so that Claude does not start a server and look at its page by itself after an edit."; git ] do at.Out.WriteLine line
                0
            | LaunchEntry.Added autoVerify ->
                for line in [ $"Added the entry \"reins dashboard\" to {file}; nothing else in it changed."; use' ] do at.Out.WriteLine line
                if autoVerify then at.Out.WriteLine "\"autoVerify\" is on in it, or not named, which is the same: Claude may start a server and look at its page after an edit. \"autoVerify\": false ends that."
                at.Out.WriteLine git
                0
            | LaunchEntry.There name ->
                at.Out.WriteLine $"The dashboard is there already, as \"{name}\" in {file}. Nothing was written."
                at.Out.WriteLine use'
                0
            | LaunchEntry.NotWritten why ->
                at.Err.WriteLine $"ERROR {file}: {why}; nothing was written. To add the entry by hand, put this into the list \"configurations\":"
                at.Out.WriteLine(LaunchEntry.entry "")
                1
    let missing = [ Some opts.Target; opts.Detail ] |> List.choose id |> List.tryFind (fun d -> not (Directory.Exists d))
    match opts.RegisterPath, missing with
    | Some p, _ when (Repos.workspaceOfCopy p).IsSome ->
        at.Err.WriteLine $"ERROR {p} is a session copy of the workspace {(Repos.workspaceOfCopy p).Value}; its sessions are shown there, so register that folder"
        1
    | Some p, _ ->
        register p "manual" None |> ignore
        at.Out.WriteLine $"OK registered workspace: {p}"
        at.Out.WriteLine $"  registry: {registryPath ()}"
        0
    | None, Some dir ->
        at.Err.WriteLine $"ERROR no such folder: {dir}"
        1
    | None, None ->
        if opts.Launch then launch ()
        elif opts.Json then
            at.Out.Write((hub ()).ToJsonString(jsonOptions).Replace("\r\n", "\n") + "\n")
            0
        elif opts.Detail.IsNone then
            if opts.Smoke then
                writeSmoke at.Out (hub ())
                at.Out.WriteLine "SMOKE OK"
                0
            elif opts.Serve then serve ()
            else generate ()
        else
            let id = HubData.workspaceId (ofWorkspace opts.Detail.Value)
            items (hub ()) "workspaces" |> List.filter (fun w -> str w "id" = id) |> List.iter (writeDetail at.Out)
            if opts.Smoke then
                at.Out.WriteLine "DETAIL SMOKE OK"
                0
            elif opts.Serve then serve ()
            elif opts.GenerateOnly then generate ()
            else 0

let run (asks: string -> (unit -> JsonObject) -> Route list * ((string -> unit) -> unit)) (opts: DashboardOptions) (pipelineHome: string) : int =
    runWith { Out = Console.Out; Err = Console.Error; Probes = HubData.systemProbes (); Asks = Some asks; Wait = untilStopped } opts pipelineHome
