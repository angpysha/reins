module Agentic.Tool.Tests.UsageBusyTests

// Apart from UsageTests: it keeps the thread pool busy, and the tests there hold time limits (.github/scripts/test-parts.sh).

open System.IO
open Xunit
open Agentic.Tool

[<Fact>]
let ``a quiet collection is made when no thread of the pool is free`` () =
    UsageTests.withHost (fun h ws ->
        UsageTests.busy h ws
        // from a thread that is not of the pool, like the one of a command; looked at while the pool is still busy
        let collected = fun () -> Usage.collectQuietly ws "s1"; File.Exists(Usage.usagePath (Runs.sessionDir ws "s1"))
        Assert.True(PipedTests.whileBusy (fun () -> (Piped.onThread collected).Result)))
