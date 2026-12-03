module Agentic.Tool.Tests.RunStateTests

open System
open Xunit
open Agentic.Tool.RunState

let private ok (state: RunState) (attempt: int) (event: RunEvent) =
    match transition state attempt event with
    | Ok r -> r
    | Error e -> failwithf "unexpected error: %s" e

[<Fact>]
let ``opened to dispatched on step next`` () =
    Assert.Equal((Dispatched, 1), ok Opened 1 StepNext)

[<Fact>]
let ``dispatched to closed on valid done`` () =
    Assert.Equal((Closed, 1), ok Dispatched 1 DoneValid)

[<Fact>]
let ``dispatched to rejected below the cap`` () =
    Assert.Equal((Rejected, 1), ok Dispatched 1 (DoneRefused false))

[<Fact>]
let ``dispatched to failed at the cap`` () =
    Assert.Equal((Failed, 2), ok Dispatched 2 (DoneRefused true))

[<Fact>]
let ``rejected to dispatched adds one attempt`` () =
    Assert.Equal((Dispatched, 2), ok Rejected 1 StepNext)

[<Fact>]
let ``failed to dispatched on human retry resets attempt to 1`` () =
    Assert.Equal((Dispatched, 1), ok Failed 2 Retry)

[<Fact>]
let ``dispatched to stale then re-issue adds one attempt`` () =
    let (s, a) = ok Dispatched 1 MarkStale
    Assert.Equal((Stale, 1), (s, a))
    Assert.Equal((Dispatched, 2), ok s a StepNext)

[<Theory>]
[<InlineData("opened")>]
[<InlineData("dispatched")>]
[<InlineData("rejected")>]
[<InlineData("stale")>]
let ``engine abort from a live state`` (name: string) =
    let state = (tryParseState name).Value
    Assert.Equal((Aborted, 1), ok state 1 Abort)

[<Fact>]
let ``open to dispatched to rejected to dispatched is attempt 2`` () =
    let (s1, a1) = ok Opened 1 StepNext
    let (s2, a2) = ok s1 a1 (DoneRefused false)
    let (s3, a3) = ok s2 a2 StepNext
    Assert.Equal((Dispatched, 2), (s3, a3))

[<Fact>]
let ``illegal transitions return an error`` () =
    let illegal =
        [ Opened, DoneValid
          Opened, DoneRefused false
          Opened, Retry
          Dispatched, StepNext
          Dispatched, Retry
          Rejected, DoneValid
          Rejected, Retry
          Closed, StepNext
          Closed, Abort
          Closed, Retry
          Failed, StepNext
          Failed, DoneValid
          Failed, Abort
          Aborted, StepNext
          Aborted, Retry
          Stale, Retry ]
    for (state, event) in illegal do
        match transition state 1 event with
        | Error msg -> Assert.Contains("illegal transition", msg)
        | Ok r -> failwithf "%A + %A should be illegal, got %A" state event r

[<Fact>]
let ``terminal states`` () =
    Assert.True(isTerminal Closed)
    Assert.True(isTerminal Failed)
    Assert.True(isTerminal Aborted)
    Assert.False(isTerminal Dispatched)
    Assert.False(isTerminal Rejected)
    Assert.False(isTerminal Stale)

[<Fact>]
let ``state names round trip`` () =
    for s in [ Opened; Dispatched; Closed; Rejected; Failed; Aborted; Stale ] do
        Assert.Equal(Some s, tryParseState (stateName s))
    Assert.Equal(None, tryParseState "nope")

[<Fact>]
let ``stale is derived from age`` () =
    let t0 = DateTime(2026, 11, 17, 9, 0, 0, DateTimeKind.Utc)
    Assert.False(isStale Dispatched false t0 (t0.AddMinutes 30.0) 30)
    Assert.True(isStale Dispatched false t0 (t0.AddMinutes 31.0) 30)
    Assert.Equal(Stale, effectiveState Dispatched false t0 (t0.AddMinutes 31.0) 30)
    Assert.Equal(Dispatched, effectiveState Dispatched false t0 (t0.AddMinutes 5.0) 30)

[<Fact>]
let ``stale needs a dispatched run with no handoff`` () =
    let t0 = DateTime(2026, 11, 17, 9, 0, 0, DateTimeKind.Utc)
    let late = t0.AddMinutes 500.0
    Assert.False(isStale Dispatched true t0 late 30)
    Assert.False(isStale Closed false t0 late 30)
    Assert.False(isStale Rejected false t0 late 30)


[<Fact>]
let ``a stale run takes its handoff like a dispatched one`` () =
    Assert.Equal(Ok(Closed, 2), transition Stale 2 DoneValid)
    Assert.Equal(Ok(Rejected, 1), transition Stale 1 (DoneRefused false))
    Assert.Equal(Ok(Failed, 2), transition Stale 2 (DoneRefused true))
