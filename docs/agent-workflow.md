# Agent Workflow — DartPubRepo SDLC

How to run features and changes through the **10-phase, coordinator-led** agent pipeline in Cursor (or any agent that reads `AGENTS.md`).

**Canonical design:** [pipeline-refactor.mdc](pipeline-refactor.mdc) · **Checkpoints:** [agent-checkpoints.mdc](agent-checkpoints.mdc) · **Code style:** [dotnet-code-style.mdc](dotnet-code-style.mdc)

---

## Bootstrap (new repo or re-adapt)

For **foreign repos**, install the dotnet tool then minimal scaffold:

```bash
dotnet tool install -g Agentic.Tool --add-source /path/to/ai-dev-pipeline/artifacts --version 0.1.0-local
cd /path/to/target-repo
agentic-tool install --host auto
```

Then in agent chat (**graphify runs first** inside adapt):

```text
Run .agents adapt
```

Adapt runs stack-selector, gets your confirmation, then `agentic-tool apply` extracts the catalog.

When `pipeline.manifest.json` has `"status": "ready"`, use the workflow below.

See [install.md](install.md) and [reference/cross-repo-install.md](reference/cross-repo-install.md).

---

## Quick start

In Cursor chat:

```text
Run SDLC for: {short description of the feature or change}
```

Or invoke the **`sdlc-orchestrator`** skill / **`coordinator`** agent.

The coordinator will:

1. Pick the **cheapest safe lane** (full, fast, or short).
2. Create a **checkpoint session** under `_code_agent/{YYYYMMDD-slug}/`.
3. Route work to specialist agents (you approve at each gate).
4. Close beads issues and open an **Azure DevOps PR** after your final approval.

**Human review is mandatory** after every gate — agents propose, you dispose. See [.cursor/rules/human-review.mdc](../.cursor/rules/human-review.mdc).

---

## Five lanes — which one runs?

The coordinator picks the **cheapest safe lane**. If you ask for **full** but a lighter lane
is enough, it **warns you** to save tokens; you can override.

**Practical guide:** [lanes-and-checkpoints.md](lanes-and-checkpoints.md) · **Spec:**
[reference/pipeline-flows.md](reference/pipeline-flows.md)

```mermaid
flowchart TD
  Start([New work]) --> Q0{Exploration only?}
  Q0 -- yes --> SPIKE[[Spike]]
  Q0 -- no --> Q1{Bug + repro?}
  Q1 -- yes --> FAST[[Fast]]
  Q1 -- no --> Q2{Single file / trivial?}
  Q2 -- yes --> MICRO[[Micro]]
  Q2 -- no --> Q3{Small, unit-testable?}
  Q3 -- yes --> SHORT[[Short]]
  Q3 -- no --> FULL[[Full]]
```

| Lane | Use when | Phases (summary) | Tester? |
|------|----------|------------------|---------|
| **Spike** | Explore approach; no code delivery | 1 → 2-lite → 5-lite → session | No |
| **Micro** | One-file trivial chore | 7 → 9 → 10 | No — dev unit tests |
| **Short** | Small refactor; no API/data/infra/auth | 6 → 7 → TL → 9 → 10 | No |
| **Fast** | Bug with repro; no contract/data | 1 → 6 → 7 → 8 → 9 → 10 | Yes |
| **Full** | Feature, API/data, infra, auth | 1 → 10 | Yes |

Tag: `flow: spike|micro|short|fast|full` on the tracker issue + `state.json`. Only **full**
writes `INTAKE-NNNN.md`.

---

## Grilling with docs (optional skill)

For structured one-question-at-a-time grilling with inline glossary and ADR updates, the
coordinator or specialist may invoke **`grill-with-docs`**:

```text
Run grill-with-docs for: {brief — phase 2 business options | phase 5 design fork | spike question}
```

See `core/skills/grill-with-docs/SKILL.md` (from
[mattpocock/skills](https://github.com/mattpocock/skills/tree/main/skills/engineering/grill-with-docs)).

---

## The 10 phases (full pipeline)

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

| # | Phase | Who | You get |
|---|-------|-----|---------|
| 1 | **Intake** | Coordinator | `INTAKE-NNNN.md`, lane, checkpoint session |
| 2 | **Business grilling** | BA | Edge cases + **all functional options** per behavior (chosen + rejected) |
| 3 | **PO check** *(optional)* | You + coordinator | Go / no-go |
| 4 | **Requirements** | BA | `REQ-NNNN-*.md` + mermaid diagram |
| 5 | **Design** | Architect | SDD, TDD, optional ADR + mermaid |
| 6 | **Planning** | Team Lead + DevOps | `br` tasks, implementation plan, infra, open technical questions |
| 7 | **Implementation** | Developer | Code (steps 7.1–7.9) + TL code review |
| 8 | **Testing** | Tester | Adversarial tests + `TEST-NNNN-*.md` |
| 8.5 | **Security** *(if auth/storage)* | Security reviewer | Sign-off or findings |
| 9 | **Review** | You + tech-writer | Docs/OpenAPI sync; final approval |
| 10 | **Closeout & PR** | Coordinator | `br` close, sync, Azure DevOps PR |

**Pattern at every step:** artifact → gate script PASS → **your approval** → next phase.

### Grilling vs critique

| Stage | Type | Who |
|-------|------|-----|
| Phase 2 | **Grill** — edge cases + functional options | `ba-analyst` |
| Phase 5 | **Grill** — design alternatives | `architect` |
| Phase 6 | **Critique** — plan + DoR | `team-lead` + human |
| Phase 7.1–7.3 | **Grill** — code plan + mermaid (session artifact) | `developer` |
| Phase 7→8 | **Critique** — code review | `team-lead` |
| Phase 8 | **Critique** — adversarial tests | `tester` |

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

**Playbook:** [.cursor/skills/sdlc-orchestrator/SKILL.md](../.cursor/skills/sdlc-orchestrator/SKILL.md)

---

## Planning & parallel tasks (Phase 6)

The **team-lead** splits work so **one tracker task = one developer assignment**. The plan
includes **parallel tracks** (disjoint file ownership) and mermaid DAG + workflow diagrams.

The **coordinator** dispatches parallel-safe tasks as **separate developer runs** — never two
tasks in one brief.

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
| 7.9 | Handoff → coordinator → **TL code review** → Tester (full/fast) |

Code must follow [dotnet-code-style.mdc](dotnet-code-style.mdc).

**Short flow:** 7.1–7.4 + 7.5 + 7.7 + 7.8 + 7.9 — skip 7.6 and Phase 8.

---

## Planning with beads (`br`)

Work items live in **beads_rust**, not in checkpoints:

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
| **graphify** | Final knowledge graph (not per-run state) |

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
pwsh .cursor/skills/checkpoint/scripts/checkpoint.ps1 resume 20260609-your-slug
```

Then tell the coordinator: *"Resume session `20260609-your-slug`"* — it reads `state.json`, shows context, re-runs the last gate, continues from `next_action`.

**How-to:** [lanes-and-checkpoints.md](lanes-and-checkpoints.md) · **Schema:**
[reference/agent-checkpoints.md](reference/agent-checkpoints.md)

---

## Gate scripts

Run from repo root. **Do not advance if exit code ≠ 0.**

```powershell
# After requirements (Phase 4)
pwsh .cursor/skills/sdlc-orchestrator/scripts/validate-requirements.ps1 docs/sdlc/requirements/REQ-NNNN-slug.md

# After design (Phase 5)
pwsh .cursor/skills/sdlc-orchestrator/scripts/validate-design.ps1 NNNN

# After planning (Phase 6)
pwsh .cursor/skills/sdlc-orchestrator/scripts/validate-tasks.ps1 NNNN

# After implementation (Phase 7)
pwsh .cursor/skills/sdlc-orchestrator/scripts/run-dev-gate.ps1

# After testing (Phase 8)
pwsh .cursor/skills/sdlc-orchestrator/scripts/run-test-gate.ps1
```

Agents self-check; the **coordinator re-runs** the gate authoritatively before advancing.

---

## Artifacts & templates

| Output | Path | Template |
|--------|------|----------|
| Intake | `docs/sdlc/requirements/INTAKE-NNNN.md` | `templates/intake.md` |
| Requirements | `docs/sdlc/requirements/REQ-NNNN-*.md` | `templates/requirements.md` |
| Design | `docs/sdlc/design/SDD-NNNN-*.md`, `TDD-NNNN-*.md` | `templates/sdd.md`, `tdd.md` |
| Plan | `docs/sdlc/design/IMPLEMENTATION-PLAN-NNNN.md` | `templates/task-brief.md` |
| Tests | `docs/sdlc/test-reports/TEST-NNNN-*.md` | `templates/test-plan.md` |
| Edge cases | (section in REQ / grilling) | `templates/edge-case-checklist.md` |
| Traceability | (in plan + TEST report) | `templates/traceability-matrix.md` |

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

Definitions: [.cursor/agents/](../.cursor/agents/) · Index: [AGENTS.md](../AGENTS.md)

---

## Useful skills

| Skill | When |
|-------|------|
| `sdlc-orchestrator` | Full coordinator playbook |
| `checkpoint` | Read/write `_code_agent/` sessions |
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

Coordinator tags `flow: short` → TL creates one task → dev writes code plan to session → implement → TL review → your approval → PR. No Tester phase.

### Trivial one-file change (micro)

```text
Run SDLC for: fix typo in log message in RateLimitService (micro lane)
```

Coordinator tags `flow: micro` → one task → dev code plan in `_code_agent/.../artifacts/tasks/` → unit test → your approval → PR. No formal implementation plan doc.

### Exploration (spike)

```text
Run SDLC for: evaluate Redis vs in-memory for rate limiting (spike — no implementation)
```

Coordinator tags `flow: spike` → lite grilling → architect sketches options with mermaid in `artifacts/spike/` → you decide: full pipeline, short, or abandon.

### Bug (fast)

```text
Run SDLC for: fix 500 on GET /api/packages/foo when package missing (bug, fast path)
```

Intake → TL plans fix task → dev → Tester writes **regression test** (fail before, pass after) → review → PR.

### Resume

```text
Resume SDLC session 20260609-rate-limiting
```

---

## Rules of thumb

1. **Approve explicitly** before the coordinator advances a phase or closes issues.
2. **Prefer the lightest lane** when safe — spike/micro/short/fast before full.
3. **One developer = one task** — parallel = separate dispatches with disjoint files.
4. **Code plan in session** before 7.4 — mermaid mandatory (`templates/code-plan.md`).
5. **Never commit secrets** — keys, tokens, real connection strings.
6. **Checkpoints + tracker** — use both; don't duplicate issue state into `_code_agent/`.
7. **Grill in Phase 2/5/7.1** — critique in plan review, code review, testing.

---

## Further reading

- [reference/pipeline-flows.md](reference/pipeline-flows.md) — lanes, parallel, critics, session artifacts
- [pipeline-refactor.mdc](pipeline-refactor.mdc) — full specification
- [pipeline-review.mdc](pipeline-review.mdc) — review notes and applied fixes
- [universal-pipeline-proposal.mdc](universal-pipeline-proposal.mdc) — reusing this pipeline on other projects (manifest + install/detect skill)
- [CLAUDE.md](../CLAUDE.md) — project stack, commands, beads workflow
