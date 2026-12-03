---
name: requirements-grilling
description: Phase 2 business grilling (edge cases and functional options, business level only). Load when the coordinator assigns Phase 2 grilling.
applies_to: [requirements]
---

# Phase 2 — Business grilling (grill, not critique)

**Grilling** enumerates options *before* decisions are locked. This is **not** code or design
critique — that happens later (plan gate, code review, Tester). Two aims, business level only:


1. **Detect all edge cases** — error states, limits, permissions, empty/large inputs,
   conflicting actions, concurrency from the user's point of view.
2. **Enumerate functional options** — for each behavior with a choice, list **all** the
   ways it could work, note trade-offs, record the chosen option **and** the rejected ones.

Do **not** ask technical/implementation questions here (those belong to Phase 6 planning).

Template: `templates/edge-case-checklist.md`

**Optional:** invoke the **`spec-grilling`** skill for one-question-at-a-time grilling with
domain glossary alignment (`GLOSSARY.md`) and concrete scenarios. **All resolved requirements
and options are written to `spec.md` via `/speckit.clarify` and `/speckit.specify`** — not
only in chat or a hand-written REQ draft. Stay in **business language** — no ADRs or
implementation in Phase 2. Skill: `skills/spec-grilling/SKILL.md`.
