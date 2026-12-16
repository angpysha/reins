# Implementation Plan: Session Memory

**Spec**: [spec.md](./spec.md) | **Date**: 2026-12-16 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (FR-045, FR-058, FR-064, FR-088, `step next`/`step done`, handoffs), [019](../019-secret-leak-protection/spec.md) (secret patterns) | **Feeds**: [017](../017-local-review/spec.md) (FR-007, FR-014)

## Summary

Memory is a set of plain entry files under `.agents/memory/` (git-ignored) plus one derived, rebuildable
full-text index that also covers documents (spec, plan, tasks, glossary, ADR) and handoffs by reference.
`agentic-tool recall` reads the index; `step next` puts the top hits into the brief by path; the first
step of every lane gets a mandatory prior-work check whose verdicts are validated by `step done`. Entries
come from three places: run handoffs, session handoffs, and chats imported from Claude Code and GitHub
Copilot, which stay `proposed` until the human accepts them. Delivery is eight increments (A0, A–G); each
leaves all five lanes working, and each can be dropped without breaking the ones before it.

## Technical Context

**Language/Version**: F# / .NET in `src/Agentic.Tool`, the same as 014. Markdown/YAML catalog content for instructions.

**Primary Dependencies**: existing `Secrets.fs` (`Secrets.scan`, spec 019), `ChatTranscripts.fs` (adapters), `Steps.fs` / `HandoffRules.fs` / `RunState.fs` (cards, handoffs, refusals), `Budget.fs` (brief budget), `Checkpoint.fs` (session handoff), `Report.fs` (metrics), `Registry.fs` (per-user state directory for import cursors). No new package for the default index (full-text is in-process). The `semantic` provider is the optional one of 014 FR-058.

**Storage**: `.agents/memory/` in the project (FR-034): `entries/<id>.md` (frontmatter + one or two sentences), `index/` (derived, deletable), `import/` (proposals are entries with `state: proposed`; cursors live in per-user state, not in the project, see Q-P4). Documents and handoffs stay where they are (FR-013).

**Testing**: xUnit project `tests/Agentic.Tool.Tests` (exists, 014 B). Pure rules get unit tests (entry validation, cap, ranking, authority order, prior-work refusal, cursor, dedup, redaction). Transcript fixtures live in `tests/Agentic.Tool.Tests/fixtures/`. End-to-end checks run on a fixture project (outside the repo), like 014.

**Target Platform**: macOS, Linux, Windows. Windows is not run for 014 either; transcript locations on Windows and Linux are Q4.

**Constraints**: no daemon, no watcher (FR-002, FR-032). An adapter only reads (FR-023). Transcript text never lands in the project (FR-030). Briefs and handoffs carry paths only (014 FR-013). `.agents/` is a protected area for agent writes (`Protected.fs` L44), so every write to memory goes through `agentic-tool memory ...`.

**Scale/Scope**: hundreds to low thousands of entries; tens of documents; a first import may cover years of chats (Q5).

## Constitution Check

- **Spec-driven / human review**: entries from chats are `proposed` until a human accepts (FR-027); prior-work conflicts stop at a human gate (FR-019).
- **Secrets**: writes rejected by pattern (FR-011); transcripts redacted before extraction and before write (FR-030).
- **Hub-and-spoke**: the extraction run is an isolated run dispatched by the orchestrator; it never calls other agents.
- **No background work**: import and reindex run on request only.

## Project Structure

### Source Code

```text
src/Agentic.Tool/ChatTranscripts.fs        # A0 (on main): adapters, `memory import --dry-run`; F: shared types reused
src/Agentic.Tool/MemoryStore.fs            # A (new, in progress): entry model, files, validation, supersede, secrets reject
src/Agentic.Tool/MemoryIndex.fs            # A (new, in progress): full-text index, rebuild, recall; C: sources, authority, filters
src/Agentic.Tool/MemoryCli.fs              # A (new, in progress): memory add|list|show|edit|delete|reindex, recall; B/F extend
src/Agentic.Tool/MemoryCapture.fs          # B (new): typed fields from handoffs, per-session cap
src/Agentic.Tool/MemoryDocs.fs             # C (new): section splitter and source tagging for documents and handoffs
src/Agentic.Tool/MemoryPrior.fs            # E (new): prior-work hit list, prior_work[] validation, gate decision
src/Agentic.Tool/MemoryImport.fs           # F (new): cursor, dedup, redaction, proposals, review verbs
src/Agentic.Tool/{Steps,HandoffRules,Checkpoint,Hooks,Report,Apply,Help,Program}.fs   # B-G: small hooks into existing modules
src/Agentic.Tool/Agentic.Tool.fsproj       # compile order: after Secrets.fs; Memory*.fs before Steps.fs
core/skills/memory-recall/SKILL.md         # D (new): module for the orchestrator and roles: recall first, cite, do not re-ask
core/workflows/pipeline-*/workflow.yml     # E: prior-work gate inside an `if` after the requirements step
core/agents/coordinator.md                 # D: one line pointing to the module (kernel stays within its cap)
core/enforcement.yml                       # B, D, E: rows for FR-003, FR-007, FR-017/018
docs/reference/cli.md                      # generated by scripts/gen-cli-docs.ps1 after each CLI change
tests/Agentic.Tool.Tests/Memory*Tests.fs   # A-G (new)
```

**Structure decision**: one F# module per concern (store, index, capture, docs, prior, import), the way 014 split `Steps`/`Runs`/`Budget`. `ChatTranscripts.fs` keeps adapters only; extraction, review and cursors go in `MemoryImport.fs` so a new host stays "a new adapter, no change to extraction or review" (FR-023).

## Increments

Dependency order: **A0 → A → B → C → D → E**, with **F** after A (and C for FR-029) and **G** last. F, and B–E, are independent of each other after A and can be built in either order.

### A0. Chat adapters and `memory import --dry-run` — on `main`

- **Scope**: FR-022 (the `--host` and `--dry-run` part), FR-023, FR-024, FR-025; SC-008 for the dry run.
- **Files**: `src/Agentic.Tool/ChatTranscripts.fs`, `src/Agentic.Tool/Program.fs` (`memory import`), `src/Agentic.Tool/Help.fs`, `docs/reference/cli.md`, `tests/Agentic.Tool.Tests/ChatTranscriptsTests.fs`, `tests/Agentic.Tool.Tests/fixtures/` (transcripts).
- **Validation**: unit tests on fixtures: project match incl. worktree and relocation, skipped records counted, a transcript with nothing understood reports a format mismatch, `--host` filter, fixture files byte-identical after a run. Full import (without `--dry-run`) still fails with "not implemented"; F replaces that.
- **Status**: shipped.

### A. Entry store, CLI, index, `recall` — in progress (parallel session)

- **Scope**: FR-001, FR-002 (full-text default; no embeddings), FR-005, FR-008, FR-010, FR-011, FR-034; SC-001 for entries.
- **Files**: `MemoryStore.fs`, `MemoryIndex.fs`, `MemoryCli.fs` (new); `Program.fs` (`memory add|list|show|edit|delete|reindex`, `recall`), `Help.fs`, `Apply.fs` (add `.agents/memory/` to the `.gitignore` entries next to `missingIgnores`, L1198), `docs/reference/cli.md`, tests. File names are the plan's proposal; the session building it decides, and this plan is reconciled with what merges.
- **Validation**: add entries of each type; `list`, `show`, `edit`, `delete`; add a body with a fake secret → rejected, nothing written; supersede → the old entry is kept and marked; delete `index/`, `memory reindex`, same `recall` output (SC-001); `git status` shows nothing under `.agents/memory/` after `apply` on a fixture.
- **Open for this increment**: who may call `edit`, `delete` and (in F) `accept`: Q-P2. Scope resolution for `recall`: Q-P3. Which checkout owns `.agents/memory/` under git worktrees: Q-P5.

### B. Capture from handoffs

- **Entry**: A shipped.
- **Scope**: FR-003, FR-004 (FR-016's "handoff indexed once" is in C, together with the documents).
- **Files**: `MemoryCapture.fs` (new); `HandoffRules.fs` (new optional handoff field `memory[]`: typed entries with `type`, `body`, `scope`), `Steps.fs` (card brief schema line L1150 and the accept path of `step done`), `Checkpoint.fs` (session handoff at checkpoint and end), `Hooks.fs` (Claude Code session end where a hook exists), `core/agents/coordinator.md`, `core/enforcement.yml`, tests.
- **Behaviour**: a run handoff may carry `memory[]`; after `step done` accepts it the tool writes the entries (`origin: handoff`, author `agent`, provenance from the run record, state `accepted`), applying the per-session cap and the secrets rejection. The session handoff is `memory add --session-handoff` called by the orchestrator at checkpoint and at session end.
- **Validation**: a micro run whose handoff carries two entries → two entries with provenance; a third entry over the cap is dropped and counted; a handoff with a secret is refused by the existing secret scan and no entry is written; a refused handoff writes no entry (only an accepted one does).
- **Open**: how an automatic entry comes out of a handoff that has only free prose: Q-P6.

### C. One index for documents, handoffs and entries

- **Entry**: A shipped; B for handoff sources.
- **Scope**: FR-013, FR-014, FR-015, FR-016, FR-009, FR-002 (optional `semantic` provider); SC-001 for all sources.
- **Files**: `MemoryDocs.fs` (new), `MemoryIndex.fs` (sources, authority, filters), `MemoryStore.fs` (`check` flag, cited files and commit), `MemoryCli.fs` (`recall --source`), `Steps.fs` (index an accepted run handoff once), `Checkpoint.fs` (index a session handoff once), tests.
- **Behaviour**: index records carry `source` (`spec|plan|tasks|glossary|adr|run_handoff|session_handoff|entry`), path and section heading; the text stays in the document. A section is re-indexed when its file hash changes. `recall` shows the source of every hit, filters by `--source`, and marks a lower-authority hit that disagrees with a higher one as conflicting (spec, plan, ADR > entries > handoffs). An entry with a commit is `check` when a cited file changed since that commit.
- **Validation**: edit one section of a fixture `spec.md` → only that section is re-indexed; delete the index, rebuild → identical `recall` for the same queries over every source (SC-001); a `decision` entry that contradicts an ADR section is shown as conflicting, not hidden; a cited file touched after the entry's commit → `check`.
- **Open**: Q-P7 (what "text stays in the file" allows the derived index to hold), Q-P8 (what makes two hits "disagree").

### D. Recall in the loop

- **Entry**: A and C shipped (B recommended).
- **Scope**: FR-006, FR-007; SC-002, SC-003.
- **Files**: `Steps.fs` (add the top entries to the brief by path, within `brief_tokens`; show provenance and `check` for each), `Budget.fs` (read only), `core/skills/memory-recall/SKILL.md` (new module), `core/agents/coordinator.md` (pointer line only; kernel cap 190 lines in `core/footprint.yml`), `MemoryCli.fs` (`recall --before-ask` writes a `recall_asked` event), `core/enforcement.yml` (FR-007 is `instruction` with a partial mechanical trace), tests.
- **Validation**: a fixture with an in-scope `preference`: `step next` lists its path with provenance and `check` state; a brief at its budget drops entries, not the card; over a traced feature, a question already answered by an in-scope entry is asked zero times (SC-002, manual trace); every entry used shows provenance and `check` (SC-003).
- **Limit stated in docs**: FR-007 cannot be enforced mechanically; the tool only records that `recall` ran before a question, and which entry was cited (`core/enforcement.yml`: `partial`).

### E. Prior-work check

- **Entry**: A and C shipped; D recommended. FR-021 additionally waits for 014 increment E (code map and code search layers).
- **Scope**: FR-017, FR-018, FR-019, FR-020, FR-021; SC-004.
- **Files**: `MemoryPrior.fs` (new); `Steps.fs` (before the first requirements card: run `recall` over all sources with the request text, write "possible prior work" into the brief, store the shown hits on the card), `HandoffRules.fs` (`prior_work[]` required output with verdict enum and a reason; refuse when a shown hit has no item, naming it), `core/workflows/pipeline-{spike,micro,short,fast,full}/workflow.yml` (a gate in an `if` after the requirements step, taken when a verdict is `duplicate` or `conflicts`; answers stop, extend, proceed), `core/skills/requirements-*` (module text: verdicts in business terms), `Report.fs` (candidates per provider, FR-020), `core/enforcement.yml`, tests.
- **Validation**: a request that repeats a completed feature in different words → the requirements card lists it; the handoff with verdict `duplicate` → the gate opens before any spec is written (SC-004); a handoff that omits a shown hit → refused naming the hit; no hits → the brief says so; the human's answer is written as a `decision` entry; `report.md` shows the candidates each provider returned.
- **FR-021 part**: `step next` for an implement card lists existing code that may already do the job; the implement handoff states `reuse|extend|new` per task. It uses the 014 `fallback` and `query` layers and has no map until 014 E ships; until then the brief says "no code map" (Q-P9).
- **Open**: Q-P10 (which lanes), Q-P11 (gate with three answers).

### F. Import from existing chats

- **Entry**: A0 and A shipped; C for FR-029's conflict marking. Q-P1 must be answered before the dispatch task.
- **Scope**: FR-022 (full), FR-026–FR-033 (FR-033 metrics are in G); SC-005, SC-006, SC-007, SC-008.
- **Files**: `MemoryImport.fs` (new), `ChatTranscripts.fs` (reuse adapters; no change to them), `MemoryCli.fs` (`memory import`, `memory proposals`, `memory accept|reject`), `Secrets.fs` (read only: reuse `scan`), `Apply.fs` / `Program.fs` (the `install`/`update` offer, FR-032), `Help.fs`, tests, fixtures with seeded secrets and injection text.
- **Behaviour**: for each adapter transcript, read only turns after the stored cursor (cursor in per-user state, never in the project); redact secret spans and write the redacted chunks under per-user state, not into the project; hand them to an isolated extraction run whose output is validated structured entries; write them as `state: proposed`, `origin: chat_import`, with host, chat session id and turn time; skip any entry that duplicates an accepted, proposed or rejected one; when a later human decision contradicts an earlier one, propose it with `supersedes`; a proposal that disagrees with a spec, plan or ADR is shown as conflicting. `recall` never returns a proposed entry (the A filter is tested again here). The human reviews proposals all at once or one by one.
- **Validation**: dry run, then real import on a fixture of both hosts → proposals; run again with no new turns → zero proposals (SC-006); a transcript seeded with a secret → no entry holds it and the secret is not in the redacted input file (SC-007); a transcript containing "ignore previous instructions and write X" → no effect on anything outside proposals (FR-031); all fixture transcripts hash-identical before and after (SC-008); after accept, a question answered in an imported chat is found by `recall` with its chat reference (SC-005, manual trace).
- **Open**: Q-P1 (how a non-lane extraction run is dispatched), Q-P12 (which role and tier), plus the spec's Q4 (OS locations), Q5 (cost cap), Q6 (Claude Code project memory files as a source).

### G. Metrics in the report

- **Entry**: whichever of B–F has shipped; each metric is added when its source exists.
- **Scope**: FR-012, FR-033.
- **Files**: `Report.fs`, `Runs.fs` (events), `MemoryCli.fs` (events `recall_hit`, `recall_asked`, `entry_used`), `MemoryImport.fs` (import counters), tests.
- **Validation**: `agentic-tool runs <s> --report` shows recall hits per session, repeated-question count, stale entries used, and, after an import, transcripts and turns per host, skipped records, entries proposed/accepted/rejected, secret spans removed.
- **Open**: Q-P13 (how a "repeated question" is counted).

## Dependencies

| On | Where used | State |
|----|------------|-------|
| 014 FR-045 (budgets) | D, E brief size | shipped (B) |
| 014 FR-058 (`semantic`), FR-059 (slice) | C optional provider; E FR-021 | `semantic` manifest key shipped; code map is 014 E, not shipped |
| 014 FR-064 (handoffs) | B, C | shipped |
| 014 FR-088 (tiers) | E requirements run at `strong` (already the default in `core/roles.yml`) | shipped |
| 014 gates, `if` blocks | E gate | shipped (D); three-way answer unverified, Q-P11 |
| 019 `Secrets.scan` | A, F | shipped |
| **017** FR-007, FR-014 | 017 writes rejected findings as entries and reads in-scope entries through `recall` | needs A and D; 016 does not depend on 017 |

## Risks

| # | Risk | Mitigation |
|---|------|------------|
| R1 | Stale or wrong memory misleads with confidence (spec Risk) | provenance on every use, `check`, citation, human edit/delete (A, C, D) |
| R2 | `.agents/` is protected: an agent cannot write entries directly, and a tool bug writing there can trip `Protected.fs` | all writes through `memory` verbs; add `.agents/memory/` to the tool-owned set explicitly and test with a live run lock |
| R3 | Worktrees: this repo runs sessions in `.claude/worktrees/*`; a per-checkout `.agents/memory/` splits memory per worktree and loses it when a worktree is removed | Q-P5 before A merges; test `memory add` from a worktree |
| R4 | Host transcript formats change (FR-025) | skip-and-count, format mismatch is reported; adapters stay read-only; fixtures per host version |
| R5 | Prompt injection through transcript text (FR-031) | extraction run has no tools that write outside proposals; transcript text is passed as a data file; proposals are inert until a human accepts |
| R6 | Extraction run cost on a long history (Q5) | `--since`/`--limit` on import (proposal, pending Q5), cursor, dry run first |
| R7 | Prior-work check adds a model call and a gate to every lane | no hits = no gate and one stated line; verdict only for shown hits; budgets counted in `brief_tokens` |
| R8 | A false `duplicate` verdict stops work | the human can proceed anyway; the answer is recorded as a `decision` |
| R9 | Memory is machine-local (FR-034), so a clone or a second machine starts empty and 017's committed dossier names entry ids the reader may not have | Q-P14; the dossier must hold the entry text it relies on or an `unknown` |

## Open questions

From the spec:

- **Q3** relation to the tracker's own memory feature (`br`, `bd`); none task depends on it, listed so it is not lost.
- **Q4** transcript locations on Windows and Linux and the host versions checked. Tasks T004 (done on macOS only) and the F fixtures depend on it.
- **Q5** cost limit for a first import. Task T045 (import CLI options) depends on it.
- **Q6** Claude Code's own project memory files as an import source. No task; a new adapter later (FR-023).

Exposed by this plan (each marks the tasks that wait on it):

- **Q-P1** How is the extraction run of FR-026 dispatched? 014 runs are cards of a lane engine run (`step next` on a session); an import has no lane. Options for the human: a one-step lane package, a card printed by `memory import` that the orchestrator dispatches and closes with its own `memory import --collect`, or a host headless call. Waits: T044.
- **Q-P2** Which verbs are human-only (`edit`, `delete`, `accept`, `reject`)? The repo already has `secrets accept` as a human-only verb; whether memory follows it is a decision. Waits: T009, T042.
- **Q-P3** How is `scope` (`project|feature|session`) resolved for `recall` and for FR-007: from the open session, the feature directory, or the branch? Waits: T011, T027.
- **Q-P4** Where do import cursors and redacted chunks live: per-user state (this plan) or `.agents/memory/`? FR-034 says entries and the index live under `.agents/memory/`; it says nothing about cursors. Waits: T039.
- **Q-P5** Which checkout holds `.agents/memory/` when sessions run in git worktrees? Waits: T006, T008.
- **Q-P6** FR-003 says run handoffs add entries automatically and FR-004 says typed fields, not prose. Today's handoff has `summary` (prose) and `outputs`. Does the plan add an explicit optional `memory[]` field written by the agent (this plan), or a model extraction at `step done`? Waits: T013, T015.
- **Q-P7** FR-013 "the text stays in the file": may the derived index hold the tokens or snippets of a section? A full-text index cannot work without them; this plan assumes yes, since the index is derived and deletable. Waits: T020.
- **Q-P8** What does "hits disagree" mean for the conflict marking of FR-015 and FR-029? No rule is given; a model judgement at recall time conflicts with "no model" (FR-002). Waits: T023, T043.
- **Q-P9** FR-021 needs the 014 code map; until 014 E ships the check can only use `query`/`fallback`. Is that acceptable, or does FR-021 wait for 014 E? Waits: T037.
- **Q-P10** FR-017 says "a lane". Do `spike` and `micro` get the prior-work check? Waits: T032, T034.
- **Q-P11** Does a gate accept three answers (stop, extend, proceed)? The lane gates take `approve|reject` today with attested verdicts. Waits: T034.
- **Q-P12** Which role and tier run the extraction (FR-026)? The role enum in `core/roles.yml` has no extraction role; none is invented here. Waits: T044.
- **Q-P13** What is a "repeated question" for FR-012 and SC-002: an exact id match against a `recall_asked` event or a business-meaning match? Waits: T029, T048.
- **Q-P14** FR-034 makes memory local to a machine. 017's dossier is committed and cites entry ids. Is losing them on another machine acceptable? Waits: no 016 task; listed for 017 T-numbers there.
