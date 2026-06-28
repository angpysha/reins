---
name: agents-adapt
description: >-
  Adapt the universal agent pipeline to THIS project. Run graphify first, invoke
  stack-selector to preselect packs/agents, get human confirmation, then run
  agentic-tool apply to extract assets from the tool catalog. Run after `agentic-tool install`.
disable-model-invocation: true
---

# .agents — Adapt Skill

Run **after** `agentic-tool install`. Install copies only this adapt skill + manifest stub;
**adapt** detects the stack, preselects configuration, and extracts required assets from the
tool catalog (`.agents/pipeline.home`).

Entry: **`Run .agents adapt`** or **`Run .agents adapt --update`**

---

## Prerequisites

- Repo root as working directory
- `agentic-tool install` completed (`.agents/SKILL.md` + `pipeline.manifest.json` exist)
- **graphify** available (`graphify` CLI or `/graphify` skill)
- Tool catalog at path in `.agents/pipeline.home`
- Registry at `{catalog_home}/core/packs/registry.json`

---

## Step 1 — Graphify (mandatory first)

```bash
graphify . --no-viz            # or: graphify . --update --no-viz
```

Read `graphify-out/GRAPH_REPORT.md` (+ `.graphify_labels.json` if present). Filesystem
fallback: `*.csproj`, `pubspec.yaml`, `package.json`+`tsconfig.json`, `Chart.yaml`,
`.beads/`, `azure-pipelines/`, `.github/workflows/`.

---

## Step 2 — Stack selector (preselect)

Invoke the **`stack-selector`** agent (coordinator routes). It scores packs from the registry
against graphify signals and writes:

- `.agents/pipeline.recommendation.json` — machine-readable preselection
- `.agents/install-report.md` — human-readable Detection table

Scoring weights: graph community (3) > filesystem glob (2) > keyword (1).

Respect manifest overrides if present: `packs_extra`, `agents_extra`, `agents_disable`, `features`.

If `confidence` is **low** or packs conflict → **ask the human** before proceeding.

---

## Step 3 — Human confirm

Present the recommendation table. Human may:

- Approve as-is
- Add packs/agents via `pipeline.manifest.json` (`packs_extra`, `agents_extra`)
- Enable features (e.g. `features: { "dotnet-minimal": ["native-aot"] }`)

Update `pipeline.recommendation.json` if edited.

---

## Step 4 — Apply (extract from tool catalog)

Run the mechanical extractor (no LLM required):

```bash
agentic-tool apply --target .
# or: .agents/scripts/... if tool on PATH
```

This copies **only selected** agents, skills, rules, and pack overlays from the tool
catalog into `.agents/`, archives unused agents, and sets `pipeline.manifest.json`
`status: ready`.

---

## Step 5 — Sync to host + verify

```bash
agentic-tool sync --target . --host auto
agentic-tool verify --target .
```

Or:

```powershell
pwsh .agents/scripts/sync-to-host.ps1 . auto
pwsh .agents/scripts/verify-pipeline.ps1 .
```

Ensure `AGENTS.md` / `CLAUDE.md` marker blocks are present (idempotent).

---

## Output checklist

- [ ] graphify run or validated `graphify-out/`
- [ ] `.agents/pipeline.recommendation.json` + `.agents/install-report.md`
- [ ] Human confirmed recommendation
- [ ] `agentic-tool apply` completed
- [ ] **EditorConfig** — human confirms stacks → `editorconfig-install` skill (optional but recommended for new repos)
- [ ] `pipeline.manifest.json` `status: ready`, build/test commands set
- [ ] host synced + verify PASS

## Re-adapt

```text
Run .agents adapt --update
```

Re-run graphify, refresh recommendation, re-apply. User edits in manifest
(`packs_extra`, `agents_extra`) are merged on each run.

## Constraints

- **graphify before adapt** (unless `--update` and graph is newer).
- **human-review** before `apply` when confidence is low or recommendation changed.
- **No secrets** in manifest, recommendation, or install-report.
- Catalog stays in tool package — target repo only gets selected assets.
