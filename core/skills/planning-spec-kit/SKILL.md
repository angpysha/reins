---
name: planning-spec-kit
description: Spec Kit commands for planning (/speckit.tasks, /speckit.analyze, /speckit.taskstoissues). Load when breaking plan.md into tasks.
applies_to: [planning]
---

# Spec Kit (SDD backbone)

The task breakdown lives in the Spec Kit **`tasks.md`** (`specs/NNN-slug/tasks.md`) — canonical.
See the `spec-kit` skill (path in your module index).

- Run **`/speckit.tasks`** to break `plan.md` into actionable tasks (`tasks.md`).
- Run **`/speckit.analyze`** for cross-artifact consistency (spec ↔ plan ↔ tasks) **before**
  `validate-tasks.ps1` — the gate never passes on a red analyze.
- Run **`/speckit.taskstoissues`** (or the manifest `tracker` commands) to create tracker
  issues from `tasks.md`.
- Your `IMPLEMENTATION-PLAN` *supplements* `tasks.md` (parallel tracks, file ownership, DAG,
  traceability) and **links to** it.
- If Spec Kit is unavailable: **SPEC-KIT DEGRADED** — hand-write the task table, same gate.
