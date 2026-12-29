# Feature Specification: Dynamic Agent Dispatch and On-Demand Workflow Loading

**Feature Branch**: `feature/46-dynamic-agent-dispatch` (Spec Kit dir: `014-dynamic-agent-dispatch`)

**Created**: 2026-11-13

**Status**: Draft

**Input**: User description: "Analyze the current workflow and improve it. I want dynamic agent invocation and dynamic workflow loading instead of the static setup we have now — so the agent does not get confused and context does not mix."

**Decision record**: [ADR 0006](../../docs/adr/0006-engine-driven-step-cards-role-registry.md)

**One-page summary**: [overview.md](./overview.md)

## Git branch (branch-format preset)

Git branch follows the **branch-format** skill: `{type}/{ISO-week}-{slug}`. The Spec Kit
feature directory (`specs/014-dynamic-agent-dispatch`) is independent of the branch name.

## Problem (as analyzed 2026-11-13, catalog 0.10.0)

Everything about lanes and agents is static, and the coordinator carries all of it at once.

| # | Finding | Evidence |
|---|---------|----------|
| P1 | The five lane ids are hardcoded in tool code, scripts, agents, skills and docs. Adding a lane means editing all of them. | `src/Agentic.Tool/Recommend.fs` (`lanes`), `src/Agentic.Tool/Apply.fs` (`installLaneWorkflows` name list), `scripts/verify-pipeline.ps1`, `core/agents/coordinator.md`, `core/skills/sdlc-orchestrator/SKILL.md`, `docs/reference/pipeline-flows.md`, constitution |
| P2 | The agent roster is hardcoded. Custom agents are kept with a WARN but can never be routed to. | `Recommend.fs` agent list, `core/skills/agent-reconcile/SKILL.md` core list, coordinator routing table |
| P3 | The coordinator always loads rules for **all** lanes and **all** phases. | `coordinator.md` (179 lines) + playbook (458 lines), with overlapping content |
| P4 | The process is described twice and the two descriptions disagree. `workflow.yml` runs only `/speckit.*` commands and names no role; roles live in the playbook phase tables. | Playbook: Micro = phases 7→9→10; `pipeline-micro` starts with `specify`. Playbook: Short skips phases 1–5; `pipeline-short` runs `specify → plan → tasks`. |
| P5 | The 009 contract promises control flow the packages do not have. | Contract: "converge loop" / "converge while"; YAML: a single `converge` step. Full lane security gate is unconditional with a `skip` option although the playbook calls it conditional. |
| P6 | Lane packages duplicate the same step blocks; engine control flow and overlays are unused. | Five `workflow.yml` files; Spec Kit 0.16.4 ships `if`, `switch`, `while`, `do-while`, `fan-out`, `fan-in`, `prompt` step types and project overlays |
| P7 | Agent instructions are loaded statically. Pack overlays are appended into the agent file at apply time, so every run of that agent carries every overlay; core agents inline phase rules instead of pointing at loadable modules. | `Apply.fs` `appendOverlay`; `packs/*/agents/*.overlay.md` (201 lines across packs); `core/agents/developer.md` (120 lines), `team-lead.md` (130) |
| P8 | A dispatch is not a tracked unit. The task graph lives in `br` and step lifecycle in checkpoints, but nothing ties "this agent run" to "this task" with a status the orchestrator can read without opening the work. | `core/skills/tasks-beads/SKILL.md`; `reins checkpoint start/done`; no run ↔ task record |

## Clarifications

### Session 2026-11-13

- Q: Who drives steps after lane confirm? → A: **Engine + thin coordinator.** The lane
  workflow is the single source of step order, gates and run state. The coordinator does not
  know the lane ahead of time: it asks for the next step, receives a **step card**, and
  dispatches the bound agent in an isolated context.
- Q: How dynamic are lanes? → A: **Registry + conditional steps.** Lanes are discovered from
  the catalog (core, packs, project) and carry their own selection metadata. Inside a lane,
  conditional/loop/fan-out steps replace copy-paste. The human still confirms a lane by id;
  the coordinator does **not** compose ad-hoc lanes per task.
- Q: How is the agent for a step chosen? → A: **Roles through a registry.** A step declares
  a role; an agent declares which roles it fulfils; the registry resolves role → agent with
  precedence project > pack > core. No free-form choice by description.
- Q: Which hosts first? → A: **Claude Code**, and **Copilot / Gemini / OpenCode**. The
  handoff format must be the lowest common denominator across them. Cursor is not a
  first-wave target but MUST NOT regress.

### Session 2026-11-13 (follow-up)

- Q: What is the orchestrator allowed to do? → A: **Orchestrate only.** It is minimally
  loaded, performs no specialist work itself, and launches every task in an isolated
  session or agent — whichever the platform offers. Isolation is the mechanism that
  prevents context overlap; it is not optional per step.
- Q: Is task tracking in scope? → A: **Yes.** Every launched task is tracked: what was
  launched, by which agent, in what state, with what result. The orchestrator steers from
  tracked state, not from the content of the work.
- Q: How do agents get their instructions? → A: **On demand**, the way Anthropic's skills
  work (progressive disclosure): an agent starts with a short definition and an index of
  its own instruction modules (in its own folder, FR-085); it loads a module only when its
  trigger in the index matches the task, and deeper reference material only when the
  module points to it.

### Session 2026-11-17

- Q: Why budgets and a visual report? → A: The owner wants to see when context is about to
  overflow, wants agents to emit only essential text, and wants this shown visually, not as
  a wall of text. This pipeline is the foundation for later adaptive behaviour; the size
  metrics are its input signal.
- Q: How should agents handle bug fixes and code understanding? → A: The owner wants agents
  to find root causes, not apply shallow fixes. That needs an accurate code map and explicit
  evidence. Several tools may be combined, so code intelligence is a layered capability with
  pluggable providers, not one tool (FR-057–FR-063). The `map` provider is chosen by a spike.
- Q: What did the owner add on 2026-11-17 about memory, review and search? → A: (1) Every chat
  must leave a handoff that is stored and indexed so nothing is repeated (FR-064, spec 016).
  (2) Review is a separate tool and session, modelled on a local agent–human PR review
  (FR-054, spec 017). (3) Embeddings-based code search was considered: it is an optional
  `semantic` layer whose results are leads only (FR-057, FR-058).

### Session 2026-11-19

- Q: How are tool checks enforced? → A: Owner: a check of all tools must be a constraint or a
  hook, not an instruction — an instruction will not be followed reliably. Enforcement is
  `reins` (host-independent) plus host hooks where available (FR-065–FR-074).
- Q: Which operating systems? → A: Owner: the tool check and hooks work the same on Windows and
  macOS (Linux where the repo already supports it) (FR-073, FR-074).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Coordinator Loads Only the Current Step (Priority: P1)

An operator runs the SDLC for a feature and confirms a lane. From then on, the coordinator
holds only its kernel rules plus the card for the step it is executing. It never reads the
rules of other lanes or of phases it is not in.

**Why this priority**: This is the stated goal — the agent must not get confused and
contexts must not mix.

**Independent Test**: Run a `micro` lane session to completion with tracing of files the
coordinator read. Confirm no file specific to another lane was read, and that each step was
preceded by exactly one step-card request.

**Acceptance Scenarios**:

1. **Given** a confirmed lane, **When** the coordinator needs to act, **Then** it requests the next step and receives a step card naming the step, role, resolved agent, input artifact paths, output contract, gate and retry cap.
2. **Given** a step card, **When** the coordinator dispatches, **Then** the agent receives a brief file with paths only — no pasted documents and no chat history.
3. **Given** an agent finishes, **When** control returns, **Then** the coordinator receives a bounded handoff summary plus artifact paths, and nothing else enters its context.
4. **Given** a session in lane A, **When** the session is inspected, **Then** no lane-B or lane-C guidance was loaded at any point.

---

### User Story 2 - Agents Are Resolved by Role (Priority: P1)

A workflow step names a role, not an agent. A project that ships its own `flutter-dev`
agent declaring the `implement` role gets that agent on implement steps, without editing
the coordinator, the playbook or tool code.

**Why this priority**: Without this, "dynamic invocation" is only a renamed static table.

**Independent Test**: In a fixture project, add an agent file declaring `implement`. Request
the step card for an implement step. Confirm the custom agent is resolved, the choice and
its source layer are recorded in session events, and `verify` passes.

**Acceptance Scenarios**:

1. **Given** only core agents, **When** a role is resolved, **Then** the result equals today's routing for that phase.
2. **Given** a project agent and a core agent both declare the same role, **When** the role is resolved, **Then** the project agent wins and the event log records the layer.
3. **Given** two agents in the same layer declare the same role, **When** `verify` runs, **Then** it fails naming the role and both agents.
4. **Given** a lane contains a step whose role no enabled agent fulfils, **When** `verify` runs, **Then** it fails naming the lane, step and role — before any session starts.

---

### User Story 3 - Lanes Are Discovered, Not Listed (Priority: P1)

A maintainer adds a new lane package to the catalog (or a pack, or the project). It appears
in the lane proposal card and can be confirmed, installed and verified with no change to
tool code, agent files or skills.

**Why this priority**: Removes the six-place edit that makes the current setup static.

**Independent Test**: Drop a new lane package into a fixture catalog. Run install/update,
`verify`, and a lane listing. Confirm the lane is registered, listed with its selection
metadata, and accepted as a lane id — with zero source edits elsewhere.

**Acceptance Scenarios**:

1. **Given** a lane package with valid metadata, **When** the catalog is applied to a project, **Then** the lane is installed and registered.
2. **Given** installed lanes, **When** the coordinator prepares the proposal card, **Then** recommended lane, alternatives and "reply with one of" ids all come from lane metadata.
3. **Given** a lane package missing required metadata, **When** `verify` runs, **Then** it fails naming the package and the missing field.
4. **Given** the five existing lanes, **When** this feature ships, **Then** their ids and human-facing behaviour at lane confirm are unchanged.

---

### User Story 4 - One Source of Truth per Lane (Priority: P2)

Each lane's step order, roles, gates and loops are defined once, in its workflow package.
Playbook phase tables no longer restate them, so they cannot drift.

**Why this priority**: Fixes the present contradictions (P4, P5) and prevents new ones.

**Independent Test**: For every lane, generate the phase/role table from the workflow
package and compare with published docs; the check fails on any mismatch.

**Acceptance Scenarios**:

1. **Given** the full lane, **When** the change does not touch auth, secrets or data exposure, **Then** the security step is skipped by condition and the skip reason is logged — no human "skip" click required.
2. **Given** a lane with convergence, **When** convergence reports remaining work, **Then** the run loops back to implement until converged or the retry cap is hit, then escalates to the human.
3. **Given** a plan with parallel-safe tasks on disjoint files, **When** implementation runs, **Then** each task is dispatched as its own isolated agent run.
4. **Given** a pack that needs an extra step in a lane, **When** the pack is enabled, **Then** the step is added by overlay without editing the base lane package.

---

### User Story 5 - Same Handoff on Every First-Wave Host (Priority: P2)

The same step card and brief file work on Claude Code and on Copilot / Gemini / OpenCode.
Where the host has native isolated subagents they are used; elsewhere the brief is handed
to a fresh isolated run.

**Why this priority**: Isolation must not depend on a single host's feature.

**Independent Test**: Execute the same implement step on two first-wave hosts from the same
brief file. Confirm both produce the output contract's artifacts and a conforming handoff.

**Acceptance Scenarios**:

1. **Given** a brief file, **When** it is opened on any first-wave host, **Then** it is self-sufficient: an agent with no prior context can complete the step from it.
2. **Given** a host without native subagents, **When** a step is dispatched, **Then** the agent still runs with no access to the coordinator's conversation.
3. **Given** Cursor as the host, **When** an existing lane is run, **Then** it completes as it does today.

---

### User Story 6 - Every Launched Task Is Tracked (Priority: P1)

Each time the orchestrator launches an agent, a tracked run is opened against the task it
serves. The operator and the orchestrator can see, at any moment, what is running, what is
blocked, what finished and with which result — without reading the work itself.

**Why this priority**: An orchestrator that holds no content can only steer from tracked
state; without it, minimal loading and isolation make the run opaque.

**Independent Test**: Run a lane with at least two parallel implement tasks, interrupt it
mid-run, and start a fresh orchestrator session. From tracked state alone, confirm it can
list every run with task, agent, status and artifacts, and continue without re-reading any
agent's working context.

**Acceptance Scenarios**:

1. **Given** a step card, **When** the orchestrator dispatches, **Then** a run record is opened linking session, step, task id, role, agent and isolation unit before the agent starts.
2. **Given** an agent returns, **When** the handoff is accepted, **Then** the run is closed with result, artifact paths and gate outcome, and the task status in the project tracker is updated.
3. **Given** several runs in flight, **When** the operator asks for status, **Then** one compact view lists each run's task, agent, state and age.
4. **Given** an agent run dies or times out, **When** the orchestrator next looks, **Then** the run shows as failed or stale, never as silently missing.
5. **Given** a new orchestrator session, **When** it resumes, **Then** it reconstructs what to do next from tracked state only.

---

### User Story 7 - Agents Load Instructions on Demand (Priority: P1)

An agent starts with a short definition: who it is, its output contract, and an index of
instruction modules with one-line descriptions. It loads a module only when the task needs
it. A developer fixing a Swift file loads the Swift guidance; it never sees the .NET or
Flutter guidance installed in the same project.

**Why this priority**: Isolating agents from each other is not enough if each agent still
starts with everything pre-loaded; the operator asked for the Anthropic skills model.

**Independent Test**: In a project with two packs enabled, run an implement task that
touches only one stack. Trace what the agent loaded. Confirm it loaded the matching pack
module and none belonging to the other pack, and that its starting definition contains no
pack guidance at all.

**Acceptance Scenarios**:

1. **Given** an agent definition, **When** it is opened, **Then** it contains role, contract and a module index — not the body of pack or phase guidance.
2. **Given** a pack is enabled, **When** the catalog is applied, **Then** the pack's guidance is installed as loadable modules and indexed, not appended into agent files.
3. **Given** a task, **When** the agent decides a module applies, **Then** it loads that module and records which modules it loaded in its handoff.
4. **Given** a module with deeper reference material, **When** the agent loads the module, **Then** the reference material is loaded only if the module directs it to.
5. **Given** a step card lists modules as required, **When** the agent starts, **Then** those are loaded up front and everything else stays on demand.
6. **Given** project instructions under `.agents/instructions/`, **When** an agent starts, **Then** it reads their index and loads individual files on demand as well.

### Edge Cases

- A needed module is not indexed, or its description is too vague to be selected: the agent
  cannot discover it — `verify` must flag modules without a usable description.
- An agent loads no module for a stack-specific task: the handoff shows an empty module
  list; the review role treats that as a finding.
- Project already has agent files with appended overlays from an earlier catalog: update
  migrates them to modules without losing user-authored `## local overlay` content (012).
- Tracker is `none`: runs are still tracked in the session; only the tracker mirror is skipped.

- Engine cannot hand control to the coordinator at an agent step in the way assumed → see
  **Assumptions** (spike gates the rest of the work).
- Run fails mid-step: same run is resumed; the step card is re-issued, not a new run.
- Human rejects a gate: run aborts as today; no automatic lane switch.
- Agent returns a handoff over the size bound or without required artifacts: step is not
  marked done; counts toward the retry cap.
- A role resolves to an agent disabled in the manifest (`agents_disable`): treated as
  unfulfilled; `verify` reports it.
- Spec Kit unavailable (**SPEC-KIT DEGRADED**): session and lane confirm are still required;
  step cards are served from lane metadata without engine run state.
- Session started on a catalog version before this feature: resumes on its original lane
  package; no silent migration.

## Requirements *(mandatory)*

### Functional Requirements

**Lane registry**

- **FR-001**: Lanes MUST be discovered from lane packages in the catalog, enabled packs and the project; no component may contain a literal list of lane ids.
- **FR-002**: Each lane package MUST declare selection metadata: when to choose it, relative cost, risks if wrong, and whether it delivers code.
- **FR-003**: The lane proposal card MUST be built from lane metadata, including the set of ids the human may reply with.
- **FR-004**: The human MUST still confirm a lane by explicit id; the system MUST NOT auto-select a lane or compose an ad-hoc lane.
- **FR-005**: The five existing lane ids MUST remain valid and keep their current intent.

**Role registry**

- **FR-006**: Every agent-executed workflow step MUST declare exactly one role.
- **FR-007**: Every agent MUST declare the roles it fulfils in its own definition.
- **FR-008**: Role resolution MUST be deterministic with precedence project > pack > core; a tie within one layer is an error.
- **FR-009**: With only core agents enabled, resolution MUST reproduce current phase-to-agent routing.
- **FR-010**: Each resolution MUST be recorded in session events with role, agent and source layer.

**Step cards and isolation**

- **FR-011**: After lane confirm, the coordinator MUST obtain each step from the engine-backed run as a step card; it MUST NOT derive step order from its own instructions.
- **FR-012**: A step card MUST contain: step id, role, resolved agent, input artifact paths, output contract, gate, retry cap, and the path of the brief file.
- **FR-013**: The brief file MUST be self-sufficient and contain paths rather than document bodies.
- **FR-014**: An agent run MUST NOT receive the coordinator's conversation; its return to the coordinator MUST be a bounded handoff summary plus artifact paths.
- **FR-015**: Coordinator instructions MUST be reduced to a kernel (preflight, session bind, lane proposal, step loop, invariants); lane- and phase-specific guidance MUST be loadable only for the active lane and step.
- **FR-016**: The coordinator MUST remain the single writer of session state.
- **FR-088**: Each role MUST declare a model tier as data, `simple` or `strong`. Defaults: `simple` for implement, docs, infra; `strong` for requirements, design, planning, review, test, security. Defaults live in the lane/role registry and a project can override them.
- **FR-089**: The mapping from tier to concrete model per host MUST be project configuration, never written in an agent definition or the kernel.
- **FR-090**: The tool MUST write the tier (and the resolved model, if any) on the step card; the orchestrator dispatches with it.
- **FR-091**: After N consecutive `step done` refusals for the same step (N is data, default 2), the tool MUST escalate that step to the `strong` tier; if it is refused again at `strong`, the tool MUST stop and ask the human. Every escalation is written to the run record and shown in the run report.
- **FR-092**: On a host that cannot select a model per agent run, the tier is still recorded and `verify` MUST warn once.

**Orchestrator**

- **FR-026**: The orchestrator MUST NOT perform specialist work (analysis, design, coding, review, testing, documentation); it only binds the session, proposes the lane, dispatches steps, records state, and handles human checkpoints.
- **FR-027**: Every agent-executed step MUST run in an isolation unit — a native isolated agent where the platform provides one, otherwise a separate session — with no exception for "small" steps.
- **FR-028**: The orchestrator MUST NOT read the bodies of working artifacts; it acts on step cards, handoffs and tracked state.

**Task tracking**

- **FR-029**: Every dispatch MUST open a run record linking session, step, task id, role, agent and isolation unit; every return MUST close it with result, artifacts and gate outcome.
- **FR-030**: Run state MUST be readable as one compact view and MUST be sufficient for a fresh orchestrator session to resume.
- **FR-031**: Task status MUST be mirrored to the project tracker named in the manifest when one is configured; the existing task graph remains canonical for *what* to do, run records for *what was launched*.
  - *Status after D:* the mirror is built for `beads` (check only) and `none`. The mirror for `azure-devops` and `github` is deferred to a follow-up feature (planner recommendation, not yet confirmed by the owner; plan Q3).
- **FR-032**: A run that ends without a valid handoff MUST surface as failed or stale.

**On-demand instructions**

- **FR-033**: Agent definitions MUST be limited to role, output contract, invariants and an index of instruction modules with one-line descriptions.
- **FR-034**: Pack and phase guidance MUST be delivered as separately loadable modules; the catalog MUST NOT append guidance into agent files.
- **FR-035**: An agent MUST be able to load a module, and material a module references, during its run, by the path in its own module index (FR-085); it reads a module only when the trigger in the index matches. A step card MAY name modules to load up front.
- **FR-036**: Each handoff MUST list the modules the agent loaded.
- **FR-037**: Migration from appended overlays MUST preserve user-authored overlay content.

**Engine handover (from spike)**

- **FR-038**: Agent steps MUST be idempotent on resume: a step whose handoff already exists completes immediately without re-dispatch. (The engine replays the whole body of a conditional, loop or fan-out on every resume.)
- **FR-039**: Inside conditional, loop and fan-out bodies, lane packages MUST contain only steps that are safe to repeat; `verify` MUST reject a side-effecting step on the path to an agent step in such a body.
- **FR-040**: The orchestrator MUST obtain the set of pending steps from the step cards of the run, not from the engine's "current step" (which is unreliable under parallel fan-out and reports only the parent inside control flow).
- **FR-041**: Parallel fan-out MUST be able to surface several pending step cards at once, and the orchestrator MUST be able to dispatch them concurrently and resume once per batch.
- **FR-093**: Each task in a parallel batch (`parallel_tasks`) MUST declare the set of files it may change.
- **FR-094**: Before dispatching a batch, the tool MUST refuse to run in parallel any tasks whose declared sets overlap; they run sequentially instead.
- **FR-095**: `step done` MUST refuse a task whose diff touches a file outside its declared set.
- **FR-096**: After a batch completes, one combined test run MUST happen before the next step; a failure is attributed to the batch, not silently to one task.
- **FR-042**: A missing, malformed or failed handoff MUST leave the run paused or failed-and-resumable; it MUST NOT crash the run or mark the step done.
- **FR-043**: The handover mechanism depends on Spec Kit internals; the catalog MUST declare the Spec Kit versions it was verified against, and `verify` MUST warn outside that range.

**Context and output budgets**

- **FR-044**: Every run record MUST carry size metrics: brief size, each loaded instruction module (id + size), handoff size, lines per produced artifact, and host-reported token usage when the host provides it. Sizes are deterministic estimates (bytes / 4, labelled `est_tokens`) computed by `reins`, never by an LLM.
- **FR-045**: A lane package (`lane.yml`) MUST declare `budgets`: orchestrator context, brief, handoff, and artifact lines per artifact kind. Core ships defaults; a lane overrides them.
- **FR-046**: Orchestrator load is kernel + lane card + cumulative step cards + consumed handoffs. `step next` MUST return a one-line budget status: `ok`, `warn` (>= 70%) or `over` (>= 100%). On `over` the orchestrator MUST checkpoint and continue in a fresh session (existing checkpoint mechanism) and MUST NOT continue silently.
- **FR-047**: `step done` MUST refuse a handoff over its budget; the agent must condense it, and the refusal counts against the step's retry cap. An artifact over its line budget is accepted, recorded as a `budget_warning` event, and surfaced at the next human gate.
- **FR-048**: `reins runs <session> --report` MUST write `_code_agent/{session}/report.md`, visual-first: (a) a Mermaid flowchart of the lane's steps with state and budget status shown by node class, (b) a Mermaid `xychart-beta` bar chart of est. tokens per step against budget, (c) one table with at most one row per step. No prose paragraphs.
- **FR-049**: `verify` MUST report the static footprint (kernel, each agent definition, each lane package, each agent's module index) and fail when the kernel or an agent definition exceeds its cap. The pre-014 baseline (coordinator + playbook, 637 lines) is recorded once for comparison.
- **FR-050**: Human-facing generated documents (lane docs, report) MUST be visual-first: a diagram or table precedes any prose. Volume of Spec Kit's own artifacts is out of scope (future spec 015).

**Root-cause evidence** (increment E)

- **FR-051**: A step card MUST carry a `work_kind` (`feature` | `fix` | `refactor` | `docs`), set from the task. For `fix`, the lane MUST run a **diagnose** run before the implement run. Diagnose MAY read and run code but MUST NOT change tracked source (`step done` fails it if tracked files differ); its output is a diagnosis, not a patch.
- **FR-052**: The handoff of a `fix` implement run MUST carry an `evidence` block (inside the 8 KB handoff bound): symptom; cause as `file:line`; mechanism (why the cause produces the symptom); alternatives ruled out; blast radius (callers/dependents and how they were found); a test that failed before and passes after, or a recorded reason why no test is possible.
- **FR-053**: `step done` MUST refuse a `fix` handoff (counts against the retry cap) when: an evidence field is missing; a cited file or line does not exist; a cited symbol is absent from the code map (when a map exists); or the diff matches a shallow-fix signal with no stated justification. Signals are computed by `reins` from the diff: assertion removed or weakened, test skipped/ignored/deleted, exception swallowed, warning or analyzer suppression added, branch special-casing a test input, only tests changed. The signal list MUST be data (core default, pack-extensible), not hard-coded.
- **FR-054**: The review role MUST be fulfilled by a **separate review tool in its own session** (spec 017), not by a subagent of the orchestrator. It receives the task, the diff and the evidence block, but not the implementer's reasoning or brief history, and MUST independently confirm or reject the mechanism. In a lane the review step is a gate that waits for a review verdict file. Until 017 ships, a fresh isolation unit with the same inputs is the fallback.
- **FR-055**: When the retry cap is reached on evidence refusals, the run MUST go to the human with the refused evidence; it MUST NOT loop on further patches.
- **FR-056**: Limit, stated in generated docs: these checks make shallow fixes visible and costly; they do not prove understanding.

**Code map** (increment E)

- **FR-057**: Code intelligence MUST be a capability with layers, each filled by a provider named in the manifest (extends `code_search`; `code_search.primary` stays valid and maps to `query`): `map` (persistent artifact of symbols, references/callers and module dependencies, built by a tool, stored under the project's agent state, stamped with its source commit); `query` (on-demand symbol/reference queries from inside an isolated agent); `structural` (AST pattern search); `fallback` (text search, always available); `semantic` (optional, embedding search for "where is the code that does X" when names are unknown).
- **FR-058**: Default providers: `query` = Serena; `structural` = ast-grep (CLI, works on every host); `fallback` = Grep/Glob/Read, optionally universal-ctags for definitions; `semantic` = none (opt-in: `codesearch` or `mcp-codebase-search`, both already in the repo). `semantic` results are **leads, never evidence**: they cannot satisfy symbol citations (FR-053), blast radius (FR-052) or the live-confirmation rule (FR-061); a lead must be confirmed by `query`, `structural` or `fallback` before it is cited. Known limit: `codesearch` ships binaries only for windows-x64, linux-x64, macos-arm64. The `map` provider is **not chosen**; candidates are graphify, SCIP indexers and codebase-memory-mcp, decided by the increment E spike. This spec fixes the map contract, not the tool.
- **FR-059**: `step next` MUST put into the brief only a **slice** of the map relevant to the task (files, symbols, direct callers/dependents), within the brief budget (FR-045). The slice is a file referenced by path (FR-013); its size counts toward `brief_tokens`. The full map MUST NOT be loaded into any context.
- **FR-060**: Every slice MUST state its commit and be marked `approximate`. A map older than the working tree's HEAD MUST be rebuilt or flagged `stale`; a stale slice MUST be labelled, never silently used.
- **FR-061**: Before changing a public signature or deleting a symbol, the agent MUST confirm callers with a live `query` or `structural` lookup and record which one in the evidence block. Map-only blast radius is not accepted for those changes.
- **FR-062**: Each provider MUST declare the languages it covers. `verify` MUST report project languages with no `map` or `query` coverage (measured 2026-12-17: F# is covered by `query` (Serena) and, at the approximate level, by the `map` provider codebase-memory-mcp; scip-dotnet covers C# and VB only, graphify neither F# nor cross-file C#). With no provider installed for a layer, agents MUST work in a labelled degraded mode: structural claims backed by fallback search results cited in the evidence. This replaces the current "stop" in `code-search.mdc`.
- **FR-063**: Hosts where isolated agents cannot reach MCP servers MUST still get `map` slices, `structural` and `fallback`, because those are files and CLIs. `query` is best-effort per host and MUST be recorded in the run record as available or not.

**Session memory hook** (details in spec 016)

- **FR-064**: At the end of every chat session and every isolated run, a handoff MUST be written through `reins`. Run handoffs and session handoffs are the input of the session memory (spec 016). `step next` MAY add recalled entries to the brief, within the brief budget (FR-045), referenced by path.

**Enforcement and tool checks**

- **FR-065**: Every behaviour this spec marks as mandatory MUST be enforced by `reins` or by a host hook; instruction text may explain a rule but MUST NOT be its only enforcement. `verify` MUST list each mandatory rule with its enforcement point and fail for a rule that has none.
- **FR-066**: `reins tools check` (name proposed) MUST check every tool the manifest requires (Spec Kit CLI within the verified range, tracker CLI, each `code_search` layer provider, the host adapter's CLI, script runtime) for presence, version and a **health probe** (a real trivial call, not only "binary exists"; for a `map` provider: map present and its commit). It MUST write a status file with timestamp and commit and print a compact table.
- **FR-067**: Each tool MUST be declared `required` or `optional` per lane and role in data (core default, pack/project override), never hard-coded.
- **FR-068**: `step next` MUST run or reuse a fresh tool check (freshness window is data) and MUST refuse to issue a card when a `required` tool for that step fails, naming the tool and the fix command. A failed `optional` tool MUST NOT block: the run is opened `degraded` with the tool named in the run record (FR-062, FR-063). This is the host-independent baseline. The rules come from the folder in `.agents/pipeline.home`. When that was a version of the tool package that an update removed, those of the `reins` that runs count, and it is said; when it is another folder and is gone, or `pipeline.home` cannot be read, no card is issued. A `core/tools.yml` that is missing or cannot be read is said by the commands that check tools: none is checked then. The dashboard shows these lines at the workspace. Not covered: nothing guards `pipeline.home` before a run, an empty list (`tools: []`) counts as no tool needed, and a named pipe as `pipeline.home` makes the command wait. An open run goes on in both versions: its workflow, gates and lock lie in the repo.
- **FR-069**: Where the host supports hooks, `apply` MUST install them add-only, never overwriting user hooks: session start runs the tool check and surfaces the status; before a file-modifying tool call by the orchestrator, edits to tracked source are blocked when no run is open for the editing agent (enforces FR-026–FR-028); after tool calls inside an isolated run, tool usage is appended to the run's usage log. Hooks MUST fail closed for `required` checks.
- **FR-070**: `step done` MUST check claims against the usage log where one exists: the live-lookup claim of FR-061 MUST match a recorded `query`/`structural` call; a `fix` run with no code-intelligence call is refused unless the run is `degraded`. Where the host gives no usage log, the claim MUST be recorded as `unverified` and shown in `report.md`.
- **FR-071**: A human MUST be able to override a failed `required` check for one run by an explicit command; it is recorded as an event with the reason and shown in `report.md`. There MUST be no silent bypass and no environment-variable switch.
- **FR-072**: `verify` and CI MUST run the same tool check.
- **FR-073**: `tools check`, its health probes, fix commands and all hook entry points MUST behave the same on Windows and macOS (Linux where the repo supports it). Hooks MUST call `reins` (the cross-platform .NET CLI) directly: no bash-only or PowerShell-only hook scripts, no dependence on a POSIX shell; paths, quoting and line endings are handled by the tool. Fix commands in refusal messages are OS-specific and chosen by the tool.
- **FR-074**: Each tool requirement MUST declare the platforms its provider supports (data). `tools check` MUST report "not available on this OS" distinctly from "not installed". `verify` MUST flag a `required` tool whose default provider has no build for a supported OS (known case: `codesearch` ships only windows-x64, linux-x64, macos-arm64; UNVERIFIED).

**Wrong-workspace guard** (mandatory, every agent)

- **FR-097**: The tool MUST keep a workspace card as data: repository name and root, enabled packs, open sessions with their story or ticket ids. Where the host has a prompt-submit hook, the hook MUST add the card (within a fixed size cap) to every human message.
- **FR-098**: On every human message the tool MUST run a mechanical mismatch check: the message names a repository, a path, a ticket id or a session id that does not exist in this workspace. On a hit the agent MUST be given a wrong-workspace notice and MUST ask the human whether to proceed before doing anything else.
- **FR-099**: While a wrong-workspace notice is unanswered, the pre-edit hook MUST block changes to tracked files and `step next` MUST refuse. The human clears it with an explicit command (proposed `reins workspace confirm`); the answer is recorded as an event and shown in `report.md`.
- **FR-100**: A run MUST be refused when the workspace id in its brief differs from the workspace it is started in.
- **FR-101**: A mismatch with no mechanical signal (a topic that does not fit the project or the open session) can only be judged by the model. Every agent definition and the kernel MUST carry the one-line rule "say it looks like another chat and ask before acting"; `verify` MUST list this rule as enforced only in part (FR-098–FR-100).

**Single source of truth**

- **FR-017**: Step order, roles, gates and loops for a lane MUST be defined only in its workflow package; documentation tables MUST be generated from or checked against it.
- **FR-018**: Conditional, loop and parallel behaviour described for a lane MUST be expressed in the workflow package, not left to coordinator judgement.
- **FR-019**: Packs MUST be able to add or adjust lane steps without editing base lane packages.
- **FR-020**: Existing discrepancies between playbook and lane packages (P4, P5) MUST be resolved, with the workflow package as the authority.

**Verification and compatibility**

- **FR-021**: `verify` MUST fail when a lane lacks required metadata, a step lacks a role, a role is unfulfilled or ambiguous, or generated docs differ from lane packages.
- **FR-022**: Existing safety rules MUST hold: fixed shell strings only, trusted gate text, no double-dispatch of `/speckit.*`.
- **FR-023**: Existing human checkpoints MUST be preserved; this feature MUST NOT remove a gate.
- **FR-024**: Handoff MUST work on Claude Code, Copilot, Gemini and OpenCode; Cursor MUST NOT regress.
  - *Status after D (owner, 2026-11-26):* the Cursor requirement is waived. Lanes are not supported on Cursor (nor on Windsurf, Codex, `agents-md`, `manual`): `step next` refuses with a message; skills and rules are still projected for every host. Claude Code is proven; Copilot, Gemini and OpenCode have adapter rows marked `unverified` (no live run yet, T101).
- **FR-025**: Sessions created before this feature MUST remain resumable.

**Third-party skills** (see research.md "Upstream skills: mattpocock/skills v1.3.2")

- **FR-075**: A third-party skill MUST be kept byte-identical to its upstream file at a pinned version; local behaviour MUST live in a separate skill or overlay, never in the third-party file.
- **FR-076**: A manifest (`core/vendored.yml`) MUST record for each source: url, licence, copyright holder, pinned version and commit, and per skill the upstream path, file list and content hash.
- **FR-077**: The upstream licence text MUST be installed together with every copy of a third-party skill.
- **FR-078**: `reins` MUST provide a check for newer upstream versions (verb `skills outdated`) and an update (`skills update <source>`) that shows the diff between the pinned and the new version and changes the pin only after explicit human confirmation; no update is applied silently.
- **FR-079**: `verify` MUST fail when a third-party file differs from its recorded hash (edited by hand) and MUST warn when the pin is behind upstream by more than a configured age.
- **FR-080**: Skill selection MUST be data (per-skill metadata: roles, when needed), not a list in code (today `alwaysSkills` in `Apply.fs`); a skill body is loaded only when its role's step needs it.
- **FR-081**: `verify` MUST report always-loaded text (always-apply rules plus skill descriptions) in bytes and estimated tokens against a cap, next to the existing footprint table.
- **FR-082**: The orchestrator MUST NOT load a skill body into its own session. A skill is used only inside an isolated agent run for the role that needs it; the run gets a brief with a summary of the main session (within the brief budget, FR-045) and returns a handoff. This covers heavy operational skills (`azure-devops-cli`) and Spec Kit work (`spec-kit`).
- **FR-083**: A skill step that is purely mechanical (a script with fixed arguments, e.g. creating a pull request) MUST be runnable by `reins` or the lane's shell step with no agent run at all.
- **FR-084** (owner, 2026-11-24): Each skill's metadata (FR-080) MUST declare exactly one class: `run_only` or `user_command`. A skill has one purpose and is never both, so it is never installed in both a host skill directory and an agent folder. A skill with `applies_to` (a module) is always `run_only` and cannot be `user_command`.
- **FR-085** (owner, 2026-11-24): A `run_only` skill, and every instruction module meant for an agent (a module is always `run_only`), MUST be installed only in the own folder of each agent whose role declares it: skills in `.agents/agents/<agent>/skills/<skill>/`, modules in `.agents/agents/<agent>/modules/<module>/`. There is no shared run-time folder and no host symlink, so skills and modules of different agents never mix, and no host scans these folders, so no session, including the orchestrator, is shown a description. The declaration is the per-skill role metadata (FR-080) for skills and `applies_to` plus the role-to-agent mapping for modules. When a project-layer agent serves a role, the copies and the index are in that agent's folder. `apply` MUST fill each agent folder with real copies (no symlinks, which need extra rights on Windows) of exactly the skills and modules its role declares, and MUST generate the agent's module index `.agents/agents/<agent>/modules/INDEX.md` from `applies_to`. A skill or module used by two agents is copied into both folders. Every copy MUST have the same hash as the catalog source. A role run receives a skill or module by its path under its own agent folder, on the step card, the brief or the index. This needs no edit to vendored files (FR-075) and no host-specific flag.
- **FR-086**: A `user_command` skill (one a human invokes by name) MUST stay in the host's skill directory and MUST carry the host's "not model-invocable" marker where the host has one (Claude Code: `disable-model-invocation: true`).
- **FR-087** (owner, 2026-11-24): `verify` MUST fail when a `run_only` skill or a module is present in a host skill directory or in any shared folder, when an agent-folder copy has a hash that differs from its source (catalog, or project layer for a user skill), when an agent folder holds a skill or module its role does not declare, when a `user_command` skill lacks the marker on a host that supports it, when a skill is present both in a host skill directory and in an agent folder, when a skill with `applies_to` is classed `user_command`, or when a skill has no class or no role binding.
- **FR-102** (owner, 2026-11-24): `step next` MUST put only skill and module paths under the dispatched agent's own folder (FR-085) into the card and the brief, and MUST refuse to issue a card that lists a skill or module path outside it. When a skill or module is removed from a role's declaration, the next `apply` MUST remove its copy from that agent folder; only tool-owned copies are removed, and a hand-added file is reported, not deleted. Known limit: the tool cannot prove the subagent read a skill or module; it only checks outcomes in the handoff (FR-036).
- **FR-103** (owner, 2026-11-24): The user MUST be able to add their own skill with `reins skills add <path>`. The skill's single source of truth is one project-layer folder, `.agents/custom/skills/<skill>/` (no project-layer skill location is named elsewhere). The command never edits the skill's own files; the binding (the roles the skill serves, its class) is stored in the project registry data (file `.agents/custom/skills.yml`, also surfaced in `.agents/registry.json`), not in the skill. On add the tool MUST check that the skill has a name and a description, MUST refuse a name that collides with a catalog or vendored skill (no silent override), and MUST show the size in estimated tokens with a warning above the artifact limit. A skill fetched from outside is not added this way; it goes through the vendoring path with a human-confirmed diff (FR-075–FR-079).
- **FR-104** (owner, 2026-11-24): `skills add` MUST bind the skill either to all roles or to a chosen list of roles. In a terminal it is interactive: it shows the roles of the installed lanes and asks. Non-interactive use takes `--all-roles` or `--roles a,b`, plus `--class run_only|user_command` (default `run_only`), so an agent or CI can call it. Class `run_only` requires a binding. Class `user_command` installs only to the host skill directory and takes no role binding: `--roles` and `--all-roles` are refused with that class. Without a terminal and without the needed flags it MUST refuse with exit 1 and print the flags. After binding a `run_only` skill, the command runs `apply`, which copies the skill into the folder of every agent serving a bound role under the rules of FR-085 (real copies, hash equal to the project-layer source, `verify` fails on drift). "All roles" is stored as a wildcard, so an agent added later gets the skill on the next `apply`.
- **FR-105** (owner, 2026-11-24): `reins skills bind <skill> --roles a,b|--all-roles` MUST change the binding later. `skills remove <skill>` MUST unbind it and remove its tool-owned copies; the project-layer source is kept unless `--delete-source` is given. `skills list` MUST show each skill with its layer (catalog | vendored | project), class and bound roles.
- **FR-106** (owner, 2026-11-24): A skill file dropped by hand into an agent folder or a host skill directory MUST NOT be picked up silently. `verify` MUST report it and name the `skills add` command; the file is reported, not deleted (FR-102).
- **FR-107** (built in D; added 2026-11-26): A pack overlay or a project overlay MUST NOT remove or replace a `gate` step of a lane (adding steps around a gate is allowed). A composed lane MUST still pass the lane rules: role steps are `type: agent`, a code lane has an `implement` step and a top-level gate. `verify` (V9) MUST fail otherwise, and `step next` MUST refuse to start a lane that fails V9. An overlay that fails is not installed. An overlay id MUST start with `<pack>-` so the engine attributes it to its pack.
- **FR-108** (built in D; added 2026-11-26): A step with role `infra` that closes out the work (tracker close, push, PR) MUST come after the last top-level human gate of the lane; `verify` (V9) MUST fail a lane where it does not. In `micro` the order is `review-impl`, `verify`, then `closeout`.
- **FR-109** (built in D; added 2026-11-26): A declared file set (`parallel_tasks[].files`, step `files`) and a handoff artifact path MUST lie inside the project; `step done` MUST refuse one that does not. A task id MUST match `[A-Za-z0-9._-]{1,64}`, a title MUST be at most 200 characters without control characters; briefs and the workspace card MUST flatten control characters.
- **FR-110** (built in D; added 2026-11-26): The lane host MUST be chosen by rule: the manifest `orchestration.lane_host` when set (it MUST be one of `hosts` and not unsupported), else the first proven host of `hosts` in manifest order, else the first unverified one; none: `step next` refuses with exit 1 before it starts or resumes anything. No host adapter MAY add an approval-bypass flag by default; only the manifest `orchestration.hosts.<host>.extra_args` can, and `verify` MUST WARN about each such flag.
- **FR-111** (built in D; added 2026-11-26): A handoff already present when `step next` opens a run MUST NOT be accepted; it is set aside (`handoff.preexisting.<n>.json`, event `handoff_set_aside`). A rejected gate MUST be recorded (`gate_rejected`, `run_aborted`) and shown in the report.

### Key Entities

- **Lane package**: a workflow definition plus selection metadata; the unit of discovery.
- **Role**: a named capability a step needs (e.g. requirements, design, planning, implement, review, test, security, docs).
- **Agent definition**: a specialist persona declaring the roles it fulfils and its source layer.
- **Role registry**: the resolved map role → agent for a project, with layer provenance.
- **Step card**: the per-step instruction given to the coordinator (FR-012).
- **Brief**: the per-step file given to the agent (FR-013).
- **Handoff**: the bounded summary plus artifact paths an agent returns, including the modules it loaded.
- **Isolation unit**: the platform-specific container for one agent run (isolated agent or separate session).
- **Run record**: the tracked entry for one dispatch — session, step, task id, role, agent, isolation unit, state, result.
- **Instruction module**: a loadable unit of guidance with a one-line description, optionally pointing at deeper reference material.
- **Evidence block**: the structured proof a `fix` handoff carries (FR-052).
- **Code map**: persistent, commit-stamped artifact of symbols, references and module dependencies (FR-057).
- **Map slice**: the task-relevant, budgeted, `approximate` excerpt of the code map referenced from a brief (FR-059).
- **Tool requirement / Tool status / Usage log**: declared need of a tool per lane/role with platforms; result of one check; per-run record of tool calls (FR-066–FR-070).

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Always-loaded coordinator instructions shrink by at least 70% (from ~640 lines today).
- **SC-002**: In a traced run of any lane, the coordinator loads zero guidance belonging to another lane.
- **SC-003**: Adding a lane requires changes in exactly one place (its package); adding an agent for an existing role requires exactly one file.
- **SC-004**: `verify` reports zero mismatches between lane packages and published lane/phase documentation.
- **SC-005**: 100% of agent-executed steps across all shipped lanes resolve to an agent with core agents only.
- **SC-006**: The same implement-step brief completes successfully on at least two first-wave hosts.
- **SC-007**: All five existing lanes run end to end with the same human checkpoints as before.
- **SC-008**: In a traced lane run, the orchestrator performs zero specialist actions and opens zero working-artifact bodies.
- **SC-009**: A fresh orchestrator session resumes an interrupted run using tracked state only, with no re-read of prior agent context.
- **SC-010**: Agent definitions shrink by at least 50% on average, and in a two-pack project an agent loads zero modules of the pack its task does not touch.
- **SC-011**: 100% of dispatches in a run have a matching closed, failed or stale run record.
- **SC-012**: From `report.md` alone, a human names every step that exceeded a budget and which budget it exceeded.
- **SC-013**: 100% of over-budget events appear in both `events.jsonl` and `report.md`.
- **SC-014**: In a `full` lane run, orchestrator est. load at the last step stays under its declared budget, or the run shows a checkpoint-and-continue event.
- **SC-015**: 100% of closed `fix` implement runs in tracked sessions carry a complete evidence block; no `fix` run closes without one.
- **SC-016**: Every shallow-fix signal in a closed run has a recorded justification, or the handoff was refused.
- **SC-017**: No brief contains more map content than its `brief_tokens` budget.
- **SC-018**: From `report.md` alone, a human names every run that worked in degraded code-map mode (no `map`/`query` provider) and every stale slice used.
- **SC-019**: No card is issued with a failed `required` tool (100% in tracked runs).
- **SC-020**: Every degraded or overridden run is visible in `report.md`.
- **SC-021**: Every mandatory rule in this spec maps to a tool or hook enforcement point (`verify` lists them).
- **SC-022**: The same fixture passes the tool check and the hook scenarios on Windows and on macOS.
- **SC-023**: Every third-party skill file matches its recorded hash and has a licence file in every installed copy.
- **SC-024**: Always-loaded text is at or under the cap and is not above the recorded baseline of ~15,600 bytes (plan.md "Skill footprint baseline").
- **SC-025**: An orchestrator session on a fresh install lists zero `run_only` skill descriptions.
- **SC-029** (owner, 2026-11-24): In a fixture where two agents declare an overlapping set of `run_only` skills and modules, each agent folder holds exactly its declared skills and modules with hashes equal to the source, a shared one is in both folders, each agent has its own `modules/INDEX.md`, no `run_only` skill or module is in a host skill directory or a shared folder, and `step next` issues no card with a skill or module path outside the dispatched agent's folder.
- **SC-030** (owner, 2026-11-24): In a fixture, a user skill added with two roles appears only in the folders of the agents serving those roles; a user skill added with all roles appears in every agent folder, including an agent added afterwards and applied; a skill file dropped by hand into an agent folder makes `verify` report it and name `skills add`.
- **SC-026**: A run report shows, per step, the tier used, the refusal count and any escalation.
- **SC-028**: A message naming a repository, path or ticket that does not exist in the workspace produces a wrong-workspace notice, and no tracked file changes until the human confirms.
- **SC-027**: A fixture with two tasks whose declared file sets overlap is never dispatched in parallel.

## Assumptions

- **A1 (verified by spike, 2026-11-13 — see [research.md](research.md))**: The Spec Kit
  engine (0.16.4, macOS) can yield control to the orchestrator at an agent step and resume
  afterwards. Chosen mechanism: a catalog-shipped custom step type `agent` that writes a
  step card and pauses, and completes on resume once a handoff file exists. Gates stay for
  human checkpoints only (a gate cannot be the handover inside fan-out). Consequences
  carried into requirements FR-038–FR-043.
- **A2**: Where this spec and the playbook disagree with lane packages, the lane package wins (consistent with the 009 contract making `pipeline-*` the lane drivers).
- **A3**: Cursor is out of the first wave by operator choice, but remains the manifest template default; changing that default is out of scope.
- **A4 (resolved 2026-11-17 from upstream tags/source)**: Minimum Spec Kit version is
  **0.15.1**; behaviour is verified only on 0.16.4. First appearance per feature: workflow
  engine and control-flow/fan-out step types 0.7.0; custom step types 0.11.0; fan-out
  `max_concurrency` actually parallel 0.12.2; overlays 0.13.2; gate `verdict_input` 0.15.1.
  The current lane packages already use `verdict_input` while declaring `>=0.8.5`, so the
  declared floor is wrong today and is corrected in increment A.
- **A5**: Contract 009 "v1: only `command` / `gate` / fixed `shell`" is superseded by this feature for step types; its safety rules stay.
- **A6**: Task tracking reuses what exists — the `br` task graph (011) for tasks and the session checkpoint store for runs — rather than introducing a third store. Session memory (016) holds knowledge (decisions, facts), not task or run state, and its index is derived from files, so it is not a third state store.
- **A7**: "Like Anthropic does" is read as the Agent Skills pattern: short always-visible descriptions, bodies loaded on demand, references loaded from the body. No dependency on one vendor's runtime is implied; modules are plain files every first-wave host can read.
- **A8**: Whether an isolation unit is an in-host agent or a separate session is decided per host in planning, not per step by the orchestrator.
- **A9 (UNVERIFIED)**: Whether isolated subagents inherit MCP servers differs per host and is not verified; FR-063 is written so that it does not matter for `map`, `structural` and `fallback`.
- **A10**: The `map` tool choice is pending the increment E spike. Tool licences are unverified (Serena reported GPL-3.0; graphify unknown); check before shipping any installer.
- **A11 (UNVERIFIED except Claude Code)**: Hook capabilities per host: Claude Code has session start and pre/post tool-use hooks; other hosts are unverified. For them the host-independent enforcement (FR-068, FR-070) is the baseline and hooks are an addition.
- **A12**: Windows behaviour of hooks and tool probes is unverified until run there (the Spec Kit spike ran on macOS only).
- **A13**: Upstream (mattpocock/skills) keeps publishing tags; if not, the pin is a commit.
- **A14 (UNVERIFIED except Claude Code)**: Whether Copilot and Cursor support a "not model-invocable" marker for skills is unverified. `run_only` placement (FR-085) works regardless of host.
- **A15 (UNVERIFIED)**: Whether Copilot can select a model per subagent run is unverified; FR-092 covers hosts that cannot.

## Out of Scope

- Coordinator composing custom lanes per task.
- Free-form agent selection by description.
- Cost or billing dashboards (006). Size metrics here are estimates used for budgets only.
- Automatic adaptation (budget tuning, lane suggestion from metrics). Metrics are designed as its input.
- Volume of Spec Kit artifacts (future spec 015).
- Changing lane ids, the lane-confirm rule, or tracker conventions (`br` only).
- Building our own indexer.
- Guaranteeing call-graph precision.
- Quality of `semantic` search results (they are leads only, FR-058).
- Session memory (spec 016) and local review (spec 017) internals; 014 defines only their hooks (FR-054, FR-064).
