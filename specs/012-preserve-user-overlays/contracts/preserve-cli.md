# Contract: Preserve CLI (`agentic-tool apply`)

**Feature**: `012-preserve-user-overlays`  
**Command**: `agentic-tool apply`

## Flags

| Flag | Effect |
|------|--------|
| *(omit)* | Preserve user overlays (default) |
| `--preserve-user` | Explicit preserve (same as default) |
| `--discard-user` | Do not preserve detected user overlays; catalog ownership rules apply (user-only may be left orphaned or removed only where today’s apply already deletes — prefer leave user-only dirs unless discard explicitly clears collisions) |
| `--force` | Allow overwriting **collision** paths that would otherwise block (align with existing `.hand-added` conflict); does **not** imply `--discard-user` for non-colliding user-only names |

`--discard-user` and `--preserve-user` together → error.

## Interactive prompt (TTY only, detections &gt; 0, neither flag forcing discard)

```text
User-created overlays detected (will be preserved by default):

  skills:
    - my-custom-skill  (.agents/skills/my-custom-skill)
  agents:
    - my-helper  (.agents/agents/my-helper.md)
  hooks:
    - hooks.json  (.cursor/hooks.json)

Preserve these overlays? [Y/n]:
```

Empty input / `y` / `Y` → preserve. `n` / `N` → discard for this run.

Non-TTY: no prompt; preserve unless `--discard-user`.

## Exit behavior

| Condition | Exit |
|-----------|------|
| Preserve/restore failure after writes | Non-zero; print stash path + retry hint (FR-012) |
| Legacy `.hand-added` collision without `--force` and user chose catalog/discard inconsistently | Keep existing conflict fail-fast or unify under preserve decision — prefer: preserve mode skips catalog write (no fail); discard/`--force` overwrites |

## Help text

Document default preserve for skills, agents, hooks, and rules; point to refresh flow in `docs/install.md`.
