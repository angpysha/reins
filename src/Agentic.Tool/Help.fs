module Agentic.Tool.Help

open System

/// Per-command help: summary, usage, options, copy-paste examples.
/// Keep in sync with docs/reference/cli.md (same examples).
type CommandHelp =
    { Name: string
      Summary: string
      Usage: string list
      Options: (string * string) list
      Examples: (string * string) list }

let private hostOpt = "--host LIST", "auto (manifest → detection) | all | manual | comma list: cursor,claude,windsurf,codex,copilot,gemini,opencode (lanes: claude; copilot, gemini, opencode unverified)"
let private targetOpt = "--target DIR", "target repository (default: current directory)"
let private codeSearchOpt = "--code-search B", "serena (default) | codesearch | mcp-codebase-search | none"

/// Placeholder replaced at print time with the lane ids from the registry (never a literal list).
let private laneIdsToken = "{lane-ids}"

let private laneIdsText () =
    try
        match Lanes.laneIdsFor (IO.Directory.GetCurrentDirectory()) with
        | [] -> "lane id from the lane registry (see: reins lanes)"
        | ids -> PipelineHome.bars ids
    with _ ->
        "lane id from the lane registry (see: reins lanes)"

let commands: CommandHelp list =
    [ { Name = "install"
        Summary = "Initial setup of a repository (refuses on an existing install — use update)."
        Usage = [ "reins install [--target DIR] [--host LIST] [--code-search B] [--no-mcp] [--force]" ]
        Options =
          [ targetOpt
            hostOpt
            codeSearchOpt
            "--no-mcp", "skip code-search install and MCP wiring"
            "--force", "re-initialize an already installed repository" ]
        Examples =
          [ "Cursor + Claude Code in the current repo", "reins install --host cursor,claude"
            "Auto-detect IDEs (.cursor/, .claude/, CLAUDE.md, …)", "reins install"
            "Another folder, codesearch instead of Serena", "reins install --target ~/src/shop-api --host claude --code-search codesearch"
            "Offline / CI: no MCP install", "reins install --host cursor --no-mcp"
            "Only .agents/ (no IDE folders)", "reins install --host manual" ] }

      { Name = "update"
        Summary = "Settings-safe refresh after a tool upgrade: backup → apply → Spec Kit + packages (extensions/presets) → MCP → restore your settings → links → verify."
        Usage =
          [ "reins update [--target DIR] [--host LIST] [--code-search B] [--no-mcp]"
            "                    [--preserve-user | --discard-user] [--force]" ]
        Options =
          [ targetOpt
            hostOpt
            codeSearchOpt
            "--no-mcp", "skip code-search install and MCP wiring"
            "--preserve-user", "keep your own skills, agents, hooks and rules (default); an edited copy of a catalog skill is moved to .agents/custom/migrated/<name>/ (never deleted) and the catalog copy is installed"
            "--discard-user", "let the catalog version win over your edits of catalog agents and rules; edited catalog skill copies still go to .agents/custom/migrated/, never deleted"
            "--force", "with --discard-user: also take the catalog over a .hand-added skill folder that is still in place (nothing is deleted: an edited catalog-named copy was moved to .agents/custom/migrated/ first)" ]
        Examples =
          [ "After upgrading reins (keeps manifest, MCP/IDE settings, your skills)", "reins update"
            "Add Claude Code next to Cursor", "reins update --host cursor,claude"
            "Switch primary code search to codesearch", "reins update --code-search codesearch"
            "Refresh several repos", "for d in ~/src/api ~/src/web; do reins update --target \"$d\"; done"
            "Take catalog versions over your edited agents and rules (edited skill copies go to .agents/custom/migrated/)", "reins update --discard-user --force" ] }

      { Name = "recommend"
        Summary = "Strictly validated writer of .agents/pipeline.recommendation.json (used by /pipeline-adapt)."
        Usage =
          [ "reins recommend --list"
            "reins recommend --packs P1[,P2] [--features PACK:F1+F2] [--agents LIST] [--hosts LIST]"
            "                       [--build CMD] [--test CMD] [--format CMD] [--tracker T] [--pr T]"
            "                       [--target-branch NAME] [--code-search B] [--lane L] [--confidence C]"
            "                       [--signal TEXT]... [--target DIR] [--dry-run]" ]
        Options =
          [ "--list", "print valid packs (+ features), agents and code-search backends"
            "--packs LIST", "required; pack names from --list"
            "--features PACK:F1+F2", "optional pack features (repeatable)"
            "--agents LIST", "default: all core agents"
            "--hosts LIST", "cursor,claude,windsurf,codex,copilot,gemini,opencode (default: manifest hosts)"
            "--build/--test/--format CMD", "default: first pack's manifest_defaults"
            "--tracker T", "beads (default) | azure-devops | github | none"
            "--pr T", "manual (default) | github | azure-devops"
            "--lane L", laneIdsToken
            "--confidence C", "high | medium (default) | low"
            "--dry-run", "print the JSON, write nothing" ]
        Examples =
          [ "See what is valid", "reins recommend --list"
            ".NET API + EF Core, Native AOT, two IDEs",
            "reins recommend --packs dotnet-minimal,postgres-ef --features dotnet-minimal:native-aot --hosts cursor,claude --confidence high --signal \"PROJECT.md: .NET 10\""
            "Node service with custom test command", "reins recommend --packs node-typescript --test \"npm test -- --ci\" --pr github"
            "Preview only", "reins recommend --packs flutter-bloc --dry-run" ] }

      { Name = "apply"
        Summary = "Extract the recommended catalog assets into .agents/ and merge the manifest (update runs this for you)."
        Usage = [ "reins apply [--target DIR] [--from FILE] [--host LIST] [--preserve-user | --discard-user] [--force]" ]
        Options =
          [ targetOpt
            "--from FILE", "recommendation file (default .agents/pipeline.recommendation.json)"
            hostOpt
            "--preserve-user / --discard-user / --force", "same as update" ]
        Examples =
          [ "Apply the current recommendation", "reins apply"
            "Apply a recommendation kept elsewhere", "reins apply --from ./recs/backend.json" ] }

      { Name = "sync"
        Summary = "Link .agents/ skills/agents/rules into IDE folders (one relative symlink per entry)."
        Usage = [ "reins sync [--target DIR] [--host LIST]" ]
        Options = [ targetOpt; hostOpt ]
        Examples =
          [ "Re-link the manifest hosts", "reins sync"
            "Link only Claude Code", "reins sync --host claude"
            "Inspect the result", "ls -l .claude/skills   # checkpoint -> ../../.agents/skills/checkpoint" ] }

      { Name = "verify"
        Summary = "Check lane/role registries, role tiers, the agent step type, step-id and control-flow rules, footprint caps, tool requirements, then structure, gates, pack skills, host links, Spec Kit and catalog version."
        Usage = [ "reins verify [--target DIR] [--session S]" ]
        Options =
          [ targetOpt
            "--session S", "also check the run records of session S: every card.json under runs/ has a closed, failed, stale or aborted run (or is in the open batch)" ]
        Examples =
          [ "Check the current repo", "reins verify"
            "Check one session's run records too", "reins verify --session 20261117-checkout"
            "Use in CI (non-zero exit on problems)", "reins verify --target \"$GITHUB_WORKSPACE\"" ] }

      { Name = "tools"
        Summary = "Check required/optional tools (presence, version, health probe) from core/tools.yml; writes .agents/tools.status.json."
        Usage = [ "reins tools check [--target DIR] [--lane L] [--json] [--no-cache]" ]
        Options =
          [ targetOpt
            "--lane L", laneIdsToken
            "--json", "print the status file JSON instead of the table"
            "--no-cache", "run every version call and probe now (as verify does). Otherwise a check that passed in the last 10 minutes is reused from the per-user probe cache (outside the project; keyed by the executable file the PATH lookup resolves to, its size and time, the tool build, the tool's declaration and the project), and its probe reads 'ok (cached)'; a failed check is never reused. The tools are checked in parallel either way" ]
        Examples =
          [ "Check the tools for the current repo (exit 1 when a required tool fails)", "reins tools check"
            "CI: the same check verify runs", "reins tools check --target \"$GITHUB_WORKSPACE\""
            "Needs for one lane, machine-readable", "reins tools check --lane micro --json"
            "After fixing or reinstalling a tool: probe everything again", "reins tools check --no-cache" ] }

      { Name = "dashboard"
        Summary = "Multi-workspace hub, read-only: registry, workspace detail, sessions with run status, steps, gates and secret events."
        Usage =
          [ "reins dashboard [--target DIR] [--port N] [--register PATH] [--smoke] [--generate-only] [--serve]"
            "                       [--detail DIR]" ]
        Options =
          [ "--register PATH", "add a workspace to ~/.agentic-pipeline/workspace-registry.json"
            "--serve / --port N", "host the dashboard locally on 127.0.0.1 (default port 8765)"
            "--generate-only", "write HTML only (.session-ui/ in the target)"
            "--smoke", "quick registry + Spec Kit readiness check"
            "--detail DIR", "one workspace in detail"
            "read-only", "the dashboard never resumes a run, never supplies a gate verdict and writes no session file or per-user state; run data comes from reins runs --snapshot. A gate is answered by the human in the host chat with the gate word; the run is advanced by reins step next <session>. The removed --resume-run/--resume-input exit 1 with that pointer" ]
        Examples =
          [ "Open the hub", "reins dashboard"
            "Serve on another port", "reins dashboard --serve --port 9000"
            "Register another repo", "reins dashboard --register ~/src/shop-api"
            "Health check all workspaces", "reins dashboard --smoke"
            "One workspace with its sessions, then continue a run", "reins dashboard --detail ~/src/shop-api --generate-only   # then: reins step next <session>" ] }

      { Name = "speckit-packages"
        Summary = "Install/update Spec Kit presets/extensions from speckit-tools/packages.yml (merge-only)."
        Usage = [ "reins speckit-packages list|install|update [--target DIR] [--file PATH] [--id ID]" ]
        Options =
          [ targetOpt
            "--file PATH", "package list (default: catalog speckit-tools/packages.yml)"
            "--id ID", "only this package" ]
        Examples =
          [ "List catalog packages", "reins speckit-packages list"
            "Install everything listed", "reins speckit-packages install"
            "Install one extension", "reins speckit-packages install --id spec-branch"
            "Bug triage extension (/speckit-bug-assess → fix → test)", "reins speckit-packages install --id bug"
            "Update from your own list", "reins speckit-packages update --file ./team-packages.yml" ] }

      { Name = "lanes"
        Summary = "List the resolved lanes (core, packs, project) with proposal-card data; reads .agents/registry.json."
        Usage = [ "reins lanes [--target DIR] [--json]"; "reins lanes --doc [--write] [--target DIR]" ]
        Options =
          [ targetOpt
            "--json", "raw JSON instead of TOON"
            "--doc", "print the generated lane catalog and phase flow (docs/reference/pipeline-flows.md §1, §5) from the core lane packages of the catalog home"
            "--write", "with --doc: rewrite the marked regions of docs/reference/pipeline-flows.md in the catalog home (refused when the file or a marker is missing); verify V12 fails until they match" ]
        Examples =
          [ "Lane ids and when to pick each", "reins lanes"
            "Machine-readable, another repo", "reins lanes --target ~/src/shop-api --json"
            "Regenerate the lane docs after editing a lane (catalog checkout)", "reins lanes --doc --write" ] }

      { Name = "checkpoint"
        Summary = "Session checkpoints under _code_agent/<session>/ (used by agents; resumable across chats)."
        Usage = [ "reins checkpoint <command> <session> [args...]   (reins checkpoint for the list)" ]
        Options = [ "start|done|log|save|read|ls|gate|event|resume|view|metrics", "see: reins checkpoint" ]
        Examples =
          [ "Start a step", "reins checkpoint start rate-limit 7 7.1 developer \"implement limiter\""
            "Record a passing gate", "reins checkpoint gate rate-limit pass dev T012"
            "Resume in a new chat", "reins checkpoint resume rate-limit" ] }

      { Name = "runs"
        Summary = "Tracking board of a session's agent runs (state, attempt, age); a run past its stale limit is shown and persisted as stale."
        Usage =
          [ "reins runs <session> [--target DIR] [--json]"
            "reins runs <session> --report [--target DIR]"
            "reins runs --snapshot [<session>] [--target DIR]" ]
        Options =
          [ targetOpt
            "--json", "print the board as JSON instead of TOON"
            "--snapshot", "read-only JSON of every session (or the one named) for the dashboard: run status, open cards, steps with state, attempts and duration, gates with state and verdict source, secret events (rule, file and line only), report.md present; takes no session lock, never persists stale, writes nothing"
            "--report", "write _code_agent/<session>/report.md instead: Mermaid flowchart, est. tokens per step against budget, one table, session events, and a Review metrics section (knowledge-check refusals, unknowns found, questions asked of the human, scenarios not met, human overrides) when a count is above zero (no prose)" ]
        Examples =
          [ "Board of one session (resume point for a fresh orchestrator)", "reins runs 20261117-checkout"
            "Write the run report", "reins runs 20261117-checkout --report"
            "Machine-readable, another repo", "reins runs 20261117-checkout --target ~/src/shop-api --json"
            "Read-only snapshot of all sessions (what the dashboard shows)", "reins runs --snapshot" ] }

      { Name = "step"
        Summary = "Drive the confirmed lane's Spec Kit workflow: next hands out step cards, done takes a handoff or gate verdict, override waives one failed tool for one run, close ends a session; every result ends with a next: line."
        Usage =
          [ "reins step next <session> [--spec TEXT] [--retry KEY] [--accept-protected] [--fresh] [--target DIR] [--json]"
            "reins step done <session> <key> [--verdict V] [--target DIR] [--json]"
            "reins step override <session> <tool> --reason TEXT [--target DIR]"
            "reins step close <session> [--target DIR]" ]
        Options =
          [ "--spec TEXT", "next: workflow input spec; needed to start the run, and with a completed or aborted run it starts a new one (old runs/ moves to runs.archive/<run_id>/)"
            "--retry KEY", "next, human only (blocked from Bash while a session runs): a failed run KEY is reset to attempt 1 (its handoff moves to handoff.failed.<n>.json) and the engine resumed; a refused (rejected) run is issued again with a new file baseline, so a file you changed yourself no longer counts against the step. When protected files (.agents/, .specify/, .git/ hooks, the manifest, …) changed since the card was dispatched, nothing is retried and they are listed"
            "--accept-protected", "next, human only (blocked from Bash while a session runs): take over the listed protected changes as yours (e.g. you added orchestration.generated_files to the manifest): with --retry those made since the card was dispatched, alone those made between steps that refused the next card's dispatch (also after a restart); event protected_changes_accepted"
            "close", "human only (blocked from Bash while a session runs): end a session, also an abandoned one: its run locks are released in the per-user state, each gate still open is first recorded as a `gate_abandoned` decision record (spec 018 T015; never an approve or reject), its open gates and answers cleared, state.json set to status closed; the Bash guard goes off once no session holds an open run lock; a released run is never resumed (restart with --spec, which reopens the session: status in_progress, event session_reopened)"
            "--fresh", "next: a fresh orchestrator session after a checkpoint; the budget counts cards and handoffs from here on"
            "--verdict V", "done: the human's answer for a gate key (one of the gate's options); on Claude Code accepted only after the human replied with just that option word in the chat (recorded by hook prompt-submit; a run starts only with the hooks installed), else exit 1 and verdict_unattested; other hosts record it unattested"
            "secret scan", "done of an agent card: gitleaks (>= 8.20.0) scans the files the step changed or created, its new commits and the session files it wrote, with the allowlist the human accepted (reins secrets accept), not the project files; a finding refuses the handoff when it is new since the card's dispatch commit (a line already in that file there does not count; the session files and new commits always count) (secret_detected: <file>:<line> (<rule>), attempt +1, event secret_detected; secret_remedy names the file:rule:line fingerprints for .gitleaksignore; secret_allowlist_changed when the files differ from the accepted copy); gitleaks missing or failing refuses without counting an attempt (secret_scan_unavailable / secret_scan_failed, event secret_scan_failed); step next does not start a run without gitleaks; a gitleaks:allow comment counts only when the line was already committed; Firebase client keys in google-services.json, GoogleService-Info.plist, firebase_options.dart are not refused unless orchestration.secrets.strict_firebase"
            "work kind and evidence", "a card carries work_kind (feature | fix | refactor | docs) from the plan item, a [fix] marker in the task line or the step; no kind, or an invalid one, is treated as not fix and the card says so. For a fix task step done refuses a handoff whose top-level evidence object lacks symptom, reproduction, cause (file:line), mechanism, ruled_out, blast_radius.found_by or a test (ref, or none_reason). For any task it refuses a cited file:line that does not exist and a symbol absent from the code map (no map: a labelled word search of the files). A diagnose card (diagnose: true) is refused if a tracked file changed (the fast and full lanes open one per fix item of the plan, before implement; the tool derives the list fix_tasks from parallel_tasks, and the fix implement card names the accepted diagnosis). The diff of a fix implement run is read for shallow-fix signals (core/shallow-signals.yml, packs/<pack>/shallow-signals.yml, .agents/shallow-signals.yml): an assertion removed or weakened, a test skipped or deleted, an exception swallowed, a warning suppressed, a branch on a test input, only tests changed; a signal without an evidence.justifications entry {signal, reason} is refused as shallow_signal:<id>, a justified one is accepted and stored in the run record. Each refusal counts as an attempt; at the cap the run stops for the human with the refused evidence. Evidence checked without a fresh map is labelled in runs --report and in the review package"
            "reuse check", "next of an implement task in short, fast and full lists \"Possible existing code\" in the brief (path, symbol, why it matched; at most `code_intel.map.reuse_candidates`, default 5; from the code map, else the word search labelled `fallback`; it says so when nothing is found) and stores the shown candidates on the card. done refuses an implement handoff whose `outputs.reuse_check[]` lacks the task's item {task, decision: reuse | extend | new, reason: one line, path, symbol}, has another decision, an empty reason, or `reuse` or `extend` with no path or a path that does not exist (spec 016 FR-021)"
            "--reason TEXT", "override: why the failed tool may be skipped (recorded in a check_overridden event)"
            targetOpt
            "--json", "print the result as JSON instead of TOON"
            "exit codes", "0 a result (also failed, aborted, over), 1 the tool refused to act or step done refused the handoff (recorded, reasons printed), 2 session lock not obtained"
            "AGENTIC_TOOL_TIMING=1", "environment, off by default: print one 'timing: <phase> <n> ms' line per measured phase on stderr (every command except hook; also inside the engine's readiness step, whose output the engine keeps)" ]
        Examples =
          [ "Start the confirmed lane and get the first cards", "reins step next 20261117-fix-login --spec \"Fix token refresh race\""
            "Next cards of a running session", "reins step next 20261117-fix-login"
            "After a checkpoint, in the new orchestrator session", "reins step next 20261117-fix-login --fresh"
            "Report a finished agent card", "reins step done 20261117-fix-login implement"
            "Answer a gate (after the human replied approve in the chat)", "reins step done 20261117-fix-login review-spec --verdict approve"
            "Waive a failed tool for one run", "reins step override 20261117-fix-login ast-grep --reason \"not on this machine\""
            "Human retry of a failed step", "reins step next 20261117-fix-login --retry implement"
            "Human ends an abandoned session (in a terminal)", "reins step close 20261117-fix-login" ] }

      { Name = "hook"
        Summary = "Host hook entry points (installed add-only into .claude/settings.json of every project with a claude host; not installed for copilot, gemini, opencode); reads the hook JSON on stdin."
        Usage =
          [ "reins hook <session-start|pre-edit|pre-bash|pre-read|post-tool|prompt-submit>"
            "reins hook git-pre-commit" ]
        Options =
          [ "session-start", "silent until _code_agent/ holds a session; then print the tool status from .agents/tools.status.json and mark a fresh orchestrator session for open step-loop sessions (not on resume)"
            "secrets", "always on (no session needed), silent unless it blocks; built-in patterns (private key, AWS, GitHub, GitLab, Slack, Stripe live, Google, npm, Azure storage/SAS, JWT, Anthropic, OpenAI, keyword = high-entropy literal), placeholders (xxx, <token>, changeme, ${VAR}, $(...), %VAR%) are not hits; messages name the rule, file and line, never the value; a gitleaks:allow comment counts only when the human wrote it (the line is already in the file), and orchestration.secrets.allow {patterns, paths} as last accepted with reins secrets accept (a blocking message adds a Note when the project files differ from that copy)"
            "pre-edit", "always: block (exit 2) an edit whose new text holds a new secret (one already in the file or in old_string does not count), an edit of .gitleaks.toml or .gitleaksignore, and a change of orchestration.secrets in the manifest. Only while an agent-step session is in progress: block (exit 2, reason on stderr) an Edit/Write/MultiEdit/NotebookEdit of a tracked file by the main session (no agent_id), even while a run is dispatched (never _code_agent/, specs/, .agents/, untracked or ignored files); while a wrong-workspace notice is pending, any tracked file outside _code_agent/ and .agents/; in the same states as pre-bash (also failed or aborted) an edit of the per-user run state or of a tool-owned _code_agent/ file (run.json, card.json, brief.md, events.jsonl, …)"
            "pre-bash", "bind the gate cards of a session to the chat that runs reins step next <session>; only while the project has a run lock in the per-user state that the tool has not recorded completed, superseded or released (in progress, failed, aborted or refused; project files cannot switch this off): block (exit 2) a Bash command that runs reins hook, starts claude -p, names the per-user run state, or runs a human-only command (--retry, --accept-protected, step override, step close, workspace confirm, skills add/bind/remove/update, apply, update, install, sync); the message names reins step close <session> for an abandoned session; quoted text of echo, grep/rg and git commit -m is not counted (a heuristic on the command text)"
            "pre-bash secrets", "always: block (exit 2) a command whose text holds a secret, one that prints secret material (cat/less/grep/… or < of a protected secret file, git show rev:<file>, git diff/log -p on one, printenv, bare env/set/export, echo $…TOKEN or $env:…TOKEN, gh auth token, az account get-access-token, az keyvault secret show, aws configure get …secret…, aws secretsmanager get-secret-value, kubectl get secret -o yaml|json, dotnet user-secrets list, docker compose config, security find-generic-password -w, git credential fill, …), git commit --no-verify or -c core.hooksPath, a write to a gitleaks allowlist file (redirect, cp/mv, sed -i, tee, …) and reins secrets accept; ordinary commands (git status, npm install, env FOO=1 cmd, grep -r token docs, echo $TOKENIZERS_PARALLELISM, git commit -uno) pass"
            "pre-read", "always: block (exit 2) Read of a protected secret file, and Grep/Glob whose path or glob targets one (.env, .env.*, .envrc, *.pem, *.crt, *.key, id_rsa*, .npmrc, credentials.json, *.tfvars, … ; *.example, *.sample, *.template, *.dist, *.pub stay readable); *.pem/*.crt/*.cer/*.key are blocked only with a private-key header; .env*, .envrc, .npmrc, .pypirc, *.tfvars are readable when git tracks them and no secret pattern is found; a link is judged by its name, every hop and its resolved target (settings.txt -> .env is blocked), the exceptions by the target; the accepted orchestration.secrets.protected_files and readable_files add globs"
            "git-pre-commit", "what the git pre-commit hook installed by apply/update runs: gitleaks git --pre-commit --staged on the staged changes, with the accepted allowlist (3-part file:rule:line fingerprints); exit 1 with file:line (rule) when it finds a secret, when gitleaks is missing, or when the scan fails; 0 when clean. apply leaves an existing hook in place and adds its block at the top; with core.hooksPath, husky, lefthook or pre-commit it writes nothing and prints a WARN with the line to add; verify reports it"
            "post-tool", "append {at, tool, layer?, ok} to runs/<key>/usage.jsonl of the dispatched run of the calling subagent (several: each, ambiguous: true); when the output of Bash, Read, Grep, WebFetch or an MCP tool holds what looks like a secret, append secret_seen {tool, rule} to each open session and add a warning for the model (the output itself is already in the conversation)"
            "prompt-submit", "silent until _code_agent/ holds a session; then add the workspace card to the message; in the human's own session (no agent_id) and with no legacy engine run in progress, run the wrong-workspace check; in the human's own session, record their answer to an open gate when the message is exactly an option word or alias (approve: approve, approved, yes, ok, lgtm, так, схвалюю; reject: reject, rejected, no, ні, відхиляю; plus orchestration.gate_words), optionally with the gate id and session, and nothing else; any other message withdraws a pending answer; one line per open gate says what was recorded; first of all, a message that holds what looks like a secret is blocked (decision block, the rule named, not the value; a gate answer word is never a hit)"
            "exit codes", "0 allow (also on an internal error, printed as one line), 2 block; pre-edit blocks on an internal error only when a required tool check failed" ]
        Examples =
          [ "What Claude Code runs before an edit", "reins hook pre-edit"
            "Try a payload by hand", "reins hook pre-edit < payload.json"
            "Scan the staged changes like the git hook does", "reins hook git-pre-commit" ] }

      { Name = "workspace"
        Summary = "Wrong-workspace guard: print the workspace card, or confirm a pending wrong-workspace notice so edits and step next work again."
        Usage =
          [ "reins workspace card [--target DIR]"
            "reins workspace confirm [--reason TEXT] [--target DIR]" ]
        Options =
          [ "card", "repo name, root, remote, workspace id, packs and open sessions with their ticket ids (at most 600 characters; the prompt-submit hook adds it to every message)"
            "confirm", "human only: clear .agents/workspace.notice.json, remember its tokens, append workspace_confirmed to every open session's events.jsonl"
            "--reason TEXT", "confirm: why the message belongs here (recorded in the event)"
            targetOpt
            "exit codes", "0 done (also when no notice is pending), 1 bad arguments" ]
        Examples =
          [ "Show the card", "reins workspace card"
            "The message was meant for this project after all", "reins workspace confirm --reason \"task-12 is tracked upstream\"" ] }

      { Name = "secrets"
        Summary = "Human only: put the edited secret allowlist (.gitleaks.toml, .gitleaksignore, orchestration.secrets) into effect."
        Usage = [ "reins secrets accept [--target DIR]" ]
        Options =
          [ "accept", "human only (always blocked from the agent's Bash): copy .gitleaks.toml (and a file its [extend] path names), .gitleaksignore and the orchestration.secrets section into the per-user state; every check (hooks, step done, git pre-commit, verify) uses that copy, never the project files; prints what changed by name and count (never a value) and appends a line to accept.log; WARN when .gitleaks.toml lacks [extend] useDefault = true. apply/update take the first copy only when none exists"
            targetOpt
            "fingerprints", ".gitleaksignore lines are file:rule:line (the secret_remedy line names them); a 4-part commit:file:rule:line line does not match step done or commit scans"
            "exit codes", "0 accepted, 1 no pipeline.manifest.json or the copy could not be written" ]
        Examples =
          [ "After adding a false positive to .gitleaksignore", "reins secrets accept"
            "Another project", "reins secrets accept --target ~/src/shop-api" ] }

      { Name = "skills"
        Summary = "User skills and vendored upstream skills: add, bind, remove, list, outdated, update."
        Usage =
          [ "reins skills add <path> [--all-roles | --roles a,b] [--class run_only|user_command] [--target DIR]"
            "reins skills bind <skill> --roles a,b | --all-roles [--target DIR]"
            "reins skills remove <skill> [--delete-source] [--target DIR]"
            "reins skills list [--json] [--target DIR]"
            "reins skills outdated [--source ID] [--target DIR]"
            "reins skills update <source> [--accept COMMIT] [--target DIR]" ]
        Options =
          [ "add <path>", "check the skill folder (name, description, no clash with a catalog or vendored skill, size in est. tokens with a warning above 2000), copy it to .agents/custom/skills/<skill>/, store the binding in .agents/custom/skills.yml, then apply; the skill's own files are never edited"
            "--all-roles", "add, bind: every role, also agents added later (stored as *)"
            "--roles a,b", "add, bind: only the agents serving these roles get a copy (roles of the installed lanes)"
            "--class C", "add: run_only (default, needs a binding) | user_command (host skill directory only, no roles; on a claude host the skill needs disable-model-invocation: true)"
            "bind <skill>", "change the binding of a project skill, then apply"
            "remove <skill>", "drop the binding and the tool-owned copies; the source in .agents/custom/skills/ stays"
            "--delete-source", "remove: also delete the source folder"
            "list [--json]", "every skill with layer (catalog | vendored | project), class, roles (- for user_command) and location (host, or the agent folders holding copies)"
            "outdated", "list the newest upstream tag of each vendored source (reads the tags, nothing is downloaded) and write .agents/vendored.status.json for verify"
            "update <source>", "fetch the newest tag into a temp folder, print the diff of the listed files, change files, pin, commit and hashes only after you type yes, or with --accept <commit> when there is no terminal; then run reins update"
            "--accept COMMIT", "update: the commit the printed diff names; a different commit changes nothing (there is no --yes)"
            targetOpt
            "exit codes", "0 done, 1 refused (no terminal and no flags, name collision, missing name or description, unknown role, wrong --accept, declined update)" ]
        Examples =
          [ "Add your skill for two roles", "reins skills add ./my-skill --roles implement,test"
            "Add it for every role, also agents added later", "reins skills add ./my-skill --all-roles"
            "A host command (slash command), no roles", "reins skills add ./deploy-notes --class user_command"
            "Narrow the binding", "reins skills bind my-skill --roles test"
            "Unbind, keep the source", "reins skills remove my-skill"
            "See what is installed where", "reins skills list"
            "Check upstream for newer vendored skills", "reins skills outdated"
            "Review and take a newer upstream version", "reins skills update mattpocock-skills"
            "The same from a script (commit from the printed diff)", "reins skills update mattpocock-skills --accept <commit>" ] }

      { Name = "owner"
        Summary = "Feature owner: check the feature dossier (dossier.md) against the ids the tool reads from spec.md, tasks.md and memory (spec 017 FR-013, FR-014, FR-016, FR-024)."
        Usage =
          [ "reins owner check [--feature DIR] [--target DIR] [--write-hashes]"
            "reins owner accept-unknown <session> <id> --reason TEXT [--feature DIR] [--target DIR]"
            "reins owner approve-reason <session> <gate: spec|plan|tasks|final|prior-work> --reason TEXT [--target DIR]" ]
        Options =
          [ "--feature DIR", "feature directory (default: feature_directory of .specify/feature.json in the target)"
            targetOpt
            "--write-hashes", "first record the content hashes of spec.md, plan.md and tasks.md, and a short hash per id of spec.md and tasks.md, in the ## Sources section of dossier.md (the only thing this command writes), then check"
            "expected ids", "every FR-###, SC-###, acceptance scenario (AS-<story>.<n>) of spec.md, every T### of tasks.md when it exists, and every accepted, not superseded decision, preference and open_question memory entry of project scope or of this feature; each must be covered in the dossier (memory entries with their meaning in words) or listed there as unknown. Prior-work hits are not checked yet (a notice is printed)"
            "sections", "Request, Goal and scope and Coverage must be present and not empty (refused, section named)"
            "budget", "the dossier line limit is artifact_lines.dossier of the lane (default 200, ## Sources not counted); over it is flagged, not refused"
            "exit codes", "0 accepted (unknowns are counted, they do not fail), 1 ids or sections missing (named) or dossier stale (changed file and ids named), 2 bad arguments, no feature directory or spec.md"
            "accept-unknown", "HUMAN-ONLY (the pre-bash hook blocks it while an agent-step session is in progress): mark an open unknown of the dossier \"accepted as unknown\" with a reason, so the feature owner's handoff is no longer refused for it; stored in _code_agent/<session>/review/owner/accepted-unknown.json (Q-R12). Exit 1 when the id is not an open unknown or the reason is empty"
            "approve-reason", "HUMAN-ONLY (the pre-bash hook blocks it, under `reins` and `agentic-tool`, while an agent-step session is in progress): the human's reason to approve a gate against a recommendation (spec 017 FR-018, Q-R9; spec 018 FR-002, T012). The cases: a scenario of the latest owner assessment marked `not met` (gate spec, plan, tasks or final); an open blocker or major finding of the latest review round that the human has not rejected (gate final); earlier work judged duplicate or conflicts (gate prior-work). Writes _code_agent/<session>/review/owner/reasons/<gate>.json (bound to what it was given for: the assessment run, the round and finding ids, the prior work paths), one `decision` entry (origin human, after the secret scan) and one decision record of the 018 store. The gate then accepts `approve`; without the reason, or after the facts changed, `approve` is refused naming this command, and `reject` is never affected. Exit 1 when the reason is empty, the gate is unknown, nothing at the gate goes against a recommendation, or the memory rules refuse the entry"
            "assessments", "each accepted owner run keeps its own file `_code_agent/<session>/review/owner/<gate>/<run key>.json`, never overwritten; the gate card and the gate read the latest by acceptance time (Q-R12)" ]
        Examples =
          [ "Check the current feature", "reins owner check"
            "Record the hashes once the dossier is complete", "reins owner check --write-hashes"
            "Another feature", "reins owner check --feature specs/017-local-review"
            "Accept an unknown the human will not answer", "reins owner accept-unknown s1 AS-2.1 --reason \"out of scope for this release\""
            "Approve over a scenario the owner marked not met", "reins owner approve-reason s1 tasks --reason \"AS-2.1 is covered by the next release\"" ] }

      { Name = "review"
        Summary = "Local review (spec 017): build the review package of a session, print the reviewer card, store and read findings, give the human the must-verify summary and record the verdict. The tool never starts a host session."
        Usage =
          [ "reins review open <session> [--base REV] [--head REV] [--task T###] [--feature DIR] [--tests FILE]... [--minor-cap N] [--target DIR]"
            "reins review findings list <session> [--round N] [--json] [--target DIR]"
            "reins review findings show <session> <id> [--round N] [--target DIR]"
            "reins review findings add <session> --at FILE:LINE --severity S --claim TEXT --evidence TEXT --suggest TEXT [--round N] [--target DIR]"
            "reins review triage <session> list [--round N] [--target DIR]"
            "reins review triage <session> <finding|OR-id> accept | reject --reason TEXT | discuss --message TEXT [--author NAME] [--round N] [--target DIR]"
            "reins review submit <session> [--round N] [--lane short|fast|full] [--target DIR]"
            "reins review verdict <session> approved | changes_requested [--round N] [--target DIR]"
            "reins review verdict <session> --arv [--timeout SECONDS] [--round N] [--target DIR]"
            "reins review lessons import [--target DIR]" ]
        Options =
          [ "open", "writes the package (package.md, diff.patch) and the round state under _code_agent/<session>/review/round-<n>/, then prints the reviewer card for the human to paste into a new, separate chat. Parts: the base..head diff, the task, the evidence block and the map slice of the implement handoff, test results; a part that does not exist is stated as absent. The implementer's summary and brief are never put in it"
            "--base, --head", "revisions of the diff (default: merge base with main or master, and HEAD)"
            "--task T###", "task id (default: the task of the implement run); its line is read from tasks.md of the feature"
            "--tests FILE", "a file of test results to include (repeatable); results of closed test runs are included by path"
            "--minor-cap N", "cap on minor findings of the round (default 10); the next one is refused"
            "findings add", "stores one finding. Refused, with the reason named and nothing stored: no file:line, a line that is not in diff.patch, empty evidence, no claim or suggested change, an unknown severity (blocker | major | minor | question), or the minor cap reached"
            "findings list, show", "read the stored findings of the latest round (or --round N), with triage status, thread and `previously rejected` marks"
            "findings add (previously rejected)", "a finding with the same file and the same claim text (case and punctuation ignored; the line may differ) as a point rejected in the same feature is stored but marked `previously rejected` with that reason. No model judgement"
            "triage accept", "the finding returns to the lane as a fix task: with tracker `beads` and `br` installed, `br create` makes a task whose title and notes carry the finding id and the task id is stored; with tracker `none`, no `br`, or a failed call, the finding is listed as an open fix item (never an error)"
            "triage reject --reason", "the reason is required (exit 1 without it). The point becomes a 016 entry: type decision, state accepted, origin human, scope feature (scope_ref: the feature directory name; project scope when the session has no feature); body: the reason, then the location and the claim, the claim shortened with an ellipsis to fit 400 characters. A reason that alone breaks the body limit or holds a secret is refused and nothing is stored. The review package lists the rejected points of the feature"
            "triage list", "the findings of the latest round and the owner requests (`OR-<gate>-<n>`: the `wanted_changes` rows of the latest owner assessments; changes the feature owner wants, which are not diff findings) with their triage state and threads"
            "triage OR-id", "an owner request takes the same accept (a fix task through the same tracker path, or an open fix item), reject with a reason (a 016 decision entry) and discuss as a finding. Each accept and reject is also a decision record (kind `owner_request`) of the 018 store (`reins gates decisions`). A decision is kept in _code_agent/<session>/review/owner/requests.json and holds only for the row it was made for"
            "triage discuss --message", "appends a message with author (default human) and time to the thread of the finding; the finding stays open"
            "submit", "prints the review request for the human: a summary with a fixed `## Must verify` section. `[agent]` items come from the optional `outputs.must_verify[]` of the implement handoffs, `[tool]` items are computed (protected or sensitive files touched, changed source files with no changed test, points rejected earlier in the feature touched again). Lane short: at most 5 `[agent]` items, a sixth is refused (exit 1); lanes fast and full group the items per task and show the number of open AI-reviewer findings. With arv installed the summary is also the message of `arv submit -m` (argument list; `arv init` is never run, arv's hooks are never installed). Without arv it is the gate card text. The list never enters the reviewer package"
            "verdict", "records the human's verdict of a round (the latest, or --round N) in round-<n>/verdict.json: verdict, source (cli | arv), review id, arv review and round when present, head commit, time. Once per round: a second verdict is refused (exit 1). `approved | changes_requested` records source cli. `--arv` waits with `arv wait [--timeout S]` (exit 0 approved, 2 changes requested, 3 timeout: no file is written, the command exits 3) and reads the review id and round with `arv --format json show`. The lane's review gate (short, fast, full) passes only on an approved verdict file. The tool cannot tell a human from an agent (core/enforcement.yml, row review-verdict-by-human, partial)"
            "lessons import", "writes the approved arv lessons (arv 007) as 016 memory entries so the same point is not reviewed twice. Reads `arv --format json lesson list` (argument list; `lesson propose` is never called: the pipeline proposes and approves no lesson); when arv is absent or older than 007 it reads `.arv/lessons/*.md` directly and says so. Each lesson becomes one entry: type `decision` (`preference` if the lesson file has `type: preference`), scope `project` (`feature` with `scope_ref` if the file has those keys), origin human, state accepted, `source_ref: arv-lesson:<id>`, entry id `arv-<id>`. The body is the lesson text (whitespace folded to one line); it must pass the 016 limits (400 characters, two sentences) and the secret check, else the lesson is refused with the reason, nothing is written for it and the command exits 1 (never truncated). Idempotent: a lesson whose entry or `source_ref` exists is reported `already imported` and not written again, so a lesson edited later is not re-imported (edit the entry with `memory edit`). The summary then flags a changed file a lesson covers (`[tool]`), lists the lessons, and the reviewer package has a section 7 with them. The gate card and `review verdict --arv` list threads the human marked in arv as lessons to propose (`arv show` lessons table); the tool never proposes them"
            "re-review", "`review open` after a `changes_requested` verdict builds the package from the head recorded in that verdict, so its diff holds only the later commits (an explicit --base wins)"
            "triage", "HUMAN-ONLY (the pre-bash hook blocks it while an agent-step session is in progress; the tool itself cannot tell a human from an agent, so a host without hooks does not refuse it: core/enforcement.yml, row review-triage-human-only, partial). A finding is triaged once"
            targetOpt
            "isolation", "partial: the card names the package as the only input, but a separate chat can still read the repository (core/enforcement.yml)"
            "exit codes", "0 done, 1 refused or not found, 2 bad arguments, 3 review verdict --arv timed out" ]
        Examples =
          [ "Build the package and get the card", "reins review open s-2026-12-16"
            "Give the human the must-verify summary", "reins review submit s-2026-12-16"
            "Record the verdict without arv", "reins review verdict s-2026-12-16 approved"
            "Record the verdict from arv", "reins review verdict s-2026-12-16 --arv --timeout 600"
            "Include test output", "reins review open s-2026-12-16 --tests build/test.log"
            "Write a finding (the reviewer)", "reins review findings add s-2026-12-16 --at src/a.fs:12 --severity major --claim \"null is not handled\" --evidence \"line 12 dereferences x; the diff adds no check\" --suggest \"match on x\""
            "List findings", "reins review findings list s-2026-12-16" ] }

      { Name = "prior-work"
        Summary = "Prior-work gate (spec 016 FR-019): the human's answer when the requirements handoff judges the request a duplicate of earlier work, or in conflict with it. Human-only."
        Usage = [ "reins prior-work answer <session> stop | extend | proceed [--target DIR]" ]
        Options =
          [ "answer", "writes `_code_agent/<session>/prior-work/answer.json` (answer, source cli, the decision entry, the earlier work cited, time) and one `decision` entry (origin human, scope feature or project, with a `cites` field naming the earlier work). The `prior-work` gate of the lane (short, fast, full; spike and micro have none) reads that file: approve passes on `extend` or `proceed`; `stop`, or no answer, refuses approve (the human replies reject to end the lane). The gate's own attestation (the human's reply in the chat) is unchanged. A later answer replaces the file and adds another entry"
            "when the gate opens", "only when `outputs.prior_work[]` of the requirements handoff holds a `duplicate` or `conflicts` verdict (and `prior_work_stop` is true). Every hit shown in the brief needs one item {path, verdict: duplicate | extends | conflicts | unrelated, reason: one line}; `step done` refuses an omitted hit, a bad verdict, an empty reason, and a stopping handoff that wrote a spec.md. After the answer the requirements step runs again and writes the spec"
            "candidates", "`reins runs <session> --report` shows, per prior-work check, the hits shown and the candidates each provider returned (full-text today; `semantic` is reported as not configured) and the tier of the requirements run (strong)"
            "human-only", "the pre-bash hook blocks this command from an agent's Bash (core/enforcement.yml, row prior-work-answer-by-human)"
            targetOpt
            "exit codes", "0 recorded, 1 refused (nothing written), 2 bad arguments" ]
        Examples =
          [ "Proceed anyway", "reins prior-work answer s-2026-12-17 proceed"
            "Stop the lane", "reins prior-work answer s-2026-12-17 stop" ] }

      { Name = "gates"
        Summary = "Gate learning, stage 1 (spec 018 FR-001..FR-005): read the decision records the tool writes for every human gate answer, on every lane."
        Usage = [ "reins gates decisions [--gate ID|KIND] [--since DATE] [--json] [--target DIR]" ]
        Options =
          [ "decisions", "lists the decision records, newest last, with counts per gate. `--gate` takes a gate id (`review-spec`) or a gate kind (`spec`, `plan`, `tasks`, `review`, `prior_work`, `final`, `setup`, `other`); `--since` keeps records at or after a date (`2026-12-18` or an ISO time, UTC); `--json` prints counts and every record"
            "what is recorded", "one record file per human answer: the gate verdict at `step done` (the human's reply in the chat, source `chat`, or `step done --verdict`, source `cli`; the attestation status is kept), `prior-work answer`, `owner approve-reason` (also for an open blocker or major finding and for prior work judged duplicate or conflicts) and the triage of an owner request (kind `owner_request`). A gate that never got a verdict is a `gate_abandoned` record whose answer says how it ended (`closed_unanswered`, `closed_answer_not_passed`, `engine_aborted_unanswered`, `engine_aborted_answer_not_passed`): the run was closed by `step close` or aborted by the engine with the gate open; it is not an approval or a rejection. Each holds the gate id and kind, lane, run key, session, feature, task, references and SHA-256 hashes of what the human saw (never a copy), the recommendations of the owner, the reviewer and the prior-work check at that moment, the answer, the reason and the time"
            "where", "the git common directory of the project (`.git/agentic/gate-decisions/records/` of the main checkout), shared by every worktree and kept when a worktree is removed; never committed. A project that is not a git repository uses `.agents/gate-decisions/records/`. A record is created once and never edited; a corrected prior-work answer or reason is a new record naming the one it supersedes"
            "reason", "the reason passes the secret scan before it is written: a hit is replaced by `[redacted:<rule>]` (`reason_redacted` true), and a reason that still has a hit is dropped"
            "report", "`reins runs <session> --report` adds a `## Gate decisions` section with the counts per gate of the session"
            targetOpt
            "exit codes", "0 listed, 2 bad arguments" ]
        Examples =
          [ "Everything", "reins gates decisions"
            "One gate kind since a date, as JSON", "reins gates decisions --gate final --since 2026-12-18 --json" ] }

      { Name = "setup"
        Summary = "Setup agent support (spec 008): what the `/pipeline-setup` skill needs from the tool: detect, prerequisites, pack evidence, doctor, decisions and a summary that survives a failure. It installs, updates and edits nothing."
        Usage =
          [ "reins setup detect [--folders a,b] [--json] [--target DIR]"
            "reins setup record --step S --answer A [--reason R] [--saw PATH] [--recommended T] [--target DIR]"
            "reins setup summary [--step NAME=STATUS[:NEXT]]... [--write] [--target DIR]"
            "reins setup prereq [--json] [--target DIR]"
            "reins setup packs [--json] [--target DIR]"
            "reins setup doctor [--json] [--folders a,b] [--target DIR]"
            "reins setup style [--json] [--target DIR]"
            "reins setup style --collect FILE [--target DIR]"
            "reins setup style --write [--overwrite] [--create-index] [--target DIR]" ]
        Options =
          [ "detect", "read-only report: hosts in use (and those outside v1: claude and copilot are covered, cursor is not), whether an install exists and its catalog version against the tool's, whether a lane session is in progress (then `install` and `update` are shown, never run), the folders the agent proposes (`.claude/skills`, `.github/skills`, `.agents/custom`, `.agents/custom/migrated`), and, for the folders passed with `--folders`, every old skill with name, description (shortened, secret-scanned), est. tokens, whether a catalog skill has the same name, and its state (`new`, `kept_as_own`, `decided`). Catalog copies and links are not old skills. Only folders inside the project are read: an absolute path, `..`, `~` or a link that leads out is refused; a user-level folder is never read"
            "--json", "the same as one JSON object (hosts, install, lane_session, install_step, proposed_folders, scanned_folders, refused_folders, old_skills, old_skills_to_decide)"
            "record", "one human decision of the setup into the gate decision store (spec 018, `reins gates decisions`): gate `setup-<step>`, gate kind `setup`, source `chat`, attestation `unattested` (the human answered in the chat; no hook attests it). Steps: folders, prereq, install, update, packs, tools, memory-reindex, code-map, semantic-build (yes | no | skip-existing | done), chat-import, chat-import-collect, chat-accept, chat-summary, chat-summary-index, style, style-collect, style-write, style-overwrite, style-index (answers yes | no), semantic (the semantic provider the human chose: none | codesearch | mcp-codebase-search) and old-skill-<name> (answers keep | catalog | skip). `--saw` names a project file the human was shown (its hash is stored, never its text), `--recommended` is the one-line recommendation of the agent; the reason passes the secret scan. A new answer to the same step names the earlier record it supersedes"
            "summary", "prints one line per step (detect, prereq, install, packs, tools, old-skills, chat-import, chat-summary, memory-reindex, code-map, semantic, code-style, verify) as ok, fail, skip or not-available-yet; `--step NAME=STATUS[:NEXT]` reports a step, a `fail` needs the next command; a step nobody reported shows as skip. Exit 1 when a step failed. `--write` also stores the summary in `.agents/setup-summary.md` and `.agents/setup-state.json` and merges it over the earlier run: a step the run does not report keeps its earlier status (shown as `earlier run`), so a rerun continues from the failed step"
            "prereq", "read-only: every tool of `core/tools.yml` (git, pwsh, Spec Kit `specify`, uv, the tracker, gitleaks, host CLI, code-search tools; packs and the project may add) checked for this OS. A missing required tool is NEEDS ATTENTION with the install line of this OS from tools.yml, an optional one is info. The lines are for the human to run; nothing is installed. Exit 1 when a required tool is missing"
            "packs", "read-only evidence for the pack step (FR-002): every catalog pack whose `signals` match, with the files (up to three per signal, depth 4, tool and build folders skipped) or the `PROJECT.md` phrases that matched, the same for its optional features, the manifest status and the packs of the current recommendation. It decides nothing and writes nothing; the recommendation is written by `reins recommend` through `/pipeline-adapt` after the human's confirmation"
            "doctor", "read-only check of a set-up project (FR-004): install against the tool's catalog version, tools, adapted or not (recommendation and manifest status), undecided old skills (with `--folders`), memory index, code map, semantic index (its build is the human's) and failures left by the last setup run. Only steps that need attention are listed, each with its exact command; `--json` lists every step with `state` ok, attention or info. Exit 0 when nothing needs attention, 1 otherwise. It does not run `verify`"
            "style", "the code-style step (spec 008 FR-021, FR-022), no model call: with no option it collects facts (languages by file extension, paths of .editorconfig and formatter or linter configs, naming and layout samples from the built code map or a plain scan, capped: 40 configs, 30 files, 60 symbols; paths and names only), writes them to the per-user state and prints a card for one cheap subagent. `--collect FILE` validates the draft (8000 bytes, 120 lines, the sections Languages, Naming, Layout, Formatting and Open questions, a `[source: ...]` on every rule that names a config path of the facts, `samples` or `languages`, no code block, no secret) and shows it; it writes nothing to the project. `--write` writes .agents/instructions/code-style.md and links it from INDEX.md (`--create-index` creates it); an existing file that differs is shown as a diff and kept unless `--overwrite`"
            targetOpt
            "exit codes", "0 done, 1 a failed step (summary), a refused record or a refused draft or write (style), 2 bad arguments" ]
        Examples =
          [ "What is there, before anything changes", "reins setup detect --json"
            "Look for old skills in the folders the human confirmed", "reins setup detect --folders .claude/skills,.agents/custom/migrated"
            "Record the answer for one old skill", "reins setup record --step old-skill-my-notes --answer keep --saw .claude/skills/my-notes/SKILL.md"
            "Prerequisites before install, with this OS's install lines", "reins setup prereq"
            "Evidence for the stack packs", "reins setup packs --json"
            "Check a project that is already set up", "reins setup doctor --json"
            "End of the setup, kept for the rerun", "reins setup summary --write --step detect=ok --step install=ok --step tools=fail:pwsh .agents/skills/gitleaks-install/scripts/install.ps1" ] }

      { Name = "map"
        Summary = "The code map (spec 014 FR-057, FR-060, increment E1): a commit-stamped index of symbols, callers and dependents built by codebase-memory-mcp, from which `step next` cuts a slice for implement cards. The map is never committed and never loaded whole."
        Usage = [ "reins map build [--target DIR]"; "reins map status [--target DIR]" ]
        Options =
          [ "build", "removes the old map and indexes the project again (a clean build; it takes seconds on a project of this size), then writes the stamp: the commit (HEAD of this checkout or worktree), the provider version, the time. The map is stored in the per-user state (`<state>/runs/maps/<hash of the project path>/`), one per worktree, never in the project; `code_intel.map.path` may name another folder, which must be empty or hold an earlier map"
            "status", "prints the provider and its version, the store, the map commit, HEAD and `stale` when they differ (or the provider version is not the pinned one). Exit 0 in every case"
            "provider", "`code_intel.map.provider` in pipeline.manifest.json: `codebase-memory-mcp` or `none`; `version` is the pinned release (an installed binary of another version is not used); `rebuild`: `on_head_change` (step next rebuilds a stale map before cutting a slice) or `manual` (a stale map is used and labelled `stale`); `slice_budget_tokens`; `edges` (CALLS and USAGE); `fallback`: `rg-words` or `none`. The tool is called only as `codebase-memory-mcp cli <tool>`, never as an MCP server and never with its install verb"
            "no provider", "with provider `none`, no binary on PATH, or another version: both verbs print why and exit 0; implement cards then get the fallback slice (`provider: fallback`: file list by word search, no callers)"
            targetOpt
            "exit codes", "0 done or nothing to do, 1 the build failed, 2 bad arguments" ]
        Examples =
          [ "Build the map", "reins map build"
            "Is it stale?", "reins map status" ] }

      { Name = "semantic"
        Summary = "The optional semantic layer (spec 014 plan item 2, spec 016 T024): the human picks one provider, `step next` then adds its candidates to the implement brief's \"Possible existing code\" and to the prior-work candidates as leads labelled `[semantic]`. Default: none. A semantic hit is never evidence."
        Usage = [ "reins semantic use none|codesearch|mcp-codebase-search [--target DIR]"; "reins semantic build [--print [--os windows|macos|linux] [--json]] [--target DIR]"; "reins semantic status [--json] [--target DIR]"; "reins semantic coverage [--target DIR]"; "reins semantic search <query> [--limit N] [--json] [--target DIR]" ]
        Options =
          [ "use", "the human's choice: sets `code_intel.semantic.provider` in pipeline.manifest.json (`none` is the default). `codesearch`: a local Rust binary (flupkede/codesearch), offline, vector plus full-text; `mcp-codebase-search`: an npm package (@teknologika/mcp-codebase-search), offline. Both run with their default embedding model; nothing here selects a model"
            "build", "`build --print` prints the exact provider command for the human to run in their own terminal (the current OS, or `--os windows|macos|linux`; `--json` for a machine-readable form) with the project path shown with `/`, and runs no build (for mcp-codebase-search it reads the provider's codebase list to reuse the name of an index that already exists and add `--rescan`). The manual way is the normal one for a large project: it has no time limit there, while `build` without `--print` is for direct use in a terminal. `build` indexes the project with the chosen provider; the run has NO time limit (owner, 2026-12-22): it runs until the provider exits, says on stderr that it is running (and again every minute) and stops on Ctrl+C, in which case nothing is recorded; the retired manifest key `code_intel.semantic.build_timeout_minutes` is ignored with a one-line warning (codesearch: `codesearch -q index .`, the index is `.codesearch.db/` in the project and is added to .gitignore; mcp-codebase-search: `mcp-codebase-ingest --path <project> --name <name>`, the index is in the provider's own folder under the user's home) and writes the stamp in the per-user state: commit, provider, version, model when the provider reports it, time. With no provider, an absent binary or provider `none` it says so and exits 0"
            "status", "read-only detection of an index that exists, built by reins or outside it, through the provider's own read calls (codesearch: `.codesearch.db/metadata.json` and `codesearch -q stats`; mcp-codebase-search: `list_codebases` over stdio, matched to the project by path, then by name). State: `fresh`, `stale`, `exists, freshness unknown` or `absent`, with the basis said (the reins stamp commit against HEAD, or the provider's timestamp against the last change to tracked files: the HEAD commit time or an edited tracked file). `--json` gives `state` (fresh | stale | exists-unknown | absent | off | unavailable), `basis`, `setup_action` (skip-existing | manual-build) and `next`. It never builds; its only write is the reins stamp (and the `.gitignore` line of codesearch) when an index built outside reins is fresh by the provider's timestamp, so the leads work. A stale, absent or unknown index gives no leads (the brief and `runs --report` say so)"
            "coverage", "shown BEFORE the choice: the project's languages (file counts) and, per provider, the ones it does not index (codesearch: F# is not indexed; mcp-codebase-search: only TypeScript, JavaScript, Python, Go, Java, C# among the known ids) or has not been verified for. `setup record --step semantic` stores the warning for the chosen provider with the answer; `status` and `use` print it too"
            "search", "prints `[semantic] path:line` leads for the query (default 10, `--limit` 1 to 50; `--json` for a machine-readable answer). Leads only: confirm each with an exact file:line before citing it. The search needs an index built by `build`; it never builds one"
            "guard", "the provider is run only through a fixed argument list: `codesearch --version | -q index . | -q stats | -q search --json ...`, `mcp-codebase-ingest --path P --name N [--rescan]`, and the `mcp-codebase-search` stdio server for `search_codebases` and `list_codebases` only. Never `setup`, `serve`, `mcp`, `clear`, `hooks`, `cache`, `groups`, `remote`, `--model`, `--store`, an install or a config edit"
            "evidence", "`step done` refuses an evidence block that rests on a semantic hit alone: `blast_radius.found_by: semantic`, or a citation with `source: semantic` and no `confirmed_by` (map | query | structural | exact). Every citation still has to pass the file:line checks"
            targetOpt
            "exit codes", "0 done or nothing to do, 1 the build or the search failed, 2 bad arguments" ]
        Examples =
          [ "Choose a provider", "reins semantic use codesearch"
            "Build the index", "reins semantic build"
            "Search", "reins semantic search \"where do we parse the manifest\" --limit 5" ] }

      { Name = "memory"
        Summary = "Session memory: entries (add, list, show, edit, delete, reindex), review of proposals, and import from existing chats (dry run, extraction card, collect)."
        Usage =
          [ "reins memory add --type T --body TEXT [--scope S] [--scope-ref R] [--state S] [--origin O] [--author A] [--supersedes ID] [--session X] [--run X] [--commit X] [--target DIR]"
            "reins memory add --session-handoff --session ID [--file PATH] [--commit SHA] [--cap N] [--target DIR]"
            "reins memory list [--scope S] [--type T] [--state S] [--target DIR]"
            "reins memory show <id> [--target DIR]"
            "reins memory delete <id> [--force] [--target DIR]"
            "reins memory edit <id> [--body TEXT] [--type T] [--scope S] [--scope-ref R] [--state S] [...]"
            "reins memory reindex [--target DIR]"
            "reins memory summary [--json] [--write] [--create-index] [--target DIR]"
            "reins memory proposals [--target DIR]"
            "reins memory accept|reject <id>... | --all [--target DIR]"
            "reins memory import --dry-run [--host claude|copilot] [--target DIR]"
            "reins memory import [--host claude|copilot] [--limit N] [--target DIR]"
            "reins memory import --collect BATCH [--file PATH] [--target DIR]" ]
        Options =
          [ "entries", "one file per entry in .agents/memory/entries/<id>.md (front matter + body); the tool keeps .agents/memory git-ignored. type: decision | fact | dead_end | preference | open_question; scope: project | feature | session (feature and session need --scope-ref); state: accepted | proposed | rejected; origin: handoff | human | chat_import"
            "summary", "a mechanical summary (no model) of the accepted, not superseded entries: decisions, preferences, dead ends and open questions with counts, newest first (40 per group), each with its entry id and date (the chat reference is not in the file: `reins memory show <id>`). `--json` prints it as JSON. `--write` regenerates .agents/instructions/chat-summary.md (marker line first; a file of that name without the marker is refused, never merged) and links it from .agents/instructions/INDEX.md, which `project-instructions` loads for every role; INDEX.md is created only with `--create-index`. A secret in the text refuses the write"
            "secrets", "an add or edit whose fields or body match a secret rule is refused; the rule id is named, the text is never shown"
            "body", "one or two sentences, at most 400 characters; a sentence ends at . ! or ? followed by a space and a capital letter or digit, so dots in paths, file names and versions do not count"
            "location", "in a linked git worktree the memory is the main checkout's .agents/memory/, shared by all worktrees of the project; otherwise <target>/.agents/memory/. apply and update add .agents/memory/ to .gitignore"
            "delete", "an entry that another entry names in its supersedes is refused (the message names the other entry); --force deletes it and removes that reference. Deleting the superseding entry is allowed and clears the superseded mark"
            "--session-handoff", "the orchestrator writes typed entries at checkpoint and at session end from a JSON file ({\"memory\": [{type, body, scope, scope_ref?}]} or a bare array); each item is validated like memory add, one invalid item refuses the file and nothing is written; entries are origin handoff, author agent, state accepted; the same item twice is one entry; at most 10 per session (--cap N), the rest is dropped and counted; --file defaults to _code_agent/ID/session-handoff.json, and a valid file there is also indexed once as source session_handoff; checkpoint done calls this itself when that file exists"
            "run handoff", "a run handoff may carry an optional memory[] with the same items; step done validates every item (an invalid one refuses the handoff and names it) and writes the entries only when it accepts, keyed by run key and item index so a retry never duplicates; the cap per session is memory.session_cap in pipeline.manifest.json (default 10), extra items are dropped and counted in the step done output; an accepted run handoff is also indexed once as source run_handoff (tokens, path and hash; a refused one is not), and memory reindex rebuilds these records from the files on disk"
            "--topic KEY, --conflicts-with REF", "explicit links for recall: a topic key shared with a different decision, or the entry id, document path or path#heading this entry disagrees with (comma separated)"
            "--supersedes ID", "keeps the old entry and marks it superseded_by; superseded entries are not recalled"
            "proposals, accept, reject", "entries from chats are written `proposed` and recall never returns them. `proposals` lists them with provenance, `supersedes` and `CONFLICTING with ...` marks; `accept` or `reject` take ids or --all. A rejected entry stays on disk as `rejected`, and a later import never proposes it again. `memory edit <id>` changes a proposal's text. Who may call accept, reject, edit and delete is spec 016 Q-P2 (open): no caller check exists"
            "import (real run)", "reads the transcripts of this project through the adapters (read-only), takes the turns after each chat's cursor, newest chats first, up to the cap (default 20 chats or ~40000 estimated tokens; manifest memory.import.max_chats and memory.import.max_tokens; --limit N changes the chats; the next run continues where this one stopped), removes secret spans, writes a redacted input file in the per-user state (never in the project) and prints an EXTRACTION CARD. The orchestrator dispatches the card as ONE subagent on a cheap model with two tools (read the input file, write the output file); no model is called by this command and nothing runs in the background"
            "import --collect BATCH", "validates the subagent's output (JSON: {batch, entries: [{type decision|preference|dead_end|open_question, body, host, chat, turn, topic?, conflicts_with?}]}) into `proposed` entries: a cited turn must be in the batch, a decision or preference needs a human turn (else it becomes open_question), the body rules and the secret scan apply again, at most memory.import.per_chat_cap (default memory.session_cap, 10) per chat, duplicates of entries in any state are skipped, and a later decision with the same topic key supersedes the earlier one. Then the cursors move. --file reads the output from another path"
            "import metrics", "counts only (never chat text) go to .agents/memory/import/events.jsonl; `runs <session> --report` shows ## Chat import: transcripts and turns per host, records skipped, entries proposed, accepted, rejected and waiting, secret spans removed (summed over runs)"
            "offer", "install and update print one line when the project has no memory entry and transcripts of it exist; nothing is read or written until you run memory import"
            "import --dry-run", "list the chat transcripts of this project per host with human and agent turn counts, skipped records and format mismatches, then a total; no model is called and no host file is changed. Without --dry-run: exit 1 (not implemented yet)"
            "--host H", "claude (~/.claude/projects) | copilot (Copilot CLI ~/.copilot/session-state and VS Code chat sessions); default: both"
            targetOpt
            "match", "a transcript belongs to the project when its recorded cwd (Claude also a relocated path) or git root is the project or inside it (worktrees count); others are skipped and counted"
            "exit codes", "0 listed, 1 bad arguments, unknown --host, or no --dry-run" ]
        Examples =
          [ "What would be imported", "reins memory import --dry-run"
            "Only Copilot chats of another project", "reins memory import --dry-run --host copilot --target ~/src/shop-api" ] }

      { Name = "recall"
        Summary = "Full-text recall over the memory entries and the documents (spec, plan, tasks, glossary, ADR) of this project (spec 016); no model is called."
        Usage = [ "reins recall <query> | --before-ask <question> [--question-id KEY] [--source S] [--scope project|feature|session] [--type T] [--limit N] [--all] [--feature REF] [--session REF] [--all-scopes] [--target DIR]" ]
        Options =
          [ "--source S", "only hits of that source: spec | plan | tasks | glossary | adr | run_handoff | session_handoff | entry (the two handoff sources are defined but not indexed yet)"
            "--scope, --type", "only entries of that scope or type (type: decision | fact | dead_end | preference | open_question); a document has neither, so these drop document hits"
            "documents", "specs/*/spec.md, plan.md, tasks.md, the root GLOSSARY.md (skipped when absent) and docs/adr/*.md, split by heading; always eligible. The index keeps the tokens, path, heading and hash of a section, never its text: the text shown is read from the file; a section is re-indexed only when its hash changed"
            "ties", "equal scores order by authority: spec, plan, ADR, glossary, then tasks, then entries, then handoffs"
            "check", "an entry with --commit shows `check: files` when a file its body cites (a path like src/Foo.fs) differs between that commit and the working tree; read-only git, never in a directory that is not a git repository"
            "--limit N", "number of hits (default 5)"
            "--before-ask Q", "Q is the question about to be put to the human (it is also the query); needs --session REF; appends `recall_asked` to that session's events.jsonl with a hash of Q (never the text), the question id, hit (any result) or miss, the entry ids and the `check` ones. Q-P13: a question is repeated (`repeat: true`, and a line is printed) when a `recall_asked` event with the same question id already is in that journal or an entry with that id exists; the id is --question-id KEY, else the hash of Q. A rephrased question is not detected"
            "--question-id KEY", "the exact id of the question for the repeat rule (default: the hash of the question)"
            "conflicts", "Q-P8: only explicit links. An entry that names another entry in `supersedes` or `conflicts_with` (an entry id, a document path or path#heading), or two entries with the same `topic` and different bodies, disagree; the lower source in the order spec, plan, ADR, glossary > tasks > entries > handoffs is marked `CONFLICTING with ...`, kept in the result and ranked below the one it disagrees with. Between two entries the older loses. No model and no guessing"
            "scope rules", "project entries are always eligible; a feature entry only when its scope_ref is the current feature (--feature, else the last segment of feature_directory in <target>/.specify/feature.json); a session entry only when --session is given and equals its scope_ref"
            "--feature REF, --session REF", "the current feature and session for the scope rules above"
            "--all-scopes", "skip the scope rules and return entries of every scope (for a human who wants everything)"
            "--all", "also return proposed, rejected and superseded entries (default: accepted, not superseded)"
            targetOpt
            "output", "per hit, first line starts with [source]. Entry: [entry] id, type, scope, state, provenance, body. Document: [spec] path § heading, then the first words of the section"
            "index", "derived under .agents/memory/index; rebuilt on its own when missing or older than the entries" ]
        Examples = [ "Before asking the human", "reins recall \"which database\" --type decision" ] }

      { Name = "toon"
        Summary = "Encode JSON as TOON (compact, token-efficient) for agent context."
        Usage = [ "reins toon encode [--file PATH | --stdin] [--stats]" ]
        Options = [ "--file PATH | --stdin", "input JSON"; "--stats", "print size savings" ]
        Examples =
          [ "Encode a file", "reins toon encode --file pipeline.manifest.json"
            "Pipe and show savings", "az boards query --wiql \"...\" -o json | reins toon encode --stdin --stats" ] }

      { Name = "version"
        Summary = "Print the catalog version of the installed tool."
        Usage = [ "reins version" ]
        Options = []
        Examples = [ "Compare with the repo's catalog_version", "reins version" ] } ]

let tryFind (name: string) =
    commands |> List.tryFind (fun c -> c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))

let printCommand (c: CommandHelp) =
    printfn "reins %s — %s" c.Name c.Summary
    printfn ""
    printfn "Usage:"
    for u in c.Usage do printfn "  %s" u
    if not c.Options.IsEmpty then
        printfn ""
        printfn "Options:"
        let width = c.Options |> List.map (fst >> String.length) |> List.max
        for (o, d) in c.Options do
            let d = if d.Contains(laneIdsToken) then d.Replace(laneIdsToken, laneIdsText ()) else d
            printfn "  %s  %s" (o.PadRight(width)) d
    printfn ""
    printfn "Examples:"
    for (title, cmd) in c.Examples do
        printfn "  # %s" title
        printfn "  %s" cmd
        printfn ""

/// End-to-end recipes (`reins examples`).
let printScenarios () =
    let scenario (title: string) (lines: string list) =
        printfn "== %s" title
        for l in lines do printfn "  %s" l
        printfn ""
    printfn "reins examples — common workflows"
    printfn ""
    scenario
        "New repo, Cursor + Claude Code"
        [ "cd ~/src/shop-api"
          "reins install --host cursor,claude"
          "# in the IDE agent:  /pipeline-adapt mode=init"
          "reins verify" ]
    scenario
        "Adapt without the agent (scripted)"
        [ "reins recommend --list"
          "reins recommend --packs dotnet-minimal,postgres-ef --hosts cursor,claude --confidence high"
          "reins update" ]
    scenario
        "Tool upgraded — refresh a repo, keep all settings"
        [ "cd ~/src/ai-dev-pipeline && pwsh ./scripts/install-local.ps1"
          "cd ~/src/shop-api && reins update"
          "ls .agents/.backup/   # snapshots of manifest + IDE/MCP settings" ]
    scenario
        "Add an IDE later"
        [ "reins update --host cursor,claude,windsurf" ]
    scenario
        "Change code search backend"
        [ "reins update --code-search codesearch      # or: serena | mcp-codebase-search | none" ]
    scenario
        "Stack changed (new pack)"
        [ "# in the IDE agent:  /pipeline-adapt mode=update packs=dotnet-minimal,helm-k8s" ]
    scenario
        "Many repos at once"
        [ "reins dashboard --smoke"
          "for d in ~/src/*/; do [ -f \"$d/pipeline.manifest.json\" ] && reins update --target \"$d\"; done" ]
    printfn "Per-command options and examples: reins help <command>   (or: reins <command> --help)"
    printfn "Docs: docs/reference/cli.md"
