---
description: "Task list for 005 stable flow, sessions & stack skills"
---

# Tasks: Stable Flow, Sessions & Stack Skills

**Input**: Design documents from `/specs/005-stable-flow-observability/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: Not requested as formal TDD in spec — validation via `verify-pipeline.ps1` and
quickstart.md scenarios (included as verify tasks, not unit-test scaffolding).

**Gates**: Run `/speckit.analyze` before treating a slice done; human review before advance.
Use **`br` only** (never `bd`) for tracker work.

**Organization**: By user story; Slice 2 (lockfile + events.jsonl) is a final delivery
phase after P1 stories.

**Slices**: Stories US1–US4 = delivery **slice 1**. Phase “Slice 2” = pack lock + events.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (different files, no incomplete dependencies)
- **[Story]**: [US1]…[US4] for story phases only

## Path Conventions

Repo root: `src/Agentic.Tool/`, `scripts/`, `core/`, `docs/`, `specs/005-stable-flow-observability/`

---

## Phase 1: Setup

**Purpose**: Align working tree and session with plan before code changes

- [x] T001 Confirm active feature pointer in `.specify/feature.json` is `specs/005-stable-flow-observability` and session `_code_agent/20260719-stable-flow/state.json` references the same `feature_directory`
- [x] T002 [P] Skim `specs/005-stable-flow-observability/contracts/manifest-merge.md` and `contracts/session-state.schema.md` before editing Apply.fs / orchestrator

---

## Phase 2: Foundational (Blocking)

**Purpose**: Shared contracts and constitution alignment required by all stories

**⚠️ CRITICAL**: Complete before story implementation that depends on these baselines

- [x] T003 Verify `.specify/memory/constitution.md` Principle V already states propose + human confirm (v1.2.0+); if drifted, restore wording from plan Complexity Tracking
- [x] T004 [P] Document slice-1 vs slice-2 checklist in `_code_agent/20260719-stable-flow/artifacts/sdlc/SLICE-PLAN.md` linking `specs/005-stable-flow-observability/quickstart.md`
- [x] T005 Ensure `core/rules/beads.mdc` and `core/templates/AGENTS.md.template` still describe client install projection of `br`-only (fix if regressing)

**Checkpoint**: Foundation ready — US1–US4 can proceed

---

## Phase 3: User Story 1 - Stable Install of Stack-Specific Skills (Priority: P1) 🎯 MVP

**Goal**: Apply preserves Spec Kit config; verify names missing pack skills; beads rule enforced on client

**Independent Test**: Temp install → apply → ready manifest has `spec_kit`; verify fails with named error if a pack skill dir is removed; `beads.mdc` present

### Implementation for User Story 1

- [x] T006 [US1] Change `updateManifestReady` in `src/Agentic.Tool/Apply.fs` to merge/preserve existing `spec_kit` (and prefer `code_search` / `project.brief` when present) per `specs/005-stable-flow-observability/contracts/manifest-merge.md`
- [x] T007 [US1] Add helper in `src/Agentic.Tool/Apply.fs` (or nearby module) to resolve expected skill/rule names from `packs/{name}/pack.json` + recommendation features for healthcheck consumers
- [x] T008 [US1] Extend `scripts/verify-pipeline.ps1` to, when `status=ready`, check each manifest pack’s expected skills under `.agents/skills/` and emit **named** MISS errors (pack + skill)
- [x] T009 [P] [US1] Extend `scripts/verify-pipeline.ps1` to warn/MISS primary host projection gaps (e.g. missing `.cursor/skills` sample when `host=cursor`) without requiring 007 UI
- [x] T010 [US1] Keep/confirm `scripts/verify-pipeline.ps1` checks `.agents/rules/beads.mdc` and coordinator `br`/never-`bd` text when ready (already added — regression-test in quickstart)
- [x] T011 [US1] Build tool (`pwsh ./scripts/build-tool.ps1` or project build) and run quickstart scenario A+B from `specs/005-stable-flow-observability/quickstart.md` against a temp target dir

**Checkpoint**: US1 independently demonstrable via install/apply/verify

---

## Phase 4: User Story 2 - Every Run Has a Session Bound to Spec Kit (Priority: P1)

**Goal**: SDLC start always creates/resumes `_code_agent` session with twin ids to Spec Kit

**Independent Test**: Start SDLC without prior session → `_code_agent/{session}/state.json` exists with `feature_directory` before specialists

### Implementation for User Story 2

- [x] T012 [US2] Update `core/skills/sdlc-orchestrator/SKILL.md` preflight: create or resume `_code_agent/{session}/` **before** specialist dispatch; require `state.json` fields from `contracts/session-state.schema.md`
- [x] T013 [P] [US2] Update `core/agents/coordinator.md` responsibilities to mandate session bind + Spec Kit `feature_directory` / `.specify/feature.json` twin-id behavior (latest session discovery rule from contract)
- [x] T014 [US2] Add short session bootstrap guidance to `docs/lanes-and-checkpoints.md` (session-first; Spec Kit canonical; no write-only-to-`docs/sdlc` during run)
- [x] T015 [P] [US2] Align `docs/agent-workflow.md` bootstrap/SDLC start section with mandatory session + Spec Kit bind
- [x] T016 [US2] Optionally extend `src/Agentic.Tool/Checkpoint.fs` or document-only CLI usage so `agentic-tool checkpoint` flows can write/read the new `state.json` fields (prefer minimal change; document if CLI already sufficient)

**Checkpoint**: US2 playbook + docs enforce session↔Spec Kit without US3 lane confirm yet

---

## Phase 5: User Story 3 - Lane Is Never Auto-Selected (Priority: P1)

**Goal**: Propose lane card; wait for explicit human lane id; never silent `flow:`

**Independent Test**: Start work → proposal card shown; `state.json` stays `lane_status=pending_human_decision` until human replies with a lane id

### Implementation for User Story 3

- [x] T017 [US3] Replace “pick lane then tag” language in `core/skills/sdlc-orchestrator/SKILL.md` with propose + wait per `specs/005-stable-flow-observability/contracts/lane-proposal-card.md`
- [x] T018 [P] [US3] Update `core/agents/coordinator.md` lane responsibility to propose/alternatives/wait; forbid writing `flow` without human lane id (including “just do it”)
- [x] T019 [P] [US3] Update `docs/lanes-and-checkpoints.md` and `docs/reference/pipeline-flows.md` lane decision sections to match propose + explicit confirm
- [x] T020 [US3] Define session update steps after confirm (`lane_status=confirmed`, `flow`, `lane_decision_source`) in `core/skills/sdlc-orchestrator/SKILL.md` and require `br` issue tag `flow:{lane}` when tracker is beads

**Checkpoint**: US3 lane gate works with US2 session state

---

## Phase 6: User Story 4 - Improved Explicit Flow Control (Priority: P2)

**Goal**: Preflight blocks SDLC when manifest not ready, session missing, or lane unconfirmed; verify errors are actionable

**Independent Test**: Refuse SDLC start on `needs_adapt` / missing session / unconfirmed lane with clear next action

### Implementation for User Story 4

- [ ] T021 [US4] Add explicit **Preflight** section to `core/skills/sdlc-orchestrator/SKILL.md`: ready manifest → session bound → lane confirmed → then Spec Kit phase commands
- [ ] T022 [P] [US4] Mirror preflight checklist in `core/agents/coordinator.md` “When invoked” steps
- [ ] T023 [P] [US4] Update `docs/agent-workflow.md` with preflight failure messages (point to adapt/apply, create session, confirm lane)
- [ ] T024 [US4] Run quickstart scenarios C–E from `specs/005-stable-flow-observability/quickstart.md` and record results under `_code_agent/20260719-stable-flow/artifacts/sdlc/QUICKSTART-RESULTS.md`

**Checkpoint**: Slice 1 behavior complete for US1–US4

---

## Phase 7: Slice 2 - Pack Lockfile & events.jsonl

**Purpose**: Reproducible pack receipt + append-only session events (grill decisions B/B)

- [ ] T025 Implement pack lock writer in `src/Agentic.Tool/Apply.fs` writing `.agents/pack.lock.json` per `specs/005-stable-flow-observability/contracts/pack-lock.schema.md`
- [ ] T026 Extend `scripts/verify-pipeline.ps1` to compare disk skills to `pack.lock.json` when present and warn on catalog_version drift
- [ ] T027 [P] Specify and implement `events.jsonl` append points in `core/skills/sdlc-orchestrator/SKILL.md` (+ optional `src/Agentic.Tool/Checkpoint.fs` helper) for lane confirm, gate, agent_switch per `data-model.md`
- [ ] T028 Validate slice-2 quickstart section in `specs/005-stable-flow-observability/quickstart.md` on a temp apply + mock lane/gate events

**Checkpoint**: Slice 2 done; still no 006/007/008

---

## Phase 8: Polish & Cross-Cutting

**Purpose**: Consistency, analyze, human review

- [ ] T029 [P] Grep `core/agents`, `core/skills/sdlc-orchestrator`, `docs` for residual “pick the lane” / auto-tag `flow` language and fix stragglers
- [ ] T030 [P] Grep for instructed `bd` (not `br`) in `core/` install-facing assets; fix any regressions
- [ ] T031 Run `/speckit-analyze` on `specs/005-stable-flow-observability` (spec/plan/tasks) and fix CRITICAL/HIGH findings
- [ ] T032 Present slice-1 (and slice-2 if done) diff summary for **human review** before closeout; use `br` for tracker updates if beads issues exist

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup (Phase 1)**: Start immediately
- **Foundational (Phase 2)**: After Setup — blocks story polish that assumes constitution/session notes
- **US1 (Phase 3)**: After Foundational — **MVP**; no dependency on US2–US4
- **US2 (Phase 4)**: After Foundational; can parallelize docs with US1 code if staffed carefully (Apply.fs vs markdown)
- **US3 (Phase 5)**: Depends on US2 session `state.json` fields existing in playbooks
- **US4 (Phase 6)**: Depends on US2 + US3 preflight inputs
- **Slice 2 (Phase 7)**: After US1 verify baseline (ideally after US1–US4)
- **Polish (Phase 8)**: After desired stories/slices complete

### User Story Dependencies

- **US1**: Independent MVP (tool/verify)
- **US2**: Independent of US1 at playbook level; combine for full SDLC E2E
- **US3**: Needs US2 session schema
- **US4**: Needs US2 + US3

### Parallel Opportunities

- T002 with T001
- T004 / T005 after T003
- T009 parallel to T008 once verify structure known
- T013 / T015 parallel to T012 / T014
- T018 / T019 parallel to T017
- T022 / T023 parallel to T021
- T027 parallel to T025/T026 after schemas fixed
- T029 / T030 parallel in polish

### Parallel Example: User Story 1

```bash
# After T006–T007 land, these verify extensions can be split:
Task: "T008 named pack skill MISS in scripts/verify-pipeline.ps1"
Task: "T009 host projection gap checks in scripts/verify-pipeline.ps1"
```

---

## Implementation Strategy

### MVP First (User Story 1 Only)

1. Phase 1–2 Setup/Foundational
2. Phase 3 US1 (manifest preserve + healthcheck + verify + beads checks)
3. **STOP and VALIDATE** quickstart A–C
4. Human review

### Incremental Delivery

1. US1 → stable apply/verify  
2. US2 → session bind  
3. US3 → lane confirm  
4. US4 → preflight  
5. Slice 2 → lockfile + events  
6. Polish + `/speckit-analyze`

### Notes

- Constitution Principle V and agent `br` hard-locks were partially applied earlier — tasks still require verification/regression (T003, T005, T010, T030)
- Do **not** implement 006/007/008 under these tasks
- Never use `bd`; tracker commands are `br` / `bv` only
