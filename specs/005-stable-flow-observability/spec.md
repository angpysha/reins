# Feature Specification: Stable Flow, Sessions & Stack Skills

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft — **core scope** (human will prioritize)

**Session**: `_code_agent/20260719-stable-flow` (always paired with this Spec Kit feature)

**Related (separate features / epics)**:

| ID | Topic | Path |
|----|--------|------|
| 006 | Tokens + agent hooks (deferred) | [`../006-observability-hooks-epic/spec.md`](../006-observability-hooks-epic/spec.md) |
| 007 | Basic session UI (separate) | [`../007-basic-session-ui/spec.md`](../007-basic-session-ui/spec.md) |
| 008 | Install wizard for toolchain (separate) | [`../008-install-wizard/spec.md`](../008-install-wizard/spec.md) |

**Input**: Stable pipeline flow: always create `_code_agent` sessions bound to Spec Kit;
lanes proposed by agent but **never auto-selected** (human explicit); stable install of
different skills per tech stack; designer flow improvements. Basic UI, install wizard,
and token/hooks are **separate** specs.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Stable Install of Stack-Specific Skills (Priority: P1)

A developer adapts a repo (e.g. Flutter, .NET, iOS) and gets a **reliable**, repeatable
install of only the skills/rules/agents that pack selection requires — without broken
host projections, missing Spec Kit config, or silent catalog drift.

**Why this priority**: Stability and correct stack skills are the foundation.

**Independent Test**: Install → adapt recommendation for two different stacks → apply →
verify; each repo has the expected pack skills and a healthy ready manifest including
Spec Kit config.

**Acceptance Scenarios**:

1. **Given** a recommendation listing pack `flutter-bloc`, **When** apply runs,
   **Then** that pack’s skills/rules/overlays are present under `.agents/` and projected
   to the host, and unrelated stack packs are absent.
2. **Given** apply completes, **When** verify runs, **Then** it passes structure checks
   and Spec Kit enablement remains readable on the ready manifest.
3. **Given** the tool catalog version changes, **When** verify runs before refresh,
   **Then** the human is warned to re-apply; after apply/sync, staleness clears.
4. **Given** apply fails mid-way, **When** the operator retries, **Then** the result is
   idempotent (no duplicate overlays, no half-ready state without a clear error).

---

### User Story 2 - Every Run Has a Session Bound to Spec Kit (Priority: P1)

Whenever SDLC work starts, the coordinator **always** creates (or resumes) a session
under `_code_agent/{session}/` and binds it to the active Spec Kit feature directory.
Checkpoints, lane decision, and agent handoff data live in the session;
requirements/design/tasks remain Spec Kit-canonical.

**Why this priority**: Resume and audit depend on a real session; Spec Kit alone does
not store runtime control state.

**Independent Test**: Start any lane (including micro); a session folder exists with
`state.json` linking `feature_directory`; Spec Kit `specs/…` is referenced, not replaced.

**Acceptance Scenarios**:

1. **Given** the human starts “Run SDLC for: …”, **When** the coordinator begins,
   **Then** a session exists under `_code_agent/` before specialist work starts.
2. **Given** a session, **When** Spec Kit artifacts are created/updated, **Then**
   `state.json` records the Spec Kit feature path and branch.
3. **Given** a later chat, **When** resume runs, **Then** session + Spec Kit paths are
   both discoverable without inventing prior lane or decisions.
4. **Given** SPEC-KIT DEGRADED, **When** a session runs, **Then** session still exists
   and SDLC supplements are stored under the session artifacts tree.

---

### User Story 3 - Lane Is Never Auto-Selected (Priority: P1)

The agent may **analyze and propose** a cheapest-safe lane with rationale. The human
MUST **explicitly confirm** the lane (or choose a different one). The agent MUST NEVER
silently select or proceed on an assumed lane.

**Why this priority**: User-mandated control; aligns with human-review constitution.

**Independent Test**: Start work without a prior lane choice; agent stops at proposal;
only after explicit human choice does `flow:` get written to session/issue.

**Acceptance Scenarios**:

1. **Given** new work with no lane yet, **When** the coordinator assesses the request,
   **Then** it presents a proposal (recommended lane + alternatives + why) and waits.
2. **Given** a proposal, **When** the human replies with an explicit lane
   (e.g. “use fast” / “full”), **Then** session and tracker are tagged `flow:{lane}`.
3. **Given** no explicit human lane decision, **When** any specialist would start,
   **Then** work does not advance past intake/proposal.
4. **Given** the human overrides the recommendation, **When** the heavier/lighter lane
   is chosen, **Then** the agent proceeds with that lane without re-selecting on its own.

---

### User Story 4 - Improved, Explicit Flow Control (Priority: P2)

The improved flow makes stability gates, session binding, lane confirmation, and stack
skill install **explicit checkpoints** with clear failure messages — reducing “agents
wing it” behavior.

**Independent Test**: Walk install → adapt → apply → SDLC start → lane confirm → phase 1
using the improved checklist; each step has a pass/fail signal.

**Acceptance Scenarios**:

1. **Given** manifest not ready, **When** SDLC start is requested, **Then** the agent
   refuses and points to adapt/apply (does not invent a pipeline).
2. **Given** ready manifest but no session, **When** SDLC starts, **Then** session
   creation is mandatory and logged.
3. **Given** pack/skill install issues, **When** verify runs, **Then** errors name the
   missing skill/pack rather than a generic failure.

### Edge Cases

- Human says “just do it” without a lane → agent still requires an explicit lane name
  before leaving proposal.
- Multiple sessions for one Spec Kit feature → resume must pick latest or ask.
- Windsurf/manual hosts with partial projection → verify must report host-specific gaps.
- Re-apply with pack removed → old pack skills removed or archived, not left active.
- Concurrent agents writing session files → prefer append-only event logs; conflict
  behavior defined at plan time if needed.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Pipeline runtime MUST always create or resume a `_code_agent/{session}/`
  session at SDLC start, for every lane including micro/spike.
- **FR-002**: Every session MUST bind to Spec Kit via recorded `feature_directory` (and
  constitution path when enabled); Spec Kit remains canonical for spec/plan/tasks.
- **FR-003**: Agents MUST NOT auto-select a lane. They MAY propose; humans MUST
  explicitly confirm or choose before work past proposal.
- **FR-004**: Session state MUST record: lane (`flow`), lane decision source
  (`human_explicit` | `human_accepted_proposal`), phase, owner agent, Spec Kit paths,
  gate results, and extensible agent metadata (hooks for later observability epic).
- **FR-005**: Stack-specific skill installation MUST be driven by packs/recommendation
  and MUST be idempotent, verifiable, and stable across re-apply.
- **FR-006**: Ready manifest after apply MUST preserve Spec Kit configuration and other
  fields required for verify/agents (fixes current drop of `spec_kit`).
- **FR-007**: Verify MUST surface actionable errors for missing pack skills, stale
  catalog, missing Spec Kit dir when enabled, and host projection gaps.
- **FR-008**: Coordinator playbook MUST include an explicit preflight:
  ready manifest → session bound → lane confirmed → then Spec Kit phase commands.
- **FR-009**: Session files MUST NOT store secrets (PATs, raw env tokens); redaction
  rules apply.
- **FR-010**: Designer-proposed flow improvements listed below MUST be treated as
  in-scope for **005** per the Decisions table and slice order; items marked
  separate (006/007/008) are out of scope here. Pack lockfile MUST NOT block the
  first delivery slice (Decision B).
- **FR-011**: When the manifest tracker is beads, all issue-tracker commands MUST use
  **`br`** (beads_rust). Agents MUST **never** invoke **`bd`**. If any source suggests
  `bd`, correct to `br` before running. Triage MAY use **`bv`** with `br`. **Client
  install:** `install` / `apply` / `sync` MUST deliver `rules/beads.mdc` and the
  **`br`-only hard-lock section on every enabled agent** into the client repo and host
  projection; `verify` MUST fail if `beads.mdc` is missing after install.

### Key Entities

- **Session**: `_code_agent/{id}/` runtime record bound to a Spec Kit feature.
- **LaneDecision**: Proposal + human confirmation; never agent-only commit.
- **Checkpoint/Step**: Existing checkpoint model; extension points reserved for epic 006.
- **AgentHandoffMeta**: Current owner, blockers, last gate, next expected command.
- **PackSkillInstall**: Recommendation-driven set of skills/rules/overlays for a stack.

### Proposed Flow Improvements *(designer recommendations — 005)*

1. **Preflight gate** before any specialist: `verify` clean (or known warnings only) +
   session bound + lane confirmed.
2. **Single progress event log** per session (`events.jsonl`) for gates, lane, and
   agent switches — resume/UI consumers; **slice 2 of 005** (with or after twin IDs /
   lockfile work); see Decisions. First slice uses `state.json` + existing checkpoint
   step files only.
3. **Pack lockfile** (e.g. `.agents/pack.lock.json`) for reproducible stack installs
   and drift detection — **slice 2 of 005** (after skill healthcheck); see Decisions.
4. **Skill healthcheck** after apply: required skill paths + primary host projection;
   fail verify on miss — **slice 1 of 005** (with manifest/`spec_kit` preserve).
5. **Lane proposal card**: recommended, alternatives, risk if wrong, relative cost in
   *phases* (not token meters — those are epic 006).
6. **Spec Kit + session twin IDs** (session→feature, feature→latest session).
7. **Stability budget**: fix apply/manifest/verify before any dashboard work (006/007).

### Decisions (grill-with-docs)

| Date | Topic | Choice | Meaning |
|------|--------|--------|---------|
| 2026-07-19 | Pack lockfile timing | **B** | First 005 delivery slice: preserve `spec_kit` + skill healthcheck + named verify errors. **Pack lockfile is in-scope for 005 but only after that slice** (follow-on). Not deferred to 006. |
| 2026-07-19 | `events.jsonl` timing | **B** | First slice: `state.json` + existing checkpoint steps (lane, twin ids, phase). **`events.jsonl` in slice 2 of 005** (with/after twin-ID hardening / lockfile). Not deferred solely to 007. |
| 2026-07-19 | Beads CLI | **`br` only** | Mandatory: use **`br`**, never **`bd`**. Constitution + `beads.mdc`. **Client install** projects rule + hard-lock section on **all** agents via install/apply/sync; verify requires `beads.mdc` (+ coordinator text when ready). |

### Deferred / separate (do not implement under 005)

- Token/usage + agent hooks → **006**
- Basic session UI → **007**
- Install wizard → **008**
- Degraded banners for “token metering off” → **006**

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% of new SDLC starts in validation create a `_code_agent` session
  before specialist implementation work.
- **SC-002**: In test runs, agents never write `flow:` without a prior explicit human
  lane message (0 silent auto-selects).
- **SC-003**: Two different stack recommendations produce disjoint skill sets matching
  packs, with verify pass after apply.
- **SC-004**: After apply, ready manifest retains Spec Kit enablement in 100% of
  dry-run installs in the test plan.
- **SC-005**: Critical install/apply failures produce named missing skill/pack errors
  (not only generic exit codes) in verify output.
- **SC-006**: Preflight checklist blocks SDLC start when lane is unconfirmed or session
  missing.
- **SC-007**: After client `install`/`apply`/`sync`, `rules/beads.mdc` is present and every
  enabled agent persona states **`br` only / never `bd`**; verify fails if the rule or
  coordinator hard-lock text is missing.

## Assumptions

- Work continues on branch `ai-pipleine-refactor`.
- Session `20260719-stable-flow` is the working session for **005**.
- Pack system remains the mechanism for stack-specific skills (no second plugin system
  in 005).
- Epic **006** owns observability; 005 only reserves session extension fields/hooks
  so 006 can attach later without redesign.
- Companion specs `001`–`004` remain valid (especially manifest `spec_kit` preserve).
- Constitution principles still apply; “never auto-select lane” strengthens human review.

## Open Questions (grill-with-docs)

All 005 planning blockers resolved:

1. ~~Pack lockfile~~ — **B** (after skill healthcheck; still in 005).
2. ~~events.jsonl~~ — **B** (slice 2; first slice uses `state.json` + steps).

*(Token source / UI shape — 006/007 — not grilled here.)*

### Implied delivery slices (for `/speckit-plan`)

| Slice | In scope |
|-------|----------|
| **1** | Preserve `spec_kit` on apply; skill healthcheck + named verify errors; always session↔Spec Kit via `state.json`; lane propose + human confirm; preflight; twin ids in `state.json`; enforce **`br` never `bd`** in coordinator/agents playbooks |
| **2** | Pack lockfile; `events.jsonl`; deepen drift/resume as needed |
| **Out** | 006 tokens/hooks; 007 basic UI; 008 install wizard |
