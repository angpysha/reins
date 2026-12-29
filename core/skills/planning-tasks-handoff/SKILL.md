---
name: planning-tasks-handoff
description: "Shape of the tasks handoff: parallel_tasks with work_kind per item and the [fix] marker in tasks.md (spec 014 FR-051). Load before you write the tasks handoff."
applies_to: [planning]
---

# Tasks handoff (`outputs.parallel_tasks`)

The lane starts one implement card per item of `outputs.parallel_tasks`. Write one item per task of `tasks.md`:

```json
"outputs": {
  "parallel_tasks": [
    {"id": "T004", "title": "[fix] Refresh token race on login", "files": ["src/Auth/Refresh.fs"], "work_kind": "fix"},
    {"id": "T005", "title": "Add the rate limit setting", "files": ["src/Config.fs"], "work_kind": "feature"}
  ]
}
```

- `id`: the task id of `tasks.md` (`T004`), letters, digits, `.`, `_`, `-` only.
- `title`: the task line without the checkbox. Keep a `[fix]` marker in it.
- `files`: the files the task may change; tasks that run in parallel have disjoint sets.
- `work_kind`: exactly one of `feature`, `fix`, `refactor`, `docs`. Anything else is refused.
- `[]` only when nothing is to be implemented.

## `work_kind: fix`

A task is a `fix` when its job is to remove a defect that already exists (a symptom, a failing test, a wrong result), not to add or reshape behaviour. Decide it from the spec, not from the word "fix" in a title.

- In `tasks.md` mark the task line with `[fix]`: `- [ ] T004 [fix] Refresh token race on login`. The tool reads the marker when `work_kind` is missing; write both.
- Do not guess: a task you cannot classify gets no `work_kind` (the card then says "work_kind unknown" and is treated as not `fix`). Ask the human through the coordinator when the spec leaves it open.
- A `fix` task costs more later: its lane first runs a read-only diagnose card, then the implement card needs evidence (symptom, reproduction, cause as `file:line`, mechanism, what was ruled out, blast radius, a test) and the diff is checked for shallow-fix signals. Do not label a feature as a `fix` to get a shorter path, and do not hide a `fix` as a `feature`.
- `fix_tasks` is not yours: the tool derives it from `parallel_tasks` when it accepts the handoff. A handoff that carries `fix_tasks` itself is refused.
