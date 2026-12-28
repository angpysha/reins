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
- [ ] T001 [P] `demo-o01.1` Title - first line of the description (files: path/a, path/b)
- [x] T002 `demo-o01.2` Completed work
```

Rules:

- Checkbox reflects `br` status (`closed` → `[x]`, else `[ ]`)
- The stock Spec Kit order: label, then `[P]`, then the `br` id in backticks. `[P]` only when the task may start now and is not the only one (`br ready`)
- **`br` id REQUIRED**: a task is found by it. `T###` is a label for people, unique in the file. On the first render the labels follow the dependency order; later an issue keeps its label and a new issue gets the next number. The header line ``> Last label: `T###` `` keeps the highest number given so far, so the label of a deleted issue is not used again. A `T###` in an issue's title is not a label
- Epics are named in the header, not in the checklist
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
- `parent-child` (a task under its epic) is not an order between tasks and gives no edge

## Refresh semantics

| Event | Action |
|-------|--------|
| Initial tasks phase | Create/reconcile `br` → write `tasks.md` |
| Grill accept | Mutate `br` → rewrite projection |
| Implement start/finish | Mutate `br` → rewrite projection |
| Manual markdown edit | On validate/refresh: report drift; overwrite from `br` when refreshing |
| Missing `tasks.md` | Regenerate from `br` only |
| `tasks.md` without the authority notice | It is hand-made: copy it to `tasks.handmade.md` (`tasks.handmade.2.md` and so on when the name is taken, never over a copy), say so on stdout, then render |

## Readers

`reins dossier` and `reins review` read a task line in the stock form (no `br` id), in this form and in the older one with `[P]` before the label, and find a task by its label or its `br` id. The renderer takes the labels from both forms too.

The hashes of the dossier leave out the state of a rendered file (checkbox, `[P]`, the section Parallel execution), so claiming and closing do not make it stale. A file without the authority notice is hashed as it is.

`step done` does not count a rendered `tasks.md` of the active feature, nor `.beads/`, as a file outside the declared set (014 `agent-step-and-cli.md`).

The `id` of every `parallel_tasks[]` entry of a tasks step is the whole `br` id; `step done` checks it (014 `agent-step-and-cli.md`).

## Drift detection

Compare for each `br` id: title/status/deps vs markdown. Any mismatch → fail validation or refresh from `br`. Never import conflicting markdown into `br` without an explicit, separate operator-approved import path (out of scope for v1).
