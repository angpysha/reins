# Tasks: Project Dashboard

- [x] T001 021 step 1: repo table, `reins repos`, verify (needed first)
- [x] T002 `HubData.fs`: the hub document (FR-001 to FR-015)
- [x] T003 `Dashboard.fs`: `--json`, `--smoke`, `--detail`, `--generate-only`, `--serve` in-process; `scripts/dashboard.ps1` becomes a thin call of `reins dashboard` (FR-008, FR-021 to FR-024)
- [x] T004 `web/`: the interface (FR-016 to FR-020, FR-024)
- [x] T005 Packaging and CI: build the page, ship it, fail packing without it (FR-025)
- [x] T006 Contract parity: the web fixture and the F# document have the same fields
- [x] T007 Help, `docs/reference/cli.md`, `docs/install.md`, README
- [x] T008 Check in a browser: live and from disk, light and dark, narrow and wide, SC-001 to SC-005
- [ ] T009 Windows: serve and generate on a real machine

Stage 2, usage and cost:

- [x] T010 Chat id and mark per attempt in the run record and in the start text of every agent, first card and retry, every host adapter (FR-026)
- [x] T011 `Usage.fs`: readers for Claude Code and Copilot CLI, linking, `usage.json`, `reins usage collect` and `reins usage show`, the call in `step done` (FR-027 to FR-031)
- [x] T012 Price table and dollars (FR-032)
- [x] T013 Hub document with usage (FR-033, FR-035), limits (FR-036)
- [x] T014 `web/`: usage page and the parts on the workspace and session pages (FR-034, FR-035)
- [ ] T015 Check on real local logs, numbers only; Copilot CLI with a real run; Windows with T009
  - Done 2026-12-24, Claude Code: two spike sessions with parallel cards and one agent outside `reins`, all started from one real chat. Both cards were linked `exact`, an advisor model inside a card included. Cards and orchestration equal a separate count of the logs in calls and in every kind of token; the outside agent was not counted. The agents ran as general agents with the card's prompt, not as the named agents of the project, and no attempt was refused, so a real retry is still open.
  - Done 2026-12-24, Copilot CLI 1.0.115 offline (`COPILOT_OFFLINE`, an own settings folder, no sign-in) against a stand-in model on this machine with known token numbers: the `argv` of a card starts it in the given chat (`--session-id`) and folder (`-C`). A refused attempt and its retry were counted apart and equal the numbers the stand-in gave, a Copilot chat outside `reins` in the same folder was not counted, and a Copilot chat that ran `step next` was counted as orchestration by the rule. Without a permission flag the shell command is denied, as `docs/install.md` says.
  - Open: Copilot CLI with a real model and an account (AI credits, `--model`, whether the agent does its card well), Windows and Linux

Stage 3, tasks and agents:

- [x] T016 `UsageLogs.fs`, `Usage.fs`, `UsageView.fs`: the agents of an attempt with their names (FR-038)
- [x] T017 `HubData.fs`: the tasks of the plan (FR-037)
- [x] T018 `web/`: tabs of a session: overview, board, task graph, agents (FR-039)
- [x] T019 Check in a browser on real sessions, light and dark, narrow and wide
