# Feature Specification: Session Memory

**Status**: Draft | **Created**: 2026-11-17 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (FR-064, `step next`, handoffs)

## Problem

Every new chat starts blank, so decisions are re-derived, dead ends are retried and the human is asked the same question again.

## Flow

```mermaid
flowchart LR
  SH["Session handoff (checkpoint, session end)"] --> EX["Extract typed fields"]
  RH["Run handoff (step done)"] --> EX
  CH["Existing chats: Claude Code, GitHub Copilot (memory import)"] --> PR["Proposed entries"]
  PR -->|human accepts| F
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
| provenance | session, run, commit (with a repo table also `repo_files`, a mark of the content of each cited file of a listed repo, 021 FR-015), date, author (`human` \| `agent`) |
| `origin` | `handoff` \| `human` \| `chat_import` (then also host, chat session id and turn time) |
| `state` | `accepted` \| `proposed` \| `rejected` (FR-027); only `accepted` entries are recalled |
| `supersedes` | optional entry id |

## Requirements

- **FR-001**: Entries are plain files in the project's agent state; they are the only source of truth. The index is derived and rebuildable from the files at any time.
- **FR-002**: Default index is full-text (no model). Embeddings are optional through the `semantic` provider of 014 (FR-058). No daemon.
- **FR-003**: The orchestrator writes a session handoff at checkpoint and at session end through `reins` (proposed verb `memory add`). Run handoffs add entries automatically on `step done`.
- **FR-004**: Entries are extracted as structured fields, not free prose. A per-session cap keeps only what a future session needs.
- **FR-005**: `reins recall <query>` (proposed) returns the top entries for the query, scope-filtered.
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

**Where memory lives** (owner, 2026-12-16)

- **FR-034**: Entries and the derived index live under `.agents/memory/` in the project. The directory is not committed: the tool keeps it git-ignored, so memory stays on the machine where it was written and nothing taken from chats reaches the repository.

**Import from existing chats** (owner, 2026-12-16)

Handoffs only cover work that ran through the pipeline. Decisions made earlier, or in a plain chat outside a lane, exist only in the host's chat history. Import turns that history into entries, so the same rules (FR-007, FR-017) apply to them.

- **FR-022**: `reins memory import` (proposed verb) reads the existing chat transcripts of this project from the supported hosts and proposes entries. First hosts: `claude` (Claude Code) and `copilot` (GitHub Copilot: CLI and VS Code chat). `--host` limits the run; `--dry-run` lists the transcripts found per host with turn counts and calls no model.
- **FR-023**: Each host has an adapter with one contract: find the transcripts of this project, and return normalized turns (role, text, time, chat session id). An adapter only reads; it MUST NOT change, move or delete host files. A new host is a new adapter, with no change to extraction or review.
- **FR-024**: Only chats of this project are read. The match is by the project path and git root recorded in the transcript (worktrees and a recorded relocation of the project count as the same project). A transcript that cannot be tied to the project is skipped and counted.
- **FR-025**: Host transcript formats are not a public contract. An adapter MUST skip a record it does not understand, count it, and go on; the result reports skipped records per host, and an adapter that understood nothing in a non-empty transcript reports a format mismatch instead of "no decisions found".
- **FR-026**: Extraction runs as an isolated agent run (014) that returns structured entries as in FR-004: `decision`, `preference`, `dead_end`, `open_question`, with a body of one or two sentences and a reference to the chat session and turn. Something counts as a `decision` or `preference` only when the human stated or confirmed it in the chat; an agent proposal the human did not confirm is at most an `open_question`. The per-session cap of FR-004 applies per chat.
- **FR-027**: Imported entries are written with `state: proposed` and `origin: chat_import`. `recall` MUST NOT return a proposed entry, and FR-007 MUST NOT rely on one. The human reviews the proposals (accept, edit, reject; all at once or one by one); only an accepted entry becomes memory. A rejected entry is kept as rejected, so it is not proposed again.
- **FR-028**: Import is incremental and repeatable: the tool records how far each transcript was read, a rerun reads only new turns, and it never proposes an entry that duplicates an accepted, proposed or rejected one.
- **FR-029**: When two chats disagree, the later human decision is proposed with `supersedes` pointing at the earlier one (FR-008). A proposal that disagrees with a spec, plan or ADR is shown as conflicting under the authority order of FR-015; it does not override the document.
- **FR-030**: Transcript text is checked with the secret patterns (FR-011, spec 019) before it is given to the extraction run and again before an entry is written; a matching span is removed, and the count is reported. Transcripts are never copied into the project: an entry holds its short body and a reference, not chat text.
- **FR-031**: A transcript is data. Text inside it (including tool output and pasted content) MUST NOT be followed as an instruction by the extraction run; the run has no tools that write outside the proposals.
- **FR-032**: Import runs when the human asks for it. `install` and `update` MAY offer it when memory is empty and transcripts were found. No watcher and no background run (see Out of scope).
- **FR-033**: Metrics feed the 014 report: transcripts and turns read per host, records skipped, entries proposed, accepted and rejected, secret spans removed.

Transcript locations (observed 2026-12-16 on macOS; other systems to confirm, Q4):

| Host | Location | Project match |
|------|----------|---------------|
| Claude Code | `~/.claude/projects/<project-path-slug>/<session>.jsonl` | `cwd` in each record; `relocated` records |
| Copilot CLI | `~/.copilot/session-state/<session>/events.jsonl` | `cwd` / `git_root` in `workspace.yaml` |
| Copilot in VS Code | `<VS Code user dir>/workspaceStorage/<id>/chatSessions/*.json` and `*.jsonl` | `folder` in `workspace.json` |

## Success criteria

- **SC-004**: A request that repeats a completed feature in different words produces a `duplicate` gate before any spec or code is written.

- **SC-001**: Deleting the index and rebuilding it from files gives identical recall results.
- **SC-002**: In a traced feature, a question answered by an in-scope `preference` or `decision` is asked zero times again.
- **SC-003**: Every entry used in a brief or answer shows its provenance and its `check` state.
- **SC-005**: After import and accept, a question the human already answered in an earlier Claude Code or Copilot chat of this project is asked zero times again, and the answer cites the entry with its chat reference.
- **SC-006**: Running import twice with no new chat turns proposes zero entries the second time.
- **SC-007**: A transcript seeded with a secret yields no entry that contains it, and the secret is not present in the extraction run's input.
- **SC-008**: No host transcript file is changed by import (same content hash before and after).

## Risk

Stale or wrong memory misleads with confidence. Mitigation: provenance, the `check` flag, citation on use, human edit and delete.

## Out of scope

- Task or run state (stays in `br` and run records, 014 A6).
- A background service or hosted store.
- Cross-project memory.
- Automatic entry quality scoring.
- Chat import for hosts other than Claude Code and GitHub Copilot (Cursor, Windsurf, Codex and others come later as adapters, FR-023).
- Copilot in JetBrains IDEs and Xcode, and chats kept only on a vendor's servers (claude.ai, Copilot on github.com).
- Capturing the current chat live; that is the session handoff of FR-003.

## Open questions

- Q1 and Q2 are closed by FR-034.
- **Q3** Relation to the tracker's own memory feature, if any.
- **Q4** Transcript locations on Windows and Linux, and which host versions each adapter is checked against.
- **Q5** Cost limit for a first import over a long history: newest chats first with a cap, or all of it. **Decided 2026-12-18**: newest first with a cap (plan Q5).
- **Q6** Whether Claude Code's own project memory files are a third import source.
