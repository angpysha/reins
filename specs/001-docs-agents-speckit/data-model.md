# Data Model: Docs & Agents → Spec Kit Canonical

## Entities

### PhaseCommandMapEntry

| Field | Description |
|-------|-------------|
| phase | Pipeline phase number/name |
| agent | Owning specialist or coordinator |
| speckit_command | `/speckit.*` or `—` |
| canonical_artifact | e.g. `spec.md`, `plan.md`, `tasks.md`, constitution |
| lane_notes | Which lanes include this phase |

**Validation**: Exactly one row per phase; no conflicting commands across published copies.

### AgentPersonaRef

| Field | Description |
|-------|-------------|
| name | e.g. `developer` |
| path | `core/agents/{name}.md` |
| phases | Phases owned |
| speckit_pointer | Short pointer to map + commands |

**Validation**: Pointer must not redefine golden rule at length; must match map.

### ManifestSpecKitBlock

| Field | Description |
|-------|-------------|
| enabled | bool |
| integration | host integration id |
| dir | `.specify` |
| specs_dir | `specs` |
| constitution | path to constitution |

**State**: Present on install stub → **must remain** after apply ready rewrite.

### DocNavNode

| Field | Description |
|-------|-------------|
| path | docs path |
| role | `navigation` \| `reference` \| `historical` |
| links_to_map | bool |

### LaneSpecKitMinimum

| Field | Description |
|-------|-------------|
| lane | spike\|micro\|short\|fast\|full |
| commands | Ordered minimum Spec Kit commands |
| skipped_phases | Phases not run |

## Relationships

- PhaseCommandMapEntry 1—* referenced by AgentPersonaRef and DocNavNode
- ManifestSpecKitBlock configures whether PhaseCommandMapEntry is enforced or DEGRADED
- LaneSpecKitMinimum filters PhaseCommandMapEntry by lane

## State transitions

```text
manifest.status: needs_adapt --apply--> ready
spec_kit block: stub present --apply--> MUST still present (fix)
doc.role: reference --banner--> historical (optional)
```
