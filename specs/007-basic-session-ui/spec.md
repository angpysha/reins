# Feature Specification: Basic Session UI

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Implemented — MVP local file-backed UI (`scripts/session-ui.ps1`) + UX polish
(search/sort, sectioned detail, refresh, relative times, soft-fail banners)

**Depends on**: [`../005-stable-flow-observability/spec.md`](../005-stable-flow-observability/spec.md)
(sessions under `_code_agent/` bound to Spec Kit)

**Related (later)**: [`../006-observability-hooks-epic/spec.md`](../006-observability-hooks-epic/spec.md)
may enrich this UI with token totals once hooks exist — **not required** for basic UI v1.

**Input**: Provide a **basic local UI** (e.g. local website) for pipeline sessions:
list sessions, show checkpoints, gates, lane decision, Spec Kit link, and basic agent
handoff fields — without waiting for full token/hooks epic.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Browse Sessions Locally (Priority: P1)

An operator opens a basic local UI and sees sessions under `_code_agent/` with lane,
status, and Spec Kit feature path — without opening raw JSON by hand.

**Why this priority**: Makes sessions usable for humans; unblocks day-to-day visibility.

**Independent Test**: With ≥1 session on disk, start UI; session appears in list with
correct feature path.

**Acceptance Scenarios**:

1. **Given** `_code_agent/` contains one or more sessions, **When** the UI starts,
   **Then** each session is listed with id, lane (or “unconfirmed”), and feature path.
2. **Given** no sessions exist, **When** the UI starts, **Then** it shows an empty
   state with a short hint (not an error crash).
3. **Given** a session `state.json` is malformed, **When** the list loads, **Then**
   that row fails soft with an indicator; other sessions still show.

---

### User Story 2 - Session Detail: Checkpoints & Agent Data (Priority: P1)

Selecting a session shows checkpoints/steps, gate history (if present), Spec Kit link,
and basic agent metadata (current phase, owner agent, blockers, last gate).

**Independent Test**: Open detail for a session that has steps and `state.json` fields;
all expected sections render.

**Acceptance Scenarios**:

1. **Given** a session with steps under `steps/`, **When** detail opens, **Then**
   checkpoints/steps are listed in a readable order.
2. **Given** Spec Kit `feature_directory` in state, **When** the human uses the Spec
   Kit link/control, **Then** they get the feature path (or openable reference).
3. **Given** agent handoff fields in state (or defaults), **When** detail opens,
   **Then** phase/owner/blockers/last gate are visible or explicitly “not set”.
4. **Given** token/hooks data is absent (epic 006 not done), **When** detail opens,
   **Then** the UI does not require tokens — optional “usage unavailable” placeholder
   only.

---

### User Story 3 - Run Locally Without Cloud (Priority: P2)

The basic UI runs on the developer machine against the repo’s `_code_agent/` (file-backed).

**Independent Test**: Start UI with only local files; no network dependency for core
list/detail.

**Acceptance Scenarios**:

1. **Given** offline network, **When** list/detail are used, **Then** core views still
   work from disk.
2. **Given** the UI process stops, **When** restarted, **Then** it re-reads current
   disk state (no separate DB required for v1).

### Edge Cases

- Multiple sessions for one Spec Kit feature → list all; mark latest if detectable.
- Secrets in session files → UI MUST redact or refuse to render secret-looking values.
- Very large `events.jsonl` → UI may truncate with “show more” rather than hang.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: A basic local UI MUST list sessions from `_code_agent/`.
- **FR-002**: Session detail MUST show checkpoints/steps, Spec Kit binding, lane
  decision status, and basic agent handoff fields when present.
- **FR-003**: UI MUST be usable without epic 006 (tokens/hooks optional placeholders).
- **FR-004**: UI MUST be file-backed for v1 (no required cloud service).
- **FR-005**: UI MUST NOT display secrets; apply redaction rules.
- **FR-006**: UI start/stop MUST be documentable as a single local command or script
  (exact mechanism chosen at plan time).
- **FR-008**: Session list SHOULD support search/filter by name or lane and sort by
  updated time, with a clear empty state when nothing matches or no sessions exist.
- **FR-009**: Session detail SHOULD present clear sections (Overview, Spec Kit, Lane,
  Agent handoff, Steps/checkpoints, Events when present) with breadcrumbs back to the list.
- **FR-010**: Soft-fail and server errors SHOULD render as friendly banners/pages, not
  raw stack dumps.
- **FR-011**: UI SHOULD offer a Refresh control and optional auto-refresh, and SHOULD
  show relative timestamps where dates are available.
- **FR-012**: Layout SHOULD be usable on narrow (mobile) viewports.

### Key Entities

- **SessionSummary**: id, lane, status, feature_directory, updated time
- **SessionDetail**: steps/checkpoints, gates, agent handoff, Spec Kit refs
- **UiEmptyState**: guidance when no sessions exist

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Operator can open session list and identify the active Spec Kit feature
  path without opening files manually.
- **SC-002**: For a sample session with steps, detail view shows checkpoints and agent
  fields in under one navigation action from the list.
- **SC-003**: UI remains usable when usage/token data is absent.
- **SC-004**: Core list/detail works offline against local `_code_agent/`.

## Assumptions

- Separate from install wizard (`008`) and from tokens/hooks epic (`006`).
- May ship before or after wizard; does not replace CLI verify.
- Visual polish (search, sections, refresh, relative times) is part of the shipped UX
  slice; correctness and soft-fail stability remain primary.
- Exact stack (static HTML vs tiny local server) decided at plan/grill when prioritized.

## Open Questions (when prioritized)

1. Static generated pages vs small local server?
2. Read-only v1 only, or allow “resume hints” actions later?
