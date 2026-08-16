# Design-context pack

**Feature**: `specs/013-speckit-design-context`  
**Status**: `complete`  
**Canonical plan**: [plan.md](./plan.md) · **Spec**: [spec.md](./spec.md)

This pack **supplements** Spec Kit artifacts. If it disagrees with `plan.md`, fix the pack
or update the plan via `/speckit.plan` — never fork architecture here.

## Architecture map

- Spec Kit package source: `speckit-tools/extensions/design-context/` (`extension.yml`, `commands/scan.md`, `commands/critique.md`)
- Always-on skill: `core/skills/design-context/` (protocol, templates, `scripts/Test-PlanSufficiency.ps1`)
- Catalog: `speckit-tools/packages.yml` entry `kind: extension`
- Apply projection: `src/Agentic.Tool/Apply.fs` `alwaysSkills` includes `design-context`
- Installer already supports extensions: `src/Agentic.Tool/SpecKitPackages.fs` (`specify extension add --dev`)
- ADR format reused: `core/skills/domain-modeling/ADR-FORMAT.md` (not forked)
- Grill reused: `core/skills/grilling/SKILL.md`, `core/skills/grill-with-docs/SKILL.md`
- Subagents: `core/agents/architect.md`, `core/agents/team-lead.md` (readonly reviewers; this command is hub)

## Decision index

| Doc | Intent | Link |
|-----|--------|------|
| ADR-0001 | Extension, not preset | [docs/adr/0001-speckit-extension-not-preset.md](../../docs/adr/0001-speckit-extension-not-preset.md) |
| RFC-0001 | Hooks target critique, not scan | [rfcs/0001-critique-is-hook-target.md](./rfcs/0001-critique-is-hook-target.md) |

## Task-split hints

| Group | Files | Notes |
|-------|-------|-------|
| A | `speckit-tools/extensions/design-context/**` | Extension manifest + commands |
| B | `core/skills/design-context/**` | Skill, templates, helper |
| C | `speckit-tools/packages.yml`, `src/Agentic.Tool/Apply.fs` | Catalog + alwaysSkills |
| D | `core/skills/spec-kit/SKILL.md`, `docs/install.md`, `docs/agent-workflow.md`, `specs/README.md` | Pointers |

**Contended files** (must stay sequential — do not parallelize):

- `speckit-tools/packages.yml` (single catalog)
- `src/Agentic.Tool/Apply.fs` (`alwaysSkills` list)
- `core/skills/spec-kit/SKILL.md` (command table)

## Subagent findings

- **architect**: `not-run` (this feature is packaging/guidance; plan already records extension vs preset)
- **team-lead**: `not-run` (split hints above match the 013 tasks.md file groups)

## Open blockers

- none
