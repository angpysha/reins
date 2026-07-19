# Feature Specification: Agentic Tool Install & Apply (As-Is + Code)

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft

**Input**: Capture `docs/install.md`, `docs/reference/agentic-tool-spec.md`,
`docs/reference/cross-repo-install.md`, and **code analysis** of
`src/Agentic.Tool/*.fs`, `scripts/sync-to-host.ps1`, `scripts/verify-pipeline.ps1`,
`pipeline.manifest.template.json`.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Install Scaffold Into Any Repo (Priority: P1)

A developer points `agentic-tool install` at a target repo and gets a minimal
`.agents/` scaffold, stub manifest (`needs_adapt`), host entry files, and next-step
guidance — including manual Spec Kit init.

**Why this priority**: Without install, the pipeline cannot land in foreign repos.

**Independent Test**: Run install on an empty temp repo; verify dirs, stub manifest,
and AGENTS marked block (for non-manual hosts).

**Acceptance Scenarios**:

1. **Given** a target directory, **When** `install --host cursor` runs, **Then**
   `.agents/` contains adapt skill, pre-skills/rules, scripts, and `pipeline.home`.
2. **Given** install completes, **When** the stub manifest is read, **Then**
   `status` is `needs_adapt` and template fields including Spec Kit config are present
   in the stub.
3. **Given** install completes, **When** the human reads next steps, **Then** Spec Kit
   `specify init` is listed as a **manual** follow-up (tool does not run it).

---

### User Story 2 - Adapt Recommendation Then Apply Catalog (Priority: P1)

After stack selection produces a recommendation, `apply` extracts only enabled agents,
always-on skills, packs/overlays, syncs to host, and verifies.

**Why this priority**: Apply is how the catalog becomes project-specific.

**Independent Test**: Provide a recommendation JSON; apply copies expected agents/skills
and sets manifest `status: ready`.

**Acceptance Scenarios**:

1. **Given** `.agents/pipeline.recommendation.json` with enabled agents and packs,
   **When** `apply` runs, **Then** those agents exist under `.agents/agents/` and
   always-on skills (including `spec-kit`) are present under `.agents/skills/`.
2. **Given** apply succeeds, **When** sync runs, **Then** host folders receive
   projected agents/skills/rules per host rules.
3. **Given** apply finishes, **When** verify runs in ready state, **Then** structure
   checks pass (warnings allowed for Spec Kit if configured).

---

### User Story 3 - Re-Sync and Verify After Catalog Changes (Priority: P2)

A maintainer upgrades the tool catalog and re-runs apply/sync/verify so host
projections and skills stay current.

**Independent Test**: Change catalog version; verify warns on staleness until apply.

**Acceptance Scenarios**:

1. **Given** installed catalog version differs from tool VERSION, **When** verify runs,
   **Then** a catalog-stale warning instructs apply + sync.
2. **Given** multi-host detection, **When** sync uses `auto`/`all`, **Then** projection
   uses copy or link per sync script rules.

---

### User Story 4 - Preserve Spec Kit Manifest Config Across Apply (Priority: P1)

After apply, Spec Kit enablement and related manifest fields needed by verify and
agents MUST still be present so ready repos do not silently lose Spec Kit config.

**Why this priority**: Code analysis shows `updateManifestReady` currently rebuilds a
thinner manifest and **drops** `spec_kit` (and other stub fields). Docs assume Spec Kit
remains configured.

**Independent Test**: Install (stub has `spec_kit`) → apply → read manifest; `spec_kit`
block still present and verify can evaluate Spec Kit state.

**Acceptance Scenarios**:

1. **Given** a stub manifest with `spec_kit.enabled: true`, **When** apply writes the
   ready manifest, **Then** `spec_kit` is preserved or merged (not omitted).
2. **Given** `spec_kit.enabled: true` and `.specify` missing, **When** verify runs,
   **Then** it warns to run `specify init`.
3. **Given** `spec_kit.enabled: false`, **When** verify runs, **Then** it reports
   SPEC-KIT DEGRADED info.

### Edge Cases

- `--force` re-projects host adapt skills / AGENTS block.
- Windsurf: sync omits rules; install projects fewer host skills than Cursor/Claude.
- Missing recommendation on apply → error (no silent empty extract).
- Codesearch MCP install failure is non-fatal at install time.
- Checkpoint/toon CLI paths are orthogonal to Spec Kit feature dirs.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: CLI MUST provide `install`, `apply`, `sync`, `verify`, `version`,
  `checkpoint`, and `toon encode` as implemented in the tool entrypoint.
- **FR-002**: Install MUST create minimal scaffold and a `needs_adapt` stub from the
  manifest template (or equivalent fallback).
- **FR-003**: Apply MUST extract assets from pipeline home based on recommendation
  (enabled agents, always-on skills, packs + overlays + optional features).
- **FR-004**: Apply MUST chain sync then verify after a successful extract.
- **FR-005**: Sync MUST project `.agents/{agents,skills,rules}` to host folders per
  host matrix (Cursor/Claude full; Windsurf without rules; manual no-op).
- **FR-006**: Verify MUST validate structure for `needs_adapt` and `ready`, warn on
  catalog staleness, and evaluate Spec Kit presence when `spec_kit.enabled` is set.
- **FR-007**: Ready-manifest rewrite MUST preserve Spec Kit configuration and MUST NOT
  drop fields required for agents/verify that the stub already defined
  (`spec_kit`, and preferably `code_search` / project brief when present).
- **FR-008**: Tool MUST NOT claim to run `specify init` or `/speckit.*` automatically;
  docs and next-steps MUST stay honest that Spec Kit init is agent/human-driven.
- **FR-009**: `.agents/` MUST remain source of truth; host folders are projections.
- **FR-010**: Pack overlays MUST append idempotently to agent personas without
  duplicating markers.

### Key Entities

- **Pipeline Home**: Catalog root packaged in the tool / `AI_PIPELINE_HOME`.
- **Manifest**: `pipeline.manifest.json` lifecycle `needs_adapt` → `ready`.
- **Recommendation**: Adapt output selecting packs/agents/host/commands.
- **Host Projection**: Cursor/Claude/Windsurf/Codex/AGENTS.md mappings.
- **Always-on Skill**: Skill always copied on apply (includes `spec-kit`).
- **Gate Path**: Host-prefixed path to orchestrator validate/run scripts.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Fresh install on an empty repo yields `needs_adapt` and runnable next
  steps without manual file creation of `.agents/SKILL.md`.
- **SC-002**: Apply with a sample recommendation enables ≥1 agent and copies the
  `spec-kit` skill directory.
- **SC-003**: After apply, verify exit code is 0 when structure is healthy (warnings
  permitted for missing `.specify`).
- **SC-004**: After apply, manifest still exposes Spec Kit enablement for verify
  (regression against current drop behavior).
- **SC-005**: Doc statements that contradict code (e.g. “tool runs specify init”) are
  corrected or explicitly marked aspirational/planned.

## Assumptions

- Code findings (2026-07-19): Spec Kit is skill/docs + stub + verify warn; apply drops
  `spec_kit` today — FR-007/SC-004 are **fix targets** relative to current code.
- Planned CLI (`upgrade`, `pack add/remove`, `edit agent`) remains out of as-is MVP
  unless already implemented.
- Distribution remains dotnet global tool from local nupkg for now.
