# Analysis Snapshot: Docs & Agents vs Spec Kit

**Date**: 2026-07-19  
**Branch**: `ai-pipleine-refactor`  
**Feature**: `specs/001-docs-agents-speckit`  
**Purpose**: Capture the pre-migration inventory that informed `spec.md` (planning input; not canonical over Spec Kit artifacts).

## What Spec Kit already owns

- Constitution: `.specify/memory/constitution.md` (v1.0.0)
- Host Spec Kit skills: `.cursor/skills/speckit-*`
- Pipeline Spec Kit playbook: `core/skills/spec-kit/SKILL.md`
- Always-on rule: `core/rules/spec-kit.mdc`

## Agents (10)

coordinator, ba-analyst, architect, team-lead, developer, tester, devops,
security-reviewer, tech-writer, stack-selector — all under `core/agents/`.
Each currently restates Spec Kit duties; personas must stay for lanes/hub/gates
but Spec Kit tables should collapse to pointers (see FR-004).

## Rules to align

- `definition-of-ready.mdc` — lane tags missing micro/spike; globs publish-path-only
- `definition-of-done.mdc` — stack-specific leakage into core
- Others (human-review, beads, catalog-refresh, code-search, azure-devops-auth,
  spec-kit) stay; dedupe Spec Kit prose only where duplicated

## Docs to navigate vs archive

| Keep as navigation | Fix drift | Mark historical |
|--------------------|-----------|-----------------|
| `docs/agent-workflow.md` | session vs `docs/sdlc` briefing | `docs/reference/universal-pipeline-proposal.md` |
| `docs/install.md` | Fast lane Spec Kit chain | `docs/reference/pipeline-review.md` (archaeology) |
| `docs/lanes-and-checkpoints.md` | DoR/DoD pointers | |
| `docs/reference/pipeline-spec.md` | single map link | |
| `docs/reference/pipeline-flows.md` | Fast chain | |
| `docs/reference/agent-checkpoints.md` | session-first clarity | |

## Remain pipeline-owned (do not move into Spec Kit templates)

Lanes, hub-and-spoke, checkpoints, gate scripts, beads, packs, stack-selector,
Phase 7.1–7.9, publish-to-docs/sdlc, agent personas.

## Known contradictions (must clear for SC-007)

1. DoR lane tags vs constitution (five lanes)
2. DoD stack leakage vs pack-agnostic core
3. DoR/DoD globs vs session-first
4. Manifest publish paths misread as write-during-run paths
5. Fast lane full Spec Kit chain vs skipped phases 2–5
6. Orchestrator “docs are source of truth” vs Spec Kit SDD canonicality

## Companion Spec Kit features

See [../README.md](../README.md): `002-pipeline-sdlc`, `003-agentic-tool`,
`004-lanes-checkpoints`. Code detail: [code-analysis.md](./code-analysis.md).
Plan/research for migration: [plan.md](./plan.md), [research.md](./research.md).
