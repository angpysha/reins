module Agentic.Tool.Tests.ReviewFixTests

// Spec 022 step 1 (FR-012, FR-014): the card that makes the changes the human asked for in a review answered by file, handed
// out while the engine waits at the review gate. Real temporary repositories; the engine is never called: a resume would fail.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests

let private gateStep = "  - id: review-final\n    type: gate\n    message: \"Final review.\"\n    options: [approve, reject]\n    verdict_input: final_verdict\n    verdict_file: review\n    on_reject: abort\n"

let private statePath (ws: string) = at ws ".specify/workflows/runs/r1/state.json"

let private atGate (ws: string) =
    write (statePath ws)
        """{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"review-final","created_at":"2026-12-22T08:00:00Z","step_results":{"fan:impl:1":{"type":"agent","status":"completed"},"fan:impl:2":{"type":"agent","status":"completed"},"fan:impl:9":{"type":"agent","status":"completed"},"review-final":{"type":"gate","status":"paused"}}}"""

let private review (ws: string) (args: string list) : int * string * string =
    let out, err = new StringWriter(), new StringWriter()
    let code = ReviewCli.runWith out err DateTime.UtcNow ws args
    code, out.ToString(), err.ToString()

let private ok (ws: string) (args: string list) : string =
    match review ws args with
    | 0, out, _ -> out
    | code, out, err -> failwith $"review {args.Head} ended with {code}: {out}{err}"

let private answer (ws: string) (text: string) =
    let file = at (Path.GetDirectoryName ws |> string) "answer.txt"
    File.WriteAllText(file, text)
    ok ws [ "answer"; session; "--round"; string (List.max (ReviewStore.rounds ws session)); "--file"; file ]

let private nextCards (ws: string) (retry: string option) : JsonObject list =
    match Steps.nextWith false (nextOptions ws retry) DateTime.UtcNow with
    | Ok r -> r.Cards
    | Error e -> failwith $"step next was refused: {e.Message}"

let private keys (cards: JsonObject list) = [ for c in cards -> string c["key"] ]
let private gateMessage (cards: JsonObject list) = let card = List.exactlyOne cards in string (card["gate"]["message"])
let private declared (card: JsonObject) = [ for f in card["declared_files"].AsArray() -> string f ]
let private brief (ws: string) (key: string) = File.ReadAllText(at (Runs.runDir (Runs.sessionDir ws session) key) "brief.md")

let private hand (ws: string) (key: string) (replies: string) : Steps.DoneResult =
    write (Runs.handoffPath (Runs.sessionDir ws session) key)
        ("""{"result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{"review_changes":[REPLIES]}}""".Replace("REPLIES", replies))
    match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = key; Verdict = None } DateTime.UtcNow with
    | Ok r -> r
    | Error e -> failwith $"step done was refused without a record: {e.Message}"

let private isDone (id: string) = "{\"id\":\"" + id + "\",\"done\":true,\"where\":\"a.txt:1\"}"

/// Both cards of the fan-out are finished, each with a change in its repo, and the engine waits at the review gate.
let private reviewed (rounds: int option) (f: string -> unit) =
    workspaceWith Ignores table gateStep true (fun ws ->
        match rounds with
        | Some n ->
            write (at ws ".specify/workflows/wf/lane.yml") $"lane: full\nworkflow: wf\nwhen: x\ncost_rank: 1\nrisks_if_wrong: x\norder: 1\ndelivers_code: true\nreview_rounds: {n}\n"
            write (at ws ".specify/workflows/wf/workflow.yml") (File.ReadAllText(at ws ".specify/workflows/runs/r1/workflow.yml"))
        | None -> ()
        setCards ws [ 1, [ "shop-api/src/**" ]; 2, [ "apps/web/src/**" ] ]
        nextCards ws None |> ignore
        write (at ws "shop-api/src/a.txt") "one\ntwo\n"
        write (at ws "shop-api/src/new.txt") "new\n"
        write (at ws "apps/web/src/a.txt") "web\n"
        atGate ws
        accepted (doneWith ws card1 "")
        accepted (doneWith ws "fan__impl__2" "")
        accepted (doneWith ws "fan__impl__9" "")
        ok ws [ "open"; session ] |> ignore
        f ws)

[<Fact>]
let ``the changes of two repos go out as a card each, and the next round keeps what nobody touched`` () =
    reviewed None (fun ws ->
        let engine = File.ReadAllText(statePath ws)
        let first = gateMessage (nextCards ws None)
        Assert.Contains("reins review parts s1", first)
        Assert.Contains("the human, in a terminal: reins review verdict s1", first)
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("shop-api/src/new.txt", shown)
        answer ws "review\nchange shop-api/src/a.txt:2 say three `rm -rf`\nchange apps/web/src/a.txt no greeting\nremark shop-api/src/new.txt a better name later\nrest ok" |> ignore
        let cards = nextCards ws None
        Assert.Equal<string list>([ "review-fix-1__shop-api"; "review-fix-1__web" ], keys cards)
        let api, web = cards[0], cards[1]
        Assert.Equal<string list>([ "shop-api/" ], declared api)
        Assert.Equal<string list>([ "apps/web/" ], declared web)
        for k, v in [ "step_id", "impl"; "role", "implement"; "repo", "shop-api"; "agent", "developer" ] do Assert.Equal(v, string api[k])
        Assert.Equal<string list>([ "review_changes" ], [ for x in api["required_outputs"].AsArray() -> string x ])
        let text = brief ws "review-fix-1__shop-api"
        for (line: string) in
            [ "- Fix after review round 1: make the changes C1 the human asked for in _code_agent/s1/review/round-1/comments.md"
              "  - C1 change shop-api/src/a.txt:2: > say three `rm -rf`\n"
              "  - R1 remark shop-api/src/new.txt: > a better name later\n"
              "  - approved: shop-api/src/new.txt\n" ] do
            Assert.Contains(line, text)
        Assert.DoesNotContain("greeting", text)
        // the same as any card: a run record with a baseline and an attempt, and the same card on a second call
        let run = runOf ws "review-fix-1__shop-api"
        Assert.Equal(RunState.Dispatched, run.State)
        Assert.NotNull run.Extra["dispatch_baseline"]
        Assert.Equal("1", string (run.Extra["review_fix"]["round"]))
        Assert.Equal<string list>(keys cards, keys (nextCards ws None))
        Assert.Equal(1, (runOf ws "review-fix-1__shop-api").Attempt)
        // while they are out nobody makes a package
        let code, _, err = review ws [ "open"; session ]
        Assert.Equal(1, code)
        Assert.Contains("the fix of the last round is not finished (review-fix-1__shop-api, review-fix-1__web)", err)

        write (at ws "shop-api/src/a.txt") "one\nthree\n"
        write (at ws "shop-api/tests/new-test.txt") "test\n"
        write (at ws "apps/web/src/a.txt") "bye\n"
        let left = hand ws "review-fix-1__shop-api" ""
        has "change_not_answered: C1" left.Reasons
        // the change of the other card is not this one's
        hasNot "file_outside_declared_set" left.Reasons
        Assert.Equal<string list>([ "review-fix-1__shop-api"; "review-fix-1__web" ], keys (nextCards ws None))
        Assert.Contains("Previous handoff refused (attempt 1): change_not_answered: C1", brief ws "review-fix-1__shop-api")
        let first = hand ws "review-fix-1__shop-api" (isDone "C1")
        accepted first
        Assert.Contains("wait for the open cards review-fix-1__web", first.Next)
        Assert.Equal<string list>([ "review-fix-1__web" ], keys (nextCards ws None))
        accepted (hand ws "review-fix-1__web" """{"id":"C2","done":false,"why":"the greeting is a contract"}""")
        let message = gateMessage (nextCards ws None)
        Assert.Contains("The fix of round 1 is finished: 1 change(s) done, 1 not done. Now the agent runs reins review open s1", message)
        Assert.Contains("approve is refused", message)
        Assert.Equal(engine, File.ReadAllText(statePath ws))

        ok ws [ "open"; session ] |> ignore
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("shop-api/src/new.txt  [approved (round 1)]", shown)
        Assert.Contains("shop-api/src/a.txt  [open]", shown)
        Assert.Contains("shop-api/tests/new-test.txt  [open]", shown)
        Assert.Contains("C2 change apps/web/src/a.txt: no greeting -> the fix says NOT done: the greeting is a contract", shown)
        answer ws "review\nchange apps/web/src/a.txt then say hello\nrest ok" |> ignore
        Assert.Equal<string list>([ "review-fix-2__web" ], keys (nextCards ws None))
        write (at ws "apps/web/src/a.txt") "hello\n"
        accepted (hand ws "review-fix-2__web" (isDone "C1"))
        ok ws [ "open"; session ] |> ignore
        answer ws "review\nrest ok" |> ignore
        Assert.Contains("verdict approved", gateMessage (nextCards ws None))
        Assert.Equal(None, Steps.reviewGateRefusal ws session "review-final")
        // in the order they ran, after the gate
        let order = Steps.runOrder (Runs.sessionDir ws session)
        Assert.True(order["review-final"] < order["review-fix-1__web"] && order["review-fix-1__web"] < order["review-fix-2__web"]))

[<Fact>]
let ``a fix is held to its repo and scanned for secrets, and at the retry cap the human decides`` () =
    reviewed None (fun ws ->
        answer ws "review\nchange shop-api/src/a.txt no\nrest ok" |> ignore
        let key = "review-fix-1__shop-api"
        nextCards ws None |> ignore
        write (at ws "apps/web/src/a.txt") "other\n"
        write (at ws "shop-api/src/a.txt") $"token {secret}\n"
        let r = hand ws key (isDone "C1")
        has "file_outside_declared_set: apps/web/src/a.txt" r.Reasons
        has "secret" r.Reasons
        for _ in 1 .. 9 do
            if (runOf ws key).State <> RunState.Failed then
                nextCards ws None |> ignore
                hand ws key "" |> ignore
        Assert.Equal(RunState.Failed, (runOf ws key).State)
        Assert.Contains($"The fix of round 1 failed ({key}). The human retries it in a terminal (reins step next s1 --retry {key})", gateMessage (nextCards ws None))
        // the engine is not asked to go on: it waits at the gate
        write (at ws "apps/web/src/a.txt") "web\n"
        write (at ws "shop-api/src/a.txt") "ok\n"
        Assert.Equal<string list>([ key ], keys (nextCards ws (Some key)))
        accepted (hand ws key (isDone "C1"))
        Assert.Contains("The fix of round 1 is finished", gateMessage (nextCards ws None)))

[<Fact>]
let ``at the limit of the lane no fix goes out until the human allows one more round`` () =
    reviewed (Some 1) (fun ws ->
        Assert.Equal(1, ReviewParts.roundLimit ws "wf")
        let out = answer ws "review\nchange shop-api/src/a.txt no\nrest ok"
        Assert.Contains("the limit of 1 review rounds is reached", out)
        Assert.Contains("The limit of 1 review round(s) with changes is reached", gateMessage (nextCards ws None))
        Assert.Contains("one more round is allowed after round 1", ok ws [ "more"; session ])
        Assert.Equal<string list>([ "review-fix-1__shop-api" ], keys (nextCards ws None))
        let code, _, err = review ws [ "more"; session ]
        Assert.Equal(1, code)
        Assert.Contains("the limit is not reached", err)
        Assert.True(fst (GateRecords.readAll ws) |> List.exists (fun r -> r.Answer = "one_more_round")))

[<Fact>]
let ``files the human has not read give no agent work, and a fix does not say that they are approved`` () =
    reviewed None (fun ws ->
        answer ws "review\nok shop-api/src/a.txt\nrest unread" |> ignore
        let refusal = (Steps.reviewGateRefusal ws session "review-final").Value
        for (part: string) in [ "3 files are unread ("; "round 1"; "nothing is to do for an agent" ] do Assert.Contains(part, refusal)
        let cards = nextCards ws None
        Assert.Equal<string list>([ "review-final" ], keys cards)
        Assert.Contains("3 files are unread (", gateMessage cards)
        // the limit counts rounds with changes
        Assert.DoesNotContain("limit", gateMessage cards)
        answer ws "review\nchange apps/web/src/a.txt no greeting\nrest unread" |> ignore
        Assert.Equal("changes_requested", (ReviewStore.readVerdict ws session 1).Value.Verdict)
        Assert.Equal<string list>([ "review-fix-1__web" ], keys (nextCards ws None))
        let text = brief ws "review-fix-1__web"
        Assert.Contains("no greeting", text)
        Assert.DoesNotContain("approved: shop-api/src/new.txt", text)
        write (at ws "apps/web/src/a.txt") "bye\n"
        accepted (hand ws "review-fix-1__web" (isDone "C1"))
        ok ws [ "open"; session ] |> ignore
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("shop-api/src/a.txt  [approved (round 1)]", shown)
        Assert.Contains("you have not read this file; you said so in round 1", shown)
        answer ws "review\nrest ok" |> ignore
        Assert.Equal(None, Steps.reviewGateRefusal ws session "review-final"))

[<Fact>]
let ``without a repo table a fix may change what the cards could, the files of the review and their folders`` () =
    workspaceWith Ignores "[]" gateStep true (fun ws ->
        setCards ws [ 1, [ "src/a.txt" ] ]
        nextCards ws None |> ignore
        write (at ws "src/a.txt") "one\n"
        atGate ws
        accepted (doneWith ws card1 "")
        accepted (doneWith ws "fan__impl__9" "")
        commitAll ws "work"
        ok ws [ "open"; session; "--base"; "HEAD~1" ] |> ignore
        answer ws "review\nchange src/a.txt no\nrest ok" |> ignore
        // the card of the closed run says what the fix may change: without it none goes out, and the gate says why
        let accepting () = match Steps.nextWith false { nextOptions ws None with AcceptProtected = true } DateTime.UtcNow with Ok r -> r.Cards | Error e -> failwith e.Message
        for key in [ card1; "fan__impl__9" ] do
            let path = Path.Combine(Runs.runDir (Runs.sessionDir ws session) key, "card.json")
            let sound = File.ReadAllText path
            write path "{"
            Assert.Contains($"/{key}/card.json cannot be read (", gateMessage (accepting ()))
            write path sound
        let card = accepting () |> List.exactlyOne
        Assert.Equal("review-fix-1", string card["key"])
        let files = declared card
        for f in [ "src/a.txt"; "src/"; "docs/notes.md" ] do Assert.Contains(f, files)
        write (at ws "src/a-test.txt") "test\n"
        accepted (hand ws "review-fix-1" (isDone "C1")))

/// One repository without a repo table, with a file that was changed before the session, one card and its commit.
let private single (f: string -> unit) =
    workspaceWith Ignores "[]" gateStep true (fun ws ->
        write (at ws "docs/notes.md") "a draft from before the session\n"
        setCards ws [ 1, [ "src/a.txt" ] ]
        nextCards ws None |> ignore
        // what a card recorded in the second of the first one is not told apart from it (RepoDiff.firstCard)
        Threading.Thread.Sleep 1100
        write (at ws "src/a.txt") "one\n"
        atGate ws
        accepted (doneWith ws card1 "")
        accepted (doneWith ws "fan__impl__9" "")
        git ws [ "add"; "src" ] |> ignore
        git ws [ "commit"; "-q"; "-m"; "work" ] |> ignore
        ok ws [ "open"; session; "--base"; "HEAD~1" ] |> ignore
        f ws)

[<Fact>]
let ``without a repo table the fix is committed before the next round is opened`` () =
    single (fun ws ->
        answer ws "review\nchange src/a.txt no\nrest ok" |> ignore
        nextCards ws None |> ignore
        write (at ws "src/a.txt") "two\n"
        write (at ws "src/0.txt") "sorts first\n"
        accepted (hand ws "review-fix-1" (isDone "C1"))
        let message = gateMessage (nextCards ws None)
        Assert.True(message.IndexOf("commit", StringComparison.Ordinal) < message.IndexOf("Now the agent runs", StringComparison.Ordinal) || message.Contains "commit the changes first", message)
        let code, _, err = review ws [ "open"; session ]
        Assert.Equal(1, code)
        for (part: string) in [ "src/0.txt"; "src/a.txt"; "commit" ] do Assert.Contains(part, err)
        Assert.DoesNotContain("docs/notes.md", err)
        git ws [ "add"; "src" ] |> ignore
        git ws [ "commit"; "-q"; "-m"; "fix" ] |> ignore
        ok ws [ "open"; session ] |> ignore
        Assert.Contains("  1  src/0.txt  [open]", ok ws [ "parts"; session ])
        Assert.Contains("verdict approved", answer ws "review\nrest ok")
        Assert.Equal(None, Steps.reviewGateRefusal ws session "review-final"))

[<Fact>]
let ``a fix of a round that is over is not retried, and does not stop the review`` () =
    reviewed None (fun ws ->
        answer ws "review\nchange shop-api/src/a.txt no\nrest ok" |> ignore
        let key = "review-fix-1__shop-api"
        nextCards ws None |> ignore
        for _ in 1 .. 10 do
            if (runOf ws key).State <> RunState.Failed then
                nextCards ws None |> ignore
                hand ws key "" |> ignore
        Assert.Equal(RunState.Failed, (runOf ws key).State)
        write (at ws "shop-api/src/a.txt") "by hand\n"
        ok ws [ "open"; session ] |> ignore
        match Steps.nextWith false (nextOptions ws (Some key)) DateTime.UtcNow with
        | Ok _ -> failwith "an old fix was retried"
        | Error e -> Assert.Contains("round 2 is open", e.Message)
        Assert.Equal(RunState.Failed, (runOf ws key).State)
        // a session an older build brought into that state
        for state in [ "opened"; "dispatched" ] do
            let file = Runs.runPath (Runs.sessionDir ws session) key
            File.WriteAllText(file, (File.ReadAllText file).Replace("\"state\": \"failed\"", $"\"state\": \"{state}\"").Replace("\"state\": \"opened\"", $"\"state\": \"{state}\""))
            Assert.Equal(state, RunState.stateName (runOf ws key).State)
            Assert.DoesNotContain((RunView.read ws session DateTime.UtcNow).Json["current"].AsArray(), fun c -> string c["key"] = key)
            ok ws [ "open"; session ] |> ignore
        Assert.Contains("verdict approved", answer ws "review\nrest ok"))

[<Fact>]
let ``a change in a protected place is the human's, and the other repos get their cards`` () =
    reviewed None (fun ws ->
        write (at ws ".github/hooks/check.json") "{}\n"
        ok ws [ "open"; session ] |> ignore
        answer ws "review\nchange .github/hooks/check.json no\nchange shop-api/src/a.txt no\nrest ok" |> ignore
        let accepts = { nextOptions ws None with AcceptProtected = true }
        match Steps.nextWith false accepts DateTime.UtcNow with
        | Ok r -> Assert.Equal<string list>([ "review-fix-2__shop-api" ], keys r.Cards)
        | Error e -> failwith e.Message
        write (at ws "shop-api/src/a.txt") "two\n"
        accepted (hand ws "review-fix-2__shop-api" (isDone "C2"))
        let message = gateMessage (nextCards ws None)
        Assert.Contains("the change the human asked for in .github/hooks/check.json is not handed out", message)
        Assert.Contains("The fix of round 2 is finished", message))

[<Fact>]
let ``a change for the whole change goes to the card of every repo with a file, and each says what became of it`` () =
    reviewed None (fun ws ->
        answer ws "review\nchange all one language in every message\nchange shop-api/src/a.txt:2 say three\nremark all well done\nrest ok" |> ignore
        // the workspace itself has a file in the round too
        Assert.Equal<string list>([ "review-fix-1__shop-api"; "review-fix-1__web"; "review-fix-1" ], keys (nextCards ws None))
        let api, web = brief ws "review-fix-1__shop-api", brief ws "review-fix-1__web"
        Assert.Contains("make the changes C1, C2 the human asked for", api)
        Assert.Contains("  - C1 change all (the whole change): > one language in every message\n", api)
        Assert.Contains("make the changes C1 the human asked for", web)
        Assert.DoesNotContain("say three", web)
        for text in [ api; web; brief ws "review-fix-1" ] do
            Assert.Contains("  - R1 remark all (the whole change): > well done\n", text)
            Assert.Contains("C1 is for the whole change and also on the card of the other repos (shop-api, web, the workspace itself): do the part that lies in this repo", text)
        write (at ws "shop-api/src/a.txt") "three\n"
        has "change_not_answered: C1" (hand ws "review-fix-1__shop-api" (isDone "C2")).Reasons
        nextCards ws None |> ignore
        accepted (hand ws "review-fix-1__shop-api" (isDone "C1" + "," + isDone "C2"))
        has "change_not_answered: C1 says not done without why" (hand ws "review-fix-1__web" """{"id":"C1","done":false,"why":""}""").Reasons
        nextCards ws None |> ignore
        accepted (hand ws "review-fix-1__web" """{"id":"C1","done":false,"why":"no message lies here"}""")
        Assert.Equal<string list>([ "review-fix-1" ], keys (nextCards ws None))
        accepted (hand ws "review-fix-1" """{"id":"C1","done":false,"why":"only settings here"}""")
        Assert.Contains("2 change(s) done, 0 not done", gateMessage (nextCards ws None))
        ok ws [ "open"; session ] |> ignore
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("C1 change all (the whole change): one language in every message -> the fix says done: shop-api: done, a.txt:1; web: not done, no message lies here; the workspace itself: not done, only settings here", shown)
        Assert.Contains("apps/web/src/a.txt  [approved (round 1)]", shown)
        Assert.Contains("shop-api/src/a.txt  [open]", shown))

[<Fact>]
let ``a change for the whole change is not done while the fix of a repo gave no answer`` () =
    reviewed None (fun ws ->
        answer ws "review\nchange all one language in every message\nchange apps/web/src/a.txt no greeting\nrest ok" |> ignore
        let web = "review-fix-1__web"
        nextCards ws None |> ignore
        accepted (hand ws "review-fix-1__shop-api" (isDone "C1"))
        // the others are still at work
        let shown = ok ws [ "parts"; session; "--round"; "1" ]
        Assert.Contains("-> not answered by web, the workspace itself; shop-api: done, a.txt:1", shown)
        accepted (hand ws "review-fix-1" "{\"id\":\"C1\",\"done\":false,\"why\":\"only settings here\"}")
        for _ in 1 .. 9 do
            if (runOf ws web).State <> RunState.Failed then
                nextCards ws None |> ignore
                hand ws web "" |> ignore
        Assert.Equal(RunState.Failed, (runOf ws web).State)
        Assert.Contains($"The fix of round 1 failed ({web})", gateMessage (nextCards ws None))
        let reply (id: string) =
            let doc = JsonNode.Parse(ok ws [ "parts"; session; "--round"; "1"; "--json" ])
            doc["comments"].AsArray() |> Seq.find (fun c -> string c["id"] = id) |> fun c -> c["reply"]
        Assert.Equal("{\"done\":false,\"missing\":[\"web\"],\"text\":\"shop-api: done, a.txt:1; the workspace itself: not done, only settings here\"}", (reply "C1").ToJsonString())
        Assert.Null(reply "C2")
        let code, _, err = review ws [ "open"; session ]
        Assert.Equal(0, code)
        Assert.Contains("WARN changes of round 1 have no answer from every fix (C1 all (the whole change): not answered by web, C2 apps/web/src/a.txt: not answered by web). The new round does not ask for them again", err)
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("C1 change all (the whole change): one language in every message -> not answered by web; shop-api: done, a.txt:1; the workspace itself: not done, only settings here", shown)
        Assert.DoesNotContain("the fix says done", shown))

[<Fact>]
let ``when no fix did what was asked for the whole change, the round waits for the human although no file is open`` () =
    reviewed (Some 2) (fun ws ->
        answer ws "review\nchange all one language in every message\nrest ok" |> ignore
        nextCards ws None |> ignore
        for card in [ "review-fix-1__shop-api"; "review-fix-1__web"; "review-fix-1" ] do
            accepted (hand ws card """{"id":"C1","done":false,"why":"the texts are a contract"}""")
        Assert.Contains("0 change(s) done, 1 not done", gateMessage (nextCards ws None))
        ok ws [ "open"; session ] |> ignore
        let shown = ok ws [ "parts"; session ]
        Assert.DoesNotContain("[open]", shown)
        Assert.Contains("the fix says NOT done: shop-api: not done, the texts are a contract; web: not done, the texts are a contract; the workspace itself: not done, the texts are a contract", shown)
        let message = gateMessage (nextCards ws None)
        Assert.Contains("round 2 has no verdict file, so approve is refused", message)
        Assert.True((Steps.reviewGateRefusal ws session "review-final").IsSome)
        // it counts for the limit of the lane like every other change
        answer ws "review\nchange all please\nrest ok" |> ignore
        Assert.Contains("The limit of 2 review round(s) with changes is reached", gateMessage (nextCards ws None)))

[<Fact>]
let ``a change for the whole change has one card without a repo table, with the files every fix may change`` () =
    single (fun ws ->
        answer ws "review\nchange all no\nrest ok" |> ignore
        let card = nextCards ws None |> List.exactlyOne
        Assert.Equal("review-fix-1", string card["key"])
        for f in [ "src/a.txt"; "src/" ] do Assert.Contains(f, declared card)
        let text = brief ws "review-fix-1"
        Assert.Contains("  - C1 change all (the whole change): > no\n", text)
        Assert.DoesNotContain("other repos", text)
        accepted (hand ws "review-fix-1" (isDone "C1"))
        Assert.Contains("1 change(s) done, 0 not done", gateMessage (nextCards ws None)))

[<Fact>]
let ``one more round is refused after a verdict for the whole round, since no card would come`` () =
    reviewed (Some 1) (fun ws ->
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        let code, _, err = review ws [ "more"; session ]
        Assert.Equal(1, code)
        Assert.Contains("for the whole round, so no fix is given out", err)
        Assert.DoesNotContain("step next", err))

[<Fact>]
let ``a verdict for the whole round gives no card, as before`` () =
    reviewed None (fun ws ->
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        let message = gateMessage (nextCards ws None)
        Assert.Contains("changes_requested (source cli", message)
        Assert.DoesNotContain("fix of round", message))

[<Fact>]
let ``a round changed by an agent is refused at step done, and a finding stored with the command is not`` () =
    // as Program.main runs every command: what the tool writes is journaled
    Protected.install ()
    try
      reviewed None (fun ws ->
        answer ws "review\nchange shop-api/src/a.txt no\nrest ok" |> ignore
        nextCards ws None |> ignore
        write (at ws "shop-api/src/a.txt") "two\n"
        let key = "review-fix-1__shop-api"
        ok ws [ "findings"; "add"; session; "--at"; "shop-api/src/a.txt:1"; "--severity"; "minor"; "--claim"; "c"; "--evidence"; "e"; "--suggest"; "s" ] |> ignore
        let verdict = ReviewStore.verdictPath ws session 1
        let was = File.ReadAllText verdict
        File.WriteAllText(verdict, was.Replace("changes_requested", "approved"))
        let r = hand ws key (isDone "C1")
        has "protected_area_touched: _code_agent/s1/review/round-1/verdict.json" r.Reasons
        hasNot "round.json" r.Reasons
        File.WriteAllText(verdict, was)
        nextCards ws None |> ignore
        accepted (hand ws key (isDone "C1")))
    finally
        PathSafety.setWriteObserver None

// ---------------------------------------------------------------------------
// Without a repo table: nothing passes the gate that no package showed
// ---------------------------------------------------------------------------

[<Fact>]
let ``a reason an agent wrote for the human is refused at step done, and one given with the command is not`` () =
    Protected.install ()
    try
      reviewed None (fun ws ->
        answer ws "review\nchange shop-api/src/a.txt no\nrest ok" |> ignore
        ok ws [ "findings"; "add"; session; "--at"; "shop-api/src/a.txt:1"; "--severity"; "blocker"; "--claim"; "c"; "--evidence"; "e"; "--suggest"; "s" ] |> ignore
        nextCards ws None |> ignore
        write (at ws "shop-api/src/a.txt") "two\n"
        let key = "review-fix-1__shop-api"
        let reason = Owner.reasonPath ws session "final"
        write reason """{"gate":"final","run":"","reason":"The human accepts it.","covers":["findings:r1:F001"],"at":"x"}"""
        has "protected_area_touched: _code_agent/s1/review/owner/reasons/final.json" (hand ws key (isDone "C1")).Reasons
        File.Delete reason
        nextCards ws None |> ignore
        match Owner.approveReason ws session "final" "It ships as it is." DateTime.UtcNow with Ok _ -> () | Error e -> failwith e
        accepted (hand ws key (isDone "C1")))
    finally
        PathSafety.setWriteObserver None

[<Fact>]
let ``the prior-work answer an agent wrote is refused at step done, and the one of the human's command is not`` () =
    Protected.install ()
    try
      reviewed None (fun ws ->
        answer ws "review\nchange shop-api/src/a.txt no\nrest ok" |> ignore
        // a card with a prior-work check, which the command asks for
        let card = JsonObject()
        let shown: MemoryPrior.Shown list = [ { Source = "spec"; Path = "specs/001-old/spec.md"; Heading = "Old"; Date = "2026-01-01"; Status = "done" } ]
        MemoryPrior.putOnCard card { Shown = shown; Candidates = [ "spec", 1 ]; Leads = []; LeadsNote = None } shown
        PathSafety.SafeDir.CreateDirectory(at ws "_code_agent/s1/runs/specify__requirements__0") |> ignore
        PathSafety.SafeFile.WriteAllText(at ws "_code_agent/s1/runs/specify__requirements__0/card.json", card.ToJsonString())
        nextCards ws None |> ignore
        write (at ws "shop-api/src/a.txt") "two\n"
        let key = "review-fix-1__shop-api"
        let file = MemoryPrior.answerPath ws session
        write file """{"answer":"proceed","source":"cli","entry":"x","cited":[],"at":"x"}"""
        has "protected_area_touched: _code_agent/s1/prior-work/answer.json" (hand ws key (isDone "C1")).Reasons
        Directory.Delete(Path.GetDirectoryName file, true)
        nextCards ws None |> ignore
        use out = new StringWriter()
        let human (a: string) =
            let code = MemoryPrior.runCli ws DateTime.UtcNow out out [ "answer"; session; a ]
            Assert.True((code = 0), string out)
        human "proceed"
        Assert.True(File.Exists file)
        accepted (hand ws key (isDone "C1"))
        // and between two steps
        human "extend"
        nextCards ws None |> ignore)
    finally
        PathSafety.setWriteObserver None

[<Fact>]
let ``the hook blocks the prior-work answer in the forms of the other commands of the human`` () =
    single (fun ws ->
        nextCards ws None |> ignore
        let hook (command: string) =
            let o, input = JsonObject(), JsonObject()
            input["command"] <- JsonValue.Create command
            for k, v in [ "cwd", ws; "hook_event_name", "PreToolUse"; "session_id", "c1"; "tool_name", "Bash" ] do o[k] <- JsonValue.Create v
            o["tool_input"] <- input
            (Hooks.handleIn 60_000 "pre-bash" (o.ToJsonString()) DateTime.UtcNow).Code
        let forms (area: string) (verb: string) (rest: string) =
            [ $"reins {area} {verb} {rest}"; $"/usr/local/bin/reins {area} {verb} {rest}"; $"\"/opt/my tools/reins\" {area} {verb} {rest}"; $"reins.exe {area} {verb} {rest}"
              $"dotnet /x/Agentic.Tool.dll {area} {verb} {rest}"; $"agentic-tool {area} {verb} {rest}"; $"reins {area} \\\n  {verb} {rest}"; $"reins \\\n {area} {verb} {rest}"; $"ls\nreins {area} {verb} {rest}"
              $"echo {rest} | xargs reins {area} {verb}"; $"echo '{area} {verb} {rest}' | xargs reins"; $"printf '%%s\\n' {verb} | xargs -I{{}} reins {area} {{}} {rest}"
              $"bash -c 'reins {area} {verb} {rest}'"; $"eval \"reins {area} {verb} {rest}\""; $"CI=1 timeout 60 reins {area} {verb} {rest}"; $"reins '{area}' \"{verb}\" {rest}"; $"(reins {area} {verb} {rest})"
              $"echo 'reins {area} {verb} {rest}' | sh" ]
        // put together by the shell: seen for none of these commands (an admitted gap, as in the table of the guard)
        let gaps (area: string) (verb: string) (rest: string) =
            [ $"R=reins; $R {area} {verb} {rest}"; $"A={area}; reins $A {verb} {rest}"; $"V={verb}; reins {area} $V {rest}"; $"$(which reins) {area} {verb} {rest}" ]
        for area, verb, rest in [ "owner", "approve-reason", "s1 final --reason x"; "prior-work", "answer", "s1 proceed" ] do
            for c in forms area verb rest do Assert.True((hook c = 2), c)
            for c in gaps area verb rest do Assert.True((hook c = 0), c)
        Assert.Equal(2, hook "reins prior-work --target . answer s1 proceed")
        Assert.Equal(2, hook "echo x > _code_agent/s1/prior-work/answer.json")
        for c in [ "cat _code_agent/s1/prior-work/answer.json"; "grep -rn 'reins prior-work answer s1 proceed' docs" ] do Assert.Equal(0, hook c))

/// The review gate waits for an answer in the chat c1.
let private inChat (ws: string) =
    match RunGuard.read ws session "r1" with
    | Ok(Some l) ->
        let gate: RunGuard.OpenGate = { Gate = "review-final"; Options = [ "approve"; "reject" ]; IssuedAt = DateTime.UtcNow.AddMinutes(-1.0).ToString("o"); Chat = Some "c1" }
        Assert.Equal(Ok(), RunGuard.write ws { l with Attest = RunGuard.attestHook; OpenGates = [ gate ] })
    | other -> failwith $"{other}"

let private typed (ws: string) (text: string) =
    let o = JsonObject()
    for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", "c1"; "prompt", text ] do o[k] <- JsonValue.Create v
    Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) DateTime.UtcNow |> ignore

[<Fact>]
let ``the record of an abandoned gate says that the review was answered by file, and when the sender is not known`` () =
    for text, note in [ "review\nchange src/a.txt no\nrest ok", "answered by file"; "approve", "'approve'" ] do
        single (fun ws ->
            nextCards ws None |> ignore
            inChat ws
            ok ws [ "parts"; session ] |> ignore
            typed ws text
            Steps.closeSession ws session DateTime.UtcNow |> ignore
            let d = GateRecords.readAll ws |> fst |> List.filter (fun d -> d.Record = "gate_abandoned") |> List.exactlyOne
            Assert.Equal("closed_answer_not_passed", d.Answer)
            let said = String.Join(" ", d.Recommendations)
            Assert.Contains(note, said)
            Assert.Contains("who sent it is not known", said))

let private gateNow (ws: string) = Steps.reviewGateRefusal ws session "review-final"

let private commit (ws: string) (paths: string list) =
    git ws ("add" :: paths) |> ignore
    git ws [ "commit"; "-q"; "-m"; "more" ] |> ignore

let private package (ws: string) (round: int) = File.ReadAllText(at (ReviewStore.roundDir ws session round) "diff.patch")

[<Fact>]
let ``without a repo table the gate and its card look at the files again after the verdict`` () =
    for how in [ "a new file"; "a commit"; "an edit" ] do
        single (fun ws ->
            answer ws "review\nrest ok" |> ignore
            Assert.Equal(None, gateNow ws)
            Assert.Contains("Reply approve to pass the gate", gateMessage (nextCards ws None))
            let file = if how = "an edit" then "src/a.txt" else "src/late.txt"
            write (at ws file) "late\n"
            if how = "a commit" then commit ws [ "src" ]
            Assert.Contains(file, defaultArg (gateNow ws) $"{how}: the gate lets it pass")
            let message = gateMessage (nextCards ws None)
            Assert.Contains("approve is refused", message)
            Assert.Contains(file, message))

[<Fact>]
let ``a document of the lane that is committed as it was named costs no round, and one that changed does`` () =
    single (fun ws ->
        write (at ws "specs/001/api-key.md") "one\n"
        write (at ws "specs/001/tasks.md") "- [ ] T001\n"
        ok ws [ "open"; session; "--base"; "HEAD~1" ] |> ignore
        // between the package and the answer
        commit ws [ "specs/001/api-key.md" ]
        answer ws "review\nrest ok" |> ignore
        commit ws [ "specs" ]
        Assert.Equal(None, gateNow ws)
        write (at ws "specs/001/tasks.md") "- [x] T001\n"
        commit ws [ "specs" ]
        Assert.Contains("specs/001/tasks.md", defaultArg (gateNow ws) "it passes"))

[<Fact>]
let ``without a repo table the next package starts at the head of the round, not at the commit of the verdict`` () =
    single (fun ws ->
        let head = (ReviewStore.readRound ws session 1 |> Result.toOption).Value.Head
        write (at ws "src/between.txt") "nobody saw this\n"
        commit ws [ "src" ]
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        write (at ws "src/a.txt") "two\n"
        commit ws [ "src" ]
        ok ws [ "open"; session ] |> ignore
        Assert.Equal(head, (ReviewStore.readRound ws session 2 |> Result.toOption).Value.Base)
        Assert.Contains("src/between.txt", package ws 2))

[<Fact>]
let ``on the main branch the package starts where the session did`` () =
    single (fun ws ->
        Assert.Equal("main", (git ws [ "branch"; "--show-current" ]).Trim())
        ok ws [ "open"; session ] |> ignore
        Assert.Contains("src/a.txt", package ws 2)
        write (at ws "src/late.txt") "late\n"
        commit ws [ "src" ]
        ok ws [ "open"; session ] |> ignore
        Assert.Contains("src/a.txt", package ws 3)
        Assert.Contains("src/late.txt", package ws 3))

[<Fact>]
let ``an empty package is approved only when it is known that nothing changed`` () =
    // the session has no card, so nobody knows where it began
    workspaceWith Ignores "[]" gateStep true (fun ws ->
        write (at ws "src/a.txt") "one\n"
        commitAll ws "work"
        Directory.CreateDirectory(Runs.sessionDir ws "free") |> ignore
        ok ws [ "open"; "free" ] |> ignore
        let code, _, why = review ws [ "verdict"; "free"; "approved" ]
        Assert.Equal(1, code)
        Assert.Contains("reins review open free --base <commit>", why)
        ok ws [ "open"; "free"; "--base"; "HEAD~1" ] |> ignore
        ok ws [ "verdict"; "free"; "approved" ] |> ignore)
    // it is known, and there is nothing
    workspaceWith Ignores "[]" gateStep true (fun ws ->
        setCards ws [ 1, [ "src/a.txt" ] ]
        nextCards ws None |> ignore
        atGate ws
        accepted (doneWith ws card1 "")
        accepted (doneWith ws "fan__impl__9" "")
        ok ws [ "open"; session ] |> ignore
        ok ws [ "verdict"; session; "approved" ] |> ignore
        Assert.Equal(None, gateNow ws))
    // it is known, and a given base hides what there is
    single (fun ws ->
        ok ws [ "open"; session; "--base"; "HEAD" ] |> ignore
        let code, _, why = review ws [ "verdict"; session; "approved" ]
        Assert.Equal(1, code)
        Assert.Contains("--base", why))

[<Fact>]
let ``what is not in the package is named wherever the human reads about it`` () =
    single (fun ws ->
        write (at ws "specs/001/contracts/schema.sql") "drop table x;\n"
        makeRepo (at ws "vendor/lib")
        let line = "not committed, not in this package: specs/001/contracts/schema.sql, vendor/lib/"
        Assert.Contains(line, ok ws [ "open"; session ])
        Assert.Contains(line, ok ws [ "parts"; session ])
        Assert.Contains(line, gateMessage (nextCards ws None))
        match RunGuard.read ws session "r1" with
        | Ok(Some l) ->
            let gate: RunGuard.OpenGate = { Gate = "review-final"; Options = [ "approve"; "reject" ]; IssuedAt = "2026-12-24T11:00:00.0000000Z"; Chat = Some "c1" }
            RunGuard.write ws { l with Attest = RunGuard.attestHook; OpenGates = [ gate ] } |> ignore
        | other -> failwith $"{other}"
        ok ws [ "parts"; session ] |> ignore
        let o = JsonObject()
        for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", "c1"; "prompt", "review\nrest ok" ] do o[k] <- JsonValue.Create v
        let said = (Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) DateTime.UtcNow).Out
        Assert.Contains("recorded your answer", said)
        Assert.Contains(line, said)
        // showing the list again after the answer does not tell anybody before it
        write (at ws "specs/001/late.md") "late\n"
        Assert.Contains("specs/001/late.md", ok ws [ "parts"; session ])
        Assert.Contains("new or changed since the list was shown: specs/001/late.md.", ok ws [ "answer"; session ])
        File.Delete(at ws "specs/001/late.md")
        Assert.Contains(line, gateMessage (nextCards ws None)))

[<Fact>]
let ``a file that belongs to nobody has another way out than a commit`` () =
    single (fun ws ->
        write (at ws "todo.txt") "milk\n"
        let code, _, why = review ws [ "verdict"; session; "approved" ]
        Assert.Equal(1, code)
        Assert.Contains("move it, or list it in .git/info/exclude", why)
        File.AppendAllText(at ws ".git/info/exclude", "todo.txt\n")
        ok ws [ "verdict"; session; "approved" ] |> ignore)

/// One repository without a repo table; `before` puts it in the state in which the first card of the session finds it.
let private started (before: string -> unit) (f: string -> unit) =
    workspaceWith Ignores "[]" gateStep true (fun ws ->
        before ws
        setCards ws [ 1, [ "src/a.txt" ] ]
        nextCards ws None |> ignore
        f ws)

let private work (ws: string) (file: string) =
    write (at ws file) (file + "\n")
    commit ws [ file ]

let private refusedVerdict (ws: string) (name: string) : string =
    match review ws [ "verdict"; name; "approved" ] with
    | 1, _, why -> why
    | code, out, _ -> failwith $"approved ended with {code}: {out}"

[<Fact>]
let ``a second empty package is approved no more than the first, and none starts where an empty one did`` () =
    // no card, so nobody knows where the session began
    workspaceWith Ignores "[]" gateStep true (fun ws ->
        work ws "src/a.txt"
        Directory.CreateDirectory(Runs.sessionDir ws "free") |> ignore
        ok ws [ "open"; "free" ] |> ignore
        Assert.Contains("is empty", refusedVerdict ws "free")
        ok ws [ "verdict"; "free"; "changes_requested" ] |> ignore
        ok ws [ "open"; "free" ] |> ignore
        Assert.Contains("is empty", refusedVerdict ws "free")
        ok ws [ "verdict"; "free"; "changes_requested" ] |> ignore
        // the later commit alone would hide the first one
        work ws "src/b.txt"
        ok ws [ "open"; "free" ] |> ignore
        Assert.Contains("is empty", refusedVerdict ws "free")
        // what was shown once and then changed no more may be approved, also after two such rounds
        ok ws [ "open"; "free"; "--base"; "HEAD~2" ] |> ignore
        ok ws [ "verdict"; "free"; "changes_requested" ] |> ignore
        ok ws [ "open"; "free" ] |> ignore
        ok ws [ "verdict"; "free"; "changes_requested" ] |> ignore
        ok ws [ "open"; "free" ] |> ignore
        ok ws [ "verdict"; "free"; "approved" ] |> ignore)

[<Fact>]
let ``a file nobody was told about costs a round when it is committed, and the verdict names it`` () =
    let late = "specs/001/late.sql"
    let isNamed (ws: string) (text: string) =
        Assert.Contains($"new or changed since the list was shown: {late}", text)
        commit ws [ "specs" ]
        Assert.Contains(late, defaultArg (gateNow ws) "the gate lets it pass")
    // made after the package, answered for the whole round and by file
    single (fun ws ->
        write (at ws late) "drop table x;\n"
        ok ws [ "verdict"; session; "approved" ] |> isNamed ws)
    single (fun ws ->
        write (at ws late) "drop table x;\n"
        answer ws "review\nrest ok" |> isNamed ws)
    // told, and then changed
    single (fun ws ->
        write (at ws late) "one\n"
        Assert.Contains(late, ok ws [ "open"; session; "--base"; "HEAD~1" ])
        write (at ws late) "two\n"
        ok ws [ "verdict"; session; "approved" ] |> isNamed ws)
    // made after the verdict: showing the list again does not make it seen
    single (fun ws ->
        answer ws "review\nrest ok" |> ignore
        write (at ws late) "drop table x;\n"
        Assert.Contains(late, ok ws [ "parts"; session ])
        commit ws [ "specs" ]
        Assert.Contains(late, defaultArg (gateNow ws) "the gate lets it pass"))
    // the list was shown again before the answer: that is telling
    single (fun ws ->
        write (at ws late) "one\n"
        makeRepo (at ws "vendor/lib")
        Assert.Contains(late, ok ws [ "parts"; session ])
        Assert.DoesNotContain("new or changed since", answer ws "review\nrest ok")
        commit ws [ "specs" ]
        Assert.Equal(None, gateNow ws))

let private startNote = "The package starts at the commit where this session started"

[<Fact>]
let ``commits of the session on the main branch are shown when the branch is made after them`` () =
    started ignore (fun ws ->
        work ws "src/on-main.txt"
        git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore
        work ws "src/on-feat.txt"
        ok ws [ "open"; session ] |> ignore
        for (file: string) in [ "src/on-main.txt"; "src/on-feat.txt" ] do Assert.Contains(file, package ws 1)
        Assert.Contains(startNote, File.ReadAllText(at (ReviewStore.roundDir ws session 1) "package.md")))

[<Fact>]
let ``a normal branch shows its own commits, also after a merge of the main branch`` () =
    let packageText (ws: string) = File.ReadAllText(at (ReviewStore.roundDir ws session 1) "package.md")
    let mergeMain (ws: string) =
        git ws [ "checkout"; "-q"; "main" ] |> ignore
        work ws "src/foreign.txt"
        git ws [ "checkout"; "-q"; "feat" ] |> ignore
        git ws [ "merge"; "-q"; "--no-edit"; "main" ] |> ignore
    let branch (ws: string) = git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore
    // no merge
    started branch (fun ws ->
        work ws "src/own.txt"
        git ws [ "checkout"; "-q"; "main" ] |> ignore
        work ws "src/foreign.txt"
        git ws [ "checkout"; "-q"; "feat" ] |> ignore
        ok ws [ "open"; session ] |> ignore
        Assert.Contains("src/own.txt", package ws 1)
        Assert.DoesNotContain("src/foreign.txt", package ws 1)
        Assert.DoesNotContain(startNote, packageText ws))
    // the branch had a commit before the session
    started (fun ws -> branch ws; work ws "src/before.txt") (fun ws ->
        work ws "src/own.txt"
        mergeMain ws
        ok ws [ "open"; session ] |> ignore
        for (file: string) in [ "src/own.txt"; "src/before.txt" ] do Assert.Contains(file, package ws 1)
        Assert.DoesNotContain("src/foreign.txt", package ws 1)
        Assert.DoesNotContain(startNote, packageText ws))
    // the session started where the branch did: what came in with the merge is shown too, and the package says so
    started branch (fun ws ->
        work ws "src/own.txt"
        mergeMain ws
        Assert.Contains("some may be other people's", ok ws [ "open"; session ])
        for (file: string) in [ "src/own.txt"; "src/foreign.txt" ] do Assert.Contains(file, package ws 1)
        Assert.Contains(startNote, packageText ws)
        Assert.Contains("some may be other people's", packageText ws))

let private before = "changed between the start of the session and the start of this package, so not shown, or not all of it: "

/// Everything the human reads about the round that is open: `review parts`, the line of the prompt hook and the gate card.
let private toldInChat (ws: string) (text: string) : string list =
    match RunGuard.read ws session "r1" with
    | Ok(Some l) ->
        let gate: RunGuard.OpenGate = { Gate = "review-final"; Options = [ "approve"; "reject" ]; IssuedAt = "2026-12-24T11:00:00.0000000Z"; Chat = Some "c1" }
        RunGuard.write ws { l with Attest = RunGuard.attestHook; OpenGates = [ gate ] } |> ignore
    | other -> failwith $"{other}"
    let parts = ok ws [ "parts"; session ]
    let o = JsonObject()
    for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", "c1"; "prompt", text ] do o[k] <- JsonValue.Create v
    let said = (Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) DateTime.UtcNow).Out
    Assert.Contains("recorded your answer", said)
    [ parts; said; gateMessage (nextCards ws None) ]

[<Fact>]
let ``a package that starts later than the session names what it leaves out, in every round until one shows it`` () =
    single (fun ws ->
        let start = (git ws [ "rev-parse"; "HEAD~1" ]).Trim()
        // the package of the whole session says nothing
        Assert.DoesNotContain(before, String.Join("\n", toldInChat ws "review\nrest ok"))
        work ws "src/b.txt"
        let line = $"{before}src/a.txt; reins review open s1 --base {start} shows it all"
        Assert.Contains(line, ok ws [ "open"; session; "--base"; "HEAD~1" ])
        Assert.Contains(line, File.ReadAllText(at (ReviewStore.roundDir ws session 2) "package.md"))
        for text in toldInChat ws "review\nchange src/b.txt no\nrest ok" do Assert.Contains(line, text)
        // answered by file: the next round starts at the same commit
        ok ws [ "answer"; session ] |> ignore
        nextCards ws None |> ignore
        work ws "src/c.txt"
        accepted (hand ws "review-fix-2" (isDone "C1"))
        Assert.Contains(line, ok ws [ "open"; session ])
        Assert.Contains(line, ok ws [ "parts"; session ])
        // given with a base that shows it
        Assert.DoesNotContain(before, ok ws [ "open"; session; "--base"; start ]))
    // answered for the whole round: the next one starts at its head, and that round did not show the file either
    single (fun ws ->
        work ws "src/b.txt"
        ok ws [ "open"; session; "--base"; "HEAD~1" ] |> ignore
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        work ws "src/c.txt"
        ok ws [ "open"; session ] |> ignore
        Assert.Contains($"{before}src/a.txt;", ok ws [ "parts"; session ]))
    // a file of which the package shows only the last change
    single (fun ws ->
        write (at ws "src/a.txt") "one\ntwo\n"
        commit ws [ "src" ]
        ok ws [ "open"; session; "--base"; "HEAD~1" ] |> ignore
        Assert.Contains($"{before}src/a.txt;", ok ws [ "parts"; session ]))
    // the round before showed all of it
    single (fun ws ->
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        work ws "src/b.txt"
        Assert.DoesNotContain(before, ok ws [ "open"; session ]))

/// Neither the cards nor the reflog say any more where the session started: a second card of the first second recorded another
/// commit, and the reflog went away.
let private forgetStart (ws: string) (start: string) =
    let runs = at (Runs.sessionDir ws session) "runs"
    let commit (rev: string) = (git ws [ "rev-parse"; rev ]).Trim()
    let first = File.ReadAllText(at runs $"{card1}/run.json")
    Assert.Contains(commit start, first)
    write (at runs "z__impl__1/run.json") (first.Replace(commit start, commit "HEAD").Replace(card1, "z__impl__1"))
    File.Delete(at ws ".git/logs/HEAD")

[<Fact>]
let ``a base that was given is told when nobody knows where the session started, as long as a package goes back to it`` () =
    let line (given: string) = $"not known what was left out before {given.Substring(0, 12)}, the commit given with --base: neither a card nor the reflog says where the session started; reins review open s1 --base REV with an earlier commit shows more"
    let notes (ws: string) = match AnswerView.review ws session None with Ok o -> [ for n in o["notes"].AsArray() -> n.ToString() ] | Error(_, e) -> failwith e
    single (fun ws ->
        work ws "src/b.txt"
        let given = (git ws [ "rev-parse"; "HEAD~1" ]).Trim()
        // known: the line that names the files, and not this one
        let known = ok ws [ "open"; session; "--base"; given ]
        Assert.Contains($"{before}src/a.txt;", known)
        Assert.DoesNotContain("not known what was left out", known)
        // the draft of before the session: with the record of the first card it would count as new
        git ws [ "checkout"; "-q"; "--"; "docs/notes.md" ] |> ignore
        forgetStart ws "HEAD~2"
        // the human takes what this test did to the records
        match Steps.nextWith false { nextOptions ws None with AcceptProtected = true } DateTime.UtcNow with Ok _ -> () | Error e -> failwith e.Message
        let line = line given
        Assert.Contains(line, ok ws [ "open"; session; "--base"; given ])
        Assert.Contains(line, File.ReadAllText(at (ReviewStore.roundDir ws session 3) "package.md"))
        Assert.Contains(line, notes ws)
        for text in toldInChat ws "review\nchange src/b.txt no\nrest ok" do Assert.Contains(line, text)
        // answered by file: the next round starts at the same commit
        ok ws [ "answer"; session ] |> ignore
        nextCards ws None |> ignore
        work ws "src/c.txt"
        accepted (hand ws "review-fix-3" (isDone "C1"))
        Assert.Contains(line, ok ws [ "open"; session ])
        // answered as a whole: the next one starts at its head, and goes back to that commit
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        work ws "src/d.txt"
        Assert.Contains(line, ok ws [ "open"; session ])
        // it stops nothing
        ok ws [ "verdict"; session; "approved" ] |> ignore)
    // nobody gave a commit: the package says by itself where it starts
    started ignore (fun ws ->
        work ws "src/a.txt"
        forgetStart ws "HEAD~1"
        Assert.DoesNotContain("not known what was left out", ok ws [ "open"; session ]))

[<Fact>]
let ``many files that a package leaves out are counted`` () =
    started ignore (fun ws ->
        for n in 10 .. 39 do write (at ws $"src/f{n}.txt") "x\n"
        commit ws [ "src" ]
        work ws "src/last.txt"
        let out = ok ws [ "open"; session; "--base"; "HEAD~1" ]
        Assert.Contains($"{before}src/f10.txt, ", out)
        Assert.Contains("src/f29.txt and 10 more;", out))

[<Fact>]
let ``after a rewritten history the human is told only when something is missing`` () =
    // the session began on a commit of main that was rewritten, and then made a branch
    started (fun ws -> work ws "src/unpushed.txt") (fun ws ->
        work ws "src/on-main.txt"
        git ws [ "checkout"; "-q"; "-b"; "upstream"; "HEAD~2" ] |> ignore
        work ws "src/other.txt"
        git ws [ "cherry-pick"; "main~1"; "main" ] |> ignore
        git ws [ "branch"; "-q"; "-f"; "main"; "upstream" ] |> ignore
        git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore
        work ws "src/on-feat.txt"
        ok ws [ "open"; session ] |> ignore
        let parts = ok ws [ "parts"; session ]
        Assert.Contains($"{before}src/on-main.txt, src/other.txt, src/unpushed.txt (after a merge", parts)
        Assert.Contains("some may be other people's", parts))
    // the commits of a branch were rewritten: the package shows them all
    started (fun ws -> git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore; work ws "src/before.txt") (fun ws ->
        work ws "src/own.txt"
        git ws [ "reset"; "-q"; "--soft"; "HEAD~2" ] |> ignore
        git ws [ "commit"; "-q"; "-m"; "one commit" ] |> ignore
        let out = ok ws [ "open"; session ]
        Assert.Contains("src/own.txt", package ws 1)
        for (text: string) in [ before; "WARNING"; "is no longer in the history" ] do Assert.DoesNotContain(text, out))

[<Fact>]
let ``a repository without a commit when the session started is shown whole`` () =
    let unborn (ws: string) =
        Directory.Move(at ws ".git", at (Path.GetDirectoryName ws |> string) "git-before")
        git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
    started unborn (fun ws ->
        work ws "src/a.txt"
        work ws "src/b.txt"
        ok ws [ "open"; session ] |> ignore
        for (file: string) in [ "src/a.txt"; "src/b.txt" ] do Assert.Contains(file, package ws 1)
        Assert.Contains("src/b.txt", ok ws [ "parts"; session ])
        Assert.Contains("The repository had no commit", File.ReadAllText(at (ReviewStore.roundDir ws session 1) "package.md"))
        let r = (ReviewStore.readRound ws session 1 |> Result.toOption).Value
        Assert.Contains("src/a.txt", defaultArg (ReviewRequest.arvLeavesOut ws r) "arv shows all of it")
        // the start a refusal names can be given
        ok ws [ "open"; session; "--base"; r.Base ] |> ignore
        Assert.Contains("src/a.txt", package ws 2))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a signed answer whose verdict file says something else gives out no fix, until the human answered the round again`` () =
    KeysTests.withDesk (fun root desk ->
        reviewed None (fun ws ->
            Assert.Equal(0, (let code, _, _ = desk.Key [ "add"; "ssh"; KeysTests.makeKey root "mine" "open sesame" ] in code))
            let signed (text: string) =
                let file = at root "signed.txt"
                File.WriteAllText(file, text)
                let out, err = new StringWriter(), new StringWriter()
                Assert.True((ReviewCli.runSigned (Some desk.At) None None out err DateTime.UtcNow ws [ "answer"; session; "--round"; "1"; "--file"; file; "--sign" ] = 0), err.ToString())
            signed "review\nchange shop-api/src/a.txt:2 say three\nrest ok"
            let path = ReviewStore.verdictPath ws session 1
            let good = File.ReadAllText path
            File.WriteAllText(path, good.Replace("say three", "delete the tests"))
            let message = gateMessage (nextCards ws None)
            Assert.Contains("and its decision record do not agree, so it does not count", message)
            Assert.Contains("human answers round 1 again", message)
            signed "review\nchange apps/web/src/a.txt no greeting\nrest ok"
            Assert.Equal<string list>([ "review-fix-1__web" ], keys (nextCards ws None))
            Assert.Contains("no greeting", brief ws "review-fix-1__web")
            // the fix is out already: a new answer to this round would give out nothing, and the old one counts no more
            File.WriteAllText(path, good.Replace("say three", "delete the tests"))
            Assert.Contains("the human answers a new round: reins review open s1", gateMessage (nextCards ws None))
            let left = hand ws "review-fix-1__web" (isDone "C1")
            has "verdict_not_valid" left.Reasons
            let file = at root "signed.txt"
            let code, _, err = review ws [ "answer"; session; "--round"; "1"; "--file"; file ]
            Assert.Equal(1, code)
            Assert.Contains("a fix of round 1 was given out", err)
            let again = ok ws [ "open"; session ]
            Assert.Contains("[open]", ok ws [ "parts"; session ])
            // the package, the list and the gate card say that nothing of round 1 is taken over
            for text in [ again; ok ws [ "parts"; session ]; gateMessage (nextCards ws None) ] do
                Assert.Contains("the answer to round 1 does not count: its verdict file and its decision record do not agree: ", text)))

[<Fact>]
let ``changes whose verdict file is lost or broken give out no fix, and the gate card says the way out`` () =
    reviewed None (fun ws ->
        let path = ReviewStore.verdictPath ws session 1
        answer ws "review\nchange shop-api/src/a.txt:2 say three\nrest ok" |> ignore
        let was = File.ReadAllBytes path
        let broken = [ (fun () -> File.Delete path); (fun () -> File.WriteAllText(path, "{")) ]
        for lose in broken do
            lose ()
            let message = gateMessage (nextCards ws None)
            for part in [ "does not count"; "a write that failed or an edit"; "human answers round 1 again" ] do Assert.Contains(part, message)
            Assert.DoesNotContain("has no verdict file", message)
            File.WriteAllBytes(path, was)
        Assert.Equal<string list>([ "review-fix-1__shop-api" ], keys (nextCards ws None))
        for lose in broken do
            lose ()
            let message = gateMessage (nextCards ws None)
            Assert.Contains("does not count", message)
            Assert.Contains("the human answers a new round: reins review open s1", message)
            Assert.DoesNotContain("must be given again", message)
            Assert.Contains(ReviewParts.replyProblems ws session 1 "shop-api" (System.Text.Json.Nodes.JsonObject()), fun (r: string) -> r.StartsWith("verdict_not_valid", StringComparison.Ordinal))
            File.WriteAllBytes(path, was)
        File.Delete path
        has "verdict_not_valid" (hand ws "review-fix-1__shop-api" (isDone "C1")).Reasons)
