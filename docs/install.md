# Agentic Tool — Install & Adapt

Universal bootstrap for the agent SDLC pipeline on **any** repo. Two-phase flow:

```text
0. dotnet tool install -g Agentic.Tool   # from local nupkg (see below)
1. agentic-tool install                # minimal scaffold in target repo
2. Run .agents adapt                   # graphify → stack-selector → confirm → apply
3. Run SDLC for: {feature}             # coordinator uses pipeline.manifest.json
```

Full cross-repo guide: [reference/cross-repo-install.md](reference/cross-repo-install.md).

---

## Cross-platform scripts

All pipeline scripts are **PowerShell Core** (`.ps1`, **pwsh** 7+). Install once:

```bash
# macOS
brew install powershell
# Linux — https://learn.microsoft.com/en-us/powershell/scripting/install/installing-powershell-on-linux
```

| Task | Command |
|------|---------|
| Tool from source | `pwsh ./bin/agentic-tool.ps1` |
| Build + pack + install | `pwsh ./scripts/build-tool.ps1 -Pack -Install` |
| Sync | `pwsh .agents/scripts/sync-to-host.ps1 . auto` |
| Verify | `pwsh .agents/scripts/verify-pipeline.ps1 .` |
| Checkpoint | `pwsh .cursor/skills/checkpoint/scripts/checkpoint.ps1 resume <session>` |

`agentic-tool sync` / `verify` invoke pwsh automatically. Gate paths in `pipeline.manifest.json` use `.ps1` after `agentic-tool apply`.

---

## Step 0 — Install the dotnet tool

From the `ai-dev-pipeline` repo root:

```powershell
# Windows / cross-platform (pwsh)
pwsh ./scripts/build-tool.ps1 -Pack -Install
agentic-tool version
```

```bash
# macOS / Linux
dotnet pack src/Agentic.Tool/Agentic.Tool.fsproj -o ./artifacts
dotnet tool install -g Agentic.Tool --add-source ./artifacts --version 0.1.0-local
agentic-tool version
```

Local dev without global install:

```bash
export AI_PIPELINE_HOME=/path/to/ai-dev-pipeline
dotnet run --project src/Agentic.Tool/Agentic.Tool.fsproj -- install --target .
```

---

## Step 1 — `agentic-tool install` (minimal)

From the **target repository root**:

```bash
agentic-tool install --host auto
```

### What it does

| Action | Detail |
|--------|--------|
| Copies **adapt skill only** | `.agents/SKILL.md` |
| Records catalog path | `.agents/pipeline.home` → tool package |
| Creates **runtime** tree | `_code_agent/`, `docs/sdlc/` skeleton |
| Wires **host entry files** | `AGENTS.md`, `CLAUDE.md`, `.cursor/skills/agents-adapt/` |
| Writes stub manifest | `pipeline.manifest.json` (`status: needs_adapt`) |
| Updates `.gitignore` | `_code_agent/` |

**Does not copy** until adapt: core agents, skills, rules, pack overlays (they stay in the tool package).

### Flags

| Flag | Purpose |
|------|---------|
| `--host auto` (default) | Auto-detect cursor/claude/windsurf/codex |
| `--host cursor\|claude\|windsurf\|codex\|all\|manual` | Manual override |
| `--target DIR` | Target repo (default: cwd) |
| `--force` | Overwrite stub files |

### Multi-agent support

| Host | Install writes |
|------|----------------|
| **cursor** | `.cursor/skills/agents-adapt/SKILL.md` |
| **claude** | Idempotent block in `CLAUDE.md` |
| **windsurf** | `.windsurf/skills/agents-adapt/SKILL.md` |
| **all** | Every detected host |
| **manual** | `.agents/` only — no host projection |

`.agents/` is the **source of truth** after adapt; host folders are projections via `sync`.

---

## Step 2 — `.agents` adapt skill

**Do not skip.** Install only lays down scaffolding; **adapt** extracts the catalog for *this* repo.

In Cursor (or any agent reading `.agents/SKILL.md`):

```text
Run .agents adapt
```

### Adapt pipeline

```mermaid
flowchart TD
  A[adapt start] --> Z[project-intake: PROJECT.md]
  Z --> B[graphify . --no-viz]
  B --> C[stack-selector → pipeline.recommendation.json]
  C --> D[Human confirms recommendation]
  D --> E[agentic-tool apply]
  E --> F[sync + verify → status: ready]
```

**Step 0 — `PROJECT.md`:** On greenfield or missing brief, adapt asks vision + stack
questions and writes `PROJECT.md` before stack detection. Re-run `Run .agents adapt --update`
after editing the brief.

### Stack detection

| Signal | Pack / action |
|--------|----------------|
| `PROJECT.md` Stack section | primary on empty repos; keyword match (weight 2) |
| `*.csproj`, Minimal API | `dotnet-minimal` |
| PostgreSQL, EF | `postgres-ef` |
| Helm, CI/CD | `helm-k8s` |
| `pubspec.yaml` | `flutter-bloc` |
| `package.json` + TS | `node-typescript` |
| `*.xcodeproj`, SwiftUI | `ios-native` |
| `.beads/` | tracker `beads` |

See `core/agents/stack-selector.md` for scoring rules.

### Apply (mechanical)

```bash
agentic-tool apply --target .
agentic-tool sync --target . --host auto
agentic-tool verify --target .
```

---

## Step 3 — Run SDLC

When `pipeline.manifest.json` shows `"status": "ready"`:

```text
Run SDLC for: {feature}
```

See [agent-workflow.md](agent-workflow.md).

---

## Folder structure

### After `install` (minimal)

```text
.agents/
  SKILL.md                 # adapt skill
  pipeline.home            # path to tool catalog
  scripts/
    sync-to-host.ps1
    verify-pipeline.ps1
pipeline.manifest.json     # status: needs_adapt
AGENTS.md                  # coordinator index (marker block)
_code_agent/
docs/sdlc/
```

### After `adapt` + `apply`

```text
.agents/
  agents/                  # selected personas only
  skills/                  # sdlc-orchestrator, checkpoint, pack skills
  rules/
  packs/registry.json
  archive/                 # disabled agents
.cursor/                   # synced projection (when host = cursor)
```

---

## Verify

```bash
agentic-tool verify --target .
# or: .agents/scripts/verify-pipeline.ps1 .
```

Handles both `needs_adapt` (warnings) and `ready` (full gate check).

---

## Re-adapt

```text
Run .agents adapt --update
```

Edit `pipeline.manifest.json` (`packs_extra`, `agents_extra`, `features`) before re-running.

---

## Further reading

- [reference/cross-repo-install.md](reference/cross-repo-install.md) — end-to-end foreign-repo guide
- [reference/agentic-tool-spec.md](reference/agentic-tool-spec.md) — CLI contract
- [agent-workflow.md](agent-workflow.md) — daily usage
- [reference/pipeline-flows.md](reference/pipeline-flows.md) — SDLC lanes
