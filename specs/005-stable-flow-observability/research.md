# Research: Stable Flow, Sessions & Stack Skills

**Feature**: `005-stable-flow-observability`  
**Date**: 2026-07-19

## Decision: Merge/preserve `spec_kit` (and related stub fields) in `updateManifestReady`

- **Rationale**: Ready rewrite currently rebuilds a thin JSON and drops `spec_kit`,
  breaking verify Spec Kit checks and agent expectations after apply (see 003 /
  prior code analysis).
- **Alternatives considered**:
  - Document-only “re-add by hand” — rejected (silent footgun)
  - Full deep-merge of all stub keys — deferred; minimum preserve `spec_kit`, and
    preserve `code_search` / `project.brief` when present if cheap

## Decision: Skill healthcheck from recommendation + pack.json (slice 1); lockfile slice 2

- **Rationale**: Grill **B** — healthcheck against live catalog + recommendation is
  enough to name missing skills; lockfile adds reproducibility later.
- **Alternatives considered**: Lockfile-first — rejected (slower to ship apply fix)

## Decision: Session bind via `state.json` + `.specify/feature.json` (slice 1)

- **Rationale**: Twin ids without new event log; checkpoint CLI already owns steps.
- **Alternatives considered**: Require `events.jsonl` day one — rejected (grill **B**)

## Decision: Lane = propose + wait; never write `flow:` without human

- **Rationale**: User + FR-003; strengthens human review.
- **Alternatives considered**: Keep orchestrator “pick lane then tag” — rejected
- **Follow-through**: Update `sdlc-orchestrator` + coordinator + constitution V wording

## Decision: `br` only projected on client install (already largely done)

- **Rationale**: Constitution Issue Tracker + FR-011; agents + beads.mdc + verify
- **Alternatives considered**: Docs-only — rejected

## Decision: Named verify errors for missing pack skills / host projection gaps

- **Rationale**: SC-005; today failures are often generic path misses
- **Approach**: After apply, for each pack in recommendation/manifest, assert expected
  skill dirs from `pack.json` exist under `.agents/skills/`; if host is cursor/claude,
  assert primary projection exists for a sample skill/rule

## Decision: Out of scope remains 006/007/008

- **Rationale**: Separate specs; stability budget

## Resolved Technical Context unknowns

| Topic | Resolution |
|-------|------------|
| How to preserve manifest | Merge existing `spec_kit` JSON into ready writer output |
| Session schema | See `contracts/session-state.schema.md` |
| Lane UX | See `contracts/lane-proposal-card.md` |
| Agent context script | None in `.specify/scripts` — skip; catalog agents updated directly |
