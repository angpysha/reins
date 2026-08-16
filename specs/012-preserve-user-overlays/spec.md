# Feature Specification: Preserve User Overlays on Tool Update

**Feature Branch**: `fix/33-preserve-user-overlays`

**Created**: 2026-08-16

**Status**: Draft

**Input**: User description: "There is a bug for now. When I update or install some new version of the agentic tool, a previous skills for agents are override them. What I propose for you before applying this get the list of not agentic tool skills which was manually created by user and save them. And after that ask user if we need to save it. By default we need to save them. The main idea is not to that all skills should be overridden if a genetic tools is updated.And not only skills, agents, etcetera hooks also should be in the same manner."

## Git branch (branch-format preset)

When this project has the **branch-format** preset installed, the feature **git branch**
MUST be created via the always-on **branch-format** skill as `{type}/{ISO-week}-{slug}`
(e.g. `feature/33-speckit-branch-format`). Parameters come from context or the user.

This Spec Kit **feature directory** (`specs/NNN-slug`) remains independent of the git
branch name. Record the git branch in the Feature Branch field if useful; do not rename
the feature directory to match.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Preserve custom skills across catalog refresh (Priority: P1)

A developer has added their own agent skills in a project (skills that did not come from
the agentic tool catalog). They install or update to a newer agentic tool version and
refresh the project. Their custom skills remain intact unless they explicitly choose to
discard them.

**Why this priority**: Losing hand-authored skills on every tool bump is the reported bug
and blocks safe catalog refresh.

**Independent Test**: Place a non-catalog skill in a project, run the update/refresh path,
confirm the skill content is unchanged when the user accepts the default (save).

**Acceptance Scenarios**:

1. **Given** a project with one or more user-created skills that are not part of the
   agentic tool catalog, **When** the user runs update/install refresh with the default
   preserve choice, **Then** those skills still exist with the same content afterward.
2. **Given** the same project, **When** refresh is about to apply catalog changes,
   **Then** the user is shown a list of detected user-created skills and asked whether to
   save them, with **save** as the default.
3. **Given** the user confirms save (or accepts the default), **When** refresh completes,
   **Then** catalog/package-owned skills are updated normally and user-created skills are
   not overwritten or deleted.

---

### User Story 2 - Same preserve behavior for agents and hooks (Priority: P1)

A developer has customized or added agents and hooks (and equivalent agent-host
artifacts) that are not package-owned. Refreshing after a tool update must treat these
the same way as custom skills: detect, offer to save (default yes), and preserve unless
the user opts out.

**Why this priority**: The user explicitly requires agents, hooks, and similar artifacts
to follow the same policy as skills; skills-only preservation would leave the bug half-fixed.

**Independent Test**: Add a non-catalog agent definition and a non-catalog hook; run
refresh with default preserve; confirm both remain.

**Acceptance Scenarios**:

1. **Given** user-created agents and/or hooks that are not package-owned, **When** refresh
   runs with default preserve, **Then** those agents and hooks are unchanged after refresh.
2. **Given** a mix of package-owned and user-created artifacts across skills, agents, and
   hooks, **When** the pre-apply prompt is shown, **Then** the list groups or clearly labels
   each artifact type so the user can see what would be saved.
3. **Given** the user accepts default save, **When** refresh finishes, **Then** only
   package-owned artifacts are replaced from the new catalog; user-created ones remain.

---

### User Story 3 - Explicit discard when the user does not want to keep overlays (Priority: P2)

Sometimes the user wants a clean catalog refresh and does not need prior custom
artifacts. They must be able to decline saving so the refresh proceeds without restoring
those overlays.

**Why this priority**: Default preserve is mandatory, but an explicit opt-out is required
so users can intentionally reset or accept catalog replacements.

**Independent Test**: Decline save for listed user artifacts (or choose discard for a
collision), complete refresh, confirm those artifacts are not restored / catalog wins as
chosen.

**Acceptance Scenarios**:

1. **Given** detected user-created artifacts, **When** the user answers that they do
   **not** want to save them, **Then** refresh proceeds without preserving those artifacts
   (they may be removed or replaced according to normal catalog ownership rules).
2. **Given** a name collision where a user-created artifact shares a name with a
   package-owned catalog item, **When** the user chooses to keep the user version (default),
   **Then** the user version remains and the catalog copy is not written over it.
3. **Given** the same collision, **When** the user explicitly chooses the catalog version,
   **Then** the catalog version replaces the local user artifact for that name.

---

### User Story 4 - Non-interactive / automated refresh stays safe (Priority: P2)

In CI or scripted refresh, there is no human at the prompt. The system must still avoid
silently destroying user-created artifacts: default behavior is preserve without requiring
an interactive answer.

**Why this priority**: Catalog refresh is documented as a safe repeatable step; automation
must not reintroduce the wipe bug.

**Independent Test**: Run refresh in a non-interactive mode with user-created artifacts
present; confirm they survive without prompting.

**Acceptance Scenarios**:

1. **Given** a non-interactive refresh and existing user-created artifacts, **When** refresh
   runs without a human answer, **Then** those artifacts are preserved by default.
2. **Given** non-interactive refresh, **When** the operator has explicitly opted into
   discard/overwrite for user overlays, **Then** the system may replace them; otherwise it
   MUST NOT.

---

### Edge Cases

- No user-created artifacts detected → refresh proceeds with no preserve prompt (or a brief
  “nothing to save” notice); catalog updates apply normally.
- User-created artifact shares a name with a newly introduced catalog item → treat as
  collision; default keeps the user version; user may choose catalog instead.
- Artifact exists only in the host projection (e.g. editor skills folder) but not in the
  canonical project agents area (or vice versa) → detection covers the full refresh path so
  neither side silently wipes the other.
- Partial failure mid-refresh after backup/save → user-created artifacts can still be
  restored; the user is told if restore was needed.
- Empty or corrupt saved overlay stash → refresh MUST NOT delete surviving originals; warn
  and stop or continue with originals left in place.
- User declines save for only some types (if multi-select is offered) → only the declined
  set is unprotected; others remain preserved.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Before applying a catalog refresh or tool-version update to a project, the
  system MUST detect user-created (non-package-owned) agentic artifacts present in that
  project.
- **FR-002**: Detection MUST cover at least: skills, agents, and hooks (and equivalent
  agent-host overlay artifacts that the refresh path would otherwise overwrite).
- **FR-003**: The system MUST present the detected list to the user and ask whether to
  save/preserve those artifacts before applying catalog changes.
- **FR-004**: The default answer MUST be to save/preserve user-created artifacts.
- **FR-005**: When the user accepts save (including the default), the system MUST keep
  those artifacts intact across the refresh so they are present and unchanged afterward
  (aside from any explicit user-chosen replacements).
- **FR-006**: When the user declines save, the system MAY overwrite or remove those
  artifacts according to normal package-ownership rules for that refresh.
- **FR-007**: Package-owned catalog artifacts MUST still update to the new tool version
  when they do not collide with a preserved user-created artifact.
- **FR-008**: Name collisions between a user-created artifact and a package-owned catalog
  item MUST default to keeping the user-created version unless the user explicitly chooses
  the catalog version.
- **FR-009**: Non-interactive refresh MUST default to preserving user-created artifacts
  (same default as interactive save).
- **FR-010**: Preserve behavior MUST survive the full update path used after a tool bump
  (catalog apply and any host projection/sync steps that would otherwise replace files).
- **FR-011**: The system MUST clearly distinguish package-owned vs user-created artifacts
  in the pre-apply list so the user understands what is being protected.
- **FR-012**: If preserve/restore fails after catalog files were written, the system MUST
  report the failure and leave the operator with a clear next action (retry restore or
  inspect listed paths)—it MUST NOT silently drop user overlays.

### Key Entities

- **Package-owned artifact**: A skill, agent, hook, or related overlay shipped by the
  agentic tool catalog for the current tool version.
- **User-created artifact**: A skill, agent, hook, or related overlay present in the
  project that is not package-owned (manually added or locally customized outside catalog
  ownership).
- **Preserve decision**: The user’s choice (or non-interactive default) to save or discard
  detected user-created artifacts before refresh.
- **Collision**: A user-created artifact whose name or identity matches a package-owned
  catalog item that the refresh would write.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: In 100% of tested refreshes with at least one user-created skill, agent, or
  hook, those artifacts remain byte-identical after refresh when the default preserve
  choice is used.
- **SC-002**: Users (or operators reading the prompt) can identify every artifact that
  would be preserved from the pre-apply list before any overwrite occurs.
- **SC-003**: Declining preserve results in those artifacts no longer being restored; the
  outcome matches the user’s explicit discard choice in 100% of tested runs.
- **SC-004**: Non-interactive refresh with user-created artifacts present completes without
  wiping those artifacts unless discard/overwrite was explicitly requested.
- **SC-005**: After a normal tool-version bump + project refresh with default preserve,
  package-owned catalog updates still land (new/changed owned artifacts appear) while
  user-created artifacts remain.

## Assumptions

- “Not agentic tool” / “manually created” means artifacts that are not package-owned by the
  current catalog (including unmarked local additions), not only those with an explicit
  hand-added marker.
- Scope includes skills, agents, hooks, and any other overlay types the refresh path
  currently overwrites in the same way (e.g. related rules/host projections if they are
  part of that wipe).
- Interactive ask happens when a human is present; automation uses the same default
  (preserve) without blocking.
- Existing partial preserve behavior for skills is insufficient today (bug report stands);
  this feature makes preserve reliable and consistent across artifact types and the full
  refresh path.
- Users may still force catalog replacement for collisions when they explicitly choose to;
  that is opt-in, not default.
- Spec Kit / `.specify/` package merge rules are out of scope unless they participate in
  the same overwrite path for agents/skills/hooks.
