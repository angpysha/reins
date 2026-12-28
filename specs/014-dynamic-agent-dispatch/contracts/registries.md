# Contract: Lane and Role Registries, Verify Checks

Fields: [data-model.md](../data-model.md#lane-package). Producer: `reins apply|update` (`Lanes.fs`, `Roles.fs`). Consumers: `lanes`, `step next`, `verify`.

## Lane package

```yaml
# core/workflows/pipeline-micro/lane.yml
lane: micro
workflow: pipeline-micro
when: "One-file or trivial chore; no design or plan needed"
cost_rank: 20
risks_if_wrong: "Hidden design impact ships without a plan or tester pass"
delivers_code: true
feature_owner: true        # optional, default false (spec 017 FR-022): the lane has a feature owner; core/feature-owner.yml says which catalog lanes must have one
order: 20
review_rounds: 3            # optional, from 1, default 3 (spec 022 FR-014): rounds of one run that may end with changes given file by file
budgets:                      # optional; est_tokens = bytes / 4; missing keys take core defaults (FR-045)
  orchestrator_tokens: 30000
  brief_tokens: 1500
  handoff_tokens: 1200        # hard cap stays 8 KB (agent-step-and-cli)
  artifact_lines: { spec: 120, plan: 200, tasks: 150, code: 400 }   # illustrative; tuned in D
```

```yaml
# core/workflows/pipeline-micro/workflow.yml (as built in D; `workflow.agent.yml` no longer exists)
inputs:
  session: { type: string, required: true }
  spec:    { type: string, required: true }
  spec_verdict: { type: string, enum: ["", approve, reject], default: "" }
  impl_verdict: { type: string, enum: ["", approve, reject], default: "" }
steps:
  - { id: specify, type: agent, role: requirements, command: speckit.specify }
  - { id: review-spec, type: gate, message: "Approve minimal spec before implement.", options: [approve, reject], on_reject: abort, verdict_input: spec_verdict }
  - { id: implement, type: agent, role: implement, command: speckit.implement, retry_cap: 2 }
  - { id: review-impl, type: gate, message: "Approve micro implementation before verify and closeout.", options: [approve, reject], on_reject: abort, verdict_input: impl_verdict }
  - { id: verify, type: shell, run: "pwsh -NoProfile -File .agents/scripts/verify-pipeline.ps1 ." }   # before closeout: a failing verify stops the run before anything is published
  - { id: closeout, type: agent, role: infra, retry_cap: 2 }
```
(A `specify-ready` shell step, `tools-check.ps1 -Lane <lane>`, comes first in every lane. The snippet leaves it out.)

Control-flow shapes (D11), used in short, fast and full:

```yaml
  - id: impl-fan
    type: fan-out
    items: "{{ steps.tasks.output.parallel_tasks }}"   # list from planning handoff (proven by the D spike and by T099)
    max_concurrency: 3
    step: { id: impl, type: agent, role: implement, command: speckit.implement }
  # as built: `converge` (agent) runs first, then a `while` loop; no agent step inside an `if` inside the loop
  - id: converge-loop
    type: while
    max_iterations: 3
    condition: "{{ steps.reconverge.output.remaining | default(steps.converge.output.remaining) }}"
    steps:
      - { id: fix, type: agent, role: implement, command: speckit.implement, findings_from: [reconverge, converge] }
      - { id: reconverge, type: agent, role: review, command: speckit.converge, required_outputs: [remaining] }
  - id: converge-escalation                              # human sees it only when findings remain at the cap
    type: if
    condition: "{{ steps.reconverge.output.remaining | default(steps.converge.output.remaining) }}"
    then: [ { id: review-converge, type: gate, message: "…", options: [approve, reject], on_reject: abort, verdict_input: converge_verdict } ]
  - id: security-check
    type: if
    condition: "{{ steps.tasks.output.touches_security | default(true) }}"   # fail closed; `tasks` declares required_outputs
    then:
      - { id: security, type: agent, role: security }
      - { id: review-security, type: gate, message: "Approve security review.", options: [approve, reject], on_reject: abort, verdict_input: security_verdict }
```

### Rules

- Discovery MUST scan `<catalog>/core/workflows/*/`, `<catalog>/packs/<enabled>/workflows/*/` and `<project>/.agents/workflows/*/`. A directory is a lane package only if it contains both `workflow.yml` and `lane.yml`.
- Same `lane` id: project > pack > core. Two packages with one id in the same layer MUST fail `verify`.
- No source file, script, agent or skill MAY contain a literal list of lane ids. The help text MUST read ids from the registry.
- Agent-executed steps MUST be `type: agent` with exactly one `role` from the vocabulary. `command:` MAY name the `/speckit.*` command the agent runs. The engine MUST NOT dispatch `/speckit.*` itself (D4, no double dispatch).
- Step ids MUST match `^[a-z0-9][a-z0-9-]*$` (no `_` and no `:`), so the run-key mapping is injective.
- Bodies of `if`, `do-while` and `fan-out` MUST contain only `agent`, nested control flow and, outside `fan-out` and loops, `gate`. `shell` and `command` there MUST fail `verify` (FR-039).
- Security MUST be an `if` on an earlier agent handoff output, never a human-set input.
- The security condition MUST fail closed: `| default(true)`, and the producing step declares `required_outputs: [touches_security]` so `step done` rejects a handoff without it. Constitution "Security-reviewer phase MUST run".
- Converge MUST be a loop (`while` as built; `do-while` has the same id grammar) with `max_iterations`, followed by an escalation gate that only a still-failing review reaches. Parallel implement MUST be a `fan-out` with `max_concurrency > 1`.
- A step with a role MUST be `type: agent`; the legacy `command` step type is gone (V9).
- Human checkpoints MUST stay `gate` steps.

### Lane invariants (I1-I4, second fix round of D)

One shared check (`Verify.laneProblems`, IO wrapper `Verify.installedLaneCheck`) is used by `verify` (catalog lanes, catalog lanes composed with overlays, installed lanes with installed overlays, project lane packages), by `apply` (a lane package or pack overlay that fails is not installed; apply exits 1) and by `step next` (no new run or restart; a run in progress keeps its snapshot). All of them are V9 FAILs.

- **I1** The installed `.specify/workflows/<wf>/workflow.yml` of a catalog lane (core or an enabled pack) equals the catalog source after line-ending normalisation; else "installed lane <id> differs from the catalog; run `reins update`". `apply`/`update` restore it. A lane is changed with an overlay or a project lane package.
- **I2** Overlays (pack and installed) are composed as the engine does (winning edit per anchor in merge order `(-priority, id)`; a winning `remove` drops the anchor's inserts; `insert_after` groups in reverse order; anchor conflicts refused) and the result is compared with the base lane: every base `gate` is present with the same id, type, options, `on_reject`, `verdict_input` and container chain (enclosing step ids, conditions and branch); the composed final gate is the base final gate; an overlay inserts (or brings by `replace`) only `agent` and `gate` steps; it removes or replaces only base `agent` steps. Overlay discovery matches the engine: folders of `.specify/workflows/overlays/` are matched to a lane workflow ignoring case, and a folder that differs in case, a folder that names no installed workflow, a file outside a workflow folder, an upper-case `.YML`, a linked file or folder, a duplicate id, an overlay the engine would refuse (`enabled` not a YAML boolean, an edit with two operations, ...) is a FAIL naming the file. `enabled: false` (YAML 1.1 boolean) is skipped as the engine does; `priority` follows the engine's `normalize_priority`.
- **I3** A lane that delivers code has a final gate: its last top-level `type: gate` step (not inside `if`, loop or fan-out), whose `on_reject` is not `skip`. No step with role `implement` or command `speckit.implement` comes after it at any depth, no role `infra` step before it at any depth, and after it only `infra` agent steps and `shell` steps. It has at least one `implement` step. In every lane: a step with a role is `type: agent` with the role spelled exactly as in the vocabulary, an agent step has a role, `command: speckit.implement` needs role `implement`, a `delivers_code: false` lane has neither, and gates pass the engine's own validation (options a non-empty list of strings; `on_reject` abort, skip or retry; a reject choice with abort or retry). The five catalog lanes pass (unit test).
- **D3 (third fix round of D): one YAML subset, so tool and engine cannot disagree.** Overlay files (pack and installed) and lane package files (core, pack, project; and the installed lane copies) are refused (V9 FAIL; `apply` does not install a failing package or pack overlay; `step next` starts no run) when they hold a BOM, a tab in indentation, more than one YAML document, an anchor, alias or merge key (`&`, `*`, `<<`), an explicit tag, a duplicate key or a non-scalar key; the message names the file and line/column (`LaneOverlays.yamlSubsetProblems`). An overlay `priority`, when present, is a plain decimal integer from 1 (`^[1-9][0-9]{0,8}$`, unquoted): `010`, `0x10`, `0b1`, `1:30`, `1_0`, `+5`, `"5"`, `0`, `1.5` are FAILs (PyYAML's YAML 1.1 resolver would read another number). Every edit of every enabled overlay is also checked on its own (the base lane with only that edit): its step is `agent` or `gate` and passes the role/command rules in its own position, so an edit that loses the tool's composition is checked too. Gates of every lane follow the verdict-input rules (agent-step-and-cli.md "Run lock and gate ledger"). A `delivers_code: false` lane has no `role: infra` step. The engine's run copy itself is checked by the run lock (D2), not by this subset (`safe_dump` may emit anchors).
- **I4** A project lane package `.agents/workflows/<id>/` may override a catalog lane id (INFO names the override) and passes I3 like any lane. A pack lane package with the id of a core lane overrides it the same way: INFO `pack lane package packs/<p>/workflows/<id>/workflow.yml overrides the core lane '<lane>'`, and the same checks as a project package (Q8). The INFO is printed only when the package passes; a failing package shows only its FAILs (Q14). A project lane package deleted since the last `apply` (registry.json listed it as layer `project`) has its copy under `.specify/workflows/` removed by the next `apply` (a catalog lane of that id is then installed clean); a lane copy (folder with `lane.yml`) that is no resolved lane and that the tool cannot attribute is a WARN.
- **Messages (Q14).** A FAIL caused by a project file names its project-relative path and the remedy that works: an overlay under `.specify/workflows/overlays/` → "edit or delete that file; update keeps it"; a project lane package → `.agents/workflows/<id>/workflow.yml` and "edit or delete it, then run reins apply"; a hand-edited catalog lane copy → `reins update`. A parse error carries line and column. An installed `lane.yml` that differs from its source is a WARN naming the ignored file (the tool reads the source package) and that `update` restores it (Q16).
- Packs extend lanes only via `packs/<p>/workflows/overlays/<workflow-id>/<p>-<name>.yml` (Spec Kit overlay schema, research E6): the overlay `id` MUST start with `<p>-` (the engine has one overlay tier, so the id is what attributes the step to the pack in `specify workflow resolve`) and `extends` MUST equal the folder name. `apply` copies the file to `.specify/workflows/overlays/<workflow-id>/`; lane discovery ignores that folder. They MUST NOT edit base packages. An edited overlay of a disabled pack is a WARN (E15).
- The `delivers_code: false` lane (spike) MUST NOT contain a `role: implement` step.

## Role registry

| Role | Core agent (FR-009, from `coordinator.md` L162-169 and playbook L324-332) | Lane steps today |
|---|---|---|
| requirements | ba-analyst | specify, clarify |
| design | architect | plan, checklist |
| planning | team-lead | tasks, analyze |
| implement | developer | implement |
| review | team-lead | converge, reconverge |
| test | tester | `test` (short, fast, full), after the implement batch |
| security | security-reviewer | `security` (full; inside `security-check`, followed by gate `review-security`) |
| infra | devops | `closeout` (every code lane, after the last gate; module `closeout-pr`) |
| docs | tech-writer | `docs` (full) |
| owner | feature-owner (spec 017 FR-010, FR-023) | none yet (assessments at gates, a later slice) |

`coordinator` and `stack-selector` declare `roles: []`.

```json
{ "generated_by": "reins 0.11.0", "catalog_version": "0.11.0",
  "speckit_verified": { "min": "0.16.4", "max": "0.16.4" },
  "lanes": [ { "lane": "micro", "workflow": "pipeline-micro", "layer": "core", "path": ".specify/workflows/pipeline-micro", "cost_rank": 20, "order": 20, "delivers_code": true, "when": "…", "risks_if_wrong": "…" } ],
  "roles": { "implement": { "agent": "flutter-dev", "layer": "project", "path": ".agents/agents/flutter-dev.md" } },
  "agents": [ { "name": "coordinator", "layer": "core", "roles": [], "enabled": true, "path": ".agents/agents/coordinator.md" } ],
  "skills": [ { "name": "openapi-contract", "layer": "catalog", "class": "run_only", "roles": ["design", "planning", "implement"], "path": "core/skills/openapi-contract" } ],
  "modules": [ { "name": "implement-steps", "description": "…", "applies_to": ["implement"], "layer": "catalog", "path": "core/skills/implement-steps" } ],
  "errors": [] }
```

`agents[]` lists every discovered agent, `roles: []` and disabled ones included (`enabled: false`). Scripts and skills (e.g. agent-reconcile) read catalog agent names from it instead of a literal list.

`skills[]` lists every skill that is not a module: `class` is `run_only`, `user_command` or `support` (a folder without `SKILL.md` copied beside placed skills), `roles` is a list or `"*"` (a `user_command` skill has `[]`), `layer` is `catalog`, `vendored` or `project`, `path` is the source folder. `modules[]` lists modules with `description`, `applies_to[]`, `layer` and the catalog source `path`.

### Rules

- Resolution MUST be deterministic: project > pack > core. Agents listed in manifest `agents_disable` MUST be excluded before resolution.
- A tie within one layer MUST be written to `errors[]` and fail `verify`, naming the role and both agents.
- `registry.json` MUST be written only by `apply`/`update`. Hand edits are overwritten.
- `Recommend.coreAgents` (L10-20) MUST be replaced by a scan of `core/agents/*.md`.

## Verify checks

| # | Check | Inc | Severity |
|---|---|---|---|
| V1 | Every lane package has all `lane.yml` fields; `workflow` matches the id | A | fail (names package and field) |
| V2 | No duplicate lane id within one layer (`cost_rank`/`order` may tie; ties sort by lane id; core uses 10, 20, 30…) | A | fail |
| V3 | Every agent has a `roles` key; every role is in the vocabulary. A project agent (`.agents/agents/<x>.md`, not a catalog name) without `roles:` is treated as `roles: []` with one WARN naming the file and the fix (R9) | A | fail (catalog agents), warn (project agent without `roles:`) |
| V4 | No same-layer role tie (`registry.errors`) | A | fail |
| V5 | Every lane step role is fulfilled by an enabled agent | A | fail (names lane, step, role) |
| V6 | `specify --version` inside `speckit_verified` | A | warn |
| V7 | No literal lane-id list in `.agents/` scripts, agents, skills (pattern from registry ids; `.agents/custom/` is ignored, E3) | A, FAIL since D | fail |
| V8 | `.specify/workflows/steps/agent/` present and hash equals the catalog copy | B | fail if any lane uses `type: agent` |
| V9 | Control-flow bodies contain only repeat-safe steps; step-id grammar. Since D also: every lane has an agent step; a step with a role is `type: agent` and a `command` step is refused; a lane that still ships `workflow.agent.yml` fails; the lane invariants I1-I4 ("Lane invariants" above). Run on (a) the catalog lanes, (b) the lanes composed with pack overlays and project overlays (`.specify/workflows/overlays/`), where a pack overlay id starts with `<pack>-`, extends a resolved lane, uses roles an enabled agent serves and adds no `implement` to a `delivers_code: false` lane, and (c) the installed lanes in `.specify/workflows/` with their installed overlays (E17) | B, D | fail |
| V10 | Modules. Frontmatter: one-line description of 20 to 200 chars, `applies_to` with at least one known role, `name` equals the folder. Each agent's `modules/INDEX.md` exists and lists exactly the modules it declares. Placement (compared with `.agents/placement.lock.json`): a copy missing, a copy whose bytes differ from the catalog source, a tool-placed copy the agent no longer declares, all FAIL; a module in a folder of an agent that does not declare it, in a host skill directory, or in a shared folder (`.agents/modules/`, `.agents/scripts/`), FAIL (FR-087). A module whose `applies_to` names an unknown role is a `module:` error (names module and role) | C | fail (names folder, file and the fix command; nothing is deleted) |
| V11 | No `## <pack> overlay` section in any `.agents/agents/*.md` or host agent file (`.claude/agents/`, `.cursor/agents/`, `.windsurf/agents/`; a link to the `.agents/` file counts once) (overlays are modules since C; `apply` and `update` migrate them, also in host copies) | C | fail (names file and line) |
| V12 | `docs/reference/pipeline-flows.md` §1 (lane catalog) and §5 (phase flow) equal what `reins lanes --doc` generates from the lane packages; regenerate with `lanes --doc --write`. Skipped in an installed project (the file is not installed) | D | fail |
| V14 | `lane.yml` `budgets` keys are known and values positive ints | A | fail |
| V15 | Static footprint report: kernel, each agent definition, each lane package, each module index (lines, est_tokens). Caps from `core/footprint.yml` (new file) | A | fail if kernel or an agent definition exceeds its cap; others report only |
| V16 | Skill placement and class. Every skill has exactly one class (`run_only` or `user_command`); a `run_only` skill has roles known to the vocabulary, a `user_command` skill has none; no duplicate name; a module is never `user_command`. A `run_only` skill is placed only in the folders of the agents serving its roles (missing, differing, stale copy: FAIL); a `run_only` skill in a host skill directory, a skill copy in `.agents/modules/` or `.agents/scripts/` (other than `lib/` and the lock's stable script folders), or one skill in both a host directory and an agent folder: FAIL (a support folder may be in both, by its declared kind; one in a host directory that no `user_command` skill uses: FAIL); a link inside an agent folder: FAIL; other content in `.agents/modules/` or `.agents/scripts/` the lock does not list: WARN; a file in an agent folder that is not in the lock (hand-added): FAIL, kept, names `reins skills add`. A skill folder in a host skill directory that no `skills.yml` declares (hand-dropped, FR-106): WARN, names `skills add`; a catalog skill name of a pack that is not enabled or of a recorded version (`core/migrations/history.yml`) is not called hand-dropped: WARN, names `reins update`. A `user_command` project skill whose `SKILL.md` has `applies_to`: FAIL. A bound project skill whose source folder is missing: WARN, names `skills remove`. `user_command` skill without `disable-model-invocation: true` when `claude` is a host: FAIL (vendored and listed in `marker_exempt`: WARN). No `.agents/placement.lock.json` (before the first `apply` of C): the placement check is skipped with one WARN, the class and host-directory checks still run | C | fail, except the WARNs named |
| V17 | Always-loaded text (whole `.agents/rules/*.mdc` files with `alwaysApply: true`, plus the `description` of each `.agents/skills/*/SKILL.md`) is within `always_loaded.cap_bytes` and the recorded baseline of `core/footprint.yml` (SC-024). No cap in the file: skipped with a WARN | C | fail over the cap or the baseline |
| V18 | Vendored skills (`core/vendored.yml`): every listed file in the catalog and in each installed copy has the recorded hash, the licence file is present, a pin older than `max_pin_age_days` or a failed status check is a WARN. Offline: reads the status cache `skills outdated` writes, never the network. No manifest: skipped with a WARN | C | fail on a hash or licence mismatch, warn on pin age |

Other findings of `reins verify` that are not numbered checks (the names `core/enforcement.yml` may use as `verify:<id>`: V1-V12, V14-V18, `tier`, `tools`, `hosts`):

| Check | Severity | What |
|---|---|---|
| `hosts` | never FAIL (WARN) | A WARN for each `unverified` host in the manifest; WARN when no manifest host has a lane adapter or `orchestration.lane_host` is invalid; WARN for each approval-bypass flag in `orchestration.hosts.<host>.extra_args` (named with its value), and a separate "review it" WARN for value-dependent flags such as `--approval-mode` (E11). One INFO when an old manifest still has `orchestration.dispatch` (ignored) |
| FR-065 / SC-021 enforcement | fail | `core/enforcement.yml`: each rule needs `enforcement: full\|partial\|instruction`; `partial` needs a `gap:` line saying what is not covered; `full` and `partial` need an enforcement point that names an implemented check or a command/hook. `verify` prints each rule with its value and a summary (count per value, every rule that is not `full` with its gap) |

The micro lane order is `review-impl`, `verify`, `closeout`, and its gate message ends "…before verify and closeout." (E7).

`scripts/verify-pipeline.ps1` reads `.agents/registry.json` for V1–V7 and stops hardcoding (L280). Checks needing YAML parsing run in `reins verify` before the script.

## Path safety (fixes after T090 retests 1 and 2)

- **One rule for every write.** The tool never creates, overwrites, appends, moves or deletes a file, and never creates or deletes a folder, whose canonical path (every link followed on every segment) is outside the project root of the command. Every such operation in `src/Agentic.Tool` goes through `PathSafety.fs` (`SafeFile`, `SafeDir`, `deleteTree`, `copyTree`, `withRoot`); a violation writes nothing and stops the command with exit 1 and one line: `refused to <op> <path>: it resolves to <real>, outside the project <root>; nothing was written. Replace the link on that path with a real file or folder inside the project, then run the command again`. The project root is set once per command (`--target`, else the project above the current folder; for a hook, the project of the payload `cwd`). This covers run state under `_code_agent/` (step next/done, runs, workspace, hooks, journal, budget, lock, checkpoint), `pipeline.manifest.json`, `AGENTS.md`, `CLAUDE.md`, every status and cache file, Settings backup/restore/hooks, the scaffold, the registry and the report.
- **Exceptions (explicit):** the per-user state directory (`Registry.fs`: `workspace-registry.json` under `AGENTIC_PIPELINE_HOME`, `XDG_CONFIG_HOME` or `~/.agentic-pipeline`); `skills update` writes the catalog checkout, guarded with the catalog as root; the temporary clone of `skills outdated` is deleted guarded with the temp folder as root.
- **Structural:** `WriteScanTests` fails when any F# source other than `PathSafety.fs` (allow-list: `Registry.fs`) calls `File.Write*`, `File.Append*`, `File.Copy`, `File.Move`, `File.Delete`, `File.Create*`, `Directory.CreateDirectory`, `Directory.Delete`, `Directory.Move`, `FileStream` or `StreamWriter`, and when any pwsh script `apply` installs (`sync-to-host`, `verify-pipeline`, `dashboard`, `session-ui`, `tools-check`, every `lib/*.ps1`) uses `Set-Content`, `Out-File`, `Add-Content`, `Copy-Item`, `Move-Item`, `Remove-Item`, `New-Item` or a .NET write call outside `scripts/lib/SafeIO.ps1` (allow-list: none).
- **Host links (R15).** The sync never creates a host link whose source resolves outside the project (WARN, skipped), and `verify` FAILs (V16) a host link of the sync's shape (`.<host>/<kind>/<name> -> …/.agents/<kind>/<name>`) that resolves outside the project. A whole kind-folder link the user made (`.claude/agents -> <elsewhere>`) is kept and never followed: WARN, nothing is projected into it. Declared files and artifacts of handoffs are resolved through the file system as well (agent-step-and-cli.md, R4).
- **Links.** A link the tool manages is repaired: a host folder (`.claude`), its kind folders (`.claude/skills|agents|rules`) and their entries whose name the tool installs (project `.agents/<kind>` entry or catalog name) or whose target follows the old sync pattern `<path>/.agents/<kind>[/<name>]`. Such a link that resolves outside the project, loops or points into itself is deleted (the link only), with a WARN; a folder link becomes an empty real folder. Every other link is left exactly as it is: a user's link in a host folder (`.claude/skills/my-shared -> /somewhere/skill`) is kept, never followed, never written through, and `verify` shows one WARN "user link …, not managed by the tool". A file or state-folder link (`pipeline.manifest.json`, `AGENTS.md`, `CLAUDE.md`, `_code_agent`, `_code_agent/<session>`, `.agents/*` status files, `.agents/.backup`) is refused, not repaired: no write, the refusal names it. `_code_agent` on shared storage is not supported in this increment (open question for the owner).
- Recursive deletes and copies never traverse a link (symlink, junction, any reparse point); a link is deleted as a link. Links are made only by the pwsh sync, between real paths; a link whose target is itself or inside itself is refused.
- **Order.** Validation first: a skill metadata error stops `apply` before any change. Host folders change only when the host sync can run now (pwsh on PATH and `sync-to-host.ps1 -Check` passes); otherwise they are left as they are, with a WARN, and `verify` says it fails until pwsh is installed. A sync that fails afterwards prints the host state and `reins sync --target <dir>`.
- D14: a whole-folder link of a host that is not installed is removed only when it resolves exactly to this project's `.agents/<kind>`.
- **Per-user run state (D1/D2).** The run lock and gate ledger are written by `Registry.writeUserState` only under `<state>/runs/` (temp file + move), refusing a link on any segment under it; the journal of the tool's own writes (`toolwrites.jsonl`, P1) by `Registry.appendUserState` (one-line appends, same checks); nothing else of the tool writes outside the project. `PathSafety` tells an observer (`Protected.observe`, installed by `Program.main`) about every path it wrote, moved or deleted, before and after the operation; the observer only journals.
- **`.gitignore` (U6, fifth fix round of D).** `apply`/`update` add, add-only and idempotent, `.specify/workflows/runs/` and `.claude/settings.local.json` to the project's `.gitignore` when git does not ignore them yet (a line already there, another pattern, or the user's global ignore: nothing is added); the user's lines are kept as they are. So `git clean -fd`/`git stash -u` keep the engine run state, and closeout's `git add -A` never commits it. Tests use an AsyncLocal state directory (`Registry.withStateDirectory`), never the real one.
- **Scripts (Q12).** `sync-to-host.ps1` and `verify-pipeline.ps1` dot-source `lib/PipelineScripts.ps1` under `$ErrorActionPreference = 'Stop'` and check that the functions they use exist; a library that is missing or does not parse stops the script with `FAIL cannot load …` and exit 3, which `reins sync`/`verify`/`apply` report as FAIL (never "OK sync complete" or "PASS"). A unit test parses every shipped `.ps1` with the PowerShell parser (skipped with a message when pwsh is missing).
- **Not covered:** writes made by external processes the tool starts (`specify`, `git`, the code-search installers, pwsh skill scripts under `core/skills/*/scripts` and `packs/*/skills/*/scripts`, which run in agent and gate context and are not scanned); a link created after the start of a command and before a later write (the guard resolves at each write, so such a write is still refused).

## Supersedes

- `specs/009-pipeline-flow-refresh/contracts/lane-workflow-packages.md`: "Package ids" table → discovery; "only `command`/`gate`/fixed `shell` in v1" → lifted (spec A5). Safety rules 1–2 kept, rule 3 restated above. "Driver" → [agent-step-and-cli](./agent-step-and-cli.md).
- `specs/009-pipeline-flow-refresh/contracts/session-workflow-twin.md`: "Mapping" table → `registry.lanes[].workflow`. Rules 1–5 kept.
- `specs/005-stable-flow-observability/contracts/lane-proposal-card.md`: `recommended` enum and the "Reply with one of" line → built from `registry.lanes` ordered by `order`. Rules 1–4 kept.
