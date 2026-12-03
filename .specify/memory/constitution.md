<!--
Sync Impact Report
- Version change: 1.2.1 → 1.3.0
- Modified principles: V. Cheapest Safe Lane — lane ids are read from the lane registry,
  not listed literally (spec 014); Definition of Ready lane-tag line, same wording
- Added sections: none
- Removed sections: none
- Templates / specs: core/rules/definition-of-ready.mdc (same wording), specs/014-dynamic-agent-dispatch
- Previous: 1.2.0 → 1.2.1 — I. Spec-Driven — feature directory vs git branch naming
  (branch-format preset / always-on skill); docs/agent-workflow, pipeline-spec, spec-kit skill, install.md
- Follow-up TODOs: none
-->

# AI Dev Pipeline Constitution

## Core Principles

### I. Spec-Driven Development (NON-NEGOTIABLE)

Every feature phase that has a matching `/speckit.*` command MUST run that command.
`spec.md`, `plan.md`, `tasks.md`, and this constitution are the **canonical** source of
truth. SDLC docs (REQ/SDD/TDD/TEST, ADRs, API contracts) MUST supplement and reference
Spec Kit artifacts — they MUST NOT contradict them.

`/speckit.analyze` (and `/speckit.checklist` when used) MUST run before the matching
pipeline gate; a gate MUST NOT pass on a red analyze. Feature **directories** live under
`specs/NNN-slug/` (and `.specify/feature.json`). When the Spec Kit branch-format preset is
installed, the **git branch** uses `{type}/{ISO-week}-{slug}` via the always-on
`branch-format` skill and MUST NOT be assumed equal to the spec directory name. If Spec Kit
is unavailable, agents MUST state **SPEC-KIT DEGRADED**, fall back to hand-written SDLC docs
under the session folder, and keep the same gates.

**Rationale:** Spec Kit keeps requirements, design, and tasks machine-checkable and
aligned across agents and chats.

### II. Human Review Mandatory

Agents propose; humans dispose. Every phase boundary MUST end with:

```text
agent produces artifact/code → gate script passes → HUMAN REVIEW → advance
```

Agents MUST present changes for review and wait for **explicit human approval** before
treating work as done, advancing a phase, or closing a tracker issue. Agents MUST NOT
auto-merge, auto-commit, or push unless the human explicitly asks in that message.
Gate scripts and tests passing are necessary but **not sufficient** — they support
human review; they do not replace it.

**Rationale:** Human review is what separates agentic engineering from vibe coding.

### III. Manifest & Pack Composition

Stack behaviour MUST come from `pipeline.manifest.json` and **packs** — never from
hardcoded paths, build/test commands, or agent assumptions in core. Core remains
stack-agnostic; packs overlay rules, skills, and agent behaviour. Adapt MUST confirm
packs/agents/features with the human before `agentic-tool apply`.

**Rationale:** One pipeline installs into many repos; project specifics live in one
manifest contract.

### IV. Hub-and-Spoke Orchestration

Specialist agents talk only to the **coordinator**. Specialists MUST NOT call each
other or expand into unbounded multi-agent fan-out. The coordinator proposes the lane
(Principle V), routes work after human confirm, runs authoritative gate re-checks at
phase boundaries, and owns checkpoints under `_code_agent/`.

**Rationale:** Hub-and-spoke keeps context small, scoped, and reviewable.

### V. Cheapest Safe Lane & Reviewable Units

The coordinator MUST **propose** the **cheapest safe lane** (a lane id from the lane registry)
with rationale and alternatives. The human MUST **explicitly confirm** (or override)
the lane before work advances past proposal. Agents MUST **never** silently select or
tag a lane on their own. If the human requests a heavier lane than needed, the
coordinator MUST warn before proceeding. Work MUST ship in small, reviewable units —
one tracker task / one logical change at a time. Prefer the simpler approach; complexity
MUST be justified in the plan's Complexity Tracking table when it violates a
Constitution Check gate.

**Rationale:** Token cost and review quality both degrade with oversized batches and
oversized process; lane choice is a human disposal (Principle II).

## Quality Gates & Definition of Ready

Pipeline gate scripts in `pipeline.manifest.json` → `gates.*` are authoritative machine
pre-checks. Agents MAY self-verify inside a phase; the coordinator MUST re-run the gate
at the phase boundary.

A task MUST NOT enter Phase 7 (implementation) until **Definition of Ready (DoR)** holds:

- Acceptance criteria present on the tracker issue
- Edge cases listed (from grilling / clarify)
- File map feasible — no "TBD" implementation paths
- No blocking open technical questions
- Infrastructure impact known when applicable
- Lane tagged: `flow: <lane>` where `<lane>` is a lane id from the lane registry

DoR failure → loop back to planning (Team Lead), not silent implementation.

## Security & Secrets Discipline

- MUST NOT put secrets, PATs, passwords, or private keys in `spec.md`, `plan.md`,
  `tasks.md`, constitution, SDLC docs, commits, or chat logs.
- Auth for Azure DevOps and similar tools MUST use env/Keychain patterns — never paste
  credentials into agent context.
- Security-reviewer phase (8.5) MUST run when auth, secrets, or data-exposure surface
  changes.

## Issue Tracker Discipline

When the project tracker is beads (manifest `tracker.type: beads` or equivalent):

- Agents and humans MUST use the **`br`** CLI (beads_rust) for all beads issue commands.
- Agents MUST **never** use **`bd`** (legacy beads CLI) — it is not supported.
- If docs, memory, skills, or another agent suggest `bd`, the operator MUST correct to
  `br` before running anything.
- Triage robots MAY use **`bv`** alongside `br` (`bv --robot-triage`, `bv --robot-*`).
- Planning, per-task implementation tracking, and closeout MUST go through `br` when
  beads is the configured tracker.
- **Client install:** `agentic-tool install` / `apply` / `sync` MUST project `beads.mdc`
  and agent personas that restate this hard lock into the target repository and host
  folders so every specialist on the client follows **`br` only**.

**Rationale:** Mixing `br` and `bd` corrupts workflow assumptions and breaks the
pipeline’s beads hard lock (`core/rules/beads.mdc`).

## Governance

This constitution supersedes conflicting informal practice for work in this repository.
Amendments MUST:

1. Update `.specify/memory/constitution.md` via `/speckit.constitution` (or equivalent)
2. Bump **Version** using semver: MAJOR = incompatible principle removal/redefinition;
   MINOR = new principle/section or material expansion; PATCH = clarifications/typos
3. Set **Last Amended** to the amendment date (ISO `YYYY-MM-DD`)
4. Propagate changes to dependent templates (plan/spec/tasks) and note impact in the
   Sync Impact Report comment at the top of this file

Compliance review: every PR and phase gate review MUST verify work against these
principles. Runtime guidance lives in `README.md`, `docs/agent-workflow.md`, and
`docs/reference/pipeline-spec.md`. Complexity that violates a Constitution Check MUST
be recorded in the plan's Complexity Tracking table or the change MUST be simplified.

**Version**: 1.3.0 | **Ratified**: 2026-07-19 | **Last Amended**: 2026-11-19
