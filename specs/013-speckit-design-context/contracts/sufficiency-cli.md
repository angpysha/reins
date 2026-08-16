# Contract: Sufficiency CLI

**Script**: `core/skills/design-context/scripts/Test-PlanSufficiency.ps1`  
**Used by**: critique command (readonly)

## Invocation

```powershell
pwsh core/skills/design-context/scripts/Test-PlanSufficiency.ps1 [-FeatureDir PATH]
```

If `-FeatureDir` omitted, resolve via `.specify/feature.json` `feature_directory` (relative to repo root).

## Output (stdout)

```text
FEATURE_DIR: /abs/path/specs/NNN-slug
STATUS: sufficient|insufficient|blocked
REASONS:
- plan.md missing
- design-context.md missing
- plan.md contains NEEDS CLARIFICATION
- open blockers in design-context.md
RECOMMEND: none|scan|scan+grill
```

## Heuristics

| Condition | STATUS | RECOMMEND |
|-----------|--------|-----------|
| No feature dir or no `plan.md` | `blocked` | none (tell operator to plan first) |
| Any insufficiency reason below | `insufficient` | `scan` or `scan+grill` if plan has "instead of" / alternatives language without `docs/adr` or `rfcs/` links |
| Pack present, no `NEEDS CLARIFICATION`, no open blockers | `sufficient` | `none` |

Insufficiency reasons (any one is enough):

- `design-context.md` missing
- `plan.md` matches `NEEDS CLARIFICATION` (case-sensitive token used by Spec Kit plan template)
- Pack contains a list item under Open blockers that is not `deferred-by-operator`

## Exit code

Always **0** (including blocked/insufficient). Non-zero only on script/runtime errors (missing pwsh, unreadable file). Critique must not fail the Spec Kit phase via this helper.

## Writes

None.
