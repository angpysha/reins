module Agentic.Tool.Tests.ReviewPackageTests

open System
open System.Diagnostics
open System.IO
open Xunit
open Agentic.Tool

let summarySecret = "implementer summary marker text"
let briefSecret = "implementer brief marker text"

let private git (dir: string) (args: string list) =
    let psi = ProcessStartInfo("git")
    psi.WorkingDirectory <- dir
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    for a in args do psi.ArgumentList.Add a
    use p = Process.Start psi
    p.StandardOutput.ReadToEnd() |> ignore
    p.WaitForExit()
    if p.ExitCode <> 0 then failwithf "git %s failed" (String.Join(' ', args))

let private newRun (key: string) (role: string) (task: string option) : Runs.NewRun =
    { Key = key
      Session = "s1"
      EngineRunId = None
      StepId = key
      TaskId = task
      Role = role
      Agent = "a"
      AgentLayer = "core"
      Isolation = "native-subagent"
      Host = "claude"
      RetryCap = 2
      StaleAfterMin = 30
      Tier = Escalation.Strong
      Model = None }

/// A temporary git project: main with src/a.fs (5 lines), branch `feat` that changes line 3, adds line 6 and adds
/// src/b.fs; session `s1` with an implement run (summary and brief on disk) and a test run.
/// `withHandoffOutputs`: the implement handoff carries an evidence block and a map slice.
let withProject (withHandoffOutputs: bool) (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "review-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
    try
        git root [ "init"; "-q"; "-b"; "main" ]
        git root [ "config"; "user.email"; "t@example.com" ]
        git root [ "config"; "user.name"; "t" ]
        File.WriteAllText(Path.Combine(root, "src", "a.fs"), "l1\nl2\nl3\nl4\nl5\n")
        git root [ "add"; "-A" ]
        git root [ "commit"; "-q"; "-m"; "base" ]
        git root [ "checkout"; "-q"; "-b"; "feat" ]
        File.WriteAllText(Path.Combine(root, "src", "a.fs"), "l1\nl2\nCHANGED\nl4\nl5\nl6\n")
        File.WriteAllText(Path.Combine(root, "src", "b.fs"), "b1\nb2\n")
        git root [ "add"; "-A" ]
        git root [ "commit"; "-q"; "-m"; "change" ]
        let session = Runs.sessionDir root "s1"
        Directory.CreateDirectory session |> ignore
        let now = DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc)
        let ok r = match r with Ok v -> v | Error e -> failwith e
        Runs.openRun session now (newRun "impl" "implement" (Some "T009")) |> ok |> ignore
        Runs.openRun session (now.AddMinutes 1.0) (newRun "tst" "test" None) |> ok |> ignore
        let outputs =
            if withHandoffOutputs then
                ", \"outputs\": {\"evidence\": \"EVIDENCE-BLOCK-TEXT\", \"map_slice\": \"MAP-SLICE-TEXT\"}"
            else
                ""
        File.WriteAllText(
            Runs.handoffPath session "impl",
            "{\"result\":\"done\",\"summary\":\"" + summarySecret + "\",\"artifacts\":[\"src/a.fs\"]" + outputs + "}"
        )
        File.WriteAllText(Path.Combine(Runs.runDir session "impl", "brief.md"), "brief: " + briefSecret)
        File.WriteAllText(Runs.handoffPath session "tst", "{\"result\":\"done\",\"summary\":\"all green\",\"artifacts\":[\"reports/tests.trx\"]}")
        let feature = Path.Combine(root, "specs", "x")
        Directory.CreateDirectory feature |> ignore
        File.WriteAllText(Path.Combine(feature, "tasks.md"), "# Tasks\n\n- [ ] T009 Package builder: the five parts\n- [ ] T010 Other\n")
        f root
    finally
        Agentic.Tool.Tests.TestHelpers.deleteTree root

let opts: ReviewPackage.Options =
    { Base = None; Head = None; Task = None; Feature = Some "specs/x"; TestFiles = []; MinorCap = None }

let build root (o: ReviewPackage.Options) =
    match ReviewPackage.build root "s1" (DateTime(2026, 12, 16, 11, 0, 0, DateTimeKind.Utc)) o with
    | Ok b -> b
    | Error e -> failwith e

let private allText (dir: string) =
    Directory.GetFiles(dir, "*", SearchOption.AllDirectories) |> Array.map File.ReadAllText |> String.concat "\n"

[<Fact>]
let ``package has the five parts and states the absent ones`` () =
    withProject false (fun root ->
        let b = build root opts
        let pkg = File.ReadAllText b.PackageFile
        Assert.Contains("## 1. Diff", pkg)
        Assert.Contains("## 2. Task", pkg)
        Assert.Contains("T009 Package builder", pkg)
        Assert.Contains("no evidence block", pkg)
        Assert.Contains("no map", pkg)
        Assert.Contains("## 5. Test results", pkg)
        Assert.Contains("test run tst: result done", pkg)
        let diff = File.ReadAllText b.DiffFile
        Assert.Contains("+CHANGED", diff)
        Assert.Contains("b.fs", diff)
        Assert.Equal(1, b.Round.Round))

[<Fact>]
let ``present evidence block and map slice are included`` () =
    withProject true (fun root ->
        let pkg = File.ReadAllText (build root opts).PackageFile
        Assert.Contains("EVIDENCE-BLOCK-TEXT", pkg)
        Assert.Contains("MAP-SLICE-TEXT", pkg)
        Assert.DoesNotContain("no evidence block", pkg)
        Assert.DoesNotContain("no map", pkg))

[<Fact>]
let ``package never holds the implementer summary or brief`` () =
    withProject true (fun root ->
        let b = build root opts
        let text = allText (Path.GetDirectoryName b.PackageFile)
        Assert.DoesNotContain(summarySecret, text)
        Assert.DoesNotContain(briefSecret, text)
        Assert.DoesNotContain("brief.md", text))

[<Fact>]
let ``no test results is stated and a test file is included`` () =
    withProject false (fun root ->
        File.Delete(Runs.handoffPath (Runs.sessionDir root "s1") "tst")
        let p1 = File.ReadAllText (build root opts).PackageFile
        Assert.Contains("no test results recorded", p1)
        File.WriteAllText(Path.Combine(root, "out.log"), "12 passed")
        let p2 = File.ReadAllText (build root { opts with TestFiles = [ "out.log" ] }).PackageFile
        Assert.Contains("12 passed", p2))

[<Fact>]
let ``a second open stores round 2 beside round 1 with the same review id`` () =
    withProject false (fun root ->
        let b1 = build root opts
        let b2 = build root opts
        Assert.Equal(2, b2.Round.Round)
        Assert.Equal(b1.Round.ReviewId, b2.Round.ReviewId)
        Assert.True(File.Exists b1.PackageFile)
        Assert.NotEqual<string>(b1.PackageFile, b2.PackageFile))

[<Fact>]
let ``unknown session and unresolvable base are errors`` () =
    withProject false (fun root ->
        Assert.True(Result.isError (ReviewPackage.build root "nope" DateTime.UtcNow opts))
        Assert.True(Result.isError (ReviewPackage.build root "s1" DateTime.UtcNow { opts with Base = Some "no-such-rev" })))

// --- Spec 014 E2 (FR-054, Validation 6 and 9): the evidence of the reviewed task, labelled when it rests on fallback ---

[<Fact>]
let ``E2 the package holds the evidence of the reviewed task, not of the newest implement run`` () =
    withProject true (fun root ->
        let session = Runs.sessionDir root "s1"
        let now = DateTime(2026, 12, 16, 10, 5, 0, DateTimeKind.Utc)
        Runs.openRun session now (newRun "impl2" "implement" (Some "T010")) |> function Ok _ -> () | Error e -> failwith e
        File.WriteAllText(Runs.handoffPath session "impl2", "{\"result\":\"done\",\"summary\":\"other\",\"outputs\":{\"evidence\":\"OTHER-TASK-EVIDENCE\"}}")
        let pkg = File.ReadAllText (build root { opts with Task = Some "T009" }).PackageFile
        Assert.Contains("EVIDENCE-BLOCK-TEXT", pkg)
        Assert.DoesNotContain("OTHER-TASK-EVIDENCE", pkg)
        Assert.DoesNotContain(summarySecret, pkg)
        // the three parts the contract names: task, diff, evidence
        Assert.Contains("T009 Package builder", pkg)
        Assert.Contains("## 1. Diff", pkg)
        Assert.Contains("## 3. Evidence block", pkg))

[<Fact>]
let ``E2 evidence checked against fallback search is labelled in the package`` () =
    withProject true (fun root ->
        let session = Runs.sessionDir root "s1"
        let run = match Runs.readRun session "impl" with Ok r -> r | Error e -> failwith e
        let extra = run.Extra.DeepClone().AsObject()
        extra["evidence_basis"] <- System.Text.Json.Nodes.JsonValue.Create "fallback"
        extra["evidence_note"] <- System.Text.Json.Nodes.JsonValue.Create "evidence relies on fallback results: no usable code map"
        Runs.writeRun session { run with Extra = extra }
        let pkg = File.ReadAllText (build root opts).PackageFile
        Assert.Contains("Evidence basis: fallback. evidence relies on fallback results", pkg))
