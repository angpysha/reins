# Feature Specification: Local Review

**Status**: Draft | **Created**: 2026-11-17 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (FR-052, FR-054), [016](../016-session-memory/spec.md), [007](../007-basic-session-ui/spec.md)

## Problem

Review done by the implementing orchestrator shares its reasoning and bias, and a PR-style agent–human review today needs a remote git host.

## Flow

```mermaid
sequenceDiagram
  participant I as Implementer session
  participant T as reins
  participant R as Reviewer session
  actor H as Human
  participant L as Lane (014)
  I->>T: review open
  T-->>R: review package (only)
  R->>T: findings (file:line, severity, evidence)
  T-->>H: findings list
  H->>T: triage: accept / reject / discuss
  T-->>L: accepted findings as fix tasks (br)
  T-->>T: rejected with reason to memory (016)
  L->>I: fix tasks
  I->>T: review open (delta only)
  R->>T: review verdict
  T-->>L: verdict file resumes the review gate
```

## Requirements

- **FR-001**: A local, PR-style review between an agent and a human, with no remote git host. It is a separate tool and a separate session from the orchestrator and the implementer.
- **FR-002**: `reins review open <session>` (proposed) builds the review package: base..head diff, task, evidence block (014 FR-052), map slice, test results. With a repo table it holds one diff per changed repo, and `approved` is refused when a file changed after the package was built, or when a given head left later work out (021 FR-014). Without a table that is not noticed (known gap). `review findings` and `review verdict` (proposed) read and write review state.
- **FR-003**: The reviewer agent sees only the package, not the implementer's reasoning.
- **FR-004**: A finding is structured: `file:line`, severity (`blocker` \| `major` \| `minor` \| `question`), claim, evidence, suggested change. A finding without location and evidence is rejected on write. A per-review cap limits `minor` findings.
- **FR-005**: The human triages each finding: `accept` \| `reject` (reason required) \| `discuss` (a thread, like PR comments). Triage runs locally in the session UI (007) or the CLI.
- **FR-006**: Accepted findings return to the lane as fix tasks in `br`, carrying the finding id.
- **FR-007**: Rejected findings with reasons become session-memory entries (016) so the point is not raised again.
- **FR-008** (owner, 2026-12-16): The verdict (`approved` \| `changes_requested`) is the human's and is a file, written only by the tool: from the human's verdict in `arv` when it is installed (the pipeline never installs arv's own hooks), or from `reins review verdict` otherwise. The lane's review gate (014 FR-054) resumes only on it.
- **FR-009**: Re-review covers only the delta since the last verdict.

**Feature owner and feature reviewer** (owner, 2026-12-16)

Naming: "owner" in the dated notes of these specs is the human who owns the project. The **feature owner** below is an agent role.

The reviewer of FR-001 to FR-009 judges how a change is made. Nobody yet judges, independently of the people who wrote the spec and the code, whether the result is what the feature asked for. That is the feature owner. It can only do so if it knows the whole feature, so its knowledge is checked by the tool before any verdict.

```mermaid
flowchart LR
  LC["Lane confirmed"] --> DO["Feature owner writes the dossier"]
  DO --> KC{"Knowledge check (tool)"}
  KC -->|"id missing"| DO
  KC -->|"unknown"| ASK["Recall, then ask the human"]
  ASK --> DO
  KC -->|"complete"| AS["Owner assessment at each gate"]
  RV["Feature reviewer findings"] --> G
  HV["Human verdict in arv or CLI (FR-008)"] --> G
  AS --> G["Gate: the human decides"]
  CH["Spec, plan or tasks changed"] -->|"dossier stale"| KC
```

- **FR-010**: Two roles assess a feature independently of the implementer. The **feature reviewer** is the reviewer of FR-001 to FR-009 (role `review`, 014 FR-054): it judges the change itself and writes findings; it does not give the verdict of FR-008, which is the human's (owner, 2026-12-16). The **feature owner** (new role `owner` in the role registry, tier `strong`, 014 FR-088) judges whether the result is what was asked. Each works in its own run and sees neither the implementer's reasoning nor the other's.
- **FR-011**: Independence is enforced by the tool: an assessment or verdict MUST be refused when it is written by the run that produced the thing it assesses (the spec, the plan, the tasks or the code). For one feature the implement, review and owner roles are therefore never the same run.
- **FR-012**: The feature owner is assigned when the lane is confirmed, before the first step, and stays for the whole feature. Continuity is the dossier of FR-013, not chat history: every owner run starts from the dossier.
- **FR-013**: The feature owner writes and keeps a **feature dossier**, one file in the feature directory (FR-024). It holds: the request in the human's words; the goal and what is out of scope; every requirement and acceptance scenario of the spec by id, each with one line in the owner's own words; the decisions and preferences in scope (016 entries, by id); the prior-work verdicts (016 FR-018); the open questions; the risks. It refers to documents by path and section and stays within the artifact budget (014 FR-045).
- **FR-014**: **Knowledge check.** The feature owner MUST NOT give an assessment until the tool accepts the dossier. The tool computes the expected list from the files, not from what the owner declares: every requirement, success criterion and acceptance scenario id in the spec; every task id once tasks exist; every in-scope `decision`, `preference` and `open_question` entry returned by `recall` (016); every prior-work hit shown (016 FR-017). Each item must be either covered in the dossier or listed there as `unknown`. A dossier that omits an item is refused, and the refusal names the missing ids.
- **FR-015**: For every `unknown` the feature owner recalls first (016 FR-007) and then asks the human; the answer is recorded as an entry and the dossier is updated. An assessment is refused while an `unknown` is open, unless the human marked it "accepted as unknown" with a reason.
- **FR-016**: The dossier records the content hash of the spec, the plan and the tasks it was built from. When one of them changes, the dossier is `stale`: the knowledge check runs again for the changed sections before the next assessment, and an assessment based on a stale dossier is refused.
- **FR-017**: At each human gate of the lane (spec, plan, tasks, final) the feature owner writes an **assessment**: for every acceptance scenario `met` | `not met` | `not verifiable yet`, each with evidence (path, test name or `file:line`); and scope drift in both directions (asked but absent, present but not asked). At the final gate it also reads the feature reviewer's verdict.
- **FR-018**: The human stays the one who decides. The owner assessment and the reviewer's findings are shown at the gate as recommendations; the gate resumes only on the human's answer (and, for review, the verdict file of FR-008). When the owner reports `not met` for any acceptance scenario, `approve` requires a reason from the human, recorded as a `decision` entry.
- **FR-019**: When the feature owner and the feature reviewer disagree, the gate shows both positions side by side. Neither agent resolves the disagreement.
- **FR-020**: The feature owner only reads. Its runs can write the dossier and its own assessments and nothing else: not the spec, the plan, the tasks or the code. A change it wants is a finding for the human, handled like a review finding (FR-005, FR-006).
- **FR-021**: Metrics feed the 014 report: knowledge-check refusals, unknowns found, questions asked of the human, scenarios reported `not met`, human overrides.
- **FR-022** (owner, 2026-12-16): The feature owner is mandatory in the `short`, `fast` and `full` lanes. The `spike` and `micro` lanes have no feature owner: their gates stay with the human alone.
- **FR-023** (owner, 2026-12-16): The `owner` role is fulfilled by its own agent, `feature-owner`, which declares only that role. No other agent may declare `owner`, and `feature-owner` may not declare another role, so its context is never mixed with requirements, design or implementation work.
- **FR-024** (owner, 2026-12-16): The dossier is `dossier.md` in the feature directory, beside `spec.md`, and is committed with the feature. Owner assessments are stored per gate with the run records, next to the reviewer's verdict file (FR-008), not in the feature directory.

## Success criteria

- **SC-001**: 100% of findings carry a location and evidence.
- **SC-002**: No rejected-with-reason point is raised again in the same feature.
- **SC-003**: A lane cannot pass the review gate without a verdict file.
- **SC-004**: A dossier that omits any requirement or acceptance scenario id of the spec is refused in 100% of tested cases, and the refusal names the id.
- **SC-005**: No owner assessment is based on a dossier older than the last change of the spec, plan or tasks it covers.
- **SC-006**: No assessment or verdict of a feature is written by the run that produced the assessed artifact.
- **SC-007**: In a traced feature whose implementation leaves out one acceptance scenario, the owner assessment reports it `not met` before the final gate.

## Out of scope

- Export of findings to a real PR on GitHub or Azure DevOps (possible later).
- Automatic merging or approval by the reviewer agent.
- Reviewing without a diff (design review is 013).
- A feature owner that edits the spec, the plan or the code, or that approves in place of the human.
- One owner across several features (a portfolio or product owner).

## Open questions

- **Q1** Triage UI in 007 first, or CLI first.
- **Q2** Who may self-approve in light lanes (`micro`, `short`).

Closed: Q3 by FR-022, Q4 by FR-024, Q5 by FR-023.
