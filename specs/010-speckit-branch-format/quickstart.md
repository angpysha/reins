# Quickstart: Spec Kit Branch Format & Package Install

**Feature**: `010-speckit-branch-format`  
**Purpose**: Validate branch-format (slice A) and packages.yml / agentic-tool (slice B)

## Prerequisites

- `pwsh`, `git`, `specify` CLI
- Pipeline catalog checkout (`AI_PIPELINE_HOME` or repo root)
- Spec Kit–initialized target (this repo or temp)

## A — Branch format (existing)

```powershell
pwsh core/skills/branch-format/scripts/create-branch.ps1 `
  -Type feature -Description "speckit branch format" -Week 33 -DryRun
# Expect: BRANCH_NAME: feature/33-speckit-branch-format

pwsh core/skills/branch-format/scripts/create-branch.ps1 `
  -Type misc -Description x -DryRun
# Expect: non-zero exit
```

```bash
specify preset add --dev "$AI_PIPELINE_HOME/speckit-tools/presets/branch-format"
specify preset resolve spec-template
# Expect composition: core + append branch-format
```

## B — Package list & CLI (after implement)

### 1. List

```bash
# From built/installed agentic-tool
agentic-tool speckit-packages list --target .
# Expect: branch-format listed as local preset; sources visible
```

### 2. Install local (merge)

```bash
# Optionally install an extra extension manually first, note its id
specify extension list

agentic-tool speckit-packages install --target . --id branch-format
specify preset list
# Expect: branch-format present; any pre-existing unlisted packages still present
```

### 3. Batch continue-on-error

```bash
# With packages.yml containing one good local + one bogus community id:
agentic-tool speckit-packages install --target .
# Expect: local ok, bogus fail, SUMMARY failed>=1, exit non-zero; good package still installed
```

### 4. Enterprise (when URL available)

```bash
# Entry with catalog.url in packages.yml
agentic-tool speckit-packages install --target . --id <enterprise-id>
# Expect: catalog registered or reused; package installed; unlisted packages untouched
```

### 5. Apply wiring

```bash
agentic-tool apply --target <project>
# Expect: warn-not-hard-fail if specify missing; when specify present, listed locals (incl. branch-format) attempted; merge-only
```

### 6. Skills

```bash
# After apply/sync
test -f .agents/skills/branch-format/SKILL.md
test -f .agents/skills/spec-kit-packages/SKILL.md
```

## Contracts

- [branch-name.md](./contracts/branch-name.md)
- [branch-format-skill-cli.md](./contracts/branch-format-skill-cli.md)
- [branch-format-preset.md](./contracts/branch-format-preset.md)
- [packages-yml.md](./contracts/packages-yml.md)
- [speckit-packages-cli.md](./contracts/speckit-packages-cli.md)
