---
name: planning-phase6
description: Phase 6 planning steps, implementation plan contents, parallel execution rules and tasks in a workspace of several repos. Load when writing the implementation plan.
applies_to: [planning]
---

# Phase 6 — Planning

1. Read REQ, SDD, TDD (summary from coordinator).
2. Split into tasks ≤ 1 day each — **one task = one developer focus unit**.
3. Tracker issues + dependencies: with tracker `beads` they are the ones `/speckit.tasks` makes in
   **`br`** (beads_rust) — **never `bd`** (`rules/beads.mdc`); add or change them there and render
   `tasks.md` again, never create a second set. With another tracker see `planning-spec-kit`.
4. Write the implementation plan to the session folder:

```text
_code_agent/{session}/artifacts/sdlc/design/IMPLEMENTATION-PLAN-{id}.md
```

Include:
   - Task table + suggested order
   - **Parallel tracks** — group tasks with **disjoint file ownership** (`files:` per task)
   - **Open Technical Questions** (template: `open-technical-questions.md`)
   - **Infrastructure** section (with `devops` when infra is involved)
   - **Traceability matrix** (template: `traceability-matrix.md`)
   - Mermaid **task-dependency DAG** (mandatory)
   - Mermaid **implementation workflow** — which tracks may run in parallel

## Parallel execution rules

- Document which tasks can run **concurrently** (different tracks, no overlapping files).
- Each parallel-ready task must list its **file ownership** set in the plan.
- The coordinator dispatches **one developer per task** — never bundle tasks.
- Ordering constraints (migrations, shared types) must appear in the DAG.

## Workspace with several repos

The brief then lists the repos: id, folder, role, what each depends on.

- **One task, one repo.** `files:` are paths from the workspace folder (`shop-api/src/Orders.cs`), so they name the repo
  by themselves; do not state it anywhere else. `step done` refuses a task with files in two repos.
- A change that needs two repos is two tasks: first the one in the repo the other depends on (the contract, the
  endpoint), then the one that uses it, with a dependency between them.
- Do not name a folder or pattern above the repos (`apps/`, `apps/**`): it counts for every repo below it.
- Files of the workspace itself (`specs/`, `docs/`) count as no repo and may go with any task.
- List the tasks of a repo before those of a repo that depends on it. The other order is a warning the human sees at the
  tasks gate, not a refusal.

```mermaid
flowchart TB
  subgraph plan [Phase 6 outputs]
    DAG[Task dependency DAG]
    PT[Parallel tracks + file ownership]
    WF[Implementation workflow diagram]
  end
  DAG --> PT --> WF
```
