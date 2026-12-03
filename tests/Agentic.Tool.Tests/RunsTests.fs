module Agentic.Tool.Tests.RunsTests

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.RunState
open Agentic.Tool.Escalation
open Agentic.Tool.Runs

let private t0 = DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc)

let private withSession (body: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-runs-" + Guid.NewGuid().ToString("N"))
    let session = Path.Combine(root, "_code_agent", "s1")
    Directory.CreateDirectory(session) |> ignore
    try
        body session
    finally
        Directory.Delete(root, true)

let private spec (key: string) (task: string option) (tier: Tier) : NewRun =
    { Key = key
      Session = "s1"
      EngineRunId = Some "531ac260"
      StepId = key.Replace("__", ":")
      TaskId = task
      Role = "implement"
      Agent = "developer"
      AgentLayer = "core"
      Isolation = "native-subagent"
      Host = "claude"
      RetryCap = 2
      StaleAfterMin = 30
      Tier = tier
      Model = None }

let private ok (r: Result<'a, string>) : 'a =
    match r with
    | Ok v -> v
    | Error e -> failwith e

let private eventTypes (session: string) : string list =
    let events, bad = Journal.readAll (eventsPath session)
    Assert.Empty(bad)
    events |> List.map (fun e -> e.Type)

[<Fact>]
let ``open, dispatch, reject, dispatch again reuses the record at attempt 2`` () =
    withSession (fun session ->
        let opened = ok (openRun session t0 (spec "impl" (Some "bd-1") Strong))
        Assert.Equal(Opened, opened.State)
        Assert.Equal(1, opened.Attempt)
        let d1 = ok (dispatchRun session (t0.AddMinutes 1.0) "impl")
        Assert.Equal(Dispatched, d1.State)
        Assert.Equal(Some "2026-11-23T10:01:00Z", d1.DispatchedAt)
        let rejected = ok (refuseRun session (t0.AddMinutes 2.0) 2 1 "impl" [ "artifact missing" ])
        Assert.Equal(Rejected, rejected.State)
        Assert.Equal(1, rejected.Attempt)
        let d2 = ok (dispatchRun session (t0.AddMinutes 3.0) "impl")
        Assert.Equal(Dispatched, d2.State)
        Assert.Equal(2, d2.Attempt)
        // The same record, read back from disk.
        let back = ok (readRun session "impl")
        Assert.Equal(2, back.Attempt)
        Assert.Equal(Some "bd-1", back.TaskId)
        Assert.Single(Directory.GetDirectories(Path.Combine(session, "runs"))) |> ignore
        Assert.Equal<string list>(
            [ "run_opened"; "run_dispatched"; "handoff_rejected"; "run_dispatched" ],
            eventTypes session
        )
        // Opening a second record under the same key is refused.
        Assert.True(Result.isError (openRun session t0 (spec "impl" None Strong))))

[<Fact>]
let ``run.json is written with LF line ends and keeps fields it does not own`` () =
    withSession (fun session ->
        ok (openRun session t0 (spec "impl" None Strong)) |> ignore
        let path = runPath session "impl"
        let node = JsonNode.Parse(File.ReadAllText(path)).AsObject()
        node["metrics"] <- JsonNode.Parse("""{"brief_est_tokens":420}""")
        File.WriteAllText(path, node.ToJsonString())
        ok (dispatchRun session (t0.AddMinutes 1.0) "impl") |> ignore
        let text = File.ReadAllText(runPath session "impl")
        Assert.DoesNotContain("\r", text)
        Assert.EndsWith("\n", text)
        Assert.Contains("brief_est_tokens", text)
        Assert.Contains("\"state\": \"dispatched\"", text))

[<Fact>]
let ``a step that starts at simple escalates after two refusals, then stops for the human`` () =
    withSession (fun session ->
        ok (openRun session t0 (spec "impl" None Simple)) |> ignore
        let refuse n =
            ok (dispatchRun session (t0.AddMinutes(float n)) "impl") |> ignore
            ok (refuseRun session (t0.AddMinutes(float n + 0.5)) 2 1 "impl" [ "bad handoff" ])
        let r1 = refuse 1
        Assert.Equal((Rejected, Simple), (r1.State, r1.Tier))
        let r2 = refuse 2
        Assert.Equal((Rejected, Strong), (r2.State, r2.Tier))
        Assert.Single(r2.Escalations) |> ignore
        Assert.Equal(2, r2.Escalations.Head.Refusals)
        let r3 = refuse 3
        // retry_cap (2) does not apply to a step that started at simple: attempt 3 is still handed out.
        Assert.Equal((Failed, true), (r3.State, r3.StoppedForHuman))
        Assert.Contains("run_escalated", eventTypes session)
        Assert.Contains("human_stop", eventTypes session)
        // A human retry starts over at the start tier.
        let retried = ok (retryRun session (t0.AddMinutes 10.0) "impl")
        Assert.Equal((Dispatched, 1, Simple, false), (retried.State, retried.Attempt, retried.Tier, retried.StoppedForHuman)))

[<Fact>]
let ``a step that starts at strong keeps retry_cap`` () =
    withSession (fun session ->
        ok (openRun session t0 (spec "review" None Strong)) |> ignore
        ok (dispatchRun session t0 "review") |> ignore
        let r1 = ok (refuseRun session t0 2 1 "review" [ "x" ])
        Assert.Equal(Rejected, r1.State)
        ok (dispatchRun session t0 "review") |> ignore
        let r2 = ok (refuseRun session t0 2 1 "review" [ "x" ])
        Assert.Equal((Failed, false), (r2.State, r2.StoppedForHuman))
        Assert.DoesNotContain("run_escalated", eventTypes session))

[<Fact>]
let ``closing resets the refusal count and a second close is a no-op`` () =
    withSession (fun session ->
        ok (openRun session t0 (spec "impl" None Simple)) |> ignore
        ok (dispatchRun session t0 "impl") |> ignore
        ok (refuseRun session t0 2 1 "impl" [ "x" ]) |> ignore
        ok (dispatchRun session t0 "impl") |> ignore
        let closed = ok (closeRun session (t0.AddMinutes 5.0) "impl" "done" [ "a.fs" ] [ "m1" ] None)
        Assert.Equal((Closed, 0), (closed.State, closed.Refusals))
        let before = eventTypes session
        let again = ok (closeRun session (t0.AddMinutes 6.0) "impl" "done" [ "a.fs" ] [ "m1" ] None)
        Assert.Equal(Closed, again.State)
        Assert.Equal<string list>(before, eventTypes session))

[<Fact>]
let ``a stale run is persisted once with one run_stale event`` () =
    withSession (fun session ->
        ok (openRun session t0 (spec "impl" None Strong)) |> ignore
        ok (dispatchRun session t0 "impl") |> ignore
        let early = ok (observeStaleRun session (t0.AddMinutes 30.0) "impl")
        Assert.Equal(Dispatched, early.State) // exactly at the limit is not past it
        let late = ok (observeStaleRun session (t0.AddMinutes 31.0) "impl")
        Assert.Equal(Stale, late.State)
        ok (observeStaleRun session (t0.AddMinutes 60.0) "impl") |> ignore
        let stales = eventTypes session |> List.filter ((=) "run_stale")
        Assert.Single(stales) |> ignore
        // Re-issue reuses the record at attempt 2.
        let again = ok (dispatchRun session (t0.AddMinutes 61.0) "impl")
        Assert.Equal((Dispatched, 2), (again.State, again.Attempt)))

[<Fact>]
let ``a handoff on disk keeps a dispatched run from going stale`` () =
    withSession (fun session ->
        ok (openRun session t0 (spec "impl" None Strong)) |> ignore
        ok (dispatchRun session t0 "impl") |> ignore
        File.WriteAllText(handoffPath session "impl", "{}")
        let r = ok (observeStaleRun session (t0.AddMinutes 90.0) "impl")
        Assert.Equal(Dispatched, r.State))

[<Fact>]
let ``the board prints the contract format with the stale run flagged`` () =
    withSession (fun session ->
        let now = t0.AddMinutes 131.0
        // closed 41m ago (task-less), dispatched 12m ago, dispatched 131m ago (past the 30m limit).
        ok (openRun session (now.AddMinutes -200.0) (spec "specify" None Strong)) |> ignore
        ok (dispatchRun session (now.AddMinutes -190.0) "specify") |> ignore
        ok (closeRun session (now.AddMinutes -41.0) "specify" "done" [] [] None) |> ignore
        ok (openRun session (now.AddMinutes -150.0) (spec "fan__impl__0" (Some "bd-30") Simple)) |> ignore
        ok (dispatchRun session (now.AddMinutes -12.0) "fan__impl__0") |> ignore
        ok (openRun session (now.AddMinutes -140.0) (spec "fan__impl__1" (Some "bd-31") Simple)) |> ignore
        ok (dispatchRun session (now.AddMinutes -131.0) "fan__impl__1") |> ignore
        let b, problems = ok (board session "s1" now)
        Assert.Empty(problems)
        let expected =
            String.Join(
                "\n",
                [ "runs[3]{key,task,role,agent,state,attempt,age}:"
                  "  specify,,implement,developer,closed,1,41m"
                  "  fan__impl__0,bd-30,implement,developer,dispatched,1,12m"
                  "  fan__impl__1,bd-31,implement,developer,stale,1,131m"
                  "engine: 531ac260 unknown pending=2"
                  "" ]
            )
        Assert.Equal(expected, renderToon b)
        Assert.Equal(1, eventTypes session |> List.filter ((=) "run_stale") |> List.length)
        // A second look shows the same board and adds no event.
        let again, _ = ok (board session "s1" now)
        Assert.Equal(expected, renderToon again)
        Assert.Equal(1, eventTypes session |> List.filter ((=) "run_stale") |> List.length)
        Assert.Contains("\"state\": \"stale\"", renderJson again))

[<Fact>]
let ``a second writer cannot take the lock while it is held and the lock is released afterwards`` () =
    withSession (fun session ->
        let clock () = t0
        let inner = ref (Ok 0)
        let outer =
            withSessionLock session clock 2000 (fun () ->
                inner.Value <- withSessionLock session clock 150 (fun () -> 1)
                7)
        Assert.Equal(Ok 7, outer)
        match inner.Value with
        | Error msg -> Assert.Contains("locked", msg)
        | Ok _ -> failwith "the second writer got the lock"
        Assert.False(File.Exists(lockPath session))
        Assert.Equal(Ok 3, withSessionLock session clock 150 (fun () -> 3)))

[<Fact>]
let ``the lock is released when the body throws`` () =
    withSession (fun session ->
        let clock () = t0
        Assert.Throws<InvalidOperationException>(fun () ->
            withSessionLock session clock 150 (fun () -> raise (InvalidOperationException "boom")) |> ignore)
        |> ignore
        Assert.False(File.Exists(lockPath session)))

[<Fact>]
let ``a lock left by a dead process does not block`` () =
    withSession (fun session ->
        // pid 0x7ffffffe is not a running process; the lock is brand new, so only the pid check can free it.
        File.WriteAllText(lockPath session, """{"pid":2147483646,"at":"2026-11-23T10:00:00Z","token":"dead"}""" + "\n")
        let r = withSessionLock session (fun () -> t0.AddSeconds 1.0) 500 (fun () -> "got it")
        Assert.Equal(Ok "got it", r)
        Assert.False(File.Exists(lockPath session)))

[<Fact>]
let ``a live holder is never stale, a dead one at once, a lock without a pid after the stale age`` () =
    let alive (_: int) = true
    let info = { Pid = Some 1; At = t0; Token = "x" }
    Assert.False(isLockStale info alive (t0 + lockStaleAfter))
    Assert.False(isLockStale info alive (t0.AddDays 3.0))
    Assert.True(isLockStale info (fun _ -> false) t0)
    Assert.False(isLockStale { info with Pid = None } alive t0)
    Assert.False(isLockStale { info with Pid = None } alive (t0 + lockStaleAfter))
    Assert.True(isLockStale { info with Pid = None } alive (t0 + lockStaleAfter + TimeSpan.FromSeconds 1.0))
    // pid 0 (what the writer stores when it has none) counts as no pid, whatever the OS says about it.
    Assert.False(isLockStale { info with Pid = Some 0 } alive t0)
    Assert.True(isLockStale { info with Pid = Some 0 } alive (t0.AddHours 1.0))

[<Fact>]
let ``a live holder blocks a second writer: exit-2 path returns an error naming the holder`` () =
    withSession (fun session ->
        File.WriteAllText(
            lockPath session,
            $"{{\"pid\":{Environment.ProcessId},\"at\":\"2026-11-23T10:00:00Z\",\"token\":\"mine\"}}\n"
        )
        match withSessionLock session (fun () -> t0.AddSeconds 5.0) 100 (fun () -> 1) with
        | Error msg ->
            Assert.Contains(string Environment.ProcessId, msg)
            Assert.True(File.Exists(lockPath session)) // not ours: left alone
        | Ok _ -> failwith "expected the lock to be held")


[<Fact>]
let ``projectRootFrom walks up to the nearest manifest`` () =
    let root = Path.Combine(Path.GetTempPath(), "agentic-root-" + Guid.NewGuid().ToString("N"))
    let sub = Path.Combine(root, "src", "sub")
    Directory.CreateDirectory(sub) |> ignore
    try
        Assert.Equal(None, Runs.projectRootFrom sub |> Option.filter (fun r -> r.StartsWith(root)))
        File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), "{}")
        Assert.Equal(Some root, Runs.projectRootFrom sub)
        Assert.Equal(Some root, Runs.projectRootFrom root)
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``withDefaultTarget adds the project root as target from a subdirectory only`` () =
    let root = Path.Combine(Path.GetTempPath(), "agentic-root2-" + Guid.NewGuid().ToString("N"))
    let sub = Path.Combine(root, "src", "sub")
    Directory.CreateDirectory(sub) |> ignore
    File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), "{}")
    try
        Assert.Equal<string list>([ "runs"; "s"; "--target"; root ], withDefaultTarget sub [ "runs"; "s" ])
        Assert.Equal<string list>([ "runs"; "s" ], withDefaultTarget root [ "runs"; "s" ])
        Assert.Equal<string list>([ "runs"; "--target"; "x" ], withDefaultTarget sub [ "runs"; "--target"; "x" ])
        Assert.Equal<string list>([ "install" ], withDefaultTarget sub [ "install" ])
        Assert.Equal<string list>([ "checkpoint"; "x" ], withDefaultTarget sub [ "checkpoint"; "x" ])
    finally
        Directory.Delete(root, true)
