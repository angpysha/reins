# Research: Spec Kit Design-Context Extension

**Feature**: `013-speckit-design-context`
**Date**: 2026-08-16

## Decision 1: Extension, not preset

**Decision**: Ship a Spec Kit **extension** (`design-context`) with its own commands and
lifecycle hooks. Do **not** add another append-only preset.

**Rationale**: 011 chose presets because it only needed to append `speckit.tasks` /
`speckit.implement`. This feature needs a **new** slash command and `after_plan` /
`before_tasks` hooks. Presets compose templates/commands with replace/prepend/append/wrap;
they cannot register a `speckit.{ext}.{cmd}` command or hook table. Official model:
[extension.yml hooks](https://github.com/github/spec-kit/blob/main/extensions/EXTENSION-API-REFERENCE.md).

**Alternatives considered**: (a) Preset that appends a paragraph to `speckit.plan` — no
manual command, no before-tasks check. (b) Pipeline skill only — host-specific, no Spec Kit
hooks. Rejected: user asked for an extension that is a hook **and** a manual command.

## Decision 2: Two commands — scan vs critique

**Decision**:

| Command | Writes | Role |
|---------|--------|------|
| `speckit.design-context.scan` | Design docs only | Maximum architecture scan; ADRs/RFCs; task-split hints |
| `speckit.design-context.critique` | Nothing | Readonly sufficiency critic; recommend scan / grill |

**Rationale**: User required a readonly critic that only proposes, and a scan that produces
development information. Mixing them would either mutate during a "check" or skip writing
ADRs. Hooks point at **critique** so after-plan/before-tasks never silently rewrite docs.

**Alternatives considered**: Single command with `--readonly`. Rejected: Spec Kit hooks bind
a command name, not flags; agents would still "helpfully" write files.

## Decision 3: Optional hooks only

**Decision**: `after_plan` and `before_tasks` hooks are `optional: true`. Declining MUST NOT
fail the phase. Critique **recommends** scan when insufficient.

**Rationale**: Matches 011 grill-tasks (recommend, skippable) and constitution Principle II
(agents propose, humans dispose). User said "called manually or by recommendation".

**Alternatives considered**: Mandatory `optional: false` after_plan. Rejected: would auto-run
critique in every plan and surprise operators on micro/spike lanes.

## Decision 4: Artifact locations

**Decision**:

| Artifact | Location | Authority |
|----------|----------|-----------|
| Design-context pack | `specs/NNN-slug/design-context.md` | Supplement; tasks MUST read it |
| ADRs | `docs/adr/NNNN-slug.md` (domain-modeling) | Supplement; link from pack + `plan.md` |
| RFCs | `specs/NNN-slug/rfcs/NNNN-slug.md` | Feature-scoped proposals/decisions |
| Critique | Chat/stdout only | Ephemeral; not a source of truth |
| `plan.md` | Spec Kit canonical | Pack/ADRs/RFCs MUST NOT contradict it |

**Rationale**: Constitution I: Spec Kit artifacts are canonical; SDLC docs supplement.
Domain-modeling already owns `docs/adr/` with three-criteria gate. Feature RFCs stay next to
the spec so they do not pollute repo-wide ADRs for reversible/review-needed forks.

**Alternatives considered**: All docs under `_code_agent/{session}/`. Rejected: tasks agents
in later chats would miss them unless published. Session copies remain allowed in SPEC-KIT
DEGRADED mode.

## Decision 5: Sufficiency heuristic

**Decision**: Critique reports **insufficient** if **any** of:

1. `plan.md` missing
2. `design-context.md` missing
3. `plan.md` contains `NEEDS CLARIFICATION`
4. Pack lists open blockers not marked deferred-by-operator
5. Plan describes an irreversible fork (language such as "we chose X instead of Y") with no
   linked ADR/RFC

Helper script prints a parseable `STATUS: sufficient|insufficient` block; **always exit 0**
so the hook cannot fail the phase.

**Rationale**: Agents need a cheap mechanical check before invoking architect/tasks.
Heuristic is conservative (false insufficient → recommend scan) rather than false sufficient.

## Decision 6: Subagents

**Decision**: Scan MAY spawn **architect** and **team-lead** via the host Task tool as
readonly reviewers. Scan command is the hub. Max two specialist reviews per scan unless the
human asks for more. If Task is unavailable, continue solo with a degraded note.

**Rationale**: User asked to use subagents defined here. Constitution IV forbids specialist
fan-out. Architect already owns SDD/ADR; team-lead already owns parallel tracks / file
ownership.

## Decision 7: Grill

**Decision**: Reuse **grilling** + **grill-with-docs** + **domain-modeling**. Recommend grill
when (a) irreversible forks lack ADRs or (b) task-split seams are ambiguous. Code-search
first. Write decisions immediately to ADR/RFC/pack, not only chat.

**Rationale**: Same discipline as Phase 5 design grilling; do not fork a new interview skill.

## Decision 8: Packaging

**Decision**: Source at `speckit-tools/extensions/design-context/`. `packages.yml` entry
`kind: extension`, `source: local`, `path: extensions/design-context`. Skill at
`core/skills/design-context/` added to `alwaysSkills`. Install via existing
`agentic-tool speckit-packages` (`specify extension add --dev`).

**Rationale**: 010 already supports `kind: extension` in the installer. No new Agentic.Tool
subcommand.

## Decision 9: No tasks.md / br writes

**Decision**: Out of scope. 011 presets own the beads graph. This extension only **feeds**
`/speckit.tasks` with split hints.

## Prior art retained

- Spec Kit extension manifest: `schema_version: "1.0"`, command names `speckit.{id}.{cmd}`
- Domain-modeling ADR format and three-criteria gate
- Grill-with-docs: Spec Kit canonical, CONTEXT.md glossary only, ADRs supplement
- Hub-and-spoke: coordinator.md / constitution IV
