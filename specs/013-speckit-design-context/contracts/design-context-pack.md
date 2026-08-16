# Contract: Design-Context Pack

**Path**: `{FEATURE_DIR}/design-context.md`  
**Template**: `core/skills/design-context/templates/design-context.md`

## Required sections

1. **Status** — `complete` or `blocked`
2. **Architecture map** — how `plan.md` maps onto existing modules/files (cite paths)
3. **Decision index** — table of ADRs and RFCs with one-line intent and link
4. **Task-split hints** — groups with **disjoint file ownership**; contended files that MUST be sequential; suggested `/speckit.tasks` split
5. **Subagent findings** — architect / team-lead summaries or `not-run`
6. **Open blockers** — list; each item `open` or `deferred-by-operator`; empty when complete
7. **Spec Kit links** — `spec.md`, `plan.md` (canonical)

## RFC files

**Path**: `{FEATURE_DIR}/rfcs/NNNN-slug.md`  
**Template**: `core/skills/design-context/templates/rfc.md`

Minimum: title, status, context, decision, alternatives (if useful). Number sequentially within the feature dir.

## ADR files

**Path**: `docs/adr/NNNN-slug.md` per `core/skills/domain-modeling/ADR-FORMAT.md`.  
Offer an ADR only when all three criteria apply. Link from this pack.

## Idempotency

Re-running scan updates the pack in place. Do not mint a new ADR/RFC number for a decision that already has a linked doc covering the same fork.

## Canonical rule

If pack text disagrees with `plan.md`, **fix the pack** (or run `/speckit.plan` with a human-approved plan change). Never silently fork architecture in the pack.
