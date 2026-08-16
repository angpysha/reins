# Research: Spec Kit Tasks Presets & Beads Tracker

**Feature**: `011-speckit-tasks-beads`  
**Date**: 2026-08-16

## Decision 1: Canonical order — `br` first, then `tasks.md`

**Decision**: Agents derive the task graph from `spec.md`/`plan.md`, create/reconcile issues and dependencies in **`br` first**, then **render** `tasks.md` as a deterministic projection (descriptions, status, parallel markers, Mermaid). During implement, update `br` then refresh `tasks.md`. Never treat markdown as writable authority.

**Rationale**: Avoids double-write drift; matches constitution (`br` only); `br ready`/`dep` already encode unblockedness.

**Alternatives considered**:
- `tasks.md` → `br` sync (stock Spec Kit `taskstoissues` style) — rejected (double writes).
- Dual-write both every time without authority — rejected.
- Extension with hooks instead of presets — deferred (user chose presets-only v1).

## Decision 2: Packaging — several append presets (no extension)

**Decision**: Ship under `speckit-tools/presets/` as distinct presets and list them in `packages.yml`:

| Preset id (intent) | Role |
|--------------------|------|
| `br-task-graph` | Append to `speckit.tasks`: gate beads, create/reconcile `br` graph, mark parallel-safe work via deps |
| `grill-tasks` | Append post-tasks: optional grill; **recommend** when parallel-ready or cross-story deps |
| `render-tasks` | Append/guidance: render `tasks.md` + Mermaid from `br` |
| `implement-br-task` | Append to `speckit.implement`: start/claim + finish/close in `br`, then refresh `tasks.md` |

All command/template customizations use **`strategy: append`** (same pattern as `branch-format`).

**Rationale**: Matches clarify Q1 (B); mirrors existing packaging; installable via `agentic-tool speckit-packages`.

**Alternatives considered**: One Spec Kit extension — rejected for v1. Skill-only without presets — weaker composition into Spec Kit commands.

## Decision 3: Beads readiness gate + CRITICAL banner

**Decision**: Before any tasks-graph mutate, render, or implement sync:

1. Resolve `br` on `PATH`.
2. Probe workspace beads (prefer `br info --json`; fallback: usable `.beads/` + successful read).
3. On failure: **fail the phase** and print the exact CRITICAL banner contract (cross emojis, `CRITICAL`, cause, required `br init` action, STOP). No markdown-first fallback, no `bd`.

Provide a shared PowerShell helper (e.g. `core/skills/.../scripts/Assert-BeadsReady.ps1` or under a tasks-beads skill) so presets/skills emit the same banner.

**Rationale**: Spec FR-009 / SC-009; high user visibility.

**Alternatives considered**: Soft warning and continue — rejected. Auto-run `br init` without asking — rejected (human disposal / unexpected workspace mutation).

## Decision 4: Identity and idempotent graph create

**Decision**:
- Canonical id = **`br` issue id**.
- Optional friendly `T###` (or similar) may appear in `tasks.md` as projection metadata only.
- Idempotent recreate: match existing feature-scoped issues by stable label/external-ref convention (e.g. `speckit:<feature-dir>` + task slug / prior `br` id recorded in projection), not by regenerating new issues blindly.
- Dependencies via `br dep add`; parent/epic via `--parent` when an epic exists for the feature.
- Ready/parallel batches come from `br ready` + absence of dep edges between members (and non-contending file scopes noted in descriptions).

**Rationale**: Stable identity survives re-plan; deps drive ready semantics.

**Alternatives considered**: Markdown `T###` as primary key written into `br` titles only — weaker for renames. Bulk `br create -f` without reconciliation — risks duplicates.

## Decision 5: `tasks.md` render content

**Decision**: Renderer (agent + optional script) produces:

1. Feature header + note that `br` is authoritative
2. Task checklist lines with: state checkbox, optional `[P]`, `br` id, title/description, story/phase tags
3. Dependencies / parallel-batch section
4. **Mermaid** `flowchart`/`graph` derived from `br` deps (`br dep list` / `br show --json` / `br graph --json` as available)
5. Regeneration overwrites projection sections; do not silently import manual markdown edits into `br` (report drift, refresh from `br`)

**Rationale**: Spec FR-007 / SC-001 / SC-008.

**Alternatives considered**: Keep stock Spec Kit tasks template as authority and only append Mermaid — still dual-write risk. Embed full `br graph` ASCII only — less portable for docs.

## Decision 6: Grilling placement

**Decision**: After initial graph + render: **optional** grill prompt. If graph has parallel-ready sets or cross-story deps → warn risk and **recommend** grill. Accepted answers mutate `br` first, then re-render. Declining is allowed and noted.

Reuse existing **grilling** / **grill-with-docs** skills; presets only mandate when/how to invoke them.

**Rationale**: Clarify Q2 (B+C).

## Decision 7: Implement lifecycle sync

**Decision**: `implement-br-task` append requires for each task unit:

1. Assert beads ready (same CRITICAL gate)
2. `br` claim/start (`br update … --claim` / in_progress)
3. Refresh `tasks.md`
4. On done: `br close <id> --reason "…"` then refresh `tasks.md`; remind `br sync --flush-only` when project requires git handoff
5. Partial failure → report which of `br` vs markdown is stale; never claim both current

**Rationale**: Spec US4 / FR-008; agents otherwise forget tracker updates.

## Decision 8: Agent vs CLI automation

**Decision**: v1 is **preset-driven agent guidance** plus small **pwsh helpers** for: beads readiness assert, optional Mermaid/task-list render from `br --json`. No new Agentic.Tool subcommand required unless render complexity forces it later.

**Rationale**: Cheapest safe delivery; branch-format proved preset+script pattern; Spec Kit packages already install presets.

**Alternatives considered**: Full `agentic-tool tasks-beads` module now — deferred. Spec Kit extension hooks — out of scope v1.
