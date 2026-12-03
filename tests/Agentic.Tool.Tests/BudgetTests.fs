module Agentic.Tool.Tests.BudgetTests

open Xunit
open Agentic.Tool.Budget

[<Theory>]
[<InlineData(0, 0)>]
[<InlineData(1, 1)>]
[<InlineData(4, 1)>]
[<InlineData(5, 2)>]
[<InlineData(8192, 2048)>]
let ``estTokens is ceil of bytes over 4`` (bytes: int, expected: int) =
    Assert.Equal(expected, estTokens bytes)

[<Theory>]
[<InlineData(0, "ok", 0)>]
[<InlineData(69, "ok", 69)>]
[<InlineData(70, "warn", 70)>]
[<InlineData(99, "warn", 99)>]
[<InlineData(100, "over", 100)>]
[<InlineData(150, "over", 150)>]
let ``status thresholds against a limit of 100`` (used: int, expected: string, pct: int) =
    Assert.Equal(expected, statusName (status used 100))
    Assert.Equal(pct, percent used 100)

[<Fact>]
let ``status uses exact thresholds on a non-round limit`` () =
    // 30000 * 70% = 21000
    Assert.Equal(Ok, status 20999 30000)
    Assert.Equal(Warn, status 21000 30000)
    Assert.Equal(Warn, status 29999 30000)
    Assert.Equal(Over, status 30000 30000)

[<Fact>]
let ``no limit means ok and 0 percent`` () =
    Assert.Equal(Ok, status 500 0)
    Assert.Equal(0, percent 500 0)

[<Fact>]
let ``orchestrator load sums kernel, lane card, cards and handoffs`` () =
    Assert.Equal(1000 + 200 + 300 + 50, orchestratorLoad 1000 200 [ 100; 200 ] [ 50 ])
    Assert.Equal(1200, orchestratorLoad 1000 200 [] [])

[<Fact>]
let ``artifact line limit prefers the lane value`` () =
    let lane = Map.ofList [ "spec", 80 ]
    Assert.Equal(Some 80, artifactLineLimit lane "spec")

[<Fact>]
let ``artifact line limit falls back to the core default`` () =
    Assert.Equal(Some 400, artifactLineLimit Map.empty "code")
    Assert.Equal(Some 200, artifactLineLimit (Map.ofList [ "spec", 80 ]) "plan")

[<Fact>]
let ``missing artifact_lines kind has no limit`` () =
    Assert.Equal(None, artifactLineLimit Map.empty "diagram")
    Assert.Equal(None, artifactStatus Map.empty "diagram" 9999)

[<Fact>]
let ``artifact status compares lines to the limit`` () =
    Assert.Equal(Some Ok, artifactStatus Map.empty "spec" 83)
    Assert.Equal(Some Warn, artifactStatus Map.empty "spec" 84)
    Assert.Equal(Some Over, artifactStatus Map.empty "spec" 120)
