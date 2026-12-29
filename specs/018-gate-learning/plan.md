# Implementation Plan: Gate Learning

**Spec**: [spec.md](./spec.md) | **Date**: 2026-12-18 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (lane gates, `step next` / `step done`), [016](../016-session-memory/spec.md) (memory, Q-P5 worktree resolution, `prior-work answer`), [017](../017-local-review/spec.md) (owner assessments, `owner approve-reason`, review verdict, FR-011 independence), [019](../019-secret-leak-protection/spec.md) (`Secrets.scan`)

## Summary

The pipeline learns from the owner's own gate decisions before any gate is automated. Three stages, each usable alone:

1. **Record** every human gate answer as one decision record (FR-001–005). Built now.
2. **Shadow**: a sealed prediction per gate, agreement metrics (FR-006–011). Outline only; Q1, Q4 and Q8 decide the shape.
3. **Automate** gate by gate on evidence (FR-012–017). Outline only; Q1, Q2, Q3 and Q9 decide the shape.

Stage 1 changes no gate behaviour: it adds a write after an answer the tool already accepts, and a read verb.

## Technical Context

**Language/Version**: F# / .NET in `src/Agentic.Tool`, as in 014, 016 and 017.

**Primary Dependencies**: `Steps.fs` (the gate answer path of `step done`: the ledger entry, `ownerGateOfGateStep`), `RunGuard.fs` (gate ledger, attestation source), `MemoryPrior.fs` (`prior-work answer`), `Owner.fs` (`owner approve-reason`, assessments), `ReviewStore.fs` (verdict, findings), `Memory.fs` (feature of the project; `memoryOwner` is the model for the common-directory lookup), `Secrets.fs` (`scan`, `redact`), `Report.fs`.

**Storage**: the git common directory of the project: `<main>/.git/agentic/gate-decisions/records/<id>.json`, one file per record (Q7, decided 2026-12-18). Never committed (it is inside `.git`), shared by every worktree, kept when a worktree is removed. Not a git repository: `.agents/gate-decisions/records/`. This replaces the FR-003 path `_code_agent/<session>/decisions/`, which is per checkout and git-ignored (spec Q7).

**Testing**: xUnit in `tests/Agentic.Tool.Tests/GateRecordsTests.fs`; real temp git repositories with `git worktree add` / `remove`; synthetic fixtures; portable (CRLF-safe text, `/` in shown paths, ordinal sorting, `TestHelpers.deleteTree`).

**Constraints**: the tool cannot tell a human from an agent on a host without hooks, so `source` and `attestation` are recorded as observed, never as proof. A failed record write never blocks a gate. Agent-facing text is English.

## Constitution Check

- **Human review**: nothing here passes a gate; the record follows the human's answer.
- **Secrets**: the reason passes `Secrets.scan` and `redact` before it is written; the record holds references and hashes, not artifacts or chat text.
- **No lane ids in code**: the gate kind is read from the gate id's tail (`review-<kind>`, `prior-work`); the lane is stored as the workflow id the run names.
- **Public repository**: fixtures are synthetic; the store is outside the working tree.

## Decisions taken in this plan

- **Which answers are records**: the gate verdict at `step done` (`record: gate_verdict`), the `prior-work answer` (`prior_work_answer`: stop, extend or proceed, the stage 3 form Q9 mentions) and `owner approve-reason` (`approve_reason`). The last two are the human's own answers that a gate reads; the verdict record keeps the reason on file for the gate in `reason` and the prior-work answer in `recommendations`.
- **Source**: `chat` when the ledger source is `human-attested` (the prompt-submit hook saw the word in the chat), else `cli` (Q6). `arv` (FR-001 lists it) is not a gate answer source: an arv verdict is the review verdict file the human then answers on at the gate.
- **Attestation status** is kept as the ledger says it (`human-attested`, `unattested`) and `not_applicable` for a verb the human runs.
- **Gate kind**: `review-spec|plan|tasks|final` → `spec|plan|tasks|final`; `prior-work` → `prior_work`; `review-converge`, `review-security` → `review`; any other gate → `other`.
- **Idempotence**: a repeated `step done` for a gate already in the ledger writes nothing; on a run with no ledger (legacy) the engine run and gate key it.
- **Supersession**: `prior-work answer` and `approve-reason` can be given again; the new record names the previous one of the same session and gate (FR-003). A gate verdict is final in the ledger, so a restarted run gives a new record under a new engine run.

## Project Structure

```text
src/Agentic.Tool/GateRecords.fs   # new (after Memory.fs): record type, JSON, store location, append-only write, reason cleaning, read, filters, counts, report section, `gates decisions`
src/Agentic.Tool/GateCapture.fs   # new (after Owner.fs, before Steps.fs): builds the gate_verdict record from run records (saw, recommendations, reason)
src/Agentic.Tool/Steps.fs         # gate answer path only: one call after the ledger entry
src/Agentic.Tool/MemoryPrior.fs   # prior-work answer: one record
src/Agentic.Tool/Owner.fs         # approve-reason: one record
src/Agentic.Tool/Report.fs        # `## Gate decisions` section of `runs --report`
src/Agentic.Tool/Program.fs, Help.fs, scripts/gen-cli-docs.ps1, docs/reference/cli.md   # `gates` command
core/enforcement.yml              # rows gate-decision-recorded, -store-shared, -append-only, -no-secrets
tests/Agentic.Tool.Tests/GateRecordsTests.fs
```

## Record format (version 1)

One JSON file per record, indented, `\n` line ends: `version`, `id` (`gd-<utc time>-<8 hex>`), `record`, `gate`, `gate_kind`, `lane`, `run_key`, `engine_run`, `session`, `feature`, `task`, `saw[]` (`ref` with `/`, `sha256`), `recommendations[]` (one short line each: owner `not met` ids, reviewer verdict and findings by severity, prior-work check counts), `answer`, `reason`, `reason_redacted`, `source`, `attestation`, `at`, `supersedes`.

## Stage 1 — Record (built in this increment)

| FR | How | Status |
|----|-----|--------|
| FR-001 | records at all three human answers, on every lane (spike and micro included, Q5) | built; `step done` wiring not run through the spec-kit engine (partial) |
| FR-002 | `approve` against a recommendation needs the human's reason: over `not met` (017 Q-R9), over an open `blocker` or `major` finding at the final gate, over `duplicate` or `conflicts` prior work; one verb, `owner approve-reason`, now takes `prior-work` and the final gate's findings; the reason is read into the record | built (T012); refusal tested through `Steps.ownerGateRefusal`, not the spec-kit engine (partial) |
| FR-003 | append-only files in the common directory; supersedes | built; location changed by Q7 |
| FR-004 | `prior-work answer` and `owner approve-reason` write 016 `decision` entries; `approve-reason` now covers every answer against a recommendation | built (T013); the entry is written when the reason is given, not when the gate is answered (partial) |
| FR-001 (abandoned) | a gate that never got a verdict (`step close` with the gate open, an aborted engine run) is a `gate_abandoned` record, never an approve or reject | built (T015); only what reins sees (partial) |
| FR-005 | references and hashes; reason scanned and redacted | built (built-in patterns only) |

Reading: `reins gates decisions [--gate ID|KIND] [--since DATE] [--json]` and the `## Gate decisions` section of `runs <session> --report`.

## Stage 2 — Shadow predictions (outline, not started)

Needs a decision record to compare with, so it starts after stage 1 has real records. Pieces: the sealed prediction file and its hash (FR-006, FR-008); the predictor run with an independent brief (FR-007, role and tier: Q4); `agree|disagree|no_prediction` in the record (FR-009, which means a record version 2 or a second record naming the first, to keep records unedited); `gates agreement` (FR-010); the per-lane `gates.<kind>.mode` data (FR-011, default `human`). **Open**: Q4 (predictor role and tier), Q8 (how sealed on a chat host; likely `partial`), and Q1 only for the metrics windows.

## Stage 3 — Automation gate by gate (outline, not started)

Pieces: human-only `gates automate` and `gates manual` (FR-012, FR-017), thresholds as catalog data (FR-013), the auto pass rule and its `auto` source records (FR-014), the never-auto list (FR-015), audit sample and overrule (FR-016). What does not count (FR-013) is not in the decision record, which may be committed, but in the per-user list of 022 (`Pace.read`): a line names its record by the id (`Record`), and `Pace.hasLooked` says whether it counts as a look. The review gate is never marked itself, so its evidence is that of the rounds it rests on. A record without a line is not known, and must not be taken for one without haste. **Open**: Q1 (thresholds), Q2 (never-auto list), Q3 (audit share), Q9 (how an auto pass is attested and fits 017 FR-008, the human-only `prior-work answer` and the stop|extend|proceed form of "agent approve, human reject"). Nothing here starts before stage 2 has measured agreement.

## Open questions

Q1–Q4, Q8, Q9 of the spec stay open (stages 2 and 3). Q5, Q6, Q7 are decided (2026-12-18). New for stage 1: none blocking; see the partials in `tasks.md` (T012, T013, T014).
