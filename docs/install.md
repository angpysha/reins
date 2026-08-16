# Agentic Tool — Install & Adapt

Universal bootstrap for the agent SDLC pipeline on **any** repo. Two-phase flow:

```text
0. dotnet tool install -g Agentic.Tool   # from local nupkg (see below)
1. agentic-tool install                # minimal scaffold in target repo
1b. specify init . --integration cursor  # GitHub Spec Kit — SDD backbone (/speckit.*)
2. Run .agents adapt                   # PROJECT.md → mcp-codebase-search → stack-selector → apply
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
dotnet tool install -g Agentic.Tool --add-source ./artifacts --version 0.9.0-local
agentic-tool version
```

Prefer `pwsh ./scripts/install-local.ps1` — it builds, packs, uninstalls the previous global
tool, and installs the new version.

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
| **cursor** | `.cursor/skills/agents-adapt/SKILL.md` (+ project-intake, spec-kit) |
| **claude** | `.claude/skills/agents-adapt/SKILL.md` (+ project-intake, spec-kit) and idempotent block in `CLAUDE.md` |
| **windsurf** | `.windsurf/skills/agents-adapt/SKILL.md` |
| **all** | Every detected host |
| **manual** | `.agents/` only — no host projection |

`.agents/` is the **source of truth** after adapt; host folders are projections via `sync`.
When `sync` projects to a **single** host, it copies files. When projecting to **more than
one host at once** (`--host all`, or `auto` detecting multiple hosts), it links each host
folder back to `.agents/` instead — a symlink on macOS/Linux, a directory junction on
Windows — so `.cursor/`, `.claude/`, and `.windsurf/` stay in sync with one physical copy
instead of drifting duplicates.

---

## Step 1b — Install GitHub Spec Kit (SDD backbone)

The pipeline is **Spec-Driven** via [GitHub Spec Kit](https://github.github.com/spec-kit/).
Install the `specify` CLI once (needs **uv** + Python 3.11+) and initialize it per repo:

```bash
uv tool install specify-cli --from git+https://github.com/github/spec-kit.git   # once
specify version

# In the target repo, matching the manifest host (default cursor):
specify init . --integration cursor        # --script ps on Windows; --ignore-agent-tools offline
```

This installs the `/speckit.*` slash commands and `.specify/` (`scripts/`,
`memory/constitution.md`, `templates/`). `adapt` reminds you (Step 4.5) and seeds
`/speckit.constitution` from `PROJECT.md`. Manifest flag: `spec_kit.enabled`. If Spec Kit is
unavailable, set `spec_kit.enabled: false` — the pipeline runs in **SPEC-KIT DEGRADED** mode
(hand-written SDLC docs, same gates). Full map: `core/skills/spec-kit/SKILL.md`.

### Branch-format preset & Spec Kit packages (recommended)

After `specify init`, manage catalog Spec Kit packages via `speckit-tools/packages.yml`
(YAML list of presets/extensions/workflows with `local` / `community` / `enterprise` sources):

```bash
# List used packages from the pipeline catalog
agentic-tool speckit-packages list --target .

# Install/update (merge-only — never removes unlisted workspace packages)
agentic-tool speckit-packages install --target .
agentic-tool speckit-packages install --target . --id branch-format
agentic-tool speckit-packages update --target .

# Or install branch-format directly with Spec Kit
specify preset add --dev /path/to/ai-dev-pipeline/speckit-tools/presets/branch-format
specify preset list
```

`agentic-tool apply` best-effort runs the same list install when `.specify/` exists.
Sources: **local** uses `--dev` paths; **community** uses marketplace ids; **enterprise**
registers an org catalog then installs by id. Batch continues on errors and exits non-zero
if any entry failed.

Branch format: `{type}/{ISO-week}-{slug}` (e.g. `feature/33-speckit-branch-format`).
Spec directories stay `specs/NNN-slug` and remain independent of the git branch name.
See `speckit-tools/packages.yml`, `speckit-tools/presets/branch-format/README.md`,
`core/skills/branch-format/SKILL.md`, and `core/skills/spec-kit-packages/SKILL.md`.

**Tasks / beads presets** (also listed in `packages.yml`): `br-task-graph`, `grill-tasks`,
`render-tasks`, `implement-br-task` — `br`-first Spec Kit tasks + implement sync. Shared
helpers: `core/skills/tasks-beads/` (`Assert-BeadsReady.ps1`, `Render-TasksFromBr.ps1`).
See `speckit-tools/presets/br-task-graph/README.md` and `core/skills/tasks-beads/SKILL.md`.

**Design-context extension** (listed in `packages.yml`): optional readonly critique after
plan / before tasks; manual `/speckit.design-context.scan` writes ADRs/RFCs and a
task-split pack. See `speckit-tools/extensions/design-context/README.md` and
`core/skills/design-context/SKILL.md`.

| `/speckit` command | Phase |
|--------------------|-------|
| `constitution` | adapt / intake |
| `specify` / `clarify` | Requirements / grilling |
| `plan` / `checklist` | Design |
| `tasks` / `analyze` / `taskstoissues` | Planning |
| `implement` / `converge` | Implementation / convergence |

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
  Z --> B[code-search: semantic MCP → default tools]
  B --> C[stack-selector → pipeline.recommendation.json]
  C --> D[Human confirms recommendation]
  D --> E[agentic-tool apply]
  E --> S[Spec Kit: specify init + /speckit.constitution]
  S --> F[sync + verify → status: ready]
```

**Step 0 — `PROJECT.md`:** On greenfield or missing brief, adapt asks vision + stack
questions and writes `PROJECT.md` before stack detection. Re-run `Run .agents adapt --update`
after editing the brief.

### Stack detection

| Signal | Pack / action |
|--------|----------------|
| **mcp-codebase-search** MCP | Primary — `list_files`, `get_codebase_stats`, semantic search |
| `PROJECT.md` Stack section | Primary on empty repos; keyword match (weight 2) |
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
  skills/                  # sdlc-orchestrator, checkpoint, spec-kit, pack skills
  rules/                   # includes spec-kit.mdc, beads.mdc (always-on)
  packs/registry.json
  archive/                 # disabled agents
.specify/                  # GitHub Spec Kit — scripts, memory/constitution.md, templates
specs/                     # per-feature spec.md / plan.md / tasks.md (keyed to git branch)
.cursor/                   # synced projection (when host = cursor); .cursor/commands/ = /speckit.*
```

---

## Dashboard (multi-workspace hub)

```bash
agentic-tool dashboard
# or: agentic-tool dashboard --register /path/to/other/repo
```

Machine-global registry: `~/.agentic-pipeline/workspace-registry.json`.

## Verify

```bash
agentic-tool verify --target .
# or: .agents/scripts/verify-pipeline.ps1 .
```

Handles both `needs_adapt` (warnings) and `ready` (full gate check). Warns when
`catalog_version` in the manifest is behind the installed tool package — run `apply` + `sync`.

---

## Catalog refresh (after tool upgrade)

### A. Reinstall the global tool (from this repo)

```powershell
cd /path/to/ai-dev-pipeline
pwsh ./scripts/install-local.ps1
agentic-tool version    # catalog VERSION, e.g. 0.9.0
```

### B. Refresh each client / target repo

When `agentic-tool` is updated (new skills, agents, rules, packs, workflows), refresh
**each existing target repo** (not only fresh installs):

```bash
agentic-tool version    # confirm new tool on PATH
cd /path/to/your-project
agentic-tool apply --target .
agentic-tool sync --target . --host auto
agentic-tool verify --target .
agentic-tool dashboard --smoke   # optional: registry + Spec Kit readiness
```

`apply` updates **package-owned** skills/agents/rules/scripts from the catalog and installs
`pipeline-*` workflows via `specify workflow add`. Before writing, it **detects user-created**
overlays (skills, agents, hooks, rules not owned by the catalog, or marked `.hand-added`),
lists them, and asks whether to save them (**default: yes**). Non-interactive runs preserve
by default. Use `--discard-user` to opt out; `--force` overwrites `.hand-added` collisions
when taking the catalog. `sync` **merge-copies** into host folders and does **not** delete
host-only user trees. Manifest field `catalog_version` is set on each `apply`.

**Spec Kit:** catalog refresh does **not** re-run `specify init`. Keep `/speckit.*` and
`.specify/` as already installed; only re-init Spec Kit if those files are missing or you
intentionally want a Spec Kit upgrade.

**Beads:** after refresh, keep using **`br`** (never `bd`) for issue tracking.

---

## Re-adapt

Re-run adapt when the **stack, packs, or PROJECT.md** changed — not for every tool bump:

```text
Run .agents adapt --update
```

Edit `pipeline.manifest.json` (`packs_extra`, `agents_extra`, `features`) before re-running.
Then `apply` → `sync` → `verify` again.

---

## Further reading

- [reference/cross-repo-install.md](reference/cross-repo-install.md) — end-to-end foreign-repo guide
- [reference/agentic-tool-spec.md](reference/agentic-tool-spec.md) — CLI contract
- [agent-workflow.md](agent-workflow.md) — daily usage
- [reference/pipeline-flows.md](reference/pipeline-flows.md) — SDLC lanes
