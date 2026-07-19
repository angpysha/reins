# Feature Specification: Docs & Agents → Spec Kit Canonical

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft

**Input**: User description: "Analyze current docs and agents configuration and move it to spec-kit, create new branch with ai-pipleine-refactor name"

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Single Spec-Driven Source of Truth (Priority: P1)

A pipeline maintainer or coordinator starts a feature and needs to know which artifact
is authoritative for requirements, design, and tasks — without reading five overlapping
docs that say slightly different things.

**Why this priority**: Duplicate phase maps and conflicting “source of truth” wording
cause agents to write the wrong files, skip Spec Kit commands, or contradict
`spec.md` / `plan.md` / `tasks.md`.

**Independent Test**: Pick any phase from intake through planning; the operator can
name one canonical artifact path and one matching Spec Kit command without consulting
more than one authoritative map.

**Acceptance Scenarios**:

1. **Given** a repo with Spec Kit enabled and constitution present, **When** an agent
   runs a phase that has a matching Spec Kit command, **Then** that command is run and
   its artifact is treated as canonical (SDLC docs only supplement).
2. **Given** the phase↔command map is needed, **When** a human or agent looks it up,
   **Then** exactly one authoritative map exists and all docs/agents only link or
   one-line-reference it.
3. **Given** Spec Kit is unavailable, **When** work continues, **Then** agents state
   SPEC-KIT DEGRADED, use session SDLC supplements, and keep the same gates.

---

### User Story 2 - Agents Reference Spec Kit Instead of Re-Stating It (Priority: P1)

A specialist agent (BA, architect, team lead, developer, tester, etc.) is invoked for
its phase and must follow Spec Kit without carrying a full copy of the command table
and golden rule in every persona file.

**Why this priority**: Ten agent files currently triplicate Spec Kit guidance; drift
is inevitable and already visible in DoR lane tags and briefing paths.

**Independent Test**: Open any specialist agent brief; Spec Kit duty is a short
pointer to the single map / skill, not a second full playbook.

**Acceptance Scenarios**:

1. **Given** any specialist agent persona, **When** Spec Kit obligations are listed,
   **Then** they name the phase command(s) and point to the canonical map — they do
   not redefine constitution principles at length.
2. **Given** grill-with-docs or BA grilling resolves a decision, **When** the decision
   is recorded, **Then** it is written through Spec Kit clarify/specify/plan paths;
   CONTEXT/ADR remain supplements only.
3. **Given** hub-and-spoke routing, **When** specialists work, **Then** personas,
   lanes, checkpoints, and gates remain pipeline-owned supplements — not moved into
   Spec Kit feature templates.

---

### User Story 3 - Docs Become Navigation, Not Competing Specs (Priority: P2)

A new contributor reads `docs/agent-workflow.md` and reference specs to learn how to
run the pipeline. They must not encounter contradictory artifact paths or a second
“canonical” requirements model that ignores Spec Kit.

**Why this priority**: Human onboarding docs still help, but stale proposal language
and session-vs-publish path confusion undermine Spec Kit adoption.

**Independent Test**: Walk install → adapt → “Run SDLC for: …” using docs alone;
every requirements/design/tasks pointer lands on Spec Kit (or explicitly marks
session supplements and publish destinations).

**Acceptance Scenarios**:

1. **Given** top-level workflow and install docs, **When** a reader follows links for
   feature artifacts, **Then** they land on Spec Kit paths (`specs/…`, constitution)
   with SDLC docs described as supplements/publish outputs.
2. **Given** historical or proposal docs that predate Spec Kit, **When** a reader
   opens them, **Then** they are clearly marked historical/archive or updated so they
   do not contradict the Spec Kit backbone.
3. **Given** lane guidance (including Fast), **When** Spec Kit steps for that lane
   are described, **Then** one authoritative minimum command chain is stated and
   docs/agents match it.

---

### User Story 4 - Ready/Done Checks Match Spec Kit Reality (Priority: P2)

A team lead or developer checks Definition of Ready / Done before Phase 7 or closeout.
Checks must match constitution (all lanes, session-first working files, stack-agnostic
core) so gates and humans review the same criteria.

**Why this priority**: Current DoR misses micro/spike tags; DoD leaks stack-specific
checks into core; globs still point only at published `docs/sdlc/` paths.

**Independent Test**: For a session-first feature on any of the five lanes, DoR/DoD
checklists accept valid work without requiring stack-specific core rules or
publish-path-only files before Phase 9.

**Acceptance Scenarios**:

1. **Given** work tagged with any lane (`full|fast|short|micro|spike`), **When** DoR
   is evaluated, **Then** the lane tag is accepted if other DoR items hold.
2. **Given** working SDLC supplements live in the session folder, **When** DoR/DoD
   path checks run before publish, **Then** session paths are valid (publish to
   `docs/sdlc/` remains a Phase 9 concern).
3. **Given** a non-.NET host project, **When** DoD is evaluated, **Then** core DoD
   does not require stack-specific formatters owned by packs.

---

### Edge Cases

- Spec Kit enabled in the manifest but `specify` CLI / `.specify/` missing →
  SPEC-KIT DEGRADED with same gates; docs must not claim “always write only to
  `docs/sdlc/`” as if Spec Kit never existed.
- Re-adapt / catalog refresh must not wipe Spec Kit feature dirs or constitution.
- Multi-host projection (Cursor/Claude/manual): Spec Kit host commands and pipeline
  agent projections remain separate install steps; docs must not merge them into one
  confusing bootstrap.
- Parallel tasks / multiple specialists: still one Spec Kit feature directory per
  branch; supplements stay under the shared session.
- Pack overlays that mention Spec Kit must not fork a second command map.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The project MUST maintain exactly one authoritative phase↔Spec Kit
  command map; all agents, rules, skills, and docs MUST reference it rather than
  restate a divergent copy.
- **FR-002**: Feature requirements, design intent, and task breakdown MUST be
  authored and updated via Spec Kit artifacts (`spec.md`, `plan.md`, `tasks.md`)
  when Spec Kit is enabled.
- **FR-003**: SDLC documents (REQ/SDD/TDD/TEST, ADRs, API contracts) MUST remain
  allowed as supplements and MUST NOT contradict Spec Kit artifacts.
- **FR-004**: Agent personas MUST keep pipeline-owned duties (lanes, hub-and-spoke,
  checkpoints, gates, Phase 7 steps, pack awareness) and MUST reduce Spec Kit
  prose to phase-specific command pointers plus the degraded-mode rule.
- **FR-005**: Human-facing workflow and install documentation MUST present Spec Kit
  as the SDD backbone and MUST distinguish session working paths from published
  `docs/sdlc/` naming patterns.
- **FR-006**: Definition of Ready MUST accept all five lane tags and MUST align with
  constitution DoR items (acceptance criteria, edge cases, feasible file map, no
  blocking open questions, infra impact when applicable).
- **FR-007**: Definition of Done / closeout checks in core MUST be stack-agnostic;
  stack-specific format or style gates MUST live in packs.
- **FR-008**: Ready/Done and briefing guidance MUST treat session artifact locations
  as valid before Phase 9 publish.
- **FR-009**: Fast lane MUST have one documented minimum Spec Kit command chain that
  matches skipped vs retained phases (no doc claiming a full clarify→plan chain while
  also skipping those phases without explanation).
- **FR-010**: Historical proposal/review documents that contradict Spec Kit or
  session-first layout MUST be marked historical or corrected.
- **FR-011**: Orchestrator and docs wording MUST separate “ops source of truth”
  (manifest, gates, checkpoints, lanes) from “SDD source of truth” (Spec Kit
  artifacts + constitution).
- **FR-012**: Security and secrets discipline MUST continue to forbid secrets in
  Spec Kit and SDLC artifacts (constitution already requires this).

### Key Entities

- **Constitution**: Long-lived project principles and governance under Spec Kit
  memory; seeds DoR/secrets/human-review expectations.
- **Feature Spec Bundle**: Per-feature Spec Kit directory with `spec.md`, and later
  `plan.md` / `tasks.md` / checklists.
- **Phase Command Map**: Single authoritative mapping from pipeline phase to Spec
  Kit command and canonical artifact.
- **Agent Persona**: Specialist brief projected to hosts; references the map; owns
  non-Spec-Kit pipeline behavior.
- **SDLC Supplement**: Session or published REQ/SDD/TDD/TEST/ADR/contract that
  elaborates Spec Kit without replacing it.
- **Lane**: Process intensity selector (spike/micro/short/fast/full) that trims
  phases and Spec Kit depth but not human-review or gate authority.
- **Manifest Contract**: Project install/runtime config including Spec Kit enablement,
  gates, tracker, publish artifact naming, and packs.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: A reviewer can locate the authoritative phase↔Spec Kit map in one
  place; at least 90% of former full-table copies in agents/docs are reduced to
  links or one-line references.
- **SC-002**: Spot-check of all specialist agent personas shows zero contradictory
  Spec Kit command assignments for the same phase.
- **SC-003**: DoR accepts all five lane tags; a micro or spike sample passes the
  lane-tag item that previously failed.
- **SC-004**: A non-pack-specific project can satisfy core DoD without
  stack-specific formatter requirements from core rules.
- **SC-005**: New-contributor walkthrough (install → adapt → start feature) reaches
  Spec Kit constitution + feature spec paths without hitting an unmarked
  contradictory “write requirements only under docs/sdlc” instruction in primary
  workflow docs.
- **SC-006**: Fast lane documentation states one minimum Spec Kit chain; Fast-lane
  agent briefs match that chain.
- **SC-007**: After migration, `/speckit.analyze`-style consistency review of this
  feature’s own artifacts reports no unresolved contradictions between constitution,
  primary workflow docs, and agent Spec Kit pointers (for in-scope files).

## Assumptions

- Branch name `ai-pipleine-refactor` is intentional (user-provided) and independent
  of the Spec Kit feature directory name `001-docs-agents-speckit`.
- Constitution v1.0.0 already encodes Spec-Driven, human review, manifest/packs,
  hub-and-spoke, cheapest lane, DoR, and secrets — this feature consolidates
  references and fixes drift; it does not replace those principles.
- Agent personas, packs, checkpoints, gate scripts, and beads remain outside Spec
  Kit templates; they are not migrated *into* `spec.md` as product features of
  host apps — this repo *is* the pipeline product.
- Fast lane default minimum chain: keep Spec Kit `specify` (light) + `tasks` +
  `implement` + `analyze`/`converge` as needed; skip full `clarify`/`plan` when
  phases 2–5 are skipped, unless the human expands the lane.
- Published artifact naming in the manifest (`docs/sdlc/…`) remains the Phase 9
  publish contract; session-first working copies stay under `_code_agent/`.
- Archiving historical docs is preferred over deleting them when they still have
  review archaeology value.
- No change to `agentic-tool` install mechanics is required for MVP beyond doc/
  persona/rule alignment; tooling changes are out of scope unless a pointer cannot
  be fixed in content alone.
