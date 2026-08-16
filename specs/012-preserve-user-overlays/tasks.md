# Tasks: Preserve User Overlays on Tool Update

> **Authority:** beads rust (`br`) is the canonical task graph. This file is a **generated projection**. Do not reverse-sync silent markdown edits into `br`. Never use `bd`.
>
> Feature label: `speckit:012-preserve-user-overlays`  
> Epic: `ai-dev-pipeline-6bk`

**Input**: Design documents from `/specs/012-preserve-user-overlays/`  
**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/

**Tests**: Not requested in spec — validation via `quickstart.md` (T020).

**Organization**: Phases map to user stories; every checklist line includes its `br` id.

## Format: `[ID] [P?] [Story?] Description` + `` `br-id` ``

- **[P]**: Parallelizable when mutually unblocked per `br ready` / deps
- **[Story]**: US1–US4 from spec.md
- Friendly `T###` matches title prefix in `br`

## Parallel execution (current `br ready`)

- `ai-dev-pipeline-6bk.1` (T001) — start here
- Epic `ai-dev-pipeline-6bk` is tracking-only (not an implementation unit)

After T001: T002 and T006 can proceed in parallel.

---

## Phase 1: Setup

**Purpose**: Module scaffold so foundation code has a home

- [x] T001 Scaffold OverlayPreserve.fs and fsproj compile order in `src/Agentic.Tool/OverlayPreserve.fs` and `src/Agentic.Tool/Agentic.Tool.fsproj` — `ai-dev-pipeline-6bk.1`

---

## Phase 2: Foundational (blocking)

**Purpose**: Ownership, detection, stash, decision, and sync merge — MUST complete before story wiring

**⚠️ CRITICAL**: No US apply wiring until T002–T006 done (T006 may finish in parallel with T002–T005 after T001)

- [x] T002 Implement PackageOwnedSet builders in `src/Agentic.Tool/OverlayPreserve.fs` (contracts/overlay-ownership.md) — `ai-dev-pipeline-6bk.2`
- [x] T003 Implement UserArtifact detection for `.agents` + host roots in `src/Agentic.Tool/OverlayPreserve.fs` — `ai-dev-pipeline-6bk.3`
- [x] T004 Implement OverlayStash create/restore/verify under `.agents/.overlay-stash/` in `src/Agentic.Tool/OverlayPreserve.fs` (contracts/stash-restore.md) — `ai-dev-pipeline-6bk.4`
- [x] T005 Implement PreserveDecision TTY prompt + `--preserve-user` / `--discard-user` in `src/Agentic.Tool/OverlayPreserve.fs` and `src/Agentic.Tool/Program.fs` (contracts/preserve-cli.md) — `ai-dev-pipeline-6bk.5`
- [x] T006 [P] Fix Copy-Tree merge-not-wipe in `scripts/lib/PipelineScripts.ps1` (+ link-mode WARN in `scripts/sync-to-host.ps1` if needed) (contracts/sync-host-preserve.md) — `ai-dev-pipeline-6bk.6`

**Checkpoint**: Foundation ready — story implementation can begin

---

## Phase 3: User Story 1 — Preserve custom skills (P1) 🎯 MVP

**Goal**: User-created skills survive apply + sync when default preserve is used

**Independent Test**: Seed non-catalog skill (+ host-only skill); `agentic-tool apply` with default Y; checksums unchanged; sync keeps host-only skill (quickstart §§1–3)

- [x] T007 [US1] Wire detect/decide/stash around skill copies in `src/Agentic.Tool/Apply.fs` — `ai-dev-pipeline-6bk.7`
- [x] T008 [US1] Skip/restore preserved skills while refreshing catalog-owned skills in `src/Agentic.Tool/Apply.fs` — `ai-dev-pipeline-6bk.8`

**Checkpoint**: US1 independently demonstrable

---

## Phase 4: User Story 2 — Agents, hooks, rules (P1)

**Goal**: Same preserve policy for agents, hooks, and user rules; grouped listing

**Independent Test**: Seed custom agent + hooks.json (+ optional user rule); apply with default preserve; artifacts unchanged; prompt lists kinds

- [x] T009 [US2] Preserve user agents; stop unconditional overwrite in `src/Agentic.Tool/Apply.fs` — `ai-dev-pipeline-6bk.9`
- [x] T010 [P] [US2] Preserve host hooks in detection + sync path in `src/Agentic.Tool/OverlayPreserve.fs` / sync scripts — `ai-dev-pipeline-6bk.10`
- [x] T011 [US2] Re-append `## local overlay` when refreshing owned agents in `src/Agentic.Tool/Apply.fs` — `ai-dev-pipeline-6bk.11`
- [x] T012 [US2] Preserve user rules + grouped pre-apply listing in `src/Agentic.Tool/Apply.fs` and `src/Agentic.Tool/OverlayPreserve.fs` — `ai-dev-pipeline-6bk.12`

**Checkpoint**: US1 + US2 both work

---

## Phase 5: User Story 3 — Explicit discard (P2)

**Goal**: Operator can decline save / take catalog on collisions

**Independent Test**: `--discard-user` or prompt `n`; collisions take catalog when intended; `--force` does not alone wipe user-only names

- [x] T013 [US3] Honor `--discard-user` and prompt N in `src/Agentic.Tool/OverlayPreserve.fs` / `Apply.fs` — `ai-dev-pipeline-6bk.13`
- [x] T014 [US3] Align `--force` with collision overwrite under discard/take_catalog in `src/Agentic.Tool/Program.fs` and `Apply.fs` — `ai-dev-pipeline-6bk.14`

**Checkpoint**: Discard path verified

---

## Phase 6: User Story 4 — Non-interactive safe default (P2)

**Goal**: CI/scripted refresh preserves without prompting

**Independent Test**: Pipe/non-TTY `apply` with user skill present; skill survives unless `--discard-user`

- [x] T015 [US4] Non-TTY apply defaults to preserve without prompt in `src/Agentic.Tool/OverlayPreserve.fs` — `ai-dev-pipeline-6bk.15`
- [x] T016 [US4] Document non-interactive refresh flags in `docs/install.md` — `ai-dev-pipeline-6bk.16`

**Checkpoint**: Automation-safe refresh

---

## Phase 7: Polish & cross-cutting

- [x] T017 [P] Update help text for preserve flags in `src/Agentic.Tool/Program.fs` — `ai-dev-pipeline-6bk.17`
- [x] T018 [P] Update ownership/preserve docs in `docs/reference/agentic-tool-spec.md` — `ai-dev-pipeline-6bk.18`
- [x] T019 Ensure `.overlay-stash` hygiene + FR-012 failure messaging in `src/Agentic.Tool/OverlayPreserve.fs` (+ `.gitignore` if needed) — `ai-dev-pipeline-6bk.19`
- [x] T020 Run `specs/012-preserve-user-overlays/quickstart.md` validation scenarios — `ai-dev-pipeline-6bk.20`
- [x] T021 Build `src/Agentic.Tool/Agentic.Tool.fsproj` and present diff for **human review** — `ai-dev-pipeline-6bk.21`

---

## Dependencies & execution order

### Phase dependencies

- Setup (T001) → Foundational (T002–T006) → US1 (T007–T008) → US2 / US3 / US4 (after foundation; US3 needs T007) → Polish (T020 waits on stories)

### User story dependencies

| Story | Depends on | Notes |
|-------|------------|--------|
| US1 | Foundation | MVP |
| US2 | Foundation (T004/T005; T010 also T006) | Parallelizable with US1 after foundation |
| US3 | T005 + T007 | Discard after skill wire exists |
| US4 | T005 | Docs after non-TTY behavior |

### Parallel opportunities

```text
After T001:
  - T002 (then T003→T004/T005)
  - T006 [P] Copy-Tree fix

After foundation:
  - US1: T007→T008
  - US2: T009∥T010 then T011∥T012
  - US4: T015→T016 (can start once T005 done)
  - T017 [P] help text once T005 done
```

---

## Dependency graph (from `br`)

```mermaid
flowchart TD
  E["ai-dev-pipeline-6bk epic"]
  T001["6bk.1 T001 Scaffold"]
  T002["6bk.2 T002 PackageOwnedSet"]
  T003["6bk.3 T003 Detect"]
  T004["6bk.4 T004 Stash"]
  T005["6bk.5 T005 Decision/flags"]
  T006["6bk.6 T006 Copy-Tree"]
  T007["6bk.7 T007 US1 wire skills"]
  T008["6bk.8 T008 US1 restore skills"]
  T009["6bk.9 T009 US2 agents"]
  T010["6bk.10 T010 US2 hooks"]
  T011["6bk.11 T011 US2 local overlay"]
  T012["6bk.12 T012 US2 rules+list"]
  T013["6bk.13 T013 US3 discard"]
  T014["6bk.14 T014 US3 force"]
  T015["6bk.15 T015 US4 non-TTY"]
  T016["6bk.16 T016 US4 docs"]
  T017["6bk.17 T017 help"]
  T018["6bk.18 T018 spec docs"]
  T019["6bk.19 T019 stash hygiene"]
  T020["6bk.20 T020 quickstart"]
  T021["6bk.21 T021 build+review"]
  T001 --> T002
  T001 --> T006
  T002 --> T003
  T003 --> T004
  T003 --> T005
  T004 --> T007
  T005 --> T007
  T006 --> T007
  T007 --> T008
  T004 --> T009
  T005 --> T009
  T004 --> T010
  T005 --> T010
  T006 --> T010
  T009 --> T011
  T009 --> T012
  T005 --> T012
  T005 --> T013
  T007 --> T013
  T013 --> T014
  T005 --> T015
  T015 --> T016
  T005 --> T017
  T016 --> T018
  T004 --> T019
  T008 --> T020
  T012 --> T020
  T014 --> T020
  T016 --> T020
  T006 --> T020
  T020 --> T021
```

---

## Implementation strategy

### MVP (US1 only)

1. T001–T006 foundation  
2. T007–T008 skill preserve  
3. Validate quickstart skill sections  
4. **STOP for human review**

### Incremental

US2 agents/hooks → US3 discard → US4 non-interactive → polish T017–T021

### Re-render

```powershell
pwsh core/skills/tasks-beads/scripts/Render-TasksFromBr.ps1 `
  -FeatureLabel 'speckit:012-preserve-user-overlays' `
  -OutFile 'specs/012-preserve-user-overlays/tasks.md' `
  -FeatureTitle 'Preserve User Overlays on Tool Update'
```

Prefer `br` updates then re-render; this phased layout may be reapplied after render if the helper stays flat-only.

---

## Notes

- Spec Kit dir `specs/012-preserve-user-overlays` ≠ git branch `fix/33-preserve-user-overlays`
- Grill: optional (see completion report)
