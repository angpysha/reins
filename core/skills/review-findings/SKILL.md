---
name: review-findings
description: How the reviewer writes valid findings from the review package. Load before writing a finding.
applies_to: [review]
---

# Review findings

Your only input is the review package named on your card (`package.md` and `diff.patch` in its folder).
Do not read the implementer's brief, handoff, summary or notes, nor `marks.json` beside the package: it is for the human
and holds what the implementer says. Nothing stops this chat from reading the
repository: staying inside the package is an instruction, not something the tool enforces
(`core/enforcement.yml`, row `reviewer-package-only`, `partial`).

In a workspace of several git repositories the package holds one diff per changed repo and names, for each, the
base, the head and what the diff leaves out. Every path starts at the workspace folder: `<repo folder>/src/a.cs:12`.
The diff also holds what is not committed yet. Do not run `git diff` in the workspace folder instead: it does not
show the repos. The file list has notes: a file with a note may have content the diff does not show, so look at it.
A change made after the package was built, also one inside a submodule, is not reviewed, and `approved` is then refused: run `reins review open` again. With a repo table `review open` refuses while a file is committed with other content than on disk: commit what is on disk, then open again. The same holds for a package opened with `--head` when later work was left out; it says so.

## A finding

Write each one with the tool; the tool stores it only when it is valid:

```
reins review findings add <session> --at FILE:LINE --severity SEV --claim "..." --evidence "..." --suggest "..."
```

| Field | Rule |
|---|---|
| `--at` | `file:line` of a line shown in `diff.patch` (added or context line; a deleted file: its old line) |
| `--severity` | `blocker` (must be fixed), `major`, `minor`, `question` (you cannot tell; ask). A `blocker` or a `major` marks its file: the human must approve it by itself |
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

Triage (`reins review triage`: accept, reject, discuss) is the human's. The reviewer never runs it.

```
reins review findings list <session>
```
