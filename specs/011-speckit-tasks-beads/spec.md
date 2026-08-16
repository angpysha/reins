# Feature Specification: Spec Kit Tasks Presets & Beads Tracker

**Feature Branch**: `feature/33-speckit-tasks-beads` (Spec Kit dir: `011-speckit-tasks-beads`)

**Created**: 2026-08-16

**Status**: Draft

**Input**: User description: "Let's add new functionality. About tasks. Create extensions and presets for speckit tasks. Use grilling as well. First source will be beads rust (br), Analyze detailed how to use it. As I know we need few presets (to create tasks, finish, etc). Also when planning tasks make possible to parallelise where you could"

## Git branch (branch-format preset)

When this project has the **branch-format** preset installed, the feature **git branch**
MUST be created via the always-on **branch-format** skill as `{type}/{ISO-week}-{slug}`
(e.g. `feature/33-speckit-branch-format`). Parameters come from context or the user.

This Spec Kit **feature directory** (`specs/NNN-slug`) remains independent of the git
branch name. Record the git branch in the Feature Branch field if useful; do not rename
the feature directory to match.

## Clarifications

### Session 2026-08-16

- Q: Packaging shape — one extension with several commands vs several small presets only? → A: Several presets only (e.g. create, finish, parallel-tasks, grill-tasks); no Spec Kit extension in v1.
- Q: When is grilling mandatory vs optional in the tasks pipeline? → A: Optional after tasks (prompt to grill). When the task list uses parallel marks (`[P]`) or has cross-story dependencies, the agent MUST warn that there is parallelism/dependency risk and **recommend** grilling (still skippable).
- Q: Which representation is authoritative, and in what order are tasks created? → A: Create the task and dependency graph in `br` first. `tasks.md` is then generated as a human-readable projection of `br`, including task descriptions, status, and a Mermaid dependency graph. During implementation, presets update `br` and refresh `tasks.md`; agents must not maintain two independent sources of truth.
- Q: What happens if beads/`br` is not initialized when entering tasks or implement? → A: Hard-gate and **fail the phase** with a high-visibility **CRITICAL** message (cross emojis + scannable block format) stating beads must be initialized via `br`; do not continue with markdown-first or silent skip.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Build the Canonical Task Graph in Beads First (Priority: P1)

A team lead runs Spec Kit task generation for the active feature. The composed guidance derives proposed tasks from the feature artifacts, creates the tasks and their dependency graph in **beads rust (`br`) first**, and only then renders `tasks.md` from that canonical graph. The rendered document includes task descriptions, status, parallel-safe groups, and a Mermaid dependency graph.

**Why this priority**: A single canonical graph avoids conflicting double writes while making safe parallelism visible to humans and agents.

**Independent Test**: Generate tasks for a feature with at least two independent tasks and one dependency. Confirm the issues and dependencies exist in `br` before `tasks.md` is rendered, then confirm `tasks.md` mirrors those issues and includes a matching Mermaid graph.

**Acceptance Scenarios**:

1. **Given** a valid feature spec and plan, **When** tasks are generated, **Then** task issues and dependency relationships are created or reconciled in `br` before `tasks.md` is written.
2. **Given** two `br` tasks that share no unfinished prerequisite or contended scope, **When** `tasks.md` is rendered, **Then** both appear as parallel-capable and in the Mermaid graph without an edge between them.
3. **Given** `br` task B depends on task A, **When** `tasks.md` is rendered, **Then** its list and Mermaid graph show the dependency and do not present B as ready alongside A.
4. **Given** multiple tasks are reported ready by `br`, **When** implementation begins, **Then** guidance permits concurrent work on that ready batch.

---

### User Story 2 - Optional Grilling With Risk-Based Recommendation (Priority: P1)

After the initial `br` graph and its `tasks.md` projection are generated, grilling is **optional** (prompt: grill the task plan?). When the graph includes parallel work or cross-story dependencies, the agent must surface the risk of false parallelism or missed blockers and **recommend** grilling—without blocking if the user declines. Accepted changes update the canonical `br` graph first and then regenerate `tasks.md`.

**Why this priority**: User wants grilling available without forcing it every time, while still escalating when parallelism/cross-story risk is present.

**Independent Test**: (1) Generate a graph with no parallel group and no cross-story deps → optional grill prompt only. (2) Generate one with either condition → risk warning + recommendation. (3) Accept a dependency change → `br` changes first and regenerated `tasks.md` matches it.

**Acceptance Scenarios**:

1. **Given** tasks generation has finished, **When** post-tasks guidance runs, **Then** the operator is offered an optional grilling step (not a hard gate).
2. **Given** the task graph contains parallel-ready work or cross-story dependencies, **When** post-tasks guidance runs, **Then** the agent warns about parallelism/dependency risk and recommends grilling.
3. **Given** the user declines grilling after a risk recommendation, **When** the workflow continues, **Then** implementation may proceed and the declined recommendation is noted (not treated as failure).
4. **Given** grilling is accepted, **When** an answer changes a task or dependency, **Then** `br` is updated first and `tasks.md` is regenerated before planning is considered complete.

---

### User Story 3 - Render tasks.md From Beads (Priority: P1)

After the canonical task graph exists in `br`, an operator or preset renders `tasks.md` from it. The document is a deterministic, human-readable projection—not an independent task database—and contains descriptions, current state, relationships, parallel markers, and a Mermaid dependency graph.

**Why this priority**: This prevents the double-write problem while retaining the Spec Kit artifact expected by planning and implementation workflows.

**Independent Test**: Render `tasks.md` twice from an unchanged `br` graph and confirm byte-equivalent task content; then change one task status/dependency in `br`, render again, and confirm only the corresponding projection changes.

**Acceptance Scenarios**:

1. **Given** a `br` graph, **When** rendering runs, **Then** every in-scope beads issue appears once in `tasks.md` with a stable cross-reference to its `br` id.
2. **Given** dependencies in `br`, **When** rendering runs, **Then** `tasks.md` contains a valid Mermaid graph whose nodes and edges match the canonical graph.
3. **Given** task status changes in `br`, **When** rendering runs, **Then** checkbox/status representation in `tasks.md` reflects that state.
4. **Given** manual edits make `tasks.md` conflict with `br`, **When** validation or refresh runs, **Then** the conflict is reported and `br` remains authoritative; the workflow does not import the conflicting markdown silently.
5. **Given** `br` is missing or beads is uninitialized, **When** task generation or implement lifecycle runs, **Then** the phase **fails immediately** with a high-visibility CRITICAL gate message (see FR-009)—no fallback to markdown-first, `bd`, or GitHub.

---

### User Story 4 - Finish / Close Task Lifecycle Presets (Priority: P2)

Operators and agents use dedicated Spec Kit **implementation presets** for day-to-day lifecycle: claim/start work in `br`, refresh `tasks.md`, finish/close in `br` with a concrete reason, and refresh `tasks.md` again before handoff. The preset makes synchronization part of implementation rather than relying on agent memory.

**Why this priority**: Create alone leaves implement/closeout inconsistent; user asked for multiple presets including finish.

**Independent Test**: For one open beads issue, run start then finish guidance; verify `br` moves through in-progress to closed with a reason and each transition is reflected in regenerated `tasks.md`.

**Acceptance Scenarios**:

1. **Given** an open ready issue, **When** the implementation preset starts it, **Then** the issue is claimed/in progress in `br` and `tasks.md` is refreshed to show that state.
2. **Given** work is done with verifiable proof, **When** finish guidance runs, **Then** the issue is closed in `br` with an explicit reason, `tasks.md` is refreshed to show completion, and beads export is flushed when required.
3. **Given** finish is requested while blockers remain, **When** close is attempted without force, **Then** the failure is surfaced clearly (no silent ignore).
4. **Given** either the `br` update or `tasks.md` refresh fails, **When** the preset reports completion, **Then** it reports partial synchronization and does not claim both representations are current.

---

### User Story 5 - Package as Several Spec Kit Presets Under speckit-tools (Priority: P2)

Maintainers ship this capability as **several small Spec Kit presets** under `speckit-tools/` (for example: br-task-graph, grill-tasks, render-tasks, implement-br-task)—**no Spec Kit extension in v1**—listable in the workspace package catalog. Presets that customize core `tasks` / `implement` commands use **append** so core Spec Kit behavior remains intact when packages are absent.

**Why this priority**: Matches the chosen packaging shape and how branch-format already ships; keeps client repos consistent without an extension lifecycle.

**Independent Test**: Install presets from `speckit-tools`; Spec Kit lists each preset id; composed guidance creates the `br` graph first, renders `tasks.md`, optionally grills it, and keeps implementation status synchronized; uninstall/absence restores stock behavior.

**Acceptance Scenarios**:

1. **Given** presets are installed from `speckit-tools`, **When** an operator inspects Spec Kit presets, **Then** the tasks/beads-related presets appear as separate documented ids (not one extension).
2. **Given** presets customize `speckit.tasks` or `speckit.implement`, **When** composition is inspected, **Then** customization is **append**, not a destructive replace of core templates.
3. **Given** presets are not installed, **When** Spec Kit tasks commands run, **Then** default Spec Kit behavior still works.

---

### Edge Cases

- `tasks.md` missing → regenerate it from the active `br` graph; do not recreate `br` from markdown.
- `br` graph empty → task planning creates the graph before rendering; rendering alone fails clearly.
- Task identity uses stable `br` ids; any friendly `T###` labels in `tasks.md` are projection metadata and cannot override identity.
- Beads not initialized / `br` missing / no usable `.beads` workspace → **hard-fail the phase** with CRITICAL banner (FR-009); do not generate `tasks.md`, do not invent tasks, do not fall back to `bd`.
- Beads DB stale or locked (initialized but unhealthy) → fail with actionable `br`/`doctor` remediation; same no-fallback rule.
- Parallel mark incorrectly applied → correct the `br` dependency graph first, then regenerate `tasks.md`.
- Manual markdown edits conflict with `br` → report drift and refresh from `br`; never silently reverse-sync.
- User cancels grilling mid-way → proceed with partial resolutions recorded; list deferred risks.
- Concurrent agents claiming the same issue → follow `br` claim semantics; second claim failure is reported, not overwritten silently.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST provide several Spec Kit presets (no extension in v1) implementing a `br`-first lifecycle: create/reconcile the canonical task graph in `br`, optionally grill it, render `tasks.md`, and maintain status during implementation.
- **FR-002**: Task planning MUST create tasks and dependencies in `br` before writing `tasks.md`; `tasks.md` MUST be generated from the resulting `br` graph.
- **FR-003**: Tasks that share unfinished prerequisites or the same contended files MUST NOT be marked parallel-capable relative to each other.
- **FR-004**: After initial graph/render generation, grilling MUST be offered as an **optional** step. When parallel work or cross-story dependencies exist, guidance MUST warn about risk and recommend grilling; accepted changes MUST update `br` first and then refresh `tasks.md`.
- **FR-005**: The first tracker source MUST be **beads rust (`br`)**. Agents and docs MUST NOT instruct use of legacy `bd`. GitHub-issue conversion remains out of scope for this feature’s primary path.
- **FR-006**: Graph creation/reconciliation MUST be idempotent and MUST preserve stable `br` issue identity, dependencies, and parent/epic relationships.
- **FR-007**: `tasks.md` MUST contain task descriptions, stable `br` references, current task states, parallel indicators, and a valid Mermaid dependency graph derived from `br`.
- **FR-008**: Implementation presets MUST update `br` for start/claim and finish/close, then refresh `tasks.md` so both representations reflect the transition; they MUST report partial synchronization on failure.
- **FR-009**: Before tasks graph creation, `tasks.md` render, or implement start/finish sync, the workflow MUST verify that **beads is initialized and `br` is usable**. On failure it MUST **gate and fail the phase** (no partial continue) and print a **CRITICAL** operator-facing message that is hard to miss, including:
  - Leading/trailing lines of cross emojis (e.g. ❌) so the block stands out in chat/logs
  - The literal severity word **`CRITICAL`** in the title line
  - A short plain-language cause: beads (`br`) is not initialized / not available
  - An explicit **required action**: initialize beads with `br` (and only resume after that succeeds)
  - A clear **stop** statement: this phase will not continue until beads is ready
  - Format MUST be a compact scannable block (banner + bullets or numbered fix steps), not a buried one-liner in a long log
- **FR-010**: Preset set MUST include distinct presets for `br` graph planning, optional/risk-recommended grilling, rendering `tasks.md`, and implementation lifecycle synchronization.
- **FR-011**: Risk-recommendation copy MUST explicitly state that parallel marks and/or cross-story dependencies introduce false-parallelism / missed-blocker risk and that grilling is recommended.
- **FR-012**: Ready/next work discovery MUST be expressible via beads ready/unblocked semantics so parallel batches align with what is actually unblocked.
- **FR-013**: `br` MUST be the sole authoritative task state. Conflicting manual edits in `tasks.md` MUST be reported or overwritten by an explicit refresh and MUST NOT be silently imported into `br`.
- **FR-014**: Packaging MUST live under `speckit-tools/` as multiple preset packages, installable via the project’s package list; customizations to core commands MUST use append, not replace.

### Key Entities

- **Canonical task**: Beads issue created and updated through `br`, with stable identity, description, status, labels, parent/epic, and dependencies.
- **Task projection**: Generated checkbox/list entry in `tasks.md` referencing its canonical `br` id and reflecting its current description and state.
- **Parallel batch**: Set of canonical task ids that `br` reports as mutually ready and whose declared scopes do not contend.
- **Mermaid task graph**: Generated visualization in `tasks.md` whose nodes and edges mirror the canonical `br` graph.
- **Lifecycle preset**: Installable Spec Kit preset for create, start, finish (and related) operations.
- **Grilling session**: Sequential Q&A that stress-tests the task plan and writes resolutions into Spec Kit artifacts.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: For a sample feature with ≥4 tasks and ≥1 dependency, all canonical tasks and edges exist in `br` before `tasks.md` is rendered, and the rendered Mermaid graph matches 100% of those nodes and edges.
- **SC-002**: Re-running graph planning and rendering without changed inputs produces zero duplicate `br` issues and no semantic change to `tasks.md`.
- **SC-003**: `br ready` shows only issues whose prerequisites are satisfied, and `tasks.md` displays the same ready/blocked relationships.
- **SC-004**: A single-task start→finish cycle updates `br` and the corresponding `tasks.md` projection, including an explicit close reason in `br`, in under 5 minutes excluding coding.
- **SC-005**: When grilling is accepted, 100% of accepted task/dependency changes are applied to `br` and then reflected in regenerated `tasks.md`.
- **SC-006**: With presets uninstalled, stock Spec Kit tasks commands still run (no broken replace); with presets installed, each distinct preset id is discoverable in Spec Kit package/preset listing.
- **SC-007**: For a graph that includes parallel-ready work or cross-story dependencies, post-tasks guidance shows a risk warning and grilling recommendation in 100% of dry-run reviews; declining still allows proceed.
- **SC-008**: Validation detects 100% of seeded description, status, and dependency conflicts between `br` and `tasks.md` and identifies `br` as authoritative.
- **SC-009**: In a workspace without initialized beads (or without usable `br`), tasks and implement lifecycle entry fail 100% of the time before mutating task state, and the emitted message includes CRITICAL severity, cross emojis, and an explicit initialize-`br` action in a single scannable block.

## Assumptions

- Workspace already follows pipeline constitution: **`br` only**, never `bd`; triage may use `bv --robot-*`.
- `spec.md` and `plan.md` provide task-planning inputs; `br` is the authoritative task graph and lifecycle state; `tasks.md` is a generated human-readable projection.
- Task graph generation may use any supported `br` machine-readable commands, provided `br` identity and dependencies are established before markdown rendering.
- Azure DevOps / GitHub Issues sync is **out of scope** for v1 of this feature (beads-first only).
- `br` dependencies and ready state are the enforceable blocker model; Mermaid and `[P]` indicators are projections.
- Existing always-on skills (grilling, grill-with-docs, branch-format, spec-kit-packages) may be referenced by presets rather than duplicated.

## Out of Scope

- Replacing Spec Kit’s core tasks generator engine.
- Migrating historical GitHub issues into beads.
- Auto-deleting orphaned beads issues when `tasks.md` renumbers.
- Multi-tracker fan-out (ADO + beads + GitHub) in one command.
- Changing lane workflow YAML beyond documenting hooks into tasks/taskstoissues.
- Shipping a Spec Kit **extension** (v1 is presets-only; an extension may be a later feature).
