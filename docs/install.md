# Agentic Tool — Install, Adapt & Update

Universal bootstrap for the agent SDLC pipeline on **any** repo:

```text
0. dotnet tool install -g Reins          # local nupkg or GitHub beta feed (see below)
1. reins install --host cursor,claude    # initial scaffold, Spec Kit, Serena MCP, host links
2. /pipeline-adapt mode=init                    # native skill (strict params) in your IDE
3. Run SDLC for: {feature}                      # coordinator uses pipeline.manifest.json
…  reins update                          # after every tool upgrade — keeps your settings
```

Full cross-repo guide: [reference/cross-repo-install.md](reference/cross-repo-install.md).
Every command with options and examples: [reference/cli.md](reference/cli.md) — or in the
terminal: `reins help <command>`, `reins examples`.

---

## Cross-platform scripts

All pipeline scripts are **PowerShell Core** (`.ps1`, **pwsh** 7+). Install once:

```bash
# macOS
brew install powershell
# Linux — https://learn.microsoft.com/en-us/powershell/scripting/install/installing-powershell-on-linux
```

| Task | Command |
|------|---------|
| Tool from source | `pwsh ./bin/reins.ps1` |
| Build + pack + install | `pwsh ./scripts/build-tool.ps1 -Pack -Install` |
| Sync | `pwsh .agents/scripts/sync-to-host.ps1 -AgentHost cursor,claude` |
| Verify | `pwsh .agents/scripts/verify-pipeline.ps1 .` |
| Checkpoint | `pwsh .agents/skills/checkpoint/scripts/checkpoint.ps1 resume <session>` |

`reins sync` / `verify` invoke pwsh automatically. Gate and skill script paths use the
canonical `.agents/skills/…` tree (identical for every IDE).

### Secret scanner: gitleaks (required)

Every lane requires [gitleaks](https://github.com/gitleaks/gitleaks) **>= 8.20.0** (`dir` and `git`
appeared in 8.19.0 but had bugs there; `tools check` runs a real `gitleaks dir` scan of an empty
folder to prove the commands work). Without it `step next` starts no run, `step done` refuses
(`secret_scan_unavailable`) and the git pre-commit hook blocks commits.

```bash
# macOS
brew install gitleaks
# Windows
winget install --id Gitleaks.Gitleaks -e      # or: scoop install gitleaks
# Linux / other: a release binary from https://github.com/gitleaks/gitleaks/releases on PATH
```

Or run the skill a project gets from `apply`: `pwsh .agents/skills/gitleaks-install/scripts/install-gitleaks.ps1`
(`-DryRun` shows the command). Check with `reins tools check` (gitleaks `ok`).

What it protects, and what you control:

| Point | What happens |
|-------|--------------|
| `step done` (every host) | gitleaks scans the files the step changed or created, its commits and the session files it wrote; a finding refuses the step: `secret_detected: <file>:<line> (<rule>)` |
| git pre-commit hook (every host) | `apply`/`update` add a block to `.git/hooks/pre-commit` that runs `reins hook git-pre-commit`. An existing hook is kept (the block goes on top). With `core.hooksPath`, husky, lefthook or pre-commit nothing is written: apply prints a WARN with the line `reins hook git-pre-commit` to add to your hook; `verify` reports it |
| Claude Code hooks | block new secrets in edits, Bash commands and your messages; block secret-printing commands (`cat .env`, `printenv`, `gh auth token`, `kubectl get secret -o yaml`, `git show HEAD:.env`, …) and reads of secret files (`.env`, `id_rsa*`, a `*.pem`/`*.key` with a private-key header, …; a git-tracked `.env*`, `.npmrc` or `*.tfvars` with no secret in it stays readable); record `secret_seen` when a tool output holds one |
| allowlist (you only) | `.gitleaksignore` (one `file:rule:line` line per finding, as the refusal names it; a 4-part `commit:file:rule:line` line does not match step done or commit scans), `.gitleaks.toml` (keep `[extend] useDefault = true`, or the default rules are off; a relative `[extend] path` is resolved from the project root), a `gitleaks:allow` comment you write on the line, and `orchestration.secrets` in `pipeline.manifest.json`: `protected_files`, `readable_files` (globs), `allow.patterns` (regexes), `allow.paths` (globs), `strict_firebase` (bool) |
| `reins secrets accept` (you only, in a terminal) | puts your edits of the allowlist into effect: every check uses the copy in your per-user state (`~/.agentic-pipeline/runs/<project id>/secrets-allowlist/`), never the project files. It prints what changed (names and counts) and logs the accept. `apply`/`update` take the first copy only; afterwards a changed file shows a `Note:` in refusals and a WARN in `verify` until you accept it. The agent's Bash is blocked from running it |
| Firebase client keys | default exception: the Google API key in `google-services.json`, `GoogleService-Info.plist` and `firebase_options.dart` is not blocked or refused (it ships in every app build and is restricted in the Firebase console); `strict_firebase: true` turns this off |

---

## Step 0 — Install the dotnet tool

From the `ai-dev-pipeline` repo root:

```powershell
pwsh ./scripts/install-local.ps1     # build, pack, uninstall old, install new
reins version
```

Local dev without global install:

```bash
export AI_PIPELINE_HOME=/path/to/ai-dev-pipeline
dotnet run --project src/Agentic.Tool/Agentic.Tool.fsproj -- install --target .
```

Local builds are versioned `<VERSION>-local` (e.g. `0.11.1-local`); the root `VERSION` file is the
single version source for the catalog and the package.

### Beta packages from GitHub

While the project is in beta, prerelease packages (`0.11.1-beta.1`, …) are published to the
**GitHub Packages** NuGet feed of the repository owner. Replace `<OWNER>` with the GitHub account or
organization that hosts the repository, `<GITHUB_USER>` with your GitHub user name and `<TOKEN>` with
your token.

GitHub Packages requires authentication for NuGet **even for a public repository**: create a GitHub
personal access token (classic) with only the **`read:packages`** scope (give it an expiry date).

Add the source once. Run this **outside any clone of this repository** (for example in your home
folder): the repo's own `NuGet.Config` clears all sources, and `dotnet nuget add source` writes to
the nearest `NuGet.Config`, so from outside the clone it goes to your user-level config, not a
committed file.

```bash
dotnet nuget add source "https://nuget.pkg.github.com/<OWNER>/index.json" \
  --name github-<OWNER> --username <GITHUB_USER> --password <TOKEN> --store-password-in-clear-text
```

`--store-password-in-clear-text` is required on macOS and Linux (NuGet encrypts stored passwords
only on Windows): the token then sits in plain text in your user-level `NuGet.Config`, which is why
it should have `read:packages` only. Never put the token in a `NuGet.Config` inside a repository or
any other committed file.

Install or update the prerelease tool (again from outside the clone):

```bash
dotnet tool install -g Reins --prerelease                 # latest beta
dotnet tool update  -g Reins --prerelease                 # move to the newest beta
dotnet tool install -g Reins --version 0.11.1-beta.1      # one exact version
reins version                                             # 0.11.1 (package 0.11.1-beta.1)
```

To go back to an older version, `dotnet tool update` needs `--allow-downgrade`:

```bash
dotnet tool update -g Reins --version 0.11.1-beta.5.1 --allow-downgrade
```

Then run `reins update` in each workspace, so that its hooks and files are those of that version again. Before you
go back, stop a running dashboard and remove what [Beside the chat](#beside-the-chat) added: an older version knows
neither.

### Switching from Agentic.Tool

Up to 0.11.x the package was `Agentic.Tool` and the command `agentic-tool`; the package is now `Reins` and the command `reins`
(no `agentic-tool` alias). The old versions stay in the feed. Switch once:

```bash
dotnet tool uninstall -g Agentic.Tool
dotnet tool install -g Reins --prerelease
```

Then run `reins update` in each installed project: it rewrites the old `.claude/settings.json` hook entries
(`agentic-tool hook …`) and the git pre-commit secret-scan block to `reins`. Until then the Bash guards
recognise both names, so a project that is not updated yet stays protected.

If a local build (`*-local`) is installed, uninstall it first (`dotnet tool uninstall -g Reins`):
in SemVer `0.11.1-local` sorts above `0.11.1-beta.1`, so `update` would not replace it.

---

## Step 1 — `reins install` (initial only)

From the **target repository root**:

```bash
reins install --host claude            # or: auto | all | claude | copilot | gemini | opencode | cursor | windsurf | codex | manual
```

`install` is for the **first** setup. On an already-installed repo it stops and points you to
`reins update` (use `install --force` only to re-initialize).

`update` and `apply` stop before the first change when a JSON file that they read and write back is there and cannot be read
(`pipeline.manifest.json`, the settings files of the hosts, the recommendation): they name the file and the line, for example a
key given twice. Correct the file and run the command again. `step next` and `step done` stop in the same way at the manifest
and at the state files of the session, and say what to do about each. An empty settings file of a host stops nothing.
`install --force` stops at a manifest that cannot be read, since it would write a new one over it.

### What it does

| Action | Detail |
|--------|--------|
| Backs up settings | `.agents/.backup/<ts>/` (manifest, MCP/IDE settings) — restored if touched |
| Copies bootstrap skills | `pipeline-adapt`, `project-intake`, `code-search`, `serena-install`, `codesearch-install` → `.agents/skills/` (`spec-kit` is not one: it is installed into the agent folders, `.agents/agents/<agent>/skills/spec-kit/`, by `apply`) |
| Records catalog path | `.agents/pipeline.home` → tool package |
| Creates runtime tree | `_code_agent/`, `docs/sdlc/` skeleton |
| Host docs | marked block in `AGENTS.md` (+ `CLAUDE.md` for claude); text outside the markers is yours |
| Stub manifest | `pipeline.manifest.json` (`status: needs_adapt`, `hosts`, `code_search.primary`) |
| Host links | relative symlinks `.cursor/…`, `.claude/…` → `.agents/…` |
| Code search | Serena install + MCP entry per host (add-only) — see below |
| Spec Kit | `specify init` + one integration per host |

### Flags

| Flag | Purpose |
|------|---------|
| `--host LIST` | `auto` (manifest → detection), `all`, or a comma list `claude,copilot,gemini,opencode,cursor,windsurf,codex`. `copilot`, `gemini` and `opencode` are never auto-detected; name them |
| `--code-search B` | `serena` (default) \| `codesearch` \| `mcp-codebase-search` \| `none` |
| `--no-mcp` | skip code-search install / MCP wiring |
| `--target DIR` | target repo (default: cwd) |
| `--force` | re-initialize an existing install |

### Hosts: where lanes run

A lane is a list of **agent steps**: `reins step next` hands out one step card, an isolated agent runs it and writes a handoff, `reins step done` checks it. The host decides how the isolated run starts.

| Host | Lanes | How a step runs |
|------|-------|-----------------|
| `claude` | **proven** | native subagent (Agent tool) |
| `copilot` | unverified | headless `copilot -p <prompt> -C <project> [--model m] [extra_args]` |
| `gemini` | unverified | headless `gemini -p <prompt> [-m m] [extra_args]` |
| `opencode` | unverified | headless `opencode run [-m m] [extra_args] <prompt>` |
| `cursor`, `windsurf`, `codex`, `agents-md`, `manual` | **refused** | skills and rules are still projected; `step next` exits 1 with a message |

- Which host runs the lanes: `orchestration.lane_host` in the manifest if set (must be one of `hosts`); else the first **proven** host in `hosts`, else the first **unverified** one.
- **No approval-bypass flag is added for any host.** A headless run that stops on a permission prompt fails and shows in the report. To allow it, you opt in with `orchestration.hosts.<host>.extra_args` in `pipeline.manifest.json`; `verify` then warns and names each such flag. Until you do, a headless Copilot cannot write its handoff.
- A step in a session of its own: `orchestration.run_in` in `pipeline.manifest.json`, for example `{"implement": "session"}`, for `claude` and `copilot`. For Copilot you also list what the role may do without asking, since nobody can answer there: `orchestration.hosts.copilot.allow_tools`, for example `{"implement": ["write(src/**)", "shell(dotnet test)"]}`. Without a list only the handoff can be written; the card then proposes one. Run `reins update` after setting it.
- Unverified means: the adapter follows the host CLI's documented flags, but no live run has been done (UNVERIFIED: copilot `-C` and `--model`, the whole of gemini and opencode).
- Hooks (session start, prompt submit, pre-edit, post-tool) are installed for every project whose hosts include `claude` or `copilot`, in `.claude/settings.json`: Copilot reads that file too, in a folder you trusted there. They stay silent until a session exists under `_code_agent/`. Gemini and OpenCode have no hooks of `reins`.
- Copilot with Claude in the same project: Spec Kit's Copilot command files are not installed (its installer refuses without `--force`); the brief names the command only and `step next` warns.

### Multiple IDEs, one copy (relative links)

Skills, agents and rules exist **once** under `.agents/`. Every host in the manifest `hosts`
list gets **one relative symlink per entry**:

```text
.claude/skills/spec-kit      -> ../../.agents/skills/spec-kit
.cursor/rules/beads.mdc      -> ../../.agents/rules/beads.mdc
.claude/rules/beads.md       -> ../../.agents/rules/beads.mdc     # Claude/Windsurf: .md name
```

Relative links survive moving/cloning the repo and can be committed. Sync rules:

| Host entry | Sync does |
|-----------|-----------|
| missing | create link |
| real copy identical to `.agents/` (legacy installs) | replace with link (dedupe) |
| real copy that **differs** | **keep** + warn (move the edit into `.agents/` or a `## local overlay`) |
| link into `.agents/` whose source is gone | remove |
| anything else (Spec Kit `speckit-*`, your own skills, hooks, links elsewhere) | never touched |

Windows without symlink privilege: directories fall back to junctions, files to copies.

### Code search (Serena primary)

| Backend | Install | MCP entry (add-only) |
|---------|---------|----------------------|
| **serena** (default) | `uv tool install -p 3.13 serena-agent` | `.cursor/mcp.json` (`--context ide --project ${workspaceFolder}`), `.mcp.json` (`--context claude-code --project-from-cwd`) |
| codesearch | `skills/codesearch-install` (GitHub release binary) | `codesearch mcp` |
| mcp-codebase-search | `npm i -g @teknologika/mcp-codebase-search` | manual |

An existing server entry with the same name is **never overwritten** (custom args/env survive).
Switch with `reins update --code-search codesearch`.

---

## Step 1b — Install GitHub Spec Kit (SDD backbone)

The pipeline is **Spec-Driven** via [GitHub Spec Kit](https://github.github.com/spec-kit/).
Install the `specify` CLI once (needs **uv** + Python 3.11+) and initialize it per repo:

```bash
uv tool install specify-cli --from git+https://github.com/github/spec-kit.git   # once
specify version

# Done for you by reins install/update — one integration per manifest host:
#   specify init --here --force --integration <first host>
#   specify integration install <each other host>      (cursor → cursor-agent)
```

This installs the `/speckit.*` slash commands and `.specify/` (`scripts/`,
`memory/constitution.md`, `templates/`). `/pipeline-adapt mode=init` seeds
`/speckit.constitution` from `PROJECT.md`. Manifest flag: `spec_kit.enabled`. If Spec Kit is
unavailable, set `spec_kit.enabled: false` — the pipeline runs in **SPEC-KIT DEGRADED** mode
(hand-written SDLC docs, same gates). Full map: `core/skills/spec-kit/SKILL.md`.

### Branch-format preset & Spec Kit packages (recommended)

After `specify init`, manage catalog Spec Kit packages via `speckit-tools/packages.yml`
(YAML list of presets/extensions/workflows with `local` / `community` / `enterprise` sources):

```bash
# List used packages from the pipeline catalog
reins speckit-packages list --target .

# Install/update (merge-only — never removes unlisted workspace packages)
reins speckit-packages install --target .
reins speckit-packages install --target . --id branch-format
reins speckit-packages update --target .

# Or install branch-format directly with Spec Kit
specify preset add --dev /path/to/ai-dev-pipeline/speckit-tools/presets/branch-format
specify preset list
```

`reins install`, `update` and `apply` run the same list install when `.specify/` exists, and repair what is
there:

- A local preset that differs from the catalog or has another priority is removed and added again.
- A host whose commands lack a preset text gets its commands written again (`specify integration use`); the
  presets are not touched for that. The active integration stays the same, also after a run that was interrupted.
- A preset you disabled and presets that are not in the list are left alone. When your own preset or
  `.specify/templates/overrides/` file replaces a whole command, `update` and `verify` name it and say what you can
  do; nothing is written because of it.
- `specify` sets its stock scripts to mode 0644 when it writes the commands; the execute bit is set again.

`specify` writes over your edits without a word, so before its first call that can write, `reins` copies the
`speckit*` command files of every host, `.specify/scripts`, `.specify/templates`, `.specify/extensions.yml` and the
installed presets. What the calls really changed or removed, and was not Spec Kit's stock text, stays in
`.agents/.backup/<time>/speckit/<path in the project>`, and the command says so; the other copies are deleted.
A folder with such copies is never cleaned up by a later update. `reins speckit-packages update --id <extension>`
replaces an installed extension by the catalog's one and keeps the old one in the same way.

`reins verify` (check `speckit-presets`) fails when a host lacks the text.

With any preset installed, the scripts that Spec Kit's specify, plan, checklist and tasks steps run need a `python3`
that has PyYAML (`setup-tasks.sh` stops without it). `reins tools check` reports it as `python-yaml`, for the
interpreter those scripts take, with the command to run. It is required for the cards of these steps and optional for
the others.

Sources: **local** uses `--dev` paths; **community** uses marketplace ids; **enterprise**
registers an org catalog then installs by id. Batch continues on errors and exits non-zero
if any entry failed.

Branch format: `{type}/{ISO-week}-{slug}` (e.g. `feature/33-speckit-branch-format`).
Spec directories stay `specs/NNN-slug` and remain independent of the git branch name.
See `speckit-tools/packages.yml`, `speckit-tools/presets/branch-format/README.md`,
`core/skills/branch-format/SKILL.md`, and `core/skills/spec-kit-packages/SKILL.md`.

**Tasks / beads presets** (also listed in `packages.yml`): `br-task-graph`, `grill-tasks`,
`render-tasks`, `implement-br-task` — `br`-first Spec Kit tasks + implement sync. They are installed only when
`tracker.type` is `beads` (`applies_if` in `packages.yml`) and removed when the tracker changes. Shared
helpers: `core/skills/tasks-beads/` (`Assert-BeadsReady.ps1`, `Render-TasksFromBr.ps1`).
See `speckit-tools/presets/br-task-graph/README.md` and `core/skills/tasks-beads/SKILL.md`.

**Design-context extension** (listed in `packages.yml`): optional readonly critique after
plan / before tasks; manual `/speckit.design-context.scan` writes ADRs/RFCs and a
task-split pack. See `speckit-tools/extensions/design-context/README.md` and
`core/skills/design-context/SKILL.md`.

### Bug fixing (`bug` extension)

`speckit-packages` also installs the upstream **`bug`** extension (default Spec Kit catalog,
`source: community`), so `reins update` keeps it in place. It is a repair flow that does not
need the feature SDD workflow — see the
[Spec Kit bugfix guide](https://github.github.com/spec-kit/guides/bugfix.html):

```text
/speckit-bug-assess "<symptom, repro, expected>" slug=login-crash   # diagnosis only, no code edits
/speckit-bug-fix    slug=login-crash                                # only stage that edits source
/speckit-bug-test   slug=login-crash                                # verdict: verified | partial | failed
```

Records live in `.specify/bugs/<slug>/` (`assessment.md`, `fix.md`, `test.md`). In Claude Code the
commands use dots (`/speckit.bug.assess`). Install on its own: `reins speckit-packages install --id bug`.

| `/speckit` command | Phase |
|--------------------|-------|
| `constitution` | adapt / intake |
| `specify` / `clarify` | Requirements / grilling |
| `plan` / `checklist` | Design |
| `tasks` / `analyze` (`taskstoissues` only with tracker `github`) | Planning |
| `implement` / `converge` | Implementation / convergence |

---

## Step 2 — `/pipeline-adapt` (native skill, strict parameters)

Install only lays down scaffolding; **adapt** extracts the catalog for *this* repo. In Cursor or
Claude Code:

```text
/pipeline-adapt mode=init
/pipeline-adapt mode=init hosts=cursor,claude packs=dotnet-minimal,postgres-ef features=dotnet-minimal:native-aot yes=true
```

Parameters (`mode`, `hosts`, `packs`, `features`, `code_search`, `lane`, `yes`) are validated
against a fixed table — unknown keys/values stop the skill. Every mechanical step is a CLI call:

```mermaid
flowchart TD
  A[/pipeline-adapt/] --> Z[project-intake: PROJECT.md]
  Z --> B[code-search: Serena → alternates → Grep/Glob]
  B --> C[stack-selector scoring]
  C --> D[Human confirm]
  D --> R[reins recommend — strict validation]
  R --> U[reins update — apply, Spec Kit, MCP, links, verify]
  U --> K[/speckit.constitution from PROJECT.md/]
```

`reins recommend` is the only writer of `.agents/pipeline.recommendation.json`:

```bash
reins recommend --list
reins recommend --packs dotnet-minimal,postgres-ef --features dotnet-minimal:native-aot \
  --hosts cursor,claude --code-search serena --confidence high --signal "PROJECT.md: .NET 10"
```

Unknown packs / features / agents / hosts / tracker / PR types are rejected (exit 2); `apply`
re-validates before extracting.

---

## Step 3 — Run SDLC

When `pipeline.manifest.json` shows `"status": "ready"`:

```text
Run SDLC for: {feature}
```

See [agent-workflow.md](agent-workflow.md).

---

## Folder structure

```text
.agents/                   # single source of truth
  skills/ agents/ rules/   # catalog + your own entries
  packs/registry.json
  archive/                 # disabled agents
  .backup/<ts>/            # settings snapshots (last 5; those with speckit/ stay)
  pipeline.home            # path to tool catalog
  pipeline.recommendation.json
  scripts/                 # sync-to-host, verify-pipeline, …
  scripts/sdlc-gates/      # gate scripts (stable path; manifest gates.* point here)
  agents/<agent>.md        # thin agent definition
  agents/<agent>/          # that agent's own skills/ and modules/ (spec-kit lives here)
  custom/                  # your skills; custom/migrated/ holds copies the update moved aside
.cursor/ .claude/          # relative links into .agents/ + host-only files (mcp, hooks, speckit-*)
.specify/  specs/          # GitHub Spec Kit
pipeline.manifest.json     # contract (your values are preserved by update)
AGENTS.md  CLAUDE.md       # marked pipeline block + your own text
```

---

## Dashboard

```bash
reins dashboard          # writes .session-ui/index.html; open it in a browser
reins dashboard --serve  # the same page on http://localhost:8765/, refreshed by itself
```

One page for all your workspaces: what waits for you first (open gates, failed and refused runs),
then each workspace with its repos, git state, sessions and steps. `reins step next <session>` continues
a run; the dashboard never does.

With `--serve` and a passkey you can answer there too. "Read and answer here" opens the question with its
files: the changes of a review with your comments at the lines, or the files of a gate. "Sign" opens a
window at another address that shows the whole answer again and asks for your passkey. After it, send the
words of that window in the chat, since the agent does not notice by itself. A draft stays in the browser.
Without a passkey the page shows the command for a terminal; the chat works as before.

In the desktop app of Claude the page can stand beside the chat. Run `reins dashboard --launch` once in the
workspace: it adds an entry to `.claude/launch.json`, and **Dev servers** in the browser pane of a session of
that folder then starts the page. Read and write your draft there; "Sign" opens its window in your own
browser. The file is shared by git once you commit it.

### Beside the chat

What waits for you can also stand beside the chat. It only shows: each item opens in the dashboard.

- **Claude Code:** `reins setup plugin` writes a plugin and prints the two commands that install it. A row
  above the prompt says when something waits, and `/reins` opens the list. Claude Code 2.1.331 or newer.
- **GitHub Copilot (beta):** `reins setup plugin --host copilot` writes a canvas to `~/.copilot/extensions/reins`
  (below `COPILOT_HOME` if you set it). There is nothing more to install. Start a new session in a folder of
  your workspace and type `/reins`; in the app the canvas is also under **Customize**. Copilot may ask first
  whether the extension may run. Copilot CLI needs 1.0.71 or newer and `/settings experimental on`. If the
  canvas says that `reins` did not answer, Copilot probably does not have it on its `PATH`. Tried so far: Copilot
  CLI 1.0.114 and 1.0.115 on macOS, with a stand-in for the model. Not tried: the Copilot app, and Windows.

Both are per user. `reins update` keeps them in step and `reins verify` says when one differs. Keep
nothing of your own in the two folders: `update` removes what is not of `reins` there, and names it.
To remove them: `claude plugin uninstall reins@reins`, or delete the folder of the canvas.

### Workspaces

`install` and `update` register a workspace by themselves; `reins dashboard --register DIR` adds one by
hand. The registry is per user: `~/.agentic-pipeline/workspace-registry.json`. `reins dashboard --json`
prints the data for scripts.

The page is part of the package. In a checkout of this repo build it once (Node 22.12 or newer):
`cd web && npm ci && npm run build`.

## Signing your answers

An answer in the chat needs no key. With a key you can answer from a terminal on every host, and the record holds a
proof that it was you:

```bash
ssh-keygen -t ed25519 -f ~/.ssh/reins          # choose a passphrase
reins key add ssh ~/.ssh/reins.pub             # the first key; it signs once
reins key add ssh --touch-id                   # macOS, lid open: a second key with Touch ID
reins key add passkey --name mac               # to sign on the dashboard
reins step done <session> <gate> --verdict approve --sign
reins review answer <session> --round 1 --file answer.txt --sign
```

The keys are yours on this computer, not of one workspace: add them once. One signature is enough; `--key NAME` chooses the key. At a gate the text you sign names the inputs of the run, the files
of the feature, and for each repository the commit and a hash of what is not committed. You run these yourself: an agent's Bash is blocked, and without a
terminal they are refused. `reins gates decisions` checks every signature
again. A change of the keys stays in `reins queue` for 14 days.

A forgotten passphrase cannot be read back. Sign with another key (`--key NAME`), and take the lost one off the list:
`reins key remove NAME --key OTHER`. When no other key is left, `reins key reset` takes all keys off the list after you typed
the name of the computer, and the next `reins key add` needs no signature; what you signed before stays valid. A key with
Touch ID stays in the Secure Enclave of the Mac: `reins key remove` asks whether to delete it there, and both commands name
the command that does it, `sc_auth delete-ctk-identity -h HASH`, with the hash of that one key.

### How fast you answer

When you are tired it is easy to approve without reading. `reins` notes for each of your answers how long after it was shown
it came and how many changed lines it approved, and after 30 answers it marks an approval that is much faster than your first
100 were. A mark stops nothing. It is said once, in two lines: why, and which one to three files are worth reading. In a terminal
they stand below the answer, in the chat the agent gives them on, and in the dashboard they stand above the button that signs.
Before you answer, to leave a file unread (`unread N`) or to put the question off (`reins queue later`) is an honest answer too.
After an `approved` the way back is a new round: `reins review open SESSION`, then `unread N` or `change N TEXT`.

When such an approval in the chat lets something be destroyed (a table, files, history), the agent goes through at most three
questions with you before it shows the gate: what is lost, whether there is a way back, whether there is a copy. `skip` ends them.
Until it shows the gate again, nothing you type in that chat answers one. After it only `approve` or `reject` itself answers the
gate of this review: a `yes` may have been meant for a question. When you do not want the change any more, a new round opens the
files again, or you answer the gate with `reject`.

When something is wrong later, `reins pace back src/orders.ts` leads back: who approved this file, the approvals in haste first,
each with the session, whether the file changed since, and where the change stands as it was approved. It says where to look, not
what the cause is. When a test fails, `reins` does not know which file it is about: give the path that the test names. For a
revert or a fix there is `reins pace back --commit HEAD`; without anything it takes the files that are changed and not committed.
Only one thing comes by itself: when a review holds a file that you approved in haste in an earlier session, there is a line for
it below the list of files, and in the dashboard.

`reins pace` shows what is kept and what is marked, `reins pace read ID` takes a mark off, `reins pace off` ends it, and
`reins pace delete` takes all of it away. It stays on this computer, in no project and no report, and an agent cannot run the
command.

## Two sessions at the same time

One session at a time works in a workspace folder: the branches, `.specify/feature.json` and the files
are shared. `step next` refuses to start a second one and says so. Give it a copy of its own:

```bash
reins worktree add 20261117-fix-login     # makes ../<workspace>.sessions/20261117-fix-login/
reins worktree list                       # the copies, their branches and what is not merged yet
reins worktree remove 20261117-fix-login  # when the session is over: you run it, in the workspace
```

The copy has the same layout as the workspace: a git worktree of the folder and of each listed repo, on
a new branch. Open a new chat in that folder. Before the first copy:

- Commit the files `reins` wrote (`pipeline.manifest.json`, `.agents/`, `.specify/`, the host folders).
  A copy holds what is committed. Your own files there that git ignores may stay ignored.
- The workspace folder itself must be a git repository (`git init`), with the listed repos in its
  `.gitignore` or recorded in it. Repos that are submodules get no copy in this version.
  A repo that is a link gets a real worktree in the copy. The link itself must not be in git:
  `git rm --cached <path>`, and a line without a slash at the end in `.gitignore` (`/api`).
- Ignored files do not come along: install packages there again, and copy the `.env` files the work
  needs. `add` names them.

`remove` moves the session folder back and never drops work: it refuses while something is uncommitted
or would be lost. Merge the branches when you like, they stay. Cut short, or a file could not be deleted? Run it again. When you moved
or deleted the folder yourself, `remove` asks for `--folder-gone`.

Copies can go elsewhere with `"worktrees": { "dir": "../copies" }` in `pipeline.manifest.json`.

## What a session costs

```bash
reins usage show <session>     # tokens per card, agent and model, the orchestration and the total
reins usage collect            # read the logs of the host again, for every session
```

`step done` collects by itself. Tokens and AI credits are what the host logged; dollars are an estimate
at API list price, not a bill. Only numbers, times, ids and model names are read from the logs, and only
from the chats of your sessions. To be warned, set a limit in `pipeline.manifest.json` (0 is none); a
session over it gets a `WARN` in `step next` and `reins runs`, and nothing is stopped:

```json
"usage": { "limits": { "session_tokens": 0, "session_usd": 25, "session_credits": 0 } }
```

## Verify

```bash
reins verify --target .
```

Checks structure, gate scripts, pack skills, **every host's links** (count, absolute links,
broken links, kept host copies), code-search backend, Spec Kit readiness and catalog version.
Before that it checks the lane/role registries (V1–V7, V14), the lane packages including pack overlays and the installed lanes (V9), the generated lane docs (V12, catalog checkout only), the hosts in the manifest (`hosts`), the static footprint against the caps in
`core/footprint.yml` (V15, table printed), the mandatory rules and their enforcement points
(`core/enforcement.yml`), and runs the tool check below. Tool problems on the machine are `WARN`
in `verify`; tool *data* problems (a required tool without a build for a supported OS) fail it.

### Tool check (same command locally and in CI)

```bash
reins tools check --target .
```

Checks every tool in `core/tools.yml` (pack/project `tools.yml` override by `id`): presence on
`PATH`, version range, and a real health probe, each started as an argument list with a time box
(no shell). It prints a table, writes `.agents/tools.status.json` (`checked_at`, `commit`, `os`,
`tools[]`) and exits `1` when a `required` tool fails, with the fix command for the current OS.
A tool without a build for the OS shows `not_available_on_os`, not `not_installed`.

**CI**: the repo has no CI workflow yet. A CI job runs exactly this one command —
`reins tools check --target "$GITHUB_WORKSPACE"` (Azure DevOps: `--target "$(Build.SourcesDirectory)"`) —
which is the same check `verify` runs (FR-072).

---

## Update (after a tool upgrade)

```powershell
cd /path/to/ai-dev-pipeline && pwsh ./scripts/install-local.ps1   # 1. new tool
cd /path/to/your-workspace && reins update                  # 2. each workspace, not each repo in it
```

`update` runs the installer steps again, settings-safe:

| Step | Detail |
|------|--------|
| 1. Backup | manifest, recommendation, `.mcp.json`, `.cursor/mcp.json`, `.cursor/hooks.json`, `.claude/settings*.json`, `.specify/init-options.json`, `.specify/extensions.yml` → `.agents/.backup/<ts>/` |
| 2. Refresh | bootstrap skills, host docs (marked blocks only) |
| 3. Apply | catalog skills/agents/rules; **user overlays preserved** (skills/agents/hooks/rules not owned by the catalog, `.hand-added`, `## local overlay` sections) |
| 4. Manifest merge | only tool-owned keys change (`catalog_version`, `status`, `hosts`, `packs`, `agents`, `adapt`, legacy gate paths); `packs_extra`, `agents_extra`, `agents_disable`, `features` are honored |
| 5. Spec Kit | init if missing, one integration per host, `packages.yml` sync |
| 6. Code search | install/wire MCP (add-only) |
| 7. Restore | any user value the refresh changed or removed is put back and listed |
| 8. Links + verify | relative host links, `verify` |

Flags: `--host LIST` / `--code-search B` (explicit changes win over the backup), `--no-mcp`,
`--preserve-user` (default) / `--discard-user`, `--force`.

**Beads:** after refresh, keep using **`br`** (never `bd`) for issue tracking.

**Until `reins update` has run:** `dotnet tool update` removes the folder of the old version, which `.agents/pipeline.home`
names. `reins` then goes by the rules of the version that runs (or of the folder in `AI_PIPELINE_HOME`), and every command
says so in one line. The dashboard shows the line at the workspace, and the panel in its pane. Nothing in the repo changes. `reins apply` is refused, because half of the repo would come from another version.

- **A run that is open goes on.** Its workflow, its gates and its lock lie in the repo and stay as they were. Only which tools
  it needs, and how they are checked, comes from the version that runs.
- **A new run starts only on a lane that is the same in both versions.** Otherwise `step next` refuses and names `reins update`.
- **A folder that is no tool package** (a checkout, set by `AI_PIPELINE_HOME` at the install) is not replaced. When it is gone,
  `step next`, `verify` and `tools check` stop and name it. The hooks need no folder and go on blocking. A `pipeline.home`
  that cannot be read, or a link to nothing in its place, counts the same.
- **A `core/tools.yml` that is missing or cannot be read** stops nothing. `step next`, `tools check`, `verify`, the start of a
  session, the dashboard and the panel say it, since no tool is checked then.
- **Limits:** nothing guards `pipeline.home` between two runs: who can write it chooses the folder, and with it the rules. A
  `core/tools.yml` with an empty list (`tools: []`) counts as rules that need no tool, and nothing is said. A named pipe as
  `pipeline.home` makes the command wait.

### Upgrading from an earlier install

Run `reins update` in each workspace after installing the new tool. A dashboard that the old version started
keeps running; stop it, then start it again. What changes for you:

| Before | After |
|--------|-------|
| lanes ran through engine `command` steps; manifest `orchestration.dispatch` switch | every lane is agent steps; the `orchestration.dispatch` key is **ignored** (`verify` prints one INFO) |
| gate scripts under `.agents/skills/sdlc-orchestrator/scripts/` | `.agents/scripts/sdlc-gates/`; `update` rewrites the manifest `gates` entries that still hold an earlier default. A gate path you chose yourself is kept: check it |
| `spec-kit` and module skills in `.agents/skills/` and host skill folders | in the agent folders, `.agents/agents/<agent>/skills/` and `modules/` |
| a copy of a catalog skill you edited, or one the tool cannot recognise | **moved, never deleted**, to `.agents/custom/migrated/<name>/` with one summary WARN. Copies equal to a known catalog version are replaced |
| sessions started before D | still resume; `step next` hands out their gate cards |

Your own `.agents/custom/` content is kept. The catalog `VERSION` is now `0.11.1` (it was `0.10.0` before D and was not bumped when D landed), but the tool does not decide by version: it compares the content of each catalog-named copy with the current source, with recorded earlier versions (`core/migrations/history.yml`) and with the source in the previous `pipeline.home` while that still exists.

### Pack lane overlays

A pack can add steps to a lane without editing it:

```text
packs/<pack>/workflows/overlays/<workflow>/<pack>-<name>.yml     # e.g. pipeline-full/ios-native-sign.yml
```

`apply` copies it to `.specify/workflows/overlays/<workflow>/`. Rules: the overlay `id` starts with `<pack>-` (that is how `specify workflow resolve` shows which pack added a step); `extends` equals the folder name; an overlay **cannot remove or replace a gate**; a closeout (`infra`) step must come after the lane's last gate; a lane that delivers code keeps its `implement` step. `verify` (V9) refuses an overlay that breaks a rule, `apply` does not install it, and `step next` will not start a lane that fails V9.

### Lane docs

`docs/reference/pipeline-flows.md` §1 and §5 are generated from the lane packages. After editing a lane in a catalog checkout:

```bash
reins lanes --doc            # print the generated sections
reins lanes --doc --write    # rewrite the marked regions; verify V12 fails until they match
```

### Maintainers: after a release commit

Regenerate the upgrade history, then commit it:

```bash
pwsh scripts/gen-history.ps1          # core/migrations/history.yml; add -Check to test it without writing
```

If you skip this, an upgrade whose old tool home is gone moves copies of catalog skills to `.agents/custom/migrated/` instead of replacing them. Nothing runs this for you (no CI, no hook).

### Maintainers: after cloning (required, once per clone)

Activate the versioned git hooks; the pre-commit hook scans staged changes with gitleaks and
refuses the commit on a finding, or when gitleaks (>= 8.20.0) is not installed:

```bash
pwsh ./scripts/install-git-hooks.ps1   # sets core.hooksPath=.githooks for this clone, checks gitleaks
```

It is idempotent and stops without changing anything when `core.hooksPath` already points
elsewhere. A reviewed false positive goes to the root `.gitleaksignore` (with a comment saying why).
CI also scans with gitleaks: the pull request range on PRs, the full history on `main`.

### Maintainers: cutting a beta package

1. Set the root `VERSION` to the release base (`X.Y.Z`), run `pwsh scripts/gen-history.ps1` after the
   catalog changes are committed, commit, and merge to `main`.
2. Tag the commit and push the tag:

   ```bash
   git tag vX.Y.Z-beta.N
   git push origin vX.Y.Z-beta.N
   ```

3. `.github/workflows/release.yml` checks the tag (valid SemVer; base equals `VERSION`; a prerelease
   suffix is required while in beta), runs the tests, packs `Reins` `X.Y.Z-beta.N` and pushes
   it to the owner's GitHub Packages NuGet feed with the workflow's `GITHUB_TOKEN`, then publishes a
   GitHub release for the tag (a pre-release when the tag has a hyphen) with the `.nupkg` and
   `SHA256SUMS` attached. A version that is already published cannot be pushed again: bump `N`.

Check the rules locally: `pwsh .github/scripts/validate-release-version.ps1 -Tag vX.Y.Z-beta.N`
(and `pwsh .github/scripts/test-validate-release-version.ps1`). To allow stable tags later, set
`$RequirePrerelease = $false` in `validate-release-version.ps1`.

---

## Re-adapt

Re-run adapt only when the **stack, packs, or PROJECT.md** changed — not for every tool bump:

```text
/pipeline-adapt mode=update
```

A changed recommendation (new hash) may update `build`/`test`/`format` commands and tracker/PR
types in the manifest; an unchanged one never overrides your manual manifest edits.

---

## Further reading

- [reference/cli.md](reference/cli.md) — command reference with examples
- [reference/cross-repo-install.md](reference/cross-repo-install.md) — end-to-end foreign-repo guide
- [reference/agentic-tool-spec.md](reference/agentic-tool-spec.md) — CLI contract
- [agent-workflow.md](agent-workflow.md) — daily usage
- [reference/pipeline-flows.md](reference/pipeline-flows.md) — SDLC lanes
