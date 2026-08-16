# Contract: Implement Lifecycle (`br` + `tasks.md`)

**Preset**: `implement-br-task` (append on `speckit.implement`)  
**Gate**: [beads-ready-gate.md](./beads-ready-gate.md) before any mutation

## Start / claim

1. Assert beads ready
2. Select the single task unit (one developer = one `br` issue)
3. Claim/start in `br` (e.g. `br update <id> --claim` / status `in_progress`)
4. Refresh `tasks.md` projection
5. Proceed with code changes for that issue only

## Finish / close

1. Assert beads ready
2. Verify acceptance evidence for the issue
3. `br close <id> --reason "<Completed: concrete proof>"`
4. Refresh `tasks.md` so checkbox/status matches closed
5. Remind `br sync --flush-only` when the project requires git handoff of `.beads/`
6. Do not close blocked issues without explicit force + reason surfaced to the operator

## Partial sync reporting

If step 3 succeeds but step 4 fails (or vice versa), the agent MUST report:

```text
PARTIAL SYNC
- br: <updated|stale|failed>
- tasks.md: <updated|stale|failed>
```

and MUST NOT claim the phase unit is fully synchronized.

## Forbidden

- Closing only the markdown checkbox without `br close`
- Updating `br` without refreshing `tasks.md` when the preset is installed
- Using `bd`
- Skipping the CRITICAL gate when beads is missing
