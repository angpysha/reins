# Quickstart: Pipeline Flow Refresh

**Feature**: `009-pipeline-flow-refresh`  
**Date**: 2026-08-07

Validation scenarios after implement (not a substitute for `tasks.md`).

## Prerequisites

- Built `agentic-tool` from this repo (`AI_PIPELINE_HOME` set or global tool installed)
- Spec Kit CLI on PATH (`uv tool install specify-cli …` per docs)
- PowerShell Core (`pwsh`)

## Scenario A — Safe catalog refresh preserves hand-added skill

1. Create temp target; `agentic-tool install` + minimal adapt/apply so `.agents/skills`
   exists.
2. Add hand-added skill dir `.agents/skills/my-local-skill/SKILL.md`.
3. Run catalog refresh (`agentic-tool apply`).
4. **Expect**: `my-local-skill` unchanged; package skills updated; verify OK.

## Scenario B — Skill name collision

1. Create hand-added skill whose **name equals** a package skill (e.g. copy overlay).
2. Run apply **without** force.
3. **Expect**: conflict named in output; hand-added content not overwritten; non-zero
   or explicit conflict status per contract.

## Scenario C — Multi-workspace dashboard

1. Register two paths (`install`/`apply` auto-register + `--register` for a plain folder).
2. `agentic-tool dashboard --smoke` (non-interactive) or `dashboard` (HTTP hub; Ctrl+C to stop).
3. **Expect**: home lists both; unmanaged folder shows needs-install / `not_initialized`; managed row shows
   path/skills/stack/constitution; Spec Kit readiness on the row.

## Scenario D — Lane workflow short path

1. In an initialized Spec Kit repo with `pipeline-short` (or `pipeline-spike`) installed
   (`specify workflow list`).
2. Confirm lane via coordinator playbook (or simulate twin write).
3. `specify workflow run pipeline-spike -i spec="smoke spike" --json` → note `run_id`.
4. Bind twin:
   `agentic-tool checkpoint workflow-set 20260808-smoke pipeline-spike <run_id> failed`
   (use real status from JSON; create session via `checkpoint start` if needed).
5. `agentic-tool dashboard --detail <target>` → shows twin + resume CLI.
6. On pause/fail: `agentic-tool dashboard --detail <target> --resume-run <run_id>`
   or `specify workflow resume <run_id> -i …=approve --json`, then
   `checkpoint workflow-sync <session>`.
7. **Expect**: durable `.specify/workflows/runs/<run_id>/`; session twin updated; detail
   lists session + resume when status ∈ paused/failed.
8. **Headless note**: without a coding-agent integration for Spec Kit `command` steps, run
   may `failed` at first command — still validates install + twin + dashboard resume path.

## Scenario E — Spec Kit readiness

1. Target without `.specify/`: verify/dashboard → `not_initialized`.
2. Hide/rename `specify` on PATH: → `cli_missing`.
3. Run init path: → `ok`.

## Scenario F — No live legacy-discovery instructions

1. Grep docs + `core/skills/code-search` + adapt skill for required legacy-discovery steps.
2. **Expect**: zero live “run legacy-discovery” operator instructions (archive notes OK).

## Scenario G — Big bang packages present

1. After apply (with `specify` on PATH), run `specify workflow list` in the target.
2. **Expect**: `pipeline-spike`, `pipeline-micro`, `pipeline-short`, `pipeline-fast`,
   `pipeline-full` all listed (also under `.specify/workflows/` + `workflow-registry.json`).
