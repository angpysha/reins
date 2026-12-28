## Mandatory: `br` holds the state of the task

The task is one issue in **beads rust (`br`)**. **Never** use `bd`. Where the text above says to mark a task as `[X]`
in the tasks file, do not edit the file: it is rendered from `br`. A checklist line names its issue by the `br` id in
backticks; `T001` is only a label.

### With a `reins` card

You work from a card when a brief sent you here (it names a handoff path). Then `reins` does the bookkeeping: `step next`
claimed the issue, and `step done` closes it after your handoff is accepted and renders `tasks.md`. Implement the issue
the card names and write the handoff. Do not claim, close or render, and do not write to `br` in any other way. Reading
is fine: `br show <id>`. If you cannot finish, say so in the handoff; the issue then stays open.

### Without a card (`/speckit.implement` called by hand)

You do all three yourself. First the gate; when it fails, print its CRITICAL banner and **stop the phase**:

```bash
pwsh -NoProfile -File .agents/skills/tasks-beads/scripts/Assert-BeadsReady.ps1
```

1. Select **one** `br` issue (one developer = one issue) and claim it: `br update <id> --claim --json`
2. Render:

```bash
pwsh -NoProfile -File .agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1 -FeatureLabel "speckit:<feature>" -OutFile "specs/<feature>/tasks.md" -FeatureTitle "<name>"
```

3. Implement only that issue's scope and check the acceptance evidence
4. Close it: `br close <id> --reason "Completed: <concrete proof>" --json`. Never use `--force`: when the issue is blocked,
   tell the user
5. Render again. Remind the user of `br sync --flush-only` when `.beads/` goes to git

If the change in `br` and the render do not both succeed, do **not** claim full synchronization; say which one is stale:

```text
PARTIAL SYNC
- br: <updated|stale|failed>
- tasks.md: <updated|stale|failed>
```
