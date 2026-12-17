module Agentic.Tool.Owner

// Spec 017 FR-012, FR-015, FR-017, FR-024 (T024, T026, T027, T029): the feature owner at run time.
//   - assignment of the owner when the lane is confirmed (an event and a record, before the first card);
//   - the refusals of an owner handoff: dossier check, stale dossier, open `unknown`, assessment schema;
//   - the assessment stored per gate with the run records;
//   - the human-only verb `owner accept-unknown`.
//
// Paths (Q-R12, proposed by increment E, to be confirmed), next to the verdict file `review/round-<n>/verdict.json`:
//   _code_agent/<session>/review/owner/<gate>.json            the latest accepted assessment of a gate
//   _code_agent/<session>/review/owner/accepted-unknown.json  the unknowns the human accepted, with the reason
//   _code_agent/<session>/review/owner/assignment.json        the owner assignment of the session

open System
open System.IO
open System.Text.Json.Nodes
open Agentic.Tool.Journal

let ownerDir (project: string) (session: string) : string = Path.Combine(ReviewStore.reviewDir project session, "owner")
let assessmentPath (project: string) (session: string) (gate: string) : string = Path.Combine(ownerDir project session, $"{gate}.json")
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
    let path = assessmentPath project session gate
    writeJson path o
    rel project path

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

let runCli (argv: string list) : int =
    match argv with
    | "accept-unknown" :: rest -> runAccept Console.Out Console.Error (Directory.GetCurrentDirectory()) rest
    | _ -> Dossier.runCli argv
