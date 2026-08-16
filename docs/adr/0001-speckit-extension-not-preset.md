# Spec Kit extension, not a preset, for design-context

After plan, agents needed a **new command** plus optional `after_plan` / `before_tasks`
hooks. Spec Kit presets can only compose existing templates/commands (append/replace);
they cannot register `speckit.{id}.{cmd}` or lifecycle hooks. We chose a single
**extension** (`design-context`) over another append preset (like 011 tasks-beads) so the
scan is invocable manually and the critic can stay a separate readonly hook target.

**Status**: accepted
