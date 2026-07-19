---
title: Pipeline Plan Review — Findings & Improvements
status: applied — H1–H5 + M1–M7 fixed in the docs; L1/L2/L4/L6 folded in; L3/L5/L7 deferred to implementation
reviewed: pipeline-refactor.mdc, dotnet-code-style.mdc, agent-checkpoints.mdc
date: 2026-06-09
note: Spec Kit SDD backbone added 2026-07 — see pipeline-spec.md §0, skills/spec-kit/SKILL.md
---

# Pipeline Plan Review

Full recheck of the three blueprint docs. Verdict: **the plan is coherent and
implementable** — phases, lanes, coordinator model, checkpoints, and hardening all fit
together. The issues below are inconsistencies, gaps, and polish items found on a close
read, ordered by severity. None block implementation, but H1–H5 should be fixed in the
docs **before** `dartrepo-3g6` (SKILL.md rewrite) so the skill doesn't inherit them.

---

## High — fix before implementation

### H1. Sequence diagram contradicts the phase table

In Section 2's message flow:

- `C->>BA: Phases 1-2` returns "business Q&A + **REQ draft**" and is followed by
  "gate 1 + review" — but the REQ doc is **Phase 4**, and gate 1
  (`validate-requirements.ps1`) runs after Phase 4, not after grilling.
- **Phase 3 (PO check)** is missing entirely.
- **Phase 10** shows only "closeout + br sync" — the PR creation step is missing.
- `devops` and `tech-writer` don't appear, although Phases 6, 9, 10 involve them.

**Fix:** redraw the sequence diagram with Phases 1–2 (intake+grilling, no REQ), 3 (opt),
4 (REQ → gate 1), and add PO check, tech-writer fold-in at Phase 9, and PR at Phase 10.

### H2. Fast path gives the Tester no test basis

Fast path skips Phases 4–5, but Phase 8's input is "Code + **TDD**". With no TDD, the
Tester has nothing to test against.

**Fix:** state that in the fast lane the Tester works from the **bug's reproduction steps
+ acceptance criteria on the `br` issue** (regression test mandatory), not a TDD.

### H3. Branching and PR granularity are undefined

Phase 10 creates one PR from `feature/REQ-NNNN-slug`, but the per-task loop produces
multiple tasks and the old SKILL.md allowed "separate small PRs" for parallel tracks.
Also nothing says **when the branch is created**.

**Fix:** add a "Branching" note: coordinator creates `feature/REQ-NNNN-slug` at the start
of Phase 7 (or `fix/`, `chore/` for fast/short lanes); default is **one PR per
epic/feature**, with an explicit option for per-task PRs when the human prefers smaller
reviews. Short/fast lanes: `fix/dartrepo-xxx-slug` style.

### H4. Gate-running responsibility is ambiguous

Section 2 says the coordinator "runs `validate-*.ps1`, `run-dev-gate.ps1`,
`run-test-gate.ps1`", but step 7.8 has the **developer** running the dev gate, and the
Tester runs the test gate.

**Fix:** define two levels — agents **self-verify** with gates inside their phase (7.8,
Phase 8); the coordinator **re-runs the gate authoritatively** at the phase boundary and
only its result advances the pipeline. One sentence in Section 2 resolves it.

### H5. Gate-script updates are implied but never listed

Mandatory mermaid sections, the Edge Cases section, Open Technical Questions, and
Infrastructure sections are all "checked by the validate-* gates" — but Section 5
(files to update) never lists changing `scripts/validate-requirements.ps1`,
`validate-design.ps1`, or `validate-tasks.ps1`.

**Fix:** add a Section 5 bullet: extend the three validate scripts to grep for required
sections (Edge Cases, mermaid block, Open Technical Questions, Infrastructure,
traceability matrix). Also add `run-dev-gate.ps1` += secret-scan (R9 already says this,
but it belongs in the file list too).

---

## Medium — fix during implementation

### M1. Terminology drift: "orchestrator" vs "coordinator"

Frontmatter `owner: orchestrator`, Phase 3 owner "orchestrator + human", and a few Notes
still say "orchestrator". Since the coordinator is now a first-class agent, use
**coordinator** everywhere (the *skill* keeps its `sdlc-orchestrator` name as playbook).

### M2. Short flow has no Phase 1 — where do session/state come from?

Short flow starts at Phase 6, but checkpoints (`state.json`, lane record) and the
token-saving warning all assume an intake moment.

**Fix:** note that **every lane begins with a micro-intake by the coordinator** (lane
decision + `_code_agent/` session creation + `br` issue tag). For the short lane this is
a 2-minute step, not a full INTAKE doc.

### M3. INTAKE doc location and ownership

`INTAKE-NNNN.md` lands in `docs/sdlc/requirements/` (REQ territory) and is written by the
coordinator (Phase 1) but extended with Q&A by the BA (Phase 2) — slight clash with the
"one owner per artifact" spirit and with R8 single-writer.

**Fix:** either move it to `docs/sdlc/intake/INTAKE-NNNN.md`, or keep the path but state:
coordinator creates it, BA appends the Q&A section, coordinator remains the only writer
of *state* files. (R8 covers `state.json`/`br` only — clarify it doesn't apply to docs.)

### M4. Issue-close responsibility changed but not flagged as a migration

Current `developer.md` says "Tester closes after test gate passes"; the new model has the
coordinator close at Phase 10. Section 5 lists `developer.md` edits but not this
behavioral change in `tester.md`.

**Fix:** add `tester.md` to Section 5: remove issue-closing, hand results to coordinator.

### M5. Missing rollout task for code-style enablement

The beads rollout (steps 2–9 / `dartrepo-3g6`…`o6t`) has **no task** for the code-style
enablement work (`.editorconfig`, `TreatWarningsAsErrors`, `dotnet format` in CI,
source-gen JSON context) listed in Section 5.

**Fix:** create one more `br` task (e.g. "Code-style enablement: editorconfig + analyzers
+ format gate") under epic `dartrepo-f7n`, blocked by the rules task (`dartrepo-fkl`).
Note: this touches `src/` and CI — it's a **short-flow-ineligible** change; run it as its
own reviewable unit.

### M6. `artifacts.json` schema too narrow

Only `requirements/sdd/plan/test_report`. Missing keys the pipeline now produces:
`intake`, `tdd`, `adr`, `pr_url`.

**Fix:** extend the example schema in `agent-checkpoints.mdc`.

### M7. Helper-skill command table missing `metrics`

Section 5 says the checkpoint skill has `start/done/gate/resume/metrics`, but the table
in `agent-checkpoints.mdc` lacks the `metrics` row (R7 references it).

**Fix:** add `checkpoint metrics <session>` row.

---

## Low — polish / optional

### L1. `--squash` on `az repos pr create` only takes effect with `--auto-complete`

The example passes `--squash true` without `--auto-complete`. Harmless, but add a note
(or drop `--squash` and set merge strategy at completion time).

### L2. Loop-cap counting needs an attempt marker

R1 counts `gate_fail` events from `checkpoints.jsonl`; per-task counting is easier if the
checkpoint event carries `"attempt": N` (or `task` is already present — count per task).
Minor schema note.

### L3. Security shift-left

Phase 8.5 runs after testing. Cheap improvement: the TL code-review checklist includes a
1-line security pre-screen ("touches auth/token/storage? → flag for 8.5 early") so
security findings don't arrive after Tester effort is spent. Keeps 8.5 as the formal gate.

### L4. Coordinator model tier unspecified

R3 assigns tiers to all agents except the coordinator itself. Suggest: **standard** tier;
it routes and summarizes but doesn't deep-reason.

### L5. PR description as a template

Phase 10's PR description (artifacts links, closed issues, epic summary) repeats the epic
summary template — make `pr-description.md` part of the R4 template set so it's greppable
and consistent.

### L6. `decisions.md` vs grilling decisions overlap

Functional decisions (chosen + rejected options) belong to INTAKE/REQ docs; checkpoint
`decisions.md` should hold only *run-level* notes (lane override, skip reasons). One
boundary sentence in `agent-checkpoints.mdc` avoids duplicate records.

### L7. Frontmatter `status: proposal`

When implementation starts (first `br` task claimed), flip the three docs to
`status: accepted` so readers know the blueprint is live, not a draft.

---

## Consistency checks that PASSED

- Lanes vs eligibility vs security trigger — short flow correctly excludes everything
  that would trip Phase 8.5 or integration testing.
- Business/technical question separation is enforced consistently (Phase 2 vs Phase 6).
- Checkpoints vs beads vs graphify boundaries are clean and non-overlapping.
- Loopback caps (R1) cover all four loops in the diagrams.
- Context-scoping table covers all 8 specialist agents; matches the topology diagram.
- DoR/DoD bracket Phase 7 symmetrically; DoD aligns with the dev-gate + test-gate content.
- `dotnet-code-style.mdc` is internally consistent with AOT (no MediatR, source-gen JSON)
  and with `minimal-api-migration.mdc` (explicit precedence rule on conflict).
- Decision log matches the body text everywhere I cross-checked.

---

## Suggested order of fixes

1. Apply H1–H5 edits to `pipeline-refactor.mdc` (one pass, ~15 lines).
2. Apply M1–M7 (doc edits + one new `br` task for M5).
3. Fold L-items in opportunistically during the SKILL.md rewrite (`dartrepo-3g6`).
