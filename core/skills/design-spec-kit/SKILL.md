---
name: design-spec-kit
description: Spec Kit commands for design (/speckit.plan, /speckit.checklist). Load when you write or update the technical plan, or when Spec Kit is unavailable.
applies_to: [design]
---

# Spec Kit (SDD backbone)

The technical plan lives in the Spec Kit **`plan.md`** (`specs/NNN-slug/plan.md`) — canonical.
See the `spec-kit` skill (path in your module index).

- Run **`/speckit.plan`** with the stack/architecture choices to produce `plan.md`.
- Then run **`/speckit.checklist`** to generate quality checklists validating spec ↔ plan.
- Your **SDD / TDD / ADR / API contracts** *supplement* `plan.md` (design alternatives,
  migration impact, testing strategy, contracts) and **link to** it — never contradict it.
- If Spec Kit is unavailable: **SPEC-KIT DEGRADED** — write SDD/TDD by hand, same gate.
