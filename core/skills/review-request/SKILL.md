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

The tool adds its own `[tool]` items (marked files, changed source files with no changed
test, a point the human rejected earlier touched again, a changed file an approved lesson covers). Do not repeat those. Your items are the `[agent]` ones.

## Marks for single files

When the human must read one file of your change by itself, mark it. They can then approve it only by its own `ok`:

```json
"outputs": { "marks": [{ "file": "src/Billing/Refund.cs", "kind": "money", "why": "rounds the refund down" }] }
```

- `kind`: `destructive`, `access`, `money`, `business logic`, `migration` or `structure`. `file`: one your card changed.
- At most 5 for each card; a sixth is refused. When everything is marked, a mark says nothing.
- `reins` marks by itself what it can tell from the text (SQL that drops or deletes, migrations, rights, key files, new
  dependencies). Mark what it cannot see: a function that deletes for good, a rule about money, a changed business rule.
- For a destructive change write in `why` what is lost and how it can be undone. A mark is no approval and no excuse: say
  it also when it is awkward.

## What belongs in the list

- Behaviour against the spec's intent, where a passing test could still miss the point.
- Destructive or irreversible changes, and migrations.
- Security, secrets and auth.
- Public CLI or contract changes.
- Assumptions you made without asking.

Anything a test, the compiler or a linter already proves does not belong. One line per item, naming the place.

## Before you write the list

1. Run `reins recall` over the rejected review points of this feature. The human already rejected those;
   never raise them again, in your list or in your change.
2. Recall the approved lessons: `reins recall "<the area you changed>" --type decision` (a lesson is a `decision` or
   `preference` entry whose `source_ref` is `arv-lesson:<id>`; the human imports them with `reins review lessons import`).
   A point an approved lesson already settles is not raised again, in your list or in your change. Cite it as `entry:<id>`.
   The summary also flags a changed file a lesson covers as a `[tool]` item and lists the lessons under `[lesson]`.
3. Keep each item to a decision the human must make or a fact only they can check.

## Limits

- Lane `short`: at most 5 `[agent]` items in all. The tool refuses a sixth and names the limit. The human is the only reviewer there.
- Lanes `fast` and `full`: give the items per task, in the handoff of the task they belong to. The AI reviewer has
  already run; the human also sees the number of its open findings.

A human may answer that files are `unread`. That is no change and no fault of yours: do nothing for it, and do not open a new
round.

The list goes to the human only. It is never part of the AI reviewer's package.
