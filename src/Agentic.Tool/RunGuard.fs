module Agentic.Tool.RunGuard

// D1 gate ledger and D2 run lock (spec 014 increment D, third fix round; contracts/agent-step-and-cli.md "Run lock and
// gate ledger").
//
// Everything the engine reads while a run is in progress (its run copy `.specify/workflows/runs/<run>/workflow.yml`,
// `state.json`, installed lanes and overlays) is a project file an agent can write. So the tool keeps its own record
// OUTSIDE the project, in the per-user state directory (`Registry.userRunsDirectory`):
//   - the run lock: the hash of the engine's composed definition right after the run started, checked against the base
//     lane, and the ordered gate plan; every later `step next` / `step done` / resume requires the same hash;
//   - the gate ledger: the verdict the human gave on each gate card, written by the tool before it passes the verdict
//     to the engine. A gate the engine passed without a ledger verdict is caught before the next card.
// Pure parts (gate plan, required gates, JSON) are unit-tested (RunGuardTests.fs); the IO is the read/write of one file.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

// ---------------------------------------------------------------------------
// Project id and file location
// ---------------------------------------------------------------------------

/// The canonical text of a project root: links followed, spelled as on disk, NFC, forward slashes, no trailing
/// separator. `/tmp/p` and `/private/tmp/p`, `P` and `p` on a case-insensitive disk, `p/` and a linked root give one text.
let canonicalRoot (root: string) : string =
    let real = try PathSafety.onDiskCase (PathSafety.realPath root) with _ -> Path.GetFullPath root
    real.Normalize(NormalizationForm.FormC).Replace('\\', '/').TrimEnd('/')

let private sha256Hex (bytes: byte[]) : string =
    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()

/// Stable id of a project in the per-user state: the first 32 hex digits of SHA-256 of `canonicalRoot`.
let projectId (root: string) : string =
    (sha256Hex (Encoding.UTF8.GetBytes(canonicalRoot root))).Substring(0, 32)

let private safeName = Regex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.Compiled)

/// `<state>/runs/<project-id>/<session>/<engine-run-id>.json`; None for a session or run id that is not a plain name.
let lockPath (root: string) (session: string) (runId: string) : string option =
    if safeName.IsMatch session && safeName.IsMatch runId then
        Some(Path.Combine(Registry.userRunsDirectory (), projectId root, session, runId + ".json"))
    else None

/// SHA-256 of a file's bytes; None when it cannot be read.
let fileHash (path: string) : string option =
    try (if File.Exists path then Some(sha256Hex (File.ReadAllBytes path)) else None) with _ -> None

// ---------------------------------------------------------------------------
// Record
// ---------------------------------------------------------------------------

type LedgerEntry =
    { Gate: string
      Verdict: string
      At: string
      /// `step done` (the human's answer through the tool).
      Source: string }

/// A gate card `step next` issued and no ledger verdict closed yet (D4). `IssuedAt` is ISO-8601 round-trip ("o").
type OpenGate =
    { Gate: string
      Options: string list
      IssuedAt: string
      /// P3 (X5): the Claude Code chat (`session_id`) that ran the `step next` issuing the card, when the pre-bash hook
      /// saw it; None = not bound (any chat of the project may answer).
      Chat: string option }

/// Attest modes pinned at run start (D4): `hook` = the lane host is Claude Code and our UserPromptSubmit hook is
/// installed, so a gate verdict needs the human's answer recorded by `hook prompt-submit`; `none` = any other host.
let attestHook = "hook"
let attestNone = "none"

type RunLock =
    { ProjectRoot: string
      Session: string
      RunId: string
      WorkflowId: string
      /// `locked` (may run) or `refused` (the run copy failed the check; the run is never resumed by the tool).
      Status: string
      Reason: string option
      /// SHA-256 of `.specify/workflows/runs/<run>/workflow.yml` when the run was locked.
      Hash: string
      /// Gate ids of the locked definition in order.
      Gates: string list
      /// `if` results the tool has seen in the engine state (a later different value is tampering).
      Conditions: (string * bool) list
      Ledger: LedgerEntry list
      CreatedAt: string
      /// `hook` | `none` (a lock written before D4 has no field: `none`).
      Attest: string
      /// `orchestration.gate_words` of the manifest at run start: option -> extra words (NFC, lower case).
      GateWords: (string * string list) list
      OpenGates: OpenGate list }

let private str (o: JsonObject) (k: string) : string option =
    match o[k] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s when not (isNull s) -> Some s
        | _ -> None
    | _ -> None

let toJson (l: RunLock) : JsonObject =
    let o = JsonObject()
    o["version"] <- JsonValue.Create(1)
    o["project_root"] <- JsonValue.Create(l.ProjectRoot)
    o["session"] <- JsonValue.Create(l.Session)
    o["engine_run_id"] <- JsonValue.Create(l.RunId)
    o["workflow_id"] <- JsonValue.Create(l.WorkflowId)
    o["status"] <- JsonValue.Create(l.Status)
    match l.Reason with
    | Some r -> o["reason"] <- JsonValue.Create(r)
    | None -> ()
    o["run_copy_sha256"] <- JsonValue.Create(l.Hash)
    let gates = JsonArray()
    for g in l.Gates do gates.Add(JsonValue.Create(g))
    o["gates"] <- gates
    let conds = JsonObject()
    for (k, v) in l.Conditions do conds[k] <- JsonValue.Create(v)
    o["conditions"] <- conds
    let ledger = JsonArray()
    for e in l.Ledger do
        let x = JsonObject()
        x["gate"] <- JsonValue.Create(e.Gate)
        x["verdict"] <- JsonValue.Create(e.Verdict)
        x["at"] <- JsonValue.Create(e.At)
        x["source"] <- JsonValue.Create(e.Source)
        ledger.Add(x)
    o["ledger"] <- ledger
    o["created_at"] <- JsonValue.Create(l.CreatedAt)
    o["attest"] <- JsonValue.Create(l.Attest)
    let words = JsonObject()
    for (opt, ws) in l.GateWords do
        let a = JsonArray()
        for w in ws do a.Add(JsonValue.Create(w))
        words[opt] <- a
    o["gate_words"] <- words
    let opens = JsonArray()
    for g in l.OpenGates do
        let x = JsonObject()
        x["gate"] <- JsonValue.Create(g.Gate)
        let a = JsonArray()
        for opt in g.Options do a.Add(JsonValue.Create(opt))
        x["options"] <- a
        x["issued_at"] <- JsonValue.Create(g.IssuedAt)
        match g.Chat with
        | Some c -> x["chat"] <- JsonValue.Create(c)
        | None -> ()
        opens.Add(x)
    o["open_gates"] <- opens
    o

let ofJson (o: JsonObject) : RunLock option =
    match str o "engine_run_id", str o "status", str o "run_copy_sha256" with
    | Some rid, Some status, Some hash ->
        let stringsOf (n: JsonNode | null) =
            match n with
            | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None) |> Seq.toList
            | _ -> []
        let strings (k: string) = stringsOf o[k]
        let words =
            match o["gate_words"] with
            | :? JsonObject as w -> w |> Seq.map (fun (KeyValue(k, v)) -> k, stringsOf v) |> Seq.toList
            | _ -> []
        let opens =
            match o["open_gates"] with
            | :? JsonArray as a ->
                a
                |> Seq.choose (fun n ->
                    match n with
                    | :? JsonObject as x ->
                        match str x "gate", str x "issued_at" with
                        | Some g, Some at -> Some { Gate = g; Options = stringsOf x["options"]; IssuedAt = at; Chat = str x "chat" }
                        | _ -> None
                    | _ -> None)
                |> Seq.toList
            | _ -> []
        let conds =
            match o["conditions"] with
            | :? JsonObject as c ->
                c
                |> Seq.choose (fun (KeyValue(k, v)) ->
                    match v with
                    | :? JsonValue as x when x.GetValueKind() = JsonValueKind.True -> Some(k, true)
                    | :? JsonValue as x when x.GetValueKind() = JsonValueKind.False -> Some(k, false)
                    | _ -> None)
                |> Seq.toList
            | _ -> []
        let ledger =
            match o["ledger"] with
            | :? JsonArray as a ->
                a
                |> Seq.choose (fun n ->
                    match n with
                    | :? JsonObject as x ->
                        match str x "gate", str x "verdict" with
                        | Some g, Some v -> Some { Gate = g; Verdict = v; At = defaultArg (str x "at") ""; Source = defaultArg (str x "source") "" }
                        | _ -> None
                    | _ -> None)
                |> Seq.toList
            | _ -> []
        Some
            { ProjectRoot = defaultArg (str o "project_root") ""
              Session = defaultArg (str o "session") ""
              RunId = rid
              WorkflowId = defaultArg (str o "workflow_id") ""
              Status = status
              Reason = str o "reason"
              Hash = hash
              Gates = strings "gates"
              Conditions = conds
              Ledger = ledger
              CreatedAt = defaultArg (str o "created_at") ""
              Attest = (if str o "attest" = Some attestHook then attestHook else attestNone)
              GateWords = words
              OpenGates = opens }
    | _ -> None

let private indented = JsonSerializerOptions(WriteIndented = true)

/// The lock of a run: Ok None when there is none, Error when the file exists but is unreadable or names another run.
let read (root: string) (session: string) (runId: string) : Result<RunLock option, string> =
    match lockPath root session runId with
    | None -> Error $"session '{session}' or engine run '{runId}' is not a plain name; no run lock can exist for it"
    | Some p when not (File.Exists p) -> Ok None
    | Some p ->
        try
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                match ofJson o with
                | Some l when l.RunId = runId -> Ok(Some l)
                | _ -> Error $"the run lock {p} is not a lock of run {runId}"
            | _ -> Error $"the run lock {p} is not a JSON object"
        with ex -> Error $"the run lock {p} is unreadable: {ex.Message}"

let write (root: string) (l: RunLock) : Result<unit, string> =
    match lockPath root l.Session l.RunId with
    | None -> Error "run lock path refused"
    | Some p -> Registry.writeUserState p ((toJson l).ToJsonString(indented) + "\n")

// ---------------------------------------------------------------------------
// Gate plan (pure over the locked definition)
// ---------------------------------------------------------------------------

/// One gate of a lane with the `if` branches it sits in: (if id, Some true = then, Some false = else, None = a switch
/// case) and the options that reject.
type GateRef =
    { Id: string
      Conditions: (string * bool option) list
      RejectOptions: string list }

let private kindOf (m: YamlMappingNode) = defaultArg (tryScalar m "type") ""
let private idOf (m: YamlMappingNode) = defaultArg (tryScalar m "id") ""

let private mappings (s: YamlSequenceNode) =
    [ for n in s.Children do
          match n with
          | :? YamlMappingNode as m -> yield m
          | _ -> () ]

/// Bodies of a step (`then`, `else`, `steps`, `default`, `cases.<k>`, the fan-out template as `step`).
let private bodies (m: YamlMappingNode) : (string * YamlMappingNode list) list =
    LaneOverlays.nestedLists m
    @ (match tryMapping m "step" with Some t -> [ "step", [ t ] ] | None -> [])

let private rejectOptionsOf (m: YamlMappingNode) =
    let opts =
        match trySequence m "options" with
        | Some s -> s.Children |> Seq.map scalarText |> Seq.toList
        | None -> [ "approve"; "reject" ]
    opts |> List.filter (fun o -> let l = o.ToLowerInvariant() in l = "reject" || l = "abort")

let private condFor (m: YamlMappingNode) (label: string) : (string * bool option) option =
    match kindOf m, label with
    | "if", "then" -> Some(idOf m, Some true)
    | "if", "else" -> Some(idOf m, Some false)
    | "switch", _ -> Some(idOf m, None)
    | _ -> None

let rec private gatesIn (conds: (string * bool option) list) (m: YamlMappingNode) : GateRef list =
    if kindOf m = "gate" then [ { Id = idOf m; Conditions = conds; RejectOptions = rejectOptionsOf m } ]
    else
        [ for (label, body) in bodies m do
              let c = match condFor m label with Some x -> conds @ [ x ] | None -> conds
              for s in body do yield! gatesIn c s ]

let rec private containsId (id: string) (m: YamlMappingNode) : bool =
    idOf m = id || bodies m |> List.exists (fun (_, b) -> b |> List.exists (containsId id))

let private topSteps (wf: YamlMappingNode) = match trySequence wf "steps" with Some s -> mappings s | None -> []

/// Every gate of the definition in execution order with its branches.
let gatePlan (wf: YamlMappingNode) : GateRef list = topSteps wf |> List.collect (gatesIn [])

/// The gates that must have been answered before the step whose definition id is `target` runs (D1): every gate of
/// an earlier top-level step (whole subtree), and on the way down to `target` every gate of an earlier sibling in the
/// same body. Returns the gates and whether `target` is in the definition. `None`: the whole run (every gate).
let requiredBefore (wf: YamlMappingNode) (target: string option) : GateRef list * bool =
    let rec walk (steps: YamlMappingNode list) : GateRef list * bool =
        let rec go (rest: YamlMappingNode list) (acc: GateRef list) =
            match rest with
            | [] -> acc, false
            | m :: tail ->
                match target with
                | Some t when idOf m = t -> acc, true
                | Some t when containsId t m ->
                    let inner =
                        bodies m |> List.tryPick (fun (_, b) -> if b |> List.exists (containsId t) then Some(walk b) else None)
                    match inner with
                    | Some(gs, found) -> acc @ gs, found
                    | None -> acc, false
                | _ -> go tail (acc @ gatesIn [] m)
        go steps []
    walk (topSteps wf)

/// D1 (pure): the gates of `refs` that are required in this run and have no proceeding verdict in the ledger. A gate in
/// an `if` branch is required when every enclosing `if` took that branch, or has no recorded result (fail closed); a
/// gate in a switch case when the engine ran it. A verdict proceeds when it is not a rejecting option.
let missingGates
    (refs: GateRef list)
    (conditionOf: string -> bool option)
    (engineRan: string -> bool)
    (ledger: LedgerEntry list)
    : string list =
    [ for r in refs do
          let required =
              r.Conditions
              |> List.forall (fun (ifId, branch) ->
                  match branch with
                  | Some b ->
                      match conditionOf ifId with
                      | Some c -> c = b
                      | None -> true
                  | None -> engineRan r.Id)
          if required then
              match ledger |> List.filter (fun e -> e.Gate = r.Id) |> List.tryLast with
              | Some e when not (r.RejectOptions |> List.exists (fun o -> String.Equals(o, e.Verdict, StringComparison.OrdinalIgnoreCase))) -> ()
              | _ -> yield r.Id ]

/// The latest ledger verdict of one gate.
let verdictOf (l: RunLock) (gate: string) : string option =
    l.Ledger |> List.filter (fun e -> e.Gate = gate) |> List.tryLast |> Option.map (fun e -> e.Verdict)

/// D2 (pure): new `if` results to pin into the lock, or the first one that differs from a pinned value.
let pinConditions (l: RunLock) (seen: (string * bool) list) : Result<(string * bool) list, string> =
    let pinned = Map.ofList l.Conditions
    match seen |> List.tryFind (fun (k, v) -> match Map.tryFind k pinned with Some p -> p <> v | None -> false) with
    | Some(k, v) -> Error $"the engine state now says the condition of '{k}' was {v}, but it was {not v} when the tool last saw it"
    | None -> Ok(seen |> List.filter (fun (k, _) -> not (pinned.ContainsKey k)))

// ---------------------------------------------------------------------------
// D4: human-attested gate verdicts (contracts/agent-step-and-cli.md "Human-attested gate verdicts")
//
// On Claude Code the UserPromptSubmit hook runs only when the human sends a message. `hook prompt-submit` records the
// human's answer to an open gate in `<state>/runs/<project-id>/<session>/<engine-run-id>.answers.json` (written only by
// the hook; the lock stays written only by `step next` / `step done` under the session lock). `step done` on a run
// pinned `attest: hook` accepts a verdict only when the latest answer for that gate, given after the card was issued,
// names the same option; the ledger entry it writes (`source: human-attested`) consumes it.
// ---------------------------------------------------------------------------

type Attestation =
    { RunId: string
      Gate: string
      /// The option the human answered; `""` marks a withdrawal (a later message that was not an exact answer).
      Verdict: string
      /// ISO-8601 round-trip ("o").
      At: string
      /// SHA-256 of the NFC prompt; the prompt text itself is never stored.
      PromptHash: string
      /// P3 (X5): the Claude Code `session_id` of the chat the message came from (None: the payload had none).
      Chat: string option }

/// `<state>/runs/<project-id>/<session>/<engine-run-id>.answers.json`; None for a name that is not plain.
let answersPath (root: string) (session: string) (runId: string) : string option =
    if safeName.IsMatch session && safeName.IsMatch runId then
        Some(Path.Combine(Registry.userRunsDirectory (), projectId root, session, runId + ".answers.json"))
    else None

/// Answers kept per run (the oldest are dropped).
let answersCap = 50

let answersToJson (xs: Attestation list) : JsonObject =
    let o = JsonObject()
    o["version"] <- JsonValue.Create(1)
    let arr = JsonArray()
    for a in xs do
        let x = JsonObject()
        x["engine_run_id"] <- JsonValue.Create(a.RunId)
        x["gate"] <- JsonValue.Create(a.Gate)
        x["verdict"] <- JsonValue.Create(a.Verdict)
        if a.Verdict = "" then x["withdrawn"] <- JsonValue.Create(true)
        x["at"] <- JsonValue.Create(a.At)
        x["prompt_hash"] <- JsonValue.Create(a.PromptHash)
        match a.Chat with
        | Some c -> x["chat"] <- JsonValue.Create(c)
        | None -> ()
        arr.Add(x)
    o["answers"] <- arr
    o

let answersOfJson (o: JsonObject) : Attestation list =
    match o["answers"] with
    | :? JsonArray as a ->
        a
        |> Seq.choose (fun n ->
            match n with
            | :? JsonObject as x ->
                match str x "engine_run_id", str x "gate", str x "verdict", str x "at" with
                | Some r, Some g, Some v, Some at ->
                    Some { RunId = r; Gate = g; Verdict = v; At = at; PromptHash = defaultArg (str x "prompt_hash") ""; Chat = str x "chat" }
                | _ -> None
            | _ -> None)
        |> Seq.toList
    | _ -> []

/// The recorded answers of a run; [] when there are none or the file is unreadable.
let readAnswers (root: string) (session: string) (runId: string) : Attestation list =
    match answersPath root session runId with
    | Some p when File.Exists p ->
        try
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o -> answersOfJson o |> List.filter (fun a -> a.RunId = runId)
            | _ -> []
        with _ -> []
    | _ -> []

/// Append one answer (hook only).
let appendAnswer (root: string) (session: string) (a: Attestation) : Result<unit, string> =
    match answersPath root session a.RunId with
    | None -> Error "answers path refused"
    | Some p ->
        let all = readAnswers root session a.RunId @ [ a ]
        let kept = if all.Length > answersCap then List.skip (all.Length - answersCap) all else all
        Registry.writeUserState p ((answersToJson kept).ToJsonString(indented) + "\n")

let promptHash (prompt: string) : string =
    sha256Hex (Encoding.UTF8.GetBytes(prompt.Normalize(NormalizationForm.FormC)))

let parseTime (s: string) : DateTime option =
    match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
    | true, d -> Some(d.ToUniversalTime())
    | _ -> None

/// NFC, trimmed, lower case (invariant): the form prompts and gate words are compared in.
let normWord (s: string) : string = s.Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant()

// ---------------------------------------------------------------------------
// P3 (fifth fix round of D): exact answers. A message counts as an answer only when, after trimming whitespace and
// trailing `.`/`!`, it is exactly one option word or alias, optionally with the open gate's id and/or its session name
// (any order), and nothing else. Negations, questions, quotes, pasted logs and sentences record nothing.
// ---------------------------------------------------------------------------

/// Built-in aliases for a gate whose options are exactly approve and reject (case-insensitive); none otherwise.
let builtinAliases (options: string list) : (string * string list) list =
    match options |> List.map normWord |> List.sort with
    | [ "approve"; "reject" ] ->
        [ "approve", [ "approved"; "yes"; "ok"; "lgtm"; "так"; "схвалюю" ]
          "reject", [ "rejected"; "no"; "ні"; "відхиляю" ] ]
    | _ -> []

/// The words that answer `option`: the option name itself, the built-in aliases (approve/reject gates) and the
/// manifest's `gate_words` for it (each an exact word or phrase, NFC lower case).
let wordsFor (options: string list) (gateWords: (string * string list) list) (option: string) : string list =
    let extra (table: (string * string list) list) =
        table |> List.filter (fun (k, _) -> normWord k = normWord option) |> List.collect snd
    (option :: extra (builtinAliases options) @ extra gateWords)
    |> List.map normWord
    |> List.filter (fun w -> w <> "")
    |> List.distinct

let private ws = [| ' '; '\t'; '\n'; '\r'; ' ' |]

/// The message as compared: NFC, lower case, trimmed of whitespace and trailing `.`/`!`.
let answerText (prompt: string) : string =
    let mutable t = prompt.Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant()
    while t.Length > 0 && (t.EndsWith(".") || t.EndsWith("!") || Char.IsWhiteSpace(t[t.Length - 1])) do
        t <- t.Substring(0, t.Length - 1)
    t.Trim()

let private tokensOf (s: string) = s.Split(ws, StringSplitOptions.RemoveEmptyEntries) |> Array.toList

/// The option a message answers for one gate (pure): Some(option, named) when the message is exactly one answer word
/// (or alias phrase) plus at most the gate id and the session name, each at most once (`named` = one of them was given).
/// None for anything else, also when the words of two options fit.
let exactAnswer (options: string list) (gateWords: (string * string list) list) (gate: string) (session: string) (prompt: string) : (string * bool) option =
    let toks = tokensOf (answerText prompt)
    let names = [ normWord gate; normWord session ] |> List.filter (fun n -> n <> "")
    // The rest is a sub-multiset of the names (each name at most once).
    let rec onlyNames (rest: string list) (left: string list) =
        match rest with
        | [] -> true
        | t :: tail ->
            match left |> List.tryFindIndex (fun n -> n = t) with
            | Some i -> onlyNames tail (List.removeAt i left)
            | None -> false
    let fits (word: string) : bool option =
        let w = tokensOf word
        let n = w.Length
        if n = 0 || n > toks.Length then None
        else
            [ 0 .. toks.Length - n ]
            |> List.tryPick (fun i ->
                if List.take n (List.skip i toks) = w then
                    let rest = List.take i toks @ List.skip (i + n) toks
                    if onlyNames rest names then Some(not rest.IsEmpty) else None
                else None)
    let hits =
        options
        |> List.choose (fun o -> wordsFor options gateWords o |> List.tryPick fits |> Option.map (fun named -> o, named))
    match hits with
    | [ hit ] -> Some hit
    | _ -> None

/// One open gate of the project as the hook sees it: session, engine run, the gate, the run's gate words, and the
/// latest answer recorded for it since its card was issued (None, or a withdrawal: no answer pending).
type OpenTarget =
    { Session: string
      RunId: string
      Open: OpenGate
      Words: (string * string list) list
      Pending: Attestation option }

/// What the hook does with one human message (pure).
type PromptOutcome =
    { /// Answers to append: (target, option).
      Records: (OpenTarget * string) list
      /// Pending answers this message withdraws: (target, the withdrawn option).
      Withdrawals: (OpenTarget * string) list
      /// The lines the hook adds to the card (one per open gate shown, at most three summary lines).
      Lines: string list }

/// Only gates whose card was issued in the last 24 hours compete for a bare answer.
let recentHours = 24.0

let ageText (issued: DateTime) (now: DateTime) : string =
    let m = max 0.0 (now - issued).TotalMinutes
    if m < 60.0 then $"{int m} min" elif m < 48.0 * 60.0 then $"{int (m / 60.0)} h" else $"{int (m / 1440.0)} d"

let replyJust (options: string list) = "reply with just: " + String.Join(" | ", options)

/// P3 (pure): the decision for one message from chat `chat` at `now` over the project's open gates.
/// - A gate bound to another chat (X5) is never answered from this one.
/// - A message names a gate or session only through `exactAnswer` (X4): naming another gate records nothing here.
/// - Several gates: a bare answer applies only when exactly one gate's card is from the last 24 hours (U3).
/// - Withdrawal (X2): a message that is no exact answer for any gate withdraws this chat's pending answers.
let decidePrompt (targets: OpenTarget list) (chat: string option) (now: DateTime) (prompt: string) : PromptOutcome =
    let eligible, elsewhere = targets |> List.partition (fun t -> t.Open.Chat.IsNone || t.Open.Chat = chat)
    let issued (t: OpenTarget) = parseTime t.Open.IssuedAt |> Option.defaultValue now
    let isRecent (t: OpenTarget) = (now - issued t).TotalHours <= recentHours
    let matches =
        eligible
        |> List.choose (fun t -> exactAnswer t.Open.Options t.Words t.Open.Gate t.Session prompt |> Option.map (fun (v, named) -> t, v, named))
    let candidates = matches |> List.filter (fun (t, _, named) -> named || isRecent t)
    let records =
        match candidates with
        | [ (t, v, _) ] -> [ t, v ]
        | _ -> []
    let ambiguous = candidates.Length > 1
    let onlyOld = candidates.IsEmpty && not matches.IsEmpty
    let withdrawals =
        if not matches.IsEmpty then []
        else
            eligible
            |> List.choose (fun t ->
                match t.Pending with
                | Some a when a.Verdict <> "" && a.Chat = chat -> Some(t, a.Verdict)
                | _ -> None)
    let many = targets.Length > 1
    let label (t: OpenTarget) = if many then $"{t.Open.Gate} (session {t.Session}, card issued {ageText (issued t) now} ago)" else t.Open.Gate
    let same (a: OpenTarget) (b: OpenTarget) = a.Session = b.Session && a.RunId = b.RunId && a.Open.Gate = b.Open.Gate
    let pendingOf (t: OpenTarget) = t.Pending |> Option.filter (fun a -> a.Verdict <> "")
    let lineFor (t: OpenTarget) =
        match records |> List.tryFind (fun (r, _) -> same r t), withdrawals |> List.tryFind (fun (w, _) -> same w t), pendingOf t with
        | Some(_, v), _, _ -> $"agentic-tool: recorded your answer: {v} for {label t}"
        | None, Some(_, v), _ -> $"agentic-tool: open gate: {label t} — your earlier answer ({v}) was withdrawn; {replyJust t.Open.Options}"
        | None, None, Some a -> $"agentic-tool: recorded your answer: {a.Verdict} for {label t}"
        | None, None, None -> $"agentic-tool: open gate: {label t} — nothing recorded from this message; {replyJust t.Open.Options}"
    let touched (t: OpenTarget) =
        records |> List.exists (fun (r, _) -> same r t) || withdrawals |> List.exists (fun (w, _) -> same w t) || (pendingOf t).IsSome
    let shown, older = eligible |> List.partition (fun t -> isRecent t || touched t)
    let example (t: OpenTarget) =
        let first = List.tryHead t.Open.Options |> Option.defaultValue "approve"
        $"\"{t.Session} {t.Open.Gate} {first}\""
    let lines =
        [ for t in shown do yield lineFor t
          if not older.IsEmpty then
              let xs = older |> List.map (fun t -> $"{t.Open.Gate} (session {t.Session}, {ageText (issued t) now})")
              yield $"""agentic-tool: older open gates, answered only by name (e.g. {example older.Head}): {String.Join(", ", xs)}"""
          if ambiguous then
              let (t, _, _) = candidates.Head
              yield $"agentic-tool: several gates opened in the last 24 hours; nothing was recorded. Name the session or the gate, e.g. {example t}"
          elif onlyOld then
              let (t, _, _) = matches.Head
              yield $"agentic-tool: no gate card from the last 24 hours; nothing was recorded. Name the session or the gate, e.g. {example t}"
          for t in elsewhere do
              yield $"agentic-tool: gate {t.Open.Gate} (session {t.Session}) waits for an answer in the chat that runs that session; nothing recorded from this message" ]
    { Records = records; Withdrawals = withdrawals; Lines = lines }

/// The latest answer (or withdrawal) of a run's gate after its card was issued, from the chat the card is bound to
/// (any chat when unbound). Pure.
let latestAnswer (lock: RunLock) (answers: Attestation list) (gate: string) : Attestation option =
    match lock.OpenGates |> List.tryFind (fun g -> g.Gate = gate) with
    | None -> None
    | Some og ->
        match parseTime og.IssuedAt with
        | None -> None
        | Some issued ->
            answers
            |> List.choose (fun a ->
                match parseTime a.At with
                | Some at when a.RunId = lock.RunId && a.Gate = gate && at > issued && (og.Chat.IsNone || a.Chat = og.Chat) -> Some(at, a)
                | _ -> None)
            |> List.sortBy fst
            |> List.tryLast
            |> Option.map snd

/// The human's answer that may close `gate` of `lock` (pure): `latestAnswer` unless it is a withdrawal.
let attestationFor (lock: RunLock) (answers: Attestation list) (gate: string) : Attestation option =
    latestAnswer lock answers gate |> Option.filter (fun a -> a.Verdict <> "")

/// The gates that have an issued card and no ledger verdict yet.
let openGatesOf (lock: RunLock) : OpenGate list =
    lock.OpenGates |> List.filter (fun g -> (verdictOf lock g.Gate).IsNone)

/// `orchestration.gate_words` of a manifest: `{ option: [word, ...] }` (a single string is one word), NFC lower case.
let gateWordsOf (manifest: JsonObject option) : (string * string list) list =
    match manifest |> Option.map (fun m -> m["orchestration"]) with
    | Some(:? JsonObject as o) ->
        match o["gate_words"] with
        | :? JsonObject as w ->
            [ for KeyValue(k, v) in w do
                  let ws =
                      match v with
                      | :? JsonArray as a ->
                          a
                          |> Seq.choose (fun n -> match n with :? JsonValue as x -> (match x.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None)
                          |> Seq.toList
                      | :? JsonValue as x -> (match x.TryGetValue<string>() with | true, s -> [ s ] | _ -> [])
                      | _ -> []
                  let ws = ws |> List.map normWord |> List.filter (fun s -> s <> "") |> List.distinct
                  if not ws.IsEmpty then yield normWord k, ws ]
        | _ -> []
    | _ -> []

// ---------------------------------------------------------------------------
// P2 (fifth fix round of D): the legacy cut-off. `apply`/`update` (and the first `step next`) of a build with agent
// steps write once per project `<state>/runs/<project-id>/project.json` with `agent_steps_since` and the engine run ids
// that existed then (`legacy_runs`). A run without a lock is legacy only when its id is in that list: the engine's own
// `created_at` is in a project file an agent can write, so it is checked too but never trusted alone.
// ---------------------------------------------------------------------------

type ProjectMarker =
    { AgentStepsSince: string
      LegacyRuns: string list }

let markerPath (root: string) : string = Path.Combine(Registry.userRunsDirectory (), projectId root, "project.json")

let readMarker (root: string) : ProjectMarker option =
    try
        let p = markerPath root
        if File.Exists p then
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                match str o "agent_steps_since" with
                | Some since ->
                    let runs =
                        match o["legacy_runs"] with
                        | :? JsonArray as a ->
                            a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None) |> Seq.toList
                        | _ -> []
                    Some { AgentStepsSince = since; LegacyRuns = runs }
                | None -> None
            | _ -> None
        else None
    with _ -> None

/// The engine run ids on disk now (`.specify/workflows/runs/<id>/`).
let engineRunIdsOnDisk (root: string) : string list =
    let dir = Path.Combine(root, ".specify", "workflows", "runs")
    try
        if Directory.Exists dir then Directory.GetDirectories dir |> Array.map Path.GetFileName |> Array.choose Option.ofObj |> Array.sort |> Array.toList
        else []
    with _ -> []

/// Write the marker once (an existing one is never changed). Returns the marker in force.
let ensureMarker (root: string) (now: DateTime) : ProjectMarker option =
    match readMarker root with
    | Some m -> Some m
    | None ->
        let m = { AgentStepsSince = now.ToUniversalTime().ToString("o"); LegacyRuns = engineRunIdsOnDisk root }
        let o = JsonObject()
        o["version"] <- JsonValue.Create(1)
        o["project_root"] <- JsonValue.Create(canonicalRoot root)
        o["agent_steps_since"] <- JsonValue.Create(m.AgentStepsSince)
        let a = JsonArray()
        for r in m.LegacyRuns do a.Add(JsonValue.Create(r))
        o["legacy_runs"] <- a
        match Registry.writeUserState (markerPath root) (o.ToJsonString(indented) + "\n") with
        | Ok() -> Some m
        | Error _ -> None

/// P2 (pure): may a run without a lock be resumed as legacy? Only one that existed when the marker was written
/// (and, when the engine state says when it was created, created before `agent_steps_since`). No marker: the project
/// was never updated by a build with agent steps, so its runs are legacy.
let legacyAllowed (marker: ProjectMarker option) (runId: string) (createdAt: string option) : bool =
    match marker with
    | None -> true
    | Some m ->
        let listed = List.contains runId m.LegacyRuns
        let before =
            match createdAt |> Option.bind parseTime, parseTime m.AgentStepsSince with
            | Some c, Some since -> c < since
            | _ -> true
        listed && before

// ---------------------------------------------------------------------------
// P3 (X5): the chat that drives a pipeline session. The pre-bash hook sees `agentic-tool step next <session>` in a
// Bash call with the chat's `session_id` and writes `<state>/runs/<project-id>/<session>/chat.json`; the `step next`
// that runs right after binds the gate card it issues to that chat. A binding older than `chatBindingSeconds` (the
// orchestrator ran `step next` some other way) binds nothing.
// ---------------------------------------------------------------------------

let chatBindingSeconds = 120.0

let chatPath (root: string) (session: string) : string option =
    if safeName.IsMatch session then Some(Path.Combine(Registry.userRunsDirectory (), projectId root, session, "chat.json")) else None

let writeChatBinding (root: string) (session: string) (chat: string) (now: DateTime) : Result<unit, string> =
    match chatPath root session with
    | None -> Error "session name refused"
    | Some p ->
        let o = JsonObject()
        o["chat"] <- JsonValue.Create(chat)
        o["at"] <- JsonValue.Create(now.ToUniversalTime().ToString("o"))
        Registry.writeUserState p (o.ToJsonString() + "\n")

/// The chat bound to a session right now: written within `chatBindingSeconds` before `now`.
let chatBinding (root: string) (session: string) (now: DateTime) : string option =
    try
        match chatPath root session with
        | Some p when File.Exists p ->
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                match str o "chat", str o "at" |> Option.bind parseTime with
                | Some c, Some at when (now.ToUniversalTime() - at).TotalSeconds <= chatBindingSeconds && (now.ToUniversalTime() - at).TotalSeconds >= -5.0 -> Some c
                | _ -> None
            | _ -> None
        | _ -> None
    with _ -> None

// ---------------------------------------------------------------------------
// G3 (seventh fix round of D): the guard state from per-user state only. A run lock is "open" until the tool itself
// records in `<state>/runs/<project-id>/<session>/session.ended.json` that its run completed (`step next`/`step done`
// saw the engine `completed` with every gate in the ledger), was superseded by a restart, or was released by the
// human's `step close`. The Bash guard and the pre-edit state blocks are on while any lock of the project is open.
// Project files (session state.json, the run copy, the engine state) can never switch it off.
// ---------------------------------------------------------------------------

let endedCompleted = "completed"
let endedSuperseded = "superseded"
let endedReleased = "released"

/// `<state>/runs/<project-id>/<session>/session.ended.json` (two dots: never read as a `<run>.json` lock).
let endedPath (root: string) (session: string) : string option =
    if safeName.IsMatch session then Some(Path.Combine(Registry.userRunsDirectory (), projectId root, session, "session.ended.json")) else None

/// runId -> (how, at) of one session's ended runs. Empty when there are none or the file is unreadable.
let readEnded (root: string) (session: string) : Map<string, string * string> =
    try
        match endedPath root session with
        | Some p when File.Exists p ->
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                match o["runs"] with
                | :? JsonObject as runs ->
                    runs
                    |> Seq.choose (fun (KeyValue(k, v)) ->
                        match v with
                        | :? JsonObject as x -> str x "how" |> Option.map (fun h -> k, (h, defaultArg (str x "at") ""))
                        | _ -> None)
                    |> Map.ofSeq
                | _ -> Map.empty
            | _ -> Map.empty
        | _ -> Map.empty
    with _ -> Map.empty

/// Record that the tool saw `runId` of `session` end (`how`: completed | superseded | released). An existing record is
/// kept (the first observation counts).
let markEnded (root: string) (session: string) (runId: string) (how: string) (now: DateTime) : Result<unit, string> =
    match endedPath root session with
    | None -> Error "session name refused"
    | Some p ->
        let current = readEnded root session
        if current.ContainsKey runId then Ok()
        else
            let all = Map.add runId (how, now.ToUniversalTime().ToString("o")) current
            let o = JsonObject()
            o["version"] <- JsonValue.Create(1)
            let runs = JsonObject()
            for KeyValue(k, (h, at)) in all do
                let x = JsonObject()
                x["how"] <- JsonValue.Create(h)
                x["at"] <- JsonValue.Create(at)
                runs[k] <- x
            o["runs"] <- runs
            Registry.writeUserState p (o.ToJsonString(indented) + "\n")

/// `<run>.json` lock files of one session state folder (not `.answers.json`, `.fp.json`, `chat.json`,
/// `session.*.json`): the engine run ids.
let lockRunIdsIn (sessionStateDir: string) : string list =
    try
        if Directory.Exists sessionStateDir then
            [ for f in Directory.GetFiles(sessionStateDir, "*.json") |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
                  let n = Path.GetFileName f
                  if n.IndexOf('.') = n.Length - 5 && n <> "chat.json" then yield n.Substring(0, n.Length - 5) ]
        else []
    with _ -> []

/// Engine run ids of one session with a lock and no ended record (any lock status: a refused run is the human's too).
let openLocksOf (root: string) (session: string) : string list =
    match lockPath root session "x" with
    | None -> []
    | Some p ->
        let dir = Path.GetDirectoryName p |> Option.ofObj |> Option.defaultValue ""
        let ended = readEnded root session
        lockRunIdsIn dir |> List.filter (fun r -> not (ended.ContainsKey r))

/// G3: every (session, engine run id) of the project with an open lock. Per-user state only; never throws.
let openLocks (root: string) : (string * string) list =
    try
        let dir = Path.Combine(Registry.userRunsDirectory (), projectId root)
        if not (Directory.Exists dir) then []
        else
            [ for s in Directory.GetDirectories dir |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
                  let session = Path.GetFileName s |> string
                  if safeName.IsMatch session then
                      for r in openLocksOf root session do yield session, r ]
    with _ -> []

/// U6: a lock of `session`/`runId` under ANOTHER project id (the project folder was moved or copied): the project root
/// it was made for. Never throws.
let lockElsewhere (root: string) (session: string) (runId: string) : string option =
    try
        let own = projectId root
        let dir = Registry.userRunsDirectory ()
        if not (safeName.IsMatch session && safeName.IsMatch runId) || not (Directory.Exists dir) then None
        else
            Directory.GetDirectories dir
            |> Array.filter (fun d -> Path.GetFileName d <> own)
            |> Array.tryPick (fun d ->
                let p = Path.Combine(d, session, runId + ".json")
                if File.Exists p then
                    match JsonNode.Parse(File.ReadAllText p) with
                    | :? JsonObject as o -> str o "project_root"
                    | _ -> None
                else None)
    with _ -> None
