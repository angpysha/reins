module Agentic.Tool.Settings

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.PipelineHome

let backupDirName = ".backup"
let private keepBackups = 5
let private writeOptions = JsonSerializerOptions(WriteIndented = true)

/// User/host settings that an update must never lose. JSON files are enforced key-by-key;
/// other files are only backed up.
let settingsFiles =
    [ "pipeline.manifest.json"
      ".agents/pipeline.recommendation.json"
      ".mcp.json"
      ".cursor/mcp.json"
      ".cursor/hooks.json"
      ".cursor/cli.json"
      ".claude/settings.json"
      ".claude/settings.local.json"
      ".windsurf/mcp.json"
      ".specify/init-options.json"
      ".specify/extensions.yml" ]

/// Those of `settingsFiles` that a host reads and others write too.
let private hostFiles = settingsFiles |> List.filter (fun f -> f <> "pipeline.manifest.json" && not (f.StartsWith(".agents/", StringComparison.Ordinal)))

/// Manifest keys the tool owns: an update may change them. Everything else is user-owned.
let manifestToolOwned =
    set [ "pipeline_version"; "catalog_version"; "status"; "host"; "hosts"; "catalog_home"; "recommendation"
          "packs"; "agents"; "gates"; "adapt" ]

/// A JSON file that should hold an object. One that is there and cannot be read is never the same as none: who writes it
/// back would lose what it holds.
[<RequireQualifiedAccess>]
type JsonFile =
    | NotThere
    /// Why, with the place in it.
    | Unreadable of string
    | Object of JsonObject

/// The first key that stands twice in one object, and the line of the second.
let private givenTwice (text: string) : string option =
    let bytes = Text.Encoding.UTF8.GetBytes text
    let mutable reader = Utf8JsonReader(ReadOnlySpan<byte> bytes, JsonReaderOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true))
    let objects = Collections.Generic.Stack<Collections.Generic.HashSet<string>>()
    let mutable found = None
    while found.IsNone && reader.Read() do
        match reader.TokenType with
        | JsonTokenType.StartObject -> objects.Push(Collections.Generic.HashSet<string>(StringComparer.Ordinal))
        | JsonTokenType.EndObject -> objects.Pop() |> ignore
        | JsonTokenType.PropertyName ->
            let key = reader.GetString() |> Option.ofObj |> Option.defaultValue ""
            if not (objects.Peek().Add key) then
                let line = 1 + (bytes |> Seq.take (int reader.TokenStartIndex) |> Seq.filter ((=) 10uy) |> Seq.length)
                let shown = String.filter (Char.IsControl >> not) key
                let shown = if shown.Length > 60 then shown.Substring(0, 60) + "..." else shown
                found <- Some $"line {line}: the key \"{shown}\" is given twice in one object"
        | _ -> ()
    found

/// Nothing but blanks and comments.
let private nothingRx = Text.RegularExpressions.Regex(@"\A(?>\s+|//[^\n]*|/\*[\s\S]*?\*/)*\z", Text.RegularExpressions.RegexOptions.CultureInvariant)
let private isNothing (text: string) : bool = nothingRx.IsMatch text

/// A key given twice makes a file unreadable: `JsonNode` would throw at the first look into that object, far from the file.
/// One that somebody is just writing may be half there: `wait`, and it is read once more.
let readObjectWith (wait: unit -> unit) (path: string) : JsonFile =
    let read () =
        if not (File.Exists(path)) then
            JsonFile.NotThere
        else
            try
                let text = File.ReadAllText(path)
                try
                    match JsonNode.Parse(text, documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false)) with
                    | :? JsonObject as o -> JsonFile.Object o
                    | _ -> JsonFile.Unreadable "it holds no JSON object"
                with :? JsonException as e ->
                    JsonFile.Unreadable(
                        if isNothing text then "it is empty"
                        else
                            match e.LineNumber |> Option.ofNullable with
                            | Some line -> $"line {line + 1L}: " + (e.Message.Split " LineNumber:")[0]
                            | None -> givenTwice text |> Option.defaultValue e.Message)
            with ex ->
                JsonFile.Unreadable ex.Message
    match read () with
    | JsonFile.Unreadable _ ->
        wait ()
        read ()
    | found -> found

let readObject (path: string) : JsonFile = readObjectWith (fun () -> Threading.Thread.Sleep 100) path

/// None: not there, or not to be read. Only for a reader to whom both are the same.
let tryParseObject (path: string) : JsonObject option =
    match readObject path with
    | JsonFile.Object o -> Some o
    | _ -> None

/// Says that `file` (a path below `root`) is there and cannot be read, and where in it.
let fault (root: string) (file: string) : string option =
    match readObject (Path.Combine(root, file)) with
    | JsonFile.Unreadable why -> Some $"{file} cannot be read ({why})"
    | _ -> None

/// `fault` for a settings file of a host: one with nothing in it has no settings, as if it were not there.
let settingsFault (root: string) (file: string) : string option =
    fault root file |> Option.filter (fun _ -> try not (isNothing (File.ReadAllText(Path.Combine(root, file)))) with _ -> true)

/// Ends `verb` with the names of the files among `files` that are there and cannot be read. Before anything is written. A settings
/// file of a host with nothing in it is none of them; the manifest is, since a workspace has one.
let stopWhenUnreadable (verb: string) (root: string) (files: string list) : unit =
    match files |> List.choose (fun f -> if List.contains f hostFiles then settingsFault root f else fault root f) with
    | [] -> ()
    | faults ->
        for f in faults do eprintfn "ERROR %s" f
        raise (InvalidOperationException($"""{verb} stopped before any change, because it would write back what it cannot read: {String.Join("; ", faults)}. Correct the file, then run {verb} again"""))

// `orchestration.dispatch` (the T027 switch) is gone since D (T096): every lane runs on agent steps. A manifest that
// still has the key keeps it (user-owned, `verify` prints one INFO that it is ignored).

/// Spec 025 FR-001: `orchestration.lane_only` of the manifest, and what is wrong with it. A value that is no boolean counts as on.
let laneOnlyOf (manifest: JsonObject) : bool * string option =
    match manifest["orchestration"] with
    | :? JsonObject as o when o.ContainsKey "lane_only" ->
        match o["lane_only"] with
        | :? JsonValue as v when v.GetValueKind() = JsonValueKind.False -> false, None
        | :? JsonValue as v when v.GetValueKind() = JsonValueKind.True -> true, None
        | _ -> true, Some "orchestration.lane_only must be true or false; until it is, it counts as true"
    | _ -> false, None

let writeObject (path: string) (node: JsonObject) =
    ensureDir (Path.GetDirectoryName(path))
    PathSafety.SafeFile.Replace(path, node.ToJsonString(writeOptions) + Environment.NewLine)

/// Deep-add keys from `src` that are missing in `dst`. Never overwrites existing values.
let rec fillMissing (dst: JsonObject) (src: JsonObject) =
    for KeyValue(key, value) in src |> Seq.toList do
        match dst[key], value with
        | null, null -> ()
        | null, v -> dst[key] <- v.DeepClone()
        | (:? JsonObject as d), (:? JsonObject as s) -> fillMissing d s
        | _ -> ()

/// Empty template defaults ("" / null / [] / {}) are not user settings: filling them is allowed.
let private isEmptyDefault (node: JsonNode) =
    match node with
    | null -> true
    | :? JsonArray as a -> a.Count = 0
    | :? JsonObject as o -> o.Count = 0
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> String.IsNullOrWhiteSpace(s)
        | _ -> false
    | _ -> false

// ---------------------------------------------------------------------------
// Claude Code hooks in .claude/settings.json (T048, Q-B7)
// ---------------------------------------------------------------------------

/// The tool owns exactly the hook handlers whose command starts with this; every other entry is the user's.
let hookCommandPrefix = "reins hook"

/// Matcher of the PreToolUse entry: the file-modifying tools (Hooks.editTools).
let editToolsMatcher = "Edit|Write|MultiEdit|NotebookEdit"

/// Hook timeout in seconds (each hook time-boxes itself to a few seconds inside it).
let hookTimeoutSeconds = 10

/// Host built-in search tools; they count as the layer tools.yml declares for `host-search`.
let hostSearchTools = [ "Grep"; "Glob" ]

/// Spec 019: matcher of the pre-read hook (tools that read a file's content or search a path).
let readToolsMatcher = "Read|Grep|Glob"

/// Spec 023: tools that run a command without `Bash`, and those with which an agent sends a prompt into its own chat later.
let moreToolsMatcher = "Monitor|mcp__terminal__run_in_terminal|CronCreate|ScheduleWakeup"

/// Our entries: (event, matcher, command). Plain `reins hook <event>`: no shell syntax, quoting or
/// variables, so Git Bash, PowerShell and sh run it the same (FR-073). `postToolMatcher` limits
/// PostToolUse to the tools the usage log needs (Apply.postToolMatcher builds it from tools.yml).
let ourHookSpecs (postToolMatcher: string) : (string * string option * string) list =
    [ "SessionStart", None, "reins hook session-start"
      "UserPromptSubmit", None, "reins hook prompt-submit"
      "PreToolUse", Some editToolsMatcher, "reins hook pre-edit"
      // D4 (heuristic): a Bash call that runs `reins hook …` or writes the per-user run state is blocked while an
      // agent-step session is in progress.
      "PreToolUse", Some "Bash", "reins hook pre-bash"
      // Spec 023 FR-003, FR-013.
      "PreToolUse", Some moreToolsMatcher, "reins hook pre-bash"
      // Spec 019: protected secret files are not read into the conversation (Read, and Grep/Glob with a path).
      "PreToolUse", Some readToolsMatcher, "reins hook pre-read"
      "PostToolUse", Some postToolMatcher, "reins hook post-tool" ]

/// Spec 023 FR-007: what tells that the session of a card asked for a permission or has ended its turn. Only written when a role
/// runs in a session (`orchestration.run_in`). The hook writes a small state and says nothing, so it never holds anything up.
let sessionHookSpecs : (string * string option * string) list =
    [ "PermissionRequest", None, "reins hook session-state"
      "Notification", Some "permission_prompt", "reins hook session-state"
      "Stop", None, "reins hook session-state" ]

/// The command the tool was called before it became `reins`: `agentic-tool hook …`, also by path (`/usr/local/bin/agentic-tool`,
/// `C:\Tools\agentic-tool.exe`), quoted or not. `update` replaces such entries with the `reins hook …` form (the old name stays
/// here only for that migration, and in the Bash guards of Hooks.fs).
let private legacyHookRx =
    System.Text.RegularExpressions.Regex(
        """^\s*["']?([^\s"']*[/\\])?agentic-tool(\.exe)?["']?\s+hook(\s|$)""",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)

/// True for a handler command the tool owns: `reins hook …`, or the old `agentic-tool hook …` (any form above).
let isOurHookCommand (command: string) : bool =
    command.TrimStart().StartsWith(hookCommandPrefix, StringComparison.Ordinal) || legacyHookRx.IsMatch(command)

let private isOurHandler (h: JsonNode | null) =
    match h with
    | :? JsonObject as o ->
        match o["command"] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s -> isOurHookCommand s
            | _ -> false
        | _ -> false
    | _ -> false

/// Split a `hooks` object into the user's part (our handlers removed; a group or event emptied by that
/// removal is dropped) and our handlers as (event, matcher, handler), in file order.
let splitHooks (hooks: JsonObject) : JsonObject * (string * JsonNode option * JsonObject) list =
    let user = JsonObject()
    let ours = ResizeArray<string * JsonNode option * JsonObject>()
    for KeyValue(event, value) in hooks |> Seq.toList do
        match value with
        | :? JsonArray as groups ->
            let kept = JsonArray()
            let mutable removed = false
            for g in groups do
                match g with
                | :? JsonObject as group when (group["hooks"] :? JsonArray) ->
                    let handlers = group["hooks"] :?> JsonArray
                    let mine = handlers |> Seq.filter isOurHandler |> Seq.toList
                    let rest = handlers |> Seq.filter (fun h -> not (isOurHandler h)) |> Seq.toList
                    let matcher = match group["matcher"] with null -> None | m -> Some(m.DeepClone())
                    for h in mine do ours.Add((event, matcher, h.DeepClone().AsObject()))
                    if mine.IsEmpty then
                        kept.Add(group.DeepClone())
                    elif not rest.IsEmpty then
                        let copy = group.DeepClone().AsObject()
                        let arr = JsonArray()
                        for h in rest do arr.Add(match h with null -> null | n -> n.DeepClone())
                        copy["hooks"] <- arr
                        kept.Add(copy)
                    else
                        removed <- true
                | other -> kept.Add(match other with null -> null | n -> n.DeepClone())
            if kept.Count > 0 || not removed then user[event] <- kept
        | other -> user[event] <- (match other with null -> null | n -> n.DeepClone())
    user, (ours |> Seq.toList)

/// Append our handlers to a user `hooks` object, one matcher group per handler.
let private withOurs (user: JsonObject) (ours: (string * JsonNode option * JsonObject) list) : JsonObject =
    let result = user.DeepClone().AsObject()
    for (event, matcher, handler) in ours do
        let groups =
            match result[event] with
            | :? JsonArray as a -> a
            | _ ->
                let a = JsonArray()
                result[event] <- a
                a
        let g = JsonObject()
        match matcher with
        | Some m -> g["matcher"] <- m.DeepClone()
        | None -> ()
        let arr = JsonArray()
        arr.Add(handler.DeepClone())
        g["hooks"] <- arr
        groups.Add(g)
    result

let private desiredOurs (specs: (string * string option * string) list) : (string * JsonNode option * JsonObject) list =
    specs
    |> List.map (fun (event, matcher, command) ->
        let h = JsonObject()
        h["type"] <- JsonValue.Create("command")
        h["command"] <- JsonValue.Create(command)
        h["timeout"] <- JsonValue.Create(hookTimeoutSeconds)
        event, (matcher |> Option.map (fun m -> JsonValue.Create(m) :> JsonNode)), h)

let private setHooks (settings: JsonObject) (hadHooks: bool) (hooks: JsonObject) =
    if hooks.Count = 0 && not hadHooks then settings.Remove("hooks") |> ignore
    else settings["hooks"] <- hooks

/// The settings with our hook entries removed and `specs` (none: remove only) added once at the end of
/// each event. Every other entry stays as it is. Pure (returns a copy); idempotent.
let mergeHooks (settings: JsonObject) (specs: (string * string option * string) list) : JsonObject =
    let result = settings.DeepClone().AsObject()
    let user, ours =
        match result["hooks"] with
        | :? JsonObject as h -> splitHooks h
        | _ -> JsonObject(), []
    // Keep a `hooks` key the user has (even `{}`); drop one that only held our entries.
    let userHadHooks =
        match settings["hooks"] with
        | :? JsonObject -> user.Count > 0 || ours.IsEmpty
        | _ -> false
    match settings["hooks"] with
    | null
    | :? JsonObject -> setHooks result userHadHooks (withOurs user (desiredOurs specs))
    | _ -> () // not an object: not ours to repair
    result

/// For `update`: the snapshot's user hooks plus the hooks the tool just wrote, so `enforce` restores the
/// user's entries but never brings back (or drops) ours.
let private alignHooks (snapshot: JsonObject) (current: JsonObject) : JsonObject =
    let snap = snapshot.DeepClone().AsObject()
    let currentOurs =
        match current["hooks"] with
        | :? JsonObject as h -> snd (splitHooks h)
        | _ -> []
    match snap["hooks"] with
    | :? JsonObject as h ->
        let user, _ = splitHooks h
        setHooks snap (user.Count > 0) (withOurs user currentOurs)
    | null when not currentOurs.IsEmpty -> snap["hooks"] <- withOurs (JsonObject()) currentOurs
    | _ -> ()
    snap

/// D4/P2: our handler `command` for `event` (with `matcher`, when given) is in `<target>/.claude/settings.json`.
/// Never throws.
let hookInstalled (target: string) (event: string) (matcher: string option) (command: string) : bool =
    try
        match tryParseObject (Path.Combine(target, ".claude", "settings.json")) with
        | Some s ->
            match s["hooks"] with
            | :? JsonObject as h ->
                snd (splitHooks h)
                |> List.exists (fun (ev, m, handler) ->
                    ev = event
                    && (match matcher with
                        | None -> true
                        | Some want ->
                            match m with
                            | Some(:? JsonValue as v) -> (match v.TryGetValue<string>() with | true, x -> x = want | _ -> false)
                            | _ -> false)
                    && (match handler["command"] with
                        | :? JsonValue as v ->
                            match v.TryGetValue<string>() with
                            | true, c -> c.Trim() = command
                            | _ -> false
                        | _ -> false))
            | _ -> false
        | None -> false
    with _ -> false

/// D4: our `reins hook prompt-submit` handler is in `<target>/.claude/settings.json` under UserPromptSubmit
/// (the hook that records the human's gate answers). Never throws.
let promptHookInstalled (target: string) : bool =
    hookInstalled target "UserPromptSubmit" None "reins hook prompt-submit"

/// P2: the hooks gate attestation needs on Claude Code (prompt-submit records the answers, pre-bash guards them and
/// binds the chat) that are missing from `.claude/settings.json`, by name.
let attestHooksMissing (target: string) : string list =
    [ if not (promptHookInstalled target) then yield "UserPromptSubmit → reins hook prompt-submit"
      if not (hookInstalled target "PreToolUse" (Some "Bash") "reins hook pre-bash") then yield "PreToolUse Bash → reins hook pre-bash" ]

/// Spec 019: the secret-protection hooks (besides prompt-submit and pre-bash, required above) missing from
/// `.claude/settings.json`, by name.
let secretHooksMissing (target: string) : string list =
    [ if not (hookInstalled target "PreToolUse" (Some editToolsMatcher) "reins hook pre-edit") then yield $"PreToolUse {editToolsMatcher} → reins hook pre-edit"
      if not (hookInstalled target "PreToolUse" (Some readToolsMatcher) "reins hook pre-read") then yield $"PreToolUse {readToolsMatcher} → reins hook pre-read"
      if not (hookInstalled target "PostToolUse" None "reins hook post-tool") then yield "PostToolUse → reins hook post-tool" ]

/// The hook on what an agent sends to its own chat later is there.
let laterHookInstalled (target: string) : bool = hookInstalled target "PreToolUse" (Some moreToolsMatcher) "reins hook pre-bash"

/// The file Claude Code writes the permissions of this computer into; Copilot reads it too.
let localSettings = ".claude/settings.local.json"
let private hostSettings = ".claude/settings.json"
let private copilotSettings = [ ".github/copilot/settings.json"; ".github/copilot/settings.local.json" ]

let private isSwitchedOff (o: JsonObject) : bool =
    match o["disableAllHooks"] with
    | null -> false
    | v -> v.GetValueKind() = System.Text.Json.JsonValueKind.True

let private textOf (file: string) : string = try (let text = File.ReadAllText file in if isNothing text then "" else text) with _ -> ""
let private switchRx = System.Text.RegularExpressions.Regex "\"disableAllHooks\"\\s*:\\s*true"

/// The settings files with hooks of these hosts that are there and cannot be read: nobody knows which hooks are in them.
let unreadableHooks (hosts: string list) (target: string) : string list =
    [ hostSettings; localSettings ] @ (if List.contains "copilot" hosts then copilotSettings else []) |> List.choose (settingsFault target)

/// The settings file of the project that switches every hook off (`disableAllHooks`) for one of these hosts, when one does. In a
/// file that we cannot read, the word is enough: a host may read it.
let hooksSwitchedOff (hosts: string list) (target: string) : string option =
    [ hostSettings; localSettings ] @ (if List.contains "copilot" hosts then copilotSettings else [])
    |> List.tryFind (fun file ->
        let path = Path.Combine(target, file)
        match tryParseObject path with
        | Some o -> isSwitchedOff o
        | None -> switchRx.IsMatch(textOf path))

/// The events of a `hooks` object that have a hook.
let private eventsOf (hooks: JsonObject) : string list =
    [ for KeyValue(event, groups) in hooks do match groups with null -> () | :? JsonArray as a when a.Count = 0 -> () | _ -> event ]

/// A hook on one of these can answer `allow` where the host would have asked or denied.
let answeringEvents = [ "PreToolUse"; "PermissionRequest" ]

/// The hooks in the local settings, and for Copilot in its own files, that are not ours: each file with its events.
let otherHooks (host: string) (target: string) : (string * string list) list =
    [ for file in localSettings :: (if host = "copilot" then copilotSettings else []) do
          match tryParseObject (Path.Combine(target, file)) |> Option.bind (fun o -> match o["hooks"] with :? JsonObject as h -> Some h | _ -> None) with
          | Some hooks ->
              match eventsOf (fst (splitHooks hooks)) with
              | [] -> ()
              | events -> file, events |> List.map (String.filter Char.IsLetterOrDigit)
          | None -> () ]

/// What counts of `localSettings` for the protected files: its hooks and the switch when it is on, and nothing when it has neither.
/// The rest changes with every permission the human gives. A text that is no JSON, also after `wait` (the host may just be writing
/// it), counts as a whole when it names one of the two.
let rec private localPart (retry: (unit -> unit) option) (file: string) : string option =
    match tryParseObject file, retry with
    | Some o, _ ->
        [ match o["hooks"] with
          | :? JsonObject as h -> for event in eventsOf h do $"{event}={(Option.ofObj h[event]).Value.ToJsonString()}"
          | _ -> ()
          if isSwitchedOff o then "disableAllHooks" ]
        |> function [] -> None | given -> Some(String.Join("\n", given))
    | None, Some wait when File.Exists file ->
        wait ()
        localPart None file
    | None, _ ->
        match textOf file with
        | text when text.Contains "\"hooks\"" || text.Contains "\"disableAllHooks\"" -> Some text
        | _ -> None

let hooksOfLocalWith (wait: unit -> unit) (file: string) : string option = localPart (Some wait) file
let hooksOfLocal (file: string) : string option = hooksOfLocalWith (fun () -> System.Threading.Thread.Sleep 100) file

/// Those of `sessionHookSpecs` that are missing, by event.
let sessionHooksMissing (target: string) : string list =
    [ for event, matcher, command in sessionHookSpecs do if not (hookInstalled target event matcher command) then event ]

/// Write our hook entries (`specs`) into `<target>/.claude/settings.json`, or remove ours (`[]`).
/// Creates the file only to install; writes only when something changed. Returns whether it wrote.
let applyClaudeHooks (target: string) (specs: (string * string option * string) list) : bool =
    let install = not specs.IsEmpty
    let path = Path.Combine(target, ".claude", "settings.json")
    match readObject path with
    | JsonFile.Unreadable why when (settingsFault target ".claude/settings.json").IsSome ->
        eprintfn "WARN %s cannot be read (%s); its hooks stay as they are" path why
        false
    | JsonFile.NotThere | JsonFile.Unreadable _ when not install -> false
    | found ->
        let existing = match found with JsonFile.Object o -> Some o | _ -> None
        let current = existing |> Option.defaultWith (fun () -> JsonObject())
        let merged = mergeHooks current specs
        if existing.IsSome && JsonNode.DeepEquals(current, merged) then false
        else
            ensureDir (Path.GetDirectoryName(path))
            PathSafety.SafeFile.Replace(path, merged.ToJsonString(writeOptions) + Environment.NewLine)
            true

/// Returns the list of restored key paths. `allow` says which top-level keys may change.
let rec private enforceObject (current: JsonObject) (snapshot: JsonObject) (prefix: string) (allow: string -> bool) =
    let restored = ResizeArray<string>()
    for KeyValue(key, snapValue) in snapshot |> Seq.toList do
        let path = if prefix = "" then key else prefix + "." + key
        if not (allow path) then
            match current[key], snapValue with
            | (:? JsonObject as c), (:? JsonObject as s) ->
                restored.AddRange(enforceObject c s path allow)
            | null, null when current.ContainsKey(key) -> ()
            | cur, snap when isEmptyDefault snap && not (isNull cur) -> ()
            | cur, snap ->
                if not (JsonNode.DeepEquals(cur, snap)) then
                    current[key] <- (if isNull snap then null else snap.DeepClone())
                    restored.Add(path)
    restored |> Seq.toList

let private allowFor (relative: string) : string -> bool =
    if relative = "pipeline.manifest.json" then
        fun path -> manifestToolOwned.Contains(path.Split('.').[0])
    elif relative = ".agents/pipeline.recommendation.json" then
        fun _ -> true // written by `reins recommend` / adapt on purpose
    else
        fun _ -> false

/// The JSON files among `settingsFiles`.
let jsonSettings = settingsFiles |> List.filter (fun f -> f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))

type Backup = { Root: string; Files: string list }

/// Copy every existing settings file into `.agents/.backup/<utc-ts>/` (keeps the last 5). A folder with `speckit/` in it is
/// never deleted: it may hold the only copy of what a user wrote (SpecKitBackup.fs).
let snapshot (target: string) : Backup =
    let stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'")
    let backupsRoot = Path.Combine(target, ".agents", backupDirName)
    let root = Path.Combine(backupsRoot, stamp)
    let saved = ResizeArray<string>()
    for rel in settingsFiles do
        let src = Path.Combine(target, rel)
        if File.Exists(src) then
            let dst = Path.Combine(root, rel)
            ensureDir (Path.GetDirectoryName(dst))
            PathSafety.SafeFile.Copy(src, dst, true)
            saved.Add(rel)
    if Directory.Exists(backupsRoot) then
        Directory.GetDirectories(backupsRoot)
        |> Array.filter (fun d -> not (Directory.Exists(Path.Combine(d, "speckit"))))
        |> Array.sortDescending
        |> Array.indexed
        |> Array.filter (fun (i, _) -> i >= keepBackups)
        |> Array.map snd
        |> Array.iter (fun d -> try PathSafety.SafeDir.Delete(d, true) with _ -> ())
    { Root = root; Files = saved |> Seq.toList }

/// Re-apply user values from the backup over whatever the update wrote. Additions made by the
/// update stay; changed/removed user values are restored. Returns "file: key" entries restored. `say` gets a line for a file
/// that could not be read, so that nothing of it was compared.
let enforceSaying (say: string -> unit) (target: string) (backup: Backup) =
    let restored = ResizeArray<string>()
    for rel in backup.Files do
        let saved = Path.Combine(backup.Root, rel)
        let current = Path.Combine(target, rel)
        if rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase) then
            match readObject saved, tryParseObject current with
            | JsonFile.Object snap, Some cur ->
                // Hook entries the tool owns follow the current apply, not the backup (T048).
                let snap = if rel = ".claude/settings.json" then alignHooks snap cur else snap
                let keys = enforceObject cur snap "" (allowFor rel)
                if not keys.IsEmpty then
                    writeObject current cur
                    for k in keys do restored.Add($"{rel}: {k}")
                else
                    // Same JSON, other bytes (a step re-serialised the file): put the user's bytes back (D17).
                    match tryParseObject saved, tryParseObject current with
                    | Some a, Some b when JsonNode.DeepEquals(a, b) && File.ReadAllBytes saved <> File.ReadAllBytes current ->
                        PathSafety.SafeFile.Copy(saved, current, true)
                    | _ -> ()
            | JsonFile.Object _, None ->
                ensureDir (Path.GetDirectoryName(current))
                PathSafety.SafeFile.Copy(saved, current, true)
                restored.Add($"{rel}: (whole file)")
            | JsonFile.Unreadable _, _ when (settingsFault backup.Root rel).IsNone -> ()
            | JsonFile.Unreadable why, _ -> say $"WARN {rel} could not be read before ({why}), so its values were not compared and none was put back; the file as it was: {saved}"
            | JsonFile.NotThere, _ -> ()
        elif not (File.Exists(current)) then
            ensureDir (Path.GetDirectoryName(current))
            PathSafety.SafeFile.Copy(saved, current, true)
            restored.Add($"{rel}: (whole file)")
    restored |> Seq.toList

let enforce (target: string) (backup: Backup) = enforceSaying (eprintfn "%s") target backup
