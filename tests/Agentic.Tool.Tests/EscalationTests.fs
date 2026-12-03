module Agentic.Tool.Tests.EscalationTests

open Xunit
open Agentic.Tool.Escalation

// retry_cap 2 and strong_attempts 1 unless a test says otherwise.
let private simple n refusals tier =
    decide Simple tier refusals refusals 2 n 1

[<Theory>]
[<InlineData(1)>]
[<InlineData(2)>]
[<InlineData(3)>]
let ``simple step escalates after N refusals and not before`` (n: int) =
    for r in 1 .. n - 1 do
        Assert.Equal(RetrySameTier, simple n r Simple)
    Assert.Equal(EscalateToStrong, simple n n Simple)

[<Theory>]
[<InlineData(1)>]
[<InlineData(2)>]
[<InlineData(3)>]
let ``refusal at strong after escalation stops for the human`` (n: int) =
    Assert.Equal(StopForHuman, simple n (n + 1) Strong)

[<Fact>]
let ``simple start is not force-failed by retry_cap`` () =
    // retry_cap 2, N 2: attempt 2 escalates, it is never ForcedFailed.
    Assert.Equal(EscalateToStrong, decide Simple Simple 2 2 2 2 1)
    Assert.Equal(RetrySameTier, decide Simple Simple 1 1 2 3 1)
    Assert.Equal(RetrySameTier, decide Simple Simple 2 2 2 3 1)

[<Fact>]
let ``strong_attempts above 1 gives more attempts at strong`` () =
    Assert.Equal(RetrySameTier, decide Simple Strong 3 3 2 2 2)
    Assert.Equal(StopForHuman, decide Simple Strong 4 4 2 2 2)

[<Fact>]
let ``strong start keeps retry_cap`` () =
    Assert.Equal(RetrySameTier, decide Strong Strong 1 1 2 2 1)
    Assert.Equal(ForcedFailed, decide Strong Strong 2 2 2 2 1)
    // straight to the end when the cap is 1
    Assert.Equal(ForcedFailed, decide Strong Strong 1 1 1 2 1)

[<Fact>]
let ``acceptance resets the count`` () =
    let c1 = nextCount 0 false
    let c2 = nextCount c1 false
    Assert.Equal(2, c2)
    Assert.Equal(0, nextCount c2 true)
    // after a reset a simple step needs N refusals again
    Assert.Equal(RetrySameTier, simple 2 (nextCount 0 false) Simple)

[<Fact>]
let ``thresholds below 1 count as 1`` () =
    Assert.Equal(EscalateToStrong, decide Simple Simple 1 1 2 0 1)
    Assert.Equal(StopForHuman, decide Simple Strong 2 2 2 0 0)

[<Fact>]
let ``tier names round trip`` () =
    Assert.Equal(Some Simple, tryParseTier (tierName Simple))
    Assert.Equal(Some Strong, tryParseTier (tierName Strong))
    Assert.Equal(None, tryParseTier "x")
