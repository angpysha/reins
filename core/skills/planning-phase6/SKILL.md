---
name: planning-phase6
description: Phase 6 planning steps, implementation plan contents and parallel execution rules. Load when writing the implementation plan.
applies_to: [planning]
---

# Phase 6 — Planning

1. Read REQ, SDD, TDD (summary from coordinator).
2. Split into tasks ≤ 1 day each — **one task = one developer focus unit**.
3. Create tracker issues + dependencies with **`br`** (beads_rust) — **never `bd`**
   (`rules/beads.mdc`). Prefix from manifest `tracker`.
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

```mermaid
flowchart TB
  subgraph plan [Phase 6 outputs]
    DAG[Task dependency DAG]
    PT[Parallel tracks + file ownership]
    WF[Implementation workflow diagram]
  end
  DAG --> PT --> WF
```
