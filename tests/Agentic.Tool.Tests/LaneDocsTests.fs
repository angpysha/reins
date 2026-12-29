module Agentic.Tool.Tests.LaneDocsTests

// T097 (generated lane docs, V12, enforcement values), T098 (pack lane overlays) and fixes F2, F3.

open System
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Xunit
open Agentic.Tool

/// The repo checkout (core/ plus docs/reference/pipeline-flows.md), not the test bin copy of the catalog.
let private repoRoot () =
    let rec up (d: DirectoryInfo | null) =
        match d with
        | null -> failwith "repo root not found"
        | d when File.Exists(Path.Combine(d.FullName, "core", "skills.yml")) && File.Exists(Path.Combine(d.FullName, "docs", "reference", "pipeline-flows.md")) -> d.FullName
        | d -> up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

let private tempDir (tag: string) =
    let d = Path.Combine(Path.GetTempPath(), $"{tag}-{Guid.NewGuid():N}")
    Directory.CreateDirectory(d) |> ignore
    d

let rec private copyDir (src: string) (dst: string) =
    Directory.CreateDirectory(dst) |> ignore
    for f in Directory.GetFiles(src) do
        File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true)
    for d in Directory.GetDirectories(src) do
        copyDir d (Path.Combine(dst, Path.GetFileName(d)))

/// A temp catalog with the repo's five core lanes and a pipeline-flows.md holding the given body.
let private withCatalog (docBody: string option) (body: string -> unit) =
    let cat = tempDir "lanedocs"
    try
        copyDir (Path.Combine(repoRoot (), "core", "workflows")) (Path.Combine(cat, "core", "workflows"))
        match docBody with
        | Some text ->
            Directory.CreateDirectory(Path.Combine(cat, "docs", "reference")) |> ignore
            File.WriteAllText(LaneDocs.docPath cat, text)
        | None -> ()
        body cat
    finally
        Directory.Delete(cat, true)

let private markers =
    "# Flows\n\n## 1\n\n<!-- generated:lane-catalog:start -->\n<!-- generated:lane-catalog:end -->\n\nprose\n\n## 5\n\n<!-- generated:lane-flows:start -->\n<!-- generated:lane-flows:end -->\n\n## 6\n"

let private sectionsOf (cat: string) =
    match LaneDocs.generate cat with
    | Ok s -> s
    | Error e -> failwith e

let private writeGenerated (cat: string) =
    match LaneDocs.replaceRegions (File.ReadAllText(LaneDocs.docPath cat)) (sectionsOf cat) with
    | Ok text -> File.WriteAllText(LaneDocs.docPath cat, text)
    | Error e -> failwith e

let private severities (fs: Verify.Finding list) = fs |> List.map (fun f -> f.Severity)

// ---------------------------------------------------------------------------
// T097: generator and V12
// ---------------------------------------------------------------------------

[<Fact>]
let ``the repo's pipeline-flows.md is in sync with the lane packages (V12 drift 0)`` () =
    let fs = Verify.v12Findings (repoRoot ())
    Assert.True(fs |> List.forall (fun f -> f.Severity = Verify.Pass), String.Join("\n", fs |> List.map (fun f -> f.Message)))

[<Fact>]
let ``V12 passes after write, fails after a lane edit without regenerating, and names the section and line`` () =
    withCatalog (Some markers) (fun cat ->
        writeGenerated cat
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities (Verify.v12Findings cat))
        let wf = Path.Combine(cat, "core", "workflows", "pipeline-short", "workflow.yml")
        let before = File.ReadAllText(wf).Replace("\r\n", "\n")
        let edited = before.Replace("  - id: review-plan\n", "  - id: review-the-plan\n")
        Assert.NotEqual<string>(before, edited)
        File.WriteAllText(wf, edited)
        let fs = Verify.v12Findings cat
        Assert.Contains(Verify.Fail, severities fs)
        let msg = String.Join("\n", fs |> List.map (fun f -> f.Message))
        Assert.Contains("lane-flows: region line", msg)
        Assert.Contains("lanes --doc --write", msg))

[<Fact>]
let ``V12 fails when a marker is missing and is skipped without the doc`` () =
    withCatalog (Some(markers.Replace("<!-- generated:lane-flows:end -->\n", ""))) (fun cat ->
        let fs = Verify.v12Findings cat
        Assert.Contains(Verify.Fail, severities fs)
        Assert.Contains("lane-flows:end", String.Join("\n", fs |> List.map (fun f -> f.Message))))
    withCatalog None (fun cat ->
        let fs = Verify.v12Findings cat
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities fs)
        Assert.StartsWith("skipped", fs.Head.Message))

[<Fact>]
let ``replaceRegions refuses a doc without markers and is idempotent with them`` () =
    withCatalog (Some markers) (fun cat ->
        let s = sectionsOf cat
        Assert.True(Result.isError (LaneDocs.replaceRegions "# no markers\n" s))
        let once = match LaneDocs.replaceRegions markers s with Ok t -> t | Error e -> failwith e
        let twice = match LaneDocs.replaceRegions once s with Ok t -> t | Error e -> failwith e
        Assert.Equal(once, twice)
        Assert.Empty(LaneDocs.drift once s)
        // CRLF on disk (Windows checkout) is not drift.
        Assert.Empty(LaneDocs.drift (once.Replace("\n", "\r\n")) s))

[<Fact>]
let ``generated text is deterministic, LF only, and carries no absolute path`` () =
    withCatalog None (fun cat ->
        let a = LaneDocs.renderDoc (sectionsOf cat)
        let b = LaneDocs.renderDoc (sectionsOf cat)
        Assert.Equal(a, b)
        Assert.DoesNotContain("\r", a)
        Assert.DoesNotContain(cat, a)
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('/', '\\'), a))

[<Fact>]
let ``catalog and flows show gates, the security if, the converge loop cap and the fan-out (visual first)`` () =
    withCatalog None (fun cat ->
        let s = sectionsOf cat |> Map.ofList
        let catalog = s[LaneDocs.catalogMarker]
        let flows = s[LaneDocs.flowsMarker]
        // first non-comment line of each region is a table row, not prose (FR-050)
        let firstLine (t: string) = t.Split('\n') |> Array.find (fun l -> not (l.StartsWith("<!--")))
        Assert.StartsWith("|", firstLine catalog)
        Assert.StartsWith("|", firstLine flows)
        Assert.Contains("| **full** | `pipeline-full` |", catalog)
        Assert.Contains("security-check: if tasks.touches_security (default true)", flows)
        Assert.Contains("converge-loop: while reconverge.remaining or converge.remaining, max 3", flows)
        Assert.Contains("implement: one run per item of tasks.parallel_tasks, max 3 at once", flows)
        // T120: the diagnose fan-out of the fast and full lanes, over the fix items the tool derives
        Assert.Contains("diagnose: one run per item of tasks.fix_tasks (empty when absent), max 3 at once", flows)
        Assert.Contains("{{\"review-final\"}}", flows)
        // Spec 017 T020: the generated flows say which gate needs the tool's verdict file, in short, fast and full only
        let marker = "needs an approved review verdict file"
        let count = flows.Split(marker).Length - 1
        Assert.Equal(3, count)
        Assert.Contains("| 24.1 | `security` | agent | security |", flows)
        Assert.DoesNotContain("{{ steps.", flows))

[<Fact>]
let ``simplifyExpr turns engine expressions into reader text`` () =
    Assert.Equal("tasks.touches_security (default true)", LaneDocs.simplifyExpr "{{ steps.tasks.output.touches_security | default(true) }}")
    Assert.Equal("reconverge.remaining or converge.remaining", LaneDocs.simplifyExpr "{{ steps.reconverge.output.remaining | default(steps.converge.output.remaining) }}")
    Assert.Equal("tasks.parallel_tasks", LaneDocs.simplifyExpr "{{ steps.tasks.output.parallel_tasks }}")
    Assert.Equal("tasks.fix_tasks (empty when absent)", LaneDocs.simplifyExpr "{{ steps.tasks.output.fix_tasks | default([]) }}")

// ---------------------------------------------------------------------------
// T097: enforcement values (SC-021)
// ---------------------------------------------------------------------------

let private rulesOf (yaml: string) =
    match Verify.parseRules yaml with
    | Ok rs -> rs
    | Error e -> failwith e

[<Fact>]
let ``enforcement parser reads value and gap; instruction may have no point`` () =
    let rs =
        rulesOf
            """
rules:
  - { id: a, rule: "A", enforcement: full, enforced_by: ["verify:V9 (overlay steps)"] }
  - { id: b, rule: "B", enforcement: partial, gap: "not all", enforced_by: ["hook pre-edit"] }
  - { id: c, rule: "C", enforcement: instruction }
"""
    Assert.Equal<string option list>([ Some "full"; Some "partial"; Some "instruction" ], rs |> List.map (fun r -> r.Enforcement))
    Assert.Equal(Some "not all", rs[1].Gap)
    Assert.Empty(Verify.ruleFindings rs)
    let summary = String.Join("\n", Verify.enforcementSummary rs)
    Assert.Contains("full          1", summary)
    Assert.Contains("partial       1", summary)
    Assert.Contains("not all", summary)

[<Fact>]
let ``a rule without an enforcement value, a partial without gap, or an unknown value fails`` () =
    let rs =
        rulesOf
            """
rules:
  - { id: none, rule: "N", enforced_by: ["verify:V1"] }
  - { id: nogap, rule: "P", enforcement: partial, enforced_by: ["verify:V1"] }
  - { id: odd, rule: "O", enforcement: mostly, enforced_by: ["verify:V1"] }
  - { id: nopoint, rule: "F", enforcement: full }
"""
    let msgs = Verify.ruleFindings rs |> List.map (fun f -> f.Message)
    Assert.Equal(4, msgs.Length)
    Assert.Contains(msgs, fun m -> m.Contains("'none' has no enforcement value"))
    Assert.Contains(msgs, fun m -> m.Contains("'nogap'") && m.Contains("gap"))
    Assert.Contains(msgs, fun m -> m.Contains("'odd'"))
    Assert.Contains(msgs, fun m -> m.Contains("'nopoint' has no enforcement point"))

[<Fact>]
let ``every rule in core/enforcement.yml has a valid enforcement value and V12 is implemented`` () =
    Assert.Contains("V12", Verify.implementedChecks)
    match Verify.loadRules (repoRoot ()) with
    | Some(Ok rs) ->
        Assert.NotEmpty(rs)
        let fs = Verify.ruleFindings rs
        Assert.True(fs.IsEmpty, String.Join("\n", fs |> List.map (fun f -> f.Message)))
    | other -> failwith $"core/enforcement.yml: {other}"

// ---------------------------------------------------------------------------
// T098: pack lane overlays
// ---------------------------------------------------------------------------

let private fixtureOverlay () =
    Path.Combine(repoRoot (), "tests", "Agentic.Tool.Tests", "fixtures", "lane-overlay", "lane-fixture-lint.yml")

/// Temp catalog with the core lanes and pack `lane-fixture` shipping the fixture overlay for pipeline-short.
let private withOverlayCatalog (overlayText: string option) (body: string -> unit) =
    withCatalog None (fun cat ->
        let dir = Path.Combine(cat, "packs", "lane-fixture", "workflows", "overlays", "pipeline-short")
        Directory.CreateDirectory(dir) |> ignore
        let text = defaultArg overlayText (File.ReadAllText(fixtureOverlay ()))
        File.WriteAllText(Path.Combine(dir, "lane-fixture-lint.yml"), text)
        body cat)

let private coreLanesOf (cat: string) = (Lanes.discover cat [ "lane-fixture" ] None).Lanes

let private servedAll = Set.ofList [ "requirements"; "design"; "planning"; "implement"; "test"; "review"; "security"; "docs"; "infra" ]

[<Fact>]
let ``lane discovery ignores a pack overlays folder`` () =
    withOverlayCatalog None (fun cat ->
        let d = Lanes.discover cat [ "lane-fixture" ] None
        Assert.Empty(d.Errors)
        Assert.Equal(5, d.Lanes.Length)
        Assert.True(d.Lanes |> List.forall (fun l -> l.Layer = Lanes.Core)))

[<Fact>]
let ``a pack overlay inserting an agent step composes after its anchor and passes V9`` () =
    withOverlayCatalog None (fun cat ->
        let fs = Verify.v9OverlayFindings cat (tempDir "noproj") [ "lane-fixture" ] (coreLanesOf cat) servedAll
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], severities fs)
        Assert.Contains("pipeline-short/lane-fixture-lint", fs.Head.Message)
        let po = LaneOverlays.packOverlays cat [ "lane-fixture" ] |> List.exactlyOne
        let o = (LaneOverlays.packOverlayProblems po |> fst).Value
        let baseRoot = match Lanes.loadYamlRoot (Path.Combine(cat, "core", "workflows", "pipeline-short", "workflow.yml")) with Ok r -> r | Error e -> failwith e
        let composed, problems = LaneOverlays.compose baseRoot [ o ]
        Assert.Empty(problems)
        let ids = LaneDocs.parseSteps composed |> List.map (fun s -> s.Id)
        let at = List.findIndex ((=) "test") ids
        Assert.Equal("lint", ids[at + 1]))

[<Fact>]
let ``overlay problems fail V9: no pack prefix, unknown anchor, shell in a loop, unserved role, implement in spike`` () =
    let bad (text: string) =
        withOverlayCatalog (Some text) (fun cat ->
            let fs = Verify.v9OverlayFindings cat (tempDir "noproj") [ "lane-fixture" ] (coreLanesOf cat) (Set.remove "docs" servedAll)
            Assert.Contains(Verify.Fail, severities fs))
    bad "id: other-lint\nextends: pipeline-short\nedits:\n  - insert_after: test\n    step: { id: lint, type: agent, role: review }\n"
    bad "id: lane-fixture-x\nextends: pipeline-short\nedits:\n  - insert_after: no-such-step\n    step: { id: lint, type: agent, role: review }\n"
    bad "id: lane-fixture-x\nextends: pipeline-short\nedits:\n  - insert_after: fix\n    step: { id: sh, type: shell, run: echo }\n"
    bad "id: lane-fixture-x\nextends: pipeline-short\nedits:\n  - insert_after: test\n    step: { id: write-docs, type: agent, role: docs }\n"
    bad "id: lane-fixture-x\nextends: pipeline-short\nedits:\n  - insert_after: test\n    step: { id: plan, type: agent, role: review }\n"
    // implement in a delivers_code: false lane
    withCatalog None (fun cat ->
        let dir = Path.Combine(cat, "packs", "lane-fixture", "workflows", "overlays", "pipeline-spike")
        Directory.CreateDirectory(dir) |> ignore
        File.WriteAllText(Path.Combine(dir, "x.yml"), "id: lane-fixture-impl\nextends: pipeline-spike\nedits:\n  - insert_after: review-spec\n    step: { id: impl, type: agent, role: implement }\n")
        let fs = Verify.v9OverlayFindings cat (tempDir "noproj") [ "lane-fixture" ] (coreLanesOf cat) servedAll
        Assert.Contains(fs, fun f -> f.Severity = Verify.Fail && f.Message.Contains("delivers_code: false")))

[<Fact>]
let ``no overlay gives no V9 overlay finding; a disabled pack's overlay is not read`` () =
    withOverlayCatalog None (fun cat ->
        Assert.Empty(Verify.v9OverlayFindings cat (tempDir "noproj") [] (coreLanesOf cat) servedAll))

[<Fact>]
let ``a user overlay of a non-lane workflow is ignored; one of a lane is checked`` () =
    withCatalog None (fun cat ->
        let proj = tempDir "ovproj"
        let speckit = Path.Combine(proj, ".specify", "workflows", "overlays", "speckit")
        Directory.CreateDirectory(speckit) |> ignore
        File.WriteAllText(Path.Combine(speckit, "mine.yml"), "id: mine\nextends: speckit\nedits:\n  - insert_after: plan\n    step: { id: x, type: shell, run: echo }\n")
        Assert.Empty(Verify.v9OverlayFindings cat proj [] (coreLanesOf cat) servedAll)
        let short = Path.Combine(proj, ".specify", "workflows", "overlays", "pipeline-short")
        Directory.CreateDirectory(short) |> ignore
        File.WriteAllText(Path.Combine(short, "mine.yml"), "id: mine\nextends: pipeline-short\nedits:\n  - insert_after: fix\n    step: { id: x, type: shell, run: echo }\n")
        Assert.Contains(Verify.Fail, severities (Verify.v9OverlayFindings cat proj [] (coreLanesOf cat) servedAll)))

[<Fact>]
let ``overlay replace and remove win by lower priority number, inserts are all kept`` () =
    let parse (name: string) (text: string) =
        let d = tempDir "ov"
        let f = Path.Combine(d, name + ".yml")
        File.WriteAllText(f, text)
        match LaneOverlays.parseOverlay name "w" f with
        | Ok o -> o
        | Error e -> failwith (String.Join("; ", e))
    let baseRoot =
        match Verify.parseYamlText "steps:\n  - { id: a, type: agent, role: x }\n  - { id: b, type: agent, role: x }\n" with
        | Ok r -> r
        | Error e -> failwith e
    let hi = parse "hi" "id: hi\nextends: w\npriority: 1\nedits:\n  - replace: b\n    step: { id: b, type: agent, role: hi }\n"
    let lo = parse "lo" "id: lo\nextends: w\npriority: 20\nedits:\n  - remove: b\n  - insert_before: a\n    step: { id: z, type: agent, role: lo }\n"
    let composed, problems = LaneOverlays.compose baseRoot [ lo; hi ]
    Assert.Empty(problems)
    let steps = LaneDocs.parseSteps composed
    Assert.Equal<string list>([ "z"; "a"; "b" ], steps |> List.map (fun s -> s.Id))
    Assert.Equal(Some "hi", steps[2].Role)

[<Fact>]
let ``laneOverlayPlan copies new or changed overlays and removes only tool-made stale copies`` () =
    let same (a: string) (b: string) = a = "src-same" && b.EndsWith("same.yml")
    let fromCatalog (f: string) = f.EndsWith("stale.yml") || f.EndsWith("same.yml")
    let root = Path.Combine(Path.GetTempPath(), "nonexistent-" + Guid.NewGuid().ToString("N"))
    let expected = [ "src-new", Path.Combine(root, "w", "new.yml"); "src-same", Path.Combine(root, "w", "same.yml") ]
    let installed = [ Path.Combine(root, "w", "same.yml"); Path.Combine(root, "w", "stale.yml"); Path.Combine(root, "w", "mine.yml") ]
    let copies, deletes = Apply.laneOverlayPlan expected installed same fromCatalog
    Assert.Equal<string list>([ "src-new"; "src-same" ], copies |> List.map fst) // same.yml does not exist on disk here
    Assert.Equal<string list>([ Path.Combine(root, "w", "stale.yml") ], deletes)

// ---------------------------------------------------------------------------
// F2: command file not installed
// ---------------------------------------------------------------------------

let private implementCard () =
    JsonNode.Parse("""{"step_id":"implement","key":"implement","role":"implement","command":"speckit.implement","retry_cap":2,"agent_path":".agents/agents/developer.md"}""").AsObject()

[<Fact>]
let ``brief names the command only when its command file is not installed, and step next warns once`` () =
    let card = implementCard ()
    let missing = Steps.renderBriefWith (fun _ -> false) card 1 "claude" None None []
    Assert.Contains("- Command to run: speckit.implement (command name only: its command file for host claude is not installed in this project)", missing)
    Assert.DoesNotContain(".claude/skills/speckit-implement/SKILL.md", missing)
    let present = Steps.renderBriefWith (fun _ -> true) card 1 "claude" None None []
    Assert.Contains("- Command to run: speckit.implement — file .claude/skills/speckit-implement/SKILL.md (per host adapter)", present)
    let warn = Steps.commandFileWarning (fun _ -> false) "claude" [ card; implementCard () ]
    Assert.True(warn.IsSome)
    Assert.StartsWith("WARN command file(s) not installed for host claude: speckit.implement (.claude/skills/speckit-implement/SKILL.md)", warn.Value)
    Assert.Equal(1, warn.Value.Split("speckit.implement (").Length - 1)
    Assert.True((Steps.commandFileWarning (fun _ -> true) "claude" [ card ]).IsNone)

// ---------------------------------------------------------------------------
// F3: hooks silent without any session
// ---------------------------------------------------------------------------

let private hookPayload (dir: string) (extra: string) =
    let quoted = Text.Json.JsonSerializer.Serialize(dir)
    $"{{\"cwd\": {quoted}{extra}}}"

[<Fact>]
let ``session-start and prompt-submit are silent in a project with no session, and speak with one`` () =
    let dir = tempDir "hooks-f3"
    try
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
        Directory.CreateDirectory(Path.Combine(dir, "_code_agent")) |> ignore
        let prompt = ", \"prompt\": \"continue session 20990101-other-thing in /tmp/elsewhere/repo/file.cs\""
        let p1 = Hooks.handleIn 60_000 "prompt-submit" (hookPayload dir prompt) DateTime.UtcNow
        let s1 = Hooks.handleIn 60_000 "session-start" (hookPayload dir ", \"source\": \"startup\"") DateTime.UtcNow
        Assert.Equal("", p1.Out)
        Assert.Equal("", p1.Err)
        Assert.Equal("", s1.Out)
        Assert.Equal("", s1.Err)
        Assert.False(File.Exists(Path.Combine(dir, ".agents", "workspace.notice.json")))
        Assert.False(Directory.Exists(Path.Combine(dir, ".agents")))
        let s = Path.Combine(dir, "_code_agent", "20261126-one")
        Directory.CreateDirectory(s) |> ignore
        File.WriteAllText(Path.Combine(s, "state.json"), """{"status":"closed"}""")
        Assert.True(Hooks.hasAnySession dir)
        let p2 = Hooks.handleIn 60_000 "prompt-submit" (hookPayload dir ", \"prompt\": \"hello\"") DateTime.UtcNow
        let s2 = Hooks.handleIn 60_000 "session-start" (hookPayload dir ", \"source\": \"startup\"") DateTime.UtcNow
        Assert.NotEqual<string>("", p2.Out)
        Assert.NotEqual<string>("", s2.Out)
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``the command reference has a section for every command, and its generator makes it`` () =
    let read (path: string) = File.ReadAllText(Path.Combine(repoRoot (), path)).Replace("\r\n", "\n")
    let reference, generator = read "docs/reference/cli.md", read "scripts/gen-cli-docs.ps1"
    let missing = [ for c in Help.commands do if not (reference.Contains $"\n## {c.Name}\n" && generator.Contains $"'{c.Name}'") then c.Name ]
    Assert.Equal<string list>([], missing)

[<Fact>]
let ``no row of a table in our documents has more cells than its head`` () =
    // what stands in such a cell is shown by no program: a `|` in a cell is written `\|`, also inside a code span
    let cells (line: string) =
        let s = line.Trim()
        let bars = [ for i in 0 .. s.Length - 1 do if s[i] = '|' && (i = 0 || s[i - 1] <> '\\') then i ]
        bars.Length + 1 - (if s.StartsWith '|' then 1 else 0) - (if s.EndsWith '|' && not (s.EndsWith @"\|") then 1 else 0)
    let isRule (line: string) = line.Contains '-' && line.Contains '|' && line |> Seq.forall (fun c -> "|-: \t".Contains c)
    let root = repoRoot ()
    let files = [ "docs"; "specs"; "core"; "packs" ] |> List.collect (fun d -> Directory.GetFiles(Path.Combine(root, d), "*.md", SearchOption.AllDirectories) |> Array.toList)
    let tooMany =
        [ for file in files do
              let mutable fenced, head = false, 0
              let lines = File.ReadAllLines file
              for i in 0 .. lines.Length - 1 do
                  let line = lines[i]
                  if line.TrimStart().StartsWith "```" then fenced <- not fenced
                  if fenced || not (line.Contains '|') then head <- 0
                  elif isRule line && i > 0 && cells lines[i - 1] = cells line then head <- cells line
                  elif head > 0 && cells line > head then $"{Path.GetRelativePath(root, file)}:{i + 1}" ]
    Assert.True(files.Length > 200)
    Assert.Equal<string list>([], tooMany)

[<Fact>]
let ``a pattern or a placeholder in the command reference stands in code`` () =
    // outside of code Markdown takes the signs of `*.key, id_rsa*` for emphasis and `<session>` for HTML, and shows neither
    let text = Regex.Replace((File.ReadAllText(Path.Combine(repoRoot (), "docs/reference/cli.md"))).Replace("\r\n", "\n"), "(?ms)^```.*?^```|`[^`\n]*`|^<!--.*?-->$|^\\*\\*Examples\\*\\*$", "")
    Assert.Equal<string list>([], [ for m in Regex.Matches(text, @"\S*(?:\*|<[a-z])\S*") -> m.Value ])
