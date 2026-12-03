# Feature Specification: Secret-Leak Protection

**Status**: Implemented (macOS driven with the real gitleaks 8.30.1, stubs only for "absent / too old / failing"; Windows not run) | **Created**: 2026-12-03 | **Depends on**: [014](../014-dynamic-agent-dispatch/spec.md) (agent steps, step done, hooks, protected areas, enforcement registry)

Contract: [014 contracts/agent-step-and-cli.md, "Secret-leak protection (spec 019)"](../014-dynamic-agent-dispatch/contracts/agent-step-and-cli.md). Rules: `core/enforcement.yml` from `secret-scan-step-done` on.

## Problem

Agents read, write, run and commit with the user's rights. A token in a source file, a handoff, a commit, a Bash command, a chat message or a tool output leaks into git history, transcripts and the model. A mandatory rule is enforced by the tool or a hook, never by instruction text.

## Flow

```mermaid
flowchart LR
  A[agent step] -->|step done| S{gitleaks: changed files, commits, session files}
  S -->|finding| R[refused: secret_detected, attempt +1]
  S -->|missing / error| U[refused: secret_scan_unavailable / failed, no attempt]
  S -->|clean| OK[accepted]
  C[git commit] --> P{pre-commit: gitleaks staged}
  P -->|finding / missing / error| B[exit 1]
  H[Claude Code tool call / prompt] --> K{built-in patterns}
  K -->|hit| X[blocked, rule named, no value]
```

## Requirements

### Detectors
- **FR-001**: gitleaks >= 8.20.0 is a required tool in every lane (`core/tools.yml`). 8.19.x had `dir`/`git` bugs, so the check is the version range plus a probe that proves the commands work: a real `gitleaks dir` scan of an empty temp folder must exit 0 with an empty report (builtin probe `gitleaks_scan`). Skill `gitleaks-install` (human-run) installs it: brew on macOS, winget or scoop on Windows, the release page otherwise.
- **FR-002**: gitleaks runs with `--redact`, a JSON report (read for file, line, rule, commit only, then deleted), `--ignore-gitleaks-allow` and a distinct exit code. `GITLEAKS_CONFIG*` from the environment is not inherited. `--config` and `--gitleaks-ignore-path` always point into the accepted allowlist snapshot (FR-023), never at the project files; history and staged scans run with an empty working folder and `GIT_DIR` so gitleaks cannot pick up the project's own `.gitleaksignore`.
- **FR-003**: A built-in pattern set (no child process) serves the hooks: private key, AWS key id, GitHub tokens, GitLab PAT, Slack token and webhook, Stripe live key, Google API key, npm token, Azure storage key and SAS, JWT, Anthropic and OpenAI keys, and keyword = high-entropy literal shapes (quoted value; unquoted YAML/INI/`.env`/`KEY=value cmd`/`docker run -e KEY=value`; connection strings `Password=…;`/`AccountKey=…;`). Placeholders (`xxxx`, `<token>`, `changeme`, `example`, `${VAR}`, `$(…)`, `%VAR%`, three or fewer distinct characters) are not hits. A generic value is judged on what is left after `$NAME` references and `*` masks are cut out; identifier-like values (two or more word parts with a real word, such as `api-tls-cert-2026`), pagination keys and base64 JSON are not hits. Azure DevOps PATs have no reliable shape and are left to gitleaks.

### Enforcement points
- **FR-004**: `step done` of every agent step scans the files the step changed or created, its new commits and the session files it wrote. A finding refuses the handoff: `secret_detected: <file>:<line> (<rule>)`, attempt + 1, event `secret_detected {key, findings: [{file, line, rule}]}`. In the scanned files only a NEW finding counts, relative to the card's dispatch baseline commit: a finding is not new when every line of it (gitleaks `StartLine`..`EndLine`, compared without surrounding white space) occurs somewhere in that file at the baseline commit. So editing a line next to a committed fake test token, or moving that line, is accepted; a second token, a changed value on the same line, or a token in a file that did not exist at the baseline is refused. A finding in the step's own session files (`_code_agent/`: handoff, run folder) always counts, and the scan of the step's new commits is not filtered. Line text is compared in memory only, never printed or stored.
- **FR-005**: gitleaks missing or failing refuses `step done` with `secret_scan_unavailable` / `secret_scan_failed` (no attempt counted, event `secret_scan_failed`); never a silent pass.
- **FR-006**: `step next` starts no run while gitleaks is not on PATH, or (lane host claude) while the secret hooks are missing.
- **FR-007**: `apply`/`update` install a git pre-commit hook (POSIX sh block, journaled write, idempotent) that runs `agentic-tool hook git-pre-commit` (gitleaks on the staged changes).
- **FR-008**: An existing user hook is kept: the block is inserted after its shebang.
- **FR-009**: With `core.hooksPath`, husky, lefthook or pre-commit (or a hooks folder outside the project, a link, a non-sh hook) nothing is written; apply prints a WARN with the one line to add.
- **FR-010**: `verify` (check `secrets`) reports the pre-commit state and missing secret hooks.
- **FR-011**: Claude Code `pre-edit` blocks only NEW hits: a value already in the file on disk or in the Edit's `old_string` does not block.
- **FR-012**: `pre-bash` blocks literal secrets, secret-printing commands (reading protected secret files including `cat<.env`, `git show <rev>:<protected>`, `git diff`/`git log -p`/`git blame` on a protected file; `printenv`, bare `env`/`set`, `echo $SECRET_NAME`/`$env:NAME`, `gh auth token`, `az account get-access-token`, `az keyvault secret show`, `aws configure get … secret`, `aws secretsmanager get-secret-value`, `kubectl get secret … -o yaml|json|jsonpath`, `dotnet user-secrets list`, `docker compose config`, `security find-generic-password -w`, `git credential fill`, …), `git commit --no-verify`/`-n`, writes onto `.gitleaks.toml`/`.gitleaksignore` (redirect, `cp`/`mv`/`install`/`ln`/`rsync`, `sed -i`/`perl -i`, `tee`, PowerShell `Set-Content`/`Copy-Item`…) and `agentic-tool secrets accept`. A variable name that only contains a keyword (`TOKENIZERS_PARALLELISM`) or names a non-value (`…_FILE/_PATH/_URL/_NAME/_HEADER/_ID`) is not a secret; text in single quotes is literal; `git commit -uno` is not `--no-verify`. Ordinary commands pass.
- **FR-013**: A new `pre-read` hook (Read, Grep, Glob) blocks protected secret files (defaults include `.env*`, `.envrc`, `.npmrc`, `.pypirc`, `*.tfvars`, `*.pem`, `*.crt`, `*.cer`, `*.key`, SSH keys, …). Certificate-like files (`*.pem`, `*.crt`, `*.cer`, `*.key`) are blocked only when their content has a private-key header (at most 1 MB read; unreadable, oversized or outside the project means blocked). `.env*`, `.envrc`, `.npmrc`, `.pypirc` and `*.tfvars` are readable when git tracks them and the built-in patterns find nothing in them. The defaults are extended by the accepted `orchestration.secrets.protected_files` and `readable_files`. Links (symbolic links, junctions; the same check in the pre-bash reading list): when the path read is a link, the decision is made on the given name, on every hop of its link chain (at most 40) and on the fully resolved target, so `settings.txt -> .env` is blocked. The content and tracked exceptions are judged on the resolved target (a link to a tracked clean `.env.development` is readable, a link to a `.pem` with a private-key header is not). A link that matches by name or by a hop but cannot be resolved, loops or leads outside the project is blocked; a link where no name matches (`notes.txt -> README.md`, also dangling or outside) is readable. Only paths that are links pay for the resolution.
- **FR-014**: `prompt-submit` blocks a message with a hit, naming the rule and not the value. Gate answers are unaffected.
- **FR-015**: `post-tool` appends `secret_seen {tool, rule}` and warns the model.
- **FR-016**: All hooks are installed by the existing installer and required at run start. Each hook is silent unless it blocks.
- **FR-017**: Hosts other than Claude Code get FR-004..FR-010 only (recorded as a gap).

### Allowlisting is human-only
- **FR-018**: `.gitleaks.toml` and `.gitleaksignore` are protected areas (step done refuses an agent change; pre-edit and pre-bash block it).
- **FR-019**: The built-in patterns honour `gitleaks:allow` and `orchestration.secrets.allow {patterns, paths}`. An edit of `orchestration.secrets` is blocked in pre-edit.
- **FR-020**: A `gitleaks:allow` marker added by the agent does not silence a finding. step done honours a marker only on a line already in the file at the dispatch commit; the hooks honour it only on a line already in the file on disk.
- **FR-023**: Every check (hooks, step done, pre-commit, verify) uses the human-accepted allowlist snapshot in the per-user state (`<AGENTIC_PIPELINE_HOME>/runs/<project id>/secrets-allowlist/`: `config.toml`, `extend-N.toml`, `ignore/.gitleaksignore`, `accepted.json`, `accept.log`), never the project files. It holds copies of `.gitleaks.toml` (with a relative `[extend] path` resolved against the project root and copied), `.gitleaksignore` and the `orchestration.secrets` section. `apply`/`update` take it only when none exists; afterwards only the human-only command `agentic-tool secrets accept [--target DIR]` refreshes it, printing what changed (names and counts, no values) and appending a log line. pre-bash always blocks that command.
- **FR-024**: When the project files differ from the snapshot, blocking hooks and the step done / pre-commit refusals add one line naming `agentic-tool secrets accept`; `verify` reports a WARN. `secrets accept` and `verify` WARN when `.gitleaks.toml` lacks `[extend] useDefault = true` (gitleaks then uses only the file's own rules).
- **FR-025**: A finding's remedy names the exact 3-part fingerprint `file:rule:line` to add to `.gitleaksignore` and the `secrets accept` step. Only 3-part fingerprints match working-tree, staged and step-done findings; 4-part `commit:file:rule:line` fingerprints match only that commit in a history scan.

### Default exceptions
- **FR-026** (Firebase client keys): for the Google API key rule only (built-in `google-api-key`, gitleaks `gcp-api-key`), a finding in `google-services.json`, `GoogleService-Info.plist` or `firebase_options.dart` neither blocks a hook nor refuses step done / pre-commit. These keys ship inside every client app and are restricted server-side. `orchestration.secrets.strict_firebase: true` turns the exception off.
- **FR-027** (tool lock hashes): a gitleaks finding on a line of a pipeline lock file `.agents/*.lock.json` that is exactly `"<name>": "<64 hex digits>"` is dropped (sha256 of a file whose name contains a keyword such as `api`).

### Redaction and cost
- **FR-021**: Messages, events and test output show at most the rule, file, line (and never more than the first 4 characters); never the value.
- **FR-022**: Hook latency stays within the existing 4 s time box (measured: see the implementation report). step done adds one gitleaks run over a staged copy of the scan set.

## Known gaps

See `core/enforcement.yml` rules `secret-scan-step-done`, `secret-pre-commit`, `secret-hooks-claude` and `secret-allowlist-human-only`. In short:
- The patterns and command checks are heuristics: unknown formats, split or encoded values, and indirection through variables, scripts or aliases are missed.
- MCP and WebFetch output is only warned about after it is in the conversation.
- A blocked prompt may remain in the host's local history.
- The human's `--no-verify` from a terminal skips the hook.
- step done finds a secret only after it was written. A refused handoff stays on disk as `handoff.rejected.<n>.json` in the git-ignored session folder. Gitignored files outside the session folder are not scanned.
- `secrets accept` is blocked only by the Claude Code pre-bash hook; an agent on another host can run it (the snapshot still records who and when in `accept.log`). A Bash rewrite of the manifest or the allowlist files is not blocked by name in every form (python, jq, `sed -i` on the manifest), but it has no effect until the human accepts it.
- `allow.paths` silences every built-in hit under the path, including a new real token.
- gitleaks applies the default rules through one `[extend]` level only; an extended file that itself extends another does not bring the defaults (verify and accept WARN when the accepted config does not use them).
- A 4-part fingerprint does not silence a step done or pre-commit finding (FR-025).
- Remaining hook heuristics: a quoted value shorter than 16 characters is not a generic hit; NEW real JWTs in test fixtures, ASP.NET Identity `PasswordHash` seeds, APNs device tokens and minified web bundles with a Firebase web key still block (category C, by design).
- A hard link to a protected file cannot be told apart from an ordinary file; it is judged by its own name only. (Symbolic links and junctions are followed, FR-013.)
- step done judges "new" against the baseline COMMIT: a file that was already dirty at dispatch is compared with its committed version (the dispatch record keeps only a content hash), so an uncommitted token that was there before the step still counts as new. The comparison is by line text in the whole file: a pre-existing token line copied elsewhere in the same file is not new.
- A `.gitleaks.toml` without `[extend] useDefault = true` really switches gitleaks detection off at step done and at commit (confirmed with gitleaks 8.30.1: a fake GitHub token commits and step done accepts it); only the Claude Code pre-edit hook (built-in patterns) still blocks it. `secrets accept` and `verify` only WARN about it.
- The first snapshot (`apply`/`update` when none exists) adopts the allowlist files and `orchestration.secrets` as they are, including an allowlist an agent wrote before that first run.
- The lock-hash exception (FR-027) judges the line as it is in the working-tree file, not the staged blob.
