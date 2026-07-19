# Data Model: Stable Flow, Sessions & Stack Skills

## Entities

### SessionState (`_code_agent/{session}/state.json`)

| Field | Type | Required | Notes |
|-------|------|----------|-------|
| session | string | yes | Session id |
| feature_directory | string | yes* | Spec Kit path e.g. `specs/005-…` (*required when Spec Kit enabled) |
| branch | string | yes | Git branch |
| lane_status | enum | yes | `pending_human_decision` \| `confirmed` |
| flow | enum? | when confirmed | `spike\|micro\|short\|fast\|full` |
| lane_decision_source | enum? | when confirmed | `human_explicit` \| `human_accepted_proposal` |
| phase | string | recommended | Current phase id/name |
| owner_agent | string | recommended | e.g. `coordinator` |
| blockers | string[] | optional | Human-readable |
| last_gate | object | optional | `{ name, result, at }` |
| spec_kit | object | recommended | `{ enabled, feature_directory, constitution? }` |
| created / updated | ISO string | recommended | |

**Validation**: Must not set `flow` while `lane_status=pending_human_decision`.
Must not store secrets.

### LaneProposal (ephemeral / session artifact)

| Field | Type | Notes |
|-------|------|-------|
| recommended | lane enum | Cheapest safe |
| alternatives | lane[] | With short why |
| rationale | string | Why recommended |
| relative_cost | string | Phases / effort — not tokens |
| risks_if_wrong | string | |

### PackSkillExpectation (verify input)

| Field | Type | Notes |
|-------|------|-------|
| pack | string | Pack name |
| skills | string[] | From pack.json / copy set |
| rules | string[] | Optional |
| features | string[] | Optional features applied |

### PackLock (slice 2) — `.agents/pack.lock.json`

| Field | Type | Notes |
|-------|------|-------|
| catalog_version | string | Tool VERSION at apply |
| applied_at | ISO string | |
| packs[] | objects | name, features, skills, rules, overlays |
| hashes | map | Optional content hashes |

### SessionEvent (slice 2) — `events.jsonl` line

| Field | Type | Notes |
|-------|------|-------|
| at | ISO string | |
| type | enum | `lane` \| `gate` \| `agent_switch` \| `phase` \| … |
| agent | string? | |
| payload | object | Non-secret |

## Relationships

- SessionState.feature_directory → Spec Kit feature dir; reverse: feature.json /
  optional `latest_session` pointer (twin ids)
- PackSkillExpectation derived from recommendation + pack.json; PackLock freezes it
- LaneProposal → SessionState only after human confirmation

## State transitions

```text
lane_status: pending_human_decision --human confirms--> confirmed (+ flow set)
manifest.status: needs_adapt --apply--> ready (spec_kit preserved)
session: missing --SDLC start--> created (before specialists)
```
