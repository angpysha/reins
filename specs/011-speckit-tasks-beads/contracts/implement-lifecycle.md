# Contract: Implement Lifecycle (`br` + `tasks.md`)

**Decided** (owner, 2026-12-23): `reins` claims and closes the issue of an implement card. The agent does not write to `br` during a card. Before that the agent did both by the preset text, `developer.md` forbade it, and issues stayed open after finished steps.

**Applies to**: a card with role `implement` and a `task_id`, with manifest `tracker.type` = `beads`. Another tracker or none: no call, no change.

## Start: `step next`

Before the card is issued for the first time, and again when a closed or failed task gets a new card, `reins` runs `br update <id> --claim --json` (assignee = actor, status `in_progress`; it also reopens a closed issue).

| `br` answers | `step next` |
|---|---|
| claimed (also by the same actor before) | issues the card |
| blocked by an issue of the same batch that is not finished | holds the card, as for overlapping files, and offers it when the blocker is closed |
| blocked by an issue outside the batch | does not issue the card; names the blocker and says what the human can do (finish it, or remove the dependency in `br`), then `step next` again |
| assigned to somebody else | does not issue the card; names the assignee and says what the human can do |
| no such issue, `br` missing, locked, timed out, another error | issues the card with a `WARN` and a `tracker_mirror ok:false` event: a broken tracker never stops work. Exception: a card that was held for a blocker whose card is still open stays held |

A held or refused card opens no run, writes no baseline and leaves the other cards of the batch free to go. A card that was held for overlapping its files goes out in the same `step next`.

- The claim is the last check: a card that is refused for another reason (brief too large, missing tool, dirty repo, budget) leaves no claimed issue.
- Before the cards are prepared, one `br blocked --limit 0 --json` takes out the blocked ones; the claim decides about the rest, and about all when that call fails.
- A card that is out, or that goes out again after a refused handoff, is not claimed again. A failed run that the human retries (`--retry`) is.
- When no card is out and none can go out, `step next` refuses and says what the human can do.
- All cards that waited for a blocker whose own card failed, or whose issue stayed open, wait for the human, not for the batch.

## Finish: `step done`

1. The handoff is checked as always. A rejected handoff changes nothing in `br`: the issue stays `in_progress`.
2. After acceptance with result `done`: `br close <id> --reason=… --session=… --json`. The reason names the run and the session, not text of the handoff. `already closed` is in order. Never `--force`.
3. The mirror check (014 `run-tracking.md`) then reads the status back.
4. A failed or blocked run is not closed and not released; the report shows it.
5. The issue of a `diagnose` run is claimed and stays open: its work is the finding, the fix is still to come.

If the close fails, `step done` still accepts the work, prints a `WARN` and records the event. The next `step next` or `step done` of the session tries again for every accepted run whose issue is not closed, also of an earlier engine run of the session, unless the task got a newer run. An issue that is deleted or unknown is told once and given up. The acceptance is on disk before `br` is called, so a crash in between is repaired the same way.

## Time and data

- A tracker that hangs costs one command about 10 s in all: after a call that did not answer in time no other one is made. A call that answers within 1 s does not count.
- Ids, labels and titles are data: argument lists only, and an id that has not the form of a `br` id is not passed on.

## `tasks.md`

After a claim or a close `reins` renders the file again, once per command, with the installed `Render-TasksFromBr.ps1`. The feature comes from the issue's label `speckit:<feature>`. A label that names no folder of `specs/` is ignored with a `WARN`. Only a file with the renderer's notice is written, and it keeps its title. A failure is a `WARN`, never a refusal. The file `reins` rendered is no card's change, whichever feature the card works on.

## What stays with people and agents

- Creating issues and dependencies: the tasks step (`br-task-graph`).
- Closing the epic and `br sync --flush-only`: closeout.
- `/speckit.implement` called by hand, without a `reins` card: the agent claims, closes and renders as the preset text says. With a card it does none of the three; the brief says so.

## Forbidden

- Closing only the markdown checkbox
- `br close --force`, or closing an issue whose work was not accepted
- Using `bd`
