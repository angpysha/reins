# Quickstart Validation: 005 Stable Flow

## Prerequisites

- Branch `ai-pipleine-refactor`
- `pwsh`, `dotnet` (for tool)
- Spec: `specs/005-stable-flow-observability/`

## Slice 1 checks

### A. Manifest preserve

```bash
# In a temp empty repo after building/installing agentic-tool locally:
agentic-tool install --target /tmp/p005 --host cursor
# assert pipeline.manifest.json has spec_kit
# create minimal recommendation with one pack + agents, then:
agentic-tool apply --target /tmp/p005
# assert ready manifest still has spec_kit.enabled
pwsh /tmp/p005/.agents/scripts/verify-pipeline.ps1 /tmp/p005
```

Expected: verify PASS or WARN only for missing `.specify`; **not** silent loss of Spec Kit config.

### B. Beads rule on client

```bash
test -f /tmp/p005/.agents/rules/beads.mdc
rg -n 'never' /tmp/p005/.agents/agents/coordinator.md | head
```

Expected: rule present; coordinator hard-lock text present; verify OK lines for beads.

### C. Skill healthcheck

Apply with pack `flutter-bloc` (or `dotnet-minimal`); remove one skill dir under
`.agents/skills/` deliberately; re-run verify → **named** missing skill/pack error.

### D. Session + lane (playbook)

1. Point coordinator at a ready repo with Spec Kit feature dir.
2. Start SDLC without lane → must show lane proposal card; no `flow` in state.
3. Reply `short` → `state.json` has `lane_status=confirmed`, `flow=short`,
   `feature_directory` set; session exists under `_code_agent/`.

### E. Constitution

`.specify/memory/constitution.md` Principle V states propose + human confirm (after amend).

## Slice 2 checks (later)

- `.agents/pack.lock.json` written on apply
- `events.jsonl` gains lane/gate lines after confirm/gate

## Related contracts

- [manifest-merge.md](./contracts/manifest-merge.md)
- [session-state.schema.md](./contracts/session-state.schema.md)
- [lane-proposal-card.md](./contracts/lane-proposal-card.md)
- [pack-lock.schema.md](./contracts/pack-lock.schema.md)
