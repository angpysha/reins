---
name: agents-adapt
description: >-
  Adapt the universal agent pipeline to THIS project. On greenfield repos, ensure PROJECT.md
  exists (project-intake), then graphify, stack-selector, human confirm, agentic-tool apply.
  Run after `agentic-tool install`.
disable-model-invocation: true
---

# .agents — Adapt Skill

Run **after** `agentic-tool install`. Install copies this adapt skill + **project-intake**
skill + manifest stub; **adapt** captures the project brief (if needed), detects the stack,
preselects configuration, and extracts required assets from the tool catalog
(`.agents/pipeline.home`).

Entry: **`Run .agents adapt`** or **`Run .agents adapt --update`**

---

## Prerequisites

- Repo root as working directory
- `agentic-tool install` completed (`.agents/SKILL.md` + `project-intake` skill + manifest stub)
- Tool catalog at path in `.agents/pipeline.home`
- Registry at `{catalog_home}/core/packs/registry.json`

---

## Step 0 — Project brief (`PROJECT.md`) — **before graphify on greenfield**

Mechanical check:

```powershell
pwsh .agents/skills/project-intake/scripts/ensure-project-md.ps1
```

| Exit | Meaning | Action |
|------|---------|--------|
| `0` | `PROJECT.md` OK, code present | Continue to Step 1 |
| `3` | `PROJECT.md` OK, **empty/greenfield repo** | Continue — stack-selector uses brief as primary signal |
| `1` | Missing `PROJECT.md` | **Stop** → run **project-intake** (below) |
| `2` | Incomplete (no Vision/Stack content) | **Stop** → ask human, fix `PROJECT.md` |

### project-intake (when exit `1` or `2`)

Follow `.agents/skills/project-intake/SKILL.md`:

1. Ask structured questions: **name**, **vision**, **stack** (+ optional CI/CD, tracker).
2. Write **`PROJECT.md`** at repo root (template:
   `.agents/skills/project-intake/templates/PROJECT.md.template`).
3. Set `pipeline.manifest.json` → `project.name`, `project.brief: "PROJECT.md"`.
4. Re-run `ensure-project-md.ps1` until exit `0` or `3`.

**Do not run graphify or stack-selector until `PROJECT.md` passes.**

On repos with existing code but no brief, still require `PROJECT.md` — vision/stack may be
inferred from the human + graphify, but capture it in the file for later overrides.

---

## Step 1 — Graphify

```bash
graphify . --no-viz            # or: graphify . --update --no-viz
```

On **greenfield** repos (no `*.csproj`, `pubspec.yaml`, etc.), graphify may be sparse —
that is OK when `PROJECT.md` **Stack** section is filled.

Read `graphify-out/GRAPH_REPORT.md` (+ `.graphify_labels.json` if present). Filesystem
fallback: `*.csproj`, `pubspec.yaml`, `package.json`+`tsconfig.json`, `Package.swift`,
`*.xcodeproj`, `Chart.yaml`, `.beads/`, `azure-pipelines/`, `.github/workflows/`.

---

## Step 2 — Stack selector (preselect)

Invoke the **`stack-selector`** agent (coordinator routes). It scores packs from the registry
against graphify signals **and** `PROJECT.md` (Vision/Stack keywords), then writes:

- `.agents/pipeline.recommendation.json` — machine-readable preselection
- `.agents/install-report.md` — human-readable Detection table

Scoring weights: graph community (3) > filesystem glob (2) > `PROJECT.md` keyword (2) >
GRAPH_REPORT keyword (1). On greenfield, **PROJECT.md stack hints weight heavily**.

Respect manifest overrides: `packs_extra`, `agents_extra`, `agents_disable`, `features`.

If `confidence` is **low** or packs conflict → **ask the human** before proceeding.

---

## Step 3 — Human confirm

Present the recommendation table. Human may:

- Approve as-is
- Edit `PROJECT.md` and re-run stack-selector
- Add packs/agents via `pipeline.manifest.json` (`packs_extra`, `agents_extra`)
- Enable features (e.g. `features: { "dotnet-minimal": ["native-aot"] }`)

Update `pipeline.recommendation.json` if edited.

---

## Step 4 — Apply (extract from tool catalog)

```bash
agentic-tool apply --target .
```

Copies **only selected** agents, skills, rules, and pack overlays into `.agents/`, archives
unused agents, sets `pipeline.manifest.json` `status: ready`.

---

## Step 5 — Sync to host + verify

```bash
agentic-tool sync --target . --host auto
agentic-tool verify --target .
```

---

## Output checklist

- [ ] `PROJECT.md` with Vision + Stack (Step 0)
- [ ] graphify run or validated `graphify-out/` (or greenfield skip noted)
- [ ] `.agents/pipeline.recommendation.json` + `.agents/install-report.md`
- [ ] Human confirmed recommendation
- [ ] `agentic-tool apply` completed
- [ ] **EditorConfig** — human confirms stacks → `editorconfig-install` skill (optional)
- [ ] `pipeline.manifest.json` `status: ready`, build/test commands set
- [ ] host synced + verify PASS

## Re-adapt

```text
Run .agents adapt --update
```

Re-read `PROJECT.md`, re-run graphify, refresh recommendation, re-apply. Human edits to
`PROJECT.md` or manifest (`packs_extra`, `agents_extra`) are merged on each run.

## Constraints

- **PROJECT.md before stack detection** when missing or incomplete.
- **graphify before stack-selector** when code exists (unless `--update` and graph is newer).
- **human-review** before `apply` when confidence is low or recommendation changed.
- **No secrets** in `PROJECT.md`, manifest, recommendation, or install-report.
- Catalog stays in tool package — target repo only gets selected assets.
