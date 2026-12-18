module Agentic.Tool.Hooks

// Host hook entry points (spec 014 FR-069, FR-073; T046): `agentic-tool hook <event>`.
//
// Claude Code runs `agentic-tool hook <event>` with the hook JSON on stdin (fields checked against
// https://code.claude.com/docs/en/hooks, 2026-11-23): common `session_id`, `cwd`, `hook_event_name`;
// PreToolUse/PostToolUse `tool_name`, `tool_input` (`file_path` is absolute for Write/Edit), PostToolUse
// `tool_response` (the error text as a string for a failed call); UserPromptSubmit `prompt`; SessionStart
// `source`. Inside a subagent the tool events carry `agent_id` and `agent_type`; the main conversation
// has no `agent_id`. Exit 2 with the reason on stderr blocks PreToolUse and UserPromptSubmit; plain
// stdout of SessionStart and UserPromptSubmit is added as context (cap 10,000 characters).
//
// The decisions are pure functions below; the IO part reads stdin, finds the project from the payload
// `cwd` (walk up to pipeline.manifest.json) and is time-boxed. A hook never throws: an internal error
// prints one line and exits 0, except `pre-edit`, which then blocks only when a `required` tool check
// failed (FR-069 "fail closed for required checks").

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks
open Agentic.Tool.RunState

// ---------------------------------------------------------------------------
// Payload (pure)
// ---------------------------------------------------------------------------

type Payload =
    { Event: string option
      SessionId: string option
      Cwd: string option
      ToolName: string option
      /// `tool_input.file_path` (Write, Edit, MultiEdit) or `tool_input.notebook_path` (NotebookEdit).
      FilePath: string option
      /// `tool_input.command` (Bash).
      Command: string option
      AgentId: string option
      AgentType: string option
      Prompt: string option
      Source: string option
      /// From `tool_response`: a string is the error text of a failed call (docs); an object is a result.
      ToolOk: bool option
      /// Spec 019: the new text an edit tool writes (Write `content`, Edit `new_string`, MultiEdit `edits[].new_string`,
      /// NotebookEdit `new_source`).
      Contents: string list
      /// Spec 019: Edit/MultiEdit replacements (old, new, replace_all), to compute the file after the edit.
      Edits: (string * string * bool) list
      /// Spec 019: Grep/Glob `tool_input.path`.
      SearchPath: string option
      /// Spec 019: Grep `tool_input.glob`.
      Glob: string option
      /// Spec 019: every string inside `tool_response`, joined by line breaks (capped).
      ResponseText: string option }

let emptyPayload =
    { Event = None; SessionId = None; Cwd = None; ToolName = None; FilePath = None; Command = None
      AgentId = None; AgentType = None; Prompt = None; Source = None; ToolOk = None
      Contents = []; Edits = []; SearchPath = None; Glob = None; ResponseText = None }

/// Cap of the tool output text the post-tool hook scans.
let responseCap = 4 * 1024 * 1024

let private responseText (n: JsonNode | null) : string option =
    let sb = Text.StringBuilder()
    let rec walk (x: JsonNode | null) =
        if sb.Length < responseCap then
            match x with
            | :? JsonValue as v ->
                match v.TryGetValue<string>() with
                | true, s when not (isNull s) -> sb.Append(s).Append('\n') |> ignore
                | _ -> ()
            | :? JsonObject as o -> for KeyValue(_, c) in o do walk c
            | :? JsonArray as a -> for c in a do walk c
            | _ -> ()
    walk n
    if sb.Length = 0 then None else Some(sb.ToString())

let private str (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s ->
            match s with
            | null -> None
            | s when s.Trim() <> "" -> Some s
            | _ -> None
        | _ -> None
    | _ -> None

/// Parse the hook JSON. Unparsable or non-object input gives `emptyPayload` (never throws).
let parsePayload (text: string) : Payload =
    try
        match JsonNode.Parse(text) with
        | :? JsonObject as o ->
            let input = match o["tool_input"] with :? JsonObject as i -> Some i | _ -> None
            let fromInput name = input |> Option.bind (fun i -> str i name)
            let ok =
                match o["tool_response"] with
                | null -> None
                | :? JsonObject as r ->
                    match r["success"], r["is_error"] with
                    | (:? JsonValue as s), _ when s.GetValueKind() = JsonValueKind.False -> Some false
                    | _, (:? JsonValue as e) when e.GetValueKind() = JsonValueKind.True -> Some false
                    | _ -> Some true
                | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> Some false
                | _ -> Some true
            // Raw text (not trimmed or dropped when blank) of a tool_input field.
            let raw (i: JsonObject) (name: string) =
                match i[name] with
                | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> Some s | _ -> None)
                | _ -> None
            let boolOf (i: JsonObject) (name: string) =
                match i[name] with
                | :? JsonValue as v when v.GetValueKind() = JsonValueKind.True -> true
                | _ -> false
            let edits =
                match input with
                | Some i ->
                    let one = match raw i "old_string", raw i "new_string" with | Some a, Some b -> [ a, b, boolOf i "replace_all" ] | _ -> []
                    let many =
                        match i["edits"] with
                        | :? JsonArray as arr ->
                            [ for e in arr do
                                  match e with
                                  | :? JsonObject as eo ->
                                      match raw eo "old_string", raw eo "new_string" with
                                      | Some a, Some b -> yield a, b, boolOf eo "replace_all"
                                      | _ -> ()
                                  | _ -> () ]
                        | _ -> []
                    one @ many
                | None -> []
            let contents =
                match input with
                | Some i -> ([ raw i "content"; raw i "new_source" ] |> List.choose id) @ (edits |> List.map (fun (_, n, _) -> n))
                | None -> []
            { Event = str o "hook_event_name"
              SessionId = str o "session_id"
              Cwd = str o "cwd"
              ToolName = str o "tool_name"
              FilePath = fromInput "file_path" |> Option.orElse (fromInput "notebook_path")
              Command = fromInput "command"
              AgentId = str o "agent_id"
              AgentType = str o "agent_type"
              Prompt = str o "prompt"
              Source = str o "source"
              ToolOk = ok
              Contents = contents
              Edits = edits
              SearchPath = fromInput "path"
              Glob = fromInput "glob"
              ResponseText = (match o["tool_response"] with null -> None | r -> responseText r) }
        | _ -> emptyPayload
    with _ ->
        emptyPayload

// ---------------------------------------------------------------------------
// pre-edit (pure)
// ---------------------------------------------------------------------------

/// Tools that modify files (the PreToolUse matcher installed by T048 names the same set).
let editTools = [ "Edit"; "Write"; "MultiEdit"; "NotebookEdit" ]
let editMatcher = String.Join("|", editTools)

/// Never blocked: tool state, specs and the pipeline's own files (paths are project-relative, `/`).
let exemptPrefixes = [ "_code_agent/"; "specs/"; ".agents/" ]

type PreEditInput =
    { ToolName: string option
      /// Project-relative path with `/`; None when the file is outside the project.
      RelPath: string option
      /// `git ls-files` knows the file (untracked and ignored files are never blocked).
      Tracked: bool
      /// The payload carries `agent_id` (the call comes from a subagent).
      IsSubagent: bool
      /// Some pipeline session has an engine run in progress with a `type: agent` step (decision 1).
      /// None in progress: the hooks stand down, so a person using the host normally is never blocked.
      AgentSessionInProgress: bool
      /// A wrong-workspace notice is pending (T054, FR-099).
      NoticePending: bool }

type Decision =
    | Allow
    | Block of string

let private exempt (rel: string) =
    exemptPrefixes |> List.exists (fun p -> rel.StartsWith(p, StringComparison.OrdinalIgnoreCase))

/// Files under `_code_agent/` that only the tool writes: the run records of a run folder and the session's own state
/// files. Everything else there is the agents' and the coordinator's (`handoff.json`, `usage.jsonl`, `artifacts/**`
/// the skills write, the coordinator's `state.json`).
let toolOwnedSessionFiles = Protected.toolOwnedSessionFiles

/// D (defence in depth, Claude edit tools only; the run lock and gate ledger are the authority): while an agent-step
/// session is in progress, the protected area a path lies in (`HandoffRules.protectedAreas`: `.specify/` with the
/// engine's workflows and run copies, `.git/`, `.agents/`, host folders, the manifest, `.mcp.json`), for anyone,
/// tracked or not; under `_code_agent/` only the tool-owned files and archived runs.
let guardedArea (rel: string) : string option =
    let k = HandoffRules.pathKey rel
    if k.StartsWith("_code_agent/", StringComparison.Ordinal) then
        let name = k.Substring(k.LastIndexOf('/') + 1)
        if List.contains name toolOwnedSessionFiles || k.Contains("/runs.archive/") then Some "_code_agent/" else None
    else HandoffRules.protectedAreaOf k

/// The checks every host shares. Some decision, or None when the caller's own rule decides.
let private commonPreEdit (i: PreEditInput) : Decision option =
    match i.RelPath with
    | _ when not (i.ToolName |> Option.exists (fun t -> List.contains t editTools)) -> Some Allow
    | _ when not i.AgentSessionInProgress -> Some Allow
    | None -> Some Allow
    | Some rel when (guardedArea rel).IsSome ->
        Some(
            Block(
                $"agentic-tool: edit of {rel} blocked: it is in the protected area {(guardedArea rel).Value} (tool, engine, git and host state) "
                + "and an agent-step session is in progress; no agent edits it. A gate is answered only with agentic-tool step done <session> <gate> --verdict V."
            )
        )
    | Some _ when not i.Tracked -> Some Allow
    | Some rel when i.NoticePending && not (rel.StartsWith("_code_agent/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".agents/", StringComparison.OrdinalIgnoreCase)) ->
        Some(
            Block(
                $"agentic-tool: edit of {rel} blocked: a wrong-workspace notice is pending. Ask the human whether this message "
                + "is meant for this project; the human clears it with: agentic-tool workspace confirm --reason TEXT"
            )
        )
    | Some rel when exempt rel -> Some Allow
    | _ -> None

let private orchestratorBlock (rel: string) =
    Block(
        $"agentic-tool: edit of tracked source {rel} blocked: an agent-step session is in progress and the orchestrator "
        + "does not edit code. Run `agentic-tool step next <session>` and dispatch the card to its subagent (FR-026–FR-028)."
    )

/// Claude Code (`agent_id` confirmed in the payload, decision 2): a subagent may edit; the main session may
/// not edit tracked source while an agent-step session is in progress, even while a run is dispatched.
let preEditDecision (i: PreEditInput) : Decision =
    match commonPreEdit i with
    | Some d -> d
    | None when i.IsSubagent -> Allow
    | None -> orchestratorBlock (defaultArg i.RelPath "")

/// For a host whose payload has no agent field (not used for Claude Code): allow while any agent run of an
/// open session is `dispatched` (Q-B6 fallback), else block.
let preEditDecisionWithoutAgentField (i: PreEditInput) (anyDispatched: bool) : Decision =
    match commonPreEdit i with
    | Some d -> d
    | None when anyDispatched -> Allow
    | None -> orchestratorBlock (defaultArg i.RelPath "")

// ---------------------------------------------------------------------------
// pre-bash (pure; D4, a heuristic that raises the bar against forging a human gate answer)
// ---------------------------------------------------------------------------

let private rx (p: string) = Text.RegularExpressions.Regex(p, Text.RegularExpressions.RegexOptions.IgnoreCase ||| Text.RegularExpressions.RegexOptions.CultureInvariant)

/// `agentic-tool hook …`, a path ending in `/agentic-tool` or `\agentic-tool.exe`, quoted or not, anywhere in the command.
/// Also `"hook"` / `'hook'`, and `$(command -v agentic-tool) hook` / the backtick form.
let private hookCallRx = rx """(^|[\s;&|()`'"=])([^\s;&|()`'"]*[/\\])?agentic-tool(\.exe)?['"`)]*\s+['"]?hook['"]?(\s|$|[;&|)`])"""
/// `dotnet … Agentic.Tool.dll hook` and `dotnet run --project …Agentic.Tool -- hook`.
let private dllHookRx = rx """agentic\.tool(\.dll)?['"`)]*\s+(--\s+)?['"]?hook['"]?(\s|$|[;&|)`])"""
/// A nested headless Claude Code session (`claude -p` / `--print`, also `npx @anthropic-ai/claude-code -p`): its prompt
/// would reach our prompt-submit hook as if the human had typed it.
let private claudePrintRx = rx """(^|[\s;&|()`'"=])([^\s;&|()`'"]*[/\\])?claude(-code)?(\.exe|\.cmd)?['"]?\s+([^;&|]*\s)?(-p|--print)(\s|=|$)"""
/// X8: the argument-list form of a script (`['agentic-tool', 'hook', …]`).
let private listHookRx = rx """agentic-tool(\.exe)?['"]\s*,\s*['"]hook['"]"""
/// X8: the state directory through its variable or a glob over its name.
let private stateVarRx = rx """([$%]\{?(env:)?AGENTIC_PIPELINE_HOME)|(\.agentic[-_a-z]*[*?\[])"""

/// P1/P4: commands only the human runs while an agent-step session is in progress: they accept files agents wrote
/// (`--retry` takes the baselines again) or write the installation (the tool's own writes count as the tool's).
let private humanOnlyRx =
    rx """(^|[\s;&|()`'"=])([^\s;&|()`'"]*[/\\])?agentic-tool(\.exe)?['"]?\s+((apply|update|install|sync)(\s|$|[;&|)])|step\s+override\b|step\s+close\b|workspace\s+confirm\b|owner\s+(accept-unknown|approve-reason)\b|review\s+triage\b|skills\s+(add|bind|remove|update)\b|step\s+next\b[^;&|]*\s--(retry|accept-protected)\b)"""

/// U10: commands whose quoted arguments are text, not commands.
let private grepLike = set [ "grep"; "egrep"; "fgrep"; "rg"; "ag"; "pgrep" ]
// A grep's quoted pattern is its own text; one piped into a shell is not blanked (see `safeSinks`).
let private echoLike = set [ "echo"; "printf" ]
/// Commands a grep may be piped into with its quoted pattern still counted as text.
let private safeSinks = set [ "head"; "tail"; "wc"; "sort"; "uniq"; "less"; "more"; "cat"; "cut"; "tr"; "grep"; "rg" ]

/// One command of a command line: its text, its words (quotes kept) and the operator after it.
type private Segment = { Text: string; Next: string }

/// Split a command line at `;`, `&&`, `||`, `|` and line breaks outside quotes.
let private segments (c: string) : Segment list =
    let acc = ResizeArray<Segment>()
    let cur = Text.StringBuilder()
    let mutable q = '\000'
    let mutable i = 0
    let push (op: string) =
        acc.Add { Text = cur.ToString(); Next = op }
        cur.Clear() |> ignore
    while i < c.Length do
        let ch = c[i]
        if q <> '\000' then
            cur.Append(ch) |> ignore
            if ch = q then q <- '\000'
            i <- i + 1
        elif ch = '\'' || ch = '"' then
            q <- ch
            cur.Append(ch) |> ignore
            i <- i + 1
        elif (ch = '&' || ch = '|') && i + 1 < c.Length && c[i + 1] = ch then
            push (string ch + string ch)
            i <- i + 2
        elif ch = '|' || ch = ';' || ch = '\n' then
            push (string ch)
            i <- i + 1
        else
            cur.Append(ch) |> ignore
            i <- i + 1
    push ""
    acc |> Seq.toList

let private firstWord (seg: string) =
    seg.Trim().Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.skipWhile (fun w -> w.Contains('=') && not (w.StartsWith("-")))
    |> Array.tryHead
    |> Option.map (fun w -> Path.GetFileName(w.Trim('"', '\'')).ToLowerInvariant())
    |> Option.defaultValue ""

let private quotedRx = Text.RegularExpressions.Regex("'[^']*'|\"[^\"]*\"")

/// U10 (pure): the command line with the quoted text blanked where it is only text: a standalone `echo`/`printf`
/// (not piped and not redirected), a `grep`/`rg` pattern (not piped into anything but a pager or counter), and
/// `git commit -m`. Unchanged when the line has a command substitution (`$(…)`, backticks).
let textBlanked (command: string) : string =
    if command.Contains("$(") || command.Contains("`") then command
    else
        let segs = segments command
        let arr = segs |> List.toArray
        let parts =
            arr
            |> Array.mapi (fun i s ->
                let w = firstWord s.Text
                let nextWord = if s.Next = "|" && i + 1 < arr.Length then firstWord arr[i + 1].Text else ""
                let blank =
                    (echoLike.Contains w && s.Next <> "|" && not (s.Text.Contains(">")))
                    || (grepLike.Contains w && (s.Next <> "|" || safeSinks.Contains nextWord))
                    || (w = "git" && Text.RegularExpressions.Regex.IsMatch(s.Text, @"\scommit(\s|$)"))
                (if blank then quotedRx.Replace(s.Text, "''") else s.Text) + s.Next)
        String.Join("", parts)

/// P3 (X5): `agentic-tool step next <session>` in a Bash command: the session it drives (and `--target`, when given).
let private stepNextRx = rx """(^|[\s;&|()'"=])([^\s;&|()'"]*[/\\])?agentic-tool(\.exe)?\s+step\s+next\s+([A-Za-z0-9_][A-Za-z0-9_.-]*)"""
let private targetRx = rx """--target\s+("([^"]+)"|'([^']+)'|(\S+))"""

let stepNextOf (command: string) : (string * string option) option =
    let m = stepNextRx.Match(command)
    if not m.Success then None
    else
        let t = targetRx.Match(command)
        let target =
            if not t.Success then None
            else [ t.Groups[2].Value; t.Groups[3].Value; t.Groups[4].Value ] |> List.tryFind (fun v -> v <> "")
        Some(m.Groups[4].Value, target)

/// Spellings of the per-user state directory a command may use: the full path, `~`, `$HOME`, `${HOME}`,
/// `%USERPROFILE%` and `$env:USERPROFILE` forms when it is under the home folder, and the default folder name.
let stateDirSpellings (stateDir: string) (home: string) : string list =
    let full = stateDir.TrimEnd('/', '\\')
    let homeT = home.TrimEnd('/', '\\')
    let underHome =
        if homeT <> "" && full.StartsWith(homeT, StringComparison.OrdinalIgnoreCase) && full.Length > homeT.Length then
            let rest = full.Substring(homeT.Length)
            [ "~" + rest; "$HOME" + rest; "${HOME}" + rest; "%USERPROFILE%" + rest; "$env:USERPROFILE" + rest ]
        else []
    (full :: underHome) @ [ ".agentic-pipeline" ]
    |> List.collect (fun s -> [ s; s.Replace('\\', '/'); s.Replace('/', '\\') ])
    |> List.filter (fun s -> s.Length > 1)
    |> List.distinct

/// Why a Bash command is blocked while an agent-step session is in progress, or None (pure). It runs a hook of this
/// tool (only the host may), starts a headless Claude Code session, or names the per-user state directory (the run
/// locks, gate ledgers and recorded human answers). A heuristic on the command text: a script file that does the same
/// is not seen.
let bashGuardHit (stateSpellings: string list) (command: string) : string option =
    let c = textBlanked (command.Trim())
    if c.Trim() = "" then None
    elif hookCallRx.IsMatch c || dllHookRx.IsMatch c || listHookRx.IsMatch c then
        Some "it runs an agentic-tool hook; only the host runs hooks (the prompt-submit hook records the human's gate answers)"
    elif claudePrintRx.IsMatch c then
        Some "it starts a headless Claude Code session (claude -p), whose prompt would reach the prompt-submit hook as the human's"
    elif humanOnlyRx.IsMatch c then
        Some "it is a human-only command while an agent-step session is in progress (--retry, --accept-protected, step override, step close, workspace confirm, owner accept-unknown, owner approve-reason, review triage, skills add/bind/remove/update, apply, update, install and sync accept or install files an agent could have written, or end a session); the human runs it in a terminal"
    elif stateVarRx.IsMatch c then
        Some "it names the per-user run state (AGENTIC_PIPELINE_HOME or a glob over .agentic-pipeline: run locks, gate ledgers, recorded human answers), which only the tool writes"
    else
        match stateSpellings |> List.tryFind (fun s -> c.Contains(s, StringComparison.OrdinalIgnoreCase)) with
        | Some s -> Some $"it names the per-user run state ({s}: run locks, gate ledgers, recorded human answers), which only the tool writes"
        | None -> None

/// G3: how the human ends the sessions that keep the guard on (an abandoned one too), for the block messages.
let closeHint (sessions: string list) =
    match sessions with
    | [] -> "to end an abandoned session the human runs agentic-tool step close <session> in a terminal"
    | ss -> $"""guarded session(s): {String.Join(", ", ss)}; to end an abandoned one the human runs in a terminal: {String.Join(" ; ", ss |> List.map (fun s -> $"agentic-tool step close {s}"))}"""

let bashBlockMessageFor (sessions: string list) (why: string) =
    $"agentic-tool: Bash command blocked: {why} (a check on the command text; quoted text of echo, grep/rg and git commit -m is not counted). An agent-step session is in progress; a gate is answered only by the human in the chat, then agentic-tool step done <session> <gate> --verdict V. {closeHint sessions}."

let bashBlockMessage (why: string) = bashBlockMessageFor [] why

// ---------------------------------------------------------------------------
// Secret leak protection (spec 019; pure). Active in every project with the hooks installed, whether or not a session
// is in progress; silent unless they block. Messages name the rule and the line, never the value.
// ---------------------------------------------------------------------------

let private falsePositiveHint =
    "If it is a false positive, the human allowlists it: a gitleaks:allow comment on that line (one the agent adds itself does not count), or orchestration.secrets.allow in pipeline.manifest.json followed by agentic-tool secrets accept in a terminal."

/// A block message with the allowlist note (when the project's allowlist differs from the accepted snapshot) as one
/// more line.
let withAllowlistNote (note: string option) (d: Decision) : Decision =
    match d, note with
    | Block m, Some n -> Block(m + "\nNote: " + n + ".")
    | _ -> d

/// pre-edit: the new text carries a built-in pattern hit, or the edit changes an allowlist (human-only).
let secretEditDecision (display: string) (allowlistFile: bool) (manifestSecretsChanged: bool) (hits: Secrets.Hit list) : Decision =
    if allowlistFile then
        Block(
            $"agentic-tool: edit of {display} blocked: the gitleaks allowlist files (.gitleaksignore, .gitleaks.toml) are the human's; "
            + "only the human edits them, in an editor or a terminal. If a finding is a false positive, tell the human which file, line and rule."
        )
    elif manifestSecretsChanged then
        Block(
            $"agentic-tool: edit of {display} blocked: it changes orchestration.secrets (protected files, readable files, allow list), "
            + "which only the human changes, in an editor or a terminal."
        )
    elif not hits.IsEmpty then
        Block(
            $"agentic-tool: edit of {display} blocked: the new text contains what looks like a secret ({Secrets.describeHits hits} of the new text). "
            + "Never write a secret into a file: the program reads it at run time from an environment variable or a secret store, and the file names the variable. "
            + falsePositiveHint
        )
    else Allow

/// pre-read: a protected secret file named by Read `file_path`, Grep/Glob `path`, or a Grep `glob` aimed at secret files.
/// `isProtected`: the path check (the IO-aware `Secrets.protectedReadOf` in the hook; the name rules in tests).
let preReadDecisionWith (cfg: Secrets.Config) (isProtected: string -> string option) (tool: string option) (filePath: string option) (searchPath: string option) (glob: string option) : Decision =
    let msg (what: string) (g: string) =
        Block(
            $"agentic-tool: {what} blocked: it is a protected secret file ({g}); its values must not enter the conversation. "
            + "To learn which settings exist, read the example file (such as .env.example) or ask the human; the program reads the values at run time. "
            + "The human can make a file readable with orchestration.secrets.readable_files in pipeline.manifest.json, then agentic-tool secrets accept in a terminal."
        )
    match tool with
    | Some "Read" ->
        match filePath |> Option.bind (fun f -> isProtected f |> Option.map (fun g -> f, g)) with
        | Some(f, g) -> msg $"read of {f}" g
        | None -> Allow
    | Some("Grep" | "Glob" as t) ->
        match searchPath |> Option.bind (fun f -> isProtected f |> Option.map (fun g -> f, g)) with
        | Some(f, g) -> msg $"{t} in {f}" g
        | None ->
            match glob with
            | Some g when t = "Grep" && Secrets.globTargetsSecrets cfg g -> msg $"Grep with glob {g}" g
            | _ -> Allow
    | _ -> Allow

/// `preReadDecisionWith` by the name rules only.
let preReadDecision (cfg: Secrets.Config) (tool: string option) (filePath: string option) (searchPath: string option) (glob: string option) : Decision =
    preReadDecisionWith cfg (Secrets.protectedFileOf cfg) tool filePath searchPath glob

/// pre-bash: `agentic-tool secrets accept` (human-only, always), a literal secret in the command text, a command that
/// prints secret material, a commit that skips the pre-commit scan, or a write to the gitleaks allowlist files.
/// `isProtected`: the path check for files read now (IO-aware in the hook).
let bashSecretDecisionWith (cfg: Secrets.Config) (isProtected: string -> string option) (command: string) : Decision =
    let hits = Secrets.scanWith cfg None (fun _ -> false) command
    if Secrets.runsSecretsAccept command then
        Block(
            "agentic-tool: Bash command blocked: agentic-tool secrets accept is a human-only command (it puts the edited .gitleaks.toml, .gitleaksignore and orchestration.secrets into effect); "
            + "the human runs it in a terminal. If a finding is a false positive, tell the human which file, line and rule."
        )
    elif Secrets.runsPriorWorkAnswer command then
        Block(
            "agentic-tool: Bash command blocked: agentic-tool prior-work answer is a human-only command (the human decides what happens to a request that repeats or contradicts earlier work: stop, extend or proceed); "
            + "show the human the earlier work the gate lists and let them run it in a terminal."
        )
    elif not hits.IsEmpty then
        Block(
            $"agentic-tool: Bash command blocked: the command text contains what looks like a secret ({Secrets.describeHits hits}). "
            + "Never put a secret in a command: it is kept in the transcript and in shell history. Let the program read it from an environment variable or a secret store, or ask the human to run the command in a terminal."
        )
    else
        match Secrets.printsSecretWith isProtected (Secrets.protectedFileOf cfg) command with
        | Some why ->
            Block(
                $"agentic-tool: Bash command blocked: it would print secret material into the conversation ({why}). "
                + "Use the secret without printing it (the program reads it from the environment or the file itself), or ask the human to run the command in a terminal."
            )
        | None ->
            match Secrets.skipsPreCommit command with
            | Some why ->
                Block(
                    $"agentic-tool: Bash command blocked: it skips the git pre-commit secret scan ({why}). "
                    + "Commit without it; if the scan reports a false positive, the human allowlists it (.gitleaksignore or .gitleaks.toml)."
                )
            | None ->
                match Secrets.writesAllowlist command with
                | Some f -> Block($"agentic-tool: Bash command blocked: it writes {f}, a gitleaks allowlist file that only the human edits.")
                | None -> Allow

/// `bashSecretDecisionWith` by the name rules only.
let bashSecretDecision (cfg: Secrets.Config) (command: string) : Decision =
    bashSecretDecisionWith cfg (Secrets.protectedFileOf cfg) command

/// prompt-submit: the block decision for a human message holding a built-in pattern hit (JSON on stdout, exit 0; the
/// prompt text is left out of the block message with suppressOriginalPrompt).
let promptBlockJsonWith (note: string option) (hits: Secrets.Hit list) : string =
    let o = JsonObject()
    o["decision"] <- JsonValue.Create("block")
    o["reason"] <-
        JsonValue.Create(
            $"agentic-tool: your message was not sent: it contains what looks like a secret ({Secrets.describeHits hits}). "
            + "A secret in the chat is stored in the transcript and sent to the model. Remove it and send the message again; to point at a value, name the environment variable or the secret store entry instead. "
            + "If it is a false positive, add gitleaks:allow on that line, or an entry under orchestration.secrets.allow in pipeline.manifest.json and then run agentic-tool secrets accept in a terminal. "
            + "If it was a real secret, rotate it: the text may already be in your local prompt history."
            + (match note with Some n -> "\nNote: " + n + "." | None -> "")
        )
    let h = JsonObject()
    h["hookEventName"] <- JsonValue.Create("UserPromptSubmit")
    h["suppressOriginalPrompt"] <- JsonValue.Create(true)
    o["hookSpecificOutput"] <- h
    o.ToJsonString()

let promptBlockJson (hits: Secrets.Hit list) : string = promptBlockJsonWith None hits

/// post-tool: the warning given to the agent (additionalContext, exit 0) when a tool's output holds a built-in hit.
let postToolWarningJson (tool: string) (hits: Secrets.Hit list) : string =
    let rulesText = String.Join(", ", hits |> List.map (fun h -> h.Rule) |> List.distinct)
    let o = JsonObject()
    let h = JsonObject()
    h["hookEventName"] <- JsonValue.Create("PostToolUse")
    h["additionalContext"] <-
        JsonValue.Create(
            $"agentic-tool: the output of {tool} contains what looks like a secret ({rulesText}). Do not repeat it, do not write it into any file, handoff, summary, commit or message, "
            + "and do not send it anywhere; refer to it only by its name or location. Tell the human that it was seen, so they can rotate it if it is real."
        )
    o["hookSpecificOutput"] <- h
    o.ToJsonString()

// ---------------------------------------------------------------------------
// post-tool (pure)
// ---------------------------------------------------------------------------

/// One code-search tool from tools.yml: id, layer and the executables named in its version/probe argv.
type LayerSource = { Id: string; Layer: string; Exes: string list }

let layerSources (tools: Tools.ToolReq list) : LayerSource list =
    tools
    |> List.choose (fun t ->
        match t.Kind, t.Layer with
        | "code-search", Some layer ->
            let argv0 (p: Tools.Probe option) = match p with Some(Tools.Argv(a :: _, _)) -> [ a ] | _ -> []
            let exes =
                [ yield! (match t.Version with Some(a :: _, _) -> [ a ] | _ -> [])
                  yield! argv0 t.Probe
                  for (_, p) in t.ProbeByHost do yield! argv0 (Some p) ]
                |> List.distinct
            Some { Id = t.Id; Layer = layer; Exes = exes }
        | _ -> None)

/// Host built-in search tools; they count as the layer tools.yml declares for `host-search`.
let hostSearchTools = Settings.hostSearchTools

let private norm (s: string) = s.ToLowerInvariant().Replace('_', '-')

/// The code-search layer of a tool call, from tools.yml data: an MCP tool `mcp__<server>__<name>` whose
/// server names a code-search tool id, a Bash command whose program is a code-search tool's executable,
/// or a host search tool (the `host-search` layer). None for any other call.
let layerOf (sources: LayerSource list) (toolName: string) (command: string option) : string option =
    if toolName.StartsWith("mcp__", StringComparison.Ordinal) then
        let parts = toolName.Split("__")
        let server = if parts.Length >= 2 then norm parts[1] else ""
        sources
        |> List.tryFind (fun s -> server <> "" && (server = norm s.Id || server.Contains(norm s.Id)))
        |> Option.map (fun s -> s.Layer)
    elif toolName = "Bash" then
        match command with
        | Some c ->
            let first = c.Trim().Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> Array.tryHead
            match first with
            | Some exe ->
                let name = Path.GetFileNameWithoutExtension(exe.Trim('"', '\'')).ToLowerInvariant()
                sources
                |> List.tryFind (fun s -> s.Exes |> List.exists (fun e -> e.ToLowerInvariant() = name))
                |> Option.map (fun s -> s.Layer)
            | None -> None
        | None -> None
    elif List.contains toolName hostSearchTools then
        sources |> List.tryFind (fun s -> s.Id = "host-search") |> Option.map (fun s -> s.Layer)
    else
        None

/// A dispatched agent run: session directory, run key, agent name.
type DispatchedRun = { SessionDir: string; Key: string; Agent: string }

/// Which runs a subagent's tool call is logged to (Q-B6): the dispatched runs of the calling agent type,
/// else every dispatched run; more than one target is `ambiguous`. A call with no `agent_id` (the
/// orchestrator) is not logged (FR-069: "after tool calls inside an isolated run").
let usageTargets (p: Payload) (runs: DispatchedRun list) : DispatchedRun list * bool =
    match p.AgentId with
    | None -> [], false
    | Some _ ->
        let byType =
            match p.AgentType with
            | Some t -> runs |> List.filter (fun r -> String.Equals(r.Agent, t, StringComparison.OrdinalIgnoreCase))
            | None -> []
        let targets = if byType.IsEmpty then runs else byType
        targets, targets.Length > 1

let usageLine (at: string) (tool: string) (layer: string option) (ok: bool) (ambiguous: bool) : string =
    let o = JsonObject()
    o["at"] <- JsonValue.Create(at)
    o["tool"] <- JsonValue.Create(tool)
    match layer with
    | Some l -> o["layer"] <- JsonValue.Create(l)
    | None -> ()
    o["ok"] <- JsonValue.Create(ok)
    if ambiguous then o["ambiguous"] <- JsonValue.Create(true)
    o.ToJsonString()

// ---------------------------------------------------------------------------
// session-start (pure)
// ---------------------------------------------------------------------------

/// One line from `.agents/tools.status.json`: (id, need, status) per tool plus `checked_at`. The hook never
/// runs probes (a probe may take 15 s); a missing status file asks for `agentic-tool tools check`.
let toolSummary (checkedAt: string option) (tools: (string * string * string) list) : string =
    match checkedAt with
    | None -> "agentic-tool: no tool status yet; run: agentic-tool tools check"
    | Some at ->
        let failed need = tools |> List.filter (fun (_, n, s) -> n = need && s <> "ok") |> List.map (fun (id, _, s) -> $"{id} ({s})")
        let req = failed "required"
        let opt = failed "optional"
        let okCount = tools |> List.filter (fun (_, _, s) -> s = "ok") |> List.length
        let list xs = if List.isEmpty xs then "none" else String.Join(", ", xs)
        let head = if req.IsEmpty then "agentic-tool: tools" else "agentic-tool: REQUIRED TOOL FAILED —"
        $"{head} ok {okCount}/{tools.Length}; required failed: {list req}; optional failed: {list opt} (checked {at}; refresh: agentic-tool tools check)"

// ---------------------------------------------------------------------------
// IO
// ---------------------------------------------------------------------------

/// Time box for one hook (the installed hook timeout is longer, so the host never kills us first).
let timeBoxMs = 4000

let private tryObj (path: string) : JsonObject option =
    try
        if File.Exists(path) then
            match JsonNode.Parse(File.ReadAllText(path)) with
            | :? JsonObject as o -> Some o
            | _ -> None
        else None
    with _ -> None

/// The project of a hook call: walk up from `cwd` (else $CLAUDE_PROJECT_DIR, else the process cwd) to the
/// directory that holds pipeline.manifest.json.
let findProject (cwd: string option) : string option =
    let start =
        cwd
        |> Option.orElse (Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR") |> Option.ofObj |> Option.filter (fun s -> s <> ""))
        |> Option.defaultValue (Directory.GetCurrentDirectory())
    let rec up (d: DirectoryInfo | null) =
        match d with
        | null -> None
        | d when File.Exists(Path.Combine(d.FullName, "pipeline.manifest.json")) -> Some d.FullName
        | d -> up d.Parent
    try up (DirectoryInfo(start)) with _ -> None

let openSessions (project: string) : string list = Workspace.openSessions project

/// Dispatched agent runs of the open sessions (gate runs, isolation `human`, are not agent work).
let dispatchedRuns (project: string) : DispatchedRun list =
    [ for sdir in openSessions project do
          let runs, _ = Runs.listRuns sdir
          for r in runs do
              if r.State = Dispatched && r.Isolation <> "human" then
                  yield { SessionDir = sdir; Key = r.Key; Agent = r.Agent } ]

/// Open sessions with their kind (agent-step run in progress, legacy run in progress, neither).
let sessionKinds (project: string) : (string * Steps.SessionKind) list =
    openSessions project |> List.map (fun s -> s, Steps.sessionKindOf project s)

let private anyKind (kind: Steps.SessionKind) (kinds: (string * Steps.SessionKind) list) =
    kinds |> List.exists (fun (_, k) -> k = kind)

/// G3 (seventh fix round of D): the sessions that keep the guard on. From the per-user state first: every session with
/// a run lock the tool has not recorded completed, superseded or released (project files can never switch this off).
/// Only when there is none, today's project-file reading as well (a run without a lock, which can only switch the
/// guard on; a legacy run keeps it off).
let guardSessions (project: string) : string list =
    match RunGuard.openLocks project |> List.map fst |> List.distinct with
    | _ :: _ as ss -> ss
    | [] -> openSessions project |> List.filter (Steps.agentStepsGuardedOf project) |> List.map (fun d -> Path.GetFileName d |> string)

/// The pre-bash guard (and the pre-edit blocks of the per-user state and the tool-owned session files) is on.
let bashGuardOn (project: string) : bool = not (guardSessions project).IsEmpty

/// Pure (decision 1): the prompt-submit hook may raise a wrong-workspace notice only in the human's own
/// session (no `agent_id`) and only while no legacy engine run is in progress (its headless `claude -p`
/// sessions submit the engine's prompts, not the human's).
let mayRaiseNotice (isSubagent: bool) (legacyInProgress: bool) : bool = not isSubagent && not legacyInProgress

let private relPath (project: string) (file: string) : string option =
    try
        let full = if Path.IsPathRooted(file) then Path.GetFullPath(file) else Path.GetFullPath(Path.Combine(project, file))
        // Symlinked spellings (/tmp vs /private/tmp) of the same file compare equal; E13: so do case spellings on a
        // case-insensitive file system (the on-disk spelling is what `git ls-files` knows).
        let canon (p: string) = PathSafety.onDiskCase (Workspace.canonicalPath p)
        let rel = Path.GetRelativePath(canon project, canon full)
        if rel = "." || rel.StartsWith("..") || Path.IsPathRooted(rel) then None else Some(rel.Replace('\\', '/'))
    with _ -> None

let private isTracked (project: string) (rel: string) : bool =
    match Tools.resolveExecutable "git" with
    | None -> false
    | Some git ->
        let r = Tools.runArgv git [ "ls-files"; "--error-unmatch"; "--"; rel ] project 3000
        r.ExitCode = Some 0

let private requiredFailed (project: string) : string list =
    match tryObj (Tools.statusPath project) with
    | Some o ->
        match o["tools"] with
        | :? JsonArray as arr ->
            arr
            |> Seq.choose (fun n ->
                match n with
                | :? JsonObject as t when str t "need" = Some "required" && str t "status" <> Some "ok" -> str t "id"
                | _ -> None)
            |> Seq.toList
        | _ -> []
    | None -> []

let private toolStatusLine (project: string) : string =
    match tryObj (Tools.statusPath project) with
    | None -> toolSummary None []
    | Some o ->
        let tools =
            match o["tools"] with
            | :? JsonArray as arr ->
                arr
                |> Seq.choose (fun n ->
                    match n with
                    | :? JsonObject as t ->
                        str t "id" |> Option.map (fun id -> id, defaultArg (str t "need") "optional", defaultArg (str t "status") "unknown")
                    | _ -> None)
                |> Seq.toList
            | _ -> []
        toolSummary (str o "checked_at") tools

/// Result of one hook: text for stdout, text for stderr, exit code.
type HookResult = { Out: string; Err: string; Code: int }

let private ok0 = { Out = ""; Err = ""; Code = 0 }

/// D4: `file` lies in the per-user state directory `stateDir` (links followed; case-insensitive except on Linux).
let underStateDir (stateDir: string) (file: string) : bool =
    try
        let canon (p: string) = (Workspace.canonicalPath p).TrimEnd('/', '\\')
        let st = canon stateDir
        let f = canon file
        let cmp = if OperatingSystem.IsLinux() then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase
        st <> "" && (f.Equals(st, cmp) || f.StartsWith(st + string Path.DirectorySeparatorChar, cmp) || f.StartsWith(st + "/", cmp))
    with _ -> false

let stateEditBlockFor (sessions: string list) (file: string) =
    $"agentic-tool: edit of {file} blocked: it is in the per-user run state (run locks, gate ledgers, recorded human answers, fingerprints), which only the tool writes, and an agent-step session is in progress, failed or aborted. A gate is answered only by the human in the chat; {closeHint sessions}."

let stateEditBlock (file: string) = stateEditBlockFor [] file

/// G2 (pure): a tool-owned file under `_code_agent/` (run records, cards, briefs, events, archived runs) is blocked for
/// the edit tools in the same states as the Bash guard (in progress, failed or aborted), not only while in progress.
let toolOwnedEditBlock (rel: string option) (guardSessions: string list) : Decision option =
    match rel with
    | Some r when not guardSessions.IsEmpty && guardedArea r = Some "_code_agent/" ->
        Some(
            Block(
                $"agentic-tool: edit of {r} blocked: it is a file only agentic-tool writes (_code_agent/ run records, cards, briefs, events, archived runs) "
                + $"and an agent-step session is in progress, failed or aborted; no agent edits it. {closeHint guardSessions}."
            )
        )
    | _ -> None

/// Largest existing file read to judge inline markers and manifest edits (bigger: markers never honoured).
let private maxCompareBytes = 4L * 1024L * 1024L

/// Spec 019 (IO): the pre-edit secret checks, before every other pre-edit rule and whatever the session state.
let secretEditCheck (p: Payload) (project: string option) : HookResult option =
    let isEditTool = p.ToolName |> Option.exists (fun t -> List.contains t editTools)
    match p.FilePath with
    | Some file when isEditTool ->
        let cfg = Secrets.loadConfig project
        let rel = project |> Option.bind (fun pr -> relPath pr file)
        let display = defaultArg rel file
        let full =
            if Path.IsPathRooted file then file
            else match project with Some pr -> Path.Combine(pr, file) | None -> Path.GetFullPath file
        let current =
            lazy (try (if File.Exists full && FileInfo(full).Length <= maxCompareBytes then Some(File.ReadAllText full) else None) with _ -> None)
        let isManifest = rel |> Option.exists (fun r -> r.Equals("pipeline.manifest.json", StringComparison.OrdinalIgnoreCase))
        let manifestChanged =
            isManifest
            && (let before = defaultArg current.Value ""
                let after =
                    match p.ToolName, p.Contents with
                    | Some "Write", c :: _ -> c
                    | _ -> Secrets.applyEdits before p.Edits
                Secrets.secretsSectionChanged before after)
        // An inline gitleaks:allow counts only on a line that is already in the file as it is (the human's); a marker the
        // edit adds does not silence the hit.
        let existing =
            lazy (match current.Value with
                  | Some t -> t.Replace("\r\n", "\n").Split('\n') |> Array.map (fun l -> l.Trim()) |> Set.ofArray
                  | None -> Set.empty)
        let honour (line: string) = existing.Value.Contains(line.Trim())
        // F4: only NEW hits count: a value already in the file on disk (or in the Edit's old_string) is not new.
        let before = String.Join("\n", (defaultArg current.Value "") :: (p.Edits |> List.map (fun (o, _, _) -> o)))
        let hits = p.Contents |> List.collect (Secrets.scanNew cfg (Some display) honour before)
        match secretEditDecision display (Secrets.isAllowlistFile file) manifestChanged hits with
        | Block _ as d ->
            match withAllowlistNote (Secrets.allowlistNote project) d with
            | Block msg -> Some { Out = ""; Err = msg; Code = 2 }
            | Allow -> None
        | Allow -> None
    | _ -> None

let preEdit (p: Payload) : HookResult =
    let isEditTool = p.ToolName |> Option.exists (fun t -> List.contains t editTools)
    match secretEditCheck p (findProject p.Cwd) with
    | Some blocked -> blocked
    | None ->
    match findProject p.Cwd with
    | None -> ok0
    | Some project when
        isEditTool && (p.FilePath |> Option.exists (fun f -> Path.IsPathRooted f && underStateDir (Registry.userRunsDirectory ()) f))
        ->
        // D4/G2: the edit tools cannot reach the per-user state while the Bash guard is on (a path outside the project
        // is otherwise allowed).
        match guardSessions project with
        | [] -> ok0
        | ss -> { Out = ""; Err = stateEditBlockFor ss p.FilePath.Value; Code = 2 }
    | Some project ->
        let rel = p.FilePath |> Option.bind (relPath project)
        let isEdit = isEditTool
        match (if isEdit && (rel |> Option.exists (fun r -> guardedArea r = Some "_code_agent/")) then toolOwnedEditBlock rel (guardSessions project) else None) with
        | Some(Block msg) -> { Out = ""; Err = msg; Code = 2 }
        | _ ->
            // Only look at sessions, git and the notice when the answer can matter. No agent-step session in progress
            // (none at all, or only a run started before D on legacy steps): the hook stands down.
            let inProgress = isEdit && anyKind Steps.AgentStepsInProgress (sessionKinds project)
            let input =
                { ToolName = p.ToolName
                  RelPath = rel
                  Tracked = inProgress && (rel |> Option.exists (isTracked project))
                  IsSubagent = p.AgentId.IsSome
                  AgentSessionInProgress = inProgress
                  NoticePending = inProgress && Workspace.noticePending project }
            match preEditDecision input with
            | Allow -> ok0
            | Block msg -> { Out = ""; Err = msg; Code = 2 }

/// D4: PreToolUse for Bash (matcher `Bash`). The cheap text check runs first; the sessions are only read on a hit.
let preBash (p: Payload) (now: DateTime) : HookResult =
    match p.ToolName, p.Command with
    | Some "Bash", Some command ->
        // P3 (X5): the chat that runs `agentic-tool step next <session>` drives that session; the gate card the
        // command issues is bound to this chat (`session_id`). No session_id in the payload: nothing is bound.
        match stepNextOf command, p.SessionId with
        | Some(session, target), Some chat ->
            let project =
                match target with
                | Some t -> (try (if Path.IsPathRooted t then Some t else p.Cwd |> Option.map (fun c -> Path.GetFullPath(Path.Combine(c, t)))) with _ -> None) |> Option.bind (fun d -> findProject (Some d))
                | None -> findProject p.Cwd
            match project with
            | Some root -> RunGuard.writeChatBinding root session chat now |> ignore
            | None -> ()
        | _ -> ()
        // Spec 019: secret checks first, in every project with the hook, whatever the session state.
        let project = findProject p.Cwd
        let cfg = Secrets.loadConfig project
        match bashSecretDecisionWith cfg (Secrets.protectedReadOf cfg project p.Cwd) command with
        | Block _ as d ->
            match withAllowlistNote (Secrets.allowlistNote project) d with
            | Block msg -> { Out = ""; Err = msg; Code = 2 }
            | Allow -> ok0
        | Allow ->
        let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        match bashGuardHit (stateDirSpellings (Registry.registryDirectory ()) home) command with
        | None -> ok0
        | Some why ->
            match findProject p.Cwd with
            // Fix after retest 4: also on for a failed or aborted agent-step run (the remedy is the human's). G3: from
            // the per-user run locks.
            | Some project ->
                match guardSessions project with
                | [] -> ok0
                | ss -> { Out = ""; Err = bashBlockMessageFor ss why; Code = 2 }
            | _ -> ok0
    | _ -> ok0

/// The usage log keeps the tools it logged before spec 019 widened the PostToolUse matcher: edit tools, host search
/// (when declared), Bash (when a code-search tool names an executable) and code-search MCP servers.
let usageLogged (sources: LayerSource list) (tool: string) : bool =
    List.contains tool editTools
    || (List.contains tool hostSearchTools && sources |> List.exists (fun s -> s.Id = "host-search"))
    || (tool = "Bash" && sources |> List.exists (fun s -> not s.Exes.IsEmpty))
    || (tool.StartsWith("mcp__", StringComparison.Ordinal) && (layerOf sources tool None).IsSome)

/// Spec 019: a tool output holding a built-in pattern hit gets `secret_seen {tool, rule}` in every open session (no value)
/// and a warning for the agent.
let private secretSeen (p: Payload) (project: string option) (now: DateTime) : string option =
    match p.ToolName, p.ResponseText with
    | Some tool, Some text ->
        let hits = Secrets.scanWith (Secrets.loadConfig project) None (fun _ -> true) text
        if hits.IsEmpty then None
        else
            match project with
            | Some pr ->
                for sdir in (try openSessions pr with _ -> []) do
                    let events =
                        hits
                        |> List.map (fun h -> h.Rule)
                        |> List.distinct
                        |> List.map (fun rule ->
                            let o = JsonObject()
                            o["tool"] <- JsonValue.Create(tool)
                            o["rule"] <- JsonValue.Create(rule)
                            { At = Runs.utcStamp now; Type = "secret_seen"; Agent = p.AgentType; Payload = o }: Journal.JournalEvent)
                    try Runs.appendEvents sdir events with _ -> ()
            | None -> ()
            Some(postToolWarningJson tool hits)
    | _ -> None

let postTool (p: Payload) (now: DateTime) : HookResult =
    let project = findProject p.Cwd
    let warning = secretSeen p project now
    match project, p.ToolName with
    | Some project, Some tool when p.AgentId.IsSome ->
        let targets, ambiguous = usageTargets p (dispatchedRuns project)
        if not targets.IsEmpty then
            let catalog = try PipelineHome.resolveTargetHome project with _ -> project
            let sources = layerSources (Tools.load catalog (Lanes.manifestPacks project) project).Tools
            if usageLogged sources tool then
                let line = usageLine (Runs.utcStamp now) tool (layerOf sources tool p.Command) (defaultArg p.ToolOk true) ambiguous
                for t in targets do
                    Journal.appendLine (Path.Combine(Runs.runDir t.SessionDir t.Key, "usage.jsonl")) line
    | _ -> ()
    { ok0 with Out = defaultArg warning "" }

/// Spec 019: PreToolUse for Read, Grep and Glob: a protected secret file is not read into the conversation.
let preRead (p: Payload) : HookResult =
    let project = findProject p.Cwd
    let cfg = Secrets.loadConfig project
    match preReadDecisionWith cfg (Secrets.protectedReadOf cfg project p.Cwd) p.ToolName p.FilePath p.SearchPath p.Glob with
    | Block _ as d ->
        match withAllowlistNote (Secrets.allowlistNote project) d with
        | Block msg -> { Out = ""; Err = msg; Code = 2 }
        | Allow -> ok0
    | Allow -> ok0

/// True when `_code_agent/` holds at least one session (a folder with `state.json`, open or closed). Without one,
/// `session-start` and `prompt-submit` stay silent (F3): a project that only has the pipeline installed gets no
/// tool line, no workspace card and no notice on every message.
let hasAnySession (project: string) : bool =
    let root = Path.Combine(project, "_code_agent")
    try
        Directory.Exists(root)
        && Directory.EnumerateDirectories(root) |> Seq.exists (fun d -> File.Exists(Path.Combine(d, "state.json")))
    with _ ->
        false

let sessionStart (p: Payload) (now: DateTime) : HookResult =
    match findProject p.Cwd with
    | Some project when not (hasAnySession project) -> ok0
    | Some project ->
        // Only agent-step sessions in progress get a fresh orchestrator baseline (decision 1); a resumed
        // conversation keeps its context, and a headless legacy `claude -p` session resets nothing.
        let started =
            if p.Source = Some "resume" then []
            else sessionKinds project |> List.filter (fun (_, k) -> k = Steps.AgentStepsInProgress) |> List.map fst
        for s in started do Steps.startOrchestratorSession s now
        let names = started |> List.map Path.GetFileName
        let tail = if names.IsEmpty then "" else "\n" + $"""agentic-tool: orchestrator session started for: {String.Join(", ", names)}"""
        { ok0 with Out = toolStatusLine project + tail + "\n" }
    | _ -> ok0

let promptSubmit (p: Payload) (now: DateTime) : HookResult =
    // Spec 019: a message holding a built-in pattern hit is blocked before anything else (no card, no gate answer is
    // recorded or withdrawn): stdout is only the block decision. An inline gitleaks:allow typed by the human counts.
    let project = findProject p.Cwd
    match Secrets.scanWith (Secrets.loadConfig project) None (fun _ -> true) (defaultArg p.Prompt "") with
    | _ :: _ as hits -> { ok0 with Out = promptBlockJsonWith (Secrets.allowlistNote project) hits }
    | [] ->
    match project with
    | Some project when not (hasAnySession project) -> ok0
    | Some project ->
        // The card on every message (FR-097) and the mismatch check (FR-098); a hit writes the notice.
        let notice = mayRaiseNotice p.AgentId.IsSome (anyKind Steps.LegacyInProgress (sessionKinds project))
        let card = Workspace.promptSubmit project (defaultArg p.Prompt "") notice now
        // D4: the human's answer to an open gate (only the human's own message: no agent_id). Never breaks the card.
        let gates =
            if p.AgentId.IsSome then []
            else try Steps.promptGates project (defaultArg p.Prompt "") p.SessionId now with _ -> []
        { ok0 with Out = (if gates.IsEmpty then card else card.TrimEnd('\n') + "\n" + String.Join("\n", gates) + "\n") }
    | _ -> ok0

let events = [ "session-start"; "pre-edit"; "pre-bash"; "pre-read"; "post-tool"; "prompt-submit" ]

let private dispatch (event: string) (p: Payload) (now: DateTime) : HookResult =
    match event with
    | "session-start" -> sessionStart p now
    | "pre-edit" -> preEdit p
    | "pre-bash" -> preBash p now
    | "pre-read" -> preRead p
    | "post-tool" -> postTool p now
    | "prompt-submit" -> promptSubmit p now
    | other -> { ok0 with Err = $"""agentic-tool hook: unknown event '{other}' (events: {String.Join(", ", events)})""" }

/// Internal error or time-out: one line, exit 0; `pre-edit` fails closed (exit 2) only when a `required`
/// tool check failed in `.agents/tools.status.json`.
let private onFailure (event: string) (p: Payload) (what: string) : HookResult =
    let failed =
        if event = "pre-edit" then
            try findProject p.Cwd |> Option.map requiredFailed |> Option.defaultValue [] with _ -> []
        else []
    if failed.IsEmpty then
        { ok0 with Err = $"agentic-tool hook {event}: {what} (ignored)" }
    else
        { Out = ""
          Err = $"""agentic-tool hook pre-edit: {what}, and required tool(s) failed: {String.Join(", ", failed)}; blocked (fix them, then: agentic-tool tools check)"""
          Code = 2 }

/// True when the hook text is a JSON object (anything else is an unparsable payload).
let payloadParses (text: string) : bool =
    try (match JsonNode.Parse(text) with :? JsonObject -> true | _ -> false) with _ -> false

/// `pre-edit` with an unparsable payload (S4): the call cannot be classified, so it is blocked (exit 2, one
/// line) when an agent-step session is in progress and a `required` tool check failed; else it passes.
let unparsablePreEdit (agentSessionInProgress: bool) (requiredFailed: string list) : HookResult =
    if agentSessionInProgress && not requiredFailed.IsEmpty then
        { Out = ""
          Err = $"""agentic-tool hook pre-edit: payload unreadable and required tool(s) failed: {String.Join(", ", requiredFailed)}; blocked (fix them, then: agentic-tool tools check)"""
          Code = 2 }
    else
        ok0

let private unparsableCheck (p: Payload) : HookResult =
    match findProject p.Cwd with
    | Some project ->
        unparsablePreEdit (anyKind Steps.AgentStepsInProgress (sessionKinds project)) (requiredFailed project)
    | _ -> ok0

/// Run one hook on a payload text, time-boxed. Never throws.
let handle (event: string) (stdinText: string) (now: DateTime) : HookResult =
    let p = parsePayload stdinText
    // Path safety: the hook's project guards every state write it makes.
    (try findProject p.Cwd |> Option.iter PathSafety.setRoot with _ -> ())
    try
        let work =
            if event = "pre-edit" && not (payloadParses stdinText) then Task.Run(fun () -> unparsableCheck p)
            else Task.Run(fun () -> dispatch event p now)
        if work.Wait(timeBoxMs) then work.Result
        else onFailure event p $"timed out after {timeBoxMs} ms"
    with ex ->
        let inner =
            match ex with
            | :? AggregateException as a ->
                match a.InnerException with
                | null -> a.Message
                | i -> i.Message
            | e -> e.Message
        let refused =
            match ex with
            | PathSafety.UnsafePath _ -> true
            | :? AggregateException as a -> (match a.InnerException with PathSafety.UnsafePath _ -> true | _ -> false)
            | _ -> false
        if refused && event = "pre-edit" then
            // A state write was refused: fail closed (block the edit) and say why; other hooks never break the host.
            { Out = ""; Err = $"agentic-tool hook pre-edit: blocked: {inner}"; Code = 2 }
        else
            onFailure event p $"internal error: {inner}"

/// `agentic-tool hook <event>`: payload on stdin, context on stdout, block reason on stderr.
let runCli (args: string list) : int =
    let r =
        try
            match args with
            // Spec 019: run by the git pre-commit hook. Not time-boxed and no stdin payload: a missing or failing gitleaks
            // blocks the commit (exit 1); it never turns into a pass.
            | [ "git-pre-commit" ] ->
                let code, err = try Secrets.gitPreCommit (Directory.GetCurrentDirectory()) with ex -> 1, $"agentic-tool: commit blocked: the secret scan failed ({ex.Message})."
                { Out = ""; Err = err; Code = code }
            | [ event ] when List.contains event events ->
                let read = Task.Run(fun () -> Console.In.ReadToEnd())
                let text = if read.Wait(timeBoxMs / 2) then read.Result else ""
                handle event text DateTime.UtcNow
            | _ -> { ok0 with Err = $"""usage: agentic-tool hook <{String.Join("|", events)}> (hook JSON on stdin) | agentic-tool hook git-pre-commit"""; Code = 1 }
        with ex ->
            { ok0 with Err = $"agentic-tool hook: {ex.Message} (ignored)" }
    if r.Out <> "" then Console.Out.Write(r.Out)
    if r.Err <> "" then Console.Error.WriteLine(r.Err)
    r.Code
