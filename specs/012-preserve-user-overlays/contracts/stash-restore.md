# Contract: Stash and restore

**Feature**: `012-preserve-user-overlays`

## Location

```text
<target>/.agents/.overlay-stash/<runId>/
  manifest.json
  files/...   # mirrored relative paths from target root
```

`runId`: `yyyyMMddTHHmmssZ` or GUID. Stash root MUST be gitignored via existing `.agents` ignore patterns if not already; add ignore entry if needed so stashes are not committed accidentally.

## manifest.json (schema)

```json
{
  "runId": "20260816T163000Z",
  "createdAt": "2026-08-16T16:30:00Z",
  "status": "open",
  "artifacts": [
    {
      "kind": "skill",
      "name": "my-custom-skill",
      "relativePath": ".agents/skills/my-custom-skill",
      "contentHash": "sha256:…",
      "collision": false
    }
  ]
}
```

## Algorithm

1. **Detect** user artifacts (ownership contract).
2. **Decide** preserve vs discard (CLI contract).
3. If discard → skip stash; proceed with catalog writes (collision overwrites allowed).
4. If preserve:
   - Copy each artifact into stash `files/` mirroring `relativePath`.
   - Write `manifest.json` with hashes.
   - Perform catalog writes **skipping** preserved collision paths (or write-then-restore).
   - **Restore** from stash onto target paths.
   - Verify hashes match manifest; on mismatch → fail, keep stash, print paths.
   - On success → set status `restored` and delete stash directory.
5. If crash mid-run → leave `status: open` stash; message:

```text
ERROR overlay preserve incomplete. Stash kept at:
  .agents/.overlay-stash/<runId>/
Re-run restore manually or re-run apply after inspecting paths listed in manifest.json.
```

## Restore-only (failure recovery)

v1 may expose internal helper or document manual copy from stash `files/` back to target. Optional CLI `agentic-tool apply --restore-overlays <runId>` is nice-to-have, not required for MVP if message includes clear copy instructions.
