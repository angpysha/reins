> Note: the command is now `reins` (this record keeps the old name `agentic-tool`).

# Engine-driven step cards, role registry and discovered lanes

Lanes and agents were static: five lane ids and ten agent names were repeated across tool
code, scripts, agents, skills and docs, and the coordinator always loaded the rules of every
lane and phase (~640 lines). Lane `workflow.yml` files ran only `/speckit.*` commands while
roles lived in separate playbook tables, and the two had drifted apart. The result was mixed
context and a coordinator that could confuse lanes.

The lane workflow package becomes the single source of step order, roles, gates and loops.
After the human confirms a lane, the coordinator keeps only a kernel and asks the
engine-backed run for the next step; it gets a **step card** (role, resolved agent, input
paths, output contract, gate, retry cap) and dispatches that agent in an isolated context
from a **brief file**, receiving back a bounded handoff. Steps name **roles**; agents declare
the roles they fulfil; a registry resolves role → agent with precedence project > pack >
core. Lanes are **discovered** from packages carrying their own selection metadata, and
conditional / loop / fan-out steps plus overlays replace copy-paste between lanes.

The orchestrator is **orchestrate-only**: it does no specialist work and runs every
agent-executed step in an isolation unit — a native isolated agent where the host has one,
a separate session otherwise. Each dispatch is a **tracked run** (session, step, task,
role, agent, state, result), so the orchestrator steers from tracked state instead of
content. Agent definitions shrink to role, contract and a **module index**; pack and phase
guidance become instruction modules the agent loads on demand (the Agent Skills
progressive-disclosure pattern), replacing overlays appended into agent files at apply time.

**Status**: proposed

**Spec**: [014-dynamic-agent-dispatch](../../specs/014-dynamic-agent-dispatch/spec.md)

## Considered options

| Decision | Chosen | Rejected |
|----------|--------|----------|
| Step driver | Engine owns order/gates/state; thin coordinator executes one step card at a time | **Engine only** (headless process per step): best isolation, but interactive grilling with the human in chat becomes awkward. **Coordinator only** (YAML as passive data): simplest, but order and gates rest on LLM discipline again. |
| Lane dynamism | Registry discovery + conditional steps; human confirms by id | **Per-task composition** by the coordinator: flexible but hard to verify and at odds with "never auto-select a lane". **Registry only**: leaves copy-paste and the missing loops. |
| Agent selection | Role declared on the step, resolved through a registry | **Free choice by description**: least predictable and hardest to audit. **Fixed names**: custom agents stay second-class. |
| Orchestrator scope | Orchestrate only; every agent step isolated | Orchestrator doing "small" steps inline: cheaper per step, but reintroduces the context overlap this change exists to remove. |
| Agent instructions | Thin definition + on-demand modules with one-line descriptions | **Appended overlays** (today): every run carries every pack's guidance. **Step card injects all guidance**: moves the bloat to the orchestrator. |
| Task tracking | Run records in the session store, mirrored to the manifest tracker; `br` graph stays canonical for tasks | **A new dedicated store**: a third place for state to drift. **Tracker only**: fails when the tracker is `none` and cannot represent a run. |
| Handoff format | Brief as a file, same on every host | Host-native subagent prompts only: ties isolation to one host. |
| Fix quality | Evidence contract checked by the tool, plus independent review | **Prompt exhortation only**: not checkable. **Reviewer sharing the implementer's context**: confirms its reasoning. |
| Code intelligence | Layered capability (map, query, structural, fallback) with pluggable providers and budgeted map slices | **Single tool**: none covers map + query + all languages. **Full map in context**: defeats budgets. |
| Mandatory rules | Enforced by a tool gate (`step next`/`step done`) plus host hooks where available | **Instruction text only**: not followed reliably. **Hooks only**: not available on every host. |
| Context control | Measured budgets + visual report, computed by the tool | **LLM self-reporting of context use**: unreliable. **No measurement**: overflow found only by degraded behaviour. |

## Consequences

- Adding a lane or an agent for an existing role is a one-place change; `verify` must check
  metadata, role coverage and ambiguity, and doc/package drift.
- The coordinator and playbook are split into a kernel plus per-lane and per-step material;
  existing playbook phase tables become generated or checked output.
- Lane packages start using engine control flow, so the 009 "v1: only `command` / `gate` /
  fixed `shell`" restriction is lifted (its safety rules stay) and the minimum Spec Kit
  version rises to 0.15.1.
- Where playbook and lane packages disagree today (Micro, Short, converge loop, conditional
  security), the lane package is authoritative and the playbook is corrected.
- Pack overlays stop being appended by `apply`; packs ship modules instead, and update must
  migrate already-appended overlays without losing user-authored overlay content (012).
- Module discovery depends on description quality: `verify` has to reject modules without a
  usable description, and handoffs list the modules an agent loaded so a reviewer can spot
  a task done without its stack guidance.
- Every step pays the fixed cost of an isolated run, including trivial ones.
- Run records carry deterministic size estimates (bytes / 4); lanes declare budgets, `step done` refuses oversized handoffs, `step next` shows budget status, and `runs --report` renders a diagram-and-table report. These metrics are the input for later adaptive behaviour (out of scope here).
- `fix` work needs an evidence block that `step done` checks (citations, code map, shallow-fix signals); the checks make shallow fixes visible and costly, they do not prove understanding.
- Every mandatory rule needs an enforcement point in `agentic-tool` or a host hook (cross-platform, calling `agentic-tool` directly); `step next` refuses a card when a required tool fails, and degraded or overridden runs are shown in the report.
- First-wave hosts are Claude Code and Copilot / Gemini / OpenCode; Cursor must not regress. *(Changed by the owner on 2026-11-26, see "Status after increment D": Cursor is not supported for lanes.)*

## Handover mechanism (spike 2026-11-13)

Verified on Spec Kit 0.16.4; evidence in
[research.md](../../specs/014-dynamic-agent-dispatch/research.md). The handover is a
catalog-shipped custom step type `agent`: it writes a step card and pauses the run; on
resume it completes if the handoff file exists, otherwise pauses again. A gate-shaped
handover also works at top level but is rejected: gates cannot bind a verdict inside
fan-out, and their reject semantics require an option literally named `reject`/`abort`.
Gates remain for human checkpoints.

What the engine's behaviour forces on the design:

- **Resume replays control-flow bodies.** A pause inside `if`, a loop or fan-out re-runs the
  parent and its whole body on resume. Agent steps are therefore idempotent by handoff
  file, and such bodies may contain only repeat-safe steps.
- **"Current step" is not the work list.** It reports the parent inside control flow and
  the last writer under parallel fan-out. Pending work is read from the run's step cards.
- **Parallel fan-out yields a batch.** With concurrency above one, all cards appear in one
  run and one resume completes them once every handoff exists.
- **Packs extend lanes by overlay**, including inserting `agent` steps, without touching
  base packages.

## Open risks

- The custom step imports Spec Kit internals (`StepBase`, `StepContext`), which are not a
  declared stable API, and runs in-process with the CLI. An upstream change can break every
  lane at once; the catalog pins a verified version range and `verify` warns outside it.
- Minimum supported Spec Kit version is 0.15.1 (gate `verdict_input`); behaviour is verified only on 0.16.4. Lane packages declared `>=0.8.5`; increment A corrects it.
- The `map` provider is undecided (spike in increment E), and language coverage is uneven (F#, Swift); tool licences are unverified.
- Not exercised: Windows, concurrent resumes of one run, pause inside `switch`/`while`,
  overlay `replace`/`remove`.

## Status after increment D (2026-11-26)

- All five lanes run on agent steps; the `orchestration.dispatch` switch and `workflow.agent.yml` are gone. Lanes end with a `closeout` step after the last gate.
- Hosts: Claude Code is proven. Copilot, Gemini and OpenCode have adapter rows that were never run live (unverified). **Cursor, Windsurf and Codex are not supported for lanes** (owner decision, 2026-11-26): skills and rules are still projected, `step next` refuses a lane. This replaces "Cursor must not regress".
- No adapter adds an approval-bypass flag; only the manifest `extra_args` opt-in can.
- Pack overlays: `verify` refuses an overlay that removes or replaces a gate; whether the engine applies `replace`/`remove` correctly was not run (UNVERIFIED). A pause inside `while` is exercised by the converge loop in the T099 run. Windows is still not exercised.
- Not done in D: tracker mirror for AzDO/GitHub (deferred), budgets tuned from real metrics, live runs on any non-Claude host (T101).
