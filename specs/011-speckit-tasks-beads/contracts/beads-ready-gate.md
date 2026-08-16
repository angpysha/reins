# Contract: Beads Ready Gate (CRITICAL)

**Consumers**: `br-task-graph`, `render-tasks`, `implement-br-task` presets/skills  
**Trigger**: Before mutating `br` task graph, rendering `tasks.md`, or implement start/finish sync

## Pass criteria

ALL of:

1. `br` executable is on `PATH`
2. Workspace has an initialized beads database usable by `br` (e.g. `br info --json` succeeds and reports a database / beads dir)

## Fail behavior

- Exit / abort the Spec Kit phase immediately
- Do **not** write `tasks.md`
- Do **not** create placeholder markdown tasks
- Do **not** suggest or run `bd`
- Emit the banner below (or byte-equivalent structure)

## Required banner format

```text
❌❌❌❌❌❌❌❌❌❌❌❌❌❌❌❌
CRITICAL — BEADS NOT INITIALIZED
❌❌❌❌❌❌❌❌❌❌❌❌❌❌❌❌

This phase cannot continue.

Cause:
  • beads rust (`br`) is missing or not initialized in this workspace

Required action:
  1. Install `br` if needed (beads_rust)
  2. Initialize beads: `br init`
  3. Confirm readiness: `br info --json`
  4. Re-run this phase

STOP: Do not write tasks.md and do not invent a markdown-first fallback.
❌❌❌❌❌❌❌❌❌❌❌❌❌❌❌❌
```

## Notes

- Leading and trailing ❌ lines are mandatory for scanability in chat/logs
- Literal word `CRITICAL` MUST appear in the title line
- Agents MAY append a one-line technical detail (stderr snippet) **below** the STOP line, never instead of the banner
