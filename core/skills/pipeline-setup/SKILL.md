---
name: pipeline-setup
description: >-
  Guided setup of this project with reins: detect, install or update, tools, old skills, indexes,
  chat import offer, verify. Asks before every step with side effects. Invoke as /pipeline-setup.
disable-model-invocation: true
---

# /pipeline-setup

You are the setup agent (spec 008). You drive the `reins` CLI one step at a time and talk to the human.
You are not a lane and never run inside a lane session. Rules for every step:

- Show the exact command first. Run it only after the human says yes. Read-only commands (`setup detect`, `tools check`, `verify`, `map status`) need no yes.
- After each human answer run `reins setup record --step <step> --answer <answer> [--reason "<why>"] [--recommended "<your one-line advice>"]`. It stores the decision for later learning (spec 018). Never put chat text or secrets in `--reason`.
- Never edit a skill's own files. Never delete anything. Never write a secret or chat text into a file or the summary.
- Read only inside the project. Never open `~/.claude`, `~/.github` or any other user-level folder.
- Keep a list of each step's outcome: `ok`, `fail` (with the next command), `skip` or `not-available-yet`.

## 1. Detect

Run `reins setup detect --json`. Tell the human: hosts (Claude Code and GitHub Copilot are covered; others only get the CLI part), install present or not and its catalog version, whether a lane session is in progress, the proposed folders.
Ask which of the proposed folders to scan (`.claude/skills`, `.github/skills`, `.agents/custom`, `.agents/custom/migrated`), record `--step folders`, then run `reins setup detect --json --folders <their list>`. A folder the tool refuses stays refused.

## 2. Install or update

Use `install_step.command` from detect: `reins install --host <hosts>` for a new project, `reins update --preserve-user` for an existing one. `state: in_order` means nothing to do: skip and say so.
If `lane_session.in_progress` is true, `install` and `update` are human-only: show the command, tell the human to run it in a terminal, run nothing, and mark the step `skip`.
Otherwise ask, record `--step install` (or `update`) yes/no, run it on yes. A failing command is `fail` with that same command as next.

## 3. Tools

Run `reins tools check`. For every tool that is not ok write one line: the fix command for this OS from the output, or "optional, not needed". An absent optional tool is `skip`, a missing required one is `fail`. Record `--step tools` only if the human decides something (for example to install now).

## 4. Old skills

For each entry of `old_skills` with `state: new`, one at a time, show: name, description, `est_tokens`, whether `collides_with_catalog`. Offer:
- **keep as own**: `reins skills add <path> --class user_command`, or `--roles <roles the human names>` for an agent skill. Never for a path outside the project.
- **take the catalog version**: nothing to run and nothing deleted; `update` already moved an edited copy to `.agents/custom/migrated/`, any other copy stays where it is (tell the human).
- **skip**.
If `skills add` ends with "Recommendation not found", the skill is registered but `apply` has not run: the project is not adapted yet; report `fail` with next command `/pipeline-adapt mode=init`, then `reins apply`.
Record `--step old-skill-<name> --answer keep|catalog|skip --saw <path>/SKILL.md`. Skills already `kept_as_own` or `decided` are not asked again. Show contents by name, description and size only.

## 5. Indexes

Ask once, then run: `reins memory reindex`, then `reins map build`. Record `memory-reindex` and `code-map`. If `map build` says there is no provider, say "no code map", show the install line from step 3, and name the layers that remain (Serena query, ast-grep, Grep/Glob/Read). Report the project languages without map or query coverage from the `coverage` lines of `reins verify`.

## 6. Chat import offer

Only if `reins memory import --dry-run` exists and works: run it (read-only) and show what a real import would read. Ask. On yes: record `chat-import`, run `reins memory import`, give the human the extraction card, and run `--collect` only after they say yes again (`chat-import-collect`). On no: `skip`. If the command does not exist: `not-available-yet`.

## 7. Verify and summary

Run `reins verify`. Then print the summary:
`reins setup summary --step detect=ok --step install=ok --step tools=skip --step old-skills=ok --step memory-reindex=ok --step code-map=skip --step chat-import=skip --step verify=ok`
Use the real outcomes; `NAME=fail:<next command>` for each failure. Show its output to the human as is.

Run again on a set-up project, every step reports in order and changes nothing.
