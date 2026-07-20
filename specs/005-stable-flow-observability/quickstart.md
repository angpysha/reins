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

## Slice 2 checks

### F. Pack lock on apply

```bash
agentic-tool install --target /tmp/p005-s2 --host cursor
# write recommendation with pack (e.g. dotnet-minimal), point pipeline.home at catalog
agentic-tool apply --target /tmp/p005-s2
test -f /tmp/p005-s2/.agents/pack.lock.json
# assert packs[].skills / catalog_version present
agentic-tool sync --target /tmp/p005-s2 --host cursor
pwsh /tmp/p005-s2/.agents/scripts/verify-pipeline.ps1 /tmp/p005-s2
# OK pack.lock.json + OK pack.lock skill lines
# remove a locked skill → MISS pack.lock skill: …
# mutate lock catalog_version → WARN pack.lock catalog_version drift
```

### G. Session events

```bash
cd /tmp/p005-s2
agentic-tool checkpoint event {session} lane --agent coordinator \
  '{"flow":"short","lane_decision_source":"human_accepted_proposal"}'
agentic-tool checkpoint gate {session} pass requirements
agentic-tool checkpoint event {session} agent_switch --agent coordinator \
  '{"from":"coordinator","to":"developer","phase":"7"}'
# assert _code_agent/{session}/events.jsonl has type=lane|gate|agent_switch lines
```

Expected: lock written on apply; verify compares disk to lock; typed events appendable.

## Related contracts

- [manifest-merge.md](./contracts/manifest-merge.md)
- [session-state.schema.md](./contracts/session-state.schema.md)
- [lane-proposal-card.md](./contracts/lane-proposal-card.md)
- [pack-lock.schema.md](./contracts/pack-lock.schema.md)
