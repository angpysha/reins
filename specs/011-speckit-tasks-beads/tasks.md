# Tasks: Spec Kit Tasks Presets & Beads Tracker

**Input**: Design documents from `/specs/011-speckit-tasks-beads/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: Not requested in the feature spec — no TDD/contract-test tasks. Validation is via quickstart.md scenarios and manual gate/render checks.

**Gates**: Keep slices reviewable; run `/speckit.analyze` before the matching gate when Spec Kit is enabled; present for human review before closeout.

**Organization**: Tasks grouped by user story (US1–US5) for independent delivery.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Parallelizable (different files, no incomplete prerequisites)
- **[Story]**: `[US1]`…`[US5]` on user-story phase tasks only
- Exact file paths included in each description

## Path Conventions

- Presets: `speckit-tools/presets/<id>/`
- Shared skill/scripts: `core/skills/tasks-beads/`
- Catalog: `speckit-tools/packages.yml`

---

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Scaffold preset and skill directories without behavior yet

- [x] T001 Create skill directory tree `core/skills/tasks-beads/scripts/` for shared helpers
- [x] T002 [P] Create preset scaffold `speckit-tools/presets/br-task-graph/` with `preset.yml`, `README.md`, `LICENSE`, `commands/`
- [x] T003 [P] Create preset scaffold `speckit-tools/presets/grill-tasks/` with `preset.yml`, `README.md`, `LICENSE`, `commands/`
- [x] T004 [P] Create preset scaffold `speckit-tools/presets/render-tasks/` with `preset.yml`, `README.md`, `LICENSE`, `commands/`
- [x] T005 [P] Create preset scaffold `speckit-tools/presets/implement-br-task/` with `preset.yml`, `README.md`, `LICENSE`, `commands/`

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Shared CRITICAL beads gate used by all task/implement presets

**⚠️ CRITICAL**: No user story preset content is complete until the gate helper exists and matches the contract

- [x] T006 Implement `Assert-BeadsReady.ps1` in `core/skills/tasks-beads/scripts/Assert-BeadsReady.ps1` per `specs/011-speckit-tasks-beads/contracts/beads-ready-gate.md` (exit non-zero + CRITICAL ❌ banner when `br` missing or beads uninitialized)
- [x] T007 Write `core/skills/tasks-beads/SKILL.md` documenting gate usage, `br`-first order, never-`bd`, and pointers to render/implement helpers
- [x] T008 Add dry-run/self-check notes in `core/skills/tasks-beads/SKILL.md` for verifying the banner text against `contracts/beads-ready-gate.md`

**Checkpoint**: Foundation ready — preset append files can reference the shared assert script

---

## Phase 3: User Story 1 - Canonical Task Graph in `br` First (Priority: P1) 🎯 MVP

**Goal**: Append guidance on `speckit.tasks` so agents create/reconcile the feature task+dependency graph in `br` before writing `tasks.md`

**Independent Test**: With beads initialized, run composed tasks guidance for a sample feature; confirm `br` issues+deps exist before `tasks.md` is written; missing beads prints CRITICAL banner and stops

### Implementation for User Story 1

- [x] T009 [US1] Fill `speckit-tools/presets/br-task-graph/preset.yml` (id `br-task-graph`, append on `speckit.tasks`, tags for tasks/beads) per `contracts/preset-set.md`
- [x] T010 [US1] Write `speckit-tools/presets/br-task-graph/commands/speckit.tasks.append.md` mandating: assert beads ready via `Assert-BeadsReady.ps1`; derive tasks from spec/plan; idempotent `br create`/`br dep add` with feature label; parallel only via deps/ready; never `bd`; call render next
- [x] T011 [US1] Document agent `br` command patterns in `speckit-tools/presets/br-task-graph/README.md` aligning with `contracts/br-task-graph-cli.md`
- [x] T012 [US1] Install-check `br-task-graph` with `specify preset add --dev speckit-tools/presets/br-task-graph` and confirm append appears in composed tasks guidance

**Checkpoint**: US1 MVP slice — `br` graph creation guidance + gate wired

---

## Phase 4: User Story 3 - Render `tasks.md` From Beads (Priority: P1) 🎯 MVP

**Goal**: Deterministic `tasks.md` projection (checklist + `[P]` + Mermaid) from canonical `br` graph

**Independent Test**: Render twice unchanged → stable content; change a `br` status/dep → re-render reflects only that; drift in markdown alone does not mutate `br`

### Implementation for User Story 3

- [x] T013 [P] [US3] Fill `speckit-tools/presets/render-tasks/preset.yml` (id `render-tasks`, append on `speckit.tasks`) per `contracts/preset-set.md`
- [x] T014 [US3] Implement `core/skills/tasks-beads/scripts/Render-TasksFromBr.ps1` to emit projection sections per `contracts/tasks-md-projection.md` (authority notice, checklist with `br` ids, `[P]` batches from ready/deps, Mermaid edges)
- [x] T015 [US3] Write `speckit-tools/presets/render-tasks/commands/speckit.tasks.append.md` mandating assert-ready → render from `br` → overwrite projection; report drift; never silent markdown→`br` import
- [x] T016 [US3] Document render I/O and feature-label scoping in `speckit-tools/presets/render-tasks/README.md`
- [x] T017 [US3] Cross-link render step from `speckit-tools/presets/br-task-graph/commands/speckit.tasks.append.md` so graph creation always finishes with render
- [x] T018 [US3] Install-check `render-tasks` via `specify preset add --dev speckit-tools/presets/render-tasks` and spot-check Mermaid/checklist on a small `br` sample

**Checkpoint**: MVP complete when US1+US3 work end-to-end (`br` graph → `tasks.md`)

---

## Phase 5: User Story 2 - Optional Grilling With Risk Recommendation (Priority: P1)

**Goal**: After graph+render, offer optional grill; recommend when parallel-ready or cross-story deps; apply accepts to `br` then re-render

**Independent Test**: No parallel/cross-story → optional prompt only; with risk → warning + recommend; accept updates `br` then `tasks.md`; decline continues without failure

### Implementation for User Story 2

- [x] T019 [P] [US2] Fill `speckit-tools/presets/grill-tasks/preset.yml` (id `grill-tasks`, append on `speckit.tasks`) per `contracts/preset-set.md`
- [x] T020 [US2] Write `speckit-tools/presets/grill-tasks/commands/speckit.tasks.append.md` for optional grill prompt, risk detection copy (FR-011), grill-with-docs/grilling skill invocation, `br`-first accept path + re-render, decline notes deferred risks
- [x] T021 [US2] Document grill timing and risk examples in `speckit-tools/presets/grill-tasks/README.md`
- [x] T022 [US2] Install-check `grill-tasks` with `specify preset add --dev speckit-tools/presets/grill-tasks`

**Checkpoint**: Post-tasks grill path available without blocking MVP graph/render

---

## Phase 6: User Story 4 - Implement Lifecycle Sync (Priority: P2)

**Goal**: Append on `speckit.implement` so start/claim and finish/close update `br` then refresh `tasks.md`

**Independent Test**: Start → `br` in progress + refreshed markdown; finish → closed with reason + refreshed markdown; partial failure reports which side is stale

### Implementation for User Story 4

- [x] T023 [P] [US4] Fill `speckit-tools/presets/implement-br-task/preset.yml` (id `implement-br-task`, append on `speckit.implement`) per `contracts/preset-set.md`
- [x] T024 [US4] Write `speckit-tools/presets/implement-br-task/commands/speckit.implement.append.md` per `contracts/implement-lifecycle.md` (assert-ready, claim/start, refresh, close+reason, refresh, `br sync --flush-only` reminder, PARTIAL SYNC reporting)
- [x] T025 [US4] Document start/finish operator steps in `speckit-tools/presets/implement-br-task/README.md`
- [x] T026 [US4] Install-check `implement-br-task` with `specify preset add --dev speckit-tools/presets/implement-br-task`

**Checkpoint**: Implement agents cannot “forget” `br` when preset is installed

---

## Phase 7: User Story 5 - Package Catalog & Discoverability (Priority: P2)

**Goal**: List all four presets in `packages.yml` and keep stock Spec Kit intact when absent

**Independent Test**: `agentic-tool speckit-packages list/install` shows four ids; uninstall/absence leaves core tasks/implement usable

### Implementation for User Story 5

- [x] T027 [US5] Add local preset entries for `br-task-graph`, `grill-tasks`, `render-tasks`, `implement-br-task` in `speckit-tools/packages.yml`
- [x] T028 [US5] Verify batch install via `agentic-tool speckit-packages install` (or per-id) against `speckit-tools/packages.yml` and record expected list output in `specs/011-speckit-tasks-beads/quickstart.md` if steps drift
- [x] T029 [P] [US5] Update `core/skills/spec-kit/SKILL.md` with a short `br`-first tasks note when these presets are installed
- [x] T030 [P] [US5] Add a brief install pointer in `docs/install.md` for the tasks-beads presets / packages.yml entries

**Checkpoint**: Presets are catalog-installable like `branch-format`

---

## Phase 8: Polish & Cross-Cutting Concerns

**Purpose**: Validation, consistency, human review

- [x] T031 [P] Grep presets/skills for forbidden `bd` usage and fix any hits under `speckit-tools/presets/` and `core/skills/tasks-beads/`
- [x] T032 [P] Align all four `LICENSE` files with `speckit-tools/presets/branch-format/LICENSE` style under each new preset dir
- [x] T033 Run CRITICAL-gate scenario from `specs/011-speckit-tasks-beads/quickstart.md` §2 (no beads / no `br`) and confirm banner + no `tasks.md` write
- [x] T034 Run happy-path + implement sync scenarios from `specs/011-speckit-tasks-beads/quickstart.md` §§3–5 on a sample feature label
- [x] T035 Run `/speckit.analyze` for `011-speckit-tasks-beads` (or state SPEC-KIT DEGRADED) before gate pass
- [x] T036 Present diff + summary for **human review** before closeout/PR

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup (Phase 1)**: Start immediately
- **Foundational (Phase 2)**: After Setup — **blocks** all story presets that invoke the gate
- **US1 (Phase 3)**: After Foundational
- **US3 (Phase 4)**: After Foundational; should follow US1 for MVP (render completes graph→markdown path); T017 depends on T010
- **US2 (Phase 5)**: After US3 (grill assumes graph+render exist)
- **US4 (Phase 6)**: After Foundational + US3 (needs refresh helper/path)
- **US5 (Phase 7)**: After presets T009–T026 exist (catalog lists real packages)
- **Polish (Phase 8)**: After desired stories complete

### User Story Dependencies

- **US1**: Independent after foundation (graph create guidance)
- **US3**: Completes MVP with US1; render script reusable by US2/US4
- **US2**: Depends on US1+US3 artifacts for meaningful risk recommend
- **US4**: Depends on foundation + render refresh path
- **US5**: Depends on all four preset packages existing

### Parallel Opportunities

- T002–T005 scaffold four presets in parallel
- T013 preset.yml can parallel early US3 metadata while US1 append is written (after T006)
- T019 grill preset.yml parallel with other post-MVP metadata
- T023 implement preset.yml parallel similarly
- T029–T030 docs parallel in US5
- T031–T032 polish greps/licenses in parallel

### Parallel Example: Setup

```bash
# After T001:
Task: "Create preset scaffold speckit-tools/presets/br-task-graph/…"
Task: "Create preset scaffold speckit-tools/presets/grill-tasks/…"
Task: "Create preset scaffold speckit-tools/presets/render-tasks/…"
Task: "Create preset scaffold speckit-tools/presets/implement-br-task/…"
```

### Parallel Example: After Foundation

```bash
# Different files:
Task: "Fill br-task-graph/preset.yml"
# Then sequential append content that references Assert-BeadsReady.ps1
```

---

## Implementation Strategy

### MVP First (US1 + US3)

1. Phase 1 Setup
2. Phase 2 Foundational (`Assert-BeadsReady.ps1`)
3. Phase 3 US1 (`br-task-graph`)
4. Phase 4 US3 (`render-tasks` + render script)
5. **STOP and VALIDATE** quickstart §§2–3 (gate + graph→`tasks.md`)

### Incremental Delivery

1. MVP (US1+US3) → demo `br`-first planning
2. US2 grill-tasks → safer parallelism reviews
3. US4 implement-br-task → lifecycle sync
4. US5 packages.yml + docs → installable everywhere
5. Polish → analyze + human review

### Parallel Team Strategy

1. Together: Setup + Foundational
2. Then: Dev A US1, Dev B start US3 script skeleton (after T006)
3. Then: US2 / US4 in parallel once render path lands
4. One owner: US5 catalog + docs

---

## Phase: the link does not work in practice (found and repaired 2026-12-23; T047 open)

Seen in a real install: the four presets are under `.specify/presets/`, but the installed `speckit-tasks` and `speckit-implement` commands do not hold their text, so the stock Spec Kit instructions apply. `br` had 11 issues of the feature, all still open while steps were done; the run's cards used `T001`-style ids, so all 23 `tracker_mirror` checks failed, and nothing said so. Cause (2026-12-23, reproduced with specify 0.16.4 on Claude and Copilot hosts): the presets declare their commands under `provides.commands`, and Spec Kit reads only `provides.templates`; it ignores the other key without a word. All five presets are affected, the extensions are not. Behind it: `reins update` counts "already installed" as done, so an install stays broken; `preset add` has no `--force`; Spec Kit's scripts need PyYAML as soon as a preset is installed; a second host gets the stock text; the preset text names a path that exists only in this repository; `verify` checks none of this.

- [x] T037 Reproduce in a scratch install (Claude and Copilot hosts) and find why the preset text is not in the installed commands
- [x] T038 Install, update and apply leave the commands with the preset text; `verify` reports it when tracker is `beads` and the text is missing
- [x] T039 The `task_id` of an implement card is an id `br show` finds, so `tracker_mirror` works; a failed mirror is visible to the human
- [x] T040 Decide who claims and closes an issue: the tool, in `step next` and `step done` (owner, 2026-12-23; contracts/implement-lifecycle.md)
- [x] T046 `step next` claims, holds a card whose issue is blocked, and `step done` closes after acceptance and renders `tasks.md`; the agent texts say so
- [x] T041 `core/agents/team-lead.md` calls `tasks.md` canonical, which contradicts this spec; behaviour with tracker `none` or without `br` is documented
- [x] T043 A Python without PyYAML is reported with the command that fixes it, before a lane needs it
- [x] T044 Every host of the install gets the preset text, not only the active one
- [x] T045 `tasks.md` rendered from `br` has unique, stable ids that the dossier and the review package can read
- [x] T042 Proof end to end with the real `br`: issues with dependencies, rendered `tasks.md`, cards with `br` ids, issues closed, mirror ok. Done on macOS with the real engine, `specify`, `br` and `pwsh`, lane `fast` up to `review-final`; a script stood in for the agents and created the issues with `br create`
- [ ] T047 Not proven yet: a lane driven by a real model, with `/speckit.tasks` creating the issues itself; Windows and Linux

---

## Notes

- [P] = different files, no incomplete deps
- Story labels map to spec.md US1–US5
- Canonical runtime authority remains `br`; this `tasks.md` is the **implementation backlog for building the presets** (stock Spec Kit flow until those presets ship)
- Avoid `bd` in every artifact
- Commit after each logical task group; stop at checkpoints for review
