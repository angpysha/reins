---
title: SDLC Pipeline Refactor — Fixed 10-Phase Pipeline
status: accepted
owner: coordinator
---

# SDLC Pipeline Refactor — DartPubRepo

> **Status after increment D (spec 014, 2026-11-26).** This is the original proposal; the phase table and design stand, but file locations in "Files to update" and R4 are the pre-D layout. Now: `sdlc-orchestrator/SKILL.md` is a thin entry (35 lines), the coordinator is a kernel (about 99 lines), the gate scripts are at `.agents/scripts/sdlc-gates/`, artifact templates live in the role modules that use them, and lanes are the packages in `core/workflows/*` (the lane catalog and phase flow in [pipeline-flows.md](pipeline-flows.md) are generated from them). Lanes run as agent steps through `reins step next/done`; Cursor is not supported for lanes.

Proposal to replace the current 5-role pipeline (BA → Architect → TL → Dev → Tester)
with a **fixed, numbered 10-phase pipeline** that makes discovery explicit and breaks
the Developer phase into small, reviewable sub-steps.

Each phase keeps the established pattern:

```
agent produces artifact -> gate passes -> HUMAN REVIEW -> advance
```

Human review remains mandatory (see `.cursor/rules/human-review.mdc`).

---

## 0. Spec-Driven Development backbone (Spec Kit)

The pipeline runs on **[GitHub Spec Kit](https://github.github.com/spec-kit/)** — Spec-Driven
Development (SDD) where specifications are the center of AI-assisted work. Every phase drives
the matching `/speckit.*` command; Spec Kit artifacts are **canonical**; our SDLC docs
(REQ/SDD/TDD/TEST, ADRs, API contracts) **supplement and reference** them.

Playbook: `core/skills/spec-kit/SKILL.md` · Always-on rule: `core/rules/spec-kit.mdc`.

### Install (per repo)

```bash
uv tool install specify-cli --from git+https://github.com/github/spec-kit.git
reins update                   # inits Spec Kit + one integration per IDE host
```

Manifest: `spec_kit.enabled`, `spec_kit.integration`, `spec_kit.dir` (`.specify`),
`spec_kit.specs_dir` (`specs/`).

### Phase ↔ `/speckit` command map

| Phase | Command | Canonical artifact |
|-------|---------|-------------------|
| adapt / intake | `/speckit.constitution` | `.specify/memory/constitution.md` (from `PROJECT.md`) |
| 1 Intake | git branch via `branch-format` + seed `/speckit.specify` | `specs/NNN-slug/spec.md` |
| 2 Business grilling | `/speckit.clarify` | updates `spec.md` |
| 4 Requirements | `/speckit.specify` (finalize) | `spec.md` (+ REQ supplement) |
| 5 Design | `/speckit.plan` + `/speckit.checklist` | `plan.md` (+ SDD/TDD/ADR/contracts) |
| 6 Planning | `/speckit.tasks` → `/speckit.analyze` | `br` issues + rendered `tasks.md`; without tracker `beads`: `tasks.md` (+ IMPLEMENTATION-PLAN) |
| 7 Implementation | `/speckit.implement` (one task) | code |
| 8 Testing | `/speckit.analyze` | TEST report |
| 8→9 Convergence | `/speckit.converge` (loop to implement) | appended tasks until converged |

**Gate coupling:** `/speckit.analyze` and `/speckit.checklist` run **before** the matching
pipeline gate script as a machine pre-check. Gates remain authoritative. If Spec Kit is
unavailable → **SPEC-KIT DEGRADED** (hand-written SDLC docs, same gates).

Feature **directory** context is keyed via `.specify/feature.json` / `specs/NNN-slug/`.
When the Spec Kit **branch-format** preset is installed, the **git branch** uses
`{type}/{ISO-week}-{slug}` (always-on `branch-format` skill) and is independent of the
spec directory name.

### Artifact layers

| Layer | Path | When |
|-------|------|------|
| Constitution | `.specify/memory/constitution.md` | Long-lived; seeded at adapt |
| Spec Kit (canonical; `tasks.md` only without tracker `beads`) | `specs/NNN-slug/{spec,plan,tasks}.md` | Per feature (directory); git branch may differ |
| Session (working) | `_code_agent/{session}/artifacts/sdlc/…` | Phases 1–8 |
| Published (final) | `docs/sdlc/…` | After Phase 9 (`publish-sdlc.ps1`) |

---

## 1. Fixed 10-phase pipeline

```mermaid
flowchart TB
  P1[1. Intake] --> P2[2. Business Clarification - edge cases]
  P2 --> P3[3. PO / Value check - optional]
  P3 --> P4[4. Requirements - BA]
  P4 --> P5[5. Design - Architect]
  P5 --> P6[6. Planning - Team Lead + DevOps]
  P6 --> P7[7. Implementation - Developer]
  P7 --> P8[8. Testing - Tester]
  P8 --> SEC[8.5 Security review - conditional]
  SEC --> P9[9. Review - Human]
  P9 --> P10[10. Closeout]
```

| #  | Phase | Owner | Spec Kit | Input | Output | Gate / exit condition |
|----|-------|-------|----------|-------|--------|------------------------|
| 1  | **Intake** | coordinator | branch + `/speckit.specify` | Raw `Run SDLC for: {feature}` + input params | `INTAKE-NNNN.md` + `specs/NNN-slug/spec.md` (seed) | Params recorded; feature branch created via `branch-format` when preset installed |
| 2  | **Business Clarification ("Grilling")** | `ba-analyst` | `/speckit.clarify` | Intake block | Updates `spec.md`; business Q&A (edge cases + functional options) | All edge cases + decisions recorded in `spec.md` |
| 3  | **PO / Value check** *(optional)* | coordinator + human | — | Answered Q&A | Go / No-go + priority confirmation | Human says "proceed". **Skippable** |
| 4  | **Requirements** | `ba-analyst` | `/speckit.specify` | Phases 1–3 | `spec.md` (canonical) + `REQ-NNNN-*.md` supplement + mermaid | `/speckit.analyze` → `validate-requirements.ps1` PASS + human approve |
| 5  | **Design** | `architect` | `/speckit.plan` + `/speckit.checklist` | `spec.md` | `plan.md` (canonical) + SDD/TDD/ADR supplements + mermaid | `/speckit.checklist` → `validate-design.ps1` PASS + human approve |
| 6  | **Planning** | `team-lead` (+ `devops`) | `/speckit.tasks` → `/speckit.analyze` | `plan.md` | `br` issues (canonical) + rendered `tasks.md` + IMPLEMENTATION-PLAN supplement | `/speckit.analyze` → `validate-tasks.ps1` PASS + human approve |
| 7  | **Implementation** | `developer` | `/speckit.implement` | one task: a `br` issue, or a `tasks.md` line without `beads` (**DoR**); code plan in session before 7.4 | Code (7.1–7.9); one dev per task | `run-dev-gate.ps1` PASS per task → **TL code-review gate** |
| 8  | **Testing** | `tester` | `/speckit.analyze` | Code + `spec.md` ACs | Adversarial tests + `TEST-NNNN-*.md` | `run-test-gate.ps1` PASS |
| 8→9 | **Convergence** | coordinator | `/speckit.converge` | Implementation + artifacts | Appended tasks until converged; loop to `/speckit.implement` | Converge reports feature complete |
| 8.5 | **Security review** *(conditional)* | `security-reviewer` | — | Code + diff + `spec.md` security ACs | Findings / sign-off | Auth/token/storage touched; else skip |
| 9  | **Review** | human | — (after converge green) | All artifacts + diff | Approval / change requests | Human approves (mandatory) |
| 10 | **Closeout & PR** | coordinator (+ `devops`) | — | Approved work | `br` close, sync, PR | JSONL flushed, PR opened |

### Notes

- **Spec Kit is the SDD backbone.** `spec.md` / `plan.md` under `specs/NNN-slug/` are canonical;
  REQ/SDD/TDD/TEST supplements live in the session folder and link to them.
- **The task list depends on `tracker.type`.** `beads`: the `br` issues are canonical and `tasks.md` is
  rendered from them, never edited; `/speckit.taskstoissues` is not run. Another tracker or `none`:
  `tasks.md` is canonical, and with `github` `/speckit.taskstoissues` makes the issues from it.
- `/speckit.analyze` runs before each gate as a machine pre-check.
- **Phases 1–3** are the new discovery front end. Today they are implicit inside the BA
  phase; making them explicit gives a clean place to gather input parameters and grill
  before any document is written.
- **INTAKE doc ownership.** The coordinator creates `INTAKE-NNNN.md` (Phase 1); the BA
  appends the grilling Q&A section (Phase 2). The R8 single-writer rule applies to
  **state files** (`state.json`, `br` status) only — SDLC documents have one owning agent
  per section, not one writer per file.
- **Business questions and technical questions are never mixed.** Resolve **business**
  questions and edge cases first, in Phase 2 (`ba-analyst`), before the requirements doc.
  **Technical** questions come later and live in the Phase 6 plan's *Open Technical
  Questions* section (`team-lead` + `devops`). This ordering — requirements first,
  technical second — is a hard rule.
- **Grilling = edge cases + functional options.** Phase 2 assumes *every capability can be
  done in more than one way*, so its job is to make those forks explicit:
  1. **Edge cases** — enumerate every boundary/error/conflict condition.
  2. **Functional options** — for each behavior with a choice, list **all** the ways it
     could work, note the trade-offs, and record the chosen option **and** the rejected
     alternatives (so the decision is traceable).
  - Stay at the **functional / behavioral** level (*what the system does*). Example —
     publishing an already-existing version: options = `reject 409` / `overwrite` /
     `auto-bump`; grilling picks one. The **technical "how"** (which library, data model,
     algorithm) is **not** decided here — that is the Architect (Phase 5) and the Phase 6
     *Open Technical Questions*. Significant technical forks get an ADR.
  - These options + decisions feed the REQ doc's **Edge Cases** section and the
     `edge-case-checklist.md` template (R4).
- **Phase 3 (PO check) is optional**, controlled by the coordinator. When skipped it must
  log the reason so the trail is auditable.
- **Backend + infrastructure.** This is a backend service, so Phase 6 planning must
  explicitly account for infrastructure (Postgres, Azure Blob/Azurite, Docker, Helm,
  Azure Pipelines/Terraform). The `devops` agent contributes the Infrastructure section
  and any infra-related technical questions.
- **Definition of Ready (DoR) gate.** A task may not enter Phase 7 until it satisfies the
  DoR: acceptance criteria present, edge cases listed, file map feasible, no unresolved
  *blocking* technical questions, infra impact known. Underspecified tasks loop back to
  Phase 6.
- **Traceability matrix.** Every acceptance criterion maps to a task and to at least one
  test. The matrix lives in the plan / TEST report and is what the test gate (Phase 8)
  checks against — no orphan criteria, no orphan tests.
- **Planning & issue tracking use beads_rust (`br`) locally — never `bd`.** The Team Lead creates
  and updates tasks with `br` (triage via `bv --robot-*`); `reins` claims the issue of an implement card, closes it
  when it accepts the handoff and renders `tasks.md` (without a card the agent does); closeout closes the epic and
  exports the state to `.beads/issues.jsonl` for git handoff. Phase 6 planning, the per-task loop, and closeout
  all run through `br` — hard lock: `rules/beads.mdc`. This is **separate from**
  the checkpoint memory in `_code_agent/`: `br` tracks *issues/work items*; checkpoints
  track *pipeline step progress* (`agent-checkpoints.mdc`). The two are complementary —
  never duplicate issue state into checkpoints.
- **Visuals are mandatory for BA, Architect, and Team Lead.** Requirements, design, and
  planning artifacts **must** include **mermaid** diagrams / infographics to stay readable:
  - BA (Phase 4): user-flow or context diagram + edge-case state diagram where useful.
  - Architect (Phase 5): component/architecture, sequence, and ER/data diagrams.
  - Team Lead (Phase 6): task-dependency graph and the per-feature workflow.
  Diagrams must render (valid mermaid). The R4 templates ship with placeholder mermaid
  blocks, and the validate-* gates check that the required diagram section is present.
- **Phases 4–8** reuse the existing 5 subagents and 5 gate scripts — no new tooling required.
- **Phases 9–10** split "done" into review vs. closeout, so the human checkpoint and the
  beads/sync bookkeeping are distinct numbered steps.

### Fast path (bugs)

Bugs collapse to: **Intake → Planning → Implementation → Testing → Review → Closeout**
(phases 2, 3, 4, 5 skipped). Absolute phase numbers stay stable (a bug jumps 1 → 6).
Fast path still requires the dev gate, the TL code-review gate, and the test gate.

Since the fast path has no TDD, the Tester (Phase 8) works from the **bug's reproduction
steps + acceptance criteria on the `br` issue**; a **regression test is mandatory** (it
must fail before the fix and pass after).

### Short flow (Team Lead + Developer + unit tests)

A lightweight lane for **small, low-risk changes** (minor features, chores, small
refactors) that do not need full discovery or an independent Tester. **Required roles:
`team-lead` and `developer`; unit tests are mandatory.**

```mermaid
flowchart LR
  TL[6. Planning - TL creates task] --> Dev[7. Implementation - Developer + unit tests]
  Dev --> DG[run-dev-gate]
  DG --> TLG[TL code-review gate]
  TLG -- changes --> Dev
  TLG -- approved --> HR[9. Review - Human]
  HR --> CO[10. Closeout]
```

| Aspect | Short flow |
|--------|------------|
| Phases used | 6 → 7 → (TL code-review) → 9 → 10 |
| Skipped | 1–5 (discovery/design), 8 (Tester), 8.5 (Security) |
| Developer sub-steps | 7.1–7.4 + **7.5 unit tests (required)** + 7.7 polish + 7.8 dev gate + 7.9 handoff. 7.6 integration tests skipped. |
| Gates required | `run-dev-gate.ps1` + **TL code-review gate** + human review |
| Tests | Unit tests only — `run-unit-tests.ps1` must pass |

**Eligibility (all must hold):**

- No API contract or data-model change (no new/changed Pub Spec response, no EF migration).
- No infrastructure change (Dockerfile, Helm, pipelines, Terraform untouched).
- No auth/token/admin-key/storage surface touched (otherwise Security review 8.5 applies).
- Change is unit-testable without integration setup (no Azurite/Postgres needed).

If any condition fails, **escalate to the full pipeline** (or fast path for bugs). The Team
Lead makes the eligibility call when creating the task and records `flow: short` on the
`br` issue.

### Lane selection guidance (five lanes)

The coordinator proposes the **cheapest lane that is still safe** at intake and the human names it; `micro`
it opens by itself. See
[pipeline-flows.md](pipeline-flows.md) for the full operational guide.

**Every lane** begins with coordinator **micro-intake**: lane tag on the tracker issue
(`flow: spike|micro|short|fast|full`), checkpoint session under `_code_agent/`. Only **full**
writes `INTAKE-NNNN.md`.

```mermaid
flowchart TD
  Start([New work item]) --> Q0{Exploration only?}
  Q0 -- yes --> SPIKE[[Spike<br/>1 → 2-lite → 5-lite]]
  Q0 -- no --> Q1{Bug with clear repro?}
  Q1 -- yes --> FAST[[Fast<br/>1 → 6 → 7 → 8 → 9 → 10]]
  Q1 -- no --> Q2{Single file / trivial?}
  Q2 -- yes --> MICRO[[Micro<br/>7 → 9 → 10]]
  Q2 -- no --> Q3{Small, unit-testable only?}
  Q3 -- yes --> SHORT[[Short<br/>6 → 7 → TL → 9 → 10]]
  Q3 -- no --> FULL[[Full<br/>1 → 10]]
```

| Lane | When | Phases | Spec Kit chain |
|------|------|--------|----------------|
| **Spike** | Explore approach; no shipped code | 1 → 2-lite → 5-lite (session artifacts) | `/speckit.specify` only |
| **Micro** | One-file trivial chore | 7 → 9 → 10 | minimal `specify` → `implement` |
| **Short** | Small chore; no API/data/infra/auth; unit-testable | 6 → 7 → TL review → 9 → 10 | `specify` → `plan` → `tasks` → `implement` → `converge` |
| **Fast** | Bug with clear repro; no contract/data change | 1 → 6 → 7 → 8 → 9 → 10 | `specify` → `plan` → `tasks` → `implement` → `converge` |
| **Full** | Feature, contract/data, infra, or auth | 1 → 10 | full SDD chain (constitution → specify → clarify → plan → checklist → tasks → analyze → implement → converge) |

### Token-saving warning (cheapest-safe-lane check)

If the human asks for the **full** pipeline but the change **meets short (or fast)
eligibility**, the coordinator must **warn before proceeding**:

> ⚠️ You requested the **full** pipeline, but this change qualifies for the **short flow**
> (no API/data/infra/auth impact, unit-testable). Short would save tokens/time. Proceed
> **full** anyway, or switch to **short**?

- The coordinator states the detected lane + the reason, then waits for the human's choice.
- The human can always override and keep full; the warning never blocks, it just informs.
- The same check applies when full is requested but **fast path** (bug) would suffice.
- The decision (and any override) is recorded on the `br` issue and in `state.json`.

### Branching & PR granularity

- The coordinator creates the working branch at the **start of Phase 7** (first task
  claimed): `feature/REQ-NNNN-slug` for the full pipeline, `fix/dartrepo-xxx-slug` for the
  fast path, `chore/dartrepo-xxx-slug` for the short flow.
- Default is **one PR per epic/feature** (all tasks on the feature branch). When the human
  prefers smaller review units — e.g. parallel tracks — the coordinator opens **per-task
  PRs** instead; state the choice at the Phase 6 review.

### Pull request creation (Phase 10 — Azure DevOps)

PR creation happens **only after Phase 9 human approval**. The branch is pushed and the PR
opened with the **Azure CLI** (`az repos` — this is an Azure DevOps repo, not GitHub).

Prerequisites (once per machine):

```bash
az extension add --name azure-devops
az devops configure --defaults organization=https://dev.azure.com/{org} project={project}
# auth: az login  (or AZURE_DEVOPS_EXT_PAT for non-interactive)
```

Create the PR:

```bash
git push -u origin feature/REQ-NNNN-slug   # only after human approval

az repos pr create \
  --repository DartPubRepo \
  --source-branch feature/REQ-NNNN-slug \
  --target-branch main \
  --title "feat(REQ-NNNN): {title}" \
  --description "Implements REQ-NNNN. Artifacts: REQ/SDD/TDD/TEST. Closes dartrepo-xxx." \
  --squash true \
  --delete-source-branch true \
  --draft false
```

Rules:

- **Never push or open a PR before Phase 9 approval** (`human-review.mdc`).
- PR description links the SDLC artifacts and the closed `br` issue ids; include the epic
  summary.
- Print the returned PR URL in the closeout summary.
- The fast and short lanes create a PR the same way after their human review.
- Optionally link Azure DevOps work items with `--work-items <id>` when one maps to the task.
- Note: `--squash` only takes effect together with `--auto-complete`; otherwise set the
  merge strategy at completion time.

---

## 2. Coordinator and communication model

All agents communicate **only with the `coordinator`** — never directly with each other
(hub-and-spoke / star topology). The coordinator is the orchestrator realized as an agent:
it owns pipeline state, routes work, runs gates, and enforces the human-review checkpoints.
This keeps every handoff observable and prevents agents from making side agreements the
human can't see.

### Topology (who talks to whom)

```mermaid
flowchart TB
  HUMAN([Human reviewer])
  COORD([Coordinator])

  subgraph specialists [Specialist agents - no peer links]
    BA[ba-analyst]
    ARCH[architect]
    TL[team-lead]
    DEV[developer]
    TEST[tester]
    SEC[security-reviewer]
    OPS[devops]
    DOC[tech-writer]
  end

  HUMAN <--> COORD
  COORD <--> BA
  COORD <--> ARCH
  COORD <--> TL
  COORD <--> DEV
  COORD <--> TEST
  COORD <--> SEC
  COORD <--> OPS
  COORD <--> DOC
```

There are **no edges between specialist agents**. A developer never calls the tester
directly; it returns its result to the coordinator, which decides the next hop.

### Coordinator responsibilities

| Responsibility | Detail |
|----------------|--------|
| Lane selection | Picks the **cheapest safe lane** (full / fast / short) at intake, records it on the `br` issue, and **warns** if the human requests full when a lighter lane would suffice (token saving) |
| Routing | Dispatches each phase to the right agent; collects the artifact back |
| Gate execution | Agents **self-verify** with gate scripts inside their phase (e.g. 7.8); the coordinator **re-runs the gate authoritatively at the phase boundary** — only the coordinator's result advances the pipeline; blocks on non-zero exit |
| Human checkpoints | Pauses for human approval after each gate before advancing (`human-review.mdc`) |
| State & traceability | Maintains the phase checklist, the traceability matrix, and `skipped: {reason}` logs |
| Local memory | Writes step checkpoints to `_code_agent/{session_code}/` so a run can resume in a new chat — see [agent-checkpoints.mdc](agent-checkpoints.mdc) |
| **Context scoping** | Starts each agent with **only the context it needs** — not the whole pipeline history — to keep context small and focused |
| Closeout & PR | `br close` of the epic, `br sync --flush-only`, epic summary, and open the Azure DevOps PR (`az repos pr create`) after human approval |

### Context scoping (start each agent with only what it needs)

To keep context windows small and runs cheap, the coordinator **hands each agent a minimal,
scoped brief** — pointers to the few artifacts that matter (paths from `artifacts.json`),
not the full chat history or every document. Agents read more **on demand** if needed.

| Agent | Receives (minimal) | Does **not** receive |
|-------|--------------------|----------------------|
| `ba-analyst` | Intake block + prior business Q&A | Code, infra, design |
| `architect` | REQ doc + relevant existing design/ADRs | Full chat history, task breakdown |
| `team-lead` | REQ + SDD/TDD (summary) + infra constraints | Implementation internals |
| `developer` | **Exactly one `br` task** + relevant SDD/TDD sections + code-style doc; code plan path after 7.3 | Other tasks, full REQ, unrelated modules |
| `tester` | The task's acceptance criteria + changed files + TDD test plan | Unrelated code, design rationale |
| `security-reviewer` | The diff + auth/token/storage-relevant files | Full design docs, infra |
| `devops` | Infra section of the plan + IaC files | Business requirements |
| `tech-writer` | Change summary + affected docs/OpenAPI | Source internals |

Rules of thumb: pass **paths, not pastes**; summarize upstream phases in 1–3 lines; let the
agent pull detail it needs. The `state.json` + `artifacts.json` pair (see
[agent-checkpoints.mdc](agent-checkpoints.mdc)) is the hand-off envelope.

### Message flow (full pipeline, abridged)

Every transition passes through the coordinator and a human gate.

```mermaid
sequenceDiagram
  participant H as Human
  participant C as Coordinator
  participant BA as ba-analyst
  participant AR as architect
  participant TL as team-lead
  participant DV as developer
  participant TS as tester
  participant SE as security-reviewer
  participant OPS as devops
  participant DOC as tech-writer

  H->>C: Run SDLC for {feature}
  C->>C: Phase 1 (intake: INTAKE-NNNN.md, lane pick)
  C->>BA: Phase 2 (business grilling)
  BA-->>C: edge cases + functional options Q&A
  opt PO / value check needed
    C->>H: Phase 3 (go / no-go)
    H-->>C: proceed
  end
  C->>BA: Phase 4 (requirements)
  BA-->>C: REQ-NNNN.md
  C->>H: gate 1 (validate-requirements) + review
  H-->>C: approve
  C->>AR: Phase 5 (design)
  AR-->>C: SDD / TDD (+ ADR)
  C->>H: gate 2 (validate-design) + review
  H-->>C: approve
  C->>TL: Phase 6 (plan + tasks + open tech Qs)
  C->>OPS: Phase 6 (infrastructure section)
  TL-->>C: br issues + plan
  OPS-->>C: infra plan + infra questions
  C->>H: gate 3 (validate-tasks) + review (DoR)
  H-->>C: approve
  loop per task one dev per task
    C->>DV: Phase 7 scoped brief one task
    DV-->>C: code-plan artifact then code plus dev-gate
    C->>C: re-run dev gate (authoritative)
    C->>TL: TL code-review gate
    TL-->>C: approved / changes
    C->>TS: Phase 8 (adversarial tests + report)
    TS-->>C: test-gate pass
    opt auth/token/storage touched
      C->>SE: Phase 8.5 (security review)
      SE-->>C: sign-off / findings
    end
  end
  C->>DOC: Phase 9 (docs/OpenAPI sync)
  DOC-->>C: docs updated
  C->>H: Phase 9 (final review)
  H-->>C: approve
  C->>C: Phase 10 (br close of the epic + sync, az repos pr create)
  C-->>H: PR URL + epic summary
```

### Implications for handoffs

- "Handoff to Team Lead" (step 7.9) means **handoff to the coordinator**, which then opens
  the TL code-review gate. Same for every other inter-phase handoff.
- The coordinator is the only component that writes pipeline state (`flow`, phase status,
  skip reasons) onto the `br` issue.

---

## 3. Phase 7 — Developer sub-phases

The Developer phase is broken into small, single-purpose steps. **Decision: these are
structured steps documented in the `implement-*` instruction modules (`core/skills/implement-steps`), loaded by the developer card, not in `developer.md` and not separate user skill
files.** Deterministic gates (`run-dev-gate.ps1`, test script) remain as scripts.

All code written in steps 7.4–7.7 must follow the
[.NET / ASP.NET Core Code Style & Best Practices](dotnet-code-style.mdc) (Microsoft
formatting, minimal APIs, modular feature slices, records + file-scoped namespaces,
AOT-safe CQRS, `Span`/memory optimizations). The Team Lead code-review gate checks against
that standard.

```mermaid
flowchart TB
  S1[7.1 Comprehend and Plan] --> S2[7.2 Impact analysis - file map]
  S2 --> S3[7.3 Solution check - does plan solve it?]
  S3 --> S4[7.4 Write code]
  S4 --> S5[7.5 Write unit tests]
  S5 --> S6{Integration needed?}
  S6 -- yes --> S7[7.6 Write integration tests]
  S6 -- no --> S8
  S7 --> S8[7.7 Polish - warnings + analyzer]
  S8 --> S9[7.8 Dev gate + self-verify]
  S9 -- fail --> S4
  S9 -- pass --> S10[7.9 Handoff to Team Lead]
  S10 --> TLG[TL code-review gate]
  TLG -- changes requested --> S4
  TLG -- approved --> P8[Phase 8 - Tester]
```

| #   | Step | Action | Output | Exit condition |
|-----|------|--------|--------|----------------|
| 7.1 | **Comprehend & Plan** | Read task + SDD/TDD/AC; draft **code plan** (`templates/code-plan.md`) | `_code_agent/{session}/artifacts/tasks/{task-id}/code-plan.md` | Plan covers every AC |
| 7.2 | **Impact analysis** | File map in code plan: add/modify/delete + why | File map table in code plan | No "TBD" files |
| 7.3 | **Solution check** | Self-critique + **mermaid** change flow; optional TL critic on complex tasks | **Go** / revise | Go before 7.4 |
| 7.4 | **Write code** | Implement minimum diff per the file map; logic in `Infrastructure/Services/`, endpoints thin | Code changes | Compiles (`dotnet build DartPubRepo.slnx`) |
| 7.5 | **Write unit tests** | xUnit unit tests for new logic (happy path + obvious edges) | Tests in `tests/DartPubRepo.Tests/` | New tests cover the change |
| 7.6 | **Write integration tests** *(conditional)* | Only if API contract / data / blob / DB touched (`WebApplicationFactory`, `Integration/` namespace) | Integration tests | Triggered by 7.2 file map; else log `not required: {reason}` |
| 7.7 | **Polish** | Resolve compiler warnings + analyzer findings; formatting; remove dead code | Clean build | Zero new warnings/analyzer issues |
| 7.8 | **Dev gate & self-verify** | `run-dev-gate.ps1` + run the test script | Gate result | All green, else loop to 7.4 |
| 7.9 | **Handoff to Team Lead** | Update `br` issue (files changed, how to verify, limitations); hand to TL code-review gate | Handoff note | Issue updated; **not** closed |

### Decisions captured

- **Tester is kept (option A).** The Developer writes *developer-level* tests at 7.5/7.6
  (happy path + obvious edges). The Tester (Phase 8) adds adversarial/coverage tests and
  produces the `TEST-NNNN` report. This keeps an independent test reviewer.
- **Team Lead code-review gate (new).** After Developer handoff (7.9), the Team Lead
  performs a code review before the work proceeds to the Tester. On "changes requested"
  the flow loops back to 7.4; on approval it advances to Phase 8. This is a new Team Lead
  responsibility added on top of planning (Phase 6) and closeout (Phase 10).
- **Steps, not skills.** Sub-phases 7.1–7.9 live as a structured checklist in
  the `implement-steps` module. Only the deterministic actions keep scripts (`run-dev-gate.ps1`, the
  test runner).

---

## 4. Supporting agents and skills

These agents are **participants**, not standalone phases — they engage where their concern
applies. All of them communicate through the **coordinator** (Section 2), never directly
with other agents.

### Agents

| Agent | Role | Engages in |
|-------|------|------------|
| `coordinator` | Hub: routes work, runs gates, enforces human checkpoints, owns pipeline state | All phases (every agent talks only to it) |
| `devops` | Infra-aware planning + infra-as-code execution | Phases 6, 7, and 9–10 |
| `security-reviewer` | Audits auth filters (`RequireWriteToken`/`RequireAdminKey`), token handling, SAS expiry, secret leakage | Phase 8.5 (conditional) |
| `tech-writer` | Keeps `docs/api/http-api.md`, README, and OpenAPI in sync with the change | Phase 9 (fold-in) |

#### DevOps contribution detail

| Phase | DevOps contribution |
|-------|---------------------|
| 6 — Planning | Authors the **Infrastructure** section of the plan; raises infra **Open Technical Questions** (capacity, secrets, migrations, networking, rollout) |
| 7 — Implementation | Owns infra-as-code tasks (Dockerfile, Helm chart, `azure-pipelines/`, Terraform, EF migrations rollout) when the file map touches them. **DevOps uses its own lighter step list — plan-diff → apply-with-approval → verify — not the 7.1–7.9 dev sub-phases.** |
| 9/10 — Review/Closeout | Verifies deploy/rollback story before closeout when infra changed |

### Skills

Created only **if required**; deterministic actions become small scripts.

| Skill | Purpose | Typical commands |
|-------|---------|------------------|
| `run-integration-tests` | Spin Azurite + Postgres and run the integration suite | `docker compose up -d`, `dotnet test --filter Integration` / `run-unit-tests.ps1 --all` |
| `ef-migration` | Add / script / apply EF migrations, safe-by-default | `dotnet ef migrations add`, `dotnet ef migrations script` |
| `aot-compat-check` | Publish Native AOT and scan for trim/reflection warnings | `scripts/publish-aot.sh`, parse `IL2xxx`/`IL3xxx` warnings |
| `kubectl-ops` | Inspect/operate the target cluster | `kubectl get/describe/logs/rollout status` |
| `helmfile-ops` | Render and diff release state | `helmfile diff`, `helmfile template`, `helmfile apply` |
| `helm-expert` | Author/lint/upgrade the `external/helm/charts/dotnet-app` chart | `helm lint`, `helm template`, `helm upgrade --install` |

Guardrails: infra and migration skills are **read/diff-first**. Any mutating action
(`apply`, `upgrade`, applying a migration, dropping a column) requires explicit human
approval per `human-review.mdc` and never runs automatically in the pipeline.

---

## 5. Files to update (when approved)

- `.cursor/skills/sdlc-orchestrator/SKILL.md`
  - Replace the 5-row Agents table + Phase Checklist with the 10-phase table and a matching
    10-item checklist.
  - Update both mermaid diagrams.
  - Add the Team Lead code-review gate between Phase 7 and Phase 8.
  - Update the fast-path section to the new numbering.
- `implement-*` modules (`core/skills/implement-*`; `developer.md` is a thin agent)
  - Add the 7.1–7.9 structured steps and the loopback behavior.
  - Change handoff target from Tester to the Team Lead code-review gate.
- `planning-*` and `review-*` modules (`team-lead.md` is a thin agent)
  - Add the code-review gate responsibility (Phase 7 → 8 transition).
- `test-*` modules (`tester.md` is a thin agent)
  - Remove issue-closing (coordinator closes at Phase 10); results go to the coordinator.
  - Fast-path basis: repro steps + acceptance criteria from the `br` issue; regression test mandatory.
- `.cursor/skills/sdlc-orchestrator/scripts/`
  - `validate-requirements.ps1`: also check **Edge Cases** section + a mermaid block.
  - `validate-design.ps1`: also check mermaid architecture/sequence/ER blocks.
  - `validate-tasks.ps1`: also check **Open Technical Questions**, **Infrastructure**,
    traceability matrix, and a mermaid task-dependency block.
  - `run-dev-gate.ps1`: add the `secret-scan` step (R9).
- `.cursor/agents/coordinator.md` *(new)*
  - Hub persona: lane selection, routing, gate execution, human checkpoints, state on `br`.
  - The `sdlc-orchestrator` skill becomes the coordinator's playbook.
- `.cursor/agents/devops.md` *(new)*
  - DevOps persona: infra planning input, infra-as-code implementation, read/diff-first guardrails.
- `.cursor/agents/security-reviewer.md` *(new)*
  - Security persona for Phase 8.5: auth filters, token/SAS handling, secret leakage.
- `.cursor/agents/tech-writer.md` *(new)*
  - Docs persona for Phase 9: `docs/api/http-api.md`, README, OpenAPI sync.
- `.cursor/skills/` *(new, if required)*
  - `run-integration-tests`, `ef-migration`, `aot-compat-check` skills.
  - `kubectl-ops`, `helmfile-ops`, `helm-expert` skills.
- `.cursor/rules/` *(new)*
  - Definition of Ready (gates Phase 7) + traceability-matrix expectation.
  - Promote [`docs/dotnet-code-style.mdc`](dotnet-code-style.mdc) into a globbed rule
    (`src/**/*.cs`) so the style guide is always-on for the Developer.
  - **AOT-safety** rule (`src/**/*.cs`) and **migration-safety** rule (EF migration paths).
- **Code-style enablement** (part of the plan, per `docs/dotnet-code-style.mdc`)
  - `.editorconfig` + `dotnet format --verify-no-changes` in CI.
  - `TreatWarningsAsErrors`, `EnforceCodeStyleInBuild`, `AnalysisLevel=latest-recommended`.
  - Source-generated `System.Text.Json` context; AOT-safe CQRS dispatcher interfaces.
- **Local memory / checkpoints** (per [`docs/agent-checkpoints.mdc`](agent-checkpoints.mdc))
  - Add `_code_agent/` to `.gitignore`.
  - Optional `.cursor/skills/checkpoint/` helper skill (start/done/gate/resume/metrics).
- **Hardening (Section 6)**
  - Templates (R4): `intake.md`, `edge-case-checklist.md`, `open-technical-questions.md`,
    `traceability-matrix.md`, `definition-of-done.md` under the orchestrator templates dir.
  - `secret-scan` (R9) wired into `run-dev-gate.ps1`.
  - DoD rule (R2); loopback caps (R1) and single-writer rule (R8) documented in `SKILL.md`.
  - Source-of-truth banner (R6) added to `SKILL.md`.
- (Optional) `docs/sdlc/README.md`
  - Note the new fixed-phase numbering.

---

## 6. Hardening recommendations (adopted)

Control-flow and quality safeguards layered on top of the pipeline.

### R1 — Loopback limits & escalation

Every loop has a cap; on exceeding it the coordinator **stops and escalates to the human**
instead of retrying forever.

| Loop | Cap | On exceed |
|------|-----|-----------|
| Dev gate fail → 7.4 | 3 attempts | Escalate: surface failing output + ask human |
| TL code-review "changes requested" | 3 rounds | Escalate: human arbitrates |
| Security findings unresolved (8.5) | 2 rounds | Escalate; never auto-waive |
| Test gate fail | 3 attempts | Escalate |

Counts are tracked in `checkpoints.jsonl` (`event: gate_fail`).

### R2 — Definition of Done (DoD)

Mirror of the DoR, checked before Phase 9/10 closes a task:

- All acceptance criteria met and mapped in the traceability matrix.
- Unit tests (and integration tests if required) green; `run-test-gate.ps1` PASS.
- No new compiler warnings / analyzer findings; `dotnet format` clean.
- Docs/OpenAPI updated when the contract changed (tech-writer).
- AOT compat verified when applicable (`aot-compat-check`).
- `br` issue updated; no secrets in diff.

### R3 — Per-agent model assignment

The coordinator picks a model per hop to balance cost/quality:

| Tier | Agents | Rationale |
|------|--------|-----------|
| Strong | `architect`, `security-reviewer` | High-stakes reasoning |
| Standard | `coordinator`, `ba-analyst`, `team-lead`, `developer`, `tester` | Core work / routing + summarizing |
| Light | `tech-writer`, `checkpoint`, lane triage | Cheap, mechanical |

Model choice is recorded on the checkpoint so cost is auditable.

### R4 — Artifact templates

Add templates so phases are repeatable and gates can grep required sections
(`.cursor/skills/sdlc-orchestrator/templates/`):

- `intake.md` (Phase 1), `edge-case-checklist.md` (Phase 2), `open-technical-questions.md`
  (Phase 6), `traceability-matrix.md` (Phases 6/8), `definition-of-done.md` (R2).

### R5 — Abort / rollback path

A run can be abandoned cleanly: set `status: abandoned` + reason in `state.json`, leave the
`br` issue open with a note, append an `abandoned` checkpoint. No silent dead sessions.

### R6 — Single source of truth (anti-drift)

These three docs are canonical:
[pipeline-refactor](pipeline-refactor.mdc), [dotnet-code-style](dotnet-code-style.mdc),
[agent-checkpoints](agent-checkpoints.mdc). `sdlc-orchestrator/SKILL.md` and the agent
personas **derive** from them and link back — they must not restate details. Add a short
"source of truth: docs/*.mdc" banner to `SKILL.md` so future edits go to the docs first.

### R7 — Lightweight metrics

Derive (no new infra) from `checkpoints.jsonl`: cycle time per phase, gate pass-rate,
retry counts, % runs per lane (full/fast/short). Optional `checkpoint metrics <session>`
command prints a summary at closeout.

### R8 — Concurrency / single-writer

The **coordinator is the only writer** of `state.json` and the `br` status for a session.
Parallel Dev tasks may edit disjoint source files, but their checkpoint/state updates are
**serialized through the coordinator** to avoid races. One session = one `state.json` writer.

### R9 — Secret scan in the dev gate

Wire a `secret-scan` (gitleaks or regex) into step 7.8 / `run-dev-gate.ps1`: block handoff if
anything resembling `AdminApiKey`, tokens, or connection strings with credentials appears in
the diff. Mechanical enforcement of the "never commit secrets" rule.

---

## 7. Open points (decided)

| Question | Decision |
|----------|----------|
| Number of fixed phases | **10** |
| PO / value-verification step | **Optional / skippable** (log reason when skipped) |
| Developer tests vs Tester phase | **Keep Tester** — Dev writes basic tests, Tester adds adversarial + report |
| Team Lead code-review gate after 7.9 | **Yes** — TL reviews before human review |
| Sub-phases as skills or steps | **Steps in the `implement-steps` module** (scripts only for gates) |
| Business edge-case clarification | **Yes** — Phase 2 covers business edge cases; REQ doc gets an Edge Cases section |
| Grilling aim | **Detect edge cases + enumerate functional options** per behavior (each capability can be done multiple ways); record chosen + rejected; technical "how" deferred to Phase 5/6 |
| Business vs technical questions | **Never mixed** — business in Phase 2, technical in Phase 6 plan (*Open Technical Questions*) |
| Infrastructure in planning | **Yes** — Phase 6 plan has a dedicated Infrastructure section (backend service) |
| DevOps agent | **Yes** — participating agent (not a phase); contributes to Phases 6/7/9–10 |
| DevOps skills | **As needed** — `kubectl-ops`, `helmfile-ops`, `helm-expert`; read/diff-first |
| Security-reviewer agent | **Yes** — Phase 8.5, conditional on auth/token/storage changes |
| Tech-writer agent | **Yes** — folds into Phase 9 to keep docs/OpenAPI in sync |
| Definition of Ready gate | **Yes** — task must pass DoR before entering Phase 7 |
| Traceability matrix | **Yes** — every acceptance criterion → task → test; checked at Phase 8 |
| Skills: integration tests / EF migrations / AOT compat | **Yes** — `run-integration-tests`, `ef-migration`, `aot-compat-check` |
| Deployment / Retro phases | **Not adopted** — out of scope for now |
| Short flow | **Yes** — TL + Developer + unit tests only (6 → 7 → TL review → 9 → 10); eligibility-gated by Team Lead |
| Coordinator agent | **Yes** — hub-and-spoke; all agents communicate only with the coordinator, never peer-to-peer |
| .NET code style | **Yes** — [`docs/dotnet-code-style.mdc`](dotnet-code-style.mdc): MS formatting, minimal APIs, modular slices, records + file-scoped namespaces, AOT-safe CQRS, `Span`/memory opts; enforced at Phase 7 + TL gate |
| Local memory / checkpoints | **Yes** — [`docs/agent-checkpoints.mdc`](agent-checkpoints.mdc); JSON/JSONL in `_code_agent/{session_code}/` (SQLite optional), git-ignored, coordinator-owned, resumable across chats |
| Context scoping | **Yes** — coordinator starts each agent with a minimal scoped brief (paths, not pastes); see per-agent table in Section 2 |
| Hardening R1–R9 | **Yes** — loopback limits, DoD, per-agent models, templates, abort path, single-source-of-truth, metrics, single-writer concurrency, secret-scan in dev gate (Section 6) |
| Mandatory mermaid visuals | **Yes** — BA (Phase 4), Architect (Phase 5), Team Lead (Phase 6) artifacts must include mermaid diagrams; gates check the diagram section is present |
| PR creation step | **Yes** — Phase 10 opens an Azure DevOps PR via `az repos pr create`, only after Phase 9 approval; PR URL in the closeout summary |
| Planning via beads_rust | **Yes** — local planning/issue tracking uses `br` (+ `bv` triage), exported to `.beads/issues.jsonl`; distinct from `_code_agent/` checkpoints |
| Lane selection guidance | **Yes** — five lanes (spike/micro/short/fast/full) + [pipeline-flows.md](pipeline-flows.md) |
| Token-saving warning | **Yes** — coordinator warns when full is requested but lighter lane suffices |
| Code plan session artifact | **Yes** — developer 7.1–7.3 writes mermaid code plan to `_code_agent/{session}/artifacts/tasks/{id}/` |
| One dev per task + parallel tracks | **Yes** — Phase 6 parallel tracks with disjoint file ownership; coordinator dispatches separately |
| Grilling vs critique map | **Yes** — documented in pipeline-flows.md |
| Spec Kit SDD backbone | **Yes** — `/speckit.*` per phase; `spec.md`/`plan.md` canonical, task list in `br` or `tasks.md` by tracker; `skills/spec-kit/SKILL.md` |

### Resolved before implementation

| Question | Decision |
|----------|----------|
| Intake / Phase 1–2 Q&A persistence | **File** — `docs/sdlc/requirements/INTAKE-NNNN.md` (auditable) |
| Coordinator structure | **`SKILL.md` = coordinator playbook + thin `coordinator.md` persona** |
| `helm-expert` scope | **Scoped to `external/helm/charts/dotnet-app`** |
| DevOps implementation steps | **Own lighter steps** — plan-diff → apply-with-approval → verify (not 7.1–7.9) |
| `session_code` format | **Always `YYYYMMDD-slug`**; link SDLC `NNNN` inside `state.json` |
| AOT-safety + migration-safety rules | **Yes** — add both as globbed `.cursor/rules/` (`src/**/*.cs`, EF migration paths) |
| Short flow borderline cases | **Auto-escalate** to full pipeline (no TL override) |
| Implementation sequencing | **One `br` task per rollout step (2–9)**, each a reviewable unit |
