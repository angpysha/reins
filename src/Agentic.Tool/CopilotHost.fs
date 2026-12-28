module Agentic.Tool.CopilotHost

// Spec 023 FR-015, FR-017: what the hooks of `.claude/settings.json` get from Copilot and how it wants them answered. Copilot runs
// them with the names of Claude Code for the event and the tool (`Edit`, `Write`, `Read`, `Grep`, `Glob`, `Bash`), but the input of
// the tool is its own. Everything here was seen with Copilot CLI 1.0.114 and a stub in place of a model.

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

let private text (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

/// A hook payload of Copilot: it gives the time, which Claude Code never does. The other fields may change with a version. This
/// decides the form of the answer and that a message is no proof, never which checks run.
let isPayload (o: JsonObject) : bool = o.ContainsKey "timestamp"

// ---------------------------------------------------------------------------
// The input of its tools
// ---------------------------------------------------------------------------

/// What a call does to one file. `Content`: all of the file afterwards; "" also for a file that goes away.
type FileEdit = { Path: string; Content: string option; Edits: (string * string) list }

/// The files of an `apply_patch` text, the edit tool of the Codex models, as Copilot reads it. A header may stand after blanks,
/// but not among the lines of a file that is changed: there a blank in front makes it a line of that file, except for the new
/// name directly after the header.
let patchFiles (patch: string) : FileEdit list =
    let files = ResizeArray<FileEdit>()
    // the blocks of the last file
    let edits = ResizeArray<string * string>()
    // the lines before and after of the block that is read
    let before, after = ResizeArray<string>(), ResizeArray<string>()
    let joined (lines: ResizeArray<string>) = String.Join("\n", lines)
    let change (f: FileEdit -> FileEdit) = if files.Count > 0 then files[files.Count - 1] <- f files[files.Count - 1]
    let endBlock () =
        if before.Count + after.Count > 0 then
            let block = joined before, joined after
            change (fun f -> match f.Content with Some _ -> { f with Content = Some(snd block) } | None -> edits.Add block; f)
        before.Clear()
        after.Clear()
    let endFile () =
        endBlock ()
        if edits.Count > 0 then change (fun f -> { f with Edits = List.ofSeq edits })
        edits.Clear()
    let mutable updates = false
    let mutable first = false
    // a lone CR ends a line there too
    for line in patch.Replace("\r\n", "\n").Replace('\r', '\n').Split '\n' do
        let header =
            match line.Trim() with
            | all when not updates || (first && all.StartsWith("*** Move to: ", StringComparison.Ordinal)) -> all
            | _ -> line.TrimEnd()
        first <- false
        let named (prefix: string) = if header.StartsWith(prefix, StringComparison.Ordinal) then Some(header.Substring(prefix.Length).Trim()) else None
        let start (path: string) (content: string option) =
            endFile ()
            updates <- content.IsNone
            first <- updates
            files.Add { Path = path; Content = content; Edits = [] }
        match named "*** Add File: ", named "*** Delete File: ", named "*** Update File: ", named "*** Move to: " with
        | Some path, _, _, _ | _, Some path, _, _ -> start path (Some "")
        | _, _, Some path, _ -> start path None
        | _, _, _, Some path when updates ->
            // the old name goes away
            change (fun f -> { f with Content = Some "" })
            start path None
        | _ when updates && line.StartsWith "@@" -> endBlock ()
        | _ when line.StartsWith '+' -> after.Add(line.Substring 1)
        | _ when updates && line.StartsWith '-' -> before.Add(line.Substring 1)
        | _ when updates && line.StartsWith ' ' ->
            before.Add(line.Substring 1)
            after.Add(line.Substring 1)
        | _ when updates && line = "" ->
            before.Add ""
            after.Add ""
        | _ -> ()
    endFile ()
    List.ofSeq files

/// The files an edit call changes, by the names of Copilot in its input. None when the input has none of them.
let editedFiles (input: JsonNode | null) : FileEdit list =
    match input with
    | :? JsonObject as i when [ "path"; "file_text"; "old_str"; "new_str" ] |> List.exists i.ContainsKey ->
        match text i "path" |> Option.orElse (text i "file_path") with
        | Some path when path.Trim() <> "" ->
            [ { Path = path; Content = text i "file_text"; Edits = [ match text i "new_str" with Some n -> defaultArg (text i "old_str") "", n | None -> () ] } ]
        | _ -> []
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> patchFiles s | _ -> [])
    | _ -> []

/// `paths` of its search tools: one text or a list. Copilot splits a text at its blanks when it is no path as a whole, so both
/// are given.
let searchPaths (input: JsonNode | null) : string list =
    let parts (path: string) = path :: (path.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray)
    match input with
    | :? JsonObject as i ->
        match i["paths"] with
        | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> Seq.toList
        | _ -> Option.toList (text i "paths")
        |> List.collect parts
        |> List.distinct
    | _ -> []

// ---------------------------------------------------------------------------
// The answer
// ---------------------------------------------------------------------------

let private json (fields: (string * string) list) : string =
    let o = JsonObject()
    for name, value in fields do o[name] <- JsonValue.Create value
    o.ToJsonString()

/// The denial of a tool call, in the form that Claude Code understands too. It counts with exit code 0 only: with another one
/// Copilot reads nothing and names no reason.
let denial (reason: string) : string =
    let o, h = JsonObject(), JsonObject()
    for name, value in [ "hookEventName", "PreToolUse"; "permissionDecision", "deny"; "permissionDecisionReason", reason ] do h[name] <- JsonValue.Create value
    o["hookSpecificOutput"] <- h
    o.ToJsonString()

/// What a hook wrote to standard output for Claude Code, as Copilot takes it: plain text it drops, and so it does the
/// `additionalContext` inside `hookSpecificOutput`. The decision to keep a message back is the same in both.
let said (output: string) : string =
    let context = fun (text: string) -> json [ "additionalContext", text ]
    if output.Trim() = "" then ""
    else
        match (try Option.ofObj (JsonNode.Parse output) with :? JsonException -> None) with
        | Some(:? JsonObject as o) ->
            match o["hookSpecificOutput"] with
            | :? JsonObject as h when not (o.ContainsKey "decision") -> text h "additionalContext" |> Option.map context |> Option.defaultValue output
            | _ -> output
        | _ -> context output

// ---------------------------------------------------------------------------
// Trust
// ---------------------------------------------------------------------------

/// The human trusts the folder in Copilot: it, one above it, or the checkout a linked worktree belongs to stands in `trustedFolders`
/// of Copilot's `config.json`. A file that is not there or cannot be read trusts nothing. `reins` never writes it.
let trusts (configFile: string) (folder: string) : bool =
    try
        let real (p: string) = PathSafety.onDiskCase (PathSafety.realPath p)
        let places =
            real folder
            :: (match Repos.gitDirOf folder, Repos.sharedGitDir folder with
                | Some own, Some shared when own <> shared -> Option.toList (Path.GetDirectoryName shared |> Option.ofObj |> Option.map real)
                | _ -> [])
        match JsonNode.Parse(File.ReadAllText configFile, documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)) with
        | :? JsonObject as o ->
            match o["trustedFolders"] with
            | :? JsonArray as a ->
                a
                |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None)
                |> Seq.exists (fun trusted -> trusted.Trim() <> "" && places |> List.exists (PathSafety.isUnder (real trusted)))
            | _ -> false
        | _ -> false
    with _ -> false

/// Next to a card for Copilot (FR-015): why no hook of `reins` runs in the session it starts.
let hooksWarning (configFile: string) (project: string) (host: string) (hasCards: bool) : string option =
    if host <> "copilot" || not hasCards then None
    elif not (Settings.promptHookInstalled project) then
        Some "WARN no hook of reins checks what Copilot does here: they stand in .claude/settings.json, which Copilot reads too, and are not there (fix: reins update)"
    elif (Settings.hooksSwitchedOff [ host ] project).IsSome then
        Some $"WARN no hook of reins checks what Copilot does here: disableAllHooks is true in {(Settings.hooksSwitchedOff [ host ] project).Value}. The human takes it out there"
    elif not (trusts configFile project) then
        Some $"WARN Copilot does not list {project} as a trusted folder, so it skips the hooks of reins and nothing checks its edits and commands. The human starts copilot there once and trusts the folder; reins does not do it"
    else None

// ---------------------------------------------------------------------------
// What the cards of a role may do without asking (FR-016)
// ---------------------------------------------------------------------------

let private allowTools = "orchestration.hosts.copilot.allow_tools"

/// The list of a role in the manifest. Only the human writes it.
let allowKey (role: string) : string = $"{allowTools}.{role}"

/// Signs of a pattern in a path that has them in its name. A rule with a round bracket in it Copilot refuses, however it is
/// written, but it takes `?` for one (tried).
let private literal (path: string) : string =
    Text.RegularExpressions.Regex.Replace(Text.RegularExpressions.Regex.Replace(path, @"[\[*?{}]", "[$0]"), @"[()\\]", "?")

/// Copilot compares the real path of a file: a rule with the path of a link does not allow the file by its real path (tried).
let private real (folder: string) : string =
    let path = try PathSafety.realPath folder with _ -> folder
    (if Path.DirectorySeparatorChar = '\\' then path.Replace('\\', '/') else path).TrimEnd '/'

let writeRule (path: string) : string =
    $"write({literal (real (string (Path.GetDirectoryName path)))}/{literal (string (Path.GetFileName path))})"

/// Copilot splits a value of `--allow-tool` at each comma outside of brackets, so nothing may stand around them.
let private ruleForm = Text.RegularExpressions.Regex(@"\A(write|shell)\(([^()]+)\)\z")

/// An entry of a list as a rule for `--allow-tool`. Copilot takes a relative path for the end of any path, so one in the
/// workspace gets the whole path. Refused: what allows everything, and what no card may change.
let allowRule (root: string) (entry: string) : Result<string, string> =
    let m = ruleForm.Match entry
    if not m.Success || HandoffRules.hasControlChar entry then Error "an entry is write(<path>) or shell(<command>), one rule in one entry and no other round brackets in it (in a path ? stands for one)"
    elif not (m.Groups[2].Value |> Seq.exists Char.IsLetterOrDigit) then Error "it allows everything"
    elif m.Groups[1].Value = "shell" then Ok entry
    elif m.Groups[2].Value.IndexOfAny [| '{'; '}' |] >= 0 then Error "braces in a path are not known here; write one entry for each path"
    else
        let root = root.Replace('\\', '/').TrimEnd '/'
        let given = m.Groups[2].Value.Replace('\\', '/')
        let path = if given.StartsWith(root + "/", StringComparison.Ordinal) then given.Substring(root.Length + 1) else given
        match HandoffRules.fileEntryProblem path |> Option.orElse (HandoffRules.declaredAreaProblem path) with
        | _ when path.Contains ',' -> Error "a comma stands for itself in a path and parts no two of them; write one entry for each path (in a name ? stands for a comma)"
        | Some "bare glob" -> Error "a path names a folder or a file of the workspace before its first *"
        | Some problem -> Error(HandoffRules.fileProblemText problem)
        | None ->
            let path = HandoffRules.normalizePath path
            let all = if path.EndsWith '/' then "**" else ""
            Ok $"write({literal (real root)}/{path}{all})"

let private listsOf (manifest: JsonObject option) : Result<(string * JsonNode option) list, string> =
    let under (name: string) (o: JsonObject option) = o |> Option.bind (fun o -> match o[name] with :? JsonObject as x -> Some x | _ -> None)
    match manifest |> under "orchestration" |> under "hosts" |> under "copilot" |> Option.bind (fun c -> Option.ofObj c["allow_tools"]) with
    | None -> Ok []
    | Some(:? JsonObject as o) -> Ok [ for KeyValue(role, list) in o |> Seq.toList -> role, Option.ofObj list ]
    | Some _ -> Error $"{allowTools} must be an object with a list per role"

let private entriesOf (role: string) (list: JsonNode option) : Result<string list, string> =
    let wrong = Error $"{allowKey role} must be a list of texts like write(src/**)"
    match list with
    | Some(:? JsonArray as a) ->
        let texts = a |> Seq.map (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> Seq.toList
        if texts |> List.forall Option.isSome then Ok(List.choose id texts) else wrong
    | _ -> wrong

/// The rules of a role, or None when the manifest has no list for it. An error: what is wrong with the list.
let allowed (root: string) (manifest: JsonObject option) (role: string) : Result<string list option, string> =
    let rules (entries: string list) =
        (entries, Ok [])
        ||> List.foldBack (fun e rest ->
            match allowRule root e, rest with
            | Ok r, Ok rs -> Ok(r :: rs)
            | Error why, _ -> Error $"{allowKey role}: \"{HandoffRules.oneLine e}\" is refused: {why}"
            | _, Error e -> Error e)
    match listsOf manifest with
    | Error e -> Error e
    | Ok lists ->
        match lists |> List.tryFind (fun (r, _) -> r = role) with
        | None -> Ok None
        | Some(_, list) -> entriesOf role list |> Result.bind rules |> Result.map Some

let allowProblems (root: string) (manifest: JsonObject option) (roles: string list) : string list =
    match listsOf manifest with
    | Error e -> [ e ]
    | Ok lists ->
        [ for role, _ in lists do
              if not (List.contains role roles) then $"""{allowKey role} is not a role (vocabulary: {String.Join(", ", roles)})"""
              else match allowed root manifest role with Error e -> e | Ok _ -> () ]

let private fileName (program: string) : string =
    let name = program.Substring(program.LastIndexOfAny [| '/'; '\\' |] + 1).ToLowerInvariant()
    if name.EndsWith ".exe" || name.EndsWith ".cmd" then name.Substring(0, name.Length - 4) else name

/// Programs that only read and print, and that run tests or check code. What the tests of a project do is not known here.
let private plainPrograms =
    set [ "ls"; "cat"; "head"; "tail"; "wc"; "cut"; "tr"; "stat"; "cmp"; "pwd"; "echo"; "printf"; "true"; "grep"; "egrep"; "fgrep"; "jq"; "which"; "basename"; "dirname"
          "pytest"; "jest"; "vitest"; "ctest"; "rspec"; "phpunit"; "flake8"; "mypy"; "shellcheck"; "yamllint"; "hadolint" ]

/// And with one of these subcommands only.
let private plainSubcommands =
    dict [ "dotnet", [ "test"; "build"; "format"; "restore" ]; "cargo", [ "test"; "build"; "check"; "clippy"; "fmt" ]; "go", [ "test"; "build"; "vet"; "fmt" ]
           "npm", [ "test"; "ls" ]; "pnpm", [ "test"; "ls" ]; "yarn", [ "test" ]; "mvn", [ "test"; "verify" ]; "gradle", [ "test"; "check" ]; "ruff", [ "check" ]
           "git", [ "status"; "rev-parse"; "ls-files" ] ]

/// With this entry an agent may start any program or write any file: all that is not known to be plain.
let isWide (entry: string) : bool =
    let m = ruleForm.Match entry
    m.Success
    && m.Groups[1].Value = "shell"
    && (match m.Groups[2].Value.Split([| ' '; ':' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
        | program :: rest ->
            not (plainPrograms.Contains program || (plainSubcommands.ContainsKey program && (match rest with sub :: _ -> List.contains sub plainSubcommands[program] | [] -> false)))
        | [] -> false)

let wideText (entry: string) : string = $"{entry} can start any program or write any file"

/// The human may want such entries, so this is no error.
let wideRules (manifest: JsonObject option) : string list =
    [ for role, list in listsOf manifest |> Result.defaultValue [] do
          for e in entriesOf role list |> Result.defaultValue [] do
              if isWide e then $"{allowKey role}: {wideText e}" ]

/// The rules whose folder is a link, lies behind one, or has one at its top that leads out of it.
let linkedRules (root: string) (manifest: JsonObject option) : string list =
    let linksIn (path: string) : string list =
        try
            let segs = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            let fixedPart = segs |> Array.takeWhile (fun s -> s.IndexOfAny [| '*'; '?'; '[' |] < 0)
            let from = if Path.IsPathRooted path then Path.GetPathRoot path |> Option.ofObj |> Option.defaultValue "" else root
            let folder = Path.Combine(from, String.Join("/", fixedPart))
            // the root itself may stand behind a link: that is the same place; so is the place of a linked repo
            let rel = Path.GetRelativePath(root, folder)
            let root', rel' =
                match (if rel.StartsWith ".." || Path.IsPathRooted rel then None else Repos.heldByLink root (Repos.linked root) rel) with
                | Some(l, rest) -> l.Real, rest
                | None -> root, rel
            let real = PathSafety.realPath folder
            if real <> Path.GetFullPath(Path.Combine(PathSafety.realPath root', rel')) then [ String.Join("/", fixedPart) ]
            elif fixedPart.Length < segs.Length && Directory.Exists folder then
                [ for entry in Directory.EnumerateFileSystemEntries folder |> Seq.truncate 5000 do
                      if PathSafety.isLink entry && not (try PathSafety.isUnder real (PathSafety.realPath entry) with _ -> false) then
                          Path.GetRelativePath(root, entry).Replace('\\', '/') ]
                |> List.sort
            else []
        with _ -> []
    [ for role, list in listsOf manifest |> Result.defaultValue [] do
          for e in entriesOf role list |> Result.defaultValue [] do
              let m = ruleForm.Match e
              if m.Success && m.Groups[1].Value = "write" then
                  match linksIn m.Groups[2].Value with
                  | [] -> ()
                  | links -> $"""{allowKey role}: {HandoffRules.oneLine e}: a link leads elsewhere, so an edit there changes a file that the rule does not name: {String.Join(", ", links |> List.map HandoffRules.oneLine)} (reins blocks one that leaves its repo; only the top of the folder is looked at)""" ]

/// Arguments of `extra_args` that give a session more than its list says: rights, a way of working without questions, code or
/// tools from elsewhere, or another folder, whose hooks are not ours; or that send its text away (`--share-gist`).
let rightsIn (extra: string list) : string option =
    let starts = [ "--allow"; "--yolo"; "--trust"; "--add-dir"; "--assisted-approval"; "--autopilot"; "--mode="; "--plugin-dir"; "--extension-sdk-path"; "--bash-env"; "--additional-mcp-config"; "--enable-mcp-server"; "--enable-all-github-mcp"; "--add-github-mcp"; "--mcp-github-auth"; "--acp"; "--share"; "--worktree"; "-C" ]
    extra |> List.tryFind (fun a -> starts |> List.exists (fun (s: string) -> (a.TrimStart().Replace(' ', '=') + "=").StartsWith(s, StringComparison.Ordinal)))

/// What `reins` proposes for a role: the folders its cards change, and the commands that check them. Copilot matches these tools
/// together with their first subcommand, any other command by its name.
let propose (folders: string list) (commands: string list) : string list =
    let withSub = set [ "git"; "gh"; "npm"; "pnpm"; "yarn"; "cargo"; "go"; "pip"; "mvn"; "gradle"; "dotnet" ]
    /// The program behind assignments and wrappers: a rule for a wrapper would allow any command.
    let rec program (words: string list) =
        let isOption (w: string) = w.StartsWith '-'
        match words with
        | w :: rest when Text.RegularExpressions.Regex.IsMatch(w, @"\A[A-Za-z_]\w*=") -> program rest
        | w :: rest when List.contains (fileName w) [ "env"; "nohup"; "time"; "nice"; "exec"; "command" ] -> program (List.skipWhile isOption rest)
        | w :: rest when List.contains (fileName w) [ "timeout"; "gtimeout" ] ->
            // options, some with a value, and the time
            program (rest |> List.skipWhile (fun w -> isOption w || Char.IsDigit w[0]))
        | _ -> words
    let shell (command: string) =
        match command.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray |> program with
        | exe :: sub :: _ when withSub.Contains exe && not (sub.StartsWith '-') -> Some $"shell({exe} {sub})"
        | exe :: _ when exe <> "cd" -> Some $"shell({exe}:*)"
        | _ -> None
    [ for f in folders -> $"""write({Text.RegularExpressions.Regex.Replace(f.TrimEnd '/', "[(){}]", "?")}/**)""" ]
    @ (commands |> List.collect (fun c -> Text.RegularExpressions.Regex.Split(c, @"&&|\|\||[;|\n]") |> List.ofArray) |> List.choose shell)
    |> List.distinct
