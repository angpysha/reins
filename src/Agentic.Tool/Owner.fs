module Agentic.Tool.Owner

// Spec 017 FR-012, FR-015, FR-017, FR-024 (T024, T026, T027, T029): the feature owner at run time.
//   - assignment of the owner when the lane is confirmed (an event and a record, before the first card);
//   - the refusals of an owner handoff: dossier check, stale dossier, open `unknown`, assessment schema;
//   - the assessment stored per gate with the run records;
//   - the human-only verb `owner accept-unknown`.
//
// Paths (Q-R12, decided 2026-12-17), next to the verdict file `review/round-<n>/verdict.json`:
//   _code_agent/<session>/review/owner/<gate>/<run key>.json  one file per accepted owner run, never overwritten;
//                                                             readers take the latest by acceptance time
//   _code_agent/<session>/review/owner/reasons/<gate>.json    the human's reason to approve over a `not met` (Q-R9)
//   _code_agent/<session>/review/owner/accepted-unknown.json  the unknowns the human accepted, with the reason
//   _code_agent/<session>/review/owner/assignment.json        the owner assignment of the session

open System
open System.IO
open System.Text.Json.Nodes
open Agentic.Tool.Journal

let ownerDir (project: string) (session: string) : string = Path.Combine(ReviewStore.reviewDir project session, "owner")
let assessmentDir (project: string) (session: string) (gate: string) : string = Path.Combine(ownerDir project session, gate)
let private safeName (key: string) : string = Text.RegularExpressions.Regex.Replace(key, @"[^A-Za-z0-9._-]", "_")
let assessmentPath (project: string) (session: string) (gate: string) (runKey: string) : string =
    Path.Combine(assessmentDir project session gate, safeName runKey + ".json")
let reasonPath (project: string) (session: string) (gate: string) : string = Path.Combine(ownerDir project session, "reasons", $"{gate}.json")
let acceptedPath (project: string) (session: string) : string = Path.Combine(ownerDir project session, "accepted-unknown.json")
let assignmentPath (project: string) (session: string) : string = Path.Combine(ownerDir project session, "assignment.json")

let private str (o: JsonObject) (k: string) : string =
    match o[k] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s when not (isNull s) -> s
        | _ -> ""
    | _ -> ""

let private writeJson (path: string) (node: JsonNode) =
    PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName path) |> ignore
    PathSafety.SafeFile.WriteAllText(path, node.ToJsonString(PipelineHome.jsonOptions) + "\n")

let private readObject (path: string) : JsonObject option =
    if not (File.Exists path) then None
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o -> Some o
            | _ -> None
        with _ -> None

let private rel (project: string) (path: string) = Path.GetRelativePath(project, path).Replace('\\', '/')

// ---------------------------------------------------------------------------
// Assignment (T024, FR-012)
// ---------------------------------------------------------------------------

/// Record the owner of a session once, when its lane is confirmed and before the first card. Idempotent: the record
/// and the `owner_assigned` event are written the first time only. Returns true when it wrote them.
let assign (project: string) (session: string) (lane: string) (agent: string) (now: DateTime) : bool =
    let path = assignmentPath project session
    if File.Exists path then
        false
    else
        let o = JsonObject()
        o["session"] <- JsonValue.Create session
        o["lane"] <- JsonValue.Create lane
        o["agent"] <- JsonValue.Create agent
        o["role"] <- JsonValue.Create "owner"
        o["at"] <- JsonValue.Create(Runs.utcStamp now)
        o["starts_from"] <- JsonValue.Create "dossier.md"
        writeJson path o
        let p = JsonObject()
        p["lane"] <- JsonValue.Create lane
        p["agent"] <- JsonValue.Create agent
        Runs.appendEvents (Runs.sessionDir project session) [ { At = Runs.utcStamp now; Type = "owner_assigned"; Agent = Some agent; Payload = p } ]
        true

let assignedAgent (project: string) (session: string) : string option =
    readObject (assignmentPath project session) |> Option.map (fun o -> str o "agent") |> Option.filter (fun a -> a <> "")

// ---------------------------------------------------------------------------
// Accepted unknowns (T027, FR-015)
// ---------------------------------------------------------------------------

type Accepted = { Id: string; Reason: string; At: string }

let readAccepted (project: string) (session: string) : Accepted list =
    match readObject (acceptedPath project session) with
    | Some o ->
        match o["accepted"] with
        | :? JsonArray as a ->
            [ for n in a do
                  match n with
                  | :? JsonObject as x when str x "id" <> "" -> yield { Id = str x "id"; Reason = str x "reason"; At = str x "at" }
                  | _ -> () ]
        | _ -> []
    | None -> []

/// Mark `id` "accepted as unknown" with a reason. Refused: no reason, an id that is not an open `unknown` of the dossier.
let acceptUnknown (project: string) (session: string) (featureDir: string) (id: string) (reason: string) (now: DateTime) : Result<string, string> =
    if String.IsNullOrWhiteSpace reason then
        Error "a reason is required (--reason TEXT): why the answer is not needed"
    else
        match Dossier.evaluateIn project featureDir with
        | Error e -> Error e
        | Ok r when not (List.contains id r.Unknowns) ->
            let open' = if r.Unknowns.IsEmpty then "none" else String.Join(", ", r.Unknowns)
            let file = Path.Combine(featureDir, "dossier.md")
            Error $"'{id}' is not an open unknown of {file} (open unknowns: {open'})"
        | Ok _ ->
            let kept = readAccepted project session |> List.filter (fun a -> a.Id <> id)
            let item (a: Accepted) =
                let x = JsonObject()
                x["id"] <- JsonValue.Create a.Id
                x["reason"] <- JsonValue.Create a.Reason
                x["at"] <- JsonValue.Create a.At
                x :> JsonNode
            let all = kept @ [ { Id = id; Reason = Text.RegularExpressions.Regex.Replace(reason.Trim(), @"\s+", " "); At = Runs.utcStamp now } ]
            let o = JsonObject()
            o["accepted"] <- JsonArray(all |> List.map item |> List.toArray)
            writeJson (acceptedPath project session) o
            Runs.appendEvents
                (Runs.sessionDir project session)
                [ let p = JsonObject()
                  p["id"] <- JsonValue.Create id
                  p["reason"] <- JsonValue.Create(all |> List.last |> fun a -> a.Reason)
                  yield { At = Runs.utcStamp now; Type = "unknown_accepted"; Agent = None; Payload = p } ]
            Ok $"'{id}' accepted as unknown for session '{session}': {all |> List.last |> fun a -> a.Reason}"

// ---------------------------------------------------------------------------
// Refusals of an owner handoff (T026)
// ---------------------------------------------------------------------------

let private csv (xs: string list) = String.Join(", ", xs)

/// Why the dossier does not allow an assessment (pure over the check result): the check, a stale dossier, an open
/// `unknown` the human did not accept. Empty when the dossier allows one.
let dossierProblems (r: Dossier.Result') (acceptedIds: string list) : string list =
    [ if not r.DossierFound then
          yield "owner_check_refused: dossier.md does not exist; write it (module owner-dossier) and run agentic-tool owner check"
      if not r.Missing.IsEmpty && r.DossierFound then
          yield $"owner_check_refused: the dossier omits {r.Missing.Length} id(s): {csv r.Missing}; cover each or list it as unknown, then run agentic-tool owner check"
      for sec in r.SectionProblems do
          yield $"owner_check_refused: section '{sec}' is missing or empty in dossier.md"
      for st in r.Stale do
          let ids =
              match st.Ids with
              | Some c -> $" [changed: {csv c.Changed}; new: {csv c.New}; removed: {csv c.Removed}]"
              | None -> ""
          yield $"dossier_stale: {st.File} ({st.Why}){ids}; update the dossier for it, then run agentic-tool owner check --write-hashes"
      let open' = r.Unknowns |> List.filter (fun u -> not (List.contains u acceptedIds))
      if not open'.IsEmpty then
          yield $"open_unknown: {csv open'}; recall first, ask the human, record the answer and update the dossier, or the human runs agentic-tool owner accept-unknown <session> <id> --reason TEXT" ]

let statuses = [ "met"; "not met"; "not verifiable yet" ]

/// The verdict the final gate's assessment must say it read: round and verdict of the newest round, or None when there is no verdict file.
type VerdictState = (int * string) option

let private oneLineText (s: string) = Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim()

/// The assessment schema (pure): `gate` is the owner step's gate, `scenarioIds` the acceptance scenario ids the tool read
/// from spec.md, `isFinal` whether this gate also reads the verdict, `verdict` what the verdict file holds now.
let assessmentProblems (gate: string) (scenarioIds: string list) (isFinal: bool) (verdict: VerdictState) (node: JsonNode | null) : string list =
    match node with
    | :? JsonObject as a ->
        let bad = ResizeArray<string>()
        let add (s: string) = bad.Add("owner_assessment: " + s)
        let gateSaid = str a "gate"
        if gateSaid <> gate then add $"gate must be '{gate}' (this step's gate), got '{gateSaid}'"
        let rows =
            match a["scenarios"] with
            | :? JsonArray as arr ->
                [ for n in arr do
                      match n with
                      | :? JsonObject as o -> yield o
                      | _ -> bad.Add "owner_assessment: scenarios holds an item that is not an object" ]
            | _ ->
                add "scenarios must be an array of {id, status, evidence}"
                []
        let ids = rows |> List.map (fun o -> str o "id")
        let missing = scenarioIds |> List.filter (fun s -> not (List.contains s ids))
        if not missing.IsEmpty then add $"no row for acceptance scenario(s) {csv missing}; every scenario of spec.md gets met, not met or not verifiable yet"
        let extra = ids |> List.filter (fun s -> not (List.contains s scenarioIds)) |> List.distinct
        if not extra.IsEmpty then add $"row(s) for {csv extra}, which are not acceptance scenarios of spec.md"
        for d in ids |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst do add $"scenario {d} has more than one row"
        for o in rows do
            let id = str o "id"
            let status = str o "status"
            let statusText = String.Join(" | ", statuses)
            if not (List.contains status statuses) then
                add $"{id}: status '{status}' is not one of {statusText}"
            let ev = oneLineText (str o "evidence")
            if ev = "" then add $"{id}: evidence is empty (a path, a test name or file:line; for 'not verifiable yet', what is missing)"
            elif ev.Length > 300 then add $"{id}: evidence is over 300 characters; give a path, a test name or file:line"
        match a["drift"] with
        | :? JsonObject as d ->
            for k in [ "asked_but_absent"; "present_but_not_asked" ] do
                match d[k] with
                | :? JsonArray as arr when arr |> Seq.forall (fun (n: JsonNode | null) -> n :? JsonValue) -> ()
                | _ -> add $"drift.{k} must be an array of strings (empty when there is none)"
        | _ -> add "drift must be {asked_but_absent: [...], present_but_not_asked: [...]} (scope drift in both directions)"
        // FR-020 (T028): a change the owner wants is a finding for the human, never an edit. Optional rows {file, claim, suggestion}.
        match a["wanted_changes"] with
        | null -> ()
        | :? JsonArray as arr ->
            for n in arr do
                match n with
                | :? JsonObject as w ->
                    if str w "file" = "" then add "wanted_changes: each item needs file (the file the owner wants changed)"
                    if oneLineText (str w "claim") = "" then add "wanted_changes: each item needs claim (what is wrong or missing)"
                | _ -> add "wanted_changes must be an array of {file, claim, suggestion}"
        | _ -> add "wanted_changes must be an array of {file, claim, suggestion}"
        if isFinal then
            match a["verdict_read"] with
            | :? JsonObject as v ->
                let round = match v["round"] with :? JsonValue as x -> (match x.TryGetValue<int>() with | true, n -> Some n | _ -> None) | _ -> None
                let said = str v "verdict"
                match verdict, round with
                | None, _ when said <> "none" -> add """verdict_read: there is no verdict file yet; say {"round": 0, "verdict": "none"}"""
                | Some _, None -> add "verdict_read.round must be the number of the round whose verdict you read"
                | Some(r, vd), Some n when n <> r || said <> vd -> add $"verdict_read says round {n} {said} but the verdict file of the newest round holds round {r} {vd}"
                | _ -> ()
            | _ -> add "verdict_read is required at the final gate: {round, verdict} of the verdict file you read (verdict none when there is none yet)"
        bad |> Seq.toList
    | _ -> [ "owner_assessment: outputs.assessment is missing; the owner's handoff carries the assessment of the gate (module owner-dossier)" ]

/// The verdict file state the final gate's owner reads.
let verdictState (project: string) (session: string) : VerdictState =
    match ReviewStore.latestVerdict project session with
    | Some(r, Some v) -> Some(r.Round, v.Verdict)
    | _ -> None

/// Where the final gate's owner reads the verdict: the newest round's file, or the first round's when there is none yet.
let verdictFileFor (project: string) (session: string) : string =
    let round = match ReviewStore.rounds project session |> List.tryLast with Some n -> n | None -> 1
    rel project (ReviewStore.verdictPath project session round)

/// Store an accepted assessment per gate with the run records. The tool writes it from the handoff; the agent never does.
let storeAssessment (project: string) (session: string) (gate: string) (runKey: string) (featureDir: string) (a: JsonNode) (now: DateTime) : string =
    let o = JsonObject()
    o["gate"] <- JsonValue.Create gate
    o["run"] <- JsonValue.Create runKey
    o["at"] <- JsonValue.Create(Runs.utcStamp now)
    o["dossier"] <- JsonValue.Create(rel project (Path.Combine(featureDir, "dossier.md")))
    let src = JsonObject()
    for (f, h) in Dossier.currentHashes featureDir do
        src[f] <- (match h with Some x -> JsonValue.Create x :> JsonNode | None -> null)
    o["sources"] <- src
    o["assessment"] <- a.DeepClone()
    // never overwritten: a second file for the same run key (a re-issued card) gets a numeric suffix
    let path =
        let first = assessmentPath project session gate runKey
        let rec pick (n: int) =
            let p = if n = 1 then first else Path.Combine(Path.GetDirectoryName first, Path.GetFileNameWithoutExtension first + $"-{n}.json")
            if File.Exists p then pick (n + 1) else p
        pick 1
    writeJson path o
    rel project path

/// Spec 017 FR-021 (T035): the `owner_assessment_stored` event written when an assessment is accepted. It carries the
/// scenario ids marked `not met` and the dossier's open unknowns at that time, for the metrics of the run report.
let assessmentStoredEvent (project: string) (featureDir: string) (gate: string) (runKey: string) (a: JsonNode) (now: DateTime) : Journal.JournalEvent =
    let notMet =
        match a with
        | :? JsonObject as o ->
            match o["scenarios"] with
            | :? JsonArray as rows ->
                [ for n in rows do
                      match n with
                      | :? JsonObject as x when str x "status" = "not met" -> yield str x "id"
                      | _ -> () ]
            | _ -> []
        | _ -> []
    let unknowns = match Dossier.evaluateIn project featureDir with | Ok r -> r.Unknowns | Error _ -> []
    let p = JsonObject()
    p["gate"] <- JsonValue.Create gate
    p["run"] <- JsonValue.Create runKey
    p["not_met"] <- JsonValue.Create(String.Join(", ", notMet))
    p["unknowns"] <- JsonValue.Create(String.Join(", ", unknowns))
    { At = Runs.utcStamp now; Type = "owner_assessment_stored"; Agent = None; Payload = p }

// ---------------------------------------------------------------------------
// Reading the latest assessment of a gate (Q-R12)
// ---------------------------------------------------------------------------

type Stored =
    { Gate: string
      Run: string
      At: string
      File: string
      NotMet: string list
      Met: int
      Unverifiable: int
      Absent: string list
      Extra: string list
      /// FR-020: changes the owner wants, as `file: claim` lines for the human (the owner edits nothing itself).
      Wanted: string list
      Verdict: (int * string) option }

let private strList (n: JsonNode | null) : string list =
    match n with
    | :? JsonArray as a ->
        [ for x in a do
              match x with
              | :? JsonValue as v ->
                  match v.TryGetValue<string>() with
                  | true, s when not (isNull s) -> yield s
                  | _ -> ()
              | _ -> () ]
    | _ -> []

let private storedOf (project: string) (path: string) : Stored option =
    match readObject path with
    | Some o when str o "run" <> "" ->
        let a = match o["assessment"] with :? JsonObject as x -> x | _ -> JsonObject()
        let rows = match a["scenarios"] with :? JsonArray as r -> [ for n in r do match n with :? JsonObject as x -> yield x | _ -> () ] | _ -> []
        let count (st: string) = rows |> List.filter (fun r -> str r "status" = st) |> List.length
        let drift = match a["drift"] with :? JsonObject as d -> d | _ -> JsonObject()
        let verdict =
            match a["verdict_read"] with
            | :? JsonObject as v ->
                let round = match v["round"] with :? JsonValue as x -> (match x.TryGetValue<int>() with | true, n -> n | _ -> 0) | _ -> 0
                Some(round, str v "verdict")
            | _ -> None
        Some
            { Gate = str o "gate"
              Run = str o "run"
              At = str o "at"
              File = rel project path
              NotMet = rows |> List.filter (fun r -> str r "status" = "not met") |> List.map (fun r -> str r "id")
              Met = count "met"
              Unverifiable = count "not verifiable yet"
              Absent = strList drift["asked_but_absent"]
              Extra = strList drift["present_but_not_asked"]
              Wanted =
                match a["wanted_changes"] with
                | :? JsonArray as w ->
                    [ for n in w do
                          match n with
                          | :? JsonObject as x ->
                              let sug = oneLineText (str x "suggestion")
                              let file = str x "file"
                              let claim = oneLineText (str x "claim")
                              yield $"{file}: {claim}" + (if sug = "" then "" else $" (suggested: {sug})")
                          | _ -> () ]
                | _ -> []
              Verdict = verdict }
    | _ -> None

/// Every accepted assessment of a gate, oldest first by acceptance time (file name breaks a tie).
let assessmentsOf (project: string) (session: string) (gate: string) : Stored list =
    let dir = assessmentDir project session gate
    if not (Directory.Exists dir) then []
    else
        Directory.GetFiles(dir, "*.json")
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList
        |> List.choose (storedOf project)
        |> List.sortWith (fun a b -> match String.CompareOrdinal(a.At, b.At) with 0 -> String.CompareOrdinal(a.File, b.File) | c -> c)

/// The latest accepted assessment of a gate: the one the gate card shows and the gate reads.
let latestAssessment (project: string) (session: string) (gate: string) : Stored option =
    assessmentsOf project session gate |> List.tryLast

// ---------------------------------------------------------------------------
// The human's reason to approve over a `not met` (Q-R9, FR-018)
// ---------------------------------------------------------------------------

let gateNames = [ "spec"; "plan"; "tasks"; "final" ]

type Reason = { Gate: string; Run: string; Text: string; NotMet: string list; Entry: string; At: string }

let readReason (project: string) (session: string) (gate: string) : Reason option =
    match readObject (reasonPath project session gate) with
    | Some o when str o "reason" <> "" ->
        Some { Gate = str o "gate"; Run = str o "run"; Text = str o "reason"; NotMet = strList o["not_met"]; Entry = str o "entry"; At = str o "at" }
    | _ -> None

let private reasonEntry (session: string) (now: DateTime) (gate: string) (notMet: string list) (reason: string) (feature: string option) : Memory.Entry =
    let scope, scopeRef = match feature with Some f -> "feature", f | None -> "project", ""
    { Fields =
        [ yield "id", $"owner-approve-{gate}-{now:yyyyMMddHHmmss}"
          yield "type", "decision"
          yield "scope", scope
          if scopeRef <> "" then yield "scope_ref", scopeRef
          yield "state", "accepted"
          yield "origin", "human"
          yield "author", "human"
          yield "date", now.ToString("yyyy-MM-dd")
          yield "session", session ]
        |> Map.ofList
      Body = $"At the {gate} gate the human approves although the owner found {csv notMet} not met: {oneLineText reason}" }

/// `owner approve-reason <session> <gate> --reason TEXT`: the human's reason, a file in the run records and a `decision` entry.
/// Refused (nothing written): no reason, a gate that is not one of the four, no assessment of the gate, no `not met` in it,
/// or an entry the memory rules refuse (length, secrets).
let approveReason (project: string) (session: string) (gate: string) (reason: string) (now: DateTime) : Result<string, string> =
    if String.IsNullOrWhiteSpace reason then
        Error "a reason is required (--reason TEXT): why approving is right although a scenario is not met"
    elif not (List.contains gate gateNames) then
        Error $"'{gate}' is not an owner gate ({csv gateNames})"
    else
        match latestAssessment project session gate with
        | None -> Error $"no owner assessment of the {gate} gate for session '{session}'; there is nothing to approve over"
        | Some a when a.NotMet.IsEmpty ->
            Error $"the latest assessment of the {gate} gate (run {a.Run}) has no scenario marked not met, so approve needs no reason"
        | Some a ->
            let entry = reasonEntry session now gate a.NotMet reason (Memory.currentFeature project None)
            match Memory.tryWriteEntry project entry with
            | Error e -> Error $"the decision entry was refused ({e}); shorten the reason (at most two sentences); no reason was recorded"
            | Ok() ->
                let o = JsonObject()
                o["gate"] <- JsonValue.Create gate
                o["run"] <- JsonValue.Create a.Run
                o["assessment"] <- JsonValue.Create a.File
                o["not_met"] <- JsonArray(a.NotMet |> List.map (fun s -> JsonValue.Create s :> JsonNode) |> List.toArray)
                o["reason"] <- JsonValue.Create(oneLineText reason)
                o["entry"] <- JsonValue.Create(Memory.id entry)
                o["source"] <- JsonValue.Create "cli"
                o["at"] <- JsonValue.Create(Runs.utcStamp now)
                writeJson (reasonPath project session gate) o
                // Spec 018 FR-001: one decision record per human answer; the reason is scanned for secrets there (FR-005).
                let gateId = "review-" + gate
                let prev = GateRecords.latestFor project "approve_reason" session gateId
                let d =
                    { GateRecords.basic project now session "approve_reason" gateId (GateRecords.laneOfSession project session) with
                        Saw = (GateRecords.sawFile project (Path.Combine(project, a.File)) |> Option.orElse (GateRecords.sawFile project a.File) |> Option.toList)
                        Recommendations = [ $"owner ({gate}, run {a.Run}): not met {csv a.NotMet}" ]
                        Answer = "approve_over_not_met"
                        Reason = reason
                        Supersedes = prev |> Option.map (fun p -> p.Id) |> Option.defaultValue "" }
                GateRecords.write project d |> ignore
                Runs.appendEvents
                    (Runs.sessionDir project session)
                    [ let p = JsonObject()
                      p["gate"] <- JsonValue.Create gate
                      p["not_met"] <- JsonValue.Create(csv a.NotMet)
                      p["entry"] <- JsonValue.Create(Memory.id entry)
                      yield { At = Runs.utcStamp now; Type = "approve_reason_recorded"; Agent = None; Payload = p } ]
                Ok $"reason recorded for the {gate} gate over not met {csv a.NotMet}: {rel project (reasonPath project session gate)} (decision entry {Memory.id entry})"

/// Why the human's `approve` at the gate of owner gate `gate` cannot pass now, or None (pure over the reader results):
/// the latest assessment has a `not met` scenario and no reason of the human matches it (the reason names the
/// assessment run it was given for; a newer assessment needs a new reason).
let reasonRefusal (gate: string) (latest: Stored option) (reason: Reason option) (session: string) (gateKey: string) : string option =
    match latest with
    | Some a when not a.NotMet.IsEmpty ->
        match reason with
        | Some r when r.Run = a.Run -> None
        | stale ->
            let note = match stale with Some r -> $" (the reason on file was given for run {r.Run}, not for the latest assessment, run {a.Run})" | None -> ""
            Some
                $"gate '{gateKey}': the feature owner marked {csv a.NotMet} not met (run {a.Run}), so approve needs the human's reason{note}; the human runs in a terminal: agentic-tool owner approve-reason {session} {gate} --reason TEXT, then replies approve again (reject needs none)"
    | _ -> None

// ---------------------------------------------------------------------------
// The gate card: the owner's and the reviewer's positions (FR-018, FR-019)
// ---------------------------------------------------------------------------

let private wrap (width: int) (text: string) : string list =
    let words = text.Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)
    let lines = ResizeArray<string>()
    let cur = Text.StringBuilder()
    for w in words do
        if cur.Length > 0 && cur.Length + 1 + w.Length > width then
            lines.Add(cur.ToString())
            cur.Clear() |> ignore
        if cur.Length > 0 then cur.Append(' ') |> ignore
        cur.Append(w) |> ignore
    if cur.Length > 0 then lines.Add(cur.ToString())
    lines |> Seq.toList

/// Two blocks side by side (plain text, `|` between): a line of the left block, padded, then the right one.
let sideBySide (leftTitle: string) (left: string list) (rightTitle: string) (right: string list) : string =
    let w = 44
    let col (title: string) (items: string list) = title :: (items |> List.collect (wrap w))
    let l = col leftTitle left
    let r = col rightTitle right
    let n = max l.Length r.Length
    let at (xs: string list) i = if i < xs.Length then xs[i] else ""
    String.Join("\n", [ for i in 0 .. n - 1 -> ((at l i).PadRight w + " | " + at r i).TrimEnd() ])

let private ownerLines (a: Stored) : string list =
    let listOrNone (xs: string list) = if xs.IsEmpty then "none" else String.Join("; ", xs)
    let notMetText = if a.NotMet.IsEmpty then "" else " (" + csv a.NotMet + ")"
    [ "run " + a.Run + ", accepted " + a.At
      $"met {a.Met}; not met {a.NotMet.Length}{notMetText}; not verifiable yet {a.Unverifiable}"
      "asked but absent: " + listOrNone a.Absent
      "present but not asked: " + listOrNone a.Extra ]
    @ (if a.Wanted.IsEmpty then [] else [ "changes the owner wants (findings for you; it edits nothing): " + String.Join("; ", a.Wanted) ])

/// The owner's and the reviewer's positions as recommendations. `readsVerdict`: the final gate, which also reads the
/// verdict file. Empty when there is no assessment yet. When the two differ (the owner has a `not met` and the reviewer
/// approved, or the owner has none and the reviewer asked for changes) both are printed side by side and the card says
/// that neither resolves it; the gate itself already waits for the human's answer.
let positionsText (project: string) (session: string) (gate: string) (readsVerdict: bool) : string =
    match latestAssessment project session gate with
    | None -> ""
    | Some a ->
        let verdict = if readsVerdict then ReviewStore.latestVerdict project session else None
        let ownerObjects = not a.NotMet.IsEmpty
        match verdict with
        | Some(r, Some v) ->
            let reviewerObjects = v.Verdict <> "approved"
            let reviewerLines = [ $"round {r.Round}, source {v.Source}, {v.At}"; $"verdict {v.Verdict}" ]
            if ownerObjects <> reviewerObjects then
                "DISAGREEMENT: the feature owner and the reviewer differ. Both are recommendations; neither resolves it, the human decides.\n"
                + sideBySide "FEATURE OWNER" (ownerLines a) "REVIEWER" reviewerLines
            else
                "RECOMMENDATIONS (the human decides):\n" + sideBySide "FEATURE OWNER" (ownerLines a) "REVIEWER" reviewerLines
        | _ ->
            "RECOMMENDATION of the feature owner (the human decides):\n"
            + String.Join("\n", ownerLines a |> List.map (fun l -> "  " + l))

/// `owner accept-unknown <session> <id> --reason TEXT [--feature DIR] [--target DIR]`. Human-only: the pre-bash hook blocks it
/// while an agent-step session is in progress (Hooks.fs humanOnlyRx).
let runAccept (out: TextWriter) (err: TextWriter) (cwd: string) (argv: string list) : int =
    let usage = "usage: agentic-tool owner accept-unknown <session> <id> --reason TEXT [--feature DIR] [--target DIR]"
    let rec parse (args: string list) (pos: string list) (reason: string option) (feature: string option) (target: string option) =
        match args with
        | [] -> Ok(List.rev pos, reason, feature, target)
        | "--reason" :: v :: r -> parse r pos (Some v) feature target
        | "--feature" :: v :: r -> parse r pos reason (Some v) target
        | "--target" :: v :: r -> parse r pos reason feature (Some v)
        | a :: _ when a.StartsWith "--" -> Error $"unexpected option '{a}'"
        | a :: r -> parse r (a :: pos) reason feature target
    match parse argv [] None None None with
    | Error e ->
        err.WriteLine $"owner accept-unknown: {e} ({usage})"
        2
    | Ok([ session; id ], reason, feature, target) ->
        let project = Path.GetFullPath(defaultArg target cwd)
        let dir =
            match feature with
            | Some f -> Ok(Path.GetFullPath(Path.Combine(project, f)))
            | None -> Dossier.featureDirOf project
        match dir with
        | Error e ->
            err.WriteLine $"owner accept-unknown: {e}"
            2
        | Ok dir ->
            match (try Ok(ownerDir project session) with ex -> Error ex.Message) with
            | Error e ->
                err.WriteLine $"owner accept-unknown: {e}"
                2
            | Ok _ ->
                match acceptUnknown project session dir id (defaultArg reason "") DateTime.UtcNow with
                | Ok msg ->
                    out.WriteLine msg
                    0
                | Error e ->
                    err.WriteLine $"owner accept-unknown: {e}"
                    1
    | Ok _ ->
        err.WriteLine $"owner accept-unknown: {usage}"
        2

/// `owner approve-reason <session> <gate> --reason TEXT [--target DIR]`. Human-only, like `accept-unknown`.
let runApproveReason (out: TextWriter) (err: TextWriter) (now: DateTime) (cwd: string) (argv: string list) : int =
    let usage = "usage: agentic-tool owner approve-reason <session> <gate: spec|plan|tasks|final> --reason TEXT [--target DIR]"
    let rec parse (args: string list) (pos: string list) (reason: string option) (target: string option) =
        match args with
        | [] -> Ok(List.rev pos, reason, target)
        | "--reason" :: v :: r -> parse r pos (Some v) target
        | "--target" :: v :: r -> parse r pos reason (Some v)
        | a :: _ when a.StartsWith "--" -> Error $"unexpected option '{a}'"
        | a :: r -> parse r (a :: pos) reason target
    match parse argv [] None None with
    | Ok([ session; gate ], reason, target) ->
        let project = Path.GetFullPath(defaultArg target cwd)
        match (try approveReason project session gate (defaultArg reason "") now with ex -> Error ex.Message) with
        | Ok msg ->
            out.WriteLine msg
            out.WriteLine "next: the human replies approve at the gate; the tool reads this reason there"
            0
        | Error e ->
            err.WriteLine $"owner approve-reason: {e}"
            1
    | Ok _ ->
        err.WriteLine $"owner approve-reason: {usage}"
        2
    | Error e ->
        err.WriteLine $"owner approve-reason: {e} ({usage})"
        2

let runCli (argv: string list) : int =
    match argv with
    | "accept-unknown" :: rest -> runAccept Console.Out Console.Error (Directory.GetCurrentDirectory()) rest
    | "approve-reason" :: rest -> runApproveReason Console.Out Console.Error DateTime.UtcNow (Directory.GetCurrentDirectory()) rest
    | _ -> Dossier.runCli argv
