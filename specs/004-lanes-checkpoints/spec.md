# Feature Specification: Lanes & Checkpoints (As-Is)

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft

**Input**: Capture `docs/lanes-and-checkpoints.md`, `docs/reference/agent-checkpoints.md`,
lane sections of `docs/reference/pipeline-flows.md`, and checkpoint CLI behavior in
`src/Agentic.Tool/Checkpoint.fs`.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Pick Lane and Tag Work (Priority: P1)

The coordinator selects spike, micro, short, fast, or full; tags the tracker issue and
session state with `flow:…`; trims phases and Spec Kit depth accordingly.

**Why this priority**: Wrong lane wastes tokens or skips required safety.

**Independent Test**: Five work samples → five expected lanes and phase sets.

**Acceptance Scenarios**:

1. **Given** one-file trivial chore, **When** lane is chosen, **Then** micro runs
   (implementation → review → closeout) without full BA/architect path.
2. **Given** feature with API/data/auth impact, **When** lane is chosen, **Then** full
   is required.
3. **Given** any lane, **When** work is tracked, **Then** `flow:` tag is present on
   the issue/session.

---

### User Story 2 - Resume Across Chats via Checkpoints (Priority: P1)

An agent session ends mid-feature. A new chat resumes from `_code_agent/{session}/`
using checkpoint resume projection without inventing prior decisions.

**Independent Test**: Create session with steps/artifacts; `checkpoint resume` shows
prior state.

**Acceptance Scenarios**:

1. **Given** an active session directory, **When** `checkpoint start/done/log` are
   used, **Then** step files exist under `_code_agent/{session}/steps/…`.
2. **Given** saved artifacts, **When** `checkpoint read/ls` runs, **Then** artifacts
   under `_code_agent/{session}/artifacts/` are listed/readable.
3. **Given** gate events recorded, **When** metrics/resume run, **Then** gate
   pass/fail history is available.

---

### User Story 3 - Fast Lane Spec Kit Minimum Chain (Priority: P2)

Fast lane skips business/design phases but must still define a coherent Spec Kit
minimum so agents do not claim a full clarify→plan chain while skipping those phases.

**Independent Test**: Fast-lane checklist lists only the minimum Spec Kit commands.

**Acceptance Scenarios**:

1. **Given** fast lane, **When** Spec Kit steps are listed, **Then** they match the
   agreed minimum (light specify + tasks + implement + analyze/converge as needed).
2. **Given** full lane, **When** Spec Kit steps are listed, **Then** clarify and plan
   are included.

### Edge Cases

- Spike produces no delivery code/PR.
- Short lane still requires TL review + human review; tester optional per docs.
- Briefing paths MUST prefer session artifacts before Phase 9 publish paths.
- Checkpoints are not legacy-discovery and not Spec Kit feature directories.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST define five lanes: spike, micro, short, fast, full with
  explicit phase sets.
- **FR-002**: Coordinator MUST default to cheapest safe lane and warn on heavier
  overrides.
- **FR-003**: Session root MUST be `_code_agent/` (manifest `checkpoints.dir`).
- **FR-004**: Checkpoint CLI MUST support start/done/log/input/output/save/read/ls/
  link/gate/resume/view/metrics as implemented.
- **FR-005**: Working SDLC supplements MUST be session-first; publish to `docs/sdlc/`
  at review/closeout.
- **FR-006**: Each lane MUST document its Spec Kit command minimum without
  contradicting skipped phases.
- **FR-007**: DoR lane-tag acceptance MUST include all five lanes.

### Key Entities

- **Lane**: Named process intensity with phase trim rules.
- **Checkpoint Session**: Folder under `_code_agent/{session}/`.
- **Step Record**: Per-phase/step markdown lifecycle files.
- **Gate Event**: Pass/fail recorded for metrics/resume.
- **TOON Resume**: Compact projection for new chat context.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Lane decision table covers five lanes with phase lists and Spec Kit
  minima in one place linked from agents/docs.
- **SC-002**: Checkpoint round-trip (start → log → save → resume) succeeds on a sample
  session.
- **SC-003**: Primary docs no longer brief developers exclusively via pre-publish
  `docs/sdlc/requirements/…` paths for in-progress work.
- **SC-004**: DoR accepts `micro` and `spike` tags.

## Assumptions

- Default Fast Spec Kit minimum matches migration feature `001` assumptions.
- Checkpoint storage format details live in `docs/reference/agent-checkpoints.md`;
  this spec binds behavior, not byte layout.
