# Research: Docs & Agents → Spec Kit Canonical

**Feature**: `001-docs-agents-speckit`  
**Date**: 2026-07-19

## Decision: Authoritative phase map lives in `core/skills/spec-kit/SKILL.md`

- **Rationale**: Already the Spec Kit playbook for agents; constitution states
  principles, not a long command table; rule `spec-kit.mdc` stays short and links.
- **Alternatives considered**:
  - Constitution appendix — rejected (bloats governance; harder for pack overlays)
  - Only `docs/reference/pipeline-spec.md` — rejected (docs are navigation, not agent
    always-loaded skill)

## Decision: Agents keep one-line Spec Kit pointers per phase

- **Rationale**: Satisfies FR-004 without losing phase ownership clarity.
- **Alternatives considered**: Delete all Spec Kit mentions from agents — rejected
  (specialists need the command name at call site).

## Decision: Fast lane Spec Kit minimum = light specify + tasks + implement + analyze/converge

- **Rationale**: Matches skipped phases 2–5; avoids claiming clarify/plan while skipping.
- **Alternatives considered**: Full Spec Kit chain on Fast — rejected (contradicts
  phase skip); no Spec Kit on Fast — rejected (loses canonical tasks/AC).

## Decision: Fix `updateManifestReady` to merge/preserve `spec_kit` (and related stub fields)

- **Rationale**: Code analysis proves drop after apply; verify + docs depend on it
  (`003` FR-007). Migration content alone cannot make Spec Kit “configured” on ready
  repos.
- **Alternatives considered**:
  - Document-only workaround (“re-add spec_kit by hand”) — rejected (silent footgun)
  - Full manifest deep-merge rewrite — deferred; minimal preserve of `spec_kit` (+
    `code_search` if cheap) is enough for this feature set

## Decision: Session-first paths in DoR/DoD globs and briefing docs

- **Rationale**: Working artifacts are under `_code_agent/`; `docs/sdlc/` is publish.
- **Alternatives considered**: Write-only to `docs/sdlc/` during run — rejected
  (contradicts checkpoint model).

## Decision: Mark historical docs instead of deleting

- **Rationale**: `universal-pipeline-proposal.md` / `pipeline-review.md` retain
  archaeology value; banner avoids contradiction.
- **Alternatives considered**: Delete — rejected for this pass.

## Decision: Split as-is domains into Spec Kit features 002–004

- **Rationale**: User asked for specs for existing docs + code analysis; separate
  features keep migration (`001`) focused while capturing SDLC, tool, and lanes.
- **Alternatives considered**: One mega-spec — rejected (unreviewable; mixes as-is
  with to-be migration).

## Open items resolved from Technical Context

| Unknown | Resolution |
|---------|------------|
| Where is single map? | `core/skills/spec-kit/SKILL.md` |
| Does tool init Spec Kit? | No — manual/`specify`; keep docs honest |
| Manifest after apply? | Must preserve `spec_kit` (code fix) |
| Fast Spec Kit chain? | Light specify + tasks + implement + analyze/converge |
