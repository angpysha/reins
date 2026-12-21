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
| Tool from source | `pwsh ./bin/agentic-tool.ps1` |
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
reins version
```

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
- Unverified means: the adapter follows the host CLI's documented flags, but no live run has been done (UNVERIFIED: copilot `-C` and `--model`, the whole of gemini and opencode).
- Hooks (session start, prompt submit, pre-edit, post-tool) are installed for every project whose hosts include `claude`. They stay silent until a session exists under `_code_agent/`. Copilot, Gemini and OpenCode hooks are not installed.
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

`reins update` / `apply` best-effort run the same list install when `.specify/` exists.
Sources: **local** uses `--dev` paths; **community** uses marketplace ids; **enterprise**
registers an org catalog then installs by id. Batch continues on errors and exits non-zero
if any entry failed.

Branch format: `{type}/{ISO-week}-{slug}` (e.g. `feature/33-speckit-branch-format`).
Spec directories stay `specs/NNN-slug` and remain independent of the git branch name.
See `speckit-tools/packages.yml`, `speckit-tools/presets/branch-format/README.md`,
`core/skills/branch-format/SKILL.md`, and `core/skills/spec-kit-packages/SKILL.md`.

**Tasks / beads presets** (also listed in `packages.yml`): `br-task-graph`, `grill-tasks`,
`render-tasks`, `implement-br-task` — `br`-first Spec Kit tasks + implement sync. Shared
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
| `tasks` / `analyze` / `taskstoissues` | Planning |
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
  .backup/<ts>/            # settings snapshots (last 5)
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

## Dashboard (multi-workspace hub)

```bash
reins dashboard
# or: reins dashboard --register /path/to/other/repo
```

Machine-global registry: `~/.agentic-pipeline/workspace-registry.json`.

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
cd /path/to/your-project && reins update                    # 2. each repo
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

### Upgrading from an earlier install

Run `reins update` in each repo after installing the new tool. What changes for you:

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
