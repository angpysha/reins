---
name: design-phase5
description: Phase 5 design outputs (SDD, TDD, ADR, contracts), mermaid rules and design grilling. Load at the start of every design task.
applies_to: [design]
---

# Phase 5 — Design

Produce under `_code_agent/{session}/artifacts/sdlc/` (coordinator provides `{session}`):

- **SDD** — `design/SDD-{id}-{slug}.md` — components, data model, interfaces, **Design
  Alternatives**, **Migration Impact**.
- **TDD** — `design/TDD-{id}-{slug}.md` — **Testing Strategy**, layers, key cases → `AC-N`.
- **ADR** — `adr/{n}-{slug}.md` for significant technical forks.
- **API contracts** — `api/OAPI-*`, `api/GQL-*`, `api/GRPC-*` (+ briefs) when applicable.

Do **not** write to `docs/sdlc/` during design — session is the working copy until publish.

**Mermaid diagrams are mandatory**: component/architecture, sequence, and ER/data where
relevant. Reference the parent requirement id in each doc.

**Design grilling (Phase 5):** the **Design Alternatives** section enumerates technical
options before lock-in — chosen approach + rejected alternatives (like Phase 2 for business).
This is grill, not implementation critique (that is TL code-review and Tester).

Invoke **`spec-grilling`** for deep design grilling: one question at a time, code
cross-check, ADRs to `artifacts/sdlc/adr/` when the three ADR criteria apply. **All design
decisions and alternatives are written to `plan.md` via `/speckit.plan`** (and
`/speckit.checklist` when stable) — ADRs and SDD supplement `plan.md`. Skill:
`skills/spec-grilling/SKILL.md`.

Templates: `templates/sdd.md`, `templates/tdd.md`
