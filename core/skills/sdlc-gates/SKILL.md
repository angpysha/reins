---
name: sdlc-gates
description: Gate and publish scripts (validate-requirements, validate-design, validate-tasks, dev and test gate, publish-sdlc) and how to call them. Load when you run or self-check a phase gate.
disable-model-invocation: true
---

# SDLC gate scripts

Scripts are installed once at `.agents/scripts/sdlc-gates/` (stable path, same for every agent).
Project values (build, test, paths) come from `pipeline.manifest.json` `gates.*`.
Pass the session code for gates that read working docs from `_code_agent/{session}/`.

| Role | Gate | Command | Exit |
|------|------|---------|------|
| requirements | requirements | `pwsh .agents/scripts/sdlc-gates/validate-requirements.ps1 "_code_agent/{session}/artifacts/sdlc/requirements/REQ-{id}-*.md"` | 0 = pass |
| design | design | `pwsh .agents/scripts/sdlc-gates/validate-design.ps1 {id} -Session {session}` | 0 = pass |
| planning | tasks | `pwsh .agents/scripts/sdlc-gates/validate-tasks.ps1 {id} -Session {session}` | 0 = pass |
| implement | dev | `pwsh .agents/scripts/sdlc-gates/run-dev-gate.ps1` (manifest `gates.dev`) | 0 = pass |
| test | test | `pwsh .agents/scripts/sdlc-gates/run-test-gate.ps1` (manifest `gates.test`) | 0 = pass |
| docs | publish | `pwsh .agents/scripts/sdlc-gates/publish-sdlc.ps1 -Session {session}` (`-DryRun` to preview) | 0 = ok |

- Workspace with a repo table: `run-dev-gate.ps1` and `run-test-gate.ps1` run the own command of every listed repo in its
  folder, then the workspace's command once, and name each result by repo; one failure fails the gate. `-Repo <id>` runs one
  repo: its command, else the workspace's in the workspace folder. The dev gate scans each repo it covers for secrets.
- A workspace command that is a script of a pack (`dotnet-unit-tests.ps1`) works on one repo at a time: the gate gives it the
  folder in `REINS_REPO_FOLDER` and runs it for each repo without a command of its own, not once for the workspace. A result
  line says when the workspace's command was used, and when it may not cover the repo: then its OK proves nothing for it.
- A non-zero exit means the phase is not done: fix and re-run; do not hand off on red.
- `/speckit.analyze` (and `/speckit.checklist`) run before the matching gate; a gate never passes on a red analyze.
- Publish only after the human approved the final gate.
