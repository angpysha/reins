# pipeline-setup: prerequisites, packs, doctor and failures (detail)

Read this module at steps 0, 1a and 2a of `SKILL.md`. The rules of `SKILL.md` apply: show the exact command, wait for the yes, record the answer. The three commands here are read-only and need no yes.

## Prerequisites (step 1a)

`reins setup prereq` checks every tool of `core/tools.yml` (and the packs' and the project's) for this OS: git, pwsh, Spec Kit (`specify`), `uv` (only runs the `specify` line), the tracker, gitleaks, the host CLI and the code-search tools. Output: `NEEDS ATTENTION prereq: required tool '<id>' is <status>` and `command: <install line of this OS>` for a missing required tool, `info` for an optional one. Exit 1 when a required tool is missing. `--json` gives the same as `items` (`step`, `state`, `detail`, `command`).
- The install lines are the human's to run, in their own terminal. You never run an install line, and you install nothing system-wide.
- Show required tools first. After the human says they ran them, run `reins setup prereq` again.
- Spec Kit missing does not stop install: say that Spec Kit is DEGRADED (`/pipeline-adapt` sets `spec_kit.enabled: false`) until `specify` is on PATH.
- A line that is prose and not a command (for example "See https://...") is shown as it is.

## Packs (step 2a)

`reins setup packs` is evidence, not a recommendation: for every pack of the catalog whose `signals` match, the files (up to three per signal, project-relative; `node_modules`, `bin`, `obj`, `.git` and the tool folders are skipped) or the phrases of `PROJECT.md` that matched, and the same for the pack's optional features. It also shows the manifest status and the packs of the current recommendation.
1. Show it. Add your own reading with the scoring rules of the `stack-selector` agent (one runtime pack, add-on packs with enough evidence); say which evidence is thin.
2. Ask the human to confirm packs and features. Record `--step packs --answer yes|no --recommended "<packs you proposed>"`.
3. On yes run `/pipeline-adapt` (`packs=<..> features=<pack:f1+f2> yes=true` only after the human confirmed). It runs `reins recommend` (the only writer of the recommendation) and `reins update`. A refusal of `reins recommend` is shown, fixed with the human, retried.
4. Afterwards `reins skills add` works: the project is adapted. Mark `fail` with next `/pipeline-adapt mode=init` if it is not.
No pack matches (greenfield, an unusual stack): ask the human which pack from `reins recommend --list` fits, or `skip`.

## Doctor (step 0)

`reins setup doctor [--json] [--folders a,b]` is read-only. It checks: install against the tool's catalog version, tools (required missing = attention, optional = info), whether the project is adapted (recommendation present, manifest status not `needs_adapt`), undecided old skills (only with `--folders`), memory index freshness, code map, the semantic index (its build is the human's) and failures left by the last setup run. A step in order is not listed in the text output (`state: ok` in JSON). Exit 0 when nothing needs attention, 1 otherwise.
- It does not run `reins verify`; run it yourself afterwards (read-only) and report its FAIL lines as items with their own message.
- Commands in the items are exact: `reins update --preserve-user`, `/pipeline-adapt mode=init`, `reins memory reindex`, `reins map build`, `reins semantic build --print` (the human runs the build), the tool's install line. Each still needs its yes. `human_only: true` (a lane session is open) means show it and run nothing.
- When everything is in order, say so in one line and change nothing: no record, no write, no question.

## Failure and rerun (FR-008)

A step that fails is `fail:<next command>` in `reins setup summary --write`. Stop there, print the summary, and tell the human: what was done (the `ok` steps), what failed, the command to retry. Nothing is half-written by the agent: each command is its own unit and leaves the project as it was when it refuses.
The summary is kept in `.agents/setup-summary.md` (for the human) and `.agents/setup-state.json` (for the next run). On the rerun `reins setup doctor` lists the failed step first ("failed in the last setup run") with its command; after it is retried, report only that step (`--write` keeps the other steps' earlier status as `(earlier run)`). No secret and no chat text is stored: the commands pass the secret scan.
