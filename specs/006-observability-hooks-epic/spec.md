# Epic Specification: Session Observability, Tokens & Agent Hooks

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Taken over by [020 stage 2](../020-project-dashboard/spec.md) (2026-12-23): usage is read from the logs of the hosts instead of an event contract for every agent. FR-003, FR-005 and SC-002 hold there; the rest of this text is kept as history

**Parent / depends on**: [`../005-stable-flow-observability/spec.md`](../005-stable-flow-observability/spec.md)
(sessions bound to Spec Kit MUST exist first)

**Basic UI (separate)**: [`../007-basic-session-ui/spec.md`](../007-basic-session-ui/spec.md)
— ship independently; this epic **enriches** it with usage data later.

**Input**: Token consumption visibility and metering via **hooks for separate agents**.
Basic local UI was split to feature **007**. Implement this epic later after prioritization.

## Epic intent

1. **Token / usage consumption** per session, phase/step, and agent  
2. **Hook-based collection** so specialists emit usage/progress through one contract  
3. Feed totals into the basic session UI (007) when available — UI must not block on this  

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Hook-Based Usage & Progress from Agents (Priority: P1 for this epic)

When a specialist runs, a **hook** records structured events (usage, phase, agent id,
gate outcomes) into the session so metering is consistent across agents.

**Independent Test**: Two different agents emit events through the same hook contract;
session log contains both with correct agent ids.

**Acceptance Scenarios**:

1. **Given** a documented hook contract, **When** any specialist completes a step,
   **Then** an event is appendable to the session without custom per-agent file layouts.
2. **Given** hooks are not installed/available, **When** a session runs, **Then**
   usage provenance is `unavailable` (or skipped) without breaking the SDLC.
3. **Given** coordinator and developer both run, **When** events are listed, **Then**
   each event identifies which agent produced it.

---

### User Story 2 - Token Consumption Visibility (Priority: P1 for this epic)

Operators can inspect token/usage totals per session and per phase/agent (in session
data and/or basic UI once wired).

**Independent Test**: After hooked runs (or manual/estimated feed), totals appear with
honest provenance.

**Acceptance Scenarios**:

1. **Given** usage events with provenance `measured|estimated|unavailable`, **When**
   totals are computed, **Then** summaries show them without inventing precision.
2. **Given** no usage events, **When** UI or session summary opens, **Then** empty/
   unavailable is shown — not fake measured zeros.
3. **Given** basic UI (007) is running, **When** usage data exists, **Then** detail
   view can show totals; when absent, UI still works (007 SC-003).

### Edge Cases

- Host has no token API → estimated/manual/unavailable via hooks policy (TBD).
- Hooks fire out of order → append-only event log orderable by timestamp.
- Secrets must never appear in events or UI payloads.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Epic MUST define a **hook contract** for agent/session events (usage,
  phase, agent id, optional gate).
- **FR-002**: Separate agents MUST participate via the same hooks.
- **FR-003**: System MUST record token/usage with provenance
  (`measured` | `estimated` | `unavailable`).
- **FR-004**: Usage data MUST be consumable by basic UI (007) without making 007
  depend on this epic to ship.
- **FR-005**: Event payloads MUST NOT store secrets.
- **FR-006**: This epic MUST NOT block 005/007/008 delivery.
- **FR-007**: Token source and hook mechanism MUST be decided when the epic is activated.

### Key Entities

- **AgentHook**, **UsageRecord**, **SessionEvent**

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: ≥2 agent roles emit events through one hook contract in a validation run.
- **SC-002**: Operators can view per-session usage (or explicit unavailable).
- **SC-003**: Activating this epic does not require redesigning 005 session binding or
  007 basic list/detail.

## Assumptions

- Deferred until human prioritizes.
- Basic UI is **007**, not this epic.
- Install wizard is **008**, not this epic.

## Open Questions (when activated)

1. Token source: decided, the local logs of the hosts ([020 stage 2](../020-project-dashboard/spec.md)).  
2. Hook mechanism — Cursor hooks / agentic-tool hooks / skill wrappers?  
3. Minimum agent set for v1 hooks?
