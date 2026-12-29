---
name: planning-spec-kit
description: Spec Kit commands for planning (/speckit.tasks, /speckit.analyze) and which id a task has. Load when breaking plan.md into tasks.
applies_to: [planning]
---

# Spec Kit (SDD backbone)

Where the task list lives depends on `tracker.type` in `pipeline.manifest.json`. See the `spec-kit`
skill (path in your module index).

| Tracker | Task list | `id` in `outputs.parallel_tasks[]` |
|---------|-----------|------------------------------------|
| `beads` | the `br` issues; `specs/NNN-slug/tasks.md` is rendered from them, never written by hand | the `br` id as `br show <id> --json` prints it, never `T001`; `step done` refuses an id `br` does not find, and a task listed before one it waits for |
| any other, or `none` | `specs/NNN-slug/tasks.md` | the `T###` id of the line in `tasks.md` |

- Run **`/speckit.tasks`** to break `plan.md` into actionable tasks. With `beads` its text creates the
  issues and their dependencies in `br` first and then renders `tasks.md`.
- Run **`/speckit.analyze`** for cross-artifact consistency (spec ↔ plan ↔ tasks) **before**
  `validate-tasks.ps1` — the gate never passes on a red analyze.
- `beads`: never run `/speckit.taskstoissues`; the issues exist already. `github`: run it to make GitHub
  issues from `tasks.md`. `azure-devops`: create the work items with that tracker's commands.
- Your `IMPLEMENTATION-PLAN` *supplements* the task list (parallel tracks, file ownership, DAG,
  traceability) and **links to** `tasks.md`.
- If Spec Kit is unavailable: **SPEC-KIT DEGRADED** — hand-write the task table, same gate.
