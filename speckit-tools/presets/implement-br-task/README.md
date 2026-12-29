# Preset: `implement-br-task`

Append-only Spec Kit preset for **`speckit.implement`**: who claims and closes the issue in **`br`** and renders
`tasks.md`. With a `reins` card `reins` does it (`step next` claims, `step done` closes and renders), and the agent
writes nothing to `br`. Without a card the agent does it.

## Install

```bash
reins speckit-packages install --id implement-br-task
# or
specify preset add --dev speckit-tools/presets/implement-br-task --priority 21
```

## Steps without a `reins` card

**Start**

1. `Assert-BeadsReady.ps1`
2. `br update <id> --claim --json`
3. `Render-TasksFromBr.ps1 …`
4. Code the single issue

**Finish**

1. `Assert-BeadsReady.ps1`
2. `br close <id> --reason "Completed: …" --json`
3. Re-render `tasks.md`
4. `br sync --flush-only` when `.beads/` git handoff is required

Contract: `specs/011-speckit-tasks-beads/contracts/implement-lifecycle.md`
