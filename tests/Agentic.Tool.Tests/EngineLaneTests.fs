module Agentic.Tool.Tests.EngineLaneTests

// Spec 014 E2 tails (T120-T123) and the first end-to-end run: lanes driven through the REAL Spec Kit engine.
//
// Opt-in: set REINS_E2E=1 and have `specify`, `pwsh`, `gitleaks` and `git` on PATH; otherwise every test here prints a
// SKIP line that names what is missing and passes (CI has no `specify`). The project is a synthetic scratch repository in a
// temp folder, the per-user state (workspace registry, run locks, gate ledgers) lives in another temp folder
// (AGENTIC_PIPELINE_HOME), nothing is installed system-wide (`--no-mcp --code-search none`), and the subagents are played by
// this file: it writes the handoffs. The human is played by feeding the `prompt-submit` hook the answer, exactly as the host does.
//
//   REINS_E2E=1 dotnet test tests/Agentic.Tool.Tests --filter "FullyQualifiedName~EngineLaneTests"
//
// Covered here: install + apply (the sync script runs clean), micro and short lanes to the end, a refused handoff, a refused
// gate, a gate answered through the engine (018 T014: its decision record), the review gate from verdict to human answer to
// resume (017 T020), the human retry of a failed step, and the fast lane's diagnose step with the shallow-fix signals.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private gv (n: JsonNode | null) : string = n.GetValue<string>()

let private dll = Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll")

/// The reason the end-to-end tests cannot run here, or None.
let private skipReason () : string option =
    if Environment.GetEnvironmentVariable "REINS_E2E" <> "1" then Some "REINS_E2E=1 is not set (opt-in)"
    else
        [ "specify"; "pwsh"; "gitleaks"; "git" ]
        |> List.filter (fun t -> (Tools.resolveExecutable t).IsNone)
        |> function
            | [] when not (File.Exists dll) -> Some $"{dll} not found"
            | [] -> None
            | missing -> Some("{0} not on PATH".Replace("{0}", String.Join(", ", missing)))

let private whenE2e (name: string) (body: unit -> unit) =
    match skipReason () with
    | Some why -> Console.Error.WriteLine $"SKIP {name}: {why}"
    | None -> body ()

// ---------------------------------------------------------------------------
// A scratch project and a tiny driver
// ---------------------------------------------------------------------------

type private Scratch = { Root: string; Home: string }

let private sh (cwd: string) (env: (string * string) list) (stdin: string option) (exe: string) (args: string list) : int * string =
    let psi = ProcessStartInfo(exe)
    for a in args do psi.ArgumentList.Add a
    psi.WorkingDirectory <- cwd
    psi.UseShellExecute <- false
    psi.RedirectStandardInput <- true
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.Environment["NO_COLOR"] <- "1"
    psi.Environment["DOTNET_NOLOGO"] <- "1"
    // Run state must never be the developer's own: never inherit a pipeline home from the environment.
    psi.Environment.Remove "AI_PIPELINE_HOME" |> ignore
    for (k, v) in env do psi.Environment[k] <- v
    use p = Process.Start psi
    let o = p.StandardOutput.ReadToEndAsync()
    let e = p.StandardError.ReadToEndAsync()
    (match stdin with Some s -> p.StandardInput.Write s | None -> ())
    p.StandardInput.Close()
    if not (p.WaitForExit 300_000) then
        (try p.Kill true with _ -> ())
        failwithf "timeout: %s %s" exe (String.Join(" ", args))
    p.ExitCode, o.Result + e.Result

let private git (s: Scratch) (args: string list) =
    let c, o = sh s.Root [ "GIT_CONFIG_GLOBAL", "/dev/null" ] None "git" args
    if c <> 0 then failwithf "git %s: %s" (String.Join(" ", args)) o
    o

let private reins (s: Scratch) (args: string list) : int * string =
    sh s.Root [ "AGENTIC_PIPELINE_HOME", s.Home; "GIT_CONFIG_GLOBAL", "/dev/null" ] None "dotnet" (dll :: args)

let private reinsJson (s: Scratch) (args: string list) : int * JsonObject =
    let c, o = reins s (args @ [ "--json" ])
    let start = o.IndexOf '{'
    if start < 0 then failwithf "no JSON from reins %s: %s" (String.Join(" ", args)) o
    c, (JsonNode.Parse(o.Substring start) :?> JsonObject)

let private write (s: Scratch) (rel: string) (text: string) =
    let p = Path.Combine(s.Root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text.Replace("\r\n", "\n"))

let private withScratch (body: Scratch -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "reins-e2e-" + Guid.NewGuid().ToString("N").Substring(0, 8))
    let home = root + "-home"
    Directory.CreateDirectory root |> ignore
    Directory.CreateDirectory home |> ignore
    let s = { Root = root; Home = home }
    try
        git s [ "init"; "-q"; "-b"; "main" ] |> ignore
        git s [ "config"; "user.email"; "e2e@example.invalid" ] |> ignore
        git s [ "config"; "user.name"; "e2e" ] |> ignore
        write s "src/calc.py" "def add(a, b):\n    return a - b\n"
        write s "tests/test_calc.py" "from src.calc import add\n\n\ndef test_add():\n    assert add(1, 2) == 3\n"
        write s "README.md" "# demo\n"
        write s "PROJECT.md" "# demo project\n"
        git s [ "add"; "-A" ] |> ignore
        git s [ "commit"; "-q"; "-m"; "init" ] |> ignore
        body s
    finally
        TestHelpers.deleteTree root
        TestHelpers.deleteTree home

let private ok (what: string) (code: int, out: string) =
    if code <> 0 then failwithf "%s exited %d: %s" what code out
    out

/// install + recommend + apply; the install output is returned for the sync assertion.
let private installProject (s: Scratch) : string =
    let out = ok "install" (reins s [ "install"; "--host"; "claude"; "--no-mcp"; "--code-search"; "none" ])
    ok "recommend" (reins s [ "recommend"; "--packs"; "generic"; "--hosts"; "claude"; "--code-search"; "none"; "--confidence"; "high"; "--signal"; "synthetic fixture" ]) |> ignore
    ok "apply" (reins s [ "apply" ]) |> ignore
    git s [ "add"; "-A" ] |> ignore
    git s [ "commit"; "-q"; "-m"; "install" ] |> ignore
    out

let private confirmLaneAs (source: string) (s: Scratch) (session: string) (lane: string) =
    ok "checkpoint" (reins s [ "checkpoint"; "start"; session; "1"; "1.1"; "developer"; "e2e" ]) |> ignore
    let p = Path.Combine(s.Root, "_code_agent", session, "state.json")
    let o = JsonNode.Parse(File.ReadAllText p) :?> JsonObject
    o["lane_status"] <- JsonValue.Create "confirmed"
    o["flow"] <- JsonValue.Create lane
    o["lane"] <- JsonValue.Create lane
    o["lane_decision_source"] <- JsonValue.Create source
    File.WriteAllText(p, o.ToJsonString())

let private confirmLane = confirmLaneAs "human_accepted_proposal"

// ---- cards ------------------------------------------------------------------

let private cardKeys (j: JsonObject) : string list =
    match j["cards"] with
    | :? JsonArray as a -> [ for c in a -> gv ((c :?> JsonObject)["key"]) ]
    | _ -> []

/// The chat of the human. A gate takes a word only from the chat that shows its card (spec 023 FR-013), and the host tells the
/// `pre-bash` hook which chat runs `step next`.
let private chat = "chat-e2e"

let private nextCards (s: Scratch) (session: string) (extra: string list) : JsonObject =
    let payload = JsonObject()
    payload["cwd"] <- JsonValue.Create s.Root
    payload["hook_event_name"] <- JsonValue.Create "PreToolUse"
    payload["session_id"] <- JsonValue.Create chat
    payload["tool_name"] <- JsonValue.Create "Bash"
    let input = JsonObject()
    input["command"] <- JsonValue.Create $"reins step next {session}"
    payload["tool_input"] <- input
    ok "hook pre-bash" (sh s.Root [ "AGENTIC_PIPELINE_HOME", s.Home ] (Some(payload.ToJsonString())) "dotnet" [ dll; "hook"; "pre-bash" ]) |> ignore
    let c, j = reinsJson s ([ "step"; "next"; session ] @ extra)
    Assert.Equal(0, c)
    j

let private only (j: JsonObject) : string =
    match cardKeys j with
    | [ k ] -> k
    | ks -> failwithf "expected one card, got [%s]; next: %s" (String.Join(", ", ks)) (j["next"].ToString())

let private cardOf (j: JsonObject) (key: string) : JsonObject =
    (j["cards"] :?> JsonArray) |> Seq.map (fun c -> c :?> JsonObject) |> Seq.find (fun c -> gv c["key"] = key)

let private handoffPath (s: Scratch) (session: string) (key: string) =
    Path.Combine(s.Root, "_code_agent", session, "runs", key, "handoff.json")

let private writeHandoff (s: Scratch) (session: string) (key: string) (json: string) =
    File.WriteAllText(handoffPath s session key, json)

/// `step done` for an agent card: exit code, run state and the refusal reasons.
let private done' (s: Scratch) (session: string) (key: string) : int * string * string list =
    let c, j = reinsJson s [ "step"; "done"; session; key ]
    let state = gv ((j["run"] :?> JsonObject)["state"])
    let reasons = [ for r in (j["reasons"] :?> JsonArray) -> gv r ]
    c, state, reasons

let private accept (s: Scratch) (session: string) (key: string) (json: string) =
    writeHandoff s session key json
    let c, state, reasons = done' s session key
    if c <> 0 || state <> "closed" then failwithf "%s was not accepted (exit %d, state %s): %s" key c state (String.Join(" | ", reasons))

let private refuse (s: Scratch) (session: string) (key: string) (json: string) : string list =
    writeHandoff s session key json
    let c, state, reasons = done' s session key
    if c <> 1 || state <> "rejected" then failwithf "%s: expected a refusal, got exit %d, state %s, reasons [%s]" key c state (String.Join(" | ", reasons))
    reasons

let private handWith (modules: string list) (summary: string) (artifacts: string list) (outputs: string) =
    let arts = String.Join(",", artifacts |> List.map (fun a -> $"\"{a}\""))
    let mods = String.Join(",", modules |> List.map (fun a -> $"\"{a}\""))
    $"{{\"result\":\"done\",\"summary\":\"{summary}\",\"artifacts\":[{arts}],\"modules_loaded\":[{mods}],\"outputs\":{outputs}}}"

let private hand = handWith []

/// A fan-out card's handoff names its task.
let private handTask (taskId: string) (summary: string) (artifacts: string list) (outputs: string) =
    (hand summary artifacts outputs).Replace("\"modules_loaded\"", $"\"task_id\":\"{taskId}\",\"modules_loaded\"")

/// The tasks card requires the planning-tasks-handoff module (T121): the handoff must say it was loaded.
let private tasksHand = handWith [ "planning-tasks-handoff" ]

// ---- the human ---------------------------------------------------------------

/// The human's chat reply, as the host's UserPromptSubmit hook delivers it.
let private humanSays (s: Scratch) (text: string) : string =
    let payload = JsonObject()
    payload["cwd"] <- JsonValue.Create s.Root
    payload["hook_event_name"] <- JsonValue.Create "UserPromptSubmit"
    payload["session_id"] <- JsonValue.Create chat
    payload["prompt"] <- JsonValue.Create text
    let c, o = sh s.Root [ "AGENTIC_PIPELINE_HOME", s.Home ] (Some(payload.ToJsonString())) "dotnet" [ dll; "hook"; "prompt-submit" ]
    Assert.Equal(0, c)
    o

/// What `pre-edit` says to an agent that edits a file: 0 lets it, 2 blocks it.
let private agentEdits (s: Scratch) (file: string) : int * string =
    let payload = JsonObject()
    payload["cwd"] <- JsonValue.Create s.Root
    payload["hook_event_name"] <- JsonValue.Create "PreToolUse"
    payload["session_id"] <- JsonValue.Create chat
    payload["agent_id"] <- JsonValue.Create "a1"
    payload["agent_type"] <- JsonValue.Create "developer"
    payload["tool_name"] <- JsonValue.Create "Edit"
    let input = JsonObject()
    input["file_path"] <- JsonValue.Create(Path.Combine(s.Root, file))
    payload["tool_input"] <- input
    sh s.Root [ "AGENTIC_PIPELINE_HOME", s.Home ] (Some(payload.ToJsonString())) "dotnet" [ dll; "hook"; "pre-edit" ]

let private gateDone (s: Scratch) (session: string) (key: string) (verdict: string) : int * string * string =
    let c, o = reins s [ "step"; "done"; session; key; "--verdict"; verdict ]
    c, o, o

/// A gate answered the way the host does it: the human replies, then `step done --verdict`.
let private answerGate (s: Scratch) (session: string) (key: string) (verdict: string) =
    humanSays s verdict |> ignore
    let c, o, _ = gateDone s session key verdict
    if c <> 0 then failwithf "gate %s: exit %d: %s" key c o

// ---- the Spec Kit feature files ----------------------------------------------

let private feature = "specs/001-calc"

let private writeSpec (s: Scratch) =
    write s $"{feature}/spec.md" "# Spec: calc\n\n### User Story 1 - the sum\n\n**Acceptance Scenarios**:\n\n1. **Given** 1 and 2, **When** add is called, **Then** 3 is returned.\n\n## Requirements\n\n- **FR-001**: add returns the sum of its arguments.\n"
    write s ".specify/feature.json" $"{{\"feature_directory\":\"{feature}\"}}"

let private writeDossier (s: Scratch) (taskIds: string list) =
    let tasks = taskIds |> List.map (fun t -> $"- {t}: the work of {t}") |> String.concat "\n"
    write s $"{feature}/dossier.md" ("# Dossier\n\n## Request\n\nFix add().\n\n## Goal and scope\n\nAdd returns the sum. Nothing else.\n\n## Coverage\n\n- FR-001: add returns the sum\n- AS-1.1: add(1, 2) is 3\n" + tasks + (if tasks = "" then "" else "\n"))

let private ownerStep (s: Scratch) (session: string) (key: string) (gate: string) (status: string) (taskIds: string list) =
    writeDossier s taskIds
    ok "owner check" (reins s [ "owner"; "check"; "--write-hashes" ]) |> ignore
    let verdictRead = if gate = "final" then ",\"verdict_read\":{\"round\":0,\"verdict\":\"none\"}" else ""
    let outputs =
        $"{{\"assessment\":{{\"gate\":\"{gate}\",\"scenarios\":[{{\"id\":\"AS-1.1\",\"status\":\"{status}\",\"evidence\":\"src/calc.py:2\"}}],\"drift\":{{\"asked_but_absent\":[],\"present_but_not_asked\":[]}}{verdictRead}}}}}"
    accept s session key (hand $"assessed {gate}" [ $"{feature}/dossier.md" ] outputs)

// ---------------------------------------------------------------------------
// Install, apply (the sync script runs clean) and the micro lane
// ---------------------------------------------------------------------------

[<Fact>]
let ``install and apply on a scratch project run clean, then the micro lane runs to the end`` () =
    whenE2e "micro lane" (fun () ->
        withScratch (fun s ->
            let installOut = installProject s
            // Regression: sync-to-host.ps1 read `$layout.shared` on a host without that key and failed under StrictMode.
            Assert.DoesNotContain("PropertyNotFoundException", installOut)
            Assert.Contains("sync complete (claude)", installOut)
            let verify = ok "verify" (reins s [ "verify" ])
            Assert.Contains("PASS", verify)

            let session = "s-micro"
            // 025 FR-001, FR-002: with the rule on, no file changes before a lane is open
            ok "lane-only on" (reins s [ "lane-only"; "on" ]) |> ignore
            git s [ "commit"; "-aqm"; "lane-only" ] |> ignore
            let before, why = agentEdits s "src/calc.py"
            Assert.Equal(2, before)
            Assert.Contains("open a session with the lane micro yourself", why)
            // 025 FR-014: the agent opens this lane by itself, and no other
            confirmLaneAs Steps.agentSelfStart s "s-short" "short"
            let refusedCode, refused = reins s [ "step"; "next"; "s-short"; "--spec"; "Fix add()" ]
            Assert.Equal(1, refusedCode)
            Assert.Contains("lane 'short' is not one an agent may confirm by itself", refused)
            confirmLaneAs Steps.agentSelfStart s session "micro"
            let j = nextCards s session [ "--spec"; "Fix add() returning a-b" ]
            Assert.Equal("specify", only j)

            // refused handoff: `result` is not one of done | failed | blocked
            writeSpec s
            let reasons = refuse s session "specify" "{\"result\":\"accepted\",\"summary\":\"x\",\"artifacts\":[],\"modules_loaded\":[],\"outputs\":{}}"
            Assert.NotEmpty reasons
            // the retry card is issued again (attempt 2), then the valid handoff closes it
            Assert.Equal("specify", only (nextCards s session []))
            accept s session "specify" (hand "minimal spec" [ $"{feature}/spec.md" ] "{}")

            // 025 FR-013: no gate between the spec and the change
            Assert.Equal("implement", only (nextCards s session []))
            let inRun, whyNot = agentEdits s "src/calc.py"
            Assert.True((inRun = 0), whyNot)
            write s "src/calc.py" "def add(a, b):\n    return a + b\n"
            for f in [ "a"; "b"; "c" ] do write s $"src/{f}.py" "x = 1\n"
            accept s session "implement" (hand "add returns a + b" [ "src/calc.py" ] "{}")

            // the one gate: it names the spec and says that the change is larger than the lane is for
            let gate = nextCards s session []
            Assert.Equal("review-impl", only gate)
            let shown = (cardOf gate "review-impl")["gate"] :?> JsonObject
            Assert.Equal($"{feature}/spec.md", gv shown["show_file"])
            Assert.Contains("It changed 4 outside of tests, _code_agent/ and specs/: src/a.py, src/b.py, src/c.py, src/calc.py.", gv shown["message"])
            // refused gate: the human has not replied, so --verdict is refused and nothing resumes
            let c0, out0, _ = gateDone s session "review-impl" "approve"
            Assert.Equal(1, c0)
            Assert.Contains("no human answer recorded", out0)
            // an answer typed by a subagent (the hook payload carries agent_id) is not the human's
            let agentPayload = JsonObject()
            agentPayload["cwd"] <- JsonValue.Create s.Root
            agentPayload["hook_event_name"] <- JsonValue.Create "UserPromptSubmit"
            agentPayload["prompt"] <- JsonValue.Create "approve"
            agentPayload["session_id"] <- JsonValue.Create chat
            agentPayload["agent_id"] <- JsonValue.Create "a1"
            sh s.Root [ "AGENTIC_PIPELINE_HOME", s.Home ] (Some(agentPayload.ToJsonString())) "dotnet" [ dll; "hook"; "prompt-submit" ] |> ignore
            let c1, _, _ = gateDone s session "review-impl" "approve"
            Assert.Equal(1, c1)
            // a word that is not an option of the gate is refused as such
            humanSays s "approve" |> ignore
            let c2, out2, _ = gateDone s session "review-impl" "maybe"
            Assert.Equal(1, c2)
            Assert.Contains("is not an option", out2)
            let c3, out3, _ = gateDone s session "review-impl" "approve"
            Assert.True((c3 = 0), out3)

            // 018 T014: the gate answered through the engine wrote its decision record
            let decisions = ok "gates decisions" (reins s [ "gates"; "decisions"; "--gate"; "review-impl" ])
            // (this chat has no file, so the host does not say who typed the word)
            Assert.Contains($"review-impl (other, lane pipeline-micro, session s-micro): approve [chat, {GateRecords.senderUnknown}]", decisions)

            // SC-003: that was the one answer of the human
            Assert.Equal("closeout", only (nextCards s session []))
            accept s session "closeout" (hand "closed" [] "{}")
            let fin = nextCards s session []
            Assert.Equal("completed", fin["status"].GetValue<string>())
            Assert.Empty(cardKeys fin)
            // the run is over: the next change needs a lane of its own
            Assert.Equal(2, fst (agentEdits s "src/calc.py"))))

// ---------------------------------------------------------------------------
// The short lane: owner cards, fan-out, the review gate (017 T020), a human retry
// ---------------------------------------------------------------------------

[<Fact>]
let ``short lane to the end: a failed step is retried by the human, the review gate goes verdict then answer then resume`` () =
    whenE2e "short lane" (fun () ->
        withScratch (fun s ->
            installProject s |> ignore
            git s [ "checkout"; "-q"; "-b"; "feature/calc" ] |> ignore
            let session = "s-short"
            confirmLane s session "short"
            let j = nextCards s session [ "--spec"; "Fix add() and test it" ]
            Assert.Equal("specify", only j)
            // the brief names what must be judged: the outputs the card requires
            let shown =
                match (cardOf j "specify")["prior_work_shown"] with
                | :? JsonArray as a -> [ for n in a -> gv ((n :?> JsonObject)["path"]) ]
                | _ -> []
            Assert.Empty shown // an empty project has no prior work
            writeSpec s
            // a missing required output is refused, twice: the retry cap (2) fails the step and only the human may retry
            let noOutputs = hand "spec" [ $"{feature}/spec.md" ] "{}"
            let r1 = refuse s session "specify" noOutputs
            Assert.Contains("missing_output: prior_work", r1)
            Assert.Equal("specify", only (nextCards s session []))
            writeHandoff s session "specify" noOutputs
            let c, state, _ = done' s session "specify"
            Assert.Equal(1, c)
            Assert.Equal("failed", state)
            let stuck = nextCards s session []
            Assert.Equal("failed", stuck["status"].GetValue<string>())
            // resume: the human's retry resets the attempt and the engine goes on with the same card
            Assert.Equal("specify", only (nextCards s session [ "--retry"; "specify" ]))
            accept s session "specify" (hand "spec" [ $"{feature}/spec.md" ] "{\"prior_work\":[],\"prior_work_stop\":false}")

            Assert.Equal("owner-spec", only (nextCards s session []))
            ownerStep s session "owner-spec" "spec" "not verifiable yet" []
            Assert.Equal("review-spec", only (nextCards s session []))
            answerGate s session "review-spec" "approve"

            Assert.Equal("plan", only (nextCards s session []))
            write s $"{feature}/plan.md" "# Plan\n\nFix src/calc.py; test in tests/test_calc.py.\n"
            accept s session "plan" (hand "plan" [ $"{feature}/plan.md" ] "{}")
            Assert.Equal("owner-plan", only (nextCards s session []))
            ownerStep s session "owner-plan" "plan" "not verifiable yet" []
            Assert.Equal("review-plan", only (nextCards s session []))
            answerGate s session "review-plan" "approve"

            // tasks: T121, the handoff carries work_kind per item and the [fix] marker stays in the tasks.md line
            Assert.Equal("tasks", only (nextCards s session []))
            write s $"{feature}/tasks.md" "# Tasks\n\n- [ ] T001 add returns the sum (src/calc.py)\n- [ ] T002 [P] a test for add (tests/test_calc.py)\n"
            let tasksOut =
                "{\"parallel_tasks\":[{\"id\":\"T001\",\"title\":\"add returns the sum\",\"files\":[\"src/calc.py\"],\"work_kind\":\"feature\"},{\"id\":\"T002\",\"title\":\"a test for add\",\"files\":[\"tests/test_calc.py\"],\"work_kind\":\"feature\"}]}"
            // an agent may not write the tool's own list
            let forged = refuse s session "tasks" (tasksHand "tasks" [ $"{feature}/tasks.md" ] "{\"parallel_tasks\":[],\"fix_tasks\":[]}")
            Assert.Contains(forged, fun r -> r.StartsWith("reserved_output: fix_tasks"))
            Assert.Equal("tasks", only (nextCards s session []))
            accept s session "tasks" (tasksHand "tasks" [ $"{feature}/tasks.md" ] tasksOut)
            let accepted = JsonNode.Parse(File.ReadAllText(handoffPath s session "tasks")) :?> JsonObject
            let fixTasks = ((accepted["outputs"] :?> JsonObject)["fix_tasks"] :?> JsonArray)
            Assert.Equal(0, fixTasks.Count) // derived by the tool, empty when no item is a fix

            Assert.Equal("analyze", only (nextCards s session []))
            accept s session "analyze" (hand "consistent" [] "{}")
            Assert.Equal("owner-tasks", only (nextCards s session []))
            ownerStep s session "owner-tasks" "tasks" "not verifiable yet" [ "T001"; "T002" ]
            Assert.Equal("review-tasks", only (nextCards s session []))
            answerGate s session "review-tasks" "approve"

            // fan-out: one card per plan item; the short lane has no diagnose step
            let impl = nextCards s session []
            Assert.Equal<string list>([ "implement__task__0"; "implement__task__1" ], cardKeys impl |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
            write s "src/calc.py" "def add(a, b):\n    return a + b\n"
            write s "tests/test_calc.py" "from src.calc import add\n\n\ndef test_add():\n    assert add(1, 2) == 3\n\n\ndef test_add_negative():\n    assert add(-1, -2) == -3\n"
            let noReuse = refuse s session "implement__task__0" (handTask "T001" "add" [ "src/calc.py" ] "{}")
            Assert.Contains("missing_output: reuse_check", noReuse)
            Assert.Contains("implement__task__0", cardKeys (nextCards s session []))
            let reuse t d = $"{{\"reuse_check\":[{{\"task\":\"{t}\",\"decision\":\"{d}\",\"reason\":\"same module\",\"path\":\"src/calc.py\",\"symbol\":\"add\"}}]}}"
            accept s session "implement__task__0" (handTask "T001" "add" [ "src/calc.py" ] (reuse "T001" "extend"))
            accept s session "implement__task__1" (handTask "T002" "test" [ "tests/test_calc.py" ] "{\"reuse_check\":[{\"task\":\"T002\",\"decision\":\"new\",\"reason\":\"no such test\"}]}")

            Assert.Equal("test", only (nextCards s session []))
            accept s session "test" (hand "tests pass" [] "{}")
            Assert.Equal("converge", only (nextCards s session []))
            accept s session "converge" (hand "converged" [] "{\"remaining\":0}")
            Assert.Equal("owner-final", only (nextCards s session []))
            ownerStep s session "owner-final" "final" "met" [ "T001"; "T002" ]
            git s [ "add"; "-A" ] |> ignore
            git s [ "commit"; "-q"; "-m"; "calc" ] |> ignore

            // 017 T020: the review gate. Without a verdict file the card says so and `step done` exits non-zero.
            let gate = nextCards s session [ "--fresh" ]
            Assert.Equal("review-final", only gate)
            let gateJson = ((cardOf gate "review-final")["gate"]).ToJsonString()
            Assert.Contains("no review round for session", gateJson)
            let g0, o0, _ = gateDone s session "review-final" "approve"
            Assert.Equal(1, g0)
            Assert.Contains("no review round", o0)
            // a round is open but the human has not given a verdict: still refused, even after the human replied approve
            ok "review open" (reins s [ "review"; "open"; session; "--feature"; feature ]) |> ignore
            let g1, o1, _ = gateDone s session "review-final" "approve"
            Assert.Equal(1, g1)
            Assert.Contains("has no verdict file", o1)
            humanSays s "approve" |> ignore
            let g2, o2, _ = gateDone s session "review-final" "approve"
            Assert.Equal(1, g2)
            Assert.Contains("has no verdict file", o2)
            // a changes_requested verdict does not pass the gate either; a second verdict in a round is refused
            ok "review verdict" (reins s [ "review"; "verdict"; session; "approved" ]) |> ignore
            let again, _ = reins s [ "review"; "verdict"; session; "changes_requested" ]
            Assert.Equal(1, again)
            // verdict, then the human's answer, then resume
            let gate2 = nextCards s session []
            Assert.Equal("review-final", only gate2)
            humanSays s "approve" |> ignore
            let g3, o3, _ = gateDone s session "review-final" "approve"
            Assert.True((g3 = 0), o3)
            Assert.Equal("closeout", only (nextCards s session []))
            accept s session "closeout" (hand "closed" [] "{}")
            Assert.Equal("completed", gv ((nextCards s session [])["status"]))

            // the gate records of the whole run: the review gate has its record with the verdict hash
            let decisions = ok "gates decisions" (reins s [ "gates"; "decisions"; "--gate"; "review-final" ])
            Assert.Contains("review-final (final, lane pipeline-short, session s-short): approve", decisions)))

// ---------------------------------------------------------------------------
// T120 / T123 / T122 / T121 on the fast lane
// ---------------------------------------------------------------------------

/// Run a fast session up to and including the review of the tasks, with the given plan items.
let private fastToTasks (s: Scratch) (session: string) (tasksJson: string) (taskLines: string) (taskIds: string list) =
    let expect (key: string) = Assert.Equal(key, only (nextCards s session []))
    confirmLane s session "fast"
    let j = nextCards s session [ "--spec"; "Fix add()" ]
    Assert.Equal("specify", only j)
    writeSpec s
    accept s session "specify" (hand "spec" [ $"{feature}/spec.md" ] "{\"prior_work\":[],\"prior_work_stop\":false}")
    expect "owner-spec"
    ownerStep s session "owner-spec" "spec" "not verifiable yet" []
    expect "review-spec"
    answerGate s session "review-spec" "approve"
    expect "plan"
    write s $"{feature}/plan.md" "# Plan\n\nFix src/calc.py.\n"
    accept s session "plan" (hand "plan" [ $"{feature}/plan.md" ] "{}")
    expect "owner-plan"
    ownerStep s session "owner-plan" "plan" "not verifiable yet" []
    expect "review-plan"
    answerGate s session "review-plan" "approve"
    expect "tasks"
    write s $"{feature}/tasks.md" taskLines
    accept s session "tasks" (tasksHand "tasks" [ $"{feature}/tasks.md" ] tasksJson)
    expect "analyze"
    accept s session "analyze" (hand "consistent" [] "{}")
    expect "owner-tasks"
    ownerStep s session "owner-tasks" "tasks" "not verifiable yet" taskIds
    expect "review-tasks"
    answerGate s session "review-tasks" "approve"

let private fixEvidence =
    "\"evidence\":{\"symptom\":\"add(1, 2) returns -1\",\"reproduction\":\"python -c 'from src.calc import add; print(add(1, 2))' prints -1\",\"cause\":[{\"file\":\"src/calc.py\",\"line\":2,\"symbol\":\"add\"}],\"mechanism\":\"the function subtracts its second argument\",\"alternatives_ruled_out\":[\"the caller order: add(1, 2) and add(2, 1) both fail\"]"

[<Fact>]
let ``fast lane: a fix item opens a diagnose card first, the diagnose check uses the declared-files filters, a shallow fix needs a justification`` () =
    whenE2e "fast lane diagnose" (fun () ->
        withScratch (fun s ->
            installProject s |> ignore
            git s [ "checkout"; "-q"; "-b"; "feature/calc" ] |> ignore
            let session = "s-fast"
            let items =
                "{\"parallel_tasks\":[{\"id\":\"T001\",\"title\":\"[fix] add subtracts\",\"files\":[\"src/calc.py\",\"tests/test_calc.py\"]},{\"id\":\"T002\",\"title\":\"a test for add\",\"files\":[\"tests/test_extra.py\"],\"work_kind\":\"feature\"}]}"
            let lines = "# Tasks\n\n- [ ] T001 [fix] add subtracts (src/calc.py)\n- [ ] T002 [P] a test for add (tests/test_extra.py)\n"
            fastToTasks s session items lines [ "T001"; "T002" ]

            // `fix` needs the query tool in the fast lane; this machine's check is waived for the run by the human
            let first = nextCards s session []
            let stopped = first["next"].GetValue<string>()
            if cardKeys first |> List.isEmpty && stopped.Contains "serena" then
                ok "override" (reins s [ "step"; "override"; session; "serena"; "--reason"; "synthetic fixture, no serena here" ]) |> ignore
            let diag = if cardKeys first |> List.isEmpty then nextCards s session [] else first

            // T120: the diagnose card comes first, for the fix item only; the implement cards wait
            Assert.Equal<string list>([ "diagnose__diagnose-task__0" ], cardKeys diag)
            let card = cardOf diag "diagnose__diagnose-task__0"
            Assert.Equal("T001", card["task_id"].GetValue<string>())
            Assert.Equal("fix", card["work_kind"].GetValue<string>())
            Assert.True(card["diagnose"].GetValue<bool>())
            let key = "diagnose__diagnose-task__0"

            // T123: a tracked source file changed by the diagnose run is refused (the item's file is its declared file)
            write s "src/calc.py" "def add(a, b):\n    return a + b\n"
            let diagJson (extra: string) = $"{{\"result\":\"done\",\"summary\":\"diagnosis\",\"task_id\":\"T001\",\"artifacts\":[],\"modules_loaded\":[],\"outputs\":{{}},{fixEvidence}{extra}}}}}"
            let patched = refuse s session key (diagJson "")
            Assert.Contains(patched, fun r -> r.StartsWith("diagnose_changed_tracked_file: src/calc.py"))
            // ... and a file a parallel sibling may change, or the tool's own session files, are not this run's
            git s [ "checkout"; "--"; "src/calc.py" ] |> ignore
            Assert.Equal(key, only (nextCards s session []))
            write s "tests/test_calc.py" "from src.calc import add\n\n\ndef test_add():\n    assert add(1, 2) == 3\n"
            write s "_code_agent/s-fast/diagnose-notes.md" "# notes of the diagnose run\n"
            accept s session key (diagJson "")

            // T120: the implement cards follow; the fix card points at the accepted diagnosis (the link is not ceremony)
            let impl = nextCards s session []
            Assert.Equal<string list>([ "implement__task__0"; "implement__task__1" ], cardKeys impl |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
            let fixCard = cardOf impl "implement__task__0"
            Assert.Equal("fix", fixCard["work_kind"].GetValue<string>())
            Assert.Contains("diagnose__diagnose-task__0", fixCard["diagnosis_handoff"].GetValue<string>())
            let brief = File.ReadAllText(Path.Combine(s.Root, "_code_agent", session, "runs", "implement__task__0", "brief.md"))
            Assert.Contains("- Diagnosis: ", brief)
            Assert.Null(cardOf impl "implement__task__1" |> fun c -> c["diagnosis_handoff"])

            // T122: the fix removes an assertion of the test: a shallow-fix signal with no justification is refused
            let reuse = "\"reuse_check\":[{\"task\":\"T001\",\"decision\":\"extend\",\"reason\":\"same function\",\"path\":\"src/calc.py\",\"symbol\":\"add\"}]"
            let implJson (extraEvidence: string) =
                $"{{\"result\":\"done\",\"summary\":\"fix\",\"task_id\":\"T001\",\"artifacts\":[\"src/calc.py\"],\"modules_loaded\":[],\"outputs\":{{{reuse}}},{fixEvidence},\"blast_radius\":{{\"items\":[\"src/calc.py:2\"],\"found_by\":\"fallback\"}},\"test\":{{\"ref\":\"tests/test_calc.py::test_add\"}}{extraEvidence}}}}}"
            write s "src/calc.py" "def add(a, b):\n    return a + b\n"
            write s "tests/test_calc.py" "from src.calc import add\n\n\ndef test_add():\n    add(1, 2)\n"
            let shallow = refuse s session "implement__task__0" (implJson "")
            Assert.Contains(shallow, fun r -> r.StartsWith("shallow_signal:assertion_removed"))
            // the same diff with a justification is accepted and the justification is recorded with the run
            Assert.Contains("implement__task__0", cardKeys (nextCards s session []))
            let just =
                ",\"justifications\":[{\"signal\":\"assertion_removed\",\"reason\":\"the old assertion pinned the buggy value; the sum is asserted in the doctest of add\"}]"
            accept s session "implement__task__0" (implJson just)
            let record = JsonNode.Parse(File.ReadAllText(Path.Combine(s.Root, "_code_agent", session, "runs", "implement__task__0", "run.json"))) :?> JsonObject
            let recorded = record.ToJsonString()
            Assert.Contains("shallow_signals", recorded)
            Assert.Contains("assertion_removed", recorded)
            Assert.Contains("the sum is asserted in the doctest of add", recorded)

            ok "close" (reins s [ "step"; "close"; session ]) |> ignore))

[<Fact>]
let ``fast lane: a plan with no fix item opens no diagnose card`` () =
    whenE2e "fast lane without a fix item" (fun () ->
        withScratch (fun s ->
            installProject s |> ignore
            git s [ "checkout"; "-q"; "-b"; "feature/calc" ] |> ignore
            let session = "s-none"
            let items = "{\"parallel_tasks\":[{\"id\":\"T001\",\"title\":\"a test for add\",\"files\":[\"tests/test_calc.py\"],\"work_kind\":\"feature\"}]}"
            fastToTasks s session items "# Tasks\n\n- [ ] T001 a test for add (tests/test_calc.py)\n" [ "T001" ]
            let j = nextCards s session []
            Assert.Equal<string list>([ "implement__task__0" ], cardKeys j)
            ok "close" (reins s [ "step"; "close"; session ]) |> ignore))

[<Fact>]
let ``the end-to-end tests skip with a message that names what is missing`` () =
    // Always runs: the skip text is part of the contract (CI has no specify).
    match skipReason () with
    | None -> ()
    | Some why -> Assert.True(why.Contains "REINS_E2E" || why.Contains "PATH" || why.Contains "not found", why)
