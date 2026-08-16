# Contract: Branch Format Spec Kit Preset

**Source**: `speckit-tools/presets/branch-format/`  
**Install**: `specify preset add --dev <path-to-branch-format>`  
**Id**: `branch-format`

## Package layout

```text
speckit-tools/presets/branch-format/
├── preset.yml
├── README.md
├── LICENSE
├── commands/
│   └── speckit.specify.append.md
└── templates/
    └── spec-addendum.md
```

## `preset.yml` (normative intent)

```yaml
schema_version: "1.0"
preset:
  id: "branch-format"
  name: "Branch Format"
  version: "1.0.0"
  description: "Append mandatory week-based git branch naming via branch-format skill"
  author: "ai-dev-pipeline"
  license: "MIT"
requires:
  speckit_version: ">=0.8.5"
provides:
  templates:
    - type: "template"
      name: "spec-template"
      file: "templates/spec-addendum.md"
      description: "Append branch-format guidance to feature specs"
      strategy: "append"
  commands:
    - type: "command"
      name: "speckit.specify"
      file: "commands/speckit.specify.append.md"
      description: "Mandate branch-format skill for git branches"
      strategy: "append"
tags:
  - "branch"
  - "git"
  - "workflow"
```

**MUST**: `strategy: "append"` — never `replace` for these entries.

## Append content requirements

`commands/speckit.specify.append.md` MUST instruct agents to:

1. Use the **branch-format** skill (mandatory) when creating/switching the feature git branch.
2. Use format `{type}/{week}-{slug}` per [branch-name.md](./branch-name.md).
3. Take type/description from context or ask the user.
4. Keep Spec Kit feature directory naming independent of the git branch name.
5. Point to the skill path / CLI contract (relative catalog or installed skill path).

`templates/spec-addendum.md` MUST briefly restate the same branch rules for generated specs.
## Verification

```bash
specify preset add --dev speckit-tools/presets/branch-format
specify preset list
# Inspect installed command composition / agent command file contains append mandate
specify preset remove branch-format
```

After remove, core specify guidance MUST no longer include the mandate block.
