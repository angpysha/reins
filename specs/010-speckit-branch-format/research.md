# Research: Spec Kit Branch Format & Package Install

**Feature**: `010-speckit-branch-format`  
**Date**: 2026-08-16 (re-plan after clarify)

## Decision 1: Slice status — branch-format vs packages

**Decision**: Treat branch-format preset/skill/alwaysSkills/apply best-effort as **done** (prior implement). Remaining design/implement focuses on `packages.yml` + `agentic-tool speckit-packages` + skill/docs wiring; refactor apply to prefer list-driven install when YAML exists.

**Rationale**: Avoid rework of append preset; clarifications expanded scope after MVP.

**Alternatives considered**: Rewrite entire feature from scratch — rejected.

## Decision 2: `packages.yml` schema (canonical)

**Decision**: YAML at `speckit-tools/packages.yml`:

```yaml
version: 1
packages:
  - id: branch-format
    kind: preset
    source: local
    path: presets/branch-format   # relative to speckit-tools/
  - id: example-ext
    kind: extension
    source: community
  - id: org-preset
    kind: preset
    source: enterprise
    catalog:
      name: my-org
      url: https://example.com/spec-kit/presets-catalog.json
      install_allowed: true
```

**Rationale**: Matches clarify (YAML, three sources); paths relative to `speckit-tools/` for portability; enterprise embeds catalog registration metadata.

**Alternatives considered**: JSON — rejected (clarify A). Absolute-only paths — rejected (breaks catalog home).

## Decision 3: Kind enum mapping (“bundle”)

**Decision**: v1 kinds: `preset` | `extension` | `workflow`. Treat **bundle** as an optional kind that expands to a documented ordered list of child package ids in YAML (`bundle_of: [...]`) OR map bundle → `workflow` when Spec Kit has no bundle primitive. Default: support `preset|extension|workflow`; if `kind: bundle` appears, require `includes: [id…]` and install children in order (still merge-only).

**Rationale**: Spec Kit docs expose presets, extensions, workflows—not a first-class “bundle”. Spec allows finalizing at implement time.

**Alternatives considered**: Ignore bundle entirely — weaker vs FR-013. Fake parallel bundle format — rejected.

## Decision 4: CLI surface

**Decision**:

```text
agentic-tool speckit-packages list [--target DIR] [--file path]
agentic-tool speckit-packages install [--target DIR] [--id ID] [--file path]
agentic-tool speckit-packages update [--target DIR] [--id ID] [--file path]
```

- Default `--file`: `{pipelineHome}/speckit-tools/packages.yml`
- Default `--target`: `.`
- `install` / `update` without `--id` → all entries; with `--id` → one
- Never call `specify … remove` from these commands
- Exit 0 only if all attempted entries succeeded; else non-zero after continuing

**Rationale**: Clarify option C; mirrors apply/workflow patterns.

**Alternatives considered**: Skill-script only — rejected. specify-only without list driver — rejected.

## Decision 5: Specify invocation matrix

**Decision**:

| kind \ source | local | community | enterprise |
|---------------|-------|-----------|------------|
| preset | `specify preset add --dev <abs-path>` | `specify preset add <id>` | ensure catalog → `specify preset add <id>` |
| extension | `specify extension add --dev <abs-path>` | `specify extension add <id>` | ensure catalog → `specify extension add <id>` |
| workflow | `specify workflow add` / `--dev` if available | `specify workflow add <id>` | catalog add then add |

Enterprise ensure: `specify <kind> catalog add <url> --name <name> --install-allowed` when not already listed (idempotent best-effort). Also honor env `SPECKIT_CATALOG_URL` / `SPECKIT_PRESET_CATALOG_URL` when set by operator (document; do not overwrite secrets).

**Update**: Same commands with Spec Kit force/re-add flags when available (`--force` on extension add); otherwise remove is **forbidden**—re-add/refresh only via Spec Kit-supported upgrade paths; if Spec Kit lacks update, document `install` as idempotent refresh attempt and report Spec Kit’s result.

**Rationale**: Official Spec Kit CLI only.

## Decision 6: Merge-only & apply integration

**Decision**: `speckit-packages install|update` never enumerates workspace packages to delete. Apply calls list install for local entries (or full list) as best-effort: warn on failures, do not hard-fail apply (existing pattern). Replace one-off `installBranchFormatPreset` with list-driven install when `packages.yml` contains `branch-format`, keeping fallback copy if specify missing.

**Rationale**: FR-022/023; apply must stay resilient.

## Decision 7: YAML parsing in F#

**Decision**: Parse `packages.yml` by invoking **Python 3** + PyYAML (or `yaml` stdlib alternative) from Agentic.Tool—Spec Kit already requires Python 3.11+. Avoid adding YamlDotNet unless Python is unavailable then fail with a clear message.

**Rationale**: Agentic.Tool currently has no YAML package (`ToonEncoder` only); Python is already a Spec Kit prerequisite.

**Alternatives considered**: YamlDotNet NuGet — acceptable fallback if Python policy changes. Hand-rolled YAML — rejected for nested `catalog` blocks.

## Decision 8: alwaysSkills

**Decision**: Add `spec-kit-packages` to `alwaysSkills` alongside `branch-format`.

**Rationale**: FR-020; all lanes.

## Prior research retained (branch-format)

- Append on `speckit.specify` command + `spec-template` addendum (Spec Kit requires ≥1 template).
- ISO week zero-padded; types feature|fix|chore|docs|refactor|test|spike.
- PowerShell `create-branch.ps1` primary.
- Spec dir independent of git branch.
