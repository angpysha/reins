---
name: test-spec-kit
description: Spec Kit for testing (AC from spec.md, /speckit.analyze pre-check, converge loop). Load when the change has a Spec Kit spec.md or tasks.md.
applies_to: [test]
---

# Spec Kit (SDD backbone)

Acceptance criteria trace to the Spec Kit **`spec.md`** / **`tasks.md`**. See
the `spec-kit` skill (path in your module index).

- Test against the AC in `spec.md`; map tests → AC in the TEST report.
- Re-run **`/speckit.analyze`** (spec ↔ plan ↔ tasks ↔ implementation) as a machine pre-check
  before the test gate.
- After the test gate passes, the coordinator runs **`/speckit.converge`**; if it appends
  tasks, they loop back to the developer.
