# Feature Specification: Pipeline SDLC (As-Is)

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft

**Input**: Capture existing pipeline SDLC docs as Spec Kit — sources:
`docs/reference/pipeline-spec.md`, `docs/agent-workflow.md`, `docs/reference/pipeline-flows.md`,
`core/agents/*`, `core/skills/sdlc-orchestrator/SKILL.md`

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Run a Full Feature Through Ten Phases (Priority: P1)

A product engineer asks the coordinator to deliver a feature. The coordinator picks the
full lane, creates a feature branch, drives Spec Kit commands, routes specialists, runs
gates, and waits for human approval at each boundary until a PR is ready.

**Why this priority**: This is the primary value of the pipeline product.

**Independent Test**: Describe a non-trivial feature; verify phase order 1→10 with Spec
Kit commands, human review, and gate pass before each advance.

**Acceptance Scenarios**:

1. **Given** manifest `status: ready` and Spec Kit enabled, **When** the human runs
   “Run SDLC for: {feature}”, **Then** the coordinator owns lifecycle and specialists
   talk only to the coordinator.
2. **Given** a phase with a matching Spec Kit command, **When** that phase runs,
   **Then** the command executes and its artifact is canonical; SDLC supplements do not
   contradict it.
3. **Given** a gate script fails or analyze is red, **When** the coordinator evaluates
   the boundary, **Then** the phase does not advance.

---

### User Story 2 - Choose the Cheapest Safe Lane (Priority: P1)

For a bug with a repro, or a one-file chore, the coordinator must not force a full
ten-phase run.

**Why this priority**: Token cost and review load explode if every change uses full.

**Independent Test**: Provide spike / micro / short / fast / full scenarios; lane tag
and phase set match the decision table in docs (see also `004-lanes-checkpoints`).

**Acceptance Scenarios**:

1. **Given** exploration-only work, **When** lane is chosen, **Then** spike is used and
   no delivery PR is required.
2. **Given** a bug with repro and no contract/data change, **When** lane is chosen,
   **Then** fast is used and tester still runs.
3. **Given** the human forces a heavier lane than needed, **When** the coordinator
   responds, **Then** it warns before proceeding.

---

### User Story 3 - Human Review at Every Gate (Priority: P1)

After each gate pass, work stops for explicit human approval before the next phase.

**Why this priority**: Constitution Principle II; separates agentic engineering from
vibe coding.

**Independent Test**: Simulate gate pass without approval; phase must not advance.

**Acceptance Scenarios**:

1. **Given** gate scripts passed, **When** human has not approved, **Then** coordinator
   does not advance or close the tracker issue.
2. **Given** human approval, **When** next phase starts, **Then** checkpoint/session
   state reflects the advance.

---

### User Story 4 - Spec Kit Degraded Continues Safely (Priority: P2)

If Spec Kit is unavailable, agents state degraded mode and keep the same gates using
session SDLC documents.

**Independent Test**: Disable Spec Kit; full lane still hits gates and human review.

**Acceptance Scenarios**:

1. **Given** Spec Kit unavailable, **When** a phase runs, **Then** agents state
   SPEC-KIT DEGRADED and write session supplements under `_code_agent/`.
2. **Given** degraded mode, **When** a gate runs, **Then** gate scripts remain
   authoritative.

### Edge Cases

- Parallel tracks / multiple developers: one Spec Kit feature dir per branch; one
  developer per task.
- Phase 8.5 security review only when auth/secrets/data-exposure changes.
- Phase 3 PO check is optional.
- Re-entry after chat loss: resume from `_code_agent/` checkpoint, not from memory.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Pipeline MUST support phases Intake → Grilling → (optional PO) →
  Requirements → Design → Planning → Implementation → Testing → (conditional Security)
  → Review/Docs → Closeout/PR.
- **FR-002**: Coordinator MUST be the only hub; specialists MUST NOT call each other.
- **FR-003**: When Spec Kit is enabled, phases MUST drive the matching Spec Kit
  commands per the authoritative map (owned under migration feature `001`).
- **FR-004**: Gate scripts from the manifest MUST pass before human review at phase
  boundaries; coordinator MUST re-run gates authoritatively.
- **FR-005**: Implementation MUST enforce Definition of Ready before Phase 7 and
  one-task-per-developer runs.
- **FR-006**: Tester MUST produce adversarial coverage against acceptance criteria and
  pass the test gate before closeout.
- **FR-007**: Session working artifacts MUST live under `_code_agent/{session}/` until
  Phase 9 publish to `docs/sdlc/` naming patterns.
- **FR-008**: Tracker issues MUST use the configured tracker (`br` when beads).
- **FR-009**: PR open/closeout MUST follow manifest `pr.type` after final human
  approval.
- **FR-010**: Agents MUST surface assumptions/risks and wait for human decisions on
  destructive or significant choices.

### Key Entities

- **Phase**: Ordered pipeline stage with owner agent, inputs, outputs, gate.
- **Lane**: Process intensity that trims phases.
- **Gate**: Machine pre-check script exit status at a boundary.
- **Session**: Checkpoint folder for resume and working supplements.
- **Feature Spec Bundle**: Spec Kit `specs/NNN-slug/` artifacts.
- **Specialist**: Persona invoked only via coordinator.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: A full-lane walkthrough lists all mandatory phases with owner and Spec
  Kit command (or degraded note) without contradiction across primary docs.
- **SC-002**: Lane decision for five sample work types matches the cheapest safe lane
  table with zero forced full-lane defaults for micro/spike cases.
- **SC-003**: 100% of phase advances in a dry-run checklist require an explicit human
  approval step after gate pass.
- **SC-004**: Session-first vs publish paths are described consistently in workflow
  and checkpoint docs.

## Assumptions

- This spec documents **as-is intended behavior** from existing docs/agents; code does
  not automate Spec Kit slash commands (see `003-agentic-tool`).
- Authoritative phase↔Spec Kit map consolidation is owned by `001-docs-agents-speckit`.
- Pack overlays may add stack duties but must not redefine hub-and-spoke or human review.
