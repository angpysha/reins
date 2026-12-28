module Agentic.Tool.GateCapture

// Spec 018 stage 1 (FR-001): builds the decision record of a human answer from the run records and writes it
// (GateRecords.fs holds the store). Called by `step done` (the gate verdict), `prior-work answer` and
// `owner approve-reason`. A failed write never blocks the gate; the caller reports it.

open System
open System.IO
open Agentic.Tool.GateRecords

let private rel (root: string) (path: string) = Path.GetRelativePath(root, path).Replace('\\', '/')

/// The files of the feature directory (spec, plan, tasks, dossier, checklists and what else the lane made there), as
/// references with hashes.
let private featureFiles (project: string) : Saw list =
    match Dossier.featureDirOf project with
    | Ok dir -> sawFolder project dir |> List.filter (fun s -> not (ReviewShown.isLitter s.Ref))
    | Error _ -> []

/// The owner assessment shown at an owner gate: the reference, and the recommendation line.
let private ownerSaw (project: string) (session: string) (ownerGate: string) : Saw list * string list =
    match Owner.latestAssessment project session ownerGate with
    | None -> [], []
    | Some a ->
        let saw = sawFile project (Path.Combine(project, a.File)) |> Option.orElse (sawFile project a.File) |> Option.toList
        let text =
            if a.NotMet.IsEmpty then $"owner ({ownerGate}, run {a.Run}): no scenario not met"
            else $"""owner ({ownerGate}, run {a.Run}): not met {String.Join(", ", a.NotMet)}"""
        saw, [ text ]

/// The reviewer's verdict and the findings by severity.
let private reviewerSaw (project: string) (session: string) : Saw list * string list =
    match ReviewStore.latestVerdict project session with
    | None -> [], []
    | Some(r, v) ->
        let bySev = r.Findings |> List.countBy (fun f -> f.Severity) |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
        let sev = if bySev.IsEmpty then "no findings" else String.Join(", ", bySev |> List.map (fun (s, n) -> $"{s} {n}"))
        let saw = v |> Option.bind (fun x -> sawFile project (ReviewStore.verdictPath project session x.Round)) |> Option.toList
        let verdict = match v with Some x -> $"verdict {x.Verdict}" | None -> (match ReviewStore.whyNotCounted project session r.Round with Some why -> $"a verdict {why}, so it does not count" | None -> "no verdict yet")
        let earlier =
            match fst (Owner.untriagedBefore project session) with
            | [] -> []
            | fs -> [ $"""findings of earlier rounds that nobody decided on: {String.Join(", ", fs |> List.map (fun (n, f) -> $"{f.Id} (round {n}, {f.Severity})"))}""" ]
        saw, $"reviewer (round {r.Round}): {verdict}; findings: {sev}" :: earlier

/// The earlier work the prior-work gate showed, and what the check flagged.
let private priorWorkSaw (project: string) (session: string) : Saw list * string list =
    let shown = MemoryPrior.shownOfSession project session
    let flagged = MemoryPrior.flaggedOfSession project session
    let saw =
        shown
        |> List.map (fun s ->
            match sawFile project (Path.Combine(project, s.Path)) with
            | Some x -> x
            | None -> { Ref = s.Path.Replace('\\', '/'); Sha256 = "" })
    saw, [ $"prior-work check: {shown.Length} earlier work shown, {flagged.Length} judged duplicate or conflicts" ]

let private taskOf (project: string) (session: string) : string =
    match ReviewStore.latestVerdict project session with
    | Some(r, _) -> defaultArg r.Task ""
    | None -> ""

let private baseDecision (project: string) (now: DateTime) (session: string) (kind: string) (gate: string) (lane: string) : Decision =
    { basic project now session kind gate lane with Task = taskOf project session }

/// What lies in front of the human at a gate, as references with hashes.
let sawAt (project: string) (session: string) (owner: (string * bool) option) (priorWork: bool) : Saw list =
    featureFiles project
    @ (match owner with Some(g, _) -> fst (ownerSaw project session g) | None -> [])
    @ (match owner with Some(_, true) -> fst (reviewerSaw project session) | _ -> [])
    @ (if priorWork then fst (priorWorkSaw project session) else [])

/// Spec 018 T012: the reason of the human for an answer against a recommendation, at an owner gate or the prior-work gate; empty when
/// there is none. The text that is signed at a gate and the record of the answer both take it from here, or the signature would not fit
/// the record.
let reasonAt (project: string) (session: string) (owner: (string * bool) option) (priorWork: bool) : string =
    match owner with
    | Some(g, _) -> Some g
    | None -> if priorWork then Some "prior-work" else None
    |> Option.bind (Owner.readReason project session)
    |> Option.map (fun r -> r.Text)
    |> Option.defaultValue ""

/// FR-001: the record of a gate verdict that `step done` accepted. `owner` is the owner gate whose assessment the gate
/// shows and whether it also reads the review verdict (`Steps.ownerGateOfGateStep`); `priorWork` is a prior-work gate.
/// `attestation` is the ledger source (`human-attested`, `unattested`). `signed`: the proof, and all the signed text names as
/// shown, which the record then holds too. The result is that of `GateRecords.append`.
let recordSigned
    (signed: Proof.SignedAnswer option)
    (project: string)
    (now: DateTime)
    (session: string)
    (lane: string)
    (gate: string)
    (runKey: string)
    (engineRun: string)
    (answer: string)
    (attestation: string)
    (owner: (string * bool) option)
    (priorWork: bool)
    : Result<(string * Decision option) option, string> =
    let ownerPart = match owner with Some(g, _) -> ownerSaw project session g | None -> [], []
    let reviewPart = match owner with Some(_, true) -> reviewerSaw project session | _ -> [], []
    let priorPart = if priorWork then priorWorkSaw project session else [], []
    let reason = reasonAt project session owner priorWork
    let answerNote =
        if priorWork then
            match MemoryPrior.readAnswer project session with
            | Some a -> [ $"prior-work answer on file: {a.Answer}" ]
            | None -> []
        else []
    let d =
        { baseDecision project now session "gate_verdict" gate lane with
            RunKey = runKey
            EngineRun = engineRun
            Saw = featureFiles project @ fst ownerPart @ fst reviewPart @ fst priorPart
            Recommendations = snd ownerPart @ snd reviewPart @ snd priorPart @ answerNote
            Answer = answer
            Reason = reason
            Source = sourceOfAttestation attestation
            Attestation = attestation }
        |> signedBy signed
    append project (verdictsRecorded project engineRun gate) d

/// `recordSigned` without a signature.
let recordVerdict project now session lane gate runKey engineRun answer attestation owner priorWork : Result<string option, string> =
    recordSigned None project now session lane gate runKey engineRun answer attestation owner priorWork |> Result.map (Option.map (fst >> fun id -> id + ".json"))

/// Spec 018 T015: a gate that ended without a verdict reaching the ledger. `how`: `closed` (the human ran `step close`
/// with the gate open) or `engine_aborted` (the engine run was aborted while the gate was open). The record is a
/// `gate_abandoned`, its answer `<how>_unanswered`, or `<how>_answer_not_passed` when the prompt-submit hook had seen a
/// chat word that never reached `step done`; it is never `approve` or `reject`, because the gate did not decide. Once per
/// engine run and gate. Only the ledger says that a gate was answered: a record with a signature is written before it, and that answer
/// may not have counted (`GateRecords.recordedOnly`). Returns the ids written; a failed write is skipped (never blocks the close).
/// `byFile`: the review that was answered file by file in the chat, when that answer waits: its time, and who sent it.
let recordAbandonedWith (byFile: (string * ChatOrigin.Sender) option) (project: string) (now: DateTime) (session: string) (lock: RunGuard.RunLock) (how: string) : string list =
    let sentBy (sender: ChatOrigin.Sender) =
        match sender with
        | ChatOrigin.Human -> ""
        | ChatOrigin.Other who -> $"; the human did not type it: {who} sent it"
        | ChatOrigin.NotKnown why | ChatOrigin.NoFile why -> $"; who sent it is not known ({why})"
    let answers = RunGuard.readAnswers project session lock.RunId
    [ for og in RunGuard.openGatesOf lock do
          if not (abandonedRecorded project lock.RunId og.Gate) then
              let word = RunGuard.attestationFor lock answers og.Gate
              // given after the card of the gate was shown, as `RunGuard.latestAnswer` has it
              let review =
                  byFile |> Option.filter (fun (at, _) ->
                      match RunGuard.parseTime at, RunGuard.parseTime og.IssuedAt with
                      | Some at, Some issued -> at > issued
                      | _ -> false)
              let note =
                  [ match word with
                    | Some a -> $"the chat word '{a.Verdict}' was seen by the hook but never passed to step done{sentBy (ChatOrigin.look 0 a.Chat a.PromptHash a.From)}"
                    | None -> ()
                    match review with
                    | Some(_, sender) -> $"the review was answered by file in the chat, and that answer was never passed to step done{sentBy sender}"
                    | None -> () ]
              let d =
                  { baseDecision project now session "gate_abandoned" og.Gate lock.WorkflowId with
                      EngineRun = lock.RunId
                      Saw = featureFiles project
                      Recommendations = [ (if how = "closed" then "the human closed the run with this gate open; no verdict reached the gate ledger" else "the engine run ended while this gate was open; no verdict reached the gate ledger") ] @ note
                      Answer = how + (if word.IsSome || review.IsSome then "_answer_not_passed" else "_unanswered")
                      Attestation = "not_applicable" }
              match write project d with
              | Ok _ -> yield d.Id
              | Error _ -> () ]

let recordAbandoned project now session lock how : string list = recordAbandonedWith None project now session lock how
