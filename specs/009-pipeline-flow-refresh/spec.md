# Feature Specification: Pipeline Flow Refresh

**Feature Branch**: `009-pipeline-flow-refresh`

**Created**: 2026-08-06

**Status**: Draft

**Depends on**: [`../007-basic-session-ui/spec.md`](../007-basic-session-ui/spec.md)
(session dashboard capabilities already delivered as a local script — this feature
promotes them to a first-class pipeline-tool command)

**Related**: [`../008-install-wizard/spec.md`](../008-install-wizard/spec.md)
(install/adapt UX), [`../003-agentic-tool/spec.md`](../003-agentic-tool/spec.md)
(tool surface), code-search / adapt docs

**Input**: Analyze the current bootstrap and SDLC flow; propose improvements; remove
legacy-discovery from the discovery chain; elevate the session dashboard to pipeline-tool
level; define a catalog-refresh process that does **not** overwrite skills the human
added by hand. Dashboard becomes a **multi-workspace hub**: any workspace can be
registered (auto on install/refresh of unsupported older setups); one place shows
path, skills, stack, constitution, and other core project info with drill-down.
Migrate SDLC **lanes** onto **separate Spec Kit workflows** (phase skeleton with
gates) for tighter control when multi-agent chat loses context. Ensure Spec Kit is
**initialized and verified present** wherever the pipeline expects it.

## Current flow (analysis baseline)

### Bootstrap today

1. Install pipeline tool into a target repo (minimal scaffold + stub manifest).
2. Adapt: project intake (greenfield) → code search (semantic MCP → **legacy-discovery** →
   default file tools) → stack recommendation → **human confirm**.
3. Apply catalog assets into `.agents/` → sync host projections → verify.
4. Spec Kit init / constitution when enabled.

### Daily SDLC today

1. Preflight: ready manifest → session bound → lane confirmed by human.
2. Spec Kit phases by lane (spike / micro / short / fast / full).
3. Hub-and-spoke specialists; gates + mandatory human review.
4. Session state under `_code_agent/`; optional local session UI via a **standalone
   script**, not a pipeline-tool command.
5. Catalog refresh after tool upgrade: apply + sync + verify — **apply replaces
   catalog skill trees wholesale**, with no documented preserve path for hand-added
   skills.

### Problems this feature addresses

| Pain | Impact |
|------|--------|
| legacy-discovery is a second discovery path few operators keep fresh | Extra install/docs surface, stale graphs, confusing “DEGRADED” rules |
| Session dashboard lives outside the tool CLI and is single-repo only | Operators cannot see all pipeline workspaces, skills, stack, or constitution in one place |
| No automatic workspace registration on install/refresh | New or upgraded repos stay invisible until someone remembers to open a local script |
| Catalog refresh overwrites `.agents/skills/` trees from the package | Hand-added skills and local edits to catalog skills can be lost silently |
| Docs still describe mcp-codebase-search → legacy-discovery while install already pushes **codesearch** | Conflicting mental models for discovery |
| Lanes are soft checklists in coordinator chat | Multi-agent runs lose phase/context; no durable Spec Kit workflow run to resume |
| Spec Kit init/presence is easy to skip or assume | Workspaces reach “ready” or SDLC start without `.specify/` / `specify` CLI |

### Proposed direction (summary)

- **Simplify discovery**: semantic code-search MCP (codesearch / configured primary) →
  default file tools. **Remove legacy-discovery** from adapt, code-search skill, manifests,
  verify messaging, and operator docs.
- **Toolize the dashboard as a multi-workspace hub**: first-class pipeline-tool
  command; home screen lists registered workspaces with core project summary; drill
  into project detail and that workspace’s sessions (007 capabilities retained inside
  a workspace).
- **Auto-register workspaces** on init of a new pipeline repo and when refreshing an
  older repo that lacked dashboard support.
- **Safe catalog refresh**: refresh must update package-owned assets while **preserving
  hand-added skills** and making collisions visible instead of silent overwrite.
- **Clarify refresh vs re-adapt**: tool bump → safe refresh; stack/pack change →
  adapt `--update` (unchanged intent).
- **Lane workflows**: one Spec Kit workflow package per lane (`pipeline-spike` …
  `pipeline-full`) as the durable phase skeleton (commands + human gates + fixed
  verify shells); coordinator keeps hub-and-spoke agents and session bind; Spec Kit
  workflow run state pairs with `_code_agent/` via a twin id.
- **Spec Kit readiness**: install/adapt/verify (and dashboard status) MUST detect
  whether Spec Kit is installed and initialized, and initialize or guide fix when
  missing (when Spec Kit is enabled for the workspace).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Discover Code Without legacy-discovery (Priority: P1)

An operator or agent explores a repo using the documented discovery order. legacy-discovery is
not required, recommended, or referenced as a fallback. If the semantic MCP is missing,
the workflow states degraded mode and uses default file tools only.

**Why this priority**: Removes a brittle dependency and aligns docs with what install
already prepares (codesearch).

**Independent Test**: With no `legacy-discovery-out/` and no legacy-discovery CLI, adapt and
code-search guidance still complete using MCP or default tools; no step instructs
running legacy-discovery.

**Acceptance Scenarios**:

1. **Given** a repo with semantic code-search MCP configured, **When** an agent follows
   code-search priority, **Then** it uses the MCP first and never invokes legacy-discovery.
2. **Given** MCP is unavailable, **When** discovery runs, **Then** the agent states
   degraded mode and uses default file tools — not legacy-discovery.
3. **Given** operator docs and adapt checklists after this feature, **When** a reader
   searches for legacy-discovery as a required/fallback step, **Then** they find only
   historical/archive notes or explicit “removed” callouts — not live instructions.
4. **Given** a fresh or refreshed manifest, **When** inspected, **Then** it does not
   require a legacy-discovery output path for readiness.

---

### User Story 2 - Multi-Workspace Dashboard Hub (Priority: P1)

An operator opens one pipeline-tool dashboard and sees **all registered workspaces**
first. Each entry shows core project info (at least path, skills summary, stack, and
constitution/status). Selecting a workspace opens project detail and that workspace’s
sessions (checkpoints, lane, Spec Kit binding, agent handoff).

**Why this priority**: Operator asked for a single hub across any workspace, not only
per-repo session browsing.

**Independent Test**: With ≥2 registered workspaces (one with sessions), open the
dashboard; both appear on the home list; drill-in shows project summary and sessions
for the chosen workspace.

**Acceptance Scenarios**:

1. **Given** two or more registered workspaces, **When** the operator opens the
   dashboard, **Then** the home screen lists those workspaces (not a flat cross-repo
   session list as the primary view).
2. **Given** a workspace with pipeline metadata, **When** it appears in the **home
   list**, **Then** the operator sees at minimum: path, workspace name/status, skills
   summary, stack, and constitution/status without opening raw files.
3. **Given** the operator opens **workspace detail**, **When** detail loads, **Then**
   they additionally see agents summary, packs, host, tracker, last session activity
   indicator (when known), short PROJECT vision when available, Spec Kit readiness,
   and active/latest lane workflow run (id, status, step) with resume/gate when
   applicable.
4. **Given** a selected workspace with sessions under `_code_agent/`, **When** the
   operator opens sessions/detail, **Then** capabilities match `007-basic-session-ui`
   for that workspace (soft-fail, redaction, file-backed).
5. **Given** epic 006 token data is absent, **When** session detail opens, **Then**
   optional “usage unavailable” placeholders still apply (parity with 007).
6. **Given** the previous standalone script entry point still exists temporarily,
   **When** used, **Then** it redirects/deprecates toward the multi-workspace tool
   command or clearly states limited single-repo mode.

---

### User Story 2b - Auto-Register Workspace on Init / Refresh (Priority: P1)

When a new workspace is initialized with the pipeline, or an older workspace without
dashboard support is refreshed/upgraded, that workspace is **automatically added** to
the dashboard registry so it appears in the hub without a separate manual step.

**Why this priority**: Operator requirement — new and upgraded repos must show up in
the one dashboard automatically.

**Independent Test**: Install (or refresh) a repo that was not registered; open
dashboard; workspace appears with path and available summary fields.

**Acceptance Scenarios**:

1. **Given** a new repo receiving pipeline init/install, **When** init completes
   successfully, **Then** the workspace is registered in the dashboard hub.
2. **Given** an older pipeline repo that was never registered, **When** catalog
   refresh / upgrade that adds dashboard support runs successfully, **Then** the
   workspace is registered automatically.
3. **Given** a workspace already registered, **When** init/refresh runs again,
   **Then** registration is idempotent (no duplicate entries; summary may update).

---

### User Story 2c - Manually Add Any Local Workspace (Priority: P1)

An operator can add any local folder path to the machine-global registry from the
dashboard (or tool command). If the folder is not yet a pipeline workspace, it still
appears with an explicit **unmanaged / needs install** status instead of being rejected.

**Why this priority**: Operator wants any workspace addable to the one hub, not only
auto-registered pipeline repos.

**Independent Test**: Manually register a plain folder and a pipeline repo; both
appear; plain folder shows unmanaged status; pipeline repo shows summary fields.

**Acceptance Scenarios**:

1. **Given** the dashboard hub, **When** the operator adds an arbitrary local path,
   **Then** it appears in the registry (idempotent if already registered).
2. **Given** a path with no pipeline manifest / scaffold, **When** registered,
   **Then** the row shows unmanaged / needs install and does not crash on missing
   skills/stack/constitution.
3. **Given** a path that is already a pipeline workspace, **When** registered,
   **Then** summary fields populate from available project metadata.

---

### User Story 3 - Refresh Catalog Without Losing Hand-Added Skills (Priority: P1)

After upgrading the pipeline tool, an operator refreshes catalog assets in a target
repo. Skills they added by hand remain intact. Package-owned skills receive updates.
If a new package skill would collide with a hand-added skill of the same name, the
tool refuses silent overwrite and reports a clear conflict.

**Why this priority**: Explicit user requirement — hand-added skills must survive
refresh.

**Independent Test**: Add a skill directory that is not part of the catalog; run
refresh; skill content unchanged. Update a catalog skill in the package; refresh;
catalog skill updates. Create a name collision; refresh fails or skips with a
reported conflict unless the operator explicitly forces with acknowledgment.

**Acceptance Scenarios**:

1. **Given** a hand-added skill under the target’s skills area that is **not** in the
   package catalog, **When** catalog refresh runs, **Then** that skill’s files are
   unchanged and still projected on the next host sync.
2. **Given** a package-owned skill present in both catalog and target, **When** refresh
   runs, **Then** the target receives the newer package version of that skill.
3. **Given** a hand-added skill whose name matches a package skill the refresh would
   install, **When** refresh runs without an explicit force/acknowledge flag, **Then**
   the hand-added skill is **not** overwritten and the operator sees a named conflict
   report.
4. **Given** refresh completed, **When** verify runs, **Then** it reports success for
   package assets and does not treat preserved hand-added skills as errors.
5. **Given** operator docs, **When** reading “how to update after tool upgrade”,
   **Then** the safe-refresh steps are distinct from “re-adapt when stack changed”,
   and they state the preserve rules in plain language.

---

### User Story 4 - Clearer Refresh vs Re-Adapt Guidance (Priority: P2)

An operator knows whether to run safe catalog refresh or re-adapt after a change.

**Why this priority**: Prevents unnecessary adapt churn and accidental loss of local
customization.

**Independent Test**: Docs/checklists answer “tool version bump” vs “new stack/pack”
with different next commands.

**Acceptance Scenarios**:

1. **Given** only the pipeline tool version changed, **When** the operator follows
   update docs, **Then** they are directed to safe catalog refresh + sync + verify —
   not a full re-adapt.
2. **Given** packs, agents, or PROJECT.md stack intent changed, **When** the operator
   follows update docs, **Then** they are directed to adapt `--update` (human confirm)
   then apply/sync/verify.
3. **Given** manifest `catalog_version` lags the installed tool, **When** verify runs,
   **Then** the warning points at safe refresh (not “delete skills and reinstall”).

---

### User Story 5 - Run Lanes as Separate Spec Kit Workflows (Priority: P1)

After the human confirms a lane, SDLC phases run as a **dedicated Spec Kit workflow**
for that lane (not only an in-chat coordinator checklist). The workflow pauses at
human gates and can be resumed; run progress is durable so multi-agent context loss
does not erase “which phase we are in.”

**Why this priority**: Operator wants tighter control; chat-only multi-agent
orchestration sometimes loses the thread.

**Independent Test**: Confirm `short` (or equivalent); start the matching lane
workflow; pause at a review gate; resume with approve; observe phase advance without
re-explaining the lane in chat.

**Acceptance Scenarios**:

1. **Given** human confirmed lane id `spike|micro|short|fast|full`, **When** SDLC
   phase work starts, **Then** the system runs the matching **separate** Spec Kit
   workflow package for that lane (not the generic upstream-only Full SDD as the sole
   lane definition).
2. **Given** a lane workflow hits a human review gate, **When** the operator resumes
   with an explicit approve/reject, **Then** the run continues or aborts per gate
   rules and the prior steps remain recorded in workflow run state.
3. **Given** a session under `_code_agent/`, **When** a lane workflow run starts,
   **Then** session state records a twin link to the Spec Kit workflow run id (and
   the reverse is discoverable for operators).
4. **Given** coordinator/hub-and-spoke agents, **When** a lane workflow is active,
   **Then** agents still route through the coordinator; the workflow does not replace
   hub-and-spoke or invent peer agent calls; Spec Kit phases present as workflow
   `command` steps are **not** re-run via a second specialist dispatch.
5. **Given** the human has confirmed a lane, **When** SDLC continues, **Then** the
   coordinator **starts** the matching Spec Kit lane workflow (does not rely on a
   chat-only phase checklist as the source of phase progress); gates MAY be resumed
   from chat guidance **or** dashboard/CLI resume.
6. **Given** any of the five lanes, **When** this feature is released, **Then** each
   lane has a shipped workflow package and none falls back to checklist-as-authority.
7. **Given** docs and orchestrator guidance after this feature, **When** describing
   lanes, **Then** they treat per-lane Spec Kit workflows as the phase skeleton and
   no longer forbid companion lane workflow packages.

---

### User Story 6 - Spec Kit Installed and Initialized (Priority: P1)

Wherever the pipeline expects Spec Kit, the operator (or automated install/verify/
dashboard path) can tell whether Spec Kit is **installed** (CLI available) and
**initialized** in the workspace (`.specify/` / Spec Kit project present). Missing
pieces are initialized when safe/possible, or reported with clear next steps—not
silently assumed.

**Why this priority**: Lane workflows and Spec-Driven phases fail confusingly when
Spec Kit was never installed or init was skipped.

**Independent Test**: On a folder without Spec Kit init, run install/verify or open
dashboard detail; see explicit Spec Kit missing/not initialized status; after
successful init path, status becomes present.

**Acceptance Scenarios**:

1. **Given** Spec Kit is enabled for the workspace (or pipeline default requires it),
   **When** install or adapt completes, **Then** Spec Kit is initialized in that
   workspace when missing, or the operator gets an explicit actionable failure if
   init cannot run.
2. **Given** the Spec Kit CLI is not available on the machine, **When** verify or
   preflight runs, **Then** the operator sees a clear “Spec Kit not installed”
   finding with install guidance (not a generic opaque error).
3. **Given** the CLI exists but the workspace has no Spec Kit project layout,
   **When** verify / dashboard project detail / SDLC preflight runs, **Then** status
   shows “not initialized” and offers or documents init—not “ready for lane
   workflows.”
4. **Given** Spec Kit is installed and initialized, **When** dashboard detail or
   verify runs, **Then** Spec Kit readiness is visible as OK (and lane workflows may
   proceed when other preflight gates pass).
5. **Given** Spec Kit is intentionally disabled in manifest (if that mode exists),
   **When** checks run, **Then** they report degraded/disabled explicitly rather than
   attempting init.

### Edge Cases

- Hand-added skill that **edits** a package skill in place (same name, local edits):
  treated as collision/protected unless the operator explicitly opts into overwriting
  that skill — default is preserve-and-warn, not silent clobber.
- Pack overlays that ship skills: still “package-owned”; refresh may update them;
  hand-added skills outside pack/catalog ownership stay preserved.
- Host projection (`.cursor/skills/`, etc.): sync must not delete preserved hand-added
  projections that correspond to preserved `.agents/` skills; package projections
  update normally.
- Empty skills folder / first apply on fresh adapt: unchanged — catalog skills install
  as today.
- Offline dashboard use: core workspace list and session list/detail remain
  file-backed / local (no required cloud).
- Secrets in session or project files: dashboard redacts or refuses to render
  secret-looking values (parity with 007).
- Registered path missing or moved: workspace row fails soft with clear “path
  unavailable” state; other workspaces still list.
- Partial metadata (no constitution yet, needs_adapt): show explicit “not set” /
  status rather than hiding the workspace.
- Registry is machine-global: opening the dashboard from any cwd still uses the same
  operator registry.
- Manually registered non-pipeline folder: listed with unmanaged / needs install;
  missing skills/stack/constitution show as “not set”, not as hard errors.
- Workspace moved/deleted after registration: refresh marks entry as path unavailable;
  operator can remove stale entries manually (bulk prune may be a later follow-up).
- Lane workflow paused overnight: resume from Spec Kit run id still works; session twin
  remains valid.
- Lane workflow **fails** mid-step (not a gate reject): run stays failed; coordinator
  surfaces step + error; operator fixes cause and resumes the **same** run; starting a
  new run for the same session requires explicit human restart (no auto-restart, no
  checklist fallback).
- Human requests a **different lane** while a workflow run is active: not allowed
  mid-run; must finish, abort, or explicitly restart the current run, then confirm the
  new lane and start a new workflow.
- Spec Kit CLI missing but `.specify/` leftovers exist: report both “CLI missing” and
  “layout present/partial” distinctly.
- Upstream bundled Full SDD workflow (`speckit`) remains available; lane packages are
  companions — do not delete upstream by default.
- Shell steps inside lane workflows MUST use fixed commands only (no interpolating
  agent output into shell) per Spec Kit workflow safety guidance.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Code discovery MUST use this priority: (1) configured semantic
  code-search MCP, (2) default file tools. legacy-discovery MUST NOT appear as a required or
  fallback discovery step in live skills, adapt flow, verify messaging, or operator
  docs.
- **FR-002**: Manifest and adapt records MUST NOT require legacy-discovery output for a
  successful ready state. Existing legacy-discovery fields MAY be ignored or removed on next
  refresh without breaking readiness.
- **FR-003**: The pipeline tool MUST expose a first-class **dashboard** command
  whose **primary view is a multi-workspace hub** (registered workspaces), with
  drill-down to project summary and per-workspace session list/detail per
  `007-basic-session-ui` (soft-fail, redaction, local/file-backed).
- **FR-003a**: Workspace **home list** entries MUST surface at least: absolute path,
  workspace name/status, skills summary, stack, and constitution/status (or explicit
  “not set”). Workspace **detail** MUST additionally surface agents summary, packs,
  host, tracker, last session activity (when available), and short PROJECT vision
  when available.
- **FR-003b**: Pipeline init/install of a new workspace MUST automatically register
  that workspace in the dashboard hub (idempotent).
- **FR-003c**: Catalog refresh / upgrade of a workspace that lacked dashboard
  registration MUST automatically register it (idempotent).
- **FR-003d**: The workspace registry MUST be **machine-global** (one registry per
  operator machine/user profile), not stored only inside a single repo. The
  dashboard MUST read this global registry as its source of registered workspaces.
  The registry MUST be **file-backed** under the operator’s user profile (JSON or
  embedded local store at plan time); no network or cloud service required.
- **FR-003e**: Operators MUST be able to manually register any local folder path into
  the machine-global registry. Paths without pipeline scaffold MUST appear with an
  explicit unmanaged / needs-install status rather than being rejected.
- **FR-003f**: The registry MUST store **path and minimal non-sensitive hints only**;
  skills summary, stack, constitution/status, agents, packs, tracker, and PROJECT
  vision MUST be read from the workspace on dashboard open or explicit refresh so
  summaries stay current.
- **FR-004**: Install next-steps, tool help, and verify (or equivalent operator
  guidance) MUST mention the multi-workspace dashboard command.
- **FR-005**: Catalog refresh (apply / dedicated upgrade path — exact command name at
  plan time) MUST update package-owned agents, skills, rules, and scripts from the
  installed catalog.
- **FR-006**: Catalog refresh MUST preserve skill trees that are **not** owned by the
  package catalog (hand-added skills). Preservation is the default; no silent delete.
- **FR-007**: When a hand-added skill name collides with a package-owned skill that
  refresh would write, the tool MUST NOT overwrite the hand-added skill unless the
  operator passes an explicit force/acknowledge option; the tool MUST report the
  conflicting names.
- **FR-008**: Operator documentation MUST separate **safe catalog refresh** (tool
  bump) from **re-adapt** (stack/pack/PROJECT.md change).
- **FR-009**: Host sync MUST continue to project preserved hand-added skills so they
  remain available in the active agent host after refresh.
- **FR-010**: After legacy-discovery removal, degraded-mode messaging MUST refer only to
  missing semantic MCP (and then default tools) — not to missing legacy-discovery.
- **FR-011**: The standalone session-UI script MAY remain as a thin wrapper or
  deprecation shim for one release; it MUST NOT be the only documented entry point.
- **FR-012**: The pipeline MUST ship **separate Spec Kit workflow packages** for lanes
  `spike`, `micro`, `short`, `fast`, and `full` (distinct workflow ids such as
  `pipeline-spike` … `pipeline-full`). After human lane confirm, phase execution MUST
  use the matching package as the durable phase skeleton. All five packages MUST ship
  together (big-bang cutover); a chat-only phase checklist MUST NOT remain an
  authoritative alternate driver for any lane.
- **FR-013**: Each lane workflow MUST encode the Spec Kit commands and human review
  gates appropriate to that lane (lighter lanes omit heavier phases; spike MUST NOT
  run implement). Fixed verify/checkpoint shell steps MAY be included; they MUST NOT
  interpolate untrusted agent output into shell commands.
- **FR-014**: Session state MUST record a twin binding between `_code_agent/` session
  and the active Spec Kit workflow run id when a lane workflow is started.
- **FR-015**: Hub-and-spoke agent routing and human lane **proposal/confirm** remain
  mandatory outside the workflow YAML; workflows MUST NOT silently pick a lane or
  allow specialist peer calls. After confirm, the coordinator MUST start the matching
  lane workflow; gate resume MUST work from chat guidance and from dashboard/CLI.
- **FR-015a**: When a lane workflow run fails mid-step, the system MUST keep that run
  (status failed), surface the failing step and error, and support resume of the **same**
  run after the operator fixes the cause. A new workflow run for the same session MUST
  require explicit human restart — no auto-restart and no checklist fallback.
- **FR-015c**: Lane workflows in v1 MUST use Spec Kit `command`, `gate`, and fixed
  `shell` steps only (no persona `prompt` steps). Hub-and-spoke specialist dispatch
  remains the coordinator’s responsibility around that skeleton.
- **FR-015d**: For any Spec Kit phase encoded as a workflow `command` step, that step
  MUST be the **sole** runner of that `/speckit.*` command. The coordinator MUST NOT
  separately dispatch a specialist to execute the same command again. Specialists MAY
  still be used for work outside those commands (e.g. security sign-off, PR, tracker)
  and for helping the human at gates.
- **FR-016**: When Spec Kit is required/enabled for a workspace, install and adapt
  MUST **initialize** Spec Kit in that workspace if it is not already initialized,
  or fail with an explicit actionable error.
- **FR-017**: Verify and SDLC preflight MUST check that the Spec Kit **CLI is
  installed** and that the workspace is **initialized**; failures MUST be named
  distinctly (CLI missing vs not initialized vs degraded/disabled).
- **FR-018**: Dashboard workspace detail MUST surface Spec Kit readiness
  (CLI / initialized / degraded) alongside other project summary fields when
  evaluable.
- **FR-018a**: Dashboard workspace detail MUST show the active or latest lane
  workflow run (run id, status, current step when known) and MUST support resume /
  gate actions from the hub when a run is paused or failed. Session views SHOULD
  link to the twin workflow run.
- **FR-019**: Operator and orchestrator docs MUST describe per-lane Spec Kit
  workflows as the supported phase skeleton and retire the “do not invent companion
  lane workflow YAML” guidance.

### Key Entities

- **Package-owned asset**: Skill, agent, rule, or script shipped in the pipeline
  catalog (including pack overlays applied from the catalog).
- **Hand-added skill**: Skill present in the target repo’s skills area that is not
  package-owned (added or maintained by the human outside the catalog).
- **Catalog refresh**: Operation that brings package-owned assets in a target repo up
  to the installed tool version without requiring full re-adapt.
- **Skill ownership conflict**: Same skill name claimed by both hand-added content and
  a package-owned asset during refresh.
- **Workspace registry**: Machine-global **file-backed** list of registered workspaces
  for the operator (one registry per machine/user; path + minimal hints; JSON or
  embedded local store chosen at plan).
- **Workspace registry entry**: Registered project known to the dashboard (absolute
  path + optional non-sensitive hints; list-level fields resolve live from the
  workspace on open/refresh).
- **Workspace detail**: Extended view per workspace (agents, packs, host, tracker,
  last session activity, PROJECT vision, Spec Kit readiness, lane workflow run
  status/resume, plus session drill-down).
- **Dashboard (multi-workspace hub)**: Local UI whose home lists registry entries;
  drill-down shows project detail (including workflow run controls) and that
  workspace’s `_code_agent/` sessions.
- **Discovery priority**: Ordered sources agents use before claiming code structure
  (MCP → default tools).
- **Lane workflow package**: Spec Kit workflow definition for one SDLC lane
  (`pipeline-spike` … `pipeline-full`) — commands, gates, optional fixed shells.
- **Workflow run**: Durable Spec Kit run under the workspace’s Spec Kit workflows
  runs area; resumable at gates.
- **Session–run twin**: Link between `_code_agent/` session and Spec Kit workflow
  run id.
- **Spec Kit readiness**: Whether the Spec Kit CLI is available and whether the
  workspace has been initialized for Spec-Driven commands/workflows.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: An operator can complete adapt and day-to-day code discovery with zero
  legacy-discovery install or `legacy-discovery-out/` directory.
- **SC-002a**: After registering workspaces from two different directory trees, opening
  the dashboard from either tree (or with no cwd) still shows the same machine-global
  hub list.
- **SC-002b**: An operator can manually add a non-pipeline folder and see it on the hub
  with unmanaged / needs-install status within one add action.
- **SC-002c**: Hub list shows path, skills, stack, and constitution/status for a
  managed pipeline workspace; detail adds agents/packs/host/tracker and PROJECT
  vision without leaving the tool UI.
- **SC-003**: In a test repo with one hand-added skill and one outdated package skill,
  a single catalog refresh updates the package skill and leaves the hand-added skill
  byte-identical (or content-identical) to before.
- **SC-004**: In a deliberate name-collision fixture, refresh without force does not
  overwrite the hand-added skill and surfaces the conflict name in the command
  output 100% of the time in repeated runs.
- **SC-005**: After docs update, a new operator can answer “tool bump vs stack change”
  correctly from the install/update page without asking the team (spot-check with two
  readers or a short quiz).
- **SC-006**: Live references that instruct operators to run legacy-discovery as part of
  adapt/code-search drop to zero in canonical docs and skills (archive/historical
  notes excepted).
- **SC-007**: For a confirmed `short` (or `micro`) lane, an operator can pause at a
  workflow review gate and resume successfully using only the workflow run id /
  documented resume path, without re-stating the full phase checklist in chat.
- **SC-008**: On a workspace with Spec Kit enabled but not initialized, verify or
  dashboard detail reports “not initialized” (or equivalent) in 100% of fixture
  runs; after successful init, the same check reports OK.
- **SC-009**: When the Spec Kit CLI is absent, preflight/verify names “CLI not
  installed” distinctly from “not initialized” in fixture runs.
- **SC-010**: From workspace detail, an operator can see a paused lane workflow run’s
  status/step and complete a gate resume without leaving the dashboard hub.

## Assumptions

- Semantic primary remains the codesearch MCP the install path already prepares;
  older mcp-codebase-search may remain documented as an alternate MCP if still
  configured, but legacy-discovery is fully removed from the live chain.
- “Elevate dashboard to tool level” means a first-class pipeline-tool **multi-workspace
  hub**; 007 session capabilities remain inside a selected workspace. Visual polish
  beyond hub + project summary + existing session UX is out of scope unless needed
  for the new list/detail.
- Hand-added skills live alongside catalog skills under the target’s standard skills
  area; ownership is determined by “is this path/name shipped by the current catalog
  (core + applied packs)?” rather than a separate overlay directory — unless planning
  finds a safer layout without changing the preserve promise.
- Local edits to a package-owned skill are treated as protected collisions on refresh
  (preserve + warn) unless the operator explicitly forces overwrite of that name.
- Re-adapt human confirmation (constitution Principle III) stays mandatory; this
  feature does not auto-apply stack changes.
- Epic 006 (tokens/hooks) remains out of scope for dashboard v1 toolization.
- Install wizard (`008`) may later surface the dashboard and safe-refresh steps; this
  feature does not depend on wizard completion.
- Machine-global registry lives in the operator’s user/profile scope for the pipeline
  tool (exact path chosen at plan time); it is not committed into project repos.
- Registry persistence is **file-backed** (no external DB or cloud); full metadata
  refreshes from disk when the dashboard opens or refreshes (Option B freshness).
- Separate lane workflows are preferred over overlays-on-upstream-`speckit` because
  overlays cannot add inputs and are a weak fit for five lane shapes; upstream
  `speckit` Full SDD remains installed as reference/default Spec Kit sample.
- Cutover is **big bang**: all five lane workflow packages ship together; checklist
  is not an authoritative fallback for any lane after release.
- Soft persona `prompt` steps inside workflows are deferred past v1; v1 lane workflows
  use `command` + `gate` + fixed `shell` only. Coordinator continues hub-and-spoke
  dispatch around that skeleton.
- Spec Kit init uses the workspace host integration from the manifest when known
  (e.g. cursor); exact CLI flags are plan-time detail.
- “Initialize when possible” means automated init on install/adapt when Spec Kit is
  enabled and the environment allows; otherwise explicit guidance — not silent skip.

## Out of Scope

- Flat cross-repo session timeline as the **primary** home view (sessions stay
  per-workspace after drill-in).
- Cloud-hosted, synced, or team-shared registry/dashboard (machine-local operator hub only).
- Sharing one registry across multiple user accounts on the same machine (unless the
  OS profile already isolates it).
- Auto-merging hand-added skill content with package updates.
- Removing Spec Kit, beads/`br`, or human lane proposal/confirm.
- Replacing hub-and-spoke coordinator with Spec Kit `fan-out` multi-agent dispatch.
- Hard capability sandbox / tool allowlists inside Spec Kit workflows (engine does
  not provide this).
- Publishing the tool to a public package registry (local/private distribution remains fine).
- Re-introducing or replacing legacy-discovery with another graph product.

## Clarifications

### Session 2026-08-06

- Q: Is the dashboard a multi-workspace hub (projects first) or still primarily per-repo sessions? → A: Option A — Multi-workspace hub; home = registered workspaces; drill into project detail + sessions.
- Q: Where does the workspace registry live? → A: Option A — Machine-global registry (one registry per machine/user); dashboard always reads it.
- Q: Can operators manually add workspaces beyond auto-register? → A: Option B — Manual add any local folder; non-pipeline shown as unmanaged / needs install.
- Q: Which project fields appear on hub list vs detail? → A: Option B — Informed list (path, name/status, skills, stack, constitution/status); richer detail adds agents, packs, host, tracker, last activity, PROJECT vision.
- Q: How fresh are workspace summaries (stack/skills/constitution)? → A: Option B — Registry stores path + minimal non-sensitive hints; skills/stack/constitution read from the workspace on dashboard open / refresh (not a full stale snapshot).
- Q: What storage for the machine-global registry? → A: File-backed local store (JSON or SQLite at plan time) under user profile; no cloud DB.

### Session 2026-08-07

- Q: Include lane → separate Spec Kit workflows in this feature? → A: Yes — per-lane workflow packages as durable phase skeleton; coordinator retains agents + lane confirm; twin session↔run.
- Q: Spec Kit install/init checks? → A: Yes — initialize when possible on install/adapt; verify/preflight/dashboard must distinguish CLI missing vs not initialized vs OK/degraded.
- Q: Who drives lane workflows after human lane confirm? → A: Option B — Coordinator starts `workflow run pipeline-{lane}` after confirm; gates resumable from chat and dashboard/CLI.
- Q: Lane workflow rollout cutover? → A: Option A — Big bang: all five `pipeline-*` packages required in one release; no checklist fallback as authoritative phase driver.
- Q: What happens when a lane workflow run fails mid-step? → A: Option B — Keep failed run; fix cause; `workflow resume` same run; new run only on explicit human restart.
- Q: Can the human change lane mid-workflow-run? → A: Option A — No mid-run switch; finish/abort/restart current run, then new lane confirm + new workflow.
- Q: Where do specialist agents live vs workflow steps (v1)? → A: Option B — Workflow = Spec Kit commands + gates + fixed shells only; coordinator still dispatches hub-and-spoke agents; no persona `prompt` steps in YAML for v1.
- Q: Avoid double-running Spec Kit commands? → A: Option A — Workflow `command` is the sole Spec Kit phase runner; coordinator does not re-dispatch specialists to run the same `/speckit.*`; specialists only for non-command work / gate support.
- Q: Dashboard vs lane workflow runs? → A: Option B — Workspace detail shows active/latest run (id, status, current step) and supports resume/gate from the hub; link from session twin.

