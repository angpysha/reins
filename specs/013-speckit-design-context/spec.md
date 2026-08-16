# Feature Specification: Spec Kit Design-Context Extension

**Feature Branch**: `feature/33-speckit-design-context` (Spec Kit dir: `013-speckit-design-context`)

**Created**: 2026-08-16

**Status**: Draft

**Input**: User description: "Lets make one more in this case extension which will be hook and create some detailed development information, including adrs, etc. it can use subagents defined here. Main idea make clear for developer and ensure that all architecture, etc used correctly. This command can be called manually or by recommendation by agent after plan if not enough info (check it before using some another agent - in this case you can use some another extension by hook critic or etc - this agent should be readonly only propose). Grill if required. So the main idea is here to provide as maximum a scan for the next agent plan information to the next tasks flow command can be split. All question should be also decided here by using some ADR, RFC or other documents."

## Git branch (branch-format preset)

When this project has the **branch-format** preset installed, the feature **git branch**
MUST be created via the always-on **branch-format** skill as `{type}/{ISO-week}-{slug}`
(e.g. `feature/33-speckit-design-context`). Parameters come from context or the user.

This Spec Kit **feature directory** (`specs/NNN-slug`) remains independent of the git
branch name. Record the git branch in the Feature Branch field if useful; do not rename
the feature directory to match.

## Clarifications

### Session 2026-08-16

- Q: Preset (append to core commands) vs Spec Kit **extension** (own commands + lifecycle hooks)? → A: **One extension** (`design-context`) with its own commands and optional hooks. Presets cannot own a new slash command or `after_plan` / `before_tasks` hooks.
- Q: When does it run? → A: **Manually** any time after a plan exists, **and** as an **optional recommended hook** after plan and before tasks when architecture/decision coverage is insufficient. Never a mandatory auto-run that blocks the phase if declined.
- Q: What may it change? → A: **Scan** may write design documents only (design-context pack, ADRs, RFCs, links from `plan.md`). It MUST NOT change application/source code, tracker graphs, or `tasks.md`. **Critique** is **readonly**: propose gaps only; no repo writes.
- Q: How are open questions closed? → A: Before scan is considered complete, every open technical/architecture question MUST be decided and recorded in an ADR, RFC, or other named design document. Unanswered questions stay listed as blockers; they MUST NOT be silently deferred into `/speckit.tasks`.
- Q: Subagents? → A: The command is the hub. It MAY spawn existing pipeline specialists (**architect**, **team-lead**) as **readonly reviewers**. Hub-and-spoke: specialists return findings to this command; no specialist-to-specialist fan-out. Optional third-party critic extensions may be recommended if installed; they MUST stay readonly/propose-only.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Manual Architecture Scan After Plan (Priority: P1)

An operator or agent has a feature `plan.md` and wants a **maximum scan** of the plan against the existing codebase and pipeline architecture. They run the design-context **scan** command. The scan produces a developer-facing pack: how the plan maps onto current architecture, which seams are safe to split for tasks, and recorded decisions (ADRs/RFCs) so the next `/speckit.tasks` run can split work correctly.

**Why this priority**: This is the product. Tasks and implement agents cannot split or follow architecture if decisions stay only in chat.

**Independent Test**: On a feature with `plan.md` plus at least one irreversible design fork and one parallel-safe seam, run scan. Confirm a design-context pack exists, at least one ADR or RFC records the fork, task-split hints name disjoint file ownership, and no application source files changed.

**Acceptance Scenarios**:

1. **Given** a feature with `spec.md` and `plan.md`, **When** the operator runs the scan command, **Then** a design-context pack is written under the feature directory and `plan.md` links to it without contradicting Spec Kit artifacts.
2. **Given** the plan contains an irreversible architecture trade-off, **When** scan completes, **Then** that trade-off is recorded as an ADR (when the three ADR criteria apply) or an RFC/other named doc otherwise, and the pack links to it.
3. **Given** two areas of the plan touch disjoint files, **When** scan completes, **Then** the pack includes task-split hints that name those seams so `/speckit.tasks` can mark parallel-safe work.
4. **Given** scan runs, **When** the operator inspects application source, **Then** no application/source files were modified.

---

### User Story 2 - Readonly Critique Recommends Scan Before Other Agents (Priority: P1)

After `/speckit.plan` (and again before `/speckit.tasks` or any other mutating specialist), the agent **checks** whether architecture and decisions are sufficient. The check is a **readonly critic**: it only proposes. If coverage is thin, it **recommends** the scan command and MUST NOT proceed to another agent as if the gap were closed. The operator may still decline; declining is noted, not a phase failure.

**Why this priority**: The user asked to check before using another agent, and that the critic stay readonly/propose-only.

**Independent Test**: (1) Plan with `NEEDS CLARIFICATION` or missing design-context pack → critique reports insufficient and recommends scan; no files written. (2) Plan with complete pack and no open questions → critique reports sufficient. (3) Operator declines the optional hook → plan/tasks may continue; recommendation is recorded in the critique output (chat), not treated as failure.

**Acceptance Scenarios**:

1. **Given** the extension is installed, **When** `/speckit.plan` finishes, **Then** an **optional** after-plan hook offers the readonly critique (not auto-mandatory).
2. **Given** `/speckit.tasks` (or another mutating agent) is about to start and the design-context pack is missing or lists open questions, **When** the before-tasks check runs, **Then** the critic recommends scan first and does not write files.
3. **Given** critique runs, **When** the workspace is diffed, **Then** no files changed.
4. **Given** the operator declines the optional hook, **When** the workflow continues, **Then** the phase does not fail.
5. **Given** a third-party critic extension is installed, **When** guidance mentions extra critics, **Then** they are described as optional, readonly, and propose-only — this extension's critique remains the pipeline default.

---

### User Story 3 - All Open Questions Closed in Documents; Grill If Required (Priority: P1)

During scan, remaining architecture/design questions are **decided** and written into ADRs, RFCs, or other named docs — not left for the tasks agent to rediscover. If a question cannot be answered from the codebase or existing docs, the scan **grills** (one question at a time, with a recommended answer) until the human decides. Grilling is **recommended** when irreversible forks lack ADRs or when parallel-split seams are ambiguous; it is skippable only if the operator explicitly defers, in which case deferred items stay listed as open blockers in the pack.

**Why this priority**: User required questions to be decided here via ADR/RFC/docs, and grill if required, so tasks can split.

**Independent Test**: Seed a plan with one unanswerable-from-code fork. Scan without grilling → pack lists the fork as an open blocker and does not claim complete. After grilling and recording an ADR/RFC → open-question list is empty and tasks guidance may proceed.

**Acceptance Scenarios**:

1. **Given** an open architecture question that code-search can answer, **When** scan runs, **Then** it records the answer in the pack (and ADR/RFC if criteria apply) without asking the human.
2. **Given** an open question that code/docs cannot answer, **When** scan runs, **Then** it grills one question at a time with a recommended answer and writes the decision to an ADR, RFC, or named doc before treating scan as complete.
3. **Given** irreversible forks exist without ADRs, **When** scan evaluates grilling, **Then** it **recommends** grilling.
4. **Given** the operator defers a question, **When** scan finishes, **Then** the pack still lists that item as an open blocker and MUST NOT claim the tasks agent has enough information for that topic.

---

### User Story 4 - Use Pipeline Subagents as Readonly Reviewers (Priority: P2)

The scan command may use specialists already defined in this pipeline — especially **architect** (architecture correctness, alternatives) and **team-lead** (task-split / parallel seams) — as **readonly** reviewers. Findings return to the scan command (hub). Specialists MUST NOT call each other or start implement/tasks. The scan command remains responsible for writing the pack and proposing ADRs/RFCs.

**Why this priority**: User asked to use subagents defined here, while constitution requires hub-and-spoke and human review.

**Independent Test**: Run scan with subagents available; confirm architect and team-lead findings appear in the pack as cited reviews; confirm those specialists were instructed readonly (no source edits); confirm no specialist invoked another specialist.

**Acceptance Scenarios**:

1. **Given** the host can spawn subagents, **When** scan runs, **Then** it MAY spawn architect and/or team-lead as readonly reviewers and summarize their findings in the pack.
2. **Given** subagents are unavailable, **When** scan runs, **Then** it continues solo (degraded note) and still produces the pack.
3. **Given** a specialist is spawned, **When** it returns, **Then** it has not modified application source and has not invoked tasks/implement.

---

### User Story 5 - Extension Is Installable Like Other Spec Kit Packages (Priority: P2)

A maintainer finds the extension under `speckit-tools/extensions/design-context`, lists it in `packages.yml`, and installs it with the existing Spec Kit package installer (`--dev` for local). After install, `/speckit.design-context.scan` and `/speckit.design-context.critique` are available, and the optional hooks are registered. The matching pipeline skill is always-on after apply so agents can follow the protocol even if the operator invokes the skill directly.

**Why this priority**: Same packaging path as branch-format and tasks presets; without install, hooks never fire.

**Independent Test**: `agentic-tool speckit-packages install --id design-context` (or `specify extension add --dev …`) lists the extension; composed hooks include optional after-plan and before-tasks critique; apply copies the `design-context` skill.

**Acceptance Scenarios**:

1. **Given** `packages.yml` lists `design-context` as a local extension, **When** install runs, **Then** Spec Kit reports the extension installed and does not remove other unlisted packages.
2. **Given** the extension is installed, **When** an operator inspects hooks, **Then** after-plan and before-tasks critique hooks are present and **optional**.
3. **Given** catalog apply, **When** always-on skills are listed, **Then** `design-context` is present on every lane.

---

### Edge Cases

- Plan missing (`plan.md` absent): scan and critique fail closed with a clear message to run `/speckit.plan` first; they do not invent a plan.
- Spec Kit degraded: write the equivalent pack under the session SDLC folder; state **SPEC-KIT DEGRADED**; still no application source edits.
- Feature directory vs git branch mismatch: use `.specify/feature.json` / `FEATURE_DIR`, never assume they are equal.
- Existing ADRs already cover a fork: do not duplicate; link the existing ADR.
- Operator runs scan twice: idempotent — update the pack in place; do not create duplicate ADR numbers for the same decision.
- Beads/`br` graph missing: out of scope (tasks-beads gate). This extension MUST NOT initialize beads or write `tasks.md`.
- Third-party critic extension conflicts: pipeline critique remains the default hook; do not silently replace it.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The catalog MUST ship one Spec Kit **extension** (`design-context`) that provides a **scan** command and a **critique** command (names `speckit.design-context.scan` and `speckit.design-context.critique`).
- **FR-002**: Operators MUST be able to invoke scan **manually** after a plan exists.
- **FR-003**: The extension MUST register **optional** hooks: after plan → critique; before tasks → critique. Hooks recommend; they MUST NOT be mandatory auto-run.
- **FR-004**: Critique MUST be **readonly** (no repo writes) and MUST only **propose**: sufficient vs insufficient, gaps, and whether to run scan (and optionally grill). It MUST NOT start tasks, implement, or other mutating agents.
- **FR-005**: When critique finds insufficient architecture/decision coverage (missing pack, open questions, `NEEDS CLARIFICATION` in plan, irreversible forks without ADR/RFC), it MUST **recommend** scan before another agent proceeds.
- **FR-006**: Scan MUST produce a **design-context pack** in the active feature directory that a developer and the tasks agent can read without re-deriving architecture from chat.
- **FR-007**: Scan MUST record qualifying decisions as **ADRs** (three-criteria rule from domain-modeling) and other design forks as **RFCs** or named docs; `plan.md` MUST link to them and MUST remain canonical (supplements never contradict it).
- **FR-008**: Scan MUST include **task-split hints**: bounded areas, contended files, and parallel-safe seams with disjoint file ownership so `/speckit.tasks` can split work.
- **FR-009**: Scan MUST NOT modify application/source code, `tasks.md`, or the beads graph.
- **FR-010**: Scan MUST close open questions in documents. Questions answerable from the codebase MUST be resolved via code-search without grilling. Questions not answerable from code/docs MUST trigger grilling (one at a time, recommended answer). Deferred items remain open blockers in the pack.
- **FR-011**: Scan MAY spawn pipeline **architect** and **team-lead** subagents as readonly reviewers; the scan command is the hub; specialists MUST NOT call each other or mutate source.
- **FR-012**: Guidance MAY mention optional third-party critic extensions if installed; they MUST be treated as readonly/propose-only and MUST NOT replace this extension's critique as the default hook.
- **FR-013**: The extension MUST be listed in `speckit-tools/packages.yml` as a local extension and installable via the existing package installer. The matching skill MUST be always-on after apply.
- **FR-014**: Critique and scan MUST use the active Spec Kit feature directory (not the git branch name) to locate artifacts.

### Key Entities

- **Design-context pack**: Feature-scoped developer brief (architecture map, decision index, task-split hints, subagent findings, open blockers).
- **ADR**: Hard-to-reverse, surprising, trade-off decision recorded in the project's ADR location; linked from the pack and `plan.md`.
- **RFC**: Named design proposal/decision used when the three ADR criteria are not all true, or when the change needs review before acceptance; linked from the pack.
- **Critique report**: Ephemeral, readonly sufficiency assessment (chat/stdout); not a second source of truth.
- **Hook recommendation**: Optional after-plan / before-tasks prompt to run critique (then scan if needed).

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: After a successful scan on a sample feature that has at least one architecture fork, a developer can identify the chosen architecture, rejected alternatives, and task-split seams from the pack **without reading the chat transcript**.
- **SC-002**: Critique on a feature with no pack and at least one `NEEDS CLARIFICATION` in the plan reports **insufficient** and recommends scan, and a workspace diff shows **zero** file changes.
- **SC-003**: A declined optional after-plan/before-tasks hook does **not** fail the Spec Kit phase.
- **SC-004**: Scan of a typical feature (plan + research + existing codebase) completes in one agent session without editing application source; install of the local extension via the package list succeeds on a Spec Kit–initialized repo.
- **SC-005**: After scan claims complete, the pack's open-question list is empty **or** every remaining item is explicitly marked deferred-by-operator; `/speckit.tasks` is not expected to invent missing architecture decisions.

## Assumptions

- Spec Kit in the target repo supports extensions with `after_plan` and `before_tasks` hooks (same lifecycle already used by `/speckit.plan` and `/speckit.tasks` skills).
- Domain-modeling ADR rules and grill-with-docs remain the writing path for glossary vs ADR vs Spec Kit artifacts.
- Tasks-beads presets remain responsible for `br` graphs; this extension does not replace them.
- Hub-and-spoke constitution still applies: this command coordinates reviewers; it is not a new specialist that other specialists call directly except via the documented hooks/commands.
- v1 does not ship a separate community "critic" extension; the built-in critique command is that critic.
