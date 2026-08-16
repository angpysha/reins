# Contract: Critique Command (Readonly)

**Command**: `speckit.design-context.critique`  
**File**: `speckit-tools/extensions/design-context/commands/critique.md`  
**Helper**: `core/skills/design-context/scripts/Test-PlanSufficiency.ps1`

## Invariants

- **No repo writes** (including no "helpful" checklist files).
- **No mutating agents** (must not invoke implement, tasks, scan, or beads commands).
- **Propose only**: sufficient vs insufficient, reasons, recommended next command.
- Exit of the helper is **0** even when insufficient (must not fail the Spec Kit phase).

## Protocol

1. Resolve `FEATURE_DIR`.
2. Run `Test-PlanSufficiency.ps1` (see [sufficiency-cli.md](./sufficiency-cli.md)).
3. Optionally skim plan + pack to add human-readable gap notes (still no writes).
4. Emit:

```text
STATUS: sufficient|insufficient|blocked
REASONS:
- …
RECOMMEND: none|scan|scan+grill
```

5. If insufficient or blocked, tell the operator **not** to start another agent yet; recommend `/speckit.design-context.scan` (and grill when forks/seams are unclear).
6. If a third-party critic extension is installed, mention it as an **optional extra** readonly pass — do not replace this command.

## Hook presentation

Optional hook copy (after_plan / before_tasks) MUST include that the step is readonly and may recommend scan. Slash form: `/speckit-design-context-critique`.
