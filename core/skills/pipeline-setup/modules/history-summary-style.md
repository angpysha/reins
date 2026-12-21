# pipeline-setup: chat history, summary and code style (detail)

Read this module at steps 5, 6 and 9 of `SKILL.md`. The rules of `SKILL.md` apply: show the exact command, wait for the yes, record the answer.

## 5. Chat history

Goal: turn earlier chats into reviewed memory. Read-only commands need no yes; every other command waits for one.
1. Run `reins memory import --dry-run` (read-only). Show what would be read (hosts, transcripts, turns, secret spans removed). Nothing to read: record nothing, mark `chat-import` `skip`, go to step 6.
2. Ask. Record `--step chat-import`. On yes run `reins memory import`; it prints an extraction card and a batch id.
3. Do what the card says, exactly: dispatch ONE subagent on the cheapest tier with the card's tools, paths and prompt verbatim. Never put transcript text into your own prompt or into the chat.
4. Ask. Record `--step chat-import-collect`. On yes run `reins memory import --collect <batch>` (add `--file <path>` if you saved the subagent's JSON). Tell the human the counts (proposed, refused, duplicates).
5. Run `reins memory proposals` and show it. The human accepts or rejects each item or all at once: `reins memory accept <id>... | --all`, `reins memory reject <id>... | --all`. Record `--step chat-accept --answer yes|no --reason "<n accepted, m rejected>"`.
If `memory import` does not exist: `not-available-yet`. Never run `--collect` or `accept` without the human's yes.

## 6. Summary of past communication

Only when at least one entry is accepted (`reins memory list --state accepted`); otherwise `skip`.
1. Run `reins memory summary` (preview, no write) and show the counts and a few lines. It is mechanical: no model.
2. Ask. Record `--step chat-summary`. On yes run `reins memory summary --write`. It writes `.agents/instructions/chat-summary.md` and links it from `INDEX.md`, which `project-instructions` loads for every role. The file is regenerated on every run and is never edited by hand.
3. If it says `INDEX.md: absent`, ask once whether to create it; record `--step chat-summary-index`; on yes run `reins memory summary --write --create-index`.
A refusal (secret found, or a hand-written `chat-summary.md`) is `fail` with the message and the next command; never work around it.

## 8. Code style

Goal: a short, evidence-based code-style document for this project.
1. Ask. Record `--step style`. On yes run `reins setup style`: it collects facts (languages, config paths, naming and layout samples; no file content) and prints a card.
2. Dispatch the card as in step 5.3 (one cheap subagent, the card's tools and prompt verbatim).
3. Run `reins setup style --collect <the draft path from the card>`. Record `--step style-collect --answer yes`. If it refuses (no evidence, too big, secret, missing section), show the reasons, ask the subagent once to fix it, else mark `fail`. On success show the draft in full to the human; the questions under "Open questions" are theirs to answer.
4. Ask whether to write it. Record `--step style-write`. On yes run `reins setup style --write`.
5. If it prints a diff and refuses, `code-style.md` already exists: show the diff, ask separately, record `--step style-overwrite`, and only on yes run `reins setup style --write --overwrite`. Never overwrite without that yes.
6. If INDEX.md is absent, ask; record `--step style-index`; on yes add `--create-index`.
The implementing agents pick the file up through `INDEX.md` (`project-instructions`) and `implement-code-standards`. Do not edit any skill file.

