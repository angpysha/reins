module Agentic.Tool.Tests.PipedTests

// What a program that `reins` starts says is read whatever the thread pool is busy with.

open System
open System.Diagnostics
open System.IO
open System.Threading
open Xunit
open Agentic.Tool

/// `f` while more work waits for the pool than it gets threads for in a long time.
let private whileBusy (f: unit -> unit) =
    let mutable workers, io = 0, 0
    ThreadPool.GetMinThreads(&workers, &io)
    use go = new ManualResetEvent(false)
    use left = new CountdownEvent(1)
    ThreadPool.SetMinThreads(1, io) |> ignore
    try
        for _ in 1..1000 do
            left.AddCount()
            ThreadPool.UnsafeQueueUserWorkItem((fun (_: obj) -> go.WaitOne() |> ignore; left.Signal() |> ignore), null) |> ignore
        Assert.True(SpinWait.SpinUntil((fun () -> ThreadPool.ThreadCount - int ThreadPool.PendingWorkItemCount < 1000 && ThreadPool.PendingWorkItemCount > 500L), 30_000))
        f ()
    finally
        go.Set() |> ignore
        ThreadPool.SetMinThreads(workers, io) |> ignore
        left.Signal() |> ignore
        left.Wait()

let private inFolder (f: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "piped-" + Guid.NewGuid().ToString "N")
    Directory.CreateDirectory dir |> ignore
    try f dir finally Directory.Delete(dir, true)

[<Fact>]
let ``git is read when no thread of the pool is free`` () =
    inFolder (fun dir ->
        let ok (r: Result<string, string>) = match r with Ok s -> s | Error e -> failwith e
        Repos.runGit dir [ "init"; "-q" ] 60_000 |> ok |> ignore
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one\n")
        whileBusy (fun () ->
            Assert.Contains("git version", ok (Repos.runGit dir [ "--version" ] 60_000))
            // with something to read, too
            Assert.Equal("5626abf0f72e58d7a153368ba57db4c673c0e171", (ok (Repos.runGitFed [] dir [ "hash-object"; "--stdin" ] "one\n" 60_000)).Trim())
            let git = (Repos.gitExecutable ()).Value
            Assert.Contains("git version", (Tools.runArgv git [ "--version" ] dir 60_000).Output)
            let code, out = Tools.runArgvStdout git [ "--version" ] dir 60_000
            Assert.Equal((Some 0, true), (code, out.Contains "git version"))))

[<Fact>]
let ``a child that keeps the pipe of git open does not hold it up`` () =
    inFolder (fun dir ->
        Repos.runGit dir [ "init"; "-q" ] 60_000 |> ignore
        let clock = Stopwatch.StartNew()
        match Repos.runGit dir [ "-c"; "alias.x=!sleep 90 & echo started"; "x" ] 1_000 with
        | Error e -> Assert.Contains("could not be read to the end", e)
        | Ok out -> failwith out
        Assert.True(clock.Elapsed.TotalSeconds < 60.0, $"{clock.Elapsed}"))

[<Fact>]
let ``what git wrote is waited for at most half a minute after it ended, however long it may run`` () =
    Assert.Equal(30_000, Repos.outputWaitMs 600_000 1_000L)
    Assert.Equal(5_000, Repos.outputWaitMs 60_000 59_000L)
    Assert.Equal(20_000, Repos.outputWaitMs 60_000 40_000L)

[<Fact>]
let ``a text that does not end is not waited for without a limit`` () =
    use go = new ManualResetEvent(false)
    let never = Piped.onThread (fun () -> go.WaitOne() |> ignore; "late")
    Assert.Equal(None, Piped.within 50 never)
    go.Set() |> ignore
    Assert.Equal(Some "late", Piped.within 60_000 never)
    Assert.Equal(None, Piped.within 60_000 (Piped.onThread (fun () -> failwith "gone")))

/// A program that ends while a child of it keeps its output open.
let private held (dir: string) (name: string) : string =
    let file = Path.Combine(dir, name)
    File.WriteAllText(file, "#!/bin/sh\nsleep 60 &\necho '[{\"id\":\"demo-1\",\"status\":\"open\"}]'\n")
    File.SetUnixFileMode(file, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    file

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``an output that was cut is told where an empty one would change what is said`` () =
    if not (OperatingSystem.IsWindows()) then
        inFolder (fun dir ->
            let br = held dir "br"
            let r = Tools.runArgv br [] dir 60_000
            Assert.Equal((Some 0, true), (r.ExitCode, r.Cut))
            Assert.False((Tools.runArgv "/bin/sh" [ "-c"; "echo a" ] dir 60_000).Cut)
            // the child holds only what the program says beside its answer
            Assert.False((Tools.runArgv "/bin/sh" [ "-c"; "sleep 60 >/dev/null & echo a" ] dir 60_000).Cut)
            let cut = "could not be read to the end"
            let tracker: Runs.Tracker = { Type = "beads"; Exe = Some br }
            let reasons, why = Runs.checkTaskIds tracker dir [ "demo-1" ]
            Assert.Empty reasons
            Assert.Contains(cut, why.Value)
            let work = IssueLifecycle.start dir tracker
            match IssueLifecycle.claim work "demo-1" with
            | IssueLifecycle.NotClaimed why -> Assert.Contains(cut, why)
            | other -> failwith $"{other}"
            // that it ended well is all a close needs
            Assert.Equal(IssueLifecycle.IsClosed, IssueLifecycle.close work "s1" "k" "demo-1"))
