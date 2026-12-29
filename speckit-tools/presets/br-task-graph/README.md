# Preset: `br-task-graph`

Append-only Spec Kit preset for **`speckit.tasks`**: create/reconcile the canonical
task + dependency graph in **beads rust (`br`)** before `tasks.md` is rendered. Its text is the first
of the three that go into `speckit.tasks` (priorities in `speckit-tools/packages.yml`: this one,
`render-tasks`, `grill-tasks`) and says which of Spec Kit's own steps no longer apply: writing
`tasks.md` by hand, numbering tasks, the checklist format.

Installed only when `tracker.type` in `pipeline.manifest.json` is `beads`, and removed when that changes.

## Install

```bash
reins speckit-packages install --id br-task-graph
# or
specify preset add --dev speckit-tools/presets/br-task-graph --priority 23
```

## Agent `br` patterns

See `specs/011-speckit-tasks-beads/contracts/br-task-graph-cli.md`. The paths are those of an installed project.

```bash
pwsh .agents/skills/tasks-beads/scripts/Assert-BeadsReady.ps1
br create "…" -t epic -l "speckit:<feature>" --json
br create "…" -t task --parent <epic-id> -d "…" -l "speckit:<feature>" --json
br dep add <issue> <depends-on>
br ready --json
# then render (render-tasks preset)
pwsh .agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1 -FeatureLabel 'speckit:<feature>' -OutFile 'specs/<feature>/tasks.md' -FeatureTitle '…'
```

**Hard locks:** `br` only — never `bd`. Missing beads → CRITICAL phase failure.

The `id` of an entry of `parallel_tasks` in a step card is the `br` id, not the `T001` label.

## Strategy

`strategy: append` on `speckit.tasks` — does not replace core Spec Kit templates. The command is declared under
`provides.templates` with `type: command`; Spec Kit does not read `provides.commands` and does not warn about it.
