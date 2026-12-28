module Agentic.Tool.Tests.ReportTests

open System
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.RunState
open Agentic.Tool.Escalation
open Agentic.Tool.Runs
open Agentic.Tool.Journal
open Agentic.Tool.Report

let private t0 = DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc)

let private newRun (key: string) (minute: int) : Run =
    let spec: NewRun =
        { Key = key
          Session = "s1"
          EngineRunId = Some "531ac260"
          StepId = key.Replace("__", ":")
          TaskId = None
          Role = "implement"
          Agent = "developer"
          AgentLayer = "core"
          Isolation = "native-subagent"
          Host = "claude"
          RetryCap = 2
          StaleAfterMin = 30
          Tier = Simple
          Model = Some "opus" }
    fst (Runs.newRun (t0.AddMinutes(float minute)) spec)

let private withMetrics (brief: int) (handoff: int option) (r: Run) : Run =
    let m = JsonObject()
    m["brief_est_tokens"] <- JsonValue.Create(brief)
    match handoff with
    | Some h -> m["handoff_est_tokens"] <- JsonValue.Create(h)
    | None -> ()
    let extra = r.Extra.DeepClone().AsObject()
    extra["metrics"] <- m
    { r with Extra = extra }

let private withExtra (name: string) (value: JsonNode) (r: Run) : Run =
    let extra = r.Extra.DeepClone().AsObject()
    extra[name] <- value
    { r with Extra = extra }

let private ev (eventType: string) (fields: (string * JsonNode) list) : JournalEvent =
    let p = JsonObject()
    for (k, v) in fields do p[k] <- v
    { At = "2026-11-23T10:30:00Z"; Type = eventType; Agent = None; Payload = p }

let private txt (s: string) : JsonNode = JsonValue.Create(s)
let private num (n: int) : JsonNode = JsonValue.Create(n)

let private input (runs: Run list) (events: JournalEvent list) : ReportInput =
    { Session = "s1"; Runs = runs; Events = events; BriefLimit = 1500; HandoffLimit = 1200; StepOrder = Map.empty }

/// One run per case the report must show: over budget, degraded, override, escalation.
let private fixture () : ReportInput =
    let over = newRun "implement" 0 |> withMetrics 400 None |> (fun r -> { r with State = Failed; Attempt = 2; Refusals = 2 })
    let degraded =
        newRun "review" 1
        |> withMetrics 300 (Some 200)
        |> withExtra "usage_verified" (txt "unverified")
        |> withExtra "files_check" (txt "skipped")
        |> (fun r -> { r with State = Closed; Tier = Strong; StartTier = Strong; Degraded = true; DegradedTools = [ "ast-grep" ] })
    let overridden =
        newRun "docs" 2
        |> withMetrics 300 (Some 200)
        |> (fun r -> { r with State = Closed; Overrides = [ "codesearch", "index rebuild is running" ] })
    let escalated =
        newRun "fan__impl__0" 3
        |> withMetrics 300 (Some 200)
        |> withExtra "usage_verified" (JsonValue.Create(true))
        |> (fun r ->
            { r with
                State = Dispatched
                Tier = Strong
                Escalations = [ { At = "2026-11-23T10:20:00Z"; From = "simple"; To = "strong"; Refusals = 2 } ] })
    let events =
        [ ev "handoff_rejected" [ "key", txt "implement"; "attempt", num 1 ]
          ev "handoff_rejected" [ "key", txt "implement"; "attempt", num 2 ]
          ev "budget_exceeded" [ "key", txt "implement"; "budget", txt "handoff_tokens"; "actual", num 1350; "limit", num 1200; "action", txt "handoff_refused" ]
          ev "budget_warning" [ "pct", num 72 ]
          ev "budget_exceeded" [ "action", txt "checkpoint_required"; "budget", txt "orchestrator_tokens" ]
          ev "check_overridden" [ "key", txt "docs"; "tool", txt "codesearch"; "reason", txt "index rebuild is running" ]
          ev "human_stop" [ "step", txt "implement"; "reason", txt "escalation used up" ]
          ev "workspace_confirmed" [ "reason", txt "it is ours" ]
          ev "run_opened" [ "key", txt "implement" ] ]
    input [ over; degraded; overridden; escalated ] events

let private lines (text: string) : string list = text.Split('\n') |> Array.toList

let private tableRows (text: string) : string list =
    lines text |> List.filter (fun l -> l.StartsWith("| ") && not (l.StartsWith("| ---")))

[<Fact>]
let ``same input gives the same bytes with LF only`` () =
    let a = render (fixture ())
    let b = render (fixture ())
    Assert.Equal(a, b)
    Assert.DoesNotContain("\r", a)
    Assert.EndsWith("\n", a)

[<Fact>]
let ``run order of the input does not change the output`` () =
    let i = fixture ()
    Assert.Equal(render i, render { i with Runs = List.rev i.Runs })

[<Fact>]
let ``one table row per step plus the header`` () =
    let text = render (fixture ())
    Assert.Equal(5, (tableRows text).Length)

[<Fact>]
let ``over-budget step is named with its budget in the flowchart class, the chart and the table`` () =
    let text = render (fixture ())
    let row = tableRows text |> List.find (fun l -> l.StartsWith("| implement |"))
    Assert.Contains("budget_exceeded handoff_tokens 1350/1200 handoff_refused", row)
    Assert.Contains("class s0_implement budgetOver", text)
    // the refused handoff (1350) still counts in the chart: 400 brief + 1350 handoff
    Assert.Contains("bar [1750, 500, 500, 500]", text)
    Assert.Contains("line [2700, 2700, 2700, 2700]", text)

[<Fact>]
let ``tier, refusals, escalation, degraded tools, overrides, usage and files checks show per step`` () =
    let text = render (fixture ())
    let row (key: string) = tableRows text |> List.find (fun l -> l.StartsWith($"| {key} |"))
    Assert.Contains("| simple | opus | 2 | 2 |", row "implement")
    let review = row "review"
    Assert.Contains("| strong |", review)
    Assert.Contains("ast-grep", review)
    Assert.Contains("| unverified | skipped |", review)
    Assert.Contains("codesearch: index rebuild is running", row "docs")
    let escalated = row "fan__impl__0"
    Assert.Contains("simple->strong after 2 refusal(s)", escalated)
    Assert.Contains("| true |", escalated)

[<Fact>]
let ``every budget event and the session events appear in the events list`` () =
    let text = render (fixture ())
    let section = text.Substring(text.IndexOf("## Events"))
    Assert.Equal(2, lines section |> List.filter (fun l -> l.Contains("`budget_exceeded`")) |> List.length)
    Assert.Contains("`budget_warning`", section)
    Assert.Contains("`check_overridden`", section)
    Assert.Contains("`human_stop`", section)
    Assert.Contains("`workspace_confirmed`", section)
    Assert.DoesNotContain("`run_opened`", section)
    // E9: every refused handoff is listed too
    Assert.Contains("`handoff_rejected`", section)

[<Fact>]
let ``E9 a rejected gate and the aborted run are listed, and the gate row shows its verdict`` () =
    let gate = { newRun "review-security" 0 with State = Closed; Role = "gate"; Agent = "human"; GateOutcome = Some "reject" }
    let events =
        [ ev "gate_rejected" [ "key", txt "review-security"; "gate_id", txt "review-security"; "verdict", txt "reject" ]
          ev "run_aborted" [ "engine_run_id", txt "e1"; "error", txt "rejected at gate review-security"; "key", txt "review-security" ] ]
    let text = render (input [ gate ] events)
    let section = text.Substring(text.IndexOf("## Events"))
    Assert.Contains("`gate_rejected` key=review-security gate_id=review-security verdict=reject", section)
    Assert.Contains("`run_aborted`", section)
    Assert.Contains("| review-security | closed (reject) |", text)
    Assert.Contains("closed #40;reject#41;", text.Substring(0, text.IndexOf("## Tokens")))

[<Fact>]
let ``E10 rows follow the engine execution order, not the opened time`` () =
    // opened in this order (same second, keys sort the wrong way), executed specify, review-spec, plan
    let plan = newRun "plan" 0
    let reviewSpec = { newRun "review-spec" 0 with OpenedAt = plan.OpenedAt }
    let specify = { newRun "specify" 0 with OpenedAt = plan.OpenedAt }
    let order = Map.ofList [ "specify", [ 1 ]; "review-spec", [ 2 ]; "plan", [ 3 ] ]
    let text = render { input [ plan; reviewSpec; specify ] [] with StepOrder = order }
    let rows = lines text |> List.filter (fun l -> l.StartsWith("| ") && not (l.StartsWith("| step")) && not (l.Contains("---")))
    Assert.Equal<string list>([ "specify"; "review-spec"; "plan" ], rows |> List.map (fun l -> (l.Split('|')[1]).Trim()))
    Assert.Contains("s0_specify --> s1_review_spec", text)
    Assert.Contains("s1_review_spec --> s2_plan", text)

[<Fact>]
let ``no prose: outside mermaid fences every line is a heading, a table row or a list item`` () =
    let text = render (fixture ())
    let mutable inFence = false
    for l in lines text do
        if l.StartsWith("```") then
            inFence <- not inFence
        elif not inFence && l <> "" then
            Assert.True(l.StartsWith("#") || l.StartsWith("|") || l.StartsWith("- "), $"prose line: {l}")

[<Fact>]
let ``mermaid node ids are safe and unique, labels carry no raw quote or bracket`` () =
    let tricky = newRun "a\"b[c](d)" 0
    let same1 = newRun "x-y" 1
    let same2 = newRun "x_y" 2
    let text = render (input [ tricky; same1; same2 ] [])
    let nodeLines = lines text |> List.filter (fun l -> l.Contains(":::"))
    Assert.Equal(3, nodeLines.Length)
    let ids = nodeLines |> List.map (fun l -> l.Trim().Split('[')[0])
    for id in ids do
        Assert.Matches("^s\\d+_[A-Za-z0-9_]+$", id)
    Assert.Equal(3, (List.distinct ids).Length)
    let tricklyLine = nodeLines |> List.find (fun l -> l.Contains("#quot;"))
    // between the opening [" and the closing "] there is no raw quote or bracket
    let inner = tricklyLine.Substring(tricklyLine.IndexOf("[\"") + 2, tricklyLine.LastIndexOf("\"]") - tricklyLine.IndexOf("[\"") - 2)
    Assert.DoesNotContain("\"", inner)
    Assert.DoesNotContain("[", inner)
    Assert.DoesNotContain("]", inner)
    Assert.DoesNotContain("(", inner)

[<Fact>]
let ``chart labels never hold a double quote or square bracket`` () =
    let text = render (input [ newRun "a\"b[c]" 0 ] [])
    let xAxis = lines text |> List.find (fun l -> l.TrimStart().StartsWith("x-axis"))
    Assert.Equal("    x-axis [\"a'b(c)\"]", xAxis)

[<Fact>]
let ``a pipe in a cell is escaped`` () =
    let r = newRun "implement" 0 |> (fun r -> { r with Overrides = [ "tool", "a | b" ] })
    let row = tableRows (render (input [ r ] [])) |> List.last
    Assert.Contains("tool: a \\| b", row)

[<Fact>]
let ``no runs still renders every section`` () =
    let text = render (input [] [])
    for heading in [ "## Flow"; "## Tokens"; "## Steps"; "## Events" ] do
        Assert.Contains(heading, text)
    Assert.Contains("- (none)", text)
    Assert.Contains("xychart-beta", text)

[<Fact>]
let ``warn status from the brief size marks the step`` () =
    let r = newRun "implement" 0 |> withMetrics 1100 (Some 100)
    let text = render (input [ r ] [])
    Assert.Contains("class s0_implement budgetWarn", text)
    Assert.Contains("budget warn", text)

[<Fact>]
let ``artifact line warning marks the step as warn`` () =
    let r = newRun "implement" 0 |> withMetrics 100 (Some 100)
    let e = ev "budget_warning" [ "key", txt "implement"; "budget", txt "artifact_lines.code"; "actual", num 450; "limit", num 400; "pct", num 112 ]
    let text = render (input [ r ] [ e ])
    Assert.Equal(Budget.Warn, runBudget (input [ r ] [ e ]) r)
    Assert.Contains("budget_warning artifact_lines.code 450/400 112%", text)

// --- T096: D control-flow events and the batch column ---

[<Fact>]
let ``step_skipped, batch_serialized and batch_test_failed are listed as session events`` () =
    for t in [ "step_skipped"; "batch_serialized"; "card_not_issued"; "batch_test_failed" ] do
        Assert.True(sessionEventTypes.Contains t, t)
    let events =
        [ ev "step_skipped" [ "key", txt "security"; "if_id", txt "security-check"; "reason", txt "condition false" ]
          ev "batch_serialized" [ "key", txt "implement__task__1"; "held_by", txt "T2" ]
          ev "batch_test_failed" [ "key", txt "test"; "attempt", num 1 ] ]
    let text = render (input [ newRun "test" 0 ] events)
    Assert.Contains("`step_skipped` key=security", text)
    Assert.Contains("`batch_serialized` key=implement__task__1", text)
    Assert.Contains("`batch_test_failed` key=test", text)

[<Fact>]
let ``the batch column appears only when a run covers a batch`` () =
    let plain = render (input [ newRun "implement" 0 ] [])
    Assert.DoesNotContain("| batch |", plain)
    let arr = JsonArray()
    arr.Add(JsonValue.Create("T1"))
    arr.Add(JsonValue.Create("T2"))
    let test = newRun "test" 1 |> withExtra "batch" arr
    let text = render (input [ newRun "implement" 0; test ] [])
    Assert.Contains(" batch |", (tableRows text).Head)
    Assert.Contains(tableRows text, fun row -> row.StartsWith("| test |") && row.EndsWith("| T1, T2 |"))
    Assert.Equal("T1, T2", batchText test)

// --- Spec 016 T036: the prior-work check in the report ---

[<Fact>]
let ``T036 report.md shows the candidates each provider returned and the tier of the requirements run`` () =
    let cands = JsonObject()
    cands["fulltext"] <- JsonValue.Create(7)
    let events = [ ev "prior_work_checked" [ "key", txt "specify"; "shown", num 2; "candidates", cands ] ]
    let run = { newRun "specify" 0 with Tier = Strong }
    let text = render (input [ run ] events)
    Assert.Contains("## Prior-work check", text)
    Assert.Contains("- `specify`: 2 hit(s) shown; candidates per provider: fulltext=7, semantic=not configured; requirements run tier: strong", text)
    // no check, no section
    Assert.DoesNotContain("Prior-work check", render (input [ run ] []))

// ---------------------------------------------------------------------------
// Spec 017 FR-021 (T035): review metrics
// ---------------------------------------------------------------------------

let private strArr (xs: string list) : JsonNode = JsonArray(xs |> List.map (fun x -> JsonValue.Create(x) :> JsonNode) |> List.toArray)

let private metricEvents () : JournalEvent list =
    [ ev "handoff_rejected" [ "key", txt "owner-spec"; "attempt", num 1; "reasons", strArr [ "owner_check_refused: the dossier omits 1 id(s): AS-1.2; cover each"; "other reason" ] ]
      ev "handoff_rejected" [ "key", txt "owner-spec"; "attempt", num 2; "reasons", strArr [ "owner_check_refused: dossier.md does not exist; write it"; "open_unknown: AS-2.1, AS-2.2; recall first" ] ]
      ev "handoff_rejected" [ "key", txt "implement-1"; "attempt", num 1; "reasons", strArr [ "files outside the declared set" ] ]
      ev "owner_assessment_stored" [ "gate", txt "tasks"; "run", txt "r1"; "not_met", txt "AS-1.3, AS-1.4"; "unknowns", txt "AS-2.1" ]
      { ev "owner_assessment_stored" [ "gate", txt "tasks"; "run", txt "r2"; "not_met", txt "AS-1.3"; "unknowns", txt "" ] with At = "2026-11-23T11:00:00Z" }
      ev "owner_assessment_stored" [ "gate", txt "final"; "run", txt "r3"; "not_met", txt ""; "unknowns", txt "" ]
      ev "unknown_accepted" [ "id", txt "AS-2.2"; "reason", txt "later" ]
      ev "approve_reason_recorded" [ "gate", txt "tasks"; "not_met", txt "AS-1.3" ]
      ev "check_overridden" [ "tool", txt "x"; "reason", txt "y" ]
      ev "recall_asked" [ "question_hash", txt "h1"; "hit", JsonValue.Create(false) ]
      ev "recall_asked" [ "question_hash", txt "h2"; "hit", JsonValue.Create(true) ] ]

[<Fact>]
let ``T035 the five review metrics are counted from the event log`` () =
    let m = reviewMetrics (metricEvents ())
    Assert.Equal(2, m.KnowledgeCheckRefusals)
    // AS-2.1 and AS-2.2 are open in a refusal, AS-2.1 is in a stored assessment, AS-2.2 was accepted: two distinct ids
    Assert.Equal(2, m.UnknownsFound)
    Assert.Equal(2, m.QuestionsAsked)
    // the latest tasks assessment (r2) has one not met; the final one has none
    Assert.Equal(1, m.ScenariosNotMet)
    Assert.Equal(3, m.HumanOverrides)

[<Fact>]
let ``T035 the report shows the five counts, and no section when all are zero`` () =
    let text = render (input [ newRun "implement__t1" 0 ] (metricEvents ()))
    Assert.Contains("## Review metrics", text)
    for line in
        [ "- Knowledge-check refusals: 2"; "- Unknowns found: 2"; "- Questions asked of the human: 2"; "- Scenarios not met: 1"; "- Human overrides: 3" ] do
        Assert.Contains(line, text)
    let none = render (input [ newRun "implement__t1" 0 ] [])
    Assert.DoesNotContain("## Review metrics", none)
