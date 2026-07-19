# Implementation Plan: Docs & Agents → Spec Kit Canonical

**Branch**: `ai-pipleine-refactor` | **Date**: 2026-07-19 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/001-docs-agents-speckit/spec.md`

**Note**: As-is companion specs: `002-pipeline-sdlc`, `003-agentic-tool`,
`004-lanes-checkpoints`. Code findings: [code-analysis.md](./code-analysis.md).

## Summary

Consolidate Spec Kit as the single SDD source of truth across agents, rules, and docs;
fix DoR/DoD and Fast-lane drift; keep personas/lanes/gates as supplements. Separately
(via `003`), fix apply so ready manifests preserve `spec_kit` — otherwise verify and
agents lose Spec Kit config after adapt.

## Technical Context

**Language/Version**: F# (Agentic.Tool on .NET), PowerShell Core scripts, Markdown
agents/skills/docs

**Primary Dependencies**: GitHub Spec Kit (`specify` CLI / `.specify/`), existing
catalog under `core/` + `packs/`, beads (`br`) optional at runtime

**Storage**: Git repo files; `_code_agent/` sessions; `specs/` + `.specify/memory/`

**Testing**: `scripts/verify-pipeline.ps1`; manual doc consistency review;
`/speckit.analyze` on this feature set; targeted apply/install dry-runs for manifest
preserve fix

**Target Platform**: macOS/Linux/Windows developer workstations; Cursor/Claude/Windsurf hosts

**Project Type**: CLI tool + markdown catalog (pipeline product)

**Performance Goals**: N/A (content + small CLI fix); apply/sync remain seconds-scale

**Constraints**: No secrets in artifacts; constitution v1.0.0; do not move lanes/hub/
checkpoints into Spec Kit templates; honesty about manual `specify init`

**Scale/Scope**: ~10 agent files, ~8 core rules, ~10 docs, Apply.fs manifest writer,
companion specs 002–004

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

Verify against `.specify/memory/constitution.md` (AI Dev Pipeline Constitution):

- [x] **I. Spec-Driven** — This plan produces Spec Kit artifacts; migration makes map
      canonical; degraded mode preserved
- [x] **II. Human Review** — Content PRs still require human approval; no auto-push
- [x] **III. Manifest & Packs** — Manifest preserve fix keeps pack/host fields; no new
      hardcoded stacks
- [x] **IV. Hub-and-Spoke** — Personas remain coordinator-routed; not redesigned
- [x] **V. Cheapest Safe Lane** — Fast/micro/spike DoR tags restored; work sliced by
      companion specs
- [x] **DoR** — Spec has ACs, edge cases, file map via structure below
- [x] **Secrets** — No secrets in artifacts

Post-design re-check: still pass; Complexity Tracking empty (no principle violations).

## Project Structure

### Documentation (this feature)

```text
specs/001-docs-agents-speckit/
├── plan.md              # This file
├── research.md          # Phase 0
├── data-model.md        # Phase 1
├── quickstart.md        # Phase 1
├── code-analysis.md     # Code inventory
├── analysis.md          # Docs/agents inventory
├── contracts/           # Phase 1
│   ├── phase-speckit-map.md
│   └── manifest-spec-kit.schema.md
├── checklists/
│   └── requirements.md
└── spec.md

specs/002-pipeline-sdlc/spec.md
specs/003-agentic-tool/spec.md
specs/004-lanes-checkpoints/spec.md
specs/README.md
```

### Source Code (repository root)

```text
src/Agentic.Tool/
├── Apply.fs                 # updateManifestReady — preserve spec_kit
├── Program.fs               # install next-steps honesty
├── HostProject.fs
└── …

core/
├── agents/*.md              # Spec Kit pointers only
├── rules/
│   ├── spec-kit.mdc         # Own or link single map
│   ├── definition-of-ready.mdc
│   └── definition-of-done.mdc
├── skills/spec-kit/SKILL.md # Authoritative phase map (preferred home)
└── skills/sdlc-orchestrator/SKILL.md

docs/
├── agent-workflow.md
├── install.md
├── lanes-and-checkpoints.md
└── reference/{pipeline-spec,pipeline-flows,agent-checkpoints,…}.md

pipeline.manifest.template.json
scripts/verify-pipeline.ps1
```

**Structure Decision**: Single catalog repo. Content edits under `core/` + `docs/`;
one focused F# change in `Apply.fs` (and template if needed) for manifest merge.
Companion Spec Kit features document as-is domains without separate code trees.

## Complexity Tracking

> No constitution violations requiring justification.
