# Feature Specification: No Agent Work Outside a Lane

**Status**: Draft | **Created**: 2026-12-29 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (lanes, hooks), [020](../020-project-dashboard/spec.md) (dashboard), [022](../022-approvals/spec.md) (who sent a message), [023](../023-step-sessions/spec.md) (chats)

## Problem

The hooks guard code only while a run of `reins` is in progress. Without one they stand down, so that a person who uses the host normally is not blocked. An agent that starts no session therefore changes code freely: no session, no gate, no usage, nothing in the dashboard. That happened in real work (owner, 2026-12-29).

Two more things push an agent past the pipeline. The smallest lane asks the human three times (lane, spec, result), which is too much for a typo. And in a workspace that never had a session the hooks say nothing at all.

## Decisions (owner, 2026-12-29)

- Every change of an agent goes through a lane, a small one through `micro`.
- The agent opens `micro` by itself. The human approves once: the finished change.
- A bypass is the human's and holds for one chat. Every new chat begins under control.

## Requirements

### The rule

- **FR-001**: `orchestration.lane_only: true` in `pipeline.manifest.json` switches the rule on for a workspace and its session copies. Absent or false: everything is as before. `reins lane-only on` and `off` write it; both are the human's (blocked from Bash, always). A value that is no boolean counts as on, and `verify` fails for it.
- **FR-002**: With the rule on, and with no run on agent steps and no legacy run in progress in the workspace, `pre-edit` blocks an edit (exit 2) by the main chat and by every subagent. It is judged in the workspace folder and in every listed repo, also one behind a link. Not blocked: a file outside of them, a file that git ignores there, `_code_agent/`, `specs/` and `.agents/`. A new file that git does not know yet is blocked, unlike in the rule of 014. `pipeline.manifest.json`, `.claude/settings.json` and `.claude/settings.local.json` are blocked also when git ignores them, so an agent cannot take the rule away.
- **FR-003**: `pre-bash` blocks, in the same state, a command that writes such a file in a form that `Secrets.writesInto` knows. Of `reins`, `git` and `br` only a redirect into such a file counts. It is a check on the text of a command and no wall, as in 014 and 023.
- **FR-004**: The message of a block says what to do and is short: small change, open a session with the lane `micro` yourself, by `.agents/agents/coordinator.md`; larger, propose a lane; the human alone can free this chat, and how. While a run is in progress the messages of 014 stay.
- **FR-005**: `session-start` says the rule in one or two lines to a chat of such a workspace, also when it never had a session. The session of a card is not told.
- **FR-006**: While a run is in progress the rules of 014 and 023 decide alone, and a bypass loosens none of them. The checks for secrets, the per-user state and records of decisions hold always.

### The bypass

- **FR-007**: In Claude Code the human types `reins off` as the whole message (any case, a full stop allowed). It counts under the conditions of an answer to a gate: no agent, not the session of a card, no notice, no message of another session, typed by the human as far as the host says. `reins on` ends it. The hook says in one line what became of it.
- **FR-008**: Who sent the message is looked up in the file of the chat (`ChatOrigin`) before the bypass is first used. Only `Human` counts. For anything else the edit stays blocked and the message names the command of FR-009.
- **FR-009**: `reins lane-only bypass --chat ID [--target DIR]` does the same in a terminal, `reins lane-only end --chat ID` ends it. This is the only way for a chat of Copilot, whose messages prove nothing (023 FR-018). The message of a block gives the command with the id of this chat. Both are the human's, blocked from Bash always.
- **FR-010**: The bypass is kept per workspace and chat in the per-user state, where no agent writes: `runs/<project>/.lane-only/<chat>.json`. It covers the subagents of the chat, which have its id. A new chat, a fork, a chat after `/clear`, a session that an agent starts and a chat in another workspace have none. A resumed chat keeps it.
- **FR-011**: `CronCreate`, `ScheduleWakeup` and a Bash command that starts or feeds a chat are blocked when their text holds `reins off`, with the rule on.
- **FR-012**: With a bypass, `post-tool` notes each file that an edit tool changed (path in the workspace, no content), at most 200 for a chat; more are counted.

### Micro

- **FR-013**: The gate `review-spec` leaves `pipeline-micro`. `review-impl` is its one gate and shows the short spec with the change. A run that began before keeps its copy of the workflow and both gates.
- **FR-014**: `lane.yml` gets the optional field `self_start` (default false), true for `micro` only. For such a lane the agent may confirm the lane by itself: `lane_status=confirmed`, `flow=micro`, `lane_decision_source=agent_self_start`. It says so to the human in one line and goes on. `step next` refuses `agent_self_start` for a lane without the field.
- **FR-015**: `micro` is for what its `when` says. The coordinator does not open it for a change of API, data, infrastructure or auth, or one it expects in more than three files; then it proposes a lane as before. When a session with `agent_self_start` changed more than three files outside of tests, `_code_agent/` and `specs/`, the card of `review-impl` says so in a `WARN`, so the human decides knowingly.

### To be seen

- **FR-016**: The hub document has for each workspace `lane_only` (boolean) and `bypasses`: chat (its first 8 characters), host, begun, ended or null, how it was given (`chat` or `terminal`), count of files and the paths. The page of the workspace shows them under "Work outside the pipeline", newest first; the card of the workspace on the first page names an open bypass. A workspace with the rule off says so there in one line.

## Gaps

- Gemini, OpenCode, Cursor and Windsurf have no hooks of `reins`. Copilot runs them only in a folder the human trusts, and it was not tried in the Copilot app.
- A chat that stands in another folder and names a file of the workspace by its full path is not seen.
- `git` can change files too, the manifest included (`checkout`, `restore`, `apply`).
- A script that writes files, a build tool or a program in another language is not seen by the check on a command.
- With no session open, git shows what changed and `reins` does not: the dashboard shows only what a bypass let through.

## Success criteria

- **SC-001**: In a workspace with the rule on and no session, an edit by the main chat, by a subagent and by a chat of Copilot is blocked, of a tracked and of a new file; one with the rule off is not.
- **SC-002**: `reins off` frees that chat and no other; a message that a program sent frees none.
- **SC-003**: A `micro` run that the agent opened reaches its end with one answer of the human.
