module Agentic.Tool.Tests.ReviewCliTests

open System
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.ReviewPackageTests

let private run root (args: string list) =
    let o = new StringWriter()
    let e = new StringWriter()
    let code = ReviewCli.runWith o e (DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)) root args
    code, o.ToString(), e.ToString()

[<Fact>]
let ``review open prints the package path and a card that names the package as the only input`` () =
    withProject true (fun root ->
        let code, out, _ = run root [ "open"; "s1"; "--feature"; "specs/x" ]
        Assert.Equal(0, code)
        Assert.Contains("package: _code_agent/s1/review/round-1/package.md", out)
        Assert.Contains("reviewer card", out)
        Assert.Contains("only input", out)
        Assert.Contains(".agents/skills/review-findings/SKILL.md", out)
        Assert.Contains("tier: strong", out)
        Assert.Contains("can still read the repository", out)
        // the card names no other run's brief or handoff file
        Assert.DoesNotContain("handoff.json", out)
        Assert.DoesNotContain("brief.md", out)
        Assert.DoesNotContain(summarySecret, out)
        Assert.DoesNotContain(briefSecret, out))

[<Fact>]
let ``review open states absent parts`` () =
    withProject false (fun root ->
        let _, out, _ = run root [ "open"; "s1"; "--feature"; "specs/x" ]
        Assert.Contains("evidence block: absent (no evidence block)", out)
        Assert.Contains("map slice: absent (no map)", out))

[<Fact>]
let ``findings add refuses with the reason, list and show read what was stored`` () =
    withProject false (fun root ->
        run root [ "open"; "s1"; "--feature"; "specs/x" ] |> ignore
        let c1, _, e1 = run root [ "findings"; "add"; "s1"; "--at"; "src/a.fs:99"; "--severity"; "major"; "--claim"; "c"; "--evidence"; "e"; "--suggest"; "s" ]
        Assert.Equal(1, c1)
        Assert.Contains("location_not_in_diff", e1)
        let c2, _, e2 = run root [ "findings"; "add"; "s1"; "--at"; "src/a.fs:3"; "--severity"; "major"; "--claim"; "c"; "--evidence"; ""; "--suggest"; "s" ]
        Assert.Equal(1, c2)
        Assert.Contains("no_evidence", e2)
        let c3, o3, _ = run root [ "findings"; "add"; "s1"; "--at"; "src/a.fs:3"; "--severity"; "major"; "--claim"; "c"; "--evidence"; "e"; "--suggest"; "s" ]
        Assert.Equal(0, c3)
        Assert.Contains("stored F001", o3)
        let _, list, _ = run root [ "findings"; "list"; "s1" ]
        Assert.Contains("1 finding(s)", list)
        Assert.Contains("src/a.fs:3", list)
        let _, show, _ = run root [ "findings"; "show"; "s1"; "F001" ]
        Assert.Contains("evidence: e", show))

[<Fact>]
let ``bad arguments exit 2 and a missing review exits 1`` () =
    withProject false (fun root ->
        Assert.Equal(2, (let c, _, _ = run root [ "open" ] in c))
        Assert.Equal(2, (let c, _, _ = run root [ "bogus" ] in c))
        Assert.Equal(1, (let c, _, _ = run root [ "findings"; "list"; "s1" ] in c)))

[<Fact>]
let ``help review is listed`` () =
    Assert.True((Help.tryFind "review").IsSome)

[<Fact>]
let ``verify lists reviewer-package-only (FR-003) as partial with its enforcement point and gap sentence`` () =
    let cat = Path.Combine(Path.GetTempPath(), "revverify-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(Path.Combine(cat, "core")) |> ignore
    let real = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
    File.Copy(Path.Combine(real, "core", "enforcement.yml"), Path.Combine(cat, "core", "enforcement.yml"))
    let rules = match Verify.loadRules cat with | Some(Ok r) -> r | other -> failwithf "enforcement.yml did not load: %A" other
    let find (id: string) (ls: string list) = ls |> List.tryFind (fun l -> l.Trim().StartsWith(id + " ")) |> Option.defaultWith (fun () -> failwith $"{id} not listed")
    let row = find "reviewer-package-only" (Verify.enforcementRows rules)
    Assert.Contains("partial", row)
    Assert.Contains("agentic-tool review open", row)
    let gap = find "reviewer-package-only" (Verify.enforcementSummary rules)
    Assert.Contains("partial", gap)
    Assert.Contains("a separate chat can still read the whole repository", gap)
