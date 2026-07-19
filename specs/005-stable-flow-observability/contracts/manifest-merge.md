# Contract: Manifest Merge on Apply (Ready)

**Writer**: `src/Agentic.Tool/Apply.fs` → `updateManifestReady`  
**Readers**: `verify-pipeline.ps1`, agents, adapt

## Required behavior (slice 1)

1. Read existing `pipeline.manifest.json` before rewrite.
2. Build ready manifest as today (status, gates, packs, agents, catalog_version, …).
3. **MUST** copy through from existing (or template defaults if missing):
   - `spec_kit` (entire object)
   - Prefer also: `code_search`, `project.brief` / non-default `project` fields when present
4. MUST NOT drop `spec_kit` when it existed on the stub.
5. If `spec_kit` missing on both stub and template, write template defaults from
   packaged `pipeline.manifest.template.json`.

## Acceptance

```text
install → stub has spec_kit.enabled
apply → ready.spec_kit exists and enabled unchanged
verify → can evaluate Spec Kit (.specify warn if missing)
```

## Non-goals (slice 1)

- Full generic deep-merge library
- Writing Spec Kit `specs/` paths into `artifacts.*` map
