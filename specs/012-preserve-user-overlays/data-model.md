# Data Model: Preserve User Overlays

**Feature**: `012-preserve-user-overlays`  
**Date**: 2026-08-16

## Entities

### PackageOwnedSet

What the current catalog refresh intends to write for a target.

| Field | Description |
|-------|-------------|
| skills | Names from always-on core skills ∪ applied pack skill dirs |
| agents | Names enabled in recommendation / core agent list being copied |
| rules | Rule file basenames from core + applied packs/features |
| hooks | Empty today (catalog does not own host hooks); reserved |

**Validation**: Built from `pipelineHome` + recommendation JSON; case-insensitive name compare on Windows-safe `OrdinalIgnoreCase`.

### UserArtifact

A project-local overlay detected as user-created.

| Field | Description |
|-------|-------------|
| kind | `skill` \| `agent` \| `hook` \| `rule` |
| name | Stable identity (skill dir name, agent stem, rule filename, hook path key) |
| path | Absolute or target-relative path to file/dir |
| root | `agents` \| `cursor` \| `claude` \| `windsurf` (where found) |
| collision | `true` if `name` ∈ package-owned set for that kind |
| marker | Optional `.hand-added` present |

**Validation**: Must exist on disk at detection time; duplicate path→same artifact collapsed.

### PreserveDecision

| Field | Description |
|-------|-------------|
| mode | `preserve` \| `discard` |
| source | `default` \| `prompt` \| `flag` |
| collisionsPolicy | `keep_user` \| `take_catalog` (default `keep_user` when mode=preserve) |

**State**: Chosen once per `apply` run before writes; immutable for that run.

### OverlayStash

Temporary backup for restore-after-write / failure recovery.

| Field | Description |
|-------|-------------|
| runId | UTC timestamp or GUID |
| stashRoot | `.agents/.overlay-stash/<runId>/` |
| manifest | List of `{ kind, name, relativePath, contentHash }` |
| createdAt | ISO timestamp |
| status | `open` \| `restored` \| `abandoned` |

**Transitions**:

```text
(none) --detect+preserve--> open --success restore--> restored --> delete stash
                         \--failure--> open (kept) + operator message
discard path --> (no stash) or abandoned
```

**Validation**: Manifest paths must be under target; refuse to stash secrets labeled paths is N/A (no secret scanner required in v1); never commit stash contents in docs examples with real secrets.

### RefreshRun (conceptual)

| Field | Description |
|-------|-------------|
| target | Project root |
| catalogVersion | From `VERSION` |
| detected | UserArtifact[] |
| decision | PreserveDecision |
| stash | OverlayStash? |
| syncAfter | Whether operator will run sync (documented; apply itself may not invoke sync) |

## Relationships

```text
PackageOwnedSet --classifies--> UserArtifact (collision or user-only)
PreserveDecision --controls--> whether UserArtifact is stashed/restored
OverlayStash --contains copies of--> UserArtifact paths
RefreshRun --has one--> PreserveDecision
RefreshRun --has many--> UserArtifact
```

## Invariants

1. Default `PreserveDecision.mode` is `preserve`.
2. User-only artifacts (not collision) are never deleted when mode=preserve.
3. Collision + preserve + keep_user ⇒ post-refresh content equals pre-refresh for that path (byte-identical for files; recursive for skill dirs).
4. Package-owned non-preserved paths update to catalog content (SC-005).
5. Host sync must not remove host-only user artifacts when projecting `.agents` → host.
