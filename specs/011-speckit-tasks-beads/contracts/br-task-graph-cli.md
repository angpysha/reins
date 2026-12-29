# Contract: `br` Task Graph Operations

**CLI**: beads_rust (`br`) only — never `bd`  
**Machine output**: prefer `--json` for scripts/agents

## Readiness

```bash
br info --json
```

Failure → CRITICAL gate ([beads-ready-gate.md](./beads-ready-gate.md)).

## Create / reconcile (planning)

```bash
br create "<title>" -t task -d "<description>" -l "speckit:<feature>" --parent <epic-id> --json
# or with external-ref / slug conventions chosen at implement time
br dep add <issue> <depends-on>
br ready --json
br show <id> --json
```

Idempotency: before create, search/list existing issues with the feature label (and external-ref/slug if used); update description/deps instead of duplicating.

## Lifecycle (implement)

```bash
# by reins for an implement card, by the agent for work without a card (implement-lifecycle.md)
br update <id> --claim --json
br close <id> --reason "Completed: …" --json
# by closeout
br sync --flush-only                   # when git handoff required
```

## Graph for Mermaid

Prefer structured dumps:

```bash
br show <id> --json
br list -l "speckit:<feature>" -a --limit 0 --json   # { "issues": [...] } since br 0.2.10; closed issues only with -a
br dep list <id> --direction down --format json      # also lists `parent-child`, which is no order between tasks
br graph --all --json                                # when supported for scope
```

Agents MAY fall back to composing Mermaid from repeated `br show`/`br list` JSON if a single graph dump is insufficient.

## Hard locks

- Never document or run `bd`
- Never invent task ids that do not exist in `br`. `br show` also accepts a part of an id; cards, handoffs and `tasks.md` hold the whole one
- `br show <id> <id> … --json` answers in the order of the ids. One unknown id gives exit 3 and only an error for that id (`ISSUE_NOT_FOUND`, `context.searched_id`); a deleted issue is found, with status `tombstone`
- Never skip readiness probe in tasks/implement presets
