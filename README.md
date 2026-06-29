# AI Dev Pipeline

A universal, reusable, **agent-orchestrated SDLC pipeline**. Drop it into any repo, run a
one-time adapt step, and get a hub-and-spoke set of specialist AI agents that take work from
intake → requirements → design → planning → implementation → testing → review → PR, with
human review gates at every phase.

It is stack-agnostic: project specifics live in a single `pipeline.manifest.json`, and
stack behaviour is layered in via **packs** (dotnet, flutter, node, ios-native, postgres-ef, helm-k8s, …).

> Extracted and generalized from the DartPubRepo SDLC pipeline.

## What's in the box

```
ai-dev-pipeline/
├── bin/agentic-tool.ps1             # installer CLI (pwsh wrapper)
├── core/                            # universal pipeline (synced into a repo's .agents/)
│   ├── SKILL.md                     # `.agents adapt` skill
│   ├── agents/                      # 9 genericized agent personas
│   ├── skills/sdlc-orchestrator/    # coordinator playbook + gates + templates
│   ├── skills/checkpoint/           # local session memory (_code_agent/)
│   ├── rules/                       # universal rules (human-review, DoR, DoD)
│   └── packs/registry.json          # pack signal registry
├── packs/                           # stack overlays (rules, skills, agent overlays)
│   ├── dotnet-minimal/
│   ├── postgres-ef/   helm-k8s/
│   ├── flutter-bloc/  node-typescript/  generic/
│   ├── ios-native/    # Swift / SwiftUI + Azure DevOps CI/CD
├── scripts/                         # build, install-local, sync-to-host, verify
├── docs/                            # workflow guide, install guide, reference specs
└── pipeline.manifest.template.json  # contract template
```

## Quick start (in a target repo)

Requires **PowerShell Core** (`pwsh`) and **.NET 10 SDK**.

### 1. Build & install the tool (this repo — developers)

```powershell
# From ai-dev-pipeline repo root
pwsh ./scripts/build.ps1              # build + pack → ./artifacts/Agentic.Tool.*.nupkg
pwsh ./scripts/install-local.ps1    # build, pack, install global agentic-tool
agentic-tool version
```

Or combined:

```powershell
pwsh ./scripts/build-tool.ps1 -Pack -Install
```

### 2. Scaffold a target repository

```powershell
cd /path/to/your-project
agentic-tool install --host cursor   # or: auto | claude | manual
```

Creates `.agents/`, `_code_agent/`, `docs/sdlc/`, `pipeline.manifest.json` (`status: needs_adapt`).

### 3. Adapt to the project stack

In your agent host (Cursor, Claude, etc.):

```text
Run .agents adapt
```

**What adapt does** (see [core/SKILL.md](core/SKILL.md)):

| Step | Action |
|------|--------|
| 0 | **project-intake** — ensure `PROJECT.md` (Vision + Stack); ask questions on greenfield |
| 1 | `graphify . --no-viz` — stack detection (sparse OK on empty repos) |
| 2 | `stack-selector` — uses `PROJECT.md` + graph → `.agents/pipeline.recommendation.json` |
| 3 | **Human confirm** packs, agents, features |
| 4 | `agentic-tool apply` — extract agents, skills, rules into `.agents/` |
| 5 | `agentic-tool sync` + `agentic-tool verify` — project to host (`.cursor/`, etc.) |

**Re-adapt** after stack or catalog changes:

```text
Run .agents adapt --update
```

Or run the mechanical steps yourself:

```powershell
graphify . --update --no-viz
# confirm .agents/pipeline.recommendation.json
agentic-tool apply --target .
agentic-tool sync --target . --host auto
agentic-tool verify --target .
```

### 4. Run the pipeline

```text
Run SDLC for: add rate limiting to the upload endpoint
```

When `pipeline.manifest.json` has `status: ready`, the coordinator drives phases 1–10 with
human gates at every boundary.

---

## Developer commands (this repo)

| Task | Command |
|------|---------|
| Build + pack NuGet | `pwsh ./scripts/build.ps1` |
| Install global tool | `pwsh ./scripts/install-local.ps1` |
| Build + pack + install | `pwsh ./scripts/build-tool.ps1 -Pack -Install` |
| Run tool from source (no install) | `pwsh ./bin/agentic-tool.ps1 install --target .` |
| Adapt skill | `Run .agents adapt` in agent |
| Re-adapt | `Run .agents adapt --update` |
| Apply recommendation | `agentic-tool apply` |
| Sync to Cursor/Claude | `agentic-tool sync --host auto` |

Package version is read from `src/Agentic.Tool/Agentic.Tool.fsproj` (`Version` property).
Output: `artifacts/Agentic.Tool.{version}.nupkg`.

---

## Legacy quick start (local wrapper, no global install)

```bash
pwsh /path/to/ai-dev-pipeline/bin/agentic-tool.ps1 install --target . --host cursor
graphify . --no-viz
Run .agents adapt
Run SDLC for: your feature
```

`install` scaffolds `.agents/`, `_code_agent/`, `docs/sdlc/`, writes a
`pipeline.manifest.json` stub (`status: needs_adapt`), and syncs the host projection.
`.agents adapt` detects the stack, applies packs, sets build/test commands, archives
unused agents, and flips the manifest to `status: ready`.

## The 10-phase pipeline

| # | Phase | Agent |
|---|-------|-------|
| 1 | Intake | coordinator |
| 2 | Business grilling (edge cases + functional options) | ba-analyst |
| 3 | PO / value check *(optional)* | coordinator + human |
| 4 | Requirements | ba-analyst |
| 5 | Design (SDD/TDD/ADR + mermaid) | architect |
| 6 | Planning (tasks, plan, infra) | team-lead (+ devops) |
| 7 | Implementation (steps 7.1–7.9) | developer |
| 8 | Testing (adversarial + report) | tester |
| 8.5 | Security review *(conditional)* | security-reviewer |
| 9 | Review + docs | human + tech-writer |
| 10 | Closeout & PR | coordinator |

**Lanes:** Spike (explore), Micro (one-file), Short, Fast (bugs), Full (features). The
coordinator picks the cheapest safe lane and warns if you force a heavier one.

**Gates** run at every phase boundary; a **human reviews** before advancing.

## Key ideas

- **Hub-and-spoke:** specialist agents talk only to the coordinator → small, scoped context.
- **Manifest-driven:** no hardcoded stack — `pipeline.manifest.json` holds build/test/gate/PR/tracker.
- **Packs:** stack behaviour as overlays you can mix (e.g. dotnet + postgres-ef + helm-k8s).
- **Local checkpoints:** `_code_agent/{session}/` for resume across chats (not graphify).
- **Human review is mandatory** — agents propose, humans dispose.

## Docs

- [docs/agent-workflow.md](docs/agent-workflow.md) — how to drive the pipeline day to day
- [docs/install.md](docs/install.md) — install + adapt details
- [docs/reference/agentic-tool-spec.md](docs/reference/agentic-tool-spec.md) — installer CLI distribution & bootstrap spec (npm, hooks, agent variants)
- [docs/reference/pipeline-flows.md](docs/reference/pipeline-flows.md) — lanes, parallel tasks, critics, session artifacts
- [docs/reference/pipeline-spec.md](docs/reference/pipeline-spec.md) — canonical phase spec
- [docs/reference/agent-checkpoints.md](docs/reference/agent-checkpoints.md) — checkpoint format

## License

MIT — see [LICENSE](LICENSE).
