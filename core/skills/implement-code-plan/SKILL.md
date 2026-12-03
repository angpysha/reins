---
name: implement-code-plan
description: Code plan artifact with file map and mermaid, saved and registered before 7.4. Load after the 7.3 solution check says Go.
applies_to: [implement]
---

# Code plan artifact (mandatory before 7.4)

After **7.3 Go**, write the code plan to the session folder:

```text
_code_agent/{session}/artifacts/tasks/{task-id}/code-plan.md
```

Use template `templates/code-plan.md`. The plan **must** include:

- File map table
- At least one **mermaid** diagram (change flow and/or sequence)
- Solution check checklist marked **Go**

Save the plan to disk and **do not paste it in chat**. Register it:

```powershell
$CP = '.agents/skills/checkpoint/scripts/checkpoint.ps1'
pwsh $CP link <session> 7 7.3 "tasks/<task-id>/code-plan.md"
pwsh $CP output <session> 7 7.3 "Code plan: artifacts/tasks/<task-id>/code-plan.md"
```

Tell the coordinator the artifact path only (one line).

On **complex or high-risk tasks**, the coordinator may route the code plan to the
**team-lead** for a quick critic review before you start 7.4.
