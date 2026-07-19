---
title: Universal Agent Pipeline — Base + Install/Detect Skill
status: proposal
parent: docs/agent-workflow.md
---

# Universal Agent Pipeline — Proposal

DartPubRepo's workflow is intentionally **layered**: a **universal core** (phases, coordinator,
lanes, checkpoints, human gates) plus a **project pack** (stack-specific gates, agents, skills,
PR/issue tooling). The same split lets you reuse the pipeline on other repos with an
**install / detect** skill.

## What is universal (copy as-is)

| Layer | Contents | Project-agnostic? |
|-------|----------|-------------------|
| **Phases** | 1 Intake → 2 Grilling → 3 PO → 4 REQ → 5 Design → 6 Plan → 7 Impl → 8 Test → 8.5 Security → 9 Review → 10 Closeout | Yes |
| **Spec-Driven (Spec Kit)** | `/speckit.*` per phase; `spec.md`/`plan.md`/`tasks.md` canonical | Yes |
| **Lanes** | full / fast / short / micro / spike + token-saving warning | Yes |
| **Coordinator** | Hub-and-spoke, context scoping, checkpoint writes, gate authority | Yes |
| **Checkpoints** | `_code_agent/{session}/` — `state.json`, `checkpoints.jsonl`, `artifacts.json` | Yes |
| **Human gates** | artifact → gate → human approve → advance | Yes |
| **Grilling model** | Business edge cases + functional options first; technical questions in plan | Yes |
| **Traceability** | AC → task → test matrix | Yes |
| **DoR / DoD** | Entry/exit checklists | Yes (wording adapts) |
| **Templates** | intake, edge-cases, open-tech-questions, traceability, DoD | Yes (placeholders) |

## What is project-specific (detect or ask)

| Layer | DartPubRepo today | Other project examples |
|-------|-------------------|------------------------|
| **Build/test gates** | `dotnet build`, `run-dev-gate.ps1`, xUnit | `npm test`, `cargo test`, `pytest` |
| **Developer agent** | Minimal API, EF, AOT, CQRS | Flutter/BLoC, React, Go handlers |
| **Code style rule** | `dotnet-code-style.mdc` | `flutter-code-style.mdc`, `ts-eslint.mdc` |
| **Infra skills** | helm-expert, ef-migration, aot-compat | terraform, docker-compose, k8s only |
| **Issue tracker** | beads_rust (`br` + `bv`) | GitHub Issues, Linear, Jira |
| **PR provider** | `az repos pr create` | `gh pr create` |
| **Artifact layout** | `docs/sdlc/REQ-NNNN-*` | Same pattern or `docs/specs/` |
| **Security scope** | Bearer tokens, SAS, AdminApiKey | OAuth, JWT, S3 presign |

## Target layout (any repo)

```text
.cursor/
  agents/
    coordinator.md          # universal — links to manifest
    developer.md            # from pack or merged overlay
    ...
  skills/
    pipeline-install/       # detect + bootstrap
    sdlc-orchestrator/      # universal playbook (reads manifest)
    spec-kit/               # Spec-Driven Development backbone (/speckit.*)
    checkpoint/             # universal
    code-search/            # MCP → graphify → default
    {stack}-dev-gate/       # from pack
  rules/
    human-review.mdc        # universal
    spec-kit.mdc            # always-on SDD backbone
    code-search.mdc         # always-on dedupe protocol
    {stack}-code-style.mdc  # from pack

.specify/                   # GitHub Spec Kit (after init)
  memory/constitution.md
  scripts/
specs/                      # per-feature spec.md / plan.md / tasks.md
pipeline.manifest.json      # repo root — what this project uses
_code_agent/                # universal checkpoint root (gitignored)
```

## `pipeline.manifest.json` (contract)

Single file the coordinator and install skill read. AI does not guess stack from memory —
it reads the manifest (or creates it on install).

```json
{
  "pipeline_version": "1",
  "project": { "name": "DartPubRepo", "slug": "dartpubrepo" },
  "lane_default": "short",
  "tracker": { "type": "beads", "prefix": "dartrepo" },
  "pr": { "type": "azure-devops", "org": "...", "project": "...", "repo": "DartPubRepo" },
  "artifacts": {
    "intake": "docs/sdlc/requirements/INTAKE-{nnnn}.md",
    "requirements": "docs/sdlc/requirements/REQ-{nnnn}-{slug}.md",
    "plan": "docs/sdlc/design/IMPLEMENTATION-PLAN-{nnnn}.md"
  },
  "gates": {
    "requirements": ".cursor/skills/sdlc-orchestrator/scripts/validate-requirements.ps1",
    "design": ".cursor/skills/sdlc-orchestrator/scripts/validate-design.ps1",
    "tasks": ".cursor/skills/sdlc-orchestrator/scripts/validate-tasks.ps1",
    "dev": ".cursor/skills/sdlc-orchestrator/scripts/run-dev-gate.ps1",
    "test": ".cursor/skills/sdlc-orchestrator/scripts/run-test-gate.ps1"
  },
  "pack": "dotnet-minimal",
  "packs_installed": ["dotnet-minimal", "helm", "postgres-ef"],
  "checkpoint_dir": "_code_agent",
  "session_code_format": "YYYYMMDD-slug",
  "spec_kit": {
    "enabled": true,
    "integration": "cursor",
    "dir": ".specify",
    "specs_dir": "specs",
    "constitution": ".specify/memory/constitution.md"
  }
}
```

## Pipeline packs (plug-in bundles)

A **pack** is a directory of overlays, not a fork of the whole pipeline:

```text
pipeline-packs/
  dotnet-minimal/
    manifest.fragment.json
    agents/developer.overlay.md
    rules/dotnet-code-style.mdc
    skills/run-dev-gate/scripts/run-dev-gate.ps1
    skills/aot-compat-check/
  flutter-bloc/
    ...
  node-typescript/
    ...
  generic-git/
    pr-gh.sh
    tracker-github.md
```

Install merges fragments into `.cursor/` and writes `pipeline.manifest.json`.

## `pipeline-install` skill (detect → configure)

**Trigger:** "Install agent pipeline", "bootstrap SDLC", or empty/missing manifest in a new repo.

### Phase A — Detect (read-only)

Scan repo signals (no network):

| Signal | Infers |
|--------|--------|
| `*.slnx`, `*.csproj`, `src/**/*.cs` | .NET pack |
| `pubspec.yaml`, `lib/` | Flutter pack |
| `package.json`, `tsconfig.json` | Node/TS pack |
| `Cargo.toml` | Rust pack |
| `Dockerfile`, `helm/`, `k8s/` | infra packs |
| `.beads/`, `br` in docs | beads tracker |
| `.github/` | GitHub PR pack |
| `azure-pipelines/` | Azure DevOps PR pack |
| Existing `docs/sdlc/` | keep artifact paths |

Output: **detection report** for human confirm (never silent overwrite of existing `.cursor/`).

### Phase B — Ask (minimal)

Only when detection is ambiguous:

- Issue tracker: beads / GitHub / none
- PR target: Azure DevOps / GitHub / manual
- Default lane bias: short-first vs full-first

### Phase C — Install

1. Copy universal core (coordinator, checkpoint, orchestrator SKILL skeleton).
2. Apply selected pack(s).
3. Write `pipeline.manifest.json`.
4. Add `_code_agent/` to `.gitignore`.
5. Patch `AGENTS.md` with links (or create from template).
6. Run **smoke**: `checkpoint.ps1 resume` dry-run, list gate script paths exist.

### Phase D — Verify

```bash
.cursor/skills/pipeline-install/scripts/verify-pipeline.ps1
```

Checks: manifest valid, coordinator SKILL references manifest keys, gate scripts executable,
human-review rule present.

## How AI uses it at runtime

```mermaid
flowchart LR
  START[Run SDLC] --> MANIFEST{pipeline.manifest.json?}
  MANIFEST -- no --> INSTALL[pipeline-install skill]
  INSTALL --> MANIFEST
  MANIFEST -- yes --> COORD[coordinator reads manifest]
  COORD --> GATES[project gate scripts]
  COORD --> TRACKER[br or gh issues]
  COORD --> PR[az or gh pr]
```

1. Coordinator loads `pipeline.manifest.json` first.
2. Gate paths, artifact templates, PR command, tracker commands come from manifest — not hardcoded in SKILL.md.
3. Developer agent loads `packs_installed` to know which extra skills apply (e.g. skip `ef-migration` on a Flutter repo).

## DartPubRepo as reference implementation

This repo **is** the first pack: `dotnet-minimal` + `helm` + `postgres-ef` + beads + Azure DevOps.

**Next refactor step (optional):** extract manifest + move hardcoded paths out of
`sdlc-orchestrator/SKILL.md` into `pipeline.manifest.json` here, then prove install on a
second repo (e.g. empty Flutter app).

## What not to universalize

- **graphify** — stays opt-in per project for final indexing.
- **Full gate script bodies** — too different per stack; only the *interface* (exit 0 = pass) is universal.
- **One-size agent prompts** — developer.md should stay pack-specific; coordinator stays thin.

## Implemented install flow (DartPubRepo reference)

| Step | Tool | Location |
|------|------|----------|
| 1. Install scaffold | `agentic-tool install` | [scripts/agentic-tool](../scripts/agentic-tool) |
| 2. Adapt (graphify first) | `.agents` adapt skill | [.agents/SKILL.md](../.agents/SKILL.md) |
| 3. Verify | `verify-pipeline.ps1` | [.agents/scripts/verify-pipeline.ps1](../.agents/scripts/verify-pipeline.ps1) |
| Contract | `pipeline.manifest.json` | repo root |

Full guide: [agentic-tool-install.md](agentic-tool-install.md)

`.agents/` is the **universal source**; `.cursor/` is a **projection** (`sync-to-cursor.sh`).
**graphify** runs before adapt to detect stack (communities + files) — separate from `_code_agent/` checkpoints.

## Summary

| Question | Answer |
|----------|--------|
| Can this be a universal base? | **Yes** — phases, coordinator, lanes, checkpoints, human gates are stack-agnostic. |
| How does AI know what to use? | **`pipeline.manifest.json`** + **detect scan** + optional human confirm — not guesswork. |
| DartPubRepo role? | Reference **pack #1**; extract manifest when ready. |
| Install skill? | **detect → ask → install → verify**; packs overlay stack-specific gates/agents/rules. |

See also: [agent-workflow.md](agent-workflow.md) (usage), [pipeline-refactor.mdc](pipeline-refactor.mdc) (current spec).
