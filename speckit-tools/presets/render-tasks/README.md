# Preset: `render-tasks`

Append-only Spec Kit preset for **`speckit.tasks`**: render `tasks.md` (checklist,
`[P]` batches, Mermaid) from the canonical **`br`** graph.

## Install

```bash
reins speckit-packages install --id render-tasks
# or
specify preset add --dev speckit-tools/presets/render-tasks --priority 22
```

## Render I/O

| Input | Meaning |
|-------|---------|
| `-FeatureLabel` | Beads label scope, e.g. `speckit:011-speckit-tasks-beads` |
| `-OutFile` | Usually `specs/<feature>/tasks.md` |
| `-FeatureTitle` | Document title |

Script: `.agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1`  
Contract: `specs/011-speckit-tasks-beads/contracts/tasks-md-projection.md`

A task line has Spec Kit's stock form with the `br` id after the label, in dependency order:

```text
- [ ] T001 [P] `<br id>` Description
```

The label is unique, and an issue keeps it when the file is rendered again. The `br` id names the task.

Empty label scope fails clearly — create the `br` graph first (`br-task-graph`).
