# Contract: Preset Set (`br`-first tasks)

**Location**: `speckit-tools/presets/`  
**Install**: via `speckit-tools/packages.yml` by `reins install`, `apply`, `update` and `reins speckit-packages install|update`  
**Strategy**: `append` only — never `replace` for core Spec Kit commands

## Presets

### 1. `br-task-graph`

- **Appends**: `speckit.tasks`
- **Requires**: beads ready gate ([beads-ready-gate.md](./beads-ready-gate.md))
- **Mandates**:
  1. Derive proposed tasks from `spec.md` / `plan.md` (+ optional data-model/contracts)
  2. Create/reconcile CanonicalTasks + deps in `br` (idempotent)
  3. Express parallelism via deps + ready semantics (not markdown-only ordering)
  4. Invoke render path before considering tasks phase complete

### 2. `grill-tasks`

- **Appends**: `speckit.tasks` (post-generation section) and/or documents after-tasks prompt
- **Mandates**:
  1. Offer optional grilling after initial graph + render
  2. If parallel-ready batches or cross-story deps exist → warn risk + **recommend** grill
  3. On accept: update `br` first, then re-render `tasks.md`
  4. On decline: note deferred risks; do not fail the phase

### 3. `render-tasks`

- **Appends**: `speckit.tasks` (render section) and/or companion skill command text
- **Requires**: beads ready gate
- **Mandates**: `tasks.md` projection per [tasks-md-projection.md](./tasks-md-projection.md)

### 4. `implement-br-task`

- **Appends**: `speckit.implement`
- **Requires**: beads ready gate (without a card)
- **Mandates**: per [implement-lifecycle.md](./implement-lifecycle.md): with a `reins` card the agent writes nothing to `br`; without one it claims, closes and renders

## Package layout (each preset)

```text
speckit-tools/presets/<id>/
├── preset.yml
├── README.md
├── LICENSE
├── commands/
│   └── speckit.<tasks|implement>.append.md
└── templates/
    └── tasks-addendum.md   # Spec Kit requires ≥1 template (append)
```

Shared scripts live under `core/skills/…/scripts/`. The append text names them by their installed path, `.agents/skills/…/scripts/`.

`preset.yml` declares a command as an entry of `provides.templates` with `type: command`. Spec Kit (0.16.4) reads no other key: commands under `provides.commands` are ignored without a warning, which kept every preset text out of the installed commands until 2026-12-23.

## `packages.yml` entries (normative intent)

Each of the four has `kind: preset`, `source: local`, `path: presets/<id>`, a `priority` and `applies_if: "tracker.type=beads"`. Of the presets that append to one command the one with the higher number comes first, so 23 for `br-task-graph`, 22 for `render-tasks` and 21 for `grill-tasks` give graph, render, grill. The first section says that it wins over the stock text above it.

## Install and repair rules

- `applies_if` does not hold (another tracker, or none): the preset is not installed, and an installed one is removed. `tasks.md` is then written by hand, as in stock Spec Kit.
- An installed preset whose files or priority differ from the catalog is removed and added again. If the add fails, the old one is put back.
- The preset text is in the commands of **every** installed integration, not only the active one. A host that lacks a text gets its commands written again (`specify integration use`), without a change to the presets. The active integration stays active; when a run ends before it is set back, the next run does it and says so.
- **What `specify` 0.16.4 changes without a word**: `integration use` writes again, for that host, the core commands a preset extends and the commands of the user's presets and extensions (those of extensions for Claude Code; not for Copilot), and sets its stock scripts to mode 0644. `preset add|remove` writes the affected commands again and replaces the preset's folder. `extension add --force` replaces the extension's folder and writes `.specify/extensions.yml` again.
- **Backup**: before the first such call the `speckit*` command files of every host folder (found by folder, not by Spec Kit's records), `.specify/scripts`, `.specify/templates`, `.specify/extensions.yml` and `.specify/presets/<id>` are copied; before a call with `extension … --force` `.specify/extensions/<id>` too. Afterwards `.agents/.backup/<time>/speckit/<path in the project>` holds only what changed or went away and was not Spec Kit's stock text by its own readable records (a preset or extension is kept whole), and the command says how many files and where. No copy, no call. `reins` never deletes such a backup.
- `.sh` files below `.specify/scripts` with a `#!` line and no execute bit get it back, also when an earlier version lost it (not on Windows).
- A preset the user disabled stays disabled, and a preset that is not on the list is not touched.
- **A text the user hides**: an enabled preset with `strategy: replace` that goes before ours, or `.specify/templates/overrides/<command>.md`, replaces the whole command. That is the user's choice: nothing is rewritten, `update` and `verify` (WARN) name the preset or file and what can be done.
- A run with nothing to change writes and copies nothing, also when a gap is left: gaps that writing again did not close are written again only after a command file, the presets or `specify` changed.
- `_code_agent/speckit-sync.json` exists only while something is unfinished: an interrupted copy, a switch that was not set back, gaps that could not be closed.
- `reins verify`, check `speckit-presets`: a missing, old or misplaced text is a FAIL for the presets with `applies_if`, a WARN for the others. A disabled preset with `applies_if` is a FAIL too; its text can stay in the commands until they are written again.
- Spec Kit's scripts need PyYAML as soon as one preset is installed: `core/tools.yml`, tool `python-yaml`. Only the scripts that read a template do (`create-new-feature`, `setup-plan`, `setup-tasks`, `check-prerequisites --template`), so it is required for the roles requirements, design and planning, and optional for the others.

## Verification

```bash
reins speckit-packages install --id br-task-graph
reins verify   # PASS speckit-presets
```
