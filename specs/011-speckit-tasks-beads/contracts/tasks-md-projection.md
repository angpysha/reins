# Contract: `tasks.md` Projection From `br`

**Authority**: `br` graph is source of truth  
**Artifact**: `specs/<feature>/tasks.md`  
**Producer**: render-tasks preset / helper

## Required sections (order)

1. **Title** — feature name from plan/spec
2. **Authority notice** — one short paragraph: `br` is canonical; this file is a projection; do not reverse-sync silent edits
3. **Parallel execution** — list ready batches / `[P]` guidance derived from `br ready` + deps
4. **Task checklist** — one line per in-scope CanonicalTask
5. **Dependency Mermaid** — diagram matching deps
6. **Optional notes** — deferred grill risks, partial sync warnings

## Checklist line format (normative intent)

```markdown
- [ ] [P] T001 `ai-dev-pipeline-…` Description of work (files: path/a, path/b)
- [x] T002 `ai-dev-pipeline-…` Completed work
```

Rules:

- Checkbox reflects `br` status (`closed` → `[x]`, else `[ ]`)
- `[P]` only when the task is in a ParallelBatch
- Friendly `T###` optional; **`br` id REQUIRED** in backticks or equivalent unambiguous markup
- Description mirrors `br` title/body summary
- No checklist line without a corresponding `br` issue in feature scope

## Mermaid rules

```mermaid
flowchart TD
  A["br-id-a: title"] --> B["br-id-b: title"]
```

- One node per in-scope open/in_progress/blocked/closed task included in the feature graph
- Edge `A --> B` means B depends on A **or** document the chosen dep direction consistently with `br dep` and keep it stable across regenerations
- MUST NOT invent edges absent from `br`

## Refresh semantics

| Event | Action |
|-------|--------|
| Initial tasks phase | Create/reconcile `br` → write `tasks.md` |
| Grill accept | Mutate `br` → rewrite projection |
| Implement start/finish | Mutate `br` → rewrite projection |
| Manual markdown edit | On validate/refresh: report drift; overwrite from `br` when refreshing |
| Missing `tasks.md` | Regenerate from `br` only |

## Drift detection

Compare for each `br` id: title/status/deps vs markdown. Any mismatch → fail validation or refresh from `br`. Never import conflicting markdown into `br` without an explicit, separate operator-approved import path (out of scope for v1).
