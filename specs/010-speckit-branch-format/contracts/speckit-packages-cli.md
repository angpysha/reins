# Contract: `agentic-tool speckit-packages` CLI

**Module**: `src/Agentic.Tool/SpecKitPackages.fs` (planned)  
**Skill**: `core/skills/spec-kit-packages/SKILL.md`

## Commands

```bash
agentic-tool speckit-packages list    [--target DIR] [--file PATH]
agentic-tool speckit-packages install [--target DIR] [--file PATH] [--id ID]
agentic-tool speckit-packages update  [--target DIR] [--file PATH] [--id ID]
```

| Flag | Default | Meaning |
|------|---------|---------|
| `--target` | `.` | Spec Kit project root |
| `--file` | `{pipelineHome}/speckit-tools/packages.yml` | Package list |
| `--id` | (all) | Single package id |

## Behaviors

### list

- Print each entry: id, kind, source, path/catalog summary.
- Exit `0` if file parses; `1` on missing/invalid YAML.

### install / update

- Require Spec Kit initialized in `--target` (`.specify/` present) and `specify` on PATH; else fail with clear message for that run (apply callers may catch/warn).
- Resolve entries (all or `--id`); expand `bundle` via `includes` in order (dedupe).
- Per entry: invoke Spec Kit per [research.md](../research.md) matrix.
- **Never** invoke Spec Kit remove/uninstall.
- **Continue** after entry failure; print per-entry `OK` / `FAIL` lines.
- Exit `0` iff all attempted entries succeeded; else non-zero.

### Merge guarantee

- Do not delete presets/extensions/workflows absent from the YAML.
- Verification MAY compare `specify … list` before/after to assert unlisted ids still present.

## Outputs (normative intent)

```text
PACKAGE: branch-format kind=preset source=local
STATUS: ok
...
SUMMARY: ok=2 failed=1 skipped=0
```

## Forbidden

- Prune/sync-delete of workspace Spec Kit packages
- Silent skip of failed entries without SUMMARY
- Fabricating local paths for community/enterprise entries
