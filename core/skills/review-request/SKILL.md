---
name: review-request
description: What to put in the must-verify list the human reviews. Load before you hand a finished task to review.
applies_to: [implement]
---

# Review request: the must-verify list

The human reviews your change at the review gate. Tell them what **tests cannot prove**. Put it in the optional
`must_verify` list of your implement handoff `outputs` (an array of short strings):

```json
"outputs": { "must_verify": ["The new refund rule matches spec section 3, not only the tests", "Migration 0042 drops column legacy_id; irreversible"] }
```

The tool adds its own `[tool]` items (protected or sensitive files touched, changed source files with no changed
test, a point the human rejected earlier touched again, a changed file an approved lesson covers). Do not repeat those. Your items are the `[agent]` ones.

## What belongs in the list

- Behaviour against the spec's intent, where a passing test could still miss the point.
- Destructive or irreversible changes, and migrations.
- Security, secrets and auth.
- Public CLI or contract changes.
- Assumptions you made without asking.

Anything a test, the compiler or a linter already proves does not belong. One line per item, naming the place.

## Before you write the list

1. Run `agentic-tool recall` over the rejected review points of this feature. The human already rejected those;
   never raise them again, in your list or in your change.
2. Recall the approved lessons: `agentic-tool recall "<the area you changed>" --type decision` (a lesson is a `decision` or
   `preference` entry whose `source_ref` is `arv-lesson:<id>`; the human imports them with `agentic-tool review lessons import`).
   A point an approved lesson already settles is not raised again, in your list or in your change. Cite it as `entry:<id>`.
   The summary also flags a changed file a lesson covers as a `[tool]` item and lists the lessons under `[lesson]`.
3. Keep each item to a decision the human must make or a fact only they can check.

## Limits

- Lane `short`: at most 5 `[agent]` items in all. The tool refuses a sixth and names the limit. The human is the only reviewer there.
- Lanes `fast` and `full`: give the items per task, in the handoff of the task they belong to. The AI reviewer has
  already run; the human also sees the number of its open findings.

The list goes to the human only. It is never part of the AI reviewer's package.
