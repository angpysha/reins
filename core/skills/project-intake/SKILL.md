---
name: project-intake
description: >-
  Greenfield project intake before adapt. Ensures PROJECT.md exists with Vision and Stack
  sections. On empty repos, ask the human structured questions, write PROJECT.md, then
  proceed to graphify and stack-selector. Available from install (pre-apply).
disable-model-invocation: true
---

# project-intake

**Step 0 of `.agents adapt`.** Run before graphify when the repo is greenfield or
`PROJECT.md` is missing/incomplete.

## When to run

| Condition | Action |
|-----------|--------|
| `PROJECT.md` missing | **Stop adapt** — run intake (ask questions → write file) |
| `PROJECT.md` incomplete (no Vision or Stack) | **Stop adapt** — ask to fill gaps |
| `PROJECT.md` OK + code present | Skip intake → graphify |
| `PROJECT.md` OK + **empty repo** | Use PROJECT.md stack hints as primary signals for stack-selector |

Check mechanically:

```powershell
pwsh .agents/skills/project-intake/scripts/ensure-project-md.ps1
# or after apply: pwsh .cursor/skills/project-intake/scripts/ensure-project-md.ps1
```

Exit `0` = ready; `1` = missing; `2` = incomplete; `3` = greenfield (empty repo, brief OK).

## Questions to ask (when PROJECT.md does not exist)

Ask in one structured form (use `AskQuestion` when available). Minimum required answers:

1. **Project name** — short title (becomes `#` heading and `pipeline.manifest.json` `project.name`).
2. **Vision** — one paragraph: users, problem, success criteria.
3. **Stack** — languages, UI/framework, platforms, data store, dependency manager.
4. **CI/CD** (optional) — e.g. Azure DevOps, GitHub Actions, none yet.
5. **Tracker / PR** (optional) — beads, GitHub issues, Azure DevOps work items.

Do **not** proceed to graphify/stack-selector until Vision and Stack are captured in
`PROJECT.md`.

## Write PROJECT.md

Copy structure from `templates/PROJECT.md.template` (in this skill or
`core/templates/PROJECT.md.template`). Replace placeholders with human answers.

After writing:

```powershell
pwsh .agents/skills/project-intake/scripts/ensure-project-md.ps1
```

Update `pipeline.manifest.json`:

```json
"project": {
  "name": "MyApp",
  "brief": "PROJECT.md",
  "default_lane": "full"
}
```

## Handoff to adapt

Once `ensure-project-md.ps1` exits `0`:

1. **graphify** — run if code exists; on empty repos skip or run anyway (sparse graph is OK).
2. **stack-selector** — must read `PROJECT.md` **Stack** section; treat keywords as signals
   (weight 2, same as filesystem globs). Empty repo → PROJECT.md drives pack choice.
3. Human confirms recommendation → `agentic-tool apply` → sync.

## Re-intake

Human may edit `PROJECT.md` anytime. On `Run .agents adapt --update`, re-read the brief;
do not overwrite without asking unless sections are empty.

## Constraints

- Never invent stack choices — ask when unclear.
- No secrets in `PROJECT.md`.
- `PROJECT.md` is human-editable; adapt recommendations can be overridden via manifest
  (`packs_extra`, `agents_extra`).
