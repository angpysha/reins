---
name: docs-spec-kit
description: Sync docs against the converged Spec Kit spec.md and plan.md. Load when the change has a specs/NNN-slug/ folder.
applies_to: [docs]
---

# Spec Kit (SDD backbone)

The Spec Kit **`spec.md`** / **`plan.md`** (`specs/NNN-slug/`) are the source of truth for
what shipped. See the `spec-kit` skill (path in your module index).

- Sync user-facing docs against the **converged** `spec.md`/`plan.md` and the code — link to
  the `specs/NNN-slug/` files from README/API references.
- Confirm the coordinator ran **`/speckit.converge`** to green before you finalize docs, so
  you document the actual delivered scope.
