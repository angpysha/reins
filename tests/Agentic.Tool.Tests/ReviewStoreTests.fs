module Agentic.Tool.Tests.ReviewStoreTests

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.ReviewPackageTests

let private now = DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)

let private input loc sev : ReviewStore.FindingInput =
    { Location = loc; Severity = sev; Claim = "claim"; Evidence = "evidence"; Suggest = "change" }

let private add root round i = ReviewStore.addFinding root "s1" round now i

let private reasonsOf r =
    match r with
    | Error rs -> rs
    | Ok _ -> failwith "expected a refusal"

let private countFindings root round =
    match ReviewStore.readRound root "s1" round with
    | Ok r -> r.Findings.Length
    | Error e -> failwith e

[<Fact>]
let ``diffLocations lists added and context lines per file`` () =
    let diff = "diff --git a/x.fs b/x.fs\n--- a/x.fs\n+++ b/x.fs\n@@ -1,3 +1,4 @@\n a\n+b\n c\n d\ndiff --git a/g.fs b/g.fs\n--- a/g.fs\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-x\n-y\n"
    let m = ReviewStore.diffLocations diff
    Assert.Equal<Set<int>>(set [ 1; 2; 3; 4 ], m["x.fs"])
    Assert.Equal<Set<int>>(set [ 1; 2 ], m["g.fs"])

[<Fact>]
let ``a round trip keeps every field and a second round is stored beside the first`` () =
    withProject false (fun root ->
        let b = build root opts
        add root 1 (input "src/a.fs:3" "major") |> ignore
        // reserved places survive a read and a write
        let path = ReviewStore.roundPath root "s1" 1
        let node = JsonNode.Parse(File.ReadAllText path).AsObject()
        node["triage"] <- JsonNode.Parse("""{"F001":"accepted"}""")
        node["verdict"] <- JsonNode.Parse("""{"result":"pending"}""")
        File.WriteAllText(path, node.ToJsonString())
        let r = (ReviewStore.readRound root "s1" 1) |> function Ok r -> r | Error e -> failwith e
        ReviewStore.writeRound root "s1" r
        let back = (ReviewStore.readRound root "s1" 1) |> function Ok r -> r | Error e -> failwith e
        Assert.Equal(b.Round.ReviewId, back.ReviewId)
        Assert.Equal(b.Round.Base, back.Base)
        Assert.Equal(b.Round.Head, back.Head)
        Assert.Equal(Some "T009", back.Task)
        Assert.Equal(10, back.MinorCap)
        Assert.Equal(b.Round.Package, back.Package)
        Assert.Equal("src/a.fs", back.Findings.Head.File)
        Assert.Equal(3, back.Findings.Head.Line)
        Assert.Equal("major", back.Findings.Head.Severity)
        Assert.Equal("claim", back.Findings.Head.Claim)
        Assert.Equal("evidence", back.Findings.Head.Evidence)
        Assert.Equal("change", back.Findings.Head.Suggest)
        Assert.True(back.Triage.IsSome)
        Assert.True(back.Verdict.IsSome)
        build root opts |> ignore
        Assert.Equal<int list>([ 1; 2 ], ReviewStore.rounds root "s1")
        Assert.Equal(1, countFindings root 1)
        Assert.Equal(0, countFindings root 2))

[<Fact>]
let ``a valid finding is stored`` () =
    withProject false (fun root ->
        build root opts |> ignore
        match add root 1 (input "src/a.fs:6" "blocker") with
        | Ok f ->
            Assert.Equal("F001", f.Id)
            Assert.Equal(1, countFindings root 1)
        | Error e -> failwithf "refused: %A" e)

[<Fact>]
let ``a finding with no location is refused`` () =
    withProject false (fun root ->
        build root opts |> ignore
        for loc in [ ""; "src/a.fs"; "src/a.fs:abc"; ":4" ] do
            let rs = reasonsOf (add root 1 (input loc "major"))
            Assert.Contains(rs, fun r -> r.StartsWith "no_location")
        Assert.Equal(0, countFindings root 1))

[<Fact>]
let ``a finding whose file or line is not in the diff is refused and nothing is stored`` () =
    withProject false (fun root ->
        build root opts |> ignore
        let r1 = reasonsOf (add root 1 (input "src/a.fs:99" "major"))
        Assert.Contains(r1, fun r -> r.StartsWith "location_not_in_diff")
        let r2 = reasonsOf (add root 1 (input "src/nope.fs:1" "major"))
        Assert.Contains(r2, fun r -> r.StartsWith "location_not_in_diff")
        Assert.Equal(0, countFindings root 1))

[<Fact>]
let ``a finding with empty evidence is refused`` () =
    withProject false (fun root ->
        build root opts |> ignore
        for ev in [ ""; "   " ] do
            let rs = reasonsOf (add root 1 { input "src/a.fs:3" "major" with Evidence = ev })
            Assert.Contains(rs, fun r -> r.StartsWith "no_evidence")
        Assert.Equal(0, countFindings root 1))

[<Fact>]
let ``an unknown severity is refused`` () =
    withProject false (fun root ->
        build root opts |> ignore
        let rs = reasonsOf (add root 1 (input "src/a.fs:3" "critical"))
        Assert.Contains(rs, fun r -> r.StartsWith "unknown_severity")
        Assert.Equal(0, countFindings root 1))

[<Fact>]
let ``the 11th minor finding is refused and other severities still pass`` () =
    withProject false (fun root ->
        build root opts |> ignore
        for i in 1..10 do
            match add root 1 (input "src/a.fs:3" "minor") with
            | Ok _ -> ()
            | Error e -> failwithf "minor %d refused: %A" i e
        let rs = reasonsOf (add root 1 (input "src/a.fs:3" "minor"))
        Assert.Contains(rs, fun r -> r.StartsWith "minor_cap_reached")
        Assert.Equal(10, countFindings root 1)
        Assert.True(Result.isOk (add root 1 (input "src/a.fs:3" "major"))))

[<Fact>]
let ``the minor cap is data set at open`` () =
    withProject false (fun root ->
        build root { opts with MinorCap = Some 2 } |> ignore
        Assert.True(Result.isOk (add root 1 (input "src/a.fs:3" "minor")))
        Assert.True(Result.isOk (add root 1 (input "src/a.fs:3" "minor")))
        Assert.True(Result.isError (add root 1 (input "src/a.fs:3" "minor"))))

[<Fact>]
let ``SC-001: every stored finding of the fixture flows carries a location and evidence`` () =
    withProject false (fun root ->
        build root opts |> ignore
        add root 1 (input "src/a.fs:3" "major") |> ignore
        add root 1 (input "src/b.fs:1" "question") |> ignore
        add root 1 (input "src/a.fs:99" "major") |> ignore
        add root 1 { input "src/a.fs:3" "minor" with Evidence = "" } |> ignore
        build root opts |> ignore
        add root 2 (input "src/a.fs:6" "blocker") |> ignore
        let all =
            ReviewStore.rounds root "s1"
            |> List.collect (fun n -> (ReviewStore.readRound root "s1" n |> function Ok r -> r.Findings | Error e -> failwith e))
        Assert.Equal(3, all.Length)
        let diffs = [ 1; 2 ] |> List.map (fun n -> ReviewStore.diffLocations (File.ReadAllText(ReviewStore.diffPath root "s1" n)))
        for f in all do
            Assert.False(String.IsNullOrWhiteSpace f.File)
            Assert.True(f.Line > 0)
            Assert.False(String.IsNullOrWhiteSpace f.Evidence)
            Assert.True(diffs |> List.exists (fun m -> m.ContainsKey f.File)))
