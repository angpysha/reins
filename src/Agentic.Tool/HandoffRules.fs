module Agentic.Tool.HandoffRules

// Pure handoff refusal rules for dynamic agent dispatch (agent-step-and-cli.md "Handoff").
// No IO: the file-exists predicate and the changed-file list are passed in.
// Every reason is a string `code` or `code: detail`; the code is the stable part.

open System
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// Hard bound on the handoff file (FR-013 / contract: 8 KB).
let maxHandoffBytes = 8192
let maxSummaryChars = 800
/// `outputs.marks` of one card (spec 022 FR-029). An agent that marks everything makes the marks worthless.
let maxMarks = 5
/// What a mark of an agent can say about a file.
let markKinds = [ "destructive"; "access"; "money"; "business logic"; "migration"; "structure" ]

/// Names an agent may not use inside `outputs` (data-model.md "Handoff").
let reservedOutputNames =
    [ "integration"; "model"; "options"; "input"; "key"; "role"; "card_path"; "handoff_path"; "fix_tasks" ]

let private resultValues = [ "done"; "failed"; "blocked" ]

/// The parts of the step card the rules need.
type CardInfo =
    { TaskId: string option
      RequiredOutputs: string list
      /// Globs; empty means the FR-095 check is skipped.
      DeclaredFiles: string list
      /// `modules[]` of the card: every one must appear in `modules_loaded` (FR-036, T075).
      Modules: string list
      /// Module names of the dispatched agent's own `INDEX.md`; None = no index to check against.
      KnownModules: string list option
      /// The lane delivers code (registry `delivers_code`): a required `parallel_tasks` must not be empty.
      DeliversCode: bool }

/// Value type of a known output name; a required output with a type is checked, any other only for presence.
type OutputType =
    /// `[{id, title, files[]}]`, every `files` a non-empty list of strings (FR-093).
    | TaskList
    | Bool
    | NonNegativeInt

/// Type table of the outputs the lanes rely on (tasks.md "Handoff outputs the lanes rely on").
let outputTypes: Map<string, OutputType> =
    Map.ofList [ "parallel_tasks", TaskList; "touches_security", Bool; "remaining", NonNegativeInt; "prior_work_stop", Bool ]

type FilesCheck =
    | Checked
    | Skipped

type Verdict =
    { Reasons: string list
      FilesCheck: FilesCheck }

let filesCheckName (c: FilesCheck) : string =
    match c with
    | Checked -> "checked"
    | Skipped -> "skipped"

/// Normalise a repo-relative path (R5): forward slashes, repeated separators collapsed, `.` segments dropped (so no
/// leading "./"); a trailing `/` (a directory entry) is kept. `..` segments are kept as written (refused elsewhere).
let normalizePath (path: string) : string =
    if isNull path then path
    else
        let p = path.Replace('\\', '/')
        let segs = p.Split('/') |> Array.filter (fun s -> s <> "" && s <> ".")
        let joined = String.Join("/", segs)
        let lead = if p.StartsWith("/", StringComparison.Ordinal) then "/" else ""
        let trail = if p.EndsWith("/", StringComparison.Ordinal) && joined <> "" then "/" else ""
        lead + joined + trail

/// Q9/Q15: the form every path comparison uses: `normalizePath`, Unicode NFC (macOS hands out NFD names) and lower
/// case (one file on macOS and Windows; on Linux comparing case-insensitively only refuses or serialises more).
let pathKey (path: string) : string =
    if isNull path then path
    else
        let n = normalizePath path
        (try n.Normalize(NormalizationForm.FormC) with _ -> n).ToLowerInvariant()

/// Match a repo-relative path against a glob. `*` and `?` stay inside one segment, `**` crosses
/// segments (`**/` also matches zero directories). Both sides use forward slashes; both are compared as `pathKey`
/// (NFC, case-insensitive).
let globMatch (glob: string) (path: string) : bool =
    let g = pathKey glob
    let sb = StringBuilder("^")
    let mutable i = 0
    while i < g.Length do
        let c = g[i]
        if c = '*' && i + 1 < g.Length && g[i + 1] = '*' then
            if i + 2 < g.Length && g[i + 2] = '/' then
                sb.Append("(?:.*/)?") |> ignore
                i <- i + 3
            else
                sb.Append(".*") |> ignore
                i <- i + 2
        elif c = '*' then
            sb.Append("[^/]*") |> ignore
            i <- i + 1
        elif c = '?' then
            sb.Append("[^/]") |> ignore
            i <- i + 1
        else
            sb.Append(Regex.Escape(string c)) |> ignore
            i <- i + 1
    sb.Append("$") |> ignore
    Regex.IsMatch(pathKey path, sb.ToString(), RegexOptions.CultureInvariant)

let private isAgentState (path: string) =
    (pathKey path).StartsWith("_code_agent/", StringComparison.Ordinal)

/// One `declared_files` entry against a changed path. An entry ending in `/` is a directory and matches
/// every file under it; any other entry is a glob (`globMatch`). Compared as `pathKey` (NFC, case-insensitive).
let declaredMatch (entry: string) (path: string) : bool =
    let e = pathKey entry
    if e.EndsWith("/", StringComparison.Ordinal) then
        (pathKey path).StartsWith(e, StringComparison.Ordinal)
    else
        globMatch e path

// ---------------------------------------------------------------------------
// Q10: protected areas. One list: a declared file or glob may not target them and a step's diff may never touch them,
// whatever the declared set says (tool state, engine state, git internals, host configuration).
// ---------------------------------------------------------------------------

/// Protected project areas (lower case, forward slashes; a trailing `/` is a folder). `_code_agent/` is tool state:
/// the step's own run folder is where its handoff goes, but no declared file may name anything in it.
let protectedAreas =
    [ ".git/"; ".specify/"; "_code_agent/"; ".agents/"; ".claude/"; ".cursor/"; ".windsurf/"; ".github/copilot/"; ".github/hooks/"; ".github/skills/"; ".github/extensions/"; ".gemini/"
      ".opencode/"; "pipeline.manifest.json"; ".mcp.json"; ".gitleaks.toml"; ".gitleaksignore" ]

/// The protected area a path lies in, else None (compared as `pathKey`). A `.git` folder is protected at any depth (spec
/// 021: the git internals of a nested repository).
let protectedAreaOf (path: string) : string option =
    let p = pathKey path
    protectedAreas
    |> List.tryFind (fun a ->
        if a.EndsWith("/") then p = a.TrimEnd('/') || p.StartsWith(a, StringComparison.Ordinal) else p = a || p.StartsWith(a + "/", StringComparison.Ordinal))
    |> Option.orElseWith (fun () -> if p.Split('/') |> Array.contains ".git" then Some ".git/" else None)

/// Host and tool files that change in normal use while a card is out; never protected (U5) and never a change of the step,
/// in the workspace and in each repo of it. The tool status files among them are therefore writable by an agent
/// (core/enforcement.yml says so).
let volatileEntries =
    [ ".claude/settings.local.json"; ".claude/projects/"; ".claude/todos/"; ".claude/shell-snapshots/"; ".claude/worktrees/"
      ".claude/statsig/"; ".agents/tools.status.json"; ".agents/.backup/"; ".agents/workspace.notice.json"
      ".agents/workspace.confirmed.json"; ".agents/vendored.status.json" ]

/// `path` (relative to a repository) is one of `volatileEntries`, or was to become one.
let isVolatile (path: string) : bool =
    let p = pathKey (PathSafety.becomes path |> Option.defaultValue path)
    volatileEntries
    |> List.exists (fun e -> if e.EndsWith '/' then p.StartsWith(e, StringComparison.Ordinal) || p = e.TrimEnd '/' else p = e)

let private hasWildcardChar (s: string) = s.Contains('*') || s.Contains('?') || s.Contains('[')

/// Q10: why a declared file entry (a `parallel_tasks[].files` item or a card's declared file) is refused beyond
/// `fileEntryProblem`: a glob with no literal folder before its first wildcard (`*`, `**`, `**/*`, `*.md`), or an entry
/// whose literal part lies in (or contains) a protected area, or one that names a `.git` folder below a wildcard. (A
/// wildcard that might reach a `.git` folder is not refused for it: git never lists one as changed, and the fingerprint of
/// the protected areas judges it.)
let declaredAreaProblem (entry: string) : string option =
    let n = pathKey entry
    let segs = n.TrimEnd('/').Split('/')
    let literal = segs |> Array.takeWhile (fun s -> not (hasWildcardChar s))
    if literal.Length < segs.Length && literal.Length = 0 then Some "bare glob"
    else
        let lit = String.Join("/", literal)
        match protectedAreaOf lit with
        | Some a -> Some("protected:" + a)
        | None when segs |> Array.contains ".git" -> Some "protected:.git/"
        | None ->
            // A glob whose literal folder holds a protected area (`.github/**` holds `.github/hooks/`).
            if literal.Length < segs.Length then
                protectedAreas |> List.tryFind (fun a -> a.StartsWith(lit + "/", StringComparison.Ordinal)) |> Option.map (fun a -> "protected:" + a)
            else None

/// Give every declared entry that names an existing directory a trailing `/`, so it matches the files
/// under it. The caller passes the directory test (relative to the repo root); this module does no IO.
let markDirectories (isDirectory: string -> bool) (declared: string list) : string list =
    declared
    |> List.map (fun d ->
        let n = normalizePath d
        if n.EndsWith("/", StringComparison.Ordinal) || n.Contains('*') || n.Contains('?') || not (isDirectory n) then n
        else n + "/")

/// FR-095: changed paths outside the declared entries (globs or directories). `_code_agent/` paths are
/// ignored. No declared entries: the check is skipped and no reason is produced.
let outOfSetFiles (declared: string list) (changed: string list) : FilesCheck * string list =
    if List.isEmpty declared then
        Skipped, []
    else
        let outside =
            changed
            |> List.filter (fun p -> not (isAgentState p))
            |> List.filter (fun p -> not (declared |> List.exists (fun g -> declaredMatch g p)))
            |> List.map normalizePath
            |> List.distinct
        Checked, outside

let private hasWildcard (s: string) = s.Contains('*') || s.Contains('?')

/// Directory part of a glob before its first wildcard segment (`src/**/*.fs` → `src`, `*.md` → ``).
let private literalPrefix (glob: string) : string =
    glob.Split('/') |> Array.takeWhile (fun seg -> not (hasWildcard seg)) |> String.concat "/"

let private under (dir: string) (path: string) =
    dir = "" || path = dir || path.StartsWith(dir + "/", StringComparison.Ordinal)

/// FR-094: two declared entries may name the same file. Equal paths, one a directory prefix of the other,
/// or a glob that matches the other entry. Two globs overlap when one literal prefix lies under the other
/// (conservative: a false positive only serialises two tasks).
let entriesOverlap (a: string) (b: string) : bool =
    // R5: compared normalised and case-INSENSITIVELY on every OS (`SRC/A.txt`, `src/./a.txt`, `src//a.txt` and
    // `src/a.txt` are one file on macOS and Windows; holding more on Linux only serialises two tasks).
    // Q9: NFC too (`café` typed and `café` from a macOS file name are one file).
    let a = (pathKey a).TrimEnd('/')
    let b = (pathKey b).TrimEnd('/')
    if a = "" || b = "" then false
    else
        match hasWildcard a, hasWildcard b with
        | false, false -> under a b || under b a
        | true, true ->
            let pa, pb = literalPrefix a, literalPrefix b
            under pa pb || under pb pa
        | true, false
        | false, true ->
            let g, p = if hasWildcard a then a, b else b, a
            let lp = literalPrefix g
            globMatch g p
            // `p` is a directory that holds the glob's area.
            || under p lp
            // `p` may be a directory inside a recursive glob.
            || (under lp p && g.Contains("**"))

/// The first overlapping pair of two declared file sets, if any.
let filesOverlap (xs: string list) (ys: string list) : (string * string) option =
    xs |> List.tryPick (fun x -> ys |> List.tryFind (entriesOverlap x) |> Option.map (fun y -> x, y))

let private tryString (node: JsonNode | null) : string option =
    match node with
    | :? JsonValue as v ->
        let mutable s = null
        if v.TryGetValue<string>(&s) && not (isNull s) then Some s else None
    | _ -> None

let private stringList (node: JsonNode | null) : string list option =
    match node with
    | :? JsonArray as arr ->
        let items = arr |> Seq.map tryString |> List.ofSeq
        if items |> List.forall Option.isSome then Some(items |> List.choose id) else None
    | _ -> None

let private nonBlankString (node: JsonNode | null) : string option =
    tryString node |> Option.filter (fun s -> not (String.IsNullOrWhiteSpace s))

/// True when `s` holds a control character (line breaks, tab, NUL, DEL, C1, Unicode line/paragraph separators).
let hasControlChar (s: string) : bool =
    s |> Seq.exists (fun c -> Char.IsControl c || c = '\u2028' || c = '\u2029' || c = '\u0085')

/// True when `s` holds a Unicode format character (category Cf: bidi overrides and marks, zero-width characters), which
/// make shown text differ from what it names (R13).
let hasFormatChar (s: string) : bool =
    s |> Seq.exists (fun c -> Globalization.CharUnicodeInfo.GetUnicodeCategory c = Globalization.UnicodeCategory.Format)

/// `s` without format characters (for a message that must not carry them).
let withoutFormatChars (s: string) : string =
    if isNull s || not (hasFormatChar s) then s
    else String(s |> Seq.filter (fun c -> Globalization.CharUnicodeInfo.GetUnicodeCategory c <> Globalization.UnicodeCategory.Format) |> Seq.toArray)

/// Defence in depth for text built from handoff data (briefs, hook output, cards): every control character, line
/// break included, becomes a space, so a value can never start a new line.
let oneLine (s: string) : string =
    if isNull s || not (hasControlChar s) then s
    else String(s |> Seq.map (fun c -> if Char.IsControl c || c = '\u2028' || c = '\u2029' || c = '\u0085' then ' ' else c) |> Seq.toArray)

/// Task id grammar of `parallel_tasks[].id` (E2): it becomes a run key part, a brief line and a tracker id.
/// It starts with a letter or digit (R13: `.`, `..` and `-` are refused).
let taskIdPattern = Regex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled)

let maxTaskTitleChars = 200

/// Why a declared file entry is not a project-relative path (E1), else None: empty or blank, a control character,
/// absolute (POSIX `/x`, Windows `C:\x` or `C:x`, UNC `\\h\s` or `//h/s`), home-relative `~`, or any `..` segment.
/// R13/R5 add: a format or bidi character; leading or trailing space; `$`, `%` or `:` (a variable, an encoding, a
/// URL or a drive is never a project path here); a segment that ends with a space or a dot (Windows drops it, so it
/// names another file). Segments are checked after `normalizePath` (so `./` and `//` are fine).
let fileEntryProblem (entry: string) : string option =
    if isNull entry || String.IsNullOrWhiteSpace entry then Some "empty"
    elif hasControlChar entry then Some "control character"
    elif hasFormatChar entry then Some "format character"
    else
        let e = entry.Trim()
        let isDrive = e.Length >= 2 && Char.IsLetter e[0] && e[1] = ':'
        if e.StartsWith("/") || e.StartsWith("\\") || isDrive || e.StartsWith("~") then Some "outside the project"
        elif e.Split([| '/'; '\\' |]) |> Array.exists (fun seg -> seg.Trim() = "..") then Some "outside the project"
        elif e <> entry then Some "alias"
        elif e.IndexOfAny([| '$'; '%'; ':' |]) >= 0 then Some "alias"
        else
            let n = normalizePath e
            if n = "" then Some "empty"
            elif n.TrimEnd('/').Split('/') |> Array.exists (fun seg -> seg.EndsWith(" ") || seg.EndsWith(".")) then Some "alias"
            else None

/// The text of a `fileEntryProblem` code (or `link`) for a refusal message.
let fileProblemText (code: string) : string =
    match code with
    | "outside the project" -> "file outside the project"
    | "control character" -> "file has a control character or line break"
    | "format character" -> "file has a Unicode format or bidi character"
    | "alias" -> "file is not a plain project path (no leading or trailing space, no segment ending in a space or dot, no $, % or :)"
    | "link" -> "file outside the project (through a link)"
    | "bare glob" -> "a glob with no literal folder before its first wildcard (*, **, *.md) names the whole project; start it with a folder (src/**)"
    | c when c.StartsWith("protected:") -> $"file in the protected area {c.Substring(10)} (tool, engine, git and host state; never a task file)"
    | _ -> "file is empty"

/// Typed check of one present output: `invalid_output: <name>: <why>` reasons (none when valid).
let typedOutputReasonsWith (escapes: string -> bool) (name: string) (t: OutputType) (deliversCode: bool) (node: JsonNode | null) : string list =
    let bad (why: string) = sprintf "invalid_output: %s: %s" name why
    match t with
    | Bool ->
        match node with
        | :? JsonValue as v when v.GetValueKind() = Json.JsonValueKind.True || v.GetValueKind() = Json.JsonValueKind.False -> []
        | _ -> [ bad "not true or false" ]
    | NonNegativeInt ->
        match node with
        | :? JsonValue as v when v.GetValueKind() = Json.JsonValueKind.Number ->
            let mutable n = 0L
            if v.TryGetValue<int64>(&n) && n >= 0L then [] else [ bad "not an integer >= 0" ]
        | _ -> [ bad "not an integer >= 0" ]
    | TaskList ->
        match node with
        | :? JsonArray as arr ->
            if arr.Count = 0 then
                if deliversCode then [ bad "empty list in a lane that delivers code" ] else []
            else
                let items = arr |> Seq.toList
                let perItem =
                    items
                    |> List.mapi (fun i n ->
                        match n with
                        | :? JsonObject as o ->
                            let id = nonBlankString o["id"]
                            // E2: the label never echoes an id outside the grammar (it may hold a line break).
                            let label =
                                match id with
                                | Some v when taskIdPattern.IsMatch v -> sprintf "item %d (%s)" i v
                                | _ -> sprintf "item %d" i
                            [ match id with
                              | None -> yield bad (sprintf "%s has no string id" label)
                              | Some v when not (taskIdPattern.IsMatch v) ->
                                  yield bad (sprintf "%s id must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ (starts with a letter or digit; no spaces, control characters or line breaks)" label)
                              | Some _ -> ()
                              match nonBlankString o["title"] with
                              | None -> yield bad (sprintf "%s has no string title" label)
                              | Some t when hasControlChar t -> yield bad (sprintf "%s title has a control character or line break" label)
                              | Some t when hasFormatChar t -> yield bad (sprintf "%s title has a Unicode format or bidi character" label)
                              | Some t when t.Length > maxTaskTitleChars ->
                                  yield bad (sprintf "%s title is %d chars > %d" label t.Length maxTaskTitleChars)
                              | Some _ -> ()
                              // Spec 014 E2: an optional `work_kind` must be one of the four kinds (a bad one is refused, not guessed).
                              match nonBlankString o["work_kind"] with
                              | Some k when not (List.contains (k.Trim().ToLowerInvariant()) Evidence.workKinds) ->
                                  yield bad (sprintf "%s work_kind must be one of %s" label (String.Join(" | ", Evidence.workKinds)))
                              | _ -> ()
                              match stringList o["files"] with
                              | Some(_ :: _ as files) ->
                                  for f in files do
                                      match fileEntryProblem f with
                                      | Some "empty" -> yield bad (sprintf "%s has no non-empty files list of strings" label)
                                      | Some code -> yield bad (sprintf "%s %s: %s" label (fileProblemText code) (oneLine (withoutFormatChars f)))
                                      | None when (declaredAreaProblem f).IsSome ->
                                          yield bad (sprintf "%s %s: %s" label (fileProblemText (declaredAreaProblem f).Value) (oneLine f))
                                      | None when escapes f -> yield bad (sprintf "%s %s: %s" label (fileProblemText "link") (oneLine f))
                                      | None -> ()
                              | _ -> yield bad (sprintf "%s has no non-empty files list of strings" label) ]
                        | _ -> [ bad (sprintf "item %d is not an object" i) ])
                    |> List.concat
                    |> List.distinct
                let ids =
                    items |> List.choose (fun n -> match n with :? JsonObject as o -> nonBlankString o["id"] | _ -> None)
                let dups = ids |> List.countBy id |> List.filter (fun (_, c) -> c > 1) |> List.map fst
                perItem @ (dups |> List.map (fun d -> bad (sprintf "duplicate id %s" (oneLine d))))
        | _ -> [ bad "not a list" ]

let typedOutputReasons (name: string) (t: OutputType) (deliversCode: bool) (node: JsonNode | null) : string list =
    typedOutputReasonsWith (fun _ -> false) name t deliversCode node

/// Verdicts of a `prior_work[]` item (spec 016 FR-018).
let priorVerdicts = [ "duplicate"; "extends"; "conflicts"; "unrelated" ]
let maxPriorReasonChars = 200

/// Spec 016 FR-018, FR-019 (pure): refusal reasons for `outputs.prior_work[]` and `outputs.prior_work_stop`.
/// `shown`: the paths of the hits shown on the card (None: the card has no prior-work check, only the shape is checked).
/// Every shown hit needs one item with a verdict and a one-line reason; `prior_work_stop` must be true exactly when a
/// verdict is `duplicate` or `conflicts`; a handoff that stops the lane writes no `spec.md` (the human decides first).
let priorWorkReasons (shown: string list option) (out: JsonObject) (changed: string list) : string list =
    let bad (why: string) = sprintf "invalid_output: prior_work: %s" why
    match out["prior_work"] with
    | :? JsonArray as arr ->
        let items =
            arr
            |> Seq.indexed
            |> Seq.map (fun (i, n) ->
                match n with
                | :? JsonObject as o -> Ok(i, nonBlankString o["path"], tryString o["verdict"], tryString o["reason"])
                | _ -> Error(bad (sprintf "item %d is not an object" i)))
            |> Seq.toList
        let shape =
            items
            |> List.collect (fun r ->
                match r with
                | Error e -> [ e ]
                | Ok(i, path, verdict, reason) ->
                    [ if path.IsNone then yield bad (sprintf "item %d has no path" i)
                      match verdict with
                      | Some v when List.contains v priorVerdicts -> ()
                      | v -> yield bad (sprintf "item %d verdict '%s' is not duplicate | extends | conflicts | unrelated" i (oneLine (defaultArg v "")))
                      match reason with
                      | Some r when r.Trim() = "" -> yield bad (sprintf "item %d has an empty reason (one line in business terms)" i)
                      | None -> yield bad (sprintf "item %d has no reason (one line in business terms)" i)
                      | Some r when hasControlChar r -> yield bad (sprintf "item %d reason has a line break or control character (one line)" i)
                      | Some r when r.Length > maxPriorReasonChars -> yield bad (sprintf "item %d reason is %d chars > %d" i r.Length maxPriorReasonChars)
                      | Some _ -> () ])
        let good = items |> List.choose (fun r -> match r with Ok(_, Some p, Some v, _) when List.contains v priorVerdicts -> Some(normalizePath p, v) | _ -> None)
        let given = items |> List.choose (fun r -> match r with Ok(_, Some p, _, _) -> Some(normalizePath p) | _ -> None)
        let dups = given |> List.countBy id |> List.filter (fun (_, c) -> c > 1) |> List.map fst
        let relation =
            match shown with
            | Some paths ->
                let shownKeys = paths |> List.map normalizePath
                [ for p in paths do
                      if not (List.contains (normalizePath p) given) then yield sprintf "prior_work_missing: %s (a hit shown in the brief has no item in prior_work)" (oneLine p)
                  for g in given |> List.distinct do
                      if not (List.contains g shownKeys) then yield sprintf "prior_work_unknown_hit: %s (it was not shown on the card)" (oneLine g) ]
            | None -> []
        let duplicated = dups |> List.map (fun d -> sprintf "prior_work_duplicate_item: %s" (oneLine d))
        let flagged = good |> List.exists (fun (_, v) -> v = "duplicate" || v = "conflicts")
        let stop =
            match out["prior_work_stop"] with
            | :? JsonValue as v when v.GetValueKind() = Json.JsonValueKind.True -> Some true
            | :? JsonValue as v when v.GetValueKind() = Json.JsonValueKind.False -> Some false
            | _ -> None
        let consistency =
            match stop with
            | Some s when s <> flagged && shape.IsEmpty ->
                [ sprintf "prior_work_stop_mismatch: prior_work_stop is %b but the verdicts %s a duplicate or conflicts" s (if flagged then "include" else "include no") ]
            | _ -> []
        let wroteSpec =
            if stop = Some true then
                changed
                |> List.map normalizePath
                |> List.filter (fun f -> f.StartsWith("specs/", StringComparison.Ordinal) && (f.EndsWith("/spec.md", StringComparison.Ordinal)))
                |> List.map (fun f -> sprintf "prior_work_stop_wrote_spec: %s (a handoff that stops the lane writes no spec; the human decides first)" (oneLine f))
            else []
        shape @ relation @ duplicated @ consistency @ wroteSpec
    | _ -> [ bad "not a list" ]

/// Decisions of a `reuse_check[]` item (spec 016 FR-021).
let reuseDecisions = [ "reuse"; "extend"; "new" ]

/// Spec 016 FR-021 (pure apart from `fileExists`): refusal reasons for `outputs.reuse_check[]` of an implement handoff.
/// One item per task: `task` (the card's task id), `decision` (reuse | extend | new), a one-line `reason`, and for `reuse`
/// and `extend` a `path` of existing code (project-relative, it must exist), with an optional `symbol`.
/// `tasks`: the ids the card covers (the card's task id). With none known, at least one item is required.
let reuseCheckReasons (tasks: string list) (fileExists: string -> bool) (out: JsonObject) : string list =
    let bad (why: string) = sprintf "invalid_output: reuse_check: %s" why
    match out["reuse_check"] with
    | :? JsonArray as arr ->
        let items =
            arr
            |> Seq.indexed
            |> Seq.map (fun (i, n) ->
                match n with
                | :? JsonObject as o -> Ok(i, nonBlankString o["task"], tryString o["decision"], tryString o["reason"], nonBlankString o["path"])
                | _ -> Error(bad (sprintf "item %d is not an object" i)))
            |> Seq.toList
        let shape =
            items
            |> List.collect (fun r ->
                match r with
                | Error e -> [ e ]
                | Ok(i, task, decision, reason, path) ->
                    [ if task.IsNone then yield bad (sprintf "item %d has no task (the task id this decision is for)" i)
                      match decision with
                      | Some d when List.contains d reuseDecisions -> ()
                      | d -> yield bad (sprintf "item %d decision '%s' is not reuse | extend | new" i (oneLine (defaultArg d "")))
                      match reason with
                      | Some r when r.Trim() = "" -> yield bad (sprintf "item %d has an empty reason (one line)" i)
                      | None -> yield bad (sprintf "item %d has no reason (one line)" i)
                      | Some r when hasControlChar r -> yield bad (sprintf "item %d reason has a line break or control character (one line)" i)
                      | Some r when r.Length > maxPriorReasonChars -> yield bad (sprintf "item %d reason is %d chars > %d" i r.Length maxPriorReasonChars)
                      | Some _ -> ()
                      match decision, path with
                      | Some d, None when d = "reuse" || d = "extend" ->
                          yield sprintf "reuse_check_no_path: item %d says %s but cites no path (outputs.reuse_check[].path: the existing code used)" i d
                      | Some d, Some p when d = "reuse" || d = "extend" ->
                          match fileEntryProblem p with
                          | Some why -> yield sprintf "reuse_check_path_missing: %s (%s)" (oneLine (withoutFormatChars p)) (fileProblemText why)
                          | None -> if not (fileExists (normalizePath p)) then yield sprintf "reuse_check_path_missing: %s (no such file or folder in the project)" (oneLine p)
                      | _ -> () ])
        let given = items |> List.choose (fun r -> match r with Ok(_, Some t, _, _, _) -> Some t | _ -> None)
        let dups = given |> List.countBy id |> List.filter (fun (_, c) -> c > 1) |> List.map fst
        let relation =
            if tasks.IsEmpty then
                (if items.IsEmpty then [ bad "no item (one item per task)" ] else [])
            else
                [ for t in tasks do
                      if not (List.contains t given) then yield sprintf "reuse_check_missing: %s (the handoff states no reuse | extend | new for this task)" (oneLine t)
                  for g in given |> List.distinct do
                      if not (List.contains g tasks) then yield sprintf "reuse_check_unknown_task: %s (the card does not cover this task)" (oneLine g) ]
        shape @ relation @ (dups |> List.map (fun d -> sprintf "reuse_check_duplicate_item: %s" (oneLine d)))
    | _ -> [ bad "not a list" ]

/// All refusal reasons for one handoff.
/// `raw` is the handoff file text, `handoffTokens` the lane's budget, `changed` the changed repo paths.
/// `escapes rel`: the project-relative path resolves outside the project through a link (IO, given by the caller;
/// R4). It is asked for artifacts, `parallel_tasks[].files` and the card's declared files.
let checkWithPrior
    (prior: string list option)
    (escapes: string -> bool)
    (raw: string)
    (card: CardInfo)
    (fileExists: string -> bool)
    (handoffTokens: int)
    (changed: string list)
    : Verdict =
    let reasons = ResizeArray<string>()
    let bytes = Encoding.UTF8.GetByteCount(raw)
    if bytes > maxHandoffBytes then
        reasons.Add(sprintf "too_large: %d bytes > %d" bytes maxHandoffBytes)
    let estTokens = Budget.estTokens bytes
    if handoffTokens > 0 && estTokens > handoffTokens then
        reasons.Add(sprintf "over_handoff_tokens: %d est_tokens > %d, condense the handoff" estTokens handoffTokens)

    let parsed : JsonObject option =
        try
            match JsonNode.Parse(raw, documentOptions = Json.JsonDocumentOptions(AllowDuplicateProperties = false)) with
            | :? JsonObject as o -> Some o
            | _ -> None
        with _ ->
            None

    match parsed with
    | None -> reasons.Add("unparsable")
    | Some o ->
        let resultOk =
            match tryString o["result"] with
            | Some r -> List.contains r resultValues
            | None -> false
        if not resultOk then reasons.Add("missing_field: result")

        match tryString o["summary"] with
        | None -> reasons.Add("missing_field: summary")
        | Some s ->
            if s.Length > maxSummaryChars then
                reasons.Add(sprintf "summary_too_long: %d chars > %d" s.Length maxSummaryChars)

        match stringList o["artifacts"] with
        | None -> reasons.Add("missing_field: artifacts")
        | Some artifacts ->
            for a in artifacts do
                // E1/E2: an artifact is a project-relative path; one outside the project is never read or checked.
                match fileEntryProblem a with
                | Some why -> reasons.Add(sprintf "invalid_field: artifacts: %s (%s)" (oneLine (withoutFormatChars a)) why)
                | None when escapes a -> reasons.Add(sprintf "invalid_field: artifacts: %s (%s)" (oneLine a) (fileProblemText "link"))
                | None -> if not (fileExists a) then reasons.Add(sprintf "missing_artifact: %s" a)

        match stringList o["modules_loaded"] with
        | None -> reasons.Add("missing_field: modules_loaded")
        | Some loaded ->
            match card.KnownModules with
            | Some known ->
                for m in loaded |> List.distinct do
                    if not (List.contains m known) then reasons.Add(sprintf "unknown_module:%s" (oneLine m))
            | None -> ()
            for m in card.Modules do
                if not (List.contains m loaded) then reasons.Add(sprintf "required_module_not_loaded:%s" m)

        // Spec 016 FR-004: the optional typed `memory` field; a handoff without it is unchanged. Values are checked by
        // `Memory.validate` at step done; here only the shape.
        match o["memory"] with
        | null -> ()
        | :? JsonArray as items ->
            items
            |> Seq.iteri (fun i n ->
                match n with
                | :? JsonObject as it ->
                    for k in it |> Seq.map (fun kv -> kv.Key) |> List.ofSeq do
                        if not (List.contains k [ "type"; "body"; "scope"; "scope_ref" ]) then
                            reasons.Add(sprintf "invalid_field: memory[%d]: unknown key %s" i (oneLine k))
                    for k in [ "type"; "body"; "scope" ] do
                        if (nonBlankString it[k]).IsNone then reasons.Add(sprintf "invalid_field: memory[%d]: %s is missing or not a string" i k)
                    match it["scope_ref"] with
                    | null -> ()
                    | r when (tryString r).IsNone -> reasons.Add(sprintf "invalid_field: memory[%d]: scope_ref is not a string" i)
                    | _ -> ()
                | _ -> reasons.Add(sprintf "invalid_field: memory[%d]: not an object" i))
        | _ -> reasons.Add("invalid_field: memory: not an array")

        match card.TaskId with
        | Some expected ->
            match tryString o["task_id"] with
            | None -> reasons.Add("missing_field: task_id")
            | Some actual when actual <> expected ->
                reasons.Add(sprintf "task_id_mismatch: %s != %s" (oneLine actual) expected)
            | Some _ -> ()
        | None -> ()

        let outputs =
            match o["outputs"] with
            | :? JsonObject as out -> Some out
            | _ -> None
        for key in card.RequiredOutputs do
            match outputs with
            | Some out when out.ContainsKey(key) ->
                match Map.tryFind key outputTypes with
                | Some t -> reasons.AddRange(typedOutputReasonsWith escapes key t card.DeliversCode out[key])
                | None -> ()
            | _ -> reasons.Add(sprintf "missing_output: %s" key)
        // Spec 016 FR-018 (T033): the prior-work judgement of the requirements handoff.
        if List.contains "prior_work" card.RequiredOutputs then
            match outputs with
            | Some out when out.ContainsKey "prior_work" -> reasons.AddRange(priorWorkReasons prior out changed)
            | Some _ -> ()
            | None -> ()
        // Spec 016 FR-021 (T037): the reuse | extend | new statement of an implement handoff.
        if List.contains "reuse_check" card.RequiredOutputs then
            match outputs with
            | Some out when out.ContainsKey "reuse_check" -> reasons.AddRange(reuseCheckReasons (Option.toList card.TaskId) fileExists out)
            | _ -> ()
        match outputs with
        | Some out ->
            for key in out |> Seq.map (fun kv -> kv.Key) |> List.ofSeq do
                if List.contains key reservedOutputNames then reasons.Add(sprintf "reserved_output: %s" (oneLine key))
            // Spec 017 T037: the optional must-verify list of the human review: an array of non-empty strings.
            match out["must_verify"] with
            | null -> ()
            | :? JsonArray as a ->
                for (i, n) in a |> Seq.indexed do
                    match n with
                    | :? JsonValue as v when (match v.TryGetValue<string>() with | true, s -> s.Trim() <> "" | _ -> false) -> ()
                    | _ -> reasons.Add(sprintf "invalid_output: must_verify[%d] is not a non-empty string" i)
            | _ -> reasons.Add "invalid_output: must_verify is not an array"
            // Spec 022 FR-029: files of this change that the human must approve one by one.
            match out["marks"] with
            | null -> ()
            | :? JsonArray as a ->
                if a.Count > maxMarks then reasons.Add(sprintf "invalid_output: marks has %d entries; %d are the limit, so mark only what the human must not miss" a.Count maxMarks)
                let own = changed |> List.map pathKey |> Set.ofList
                for (i, n) in a |> Seq.truncate maxMarks |> Seq.indexed do
                    match n with
                    | :? JsonObject as m ->
                        match nonBlankString m["file"], nonBlankString m["kind"], nonBlankString m["why"] with
                        | Some file, Some kind, Some _ ->
                            if not (List.contains kind markKinds) then reasons.Add(sprintf "invalid_output: marks[%d].kind is '%s' and none of %s" i (oneLine kind) (String.Join(", ", markKinds)))
                            if not (own.Contains(pathKey file)) then reasons.Add(sprintf "invalid_output: marks[%d].file %s is no file this card changed" i (oneLine file))
                        | _ -> reasons.Add(sprintf "invalid_output: marks[%d] needs file, kind and why" i)
                    | _ -> reasons.Add(sprintf "invalid_output: marks[%d] is not an object" i)
            | _ -> reasons.Add "invalid_output: marks is not an array"
        | None -> ()

    let filesCheck, outside = outOfSetFiles card.DeclaredFiles changed
    for f in outside do
        reasons.Add(sprintf "file_outside_declared_set: %s" (oneLine f))
    // Q10: a step's diff never touches a protected area, whatever its declared set (the engine's own run state under
    // `.specify/workflows/runs/` is written by the engine between dispatch and done and is guarded by the run lock).
    for f in changed |> List.distinct do
        match protectedAreaOf f with
        | Some a when not ((pathKey f).StartsWith(".specify/workflows/runs/", StringComparison.Ordinal)) && not (isAgentState f) ->
            reasons.Add(sprintf "protected_area_touched: %s (%s)" (oneLine f) a)
        | _ -> ()
    for d in card.DeclaredFiles do
        match declaredAreaProblem d with
        | Some code -> reasons.Add(sprintf "declared_file_refused: %s (%s)" (oneLine d) (fileProblemText code))
        | None -> ()
    // R4: a declared entry that leads out of the project through a link is refused at step done too (git does not
    // list a file written through a directory link, so the changed list alone cannot see it).
    for d in card.DeclaredFiles do
        if escapes d then reasons.Add(sprintf "declared_file_outside_project: %s (%s)" (oneLine d) (fileProblemText "link"))

    { Reasons = List.ofSeq reasons
      FilesCheck = filesCheck }

/// `checkWithPrior` for a card with no prior-work check (the shown hits are not known).
let checkWith
    (escapes: string -> bool)
    (raw: string)
    (card: CardInfo)
    (fileExists: string -> bool)
    (handoffTokens: int)
    (changed: string list)
    : Verdict =
    checkWithPrior None escapes raw card fileExists handoffTokens changed

/// `checkWith` with no file-system link check (pure callers and tests).
let check (raw: string) (card: CardInfo) (fileExists: string -> bool) (handoffTokens: int) (changed: string list) : Verdict =
    checkWith (fun _ -> false) raw card fileExists handoffTokens changed
