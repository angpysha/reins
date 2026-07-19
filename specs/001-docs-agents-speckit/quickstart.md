# Quickstart Validation: Docs → Spec Kit Migration

## Prerequisites

- Repo on branch `ai-pipleine-refactor`
- Spec Kit features present under `specs/001`–`004`
- Optional: `pwsh`, `dotnet` for tool dry-run

## 1. Spec catalog sanity

```bash
test -f specs/README.md
test -f specs/001-docs-agents-speckit/spec.md
test -f specs/002-pipeline-sdlc/spec.md
test -f specs/003-agentic-tool/spec.md
test -f specs/004-lanes-checkpoints/spec.md
test -f specs/001-docs-agents-speckit/code-analysis.md
test -f specs/001-docs-agents-speckit/contracts/phase-speckit-map.md
```

Expected: all exist.

## 2. Constitution + map contract

1. Open `.specify/memory/constitution.md` — Spec-Driven principle present.
2. Open `contracts/phase-speckit-map.md` — one row per phase; Fast minimum excludes
   full clarify/plan.

## 3. Code gap confirmation (pre-fix)

```bash
rg -n 'spec_kit' src/Agentic.Tool/Apply.fs pipeline.manifest.template.json scripts/verify-pipeline.ps1
```

Expected today: template + verify reference `spec_kit`; `updateManifestReady` string
body does **not** include `spec_kit` (bug to fix).

## 4. Post-implementation checks (after tasks)

1. Agents reference map; no divergent full tables.
2. DoR accepts `micro|spike`.
3. Install→apply temp repo: ready manifest still has `spec_kit`.
4. Primary docs link Spec Kit paths; historical docs bannered.
5. Run `/speckit-analyze` across `001`–`004` when ready.

## Related

- Plan: [plan.md](./plan.md)
- Tool as-is: [../003-agentic-tool/spec.md](../003-agentic-tool/spec.md)
