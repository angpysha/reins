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
br update <id> --claim --json          # or status in_progress equivalent
br close <id> --reason "Completed: …" --json
br sync --flush-only                   # when git handoff required
```

## Graph for Mermaid

Prefer structured dumps:

```bash
br show <id> --json
br dep list <id> --json                # if available
br graph --all --json                  # when supported for scope
```

Agents MAY fall back to composing Mermaid from repeated `br show`/`br list` JSON if a single graph dump is insufficient.

## Hard locks

- Never document or run `bd`
- Never invent task ids that do not exist in `br`
- Never skip readiness probe in tasks/implement presets
