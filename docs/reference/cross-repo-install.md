---
title: Cross-Repo Pipeline Install
status: active
version: 0.1.0
parent: docs/install.md
---

# Cross-Repo Pipeline Install

End-to-end guide for installing the AI dev pipeline into **any** repository using the
`Agentic.Tool` dotnet global tool. The catalog stays in the tool package; target repos
receive only what they need after adapt.

---

## Overview

```mermaid
flowchart LR
  A[dotnet tool install -g] --> B[agentic-tool install]
  B --> C[Run .agents adapt]
  C --> D[agentic-tool apply]
  D --> E[sync + verify]
  E --> F[Run SDLC for: feature]
```

| Phase | What happens | What lands in target repo |
|-------|--------------|---------------------------|
| **Tool install** | Install CLI from local nupkg | Global `agentic-tool` command |
| **`install`** | Minimal scaffold + host wiring | Adapt skill, manifest stub, `AGENTS.md` |
| **`adapt`** | graphify → stack-selector → human confirm | `pipeline.recommendation.json` |
| **`apply`** | Extract selected assets from catalog | Agents, skills, rules, packs |
| **sync / verify** | Project to host folders | `.cursor/`, `CLAUDE.md`, gates |

---

## Step 0 — Install the dotnet tool (local)

From the `ai-dev-pipeline` repo root:

```powershell
pwsh ./scripts/build-tool.ps1 -Pack -Install
agentic-tool version
```

```bash
dotnet pack src/Agentic.Tool/Agentic.Tool.fsproj -o ./artifacts
dotnet tool install -g Agentic.Tool --add-source ./artifacts --version 0.1.0-local
agentic-tool version
```

To update after changes:

```bash
dotnet tool uninstall -g Agentic.Tool
dotnet pack src/Agentic.Tool/Agentic.Tool.fsproj -o ./artifacts
dotnet tool install -g Agentic.Tool --add-source ./artifacts --version 0.1.0-local
```

For local dev without global install:

```bash
export AI_PIPELINE_HOME=/Volumes/CoreProjects/ai-dev-pipeline
dotnet run --project src/Agentic.Tool/Agentic.Tool.fsproj -- install --target /path/to/repo
```

---

## Step 1 — `agentic-tool install`

```bash
cd /path/to/my-project
agentic-tool install --host auto
```

### Flags

| Flag | Default | Purpose |
|------|---------|---------|
| `--target DIR` | cwd | Repository root |
| `--host auto` | auto | Detect cursor/claude/windsurf/codex |
| `--host cursor\|claude\|windsurf\|codex\|all\|manual` | | Override detection |
| `--force` | off | Overwrite stub files |

### Created in target repo

- `.agents/SKILL.md` — adapt skill
- `.agents/pipeline.home` — path to tool catalog
- `.agents/scripts/sync-to-host.ps1`, `verify-pipeline.ps1`
- `pipeline.manifest.json` — `status: needs_adapt`
- `_code_agent/`, `docs/sdlc/` skeleton
- `AGENTS.md` / `CLAUDE.md` marker blocks (idempotent)
- `.cursor/skills/agents-adapt/` (when host is cursor)

**Not copied** until adapt: core agents, skills, rules, pack overlays.

---

## Step 2 — Run `.agents adapt`

In Cursor, Claude, or any agent reading the adapt skill:

```text
Run .agents adapt
```

Phases (see `core/SKILL.md`):

1. **graphify** — `graphify . --no-viz`
2. **stack-selector** — writes `.agents/pipeline.recommendation.json`
3. **Human confirm** — review `.agents/install-report.md`
4. **`agentic-tool apply`** — extract selected assets
5. **sync + verify**

---

## Step 3 — `agentic-tool apply`

Mechanical extraction (no LLM):

```bash
agentic-tool apply --target .
# optional: --from .agents/pipeline.recommendation.json
```

Sets `pipeline.manifest.json` `status: ready` with build/test commands and gate paths.

---

## Step 4 — Sync and verify

```bash
agentic-tool sync --target . --host auto
agentic-tool verify --target .
```

---

## Examples by host

### Cursor + .NET API

```bash
cd ~/projects/my-api
agentic-tool install --host auto
# In Cursor: Run .agents adapt
agentic-tool apply --target .
agentic-tool sync --target . --host cursor
```

Expected packs: `dotnet-minimal` (+ add-ons like `postgres-ef` if detected).

### Flutter + Cursor

```bash
cd ~/projects/my-flutter-app
agentic-tool install --host cursor
# Run .agents adapt → flutter-bloc pack, devops archived
```

### Manual host (`.agents/` only)

```bash
agentic-tool install --host manual
# No .cursor/ projection; run sync manually after apply
agentic-tool sync --target . --host manual
```

### Re-adapt after manifest edits

Edit `pipeline.manifest.json`:

```json
{
  "packs_extra": ["helm-k8s"],
  "agents_extra": ["devops"],
  "features": { "dotnet-minimal": ["native-aot"] }
}
```

Then:

```text
Run .agents adapt --update
```

---

## Troubleshooting

| Symptom | Fix |
|---------|-----|
| `Unable to resolve pipeline home` | Set `AI_PIPELINE_HOME` or reinstall global tool |
| verify warns `needs_adapt` | Run adapt + apply |
| Duplicate `AGENTS.md` blocks | Markers prevent dupes; use `--force` to replace block |
| Gates not executable | `agentic-tool apply` runs chmod; re-run sync |

---

## Tracking implementation (beads)

In `ai-dev-pipeline` itself:

```bash
br ready              # next unblocked task
br list --parent <epic-id>
bv --robot-triage     # AI-friendly triage
```

See `.beads/config.yaml` (prefix `ai-dev-pipeline`).
