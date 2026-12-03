# Feature Specification: Session Memory

**Status**: Draft | **Created**: 2026-11-17 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (FR-064, `step next`, handoffs)

## Problem

Every new chat starts blank, so decisions are re-derived, dead ends are retried and the human is asked the same question again.

## Flow

```mermaid
flowchart LR
  SH["Session handoff (checkpoint, session end)"] --> EX["Extract typed fields"]
  RH["Run handoff (step done)"] --> EX
  EX --> F["Entry files (source of truth)"]
  F --> IX["Derived index (rebuildable)"]
  D["Documents: spec, plan, glossary, ADR (by section)"] --> IX
  SH --> IX
  RH --> IX
  IX --> R["recall"]
  R --> B["Brief (step next, within budget)"]
  R --> Q["Before asking the human"]
```

## Entry

| Field | Rule |
|-------|------|
| `type` | `decision` \| `fact` \| `dead_end` (tried and failed, with why) \| `preference` (how the owner wants things done) \| `open_question` |
| body | One or two sentences |
| `scope` | `project` \| `feature` \| `session` |
| provenance | session, run, commit, date, author (`human` \| `agent`) |
| `supersedes` | optional entry id |

## Requirements

- **FR-001**: Entries are plain files in the project's agent state; they are the only source of truth. The index is derived and rebuildable from the files at any time.
- **FR-002**: Default index is full-text (no model). Embeddings are optional through the `semantic` provider of 014 (FR-058). No daemon.
- **FR-003**: The orchestrator writes a session handoff at checkpoint and at session end through `agentic-tool` (proposed verb `memory add`). Run handoffs add entries automatically on `step done`.
- **FR-004**: Entries are extracted as structured fields, not free prose. A per-session cap keeps only what a future session needs.
- **FR-005**: `agentic-tool recall <query>` (proposed) returns the top entries for the query, scope-filtered.
- **FR-006**: `step next` adds the top relevant entries to the brief by path, within the brief budget (014 FR-045).
- **FR-007**: The orchestrator MUST recall before asking the human a question, MUST NOT re-ask what a `preference` or `decision` entry in scope already answers, and MUST cite an entry it relies on.
- **FR-008**: Superseded entries are kept and marked, never deleted.
- **FR-009**: An entry tied to a commit is flagged `check` when files it cites have changed.
- **FR-010**: The human can list, edit and delete entries.
- **FR-011**: Writes containing secrets or credentials are rejected by pattern.
- **FR-012**: Metrics feed the 014 report: recall hits per session, repeated-question count, stale entries used.

**One index, separate stores** (owner, 2026-11-24)

- **FR-013**: Documents (spec, plan, tasks, glossary, ADR) and handoffs (run, session) stay in their own stores with their own lifecycle; nothing is copied between them. They are one kind of thing for search: a single index and a single `recall` cover both, plus the entries of FR-001.
- **FR-014**: Every index record carries `source`: `spec` | `plan` | `tasks` | `glossary` | `adr` | `run_handoff` | `session_handoff` | `entry`, with a path and, for documents, the section heading. Documents are indexed by section reference; the text stays in the file.
- **FR-015**: `recall` can filter by `source`, and its result shows the source of every hit. When hits disagree, the order of authority is: spec, plan and ADR, then entries, then handoffs; the result marks the lower one as conflicting instead of hiding it.
- **FR-016**: A document section is re-indexed when its file changes; a handoff is indexed once, when `step done` accepts it or the session handoff is written.

**Prior-work check** (owner, 2026-11-24; mandatory, enforced by the tool)

- **FR-017**: Before the first step of a lane, the tool MUST run `recall` with the request text over all sources (FR-014) and put the top hits into the brief of the requirements step as "possible prior work", by path, within the brief budget. No hits is stated explicitly.
- **FR-018**: The requirements handoff MUST carry `prior_work[]`: one item per hit shown, with a verdict `duplicate` | `extends` | `conflicts` | `unrelated` and a one-line reason in business terms. `step done` MUST refuse a handoff that omits a shown hit.
- **FR-019**: A `duplicate` or `conflicts` verdict MUST stop the lane with a gate: the human sees the earlier work (path, date, status) and chooses stop, extend the earlier work, or proceed anyway. The answer is recorded as an entry of type `decision`.
- **FR-020**: The match is by business meaning, not by wording: candidates come from the index (full-text by default, the `semantic` provider when configured), and the verdict is given by the requirements role, which runs at the `strong` tier (014 FR-088). The report shows how many candidates each provider returned.
- **FR-021**: The same check runs per task before an implement step, over code (014 code map and code search) instead of documents: the brief lists existing code that may already do the job, and the handoff states reuse, extend or new for each.

## Success criteria

- **SC-004**: A request that repeats a completed feature in different words produces a `duplicate` gate before any spec or code is written.

- **SC-001**: Deleting the index and rebuilding it from files gives identical recall results.
- **SC-002**: In a traced feature, a question answered by an in-scope `preference` or `decision` is asked zero times again.
- **SC-003**: Every entry used in a brief or answer shows its provenance and its `check` state.

## Risk

Stale or wrong memory misleads with confidence. Mitigation: provenance, the `check` flag, citation on use, human edit and delete.

## Out of scope

- Task or run state (stays in `br` and run records, 014 A6).
- A background service or hosted store.
- Cross-project memory.
- Automatic entry quality scoring.

## Open questions

- **Q1** Where the files live: `_code_agent/memory/` or `.agents/memory/`.
- **Q2** Committed or git-ignored by default.
- **Q3** Relation to the tracker's own memory feature, if any.
