## Task graph in `br` first (replaces the task list steps above)

The text above was written for a hand-made `tasks.md`. In this project **beads rust (`br`)**
holds the task graph, and `tasks.md` is only rendered from it. Where the text above disagrees
with this section and the sections after it, **these sections win**:

- **Do not write or edit `tasks.md`.** The steps "Generate tasks.md" and "Create tasks.md"
  above do not apply: a script renders the file from `br`.
- **Do not number tasks.** The "Checklist Format", the "Sequential number (T001, T002, ...)"
  rule and the "Format validation" above do not apply to you. Every task is a `br` issue and
  its id is the id `br` gives it. The renderer adds the `T001` labels.
- Keep from above: loading the design documents, one phase per user story, dependencies, and
  what may run in parallel. Put all of it into the issues, not into markdown.
- Do these sections before the post-execution hooks and the completion report above. Take the
  counts for the report from `br`.
- "Done When" above asks for a `tasks.md` with task IDs and file paths. That holds when every task
  is a `br` issue with its files and dependencies, and the script has rendered the file.

**Never** use the legacy tool `bd`.

### 1. Hard gate: `br` is ready

```bash
pwsh -NoProfile -File .agents/skills/tasks-beads/scripts/Assert-BeadsReady.ps1
```

If this fails, **stop the phase** and show its CRITICAL banner. Do not write `tasks.md` and do
not invent placeholder tasks.

### 2. Create or reconcile the issues

The feature label is `speckit:<feature>`, where `<feature>` is the name of the feature folder
under `specs/`. First look at what exists, and update it instead of creating it twice:

```bash
br list -l "speckit:<feature>" -a --limit 0 --json
```

Then, for the feature and for each task:

```bash
br create "<feature name>" -t epic -l "speckit:<feature>" --json
br create "<task title>" -t task --parent <epic-id> -l "speckit:<feature>" -d "<description>" --json
br dep add <issue-id> <id-it-depends-on>
```

- Title: a clear action. Put the user story in front when there is one: `[US1] Add the login form`.
- Description: a one-line summary first, then a line `files: path/a, path/b`.
- Two tasks that change the same file depend on each other. Order and parallel work come only
  from dependencies: `br ready` shows what may start now.

### 3. Ids you report

When a step card asks for `parallel_tasks`, the `id` of each entry is the **`br` id** exactly as
`br show <id> --json` prints it, never a `T001` label. List a task after the tasks it depends on.
