module Agentic.Tool.Independence

// Spec 017 FR-011, SC-006 (T031): no assessment or verdict is written by the run that produced the thing it assesses.
//
// Provenance comes from the run records of the session: a run that closed `done` produced the artifacts its handoff
// lists (`artifacts[]`, kept in `run.json`). An artifact is classed by its file name: `spec.md`, `plan.md`, `tasks.md`;
// `dossier.md` is the owner's own file and counts for nothing; every other artifact of a code-writing role is code.
// Q-R7 (decided 2026-12-17): an artifact no run listed (written by the human, or before the pipeline) has no producing
// run, so any run may assess it. The rule applies only to artifacts the pipeline produced.
//
// Who writes: an owner assessment is written by the run whose handoff carries it (known exactly). A verdict is written
// through `review verdict` by a process the tool cannot tie to a run; the tool takes the runs of the session that are
// in progress (dispatched, not a human gate) as the possible writers. That is the limit stated in core/enforcement.yml.

open System
open System.IO
open Agentic.Tool.RunState

type Kind =
    | Spec
    | Plan
    | Tasks
    | Code

let kindName (k: Kind) =
    match k with
    | Spec -> "spec"
    | Plan -> "plan"
    | Tasks -> "tasks"
    | Code -> "code"

/// Roles whose artifacts, other than the documents above, are the feature's code.
let codeRoles = [ "implement"; "test"; "infra"; "docs"; "security" ]

/// The class of an artifact path, or None for the owner's dossier and for files of roles that write no code.
let classify (role: string) (path: string) : Kind option =
    let name = (path.Replace('\\', '/').Split('/') |> Array.last).ToLowerInvariant()
    match name with
    | "spec.md" -> Some Spec
    | "plan.md" -> Some Plan
    | "tasks.md" -> Some Tasks
    | "dossier.md" -> None
    | _ when List.contains role codeRoles -> Some Code
    | _ -> None

/// The artifact classes an owner assessment at `gate` assesses: what exists at that gate.
let assessedBy (gate: string) : Kind list =
    match gate with
    | "spec" -> [ Spec ]
    | "plan" -> [ Spec; Plan ]
    | "tasks" -> [ Spec; Plan; Tasks ]
    | _ -> [ Spec; Plan; Tasks; Code ]

/// The review verdict assesses the code and the documents it was built from.
let verdictAssesses : Kind list = [ Spec; Plan; Tasks; Code ]

/// What one run is known to have produced (its role and the classes of its artifacts).
type Producer = { Run: string; Role: string; Kinds: Kind list }

/// The producing runs of a session (pure over the records): runs that closed `done`, with the classes of their artifacts.
/// `extra` adds the run whose handoff is being judged now (its artifacts are not in a closed record yet).
let producersOf (runs: Runs.Run list) (extra: (string * string * string list) option) : Producer list =
    let fromRun (key: string) (role: string) (artifacts: string list) =
        let kinds = artifacts |> List.choose (classify role) |> List.distinct
        { Run = key; Role = role; Kinds = kinds }
    [ for r in runs do
          if r.State = Closed && r.Result = Some "done" && r.Isolation <> "human" then
              yield fromRun r.Key r.Role r.Artifacts
      match extra with
      | Some(key, role, arts) -> yield fromRun key role arts
      | None -> () ]
    |> List.filter (fun p -> not p.Kinds.IsEmpty)
    // a run listed twice (record and the handoff being judged) keeps its widest entry
    |> List.groupBy (fun p -> p.Run)
    |> List.map (fun (k, ps) -> { Run = k; Role = (List.head ps).Role; Kinds = ps |> List.collect (fun p -> p.Kinds) |> List.distinct })

let producers (sessionDir: string) (extra: (string * string * string list) option) : Producer list =
    let runs, _ = Runs.listRuns sessionDir
    producersOf runs extra

/// Why `writers` may not write an assessment or verdict of `assessed` (pure): each writer that produced one of those
/// classes is named with its run key, role and what it produced. Empty when the rule holds.
let refusals (what: string) (producers: Producer list) (writers: string list) (assessed: Kind list) : string list =
    [ for w in writers |> List.distinct do
          match producers |> List.tryFind (fun p -> p.Run = w) with
          | Some p ->
              let hit = p.Kinds |> List.filter (fun k -> List.contains k assessed)
              if not hit.IsEmpty then
                  let produced = String.Join(", ", hit |> List.map kindName)
                  yield
                      $"independence: run '{p.Run}' (role {p.Role}) produced (or is producing) the {produced} that this {what} assesses, so it may not write the {what} (spec 017 FR-011); a run that did not produce it does"
          | None -> () ]

/// Owner assessment at `gate`, written by run `key` of role `role` whose handoff lists `artifacts`.
let assessmentRefusals (sessionDir: string) (gate: string) (key: string) (role: string) (artifacts: string list) : string list =
    let ps = producers sessionDir (Some(key, role, artifacts))
    refusals "assessment" ps [ key ] (assessedBy gate)

/// Roles whose runs produce the assessed artifacts: a run of one of them that is in progress is producing them now.
let producingRoles = [ "requirements"; "design"; "planning" ] @ codeRoles

/// A verdict is being written while some agent run is in progress: refused when that run produced the assessed
/// artifacts (a closed record says so) or is a run of a role that produces them (it is producing them now).
/// `over`: a run nobody waits for any more (the fix of an older review round).
let verdictRefusalsBut (over: Runs.Run -> bool) (sessionDir: string) : string list =
    let runs = fst (Runs.listRuns sessionDir) |> List.filter (over >> not)
    let live = runs |> List.filter (fun r -> r.State = Dispatched && r.Isolation <> "human")
    let liveProducers =
        [ for r in live do
              if List.contains r.Role producingRoles then
                  yield { Run = r.Key; Role = r.Role; Kinds = verdictAssesses } ]
    refusals "verdict" (producersOf runs None @ liveProducers) (live |> List.map (fun r -> r.Key)) verdictAssesses

let verdictRefusals (sessionDir: string) : string list = verdictRefusalsBut (fun _ -> false) sessionDir
