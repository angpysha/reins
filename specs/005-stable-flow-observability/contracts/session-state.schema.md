# Contract: Session State Schema

**Path**: `_code_agent/{session}/state.json`  
**Consumers**: coordinator, checkpoint resume, verify (optional), future 007 UI

## Minimum slice 1 example

```json
{
  "session": "20260719-stable-flow",
  "feature_directory": "specs/005-stable-flow-observability",
  "branch": "ai-pipleine-refactor",
  "lane_status": "pending_human_decision",
  "phase": "1-intake",
  "owner_agent": "coordinator",
  "spec_kit": {
    "enabled": true,
    "feature_directory": "specs/005-stable-flow-observability",
    "constitution": ".specify/memory/constitution.md"
  },
  "created": "2026-07-19"
}
```

## After human lane confirm

```json
{
  "lane_status": "confirmed",
  "flow": "fast",
  "lane_decision_source": "human_accepted_proposal"
}
```

## Twin IDs

1. Session → feature: `feature_directory` / `spec_kit.feature_directory`
2. Feature → session: `.specify/feature.json` points at feature dir; optional
   `specs/{feature}/.session` or session field `latest_session` written by coordinator
   (choose one in implement; prefer writing `latest_session` into feature-local
   `.specify` sidecar only if clean — otherwise document “latest by mtime under
   `_code_agent` matching feature_directory”)

## Forbidden

- Secrets, PATs, raw tokens
- Setting `flow` without confirmation
