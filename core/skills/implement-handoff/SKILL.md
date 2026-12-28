---
name: implement-handoff
description: Handoff report to the coordinator at step 7.9. Load when the task is ready to hand off.
applies_to: [implement]
---

# Handoff (7.9 → coordinator)

Report: code-plan path, files changed, how to verify, known limitations, integration tests
written or `not required: {reason}`. Do **not** claim or close the issue: `reins step done` closes it in `br` when it accepts
this handoff, and a failed or blocked result leaves it open.

## Before you write code: reuse check (spec 016 FR-021)

When the brief has a "Possible existing code" block, read each listed path before writing new code. The list is approximate (a code map, or a word search labelled `fallback`): a name that matches may still do something else, and code that is not listed may exist.

Put `outputs.reuse_check` in the handoff, one item for your task:

```json
"reuse_check": [
  { "task": "T012", "decision": "reuse | extend | new", "reason": "one line", "path": "src/Existing.fs", "symbol": "optionalName" }
]
```

- `reuse`: existing code already does the job; you call it and write no copy. `path` is required.
- `extend`: existing code does part of the job; you change it or build on it. `path` is required.
- `new`: nothing existing fits; the reason says what you looked at and why it does not fit. When the brief says "none found", write `new` with that reason.
- `task` is the task id of your card. `path` is a project-relative file that exists. The reason is one line.

`step done` refuses a missing item, a decision other than `reuse`, `extend` or `new`, an empty reason, and `reuse` or `extend` with no path or a path that does not exist.

## Evidence (spec 014 E2)

If the card says `Work kind: fix`, the top-level `evidence` object is required, and a citation of a missing file:line or of a symbol that is not in the code map is refused. Load the module `implement-evidence` for the block and the rules. A card with no kind is treated as not `fix`.
