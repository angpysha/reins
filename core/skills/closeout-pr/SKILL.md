---
name: closeout-pr
description: Closeout after final human approval (publish SDLC docs, close the tracker issue, open the PR for the manifest provider). Load when the card asks for closeout or a PR.
applies_to: [infra]
---

# Closeout and PR

The `closeout` step runs after the final human gate. Never push or open a PR before that.
Use the PR tooling you already have: the `azure-devops-cli` skill for Azure DevOps, otherwise the command for the manifest `pr.type`. If `pr.type` is `manual`, push nothing and open no PR.

| Step | Command |
|------|---------|
| Definition of Done | check `templates/definition-of-done.md` |
| Publish finals | `pwsh .agents/scripts/sdlc-gates/publish-sdlc.ps1 -Session {session}` |
| Close tracker issue | `br close <id>` then `br sync --flush-only` (never `bd`) |
| PR | by manifest `pr.type`, below |

| `pr.type` | PR |
|-----------|----|
| `azure-devops` | `pwsh .agents/scripts/azure-devops-cli/create-pr.ps1 -Approved`; read queries: `.agents/scripts/azure-devops-cli/az-devops-query.ps1 -Recipe pr-list` |
| `github` | `gh pr create --title ... --body ...` |
| `manual` | print branch and summary for the human |

Record the PR URL in the epic summary. Branch prefixes come from manifest `pr.branch_prefix`.
