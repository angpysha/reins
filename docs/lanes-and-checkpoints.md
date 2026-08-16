---
title: Lanes & Checkpoints — Practical Guide
status: active
audience: humans + agents
parent: docs/agent-workflow.md
see_also:
  - docs/reference/pipeline-flows.md
  - docs/reference/agent-checkpoints.md
---

# Lanes & Checkpoints — Practical Guide

A readable guide to **which lane to run (propose + confirm)**, **what gets written where**,
and **how to resume work without burning tokens**. For the full spec see
[pipeline-flows.md](reference/pipeline-flows.md) and
[agent-checkpoints.md](reference/agent-checkpoints.md).

**Spec-Driven backbone:** every lane runs on [GitHub Spec Kit](https://github.github.com/spec-kit/).
Each phase drives a `/speckit.*` command; `specs/NNN-slug/{spec,plan,tasks}.md` are canonical.
Playbook: `skills/spec-kit/SKILL.md`.

---

## Is this pipeline worth using?

**Yes — if you treat it as a discipline layer, not magic.**

What works well:

- **Lanes** force the cheapest safe path (spike before full SDLC on every typo).
- **Star topology** (coordinator hub) avoids agents talking past each other.
- **Gates + human review** keep automation from merging unreviewed work.
- **Checkpoints** decouple *session memory* from chat context — you can close Cursor and
  resume tomorrow.
- **Paths-not-pastes** + TOON resume are a real token win on long features.

What to watch:

- **Overhead on tiny chores** — use **micro**, not full, for one-line fixes.
- **Checkpoints are local** (`_code_agent/` is git-ignored) — commit session folders only
  when you need handoff.
- **Two systems**: beads (`br`) tracks *issues*; checkpoints track *pipeline progress* —
  don't mix them up.
- **Adapt first** — `pipeline.manifest.json` must be `ready` before SDLC makes sense.

The pipeline shines on **multi-step features** where you'd otherwise lose context across
chats. For a one-file rename, say *"micro lane"* and skip the ceremony.

---

## Quick start

```text
Run SDLC for: add offline cache to the Flutter app
```

The coordinator will:

1. **Bind a session first** — create or resume `_code_agent/{YYYYMMDD-slug}/` with
   `state.json` linked to the Spec Kit `feature_directory` (before any specialist).
2. Propose a lane and wait for your explicit confirm (do not assume `flow`).
3. Walk phases, writing Spec Kit artifacts under `specs/NNN-slug/` and session supplements
   under `_code_agent/{session}/artifacts/` — **paths** in chat, not pastes.
4. Pause at each gate for your approval.

### Session-first bootstrap (mandatory)

| Order | What | Where |
|-------|------|-------|
| 1 | Session folder + `state.json` | `_code_agent/{session}/` |
| 2 | Spec Kit feature (canonical) | `specs/NNN-slug/` + `.specify/feature.json` |
| 3 | Working SDLC supplements | `_code_agent/{session}/artifacts/sdlc/` |
| 4 | Published docs | `docs/sdlc/` **only after Phase 9** |

**Never** write the run’s only copy of REQ/SDD/plans straight into `docs/sdlc/` while the
pipeline is in progress. Spec Kit files are canonical; the session holds runtime state
(`lane_status`, phase, checkpoints). Twin ids: session `feature_directory` ↔ Spec Kit path;
latest session for a feature = matching `feature_directory` with newest `state.json` mtime.

Minimum `state.json` shape: see
[`contracts/session-state.schema.md`](../specs/005-stable-flow-observability/contracts/session-state.schema.md).

To resume later:

```text
Resume session 20260610-offline-cache
```

Or run:

```powershell
pwsh .cursor/skills/checkpoint/scripts/checkpoint.ps1 resume 20260610-offline-cache
```

---

## Lanes — propose cheapest safe; human confirms

Think of lanes as **how much SDLC you buy** for a piece of work. The coordinator **proposes**;
you **dispose** with an explicit lane id. Agents never silently pick or tag `flow:`.

**Spec Kit flow YAML (not lanes):** `.specify/workflows/speckit/workflow.yml` defines the
bundled Full SDD Cycle (`specify` → review gates → `plan` → `tasks` → `implement`). Your
lane confirm chooses **which subset of that chain** (plus pipeline phases) runs — it does
not replace Spec Kit’s YAML, and we do not invent a parallel lane YAML.

```mermaid
flowchart TD
  Start([New work]) --> Sess[Session bind]
  Sess --> Prop[Lane proposal card]
  Prop --> Wait{You name a lane?}
  Wait -- no --> Reask[Coordinator re-asks]
  Wait -- yes --> Confirm[state.json + br flow tag]
  Confirm --> Q0{Exploration only?}
  Q0 -- yes --> SPIKE[[Spike]]
  Q0 -- no --> Q1{Bug + repro?}
  Q1 -- yes --> FAST[[Fast]]
  Q1 -- no --> Q2{One file / trivial?}
  Q2 -- yes --> MICRO[[Micro]]
  Q2 -- no --> Q3{Small, no API/data/auth?}
  Q3 -- yes --> SHORT[[Short]]
  Q3 -- no --> FULL[[Full]]
```

### Lane cheat sheet

| Lane | Say this when… | Phases | Spec Kit `workflow.yml` steps | Formal docs in `docs/sdlc/` | Tester? |
|------|------------------|--------|-------------------------------|-----------------------------|---------|
| **Spike** | "Should we use X or Y?" — no shipped code yet | 1 → 2-lite → 5-lite | `specify` only | No — session only | No |
| **Micro** | One file, typo, config tweak | 7 → 9 → 10 | minimal `specify` → `implement` | No | No (dev tests only) |
| **Short** | Small refactor, unit-testable, no contract change | 6 → 7 → TL → 9 → 10 | `specify` → `plan` → `tasks` → `implement` (+ converge) | Plan + code plan | No |
| **Fast** | Bug with repro, no API/data change | 1 → 6 → 7 → 8 → 9 → 10 | same core chain as Short (+ Tester) | Intake + plan | Yes |
| **Full** | Feature, API, DB, infra, auth | 1 → 10 | full SDD chain + Spec Kit review gates | Everything | Yes |

**Full lane Spec Kit chain:** aligns with `workflow.yml` plus pipeline extras:
`constitution → specify → clarify → plan → checklist → tasks → analyze → implement → converge`

### Propose + confirm (required)

1. Coordinator shows a **lane proposal card** (recommended + alternatives + rationale +
   relative cost + risks) — see
   [`contracts/lane-proposal-card.md`](../specs/005-stable-flow-observability/contracts/lane-proposal-card.md).
2. Reply with **one of:** `spike` | `micro` | `short` | `fast` | `full`.
3. “Just do it” without a lane name → coordinator **re-asks**; `lane_status` stays
   `pending_human_decision`.
4. After you confirm, session updates and the tracker is tagged:

| Field / action | Value |
|----------------|-------|
| `state.json` → `lane_status` | `confirmed` |
| `state.json` → `flow` | your lane id |
| `state.json` → `lane_decision_source` | `human_accepted_proposal` or `human_override` |
| beads (`br`) | tag `flow:{lane}` on the active issue |

Until then, **no** `flow:` on the issue and specialists do not start.

### Examples

| You say | Lane | Why |
|---------|------|-----|
| "Spike: Redis vs in-memory for rate limits" | **Spike** | Exploration, no delivery |
| "Fix null ref in `LoginController` — repro attached" | **Fast** | Bug + repro |
| "Rename `GetUser` → `GetUserAsync` in one file" | **Micro** | Single file |
| "Extract `EmailValidator` to shared lib" | **Short** | Small, testable |
| "Add OAuth2 login + refresh tokens" | **Full** | Auth + contract |

### What each lane skips (token savings)

| Lane | Skips |
|------|-------|
| Spike | Phases 3–4, 6–10 (no implementation) |
| Micro | Phases 1–6, 8, 8.5 |
| Short | Phases 1–5, 8, 8.5 |
| Fast | Phases 2–5 (formal REQ/SDD) |
| Full | Nothing |

If you ask for **full** but **short** would do, the coordinator **warns once** — reply with
an explicit lane id to override or accept.

### Lane → where artifacts go

| Lane | Spec Kit (`specs/NNN-slug/`) | Session (`_code_agent/{session}/artifacts/`) | `docs/sdlc/` (published) |
|------|------------------------------|---------------------------------------------|--------------------------|
| Spike | `spec.md` (question only) | `spike/options.md`, `recommendation.md` | — |
| Micro | minimal `spec.md` | `tasks/{task-id}/code-plan.md` | — |
| Short | `spec.md`, `plan.md`, `tasks.md` | `tasks/{task-id}/code-plan.md` | `IMPLEMENTATION-PLAN-*.md` |
| Fast | `spec.md`, `plan.md`, `tasks.md` | code plans + gate logs | Intake, plan |
| Full | `spec.md`, `plan.md`, `tasks.md` | code plans + gate logs + REQ/SDD supplements | REQ, SDD, TDD, plan, TEST, ADR |

**Rule:** Spec Kit artifacts are **canonical**; session SDLC docs **supplement and link to**
them; durable project docs land in **`docs/sdlc/`** only after Phase 9 approval.

---

## Checkpoints — session memory on disk

Checkpoints answer: *where are we, what's next, where are the files?*

They do **not** replace:

| System | Purpose |
|--------|---------|
| **beads** (`br`) | Issue tracker — tasks, deps, close reasons |
| **codesearch / MCP** | Semantic code discovery for adapt + agents |
| **checkpoints** | Per-run session state under `_code_agent/` |
| **checkpoints** | Per-run pipeline state — resume in a new chat |

### Folder layout

```text
_code_agent/{YYYYMMDD-slug}/
  state.json              # Spec Kit bind + lane/phase (see session-state.schema.md)
  events.jsonl            # audit trail (append-only)
  artifacts/              # YOUR FILES — code plans, gate logs, spike notes
    sdlc/                 # working REQ/SDD supplements (not docs/sdlc/ yet)
    tasks/{task-id}/code-plan.md
    spike/
    gates/
  steps/{phase}/{step}/   # per-step briefs (short text only)
    step.json
    input.md | output.md | logs.md
  views/resume.toon       # token-cheap snapshot for resume
```

Session name example: `20260610-offline-cache` (date + short slug).

**Checkpoint CLI vs Spec Kit fields:** `agentic-tool checkpoint` owns step/gate/artifact
commands; the coordinator writes Spec Kit bind fields into `state.json` at session start
(document-only — no extra CLI subcommand required). See
[agent-checkpoints.md](reference/agent-checkpoints.md).

### The golden rule (tokens)

> **Write big things to files. Say paths in chat.**

| Don't | Do |
|-------|-----|
| Paste a 200-line code plan in chat | Write `_code_agent/{session}/artifacts/tasks/T/code-plan.md` |
| Paste `dotnet test` output | `checkpoint save … --from /tmp/test.log` |
| Paste full REQ in developer brief | Give path: `docs/sdlc/requirements/REQ-0006-*.md` |
| Load everything on resume | `checkpoint resume` (TOON index) → `read --max-chars 2000` if needed |

---

## Checkpoint commands — daily use

Set once per shell session:

```powershell
$CP = '.cursor/skills/checkpoint/scripts/checkpoint.ps1'
# or after minimal install: $CP = '.agents/scripts/checkpoint.ps1'
$Session = '20260610-offline-cache'
```

### Lifecycle (coordinator drives this)

```powershell
# Start a step
pwsh $CP start  $Session 7 7.3 developer "Draft code plan for task-142"

# Record brief notes (short!)
pwsh $CP input  $Session 7 7.3 "Brief: task-142, files: lib/cache/*.dart"

# Finish step — cite artifact paths, not content
pwsh $CP done   $Session 7 7.3 "Code plan approved" tasks/task-142/code-plan.md

# Gate result
pwsh $CP gate   $Session pass dev-gate task-142
```

### File artifacts (developers + gates)

```powershell
# Copy a file into the session
pwsh $CP save $Session tasks/task-142/code-plan.md --from ./my-draft.md

# Or write with editor, then register
pwsh $CP link $Session 7 7.3 tasks/task-142/code-plan.md

# List what's in the session (cheap TOON table)
pwsh $CP ls $Session

# Peek at content without loading all of it
pwsh $CP read $Session tasks/task-142/code-plan.md --max-chars 3000

# Pipe build output (helper script)
dotnet test 2>&1 | pwsh .cursor/skills/checkpoint/scripts/save-artifact.ps1 -Session $Session -ArtifactRel gates/test.log -Mode --stdin
```

### Resume in a new chat

```powershell
pwsh $CP resume $Session
```

You get TOON: current lane/phase/step, `next_action`, artifact index (paths + bytes), recent
events. Then in chat:

```text
Resume session 20260610-offline-cache — continue from next_action
```

The coordinator re-runs the **last gate** before advancing.

### Inspect one step (debugging)

```powershell
# Metadata only (default) — cheap
pwsh $CP view $Session 7 7.3

# Full bodies, truncated — use sparingly
pwsh $CP view $Session 7 7.3 full --max-chars 8000
```

---

## End-to-end walkthrough

### Full lane — new feature

```text
Run SDLC for: per-user API rate limiting
```

1. Coordinator creates `SESSION=20260610-rate-limit`, **proposes** lane `full`, waits for your
   confirm, then writes `flow` / `br` tag and branch `010-rate-limit`.
2. Phases 1–6 drive `/speckit.*` (per `.specify/workflows/speckit/workflow.yml` + pipeline
   extras) → `specs/010-rate-limit/{spec,plan,tasks}.md` plus session supplements (INTAKE,
   REQ, SDD) under `_code_agent/$SESSION/artifacts/sdlc/`.
3. Phase 7 — developer runs `/speckit.implement` for one task; code plan to
   `_code_agent/$SESSION/artifacts/tasks/task-142/code-plan.md`, runs `link`, does **not**
   paste plan in chat.
4. TL reviews code plan (7.3 critic) → dev implements → dev gate log saved to
   `artifacts/gates/dev.log`.
5. Tester → `/speckit.analyze` → security (if auth) → `/speckit.converge` → you approve → PR.

### Micro lane — one-file fix

```text
Run SDLC for: fix typo in README — micro lane
```

1. Session created; if you already named `micro`, that is the confirm; otherwise proposal + wait.
2. Skip phases 1–6.
3. Developer: short code plan in session artifacts → fix → dev gate → you approve → PR.
4. No Tester phase.

### Spike — explore before committing

```text
Run SDLC for: spike — should we use Riverpod or Bloc for new module?
```

1. Lane `spike` confirmed — no Phase 7 / no Spec Kit `implement` step.
2. Coordinator may invoke **`grill-with-docs`** to stress-test options against `CONTEXT.md` and code.
3. Outputs land in `artifacts/spike/` (options table, recommendation).
4. You decide: abandon, or open a **new session** as short/full.

---

## Lane × checkpoint map

| Moment | Checkpoint action | Artifact path |
|--------|-------------------|---------------|
| Session start | Create/resume session; write Spec Kit bind fields in `state.json` | — |
| Phase 7.3 done | `link` + `done` | `artifacts/tasks/{id}/code-plan.md` |
| Dev gate | `save` + `gate pass` | `artifacts/gates/dev.log` |
| Test gate | `save` + `gate pass` | `artifacts/gates/test.log` |
| Spike complete | `save` / Write tool | `artifacts/spike/recommendation.md` |
| Resume | `resume` | reads index + bind fields |

---

## beads vs checkpoints — when to use which

**Hard lock:** use **`br`** (beads_rust) only — **never `bd`** (`rules/beads.mdc`).

```bash
# Issues — what work exists
br create "Implement rate limit service" --parent epic-id
br ready
br close task-142 --reason "Merged in PR 55"

# Pipeline — where the SDLC run is
$S start $SESSION 7 7.4 developer "Implement RateLimitService"
$S gate $SESSION pass dev-gate task-142
```

| Question | Use |
|----------|-----|
| What tasks are unblocked? | `br ready` |
| What phase are we in? | `checkpoint resume` |
| Close the work item | `br close` |
| Resume after weekend | `checkpoint resume` + coordinator |

---

## Troubleshooting

| Problem | Fix |
|---------|-----|
| Coordinator lost context | `checkpoint resume {session}` |
| Chat is huge / expensive | Stop pasting; use `save`/`link` + paths |
| `agentic-tool` not found | `dotnet tool install -g Agentic.Tool` or set `AI_PIPELINE_HOME` |
| Manifest `needs_adapt` | Run `.agents adapt` first |
| Gate scripts missing | `agentic-tool apply` + `sync` |
| Wrong lane | Say an explicit lane id (*"use short"*) — coordinator updates `flow` after confirm |

---

## Further reading

- [agent-workflow.md](agent-workflow.md) — full 10-phase table and gate scripts
- [reference/pipeline-flows.md](reference/pipeline-flows.md) — parallelism, grilling vs critique, Spec Kit lanes
- [reference/agent-checkpoints.md](reference/agent-checkpoints.md) — schema and command reference
- [reference/pipeline-spec.md](reference/pipeline-spec.md) — canonical design
- Spec Kit skill: `core/skills/spec-kit/SKILL.md`
- Checkpoint skill: `core/skills/checkpoint/SKILL.md`
- Grill with docs: `core/skills/grill-with-docs/SKILL.md` (Phase 2 / 5 / spike)
