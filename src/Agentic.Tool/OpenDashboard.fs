module Agentic.Tool.OpenDashboard

// `reins dashboard --open [ITEM]` (spec 022 step 5a-2): the dashboard in the browser of the human. One that runs is used, else one is
// started that goes on by itself. It opens its own address only: `http://localhost:<port>/` with the page of the item.

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text.Json
open System.Text.Json.Nodes

// ---------------------------------------------------------------------------
// Who answers there
// ---------------------------------------------------------------------------

type Seen =
    | Nobody
    /// It says that it is the dashboard of this user, of this version. Any program can say so: this is no proof.
    | Ours of version: string
    | Other of why: string

let private ask (address: IPAddress) (port: int) : Seen =
    use handler = new SocketsHttpHandler(UseProxy = false, AllowAutoRedirect = false)
    use client = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 10.0, MaxResponseContentBufferSize = 65_536L)
    use request = new HttpRequestMessage(HttpMethod.Get, UriBuilder("http", string address, port, Dashboard.aboutPath).Uri)
    request.Headers.Host <- $"localhost:{port}"
    let silent = Other "it does not say that it is a dashboard of reins"
    try
        use answer = client.Send request
        use body = answer.Content.ReadAsStream()
        match JsonNode.Parse body with
        | :? JsonObject as o when Queue.str o "program" = Dashboard.program && Queue.str o "registry_path" <> "" ->
            if Queue.str o "registry_path" = Registry.registryPath () then Ours(Queue.str o "tool_version")
            else Other $"""it is a dashboard of reins with another list of workspaces, {Queue.str o "registry_path"}"""
        | _ -> silent
    with
    | :? HttpRequestException as ex ->
        match ex.InnerException with
        | :? SocketException as s when
            List.contains s.SocketErrorCode
                [ SocketError.ConnectionRefused; SocketError.AddressNotAvailable; SocketError.AddressFamilyNotSupported; SocketError.ProtocolFamilyNotSupported
                  SocketError.ProtocolNotSupported; SocketError.NetworkUnreachable; SocketError.HostUnreachable ] -> Nobody
        | _ -> silent
    | :? OperationCanceledException -> Other "it does not answer"
    | :? JsonException | :? IOException | :? InvalidOperationException -> silent

/// Both addresses, since a browser may take either for `localhost`.
let look (port: int) : Seen =
    match ask IPAddress.Loopback port, ask IPAddress.IPv6Loopback port with
    | (Other _ as other), _ | _, (Other _ as other) -> other
    | Nobody, seen | seen, _ -> seen

// ---------------------------------------------------------------------------
// The page of an item
// ---------------------------------------------------------------------------

/// Where an item is read and answered, as the page links it (`answerRoute` in web/src/ui/shared.tsx), else its session.
let pageOf (hub: JsonObject) (id: string) : Result<string, string> =
    let e (s: string) = Uri.EscapeDataString s
    match Queue.objects hub "attention" |> List.tryFind (fun i -> Queue.str i "id" = id) with
    | None -> Error $"no item '{id}' waits now; reins queue shows them"
    | Some i when Queue.str i "session" = "" -> Ok "#/"
    | Some i ->
        let session = $"""#/w/{e (Queue.str i "workspace")}/session/{e (Queue.str i "session")}"""
        let says (verb: string) = (Queue.str i "how").Contains $"reins review {verb} "
        let round () =
            Queue.objects hub "workspaces"
            |> List.filter (fun w -> Queue.str w "id" = Queue.str i "workspace")
            |> List.collect (fun w -> Queue.objects w "sessions")
            |> List.tryFind (fun s -> Queue.str s "session" = Queue.str i "session")
            |> Option.bind (fun s -> match s["review"] with :? JsonObject as r -> Some(string r["round"]) | _ -> None)
        if Queue.str i "kind" <> "gate" || Queue.str i "answer_recorded" <> "" || says "open" || says "more" then Ok session
        elif says "parts" then Ok(match round () with Some n -> $"{session}/review/{n}" | None -> session)
        else Ok $"""{session}/gate/{e (Queue.str i "key")}"""

// ---------------------------------------------------------------------------
// The one that is started
// ---------------------------------------------------------------------------

type Child =
    { Id: int
      Began: DateTime
      /// What it said when it is over.
      Ended: unit -> string option
      Stop: unit -> unit }

/// Starts `reins dashboard` (`program`, `first`: how `reins` is called), with the same installation and state. Nothing of it hangs on this process or on
/// a pipe of the program that called: a caller that reads our output to its end does not wait for the dashboard.
let start (program: string) (first: string list) (home: string) (args: string list) : Child =
    let state = Registry.registryDirectory ()
    let psi = ProcessStartInfo(program, WorkingDirectory = state)
    for a in first @ "dashboard" :: args do psi.ArgumentList.Add a
    let windows = OperatingSystem.IsWindows()
    if windows then
        // else it inherits the pipes of the caller
        psi.UseShellExecute <- true
        psi.WindowStyle <- ProcessWindowStyle.Hidden
    else
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.Environment["AGENTIC_PIPELINE_HOME"] <- state
        psi.Environment["AI_PIPELINE_HOME"] <- home
    match Process.Start psi with
    | null -> raise (InvalidOperationException "the dashboard could not be started")
    | p ->
        let said =
            if windows then None
            else
                p.StandardInput.Close()
                Piped.text p.StandardOutput |> ignore
                Some(Piped.text p.StandardError)
        let why () =
            match said with
            | Some e when e.Wait 5_000 && e.Result.Trim() <> "" -> e.Result.Trim()
            | _ -> "ERROR the dashboard ended at once; reins dashboard --serve says why"
        { Id = p.Id
          Began = (try p.StartTime with _ -> DateTime.MinValue)
          Ended = (fun () -> if p.HasExited then Some(why ()) else None)
          Stop = (fun () -> try p.Kill() with _ -> ()) }

let private startThis (home: string) (args: string list) : Child =
    match Option.ofObj Environment.ProcessPath with
    | Some p when Path.GetFileNameWithoutExtension(p).Equals("dotnet", StringComparison.OrdinalIgnoreCase) -> start p [ Path.GetFullPath(Environment.GetCommandLineArgs()[0]) ] home args
    | Some p -> start p [] home args
    | None -> raise (InvalidOperationException "the path of reins is not known, so no dashboard can be started")

// Which process it is, for the words that say how to stop it.

let private notePath () : string = Path.Combine(Registry.userRunsDirectory (), "dashboard.json")

let private stamp (t: DateTime) : string = t.ToUniversalTime().ToString("o", Globalization.CultureInfo.InvariantCulture)

let private note (port: int) (c: Child) : unit =
    let o = JsonObject()
    o["port"] <- JsonValue.Create port
    o["pid"] <- JsonValue.Create c.Id
    o["began"] <- JsonValue.Create(stamp c.Began)
    Registry.writeUserState (notePath ()) (o.ToJsonString() + "\n") |> ignore // only the words get shorter

/// The process that `--open` started for this port, when it still runs. A number of a process is used again, so its start counts too.
let private startedHere (port: int) : int option =
    try
        match JsonNode.Parse(File.ReadAllText(notePath ())) with
        | :? JsonObject as o when o["port"].GetValue<int>() = port ->
            let pid = o["pid"].GetValue<int>()
            use p = Process.GetProcessById pid
            if stamp p.StartTime = Queue.str o "began" then Some pid else None
        | _ -> None
    with _ -> None

// ---------------------------------------------------------------------------
// Command
// ---------------------------------------------------------------------------

/// What `run` takes from its surroundings; tests replace it.
type Surroundings =
    { Out: TextWriter
      Err: TextWriter
      /// The document, for an item.
      Hub: unit -> JsonObject
      /// Opens an address in the browser of the human.
      Show: string -> bool
      Start: string list -> Child
      /// How long the one that is started may take to answer.
      Wait: TimeSpan }

let runWith (at: Surroundings) (opts: Dashboard.DashboardOptions) (home: string) : int =
    let port = Dashboard.portOf opts
    let url = Keys.origin port + "/"
    let stop (pid: int) = (if OperatingSystem.IsWindows() then "taskkill /F /PID " else "kill ") + string pid
    /// Ok: what to tell.
    let there () : Result<string list, string> =
        match look port with
        | Other why ->
            Error $"port {port} belongs to another program: {why}. Nothing was opened. Stop that program, or take another port: reins dashboard --open --port N (a dashboard of an older reins says nothing of itself; end it where it runs)"
        | Ours version ->
            let mine = Dashboard.versionOf home
            Ok [ $"The dashboard runs already on {url}"
                 match startedHere port with
                 | Some pid -> $"To stop it: {stop pid}"
                 | None -> "It is stopped where it was started: with Ctrl+C in a terminal, or in the desktop app under Dev servers"
                 if version <> mine then $"It is of reins {version}, and this is {mine}: stop it and run this again for the new page" ]
        | Nobody ->
            let child = at.Start([ "--serve"; "--background"; "--port"; string port ] @ (if Dashboard.countsTarget opts then [ "--target"; opts.Target ] else []))
            let clock = Stopwatch.StartNew()
            let rec wait () =
                match child.Ended(), look port with
                | Some why, _ -> Error why
                | None, Ours _ ->
                    note port child
                    Ok [ $"Started the dashboard on {url}"
                         $"It goes on by itself, also when this terminal is closed. To stop it: {stop child.Id}" ]
                | None, _ when clock.Elapsed > at.Wait ->
                    child.Stop()
                    Error $"the dashboard did not answer on {url} within {int at.Wait.TotalSeconds} seconds and was stopped; reins dashboard --serve says more"
                | None, _ ->
                    Threading.Thread.Sleep 100
                    wait ()
            wait ()
    let page = match opts.Item with None -> Ok "" | Some id -> pageOf (at.Hub()) id
    let result =
        page
        |> Result.bind (fun page ->
            // two at once: the second one finds what the first one started
            match Registry.withUserStateLock (Path.Combine(Registry.userRunsDirectory (), "dashboard.lock")) (int at.Wait.TotalMilliseconds + 10_000) there with
            | Ok(Some r) -> r |> Result.map (fun lines -> page, lines)
            | Ok None -> Error "another reins dashboard --open is still at it; run this again"
            | Error e -> Error e)
    match result with
    | Error e ->
        at.Err.WriteLine(if e.Contains "ERROR" then e else $"ERROR {e}")
        1
    | Ok(page, lines) ->
        for l in lines do at.Out.WriteLine l
        if (try at.Show(url + page) with _ -> false) then 0
        else
            at.Err.WriteLine $"ERROR no browser could be opened; the address is {url + page}"
            1

let run (opts: Dashboard.DashboardOptions) (home: string) : int =
    let hub () = (HubData.Reader(Queue.probes (HubData.systemProbes ()))).Build(Dashboard.inputOf opts home)
    runWith { Out = Console.Out; Err = Console.Error; Hub = hub; Show = AnswerWindow.inBrowser; Start = startThis home; Wait = TimeSpan.FromSeconds 30.0 } opts home
