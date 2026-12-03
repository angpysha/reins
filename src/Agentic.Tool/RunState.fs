module Agentic.Tool.RunState

// Run state machine for dynamic agent dispatch (data-model.md "Run state machine").
// Pure: transitions take the cap decision as an input (see Escalation) and time is passed in.

open System

type RunState =
    | Opened
    | Dispatched
    | Closed
    | Rejected
    | Failed
    | Aborted
    | Stale

/// What happened to the run.
type RunEvent =
    /// `step next` hands the card out (first time or re-issue).
    | StepNext
    /// `step done` accepted a handoff with `result = done`.
    | DoneValid
    /// `step done` refused the handoff, or it said `failed` / `blocked`.
    /// `capReached = true` forces the run to `failed` instead of `rejected`.
    | DoneRefused of capReached: bool
    /// Age > `stale_after_min` with no handoff, observed on read.
    | MarkStale
    /// The engine aborted the run (gate reject).
    | Abort
    /// Human `step next --retry <key>` on a `failed` run.
    | Retry

let stateName (s: RunState) : string =
    match s with
    | Opened -> "opened"
    | Dispatched -> "dispatched"
    | Closed -> "closed"
    | Rejected -> "rejected"
    | Failed -> "failed"
    | Aborted -> "aborted"
    | Stale -> "stale"

let tryParseState (name: string) : RunState option =
    match name with
    | "opened" -> Some Opened
    | "dispatched" -> Some Dispatched
    | "closed" -> Some Closed
    | "rejected" -> Some Rejected
    | "failed" -> Some Failed
    | "aborted" -> Some Aborted
    | "stale" -> Some Stale
    | _ -> None

/// Terminal until a human acts: closed, failed, aborted.
let isTerminal (s: RunState) : bool =
    match s with
    | Closed | Failed | Aborted -> true
    | _ -> false

let private eventName (e: RunEvent) : string =
    match e with
    | StepNext -> "step next"
    | DoneValid -> "step done (valid)"
    | DoneRefused _ -> "step done (refused)"
    | MarkStale -> "stale"
    | Abort -> "abort"
    | Retry -> "retry"

/// Apply one event. Returns the new state and attempt, or an error for an illegal transition.
/// `attempt` starts at 1. Re-issuing a `rejected` or `stale` run adds 1; a human `Retry` resets it to 1.
let transition (state: RunState) (attempt: int) (event: RunEvent) : Result<RunState * int, string> =
    let illegal () =
        Error(sprintf "illegal transition: %s on a %s run" (eventName event) (stateName state))
    match state, event with
    | Opened, StepNext -> Ok(Dispatched, attempt)
    | Rejected, StepNext -> Ok(Dispatched, attempt + 1)
    | Stale, StepNext -> Ok(Dispatched, attempt + 1)
    | Dispatched, DoneValid -> Ok(Closed, attempt)
    | Dispatched, DoneRefused true -> Ok(Failed, attempt)
    | Dispatched, DoneRefused false -> Ok(Rejected, attempt)
    | Dispatched, MarkStale -> Ok(Stale, attempt)
    // A stale run may still take its handoff: validated exactly like a dispatched run.
    | Stale, DoneValid -> Ok(Closed, attempt)
    | Stale, DoneRefused true -> Ok(Failed, attempt)
    | Stale, DoneRefused false -> Ok(Rejected, attempt)
    | Failed, Retry -> Ok(Dispatched, 1)
    | (Opened | Dispatched | Rejected | Stale), Abort -> Ok(Aborted, attempt)
    | _ -> illegal ()

/// `stale` is derived on read: a `dispatched` run with no handoff older than `staleAfterMin`.
let isStale (state: RunState) (handoffPresent: bool) (dispatchedAt: DateTime) (now: DateTime) (staleAfterMin: int) : bool =
    state = Dispatched
    && not handoffPresent
    && (now - dispatchedAt).TotalMinutes > float staleAfterMin

/// The state to show: `Stale` when `isStale`, else the stored state.
let effectiveState (state: RunState) (handoffPresent: bool) (dispatchedAt: DateTime) (now: DateTime) (staleAfterMin: int) : RunState =
    if isStale state handoffPresent dispatchedAt now staleAfterMin then Stale else state
