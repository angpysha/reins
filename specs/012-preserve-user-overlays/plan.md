# Implementation Plan: Preserve User Overlays on Tool Update

**Branch**: `fix/33-preserve-user-overlays` (Spec Kit dir: `012-preserve-user-overlays`) | **Date**: 2026-08-16 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/012-preserve-user-overlays/spec.md`

## Summary

Fix catalog refresh wiping hand-authored agent artifacts. Before `apply` (and across the
full `apply` → `sync` path), detect **user-created** skills, agents, hooks, and related
overlays that are not package-owned; list them; ask whether to save (**default: yes**);
stash and restore so catalog updates land without destroying local work. Non-interactive
runs use the same default preserve. Extend ownership beyond today’s skills-only
`.hand-added` checks, and stop host `Copy-Tree` from deleting host-only user trees.

## Technical Context

**Language/Version**: F# (net10.0) Agentic.Tool; PowerShell 7+ (`sync-to-host.ps1`, `PipelineScripts.ps1`)

**Primary Dependencies**: Existing `Agentic.Tool.Apply` / `Program` / `HostProject`; catalog under `AI_PIPELINE_HOME`; no new NuGet packages expected

**Storage**: Ephemeral stash under target (e.g. `.agents/.overlay-stash/<run-id>/`) during refresh; optional `.hand-added` / ownership markers; no DB

**Testing**: `dotnet` build of Agentic.Tool; manual/fixture quickstart scenarios (temp target repo); scripted assert of pre/post file hashes; verify help text / flags

**Target Platform**: macOS / Linux / Windows (same as agentic-tool today)

**Project Type**: CLI tool + host sync scripts (pipeline catalog product)

**Performance Goals**: Detect + stash + restore of typical ≤50 user artifacts &lt; 5s wall time on local disk; interactive prompt only when TTY and artifacts found

**Constraints**: Default preserve (FR-004/009); never silent wipe; `--force` / explicit discard opt-in only; constitution: no secrets in artifacts; cheapest safe lane (`fix` / short)

**Scale/Scope**: One primary apply pipeline change + sync tree preserve + docs/help; skills + agents + hooks (+ rules if overwrite path applies); Spec Kit `.specify/` packages out of scope unless they overwrite the same paths

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven** — `/speckit-plan` produces canonical plan + design under `specs/012-…`
- [x] **II. Human Review** — Interactive preserve ask when TTY; no auto-commit/push
- [x] **III. Manifest & Packs** — Ownership derived from catalog/packs/recommendation; no app-stack hardcoding
- [x] **IV. Hub-and-Spoke** — CLI/script behavior only; no specialist fan-out
- [x] **V. Cheapest Safe Lane** — Focused fix in existing Apply + sync (short/fast); no new service
- [x] **DoR** — Spec acceptance + edge cases; file map in this plan; open design choices resolved in research
- [x] **Secrets** — Stash must not log secret file contents; no secrets in plan/contracts
- [x] **Tracker** — Use **`br` only** when beads tracking is used for implementation tasks

**Post-design re-check**: Pass. Complexity table notes unified overlay module vs ad-hoc patches.

## Project Structure

### Documentation (this feature)

```text
specs/012-preserve-user-overlays/
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   ├── overlay-ownership.md
│   ├── preserve-cli.md
│   ├── stash-restore.md
│   └── sync-host-preserve.md
└── tasks.md                # via /speckit-tasks (not this command)
```

### Source Code (repository root)

```text
src/Agentic.Tool/
├── OverlayPreserve.fs      # NEW: detect, prompt, stash, restore, ownership sets
├── Apply.fs                # wire preserve around extractAssets / agent+rule copies
├── Program.fs              # flags: --preserve-user / --discard-user; help text
├── HostProject.fs          # only if install projects wipe host-only overlays
└── Agentic.Tool.fsproj     # compile OverlayPreserve.fs before Apply.fs

scripts/
├── sync-to-host.ps1        # preserve host-only user artifacts across Copy-Tree
└── lib/PipelineScripts.ps1 # Copy-Tree merge/preserve mode (no blind wipe of extras)

docs/
├── install.md              # refresh section: detect → ask → default save
└── reference/agentic-tool-spec.md  # ownership + CLI contract pointer

tests/ or fixtures/         # optional temp-target scripts under specs/.../quickstart
```

**Structure Decision**: Keep logic in Agentic.Tool (canonical `.agents/` apply) plus sync script
changes so host projections cannot delete user-only skills/agents/hooks. New
`OverlayPreserve.fs` owns detection/stash/prompt; `Apply.fs` stops unconditional agent/rule
overwrites for user-owned items.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
|-----------|------------|-------------------------------------|
| Apply + sync both change | Spec FR-010: wipe also happens in host `Copy-Tree` | Apply-only leaves `.cursor` host-only skills deleted on sync |
| Dedicated OverlayPreserve module | Shared ownership for skills/agents/hooks/rules | Duplicating HashSet logic in Apply + scripts drifts |
