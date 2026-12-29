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
      OpenGates: OpenGate list
      /// The folder whose accepted secret allowlist counts in the run (`allowlistOwner`); None: the project's own.
      AllowlistOwner: string option
      /// The mods and extensions that were there when the run began (`CodePlaces.stamped`); None: made by an older build.
      OtherCode: string list option }

/// `Secrets.allowlistOwner` as a run lock names it.
let allowlistOwner (project: string) : string option =
    match canonicalRoot (Secrets.allowlistOwner project) with
    | owner when owner = canonicalRoot project -> None
    | owner -> Some owner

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
    l.AllowlistOwner |> Option.iter (fun owner -> o["allowlist_owner"] <- JsonValue.Create owner)
    l.OtherCode |> Option.iter (fun found -> o["other_code"] <- JsonArray([| for x in found -> JsonValue.Create x :> JsonNode |]))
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
              OpenGates = opens
              AllowlistOwner = str o "allowlist_owner"
              OtherCode = (match o["other_code"] with :? JsonArray -> Some(strings "other_code") | _ -> None) }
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

/// For who shows the open gates: the file of the lock `l` holds some that are not in `l`, since a value there is of another kind.
let openGatesNotRead (root: string) (session: string) (l: RunLock) : string option =
    try
        let path = (lockPath root session l.RunId).Value
        match (JsonNode.Parse(File.ReadAllText path)).AsObject()["open_gates"] with
        | null -> None
        | :? JsonArray as a when a.Count = l.OpenGates.Length -> None
        | _ -> Some $"the run lock {path} holds an open gate that cannot be read"
    with _ -> None // `read` says it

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

/// A step in the body of a loop or a fan-out: the engine can come to it more than once in a run. No lane may have a gate there
/// (`Verify.v9Problems`).
let canRepeat (wf: YamlMappingNode) (id: string) : bool =
    let rec under (m: YamlMappingNode) =
        if List.contains (kindOf m) [ "do-while"; "while"; "fan-out" ] then containsId id m
        else bodies m |> List.exists (snd >> List.exists under)
    topSteps wf |> List.exists under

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

/// Where the host keeps the message that an answer came in (spec 022, Q25): the id of the message, and its file of the chat. Both are
/// what the hook was given; `ChatOrigin` looks there.
type SentIn = { Prompt: string; File: string }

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
      Chat: string option
      /// None from an older build, or when the host did not say.
      From: SentIn option }

/// `<state>/runs/<project-id>/<session>/<engine-run-id>.answers.json`; None for a name that is not plain.
let answersPath (root: string) (session: string) (runId: string) : string option =
    if safeName.IsMatch session && safeName.IsMatch runId then
        Some(Path.Combine(Registry.userRunsDirectory (), projectId root, session, runId + ".answers.json"))
    else None

let sentInTo (o: JsonObject) (from: SentIn option) : unit =
    from |> Option.iter (fun f ->
        o["prompt_id"] <- JsonValue.Create f.Prompt
        o["transcript"] <- JsonValue.Create f.File)

let sentInOf (o: JsonObject) : SentIn option = Option.map2 (fun p f -> { Prompt = p; File = f }) (str o "prompt_id") (str o "transcript")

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
        sentInTo x a.From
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
                    Some { RunId = r; Gate = g; Verdict = v; At = at; PromptHash = defaultArg (str x "prompt_hash") ""; Chat = str x "chat"; From = sentInOf x }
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

/// Append one answer (hook only). Error, and nothing written, when the earlier ones are there and cannot be read.
let appendAnswer (root: string) (session: string) (a: Attestation) : Result<unit, string> =
    match answersPath root session a.RunId with
    | None -> Error "answers path refused"
    | Some p ->
        match Settings.readObject p with
        | Settings.JsonFile.Unreadable why -> Error $"{p} cannot be read ({why}); it holds the earlier answers. Correct the file, then answer again"
        | _ ->
        let all = readAnswers root session a.RunId @ [ a ]
        let kept = if all.Length > answersCap then List.skip (all.Length - answersCap) all else all
        Registry.writeUserState p ((answersToJson kept).ToJsonString(indented) + "\n")

/// The answer goes: a withdrawal of the same time, so that one given after it stays.
let takeBack (root: string) (session: string) (a: Attestation) : Result<unit, string> = appendAnswer root session { a with Verdict = "" }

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

/// What a message of a chat holds. The desktop app puts notes of its own around what the human types, each between
/// `<system-reminder>` and `</system-reminder>`, and such a note may quote an agent: the title or the report of a session.
type Message =
    /// What the human typed, without the notes of the app; for a message without any, all of it as it is.
    | Words of string
    /// Notes of the app and nothing else.
    | OnlyNotes
    /// It holds something of an agent or of another session, named here.
    | Foreign of string
    /// It holds a part of a note, or notes on both sides of something.
    | Unclear

let private foreign =
    [ "<cross-session-message", "a message of another session"; "<task-notification", "a notice of work in the background"
      "<agent-message", "a message of an agent"; "<side-sessions-event", "a notice of other sessions"
      "<ci-monitor-event", "a notice of the checks of a pull request"; "<github-webhook-activity", "a notice of GitHub"
      "<teammate-message", "a message of an agent"; "[system notification", "a notice of the host" ]

/// One whole note at the start of a text, whatever it says: the app has many, and new ones come.
let private wholeNote =
    Regex(@"\A<system-reminder>\r?\n(?:(?!</?(?i:system-reminder))[\s\S])*</system-reminder>\s*", RegexOptions.CultureInvariant)

/// What the human typed in a message (spec 023 FR-013). Notes are cut before the words or behind them, never on both sides: a
/// report in one note could hold the end of it, an answer and the beginning of another. After the cut no part of a note may
/// be left: the real end of a note whose text was made to look like its end always is.
let messageOf (prompt: string) : Message =
    let has (mark: string) (s: string) = s.Contains(mark, StringComparison.OrdinalIgnoreCase)
    let noted (s: string) = has "<system-reminder" s || has "</system-reminder" s
    match foreign |> List.tryFind (fun (mark, _) -> has mark prompt) with
    | Some(_, what) -> Foreign what
    | None when not (noted prompt) -> Words prompt
    | None ->
        let rec cut (s: string) =
            let m = wholeNote.Match s
            if m.Success then cut (s.Substring m.Length) else s
        let at = prompt.IndexOf("<system-reminder", StringComparison.OrdinalIgnoreCase)
        let before = if at < 0 then prompt else prompt.Substring(0, at)
        let after = if at < 0 then "" else cut (prompt.Substring at)
        if noted before || noted after then Unclear
        elif String.IsNullOrWhiteSpace before then (if after = "" then OnlyNotes else Words after)
        elif after = "" then Words before
        else Unclear

/// The last text in a message that made it no answer, as it stands there, and how to write about it in one.
let textInTheWay (prompt: string) : (string * string) option =
    [ for mark in "<system-reminder" :: "</system-reminder" :: List.map fst foreign do
          let at = prompt.LastIndexOf(mark, StringComparison.OrdinalIgnoreCase)
          if at >= 0 then at, prompt.Substring(at, mark.Length) ]
    |> List.sortDescending
    |> List.tryHead
    |> Option.map (fun (_, there) -> there, there.Substring 1)

/// The message as compared: what the human typed in it, NFC, lower case, trimmed of whitespace and trailing `.`/`!`.
let answerText (prompt: string) : string =
    let mutable t = (match messageOf prompt with Words w -> w | _ -> "").Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant()
    while t.Length > 0 && (t.EndsWith(".") || t.EndsWith("!") || Char.IsWhiteSpace(t[t.Length - 1])) do
        t <- t.Substring(0, t.Length - 1)
    t.Trim()

let private tokensOf (s: string) = s.Split(ws, StringSplitOptions.RemoveEmptyEntries) |> Array.toList

let private answerBy (words: string -> string list) (options: string list) (gate: string) (session: string) (prompt: string) : (string * bool) option =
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
        |> List.choose (fun o -> words o |> List.tryPick fits |> Option.map (fun named -> o, named))
    match hits with
    | [ hit ] -> Some hit
    | _ -> None

/// The option a message answers for one gate (pure): Some(option, named) when the message is exactly one answer word
/// (or alias phrase) plus at most the gate id and the session name, each at most once (`named` = one of them was given).
/// None for anything else, also when the words of two options fit.
let exactAnswer (options: string list) (gateWords: (string * string list) list) (gate: string) (session: string) (prompt: string) : (string * bool) option =
    answerBy (wordsFor options gateWords) options gate session prompt

/// One open gate of the project as the hook sees it: session, engine run, the gate, the run's gate words, and the
/// latest answer recorded for it since its card was issued (None, or a withdrawal: no answer pending).
type OpenTarget =
    { Session: string
      RunId: string
      Open: OpenGate
      Words: (string * string list) list
      Pending: Attestation option
      /// Only the option itself answers it, no other word for it: a yes may still be the answer to a question of the agent.
      Bare: bool }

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

/// What the hook has to see before a chat may answer: its agent's command, through the one tool the hook watches.
let letAgentRun (command: string) : string = $"run, with its Bash tool: {command}"

/// How a gate that no chat has shown gets its answer (spec 023 FR-013).
let toAnswerHere (session: string) (gate: string) (options: string list) : string =
    $"""To answer in a chat, let its agent {letAgentRun $"reins step next {session}"}, and reply after it. Or sign it in a terminal: reins step done {session} {gate} --verdict V --sign (V: {String.Join(" or ", options)})"""

let private answerTo (t: OpenTarget) (prompt: string) : (string * bool) option =
    if t.Bare then answerBy (fun o -> [ normWord o ]) t.Open.Options t.Open.Gate t.Session prompt
    else exactAnswer t.Open.Options t.Words t.Open.Gate t.Session prompt

/// P3 (pure): the decision for one message from chat `chat` at `now` over the project's open gates.
/// - A gate bound to another chat (X5) is never answered from this one, and one bound to none from no chat (spec 023 FR-013).
/// - A message names a gate or session only through `exactAnswer` (X4): naming another gate records nothing here.
/// - Several gates: a bare answer applies only when exactly one gate's card is from the last 24 hours (U3).
/// - Withdrawal (X2): a message that is no exact answer for any gate withdraws this chat's pending answers.
let decidePrompt (targets: OpenTarget list) (chat: string option) (now: DateTime) (prompt: string) : PromptOutcome =
    let eligible, elsewhere = targets |> List.partition (fun t -> t.Open.Chat.IsSome && t.Open.Chat = chat)
    let issued (t: OpenTarget) = parseTime t.Open.IssuedAt |> Option.defaultValue now
    let isRecent (t: OpenTarget) = (now - issued t).TotalHours <= recentHours
    let matches =
        eligible
        |> List.choose (fun t -> answerTo t prompt |> Option.map (fun (v, named) -> t, v, named))
    let candidates = matches |> List.filter (fun (t, _, named) -> named || isRecent t)
    // it would answer this gate if the option itself were not asked for, so it is no clear answer to another one either
    let otherWord =
        eligible
        |> List.tryFind (fun t -> t.Bare && (answerTo t prompt).IsNone && (match exactAnswer t.Open.Options t.Words t.Open.Gate t.Session prompt with Some(_, named) -> named || isRecent t | None -> false))
    let records =
        match candidates with
        | _ when otherWord.IsSome -> []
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
        | Some(_, v), _, _ -> $"reins: recorded your answer: {v} for {label t}"
        | None, Some(_, v), _ -> $"reins: open gate: {label t} — your earlier answer ({v}) was withdrawn; {replyJust t.Open.Options}"
        | None, None, Some a -> $"reins: recorded your answer: {a.Verdict} for {label t}"
        | None, None, None -> $"reins: open gate: {label t} — nothing recorded from this message; {replyJust t.Open.Options}"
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
              yield $"""reins: older open gates, answered only by name (e.g. {example older.Head}): {String.Join(", ", xs)}"""
          if ambiguous then
              let (t, _, _) = candidates.Head
              yield $"reins: several gates opened in the last 24 hours; nothing was recorded. Name the session or the gate, e.g. {example t}"
          elif onlyOld then
              let (t, _, _) = matches.Head
              yield $"reins: no gate card from the last 24 hours; nothing was recorded. Name the session or the gate, e.g. {example t}"
          match otherWord with
          | Some t -> yield $"""reins: such a word may still be the answer to a question about the approved change, so it answers no gate. For the gate {t.Open.Gate} (session {t.Session}) the human types the option itself: {String.Join(" or ", t.Open.Options)}"""
          | None -> ()
          // an honest answer that these gates do not have
          if records.IsEmpty && not eligible.IsEmpty && (tokensOf (answerText prompt) |> List.tryHead |> Option.exists (fun w -> w.Trim(',', '.', ':', '!') = "unread")) then
              yield "reins: a gate has no unread. Its question stays open as long as nobody answers it; to put it off, in a terminal: reins queue shows it with a name, then reins queue later NAME. In a review of files unread is a line below the line review"
          // nobody is left without a word who typed an answer below something else
          if matches.IsEmpty then
              let last = prompt.TrimEnd().Split '\n' |> Array.last
              match eligible |> List.tryFind (fun t -> (answerTo t last).IsSome) with
              | Some t -> yield $"""reins: the last line of this message is an answer, but the message holds more, so nothing was recorded. Type the answer again alone, or sign in a terminal: reins step done {t.Session} {t.Open.Gate} --verdict V --sign (V: {String.Join(" or ", t.Open.Options)})"""
              | None -> ()
          for t in elsewhere do
              if t.Open.Chat.IsNone then
                  yield $"reins: gate {t.Open.Gate} (session {t.Session}) was not shown in a chat yet; nothing recorded from this message. {toAnswerHere t.Session t.Open.Gate t.Open.Options}"
              else
                  let command = letAgentRun $"reins step next {t.Session}"
                  yield $"reins: gate {t.Open.Gate} (session {t.Session}) waits for an answer in the chat that runs that session; nothing recorded from this message. To answer here, let the agent {command}, and reply after it" ]
    { Records = records; Withdrawals = withdrawals; Lines = lines }

/// The same while the questions about session `asked` may go on in this chat (pure): whatever is typed here answers no gate of it, and
/// takes a waiting answer back. `moved`: the gate of `asked` that another chat has shown since; `step next` here would take it away
/// from there.
let decideWhileAsking (asked: string) (moved: OpenTarget option) (targets: OpenTarget list) (chat: string option) (now: DateTime) (prompt: string) : PromptOutcome =
    let here, elsewhere = targets |> List.partition (fun t -> t.Open.Chat.IsSome && t.Open.Chat = chat)
    let command = letAgentRun $"reins step next {asked}"
    let others = $"the other gates are answered in another chat or in the dashboard, or the human ends session {asked} in a terminal: reins step close {asked}"
    { Records = []
      Withdrawals = [ for t in here do match t.Pending with Some a when a.Verdict <> "" -> t, a.Verdict | _ -> () ]
      Lines =
        [ match moved with
          | Some gate ->
              $"reins: nothing recorded from this message for a gate: this chat got the questions about session {asked}, the gate {gate.Open.Gate} of session {asked} is shown in another chat by now, and is answered there or in the dashboard. After that this chat is free again. Until then {others}"
          | None when not here.IsEmpty ->
              $"reins: nothing recorded from this message for a gate: the questions about session {asked} may still go on in this chat, and a word to them is no answer to a gate. The gate is shown again after the questions: let the agent {command}. When that is refused, {others}"
          | None -> ()
          yield! (decidePrompt (elsewhere |> List.filter (fun t -> Some t <> moved)) chat now prompt).Lines ] }

/// The latest answer (or withdrawal) of a run's gate after its card was issued, from the chat the card is bound to
/// (none when it is bound to no chat: spec 023 FR-013). Pure.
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
                | Some at when a.RunId = lock.RunId && a.Gate = gate && at > issued && og.Chat.IsSome && a.Chat = og.Chat -> Some(at, a)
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

/// Ok None: none was written yet. Error: it is there and cannot be read. Taken for none, every run without a lock would be one
/// from before agent steps, and a new marker would list all runs of today as such.
let readMarker (root: string) : Result<ProjectMarker option, string> =
    let p = markerPath root
    let unread (why: string) =
        let since = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", Globalization.CultureInfo.InvariantCulture)
        Error $"""{p} cannot be read ({why}); it says which runs are older than agent steps. The human puts it back from a backup, or writes this into it, after which no run counts as an older one: {{ "agent_steps_since": "{since}", "legacy_runs": [] }}"""
    match Settings.readObject p with
    | Settings.JsonFile.NotThere -> Ok None
    | Settings.JsonFile.Unreadable why -> unread why
    | Settings.JsonFile.Object o ->
        match str o "agent_steps_since" with
        | None -> unread "it has no agent_steps_since"
        | Some since ->
            let runs =
                match o["legacy_runs"] with
                | :? JsonArray as a ->
                    a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None) |> Seq.toList
                | _ -> []
            Ok(Some { AgentStepsSince = since; LegacyRuns = runs })

let markerFault (root: string) : string option = match readMarker root with Error e -> Some e | Ok _ -> None

/// The engine run ids on disk now (`.specify/workflows/runs/<id>/`).
let engineRunIdsOnDisk (root: string) : string list =
    let dir = Path.Combine(root, ".specify", "workflows", "runs")
    try
        if Directory.Exists dir then Directory.GetDirectories dir |> Array.map Path.GetFileName |> Array.choose Option.ofObj |> Array.sort |> Array.toList
        else []
    with _ -> []

/// Write the marker once (an existing one is never changed). Returns the marker in force; None: it could not be written.
let ensureMarker (root: string) (now: DateTime) : Result<ProjectMarker option, string> =
    match readMarker root with
    | Error e -> Error e
    | Ok(Some m) -> Ok(Some m)
    | Ok None ->
        let m = { AgentStepsSince = now.ToUniversalTime().ToString("o"); LegacyRuns = engineRunIdsOnDisk root }
        let o = JsonObject()
        o["version"] <- JsonValue.Create(1)
        o["project_root"] <- JsonValue.Create(canonicalRoot root)
        o["agent_steps_since"] <- JsonValue.Create(m.AgentStepsSince)
        let a = JsonArray()
        for r in m.LegacyRuns do a.Add(JsonValue.Create(r))
        o["legacy_runs"] <- a
        match Registry.writeUserState (markerPath root) (o.ToJsonString(indented) + "\n") with
        | Ok() -> Ok(Some m)
        | Error _ -> Ok None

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
// P3 (X5): the chat that drives a pipeline session. The pre-bash hook sees `reins step next <session>` in a
// Bash call with the chat's `session_id` and writes `<state>/runs/<project-id>/<session>/chat.json`; the `step next`
// that runs after it binds the gate card it issues to that chat. A binding older than `chatBindingSeconds` binds nothing. An
// hour, because tests in the same command or an open permission question may lie between the two (spec 023 FR-013).
// ---------------------------------------------------------------------------

let chatBindingSeconds = 3600.0

let chatPath (root: string) (session: string) : string option =
    if safeName.IsMatch session then Some(Path.Combine(Registry.userRunsDirectory (), projectId root, session, "chat.json")) else None

/// `entry`: the program of the chat, as its hooks have it in CLAUDE_CODE_ENTRYPOINT.
let writeChatBindingOf (entry: string option) (root: string) (session: string) (chat: string) (now: DateTime) : Result<unit, string> =
    match chatPath root session with
    | None -> Error "session name refused"
    | Some p ->
        let o = JsonObject()
        o["chat"] <- JsonValue.Create(chat)
        entry |> Option.iter (fun e -> o["entry"] <- JsonValue.Create e)
        o["at"] <- JsonValue.Create(now.ToUniversalTime().ToString("o"))
        Registry.writeUserState p (o.ToJsonString() + "\n")

let writeChatBinding (root: string) (session: string) (chat: string) (now: DateTime) : Result<unit, string> = writeChatBindingOf None root session chat now

let private lastBinding (root: string) (session: string) (field: string) : string option =
    try
        match chatPath root session with
        | Some p when File.Exists p -> (match JsonNode.Parse(File.ReadAllText p) with :? JsonObject as o -> str o field | _ -> None)
        | _ -> None
    with _ -> None

/// The chat that ran `step next` last, however long ago, and its program.
let lastChat (root: string) (session: string) : string option = lastBinding root session "chat"
let lastEntry (root: string) (session: string) : string option = lastBinding root session "entry"

/// The chats of a session in its per-user state, with the time each was seen: the binding and the answers of the human,
/// oldest first. A run record from before 020 FR-026 names no chat; this tells where its cards went out.
let chatsSeen (root: string) (session: string) : (DateTime * string) list =
    let read (file: string) = try (match JsonNode.Parse(File.ReadAllText file) with :? JsonObject as o -> Some o | _ -> None) with _ -> None
    let seen (chat: string option) (at: string option) = Option.map2 (fun a c -> a, c) (at |> Option.bind parseTime) chat |> Option.toList
    match chatPath root session with
    | None -> []
    | Some binding ->
        let answers = try Directory.GetFiles(string (Path.GetDirectoryName binding), "*.answers.json") |> Array.toList with _ -> []
        [ match (if File.Exists binding then read binding else None) with
          | Some o -> yield! seen (str o "chat") (str o "at")
          | None -> ()
          for a in answers |> List.choose read |> List.collect answersOfJson do yield! seen a.Chat (Some a.At) ]
        |> List.sort

/// The chat bound to a session: written within `seconds` before `now`.
let chatBindingWithin (seconds: float) (root: string) (session: string) (now: DateTime) : string option =
    try
        match chatPath root session with
        | Some p when File.Exists p ->
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                match str o "chat", str o "at" |> Option.bind parseTime with
                | Some c, Some at when (now.ToUniversalTime() - at).TotalSeconds <= seconds && (now.ToUniversalTime() - at).TotalSeconds >= -5.0 -> Some c
                | _ -> None
            | _ -> None
        | _ -> None
    with _ -> None

let chatBinding (root: string) (session: string) (now: DateTime) : string option = chatBindingWithin chatBindingSeconds root session now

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

/// Why the ended runs of a session are not known: the file is there and cannot be read. Taken for none, a released run would go on.
let endedFault (root: string) (session: string) : string option =
    endedPath root session
    |> Option.bind (fun p ->
        let fault (why: string) = Some $"{p} cannot be read ({why}); it says which runs of the session ended. The human corrects it, or deletes it and ends the session with reins step close {session}"
        match Settings.readObject p with
        | Settings.JsonFile.NotThere -> None
        | Settings.JsonFile.Unreadable why -> fault why
        | Settings.JsonFile.Object o -> (match o["runs"] with :? JsonObject -> None | _ -> fault "it has no runs"))

/// runId -> (how, at) of one session's ended runs. Empty when there are none or the file is unreadable (`endedFault`).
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
    match endedPath root session, endedFault root session with
    | None, _ -> Error "session name refused"
    | _, Some e -> Error e
    | Some p, None ->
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

/// The human's accepted allowlist (`Secrets.snapshotDir`) lies next to the sessions of a project, and its file looks like a
/// run lock. This one name is none; a session called like the folder is a session, and any other file in there is a lock.
let private acceptedAllowlist = ("secrets-allowlist", "accepted")

/// G3: every (session, engine run id) of the project with an open lock. Per-user state only; never throws.
let openLocks (root: string) : (string * string) list =
    try
        let dir = Path.Combine(Registry.userRunsDirectory (), projectId root)
        if not (Directory.Exists dir) then []
        else
            [ for s in Directory.GetDirectories dir |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
                  let session = Path.GetFileName s |> string
                  if safeName.IsMatch session then
                      for r in openLocksOf root session do
                          if (session, r) <> acceptedAllowlist then yield session, r ]
    with _ -> []

/// `openLocks` of the workspace `root` belongs to and of all its copies (spec 021), each with its folder: the guard of one
/// is the guard of all, because a session in a copy reaches the others with `--target` or `cd`.
let openLocksAround (root: string) : (string * string * string) list =
    [ for folder in (try Repos.workspaceAndCopies root with _ -> [ root ]) |> List.distinctBy projectId do
          for (session, run) in openLocks folder do yield folder, session, run ]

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
