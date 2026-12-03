---
name: planning-review-gates
description: Review gate checklist before Phase 7 and the validate-tasks handoff. Load before you hand off the implementation plan.
applies_to: [planning]
---

# Review gates (before Phase 7)

- [ ] `/speckit.analyze` green (spec ↔ plan ↔ tasks consistent)
- [ ] Every FR has a task; traceability complete
- [ ] DoR satisfied for first ready tasks
- [ ] Dependencies form a DAG; parallel tracks documented with disjoint files
- [ ] Mermaid task-dependency + workflow diagrams present
- [ ] Each task sized for **one developer = one task**
- [ ] **API contract lock** (when session `artifacts/sdlc/api/` contracts exist): plan maps tasks →
  `operationId` / GraphQL fields / gRPC RPCs; brief sign-offs complete

Hand off → `.agents/scripts/sdlc-gates/validate-tasks.ps1 <id> -Session {session}` → human review.
