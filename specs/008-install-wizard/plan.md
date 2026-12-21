# Implementation Plan: Setup Agent (008 increment)

**Spec**: [spec.md](./spec.md) (FR-009 to FR-022, SC-006, SC-007) | **Date**: 2026-12-21 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (host detection, adapters, skill classes, Bash guard, `map`, `tools check`), [016](../016-session-memory/spec.md) (`memory reindex`, `memory import`), [018](../018-gate-learning/spec.md) (the decision store, `gates decisions`), [019](../019-secret-leak-protection/spec.md) (`Secrets.scan`, `redact`)

## Summary

The wizard of FR-001 to FR-008 is not started. This increment builds the first part of it as a **setup agent**: a `user_command` skill, `pipeline-setup`, that a human starts in a chat on Claude Code or GitHub Copilot. The skill drives the CLI that already exists (`install`, `update --preserve-user`, `tools check`, `skills add`, `memory reindex`, `map build`, `memory import`, `verify`) one step at a time, shows each command, and runs it only after the human's yes. The tool gains one small command group, `reins setup`, for the three things the skill cannot do with the existing CLI:

1. **`setup detect [--folders a,b] [--json]`**: read-only report (FR-009): hosts, install and catalog version, a lane session in progress, the old skills in the folders the human confirmed, each with name, description, est. tokens and whether a catalog skill has the same name.
2. **`setup record --step S --answer A`**: one human decision into the 018 store, gate `setup-<step>`, kind `setup`, source `chat` (FR-017). The store also answers "was this old skill decided already", which is what makes a second run change nothing (FR-015, SC-006).
3. **`setup summary --step NAME=STATUS[:NEXT]`**: the FR-015 summary, one line per step, `ok | fail | skip | not-available-yet`, the next command for every `fail`.

No install or update logic is added: detect reads, record writes one decision record, summary prints.

## Increment 2 (FR-018 to FR-022): history, summary, indexes, style

The skill order becomes: detect, install, tools, old skills, **1 history, 2 summary, 3 indexes, 4 style**, verify. All four follow one pattern: show the exact command, wait for the yes, run, record with `setup record`.

- **History** needs no new CLI: the 016 flow (`memory import --dry-run`, `import`, card dispatch, `--collect`, `proposals`, `accept|reject`) is walked by the skill. Detail goes into a skill module (`core/skills/pipeline-setup/modules/chat-history.md`) to keep SKILL.md within the footprint caps.
- **Summary**: `MemorySummary.fs` (`reins memory summary [--json] [--write] [--create-index]`) over accepted entries; `InstructionsIndex.fs` holds the INDEX.md row writer shared with the style step.
- **Indexes**: only the order changes (reindex after accept, then `map build`, then the `verify` coverage lines).
- **Style**: `SetupStyle.fs`, called by `reins setup style`: facts (no model), card, `--collect <file>` validation, `--write` with a diff when the file exists. The map samples come from `CodeMap.mapSymbols` (new, read-only query); without a map a plain scan gives the same fields.
- `implement-code-standards` names `.agents/instructions/code-style.md` statically (the catalog text changes, the setup skill edits no skill file).

## Technical Context

**Language/Version**: F# / .NET in `src/Agentic.Tool`; Markdown skill in `core/skills/pipeline-setup/`.

**Reused code**: `HostDetect` (hosts, manifest first), `RunGuard.openLocks` (a lane session in progress), `SkillMeta.load` (catalog and project skills, the collision test), `SkillsCli.readFrontmatterKeys`, `Placement.hashFiles` (catalog copy test), `Budget.estTokens`, `PathSafety.escapesProject`, `GateRecords` (store, `basic`, `write`, `latestFor`, `cleanReason`, `sawFile`), `Secrets.redact`, the `install` pre-skill copy and `apply` host skill placement for delivery.

**Storage**: none of its own. Decisions go to the 018 store (git's common directory, never committed). Detect and summary write nothing.

**Testing**: xUnit in `tests/Agentic.Tool.Tests/SetupTests.fs` with synthetic fixtures (a one-skill catalog, temp projects, a temp per-user state folder). A local pack (`scripts/build-tool.ps1 -Pack`) installed to a scratch `--tool-path` runs `install` and the skill's CLI steps on a scratch project.

**Constraints**:
- Agent-facing text in English. Skill file holds instructions only (58 lines); no procedure module was needed.
- Always-loaded budget (V17): the skill adds only its frontmatter description; V17 stays under the 15600 byte cap.
- Hosts in v1 (Q5): Claude Code and GitHub Copilot; Cursor is not delivered to or detected as a setup host.
- v1 builds only the code map step (Q3); no legacy-discovery or mcp-codebase-search steps.
- Detect reads inside the project only (Q4).

## Delivery to hosts

`pipeline-setup` is in `core/skills.yml` as `user_command` with `apply: true`. `install` copies it with the other pre-skills (`Program.fs`), `apply` keeps it in `.agents/skills/`, and the host sync links it into `.claude/skills/pipeline-setup` (Claude Code reads it as `/pipeline-setup`). **Copilot (T012)**: the sync has a `copilot` row that projects the same `.agents/skills/` entries into `.github/skills/<name>` (relative link; copy when links fail). Decisions: (1) only `.agents/skills/`, i.e. the `user_command` skills, as for Claude Code. Role skills (`run_only`) stay in the agent folders: a role skill visible to every Copilot chat could be started outside its role and would break the one-class rule V10/V16 checks (014 FR-084/085); the briefs reach them by `.agents/` path. (2) `.github/skills/` is shared with Spec Kit's `speckit-*` skills and the user's own, so the row never touches a `speckit-*` name, never replaces a folder that differs from the catalog, and removes only what `.agents/host-projection.json` names (a link into `.agents/`, or a copy that still equals the hash recorded when the tool made it; an edited copy is kept with a WARN). (3) The folder stays a protected area for agents (`Protected.roots`; `HandoffRules.protectedAreas` now lists it too); the tool's own writes go through `SafeIO.ps1` and are not agent edits. Not verified: a live Copilot session reading the skill (T014).

## Design decisions

| Decision | Why |
|---|---|
| `setup` is its own verb, not a flag of `install` | install and update stay as they are; the agent shows and runs them itself, after a yes |
| Decision steps and answers are a closed vocabulary (`folders`, `install`, `update`, `tools`, `memory-reindex`, `code-map`, `chat-import`, `chat-import-collect` with yes/no; `old-skill-<name>` with keep/catalog/skip) | the store is read later to learn; free text would make it unlearnable |
| Attestation `unattested`, source `chat` | the agent relays the human's word; no prompt hook attests it. Honest, and 018 can weight it |
| A decided old skill is state `decided`, not asked again | the migrated copy of a catalog-named skill never leaves the folder, so only the store can say it was answered (SC-006) |
| Spec Kit's `speckit-*` skills, links and byte-identical catalog copies are not old skills | found on the first scratch run: `specify init` puts ten of them into `.claude/skills/` |
| An unadapted install has no catalog version; the human's recorded yes counts as in order | otherwise a second run would offer `update` again |
| Summary exit code 1 when a step failed | so a script can see it; every `fail` needs its next command |

## Constitution Check

- **Human review**: every step with a side effect waits for a yes, and the yes is recorded (FR-017).
- **Secrets** (FR-016): descriptions and reasons pass the secret scan; no skill body and no chat text is stored; the summary is redacted.
- **No duplicate logic**: install, update, skills add, map, memory and verify are only invoked.

## Project Structure

```text
specs/008-install-wizard/{spec.md, plan.md, tasks.md}
core/skills/pipeline-setup/SKILL.md      user_command skill (instructions only)
core/skills.yml                          one row
core/enforcement.yml                     four rows (three partial, one instruction)
src/Agentic.Tool/Setup.fs                detect, record, summary, CLI
src/Agentic.Tool/GateRecords.fs          gate kind `setup`, record kind `setup_decision`
src/Agentic.Tool/{Program,Help}.fs       `setup` verb and help
tests/Agentic.Tool.Tests/SetupTests.fs
docs/reference/cli.md                    regenerated
```

## Open

Copilot folder projection: a live Copilot run (T012 partial, with T014); Windows run of the new tests and of the scratch flow (T013); a live chat run of the skill on both hosts (T014); the wizard of FR-001 to FR-008 (doctor mode, packs) is a later increment.
