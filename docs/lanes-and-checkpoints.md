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
Each phase drives a `/speckit.*` command; `specs/NNN-slug/{spec,plan}.md` are canonical. The task list is
`br` with tracker `beads` (`tasks.md` is rendered from it), `tasks.md` with any other tracker.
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
chats. For a one-file rename the coordinator opens `micro` by itself; you approve once, the result.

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

**A second session at the same time** works in its own copy of the workspace: run
`reins worktree add <session>` and open a new chat in the folder it names
([install.md](install.md#two-sessions-at-the-same-time)).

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
pwsh .agents/skills/checkpoint/scripts/checkpoint.ps1 resume 20260610-offline-cache
```

---

## Lanes — propose cheapest safe; human confirms (`micro` opens by itself)

Think of lanes as **how much SDLC you buy** for a piece of work. The coordinator **proposes**;
you **dispose** with an explicit lane id. One exception: a lane with `self_start: true` in its `lane.yml`
(`micro` only) the coordinator opens without asking, for a change with no API, data, infrastructure or
auth in it and not more than three files expected. It tells you in one line and never does it silently.

**Spec Kit flow YAML (not lanes):** `.specify/workflows/speckit/workflow.yml` defines the
bundled Full SDD Cycle (`specify` → review gates → `plan` → `tasks` → `implement`). Your
lane confirm chooses **which subset of that chain** (plus pipeline phases) runs — it does
not replace Spec Kit’s YAML, and we do not invent a parallel lane YAML.

```mermaid
flowchart TD
  Start([New work]) --> Sess[Session bind]
  Sess --> Small{Fits micro?}
  Small -- yes --> Self[Coordinator opens micro, says so] --> MICRO
  Small -- no --> Prop[Lane proposal card]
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

### Propose + confirm (required for every lane without `self_start`)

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
| `state.json` → `lane_decision_source` | `human_accepted_proposal` or `human_override`; `agent_self_start` when the coordinator opened `micro` itself (`step next` refuses that for any other lane) |
| beads (`br`) | tag `flow:{lane}` on the active issue |

Until the lane is confirmed, **no** `flow:` on the issue and specialists do not start.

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

**Checkpoint CLI vs Spec Kit fields:** `reins checkpoint` owns step/gate/artifact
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
$CP = '.agents/skills/checkpoint/scripts/checkpoint.ps1'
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
dotnet test 2>&1 | pwsh .agents/skills/checkpoint/scripts/save-artifact.ps1 -Session $Session -ArtifactRel gates/test.log -Mode --stdin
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

## A review answered file by file

At the review gate the human can answer each changed file instead of the whole round:

1. `reins review open <session>` makes the package; `reins review parts <session>` lists the files with numbers.
2. The human answers in the chat, in a message of its own that starts with the line `review`:

   ```text
   review
   ok 1 3
   change shop-api/src/Cart.cs:12-18 an empty cart throws
   remark 5 the name could be clearer
   change all the messages mix two languages
   rest ok
   ```

   A comment has one of three places: a line (`2:7`, or `path:12-18`), a file, or `all`, the whole change. A comment on `all` answers for no file; a file that is called `all` is named by its number. A change there asks for changes even when every file is ok, and the files that are ok stay approved.

   The numbers are those of the list shown last. `reins` answers with the files each comment is about and how many files `rest ok` covers. A [marked file](#marked-files) needs an `ok` of its own. In a terminal the same text goes to `reins review answer <session> --round N -` and ends with Ctrl-D (Windows: Ctrl-Z and Enter). What you have not read you can call [`unread`](#files-you-have-not-read).
3. A `change` sends the work back: `step next` hands out a fix card per repo, with the changes, the remarks and the approved files. A change for the whole change is on the card of every repo with a file in the round, and each fix says what it did; it is not done while one of them gave no answer. The gate stays where it is.
4. Without a repo table a package holds commits only, so commit the fix first. `reins review open <session>` makes the next round. With a repo table a package shows what is on disk, committed or not; but a file that is committed with other content than the one on disk stops `review open`, since a push would bring what you were not shown. The agent commits what is on disk and opens it again. Files nobody touched keep their approval. The list says of every file what became of it since your last answer, and names `since.patch` with the difference; the page of the dashboard has a switch between that difference and the whole change. A file you answered by itself, with `ok`, `change` or `remark`, opens with the difference; one that only `rest ok` covered opens with the whole change, since you may not have looked at it yet. The page says what is true of the rest of the file. A file that is not in the round any more and still lies there with other content, for example since git ignores it now, is named before you answer. An `ok` is always for the whole file as it is now.
5. The next list shows each change with the answer of the fix. When the fix changed no file, every file is still approved, but the round is not: you answer again, with `rest ok` or with another change.
6. When every file is approved, the gate is answered with `approve`. The gate looks at the files once more: when one changed after the approval, or was committed with other content, it asks for a new round. `step next` looks again before it gives out the step after the gate. That step commits, and sends the commits out with `reins review push <session>`: it compares every repository with what you approved, refuses other or missing files, and pushes exactly the commits it compared. It names the files that go out without an approval (the finals, the tracker export) and earlier versions of approved files in the history: read these lines in the pull request. A file that only the history holds, such as a bad commit and its revert, is refused, and one commit made from what you approved leaves it behind; the package names it already when the round is opened. A merge of the main branch goes out without a new round when it changes none of the files you approved. When something has to go out that you did not approve, that step opens a new round while it is at work, you answer it, and it goes on. `step done` looks whether the remote branch is at that commit. With `pr.type: manual` it only compares and prints the commits, and you push them. An agent can still push another way; `reins` then notices and cannot take it back. A commit made after that step is done is compared only when a new round is opened and pushed the same way.

Without a repo table a new file in `specs/` and an untracked clone do not stop an approval. They are named as `not committed, not in this package`, so look at them yourself.

For the whole round at once the human runs, in a terminal, `reins review verdict <session> approved` or `changes_requested`. An agent cannot: its Bash is blocked.

What you said about a round is in its decision record, and `verdict.json` is a copy of it. When that file is lost, cannot be read or does not agree with the record (a write that failed, or an edit), the answer does not count, nothing goes back to an older round, and you give the approvals and remarks of that round again. After a fix was given out you answer a new round instead. If you signed the answer you give nothing again: `reins review answer <session> --from-record` makes the file from the record. After a signed answer the same round takes only a signed one. All who answer a session need the same version of `reins`: an older one does not know the marks, and its `rest ok` takes in a marked file.

In a terminal you can sign an answer with `--sign`: `review answer --file`, `review verdict` and, for a gate, `step done <session> <gate> --verdict approve --sign`. A signed gate needs no answer in the chat ([keys](install.md#signing-your-answers)).

### Files you have not read

`unread 4 7` says that you have not read these files, and `rest unread` says it of every file you did not answer. That is no approval and no change:

- No agent gets work for it, and the gate refuses `approve` with the names of these files. `reins queue` shows "review round 2: 3 files unread".
- You go on with the same round, today or tomorrow: the next answer takes the place of this one. What you approved stays approved, and your comments stay in the answer. A new round is needed only when a file changes.
- When you signed the answer or gave it in the chat, the next one to the same round has to be signed or given in the chat as well. Without either, open a new round: it takes any answer.
- A remark at an unread file is shown at that file in the next round.
- With a `change` in the same answer the fix goes out as always, and the unread files are open in the next round. They open with the whole change and say that you have not read them.
- `unread` takes back an approval of an earlier round. A remark at an unread file is fine, `ok` or `change` is not. A marked file needs no answer of its own to be unread.
- While files are unread, a verdict for the whole round is refused: it would pass over what you said of each file.

The gates for a spec, a plan and the tasks have no `unread`: everything after them would be built on a text nobody read. There `reins queue later NAME` puts the question off, and it stays open.

### Marked files

`reins review open` marks files that you must not miss. A marked file stands first in the list, with the reason, and only an `ok` of its own approves it: `rest ok` covers the others, and a verdict for the whole round, also one from arv, is refused while a marked file is open. The refusal names each file and gives the line to add (`ok 3 5`). Nothing you wrote is lost by it.

| Mark | Set by `reins` when |
|---|---|
| `destructive` | the change drops or replaces a table, drops a column, a user or a role, deletes or updates rows without a `WHERE`, deletes a folder with all in it (not one in the temporary folder of the system), rewrites or force-pushes git history, deletes a branch on the server, or changes settings whose file name says production |
| `access` | the name says it (`auth`, `secrets`, `permissions`, `signing` and others, as whole words), it is a key file, `.env`, a protected area or a build script of the server, or a line changes rights (`chmod`, `GRANT`) |
| `migration` | it is a program or SQL in a folder of migrations. When undoing it deletes something, the reason says what |
| `structure` | a new project file, or a dependency that is new or has another version |
| `finding` | the reviewer has an open `blocker` or `major` finding there that you did not reject |

`money` and `business logic` have no rule: they come from your own rules or from the agent that wrote the change (at most 5 marks for each card).

A `destructive` file shows three things before its change: what is lost, the way back, and whether there is a copy. The way back says what was found, for example "a part named down is there; reins did not check that it undoes this": read that part too. `reins` sees no backup, so the last one is always "not known". Its number is in no line to copy; you write it yourself.

**No mark does not say that a file is safe.** The rules read text, so they do not see: a statement that is put together when the program runs, a function of your project that deletes (`deleteTree(...)`), a deletion inside a library or a stored procedure, a column that loses data by a new type, a `WHERE` that holds for every row (`id > 0`), SQL that a `SELECT` hands to a function, a deletion by the tool of a cloud (`terraform destroy`), `rm` in the image of a container, a file that is no text or larger than 2 MB (the list names those). Tests are left out for deletions and rights, and documents for all but their names. The rules for SQL and for migrations (plain SQL, EF Core, Flyway, Rails, Alembic, Prisma and the like) were tried on small examples only, not yet on a real project with a database.

Your own rules are a list in `pipeline.manifest.json`:

```json
"review": { "marks": [
  { "files": "src/Billing/**", "kind": "money", "why": "invoices" },
  { "files": "src/**", "text": "deleteTree", "kind": "destructive", "why": "deletes folders for good" },
  { "files": "specs/**", "kind": "structure", "off": true, "why": "documents" } ] }
```

- `files` is a path or a pattern from the workspace folder. `text` is plain text that an added line must hold; upper and lower case are the same.
- `off` takes a mark of `reins` of that kind away, never a `destructive` one, a finding or a mark of an agent. The list says how many were taken away and by which rule.
- The rules count as they were when the first round of this work was opened, so a change of them works from the next session on, and it is marked itself. When the change was made before the round you look at, the list says so. When the workspace folder has no git, or git does not have the manifest, they count as they are on disk, and the list says so.
- A rule that cannot be used is named by `review open` and in the list. So are the rules that mark more than a third of the files: when much is marked, a mark says little.

The lanes `micro` and `spike` have no review round, so nothing is marked there.

`review_rounds` in `lane.yml` limits the rounds that end with changes (3 when it is not there). At the limit the human approves, rejects, or allows one more round with `reins review more <session>`.

`reins queue` shows what waits for the human in all workspaces.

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
Run SDLC for: fix typo in README
```

1. Session created; the coordinator opens `micro` by itself and says so in one line.
2. A short spec, then the change; no gate between them.
3. Developer: short code plan in session artifacts → fix → dev gate → you approve the spec and the change (the one gate) → PR.
   The gate warns when more than three files changed outside of tests, `_code_agent/` and `specs/`.
4. No Tester phase.

### Spike — explore before committing

```text
Run SDLC for: spike — should we use Riverpod or Bloc for new module?
```

1. Lane `spike` confirmed — no Phase 7 / no Spec Kit `implement` step.
2. Coordinator may invoke **`spec-grilling`** to stress-test options against `GLOSSARY.md` and code.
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

With an implement card `reins` claims the issue (`step next`) and closes it (`step done`); without a card the agent
does.

```bash
# Issues — what work exists
br create "Implement rate limit service" --parent epic-id
br ready
br close task-142 --reason "Merged in PR 55"   # only for work without a card, and the epic

# Pipeline — where the SDLC run is
$S start $SESSION 7 7.4 developer "Implement RateLimitService"
$S gate $SESSION pass dev-gate task-142
```

| Question | Use |
|----------|-----|
| What tasks are unblocked? | `br ready` |
| What phase are we in? | `checkpoint resume` |
| Close the work item | `reins step done` for a card, else `br close` |
| Resume after weekend | `checkpoint resume` + coordinator |

---

## Troubleshooting

| Problem | Fix |
|---------|-----|
| Coordinator lost context | `checkpoint resume {session}` |
| Chat is huge / expensive | Stop pasting; use `save`/`link` + paths |
| `reins` not found | `dotnet tool install -g Reins` or set `AI_PIPELINE_HOME` |
| Manifest `needs_adapt` | Run `/pipeline-adapt mode=init` first |
| Gate scripts missing | `reins update` |
| Wrong lane | Say an explicit lane id (*"use short"*) — coordinator updates `flow` after confirm |

---

## Further reading

- [agent-workflow.md](agent-workflow.md) — full 10-phase table and gate scripts
- [reference/pipeline-flows.md](reference/pipeline-flows.md) — parallelism, grilling vs critique, Spec Kit lanes
- [reference/agent-checkpoints.md](reference/agent-checkpoints.md) — schema and command reference
- [reference/pipeline-spec.md](reference/pipeline-spec.md) — canonical design
- Spec Kit skill: `core/skills/spec-kit/SKILL.md`
- Checkpoint skill: `core/skills/checkpoint/SKILL.md`
- Spec grilling: `core/skills/spec-grilling/SKILL.md` (Phase 2 / 5 / spike)
