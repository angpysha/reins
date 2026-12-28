---
title: Cross-Repo Pipeline Install
status: active
version: 0.11.1
parent: docs/install.md
---

# Cross-Repo Pipeline Install

End-to-end guide for installing the AI dev pipeline into **any** repository using the
`Reins` dotnet global tool. The catalog stays in the tool package; target repos
receive only what they need after adapt. Every command below is also printed by the CLI:
`reins help <command>` and `reins examples` (full reference: [cli.md](cli.md)).

---

## Overview

```mermaid
flowchart LR
  A[dotnet tool install -g] --> B[reins install --host cursor,claude]
  B --> C[/pipeline-adapt mode=init/]
  C --> R[reins recommend]
  R --> U[reins update]
  U --> S[/speckit.constitution from PROJECT.md/]
  S --> F[Run SDLC for: feature]
  F -.tool upgraded.-> U
```

| Phase | Command | What lands in the target repo |
|-------|---------|-------------------------------|
| Tool install | `pwsh ./scripts/install-local.ps1` (in this repo) | global `reins` |
| Initial install | `reins install --host cursor,claude` | `.agents/` bootstrap skills, manifest stub, `AGENTS.md`/`CLAUDE.md` blocks, relative IDE links, Spec Kit (one integration per IDE), Serena MCP |
| Adapt | `/pipeline-adapt mode=init` (IDE) | `PROJECT.md`, validated `.agents/pipeline.recommendation.json` |
| Apply + refresh | `reins update` (run by adapt) | agents, skills, rules, pack overlays, `status: ready` |
| Constitution | `/speckit.constitution` | `.specify/memory/constitution.md` |
| Every tool upgrade | `reins update` | refreshed catalog; your settings restored |

---

## Step 0 — Install the dotnet tool

From the `ai-dev-pipeline` repo root:

```powershell
pwsh ./scripts/install-local.ps1     # build, pack, uninstall old, install new
reins version                 # e.g. 0.11.1 (package 0.11.1-local)
reins help                    # commands + quick examples
```

Local dev without a global install:

```bash
export AI_PIPELINE_HOME=/path/to/ai-dev-pipeline
dotnet run --project src/Agentic.Tool/Agentic.Tool.fsproj -- install --target /path/to/repo --host cursor,claude
```

---

## Step 1 — `reins install` (first time only)

```bash
cd /path/to/my-project
reins install --host cursor,claude
```

More examples:

```bash
reins install                                         # detect IDEs (.cursor/, .claude/, CLAUDE.md)
reins install --host claude --code-search codesearch  # Claude Code only, codesearch backend
reins install --host cursor --no-mcp                  # offline / CI: skip MCP install
reins install --host manual                           # .agents/ only, no IDE folders
reins install --force                                 # re-initialize an existing install
```

Running `install` again on an installed repo stops with
`pipeline already installed here — run 'reins update'`.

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
reins recommend --list
reins recommend --packs dotnet-minimal,postgres-ef --features dotnet-minimal:native-aot \
  --hosts cursor,claude --confidence high --signal "PROJECT.md: .NET 10"
reins update
```

Bad values are rejected before anything is written:

```text
$ reins recommend --packs dotnet-minimal,react
ERROR packs: unknown pack 'react' (available: dotnet-minimal, flutter-bloc, generic, helm-k8s, ios-native, node-typescript, postgres-ef)
```

---

## Step 3 — Keep it current: `reins update`

```bash
reins update                                  # after each tool upgrade
reins update --host cursor,claude,windsurf    # add an IDE
reins update --code-search codesearch         # switch code-search backend
reins update --target ~/src/other-repo        # another repo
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
reins install --host cursor,claude
# IDE: /pipeline-adapt mode=init     → dotnet-minimal (+ postgres-ef if EF Core is detected)
reins verify
```

### Flutter app, Cursor only

```bash
cd ~/projects/my-flutter-app
reins install --host cursor
# IDE: /pipeline-adapt mode=init packs=flutter-bloc
```

### Manual host (`.agents/` only)

```bash
reins install --host manual
reins recommend --packs generic
reins update --host manual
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
reins update
```

Stack itself changed → `/pipeline-adapt mode=update`.

---

## Troubleshooting

| Symptom | Fix |
|---------|-----|
| `Unable to resolve pipeline home` | Set `AI_PIPELINE_HOME` or reinstall the global tool |
| `pipeline already installed here` | Use `reins update` (or `install --force` to re-initialize) |
| `Invalid recommendation (N error(s))` | Re-run `reins recommend …` with values from `--list` |
| verify: `MISS host projection` | `reins sync --host <ide>` |
| verify: `host-local copies that differ` | move the edit into `.agents/` (or a `## local overlay`), then `reins sync` |
| `serena not on PATH` | `uv tool update-shell`, restart the shell, `reins update` |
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
