---
name: implement-compile-gate
description: Compile gate (run build.command, loop until the solution compiles). Load before handoff or when the build fails.
applies_to: [implement]
---

# Compile gate (mandatory)

- Run `build.command` from `pipeline.manifest.json`; with a `Repo:` line in the brief, the build command the brief gives, in the folder it names.
- The task is **not done** until the solution compiles successfully.
- On compile failure, loop to 7.4 and fix before handoff.
- If blocked by environment/dependency, report exact blocker + failing output to coordinator.
