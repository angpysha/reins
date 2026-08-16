# Quickstart: Spec Kit Tasks Presets & Beads Tracker

**Feature**: `011-speckit-tasks-beads`  
**Date**: 2026-08-16

Validate the `br`-first task lifecycle after presets are implemented and listed in `packages.yml`.

## Prerequisites

- Spec Kit initialized (`.specify/`)
- `br` on `PATH`
- PowerShell 7+ (`pwsh`)
- `agentic-tool` built/available for package install
- A sample feature with `spec.md` + `plan.md` (or use this feature dir)

## 1. Install presets

```bash
# After packages.yml lists the four presets:
agentic-tool speckit-packages install --id br-task-graph
agentic-tool speckit-packages install --id grill-tasks
agentic-tool speckit-packages install --id render-tasks
agentic-tool speckit-packages install --id implement-br-task
specify preset list
```

Expect each id present; composed `speckit.tasks` / `speckit.implement` guidance includes append blocks (see [contracts/preset-set.md](./contracts/preset-set.md)).

## 2. CRITICAL gate (beads missing)

In a throwaway clone **without** `.beads` (or with `br` removed from PATH):

```bash
# Trigger tasks guidance / helper assert
pwsh <path-to>/Assert-BeadsReady.ps1   # once shipped
```

Expect the exact CRITICAL banner from [contracts/beads-ready-gate.md](./contracts/beads-ready-gate.md) and **no** `tasks.md` mutation.

## 3. Happy path — graph then projection

```bash
br init   # if needed
br info --json
# Run /speckit.tasks with presets installed (agent session)
br ready --json
```

Expect:

1. Feature-scoped issues exist in `br` **before** `tasks.md` is considered final
2. `tasks.md` lists each issue with `br` id + Mermaid edges matching deps ([contracts/tasks-md-projection.md](./contracts/tasks-md-projection.md))
3. Parallel-ready tasks show `[P]` only when mutually unblocked

## 4. Optional grill + risk recommend

On a graph with ≥1 parallel batch or cross-story dep, post-tasks guidance should:

- Offer optional grill
- Warn risk and recommend grilling
- On accept: change a dep in `br`, then show regenerated Mermaid/list
- On decline: continue without failure

## 5. Implement start/finish sync

```bash
br ready --json
# Agent runs implement preset for one issue
br show <id> --json    # expect in_progress then closed
# tasks.md checkbox/status matches
br sync --flush-only   # when handoff required
```

Partial failure (force a render error after close) must report `PARTIAL SYNC` per [contracts/implement-lifecycle.md](./contracts/implement-lifecycle.md).

## 6. Drift / authority

Edit a task title only in `tasks.md`, then refresh/validate:

- Drift reported
- Refresh overwrites from `br`
- No silent import into `br`

## 7. Uninstall / stock behavior

```bash
specify preset remove implement-br-task
# …remove others as needed
```

Stock Spec Kit tasks/implement still run; append mandates gone.

## Pass criteria

- SC-001…SC-009 in `spec.md` observable via the steps above
- No `bd` usage in any preset/skill text
