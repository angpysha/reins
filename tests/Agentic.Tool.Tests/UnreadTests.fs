module Agentic.Tool.Tests.UnreadTests

// Spec 022 step 4 (FR-030 to FR-033): a human can say that they have not read a file. That is no approval and no change: the
// gate refuses to approve, no agent gets work, and the next answer goes on with the same round.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let private states (answers: ReviewStore.PartAnswer list) = [ for a in answers -> a.State ]
let private statesNow (ws: string) = [ for p in partsNow ws -> p.State + (match p.ApprovedIn with Some n -> $" {n}" | None -> "") ]
let private verdict (ws: string) (round: int) = (ReviewStore.readVerdict ws session round).Value.Verdict
let private now = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
let private gate (ws: string) = ReviewRequest.gateText ws session "" false

// ---------------------------------------------------------------------------
// The words
// ---------------------------------------------------------------------------

[<Fact>]
let ``unread names files, rest unread the ones without an answer, and a change goes before unread`` () =
    let answers, comments = accepted five "review\nok 1\nunread 2 apps/web/src/Orders.cs\nremark 2 what is this for\nrest ok"
    Assert.Equal<string list>([ "approved"; "unread"; "unread"; "approved"; "approved" ], states answers)
    Assert.Equal<int option list>([ Some 2; None; None; Some 2; Some 2 ], [ for a in answers -> a.ApprovedIn ])
    Assert.Equal<bool list>([ false; false; false; true; true ], [ for a in answers -> a.Rest ])
    Assert.Equal("unread", ReviewParts.verdictOf answers comments)
    Assert.StartsWith("3 approved, 0 changes, 2 unread, 1 remark", ReviewParts.saidText 2 answers comments)
    let answers, comments = accepted five "review\nok 1 2\nREST UNREAD."
    Assert.Equal<string list>([ "approved"; "approved"; "unread"; "unread"; "unread" ], states answers)
    Assert.Equal("unread", ReviewParts.verdictOf answers comments)
    let answers, comments = accepted five "review\nchange 1 no\nrest unread"
    Assert.Equal<string list>([ "changes"; "unread"; "unread"; "unread"; "unread" ], states answers)
    Assert.Equal("changes_requested", ReviewParts.verdictOf answers comments)
    let answers, comments = accepted five "review\nchange all no\nrest unread"
    Assert.Equal("changes_requested", ReviewParts.verdictOf answers comments)

[<Fact>]
let ``what cannot be said with unread is refused with the words that can`` () =
    let one (text: string) = List.exactlyOne (faults five $"review\n{text}")
    Assert.Equal("shop-api/src/Cart.cs is both ok and unread", one "ok 1\nunread 1\nrest ok")
    Assert.Contains("is both change and unread; write a remark", one "change 1 no\nunread 1\nrest ok")
    Assert.Equal("rest ok and rest unread cannot both be there", one "rest ok\nrest unread")
    Assert.Contains("write: rest unread", one "unread all\nrest ok")
    Assert.Contains("write: rest unread", one "unread rest\nok 1 2 3 4 5")
    Assert.Equal("unread needs a file: its number or its path", one "unread\nrest ok")
    Assert.StartsWith("unread: there is no file number 9 (1 to 5)", one "unread 9\nrest ok")

[<Fact>]
let ``rest unread leaves what is approved, unread takes it back, and a marked file needs no ok to be unread`` () =
    let mark: ReviewMarks.Mark = { Kind = "protected"; Why = "x"; Line = 0; Count = 1; By = "reins"; From = ""; Back = "" }
    let parts = [ { part 1 "" "a" with State = "approved"; ApprovedIn = Some 1 }; { part 2 "" "b" with Marks = [ mark ] }; part 3 "" "c" ]
    let answers, _ = accepted parts "review\nrest unread"
    Assert.Equal<string list>([ "approved"; "unread"; "unread" ], states answers)
    Assert.Equal(Some 1, answers.Head.ApprovedIn)
    let answers, _ = accepted parts "review\nunread 1 2\nrest ok"
    Assert.Equal<string list>([ "unread"; "unread"; "approved" ], states answers)
    // the mark is still not covered by rest ok
    Assert.Contains("rest ok does not cover", String.Join(" ", faults parts "review\nunread 1\nrest ok"))

// ---------------------------------------------------------------------------
// The round goes on
// ---------------------------------------------------------------------------

[<Fact>]
let ``an answer with unread files keeps the round open, and the next answer goes on from it`` () =
    twoRepos (fun ws ->
        let out = ok ws (answer ws "review\nok 1 2\nremark 1 a good name\nremark 3 what is this\nunread 3\nrest ok")
        Assert.Contains("verdict unread recorded for round 1 (from terminal): 4 approved, 0 changes, 1 unread, 2 remarks", out)
        Assert.Contains("next: nothing for an agent to do. 1 file is unread (3 ", out)
        Assert.Contains("answers round 1 again", out)
        Assert.Equal("unread", verdict ws 1)
        Assert.Equal<string list>([ "approved 1"; "approved 1"; "unread"; "approved 1"; "approved 1" ], statesNow ws)
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("answered: unread (from terminal", shown)
        Assert.Contains("answered here, in this round", shown)
        Assert.Contains("[unread]", shown)
        Assert.Contains("rest unread", shown)
        Assert.Contains("Files the human has not read", File.ReadAllText(ReviewParts.commentsPath ws session 1))
        // the gate
        Assert.Contains("1 file is unread (3 ", gate ws)
        Assert.Contains("approve is refused", gate ws)
        Assert.Contains("Nothing is to do for an agent", gate ws)
        // the same answer once more, with one word on the file that was open
        let out = ok ws (answer ws "review\nok 3\nremark 3 what is this\nremark 4 later")
        Assert.Contains("verdict approved recorded for round 1", out)
        Assert.Contains("it goes on from your answer of", out)
        Assert.Contains("takes its place", out)
        Assert.DoesNotContain("WARN", out)
        Assert.Equal("approved", verdict ws 1)
        // nothing the human wrote is lost, and nothing is there twice
        let a = (ReviewStore.readAnswer ws session 1).Value
        Assert.Equal<string list>([ "R1 a good name"; "R2 what is this"; "R3 later" ], [ for c in a.Comments -> $"{c.Id} {c.Text}" ])
        Assert.Equal<bool list>([ false; false; false; true; true ], [ for p in a.Parts -> p.Rest ])
        Assert.Contains("REVIEW GATE: round 1 verdict approved", gate ws)
        // now the round is over
        Assert.Contains("round 1 is answered already", refused ws (answer ws "review\nunread 1\nrest ok")))

[<Fact>]
let ``a whole round is never unread, and a verdict for the whole round does not pass over files that are`` () =
    twoRepos (fun ws ->
        let code, _, err = cli ws [ "verdict"; session; "unread" ]
        Assert.Equal(2, code)
        Assert.Contains("unread is said of files", err)
        ok ws (answer ws "review\nrest unread") |> ignore
        let before = File.ReadAllText(ReviewStore.verdictPath ws session 1)
        for v in [ "approved"; "changes_requested" ] do
            let why = refused ws [ "verdict"; session; v ]
            Assert.Contains("5 files are unread (", why)
            Assert.Contains("file by file", why)
        Assert.Equal(before, File.ReadAllText(ReviewStore.verdictPath ws session 1)))

[<Fact>]
let ``a file that changed after its approval is open again in the same round, and a new round keeps what was approved`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1 2\nrest unread") |> ignore
        write (at ws ((partsNow ws).Head.Path)) "changed after the ok\n"
        Assert.Equal("changed 1", (statesNow ws).Head)
        Assert.Contains("has no answer (it changed since it was approved)", refused ws (answer ws "review\nok 3 4 5"))
        ok ws [ "open"; session ] |> ignore
        let parts = partsNow ws
        Assert.Equal<string list>([ "open"; "open"; "open" ], [ for p in parts do if p.Note.Contains "you have not read this file; you said so in round 1" then p.State ])
        Assert.Equal(1, parts |> List.filter (fun p -> p.State = "approved" && p.ApprovedIn = Some 1) |> List.length)
        // the whole change, not what is new since round 1
        let since = (ReviewSince.read ws session (ReviewStore.readRound ws session 2 |> Result.toOption).Value).Value
        for p in parts do
            if p.Note.Contains "not read" then
                let f = since.Files |> List.find (fun f -> f.Path = p.Path && f.Repo = p.Repo)
                Assert.Equal((true, ""), (f.Whole, f.Said))
        ok ws (answer ws "review\nrest ok") |> ignore
        Assert.Equal("approved", verdict ws 2))

[<Fact>]
let ``an unread answer of an earlier run is over, and gives no approval to this one`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1 2\nrest unread") |> ignore
        answeredIn "r0" ws
        Assert.True(ReviewStore.fromEarlierRun ws session 1)
        Assert.Contains("round 1 is answered already", refused ws (answer ws "review\nrest ok"))
        Assert.Contains("already has a verdict", refused ws [ "verdict"; session; "approved" ])
        Assert.Contains("earlier run", gate ws)
        ok ws [ "open"; session ] |> ignore
        Assert.Equal<string list>(List.replicate 5 "open", statesNow ws)
        Assert.All(partsNow ws, fun p -> Assert.DoesNotContain("not read", p.Note)))

[<Fact>]
let ``a further answer that came meanwhile is not written over, and a broken file is no answer`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1\nrest unread") |> ignore
        let old = ReviewStore.verdictFile ws session 1
        let v = (ReviewStore.readVerdict ws session 1).Value
        let a = (ReviewStore.readAnswer ws session 1).Value
        ok ws (answer ws "review\nok 2\nrest unread") |> ignore
        let now' = File.ReadAllText(ReviewStore.verdictPath ws session 1)
        Assert.Equal(Error ReviewStore.answeredMeanwhile, ReviewStore.writeAnswer old (Some a) [] ws session v)
        // without the file it goes on from there is one answer only, as ever
        Assert.True((ReviewStore.writeVerdictOf (Some a) [] ws session v).IsError)
        Assert.Equal(now', File.ReadAllText(ReviewStore.verdictPath ws session 1))
        // no way of writing the file makes an approval out of unread files
        let file = ReviewStore.verdictPath ws session 1
        for broken in [ now'.Replace("\"verdict\": \"unread\"", "\"verdict\": \"approved\""); now'.Replace("\"unread\"", "\"approved\"").Replace("\"verdict\": \"approved\"", "\"verdict\": \"unread\"") ] do
            Assert.NotEqual<string>(now', broken)
            File.WriteAllText(file, broken)
            Assert.Equal(None, ReviewStore.readVerdict ws session 1)
            Assert.DoesNotContain("verdict approved", gate ws))

[<Fact>]
let ``at the same time only one of several further answers is stored`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1\nrest unread") |> ignore
        let old = ReviewStore.verdictFile ws session 1
        let v = (ReviewStore.readVerdict ws session 1).Value
        let a = (ReviewStore.readAnswer ws session 1).Value
        let results = Array.zeroCreate<Result<unit, string>> 6
        let threads = [ for i in 0 .. 5 -> Threading.Thread(fun () -> results[i] <- ReviewStore.writeAnswer old (Some a) [] ws session { v with At = $"2026-12-26T12:00:0{i}Z" }) ]
        for t in threads do t.Start()
        for t in threads do t.Join()
        Assert.Equal(1, results |> Array.filter (fun r -> r.IsOk) |> Array.length)
        Assert.Empty(Directory.GetFiles(ReviewStore.roundDir ws session 1, "*.tmp")))

// ---------------------------------------------------------------------------
// In the chat, and with a signature
// ---------------------------------------------------------------------------

[<Fact>]
let ``in the chat the human goes on without a new list, and approve waits for the last file`` () =
    twoRepos (fun ws ->
        attested ws (Some "c1")
        ok ws [ "parts"; session ] |> ignore
        Assert.Contains("recorded your answer to review round 1 of session s1: 1 approved, 0 changes, 4 unread", message ws "c1" false "review\nok 1\nrest unread")
        Assert.Contains("verdict unread recorded for round 1 (from chat)", ok ws [ "answer"; session ])
        Assert.Equal(None, recorded ws)
        // the list the human saw is still the list
        Assert.Contains("5 approved", message ws "c1" false "review\nrest ok")
        Assert.Contains("verdict approved recorded for round 1 (from chat)", ok ws [ "answer"; session ])
        Assert.Equal<string list>([ "approved"; "human-attested" ], [ verdict ws 1; (ReviewStore.readAnswer ws session 1).Value.Attestation ]))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``each further answer has a signature of its own, and the one before it is kept as replaced`` () =
    SignedAnswerTests.withRound (fun root desk ws ->
        let ok (code: int, out: string, err: string) = (if code <> 0 then failwith $"{code} {out}{err}"); out
        let sign (text: string) = SignedAnswerTests.cli desk ws (SignedAnswerTests.answerFile root text @ [ "--sign" ])
        let out = ok (sign "review\nok 1\nrest unread")
        Assert.Contains("verdict unread recorded for round 1 (signed with mine)", out)
        Assert.Contains("unread 2 ", String.Join("\n", desk.Said))
        let out = ok (sign "review\nrest ok")
        Assert.Contains("verdict approved recorded for round 1 (signed with mine)", out)
        Assert.DoesNotContain("WARN", out)
        Assert.Equal<string list>([ "approved"; "ssh_key" ], [ (ReviewStore.readVerdict ws "s1" 1).Value.Verdict; (ReviewStore.readAnswer ws "s1" 1).Value.Origin ])
        let records = GateRecords.readAll ws |> fst
        Assert.Equal("approved", (GateRecords.latestOf records |> Option.get).Answer)
        // the first answer and its signature are still there to read
        Assert.Contains("unread", SignedAnswerTests.decisions ws []))

// ---------------------------------------------------------------------------
// The file says what the record of the answer says
// ---------------------------------------------------------------------------

/// What a program would write into the verdict file: all of it approved, typed in a terminal. `whole`: as for the whole round.
let private forge (ws: string) (whole: bool) =
    let file = ReviewStore.verdictPath ws session 1
    let o = JsonNode.Parse(File.ReadAllText file).AsObject()
    for key, value in [ "verdict", "approved"; "source", "terminal"; "origin", "terminal"; "attestation", "unattested" ] do o[key] <- JsonValue.Create value
    if whole then for key in [ "parts"; "comments"; "origin"; "attestation" ] do o.Remove key |> ignore
    else
        o["comments"] <- JsonArray()
        for p in o["parts"].AsArray() do
            p["state"] <- JsonValue.Create "approved"
            p["approved_in"] <- JsonValue.Create 1
    File.WriteAllText(file, o.ToJsonString())

let private countsNot (ws: string) =
    Assert.Equal(None, ReviewStore.readVerdict ws session 1)
    Assert.Equal(None, ReviewStore.readAnswer ws session 1)
    let refusal = (Steps.reviewGateRefusal ws session "review-final").Value
    Assert.Contains("approve is refused", refusal)
    Assert.Contains("round 1", refusal)
    Assert.Contains("does not count", refusal)

[<Fact>]
let ``an answer that was edited into an approval counts nowhere, signed or not, and the human answers again`` () =
    for given in [ "review\nok 1\nrest unread"; "review\nchange 1 no\nrest ok" ] do
        for whole in [ false; true ] do
            twoRepos (fun ws ->
                ok ws (answer ws given) |> ignore
                forge ws whole
                countsNot ws
                Assert.Contains("does not count", gate ws)
                Assert.Contains("verdict approved", ok ws (answer ws "review\nrest ok"))
                Assert.Equal("approved", verdict ws 1)
                Assert.Equal(None, Steps.reviewGateRefusal ws session "review-final"))
            SignedAnswerTests.withRound (fun root desk ws ->
                let sign (text: string) = SignedAnswerTests.cli desk ws (SignedAnswerTests.answerFile root text @ [ "--sign" ])
                let code, _, err = sign given
                Assert.True((code = 0), err)
                forge ws whole
                countsNot ws
                let code, _, err = sign "review\nrest ok"
                Assert.True((code = 0), err)
                Assert.Equal("approved", verdict ws 1))

[<Fact>]
let ``a verdict for the whole round that was edited counts nowhere`` () =
    twoRepos (fun ws ->
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        forge ws true
        countsNot ws)

/// The verdict file is gone, and the record of the answer is still there.
[<Fact>]
let ``an answer nobody proved does not take the place of one with a signature or from the chat, and nothing is stored`` () =
    let unproven (ws: string) = [ [ "verdict"; session; "approved" ]; answer ws "review\nrest ok" ]
    let stands (ws: string) (cli: string list -> int * string * string) (how: string) =
        for args in unproven ws do
            let code, _, err = cli args
            Assert.Equal(1, code)
            for part in [ how; "--sign"; $"reins review open {session}" ] do Assert.Contains(part, err)
            Assert.Equal(how.Contains "chat", err.Contains "or answer in the chat")
            Assert.False(File.Exists(ReviewStore.verdictPath ws session 1), err)
            Assert.Single(GateRecords.readAll ws |> fst) |> ignore
    SignedAnswerTests.withRound (fun root desk ws ->
        let cli = SignedAnswerTests.cli desk ws
        let code, _, err = cli (SignedAnswerTests.answerFile root "review\nok 1\nrest unread" @ [ "--sign" ])
        Assert.True((code = 0), err)
        // the answer is there, and goes on only with a signature
        let file = ReviewStore.verdictPath ws session 1
        let was = File.ReadAllText file
        let code, _, err = cli (answer ws "review\nrest ok")
        Assert.Equal(1, code)
        Assert.Contains("signed with mine", err)
        Assert.Equal(was, File.ReadAllText file)
        File.Delete file
        stands ws cli "signed with mine"
        // no dead end without the passphrase and without a hook: a new round takes any answer
        let code, _, err = cli [ "open"; session ]
        Assert.True((code = 0), err)
        let code, _, err = cli (answer ws "review\nrest ok")
        Assert.True((code = 0), err)
        Assert.Equal("approved", verdict ws 2))
    twoRepos (fun ws ->
        attested ws (Some "c1")
        ok ws [ "parts"; session ] |> ignore
        message ws "c1" false "review\nok 1\nrest unread" |> ignore
        ok ws [ "answer"; session ] |> ignore
        File.Delete(ReviewStore.verdictPath ws session 1)
        stands ws (fun args ->
            let out, err = new StringWriter(), new StringWriter()
            let code = ReviewCli.runWith out err now ws args
            code, out.ToString(), err.ToString()) "given in the chat"
        // the chat is a way on
        ok ws [ "parts"; session ] |> ignore
        message ws "c1" false "review\nrest ok" |> ignore
        Assert.Contains("verdict approved recorded for round 1 (from chat)", ok ws [ "answer"; session ])
        Assert.Equal("approved", verdict ws 1))

[<Fact>]
let ``an answer without a proof takes the place of another one without, as before`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1\nrest unread") |> ignore
        File.Delete(ReviewStore.verdictPath ws session 1)
        Assert.Contains("verdict approved", ok ws (answer ws "review\nrest ok"))
        Assert.Equal(None, Steps.reviewGateRefusal ws session "review-final"))

[<Fact>]
let ``the comments for the agent stay those of the answer that is stored`` () =
    twoRepos (fun ws ->
        let round = match ReviewStore.latestRound ws session with Ok r -> r | Error e -> failwith e
        let comments = at (ReviewStore.roundDir ws session 1) "comments.md"
        let planned (text: string) = match ReviewParts.plan (fun _ -> true) ws session round text with Ok p -> p | Error e -> failwith $"{e}"
        ok ws (answer ws "review\nremark 1 the first\nrest unread") |> ignore
        let late = planned "review\nremark 1 the late one\nrest unread"
        ok ws (answer ws "review\nremark 1 the second\nrest unread") |> ignore
        match ReviewParts.storePlan ws session now round "review" "terminal" None late with
        | Ok _ -> failwith "stored"
        | Error e -> Assert.Contains(ReviewStore.answeredMeanwhile, String.Join("\n", e.Reasons))
        let text = File.ReadAllText comments
        Assert.Contains("the second", text)
        Assert.DoesNotContain("the late one", text))

[<Fact>]
let ``what a human wrote about a file they had not read is shown at that file in the next round`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nremark 2 look at the empty case\nremark all too large\nok 1\nrest unread") |> ignore
        write (at ws "shop-api/src/a.txt") "three\n"
        ok ws [ "open"; session ] |> ignore
        let lines = (ok ws [ "parts"; session ]).Split '\n' |> Array.map (fun l -> l.TrimEnd '\r')
        let file = lines |> Array.findIndex (fun l -> l.Contains "  2  shop-api/src/b.txt")
        Assert.Equal("       you wrote in round 1: R1 remark shop-api/src/b.txt: look at the empty case", lines[file + 1])
        Assert.Contains("  you wrote in round 1: R2 remark all (the whole change): too large", lines)
        // said once: the answer to this round has its own
        ok ws (answer ws "review\nremark 2 still so\nrest ok") |> ignore
        Assert.DoesNotContain("you wrote in round 1", ok ws [ "parts"; session ]))

// ---------------------------------------------------------------------------
// An approval in a round that is still open
// ---------------------------------------------------------------------------

[<Fact>]
let ``in an open round an approval counts only while it is known that the file is the same`` () =
    twoRepos (fun ws ->
        ok ws (answer ws "review\nok 1 2\nrest unread") |> ignore
        Assert.Equal("approved 1", (statesNow ws).Head)
        write (at (ReviewStore.roundDir ws session 1) "shown.json") "{"
        let first = (partsNow ws).Head
        Assert.Equal("open", first.State)
        Assert.Contains("whether it changed since is not known", first.Note)
        Assert.Contains("1 shop-api/src/a.txt has no answer", refused ws (answer ws "review\nok 3 4 5")))

[<Fact>]
let ``a file approved by rest ok that gets a mark before the round ends needs an ok of its own`` () =
    twoRepos (fun ws ->
        // 5 docs/more.md wants an answer still, so the round goes on
        ok ws (answer ws "review\nunread 5\nrest ok") |> ignore
        let own = ReviewStore.readAnswer ws session 1 |> Option.get
        Assert.True((own.Parts |> List.find (fun p -> p.Number = 1)).Rest)
        ok ws [ "findings"; "add"; session; "--at"; "shop-api/src/a.txt:1"; "--severity"; "blocker"; "--claim"; "it is wrong"; "--evidence"; "e"; "--suggest"; "s" ] |> ignore
        let first = (partsNow ws).Head
        Assert.Equal("open", first.State)
        Assert.Contains("approved in round 1 by rest ok; it is marked now", first.Note)
        Assert.Contains("rest ok does not cover a marked file: 1 shop-api/src/a.txt", refused ws (answer ws "review\nrest ok"))
        Assert.Contains("verdict approved", ok ws (answer ws "review\nok 1 5"))
        let own = ReviewStore.readAnswer ws session 1 |> Option.get
        Assert.Equal<string list>([ "finding" ], own.Parts.Head.Marks))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``an answer that came while the human signed is not replaced, and nothing is recorded`` () =
    SignedAnswerTests.withRound (fun root desk ws ->
        let file = ReviewStore.verdictPath ws session 1
        let give (text: string) = Assert.Equal(0, (let code, _, _ = SignedAnswerTests.cli desk ws (SignedAnswerTests.answerFile root text) in code))
        give "review\nok 1\nrest unread"
        let mutable asked = 0
        // the same answer once more, so the new one would say the same: only the file it goes on from is another
        let sign: Steps.Sign =
            fun _ still ->
                asked <- asked + 1
                let o = JsonNode.Parse(File.ReadAllText file).AsObject()
                o["at"] <- JsonValue.Create "2026-12-26T23:00:00Z"
                File.WriteAllText(file, o.ToJsonString())
                still () |> Result.bind (fun _ -> failwith "signed")
        match ReviewCli.answerReview sign ws session 1 "review\nrest ok" with
        | Ok _ -> failwith "stored"
        | Error e -> Assert.Contains(ReviewStore.answeredMeanwhile, $"{e}")
        Assert.Equal(1, asked)
        Assert.Contains("23:00:00", File.ReadAllText file)
        Assert.Single(GateRecords.readAll ws |> fst) |> ignore)
