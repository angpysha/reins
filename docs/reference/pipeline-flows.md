---
title: SDLC Pipeline — Lanes, Parallelism, Critics & Session Artifacts
status: accepted
parent: docs/agent-workflow.md
---

# SDLC Pipeline — Lanes, Parallelism, Critics & Session Artifacts

Operational guide for **which lane to propose and confirm**, **where grilling/critique
happens**, **how developers run one task at a time in parallel**, and **what lands in the
checkpoint session folder**.

Canonical phase table: [pipeline-spec.md](pipeline-spec.md). Day-to-day usage:
[agent-workflow.md](../agent-workflow.md).

---

## 0. Spec-Driven backbone (Spec Kit)

Every lane runs on **[GitHub Spec Kit](https://github.github.com/spec-kit/)**: each phase
drives the matching `/speckit.*` command and `spec.md` → `plan.md` → `tasks.md` are canonical.

**Canonical flow YAML:** `.specify/workflows/speckit/workflow.yml` (registry:
`.specify/workflows/workflow-registry.json`) — Spec Kit’s bundled Full SDD Cycle:
`specify` → `review-spec` (gate) → `plan` → `review-plan` (gate) → `tasks` → `implement`.
Do **not** invent a parallel workflow YAML for SDLC lanes. Note: `inputs.scope`
(`full` / `backend-only` / `frontend-only`) is Spec Kit **feature scope**, not a lane id.

Lanes trim which Spec Kit steps (and pipeline phases) run **after human lane confirm**:

| Lane | Spec Kit `workflow.yml` / chain |
|------|----------------------------------|
| **Full** | Full YAML cycle + pipeline extras (`clarify`, `checklist`, `analyze`, `converge`) |
| **Fast** | Core chain (`specify` → `plan` → `tasks` → `implement` → `converge`) + Tester |
| **Short** | `specify` → `plan` → `tasks` → `implement` → `converge` (clarify if ambiguous) |
| **Micro** | minimal `specify` → `implement` (plan optional) |
| **Spike** | `specify` only (no `implement`) |

`/speckit.analyze` + `/speckit.checklist` run **before** the matching pipeline gate as a
machine pre-check. See `core/skills/spec-kit/SKILL.md`. If Spec Kit is unavailable →
**SPEC-KIT DEGRADED** (hand-written SDLC docs, same gates).

---

## 1. Lane catalog (propose + human confirm)

The coordinator **proposes** the **cheapest lane that is still safe** and **waits** for an
explicit human lane id. Never silent `flow:` / auto-select (FR-003;
[`lane-proposal-card.md`](../../specs/005-stable-flow-observability/contracts/lane-proposal-card.md)).
Warn when a heavier lane is requested unnecessarily; “just do it” without a lane name → re-ask.

```mermaid
flowchart TD
  Start([New work]) --> Prop[Propose lane card]
  Prop --> Wait{Human names lane id?}
  Wait -- no --> Reask[Re-ask — stay pending]
  Wait -- yes --> Confirm[Confirm session + br tag]
  Confirm --> Q0{Exploration only —<br/>no code delivery?}
  Q0 -- yes --> SPIKE[[Spike lane<br/>1 → 2-lite → 5-lite]]
  Q0 -- no --> Q1{Bug + clear repro,<br/>no contract/data change?}
  Q1 -- yes --> FAST[[Fast<br/>1 → 6 → 7 → 8 → 9 → 10]]
  Q1 -- no --> Q2{Single file / trivial,<br/>no API/data/infra/auth?}
  Q2 -- yes --> MICRO[[Micro<br/>7 → 9 → 10]]
  Q2 -- no --> Q3{Small, unit-testable only,<br/>no API/data/infra/auth?}
  Q3 -- yes --> SHORT[[Short<br/>6 → 7 → TL → 9 → 10]]
  Q3 -- no --> FULL[[Full<br/>1 → 10]]
```

| Lane | When | Phases | Skips (token savings) | Formal SDLC docs |
|------|------|--------|----------------------|------------------|
| **Spike** | Explore approach; no shipped code | 1 → 2 (lite) → 5 (lite) | 3–4, 6–10 | Session only (`artifacts/spike/`) |
| **Micro** | One-file / trivial chore | 7 → 9 → 10 | 1–6, 8, 8.5 | Code plan in session only |
| **Short** | Small change; unit-testable | 6 → 7 → TL review → 9 → 10 | 1–5, 8, 8.5 | Plan + code plan |
| **Fast** | Bug with repro | 1 → 6 → 7 → 8 → 9 → 10 | 2–5 | Intake + plan |
| **Full** | Feature, contract, data, infra, auth | 1 → 10 | — | All artifacts |

### Lane tags (only after human confirm)

1. Update `state.json`: `lane_status=confirmed`, `flow: spike|micro|short|fast|full`,
   `lane_decision_source` (`human_accepted_proposal` | `human_override`).
2. When tracker is beads: `br` tag `flow:{lane}` on the active issue — never `bd`.

Until confirm, `lane_status` stays `pending_human_decision` and `flow` is absent.

### Spike lane detail

- **Output:** `_code_agent/{session}/artifacts/spike/` — options comparison, mermaid
  architecture sketches, recommendation, optional mini-ADR.
- **No Phase 7.** Human decides: abandon, re-run as full/short, or create a follow-up session.
- **Phase 2-lite:** only the edge cases / options relevant to the spike question (not full grilling).

### Micro lane detail

- Coordinator creates a **single tracker task** (or uses an existing one) with a one-line brief.
- Developer runs **7.1–7.9 compressed**; **code plan** (with mermaid) is mandatory but lives
  only under `_code_agent/{session}/artifacts/tasks/{task-id}/code-plan.md` — no
  `IMPLEMENTATION-PLAN-NNNN.md`.
- **No Tester** — dev unit tests in 7.5 are still required.
- **TL code-review** optional at coordinator discretion (default: yes for auth-adjacent files).

---

## 2. Grilling vs critique — where each happens

**Grilling** = enumerate options and edge cases *before* a decision is locked.
**Critique** = challenge an artifact or implementation *after* it exists.

```mermaid
flowchart LR
  subgraph grill [Grill — options before lock-in]
    G2[Phase 2 Business grill]
    G5[Phase 5 Design alternatives]
  end
  subgraph critic [Critique — challenge after artifact]
    C6[Phase 6 Plan + DoR gate]
    C73[Phase 7.3 Solution check]
    C7TL[TL code-review]
    C8[Phase 8 Adversarial tests]
    C85[Phase 8.5 Security]
    C9[Phase 9 Human]
  end
  G2 --> C6
  G5 --> C6
  C6 --> C73 --> C7TL --> C8 --> C85 --> C9
```

| Stage | Type | Who | What is challenged |
|-------|------|-----|-------------------|
| **2 — Business grilling** | Grill | `ba-analyst` (+ optional `grill-with-docs`) | Edge cases + **functional options** → **`spec.md`** via `/speckit.clarify` + `/speckit.specify`; glossary in `CONTEXT.md` |
| **5 — Design** | Grill | `architect` (+ `grill-with-docs`) | **Design Alternatives** → **`plan.md`** via `/speckit.plan`; ADRs supplement `plan.md` when criteria met |
| **6 — Planning** | Critique | `team-lead` + human gate | Task breakdown, DoR, traceability, parallel tracks, infra. Mermaid task DAG. |
| **7.1–7.3 — Code plan** | Grill + self-critique | `developer` | How to write code — file map, mermaid change flow, solution check before 7.4. |
| **7.3 — Plan critic** *(optional)* | Critique | `team-lead` | Complex/risky tasks: TL reviews code plan before 7.4 (coordinator routes). |
| **7 → 8 — Code review** | Critique | `team-lead` | Diff vs AC, file map, code style, security pre-screen. |
| **8 — Testing** | Critique | `tester` | Adversarial tests — break assumptions the dev missed. |
| **8.5 — Security** | Critique | `security-reviewer` | Auth, tokens, secrets, storage exposure. |
| **9 — Review** | Critique | human + `tech-writer` | Final approval; docs/OpenAPI sync. |

**Rule:** business grilling (Phase 2) and technical critique (Phase 6+) are **never mixed**
in the same conversation turn.

**`grill-with-docs` skill** — composes `grilling` + `domain-modeling` + `spec-kit`; uses
**`code-search`** (MCP first) before asking the human. **All resolved information is written
via `/speckit.*` into `spec.md` / `plan.md`**; `CONTEXT.md` and ADRs supplement only. See
`core/skills/grill-with-docs/SKILL.md`.

---

## 3. One developer = one task; parallel when safe

### Planning (Phase 6)

The **team-lead** produces (via `/speckit.tasks` → `/speckit.analyze` → `/speckit.taskstoissues`):

1. `tasks.md` (canonical, Spec Kit) + tracker issues — **one issue = one developer focus unit** (≤ 1 day).
2. **Parallel tracks** section — tasks grouped by disjoint file ownership.
3. Mermaid **task-dependency DAG** (mandatory).
4. Mermaid **implementation workflow** — which tracks can run concurrently.

```mermaid
flowchart TB
  subgraph trackA [Track A — disjoint files]
    T1[task-101]
    T2[task-102]
    T1 --> T2
  end
  subgraph trackB [Track B — disjoint files]
    T3[task-103]
  end
  T1 -.->|parallel OK| T3
```

**Parallel-safe when ALL hold:**

- Tasks are in different **parallel tracks** in the plan.
- **File ownership** sets do not overlap (plan documents `files:` per task).
- No shared migration or contract change in the same PR slice without ordering.
- Each task has passed **DoR**.

### Execution (Phase 7)

```mermaid
sequenceDiagram
  participant C as Coordinator
  participant D1 as developer task-A
  participant D2 as developer task-B
  participant TL as team-lead

  C->>C: br ready — find parallel-safe tasks
  par Track A
    C->>D1: one task + scoped brief
    D1->>C: code-plan artifact + 7.4-7.9
    C->>TL: code-review task-A
  and Track B
    C->>D2: one task + scoped brief
    D2->>C: code-plan artifact + 7.4-7.9
    C->>TL: code-review task-B
  end
  C->>C: Phase 8 when all tasks in batch done
```

**Hard rules:**

- A **developer instance handles exactly one tracker task** per assignment.
- The coordinator **never** bundles two tasks in one developer brief.
- Parallel dev work = **multiple coordinator dispatches** to separate developer runs (or
  separate chats), each with its own checkpoint step under
  `steps/7/{task-id}/`.
- Checkpoint / state updates are **serialized through the coordinator** (single writer).

---

## 4. Session folder artifacts

Checkpoints live under `_code_agent/{session}/`. **Spec Kit artifacts** live under
`specs/NNN-slug/` (canonical, keyed to feature git branch). Besides `state.json`,
`events.jsonl`, and `steps/`, the session carries **implementation supplements**:

```text
specs/NNN-slug/                    # Spec Kit — canonical (per feature branch)
  spec.md
  plan.md
  tasks.md
.specify/
  memory/constitution.md           # long-lived principles

_code_agent/{session}/
  state.json
  events.jsonl
  steps/{phase}/{step}/          # per-step checkpoint (input/output/logs)
  artifacts/
    sdlc/                          # working SDLC supplements (link to specs/)
      requirements/
      design/
      api/
      adr/
      test-reports/
      closeout/
    tasks/{task-id}/
      code-plan.md                 # developer 7.1–7.3 — mermaid mandatory
    spike/                         # spike lane only
    gates/
  views/
    resume.toon
```

**Published finals** land in `docs/sdlc/` only after Phase 9 via `publish-sdlc.ps1`.
During the run, `docs/sdlc/` may be empty or stale — session is source of truth.

### Code plan (developer 7.1–7.3)

- **Template:** `templates/code-plan.md`
- **Path:** `_code_agent/{session}/artifacts/tasks/{task-id}/code-plan.md`
- **Must include:** file map table + at least one **mermaid** diagram.
- **Checkpoint:** `checkpoint link` after 7.3 Go.

### Publish finals (Phase 9+)

```powershell
pwsh .cursor/skills/sdlc-orchestrator/scripts/publish-sdlc.ps1 -Session {session}
```

Copies `artifacts/sdlc/**` → `docs/sdlc/**`. Run only after Phase 9 human approval.

---

## 5. Phase flow by lane (quick reference)

### Full

```mermaid
flowchart LR
  P1[1 Intake] --> P2[2 Grill]
  P2 --> P4[4 REQ]
  P4 --> P5[5 Design]
  P5 --> P6[6 Plan]
  P6 --> P7[7 Impl per task]
  P7 --> P8[8 Test]
  P8 --> P9[9 Review]
  P9 --> P10[10 PR]
```

### Short

`6 → 7 (per task) → TL review → 9 → 10`

### Fast

`1 → 6 → 7 → 8 → 9 → 10`

### Micro

`7 (code plan in session) → 9 → 10`

### Spike

`1 → 2-lite → 5-lite → session artifacts → human decides next lane`

---

## 6. Token-saving checklist (coordinator)

At intake, verify (then **propose** — do not tag until human names a lane):

1. Could this be **spike** (explore only)?
2. Could this be **micro** (one file, no contract)?
3. Could this be **short** (no Tester phase)?
4. Could this be **fast** (bug with repro)?
5. Present the proposal card; wait for explicit `spike|micro|short|fast|full`.
6. If human insists on **full**, warn once, require an explicit lane id, then record
   override (`lane_decision_source=human_override`) and proceed.

At Phase 6, verify:

1. Tasks are small enough for **one dev = one task**.
2. Parallel tracks documented with **disjoint file ownership**.
3. Mermaid DAG present — avoids ambiguous ordering in Phase 7.

At Phase 7 start, verify:

1. Code plan written to **session artifacts** before 7.4.
2. Developer brief contains **paths only** — not full REQ/SDD paste.
