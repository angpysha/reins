# Contract: Workspace Registry Schema

**Path**: `~/.agentic-pipeline/workspace-registry.json`  
(or `$AGENTIC_PIPELINE_HOME/workspace-registry.json` / XDG equivalent)  
**Writers**: `agentic-tool install` / `apply` / `dashboard` register  
**Readers**: `agentic-tool dashboard`, verify (optional)

## Example

```json
{
  "version": 1,
  "updated_at": "2026-08-07T20:00:00Z",
  "workspaces": [
    {
      "path": "/Volumes/CoreProjects/ai-dev-pipeline",
      "registered_at": "2026-08-07T12:00:00Z",
      "source": "install",
      "hints": {
        "name": "ai-dev-pipeline"
      }
    }
  ]
}
```

## Rules

1. `path` MUST be absolute and unique (normalize symlinks when practical).
2. Register is **idempotent** — same path updates `hints` / does not duplicate.
3. MUST NOT store secrets, PATs, skill file contents, or constitution body.
4. Manual add of non-pipeline folders is allowed (`source: manual`).
5. Missing path at read time → soft-fail row (`path_unavailable`); do not delete
   automatically in v1.
