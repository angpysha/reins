# Feature Specification: Spec Kit Branch Format & Package Install

**Feature Branch**: `010-speckit-branch-format`

**Created**: 2026-08-15

**Status**: Draft

**Input**: User description: "Lets create preset for speckit. It should append not replace. and I want to update branch using this format {type}/{weekNumberInYear}-{short description}. create separate skill python or ps1 to create branch and in preset append say that mandatory use this skill for branch for parameters take from context or ask from user. preset should be in speckit-tools/presets/branch-format and skill in all possible lanes"

## Clarifications

### Session 2026-08-15

- Q: Should Spec Kit package install/update (presets, extensions, bundles; marketplace + `--dev`) be a new feature or expand 010? → A: Expand 010; maintain a list of presets/extensions/bundles; for local entries use a path and install via `--dev`.
- Q: Where does the package list live? → A: Versioned catalog under `speckit-tools/` as YAML or JSON of used tools; supports local `--dev` install, community/marketplace install, and enterprise setup via Spec Kit custom catalogs (`specify … catalog add`, org catalog URLs / env overrides per official Spec Kit docs). Agents get a dedicated skill with Spec Kit package-install documentation sourced from https://github.com/github/spec-kit.
- Q: Package list file format? → A: YAML (e.g. `speckit-tools/packages.yml`).
- Q: What runs list/install/update? → A: Both — `agentic-tool` subcommand is the runner; `spec-kit-packages` skill documents usage. Workspace Spec Kit packages (e.g. extensions already installed) MUST be **merged**: install/update entries from the list without deleting packages that are installed but not listed.
- Q: Batch install when one entry fails? → A: Continue remaining entries; aggregate per-entry success/failure report; exit non-zero if any failed.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Append Preset Mandates Branch Skill (Priority: P1)

A pipeline operator starts a new Spec Kit feature. The installed branch-format preset **appends** guidance to Spec Kit specify/command guidance (it does not replace core templates). That appended guidance requires agents to create or switch the git branch **only** via the dedicated branch-format skill, using `{type}/{weekNumberInYear}-{short-description}`.

**Why this priority**: Without mandatory, append-only guidance, agents keep inventing `NNN-slug` branches and drift from the team's naming convention.

**Independent Test**: Install the preset into a Spec Kit–initialized repo; resolve or inspect the composed specify guidance; confirm core content remains and an append block mandates the branch skill and format.

**Acceptance Scenarios**:

1. **Given** Spec Kit is initialized and the branch-format preset is installed, **When** an operator resolves the specify-related command/template composition, **Then** core Spec Kit content is still present and preset content appears as an **append** (not a full replace).
2. **Given** the preset is installed, **When** an agent begins `/speckit.specify` (or equivalent feature-start) work that needs a branch, **Then** the composed guidance states that using the branch-format skill is **mandatory** before or as part of branch creation.
3. **Given** the preset is not installed, **When** Spec Kit runs normally, **Then** default Spec Kit behavior is unchanged (no broken replace of core templates).

---

### User Story 2 - Branch Skill Creates Correct Names (Priority: P1)

An agent or human needs a feature branch. They run the branch-format skill. The skill takes `type` and short description from conversation context when available; otherwise it asks the user. It computes the ISO week number for the current date (or an explicitly provided date) and creates or checks out a branch named `{type}/{weekNumberInYear}-{short-description}`.

**Why this priority**: Correct, repeatable branch names are the product outcome; the preset only points at this skill.

**Independent Test**: With known inputs (e.g. type=`feature`, description=`speckit-branch-format`, week=`33`), the skill produces `feature/33-speckit-branch-format` (or the documented zero-padding variant) and creates/switches to that branch, or dry-runs the same name.

**Acceptance Scenarios**:

1. **Given** type and short description are clear in context, **When** the skill runs, **Then** it does not re-ask for those values and creates/switches to a branch matching `{type}/{weekNumberInYear}-{short-description}`.
2. **Given** type or short description is missing or ambiguous, **When** the skill runs, **Then** it asks the user for the missing parameter(s) before creating a branch.
3. **Given** the target branch already exists locally, **When** the skill runs for that same name, **Then** it checks out the existing branch (or reports a clear conflict if checkout is unsafe) without inventing a different name format.
4. **Given** the short description contains spaces or unsafe git characters, **When** the skill normalizes the name, **Then** the resulting slug is lowercase hyphenated and still fits the required pattern.

---

### User Story 3 - Skill Available on Every Lane (Priority: P2)

After catalog apply/sync, a developer on **any** confirmed lane (spike, micro, short, fast, or full) can discover and run the branch-format skill the same way as other always-on core skills—without installing a stack pack.

**Why this priority**: Branch naming is lane-agnostic; shipping only on full/fast would break spike/micro starts.

**Independent Test**: After apply (or equivalent catalog projection), the skill appears in the always-on / core skill set for hosts used by this pipeline, independent of which lane workflow package is selected.

**Acceptance Scenarios**:

1. **Given** a target repo has been applied from this catalog, **When** an operator lists projected core skills, **Then** the branch-format skill is present alongside other always-on skills.
2. **Given** lane is spike, micro, short, fast, or full, **When** feature intake needs a branch, **Then** agents are expected to use the same skill (guidance does not say “full lane only”).

---

### User Story 4 - Preset Lives Under speckit-tools and Is Installable (Priority: P2)

A maintainer finds the preset source at `speckit-tools/presets/branch-format`, can install it into a project with Spec Kit’s local/dev preset install path, and documents how apply/install hooks (if any) keep the preset available for pipeline consumers.

**Why this priority**: Correct packaging location and install path make the feature reusable across repos.

**Independent Test**: From repo root, install via Spec Kit preset add from `speckit-tools/presets/branch-format`; `specify preset list` (or equivalent) shows the preset; remove restores prior behavior.

**Acceptance Scenarios**:

1. **Given** the catalog source tree, **When** a maintainer opens `speckit-tools/presets/branch-format`, **Then** a valid preset package (manifest + append content + README) is present.
2. **Given** a Spec Kit–initialized project, **When** the preset is added from that path, **Then** it registers successfully and uses **append** composition for the targeted command/template entries.
3. **Given** install/apply documentation for Spec Kit consumers, **When** an operator follows it, **Then** they can install the preset without manually rewriting core Spec Kit templates.

---

### User Story 5 - Spec Kit Package Catalog Install / Update (Priority: P1)

An operator installs or updates Spec Kit **presets**, **extensions**, and **bundles** (and related Spec Kit package kinds the list supports) using a pipeline-provided tool driven by a **versioned package list** at `speckit-tools/packages.yml` (YAML). Each entry declares how to obtain the package:

- **local** — filesystem path; install/update via Spec Kit `--dev` (e.g. `specify preset add --dev <path>`, `specify extension add --dev <path>`).
- **community** — Spec Kit community / default marketplace catalogs (e.g. `specify preset add <id>`, `specify extension add <id>`).
- **enterprise** — organization catalogs registered with Spec Kit (`specify preset catalog add`, `specify extension catalog add`, `specify workflow catalog add`, and/or env overrides such as `SPECKIT_CATALOG_URL` / preset catalog URL per official docs), then install/update by id from that catalog.

The branch-format preset is one **local** entry in that list. Agents use a **spec-kit-packages** skill (curated from official Spec Kit documentation) when performing list/install/update. The runner is an **`agentic-tool` subcommand**; the skill documents how agents invoke it.

**Merge semantics (non-destructive):** The package list is a **desired install/update set**, not an exclusive inventory. Packages already present in the workspace (presets, extensions, workflows, etc.) that are **not** in `packages.yml` MUST be **left installed**. Install/update MUST only add or refresh listed entries—never remove, disable, or purge unlisted Spec Kit packages as a side effect.

**Why this priority**: Without a single list + install/update tool, each package stays a one-off manual `specify … add` and drifts across repos.

**Independent Test**: Given a catalog list that includes at least one local (`--dev` path) entry and (when available) one community or enterprise entry, the operator can list packages, install, and update; installed Spec Kit state reflects the change; enterprise path can register a catalog URL then install from it.

**Acceptance Scenarios**:

1. **Given** a maintained package list at `speckit-tools/packages.yml`, **When** the operator lists packages, **Then** each entry shows kind (preset | extension | bundle | …), id/name, and source (`local` | `community` | `enterprise`) with path or catalog metadata as applicable.
2. **Given** a local list entry with a valid path, **When** the operator installs or updates that entry, **Then** the tool uses Spec Kit local/`--dev` install from that path.
3. **Given** a community list entry, **When** the operator installs or updates that entry, **Then** the tool uses Spec Kit community/marketplace install (no fabricated local path).
4. **Given** an enterprise list entry (catalog URL + package id), **When** the operator installs or updates, **Then** the tool ensures the org catalog is registered (or already configured) per Spec Kit catalog commands/env, then installs/updates the package from that catalog.
5. **Given** `branch-format` is listed as a local package under `speckit-tools/presets/branch-format`, **When** install/update runs for it, **Then** the append-only preset is applied (or refreshed) in the target Spec Kit project.
6. **Given** Spec Kit CLI is missing or the project is not initialized, **When** install is attempted, **Then** the tool fails with a clear message (no silent half-install); apply MAY still best-effort warn without hard-failing the whole apply when wired that way.
7. **Given** the workspace already has Spec Kit packages installed that are not in `packages.yml`, **When** list install/update runs, **Then** those unlisted packages remain installed (merge; no prune).
8. **Given** a listed package is already installed, **When** update runs, **Then** that package is refreshed/upgraded per Spec Kit semantics without removing other packages.
9. **Given** a batch install where one entry fails, **When** other entries remain, **Then** the tool continues, reports each outcome, and exits non-zero.

### Edge Cases

- Week number at year boundaries (week 1 vs week 52/53) MUST follow a single documented calendar rule (ISO week is the default assumption).
- Invalid or unknown `type` values: skill MUST reject or ask again rather than silently inventing a type outside the allowed set.
- Remote already has a differently named branch for the same feature: skill MUST NOT rename remotes automatically; it reports the conflict and asks the human.
- Spec directory naming (`specs/NNN-slug`) remains independent of git branch name; the skill MUST NOT require the spec folder name to equal the git branch.
- Spec Kit unavailable / SPEC-KIT DEGRADED: agents MAY still use the branch skill for naming; they MUST state degraded mode for Spec Kit artifacts separately.
- Preset installed with wrong strategy (`replace`): verification or docs MUST call out that **append** is required so core specify behavior is not wiped.
- Local path missing or invalid on install/update → clear error; do not fall back to community/enterprise for that entry.
- Community/marketplace package id unknown / network failure → clear error; do not invent a local path.
- Enterprise catalog URL unreachable or not install-allowed → clear error before attempting package install.
- Update when package already installed → refresh/upgrade in place per Spec Kit semantics; report success/failure explicitly.
- Mixed list (local + community + enterprise): each entry uses its own source; on batch install/update, **continue** after a failure, report every entry’s outcome, and exit non-zero if any entry failed (do not silently skip failures).
- Unlisted packages already on the workspace MUST NOT be removed, disabled, or overwritten solely because they are absent from `packages.yml` (merge-only install/update).
- Explicit **remove** (if offered later) MUST be a separate operator action—not implied by syncing the list.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The repository MUST provide a Spec Kit preset package at `speckit-tools/presets/branch-format` with a valid preset manifest.
- **FR-002**: The preset MUST use composition strategy **append** (not replace) for the Spec Kit command and/or template entries it customizes, so core Spec Kit content remains and preset rules are added after it.
- **FR-003**: The appended preset content MUST state that creating or switching the feature git branch via the branch-format skill is **mandatory** when starting Spec Kit feature work that needs a branch.
- **FR-004**: The repository MUST provide a dedicated branch-format skill with a runnable helper that creates or checks out a branch named `{type}/{weekNumberInYear}-{short-description}`.
- **FR-005**: The skill MUST obtain `type` and short description from conversation/session context when unambiguous; otherwise it MUST ask the user before creating a branch.
- **FR-006**: The skill MUST derive `weekNumberInYear` from the current date using the documented week rule unless the user supplies an explicit date/week override.
- **FR-007**: Allowed `type` values MUST be a documented fixed set covering at least common change kinds (e.g. feature, fix, chore, docs, refactor, test, spike)—exact set recorded in Assumptions until clarified.
- **FR-008**: The short-description segment MUST be normalized to a git-safe lowercase hyphenated slug.
- **FR-009**: The branch-format skill MUST be packaged as an always-on / core skill so it is available on **all** pipeline lanes (spike, micro, short, fast, full) after apply/sync—not limited to a single pack or heavy lane.
- **FR-010**: Spec Kit feature directory creation (`specs/…`) MUST remain independent of the git branch name; the skill and preset MUST NOT force them to be identical.
- **FR-011**: Install/apply documentation MUST describe how consumers install the branch-format preset into a Spec Kit project (local/dev add from `speckit-tools/presets/branch-format` or equivalent catalog path).
- **FR-012**: The skill MUST support a dry-run or preview mode that prints the computed branch name without changing git state (for agents and humans verifying context).
- **FR-013**: The repository MUST maintain a **machine-readable package list** at `speckit-tools/packages.yml` (YAML) describing Spec Kit packages in use (at least presets, extensions, and bundles; schema MAY include workflows if treated as Spec Kit packages).
- **FR-014**: Each list entry MUST declare an id/name, kind, and **source** of one of: **local** (filesystem path for `--dev`), **community** (default/community Spec Kit marketplace id), or **enterprise** (org catalog reference + package id).
- **FR-015**: Operators MUST be able to **list**, **install**, and **update** packages from that list via an **`agentic-tool` subcommand** that invokes official Spec Kit CLI commands for the entry’s kind and source; the **spec-kit-packages** skill MUST document that subcommand for agents.
- **FR-016**: For **local** entries, install/update MUST use Spec Kit `--dev` (or documented local equivalent) with the declared path (e.g. preset/extension add `--dev`).
- **FR-017**: For **community** entries, install/update MUST use Spec Kit community/marketplace install by id (no fabricated local path).
- **FR-018**: The `branch-format` preset MUST appear in the package list as a **local** entry pointing at `speckit-tools/presets/branch-format` (path resolved relative to the pipeline catalog / `AI_PIPELINE_HOME` as documented).
- **FR-019**: For **enterprise** entries, the tool MUST support registering or using an organization Spec Kit catalog (via `specify preset|extension|workflow catalog add` and/or documented env overrides such as `SPECKIT_CATALOG_URL` / preset catalog configuration per Spec Kit docs), then install/update the named package from that catalog.
- **FR-020**: The pipeline MUST ship an always-on or core **skill** (`spec-kit-packages` or equivalent) that documents Spec Kit package/catalog install and update commands from official Spec Kit documentation (https://github.com/github/spec-kit) so agents install packages correctly.
- **FR-021**: The package list file format MUST be **YAML**; consumers and tools MUST treat `speckit-tools/packages.yml` as canonical (no dual JSON source of truth in v1).
- **FR-022**: Install/update from the package list MUST be **merge-only**: apply listed entries without deleting, disabling, or purging Spec Kit packages (presets, extensions, workflows, or other kinds) that are already installed in the workspace but **not** present in the list.
- **FR-023**: Absence from `packages.yml` MUST NOT be treated as an uninstall request; any remove/uninstall capability MUST be an explicit separate action (out of default list sync).
- **FR-024**: When installing or updating multiple list entries in one invocation, the tool MUST **continue** after individual failures, emit a per-entry success/failure report, and return a non-zero exit status if any entry failed.

### Key Entities

- **Branch Format Preset**: Spec Kit preset package under `speckit-tools/presets/branch-format`; appends mandatory branch-skill rules to specify-related guidance.
- **Branch Format Skill**: Always-on skill + script that resolves parameters and creates/checks out `{type}/{week}/{slug}`.
- **Branch Name**: Structured string `{type}/{weekNumberInYear}-{short-description}` produced by the skill.
- **Branch Type**: Enumerated change kind used as the first path segment of the branch name.
- **Week Number**: Calendar week-of-year used in the branch name (ISO week assumed).
- **Spec Kit Package List**: Versioned YAML at `speckit-tools/packages.yml` listing packages and sources.
- **Package Entry**: One list row — kind, id, source (`local` | `community` | `enterprise`), path and/or catalog URL/id, optional version/update policy.
- **Enterprise Catalog**: Org-hosted Spec Kit catalog JSON/URL registered into the project’s Spec Kit catalog stack.
- **Spec Kit Packages Skill**: Agent skill encoding official install/update/catalog commands for presets, extensions, workflows/bundles.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: In a Spec Kit–initialized test project, installing the preset leaves core specify guidance intact and adds an append block that mentions the branch-format skill as mandatory (verified by composition resolve or side-by-side content check).
- **SC-002**: Given complete parameters, operators or agents produce a correctly formatted branch name and land on that branch in under 2 minutes without manually editing the name format.
- **SC-003**: 100% of the five lanes (spike, micro, short, fast, full) can discover the same branch-format skill after a standard apply/sync of this catalog.
- **SC-004**: When type or description is omitted, the skill asks before creating a branch in 100% of scripted missing-parameter cases (no silent default type like `misc` unless documented).
- **SC-005**: Removing the preset restores prior Spec Kit specify behavior with no leftover replace of core templates.
- **SC-006**: An operator can list all packages from the `speckit-tools/` list and distinguish local vs community vs enterprise entries without opening package source trees.
- **SC-007**: Installing or updating a local list entry via the pipeline tool succeeds using `--dev`/local path in under 3 minutes on a Spec Kit–initialized project (happy path).
- **SC-008**: Installing or updating a community list entry (when Spec Kit marketplace is reachable) succeeds without requiring a local path on that entry.
- **SC-009**: With an enterprise catalog URL configured, an operator can register the catalog and install a listed enterprise package without manual editing of Spec Kit catalog YAML beyond what the tool performs.
- **SC-010**: An agent following the Spec Kit packages skill can name the correct Spec Kit CLI family (preset / extension / workflow + catalog add when needed) for each source type without inventing non-Spec-Kit install paths.
- **SC-011**: After installing/updating from `packages.yml`, every Spec Kit package that was already installed but unlisted remains present (verified by before/after package list comparison).
- **SC-012**: In a batch where at least one entry fails and others succeed, the tool still attempts the remaining entries, reports each outcome, and exits non-zero.

## Assumptions

- Week numbering defaults to **ISO week** (Monday-based week-of-year, week 01 contains the year’s first Thursday).
- Allowed types default to: `feature`, `fix`, `chore`, `docs`, `refactor`, `test`, `spike` (aligned with common `branch_prefix` kinds plus spike).
- Week number in the branch name is **zero-padded** to two digits (`01`–`53`) as documented by the skill/contracts.
- Short description is 2–5 meaningful words / slug segments, similar to Spec Kit short-name practice.
- Primary runnable script language may be PowerShell (pipeline default) with optional Python twin, or Python with a thin `pwsh` wrapper—implement chooses one primary as long as agents can run it cross-platform as documented.
- Preset append target is the Spec Kit **specify command** guidance and/or closely related templates needed so agents see the mandatory rule at specify time; exact file names follow Spec Kit preset conventions.
- “All possible lanes” means always-on core skill projection (same mechanism as other alwaysSkills), not five duplicate skill copies inside each `pipeline-*` workflow YAML.
- Spec directory sequential naming (`010-…`) continues; only **git branch** naming changes to the new format.
- Package list lives at **`speckit-tools/packages.yml`** (YAML canonical; no dual JSON source of truth in v1).
- Install/update tooling wraps official Spec Kit CLI per https://github.com/github/spec-kit (presets, extensions, workflows/catalogs)—not a parallel package manager.
- “Bundle” maps to Spec Kit concepts available in the installed Spec Kit version (e.g. grouped packages or workflows); exact kind enum is finalized against Spec Kit docs at implement time.
- Local packages use Spec Kit `--dev`; community uses default catalogs; enterprise uses `specify … catalog add` and/or Spec Kit catalog env overrides (`SPECKIT_CATALOG_URL`, preset catalog config files).
- Host CLI surface is **`agentic-tool` + `spec-kit-packages` skill** (option C).
- Default list sync is **additive/merge**; pruning unlisted workspace packages is out of scope for default install/update.
- Batch install/update uses **continue-on-error** with aggregate reporting and non-zero exit if any entry failed.
