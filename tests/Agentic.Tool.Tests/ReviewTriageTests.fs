module Agentic.Tool.Tests.ReviewTriageTests

// Spec 017 increment C: triage, fix tasks, rejected points in memory, `previously rejected` (T014-T017).

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.ReviewPackageTests

let private now = DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)

let private runWith (tracker: (ReviewTriage.CreateTask option * string) option) root (args: string list) =
    let o = new StringWriter()
    let e = new StringWriter()
    let code = ReviewCli.runWithTracker tracker o e now root args
    code, o.ToString(), e.ToString()

let private run root args = runWith (Some(None, "tracker none")) root args

let private addF root (claim: string) (line: int) =
    run root [ "findings"; "add"; "s1"; "--at"; $"src/a.fs:{line}"; "--severity"; "major"; "--claim"; claim; "--evidence"; "e"; "--suggest"; "s" ]

let private open' root =
    let c, _, e = run root [ "open"; "s1"; "--feature"; "specs/x" ]
    // show the reason when it fails (a flaky failure on Windows CI once gave only "expected 0, actual 1")
    Assert.True((c = 0), $"review open exited {c}: {e}")

[<Fact>]
let ``reject without a reason exits 1 and stores nothing`` () =
    withProject false (fun root ->
        open' root
        addF root "null is not handled" 3 |> ignore
        let c, _, e = run root [ "triage"; "s1"; "F001"; "reject" ]
        Assert.Equal(1, c)
        Assert.Contains("reason", e)
        let c2, _, _ = run root [ "triage"; "s1"; "F001"; "reject"; "--reason"; "   " ]
        Assert.Equal(1, c2)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.True((ReviewStore.triageOf r).IsEmpty)
        Assert.False(Directory.Exists(Memory.entriesDir root)))

[<Fact>]
let ``reject with a reason leaves an accepted entry that recall returns for the same feature`` () =
    withProject false (fun root ->
        open' root
        addF root "null is not handled" 3 |> ignore
        let c, out, _ = run root [ "triage"; "s1"; "F001"; "reject"; "--reason"; "The caller checks null before this line." ]
        Assert.Equal(0, c)
        Assert.Contains("memory entry", out)
        let entries, _ = Memory.loadAll root
        let e = Assert.Single entries
        Assert.Equal("decision", Memory.field "type" e)
        Assert.Equal("accepted", Memory.field "state" e)
        Assert.Equal("human", Memory.field "origin" e)
        Assert.Equal("feature", Memory.field "scope" e)
        Assert.Equal("x", Memory.field "scope_ref" e)
        Assert.StartsWith("The caller checks null before this line. (rejected at src/a.fs:3: null is not handled", e.Body)
        Memory.reindexAll root |> ignore
        let hits = Memory.recallResolved root (Some "x") None "caller checks null" None None false 5
        Assert.Contains(hits, fun h -> Memory.id h.Doc.Entry = Memory.id e)
        let other = Memory.recallResolved root (Some "other-feature") None "caller checks null" None None false 5
        Assert.Empty other
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.Equal(Some(Memory.id e), ((ReviewStore.triageOf r)["F001"]).MemoryEntry))

[<Fact>]
let ``a long claim is shortened with an ellipsis, the reason never`` () =
    let reason = "Out of scope for this feature."
    let body = ReviewTriage.entryBody reason "src/a.fs:3" (String('x', 600))
    Assert.True(body.Length <= Memory.maxBody)
    Assert.StartsWith(reason + " (rejected at src/a.fs:3: x", body)
    Assert.Contains("...)", body)

[<Fact>]
let ``a reason that breaks the body limit or holds a secret is refused and nothing is stored`` () =
    withProject false (fun root ->
        open' root
        addF root "c" 3 |> ignore
        let c, _, e = run root [ "triage"; "s1"; "F001"; "reject"; "--reason"; String('r', 450) ]
        Assert.Equal(1, c)
        Assert.Contains("400", e)
        let c2, _, e2 = run root [ "triage"; "s1"; "F001"; "reject"; "--reason"; "token " + "ghp_" + "x9Kq2LmZ7vB4nR8tY1wC5eH3jU6aD0fGsPoI" + " was fine" ]
        Assert.Equal(1, c2)
        Assert.Contains("secret", e2)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.True((ReviewStore.triageOf r).IsEmpty)
        Assert.False(Directory.Exists(Memory.entriesDir root)))

[<Fact>]
let ``accept with a fake tracker creates a task that carries the finding id`` () =
    withProject false (fun root ->
        open' root
        addF root "null is not handled" 3 |> ignore
        let calls = ResizeArray<string * string>()
        let fake: ReviewTriage.CreateTask = fun title notes -> calls.Add(title, notes); Ok "br-42"
        let c, out, _ = runWith (Some(Some fake, "tracker br")) root [ "triage"; "s1"; "F001"; "accept" ]
        Assert.Equal(0, c)
        let title, notes = Assert.Single calls
        Assert.Contains("F001", title)
        Assert.Contains("F001", notes)
        Assert.Contains("br-42", out)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        let t = (ReviewStore.triageOf r)["F001"]
        Assert.Equal(Some "br-42", t.Task)
        Assert.False t.OpenFix
        let _, list, _ = run root [ "findings"; "list"; "s1" ]
        Assert.Contains("fix task br-42", list)
        // a decision is not taken twice (no second task)
        let c2, _, _ = runWith (Some(Some fake, "tracker br")) root [ "triage"; "s1"; "F001"; "accept" ]
        Assert.Equal(1, c2)
        Assert.Equal(1, calls.Count))

[<Fact>]
let ``accept with tracker none lists an open fix item and does not fail`` () =
    withProject false (fun root ->
        open' root
        addF root "null is not handled" 3 |> ignore
        let c, out, _ = run root [ "triage"; "s1"; "F001"; "accept" ]
        Assert.Equal(0, c)
        Assert.Contains("open fix item", out)
        let _, list, _ = run root [ "findings"; "list"; "s1" ]
        Assert.Contains("accepted, open fix item", list)
        Assert.Contains("open fix items", list)
        Assert.Contains("F001", list))

[<Fact>]
let ``accept when the tracker call fails still lists an open fix item`` () =
    withProject false (fun root ->
        open' root
        addF root "c" 3 |> ignore
        let bad: ReviewTriage.CreateTask = fun _ _ -> Error "create exited 1"
        let c, out, _ = runWith (Some(Some bad, "tracker br")) root [ "triage"; "s1"; "F001"; "accept" ]
        Assert.Equal(0, c)
        Assert.Contains("open fix item", out)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.True(((ReviewStore.triageOf r)["F001"]).OpenFix))

[<Fact>]
let ``detectTracker finds nothing without a manifest and nothing for tracker none`` () =
    withProject false (fun root ->
        let c, note = ReviewTriage.detectTracker root
        Assert.True c.IsNone
        Assert.Contains("no tracker", note)
        File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), """{"tracker":{"type":"none"}}""")
        let c2, note2 = ReviewTriage.detectTracker root
        Assert.True c2.IsNone
        Assert.Contains("none", note2))

[<Fact>]
let ``a thread keeps several messages with author and time and the finding stays open`` () =
    withProject false (fun root ->
        open' root
        addF root "c" 3 |> ignore
        let c1, _, _ = run root [ "triage"; "s1"; "F001"; "discuss"; "--message"; "Why is this a problem?" ]
        let c2, o2, _ = run root [ "triage"; "s1"; "F001"; "discuss"; "--message"; "The null comes from the parser."; "--author"; "reviewer-chat" ]
        Assert.Equal(0, c1)
        Assert.Equal(0, c2)
        Assert.Contains("2 message(s)", o2)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        let th = ReviewStore.threadOf r "F001"
        Assert.Equal(2, th.Length)
        Assert.Equal("human", th[0].Author)
        Assert.Equal("reviewer-chat", th[1].Author)
        Assert.Equal("2026-12-16T12:00:00Z", th[0].At)
        Assert.True((ReviewStore.triageOf r).IsEmpty)
        let _, show, _ = run root [ "findings"; "show"; "s1"; "F001" ]
        Assert.Contains("reviewer-chat: The null comes from the parser.", show)
        let c3, _, _ = run root [ "triage"; "s1"; "F001"; "discuss" ]
        Assert.Equal(1, c3))

[<Fact>]
let ``triage of an unknown finding or with bad arguments`` () =
    withProject false (fun root ->
        open' root
        let c, _, e = run root [ "triage"; "s1"; "F009"; "accept" ]
        Assert.Equal(1, c)
        Assert.Contains("F009", e)
        let c2, _, _ = run root [ "triage"; "s1"; "F001"; "maybe" ]
        Assert.Equal(2, c2))

[<Fact>]
let ``the same point raised again in the same feature is flagged with the reason and the package lists it`` () =
    withProject false (fun root ->
        open' root
        addF root "Null is not handled!" 3 |> ignore
        run root [ "triage"; "s1"; "F001"; "reject"; "--reason"; "The caller checks null." ] |> ignore
        // round 2 of the same feature: the package lists the rejected point
        let b = build root opts
        let pkg = File.ReadAllText b.PackageFile
        Assert.Contains("Points already rejected in this feature", pkg)
        Assert.Contains("src/a.fs:3 claim: Null is not handled! (rejected: The caller checks null.)", pkg)
        Assert.Equal(2, b.Round.Round)
        // same file, same normalized claim, another line: stored, flagged
        let c, _, _ = addF root "null is NOT handled" 5
        Assert.Equal(0, c)
        let _, list, _ = run root [ "findings"; "list"; "s1" ]
        Assert.Contains("previously rejected: The caller checks null.", list)
        let _, show, _ = run root [ "findings"; "show"; "s1"; "F001" ]
        Assert.Contains("previously rejected: The caller checks null.", show)
        // another claim, or another file: not flagged
        addF root "something else entirely" 4 |> ignore
        run root [ "findings"; "add"; "s1"; "--at"; "src/b.fs:1"; "--severity"; "major"; "--claim"; "null is not handled"; "--evidence"; "e"; "--suggest"; "s" ] |> ignore
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.Equal<bool list>([ true; false; false ], r.Findings |> List.map (fun f -> f.PrevRejected.IsSome))
        // the flag survives a read and write of the state
        let _, json, _ = run root [ "findings"; "list"; "s1"; "--json" ]
        Assert.Contains("previously_rejected", json))

[<Fact>]
let ``a point rejected in another feature does not flag`` () =
    withProject false (fun root ->
        open' root
        addF root "null is not handled" 3 |> ignore
        run root [ "triage"; "s1"; "F001"; "reject"; "--reason"; "Fine as is." ] |> ignore
        let b = build root { opts with Feature = Some "specs/y" }
        Assert.DoesNotContain("src/a.fs:3 claim", File.ReadAllText b.PackageFile)
        let c, _, _ = addF root "null is not handled" 3
        Assert.Equal(0, c)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        Assert.True(r.Findings.Head.PrevRejected.IsNone))
