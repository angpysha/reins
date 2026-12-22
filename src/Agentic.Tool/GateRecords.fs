module Agentic.Tool.GateRecords

// Spec 018 stage 1 (FR-001..FR-005): one decision record per human gate answer.
//
// Where: the project's git common directory (`<main>/.git/agentic/gate-decisions/records/`), so a linked worktree and
// the main checkout share one store and removing a worktree keeps it (Q7, decided 2026-12-18, the way 016 Q-P5 finds the
// memory). Never committed: it is inside `.git`. A project that is not a git repository keeps it in
// `.agents/gate-decisions/records/`.
// How: one file per record, created with CreateNew and never rewritten; a corrected answer is a new record that names
// the one it supersedes (FR-003). Records hold references and SHA-256 hashes of what the human saw, never copies of
// the artifacts or the chat; the reason passes the secret scan first (FR-005).

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

/// A thing the human saw: a project-relative path (with `/`) or an id, and the hash of its bytes when it is a file.
type Saw = { Ref: string; Sha256: string }

type Decision =
    { Id: string
      /// `gate_verdict` (the answer at the gate), `prior_work_answer` (stop|extend|proceed), `approve_reason`, `setup_decision` (spec 008 FR-017),
      /// `gate_abandoned` (a gate that never got a verdict: the human gave none; `answer` says how it ended, never approve or reject) or
      /// `owner_request` (the human's decision on a change the feature owner wants, spec 017 T028).
      Record: string
      /// The gate step id (`review-spec`, `prior-work`, ...).
      Gate: string
      /// `spec | plan | tasks | review | prior_work | final | setup | other`.
      GateKind: string
      /// The workflow id of the lane, as the lock or card names it.
      Lane: string
      /// The step key of the gate run (`gate-<n>`), empty for a record that is not a gate run.
      RunKey: string
      EngineRun: string
      Session: string
      Feature: string
      Task: string
      Saw: Saw list
      /// What the agents recommended at that moment, one short line each (no chat text, no secrets).
      Recommendations: string list
      Answer: string
      Reason: string
      ReasonRedacted: bool
      /// `chat` (the human's word was attested by the prompt-submit hook) or `cli`.
      Source: string
      /// `human-attested` | `unattested` | `not_applicable` (a CLI verb the human runs).
      Attestation: string
      At: string
      /// The id of the record this one replaces; empty for none.
      Supersedes: string }

let recordKinds = [ "gate_verdict"; "prior_work_answer"; "approve_reason"; "setup_decision"; "gate_abandoned"; "owner_request" ]

/// FR-001 gate kind from the gate step id. Ids are lane data; this only reads the part after `review-`.
let gateKindOf (gateId: string) : string =
    let id = gateId.Trim().ToLowerInvariant()
    let tail = if id.StartsWith "review-" then id.Substring 7 else id
    match tail with
    | "spec" | "plan" | "tasks" | "final" -> tail
    | "prior-work" | "prior_work" -> "prior_work"
    | "converge" | "security" -> "review"
    | _ when tail = "setup" || tail.StartsWith "setup-" -> "setup"
    | _ -> "other"

/// `chat` for a word the hook attested, else `cli`.
let sourceOfAttestation (attestation: string) : string = if attestation = "human-attested" then "chat" else "cli"

// ---------------------------------------------------------------------------
// Where
// ---------------------------------------------------------------------------

/// The git common directory of `root`, or None for a project that is not a git repository.
let commonGitDir (root: string) : string option =
    try
        let dotGit = Path.Combine(root, ".git")
        if Directory.Exists dotGit then Some dotGit
        elif File.Exists dotGit then
            let first = File.ReadAllLines dotGit |> Array.tryHead |> Option.defaultValue ""
            if not (first.StartsWith "gitdir:") then None
            else
                let gitDir = Path.GetFullPath(Path.Combine(root, first.Substring(7).Trim()))
                let cd = Path.Combine(gitDir, "commondir")
                if File.Exists cd then Some(Path.GetFullPath(Path.Combine(gitDir, (File.ReadAllText cd).Trim())).TrimEnd(Path.DirectorySeparatorChar))
                else Some gitDir // a submodule: its git dir is its own
        else None
    with _ -> None

let storeDir (root: string) : string =
    match commonGitDir root with
    | Some g -> Path.Combine(g, "agentic", "gate-decisions")
    | None -> Path.Combine(root, ".agents", "gate-decisions")

let recordsDir (root: string) : string = Path.Combine(storeDir root, "records")

// ---------------------------------------------------------------------------
// JSON
// ---------------------------------------------------------------------------

let private jstr (o: JsonObject) (k: string) : string =
    match o[k] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> s | _ -> "")
    | _ -> ""

let private jlist (o: JsonObject) (k: string) : JsonNode list =
    match o[k] with
    | :? JsonArray as a -> a |> Seq.choose (fun n -> if isNull n then None else Some n) |> Seq.toList
    | _ -> []

let toJson (d: Decision) : JsonObject =
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["id"] <- JsonValue.Create d.Id
    o["record"] <- JsonValue.Create d.Record
    o["gate"] <- JsonValue.Create d.Gate
    o["gate_kind"] <- JsonValue.Create d.GateKind
    o["lane"] <- JsonValue.Create d.Lane
    o["run_key"] <- JsonValue.Create d.RunKey
    o["engine_run"] <- JsonValue.Create d.EngineRun
    o["session"] <- JsonValue.Create d.Session
    o["feature"] <- JsonValue.Create d.Feature
    o["task"] <- JsonValue.Create d.Task
    let saw = JsonArray()
    for s in d.Saw do
        let x = JsonObject()
        x["ref"] <- JsonValue.Create s.Ref
        x["sha256"] <- JsonValue.Create s.Sha256
        saw.Add x
    o["saw"] <- saw
    let recs = JsonArray()
    for r in d.Recommendations do recs.Add(JsonValue.Create r)
    o["recommendations"] <- recs
    o["answer"] <- JsonValue.Create d.Answer
    o["reason"] <- JsonValue.Create d.Reason
    o["reason_redacted"] <- JsonValue.Create d.ReasonRedacted
    o["source"] <- JsonValue.Create d.Source
    o["attestation"] <- JsonValue.Create d.Attestation
    o["at"] <- JsonValue.Create d.At
    o["supersedes"] <- JsonValue.Create d.Supersedes
    o

let ofJson (o: JsonObject) : Decision option =
    let id, answer, at = jstr o "id", jstr o "answer", jstr o "at"
    if id = "" || answer = "" || at = "" then None
    else
        let saw =
            jlist o "saw"
            |> List.choose (fun n -> match n with :? JsonObject as x -> Some { Ref = jstr x "ref"; Sha256 = jstr x "sha256" } | _ -> None)
        let recs =
            jlist o "recommendations"
            |> List.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None)
        Some
            { Id = id
              Record = jstr o "record"
              Gate = jstr o "gate"
              GateKind = jstr o "gate_kind"
              Lane = jstr o "lane"
              RunKey = jstr o "run_key"
              EngineRun = jstr o "engine_run"
              Session = jstr o "session"
              Feature = jstr o "feature"
              Task = jstr o "task"
              Saw = saw
              Recommendations = recs
              Answer = answer
              Reason = jstr o "reason"
              ReasonRedacted = (match o["reason_redacted"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false)
              Source = jstr o "source"
              Attestation = jstr o "attestation"
              At = at
              Supersedes = jstr o "supersedes" }

// ---------------------------------------------------------------------------
// Reason (FR-005)
// ---------------------------------------------------------------------------

/// The reason as it may be stored: one line, secrets replaced by `[redacted:<rule>]`. A reason that still has a hit
/// after redaction is withheld entirely. The flag says that something was removed.
let cleanReason (reason: string) : string * bool =
    let one = (reason |> Option.ofObj |> Option.defaultValue "").Replace("\r", " ").Replace("\n", " ").Trim()
    if one = "" then "", false
    elif (Secrets.scan one).IsEmpty then one, false
    else
        let red, _ = Secrets.redact one
        if (Secrets.scan red).IsEmpty then red, true else "", true

// ---------------------------------------------------------------------------
// Write and read
// ---------------------------------------------------------------------------

let private stamp (now: DateTime) : string = now.ToUniversalTime().ToString("yyyyMMdd'T'HHmmssfff'Z'")

/// A new record id: the time and 8 random hex digits (two answers in one millisecond never clash).
let newId (now: DateTime) : string =
    let r = Guid.NewGuid().ToString("N").Substring(0, 8)
    "gd-" + stamp now + "-" + r

/// The workflow id of a session: the twin in `state.json`, else the first card that names one; empty when unknown.
let laneOfSession (project: string) (session: string) : string =
    let dir = Runs.sessionDir project session
    let fromTwin =
        try
            let p = Path.Combine(dir, "state.json")
            if File.Exists p then
                match JsonNode.Parse(File.ReadAllText p) with
                | :? JsonObject as o -> (match o["workflow"] with :? JsonObject as wf -> jstr wf "id" | _ -> "")
                | _ -> ""
            else ""
        with _ -> ""
    if fromTwin <> "" then fromTwin
    else
        let runs = Path.Combine(dir, "runs")
        if not (Directory.Exists runs) then ""
        else
            Directory.GetDirectories runs
            |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> Array.tryPick (fun d ->
                try
                    let c = Path.Combine(d, "card.json")
                    if File.Exists c then
                        match JsonNode.Parse(File.ReadAllText c) with
                        | :? JsonObject as o -> (match jstr o "workflow_id" with "" -> None | w -> Some w)
                        | _ -> None
                    else None
                with _ -> None)
            |> Option.defaultValue ""

/// A record with the common fields filled in and the rest empty (FR-001): the time, the feature of the project and the
/// source `cli` (a verb the human runs). The caller sets what it knows.
let basic (project: string) (now: DateTime) (session: string) (kind: string) (gate: string) (lane: string) : Decision =
    { Id = newId now
      Record = kind
      Gate = gate
      GateKind = gateKindOf gate
      Lane = lane
      RunKey = ""
      EngineRun = ""
      Session = session
      Feature = defaultArg (Memory.currentFeature project None) ""
      Task = ""
      Saw = []
      Recommendations = []
      Answer = ""
      Reason = ""
      ReasonRedacted = false
      Source = "cli"
      Attestation = "not_applicable"
      At = Runs.utcStamp now
      Supersedes = "" }

/// Every record that can be read, oldest first by time then id (ordinal); unreadable files are named in the second list.
let readAll (root: string) : Decision list * string list =
    let dir = recordsDir root
    if not (Directory.Exists dir) then [], []
    else
        let problems = ResizeArray<string>()
        let items =
            Directory.GetFiles(dir, "*.json")
            |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
            |> Array.choose (fun f ->
                try
                    match JsonNode.Parse(File.ReadAllText f) with
                    | :? JsonObject as o ->
                        match ofJson o with
                        | Some d -> Some d
                        | None ->
                            problems.Add(Path.GetFileName f)
                            None
                    | _ ->
                        problems.Add(Path.GetFileName f)
                        None
                with _ ->
                    problems.Add(Path.GetFileName f)
                    None)
            |> Array.toList
        (items |> List.sortWith (fun a b -> match String.CompareOrdinal(a.At, b.At) with 0 -> String.CompareOrdinal(a.Id, b.Id) | c -> c)), List.ofSeq problems

/// Appends one record. The reason is cleaned first (FR-005). Ok is the record file's name. A record is never rewritten:
/// the file is created new and an existing one is an error.
let write (root: string) (d: Decision) : Result<string, string> =
    try
        let reason, redacted = cleanReason d.Reason
        let d = { d with Reason = reason; ReasonRedacted = d.ReasonRedacted || redacted }
        let dir = recordsDir root
        PathSafety.SafeDir.CreateDirectory dir |> ignore
        let name = d.Id + ".json"
        let path = Path.Combine(dir, name)
        let bytes = UTF8Encoding(false).GetBytes((toJson d).ToJsonString(JsonSerializerOptions(WriteIndented = true, Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)) + "\n")
        use fs = PathSafety.SafeFile.CreateNewForWrite path
        fs.Write(bytes, 0, bytes.Length)
        Ok name
    with ex -> Error ex.Message

/// The latest record of `kind` for the same session and gate, to name as superseded.
/// The latest of a set of decisions on one gate: the one no other record of the set supersedes. Record file
/// names start with a millisecond stamp and end with a random part, so two answers written in the same millisecond
/// sort in random order; the `supersedes` chain, not the file order, says which came last. Falls back to the
/// last in file order when the chain does not decide (no links, or a broken chain).
let latestOf (xs: Decision list) : Decision option =
    let superseded = xs |> List.map (fun d -> d.Supersedes) |> List.filter (fun s -> s <> "") |> Set.ofList
    match xs |> List.filter (fun d -> not (superseded.Contains d.Id)) with
    | [ only ] -> Some only
    | _ -> List.tryLast xs

let latestFor (root: string) (kind: string) (session: string) (gate: string) : Decision option =
    readAll root |> fst |> List.filter (fun d -> d.Record = kind && d.Session = session && d.Gate = gate) |> latestOf

/// A gate verdict already recorded for this engine run and gate (a repeated `step done` on a run with no ledger).
let verdictRecorded (root: string) (engineRun: string) (gate: string) : bool =
    engineRun <> "" && (readAll root |> fst |> List.exists (fun d -> d.Record = "gate_verdict" && d.EngineRun = engineRun && d.Gate = gate))

/// A gate left without a verdict for this engine run and gate was already recorded as abandoned (T015).
let abandonedRecorded (root: string) (engineRun: string) (gate: string) : bool =
    engineRun <> "" && (readAll root |> fst |> List.exists (fun d -> d.Record = "gate_abandoned" && d.EngineRun = engineRun && d.Gate = gate))

/// SHA-256 of a project file as a `Saw`, the path shown with `/`. None when the file does not exist.
let sawFile (root: string) (path: string) : Saw option =
    match RunGuard.fileHash path with
    | Some h -> Some { Ref = Path.GetRelativePath(root, path).Replace('\\', '/'); Sha256 = h }
    | None -> None

// ---------------------------------------------------------------------------
// Counts, listing (FR-001 reading side)
// ---------------------------------------------------------------------------

let private tryParseTime (s: string) : DateTime option =
    match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
    | true, d -> Some(d.ToUniversalTime())
    | _ -> None

/// Filters: `gate` matches the gate id or the gate kind; `since` keeps records at or after the time.
let filter (gate: string option) (since: DateTime option) (xs: Decision list) : Decision list =
    xs
    |> List.filter (fun d -> match gate with Some g -> d.Gate = g || d.GateKind = g | None -> true)
    |> List.filter (fun d -> match since with Some s -> (match tryParseTime d.At with Some t -> t >= s | None -> false) | None -> true)

/// Counts per (gate kind, gate id, record kind), ordinal order, with the number answered over each side.
let countsPerGate (xs: Decision list) : (string * string * int * (string * int) list) list =
    xs
    |> List.groupBy (fun d -> d.GateKind, d.Gate)
    |> List.sortWith (fun ((ka, ga), _) ((kb, gb), _) -> match String.CompareOrdinal(ka, kb) with 0 -> String.CompareOrdinal(ga, gb) | c -> c)
    |> List.map (fun ((k, g), ds) ->
        let answers = ds |> List.countBy (fun d -> d.Answer) |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
        k, g, ds.Length, answers)

/// Text lines for the counts (also the report section body).
let countLines (xs: Decision list) : string list =
    countsPerGate xs
    |> List.map (fun (k, g, n, answers) ->
        let a = String.Join(", ", answers |> List.map (fun (v, c) -> $"{v} {c}"))
        $"- gate `{g}` (kind {k}): {n} decision(s): {a}")

/// The `## Gate decisions` section of the run report for a session, or [] when the session has none.
let reportSection (root: string) (session: string) : string list =
    let xs = readAll root |> fst |> List.filter (fun d -> d.Session = session)
    if xs.IsEmpty then []
    else
        let chat = xs |> List.filter (fun d -> d.Source = "chat") |> List.length
        [ yield "## Gate decisions"
          yield ""
          yield $"{xs.Length} decision record(s) for this session (source: chat {chat}, cli {xs.Length - chat}); the store is shared by every worktree of the project (`reins gates decisions`)."
          yield ""
          yield! countLines xs ]

// ---------------------------------------------------------------------------
// CLI: reins gates decisions [--gate G] [--since T] [--json] [--target DIR]
// ---------------------------------------------------------------------------

let private usage = "usage: reins gates decisions [--gate ID|KIND] [--since YYYY-MM-DD[THH:MM:SSZ]] [--json] [--target DIR]"

let runDecisions (out: TextWriter) (err: TextWriter) (cwd: string) (argv: string list) : int =
    let rec parse (args: string list) (gate: string option) (since: string option) (json: bool) (target: string option) =
        match args with
        | [] -> Ok(gate, since, json, target)
        | "--gate" :: v :: r -> parse r (Some v) since json target
        | "--since" :: v :: r -> parse r gate (Some v) json target
        | "--json" :: r -> parse r gate since true target
        | "--target" :: v :: r -> parse r gate since json (Some v)
        | a :: _ -> Error $"unexpected argument '{a}'"
    match parse argv None None false None with
    | Error e ->
        err.WriteLine $"gates decisions: {e} ({usage})"
        2
    | Ok(gate, since, json, target) ->
        let sinceTime =
            match since with
            | None -> Ok None
            | Some s ->
                match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AdjustToUniversal ||| Globalization.DateTimeStyles.AssumeUniversal) with
                | true, d -> Ok(Some d)
                | _ -> Error $"--since '{s}' is not a date"
        match sinceTime with
        | Error e ->
            err.WriteLine $"gates decisions: {e} ({usage})"
            2
        | Ok sinceTime ->
            let root = Path.GetFullPath(defaultArg target (Runs.projectRootFrom cwd |> Option.defaultValue cwd))
            let all, problems = readAll root
            let xs = filter gate sinceTime all
            for p in problems do err.WriteLine $"WARN unreadable decision record: {p}"
            if json then
                let o = JsonObject()
                o["count"] <- JsonValue.Create xs.Length
                let counts = JsonArray()
                for (k, g, n, answers) in countsPerGate xs do
                    let c = JsonObject()
                    c["gate"] <- JsonValue.Create g
                    c["gate_kind"] <- JsonValue.Create k
                    c["decisions"] <- JsonValue.Create n
                    let a = JsonObject()
                    for (v, cnt) in answers do a[v] <- JsonValue.Create cnt
                    c["answers"] <- a
                    counts.Add c
                o["per_gate"] <- counts
                let recs = JsonArray()
                for d in xs do recs.Add(toJson d)
                o["records"] <- recs
                out.WriteLine(o.ToJsonString(JsonSerializerOptions(WriteIndented = true, Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)))
            else
                out.WriteLine $"{xs.Length} gate decision record(s) in {Path.GetRelativePath(root, recordsDir root).Replace('\\', '/')}"
                for l in countLines xs do out.WriteLine l
                if not xs.IsEmpty then
                    out.WriteLine ""
                    for d in xs do
                        let why = if d.Reason = "" then "" else $" - {d.Reason}"
                        out.WriteLine $"{d.At} {d.Gate} ({d.GateKind}, lane {d.Lane}, session {d.Session}): {d.Answer} [{d.Source}, {d.Attestation}]{why}"
            0

let runCli (cwd: string) (out: TextWriter) (err: TextWriter) (argv: string list) : int =
    match argv with
    | "decisions" :: rest -> runDecisions out err cwd rest
    | _ ->
        err.WriteLine "usage: reins gates decisions [--gate ID|KIND] [--since T] [--json] [--target DIR] (see: reins help gates)"
        2
