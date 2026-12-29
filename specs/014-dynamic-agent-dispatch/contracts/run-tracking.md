# Contract: Run Tracking

Fields and state machine: [data-model.md](../data-model.md) (Run record). Writer: `reins step next|done` only (`Runs.fs`).

## Run record

```json
{ "key": "fan__impl__1", "session": "20261117-checkout", "engine_run_id": "531ac260",
  "step_id": "fan:impl:1", "task_id": "bd-31", "role": "implement",
  "agent": "flutter-dev", "agent_layer": "project", "isolation": "native-subagent", "host": "claude",
  "state": "closed", "attempt": 1, "retry_cap": 2, "stale_after_min": 120,
  "opened_at": "2026-11-17T09:02:11Z", "dispatched_at": "2026-11-17T09:02:15Z", "closed_at": "2026-11-17T09:31:40Z",
  "result": "done", "artifacts": ["lib/cart/cart_bloc.dart"], "modules_loaded": ["flutter-bloc-implement"],
  "metrics": { "brief_est_tokens": 420, "modules": [{ "id": "flutter-bloc-implement", "est_tokens": 900 }],
               "handoff_est_tokens": 160, "artifact_lines": { "lib/cart/cart_bloc.dart": 212 },
               "budget_status": "ok" },
  "gate_outcome": null,
  "tracker": { "type": "beads", "id": "bd-31", "mirrored": true, "detail": "br status closed" } }
```

## Tracking board (`reins runs <session>`, TOON)

```text
runs[3]{key,task,role,agent,state,attempt,age}:
  specify,,requirements,ba-analyst,closed,1,41m
  fan__impl__0,bd-30,implement,flutter-dev,dispatched,1,12m
  fan__impl__1,bd-31,implement,flutter-dev,stale,1,131m
engine: 531ac260 paused pending=2
```

In a workspace with a repo table (spec 021 FR-006) the record of a card whose declared files lie in one listed repo has the field `repo` with the id of that repo, and so has its row of `reins runs <session> --json` and of the dashboard data. Any other record and row has no such field, and the TOON board is unchanged.

## Rules

- `step next` MUST open the run record (`opened`, then `dispatched` once it hands out the card) **before** the orchestrator starts the agent (FR-029). Re-issuing a card for a `rejected`, `stale` or human-retried `failed` run MUST reuse the same record and increment `attempt`. It MUST NOT create a new one (edge case "same run is resumed"). `agent` and `agent_layer` then name the agent of the new card, which an update of the workspace may have changed.
- `step done` MUST close the record with `result`, `artifacts`, `modules_loaded` and, for gate keys, `gate_outcome` (FR-029).
- A `dispatched` run with no handoff and age > `stale_after_min` MUST show as `stale` in `runs` and `step next`. It is persisted the first time it is observed, with a `run_stale` event. A run MUST NOT disappear (FR-032).
- `runs` plus `step next` MUST be enough for a fresh orchestrator to resume. The orchestrator MUST NOT need prior chat or agent context (FR-030, SC-009).
- SC-011: every `card.json` under `runs/` has a `run.json` whose state is in `closed | failed | stale | aborted`, or which is the currently open batch. `verify --session S` checks this.
- **Single writer (FR-016)**: `state.json`, `events.jsonl` and `run.json` are written only by reins, invoked by the orchestrator. `card.json` stubs are written only by the engine step. `handoff.json` is written only by the dispatched agent, except for the `accepted` stamp.
- Every role resolution MUST emit `role_resolved` with layer provenance (FR-010).
- **Metrics (FR-044)**: `step next` fills `brief_est_tokens` and `modules[]`; `step done` fills the rest. Sizes are `ceil(bytes / 4)`, computed by `reins`. The agent never reports sizes. The real tokens of a card are not here but in `usage.json` (020 stage 2): they can come after `step done`. The field `host_tokens`, which was always `null`, is gone.
- **Board and report order (E10).** `runs` and `runs --report` list rows in engine execution order (step position in the persisted workflow, loop iteration, fan-out item index; ties by opened time, then key), not by opened time alone. A gate row shows its verdict in the state cell (`closed (reject)`). The steps table has a `batch` column (task ids of the batch a test step covers) when some run has `batch[]`.
- **Read-only snapshot and dashboard.** `reins runs --snapshot [<session>] [--target DIR]` prints one JSON document (`{version, project, generated_at, sessions[]}`; per session `status` = `in_progress` | `waiting_on_gate` | `failed` | `refused` | `completed` | `closed` | `superseded` | `released` | `none`, the open cards, `steps[]` with effective state, attempt, refusals and `duration_s`, `gates[]` with `state` `approved` | `rejected` | `pending` | `not reached`, verdict, ledger source and a recorded but unconsumed answer, `secret_events[]` with at, type, rule, tool, key, file, line, commit and reason only, and whether `report.md` exists). Unlike `runs`, `runs --json` and `runs --report` it takes no session lock, never persists `stale` and writes nothing, also not in the per-user state, which may be missing or read-only. `reins dashboard` (and `session-ui.ps1`) show this snapshot and are read-only with respect to runs: no route, form or flag resumes an engine run or supplies a gate verdict, and no session file is written. A gate is answered by the human in the host chat with the gate word; the run is advanced by `reins step next <session>`. The removed `dashboard --resume-run/--resume-input` exit 1 with that pointer. In `report.md` a secret event lists only key, tool, rule, reason and its findings as `file:line (rule)`.
- **Attempts (020 FR-026).** `run.json` has `attempts[]`, one entry per time a card was handed out, also over a human's `--retry` (which sets `attempt` back to 1): `n` (1, 2, 3 …), `attempt`, `mark` (10 random characters; `null` for a gate), `agent`, `host`, `chat {host, id}` (the host chat `step next` ran in, or `null`), `agent_chat` (the chat that holds this attempt and nothing else: the id a headless Copilot run is started with, or the session of a card on Claude Code once it is known; else `null`), `way` (`subagent` | `session`, spec 023; missing reads as `subagent`), `folder` (where the card works), `sessions_ended` (sessions before this attempt that ended without a handoff, in a row; missing reads as 0), `start_again_at` (when it went out again after a start that made no session; missing: never), `resumed_at` (when the card went out again to go on in the same session of Copilot; missing: never), `dispatched_at`, and from `step done` `done_at` and `done_chat`. Times have milliseconds. The mark stands as `[reins:<mark>]` at the end of `dispatch.prompt`, and only there. Only `reins usage collect` reads the entry; no report, board or dashboard shows a chat id or a mark. A record from before has no `attempts`.
- **Events (FR-046, FR-047)**: `budget_warning` for status `warn` and for an accepted artifact over its line budget; `budget_exceeded` for a refused handoff (`handoff_refused`) and for orchestrator status `over` (`checkpoint_required`). Both MUST also appear in `report.md` (SC-013).

### Events added in D

Payloads are in [agent-step-and-cli](./agent-step-and-cli.md). All are listed in `runs --report` (`sessionEventTypes` in `Report.fs`).

| Event | Written when |
|---|---|
| `step_skipped {key, step_id, step_type, engine_run_id, if_id, condition, condition_result, reason}` | once per engine run and step in the untaken branch of a completed `if` (e.g. `security` when `touches_security` is false) |
| `batch_serialized {key, task_id, held_by, held_by_key, tasks[2], files[2]}` | a fan-out card is held because its declared files overlap an open sibling (FR-094) |
| `batch_serialized {key, task_id, held_by, held_by_key, tasks[2], reason: "dependency"}` | a fan-out card is held because its `br` issue waits for the issue of an open sibling (011 `implement-lifecycle.md`) |
| `card_not_issued {key, task_id, reason}` | the issue of an implement card is blocked from outside its batch or assigned to somebody else, so the card is not handed out; once per card and reason |
| `batch_test_failed {key, attempt, batch[], reason}` | the batch test step's handoff has `result: failed` (FR-096) |
| `gate_rejected {key, gate_id, verdict}` | `step done <gate> --verdict reject`, or the engine is `aborted` after the resume |
| `run_aborted {engine_run_id, error, key?}` | the first time the tool sees an engine run `aborted`; once per engine run |
| `handoff_rejected {key, attempt, reasons[], batch[]?}` | `step done` refuses a handoff (existed before D; now also in the report) |
| `handoff_set_aside {key, path, reason}` | a handoff already in the run folder when `step next` opens the run is moved to `handoff.preexisting.<n>.json` (E8) |
| `session_ended {key, reason}` | the session of a card ended without a handoff, or its turn did and nobody went on (spec 023 FR-007); the card goes to a new session, `attempt` unchanged |
| `session_not_started {key, reason}` | a start on Copilot printed something and made no session: the same card goes out once more |
| `session_resumed {key, reason}` | the session of a card on Copilot ended without a handoff: the card goes out again to go on in it, with the same attempt and mark |
| `way_changed {key, reason}` | the role runs as a subagent again and no session had begun: the card is issued again, `attempt` unchanged |
| `host_changed {key, from, to, isolation}` | the lane host of a dispatched card changed (R11); the card, brief and run record are rewritten for the new host |
| `gate_missing {engine_run_id, step, gate}` | D1: `step next` would issue a card for `step` (or report the run completed, `step` = `(run completed)`), or `step done` would accept its handoff, while a required gate before it has no proceeding verdict in the tool's gate ledger (the engine passed it without a gate card); nothing is issued, exit 1. Once per identical payload |
| `run_refused {engine_run_id, reason}` | D2: the engine's composed definition of a new run fails the run-copy check (or the lock cannot be written, or an agent-step run has no lock); the run is never resumed by the tool |
| `run_tampered {engine_run_id, file, reason}` | D2: the run copy no longer hashes to the locked value, is missing, the lock is unreadable, or the engine state's `if` result differs from the pinned one; nothing is issued or resumed |
| `verdict_unattested {engine_run_id, gate, verdict, human_answer}` | D4: `step done <gate> --verdict V` on a run pinned `attest: hook` without the human's own answer V recorded by the prompt hook after the gate card was issued (`human_answer`: the recorded option, or `none`; `{…, reason: hooks missing}` when the attestation hooks were removed mid-run); nothing is recorded or resumed, exit 1. Once per identical payload |
| `repo_order_warning {key, repo, depends_on, tasks[], before[]}` | spec 021 FR-008: an accepted plan puts `tasks` of `repo` before the tasks `before` of `depends_on`; one per pair of repos |
| `protected_changes_accepted {key, paths[]}` | P1: a human `--retry <key> --accept-protected` accepted the protected changes made since the card was dispatched; the card gets a new fingerprint |

**Per-user run state (D1, D2).** The run lock and gate ledger of each engine run started by this tool are one JSON file outside the project: `<state>/runs/<project-id>/<session>/<engine-run-id>.json`, where `<state>` is the per-user state directory (`AGENTIC_PIPELINE_HOME`, else `$XDG_CONFIG_HOME/agentic-pipeline`, else `~/.agentic-pipeline`) and `<project-id>` the first 32 hex digits of SHA-256 of the canonical project root (links followed, on-disk spelling, NFC, `/`, no trailing separator). Fields: `project_root`, `session`, `engine_run_id`, `workflow_id`, `status` (`locked` | `refused`), `reason?`, `run_copy_sha256`, `gates[]` (the locked gate plan), `conditions{if id: bool}` (pinned `if` results), `ledger[{gate, verdict, at, source}]`, `created_at`, and since D4 `attest` (`hook` | `none`; absent: `none`), `gate_words{option: [word]}` (pinned from the manifest) and `open_gates[{gate, options, issued_at, chat?}]` (`chat`: the Claude Code chat the card is bound to, fifth fix round). Ledger `source`: `human-attested` (the human's answer recorded by the prompt hook was consumed), `unattested` (a host without the hook), `step done` (written before D4). Next to the lock, `<engine-run-id>.answers.json` holds `answers[{engine_run_id, gate, verdict, at, prompt_hash, chat?, withdrawn?}]` (a withdrawal has `verdict: ""` and `withdrawn: true`), written only by `hook prompt-submit` (last 50 kept); `<engine-run-id>.fp.json` holds the protected-area fingerprint of each card out (`{<key>: {taken_at, at_work[], guarded[], ms, entries[{p, k, s, m, h?, l?}]}}`, written by `step next`, dropped at acceptance); `chat.json` `{chat, at}` the chat binding (pre-bash hook); since the seventh fix round of D, per session, `session.baseline.json` (the session's protected-area baseline, the print shape above; written by `step next` and an accepted `step done`) and `session.ended.json` `{version, runs: {<engine-run-id>: {how: completed|superseded|released, at}}}` (written by `step next`/`step done`, a restart and `step close`; a lock with no entry here keeps the Bash guard on). Per project: `<state>/runs/<project-id>/project.json` `{project_root, agent_steps_since, legacy_runs[]}` (the legacy cut-off, written once) and `toolwrites.jsonl` (the journal of the tool's own writes: `{p, s, at}` per write, `{p, x: "tamper", found, at}` when a file did not hold what the tool last wrote there, `{p, x: "forget", at}` when an installer command left a file as it found it that the tool had not written before). Not per project: `<state>/runs/probe-cache/<sha>.json` `{key, checked_at, version?, probe}`, the probe-result cache of `tools check` (passing checks only, 10 minutes; see agent-step-and-cli.md "Tool check and enforcement"); it is no project id folder and no lock reads it. `runs --report` adds a `## Gate ledger` section that lists each ledger entry with its source and flags every gate the engine passed with no ledger verdict, a completed run with a required gate missing, a refused or tampered run, and an agent-step run without a lock.

## Tracker mirror (FR-031, D7)

| Manifest `tracker.type` | On `run_opened` (task_id set) | On `run_closed` / `run_failed` |
|---|---|---|
| `beads` | An implement card: claim it (011 `implement-lifecycle.md`). Another card: check `br show <id>` | An accepted implement card with `done`: close it. Then check that `br` status matches `result`. On mismatch, emit `tracker_mirror ok:false` and tell the human |
| `none` | skip | skip. The run record stays authoritative |
| `azure-devops`, `github` | **deferred** to a follow-up feature after D (Q3; planner recommendation, owner not yet confirmed) | same |

- An accepted run whose issue `reins` still has to close carries `tracker_close: "pending"` in `run.json`, written with the acceptance; the next `step next` or `step done` of the session closes it. A failed run that a human retries carries `tracker_claim: true` until its card goes out: the issue is claimed again.
- `br` stays canonical for *what* to do. Run records record *what was launched* (spec FR-031, A6). No third store.
- Mirror failures MUST NOT fail `step done`. They are recorded in `run.tracker` and in a `tracker_mirror` event, and told to the human: a `WARN` line of `step next` or `step done`, and the section `## Tracker` of `runs --report`.

## Supersedes and extends

- `specs/005-stable-flow-observability/contracts/session-state.schema.md`: extended with `runs/` and the twin `workflow.engine_run_id`. The "Forbidden" rules are kept.
- `specs/005-stable-flow-observability/data-model.md` event `type` enum: extended with the types in data-model.md. The envelope `{at,type,agent?,payload}` (`Checkpoint.fs` L203-211) is unchanged.
- `specs/011-speckit-tasks-beads/contracts/implement-lifecycle.md`: since 2026-12-23 `step next` claims and `step done` closes (owner decision), and the agent no longer does, so there is still one writer.
- `checkpoint start/done` (`Checkpoint.fs` L270-331) stays for in-agent step logs and is not used for dispatch tracking.
