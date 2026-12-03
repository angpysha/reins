---
title: Cross-Repo Pipeline Install
status: active
version: 0.10.0
parent: docs/install.md
---

# Cross-Repo Pipeline Install

End-to-end guide for installing the AI dev pipeline into **any** repository using the
`Agentic.Tool` dotnet global tool. The catalog stays in the tool package; target repos
receive only what they need after adapt. Every command below is also printed by the CLI:
`agentic-tool help <command>` and `agentic-tool examples` (full reference: [cli.md](cli.md)).

---

## Overview

```mermaid
flowchart LR
  A[dotnet tool install -g] --> B[agentic-tool install --host cursor,claude]
  B --> C[/pipeline-adapt mode=init/]
  C --> R[agentic-tool recommend]
  R --> U[agentic-tool update]
  U --> S[/speckit.constitution from PROJECT.md/]
  S --> F[Run SDLC for: feature]
  F -.tool upgraded.-> U
```

| Phase | Command | What lands in the target repo |
|-------|---------|-------------------------------|
| Tool install | `pwsh ./scripts/install-local.ps1` (in this repo) | global `agentic-tool` |
| Initial install | `agentic-tool install --host cursor,claude` | `.agents/` bootstrap skills, manifest stub, `AGENTS.md`/`CLAUDE.md` blocks, relative IDE links, Spec Kit (one integration per IDE), Serena MCP |
| Adapt | `/pipeline-adapt mode=init` (IDE) | `PROJECT.md`, validated `.agents/pipeline.recommendation.json` |
| Apply + refresh | `agentic-tool update` (run by adapt) | agents, skills, rules, pack overlays, `status: ready` |
| Constitution | `/speckit.constitution` | `.specify/memory/constitution.md` |
| Every tool upgrade | `agentic-tool update` | refreshed catalog; your settings restored |

---

## Step 0 — Install the dotnet tool

From the `ai-dev-pipeline` repo root:

```powershell
pwsh ./scripts/install-local.ps1     # build, pack, uninstall old, install new
agentic-tool version                 # e.g. 0.10.0
agentic-tool help                    # commands + quick examples
```

Local dev without a global install:

```bash
export AI_PIPELINE_HOME=/path/to/ai-dev-pipeline
dotnet run --project src/Agentic.Tool/Agentic.Tool.fsproj -- install --target /path/to/repo --host cursor,claude
```

---

## Step 1 — `agentic-tool install` (first time only)

```bash
cd /path/to/my-project
agentic-tool install --host cursor,claude
```

More examples:

```bash
agentic-tool install                                         # detect IDEs (.cursor/, .claude/, CLAUDE.md)
agentic-tool install --host claude --code-search codesearch  # Claude Code only, codesearch backend
agentic-tool install --host cursor --no-mcp                  # offline / CI: skip MCP install
agentic-tool install --host manual                           # .agents/ only, no IDE folders
agentic-tool install --force                                 # re-initialize an existing install
```

Running `install` again on an installed repo stops with
`pipeline already installed here — run 'agentic-tool update'`.

### Created in the target repo

- `.agents/skills/` — `pipeline-adapt`, `project-intake`, `spec-kit`, `code-search`,
  `serena-install`, `codesearch-install`; `.agents/rules/` — always-on rules
- `.agents/pipeline.home`, `.agents/scripts/` (sync / verify)
- `pipeline.manifest.json` — `status: needs_adapt`, `hosts`, `code_search.primary: serena`
- `.cursor/skills/<name> -> ../../.agents/skills/<name>` (and `.claude/…`) — relative links
- `.mcp.json` / `.cursor/mcp.json` — `serena` entry (only if no entry of that name exists)
- `.specify/` + `/speckit.*` for each IDE
- `AGENTS.md` / `CLAUDE.md` marker blocks (your text outside the markers is kept)
- `_code_agent/`, `docs/sdlc/` skeleton

---

## Step 2 — `/pipeline-adapt` (in the IDE)

```text
/pipeline-adapt mode=init
/pipeline-adapt mode=init packs=dotnet-minimal,postgres-ef features=dotnet-minimal:native-aot yes=true
```

The skill runs intake (PROJECT.md) → code search (Serena) → stack scoring → your confirmation →
the two CLI calls below. You can also run them yourself (scripted adapt):

```bash
agentic-tool recommend --list
agentic-tool recommend --packs dotnet-minimal,postgres-ef --features dotnet-minimal:native-aot \
  --hosts cursor,claude --confidence high --signal "PROJECT.md: .NET 10"
agentic-tool update
```

Bad values are rejected before anything is written:

```text
$ agentic-tool recommend --packs dotnet-minimal,react
ERROR packs: unknown pack 'react' (available: dotnet-minimal, flutter-bloc, generic, helm-k8s, ios-native, node-typescript, postgres-ef)
```

---

## Step 3 — Keep it current: `agentic-tool update`

```bash
agentic-tool update                                  # after each tool upgrade
agentic-tool update --host cursor,claude,windsurf    # add an IDE
agentic-tool update --code-search codesearch         # switch code-search backend
agentic-tool update --target ~/src/other-repo        # another repo
```

Typical output:

```text
OK settings backup: .agents/.backup/20261012T210927Z (5 file(s))
OK preserve mode (default) — 15 user overlay(s)
OK applied recommendation from .agents/pipeline.recommendation.json
OK settings preserved (no user values changed)
sync -> .claude/skills     linked=1 unchanged=27 deduped=0 kept=0 stale-removed=0 fallback=0
OK   host cursor: 48 link(s) into .agents (0 absolute), 0 host copy(ies) kept
PASS: pipeline structure OK (0 warning(s))
```

If the refresh touched one of your values, it is put back and listed:

```text
WARN restored 1 user setting(s) the refresh had changed:
  .mcp.json: mcpServers.serena.args
```

---

## Examples by stack / host

### .NET API, Cursor + Claude Code

```bash
cd ~/projects/my-api
agentic-tool install --host cursor,claude
# IDE: /pipeline-adapt mode=init     → dotnet-minimal (+ postgres-ef if EF Core is detected)
agentic-tool verify
```

### Flutter app, Cursor only

```bash
cd ~/projects/my-flutter-app
agentic-tool install --host cursor
# IDE: /pipeline-adapt mode=init packs=flutter-bloc
```

### Manual host (`.agents/` only)

```bash
agentic-tool install --host manual
agentic-tool recommend --packs generic
agentic-tool update --host manual
```

### Add packs / agents through the manifest

Edit `pipeline.manifest.json` (these lists survive every update):

```json
{
  "packs_extra": ["helm-k8s"],
  "agents_extra": ["devops"],
  "agents_disable": ["security-reviewer"],
  "features": { "dotnet-minimal": ["native-aot"] }
}
```

Then:

```bash
agentic-tool update
```

Stack itself changed → `/pipeline-adapt mode=update`.

---

## Troubleshooting

| Symptom | Fix |
|---------|-----|
| `Unable to resolve pipeline home` | Set `AI_PIPELINE_HOME` or reinstall the global tool |
| `pipeline already installed here` | Use `agentic-tool update` (or `install --force` to re-initialize) |
| `Invalid recommendation (N error(s))` | Re-run `agentic-tool recommend …` with values from `--list` |
| verify: `MISS host projection` | `agentic-tool sync --host <ide>` |
| verify: `host-local copies that differ` | move the edit into `.agents/` (or a `## local overlay`), then `agentic-tool sync` |
| `serena not on PATH` | `uv tool update-shell`, restart the shell, `agentic-tool update` |
| Need an old setting back | copy from `.agents/.backup/<ts>/` |

---

## Tracking implementation (beads)

In `ai-dev-pipeline` itself:

```bash
br ready              # next unblocked task
br list --parent <epic-id>
bv --robot-triage     # AI-friendly triage
```

See `.beads/config.yaml` (prefix `ai-dev-pipeline`).
