# Feature Specification: Gate Learning

**Status**: Draft | **Created**: 2026-12-17 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (lane gates), [016](../016-session-memory/spec.md), [017](../017-local-review/spec.md) (FR-008, FR-011 independence), [007](../007-basic-session-ui/spec.md) (dashboard, later)

## Problem

The owner wants the pipeline to become a "dark factory": features delivered without a human at every gate. Removing the human up front would ship decisions nobody has shown to be right. Today every gate (spec, plan, tasks, review, prior work, final) waits for the human, and the human's answers are kept only as gate outcomes in run records, with no link to what the agents recommended at that moment. There is no evidence of how often the agents would have decided as the human did.

Goal (owner, 2026-12-17): first teach the pipeline on the owner's own gate decisions, then add automation gate by gate, only where the evidence shows the agents decide as the owner does.

## Flow

```mermaid
flowchart LR
  G["Human gate opens"] --> P["Predictor run: sealed prediction"]
  P --> H["Human answers (prediction hidden)"]
  H --> R["Decision record: answer, reason, recommendations, prediction"]
  R --> M["Agreement per gate and lane"]
  R --> E["Disagreement with reason: memory entry (016)"]
  E --> P
  M --> S{"Owner switches the gate to auto?"}
  S -->|"no"| G
  S -->|"yes, thresholds met"| A["Auto gate: confident approve passes, anything else goes to the human"]
  A --> AU["Audit sample and overrule"]
  AU -->|"overruled"| G
```

## Stage 1: Record every human decision

- **FR-001**: Each answer to a human gate writes one decision record, by the tool only. It holds:
  - the lane, gate id and gate kind (`spec`, `plan`, `tasks`, `review`, `prior_work`, `final`, other);
  - the feature, session and run;
  - the content hashes of the artifacts the gate judges;
  - what the agents recommended at that moment: the owner assessment (017 FR-017), the reviewer's findings by severity, and the prior-work verdicts (016 FR-018);
  - the human's answer, the human's reason, the source (`cli`, `arv`, `chat`) and the time.
- **FR-002**: A reason is optional on an answer that follows every recommendation and required on an answer that goes against one (for example, `approve` over a `not met` scenario or an open `blocker` finding). The 017 Q-R9 verb takes it.
- **FR-003**: Decision records live with the run records of the project (`_code_agent/<session>/decisions/`). They are never edited; a corrected answer is a new record that names the one it supersedes.
- **FR-004**: A decision that goes against a recommendation, together with its reason, becomes a 016 memory entry (`decision` or `preference`, scope `project`, origin `human`) so later briefs and predictions recall it.
- **FR-005**: Records carry no chat text and no secrets; the reason passes the 016 secret check before it is written.

## Stage 2: Shadow predictions

- **FR-006**: When a human gate opens, a predictor run writes a prediction before the human sees the gate card: answer, confidence (`low` \| `medium` \| `high`), and at most three reasons, each citing an artifact `file:line`, a finding id or a memory entry id.
- **FR-007**: The predictor is independent in the sense of 017 FR-011: it is not a run that produced any artifact the gate judges. Its brief holds the gate's inputs and a recall of the owner's past decisions at the same gate kind (FR-004), never the implementer's summary.
- **FR-008**: The prediction is sealed: the tool stores it and its hash, and the gate card does not show it. It is revealed next to the human's answer only after the decision record exists, so it cannot anchor the human.
- **FR-009**: After each decision the tool compares prediction and answer and stores the result in the decision record (`agree` \| `disagree` \| `no_prediction`).
- **FR-010**: `reins gates agreement [--lane L] [--gate G] [--last N]` (proposed) prints agreement per gate kind and lane: decisions, agreement rate, disagreements by direction (agent approve and human reject is reported apart from the reverse), and the most recent disagreements with the human's reason. The 016 G and 017 G metrics include these counts.
- **FR-011**: A gate kind runs in shadow when its lane data says so (`gates.<kind>.mode: shadow`); `human` (no prediction) stays the default until the owner changes it. No lane ids in code.

## Stage 3: Automation gate by gate

- **FR-012**: A gate kind may be set to `auto` for a lane only by a human-only verb (`reins gates automate <lane> <gate>`, proposed), refused for an agent run the same way `review verdict` is. The tool refuses it unless the evidence thresholds are met (FR-013).
- **FR-013**: Thresholds are catalog data, not code: a minimum number of shadow decisions for that gate kind and lane, a minimum agreement rate over the last N, and no `agent approve, human reject` disagreement among the last K. The values are owner decisions (open question). A decision marked as hurried or `unread` (022 FR-029, FR-030) does not count towards them, so that approving without reading never teaches the pipeline to pass a gate; one that was read and confirmed later counts. The same holds for one whose questions were skipped or not asked (022 FR-034), and that they were answered is a word of the agent and no evidence.
- **FR-014**: In `auto` mode the tool passes the gate by itself only on a `high` confidence `approve` prediction and only when no recommendation is against it (no `not met` scenario, no open `blocker` or `major` finding, no `duplicate` or `conflicts` prior work). Every other case goes to the human as before. An auto pass writes a decision record with source `auto`.
- **FR-015**: Some gates never become `auto` regardless of evidence (the list is an owner decision; proposed: the final review gate of 017 FR-008, any gate touching protected files or secrets, and any gate of a change with a destructive operation, 022 FR-034).
- **FR-016**: Auto decisions are audited: a share of them (catalog data) is queued for the human to confirm after the fact. A human overrule of an auto decision writes a disagreement record and sets that gate kind of that lane back to `shadow` at once.
- **FR-017**: `reins gates manual <lane> <gate>` (human-only) sets a gate back to `shadow` or `human` at any time.

## Later: dashboard for all projects

Specified in [020](../020-project-dashboard/spec.md). It shows the decision counts of stage 1; agreement (stage 2) is added there when it exists.

## Success criteria

- **SC-001**: Every human gate answer in a fixture lane run produces exactly one decision record holding the recommendations shown at that moment.
- **SC-002**: In shadow mode no gate card or transcript shown to the human before the answer contains the prediction.
- **SC-003**: `gates automate` is refused below the thresholds and for an agent run; above them it switches only the named gate of the named lane.
- **SC-004**: In auto mode a fixture with a `not met` scenario or an open `blocker` finding still goes to the human.
- **SC-005**: One overruled auto decision returns that gate to `shadow` before the next gate of that kind opens.

## Out of scope

- Training or fine-tuning a model; "learning" here means recall of the owner's recorded decisions in the predictor's brief, plus measured agreement.
- Sharing decision records across machines or users (016 FR-034 keeps memory local).
- Running lanes without a chat host (headless or CI runs) is a separate spec.

## Open questions (owner)

- **Q1** Threshold values of FR-013 (minimum decisions, agreement rate, window N, window K).
- **Q2** The never-auto list of FR-015.
- **Q3** The audit share of FR-016, and whether it decreases as agreement holds.
- **Q4** Which role and tier run the predictor (no `predictor` role exists in `core/roles.yml`).
- **Q5** Whether gates of `spike` and `micro` take part (they have no review gate and no owner). **Decided 2026-12-18 (owner)**: yes, every human gate of every lane is recorded; automation is still enabled gate by gate.
- **Q6** Whether a chat answer (gate word in the host chat) counts as `chat` source with the same weight as a CLI answer. **Decided 2026-12-18 (owner)**: same weight; each record keeps `source: chat|cli` so the two can be split later.
- **Q7** Where decision records live so they survive across sessions and worktrees. `_code_agent/` is git-ignored and per checkout, and session worktrees are deleted after merge, so FR-003 as written loses the corpus. Option: the main checkout through git's common directory, as 016 Q-P5 does for memory. **Decided 2026-12-18 (owner)**: the main checkout through git's common directory, as 016 Q-P5 does for memory; never committed, shared by every worktree of the project.
- **Q8** How sealed FR-008 can be on a chat host, where the orchestrator dispatches the predictor in the transcript the human reads. Likely `partial` with its gap stated, like 017 reviewer isolation (Q-R8).
- **Q9** How an auto pass (FR-014) is attested, given that gate verdicts are attested and reports flag `verdict_unattested`, and how it is reconciled with 017 FR-008 ("resumes only on the human's verdict") and the human-only `prior-work answer` (016 Q-P11). For `prior_work` the answers are stop, extend or proceed, so the "agent approve, human reject" direction of FR-013 needs its own form there.
