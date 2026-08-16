# Contract: Host sync preserve

**Feature**: `012-preserve-user-overlays`  
**Scripts**: `scripts/lib/PipelineScripts.ps1` (`Copy-Tree`), `scripts/sync-to-host.ps1`

## Required semantics

`Copy-Tree -Source S -Destination D` MUST:

1. Ensure `D` exists.
2. Recursively copy/update all files and directories from `S` into `D` (overwrite same relative paths).
3. **MUST NOT** delete children of `D` that do not exist under `S` (merge, not mirror wipe).

Exclude-dir behavior for `available` / `archive` may still skip copying those names from source; it MUST NOT be used as a license to delete unrelated destination-only user trees.

`Link-Tree` (symlink/junction entire subtree): destination is replaced by a link to source — host-only files under the old destination are removed by link replacement. Mitigation:

- Prefer documenting that multi-host link mode projects `.agents` as source of truth; user artifacts SHOULD live under `.agents` so they appear through the link; **and**
- Before `Link-Tree`, if destination exists as a real directory with destination-only user artifacts, either refuse with a warning to migrate into `.agents`, or merge those artifacts into `.agents` first when preserve mode was used on apply.

v1 minimum: **fix non-link `Copy-Tree` wipe** (primary macOS/Linux single-host path). Link mode: detect destination-only skills/agents/hooks and print WARN listing them before replace; if `AGENTIC_SYNC_PRESERVE=1` or always: copy destination-only trees into `.agents` counterparts before linking.

## Acceptance

| Setup | After `agentic-tool sync --host cursor` |
|-------|----------------------------------------|
| User skill only in `.cursor/skills/foo` (not in `.agents`) | `foo` still present (Copy-Tree path) |
| User skill in `.agents/skills/foo` | Present under `.cursor/skills/foo` after sync |
| Package skill updated in `.agents` | Host copy reflects update |

## Out of scope

Changing which hosts are detected; Spec Kit file sync; robocopy mirror flags (`/MIR`) — do not introduce `/MIR`.
