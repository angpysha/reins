# Agent Workflow — Universal SDLC Pipeline

How to run features and changes through the **Spec-Driven, coordinator-led** agent pipeline.
Lanes run in **Claude Code** (proven); Copilot CLI, Gemini CLI and OpenCode have unverified
adapters. Cursor, Windsurf and Codex get the skills and rules only: `reins step next`
refuses to run a lane there.

**Spec-Driven backbone:** [GitHub Spec Kit](https://github.github.com/spec-kit/) — every phase
drives a `/speckit.*` command; `spec.md` / `plan.md` are canonical, and so is the task list: the `br` issues
with tracker `beads` (`tasks.md` is rendered from them), `tasks.md` with any other tracker. Playbook:
`core/skills/spec-kit/SKILL.md` (agent-folder skill) · **Checkpoints:** [reference/agent-checkpoints.md](reference/agent-checkpoints.md)

---

## Bootstrap (new repo or re-adapt)

Install the tool once (from this repo: `pwsh ./scripts/install-local.ps1`), then in the target repo:

```bash
cd /path/to/target-repo
reins install --host claude     # first time only (add cursor for its skills and rules)
```

Then in Claude Code:

```text
/pipeline-adapt mode=init
```

Adapt runs **project-intake** (greenfield `PROJECT.md`), **code-search** (Serena MCP →
codesearch / mcp-codebase-search → Grep/Glob), stack scoring, your confirmation, then
`reins recommend` + `reins update`, and seeds `/speckit.constitution` from
`PROJECT.md`.

Day-to-day commands (all print examples with `reins help <command>`):

| When | Command |
|------|---------|
| `reins` was upgraded | `reins update` |
| Add / change IDEs | `reins update --host cursor,claude` |
| Stack or PROJECT.md changed | `/pipeline-adapt mode=update` |
| Something looks off | `reins verify` |
| Resume a session in a new chat | `reins checkpoint resume <session>` |
| All repos at a glance | `reins dashboard` |
| What a session cost | `reins usage show <session>` |

Full reference with examples: [reference/cli.md](reference/cli.md).

When `pipeline.manifest.json` has `"status": "ready"`, use the workflow below.

**Before specialists:** every “Run SDLC for: …” runs **preflight** (ready manifest →
session bound → lane confirmed), then Spec Kit phase commands. See
[lanes-and-checkpoints.md](lanes-and-checkpoints.md).

See [install.md](install.md) and [reference/cross-repo-install.md](reference/cross-repo-install.md).

---

## Preflight (blocks SDLC start)

The coordinator **must not** dispatch specialists or advance Spec Kit phase work until
these pass, in order: **ready manifest → session bound → lane confirmed**.

| Failure | What you see / next action |
|---------|----------------------------|
| Manifest missing or `status` ≠ `ready` (e.g. `needs_adapt`) | Stop. Run `reins install` if needed, then **`/pipeline-adapt mode=init`**. Re-check `pipeline.manifest.json`. |
| `catalog_version` ≠ the first number of `reins version` | Stop. Run `reins update` (keeps your settings, re-links IDEs, verifies). |
| `spec_kit.enabled` but `.specify/` missing | Stop. Run `reins update` (initializes Spec Kit + one integration per IDE). |
| No `_code_agent/{session}/` or incomplete `state.json` | Stop. Coordinator **creates/resumes** the session and binds Spec Kit twin ids (`feature_directory` + `.specify/feature.json`) before specialists. |
| `lane_status=pending_human_decision` / no `flow` | A small change that fits a lane with `self_start` (`micro`): the coordinator opens it by itself and says so. Else stop. Reply with an explicit lane id from `reins lanes`. Vague “just do it” is not enough — coordinator re-asks; `step next` refuses a session without a confirmed lane. |
| Verify named MISS (pack skill, beads rule, host projection) | Fix the named gap, re-run verify, then restart SDLC. |

Entry skill: `core/skills/sdlc-orchestrator/SKILL.md` · Agent (preflight):
`core/agents/coordinator.md` (When invoked).

---

## Quick start

In Claude Code chat:

```text
Run SDLC for: {short description of the feature or change}
```

Or invoke the **`sdlc-orchestrator`** skill / **`coordinator`** agent.

The coordinator will:

1. **Preflight** — refuse start until manifest is ready, session is bound, and the lane is
   confirmed (see table above).
2. **Create or resume** `_code_agent/{YYYYMMDD-slug}/` and bind `state.json` to the Spec Kit
   `feature_directory` (and `.specify/feature.json`) **before** any specialist runs.
3. Propose the **cheapest safe lane** (from `reins lanes`) and wait for your
   explicit lane id. Only `micro` it opens by itself, for a small change, and tells you in one line.
4. After confirm: create/switch the **git branch** with the always-on **branch-format**
   skill (`{type}/{ISO-week}-{slug}` when the Spec Kit branch-format preset is installed;
   Spec Kit feature dirs stay `specs/NNN-slug`) and drive the matching **`/speckit.*`**
   commands.
5. Run the lane's step loop: `reins step next` hands one card per step to an isolated
   run of the role's agent; you approve at each gate.
6. In lanes with a converge step: review (`/speckit.converge`), then fix + re-review while
   findings remain (cap 3 rounds); an escalation gate appears only when findings remain at the cap.
7. The `closeout` step (the epic in the tracker, PR per manifest `pr.type`) comes after the final gate.

**Session + Spec Kit bind is mandatory on every SDLC start** (including micro/spike), even in
SPEC-KIT DEGRADED mode. See [lanes-and-checkpoints.md](lanes-and-checkpoints.md) and
`contracts/session-state.schema.md`.

**Human review is mandatory** after every gate — agents propose, you dispose. See `rules/human-review.mdc`.

---

## Lanes — which one runs?

The lane catalog (when to use, cost rank, steps, human gates, roles, budgets) and each lane's
flowchart and step table are **generated from the lane packages** in
[reference/pipeline-flows.md](reference/pipeline-flows.md) §1 and §5; `reins lanes`
lists the lanes of your install (packs and project lanes included).

The coordinator **proposes** the **cheapest safe lane** and waits for your explicit lane id.
A lane with `self_start: true` (`micro`) it opens without asking when the change fits: no API, data,
infrastructure or auth change, and not more than three files expected. You then approve once, the finished change.
If you ask for a heavier lane than needed, it **warns you** to save tokens; you can override.

**Practical guide:** [lanes-and-checkpoints.md](lanes-and-checkpoints.md)

Tag: `flow: <lane id>` on the tracker issue + `state.json`.

### No agent work outside a lane

`reins lane-only on` (in a terminal) switches a rule on for a workspace and its session copies: without a run in
progress no agent changes a file there or in a listed repo. An edit is blocked, and the message says how to go on: the
agent opens a `micro` session itself for a small change, and proposes a lane for a larger one. Files git ignores,
`_code_agent/`, `specs/` and `.agents/` stay free.

Only you free a chat, one at a time: type `reins off` as a whole message in Claude Code (`reins on` ends it), or run
`reins lane-only bypass --chat ID` in a terminal, which is the only way for Copilot. The block names the command with the
id. A new chat is under the rule again. The files a freed chat changed are kept for the dashboard, without their content.

The rule works through the hooks of `reins`, so a host without them does not have it, and a command is checked by its text
alone: a script or a build tool that writes files is not seen.

---

## Grilling with docs (optional skill)

For structured one-question-at-a-time grilling with inline glossary and ADR updates, the
coordinator or specialist may invoke **`spec-grilling`**:

```text
Run spec-grilling for: {brief — phase 2 business options | phase 5 design fork | spike question}
```

See `core/skills/spec-grilling/SKILL.md` (ours). The skills `grill-me`, `grilling`,
`grill-with-docs` and `domain-modeling` are vendored verbatim from
[mattpocock/skills](https://github.com/mattpocock/skills) v1.3.2 (MIT), see `core/vendored.yml`;
`spec-grilling` adds the Spec Kit routing on top and is not part of upstream.

---

## The 10 phases (role view of the full lane)

The phases below say **who** does what. The **order of steps** in every lane, including which
steps a lighter lane drops, is only what its package defines: see the generated §5 of
[reference/pipeline-flows.md](reference/pipeline-flows.md).

```mermaid
flowchart LR
  P1[1 Intake] --> P2[2 Grilling]
  P2 --> P3[3 PO optional]
  P3 --> P4[4 Requirements]
  P4 --> P5[5 Design]
  P5 --> P6[6 Planning]
  P6 --> P7[7 Implementation]
  P7 --> P8[8 Testing]
  P8 --> SEC[8.5 Security]
  SEC --> P9[9 Review]
  P9 --> P10[10 PR]
```

| # | Phase | Who | Spec Kit | You get |
|---|-------|-----|----------|---------|
| 1 | **Intake** | Coordinator | git branch via `branch-format` + seed `/speckit.specify` | `INTAKE-NNNN.md`, lane, checkpoint session, `specs/NNN-slug/` |
| 2 | **Business grilling** | BA | `/speckit.clarify` | Edge cases + **all functional options** per behavior (chosen + rejected); updates `spec.md` |
| 3 | **PO check** *(optional)* | You + coordinator | — | Go / no-go |
| 4 | **Requirements** | BA | `/speckit.specify` (finalize) | `spec.md` (canonical) + `REQ-NNNN-*.md` supplement + mermaid |
| 5 | **Design** | Architect | `/speckit.plan` + `/speckit.checklist` | `plan.md` (canonical) + SDD, TDD, optional ADR + mermaid |
| 5→6 | **Design context** | Architect (hub: design-context) | optional `/speckit.design-context.critique` then `/speckit.design-context.scan` if thin | `design-context.md`, ADRs/RFCs, task-split hints (supplements; critique is readonly) |
| 6 | **Planning** | Team Lead + DevOps | `/speckit.tasks` → `/speckit.analyze` | `br` issues (canonical) + rendered `tasks.md`, implementation plan, infra; without `beads`: `tasks.md` (canonical) |
| 7 | **Implementation** | Developer | `/speckit.implement` (one card per parallel task) | Code (steps 7.1–7.9) |
| 8 | **Testing** | Tester | — (one `test` step for the whole batch) | Adversarial tests + `TEST-NNNN-*.md` |
| 8→9 | **Converge** | Team Lead (review role) | `/speckit.converge`; fix with `/speckit.implement` while findings remain (cap 3) | Findings list; escalation gate only if findings remain at the cap |
| 8.5 | **Security** *(only when the planning handoff reports `touches_security`; a missing value counts as true)* | Security reviewer | — | Sign-off or findings; otherwise skipped with a `step_skipped` event |
| 9 | **Review** | Tech-writer (`docs` step), then you (final gate) | — | Docs/OpenAPI sync; final approval |
| 10 | **Closeout & PR** | DevOps (`closeout` step, after the final gate) | — | `br` close, sync, PR |

**Pattern at every step:** `/speckit.*` command → artifact → `/speckit.analyze` or `/speckit.checklist` (pre-check) → gate script PASS → **your approval** → next phase.

The **constitution** (`.specify/memory/constitution.md`, seeded from `PROJECT.md` via
`/speckit.constitution` during adapt) is enforced across all phases.

### Grilling vs critique

| Stage | Type | Who | Spec Kit |
|-------|------|-----|----------|
| Phase 2 | **Grill** — edge cases + functional options | `ba-analyst` | `/speckit.clarify` |
| Phase 5 | **Grill** — design alternatives | `architect` | `/speckit.plan` |
| Phase 5→6 | **Critique** — architecture sufficiency (readonly) | `design-context` | `/speckit.design-context.critique`; scan if recommended |
| Phase 6 | **Critique** — plan + DoR | `team-lead` + human | `/speckit.analyze` before gate |
| Phase 7.1–7.3 | **Grill** — code plan + mermaid (session artifact) | `developer` | reads the card's task (`br show`, or `tasks.md`) |
| Phase 8 | **Critique** — adversarial tests | `tester` | — |
| Phase 8→9 | **Critique** — converge review | `team-lead` | `/speckit.converge` |

Business grilling (Phase 2) and technical critique (Phase 6+) are **never mixed**.

---

## Coordinator hub — how agents talk

All specialist agents communicate **only with the coordinator**, never with each other:

```mermaid
flowchart TB
  YOU([You])
  COORD([Coordinator])
  YOU <--> COORD
  COORD <--> BA[ba-analyst]
  COORD <--> ARCH[architect]
  COORD <--> TL[team-lead]
  COORD <--> DEV[developer]
  COORD <--> TEST[tester]
  COORD <--> SEC[security-reviewer]
  COORD <--> OPS[devops]
  COORD <--> DOC[tech-writer]
```

The coordinator gives each agent a **small brief** (file paths, not full chat history) to keep context small.

**Driver:** the `coordinator` agent runs the step loop (`reins step next` / `step done`); entry skill: [core/skills/sdlc-orchestrator/SKILL.md](../core/skills/sdlc-orchestrator/SKILL.md)

---

## Planning & parallel tasks (Phase 6)

The **team-lead** splits work so **one tracker task = one developer assignment**. The plan
includes **parallel tracks** (disjoint file ownership) and mermaid DAG + workflow diagrams.

The planning handoff lists `parallel_tasks` (each with its files). With tracker `beads` the `id` of each is
its `br` id, and `reins step done` refuses an id `br show` does not find, and a task listed before one it waits
for. The lane's `implement`
fan-out gives **one card and one developer run per task** — never two tasks in one brief.
Tasks whose files overlap get sequential cards.

### Workspace with several repositories

`reins` is installed once, in the folder above the repositories, and `reins repos` lists them. Then:

- The requirements, plan and tasks briefs list the repos with their role and what each depends on.
- A task changes files of **one repo**. `step done` refuses a task with files in two, or with a folder above several (`apps/`).
- Tasks of a repo come before those of a repo that depends on it. The other order is a warning at `step done` and on the tasks gate. Tasks of one batch can still run at the same time, and `reject` at that gate ends the run in the shipped lanes: no command redoes only the tasks.
- A card that declares no files (a fix after the review, a test step, the micro lane) gets the list of repos with their commands, and the agent finds out which one the work is in.
- `reins` takes the repo of a card from its files. The brief names its folder, branch, packs, and build, test and format commands; skills and modules of other stacks are left out. A pack that is not installed in the workspace is a WARN with the fix (a FAIL in `reins verify`); the card still goes out.
- Give each repo its own test command. Without one its cards and the test gate use the workspace's: a script of a pack then works on that repo, any other command may not cover it, and `reins verify`, the brief and the gate say so.
- A listed repo may be a link to a repository outside the workspace, for example while an older setup still uses it: `ln -s ../old/api api`, then `reins repos add api`. Put `/api` in `.gitignore`, without a slash at the end. What the older setup changes there while a card is out counts as the change of the card, so work in a session copy when both are in use. Run `reins` commands in the workspace folder, or with `--target`: from inside a linked repo the workspace is not found.
- Two sessions at the same time need a folder each: `reins worktree add <session>` makes a copy with a worktree of every repo ([install.md](install.md#two-sessions-at-the-same-time)).

## Developer steps (Phase 7)

**One task per assignment.** For each `br` task:

| Step | What |
|------|------|
| 7.1 | Comprehend & plan → **code-plan.md** in session (`artifacts/tasks/{task-id}/`) |
| 7.2 | File map in code plan |
| 7.3 | Solution check + **mermaid** change flow — **Go** before 7.4 |
| 7.4 | Write code |
| 7.5 | Unit tests (required) |
| 7.6 | Integration tests *(if API/DB/blob touched)* |
| 7.7 | Polish — warnings, analyzers, format |
| 7.8 | Dev gate + tests |
| 7.9 | Handoff (`reins step done`; with tracker `beads` it closes the issue) → the lane's next step (`test` for the batch, then converge review) |

Code must follow [dotnet-code-style.mdc](dotnet-code-style.mdc).

**Short lane:** 7.1–7.4 + 7.5 + 7.7 + 7.8 + 7.9 — skip 7.6; the lane still runs its `test` step.

---

## Planning with beads (`br`)

With tracker `beads` (the default) work items live in **beads_rust** (`br`), not in checkpoints or `tasks.md`. **Never use `bd`** — legacy CLI;
hard lock: `rules/beads.mdc`.

With an implement card `reins` does the bookkeeping: `reins step next` claims the issue, `reins step done` closes it after it
accepted the handoff, and both render `tasks.md` again. A card whose issue waits for another card of the batch is held
and offered when that one is closed. An issue blocked from outside the batch, or assigned to somebody else, is not handed
out; `step next` says what the human can do. When `br` fails the work goes on, with a `WARN`, and the next command
tries the close again. The agent writes to `br` only without a card (`/speckit.implement` called by hand). Closeout
closes the epic and runs `br sync --flush-only`. The commands, for work without a card:

```bash
bv --robot-triage          # what to work on next
br ready                   # unblocked tasks
br show <id>
br update <id> --status=in_progress
br close <id> --reason="..."
br sync --flush-only       # export to .beads/issues.jsonl for git
```

| System | Tracks |
|--------|--------|
| **`br` / `.beads/`** | Issues, dependencies, close reasons |
| **`_code_agent/`** | Pipeline step progress (resume in new chat) |

---

## Checkpoints — resume in a new chat

Local folder (git-ignored):

```text
_code_agent/{YYYYMMDD-slug}/
  state.json
  events.jsonl
  steps/{phase}/{step}/     # per-step input/output/logs
  artifacts/
    tasks/{task-id}/code-plan.md   # developer plan + mermaid
  views/resume.toon       # TOON for resume in new chat
```

**Resume:**

```powershell
reins checkpoint resume 20260609-your-slug
```

Then tell the coordinator: *"Resume session `20260609-your-slug`"* — it reads `state.json`, shows context, re-runs the last gate, continues from `next_action`.

**How-to:** [lanes-and-checkpoints.md](lanes-and-checkpoints.md) · **Schema:**
[reference/agent-checkpoints.md](reference/agent-checkpoints.md)

---

## Gate scripts

Run from repo root. **Before each gate**, run the matching `/speckit.analyze` or
`/speckit.checklist` — a gate never passes on a red analyze. **Do not advance if exit code ≠ 0.**

```powershell
# After requirements (Phase 4) — run /speckit.analyze first
pwsh .agents/scripts/sdlc-gates/validate-requirements.ps1 docs/sdlc/requirements/REQ-NNNN-slug.md

# After design (Phase 5) — run /speckit.checklist first
pwsh .agents/scripts/sdlc-gates/validate-design.ps1 NNNN

# After planning (Phase 6) — run /speckit.analyze first
pwsh .agents/scripts/sdlc-gates/validate-tasks.ps1 NNNN

# After implementation (Phase 7)
pwsh .agents/scripts/sdlc-gates/run-dev-gate.ps1

# After testing (Phase 8) — run /speckit.converge before Phase 9
pwsh .agents/scripts/sdlc-gates/run-test-gate.ps1
```

In a workspace of several repositories the dev and test gates run every listed repo and then the workspace's own command
(a script of a pack as that command runs for each repo without its own instead);
`-Repo <id>` runs one repo, and the brief of a card of a repo names it so.

Agents self-check; the **coordinator re-runs** the gate authoritatively before advancing.

---

## Artifacts — three layers

| Layer | Path | Role |
|-------|------|------|
| **Spec Kit (canonical)** | `specs/NNN-slug/{spec,plan}.md`; `tasks.md` is rendered from `br` with tracker `beads` | SDD backbone — keyed via `.specify/feature.json` / session; git branch may use `{type}/{week}-{slug}` |
| **Session (working)** | `_code_agent/{session}/artifacts/sdlc/…` | REQ/SDD/TDD supplements, code plans, gate logs |
| **Published (final)** | `docs/sdlc/…` | After Phase 9 approval (`publish-sdlc.ps1`) |

Constitution: `.specify/memory/constitution.md` (long-lived, from `PROJECT.md`).

| Output | Spec Kit | Session supplement | Template |
|--------|----------|-------------------|----------|
| Constitution | `.specify/memory/constitution.md` | — | from `PROJECT.md` |
| Requirements | `specs/NNN-slug/spec.md` | `artifacts/sdlc/requirements/REQ-NNNN-*.md` | `templates/requirements.md` |
| Design | `specs/NNN-slug/plan.md` | `artifacts/sdlc/design/SDD-NNNN-*.md`, `TDD-NNNN-*.md` | `templates/sdd.md`, `tdd.md` |
| Plan / tasks | `specs/NNN-slug/tasks.md` | `artifacts/sdlc/design/IMPLEMENTATION-PLAN-NNNN.md` | `templates/task-brief.md` |
| Tests | — | `artifacts/sdlc/test-reports/TEST-NNNN-*.md` | `templates/test-plan.md` |
| Intake | — | `artifacts/sdlc/requirements/INTAKE-NNNN.md` | `templates/intake.md` |

Index: [docs/sdlc/README.md](sdlc/README.md)

BA, Architect, and Team Lead artifacts must include **valid mermaid** diagrams.

---

## Pull request (Phase 10)

Only **after your Phase 9 approval**:

```bash
git push -u origin feature/REQ-NNNN-slug

az repos pr create \
  --repository DartPubRepo \
  --source-branch feature/REQ-NNNN-slug \
  --target-branch main \
  --title "feat(REQ-NNNN): {title}" \
  --description "Implements REQ-NNNN. See TEST/REQ artifacts. Closes dartrepo-xxx."
```

Branch naming: `feature/` (full), `fix/` (fast), `chore/` (short). Default: **one PR per feature**; per-task PRs if you prefer smaller reviews (say so at Phase 6).

---

## Agent roster

| Agent | Invoke for |
|-------|------------|
| `coordinator` | Start/resume SDLC, routing, gates |
| `ba-analyst` | Grilling, requirements |
| `architect` | SDD, TDD, ADR |
| `team-lead` | Planning, TL code review |
| `developer` | Implementation (7.1–7.9) |
| `tester` | Phase 8 tests + report |
| `security-reviewer` | Auth/token/storage changes |
| `devops` | Infra plan + Helm/pipelines |
| `tech-writer` | API docs, README, OpenAPI |

Definitions: `.agents/agents/` in an install (`core/agents/` in the catalog) · Index: [AGENTS.md](../AGENTS.md)

---

## Useful skills

| Skill | When |
|-------|------|
| `sdlc-orchestrator` | Start a run ("Run SDLC for: ..."); the coordinator drives it as a step loop |
| `spec-kit` | Spec-Driven Development backbone (`/speckit.*` commands) |
| `code-search` | Codebase discovery (semantic MCP → default tools); Dedupe Ticket |
| `api-local-test` | Local backend API smoke tests via mcp2cli |
| `checkpoint` | Read/write `_code_agent/` sessions |
| `spec-grilling` | Structured grilling + Spec Kit/glossary/ADR routing |
| `run-unit-tests` | Unit + contract tests |
| `run-integration-tests` | `--all` with Postgres + Azurite |
| `ef-migration` | Script EF migrations (apply needs approval) |
| `aot-compat-check` | Native AOT trim warnings |
| `helm-expert` | Lint/template `dotnet-app` chart |

---

## Example sessions

### New feature (full)

```text
Run SDLC for: per-token publish rate limiting for write tokens
```

Coordinator → grilling (edge cases) → REQ → design → plan + `br` tasks → implement per task → test → your review → PR.

### Small chore (short)

```text
Run SDLC for: rename internal helper in ArchiveHelper (short flow)
```

Coordinator tags `flow: short` → spec → plan → tasks (one card per parallel task) → implement → test → converge review (fix loop, cap 3) → your approval → closeout/PR. No clarify, checklist, security or docs step.

### Trivial one-file change (micro)

```text
Run SDLC for: fix typo in log message in RateLimitService
```

Coordinator opens `micro` by itself, says so and tags `flow: micro` → minimal spec → implement (code plan in `_code_agent/.../artifacts/tasks/`, unit tests) → your approval of the short spec and the change → closeout/PR. No plan, tasks, test or review step. When more than three files changed (tests, `_code_agent/` and `specs/` not counted), the gate says so in a `WARN`; reject when the work needs a larger lane.

### Exploration (spike)

```text
Run SDLC for: evaluate Redis vs in-memory for rate limiting (spike — no implementation)
```

Coordinator tags `flow: spike` → one `specify` step (the question, options and a recommendation, mermaid sketches in `artifacts/spike/`) → your review → you decide: another lane or abandon. Nothing is implemented.

### Bug (fast)

```text
Run SDLC for: fix 500 on GET /api/packages/foo when package missing (bug, fast path)
```

Spec → plan → tasks → dev → Tester writes **regression test** (fail before, pass after) → re-analyze → your test gate → converge review → your approval → closeout/PR.

### Resume

```text
Resume SDLC session 20260609-rate-limiting
```

---

## Rules of thumb

1. **Approve explicitly** before the coordinator advances a phase or closes issues.
2. **Prefer the lightest lane** when safe — lowest cost rank first (`reins lanes`).
3. **One developer = one task** — parallel = one card per task, disjoint files.
4. **Code plan in session** before 7.4 — mermaid mandatory (`templates/code-plan.md`).
5. **Never commit secrets** — keys, tokens, real connection strings.
6. **Checkpoints + tracker** — use both; don't duplicate issue state into `_code_agent/`.
7. **Grill in Phase 2/5/7.1** — critique in plan review, code review, testing.
8. **Spec Kit is canonical** — drive `/speckit.*` each phase; run `/speckit.analyze` before gates; `/speckit.converge` before Phase 9.

---

## Further reading

- [reference/pipeline-flows.md](reference/pipeline-flows.md) — lanes, parallel, critics, session artifacts, Spec Kit chains
- [reference/pipeline-spec.md](reference/pipeline-spec.md) — canonical phase spec (§0 Spec Kit)
- [install.md](install.md) — install + Spec Kit init (Step 1b)
- [reference/agent-checkpoints.md](reference/agent-checkpoints.md) — checkpoint format
- `core/skills/spec-kit/SKILL.md` — `/speckit.*` command map and degraded mode
