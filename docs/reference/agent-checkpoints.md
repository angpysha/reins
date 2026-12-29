---
title: Agent Local Memory & Checkpoints
status: accepted
owner: coordinator
storage: ./_code_agent/{session_code}/
---

# Agent Local Memory & Checkpoints

Lightweight, **local** progress memory so a pipeline run can be **paused and resumed in a
different chat** without losing context. The **coordinator** owns these files.

Checkpoints here are small, step-tracking artifacts: "what phase/step did we finish, what
was the input/output, what's next, where are the artifacts."

Implementation: the `reins` (F#/.NET 10) owns reads/writes. JSON is the **source of
truth**; **TOON** projections are rendered with the [Cysharp.AI ToonEncoder](https://github.com/Cysharp/ToonEncoder)
purely for **token-efficient resume** — TOON is encode-only, so it is never parsed back.

## Hierarchical layout

```
_code_agent/
  {session_code}/
    state.json                 # current snapshot (single source of truth for "where are we")
    events.jsonl               # append-only event log (one JSON object per line)
    steps/                     # one folder per step — each step is self-contained
      {phase}/
        {step}/
          step.json            # phase, step, agent, status, started_at, ended_at, summary, artifacts
          input.md             # input / brief handed to the step
          output.md            # output / result produced by the step
          logs.md              # additional logs (build output, notes, retries)
    artifacts/
      sdlc/                        # working copies — REQ, SDD, TDD, plan, API, TEST, ADR
        requirements/
        design/
        api/
        adr/
        test-reports/
        closeout/
      tasks/{task-id}/
        code-plan.md           # developer 7.1–7.3 — mermaid mandatory (see pipeline-flows.md)
      spike/                   # spike lane outputs
      gates/
    views/
      resume.toon              # generated TOON projection (state + step index + recent events)
```

- `session_code` = `YYYYMMDD-{slug}`, e.g. `20260610-rate-limiting`. The SDLC `NNNN` (when
  one exists) is stored inside `state.json` as `linked_req`, not in the folder name.
- `_code_agent/` is **git-ignored by default** (local memory). A session folder can be
  committed deliberately for cross-machine / cross-teammate handoff.
- **Each step is a separate folder** so progress is granular and a run can resume from any
  point. `phase` and `step` are sanitized into folder-safe names.

## Session vs published SDLC docs

| Location | When | Contents |
|----------|------|----------|
| `specs/NNN-slug/` | Per feature branch (Spec Kit) | **Canonical** `spec.md`, `plan.md`; `tasks.md` (rendered from `br` with tracker `beads`) |
| `.specify/memory/constitution.md` | Long-lived (adapt) | Project principles (from `PROJECT.md`) |
| `_code_agent/{session}/artifacts/sdlc/` | Phases 1–8 (working) | REQ/SDD/TDD supplements, API contracts, TEST, ADR, closeout drafts |
| `docs/sdlc/` | After Phase 9 approval | **Final** published docs only (`publish-sdlc.ps1`) |

Agents write Spec Kit artifacts via `/speckit.*` commands and session supplements to the
session tree during the run. The coordinator publishes to `docs/sdlc/` after human approval —
see `publish-sdlc.ps1`. Session supplements **link to** `specs/NNN-slug/` — they must not
contradict the canonical Spec Kit files.

## Why JSON for storage and TOON for resume

| Concern | Choice | Why |
|---------|--------|-----|
| Writable, re-readable state | **JSON / JSONL** | No dependency to parse; diffable in review; the tool updates it incrementally |
| Token-efficient context for the LLM on resume | **TOON projection** | Tabular TOON is far cheaper than JSON for uniform step/event lists |
| Decoding TOON back into state | **never needed** | ToonEncoder is encode-only; JSON remains the source of truth |

The token win matters most exactly when data enters the LLM context (resume / view), which is
why those commands emit TOON while writes stay JSON.

### `state.json` (current snapshot — overwritten each update)

**Slice-1 Spec Kit bind fields** (required at SDLC start — see
`specs/005-stable-flow-observability/contracts/session-state.schema.md`):

```json
{
  "session": "20260610-rate-limiting",
  "feature_directory": "specs/010-rate-limit",
  "branch": "010-rate-limit",
  "lane_status": "pending_human_decision",
  "phase": "1-intake",
  "owner_agent": "coordinator",
  "spec_kit": {
    "enabled": true,
    "feature_directory": "specs/010-rate-limit",
    "constitution": ".specify/memory/constitution.md"
  },
  "created": "2026-06-10",
  "title": "Per-token publish rate limiting",
  "current_step": null,
  "status": "in_progress",
  "active_task": null,
  "next_action": "Await human lane confirm",
  "updated_at": "2026-06-10T16:30:00Z"
}
```

After human lane confirm, also set `lane_status`, `flow`, and `lane_decision_source`
(never set `flow` without confirmation). A lane with `self_start: true` (`micro`) the coordinator
confirms itself, with `lane_decision_source=agent_self_start`; `step next` refuses that value for any other lane. Checkpoint step commands may also maintain
legacy keys (`session_code`, `lane`, `current_phase`, `linked_req`) — keep them in sync
with the contract fields when both are present.

`status` ∈ `in_progress | blocked | awaiting_review | done`.

### Spec Kit bind vs checkpoint CLI (document-only — no new Checkpoint.fs API)

**Decision for 005 US2:** keep `Checkpoint.fs` as-is. The CLI already creates the session
folder, initializes a baseline `state.json`, updates phase/step on `start`/`done`, and
surfaces the full JSON on `resume` (including any fields the coordinator wrote).

| Concern | Who writes it |
|---------|----------------|
| Spec Kit twin ids (`feature_directory`, `spec_kit`, `branch`, `lane_status`, `created`, …) | **Coordinator** — Write/edit `state.json` at session bind (playbook) |
| Step lifecycle (`start` / `done` / `gate` / `link` / …) | **`reins checkpoint`** |
| Resume projection | `checkpoint resume` reads whatever is in `state.json` |

Do **not** rely on `checkpoint start` alone for Spec Kit bind — after ensuring the session
exists, the coordinator must set the contract fields before specialist dispatch.

### `steps/{phase}/{step}/step.json`

```json
{
  "phase": "7",
  "step": "7.4",
  "agent": "developer",
  "status": "completed",
  "summary": "RateLimitService implemented",
  "started_at": "2026-06-10T16:25:00Z",
  "ended_at": "2026-06-10T16:28:00Z",
  "artifacts": ["src/Infrastructure/Services/RateLimitService.cs"]
}
```

`status` ∈ `in_progress | completed | blocked | skipped`. The companion `input.md`,
`output.md`, and `logs.md` hold the step's brief, result, and running logs respectively.

### `events.jsonl` (append-only event log)

One object per line; never rewritten — the audit trail.

```json
{"ts":"2026-06-10T16:25:00Z","phase":"7","step":"7.4","agent":"developer","event":"started","summary":"Implement RateLimitService"}
{"ts":"2026-06-10T16:28:00Z","phase":"7","step":"7.4","agent":"developer","event":"completed","summary":"RateLimitService implemented"}
{"ts":"2026-06-10T16:29:00Z","phase":"gate","step":"dev-gate","agent":"coordinator","event":"gate_pass","summary":"dev-gate pass (task-142)"}
```

`event` ∈ `started | completed | log | blocked | gate_pass | gate_fail | skipped | human_approved`.

### `views/resume.toon` (generated projection)

Regenerated on every command. Example output of `checkpoint resume`:

```
state:
  session_code: 20260610-rate-limiting
  current_phase: "7"
  current_step: "7.4"
  status: in_progress
  next_action: ""
  updated_at: "2026-06-10T17:31:47Z"
steps[1]{phase,step,agent,status,summary}:
  "7","7.4",developer,completed,RateLimitService implemented
recent_events[4]{ts,phase,step,agent,event,summary}:
  ...
```

The tabular `steps[...]{...}` and `recent_events[...]{...}` blocks are the token-efficient
form the LLM reads when resuming.

### Session implementation artifacts

Working artifacts for Phase 7 live under `artifacts/` (not `docs/sdlc/`):

| Path | Owner | When |
|------|-------|------|
| `artifacts/tasks/{task-id}/code-plan.md` | developer | After 7.3 Go, before 7.4 |
| `artifacts/spike/*` | architect / coordinator | Spike lane only |

See [pipeline-flows.md](pipeline-flows.md) for lane rules and parallel dispatch.

## Coordinator protocol

**On every step boundary** (`start` → detail → `done`/`gate`):

1. `start` creates the step folder and appends a `started` event.
2. `input` / `log` / `output` record the step's brief, logs, and result.
3. `done` (or `gate`) finalizes the step, appends the event, updates `state.json`.
4. Every command refreshes `views/resume.toon`.

**To resume in a new chat:**

1. Run `checkpoint resume <session>` and read the printed TOON.
2. Announce restored context: lane, current phase/step, active task, `next_action`.
3. Continue from `next_action` — re-running the last gate to confirm green before advancing.

> The model holds **no hidden memory** between chats — these files are the contract.
> If `state.json` and reality disagree, trust the gate output and the tracker issue status,
> then reconcile `state.json`.

## Commands (via `reins checkpoint`)

| Command | Action |
|---------|--------|
| `start <session> <phase> <step> <agent> "<summary>"` | create step folder, append `started`, update state |
| `input <session> <phase> <step> "<text>"` | append to the step's `input.md` |
| `log <session> <phase> <step> "<text>"` | append to the step's `logs.md`, append `log` event |
| `output <session> <phase> <step> "<text>"` | append to the step's `output.md` |
| `done <session> <phase> <step> "<summary>" [artifact...]` | mark step completed, update state |
| `save <session> <artifact-rel> --from <src>` | copy file into `artifacts/`; update index |
| `save <session> <artifact-rel> --text "<content>"` | write small inline snippet only |
| `read <session> <artifact-rel> [--max-chars N]` | peek at artifact (default 4096 chars) |
| `ls <session> [prefix]` | TOON index of artifacts (paths + bytes) |
| `link <session> <phase> <step> <artifact-rel>` | register artifact on step + index |
| `gate <session> pass\|fail "<gate>" [task]` | append `gate_pass`/`gate_fail` event |
| `resume <session>` | print TOON projection (state + steps + artifacts_index + events) |
| `view <session> <phase> <step>` | step metadata only (no full bodies) |
| `view <session> <phase> <step> full [--max-chars N]` | truncated input/output/logs |
| `metrics <session>` | event counts + gate failures as TOON |

The `checkpoint.ps1` wrapper resolves the tool from `PATH`, then `.agents/pipeline.home`,
then `AI_PIPELINE_HOME`, and forwards the command from the repo root.

## Boundaries

- **Local only**, git-ignored by default; not a replacement for the issue tracker.
- Keep entries terse — summaries in `input`/`output`/`logs`, not full transcripts.
- **Bulky content** (code plans, build logs, gate output) goes in `artifacts/` via `save` or
  the Write tool + `link`. Agents pass **paths** in chat; use `read --max-chars` to peek.
- Functional decisions (chosen/rejected options from grilling) belong in INTAKE/REQ docs —
  never duplicate them here.
- Gate retries: count `gate_fail` events per task in `events.jsonl` to enforce loop caps.
- Secrets are never written to checkpoints (same rule as everywhere).
