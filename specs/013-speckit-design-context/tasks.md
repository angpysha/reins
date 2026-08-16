# Tasks: Spec Kit Design-Context Extension

**Input**: Design documents from `/specs/013-speckit-design-context/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: Not requested in the feature spec — validation is via quickstart.md scenarios.

**Gates**: Keep slices reviewable; present for human review before closeout.

**Organization**: Tasks grouped by user story (US1–US5).

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Parallelizable (different files, no incomplete prerequisites)
- **[Story]**: `[US1]`…`[US5]` on user-story phase tasks only
- Exact file paths included in each description

## Path Conventions

- Extension: `speckit-tools/extensions/design-context/`
- Skill/scripts: `core/skills/design-context/`
- Catalog: `speckit-tools/packages.yml`

---

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Scaffold extension and skill directories without behavior yet

- [x] T001 Create skill directory tree `core/skills/design-context/scripts/` and `core/skills/design-context/templates/`
- [x] T002 [P] Create extension scaffold `speckit-tools/extensions/design-context/` with `extension.yml`, `README.md`, `LICENSE`, `commands/`

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Sufficiency helper used by critique; pack/RFC templates used by scan

**⚠️ CRITICAL**: Critique cannot run until the helper exists; scan cannot write a pack until templates exist

- [x] T003 Implement `Test-PlanSufficiency.ps1` in `core/skills/design-context/scripts/Test-PlanSufficiency.ps1` per `specs/013-speckit-design-context/contracts/sufficiency-cli.md` (always exit 0; STATUS/REASONS/RECOMMEND)
- [x] T004 [P] Write pack template `core/skills/design-context/templates/design-context.md` per `contracts/design-context-pack.md`
- [x] T005 [P] Write RFC template `core/skills/design-context/templates/rfc.md` per `contracts/design-context-pack.md`
- [x] T006 Write `core/skills/design-context/SKILL.md` documenting scan vs critique, hooks, subagents, grill, forbidden writes, helper CLI

**Checkpoint**: Foundation ready — commands can reference skill + helper

---

## Phase 3: User Story 1 - Manual Scan (Priority: P1) 🎯 MVP

**Goal**: `/speckit.design-context.scan` produces the design-context pack, ADRs/RFCs, and task-split hints without touching application source

**Independent Test**: Quickstart D on a feature with `plan.md`

### Implementation for User Story 1

- [x] T007 [US1] Fill `speckit-tools/extensions/design-context/commands/scan.md` per `contracts/scan-command.md` (FEATURE_DIR, code-search, optional readonly subagents, grill rules, allowed/forbidden writes, pack completion)
- [x] T008 [US1] Document scan I/O and forbidden writes in `speckit-tools/extensions/design-context/README.md`

**Checkpoint**: US1 MVP — scan command guidance exists

---

## Phase 4: User Story 2 - Readonly Critique + Hooks (Priority: P1) 🎯 MVP

**Goal**: Optional after_plan / before_tasks hooks run critique; no file writes; recommend scan when insufficient

**Independent Test**: Quickstart B + C; inspect `extension.yml` hooks `optional: true`

### Implementation for User Story 2

- [x] T009 [US2] Fill `speckit-tools/extensions/design-context/extension.yml` per `contracts/extension-manifest.md` (both commands + optional after_plan/before_tasks → critique)
- [x] T010 [US2] Fill `speckit-tools/extensions/design-context/commands/critique.md` per `contracts/critique-command.md` (helper, STATUS block, no writes, do not start other agents)
- [x] T011 [US2] Cross-link critique → scan recommendation in `speckit-tools/extensions/design-context/README.md`

**Checkpoint**: MVP complete when US1+US2 work (manual scan + optional readonly hooks)

---

## Phase 5: User Story 3 - Close Questions via ADR/RFC; Grill If Required (Priority: P1)

**Goal**: Scan protocol records decisions in docs; grills when code cannot answer; deferred items stay blockers

**Independent Test**: Spec US3 scenarios against scan.md + SKILL.md wording

### Implementation for User Story 3

- [x] T012 [US3] Ensure `commands/scan.md` and `SKILL.md` mandate code-search-first, grill-with-docs when needed, ADR three-criteria, RFC fallback, deferred-by-operator blockers, no silent defer into tasks
- [x] T013 [P] [US3] Point ADR writes at `core/skills/domain-modeling/ADR-FORMAT.md` from the skill (do not fork a second ADR format)

---

## Phase 6: User Story 4 - Readonly Subagents (Priority: P2)

**Goal**: Optional architect + team-lead reviews; hub-and-spoke; degraded solo path

### Implementation for User Story 4

- [x] T014 [US4] Document subagent spawn limits, readonly briefs, and degraded note in `core/skills/design-context/SKILL.md` and `commands/scan.md`

---

## Phase 7: User Story 5 - Installable Package + Always-On Skill (Priority: P2)

**Goal**: packages.yml + alwaysSkills + docs; install via existing runner

**Independent Test**: Quickstart A + F

### Implementation for User Story 5

- [x] T015 [US5] Add `design-context` local extension entry to `speckit-tools/packages.yml`
- [x] T016 [US5] Add `"design-context"` to `alwaysSkills` in `src/Agentic.Tool/Apply.fs`
- [x] T017 [P] [US5] Align `LICENSE` with `speckit-tools/presets/branch-format/LICENSE`
- [x] T018 [P] [US5] Note extension in `core/skills/spec-kit/SKILL.md` (after plan / before tasks) and `docs/install.md`
- [x] T019 [P] [US5] Add `013-speckit-design-context` row to `specs/README.md`

---

## Phase 8: Polish

- [x] T020 Run helper against current feature dir and confirm exit 0 + parseable STATUS
- [x] T021 [P] Install-check `specify extension add --dev speckit-tools/extensions/design-context` (or speckit-packages) and confirm extension list
- [x] T022 Cross-check scan/critique commands against constitution (canonical plan.md, human review, hub-and-spoke)

---

## Dependencies

- Setup (T001–T002) before foundation
- T003–T006 before US1/US2 command bodies
- US1 scan.md (T007) before US3 wording polish (T012)
- US2 extension.yml (T009) before install (T015/T021)
- US5 docs can parallel skill/extension once IDs are stable

## Parallel opportunities

- T002 with T001
- T004, T005 with T003
- T017, T018, T019 in parallel during US5

## Implementation strategy

1. Scaffold + helper + templates + skill
2. Scan command (US1)
3. Critique + hooks (US2)
4. Grill/ADR wording (US3) + subagents (US4)
5. packages.yml, alwaysSkills, docs
6. Quickstart A/B helper + extension add
