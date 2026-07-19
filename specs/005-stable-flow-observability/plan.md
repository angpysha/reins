# Implementation Plan: Stable Flow, Sessions & Stack Skills

**Branch**: `ai-pipleine-refactor` | **Date**: 2026-07-19 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/005-stable-flow-observability/spec.md`

**Session**: `_code_agent/20260719-stable-flow`

## Summary

Stabilize pack/skill install and client projection, always bind SDLC runs to
`_code_agent` sessions + Spec Kit, require human lane confirmation (propose never
auto-select), preserve `spec_kit` on apply, harden verify (including `br`-only), then
in slice 2 add pack lockfile + `events.jsonl`. Out of scope: 006/007/008.

## Technical Context

**Language/Version**: F# (.NET) for Agentic.Tool; PowerShell Core for verify/sync;
Markdown agents/skills/rules/docs

**Primary Dependencies**: Existing `Apply.fs` / `Program.fs` / `verify-pipeline.ps1` /
`sync-to-host.ps1`; Spec Kit `.specify/` + `specs/`; beads (`br`) when tracker=beads

**Storage**: Git files — `pipeline.manifest.json`, `.agents/`, `_code_agent/{session}/`,
`specs/`, `.specify/feature.json`

**Testing**: `verify-pipeline.ps1` dry-runs; temp-dir install→apply→verify; spot-check
agent hard-lock text; manual coordinator preflight walkthrough

**Target Platform**: Developer workstations (macOS/Linux/Windows); Cursor/Claude hosts

**Project Type**: CLI catalog tool + markdown pipeline product

**Performance Goals**: Apply/verify remain seconds-scale; no new services in slice 1–2

**Constraints**: No secrets in session/manifest; constitution v1.1.0; lane never
auto-selected; packs remain the stack skill mechanism; UI/wizard/tokens out of scope

**Scale/Scope**: Slice 1 = Apply.fs + verify + orchestrator/coordinator/docs + small
constitution lane wording; Slice 2 = pack.lock + events.jsonl

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven** — Plan/spec/tasks for 005; Spec Kit twin ids in sessions
- [x] **II. Human Review** — Lane confirmation + phase gates unchanged
- [x] **III. Manifest & Packs** — Pack-driven skills; preserve manifest fields on apply
- [x] **IV. Hub-and-Spoke** — Coordinator owns preflight/session/lane proposal
- [x] **V. Cheapest Safe Lane** — **Aligned via plan**: playbooks + constitution wording
      change from “MUST pick” → **MUST propose cheapest safe lane and wait for explicit
      human confirmation** (matches 005 FR-003; strengthens II)
- [x] **DoR** — Spec has ACs, edge cases, file map in Structure
- [x] **Secrets** — Session redaction FR-009
- [x] **Tracker** — `br` only / never `bd`; client install projection

Post-design: still pass. Complexity Tracking records the Principle V wording amend.

## Project Structure

### Documentation (this feature)

```text
specs/005-stable-flow-observability/
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   ├── session-state.schema.md
│   ├── manifest-merge.md
│   ├── lane-proposal-card.md
│   └── pack-lock.schema.md          # slice 2
├── checklists/requirements.md
└── spec.md
```

### Source Code (repository root)

```text
src/Agentic.Tool/
├── Apply.fs                 # updateManifestReady merge/preserve; optional lock slice 2
├── Program.fs               # install already copies beads.mdc
└── Checkpoint.fs            # optional helpers for twin ids / events (slice 2)

scripts/
├── verify-pipeline.ps1      # healthcheck skills; beads; named pack errors
└── sync-to-host.ps1         # unchanged behavior; verify host projection gaps

core/
├── agents/*.md              # br hard-lock (done); lane propose language on coordinator
├── rules/beads.mdc          # client install note (done)
├── skills/sdlc-orchestrator/SKILL.md   # preflight; lane propose+wait; session bind
├── skills/spec-kit/SKILL.md            # twin-id / feature.json pointer if needed
└── templates/AGENTS.md.template        # br client note (done)

.specify/memory/constitution.md         # Principle V propose+confirm wording
docs/agent-workflow.md                  # preflight + lane confirm navigation
docs/lanes-and-checkpoints.md           # never auto-select; session-first
```

**Structure Decision**: Extend existing tool + catalog markdown; no new app/service in
005. Slice 2 adds lockfile writer + `events.jsonl` appenders beside current checkpoint
layout.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
|-----------|------------|-------------------------------------|
| Amend constitution Principle V (“MUST pick lane”) → propose + human confirm | Spec FR-003 / user mandate; conflicts with auto-pick wording | Leaving V unchanged would contradict 005 and human-review |
| Two delivery slices (lockfile/events deferred) | Grill decisions B/B; stability budget | Shipping lockfile+events in slice 1 delays critical apply/manifest fix |
