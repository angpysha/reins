# Contract: Instruction Modules, Thin Agents, Orchestrator Kernel, Host Adapters

Fields: [data-model.md](../data-model.md#instruction-module). Producer: `reins apply|update` (`Modules.fs`).

## Instruction module

```markdown
<!-- packs/ios-native/skills/ios-native-implement/SKILL.md (migrated from agents/developer.overlay.md) -->
---
name: ios-native-implement
description: Swift 6 / SwiftUI implementation rules for this pack — load when the task touches *.swift or Package.swift
applies_to: [implement, review]
---
# iOS native — implementation
…body (former overlay text)… For signing details read [signing.md](signing.md).
```

Generated index `.agents/agents/developer/modules/INDEX.md` (one per agent):

```markdown
# Modules for role: implement (generated — do not edit)
- implement-code-plan — Code plan + mermaid before coding (steps 7.1–7.3) — .agents/agents/developer/modules/implement-code-plan/SKILL.md
- ios-native-implement — Swift 6 / SwiftUI implementation rules … — .agents/agents/developer/modules/ios-native-implement/SKILL.md
Project instructions: .agents/instructions/INDEX.md
```

### Rules

- A module MUST be a skill directory with `applies_to`, and is always class `run_only` (owner, 2026-11-24). It installs as a real copy (no symlink) into the own folder of each agent that serves a role in its `applies_to`, `.agents/agents/<agent>/modules/<name>/` (FR-085). There is no shared module folder and no host symlink, and hosts do not scan these folders. A project-layer agent serving a role gets the copies and the index in its own folder. The pack-skill copy (`Apply.fs` L158-165) and host symlinks (`sync-to-host.ps1` L47-49) stay only for `user_command` skills, and a skill is never installed both there and in an agent folder (one class per skill, FR-084). The agent layout is in [data-model.md](../data-model.md#agent-definition-frontmatter).
- `apply` MUST NOT append guidance to agent files. `appendOverlay` (`Apply.fs` L123-132) and `pack.json` `agent_overlays` are removed. Packs list modules under `skills`.
- The index MUST list only modules whose `applies_to` contains a role the agent serves. It also lists `.agents/instructions/INDEX.md` when present (US7-AS6, `core/rules/project-instructions.mdc`).
- Modules are not host-visible, so no host disclosure applies. Disclosure is done by the index path on the step card: the agent reads the index and opens a module by path only when its trigger in the index matches. A module body MUST be loaded only when needed, and a reference file only when the body points at it (FR-035).
- `card.modules[]` MUST be loaded up front. Everything else stays on demand.
- `verify` MUST fail on a module copy whose hash differs from the catalog source, a module in an agent folder that its roles do not declare, and a module in a host skill directory or a shared folder (FR-087). `step next` MUST list only module paths under the dispatched agent's folder (FR-102). The `disable-model-invocation` value of a module is not checked (V10 no longer checks it).

### Overlay migration (FR-037, 012) as implemented

`OverlayMigrate.fs`, run by `apply` and `update` on each installed `.agents/agents/<a>.md`:
1. A pack section starts at a heading line `## <pack> overlay` (a catalog pack name; headings inside a code fence are ignored). The overlay append that C removed ("removed in C") wrote a whole overlay file, which has `## ` headings of its own, so the end is found in this order: (a) the first boundary (a later `## ` heading outside a fence, or EOF) at which the section body, hashed (sha256 of the body with CRLF as LF, trimmed), is a version recorded in `core/migrations/pack-overlays.yml`; (b) otherwise, when the body opens with a `# ` title (the shape of an overlay file), the next `## <pack> overlay` heading or EOF; (c) otherwise the next `## ` heading or EOF. This also applies inside an extracted `## local overlay` region, because that region runs to EOF.
2. The sections are removed; all other text, including the user's `## local overlay`, is kept byte for byte and merged as in 012.
3. A removed section whose body hash is a recorded catalog version is dropped (the pack module replaces it). Any other section is user edited: it is moved, never dropped, to `.agents/instructions/migrated-<pack>-<agent>.md`, a row is added to `.agents/instructions/INDEX.md`, and a WARN is printed. An unreadable or missing `pack-overlays.yml` treats every section as user edited (the safe side).
4. Stash and restore per 012 (`stash-restore.md`) covers the whole operation.
5. The `## local overlay` region (heading to EOF) is merged verbatim: no trailing newline is added or removed, its line endings are kept (fix after T090, D13). The join before it follows the catalog file (LF).

### Leftovers of installs made before C (fixes after T090: D1, D2, D11)

`LegacyCleanup.fs`, run by `apply` and `update` before the user-artifact detection. A copy is tool-made when its hash equals the current catalog source or a version in `core/migrations/history.yml` (data-model.md); only tool-made copies are deleted, and nothing is deleted through a link.
1. `.agents/skills/<n>` with a catalog name (now or recorded) that the install no longer wants there (a `run_only` skill, a module, a support folder no `user_command` skill uses, a skill of a pack that is not enabled, a retired skill): tool-made, removed. User edited: a `run_only` skill, module or host-less support folder is moved to `.agents/custom/migrated/<n>/` (`-2`, `-3` when taken) with a WARN naming the path and `reins skills add` (after giving it a name of its own); anything else is kept with a WARN.
2. Host skill folders `.claude|.cursor|.windsurf/skills/<n>`: our link into `.agents/` whose target is gone is removed (also for a host that is not synced). A real copy that is tool-made is removed when the install no longer wants the skill, or when the host is synced now (sync links the current copy); a user-edited `run_only`/module copy is moved as in 1; any other copy is kept (sync WARNs).
3. Host agent files `.claude|.cursor|.windsurf/agents/<a>.md` (real files of a catalog agent or of a project agent): pack overlay sections are stripped as above (a user-edited section that only the host copy has goes to `.agents/instructions/`). A copy whose rest is a recorded core version (for a project agent: the project file without its pack sections) and whose `## local overlay` text is also in `.agents/agents/<a>.md` is tool-made: removed for a synced host, so sync links it. Otherwise it is kept, without pack sections, with a WARN.
4. Host rule files: a tool-made copy is removed for a synced host (sync links the current rule).
5. A host folder that is itself a link (the old whole-folder link into `.agents/`) is skipped; its entries are the `.agents/` ones.

## Thin agent definition

```markdown
---
name: developer
description: Implements exactly one tracker task. Talks only to the orchestrator.
roles: [implement]
modules_index: .agents/agents/developer/modules/INDEX.md
---
# Developer
Output contract: code + tests for the card's task; handoff per brief.
Invariants: one task; no specialist-to-specialist calls; `br` only; no commit/push.
Before coding, read your module index and load what the task needs; list what you loaded in `modules_loaded`.
```

Agent definitions MUST contain only role, output contract, invariants and the index pointer (FR-033). Target: ≥50% average reduction from the A baseline (SC-010).

## Orchestrator kernel (`core/agents/coordinator.md`, D)

The kernel MUST contain only these parts (FR-015, FR-026), ≤ 190 lines together with any always-on skill text (SC-001):
- preflight;
- session bind;
- lane proposal from `reins lanes`, with the human confirming by id (FR-004);
- the loop: `step next` → for each card, dispatch per host adapter → `step done` → repeat;
- gate cards relayed to the human verbatim;
- invariants: no specialist work, never open artifact bodies (FR-028), never call `specify workflow`, single writer.

Lane and phase guidance becomes role modules. `sdlc-orchestrator/SKILL.md` tables become generated (verify V12).

## Host adapters (D9: fixed per host, not per step; implemented in D, T096)

One table in code: `HostAdapters.table` (`src/Agentic.Tool/HostAdapters.fs`). Prompt for every isolated run (a fixed string; only the path and the mark vary): `Read and follow the brief at <brief_path>. Write the handoff exactly where it says. [reins:<mark>]`. The mark is random and new for every attempt; it links the model calls in the log of the host to the attempt (020 FR-026).

| Host | Status | Isolation (`card.isolation`) | Dispatch (`card.dispatch`) | `/speckit.*` command file in brief | Model per run |
|---|---|---|---|---|---|
| `claude` | proven | `native-subagent` | `{host, isolation, status, prompt, subagent_type, model?}`: Agent tool, `subagent_type=<agent>` | `.claude/skills/speckit-<stem>/SKILL.md` | Agent tool `model` |
| `copilot` | unverified | `headless-session` | `argv` = `copilot -p <prompt> -C <project root> --session-id <uuid> [--model <m>] [extra_args…]`, `cwd` = project root | `.github/skills/speckit-<stem>/SKILL.md` (Spec Kit copilot integration, skills mode default) | `--model` |
| `gemini` | unverified | `headless-session` | `argv` = `gemini -p <prompt> [-m <m>] [extra_args…]`, `cwd` | `.gemini/commands/speckit.<stem>.toml` | `-m` |
| `opencode` | unverified | `headless-session` | `argv` = `opencode run [-m <m>] [extra_args…] <prompt>`, `cwd` | `.opencode/commands/speckit.<stem>.md` | `-m` |
| `cursor`, `windsurf`, `codex`, `agents-md`, `manual` | unsupported | `none` | none: `step next` refuses (Q4) | none | none |

### Rules

- `HostKind` has `copilot | gemini | opencode` (manifest `hosts`/`host`, `--host`, `recommend --hosts`; `sync-to-host.ps1` `$Known`). They are selected explicitly only; there is no detection signal (`.github/copilot-instructions.md` stays a Codex signal). `sync` makes no folder projection for them: the brief points at `.agents/` paths.
- The lane host (fix after T099, A1): the manifest `orchestration.lane_host` when set (it must be one of `hosts` and not unsupported; else `step next` refuses with exit 1 and `verify` WARNs: `orchestration.lane_host '<h>' is not one of the manifest hosts …` / `… has no lane support …`; a value that is not a string, e.g. `5`, is refused the same way, R14); otherwise the first **proven** host of the manifest `hosts` (else `host`, else `claude`) in manifest order, and only when there is none the first **unverified** one (`[copilot, claude]` → `claude`). The card carries it as `host`. None: `step next` refuses with exit 1 before it starts or resumes anything, also for a run started before D: `lanes are not supported on host <hosts>; supported: claude; unverified: copilot, gemini, opencode. …`. Skills and rules are still projected for every host.
- `dispatch.argv` is the table template plus `brief_path`, the mark, the project root and a new chat id (copilot; no id when `extra_args` name a chat themselves), the model and `orchestration.hosts.<host>.extra_args` (manifest, strings, appended verbatim) only. It is run as an argument list without a shell (FR-022); agent output is never interpolated. The `next:` line says so for a headless host.
- No adapter adds an approval-bypass flag by default (Q5): no `--yolo`, `--allow-all*`, `--allow-tool*`, `--trust*`, `--no-ask-user`, `--force`, `-y`/`--yes`, `--no-sandbox`, `--dangerously-*`. Only `extra_args` can add one (the human's opt-in); `verify` (check `hosts`) WARNs and names each such flag with its value (`--allow-tool shell`, `--sandbox disabled`). Flags whose effect depends on the value (`--approval-mode`, `--permission-mode` with a value other than `default`, `plan`, `manual`, `read-only`, `ask`, `suggest`, `prompt`, `on-request`, `untrusted`, or with no value) get a separate WARN that says "review it" instead of claiming a bypass (fix after T099, E11); so do `--add-dir <dir>` (copilot, claude) and `--allowedTools` (claude) (R12). Host-specific: cursor `-f`/`--force` is a bypass; `-f` is not flagged for another host (opencode `run -f` attaches a file). A headless run that stops on a permission prompt ends without a valid handoff, so `step done` rejects or fails the run and the report shows it.
- A card reprinted by `step next` (already dispatched) gets `host`, `isolation` and `dispatch` recomputed from the current manifest, so a changed `extra_args` reaches it (E11). When the lane host changed, the card is issued again for the new host with `run.json` and `brief.md` rewritten and a `host_changed` event (R11).
- `verify` (check `hosts`, never FAIL): WARN for each `unverified` host in the manifest; WARN when no manifest host has a lane adapter or `orchestration.lane_host` is invalid. The tier warning (FR-092) names hosts whose row has no per-run model selection.
- `orchestration.hosts.copilot.allow_tools {<role>: [rule]}` (spec 023 FR-016): what a session of Copilot for that role may do without asking, `write(<path>)` and `shell(<command>)`; the card turns each into `--allow-tool=…` with an absolute path. `verify` FAILs for a rule that cannot be meant (another kind, a round bracket or anything after the closing one, a brace or a comma in a path) and for an argument in `extra_args` that gives more rights, with which no card goes out in a session; it WARNs for a rule for the shell that is not known to be plain, and for a path that is a link, or holds one at its top that leads out of it.
- `orchestration.run_in {<role>: subagent | session}` (spec 023 FR-005; default `subagent`): `session` is there on Claude Code (`host-session`, started by the coordinator with `start_session` or `claude --bg`) and on Copilot; on another host, and for `fork`, `step next` hands no card out and `verify` (check `hosts`) FAILs. Without the prompt hook, or when `extra_args` choose the chat, the card goes out as before and `step next` WARNs.
- A headless session MUST start in the project root with no conversation input other than the prompt (FR-027, US5-AS2).
- The same `brief.md` is valid on every host; only the command-file line differs (FR-024, SC-006).
- UNVERIFIED until a live run (T101): copilot `-C` and `--model`, non-interactive tool approval without a bypass flag; gemini and opencode entirely.

### Hooks per host (FR-069, FR-073)

| Host | Hooks (session start, prompt submit, pre-edit, pre-bash, post-tool) | Where `apply` installs them | Gate verdicts (D4) |
|---|---|---|---|
| Claude Code | yes, for every project whose hosts include `claude` (since D; no switch) | `.claude/settings.json` (add-only merge; the user's entries are kept; ours are removed when `claude` leaves the hosts) | human-attested: `prompt-submit` records the human's exact answer, `step done --verdict` needs it; a run starts only with the hooks installed |
| Copilot | the ones in `.claude/settings.json` run in Copilot CLI too, in a folder the human trusts there (the tool never grants that, Q5), and are answered in its form (spec 023 FR-017; tried offline). None of its own | none; a project without `claude` in its hosts has no hooks. With both, a `PreToolUse` entry for `lsp` too | unattested (`verify` WARN); an answer in a chat of Copilot is never recorded as the human's (spec 023 FR-018) |
| Gemini / OpenCode | not installed (unverified) | none | unattested (`verify` WARN) |
| Cursor | UNVERIFIED (`.cursor/hooks.json` exists in `settingsFiles`; event set not checked) | none | no lanes |

- Every hook entry point is one `reins` call; no `.sh` or `.ps1` hook script, no POSIX shell (the existing pack hook example `hooks/block-unsafe-publish.sh` is not a model). Hooks are time-boxed and fail closed only for `required` checks, with a readable message.
- `pre-edit` and `post-tool` stand down unless an agent-step session is in progress (an engine run whose persisted workflow has a `type: agent` step); a run started before D (no agent step) is a legacy run: the hooks stand down for it and `step next` still hands out its gate cards. `session-start` and `prompt-submit` run in every project with a manifest that has at least one session under `_code_agent/` (a folder with `state.json`, open or closed): tool status line; workspace card and wrong-workspace check. In a project with no session at all they are silent: they print nothing, write nothing and raise no notice (a project that only has the pipeline installed gets no card on every message).
- Fallback where hooks are unverified or absent: `step next` refusal (FR-068) and `step done` usage checks (FR-070). Hooks are an addition, not the baseline.
- D4: the attest mode of a run is pinned when it starts; since the fifth fix round a run on lane host `claude` starts only with our `prompt-submit` and `pre-bash` handlers in `.claude/settings.json` (always `attest: hook`; otherwise `step next` asks for `reins apply`), and a gate verdict is taken only while both are still there. `pre-bash` (matcher `Bash`) blocks, heuristically, a Bash command that runs `reins hook …`, starts or feeds a Claude Code session, names the per-user run state or runs a human-only command (also `--accept-protected` and `step close`) while the Bash guard is on, and binds a pipeline session's gate cards to the chat that runs `reins step next <session>`. The Bash guard is on while the project has a run lock in the per-user state that the tool has not recorded completed, superseded by a restart, or released by the human's `reins step close <session>` (so also for a failed, aborted or refused run; session `state.json`, the run copy and the engine state cannot switch it off; a run without a lock falls back to the old reading, a legacy run keeps it off). `pre-edit` blocks the per-user run state and the tool-owned `_code_agent/` files in the same states; its other blocks keep the "in progress" meaning above. Details: [agent-step-and-cli](./agent-step-and-cli.md) "Human-attested gate verdicts".

### Code-intelligence layers per host (increment E, FR-063)

| Layer | Needs | Claude Code | Copilot / Gemini / OpenCode | Cursor |
|---|---|---|---|---|
| `map` slice | file in the brief | yes | yes | yes |
| `structural` (ast-grep) | CLI on PATH | yes | yes | yes |
| `fallback` | host file tools / shell | yes | yes | yes |
| `query` (Serena MCP) | MCP reachable from the isolated agent | **UNVERIFIED** for subagents | **UNVERIFIED** | MCP wired today (not verified for headless) |

`step next` records `query: available|unavailable` in `run.json` per dispatch (probe or manifest declaration; method decided in E). MCP wiring exists today only for Cursor, Claude Code and Windsurf; the three first-wave headless hosts have none, so `query` is best-effort there.

## Supersedes and extends

- `specs/012-preserve-user-overlays/contracts/overlay-ownership.md`: package-owned agents are no longer modified by pack overlays. Pack modules join the "skill" kind. User-created detection is unchanged.
- `specs/012-preserve-user-overlays/contracts/stash-restore.md`: unchanged, and it wraps the migration.
- `specs/009-pipeline-flow-refresh/contracts/catalog-skill-ownership.md`: modules are catalog-owned skills under the same ownership rules.
