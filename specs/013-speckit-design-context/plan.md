# Implementation Plan: Spec Kit Design-Context Extension

**Branch**: `feature/33-speckit-design-context` (Spec Kit dir: `013-speckit-design-context`) | **Date**: 2026-08-16 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/013-speckit-design-context/spec.md` (clarified: one extension, scan vs readonly critique, optional hooks, ADRs/RFCs close questions)

## Summary

Ship a Spec Kit **extension** `design-context` plus an always-on pipeline skill that:

1. Provides `/speckit.design-context.scan` — maximum architecture scan; writes design-context pack, ADRs, RFCs, task-split hints; no application source edits
2. Provides `/speckit.design-context.critique` — readonly sufficiency critic; recommends scan/grill; **no repo writes**
3. Registers **optional** `after_plan` and `before_tasks` hooks pointing at critique
4. Uses architect / team-lead as optional readonly subagents; grills via existing skills when questions cannot be answered from code

Register the extension in `packages.yml`. Add `design-context` to `alwaysSkills`.

## Technical Context

**Language/Version**: Markdown Spec Kit extension; PowerShell 7+ sufficiency helper; no new Agentic.Tool module

**Primary Dependencies**: Spec Kit `specify extension add --dev`; existing `agentic-tool speckit-packages`; domain-modeling, grilling, grill-with-docs, code-search skills; architect + team-lead agent defs

**Storage**: `specs/*/design-context.md`, `specs/*/rfcs/`, `docs/adr/`; critique is stdout-only

**Testing**: Manual quickstart; helper self-check of STATUS block; install via `--dev`; confirm hooks optional; critique diff empty

**Target Platform**: macOS / Linux / Windows (pwsh + specify)

**Project Type**: Spec Kit packaging (extension) + agent guidance + small script

**Performance Goals**: Sufficiency helper &lt; 2s; scan is one agent session (SC-004)

**Constraints**: Critique never writes files; scan never writes application source / `tasks.md` / beads; hooks optional; hub-and-spoke; `plan.md` remains canonical

**Scale/Scope**: 1 extension, 2 commands, 1 skill, 1 helper script, packages.yml + alwaysSkills + docs pointers

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven** — `/speckit-plan` fills canonical plan under `specs/013-…`; pack/ADRs/RFCs supplement `plan.md`
- [x] **II. Human Review** — Optional hooks; critique proposes; no auto-commit/push; deferred questions stay blockers
- [x] **III. Manifest & Packs** — Extension under `speckit-tools/`; install via existing packages runner; skill always-on
- [x] **IV. Hub-and-Spoke** — Scan command is hub; architect/team-lead readonly; no specialist fan-out
- [x] **V. Cheapest Safe Lane** — Markdown + one script (short/fast); no new tool module
- [x] **DoR** — Clarifications closed; contracts define commands, hooks, pack, critique
- [x] **Secrets** — No secrets in extension/docs
- [x] **Tracker** — Does not write `br`; tasks-beads remains owner of the graph

**Post-design re-check**: Pass. Complexity table records two commands (required by readonly critic) vs one mega-command.

## Project Structure

### Documentation (this feature)

```text
specs/013-speckit-design-context/
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   ├── extension-manifest.md
│   ├── scan-command.md
│   ├── critique-command.md
│   ├── design-context-pack.md
│   └── sufficiency-cli.md
└── tasks.md
```

### Source Code (repository root)

```text
speckit-tools/
├── packages.yml                          # add design-context extension
└── extensions/
    └── design-context/
        ├── extension.yml
        ├── README.md
        ├── LICENSE
        └── commands/
            ├── scan.md
            └── critique.md

core/skills/
└── design-context/
    ├── SKILL.md
    ├── templates/
    │   ├── design-context.md
    │   └── rfc.md
    └── scripts/
        └── Test-PlanSufficiency.ps1

src/Agentic.Tool/Apply.fs                 # alwaysSkills += design-context
docs/                                     # install + spec-kit skill pointers
```

**Structure Decision**: Follow branch-format / tasks-beads packaging: catalog source in `speckit-tools/`, always-on skill in `core/skills/`, install via `packages.yml`. Use a Spec Kit **extension** (not preset) because this feature owns new commands and hooks.

## Design-context supplements

- Pack: [design-context.md](./design-context.md)
- ADR: [docs/adr/0001-speckit-extension-not-preset.md](../../docs/adr/0001-speckit-extension-not-preset.md)
- RFC: [rfcs/0001-critique-is-hook-target.md](./rfcs/0001-critique-is-hook-target.md)

## Complexity Tracking

| Violation | Why needed | Simpler alternative rejected |
|-----------|------------|------------------------------|
| Two commands instead of one | Critique must be readonly; hooks bind a command name | `--readonly` flag — agents would still write files |
| Optional third-party critic mention | User asked to allow another critic extension via hook | Depend on unpublished community critic — not available |
