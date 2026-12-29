---
name: sdlc-orchestrator
description: >-
  Entry point for an SDLC run. Use for "Run SDLC for: ..." or /sdlc, or to resume a session.
  The coordinator agent drives the run as a step loop over agent steps.
disable-model-invocation: true
---

# SDLC run (entry)

Start: **"Run SDLC for: {feature}"** or `/sdlc {feature}`. Resume: name the session, or ask to
resume the last one.

The skill only starts the run. The **`coordinator`** agent does the rest (`core/agents/coordinator.md`):

| Step | What happens |
|------|--------------|
| 1 | Preflight: ready manifest, current catalog, session bound |
| 2 | Lane from `reins lanes`: a small change (`self_start`) is opened without asking; for any other **you confirm a lane id** |
| 3 | Loop: `reins step next` returns a card, the named agent runs it, `reins step done` validates |
| 4 | Gates are shown to you verbatim; you answer approve or reject |

Phase work is done by specialist agents, never by the coordinator. Their instructions are
role modules listed in each agent's `modules/INDEX.md`. Gate scripts: `.agents/scripts/sdlc-gates/`.

## Commands

| Need | Command |
|------|---------|
| Lanes and when to pick each | `reins lanes` |
| Next cards / report a finished card | `reins step next <session>` / `step done <session> <key>` |
| Board of a session (resume point) | `reins runs <session>` |

Lane catalog, phase flows and session artifacts: `docs/reference/pipeline-flows.md`.
Project values (build, test, tracker, PR provider) come from `pipeline.manifest.json`.
