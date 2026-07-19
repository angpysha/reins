# Contract: Manifest `spec_kit` Block

**Template**: `pipeline.manifest.template.json`  
**Writers**: `Program.fs` install stub; `Apply.fs` `updateManifestReady`  
**Readers**: `scripts/verify-pipeline.ps1`, agents/skills, adapt flow

## Schema

```json
{
  "spec_kit": {
    "enabled": true,
    "integration": "cursor",
    "dir": ".specify",
    "specs_dir": "specs",
    "constitution": ".specify/memory/constitution.md"
  }
}
```

| Field | Type | Required | Notes |
|-------|------|----------|-------|
| enabled | boolean | yes | false → DEGRADED mode messaging |
| integration | string | yes | e.g. `cursor`, `claude` |
| dir | string | yes | Spec Kit root |
| specs_dir | string | yes | Feature specs root |
| constitution | string | yes | Constitution path |

## Behavioral contract

1. **Install** MUST write `spec_kit` into the stub manifest (already true via template).
2. **Apply ready rewrite** MUST preserve existing `spec_kit` from the pre-apply
   manifest (or template defaults if missing). **Current bug**: omitted.
3. **Verify** when `enabled=true`: warn if `dir` path missing; when `enabled=false`:
   info DEGRADED.
4. Tool MUST NOT auto-create `.specify/` (human/`specify init`).

## Acceptance test (SC-004 / `003`)

```text
install → assert stub.spec_kit exists
apply (with recommendation) → assert ready.spec_kit exists and enabled unchanged
verify → exits 0 with Spec Kit OK or warn-missing-.specify
```
