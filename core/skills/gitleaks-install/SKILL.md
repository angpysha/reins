---
name: gitleaks-install
description: >-
  Install gitleaks (>= 8.20.0), the secret scanner the pipeline requires in every lane: `step done`
  of each agent step and the git pre-commit hook scan with it, and `step next` starts no run without
  it. Human-run: brew on macOS, winget or scoop on Windows, instructions elsewhere. Use when
  `agentic-tool tools check` reports gitleaks not_installed or version_out_of_range.
argument-hint: "[-DryRun] [-Force]"
disable-model-invocation: true
---

# gitleaks-install

[gitleaks](https://github.com/gitleaks/gitleaks) finds secrets (keys, tokens, passwords) in files
and git history. The pipeline calls it with `gitleaks dir` / `gitleaks git`, a JSON report and `--redact`, so no
secret value is printed. It needs 8.20.0 or later: the commands appeared in 8.19.0 but had bugs
there, and `agentic-tool tools check` proves them with a real scan of an empty folder.

A **human** runs this skill: it installs software on the machine. An agent never runs it; when
gitleaks is missing the agent stops and names this skill.

## Run

```powershell
$S = '.agents/skills/gitleaks-install/scripts/install-gitleaks.ps1'
pwsh $S -DryRun   # show what would run
pwsh $S           # install (or report the version already installed)
```

| OS | Command the script runs |
|----|-------------------------|
| macOS | `brew install gitleaks` (`brew upgrade gitleaks` when older than 8.20.0) |
| Windows | `winget install --id Gitleaks.Gitleaks -e`; without winget `scoop install gitleaks` |
| other / no package manager | prints the release page: https://github.com/gitleaks/gitleaks/releases (put `gitleaks` on PATH) |

Then check: `agentic-tool tools check` (gitleaks `ok`), and in a project `agentic-tool verify`
(secrets checks).

## Outputs

- Exit codes: `0` gitleaks >= 8.20.0 on PATH, `1` no package manager (instructions printed),
  `2` install failed or the installed version is still too old
- Nothing in the project is written.

## Allowlisting is the human's

False positives are allowlisted only by the human: `.gitleaks.toml`, `.gitleaksignore` (both
protected: an agent edit is refused; use 3-part `file:rule:line` fingerprints, a 4-part
`commit:file:rule:line` one does not match step done or commit scans), a `gitleaks:allow` comment
on the line (one the agent adds does not count), or `orchestration.secrets.allow` in
`pipeline.manifest.json`. After editing them, run `agentic-tool secrets accept` in a terminal:
the checks use the accepted copy in the per-user state, not the files.
