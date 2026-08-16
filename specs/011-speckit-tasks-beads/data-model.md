# Data Model: Spec Kit Tasks Presets & Beads Tracker

**Feature**: `011-speckit-tasks-beads`  
**Date**: 2026-08-16

## Overview

`br` holds the **canonical** task graph. `tasks.md` is a **generated projection**. Presets encode lifecycle transitions; they do not introduce a second database.

```text
spec.md + plan.md
        │
        ▼
  propose tasks (agent)
        │
        ▼
┌───────────────────┐
│  Canonical graph  │  ← br issues + deps + status
│  (.beads / br)    │
└─────────┬─────────┘
          │ render / refresh
          ▼
┌───────────────────┐
│  tasks.md         │  ← checklist + [P] + Mermaid
│  (projection)     │
└───────────────────┘
```

## Entities

### CanonicalTask (beads issue)

| Field | Type | Notes |
|-------|------|-------|
| id | string | Stable `br` issue id (primary key) |
| title | string | Short task title |
| description | string | Body / acceptance notes / file scope |
| status | enum | `open` \| `in_progress` \| `blocked` \| `deferred` \| `closed` (as exposed by `br`) |
| priority | optional | P0–P4 when set |
| labels | string[] | MUST include feature scope label (see Conventions) |
| parent_id | optional string | Epic/parent issue |
| deps | string[] | Issue ids this task depends on |
| external_ref | optional | Stable Spec Kit correlation key when used |
| close_reason | optional | Set on finish |

**Validation**:
- MUST exist in `br` before appearing as authoritative in `tasks.md`
- MUST NOT be created via legacy `bd`
- Duplicate create for same feature correlation key MUST reconcile, not fork

### TaskDependency

| Field | Type | Notes |
|-------|------|-------|
| from_id | string | Dependent issue (`br dep add <from> <to>` semantics: from depends on to) |
| to_id | string | Prerequisite issue |

**Validation**: Cycles MUST be detected (`br dep cycles` or equivalent) and fixed before render is considered healthy.

### ParallelBatch

| Field | Type | Notes |
|-------|------|-------|
| task_ids | string[] | Subset of CanonicalTask ids |
| reason | string | Why concurrent (disjoint files / no unfinished deps) |

**Derived rule**: Members MUST all be ready (`br ready`) relative to the feature graph and MUST NOT have edges between each other. Contended file scopes disqualify concurrency even if ready.

### TaskProjection (tasks.md row)

| Field | Type | Notes |
|-------|------|-------|
| br_id | string | Required cross-reference |
| friendly_id | optional | e.g. `T001` — display only |
| checkbox | bool | Maps from status (closed → checked) |
| parallel | bool | `[P]` when in a ParallelBatch |
| title | string | From CanonicalTask |
| story_phase | optional | Grouping header metadata |
| mermaid_node | string | Node id in Mermaid graph |

**Validation**: Projection MUST NOT invent tasks absent from `br`. Drift vs `br` → report + refresh from `br`.

### MermaidTaskGraph

| Field | Type | Notes |
|-------|------|-------|
| nodes | {id, label}[] | One per in-scope CanonicalTask |
| edges | {from, to}[] | One per TaskDependency |
| diagram | string | Mermaid source embedded in `tasks.md` |

**Invariant**: nodes/edges MUST match the canonical graph for the feature scope (SC-001).

### BeadsReadinessGate

| Field | Type | Notes |
|-------|------|-------|
| br_on_path | bool | |
| beads_initialized | bool | |
| message | string | CRITICAL banner when failed |
| phase_blocked | bool | Always true when failed |

### GrillRecommendation

| Field | Type | Notes |
|-------|------|-------|
| optional_prompt | bool | Always offer after initial render |
| risk_recommended | bool | True if parallel batches or cross-story deps |
| accepted | bool | User chose to grill |
| deferred_risks | string[] | When declined or ended early |

### SpecKitPresetPackage

| Field | Type | Notes |
|-------|------|-------|
| id | string | e.g. `br-task-graph` |
| kind | `preset` | v1 |
| path | string | under `speckit-tools/presets/` |
| append_targets | string[] | `speckit.tasks` and/or `speckit.implement` |

## Relationships

- Feature epic (optional) **parents** many CanonicalTasks
- CanonicalTask **depends_on** zero or more CanonicalTasks
- ParallelBatch **contains** many CanonicalTasks
- TaskProjection **reflects** exactly one CanonicalTask
- MermaidTaskGraph **visualizes** the feature’s CanonicalTasks + TaskDependencies

## State transitions (CanonicalTask)

```text
[missing] --create--> open
open --claim/start--> in_progress
in_progress --close--> closed
open|in_progress --block/dep--> blocked (as reported by br)
* --refresh--> TaskProjection updated
```

Any transition during implement MUST be followed by a `tasks.md` refresh (or explicit partial-sync failure).

## Conventions

- Feature scope label: `speckit:<feature-directory-basename>` (example: `speckit:011-speckit-tasks-beads`)
- Never instruct `bd`
- CRITICAL gate banner: see [contracts/beads-ready-gate.md](./contracts/beads-ready-gate.md)
