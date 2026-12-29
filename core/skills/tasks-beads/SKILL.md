---
name: tasks-beads
description: >-
  br-first Spec Kit tasks helpers: CRITICAL beads readiness gate and tasks.md
  projection renderer. Use with tracker `beads`, before /speckit.tasks or
  /speckit.implement that mutate beads.
disable-model-invocation: true
---

# Tasks Beads Skill (`br`-first)

Canonical task graph lives in **beads rust (`br`)**. `tasks.md` is a **generated
projection**. Never use legacy **`bd`**. This holds when `tracker.type` in
`pipeline.manifest.json` is `beads`; with another tracker the presets below are not installed
and `tasks.md` is the task list.

Contracts: `specs/011-speckit-tasks-beads/contracts/` in the pipeline repository.

## Order of operations

1. **Assert beads ready** (hard gate)
2. Create/reconcile task + dependency graph in `br`
3. **Render** `tasks.md` from `br`
4. Optional grill (recommend when parallel-ready or cross-story deps); changes go into `br`, then render again
5. During implement: with a card `reins` claims the issue (`step next`), closes it (`step done`, after it accepted the
   handoff) and renders again; the agent writes nothing to `br`. Without a card (`/speckit.implement` called by hand) the
   agent claims, closes and renders. The epic and `br sync --flush-only` belong to closeout

## Assert beads ready (CRITICAL)

```powershell
# In the pipeline repository itself the scripts are in core/skills/tasks-beads/scripts/
pwsh -NoProfile -File .agents/skills/tasks-beads/scripts/Assert-BeadsReady.ps1
```

- Exit `0` → continue
- Non-zero → phase **FAILED**; banner must include `CRITICAL` and ❌ lines
- Do **not** write `tasks.md` or invent a markdown-first fallback

### Banner self-check

Expected title line: `CRITICAL — BEADS NOT INITIALIZED`  
Expected cause bullet mentions beads rust (`br`)  
Expected STOP line forbids markdown-first fallback  
Compare against the contract `beads-ready-gate.md` if the banner drifts.

## Render `tasks.md` from `br`

```powershell
pwsh -NoProfile -File .agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1 `
  -FeatureLabel 'speckit:011-speckit-tasks-beads' `
  -OutFile 'specs/011-speckit-tasks-beads/tasks.md' `
  -FeatureTitle 'Spec Kit Tasks Presets & Beads Tracker'
```

Requires issues labeled with `-FeatureLabel`. Idempotent overwrite of the projection. A `tasks.md` that this script
did not write is copied to `tasks.handmade.md` next to it first: tell the user, its done marks and notes are only
there. One line per
issue (an epic is named in the header), in dependency order:

```text
- [ ] T001 [P] `<br id>` Title - first line of the description (files: a, b)
```

- The **`br` id** is the id of the task: in `outputs.parallel_tasks[]`, on cards, in `br show`.
- `T001` is a label for people. An issue keeps its label when the file is rendered again; a new issue gets
  the next number. The line `> Last label:` keeps the highest one, so the label of a deleted issue is not used again.
- `[P]`: two or more tasks may start now, and this is one of them. `[x]`: the issue is closed.

## Presets

Installed by `reins install`, `update` and `apply` from `speckit-tools/packages.yml` for every host; `reins verify` fails when a
host's command lacks their text (repair: `reins update`). In the order of the installed text:

| Preset | Role |
|--------|------|
| `br-task-graph` | Append `speckit.tasks` — create graph in `br` first |
| `render-tasks` | Append `speckit.tasks` — render projection |
| `grill-tasks` | Append `speckit.tasks` — optional / risk-recommended grill |
| `implement-br-task` | Append `speckit.implement` — who claims, closes and renders |

## Hard locks

- **`br` only** — never `bd`
- `br` is authoritative; markdown drift → refresh from `br`
- Missing beads → CRITICAL gate, fail the phase
