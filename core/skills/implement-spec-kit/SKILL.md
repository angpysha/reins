---
name: implement-spec-kit
description: How /speckit.implement drives one task from tasks.md. Load when the task comes from a Spec Kit tasks.md, or when Spec Kit is unavailable.
applies_to: [implement]
---

# Spec Kit (SDD backbone)

Implementation is driven by the Spec Kit **`tasks.md`** (`specs/NNN-slug/tasks.md`). See
the `spec-kit` skill (path in your module index).

- Run **`/speckit.implement`** to execute **your one task** from `tasks.md`. It reads
  `spec.md` + `plan.md` + `tasks.md` for structured context — do not re-derive scope.
- Read the spec/plan **before** the code plan; escalate any spec/contract mismatch to the
  coordinator (never silently diverge).
- The code plan (7.1–7.3) and dev gate (7.8) still apply on top of `/speckit.implement`.
- If Spec Kit is unavailable: **SPEC-KIT DEGRADED** — implement from the session `tasks`/SDD.
