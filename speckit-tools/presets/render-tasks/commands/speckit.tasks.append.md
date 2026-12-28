## Render `tasks.md` from `br`

After the issues and their dependencies exist in `br`, render the file. The phase is not
complete without it:

```bash
pwsh -NoProfile -File .agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1 -FeatureLabel "speckit:<feature>" -OutFile "specs/<feature>/tasks.md" -FeatureTitle "<name from the spec>"
```

The script writes the notice that `br` holds the graph, the tasks that may start now, one
checklist line per task and the Mermaid dependency graph. A checklist line has the stock Spec
Kit form with the `br` id after the label:

```text
- [ ] T001 [P] `<br-id>` Description
```

`T001` is a label for people. The task is found by its `br` id.

- Never edit the file by hand. If it differs from `br`, report the difference and render it again.
- Never import markdown edits into `br`.
- Render again after every change of the graph: after accepted grilling answers, and when an
  issue is started or closed.
