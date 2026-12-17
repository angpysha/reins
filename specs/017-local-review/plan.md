# Implementation Plan: Local Review and Feature Owner

**Spec**: [spec.md](./spec.md) | **Date**: 2026-12-16 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (FR-045, FR-052, FR-054, FR-088, gates, run records, `step next`/`step done`), [016](../016-session-memory/spec.md) (entries, `recall`, prior-work verdicts), [007](../007-basic-session-ui/spec.md) (triage UI, later)

## Summary

Two independent judges are added to a lane. The **feature reviewer** works in its own session on a review package (diff, task, evidence, test results), writes structured findings, and ends with a verdict file; the human triages findings, accepted ones become fix tasks, rejected ones become memory entries, and the lane's review gate resumes only on the verdict file plus the human's answer. The **feature owner** is a separate agent (`feature-owner`, role `owner`, tier `strong`) that keeps `dossier.md` in the feature directory, must pass a tool-computed knowledge check before it may assess, and writes an assessment at each human gate in `short`, `fast` and `full`. The tool refuses any assessment or verdict written by the run that produced the assessed artifact. The human decides at every gate; agents only recommend (FR-018). Delivery is seven increments (A–G). The feature-owner slice (A) is being built by another session and is not on `main`.

## Technical Context

**Language/Version**: F# / .NET in `src/Agentic.Tool`, Markdown/YAML catalog content, as in 014 and 016.

**Primary Dependencies**: `Steps.fs` (cards, gates, `step done` refusals, declared files, FR-095), `RunState.fs` and `Runs.fs` (run records and events), `HandoffRules.fs`, `Roles.fs` and `core/roles.yml` (roles, tiers), `Lanes.fs` and `lane.yml`, `Verify.fs`, `Report.fs`, gate attestation (`GateAttest`, tests in `GateAttestTests.fs`), 016 `recall` and entry store, `br` (011) for fix tasks. Git for the diff.

**Storage**: Feature directory: `specs/<feature>/dossier.md` (committed, FR-024). Run records (`_code_agent/{session}/runs/{key}/`): the review package and findings, the verdict file, and owner assessments per gate (FR-024); exact subpaths are proposals (Q-R12). Triage state and threads sit with the review, in the same session directory. Rejected findings go to 016 entries (machine-local, 016 FR-034).

**Testing**: xUnit in `tests/Agentic.Tool.Tests` for pure rules (finding validation, dossier expected list, staleness, independence, assessment schema, delta base); fixture projects for lane runs; the SC-007 trace is a fixture feature with one acceptance scenario left out.

**Constraints**: One binary. The reviewer and owner see their inputs as files by path; a host cannot be stopped from reading the repository, so isolation from the implementer's reasoning is by package and instruction, enforcement `partial` (Q-R8). No remote git host. The owner and the reviewer never approve in place of the human (FR-018, out of scope list). `.agents/` and `_code_agent/` are protected areas for agent writes (`Protected.fs`), so all writes go through `agentic-tool review ...` and `owner ...`.

## Constitution Check

- **Human review**: every gate keeps the human's answer; agents recommend (FR-018).
- **Hub-and-spoke**: reviewer and owner runs are dispatched from the hub; they never call each other (FR-010).
- **Cheapest safe lane**: the owner exists only where the lane declares it (`feature_owner` in `lane.yml`), not by a literal lane list in code (014 FR-001).
- **Secrets**: findings and dossiers pass the existing secret scan at `step done`.

## Project Structure

### Source Code

```text
core/roles.yml                                  # A (on main): role `owner` tier strong
core/agents/feature-owner.md                    # A (on main): declares only role `owner`
core/skills/owner-dossier/SKILL.md              # A (exists, format only); E: unknowns and assessment guidance as a module
core/skills/review-findings/SKILL.md            # B (new): finding format for the reviewer
core/workflows/pipeline-{short,fast,full}/workflow.yml   # D: review gate on verdict file; E: owner step before each gate
core/workflows/pipeline-{short,fast,full}/lane.yml       # E: `feature_owner: true`
core/workflows/pipeline-{spike,micro}/lane.yml           # E: `feature_owner: false`
core/enforcement.yml                            # B, D, E, F: rows for FR-003, FR-008, FR-011, FR-014, FR-020
src/Agentic.Tool/Dossier.fs                       # A (on main): dossier id lists, check, staleness (hashes); the dossier section parser is not built
src/Agentic.Tool/ReviewStore.fs                 # B (new): review state, rounds, findings, threads, verdict
src/Agentic.Tool/ReviewPackage.fs               # B (new): package builder
src/Agentic.Tool/ReviewCli.fs                   # B-D (new): review open|findings|triage|verdict
src/Agentic.Tool/Independence.fs                # F (new): who produced which artifact; refusal rule
src/Agentic.Tool/{Roles,Lanes,Verify,Steps,HandoffRules,Report,Help,Program,Agentic.Tool}.fs(proj)   # small changes
tests/Agentic.Tool.Tests/{Dossier (on main),Review,Independence}*Tests.fs   # Review and Independence new
docs/reference/cli.md                           # generated by scripts/gen-cli-docs.ps1
```

Compile order: `Dossier.fs`, `ReviewStore.fs`, `ReviewPackage.fs`, `Independence.fs` after `Runs.fs` and before `Steps.fs`; `ReviewCli.fs` after `Steps.fs` and before `Help.fs`.

## Increments

Dependency order: **A** (on `main`, partly) and **B** are independent and can run in parallel; **C** needs B and 016 A; **D** needs B; **E** needs A and D (and 016 D/E for the dossier's recall and prior-work inputs); **F** needs B and E; **G** last. Every increment leaves the five lanes working: without `feature_owner` and without a review gate, behaviour is as today.

### A. Feature owner role, agent, dossier and knowledge check — on `main` (see tasks.md for the open parts)

- **Scope**: FR-010 (the `owner` role in the registry), FR-013, FR-014, FR-016, FR-023, FR-024; SC-004, SC-005 (staleness half).
- **Files**: `core/roles.yml`, `core/agents/feature-owner.md`, `src/Agentic.Tool/Dossier.fs`, `src/Agentic.Tool/Roles.fs`, `src/Agentic.Tool/Program.fs` (`owner check`), `src/Agentic.Tool/Help.fs`, `docs/reference/cli.md`, `tests/Agentic.Tool.Tests/DossierTests.fs`, `specs/017-local-review/contracts/dossier.md` (format contract). The `feature-owner` exclusivity rule (FR-023) is `ownerExclusivityErrors` in `Roles.fs`; `Verify.fs` reports it through the registry check and is not edited.
- **Validation**: `agentic-tool owner check` on a fixture feature: a dossier that omits a requirement, success criterion or acceptance scenario id is refused and names it (SC-004); an item may be `unknown`; a changed `spec.md` makes the dossier `stale` (SC-005); `verify` fails if a second agent declares `owner` or if `feature-owner` declares another role.
- **Depends on 016**: the expected list includes in-scope entries from `recall` and the prior-work hits shown (016 A, E). 016 A is on `main`, the check now expects accepted, not superseded `decision`, `preference` and `open_question` entries (all project scope, feature scope with this feature's directory name; Q-R3 decided); prior-work hits are skipped with a printed notice until 016 E.

### B. Review package, state and findings

- **Scope**: FR-001, FR-002, FR-003, FR-004; SC-001.
- **Files**: `ReviewStore.fs`, `ReviewPackage.fs`, `ReviewCli.fs` (new), `core/skills/review-findings/SKILL.md` (new), `Program.fs` (`review open|findings`), `Help.fs`, `Agentic.Tool.fsproj`, `core/enforcement.yml`, `docs/reference/cli.md`, tests.
- **Behaviour**: `review open <session>` builds the package in the run records: base..head diff, the task, the evidence block of 014 FR-052 when the handoff has one (014 E is not shipped, so it is absent today and the package says so), the map slice when one exists, test results. The reviewer's card names the package and nothing else. `review findings` writes and reads findings: `file:line`, severity, claim, evidence, suggested change; a finding without a location that exists in the diff or without evidence is refused on write; `minor` findings are capped (cap as data).
- **Validation**: package for a fixture session contains the five parts and no implementer summary; a finding with a nonexistent `file:line` or empty evidence is refused; the 11th `minor` finding over a cap of 10 is refused; 100% of stored findings carry location and evidence (SC-001).
- **Open**: Q-R1, Q-R8, Q-R13.

### C. Triage, fix tasks and memory

- **Entry**: B; 016 A for the memory half.
- **Scope**: FR-005, FR-006, FR-007; SC-002.
- **Files**: `ReviewStore.fs`, `ReviewCli.fs` (`review triage`), `Steps.fs` or `Runs.fs` (fix-task creation through `br`), 016 `Memory.fs` (called, not edited), `Help.fs`, tests. UI triage in 007 is not in this increment (Q1).
- **Behaviour**: each finding gets `accept`, `reject` with a reason (required), or `discuss` (a thread). `accept` creates a fix task in `br` that carries the finding id. `reject` writes a 016 entry holding the reason and the finding's location and claim. A new finding that matches a rejected one is flagged `previously rejected` and shown with the reason; the reviewer package lists the rejected points of this feature.
- **Validation**: accept → a `br` task with the finding id; reject without a reason → refused; reject with a reason → a 016 entry; the same point raised again in the same feature is flagged (SC-002); `discuss` keeps a thread with both sides.
- **Open**: Q1 (UI or CLI first; this plan does CLI first and starts no UI task), Q-R4, Q-R5.

### D. Verdict and review gate

- **Entry**: B.
- **Scope**: FR-008, FR-009, FR-010 (the reviewer half: role `review`); SC-003.
- **Files**: `ReviewStore.fs`, `ReviewCli.fs` (`review verdict`), `core/workflows/pipeline-{short,fast,full}/workflow.yml` (a review gate that waits for the verdict file; today only the `converge` agent steps carry role `review`), `Steps.fs` (gate card shows verdict state; `step done` of the gate refuses without it), `Verify.fs` (a lane with a review gate must read a verdict file), `core/enforcement.yml`, tests.
- **Behaviour**: the verdict (`approved|changes_requested`) is a file written only through `review verdict`. The gate resumes only when the file exists and the human has answered. After a `changes_requested` round and fix tasks, `review open` builds the package from the last verdict's head to the new head only (delta).
- **Validation**: a lane without a verdict file cannot pass the review gate (SC-003); an agent writing the gate answer cannot resume it (existing gate attestation unchanged); re-review diff contains only commits after the last verdict.
- **Open**: Q-R9. **Decided 2026-12-16**: Q2, Q-R2, Q-R12 and the human review tool (below).
- **Human review in arv (decided 2026-12-16)**: the human reviews the change in `arv` (repository `agentic-prs`, optional tool) when it is installed: the tool runs `arv submit -m <summary>` for the review round and reads the human's verdict with `arv show` / `arv wait` (exit 0 approved, 2 changes requested, 3 timeout). `arv init` is NOT run and arv's own hooks are NOT installed, because arv gates every commit of the repository and cannot be limited to a lane; the pipeline's own review gate enforces the verdict per lane. arv's rounds give the delta re-review of FR-009. Without arv the human gives the verdict with `agentic-tool review verdict`. Either way the tool writes the verdict file of FR-008 (`_code_agent/<session>/review/round-<n>/verdict.json`: verdict, source `arv|cli`, arv review id and round when present, head commit, time). An agent can still post a verdict through arv's local REST API (`POST /api/reviews/{id}/rounds/{n}/verdict`); arv's MCP has no approve tool. The enforcement row says so: `partial`.
- **Lanes (decided 2026-12-16)**: `short`, `fast` and `full` carry the review gate; `spike` and `micro` do not (same split as the feature owner, FR-022). In `short` the human is the only reviewer, scoped to the must-verify list; in `fast` and `full` the AI reviewer of increment B runs first and its findings are shown to the human. Nobody self-approves: the gate always waits for the human.
- **Must-verify list (decided 2026-12-16)**: the summary given to the human (the `arv submit` message, or the gate card without arv) has a fixed `## Must verify` section that says exactly what the human has to check because tests cannot prove it. Two labelled sources: `[agent]` items from the implement handoff field `must_verify[]`, and `[tool]` items the tool computes (protected or sensitive files touched, changed source files with no changed test, rejected points of this feature touched again). `short`: at most 5 agent items, limited to behaviour against the spec's intent, destructive or irreversible changes and migrations, security, secrets and auth, public CLI or contract changes, and assumptions made without asking. `fast` and `full`: items per task, plus the count of open AI-reviewer findings. No repeats: before writing the list the agent runs `recall` over the feature's rejected review points and does not raise them again; touching the same place again is flagged by the tool. The list goes to the human only, never into the AI reviewer's package (increment B). Rules in the catalog module `core/skills/review-request/SKILL.md`.
- **arv lessons (decided 2026-12-16)**: arv 007 `lessons` is planned, not built, and arv exposes `is_lesson` only through its REST API, not through `arv show`. Until arv exposes it in `arv show`, the pipeline does not read it (it never reads `.arv/arv.db`); repeats are prevented on this side by 017 T017 and the 016 entries of rejected findings.
- **arv lessons built (2026-12-17, increment D)**: arv's 007 is on arv main (`show`/`wait` add a `lessons` table of marked threads; `arv lesson list` names approved lessons; the files are `.arv/lessons/<id>.md`). The installed arv (0.1.0+b6f309e) predates it, so the code works from arv's contracts and tests use a fake arv. `ReviewArv.fs` parses the `lessons` table (absent: parsed as before) and calls `lesson list` (never `lesson propose`). `agentic-tool review lessons import` writes each approved lesson as a 016 entry (type decision or preference, origin human, scope project or feature, `source_ref: arv-lesson:<id>`, idempotent, refused rather than truncated when it breaks the 016 limits or the secret check); it reads `.arv/lessons/` directly when arv is absent or older. The summary flags a changed file a lesson covers (`[tool]`) and lists the lessons, the reviewer package has a section 7, and the gate card and `review verdict --arv` list the lessons to propose. The pipeline never proposes or approves a lesson. Not built: a trigger that runs the import by itself, and re-import of an edited lesson.

### E. Feature owner in the lanes

- **Entry**: A and D shipped; 016 A and, for prior-work verdicts, 016 E.
- **Scope**: FR-012, FR-015, FR-017, FR-020, FR-022; SC-005 (assessment half), SC-007.
- **Files**: `core/workflows/pipeline-{short,fast,full}/lane.yml` and `pipeline-{spike,micro}/lane.yml` (`feature_owner`), `Lanes.fs`, `Verify.fs`, the five `workflow.yml` files (an owner agent step before the spec, plan, tasks and final gates of lanes that have them), `Steps.fs` (assignment at lane confirm, dossier path in every owner brief, assessment validation, declared files for FR-020), `HandoffRules.fs`, `core/skills/owner-dossier/SKILL.md` (exists with the dossier format only; this increment adds the unknown-resolution part), `Dossier.fs` (unknowns, "accepted as unknown"), tests.
- **Behaviour**: `feature_owner: true` in `lane.yml` makes the owner mandatory; the tool records the assignment before the first step and puts `dossier.md` in every owner brief. The owner must pass `owner check` before an assessment is accepted; an open `unknown` blocks it unless the human marked it accepted with a reason; an assessment based on a stale dossier is refused. The assessment lists every acceptance scenario `met|not met|not verifiable yet` with evidence and scope drift both ways, and at the final gate reads the reviewer's verdict. The owner's declared files are `dossier.md` and its own assessment; any other change is refused.
- **Validation**: `verify` fails when `short`, `fast` or `full` has `feature_owner: false` or `spike`/`micro` has `true` (FR-022); an assessment before a passing check is refused; an owner run that edits `spec.md` is refused (FR-020); a fixture feature whose implementation omits one acceptance scenario gets `not met` before the final gate (SC-007).
- **Open**: Q-R11. **Decided 2026-12-16**: Q-R3, Q-R6, Q-R10 (below).

### F. Independence and gates

- **Entry**: B and E.
- **Scope**: FR-011, FR-018, FR-019; SC-006.
- **Files**: `Independence.fs` (new), `Steps.fs` (check at `step done` of owner and review runs; gate card text), `Runs.fs` (artifact provenance read from run records), `ReviewCli.fs` (`review verdict` check), 016 `Memory.fs` (called: `decision` entry), `core/enforcement.yml`, tests.
- **Behaviour**: from run records and handoff `artifacts[]` the tool knows which run produced the spec, plan, tasks and code; an assessment or verdict written by one of those runs is refused. The gate shows the owner assessment and the reviewer verdict as recommendations, side by side when they differ; neither resolves it. When any scenario is `not met`, the human's `approve` needs a reason, recorded as a 016 `decision` entry.
- **Validation**: a fixture where the implement run tries to write the verdict → refused (SC-006); an `approve` over a `not met` without a reason → refused; with one → a `decision` entry exists; two disagreeing positions are printed side by side.
- **Open**: Q-R7, Q-R9.

### G. Metrics

- **Entry**: E and F.
- **Scope**: FR-021.
- **Files**: `Report.fs`, `Runs.fs`, tests.
- **Validation**: `runs <s> --report` shows knowledge-check refusals, unknowns found, questions asked of the human, scenarios `not met`, human overrides, from a fixture event log.

## Dependencies

| On | Used by | State |
|----|---------|-------|
| 014 FR-054 review gate on a verdict file | D | rule shipped as text; no lane has the gate yet (only `converge` agent steps use role `review`) |
| 014 FR-052 evidence block, map slice | B package | not shipped (014 E); the package omits them and says so |
| 014 FR-045 budgets | A dossier size | `dossier: 200` in `artifact_lines` of the lanes with an owner: Q-R10 decided |
| 014 FR-088 tiers | A `owner` tier `strong` | shipped (`core/roles.yml`) |
| 014 gates and attestation | D, F | shipped (D); a gate has no "reason" field: Q-R9 |
| 016 A (entries, `recall`) | A (expected list), C (rejections), F (`decision`) | on `main` (`Memory.fs`); `owner check` does not call `recall` yet |
| 016 D, E (brief recall, prior-work verdicts) | A, E (expected list items) | not started |
| 007 UI | C (Q1) | implemented; no triage view |
| `br` | C fix tasks | shipped; other trackers deferred (014 Q3) |

## Risks

| # | Risk | Mitigation |
|---|------|------------|
| R1 | Reviewer or owner reads the implementer's reasoning from the repository despite the package | package is the only input named on the card; `partial` in `core/enforcement.yml`; independence check F; stated in docs (Q-R8) |
| R2 | An owner that rubber-stamps: the dossier passes the check by listing every id with a vague line | the check proves coverage, not understanding; the assessment needs evidence per scenario and the human decides; stated as a limit in generated docs (as 014 FR-056) |
| R3 | Dossier is committed but memory entries it cites are machine-local | Q-R6; the dossier should carry the entry text it relies on or mark it `unknown` |
| R4 | The owner step adds a run before each of up to four gates in three lanes | cost is data (`budgets` per lane); `micro` and `spike` unaffected |
| R5 | Stale dossier blocks a lane after every small spec edit | staleness is per section (FR-016): only changed sections are re-checked |
| R6 | A verdict file can be forged by any agent that can write `_code_agent/` | `Protected.fs` covers `_code_agent/`; the verdict is written only through `review verdict`, which checks the writer is not a producing run (F); human answer still needed (FR-018) |
| R7 | Fix tasks cannot be created when the tracker is not `br` | Q-R5 |
| R8 | Independence cannot be judged for artifacts written by a human or before the pipeline | Q-R7: such artifacts count as having no producing run |

## Open questions

From the spec:

- **Q1** triage UI in 007 first, or CLI first. Plan: CLI first. Task T018 (UI) does not start until answered.
- **Q2** who may self-approve in light lanes (`micro`, `short`). Waits: T020. See also the contradiction with FR-018 below.
  **Decided 2026-12-16**: nobody self-approves; `short` has a human review gate scoped to the must-verify list, `micro` and `spike` have no review gate (see increment D).

Exposed by this plan:

- **Q-R1** How is the separate reviewer session started? `agentic-tool` does not launch host sessions. Options for the human: `review open` prints a card for the human to open a new chat; the orchestrator dispatches an isolated run (014) with the package as the only input; or both. Waits: T010, T012.
  **Decided 2026-12-16**: `review open <session>` builds the package and prints a reviewer card for the human to paste into a new, separate chat; the tool launches no host session and dispatches no run.
- **Q-R2** Which lanes get the review gate of FR-054? Today `review` is only the `converge` agent step, and gates are `review-spec`, `review-plan`, `review-tasks`, `review-final` and so on. Waits: T020.
  **Decided 2026-12-16**: `short`, `fast`, `full` (increment D).
- **Q-R3** FR-012 assigns the owner at lane confirm, before the first step, but the dossier of FR-013 needs the spec, which does not exist yet, and FR-014 needs task ids, which come later. Does the dossier grow in stages (request first, then spec ids after the spec step, task ids after tasks)? Waits: T004, T024.
  **Decided 2026-12-16**: the list grows in stages; the tool computes it from the files that exist (`spec.md` required, `tasks.md` once it exists) plus the in-scope memory entries, and per-id hashes in `## Sources` show which ids changed when a file does.
- **Q-R4** *(decided 2026-12-16: `decision`, state `accepted`, origin `human`, scope `feature` with the feature directory name as `scope_ref`; the reason first, then location and a shortened claim.)* Which entry `type` and `state` does a rejected finding get in 016? The human wrote the reason, so `accepted` is natural; the type could be `decision` or `dead_end`. Waits: T016.
- **Q-R5** *(decided 2026-12-16: with tracker `beads` and `br` installed `accept` creates the task through `br` and stores its id; otherwise the finding is an open fix item in the review state.)* Where do fix tasks go when the tracker is not `br` (014 FR-031: beads or none; AzDO and GitHub deferred)? Waits: T015.
- **Q-R6** The dossier is committed (FR-024); the entries it cites live in `.agents/memory/` and are not (016 FR-034). Another machine cannot resolve those ids and `recall` returns a different set there, so the expected list differs. Does the dossier embed the entry text? Waits: T003, T004.
  **Decided 2026-12-16**: the dossier does not embed entry text, but the dossier line for an entry id carries its meaning in words (`- <entry id>: <one line>`), because entries are machine-local; a line that only repeats the id counts as missing.
- **Q-R7** How is "the run that produced" an artifact known for human-written or pre-pipeline artifacts? This plan treats them as having no producing run. Waits: T031.
  **Decided 2026-12-17**: as this plan treats them: human-written and pre-pipeline artifacts have no producing run, so any run may review them; the independence check applies only to artifacts the pipeline produced.
- **Q-R8** How strict is reviewer isolation (FR-003, FR-010) given that a separate session can read the whole repository? This plan makes it `partial`. Waits: T012.
  **Decided 2026-12-16**: isolation is `partial` (row `reviewer-package-only` in `core/enforcement.yml`): the card names the package as the only input and the package never holds the implementer's summary or brief, but a separate session can still read the repository; the row and `review-findings` state this limit.
- **Q-R9** `approve` over a `not met` needs a human reason (FR-018). Gates take `approve|reject` today with no reason field; where does the reason enter (a gate input, a separate verb)? Waits: T032. Related to 016 Q-P11.
  **Decided 2026-12-17**: a separate human-only `agentic-tool` verb records the reason into a file in the run records; lane gates keep `approve|reject` and read that file, as the review gate reads `verdict.json`. Same mechanism as 016 Q-P11.
- **Q-R10** What is the line limit of a dossier (a `dossier` kind in `artifact_lines`, 014 FR-045)? No value is given. Waits: T003.
  **Decided 2026-12-16**: 200 lines, as `dossier: 200` in `artifact_lines` of the `pipeline-short`, `-fast` and `-full` lanes (not spike, not micro); `## Sources` does not count; 200 is used when no lane budget resolves; over budget is flagged, not refused, like other artifacts.
- **Q-R11** FR-017 names four gates (spec, plan, tasks, final). Lanes have more (`review-clarify`, `review-converge`, `review-security`, `review-impl`). Does the owner assess only the four? Waits: T025.
  **Decided 2026-12-17**: only the four gates of FR-017 (spec, plan, tasks, final). The other review gates keep their own reviewers, and the owner does not assess them.
- **Q-R12** Exact paths of the verdict file and the owner assessments inside the run records. FR-024 fixes only "with the run records, next to the verdict file". Waits: T008, T019, T026.
  **Decided 2026-12-16** for the verdict: `_code_agent/<session>/review/round-<n>/verdict.json`; owner assessments stay open (T026).
  **Proposed by increment E** for the owner (built in `Owner.fs`): `_code_agent/<session>/review/owner/<gate>/<run key>.json` (gate is spec, plan, tasks or final; one accepted assessment, with the run key, time, dossier path and the hashes of spec, plan and tasks it was assessed against), `review/owner/accepted-unknown.json` (the unknowns the human accepted, each with a reason) and `review/owner/assignment.json` (the owner assigned at lane confirm), all next to `review/round-<n>/verdict.json`. The tool writes them from an accepted handoff (`outputs.assessment`); the agent never does.
  **Decided 2026-12-17**: the paths above are confirmed, except that each accepted owner run keeps its own file, `review/owner/<gate>/<run key>.json`, never overwritten; the gate and the final-gate card read the latest one by acceptance time. Earlier files stay as history (018 uses them). Built 2026-12-17 (increment F): `Owner.storeAssessment` writes `<gate>/<run key>.json` and never overwrites (a repeated run key gets a numeric suffix); `Owner.latestAssessment` is the one reader (latest `at`, file name breaks a tie). The human's reason to approve over a `not met` (Q-R9) is `review/owner/reasons/<gate>.json`.
- **Q-R13** The cap on `minor` findings (FR-004) has no value. Waits: T011.
  **Decided 2026-12-16**: the cap on `minor` findings is data stored per round (`minor_cap`, default 10, set with `review open --minor-cap N`); the 11th is refused.

## Spec issues found while planning

Quoted ids; none of them is changed here.

1. **FR-001 vs FR-002**: "a separate tool" but the verbs are `agentic-tool review ...`. Read as "a separate session and role", not a separate binary.
2. **FR-003 and FR-010**: "sees only the package" and "sees neither the implementer's reasoning nor the other's" cannot be enforced against a host session that can read the repository; only `partial`.
3. **FR-012 vs FR-013, FR-014**: assignment before the first step, but the spec ids and task ids the dossier must cover do not exist yet (Q-R3).
4. **FR-024 vs FR-014** (and 016 FR-034): a committed dossier whose expected list depends on machine-local entries (Q-R6).
5. **FR-018 vs open Q2**: "the human decides at every gate" and "who may self-approve in light lanes" cannot both hold for `short`; and `micro`/`spike` have no owner (FR-022), so a review verdict is their only agent input.
6. **FR-011**: independence is defined by "the run that produced"; runs are single-role isolated units, so the check is trivially true within a run and meaningful only through the artifact provenance ledger (Q-R7).
7. **FR-007**: "so the point is not raised again" holds only on the machine that wrote the entry (016 FR-034).
8. **FR-002**: the evidence block and map slice (014 FR-052, FR-059) do not exist until 014 E ships.
