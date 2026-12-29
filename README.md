# AI Dev Pipeline

A universal, reusable, **agent-orchestrated SDLC pipeline**. Drop it into any repo, run a
one-time `/pipeline-adapt` step, and get a hub-and-spoke set of specialist AI agents that take work from
intake → requirements → design → planning → implementation → testing → review → PR, with
human review gates at every phase.

It is stack-agnostic: project specifics live in a single `pipeline.manifest.json`, and
stack behaviour is layered in via **packs** (dotnet, flutter, node, ios-native, postgres-ef, helm-k8s, …).

**Spec-Driven by default:** the pipeline runs on **[GitHub Spec Kit](https://github.github.com/spec-kit/)**.
Every phase drives the matching `/speckit.*` command. `spec.md` and `plan.md` are the source of truth; the task
list is `br` with tracker `beads` (the default; `tasks.md` is rendered from it) and `tasks.md` otherwise. See [core/skills/spec-kit](core/skills/spec-kit/SKILL.md).

> Extracted and generalized from the DartPubRepo SDLC pipeline.

## What's in the box

```
ai-dev-pipeline/
├── bin/reins.ps1             # installer CLI (pwsh wrapper)
├── core/                            # universal pipeline (synced into a repo's .agents/)
│   ├── SKILL.md                     # legacy pointer → skills/pipeline-adapt
│   ├── agents/                      # 9 genericized agent personas
│   ├── skills/pipeline-adapt/       # native /pipeline-adapt skill (strict parameters)
│   ├── skills/sdlc-orchestrator/    # thin entry skill (starts a run); gates in skills/sdlc-gates, templates in role modules
│   ├── skills/spec-kit/             # GitHub Spec Kit — SDD backbone (/speckit.*)
│   ├── skills/checkpoint/           # local session memory (_code_agent/)
│   ├── rules/                       # universal rules (spec-kit, beads, human-review, DoR, DoD)
│   └── packs/registry.json          # pack signal registry
├── packs/                           # stack overlays (rules, skills, agent overlays)
│   ├── dotnet-minimal/
│   ├── postgres-ef/   helm-k8s/
│   ├── flutter-bloc/  node-typescript/  generic/
│   ├── ios-native/    # Swift / SwiftUI + Azure DevOps CI/CD
├── scripts/                         # build, install-local, sync-to-host, verify
├── docs/                            # workflow guide, install guide, reference specs
└── pipeline.manifest.template.json  # contract template
```

## Quick start (in a target repo)

Requires **PowerShell Core** (`pwsh`) and **.NET 10 SDK**.

### 1. Build & install the tool (this repo — developers)

Version: the root `VERSION` file (catalog, e.g. `0.12.0`) is the single source; local packages
are `<VERSION>-local` (e.g. `0.12.0-local`), beta packages `<VERSION>-beta.N`.

**Beta packages:** prerelease builds are published to GitHub Packages (needs a GitHub token with
`read:packages`, even though the repository is public). See
[docs/install.md — Beta packages from GitHub](docs/install.md#beta-packages-from-github).

**Contributors:** after cloning, run `pwsh ./scripts/install-git-hooks.ps1` once (gitleaks
pre-commit hook; see [docs/install.md](docs/install.md#maintainers-after-cloning-required-once-per-clone)).

```powershell
# From ai-dev-pipeline repo root
pwsh ./scripts/build.ps1              # build + pack → ./artifacts/Reins.*.nupkg
pwsh ./scripts/install-local.ps1      # uninstall old global tool, install from ./artifacts
reins version                  # expect catalog VERSION, then the package (e.g. 0.12.0 (package 0.12.0-local))
```

Or combined:

```powershell
pwsh ./scripts/build-tool.ps1 -Pack -Install
```

### 2. Scaffold a target repository (initial install)

Prerequisites on the machine: **uv** (for Spec Kit and Serena) and the Spec Kit CLI:

```bash
uv tool install specify-cli --from git+https://github.com/github/spec-kit.git
```

Without `specify`, the pipeline runs in **SPEC-KIT DEGRADED** mode (`spec_kit.enabled: false`).

```powershell
cd /path/to/your-project
reins install --host claude,cursor   # one or more hosts (lanes run on claude); or: auto | all | manual
```

Creates `.agents/` (single source of truth), relative symlinks from every IDE folder into it
(`.cursor/skills/x -> ../../.agents/skills/x`, same for `.claude/`), `_code_agent/`,
`docs/sdlc/`, `pipeline.manifest.json` (`status: needs_adapt`), initializes Spec Kit with one
integration per IDE, and installs **Serena** as the code-search MCP (add-only MCP entries;
`--code-search codesearch|mcp-codebase-search|none` to choose another backend, `--no-mcp` to skip).

### 3. Adapt to the project stack (native skill)

In Cursor or Claude Code:

```text
/pipeline-adapt mode=init
```

Strict `key=value` parameters (`mode`, `hosts`, `packs`, `features`, `code_search`, `lane`,
`yes`); every mechanical step is a CLI call:

| Step | Action |
|------|--------|
| 0 | **project-intake** — ensure `PROJECT.md` (Vision + Stack) on greenfield |
| 1 | **code-search** — Serena MCP → codesearch / mcp-codebase-search → Grep/Glob/Read |
| 2 | stack-selector scoring against `reins recommend --list` |
| 3 | **Human confirm** packs, agents, features |
| 4 | `reins recommend …` — strictly validated recommendation |
| 5 | `reins update` — apply, Spec Kit, MCP, links, verify |

Stack or `PROJECT.md` changed later: `/pipeline-adapt mode=update`.

### 4. Run the pipeline

```text
Run SDLC for: add rate limiting to the upload endpoint
```

When `pipeline.manifest.json` has `status: ready`, the coordinator drives phases 1–10 with
human gates at every boundary.

### Update the tool on your machine (developers)

After pulling a new `ai-dev-pipeline` (or bumping `VERSION` / fsproj):

```powershell
cd /path/to/ai-dev-pipeline
pwsh ./scripts/install-local.ps1   # rebuilds, packs, reinstalls global reins
reins version               # the first number should match VERSION (e.g. 0.12.0)
```

### Switching from Agentic.Tool

Up to 0.11.x the package was `Agentic.Tool` and the command `agentic-tool`; now the package is `Reins` and the command
is `reins` (no `agentic-tool` alias). Old versions stay in the feed. Switch once:

```bash
dotnet tool uninstall -g Agentic.Tool
dotnet tool install -g Reins --prerelease
```

Then run `reins update` in each installed project: it rewrites the old hook entries in `.claude/settings.json`
(`agentic-tool hook …`) to `reins hook …`. Details: [docs/install.md](docs/install.md#switching-from-agentictool).

### Update a client / target repo (after tool upgrade)

```bash
cd /path/to/your-project
reins update
```

`update` re-runs the installer steps **without losing anything you configured**:

| Kept | How |
|------|-----|
| `pipeline.manifest.json` values (PR, tracker, test filter, `*_extra`, `agents_disable`, `features`, custom keys) | merge, not rebuild; only tool-owned keys change |
| IDE / MCP settings (`.mcp.json`, `.cursor/mcp.json`, `.claude/settings*.json`, hooks) | backup in `.agents/.backup/<ts>/`; any changed/removed user value is restored and reported |
| Your skills, agents, rules, hooks | detected + stashed + restored; `## local overlay` sections in agents survive |
| Host-only content (Spec Kit `speckit-*`, your links) | never touched by sync |

Then refreshes catalog skills/agents/rules, Spec Kit integrations per IDE, code-search MCP,
relative links, and runs `verify`. `--host cursor,claude` / `--code-search B` change those
settings explicitly. Details: [docs/install.md](docs/install.md#update-after-a-tool-upgrade).

---

## Command examples

Every command prints its own options and examples:

```bash
reins help                 # all commands + quick examples
reins help update          # one command (same as: reins update --help)
reins examples             # end-to-end workflows
```

Most common:

```bash
# first setup in a repo (Cursor + Claude Code), then /pipeline-adapt mode=init in the IDE
reins install --host cursor,claude

# after upgrading reins — keeps manifest values, MCP/IDE settings, your skills/agents/hooks
reins update

# add an IDE / switch code search backend
reins update --host cursor,claude,windsurf
reins update --code-search codesearch

# scripted adapt: list valid values, write a validated recommendation, apply it
reins recommend --list
reins recommend --packs dotnet-minimal,postgres-ef --features dotnet-minimal:native-aot --hosts cursor,claude --confidence high
reins update

# health check, re-link IDE folders
reins verify
reins sync --host claude

# all workspaces on one page: what waits for you, repos, sessions; answer with a passkey
reins dashboard --serve

# Spec Kit packages, session resume
reins speckit-packages install --id spec-branch
reins checkpoint resume rate-limit
```

Full reference (generated from the CLI help): [docs/reference/cli.md](docs/reference/cli.md).

---

## Developer commands (this repo)

| Task | Command |
|------|---------|
| Build + pack NuGet | `pwsh ./scripts/build.ps1` |
| Install global tool | `pwsh ./scripts/install-local.ps1` |
| Build + pack + install | `pwsh ./scripts/build-tool.ps1 -Pack -Install` |
| Run tool from source (no install) | `pwsh ./bin/reins.ps1 install --target .` |
| Initial install in a repo | `reins install --host cursor,claude` |
| Adapt (in IDE) | `/pipeline-adapt mode=init` |
| Write recommendation (strict) | `reins recommend --packs … ` |
| Refresh after tool upgrade | `reins update` |
| Re-link IDE folders | `reins sync --host cursor,claude` |
| Command help / examples | `reins help <command>` · `reins examples` |
| Regenerate CLI docs (after editing `Help.fs`) | `pwsh ./scripts/gen-cli-docs.ps1` |
| Activate the gitleaks pre-commit hook (once per clone) | `pwsh ./scripts/install-git-hooks.ps1` |
| Cut a beta package | bump `VERSION`, then `git tag vX.Y.Z-beta.N` and push the tag ([details](docs/install.md#maintainers-cutting-a-beta-package)) |

Package version comes from the root `VERSION` file (`<VERSION>-local` for local builds; the
release workflow uses the tag, e.g. `v0.12.0-beta.1` → `0.12.0-beta.1`).
Output: `artifacts/Reins.{version}.nupkg`.

---

## Quick start without global install

```bash
pwsh /path/to/ai-dev-pipeline/bin/reins.ps1 install --target . --host cursor,claude
/pipeline-adapt mode=init
Run SDLC for: your feature
```

## The 10-phase pipeline

| # | Phase | Agent | Spec Kit |
|---|-------|-------|----------|
| 1 | Intake | coordinator | branch `NNN-slug` + `/speckit.specify` |
| 2 | Business grilling (edge cases + functional options) | ba-analyst | `/speckit.clarify` |
| 3 | PO / value check *(optional)* | coordinator + human | — |
| 4 | Requirements | ba-analyst | `/speckit.specify` |
| 5 | Design (SDD/TDD/ADR + mermaid) | architect | `/speckit.plan` + `/speckit.checklist` |
| 6 | Planning (tasks, plan, infra) | team-lead (+ devops) | `/speckit.tasks` → `/speckit.analyze` |
| 7 | Implementation (steps 7.1–7.9) | developer | `/speckit.implement` |
| 8 | Testing (adversarial + report) | tester | `/speckit.analyze`, `/speckit.converge` |
| 8.5 | Security review *(conditional)* | security-reviewer | — |
| 9 | Review + docs | human + tech-writer | — |
| 10 | Closeout & PR | coordinator | — |

The **constitution** (`/speckit.constitution`, seeded from `PROJECT.md`) is created during
`/pipeline-adapt` and enforced across all phases.

**Lanes:** Spike (explore), Micro (one-file), Short, Fast (bugs), Full (features). The
coordinator proposes the cheapest safe lane, you name it, and it warns if you force a heavier one. Only Micro
it opens by itself, for a small change; you approve once, the finished change.

### How a lane runs

Every lane is a list of **agent steps** and human **gates**. The orchestrator only runs a loop:

```text
reins step next   →  one card per step (role, agent, brief)  →  isolated agent run  →  handoff.json
reins step done   →  checks the handoff (outputs, files, size)  →  next step, or the gate question to you
```

| Lane | Steps |
|------|-------|
| spike | specify-ready → specify → review-spec |
| micro | specify-ready → specify → implement → review-impl → verify → closeout |
| short, fast, full | implement fans out over the planner's `parallel_tasks` (3 at a time; overlapping files run one after the other) → `test` → converge loop (review, fix, re-review, max 3) → escalation gate only if findings remain |
| full only | security check (only when the plan says it touches security) with its gate, `docs` |

Every code lane ends with `closeout` (tracker, PR) **after** the last human gate. Budgets per lane are estimates.

At a gate you answer in the chat with **just the word**: `approve` or `reject` (also `Approve.`, `yes`, `ok`, `lgtm`, `так`, `схвалюю`; `no`, `ні`, `відхиляю`), optionally with the gate id or session (`20261126-x review-final approve`). A sentence, a question or a negation records nothing, and a message that is not an answer withdraws an answer you gave before; each message gets one line saying what was recorded. On Claude Code the prompt hook records your answer and `step done --verdict` is refused without it; a run starts only with the reins hooks in `.claude/settings.json` (`reins apply` reinstalls them). Extra words per option go into `"orchestration": { "gate_words": { "approve": ["looks good"] } }` in `pipeline.manifest.json` (exact words too, read when the run starts); other hosts record the verdict unattested.

Files a build tool generates while a task runs (lock files, `dist/`) go into `"orchestration": { "generated_files": ["web/package-lock.json"] }`: they are never counted as outside the task's declared files. If a task is refused for a file **you** changed meanwhile, run `reins step next <session> --retry <key>` in a terminal (add `--accept-protected` when what you changed is protected, such as the manifest). No agent step may change the protected areas (`.git/` hooks and config, `.specify/`, `.agents/`, the `.claude/` projection, the manifest); such a change refuses the step. If you changed a protected file yourself between steps and the next card is refused for it, run `reins step next <session> --accept-protected` in a terminal. To end an abandoned session, run `reins step close <session>` in a terminal; the Bash guard of the project stays on until every started run is completed or closed (`step next <session> --spec …` later restarts the session). Do not move or copy the project folder while a run is in progress: the run lock is kept per project path (move it back to continue). `apply`/`update` add `.specify/workflows/runs/` and `.claude/settings.local.json` to `.gitignore`, so `git clean -fd` and `git stash -u` keep the run state.

**Secrets.** [gitleaks](https://github.com/gitleaks/gitleaks) >= 8.20.0 is required in every lane (install: skill `gitleaks-install`; `tools check` proves it with a real scan of an empty folder); without it no run starts. `step done` scans what each step changed, committed or wrote into the session and refuses the step on a finding (`secret_detected: <file>:<line> (<rule>)`). `apply`/`update` add a git pre-commit hook that scans staged changes (an existing hook is kept; with `core.hooksPath`, husky, lefthook or pre-commit you get a WARN with the line to add). On Claude Code the hooks also block new secrets written by edits, typed into Bash or into your message, commands that print secrets (`cat .env`, `printenv`, `gh auth token`, `kubectl get secret -o yaml`, …) and reads of secret files (`.env`, `id_rsa`, a `*.pem`/`*.key` holding a private key, …; a git-tracked `.env.development` with no secret in it stays readable). Only you allowlist a false positive: `.gitleaksignore` (3-part `file:rule:line` lines, which the refusal names) / `.gitleaks.toml` (keep `[extend] useDefault = true`), a `gitleaks:allow` comment you write, or `orchestration.secrets.allow` in the manifest; then run `reins secrets accept` in a terminal. The checks use that accepted copy in your per-user state, so an edit of these files by anyone else has no effect until you accept it (`apply`/`update` take the first copy). Default exception: Firebase client keys in `google-services.json`, `GoogleService-Info.plist` and `firebase_options.dart` are not blocked (they ship in every app build); set `orchestration.secrets.strict_firebase: true` to treat them like any key. Messages never show the value.

### Supported hosts

| Host | Lanes |
|------|-------|
| Claude Code | **proven** |
| Copilot CLI, Gemini CLI, OpenCode | unverified (no live run yet); headless, no approval-bypass flag by default, opt-in through `orchestration.hosts.<host>.extra_args` in the manifest |
| Cursor, Windsurf, Codex | skills and rules only; `step next` refuses lanes |

Details and the host choice rule: [docs/install.md](docs/install.md#hosts-where-lanes-run).

### Upgrading from an earlier install

`reins update`, then see [docs/install.md](docs/install.md#upgrading-from-an-earlier-install). In short:

- A copy of a catalog skill the tool does not recognise is **moved** to `.agents/custom/migrated/`, never deleted.
- Gate scripts are now at `.agents/scripts/sdlc-gates/`; `spec-kit` lives in the agent folders (`.agents/agents/<agent>/skills/`).
- The manifest key `orchestration.dispatch` is ignored.

### Pack lane overlays and lane docs

A pack adds lane steps with `packs/<pack>/workflows/overlays/<workflow>/<pack>-<name>.yml` (id starts with `<pack>-`; `verify` refuses an overlay that removes or replaces a gate). `reins lanes --doc [--write]` regenerates the lane tables in `docs/reference/pipeline-flows.md`; `verify` fails when they drift.

**Maintainers:** after committing a release, run `pwsh scripts/gen-history.ps1` and commit `core/migrations/history.yml`. Without it, upgrades whose old tool home is gone get copies moved instead of replaced.

**Gates** run at every phase boundary; a **human reviews** before advancing.

## Your own skills

Add a skill that only some agents (or all of them) should use:

```bash
reins skills add ./my-skill --roles implement,test   # chosen roles
reins skills add ./my-skill --all-roles              # every role, also agents added later
reins skills bind my-skill --roles review            # change the roles later
reins skills list                                    # layer, class, roles, where copies are
reins skills remove my-skill [--delete-source]       # unbind; the source stays unless asked
```

In a terminal, `skills add` without flags lists the roles of your installed lanes and asks. Your skill folder is never edited: it needs a `SKILL.md` with `name` and `description`.
Where files live: your source is `.agents/custom/skills/<skill>/` and the binding is `.agents/custom/skills.yml`. `apply` copies the skill into `.agents/agents/<agent>/skills/<skill>/` for each agent serving a bound role, so other agents never see it. Use `--class user_command` for a skill you run yourself by name: it goes to `.agents/skills/` and takes no roles. A file you drop into an agent folder by hand is reported by `verify` and not deleted; run `skills add` on it to bind it.

## Key ideas

- **Spec-Driven (Spec Kit):** every phase drives a `/speckit.*` command; `spec.md`/`plan.md` and the task list (`br`, or `tasks.md` without beads) are canonical, SDLC docs supplement them.
- **Hub-and-spoke:** specialist agents talk only to the coordinator → small, scoped context.
- **Manifest-driven:** no hardcoded stack — `pipeline.manifest.json` holds build/test/gate/PR/tracker.
- **Packs:** stack behaviour as overlays you can mix (e.g. dotnet + postgres-ef + helm-k8s).
- **Local checkpoints:** `_code_agent/{session}/` for resume across chats (sessions under `_code_agent/`).
- **Human review is mandatory** — agents propose, humans dispose.

## Docs

- [docs/agent-workflow.md](docs/agent-workflow.md) — how to drive the pipeline day to day
- [docs/install.md](docs/install.md) — install, adapt, update details
- [docs/reference/cli.md](docs/reference/cli.md) — every `reins` command with examples
- [docs/reference/agentic-tool-spec.md](docs/reference/agentic-tool-spec.md) — installer CLI distribution & bootstrap spec (npm, hooks, agent variants)
- [docs/reference/pipeline-flows.md](docs/reference/pipeline-flows.md) — lanes, parallel tasks, critics, session artifacts
- [docs/reference/pipeline-spec.md](docs/reference/pipeline-spec.md) — canonical phase spec
- [docs/reference/agent-checkpoints.md](docs/reference/agent-checkpoints.md) — checkpoint format

## License

MIT — see [LICENSE](LICENSE).
