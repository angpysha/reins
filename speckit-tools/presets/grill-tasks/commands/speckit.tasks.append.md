## Optional: grill the task plan

After the graph exists in `br` and `tasks.md` is rendered, offer to grill the task plan (skills
**grilling** and **spec-grilling**): one question at a time, each with a recommended answer. The
user may decline; that never fails the phase.

**Recommend** it, with a visible warning, when several tasks may start at the same time or when
tasks of different user stories depend on each other:

> **Risk:** parallel tasks and dependencies between stories can hide false parallelism or missed
> blockers. **Grilling is recommended** before implementation.

- Accepted: change **`br` first** (title, description, dependencies, labels), then render
  `tasks.md` again with `Render-TasksFromBr.ps1`. Markdown is never ahead of `br`.
- Declined: name the open risks in your report and continue.
