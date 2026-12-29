module Agentic.Tool.Tests.ShallowFixTests

// Spec 014 E2 tails: T122 shallow-fix signals (data, computed from the diff), T120 `fix_tasks` derived by the tool, T121 the
// planning agent's module, T123 the diagnose filters, and the retry's own files kept out of the prior-work hits.
// Pure tests and temp folders; no engine (the engine run is EngineLaneTests, opt-in).

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private checkout () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "checkout root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "shallow-signals.yml")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

let private core () = fst (ShallowFix.load (checkout ()) [] (Path.GetTempPath()))

let private diffOf (lines: string list) = String.Join("\n", lines) + "\n"

let private assertionRemoved =
    diffOf
        [ "diff --git a/tests/test_calc.py b/tests/test_calc.py"
          "index 111..222 100644"
          "--- a/tests/test_calc.py"
          "+++ b/tests/test_calc.py"
          "@@ -4,2 +4,2 @@ def test_add():"
          "-    assert add(1, 2) == 3"
          "+    add(1, 2)"
          "diff --git a/src/calc.py b/src/calc.py"
          "--- a/src/calc.py"
          "+++ b/src/calc.py"
          "@@ -2 +2 @@ def add(a, b):"
          "-    return a - b"
          "+    return a + b" ]

let private ids (hits: ShallowFix.Hit list) = hits |> List.map (fun h -> h.Signal)

// ---------------------------------------------------------------------------
// The data
// ---------------------------------------------------------------------------

[<Fact>]
let ``the core default list loads without a problem and names the six signals of FR-053`` () =
    let signals, problems = ShallowFix.load (checkout ()) [] (Path.GetTempPath())
    Assert.Empty problems
    let have = signals |> List.map (fun s -> s.Id)
    for id in [ "assertion_removed"; "assertion_weakened"; "test_skipped"; "test_deleted"; "exception_swallowed"; "warning_suppressed"; "test_input_special_cased"; "only_tests_changed" ] do
        Assert.Contains(id, have)

[<Fact>]
let ``a pack extends the list and the project replaces or switches off a signal`` () =
    let root = Path.Combine(Path.GetTempPath(), "reins-shallow-" + Guid.NewGuid().ToString("N"))
    let catalog = Path.Combine(root, "cat")
    let project = Path.Combine(root, "proj")
    try
        Directory.CreateDirectory(Path.Combine(catalog, "core")) |> ignore
        Directory.CreateDirectory(Path.Combine(catalog, "packs", "demo")) |> ignore
        Directory.CreateDirectory(Path.Combine(project, ".agents")) |> ignore
        File.WriteAllText(Path.Combine(catalog, "core", "shallow-signals.yml"), "signals:\n  - id: a\n    description: core a\n    detect: added_line\n    pattern: 'AAA'\n  - id: b\n    detect: deleted_file\n")
        File.WriteAllText(Path.Combine(catalog, "packs", "demo", "shallow-signals.yml"), "signals:\n  - id: c\n    detect: added_line\n    pattern: 'CCC'\n  - id: a\n    description: pack a\n    detect: added_line\n    pattern: 'PPP'\n")
        File.WriteAllText(Path.Combine(project, ".agents", "shallow-signals.yml"), "signals:\n  - id: b\n    detect: deleted_file\n    enabled: false\n")
        let signals, problems = ShallowFix.load catalog [ "demo"; "other-not-there" ] project
        Assert.Empty problems
        Assert.Equal<string list>([ "a"; "c" ], signals |> List.map (fun s -> s.Id))
        Assert.Equal("pack a", (signals |> List.find (fun s -> s.Id = "a")).Description)
        Assert.Equal("PPP", (signals |> List.find (fun s -> s.Id = "a")).Pattern)
    finally
        deleteTree root

[<Fact>]
let ``an unusable signal is skipped with a named problem, never guessed`` () =
    let root = Path.Combine(Path.GetTempPath(), "reins-shallow-" + Guid.NewGuid().ToString("N"))
    try
        Directory.CreateDirectory root |> ignore
        let f = Path.Combine(root, "shallow-signals.yml")
        File.WriteAllText(f, "signals:\n  - id: Bad Id\n    detect: deleted_file\n  - id: no_detect\n  - id: bad_regex\n    detect: added_line\n    pattern: '(['\n  - id: no_pattern\n    detect: removed_line\n  - id: odd_scope\n    detect: deleted_file\n    scope: nowhere\n  - id: fine\n    detect: deleted_file\n")
        let signals, problems = ShallowFix.loadFile f
        Assert.Equal<string list>([ "fine" ], signals |> List.map (fun s -> s.Id))
        Assert.Equal(5, problems.Length)
    finally
        deleteTree root

// ---------------------------------------------------------------------------
// The diff
// ---------------------------------------------------------------------------

[<Fact>]
let ``parseDiff reads files, added and removed lines, and a deleted file`` () =
    let text =
        assertionRemoved
        + diffOf
            [ "diff --git a/tests/old_test.py b/tests/old_test.py"
              "deleted file mode 100644"
              "index 333..000"
              "--- a/tests/old_test.py"
              "+++ /dev/null"
              "@@ -1,2 +0,0 @@"
              "-def test_old():"
              "-    assert True" ]
    let files = ShallowFix.parseDiff text
    Assert.Equal<string list>([ "tests/test_calc.py"; "src/calc.py"; "tests/old_test.py" ], files |> List.map (fun f -> f.Path))
    Assert.Equal<string list>([ "    assert add(1, 2) == 3" ], files[0].Removed)
    Assert.Equal<string list>([ "    add(1, 2)" ], files[0].Added)
    Assert.True files[2].Deleted
    Assert.False files[0].Deleted

[<Fact>]
let ``parseDiff tolerates CRLF`` () =
    let files = ShallowFix.parseDiff (assertionRemoved.Replace("\n", "\r\n"))
    Assert.Equal(2, files.Length)
    Assert.Equal<string list>([ "    return a - b" ], files[1].Removed)

[<Theory>]
[<InlineData("tests/test_calc.py", true)>]
[<InlineData("src/tests/helper.py", true)>]
[<InlineData("src/Calc.Tests/CalcTests.cs", true)>]
[<InlineData("web/app.test.ts", true)>]
[<InlineData("web/app.spec.js", true)>]
[<InlineData("pkg/calc_test.go", true)>]
[<InlineData("src/calc.py", false)>]
[<InlineData("src/latest.js", false)>]
[<InlineData("src/contest.py", false)>]
[<InlineData("docs/attest.md", false)>]
let ``isTestPath tells test files from source`` (path: string, expected: bool) =
    Assert.Equal(expected, ShallowFix.isTestPath path)

// ---------------------------------------------------------------------------
// The signals
// ---------------------------------------------------------------------------

[<Fact>]
let ``a removed assertion is a signal, and only for a test file`` () =
    let hits = ShallowFix.compute (core ()) (ShallowFix.parseDiff assertionRemoved)
    Assert.Equal<string list>([ "assertion_removed" ], ids hits)
    Assert.Contains("tests/test_calc.py: assert add(1, 2) == 3", hits[0].Where[0])
    // the same line removed from a source file is not an assertion of a test
    let src = ShallowFix.parseDiff (assertionRemoved.Replace("tests/test_calc.py", "src/util.py"))
    Assert.DoesNotContain("assertion_removed", ids (ShallowFix.compute (core ()) src))

[<Fact>]
let ``each shallow signal of FR-053 is detected from added lines, a deleted test and a tests-only change`` () =
    let one (path: string) (added: string list) : ShallowFix.FileChange = { Path = path; Deleted = false; Added = added; Removed = [] }
    let hit (change: ShallowFix.FileChange list) = ids (ShallowFix.compute (core ()) change)
    Assert.Contains("assertion_weakened", hit [ one "tests/a_test.py" [ "    assert True" ] ])
    Assert.Contains("assertion_weakened", hit [ one "web/a.test.ts" [ "  expect(true).toBe(true)" ] ])
    Assert.Contains("test_skipped", hit [ one "tests/a_test.py" [ "@pytest.mark.skip(reason='later')" ] ])
    Assert.Contains("test_skipped", hit [ one "Calc.Tests/CalcTests.cs" [ "    [Ignore]" ] ])
    Assert.Contains("test_skipped", hit [ one "web/a.test.ts" [ "  it.skip('x', () => {})" ] ])
    Assert.Contains("exception_swallowed", hit [ one "src/a.cs" [ "    catch (Exception) { }" ] ])
    Assert.Contains("exception_swallowed", hit [ one "src/a.py" [ "    except Exception: pass" ] ])
    Assert.Contains("warning_suppressed", hit [ one "src/a.cs" [ "#pragma warning disable CS8618" ] ])
    Assert.Contains("warning_suppressed", hit [ one "web/a.ts" [ "// @ts-ignore" ] ])
    Assert.Contains("test_input_special_cased", hit [ one "src/a.py" [ "    if is_testing: return 3" ] ])
    Assert.Contains("test_deleted", hit [ ({ Path = "tests/old_test.py"; Deleted = true; Added = []; Removed = [ "def test_old(): pass" ] }: ShallowFix.FileChange) ])
    Assert.Contains("only_tests_changed", hit [ one "tests/a_test.py" [ "x" ] ])
    // a source change next to the test change is not "only tests"
    Assert.DoesNotContain("only_tests_changed", hit [ one "tests/a_test.py" [ "x" ]; one "src/a.py" [ "y" ] ])
    // a deleted test file does not also count as a removed assertion
    Assert.DoesNotContain("assertion_removed", hit [ ({ Path = "tests/old_test.py"; Deleted = true; Added = []; Removed = [ "    assert x == 1" ] }: ShallowFix.FileChange) ])

[<Fact>]
let ``a catch that handles the exception is not a swallowed one`` () =
    let change = [ ({ Path = "src/a.cs"; Deleted = false; Added = [ "    catch (IOException e) { log(e); throw; }" ]; Removed = [] }: ShallowFix.FileChange) ]
    Assert.Empty(ShallowFix.compute (core ()) change)

// ---------------------------------------------------------------------------
// Judging: refused without a justification, accepted and recorded with one
// ---------------------------------------------------------------------------

let private evidenceWith (justifications: string) =
    JsonNode.Parse("{\"symptom\":\"s\",\"justifications\":" + justifications + "}") :?> JsonObject |> Some

[<Fact>]
let ``a signal with no justification is refused as shallow_signal:id, a justified one is accepted and returned for the record`` () =
    let hits = ShallowFix.compute (core ()) (ShallowFix.parseDiff assertionRemoved)
    let refused = ShallowFix.judge hits (ShallowFix.justificationsOf None)
    Assert.Equal(1, refused.Reasons.Length)
    Assert.StartsWith("shallow_signal:assertion_removed: ", refused.Reasons[0])
    Assert.Contains("evidence.justifications", refused.Reasons[0])
    Assert.Contains("tests/test_calc.py", refused.Reasons[0])
    Assert.Empty refused.Justified
    let just = ShallowFix.justificationsOf (evidenceWith """[{"signal":"assertion_removed","reason":"the old assertion pinned the buggy value"}]""")
    let accepted = ShallowFix.judge hits just
    Assert.Empty accepted.Reasons
    Assert.Equal<string list>([ "assertion_removed" ], ids accepted.Hits)
    Assert.Equal("the old assertion pinned the buggy value", accepted.Justified[0].Reason)

[<Fact>]
let ``a justification for another signal, with no reason or a one-word reason does not answer the hit`` () =
    let hits = ShallowFix.compute (core ()) (ShallowFix.parseDiff assertionRemoved)
    for j in [ """[{"signal":"test_skipped","reason":"the old assertion pinned the buggy value"}]"""
               """[{"signal":"assertion_removed"}]"""
               """[{"signal":"assertion_removed","reason":"ok"}]"""
               """[{"reason":"the old assertion pinned the buggy value"}]"""
               "\"not an array\"" ] do
        let o = ShallowFix.judge hits (ShallowFix.justificationsOf (evidenceWith j))
        Assert.Equal(1, o.Reasons.Length)

[<Fact>]
let ``a diff with no signal is accepted with nothing to record`` () =
    let o = ShallowFix.judge (ShallowFix.compute (core ()) (ShallowFix.parseDiff "diff --git a/src/a.py b/src/a.py\n--- a/src/a.py\n+++ b/src/a.py\n@@ -1 +1 @@\n-x = 1\n+x = 2\n")) []
    Assert.Empty o.Reasons
    Assert.Empty o.Hits

[<Fact>]
let ``the dotnet pack file extends the core list`` () =
    let signals, problems = ShallowFix.load (checkout ()) [ "dotnet-minimal" ] (Path.GetTempPath())
    Assert.Empty problems
    Assert.Contains("dotnet_fact_skip", signals |> List.map (fun s -> s.Id))
    let hits = ShallowFix.compute signals [ ({ Path = "Calc.Tests/CalcTests.cs"; Deleted = false; Added = [ "    [Fact(Skip = \"later\")]" ]; Removed = [] }: ShallowFix.FileChange) ]
    Assert.Contains("dotnet_fact_skip", ids hits)

// ---------------------------------------------------------------------------
// T120: the fix items, derived by the tool
// ---------------------------------------------------------------------------

let private gv (n: JsonNode | null) : string = n.GetValue<string>()

let private tasks (json: string) = JsonNode.Parse json

[<Fact>]
let ``fixTasksOf lists the fix items: the work_kind, or the [fix] marker in the title`` () =
    let fixes =
        Evidence.fixTasksOf (
            tasks
                """[{"id":"T1","title":"a","work_kind":"fix","files":["a"]},
                    {"id":"T2","title":"[fix] b","files":["b"]},
                    {"id":"T3","title":"kind:fix c"},
                    {"id":"T4","title":"d","work_kind":"feature"},
                    {"id":"T5","title":"[fix] e","work_kind":"refactor"},
                    {"id":"T6","title":"f"}]"""
        )
    Assert.Equal<string list>([ "T1"; "T2"; "T3" ], [ for n in fixes -> gv ((n :?> JsonObject)["id"]) ])
    // a marker-only item still carries the kind, and its files stay
    Assert.Equal("fix", gv ((fixes[1] :?> JsonObject)["work_kind"]))
    Assert.Equal("b", gv ((((fixes[1] :?> JsonObject)["files"]) :?> JsonArray)[0]))

[<Fact>]
let ``fixTasksOf is empty for no fix item, a non-list and null`` () =
    Assert.Equal(0, (Evidence.fixTasksOf (tasks """[{"id":"T1","title":"a","work_kind":"docs"}]""")).Count)
    Assert.Equal(0, (Evidence.fixTasksOf (tasks """{"id":"T1"}""")).Count)
    Assert.Equal(0, (Evidence.fixTasksOf null).Count)

[<Fact>]
let ``an agent may not write fix_tasks: it is a reserved output name`` () =
    Assert.Contains("fix_tasks", HandoffRules.reservedOutputNames)

[<Fact>]
let ``cardNeedsDiff: a diagnose card and a fix implement card, no other`` () =
    let card (json: string) = JsonNode.Parse json :?> JsonObject
    Assert.True(Steps.cardNeedsDiff (card """{"diagnose":true,"role":"implement"}"""))
    Assert.True(Steps.cardNeedsDiff (card """{"role":"implement","work_kind":"fix"}"""))
    Assert.False(Steps.cardNeedsDiff (card """{"role":"implement","work_kind":"feature"}"""))
    Assert.False(Steps.cardNeedsDiff (card """{"role":"requirements","work_kind":"fix"}"""))

// ---------------------------------------------------------------------------
// The lane workflows and the planning module (T120, T121)
// ---------------------------------------------------------------------------

let private workflow (lane: string) = File.ReadAllText(Path.Combine(checkout (), "core", "workflows", "pipeline-" + lane, "workflow.yml")).Replace("\r\n", "\n")

[<Theory>]
[<InlineData("fast")>]
[<InlineData("full")>]
let ``fast and full run a diagnose fan-out over fix_tasks before implement`` (lane: string) =
    let w = workflow lane
    let diag = w.IndexOf "  - id: diagnose\n"
    let impl = w.IndexOf "  - id: implement\n"
    Assert.True(diag > 0 && diag < impl, "diagnose comes before implement")
    let block = w.Substring(diag, impl - diag)
    Assert.Contains("type: fan-out", block)
    Assert.Contains("steps.tasks.output.fix_tasks | default([])", block)
    Assert.Contains("diagnose: true", block)
    Assert.Contains("wait_for: [diagnose]", block)
    // the review of the tasks is before it: the human has seen which items are fixes
    Assert.True(w.IndexOf "  - id: review-tasks\n" < diag)

[<Fact>]
let ``the short and micro lanes have no diagnose step`` () =
    Assert.DoesNotContain("diagnose", (workflow "short").Replace("# ", ""))
    Assert.DoesNotContain("diagnose: true", workflow "micro")

[<Theory>]
[<InlineData("short")>]
[<InlineData("fast")>]
[<InlineData("full")>]
let ``the tasks step of every lane that implements requires the planning-tasks-handoff module`` (lane: string) =
    let w = workflow lane
    let tasks = w.IndexOf "  - id: tasks\n"
    let next = w.IndexOf("  - id: analyze\n", tasks)
    Assert.Contains("modules: [planning-tasks-handoff]", w.Substring(tasks, next - tasks))

[<Fact>]
let ``the planning module tells the agent to write work_kind per item and the [fix] marker`` () =
    let text = File.ReadAllText(Path.Combine(checkout (), "core", "skills", "planning-tasks-handoff", "SKILL.md")).Replace("\r\n", "\n")
    Assert.Contains("applies_to: [planning]", text)
    for needle in [ "parallel_tasks"; "work_kind"; "feature"; "fix"; "refactor"; "docs"; "[fix]"; "fix_tasks" ] do
        Assert.Contains(needle, text)
    Assert.Contains("\"work_kind\": \"fix\"", text)
    // the module is a skill with front matter the tool can read
    Assert.True(SkillMeta.hasAppliesTo (Path.Combine(checkout (), "core", "skills", "planning-tasks-handoff", "SKILL.md")))
