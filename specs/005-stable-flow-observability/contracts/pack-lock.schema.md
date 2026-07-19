# Contract: Pack Lockfile (Slice 2)

**Path**: `.agents/pack.lock.json`  
**Writer**: `Apply.fs` after successful extract (slice 2)  
**Readers**: `verify-pipeline.ps1` drift checks (slice 2)

## Schema (illustrative)

```json
{
  "catalog_version": "0.8.3",
  "applied_at": "2026-07-19T18:00:00Z",
  "packs": [
    {
      "name": "flutter-bloc",
      "features": [],
      "skills": ["…"],
      "rules": ["…"],
      "overlays": ["developer"]
    }
  ],
  "hashes": {}
}
```

## Behavior

1. On apply: write/replace lock from recommendation + files actually copied.
2. On verify: if lock present, flag missing skills vs lock; optionally warn if catalog
   VERSION ≠ lock.catalog_version.
3. Not required for slice 1 verify healthcheck (uses live pack.json instead).
