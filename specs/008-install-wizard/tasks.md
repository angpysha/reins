# Tasks: 008 Setup Agent

Scope per [plan.md](./plan.md). Format as in 016, 017 and 018: `- [ ] T### what — files — done when: …`. Ticked tasks have their done-when clause met on this branch; a task left open says `partial:` or `not done:` and what is missing. Every task leaves `dotnet build src/Agentic.Tool` and `dotnet test tests/Agentic.Tool.Tests` green.

Open questions 1 and 2 of the spec (CLI or web wizard, global install from a nupkg) belong to the later wizard increment; nothing here decides them.

```mermaid
flowchart LR
  T001 --> T002 --> T003 --> T007
  T002 --> T004 --> T007
  T002 --> T005 --> T007
  T002 --> T006 --> T007
  T007 --> T008 --> T009 --> T010 --> T011
```

## Setup agent

- [x] T001 Plan, tasks, FR-017, status — `specs/008-install-wizard/{spec,plan,tasks}.md`, `specs/README.md` — done when: FR-017 (every human decision in the 018 store) is in the spec, each task here names files and a done-when, and the README row says the setup agent is in progress
- [x] T002 Gate kind `setup` and record kind `setup_decision` — `src/Agentic.Tool/GateRecords.fs` — done when: `gateKindOf "setup-old-skill-x"` is `setup`, `gates decisions --gate setup` lists them, and the existing 018 tests pass unchanged
- [x] T003 `setup detect` — `src/Agentic.Tool/Setup.fs` (new), `Agentic.Tool.fsproj`, `Program.fs` (one verb) — done when: it reports hosts and their source, install and both catalog versions, an open lane session, the proposed folders, and for confirmed folders each old skill (name, description, est. tokens, collision, state), writes nothing, skips links, byte-identical catalog copies and `speckit-*`, and refuses an absolute, `~`, `..` or link-out folder (FR-009, Q4)
- [x] T004 Lane session rule — `Setup.fs` — done when: with an open run lock `detect` marks `install_step` `shown_only` and `human_only` and prints "do not run it"; after the run ends it is `needed` again (FR-010)
- [x] T005 `setup record` — `Setup.fs` — done when: a known step with an allowed answer writes one record (gate `setup-<step>`, kind `setup`, source `chat`, attestation `unattested`, saw hashes, recommendation, secret-scanned reason); an unknown step, a wrong answer or a `--saw` outside the project writes nothing; a new answer names the earlier record it supersedes; every record is in `gates decisions` (FR-017)
- [x] T006 `setup summary` — `Setup.fs` — done when: every step prints once as ok, fail, skip or not-available-yet, an unreported step is `skip (not reported)`, a fail without its next command is refused, the output is secret-redacted, exit 1 on a fail (FR-015, FR-016)
- [x] T007 The `pipeline-setup` skill — `core/skills/pipeline-setup/SKILL.md` (new), `core/skills.yml`, `src/Agentic.Tool/Program.fs` (install pre-skill list), `tests/.../SkillMetaTests.fs` — done when: it is a `user_command` skill with `disable-model-invocation: true`, `install` places it in `.agents/skills/`, the Claude sync links it into `.claude/skills/`, each step shows the exact `reins` command and waits for a yes, and verify V9, V12, V15 and V17 are OK
- [x] T008 Tests — `tests/Agentic.Tool.Tests/SetupTests.fs` (new), `Agentic.Tool.Tests.fsproj` — done when: fresh project, existing install with two old skills (one named like a catalog skill) and a kept-as-own skill, a lane session in progress, outside folders (and a link out), a second run that changes nothing, record refusals and supersession, redaction and summary rules pass; the tests use the portable helpers (`/` in shown paths, ordinal order, CRLF-safe, `TestHelpers.deleteTree`), but they ran on macOS only (T013)
- [x] T009 Records — `core/enforcement.yml`, `src/Agentic.Tool/Help.fs`, `docs/reference/cli.md`, `scripts/gen-cli-docs.ps1` — done when: four enforcement rows with honest status exist (two partial with their gap, one instruction, one partial), `reins help setup` and the generated CLI docs agree; the lane docs did not change (V12 OK)
- [x] T010 Scratch run of the packed tool — none (a check) — done when: `scripts/build-tool.ps1 -Pack -Version 0.11.1-local.2` is installed to a scratch `--tool-path` and `install`, `setup detect`, `tools check`, `update --preserve-user`, `skills add`, `memory reindex`, `map build`, `memory import --dry-run`, `setup record`, `gates decisions`, `verify` and `setup summary` run on a scratch git project; findings fed back (the `speckit-*` skills; the `skills add` apply that needs an adapted project)
- [ ] T011 partial: the skill now walks the whole 016 flow (dry run, import, card dispatch, collect, proposals, accept; FR-018) and the CLI side was run from a local pack with a fake subagent output (T022); not done: a live chat on both hosts dispatching the card to a real cheap-tier subagent (with T014)
- [ ] T012 partial: `sync-to-host.ps1` has a `copilot` row that links every `.agents/skills/` skill (the `user_command` skills, so `pipeline-setup`) into `.github/skills/<name>` (relative link, copy fallback), records what it projected in `.agents/host-projection.json`, never projects or removes `speckit-*` or a folder the record does not name; `verify-pipeline.ps1` checks the copilot links and recorded copies; `.github/skills/` is now in `HandoffRules.protectedAreas` too (it was only in `Protected.roots`); tests `CopilotSkillsTests`; a packed tool put `.github/skills/pipeline-setup/SKILL.md` on a scratch project with `--host copilot` — not done: a live Copilot session that lists and starts `/pipeline-setup` from that folder (with T014)
- [ ] T013 not done: run the new tests and the scratch flow on Windows — done when: CI on `windows-latest` is green for `SetupTests` (CI was not run from this branch)
- [ ] T014 not done: a live run of `/pipeline-setup` in Claude Code and in Copilot against a scratch project — done when: the chat shows the commands, waits for each yes, and `gates decisions --gate setup` lists the answers
- [ ] T015 partial: `reins setup prereq` (tools.yml install line per OS; `git` and `uv` rows added; FR-001, FR-006), `setup packs` (file and PROJECT.md evidence per pack and feature; applied through `/pipeline-adapt` and `reins recommend`, placed before old skills so `skills add` works; FR-002), `setup doctor` (read-only, only what needs attention with its command; FR-004) and `setup summary --write` (written summary, rerun continues from the failed step; FR-008) are built and tested (`SetupDoctorTests`); not done: the doctor does not run `reins verify` itself, the optional UI (FR-007), a live run of the doctor and packs steps in a chat on both hosts (with T014), and CI on Windows (T013)

## Increment 2: history, summary, indexes, style (FR-018 to FR-022)

- [x] T016 Spec, plan, tasks — `specs/008-install-wizard/*` — done when: FR-018..FR-022 and SC-007 are in the spec
- [x] T017 `memory summary` and `InstructionsIndex` — `MemorySummary.fs`, `InstructionsIndex.fs`, `Program.fs` — done when: grouping, counts, entry id and date (no chat reference), `--json`, `--write` with the INDEX row, the generated-marker refusal and the secret refusal pass tests
- [x] T018 `setup style` facts and card — `SetupStyle.fs`, `CodeMap.fs` (`mapSymbols`) — done when: languages, config paths and capped samples appear in the facts, from the map when built
- [x] T019 `setup style --collect` and `--write` — `SetupStyle.fs` — done when: no evidence, too big, secret and missing section are each refused, a diff is shown for an existing file and nothing is overwritten without `--overwrite`
- [x] T020 Skill and module — `core/skills/pipeline-setup/`, `core/skills/implement-code-standards/` — done when: steps run in the order history, summary, indexes, style, verify and V9, V12, V15, V17 are OK
- [x] T021 Tests — `tests/Agentic.Tool.Tests/SetupHistoryStyleTests.fs` — done when: all of the above and every decision in `gates decisions` pass
- [x] T022 Scratch run of a local pack with fake subagent outputs — none (a check) — done: pack 0.11.1-local.9 in a scratch `--tool-path`, HOME set to a scratch folder, synthetic transcript: dry run, import, card, collect, accept, summary (with and without `--create-index`), reindex, `map build` (no provider installed here: "nothing built"), style facts and card, a refused draft, collect, write, diff refusal, `--overwrite`, `gates decisions --gate setup`
