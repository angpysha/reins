module Agentic.Tool.Escalation

// Pure escalation rules for dynamic agent dispatch (FR-091, decision Q-B2). No IO, no clock.

type Tier =
    | Simple
    | Strong

let tierName (t: Tier) : string =
    match t with
    | Simple -> "simple"
    | Strong -> "strong"

let tryParseTier (name: string) : Tier option =
    match name with
    | "simple" -> Some Simple
    | "strong" -> Some Strong
    | _ -> None

/// What to do after a refusal.
type Outcome =
    | RetrySameTier
    | EscalateToStrong
    | StopForHuman
    /// The step started at `strong` and reached `retry_cap`: the run is forced to `failed`.
    | ForcedFailed

/// Consecutive refusals per step key: +1 on a refusal, back to 0 on acceptance.
let nextCount (count: int) (accepted: bool) : int =
    if accepted then 0 else count + 1

/// Decide after a refusal. `refusals` already includes this one.
/// - Starts at `simple`: `escalate_after` refusals at `simple` (retry_cap does not apply), then
///   `strong_attempts` refusals at `strong`, then stop for the human.
/// - Starts at `strong`: the plain retry_cap rule, forced `failed` at `attempt >= retry_cap`.
/// `escalateAfter` and `strongAttempts` below 1 count as 1.
let decide
    (startTier: Tier)
    (currentTier: Tier)
    (refusals: int)
    (attempt: int)
    (retryCap: int)
    (escalateAfter: int)
    (strongAttempts: int)
    : Outcome =
    let n = max 1 escalateAfter
    let m = max 1 strongAttempts
    match startTier, currentTier with
    | Strong, _ -> if attempt >= retryCap then ForcedFailed else RetrySameTier
    | Simple, Simple -> if refusals >= n then EscalateToStrong else RetrySameTier
    | Simple, Strong -> if refusals - n >= m then StopForHuman else RetrySameTier
