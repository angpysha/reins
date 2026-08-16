# Contract: Scan Command

**Command**: `speckit.design-context.scan`  
**File**: `speckit-tools/extensions/design-context/commands/scan.md`  
**Skill**: `core/skills/design-context/SKILL.md`

## Preconditions

- Active feature directory from Spec Kit prerequisites / `.specify/feature.json`
- `plan.md` exists (else abort with instruction to run `/speckit.plan`)

## Allowed writes

- `specs/NNN-slug/design-context.md` (pack; overwrite in place — idempotent)
- `specs/NNN-slug/rfcs/*.md` (new RFC only when a new fork needs a named doc)
- `docs/adr/*.md` (new ADR only when three-criteria gate passes and no existing ADR covers it)
- Link list in `plan.md` (supplement section; do not rewrite Technical Context or contradict decisions)

## Forbidden writes

- Application / source / test code
- `tasks.md`
- Beads / `br` graph
- Critique-only stdout files
- `CONTEXT.md` except via domain-modeling when a **term** is newly resolved

## Protocol (normative)

1. Resolve `FEATURE_DIR`. Load spec, plan, research, data-model, contracts, constitution, existing pack/ADRs/RFCs.
2. Code-search the codebase for architecture claims in the plan (dedupe protocol).
3. Optionally spawn **architect** then **team-lead** as **readonly** Task subagents (max two unless the human asks). Hub: this command. Instruct: no source edits, no tasks/implement, return findings only.
4. Classify remaining questions:
   - Answerable from code/docs → record in pack (+ ADR/RFC if criteria apply); do not grill.
   - Not answerable → grill (grilling + grill-with-docs), one question at a time, recommended answer.
   - Recommend grill when irreversible forks lack ADRs or task-split seams are ambiguous.
5. Write/update pack per [design-context-pack.md](./design-context-pack.md).
6. Write ADRs/RFCs; link from pack and `plan.md`.
7. Mark pack `complete` only if open blockers are empty or every leftover is `deferred-by-operator`.
8. Tell the operator `/speckit.tasks` may proceed for decided topics; deferred topics remain blockers.

## Subagent briefs (when spawned)

- **architect**: Validate plan vs existing architecture; list alternatives; which forks need ADRs. Readonly.
- **team-lead**: Propose parallel-safe seams and contended files for task split. Readonly. Do not write `tasks.md` or `br` issues.

## Completion output (chat)

- Pack path
- ADR/RFC paths created or reused
- Pack status (`complete` / `blocked`)
- Whether grill ran or was recommended and declined
