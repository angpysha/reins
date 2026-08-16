# AI Dev Pipeline

A universal, reusable, **agent-orchestrated SDLC pipeline**. Drop it into any repo, run a
one-time adapt step, and get a hub-and-spoke set of specialist AI agents that take work from
intake → requirements → design → planning → implementation → testing → review → PR, with
human review gates at every phase.

It is stack-agnostic: project specifics live in a single `pipeline.manifest.json`, and
stack behaviour is layered in via **packs** (dotnet, flutter, node, ios-native, postgres-ef, helm-k8s, …).

**Spec-Driven by default:** the pipeline runs on **[GitHub Spec Kit](https://github.github.com/spec-kit/)**.
Every phase drives the matching `/speckit.*` command and the `spec.md` → `plan.md` →
`tasks.md` artifacts are the canonical source of truth. See [core/skills/spec-kit](core/skills/spec-kit/SKILL.md).

> Extracted and generalized from the DartPubRepo SDLC pipeline.

## What's in the box

```
ai-dev-pipeline/
├── bin/agentic-tool.ps1             # installer CLI (pwsh wrapper)
├── core/                            # universal pipeline (synced into a repo's .agents/)
│   ├── SKILL.md                     # `.agents adapt` skill
│   ├── agents/                      # 9 genericized agent personas
│   ├── skills/sdlc-orchestrator/    # coordinator playbook + gates + templates
│   ├── skills/spec-kit/             # GitHub Spec Kit — SDD backbone (/speckit.*)
│   ├── skills/checkpoint/           # local session memory (_code_agent/)
│   ├── rules/                       # universal rules (spec-kit, beads, human-review, DoR, DoD)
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

Package version: `VERSION` (catalog, e.g. `0.9.0`) + NuGet `Version` in
`src/Agentic.Tool/Agentic.Tool.fsproj` (e.g. `0.9.0-local`).

```powershell
# From ai-dev-pipeline repo root
pwsh ./scripts/build.ps1              # build + pack → ./artifacts/Agentic.Tool.*.nupkg
pwsh ./scripts/install-local.ps1      # uninstall old global tool, install from ./artifacts
agentic-tool version                  # expect catalog VERSION (e.g. 0.9.0)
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

### 2.5. Install Spec Kit (SDD backbone)

The pipeline drives **[GitHub Spec Kit](https://github.github.com/spec-kit/)**. Install the
`specify` CLI once (needs **uv** + Python 3.11+), then initialize it in the repo:

```bash
uv tool install specify-cli --from git+https://github.com/github/spec-kit.git
specify init . --integration cursor          # --script ps on Windows; --ignore-agent-tools offline
```

This adds the `/speckit.*` slash commands and `.specify/`. `adapt` also reminds you to do
this (Step 4.5) and seeds `/speckit.constitution` from `PROJECT.md`. If Spec Kit can't be
installed, set `spec_kit.enabled: false` — the pipeline runs in **SPEC-KIT DEGRADED** mode
(hand-written SDLC docs, same gates).

### 3. Adapt to the project stack

In your agent host (Cursor, Claude, etc.):

```text
Run .agents adapt
```

**What adapt does** (see [core/SKILL.md](core/SKILL.md)):

| Step | Action |
|------|--------|
| 0 | **project-intake** — ensure `PROJECT.md` (Vision + Stack) on greenfield |
| 1 | **code-search** — semantic MCP (codesearch) → default tools |
| 2 | `stack-selector` — uses MCP + graph + `PROJECT.md` → recommendation |
| 3 | **Human confirm** packs, agents, features |
| 4 | `agentic-tool apply` — extract agents, skills, rules into `.agents/` |
| 4.5 | **Spec Kit init** — `specify init . --integration cursor` + `/speckit.constitution` from `PROJECT.md` |
| 5 | `agentic-tool sync` + `agentic-tool verify` — project to host (`.cursor/`, etc.) |

**Re-adapt** after stack or catalog changes:

```text
Run .agents adapt --update
```

Or run the mechanical steps yourself:

```powershell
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

### Update the tool on your machine (developers)

After pulling a new `ai-dev-pipeline` (or bumping `VERSION` / fsproj):

```powershell
cd /path/to/ai-dev-pipeline
pwsh ./scripts/install-local.ps1   # rebuilds, packs, reinstalls global agentic-tool
agentic-tool version               # should match VERSION (e.g. 0.9.0)
```

### Update a client / target repo (after tool upgrade)

When a newer `agentic-tool` is on the machine, refresh **each** older target repo so
`.agents/`, host projections (`.cursor/`), and `pipeline-*` workflows match the catalog:

```bash
# 1) Confirm the global tool
agentic-tool version

# 2) In each client project root
cd /path/to/your-project
agentic-tool apply --target .
agentic-tool sync --target . --host auto
agentic-tool verify --target .

# 3) Optional: multi-workspace hub
agentic-tool dashboard --smoke
# or: agentic-tool dashboard --detail .
```

What this does:

| Step | Effect |
|------|--------|
| `apply` | Refresh package-owned skills/agents/rules; install/register `pipeline-*` workflows; set `catalog_version`; **preserve** hand-added skills |
| `sync` | Project `.agents/` → host (e.g. `.cursor/skills`, `.cursor/agents`) |
| `verify` | Structure + Spec Kit readiness; warn if `catalog_version` still lags |

Do **not** re-run `specify init` unless Spec Kit / `.specify/` is missing. Re-adapt
(`Run .agents adapt --update`) only when stack, packs, or `PROJECT.md` change — not for
every tool bump. Prefer **`br`** over `bd` for beads issue tracking.

If a hand-added skill **name** collides with a catalog skill: apply stops until you rename
or re-run with `--force`.

Details: [docs/install.md](docs/install.md) (Catalog refresh).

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
| Refresh catalog after tool upgrade | `agentic-tool apply` → `sync` → `verify` |
| Sync to Cursor/Claude | `agentic-tool sync --host auto` |

Package version is read from `src/Agentic.Tool/Agentic.Tool.fsproj` (`Version` property).
Output: `artifacts/Agentic.Tool.{version}.nupkg`.

---

## Legacy quick start (local wrapper, no global install)

```bash
pwsh /path/to/ai-dev-pipeline/bin/agentic-tool.ps1 install --target . --host cursor
Run .agents adapt
Run SDLC for: your feature
```

`install` scaffolds `.agents/`, `_code_agent/`, `docs/sdlc/`, writes a
`pipeline.manifest.json` stub (`status: needs_adapt`), and syncs the host projection.
`.agents adapt` detects the stack, applies packs, sets build/test commands, archives
unused agents, and flips the manifest to `status: ready`.

## The 10-phase pipeline

| # | Phase | Agent | Spec Kit |
|---|-------|-------|----------|
| 1 | Intake | coordinator | branch `NNN-slug` + `/speckit.specify` |
| 2 | Business grilling (edge cases + functional options) | ba-analyst | `/speckit.clarify` |
| 3 | PO / value check *(optional)* | coordinator + human | — |
| 4 | Requirements | ba-analyst | `/speckit.specify` |
| 5 | Design (SDD/TDD/ADR + mermaid) | architect | `/speckit.plan` + `/speckit.checklist` |
| 6 | Planning (tasks, plan, infra) | team-lead (+ devops) | `/speckit.tasks` → `/speckit.analyze` → `/speckit.taskstoissues` |
| 7 | Implementation (steps 7.1–7.9) | developer | `/speckit.implement` |
| 8 | Testing (adversarial + report) | tester | `/speckit.analyze`, `/speckit.converge` |
| 8.5 | Security review *(conditional)* | security-reviewer | — |
| 9 | Review + docs | human + tech-writer | — |
| 10 | Closeout & PR | coordinator | — |

The **constitution** (`/speckit.constitution`, seeded from `PROJECT.md`) is created during
adapt and enforced across all phases.

**Lanes:** Spike (explore), Micro (one-file), Short, Fast (bugs), Full (features). The
coordinator picks the cheapest safe lane and warns if you force a heavier one.

**Gates** run at every phase boundary; a **human reviews** before advancing.

## Key ideas

- **Spec-Driven (Spec Kit):** every phase drives a `/speckit.*` command; `spec.md`/`plan.md`/`tasks.md` are canonical, SDLC docs supplement them.
- **Hub-and-spoke:** specialist agents talk only to the coordinator → small, scoped context.
- **Manifest-driven:** no hardcoded stack — `pipeline.manifest.json` holds build/test/gate/PR/tracker.
- **Packs:** stack behaviour as overlays you can mix (e.g. dotnet + postgres-ef + helm-k8s).
- **Local checkpoints:** `_code_agent/{session}/` for resume across chats (sessions under `_code_agent/`).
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
