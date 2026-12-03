module Agentic.Tool.Budget

// Pure budget rules for dynamic agent dispatch (FR-044..FR-047). No IO, no clock.

type BudgetStatus =
    | Ok
    | Warn
    | Over

/// Core defaults (FR-045). A lane's `budgets` override them per missing key.
let defaultOrchestratorTokens = 30000
let defaultBriefTokens = 1500
let defaultHandoffTokens = 1200

let defaultArtifactLines : (string * int) list =
    [ "spec", 120; "plan", 200; "tasks", 150; "code", 400 ]

/// est_tokens = ceil(bytes / 4). Negative sizes count as 0.
let estTokens (bytes: int) : int =
    if bytes <= 0 then 0 else (bytes + 3) / 4

/// Whole percent of `limit` used, rounded down. A limit <= 0 gives 0.
let percent (used: int) (limit: int) : int =
    if limit <= 0 || used <= 0 then 0
    else int ((int64 used * 100L) / int64 limit)

/// ok below 70%, warn from 70% (inclusive), over from 100% (inclusive). A limit <= 0 is ok (no budget).
let status (used: int) (limit: int) : BudgetStatus =
    if limit <= 0 then Ok
    elif int64 used * 100L >= int64 limit * 100L then Over
    elif int64 used * 100L >= int64 limit * 70L then Warn
    else Ok

let statusName (s: BudgetStatus) : string =
    match s with
    | Ok -> "ok"
    | Warn -> "warn"
    | Over -> "over"

/// Orchestrator load = kernel + lane card + cumulative step cards + consumed handoffs (all est_tokens).
let orchestratorLoad (kernel: int) (laneCard: int) (cards: int list) (handoffs: int list) : int =
    kernel + laneCard + List.sum cards + List.sum handoffs

/// Line limit for an artifact kind: the lane's `artifact_lines` first, then the core default, else None.
let artifactLineLimit (laneLines: Map<string, int>) (kind: string) : int option =
    match Map.tryFind kind laneLines with
    | Some n -> Some n
    | None -> defaultArtifactLines |> List.tryFind (fun (k, _) -> k = kind) |> Option.map snd

/// Budget status of an artifact against its line limit; None when the kind has no limit.
let artifactStatus (laneLines: Map<string, int>) (kind: string) (lines: int) : BudgetStatus option =
    artifactLineLimit laneLines kind |> Option.map (fun limit -> status lines limit)
