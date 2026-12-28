# Contract: Dashboard CLI

> The implementation part of this contract is replaced by [020](../../020-project-dashboard/spec.md): the dashboard is built into the tool, and `scripts/dashboard.ps1` only calls it.

**Command**: `agentic-tool dashboard [options]`  
**Implementation**: Prefer invoking PowerShell dashboard script (evolved
`session-ui.ps1` or `dashboard.ps1`) with repo discovery + global registry.

## Options (normative intent)

| Option | Purpose |
|--------|---------|
| `--target DIR` | Optional cwd hint; hub still loads **global** registry |
| `--port N` | Local bind port (default as today) |
| `--register PATH` | Manual add path to registry (any folder) |
| `--smoke` / `--generate-only` | Keep 007-style smoke/generate modes |
| `--serve` | Host HTTP hub (default without flags is generate-only — non-blocking) |
| `--detail DIR` | Print workspace detail (readiness, sessions, workflow twin, resume hint) |
| `--resume-run ID` | Invoke `specify workflow resume` for that run (requires `--detail`) |
| `--resume-input key=value` | Verdict/input for resume (default `spec_verdict=approve`) |

## Views

1. **Home** — registered workspaces (informed list fields); path links to detail.
2. **Workspace detail** — richer fields + Spec Kit readiness + workflow run + resume UI
   (`/ws?path=…`, offline HTML under `.session-ui/workspaces/`).
3. **Sessions** — list under selected workspace `_code_agent/` with twin columns; deep
   browse via `session-ui.ps1 -RepoRoot`.

## Behaviors

1. Auto-register current target on install/apply when missing from registry.
2. Soft-fail per workspace/session; redact secret-looking keys (session-ui).
3. Sync twin `workflow.status` from `.specify/workflows/runs/{run_id}/state.json` when
   rendering detail.
4. Resume action (HTTP `/resume` or `--resume-run`) refreshes session twins after invoke.
5. Deprecation: bare `session-ui.ps1` MAY shim to dashboard for one release.
