# Contract: Extension Manifest (`design-context`)

**Source**: `speckit-tools/extensions/design-context/`
**Install**: `specify extension add --dev <path>` or `agentic-tool speckit-packages install --id design-context`
**Id**: `design-context`

## Layout

```text
speckit-tools/extensions/design-context/
├── extension.yml
├── README.md
├── LICENSE
└── commands/
    ├── scan.md
    └── critique.md
```

## `extension.yml` (normative intent)

```yaml
schema_version: "1.0"

extension:
  id: "design-context"
  name: "Design Context"
  version: "1.0.0"
  description: "Scan plan vs architecture; ADRs/RFCs; readonly critique before tasks"
  author: "ai-dev-pipeline"
  repository: "https://github.com/petrovskyitools/ai-dev-pipeline"
  license: "MIT"

requires:
  speckit_version: ">=0.8.5"

provides:
  commands:
    - name: "speckit.design-context.scan"
      file: "commands/scan.md"
      description: "Scan architecture and record ADRs/RFCs/task-split hints"
    - name: "speckit.design-context.critique"
      file: "commands/critique.md"
      description: "Readonly sufficiency check; recommend scan if the plan is thin"

hooks:
  after_plan:
    command: "speckit.design-context.critique"
    optional: true
    prompt: "Check whether architecture/decisions are sufficient after plan? (readonly; may recommend scan)"
    description: "Readonly critique after plan"
  before_tasks:
    command: "speckit.design-context.critique"
    optional: true
    prompt: "Before tasks, check architecture/ADRs. If insufficient, run /speckit.design-context.scan first (do not start other agents)."
    description: "Readonly critique before tasks"

tags:
  - "architecture"
  - "adr"
  - "plan"
  - "tasks"
```

## Rules

- Command names MUST match `speckit.design-context.{scan|critique}`.
- Hooks MUST be optional (`optional: true`).
- Hooks MUST point at **critique**, not scan.
- MIT LICENSE aligned with other `speckit-tools` packages.

## `packages.yml`

```yaml
  - id: design-context
    kind: extension
    source: local
    path: extensions/design-context
```

## Verification

```bash
agentic-tool speckit-packages install --id design-context
specify extension list
```
