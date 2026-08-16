# Implementation Plan: Spec Kit Branch Format & Package Install

**Branch**: `010-speckit-branch-format` | **Date**: 2026-08-16 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/010-speckit-branch-format/spec.md` (clarified 2026-08-15: package list + install/update)

## Summary

Two slices in one feature:

1. **Branch format (largely implemented)** — Append-only Spec Kit preset `branch-format` + always-on `branch-format` skill creating `{type}/{WW}-{slug}` branches.
2. **Package install (remaining)** — Canonical `speckit-tools/packages.yml`, `agentic-tool speckit-packages` (list|install|update) wrapping official Spec Kit CLI for local/`--dev`, community, and enterprise catalogs; merge-only (never prune unlisted workspace packages); continue-on-batch-error; `spec-kit-packages` skill documents the runner.

## Technical Context

**Language/Version**: F# (Agentic.Tool CLI); PowerShell 7+ (branch-format script); YAML (`packages.yml`); Markdown skills/presets

**Primary Dependencies**: Spec Kit `specify` CLI (preset/extension/workflow + catalog commands); existing Apply.fs patterns; YamlDotNet or lightweight YAML parse approach chosen in research

**Storage**: `speckit-tools/packages.yml` (catalog); target `.specify/presets|extensions|…` via Spec Kit (not owned as exclusive inventory)

**Testing**: Manual quickstart; scripted dry-run for branch skill; CLI batch mock/fake specify optional; `dotnet build` for Agentic.Tool

**Target Platform**: macOS / Linux / Windows (pwsh + git + specify)

**Project Type**: Pipeline catalog packaging + Agentic.Tool CLI extension

**Performance Goals**: Local install/update under 3 minutes; list instantaneous; batch continues on errors

**Constraints**: Merge-only sync; wrap Spec Kit only (no parallel package manager); append-only for branch-format preset; no secrets in artifacts

**Scale/Scope**: One YAML list, one CLI module/subcommand, skill docs, wire apply to call list install (or keep best-effort branch-format + optional full list sync)

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven** — `/speckit-plan` updates canonical plan; feature dir vs git branch already clarified in constitution 1.2.1
- [x] **II. Human Review** — No auto-push; package remove not implied by list sync
- [x] **III. Manifest & Packs** — Packages live under `speckit-tools/`; skills via alwaysSkills; no app-stack hardcoding
- [x] **IV. Hub-and-Spoke** — Agents use documented skill → agentic-tool; no specialist fan-out
- [x] **V. Cheapest Safe Lane** — Remaining work = short/fast slice (CLI + YAML + docs); branch-format already shipped
- [x] **DoR** — Clarifications closed; file map below; bundle kind deferred to Spec Kit mapping in research
- [x] **Secrets** — Catalog URLs only; tokens via Spec Kit/GitHub env (never committed)
- [x] **Tracker** — `br` only when beads configured

**Post-design re-check**: Pass. Complexity justified only by wrapping three Spec Kit package families + three sources.

## Project Structure

### Documentation (this feature)

```text
specs/010-speckit-branch-format/
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   ├── branch-name.md
│   ├── branch-format-skill-cli.md
│   ├── branch-format-preset.md
│   ├── packages-yml.md          # NEW
│   └── speckit-packages-cli.md  # NEW
└── tasks.md                     # regenerate via /speckit-tasks
```

### Source Code (repository root)

```text
speckit-tools/
├── packages.yml                 # NEW — canonical used-tools list
└── presets/branch-format/       # DONE (append preset)

core/skills/
├── branch-format/               # DONE
└── spec-kit-packages/           # EXISTS (docs); extend with agentic-tool commands

src/Agentic.Tool/
├── Program.fs                   # register speckit-packages subcommand
├── Apply.fs                     # alwaysSkills + optional list sync on apply
└── SpecKitPackages.fs           # NEW — parse YAML, invoke specify, merge-only batch

docs/install.md                  # document packages.yml + agentic-tool commands
```

**Structure Decision**: Keep branch-format assets as shipped. Add `packages.yml` + `SpecKitPackages.fs` CLI surface. Pack `speckit-tools/**` into the Agentic.Tool package (Content Include) like `core/**`. Apply may call list-driven install when YAML exists, still merge-only / continue-on-error / warn-not-hard-fail.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
|-----------|------------|-------------------------------------|
| Extra CLI module + YAML schema | Spec requires agentic-tool runner + machine-readable list | Skill-only docs cannot enforce merge/batch exit codes |
