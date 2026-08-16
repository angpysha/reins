# Contract: Branch Name Format

**Produces**: Git branch name string  
**Consumers**: `branch-format` skill script, agents, humans

## Pattern

```text
{type}/{week}-{slug}
```

| Segment | Pattern | Example |
|---------|---------|---------|
| `type` | `feature\|fix\|chore\|docs\|refactor\|test\|spike` | `feature` |
| `week` | `\d{2}` (ISO week, zero-padded) | `33` |
| `slug` | `[a-z0-9]+(-[a-z0-9]+)*` | `speckit-branch-format` |

Full regex (illustrative):

```text
^(feature|fix|chore|docs|refactor|test|spike)/[0-9]{2}-[a-z0-9]+(-[a-z0-9]+)*$
```

## Examples

| Input | Output |
|-------|--------|
| type=feature, desc="Spec Kit Branch Format", week=33 | `feature/33-speckit-branch-format` |
| type=fix, desc="payment timeout", week=3 | `fix/03-payment-timeout` |
| type=spike, desc="Redis cache POC", week=52 | `spike/52-redis-cache-poc` |

## Non-goals

- Spec directory path MUST NOT use this pattern (no `/` in `specs/` folder names).
- Script MUST NOT auto-rename remote branches.
