# Contract: Session ↔ Workflow Run Twin

**Path**: `_code_agent/{session}/state.json` → `workflow` object  
**Peers**: `.specify/workflows/runs/{run_id}/`

## After lane confirm + workflow start

```json
{
  "lane_status": "confirmed",
  "flow": "short",
  "lane_decision_source": "human_accepted_proposal",
  "workflow": {
    "id": "pipeline-short",
    "run_id": "662bf791",
    "status": "running"
  }
}
```

## Mapping

| Lane `flow` | Workflow `id` |
|-------------|---------------|
| spike | `pipeline-spike` |
| micro | `pipeline-micro` |
| short | `pipeline-short` |
| fast | `pipeline-fast` |
| full | `pipeline-full` |

## Rules

1. Coordinator MUST write twin when starting `specify workflow run` (prefer
   `agentic-tool checkpoint workflow-set {session} {id} {run_id} {status}`).
2. On pause/fail/complete/abort, refresh `workflow.status` from Spec Kit run state
   (`checkpoint workflow-sync {session}` or dashboard detail sync).
3. **One active run** per session: changing `run_id` requires explicit human restart.
4. Mid-run lane change forbidden while `status` ∈ {running, paused, failed} until
   abort/complete/explicit restart.
5. Dashboard session/workspace detail MUST link to `run_id` and support resume when
   paused/failed (`--resume-run`, hub `/resume`, or documented CLI).
