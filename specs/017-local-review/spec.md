# Feature Specification: Local Review

**Status**: Draft | **Created**: 2026-11-17 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (FR-052, FR-054), [016](../016-session-memory/spec.md), [007](../007-basic-session-ui/spec.md)

## Problem

Review done by the implementing orchestrator shares its reasoning and bias, and a PR-style agent–human review today needs a remote git host.

## Flow

```mermaid
sequenceDiagram
  participant I as Implementer session
  participant T as agentic-tool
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
- **FR-002**: `agentic-tool review open <session>` (proposed) builds the review package: base..head diff, task, evidence block (014 FR-052), map slice, test results. `review findings` and `review verdict` (proposed) read and write review state.
- **FR-003**: The reviewer agent sees only the package, not the implementer's reasoning.
- **FR-004**: A finding is structured: `file:line`, severity (`blocker` \| `major` \| `minor` \| `question`), claim, evidence, suggested change. A finding without location and evidence is rejected on write. A per-review cap limits `minor` findings.
- **FR-005**: The human triages each finding: `accept` \| `reject` (reason required) \| `discuss` (a thread, like PR comments). Triage runs locally in the session UI (007) or the CLI.
- **FR-006**: Accepted findings return to the lane as fix tasks in `br`, carrying the finding id.
- **FR-007**: Rejected findings with reasons become session-memory entries (016) so the point is not raised again.
- **FR-008**: The verdict (`approved` \| `changes_requested`) is a file. The lane's review gate (014 FR-054) resumes only on it.
- **FR-009**: Re-review covers only the delta since the last verdict.

## Success criteria

- **SC-001**: 100% of findings carry a location and evidence.
- **SC-002**: No rejected-with-reason point is raised again in the same feature.
- **SC-003**: A lane cannot pass the review gate without a verdict file.

## Out of scope

- Export of findings to a real PR on GitHub or Azure DevOps (possible later).
- Automatic merging or approval by the reviewer agent.
- Reviewing without a diff (design review is 013).

## Open questions

- **Q1** Triage UI in 007 first, or CLI first.
- **Q2** Who may self-approve in light lanes (`micro`, `short`).
