# Feature Specification: Project Dashboard

**Status**: Draft | **Created**: 2026-12-22 | **Depends on**: [009](../009-pipeline-flow-refresh/spec.md) (registry, hub), [014](../014-dynamic-agent-dispatch/spec.md) (run snapshot, read-only rule), [018](../018-gate-learning/spec.md) (gate decision records), [021](../021-workspace-routing/spec.md) step 1 (repo table) | **Replaces**: the HTML pages of `scripts/dashboard.ps1`

Contract: [hub-json](./contracts/hub-json.md). Tasks: [tasks.md](./tasks.md).

## Problem

`reins dashboard` prints one flat table with a row per install. It has no search, filter or grouping, it does not refresh by itself, and it does not answer the question the owner opens it for: what is running, and what is waiting on me? It knows nothing about the repositories inside a workspace.

## Terms

- **Workspace**: one `reins` install, one entry of the registry. It holds the sessions.
- **Repo**: a git repository the workspace routes work to (021). An install without a repo table has one repo, itself.
- **Session**, **gate**, **step**: as in 014.

## Requirements

### Workspaces with several repos

- **FR-001**: Each workspace shows its repos from `workspace.repos[]`: role, branch, uncommitted changes, packs, and what it depends on.
- **FR-002**: Sessions belong to the workspace. Each session and step names the repos it was routed to, and each repo shows the steps running in it now.
- **FR-003**: A step from before routing, or one that works on specs and docs only, names no repo. It is shown under the workspace and never guessed.
- **FR-004**: The dashboard has no grouping of its own: the repo table in the manifest is the only source.
- **FR-005**: A registered install that is itself a listed repo of a registered workspace is shown once, inside that workspace, with its own sessions and the note that it has its own install.
- **FR-006**: Git state is read without locking the repo (`--no-optional-locks`), with a time limit, and at most every 30 seconds per repo. When it cannot be read, the repo says so.
- **FR-007**: The status of a repo is that of the steps routed to it. The status of a workspace is that of all its sessions.

### Hub data

- **FR-008**: One document holds everything the UI shows (contract `hub-json`). It is built in-process in F#, without pwsh; the only processes it starts are the git reads of FR-006. `reins dashboard --json` prints it; `--smoke` and `--detail` text come from the same data.
- **FR-009**: Run data is the `RunView` snapshot, with the repo of each step added. Gate decisions are the counts of 018 stage 1. Agreement metrics do not exist yet and are not shown.
- **FR-010**: The status of a workspace or repo is the first that applies: `unavailable`, `failed`, `waiting_on_gate`, `in_progress`, `idle`.
- **FR-011**: A session from before 014 has no run data (`status: none`) but may have a `session_status`. It is shown as a legacy session with that status and never counts as running. A run in the lane format from before agent steps (`legacy: true`) is treated the same, whatever its engine still says. A session with neither is only listed.
- **FR-012**: The attention list holds what needs the human, across all workspaces: a gate waiting for an answer, a failed run, a refused run. Each item names workspace, repo when known, session and step, since when, and where the answer is given.
- **FR-013**: A broken workspace or repo (missing path, bad manifest, unreadable session) never breaks the document: it becomes a `problems` entry where it happened.
- **FR-014**: A workspace under a temporary directory is marked `temporary`. The UI hides these by default and says how many are hidden. Registry entries are never deleted automatically.
- **FR-015**: Skills are listed by where they are placed: shared, per agent, and the user's own.

### Interface

- **FR-016**: React, Vite and Tailwind in `web/`, the stack of `arv`'s web UI, light and dark.
- **FR-017**: Home shows the attention list first, then the workspaces, each with its repos. Search, status filter and sort.
- **FR-018**: Pages for a workspace (repos with their dependencies, sessions, skills, gate decisions), a repo (state, the sessions and steps routed to it) and a session (steps with repo, attempts, refusals and duration, gates with verdict and source, secret events, problems, report).
- **FR-019**: In serve mode the page refreshes itself every 5 seconds while it is visible. When the server stops answering, the last data stays on screen, marked as old, with its time.
- **FR-020**: Status is never shown by color alone.

### Serving and safety

- **FR-021**: No route, form or flag of the dashboard gives an answer, resumes a run, triages a finding, or runs install, update or verify; the UI shows the command to copy. Since [022](../022-approvals/spec.md) step 3 the served page may do two things more: ask for a window in which the human signs one answer to a gate or a review, and mark an item of the queue as put off. The window has an address of its own and calls the command a terminal calls; asking for it stores nothing. The page saved as a file has no server and shows commands only. Without that, `reins dashboard` writes the generated page and the registry entry of `--register`.
- **FR-022**: The server binds to 127.0.0.1 and ::1 and refuses a request whose `Host` is not its own. It answers GET and HEAD, and POST at two routes only: `/api/window` and `/api/later`, with the origin of its own page, `application/json` and at most 64 KB. A request names a workspace id and a session of the document, and a round, a gate or the number of a file, never a path; a file is given out only when it was recorded as shown and while its hash is the same (022 step 3).
- **FR-023**: `--generate-only` (still the default) writes one self-contained `.session-ui/index.html` that opens from disk with its data inside.
- **FR-024**: The page loads nothing from the network except its own server.
- **FR-025**: The package ships the built page; packing fails when it is missing. Building and testing the F# code does not need Node.

## Success criteria

- **SC-001**: In a workspace of two repos with a step running in one and a gate open, home lists the gate first, shows the workspace as waiting on a gate, that repo as in progress and the other as idle.
- **SC-002**: Opening, refreshing or generating the dashboard changes no file in any workspace or repo except `.session-ui/` of the target.
- **SC-003**: An install without a repo table is shown as one workspace with one repo and loses nothing the old page showed, except an engine run that has no session. An unfinished setup (manifest status `needs_adapt`) is a problem line.
- **SC-004**: The generated page opens from disk with no server and shows the same data.
- **SC-005**: A registry with a missing path, a broken manifest and a pre-014 session renders all three rows.

## Out of scope

- Grouping separate installs into a project. Decided and withdrawn on 2026-12-22: `reins` is installed once per workspace instead.
- Editing the repo table in the UI: `reins repos` (021).
- Triage in the UI: 017 T018, blocked on its Q1.
- Agreement metrics and shadow predictions: 018 stages 2 and 3.
- Tokens and cost in stage 1: they are stage 2 below, which also collects them (006).

## Stage 2: usage and cost (owner's request, 2026-12-23)

The owner wants analytics and control over what the agents spend, in tokens or in the credits of the host. Contract: [usage-json](./contracts/usage-json.md).

### What the hosts leave (measured on one Mac, 2026-12-23)

| Host | Tokens | Cost |
|---|---|---|
| Claude Code | per model call in the transcripts, subagents in files of their own | no bill; `cost-state` records hold the host's own estimate at list price, incomplete and without a split by agent |
| Copilot CLI (1.0.114 and later) | per model call in `session.usage_record`, which equals the totals at `session.shutdown` | AI credits per call, `copilotUsage.totalNanoAiu` / 1e9. The field `cost` is a multiplier of premium requests, not a cost |
| Copilot in VS Code, Cursor | none that can be relied on | none |

### Collecting

- **FR-026**: `step next` and `step done` store in the run record, per attempt, the id of the host chat they run in and a random mark. The mark stands in the text the agent is started with, also when a retry goes to an agent that is already running.
- **FR-027**: `reins usage collect [<session>]` reads the logs of the host and writes `usage.json` into the session folder. `step done` does the same for its session, within 2 seconds; when it fails or is late, the step is not affected and the next call catches up. Nothing else writes the file. It is needed because hosts delete their logs (Claude Code after 30 days by default).
- **FR-028**: Only numbers, model names, times and ids are taken from a log, and the short name an agent was started with (FR-038). No text of a message is stored, printed or logged. Only chats that a run record, or for an older run the per-user state of its session, names are opened.
- **FR-029**: Every amount belongs to one of: an attempt of a card (`link: exact` by its mark, or for an attempt from before there were marks by the folder of its card in the prompt, `by_time` when a chat is known but the mark is not found), the orchestration of the session (the main chat while the session was open, never split over cards), or it is not counted. Work outside `reins` is not shown.
- **FR-030**: A model call counts once. Claude Code: by `message.id` over all files, the line with the most output tokens; separate `advisor_message` iterations are added at their own model; `<synthetic>` is skipped. Copilot CLI: by `usageId`; the shutdown totals are only a check.
- **FR-031**: Every figure says `measured`, `estimated` or `unavailable`. Missing data is never zero.
- **FR-032**: Copilot credits are shown as the host logged them. Dollars of Claude Code are calculated from `core/pricing/anthropic.yml` (model, valid from, rates per kind of token, limits, source URL) and are called an estimate at API list price, not a bill. An unknown model has tokens and no dollars. Credits and dollars are never added up.

### Showing

- **FR-033**: The hub document carries the usage of every session, step and attempt, and sums per workspace, repo, agent, model and day. The dashboard reads `usage.json` only, never a host log.
- **FR-034**: A usage page with a period, by workspace, repo, agent and model: tokens (input, cache read, cache write, output), credits and estimated dollars in separate columns, what later attempts cost, and the most expensive sessions and steps. The pages of a workspace and a session show their own part.
- **FR-035**: A sum that lacks data says how many of its cards have none.
- **FR-036**: `usage.limits` in the manifest (`session_tokens`, `session_usd`, `session_credits`) gives a warning in `step next`, in `reins runs` and in the attention list. It stops nothing.

### Tasks and agents of a session (stage 3)

- **FR-037**: The hub document carries the tasks of the accepted plan: title, files, repo, state and what each waits for. An order comes from the tracker's exported issues or from a card `step next` held back; it is never guessed. Nothing is started to find it out.
- **FR-038**: Each attempt names the agents that worked on it: the one of the card and those it started, each with type, parent, times and amounts. The short name an agent was started with (`description` of Claude Code, a few words) is kept in `usage.json`: one line, at most 120 characters. One that looks like a secret is left out. The prompt is never kept.
- **FR-039**: The page of a session has tabs: the overview (all of FR-018, unchanged), a board of the tasks, a graph of the tasks, and the agents with the history of their work. The new tabs only show; a gate is answered where it was before, and each tab links to it while one waits.

### Success criteria

- **SC-006**: For a Claude Code session with parallel cards, a retry in a running agent and a subagent outside `reins`, every card has the tokens of its own calls only, and cards, orchestration and nothing else make up the sum.
- **SC-007**: Collecting twice, or after a chat was resumed into a new file, changes no number. After the host log is deleted the numbers stay.
- **SC-008**: But for the short names of FR-038, no sentence of a chat is found in `usage.json`, in the hub document or in any output.

### Decisions taken as defaults (the owner may change them)

1. Dollars are shown, with the words "estimate at API list price". With a subscription they are only a comparison.
2. The numbers are kept as long as the session folder is.
3. Only work of `reins` is shown.
4. The price table is shipped with a release.
5. A limit warns and does not stop.
6. Copilot in VS Code and Cursor are `unavailable`; users are not asked to turn on telemetry.

## Open questions (owner)

- **Q1** May the dashboard answer gates (approve, reject) instead of the chat? **Yes** (owner, 2026-12-24), with a proof that it is the human: a passkey for every answer. Specified in [022](../022-approvals/spec.md). Built with step 3 there; FR-021 and FR-022 say what the page may do.
