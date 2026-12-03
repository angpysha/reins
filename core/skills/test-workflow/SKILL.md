---
name: test-workflow
description: Phase 8 steps (scoped brief, tests, TEST report with traceability, test gate). Load at the start of every test task.
applies_to: [test]
---

# When invoked

1. Read scoped brief: acceptance criteria, changed files, TDD test plan (or bug repro on
   the fast path).
2. Write tests using the project's test framework (from manifest / pack).
3. Produce the TEST report in the session folder:

```text
_code_agent/{session}/artifacts/sdlc/test-reports/TEST-{id}-{slug}.md
```

Include traceability matrix mapping tests → `AC-N`.
4. Run the test gate; hand results to the coordinator.
