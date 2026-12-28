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
      /// `review_answer` (a review answered file by file, spec 022), `gate_abandoned` (a gate that never got a verdict: the human gave none;
      /// `answer` says how it ended, never approve or reject) or `owner_request` (the human's decision on a change the feature owner wants,
      /// spec 017 T028).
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
      /// `chat` (the human's word was attested by the prompt-submit hook), `ssh_key` or `passkey` (signed, spec 022 FR-023), `cli`,
      /// or `terminal` (an answer by file that nothing proves).
      Source: string
      /// `human-attested` | `senderUnknown` | `unattested` | `not_applicable` (a CLI verb the human runs).
      Attestation: string
      At: string
      /// The id of the record this one replaces; empty for none.
      Supersedes: string
      /// Spec 022, of `review_answer`: the round, how many files were approved and changed, and the comments.
      Review: JsonObject option
      /// Spec 022: the signature of the human, with the text it is for, so that it can be checked again.
      Proof: Proof.Signed option }

let recordKinds = [ "gate_verdict"; "prior_work_answer"; "approve_reason"; "setup_decision"; "review_answer"; "gate_abandoned"; "owner_request" ]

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

/// The attestation of an answer in the chat that counts though the host does not say who sent it (`ChatOrigin`).
let senderUnknown = "sender-unknown"

/// The hook saw it in the chat.
let isAttested (attestation: string) : bool = attestation = "human-attested" || attestation = senderUnknown

/// `chat` for a word the hook attested, else `cli`.
let sourceOfAttestation (attestation: string) : string = if isAttested attestation then "chat" else "cli"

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
    d.Review |> Option.iter (fun r -> o["review"] <- r.DeepClone())
    d.Proof |> Option.iter (fun p -> o["proof"] <- Proof.toJson p)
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
              Supersedes = jstr o "supersedes"
              Review = (match o["review"] with :? JsonObject as r -> Some(r.DeepClone().AsObject()) | _ -> None)
              Proof = (match o["proof"] with :? JsonObject as p -> Proof.ofJson p | _ -> None) }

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
      Supersedes = ""
      Review = None
      Proof = None }

/// The record with the proof of the human: the way and the key are named in it (spec 022 FR-023), and as seen the files that the
/// signed text names. They are not looked at again: one may have changed since.
let signedBy (proof: Proof.SignedAnswer option) (d: Decision) : Decision =
    match proof with
    | Some(p, shown) -> { d with Source = p.Way; Attestation = "human-attested"; Proof = Some p; Saw = [ for s in shown -> { Ref = s.Path; Sha256 = s.Sha256 } ] }
    | None -> d

/// The files that lay there right before the records were read, and what was read.
let private held = new Threading.ThreadLocal<(string * Lazy<string array * (Decision list * string list)>) option>(fun () -> None)

/// Every record that can be read, oldest first by time then id (ordinal); unreadable files are named in the second list.
let private readNow (root: string) : Decision list * string list =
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

let readAll (root: string) : Decision list * string list =
    match held.Value with
    | Some(at, records) when at = root -> snd records.Value
    | _ -> readNow root

let private hold (root: string) =
    let files () = let dir = recordsDir root in if Directory.Exists dir then Directory.GetFiles(dir, "*.json") |> Array.sort else [||]
    held.Value <- Some(root, lazy (files (), readNow root))

/// Reads the records of `root` at most once while `f` runs, for one look at many sessions. Never for something that writes one.
let readOnce (root: string) (f: unit -> 'a) : 'a =
    hold root
    try f () finally held.Value <- None

/// Lets `readAll` read again what another process may have written meanwhile. False: it gives what lies there now. A record is
/// never rewritten, so the names of the files tell.
let readAnew (root: string) : bool =
    match held.Value with
    | Some(at, records) when at = root ->
        let before = fst records.Value
        hold root
        fst (snd held.Value.Value).Value <> before
    | _ -> true

/// The answers to one round of a review, also those that a later one replaced.
let answersTo (session: string) (reviewId: string) (round: int) (all: Decision list) : Decision list =
    all
    |> List.filter (fun d ->
        match d.Review with
        | Some r -> d.Record = "review_answer" && d.Session = session && jstr r "review_id" = reviewId && ReviewAnswer.intOf r "round" = round
        | None -> false)

/// Appends one record. The reason is cleaned first (FR-005). Ok is the record file's name. A record is never rewritten:
/// the file is created new and an existing one is an error.
let write (root: string) (d: Decision) : Result<string, string> =
    try
        let reason, redacted = cleanReason d.Reason
        let d = { d with Reason = reason; ReasonRedacted = d.ReasonRedacted || redacted }
        let dir = recordsDir root
        let name = d.Id + ".json"
        let path = Path.Combine(dir, name)
        let bytes = UTF8Encoding(false).GetBytes((toJson d).ToJsonString(JsonSerializerOptions(WriteIndented = true, Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)) + "\n")
        // Without git the record lies in the protected `.agents/`: it must count as the tool's own write.
        PathSafety.withFolder (Repos.ownerOf root) dir (fun () ->
            PathSafety.SafeDir.CreateDirectory dir |> ignore
            PathSafety.SafeFile.WriteNew(path, bytes))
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

/// Appends an answer to those that are there for the same question (`before`), and names the latest of them as replaced. None: it
/// says the same already, by the same way, of the same sender, in the same engine run and with the same proof. One rule for every answer, signed or not: an answer that did
/// not reach the engine leaves its record behind, and without a newer one the history would say something else than the engine.
let append (root: string) (before: Decision list) (d: Decision) : Result<(string * Decision option) option, string> =
    let last = latestOf before
    let says (x: Decision) = x.Answer, x.Source, x.Attestation, x.EngineRun, (x.Proof |> Option.map (fun p -> p.Signature)), fst (cleanReason x.Reason)
    match last with
    | Some l when says l = says d && JsonNode.DeepEquals(Option.toObj l.Review, Option.toObj d.Review) -> Ok None
    | _ -> write root { d with Supersedes = (match last with Some l -> l.Id | None -> "") } |> Result.map (fun name -> Some(Path.GetFileNameWithoutExtension name, last))

/// What the human is told when a record replaces another one; None when it does not.
let replaced (written: (string * Decision option) option) : string option =
    match written with
    | Some(id, Some older) ->
        Some $"there was a decision record for this already: {Proof.visible older.Id} (answer {Proof.visible older.Answer}); this answer is in {id} and replaces it. If you did not give the older one, a program wrote it"
    | _ -> None

/// Told when an answer that is signed and recorded did not count in the end.
let recordedOnly (written: (string * Decision option) option) : string =
    match written with
    | Some(id, _) -> $"the record with your signature was stored ({id}), the answer was not: give it again; the next answer replaces that record"
    | None -> ""

/// The same for an answer without a signature.
let unsignedOnly (written: (string * Decision option) option) : string = (recordedOnly written).Replace("the record with your signature", "the record of this answer")

let latestFor (root: string) (kind: string) (session: string) (gate: string) : Decision option =
    readAll root |> fst |> List.filter (fun d -> d.Record = kind && d.Session = session && d.Gate = gate) |> latestOf

/// The gate verdicts already recorded for this engine run and gate (a repeated `step done` on a run with no ledger, or a record
/// that a program put there).
let verdictsRecorded (root: string) (engineRun: string) (gate: string) : Decision list =
    if engineRun = "" then [] else readAll root |> fst |> List.filter (fun d -> d.Record = "gate_verdict" && d.EngineRun = engineRun && d.Gate = gate)

/// `path` lies in the project, also behind every link.
let private isInside (root: string) : string -> bool =
    let escapes = Repos.escapes root
    fun path ->
        let full = Path.GetFullPath(Path.Combine(root, path))
        PathSafety.isUnder (Path.GetFullPath root) full && not (escapes (Path.GetRelativePath(root, full)))

/// What a project file held, as a `Saw`, the path shown with `/`.
let sawBytes (root: string) (path: string) (bytes: byte[]) : Saw =
    { Ref = Path.GetRelativePath(root, path).Replace('\\', '/'); Sha256 = (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes)).ToLowerInvariant() }

/// A gate left without a verdict for this engine run and gate was already recorded as abandoned (T015).
let abandonedRecorded (root: string) (engineRun: string) (gate: string) : bool =
    engineRun <> "" && (readAll root |> fst |> List.exists (fun d -> d.Record = "gate_abandoned" && d.EngineRun = engineRun && d.Gate = gate))

/// SHA-256 of a project file as a `Saw`, the path shown with `/`. None when the file does not exist.
let sawFile (root: string) (path: string) : Saw option =
    match RunGuard.fileHash path with
    | Some h -> Some { Ref = Path.GetRelativePath(root, path).Replace('\\', '/'); Sha256 = h }
    | None -> None

/// Every file in a folder of the project, by name.
let sawFolder (root: string) (folder: string) : Saw list =
    if not (Directory.Exists folder && isInside root folder) then []
    else
        Directory.GetFiles(folder, "*", EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint))
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList
        |> List.choose (sawFile root)

/// The files of the project that a text names by their path in it. The text may be an agent's: it can only add to the list.
let sawNamed (root: string) (text: string) : Saw list =
    let isInside = isInside root
    [ for m in Text.RegularExpressions.Regex.Matches(text, @"(?<![\w./\\-])[\w.@+~-]+(?:/[\w.@+~-]+)*") -> m.Value.TrimEnd '.' ]
    |> List.distinct
    |> List.filter (fun path -> path <> "" && File.Exists(Path.Combine(root, path)) && isInside path)
    |> List.choose (fun path -> sawFile root (Path.Combine(root, path)))

// ---------------------------------------------------------------------------
// What counts as signed (spec 022 FR-023)
// ---------------------------------------------------------------------------

type Signature =
    | Unsigned
    | Valid of key: string
    /// The record says that it is signed, and that does not hold.
    | NotValid of why: string
    /// It says so, and whether it holds is not known.
    | NotChecked of why: string

/// The answer at a gate as it is signed, with the reason as a record keeps it.
let gateAnswer (answer: string) (reason: string) : string list =
    answer :: (match fst (cleanReason reason) with "" -> [] | r -> [ $"reason: {r}" ])

let shownOf (saw: Saw list) : Proof.Shown list = [ for s in saw -> { Path = s.Ref; Sha256 = s.Sha256 } ]

/// What a record holds that is not in the signed text, so a signature says nothing of it.
let notCovered = [ "lane"; "at"; "feature"; "task"; "recommendations"; "supersedes" ]

let private notCoveredText = "not covered by a signature: the lane, the time, the feature, the task and the recommendations of a record, and which older one it replaces"

/// What the record says otherwise than the text it holds the signature for.
let private disagreement (d: Decision) (text: string) : string option =
    let agrees (forWhat: string) (answer: string list) = Proof.disagreement text d.Session d.EngineRun forWhat answer (shownOf d.Saw)
    let kind (wanted: string) = if d.GateKind = wanted then None else Some "it names another kind of gate than its gate is"
    match d.Record, d.Review with
    | "gate_verdict", _ -> agrees $"gate {d.Gate}" (gateAnswer d.Answer d.Reason) |> Option.orElse (kind (gateKindOf d.Gate))
    | "review_answer", Some review ->
        let round, id, (parts, comments) = ReviewAnswer.intOf review "round", jstr review "review_id", ReviewAnswer.from review
        ReviewAnswer.fault round parts comments
        |> Option.orElseWith (fun () -> agrees (ReviewAnswer.roundOf round id d.Gate) (ReviewAnswer.lines round d.Answer parts comments))
        |> Option.orElse (kind "review")
        |> Option.orElse (if d.Reason = "" then None else Some "it holds a reason that was not signed")
        |> Option.orElse (if parts |> List.exists (fun p -> p.Own) then Some "it says which files the answer approved itself, and that was not signed" else None)
        |> Option.orElse (if JsonNode.DeepEquals(review, ReviewAnswer.toJson round id parts comments) then None else Some "its counts are not those of its files, or it holds more than the answer")
    | _ -> Some "no answer of this kind is signed"

/// Signatures that were found good in this process: the dashboard reads the records again and again. Only good ones: a
/// check that could not run must run again.
let private foundGood = Collections.Concurrent.ConcurrentDictionary<struct (string * string * string), unit>()

/// Says of a record whether it is signed. Whoever can write into the folder of the records can write one that says so, or put
/// a real signature under other words: the key must be or have been in the list of the human's keys, the signature must fit,
/// and the signed text must say what the record says. The list is read once.
let signatures () : Decision -> Signature =
    let keys = lazy (Keys.read ())
    let programs = lazy (SshKeys.real ())
    fun d ->
        match d.Proof with
        | None -> if List.contains d.Source [ "ssh_key"; "passkey" ] then NotValid "the record holds no signature" else Unsigned
        | Some p when p.Way <> d.Source -> NotValid "the record names another way than the signature"
        | Some p ->
            /// The key as the list has it, and whether the signature fits. Error: it could not be found out.
            let way: Result<string * (Keys.Store -> Result<Result<unit, string>, string>), string> =
                match p.Way with
                | "ssh_key" ->
                    Proof.parseSshPublic p.PublicKey
                    |> Result.map (fun key ->
                        Proof.sshLine key,
                        fun _ -> SshKeys.check programs.Value key p.Text p.Signature |> Result.map (fun fits -> if fits then Ok() else Error "the signature does not fit the text"))
                | "passkey" -> Ok(p.PublicKey, fun store -> Ok(Proof.checkStoredPasskey p.PublicKey (Keys.passkeyOf store p.PublicKey) p.Text p.Signature |> Result.mapError Proof.textOf))
                | other -> Error $"this version takes no answer signed by {Proof.visible other}"
            match keys.Value, way with
            | Error e, _ -> NotChecked e
            | _, Error e -> NotValid e
            | Ok store, Ok(key, check) ->
                match disagreement d p.Text with
                | _ when not (Keys.wasListed store key) -> NotValid(if Keys.isThere () then "the key is not one of your keys and was none" else "there is no list of keys on this computer, so nothing here says whose key it is")
                | Some why -> NotValid why
                | None ->
                    let id = struct (p.PublicKey, p.Text, p.Signature)
                    match (if foundGood.ContainsKey id then Ok(Ok()) else check store) with
                    | Ok(Ok()) ->
                        foundGood[id] <- ()
                        Valid p.Key
                    | Ok(Error why) -> NotValid why
                    | Error e -> NotChecked e

/// The answer that holds for one round of a review, with what its signature is worth. `answers`: `answersTo`. Nothing without a
/// signature stands over an answer with one, whatever a record says about replacing. Of several with one it is the newest.
let standing (answers: Decision list) : (Decision * Signature) option =
    let signature = signatures ()
    let judged = [ for d in answers -> d, signature d ]
    let candidates =
        match [ for d, s in judged do if s.IsValid || s.IsNotChecked then d ] with
        | [] -> answers
        | signed ->
            let newest = signed |> List.map (fun d -> d.At) |> List.max
            signed |> List.filter (fun d -> d.At = newest)
    latestOf candidates |> Option.bind (fun last -> judged |> List.tryFind (fun (d, _) -> d.Id = last.Id))

/// The way of an answer as a reader sees it.
let wayText (s: Signature) (d: Decision) : string =
    match s with
    | Unsigned -> $"{d.Source}, {d.Attestation}"
    | Valid key -> $"signed with {key}"
    | NotValid why -> $"signature not valid: {why}"
    | NotChecked why -> $"signature could not be checked: {why}"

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

/// The records that a later one replaced, each with that one. Only one that answers the same question replaces another.
let replacedBy (xs: Decision list) : Map<string, string> =
    let question (d: Decision) =
        d.Record, d.Session,
        (match d.Review with
         // the round is the question, whatever name the gate had
         | Some r when d.Record = "review_answer" && jstr r "review_id" <> "" -> jstr r "review_id" + " " + string (ReviewAnswer.intOf r "round")
         | _ -> d.Gate)
    let byId = xs |> List.map (fun d -> d.Id, d) |> Map.ofList
    [ for d in xs do
          match byId.TryFind d.Supersedes with
          | Some older when question older = question d && older.Id <> d.Id -> older.Id, d.Id
          | _ -> () ]
    |> Map.ofList

/// The answers that hold now: a replaced one counts nowhere.
let current (xs: Decision list) : Decision list = let replaced = replacedBy xs in xs |> List.filter (fun d -> not (replaced.ContainsKey d.Id))

let private apart (all: Decision list) (now: Decision list) : string = match all.Length - now.Length with 0 -> "" | n -> $", and {n} replaced by a later one"

/// Counts of the answers that hold now per (gate kind, gate id), ordinal order, with the number answered over each side.
let countsPerGate (xs: Decision list) : (string * string * int * (string * int) list) list =
    current xs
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
        let signature = signatures ()
        let now, replaced = current xs, replacedBy xs
        let judged = xs |> List.map (fun d -> d, signature d)
        let count (f: Decision * Signature -> bool) = judged |> List.filter (fun (d, _) -> not (replaced.ContainsKey d.Id)) |> List.filter f |> List.length
        let chat, signed, wrong, open' = count (fun (d, s) -> s.IsUnsigned && d.Source = "chat"), count (fun (_, s) -> s.IsValid), count (fun (_, s) -> s.IsNotValid), count (fun (_, s) -> s.IsNotChecked)
        let part (what: string) (n: int) = if n = 0 then "" else $", {what} {n}"
        let signedText = (if signed + wrong + open' = 0 then "" else $", signed {signed}") + part "signature not valid" wrong + part "signature not checked" open'
        [ yield "## Gate decisions"
          yield ""
          yield $"{now.Length} decision record(s) for this session (source: chat {chat}{signedText}, cli {now.Length - chat - signed - wrong - open'}){apart xs now}; the store is shared by every worktree of the project (`reins gates decisions`)."
          yield ""
          yield! countLines xs
          for (d, s) in judged do if s.IsNotValid || s.IsNotChecked then yield $"- {d.Id} at gate `{d.Gate}`: {wayText s d}" ]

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
            let signature = signatures ()
            let now, replaced = current xs, replacedBy xs
            if json then
                let o = JsonObject()
                o["count"] <- JsonValue.Create now.Length
                o["replaced"] <- JsonValue.Create(xs.Length - now.Length)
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
                for d in xs do
                    let r = toJson d
                    replaced.TryFind d.Id |> Option.iter (fun by -> r["replaced_by"] <- JsonValue.Create by)
                    match signature d with
                    | Unsigned -> ()
                    | Valid _ -> r["signature"] <- JsonValue.Create "valid"
                    | NotValid why | NotChecked why as s ->
                        r["signature"] <- JsonValue.Create(if s.IsNotValid then "not_valid" else "not_checked")
                        r["signature_problem"] <- JsonValue.Create why
                    recs.Add r
                o["records"] <- recs
                o["not_covered_by_signature"] <- JsonArray([| for f in notCovered -> JsonValue.Create f :> JsonNode | null |])
                out.WriteLine(o.ToJsonString(JsonSerializerOptions(WriteIndented = true, Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)))
            else
                out.WriteLine $"{now.Length} gate decision record(s) in {Path.GetRelativePath(root, recordsDir root).Replace('\\', '/')}{apart xs now}"
                for l in countLines xs do out.WriteLine l
                if not xs.IsEmpty then
                    out.WriteLine ""
                    for d in xs do
                        let why = if d.Reason = "" then "" else $" - {d.Reason}"
                        let by = match replaced.TryFind d.Id with Some id -> $", replaced by {id}" | None -> ""
                        out.WriteLine $"{d.At} {d.Gate} ({d.GateKind}, lane {d.Lane}, session {d.Session}): {d.Answer} [{wayText (signature d) d}{by}]{why}"
                    if xs |> List.exists (fun d -> d.Proof.IsSome) then out.WriteLine $"({notCoveredText})"
            0

let runCli (cwd: string) (out: TextWriter) (err: TextWriter) (argv: string list) : int =
    match argv with
    | "decisions" :: rest -> runDecisions out err cwd rest
    | _ ->
        err.WriteLine "usage: reins gates decisions [--gate ID|KIND] [--since T] [--json] [--target DIR] (see: reins help gates)"
        2
