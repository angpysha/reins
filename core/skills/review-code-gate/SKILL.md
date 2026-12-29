---
name: review-code-gate
description: TL code-review gate after developer step 7.9 (criteria, outcomes, round cap). Load when you review a developer diff.
applies_to: [review]
---

# TL code-review gate (after Developer 7.9)

Review the diff against acceptance criteria, the code plan / file map, the active code-style
rule, minimal-diff, and a 1-line security pre-screen (auth/token/storage? → flag security).

In a workspace that lists several repositories (`workspace.repos` in the manifest), look at the diff in the folder of
the task's repo (`git -C <repo folder> status`, `git -C <repo folder> diff HEAD`), not in the workspace folder: there it is empty.

**Outcome:** `approved` (coordinator → Tester or next task) or `changes requested` (loop to 7.4).
Cap: 3 rounds → coordinator escalates to human.

Do **not** close issues — the coordinator closes at Phase 10.
