# Quickstart: Design-Context Extension

**Feature**: `013-speckit-design-context`  
**Purpose**: Validate install, readonly critique, and scan-pack writes without touching application source.

Repo root = pipeline catalog. Spec Kit must already be initialized (`.specify/`).

## A. Install

```bash
agentic-tool speckit-packages list --target .
# Expect a line: PACKAGE: design-context kind=extension source=local extensions/design-context

agentic-tool speckit-packages install --target . --id design-context
specify extension list
# Expect design-context listed
```

Or:

```bash
specify extension add --dev speckit-tools/extensions/design-context
```

## B. Sufficiency helper (readonly)

```powershell
pwsh core/skills/design-context/scripts/Test-PlanSufficiency.ps1
# Expect FEATURE_DIR, STATUS, REASONS, RECOMMEND
# Expect process exit 0 even when STATUS is insufficient or blocked
```

On a feature **without** `design-context.md`: `STATUS: insufficient` and `RECOMMEND: scan` (or `blocked` if no `plan.md`).

## C. Critique writes nothing

```bash
git status --short
# note dirty set
# Run /speckit.design-context.critique in the agent (or simulate: helper only)
git status --short
# Expect no new files from the helper; critique command must not add files either
```

## D. Scan pack (agent)

With a feature that has `plan.md`:

1. Run `/speckit.design-context.scan`
2. Expect `specs/<feature>/design-context.md` with required sections
3. Expect ADRs under `docs/adr/` and/or RFCs under `specs/<feature>/rfcs/` when forks exist
4. `git diff --stat` shows **no** application source under `src/` except `Apply.fs` alwaysSkills if that change is part of this feature's own implementation — for a **consumer** repo, scan must not touch `src/`

## E. Optional hooks

After `/speckit.plan`, agent should present an **optional** after-plan hook for `/speckit-design-context-critique`. Declining must not fail plan. Before `/speckit.tasks`, the same optional before-tasks hook should recommend scan if STATUS is insufficient.

## F. Always-on skill after apply

```bash
# After agentic-tool apply on a target repo
test -f .agents/skills/design-context/SKILL.md
```

## Contracts

- [extension-manifest.md](./contracts/extension-manifest.md)
- [scan-command.md](./contracts/scan-command.md)
- [critique-command.md](./contracts/critique-command.md)
- [design-context-pack.md](./contracts/design-context-pack.md)
- [sufficiency-cli.md](./contracts/sufficiency-cli.md)
