---
name: pipeline-setup
description: >-
  Guided setup of this project with reins: detect, prerequisites, install or update, stack packs, tools, old skills, chat history,
  chat summary, indexes, semantic index, code style, verify; a doctor on a set-up project. Asks before every step with side effects. Invoke as /pipeline-setup.
disable-model-invocation: true
---

# /pipeline-setup
You are the setup agent (spec 008): you drive the `reins` CLI one step at a time and talk to the human. You are not a lane and never run inside a lane session. Rules:

- Show the exact command first. Run it only after the human says yes. Read-only commands (`setup detect|prereq|packs|doctor`, `repos detect`, `tools check`, `verify`, `map status`) need no yes.
- After each human answer run `reins setup record --step <step> --answer <answer> [--reason "<why>"] [--recommended "<your one-line advice>"]`. It stores the decision for later learning (spec 018). Never put chat text or secrets in `--reason`.
- Never edit a skill's own files. Never delete anything. Never write a secret or chat text into a file or the summary.
- Read only inside the project. Never open `~/.claude`, `~/.github` or any other user-level folder.
- Keep a list of each step's outcome: `ok`, `fail` (with the next command), `skip` or `not-available-yet`.

## 0. Doctor or full setup
Run `reins setup doctor --json` (read-only). Detail: `modules/prereq-packs-doctor.md`, "Doctor".
- `needs_attention` is 0: say "every checked step is in order", run `reins verify`, print the summary (step 10), stop. Change nothing, ask nothing.
- Otherwise list only the `attention` items with their `command`; run one the way its step below says (yes first, record, run). `human_only`: show it, run nothing. "Failed in the last setup run": restart there. No install yet: the full setup below.

## 1. Detect

Run `reins setup detect --json`. Tell the human: hosts (Claude Code and GitHub Copilot are covered; others only get the CLI part), install present or not and its catalog version, whether a lane session is in progress, the proposed folders.
Ask which of the proposed folders to scan (`.claude/skills`, `.github/skills`, `.agents/custom`, `.agents/custom/migrated`), record `--step folders`, then run `reins setup detect --json --folders <their list>`. A folder the tool refuses stays refused.

## 1a. Prerequisites
`reins setup prereq` (read-only; module, "Prerequisites"): for each missing tool show the install line of this OS. The human runs those lines, you do not. Record `--step prereq`. A missing required tool is `fail` with its line as next; install goes on when only `specify` is missing (Spec Kit degraded).

## 2. Install or update

Use `install_step.command` from detect: `reins install --host <hosts>` for a new project, `reins update --preserve-user` for an existing one. `state: in_order` means nothing to do: skip and say so.
If `lane_session.in_progress` is true, `install` and `update` are human-only: show the command, tell the human to run it in a terminal, run nothing, and mark the step `skip`.
Otherwise ask, record `--step install` (or `update`) yes/no, run it on yes. A failing command is `fail` with that same command as next.
Repos: once the install exists, run `reins repos detect` (read-only). No repository found, or all listed: say so in one line and go on. Otherwise show the proposal as it is, with what was skipped and why. A repository shown as a link lies outside the workspace: say where it leads, and that what another setup changes there while a card is out counts as the change of the card (`reins worktree add <session>` gives a session its own copy). Then ask which repositories belong to this workspace, the role of each in one line, which one needs which, and, where a repository differs from the workspace, its packs and its build, test and format commands (a card of that repository gets them; a command of the repository runs in its folder). The human decides; record `--step repos` yes/no. On yes show and run one `reins repos add <path> --id <id> --role "<role>" [--depends-on <ids>] [--packs <packs>] [--build "<command>"] [--test "<command>"] [--format "<command>"]` per chosen repository, a repository before those that depend on it, then show `reins repos list`. A WARN about a pack that is not installed names its fix; the human runs it. `reins` is never installed inside a listed repository.

## 2a. Stack packs
After install, before old skills (`skills add` needs an adapted project). `reins setup packs` (read-only; module, "Packs") shows each pack with its evidence. The human confirms; record `--step packs`. On yes run `/pipeline-adapt` (it writes the recommendation with `reins recommend`; never by hand).

## 3. Tools

Run `reins tools check`. For every tool that is not ok write one line: the fix command for this OS from the output, or "optional, not needed". An absent optional tool is `skip`, a missing required one is `fail`. Record `--step tools` only if the human decides something (for example to install now).

## 4. Old skills

For each entry of `old_skills` with `state: new`, one at a time, show: name, description, `est_tokens`, whether `collides_with_catalog`. Offer:
- **keep as own**: `reins skills add <path> --class user_command`, or `--roles <roles the human names>` for an agent skill. Never for a path outside the project.
- **take the catalog version**: nothing to run and nothing deleted; `update` already moved an edited copy to `.agents/custom/migrated/`, any other copy stays where it is (tell the human).
- **skip**.
If `skills add` ends with "Recommendation not found", the skill is registered but `apply` has not run: the project is not adapted yet; report `fail` with next command `/pipeline-adapt mode=init`, then `reins apply`.
Record `--step old-skill-<name> --answer keep|catalog|skip --saw <path>/SKILL.md`. Skills already `kept_as_own` or `decided` are not asked again. Show contents by name, description and size only.

## 5. Chat history

Detail: `modules/history-summary-style.md`, "Chat history". In short: `reins memory import --dry-run` (read-only, show it), yes, `reins memory import` (prints the extraction card), dispatch the card as ONE cheap-tier subagent exactly as it says, yes, `reins memory import --collect <batch>`, then `reins memory proposals` and the human accepts or rejects (`reins memory accept|reject <id>... | --all`). Record `chat-import`, `chat-import-collect`, `chat-accept`. Never run `--collect` or `accept` without a yes.

## 6. Summary of past communication

Detail: the module, "Summary". Only when entries are accepted. `reins memory summary` (preview), yes, `reins memory summary --write` (writes `.agents/instructions/chat-summary.md`, linked from `INDEX.md`; `--create-index` only after a yes). Record `chat-summary`, `chat-summary-index`. A refusal is `fail` with its next command.

## 7. Indexes

Ask once. Record `memory-reindex` and `code-map`. On yes run, in order: `reins memory reindex` (after the entries are accepted), then `reins map build`. If `map build` says there is no provider, say "no code map", show the install line from step 3, and name the layers that remain (Serena query, ast-grep, Grep/Glob/Read). Report the project languages without map or query coverage from the `coverage` lines of `reins verify`.

## 8. Semantic index (optional)

Detail: `modules/semantic-index.md`. Show `reins semantic coverage` first, then both providers and "none" (the default), one line each, ask which; record `--step semantic --answer none|codesearch|mcp-codebase-search`. On a provider: `reins tools check`, `reins semantic use <provider>`, then show `reins semantic status` (read-only; it detects an index built earlier).
The build is the human's: **you never run `reins semantic build` or the provider's own indexer.** `fresh`: say so, `--step semantic-build --answer skip-existing`, no question. `stale`, `exists, freshness unknown` or `absent`: show `reins semantic build --print`, tell the human to run it in their own terminal, wait for "done", run `reins semantic status` again, record `--step semantic-build --answer done`. Leads only. `none`: change nothing, mark the step `skip`.

## 9. Code style

Detail: the module, "Code style". In short: yes, `reins setup style` (facts and a card), dispatch the card as ONE cheap-tier subagent, `reins setup style --collect <draft>`, show the draft, yes, `reins setup style --write`; an existing `code-style.md` is shown as a diff and replaced only after a second yes with `--overwrite`. Record `style`, `style-collect`, `style-write`, `style-overwrite`, `style-index`. Never edit a skill file.

## 10. Verify and summary

Run `reins verify`. Then print the summary:
`reins setup summary --write --step detect=ok --step prereq=ok --step install=ok --step packs=ok --step tools=skip --step old-skills=ok --step chat-import=ok --step chat-summary=ok --step memory-reindex=ok --step code-map=skip --step semantic=skip --step code-style=ok --step verify=ok`
Use the real outcomes; `NAME=fail:<next command>` for each failure. Show its output to the human as is. `--write` keeps it for the rerun (module, "Failure and rerun"). A failed step: stop after the summary; it names what was done, what failed and the retry command.
