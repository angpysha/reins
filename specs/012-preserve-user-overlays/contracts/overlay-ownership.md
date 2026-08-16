# Contract: Overlay ownership

**Feature**: `012-preserve-user-overlays`  
**Consumers**: `OverlayPreserve.fs`, `Apply.fs`, sync docs

## Package-owned

Built at apply time from:

1. Core always-on skill directory names (existing `alwaysSkills` list)
2. Skill directories under each applied pack’s `packs/<name>/skills/`
3. Agent names enabled in `.agents/pipeline.recommendation.json` (and always written core agents)
4. Rule basenames copied from `core/rules` and applied pack/feature rules

Names compared with ordinal ignore-case.

## User-created

| Kind | Detection roots | Rule |
|------|-----------------|------|
| skill | `.agents/skills/*`, `.cursor/skills/*`, `.claude/skills/*`, `.windsurf/skills/*` | Dir not in owned skills **or** contains `.hand-added` |
| agent | `.agents/agents/*.md`, host `agents/*.md` | Stem not in owned agents **or** `.hand-added` marker next to file **or** collision preserve |
| rule | `.agents/rules/*`, host `rules/*` | Basename not in owned rules **or** `.hand-added` |
| hook | `.cursor/hooks.json`, `.cursor/hooks/**` (and Claude/Windsurf analogues if present) | Present and not catalog-owned (catalog-owned hooks empty in v1) |

Exclude: `.agents/archive/**`, skill dirs named `available` if used as stock exclude, stash dir `.agents/.overlay-stash/**`.

## Collision

User artifact whose `name` is in the package-owned set for that kind. Default resolution: **keep user** when preserve mode is on.
