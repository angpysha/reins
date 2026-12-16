---
name: review-findings
description: How the reviewer writes valid findings from the review package. Load before writing a finding.
applies_to: [review]
---

# Review findings

Your only input is the review package named on your card (`package.md` and `diff.patch` in its folder).
Do not read the implementer's brief, handoff, summary or notes. Nothing stops this chat from reading the
repository: staying inside the package is an instruction, not something the tool enforces
(`core/enforcement.yml`, row `reviewer-package-only`, `partial`).

## A finding

Write each one with the tool; the tool stores it only when it is valid:

```
agentic-tool review findings add <session> --at FILE:LINE --severity SEV --claim "..." --evidence "..." --suggest "..."
```

| Field | Rule |
|---|---|
| `--at` | `file:line` of a line shown in `diff.patch` (added or context line; a deleted file: its old line) |
| `--severity` | `blocker` (must be fixed), `major`, `minor`, `question` (you cannot tell; ask) |
| `--claim` | what is wrong, in one or two sentences |
| `--evidence` | what you read or ran that shows it; never empty |
| `--suggest` | the change you propose |

A finding is refused, with the reason named and nothing stored, when: the location is missing or not in the
diff, the evidence is empty, the claim or suggested change is empty, the severity is unknown, or the
cap on `minor` findings is reached (default 10 per round). Merge minor points rather than listing each.

Do not write a verdict or approve the change; the human decides at the gate.

The package lists the points the human already rejected in this feature (section 6). Do not raise them again.
A finding with the same file and the same claim as one of them is still stored, but marked `previously rejected`
with the human's reason.

Triage (`agentic-tool review triage`: accept, reject, discuss) is the human's. The reviewer never runs it.

```
agentic-tool review findings list <session>
```
