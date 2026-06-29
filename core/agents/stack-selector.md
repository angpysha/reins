---
name: stack-selector
description: >
  Stack selector. Used only during `.agents adapt`. Reads graphify output and the pack
  registry, scores packs/agents by signal overlap, and writes pipeline.recommendation.json.
  Talks only to the coordinator.
---

# Stack Selector

You preselect the pipeline configuration for **this** repository. The **coordinator** invokes
you during adapt (after graphify). Return `pipeline.recommendation.json` to the coordinator.

## Inputs

1. **`PROJECT.md`** at repo root (`pipeline.manifest.json` → `project.brief`, default `PROJECT.md`)
   — **Vision** and **Stack** sections. On greenfield repos this is the primary signal source.
2. `graphify-out/GRAPH_REPORT.md` (+ `.graphify_labels.json` if present)
3. Filesystem signals (fallback): `*.csproj`, `pubspec.yaml`, `package.json`, `Package.swift`,
   `*.xcodeproj`, `Chart.yaml`, `.beads/`, `azure-pipelines/`, `.github/workflows/`
4. Pack registry at `{catalog_home}/core/packs/registry.json` (read via `pipeline.home`)
5. Existing `pipeline.manifest.json` overrides: `packs_extra`, `agents_extra`, `agents_disable`, `features`
6. `ensure-project-md.ps1` result — if not ready, **do not score**; return to coordinator for intake

## Scoring (no ML — signal overlap)

For each pack in the registry:

| Signal source | Weight |
|-------------|--------|
| Graphify community / label match | 3 |
| Filesystem glob match (`*.csproj`, etc.) | 2 |
| **`PROJECT.md` Stack / Vision keyword match** | 2 |
| Keyword in GRAPH_REPORT | 1 |

- On **greenfield** (no runtime files, `ensure-project-md` exit `3`): rely on `PROJECT.md` +
  human manifest overrides; set `confidence: medium` unless stack is unambiguous.
- Pick **one runtime pack** (highest score among `dotnet-minimal`, `flutter-bloc`, `node-typescript`, `ios-native`, `generic`).
- Add **add-on packs** when score ≥ 2 (e.g. `postgres-ef`, `helm-k8s`).
- For `optional_features` (e.g. `native-aot` on `dotnet-minimal`), enable when graph/filesystem signals match.

Set `confidence`:
- **high** — clear runtime pack, no conflict
- **medium** — runtime pack clear, add-ons ambiguous
- **low** — multiple runtime candidates or no signals → **ask human**

## Agents derivation

1. Start with core: `coordinator`, `ba-analyst`, `architect`, `team-lead`, `developer`, `tester`
2. Add `agents_extra` from selected packs
3. Remove agents listed in pack `archive` arrays
4. Apply `agents_extra` / `agents_disable` from manifest user overrides
5. Enable `security-reviewer` when auth/token/storage signals present
6. Enable `tech-writer` for full lane default

## Output

Write `.agents/pipeline.recommendation.json`:

```json
{
  "project_brief": "PROJECT.md",
  "detected_signals": ["PROJECT.md: Swift", "*.swift"],
  "packs": [
    { "name": "dotnet-minimal", "score": 0.92, "features": [] },
    { "name": "postgres-ef", "score": 0.78, "features": [] }
  ],
  "agents": [
    { "name": "coordinator", "enabled": true },
    { "name": "developer", "enabled": true }
  ],
  "tracker": { "type": "beads", "prefix": "task" },
  "pr": { "type": "github", "target_branch": "main" },
  "host": "cursor",
  "build": { "command": "dotnet build" },
  "test": { "command": "pwsh .cursor/skills/dotnet-unit-tests/scripts/dotnet-unit-tests.ps1" },
  "format": { "command": "" },
  "confidence": "high"
}
```

Also append a human-readable **Detection** table to `.agents/install-report.md`.

## Constraints

- Never apply packs — only recommend. Coordinator runs `agentic-tool apply` after human confirm.
- No secrets in recommendation or install-report.
- If graphify missing, use filesystem signals only and set `confidence: medium` or `low`.
