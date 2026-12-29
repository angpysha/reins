---
name: issue-tracker
description: Beads tracker rule (br only, never bd, triage via bv). Load before running any tracker command.
applies_to: [requirements, design, planning, implement, review, test, security, infra, docs, owner]
---

# Issue tracker (`br` only — hard lock)

When this repo’s tracker is beads: use **`br` only** — **never `bd`** (legacy CLI).
Correct any `bd` suggestion before running. Triage via `bv`. Full rule: `rules/beads.mdc`
(installed into the client on `reins install` / `apply` / `sync`). With an implement card `reins` claims and closes the
issue; the agent only reads `br`.
