# Contract: Preset Set (`br`-first tasks)

**Location**: `speckit-tools/presets/`  
**Install**: via `speckit-tools/packages.yml` + `agentic-tool speckit-packages install`  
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
- **Requires**: beads ready gate
- **Mandates**: per [implement-lifecycle.md](./implement-lifecycle.md)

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

Optional shared scripts may live under `core/skills/…/scripts/` and be referenced by append text.

## `packages.yml` entries (normative intent)

```yaml
  - id: br-task-graph
    kind: preset
    source: local
    path: presets/br-task-graph
  - id: grill-tasks
    kind: preset
    source: local
    path: presets/grill-tasks
  - id: render-tasks
    kind: preset
    source: local
    path: presets/render-tasks
  - id: implement-br-task
    kind: preset
    source: local
    path: presets/implement-br-task
```

## Verification

```bash
agentic-tool speckit-packages install --id br-task-graph
specify preset list
# Inspect composed speckit.tasks / speckit.implement guidance contains append blocks
```
