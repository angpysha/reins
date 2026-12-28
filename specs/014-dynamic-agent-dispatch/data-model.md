# Data Model: 014 Dynamic Agent Dispatch

Schemas with examples live in [contracts/](./contracts/). This file lists fields and state transitions only.

## Lane package

The package is `core|packs/<p>|.agents` → `workflows/<workflow-id>/{workflow.yml, lane.yml}`.

| Field (`lane.yml`) | Type | Req | Notes |
|---|---|---|---|
| `lane` | string `^[a-z][a-z0-9-]*$` | yes | Lane id the human replies with (e.g. `micro`) |
| `workflow` | string | yes | Must equal `workflow.id` in the sibling `workflow.yml` |
| `when` | string ≤ 160 | yes | When to choose it |
| `cost_rank` | int ≥ 1 | yes | Lower = cheaper; ties allowed (sort by lane id); core spaced 10, 20, … |
| `risks_if_wrong` | string ≤ 200 | yes | |
| `delivers_code` | bool | yes | `false` = no implement role allowed |
| `order` | int | yes | Display order in the proposal card |
| `budgets` | object | no | `orchestrator_tokens`, `brief_tokens`, `handoff_tokens`, `artifact_lines{kind: n}` (est_tokens = bytes / 4). Core defaults apply per missing key (FR-045) |

Layer precedence for the same `lane` id: project > pack > core. Two packages with the same id in one layer is an error.

## Role

A fixed enum: `requirements | design | planning | implement | review | test | security | infra | docs`.

## Agent definition (frontmatter)

| Field | Type | Req | Notes |
|---|---|---|---|
| `name` | string | yes | Equals file stem |
| `description` | string | yes | Existing |
| `roles` | Role[] | yes | `[]` allowed (`coordinator`, `stack-selector`) |
| `modules_index` | path | C+ | `.agents/agents/<agent>/modules/INDEX.md`, the agent's own module index |

Agent layout (C+, owner 2026-11-24): the definition stays the file `.agents/agents/<agent>.md`. Beside it is the tool-owned folder `.agents/agents/<agent>/` holding `skills/<skill>/` (`run_only` skills, catalog and user) and `modules/<module>/` plus `modules/INDEX.md`. All contents are real copies written by `apply`, with the hash of their source (catalog, or the project-layer folder `.agents/custom/skills/<skill>/` for a user skill). Ownership is recorded in `.agents/placement.lock.json` (below), never inside a copy. There is no shared run-time skill or module folder.

The layer is derived from the source path (`core/agents`, `packs/<p>/agents`, `.agents/agents` user-created per 012). It is not declared.

## `.agents/registry.json` (generated)

This file is distinct from `.agents/packs/registry.json`, the pack-signal catalog copied by `Apply.fs` L692-694.

| Field | Type | Notes |
|---|---|---|
| `generated_by`, `catalog_version`, `generated_at` | string | Provenance |
| `speckit_verified` | `{min,max}` | Copied from `speckit-tools/packages.yml` |
| `lanes[]` | `{lane, workflow, layer, path, when, cost_rank, risks_if_wrong, delivers_code, order}` | Resolved |
| `roles{role}` | `{agent, layer, path}` | Resolved. An unfulfilled role is absent |
| `agents[]` | `{name, layer, pack?, roles[], enabled, path}` | Every discovered agent (core, enabled packs, project), `roles: []` ones included; `enabled: false` = not in the manifest agent set or in `agents_disable`. Consumers read catalog agent names here instead of a literal list |
| `modules[]` | `{name, description, applies_to[], layer, path}` | From C. `path` is the catalog source; per-agent copies are checked by `verify`, not listed here |
| `skills[]` | `{name, layer (catalog \| vendored \| project), class, roles[] \| "*", path}` | From C. A user skill's binding comes from `.agents/custom/skills.yml`; `"*"` = all roles, including agents added later (FR-104) |
| `errors[]` | string | Ties, unknown roles, and uncovered roles (a role used by a resolved lane's step with no resolving agent). `verify` fails if non-empty |

## Step card (`_code_agent/{s}/runs/{key}/card.json`)

| Field | Writer | Notes |
|---|---|---|
| `key`, `step_id`, `run_id`, `session`, `workflow_id`, `role`, `command?`, `item?`, `inside_fan_out`, `task?`, `inputs[]?`, `outputs[]?`, `required_outputs[]?`, `modules[]?`, `retry_cap?` | step (stub) | Raw from step config and context |
| `work_kind?` | step / `step next` | `feature` \| `fix` \| `refactor` \| `docs`, from the task (E). `fix` adds a diagnose run |
| `map_slice?` | `step next` | Path of `runs/{key}/map_slice.md` (E) |
| `declared_files[]?`, `task_id?`, `work_kind?` | `step next` | From the step config in the persisted `workflow.yml` (`declared_files`, else the step input `files`; Q-B3) |
| `kind` | step / `step next` | `agent` \| `gate` |
| `skills[]`, `module_paths[]`, `module_index` | `step next` | Increment C. Placed `run_only` skill entry files of the dispatched agent (`.agents/agents/<agent>/skills/<name>/SKILL.md`, from the placement lock), the entry files of the step's `modules[]` (`.agents/agents/<agent>/modules/<name>/SKILL.md`), and the agent's own `modules/INDEX.md` (absent when the file does not exist). Every path MUST sit under `.agents/agents/<agent>/` and exist, else the card is refused (`card_refused`, reason `path_outside_agent_folder`, FR-102) |
| `agent`, `agent_layer`, `agent_path`, `brief_path`, `isolation`, `dispatch` | `step next` | Enrichment |
| `host` | `step next` | The lane host chosen for the run (see "Manifest keys"); recomputed when a dispatched card is reprinted |
| `isolation` | `step next` | `native-subagent` \| `headless-session` \| `none` (from the host adapter row) |
| `dispatch{host, isolation, status, prompt, subagent_type?, model?, argv[]?, cwd?}` | `step next` | `status` = `proven` \| `unverified`; `subagent_type` (and `model`) for a native subagent; `argv` and `cwd` for a headless session (run without a shell) |
| `iteration?` | `step next` | 1-based loop round, only when the step id carries one (`converge-loop:fix:1` is iteration 2) |
| `item_index?` | `step next` | Index of a fan-out child |
| `batch[]?` | `step next` | Task ids of the batch a test step covers (the agent step that follows a `fan-out`) |
| `findings_from?{step_id, key, handoff_path}` | `step next` | Resolved from the step's `findings_from` (a step id or a list in order of preference): the review handoff a `fix` step reads |
| `gate{message, options, verdict_input, show_file}` | `step next` | Gate cards only, read from the persisted run `workflow.yml` |

## Brief (`runs/{key}/brief.md`)

Markdown, generated by `step next`. It contains paths only and no document bodies. Sections are listed in [agent-step-and-cli](./contracts/agent-step-and-cli.md#brief).

## Handoff (`runs/{key}/handoff.json`)

| Field | Type | Req | Notes |
|---|---|---|---|
| `result` | `done \| failed \| blocked` | yes | |
| `summary` | string ≤ 800 chars | yes | |
| `artifacts[]` | repo-relative path | yes | Each must exist |
| `modules_loaded[]` | module name | yes | May be `[]` |
| `task_id?` | string | if card has one | Must match the card. In a fan-out, `[A-Za-z0-9._-]{1,64}` |
| `outputs{}` | scalars or lists | no, unless the step declares `required_outputs` | Flattened into the engine step output. Typed in D: `parallel_tasks` list of `{id, title (≤ 200, no control characters), files[]}` (non-empty `files`, inside the project), `touches_security` bool, `remaining` int ≥ 0. A missing required output is refused by `step done` |
| `evidence` | object | `fix` implement (E) | See below. Counts toward the 8 KB bound |
| `accepted` | bool | – | **Written only by `step done`**. The step completes only when `true` |

### `evidence` (E)

| Field | Type | Notes |
|---|---|---|
| `symptom` | string | |
| `reproduction` | string | (E2) How to see the symptom before the fix: a command or steps and what they print. Required for `fix` |
| `cause[]` | `{file, line, symbol?}` | Each file/line must exist; `symbol` is checked against the code map when one exists |
| `mechanism` | string | Why the cause produces the symptom |
| `ruled_out[]` | string | Alternatives considered and rejected |
| `blast_radius` | `{items[], found_by}` | `found_by` = `query` \| `structural` \| `map` \| `fallback` (`semantic` is refused: a lead, not evidence). Signature change or deletion requires `query` or `structural` (FR-061) |
| `test` | `{before_fail, after_pass, ref}` or `{none_reason}` | Required for a `fix` implement run (not for a diagnose run). E2 also reads `{name}` and a top-level `no_test_reason`; `alternatives_ruled_out` is read for `ruled_out`; `outputs.evidence` is read when there is no top-level block (spec 017 package) |
| `justifications[]` | `{signal, reason}` | One per shallow-fix signal found in the diff |

Reserved top-level names (engine reads them from step output, research finding 10): `integration`, `model`, `options`, `input`, plus `key`, `role`, `card_path`, `handoff_path`. The whole file is ≤ 8 KB.

## Run record (`runs/{key}/run.json`)

| Field | Notes |
|---|---|
| `key`, `session`, `engine_run_id`, `step_id`, `task_id?`, `role`, `agent`, `agent_layer`, `isolation`, `host` | Opened by `step next` |
| `state` | See below |
| `attempt`, `retry_cap` | `attempt` starts at 1 |
| `opened_at`, `dispatched_at?`, `closed_at?`, `stale_after_min` | UTC ISO |
| `result?`, `artifacts[]`, `modules_loaded[]`, `gate_outcome?`, `error?` | Filled by `step done` |
| `first_baseline?` | The dispatch baseline that `--retry` replaced, kept once: the start of the review of each repo (021 FR-014) |
| `repo?` | Id of the listed repo the card works in (021 FR-006), copied from the card by `step next`; absent without a repo table and for a card of no single repo |
| `code_intel{query: available \| unavailable, map: fresh \| stale \| none, degraded: bool}` | E (FR-063, SC-018) |
| `attempts[]{n, attempt, mark?, agent, host, chat?{host, id}, agent_chat?, dispatched_at, done_at?, done_chat?}` | Which chat did which attempt (020 FR-026), see [run-tracking](contracts/run-tracking.md) |
| `metrics{brief_est_tokens, modules[{id, est_tokens}], handoff_est_tokens, artifact_lines{path: n}, budget_status}` | Computed by `reins` (FR-044). `budget_status` = `ok` \| `warn` (>= 70%) \| `over` (>= 100%) |
| `tracker{type, id?, mirrored: bool, detail?}` | Mirror outcome |

### Run state machine

```text
opened ──step next──▶ dispatched ──step done (valid, result=done)──▶ closed
   │                     │  └─step done (invalid | result=failed|blocked, attempt<cap)──▶ rejected ──step next──▶ dispatched (attempt+1)
   │                     │  └─step done (attempt=cap)──▶ failed ──human: step next --retry <key>──▶ dispatched (attempt=1)
   │                     └─age > stale_after_min, no handoff (derived on read)──▶ stale ──step next re-issue──▶ dispatched
   │                                                                               └─step done: same arrows as dispatched (closed | rejected | failed)
   └─engine aborted (gate reject)──▶ aborted
```

A run whose step starts at `simple` follows the escalation counter instead of `retry_cap` (decision Q-B2): `escalate_after` refusals at `simple`, then the next card at `strong` (`run_escalated`), then after `strong_attempts` refusals at `strong` the run is `failed` with `stopped_for_human: true` (`human_stop`) and no further card is issued.

Terminal states are `closed`, `failed` (until a human retries) and `aborted`. `stale` is computed on read and is persisted the first time it is observed. A run is never deleted.

## Report (`_code_agent/{s}/report.md`)

Derived from run records and events by `reins runs <session> --report`. Non-authoritative: regenerable, never read back by `step next`/`step done`. Layout: flowchart, `xychart-beta`, one table (FR-048).

## Instruction module

The format is a skill directory, `<name>/SKILL.md` plus optional reference files.

| Frontmatter | Type | Req | Notes |
|---|---|---|---|
| `name` | string | yes | Equals dir name |
| `description` | string 20–200 chars | yes | One line |
| `applies_to` | Role[] ≥ 1 | yes | Marks the skill as a module |
| `disable-model-invocation` | bool | no | Ignored. A module is `run_only` and is installed only in agent folders, which no host scans |

The generated index is `.agents/agents/<agent>/modules/INDEX.md`, with a `## Modules` list, one line per module whose `applies_to` contains a role the agent serves: `- <name> — <description> — <path>`, with `<path>` under `.agents/agents/<agent>/modules/`; a `## Skills` list of the `run_only` skills placed for that agent (`- <name> — <path>`); and a line `Project instructions: .agents/instructions/INDEX.md` when that file exists. The description states the trigger, and the agent reads a module only when it matches.

## Skill declarations (increment C)

Three files of one format, merged into the registry `skills[]`:

| File | Layer | Notes |
|---|---|---|
| `core/skills.yml` | catalog (names also in `core/vendored.yml`: vendored) | Class and roles of every core skill |
| `packs/<p>/skills.yml` | catalog, enabled packs only | Same format |
| `.agents/custom/skills.yml` | project | Binding only; the skill folder is `.agents/custom/skills/<skill>/`. Written by `skills add`, `bind`, `remove` as one-line entries |

```yaml
version: 1
skills:
  - { name: openapi-contract, class: run_only, roles: [design, planning, implement], apply: true }
  - { name: azure-devops-cli, class: run_only, roles: [infra], apply: true, stable_scripts: true }
  - { name: checkpoint, class: user_command, roles: [], apply: true }
  - { name: lib, support: true, used_by: [xcode-build, xc-archive, xc-export] }   # no SKILL.md, no class
```

| Key | Type | Notes |
|---|---|---|
| `name` | string | Folder name |
| `class` | `run_only` \| `user_command` | Exactly one; none is an error unless `support: true` |
| `roles` | Role[] or `["*"]` | Required for `run_only`; a `user_command` skill declares none. `"*"` = every agent that wins a role, also agents added later |
| `apply` | bool, default true | `false`: `apply` never installs it |
| `stable_scripts` | bool, default false | Also places `scripts/` (and `catalog/` when present) at `.agents/scripts/<skill>/`, whichever agent wins a role |
| `support` | bool, default false | A folder without `SKILL.md` (e.g. a pack `lib/`) that skills of the same `skills.yml` read; see "Support folder" below |
| `used_by` | skill names, support folders only (required there) | The skills of the same `skills.yml` that read the folder; a name not declared in that file, or `used_by` on a plain skill, is an error |

**Support folder** (fix after T090, D3). A support folder follows the class of the skills in its `used_by`: when one of them is an applied `user_command` skill, the folder goes to the host skill directory `.agents/skills/<name>/` (its users reach it there by a fixed relative path, `../../lib`); it is copied into an agent folder only beside a `run_only` skill of the same pack that names it in `used_by` and is placed for that agent. When both kinds use it, it is in both places, and V16 allows that by its declared kind (`support: true`), not by name. A support folder in a host skill directory that no `user_command` skill uses is a V16 FAIL. `ios-native/lib` is read only by `xcode-build`, `xc-archive` and `xc-export` (`user_command`), so it is host-only.

A module is not listed here: its `SKILL.md` frontmatter carries `applies_to`, and it is always `run_only`. A module also declared in a `skills.yml` is an error. A catalog skill folder with a `SKILL.md` that is neither declared nor a readable module is an error, and `apply` installs only declared skills, so such a folder never reaches a host directory (fix after T090, D10).

## `.agents/placement.lock.json` (increment C)

Written by `apply` and `update`, read by `verify`, `skills list` and `step next`. One central file, so copies stay byte-equal to their source.

```json
{ "version": 1,
  "entries": [ { "agent": "developer", "kind": "skill", "name": "openapi-contract", "layer": "catalog",
                 "source": "core/skills/openapi-contract", "files": { "SKILL.md": "<sha256>", "scripts/validate-openapi.ps1": "<sha256>" } } ] }
```

`kind` is `skill` (`.agents/agents/<agent>/skills/<name>/`), `module` (`.agents/agents/<agent>/modules/<name>/`), `index` (`.agents/agents/<agent>/modules/INDEX.md`), `support` (a support folder beside the skills) or `script` (`agent` is empty; files at `.agents/scripts/<name>/`). `files` maps each file, relative to the item folder, to the sha256 of the source bytes. A file on disk under an agent folder that the lock does not list is hand-added: reported, never deleted or overwritten. A lock entry no longer expected is a tool-owned copy and is removed by `apply`.

## Overlay migration data and files (increment C)

- `core/migrations/pack-overlays.yml`: `overlays: [{pack, agent, module, sources[], sha256[]}]`, one entry per pack overlay that `apply` used to append to agent files, with the hash of every historical version (sha256, lowercase hex, of the overlay text with CRLF as LF and trimmed). It is data for `update`, never edited by the project.
- `core/migrations/history.yml` (fix after T090, D1, D2, D11): generated by `scripts/gen-history.ps1` from the git history of the catalog (read-only git, run before a release; the tool never calls git). Per name, the hashes of every committed version: `skills: {<name>: [tree hash]}` (folders `core/skills/<name>/`, `packs/<p>/skills/<name>/`), `agents: {<name>: [agent hash]}` (`core/agents/<name>.md`), `rules: {<file>: [file hash]}` (`core/rules/`, `packs/<p>/rules/`). File hash: sha256 of the bytes with CRLF as LF. Tree hash: sha256 of the lines `<rel>\t<file hash>\n`, one per file, sorted ordinally. Agent hash: sha256 of the text with CRLF as LF, BOM dropped, trimmed. A copy whose hash equals the current catalog source or a recorded version was made by the tool; any other copy is user edited. A missing file means only the current catalog counts (the safe side).
- `.agents/custom/migrated/<name>/` (D1): a user-edited copy of a `run_only` skill, module or host-less support folder that an install made before C left in `.agents/skills/` or a host skill directory. `update` moves it here (never deletes it), outside every host directory, with a WARN naming the path and `reins skills add`; the folder is the user's.
- `.agents/instructions/migrated-<pack>-<agent>.md`: the text of a removed `## <pack> overlay` section that matched no recorded version (user edited). Listed in `.agents/instructions/INDEX.md`.
- `.agents/scripts/<skill>/`: stable copy of `scripts/` (and `catalog/`) of a `stable_scripts` skill, currently `azure-devops-cli`, `openapi-contract`, `graphql-contract` and `grpc-contract` (their validators are run by `validate-design.ps1`). Scripts there find their data only beside themselves, so the path does not depend on which agent wins `infra`.

## Code map and map slice (E)

| Entity | Fields | Notes |
|---|---|---|
| Code map | `provider`, `commit`, `built_at`, `languages[]`, `symbols`, `references`, `module_deps` | Built by `reins map build`, one per listed repo (021 FR-015), stored under the project's agent state (path fixed by the spike). Never loaded whole |
| Map slice (`runs/{key}/map_slice.md`) | `commit`, `approximate: true`, `stale: bool`, `files[]`, `symbols[]`, `callers[]` | Generated by `step next`, ≤ brief budget (FR-059) |

### Provider layers (manifest `code_search`)

| Key | Type | Notes |
|---|---|---|
| `map`, `query`, `structural`, `fallback`, `semantic` | `{provider, languages[]}` | `fallback` always present. `semantic` optional (`codesearch` \| `mcp-codebase-search`, default none): leads only, never evidence. `primary` is kept as an alias of `query` |
| `shallow_signals` | path (data file) | Core default list, extendable by packs (FR-053) |

## Tool requirement, tool status, usage log (FR-066–FR-070, FR-074)

| Entity | Fields | Notes |
|---|---|---|
| Tool requirement (`core/tools.yml`, pack/project override) | `id`, `need{lane/role: required \| optional}`, `platforms[]`, `probe`, `fix{os: command}`, `version_range?` | Data only; `verify` flags a `required` tool with no build for a supported OS |
| Tool status (`.agents/tools.status.json`) | `checked_at`, `commit`, `os`, `tools[{id, need, status, version?, probe?, fix?}]` | `status` = `ok` \| `not_installed` \| `not_available_on_os` \| `version_out_of_range` \| `probe_failed`; freshness window is data |
| Usage log (`runs/{key}/usage.jsonl`) | `{at, tool, layer?, ok, ambiguous?}` per tool call | Written by the post-tool hook for subagent calls only; `ambiguous: true` when it went to several dispatched runs; absent on hosts without hooks, so claims become `unverified` |

## Wrong-workspace guard (FR-097–FR-101, T054)

| Entity | Fields | Notes |
|---|---|---|
| Workspace card (computed, not stored) | `name`, `root`, `repo` (owner/name of origin), `id`, `packs[]`, `sessions[{id, tickets[]}]` | `id` = first 16 hex of sha256(normalised root + "\n" + origin URL); tickets from `state.json` `linked_req`/`active_task` and run `task_id`; text ≤ 600 chars |
| Notice (`.agents/workspace.notice.json`) | `at`, `hits[{kind: repo \| path \| ticket \| session, token, why}]` | Present = pending: `pre-edit` blocks, `step next` exits 1 |
| Confirmed tokens (`.agents/workspace.confirmed.json`) | `tokens[]`, `updated_at` | A confirmed token does not raise a notice again |

Agent cards gain `workspace_id`. Events gain `workspace_confirmed {hits[], reason?, notice_at}` (agent `human`), written to every open session.

`run.json` gains `degraded: bool`, `degraded_tools[]`, `overrides[{tool, reason}]`, `usage_verified: true | unverified` (only for a card with `work_kind`), `dispatch_baseline{head, status[], declared_on_disk[]?}` (`declared_on_disk`: where declared files that go through a link led at dispatch; absent without one) or `{skipped}` (FR-095, only with `declared_files`; with a repo table, 021, also `dirty{path: mark}`, `unborn` when there was no commit, and `repos{<path>: {id, head, status[], dirty, unborn}}`), `files_check: checked | skipped` and `files_check_reason?`. Events gain `check_overridden {key, tool, reason}`.

## Tiers and escalation (FR-088–FR-091, decisions Q-B1, Q-B2, Q-B5)

`run.json` gains `tier` and `start_tier` (`simple` | `strong`; a record without them reads as `strong`), `model?`, `refusals` (consecutive refusals of this step key, 0 after an accepted handoff), `escalations[{at, from, to, refusals}]` and `stopped_for_human: bool`. Events gain `run_escalated {step, from, to, refusals}` and `human_stop {step, reason}`. A human retry of a `failed` run resets `refusals`, `tier` (back to `start_tier`) and `stopped_for_human`.

## `step next` result (D)

Besides the cards, the result carries `held[]` when a fan-out batch has overlapping declared files: `{key, task_id, held: true, held_by, held_by_key, files[2]}`. A held card has no run record and no brief; the first `step next` after the blocking run closes offers it.

## Manifest keys (`orchestration`, D)

| Key | Type | Notes |
|---|---|---|
| `orchestration.lane_host` | string | Forces the lane host. Must be one of `hosts` and not unsupported; else `step next` refuses and `verify` WARNs. Unset: the first proven host in manifest order, else the first unverified one |
| `orchestration.hosts.<host>.extra_args` | string[] | Opt-in arguments appended verbatim to the argv of a headless host (`copilot`, `gemini`, `opencode`). The only way to add an approval-bypass flag; `verify` WARNs on each such flag |
| `orchestration.dispatch` | removed | Gone since D (agent steps always). An existing key is ignored; `verify` prints one INFO |

## Events (`events.jsonl`, existing typed envelope `{at, type, agent?, payload}`, `Checkpoint.fs` L203-211)

| `type` | `payload` |
|---|---|
| `role_resolved` | `{key, role, agent, layer}` |
| `run_opened` | `{key, step_id, task_id?, role, agent, isolation}` |
| `run_dispatched` | `{key, attempt, host}` |
| `handoff_rejected` | `{key, attempt, reasons[]}` |
| `run_closed` | `{key, result, artifacts[], modules_loaded[]}` |
| `run_failed` | `{key, attempt, error}` |
| `run_stale` | `{key, age_min}` |
| `step_skipped` | `{key, step_id, step_type, engine_run_id, if_id, condition, condition_result, reason}` (source: `if` records `output.condition_result` in `state.json`; proven by spike d) |
| `batch_serialized` | `{key, task_id, held_by, held_by_key, tasks[2], files[2]}` |
| `batch_test_failed` | `{key, attempt, batch[], reason}` |
| `gate_rejected` | `{key, gate_id, verdict}` (agent `human`) |
| `run_aborted` | `{engine_run_id, error, key?}` |
| `handoff_set_aside` | `{key, path, reason}` |
| `budget_warning` | `{key?, budget, actual, limit, pct}` (status `warn`, or artifact over its line budget) |
| `budget_exceeded` | `{key?, budget, actual, limit, action}` (`action` = `handoff_refused` \| `checkpoint_required`) |
| `evidence_refused` | `{key, attempt, reasons[]}` (reasons: `missing_field`, `bad_citation`, `unknown_symbol`, `shallow_signal:<id>`) (E) |
| `map_stale` | `{key, map_commit, head}` (E) |
| `engine_resumed` | `{engine_run_id, status, pending: int}` |
| `tracker_mirror` | `{key, tracker, task_id, status, ok}` |

Existing `lane`, `gate`, `phase` and `agent_switch` types are unchanged.
