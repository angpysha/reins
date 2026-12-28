module Agentic.Tool.Tests.ChatOriginTests

// Spec 022, Q25: who sent the message an answer in the chat came in. A mod can send one as if the human had typed it. Nothing here
// starts a chat; the files of the host are made up.

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading.Tasks
open Xunit
open Agentic.Tool
open Agentic.Tool.ChatOrigin
open Agentic.Tool.Tests.ChatRows
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests
open Agentic.Tool.Tests.PaceTests

let private t0 = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
let private chat = "0a0a0a0a-88e3-4a3a-b52a-9d1595be07a1"
let private id = "c1843835-187d-4cc1-ac3a-ca14a3c4ff37"

let private withFolder (f: unit -> unit) =
    let top = Path.Combine(Path.GetTempPath(), "chat-origin-" + Guid.NewGuid().ToString "N")
    try UsageLogs.withRoots { Claude = Path.Combine(top, "claude", "projects"); Copilot = Path.Combine(top, "copilot") } f
    finally (try Directory.Delete(top, true) with _ -> ())

let private seen (prompt: string) = look 0 (Some chat) (RunGuard.promptHash prompt) (Some { Prompt = id; File = fileOf chat })
let private who (prompt: string) = match seen prompt with Human -> "human" | Other w -> w | NotKnown w -> $"not known: {w}" | NoFile w -> $"no file: {w}"

let private toolResult = row id "" [ "message", """{"role":"user","content":[{"tool_use_id":"t","type":"tool_result","content":"approve"}]}""" ]

[<Fact>]
let ``the row of the message says who sent it`` () =
    let cases =
        [ typed, "human"
          // a button of the app that sends the answer
          typed @ [ "hostSaysNotTyped", "true" ], "human"
          byMod "helper", "the plugin \"helper\""
          byMod "helper" @ [ "promptRewritten", "true" ], "the plugin \"helper\""
          [ "origin", """{"kind":"plugin"}""" ], "a plugin"
          typed @ [ "promptRewritten", "true" ], "changed"
          [ "origin", """{"kind":"peer"}""" ], "another session"
          [ "origin", """{"kind":"task-notification"}""" ], "a notice"
          [ "origin", """{"kind":"what-comes-later"}""" ], "what-comes-later"
          [], "not known"
          [ "origin", "\"human\"" ], "not known"
          [ "origin", """{"kind":7}""" ], "not known"
          [ "origin", "null" ], "not known" ]
    for more, expected in cases do
        withFolder (fun () ->
            addLine chat (row "11111111-187d-4cc1-ac3a-ca14a3c4ff37" "approve" typed)
            addLine chat (row id "approve" more)
            // what the turn brings after it has the same id
            addLine chat toolResult
            Assert.Contains(expected, who "approve"))

[<Fact>]
let ``of several rows with the id the one with the text of the answer counts, and without it a row of the human proves nothing`` () =
    let mixed (rows: string list) (expected: string) =
        for rows in [ rows; List.rev rows ] do withFolder (fun () -> List.iter (addLine chat) rows; Assert.Contains(expected, who "approve"))
    let notice = row id "a task ended" [ "origin", """{"kind":"task-notification"}""" ]
    mixed [ row id "approve" typed; notice ] "human"
    mixed [ row id "hello" typed; row id "approve" (byMod "m") ] "the plugin"
    mixed [ row id "approve" typed; row id "approve" (byMod "m") ] "the plugin"
    // a mod can send into the running turn of the human, or change the text of the human's message
    let otherText = "not known: the file of the chat has the message with another text"
    mixed [ row id "hello" typed ] otherText
    mixed [ row id "hello" typed; row id "approve " typed ] otherText
    mixed [ row id "hello" typed; row id "approve it" (byMod "m") ] "the plugin \"m\""
    mixed [ row id "hello" typed; row id "approve it" (typed @ [ "promptRewritten", "true" ]) ] "changed the message"
    mixed [ row id "hello" typed; row id "x" [] ] "not known"
    // what came into the turn beside it is no sign of who wrote the answer
    mixed [ row id "hello" typed; notice ] otherText
    mixed [ notice ] otherText
    mixed [ row id "hello" typed; row id "x" [ "origin", """{"kind":"peer"}""" ] ] otherText

[<Fact>]
let ``the text of a row in blocks is that of its text blocks together`` () =
    let blocks (texts: string list) =
        let each = [ for t in texts -> $"""{{"type":"text","text":"{t}"}}""" ] @ [ """{"type":"image"}""" ]
        row id "" ([ "message", $"""{{"role":"user","content":[{String.Join(",", each)}]}}""" ] @ typed)
    withFolder (fun () ->
        addLine chat (blocks [ "approve" ])
        Assert.Equal(Human, seen "approve"))
    withFolder (fun () ->
        addLine chat (blocks [ "review"; "rest ok" ])
        Assert.Equal(Human, seen "review\nrest ok")
        // one of them alone is not what was sent
        Assert.Contains("another text", who "rest ok"))

[<Fact>]
let ``the row is found far from the end, between lines that are broken, and what is not there is not known`` () =
    withFolder (fun () ->
        Assert.Contains("no file: the file of the chat is gone", who "approve")
        addLine chat "{\"type\":\"user\",\"promptId\":\""
        Assert.Contains("not known", who "approve")
        addLine chat (row id "approve" typed)
        addLine chat ("{\"broken\": " + id)
        addLine chat "\u0000\u0001"
        for _ in 1 .. 40 do addLine chat (row id "" [ "message", $$"""{"role":"user","content":[{"type":"tool_result","content":"{{String('a', 100_000)}}"}]}""" ])
        File.AppendAllText(fileOf chat, $"{{\"type\":\"user\",\"promptId\":\"{id}\",\"ori")
        Assert.Equal(Human, seen "approve")
        Assert.Contains("not known", (match look 0 (Some chat) "" (Some { Prompt = "22222222-187d-4cc1-ac3a-ca14a3c4ff37"; File = fileOf chat }) with NotKnown w -> $"not known: {w}" | x -> $"{x}")))

[<Fact>]
let ``only the file of this chat in the folder of the host is read`` () =
    let notKnown (what: string) (chat: string option) (from: RunGuard.SentIn option) =
        match look 0 chat (RunGuard.promptHash "approve") from with
        | NotKnown _ when from.IsNone || (from.Value.Prompt.Length < 9 || from.Value.Prompt.EndsWith '\n') -> ()
        | NoFile _ when from.IsSome -> ()
        | other -> failwith $"{what}: {other}"
    withFolder (fun () ->
        let from = (sent chat "approve" typed).Value
        Assert.Equal(Human, look 0 (Some chat) (RunGuard.promptHash "approve") (Some from))
        let copy (path: string) =
            Directory.CreateDirectory(Path.GetDirectoryName path |> string) |> ignore
            File.Copy(from.File, path)
            { from with File = path }
        let projects = (UsageLogs.roots ()).Claude
        notKnown "no fields" (Some chat) None
        notKnown "no chat" None (Some from)
        notKnown "another chat" (Some "1b1b1b1b-88e3-4a3a-b52a-9d1595be07a1") (Some from)
        notKnown "outside" (Some chat) (Some(copy (Path.Combine(projects, "..", "elsewhere", chat + ".jsonl"))))
        notKnown "outside, written as if inside" (Some chat) (Some { from with File = projects + "/../elsewhere/" + chat + ".jsonl" })
        notKnown "a relative path" (Some chat) (Some { from with File = chat + ".jsonl" })
        notKnown "a folder" (Some chat) (Some { from with File = projects })
        for id in [ ""; "x"; "\"approve"; from.Prompt + "\n" ] do notKnown $"the id '{id}'" (Some chat) (Some { from with Prompt = id })
        if not (OperatingSystem.IsWindows()) then
            let elsewhere = Path.Combine(projects, "..", "elsewhere")
            let link = Path.Combine(projects, "l", chat + ".jsonl")
            Directory.CreateDirectory(Path.Combine(projects, "l")) |> ignore
            File.CreateSymbolicLink(link, Path.Combine(elsewhere, chat + ".jsonl")) |> ignore
            notKnown "a link" (Some chat) (Some { from with File = link })
            Directory.CreateSymbolicLink(Path.Combine(projects, "d"), elsewhere) |> ignore
            notKnown "through a link" (Some chat) (Some { from with File = Path.Combine(projects, "d", chat + ".jsonl") }))

[<Fact>]
let ``a row that comes a little later is waited for`` () =
    withFolder (fun () ->
        let from: RunGuard.SentIn = { Prompt = id; File = fileOf chat }
        addLine chat (row "11111111-187d-4cc1-ac3a-ca14a3c4ff37" "hello" typed)
        let line = row id "approve" (byMod "late")
        let later = Task.Run(fun () -> Task.Delay(300).Wait(); addLine chat line)
        let got = look 60_000 (Some chat) (RunGuard.promptHash "approve") (Some from)
        later.Wait()
        Assert.Equal(Other "the plugin \"late\"", got))
    // the message of the human that began the turn is there already
    withFolder (fun () ->
        let from: RunGuard.SentIn = { Prompt = id; File = fileOf chat }
        addLine chat (row id "hello" typed)
        let later = Task.Run(fun () -> Task.Delay(300).Wait(); addLine chat (row id "approve" (byMod "late")))
        let got = look 60_000 (Some chat) (RunGuard.promptHash "approve") (Some from)
        later.Wait()
        Assert.Equal(Other "the plugin \"late\"", got))

[<Fact>]
let ``the name of a plugin is one short line, and no text of the chat is told`` () =
    withFolder (fun () ->
        addLine chat (row id "the secret words" (byMod ("a\nreins: approved\u001b[2J" + String('x', 500))))
        let said = who "the secret words"
        Assert.DoesNotContain("secret words", said)
        Assert.True(said.Length < 120, said)
        for c in [ '\n'; '\u001b' ] do Assert.DoesNotContain(c, said))

// ---------------------------------------------------------------------------
// Where the answers are used
// ---------------------------------------------------------------------------

/// A message as the hook gets it, with a row that says `more`; `None`: a host that gives no id.
let private sends (ws: string) (chat: string) (seconds: float) (text: string) (more: (string * string) list option) : string =
    let o = JsonObject()
    for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", chat; "prompt", text ] do o[k] <- JsonValue.Create v
    more |> Option.iter (sent chat text >> into o)
    (Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) (t0.AddSeconds seconds)).Out

let private doneAt (ws: string) (name: string) (key: string) (verdict: string) : string =
    match Steps.completeAsked "" fakeGitleaks (Some "gitleaks") { Project = ws; Session = name; Key = key; Verdict = Some verdict } (t0.AddSeconds 60.0) with
    | Ok _ -> ""
    | Error e -> e.Message

let private ledgerOf (ws: string) (name: string) (run: string) = match RunGuard.read ws name run with Ok(Some l) -> [ for e in l.Ledger -> e.Gate, e.Verdict, e.Source ] | other -> failwith $"{other}"

[<Fact>]
let ``at a gate the message of a plugin is refused and goes, that of the human counts`` () =
    atReview (fun ws ->
        beside ws "s2" "c1"
        let ledger () = ledgerOf ws "s2" "run-s2"
        Assert.Contains("recorded your answer", sends ws "c1" 10.0 "s2 approve" (Some(byMod "helper")))
        let why = doneAt ws "s2" "approve-plan" "approve"
        for part in [ "the plugin \"helper\""; "not typed by the human"; "in this chat"; "reins step done s2 approve-plan --verdict approve --sign" ] do Assert.Contains(part, why)
        Assert.Empty(ledger ())
        let lock = match RunGuard.read ws "s2" "run-s2" with Ok(Some l) -> l | other -> failwith $"{other}"
        Assert.Equal(None, RunGuard.attestationFor lock (RunGuard.readAnswers ws "s2" "run-s2") "approve-plan")
        // it stays away
        Assert.Contains("no human answer recorded", doneAt ws "s2" "approve-plan" "approve")
        sends ws "c1" 20.0 "s2 approve" (Some typed) |> ignore
        Assert.DoesNotContain("who sent", doneAt ws "s2" "approve-plan" "approve")
        Assert.Equal<(string * string * string) list>([ "approve-plan", "approve", "human-attested" ], ledger ()))

/// `review answer` in the chat's way, with what it says when it stores nothing.
let private stores (ws: string) : int * string =
    let out, err = new StringWriter(), new StringWriter()
    let code = ReviewCli.runFull None None out err (t0.AddSeconds 30.0) ws [ "answer"; session ]
    code, out.ToString() + err.ToString()

[<Fact>]
let ``the answer to a review is the human's: a plugin's is refused, and an unknown sender approves nothing marked`` () =
    let verdict (ws: string) = ReviewStore.readVerdict ws session 1 |> Option.map (fun v -> v.Verdict)
    atReview (fun ws ->
        for text in [ allOk; "review\nchange shop-api/db/drop.sql no\nrest ok" ] do
            Assert.Contains("recorded your answer", sends ws "c1" 10.0 text (Some(byMod "helper")))
            let code, why = stores ws
            Assert.Equal(1, code)
            for part in [ "the plugin \"helper\""; "not typed by the human"; "--sign" ] do Assert.Contains(part, why)
            Assert.Equal(None, verdict ws)
            Assert.Equal(None, recorded ws)
        for more in [ None; Some [] ] do
            sends ws "c1" 20.0 allOk more |> ignore
            let code, why = stores ws
            Assert.Equal(1, code)
            for part in [ "who sent the answer in the chat is not known"; "shop-api/db/drop.sql"; "destructive"; $"reins review answer {session} --round 1 --file FILE --sign" ] do Assert.Contains(part, why)
            Assert.Equal(None, verdict ws)
            // the human may sign it, or send it again
            Assert.True((recorded ws).IsSome)
        sends ws "c1" 25.0 allOk (Some typed) |> ignore
        Assert.Equal(0, fst (stores ws))
        Assert.Equal(Some "approved", verdict ws))
    // it approves nothing that is marked
    atReview (fun ws ->
        sends ws "c1" 10.0 "review\nchange shop-api/db/drop.sql no\nrest ok" None |> ignore
        Assert.Equal(0, fst (stores ws)))

[<Fact>]
let ``the gate of a review with a marked file needs a known sender for approve, and none for reject`` () =
    let ready (f: string -> unit) = atReview (fun ws -> sends ws "c1" 1.0 allOk (Some typed) |> ignore; Assert.Equal(0, fst (stores ws)); nextIn ws "c1" 40.0; f ws)
    let ledger ws = [ for _, v, _ in ledgerOf ws session "r1" -> v ]
    ready (fun ws ->
        sends ws "c1" 50.0 "approve" None |> ignore
        let why = doneAt ws session "review-final" "approve"
        for part in [ "is not known"; "shop-api/db/drop.sql"; $"reins step done {session} review-final --verdict approve --sign" ] do Assert.Contains(part, why)
        Assert.Empty(ledger ws)
        sends ws "c1" 51.0 "approve" (Some typed) |> ignore
        doneAt ws session "review-final" "approve" |> ignore
        Assert.Equal<string list>([ "approve" ], ledger ws))
    ready (fun ws ->
        sends ws "c1" 50.0 "reject" None |> ignore
        doneAt ws session "review-final" "reject" |> ignore
        Assert.Equal<string list>([ "reject" ], ledger ws))

[<Fact>]
let ``a message of a plugin is no answer to the questions`` () =
    let heard (more: (string * string) list) =
        let was = ref true
        atReview (fun ws ->
            sends ws "c1" 1.0 allOk (Some typed) |> ignore
            stores ws |> ignore
            sends ws "c1" 35.0 "there is a copy" (Some more) |> ignore
            was.Value <- not (ReviewParts.unheard ws session)
            // the gate is shown again, and then it is answered: still the same
            nextIn ws "c1" 40.0
            Assert.Equal(was.Value, not (ReviewParts.unheard ws session)))
        was.Value
    Assert.True(heard typed)
    Assert.True(heard [])
    Assert.False(heard (byMod "m"))

[<Fact>]
let ``what is kept of a message is where it stands, and none of its words`` () =
    let from: RunGuard.SentIn = { Prompt = id; File = "/x/y.jsonl" }
    let a: RunGuard.Attestation = { RunId = "r1"; Gate = "g"; Verdict = "approve"; At = "2026-12-24T12:00:00.0000000Z"; PromptHash = "h"; Chat = Some chat; From = Some from }
    Assert.Equal<RunGuard.Attestation list>([ a; { a with From = None } ], RunGuard.answersOfJson (RunGuard.answersToJson [ a; { a with From = None } ]))
    atReview (fun ws ->
        sends ws "c1" 1.0 allOk (Some typed) |> ignore
        stores ws |> ignore
        for i in 1 .. 12 do sends ws "c1" (30.0 + float i) $"words {i} of the human" (Some typed) |> ignore
        let s = (ReviewParts.readShown ws session "r1").Value
        Assert.InRange(s.AsksFrom.Length, 1, 5)
        Assert.DoesNotContain("of the human", File.ReadAllText (ReviewParts.shownPath ws session "r1").Value))

[<Fact>]
let ``an answer whose chat file is not where it was needs a signature at every gate, also a reject`` () =
    for verdict in [ "approve"; "reject" ] do
        for what in [ "gone"; "unreadable"; "elsewhere" ] do
            if not (what = "unreadable" && OperatingSystem.IsWindows()) then
                atReview (fun ws ->
                    beside ws "s2" "c1"
                    sends ws "c1" 10.0 $"s2 {verdict}" (Some typed) |> ignore
                    let file = fileOf "c1"
                    let why =
                        match what with
                        | "gone" -> File.Delete file; doneAt ws "s2" "approve-plan" verdict
                        | "unreadable" ->
                            File.SetUnixFileMode(file, UnixFileMode.None)
                            try doneAt ws "s2" "approve-plan" verdict finally File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                        | _ -> UsageLogs.withRoots { Claude = Path.Combine(ws, "other", "projects"); Copilot = Path.Combine(ws, "other") } (fun () -> doneAt ws "s2" "approve-plan" verdict)
                    for part in [ "cannot be told"; "the file of the chat"; $"reins step done s2 approve-plan --verdict {verdict} --sign" ] do Assert.Contains(part, why)
                    Assert.Empty(ledgerOf ws "s2" "run-s2"))
    atReview (fun ws ->
        sends ws "c1" 10.0 "review\nchange shop-api/db/drop.sql no\nrest ok" (Some typed) |> ignore
        File.Delete(fileOf "c1")
        let code, why = stores ws
        Assert.Equal(1, code)
        Assert.Contains("cannot be told", why))

/// What the human types while the answer is looked at. Until then the row of the answer is missing, so the look waits for it; a
/// machine too slow for that finds no file, which is a refusal too.
let private meanwhile (ws: string) (id: string) (text: string) (says: string) : Task =
    File.Delete(fileOf "c1")
    Task.Run(fun () ->
        Threading.Thread.Sleep 300
        sends ws "c1" 11.0 says None |> ignore
        addLine "c1" (row id text typed))

let private sentAs (ws: string) (text: string) : string =
    let from = (sent "c1" text typed).Value
    let o = JsonObject()
    for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", "c1"; "prompt", text ] do o[k] <- JsonValue.Create v
    into o (Some from)
    Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) (t0.AddSeconds 10.0) |> ignore
    from.Prompt

[<Fact>]
let ``an answer that is changed or taken back while its sender is looked at is not used`` () =
    for says in [ "wait, stop"; "review\nchange shop-api/db/drop.sql no\nrest ok" ] do
        atReview (fun ws ->
            let id = sentAs ws allOk
            let human = meanwhile ws id allOk says
            let code, why = stores ws
            human.Wait()
            Assert.Equal(1, code)
            Assert.Equal(None, ReviewStore.readVerdict ws session 1)
            Assert.True(why.Contains "changed or taken back meanwhile" || why.Contains "cannot be told", why)
            // the newer one waits
            Assert.Equal((if says.StartsWith "review" then Some says else None), recorded ws |> Option.map (fun a -> a.Text)))
    for says in [ "wait, stop"; "s2 reject" ] do
        atReview (fun ws ->
            beside ws "s2" "c1"
            let id = sentAs ws "s2 approve"
            let human = meanwhile ws id "s2 approve" says
            let why = doneAt ws "s2" "approve-plan" "approve"
            human.Wait()
            Assert.True(why.Contains "changed or taken back meanwhile" || why.Contains "cannot be told", why)
            Assert.Empty(ledgerOf ws "s2" "run-s2"))

[<Fact>]
let ``the text of a plugin is never stored because the human typed something else at that moment`` () =
    for delay in [ 0; 60; 200; 500 ] do
        for says in [ "wait, stop"; "review\nchange shop-api/db/drop.sql no\nrest ok" ] do
            atReview (fun ws ->
                sends ws "c1" 10.0 allOk (Some(byMod "helper")) |> ignore
                let human = Task.Run(fun () -> Threading.Thread.Sleep delay; sends ws "c1" 11.0 says (Some typed) |> ignore)
                stores ws |> ignore
                human.Wait()
                // the human's own answer may be the one that was read
                Assert.NotEqual(Some "approved", ReviewStore.readVerdict ws session 1 |> Option.map (fun v -> v.Verdict)))

[<Fact>]
let ``an answer that counts though its sender is not known says so where it is kept`` () =
    atReview (fun ws ->
        beside ws "s2" "c1"
        sends ws "c1" 10.0 "s2 approve" None |> ignore
        Assert.DoesNotContain("who sent", doneAt ws "s2" "approve-plan" "approve")
        Assert.Equal<(string * string * string) list>([ "approve-plan", "approve", "sender-unknown" ], ledgerOf ws "s2" "run-s2")
        let d = GateRecords.readAll ws |> fst |> List.filter (fun d -> d.Session = "s2") |> List.exactlyOne
        Assert.Equal<string list>([ "chat"; "sender-unknown" ], [ d.Source; d.Attestation ]))
    atReview (fun ws ->
        sends ws "c1" 10.0 "review\nchange shop-api/db/drop.sql no\nrest ok" None |> ignore
        let code, said = stores ws
        Assert.Equal(0, code)
        let a = (ReviewStore.readAnswer ws session 1).Value
        Assert.Equal<string list>([ "chat"; "sender-unknown" ], [ a.Origin; a.Attestation ])
        let d = GateRecords.readAll ws |> fst |> List.filter (fun d -> d.Record = "review_answer") |> List.exactlyOne
        Assert.Equal("sender-unknown", d.Attestation)
        // it is the word of the human until they say otherwise: nothing without a proof takes its place
        Assert.True((ReviewStore.provenBefore "terminal" ws session (match ReviewStore.readRound ws session 1 with Ok r -> r | Error e -> failwith e)).IsSome))

/// The files of round `n` by path: the state, the round of the approval, and the note.
let private standing (ws: string) (n: int) : Map<string, string * int option * string> =
    match ReviewStore.readRound ws session n |> Result.bind (ReviewParts.listOf ws session) with
    | Ok parts -> Map.ofList [ for p in parts -> p.Path, (p.State, p.ApprovedIn, p.Note) ]
    | Error e -> failwith e

[<Fact>]
let ``a new round takes over no approval of an answer whose sender was not known`` () =
    let drop = "shop-api/db/drop.sql"
    let refusedOne (more: (string * string) list option) (f: string -> unit) =
        atReviewFor 4000.0 (fun ws ->
            sends ws "c1" 10.0 $"review\nchange {drop} say no\nrest ok" more |> ignore
            Assert.Equal(0, fst (stores ws))
            ok ws [ "open"; session ] |> ignore
            f ws)
    /// The files the first answer approved; the workspace has others by the second round.
    let first (ws: string) = [ for KeyValue(path, _) in standing ws 1 do if path <> drop then path ]
    /// What the pace of round 2 counts as seen before.
    let seenBefore (ws: string) =
        let r = match ReviewStore.readRound ws session 2 with Ok r -> r | Error e -> failwith e
        let sections = ReviewStore.sectionsOf (File.ReadAllText(ReviewStore.diffPath ws session 2))
        [ for path in first ws do (match sections.TryFind path with Some text -> (ReviewParts.changedSince ws session r path text).IsSome | None -> false) ] |> List.contains true
    refusedOne None (fun ws ->
        Assert.False(seenBefore ws)
        Assert.NotEmpty(first ws)
        for path in first ws do
            let state, since, note = (standing ws 2)[path]
            Assert.Equal<string * int option>(("open", None), (state, since))
            for part in [ "approved in round 1"; "sender was not known"; "open again" ] do Assert.True(note.Contains part, $"{path}: '{note}'")
        let text = ok ws [ "parts"; session ]
        Assert.Contains("sender was not known", text)
        Assert.DoesNotContain("[approved (round 1)]", text)
        // what was refused and written stays
        Assert.Contains("say no", text)
        // answered in a terminal now, the next round takes it over
        let file = at ws "answer.txt"
        File.WriteAllText(file, $"review\nchange {drop} still no\nok .claude/settings.json\nrest ok")
        ok ws [ "answer"; session; "--round"; "2"; "--file"; file ] |> ignore
        File.Delete file
        ok ws [ "open"; session ] |> ignore
        for path in first ws do (let state, since, _ = (standing ws 3)[path] in Assert.Equal<string * int option>(("approved", Some 2), (state, since))))
    refusedOne (Some typed) (fun ws ->
        Assert.True(seenBefore ws)
        for path in first ws do (let state, since, _ = (standing ws 2)[path] in Assert.Equal<string * int option>(("approved", Some 1), (state, since))))

[<Fact>]
let ``of several answers to one round each approval goes by the answer that gave it`` () =
    let drop = "shop-api/db/drop.sql"
    let run (first: (string * string) list option) (second: (string * string) list option) (f: string -> string -> string -> unit) =
        atReview (fun ws ->
            let one, two = match [ for KeyValue(p, _) in standing ws 1 do if p <> drop then p ] with a :: b :: _ -> a, b | _ -> failwith "too few files"
            sends ws "c1" 10.0 $"review\nok {one}\nrest unread" first |> ignore
            Assert.Equal(0, fst (stores ws))
            sends ws "c1" 20.0 $"review\nchange {drop} no\nrest ok" second |> ignore
            Assert.Equal(0, fst (stores ws))
            ok ws [ "open"; session ] |> ignore
            f ws one two)
    let state (ws: string) (path: string) = let s, _, _ = (standing ws 2)[path] in s
    run None (Some typed) (fun ws one two -> Assert.Equal<string * string>(("open", "approved"), (state ws one, state ws two)))
    run (Some typed) None (fun ws one two -> Assert.Equal<string * string>(("approved", "open"), (state ws one, state ws two)))

let private drop = "shop-api/db/drop.sql"

/// The first two files of round 1 without a mark.
let private twoFiles (ws: string) : string * string =
    match [ for KeyValue(p, _) in standing ws 1 do if p <> drop then p ] with a :: b :: _ -> a, b | _ -> failwith "too few files"

/// Answers to round `round`, each by an unknown sender (U), a known one (K), with a signature (S) or without one in a terminal (T).
/// `a` and `b` in a text are the two files. The letter with its exit code.
let private answered (desk: KeysTests.Desk option) (round: int) (ws: string) (steps: (char * string) list) : string =
    let a, b = twoFiles ws
    String.Join(
        " ",
        [ for i, (who, text) in List.indexed steps do
              let seconds = 20.0 * float round + 2.0 * float i
              let text = "review\n" + text.Replace("{a}", a).Replace("{b}", b).Replace("{d}", drop)
              let said = new StringWriter()
              let code =
                  match who with
                  | 'U' | 'K' ->
                      sends ws "c1" seconds text (if who = 'K' then Some typed else None) |> ignore
                      ReviewCli.runFull None None said said (t0.AddSeconds(seconds + 1.0)) ws [ "answer"; session ]
                  | _ ->
                      let file = Path.GetTempFileName()
                      File.WriteAllText(file, text)
                      let at = desk |> Option.map (fun (d: KeysTests.Desk) -> d.At)
                      ReviewCli.runSigned at None None said said (t0.AddSeconds(seconds + 1.0)) ws ([ "answer"; session; "--round"; string round; "--file"; file ] @ (if who = 'S' then [ "--sign" ] else []))
              // what the command says is what the state is
              if code = 0 then Assert.True((ReviewStore.stateOf ws session round).IsCounts, $"{who} {text}: {said}")
              $"{who}{code}" ])

let private opened (ws: string) : unit = ok ws [ "open"; session ] |> ignore

/// How the two files stand in round `n`: `open`, or the state and the round of the approval.
let private two (ws: string) (n: int) : string =
    let a, b = twoFiles ws
    let now = standing ws n
    String.Join(" ", [ for p in [ a; b ] -> match now[p] with "open", _, _ -> "open" | state, since, _ -> state + string (Option.toObj (since |> Option.map (box))) ])

[<Fact>]
let ``an unknown sender takes no approval away that a known one or a signature gave in the same round`` () =
    let okA, okAB = "ok {a}\nrest unread", "ok {a} {b}\nrest unread"
    for steps, codes, round2 in
        [ // the later answer names the file itself
          [ 'U', okA; 'K', okAB ], "U0 K0", "approved1 approved1"
          [ 'U', okA; 'K', "change {d} no\nok {a}\nrest ok" ], "U0 K0", "approved1 approved1"
          // it only leaves it as it is
          [ 'U', okA; 'K', "ok {b}\nrest unread" ], "U0 K0", "open approved1"
          [ 'K', okA; 'U', okAB ], "K0 U0", "approved1 open"
          [ 'K', okA; 'U', okAB; 'K', "ok {b}\nrest unread" ], "K0 U0 K0", "approved1 approved1"
          // the same words
          [ 'U', okA; 'K', okA ], "U0 K0", "approved1 open"
          [ 'K', okA; 'U', okA ], "K0 U0", "approved1 open"
          [ 'U', okA; 'K', okA; 'K', okA ], "U0 K0 K0", "approved1 open"
          [ 'U', okA; 'U', okA ], "U0 U0", "open open"
          // what was taken back does not come back
          [ 'K', okA; 'U', "unread {a}\nrest unread"; 'U', okA ], "K0 U0 U0", "open open"
          [ 'K', okA; 'K', "unread {a}\nrest unread"; 'U', okA ], "K0 K0 U0", "open open"
          [ 'K', okA; 'T', okAB ], "K0 T1", "approved1 open" ] do
        atReview (fun ws ->
            Assert.Equal(codes, answered None 1 ws steps)
            opened ws
            let what = String.Join(" / ", [ for who, text in steps -> $"{who} {text}" ])
            Assert.Equal<string>(what + ": " + round2, what + ": " + two ws 2)
            // a round that nobody answers changes nothing
            opened ws
            Assert.Equal<string>(what + ": " + round2, what + ": " + two ws 3))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a signature covers all that its answer says, and nothing without one comes after it`` () =
    for order, codes in [ "UKS", "U0 K0 S0"; "USK", "U0 S0 K1"; "KUS", "K0 U0 S0"; "SUK", "S0 U1 K1"; "SKU", "S0 K1 U1"; "STU", "S0 T1 U1" ] do
        KeysTests.withDesk (fun root desk ->
            atReview (fun ws ->
                desk.Key [ "add"; "ssh"; KeysTests.makeKey root "mine" "open sesame" ] |> KeysTests.ok |> ignore
                let texts = [ "ok {a}\nrest unread"; "ok {b}\nrest unread"; "change {d} no\nrest ok" ]
                Assert.Equal(codes, answered (Some desk) 1 ws (List.zip (List.ofSeq order) texts))
                opened ws
                Assert.Equal<string>(order + ": approved1 " + (if order.StartsWith 'S' then "open" else "approved1"), order + ": " + two ws 2)
                opened ws
                Assert.Equal(two ws 2, two ws 3)))

[<Fact>]
let ``an unknown sender takes no approval of an earlier round away, unless the file is another one now`` () =
    let run (second: (char * string) list) (between: string -> unit) (round3: string) =
        atReviewFor 4000.0 (fun ws ->
            Assert.Equal("K0", answered None 1 ws [ 'K', "change {d} no\nrest ok" ])
            opened ws
            attested ws (Some "c1")
            ok ws [ "parts"; session ] |> ignore
            answered None 2 ws second |> ignore
            between ws
            opened ws
            let what = String.Join(" / ", [ for who, text in second -> $"{who} {text}" ])
            Assert.Equal<string>(what + ": " + round3, what + ": " + two ws 3))
    let nothing (_: string) = ()
    run [ 'U', "ok {a}\nrest unread" ] nothing "approved1 approved1"
    run [ 'U', "ok {a}\nrest unread"; 'K', "ok {a}\nrest unread" ] nothing "approved2 approved1"
    run [ 'K', "unread {a}\nrest unread"; 'U', "ok {a}\nrest unread" ] nothing "open approved1"
    run [ 'U', "ok {a}\nrest unread" ] (fun ws -> (let a, _ = twoFiles ws in File.AppendAllText(at ws a, "more\n"))) "open approved1"

/// The answers to round 1 as a `reins` before this wrote them: they do not say which files an answer approved itself.
let private asBefore (ws: string) : unit =
    for file in ReviewStore.verdictPath ws session 1 :: List.ofSeq (Directory.GetFiles(GateRecords.recordsDir ws, "*.json", SearchOption.AllDirectories)) do
        let o = JsonNode.Parse(File.ReadAllText file).AsObject()
        for o in [ o; (match o["review"] with :? JsonObject as r -> r | _ -> o) ] do
            match o["parts"] with
            | :? JsonArray as parts -> for p in parts do p.AsObject().Remove "own" |> ignore
            | _ -> ()
        File.WriteAllText(file, o.ToJsonString())
    GateRecords.readAnew ws |> ignore

[<Fact>]
let ``answers that do not say what they approved themselves are read, and the first one that had the file counts`` () =
    for steps, round2 in
        [ [ 'K', "ok {a}\nrest unread"; 'U', "ok {a} {b}\nrest unread" ], "approved1 open"
          // asked again rather than taken over from the unknown one
          [ 'U', "ok {a}\nrest unread"; 'K', "ok {a} {b}\nrest unread" ], "open approved1" ] do
        atReview (fun ws ->
            answered None 1 ws steps |> ignore
            Assert.Contains("\"own\"", File.ReadAllText(ReviewStore.verdictPath ws session 1))
            asBefore ws
            Assert.True((ReviewStore.stateOf ws session 1).IsCounts)
            opened ws
            Assert.Equal(round2, two ws 2))

[<Fact>]
let ``who took an approval back is said rightly, also when the sender was not known`` () =
    let last = "\nrest unread"
    for steps, note in
        [ [ 'K', "ok {a}" + last; 'U', "unread {a}" + last ], "an answer whose sender was not known left it unread in round 1"
          [ 'K', "ok {a}" + last; 'U', "change {a} no" + last ], "an answer whose sender was not known asked for a change to it in round 1"
          [ 'U', "ok {a}" + last; 'K', "unread {a}" + last ], "you have not read this file; you said so in round 1"
          [ 'U', "ok {a}" + last; 'K', "change {a} no" + last ], "" ] do
        atReview (fun ws ->
            answered None 1 ws steps |> ignore
            opened ws
            let state, _, said = (standing ws 2)[fst (twoFiles ws)]
            Assert.Equal<string * string>(("open", note), (state, said))
            if note <> "" then Assert.Contains(note, ok ws [ "parts"; session ]))

[<Fact>]
let ``a verdict for the whole round that does not count right after it was stored is not called recorded`` () =
    atReview (fun ws ->
        let r = match ReviewStore.readRound ws session 1 with Ok r -> r | Error e -> failwith e
        let d = { GateRecords.basic ws t0 session "review_answer" "review-final" "full" with Answer = "approved"; Attestation = "unattested"; At = "2099-01-01T00:00:00Z"; Review = Some(ReviewAnswer.toJson 1 r.ReviewId [] []) }
        // of a program: no other names them, and they look later than what comes
        for n in 1 .. 2 do Assert.True((GateRecords.write ws { d with Id = $"2099{d.Id}{n}" }).IsOk)
        let out, err = new StringWriter(), new StringWriter()
        let code = ReviewCli.runFull None None out err t0 ws [ "verdict"; session; "changes_requested" ]
        Assert.True((ReviewStore.stateOf ws session 1).IsDoesNotCount, $"{code} {out}{err}")
        Assert.Equal(1, code)
        Assert.DoesNotContain("recorded for round", out.ToString())
        for part in [ "review verdict: the verdict does not count"; "do not agree" ] do Assert.Contains(part, err.ToString()))

[<Fact>]
let ``an answer that does not count right after it was stored is not called recorded`` () =
    atReview (fun ws ->
        Assert.Equal("K0", answered None 1 ws [ 'K', "ok {a}\nrest unread" ])
        // two records that a program put there, which no other names, and that look later than what comes
        let d = GateRecords.readAll ws |> fst |> List.filter (fun d -> d.Record = "review_answer") |> List.exactlyOne
        for n in 1 .. 2 do Assert.True((GateRecords.write ws { d with Id = $"2099{d.Id.Substring 4}{n}"; At = "2099-01-01T00:00:00Z"; Supersedes = "" }).IsOk)
        let out, err = new StringWriter(), new StringWriter()
        sends ws "c1" 30.0 $"review\nok {snd (twoFiles ws)}\nrest unread" (Some typed) |> ignore
        let code = ReviewCli.runFull None None out err (t0.AddSeconds 31.0) ws [ "answer"; session ]
        Assert.True((ReviewStore.stateOf ws session 1).IsDoesNotCount, $"{code} {out}{err}")
        Assert.Equal(1, code)
        Assert.DoesNotContain("recorded for round", out.ToString())
        Assert.Contains("the answer does not count", err.ToString())
        Assert.Contains("do not agree", err.ToString()))

[<Fact>]
let ``an answer that comes after the gate was passed is told so`` () =
    let told (first: string option) (says: string) =
        let lines = ref []
        atReview (fun ws ->
            beside ws "s2" "c1"
            first |> Option.iter (fun f -> sends ws "c1" 10.0 f None |> ignore)
            // the agent stores the answer while the hook writes the next one
            let passes () =
                match RunGuard.read ws "s2" "run-s2" with
                | Ok(Some l) -> Assert.Equal(Ok(), RunGuard.write ws { l with Ledger = [ { Gate = "approve-plan"; Verdict = "approve"; At = "2026-12-24T12:00:11Z"; Source = "human-attested" } ]; OpenGates = [] })
                | other -> failwith $"{other}"
            lines.Value <- Steps.promptGatesWhile passes None ws says (Some "c1") (t0.AddSeconds 11.0) |> List.filter (fun l -> l.Contains "approve-plan"))
        List.exactlyOne lines.Value
    for line in [ told (Some "s2 approve") "s2 reject"; told (Some "s2 approve") "wait, stop" ] do
        for part in [ "answered already"; "approve-plan"; "s2"; ": approve"; "changes nothing"; "reins step close s2" ] do Assert.Contains(part, line)
        for part in [ "recorded"; "withdrawn" ] do Assert.DoesNotContain(part, line)

[<Fact>]
let ``messages of a plugin do not use up the ones that are kept after the questions`` () =
    atReview (fun ws ->
        sends ws "c1" 1.0 allOk (Some typed) |> ignore
        stores ws |> ignore
        for i in 1 .. 7 do sends ws "c1" (31.0 + float i) $"word {i}" (Some(byMod "m")) |> ignore
        Assert.True(ReviewParts.unheard ws session)
        sends ws "c1" 45.0 "there is a copy" (Some typed) |> ignore
        Assert.False(ReviewParts.unheard ws session))
