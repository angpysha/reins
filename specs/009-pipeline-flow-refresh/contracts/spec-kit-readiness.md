# Contract: Spec Kit Readiness

**Consumers**: `verify-pipeline.ps1`, SDLC preflight, dashboard workspace detail,
install/adapt

## Checks

| Check | How (intent) | Failure code / label |
|-------|----------------|----------------------|
| CLI installed | `specify version` succeeds | `cli_missing` |
| Workspace initialized | `.specify/` present with usable layout (templates/workflows or init marker) | `not_initialized` |
| Enabled | manifest `spec_kit.enabled` true (or default on) | if false → `degraded_disabled` (skip init) |

## Init path

When enabled and `not_initialized`:

```bash
specify init . --integration <host-from-manifest-or-cursor>
```

Install/adapt MUST attempt this when possible; otherwise fail with actionable message.

## Preflight / verify

Must print distinct findings for `cli_missing` vs `not_initialized`. Lane workflows
MUST NOT start until readiness is `ok` (unless explicitly degraded mode with stated
SPEC-KIT DEGRADED — then no `pipeline-*` run).
