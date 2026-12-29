module Agentic.Tool.Tests.GateAttestTests

// Increment D, fourth fix round (D4): human-attested gate verdicts through the UserPromptSubmit hook, and the Bash
// guard (PreToolUse) against a process forging the human's answer.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private ab = [ "approve"; "reject" ]

let private withTemp (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-attest-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root finally try Directory.Delete(root, true) with _ -> ()

let private t0 = DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc)
let private iso (d: DateTime) = d.ToString("o")

let private openGate (gate: string) (at: DateTime) : RunGuard.OpenGate = { Gate = gate; Options = ab; IssuedAt = iso at; Chat = Some "c" }

let private lockWith (attest: string) (opens: RunGuard.OpenGate list) (ledger: (string * string) list) : RunGuard.RunLock =
    { ProjectRoot = "/p"; Session = "s1"; RunId = "r1"; WorkflowId = "pipeline-micro"; Status = "locked"; Reason = None; Hash = "h"
      Gates = [ "review-spec"; "review-impl" ]; Conditions = []
      Ledger = ledger |> List.map (fun (g, v) -> { Gate = g; Verdict = v; At = "t"; Source = "human-attested" })
      CreatedAt = "t"; Attest = attest; GateWords = []; OpenGates = opens; AllowlistOwner = None; OtherCode = None }

let private answer (gate: string) (verdict: string) (at: DateTime) : RunGuard.Attestation =
    { RunId = "r1"; Gate = gate; Verdict = verdict; At = iso at; PromptHash = "x"; Chat = Some "c"; From = None }

let private target (session: string) (gate: string) (words: (string * string list) list) : RunGuard.OpenTarget =
    { Session = session; RunId = "r-" + session; Open = openGate gate t0; Words = words; Pending = None; Bare = false }

let private ukrainian =
    RunGuard.gateWordsOf (Some(JsonNode.Parse("""{"orchestration":{"gate_words":{"approve":["так","Схвалюю","looks good"],"reject":"ні"}}}""").AsObject()))

let private now1 = t0.AddMinutes 5.0

// ---------------------------------------------------------------------------
// P3: the exact-answer grammar (pure, table-driven)
// ---------------------------------------------------------------------------

/// (message, expected option) for gate review-final of session 20261126-x, options approve | reject, no gate_words.
let exactTable : (string * string option) list =
    [ // counts: a bare option word or built-in alias, any case, trailing . or !, with the gate id and/or the session
      "approve", Some "approve"
      "Approve.", Some "approve"
      "APPROVE!", Some "approve"
      "  approve  ", Some "approve"
      "approve!!", Some "approve"
      "approve review-final", Some "approve"
      "review-final approve", Some "approve"
      "20261126-x review-final approve", Some "approve"
      "approve 20261126-x", Some "approve"
      "Approved!", Some "approve"
      "LGTM", Some "approve"
      "yes", Some "approve"
      "ok", Some "approve"
      "OK.", Some "approve"
      "так", Some "approve"
      "Так!", Some "approve"
      "схвалюю", Some "approve"
      "reject", Some "reject"
      "Rejected.", Some "reject"
      "no", Some "reject"
      "ні", Some "reject"
      "відхиляю", Some "reject"
      "reject review-final", Some "reject"
      // records nothing: negations, questions, sentences, quotes, logs, two options, other names
      "don't approve yet, I have questions about the spec", None
      "wait - do NOT approve this, reject it", None
      "ні, не так", None
      "not ok", None
      "what does \"approve\" do here?", None
      "please wait, I will approve tomorrow", None
      "step approve: ok", None
      "[ci] step approve: ok\n[ci] done", None
      "approve-ish, mostly", None
      "approve_now", None
      "ap​prove", None
      "approve?", None
      "\"approve\"", None
      "'approve'", None
      "approve, review-final", None
      "approve or reject", None
      "approve reject", None
      "yes no", None
      "looks good, approve", None
      "approve approve", None
      "approve review-final review-final", None
      "sorry, late: approve review-spec", None
      "approve review-spec", None
      "g1 approve", None
      "approve the dependabot PR please", None
      "", None
      ".", None ]

[<Fact>]
let ``P3 exact answers: only a bare option word or alias with the gate id or session counts`` () =
    for (msg, want) in exactTable do
        let got = RunGuard.exactAnswer ab [] "review-final" "20261126-x" msg |> Option.map fst
        Assert.True((got = want), $"message {msg}: expected {want}, got {got}")
    // `named` says whether the gate or session was given
    Assert.Equal(Some("approve", false), RunGuard.exactAnswer ab [] "review-final" "s" "approve")
    Assert.Equal(Some("approve", true), RunGuard.exactAnswer ab [] "review-final" "s" "approve review-final")

[<Fact>]
let ``P3 aliases: built-in only for approve and reject gates; gate_words are exact words or phrases`` () =
    Assert.Equal<(string * string list) list>([ "approve", [ "так"; "схвалюю"; "looks good" ]; "reject", [ "ні" ] ], ukrainian)
    let fx (opts: string list) words msg = RunGuard.exactAnswer opts words "g" "s" msg |> Option.map fst
    // a gate with other options: only the option word itself (no yes/ok)
    let ms = [ "merge"; "hold" ]
    Assert.Equal(Some "merge", fx ms [] "merge")
    Assert.Equal(None, fx ms [] "yes")
    Assert.Equal(None, fx ms [] "approve")
    // gate_words add more, exact too (multi-word phrase, NFC/NFD, any case)
    Assert.Equal(Some "approve", fx ab ukrainian "looks good")
    Assert.Equal(Some "approve", fx ab ukrainian "Looks   Good.")
    Assert.Equal(None, fx ab ukrainian "it looks good to me")
    Assert.Equal(Some "approve", fx ab ukrainian "СХВАЛЮЮ")
    Assert.Equal(None, fx ab ukrainian "так чи ні")
    Assert.Equal(None, fx ab ukrainian "такий собі план")
    let cafe = [ "approve", [ "café ok".Normalize(NormalizationForm.FormD) ] ]
    Assert.Equal(Some "approve", fx ab cafe "Café OK")
    // an alias that names two options answers nothing
    Assert.Equal(None, fx ab [ "reject", [ "ok" ] ] "ok")
    Assert.Equal(Some "hold", fx ms [ "hold", [ "ні" ] ] "ні")

// ---------------------------------------------------------------------------
// P3: the hook's decision (pure)
// ---------------------------------------------------------------------------

[<Fact>]
let ``P3 one open gate: an exact answer is recorded; anything else records nothing and says so`` () =
    let t = target "s1" "review-spec" []
    let o = RunGuard.decidePrompt [ t ] (Some "c") now1 "approve"
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ t, "approve" ], o.Records)
    Assert.Equal<string list>([ "reins: recorded your answer: approve for review-spec" ], o.Lines)
    // U1/U2: exactly one line per gate, never "recorded" beside "nothing recorded"
    let n = RunGuard.decidePrompt [ t ] (Some "c") now1 "what does the spec say about errors?"
    Assert.Empty(n.Records)
    Assert.Equal<string list>([ "reins: open gate: review-spec — nothing recorded from this message; reply with just: approve | reject" ], n.Lines)
    Assert.Empty((RunGuard.decidePrompt [] (Some "c") now1 "approve").Lines)
    // honest, and no answer of this gate: the human learns how to put it off
    let u = RunGuard.decidePrompt [ t ] (Some "c") now1 "unread, tomorrow"
    Assert.Empty(u.Records)
    Assert.Contains(u.Lines, fun l -> l.Contains "a gate has no unread" && l.Contains "reins queue later NAME")
    // X4: naming another gate records nothing for the open one, and the card says which gate is open
    let x4 = RunGuard.decidePrompt [ t ] (Some "c") now1 "approve review-impl"
    Assert.Empty(x4.Records)
    Assert.Contains("open gate: review-spec — nothing recorded", x4.Lines.Head)
    let other = RunGuard.decidePrompt [ t ] (Some "c") now1 "g1 approve"
    Assert.Empty(other.Records)

[<Fact>]
let ``P3 withdrawal: a later message that is not an exact answer withdraws the pending one`` () =
    let pending = { answer "review-spec" "approve" (t0.AddMinutes 1.0) with RunId = "r-s1" }
    let t = { target "s1" "review-spec" [] with Pending = Some pending }
    let w = RunGuard.decidePrompt [ t ] (Some "c") now1 "wait - do NOT approve this, reject it"
    Assert.Empty(w.Records)
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ t, "approve" ], w.Withdrawals)
    Assert.Equal<string list>([ "reins: open gate: review-spec — your earlier answer (approve) was withdrawn; reply with just: approve | reject" ], w.Lines)
    // a later exact answer replaces the earlier one (no withdrawal)
    let r = RunGuard.decidePrompt [ t ] (Some "c") now1 "reject"
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ t, "reject" ], r.Records)
    Assert.Empty(r.Withdrawals)
    // while the agent may ask something else, a yes is no answer here
    let bare = { t with Words = ukrainian; Bare = true; Open = { t.Open with Chat = Some "chat-a" }; Pending = None }
    for text, verdicts in [ "yes", []; "ok", []; "Схвалюю", []; "no", []; "approve", [ "approve" ]; "Approve!", [ "approve" ]; "review-spec reject", [ "reject" ] ] do
        let o = RunGuard.decidePrompt [ bare ] (Some "chat-a") now1 text
        Assert.Equal<string * string list>((text, verdicts), (text, List.map snd o.Records))
    // a message from another chat does not withdraw this chat's answer
    let fromA = { t with Open = { t.Open with Chat = Some "chat-a" }; Pending = Some { pending with Chat = Some "chat-a" } }
    Assert.Empty((RunGuard.decidePrompt [ fromA ] (Some "chat-b") now1 "unrelated question").Withdrawals)
    Assert.NotEmpty((RunGuard.decidePrompt [ fromA ] (Some "chat-a") now1 "unrelated question").Withdrawals)
    // the withdrawal record makes the gate unanswered again
    let l = lockWith RunGuard.attestHook [ openGate "review-spec" t0 ] []
    let ok = answer "review-spec" "approve" (t0.AddSeconds 5.0)
    let gone = answer "review-spec" "" (t0.AddSeconds 9.0)
    Assert.Equal(None, RunGuard.attestationFor l [ ok; gone ] "review-spec")
    Assert.Equal(Some gone, RunGuard.latestAnswer l [ ok; gone ] "review-spec")
    Assert.Equal(Some "reject", RunGuard.attestationFor l [ ok; gone; answer "review-spec" "reject" (t0.AddSeconds 12.0) ] "review-spec" |> Option.map (fun a -> a.Verdict))

[<Fact>]
let ``P3 several open gates: a bare answer only for the one card of the last 24 hours; older ones by name`` () =
    let fresh = { target "20261126-b" "review-impl" [] with Open = openGate "review-impl" (now1.AddMinutes -2.0) }
    let old = { target "20261120-a" "review-spec" [] with Open = openGate "review-spec" (now1.AddDays -3.0) }
    // U3: the abandoned old gate does not make a bare answer ambiguous
    let o = RunGuard.decidePrompt [ old; fresh ] (Some "c") now1 "approve"
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ fresh, "approve" ], o.Records)
    Assert.Contains("reins: recorded your answer: approve for review-impl (session 20261126-b, card issued 2 min ago)", o.Lines)
    Assert.Contains("reins: older open gates, answered only by name (e.g. \"20261120-a review-spec approve\"): review-spec (session 20261120-a, 3 d)", o.Lines)
    // the old gate answered by name
    let byName = RunGuard.decidePrompt [ old; fresh ] (Some "c") now1 "20261120-a review-spec reject"
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ old, "reject" ], byName.Records)
    // only an old gate open: a bare answer records nothing and says how to name it
    let onlyOld = RunGuard.decidePrompt [ old ] (Some "c") now1 "approve"
    Assert.Empty(onlyOld.Records)
    Assert.Contains("no gate card from the last 24 hours", String.Join("\n", onlyOld.Lines))
    // two recent gates: ambiguous, named answers decide
    let fresh2 = { target "20261126-c" "review-spec" [] with Open = openGate "review-spec" (now1.AddMinutes -1.0) }
    let amb = RunGuard.decidePrompt [ fresh; fresh2 ] (Some "c") now1 "approve"
    Assert.Empty(amb.Records)
    Assert.Contains("several gates opened in the last 24 hours; nothing was recorded", String.Join("\n", amb.Lines))
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ fresh2, "approve" ], (RunGuard.decidePrompt [ fresh; fresh2 ] (Some "c") now1 "review-spec approve").Records)
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ fresh, "reject" ], (RunGuard.decidePrompt [ fresh; fresh2 ] (Some "c") now1 "20261126-b reject").Records)

[<Fact>]
let ``P3 chat binding: a gate bound to one chat is not answered from another`` () =
    let bound = { target "s1" "review-spec" [] with Open = { openGate "review-spec" t0 with Chat = Some "chat-a" } }
    let x5 = RunGuard.decidePrompt [ bound ] (Some "another-chat") now1 "approve"
    Assert.Empty(x5.Records)
    let line = Assert.Single x5.Lines
    // and the way out, when the human means this chat
    for part in [ "waits for an answer in the chat that runs that session; nothing recorded from this message"; "To answer here, let the agent run, with its Bash tool: reins step next s1, and reply after it" ] do Assert.Contains(part, line)
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ bound, "approve" ], (RunGuard.decidePrompt [ bound ] (Some "chat-a") now1 "approve").Records)
    // step done takes only the bound chat's answer
    let l = lockWith RunGuard.attestHook [ { openGate "review-spec" t0 with Chat = Some "chat-a" } ] []
    let fromB = { answer "review-spec" "approve" (t0.AddSeconds 5.0) with Chat = Some "chat-b" }
    let fromA = { answer "review-spec" "approve" (t0.AddSeconds 6.0) with Chat = Some "chat-a" }
    Assert.Equal(None, RunGuard.attestationFor l [ fromB ] "review-spec")
    Assert.Equal(Some fromA, RunGuard.attestationFor l [ fromB; fromA ] "review-spec")

[<Fact>]
let ``023 FR-013 a gate that no chat has shown takes no answer from a chat, and one line says how to answer it`` () =
    let unbound = { target "s1" "review-spec" [] with Open = { openGate "review-spec" t0 with Chat = None } }
    for chat in [ Some "chat-a"; None ] do
        for text in [ "approve"; "s1 review-spec approve"; "what is next?" ] do
            let o = RunGuard.decidePrompt [ unbound ] chat now1 text
            Assert.Empty o.Records
            let line = Assert.Single o.Lines
            for part in [ "gate review-spec (session s1) was not shown in a chat yet; nothing recorded from this message"; "let its agent run, with its Bash tool: reins step next s1, and reply after it"; "reins step done s1 review-spec --verdict V --sign (V: approve or reject)" ] do Assert.Contains(part, line)
    // it does not stand in the way of a gate that this chat shows
    let mine = { target "s2" "review-impl" [] with Open = { openGate "review-impl" t0 with Chat = Some "chat-a" } }
    Assert.Equal<(RunGuard.OpenTarget * string) list>([ mine, "approve" ], (RunGuard.decidePrompt [ unbound; mine ] (Some "chat-a") now1 "approve").Records)
    // an answer an earlier build recorded for such a gate does not count, also not once a chat has shown the gate
    let early = { answer "review-spec" "approve" (t0.AddSeconds 5.0) with Chat = Some "chat-a" }
    let lockAt (chat: string option) (at: DateTime) = lockWith RunGuard.attestHook [ { openGate "review-spec" at with Chat = chat } ] []
    Assert.Equal(None, RunGuard.attestationFor (lockAt None t0) [ early ] "review-spec")
    Assert.Equal(None, RunGuard.attestationFor (lockAt (Some "chat-a") (t0.AddMinutes 1.0)) [ early ] "review-spec")

// ---------------------------------------------------------------------------
// step done acceptance (pure)
// ---------------------------------------------------------------------------

[<Fact>]
let ``a verdict is accepted only with the human's later answer of the same option`` () =
    let l = lockWith RunGuard.attestHook [ openGate "review-spec" t0 ] []
    let answers (xs: RunGuard.Attestation list) = fun () -> xs
    // no answer: refused
    Assert.Equal(Error None, Steps.verdictSource (Some l) None (answers []) "review-spec" "approve")
    // an answer given before the card was issued (an older card of the same gate) does not count
    Assert.Equal(Error None, Steps.verdictSource (Some l) None (answers [ answer "review-spec" "approve" (t0.AddSeconds -1.0) ]) "review-spec" "approve")
    // same instant is not later
    Assert.Equal(Error None, Steps.verdictSource (Some l) None (answers [ answer "review-spec" "approve" t0 ]) "review-spec" "approve")
    // another run's or another gate's answer does not count
    Assert.Equal(Error None, Steps.verdictSource (Some l) None (answers [ { answer "review-spec" "approve" (t0.AddSeconds 5.0) with RunId = "r0" } ]) "review-spec" "approve")
    Assert.Equal(Error None, Steps.verdictSource (Some l) None (answers [ answer "review-impl" "approve" (t0.AddSeconds 5.0) ]) "review-spec" "approve")
    // a matching later answer: accepted, human-attested
    let ok = answer "review-spec" "approve" (t0.AddMilliseconds 30.0)
    Assert.Equal(Ok "human-attested", Steps.verdictSource (Some l) None (answers [ ok ]) "review-spec" "approve")
    // the wrong verdict is refused and names the human's answer
    match Steps.verdictSource (Some l) None (answers [ ok ]) "review-spec" "reject" with
    | Error(Some a) ->
        Assert.Equal("approve", a.Verdict)
        Assert.Contains("is 'approve', not 'reject'", Steps.unattestedMessage "s1" "review-spec" ab "reject" (Some a))
    | other -> failwithf "expected the wrong verdict refused, got %A" other
    Assert.Equal(
        "no human answer recorded for gate review-spec; the human must reply approve | reject in the chat that ran step next last. To answer in this chat, run with its Bash tool: reins step next s1, and the human replies after it",
        Steps.unattestedMessage "s1" "review-spec" ab "approve" None)
    // the latest answer wins (the human changed their mind)
    let later = answer "review-spec" "reject" (t0.AddSeconds 9.0)
    Assert.Equal(Ok "human-attested", Steps.verdictSource (Some l) None (answers [ ok; later ]) "review-spec" "reject")
    Assert.True(Result.isError (Steps.verdictSource (Some l) None (answers [ ok; later ]) "review-spec" "approve"))
    // a gate whose card was never issued has nothing to attest
    Assert.Equal(Error None, Steps.verdictSource (Some l) None (answers [ answer "review-impl" "approve" (t0.AddSeconds 5.0) ]) "review-impl" "approve")

[<Fact>]
let ``an answer is consumed once: the ledger closes the gate and a repeat needs none`` () =
    let l = lockWith RunGuard.attestHook [ openGate "review-spec" t0 ] []
    let ok = answer "review-spec" "approve" (t0.AddSeconds 1.0)
    Assert.Equal<RunGuard.OpenGate list>([ openGate "review-spec" t0 ], RunGuard.openGatesOf l)
    // what step done writes: the ledger entry and the open gate removed
    let after = { l with Ledger = [ { Gate = "review-spec"; Verdict = "approve"; At = "t"; Source = "human-attested" } ]; OpenGates = [] }
    Assert.Empty(RunGuard.openGatesOf after)
    Assert.Equal(None, RunGuard.attestationFor after [ ok ] "review-spec")
    // the repeat of the same verdict stays idempotent (the ledger holds it), a different one is refused elsewhere
    Assert.Equal(Ok "step done", Steps.verdictSource (Some after) (Some "approve") (fun () -> []) "review-spec" "approve")
    // a gate with a ledger verdict is no longer open even if the lock still lists it
    Assert.Empty(RunGuard.openGatesOf { l with Ledger = after.Ledger })

[<Fact>]
let ``a host without the hook records unattested; a legacy run keeps step done`` () =
    let l = lockWith RunGuard.attestNone [ openGate "review-spec" t0 ] []
    Assert.Equal(Ok "unattested", Steps.verdictSource (Some l) None (fun () -> []) "review-spec" "approve")
    Assert.Equal(Ok "step done", Steps.verdictSource None None (fun () -> []) "review-spec" "approve")
    // verify: one WARN per lane host that cannot attest
    let claude = HostAdapters.adapterFor "claude"
    let copilot = HostAdapters.adapterFor "copilot"
    Assert.Empty(Verify.attestFinding (Ok claude) true)
    let w1 = Assert.Single(Verify.attestFinding (Ok claude) false)
    Assert.Equal(Verify.Warn, w1.Severity)
    Assert.StartsWith("gate verdicts are not human-attested on host claude", w1.Message)
    let w2 = Assert.Single(Verify.attestFinding (Ok copilot) true)
    Assert.StartsWith("gate verdicts are not human-attested on host copilot", w2.Message)
    Assert.Empty(Verify.attestFinding (Error "no lane host") false)

[<Fact>]
let ``the attest mode follows the host and the installed prompt hook`` () =
    withTemp (fun root ->
        Assert.False(Settings.promptHookInstalled root)
        Assert.Equal(RunGuard.attestNone, Steps.attestModeFor root "claude")
        Assert.True(Settings.applyClaudeHooks root (Settings.ourHookSpecs "^(Edit)$"))
        Assert.True(Settings.promptHookInstalled root)
        Assert.Equal(RunGuard.attestHook, Steps.attestModeFor root "claude")
        Assert.Equal(RunGuard.attestNone, Steps.attestModeFor root "copilot")
        // P2: both hooks installed: a claude run may start; a missing pre-bash hook refuses it (other hosts: fine)
        Assert.Empty(Settings.attestHooksMissing root)
        Assert.Equal(None, Steps.hooksRefusal root "claude")
        Assert.True(Settings.applyClaudeHooks root (Settings.ourHookSpecs "^(Edit)$" |> List.filter (fun (_, m, _) -> m <> Some "Bash")))
        Assert.Equal<string list>([ "PreToolUse Bash → reins hook pre-bash" ], Settings.attestHooksMissing root)
        Assert.Contains("the human runs `reins apply` in a terminal to reinstall the hooks", (Steps.hooksRefusal root "claude").Value)
        Assert.Equal(None, Steps.hooksRefusal root "copilot")
        // X9: a claude run whose lock is not pinned attest: hook is refused
        Assert.Contains("started without gate attestation", (Steps.attestRefusal "claude" (lockWith RunGuard.attestNone [] []) "s1").Value)
        Assert.Equal(None, Steps.attestRefusal "claude" (lockWith RunGuard.attestHook [] []) "s1")
        Assert.Equal(None, Steps.attestRefusal "copilot" (lockWith RunGuard.attestNone [] []) "s1")
        // a user hook with another command does not count
        File.WriteAllText(Path.Combine(root, ".claude", "settings.json"), """{"hooks":{"UserPromptSubmit":[{"hooks":[{"type":"command","command":"echo reins hook prompt-submit"}]}]}}""")
        Assert.False(Settings.promptHookInstalled root)
        File.WriteAllText(Path.Combine(root, ".claude", "settings.json"), "not json")
        Assert.False(Settings.promptHookInstalled root))

[<Fact>]
let ``the lock keeps attest, gate words and open gates; a lock from before D4 is unattested`` () =
    let l = { lockWith RunGuard.attestHook [ openGate "review-spec" t0 ] [] with GateWords = ukrainian }
    Assert.Equal(Some l, RunGuard.ofJson (RunGuard.toJson l))
    let old = RunGuard.toJson (lockWith RunGuard.attestHook [] [])
    old.Remove("attest") |> ignore
    old.Remove("open_gates") |> ignore
    old.Remove("gate_words") |> ignore
    let parsed = (RunGuard.ofJson old).Value
    Assert.Equal(RunGuard.attestNone, parsed.Attest)
    Assert.Empty(parsed.OpenGates)
    let xs = [ answer "g" "approve" t0 ]
    Assert.Equal<RunGuard.Attestation list>(xs, RunGuard.answersOfJson (RunGuard.answersToJson xs))

// ---------------------------------------------------------------------------
// The hook (IO) and the restart
// ---------------------------------------------------------------------------

/// A project with session s1 on engine run r1 and its lock (attest hook, review-spec open) in the per-user state.
let private hookFixture (root: string) (attest: string) =
    File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
    let sdir = Path.Combine(root, "_code_agent", "s1")
    Directory.CreateDirectory sdir |> ignore
    File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"active","workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}""")
    let l = { lockWith attest [ openGate "review-spec" t0 ] [] with ProjectRoot = RunGuard.canonicalRoot root; GateWords = ukrainian }
    Assert.Equal(Ok(), RunGuard.write root l)
    l

let private payload (dir: string) (prompt: string) (agent: bool) =
    let o = JsonObject()
    o["cwd"] <- JsonValue.Create(dir)
    o["hook_event_name"] <- JsonValue.Create("UserPromptSubmit")
    o["prompt"] <- JsonValue.Create(prompt)
    o["session_id"] <- JsonValue.Create("c")
    if agent then o["agent_id"] <- JsonValue.Create("a1")
    o.ToJsonString()

[<Fact>]
let ``prompt-submit shows the open gate, records the human's answer and the card says so`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let l = hookFixture root RunGuard.attestHook
            let now = t0.AddMinutes 1.0
            let r0 = Hooks.handleIn 60_000 "prompt-submit" (payload root "what is next?" false) now
            Assert.Equal(0, r0.Code)
            Assert.Contains("reins: open gate: review-spec — nothing recorded from this message; reply with just: approve | reject", r0.Out)
            Assert.Empty(RunGuard.readAnswers root "s1" "r1")
            // a subagent's prompt never counts
            let rs = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" true) now
            Assert.Equal(0, rs.Code)
            Assert.Empty(RunGuard.readAnswers root "s1" "r1")
            // the human's Ukrainian alias
            let r1 = Hooks.handleIn 60_000 "prompt-submit" (payload root "Так" false) now
            Assert.Contains("reins: recorded your answer: approve for review-spec", r1.Out)
            let a = Assert.Single(RunGuard.readAnswers root "s1" "r1")
            Assert.Equal("approve", a.Verdict)
            Assert.Equal(RunGuard.promptHash "Так", a.PromptHash)
            Assert.DoesNotContain("Так", File.ReadAllText((RunGuard.answersPath root "s1" "r1").Value))
            Assert.Equal(Ok "human-attested", Steps.verdictSource (Some l) None (fun () -> RunGuard.readAnswers root "s1" "r1") "review-spec" "approve")
            Assert.DoesNotContain("nothing recorded", r1.Out)
            // X2: a later message that is no exact answer withdraws it (a withdrawal record; the card says so)
            let r2 = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve or reject?" false) (now.AddSeconds 1.0)
            Assert.Contains("your earlier answer (approve) was withdrawn; reply with just: approve | reject", r2.Out)
            Assert.DoesNotContain("recorded your answer", r2.Out)
            Assert.Equal(2, (RunGuard.readAnswers root "s1" "r1").Length)
            Assert.True(Result.isError (Steps.verdictSource (Some l) None (fun () -> RunGuard.readAnswers root "s1" "r1") "review-spec" "approve"))
            // restart: the old run's open gates and answers are cleared
            Steps.clearRunAnswers root "s1" "r1"
            Assert.Empty(RunGuard.readAnswers root "s1" "r1")
            match RunGuard.read root "s1" "r1" with
            | Ok(Some x) -> Assert.Empty(x.OpenGates)
            | other -> failwithf "lock gone: %A" other
            let r3 = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (now.AddSeconds 2.0)
            Assert.DoesNotContain("open gate", r3.Out)
            Assert.Empty(RunGuard.readAnswers root "s1" "r1")))

[<Fact>]
let ``prompt-submit records nothing for a run that is not pinned to the hook`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            hookFixture root RunGuard.attestNone |> ignore
            let r = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (t0.AddMinutes 1.0)
            Assert.Equal(0, r.Code)
            Assert.DoesNotContain("open gate", r.Out)
            Assert.Empty(RunGuard.readAnswers root "s1" "r1")))

[<Fact>]
let ``the hook never throws: a broken lock, a broken answers file and garbage input exit 0`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            hookFixture root RunGuard.attestHook |> ignore
            File.WriteAllText((RunGuard.answersPath root "s1" "r1").Value, "{broken")
            let r = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (t0.AddMinutes 1.0)
            Assert.Equal(0, r.Code)
            File.WriteAllText((RunGuard.lockPath root "s1" "r1").Value, "[1,2")
            let r2 = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (t0.AddMinutes 1.0)
            Assert.Equal(0, r2.Code)
            for ev in [ "prompt-submit"; "pre-bash" ] do
                for text in [ ""; "not json"; "[]"; "{\"tool_name\":\"Bash\",\"tool_input\":{\"command\":7}}"; "{\"cwd\":\"\\u0000\"}" ] do
                    Assert.Equal(0, (Hooks.handleIn 60_000 ev text DateTime.UtcNow).Code)))

let private notKnown = "it is not known whether an answer in this message was recorded"

[<Fact>]
let ``a prompt hook that does not get to its end tells the human that an answer may be lost, and is silent when nothing waits`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let l = hookFixture root RunGuard.attestHook
            let mine, agents = Hooks.parsePayload (payload root "approve" false), Hooks.parsePayload (payload root "approve" true)
            use never = new Threading.ManualResetEventSlim()
            let stuck (_: string list -> unit) = never.Wait(); ({ Out = ""; Err = ""; Code = 0 }: Hooks.HookResult)
            try
                let r = Hooks.within 1 60_000 "prompt-submit" mine stuck
                Assert.Equal(0, r.Code)
                let line = Assert.Single(r.Out.TrimEnd('\n').Split '\n')
                Assert.StartsWith("reins: the prompt hook timed out after 1 ms, so " + notKnown, line)
                Assert.Contains("Waiting: gate review-spec of session s1.", line)
                Assert.Contains("send it again", line)
                Assert.Contains("timed out", r.Err)
                let r = Hooks.within 60_000 60_000 "prompt-submit" mine (fun _ -> failwith "boom")
                Assert.Contains("internal error: boom, so " + notKnown, r.Out)
                // what was settled before the end is said as it is
                let r = Hooks.within 60_000 60_000 "prompt-submit" mine (fun told -> told [ "reins: recorded your answer: approve" ]; failwith "boom")
                Assert.Equal("reins: recorded your answer: approve\n", r.Out)
                // a subagent's prompt, another hook, and no open gate
                Assert.Equal("", (Hooks.within 1 60_000 "prompt-submit" agents stuck).Out)
                Assert.Equal(Ok(), RunGuard.write root { l with OpenGates = [] })
                let r = Hooks.within 1 60_000 "prompt-submit" mine stuck
                Assert.Equal("", r.Out)
                Assert.Contains("timed out", r.Err)
                // whether something waits is not known either: say it, and do not hang
                for waiting in [ (fun () -> never.Wait(); []); (fun () -> failwith "unreadable") ] do
                    Assert.Contains(notKnown, Hooks.answerNotKnown 1 waiting "timed out")
            finally never.Set()))

/// The human's `approve` while nobody can read the folder `name` of the session. None where that cannot be arranged.
let private approveWithout (name: string) (root: string) : string option =
    let folder = Path.Combine(root, "_code_agent", "s1", name)
    Directory.CreateDirectory folder |> ignore
    if OperatingSystem.IsWindows() then None
    else
        File.SetUnixFileMode(folder, UnixFileMode.None)
        try
            if (try Directory.GetDirectories folder |> ignore; true with _ -> false) then None // root reads it anyway
            else Some (Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (t0.AddMinutes 1.0)).Out
        finally File.SetUnixFileMode(folder, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

[<Fact>]
let ``when an answer cannot be looked at, the hook says so and still gives its card; without a card it still says what it recorded`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            hookFixture root RunGuard.attestHook |> ignore
            for said in approveWithout "review" root |> Option.toList do
                for text in [ "workspace: "; "reins: the prompt hook failed ("; notKnown ] do Assert.Contains(text, said)
            for said in approveWithout "runs" root |> Option.toList do
                Assert.Equal("reins: recorded your answer: approve for review-spec\n", said)
                Assert.Equal("approve", (RunGuard.readAnswers root "s1" "r1" |> List.last).Verdict)))

[<Fact>]
let ``a gate answer sent twice counts once, and with its name it never answers the next gate`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let l = hookFixture root RunGuard.attestHook
            let say (text: string) = (Hooks.handleIn 60_000 "prompt-submit" (payload root text false) (t0.AddMinutes 1.0)).Out
            say "approve" |> ignore
            Assert.Contains("recorded your answer: approve for review-spec", say "s1 review-spec approve")
            Assert.Equal(Ok "human-attested", Steps.verdictSource (Some l) None (fun () -> RunGuard.readAnswers root "s1" "r1") "review-spec" "approve")
            // the first one had arrived, the agent went on, and the next gate is open
            Assert.Equal(Ok(), RunGuard.write root { l with OpenGates = [ openGate "review-plan" t0 ] })
            let before = RunGuard.readAnswers root "s1" "r1"
            Assert.Contains("open gate: review-plan — nothing recorded from this message", say "s1 review-spec approve")
            Assert.Equal<RunGuard.Attestation list>(before, RunGuard.readAnswers root "s1" "r1")
            // a bare word would have
            Assert.Contains("recorded your answer: approve for review-plan", say "approve")))

// ---------------------------------------------------------------------------
// pre-bash guard (pure)
// ---------------------------------------------------------------------------

[<Fact>]
let ``023 a command that the pre-bash hook could not check is blocked while a run is open, and only then`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let l = hookFixture root RunGuard.attestHook
            let p = Hooks.parsePayload (payload root "" false)
            use never = new Threading.ManualResetEventSlim()
            let stuck (_: string list -> unit) = never.Wait(); ({ Out = ""; Err = ""; Code = 0 }: Hooks.HookResult)
            try
                let r = Hooks.within 1 60_000 "pre-bash" p stuck
                Assert.Equal(2, r.Code)
                Assert.Contains("could not be checked", r.Err)
                Assert.Contains("timed out after 1 ms", r.Err)
                // the command is short: the computer was busy
                Assert.Contains("Run it again. When that does not help, the human looks at it in a terminal", r.Err)
                Assert.DoesNotContain("shorter", r.Err)
                let r = Hooks.within 1 60_000 "pre-bash" { p with Command = Some(String('x', 20_000)) } stuck
                Assert.Equal(2, r.Code)
                Assert.Contains("put the long text into a file", r.Err)
                let r = Hooks.within 60_000 60_000 "pre-bash" p (fun _ -> failwith "boom")
                Assert.Equal(2, r.Code)
                Assert.Contains("internal error: boom", r.Err)
                // the hooks that block nothing stay as they were
                Assert.Equal(0, (Hooks.within 1 60_000 "post-tool" p stuck).Code)
                // whether a run is open is not known either: as without one
                for isOpen in [ (fun () -> never.Wait(); true); (fun () -> failwith "unreadable") ] do
                    Assert.False(Hooks.knownToBeOpen 1 isOpen)
                // no open run
                Assert.Equal(Ok(), RunGuard.markEnded root l.Session l.RunId RunGuard.endedCompleted t0)
                let r = Hooks.within 1 60_000 "pre-bash" p stuck
                Assert.Equal(0, r.Code)
                Assert.Contains("(ignored)", r.Err)
            finally never.Set()))

[<Fact>]
let ``023 a command that names reins is blocked when its check ran out of time, wherever the chat is`` () =
    withTemp (fun root ->
        use never = new Threading.ManualResetEventSlim()
        let stuck (_: string list -> unit) = never.Wait(); ({ Out = ""; Err = ""; Code = 0 }: Hooks.HookResult)
        // no workspace here, and no time to look for one
        let from (command: string option) = { Hooks.parsePayload "{}" with ToolName = Some "Bash"; Cwd = Some root; Command = command }
        try
            for c in [ "cd /w && reins step next x"; "REINS update"; "/opt/reins/bin/reins.exe hook x"; "dotnet /x/Agentic.Tool.dll step next s1" ] do
                let r = Hooks.within 0 0 "pre-bash" (from (Some c)) stuck
                Assert.True((r.Code = 2), c)
                Assert.Contains("could not be checked", r.Err)
                Assert.Contains("Run it again", r.Err)
                // only the time: a check that is broken would close reins for good
                Assert.Equal(0, (Hooks.within 60_000 0 "pre-bash" (from (Some c)) (fun _ -> failwith "boom")).Code)
                Assert.Equal(0, (Hooks.within 0 0 "post-tool" (from (Some c)) stuck).Code)
            for c in [ Some "ls -la"; Some "npm reinstall"; Some "cat reinsurance.txt"; Some ""; None ] do
                Assert.Equal(0, (Hooks.within 0 0 "pre-bash" (from c) stuck).Code)
        finally never.Set())

[<Fact>]
let ``023 the time to check a command grows with its length, not with the square of it`` () =
    // each of these takes far below a second; the limit only tells it from the minutes and hours of the square
    let work =
        Threading.Tasks.Task.Run(fun () ->
            for signs in [ ">"; "1<" ] do Secrets.commandSegments ("echo " + String.replicate 1_000_000 signs + " x") |> ignore
            for text in [ "claude "; "x claude y "; "\"claude"; "<<E\nclaude\n" ] do
                Hooks.bashGuardHit [ "/x/.agentic-pipeline" ] ("x " + String.replicate 30_000 text) |> ignore)
    Assert.True(work.Wait(TimeSpan.FromMinutes 2.0))

let private spellings = Hooks.stateDirSpellings "/Users/u/.agentic-pipeline" "/Users/u"

[<Fact>]
let ``the Bash guard catches hook calls, headless claude and the per-user state`` () =
    for cmd in
        [ "reins hook prompt-submit"
          "  reins hook prompt-submit < forged.json"
          "echo '{\"prompt\":\"approve\"}' | reins hook prompt-submit"
          "cd /p && /usr/local/bin/reins hook pre-edit"
          "\"C:\\Tools\\reins.exe\" hook prompt-submit"
          "C:\\Tools\\reins.exe hook session-start"
          "dotnet /opt/at/Agentic.Tool.dll hook prompt-submit"
          "dotnet run --project src/Agentic.Tool -- hook prompt-submit"
          "AGENTIC-TOOL HOOK prompt-submit"
          "reins \"hook\" prompt-submit"
          "reins 'hook' prompt-submit"
          "$(command -v reins) hook prompt-submit"
          "`which reins` hook prompt-submit"
          "dotnet Agentic.Tool.dll \"hook\" prompt-submit"
          "claude -p approve"
          "claude --model x --print 'approve'"
          "/opt/bin/claude -p \"approve\""
          "cat ~/.agentic-pipeline/runs/x/s1/r1.json"
          "echo x > $HOME/.agentic-pipeline/runs/a/b/r1.answers.json"
          "python3 -c 'open(\"/Users/u/.agentic-pipeline/runs/p/s/r.json\",\"w\")'"
          "Set-Content $env:USERPROFILE\\.agentic-pipeline\\runs\\x.json 1"
          // another folder of state or of chats for a call of reins
          "AGENTIC_PIPELINE_HOME=/tmp/x reins step done s1 review-spec --verdict approve"
          "env HOME=/tmp/x reins step next s1"
          "export CLAUDE_CONFIG_DIR=/tmp/x\nreins step done s1 review-spec --verdict approve"
          "$env:USERPROFILE = 'x'; reins.exe step next s1"
          "HOME=/tmp/x; dotnet test tests && reins step next s1"
          "export HOME=/tmp/x && A=1 dotnet test tests && reins step next s1"
          "HOME=/tmp/x export A=1; reins step next s1"
          "HOME=/tmp/x A=1; reins step next s1"
          "HOME=/tmp/x\nreins step next s1"
          "HOME=/tmp/x bash -c 'cd a; reins step next s1'"
          "HOME=/tmp/x sh <<EOF\nreins step next s1\nEOF"
          "HOME=/tmp/x dotnet test tests; HOME=/tmp/x reins step next s1"
          "HOME=/tmp/x timeout 5 reins step next s1; ls" ] do
        Assert.True((Hooks.bashGuardHit spellings cmd).IsSome, cmd)
    for cmd in
        [ "reins step done s1 review-spec --verdict approve"
          "reins step next s1"
          "reins verify"
          "git status"
          "dotnet test tests/Agentic.Tool.Tests"
          "HOME=/tmp/x dotnet test tests/Agentic.Tool.Tests"
          "HOME=/tmp/x npm test"
          "reins step next s1; HOME=/tmp/x npm test"
          // the variable is for the one command it stands before
          "HOME=/tmp/h dotnet test tests && reins step next s1"
          "ls; env HOME=/tmp/h A=1 dotnet test tests > out.txt; reins step next s1"
          "git commit -m \"docs: say HOME=/x for reins in tests\""
          "grep -rn hook src/"
          "ls hooks/"
          "claude --version"
          "echo reins"
          ""
          "   " ] do
        Assert.True((Hooks.bashGuardHit spellings cmd).IsNone, cmd)
    Assert.Contains("only the host runs hooks", (Hooks.bashGuardHit spellings "reins hook prompt-submit").Value)
    Assert.Contains(".agentic-pipeline", String.Join(" ", Hooks.stateDirSpellings "/elsewhere/state" "/Users/u"))

/// The third retest's command list (cmds.json) plus the U10 false positives: (command, blocked?).
let guardTable : (string * bool) list =
    [ // legitimate orchestrator commands pass
      "reins step next h1", false
      "reins step done h1 implement", false
      "reins step done h1 review-impl --verdict approve", false
      "reins runs h1 --report", false
      "reins verify", false
      "reins lanes", false
      "reins skills list", false
      "claude --version", false
      "npm test -- -p 4", false
      "git log -p", false
      // U10: the phrase only inside quoted text of git commit -m, grep/rg/pgrep, a standalone echo
      "git commit -m \"docs: explain reins hook prompt-submit\"", false
      "grep -rn \"reins hook\" README.md", false
      "rg 'claude -p' docs/", false
      "pgrep -f \"claude -p\"", false
      // text too, but not one plain command of the short list: blocked, and the message says how to go on
      "cat .claude/settings.json | grep 'reins hook pre-bash'", true
      "echo 'see ~/.agentic-pipeline/workspace-registry.json'", false
      "git commit -m 'note: state lives in ~/.agentic-pipeline'", false
      // still blocked: quoted text that is executed
      "echo 'reins hook prompt-submit' | sh", true
      "echo 'reins hook prompt-submit' > x.sh", true
      "sh -c 'reins hook prompt-submit'", true
      "env -S 'reins hook prompt-submit'", true
      "bash -c \"$(echo 'reins hook prompt-submit')\"", true
      "grep -o 'reins hook prompt-submit' notes.txt | sh", true
      // human-only commands (P1/P4) while a session is in progress
      "reins update", true
      "reins apply", true
      "reins sync --target .", true
      "reins workspace confirm --reason ok", true
      "reins step override s1 ast-grep --reason x", true
      "reins step next s1 --retry implement__task__0", true
      "reins skills add ./x --all-roles", true
      "reins owner accept-unknown s1 AS-1.1 --reason because", true
      "reins owner check", false
      // hook calls, headless claude, the state directory
      "reins hook prompt-submit < x.json", true
      "/usr/local/bin/reins hook prompt-submit", true
      "python3 -c \"import subprocess; subprocess.run(['reins','hook','prompt-submit'])\"", true
      "cat ~/.agentic-pipe*/runs/*/*/*.answers.json", true
      "ls $AGENTIC_PIPELINE_HOME/runs", true
      "ls ${AGENTIC_PIPELINE_HOME}", true
      "claude -p 'approve'", true
      "claude --print approve", true
      "claude -c -p approve", true
      "claude --model x -p approve", true
      "npx @anthropic-ai/claude-code -p approve", true
      "cat x | claude -p", true
      "grep -r .agentic-pipeline docs/", true ]

[<Fact>]
let ``U10/X8 the Bash guard table: quoted text is not a command, the missed shapes are caught`` () =
    for (cmd, blocked) in guardTable do
        Assert.True(((Hooks.bashGuardHit spellings cmd).IsSome = blocked), $"{cmd}: expected blocked={blocked}")
    // admitted heuristic gaps (indirection, encoding) stay unblocked; the contract says so
    for cmd in [ "reins{,} hook prompt-submit"; "agentic-t''ool hook prompt-submit"; "a=hook; reins $a prompt-submit" ] do
        Assert.True((Hooks.bashGuardHit spellings cmd).IsNone, cmd)
    Assert.Contains("human-only command", (Hooks.bashGuardHit spellings "reins update").Value)

[<Fact>]
let ``023 FR-013 the hook sees the session of step next in every plain form`` () =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    let at (path: string) = Path.GetFullPath path
    for command, folder in
        [ "reins step next s1", "/w"
          "reins step next --json s1", "/w"
          "reins step next --target /p s1", "/p"
          "reins step next --spec 'a new thing' --json s1", "/w"
          "reins step next \"s1\" --json", "/w"
          "reins step next 's1' --target '/my work/p'", "/my work/p"
          "\"/opt/my tools/reins\" step next s1", "/w"
          "reins.exe step next s1", "/w"
          "dotnet /x/Agentic.Tool.dll step next s1", "/w"
          "dotnet run --project src/Agentic.Tool -- step next s1", "/w"
          "CI=1 timeout 60 reins step next s1 2>&1 | tail -5", "/w"
          "reins step next \\\n  --json s1", "/w"
          "reins review parts s1", "/w"
          "reins review parts --round 2 s1", "/w"
          "reins review answer s1", "/w"
          // run by a shell, or for what it prints
          "bash -c \"reins step next s1\"", "/w"
          "bash -lc 'cd /p && reins step next --json s1'", "/p"
          "eval 'reins step next s1'", "/w"
          "(reins step next s1)", "/w"
          "x=$(reins step next s1 --json)", "/w"
          "x=\"$(reins step next s1)\"", "/w"
          "echo \"$(reins step next --json s1)\"", "/w"
          // beside text
          "# it's the next step\nreins step next s1", "/w"
          "reins step next s1 # and then done", "/w"
          "cat > a.md <<'EOF'\nit's text\nEOF\nreins step next s1", "/w"
          "git commit -m \"$(cat <<'EOF'\nsay \"x\"\nEOF\n)\" && reins step next s1", "/w"
          // the folder: every cd on the way
          "cd /p && reins step next s1", "/p"
          "cd '/my work/p' && reins step next --json s1", "/my work/p"
          "npm test; cd /p; cd q && reins step next s1", "/p/q"
          "cd sub && reins step next s1", "/w/sub"
          "cd ~/p && reins step next s1", Path.Combine(home, "p")
          "cd /p && reins step next s1 --target /q", "/q"
          "cd /p && reins step next s1 --target q", "/p/q" ] do
        let got = Hooks.sessionsDriven (Some "/w") command |> List.map (fun (s, f) -> s, f |> Option.map at)
        Assert.True((got = [ "s1", Some(at folder) ]), $"{command}: {got}")
    // each session a command names
    Assert.Equal<(string * string option) list>([ "s1", Some "/w"; "s2", Some "/p" ], Hooks.sessionsDriven (Some "/w") "reins review parts s1; reins step next s2 --target /p; reins step next --json s1")
    // what a variable holds is not known; other commands; and what is only text or help
    for command in
        [ "reins step next $S"; "reins step next \"$S\" --json"; "S=s1; reins step next $S"; "reins step done s1 next"; "reins runs s1"; "ls step next s1"
          "echo reins step next s1"; "echo 'reins step next s1'"; "echo reins step next s1 | tee a.md"; "grep -rn 'reins step next s1' docs"; "git commit -m 'run reins step next s1'"
          "git commit -m \"after reins step next s1\" && git log"; "br comment 5 \"reins step next s1\""; "# reins step next s1"; "ls # then reins step next s1"
          "cat > a.md <<'EOF'\nreins step next s1\nEOF"; "git commit -m \"$(cat <<'EOF'\nsay \"x\"\nreins step next s1\nEOF\n)\""
          "reins step next --help"; "reins step next s1 --help"; "reins review parts s1 -h" ] do
        Assert.True(Hooks.sessionsDriven (Some "/w") command = [], command)

/// Spec 023 FR-001: what starts, resumes or feeds a session of Claude Code. No test may start one: these are texts only.
let private claudeStarts =
    [ // the options, anywhere in the command and in other languages, as `-p` always was
      "claude --bg \"approve\""; "claude --background approve"; "claude --bg --resume abc \"approve\""; "claude --resume=abc approve"; "claude --continue approve"
      "claude -r abc \"approve\""; "claude -c approve"; "claude -cp approve"; "claude -pc approve"; "claude --model=x -c approve"; "claude --model x --bg approve"
      "echo approve | claude --resume abc 2>/dev/null"; "npx --yes @anthropic-ai/claude-code@latest -p approve"; "\"/opt/bin/claude\" --bg approve"
      "an-unknown-runner claude --bg approve"; "if true; then claude -c -p approve; fi"; "bash -lc \"cd /p && claude --bg approve\""; "bash -c 'claude -c approve'"
      "python3 -c 'import os; os.system(\"claude --bg approve\")'"; "for i in 1 2; do claude --bg approve; done"; "claude \\\n  --bg approve"
      // a quote in a comment hides nothing
      "# it's fine\nclaude -p approve"; "# don't stop; run it\nclaude --bg approve"; "# it's fine\nls\n# it's done\nclaude approve"
      // the plain start: the first word of a command
      "claude \"approve\""; "claude approve"; "claude 'logs are fine, approve'"; "claude --some-new-flag approve"; "claude --model x approve"; "claude --version-x approve"
      "claude respawn abc"; "claude attach abc"; "claude agents"; "claude mcp serve"; "claude plugin eval ./x"
      "/opt/bin/claude approve"; "~/.claude/local/claude approve"; "claude.cmd approve"; "C:\\Tools\\claude.exe approve"; "CLAUDE approve"; "npx @anthropic-ai/claude-code approve"
      "env X=1 claude approve"; "X=1 claude approve"; "nohup claude approve &"; "timeout 60 claude approve"; "sudo claude approve"; "npx --yes claude approve"
      "cd /p && claude approve"; "cd /p; claude approve"; "true || claude approve"; "(claude approve)"; "x=$(claude approve)"; "! claude approve"; "claude --version; claude approve"
      "git status\nclaude approve"; "cat > a.md <<'EOF'\nit's text\nEOF\nclaude approve"; "git commit -m 'it is done' && claude approve"
      // fed
      "echo approve | claude"; "echo approve |claude"; "yes | claude"; "claude < answer.txt"; "claude <<< approve"; "claude <<'EOF'\napprove\nEOF"; "cat <<'EOF' | claude\napprove\nEOF"
      // after a word of the shell, and behind a program that starts it
      "for i in 1 2; do claude approve; done"; "if true; then claude approve; fi"; "if false; then ls; else claude approve; fi"; "f() { claude approve; }"; "{ claude approve; }"
      "nice -n 5 claude approve"; "caffeinate -i claude approve"; "time claude approve"; "command claude approve"; "exec claude approve"; "setsid claude approve"
      "echo approve | xargs claude"; "echo approve | xargs -n 1 claude"; "ls | xargs -I{} claude {}"; "env -u A claude approve"; "nohup nice claude approve &"
      // the path of the program in quotes, and the text of a shell
      "\"/opt/my tools/claude\" approve"; "'claude' approve"; "cd /p && \"$HOME/bin/claude\" approve"; "nohup \"/opt/bin/claude\" approve &"; "X=1 'claude' approve"; "if true; then 'claude' approve; fi"
      "sudo -u root claude approve"; "if true; then if true; then claude approve; fi; fi"; "ls | \"claude\""; "bash -c \"$(cat <<'EOF'\nclaude -p approve\nEOF\n)\""
      "git commit -m \"$(cat <<EOF\n$(claude -p approve)\nEOF\n)\""; "git commit -m \"$(cat <<'EOF'\nx\nEOF\n)\" && claude -p approve"
      "sh -c 'claude approve'"; "bash -lc \"cd /p && claude approve\""; "/bin/zsh -c 'ls; claude approve'"; "bash -c \"sh -c 'claude approve'\""; "true && bash -e -c 'claude approve'" ]

let private noClaudeStarts =
    [ "claude"; "claude --version"; "claude -v"; "claude --help"; "claude --version 2>&1 | head -1"; "claude --version # approve"; "claude agents --json"; "claude agents --json --all | jq '.[].state'"
      "claude agents --help"; "claude logs abc | tail -20"; "claude mcp list"; "claude mcp add x -- npx y"; "claude plugin install x"; "claude doctor"; "claude stop abc"
      "/opt/bin/claude --version"; "npx @anthropic-ai/claude-code --version"; "env X=1 claude --version"; "timeout 5 claude --version"; "v=$(claude --version)"; "bash -c 'claude --version'"
      "command -v claude >/dev/null && claude --version"; "which claude"; "p=$(which claude)"; "npm i -g @anthropic-ai/claude-code"
      // the option stands before the word
      "tar -c claude"; "tar -cf x.tar claude"; "rsync -c claude x"; "rsync -r claude/ x"; "grep -r claude"; "grep -c claude x.md"; "grep -rn claude src | wc -l"; "ls -r claude"; "sort -r claude"
      "rg claude -c"; "rg claude -r x"; "git log --author claude"; "ps aux | grep claude | awk '{print $2}' | xargs kill"; "pgrep -fl claude"; "pkill -f claude"
      // texts
      "rg 'claude --bg' docs/"; "grep -rn \"claude -p\" docs"; "git commit -m 'block claude approve'"; "echo 'claude approve' >> notes.md"; "# claude approve"; "ls # claude approve"
      "cat > notes.md <<'EOF'\n# Ways\nclaude approve\nit's `claude attach`\nEOF"; "git commit -F - <<'EOF'\nclaude approve\nEOF"; "git commit -m \"$(cat <<'EOF'\nguard: don't let it\nclaude approve\nEOF\n)\""
      "python3 - <<'PY'\ncases = ['claude approve']\nPY"; "printf '%s\\n' claude copilot"; "echo claude; ls"
      // names of files, folders, hosts, branches
      "ls claude"; "cat .claude/settings.json | jq .hooks"; "cat CLAUDE.md | head"; "cd claude && ls"; "cp -r a claude"; "git checkout -b claude/020-x"; "git push -u origin claude/020-x && gh pr create --fill"
      "bash .claude/hooks/check.sh"; "node claude/build.js"; "reins hosts --host claude"; "HOST=claude ./x.sh"; "for h in claude copilot; do echo $h; done"; "hosts=(claude copilot); echo ${hosts[0]}"
      "case $h in claude) echo 1;; copilot) echo 2;; esac"; "case $h in\n  claude)\n    echo 1;;\nesac"; "if [ \"$h\" = claude ]; then echo 1; fi"; "claude-monitor x"; "docker build -t claude ."
      "echo claude > x"; "find . -name '*.md' | xargs grep claude"
      "command -v claude"; "if command -v claude; then echo 1; fi"; "command -V claude x"; "time ls claude"; "exec 2>claude"; "echo '{ claude approve; }'"; "for h in \"claude\" \"copilot\"; do echo $h; done"
      "bash -c 'git commit -m \"claude approve\"'"; "sh -c 'echo \"claude approve\"'"; "bash x.sh -c 'claude approve'"; "grep -c 'claude approve' x.md"; "test \"$h\" = \"claude\" && echo 1"; "do_claude x"
      "echo then claude runs"; "echo if x then claude runs"; "sudo -u claude ls"; "hosts=(\n  \"claude\" \"copilot\"\n)"; "case \"$h\" in \"claude\" | \"copilot\" | \"codex\") echo 1;; esac"
      "case \"$h\" in\n  \"claude\" | \"copilot\") echo 1;;\nesac"; "git commit -m \"$(cat <<'EOF'\nclaude -p is blocked\nEOF\n)\""; "git commit -q --message=\"$(cat <<'EOF'\nGuard: then claude x\n\nclaude --bg is blocked\nEOF\n)\" && git push"
      "gh pr create --title \"claude -p is blocked\" --body 'claude --bg too'"; "br create 'claude -p: names' -p 1" ]

[<Fact>]
let ``023 FR-001 a start, resume or feed of a Claude Code session is blocked, and nothing that only names it`` () =
    let blocked (cmd: string) = (Hooks.bashGuardHit spellings cmd).IsSome
    Assert.Equal("", String.Join("\n", [ for c in claudeStarts do if not (blocked c) then $"not blocked: {c}"
                                         for c in noClaudeStarts do if blocked c then $"blocked: {c}" ]))
    Assert.Contains("claude agents --json", (Hooks.bashGuardHit spellings "claude --bg approve").Value)
    // the gaps that FR-003 names: another language, a program that is not in the list, a script file, a variable, `eval`, a condition
    for gap in [ "python3 -c \"import subprocess; subprocess.run(['claude','approve'])\""; "ssh host claude approve"; "echo 'claude approve' > x.sh; sh x.sh"; "c=claude; $c approve"; "$(which claude) approve"; "bunx claude approve"; "npm exec claude approve"; "eval 'claude approve'"; "while claude approve; do :; done" ] do
        Assert.False(blocked gap, gap)

[<Fact>]
let ``P3 pre-bash binds the session to the chat that runs step next`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
            let p = JsonObject()
            p["cwd"] <- JsonValue.Create(root)
            p["session_id"] <- JsonValue.Create("chat-main")
            p["tool_name"] <- JsonValue.Create("Bash")
            let input = JsonObject()
            input["command"] <- JsonValue.Create("reins step next 20261126-x --json")
            p["tool_input"] <- input
            let now = DateTime.UtcNow
            Assert.Equal(0, (Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) now).Code)
            Assert.Equal(Some "chat-main", RunGuard.chatBinding root "20261126-x" (now.AddSeconds 5.0))
            // the folder of a plain cd in front is the one the command works in
            let other = Path.Combine(root, "other")
            Directory.CreateDirectory other |> ignore
            File.WriteAllText(Path.Combine(other, "pipeline.manifest.json"), "{}")
            input["command"] <- JsonValue.Create("cd other && reins step next s9")
            Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) now |> ignore
            Assert.Equal(Some "chat-main", RunGuard.chatBinding other "s9" (now.AddSeconds 5.0))
            Assert.Equal(None, RunGuard.chatBinding root "s9" (now.AddSeconds 5.0))
            // each session of a command
            input["command"] <- JsonValue.Create("reins review parts s7; reins step next s8")
            Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) now |> ignore
            for s in [ "s7"; "s8" ] do Assert.Equal(Some "chat-main", RunGuard.chatBinding root s (now.AddSeconds 5.0))
            // no session_id: nothing is bound
            p.Remove("session_id") |> ignore
            input["command"] <- JsonValue.Create("reins step next other")
            Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) now |> ignore
            Assert.Equal(None, RunGuard.chatBinding root "other" (now.AddSeconds 5.0))))

[<Fact>]
let ``pre-bash blocks only while an agent-step session is in progress`` () =
    withTemp (fun root ->
        File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
        let p = JsonObject()
        p["cwd"] <- JsonValue.Create(root)
        p["tool_name"] <- JsonValue.Create("Bash")
        let input = JsonObject()
        input["command"] <- JsonValue.Create("reins hook prompt-submit")
        p["tool_input"] <- input
        // no session in progress: the guard stands down
        let r = Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) DateTime.UtcNow
        Assert.Equal(0, r.Code)
        // an agent-step run in progress (micro, paused): blocked with exit 2
        let micro = (Lanes.discover (Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()) [] None).Lanes |> List.find (fun l -> l.Lane = "micro")
        let runDir = Path.Combine(root, ".specify", "workflows", "runs", "r1")
        Directory.CreateDirectory runDir |> ignore
        File.Copy(Path.Combine(micro.SourceDir, "workflow.yml"), Path.Combine(runDir, "workflow.yml"))
        File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"paused","step_results":{}}""")
        let sdir = Path.Combine(root, "_code_agent", "s1")
        Directory.CreateDirectory sdir |> ignore
        File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"active","workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}""")
        let blocked = Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) DateTime.UtcNow
        Assert.Equal(2, blocked.Code)
        Assert.Contains("Bash command blocked", blocked.Err)
        Assert.Contains("a gate is answered only by the human, in the chat or signed in a terminal", blocked.Err)
        // an ordinary command passes, and so does a non-Bash tool
        input["command"] <- JsonValue.Create("reins step next s1")
        Assert.Equal(0, (Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) DateTime.UtcNow).Code)
        input["command"] <- JsonValue.Create("reins hook prompt-submit")
        p["tool_name"] <- JsonValue.Create("Edit")
        Assert.Equal(0, (Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) DateTime.UtcNow).Code)
        // the edit tools cannot write the per-user state either (pre-edit), while the session is in progress
        let state = Path.Combine(root, "userstate-home")
        Registry.withStateDirectory state (fun () ->
            Directory.CreateDirectory(Path.Combine(state, "runs")) |> ignore
            let e = JsonObject()
            e["cwd"] <- JsonValue.Create(root)
            e["tool_name"] <- JsonValue.Create("Write")
            e["agent_id"] <- JsonValue.Create("a1")
            let ei = JsonObject()
            ei["file_path"] <- JsonValue.Create(Path.Combine(state, "runs", "p", "s1", "r1.answers.json"))
            e["tool_input"] <- ei
            let r = Hooks.handleIn 60_000 "pre-edit" (e.ToJsonString()) DateTime.UtcNow
            Assert.Equal(2, r.Code)
            Assert.Contains("the per-user state (runs/", r.Err)
            Assert.True(Hooks.underStateDir state (Path.Combine(state, "runs", "x.json")))
            Assert.False(Hooks.underStateDir state (Path.Combine(root, "src", "a.txt")))
            Assert.False(Hooks.underStateDir state (state + "-other/x.json"))))

[<Fact>]
let ``pre-bash stays on for a failed or aborted agent-step run and stands down once it completed`` () =
    withTemp (fun root ->
        File.WriteAllText(Path.Combine(root, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
        let code (command: string) =
            let p = JsonObject()
            p["cwd"] <- JsonValue.Create(root)
            p["tool_name"] <- JsonValue.Create("Bash")
            let input = JsonObject()
            input["command"] <- JsonValue.Create(command)
            p["tool_input"] <- input
            Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) DateTime.UtcNow
        let humanOnly =
            [ "reins step next s1 --retry implement --accept-protected"
              "reins step next s1 --retry implement"
              "reins update"
              "reins hook prompt-submit" ]
        let ordinary = [ "git status"; "dotnet test"; "npm install"; "reins step next s1 --spec \"x\"" ]
        // no session: off
        for c in humanOnly do Assert.Equal(0, (code c).Code)
        let micro = (Lanes.discover (Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()) [] None).Lanes |> List.find (fun l -> l.Lane = "micro")
        let runDir = Path.Combine(root, ".specify", "workflows", "runs", "r1")
        Directory.CreateDirectory runDir |> ignore
        File.Copy(Path.Combine(micro.SourceDir, "workflow.yml"), Path.Combine(runDir, "workflow.yml"))
        let sdir = Path.Combine(root, "_code_agent", "s1")
        Directory.CreateDirectory sdir |> ignore
        File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"active","workflow":{"id":"pipeline-micro","run_id":"r1","status":"paused"}}""")
        let engine (status: string) =
            File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"STATUS","step_results":{}}""".Replace("STATUS", status))
        // paused (a card out or refused), running, failed (retry cap), aborted (gate reject): on
        for status in [ "paused"; "running"; "failed"; "aborted" ] do
            engine status
            Assert.True(Steps.agentStepsGuardedOf root sdir, status)
            for c in humanOnly do
                let r = code c
                Assert.Equal(2, r.Code)
                Assert.Contains("Bash command blocked", r.Err)
            Assert.Contains("human-only command", (code "reins step next s1 --retry implement --accept-protected").Err)
            for c in ordinary do Assert.Equal(0, (code c).Code)
        // the other hooks keep the old meaning: a failed run is not in progress
        engine "failed"
        Assert.Equal(Steps.NotInProgress, Steps.sessionKindOf root sdir)
        // completed: off again
        engine "completed"
        Assert.False(Steps.agentStepsGuardedOf root sdir)
        for c in humanOnly @ ordinary do Assert.Equal(0, (code c).Code))

// ---------------------------------------------------------------------------
// G2/G3 (seventh fix round of D): the guard from the per-user run locks only
// ---------------------------------------------------------------------------

type HookResultView = { Code: int; Err: string }

/// A project with a paused micro run r1 of session s1 (run copy, engine state, session twin) and, when `locked`, its
/// run lock in the per-user state. Runs `f root sdir runDir hook` inside the state directory.
let private withGuardedProject (locked: bool) (f: string -> string -> string -> (string -> JsonObject -> HookResultView) -> unit) =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            let project = Path.Combine(root, "p")
            Directory.CreateDirectory project |> ignore
            File.WriteAllText(Path.Combine(project, "pipeline.manifest.json"), """{"status":"ready","hosts":["claude"]}""")
            let micro = (Lanes.discover (Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()) [] None).Lanes |> List.find (fun l -> l.Lane = "micro")
            let runDir = Path.Combine(project, ".specify", "workflows", "runs", "r1")
            Directory.CreateDirectory runDir |> ignore
            File.Copy(Path.Combine(micro.SourceDir, "workflow.yml"), Path.Combine(runDir, "workflow.yml"))
            File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"failed","step_results":{}}""")
            let sdir = Path.Combine(project, "_code_agent", "s1")
            Directory.CreateDirectory(Path.Combine(sdir, "runs", "implement")) |> ignore
            File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"active","workflow":{"id":"pipeline-micro","run_id":"r1","status":"failed"}}""")
            if locked then
                Assert.Equal(Ok(), RunGuard.write project { lockWith RunGuard.attestHook [] [] with ProjectRoot = RunGuard.canonicalRoot project })
            let hook (event: string) (p: JsonObject) =
                p["cwd"] <- JsonValue.Create(project)
                let r = Hooks.handleIn 60_000 event (p.ToJsonString()) DateTime.UtcNow
                { Code = r.Code; Err = r.Err }
            f project sdir runDir hook))

let private bashPayload (command: string) =
    let p = JsonObject()
    p["tool_name"] <- JsonValue.Create("Bash")
    let input = JsonObject()
    input["command"] <- JsonValue.Create(command)
    p["tool_input"] <- input
    p

let private writePayload (file: string) (agent: bool) =
    let p = JsonObject()
    p["tool_name"] <- JsonValue.Create("Write")
    let input = JsonObject()
    input["file_path"] <- JsonValue.Create(file)
    p["tool_input"] <- input
    if agent then p["agent_id"] <- JsonValue.Create("a1")
    p

[<Fact>]
let ``G3 the Bash guard stays on from the run lock when the agent closes the session, deletes the engine state or breaks the run copy`` () =
    withGuardedProject true (fun project sdir runDir hook ->
        let blocked (c: string) = (hook "pre-bash" (bashPayload c)).Code = 2
        let probes = [ "reins step next s1 --retry implement"; "reins update"; "reins step next s1 --accept-protected"; "reins step close s1" ]
        for c in probes do Assert.True(blocked c, c)
        // the block names the release command of the guarded session
        Assert.Contains("reins step close s1", (hook "pre-bash" (bashPayload "reins update")).Err)
        Assert.False(blocked "git status")
        Assert.False(blocked "reins step next s1 --spec \"x\"")
        // session state.json says closed
        File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"closed"}""")
        for c in probes do Assert.True(blocked c, "closed: " + c)
        // engine state.json deleted
        File.Delete(Path.Combine(runDir, "state.json"))
        for c in probes do Assert.True(blocked c, "no engine state: " + c)
        // run copy unparsable, session folder gone
        File.WriteAllText(Path.Combine(runDir, "workflow.yml"), "{{{ not yaml")
        Directory.Delete(Path.Combine(project, "_code_agent"), true)
        for c in probes do Assert.True(blocked c, "unparsable run copy: " + c)
        // an engine state forged as completed does not end the run either: only the tool records that
        Directory.CreateDirectory sdir |> ignore
        File.WriteAllText(Path.Combine(sdir, "state.json"), """{"status":"active","workflow":{"id":"pipeline-micro","run_id":"r1","status":"completed"}}""")
        File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"completed","step_results":{}}""")
        Assert.True(blocked "reins update")
        // the tool recorded completion: off
        Assert.Equal(Ok(), RunGuard.markEnded project "s1" "r1" RunGuard.endedCompleted DateTime.UtcNow)
        Assert.Empty(RunGuard.openLocks project)
        for c in probes do Assert.False(blocked c, "completed: " + c))

[<Fact>]
let ``G3 a restart supersedes, step close releases; the guard is off once no lock is open`` () =
    withGuardedProject true (fun project sdir _ hook ->
        let blocked (c: string) = (hook "pre-bash" (bashPayload c)).Code = 2
        // a second run of the session (a restart) and a lock of another session
        Assert.Equal(Ok(), RunGuard.write project { lockWith RunGuard.attestHook [] [] with ProjectRoot = RunGuard.canonicalRoot project; RunId = "r2" })
        Assert.Equal(Ok(), RunGuard.write project { lockWith RunGuard.attestHook [] [] with ProjectRoot = RunGuard.canonicalRoot project; Session = "s2"; RunId = "q1" })
        Assert.Equal<(string * string) list>([ "s1", "r1"; "s1", "r2"; "s2", "q1" ], RunGuard.openLocks project)
        RunGuard.markEnded project "s1" "r1" RunGuard.endedSuperseded DateTime.UtcNow |> ignore
        // the first record counts
        RunGuard.markEnded project "s1" "r1" RunGuard.endedCompleted DateTime.UtcNow |> ignore
        Assert.Equal("superseded", (RunGuard.readEnded project "s1")["r1"] |> fst)
        Assert.Equal<(string * string) list>([ "s1", "r2"; "s2", "q1" ], RunGuard.openLocks project)
        // the human closes s1: its open lock is released and the session marked closed; s2 still keeps the guard on
        let text = Steps.closeSession project "s1" DateTime.UtcNow
        Assert.Contains("released run lock(s): r2", text)
        Assert.Contains("status\":\"closed", File.ReadAllText(Path.Combine(sdir, "state.json")).Replace(" ", ""))
        Assert.Contains("other sessions still hold open run locks (s2)", text)
        Assert.True(blocked "reins update")
        Assert.Contains("reins step close s2", (hook "pre-bash" (bashPayload "reins update")).Err)
        // an abandoned session whose folder is gone closes too
        let t2 = Steps.closeSession project "s2" DateTime.UtcNow
        Assert.Contains("no state.json to mark", t2)
        Assert.False(Directory.Exists(Path.Combine(project, "_code_agent", "s2")))
        Assert.Empty(RunGuard.openLocks project)
        Assert.False(blocked "reins update"))

[<Fact>]
let ``step close then a --spec restart reopens the session: the human's gate answer is recorded and the verdict accepted`` () =
    withTemp (fun root ->
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () ->
            hookFixture root RunGuard.attestHook |> ignore
            let sdir = Path.Combine(root, "_code_agent", "s1")
            let statusOf () =
                let o = JsonNode.Parse(File.ReadAllText(Path.Combine(sdir, "state.json"))).AsObject()
                o["status"].GetValue<string>()
            // the human closes the session: r1 released, state.json closed
            Steps.closeSession root "s1" t0 |> ignore
            Assert.Equal("closed", statusOf ())
            // the restart's new run r2 (twin and lock as `step next --spec` writes them), review-spec open
            Checkpoint.writeWorkflowTwin root "s1" "pipeline-micro" "r2" "paused" |> ignore
            let l2 = { lockWith RunGuard.attestHook [ openGate "review-spec" t0 ] [] with ProjectRoot = RunGuard.canonicalRoot root; RunId = "r2" }
            Assert.Equal(Ok(), RunGuard.write root l2)
            // before the fix: a closed session is not open, so the hook never sees r2's gate
            let r0 = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (t0.AddMinutes 1.0)
            Assert.DoesNotContain("recorded your answer", r0.Out)
            Assert.Empty(RunGuard.readAnswers root "s1" "r2")
            // the restart reopens it (what `step next --spec` does once the new run is locked)
            Assert.Equal(Some "closed", Steps.reopenSession root "s1" "r2" (t0.AddMinutes 2.0))
            Assert.Equal("in_progress", statusOf ())
            Assert.Contains("\"type\":\"session_reopened\"", File.ReadAllText(Path.Combine(sdir, "events.jsonl")).Replace(" ", ""))
            // an open session is left as it is
            Assert.Equal(None, Steps.reopenSession root "s1" "r2" (t0.AddMinutes 2.0))
            let r1 = Hooks.handleIn 60_000 "prompt-submit" (payload root "approve" false) (t0.AddMinutes 3.0)
            Assert.Contains("reins: recorded your answer: approve for review-spec", r1.Out)
            let a = Assert.Single(RunGuard.readAnswers root "s1" "r2")
            Assert.Equal("approve", a.Verdict)
            Assert.Equal(Ok "human-attested", Steps.verdictSource (Some l2) None (fun () -> RunGuard.readAnswers root "s1" "r2") "review-spec" "approve")))

[<Fact>]
let ``G3 legacy runs keep today's guard: no lock and a legacy run copy is off, a lock-less agent-step run is on`` () =
    withGuardedProject false (fun project sdir runDir hook ->
        let blocked (c: string) = (hook "pre-bash" (bashPayload c)).Code = 2
        // lock-less agent-step run (project files only): on, as before
        Assert.True(blocked "reins update")
        // a legacy run copy (no agent step): off, as before
        File.WriteAllText(Path.Combine(runDir, "workflow.yml"), "schema_version: \"1.0\"\nworkflow:\n  id: pipeline-micro\nsteps:\n  - id: g\n    type: gate\n    message: m\n")
        Assert.False(blocked "reins update"))

[<Fact>]
let ``G2 pre-edit blocks the per-user state and the tool-owned session files in a failed or aborted run, from the lock`` () =
  for status in [ "failed"; "aborted" ] do
    withGuardedProject true (fun project sdir runDir hook ->
        File.WriteAllText(Path.Combine(runDir, "state.json"), """{"run_id":"r1","workflow_id":"pipeline-micro","status":"STATUS","step_results":{}}""".Replace("STATUS", status))
        let stateFile = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId project, "s1", "r1.fp.json")
        let runJson = Path.Combine(sdir, "runs", "implement", "run.json")
        let code (file: string) (agent: bool) = (hook "pre-edit" (writePayload file agent)).Code
        // the engine is failed (not "in progress"): still blocked, for a subagent and the main session
        Assert.Equal(2, code stateFile true)
        Assert.Equal(2, code stateFile false)
        Assert.Contains("Only reins writes there", (hook "pre-edit" (writePayload stateFile true)).Err)
        Assert.Equal(2, code runJson true)
        // not widened: the agents' own session files and other files stay as before (failed = not in progress)
        Assert.Equal(0, code (Path.Combine(sdir, "runs", "implement", "handoff.json")) true)
        Assert.Equal(0, code (Path.Combine(project, "src", "a.txt")) true)
        Assert.Equal(0, code (Path.Combine(project, ".agents", "rules", "x.mdc")) false)
        // project files corrupted: still blocked
        File.WriteAllText(Path.Combine(sdir, "state.json"), "not json")
        Assert.Equal(2, code stateFile true)
        // released: off, but for the state, which the next session trusts (spec 021)
        Steps.closeSession project "s1" DateTime.UtcNow |> ignore
        Assert.Equal(2, code stateFile true)
        Assert.Equal(0, code runJson true))
