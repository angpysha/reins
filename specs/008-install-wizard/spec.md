# Feature Specification: Install Wizard (Toolchain Bootstrap)

**Feature Branch**: `ai-pipleine-refactor`

**Created**: 2026-07-19

**Status**: Draft — **separate feature** (helps install all pipeline tools); setup agent increment added 2026-12-17, **in progress** since 2026-12-21 ([plan](./plan.md), [tasks](./tasks.md)); the wizard parts (FR-001, FR-002, FR-004, FR-006, FR-008) are built inside the setup agent (T015, partial); FR-007 is not

**Related**: [`../003-agentic-tool/spec.md`](../003-agentic-tool/spec.md) (CLI as-is),
[`../005-stable-flow-observability/spec.md`](../005-stable-flow-observability/spec.md)
(stable apply/verify), [`../007-basic-session-ui/spec.md`](../007-basic-session-ui/spec.md)
(optional post-install UI step)

**Input**: Provide a **wizard** that guides installing and verifying the full toolchain:
Agentic.Tool / `agentic-tool`, Spec Kit (`uv` + `specify`), host projection, optional
code-search/legacy-discovery, adapt/apply readiness — so humans are not left stitching docs alone.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Guided First-Time Install (Priority: P1)

A developer new to the pipeline runs an install wizard, answers a few prompts (target
repo, host, whether to init Spec Kit), and ends with a verified scaffold — or a clear
list of what failed and how to fix it.

**Why this priority**: Installation friction is the #1 adoption blocker; stability starts
at bootstrap.

**Independent Test**: Empty temp repo; complete wizard happy path; `needs_adapt` or
ready state as chosen; verify reports pass or actionable warnings.

**Acceptance Scenarios**:

1. **Given** a target directory, **When** the wizard runs the install step, **Then**
   `agentic-tool install` (or equivalent) scaffolds `.agents/` and stub manifest.
2. **Given** the human opts into Spec Kit, **When** the wizard reaches that step,
   **Then** it checks/installs prerequisites (`uv` / `specify` as needed) and runs or
   clearly instructs `specify init` for the chosen host integration.
3. **Given** all steps succeed, **When** the wizard finishes, **Then** it shows a
   checklist of what was installed and the next action (e.g. “Run .agents adapt”).
4. **Given** a step fails, **When** the wizard stops that step, **Then** it shows the
   error, what was already done, and a safe retry/skip path (no silent half-success).

---

### User Story 2 - Install Stack Packs / Skills via Wizard (Priority: P1)

After or as part of adapt, the wizard helps select or confirm tech-stack packs so the
correct skills are applied — without requiring the human to know every pack name.

**Independent Test**: Choose a known stack path in the wizard; recommendation/apply
results include the expected pack skills.

**Acceptance Scenarios**:

1. **Given** stack signals or human stack answers, **When** the wizard proposes packs,
   **Then** the human can confirm/edit before apply (no silent pack selection without
   confirmation — aligns with human review).
2. **Given** confirmation, **When** apply/sync/verify run from the wizard, **Then**
   stack-specific skills are present and verify is run.
3. **Given** the human declines adapt now, **When** the wizard exits, **Then** install
   scaffold remains and next steps explain how to adapt later.

---

### User Story 3 - Doctor / Re-run Wizard Later (Priority: P2)

On an existing repo, the wizard (or “doctor” mode) re-checks tools: global `agentic-tool`,
Spec Kit, host projection, catalog staleness, optional UI, and reports what’s missing.

**Independent Test**: Break one dependency (e.g. remove `.specify` while enabled); doctor
flags it with fix action.

**Acceptance Scenarios**:

1. **Given** an existing pipeline repo, **When** doctor/wizard re-check runs, **Then**
   each toolchain component is marked ok / missing / stale.
2. **Given** catalog stale, **When** the human accepts repair, **Then** wizard offers
   apply + sync + verify.
3. **Given** basic UI feature is present in catalog later, **When** doctor lists
   optional components, **Then** UI can be offered as an optional install/start step
   without being mandatory.

### Edge Cases

- No network / cannot install `uv` or dotnet tool → wizard fails that step with offline
  instructions; does not claim success.
- Wrong host selected → human can re-run projection step without full reinstall.
- Spec Kit declined → mark SPEC-KIT DEGRADED path and continue other steps.
- Windows vs macOS vs Linux → wizard detects OS and uses matching install commands.
- Partial apply already done → wizard detects `status: ready` vs `needs_adapt` and
  branches correctly.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: A wizard MUST guide install of the core toolchain components needed for
  the pipeline (at minimum: `agentic-tool` install into target, host entry files,
  Spec Kit option, verify).
- **FR-002**: Wizard MUST support explicit human confirmation before applying packs/
  skills (propose, don’t silently lock stack).
- **FR-003**: Wizard MUST run or invoke verify and present pass/warn/fail clearly.
- **FR-004**: Wizard MUST be re-runnable (doctor mode) on existing repos.
- **FR-005**: Wizard MUST NOT store secrets in its logs or summary output.
- **FR-006**: Wizard MUST document or perform OS-appropriate commands for prerequisites
  (dotnet tool, `uv`/`specify`, optional code-search).
- **FR-007**: Wizard MAY offer optional post-steps (start basic session UI, open docs)
  without requiring them for success.
- **FR-008**: Wizard failure MUST leave the repo in a recoverable state with a written
  summary of completed vs pending steps.

### Setup agent (owner, 2026-12-17)

The wizard is delivered first as a setup agent: an agent the human starts in a chat, which drives the
existing CLI step by step. It is a `user_command` skill (proposed name `pipeline-setup`), not a lane and
not a role, so it never runs inside a lane session. The steps that already exist are wrapped. Steps
whose tool is not built yet show as `not available yet` and do not fail the setup.

```mermaid
flowchart LR
  D["Detect: hosts, existing install, old skills"] --> I["install or update --preserve-user"]
  I --> T["tools check: remediation per tool"]
  T --> S["Old skills: keep as own, take catalog, or skip (per skill, human)"]
  S --> M["Indexes: memory reindex; code map when 014 E exists"]
  M --> C["Chat import offer (016 F, when it exists)"]
  C --> V["verify and summary"]
```

- **FR-009**: The setup agent detects:
  - the hosts in use (014 host detection);
  - whether the project already has an install (`.agents/`, manifest) and its catalog version;
  - every skill outside the catalog in the project folders the human names (open question 4: the agent proposes `.claude/skills/`, `.github/skills/`, `.agents/custom/` and the copies `update` moved to `.agents/custom/migrated/`, and never reads outside the project).

  It reports them before it changes anything.
- **FR-010**: It proposes `install` for a new project and `update --preserve-user` for an existing one, shows the exact command, and runs it only after the human confirms. These commands stay human-only during a lane session (014 Bash guard). When a lane session is in progress, the agent shows the commands for the human to run in a terminal and runs none itself.
- **FR-011**: It runs `tools check` and turns each failed tool into one remediation line (the command for the OS, or why the tool is optional). An optional tool that is absent is a `skip`, not a failure.
- **FR-012**: It handles old skills one at a time. For each skill it shows the name, description, size in estimated tokens, and whether a catalog skill has the same name. The human picks one of:
  - **keep as own skill**: `skills add <path>` with the roles the human chooses, or class `user_command`;
  - **take the catalog version**: the old copy stays in `.agents/custom/migrated/` and is never deleted;
  - **skip**.

  A skill from outside the project goes through the vendoring path (014 FR-075), not `skills add`. The agent never edits a skill's own files.
- **FR-013**: It builds the indexes that exist:
  - `memory reindex` (016);
  - the code map (`map build`, 014 E1), plus a report of the project languages that have no `map` or `query` coverage (014 FR-062).

  When the map provider is not installed it states "no code map", shows the install line from `tools check`, and names the layers that are available.
- **FR-014**: Once 016 F ships, it offers `memory import --dry-run` and shows what a real import would read. It never starts an import without the human's yes.
- **FR-015**: It ends with `verify` and the summary of FR-008: each step as `ok`, `fail`, `skip` or `not available yet`, with the next command for every `fail`. Run again on a set-up project (FR-004), it changes nothing that is already in order.
- **FR-016**: It writes no secret and no chat text into its summary or into the project (FR-005). Skill contents are shown by name, description and size only, not copied into chat.
- **FR-017** (owner, 2026-12-21): Every human decision the setup agent asks for is recorded in the gate decision store of spec 018 (`GateRecords.fs`, under git's common directory): the folders to scan, install or update, each tool remediation the human acts on, each old skill (keep, catalog, skip), the index builds, the chat import and its collect. A record has gate `setup-<step>`, gate kind `setup`, source `chat`, the project files the human was shown (path and hash, never a copy), the agent's one-line recommendation, the answer and the reason (secret-scanned). This is the "FDE with a human first, then automate" model: the decisions are read later with `reins gates decisions`. A decision the store already holds for an old skill is not asked again (FR-015).
- **FR-018** (owner, 2026-12-22): The setup agent takes in the chat history (016) as guided steps, each after the human's yes: `memory import --dry-run` (what would be read), `memory import` (prints the extraction card), the agent dispatches the card as one subagent on the cheap tier exactly as the card says, `memory import --collect <batch>`, then `memory proposals` with the human accepting or rejecting each item or all at once. Every yes or no is recorded (`chat-import`, `chat-import-collect`, `chat-accept`).
- **FR-019**: `reins memory summary [--json] [--write] [--create-index]` is a mechanical summary (no model) of the accepted, not superseded memory entries: grouped as decisions, preferences, dead ends and open questions, with counts, and for each item its entry id and date only (owner, 2026-12-22: no chat reference in the file; it stays available through `reins memory show <id>`). `--write` (after the human's yes, recorded `chat-summary`) regenerates `.agents/instructions/chat-summary.md` and links it from `.agents/instructions/INDEX.md`, so `project-instructions` loads it for every role. The file is regenerated, never hand-merged: a file of that name without the generated marker is refused. The text is secret-scanned before it is written; a hit refuses the write. INDEX.md is created only with `--create-index` (the human's yes, recorded `chat-summary-index`).
- **FR-020**: The index step runs after the entries are accepted: `memory reindex`, `map build`, and the language-coverage report of `verify` (FR-013).
- **FR-021**: `reins setup style` collects mechanical facts (no model, no network): languages by file extension, the paths of `.editorconfig`, formatter and linter configs, and naming and layout samples (symbol names and file paths only, capped; from the code map when it is built, else from a plain scan), writes them to the per-user state and prints a card for one cheap subagent (tier simple). The card asks for a short code-style draft where every rule cites its evidence (a listed config path or a listed sample) and every unknown is a question for the human. `reins setup style --collect <file>` validates the draft: size caps, the required sections (Languages, Naming, Layout, Formatting, Open questions), a source on every rule, a source that is not in the facts is refused, no secret. It shows the draft and writes nothing.
- **FR-022**: `reins setup style --write` (after the human's yes, recorded `style-write`) writes the validated draft to `.agents/instructions/code-style.md` and links it from INDEX.md (created only with `--create-index`). When the file exists and differs, it shows a diff and refuses; only `--overwrite` after a second yes (`style-overwrite`) replaces it. `implement-code-standards` points at that file when it is present. The setup skill never edits a skill's own files.
- **FR-023** (owner, 2026-12-22): Step 8 of the setup agent (the optional semantic index, spec 014 E3) leaves the index build to the human. The agent shows `reins semantic coverage`, asks for the provider, runs `tools check` and `semantic use`, then `reins semantic status` (read-only: it looks for an index that already exists, built by reins or outside it, through the provider's own read calls: codesearch `.codesearch.db/metadata.json` and `stats`, mcp-codebase-search `list_codebases` matched by path or name). The state is `fresh`, `stale` (basis said: the reins stamp commit against HEAD, or the provider's timestamp against the last change to tracked files), `exists, freshness unknown` or `absent`. `fresh`: the agent says so, records `semantic-build` as `skip-existing` (outcome `semantic-build=skip(existing)`) and asks for no build. Any other state: it shows the output of `reins semantic build --print` (the exact provider command for the human's OS and this project, nothing run), waits until the human says the build is done, runs `semantic status` again and records `done` (or `fail` with the print command as next). The agent never runs `reins semantic build` or the provider's indexer; `reins semantic build` stays for the human's own use in a terminal, with no time limit (it runs until the provider exits, shows that it is running and stops on Ctrl+C; the key `build_timeout_minutes` is retired and only warned about). `semantic status` writes the reins stamp (and the codesearch `.gitignore` line) when an index built outside reins is fresh by the provider's timestamp. The agent not running the build is an instruction (see enforcement `setup-semantic-build-is-human`).

### Key Entities

- **WizardStep**: Ordered bootstrap step with status ok/fail/skip
- **ToolchainComponent**: agentic-tool, Spec Kit, host projection, packs, optional UI
- **WizardSummary**: Completed/pending/failed steps + next actions
- **DoctorReport**: Re-check results for an existing repo

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: A new contributor can complete happy-path wizard on an empty repo and
  reach a defined next action (adapt or ready) without reading more than the wizard UI/
  prompts.
- **SC-002**: Failed prerequisite steps produce named remediation (not only a generic
  exit code).
- **SC-003**: Doctor mode detects at least: missing Spec Kit when enabled, stale
  catalog, missing `.agents` scaffold.
- **SC-004**: Pack/skill apply from wizard never completes without human confirmation
  of the proposed pack set.
- **SC-005**: Wizard summary lists every toolchain component touched with outcome.
- **SC-006**: On a fixture project with two old skills (one named like a catalog skill), the setup agent
  asks about each one, never deletes a copy, and a second run changes nothing.
- **SC-007**: On a synthetic project with synthetic chat transcripts, the four guided steps (history, summary, indexes, code style) each show the exact command, run only after a yes, and every decision is listed by `reins gates decisions --gate setup`. No chat text and no secret reaches `chat-summary.md` or `code-style.md`.

## Assumptions

- Wizard can wrap existing CLI (`agentic-tool`, `specify`, `pwsh` scripts) rather than
  reimplementing apply logic.
- Exact UX (CLI prompts vs local web wizard vs both) decided at plan/grill when
  prioritized — capability is required either way.
- Does not replace coordinator SDLC; only bootstrap/repair.
- Aligns with constitution: human confirms packs; no secrets in output.

## Open Questions (when prioritized)

1. CLI wizard first vs local web wizard first (or thin CLI that can open web)?
2. Should wizard install global `agentic-tool` from local nupkg automatically or only
   verify it’s already installed?
3. Include legacy-discovery / mcp-codebase-search as optional wizard steps in v1?
   **Decided (owner, 2026-12-18): no.** v1 builds only the code map (014 E1 shipped it); legacy-discovery and mcp-codebase-search are not wizard steps.
4. (setup agent) Is the host's user-level skill folder (for example `~/.claude/skills/`) also scanned for old skills, or only the project? Scanning it reads outside the project.
   **Decided (owner, 2026-12-18): only the project.** The agent never reads the host's user-level folders. The human names the folders inside the project to look in; the agent proposes the default ones (`.claude/skills/`, `.github/skills/`, `.agents/custom/`, `.agents/custom/migrated/`) and scans only what the human confirms.
5. (setup agent) Which hosts get the `pipeline-setup` command first: Claude Code only, or every host with `user_command` support?
   **Decided (owner, 2026-12-18): Claude Code and GitHub Copilot first; not Cursor in v1.**
