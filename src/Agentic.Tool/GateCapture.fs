module Agentic.Tool.GateCapture

// Spec 018 stage 1 (FR-001): builds the decision record of a human answer from the run records and writes it
// (GateRecords.fs holds the store). Called by `step done` (the gate verdict), `prior-work answer` and
// `owner approve-reason`. A failed write never blocks the gate; the caller reports it.

open System
open System.IO
open Agentic.Tool.GateRecords

let private rel (root: string) (path: string) = Path.GetRelativePath(root, path).Replace('\\', '/')

/// The files of the feature directory the gates judge, as references with hashes.
let private featureFiles (project: string) : Saw list =
    match Dossier.featureDirOf project with
    | Ok dir -> [ "spec.md"; "plan.md"; "tasks.md"; "dossier.md" ] |> List.choose (fun n -> sawFile project (Path.Combine(dir, n)))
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
        let verdict = match v with Some x -> $"verdict {x.Verdict}" | None -> "no verdict yet"
        saw, [ $"reviewer (round {r.Round}): {verdict}; findings: {sev}" ]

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

/// FR-001: the record of a gate verdict that `step done` accepted. `owner` is the owner gate whose assessment the gate
/// shows and whether it also reads the review verdict (`Steps.ownerGateOfGateStep`); `priorWork` is a prior-work gate.
/// `attestation` is the ledger source (`human-attested`, `unattested`). Ok None: already recorded for this run and gate.
let recordVerdict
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
    : Result<string option, string> =
    if verdictRecorded project engineRun gate then Ok None
    else
        let ownerPart = match owner with Some(g, _) -> ownerSaw project session g | None -> [], []
        let reviewPart = match owner with Some(_, true) -> reviewerSaw project session | _ -> [], []
        let priorPart = if priorWork then priorWorkSaw project session else [], []
        let reason =
            match owner with
            | Some(g, _) -> Owner.readReason project session g |> Option.map (fun r -> r.Text) |> Option.defaultValue ""
            | None -> ""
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
        write project d |> Result.map Some
