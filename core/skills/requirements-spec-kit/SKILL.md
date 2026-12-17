---
name: requirements-spec-kit
description: Spec Kit commands for requirements (/speckit.clarify, /speckit.specify). Load when you grill or write requirements, or when Spec Kit is unavailable.
applies_to: [requirements]
---

# Spec Kit (SDD backbone)

Requirements live in the Spec Kit **`spec.md`** (`specs/NNN-slug/spec.md`) — it is canonical.
See the `spec-kit` skill (path in your module index) and `rules/spec-kit.mdc`.

- **Phase 2 grilling** → run **`/speckit.clarify`** to resolve ambiguities interactively; it
  updates `spec.md`. Stay in business language (no tech/implementation).
- **Phase 4 requirements** → run **`/speckit.specify`** to author/finalize `spec.md` (focus on
  *what* and *why*, not stack). Our `REQ-*` doc supplements it (edge-case matrix, mermaid,
  traceability) and **links to** `spec.md`; it must not contradict it.
- **Prior work** (lanes that run the prior-work check): when the brief lists "Possible prior work", read each listed file and
  judge it by business meaning, not wording. Put one item per listed hit in `outputs.prior_work`:
  `{path, verdict, reason}` with verdict `duplicate` (the earlier work already delivers this request), `extends`
  (the request builds on it), `conflicts` (it contradicts a decision there) or `unrelated`; the reason is one line in
  business terms. Set `outputs.prior_work_stop` to true when any verdict is `duplicate` or `conflicts`. In that case
  write **no** `spec.md` and no other spec file: the human decides first (stop, extend, proceed). A hit left out, a bad
  verdict or an empty reason makes `step done` refuse the handoff.
- If Spec Kit is unavailable: **SPEC-KIT DEGRADED** — write `REQ-*` by hand, same gate.
