# Tasks: Spec Kit Branch Format & Package Install

**Input**: Design documents from `/specs/010-speckit-branch-format/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: Not requested — validate via `quickstart.md` (slice A + B).

**Gates**: Constitution human review; `/speckit.analyze` before gate when Spec Kit enabled.

**Note**: Slice A (US1–US4 branch-format) was largely implemented earlier. Tasks marked `[x]` are already shipped; remaining work centers on **US5** (`packages.yml` + `agentic-tool speckit-packages`) plus alwaysSkills/docs polish.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (different files, no incomplete dependencies)
- **[Story]**: US1…US5 from spec.md
- Exact file paths in every task

---

## Phase 1: Setup (Package-install slice)

**Purpose**: Scaffold remaining catalog + tool packaging

- [x] T001 Create `speckit-tools/packages.yml` skeleton per `specs/010-speckit-branch-format/contracts/packages-yml.md` (`version: 1`, empty `packages: []` ok temporarily)
- [x] T002 [P] Add `Content` include for `../../speckit-tools/**` in `src/Agentic.Tool/Agentic.Tool.fsproj` (pack like `core/**`)
- [x] T003 [P] Add compile stub `src/Agentic.Tool/SpecKitPackages.fs` and include it in `src/Agentic.Tool/Agentic.Tool.fsproj` before `Program.fs`

---

## Phase 2: Foundational (Blocking)

**Purpose**: Shared parse + Spec Kit invoke helpers used by list/install/update

**⚠️ CRITICAL**: Complete before US5 CLI wiring finishes

- [x] T004 Implement YAML load of `packages.yml` via Python 3 (per `specs/010-speckit-branch-format/research.md` Decision 7) in `src/Agentic.Tool/SpecKitPackages.fs`
- [x] T005 Implement Spec Kit process runner helpers (preset/extension/workflow add + catalog add) in `src/Agentic.Tool/SpecKitPackages.fs` — never call remove/uninstall
- [x] T006 Implement entry validation + `bundle` expansion (`includes`) + per-entry result aggregation (continue-on-error, non-zero if any failed) in `src/Agentic.Tool/SpecKitPackages.fs`

**Checkpoint**: Foundation ready for CLI commands

---

## Phase 3: User Story 1 - Append Preset Mandates Branch Skill (Priority: P1) ✅ shipped

**Goal**: Append-only branch-format preset mandates branch skill.

**Independent Test**: `specify preset resolve spec-template` shows core + append.

- [x] T007 [US1] Ship `speckit-tools/presets/branch-format/preset.yml` with `strategy: append` for command + spec-template
- [x] T008 [US1] Ship `speckit-tools/presets/branch-format/commands/speckit.specify.append.md` and `templates/spec-addendum.md`
- [x] T009 [US1] Re-verify append composition still works after package-list work (`specify preset resolve spec-template`) and note result in session/chat

**Checkpoint**: US1 still green

---

## Phase 4: User Story 2 - Branch Skill Creates Correct Names (Priority: P1) ✅ shipped

**Goal**: `{type}/{WW}-{slug}` via skill script.

**Independent Test**: Dry-run / create / bad type per quickstart A.

- [x] T010 [US2] Ship `core/skills/branch-format/scripts/create-branch.ps1` and `core/skills/branch-format/SKILL.md`
- [x] T011 [US2] Re-run quickstart A dry-run + bad-type checks against `core/skills/branch-format/scripts/create-branch.ps1`

**Checkpoint**: US2 still green

---

## Phase 5: User Story 5 - Spec Kit Package Catalog Install / Update (Priority: P1) 🎯 remaining MVP

**Goal**: `packages.yml` + `agentic-tool speckit-packages list|install|update` with local/community/enterprise, merge-only, continue-on-error.

**Independent Test**: Quickstart B — list shows sources; install `--id branch-format`; batch with bogus id continues and exits non-zero; unlisted workspace packages remain.

### Implementation for User Story 5

- [x] T012 [US5] Populate `speckit-tools/packages.yml` with local `branch-format` entry (`kind: preset`, `path: presets/branch-format`) per contract
- [x] T013 [US5] Implement `list` command behavior in `src/Agentic.Tool/SpecKitPackages.fs` per `specs/010-speckit-branch-format/contracts/speckit-packages-cli.md`
- [x] T014 [US5] Implement `install` and `update` (all or `--id`) with source matrix local/`--dev`, community, enterprise catalog ensure+add in `src/Agentic.Tool/SpecKitPackages.fs`
- [x] T015 [US5] Enforce merge-only (no Spec Kit remove) and batch SUMMARY + non-zero exit on any failure in `src/Agentic.Tool/SpecKitPackages.fs`
- [x] T016 [US5] Wire `speckit-packages` subcommand and flags (`--target`, `--file`, `--id`) in `src/Agentic.Tool/Program.fs` (help text included)
- [x] T017 [US5] Document `agentic-tool speckit-packages` usage in `core/skills/spec-kit-packages/SKILL.md`
- [x] T018 [US5] Document `packages.yml` + CLI in `docs/install.md`
- [x] T019 [US5] Manually validate quickstart B steps 1–3 (list, install local, batch continue-on-error) against built `agentic-tool`

**Checkpoint**: US5 independently testable

---

## Phase 6: User Story 3 - Skill Available on Every Lane (Priority: P2)

**Goal**: `branch-format` and `spec-kit-packages` always-on after apply.

**Independent Test**: Both skills under `.agents/skills/` after apply; no lane-only restriction.

- [x] T020 [US3] `branch-format` already in `alwaysSkills` in `src/Agentic.Tool/Apply.fs`
- [x] T021 [US3] Add `"spec-kit-packages"` to `alwaysSkills` in `src/Agentic.Tool/Apply.fs`
- [x] T022 [P] [US3] Confirm `core/workflows/pipeline-*/workflow.yml` still have no duplicated package skills; keep pointer in `core/skills/spec-kit/SKILL.md` if needed

**Checkpoint**: Both skills always-on

---

## Phase 7: User Story 4 - Preset Installable + Documented (Priority: P2)

**Goal**: branch-format remains installable; apply uses list-driven install when YAML exists.

**Independent Test**: Apply or `speckit-packages install` installs branch-format; docs describe path.

- [x] T023 [US4] Preset package exists under `speckit-tools/presets/branch-format/`
- [x] T024 [US4] Refactor `installBranchFormatPreset` in `src/Agentic.Tool/Apply.fs` to prefer `speckit-packages` list install (or call shared helper) when `packages.yml` exists; keep warn-not-hard-fail; preserve merge-only
- [x] T025 [P] [US4] Align `docs/install.md` branch-format section with `packages.yml` + `agentic-tool speckit-packages install`

**Checkpoint**: US4 install path consistent with US5

---

## Phase 8: Polish & Cross-Cutting

- [x] T026 [P] Ensure `specs/README.md` row for `010-speckit-branch-format` reflects package-install scope
- [x] T027 Run full `specs/010-speckit-branch-format/quickstart.md` (A + B)
- [x] T028 `dotnet build src/Agentic.Tool/Agentic.Tool.fsproj`
- [x] T029 Run `/speckit.analyze` (or state SPEC-KIT DEGRADED) before gate
- [x] T030 Present diff + summary for **human review** (no auto-commit/push)

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup → Foundational → US5** is the critical path for remaining MVP
- **US1/US2** verification can run anytime after Setup
- **US3** after `spec-kit-packages` skill exists (T017) and Apply change (T021)
- **US4** Apply refactor (T024) after US5 install works (T014–T016)
- **Polish** after desired stories

### User Story Dependencies

- **US1 / US2**: Shipped; verification only
- **US5**: Depends on Phase 1–2; no dependency on US3/US4
- **US3**: Depends on US5 skill doc + Apply alwaysSkills
- **US4**: Depends on US5 CLI for list-driven apply

### Parallel Opportunities

- T002 ‖ T003 after T001
- T009 ‖ T011 (verifications)
- T017 ‖ T018 after T016
- T022 ‖ T025 docs/pointers
- T026 ‖ T028 build while validating

---

## Parallel Example: US5

```bash
# After T004–T006:
Task: "Populate packages.yml with branch-format"
Task: "Implement list in SpecKitPackages.fs"
# Then sequential: install/update → Program.fs wire → docs → quickstart B
```

---

## Implementation Strategy

### MVP (remaining)

1. Phase 1–2
2. Phase 5 US5 (packages.yml + CLI)
3. Validate quickstart B
4. Then US3 alwaysSkills + US4 apply refactor

### Incremental

1. List command demo
2. Local install `branch-format`
3. Batch continue-on-error
4. Apply integration
5. Enterprise path when catalog URL available

### Suggested MVP Scope

**US5 only** (plus Setup/Foundational) delivers the clarified package installer; US1–US2 already usable.

---

## Notes

- Never prune unlisted Spec Kit packages
- Never `strategy: replace` on branch-format preset
- Parse YAML via Python 3 per research (no YamlDotNet unless blocked)
- `bundle` expands via `includes` only
