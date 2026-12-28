---
name: closeout-pr
description: Closeout after final human approval (publish SDLC docs, close the epic in the tracker, open the PR for the manifest provider). Load when the card asks for closeout or a PR.
applies_to: [infra]
---

# Closeout and PR

The `closeout` step runs after the final human gate. Never push or open a PR before that.
Only what the human approved goes out, so the push goes through `reins review push`, never through `git push`. The order: the finals and the tracker, then the commits, then the push, then the PR.
Use the PR tooling you already have: the `azure-devops-cli` skill for Azure DevOps, otherwise the command for the manifest `pr.type`. If `pr.type` is `manual`, push nothing and open no PR.

| Step | Command |
|------|---------|
| Definition of Done | check `templates/definition-of-done.md` |
| Publish finals | `pwsh .agents/scripts/sdlc-gates/publish-sdlc.ps1 -Session {session}` |
| Tracker (`beads`) | `br close <epic id>`, then `br sync --flush-only` (never `bd`). The task issues are closed already: `reins step done` did it. One that is still open is told to the human, never closed with `--force` |
| Commit | in every repository of the change, on its own branch: exactly what was approved, the finals and the tracker export; nothing else |
| Push | `reins review push {session}` |
| PR | by manifest `pr.type`, below, for each branch the push named |

| `pr.type` | PR |
|-----------|----|
| `azure-devops` | `pwsh .agents/scripts/azure-devops-cli/create-pr.ps1 -SourceBranch <branch> -Title ... -Approved`; read queries: `.agents/scripts/azure-devops-cli/az-devops-query.ps1 -Recipe pr-list` |
| `github` | `gh pr create --head <branch> --title ... --body ...` |
| `manual` | `reins review push` compares and pushes nothing; give the human the commits it printed and the summary |

What `reins review push` answers:

- **exit 0**: everything is out, or compared with `pr.type: manual`. Put its `NOTE` lines into the PR description and tell the human: they name what goes out without an approval, and earlier versions of approved files in the history.
- **exit 1**: refused, with the files and the commands. Commit what was approved, or take out what was not, and run it again. `git commit --amend` does when it is in the last commit only; one more commit leaves it in the history, so otherwise make one commit from what was approved, starting at the commit the message names. When it says that merges or commits of other people would become part of it, ask the human first. Files of other people that came with a merge are never taken out: when the message names some that are not as the main branch has them, take them from there. When it names approved files without what the main branch changed in them, take that change in, or leave it out on purpose, and open a new round. When it only says to fetch, do that and run it again. When the change is right as it is, the human must see it while this step is still at work: `reins review open {session}`, show it with `reins review parts {session}`, wait for the answer, and run the push again. Never push another way, never with force. When it says that some repositories are out and some are not, tell the human and open no PR before the rest is out.
- **exit 3**: there is nothing to compare with (a lane without a review gate, or a round of an older `reins`). Then push the branch with `git push` and say in the PR that it was not compared.

`reins step done` asks for the record of this push and compares the remote branch with it.
After it nothing compares by itself: for a later commit (a fix for the CI or a reviewer) open a new round, and push with `reins review push {session}` again after the answer. No secret and no private word in a commit message: nobody checks these.

Record the PR URL in the epic summary. Branch prefixes come from manifest `pr.branch_prefix`.
