module Agentic.Tool.Hooks

// Host hook entry points (spec 014 FR-069, FR-073; T046): `reins hook <event>`.
//
// Claude Code runs `reins hook <event>` with the hook JSON on stdin (fields checked against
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
      /// Spec 022, Q25: `prompt_id` and `transcript_path`.
      SentIn: RunGuard.SentIn option
      Source: string option
      /// Spec 023: `notification_type` of Notification, and `tool_input.operation` of the language server tool.
      Notice: string option
      Operation: string option
      /// `tool_input.prompt`: what a tool sends into this chat later.
      Later: string option
      Model: string option
      /// Stop: something in the background goes on, or wakes the chat again.
      GoesOn: bool
      /// From `tool_response`: a string is the error text of a failed call (docs); an object is a result.
      ToolOk: bool option
      /// Spec 019: the new text an edit tool writes (Write `content`, Edit `new_string`, MultiEdit `edits[].new_string`,
      /// NotebookEdit `new_source`).
      Contents: string list
      /// Spec 019: Edit/MultiEdit replacements (old, new, replace_all), to compute the file after the edit.
      Edits: (string * string * bool) list
      /// Spec 019: Grep/Glob `tool_input.path`.
      SearchPath: string option
      /// Spec 019: Grep `tool_input.glob`, Glob `tool_input.pattern`.
      Glob: string option
      /// Spec 019: every string inside `tool_response`, joined by line breaks (capped).
      ResponseText: string option
      /// Spec 023 FR-017: Copilot sent it.
      Copilot: bool
      /// The input of the edit has the names of Copilot, whoever sent it.
      CopilotEdit: bool
      /// The path of an edit on Copilot goes up with `..`, as it stands in the call.
      GoesUp: bool
      /// The further files of the same call (a patch, a search in several paths), each as a call of its own.
      Also: Payload list }

let emptyPayload =
    { Event = None; SessionId = None; Cwd = None; ToolName = None; FilePath = None; Command = None
      AgentId = None; AgentType = None; Prompt = None; SentIn = None; Source = None; Notice = None; Operation = None; Later = None; Model = None; GoesOn = false; ToolOk = None
      Contents = []; Edits = []; SearchPath = None; Glob = None; ResponseText = None; Copilot = false; CopilotEdit = false; GoesUp = false; Also = [] }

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

/// The tools whose call changes files. Copilot gives its `apply_patch` the name `Edit`; the own name is read too.
let private isEditCall (tool: string) : bool = List.contains tool [ "Edit"; "Write"; "MultiEdit"; "NotebookEdit"; "apply_patch" ]

/// `p` with what the input of the tool holds under the names of Copilot. They are read whoever seems to have sent it: a field more
/// or less in a payload must not switch a check off.
let private withCopilotNames (o: JsonObject) (p: Payload) : Payload =
    let place (path: string) = try (match p.Cwd with Some c -> Path.GetFullPath(path, c) | None -> path) with _ -> path
    let calls =
        match p.ToolName with
        | Some tool when isEditCall tool ->
            [ for f in CopilotHost.editedFiles o["tool_input"] do
                  { p with
                      ToolName = Some(if f.Content.IsSome then "Write" else "Edit")
                      FilePath = Some(place f.Path)
                      Contents = Option.toList f.Content @ (f.Edits |> List.map snd) @ p.Contents
                      Edits = (f.Edits |> List.map (fun (before, after) -> before, after, false)) @ p.Edits
                      CopilotEdit = true
                      GoesUp = f.Path.Split('/', '\\') |> Array.contains ".." } ]
        | Some "Read" -> [ for path in Option.toList p.SearchPath -> { p with FilePath = Some(place path) } ]
        | Some("Grep" | "Glob") -> [ for path in CopilotHost.searchPaths o["tool_input"] -> { p with SearchPath = Some path } ]
        | _ -> []
    // the names of both in one call: what stands under each
    let isSearch = p.ToolName = Some "Grep" || p.ToolName = Some "Glob"
    let own = if not calls.IsEmpty && (p.FilePath.IsSome || (isSearch && p.SearchPath.IsSome)) then [ p ] else []
    let p = match calls @ own with first :: rest -> { first with Also = rest } | [] -> p
    match o["tool_result"] with
    | :? JsonObject as r -> { p with ResponseText = responseText r; ToolOk = Some(str r "result_type" = Some "success") }
    | _ -> p

/// The payload, and the work that reads the names of Copilot in it: a patch may be long, so the hook does it within its time box.
/// Unparsable or non-object input gives `emptyPayload` (never throws; the work may).
let private readPayload (text: string) : Payload * (unit -> Payload) =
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
              Command =
                (match fromInput "command", fromInput "cwd" with
                 // a tab of the terminal starts in a folder of its own
                 | Some command, Some folder when str o "tool_name" = Some "mcp__terminal__run_in_terminal" && Some folder <> str o "cwd" -> Some $"cd {PipelineHome.quote folder} && {command}"
                 | command, _ -> command)
              AgentId = str o "agent_id"
              AgentType = str o "agent_type"
              Prompt = str o "prompt"
              SentIn = Option.map2 (fun id file -> ({ Prompt = id; File = file }: RunGuard.SentIn)) (str o "prompt_id") (str o "transcript_path") |> Option.filter (fun f -> f.Prompt.Length <= 200 && f.File.Length <= 4096)
              Source = str o "source"
              Notice = str o "notification_type"
              Operation = fromInput "operation"
              Later = fromInput "prompt"
              Model = str o "model"
              GoesOn = [ "background_tasks"; "session_crons" ] |> List.exists (fun f -> match o[f] with :? JsonArray as a -> a.Count > 0 | _ -> false)
              ToolOk = ok
              Contents = contents
              Edits = edits
              SearchPath = fromInput "path"
              // a search by the type of a file, `ts`, is one for `*.ts`
              Glob = fromInput (if str o "tool_name" = Some "Glob" then "pattern" else "glob") |> Option.orElse (fromInput "type" |> Option.filter ((<>) "all") |> Option.map ((+) "*."))
              ResponseText = (match o["tool_response"] with null -> None | r -> responseText r)
              Copilot = CopilotHost.isPayload o
              CopilotEdit = false
              GoesUp = false
              Also = [] }
            |> fun p -> p, fun () -> withCopilotNames o p
        | _ -> emptyPayload, fun () -> emptyPayload
    with _ ->
        emptyPayload, fun () -> emptyPayload

/// Parse the hook JSON. Unparsable or non-object input gives `emptyPayload` (never throws).
let parsePayload (text: string) : Payload =
    let p, whole = readPayload text
    try whole () with _ -> p

// ---------------------------------------------------------------------------
// pre-edit (pure)
// ---------------------------------------------------------------------------

/// Tools that modify files (the PreToolUse matcher installed by T048 names the same set).
let editTools = [ "Edit"; "Write"; "MultiEdit"; "NotebookEdit" ]
let editMatcher = String.Join("|", editTools)

/// Never blocked: tool state, specs and the pipeline's own files (paths are project-relative, `/`).
let exemptPrefixes = LaneOnly.exemptPrefixes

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
        if List.contains name toolOwnedSessionFiles || k.Contains("/runs.archive/") || Protected.isReviewRound k || Protected.isHumanAnswer k then Some "_code_agent/" else None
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
                $"reins: edit of {rel} blocked: it is in the protected area {(guardedArea rel).Value} (tool, engine, git and host state) "
                + "and an agent-step session is in progress; no agent edits it. A gate is answered only with reins step done <session> <gate> --verdict V."
            )
        )
    | Some _ when not i.Tracked -> Some Allow
    | Some rel when i.NoticePending && not (rel.StartsWith("_code_agent/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".agents/", StringComparison.OrdinalIgnoreCase)) ->
        Some(
            Block(
                $"reins: edit of {rel} blocked: a wrong-workspace notice is pending. Ask the human whether this message "
                + "is meant for this project; the human clears it with: reins workspace confirm --reason TEXT"
            )
        )
    | Some rel when exempt rel -> Some Allow
    | _ -> None

let private orchestratorBlock (rel: string) =
    Block(
        $"reins: edit of tracked source {rel} blocked: an agent-step session is in progress and the orchestrator "
        + "does not edit code. Run `reins step next <session>` and dispatch the card to its subagent (FR-026–FR-028)."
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

/// These take a time that grows with the length of the command and not with its square: a check that does not end in time is none.
let private rx (p: string) =
    Text.RegularExpressions.Regex(p, Text.RegularExpressions.RegexOptions.IgnoreCase ||| Text.RegularExpressions.RegexOptions.CultureInvariant ||| Text.RegularExpressions.RegexOptions.NonBacktracking)

/// A `!` may stand before each of these commands: git runs an alias that begins with it in a shell.
/// `reins hook …`, a path ending in `/reins` or `\reins.exe`, quoted or not, anywhere in the command.
/// Also `"hook"` / `'hook'`, and `$(command -v reins) hook` / the backtick form.
let private hookCallRx = rx """(^|[\s;&|()`'"=!])([^\s;&|()`'"]*[/\\])?(?:agentic-tool|reins)(\.exe)?['"`)]*\s+['"]?hook['"]?(\s|$|[;&|)`])"""
/// `dotnet … Agentic.Tool.dll hook` and `dotnet run --project …Agentic.Tool -- hook`.
let private dllHookRx = rx """agentic\.tool(\.dll)?['"`)]*\s+(--\s+)?['"]?hook['"]?(\s|$|[;&|)`])"""
/// Spec 023 FR-001: a call of `claude` with an option that starts, resumes or feeds a session, anywhere in the command (also
/// `npx @anthropic-ai/claude-code -p`): what that session is told would reach our prompt-submit hook as if the human had typed it.
/// `-c` and `-r` count only where `claude` is the first word of a text, since `rg claude -c` is a search.
let private claudeStartRx =
    rx ("""(^|[\s;&|()`'"=!])([^\s;&|()`'"]*[/\\])?claude(-code)?(\.exe|\.cmd)?['"]?\s+([^;&|]*\s)?(-[cd]*p[cd]*|--(print|bg|background|resume|continue))(\s|=|$)"""
        + """|(^|[;&|()`'"!])([^\s;&|()`'"]*[/\\])?claude(-code)?(\.exe|\.cmd)?['"]?\s+(-[^\s;&|]+\s+)*-[cr](\s|$)""")

/// What is text in a command: quoted words, comments, here-documents (also in `"$(cat <<'EOF' …)"`), lists such as `h=(a "b")`.
let private textRx =
    let hereDoc (start: string) = start + """-?[ \t]*(?<q>['"\\]?)(?<end>[A-Za-z_][\w.-]*)(?<rest>[^\n]*)\n(?>[\s\S]*?(?<=\n)[ \t]*\k<end>(?=[ \t]*(?:[\r\n)"'`]|$))|[\s\S]*)"""
    lazy
        (Text.RegularExpressions.Regex(
            """\\.|\$?'(?:(?<=\$')(?:\\.|[^'\\])*|[^']*)(?:'|$)|"(?>(?:\\.|""" + hereDoc """\$\(\s*cat\s*<<""" + """|[^"\\])*)(?:"|$)|(?<![^\s;&|(])#[^\n]*|""" + hereDoc "(?<!<)<<" + """|(?<=\w)=\((?:[^()'"`$]|'[^']*'|"[^"`$]*")*\)""",
            Text.RegularExpressions.RegexOptions.CultureInvariant))

/// Where a command begins, and what may stand before its program.
let private commandHead = """(?:^|[;&|\n`]|(?<!=)\(|(?<![^\s;&|(])\{(?=[ \t]))"""
let private beforeProgram =
    let starters = """env(?:[ \t]+-u[ \t]+\S+|[ \t]+-\S+)*|sudo(?:[ \t]+-[ughpCTDRrtU][ \t]+\S+|[ \t]+-\S+)*|timeout(?:[ \t]+-\S+)*[ \t]+\S+|gh|(?:npx|nohup|caffeinate|time|nice|command(?![ \t]+-v)|exec|setsid|xargs)(?:[ \t]+-\S+(?:[ \t]+\d+)?)*"""
    $"""(?>[ \t]*)(?>(?:(?:do|then|else|\{{)[ \t]+|![ \t]*)*)(?>(?:(?:[a-z_]\w*=\S*|{starters})[ \t]+)*)"""

/// `program` as the first word of a command, with a first argument that is not known to hand no text to a session, or fed by `|` or
/// `<`. Before it may stand a word of the shell, `X=1`, and the programs of the list above, which start another one; more is not seen
/// (FR-003).
let private plainRx (program: string) (harmless: string) =
    let call = $"""{beforeProgram}(?:[^\s;&|()<>`]*[/\\])?{program}(?:@[\w.-]+)?(?:\.exe|\.cmd)?"""
    lazy
        (Text.RegularExpressions.Regex(
            $"""{commandHead}{call}(?:[ \t]*<|[ \t]+(?![;&|)>`]|\d*[<>]|{harmless})\S)|\|{call}(?:[ \t]*\d*>[^;&|\n]*)?(?:$|[\n;&]|[ \t]+\|)""",
            Text.RegularExpressions.RegexOptions.IgnoreCase ||| Text.RegularExpressions.RegexOptions.CultureInvariant))

let private claudePlainRx =
    plainRx "claude(?:-code)?" """(?:--version|-v|--help|-h|logs|stop|doctor|update|upgrade|install|auth|setup-token|agents[^;&|\n]*[ \t]--json|[a-z][\w-]*[ \t]+(?:--help|-h)|mcp(?![ \t]+serve\b)|plugins?(?![ \t]+eval\b))(?:[\s;&|)`]|$)"""

/// The same for `copilot`, whose session has the hooks of this folder too. What starts none is free.
let private copilotStartRx =
    rx """(^|[;&|()`'"!])([^\s;&|()`'"]*[/\\])?copilot(\.exe|\.cmd)?\s+([^;&|]*\s)?(-[pir]|--(prompt|interactive|resume|continue|connect|session-id|acp))(\s|=|$)"""
let private copilotPlainRx =
    plainRx "copilot" """(?:--version|-v|version|--help|-h|help|update|(?:mcp|plugins?)[ \t]+list)(?:[\s;&|)`]|$)"""

let private programRx = rx """\A['"]([^\n]*[/\\])?(claude|claude-code|copilot)(\.exe|\.cmd)?['"]\z"""
let private beginsCommandRx =
    lazy (Text.RegularExpressions.Regex(commandHead + beforeProgram + @"\z", Text.RegularExpressions.RegexOptions.IgnoreCase ||| Text.RegularExpressions.RegexOptions.CultureInvariant))
/// The quoted word begins a command, and is no pattern of a `case`.
let private beginsCommand (c: string) (m: Text.RegularExpressions.Match) : bool =
    let from = max 0 (m.Index - 200)
    beginsCommandRx.Value.IsMatch((if from = 0 then "" else "_") + c.Substring(from, m.Index - from))
    && not (c.Substring(m.Index + m.Length).TrimStart(' ', '\t').StartsWith '|' || c.Substring(m.Index + m.Length).TrimStart(' ', '\t').StartsWith ')')
/// What stands before the text of a shell.
let private shellTextRx = rx """(^|[\s;&|(/])(ba|z|da)?sh([ \t]+-\w+)*[ \t]+-\w*c[ \t]*\z"""

/// The command without its texts, but for the text a shell runs, which stands on a line of its own, and the program in quotes.
/// `keepQuoted`: quoted words stay, but for one that holds a here-document.
let rec private withoutTexts (keepQuoted: bool) (c: string) : string =
    textRx.Value.Replace(c, fun m ->
        match m.Value[0] with
        | '\\' -> m.Value
        | '#' -> ""
        | '<' -> "<<" + m.Groups["rest"].Value.TrimStart('\'', '"') + "\n"
        | '\'' | '"' | '$' when keepQuoted && not m.Groups["end"].Success -> m.Value
        | '\'' | '"' when shellTextRx.IsMatch(c.Substring(max 0 (m.Index - 60), min m.Index 60)) -> "\n" + withoutTexts false (m.Value.Trim(m.Value[0])) + "\n"
        | '\'' | '"' when programRx.IsMatch m.Value && beginsCommand c m -> programRx.Match(m.Value).Groups[2].Value
        | _ -> "_")

let private substitutedRx = rx """[(`!][ \t]*([^\s;&|()`'"]*[/\\])?(claude|copilot)"""

/// Every command of the line only takes words to say or to write down, so a quoted one starts nothing.
let private onlySays (c: string) : bool =
    not (substitutedRx.IsMatch c)
    && (withoutTexts false c).Split([| ';'; '&'; '|'; '\n' |])
       |> Array.forall (fun s -> List.contains (s.Trim().Split([| ' '; '\t' |])[0]) [ ""; "gh"; "br"; "printf"; "echo"; "cd" ])

let private messageRx = rx """[ \t](-[abd-z]*m|--message|--body)[ \t=]*\z"""
/// Without a message that comes as `-m "$(cat <<'EOF' …)"`, when nothing in it is run.
let private withoutMessage (c: string) : string =
    textRx.Value.Replace(c, fun m ->
        if m.Value[0] = '"' && m.Groups["end"].Success && not (substitutedRx.IsMatch m.Value) && messageRx.IsMatch(c.Substring(max 0 (m.Index - 40), min m.Index 40)) then "_" else m.Value)

let private startsClaude (c: string) : bool =
    c.Contains("claude", StringComparison.OrdinalIgnoreCase)
    && ((claudeStartRx.IsMatch(withoutMessage c) && not (onlySays c)) || claudePlainRx.Value.IsMatch(withoutTexts false c))

let private startsCopilot (c: string) : bool =
    c.Contains("copilot", StringComparison.OrdinalIgnoreCase) && ((copilotStartRx.IsMatch(withoutMessage c) && not (onlySays c)) || copilotPlainRx.Value.IsMatch(withoutTexts false c))

let private pipedIntoRx = rx """\A[ \t]*(git|gh|br|cat|tee|head|tail|grep|rg|wc|sort|less)(\s|$)"""
/// The programs that take words to say, to write down or to look for.
let private saysRx = rx """\A[ \t]*(echo|printf|br|cat|tee|grep|egrep|fgrep|rg|gh[ \t]+(pr|issue|release)|git[ \t]+(-C[ \t]+\S+[ \t]+)?(commit|tag|notes|log))(\s|$)"""
/// `"$(cat <<'EOF'`
let private catHeadRx = rx """\A"\$\([ \t]*cat[ \t]*<<-?[ \t]*['"\\]([a-z_][\w.-]*)['"]?[ \t]*\z"""
/// The text is all of it one here-document that nothing reads but `cat`.
let private onlyCats (text: string) : bool =
    match text.Split '\n' |> List.ofArray with
    | head :: body when catHeadRx.IsMatch head ->
        (match body |> List.skipWhile (fun l -> l.Trim() <> catHeadRx.Match(head).Groups[1].Value) with
         | _ :: rest -> String.Join("\n", rest).Trim() = ")\""
         | [] -> false)
    | _ -> false

/// `$_`, the last word of the command before.
let private lastWordRx = rx """\$(_\b|\{_\W)"""
let private againRx = rx """\$(_\b|\{_\W)|\beval\b|\bprintf[ \t]+-v"""

/// The command without the texts that such a program is given. One that the shell reads for commands of its own stays, and so does
/// everything when a program that may run its input is fed.
let withoutSaid (command: string) : string =
    let texts = ResizeArray<string * bool>()
    /// What was said is taken up again, and may be run.
    let isReused = ref false
    let bare =
        textRx.Value.Replace(command, fun m ->
            match m.Value[0] with
            | '\\' -> m.Value
            | '#' -> ""
            | first ->
                let live = Text.RegularExpressions.Regex.Replace(m.Value, @"\\.", "")
                // the mark of a here-document in quotes keeps the shell from reading it
                let isText = first = '\'' || (first = '<' && m.Groups["q"].Value <> "") || onlyCats m.Value
                let isRead = not isText && (live.Contains '`' || live.Contains "$(")
                if not isText && lastWordRx.IsMatch live then isReused.Value <- true
                texts.Add((m.Value, isRead))
                $"\001{texts.Count - 1}\002" + (if first = '<' then m.Groups["rest"].Value.TrimStart('\'', '"') + "\n" else ""))
    let back (saidOnly: bool) (part: string) =
        Text.RegularExpressions.Regex.Replace(part, "\001([0-9]+)\002", fun m -> match texts[int m.Groups[1].Value] with text, isRead when isRead || not saidOnly -> text | _ -> "_")
    let parts = Text.RegularExpressions.Regex.Split(bare, @"(\|\|?|[;&\n])")
    let feeds = parts |> Array.pairwise |> Array.exists (fun (a, b) -> a = "|" && not (pipedIntoRx.IsMatch b))
    if feeds || isReused.Value || againRx.IsMatch bare || command.Contains '\001' || bare.IndexOfAny [| '('; '`' |] >= 0 then command
    else parts |> Array.map (fun part -> back (saysRx.IsMatch part && not (part.Contains "--pre" || part.Contains "--hostname-bin")) part) |> String.concat ""

/// X8: the argument-list form of a script (`['reins', 'hook', …]`).
let private listHookRx = rx """(?:agentic-tool|reins)(\.exe)?['"]\s*,\s*['"]hook['"]"""
/// X8: the state directory through its variable or a glob over its name.
let private stateVarRx = rx """([$%]\{?(env:)?AGENTIC_PIPELINE_HOME)|(\.agentic[-_a-z]*[*?\[])"""

/// Another folder of state or of chats, and a call of reins after it.
let private homeSetRx = rx """(?:(?:^|[\s;&|()`'"])|\$env:)(?:AGENTIC_PIPELINE_HOME|CLAUDE_CONFIG_DIR|HOME|USERPROFILE)\s*=[^=]"""
let private callRx = rx """(?:^|[\s;&|()`'"/\\])(?:agentic-tool|reins|agentic\.tool\.dll)(?:\.exe)?['"]?\s"""

/// The variable stands before a command that is not reins, and is for that one alone. Only for these programs: with others, and with
/// brackets or an input, it can hold for what follows.
let private isSetForAnother (c: string) : bool =
    let isGiven (w: string) = Text.RegularExpressions.Regex.IsMatch(w, @"\A[A-Za-z_]\w*=")
    c.IndexOfAny("(){}`<".ToCharArray()) < 0
    && Secrets.commandSegments c
       |> List.forall (fun words ->
           let text = String.Join(" ", words) + " "
           not (homeSetRx.IsMatch text)
           || (not (callRx.IsMatch text)
               && (match words |> List.skipWhile (fun w -> w = "env" || isGiven w) with
                   | program :: _ when words.Length > 1 && (words.Head = "env" || isGiven words.Head) -> List.contains program [ "dotnet"; "npm"; "npx"; "node"; "python"; "python3"; "pytest"; "make"; "cargo"; "go"; "git" ]
                   | _ -> false)))

/// P1/P4: commands only the human runs while an agent-step session is in progress: they accept files agents wrote
/// (`--retry` takes the baselines again, `--accept-dirty` takes over changes in a repo, `--share-folder` lets two sessions work in one folder), change which repos are checked, or write the installation (the tool's own writes count as the tool's).
let private humanOnlyRx =
    rx """(^|[\s;&|()`'"=!])([^\s;&|()`'"]*[/\\])?(?:(?:agentic-tool|reins|agentic\.tool\.dll)(\.exe)?['"]?\s+(?:--\s+)?|agentic\.tool(?:\.exe['"]?\s+(?:--\s+)?|\s+--\s+))((apply|update|install|sync)(\s|$|[;&|)])|step\s+override\b|step\s+close\b|step\s+forget\b|workspace\s+confirm\b|owner\s+(accept-unknown|approve-reason)\b|review\s+triage\b|review\s+verdict\b[^;&|]*\s['"]?(approved|changes_requested)\b|skills\s+(add|bind|remove|update)\b|repos\b[^;&|]*\s['"]?(add|remove)\b|step\s+next\b[^;&|]*\s['"]?--(retry|accept-protected|accept-dirty|share-folder)\b)"""

/// `review triage <session> list` decides nothing: free, when nothing but the end of the command follows.
let private triageListRx = rx """\breview\s+triage\s+[\w.-]+\s+list[ \t]*(?<end>$|[;&|)\n])"""
let private isHumanOnly (c: string) : bool = humanOnlyRx.IsMatch(triageListRx.Replace(c, "review findings list${end}"))

/// Words handed to `reins` from somewhere else: which ones is not known here.
let private xargsRx = rx """\bxargs\b[^;&|\n]*(?:agentic[-.]tool|reins)\b"""

/// A command as the shell reads its words: quotes and backslashes taken away, so `reins 'repos' remove` and
/// `--accept-dir""ty` are the words they become. An operator inside quotes is text (`_`).
let private asWords (command: string) : string =
    let sb = Text.StringBuilder()
    let mutable q = '\000'
    let mutable i = 0
    while i < command.Length do
        let ch = command[i]
        if ch = '\\' && q <> '\'' && i + 1 < command.Length then
            (match command[i + 1] with
             | ';' | '&' | '|' -> sb.Append '_' |> ignore
             | next -> sb.Append next |> ignore)
            i <- i + 1
        elif q <> '\000' && ch = q then q <- '\000'
        elif q = '\000' && (ch = '\'' || ch = '"') then q <- ch
        elif q = '\000' && ch = '$' && i + 1 < command.Length && (command[i + 1] = '\'' || command[i + 1] = '"') then ()
        elif q <> '\000' && (ch = ';' || ch = '&' || ch = '|' || ch = '\n') then sb.Append '_' |> ignore
        else sb.Append ch |> ignore
        i <- i + 1
    sb.ToString()

let private quotedRx = rx "'[^']*'|\"[^\"]*\""

/// A path as the shell reads it in `folder`; None when that is not known.
let private pathFrom (folder: string option) (path: string) : string option =
    try
        if path = "~" || path.StartsWith "~/" then Some(Environment.GetFolderPath Environment.SpecialFolder.UserProfile + path.Substring 1)
        elif Path.IsPathRooted path then Some path
        else folder |> Option.map (fun f -> Path.GetFullPath(Path.Combine(f, path)))
    with _ -> None

/// The commands of a text, each with the folder it runs in: `cd X` before it counts. A `cd` itself is that folder and no words.
let private inFolders (cwd: string option) (command: string) : (string option * string list) list =
    Secrets.commandSegments command
    |> List.mapFold (fun from seg ->
        match seg with
        | "cd" :: rest ->
            let into = rest |> List.tryFind (fun w -> not (w.StartsWith '-')) |> Option.bind (pathFrom from)
            (into, []), (into |> Option.orElse from)
        | _ -> (from, seg), from) cwd
    |> fst

/// P3 (X5): the sessions a Bash command drives with `reins step next <session>`, each with its folder. Also `reins review parts
/// <session>`: the chat that shows the files is the one that may answer (spec 022), and `reins review answer <session>`, which may give
/// it questions for the human. Seen are options in any order, a quoted name, `dotnet … Agentic.Tool.dll`, a shell's `-c`, `eval` and
/// `$(…)`; not a name in a variable, and nothing that is only text or help.
let sessionsDriven (cwd: string option) (command: string) : (string * string option) list =
    let isTool (w: string) = List.contains (Secrets.cmdName w) [ "reins"; "agentic-tool"; "agentic.tool"; "agentic.tool.dll" ]
    let isText (w: string) = List.contains (Secrets.cmdName w) [ "echo"; "printf"; "grep"; "egrep"; "fgrep"; "rg"; "git"; "gh"; "br" ]
    let rec session (args: string list) =
        match args with
        | ("--target" | "--spec" | "--retry" | "--round") :: _ :: rest -> session rest
        | a :: rest when a.StartsWith '-' -> session rest
        | a :: _ when Text.RegularExpressions.Regex.IsMatch(a, @"^\w[\w.-]*$") -> Some a
        | _ -> None
    let rec call (folder: string option) (words: string list) =
        match words with
        | w :: "--" :: rest when isTool w -> call folder (w :: rest)
        | w :: ("step" :: "next" :: args | "review" :: ("parts" | "answer") :: args) when isTool w ->
            if args |> List.exists (fun a -> a = "--help" || a = "-h") then None
            else
                let target = args |> List.pairwise |> List.tryPick (fun (a, b) -> if a = "--target" then Some b else None)
                session args |> Option.map (fun s -> s, (match target with Some t -> pathFrom folder t | None -> folder))
        | _ :: rest -> call folder rest
        | [] -> None
    let isCode (option: string) = option = "eval" || (option.StartsWith '-' && option.EndsWith 'c' && option.Length < 6)
    let rec within (depth: int) (cwd: string option) (text: string) : (string * string option) list =
        [ for folder, words in inFolders cwd (withoutTexts true text) do
              let onlyText = words.IsEmpty || isText words.Head
              if not onlyText then yield! Option.toList (call folder words)
              // a quoted word that is run
              if depth < 3 then
                  for before, word in List.pairwise ("" :: words) do
                      if word.Contains ' ' then
                          if not onlyText && isCode before then yield! within (depth + 1) folder word
                          else
                              match word.IndexOf("$(", StringComparison.Ordinal) with
                              | -1 -> ()
                              | at -> yield! within (depth + 1) folder (word.Substring(at + 2)) ]
    if [ "next"; "parts"; "answer" ] |> List.exists command.Contains then
        // no command names more; each is a file to write
        within 0 cwd (Secrets.joinedLines command) |> List.distinct |> List.truncate 20
    else []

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
/// tool (only the host may), starts or feeds a Claude Code session, or names the per-user state directory (the run
/// locks, gate ledgers and recorded human answers). A heuristic on the command text: a script file that does the same
/// is not seen.
let bashGuardHit (stateSpellings: string list) (command: string) : string option =
    // in one plain search, echo or commit message only an unquoted path counts
    let c = if Secrets.isOnlyText command then quotedRx.Replace(command, "''") else Secrets.joinedLines command
    if c.Trim() = "" then None
    elif hookCallRx.IsMatch c || dllHookRx.IsMatch c || listHookRx.IsMatch c then
        Some "it runs an reins hook; only the host runs hooks (the prompt-submit hook records the human's gate answers)"
    elif startsClaude c then
        Some "it starts, resumes or feeds a Claude Code session, and what that session is told would reach the prompt-submit hook as the human's (free are claude --version, --help, doctor, logs, stop, claude agents --json, claude mcp and claude plugin)"
    elif startsCopilot c then
        Some "it starts or resumes a session of Copilot, which could answer or edit with other rights than its card has; only the exact command of an open card starts one, dispatch.command unchanged and nothing around it (free are copilot --version, --help, help, update, mcp list and plugin list). When that command is refused too, the card has another one now, or what reins noted of it is gone: run reins step next <session> again and take the command it gives"
    elif Secrets.writesNamed "pipeline.manifest.json" c then
        Some "it writes pipeline.manifest.json, which only the human changes while a run is open (reading it is free)"
    elif xargsRx.IsMatch c then Some "it hands words to reins through xargs, and which ones is not known here"
    elif isHumanOnly c || isHumanOnly (asWords c) then
        Some "it is a human-only command while an agent-step session is in progress (--retry, --accept-protected, --accept-dirty, --share-folder, step override, step close, step forget, workspace confirm, owner accept-unknown, owner approve-reason, review triage (its list is free), review verdict approved or changes_requested, skills add/bind/remove/update, repos add/remove, apply, update, install and sync accept or install files an agent could have written, answer a review, change which repos are checked, let two sessions work in one folder, or end a session); the human runs it in a terminal"
    elif Secrets.writesReviewRound c then
        Some "it writes into the folder of a review round (_code_agent/<session>/review/round-<n>/) or what the human answered (review/owner/reasons/, requests.json, accepted-unknown.json, prior-work/answer.json), which only reins writes; reading it is free, a finding is stored with reins review findings add, and a reason or a decision is given by the human"
    elif (let m = homeSetRx.Match c in m.Success && callRx.IsMatch(c, m.Index)) && not (isSetForAnother c) then
        Some "it runs reins with another AGENTIC_PIPELINE_HOME, CLAUDE_CONFIG_DIR or HOME, and then reins finds neither the open run nor the chats; when the variable is for another command, run reins in a call of its own"
    elif stateVarRx.IsMatch c then
        Some "it names the per-user run state (AGENTIC_PIPELINE_HOME or a glob over .agentic-pipeline: run locks, gate ledgers, recorded human answers), which only the tool writes"
    else
        match stateSpellings |> List.tryFind (fun s -> c.Contains(s, StringComparison.OrdinalIgnoreCase)) with
        | Some s -> Some $"it names the per-user run state ({s}: run locks, gate ledgers, recorded human answers), which only the tool writes"
        | None -> None

/// G3: how the human ends the sessions that keep the guard on (an abandoned one too), for the block messages. Each is what
/// `step close` takes: the session, with `--target` when it works in another folder of the workspace.
let closeHint (sessions: string list) =
    match sessions with
    | [] -> "to end an abandoned session the human runs reins step close <session> in a terminal"
    | ss -> $"""guarded session(s): {String.Join(", ", ss)}; to end an abandoned one the human runs in a terminal: {String.Join(" ; ", ss |> List.map (fun s -> $"reins step close {s}"))}"""

let bashBlockMessageFor (sessions: string list) (why: string) =
    $"reins: Bash command blocked: {why} (a check on the command text). {Secrets.onlyTextHint} An agent-step session is in progress; a gate is answered only by the human, in the chat or signed in a terminal, then reins step done <session> <gate> --verdict V. {closeHint sessions}."

let bashBlockMessage (why: string) = bashBlockMessageFor [] why

// ---------------------------------------------------------------------------
// Secret leak protection (spec 019; pure). Active in every project with the hooks installed, whether or not a session
// is in progress; silent unless they block. Messages name the rule and the line, never the value.
// ---------------------------------------------------------------------------

let private falsePositiveHint =
    "If it is a false positive, the human allowlists it: a gitleaks:allow comment on that line (one the agent adds itself does not count), or orchestration.secrets.allow in pipeline.manifest.json followed by reins secrets accept in a terminal."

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
            $"reins: edit of {display} blocked: the gitleaks allowlist files (.gitleaksignore, .gitleaks.toml) are the human's; "
            + "only the human edits them, in an editor or a terminal. If a finding is a false positive, tell the human which file, line and rule."
        )
    elif manifestSecretsChanged then
        Block(
            $"reins: edit of {display} blocked: it changes orchestration.secrets (protected files, readable files, allow list), "
            + "which only the human changes, in an editor or a terminal."
        )
    elif not hits.IsEmpty then
        Block(
            $"reins: edit of {display} blocked: the new text contains what looks like a secret ({Secrets.describeHits hits} of the new text). "
            + "Never write a secret into a file: the program reads it at run time from an environment variable or a secret store, and the file names the variable. "
            + falsePositiveHint
        )
    else Allow

let private unclearManifestEdit (display: string) : Decision =
    Block(
        $"reins: edit of {display} blocked: it cannot be told whether it changes orchestration.secrets, which only the human changes. "
        + "The old lines must stand in the file exactly once: copy them as they are, blanks included, with enough lines around them."
    )

/// pre-read: a protected secret file named by Read `file_path`, Grep/Glob `path`, or a Grep `glob` aimed at secret files.
/// `isProtected`: the path check (the IO-aware `Secrets.protectedReadOf` in the hook; the name rules in tests).
let preReadDecisionWith (cfg: Secrets.Config) (isProtected: string -> string option) (tool: string option) (filePath: string option) (searchPath: string option) (glob: string option) : Decision =
    let msg (what: string) (g: string) =
        Block(
            $"reins: {what} blocked: it is a protected secret file ({g}); its values must not enter the conversation. "
            + "To learn which settings exist, read the example file (such as .env.example) or ask the human; the program reads the values at run time. "
            + "The human can make a file readable with orchestration.secrets.readable_files in pipeline.manifest.json, then reins secrets accept in a terminal."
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

/// pre-bash: `reins secrets accept` (human-only, always), an answer to a review that is not the chat's, `reins worktree remove` (the same: the locks that turn the other
/// guard on lie in the copy, not here), a literal secret in the command text, a command that
/// prints secret material, a commit that skips the pre-commit scan, or a write to the gitleaks allowlist files.
/// `isProtected`: the path check for files read now (IO-aware in the hook).
let bashSecretDecisionWith (cfg: Secrets.Config) (isProtected: string -> string option) (command: string) : Decision =
    let hits = Secrets.scanWith cfg None (fun _ -> false) command
    if Secrets.runsSecretsAccept command then
        Block(
            "reins: Bash command blocked: reins secrets accept is a human-only command (it puts the edited .gitleaks.toml, .gitleaksignore and orchestration.secrets into effect); "
            + "the human runs it in a terminal. If a finding is a false positive, tell the human which file, line and rule. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsPriorWorkAnswer command then
        Block(
            "reins: Bash command blocked: reins prior-work answer is a human-only command (the human decides what happens to a request that repeats or contradicts earlier work: stop, extend or proceed); "
            + "show the human the earlier work the gate lists and let them run it in a terminal. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsWorktreeRemove command then
        Block(
            "reins: Bash command blocked: reins worktree remove is a human-only command (it takes the copy of a session away, with its folder); "
            + "the human runs it in a terminal. reins worktree add and list are free to use. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsKeyChange command then
        Block(
            "reins: Bash command blocked: reins key add, remove and reset are human-only commands (these keys prove that an answer is the human's); the human runs them in a terminal. reins key list is free to use. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsLaneOnly command then
        Block(
            "reins: Bash command blocked: reins lane-only on, off, bypass and end are human-only commands (they decide whether a chat may change files without a lane); the human runs them in a terminal. reins lane-only show is free to use. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsPace command && Secrets.runsPace (withoutSaid command) then
        Block(
            "reins: Bash command blocked: reins pace is a human-only command (it shows and changes what reins keeps of how fast the human answers, which is for nobody else); the human runs it in a terminal. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsSigned command then
        Block(
            "reins: Bash command blocked: an answer with --sign is the human's, who signs it in a terminal of their own. Tell the human the command and wait. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsReviewAnswer command then
        Block(
            "reins: Bash command blocked: the answer to a review is the human's. An agent may only run reins review answer <session> [--round N], alone, with no file, no input and nothing around it: it takes the answer the human typed in the chat. "
            + "Show the files with reins review parts <session> and wait for the human's message. "
            + Secrets.onlyTextHint
        )
    elif Secrets.runsReviewMore command then
        Block(
            "reins: Bash command blocked: reins review more is a human-only command (it allows a review round after the limit); the human runs it in a terminal. "
            + Secrets.onlyTextHint
        )
    elif not hits.IsEmpty then
        Block(
            $"reins: Bash command blocked: the command text contains what looks like a secret ({Secrets.describeHits hits}). "
            + "Never put a secret in a command: it is kept in the transcript and in shell history. Let the program read it from an environment variable or a secret store, or ask the human to run the command in a terminal."
        )
    else
        match Secrets.printsSecretWith isProtected (Secrets.protectedFileOf cfg) command with
        | Some why ->
            Block(
                $"reins: Bash command blocked: it would print secret material into the conversation ({why}). "
                + "Use the secret without printing it (the program reads it from the environment or the file itself), or ask the human to run the command in a terminal."
            )
        | None ->
            match Secrets.skipsPreCommit command with
            | Some why ->
                Block(
                    $"reins: Bash command blocked: it skips the git pre-commit secret scan ({why}). "
                    + "Commit without it; if the scan reports a false positive, the human allowlists it (.gitleaksignore or .gitleaks.toml)."
                )
            | None ->
                match Secrets.writesAllowlist command with
                | Some f -> Block($"reins: Bash command blocked: it writes {f}, a gitleaks allowlist file that only the human edits.")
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
            $"reins: your message was not sent: it contains what looks like a secret ({Secrets.describeHits hits}). "
            + "A secret in the chat is stored in the transcript and sent to the model. Remove it and send the message again; to point at a value, name the environment variable or the secret store entry instead. "
            + "If it is a false positive, add gitleaks:allow on that line, or an entry under orchestration.secrets.allow in pipeline.manifest.json and then run reins secrets accept in a terminal. "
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
            $"reins: the output of {tool} contains what looks like a secret ({rulesText}). Do not repeat it, do not write it into any file, handoff, summary, commit or message, "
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
/// runs probes (a probe may take 15 s); a missing status file asks for `reins tools check`.
let toolSummary (checkedAt: string option) (tools: (string * string * string) list) : string =
    match checkedAt with
    | None -> "reins: no tool status yet; run: reins tools check"
    | Some at ->
        let failed need = tools |> List.filter (fun (_, n, s) -> n = need && s <> "ok") |> List.map (fun (id, _, s) -> $"{id} ({s})")
        let req = failed "required"
        let opt = failed "optional"
        let okCount = tools |> List.filter (fun (_, _, s) -> s = "ok") |> List.length
        let list xs = if List.isEmpty xs then "none" else String.Join(", ", xs)
        let head = if req.IsEmpty then "reins: tools" else "reins: REQUIRED TOOL FAILED —"
        $"{head} ok {okCount}/{tools.Length}; required failed: {list req}; optional failed: {list opt} (checked {at}; refresh: reins tools check)"

// ---------------------------------------------------------------------------
// IO
// ---------------------------------------------------------------------------

/// Time box for one hook (the installed hook timeout is longer, so the host never kills us first).
let timeBoxMs = 4000

let private tryObj = Settings.tryParseObject

/// The project of a hook call: walk up from `cwd` (else `opened`, the folder the chat was opened in, else the process cwd) to
/// the directory that holds pipeline.manifest.json. A shell that stands in a linked repo can name its real folder, which has
/// no workspace above it, or the one of another setup: then the project of `opened` counts, when it lists that repo.
let findProjectFrom (opened: string option) (cwd: string option) : string option =
    let rec up (d: DirectoryInfo | null) =
        match d with
        | null -> None
        | d when File.Exists(Path.Combine(d.FullName, "pipeline.manifest.json")) -> Some d.FullName
        | d -> up d.Parent
    let above (dir: string) = try up (DirectoryInfo(dir)) with _ -> None
    let found = above (cwd |> Option.orElse opened |> Option.defaultValue (Directory.GetCurrentDirectory()))
    match cwd, opened |> Option.bind above with
    | Some here, Some project when found <> Some project ->
        let real = try PathSafety.onDiskCase (PathSafety.realPath here) with _ -> here
        if (Repos.throughLink (Repos.linked project) real).IsSome then Some project else found
    | _ -> found

/// `findProjectFrom` with $CLAUDE_PROJECT_DIR.
let findProject (cwd: string option) : string option =
    findProjectFrom (Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR") |> Option.ofObj |> Option.filter (fun s -> s <> "")) cwd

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
/// a run lock the tool has not recorded completed, superseded or released (project files can never switch this off), in
/// this folder, in the workspace it is a copy of and in every other copy of it (spec 021): `closeHint` tells how to end them.
/// Only when there is none, today's project-file reading as well (a run without a lock, which can only switch the
/// guard on; a legacy run keeps it off).
let guardSessions (project: string) : string list =
    let own = RunGuard.projectId project
    let entry (folder: string, session: string, _: string) =
        if RunGuard.projectId folder = own then session else $"{session} --target {PipelineHome.quote folder}"
    match RunGuard.openLocksAround project |> List.map entry |> List.distinct with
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
        let real = canon full
        let rel = Path.GetRelativePath(canon project, real)
        if rel = "." then None
        // a file of a linked repo has its path in the workspace, however the call names it
        elif rel.StartsWith("..") || Path.IsPathRooted(rel) then Repos.throughLink (Repos.linked project) real
        else Some(rel.Replace('\\', '/'))
    with _ -> None

/// Spec 021 FR-013: decided in the listed repo that holds the file, else in the workspace's own repository. A listed repo
/// that cannot be read counts as tracking the file: the edit is then judged, not waved through.
let private isTracked (project: string) (rel: string) : bool =
    match Repos.repoOf project (Repos.read project).Repos rel with
    | Some repo ->
        let folder = Repos.folderOf project repo
        let inside = Path.GetRelativePath(folder, Path.Combine(project, rel)).Replace('\\', '/')
        match Repos.runGit folder [ "--literal-pathspecs"; "ls-files"; "-z"; "--"; inside ] 2500 with
        | Ok listed -> listed <> ""
        | Error _ -> true
    | None ->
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

/// What the checks of the next session trust (`Secrets.writesRunState`) is closed at all times, not only while a run is open.
let private stateBlock (what: string) =
    $"reins: {what} the per-user state (runs/ or config.toml: run locks, the human's answers and the keys that sign them, the journal of the tool's writes, the accepted allowlist). Only reins writes there; a gate is answered only by the human, in the chat or signed in a terminal, and secrets accept is the human's in a terminal. While no session has an open run, plain commands may read it: cat, ls, grep or jq, with the path written out and no output into a file."

/// Spec 022: the decision records of the human (`Secrets.isDecisionRecord`) are closed at all times too.
let private recordBlock (what: string) =
    $"reins: {what} the decision records (gate-decisions/, in the git folder or in .agents/), or take away or replace the folder they lie in. They say what the human answered and signed, and only reins writes there. To read them: reins gates decisions, or one plain cat, ls or grep of the folder. To copy the content of a folder into the project, name what goes in, for example cp -R FOLDER/* . and then each file whose name begins with a dot."

/// Spec 022 FR-033.
let private paceBlock (what: string) =
    $"reins: {what} what reins keeps of how fast the human answers (runs/pace/ in the per-user state). It is the human's own and enters no conversation; the human sees it with reins pace in a terminal. Name the one file or folder of the state you need, not one that holds all of it."

/// The pattern of a search can match a file of `Pace`. What is not read here can.
let rec private mayMatchPace (glob: string) : bool =
    if glob.Contains ',' && not (glob.Contains '{') then glob.Split ',' |> Array.exists (fun g -> mayMatchPace (g.Trim())) else
    let last = glob.Substring(glob.LastIndexOf '/' + 1)
    let braces = Text.RegularExpressions.Regex.Escape(last).Replace("\\*", ".*").Replace("\\?", ".").Replace("\\{", "(?:").Replace("}", ")").Replace(",", "|")
    last = "" || glob.StartsWith '!' || glob.IndexOfAny [| '['; ' '; '\\' |] >= 0
    || (try "x.json" :: Secrets.paceNames |> List.exists (fun name -> Text.RegularExpressions.Regex.IsMatch(name, $"\\A(?:{braces})\\z", Text.RegularExpressions.RegexOptions.IgnoreCase)) with _ -> true)

/// The file is of `Pace`, or a search of this folder with this pattern gets into it.
let private leadsToPace (isSearch: bool) (glob: string option) (path: string) : bool =
    let pace = Path.Combine(Registry.userRunsDirectory (), "pace")
    underStateDir pace path || (isSearch && underStateDir path pace && glob |> Option.forall mayMatchPace)

/// Spec 022 step 5a (Q25).
let private codeBlock (what: string) (sessions: string list) =
    $"reins: {what}. Claude Code and Copilot take code from there (mods, plugins, skills, extensions, hooks) and run it in the chats of the human with all of the human's rights. It could also send a message as if the human had typed it, and with such a message a gate is answered. So no agent writes there while a run is open; reading it and running the script of a skill are free. When it is wanted, the human does it, or it waits until the run is over. {closeHint sessions}"

/// Spec 022, Q25: the files of the chats.
let private chatBlock (what: string) (sessions: string list) =
    $"reins: {what}. Claude Code keeps its chats there, and by them reins tells who sent a message: whoever writes there can make an answer look like the human's. So no agent writes there while a run is open; reading is free, and so are the memory folders beside them. {closeHint sessions}"

/// `claude plugin` with a word that brings code in or switches it on. That of Copilot is refused with the starts of Copilot.
let private installsPluginRx =
    lazy
        (Text.RegularExpressions.Regex(
            $"""{commandHead}{beforeProgram}(?:[^\s;&|()<>`]*[/\\])?claude(?:\.exe|\.cmd)?[ \t]+plugins?[ \t]+(?:install|i|enable|update|init|configure|marketplace[ \t]+(?:add|update))(?=[\s;&|)`]|$)(?![^;&|\n]*[ \t](?:--help|-h)(?:[\s;&|)`]|$))""",
            Text.RegularExpressions.RegexOptions.IgnoreCase ||| Text.RegularExpressions.RegexOptions.CultureInvariant))

let private writesCode (cwd: string option) (projects: string list) (command: string) : bool =
    projects |> List.exists (fun project -> Secrets.writesInto (CodePlaces.isNamedIn project) (CodePlaces.isIn project) cwd command)
    || installsPluginRx.Value.IsMatch(withoutTexts false command)

let private inRunState (file: string) : bool =
    underStateDir (Registry.userRunsDirectory ()) file || underStateDir (Path.Combine(Registry.registryDirectory (), "config.toml")) file

/// G2 (pure): a tool-owned file under `_code_agent/` (run records, cards, briefs, events, archived runs) is blocked for
/// the edit tools in the same states as the Bash guard (in progress, failed or aborted), not only while in progress.
let toolOwnedEditBlock (rel: string option) (guardSessions: string list) : Decision option =
    match rel with
    | Some r when not guardSessions.IsEmpty && guardedArea r = Some "_code_agent/" ->
        Some(
            Block(
                $"reins: edit of {r} blocked: it is a file only reins writes (_code_agent/ run records, cards, briefs, events, archived runs, review rounds, the human's reasons and answers) "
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
        // Copilot takes a patch whose old lines differ in blanks from those of the file, or that has none
        let unclear =
            isManifest && p.CopilotEdit && p.ToolName = Some "Edit"
            && (let now = (defaultArg current.Value "").Replace("\r\n", "\n")
                let once (old: string) =
                    let at = now.IndexOf(old, StringComparison.Ordinal)
                    old <> "" && at >= 0 && now.IndexOf(old, at + 1, StringComparison.Ordinal) < 0
                p.Edits.IsEmpty || p.Edits |> List.exists (fun (old, _, _) -> not (once old)))
        let manifestChanged =
            isManifest
            && (let before = if p.CopilotEdit then (defaultArg current.Value "").Replace("\r\n", "\n") else defaultArg current.Value ""
                let after =
                    match p.ToolName, p.Contents with
                    // a file that goes away, or an empty one, has no settings
                    | Some "Write", c :: _ when p.CopilotEdit && c.Trim() = "" -> "{}"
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
        match (if unclear then unclearManifestEdit display else secretEditDecision display (Secrets.isAllowlistFile file) manifestChanged hits) with
        | Block _ as d ->
            match withAllowlistNote (Secrets.allowlistNote project) d with
            | Block msg -> Some { Out = ""; Err = msg; Code = 2 }
            | Allow -> None
        | Allow -> None
    | _ -> None

/// The chat is the session of a card (spec 023 FR-002), also of one that is closed.
let private isCardChat (project: string) (p: Payload) : bool = p.SessionId |> Option.exists (StepSessions.isCardChat project)

/// What this chat was, when it is the session of a card no more.
let private lostCard (project: string) (chat: string) : string =
    match StepSessions.ofChat project chat with
    | b :: _ ->
        let was = if b.Refused then "was started for" else "was the session of"
        $"{was} card {b.Key} of session {b.Session}, and does not have it (the card is done, has another session, or works in {b.Folder})"
    | [] -> "was the session of a card that it does not have any more (its run was put away, or the record of it cannot be read)"

let private isHandoff (rel: string) : bool =
    let k = HandoffRules.pathKey rel
    k.StartsWith("_code_agent/", StringComparison.Ordinal) && k.EndsWith("/handoff.json", StringComparison.Ordinal)

/// The file is named inside the workspace and does not lie in the repo that its name says: a listed one, or the workspace outside
/// of them. `step done` compares each repo for itself.
let private leadsOut (project: string) (file: string) : bool =
    try
        let file, given, home = Path.GetFullPath file, Path.GetFullPath project, PathSafety.realPath project
        let named = if PathSafety.isUnder given file then Path.GetFullPath(Path.Combine(home, Path.GetRelativePath(given, file))) else file
        // the real folder of a linked repo is its place in the workspace
        let named =
            if PathSafety.isUnder home named then named
            else match Repos.throughLinkAsNamed (Repos.linked project) named with Some rel -> Path.GetFullPath(Path.Combine(home, rel)) | None -> named
        if not (PathSafety.isUnder home named) then false
        else
            let folders = home :: [ for r in (Repos.read project).Repos -> Path.GetFullPath(Repos.folderOf home r) ] |> List.map (fun f -> f, PathSafety.realPath f)
            let deepest (key: string * string -> string) (path: string) =
                folders |> List.filter (fun f -> PathSafety.isUnder (key f) path) |> List.sortByDescending (fun f -> (key f).Length) |> List.tryHead |> Option.map snd
            deepest fst named <> deepest snd (PathSafety.realPath named)
    // a loop of links leads nowhere
    with _ -> true

// Spec 025: it looks at what the rules of a run let through, and only while there is no run.

/// A run on agent steps or a legacy one is in progress in this folder: there the rules of 014 and 023 decide alone (FR-006).
let private runsIn (folder: string) : bool = sessionKinds folder |> List.exists (fun (_, kind) -> kind <> Steps.NotInProgress)

/// The project in which this call needs a lane: the rule is on, and no run is in progress there or in the folder the chat was opened in
/// (an agent of a run may stand in a worktree of its own).
let private laneRule (p: Payload) : string option =
    findProject p.Cwd |> Option.filter (fun project -> LaneOnly.isOn project && not ([ project; defaultArg (findProject None) project ] |> List.distinct |> List.exists runsIn))

let private laneBlock (project: string) (p: Payload) (what: string) : HookResult =
    match LaneOnly.standing ChatOrigin.waitMs project p.SessionId with
    | Ok() -> ok0
    // it was the session of a card, and it opens no session of its own
    | Error _ when isCardChat project p && (StepSessions.worksOn project p.SessionId p.Cwd).IsNone ->
        { Out = ""; Err = $"reins: {what}: no run is in progress, and this chat {lostCard project p.SessionId.Value}. Do not go on with it here: say so to the human and stop."; Code = 2 }
    | Error why -> { Out = ""; Err = LaneOnly.blockMessage project (not p.Copilot) p.SessionId why what; Code = 2 }

/// The file of a call by its full path.
let private fullPath (project: string) (p: Payload) (file: string) : string =
    if Path.IsPathRooted file then file else Path.Combine(defaultArg p.Cwd project, file)

/// The path of a file as named in the workspace, when changing it needs a lane.
let private laneFile (project: string) : bool -> string -> string option =
    let place = LaneOnly.placeIn project
    fun orFolder file ->
        place file
        |> Option.filter (fun f -> LaneOnly.needsLane orFolder f && (f.Home = project || not (runsIn f.Home)))
        |> Option.map (fun f -> if f.Rel = "" then "the workspace folder" else f.Rel)

let private laneEdit (p: Payload) : HookResult =
    let isRename = p.ToolName = Some "lsp" && p.Operation = Some "rename"
    if not (isRename || p.ToolName |> Option.exists isEditCall) then ok0
    else
        match laneRule p with
        | Some project when not (LaneOnly.isFree project p.SessionId) ->
            match p.FilePath with
            | Some file when not isRename ->
                match laneFile project false (fullPath project p file) with
                | Some rel -> laneBlock project p $"edit of {rel} blocked"
                | None -> ok0
            | _ -> laneBlock project p "edit blocked, and which files it changes cannot be told from the call"
        | _ -> ok0

let private laneBash (p: Payload) : HookResult =
    let shut (why: string) = { Out = ""; Err = $"reins: {why}"; Code = 2 }
    match p.ToolName, p.Command with
    // FR-011: also while a run is in progress; the words would hold after it
    | Some("CronCreate" | "ScheduleWakeup" as tool), _ when p.Later |> Option.exists LaneOnly.holdsOff && findProject p.Cwd |> Option.exists LaneOnly.isOn ->
        shut $"{tool} blocked: its prompt would come back into a chat as a message, and it holds `reins off`. Only the human types that."
    | Some("Bash" | "Monitor" | "mcp__terminal__run_in_terminal"), Some command when not (Secrets.isOnlyText command) ->
        let c = Secrets.joinedLines command
        if LaneOnly.holdsOff c && (startsClaude c || startsCopilot c) && findProject p.Cwd |> Option.exists LaneOnly.isOn then
            shut "Bash command blocked: it starts or feeds a chat, and it holds `reins off`. Only the human types that."
        else
            match laneRule p with
            | Some project when not (LaneOnly.isFree project p.SessionId) ->
                let needs = laneFile project
                let seen = Collections.Generic.Dictionary<string, string option>()
                let clock = Diagnostics.Stopwatch.StartNew()
                let hit (path: string) : string option =
                    match seen.TryGetValue path with
                    | true, known -> known
                    | _ ->
                        // a command that names many files must not use up the time of the hook: what is not looked at counts
                        let found = if clock.ElapsedMilliseconds > 1500L then Some path else needs true path
                        seen[path] <- found
                        found
                // a text in a script is a file when it is there, or when its folder is
                let isNamed (text: string) =
                    try
                        let path = fullPath project p text
                        (File.Exists path || (text.Contains '/' && Path.HasExtension path && Path.GetDirectoryName path |> Option.ofObj |> Option.exists Directory.Exists)) && (hit path).IsSome
                    with _ -> false
                if Secrets.writesIntoWorkspace isNamed (hit >> Option.isSome) p.Cwd command then
                    let what = seen.Values |> Seq.tryPick id |> Option.defaultValue "the workspace"
                    laneBlock project p $"Bash command blocked (a check on the command text), it writes {what}"
                else ok0
            | _ -> ok0
    | _ -> ok0

/// `first`, unless it lets the call through and `next` does not.
let private andThen (next: unit -> HookResult) (first: HookResult) : HookResult =
    if first.Code <> 0 then first
    else
        let second = next ()
        if second.Code = 0 then first else second

let private preEditOfRun (p: Payload) : HookResult =
    let isEditTool = p.ToolName |> Option.exists (fun t -> List.contains t editTools)
    let full (file: string) = match p.Cwd with Some c when not (Path.IsPathRooted file) -> Path.Combine(c, file) | _ -> file
    match p.FilePath with
    // spec 023: the language server renames in files that the call does not name
    | _ when p.ToolName = Some "lsp" ->
        match (if p.Operation = Some "rename" && p.AgentId.IsNone then findProject p.Cwd else None) with
        | Some project when anyKind Steps.AgentStepsInProgress (sessionKinds project) && (StepSessions.worksOn project p.SessionId p.Cwd).IsNone ->
            { Out = ""
              Err = "reins: rename over the language server blocked: which files it changes is not known, and an agent-step session is in progress. The agent of a card does it."
              Code = 2 }
        | _ -> ok0
    | Some file when isEditTool && inRunState (full file) -> { Out = ""; Err = stateBlock $"edit of {file} blocked: it is in"; Code = 2 }
    | Some file when isEditTool && Secrets.isDecisionRecord (full file) -> { Out = ""; Err = recordBlock $"edit of {file} blocked: it is in"; Code = 2 }
    | Some file when isEditTool && CodePlaces.isChat false (full file) && findProject p.Cwd |> Option.exists bashGuardOn ->
        { Out = ""; Err = chatBlock $"edit of {file} blocked" (findProject p.Cwd |> Option.map guardSessions |> Option.defaultValue []); Code = 2 }
    | Some file when isEditTool && findProject p.Cwd |> Option.exists (fun project -> CodePlaces.isIn project (full file) && bashGuardOn project) ->
        { Out = ""; Err = codeBlock $"edit of {file} blocked" (findProject p.Cwd |> Option.map guardSessions |> Option.defaultValue []); Code = 2 }
    | _ ->
    match secretEditCheck p (findProject p.Cwd) with
    | Some blocked -> blocked
    | None ->
    match findProject p.Cwd with
    | None -> ok0
    | Some project when p.FilePath.IsNone && p.ToolName |> Option.exists isEditCall && bashGuardOn project ->
        { Out = ""; Err = "reins: edit blocked: which file it changes cannot be told from the call, and a session is in progress here."; Code = 2 }
    // a rule of Copilot for a folder takes the path as it is written, so `folder/../../x` would pass it (tried)
    | Some project when p.GoesUp && bashGuardOn project ->
        { Out = ""
          Err = "reins: edit blocked: the path goes up with .., and the rules of Copilot do not see where it leads. Name the file by its plain path."
          Code = 2 }
    | Some project when p.CopilotEdit && p.FilePath |> Option.exists (full >> leadsOut project) && bashGuardOn project ->
        { Out = ""
          Err = $"reins: edit of {p.FilePath.Value} blocked: a link on its way leads out of the workspace or into another repo of it, and neither the rules of Copilot nor the check of step done see that. Name the file by the path where it lies, when this card may change it."
          Code = 2 }
    | Some project ->
        let rel = p.FilePath |> Option.bind (relPath project)
        let isEdit = isEditTool
        match (if isEdit && (rel |> Option.exists (fun r -> guardedArea r = Some "_code_agent/")) then toolOwnedEditBlock rel (guardSessions project) else None) with
        | Some(Block msg) -> { Out = ""; Err = msg; Code = 2 }
        | _ ->
            // Only look at sessions, git and the notice when the answer can matter. No agent-step session in progress
            // (none at all, or only a run started before D on legacy steps): the hook stands down.
            let inProgress = isEdit && anyKind Steps.AgentStepsInProgress (sessionKinds project)
            // FR-009: the session of a card that is out does its work, and no agent of its own is asked for
            let isAgent = p.AgentId.IsSome || (inProgress && (StepSessions.worksOn project p.SessionId p.Cwd).IsSome)
            let input =
                { ToolName = p.ToolName
                  RelPath = rel
                  Tracked = inProgress && (rel |> Option.exists (isTracked project))
                  IsSubagent = isAgent
                  AgentSessionInProgress = inProgress
                  NoticePending = inProgress && Workspace.noticePending project }
            match preEditDecision input with
            | Allow when inProgress && rel |> Option.exists isHandoff && isCardChat project p && (StepSessions.worksOn project p.SessionId p.Cwd).IsNone ->
                { Out = ""
                  Err = $"reins: edit of {rel.Value} blocked: this chat {lostCard project p.SessionId.Value}. Do not go on with it here: say so to the human and stop. {StepSessions.byMistake p.SessionId.Value}"
                  Code = 2 }
            | Allow -> ok0
            // it had a card and has none now: what an orchestrator is told does not fit
            | Block _ when isCardChat project p && preEditDecision { input with IsSubagent = true } = Allow ->
                let file = defaultArg rel ""
                { Out = ""
                  Err = $"reins: edit of {file} blocked: this chat {lostCard project p.SessionId.Value}. Do not go on with it here: say so to the human and stop. {StepSessions.byMistake p.SessionId.Value}"
                  Code = 2 }
            | Block msg -> { Out = ""; Err = msg; Code = 2 }

let preEdit (p: Payload) : HookResult = preEditOfRun p |> andThen (fun () -> laneEdit p)

/// The projects a command names itself: `--target X`, and `cd X` before it. A session in one of them may keep the guard on
/// although the chat stands somewhere else. Paths made of variables are not seen.
let private projectsNamed (cwd: string option) (command: string) : string list =
    [ for folder, words in inFolders cwd command do
          if words.IsEmpty then folder
          for (a, b) in List.pairwise words do if a = "--target" then pathFrom folder b
          for w in words do if w.StartsWith("--target=", StringComparison.Ordinal) then pathFrom folder (w.Substring 9) ]
    |> List.choose id
    |> List.distinct
    |> List.choose (fun d -> findProject (Some d))
    |> List.distinct

/// Spec 022 FR-037: `git push` and `gh pr create` in a workspace with a session whose lane has a review gate point to the command
/// that compares first. A pull request is let through when the record of that command says that the work is out.
let private pushBlock (projects: string list) (command: string) : string option =
    Secrets.sendsWork command
    |> Option.bind (fun what ->
        projects
        |> List.tryPick (fun project ->
            Steps.comparedSessions project
            |> List.tryFind (fun session ->
                match Steps.approvedToGoOut project session with
                // an older reins opened the round: there is nothing to compare with
                | Ok round when not (ReviewPush.isKept project session round) -> false
                | Ok round -> not (what = "gh pr create" && ReviewPush.isOut project session round)
                | Error _ -> true)
            |> Option.map (fun session ->
                $"reins: Bash command blocked: {what}. After the review gate of session '{session}' only what the human approved goes out. Run: reins review push {session} --target {PipelineHome.quote project}. It compares every repository with the approved round, pushes these commits and nothing else, and the pull request comes after it. Before the gate is approved nothing is pushed. A push that has nothing to do with this session is the human's, in a terminal.")))

/// D4: PreToolUse for Bash (matcher `Bash`). The cheap text check runs first; the sessions are only read on a hit.
let private preBashOfRun (p: Payload) (now: DateTime) : HookResult =
    match p.ToolName, p.Command with
    // Spec 023 FR-013: it comes back as a message of this chat, and nothing in the message says who wrote it
    | Some("CronCreate" | "ScheduleWakeup" as tool), _ ->
        match p.Later, findProject p.Cwd with
        // it would make this chat, or the next one, the session of the card
        | Some text, Some _ when not (Attempts.marksIn text).IsEmpty ->
            { Out = ""
              Err = $"reins: {tool} blocked: its prompt holds the mark of a card, and that is only for the session of the card, which gets it when it starts. Name the card by its key."
              Code = 2 }
        | Some text, Some project when Steps.wouldAnswer project text ->
            { Out = ""
              Err = $"reins: {tool} blocked: its prompt would come back into this chat as a message, and it is an answer to a gate or a review. There only the human answers. Say in the prompt what is to be done."
              Code = 2 }
        | _ -> ok0
    | Some("Bash" | "Monitor" | "mcp__terminal__run_in_terminal"), Some command ->
        // P3 (X5): the chat that runs `reins step next <session>` drives that session; the gate card the
        // command issues is bound to this chat (`session_id`). No session_id in the payload: nothing is bound.
        // A chat of Copilot answers no gate (spec 023 FR-018), so it takes none over either.
        match p.SessionId with
        | Some chat when not p.Copilot ->
            for session, folder in sessionsDriven p.Cwd command do
                // nor does the session of a card (FR-002), here or in the folder it stands in
                let isCard = List.choose id [ findProject folder; findProject p.Cwd ] |> List.exists (fun root -> isCardChat root p)
                match findProject folder with
                | Some root when not isCard -> RunGuard.writeChatBindingOf (StepSessions.entry ()) root session chat now |> ignore
                | _ -> ()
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
        let spellings = stateDirSpellings (Registry.registryDirectory ()) home
        // whether a run is open or not
        if Secrets.writesRunState spellings p.Cwd command then { Out = ""; Err = stateBlock "Bash command blocked: it may write"; Code = 2 }
        elif Secrets.readsPace spellings p.Cwd command then { Out = ""; Err = paceBlock "Bash command blocked: it may read"; Code = 2 }
        elif Secrets.writesDecisionRecords p.Cwd command then { Out = ""; Err = recordBlock "Bash command blocked: it may write"; Code = 2 }
        else
        let named = lazy (Option.toList project @ projectsNamed p.Cwd command |> List.distinct)
        match (try (if (Secrets.sendsWork command).IsSome then pushBlock named.Value command else None) with _ -> None) with
        | Some msg -> { Out = ""; Err = msg; Code = 2 }
        | None ->
        /// Spec 023 FR-004: the command of a card that is out, as a whole, in a chat that is no session of a card.
        let startsCard () =
            p.AgentId.IsNone
            && (match project with
                | Some project ->
                    not (isCardChat project p)
                    && StepSessions.startCommands project |> List.exists (fun (host, start) -> start = command.Trim() && (not p.Copilot || host = Attempts.copilot))
                | None -> false)
        /// The handoff of a card that another session has now.
        let writesLostHandoff () =
            match project with
            | Some project ->
                isCardChat project p && Secrets.writesNamed "handoff.json" command && (StepSessions.worksOn project p.SessionId p.Cwd).IsNone && bashGuardOn project
            | None -> false
        if writesLostHandoff () then
            { Out = ""
              Err = $"reins: Bash command blocked: it writes a handoff, and this chat {lostCard project.Value p.SessionId.Value}. Do not go on with it here: say so to the human and stop."
              Code = 2 }
        else
        let guarded = lazy (named.Value |> List.collect guardSessions |> List.distinct)
        match bashGuardHit spellings command with
        // without the scripts in a command: many read these files, and a word like write is in most of them
        | None when Secrets.writesInto (fun _ -> false) (CodePlaces.isChat true) p.Cwd command && not guarded.Value.IsEmpty -> { Out = ""; Err = chatBlock "Bash command blocked (a check on the command text)" guarded.Value; Code = 2 }
        | None when writesCode p.Cwd named.Value command && not guarded.Value.IsEmpty -> { Out = ""; Err = codeBlock "Bash command blocked (a check on the command text)" guarded.Value; Code = 2 }
        | None -> ok0
        | Some _ when startsCard () -> ok0
        | Some why ->
            // Fix after retest 4: also on for a failed or aborted agent-step run (the remedy is the human's). G3: from the
            // per-user run locks.
            (match guarded.Value with
             | [] -> ok0
             | ss -> { Out = ""; Err = bashBlockMessageFor ss why; Code = 2 })
    | _ -> ok0

let preBash (p: Payload) (now: DateTime) : HookResult = preBashOfRun p now |> andThen (fun () -> laneBash p)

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

/// Spec 025 FR-012: what a bypass let through, for the dashboard.
let private noteLane (p: Payload) : unit =
    if p.ToolOk <> Some false && p.ToolName |> Option.exists isEditCall then
        match laneRule p, p.SessionId with
        | Some project, Some chat when LaneOnly.isFree project p.SessionId ->
            let needs = laneFile project false
            p :: p.Also
            |> List.choose (fun f -> f.FilePath |> Option.bind (fullPath project f >> needs))
            |> LaneOnly.noteFiles project chat (if p.Copilot then Attempts.copilot else Attempts.claude)
        | _ -> ()

let postTool (p: Payload) (now: DateTime) : HookResult =
    let project = findProject p.Cwd
    let warning = secretSeen p project now
    // a session of Claude Code that has a card: all its calls are of this card
    let card =
        project
        |> Option.bind (fun project ->
            StepSessions.worksOn project p.SessionId p.Cwd
            |> Option.filter (fun b -> b.Host = Attempts.claude)
            |> Option.map (fun b -> { SessionDir = Runs.sessionDir project b.Session; Key = b.Key; Agent = "" }))
    match project, p.ToolName with
    | Some project, Some tool when p.AgentId.IsSome || card.IsSome ->
        let targets, ambiguous = match card with Some c -> [ c ], false | None -> usageTargets p (dispatchedRuns project)
        if not targets.IsEmpty then
            let catalog = try PipelineHome.resolveTargetHome project with _ -> project
            let sources = layerSources (Tools.load catalog (Lanes.manifestPacks project) project).Tools
            if usageLogged sources tool then
                let line = usageLine (Runs.utcStamp now) tool (layerOf sources tool p.Command) (defaultArg p.ToolOk true) ambiguous
                for t in targets do
                    Journal.appendLine (Path.Combine(Runs.runDir t.SessionDir t.Key, "usage.jsonl")) line
    | _ -> ()
    noteLane p
    { ok0 with Out = defaultArg warning "" }

/// Spec 019: PreToolUse for Read, Grep and Glob: a protected secret file is not read into the conversation.
let preRead (p: Payload) : HookResult =
    let project = findProject p.Cwd
    let isSearch = p.ToolName <> Some "Read"
    // a search without a path is one of the folder the chat stands in, or of the one its pattern begins with
    let fromPattern = p.Glob |> Option.filter (fun g -> p.ToolName = Some "Glob" && Path.IsPathRooted g) |> Option.map (fun g -> g.Substring(0, g.Substring(0, (match g.IndexOfAny [| '*'; '?'; '['; '{' |] with -1 -> g.Length | i -> i)).LastIndexOf '/' + 1))
    let path = (if isSearch then fromPattern |> Option.orElse p.SearchPath |> Option.orElse p.Cwd else p.FilePath) |> Option.map (fun f -> match p.Cwd with Some c when not (Path.IsPathRooted f) -> Path.Combine(c, f) | _ -> f)
    if path |> Option.exists (leadsToPace isSearch p.Glob) then { Out = ""; Err = paceBlock (defaultArg p.ToolName "Read" + " blocked: it reaches"); Code = 2 }
    else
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

/// The session of a card is no orchestrator. It begins before its first message says so, and as long as a card waits
/// for one, a new chat may be it (spec 023); a new orchestrator then says `--fresh`.
/// `clear` and `fork` give a new id, and nothing says of which chat: it may be the session of a card.
let private maybeCard (project: string) (p: Payload) (session: string) : bool =
    StepSessions.awaits project session || ((p.Source = Some "clear" || p.Source = Some "fork") && StepSessions.areOut project session)

/// Spec 025 FR-005, "" with the rule off.
let private laneLine (project: string) (p: Payload) : string =
    let mayBeCard () = p.Source <> Some "resume" && openSessions project |> List.exists (Path.GetFileName >> string >> maybeCard project p)
    if not (LaneOnly.isOn project) || isCardChat project p || mayBeCard () then ""
    else (if LaneOnly.isFree project p.SessionId then LaneOnly.freeLine else LaneOnly.ruleLine) + "\n"

let sessionStart (p: Payload) (now: DateTime) : HookResult =
    match findProject p.Cwd with
    | Some project when not (hasAnySession project) -> { ok0 with Out = laneLine project p }
    | Some project ->
        // Only agent-step sessions in progress get a fresh orchestrator baseline (decision 1); a resumed
        // conversation keeps its context, and a headless legacy `claude -p` session resets nothing.
        let started =
            if p.Source = Some "resume" || isCardChat project p then []
            else
                sessionKinds project
                |> List.filter (fun (_, k) -> k = Steps.AgentStepsInProgress)
                |> List.map fst
                |> List.filter (fun s -> not (maybeCard project p (string (Path.GetFileName s))))
        for s in started do Steps.startOrchestratorSession s now
        let names = started |> List.map Path.GetFileName
        let tail = if names.IsEmpty then "" else "\n" + $"""reins: orchestrator session started for: {String.Join(", ", names)}"""
        let home = String.Join("", PipelineHome.homeLines project |> List.map (fun why -> "\nreins: " + why))
        { ok0 with Out = toolStatusLine project + home + tail + "\n" + laneLine project p }
    | _ -> ok0

/// What stands on stdout when `prompt-submit` did not get to the end: whether an answer in the message was recorded is not
/// known then. Silent when nothing waits for one. `waiting` names what does; it reads files only, and when it does not come
/// back within `boxMs` either, the human is told all the same. A gate is to be named, since a bare `approve` that did arrive
/// could answer the next one.
let answerNotKnown (boxMs: int) (waiting: unit -> string list) (what: string) : string =
    let line (names: string) =
        $"reins: the prompt hook {what}, so it is not known whether an answer in this message was recorded.{names} When the message was an answer, send it again: a review with the same text, a gate with its session and name, like: <session> <gate> approve\n"
    try
        let check = Task.Run waiting
        if not (check.Wait boxMs) then line ""
        elif check.Result.IsEmpty then ""
        else line $""" Waiting: {String.Join(", ", check.Result)}."""
    with _ -> line ""

let private answerCheckMs = 1000

let private notKnown (boxMs: int) (p: Payload) (what: string) : string =
    if p.AgentId.IsSome || p.Copilot then ""
    else
        answerNotKnown boxMs (fun () ->
            match findProject p.Cwd with
            | Some project -> ReviewParts.waitsFor project (Workspace.openSessions project |> List.map (Path.GetFileName >> string)) p.SessionId
            | None -> []) what

/// The answer in the human's own message to an open review or gate, and what to say about it. No git and no walk through the
/// tree here: the time box of the hook must not end between recording an answer and saying so.
let private promptAnswers (project: string) (p: Payload) (now: DateTime) : string list =
    let prompt = defaultArg p.Prompt ""
    try
        // Spec 022: the answer to a review; when it is one, the open gate has nothing to add.
        let review = ReviewParts.promptReviewFrom p.SentIn project (Workspace.openSessions project |> List.map (Path.GetFileName >> string)) prompt p.SessionId now
        let gates = Steps.promptGatesFrom p.SentIn project prompt p.SessionId now
        if review.IsEmpty then gates
        else review @ (gates |> List.filter (fun l -> not (l.Contains("nothing recorded from this message", StringComparison.Ordinal))))
    with ex -> [ (notKnown answerCheckMs p $"failed ({HandoffRules.oneLine ex.Message})").TrimEnd '\n' ] |> List.filter ((<>) "")

/// Spec 023: a message that answers nothing, wherever it says `approve`; told when something waits.
let private noAnswer (project: string) (why: string) : string list =
    match (try ReviewParts.waitsFor project (Workspace.openSessions project |> List.map (Path.GetFileName >> string)) None with _ -> []) with
    | [] -> []
    | waiting ->
        [ $"""reins: open: {String.Join(", ", waiting)}; nothing was recorded from this message. {why} The human answers in the chat of Claude Code that showed it, or signs in a terminal: reins step done SESSION GATE --verdict V --sign, for a review reins review answer SESSION --file FILE --sign""" ]

/// The host says that no human typed the message. The desktop app gives `sdk` for what the human types (FR-013).
let private notTyped (p: Payload) : bool =
    match p.Source with
    | None | Some "user" -> false
    | Some "sdk" when StepSessions.entry () = Some "claude-desktop" -> false
    | _ -> true

/// Spec 025 FR-007: `reins off` and `reins on` as the whole message, under the conditions of an answer to a gate. What became of it.
let private laneWord (project: string) (p: Payload) (now: DateTime) : string list =
    let prompt = defaultArg p.Prompt ""
    match RunGuard.answerText prompt with
    | "reins off" | "reins on" as word when p.AgentId.IsNone && LaneOnly.isOn project ->
        let refused (why: string) = [ $"reins: `{word}` was not recorded: {why}. The human {LaneOnly.howToFree project false p.SessionId}" ]
        match p.SessionId with
        | None -> refused "the host gave no id of the chat"
        | _ when p.Copilot -> refused "a message in a chat of Copilot is no proof that the human typed it"
        | _ when isCardChat project p -> refused "this chat was started for a card"
        | _ when notTyped p -> refused $"the host says that no human typed it here (source: {HandoffRules.oneLine p.Source.Value})"
        | Some chat when word = "reins off" ->
            match LaneOnly.beginInChat project chat prompt p.SentIn now with
            | Ok true -> [ "reins: noted: this chat may change files without a lane until the human types `reins on`. Who sent the message is looked up at the first change, and only the human's counts. While a run is in progress its rules hold all the same." ]
            | Ok false -> [ "reins: this chat is free already, until the human types `reins on`." ]
            | Error e -> refused e
        | Some chat ->
            match LaneOnly.finish project chat now with
            | Ok true -> [ "reins: noted: every change in this chat goes through a lane again." ]
            | Ok false -> [ "reins: this chat had no bypass; every change goes through a lane." ]
            | Error e -> [ $"reins: `reins on` was not recorded: {e}" ]
    | _ -> []

/// `readable`: the payload is JSON. `told` gets what there is to say about an answer as soon as that is settled.
let private promptSubmit (readable: bool) (told: string list -> unit) (p: Payload) (now: DateTime) : HookResult =
    // Spec 019: a message holding a built-in pattern hit is blocked before anything else (no card, no gate answer is
    // recorded or withdrawn): stdout is only the block decision. An inline gitleaks:allow typed by the human counts.
    let project = findProject p.Cwd
    match Secrets.scanWith (Secrets.loadConfig project) None (fun _ -> true) (defaultArg p.Prompt "") with
    | _ :: _ as hits -> { ok0 with Out = promptBlockJsonWith (Secrets.allowlistNote project) hits }
    | [] ->
    match project with
    | Some project when not (hasAnySession project) -> { ok0 with Out = String.Join("", laneWord project p now |> List.map (fun l -> l + "\n")) }
    | Some project ->
        // D4: the human's answer comes first (only their own message: no agent_id); the card asks git for the remote.
        let ofCard = isCardChat project p
        let message = RunGuard.messageOf (defaultArg p.Prompt "")
        let arrival =
            match p.SessionId, p.Prompt with
            | Some chat, Some prompt when p.AgentId.IsNone && not p.Copilot -> StepSessions.arrive project chat prompt now
            | _ -> StepSessions.Nothing
        let gates =
            if p.AgentId.IsSome then []
            // FR-018: it looks the same whether a human typed it or a program gave it
            elif p.Copilot then noAnswer project "An answer in a chat of Copilot is no proof that the human gave it."
            // FR-002
            elif ofCard then
                [ match arrival with
                  | StepSessions.Refused why -> why
                  | _ -> () ]
                @ noAnswer project $"This chat was started for a card, and such a chat answers no gate and no review. {p.SessionId |> Option.map StepSessions.byMistake |> Option.toObj}"
            elif arrival <> StepSessions.Nothing then
                match arrival with
                | StepSessions.Arrived b -> [ $"reins: this chat is the session of card {b.Key} of session {b.Session}. It works on this card only; no message here answers a gate or a review. {StepSessions.byMistake b.Chat}" ]
                | StepSessions.Refused why -> [ why ]
                | StepSessions.Names what -> what :: noAnswer project "It is no answer."
                | StepSessions.Nothing -> []
            // a notice, or what an agent or another session said; a pending answer stays
            elif (match message with RunGuard.Foreign _ | RunGuard.OnlyNotes -> true | _ -> false) then
                let what = match message with RunGuard.Foreign what -> what | _ -> "only a note of the app"
                let advice = match ReviewParts.namesForeign (defaultArg p.Prompt "") with Some how -> $" {how}. An answer given before stays." | None -> ""
                noAnswer project $"It holds {what}, which is no word of the human; an answer is typed alone.{advice}"
            elif notTyped p then
                noAnswer project $"The host says that no human typed it here (source: {HandoffRules.oneLine p.Source.Value})."
            elif not readable then [ (notKnown answerCheckMs p "could not read the message").TrimEnd '\n' ] |> List.filter ((<>) "")
            else promptAnswers project p now
        let gates = laneWord project p now @ gates
        told gates
        // The card on every message (FR-097) and the mismatch check (FR-098); a hit writes the notice.
        let notice = mayRaiseNotice (p.AgentId.IsSome || ofCard || (match arrival with StepSessions.Arrived _ | StepSessions.Refused _ -> true | _ -> false)) (anyKind Steps.LegacyInProgress (sessionKinds project))
        let card = Workspace.promptSubmit project (defaultArg p.Prompt "") notice now
        if gates.IsEmpty then { ok0 with Out = card }
        else
            let lines = card.TrimEnd '\n' :: gates
            told lines
            // last, since it reads the change: what is above matters more when the time is over
            { ok0 with Out = String.Join("\n", lines @ (try Steps.hurriedInChat project now with _ -> [])) + "\n" }
    | _ -> ok0

/// Spec 023 FR-007: what the hooks see of the session of a card. Never blocks and says nothing.
let private sessionState (p: Payload) (now: DateTime) : HookResult =
    let sign =
        match p.Event, p.Notice with
        | Some "PermissionRequest", _ | Some "Notification", Some "permission_prompt" -> Some StepSessions.Permission
        | Some "Stop", _ -> Some(if p.GoesOn then StepSessions.Busy else StepSessions.Turn)
        | _ -> None
    match sign, findProject p.Cwd with
    | Some sign, Some project -> StepSessions.note project p.SessionId sign now
    | _ -> ()
    ok0

let events = [ "session-start"; "pre-edit"; "pre-bash"; "pre-read"; "post-tool"; "prompt-submit"; "session-state" ]

/// The first block among the files of one call.
let private eachFile (check: Payload -> HookResult) (p: Payload) : HookResult =
    p :: p.Also |> Seq.map check |> Seq.tryFind (fun r -> r.Code <> 0) |> Option.defaultValue ok0

let private dispatch (event: string) (readable: bool) (told: string list -> unit) (p: Payload) (now: DateTime) : HookResult =
    // a call or a message is a sign of life of the session of a card
    if event <> "session-state" then
        try findProject p.Cwd |> Option.iter (fun project -> StepSessions.noteWith project p.SessionId StepSessions.Busy (if p.AgentId.IsNone then p.Model else None) now) with _ -> ()
    match event with
    | "session-state" -> sessionState p now
    | "session-start" -> sessionStart p now
    | "pre-edit" -> eachFile preEdit p
    | "pre-bash" -> preBash p now
    | "pre-read" -> eachFile preRead p
    | "post-tool" -> postTool p now
    | "prompt-submit" -> promptSubmit readable told p now
    | other -> { ok0 with Err = $"""reins hook: unknown event '{other}' (events: {String.Join(", ", events)})""" }

/// True when `isOpen` says so within `boxMs`; not known counts as no.
let knownToBeOpen (boxMs: int) (isOpen: unit -> bool) : bool =
    try
        let check = Task.Run isOpen
        check.Wait boxMs && check.Result
    with _ -> false

let private toolNameRx = rx """\b(reins|agentic[-.]tool)\b"""

/// Internal error or time-out: one line, exit 0; `pre-edit` fails closed (exit 2) only when a `required`
/// tool check failed in `.agents/tools.status.json`, and `pre-bash` while a run is open here (spec 023): a command that is too
/// long to check would otherwise switch off every check. Only the folder of the call is looked at, not the command. One that names
/// reins may act on a run anywhere, so it is blocked without a look when the time ran out; a check that is broken does not do so,
/// or reins could not be run at all.
/// `prompt-submit` tells the human what became of an answer in the message: `told` when that was settled.
let private onFailure (checkMs: int) (event: string) (p: Payload) (told: string list option) (timedOut: bool) (what: string) : HookResult =
    let command = defaultArg p.Command ""
    let notChecked (why: string) =
        // ordinary commands of any length take a moment: a short one had a busy computer, or something is broken
        let way =
            if command.Length > 2_000 then "Make the command shorter, or put the long text into a file with the edit tool and name the file in the command."
            else "Run it again. When that does not help, the human looks at it in a terminal."
        { Out = ""; Err = $"reins: Bash command blocked: it could not be checked ({what}), and {why}. {way}"; Code = 2 }
    if event = "pre-bash" && timedOut && toolNameRx.IsMatch command then
        notChecked "it names reins, so it may act on a session in progress"
    else
    let failed =
        if event = "pre-edit" then
            try findProject p.Cwd |> Option.map requiredFailed |> Option.defaultValue [] with _ -> []
        else []
    let runIsOpen () = knownToBeOpen checkMs (fun () -> findProject p.Cwd |> Option.exists bashGuardOn)
    // a patch of Copilot is as long as its writer likes, and a hook that says nothing lets the call through
    if event = "pre-edit" && failed.IsEmpty && p.Copilot && runIsOpen () then
        { Out = ""
          Err = $"reins: edit blocked: the edit could not be checked ({what}), and a session is in progress here. Send it again, a long one in several calls."
          Code = 2 }
    // spec 025: the same without a run, on every host
    elif event = "pre-edit" && failed.IsEmpty && knownToBeOpen checkMs (fun () -> laneRule p |> Option.exists (fun project -> not (LaneOnly.isFree project p.SessionId))) then
        { Out = ""
          Err = $"reins: edit blocked: it could not be checked ({what}), and in this workspace every change of an agent goes through a lane. Send it again, a long one in several calls."
          Code = 2 }
    elif event = "pre-bash" && runIsOpen () then notChecked "a session is in progress here"
    elif failed.IsEmpty then
        let out =
            match told with
            | _ when event <> "prompt-submit" -> ""
            | Some lines -> String.Join("", [ for l in lines -> l + "\n" ])
            | None -> notKnown checkMs p what
        { ok0 with Out = out; Err = $"reins hook {event}: {what} (ignored)" }
    else
        { Out = ""
          Err = $"""reins hook pre-edit: {what}, and required tool(s) failed: {String.Join(", ", failed)}; blocked (fix them, then: reins tools check)"""
          Code = 2 }

/// True when the hook text is a JSON object (anything else is an unparsable payload).
let payloadParses (text: string) : bool =
    try (match JsonNode.Parse(text) with :? JsonObject -> true | _ -> false) with _ -> false

/// `pre-edit` with an unparsable payload (S4): the call cannot be classified, so it is blocked (exit 2, one
/// line) when an agent-step session is in progress and a `required` tool check failed; else it passes.
let unparsablePreEdit (agentSessionInProgress: bool) (requiredFailed: string list) : HookResult =
    if agentSessionInProgress && not requiredFailed.IsEmpty then
        { Out = ""
          Err = $"""reins hook pre-edit: payload unreadable and required tool(s) failed: {String.Join(", ", requiredFailed)}; blocked (fix them, then: reins tools check)"""
          Code = 2 }
    else
        ok0

let private unparsableCheck (p: Payload) : HookResult =
    match findProject p.Cwd with
    | Some project ->
        unparsablePreEdit (anyKind Steps.AgentStepsInProgress (sessionKinds project)) (requiredFailed project)
        |> andThen (fun () -> if (laneRule p).IsSome then laneBlock project p "edit blocked, its payload cannot be read" else ok0)
    | _ -> ok0

/// `work` within its time box, and `checkMs` more to see whether an answer may be lost. Never throws. Work that did not end in
/// time is left alone; the process ends with this answer, and the work with it.
let within (boxMs: int) (checkMs: int) (event: string) (p: Payload) (work: (string list -> unit) -> HookResult) : HookResult =
    let told: string list option ref = ref None
    try
        let work = Task.Run(fun () -> work (fun lines -> told.Value <- Some lines))
        if work.Wait boxMs then work.Result
        else onFailure checkMs event p told.Value true $"timed out after {boxMs} ms"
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
            { Out = ""; Err = $"reins hook pre-edit: blocked: {inner}"; Code = 2 }
        else
            onFailure checkMs event p told.Value false $"internal error: {inner}"

/// The result in the form of the host that asked. Claude Code gets it as it is.
let answerOf (p: Payload) (r: HookResult) : HookResult =
    if not p.Copilot then r
    elif r.Code = 2 then { Out = CopilotHost.denial r.Err; Err = ""; Code = 0 }
    else { r with Out = CopilotHost.said r.Out }

/// Run one hook on a payload text within `boxMs`. Never throws.
let handleIn (boxMs: int) (event: string) (stdinText: string) (now: DateTime) : HookResult =
    let p, whole = readPayload stdinText
    // Path safety: the hook's project guards every state write it makes.
    (try findProject p.Cwd |> Option.iter PathSafety.setRoot with _ -> ())
    let readable = payloadParses stdinText
    within boxMs answerCheckMs event p (fun told -> if event = "pre-edit" && not readable then unparsableCheck p else dispatch event readable told (whole ()) now)
    |> answerOf p

let handle : string -> string -> DateTime -> HookResult = handleIn timeBoxMs

/// `reins hook <event>`: payload on stdin, context on stdout, block reason on stderr.
let runCli (args: string list) : int =
    let r =
        try
            match args with
            // Spec 019: run by the git pre-commit hook. Not time-boxed and no stdin payload: a missing or failing gitleaks
            // blocks the commit (exit 1); it never turns into a pass.
            | [ "git-pre-commit" ] ->
                let code, err = try Secrets.gitPreCommit (Directory.GetCurrentDirectory()) with ex -> 1, $"reins: commit blocked: the secret scan failed ({ex.Message})."
                { Out = ""; Err = err; Code = code }
            | [ event ] when List.contains event events ->
                let read = Task.Run(fun () -> Console.In.ReadToEnd())
                let text = if read.Wait(timeBoxMs / 2) then read.Result else ""
                handle event text DateTime.UtcNow
            | _ -> { ok0 with Err = $"""usage: reins hook <{String.Join("|", events)}> (hook JSON on stdin) | reins hook git-pre-commit"""; Code = 1 }
        with ex ->
            { ok0 with Err = $"reins hook: {ex.Message} (ignored)" }
    if r.Out <> "" then Console.Out.Write(r.Out)
    if r.Err <> "" then Console.Error.WriteLine(r.Err)
    r.Code
