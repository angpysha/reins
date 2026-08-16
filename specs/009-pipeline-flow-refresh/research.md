# Research: Pipeline Flow Refresh

**Feature**: `009-pipeline-flow-refresh`  
**Date**: 2026-08-07

## R1 — Machine-global workspace registry storage

**Decision**: File-backed JSON registry at  
`~/.agentic-pipeline/workspace-registry.json` (override via `AGENTIC_PIPELINE_HOME` /
`XDG_CONFIG_HOME/agentic-pipeline/` when set). Store **absolute paths + minimal
non-sensitive hints** only; resolve skills/stack/constitution/agents/packs live from
each workspace on dashboard open/refresh.

**Rationale**: Spec Option B freshness; Spec Kit docs and constitution favor local
file state; JSON matches existing `_code_agent` / manifest patterns; no cloud DB.

**Alternatives considered**:
- SQLite — stronger queries, heavier for v1 operator hub
- Per-repo peer lists — cannot realize one hub across trees
- Full metadata snapshot in registry — goes stale (rejected in clarify)

## R2 — Hand-added skill preservation on catalog refresh

**Decision**: On `apply` / catalog refresh, treat a skill directory as **package-owned**
iff its name is in the shipped catalog set (core `alwaysSkills` ∪ skills from applied
packs in the recommendation). Package-owned trees are overwritten. Unknown skill
directory names are **preserved**. Name collision (hand-added dir matching a catalog
name the refresh would write) → **skip overwrite**, report conflict; `--force` (or
named force list) required to clobber.

**Rationale**: Matches FR-006/FR-007 without a second overlay directory; detection is
deterministic from catalog membership.

**Alternatives considered**:
- Separate `skills-local/` overlay — clearer ownership, more sync/projection churn
- Content hash “was this edited?” — fragile; still need catalog membership for new
  package skills
- Never overwrite any skill — breaks catalog upgrades

## R3 — legacy-discovery removal

**Decision**: Remove legacy-discovery from live discovery: code-search priority becomes
**semantic MCP (codesearch / configured primary) → default tools**. Strip legacy-discovery
from `core/skills/code-search`, `core/SKILL.md`, adapt agents, verify messaging,
manifest template `legacy-discovery` / `legacy_discovery_out` requirements, and operator docs.
Ignore leftover `legacy-discovery-out/` if present.

**Rationale**: Spec US1; install already prepares codesearch; dual paths confuse
operators.

**Alternatives considered**: Keep legacy-discovery as optional tertiary — rejected by feature
input.

## R4 — Dashboard elevation & multi-workspace hub

**Decision**: Add `agentic-tool dashboard` (and keep `scripts/session-ui.ps1` as
deprecation shim). Hub home = registry workspaces; detail = informed list fields +
Spec Kit readiness + active/latest lane workflow run with resume/gate; sessions remain
per-workspace drill-down (007 parity). Read metadata live from disk; redaction rules
from existing session-ui.

**Rationale**: Clarify Options A/B for hub + fields + dashboard run control (FR-018a).

**Alternatives considered**: Chat/CLI-only workflow resume — rejected (grill B);
flat cross-repo session home — out of scope.

## R5 — Lane → separate Spec Kit workflows (big bang)

**Decision**: Ship five packages under `core/workflows/`:

| id | Lane |
|----|------|
| `pipeline-spike` | spike |
| `pipeline-micro` | micro |
| `pipeline-short` | short |
| `pipeline-fast` | fast |
| `pipeline-full` | full |

Install into target via apply/`specify workflow add --dev`. After human lane confirm,
coordinator **must** `specify workflow run pipeline-{lane}`. v1 steps: `command` +
`gate` + fixed `shell` only. Workflow `command` is the **sole** `/speckit.*` runner
(no double-dispatch). Fail → resume **same** run; no mid-run lane switch; no checklist
authoritative fallback (big bang).

**Rationale**: Spec US5 + grill decisions; Spec Kit workflow engine provides durable
run state (`.specify/workflows/runs/`); overlays cannot express five lane input
shapes cleanly.

**Alternatives considered**:
- Overlays on bundled `speckit` — cannot add inputs; weak for lanes
- One YAML + `switch` — workable but harder to review; separate packages preferred
- Phased cutover with checklist fallback — rejected (grill A big bang)
- Persona `prompt` steps in YAML v1 — deferred (grill B)

## R6 — Session ↔ workflow run twin

**Decision**: Extend `_code_agent/{session}/state.json` with:

```json
"workflow": {
  "id": "pipeline-short",
  "run_id": "662bf791",
  "status": "paused"
}
```

Update on start/resume/fail/complete. Dashboard and coordinator read this + Spec Kit
run dir for detail. One **active** workflow run per session (new run = explicit restart).

**Rationale**: FR-014; avoids dual sources of “what phase” without deleting Spec Kit
run state.

**Alternatives considered**: Only Spec Kit runs dir — weaker session resume UX; only
session state — loses Spec Kit resume semantics.

## R7 — Spec Kit CLI install + workspace init checks

**Decision**:
1. **CLI present**: `specify version` (or `specify check`) on verify/preflight;
   distinct error if missing.
2. **Initialized**: `.specify/` + workflow registry usable; if `spec_kit.enabled` and
   missing → install/adapt runs `specify init` with host from manifest (default
   cursor) when possible; else actionable failure.
3. Dashboard detail surfaces readiness enum:
   `ok | cli_missing | not_initialized | degraded_disabled`.

**Rationale**: FR-016–018; lane workflows require Spec Kit.

**Alternatives considered**: Document-only init — fails US6; always force init even when
disabled — wrong for explicit disable mode.

## R8 — Catalog refresh command surface

**Decision**: Keep `agentic-tool apply` as the refresh mechanism; document as **safe
catalog refresh** with preserve semantics. Optional later alias `upgrade` is
non-blocking for 009 if apply + docs suffice. Sync after apply continues to project
preserved skills.

**Rationale**: Apply already extracts catalog; changing semantics is enough for FR-005–009.

**Alternatives considered**: New `upgrade` command only — nicer UX, more surface; can
follow after apply preserve works.

## R9 — Complexity / constitution

**Decision**: Implementing 009 is itself a **full** (or short if sliced carefully)
pipeline feature. Product change that ships five workflows together is intentional
big bang (spec); **implementation tasks** MAY still be ordered (workflows → apply
preserve → dashboard → wiring) without violating release cutover. Hub-and-spoke
unchanged; workflows do not fan-out specialists.

**Rationale**: Constitution IV/V; grill no mid-run switch / no double-dispatch.
