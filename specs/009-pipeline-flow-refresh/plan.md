# Implementation Plan: Pipeline Flow Refresh

**Branch**: `009-pipeline-flow-refresh` | **Date**: 2026-08-07 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/009-pipeline-flow-refresh/spec.md`

## Summary

Refresh the universal pipeline so discovery drops legacy-discovery, catalog refresh **preserves
hand-added skills**, the session UI becomes a **multi-workspace dashboard** (global
registry + Spec Kit readiness + lane workflow run resume), and SDLC **lanes run as five
separate Spec Kit workflow packages** (big bang) started by the coordinator after human
lane confirm—with no double `/speckit.*` dispatch and durable session↔run twins.

## Technical Context

**Language/Version**: F# (.NET) for `Agentic.Tool`; PowerShell Core for
`session-ui`/`dashboard`, `verify-pipeline`, `sync-to-host`; Spec Kit workflow YAML;
Markdown skills/agents/docs

**Primary Dependencies**: Existing `Apply.fs` / `Program.fs` / `Checkpoint.fs`;
`scripts/session-ui.ps1`; Spec Kit CLI (`specify workflow`, `specify init`); codesearch
MCP path already used by install

**Storage**: File-backed — `~/.agentic-pipeline/workspace-registry.json`; target
`pipeline.manifest.json`, `.agents/`, `_code_agent/{session}/state.json`,
`.specify/workflows/{pipeline-*}/`, `.specify/workflows/runs/{run_id}/`

**Testing**: Temp-dir install→apply→verify fixtures (skill preserve + collision);
dashboard smoke (registry + soft-fail); `specify workflow run/resume` dry runs for each
`pipeline-*`; verify messages for Spec Kit CLI/init; doc grep for zero live legacy-discovery
instructions

**Target Platform**: Developer workstations (macOS/Linux/Windows); Cursor (primary host)

**Project Type**: CLI catalog tool + local dashboard + Spec Kit workflow packages +
markdown playbooks

**Performance Goals**: Dashboard list of tens of workspaces loads in seconds (live
reads, soft-fail per row); apply/verify remain seconds-scale; no new network services

**Constraints**: Offline-capable hub; no secrets in registry/session UI; constitution
hub-and-spoke; workflow shell steps = fixed commands only; big-bang five workflows;
human lane confirm before any `workflow run`

**Scale/Scope**: One feature delivery covering: legacy-discovery removal, apply preserve,
dashboard hub+tool command, five lane workflows, Spec Kit init/verify, orchestrator
wiring, docs. Implement tasks may be ordered; **release cutover** ships all five
workflows together.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven** — `/speckit-plan` for 009; lane workflows encode Spec Kit
      commands as canonical phase runners; analyze/checklist remain pre-gate
- [x] **II. Human Review** — Lane confirm before workflow start; Spec Kit `gate`
      steps + pipeline gates; resume requires explicit verdict
- [x] **III. Manifest & Packs** — Pack/catalog membership defines package-owned
      skills; no hardcoded stack build commands in core
- [x] **IV. Hub-and-Spoke** — Coordinator starts/resumes workflows and dispatches
      specialists only for non-command work; no Spec Kit `fan-out` of peer agents
- [x] **V. Cheapest Safe Lane** — Human still confirms lane id; workflows do not
      auto-select lane; five packages map 1:1 to existing lanes
- [x] **DoR** — Spec ACs, edge cases, research decisions, file map below
- [x] **Secrets** — Registry/dashboard redaction; no secrets in plan/contracts
- [x] **Tracker** — `br` only when beads; unchanged

**Post-design**: Still pass. Complexity Tracking notes large but intentional scope.

## Project Structure

### Documentation (this feature)

```text
specs/009-pipeline-flow-refresh/
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   ├── workspace-registry.schema.md
│   ├── session-workflow-twin.md
│   ├── catalog-skill-ownership.md
│   ├── lane-workflow-packages.md
│   ├── dashboard-cli.md
│   └── spec-kit-readiness.md
├── checklists/requirements.md
└── spec.md
```

### Source Code (repository root)

```text
src/Agentic.Tool/
├── Program.fs              # dashboard | registry helpers; help next-steps; optional apply flags
├── Apply.fs                # preserve unknown skills; collision report; --force; copy workflows
├── PipelineHome.fs         # shared copy helpers (may add non-clobber variant)
├── HostProject.fs          # unchanged unless init hooks needed
└── (new) Dashboard.fs      # optional: thin CLI wrapper invoking pwsh dashboard script
    or Registry.fs          # register workspace on install/apply

scripts/
├── session-ui.ps1          # evolve → multi-workspace hub OR split dashboard.ps1
├── verify-pipeline.ps1     # Spec Kit CLI/init checks; drop legacy-discovery nag as required
└── sync-to-host.ps1        # project preserved hand-added skills (no delete orphans of preserve set)

core/
├── workflows/
│   ├── pipeline-spike/workflow.yml
│   ├── pipeline-micro/workflow.yml
│   ├── pipeline-short/workflow.yml
│   ├── pipeline-fast/workflow.yml
│   └── pipeline-full/workflow.yml
├── skills/code-search/SKILL.md      # MCP → default tools; no legacy-discovery
├── skills/sdlc-orchestrator/SKILL.md # start workflow after confirm; twin; no double-dispatch
├── skills/spec-kit/SKILL.md         # lane workflows; init/check pointers
├── SKILL.md                         # adapt discovery without legacy-discovery
├── agents/coordinator.md            # wire workflow run/resume
└── agents/stack-selector.md         # drop legacy-discovery signals

pipeline.manifest.template.json      # remove required legacy-discovery fields
docs/install.md                      # safe refresh + Spec Kit init + dashboard
docs/agent-workflow.md               # lanes via pipeline-* workflows
docs/lanes-and-checkpoints.md        # retire “no companion workflow YAML”
docs/reference/pipeline-flows.md     # map lanes → workflow packages
README.md                            # discovery + dashboard + workflows
```

**Structure Decision**: Extend existing Agentic.Tool + scripts + core catalog layout.
New `core/workflows/` is the source of lane packages. Dashboard builds on
`session-ui.ps1` (evolve in place or thin `dashboard.ps1` + CLI entry). No new cloud
service.

## Complexity Tracking

| Violation | Why Needed | Simpler Alternative Rejected Because |
|-----------|------------|--------------------------------------|
| Large single feature (hub + preserve + 5 workflows + Spec Kit checks + legacy-discovery purge) | Spec + grill require coherent cutover (big-bang workflows + hub showing runs) | Phased workflow cutover with checklist fallback rejected (clarify/grill A); splitting into unrelated specs would leave hub without run controls |
| Five workflow YAML packages | One package per lane for reviewability and distinct steps | Overlays on upstream `speckit` cannot add lane inputs cleanly (research R5) |
