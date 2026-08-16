# Data Model: Design-Context Extension

**Feature**: `013-speckit-design-context`

## Entities

### DesignContextPack

| Field | Meaning |
|-------|---------|
| path | `specs/NNN-slug/design-context.md` |
| feature_dir | Active Spec Kit feature directory |
| architecture_map | How plan maps onto existing code/modules |
| decision_index | Links to ADRs and RFCs |
| task_split_hints | Seams, contended files, parallel-safe groups |
| subagent_findings | Optional architect / team-lead summaries |
| open_blockers | Questions not yet decided (must be empty or deferred-by-operator for "complete") |
| status | `complete` \| `blocked` |

Relationships: Pack **indexes** ADRs and RFCs; **supplements** `plan.md`; **feeds** `/speckit.tasks`.

### ADR

Repo-wide sequential `docs/adr/NNNN-slug.md` per domain-modeling. Created only when all three
criteria hold. Pack and `plan.md` link; never duplicate the same decision number.

### RFC

Feature-scoped `specs/NNN-slug/rfcs/NNNN-slug.md`. Used for review-needed or non-ADR forks.
Status: `proposed` \| `accepted` \| `rejected` \| `superseded`.

### CritiqueReport

Not persisted. Stdout fields:

| Field | Values |
|-------|--------|
| STATUS | `sufficient` \| `insufficient` \| `blocked` (no plan) |
| REASONS | List of heuristic hits |
| RECOMMEND | `none` \| `scan` \| `scan+grill` |

### HookBinding

| Event | Command | Optional |
|-------|---------|----------|
| `after_plan` | `speckit.design-context.critique` | true |
| `before_tasks` | `speckit.design-context.critique` | true |

## State transitions

```text
plan exists
    → critique (readonly)
        → sufficient → tasks may proceed
        → insufficient → recommend scan (+ grill if forks/seams unclear)
            → scan writes pack/ADRs/RFCs
                → critique again (optional)
                    → sufficient or still blocked (deferred items)
```

Scan MUST NOT transition application source or `tasks.md`.
Critique MUST NOT transition any files.
