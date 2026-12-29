---
name: implement-spec-kit
description: How /speckit.implement drives one task of the plan. Load when the task comes from br or a Spec Kit tasks.md, or when Spec Kit is unavailable.
applies_to: [implement]
---

# Spec Kit (SDD backbone)

Your task is the one the card names. With `tracker.type` = `beads` its id is a `br` issue: read it with
`br show <id>`; `specs/NNN-slug/tasks.md` is rendered from `br`, so never edit it or its checkboxes. `reins`
claimed the issue when it issued the card, closes it when it accepts your handoff, and renders the file: with a
card write nothing to `br`. Called by hand without a card, `/speckit.implement` claims, closes and renders.
With another tracker or `none` your task is a line of `tasks.md`. See the `spec-kit` skill (path in your module index).

- Run **`/speckit.implement`** to execute **your one task**. It reads `spec.md` + `plan.md` +
  `tasks.md` for structured context — do not re-derive scope.
- Read the spec/plan **before** the code plan; escalate any spec/contract mismatch to the
  coordinator (never silently diverge).
- The code plan (7.1–7.3) and dev gate (7.8) still apply on top of `/speckit.implement`.
- If Spec Kit is unavailable: **SPEC-KIT DEGRADED** — implement from the session `tasks`/SDD.
