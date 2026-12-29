---
name: implement-steps
description: Phase 7 steps 7.1 to 7.9 with exit criteria, plus the short and micro flow. Load at the start of every implementation task.
applies_to: [implement]
---

# Phase 7 steps

| Step | Action | Exit |
|------|--------|------|
| **7.1 Comprehend & Plan** | Read task + AC; use **code-search** (MCP first) for existing code; draft code plan | Covers every AC |
| **7.2 Impact analysis** | File map in code plan: add/modify/delete + why | No TBD paths |
| **7.3 Solution check** | Self-critique: will this solve it? Mermaid change flow in plan | **Go** or loop to 7.1 |
| **7.4 Write code** | Minimal diff per file map | Builds (`build.command`) |
| **7.5 Unit tests** | Happy path + obvious edges | Tests cover change |
| **7.6 Integration tests** | Only if API/data/external I/O touched; else log `not required`. For APIs, smoke-test the running local server with **`api-local-test`** (mcp2cli) | Per file map |
| **7.7 Polish** | Warnings, linters, formatter | Zero new warnings |
| **7.8 Dev gate** | `.agents/scripts/sdlc-gates/run-dev-gate.ps1` + tests | All green or loop to 7.4 |
| **7.9 Handoff** | Update `br` issue; return to coordinator | Issue updated, **not** closed |

**Card of a repo** (the brief has a `Repo:` line): the code is in that folder, a git repository of its own.

- Run `git` and search for code there. Paths in the handoff stay relative to the workspace.
- Build, test and format with the commands of the brief, each in the folder it names. They replace `build.command`,
  `test.command` and `format.command`, and the scripts, wherever a module names those.
- A command marked as one that may not cover this repo is the workspace's: look at what it built or tested, and say in the
  summary of the handoff whether that was this repo.
- 7.8 is both gate scripts with `-Repo <id>`, as the brief names them, run in the workspace folder: they run that repo's
  build and tests and scan that repo for secrets.
- Load only modules of the packs the brief names and of the core; a module of another stack is refused at `step done`.
- Do not change another repo: `step done` refuses it. Say in the handoff what is needed there.

**Card that declares no files** (the brief lists the repos to choose from): find out from the task and the findings which
repo the work is in, then work by the rules above with that id. Prefer one repo; name in the handoff each repo you changed.

**Short / micro flow:** 7.1–7.4 + 7.5 (required) + 7.7 + 7.8 + 7.9 — skip 7.6.
