# Research: Spec Kit engine handover spike (Assumption A1)

Status: spike results, observed behaviour only. No design decisions here.
Tool under test: `specify` CLI 0.16.4 (installed from git tag `v0.16.4`, commit `d1f50fcb`), Python 3.12.
Scratch project: `<scratch>/spike` (outside the repo). Every `specify` call used `< /dev/null` (stdin not a TTY) and `--json` where supported.

Question (spec A1 / ADR 0006 "Open risk"): can the Spec Kit workflow engine own step order, PAUSE at an agent step, expose a "step card", and continue when an external orchestrator reports the agent finished?

Project setup needed: a bare `.specify/` directory was created first and kept for all runs, so "works without it" was not tested. Source (`workflow_run`) says a `.yml` path uses cwd as project root and does not require `.specify/`; running by installed id requires a Spec Kit project. Custom steps are loaded from `<cwd>/.specify/workflows/steps/<name>/`. Run state is written to `<cwd>/.specify/workflows/runs/<run_id>/`.

Legend: RAN = executed and observed; SRC = read from engine source only.

## E1 Gate handover (built-ins only) - PASS (with constraints)

Question: does a `gate` with `show_file`, `options`, `verdict_input` hand over cleanly in non-TTY mode?

Workflow: Appendix B1 (shell appends to `e1.log` -> gate -> shell).

Method and results (RAN):

1. `specify workflow run e1.yml --json </dev/null` with `on_reject: abort` and `options: [done, failed]` was refused at validation, exit 1:
   ```
   Workflow validation failed:
     • Gate step 'handover': on_reject='abort' but options has no 'reject' or 'abort' choice.
   ```
   `validate()` requires a literal `reject` or `abort` option (case-insensitive) when `on_reject` is `abort` or `retry`. `done/failed` is only valid with `on_reject: skip`.
2. With `on_reject: skip`: `run` returned exit 0 and status `paused`:
   ```json
   {"run_id":"7326078d","workflow_id":"e1-gate","status":"paused",
    "current_step_id":"handover","current_step_index":1,
    "gate":{"step_id":"handover","message":"Do the agent work described in the card",
            "options":["done","failed"],"choice":null}}
   ```
   The JSON exposes step id, message, options, choice. It does NOT expose `show_file` (it is in the persisted step output in state.json, not in the CLI payload).
3. `specify workflow resume 7326078d -i verdict=done --json` -> `status: completed`, exit 0. `e1.log` = `first`, `last` (the first shell step ran once; top-level resume restarts at `current_step_index`, not at 0).
4. `specify workflow run e1.yml -i verdict=failed --json` (skip): completed, exit 0, `last` ran. With `on_reject: skip`, any option, including `failed`, completes the gate; the choice is stored in `steps.handover.output.choice` for later steps to branch on. Only the literal options `reject`/`abort` are treated as rejections.
5. `on_reject: abort`, options `[done, reject]`, `-i verdict=reject`: `status: aborted`, exit 1, `"error":"Gate rejected by user at step 'handover'"`.
6. `on_reject: retry`, same options, `-i verdict=reject`: `status: paused`, exit 0, gate re-armed (verdict input cleared in the run's inputs), next `resume` re-executes the gate.

## E2 Custom step type dropped locally - PASS

Question: is a locally dropped step type picked up without `step add`, is `validate()` called, does resume re-execute it?

Method: files in `.specify/workflows/steps/agent/{step.yml,__init__.py}` (Appendix A). Workflow Appendix B2 (shell `pre` -> agent `implement` -> shell `post`).

Results (RAN):

- Loaded by `run` and `resume` with no `step add`: `specify workflow run e2.yml --json` -> `status: paused, current_step_id: implement`, exit 0. Source: `workflow_run` and `workflow_resume` both call `load_custom_steps(project_root)`.
- `specify workflow step list` does NOT show it (lists only the 11 built-ins). Not a reliable discovery path.
- `validate()` is called by `run` (the CLI refuses on errors). Workflow without `role` -> exit 1:
  ```
  Workflow validation failed:
    • Agent step 'implement' is missing 'role'.
  ```
- Pause writes the card `_run/<run_id>/cards/implement.json`:
  ```json
  {"run_id":"16e9bad1","step_id":"implement","key":"implement","role":"developer",
   "item":null,"inside_fan_out":false,"task":"implement the thing",
   "handoff_path":".../_run/16e9bad1/handoffs/implement.json"}
  ```
  The `run --json` payload for a custom pause is only `{run_id, workflow_id, status, current_step_id, current_step_index}`; there is no `gate` block and no card path. The card path is in `state.json` -> `step_results.<id>.output.card_path`.
- `resume` with no `-i` inputs and no handoff: exit 0, status `paused` again, step re-executed (execution log shows `implement` twice). Resume without `-i` is valid.
- Handoff `{"result":"done",...}` written, `resume` -> `completed`. `e2.log` = `pre`, `post` (pre ran once).
- Handoff `{"result":"failed"}`: `resume` -> `status: failed`, exit 1, `"error":"Agent step 'implement' reported result='failed'"`. `status --json` shows `steps.implement: failed`. Overwriting the handoff with `done` and running `resume` again -> `completed` (FAILED runs are resumable).

## E3 Pause inside `if` - PASS, with re-execution of the nested body

Workflow: Appendix B3. `if` condition `"{{ inputs.touches_security }}"`, `touches_security` is `type: boolean, default: false`. Body: shell `nested-pre` -> agent `security-review` -> shell `nested-post`.

Results (RAN):

- Condition false (default): run `completed`, `e3.log` = `before`, `after`. Agent step skipped, no card. `-i touches_security=true` (string coerced to boolean by input typing) takes the `then` branch.
- Condition true: run `paused`, `current_step_id: security-review`, `current_step_index: 1` (index points to the parent `if`; the id is the nested step's).
- Handoff `security-review.json` written, `resume` -> `completed`. Final `e3.log`:
  ```
  before
  after              <- first run, condition false
  before
  nested-pre         <- run 2, before the pause
  nested-pre         <- run 2 resume: nested body re-executed from its start
  nested-post
  after
  ```
  `before` (top-level, before the `if`) ran once; `nested-pre` (inside the `if`, before the paused step) ran twice. Matches the engine comment (resume re-runs the parent and its nested body).
- Expression syntax that worked (SRC `expressions.py`, RAN for the first two): `{{ inputs.<name> }}`, `{{ steps.<id>.output.<field> > 0 }}`, `{{ item }}`, `{{ context.run_id }}`, `{{ fan_in.results | map('field') }}`. Operators `and/or/not`, comparisons, `in`; filters only `default, join, map, contains, from_json`.

## E4 Pause inside `do-while`, max_iterations 3 - PASS

Workflow: Appendix B4. Body: shell `mark` (appends `mark`) -> agent `implement` -> agent `converge`. Condition `"{{ steps.converge.output.remaining > 0 }}"`. The agent step flattens the handoff JSON fields into `output`, so `remaining` is readable.

Results (RAN), run `531ac260`:

| Resume | Handoff written | Step the run paused at (`current_step_id`) |
|---|---|---|
| start | - | `implement` (iteration 1) |
| 1 | `implement` | `converge` |
| 2 | `converge` `remaining:2` | `loop:implement:1` (iteration 2) |
| 3 | `loop__implement__1` | `loop:converge:1` |
| 4 | `loop__converge__1` `remaining:1` | `loop:implement:2` (iteration 3) |
| 5 | `loop__implement__2` | `loop:converge:2` |
| 6 | `loop__converge__2` `remaining:5` | `completed` (current step `done`) |

- Step ids seen by the custom step: iteration 1 = plain ids (`implement`, `converge`); iteration N>=2 = `loop:implement:N-1`, `loop:converge:N-1`. The card key for iteration 2 is `loop__implement__1` (colons sanitised to `__` by the spike step; `:` in a file name works on macOS but was avoided).
- `current_step_index` stays `0` (parent loop) throughout; the nested position is only in `current_step_id`.
- Resume REPLAYS from iteration 1 every time. Position is not lost because the custom step is idempotent: it completes immediately when its handoff file exists and only pauses at the first missing one. Replay side effect: shell step `mark` ran 15 times for 3 iterations (`sort | uniq -c`: `15 mark`, `1 done`).
- Termination on max_iterations: iteration 3 ended with `remaining:5` (condition still true) and the loop stopped after 3 iterations (`max_iterations: 3` = total body executions including the first). Run `completed`.
- Termination on condition: run `3cfac276`, `converge` handoff `remaining:0` -> after one iteration the loop ended; `step_results` keys `loop, mark, implement, converge, done`, no `loop:*:1` entries.
- Observation: the condition reads `steps.converge`, i.e. the latest un-prefixed alias; the engine aliases each `loop:<id>:N` result back to `<id>` after each later-iteration step (SRC engine.py ~1319).

## E5 `fan-out` over 3 items - PASS (concurrency matters)

Workflow: Appendix B5. `items` is a literal YAML list (an expression resolving to a list also works, SRC). Template step id `impl`, `max_concurrency: 3`; then `fan-in` with `wait_for: [fan]`.

Results (RAN):

- `max_concurrency: 3`: ONE `run` emitted all three cards before pausing (`cards/fan__impl__0.json`, `__1`, `__2`). Each card carries `item` (`story-a`/`b`/`c`), `inside_fan_out: true`, `step_id` `fan:impl:<i>`. Execution order in the log was 2,1,0 (threads).
- Reported `current_step_id` was `fan:impl:2` (last writer; not deterministic and not "the first pending"). An orchestrator must list `_run/<run_id>/cards/` or the paused entries in `state.json`, not rely on `current_step_id`.
- With handoffs for 0 and 1 only: `resume` -> still `paused`; `step_results` statuses `fan:impl:0 completed, fan:impl:1 completed, fan:impl:2 paused`. The parent fan-out is re-executed on resume; completed items complete instantly from their handoff files.
- Handoff for 2 written; one `resume` -> `completed`. Final statuses all `completed`.
- `fan-in` with `wait_for: [fan]` aggregates the PARENT fan-out output, whose `results` is the per-item outputs in item order (`['A','B','C']` from the handoff `summary` fields). `output.summaries: "{{ fan_in.results | map('results') }}"` returned the nested list. Listing `fan-out` child ids (`fan:impl:0`) in `wait_for` was not tried.
- `max_concurrency: 1` (sequential, `e5-seq.yml`): run paused after emitting ONE card (`fan__impl__0.json` only), so one card per resume.
- Not tested: `fan-out` where `items` is empty; `max_concurrency` omitted (SRC: defaults to 1, sequential).

## E6 Overlays - PASS

Question: can a project-local overlay insert steps into an installed workflow without editing its base YAML?

Method (RAN):
```
specify workflow add --dev e1.yml                 -> "✓ Workflow 'E1 gate handover' (e1-gate) installed"
specify workflow overlay add ov1.yml              -> "✓ Overlay 'add-audit' added for workflow 'e1-gate'"
specify workflow resolve e1-gate
  Layers (highest precedence first):
    • [project-overlay] project:add-audit (priority=10)
    • [base] base (priority=n/a)
  Step attribution:
    • first: base   • handover: base   • audit: project:add-audit   • last: base
specify workflow info e1-gate    -> Steps (4): first [shell] -> handover [gate] -> audit [shell] -> last [shell]
specify workflow run e1-gate -i verdict=done --json  -> completed; e6.log contains "audit"
```
Overlay file (Appendix B6, validated by `overlays/schema.py`): `id`, `extends` (installed workflow id), `priority` (lower = higher precedence, default 10), `edits[]` with exactly one shorthand key `insert_after | insert_before | replace | remove` whose value is the anchor step id, plus `step:` mapping (not allowed with `remove`). Inserted step ids must not contain `:`. `id` and `extends` must match `^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$`. The overlay is stored at `.specify/workflows/overlays/e1-gate/add-audit.yml`.

A second overlay inserting a custom `agent` step (`insert_before: last`, `type: agent`, `role: reviewer`) also composed and the run paused at `extra-review` (`current_step_index: 3`, i.e. the composed list index). Overlays also support `set-priority`, `enable`, `disable`, `remove`, `list` (help text only, not run).

## E7 State and observability - PASS

Run dir `.specify/workflows/runs/<run_id>/`: `state.json`, `workflow.yml` (persisted copy used by resume), `inputs.json`, `log.jsonl`.

`specify workflow status <run_id> --json` for a run paused at an `agent` step (RAN, run `b6ca7897`):
```json
{"run_id":"b6ca7897","workflow_id":"e1-gate","status":"paused",
 "current_step_id":"extra-review","current_step_index":3,
 "created_at":"...","updated_at":"...",
 "steps":{"first":"completed","handover":"completed","audit":"completed","extra-review":"paused"}}
```
`status` does not include step type. The type is in `state.json`:
`step_results.extra-review = {"type":"agent","status":"paused","output":{"key":"extra-review","role":"reviewer","card_path":".../cards/extra-review.json","handoff_path":".../handoffs/extra-review.json"},...}` plus top-level `status`, `current_step_id`, `current_step_index`, `installed_workflow_id`, `workflow_dir`, `error`. `log.jsonl` has `step_started`, `step_completed` (with status), `workflow_finished` events. Failed runs carry `error`.

So "paused at step X of type agent" is knowable from `state.json` (type) plus `status --json` (id, state). Anything custom a step wants to expose (card path, role) must be put in `output` by the step and is only visible in `state.json`, not in `run`/`resume`/`status` JSON. `specify workflow status` with no id lists all runs.

## E8 Minimum Spec Kit version - NOT DETERMINABLE LOCALLY

Facts available: installed 0.16.4 from git `v0.16.4`; the wheel ships no CHANGELOG and the dist-info METADATA has only the README. The package contains `fan_out`, `fan_in`, `do_while`, `while_loop`, `switch`, `if_then`, `gate` step dirs, `load_custom_steps`, and `workflows/overlays/`. No source comment states when any appeared. A workflow YAML accepts an advisory `requires.speckit_version` (recognised keys: `speckit_version`, `integrations`), which the engine source shows only as a recognised key (not verified as enforced). Do not state a floor from this spike. The spec A4 floor needs the upstream release notes.

## Findings

1. A bare `gate` can carry the handover in non-TTY mode: pauses with exit 0, resumes via `-i <verdict_input>=<option>` (RAN, E1). The `--json` payload exposes step id, message, options, choice but not `show_file`.
2. Gate validation forces a literal `reject`/`abort` option when `on_reject` is `abort`/`retry`. `[done, failed]` needs `on_reject: skip`, under which every option completes and `choice` is available downstream (RAN, E1).
3. A local directory `.specify/workflows/steps/<name>/{step.yml,__init__.py}` is loaded by `run` and `resume` with no `step add`; `validate()` is called and blocks the run (RAN, E2). `step list` does not show it.
4. A custom step returning `StepStatus.PAUSED` gives run status `paused`, exit 0; resume without `-i` re-executes the paused step; FAILED runs are also resumable (RAN, E2).
5. Pause in `if` re-executes earlier nested steps on resume (RAN, E3: `nested-pre` twice). Top-level steps before the control-flow step are not re-run.
6. Pause in `do-while` replays from iteration 1 on every resume; an idempotent step (handoff file present => complete) makes this lossless. Ids: plain in iteration 1, `loopId:stepId:N` (N = iteration - 1) afterwards. `max_iterations` is the total body-run cap (RAN, E4).
7. `fan-out` with `max_concurrency: 3` emits all pending cards in a single run; with 1 it emits one per resume. A paused item does not stop already-started siblings. One resume completes the fan-out once all handoffs exist (RAN, E5).
8. `current_step_id` is not a reliable "which step needs work" under fan-out (last writer wins) and `current_step_index` is always the parent's index; the full pending set must come from cards or `state.json` (RAN, E5/E3/E4).
9. Project-local overlays insert steps (including custom `agent` steps) into an installed workflow without touching base YAML; `resolve` shows attribution, `run <id>` executes the composition (RAN, E6).
10. Step `output` is the only channel from a custom step into engine state; the CLI JSON payloads do not surface it (RAN, E2/E7). Keys `integration`, `model`, `options`, `input` at the top of `output` are read by the engine into the step record (SRC engine.py ~1166), so avoid them as handoff field names when flattening.

## Constraints discovered

- Gate: `on_reject` abort/retry need an option named `reject` or `abort`. `verdict_input` is rejected inside fan-out (SRC) - gates cannot be the fan-out handover; custom steps can.
- Resume re-executes the parent control-flow step and its whole nested body; steps that are not idempotent (shell with side effects, counters) run again. Any step on the path to an agent step inside `if`/loops must be idempotent or safe to repeat.
- Resume continues from the top-level step index only; there is no step-path resume (engine comment, confirmed).
- The custom step must be thread-safe and stateless (concurrent fan-out calls one shared instance).
- Overlay-inserted step ids cannot contain `:`; engine-generated nested ids use `:`; handoff keys derived from ids need sanitising if they become file names.
- Run ids are auto-generated 8-hex; `run` has no option to set one (help shows only `-i`, `--json`).
- Inputs are typed (`string`, `number`, `boolean`); fan-out `items` must resolve to a list (else the step fails).
- Custom step code runs in-process with the CLI; handoff file paths come from `context.project_root` and `context.run_id`.

## Not verified

- Behaviour with the interactive (TTY) gate and with a real TTY for custom steps.
- Running a `.yml` with no `.specify/` directory at all (source suggests it works; not run).
- `step list` discovery of local steps through any other mechanism; `step add` from a catalog/URL.
- Whether `requires.speckit_version` is enforced; any minimum version for fan-out, do-while, custom steps, overlays (E8).
- `fan-in` `wait_for` listing nested ids (`fan:impl:0`); nested `if` inside loops inside fan-out; pause inside `switch` and `while`.
- Concurrent `resume` calls on the same run, or two runs sharing `_run/` keys.
- Overlays `replace`/`remove`/`insert_before` on nested anchors; overlay `set-priority`/`enable`/`disable`.
- Behaviour when the handoff JSON is malformed (the spike step would raise; the engine does not catch exceptions from `execute`, SRC) and when the project dir moves between pause and resume.
- Windows behaviour (macOS only).

## Appendix A: custom step source

`.specify/workflows/steps/agent/step.yml`
```yaml
step:
  type_key: agent
  name: Agent handover step
  version: "0.0.1"
```

`.specify/workflows/steps/agent/__init__.py`
```python
"""Spike: `agent` step type. Pauses until an external handoff file exists."""

from __future__ import annotations

import json
import os
import re
from pathlib import Path
from typing import Any

from specify_cli.workflows.base import StepBase, StepContext, StepResult, StepStatus


def _safe(key: str) -> str:
    return re.sub(r"[^A-Za-z0-9_.-]", "__", key)


class AgentStep(StepBase):
    type_key = "agent"

    def execute(self, config: dict[str, Any], context: StepContext) -> StepResult:
        step_id = config.get("id", "?")
        role = config.get("role")
        key = _safe(str(step_id))
        root = Path(context.project_root or ".")
        run_dir = root / "_run" / str(context.run_id)
        handoff = run_dir / "handoffs" / f"{key}.json"
        card = run_dir / "cards" / f"{key}.json"

        if handoff.is_file():
            data = json.loads(handoff.read_text(encoding="utf-8"))
            out = {"key": key, "role": role, "handoff_path": str(handoff), "handoff": data}
            # flatten scalar handoff fields so conditions can read steps.<id>.output.<field>
            for k, v in data.items():
                out.setdefault(k, v)
            if data.get("result") != "done":
                return StepResult(
                    status=StepStatus.FAILED,
                    output=out,
                    error=f"Agent step {step_id!r} reported result={data.get('result')!r}",
                )
            return StepResult(status=StepStatus.COMPLETED, output=out)

        card.parent.mkdir(parents=True, exist_ok=True)
        card_doc = {
            "run_id": context.run_id,
            "step_id": step_id,
            "key": key,
            "role": role,
            "item": context.item,
            "inside_fan_out": context.inside_fan_out,
            "task": config.get("task"),
            "handoff_path": str(handoff),
            "pid": os.getpid(),
        }
        card.write_text(json.dumps(card_doc, indent=2), encoding="utf-8")
        # Count executions (observability for the spike)
        with open(run_dir / "executions.log", "a", encoding="utf-8") as fh:
            fh.write(f"{step_id}\n")
        return StepResult(
            status=StepStatus.PAUSED,
            output={"key": key, "role": role, "card_path": str(card), "handoff_path": str(handoff)},
        )

    def validate(self, config: dict[str, Any]) -> list[str]:
        errors = super().validate(config)
        if not config.get("role"):
            errors.append(f"Agent step {config.get('id', '?')!r} is missing 'role'.")
        return errors
```

Notes on the source: the key is derived from `config["id"]` only. Inside fan-out the engine already makes the id unique (`parent:template:index`), so `context.item` is recorded in the card but is not part of the key. `executions.log` is spike instrumentation.

## Appendix B: workflow YAMLs

B1 `e1.yml` (gate handover; abort/retry variants differ in `options: [done, reject]`, `on_reject: abort|retry`, id)
```yaml
schema_version: "1.0"
workflow:
  id: e1-gate
  name: E1 gate handover
  version: "1.0.0"
inputs:
  verdict:
    type: string
    default: ""
steps:
  - id: first
    type: shell
    run: "echo first >> e1.log"
  - id: handover
    type: gate
    message: "Do the agent work described in the card"
    show_file: "card-e1.md"
    options: [done, failed]
    on_reject: skip
    verdict_input: verdict
  - id: last
    type: shell
    run: "echo last >> e1.log"
```

B2 `e2.yml`
```yaml
schema_version: "1.0"
workflow:
  id: e2-agent
  name: E2 custom agent step
  version: "1.0.0"
steps:
  - id: pre
    type: shell
    run: "echo pre >> e2.log"
  - id: implement
    type: agent
    role: developer
    task: "implement the thing"
  - id: post
    type: shell
    run: "echo post >> e2.log"
```

B3 `e3.yml`
```yaml
schema_version: "1.0"
workflow:
  id: e3-if
  name: E3 pause inside if
  version: "1.0.0"
inputs:
  touches_security:
    type: boolean
    default: false
steps:
  - id: before
    type: shell
    run: "echo before >> e3.log"
  - id: sec
    type: if
    condition: "{{ inputs.touches_security }}"
    then:
      - id: nested-pre
        type: shell
        run: "echo nested-pre >> e3.log"
      - id: security-review
        type: agent
        role: security-reviewer
      - id: nested-post
        type: shell
        run: "echo nested-post >> e3.log"
  - id: after
    type: shell
    run: "echo after >> e3.log"
```

B4 `e4.yml`
```yaml
schema_version: "1.0"
workflow:
  id: e4-loop
  name: E4 pause inside do-while
  version: "1.0.0"
steps:
  - id: loop
    type: do-while
    max_iterations: 3
    condition: "{{ steps.converge.output.remaining > 0 }}"
    steps:
      - id: mark
        type: shell
        run: "echo mark >> e4.log"
      - id: implement
        type: agent
        role: developer
      - id: converge
        type: agent
        role: team-lead
  - id: done
    type: shell
    run: "echo done >> e4.log"
```

B5 `e5.yml` (`e5-seq.yml` = same with `max_concurrency: 1`)
```yaml
schema_version: "1.0"
workflow:
  id: e5-fan
  name: E5 fan-out of agent steps
  version: "1.0.0"
steps:
  - id: fan
    type: fan-out
    items: ["story-a", "story-b", "story-c"]
    max_concurrency: 3
    step:
      id: impl
      type: agent
      role: developer
      task: "implement item"
  - id: join
    type: fan-in
    wait_for: [fan]
    output:
      summaries: "{{ fan_in.results | map('results') }}"
  - id: after
    type: shell
    run: "echo after >> e5.log"
```

B6 overlays (`ov1.yml`, `ov2.yml`)
```yaml
id: add-audit
extends: e1-gate
priority: 10
edits:
  - insert_after: handover
    step:
      id: audit
      type: shell
      run: "echo audit >> e6.log"
```
```yaml
id: add-agent
extends: e1-gate
priority: 5
edits:
  - insert_before: last
    step:
      id: extra-review
      type: agent
      role: reviewer
```

## Planning decisions (2026-11-17)

These go beyond binding decisions D1–D13. SRC means read from the 0.16.4 source and not run.

| # | Decision | Rationale | Alternatives rejected |
|---|---|---|---|
| P1 | The `agent` step completes only when `handoff.json` has `accepted: true`, and only `step done` writes that stamp. A rejected handoff is renamed `handoff.rejected.<n>.json`. | Otherwise any resume, including a sibling's batch resume in fan-out, completes on an unvalidated file. This keeps the Python free of validation logic (D3). | Validation in the Python (business logic in an unstable API surface). A separate draft file (adds a fifth per-run file to D5). |
| P2 | On an explicit restart, `step next` moves `runs/` to `runs.archive/<old_run_id>/`. | Keys from step ids (D5) would collide with a new run's ids and complete instantly. | Prefixing keys with the run id makes paths noisier and departs from D5. |
| P3 | The session id reaches the step as workflow input `session`, read from `context.inputs` (SRC `workflows/base.py` L48). | `run` has no option to set the run id (research "Constraints"), and step config templating for custom steps is unverified. | Templated `session:` in step config (UNVERIFIED). An env var (not per run). |
| P4 | `type: agent` with a `command:` key is safe, because the engine only infers `command` when `type` is absent (SRC `engine.py` L368). Adding `role:` to existing `command` steps in increment A is accepted, because the command `validate()` checks only `command`/`input`/`options`/`integration`/`model` (SRC `steps/command/__init__.py` L231-280). | Lets A check role coverage with no runtime change. | Keeping roles in `lane.yml` (a second source of step facts, against FR-017). |
| P5 | Step ids MUST match `^[a-z0-9][a-z0-9-]*$`. | Makes the `:` → `__` key mapping injective, and overlay ids already forbid `:` (E6). | Hash-based keys, which are unreadable in `runs`. |
| P6 | During B–C only, the micro package carries `workflow.agent.yml`, selected by manifest `orchestration.dispatch: agent-steps`. D deletes it. | Satisfies the D12-B switch without a second lane id appearing in discovery. | A parallel lane `micro-agent` (leaks into the proposal card). A preview pack overriding core (indirect). |
| P7 | Lane id precedence is project > pack > core, the same as roles. A same-layer duplicate is an error. | One consistent rule. D1 names the layers but not their precedence. | First-found wins (order-dependent). |
| P8 | Handoff bounds: summary ≤ 800 chars, file ≤ 8 KB. Reserved output names: `integration`, `model`, `options`, `input`, `key`, `role`, `card_path`, `handoff_path`. | Bounded return (FR-014). The engine reads the first four from step output (finding 10). | No bound (the spec forbids it). |
| P9 | `retry_cap` defaults to 2 per agent step. The cap converts the run to `result: failed`, which fails the engine run and leaves it resumable (E2). | FR-042, and the edge case "counts toward the retry cap". | Infinite re-pause, which hides failure. |
| P10 | `stale` is derived on read from `stale_after_min` (default 60, implement 120) and persisted on first observation. | Agents emit no heartbeat on every host. | Heartbeat files written by agents (not portable). |
| P11 | (Replaced 2026-12-23 by the owner: `step next` claims and `step done` closes, 011 `implement-lifecycle.md`.) Tracker mirror with `beads`: `step done` verifies `br` status and does not write it. The agent keeps claim/close. AzDO/GitHub are deferred to D or later. | Avoids a second writer to `br`. reins has no tracker write path today. | `step done` writing `br` (double close, PARTIAL SYNC risk). |
| P12 | Legacy runs (pre-B `workflow.yml` persisted in the run dir, E7) resume through `step next` as gate-only cards, and the engine keeps dispatching their `command` steps. | FR-025 and D13 without keeping the old coordinator path. | Migrating runs in place (forbidden: "no silent migration"). |
| P13 | Overlay migration strips `## <pack> overlay` sections even inside the extracted local-overlay region. User-edited pack sections are saved to `.agents/instructions/migrated-*.md`. | `extractLocalOverlay` runs to EOF (`OverlayPreserve.fs` L492-498), after `applyPack` appended pack sections (`Apply.fs` L671-698), so the current "local" text contains pack text. | Plain re-merge, which duplicates pack guidance as "user" content forever. |
| P14 | Host adapters ship with no permission-bypass flags. Opt-in is a manifest decision for a human. | Spec Kit adds `--yolo` (copilot L319) and `--force --trust` (cursor_agent L99-100) by default and documents `--dangerously-skip-permissions` via env (base.py L280). That is a security choice and not a default. | Copying Spec Kit's defaults. |
| P15 | SPEC-KIT DEGRADED: `step next` serves top-level steps from the lane `workflow.yml`, and a control-flow block becomes a human gate card. | Avoids reimplementing the engine. Open question Q7. | A full engine emulation in F#. |

## Code-map tooling (2026-11-17)

Desk research, not run. Versions and licences marked UNVERIFIED need checking before any installer ships.

| Tool | Layer | Gives | Interface | Main limit |
|---|---|---|---|---|
| Serena | query | symbols, references, implementations, symbol edits (LSP) | MCP | needs MCP-capable host; LSP cold start; GPL-3.0 (reported, UNVERIFIED) |
| ast-grep | structural | AST pattern search/rewrite | CLI | syntactic only; F# not listed |
| graphify | map (candidate) | graph.json with AST + call-graph pass, incremental cache | CLI/skill/MCP | schema undocumented; licence unknown (UNVERIFIED); no F#/Swift listed |
| SCIP indexers | map (candidate) | definitions/references index per commit | CLI per language | needs buildable project; no F#, Swift, Go indexer listed |
| codebase-memory-mcp | map+query (later spike) | SQLite graph, call graph | MCP | young; self-reported figures |
| universal-ctags | fallback | definitions only | CLI | no references |
| codesearch, mcp-codebase-search (in repo today) | semantic (optional, default none) | embedding search; leads only, never evidence (FR-058) | MCP | overlap Serena; codesearch binaries only for windows-x64, linux-x64, macos-arm64 |

Gaps in the repo today (read from `core/`, `src/`):
- MCP wiring exists only for Cursor, Claude Code and Windsurf.
- There is no persistent map and no staleness handling.
- `codesearch-install/SKILL.md` and `code-search/SKILL.md` disagree on priority.
- Degraded mode (`code-search.mdc`) says "stop before making structural claims", which blocks work instead of labelling it.

### Semantic layer: model and vector size (2026-11-17)

Desk research, not measured on our repos. Scores are mostly vendor-reported and not comparable across benchmarks.

| Lever | Measured effect | Evidence |
|---|---|---|
| Code-trained model instead of a general one | about +20 CoIR points (CodeRankEmbed 60.1 vs BGE-M3 39.3) | good; table from the model's own card |
| Cross-encoder reranking | top-20 miss rate 2.9% → 1.9% | moderate |
| AST (function-level) chunking | +4.3 Recall@5 | single paper |
| Hybrid BM25 + vector | mixed on NL→code; likely helps identifier queries | weak |
| Vector size, same model | about 1 point from full size down to 256 (voyage-code-3 92.28@1024 vs 91.34@256; EmbeddingGemma 69.67@768 vs 68.37@256) | good |

- **Decision**: vector size is not a selection criterion. 768 is not better as a number; BGE-M3 (1024) loses to a 768-class code model by about 20 points.
- **Current state**: both shipped tools default to a general MiniLM model at 384. `codesearch` is hybrid with AST chunking and has a `--model` switch (EmbeddingGemma available); `mcp-codebase-search` is vector-only. Neither lists F# or Kotlin; `codesearch` also lacks Swift.
- **Candidate default (local, CPU, permissive licence)**: `codesearch` with a code-trained model — CodeRankEmbed (137M, MIT) or jina-embeddings-v2-base-code (161M, Apache-2.0); hybrid on, AST chunks, no reranker.
- **Candidate upgrade**: voyage-code-3 via API, or Qwen3-Embedding-0.6B locally, plus reranking of the top 50. An API sends code off the machine, which conflicts with the "offline" statement in the code-search skill.
- **Unverified**: whether `codesearch` accepts an arbitrary model; CodeRankEmbed's vector size; CPU latency; licences (newer jina-code-embeddings are non-commercial, EmbeddingGemma has its own terms). No benchmark covers F#, Kotlin or Swift.
- **Session memory (016)**: for a few thousand short notes a full-text index may be enough; embeddings stay optional.

## Upstream skills: mattpocock/skills v1.3.2

Source https://github.com/mattpocock/skills (MIT, "Copyright (c) 2026 Matt Pocock"), tag v1.3.2, commit abeeaf95660ba9e8b7c753eb38f441ca707a8823 (2026-11-19); checked 2026-11-20. Four catalog skills (`grill-me`, `grilling`, `grill-with-docs`, `domain-modeling`) were copied from it before 2026-08-19 with no attribution and local edits. Replacing them with upstream verbatim, plus an own overlay `spec-grilling`, is in progress in this change (not yet verified). Upstream changes since our copy: `grilling` asks in rounds instead of one question at a time; `CONTEXT*.md` renamed to `GLOSSARY*.md`; `grill-with-docs` is a 7-line composition (ours: 113 lines).

| Skill | Size (lines/bytes) | Mechanism | Verdict | Where it lands |
|---|---|---|---|---|
| `diagnosing-bugs` | 138/8664 | No hypothesis until a one-command, red-capable, deterministic feedback loop exists | vendor, pending owner approval | diagnose run, increment E; supports FR-051..056 |
| `tdd` | 38/3629 | Tests only at pre-agreed seams, red before green, one vertical slice per cycle | vendor, pending owner approval | implement role module; seams agreed in the task brief by the planning role |
| `code-review` | 89/6721 | Fixed-point diff, two axes (Standards, Spec) in parallel fresh-context sub-agents | vendor, pending owner approval | review role and spec 017 |
| `research` | 12/832 | Background fresh-context agent, primary sources, one cited Markdown file | vendor, pending owner approval | spike lane |
| `writing-for-agents` | 81/10886 | Context pointers, progressive disclosure; "every word of an always-loaded pointer costs on every turn" | catalog-authoring time only, not installed into projects | authoring guide for catalog skills |
| `handoff` | 16/940 | References by path instead of copying; redacts secrets | idea only, not vendored | spec 016 |
| `implement-spec` | 42/2835 | Ticket frontier, one fresh sub-agent per ticket in its own worktree, a merger sub-agent, review on the integration branch | idea only, not vendored | fan-out design, increment D |
| `to-tickets` | 105/5812 | Tracer-bullet vertical slices sized to one context window, with blocking edges | idea only, not vendored | planning role brief |
| `retro` | 44/4369 | Prefers a deterministic check over a written rule | idea only, not vendored | matches the enforcement principle (FR-065) |
| `prototype` | 26/2931 | Throwaway code answering one question | idea only, not vendored | spike lane |
| `to-spec`, `triage`, `wayfinder`, `setup-matt-pocock-skills`, `ask-matt`, `wizard`, `pr`, `teach`, `to-questionnaire`, `wait-what`, `misc/*`, `in-progress/*` | - | - | skip | overlap with Spec Kit / the tracker / the coordinator, or unrelated |

- Upstream skills call each other with "Call the Skill tool with X", and some expect files written by its setup skill (`docs/agents/*.md`, `CODING_STANDARDS.md`, `.out-of-scope/`), so each candidate needs a dependency check before vendoring.
- Mechanisms were read from the files at the pinned commit; effectiveness is not measured.


## T024 re-run (2026-11-23)

Re-run of E2 and E5 with the stamp rule: the step reads the session from `context.inputs["session"]`, writes card and handoff under `_code_agent/<session>/runs/<key>/`, and completes only when `handoff.json` has `accepted: true`.

Tool: `specify` CLI 0.16.4 (`specify version`), Python 3.12.13, macOS arm64. Fixture (outside the repo): `<scratch>/t024-fixture`. As in the original spike, the fixture is a bare `.specify/` directory (no `specify init`) plus `.specify/workflows/steps/agent/{step.yml,__init__.py}`, `e2.yml` and `e5.yml` (Appendix B2 and B5 with a `session` string input added). All calls ran in the fixture directory with stdin from `/dev/null`.

| Experiment | Expected | Observed | Result |
|---|---|---|---|
| E2 no handoff | `paused` at `implement`, card written | `paused`, `_code_agent/s-e2/runs/implement/card.json` | pass |
| E2 resume, no handoff | still `paused` | `paused`, exit 0 | pass |
| E2 resume, handoff without `accepted` | still `paused` | `paused`, exit 0 | pass |
| E2 resume, handoff `accepted: false` | still `paused` | `paused`, exit 0 | pass |
| E2 resume, handoff `accepted: true` | `completed` | `completed`, `e2.log` = `pre`, `post` | pass |
| E5 `max_concurrency: 3`, 3 items | 3 cards under `runs/` after one `run` | `fan__impl__0/1/2/card.json`, status `paused` (`current_step_id` `fan:impl:2`) | pass |
| E5 stamp all 3, one resume | `completed` | `completed`, all steps `completed`, `e5.log` = `after` | pass |

No deviation from the E2/E5 findings above. The reported `current_step_id` for the fan-out is still the last writer (`fan:impl:2`), so the pending set must come from the cards.

Commands (each run from the fixture directory; `<id>` = run id printed by `run`):

```text
specify version
specify workflow run e2.yml -i session=s-e2 --json
specify workflow resume <id> --json                 # no handoff -> paused
# write runs/implement/handoff.json without "accepted"
specify workflow resume <id> --json                 # paused
# rewrite it with "accepted": false
specify workflow resume <id> --json                 # paused
# rewrite it with "accepted": true
specify workflow resume <id> --json                 # completed
specify workflow run e5.yml -i session=s-e5 --json  # 3 cards, paused
# write runs/fan__impl__{0,1,2}/handoff.json with "accepted": true
specify workflow resume <id> --json                 # completed
specify workflow status <id> --json
```

Handoffs were `{"result": "done", "summary": "...", "artifacts": []}` plus the `accepted` field as stated. Driver script (not in the repo): `.../scratchpad/t024-drive.py`.

Final step files (`.specify/workflows/steps/agent/` in the fixture). Changes against Appendix A: session from `context.inputs`, new directory layout, `accepted is True` required (unparsable or unstamped handoff stays paused), flattened fields come from `outputs{}`, whole body in `try/except` returning FAILED, no `executions.log`/`pid`, card written only when absent.

```yaml
# step.yml
step:
  type_key: agent
  name: Agent handover step
  version: "0.0.2"
```

```python
# __init__.py
"""T024 fixture: `agent` step type. Completes only on a handoff stamped accepted: true."""

from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Any

from specify_cli.workflows.base import StepBase, StepContext, StepResult, StepStatus


def _safe(key: str) -> str:
    return re.sub(r"[^A-Za-z0-9_.-]", "__", key)


class AgentStep(StepBase):
    type_key = "agent"

    def execute(self, config: dict[str, Any], context: StepContext) -> StepResult:
        step_id = config.get("id", "?")
        role = config.get("role")
        try:
            session = (context.inputs or {}).get("session")
            if not session:
                return StepResult(status=StepStatus.FAILED, output={}, error="Missing input 'session'")
            key = _safe(str(step_id))
            root = Path(context.project_root or ".")
            run_dir = root / "_code_agent" / str(session) / "runs" / key
            handoff = run_dir / "handoff.json"
            card = run_dir / "card.json"

            if handoff.is_file():
                try:
                    data = json.loads(handoff.read_text(encoding="utf-8"))
                except ValueError:
                    data = None
                if isinstance(data, dict) and data.get("accepted") is True:
                    out = {"key": key, "role": role, "handoff_path": str(handoff)}
                    outputs = data.get("outputs")
                    for k, v in (outputs if isinstance(outputs, dict) else {}).items():
                        out.setdefault(k, v)
                    if data.get("result") != "done":
                        return StepResult(
                            status=StepStatus.FAILED,
                            output=out,
                            error=f"Agent step {step_id!r} reported result={data.get('result')!r}",
                        )
                    return StepResult(status=StepStatus.COMPLETED, output=out)
                # unparsable or unstamped handoff: stay paused

            run_dir.mkdir(parents=True, exist_ok=True)
            if not card.is_file():
                card_doc = {
                    "run_id": context.run_id,
                    "step_id": step_id,
                    "key": key,
                    "role": role,
                    "item": context.item,
                    "inside_fan_out": context.inside_fan_out,
                    "task": config.get("task"),
                    "handoff_path": str(handoff),
                }
                card.write_text(json.dumps(card_doc, indent=2), encoding="utf-8")
            return StepResult(
                status=StepStatus.PAUSED,
                output={"key": key, "role": role, "card_path": str(card), "handoff_path": str(handoff)},
            )
        except Exception as exc:  # never raise out of the engine thread
            return StepResult(status=StepStatus.FAILED, output={}, error=f"{type(exc).__name__}: {exc}")

    def validate(self, config: dict[str, Any]) -> list[str]:
        errors = super().validate(config)
        if not config.get("role"):
            errors.append(f"Agent step {config.get('id', '?')!r} is missing 'role'.")
        return errors
```

## D entry spikes (a)–(d) (2026-11-26)

Tool: `specify` CLI 0.16.4, Python 3.12.13, macOS arm64 (Darwin). Windows UNVERIFIED. Fixture outside the repo: `<scratch>/d-spikes/proj` (bare `.specify/` plus the T024 `agent` step, which needs input `session` and completes only on a handoff with `accepted: true`). All calls: `env AGENTIC_PIPELINE_HOME=<scratch>/aphome specify workflow run|resume <...> --json < /dev/null`. Agents were simulated by writing `_code_agent/<session>/runs/<key>/handoff.json` (`{"accepted":true,"result":"done","outputs":{...}}`); `outputs` fields are flattened into the step output. `~/.agentic-pipeline` (one file `workspace-registry.json`, 4704 bytes, Nov 25 13:27) and `~/.specify` (absent) were identical before and after.

| Q | Verdict | One-line result |
|---|---|---|
| (a) gate inside `if` | PASS | Gate fires once, is not re-armed on replay; the `if` body re-runs from its first step on every resume. |
| (b) `fan-out` + `if` inside `do-while` | PASS, with one trap | Batch resume works in iterations 1 and 2; cap stops the loop; a gate after the loop works. An agent step nested inside an `if` inside the loop is NOT iteration-scoped. |
| (c) `fan-out.items` from agent output | PASS | `{{ steps.planning.output.parallel_tasks }}` resolves to a list; item is the raw JSON value; empty list completes; missing or non-list fails. |
| (d) `if` branch in state | PASS | `step_results.<if>.output.condition_result` is `true`/`false`; the untaken branch has no `step_results` keys. |

### (a) Gate inside `if`

Workflow `wa.yml`: agent `planning` -> `if sec` (`{{ steps.planning.output.touches_security }}`) with body shell `sec-pre` -> agent `sec-agent` -> gate `sec-gate` (`options: [approve, reject]`, `on_reject: abort`, `verdict_input: verdict`) -> shell `sec-post`; then top-level shell `after` (each shell appends its name to `wa.log`). `wa2.yml` is the same with a second agent `sec-fix` between the gate and `sec-post`.

Observed (run `88d041b3`, `wa.yml`):

| Call | Result |
|---|---|
| `run` | paused at `planning` |
| handoff `planning` `{"touches_security": true}`, `resume` | paused, `current_step_id: sec-agent`, `current_step_index: 1` (parent index) |
| handoff `sec-agent`, `resume` | paused, `current_step_id: sec-gate`, payload has the `gate` block (`options`, `choice: null`) |
| `resume -i verdict=approve` | `completed`; `wa.log` = `sec-pre` x3, `sec-post` x1, `after` x1 |

- `sec-pre` ran once per `run`/`resume` that reached the `if` (3 times); `sec-post` once; the gate fired once and was not re-armed.
- `wa2.yml` (run `9be1312e`): after `resume -i verdict=approve` the run paused at `sec-fix`. Two further `resume` calls WITHOUT `-i` replayed the body: the gate completed instantly each time (no pause), because the engine stored the verdict in `inputs.json` (`{"session":"sa2","verdict":"approve"}`). `log.jsonl` shows `sec-gate` `paused` once, then `completed` 3 times. `wa2.log`: `sec-pre` x4.
- `-i verdict=reject` (run `fae6266b`): `status: aborted`, exit 1, `"error":"Gate rejected by user at step 'sec-gate'"`; a reject inside an `if` aborts the whole run.
- False branch (run `01dd204a`, `-i session=sa3`, `touches_security: false`): `completed`; `step_results` keys `planning, sec, after` only; no `sec-pre`, no gate, no card for `sec-agent`.
- Consequence: the verdict is a run-level input that persists, so a second gate in the same run reusing `verdict_input: verdict` would complete without pausing (inferred from the stored input, not run); each gate needs its own `verdict_input` name. All steps before the gate in the `if` body must be idempotent (R5).

### (b) `fan-out` and `if` inside `do-while`

Workflow `wb.yml` (`max_iterations: 2`, condition `{{ steps.converge.output.remaining > 0 }}`):

```yaml
inputs: {session: {type: string, default: sb}, flag: {type: boolean, default: true}, verdict: {type: string, default: ""}}
steps:
  - id: loop
    type: do-while
    max_iterations: 2
    condition: "{{ steps.converge.output.remaining > 0 }}"
    steps:
      - {id: mark, type: shell, run: "echo mark >> wb.log"}
      - id: fan
        type: fan-out
        items: ["a", "b"]
        max_concurrency: 2
        step: {id: impl, type: agent, role: developer}
      - {id: join, type: fan-in, wait_for: [fan]}
      - id: chk
        type: if
        condition: "{{ inputs.flag }}"
        then:
          - {id: inif, type: agent, role: tester}
      - {id: converge, type: agent, role: team-lead}
  - id: esc
    type: gate
    message: "cap reached, escalate"
    options: [continue, reject]
    on_reject: abort
    verdict_input: verdict
  - {id: done, type: shell, run: "echo done >> wb.log"}
```

Step ids (from `log.jsonl` and `state.json`) and the agent keys the step derives (`[^A-Za-z0-9_-]` -> `__`):

| Step | Iteration 1 id | Iteration 2 id | Agent key (iteration 2) |
|---|---|---|---|
| shell | `mark` | `loop:mark:1` | - |
| fan-out parent | `fan` | `loop:fan:1` | - |
| fan-out child | `fan:impl:<i>` | `loop:fan:1:impl:<i>` | `loop__fan__1__impl__<i>` |
| fan-in | `join` | `loop:join:1` | - |
| if | `chk` | `loop:chk:1` | - |
| agent inside `if` | `inif` | `inif` (NOT prefixed) | `inif` |
| agent | `converge` | `loop:converge:1` | `loop__converge__1` |

Grammar: iteration 1 plain; iteration N>=2 prefixes `<loop>:` and appends `:<N-1>` to the loop-body step id (so the fan child is `<loop>:<fan>:<N-1>:<template>:<i>`). Steps nested inside an `if` body keep their plain id in every iteration (observed for `inif`).

Observed run `da5bc13c`:

- `run`: both iteration-1 fan cards emitted in one pass (`fan__impl__0`, `fan__impl__1`), `current_step_id: fan:impl:1` (last writer). Both handoffs written, ONE `resume` -> next pause `inif`; handoff -> pause `converge`; handoff `{"remaining":2}` -> iteration 2: both `loop__fan__1__impl__0/1` cards emitted together; both handoffs, ONE `resume` -> pause at `loop:converge:1`. So batch resume works in iterations 1 and 2.
- TRAP: in iteration 2 the `if` `loop:chk:1` took the `then` branch, but `inif` found iteration 1's handoff at key `inif` and completed instantly: no card, no pause. Any agent inside an `if` inside a loop reuses the first iteration's handoff and output unless the orchestrator deletes or rotates that handoff between iterations. Do not rely on a nested `if` agent being re-run per iteration.
- Handoff `loop__converge__1` `{"remaining":5}` (condition still true, cap 2): loop ended after 2 iterations (no `loop:*:2` ids), next pause was the gate `esc` (`current_step_index: 1`). `resume -i verdict=continue` -> `completed`. So cap then escalation gate PASSES. Condition reads the aliased `steps.converge` (latest iteration).
- Replay: every `resume` while paused inside the loop re-executes the loop from iteration 1 (completed items finish instantly from handoffs). `wb.log`: `mark` x9, `done` x1. Once past the loop (resume at `current_step_index >= 1`) the loop is not replayed.
- `loop:join:1` with `wait_for: [fan]` aggregated iteration 2's fan results (`s: A2`, `B2`), not iteration 1's.
- Fallback (sequential implement loop without fan-out): not run, not needed since (b) passes.

### (c) `fan-out.items` from an earlier agent output

Workflow `wc.yml`: agent `planning` -> `fan-out` with `items: "{{ steps.planning.output.parallel_tasks }}"`, `max_concurrency: 2`, template `{id: impl, type: agent, role: developer, task: "do {{ item.name }} / {{ item }}"}` -> `fan-in` -> shell `after`. Planning handoff `outputs`:

| Handoff `parallel_tasks` | Result |
|---|---|
| `[{"name":"x","files":["f1"]},{"name":"y","files":[]}]` | `paused`, 2 cards (`fan__impl__0/1`); after both handoffs one `resume` -> `completed` |
| `[]` | `completed` immediately; `fan` output `items: [], item_count: 0, results: []`; no agent card or directory; `after` ran |
| key absent | `failed`, exit 1: `Fan-out step 'fan': 'items' must resolve to a list, got NoneType from '{{ steps.planning.output.parallel_tasks }}'.` |
| `"x,y"` (string) | `failed`, exit 1: `... must resolve to a list, got str from ...` |

- Each item is the raw JSON value (here an object). The step receives it as `context.item` and the card carries it: `"item": {"name": "x", "files": ["f1"]}`, `"inside_fan_out": true`, `"step_id": "fan:impl:0"`.
- The engine does NOT expand `{{ item }}` inside the template's own config for a custom step: the card holds `"task": "do {{ item.name }} / {{ item }}"` literally. A step that needs it must read `context.item` (or evaluate the expression itself).
- Consequence: the planning agent must always write `parallel_tasks` as a list (empty list is the explicit "nothing to parallelise" case); a missing key kills the run, so the handoff validator should default it.

### (d) `if` branch in state

`state.json` `step_results.<if-id>` (run `88d041b3`, true; run `01dd204a`, false):

```json
"sec": {"type": "if", "integration": null, "model": null, "options": {}, "input": {},
        "output": {"condition_result": true}, "status": "completed", "error": null}
"sec": {"type": "if", ... "output": {"condition_result": false}, "status": "completed", "error": null}
```

- True branch: nested ids (`sec-pre`, `sec-agent`, `sec-gate`, `sec-post`) appear as top-level `step_results` keys, flat, with no parent link. False branch: they are absent (`planning, sec, after` only). Inside a loop the same fragment appears per iteration (`chk` / `loop:chk:1`, `condition_result: true`). The `--json` payloads of `run`/`resume` do not include `condition_result`; it is only in `state.json` (`status --json` not run in this spike).

### Design consequences for lane D

- Security: `if` + agent + gate is supported; replay re-runs pre-gate shell steps (keep them idempotent); reject aborts the run; give each gate its own `verdict_input`.
- Converge: `do-while` with `max_iterations` cap followed by an escalation gate works; do not put an agent inside an `if` in the loop body (stale handoff on iteration >= 2) or rotate its handoff between iterations.
- Implement: `fan-out` over `steps.<planning>.output.parallel_tasks` works with batch resume; guard against missing/non-list; per-item data is in the card `item`, not in expanded template text.

### Not verified

Gate or `switch` inside a loop body; `else` branch; `max_concurrency` omitted with the expression form; fan-in `wait_for` of child ids; loop condition turning false on iteration 2 (only the cap path was run in (b)); Windows.


## Increment E spike: map provider (2026-12-17)

Question: which tool fills the `map` layer (FR-057, FR-059, FR-060)? Measured, not desk research. Everything ran on copies in a scratch directory (`git clone` of the commit, so no tool wrote into a real repo). Raw data and scripts are not in the repo.

**Versions and sources**

| Tool | Version | Source | Licence |
|---|---|---|---|
| graphify | 0.8.13 (already installed); `graphify update` = AST pass only | PyPI package, `~/.local/bin/graphify` | MIT |
| scip-dotnet | 0.2.16 (writes `tool_info.version` `0.1.0-SNAPSHOT` into the index) | `dotnet tool install scip-dotnet` (nuget.org) | Apache-2.0 |
| scip CLI (to read and lint `.scip`) | v0.10.0, sha256 `7ea20039…0779` matches the release `.sha256` | GitHub release `scip-darwin-arm64.tar.gz` | Apache-2.0 |
| codebase-memory-mcp | v0.13.0, sha256 `c4ec889c…93ba` matches `checksums.txt` | GitHub release `codebase-memory-mcp-darwin-arm64.tar.gz` | MIT |

Machine: macOS arm64, .NET SDK 11.0.100, 12 cores. Not run: the `install` verb of codebase-memory-mcp (it edits client configs), any graphify mode that dispatches an LLM, the third-party ScipSharp F# indexer (not an official channel, so not installed).

**Subjects**

| Subject | Commit | Content |
|---|---|---|
| this repo, F# | `c6711ef` | `src/Agentic.Tool` 69 `.fs`, plus tests 108 `.fs` in all, 47k lines; also Markdown, PowerShell, YAML |
| owner's C# project A (from the workspace registry) | (private) | 12 `.csproj`, 77 `.cs` (+20 in `external/`), .NET 10 with C# 14 `extension` blocks |

Of the registered projects with `.csproj` files this one was picked for size: another registered project has 765 `.cs` files, so 20 hand-checked symbols would say less.

### Method for caller accuracy

- 20 symbols per subject: F# 8 public functions, 6 private functions, 6 types; C# 10 public methods, 4 private methods, 6 types. Chosen by a seeded random draw over names that are defined once and used in at least 2 files. Replaced after the draw: one F# local variable that is not a symbol (`mismatches`).
- Truth: for each symbol, every word match found by `rg`/`grep` read by hand; homonyms (a local `nonBlank` in another file, test-local `withSession`), comments and string literals dropped. Serena was not available in this session, so reading the code is the truth.
- Unit: **files** that reference the symbol (definition line excluded). Line-level truth would need a compiler. Counts are summed over the 20 symbols: F# truth = 34 file hits, C# truth = 44.
- Interface calls: a call through an interface counts as a reference to the interface method and its implementation; both are counted as one symbol by name.
- A field named like a type (`b.Discovery` against `type Discovery`) is not a reference to the type in the truth. This costs codebase-memory-mcp 5 of its 6 F# false positives.

### 1. Coverage

| Tool | F# (this repo) | C# (project A) |
|---|---|---|
| graphify | **0 F# files, 0 nodes** (no F# grammar). All 4035 nodes come from Markdown/JSON/PowerShell | 97 `.cs` files, 355 nodes (classes and some methods); no fields, no cross-file symbol resolution |
| scip-dotnet | **0 documents**: "the file extension `.fsproj` is not associated with a language". It accepts only a `.sln` and loads C#/VB projects | 76 source documents (+44 compiler-generated `obj/` documents), 451 non-local symbols. Missed: 9 files of the one project not in the `.sln` |
| codebase-memory-mcp | **108 of 108 `.fs` files**; src nodes: 1769 Function, 201 Type, 63 Module. `Steps.fs`: 230 Function nodes against 248 top-level `let` (93%). Module-level values such as `let scanRoots = [...]` have no node. Whole-repo parse: 7.8% of files partly parsed (47 files report error ranges) | 97 `.cs` files, 93 Class, 5 Interface, 165 Method, 136 Field. Understands the C# 14 `extension` members |

### 2. Caller accuracy (files, 20 symbols per subject)

| Tool | Subject | TP | FP | FN | Recall | Precision |
|---|---|---|---|---|---|---|
| graphify | F# | 0 | 0 | 34 | 0.00 | n/a |
| graphify | C# | 5 | 0 | 39 | 0.11 | 1.00 |
| scip-dotnet | F# | 0 | 0 | 34 | 0.00 | n/a |
| scip-dotnet | C# | 37 | 0 | 7 | **0.84** | **1.00** |
| codebase-memory-mcp, `CALLS` edges only | F# | 19 | 1 | 15 | 0.56 | 0.95 |
| codebase-memory-mcp, `CALLS` edges only | C# | 17 | 0 | 27 | 0.39 | 1.00 |
| codebase-memory-mcp, `CALLS` + `USAGE` edges | F# | 30 | 6 | 4 | **0.88** | 0.83 |
| codebase-memory-mcp, `CALLS` + `USAGE` edges | C# | 37 | 0 | 7 | **0.84** | **1.00** |

Why each tool misses or errs:

- **graphify**: only same-file calls are resolved (`calls` 116 of 2909 edges); the 5 hits are private helpers used in their own file. Nothing crosses a file.
- **scip-dotnet** C#, 7 misses: 6 are members declared in a C# 14 `extension(IServiceCollection services) { ... }` block (two `Add...` service-registration methods, 3 call sites each: the indexer emits no symbol for them), and 1 is a file in a project outside the solution. Interface dispatch is handled: calls to the interface method resolve once the implementation is also taken by name; when only the implementation's symbol is looked up, recall drops to 0.68, so a slice must follow the `relationships` of the symbol.
- **codebase-memory-mcp** C#, 7 misses, all calls through an interface (4 repository and service methods, 6 call sites) plus one method group inside a lambda. Without `USAGE` edges a type's users are lost, so a slice must read `CALLS` and `USAGE`.
- **codebase-memory-mcp** F#, 4 misses and 6 FP: `scanRoots` (a value, no node: 2 FN), `UserArtifact` (type annotation in `Apply.fs`: 1 FN), `RoleLimits` (used only in a test: 1 FN). False positives: `nonBlank` (a same-named local in `Verify.fs`: 1 FP, a real homonym error) and `FilesCheck`, `Discovery` (record fields with the type's name: 5 FP, arguable). It resolves by name, not by type.

Not compared: line numbers and the caller's own symbol. codebase-memory-mcp returns the calling function (`trace_call_path`: `Steps.prepareAgent`, `Steps.resolvePlaced`); SCIP returns ranges, and the enclosing symbol needs `enclosing_range` (present for definitions).

### 3. Speed and incrementality

Wall clock, `/usr/bin/time`, warm disk cache, one run each, so read the order of magnitude and not the decimals.

| Tool | F# repo full | F# repo, 1 file touched | C# repo full | C# repo, 1 file touched | Incremental? |
|---|---|---|---|---|---|
| graphify `update` | 1.4 s (422 files, 12 workers) | 0.7 s | 1.2 s | 1.4 s | Yes, per-file hash cache (`manifest.json`, `ast_hash`); skips when topology is unchanged |
| scip-dotnet | not applicable | not applicable | 8.7 s cold (includes its own `dotnet restore`); 6.4 s warm | 6.4 s | **No**: whole solution every time. Needs a prior restore (network for uncached packages), not a compile |
| codebase-memory-mcp `index_repository` | 1.6 s (`fast` mode 0.4 s; `moderate` 2.8 s) | 2.5 s | 1.5 s | 1.4 s | Yes (file hashes in the store; "no change" re-run 0.9 s), but the result is not byte-identical to a fresh build: 8626 nodes after incremental runs against 8623 from a clean store, 25594 against 25654 edges |

About 1 s of each codebase-memory-mcp CLI call is the temporary daemon start (`daemon start` removes it).

Determinism: scip-dotnet gave **byte-identical** `index.scip` on three runs (including one with a comment line appended to a source file and one with the network denied). codebase-memory-mcp gave identical edge sets on repeated runs over the same store and on two fresh stores; as above, store history changes the result slightly. graphify `update` rewrote nothing on a second run.

### 4. Tokens and network

- LLM tokens: **0** for all three. Evidence beyond "no API key set": the runs were repeated under `sandbox-exec` denying outbound network (`curl` returned 000 in the same sandbox) and indexing still succeeded for codebase-memory-mcp, graphify and scip-dotnet (scip-dotnet after a restore).
- graphify: `graphify update` is AST only and prints "no LLM needed". `graphify extract` and the skill's semantic pass need a backend (Gemini, Claude, OpenAI, ...) and spend tokens; they were not run. Documents and Markdown nodes in the graph are structural only.
- codebase-memory-mcp: its default `full` mode is "all + semantic"; the semantic part is local (BM25 and token vectors stored in the SQLite file, `SEMANTICALLY_RELATED` edges), no model call. UI and update checks exist (`--ui`, `update` verb); not exercised.

### 5. Output and slice cutting

| | graphify | scip-dotnet | codebase-memory-mcp |
|---|---|---|---|
| Artifact | `graphify-out/graph.json` (networkx node-link; 3.3 MB F#, 8.1 MB C#), `graph.html`, report | `index.scip`, protobuf, 0.5 MB for 76 files | SQLite store in `~/.cache/codebase-memory-mcp/<project>.db` (37 MB F#, 17 MB C#); optional `--persistence true` writes `.codebase-memory/graph.db.zst` (4.2 MB) plus `artifact.json` |
| Schema documented? | No (`relation` values seen: contains, calls, method, inherits, references) | **Yes**: `scip.proto` in the open SCIP spec, versioned, many consumers | Tool arguments are documented by `--help`; the SQLite tables are not (`user_version` 7); the artifact has `schema_version: 2` |
| Commit stamp | `built_at_commit` in `graph.json` | none (only `project_root`); the caller adds it | `index_checkout` row and `artifact.json.commit` (`git-clean-head`) |
| Read from F# | `System.Text.Json`, easy | needs protobuf (`Google.Protobuf`) or `scip print --json`; the CLI has no Windows binary | shell out to `codebase-memory-mcp cli search_graph / trace_call_path / query_graph` (Cypher), or open the SQLite file |
| Slice cutting | file -> nodes by `source_file`, callers by `calls` edges; fits trivially but empty for F# and cross-file | file -> `Document.symbols`, symbol -> occurrences; callers need an index inverted in memory; no module dependency graph beyond what occurrences show | `search_graph --file-pattern` (symbols of a file), `trace_call_path --direction inbound/outbound --depth`, `get_architecture`; outputs are compact text tables (`cols:` header) |

Effort for `reins` to cut a slice (files, symbols, direct callers/dependents, within a token budget) from a CLI call or SQLite: a few hundred lines of F#. The budget is applied by ranking (seed symbols first, then direct callers, then dependents) and cutting at `brief_limit` bytes. Format stability is the weak point of codebase-memory-mcp: the CLI text tables are not a contract, so the adapter must pin `version` and the manifest must record which version produced the slice.

### 6. Operations

| | graphify | scip-dotnet (+ scip CLI) | codebase-memory-mcp |
|---|---|---|---|
| Licence | MIT | Apache-2.0 | MIT |
| Binaries | Python package; any OS with Python | .NET tool (needs the SDK, any OS); `scip` CLI releases: darwin and linux only, **no Windows** | static binary: darwin amd64/arm64, linux amd64/arm64 (portable variants), windows amd64/arm64 (`.zip`); release has `checksums.txt` and sigstore bundles |
| Must the project build? | no | restore yes (network or a warm cache), compile no; fails on a project it cannot load | no |
| Network at index time | no | only for `dotnet restore` | no |
| Stamp with a commit | yes, built in | caller adds it | yes, built in |
| Languages | tree-sitter set without F# | C# and VB only | claims 66+; **F# works**, parse is partial in places (7.8% of files here) |

### Recommendation

1. **Primary `map` provider: codebase-memory-mcp**, called as a CLI by `reins` (not as an MCP server, so FR-063 holds: the map is a file or CLI output on every host). It is the only candidate that covers F# and C# with one binary on every platform, needs no build, and stamps a commit. Measured: F# recall 0.88 and C# recall 0.84, at precision 0.83 and 1.00.
2. **Not a per-language split now.** scip-dotnet reaches the same C# recall (0.84, precision 1.00) and is compiler-accurate, but it covers none of F#, adds a restore step, has no incremental mode and no Windows `scip` CLI. Its misses (C# 14 `extension` members) and codebase-memory-mcp's misses (interface dispatch) are different, so the union would be near complete. Keep it as an optional `map` provider `scip-dotnet` for C#-only projects that need precision; it needs a parser for the protobuf and a second adapter, which is more than the first increment should carry.
3. **Rejected: graphify as `map`.** F# recall 0.00, C# 0.11. It stays useful for docs (its own skill) but not as the code map. The documented caution in FR-062 ("F# is covered by Serena only") is revised: F# is covered by `query` (Serena) and, at the approximate level, by codebase-memory-mcp.
4. **F# fallback if codebase-memory-mcp is not installed or breaks:** no `map` for F#; `step next` writes a slice from `rg` word matches of the task's symbols (file list only, `approximate`, labelled `provider: fallback`), as FR-062 already allows. Serena `query` plus FR-061 (live confirmation before changing a public signature or deleting a symbol) covers correctness; the map is only for orientation.
5. **Rule that follows from the numbers:** a slice from codebase-memory-mcp must read `CALLS` and `USAGE` edges together (CALLS only: recall 0.56 F#, 0.39 C#), must state that interface-dispatch callers and same-named homonyms can be wrong, and keeps FR-061 as it is.

### Proposed map slice format

A Markdown file under `_code_agent/<session>/runs/<key>/map-slice.md`, referenced by path from the brief (FR-013), counted in `brief_est_tokens` (FR-045):

```markdown
---
map_provider: codebase-memory-mcp
map_provider_version: 0.13.0
map_commit: c6711efeba8a87da9bbd3a2ea238e80e2d2cfa31   # commit the map was built from
head_commit: c6711efeba8a87da9bbd3a2ea238e80e2d2cfa31  # HEAD when the slice was cut
stale: false                  # true when map_commit != head_commit (FR-060); a stale slice is labelled, never hidden
approximate: true             # always (FR-060)
languages: [fsharp]           # with coverage notes below
budget_tokens: 1500
truncated: false
---
# Map slice: <task id>
## Seeds
- src/Agentic.Tool/Steps.fs:858 `resolvePlacedChecked` (Function, public)
## Files (ranked)
- src/Agentic.Tool/Steps.fs — 2 symbols
## Callers (direct, CALLS+USAGE)
- Steps.prepareAgent (src/Agentic.Tool/Steps.fs:2595) -> resolvePlacedChecked
## Dependents (files that reference seed files)
- tests/Agentic.Tool.Tests/LegacyCleanupTests.fs
## Caveats
- name-based resolution: interface calls and same-named locals may be wrong or missing
- not covered: <languages without a map provider>
```

**Manifest keys** (under the code-intelligence block of FR-057): `code_intel.map.provider` (`codebase-memory-mcp` | `scip-dotnet` | `none`), `code_intel.map.version` (pinned; slice cutting is validated only against it), `code_intel.map.path` (the store or artifact; default `.codebase-memory/graph.db.zst` when persisted, else the tool's cache), `code_intel.map.languages` (declared per FR-062; `verify` reports the rest), `code_intel.map.rebuild` (`on_head_change` | `manual`), `code_intel.map.max_age_commits` (staleness threshold, default 0), `code_intel.map.slice_budget_tokens`, `code_intel.map.edges` (default `[CALLS, USAGE]`), `code_intel.map.persist_in_git` (default false), and `code_intel.map.fallback` (`rg-words`).

### Open questions for the owner

1. Is a **second provider for C#** worth it? scip-dotnet gives compiler precision (recall 0.84, precision 1.00) but adds a restore, a build-ish step and a protobuf parser; the union with codebase-memory-mcp is near complete.
2. May the map be **committed to git** (`.codebase-memory/graph.db.zst`, 4 MB here, `merge=ours`)? It makes the map reproducible per commit for the dark factory but adds a binary to every commit; the alternative is a CI-built artifact per commit.
3. Rebuild policy for the dark factory: on every commit (about 2 s here, but the store is not byte-identical to a clean build) or clean rebuild on every commit (about 2 s as well)? Clean is deterministic and is the safe default.
4. codebase-memory-mcp is a young project with a fast release cadence (v0.12.1 in October, v0.13.0 in December) and an installer that edits client configs. Pin the version and checksum in the installer, and never run its `install` verb?
5. FR-062 text: change "F# is covered by Serena only" to the measured statement above?

### Not measured

- Windows and Linux runs: only macOS arm64. Binaries exist for windows-x64, linux-x64 and macos-arm64 for codebase-memory-mcp; for scip-dotnet as a .NET tool by design; the `scip` CLI has no Windows build.
- F# via ScipSharp (not an official channel; not installed), Serena as the truth, line-level and enclosing-symbol accuracy, and a repo above 800 files. Timings are single runs.
- graphify `extract` and the semantic pass (not run, would spend tokens), and codebase-memory-mcp as an MCP server, its UI and the `update` verb.
- Whether the F# parse errors (7.8% of files partly parsed here) cluster in constructs that matter (computation expressions, active patterns); only symbol counts were compared.
