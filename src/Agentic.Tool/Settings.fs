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

/// Manifest keys the tool owns: an update may change them. Everything else is user-owned.
let manifestToolOwned =
    set [ "pipeline_version"; "catalog_version"; "status"; "host"; "hosts"; "catalog_home"; "recommendation"
          "packs"; "agents"; "gates"; "adapt" ]

let tryParseObject (path: string) : JsonObject option =
    if not (File.Exists(path)) then
        None
    else
        try
            match JsonNode.Parse(File.ReadAllText(path), documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)) with
            | :? JsonObject as o -> Some o
            | _ -> None
        with _ ->
            None

// `orchestration.dispatch` (the T027 switch) is gone since D (T096): every lane runs on agent steps. A manifest that
// still has the key keeps it (user-owned, `verify` prints one INFO that it is ignored).

let writeObject (path: string) (node: JsonObject) =
    ensureDir (Path.GetDirectoryName(path))
    PathSafety.SafeFile.WriteAllText(path, node.ToJsonString(writeOptions) + Environment.NewLine)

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
      // Spec 019: protected secret files are not read into the conversation (Read, and Grep/Glob with a path).
      "PreToolUse", Some readToolsMatcher, "reins hook pre-read"
      "PostToolUse", Some postToolMatcher, "reins hook post-tool" ]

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

/// Write our hook entries (`specs`) into `<target>/.claude/settings.json`, or remove ours (`[]`).
/// Creates the file only to install; writes only when something changed. Returns whether it wrote.
let applyClaudeHooks (target: string) (specs: (string * string option * string) list) : bool =
    let install = not specs.IsEmpty
    let path = Path.Combine(target, ".claude", "settings.json")
    match tryParseObject path with
    | None when not install -> false
    | None when File.Exists(path) ->
        eprintfn "WARN %s is not a JSON object; hooks not installed" path
        false
    | existing ->
        let current = existing |> Option.defaultWith (fun () -> JsonObject())
        let merged = mergeHooks current specs
        if existing.IsSome && JsonNode.DeepEquals(current, merged) then false
        else
            ensureDir (Path.GetDirectoryName(path))
            PathSafety.SafeFile.WriteAllText(path, merged.ToJsonString(writeOptions) + Environment.NewLine)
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

type Backup = { Root: string; Files: string list }

/// Copy every existing settings file into `.agents/.backup/<utc-ts>/` (keeps the last 5).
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
        |> Array.sortDescending
        |> Array.indexed
        |> Array.filter (fun (i, _) -> i >= keepBackups)
        |> Array.map snd
        |> Array.iter (fun d -> try PathSafety.SafeDir.Delete(d, true) with _ -> ())
    { Root = root; Files = saved |> Seq.toList }

/// Re-apply user values from the backup over whatever the update wrote. Additions made by the
/// update stay; changed/removed user values are restored. Returns "file: key" entries restored.
let enforce (target: string) (backup: Backup) =
    let restored = ResizeArray<string>()
    for rel in backup.Files do
        let saved = Path.Combine(backup.Root, rel)
        let current = Path.Combine(target, rel)
        if rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase) then
            match tryParseObject saved, tryParseObject current with
            | Some snap, Some cur ->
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
            | Some _, None ->
                ensureDir (Path.GetDirectoryName(current))
                PathSafety.SafeFile.Copy(saved, current, true)
                restored.Add($"{rel}: (whole file)")
            | None, _ -> ()
        elif not (File.Exists(current)) then
            ensureDir (Path.GetDirectoryName(current))
            PathSafety.SafeFile.Copy(saved, current, true)
            restored.Add($"{rel}: (whole file)")
    restored |> Seq.toList
