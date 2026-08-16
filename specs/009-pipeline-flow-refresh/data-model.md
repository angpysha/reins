# Data Model: Pipeline Flow Refresh

**Feature**: `009-pipeline-flow-refresh`  
**Date**: 2026-08-07

## Entities

### WorkspaceRegistry

Machine-global file store for the operator.

| Field | Type | Notes |
|-------|------|-------|
| version | number/string | schema version |
| updated_at | ISO-8601 | last registry write |
| workspaces | WorkspaceRegistryEntry[] | |

**Validation**: Unique `path` (normalized absolute). Idempotent register updates hints
only.

### WorkspaceRegistryEntry

| Field | Type | Notes |
|-------|------|-------|
| path | string | Absolute filesystem path (required) |
| registered_at | ISO-8601 | First add |
| source | enum | `install` \| `apply` \| `manual` \| `refresh` |
| hints.name | string? | Optional display name cache |
| hints.last_seen_status | string? | Optional non-authoritative |

**Live-resolved (not stored, or hints only)**: skills summary, stack/packs, constitution
status, agents, host, tracker, PROJECT vision, Spec Kit readiness, workflow run
summary, sessions.

### WorkspaceSummary (dashboard list row)

Resolved at read time from `path`.

| Field | Source examples |
|-------|-----------------|
| path | registry |
| name/status | folder name / manifest `status` |
| skills_summary | `.agents/skills/*` names (or host projection) |
| stack | manifest `packs` |
| constitution_status | `.specify/memory/constitution.md` present + optional version header |
| managed | has `pipeline.manifest.json` / `.agents` → managed; else unmanaged |

### WorkspaceDetail

Extends summary with: agents, packs, host, tracker, last_session_activity, project_vision,
spec_kit_readiness, workflow_run (active/latest), session list link.

### SpecKitReadiness

| Value | Meaning |
|-------|---------|
| `ok` | CLI available + workspace initialized |
| `cli_missing` | `specify` not on PATH / check fails |
| `not_initialized` | CLI ok, `.specify/` missing or incomplete |
| `degraded_disabled` | Spec Kit intentionally disabled in manifest |

### CatalogSkillOwnership

| Concept | Rule |
|---------|------|
| package_owned | name ∈ core alwaysSkills ∪ applied pack skills |
| hand_added | directory under target skills area not in package_owned |
| conflict | hand_added name equals a package_owned name refresh would write |

### SessionState (extension)

Existing `_code_agent/{session}/state.json` plus:

| Field | Type | Notes |
|-------|------|-------|
| workflow.id | string | e.g. `pipeline-short` |
| workflow.run_id | string | Spec Kit run id |
| workflow.status | string | mirrors run: running/paused/failed/completed/aborted |
| flow | string | unchanged — only after human confirm |
| lane_status | string | unchanged |

**Transitions**:
- Lane confirm → may start workflow → set `workflow.*`
- Gate pause → `status=paused`
- Fail → `status=failed` (same run_id)
- Resume success → update status/step
- Explicit restart → new `run_id` (human required)
- Mid-run lane change → **forbidden** while run active

### LaneWorkflowPackage

| Field | Notes |
|-------|-------|
| id | `pipeline-spike` … `pipeline-full` |
| lane | spike\|micro\|short\|fast\|full |
| steps | command / gate / fixed shell only (v1) |

### WorkflowRun (Spec Kit owned)

Under `.specify/workflows/runs/{run_id}/` — `state.json`, `inputs.json`, `log.jsonl`.
Pipeline stores twin pointer only.

## Relationships

```text
WorkspaceRegistry 1──* WorkspaceRegistryEntry
WorkspaceRegistryEntry ──resolves──> WorkspaceDetail
SessionState *──1 Workspace (via repo root)
SessionState 0..1──1 WorkflowRun (twin run_id)
LaneWorkflowPackage 1──* WorkflowRun
```
