# Implementation Plan: Spec Kit Tasks Presets & Beads Tracker

**Branch**: `feature/33-speckit-tasks-beads` (Spec Kit dir: `011-speckit-tasks-beads`) | **Date**: 2026-08-16 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/011-speckit-tasks-beads/spec.md` (clarified: presets-only, optional grill with risk recommend, `br`-first + CRITICAL gate)

## Summary

Ship **four append-only Spec Kit presets** under `speckit-tools/presets/` that make Spec Kit tasks/`implement` **beads-rust (`br`) first**:

1. Create/reconcile the canonical task + dependency graph in `br`
2. Optionally grill (recommend when parallel/cross-story risk)
3. Render `tasks.md` (descriptions, status, `[P]`, Mermaid) as a **projection** of `br`
4. On implement: start/finish in `br` then refresh `tasks.md`

Hard-fail tasks/implement entry with a high-visibility **CRITICAL** ❌ banner if beads/`br` is not initialized. Register presets in `packages.yml`. Small shared pwsh helpers for the gate (and optionally render).

## Technical Context

**Language/Version**: Markdown Spec Kit presets; PowerShell 7+ helpers; optional F# only if a shared CLI helper proves necessary (default: **no** new Agentic.Tool module)

**Primary Dependencies**: Spec Kit `specify` (preset add/append); beads_rust CLI `br`; existing `agentic-tool speckit-packages`; grilling / grill-with-docs skills (reference, not fork)

**Storage**: `.beads/` via `br` (canonical); `specs/*/tasks.md` (generated projection); `speckit-tools/packages.yml` (preset list)

**Testing**: Manual quickstart scenarios; dry-run gate banner assert; idempotent re-plan checks (`br` issue count stable); Mermaid/node edge spot-checks

**Target Platform**: macOS / Linux / Windows (pwsh + `br` + specify)

**Project Type**: Spec Kit packaging (presets) + agent guidance + small scripts

**Performance Goals**: Gate check &lt; 2s; render of typical ≤50-task feature &lt; 30s agent/script time; implement start/finish sync &lt; 5 minutes excluding coding (SC-004)

**Constraints**: `br` only (never `bd`); append-only presets; no Spec Kit extension in v1; no silent markdown→`br` import; CRITICAL gate blocks phase on missing beads

**Scale/Scope**: 4 presets, 1 shared assert script, packages.yml entries, docs/skill cross-links; no multi-tracker fan-out

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven** — `/speckit-plan` fills canonical plan + design artifacts under `specs/011-…`
- [x] **II. Human Review** — No auto-commit/push; `br init` not auto-run without operator action
- [x] **III. Manifest & Packs** — Presets under `speckit-tools/`; install via existing packages runner; no app-stack hardcoding
- [x] **IV. Hub-and-Spoke** — Presets/skills guide agents; no specialist fan-out
- [x] **V. Cheapest Safe Lane** — Presets + scripts (short/fast); deferred Agentic.Tool module and Spec Kit extension
- [x] **DoR** — Clarifications closed; contracts define file map and gate banner
- [x] **Secrets** — No secrets in presets/docs
- [x] **Tracker** — **`br` only**; CRITICAL gate enforces initialized beads for tasks/implement

**Post-design re-check**: Pass. Complexity table records multi-preset split (required by clarify) vs one mega-preset.

## Project Structure

### Documentation (this feature)

```text
specs/011-speckit-tasks-beads/
├── plan.md                 # this file
├── research.md             # Phase 0
├── data-model.md           # Phase 1
├── quickstart.md           # Phase 1
├── contracts/
│   ├── beads-ready-gate.md
│   ├── br-task-graph-cli.md
│   ├── preset-set.md
│   ├── tasks-md-projection.md
│   └── implement-lifecycle.md
└── tasks.md                # via /speckit-tasks (not this command)
```

### Source Code (repository root)

```text
speckit-tools/
├── packages.yml                          # add four preset entries
└── presets/
    ├── br-task-graph/
    │   ├── preset.yml
    │   ├── README.md
    │   ├── LICENSE
    │   └── commands/speckit.tasks.append.md
    ├── grill-tasks/
    │   └── … (append post-tasks grill guidance)
    ├── render-tasks/
    │   └── … (append render-from-br guidance)
    └── implement-br-task/
        └── commands/speckit.implement.append.md

core/skills/
└── tasks-beads/                          # optional always-on or doc skill
    ├── SKILL.md
    └── scripts/
        ├── Assert-BeadsReady.ps1         # CRITICAL banner
        └── Render-TasksFromBr.ps1        # optional helper

docs/                                     # brief pointer in install or spec-kit skill
core/skills/spec-kit/SKILL.md             # note br-first tasks when presets installed
```

**Structure Decision**: Follow `branch-format` packaging: local presets in `speckit-tools/presets/*`, list in `packages.yml`, append command markdown, shared pwsh under `core/skills/tasks-beads/scripts/`. No Spec Kit extension and no required Agentic.Tool code in v1.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
|-----------|------------|-------------------------------------|
| Four presets instead of one | Clarify chose several small presets (create/grill/render/finish) | Single mega-preset harder to install/select independently |
| Shared scripts + presets | Identical CRITICAL banner and render rules across commands | Copy-paste banner text drifts |
