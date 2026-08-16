# Quickstart: Preserve User Overlays

**Feature**: `012-preserve-user-overlays`  
**Date**: 2026-08-16

Validate detect → ask (default save) → apply → sync without losing user skills, agents, or hooks.

## Prerequisites

- Built `agentic-tool` from this repo (`dotnet` tool / `AI_PIPELINE_HOME` set)
- A throwaway target project that already has `.agents/pipeline.recommendation.json` (or copy from a known good client)
- PowerShell 7+ for sync

## 1. Seed user overlays

In the target:

```bash
# User-only skill (not in catalog)
mkdir -p .agents/skills/my-local-skill
echo '# local' > .agents/skills/my-local-skill/SKILL.md
# optional marker
touch .agents/skills/my-local-skill/.hand-added

# Custom agent
echo '# My Helper' > .agents/agents/my-helper.md

# Host-only skill (reproduces sync wipe bug)
mkdir -p .cursor/skills/host-only-skill
echo '# host only' > .cursor/skills/host-only-skill/SKILL.md

# Hooks
echo '{}' > .cursor/hooks.json
```

Record checksums:

```bash
shasum .agents/skills/my-local-skill/SKILL.md \
       .agents/agents/my-helper.md \
       .cursor/skills/host-only-skill/SKILL.md \
       .cursor/hooks.json
```

## 2. Apply with default preserve

```bash
agentic-tool apply --target .
# TTY: accept default Y when prompted
# Non-TTY: omit prompt; still preserve
```

Expect:

- Prompt lists skills/agents/hooks per [preserve-cli.md](./contracts/preserve-cli.md)
- Checksums for seeded files **unchanged**
- Package-owned skills/agents still refresh (spot-check one catalog skill mtime/content changed)

## 3. Sync must not wipe host-only

```bash
agentic-tool sync --target . --host cursor
shasum .cursor/skills/host-only-skill/SKILL.md .cursor/hooks.json
```

Expect host-only skill and hooks.json still present with same hashes ([sync-host-preserve.md](./contracts/sync-host-preserve.md)).

## 4. Explicit discard

Re-seed a disposable user skill, then:

```bash
agentic-tool apply --target . --discard-user
```

Expect collision/user handling per discard semantics; catalog-owned paths update; confirm operator intentionally opted out (document observed behavior for user-only dirs in test notes).

## 5. Collision keep-user

Create `.agents/skills/<an-always-skill>/` with `.hand-added` and divergent `SKILL.md`, run apply **without** `--force` / with preserve default:

Expect user content kept (or clear conflict message consistent with [overlay-ownership.md](./contracts/overlay-ownership.md)); never silent catalog overwrite.

## Pass criteria

Matches SC-001–SC-005: default preserve keeps user artifacts; list visible before write; discard opt-in; non-interactive safe; catalog still updates owned paths.
