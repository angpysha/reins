# Tasks: Pipeline Flow Refresh

**Input**: Design documents from `/specs/009-pipeline-flow-refresh/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: Not requested as formal TDD in the spec. Validation via `verify-pipeline.ps1`,
temp-dir apply fixtures, dashboard smoke, and `quickstart.md` scenarios (polish phase).

**Gates**: Per constitution — reviewable slices; run `/speckit.analyze` before matching
gates; present diff for human review before closeout.

**Organization**: By user story (US1–US6). US2 includes auto-register (2b) and manual add (2c).

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Parallelizable (different files, no incomplete dependency)
- **[Story]**: US1…US6 for story phases only

## Path Conventions

Repo root: `src/Agentic.Tool/`, `scripts/`, `core/`, `docs/`, `pipeline.manifest.template.json`

---

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Scaffold directories for new modules and workflow packages

- [x] T001 Create `core/workflows/` directory with README describing install via apply / `specify workflow add --dev` in `core/workflows/README.md`
- [x] T002 [P] Create stub dirs `core/workflows/pipeline-spike/`, `pipeline-micro/`, `pipeline-short/`, `pipeline-fast/`, `pipeline-full/` each with placeholder `workflow.yml` comment header
- [x] T003 [P] Add `src/Agentic.Tool/Registry.fs` skeleton (empty module + fsproj entry) for machine-global workspace registry
- [x] T004 [P] Add `src/Agentic.Tool/Dashboard.fs` skeleton (CLI entry stub) or document that dashboard routes to `scripts/dashboard.ps1` in `src/Agentic.Tool/Program.fs` help comments only until US2

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Shared registry + skill-ownership helpers + Spec Kit readiness helpers used by later stories

**⚠️ CRITICAL**: Complete before story implementation that depends on these APIs

- [x] T005 Implement registry path resolution (`~/.agentic-pipeline/workspace-registry.json`, `AGENTIC_PIPELINE_HOME` / XDG) in `src/Agentic.Tool/Registry.fs` per `contracts/workspace-registry.schema.md`
- [x] T006 Implement idempotent register/list/load/save for `WorkspaceRegistry` in `src/Agentic.Tool/Registry.fs` (path unique, hints only, no secrets)
- [x] T007 Implement `package_owned` skill set computation (alwaysSkills ∪ pack skills from recommendation) in `src/Agentic.Tool/Apply.fs` per `contracts/catalog-skill-ownership.md`
- [x] T008 Add non-clobber / preserve copy helpers for skill dirs in `src/Agentic.Tool/PipelineHome.fs` or `Apply.fs` (preserve unknown; conflict report structure)
- [x] T009 Implement Spec Kit readiness probe helpers (CLI present, `.specify/` initialized, enabled/disabled) in `src/Agentic.Tool/` (e.g. `SpecKitReady.fs` or `Program.fs` helpers) per `contracts/spec-kit-readiness.md`
- [x] T010 Wire `Registry.fs` / new modules into `src/Agentic.Tool/Agentic.Tool.fsproj`

**Checkpoint**: Foundation ready — US1 docs purge and US3/US6/US5/US2 can proceed

---

## Phase 3: User Story 1 - Discover Code Without legacy-discovery (Priority: P1) 🎯 MVP slice A

**Goal**: Live discovery is MCP → default tools; no legacy-discovery as required/fallback

**Independent Test**: Grep live skills/docs — zero “run legacy-discovery” operator steps; adapt/code-search work without `legacy-discovery-out/`

### Implementation for User Story 1

- [x] T011 [P] [US1] Remove legacy-discovery priority from `core/skills/code-search/SKILL.md` (MCP → default tools; degraded = MCP missing only)
- [x] T012 [P] [US1] Update adapt discovery in `core/SKILL.md` to drop legacy-discovery steps and `legacy_discovery_out` requirements
- [x] T013 [P] [US1] Remove legacy-discovery signals from `core/agents/stack-selector.md`
- [x] T014 [P] [US1] Strip required `legacy-discovery` / `legacy_discovery_out` from `pipeline.manifest.template.json` (ignore leftovers OK)
- [x] T015 [P] [US1] Update `scripts/verify-pipeline.ps1` messaging so missing legacy-discovery is not a required warning
- [x] T016 [US1] Purge live legacy-discovery operator instructions from `docs/install.md`, `docs/agent-workflow.md`, `docs/reference/cross-repo-install.md`, `docs/reference/agentic-tool-spec.md`, `README.md` (archive/historical notes only if needed)
- [x] T017 [US1] Align `.cursor/skills` projections sources: `core/skills/grill-with-docs`, domain-modeling references that still say legacy-discovery → point to code-search MCP-only priority in those skill files under `core/` / synced paths

**Checkpoint**: US1 independently verifiable via doc/skill grep + code-search skill text

---

## Phase 4: User Story 3 - Refresh Catalog Without Losing Hand-Added Skills (Priority: P1)

**Goal**: Apply/refresh updates package-owned skills; preserves hand-added; collisions fail closed

**Independent Test**: quickstart Scenario A/B — hand-added skill unchanged; collision reported without overwrite

### Implementation for User Story 3

- [x] T018 [US3] Change skill extract loop in `src/Agentic.Tool/Apply.fs` to overwrite only `package_owned` dirs and preserve others (uses T007/T008)
- [x] T019 [US3] On name collision (hand-added vs package-owned), skip overwrite, print named conflict report, non-zero exit unless `--force` in `src/Agentic.Tool/Apply.fs` / `Program.fs` option parsing
- [x] T020 [US3] Ensure pack-overlay skill apply follows same ownership rules in `src/Agentic.Tool/Apply.fs` `applyPack`
- [x] T021 [US3] Update `scripts/sync-to-host.ps1` so host sync projects preserved hand-added `.agents/skills/*` and does not delete them for being absent from catalog
- [x] T022 [US3] Document safe refresh (`apply` + sync + verify) vs re-adapt in `docs/install.md` Catalog refresh section (cross-link US4)

**Checkpoint**: Temp-dir apply preserve + collision fixtures pass

---

## Phase 5: User Story 6 - Spec Kit Installed and Initialized (Priority: P1)

**Goal**: Distinct CLI-missing / not-initialized / ok / degraded; init when possible on install/adapt

**Independent Test**: quickstart Scenario E — labels distinct; init path reaches ok

### Implementation for User Story 6

- [x] T023 [US6] On install (when Spec Kit enabled), attempt `specify init` with host from detection/manifest in `src/Agentic.Tool/Program.fs` (or post-install hook), actionable failure if impossible
- [x] T024 [US6] Surface Spec Kit readiness checks in `scripts/verify-pipeline.ps1` (`cli_missing` vs `not_initialized` vs `ok` / disabled)
- [x] T025 [US6] Add preflight Spec Kit readiness language to `core/skills/sdlc-orchestrator/SKILL.md` (block lane workflows if not `ok` unless SPEC-KIT DEGRADED stated)
- [x] T026 [P] [US6] Document Spec Kit install/init expectations in `core/skills/spec-kit/SKILL.md` and `docs/install.md`

**Checkpoint**: verify on fixture repos shows correct readiness labels

---

## Phase 6: User Story 5 - Run Lanes as Separate Spec Kit Workflows (Priority: P1)

**Goal**: Five `pipeline-*` packages; coordinator starts after lane confirm; twin; no double-dispatch; big bang

**Independent Test**: quickstart D/G — all five listed; short run pause/resume; twin in `state.json`

### Implementation for User Story 5

- [x] T027 [P] [US5] Author `core/workflows/pipeline-spike/workflow.yml` (specify → gate; no implement) per `contracts/lane-workflow-packages.md`
- [x] T028 [P] [US5] Author `core/workflows/pipeline-micro/workflow.yml` (specify → gate → implement → gate → fixed verify shell)
- [x] T029 [P] [US5] Author `core/workflows/pipeline-short/workflow.yml` (specify/plan/tasks/analyze/implement/converge + gates)
- [x] T030 [P] [US5] Author `core/workflows/pipeline-fast/workflow.yml` (short-like + tester gate)
- [x] T031 [P] [US5] Author `core/workflows/pipeline-full/workflow.yml` (clarify/checklist/analyze/converge + gates; command/gate/shell only)
- [x] T032 [US5] Copy/install all five workflow packages into target `.specify/workflows/` during `src/Agentic.Tool/Apply.fs` extractAssets
- [x] T033 [US5] Extend session twin fields `workflow.id|run_id|status` write/update guidance and helpers in `core/skills/sdlc-orchestrator/SKILL.md` + optional `src/Agentic.Tool/Checkpoint.fs` notes per `contracts/session-workflow-twin.md`
- [x] T034 [US5] Update `core/skills/sdlc-orchestrator/SKILL.md`: after human lane confirm → `specify workflow run pipeline-{lane}`; fail→resume same run; no mid-run lane switch; workflow `command` = sole `/speckit.*` runner (no double-dispatch)
- [x] T035 [US5] Update `core/agents/coordinator.md` to match workflow driver + resume from chat/CLI
- [x] T036 [US5] Retire “do not invent companion lane workflow YAML” in `docs/lanes-and-checkpoints.md`, `docs/reference/pipeline-flows.md`, `core/skills/spec-kit/SKILL.md`; map lanes → `pipeline-*`
- [x] T037 [US5] Validate each workflow with `specify workflow info` / dry `run` smoke where environment allows; fix YAML until valid

**Checkpoint**: All five packages ship together; short lane gate resume works

---

## Phase 7: User Story 2 - Multi-Workspace Dashboard Hub (+ 2b/2c) (Priority: P1)

**Goal**: Global hub of workspaces; auto-register on install/apply; manual register any folder; detail with Spec Kit readiness + workflow run resume

**Independent Test**: quickstart C — two workspaces listed; unmanaged status; detail fields; register path

### Implementation for User Story 2

- [x] T038 [US2] Evolve `scripts/session-ui.ps1` into multi-workspace hub (or add `scripts/dashboard.ps1` and thin-wrap session-ui) reading global registry; informed list fields per FR-003a
- [x] T039 [US2] Implement workspace detail sections (agents, packs, host, tracker, activity, PROJECT vision, Spec Kit readiness, workflow run id/status/step) in dashboard script
- [x] T040 [US2] Soft-fail path-unavailable / unmanaged / partial metadata; keep secret redaction from existing session-ui in dashboard script
- [x] T041 [US2] Add session list/detail drill-down under selected workspace (`_code_agent/`) preserving 007 behaviors in dashboard script
- [x] T042 [US2] Implement resume/gate actions for paused/failed lane workflow runs from workspace detail per FR-018a (`specify workflow resume` invocation) in dashboard script
- [x] T043 [US2] Add `agentic-tool dashboard` command (+ `--register`, port options) in `src/Agentic.Tool/Program.fs` / `Dashboard.fs` per `contracts/dashboard-cli.md`
- [x] T044 [US2] Auto-register target path on `install` and `apply` success via `Registry.fs` in `src/Agentic.Tool/Program.fs` / `Apply.fs` (idempotent; sources `install`/`apply`/`refresh`)
- [x] T045 [US2] Support manual `--register PATH` for any local folder (unmanaged status when no pipeline) in dashboard CLI
- [x] T046 [US2] Mention dashboard in install next-steps / help in `src/Agentic.Tool/Program.fs` and `docs/install.md`; deprecate shim note for `session-ui.ps1` if split
- [x] T047 [US2] Optional: show Spec Kit readiness + latest workflow twin on detail using live reads (FR-018 / FR-018a) — wire readiness helper from T009

**Checkpoint**: Hub usable offline against registry + two fixture paths

---

## Phase 8: User Story 4 - Clearer Refresh vs Re-Adapt Guidance (Priority: P2)

**Goal**: Operators know tool-bump → safe refresh; stack change → re-adapt

**Independent Test**: Two readers can answer correctly from install/update docs (SC-005)

### Implementation for User Story 4

- [x] T048 [US4] Finalize `docs/install.md` sections separating safe catalog refresh vs `adapt --update` with preserve rules and Spec Kit note
- [x] T049 [P] [US4] Update `docs/agent-workflow.md` / `docs/reference/cross-repo-install.md` catalog_version lag → points to safe refresh not “delete skills”
- [x] T050 [P] [US4] Update `README.md` bootstrap/discovery/dashboard/workflows one-pager pointers

**Checkpoint**: Doc-only story; spot-check quiz passes

---

## Phase 9: Polish & Cross-Cutting Concerns

**Purpose**: Consistency, gates, quickstart, human review

- [x] T051 [P] Align `core/packs/registry.json` description text if it still mentions legacy-discovery
- [x] T052 [P] Ensure `.agents` / host projection samples in docs match MCP-only discovery
- [x] T053 Run `scripts/verify-pipeline.ps1` on this repo and a temp applied target; fix named misses
- [x] T054 Execute `specs/009-pipeline-flow-refresh/quickstart.md` scenarios A–G (or document environment skips)
  - A/B PASS (preserve + `.hand-added` conflict / `--force`)
  - C PASS (`dashboard --smoke`; unmanaged `not_initialized`)
  - D PASS (headless): run → `checkpoint workflow-set/sync` → `dashboard --detail` shows twin + resume → `--resume-run` invokes Spec Kit (command step still fails without agent; twin durable)

  - E PASS (managed `ok` / plain folder `not_initialized`)
  - F PASS (no live legacy-discovery operator instructions)
  - G PASS after fix: apply uses `specify workflow add` → `workflow-registry.json` + `specify workflow list`
- [x] T055 Run `/speckit.analyze` for 009 (or state SPEC-KIT DEGRADED) before gate pass — report in implement closeout (read-only)
- [x] T056 Run pipeline gate scripts from `pipeline.manifest.json` → `gates.*` as applicable
  - Adapted temp target: `verify-pipeline.ps1` OK except expected MISS `_code_agent` + `docs/sdlc` (fresh apply)
  - Monorepo verify: expected MISS without `.agents/` install (catalog source repo)
  - `validate-requirements.ps1` against Spec Kit `spec.md` FAIL (schema is SDLC REQ, not Spec Kit) — N/A for 009 artifacts
  - Dev gate not run as primary product (tool package); `dotnet build` Agentic.Tool OK
- [x] T057 Present diff + summary for **human review** before closeout/PR

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup (Phase 1)**: Start immediately
- **Foundational (Phase 2)**: After Setup — **blocks** US3/US6/US2 registry/apply/readiness; US1 can start after Setup in parallel with Foundational if only editing markdown (prefer after T001)
- **US1**: After Setup (mostly docs/skills); no dependency on Registry
- **US3**: After Foundational (T007–T008)
- **US6**: After Foundational (T009); complements US5
- **US5**: After Foundational; ideally after US6 readiness messaging exists; big-bang all five YAML before release
- **US2**: After Foundational + benefits from US5 twin + US6 readiness (T047)
- **US4**: After US3 docs seed (T022); can finalize late
- **Polish**: After desired stories complete

### User Story Dependencies

```text
Setup → Foundational ┬→ US1 (legacy-discovery)     [parallel OK]
                     ├→ US3 (preserve)
                     ├→ US6 (speckit ready)
                     ├→ US5 (workflows)  ← prefer after US6
                     └→ US2 (dashboard)  ← prefer after US5/US6 for run+readiness UI
US3 → US4 (docs polish)
All → Polish
```

### Parallel Opportunities

- T002–T004 stubs in parallel
- T011–T015 legacy-discovery file edits in parallel
- T027–T031 five workflow YAML authors in parallel
- T048–T050 doc files in parallel
- US1 parallel with Foundational once Setup done

---

## Parallel Example: User Story 1

```bash
# Parallel legacy-discovery purge (different files):
Task: T011 core/skills/code-search/SKILL.md
Task: T012 core/SKILL.md
Task: T013 core/agents/stack-selector.md
Task: T014 pipeline.manifest.template.json
Task: T015 scripts/verify-pipeline.ps1
```

## Parallel Example: User Story 5

```bash
# Author all five workflow.yml files in parallel:
Task: T027 pipeline-spike
Task: T028 pipeline-micro
Task: T029 pipeline-short
Task: T030 pipeline-fast
Task: T031 pipeline-full
```

---

## Implementation Strategy

### MVP First

1. Phase 1–2 Setup + Foundational  
2. **US1** legacy-discovery removal (quick win)  
3. **US3** safe refresh (operator pain)  
4. Stop → validate A/B fixtures  

### Incremental toward release

5. **US6** Spec Kit readiness  
6. **US5** all five workflows + orchestrator (big bang together)  
7. **US2** dashboard hub + register + run resume  
8. **US4** docs clarity  
9. Polish + quickstart A–G + human review  

### Suggested MVP scope

**US1 + US3** after Foundational — delivers discovery cleanup and hand-added skill safety without waiting for full hub/workflows.

Full feature acceptance still requires US2/US5/US6 (+ US4) before release cutover.

---

## Notes

- Big bang: do not ship partial `pipeline-*` set to targets — T032 installs all five
- No checklist fallback as authoritative phase driver after US5
- Shell steps in workflows: fixed commands only
- Commit after each task or logical group; human review at T057
