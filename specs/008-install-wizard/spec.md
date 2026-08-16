# Feature Specification: Install Wizard (Toolchain Bootstrap)

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft — **separate feature** (helps install all pipeline tools)

**Related**: [`../003-agentic-tool/spec.md`](../003-agentic-tool/spec.md) (CLI as-is),
[`../005-stable-flow-observability/spec.md`](../005-stable-flow-observability/spec.md)
(stable apply/verify), [`../007-basic-session-ui/spec.md`](../007-basic-session-ui/spec.md)
(optional post-install UI step)

**Input**: Provide a **wizard** that guides installing and verifying the full toolchain:
Agentic.Tool / `agentic-tool`, Spec Kit (`uv` + `specify`), host projection, optional
code-search/legacy-discovery, adapt/apply readiness — so humans are not left stitching docs alone.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Guided First-Time Install (Priority: P1)

A developer new to the pipeline runs an install wizard, answers a few prompts (target
repo, host, whether to init Spec Kit), and ends with a verified scaffold — or a clear
list of what failed and how to fix it.

**Why this priority**: Installation friction is the #1 adoption blocker; stability starts
at bootstrap.

**Independent Test**: Empty temp repo; complete wizard happy path; `needs_adapt` or
ready state as chosen; verify reports pass or actionable warnings.

**Acceptance Scenarios**:

1. **Given** a target directory, **When** the wizard runs the install step, **Then**
   `agentic-tool install` (or equivalent) scaffolds `.agents/` and stub manifest.
2. **Given** the human opts into Spec Kit, **When** the wizard reaches that step,
   **Then** it checks/installs prerequisites (`uv` / `specify` as needed) and runs or
   clearly instructs `specify init` for the chosen host integration.
3. **Given** all steps succeed, **When** the wizard finishes, **Then** it shows a
   checklist of what was installed and the next action (e.g. “Run .agents adapt”).
4. **Given** a step fails, **When** the wizard stops that step, **Then** it shows the
   error, what was already done, and a safe retry/skip path (no silent half-success).

---

### User Story 2 - Install Stack Packs / Skills via Wizard (Priority: P1)

After or as part of adapt, the wizard helps select or confirm tech-stack packs so the
correct skills are applied — without requiring the human to know every pack name.

**Independent Test**: Choose a known stack path in the wizard; recommendation/apply
results include the expected pack skills.

**Acceptance Scenarios**:

1. **Given** stack signals or human stack answers, **When** the wizard proposes packs,
   **Then** the human can confirm/edit before apply (no silent pack selection without
   confirmation — aligns with human review).
2. **Given** confirmation, **When** apply/sync/verify run from the wizard, **Then**
   stack-specific skills are present and verify is run.
3. **Given** the human declines adapt now, **When** the wizard exits, **Then** install
   scaffold remains and next steps explain how to adapt later.

---

### User Story 3 - Doctor / Re-run Wizard Later (Priority: P2)

On an existing repo, the wizard (or “doctor” mode) re-checks tools: global `agentic-tool`,
Spec Kit, host projection, catalog staleness, optional UI, and reports what’s missing.

**Independent Test**: Break one dependency (e.g. remove `.specify` while enabled); doctor
flags it with fix action.

**Acceptance Scenarios**:

1. **Given** an existing pipeline repo, **When** doctor/wizard re-check runs, **Then**
   each toolchain component is marked ok / missing / stale.
2. **Given** catalog stale, **When** the human accepts repair, **Then** wizard offers
   apply + sync + verify.
3. **Given** basic UI feature is present in catalog later, **When** doctor lists
   optional components, **Then** UI can be offered as an optional install/start step
   without being mandatory.

### Edge Cases

- No network / cannot install `uv` or dotnet tool → wizard fails that step with offline
  instructions; does not claim success.
- Wrong host selected → human can re-run projection step without full reinstall.
- Spec Kit declined → mark SPEC-KIT DEGRADED path and continue other steps.
- Windows vs macOS vs Linux → wizard detects OS and uses matching install commands.
- Partial apply already done → wizard detects `status: ready` vs `needs_adapt` and
  branches correctly.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: A wizard MUST guide install of the core toolchain components needed for
  the pipeline (at minimum: `agentic-tool` install into target, host entry files,
  Spec Kit option, verify).
- **FR-002**: Wizard MUST support explicit human confirmation before applying packs/
  skills (propose, don’t silently lock stack).
- **FR-003**: Wizard MUST run or invoke verify and present pass/warn/fail clearly.
- **FR-004**: Wizard MUST be re-runnable (doctor mode) on existing repos.
- **FR-005**: Wizard MUST NOT store secrets in its logs or summary output.
- **FR-006**: Wizard MUST document or perform OS-appropriate commands for prerequisites
  (dotnet tool, `uv`/`specify`, optional code-search).
- **FR-007**: Wizard MAY offer optional post-steps (start basic session UI, open docs)
  without requiring them for success.
- **FR-008**: Wizard failure MUST leave the repo in a recoverable state with a written
  summary of completed vs pending steps.

### Key Entities

- **WizardStep**: Ordered bootstrap step with status ok/fail/skip
- **ToolchainComponent**: agentic-tool, Spec Kit, host projection, packs, optional UI
- **WizardSummary**: Completed/pending/failed steps + next actions
- **DoctorReport**: Re-check results for an existing repo

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: A new contributor can complete happy-path wizard on an empty repo and
  reach a defined next action (adapt or ready) without reading more than the wizard UI/
  prompts.
- **SC-002**: Failed prerequisite steps produce named remediation (not only a generic
  exit code).
- **SC-003**: Doctor mode detects at least: missing Spec Kit when enabled, stale
  catalog, missing `.agents` scaffold.
- **SC-004**: Pack/skill apply from wizard never completes without human confirmation
  of the proposed pack set.
- **SC-005**: Wizard summary lists every toolchain component touched with outcome.

## Assumptions

- Wizard can wrap existing CLI (`agentic-tool`, `specify`, `pwsh` scripts) rather than
  reimplementing apply logic.
- Exact UX (CLI prompts vs local web wizard vs both) decided at plan/grill when
  prioritized — capability is required either way.
- Does not replace coordinator SDLC; only bootstrap/repair.
- Aligns with constitution: human confirms packs; no secrets in output.

## Open Questions (when prioritized)

1. CLI wizard first vs local web wizard first (or thin CLI that can open web)?
2. Should wizard install global `agentic-tool` from local nupkg automatically or only
   verify it’s already installed?
3. Include legacy-discovery / mcp-codebase-search as optional wizard steps in v1?
