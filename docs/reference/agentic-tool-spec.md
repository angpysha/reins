---
title: agentic-tool — Distribution & Bootstrap Specification
status: draft
version: 0.1.0
parent: docs/install.md
---

# agentic-tool — Distribution & Bootstrap Specification

Specification for the distributable installer CLI and the bootstrap flow that turns any
repository into an agent-orchestrated SDLC project. This document is the contract for the
tool; local development uses `bin/agentic-tool.ps1` (PowerShell Core wrapper).

> Naming: `agentic-tool` is the **working name**. Candidates: `agentic-tool`,
> `agentic-helper`, `aidp` (ai-dev-pipeline). Final name is decided before first publish;
> everything in this spec is name-agnostic.

---

## 1. Goals

- One-command install of the pipeline scaffold into any repo, on any OS.
- This package is the **catalog of best practices for all supported technologies**; a target
  project receives **only** the agents / skills / rules / hooks its stack needs.
- Stack detection is **code-search priority** (mcp-codebase-search semantic MCP → filesystem)
  with an interactive fallback — never guesswork.
- **Spec-Driven Development** via GitHub Spec Kit (`specify init`, `/speckit.*` commands) is
  the SDD backbone for every adapted project.
- The installed pipeline is **editable after the fact** (re-adapt, agent variants, pack
  add/remove) without reinstalling.
- `.agents/` is the single source of truth; host folders (`.cursor/`, `CLAUDE.md`,
  `AGENTS.md`) are projections.

## 2. Non-goals

- Running the SDLC itself (that is the coordinator + `sdlc-orchestrator` skill).
- Managing per-run state (`_code_agent/` checkpoints are owned by the checkpoint skill).

---

## 3. Distribution — decision

**Decision: dotnet global tool** (`Agentic.Tool`), installed from a **local nupkg** (no NuGet.org
publish in v1).

| Location | Contents |
|----------|----------|
| **Tool nupkg** | Full catalog: `core/`, `packs/`, `scripts/`, templates, registry |
| **Target after `install`** | Adapt skill, manifest stub, host entry files only |
| **Target after `adapt`** | Selected agents/skills/rules extracted via `apply` |

The CLI is a thin file-operations layer over the packaged payload. `PIPELINE_HOME` resolves
from `AppContext.BaseDirectory` when installed globally, or `AI_PIPELINE_HOME` for local dev.

### Package layout (dotnet tool)

```text
Agentic.Tool/                    # nupkg root
├── Agentic.Tool.dll             # F# CLI
├── core/                        # universal pipeline  ──┐
├── packs/                       # stack packs            ├─ shipped in nupkg
├── scripts/                     # sync/verify           ─┘
└── pipeline.manifest.template.json
```

### Install channels

```bash
# pack + global install (local source)
dotnet pack src/Agentic.Tool/Agentic.Tool.fsproj -o ./artifacts
dotnet tool install -g Agentic.Tool --add-source ./artifacts --version 0.1.0-local
agentic-tool install --target /path/to/repo --host auto

# local dev (unpublished)
export AI_PIPELINE_HOME=/path/to/ai-dev-pipeline
dotnet run --project src/Agentic.Tool/Agentic.Tool.fsproj -- install --target .
```

See [cross-repo-install.md](cross-repo-install.md) for the full foreign-repo flow.

---

## 4. CLI command surface

| Command | Status | Purpose |
|---------|--------|---------|
| `install` | **implemented** (F#) | Minimal scaffold: adapt skill, manifest stub, host entry files |
| `apply` | **implemented** (F#) | Extract selected assets from tool catalog into `.agents/` |
| `sync` | **implemented** | Re-project `.agents/` → host folders (`.cursor/`, `CLAUDE.md`, …) |
| `verify` | **implemented** | Validate manifest (`needs_adapt` or `ready`), gates, structure |
| `version` | **implemented** | Print package version |
| `checkpoint` | **implemented** | Session checkpoint routing (`_code_agent/`) |
| `upgrade` | planned | Refresh catalog from newer tool version |
| `pack add <name>` / `pack remove <name>` | planned | Apply/withdraw a single pack overlay post-adapt |
| `edit agent <name>` | planned (phase 4) | Agent variant editing — see §8 |

All commands accept `--target DIR` (default cwd), `--host auto|cursor|claude|windsurf|codex|all|manual`, `--force`.
`apply` accepts `--from recommendation.json`, `--preserve-user` (default), and `--discard-user`.

### User overlay preserve (catalog refresh)

On `apply`, before catalog writes:

1. Detect **user-created** skills, agents, hooks, and rules (not package-owned, or `.hand-added`) under `.agents/` and host folders.
2. List them and ask **Preserve these overlays? [Y/n]** when stdin is a TTY (default **Y**).
3. Non-interactive / CI: preserve by default unless `--discard-user`.
4. Stash → write catalog (skip preserved collisions) → restore; failure keeps `.agents/.overlay-stash/<runId>/`.
5. `sync` merge-copies into host trees and **does not delete** destination-only user artifacts.

`--force` allows overwriting `.hand-added` collisions when discarding / taking catalog; it does **not** by itself discard non-colliding user-only names.

Conventions:

- **Idempotent**: re-running `install` never destroys user customizations without `--force`.
- **Apply** asks about user overlays when a TTY is present; otherwise defaults to preserve.
- Exit codes: `0` ok, `1` user error, `2` environment error (missing payload, bad target).

---

## 5. Bootstrap flow (end to end)

```mermaid
flowchart TD
  A[1. agentic-tool install] --> B[adapt skill + manifest stub<br/>status: needs_adapt]
  B --> B2[specify init . --integration cursor]
  B2 --> C[2. Run .agents adapt]
  C --> D[code-search + stack-selector]
  D --> E[Human confirms recommendation]
  E --> F[3. agentic-tool apply]
  F --> G[Extract agents/skills/rules from catalog]
  G --> S[/speckit.constitution from PROJECT.md]
  S --> H[4. sync + verify → status: ready]
  H --> I[Run SDLC for: ...]
```

### Phase 1 — `install` (CLI, mechanical, minimal)

- Create `.agents/scripts`, `_code_agent/`, `docs/sdlc/{requirements,design,test-reports,adr}`.
- Copy **only** `core/SKILL.md` (adapt) + pre-apply skills (`project-intake`, `spec-kit`)
  and always-on rules (`spec-kit.mdc`, `code-search.mdc`, `beads.mdc`) into `.agents/`.
- Write `pipeline.manifest.json` stub with `"status": "needs_adapt"` and `spec_kit.enabled: true`.
- Record catalog path in `.agents/pipeline.home`.
- Wire host entry files (`AGENTS.md`, `CLAUDE.md`, `.cursor/skills/agents-adapt/`, `spec-kit/`).
- Print next steps including `specify init . --integration cursor`.
- **Do not** copy full `core/` or `packs/` — catalog stays in tool package.

### Phase 2 — assets land with `apply` (after adapt)

After human confirms `pipeline.recommendation.json`, `apply` extracts:

| Asset | Role |
|-------|------|
| `.agents/SKILL.md` (`agents-adapt`) | Already present from install |
| `skills/sdlc-orchestrator` | Phases, gates, lanes, templates |
| `skills/spec-kit` | Spec-Driven Development backbone (`/speckit.*`) |
| `skills/code-search` | semantic MCP → default tools → default; Dedupe Ticket |
| `skills/checkpoint` | Session memory in `_code_agent/` |
| `agents/` (selected personas) | Only enabled agents; others archived |
| `rules/` (DoR, DoD, human-review, spec-kit, code-search, beads + pack rules) | Universal + pack rules |
| `packs/registry.json` | Detection signals reference |

### Phase 3 — technology detection (skill, interactive)

Owned by the adapt skill (`core/SKILL.md`), refined as follows:

1. **mcp-codebase-search MCP first** (see `skills/code-search/SKILL.md`). If not indexed,
   run ingest; use `list_files`, `get_codebase_stats`, `search_codebases`.
3. **Filesystem fallback.** Signals from `registry.json` (`*.csproj`, `pubspec.yaml`,
   `PROJECT.md` Stack section, …).
4. **Ask the human** when neither yields a confident match, or on conflicts.
5. After apply: **`specify init . --integration <host>`** and seed `/speckit.constitution`
   from `PROJECT.md` (adapt Step 4.5).

Detection is **re-runnable**: `Run .agents adapt --update` re-reads the graph and diffs the
pack set against the manifest.

### Phase 4 — pack application

For every selected pack from `.agents/packs/available/{pack}/`:

| Pack asset | Applied to |
|------------|-----------|
| `rules/*.mdc` | `.agents/rules/` |
| `skills/*` | `.agents/skills/` |
| `agents/{name}.overlay.md` | appended to `.agents/agents/{name}.md` under `## {pack} overlay` |
| `hooks/*` *(new, §6)* | `.agents/hooks/` → projected to host hook config |
| `docs/*` | `.agents/docs/{pack}/` (reference material for agents) |
| `pack.json: agents_extra` | enable extra agents (e.g. `devops` from `helm-k8s`) |
| `pack.json: archive` | move listed agents to `.agents/archive/` |
| `pack.json: manifest_defaults` | merged into `pipeline.manifest.json` (build/test/format commands) |

Runtime packs compose with add-ons (`dotnet-minimal` + `postgres-ef` + `helm-k8s`).
Exactly **one** runtime pack supplies `build`/`test` defaults; add-ons may not override
them silently.

### Phase 5 — finalize

- Manifest → `"status": "ready"`, `packs`, `agents`, tracker, PR provider, gate paths,
  last-adapt timestamp.
- Archive unused agents (move, never delete).
- `sync-to-host.ps1` + `verify-pipeline.ps1` must PASS.
- Human review gate: show diff summary of mutating actions before applying (per the
  human-review rule).

---

## 6. Pack schema v2 (adds hooks)

`pack.json` is extended; all new fields optional, v1 packs remain valid:

```json
{
  "name": "dotnet-minimal",
  "description": "...",
  "signals": ["*.csproj", "Minimal API"],
  "rules": ["dotnet-code-style", "minimal-api-migration"],
  "skills": [],
  "agent_overlays": ["developer"],
  "agents_extra": [],
  "archive": [],
  "hooks": [
    { "event": "beforeShellExecution", "script": "hooks/block-unsafe-publish.sh" }
  ],
  "manifest_defaults": { "build": { "command": "..." }, "test": { "command": "..." }, "format": { "command": "" } },
  "variants": { "default": "standard", "options": ["standard", "native-aot"] }
}
```

- **`hooks`** — host-agnostic declarations; `sync` projects them into the host format
  (e.g. Cursor `hooks.json`). Hook scripts live in `packs/{pack}/hooks/`.
- **`variants`** — named flavors of a pack used by agent editing (§8). A variant may
  swap rule files (`rules/aot-safety.mdc` ↔ excluded), tweak overlay sections, and change
  `manifest_defaults`.

---

## 7. Manifest additions

`pipeline.manifest.json` gains:

```json
{
  "packs": [{ "name": "dotnet-minimal", "variant": "standard" }],
  "hooks": ["dotnet-minimal/block-unsafe-publish"],
  "adapt": { "last_run": "2026-06-09T00:00:00Z", "graph_source": "codesearch" }
}
```

`packs` entries may stay plain strings (implies default variant) for backward
compatibility.

---

## 8. Agent editing (later phase)

Requirement: change an installed agent's behavior **after** adapt — the canonical example
is a .NET project that starts **without** Native AOT and adopts it later.

Mechanism — **variants, not freehand edits**:

1. `agentic-tool edit agent developer` (CLI) or `Run .agents edit developer` (skill) lists
   the active overlays and available pack variants for that agent.
2. Switching variant (`standard` → `native-aot`) re-renders the agent file: base persona + ordered
   overlay sections from the selected variant. Local custom sections (marked
   `## local overlay`) are preserved verbatim.
3. Manifest records the variant per pack; `verify` checks rendered agents match
   manifest state (drift detection).

This keeps agent files reproducible: any agent can be regenerated from
`base + pack(variant) overlays + local overlay`. Freehand edits outside the
`## local overlay` block are flagged by `verify` as drift.

---

## 9. Milestones

| # | Milestone | Contents |
|---|-----------|----------|
| M0 *(done)* | F# dotnet tool | `install`/`apply`/`sync`/`verify`, minimal install + catalog in nupkg |
| M1 | NuGet publish | Optional public feed; local nupkg is v1 default |
| M2 | Hooks | Pack schema v2 `hooks`, host projection for Cursor, 1 reference hook per relevant pack |
| M3 | Pack ops | `upgrade`, `pack add/remove`, manifest `packs[].variant` |
| M4 | Agent editing | Variants engine, `edit agent`, drift detection in `verify` |

## 10. Open questions

- Final package name on NuGet.org (`Agentic.Tool` vs `agentic-tool`).
  (Current lean: leave it to adapt — keeps `install` mechanical and non-interactive.)
- Hook projection for non-Cursor hosts (Claude hooks differ) — define per-host mapping
  table in M2.
- Whether `packs/available/` bundling should become opt-out (`--no-bundle`) for very small
  repos.
