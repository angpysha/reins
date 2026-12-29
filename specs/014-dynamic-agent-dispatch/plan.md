# Implementation Plan: Dynamic Agent Dispatch and On-Demand Workflow Loading

**Branch**: `feature/46-dynamic-agent-dispatch` (Spec Kit dir: `014-dynamic-agent-dispatch`) | **Date**: 2026-11-17 | **Spec**: [spec.md](./spec.md)

**Input**: [spec.md](./spec.md), spike [research.md](./research.md), [ADR 0006](../../docs/adr/0006-engine-driven-step-cards-role-registry.md), binding decisions D1–D13 from the operator.

## Summary

Lanes become discovered packages (`workflow.yml` + `lane.yml`). Agents declare roles, and
`apply` resolves them into a generated `.agents/registry.json`. A catalog-shipped Spec Kit step
type `agent` pauses the engine at each agent step. From then on the orchestrator loops on
`reins step next` → dispatch into an isolation unit → `reins step done`. It never
reads engine state or working artifacts. Each dispatch is a run record under
`_code_agent/{session}/runs/{key}/`. Pack overlays become instruction modules that agents load
on demand. Delivery comes in five increments (A–E; E adds root-cause evidence and a layered code map), and every increment leaves the five lanes
working.

## Technical Context

**Language/Version**: F# / .NET (`src/Agentic.Tool`); Python 3.12 for the `agent` step only (runs in-process with `specify`); PowerShell 7 (`scripts/verify-pipeline.ps1`); Markdown/YAML catalog content.

**Primary Dependencies**: Spec Kit `specify` 0.16.4 workflow engine (custom steps, `if`/`do-while`/`fan-out`/`fan-in`, overlays; research E2–E6); existing `ToonEncode.encodeJsonString` for compact output; `br` (011) for the task graph.

**Storage**: Files only. Catalog: `core/workflows/*/`, `packs/*/`, `speckit-tools/steps/agent/`. Project: `.agents/registry.json`, `.agents/agents/<agent>/{skills,modules}/` (generated copies) with `.agents/agents/<agent>/modules/INDEX.md`, `.agents/custom/skills/` (user skills, proposed), `.specify/workflows/steps/agent/`. Session: `_code_agent/{session}/{state.json,events.jsonl,runs/}`.

**Testing**: No test project exists in the repo (no `tests/`, one `.fsproj`). Validation is fixture projects, `reins verify`, and the per-increment Validation steps below. Spike workflows (research Appendix B) are reused as engine fixtures.

**Target Platform**: macOS / Linux / Windows (Windows engine behaviour not exercised; research "Not verified").

**Project Type**: CLI tool, catalog of agents/skills/workflows, and a Spec Kit custom step.

**Performance Goals**: `step next` / `step done` < 1 s excluding engine resume; coordinator always-loaded text ≤ 190 lines (SC-001: 70% off ~637 = `coordinator.md` 179 + `sdlc-orchestrator/SKILL.md` 458).

**Constraints**: Step Python < ~100 lines, no business logic, never raises (engine does not catch `execute` exceptions, research "Not verified"). Shell strings stay fixed (FR-022). Every human gate is kept (FR-023).

**Scale/Scope**: 5 lanes, 10 core agents, 9 roles, 8 packs (5 overlay files, 201 lines), 4 host adapters.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- [x] **I. Spec-Driven**: `/speckit.*` commands still run, inside the dispatched agent (D4). `spec.md`/`plan.md`/`tasks.md` stay canonical.
- [x] **II. Human Review**: All gates are kept, and lane confirm is unchanged. ⚠ The full-lane security gate becomes conditional (see Complexity).
- [x] **III. Manifest & Packs**: Pack guidance moves into pack-owned modules. The dispatch switch lives in the manifest.
- [x] **IV. Hub-and-Spoke**: Only the orchestrator dispatches. Fan-out is bounded by `max_concurrency` and dispatched from the hub. Agents never call each other.
- [ ] **V. Cheapest Safe Lane**: The principle text and the DoR `flow:` tag hard-code the five lane ids (`constitution.md` §V, DoR). That conflicts with FR-001 (see Complexity).
- [x] **DoR**: Spike done. Remaining unknowns are entry criteria of B/D, not blockers for A.
- [x] **Secrets**: Briefs and handoffs carry paths only. No credentials in cards.
- [x] **Tracker**: `br` stays canonical (D7). No `bd`.

**Post-design re-check**: Passes, with the Complexity entries below.

## Project Structure

### Documentation (this feature)

```text
specs/014-dynamic-agent-dispatch/
├── spec.md  research.md  plan.md  data-model.md
└── contracts/
    ├── registries.md                    # lane package, role registry, verify checks
    ├── agent-step-and-cli.md            # agent step type, card/brief, handoff, orchestrator CLI
    ├── run-tracking.md                  # run record, events, tracker mirror, stale
    └── instruction-modules-and-hosts.md # modules, index, overlay migration, host adapters
```

### Source Code (repository root)

```text
core/workflows/<lane-wf>/lane.yml                 # A: new sidecar x5
core/workflows/<lane-wf>/workflow.yml             # A: +role on command steps; D: rewritten as agent steps
core/workflows/pipeline-micro/workflow.agent.yml  # B only: agent-step variant behind switch; removed in D
core/workflows/README.md                          # D: lane table generated
core/agents/*.md                                  # A: +roles frontmatter; C: thinned to role/contract/invariants/index pointer
core/agents/coordinator.md                        # D: kernel (preflight, bind, proposal, step loop, gates, invariants)
core/skills/sdlc-orchestrator/SKILL.md            # D: phase guidance split into role modules; lane tables generated
core/skills/<role>-<topic>/SKILL.md               # C: phase guidance as modules (applies_to)
core/skills/agent-reconcile/SKILL.md              # A: hardcoded core list -> registry
packs/<pack>/agents/*.overlay.md                  # C: removed
packs/<pack>/skills/<pack>-<role>/SKILL.md        # C: migrated overlay content as modules
packs/<pack>/pack.json                            # C: agent_overlays -> modules
packs/<pack>/workflows/overlays/*.yml             # D: optional lane overlays (FR-019)
speckit-tools/steps/agent/{step.yml,__init__.py}  # B: custom step (from research Appendix A)
speckit-tools/packages.yml                        # A: speckit_verified range (FR-043)
core/footprint.yml                                # A: caps + pre-014 baseline (FR-049), new file
src/Agentic.Tool/Lanes.fs                         # A: discovery, lane.yml parse, `lanes` CLI
src/Agentic.Tool/Roles.fs                         # A: frontmatter roles, resolution, registry.json writer
src/Agentic.Tool/Steps.fs                         # B: step next/done, card enrich, brief, handoff validation
src/Agentic.Tool/Runs.fs                          # B: run records, events, stale, tracker mirror, `runs`
src/Agentic.Tool/Modules.fs                       # C: module scan, per-role index, overlay migration
src/Agentic.Tool/Recommend.fs                     # A: remove `lanes` (L26) and `coreAgents` (L10-20) literals
src/Agentic.Tool/Apply.fs                         # A: installLaneWorkflows from discovery (L561-580); B: install step; C: drop appendOverlay (L123-132)
src/Agentic.Tool/Checkpoint.fs                    # A: lane from registry, not "pipeline-" prefix (L600-607); no default lane "full" (L128)
src/Agentic.Tool/OverlayPreserve.fs               # C: strip pack overlay sections before local-overlay merge (L492-511)
src/Agentic.Tool/HostDetect.fs                    # D: add copilot/gemini/opencode host kinds (L8-32)
src/Agentic.Tool/Help.fs, Program.fs              # A/B: new verbs; remove lane literal (Help.fs L72)
scripts/verify-pipeline.ps1                       # A: laneIds literal (L280) -> registry; new checks
scripts/sync-to-host.ps1                          # D: host list (L22, L47-49) for new hosts
docs/reference/pipeline-flows.md                  # D: §1 and §5 tables generated between markers
.specify/memory/constitution.md                   # A: amendment (human-approved), see Complexity
```

**Structure Decision**: Add one F# module per registry or runtime concern so each increment touches its own files. The step Python stays a catalog asset under `speckit-tools/`, beside the other Spec Kit packages.

## Increments

Each increment ships on its own. Existing lanes keep running unchanged until D rewrites them.

### A. Registries only (no runtime behaviour change)

- **Entry**: none.
- **Scope**:
  - Add `lane.yml` x5.
  - Discover lanes across the three layers.
  - Add `reins lanes`.
  - Add `roles:` frontmatter on core agents.
  - Have `apply`/`update` write `.agents/registry.json`.
  - Add `role:` to existing `command` steps. SRC: the engine defaults `type` to `command` (engine.py:368), and the command `validate()` ignores unknown keys (steps/command/__init__.py:231-280).
  - Add the A-rows of [verify-checks](./contracts/registries.md#verify-checks).
  - Remove the literal lists: Recommend.fs L10-20 and L26, Apply.fs L566, verify-pipeline.ps1 L280, Help.fs L72, Checkpoint.fs L600-607.
  - Declare the verified Spec Kit range, and correct the lane packages' declared floor from `>=0.8.5` to `>=0.15.1` (they use `verdict_input`).
  - Add the `budgets` block to the `lane.yml` schema (V14), and static footprint + caps in `verify` (V15, `core/footprint.yml` new). Record the pre-014 baseline once (coordinator 179 + playbook 458 = 637 lines).
  - Amend the constitution, with human approval.
  - Add tool-requirements data (required/optional per lane/role, platforms), `reins tools check` with health probes and the status file, and run it inside `verify` (FR-065–067, FR-072–074). It does not block a running pipeline yet.
- **Exit**: Adding a fixture lane package needs zero source edits. `registry.json` role→agent equals today's routing table (`coordinator.md` L162-169). The lane proposal card text is unchanged for the five ids.
- **Closes**: FR-001–005, FR-007–009, FR-021 (metadata, roles, ambiguity), FR-043, FR-045 (schema), FR-049, FR-066, FR-067, FR-072, FR-074, FR-065 (listing in `verify`, A rules only), FR-073 (tool check part), SC-003 (A part).
- **Validation**:
  1. Build, `reins apply` on a fixture, `verify` green.
  2. Drop `fixture-lane/` (workflow.yml + lane.yml) into the fixture catalog → `reins lanes` lists it, apply installs it, `verify` green.
  3. Delete `cost_rank` from it → `verify` fails naming the package and the field.
  4. Add a second core agent with `roles: [implement]` → `verify` fails naming the role and both agents.
  5. Add `.agents/agents/flutter-dev.md` with `roles: [implement]` → `registry.json` shows `implement → flutter-dev (project)`.
  6. `grep -rnE "pipeline-(spike|micro|short|fast|full)|\"spike\"" src scripts` → no hits outside lane packages.
  7. `verify` prints the footprint table; set the cap of `coordinator.md` below its length → `verify` fails naming the file. Baseline (637 lines) is recorded.
  8. `grep -rn ">=0.8.5" core/workflows` → no hits; `>=0.15.1` in all five lane packages.
  9. `tools check` on a fixture: all required tools pass and the status file has timestamp and commit; stub a required tool as missing → names it and an OS-specific fix command; a tool with no build for the OS → "not available on this OS" (not "not installed"); `verify` runs the same check and flags a required tool whose default provider lacks a build for a supported OS.
  10. Steps 1–9 are run on both macOS and Windows (SC-022).

### B. `agent` step + step loop on `micro`, behind a switch, Claude Code

- **Entry**: A shipped. Re-run research E2 and E5 with `context.inputs["session"]` (StepContext.inputs, SRC base.py:48) and the acceptance-stamp rule (see [contract](./contracts/agent-step-and-cli.md)).
- **Scope**:
  - Ship and install `speckit-tools/steps/agent/`.
  - Add `step next`, `step done` and `runs`.
  - Add run records and events, plus a `br` status check (beads) or skip (none).
  - Add `pipeline-micro/workflow.agent.yml`, installed when the manifest sets `orchestration.dispatch: "agent-steps"` (default `"legacy"`).
  - Add the Claude Code adapter.
  - Add the coordinator step-loop section, guarded by the switch.
  - Make legacy runs resumable through `step next` gate cards.
  - Add the `step next` refusal on a failed required tool, `degraded` runs, the override command, the Claude Code hooks (session start, pre-edit block, post-tool usage log) installed add-only by `apply`, the usage log and the `step done` usage checks (FR-068–FR-071, FR-073).
  - Add run metrics (FR-044), the budget status line in `step next` with the checkpoint-on-`over` rule (FR-046), handoff-budget refusal in `step done` (FR-047), and `runs --report` (FR-048).
  - Add model tiers (FR-088–FR-092): tier per role in the registry, tier (and resolved model) on the step card, consecutive-refusal counter per step, escalation to `strong` after N refusals then a stop for the human, escalations in the run record and `report.md`, `verify` warning on hosts without per-run model selection. Add the `step done` refusal for a diff outside the task's declared file set (FR-095).
  - Add the wrong-workspace guard (FR-097–FR-101, SC-028): workspace card on every human message, mechanical mismatch check, edits and `step next` blocked until the human confirms. The judgment-only part (FR-101) stays an instruction and `verify` lists it as partly enforced. Prompt-submit hooks are verified for Claude Code only (A11).
- **Exit**: A micro session completes on Claude Code with the switch on. A fan-out fixture (research B5) surfaces 3 cards in one `step next`. Interrupting and resuming from `runs` works. Switch off → today's behaviour byte for byte.
- **Closes**: FR-006 (micro), FR-010–014, FR-016, FR-022, FR-025–030, FR-031 (beads/none), FR-032, FR-038–042, FR-039 (verify rule), FR-024 (Claude Code), FR-044, FR-046–048, SC-009, SC-011, SC-012, SC-013, SC-002/SC-008 (micro), FR-068–FR-071, FR-073 (hooks), SC-019, SC-020, FR-088–092, FR-095, SC-026.
- **Validation**:
  1. Switch on, `apply`, start a micro session, confirm `micro` → `step next` starts the engine and returns the `specify` card.
  2. Each `step next` returns one card. `runs/<key>/brief.md` contains only paths. The dispatch log shows one `step next` before each dispatch.
  3. Write an invalid handoff → `step done` exits non-zero, the run is `rejected`, the engine is still paused, and `attempt` is incremented.
  4. Kill the subagent mid-run, wait past `stale_after` → `runs` shows `stale`.
  5. Open a fresh chat and run `runs` then `step next` → the same card is re-issued. No new engine run.
  6. Fan-out fixture with `max_concurrency: 3` → 3 cards. `step done` for 2 of them does not resume the engine; the 3rd does.
  7. Every `card.json` has a run record in `closed|failed|stale` (SC-011).
  8. Resume a session started before B → it finishes on its persisted legacy `workflow.yml`.
  9. Handoff over `handoff_tokens` → `step done` refuses, `attempt`+1, `budget_exceeded` event. Artifact over its line budget → accepted, `budget_warning` event.
  10. (budgets) Fixture with `orchestrator_tokens` below the kernel size → `step next` prints `over` and the orchestrator checkpoints. `runs <s> --report` writes `report.md` with the three parts and no prose; the over-budget step is visible in it (SC-012, SC-013).
  11. (tool gate) Stub a required tool as failing → `step next` issues no card and names the tool and fix command; stub an optional one → run is `degraded` and named in `report.md`; override command → event with reason, shown in `report.md`; edit of tracked source by the orchestrator with no open run → blocked by the hook; `fix` run with no recorded `query`/`structural` call → refused unless degraded. Run on both macOS and Windows (SC-022).
  12. (model tier, FR-088–092) A `simple` role's card shows `tier: simple` and its model; two refusals at `simple` → the next card shows `tier: strong` and the strong model, with `run_escalated` in `events.jsonl`; one more refusal → `step next` gives no card, `human_stop` event names the step; `step next --retry KEY` resets to attempt 1 at the starting tier.
  13. (FR-095) A handoff whose diff touches a file outside the card's `declared_files[]` → `step done` refuses naming the file, `attempt`+1; with none declared → accepted and `files_check: skipped` in `run.json`.
  14. (wrong workspace, SC-028) A prompt naming a ticket id of no open session → `prompt-submit` writes the notice; `pre-edit` blocks a tracked edit and `step next` exits 1; after `workspace confirm` both pass and `workspace_confirmed` is in `events.jsonl`.
  15. (hooks stand down) With no agent-step session in progress (none open, or only legacy ones) → `pre-edit` allows a main-session tracked edit and `post-tool` writes no `usage.jsonl`; `prompt-submit` still prints the card but raises no notice while a legacy engine run is in progress, and with the switch `legacy` all four print and write nothing. With an agent-step session in progress → a tracked edit with `agent_id` is allowed, without it blocked.
  16. (switch off) With `legacy`, the installed `.specify/workflows/pipeline-micro/` is byte-identical to an install made with the key absent, holds no `workflow.agent.yml` and no `steps/agent/`; `.claude/settings.json` keeps a pre-existing user hook across `apply` and `update` and holds none of ours.

### C. Instruction modules, overlay migration, thin agents

- **Entry**: A shipped. B is not required.
- **Scope**:
  - Move each `packs/*/agents/*.overlay.md` into a pack module.
  - Move phase guidance from `developer.md`/`team-lead.md` into core modules.
  - Generate a module index per agent, `.agents/agents/<agent>/modules/INDEX.md`, and copy each module into the folders of the agents that serve a role in its `applies_to` (owner, 2026-11-24).
  - Remove `appendOverlay`.
  - Migrate already-appended agent files while preserving `## local overlay` (012).
  - Add the `handoff.modules_loaded` field.
  - Add the module verify checks.
  - Third-party skills (FR-075–FR-081): manifest reader and hash check in `verify` (`core/vendored.yml`), the `skills outdated` / `skills update` verbs, per-skill metadata (roles, when needed) replacing `alwaysSkills` in `Apply.fs`, and an always-loaded footprint row (bytes, est. tokens, cap) next to the existing footprint table.
  - Run-only skills (FR-082, FR-083): `azure-devops-cli` and `spec-kit` leave agent definitions and always-apply rules and are copied into each declaring agent's folder (`.agents/agents/<agent>/skills/`) and named by that path on the step card of the role that needs them (`infra`; Spec Kit roles); mechanical parts (`create-pr.ps1`, `specify` readiness) become shell steps. `sdlc-orchestrator` is removed in D with the kernel; until then it is still installed.
  - Skill and module placement (FR-084–FR-087, FR-102; per-agent folders, owner 2026-11-24; modules are always `run_only`, in `.agents/agents/<agent>/modules/<module>/`): per-skill class `run_only` / `user_command` in the metadata; `Apply.fs` install path split (`run_only` to real copies, no symlinks, in `.agents/agents/<agent>/skills/<skill>/`, one folder per agent that declares the skill, never in a host skill directory or a shared folder; `user_command` stays in the host directory with the host marker); `apply` removes tool-owned copies of skills no longer declared and reports hand-added files; `verify` checks for a `run_only` skill in a host or shared directory, a copy whose hash differs from the catalog source, an undeclared skill in an agent folder, a missing marker, a missing class or role binding; `step next` lists only skill and module paths under the dispatched agent's folder and refuses a card with a path outside it. A skill has exactly one class and is never installed in both places. Open item: the class of `core/skills/spec-grilling/SKILL.md` (currently `disable-model-invocation: false`) must be chosen in C, one class only; not decided here. Note: the `alwaysSkills` literal in `Apply.fs` is replaced by the metadata.
  - User skills (FR-103–FR-106, owner 2026-11-24): `skills add|bind|remove|list` with the wizard (interactive, or `--all-roles` / `--roles` and `--class`), source in `.agents/custom/skills/<skill>/`, binding in `.agents/custom/skills.yml` with a wildcard for all roles, add-time checks (name, description, collision, size in tokens), `apply` after binding, and a `verify` report for a hand-dropped skill that names `skills add`.
  - Done ahead of C in this change (unverified until `verify` covers it): four skills vendored at v1.3.2 with licence and manifest; `spec-grilling` added.
- **Exit**: No agent file contains `## <pack> overlay`. Agent files are ≥50% shorter on average. In a two-pack fixture an implement run loads only the touched pack's module.
- **Closes**: FR-033–037, FR-075–081, FR-084–087, FR-102–106, SC-010, SC-023, SC-024, SC-025, SC-029, SC-030.
- **Known gaps carried to D** (decision Q-C8 amendment, 2026-11-24): `spec-kit` stays `user_command` in the host skill directory until D, because the always-apply rule, `AGENTS.md.template`, `coordinator.md` (`roles: []`, no agent folder) and `scripts/verify-pipeline.ps1` read it by its `.agents/skills/spec-kit/` path and the legacy lanes must keep working. Skills that host scripts run by a fixed path outside an agent run (`sdlc-orchestrator`, `checkpoint`, `codesearch-install`, the pack skills with `scripts/`, and others) stay `user_command` in the host directory until D moves those callers; `azure-devops-cli` is the one `run_only` skill with stable copies at `.agents/scripts/<skill>/`. See "C deviations and not covered" in [tasks.md](./tasks.md).

**Skill footprint baseline (2026-11-20)** (est. tokens = bytes/4)

| Measure | Bytes | Est. tokens |
|---------|-------|-------------|
| Four skills + format files, local vs upstream v1.3.2 | 14,931 vs 10,860 | - |
| "Read first" chain, local `grill-with-docs` (+ grilling, domain-modeling, spec-kit) | 18,162 | ~4,540 |
| Same chain, upstream (grill-with-docs, grilling, domain-modeling) | 5,670 | ~1,420 |
| Always-loaded: 7 `alwaysApply` rules (10,263) + 21 skill descriptions (~5,360) | ~15,600 | ~3,900 per session (host reload per turn UNVERIFIED) |
| All `core/skills/*/SKILL.md` / `core/agents/*.md` | 116,977 / 43,857 | - |
| Largest skills: sdlc-orchestrator / azure-devops-cli / spec-kit | 22,446 / 10,708 / 8,440 | - |
- **Validation**:
  1. Fixture applied with catalog 0.10.0 plus ios-native and node-typescript, with user text under `## local overlay` → `update`. User text is preserved, both `## <pack> overlay` blocks are gone, and the modules are in the index.
  2. `verify` flags a module with an empty or over-long `description`, a module missing from its agent's folder or index, or a module outside agent folders.
  3. Swift-only task → `handoff.modules_loaded` contains the ios module and no node module.
  4. `wc -l core/agents/*.md` against the A baseline shows ≥50% average reduction.

### D. All lanes on agent steps, kernel, generated docs, second host

- **Entry**: B and C shipped.
- **Entry spikes**, appended to research:
  - (a) A gate inside an `if` body on replay, after approve.
  - (b) A `fan-out` and an `if` nested in a `do-while` (id grammar, batch resume).
  - (c) `fan-out.items` from a handoff list (expression lists are SRC only).
  - (d) Whether `if` step output records the branch taken (for `step_skipped`).
  - (e) Headless invocation on the second host.
- **Scope**:
  - Rewrite spike, short, fast and full per D11 (security `if` on `steps.<planning>.output.touches_security`, converge `do-while` with cap, then an escalation gate, implement `fan-out` over `parallel_tasks`).
  - Make `workflow.agent.yml` the only `workflow.yml` and remove the switch.
  - Cut the coordinator kernel to ≤190 lines.
  - Split `sdlc-orchestrator` into role modules.
  - Generate the lane and phase tables and add the drift check.
  - Add pack lane overlays.
  - Add host adapters for Copilot, Gemini and OpenCode, at least one of them proven.
  - Add the Cursor adapter.
  - Mirror to AzDO/GitHub trackers, or defer it (open question Q3).
  - Fix P4/P5 in docs.
  - Tune `budgets` for all five lanes from B metrics; generated lane docs are visual-first (FR-050).
  - Parallel safety (FR-093, FR-094, FR-096): declared file set per `parallel_tasks` item in the planning handoff, overlap check before batch dispatch (overlapping tasks run sequentially), one combined test run after the batch. The out-of-set diff refusal (FR-095) can land in B because `step done` is built there. Validation: a fixture with two overlapping tasks gets sequential cards (SC-027).
  - Add hooks for the second host (where it supports them) and complete the `verify` enforcement-point listing for all mandatory rules (FR-065, FR-069, SC-021).
- **Exit**: All five lanes run end to end with the same gate set. `verify` drift = 0. The same implement brief passes on Claude Code plus one headless host. Cursor runs micro and short.
- **Closes**: FR-006 (all), FR-015, FR-017–020, FR-021 (doc drift), FR-023, FR-024, FR-031 (other trackers), FR-041 (lanes), FR-045 (tuned), FR-050, FR-065 (complete), FR-069 (second host), FR-093, FR-094, FR-096, SC-027, SC-021, SC-022, SC-001, SC-002, SC-004–008, SC-014.
- **Validation**:
  1. `verify` regenerates `pipeline-flows.md` §1 and §5 in memory and diffs them → 0.
  2. Full lane without auth changes → `step_skipped` event for `security` with its reason, and no human click.
  3. A converge handoff with `remaining: 2` loops back. At the cap it hits the escalation gate.
  4. A planning handoff with `parallel_tasks: [a,b]` → two implement cards, two runs.
  5. A pack overlay inserting a step → `specify workflow resolve` attributes it to the pack.
  6. The same `brief.md` on Claude Code and on the second host both produce a conforming handoff.
  7. Cursor host: micro and short complete.
  8. Coordinator kernel `wc -l` ≤ 190.

#### D status (2026-11-27, after T099, five retests and fix rounds 1–5; retest 5 passed except a dead end after `step close` and a restart, fixed afterwards (a `--spec` restart reopens the session) and checked by the fixer only, 546 tests; T101 open; see tasks.md "D retests and fix rounds 2–5" and "D known gaps after hardening")

| Scope item | State |
|---|---|
| Rewrite spike, short, fast, full on agent steps; `workflow.agent.yml` removed; switch `orchestration.dispatch` removed (key ignored) | shipped. Converge uses a `while` loop (`converge-loop`, cap 3), not `do-while` |
| Implement `fan-out` over `parallel_tasks`, overlap check, batch test, `test`/`security`/`docs` agent steps | shipped (Q8) |
| `closeout` (role `infra`) after the last human gate in every code lane | shipped (not in the original scope; module `closeout-pr`) |
| Kernel cut: `coordinator.md` 189 to about 99 lines; `sdlc-orchestrator` 458 to 35 lines (thin `user_command` entry); `sdlc-gates` and `closeout-pr` modules; `spec-kit` is `run_only` | shipped (closes the C gap Q-C8) |
| Generated lane docs and V12 drift check (`reins lanes --doc [--write]`); P4/P5 text removed | shipped. Mermaid output of the generated docs never rendered (UNVERIFIED) |
| Pack lane overlays, `packs/<pack>/workflows/overlays/<workflow>/<pack>-<name>.yml`, composed by V9 | shipped |
| Host adapters: Copilot, Gemini, OpenCode rows (`unverified`), Claude proven; hooks for every Claude project; Copilot hooks not installed | shipped; no live run of any non-Claude adapter |
| Cursor adapter | not built: waived by the owner (Q4); a Cursor-only project gets a refusal |
| Tracker mirror for AzDO/GitHub | deferred (Q3) |
| Tune `budgets` from B metrics | not done: budgets are estimates, flagged in each `lane.yml` |
| Enforcement listing for all mandatory rules (SC-021) | shipped: each rule in `core/enforcement.yml` has `enforcement: full\|partial\|instruction` (and `gap` for `partial`) |
| V13 (gate set against the previous catalog) | dropped: there is no V13 in `Verify.fs` and no row in `contracts/registries.md` (its `verify:<id>` names are V1–V12, V14–V18, `tier`, `tools`, `hosts`). V9 protects gates from overlays and lane packages; nothing compares with the previous catalog. The lane-doc drift check is V12 (shipped) |
| Validation 7 ("Cursor runs micro and short") | waived with Q4 |
| Validation 6 (same brief on a second host) | not run live (T101) |

Overlay path: `packs/<pack>/workflows/overlays/<workflow-id>/<pack>-<name>.yml` (earlier text of this plan and registries.md said `.../overlays/<workflow-id>/*.yml` without the id rule). The engine has one overlay tier, so the pack is named by the overlay id prefix `<pack>-`.

### E. Evidence and code map

- **Entry**: B done for evidence fields in the handoff and `step done` refusals; C done for modules (code-map guidance ships as modules). The spike (first item) can start in parallel with B; the rest waits for B and C.
- **Scope**:
  1. **Spike** (appended to research): build the `map` with graphify and with SCIP on two repos (this repo for F#, one TypeScript repo). Compare language coverage, slice-ability, build time, staleness handling, licence. codebase-memory-mcp is an optional third. Output: the `map` provider decision and the slice format.
  2. Semantic-layer evaluation (same spike): 50–100 real natural-language queries on our own repos (this repo for F#, one TypeScript repo); compare the current MiniLM-384 default against one code-trained model, with and without hybrid; record hit rate at top 5 and indexing time. Vector size is not a variable. See research.md "Semantic layer: model and vector size".
  3. Manifest `code_search` layers (`map`, `query`, `structural`, `fallback`) with per-provider languages; `code_search.primary` kept as an alias of `query`.
  4. `reins map build|status` verbs (names proposed); map stored under the project's agent state, stamped with its commit; rebuild or `stale` flag against HEAD.
  5. Slice generation in `step next`: `runs/<key>/map-slice.md` (the spike's name), referenced from the brief, counted in `brief_tokens`, marked `approximate` with its commit.
  6. `work_kind` on the card; `diagnose` step inserted by condition in the lane packages (`fix` only); diagnose-run check that tracked files are unchanged.
  7. `evidence` in the handoff; `step done` refusals; shallow-fix signal list as data (core default + pack extension).
  8. Review brief for the fresh review unit (task, diff, evidence only).
  9. `verify`: language coverage report; update `code-search.mdc` and `code-search/SKILL.md` to the layered model (fixes their priority disagreement and replaces "stop" with labelled degraded mode); record `query` availability per run.
- **Spike result and decisions (2026-12-17)**: the spike (item 1) is done, see research.md "Increment E spike: map provider (2026-12-17)". The owner took the spike's recommendations:
  - the `map` provider is **codebase-memory-mcp**, called as a CLI by `reins` (never as an MCP server and never its `install` verb), with its version and release checksum pinned in `core/tools.yml`;
  - no second provider for now; `scip-dotnet` for C#-only projects is a later option;
  - the map is not committed to git: it is built locally (or in CI) under the project's agent state;
  - the map is rebuilt clean (not incrementally) when HEAD changes, because a clean build is deterministic and costs about the same (~2 s on this repo);
  - slices read `CALLS` and `USAGE` edges together and state the name-based-resolution caveat; FR-061 (live confirmation) stays;
  - without the provider, F# and every other language get the `rg-words` fallback slice, labelled `provider: fallback`;
  - FR-062's "F# is covered by Serena only" is replaced by the measured statement.
  The code-map part of this increment (items 3, 4, 5 and 9; Validation 7–10) is built first as **E1**. Items 2 and 6–8 (semantic evaluation, `work_kind`/diagnose, evidence refusals, review brief) are **E2**. **Decided 2026-12-18 (owner)**: E2 is built now without the semantic layer: full evidence is required only for tasks with `work_kind: fix`, other tasks only cite the map; the semantic evaluation (item 2) is deferred. **Built 2026-12-18 as E2** (tasks.md T111-T118): items 6-8 and Validation 1, 2, 4, 5, 6 and the evidence half of 9; Validation 3 (shallow-fix signals) and the diagnose step in the lane workflows are open, see "E2 results" in tasks.md.
- **Exit**: A `fix` task on a fixture cannot close without complete evidence. The same brief carries a slice within budget on two hosts. A stale map is labelled in the slice and in `report.md`.
- **Closes**: FR-051–FR-063, SC-015–SC-018.
- **Validation**:
  1. `fix` handoff missing `mechanism` → `step done` refuses, `attempt`+1.
  2. Evidence citing a nonexistent `file:line`, or a symbol absent from the map → refused.
  3. Diff removing an assertion, with no justification → refused; with a justification → accepted and the justification recorded.
  4. Diagnose run that edits a tracked file → refused.
  5. Refusals up to the cap → run goes to the human with the refused evidence, no further dispatch.
  6. Review brief contains the task, diff and evidence, and no implementer summary or prior brief.
  7. Map built at commit X, HEAD moves → slice is labelled `stale` or the map is rebuilt.
  8. Brief with a slice over `brief_tokens` is truncated to budget (SC-017).
  9. Remove the `query` provider → run record shows `query: unavailable`, `report.md` marks degraded mode; the evidence cites fallback results.
  10. `verify` on a project with an F# file and no Serena → reports the language gap.

### F. Own semantic model, quantization and multi-index (future, owner 2026-12-22)

No code yet. This records the owner's direction so that the runs before it collect the data it needs.

- **Entry**: E3 (optional semantic layer: `codesearch` or `mcp-codebase-search`, leads only, `[semantic]` label, model name in the run record) is on main; real lane runs on the owner's projects have produced labelled pairs (item 2).
- **Goal**: the owner trains an embedding model of their own, based on Qwen with LoRA adapters per language (F#, C# and others the projects use, where the stock providers are weak: `codesearch` does not index `.fs` at all). reins serves it as a third semantic provider and measures it against the stock ones.
- **Scope**:
  1. **Own provider.** A `custom` value of `code_intel.semantic.provider` that talks to a local embedding endpoint (for example Ollama, llama.cpp server or an HTTP service the owner runs) plus a local vector store. The manifest names the endpoint, the model, the adapter set and the store; reins calls it through a guarded request list like the other providers and never starts, installs or downloads a model itself. Model, adapter and quantization are written to the run record.
  2. **Training and evaluation data from the pipeline itself**, collected from the runs before F, never sent anywhere:
     - positive pair: a query (task text, brief query, recall question) and the code a later step confirmed with an exact `file:line` in accepted evidence (014 E2);
     - negative: a `[semantic]` lead the run did not use, or evidence refused by `step done`;
     - reuse labels: the candidates of 016 T037 with the handoff's `reuse | extend | new` decision;
     - structural pairs from the code map (callers, callees, dependents) for adapter tuning.
     The export is a local file the owner reviews; secrets are scanned out (016 redaction); no chat text and no names of other projects.
  3. **Quantization** on two levels: the model (int8 or 4-bit, for example GGUF Q4/Q8 or AWQ, so that embedding runs on CPU or Apple silicon) and the vectors in the store (int8, binary or product quantization, with a coarse search then rescoring on full vectors). Every quantized variant is measured against the full-precision one on the same queries (item 6).
  4. **Multi-index**, all four kinds:
     - by language: one LoRA adapter and one index per language; a query goes to the indexes of the languages the task touches (from the card's files or the map);
     - by granularity: symbols, files, and chunks or doc comments, cut on the map's symbol boundaries rather than fixed line windows;
     - by repository: several of the owner's projects in one search, each hit labelled with its repository; a hit from another repository is a lead only and never evidence for this one;
     - hybrid ranking: semantic plus full-text recall plus the map, merged by rank fusion (for example reciprocal rank fusion), each hit keeping the label of the source that found it.
  5. **Rules that stay**: a semantic hit is a lead only and is confirmed by exact search (E2 evidence checks); a stale or absent index is labelled, never silently used; the brief budget holds.
  6. **Evaluation harness** (the spike method of E1): the same query set against `codesearch`, `mcp-codebase-search` and each own-model variant (adapter, quantization, index kind), scored by recall and precision against the confirmed pairs of item 2 and the map; numbers recorded in research.md with model, adapter, quantization, index size, build time and query latency.
- **Exit**: the own provider serves leads in a real lane run; research.md holds a comparison table across providers and variants; the owner picks the default per language from the numbers.
- **Open questions**: Q19, Q20, Q21, Q22 (see Open questions).

## Traceability

| Req | Inc | Contract | Req | Inc | Contract |
|-----|-----|----------|-----|-----|----------|
| FR-001 | A | registries | FR-023 | D | registries (verify) |
| FR-002 | A | registries | FR-024 | B,D | instruction-modules-and-hosts |
| FR-003 | A | registries, agent-step-and-cli (`lanes`) | FR-025 | B | agent-step-and-cli (legacy runs) |
| FR-004 | A | registries | FR-026 | B,D | agent-step-and-cli (kernel rules) |
| FR-005 | A | registries | FR-027 | B | instruction-modules-and-hosts |
| FR-006 | A(cmd),B,D | registries | FR-028 | B | agent-step-and-cli |
| FR-007 | A | registries | FR-029 | B | run-tracking |
| FR-008 | A | registries | FR-030 | B | run-tracking (`runs`) |
| FR-009 | A | registries | FR-031 | B,D | run-tracking (mirror) |
| FR-010 | B | run-tracking (`role_resolved`) | FR-032 | B | run-tracking |
| FR-011 | B | agent-step-and-cli | FR-033 | C | instruction-modules-and-hosts |
| FR-012 | B | agent-step-and-cli | FR-034 | C | instruction-modules-and-hosts |
| FR-013 | B | agent-step-and-cli | FR-035 | C | instruction-modules-and-hosts |
| FR-014 | B | agent-step-and-cli | FR-036 | C | agent-step-and-cli (handoff) |
| FR-015 | D | instruction-modules-and-hosts (kernel) | FR-037 | C | instruction-modules-and-hosts |
| FR-016 | B | run-tracking | FR-038 | B | agent-step-and-cli |
| FR-017 | D | registries (doc drift) | FR-039 | B,D | registries (verify) |
| FR-018 | D | registries (control flow) | FR-040 | B | agent-step-and-cli |
| FR-019 | D | registries (pack overlays) | FR-041 | B,D | agent-step-and-cli |
| FR-020 | D | registries | FR-042 | B | agent-step-and-cli |
| FR-021 | A,D | registries (verify) | FR-043 | A | registries (verify) |
| FR-022 | B | agent-step-and-cli, instruction-modules-and-hosts | | | |
| SC-001 | D | instruction-modules-and-hosts | SC-007 | D | registries |
| SC-002 | B,D | agent-step-and-cli | SC-008 | B,D | agent-step-and-cli |
| SC-003 | A | registries | SC-009 | B | run-tracking |
| SC-004 | D | registries | SC-010 | C | instruction-modules-and-hosts |
| SC-005 | A(registry),D | registries | SC-011 | B | run-tracking |
| SC-006 | D | instruction-modules-and-hosts | SC-012 | B | run-tracking (`--report`) |
| FR-044 | B | run-tracking (metrics) | SC-013 | B | run-tracking (events) |
| FR-045 | A,D | registries (`budgets`) | SC-014 | D | agent-step-and-cli (budget line) |
| FR-046 | B | agent-step-and-cli | FR-049 | A | registries (V15) |
| FR-047 | B | agent-step-and-cli (handoff) | FR-050 | D | agent-step-and-cli (`--report`) |
| FR-048 | B | agent-step-and-cli | | | |
| FR-051–056 | E | agent-step-and-cli (evidence refusals) | SC-015, SC-016 | E | agent-step-and-cli |
| FR-057–060 | E | agent-step-and-cli (`map`, `map_slice`) | SC-017 | E | agent-step-and-cli |
| FR-061–062 | E | agent-step-and-cli, instruction-modules-and-hosts | SC-018 | E | run-tracking (`--report`) |
| FR-063 | E | instruction-modules-and-hosts (`query` per host) | | | |
| FR-065 | A,D | agent-step-and-cli (`verify`) | FR-070 | B | agent-step-and-cli (`step done`) |
| FR-066–067 | A | agent-step-and-cli (`tools check`) | FR-071 | B | agent-step-and-cli (override) |
| FR-068 | B | agent-step-and-cli (`step next`) | FR-072, FR-074 | A | agent-step-and-cli (`tools check`) |
| FR-069 | B,D | instruction-modules-and-hosts (hooks) | FR-073 | A,B | agent-step-and-cli, instruction-modules-and-hosts |
| SC-019, SC-020 | B | agent-step-and-cli | SC-021, SC-022 | D / A,B | agent-step-and-cli |
| FR-075–081 | C | instruction-modules-and-hosts (vendored skills) | SC-023, SC-024 | C | instruction-modules-and-hosts |
| FR-084–087, FR-102 | C | instruction-modules-and-hosts (skill placement) | SC-025, SC-029 | C | instruction-modules-and-hosts |
| FR-103–106 | C | agent-step-and-cli (skills verbs) | SC-030 | C | agent-step-and-cli |
| FR-088–092 | B | agent-step-and-cli (`step next`, `step done`) | SC-026 | B | run-tracking (`--report`) |
| FR-093–094, FR-096 | D | agent-step-and-cli (`parallel_tasks`) | SC-027 | D | agent-step-and-cli |
| FR-095 | B | agent-step-and-cli (`step done`) | | | |

Every FR fits an increment. Two can be placed only partly:
- **FR-024 (Cursor must not regress)**: depends on an UNVERIFIED Cursor adapter (risk R3).
- **FR-031 for azure-devops/github**: reins has no tracker write path today, so this is open question Q3.

## Conflicts with binding decisions

1. **D3 "complete from handoff file if present" vs D6 "`step done` validates"**: If the step completes whenever the file exists, any engine resume completes on a handoff that `step done` has not validated yet. A sibling's batch resume in fan-out would do exactly that. Resolution, kept within D3's thinness: the step completes only when `handoff.json` has `"accepted": true`. Only `step done` writes that stamp. This is a refinement, not a reversal.
2. **D5 keys from step ids vs restart in one session** (009 twin rule 3 allows an explicit restart): A new engine run would find the old `runs/<key>/handoff.json` and complete at once. Resolution: on restart `step next` moves `runs/` to `runs.archive/<old_run_id>/`. Keys stay as D5 defines them.
3. **D1 single `workflow.yml` per package vs D12-B "behind a manifest switch"**: The micro package carries `workflow.agent.yml` during B and C only. Discovery ignores it, and D deletes it.
4. **D9 hosts vs current host model**: The repo has no Copilot, Gemini or OpenCode host. `HostKind` = Cursor | Claude | Windsurf | Codex | AgentsMd (`HostDetect.fs` L8-12), and `sync-to-host.ps1` projects only cursor/claude/windsurf (L22, L47-49). Headless adapters still work, because the brief points at `.agents/` paths. D must add the host kinds so the manifest can name them.
5. **D12-D "old static path removed" vs "Cursor must not regress"**: Cursor runs lanes today through engine `command` steps (Spec Kit argv `cursor-agent -p --trust --approve-mcps --force <prompt>`, `integrations/cursor_agent/__init__.py` L99-100, SRC). Removing that path needs a Cursor adapter row in D, which is UNVERIFIED. Otherwise the old path must stay for Cursor. Human decision Q4.
   **Resolved 2026-11-26 (owner, Q4):** the legacy path is removed completely; Cursor is not supported for lanes and gets a refusal from `step next`; skills and rules are still projected. FR-024 is waived for Cursor. The line references above (`cursor_agent/__init__.py` L99-100) describe the pre-D state and are stale.
6. **D11 "none [gate] removed" vs the full-lane security gate**: `review-security` (`pipeline-full/workflow.yml` L123-128) moves inside the security `if`. It is not deleted, but when the condition is false no human sees it. FR-023 and US4-AS1 both hold, but the operator should confirm.
   **Resolved 2026-11-26 (owner, C6):** the security gate is conditional, inside the security `if`; a missing `touches_security` counts as true. `step done` refuses a `tasks` handoff without it (`required_outputs`); the `default(true)` only guards a hand-edited handoff. The `workflow.yml` L123-128 reference is stale: the lane was rewritten.

## Complexity Tracking

| Violation | Why needed | Simpler alternative rejected because |
|-----------|------------|--------------------------------------|
| Constitution §V and DoR list lane ids literally | FR-001 forbids literal lane lists | Leaving it means the constitution itself drifts when a lane is added. Amend to "a lane id from the lane registry" via `/speckit.constitution` (MINOR); human approval required |
| Custom step imports non-public Spec Kit internals (`StepBase`, `StepContext`) | Only mechanism that pauses inside fan-out (research E5; gates reject `verdict_input` in fan-out) | Gate handover cannot cover fan-out. Mitigated by a verified range plus a `verify` warning (FR-043) |
| Security gate conditional in full lane | Spec US4-AS1 | Keeping it unconditional with `skip` contradicts the spec and the playbook |
| Every step pays an isolated run, including trivial ones | FR-027 | Inline "small" steps bring back the context mixing (ADR 0006) |
| Temporary second workflow file in micro (B–C) | Lets B ship behind a switch | A parallel lane id would show up in discovery and in the proposal card |

## Risks

| # | Risk | Mitigation |
|---|------|------------|
| R1 | A Spec Kit upgrade breaks `StepBase`/`StepContext` and with it every lane | `speckit_verified` range plus a verify warning. Python stays tiny so re-verifying means re-running research E2–E5 |
| R2 | Replay re-runs side-effecting steps in bodies (research E3, E4: `mark` ran 15x) | Verify whitelist for bodies (`agent`, `gate` outside fan-out/loop, control flow). Fixed shell only at top level |
| R3 | Headless hosts block on tool-approval prompts. Spec Kit adds no permission flags for claude/gemini/opencode (base.py L1021, L1112, L1581; opencode L47) and documents a bypass env var (base.py L280) | No bypass flag in any adapter default. It is a human security decision (Q5) |
| R4 | 012 migration loses or duplicates user text. `extractAssets` merges `## local overlay` first, then `applyPack` appends `## <pack> overlay` after it (Apply.fs L671-698). `extractLocalOverlay` takes from the heading to EOF (OverlayPreserve.fs L492-498), so existing local sections contain pack overlays | C strips every `## <known-pack> overlay` section from the extracted local text before merging. C Validation step 1 covers it |
| R5 | Nested fan-out in do-while, gates in `if`, list expressions are unverified | D entry spikes (a)–(c). Fall back to a sequential implement loop if (b) fails |
| R6 | Lane packages declare `>=0.8.5` (`pipeline-micro/workflow.yml` L10) but use `verdict_input` (0.15.1). Resolved floor is 0.15.1; behaviour verified only on 0.16.4 | Increment A corrects the declaration to `>=0.15.1`. `verify` warns outside the verified range |
| R8 | Legacy resume through `step next`: the engine `command` step streams host output to inherited stdout (SRC) and blocks for the agent run | `step next` reads engine `state.json` after exit and never parses stdout. Verified in B Validation step 8. UNVERIFIED until then |
| R9 | Security `if` fails open when a handoff omits `touches_security` | `\| default(true)` plus `required_outputs` rejection in `step done` ([registries](./contracts/registries.md)) |
| R14 | Hooks slow every tool call and can break a host session if they fail badly. Hooks and tool probes are unverified on Windows until run there (the Spec Kit spike ran on macOS only; Windows engine behaviour is likewise not exercised) | Hooks are fast, time-boxed, call `reins` directly (no shell script) and fail with a readable message; the same fixture runs on Windows and macOS before B closes (SC-022) |
| R7 | Module discovery fails on vague descriptions | Description verify check, plus `modules_loaded` in the handoff and a review-role finding |
| R10 | Language coverage gaps: F# and Swift have few map/query providers (F# only Serena among candidates) | `verify` reports gaps; labelled degraded mode with cited fallback results (FR-062); spike checks F# first |
| R11 | A stale or approximate map gives false confidence | Commit stamp, `approximate` label, stale flag, live `query`/`structural` required before signature changes or deletes (FR-060, FR-061) |
| R12 | MCP servers do not reach isolated agents on some hosts (A9, UNVERIFIED) | `map`, `structural`, `fallback` are files and CLIs; `query` availability recorded per run (FR-063) |
| R13 | Tool licences unverified: Serena reported GPL-3.0, graphify unknown. UNVERIFIED | Check before shipping any installer; the installer only fetches, the catalog does not bundle tools |
| R15 | An upstream change breaks our `spec-grilling` routing | Pin to a version and commit; `skills update` shows the diff and a human reviews it before the pin moves (FR-078) |
| R16 | Executing third-party instruction text is a supply-chain surface | Pinned commit, hash check in `verify` (FR-079), human-confirmed updates (FR-078) |
| R17 | Existing projects have `CONTEXT.md`, upstream now uses `GLOSSARY.md` | `spec-grilling` renames on first touch (in progress in this change) |
| R18 | A simple-tier model loops on `step done` refusals and burns tokens | Escalation after N refusals (FR-091, default 2), then a stop for the human; refusals and escalations shown in `report.md` (SC-026) |

## Open questions (human)

- **Q1** ~~Minimum Spec Kit version~~ Resolved 2026-11-17: **0.15.1** (spec A4); verified on 0.16.4 only.
- **Q2** Default `stale_after` per role (plan default: 60 min, implement 120 min).
- **Q3** AzDO/GitHub tracker mirror: in D, or a follow-up feature? **Deferred 2026-11-26** (planner recommendation; the owner has not yet confirmed).
- **Q4** Cursor in D: a headless `cursor-agent` adapter (UNVERIFIED), a native `.cursor/agents` subagent (UNVERIFIED), or keep the legacy path for Cursor only? **Resolved 2026-11-26 (owner):** none of them. Lanes are not supported on Cursor; the legacy path is removed; skills and rules are still projected.
- **Q5** Headless permission policy for Copilot (`--yolo` default in Spec Kit, copilot L319), Gemini and OpenCode. This is a security decision, not an adapter default. **Resolved 2026-11-26 (owner):** no approval-bypass flag in any adapter default; a headless run that stops on a permission prompt fails and shows in the report; only the manifest `orchestration.hosts.<host>.extra_args` opt-in adds flags, and `verify` WARNs.
- **Q6** Constitution amendment wording (§V, DoR).
- **Q8** Which lanes gain `test`, `security-review` and `docs` agent steps in D? No current package has them (FR-020). Today only gates `review-test` and `review-security` exist. **Resolved 2026-11-26 (owner):** `full` gets `test`, `security` (conditional) and `docs`; `fast` and `short` get `test` only; `micro` and `spike` none.
- **Q9** Which `map` provider (spike outcome in E).
- **Q10** Does `diagnose` apply in `micro`/`short`? Proposal: required in `full` and `fast`; in `short`/`micro` only the evidence block.
- **Q11** Role of the `diagnose` step: reuse `implement` with a read-only brief (proposal; no new role), or add a role to the fixed enum.
- **Q12** Dependency: spec 017 (local review) fulfils the review role (FR-054); until it ships, the fresh-isolation review in increment E is the fallback.
- **Q13** Dependency: spec 016 (session memory) consumes run and session handoffs (FR-064); `step next` recall into the brief waits for 016. Also confirm `semantic` stays out of increment E scope beyond the manifest key.
- **Q14** Which tools are `required` by default per lane? Proposal: Spec Kit CLI and tracker required everywhere; `query` provider required for `fix` work in `full`/`fast`, optional elsewhere; `map`, `structural`, `semantic` optional until the E spike decides.
- **Q15** Which further upstream skills to vendor (candidates and verdicts in research.md "Upstream skills: mattpocock/skills v1.3.2"; owner approval pending).
- **Q16** Are upstream updates checked on every `reins update`, or only on demand (`skills outdated`)?
- **Q17** Vendor ponytail (https://github.com/DietrichGebert/ponytail, MIT) as a module for the implement role, or take only its ideas: reuse ladder as a required handoff field, `shortcut:` markers counted in the diff, "what was skipped" as a required handoff field? Proposal: ideas only, enforced by handoff fields.
- **Q18** Escalation (FR-091): what is the default N (proposal: 2), and does the refusal count and the escalated tier apply per step or per run (proposal: per step)?
- **Q7** SPEC-KIT DEGRADED: plan serves only top-level linear steps from lane metadata. Control-flow blocks become a human gate card. Is that acceptable?
- **Q19** (increment F) Which embedding endpoint protocol to support first (Ollama, llama.cpp server, a plain HTTP service).
- **Q20** (increment F) Where the multi-repository index lives (per-user state, like the map) and which projects join it.
- **Q21** (increment F) The minimum number of confirmed query-to-code pairs before training an adapter is worth it.
- **Q22** (increment F) Whether the pair export is a CLI verb (`reins semantic pairs --export`) or part of the run report.
