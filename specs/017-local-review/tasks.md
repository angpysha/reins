# Tasks: 017 Local Review and Feature Owner

Scope per [plan.md](./plan.md), increments A–G. Format as in 014: `- [ ] T### what — files — done when: …`. Increment A is on `main`: ticked tasks have their done-when clause met; a task left open there says `partial:` or `not done:` and what is missing. Increment A was built as `src/Agentic.Tool/Dossier.fs` with tests in `tests/Agentic.Tool.Tests/DossierTests.fs`. Nothing from increments B–G is on `main`. Paths marked `(new)` do not exist yet. Every task leaves `dotnet build src/Agentic.Tool` and `dotnet test tests/Agentic.Tool.Tests` green. Tasks that touch `Program.fs`, `Help.fs`, `Steps.fs` or `scripts/gen-cli-docs.ps1` are chained in the graphs; each CLI change reruns `scripts/gen-cli-docs.ps1` to refresh `docs/reference/cli.md`.

Open questions are Q1, Q2 (spec) and Q-R1…Q-R13 (plan). A task that waits on one says so and must not guess the answer. Tasks that call 016 wait for the 016 task named.

## Increment A — Feature owner role, agent, dossier, knowledge check (on `main`, partly)

```mermaid
flowchart LR
  T001 --> T002
  T003 --> T004 --> T005 --> T007
  T003 --> T006 --> T005
  T002 --> T007
```

- [x] T001 Add role `owner` to the role registry with tier `strong` — `core/roles.yml`, `src/Agentic.Tool/Roles.fs`, `tests/Agentic.Tool.Tests/RolesTests.fs` — done when: `.agents/registry.json` on a fixture shows `roles.owner.tier: "strong"` and a project override can change it, like other roles
- [x] T002 Agent `feature-owner` that declares only `owner`, and a verify rule that no other agent may declare `owner` and `feature-owner` may declare nothing else — `core/agents/feature-owner.md`, `src/Agentic.Tool/Verify.fs`, `tests/Agentic.Tool.Tests/VerifyTests.fs` — done when: a fixture with a second agent declaring `owner`, or `feature-owner` declaring `implement`, fails `verify` naming both agents/roles
- [x] T003 Dossier format and place: `dossier.md` beside `spec.md` in the feature directory, committed; sections for request, goal and scope, every requirement and acceptance scenario by id with one line, decisions and preferences in scope (entry ids), prior-work verdicts, open questions, risks; documents referred to by path and section; a `dossier` kind in the artifact line budget — `src/Agentic.Tool/Dossier.fs`, `src/Agentic.Tool/Agentic.Tool.fsproj`, `core/workflows/pipeline-*/lane.yml` (`artifact_lines`), `tests/Agentic.Tool.Tests/DossierTests.fs` — done when: a fixture dossier parses into its parts and one over the line budget is flagged (Q-R10, Q-R6 decided 2026-12-16)
- [x] T004 Expected list computed from the files, not from the dossier: every requirement, success criterion and acceptance scenario id of `spec.md`; every task id once tasks exist; every in-scope `decision`, `preference` and `open_question` from 016 `recall`; every prior-work hit shown (016) — `src/Agentic.Tool/Dossier.fs`, `tests/Agentic.Tool.Tests/DossierTests.fs` — done when: for a fixture spec the list equals the ids found in it, and the two 016-derived classes are skipped with a stated notice until 016 A and E merge (Q-R3 decided 2026-12-16; the prior-work class waits on 016 T032)
- [x] T005 `agentic-tool owner check [<feature>]`: each expected item must be covered or listed `unknown`; the refusal names the missing ids; exit code 1 on refusal — `src/Agentic.Tool/Dossier.fs`, `src/Agentic.Tool/Program.fs` (`owner`), `src/Agentic.Tool/Help.fs`, `docs/reference/cli.md` — done when: a dossier missing one requirement id and one acceptance scenario id is refused naming both, and a complete one passes (SC-004)
- [x] T006 Staleness: record the content hash of the spec, plan and tasks in the dossier; a change marks it `stale` and the check reruns for the changed sections — `src/Agentic.Tool/Dossier.fs`, `tests/Agentic.Tool.Tests/DossierTests.fs` — done when: editing one requirement of a fixture spec makes `owner check` report `stale` and re-check only that section
- [x] T007 Increment tests: SC-004 (100% of seeded omissions refused with the id named) and SC-005 staleness half — `tests/Agentic.Tool.Tests/DossierTests.fs` — done when: the omission test covers each class of id (requirement, success criterion, acceptance scenario, task) and passes

## Increment B — Review package, state and findings

```mermaid
flowchart LR
  T008 --> T009 --> T010 --> T012 --> T013
  T008 --> T011 --> T013
```

- [x] T008 Review state under the session's run records: review id, round, package, findings, triage, threads, verdict path; written only by `agentic-tool` — `src/Agentic.Tool/ReviewStore.fs` (new), `src/Agentic.Tool/Agentic.Tool.fsproj`, `tests/Agentic.Tool.Tests/ReviewStoreTests.fs` (new) — done when: a round trip keeps every field and a second round is stored beside the first (waits on Q-R12 for subpaths) (built: `ReviewStore.fs`, `ReviewStoreTests`; state in `_code_agent/<session>/review/round-<n>/round.json`, with `triage`, `threads` and `verdict` reserved and kept on rewrite; subpaths for Q-R12 are provisional)
- [x] T009 Package builder: base..head diff, the task, the evidence block of the implement handoff when present (014 FR-052), the map slice when present, test results; paths only; no implementer summary or brief — `src/Agentic.Tool/ReviewPackage.fs` (new), `src/Agentic.Tool/Agentic.Tool.fsproj`, `tests/Agentic.Tool.Tests/ReviewPackageTests.fs` (new) — done when: for a fixture session the package holds the diff and test results, states "no evidence block" and "no map" when they do not exist, and a search of it for the implement brief text finds nothing (built: `ReviewPackage.fs`, `ReviewPackageTests`; evidence block and map slice are read from `outputs.evidence` and `outputs.map_slice` of the implement handoff, absent today)
- [x] T010 `agentic-tool review open <session>` and `review findings` (list/read) — `src/Agentic.Tool/ReviewCli.fs` (new), `src/Agentic.Tool/Program.fs` (`review`), `src/Agentic.Tool/Help.fs`, `src/Agentic.Tool/Agentic.Tool.fsproj`, `docs/reference/cli.md` — done when: `review open` prints the package path and the card for the reviewer, and `help review` is listed (waits on Q-R1 for how the reviewer session starts) (built: `ReviewCli.fs`, `ReviewCliTests`; `review findings` has `list`, `show` and `add`; Q-R1 decided)
- [x] T011 Finding schema and write-time validation: `file:line` that exists in the diff, severity `blocker|major|minor|question`, claim, evidence, suggested change; refuse a finding without a location or evidence; cap on `minor` findings as data — `src/Agentic.Tool/ReviewStore.fs`, `src/Agentic.Tool/HandoffRules.fs`, `tests/Agentic.Tool.Tests/ReviewStoreTests.fs` — done when: one test per refusal reason (no location, location not in diff, no evidence, unknown severity, cap reached) and a valid finding passes (SC-001; waits on Q-R13 for the cap value) (built in `ReviewStore.fs`, not `HandoffRules.fs`; one test per refusal reason; cap 10 per round, Q-R13 decided)
- [x] T012 Reviewer card: role `review`, package as the only input, own run, `strong` tier; enforcement row marked `partial` with the gap stated — `src/Agentic.Tool/Steps.fs`, `core/enforcement.yml`, `core/skills/review-findings/SKILL.md` (new), `tests/Agentic.Tool.Tests/StepsTests.fs` — done when: the card for a review run lists the package and no other run's brief or handoff, and `verify` lists FR-003 as `partial` (waits on Q-R1 and Q-R8) (built: the card is printed by `review open` (`ReviewCli.reviewerCard`), not by `Steps.fs`, as Q-R1 decided no dispatch; `ReviewCliTests` check the card lists the package and no brief or handoff path; `verify lists reviewer-package-only (FR-003) as partial ...` checks the listing; `Steps.fs` and `StepsTests.fs` are unchanged)
- [x] T013 Increment tests and SC-001 check: every finding stored by the fixture flows carries a location and evidence — `tests/Agentic.Tool.Tests/ReviewStoreTests.fs` — done when: the test iterates all stored findings of a fixture run and passes

## Increment C — Triage, fix tasks, memory

Entry: B; 016 T006–T011 (entry store and `recall`) for T016 and T017. T018 does not start before Q1 is answered.

```mermaid
flowchart LR
  T014 --> T015
  T014 --> T016 --> T017
  T014 --> T018
```

- [ ] T014 `review triage <finding> accept|reject --reason|discuss`: `reject` needs a reason; `discuss` keeps a thread with author and time; triage is human-only — `src/Agentic.Tool/ReviewCli.fs`, `src/Agentic.Tool/ReviewStore.fs`, `src/Agentic.Tool/Help.fs`, `docs/reference/cli.md`, `tests/Agentic.Tool.Tests/ReviewStoreTests.fs` — done when: reject without a reason exits 1, a thread keeps several messages, and a call made inside an agent run is refused — partial: reject without a reason exits 1 and a thread keeps several messages with author and time (`ReviewTriageTests`: reject without a reason exits 1 and stores nothing; a thread keeps several messages…). A call made inside an agent run is not refused: the tool cannot tell a human from an agent (Q1), so triage is human-only by instruction only (`core/enforcement.yml` row `review-triage-human-only`, `instruction`)
- [x] T015 Accepted findings return to the lane as fix tasks in `br`, carrying the finding id — `src/Agentic.Tool/ReviewCli.fs`, `src/Agentic.Tool/Runs.fs` (tracker mirror, read only) — done when: on a fixture with `br`, accept creates a task whose title or notes hold the finding id, and with tracker `none` the finding is listed as an open fix item (waits on Q-R5)
- [x] T016 Rejected findings become 016 entries with the reason, the location and the claim — `src/Agentic.Tool/ReviewCli.fs`, `src/Agentic.Tool/Memory.fs` (016, called only) — done when: a rejection leaves an `accepted` entry returned by `recall` for the same feature (waits on Q-R4 and 016 T006, T009)
- [x] T017 The same point is not raised again in the same feature: the package lists the rejected points, and a new finding that matches one is marked `previously rejected` with its reason — `src/Agentic.Tool/ReviewPackage.fs`, `src/Agentic.Tool/ReviewStore.fs`, `tests/Agentic.Tool.Tests/ReviewStoreTests.fs` — done when: a fixture finding with the same location and claim as a rejected one is flagged and shown with the reason (SC-002; 016 T011)
- [ ] T018 Triage in the session UI (007): list findings, accept, reject with reason, discuss — `scripts/dashboard.ps1`, `src/Agentic.Tool/Dashboard.fs` — done when: the UI shows findings and a triage there gives the same result as T014 (blocked on Q1; not started before it is answered; the dashboard is read-only for runs today, see 014 D known gaps item 36, so a write path needs its own decision)

## Increment D — Verdict and review gate

```mermaid
flowchart LR
  T019 --> T020 --> T022
  T019 --> T021 --> T022
```

- [x] T019 `review verdict approved|changes_requested`: the verdict is a file in the run records, written only through this verb, once per round, and only by the review role — `src/Agentic.Tool/ReviewCli.fs`, `src/Agentic.Tool/ReviewStore.fs`, `src/Agentic.Tool/Help.fs`, `docs/reference/cli.md`, `tests/Agentic.Tool.Tests/ReviewStoreTests.fs` — done when: a second verdict in a round is refused and a verdict from a non-review run is refused (waits on Q-R12 for the path) — done 2026-12-16 (ReviewGateTests: T019 ...). "Only by the review role" became "only by the human" (decision 2026-12-16): a verdict from a non-review run is not refused because the tool cannot tell a human from an agent; row review-verdict-by-human is partial
- [ ] T020 Review gate in the lane: a gate that waits for the verdict file and then the human's answer; `step next` shows its state, `step done` refuses without it — `core/workflows/pipeline-{short,fast,full}/workflow.yml`, `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/LaneDocs.fs`, `tests/Agentic.Tool.Tests/LaneInvariantTests.fs`, `tests/Agentic.Tool.Tests/StepsTests.fs` — done when: with no verdict file the gate card says so and `step done` exits non-zero, with a verdict plus the human's answer it resumes, and the lane invariants and the generated lane docs accept the gate (waits on Q2 and Q-R2 for which lanes and who may self-approve) — partial: review-final of short, fast and full carries `verdict_file: review` (no extra gate was added); the gate card text, the step done refusal and the lane invariants are tested (ReviewGateTests SC-003, T020), but the resume with a verdict plus the human's answer goes through the spec-kit engine and was not run end to end in a test
- [x] T021 Delta re-review: `review open` after a `changes_requested` round builds the package from the head recorded in the last verdict — `src/Agentic.Tool/ReviewPackage.fs`, `src/Agentic.Tool/ReviewStore.fs`, `tests/Agentic.Tool.Tests/ReviewPackageTests.fs` — done when: a fixture with a commit before and one after the verdict gives a package whose diff holds only the later commit
- [x] T022 Verify rule and SC-003 test: a lane that declares a review gate must read a verdict file, and no lane passes the gate without one — `src/Agentic.Tool/Verify.fs`, `core/enforcement.yml`, `tests/Agentic.Tool.Tests/VerifyTests.fs` — done when: `verify` fails for a fixture lane whose review gate ignores the verdict file, and the enforcement listing names FR-008

- [x] T036 arv as the human review surface (optional tool, decided 2026-12-16): register `arv` in `core/tools.yml` as optional; at the review gate, when arv is installed, the tool runs `arv submit -m <summary>` and reads the verdict with `arv show`/`arv wait` (argv lists only), never runs `arv init` and never installs arv hooks; the verdict is written to the verdict file with source `arv`; without arv the gate card asks for `review verdict` — `core/tools.yml`, `src/Agentic.Tool/ReviewArv.fs` (new), `src/Agentic.Tool/ReviewCli.fs`, `core/enforcement.yml`, tests with a fake arv runner — done when: with a fake arv returning approved / changes requested / timeout the verdict file holds the matching verdict with arv review id and round, with arv absent the CLI path works, and the enforcement row states that an agent can still post a verdict through arv's REST API (`partial`)
- [x] T037 Must-verify list (decided 2026-12-16): optional handoff field `must_verify[]` on implement handoffs; the summary for the human has a `## Must verify` section with `[agent]` items and `[tool]` items (protected or sensitive files touched, changed source files with no changed test, rejected points of this feature touched again); `short` allows at most 5 agent items; the list never enters the AI reviewer's package; module `core/skills/review-request/SKILL.md` with the rules (what tests cannot prove, recall rejected points before writing, no repeats) bound to the implementing role — `src/Agentic.Tool/ReviewRequest.fs` (new), `src/Agentic.Tool/HandoffRules.fs`, `core/skills/review-request/SKILL.md` (new), tests — done when: a fixture gives a summary with both labelled sources, a sixth agent item in `short` is refused naming the limit, a touched rejected point is listed as a `[tool]` item, and a search of the reviewer package finds no must-verify text
- [x] T038 arv 007 lessons (2026-12-17): parse the `lessons` table of `arv --format json show` (absent table: unchanged), `agentic-tool review lessons import` writes approved lessons (`arv lesson list`, else `.arv/lessons/`) as 016 entries (decision or preference, origin human, `source_ref: arv-lesson:<id>`, idempotent, refused not truncated on the 016 limits or a secret), the must-verify summary adds a `[tool]` item for a changed file a lesson covers and `[lesson]` lines, the reviewer package gets section 7, the gate card and `review verdict --arv` show lessons to propose; the pipeline never proposes or approves — `src/Agentic.Tool/ReviewArv.fs`, `ReviewLessons.fs` (new), `ReviewRequest.fs`, `ReviewPackage.fs`, `ReviewCli.fs`, `core/skills/review-request/SKILL.md`, `core/enforcement.yml` (row arv-lessons-not-reviewed-twice, partial), `tests/Agentic.Tool.Tests/ReviewLessonsTests.fs` — done when: parsing with and without `lessons`, idempotent import, the secret refusal and the `[tool]` item are tested with a fake arv

## Increment E — Feature owner in the lanes

Entry: A and D merged; 016 T006–T011 for `recall`; 016 T032–T035 for prior-work verdicts (T004's second class).

```mermaid
flowchart LR
  T023 --> T024 --> T025 --> T026 --> T029 --> T030
  T026 --> T027
  T026 --> T028
```

- [x] T023 Lane data `feature_owner: true|false` in `lane.yml`, and a verify rule: mandatory (`true`) in `short`, `fast`, `full`; `false` in `spike`, `micro`; no lane list in code — `core/workflows/pipeline-{spike,micro,short,fast,full}/lane.yml`, `src/Agentic.Tool/Lanes.fs`, `src/Agentic.Tool/Verify.fs`, `tests/Agentic.Tool.Tests/VerifyTests.fs` — done when: `verify` fails for `short` with `false` and for `micro` with `true`, and `grep -n '"short"' src/Agentic.Tool/Lanes.fs` finds no literal lane id (FR-022; the catalog default is the one in the spec) — done 2026-12-17: `feature_owner` in lane.yml (`Lanes.fs`, registry.json), `OwnerLane.fs` + `core/feature-owner.yml` hold the lane lists (data), `verify` finding FR022 (OwnerTests: T023; no lane id literal in Lanes.fs, OwnerLane.fs or Owner.fs)
- [x] T024 Assign the owner when the lane is confirmed, before the first step; every owner card carries the dossier path, and the owner run starts from the dossier, not from chat history — `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/Checkpoint.fs`, `core/agents/coordinator.md` (one line; kernel cap holds), `tests/Agentic.Tool.Tests/StepsTests.fs` — done when: confirming a `short` fixture records the assignment before `step next` issues the first card, and an owner card lists `dossier.md` (waits on Q-R3 for what exists at that time) — done 2026-12-17: `Steps.assignOwner` runs in `step next` before the first card (event `owner_assigned`, `review/owner/assignment.json`), every owner card carries `dossier`, `declared_files`, `owner_gate`, and the brief names the dossier; `Checkpoint.fs` unchanged. Tested on the helper and the card (OwnerTests: T024); the order inside a full `step next` against the engine was not run in a test
- [x] T025 Owner agent step before each human gate of `short`, `fast`, `full` (spec, plan, tasks, final), role `owner` — `core/workflows/pipeline-{short,fast,full}/workflow.yml`, `src/Agentic.Tool/LaneDocs.fs`, `tests/Agentic.Tool.Tests/LaneInvariantTests.fs` — done when: the lane invariants, `verify` and the generated lane docs accept the steps and `spike`/`micro` workflows are byte-identical (waits on Q-R11 for which gates) — done 2026-12-17: `owner-spec|plan|tasks|final` (type agent, role owner, `owner_gate`) in short, fast and full before the four gates (Q-R11); spike and micro workflow files byte-identical; lane invariants, verify and `lanes --doc --write` accept them
- [x] T026 Assessment schema and `step done` rules for an owner run: every acceptance scenario `met|not met|not verifiable yet` with evidence (path, test name or `file:line`), scope drift both ways; refused when `owner check` fails, when the dossier is `stale`, or while an `unknown` is open and not "accepted as unknown" with a reason; stored per gate with the run records — `src/Agentic.Tool/HandoffRules.fs`, `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/Dossier.fs`, `tests/Agentic.Tool.Tests/HandoffRulesTests.fs` — done when: one test per refusal and a valid assessment with zero reasons pass (SC-005 assessment half; waits on Q-R12 for the path) — done 2026-12-17: `Owner.fs` (assessment schema, `dossierProblems`) and `Steps.ownerHandoffReasons` in `step done`; one test per refusal and a valid assessment with zero reasons (OwnerTests: T026); stored in `_code_agent/<session>/review/owner/<gate>.json` (Q-R12, proposed). `HandoffRules.fs` unchanged (the owner reasons are added in `Steps.complete`). Note: the assessment sits in the handoff, so a feature with many scenarios meets `handoff_tokens`
- [x] T027 Unknowns: instruction module (recall first, then ask the human, record the answer as an entry, update the dossier) and the human-only verb that marks an `unknown` "accepted as unknown" with a reason — `core/skills/owner-dossier/SKILL.md` (exists with the dossier format only), `src/Agentic.Tool/Dossier.fs`, `src/Agentic.Tool/Program.fs` (`owner accept-unknown`), `src/Agentic.Tool/Help.fs` — done when: `verify` shows the module bound to role `owner`, and an agent run calling the verb is refused (016 T029, T030 for the recall rule) — done 2026-12-17: module `owner-dossier` (recall first, ask, record, update; assessment schema) bound to role owner, `owner accept-unknown <session> <id> --reason` (`Owner.fs`, `Help.fs`), blocked from Bash by the pre-bash hook while a session is in progress; the hook is a command-text check, so the enforcement row `owner-accept-unknown-human-only` is partial
- [ ] T028 Owner is read-only: declared files are `dossier.md` and its own assessment; a diff to anything else is refused; a change it wants becomes a finding for the human on the T014–T015 path — `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/HandoffRules.fs`, `core/agents/feature-owner.md`, `core/enforcement.yml`, `tests/Agentic.Tool.Tests/StepsTests.fs` — done when: a fixture owner run that edits `spec.md` is refused naming the file — partial 2026-12-17: the owner card declares only `dossier.md` and `step done` refuses any other changed file naming it (`file_outside_declared_set`, plus a read-only hint; OwnerTests: T028 on the declared set), the enforcement row `owner-read-only` is partial (git diff since dispatch). Missing: a change the owner wants does not yet become a review finding on the T014-T015 path (it is a line in its summary); the end-to-end `step done` refusal of an edited `spec.md` was not run against the engine
- [x] T029 Final gate: the owner assessment reads the feature reviewer's verdict — `src/Agentic.Tool/Steps.fs`, `core/skills/owner-dossier/SKILL.md` — done when: the final-gate owner card lists the verdict file path and the assessment records which verdict it read — done 2026-12-17: the final-gate owner card lists the verdict file path, the assessment records `verdict_read {round, verdict}` and the tool compares it with the file (OwnerTests: T029). The verdict is usually not there yet when the owner runs (the human gives it at the review gate): the owner records `none`
- [x] T030 SC-007 trace: a fixture feature whose implementation omits one acceptance scenario gets `not met` for it before the final gate — fixture (outside repo), notes in this file's result line — done when: the trace shows the `not met` row in the assessment of a gate before the final one — done 2026-12-17 on a fixture outside the repo (scratch `sc007/`): spec with 3 scenarios, tasks for two; the tool's `owner check` accepted the dossier, an assessment without AS-1.3 was refused naming it, and the complete one (AS-1.3 `not met`, drift `asked_but_absent: sign out`) was accepted and stored at the tasks gate, before the final gate. Limits: the `not met` row was written by hand, standing in for the owner agent (the tool checks the shape, evidence and dossier, it cannot judge the content), and `step done` ran through `Steps.ownerHandoffReasons` and `Owner.storeAssessment`, not through the engine, because no Spec Kit engine run was available. The gate is the tasks gate: the implementation does not exist before it, and the owner assesses only four gates (Q-R11), so "before the final gate" is read as a gap in plan or tasks

## Increment F — Independence and gates

Entry: B and E; 016 T006 for the `decision` entry.

```mermaid
flowchart LR
  T031 --> T034
  T031 --> T032 --> T033 --> T034
```

- [ ] T031 Artifact provenance and the independence rule: from run records and handoff `artifacts[]` the tool knows which run produced the spec, plan, tasks and code; an assessment or verdict from one of those runs is refused — `src/Agentic.Tool/Independence.fs` (new), `src/Agentic.Tool/Agentic.Tool.fsproj`, `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/ReviewCli.fs`, `core/enforcement.yml`, `tests/Agentic.Tool.Tests/IndependenceTests.fs` (new) — done when: a fixture where the implement run writes a verdict, and one where the planning run writes an owner assessment, are both refused naming the run, and a human-written artifact is treated as having no producing run (waits on Q-R7)
- [ ] T032 Gate card shows the owner assessment and the reviewer verdict as recommendations; the gate resumes only on the human's answer (and the verdict file); `approve` while any scenario is `not met` needs a reason, recorded as a `decision` entry — `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/Memory.fs` (016, called only), `tests/Agentic.Tool.Tests/StepsTests.fs` — done when: `approve` without a reason is refused, with one a `decision` entry exists, and an agent-written answer does not resume (waits on Q-R9; 016 T006)
- [ ] T033 Disagreement: when owner and reviewer differ, the gate prints both positions side by side and neither resolves it — `src/Agentic.Tool/Steps.fs`, `src/Agentic.Tool/LaneDocs.fs`, `tests/Agentic.Tool.Tests/StepsTests.fs` — done when: a fixture with `approved` and a `not met` prints both blocks in one card and the lane does not advance
- [ ] T034 SC-006 test: no assessment or verdict of a feature is written by the run that produced the assessed artifact, over every combination of implement, review and owner runs of a fixture feature — `tests/Agentic.Tool.Tests/IndependenceTests.fs` — done when: the test passes for all combinations

## Increment G — Metrics

```mermaid
flowchart LR
  T026 --> T035
  T032 --> T035
```

- [ ] T035 Metrics in the run report: knowledge-check refusals, unknowns found, questions asked of the human, scenarios `not met`, human overrides — `src/Agentic.Tool/Report.fs`, `src/Agentic.Tool/Runs.fs`, `src/Agentic.Tool/Dossier.fs` (events), `tests/Agentic.Tool.Tests/ReportTests.fs` — done when: `runs <s> --report` shows the five counts from a fixture event log

## Coverage

| Id | Tasks | Id | Tasks |
|----|-------|----|-------|
| FR-001 | T008, T010, T012 | FR-016 | T006 |
| FR-002 | T009, T010 | FR-017 | T025, T026, T029 |
| FR-003 | T009, T012 | FR-018 | T032 |
| FR-004 | T011 | FR-019 | T033 |
| FR-005 | T014 (CLI), T018 (UI, blocked on Q1) | FR-020 | T028 |
| FR-006 | T015 | FR-021 | T035 |
| FR-007 | T016 | FR-022 | T023 |
| FR-008 | T019, T020, T022 | FR-023 | T002 |
| FR-009 | T021 | FR-024 | T003, T026 |
| FR-010 | T001 (owner), T020 (reviewer), T012, T024 (own runs) | SC-001 | T011, T013 |
| FR-011 | T031 | SC-002 | T017 |
| FR-012 | T024 | SC-003 | T022 |
| FR-013 | T003 | SC-004 | T005, T007 |
| FR-014 | T004, T005 | SC-005 | T006, T026 |
| FR-015 | T026, T027 | SC-006 | T034 |
| | | SC-007 | T030 |

Ids with no task: none. Partly covered, and why: FR-003 and FR-010 isolation is `partial` (T012, Q-R8); FR-005 UI half waits on Q1 (T018); FR-006 on a tracker other than `br` waits on Q-R5; FR-002's evidence and map parts exist only after 014 E ships. Spec questions Q3, Q4 and Q5 are closed by FR-022, FR-024 and FR-023 and have no task of their own.
