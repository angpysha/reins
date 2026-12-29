# Tasks: 018 Gate Learning

Scope per [plan.md](./plan.md). Format as in 014, 016 and 017: `- [ ] T### what — files — done when: …`. Ticked tasks have their done-when clause met on this branch; a task left open says `partial:` or `not done:` and what is missing. Every task leaves `dotnet build src/Agentic.Tool` and `dotnet test tests/Agentic.Tool.Tests` green. Tasks that touch `Program.fs`, `Help.fs` or `scripts/gen-cli-docs.ps1` rerun `scripts/gen-cli-docs.ps1`. Edits in `Steps.fs` stay in the gate answer path of `step done`.

Open questions: Q1–Q4, Q8, Q9 (spec) belong to stages 2 and 3; a task that waits on one says so and must not guess the answer.

## Stage 1 — Record every human decision

```mermaid
flowchart LR
  T001 --> T002 --> T003 --> T004
  T002 --> T005
  T002 --> T006 --> T004
  T002 --> T007
  T002 --> T008 --> T009
  T004 --> T010
  T005 --> T010
  T010 --> T011
```

- [x] T001 Plan and tasks for the three stages — `specs/018-gate-learning/plan.md`, `specs/018-gate-learning/tasks.md`, `specs/README.md` — done when: stage 1 has tasks with files and done-when, stages 2 and 3 are outlines naming their open questions, and the README status says what is built
- [x] T002 Record type and store in git's common directory — `src/Agentic.Tool/GateRecords.fs` (new), `src/Agentic.Tool/Agentic.Tool.fsproj` — done when: a record written from a linked worktree and one from the main checkout are read from either, the files are inside `.git`, `git status` stays empty, and removing the worktree with `git worktree remove` keeps every record (`GateRecordsTests`: records live in the git common directory…); a project with no git uses `.agents/gate-decisions/`
- [x] T003 Append-only and supersession — `src/Agentic.Tool/GateRecords.fs`, `MemoryPrior.fs`, `Owner.fs` — done when: writing an existing record id is an error, and a second `prior-work answer` or `owner approve-reason` of a session is a new record whose `supersedes` is the first one's id (FR-003)
- [x] T004 One record per gate verdict at `step done`, on every lane — `src/Agentic.Tool/GateCapture.fs` (new), `src/Agentic.Tool/Steps.fs` (gate answer path only: one call after the ledger entry), `src/Agentic.Tool/Agentic.Tool.fsproj` — done when: a fixture answers every gate kind (spec, plan, tasks, review, prior_work, final, other) on short, fast, full, spike and micro and leaves exactly one record each with lane, gate, kind, session, feature, answer, source (`chat` for `human-attested`, else `cli`) and attestation, and a repeated answer adds none — partial: tested through `GateCapture.recordVerdict`, the function `step done` calls; no test runs a gate through the spec-kit engine (`specify workflow resume`), the same gap as 017 T020 (row `gate-decision-recorded`, `partial`)
- [x] T005 Records for `prior-work answer` and `owner approve-reason` — `src/Agentic.Tool/MemoryPrior.fs`, `src/Agentic.Tool/Owner.fs` — done when: each verb leaves one record with the reason or answer, and a refused verb writes none
- [x] T006 What the human saw: references with hashes and the agents' recommendations — `src/Agentic.Tool/GateCapture.fs` — done when: at the final gate the record holds the hashes of the feature files, the owner assessment and the verdict file, the recommendations line for the owner (`not met` ids) and the reviewer (verdict, findings by severity), the reason on file, and the file text is nowhere in the record (FR-001) — partial: the references name the files the gate judges, not what the coordinator actually showed; `task` comes only from the latest review round
- [x] T007 No secrets in a record — `src/Agentic.Tool/GateRecords.fs` — done when: a reason holding a built-in secret pattern is stored with `[redacted:<rule>]`, `reason_redacted` is true and the secret is in no file; a reason that still has a hit after redaction is dropped (FR-005; patterns of `Secrets.scan` only)
- [x] T008 `reins gates decisions [--gate ID|KIND] [--since DATE] [--json] [--target DIR]` — `src/Agentic.Tool/GateRecords.fs`, `src/Agentic.Tool/Program.fs`, `src/Agentic.Tool/Help.fs`, `scripts/gen-cli-docs.ps1`, `docs/reference/cli.md` — done when: the list shows counts per gate, filters by gate id, kind and date, `--json` prints counts and every record, a bad argument exits 2, an unreadable record file is warned about and does not hide the others; `help gates` is listed and the CLI docs are regenerated
- [x] T009 Counts per gate in the run report — `src/Agentic.Tool/Report.fs`, `src/Agentic.Tool/GateRecords.fs` — done when: `runs <session> --report` has a `## Gate decisions` section with counts per gate and source for the session, and none for a session without records
- [x] T010 Enforcement rows with their gaps — `core/enforcement.yml` — done when: `verify` lists `gate-decision-recorded` (partial), `gate-decision-store-shared` (full), `gate-decision-append-only` (partial) and `gate-decision-no-secrets` (partial), each with its gap stated
- [x] T011 Increment tests — `tests/Agentic.Tool.Tests/GateRecordsTests.fs` (new), `tests/Agentic.Tool.Tests/Agentic.Tool.Tests.fsproj` — done when: SC-001 holds for a fixture that answers each gate kind (one record per answer, with the recommendations of that moment), the worktree removal test, secrets, append-only, the CLI and the report section pass on a Windows, Ubuntu and macOS runner (CRLF-safe text, `/` in paths, ordinal sorting)
- [x] T012 FR-002 for every recommendation: a reason is required when the answer goes against one (`approve` with an open `blocker` or `major` finding, over a `duplicate` or `conflicts` prior-work verdict, over a `not met` scenario) — `src/Agentic.Tool/Owner.fs` (the existing `owner approve-reason` takes the prior-work gate and the findings; `againstOf`, `againstRefusal`), `src/Agentic.Tool/Steps.fs` (gate answer path: `ownerGateRefusal`, `reasonGateOfGateStep`), `src/Agentic.Tool/GateCapture.fs`, `src/Agentic.Tool/Help.fs` — done when: `approve` at review-final with an open blocker or major finding, at the prior-work gate over duplicate or conflicts, and at an owner gate over `not met` is refused naming `reins owner approve-reason <session> <gate> --reason TEXT`; `reject`, minor findings, rejected findings and prior work judged extends or unrelated are not asked; the reason covers only the facts it was given for; the verb is blocked under `reins` and `agentic-tool` (`GateTailsTests` T012) — partial: the refusal is tested through `Steps.ownerGateRefusal`, not through the spec-kit engine (T014); the prior-work gate asks for every approve (`extend` too); row `gate-answer-against-recommendation-reason`
- [x] T013 FR-004: a 016 memory entry (`decision`, scope feature or project, origin `human`) for an answer that goes against a recommendation — `src/Agentic.Tool/Owner.fs` (`approveReason` writes it through `Memory.tryWriteEntry`, which scans for secrets first), `src/Agentic.Tool/GateCapture.fs` — done when: the reason leaves one human `decision` entry naming the finding ids or prior work, a reason with a secret leaves no entry, no reason file and no record (`GateTailsTests` T013) — partial: the entry is written when the human gives the reason, not at the gate answer, so a reason followed by `reject` leaves an entry that says approve; a second reason is a second entry (its record names the first)
- [ ] T014 Run a gate through the spec-kit engine in a test and check the record — `tests/Agentic.Tool.Tests/StepsTests.fs` — not done: the same missing harness as 017 T020; until it exists the `step done` wiring is covered only by `GateCapture.recordVerdict` tests
- [x] T015 Gate answers that never reach `step done` (a run closed by `step close` with a gate open, an engine-side abort) — `src/Agentic.Tool/GateCapture.fs` (`recordAbandoned`), `src/Agentic.Tool/GateRecords.fs`, `src/Agentic.Tool/Steps.fs` (`closeSession`, `recordAbandonedOnAbort` after `recordAbort`) — done when: a closed run leaves one `gate_abandoned` record per open gate whose answer is `closed_unanswered` or `closed_answer_not_passed` (a chat word the hook saw is a note, not the answer), an aborted engine run leaves `engine_aborted_unanswered` once, a gate with a verdict leaves none (`GateTailsTests` T015) — partial: only what reins sees (a run with no lock, a session folder deleted before `step close`, or an engine that rejects while reins does not run leave nothing); row `gate-abandoned-recorded`

## Stage 2 — Shadow predictions (outline, not started)

Entry: stage 1 merged and a corpus of records. No task is written until Q4 and Q8 are answered.

- Sealed prediction file and hash, written before the gate card, never shown on the card (FR-006, FR-008, SC-002) — waits on Q8 (how sealed on a chat host)
- Predictor run: independent of everything the gate judges, brief = gate inputs + recall of the owner's past decisions at the same gate kind (FR-007) — waits on Q4 (role and tier)
- Comparison stored as `agree | disagree | no_prediction` without editing the record (FR-009): a second record naming the first
- `reins gates agreement [--lane L] [--gate G] [--last N]` and the 016 G / 017 G metrics (FR-010)
- Per-lane `gates.<kind>.mode: shadow | human` as lane data, default `human` (FR-011)

## Stage 3 — Automation gate by gate (outline, not started)

Entry: stage 2 measured agreement on real gates. No task is written until Q1, Q2, Q3 and Q9 are answered.

- Human-only `gates automate <lane> <gate>` and `gates manual` (FR-012, FR-017), refused for an agent run and below the thresholds (SC-003) — waits on Q1
- Thresholds as catalog data (FR-013) — waits on Q1
- What does not count towards them: `unread`, a hurried approval that was not read since, one whose questions were skipped or not asked (022 FR-027, FR-034). Read from `Pace.read` by the id of the record, for a review gate from the lines of its rounds; a record without a line is not known and does not count
- Auto pass rule and `auto` source records (FR-014, SC-004), attestation of an auto pass (Q9)
- Never-auto list (FR-015) — waits on Q2
- Audit sample and overrule back to `shadow` (FR-016, SC-005) — waits on Q3
