---
name: infra-spec-kit
description: Spec Kit for infra work (tasks from tasks.md, /speckit.implement, specify bring-up). Load when an infra task comes from tasks.md or you script environment setup.
applies_to: [infra]
---

# Spec Kit (SDD backbone)

Infra work traces to the Spec Kit **`plan.md`** and the task list (`br` issues with tracker `beads`, else `tasks.md`). See the `spec-kit` skill (path in your module index).

- Infra tasks come from that task list; implement via `/speckit.implement` (plan-diff →
  apply-with-approval → verify still applies on top).
- The **spec-kit `specify` init step is part of `reins install --host cursor`
  bring-up** — when scripting environment setup / CI bootstrap, ensure `specify` (uv/uvx) is
  available and `specify init . --integration cursor` has run so `/speckit.*` exist.
