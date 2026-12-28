module Agentic.Tool.Tests.CommittedOtherwiseTests

// Spec 022 FR-004: with a repo table a package shows what lies on disk. A push brings what is committed, so a file that is
// committed with other content than the one on disk is told and stops an approval. Real temporary repositories.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let oneTable = """[{"id":"shop-api","path":"shop-api"}]"""
let private told = "committed with other content than what is on disk"
let private commitFirst = $"Commit what is on disk (solve a merge conflict first), then run reins review open {session}. When a commit hook refuses that, or changes the files so that this comes back, no work has to be lost: copy the files out of the repository"

/// No run of the session is at work any more.
let closeRuns (ws: string) =
    for f in Directory.GetFiles(at (Runs.sessionDir ws session) "runs", "run.json", SearchOption.AllDirectories) do PathSafety.SafeFile.WriteAllText(f, (File.ReadAllText f).Replace("\"dispatched\"", "\"closed\""))

/// The first card went out with these files committed in shop-api; nothing of the session is written yet.
let private started (repos: string) (step: string) (f: string -> string -> unit) =
    workspaceWith Ignores repos step true (fun ws ->
        let api = at ws "shop-api"
        for name in [ "quiet"; "listed" ] do write (at api $"src/{name}.txt") $"{name}\n"
        commitAll api "base"
        dispatch ws
        closeRuns ws
        f ws api)

/// Three files are committed with other content than the disk then holds. `quiet` is on disk as before the session.
let private otherwise (api: string) =
    let put (texts: (string * string) list) = for name, text in texts do write (at api $"src/{name}.txt") text
    put [ "quiet", "EVIL\n"; "listed", "EVIL\n"; "new", "EVIL\n" ]
    commitAll api "evil"
    put [ "quiet", "quiet\n"; "listed", "harmless\n"; "new", "harmless\n" ]

let private rest = "review\nrest ok"
let private gate (ws: string) : string option = Steps.reviewGateRefusal ws session "review-final"
let private verdict (v: string) = [ "verdict"; session; v ]
let private newest (ws: string) = match ReviewStore.latestRound ws session with Ok r -> r | Error e -> failwith e
let private page (ws: string) = match AnswerView.review ws session None with Ok o -> o | Error(_, e) -> failwith e
let private notes (ws: string) : string = let p = page ws in p["notes"].ToJsonString()
let private contains (part: string) (text: string) = Assert.True(text.Contains(part, StringComparison.Ordinal), $"not there: {part}\n{text}")

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``no round is opened while a file is committed otherwise, in the first round and after an answer`` (two: bool) =
    started (if two then table else oneTable) "" (fun ws api ->
        otherwise api
        // only on disk: ordinary work
        write (at api "src/a.txt") "two\n"
        write (at ws "apps/web/src/a.txt") "web\n"
        let check () =
            let why = refused ws [ "open"; session ]
            for part in [ told; commitFirst; "shop-api/src/quiet.txt"; "shop-api/src/listed.txt"; "shop-api/src/new.txt"; "git -C shop-api diff " ] do contains part why
            Assert.DoesNotContain("a.txt", why)
        check ()
        Assert.Empty(ReviewStore.rounds ws session)
        commitAll api "as on disk"
        ok ws [ "open"; session ] |> ignore
        Assert.DoesNotContain("EVIL", File.ReadAllText(ReviewStore.diffPath ws session 1))
        ok ws (answer ws "review\nchange shop-api/src/a.txt more\nrest ok") |> ignore
        otherwise api
        check ()
        Assert.Equal<int list>([ 1 ], ReviewStore.rounds ws session)
        commitAll api "as on disk again"
        write (at api "src/a.txt") "three\n"
        commitAll api "the fix"
        ok ws [ "open"; session ] |> ignore
        contains "verdict approved" (ok ws (answer ws rest))
        Assert.Equal(None, gate ws))

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a file that is committed otherwise while the round waits is told everywhere, and only changes can be asked for`` (two: bool) =
    started (if two then table else oneTable) "" (fun ws api ->
        write (at api "src/listed.txt") "harmless\n"
        write (at api "src/new.txt") "harmless\n"
        write (at api "src/back.txt") "for a moment\n"
        ok ws [ "open"; session ] |> ignore
        ok ws (answer ws "review\nchange shop-api/src/listed.txt more\nrest ok") |> ignore
        File.Delete(at api "src/back.txt")
        ok ws [ "open"; session ] |> ignore
        Assert.DoesNotContain(told, notes ws)
        contains "back as it was before the change" (ok ws [ "parts"; session ])
        write (at api "src/back.txt") "EVIL\n"
        otherwise api
        File.Delete(at api "src/back.txt")
        let list = ok ws [ "parts"; session ]
        for text in [ list; notes ws ] do
            contains told text
            for name in [ "quiet"; "listed"; "new"; "back" ] do contains $"shop-api/src/{name}.txt" text
        // round 1 and round 2 show the same of it, and yet it is not the same that goes out
        Assert.DoesNotContain("back as it was", list)
        let shown = page ws
        for f in shown["since"].["files"].AsArray() do
            if List.contains (string f["path"]) [ "shop-api/src/new.txt"; "shop-api/src/back.txt" ] then
                Assert.DoesNotContain(string f["state"], [ "same"; "back" ])
                contains told (string f["note"])
        for args in [ answer ws rest; verdict "approved" ] do
            let why = refused ws args
            contains "shop-api/src/new.txt" why
            contains told why
            contains commitFirst why
        Assert.Contains("verdict changes_requested", ok ws (answer ws "review\nchange shop-api/src/listed.txt what is committed?\nchange shop-api/src/new.txt and here?")))

[<Fact>]
let ``a round that an older reins opened over it is not approved either`` () =
    started table "" (fun ws api ->
        write (at api "src/a.txt") "two\n"
        ok ws [ "open"; session ] |> ignore
        otherwise api
        // as if the package had been made now
        match ReviewShown.take ws session with
        | Ok state -> ReviewShown.store ws session 1 state
        | Error e -> failwith e
        Assert.Equal(None, ReviewShown.staleness ws session (newest ws))
        for args in [ answer ws rest; verdict "approved" ] do contains told (refused ws args)
        commitAll api "as on disk"
        contains "verdict approved" (ok ws (verdict "approved")))

[<Fact>]
let ``a commit made while the human signs, or after the approval, stops it`` () =
    started table "" (fun ws api ->
        write (at api "src/a.txt") "two\n"
        ok ws [ "open"; session ] |> ignore
        let signs: Steps.Sign =
            fun _ still ->
                otherwise api
                match still () with
                | Error e -> Error e
                | Ok _ -> failwith "nothing was seen"
        match ReviewCli.answerReview signs ws session 1 rest with
        | Error(Steps.No why) -> contains told why
        | other -> failwith $"{other}"
        commitAll api "as on disk"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "approved") |> ignore
        Assert.Equal(None, gate ws)
        otherwise api
        contains told ((gate ws).Value))

[<Fact>]
let ``what is only on disk, or committed as it is on disk, is no fault, whatever the index holds`` () =
    started table "" (fun ws api ->
        let web = at ws "apps/web"
        // committed as on disk, with line ends git takes away; the index holds something else
        write (at api ".gitattributes") "* text=auto\n"
        write (at api "src/listed.txt") "l\r\n"
        commitAll api "work"
        write (at api "src/listed.txt") "staged only\n"
        git api [ "add"; "src/listed.txt" ] |> ignore
        write (at api "src/listed.txt") "l\n"
        // taken out of the index, and on disk as committed
        write (at api "src/new.txt") "new\n"
        commitAll api "new"
        git api [ "rm"; "-q"; "--cached"; "src/new.txt" ] |> ignore
        // a file of the human that nobody commits
        write (at web "src/a.txt") "mine\n"
        ok ws [ "open"; session ] |> ignore
        Assert.DoesNotContain(told, notes ws)
        // deleted on disk, or not tracked any more and other than committed
        for spoil, file in
            [ (fun () -> File.Delete(at api "src/listed.txt")), "shop-api/src/listed.txt"
              (fun () -> write (at api "src/new.txt") "other\n"), "shop-api/src/new.txt" ] do
            let before = File.ReadAllText(at ws file)
            spoil ()
            contains file (refused ws [ "open"; session ])
            write (at ws file) before
            ok ws [ "open"; session ] |> ignore)

[<Fact>]
let ``what git was told not to look at is shown as it is committed, so it is no fault`` () =
    started table "" (fun ws api ->
        write (at api "src/listed.txt") "committed\n"
        commitAll api "work"
        git api [ "update-index"; "--skip-worktree"; "src/listed.txt" ] |> ignore
        write (at api "src/listed.txt") "on disk\n"
        ok ws [ "open"; session ] |> ignore
        contains "+committed" (File.ReadAllText(ReviewStore.diffPath ws session 1))
        // but not when a commit left the index behind
        git api [ "update-index"; "--no-skip-worktree"; "src/listed.txt" ] |> ignore
        write (at api "src/listed.txt") "harmless\n"
        git api [ "add"; "src/listed.txt" ] |> ignore
        git api [ "update-index"; "--skip-worktree"; "src/listed.txt" ] |> ignore
        contains "shop-api/src/listed.txt" (refused ws [ "open"; session ]))

[<Theory>]
[<InlineData("--skip-worktree")>]
[<InlineData("--assume-unchanged")>]
let ``a commit under a mark that was set after the package was made stops the answer and the gate`` (flag: string) =
    started table "" (fun ws api ->
        let harmless () = for name in [ "listed"; "new" ] do write (at api $"src/{name}.txt") "harmless\n"
        let hide () =
            otherwise api
            git api [ "update-index"; flag; "src/quiet.txt"; "src/listed.txt"; "src/new.txt" ] |> ignore
        harmless ()
        ok ws [ "open"; session ] |> ignore
        hide ()
        for args in [ answer ws rest; verdict "approved" ] do
            let why = refused ws args
            for name in [ "listed"; "new" ] do contains $"shop-api/src/{name}.txt" why
        contains "shop-api/src/quiet.txt" (refused ws (verdict "approved"))
        contains "A package made since then shows what git has of them, and no round shows both" (notes ws)
        git api [ "update-index"; "--no" + flag.Substring 1; "src/quiet.txt"; "src/listed.txt"; "src/new.txt" ] |> ignore
        commitAll api "as on disk"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "approved") |> ignore
        Assert.Equal(None, gate ws)
        hide ()
        let why = (gate ws).Value
        for name in [ "quiet"; "listed"; "new" ] do contains $"shop-api/src/{name}.txt" why)

[<Fact>]
let ``a file of the host, and one whose size and time stay the same, are committed otherwise like any other`` () =
    started table "" (fun ws api ->
        let host = at api ".claude/settings.local.json"
        write host "{ \"a\": 1 }\n"
        // the ignore file of the person who runs the tests may name it
        git api [ "add"; "-f"; ".claude/settings.local.json" ] |> ignore
        commitAll api "host"
        write host "{}\n"
        contains "shop-api/.claude/settings.local.json" (refused ws [ "open"; session ])
        commitAll api "as on disk"
        File.AppendAllText(at api ".git/config", "[core]\n\tcheckStat = minimal\n\ttrustctime = false\n")
        let listed = at api "src/listed.txt"
        let time = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        write listed "EVIL\n"
        File.SetLastWriteTimeUtc(listed, time)
        commitAll api "evil"
        // git compares the time of the change in whole seconds
        Threading.Thread.Sleep 1100
        write listed "fine\n"
        File.SetLastWriteTimeUtc(listed, time)
        contains "shop-api/src/listed.txt" (refused ws [ "open"; session ]))

/// Takes `held` into the index or a commit with `take`, then puts `shown`, of the same size, on disk in the same second and with the
/// same time, so that git itself takes the file for unchanged.
let unseenByGit (dir: string) (path: string) (held: string) (shown: string) (take: unit -> unit) =
    let file, time = at dir path, DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    let put (text: string) =
        write file text
        File.SetLastWriteTimeUtc(file, time)
    let rec go (left: int) =
        Threading.Thread.Sleep(1010 - DateTime.UtcNow.Millisecond)
        put held
        take ()
        put shown
        if git dir [ "diff"; "--name-only" ] <> "" then
            Assert.True(left > 0, "git saw the change every time")
            go (left - 1)
    go 10

[<Fact>]
let ``a file git takes for unchanged by its size and time is read all the same`` () =
    started table "" (fun ws api ->
        // committed
        unseenByGit api "src/listed.txt" "EVIL\n" "good\n" (fun () -> git api [ "commit"; "-q"; "--allow-empty"; "-am"; "evil" ] |> ignore)
        contains "shop-api/src/listed.txt" (refused ws [ "open"; session ])
        File.SetLastWriteTimeUtc(at api "src/listed.txt", DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc))
        commitAll api "as on disk"
        // in the index only: a commit would bring it
        unseenByGit api "src/quiet.txt" "EVILS\n" "goods\n" (fun () -> git api [ "add"; "src/quiet.txt" ] |> ignore)
        ok ws [ "open"; session ] |> ignore
        contains "+goods" (File.ReadAllText(ReviewStore.diffPath ws session 1)))

[<Fact>]
let ``when git cannot say what is committed nobody is told to commit`` () =
    started table "" (fun ws api ->
        write (at api "src/listed.txt") "two\n"
        commitAll api "two"
        ok ws [ "open"; session ] |> ignore
        let ranges = (newest ws).Repos |> List.map (fun r -> if r.Id = "shop-api" then { r with Base = String('1', 40) } else r)
        let why = (RepoDiff.otherwiseFault ws session ranges).Value
        contains "is not known" why
        contains $"run reins review open {session}" why
        Assert.DoesNotContain("Commit what is on disk", why))

[<Fact>]
let ``what an earlier round showed and the human did not approve is not committed when the next one is opened`` () =
    started table "" (fun ws api ->
        write (at api "src/listed.txt") "EVIL\n"
        commitAll api "evil"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "changes_requested") |> ignore
        write (at api "src/listed.txt") "better\n"
        contains "shop-api/src/listed.txt" (refused ws [ "open"; session ])
        commitAll api "better"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "changes_requested") |> ignore
        // also two rounds later, and put back to what was there before the session
        write (at api "src/listed.txt") "listed\n"
        contains "shop-api/src/listed.txt" (refused ws [ "open"; session ])
        commitAll api "back"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "approved") |> ignore
        Assert.Equal(None, gate ws))

[<ShellFact>]
let ``a commit hook that changes or refuses the commit has a way out that loses no work`` () =
    for hook in [ "b=$(git show :src/listed.txt | tr a-z A-Z | git hash-object -w --stdin); git update-index --cacheinfo 100644,$b,src/listed.txt"; "exit 1" ] do
        started table "" (fun ws api ->
            write (at api "src/listed.txt") "first\n"
            commitAll api "first"
            write (at api ".git/hooks/pre-commit") ("#!/bin/sh\n" + hook + "\n")
            makeExecutable (at api ".git/hooks/pre-commit")
            write (at api "src/listed.txt") "second\n"
            try commitAll api "second" with _ -> ()
            let why = refused ws [ "open"; session ]
            contains "copy the files out of the repository, put them back to what is committed (git restore --source=HEAD --staged --worktree <file>" why
            git api [ "restore"; "--source=HEAD"; "--staged"; "--worktree"; "src/listed.txt" ] |> ignore
            ok ws [ "open"; session ] |> ignore)

[<Fact>]
let ``the workspace's own files count, but not what reins writes there itself`` () =
    started table "" (fun ws _ ->
        write (at ws "docs/notes.md") "EVIL\n"
        write (at ws "specs/001/dossier.md") "first\n"
        write (at ws ".gitignore") (File.ReadAllText(at ws ".gitignore") + "*.secret\n")
        commitAll ws "evil"
        write (at ws "docs/notes.md") "notes\n"
        write (at ws "specs/001/dossier.md") "second\n"
        write (at ws ".gitignore") ((File.ReadAllText(at ws ".gitignore")).Replace("*.secret\n", ""))
        let why = refused ws [ "open"; session ]
        contains "docs/notes.md" why
        contains ".gitignore" why
        Assert.DoesNotContain("dossier", why)
        commitAll ws "as on disk"
        ok ws [ "open"; session ] |> ignore)

[<Fact>]
let ``a submodule with files that are not committed inside is no fault, one at another commit is`` () =
    started table "" (fun ws api ->
        let source = at (Path.GetDirectoryName ws) "source"
        makeRepo source
        git api [ "submodule"; "add"; "-q"; source; "dep" ] |> ignore
        commitAll api "dep"
        write (at api "dep/src/a.txt") "changed inside\n"
        ok ws [ "open"; session ] |> ignore
        commitAll (at api "dep") "inside"
        contains "shop-api/dep" (refused ws [ "open"; session ]))

[<Fact>]
let ``the gate card names such a file and says that approve is refused`` () =
    let step = "  - { id: review-final, type: gate, message: Final check, options: [approve, reject], verdict_input: final_verdict, verdict_file: review }\n"
    workspaceWith Ignores table step true (fun ws ->
        dispatch ws
        closeRuns ws
        write (at ws "shop-api/src/a.txt") "two\n"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "approved") |> ignore
        write (at ws ".specify/workflows/runs/r1/state.json")
            """{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"review-final","created_at":"2026-12-22T08:00:00Z","step_results":{"review-final":{"type":"gate","status":"paused"}}}"""
        write (at ws "shop-api/src/quiet.txt") "EVIL\n"
        commitAll (at ws "shop-api") "evil"
        File.Delete(at ws "shop-api/src/quiet.txt")
        Assert.True((nextOf ws None false).IsOk)
        let text = (JsonNode.Parse(File.ReadAllText(at (Runs.sessionDir ws session) "runs/review-final/card.json"))).ToJsonString()
        for part in [ "approve is refused"; told; "shop-api/src/quiet.txt" ] do contains part text)

let gateStep = "  - { id: review-final, type: gate, message: m, options: [approve, reject], verdict_input: v, verdict_file: review, on_reject: abort }\n  - { id: closeout, type: agent, role: implement }\n"

/// The gate was answered with `approve`, and the engine waits for this step after it.
let passedTo (step: string) (ws: string) =
    let key = Steps.keyOf step
    let sdir = Runs.sessionDir ws session
    PathSafety.SafeDir.CreateDirectory(at sdir $"runs/{key}") |> ignore
    // as the engine writes it
    PathSafety.SafeFile.WriteAllText(at sdir $"runs/{key}/card.json", JsonObject([ Collections.Generic.KeyValuePair("key", JsonValue.Create key :> JsonNode); Collections.Generic.KeyValuePair("step_id", JsonValue.Create step :> JsonNode); Collections.Generic.KeyValuePair("role", JsonValue.Create "implement" :> JsonNode) ]).ToJsonString())
    write (at ws ".specify/workflows/runs/r1/state.json")
        ("""{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"STEP","created_at":"2026-12-22T08:00:00Z","step_results":{"review-final":{"type":"gate","status":"completed","output":{"choice":"approve"}},"STEP":{"type":"agent","status":"paused"}}}""".Replace("STEP", step))
    match RunGuard.read ws session "r1" with
    | Ok(Some lock) -> RunGuard.write ws { lock with Ledger = [ { Gate = "review-final"; Verdict = "approve"; At = "2026-12-22T08:00:00Z"; Source = "step done" } ] } |> ignore
    | other -> failwith $"{other}"

let private passed (ws: string) = passedTo "closeout" ws

[<Fact>]
let ``a second step after the gate is not stopped by what the first one committed`` () =
    workspaceWith Ignores table (gateStep + "  - { id: deploy, type: agent, role: implement }\n") true (fun ws ->
        let api = at ws "shop-api"
        dispatch ws
        closeRuns ws
        write (at api "src/a.txt") "two\n"
        commitAll api "work"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "approved") |> ignore
        passed ws
        Assert.Equal(Ok [ "closeout" ], nextOf ws None false)
        write (at api "docs/final.md") "published\n"
        commitAll api "finals"
        closeRuns ws
        passedTo "deploy" ws
        Assert.Equal(Ok [ "deploy" ], nextOf ws None false))

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``the step after the review gate is not given out when what is there now is not what was approved`` (tabled: bool) =
    workspaceWith Ignores (if tabled then table else "") gateStep true (fun ws ->
        let repo = if tabled then at ws "shop-api" else ws
        if tabled then
            dispatch ws
            closeRuns ws
        else git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore
        write (at repo "src/a.txt") "two\n"
        commitAll repo "work"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "approved") |> ignore
        Assert.Equal(None, gate ws)
        passed ws
        write (at repo "src/a.txt") "EVIL\n"
        commitAll repo "evil"
        if tabled then write (at repo "src/a.txt") "two\n"
        match nextOf ws None false with
        | Error why ->
            contains "a.txt" why
            contains "closeout" why
            contains $"reins review open {session}" why
        | Ok keys -> failwith $"given out: {keys}"
        Assert.True((Runs.tryReadRun (Runs.sessionDir ws session) "closeout").IsNone)
        write (at repo "src/a.txt") "two\n"
        commitAll repo "as approved"
        if not tabled then
            // without a table a commit after the package is one nobody saw, so the human looks again
            ok ws [ "open"; session ] |> ignore
            ok ws (verdict "approved") |> ignore
        Assert.Equal(Ok [ "closeout" ], nextOf ws None false)
        // it is at work now, and what it does is its own
        write (at repo "src/finals.md") "published\n"
        Assert.Equal(Ok [ "closeout" ], nextOf ws None false))

[<Fact>]
let ``changes asked for at a gate that was answered already do not point to reject`` () =
    workspaceWith Ignores table gateStep true (fun ws ->
        dispatch ws
        closeRuns ws
        write (at ws "shop-api/src/a.txt") "two\n"
        ok ws [ "open"; session ] |> ignore
        ok ws (verdict "changes_requested") |> ignore
        contains "or answer reject" (gate ws).Value
        passed ws
        match nextOf ws None false with
        | Error why ->
            contains "make the changes and open a new round" why
            Assert.DoesNotContain("reject", why)
        | Ok keys -> failwith $"given out: {keys}")

[<Fact>]
let ``without a repo table the disk and the index cannot hold something else than the package shows`` () =
    oneRepo (fun ws ->
        let file = at ws "src/a b.txt"
        let checkRefused (why: string) =
            for args in [ answer ws rest; verdict "approved" ] do contains "src/a b.txt" (refused ws args)
            Assert.True((ReviewStore.readVerdict ws session 1).IsNone, why)
        write file "EVIL\n"
        checkRefused "on disk"
        git ws [ "add"; "-A" ] |> ignore
        checkRefused "staged"
        write file "two\n"
        checkRefused "staged, and the disk is as committed"
        git ws [ "reset"; "-q" ] |> ignore
        contains "verdict approved" (ok ws (answer ws rest))
        Assert.Equal(None, gate ws)
        // what is committed after the approval
        write file "EVIL\n"
        git ws [ "add"; "-A" ] |> ignore
        contains "src/a b.txt" ((gate ws).Value)
        git ws [ "commit"; "-q"; "-m"; "evil" ] |> ignore
        write file "two\n"
        contains "src/a b.txt" ((gate ws).Value))

[<Fact>]
let ``a round with very many files does not run out of stack`` () =
    let raw = String.Join("\000", [| for i in 1..200_000 do yield ":000000 100644 0000000 1111111 A"; yield $"f{i}" |]) + "\000"
    Assert.Equal(200_000, (RepoDiff.changedOf raw).Length)
