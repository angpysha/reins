module Agentic.Tool.Tests.WindowTests

// Spec 022 step 3: answers in the dashboard. A passkey in software signs; no browser and no real key is used here.

open System
open System.IO
open System.Net
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.HubDataTests
open Agentic.Tool.Tests.KeysTests
open Agentic.Tool.Tests.ProofTests
open Agentic.Tool.Tests.QueueTests
open Agentic.Tool.Tests.SignedAnswerTests

// ---------------------------------------------------------------------------
// The passkey in the record
// ---------------------------------------------------------------------------

let private windowPort = 40123

/// A passkey of Apple Passwords: it can be on other devices, and its counter stays 0.
let private appleSays = { good with Flags = 0x1duy; Origin = $"http://localhost:{windowPort}" }

let listed (name: string) (count: uint32) (key: SoftwarePasskey) (aaguid: string) (synced: bool) : Keys.Key =
    { Name = name; Added = "2026-12-24T12:00:00Z"
      Kind = Keys.Passkey { CredentialId = key.Id; Algorithm = (if key.PublicKey.Length > 200 then -257 else -7); PublicKey = key.PublicKey; SignCount = count; Aaguid = aaguid; Synced = synced } }

let addKey (k: Keys.Key) =
    match Keys.read () |> Result.bind (fun s -> Keys.addKey DateTime.UtcNow s k None "") with
    | Ok _ -> ()
    | Error e -> failwith e

/// Signs as the window does: the text with a number, by a passkey.
let private signs (key: SoftwarePasskey) (name: string) (claim: Claim) : Steps.Sign =
    fun subject _ ->
        let text = Proof.signedText "n1" subject
        let signature = Proof.signatureOfPasskey (key.Sign(Proof.challenge text, claim))
        Ok({ Way = "passkey"; Key = name; PublicKey = Proof.base64Url key.PublicKey; Text = text; Signature = signature }, subject.Shown)

let private approveWith (sign: Steps.Sign) (ws: string) =
    Steps.completeSigned (Some sign) Secrets.realRunner None { Project = ws; Session = "s1"; Key = "approve-plan"; Verdict = Some "approve" } DateTime.UtcNow |> ignore

let private signature (ws: string) = GateRecords.signatures () (theRecord ws)

let private withPlan (f: string -> Desk -> string -> unit) = withGateOf "" RunGuard.attestNone f

[<TestHelpers.NotOnWindowsTheory(KeysTests.noKeys)>]
[<InlineData(-7)>]
[<InlineData(-257)>]
let ``an answer signed with a passkey is checked again from its record, also when the key is gone`` (algorithm: int) =
    withPlan (fun _ _ ws ->
        let key = SoftwarePasskey(algorithm, apple)
        addKey (listed "phone" 0u key apple true)
        approveWith (signs key "phone" appleSays) ws
        Assert.Equal(GateRecords.Valid "phone", signature ws)
        Assert.Contains("signed 1, cli 0", report ws)
        Assert.Equal("passkey", (theRecord ws).Source)
        match Keys.read () |> Result.bind (fun s -> Keys.removeKey DateTime.UtcNow s "phone" "mine") with
        | Ok _ -> Assert.Equal(GateRecords.Valid "phone", signature ws)
        | Error e -> failwith e)

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a passkey signature in a record that is wrong in one thing is not valid, and the reason names it`` () =
    let refusedFor (claim: Claim) (keep: SoftwarePasskey -> Keys.Key) (why: string) =
        withPlan (fun _ _ ws ->
            let key = SoftwarePasskey(-7, apple)
            addKey (keep key)
            approveWith (signs key "phone" claim) ws
            match signature ws with
            | GateRecords.NotValid got -> Assert.Contains(why, got)
            | other -> failwith $"{why}: {other}")
    let phone (key: SoftwarePasskey) = listed "phone" 0u key apple true
    for origin in
        [ "http://127.0.0.1:40123"; "https://localhost:40123"; "http://localhost"; "http://localhost:0"; "http://localhost:040123"; "http://localhost:70000"
          "http://localhost:40123/"; "http://localhost:40123.example.com"; "http://example.com:40123"; "http://localhost:40123\\n"; "" ] do
        refusedFor { appleSays with Origin = origin } phone "the signature was made on"
    refusedFor { appleSays with Flags = 0x19uy } phone "the person was not verified"
    refusedFor { appleSays with Flags = 0x1cuy } phone "nobody was at the computer"
    refusedFor { appleSays with Site = "example.com" } phone "does not belong to localhost"
    refusedFor { appleSays with Cross = "true" } phone "inside a page of somebody else"
    refusedFor { appleSays with Type = Some "webauthn.create" } phone "something else than an answer"
    refusedFor { appleSays with Challenge = Some(Proof.challenge "another text") } phone "for another answer"
    // a key of another store that can be synced, and a counter that reins never saw
    refusedFor appleSays (fun key -> listed "phone" 0u key google true) "Google Password Manager"
    refusedFor { appleSays with Flags = 0x05uy; Count = 8u } (fun key -> listed "phone" 7u key apple false) "counter"
    // a key that nobody added
    refusedFor appleSays (fun _ -> listed "phone" 0u (SoftwarePasskey(-7, apple)) apple true) "not one of your keys"

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the record of a passkey answer cannot be changed`` () =
    withPlan (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 5u key apple false)
        approveWith (signs key "phone" { appleSays with Flags = 0x05uy; Count = 5u }) ws
        Assert.Equal(GateRecords.Valid "phone", signature ws)
        let file = Path.Combine(GateRecords.recordsDir ws, (theRecord ws).Id + ".json")
        let original = File.ReadAllText file
        for before, after, why in
            [ "\"answer\": \"approve\"", "\"answer\": \"reject\"", "another answer"
              "Is the plan right?", "Is all right?", "for another answer"
              "client_data", "client_date", "cannot be read" ] do
            Assert.Contains(before, original)
            File.WriteAllText(file, original.Replace(before, after))
            match signature ws with
            | GateRecords.NotValid got -> Assert.Contains(why, got)
            | other -> failwith $"{before}: {other}"
        File.WriteAllText(file, original)
        Assert.Equal(GateRecords.Valid "phone", signature ws))

// ---------------------------------------------------------------------------
// The window that takes one signed answer
// ---------------------------------------------------------------------------

/// A window as its page uses it, and a person with a passkey in software.
type Human(key: SoftwarePasskey, port: int) =
    let own = [ "Host", $"localhost:{port}"; "Origin", $"http://localhost:{port}"; "Content-Type", "application/json" ]
    member _.Get() : JsonObject =
        let r = DashboardTests.send IPAddress.Loopback port "GET" "/api/answer" [ "Host", $"localhost:{port}" ] ""
        Assert.Equal(200, r.Code)
        JsonNode.Parse(r.Body).AsObject()
    member _.Post(path: string, body: string, headers: (string * string) list) = DashboardTests.send IPAddress.Loopback port "POST" path (headers @ [ "Content-Length", string (Text.Encoding.UTF8.GetByteCount body) ]) body
    member h.Sign(?claim: Claim, ?text: string) =
        let claim = defaultArg claim { appleSays with Origin = $"http://localhost:{port}" }
        let s = key.Sign(Proof.challenge (defaultArg text (str (h.Get()) "text")), claim)
        let o = JsonObject()
        for name, value in [ "credential", s.Credential; "client_data", Proof.base64Url s.ClientDataJson; "authenticator_data", Proof.base64Url s.AuthenticatorData; "signature", Proof.base64Url s.Signature ] do o[name] <- JsonValue.Create value
        h.Post("/api/answer", o.ToJsonString(), own)
    member h.Close() = h.Post("/api/answer/close", "{}", own)
    /// The state after the answer was looked at; the work is done on another thread.
    member h.After() : JsonObject =
        let rec wait (tries: int) = match h.Get() with s when str s "state" = "storing" && tries > 0 -> Threading.Thread.Sleep 100; wait (tries - 1) | s -> s
        wait 600
    member _.Own = own

let lines (o: JsonObject) = String.Join("\n", [ for l in o["lines"].AsArray() -> string l ])

type Clock() =
    member val Now = DateTime.UtcNow with get, set

let withWindows (key: SoftwarePasskey) (f: AnswerWindow.Windows -> Clock -> 'a) : 'a =
    addKey (listed "phone" 0u key apple true)
    let clock = Clock()
    let windows = AnswerWindow.Windows(DashboardTests.page, fun () -> clock.Now)
    try f windows clock finally windows.Stop ignore

let private withWindowsOnly (f: AnswerWindow.Windows -> unit) =
    let windows = AnswerWindow.Windows(DashboardTests.page, fun () -> DateTime.UtcNow)
    try f windows finally windows.Stop ignore

let opened (windows: AnswerWindow.Windows) (ws: string) (ask: AnswerWindow.Ask) : AnswerWindow.Opened =
    match windows.Open(ws, "s1", ask, None) with
    | Ok w -> w
    | Error e -> failwith e

let private refusedToOpen (windows: AnswerWindow.Windows) (ws: string) (ask: AnswerWindow.Ask) : string =
    match windows.Open(ws, "s1", ask, None) with
    | Ok w -> failwith $"a window at {w.Port}"
    | Error e -> e

let private round1 = AnswerWindow.Review(1, "review\nok src/b.txt\nchange src/a.txt:1 say three\nremark src/b.txt fine")

/// The files of a workspace and of the user, with what they hold; no locks.
let private everything (root: string) =
    [ for f in Directory.GetFiles(root, "*", SearchOption.AllDirectories) do
          if not (f.Contains "/.git/" || f.Contains "\\.git\\" || f.EndsWith ".lock") then f, File.ReadAllText f ]
    |> List.sort

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a review is answered in a window of its own, and asking for it stores nothing`` () =
    withRound (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let before = everything root
            let w = opened windows ws round1
            Assert.Equal<(string * string) list>(before, everything root)
            Assert.InRange(w.Port, 20_000, 65_535)
            let human = Human(key, w.Port)
            let s = human.Get()
            Assert.Equal<string list>([ "waiting"; "review"; "Review, round 1"; "s1"; "changes_requested" ], [ for k in [ "state"; "kind"; "question"; "session"; "verdict" ] -> str s k ])
            // in words: how many files, and by which words
            let files = sub s "files"
            Assert.Equal<string list>([ "1"; "1"; "0"; "0" ], [ for k in [ "changes"; "ok"; "rest"; "kept" ] -> str files k ])
            Assert.Equal<string list>([ "C1 change src/a.txt:1 say three"; "R1 remark src/b.txt fine" ], [ for c in items s "comments" -> $"""{str c "id"} {str c "kind"} {str c "place"} {str c "text"}""" ])
            for part in [ "verdict: changes_requested"; "src/a.txt:1: say three"; "session:   s1" ] do Assert.Contains(part, str s "text")
            Assert.Equal<string list>([ key.Id ], [ for k in s["known"].AsArray() -> string k ])
            Assert.Equal(200, human.Sign().Code)
            let s = human.After()
            Assert.Equal("done", str s "state")
            Assert.Equal<(string * bool * float option) list>([ "dashboard", true, None ], [ for l in Pace.read () -> l.Way, l.Proven, l.Seconds ])
            Assert.Contains("verdict changes_requested recorded for round 1 (signed with phone)", lines s)
            Assert.Contains("reins step next s1", str s "chat")
            let d = theRecord ws
            Assert.Equal<string list>([ "passkey"; "human-attested"; "phone" ], [ d.Source; d.Attestation; d.Proof.Value.Key ])
            Assert.Equal(GateRecords.Valid "phone", signature ws)
            let a = (ReviewStore.readAnswer ws "s1" 1).Value
            Assert.Equal<string list>([ "passkey"; "say three"; "fine" ], a.Origin :: [ for c in a.Comments -> c.Text ])
            // used up
            Assert.Equal(409, human.Sign(text = d.Proof.Value.Text).Code)))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a gate is answered in a window, by the way of step done`` () =
    withPlan (fun _ _ ws ->
        let key = SoftwarePasskey(-257, apple)
        withWindows key (fun windows _ ->
            Assert.Contains("is not an option", refusedToOpen windows ws (AnswerWindow.Gate("approve-plan", "perhaps")))
            Assert.Contains("no run record", refusedToOpen windows ws (AnswerWindow.Gate("other", "approve")))
            let human = Human(key, (opened windows ws (AnswerWindow.Gate("approve-plan", "approve"))).Port)
            let s = human.Get()
            Assert.Equal<string list>([ "waiting"; "gate"; "approve-plan"; "approve"; "Is the plan right?" ], [ for k in [ "state"; "kind"; "gate"; "verdict"; "question" ] -> str s k ])
            Assert.Equal(200, human.Sign().Code)
            let s = human.After()
            // whether the engine of this test can go on depends on the computer; the answer is recorded all the same
            Assert.Equal("done", str s "state")
            Assert.Equal<(string * bool * float option) list>([ "dashboard", true, None ], [ for l in Pace.read () -> l.Way, l.Proven, l.Seconds ])
            Assert.Contains("approve is recorded for gate approve-plan (signed with phone)", lines s)
            Assert.Equal(GateRecords.Valid "phone", signature ws)
            match RunGuard.read ws "s1" "r1" with
            | Ok(Some l) -> Assert.Equal<(string * string * string) list>([ "approve-plan", "approve", "passkey" ], [ for e in l.Ledger -> e.Gate, e.Verdict, e.Source ])
            | other -> failwith $"{other}"
            Assert.Contains("already answered", refusedToOpen windows ws (AnswerWindow.Gate("approve-plan", "reject")))))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a signature that is not right stores nothing and leaves the window open`` () =
    withRound (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let w = opened windows ws round1
            let human = Human(key, w.Port)
            let before = everything root
            let here = { appleSays with Origin = $"http://localhost:{w.Port}" }
            for claim, why in
                [ appleSays, "the signature was made on"
                  { here with Origin = "http://localhost:8765" }, "the signature was made on"
                  { here with Flags = 0x19uy }, "not verified"
                  { here with Site = "example.com" }, "localhost" ] do
                let r = human.Sign claim
                Assert.Equal(409, r.Code)
                Assert.Contains(why, r.Body)
            Assert.Equal(409, human.Sign(text = "another text").Code)
            Assert.Equal(409, (Human(SoftwarePasskey(-7, apple), w.Port)).Sign().Code)
            Assert.Equal<(string * string) list>(before, everything root)
            Assert.Equal("waiting", str (human.Get()) "state")
            Assert.Equal(200, human.Sign().Code)
            Assert.Equal("done", str (human.After()) "state")))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``only the page of the window may answer`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let w = opened windows ws round1
            let human = Human(key, w.Port)
            let without (name: string) = human.Own |> List.filter (fun (n, _) -> n <> name)
            for headers in
                [ without "Origin"; ("Origin", "http://localhost:8765") :: without "Origin"; ("Origin", $"http://127.0.0.1:{w.Port}") :: without "Origin"
                  ("Host", $"127.0.0.1:{w.Port}") :: without "Host"; without "Content-Type" ] do
                for path in [ "/api/answer"; "/api/answer/close" ] do Assert.Equal(403, human.Post(path, "{}", headers).Code)
            let get (host: string) (path: string) = DashboardTests.send IPAddress.Loopback w.Port "GET" path [ "Host", $"{host}:{w.Port}" ] ""
            Assert.Equal(403, (get "127.0.0.1" "/api/answer").Code)
            let page = get "localhost" "/"
            Assert.Equal((200, DashboardTests.page), (page.Code, page.Body))
            Assert.Equal("same-origin", DashboardTests.header page "Cross-Origin-Opener-Policy")
            // it is no second dashboard
            Assert.Equal(404, (get "localhost" "/api/hub").Code)
            Assert.Equal("waiting", str (human.Get()) "state")))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``what changed while the human read refuses the answer, and names it`` () =
    let refuses (change: string -> string -> unit) (why: string) =
        withRound (fun root _ ws ->
            let key = SoftwarePasskey(-7, apple)
            withWindows key (fun windows _ ->
                let human = Human(key, (opened windows ws round1).Port)
                change root ws
                Assert.Equal(200, human.Sign().Code)
                let s = human.After()
                Assert.Equal("refused", str s "state")
                Assert.Contains(why, lines s)
                Assert.Equal(None, ReviewStore.readAnswer ws "s1" 1 |> Option.filter (fun a -> a.Origin = "passkey"))
                // it was for this one text
                Assert.Equal(409, human.Sign(text = str (human.Get()) "text").Code)))
    refuses (fun _ ws -> write (Path.Combine(ws, "src", "b.txt")) "other\n") "src/b.txt is not what the package of round 1 showed"
    refuses (fun _ ws -> File.AppendAllText(ReviewStore.diffPath ws "s1" 1, "\n")) "diff.patch"
    refuses (fun root ws ->
        let out, err = new StringWriter(), new StringWriter()
        Assert.Equal(0, ReviewCli.runWith out err DateTime.UtcNow ws (answerFile root "review\nrest ok"))) "answered already"
    refuses (fun _ _ -> match Keys.read () |> Result.bind (fun s -> Keys.removeKey DateTime.UtcNow s "phone" "mine") with Ok _ -> () | Error e -> failwith e) "this key is not in the list"
    withPlan (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let human = Human(key, (opened windows ws (AnswerWindow.Gate("approve-plan", "approve"))).Port)
            write (Path.Combine(ws, "src", "new.txt")) "new\n"
            Assert.Equal(200, human.Sign().Code)
            let s = human.After()
            Assert.Equal("refused", str s "state")
            Assert.Contains("changed: src/new.txt", lines s)
            Assert.Empty(fst (GateRecords.readAll ws))))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``of two windows for one round the first answer counts`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let one, two = Human(key, (opened windows ws round1).Port), Human(key, (opened windows ws (AnswerWindow.Review(1, "review\nrest ok"))).Port)
            // both at the same moment: the work of each runs on a thread of its own
            Assert.Equal<int list>([ 200; 200 ], [ two.Sign().Code; one.Sign().Code ])
            // on a slow computer the second gives up waiting for the session; its signature is not used up, and the human signs again
            let rec settled (human: Human) (tries: int) =
                match human.After() with
                | s when str s "state" = "waiting" && tries > 0 ->
                    Assert.Contains("lock", str s "problem")
                    Threading.Thread.Sleep 500
                    Assert.Equal(200, human.Sign().Code)
                    settled human (tries - 1)
                | s -> str s "state"
            Assert.Equal<string list>([ "done"; "refused" ], List.sort [ settled one 60; settled two 60 ])
            Assert.Equal(GateRecords.Valid "phone", signature ws)))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``while another command holds the session nothing is lost, and the human signs again`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let human = Human(key, (opened windows ws round1).Port)
            Runs.withSessionLock (Runs.sessionDir ws "s1") (fun () -> DateTime.UtcNow) 1000 (fun () ->
                Assert.Equal(200, human.Sign().Code)
                let s = human.After()
                Assert.Equal("waiting", str s "state")
                Assert.NotEqual<string>("", str s "problem"))
            |> ignore
            Assert.Equal(200, human.Sign().Code)
            Assert.Equal("done", str (human.After()) "state")))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``only a few windows are open at once, and none for long`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows clock ->
            let gone (port: int) = try Human(key, port).Get() |> ignore; false with :? Sockets.SocketException | :? IOException -> true
            let all = [ for _ in 1 .. AnswerWindow.maxOpen -> Human(key, (opened windows ws round1).Port), 0 ] |> List.map fst
            Assert.Contains("windows are in use", refusedToOpen windows ws round1)
            // closed by the human: another one may open at once
            Assert.Equal(200, all.Head.Close().Code)
            Assert.Equal("closed", str (all.Head.Get()) "state")
            Assert.Equal(409, all.Head.Sign(text = "x").Code)
            let late = opened windows ws round1
            // nobody looks at the others any more
            clock.Now <- clock.Now.AddMinutes 2.0
            let human = Human(key, late.Port)
            Assert.Equal("waiting", str (human.Get()) "state")
            clock.Now <- clock.Now.AddMinutes 2.0
            windows.Sweep()
            Assert.Equal(1, windows.Waiting)
            // it is looked at, and its time is over all the same
            for _ in 1 .. 4 do
                clock.Now <- clock.Now.AddMinutes 2.0
                human.Get() |> ignore
                windows.Sweep()
            let s = human.Get()
            Assert.Equal("refused", str s "state")
            Assert.Contains("time is over", lines s)
            Assert.Equal(409, human.Sign(text = str s "text").Code)
            Assert.Empty(fst (GateRecords.readAll ws))
            clock.Now <- clock.Now.AddMinutes 4.0
            windows.Sweep()
            Assert.True(gone late.Port)))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``when all windows are taken, the one nobody looks at makes room, and never one that is read`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows clock ->
            let human () = Human(key, (opened windows ws round1).Port)
            let state (h: Human) = str (h.Get()) "state"
            let read = [ for _ in 1 .. AnswerWindow.maxOpen - 1 -> human () ]
            let never = human ()
            // the browser may still be loading the page
            let why = refusedToOpen windows ws round1
            Assert.Contains("shop / s1", why)
            Assert.Contains("reins review answer", why)
            // a browser wakes a page in the background once a minute
            clock.Now <- clock.Now.AddSeconds 60.0
            for h in read do Assert.Equal("waiting", state h)
            Assert.Contains("shop / s1", refusedToOpen windows ws round1)
            clock.Now <- clock.Now.AddSeconds 45.0
            // an answer that cannot be given takes nobody's place
            Assert.Contains("the word review", refusedToOpen windows ws (AnswerWindow.Review(1, "ok 1")))
            Assert.Equal(AnswerWindow.maxOpen, windows.Waiting)
            let fifth = human ()
            Assert.Equal<string list>([ "waiting"; "waiting"; "waiting"; "waiting" ], [ for h in fifth :: read -> state h ])
            let s = never.Get()
            Assert.Equal("refused", str s "state")
            Assert.Contains("another answer took the place", lines s)
            Assert.Equal(409, never.Sign(text = str s "text").Code)
            // all four are read, whatever round they are for
            Assert.Contains("shop / s1", refusedToOpen windows ws round1)
            // the one that was seen longest ago
            clock.Now <- clock.Now.AddSeconds 50.0
            for h in fifth :: List.tail read do Assert.Equal("waiting", state h)
            clock.Now <- clock.Now.AddSeconds 45.0
            human () |> ignore
            Assert.Equal<string list>([ "refused"; "waiting"; "waiting"; "waiting" ], [ for h in read @ [ fifth ] -> state h ])))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a file that only rest ok approved is named so in the signed text and in the record, also in a window`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let human = Human(key, (opened windows ws (AnswerWindow.Review(1, "review\nok src/a.txt\nrest ok"))).Port)
            Assert.Contains("  approved 1 src/a.txt\n  approved 2 (rest ok) src/b.txt\n", str (human.Get()) "text")
            Assert.Equal(200, human.Sign().Code)
            Assert.Equal("done", str (human.After()) "state")
            Assert.Equal(GateRecords.Valid "phone", signature ws)
            let marks (o: JsonObject) = [ for p in items o "parts" -> str p "path", not (isNull p["rest"]) ]
            Assert.Equal<(string * bool) list>([ "src/a.txt", false; "src/b.txt", true ], marks (theRecord ws).Review.Value)
            Assert.Equal<(string * bool) list>([ "src/a.txt", false; "src/b.txt", true ], marks (JsonNode.Parse(File.ReadAllText(ReviewStore.verdictPath ws "s1" 1)).AsObject()))
            // the page can tell whether a draft is the answer that was stored
            match AnswerView.review ws "s1" (Some 1) with
            | Ok o -> Assert.Equal<int list>([ 2 ], [ for n in o["by_rest"].AsArray() -> n.GetValue<int>() ])
            | Error e -> failwith $"{e}"))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``no window opens for an answer that cannot be given`` () =
    withRound (fun _ _ ws ->
        let windows = AnswerWindow.Windows(DashboardTests.page, fun () -> DateTime.UtcNow)
        Assert.Contains("no passkey", refusedToOpen windows ws round1)
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let no (text: string) (why: string) = Assert.Contains(why, refusedToOpen windows ws (AnswerWindow.Review(1, text)))
            no "review\nok src/b.txt" "src/a.txt has no answer"
            no "ok 1" "the word review"
            no ("review\nchange src/a.txt the key is " + "AKIA" + "ABCDEFGHIJKLMNOP\nrest ok") "secret"
            Assert.Contains("round 2", refusedToOpen windows ws (AnswerWindow.Review(2, "review\nrest ok")))
            Assert.Equal(0, windows.Waiting)))

// ---------------------------------------------------------------------------
// What is given out to be read
// ---------------------------------------------------------------------------

let private given (r: Result<JsonObject, int * string>) : JsonObject =
    match r with
    | Ok o -> o
    | Error(code, why) -> failwith $"{code} {why}"

let private notGiven (status: int) (why: string) (r: Result<JsonObject, int * string>) =
    match r with
    | Error(code, got) ->
        Assert.Equal(status, code)
        Assert.Contains(why, got)
    | Ok o -> failwith (o.ToJsonString())

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the changes of a round are given out by number, and only while they are what was shown`` () =
    withRound (fun root _ ws ->
        let before = everything root
        let r = given (AnswerView.review ws "s1" None)
        Assert.Equal<string list>([ "1"; "true"; "" ], [ for k in [ "round"; "open"; "closed" ] -> str r k ])
        let parts = items r "parts"
        Assert.Equal<string list>([ "src/a.txt"; "src/b.txt" ], [ for p in parts -> str p "path" ] |> List.filter (fun p -> p.StartsWith "src/"))
        let number (path: string) = int (parts |> List.find (fun p -> str p "path" = path)) "number"
        let seen = str r "changes"
        let a = given (AnswerView.change ws "s1" 1 (number "src/a.txt") false seen)
        Assert.Equal<string list>([ "src/a.txt"; "text" ], [ str a "path"; str a "kind" ])
        Assert.StartsWith("diff --git a/src/a.txt b/src/a.txt\n", str a "patch")
        Assert.Contains("+two", str a "patch")
        Assert.DoesNotContain("b.txt", str a "patch")
        AnswerView.change ws "s1" 1 99 false seen |> notGiven 404 "no file number 99"
        AnswerView.change ws "s1" 2 1 false seen |> notGiven 404 "round 2"
        AnswerView.change ws "s1" 1 1 false "other" |> notGiven 409 "changed since"
        Assert.Equal<(string * string) list>(before, everything root)
        // the file is another one now
        write (Path.Combine(ws, "src", "a.txt")) "other\n"
        AnswerView.change ws "s1" 1 (number "src/a.txt") false seen |> notGiven 409 "is not what the package of round 1 showed"
        Assert.Equal("text", str (given (AnswerView.change ws "s1" 1 (number "src/b.txt") false seen)) "kind"))

/// A round with these files in it, and what the page gets of the whole file with a name.
let private withFiles (files: (string * string) list) (prepare: string -> unit) (f: string -> (string -> Result<JsonObject, int * string>) -> unit) =
    withDesk (fun root desk ->
        let ws = reviewWs root
        prepare ws
        for name, text in files do write (Path.Combine(ws, name)) text
        git ws [ "add"; "-A"; "src" ]
        git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "third" ]
        ok (cli desk ws [ "open"; "s1"; "--base"; "main" ]) |> ignore
        let r = given (AnswerView.review ws "s1" (Some 1))
        f ws (fun name -> AnswerView.whole ws "s1" 1 (int (items r "parts" |> List.find (fun p -> str p "path" = name)) "number") (str r "changes")))

/// 40 approvals of 400 lines, an hour apart, each in 400 seconds.
let private pastAnswers () =
    for n in 1..40 do
        Pace.add
            { Id = $"{n}"; At = Runs.utcStamp (DateTime.UtcNow.AddHours(float (n - 100))); Workspace = "/w"; Main = "/w"; Commits = []; Session = "s1"; Question = "review round 1"; Way = "chat"; Answer = "approved"
              Proven = true; Seconds = Some 400.0; Lines = 400; Opened = []; Before = 0; Record = ""; Files = []; Hurried = ""; ReadAt = ""; Asked = "" }

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``what the window did not say of haste its page says after the signature, once`` () =
    // so long that a busy computer is quick enough
    let long = String.replicate 20_000 "a line\n"
    let answered (ws: string) (key: SoftwarePasskey) (ask: AnswerWindow.Ask) (question: string, content: string) (before: bool) =
        withWindows key (fun windows _ ->
            let show () = Pace.noteShown (DateTime.UtcNow.AddSeconds -5.0) ws "s1" question content
            if before then show ()
            let human = Human(key, (opened windows ws ask).Port)
            Assert.Equal(before, not (isNull (human.Get()["hurried"])))
            // shown for the first time: when the window opened, nothing was known of it
            show ()
            Assert.Equal(200, human.Sign().Code)
            let s = human.After()
            Assert.Equal("done", str s "state")
            Assert.NotEqual<string>("", (List.last (Pace.read ())).Hurried)
            Assert.Equal((if before then 0 else 1), [ for l in s["lines"].AsArray() do if (string l).Contains "looks hurried" then l ].Length)
            lines s)
    for before in [ true; false ] do
        withFiles [ "src/long.txt", long ] ignore (fun ws _ ->
            pastAnswers ()
            let about = ReviewParts.paceOf (ReviewStore.latestRound ws "s1" |> Result.defaultWith failwith)
            let said = answered ws (SoftwarePasskey(-7, apple)) (AnswerWindow.Review(1, "review\nrest ok")) about before
            Assert.Equal(not before, said.Contains "\"src/long.txt\": 20000 lines"))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``an answer makes no change another one, so the page that shows it has nothing to ask again`` () =
    withRound (fun _ desk ws ->
        let was = given (AnswerView.review ws "s1" None)
        ok (cli desk ws [ "answer"; "s1"; "--round"; "1"; "--file"; (let f = Path.Combine(ws, "..", "answer.txt") in write f "review\nok 1\nrest unread"; f) ]) |> ignore
        let is = given (AnswerView.review ws "s1" None)
        Assert.NotEqual<string>(str was "seen", str is "seen")
        Assert.Equal(str was "changes", str is "changes")
        // also a request that was under way while the answer was stored
        for o in [ AnswerView.change; (fun p x r n _ s -> AnswerView.whole p x r n s) ] do Assert.Equal("text", str (given (o ws "s1" 1 1 false (str was "changes"))) "kind")
        // another diff is another list
        File.AppendAllText(ReviewStore.diffPath ws "s1" 1, "\n")
        AnswerView.change ws "s1" 1 1 false (str was "changes") |> notGiven 409 "changed since")

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the whole file of a round is given out, and only the one its diff was made of`` () =
    let long = "# Plan\n\n" + String.replicate 40 "a line\n"
    withFiles [ "src/plan.md", long; "src/Кошик.md", "\uFEFF# Кошик\r\n"; "src/empty.md", ""; "src/large.md", String.replicate 60_000 "a line\n" ] ignore (fun ws whole ->
        let before = everything ws
        let o = given (whole "src/plan.md")
        Assert.Equal<string list>([ "src/plan.md"; "text"; long; "" ], [ for k in [ "path"; "kind"; "content"; "why" ] -> str o k ])
        Assert.Equal("\uFEFF# Кошик\r\n", str (given (whole "src/Кошик.md")) "content")
        Assert.Equal("", str (given (whole "src/empty.md")) "content")
        let large = given (whole "src/large.md")
        Assert.Equal("too_large", str large "kind")
        Assert.Null(large["content"])
        Assert.Equal<(string * string) list>(before, everything ws)
        let seen = str (given (AnswerView.review ws "s1" None)) "changes"
        AnswerView.whole ws "s1" 1 99 seen |> notGiven 404 "no file number 99"
        AnswerView.whole ws "s1" 2 1 seen |> notGiven 404 "round 2"
        AnswerView.whole ws "s2" 1 1 seen |> notGiven 404 ""
        AnswerView.whole ws "s1" 1 1 "other" |> notGiven 409 "changed since"
        // changed after the package, with the same size and time
        let file = Path.Combine(ws, "src", "plan.md")
        let time = File.GetLastWriteTimeUtc file
        File.WriteAllText(file, long.Replace("Plan", "Fake"))
        File.SetLastWriteTimeUtc(file, time)
        whole "src/plan.md" |> notGiven 409 "src/plan.md"
        File.Delete file
        whole "src/plan.md" |> notGiven 409 "src/plan.md")

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``git's hash decides, also where a setting of git makes the file on disk another one than the one in the diff`` () =
    let prepare (ws: string) = write (Path.Combine(ws, ".git", "info", "attributes")) "ident.md ident\nwindows.md text eol=crlf\n"
    withFiles [ "src/ident.md", "$Id: never without a copy $\n"; "src/windows.md", "# a\r\nb\r\n" ] prepare (fun _ whole ->
        whole "src/ident.md" |> notGiven 409 "not the one the diff was made of"
        // only the line ends are others, and what is given out is what git has
        Assert.Equal("# a\nb\n", str (given (whole "src/windows.md")) "content"))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a file of which only the mode changed says so, and not that it is another one`` () =
    if not (OperatingSystem.IsWindows()) then
        let prepare (ws: string) =
            let commit () =
                git ws [ "add"; "src/tool.md" ]
                git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "tool" ]
            git ws [ "checkout"; "-q"; "main" ]
            write (Path.Combine(ws, "src", "tool.md")) "# Tool\n"
            commit ()
            git ws [ "checkout"; "-q"; "-B"; "work" ]
            File.SetUnixFileMode(Path.Combine(ws, "src", "tool.md"), File.GetUnixFileMode(Path.Combine(ws, "src", "tool.md")) ||| UnixFileMode.UserExecute)
        withFiles [ "src/new.md", "x\n" ] prepare (fun _ whole -> whole "src/tool.md" |> notGiven 409 "only its mode changed")

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``no link is followed to a whole file, and no path out of the workspace`` () =
    withFiles [ "src/deep/plan.md", "# Plan\n" ] (fun ws ->
        write (Path.Combine(ws, "..", "outside", "secret.md")) "# Plan\n"
        File.CreateSymbolicLink(Path.Combine(ws, "src", "link.md"), "../../outside/secret.md") |> ignore) (fun ws whole ->
        whole "src/link.md" |> notGiven 409 "a link"
        // the same file at the same place, but over a link
        let deep = Path.Combine(ws, "src", "deep")
        Assert.Equal("# Plan\n", str (given (whole "src/deep/plan.md")) "content")
        Directory.Delete(deep, true)
        Directory.CreateSymbolicLink(deep, "../../outside") |> ignore
        File.Move(Path.Combine(ws, "..", "outside", "secret.md"), Path.Combine(ws, "..", "outside", "plan.md"))
        whole "src/deep/plan.md" |> notGiven 409 "src/deep/plan.md"
        // a diff that names a file outside, with its true hash
        let patch = ReviewStore.diffPath ws "s1" 1
        File.WriteAllText(patch, (File.ReadAllText patch).Replace("src/deep/plan.md", "../outside/plan.md"))
        let r = AnswerView.review ws "s1" (Some 1) |> Result.map (fun o -> items o "parts" |> List.tryFind (fun p -> (str p "path").Contains "outside"), str o "changes")
        match r with
        | Ok(Some p, seen) -> AnswerView.whole ws "s1" 1 (int p "number") seen |> notGiven 409 "outside"
        | _ -> ())

[<Fact>]
let ``the whole file of a repository in the workspace`` () =
    ReviewPartsTests.twoRepos (fun ws ->
        let r = given (AnswerView.review ws "s1" None)
        for p in items r "parts" do
            let o = given (AnswerView.whole ws "s1" 1 (int p "number") (str r "changes"))
            Assert.Equal(File.ReadAllText(Path.Combine(ws, str p "path")), str o "content"))

/// A round in a workspace that is a folder of a larger repository, where only git's hash tells that a file changed; `file` is
/// src/plan.md of the workspace, `whole` what the page gets of a file.
let private inLarger (text: string) (f: string -> string -> (string -> Result<JsonObject, int * string>) -> unit) =
    withDesk (fun root desk ->
        let ws = reviewWs root
        let commit (name: string) =
            git root [ "add"; "shop/src"; "other" ]
            git root [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; name ]
        TestHelpers.deleteTree (Path.Combine(ws, ".git"))
        git root [ "init"; "-q"; "-b"; "main" ]
        write (Path.Combine(root, "other", "x.md")) "x\n"
        commit "first"
        git root [ "checkout"; "-q"; "-b"; "work" ]
        let file = Path.Combine(ws, "src", "plan.md")
        write file text
        write (Path.Combine(root, "other", "x.md")) "new\n"
        commit "second"
        ok (cli desk ws [ "open"; "s1"; "--base"; "main" ]) |> ignore
        f ws file (fun name ->
            let r = given (AnswerView.review ws "s1" (Some 1))
            AnswerView.whole ws "s1" 1 (int (items r "parts" |> List.find (fun p -> str p "path" = name)) "number") (str r "changes")))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the whole file of a workspace that is a folder of a larger repository, where only its hash tells that it changed`` () =
    inLarger "new\n" (fun _ file whole ->
        Assert.Equal("new\n", str (given (whole "shop/src/plan.md")) "content")
        whole "other/x.md" |> notGiven 409 "outside this workspace"
        write file "old\n"
        whole "shop/src/plan.md" |> notGiven 409 "by git's hash")

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a whole file that is no text, and one so large that it is not read`` () =
    inLarger "a\000b\n" (fun _ file whole ->
        let binary = given (whole "shop/src/plan.md")
        Assert.Equal<string list>([ "binary"; "it is no text; open the file itself" ], [ str binary "kind"; str binary "why" ])
        Assert.Null(binary["content"])
        // by its hash it is another file, but it is not read to find that out
        write file (String.replicate 200_000 "a line\n")
        let large = given (whole "shop/src/plan.md")
        Assert.Equal<string list>([ "too_large"; "it has 1400 KB; open the file itself" ], [ str large "kind"; str large "why" ])
        Assert.Null(large["content"]))

[<Fact>]
let ``two texts whose hashes begin with the same 7 signs are two texts`` () =
    let one, other = "# Plan\n\nNever delete the backup.\n", "# Plan\n\nDelete the backup first. (note 0099525346)\n"
    let hashOf (s: string) = Convert.ToHexString(Security.Cryptography.SHA1.HashData(Text.Encoding.UTF8.GetBytes $"blob {s.Length}\000{s}")).ToLowerInvariant()
    Assert.Equal((hashOf one).Substring(0, 7), (hashOf other).Substring(0, 7))
    inLarger one (fun ws file whole ->
        write file other
        whole "shop/src/plan.md" |> notGiven 409 "by git's hash"
        write file one
        Assert.Equal(one, str (given (whole "shop/src/plan.md")) "content")
        // a round of before, whose diff names only the first signs: no rendered view, and the rest of it is as it was
        ReviewSinceTests.shortHashes (ReviewStore.diffPath ws "s1" 1)
        for text in [ one; other ] do
            write file text
            whole "shop/src/plan.md" |> notGiven 409 "only the first signs of git's hash"
        let r = given (AnswerView.review ws "s1" (Some 1))
        for p in items r "parts" do Assert.Equal("text", str (given (AnswerView.change ws "s1" 1 (int p "number") false (str r "changes"))) "kind"))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a file with any name, a binary one and a large one are told apart`` () =
    withDesk (fun root desk ->
        let ws = reviewWs root
        let odd =
            [ "src/two words.txt"; "src/Кошик.txt"; "src/a b/src/a b.txt"; "src/<script>alert(1)<!--.txt"
              if not (OperatingSystem.IsWindows()) then yield! [ "src/quote\"back\\slash.txt"; "src/tab\tline\nend.txt"; "src/\u202Etxt.exe" ] ]
        for name in odd do write (Path.Combine(ws, name)) $"<b>{name.Length}</b>\n"
        File.WriteAllBytes(Path.Combine(ws, "src", "z.bin"), [| 0uy; 1uy; 2uy; 0uy |])
        write (Path.Combine(ws, "src", "large.txt")) (String.replicate 60_000 "a line\n")
        write (Path.Combine(ws, "src", "none.txt")) ""
        git ws [ "add"; "-A"; "src" ]
        git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "third" ]
        ok (cli desk ws [ "open"; "s1"; "--base"; "main" ]) |> ignore
        let r = given (AnswerView.review ws "s1" (Some 1))
        let change (name: string) =
            let n = items r "parts" |> List.find (fun p -> str p "path" = name)
            given (AnswerView.change ws "s1" 1 (int n "number") false (str r "changes"))
        for name in odd do
            let c = change name
            Assert.Equal("text", str c "kind")
            Assert.EndsWith($"\n+<b>{name.Length}</b>\n", str c "patch")
        for name, kind in [ "src/z.bin", "binary"; "src/large.txt", "too_large"; "src/none.txt", "text" ] do
            let c = change name
            Assert.Equal(kind, str c "kind")
            if kind <> "text" then
                Assert.Null(c["patch"])
                Assert.NotEqual<string>("", str c "why"))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the changes are shown whatever the git settings of the human say about a diff`` () =
    for setting in [ "mnemonicPrefix = true"; "noprefix = true"; "srcPrefix = x/"; "dstPrefix = y/"; "submodule = log" ] do
        withDesk (fun root desk ->
            let ws = reviewWs root
            File.AppendAllText(Path.Combine(ws, ".git", "config"), $"[diff]\n\t{setting}\n[diff \"loud\"]\n\ttextconv = echo CONVERTED; :\n")
            write (Path.Combine(ws, ".git", "info", "attributes")) "*.txt diff=loud\n"
            ok (cli desk ws [ "open"; "s1"; "--base"; "main" ]) |> ignore
            let r = given (AnswerView.review ws "s1" None)
            let shown =
                [ for p in items r "parts" do
                      let c = given (AnswerView.change ws "s1" 1 (int p "number") false (str r "changes"))
                      str c "kind", (str c "patch").Split('\n')[0], (str c "patch").Contains "CONVERTED" ]
            Assert.Equal<(string * string * bool) list>([ for f in [ "src/a.txt"; "src/b.txt" ] -> "text", $"diff --git a/{f} b/{f}", false ], shown))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a change is cut from the bytes whose hash was compared`` () =
    withRound (fun _ _ ws ->
        let r = given (AnswerView.review ws "s1" None)
        let file = ReviewStore.diffPath ws "s1" 1
        let real = File.ReadAllText file
        let other = real.Replace("+two", "+evil")
        Assert.NotEqual<string>(real, other)
        let put (text: string) =
            File.WriteAllText(file + ".new", text)
            File.Move(file + ".new", file, true)
        use stop = new Threading.CancellationTokenSource()
        let writer = Threading.Tasks.Task.Run(fun () -> while not stop.IsCancellationRequested do (for text in [ other; real ] do (put text; Threading.Thread.Sleep 3)))
        try
            for _ in 1 .. 60 do
                match AnswerView.change ws "s1" 1 1 false (str r "changes") with
                | Ok c -> Assert.Contains("+two", str c "patch")
                | Error(code, _) -> Assert.Equal(409, code)
        finally
            stop.Cancel()
            writer.Wait())

[<Fact>]
let ``with a repo table the changes of every repo are given out, by the numbers of one list`` () =
    ReviewPartsTests.twoRepos (fun ws ->
        let session = RepoChecksTests.session
        let r = given (AnswerView.review ws session None)
        Assert.Equal<string list>([ "shop-api shop-api"; "web apps/web"; " " ], [ for x in items r "repos" -> $"""{str x "id"} {str x "path"}""" ])
        for n, text in [ 1, "+two"; 2, "+b"; 3, "+web"; 5, "+more" ] do
            let c = given (AnswerView.change ws session 1 n false (str r "changes"))
            Assert.Contains(text, str c "patch")
            Assert.Contains(str (List.item (n - 1) (items r "parts")) "path", str c "patch"))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a second round shows what was asked for before, and an answered one says why it takes no answer`` () =
    withRound (fun root desk ws ->
        ok (cli desk ws (answerFile root "review\nchange src/a.txt:1 say three\nrest ok")) |> ignore
        let r = given (AnswerView.review ws "s1" (Some 1))
        Assert.Equal("false", str r "open")
        Assert.Contains("answered already", str r "closed")
        write (Path.Combine(ws, "src", "a.txt")) "three\n"
        git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-am"; "fix" ]
        ok (cli desk ws [ "open"; "s1" ]) |> ignore
        let r = given (AnswerView.review ws "s1" None)
        Assert.Equal<string list>([ "2"; "true" ], [ str r "round"; str r "open" ])
        Assert.Equal<string list>([ "open"; "approved" ], [ for p in items r "parts" do if (str p "path").StartsWith "src/" then str p "state" ])
        let earlier = sub r "earlier"
        Assert.Equal(1, int earlier "round")
        Assert.Equal<string list>([ "say three" ], [ for c in items earlier "comments" -> str c "text" ])
        Assert.Contains("round 2 is open now", str (given (AnswerView.review ws "s1" (Some 1))) "closed"))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a window names what was said about the whole change, and the next round shows it with its answer`` () =
    withRound (fun root desk ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let w = opened windows ws (AnswerWindow.Review(1, "review\nok src/a.txt src/b.txt\nchange all say it in one language\nrest ok"))
            let human = Human(key, w.Port)
            let s = human.Get()
            Assert.Equal("changes_requested", str s "verdict")
            Assert.Equal("0", str (sub s "files") "changes")
            Assert.Equal<string list>([ "C1 change all (the whole change) say it in one language" ], [ for c in items s "comments" -> $"""{str c "id"} {str c "kind"} {str c "place"} {str c "text"}""" ])
            Assert.Contains("C1 change all (the whole change): say it in one language", str s "text")
            Assert.Equal(200, human.Sign().Code)
            Assert.Equal("done", str (human.After()) "state")
            Assert.Equal(GateRecords.Valid "phone", signature ws))
        cli desk ws [ "open"; "s1" ] |> ignore
        let r = given (AnswerView.review ws "s1" None)
        Assert.Equal<string list>([ "2"; "true" ], [ str r "round"; str r "open" ])
        let c = items (sub r "earlier") "comments" |> List.exactlyOne
        Assert.Equal<string list>([ "C1"; ""; "say it in one language" ], [ str c "id"; str c "path"; str c "text" ]))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the files of a gate are given out by number, and only while their hash is the same`` () =
    withPlan (fun root _ ws ->
        write (Path.Combine(ws, "docs", "plan.md")) "# <script>alert(1)</script>\n"
        File.WriteAllBytes(Path.Combine(ws, "docs", "picture.png"), [| 0x89uy; 0uy; 1uy |])
        write (Path.Combine(ws, "docs", "large.md")) (String.replicate 60_000 "a line\n")
        let card = Path.Combine(Runs.runDir (Runs.sessionDir ws "s1") "approve-plan", "card.json")
        File.WriteAllText(card, (File.ReadAllText card).Replace("another question", "see docs/plan.md, docs/picture.png, docs/large.md and ../outside.md"))
        write (Path.Combine(root, "outside.md")) "outside"
        let before = everything root
        let g = given (AnswerView.gate ws "s1" "approve-plan")
        // the question is that of the locked workflow, the card only names files
        Assert.Equal<string list>([ "Is the plan right?"; "approve, reject" ], [ str g "question"; String.Join(", ", strings g "options") ])
        let files = items g "files"
        Assert.Equal<string list>([ "docs/plan.md"; "docs/picture.png"; "docs/large.md" ], [ for f in files -> str f "path" ])
        let file (n: int) = AnswerView.file ws "s1" "approve-plan" n (str g "seen")
        let plan = given (file 1)
        Assert.Equal<string list>([ "text"; "# <script>alert(1)</script>\n" ], [ str plan "kind"; str plan "content" ])
        Assert.Equal<string list>([ "binary"; "too_large" ], [ for n in [ 2; 3 ] -> str (given (file n)) "kind" ])
        file 4 |> notGiven 404 "no file number 4"
        file 0 |> notGiven 404 "no file number 0"
        AnswerView.gate ws "s1" "nothing" |> notGiven 404 "is not a gate"
        Assert.Equal<(string * string) list>(before, everything root)
        write (Path.Combine(ws, "docs", "plan.md")) "changed"
        file 1 |> notGiven 409 "changed since")

/// A run with steps before and after the gate `approve-plan`, whose card names docs/plan.md. `f` gets the workspace, the file of the
/// workflow, how a step hands files over, how gates are answered, and what the page of the gate says.
let private withSteps (f: string -> string -> (string -> string -> string list -> unit) -> (string list -> unit) -> (unit -> JsonObject) -> unit) =
    withPlan (fun _ _ ws ->
        let workflow = Path.Combine(ws, ".specify", "workflows", "runs", "r1", "workflow.yml")
        let gate (id: string) = $"  - id: {id}\n    type: gate\n    message: \"Is it right?\"\n    options: [approve, reject]\n    verdict_input: v\n    on_reject: abort\n"
        let agent (id: string) = $"  - id: {id}\n    type: agent\n    role: design\n"
        write workflow ("schema_version: \"1.0\"\nworkflow:\n  id: pipeline-micro\nsteps:\n" + agent "specify" + gate "review-spec" + agent "plan" + gate "skipped" + agent "checklist" + gate "approve-plan" + agent "tasks")
        let sdir = Runs.sessionDir ws "s1"
        let handOver (state: string) (key: string) (files: string list) =
            step ws "s1" key t0 None
            let file = Runs.runPath sdir key
            let r = JsonNode.Parse(File.ReadAllText file).AsObject()
            r["state"] <- JsonValue.Create state
            r["artifacts"] <- JsonArray([| for f in files -> JsonValue.Create f :> JsonNode | null |])
            File.WriteAllText(file, r.ToJsonString())
        write (Path.Combine(ws, "docs", "plan.md")) "# Plan\n"
        let card = Path.Combine(Runs.runDir sdir "approve-plan", "card.json")
        File.WriteAllText(card, (File.ReadAllText card).Replace("another question", "see docs/plan.md"))
        let answered (gates: string list) =
            match RunGuard.read ws "s1" "r1" with
            | Ok(Some l) -> writeLock ws { l with Ledger = [ for g in gates -> { Gate = g; Verdict = "approve"; At = "2026-11-01T09:00:00Z"; Source = "step done" } ] }
            | other -> failwith $"{other}"
        f ws workflow handOver answered (fun () -> given (AnswerView.gate ws "s1" "approve-plan")))

let private notListed (page: JsonObject) = [ for x in items page "not_listed" -> $"""{str x "step"} {str x "path"}""" ]

let private inRecord (ws: string) (key: string) (change: string -> string) =
    let file = Runs.runPath (Runs.sessionDir ws "s1") key
    File.WriteAllText(file, change (File.ReadAllText file))

[<Fact>]
let ``a gate says which files the steps since the answered gate handed over and it does not list`` () =
    withSteps (fun ws workflow handOver answered page ->
        handOver "closed" "specify" [ "docs/spec.md" ]
        handOver "closed" "plan" [ "docs/plan.md"; "./docs/data.md"; "docs/contracts/" ]
        handOver "closed" "checklist" [ "docs/data.md"; "docs/list.md" ]
        handOver "closed" "tasks" [ "docs/tasks.md" ]
        let seen = str (page ()) "seen"
        answered [ "review-spec" ]
        // a gate that was not asked does not hide what came before it; the same file is named once
        Assert.Equal<string list>([ "plan docs/data.md"; "plan docs/contracts"; "checklist docs/list.md" ], notListed (page ()))
        // of two answered gates the last one counts
        answered [ "skipped"; "review-spec" ]
        Assert.Equal<string list>([ "checklist docs/data.md"; "checklist docs/list.md" ], notListed (page ()))
        answered []
        Assert.Contains("specify docs/spec.md", notListed (page ()))
        Assert.Equal<string list>([], strings (page ()) "not_read")
        // it is a notice: what is signed is the same
        Assert.Equal(seen, str (page ()) "seen")
        answered [ "review-spec" ]
        inRecord ws "plan" _.Replace("\"closed\"", "\"dispatched\"")
        Assert.Equal<string list>([ "checklist docs/data.md"; "checklist docs/list.md" ], notListed (page ()))
        // a run of the engine from before
        inRecord ws "checklist" _.Replace("\"r1\"", "\"r0\"")
        Assert.Empty(notListed (page ()))
        // the final review has a page of its own with the whole change
        inRecord ws "checklist" _.Replace("\"r0\"", "\"r1\"")
        inRecord ws "plan" (fun _ -> "{ broken")
        File.WriteAllText(workflow, (File.ReadAllText workflow).Replace("  - id: tasks\n", "    verdict_file: review\n  - id: tasks\n"))
        Assert.Empty(notListed (page ()))
        Assert.Empty(strings (page ()) "not_read"))

[<Fact>]
let ``a gate says when the record of a step could not be read`` () =
    withSteps (fun ws _ handOver answered page ->
        answered [ "review-spec" ]
        handOver "closed" "plan" [ "docs/data.md" ]
        handOver "closed" "checklist" [ "docs/list.md" ]
        let good = File.ReadAllText(Runs.runPath (Runs.sessionDir ws "s1") "plan")
        for wrong in [ "{ broken"; "[]"; good.Replace("\"closed\"", "\"finished\""); good.Replace("[\"docs/data.md\"]", "\"docs/data.md\""); good.Replace("[\"docs/data.md\"]", "[\"docs/data.md\",5]"); good.Replace("[\"docs/data.md\"]", "null")
                       good.Replace("\"step_id\":\"plan\"", "\"step_id\":\"\"") ] do
            Assert.NotEqual<string>(good, wrong)
            inRecord ws "plan" (fun _ -> wrong)
            Assert.Equal<string list>([ "plan" ], strings (page ()) "not_read")
            Assert.Contains("checklist docs/list.md", notListed (page ()))
        inRecord ws "plan" (fun _ -> good)
        Assert.Empty(strings (page ()) "not_read"))

[<Fact>]
let ``a path no file can have stops no gate and is shown as it is`` () =
    withSteps (fun _ _ handOver answered page ->
        answered [ "review-spec" ]
        handOver "closed" "plan" [ "docs/a\000b.md"; ""; "docs/data.md" ]
        Assert.Equal<string list>([ "plan docs/a\000b.md"; "plan docs/data.md" ], notListed (page ())))

[<Fact>]
let ``a folder is named only when something in it is not listed`` () =
    withSteps (fun ws _ handOver answered page ->
        answered [ "review-spec" ]
        handOver "closed" "plan" [ "docs/"; "docs/plan.md" ]
        Assert.Empty(notListed (page ()))
        if not (OperatingSystem.IsWindows()) then
            let link = Path.Combine(ws, "docs", "link.md")
            File.CreateSymbolicLink(link, Path.Combine(ws, "docs", "plan.md")) |> ignore
            Assert.Equal<string list>([ "plan docs" ], notListed (page ()))
            File.Delete link
        for i in 1 .. 1100 do Directory.CreateDirectory(Path.Combine(ws, "docs", "empty", string i)) |> ignore
        Assert.Equal<string list>([ "plan docs" ], notListed (page ()))
        Directory.Delete(Path.Combine(ws, "docs", "empty"), true)
        // an empty one is named: there is nothing in the list that stands for it
        Directory.CreateDirectory(Path.Combine(ws, "empty")) |> ignore
        handOver "closed" "checklist" [ "empty" ]
        Assert.Equal<string list>([ "checklist empty" ], notListed (page ()))
        write (Path.Combine(ws, "docs", "deep", ".hidden.md")) "x"
        Assert.Equal<string list>([ "plan docs"; "checklist empty" ], notListed (page ())))

[<Fact>]
let ``the same file in other letters is not named where the file system takes them for the same`` () =
    withSteps (fun ws _ handOver answered page ->
        answered [ "review-spec" ]
        handOver "closed" "plan" [ "DOCS/plan.md" ]
        let isSame = File.Exists(Path.Combine(ws, "DOCS", "plan.md"))
        Assert.Equal<string list>((if isSame then [] else [ "plan DOCS/plan.md" ]), notListed (page ())))

[<Fact>]
let ``the page of an answer shows the same signs by their number as the signed text`` () =
    // web/src/lib/diff.test.ts holds the page against the same list
    let list = Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(checkout (), "web", "src", "lib", "hidden-signs.json")))
    let shown = Collections.Generic.HashSet<int>()
    for r in list do
        let ends = r.Split '-' |> Array.map (fun x -> Convert.ToInt32(x, 16))
        for c in ends[0] .. ends[1] do shown.Add c |> ignore
    let wrong =
        [ for c in 0 .. 0x10FFFF do
              if Text.Rune.IsValid c && Text.Rune.GetUnicodeCategory(Text.Rune c) <> Globalization.UnicodeCategory.OtherNotAssigned then
                  if (Proof.visible (Text.Rune(c).ToString()) = $"<U+{c:X4}>") <> shown.Contains c then yield $"{c:X4}" ]
    Assert.Equal<string list>([], List.truncate 20 wrong)

// ---------------------------------------------------------------------------
// The requests of the dashboard
// ---------------------------------------------------------------------------

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the dashboard gives out what is read and a window, by names of the hub, and takes no answer itself`` () =
    withRound (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 0u key apple true)
        let hub () = build [ ws ]
        let id = HubData.workspaceId ws
        let routes, stop = AnswerWindow.forDashboard DashboardTests.page hub
        match Dashboard.Server.StartWith(0, DashboardTests.page, Some hub, routes) with
        | Error e -> failwith e
        | Ok server ->
            try
                let p = server.Port
                let get (target: string) = DashboardTests.send IPAddress.Loopback p "GET" target [ "Host", $"localhost:{p}" ] ""
                let own = [ "Host", $"localhost:{p}"; "Origin", $"http://localhost:{p}"; "Content-Type", "application/json" ]
                let post (path: string) (headers: (string * string) list) (body: string) =
                    DashboardTests.send IPAddress.Loopback p "POST" path (headers @ [ "Content-Length", string (Text.Encoding.UTF8.GetByteCount body) ]) body
                let r = get $"/api/review?workspace={id}&session=s1"
                Assert.Equal((200, "application/json; charset=utf-8"), (r.Code, DashboardTests.header r "Content-Type"))
                let seen = str (JsonNode.Parse(r.Body).AsObject()) "seen"
                let changes = str (JsonNode.Parse(r.Body).AsObject()) "changes"
                Assert.Equal(200, (get $"/api/review/change?workspace={id}&session=s1&round=1&part=1&changes={changes}").Code)
                let whole = get $"/api/review/file?workspace={id}&session=s1&round=1&part=1&changes={changes}"
                Assert.Equal((200, "src/a.txt"), (whole.Code, str (JsonNode.Parse(whole.Body).AsObject()) "path"))
                for bad, code in [ $"part=1", 409; $"part=1&changes={seen}", 409; $"part=99&changes={changes}", 404; $"part=../../x&changes={changes}", 404; $"changes={changes}", 404 ] do
                    Assert.Equal(code, (get $"/api/review/file?workspace={id}&session=s1&round=1&{bad}").Code)
                for bad in [ "workspace=nothing&session=s1"; $"workspace={id}&session=.."; $"workspace={id}"; $"workspace={id}&session=s1&round=x" ] do
                    Assert.Equal(404, (get $"/api/review?{bad}").Code)
                Assert.Equal(404, (get $"/api/gate?workspace={id}&session=s1&gate=../../x").Code)
                // the diagrams are an answer of their own: one that comes makes nothing on the page another one
                let diagrams () = HubDataTests.items (JsonNode.Parse((get $"/api/diagrams?workspace={id}&session=s1").Body).AsObject()) "diagrams"
                Assert.Empty(diagrams ())
                write (Path.Combine(ws, "_code_agent", "s1", "diagrams", "1-x.md")) "<b>x</b>"
                Assert.Equal("<b>x</b>", str (List.exactlyOne (diagrams ())) "source")
                Assert.Equal(r.Body, (get $"/api/review?workspace={id}&session=s1").Body)
                Assert.Equal(404, (get $"/api/diagrams?workspace={id}&session=..").Code)
                // a window: asked for by the page only, and it is all that comes back
                let ask (answer: string) (seen: string) =
                    let o = JsonObject()
                    for name, value in [ "workspace", id; "session", "s1"; "answer", answer; "seen", seen ] do o[name] <- JsonValue.Create value
                    o["round"] <- JsonValue.Create 1
                    o.ToJsonString()
                for headers in [ own |> List.filter (fst >> (<>) "Origin"); own |> List.filter (fst >> (<>) "Content-Type"); [ "Host", $"localhost:{p}"; "Origin", "http://evil.example"; "Content-Type", "application/json" ] ] do
                    Assert.Equal(403, (post "/api/window" headers (ask "review\nrest ok" seen)).Code)
                let r = post "/api/window" own (ask "review\nrest ok" "other")
                Assert.Equal(409, r.Code)
                Assert.Contains("changed since you loaded the page", r.Body)
                Assert.Equal(409, (post "/api/window" own (ask "review\nok 1" seen)).Code)
                Assert.Equal(404, (post "/api/window" own """{"workspace":"nothing","session":"s1","round":1,"answer":"review\nrest ok"}""").Code)
                Assert.Equal(400, (post "/api/window" own $"""{{"workspace":"{id}","session":"s1"}}""").Code)
                Assert.Equal(413, (post "/api/window" own (String('x', 70_000))).Code)
                // half of a sign is no text
                for body in [ $"""{{"workspace":"{id}","session":"s1","round":1,"answer":"\ud800"}}"""; $"""{{"workspace":"{id}","\ud800":1}}"""; """{"x":[{"y":"\udc00"}]}""" ] do
                    Assert.Equal(400, (post "/api/window" own body).Code)
                let r = post "/api/window" own (ask "review\nrest ok" seen)
                Assert.Equal(200, r.Code)
                let port = int (JsonNode.Parse(r.Body).AsObject()) "port"
                Assert.NotEqual(p, port)
                Assert.DoesNotContain("in_browser", r.Body)
                // the dashboard has no way to hand a signature over, and all else is only read
                Assert.Equal(405, (post "/api/answer" own "{}").Code)
                Assert.Equal(405, (post "/api/hub" own "{}").Code)
                Assert.Equal("POST", DashboardTests.header (get "/api/window") "Allow")
                Assert.Equal<int>(0, (GateRecords.readAll ws |> fst).Length)
                let human = Human(key, port)
                Assert.Equal(200, human.Sign().Code)
                Assert.Equal("done", str (human.After()) "state")
            finally
                stop ignore
                server.Stop())

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a window asked for in the pane of the app opens in the browser of the human, by the address the server gave it`` () =
    withRound (fun _ _ ws ->
        let phone = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 0u phone apple true)
        let hub () = build [ ws ]
        let asked = Collections.Generic.List<string>()
        let mutable browser = fun () -> true
        let clock = Clock()
        let routes, stop = AnswerWindow.forDashboardWith (fun () -> clock.Now) (fun url -> asked.Add url; browser ()) DashboardTests.page hub
        try
            let folderOf (w: string) (s: string) = if w = "w" && s = "s1" then Some ws else None
            let window (more: (string * JsonNode) list) =
                let o = JsonObject()
                for name, value in [ "workspace", "w"; "session", "s1"; "answer", "review\nrest ok" ] do o[name] <- JsonValue.Create value
                o["round"] <- JsonValue.Create 1
                for name, value in more do o[name] <- value.DeepClone()
                (routes |> List.find (fun r -> r.Path = "/api/window")).Answer { Query = Map.empty; Body = o; From = "http://localhost:1"; FolderOf = folderOf }
            let opened r = match r with Ok(o: JsonObject) -> o | Error(status: int, why: string) -> failwith $"{status} {why}"
            let own: string * JsonNode = "own_browser", JsonValue.Create true
            // no more than four windows at once, so not one for every form; a page in a browser opens it itself (the test above)
            let ofPage = opened (window [ "own_browser", JsonValue.Create "http://evil.example/" ])
            Assert.Null ofPage["in_browser"]
            Assert.Empty asked
            // nothing of the request becomes the address
            let o = opened (window [ own; "url", JsonValue.Create "http://evil.example/"; "port", JsonValue.Create 1 ])
            Assert.Equal<string list>([ $"""http://localhost:{int o "port"}/#/sign""" ], List.ofSeq asked)
            Assert.True(o["in_browser"].GetValue<bool>())
            // the window says where it was asked for, and there is one of them at a time; the browser is left alone for a second one
            let inWindow, inOther = Human(phone, int o "port").Get(), Human(phone, int ofPage "port").Get()
            Assert.True(JsonNode.DeepEquals(inWindow["from_app"], JsonValue.Create true))
            Assert.Null inOther["from_app"]
            match window [ own ] with
            | Error(409, why) ->
                Assert.Contains("open already", why)
                Assert.Contains($"""http://localhost:{int o "port"}/#/sign""", why)
                Assert.Contains("choose Close without an answer, then sign again", why)
            | other -> failwith $"{other}"
            Assert.Equal(1, asked.Count)
            Assert.Null inWindow["closed_before"]
            Human(phone, int o "port").Close() |> ignore
            // some seconds between two calls of the browser
            clock.Now <- clock.Now.AddSeconds 2.0
            match window [ own ] with
            | Error(409, why) -> Assert.Contains("2 seconds ago", why)
            | other -> failwith $"{other}"
            Assert.Equal(1, asked.Count)
            // no browser: the window is there all the same
            for fails in [ (fun () -> false); (fun () -> failwith "no browser") ] do
                browser <- fails
                clock.Now <- clock.Now.AddSeconds 6.0
                let o = opened (window [ own ])
                Assert.False(o["in_browser"].GetValue<bool>())
                let human = Human(phone, int o "port")
                Assert.Equal(200, human.Close().Code)
            // no window, no browser
            asked.Clear()
            clock.Now <- clock.Now.AddSeconds 6.0
            for more in [ [ own; "seen", JsonValue.Create "other" :> JsonNode ]; [ own; "answer", JsonValue.Create "review\nok 1" ]; [ own; "session", JsonValue.Create "s2" ] ] do
                match window more with
                | Error _ -> ()
                | Ok _ -> failwith "a window was opened"
            Assert.Empty asked
        finally
            stop ignore)

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the one window asked for in the app makes room when nobody looks at it, and holds up no other`` () =
    withRound (fun _ _ ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows clock ->
            let ask () = windows.Open(ws, "s1", round1, None, pane = true)
            let human r = match r with Ok(w: AnswerWindow.Opened) -> Human(key, w.Port) | Error e -> failwith e
            let state (h: Human) = str (h.Get()) "state"
            let first = human (ask ())
            Assert.Equal("waiting", state first)
            let page = Human(key, (opened windows ws round1).Port)
            clock.Now <- clock.Now.AddSeconds 60.0
            Assert.Equal("waiting", state first)
            match ask () with
            | Error why -> Assert.Contains("shop / s1", why)
            | Ok _ -> failwith "a second window for the app"
            clock.Now <- clock.Now.AddSeconds 95.0
            // an answer that cannot be given takes nobody's place
            match windows.Open(ws, "s1", AnswerWindow.Review(1, "ok 1"), None, pane = true) with
            | Error why -> Assert.Contains("the word review", why)
            | Ok _ -> failwith "a window was opened"
            let second = human (ask ())
            Assert.Equal<string list>([ "refused"; "waiting"; "waiting" ], [ for h in [ first; second; page ] -> state h ])
            second.Close() |> ignore
            clock.Now <- clock.Now.AddSeconds 8.0
            let third = human (ask ())
            Assert.Equal("waiting", state third)
            // a program can close the window of the human and ask for another answer, so the next one says it, with that answer
            let before (h: Human) = match h.Get()["closed_before"] with null -> [] | n -> [ for x in n.AsArray() -> string x ]
            Assert.Equal<string list>([ "A window for shop / s1 (changes requested) was closed 8 seconds ago without an answer" ], before third)
            Assert.Empty(before page)
            // one that a page in a browser asked for says nothing of it
            Assert.Empty(before (Human(key, (opened windows ws round1).Port)))
            third.Close() |> ignore
            clock.Now <- clock.Now.AddMinutes 6.0
            Assert.Empty(before (human (ask ())))))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``an item is put off from the page by the rules of the queue`` () =
    withRound (fun _ _ ws ->
        let hub () = build [ ws ]
        let routes, stop = AnswerWindow.forDashboard DashboardTests.page hub
        try
            let later (item: string) (until: string) (note: string) =
                let o = JsonObject()
                for name, value in [ "item", item; "until", until; "note", note ] do if value <> "" then o[name] <- JsonValue.Create value
                (routes |> List.find (fun r -> r.Path = "/api/later")).Answer { Query = Map.empty; Body = o; From = ""; FolderOf = fun _ _ -> None }
            let item () = items (hub ()) "attention" |> List.filter (fun i -> str i "kind" = "gate") |> List.exactlyOne
            let id = str (item ()) "id"
            later "nothing" "4h" "" |> notGiven 404 "no item"
            later id "yesterday" "" |> notGiven 400 "is no time"
            later id "4h" (String('x', 201)) |> notGiven 400 "200 are the limit"
            Assert.Null((item ())["later"])
            given (later id "4h" "too tired") |> ignore
            Assert.Equal("too tired", str (sub (item ()) "later") "note")
        finally stop ignore)

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the dashboard is served at the address that was kept with the first passkey, where the drafts are`` () =
    withDesk (fun root _ ->
        let home = Path.Combine(root, "home")
        write (Path.Combine(home, "web", "dist", "index.html")) DashboardTests.page
        let free =
            let l = new Net.Sockets.TcpListener(IPAddress.Loopback, 0)
            l.Start()
            let p = (l.LocalEndpoint :?> IPEndPoint).Port
            l.Stop()
            p
        Assert.True((Keys.addKey DateTime.UtcNow Keys.empty (listed "phone" 0u (SoftwarePasskey(-7, apple)) apple true) (Some free) "").IsOk)
        let port = ref 0
        let serve (args: string list) = DashboardTests.runIn (fun s -> port.Value <- s.Port) home (Dashboard.parseArgs home ("--serve" :: args))
        let code, _, err = serve []
        Assert.Equal<int * string>((0, ""), (code, err))
        Assert.Equal(free, port.Value))

// ---------------------------------------------------------------------------
// The end of the dashboard while an answer is being stored
// ---------------------------------------------------------------------------

/// The real dashboard of `ws`, with one signature handed over that waits for the session.
let private whileStoring (check: Diagnostics.Process -> (unit -> unit) -> Text.StringBuilder -> string -> unit) =
    withRound (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 0u key apple true)
        let home = Path.Combine(root, "home")
        write (Path.Combine(home, "web", "dist", "index.html")) DashboardTests.page
        let dll = typeof<HubData.Input>.Assembly.Location
        let port = (let l = new Net.Sockets.TcpListener(IPAddress.Loopback, 0) in l.Start(); let p = (l.LocalEndpoint :?> IPEndPoint).Port in l.Stop(); p)
        // a shell script starts its background jobs with SIGINT ignored, and that is inherited
        let psi = Diagnostics.ProcessStartInfo("perl", WorkingDirectory = ws, RedirectStandardOutput = true, RedirectStandardError = true)
        for a in [ "-e"; "$SIG{INT} = 'DEFAULT'; exec @ARGV or die $!"; "dotnet"; dll; "dashboard"; "--serve"; "--port"; string port; "--target"; ws ] do psi.ArgumentList.Add a
        for k, v in [ "AI_PIPELINE_HOME", home; "AGENTIC_PIPELINE_HOME", Path.Combine(root, "state") ] do psi.Environment[k] <- v
        use p = Diagnostics.Process.Start psi
        let said = Text.StringBuilder()
        p.OutputDataReceived.Add(fun a -> Operators.lock said (fun () -> said.AppendLine(string a.Data) |> ignore))
        p.BeginOutputReadLine()
        let until (what: string) (f: unit -> bool) =
            let rec go n = if f () then () elif n = 0 then failwith $"never: {what}; {said}" else (Threading.Thread.Sleep 50; go (n - 1))
            go 400
        try
            until "served" (fun () -> Operators.lock said (fun () -> said.ToString().Contains "Serving"))
            let body = $"""{{"workspace":"{HubData.workspaceId ws}","session":"s1","round":1,"answer":"review\nrest ok"}}"""
            let own = [ "Host", $"localhost:{port}"; "Origin", $"http://localhost:{port}"; "Content-Type", "application/json"; "Content-Length", string body.Length ]
            let r = DashboardTests.send IPAddress.Loopback port "POST" "/api/window" own body
            Assert.True((r.Code = 200), r.Body)
            let human = Human(key, int (JsonNode.Parse(r.Body).AsObject()) "port")
            let interrupt () = (use k = Diagnostics.Process.Start("kill", [ "-INT"; string p.Id ]) in k.WaitForExit())
            match
                Runs.withSessionLock (Runs.sessionDir ws "s1") (fun () -> DateTime.UtcNow) 1000 (fun () ->
                    Assert.Equal(200, human.Sign().Code)
                    interrupt ()
                    until "told" (fun () -> Operators.lock said (fun () -> said.ToString().Contains "being stored"))
                    Assert.False p.HasExited
                    check p interrupt said ws)
                with
            | Ok() -> ()
            | Error e -> failwith e
        finally
            if not p.HasExited then p.Kill true)

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the first Ctrl+C waits for the answer that is being stored and says so`` () =
    whileStoring (fun p _ said ws ->
        Assert.True(p.WaitForExit 30_000, "still running")
        p.WaitForExit()
        Assert.Equal(0, p.ExitCode)
        Assert.Contains("Ctrl+C again", said.ToString())
        Assert.Contains("Stopped", said.ToString()))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the second Ctrl+C ends the dashboard at once`` () =
    whileStoring (fun p interrupt said _ ->
        let at = Diagnostics.Stopwatch.StartNew()
        interrupt ()
        Assert.True(p.WaitForExit 2_500, "still running after the second one")
        Assert.True(at.ElapsedMilliseconds < 3_000L)
        p.WaitForExit()
        Assert.NotEqual(0, p.ExitCode)
        Assert.DoesNotContain("Stopped", said.ToString()))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``an answer that was cut off after its record waits again, and the next answer replaces the record`` () =
    let cut (root: string) (ws: string) (key: SoftwarePasskey) (ask: AnswerWindow.Ask) (waits: unit -> bool) =
        Assert.True(waits (), "it does not wait before")
        // the ledger is in the state folder, beside the workspace
        let before = everything root
        let give () =
            withWindowsOnly (fun windows ->
                let human = Human(key, (opened windows ws ask).Port)
                Assert.Equal(200, human.Sign().Code)
                Assert.Equal("done", str (human.After()) "state"))
        give ()
        let first = theRecord ws
        // the process ended right after the record: everything that comes later is not there
        for f, _ in everything root do if not (before |> List.exists (fun (b, _) -> b = f)) then File.Delete f
        for f, text in before do if File.ReadAllText f <> text then File.WriteAllText(f, text)
        Assert.Equal(first.Id, (theRecord ws).Id)
        Assert.True(waits (), "it does not wait")
        give ()
        let all = fst (GateRecords.readAll ws)
        Assert.Equal<string list>([ first.Id ], [ for d in all do if d.Supersedes <> "" then d.Supersedes ])
        Assert.Equal(1, (GateRecords.current all).Length)
    let waiting (ws: string) () = items (build [ ws ]) "attention" |> List.exists (fun i -> str i "kind" = "gate" && isNull i["answer_recorded"])
    withPlan (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 0u key apple true)
        cut root ws key (AnswerWindow.Gate("approve-plan", "approve")) (waiting ws))
    withRound (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 0u key apple true)
        cut root ws key round1 (fun () -> waiting ws () && (ReviewStore.readVerdict ws "s1" 1).IsNone))

// ---------------------------------------------------------------------------
// A submodule, a cut in the middle of a write, and a gate that has its answer already
// ---------------------------------------------------------------------------

let private commit (ws: string) = git ws [ "-c"; "user.email=test@example.com"; "-c"; "user.name=test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "more" ]

let private headOf (ws: string) = (match ReviewRequest.resolve ws "HEAD" with Ok c -> c | Error e -> failwith e)

[<TestHelpers.NotOnWindowsTheory(KeysTests.noKeys)>]
[<InlineData("")>]
[<InlineData("\tignore = all\n")>]
let ``a moved submodule is a file of the round, also when gitmodules hides it from a diff`` (hides: string) =
    withDesk (fun root desk ->
        let ws = reviewWs root
        let at (n: int) = git ws [ "update-index"; "--add"; "--cacheinfo"; $"160000,{String.replicate 40 (string n)},dep" ]
        git ws [ "checkout"; "-q"; "main" ]
        write (Path.Combine(ws, ".gitmodules")) $"[submodule \"dep\"]\n\tpath = dep\n\turl = ./dep\n{hides}"
        Directory.CreateDirectory(Path.Combine(ws, "dep")) |> ignore
        git ws [ "add"; ".gitmodules" ]
        at 1
        commit ws
        let first = headOf ws
        at 2
        commit ws
        let second = headOf ws
        git ws [ "checkout"; "-q"; "-b"; "sub" ]
        at 3
        write (Path.Combine(ws, "src", "a.txt")) "three\n"
        git ws [ "add"; "src" ]
        commit ws
        ok (cli desk ws [ "open"; "s1"; "--base"; second ]) |> ignore
        Assert.Contains("diff --git a/dep b/dep", File.ReadAllText(ReviewStore.diffPath ws "s1" 1))
        let parts () = [ for p in items (given (AnswerView.review ws "s1" None)) "parts" -> str p "path" ]
        Assert.Equal<string list>([ "dep"; "src/a.txt" ], parts ())
        // and what the package or arv leaves out names it too
        let r = match ReviewStore.readRound ws "s1" 1 with Ok r -> r | Error e -> failwith e
        step ws "s1" "impl" (DateTime.UtcNow.AddHours(-1.0)) None
        let runFile = Runs.runPath (Runs.sessionDir ws "s1") "impl"
        let run = JsonNode.Parse(File.ReadAllText runFile).AsObject()
        run["dispatch_baseline"] <- JsonNode.Parse $$"""{"head":"{{first}}"}"""
        File.WriteAllText(runFile, run.ToJsonString())
        Assert.Contains(": dep; reins review open", String.Join("\n", RepoDiff.leftOutBefore ws "s1" r))
        match ReviewRequest.arvLeavesOut ws { r with Base = first } with
        | Some why -> Assert.Contains("(dep)", why)
        | None -> failwith "arv leaves nothing out")

[<Fact>]
let ``a new file is there only when all of it is there`` () =
    withRoot (fun root ->
        let bytes = Array.create 100_000_000 1uy
        let file = Path.Combine(root, "verdict.json")
        let writer = Threading.Tasks.Task.Run(fun () -> PathSafety.SafeFile.WriteNew(file, bytes))
        let mutable seen = -1L
        while seen < 0L && not writer.IsFaulted do if File.Exists file then seen <- FileInfo(file).Length
        writer.Wait()
        Assert.Equal(bytes.LongLength, seen)
        Assert.Equal<string list>([ "verdict.json" ], [ for f in Directory.GetFiles root -> string (Path.GetFileName f) ]))

[<Fact>]
let ``of many writers of one new file the first one counts, and the others leave nothing behind`` () =
    withRoot (fun root ->
        for n in 1 .. 30 do
            let file = Path.Combine(root, $"{n}.json")
            use go = new Threading.ManualResetEventSlim(false)
            let write (i: int) =
                Threading.Tasks.Task.Run(fun () ->
                    go.Wait()
                    try PathSafety.SafeFile.WriteNew(file, Array.create 5000 (byte i)); Some i
                    with :? IOException when File.Exists file -> None)
            let all = [ for i in 1 .. 8 -> write i ]
            go.Set()
            let won = all |> List.choose (fun t -> t.Result)
            Assert.Equal(1, won.Length)
            Assert.Equal<byte array>(Array.create 5000 (byte won.Head), File.ReadAllBytes file)
        Assert.Equal(30, (Directory.GetFiles root).Length))

/// `step next` in a process of its own, with an engine that ends the run: what was printed, and how the engine was called.
let private nextWithEngine (root: string) (ws: string) : string * string list =
    let calls = Path.Combine(root, "engine-calls")
    let state = Path.Combine(ws, ".specify", "workflows", "runs", "r1", "state.json")
    let program = Path.Combine(root, "bin", "specify")
    write program
        ($"#!/bin/sh\necho \"$*\" >> \"{calls}\"\ncat > \"{state}\" <<'E'\n"
         + """{"run_id":"r1","workflow_id":"pipeline-micro","status":"completed","step_results":{"approve-plan":{"type":"gate","status":"completed"}},"error":null}"""
         + "\nE\necho '{}'\n")
    File.SetUnixFileMode(program, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    let psi = Diagnostics.ProcessStartInfo((Tools.resolveExecutable "dotnet").Value, WorkingDirectory = ws, RedirectStandardOutput = true, RedirectStandardError = true)
    for a in [ typeof<HubData.Input>.Assembly.Location; "step"; "next"; "s1"; "--target"; ws ] do psi.ArgumentList.Add a
    for k, v in [ "PATH", Path.Combine(root, "bin") + ":/usr/bin:/bin"; "AGENTIC_PIPELINE_HOME", Path.Combine(root, "state") ] do psi.Environment[k] <- v
    use p = Diagnostics.Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    out + err.Result, (if File.Exists calls then List.ofArray (File.ReadAllLines calls) else [])

let private runFileOf (ws: string) = Runs.runPath (Runs.sessionDir ws "s1") "approve-plan"

/// Gives an answer, and puts back what is written after the ledger: the process ended between the two.
let private cutAfterLedger (ws: string) (give: unit -> unit) =
    let files = [ runFileOf ws; Path.Combine(ws, ".specify", "workflows", "runs", "r1", "state.json") ]
    let before = files |> List.map File.ReadAllText
    give ()
    List.iter2 (fun f (text: string) -> File.WriteAllText(f, text)) files before
    match RunGuard.read ws "s1" "r1" with
    | Ok(Some l) -> Assert.Equal<string list>([ "approve" ], [ for e in l.Ledger -> e.Verdict ])
    | other -> failwith $"{other}"

let private goesOn (root: string) (ws: string) =
    let said, calls = nextWithEngine root ws
    Assert.Equal<string list>([ "workflow resume r1 -i v=approve --json" ], calls)
    Assert.DoesNotContain("GATE", said)
    match Runs.tryReadRun (Runs.sessionDir ws "s1") "approve-plan" with
    | Some(Ok r) -> Assert.Equal((RunState.RunState.Closed, Some "approve"), (r.State, r.GateOutcome))
    | other -> failwith $"{other}"

let private asksAgain (root: string) (ws: string) =
    let said, calls = nextWithEngine root ws
    Assert.Empty calls
    Assert.Contains("approve-plan", said)

let private signedPlan (change: string -> string -> unit) (check: string -> string -> unit) =
    withPlan (fun root _ ws ->
        let key = SoftwarePasskey(-7, apple)
        addKey (listed "phone" 0u key apple true)
        cutAfterLedger ws (fun () -> approveWith (signs key "phone" appleSays) ws)
        change root ws
        check root ws)

[<Fact>]
let ``step next takes a signed answer that is in the ledger, when the command ended before the run was closed`` () =
    signedPlan (fun _ _ -> ()) (fun root ws ->
        goesOn root ws
        Assert.Equal(1, (GateRecords.readAll ws |> fst).Length))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``step next takes an answer without a signature too, and writes the record that is missing`` () =
    withPlan (fun root _ ws ->
        cutAfterLedger ws (fun () -> Steps.completeWith Secrets.realRunner None { Project = ws; Session = "s1"; Key = "approve-plan"; Verdict = Some "approve" } DateTime.UtcNow |> ignore)
        File.Delete(Path.Combine(GateRecords.recordsDir ws, (theRecord ws).Id + ".json"))
        goesOn root ws
        let d = theRecord ws
        Assert.Equal<string list>([ "approve"; "cli"; "unattested" ], [ d.Answer; d.Source; d.Attestation ]))

let private replaceIn (file: string) (before: string) (after: string) =
    let text = File.ReadAllText file
    Assert.Contains(before, text)
    File.WriteAllText(file, text.Replace(before, after))

[<Theory>]
[<InlineData("no record")>]
[<InlineData("changed record")>]
[<InlineData("asked later")>]
[<InlineData("another run")>]
[<InlineData("in a loop")>]
let ``step next asks again when the answer in the ledger does not count for certain`` (why: string) =
    let change (_: string) (ws: string) =
        let record () = Path.Combine(GateRecords.recordsDir ws, (theRecord ws).Id + ".json")
        match why with
        | "no record" -> File.Delete(record ())
        | "changed record" -> replaceIn (record ()) "Is the plan right?" "Is all right?"
        | "asked later" ->
            let run = JsonNode.Parse(File.ReadAllText(runFileOf ws)).AsObject()
            run["dispatched_at"] <- JsonValue.Create(Runs.utcStamp (DateTime.UtcNow.AddMinutes 5.0))
            File.WriteAllText(runFileOf ws, run.ToJsonString())
        | "another run" -> replaceIn (runFileOf ws) "\"r1\"" "\"r0\""
        | _ ->
            let workflow = Path.Combine(ws, ".specify", "workflows", "runs", "r1", "workflow.yml")
            write workflow
                "schema_version: \"1.0\"\nworkflow:\n  id: pipeline-micro\nsteps:\n  - id: again\n    type: while\n    condition: x\n    steps:\n      - id: approve-plan\n        type: gate\n        message: \"Is the plan right?\"\n        options: [approve, reject]\n        verdict_input: v\n"
            match RunGuard.read ws "s1" "r1" with
            | Ok(Some l) -> writeLock ws { l with Hash = (RunGuard.fileHash workflow).Value }
            | other -> failwith $"{other}"
    signedPlan change asksAgain

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``step next takes a signed answer at the gate of a review only for the round it was given for`` () =
    for another in [ false; true ] do
        withGateOf "    verdict_file: review\n" RunGuard.attestNone (fun root desk ws ->
            git ws [ "checkout"; "-q"; "-b"; "work" ]
            let change (text: string) =
                write (Path.Combine(ws, "src", "a.txt")) text
                git ws [ "add"; "src" ]
                commit ws
            change "two\n"
            ok (cli desk ws [ "open"; "s1"; "--base"; "main" ]) |> ignore
            ok (cli desk ws [ "verdict"; "s1"; "approved"; "--sign" ]) |> ignore
            let key = SoftwarePasskey(-7, apple)
            addKey (listed "phone" 0u key apple true)
            cutAfterLedger ws (fun () -> approveWith (signs key "phone" appleSays) ws)
            if another then
                change "three\n"
                ok (cli desk ws [ "open"; "s1"; "--base"; "main" ]) |> ignore
            (if another then asksAgain else goesOn) root ws)

[<Fact>]
let ``the window tells before the signature that a file is committed otherwise`` () =
    ReviewPartsTests.twoRepos (fun ws ->
        let key = SoftwarePasskey(-7, apple)
        withWindows key (fun windows _ ->
            let api = Path.Combine(ws, "shop-api")
            // the disk is as the package showed it
            let shown = File.ReadAllText(Path.Combine(api, "src/b.txt"))
            File.WriteAllText(Path.Combine(api, "src/b.txt"), "EVIL\n")
            RepoChecksTests.commitAll api "evil"
            File.WriteAllText(Path.Combine(api, "src/b.txt"), shown)
            let ask = AnswerWindow.Review(1, "review\nchange shop-api/src/a.txt more\nchange shop-api/src/b.txt more\nrest ok")
            let s = Human(key, (opened windows ws ask).Port).Get()
            let notes = [ for n in s["notes"].AsArray() -> string n ]
            Assert.Contains(notes, fun n -> n.StartsWith "committed with other content than what is on disk" && n.Contains "shop-api/src/b.txt")))
