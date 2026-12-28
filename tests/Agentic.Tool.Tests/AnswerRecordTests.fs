module Agentic.Tool.Tests.AnswerRecordTests

// Spec 022: what the human said about a round is decided from the round and its decision records. The verdict file is a copy
// that must agree with them, for the gate, the push, the hub and the next round.

open System
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let private has (part: string) (text: string) = Assert.True(text.Contains(part, StringComparison.Ordinal), $"not there: {part}\n{text}")
let private hasNot (part: string) (text: string) = Assert.False(text.Contains(part, StringComparison.Ordinal), $"there: {part}\n{text}")
let private now = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
let private file (ws: string) = ReviewStore.verdictPath ws session 1
let private refusal (ws: string) = Steps.reviewGateRefusal ws session "review-final"
let private roundOne (ws: string) = match ReviewStore.readRound ws session 1 with Ok r -> r | Error e -> failwith e
let private set (key: string) (value: string) (o: JsonObject) = o[key] <- JsonValue.Create value

let private edit (path: string) (change: JsonObject -> unit) =
    let o = JsonNode.Parse(File.ReadAllText path).AsObject()
    change o
    File.SetAttributes(path, FileAttributes.Normal)
    File.WriteAllText(path, o.ToJsonString())

let private recordFile (ws: string) (d: GateRecords.Decision) = Path.Combine(GateRecords.recordsDir ws, d.Id + ".json")
let private records (ws: string) = GateRecords.readAll ws |> fst |> List.filter (fun d -> d.Record = "review_answer")

/// Every file approved, or the whole round, in a verdict or in the answer of a record.
let private approveAll (o: JsonObject) =
    match o["parts"] with
    | :? JsonArray as parts ->
        for p in parts do
            p["state"] <- JsonValue.Create "approved"
            p["approved_in"] <- JsonValue.Create 1
        o["comments"] <- JsonArray()
    | _ -> ()

/// What a program writes that wants the round approved, typed in a terminal.
let private forge (more: JsonObject -> unit) (ws: string) =
    edit (file ws) (fun o ->
        for key, value in [ "verdict", "approved"; "source", "terminal" ] do set key value o
        for key, value in [ "origin", "terminal"; "attestation", "unattested" ] do if o.ContainsKey key then set key value o
        approveAll o
        more o)

let private countsNot (ws: string) =
    Assert.Equal(None, ReviewStore.readVerdict ws session 1)
    Assert.Equal(None, ReviewStore.readAnswer ws session 1)
    has "does not count" (refusal ws |> Option.defaultValue "it passes")
    let shown = ReviewParts.toJson ws session (roundOne ws) None
    Assert.True(isNull shown["verdict"], shown.ToJsonString())

/// A round of three files with a key of the human; `sign`: the answer with a signature.
let private signedRound (f: string -> (string list -> int * string * string) -> (string -> string) -> unit) =
    SignedAnswerTests.withRound (fun root desk ws ->
        let cli = SignedAnswerTests.cli desk ws
        f ws cli (fun text ->
            let code, out, err = cli (SignedAnswerTests.answerFile root text @ [ "--sign" ])
            Assert.True((code = 0), err)
            out + err))

// ---------------------------------------------------------------------------
// The round, the run and the start of the next round
// ---------------------------------------------------------------------------

[<Fact>]
let ``a verdict that names another review, round or engine run counts nowhere, signed or not`` () =
    let others = [ set "review_id" "rev-other"; set "review_id" ""; (fun o -> o["round"] <- JsonValue.Create 7); set "engine_run" "r9"; (fun o -> o.Remove "engine_run" |> ignore) ]
    for other in others do
        for given in [ [ "verdict"; session; "changes_requested" ]; [] ] do
            twoRepos (fun ws ->
                ok ws (if given.IsEmpty then answer ws "review\nok 1\nrest unread" else given) |> ignore
                forge other ws
                countsNot ws)
        // the answer is the one that was given, and only the round is another
        twoRepos (fun ws ->
            ok ws [ "verdict"; session; "approved" ] |> ignore
            edit (file ws) other
            countsNot ws)
        signedRound (fun ws _ sign ->
            sign "review\nok 1\nrest unread" |> ignore
            forge other ws
            countsNot ws
            edit (file ws) (fun o -> for key in [ "source"; "origin" ] do set key "ssh_key" o)
            countsNot ws)

[<Fact>]
let ``the next round starts at the commits of the round and not at those the verdict file names`` () =
    twoRepos (fun ws ->
        let api = at ws "shop-api"
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        write (at api "src/bad.txt") "bad\n"
        commitAll api "bad"
        edit (file ws) (fun o -> for x in o["repo_heads"].AsArray() do if string x["path"] = "shop-api" then x["head"] <- JsonValue.Create((git api [ "rev-parse"; "HEAD" ]).Trim()))
        write (at api "src/later.txt") "later\n"
        ok ws [ "open"; session ] |> ignore
        let diff = File.ReadAllText(ReviewStore.diffPath ws session 2)
        has "later.txt" diff
        has "bad.txt" diff)

// ---------------------------------------------------------------------------
// Which record is the answer
// ---------------------------------------------------------------------------

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``of several signed answers only the newest counts, whatever the records say about replacing`` () =
    for change in [ (fun ws (_: GateRecords.Decision) (b: GateRecords.Decision) -> edit (recordFile ws b) (set "supersedes" ""))
                    (fun ws a b ->
                        edit (recordFile ws b) (set "supersedes" "")
                        edit (recordFile ws a) (set "supersedes" b.Id)) ] do
        signedRound (fun ws _ sign ->
            sign "review\nok 1\nremark 1 the first\nrest unread" |> ignore
            let old = File.ReadAllText(file ws)
            // a time of its own for each: a record knows seconds
            let first = List.exactlyOne (records ws)
            edit (recordFile ws first) (set "at" "2026-01-01T00:00:00Z")
            sign "review\nchange 1 not so\nrest unread" |> ignore
            let newer = File.ReadAllText(file ws)
            let second = records ws |> List.find (fun d -> d.Id <> first.Id)
            change ws first second
            Assert.Equal("changes_requested", (ReviewStore.readVerdict ws session 1).Value.Verdict)
            File.WriteAllText(file ws, old)
            countsNot ws
            File.WriteAllText(file ws, newer)
            Assert.True((ReviewStore.signature ws session 1).IsValid))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``an answer without a signature never stands over a signed one, whatever record a program adds`` () =
    for source, attestation in [ "terminal", "unattested"; "chat", "human-attested"; "arv", "unattested" ] do
        signedRound (fun ws _ sign ->
            sign "review\nchange 1 not so\nrest ok" |> ignore
            let signed = List.exactlyOne (records ws)
            forge (fun o -> for key, value in [ "source", source; "origin", source; "attestation", attestation ] do set key value o) ws
            let review = signed.Review.Value.DeepClone().AsObject()
            approveAll review
            let parts, comments = ReviewAnswer.from review
            let forged =
                { signed with
                    Id = GateRecords.newId (DateTime.UtcNow.AddHours 1.0); At = Runs.utcStamp (DateTime.UtcNow.AddHours 1.0); Supersedes = signed.Id
                    Answer = "approved"; Source = source; Attestation = attestation; Proof = None
                    Review = Some(ReviewAnswer.toJson 1 (roundOne ws).ReviewId parts comments) }
            Assert.True((GateRecords.write ws forged).IsOk)
            countsNot ws)

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the chat does not take the place of a signed answer, and the way out is one that is taken`` () =
    signedRound (fun ws cli sign ->
        sign "review\nok 1\nrest unread" |> ignore
        let was = File.ReadAllText(file ws)
        let store (text: string) =
            match ReviewParts.plan (fun _ -> true) ws session (roundOne ws) text with
            | Error e -> failwith $"{e}"
            | Ok p -> ReviewParts.storePlan ws session DateTime.UtcNow (roundOne ws) "review" "chat" None p
        match store "review\nrest ok" with
        | Ok _ -> failwith "stored"
        | Error e ->
            let text = String.Join("\n", e.Reasons)
            for part in [ "signed with mine"; "--sign"; $"reins review open {session}" ] do has part text
            hasNot "in the chat" text
        Assert.Equal(was, File.ReadAllText(file ws))
        Assert.Single(records ws) |> ignore
        sign "review\nrest ok" |> ignore
        Assert.Equal("approved", (ReviewStore.readVerdict ws session 1).Value.Verdict))

[<Fact>]
let ``an answer replaces the one before it in the same round, whatever gate the records name`` () =
    twoRepos (fun ws ->
        let give (gate: string) (minute: float) (text: string) =
            match ReviewParts.plan (fun _ -> true) ws session (roundOne ws) text with
            | Error e -> failwith $"{e}"
            | Ok p -> (match ReviewParts.storePlan ws session (now.AddMinutes minute) (roundOne ws) gate "terminal" None p with Ok o -> o | Error e -> failwith $"{e}")
        give "review" 0.0 "review\nok 1\nremark 1 the first\nrest unread" |> ignore
        let old = File.ReadAllText(file ws)
        give "review-final" 1.0 "review\nchange 1 not so\nrest unread" |> ignore
        Assert.Equal("changes_requested", (ReviewStore.readVerdict ws session 1).Value.Verdict)
        File.WriteAllText(file ws, old)
        countsNot ws
        // the history says it too
        let all = records ws
        Assert.Equal<string list>([ "changes_requested" ], [ for d in GateRecords.current all -> d.Answer ]))

[<Fact>]
let ``an answer that comes while the records are held is read as it is`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1\nrest unread") |> ignore
        GateRecords.readOnce ws (fun () ->
            Assert.Equal(1, (GateRecords.readAll ws |> fst).Length)
            let other = Threading.Thread((fun () -> ok ws (answer ws "review\nchange 1 not so\nrest unread") |> ignore), 16000000)
            other.Start()
            other.Join()
            Assert.Equal(None, ReviewStore.whyNotCounted ws session 1)
            Assert.Equal(Some "changes_requested", ReviewStore.readVerdict ws session 1 |> Option.map (fun v -> v.Verdict))
            // and one that does not hold is still found
            forge ignore ws
            countsNot ws))

// ---------------------------------------------------------------------------
// What the human is told
// ---------------------------------------------------------------------------

/// Every text of a session that names a command for the answer.
let private texts (ws: string) (cli: string list -> int * string * string) : string list =
    let said (args: string list) = let _, out, err = cli args in out + err
    [ Option.defaultValue "" (refusal ws)
      ReviewRequest.gateText ws session "" false
      ReviewRequest.gateText ws session "" true
      said [ "parts"; session ]
      said [ "verdict"; session; "approved" ]
      said (answer ws "review\nrest ok")
      said [ "answer"; session ] ]

/// The commands that give an answer in a terminal, and that a round with a proven answer takes only with `--sign`.
let private commands (text: string) : string list =
    [ for m in Regex.Matches(text, $@"reins review (?:verdict {session}|answer {session} (?:--round 1 )?(?:--file|-(?=\s)))[^;,)\n]*") -> m.Value ]

[<Fact>]
let ``after a signed or a chat answer no text names a command that is refused then`` () =
    let signedOnly (ws: string) (cli: string list -> int * string * string) =
        let found = texts ws cli |> List.collect commands
        Assert.NotEmpty found
        for c in found do Assert.True(c.Contains "--sign", c)
    for gone in [ false; true ] do
        signedRound (fun ws cli sign ->
            sign "review\nok 1\nrest unread" |> ignore
            if gone then File.Delete(file ws)
            signedOnly ws cli)
        twoRepos (fun ws ->
            attested ws (Some "c1")
            ok ws [ "parts"; session ] |> ignore
            message ws "c1" false "review\nok 1\nrest unread" |> ignore
            ok ws [ "answer"; session ] |> ignore
            if gone then File.Delete(file ws) else forge ignore ws
            signedOnly ws (cli ws))
    // the queue and the hook of the chat too
    signedRound (fun ws _ sign ->
        sign "review\nok 1\nrest unread" |> ignore
        let code, out, err = QueueTests.queue now [ ws ] [ "--json" ]
        Assert.True((code = 0), err)
        has "--round 1 - --sign" out)
    twoRepos (fun ws ->
        attested ws (Some "c1")
        ok ws [ "parts"; session ] |> ignore
        has "recorded your answer" (message ws "c1" false "review\nok 1\nrest unread"))
    // nobody is sent to the key without a reason
    twoRepos (fun ws -> for c in texts ws (cli ws) |> List.collect commands do Assert.False(c.Contains "--sign", c))

[<Fact>]
let ``when the file and the record do not agree, that is said and nobody is accused`` () =
    let neutral (text: string) =
        for part in [ "do not agree"; "a write that failed or an edit" ] do has part text
        for part in [ "was changed"; "changed after"; "somebody"; "forged" ] do hasNot part text
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1\nremark 1 mine\nrest unread") |> ignore
        forge ignore ws
        for text in [ (refusal ws).Value; ReviewRequest.gateText ws session "" false; ok ws [ "parts"; session ] ] do
            neutral text
            has "approvals and remarks of round 1 must be given again" text
        let shown = ReviewParts.toJson ws session (roundOne ws) None
        Assert.Equal("not_as_recorded", string shown["verdict_from"])
        // the next round says it as well
        write (at ws "shop-api/src/a.txt") "three\n"
        ok ws [ "open"; session ] |> ignore
        let text = ok ws [ "parts"; session ]
        has "do not agree" text
        hasNot "changed after" text)
    signedRound (fun ws cli sign ->
        sign "review\nok 1\nremark 1 mine\nrest unread" |> ignore
        forge ignore ws
        neutral (refusal ws).Value)

[<Fact>]
let ``a verdict file that is lost or does not agree is made again from the signed record, and from no other`` () =
    for lost in [ true; false ] do
        signedRound (fun ws cli sign ->
            sign "review\nok 1\nremark 1 mine\nrest unread" |> ignore
            let was = JsonNode.Parse(File.ReadAllText(file ws)).AsObject()
            if lost then File.Delete(file ws) else forge ignore ws
            let back = $"reins review answer {session} --from-record"
            has back (refusal ws).Value
            has back (let _, out, _ = QueueTests.queue now [ ws ] [ "--json" ] in out)
            let code, out, err = cli [ "answer"; session; "--from-record" ]
            Assert.True((code = 0), err)
            has "made again from the record" out
            has "signed with mine" out
            Assert.True((ReviewStore.signature ws session 1).IsValid)
            let made = JsonNode.Parse(File.ReadAllText(file ws)).AsObject()
            for key in [ "verdict"; "source"; "review_id"; "round"; "origin"; "attestation"; "engine_run"; "parts"; "comments"; "repo_heads" ] do
                Assert.True(JsonNode.DeepEquals(was[key], made[key]), key)
            has "mine" (File.ReadAllText(at (ReviewStore.roundDir ws session 1) "comments.md"))
            Assert.Single(records ws) |> ignore
            // once: now there is an answer
            let code, _, err = cli [ "answer"; session; "--from-record" ]
            Assert.Equal(1, code)
            has "has its answer" err
            // and the round goes on from it
            sign "review\nrest ok" |> ignore
            Assert.Equal(1, (ReviewStore.readAnswer ws session 1).Value.Comments.Length))
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1\nrest unread") |> ignore
        forge ignore ws
        hasNot "--from-record" (refusal ws).Value
        has "holds a valid signature" (refused ws [ "answer"; session; "--from-record" ])
        countsNot ws)

[<Fact>]
let ``the hub shows no approval of an answer that does not count, and keeps the one of a round before`` () =
    twoRepos (fun ws ->
        let states () =
            let o = (ReviewParts.recorded ws session "wf").Value
            [ for p in o["parts"].AsArray() -> (string p["state"] + " " + string p["approved_in"]).Trim() ]
        ok ws (answer ws "review\nok 1\nchange 2 x\nrest unread") |> ignore
        Assert.Equal<string list>([ "approved 1"; "changes"; "unread"; "unread"; "unread" ], states ())
        // the list that was shown last, with an approval that is of another round
        let parts = match ReviewParts.listOf ws session (roundOne ws) with Ok ps -> ps | Error e -> failwith $"{e}"
        let shown: ReviewParts.Shown =
            { Run = ReviewStore.engineRunOf ws session; Round = 1; ReviewId = (roundOne ws).ReviewId; List = "l"; At = "2026-12-24T12:00:00Z"; Chat = None; Answer = None; Older = None; Told = []; Extra = []; AsksRound = 0; AsksIn = None; AsksAt = ""; AsksHeard = false; AsksFrom = []
              Parts = [ for p in parts -> match p.Number with 1 -> { p with State = "approved"; ApprovedIn = Some 1 } | 2 -> { p with State = "changes" } | 3 -> { p with State = "approved"; ApprovedIn = Some 9 } | _ -> { p with State = "unread" } ] }
        ReviewParts.writeShown ws session shown |> ignore
        forge ignore ws
        countsNot ws
        Assert.Equal<string list>([ "open"; "open"; "approved 9"; "open"; "open" ], states ()))

// ---------------------------------------------------------------------------
// A verdict file that is lost or broken: the round is answered all the same
// ---------------------------------------------------------------------------

/// Every way a verdict file can say nothing: a write that failed, or an edit.
let waysToBreak: (string * (string -> unit)) list =
    let holds (text: string) (path: string) = File.WriteAllText(path, text)
    [ "deleted", File.Delete
      "empty", holds ""
      "cut off", holds "{"
      "no object", holds "[]"
      "nothing in it", holds "{}"
      "no verdict", (fun path -> edit path (set "verdict" "none"))
      "another verdict than the files say", (fun path -> edit path (fun o -> if o.ContainsKey "parts" then set "verdict" "unread" o else set "verdict" "none" o)) ]

/// Gives `text` as the answer to the newest round of `ws`, in one of the ways an answer can come; `sign`: the command with the key.
let giveIn (way: string) (sign: string list -> int * string * string) (ws: string) (text: string) (whole: string) =
    let run (result: int * string * string) = let code, out, err = result in Assert.True((code = 0), out + err)
    match way with
    | "whole" -> ok ws [ "verdict"; session; whole ] |> ignore
    | "by file" -> ok ws (answer ws text) |> ignore
    | "chat" ->
        attested ws (Some "c1")
        // the gate may be answered already, and then the list has its chat from the command alone
        runsIn ws "c1"
        ok ws [ "parts"; session ] |> ignore
        has "recorded your answer" (message ws "c1" false text)
        ok ws [ "answer"; session ] |> ignore
    | _ -> run (sign (answer ws text @ [ "--sign" ]))

/// A workspace of two repositories, with a key of the human when the answer is to be signed.
let private withKeyIf (signed: bool) (f: string -> (string list -> int * string * string) -> unit) =
    if not signed then twoRepos (fun ws -> f ws (fun _ -> failwith "no key"))
    else
        KeysTests.withDesk (fun root desk ->
            twoRepos (fun ws ->
                let code, _, err = desk.Key [ "add"; "ssh"; KeysTests.makeKey root "mine" "open sesame" ]
                Assert.True((code = 0), err)
                f ws (SignedAnswerTests.cli desk ws)))

[<Theory>]
[<InlineData("whole")>]
[<InlineData("by file")>]
[<InlineData("chat")>]
[<InlineData("signed")>]
let ``a round whose verdict file is lost or broken is answered, does not count, and nothing before it is taken over`` (way: string) =
    withKeyIf (way = "signed") (fun ws sign ->
        let path = ReviewStore.verdictPath ws session 2
        ok ws (answer ws "review\nremark 1 the first\nrest ok") |> ignore
        ok ws [ "open"; session ] |> ignore
        has "approved (round 1)" (ok ws [ "parts"; session ])
        giveIn way sign ws "review\nchange 1 not so\nrest ok" "changes_requested"
        let was = File.ReadAllBytes path
        let two = match ReviewStore.readRound ws session 2 with Ok r -> r | Error e -> failwith e
        /// Round 3 takes nothing over, neither from round 2 nor from what came before it, and says why.
        let nothingTaken (name: string) =
            let three = match ReviewStore.latestRound ws session with Ok r -> r | Error e -> failwith e
            Assert.True((three.Round = 3), name)
            has "the answer to round 2 does not count" (ReviewStore.notCountedBefore ws session 3 |> Option.defaultValue "nothing said")
            if name = "deleted" then
                let said = ok ws [ "parts"; session ]
                has "the answer to round 2 does not count" said
                for part in [ "approved (round"; "you wrote in round"; "changes asked for in" ] do hasNot part said
            Assert.Equal(None, ReviewStore.answeredBefore ws session 3)
            Assert.Equal(None, ReviewSince.read ws session three)
            Assert.True((match ReviewStore.lastAnswer ws session 3 with Some(Error _) -> true | _ -> false), name)
        for name, broken in waysToBreak do
            broken path
            // the round itself
            Assert.Equal(None, ReviewStore.readVerdict ws session 2)
            Assert.True((ReviewStore.signature ws session 2).IsNotValid, name)
            let back = $"reins review answer {session} --from-record"
            for text in [ refusal ws |> Option.defaultValue "it passes"; ReviewRequest.gateText ws session "" false; (if name = "deleted" then ok ws [ "parts"; session ] else (refusal ws).Value) ] do
                for part in [ "round 2"; "does not count"; "a write that failed or an edit" ] do has part text
                for part in [ "not answered yet"; "has no verdict file"; "was changed"; "somebody" ] do hasNot part text
                if way = "signed" then has back text
                else
                    hasNot "--from-record" text
                    has "the approvals and remarks of round 2 must be given again" text
            let shown = ReviewParts.toJson ws session two None
            Assert.True(isNull shown["verdict"])
            Assert.Equal((if name = "deleted" then "verdict_lost" else "verdict_not_readable"), string shown["verdict_from"])
            Assert.NotEqual<string>("", string shown["verdict_problem"])
            Assert.Equal((if way = "signed" then back else ""), string shown["verdict_back"])
            // the round after it
            Assert.Equal(None, ReviewStore.sameStart ws session)
            Assert.Equal(None, ReviewStore.lastChangesRequestedHead ws session)
            Assert.Equal<(string * string * string) list>([], ReviewStore.lastChangesRequestedHeads ws session)
            Assert.True((ReviewStore.lastAnswer ws session 3).Value.IsError, name)
            if name = "deleted" then
                has "the answer to round 2 does not count" (ok ws [ "open"; session ])
                nothingTaken name
                Directory.Delete(ReviewStore.roundDir ws session 3, true)
            // the way out
            if way = "signed" then
                has "made again from the record" (let _, out, err = sign [ "answer"; session; "--from-record" ] in out + err)
                Assert.Equal("changes_requested", (ReviewStore.readVerdict ws session 2).Value.Verdict)
            File.WriteAllBytes(path, was)
            Assert.Equal(Some "changes_requested", ReviewStore.readVerdict ws session 2 |> Option.map (fun v -> v.Verdict))
        // and when it is lost after round 3 was opened
        ok ws [ "open"; session ] |> ignore
        for name, broken in waysToBreak do
            broken path
            nothingTaken name
            File.WriteAllBytes(path, was)
        Directory.Delete(ReviewStore.roundDir ws session 3, true)
        File.Delete path
        giveIn way sign ws "review\nrest ok" "approved"
        Assert.Equal(Some "approved", ReviewStore.readVerdict ws session 2 |> Option.map (fun v -> v.Verdict)))

[<Fact>]
let ``a round nobody answered is not answered, whatever lies in the other rounds`` () =
    twoRepos (fun ws ->
        has "has no verdict file" (refusal ws).Value
        ok ws (answer ws "review\nrest ok") |> ignore
        ok ws [ "open"; session ] |> ignore
        has "round 2 has no verdict file" (refusal ws).Value
        Assert.Equal(GateRecords.Unsigned, ReviewStore.signature ws session 2)
        // a file that holds no verdict counts as an answer that does not count, also without a record
        File.WriteAllText(ReviewStore.verdictPath ws session 2, "{")
        has "cannot be read" (refusal ws).Value
        has "does not count" (refusal ws).Value)

[<Fact>]
let ``a round whose state cannot be read is not passed over`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nrest ok") |> ignore
        ok ws [ "open"; session ] |> ignore
        ok ws (answer ws "review\nchange 1 not so\nrest ok") |> ignore
        File.Delete(ReviewStore.verdictPath ws session 2)
        File.WriteAllText(ReviewStore.roundPath ws session 2, "{")
        Assert.Equal(None, ReviewStore.answeredBefore ws session 3)
        has "round 2 cannot be read" (ReviewStore.notCountedBefore ws session 3 |> Option.defaultValue "nothing said"))

[<Fact>]
let ``a round of the limit is one also when its verdict file is lost`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nchange 1 not so\nrest ok") |> ignore
        let used () = ReviewParts.roundsUsed ws session (ReviewStore.engineRunOf ws session) 1
        Assert.Equal(1, used ())
        for _, broken in waysToBreak do
            let was = File.ReadAllBytes(file ws)
            broken (file ws)
            Assert.Equal(1, used ())
            File.WriteAllBytes(file ws, was)
        forge ignore ws
        Assert.Equal(1, used ()))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``the signed answer is not put back while a fix of it is out, and no text says that it can be`` () =
    signedRound (fun ws cli sign ->
        sign "review\nchange 1 not so\nrest ok" |> ignore
        PathSafety.SafeDir.CreateDirectory(Runs.runDir (Runs.sessionDir ws session) (ReviewStore.fixKey 1 "")) |> ignore
        let run = """{"run_id":"x","key":"KEY","role":"implement","state":"closed"}""".Replace("KEY", ReviewStore.fixKey 1 "")
        PathSafety.SafeFile.WriteAllText(Path.Combine(Runs.runDir (Runs.sessionDir ws session) (ReviewStore.fixKey 1 ""), "run.json"), run)
        Assert.True(ReviewStore.fixGivenOut ws session 1)
        for broken in [ File.Delete; (fun _ -> forge ignore ws) ] do
            let was = File.ReadAllBytes(file ws)
            broken (file ws)
            Assert.Equal(None, ReviewStore.fromRecordCommand ws session 1)
            for text in texts ws cli do hasNot "--from-record" text
            has $"the human answers a new round: reins review open {session}" (refusal ws).Value
            let shown = ReviewParts.toJson ws session (roundOne ws) None
            Assert.True(isNull shown["verdict_back"])
            Assert.Equal($"reins review open {session}", string shown["verdict_new_round"])
            hasNot "to answer, " (ok ws [ "parts"; session ])
            // the page offers no answer that is refused then
            match AnswerView.review ws session None with
            | Error(_, e) -> failwith e
            | Ok o ->
                Assert.Equal("false", string o["open"])
                has "a fix of round 1 was given out" (string o["closed"])
            File.WriteAllBytes(file ws, was))

[<Fact>]
let ``an answer of an earlier run whose verdict file is lost sends the human to a new round`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nrest ok") |> ignore
        answeredIn "r0" ws
        for broken in [ File.Delete; (fun path -> File.WriteAllText(path, "{")) ] do
            broken (file ws)
            for text in [ (refusal ws).Value; ReviewRequest.gateText ws session "" false; refused ws (answer ws "review\nrest ok"); refused ws [ "verdict"; session; "approved" ] ] do
                has "in an earlier run" text
                has $"the human answers a new round: reins review open {session}" text
                hasNot "must be given again" text
            Assert.True(ReviewStore.fromEarlierRun ws session 1))

[<TestHelpers.NotOnWindowsTheory(KeysTests.noKeys)>]
[<InlineData("whole")>]
[<InlineData("by file")>]
[<InlineData("chat")>]
[<InlineData("signed")>]
let ``nothing goes out on an older approval when the answer to a newer round is lost or broken`` (way: string) =
    KeysTests.withDesk (fun root desk ->
        ReviewPushTests.approved (fun ws api _ ->
            if way = "signed" then Assert.Equal(0, (let code, _, _ = desk.Key [ "add"; "ssh"; KeysTests.makeKey root "mine" "open sesame" ] in code))
            let sign (args: string list) =
                let out', err = new StringWriter(), new StringWriter()
                let code = ReviewCli.runSigned (Some desk.At) None None out' err DateTime.UtcNow ws args
                code, out'.ToString(), err.ToString()
            let path = ReviewStore.verdictPath ws session 2
            let answers = [ "review\nchange shop-api/src/a.txt not so\nrest ok", "changes_requested"; "review\nrest ok", "approved" ]
            for text, whole in (if way = "by file" then answers else answers.Head |> List.singleton) do
                ok ws [ "open"; session ] |> ignore
                // an open round nobody answered takes nothing back
                Assert.True((Steps.approvedToGoOut ws session).IsOk)
                giveIn way sign ws text whole
                for name, broken in waysToBreak do
                    let was = File.ReadAllBytes path
                    broken path
                    let why = refused ws ReviewPushTests.push
                    for part in [ "round 2"; "does not count" ] do has part why
                    Assert.DoesNotContain("not answered yet", why)
                    Assert.Equal("", ReviewPushTests.out ws "api" "feat")
                    if way = "signed" then has "--from-record" why
                    if name = "deleted" then
                        // and the step after the gate is not finished with it
                        ReviewPushTests.notDone "does not count" ws
                        // a newer round nobody answered goes back to no approval before it
                        ok ws [ "open"; session ] |> ignore
                        let why = refused ws ReviewPushTests.push
                        for part in [ "round 3 is not answered yet"; "the answer to round 2 does not count" ] do has part why
                        Assert.Equal("", ReviewPushTests.out ws "api" "feat")
                        Directory.Delete(ReviewStore.roundDir ws session 3, true)
                    File.WriteAllBytes(path, was)
                Directory.Delete(ReviewStore.roundDir ws session 2, true)
                for f in Directory.GetFiles(GateRecords.recordsDir ws) do
                    if (File.ReadAllText f).Contains "\"round\": 2" || (File.ReadAllText f).Contains "\"round\":2" then File.Delete f))

[<Fact>]
let ``no start of a package leads back past a round whose answer does not count`` () =
    twoRepos (fun ws ->
        let next () =
            ok ws [ "verdict"; session; "changes_requested" ] |> ignore
            ok ws [ "open"; session ] |> ignore
        commitAll (at ws "shop-api") "work"
        // round 3 has nothing new in shop-api, so round 4 starts there where round 2 ended
        for _ in 1 .. 3 do next ()
        let four = match ReviewStore.readRound ws session 4 with Ok r -> r | Error e -> failwith e
        let api = four.Repos |> List.find (fun x -> x.Id = "shop-api")
        let rounds () = RepoDiff.chain ws session 4 api.Id api.Base |> List.map fst
        let before = rounds ()
        Assert.Contains(2, before)
        for _, broken in waysToBreak do
            let path = ReviewStore.verdictPath ws session 3
            let was = File.ReadAllBytes path
            broken path
            Assert.Equal<int list>([], rounds ())
            File.WriteAllBytes(path, was)
        Assert.Equal<int list>(before, rounds ()))

[<Fact>]
let ``an answer that is being stored right now is not told as lost`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nrest ok") |> ignore
        let was = File.ReadAllBytes(file ws)
        File.Delete(file ws)
        use holds = new Threading.ManualResetEventSlim(false)
        let folder = ReviewStore.roundDir ws session 1
        let writer =
            Threading.Thread(fun () ->
                Runs.withLockAt (Path.Combine(folder, "verdict.lock")) None folder (fun () -> DateTime.UtcNow) 1000 (fun () ->
                    holds.Set()
                    Threading.Thread.Sleep 100
                    File.WriteAllBytes(file ws, was))
                |> ignore)
        writer.Start()
        holds.Wait()
        Assert.Equal(Some "approved", ReviewStore.readVerdict ws session 1 |> Option.map (fun v -> v.Verdict))
        writer.Join()
        // nobody waits for a process that ended
        File.Delete(file ws)
        Assert.True((ReviewStore.signature ws session 1).IsNotValid))
