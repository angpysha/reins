---
name: spec-kit
description: >-
  Spec-Driven Development backbone via GitHub Spec Kit (/speckit.* commands). spec.md and plan.md
  are canonical; tasks.md is the task list, or is rendered from br with tracker beads. Use when a
  card names a speckit command or when you write or read specs/NNN-slug/ files.
disable-model-invocation: true
---

# spec-kit

**GitHub Spec Kit** is the SDD backbone: every phase produces or consumes `spec.md` → `plan.md`
→ `tasks.md`. `reins install/update` installs and initializes it per host; you only run
the commands.

> **Golden rule:** if your card names a `/speckit.*` command, run that command (the brief
> names the command file) and treat its artifact as canonical. SDLC docs (REQ/SDD/TDD/TEST,
> ADRs, API contracts) supplement and link to Spec Kit artifacts, never contradict them.

**Task list.** With `tracker.type` = `beads` in `pipeline.manifest.json` the `br` issues are the task
list and `tasks.md` is rendered from them: change the issue and render again, never edit the file. With
any other tracker, or `none`, `tasks.md` is the task list.

## Commands by role

| Role | Command | Artifact |
|------|---------|----------|
| requirements | `/speckit.specify`, `/speckit.clarify` (interactive) | `specs/NNN-slug/spec.md` |
| design | `/speckit.plan`, `/speckit.checklist` | `plan.md` (+ SDD/TDD/ADR/contracts) |
| design | `/speckit.design-context.critique`, `.scan` (optional; scan before `tasks` when ADRs are thin) | `design-context.md` |
| planning | `/speckit.tasks` then `/speckit.analyze` (tracker `github`: then `/speckit.taskstoissues`) | `br` issues and the rendered `tasks.md`, or `tasks.md` |
| implement | `/speckit.implement` (one task) | code |
| review | `/speckit.converge` | appends remaining tasks |
| test | re-run `/speckit.analyze` | TEST report |
| constitution (adapt) | `/speckit.constitution` | `.specify/memory/constitution.md` |

## Where things live

| Layer | Path | Owner |
|-------|------|-------|
| Constitution | `.specify/memory/constitution.md` | long-lived, from `PROJECT.md` |
| Spec / plan | `specs/NNN-slug/{spec,plan}.md` | Spec Kit (canonical) |
| Task list | `br` (tracker `beads`; `specs/NNN-slug/tasks.md` is rendered), else `specs/NNN-slug/tasks.md` | canonical |
| Supplements (working) | `_code_agent/{session}/artifacts/sdlc/…` | agents |
| Published finals | `docs/sdlc/…` | after final human approval |

Link to `specs/NNN-slug/` files from session docs; cite paths, never paste whole specs.

## Presets and extensions (when installed)

- **branch-format**: git branches follow `{type}/{ISO-week}-{slug}` (see that skill); spec dirs and git branches are independent.
- **tasks-beads** (only with tracker `beads`): `/speckit.tasks` is `br`-first (create or reconcile the beads graph, render `tasks.md` as a projection); with a card `reins` claims and closes the issue in `br` and renders `tasks.md`, and `/speckit.implement` called by hand without a card does it itself. Missing beads is a CRITICAL phase failure.

## Rules

- `/speckit.analyze` (and `/speckit.checklist`) run before the matching gate; a gate never passes on a red analyze.
- Keep `spec.md/plan.md/tasks.md` under version control; no secrets in them.
- One developer = one task also holds during `/speckit.implement`.
- Spec Kit unavailable (no CLI, no command file): state **SPEC-KIT DEGRADED**, write the equivalent SDLC docs by hand under the session folder, keep the same gates.
