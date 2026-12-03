module Agentic.Tool.HostAdapters

// Host adapters for lanes (spec 014 increment D, T096; contracts/instruction-modules-and-hosts.md "Host adapters").
// One row per host: how the orchestrator starts an isolated run with the brief, where the `/speckit.*` command file
// of the host lives, whether a model can be chosen per run, and how far the row is proven. The argv of a headless
// host is the fixed template plus the brief path, the model and the manifest's opt-in `extra_args` only, run
// without a shell (FR-022). No adapter adds a permission-bypass flag by default (owner decision Q5).

open System
open System.Text.Json.Nodes

type Status =
    /// Run end to end on this host.
    | Proven
    /// Adapter row from the host's documented CLI; no live run yet.
    | Unverified
    /// No lane support on this host (skills and rules are still projected by sync).
    | Unsupported

let statusName (s: Status) =
    match s with
    | Proven -> "proven"
    | Unverified -> "unverified"
    | Unsupported -> "unsupported"

/// Card `isolation` values.
let nativeSubagent = "native-subagent"
let headlessSession = "headless-session"
let noIsolation = "none"

type Adapter =
    { Host: string
      Status: Status
      /// `native-subagent` | `headless-session` | `none`.
      Isolation: string
      /// Executable of a headless host.
      Executable: string option
      /// Flag that selects the model of one run (`--model`, `-m`); None: no per-run model on the command line.
      ModelFlag: string option
      /// The host can select a model per agent run (native: the Agent tool `model` parameter).
      ModelSelection: bool
      /// Project-relative `/speckit.*` command file for a command stem (`implement`), as the host's Spec Kit
      /// integration installs it; None when unknown or unsupported.
      CommandFile: string -> string option }

/// The fixed prompt of every isolated run: only the brief path varies (contract "Host adapters").
let briefPrompt (briefPath: string) : string =
    $"Read and follow the brief at {briefPath}. Write the handoff exactly where it says."

let private unsupported (host: string) =
    { Host = host
      Status = Unsupported
      Isolation = noIsolation
      Executable = None
      ModelFlag = None
      ModelSelection = false
      CommandFile = fun _ -> None }

/// The adapter table. Spec Kit integration sources (`specify_cli/integrations/*`): copilot installs skills under
/// `.github/skills/speckit-<stem>/SKILL.md` (skills mode, the default) and builds `copilot -p <prompt> --model`;
/// gemini builds `gemini -p <prompt> -m` with TOML commands in `.gemini/commands/`; opencode builds
/// `opencode run -m <model> <message>` with Markdown commands in `.opencode/commands/`.
let table : Adapter list =
    [ { Host = "claude"
        Status = Proven
        Isolation = nativeSubagent
        Executable = None
        ModelFlag = None
        ModelSelection = true
        CommandFile = fun stem -> Some $".claude/skills/speckit-{stem}/SKILL.md" }
      { Host = "copilot"
        Status = Unverified
        Isolation = headlessSession
        Executable = Some "copilot"
        ModelFlag = Some "--model"
        ModelSelection = true
        CommandFile = fun stem -> Some $".github/skills/speckit-{stem}/SKILL.md" }
      { Host = "gemini"
        Status = Unverified
        Isolation = headlessSession
        Executable = Some "gemini"
        ModelFlag = Some "-m"
        ModelSelection = true
        CommandFile = fun stem -> Some $".gemini/commands/speckit.{stem}.toml" }
      { Host = "opencode"
        Status = Unverified
        Isolation = headlessSession
        Executable = Some "opencode"
        ModelFlag = Some "-m"
        ModelSelection = true
        CommandFile = fun stem -> Some $".opencode/commands/speckit.{stem}.md" }
      unsupported "cursor"
      unsupported "windsurf"
      unsupported "codex"
      unsupported "agents-md"
      unsupported "manual" ]

/// The row of `host` (an unknown name is unsupported).
let adapterFor (host: string) : Adapter =
    let h = host.Trim().ToLowerInvariant()
    table |> List.tryFind (fun a -> a.Host = h) |> Option.defaultValue (unsupported h)

let private namesWith (s: Status) = table |> List.filter (fun a -> a.Status = s) |> List.map (fun a -> a.Host)

/// Hosts that can select a model per agent run (verify's tier warning, FR-092).
let hostsWithModelChoice () : string list = table |> List.filter (fun a -> a.ModelSelection) |> List.map (fun a -> a.Host)

/// Command file of `/speckit.<stem>` on `host`: `speckit.implement` → claude `.claude/skills/speckit-implement/SKILL.md`.
let commandFile (host: string) (command: string option) : string option =
    match command with
    | Some c when c.StartsWith("speckit.", StringComparison.Ordinal) && c.Length > 8 -> (adapterFor host).CommandFile(c.Substring 8)
    | _ -> None

/// The lane host (Q4, A1): `forced` (manifest `orchestration.lane_host`) when set, which must be one of `hosts` and
/// not unsupported; else the first proven host in manifest order, else the first unverified one. None of them: the
/// refusal text for `step next`.
let chooseLaneHostWith (forced: string option) (hosts: string list) : Result<Adapter, string> =
    let norm (h: string) = h.Trim().ToLowerInvariant()
    let rows = hosts |> List.map adapterFor
    match forced |> Option.map norm |> Option.filter (fun f -> f <> "") with
    | Some f when not (hosts |> List.exists (fun h -> norm h = f)) ->
        let shown = if hosts.IsEmpty then "(none)" else String.Join(", ", hosts)
        Error $"orchestration.lane_host '{f}' is not one of the manifest hosts ({shown}); set it to one of them or remove it"
    | Some f when (adapterFor f).Status = Unsupported ->
        Error $"""orchestration.lane_host '{f}' has no lane support; supported: {String.Join(", ", namesWith Proven)}; unverified: {String.Join(", ", namesWith Unverified)}"""
    | Some f -> Ok(adapterFor f)
    | None ->
    match rows |> List.tryFind (fun a -> a.Status = Proven) |> Option.orElse (rows |> List.tryFind (fun a -> a.Status = Unverified)) with
    | Some a -> Ok a
    | None ->
        let shown = if hosts.IsEmpty then "(none)" else String.Join(", ", hosts)
        Error(
            $"""lanes are not supported on host {shown}; supported: {String.Join(", ", namesWith Proven)}; unverified: {String.Join(", ", namesWith Unverified)}. Add a supported host to pipeline.manifest.json hosts (skills and rules are still projected for every host)"""
        )

/// `chooseLaneHostWith` with no forced host.
let chooseLaneHost (hosts: string list) : Result<Adapter, string> = chooseLaneHostWith None hosts

/// Manifest `orchestration.lane_host` (A1), when it is a non-empty string.
let laneHostSetting (manifest: JsonObject option) : string option =
    match manifest |> Option.map (fun m -> m["orchestration"]) with
    | Some(:? JsonObject as o) ->
        match o["lane_host"] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, s when not (String.IsNullOrWhiteSpace s) -> Some s
            | _ -> None
        | _ -> None
    | _ -> None

/// R14: `orchestration.lane_host` set to something that is not a string (a number, a list, an object): the refusal
/// text. A missing key, `null` or a string is fine here.
let laneHostTypeProblem (manifest: JsonObject option) : string option =
    match manifest |> Option.map (fun m -> m["orchestration"]) with
    | Some(:? JsonObject as o) ->
        match o["lane_host"] with
        | null -> None
        | :? JsonValue as v when v.GetValueKind() = Text.Json.JsonValueKind.String -> None
        | :? JsonValue as v when v.GetValueKind() = Text.Json.JsonValueKind.Null -> None
        | n -> Some $"orchestration.lane_host must be a host name (a string), not {n.ToJsonString()}; set it to one of the manifest hosts or remove it"
    | _ -> None

/// The lane host of a project: its manifest `orchestration.lane_host`, else the order rule.
let chooseLaneHostFor (manifest: JsonObject option) (hosts: string list) : Result<Adapter, string> =
    match laneHostTypeProblem manifest with
    | Some msg -> Error msg
    | None -> chooseLaneHostWith (laneHostSetting manifest) hosts

// ---------------------------------------------------------------------------
// Opt-in extra arguments (manifest `orchestration.hosts.<host>.extra_args`) and bypass flags
// ---------------------------------------------------------------------------

/// Flags that approve tool use or trust a folder without asking (Q5). Never in an adapter default; only the human
/// can add one, through `extra_args`, and `verify` WARNs about it.
let isBypassFlag (arg: string) : bool =
    let a = arg.Trim().ToLowerInvariant()
    let name = match a.IndexOf('=') with i when i > 0 -> a.Substring(0, i) | _ -> a
    a.Contains("yolo")
    || a.Contains("dangerously")
    || a.Contains("bypass")
    || name.StartsWith("--allow-all", StringComparison.Ordinal)
    || name.StartsWith("--allow-tool", StringComparison.Ordinal)
    || name.StartsWith("--trust", StringComparison.Ordinal)
    || List.contains name [ "--force"; "-y"; "--yes"; "--no-ask-user"; "--approve-mcps"; "--auto-approve"; "--skip-permissions"; "--no-sandbox" ]

/// One `extra_args` entry verify warns about (E11): the flag as written, with its value when the value is the next
/// argument, and whether it approves tool use for sure (`Certain`) or only for some values (review it).
type BypassHit = { Shown: string; Certain: bool }

/// Values of `--approval-mode` / `--permission-mode` that keep asking (read-only, plan, manual, default).
let private askingModes =
    set [ "default"; "plan"; "manual"; "read-only"; "readonly"; "ask"; "suggest"; "prompt"; "on-request"; "untrusted" ]

/// Values of `--sandbox` that switch the sandbox off.
let private sandboxOff = set [ "disabled"; "off"; "none"; "false"; "0"; "no"; "danger-full-access" ]

/// E11: every flag of an `extra_args` list that approves tool use or lifts the sandbox. A value may be inline
/// (`--approval-mode=yolo`) or the next argument (`--approval-mode auto_edit`, `--sandbox disabled`).
let bypassHitsFor (host: string) (args: string list) : BypassHit list =
    let host = host.Trim().ToLowerInvariant()
    let split (a: string) =
        let t = a.Trim()
        match t.IndexOf('=') with
        | i when i > 0 -> t.Substring(0, i).ToLowerInvariant(), Some(t.Substring(i + 1))
        | _ -> t.ToLowerInvariant(), None
    let isValue (a: string) = not (a.TrimStart().StartsWith("-"))
    let rec go (xs: string list) (acc: BypassHit list) =
        match xs with
        | [] -> List.rev acc
        | a :: rest ->
            let name, inline' = split a
            // the value of a flag that takes one: inline, else the next argument (consumed)
            let valueAnd () =
                match inline', rest with
                | Some v, _ -> Some v, a, rest
                | None, v :: tail when isValue v -> Some v, a + " " + v, tail
                | None, _ -> None, a, rest
            if name = "--approval-mode" || name = "--permission-mode" then
                let v, shown, tail = valueAnd ()
                match v with
                | Some x when askingModes.Contains(x.Trim().ToLowerInvariant()) -> go tail acc
                | Some x when isBypassFlag x -> go tail ({ Shown = shown; Certain = true } :: acc)
                | _ -> go tail ({ Shown = shown; Certain = false } :: acc)
            elif name = "--add-dir" || name = "--allowedtools" || name = "--allowed-tools" then
                // R12: copilot/claude `--add-dir <dir>` widens file access, `--allowedTools` pre-approves tools: both
                // depend on the value, so verify says "review it".
                let _, shown, tail = valueAnd ()
                go tail ({ Shown = shown; Certain = false } :: acc)
            elif host = "cursor" && (name = "-f" || name = "--force") then
                // R12: cursor-agent `-f`/`--force` runs commands without asking. `-f` is a different flag on other
                // hosts (opencode `run -f` attaches a file), so it is flagged for cursor only.
                go rest ({ Shown = a; Certain = true } :: acc)
            elif name = "--full-auto" then
                go rest ({ Shown = a; Certain = true } :: acc)
            elif name = "--sandbox" then
                let v, shown, tail = valueAnd ()
                match v with
                | Some x when sandboxOff.Contains(x.Trim().ToLowerInvariant()) -> go tail ({ Shown = shown; Certain = true } :: acc)
                | _ -> go tail acc
            elif isBypassFlag a then
                // `--allow-tool shell(git:*)`: show the tool it approves
                if name.StartsWith("--allow-tool", StringComparison.Ordinal) then
                    let _, shown, tail = valueAnd ()
                    go tail ({ Shown = shown; Certain = true } :: acc)
                else
                    go rest ({ Shown = a; Certain = true } :: acc)
            else
                go rest acc
    go args []

/// `bypassHitsFor` without host-specific flags.
let bypassHits (args: string list) : BypassHit list = bypassHitsFor "" args

/// `orchestration.hosts.<host>.extra_args` of the manifest: strings, in order (anything else is ignored).
let extraArgs (manifest: JsonObject option) (host: string) : string list =
    let obj (o: JsonObject) (k: string) = match o[k] with :? JsonObject as x -> Some x | _ -> None
    manifest
    |> Option.bind (fun m -> obj m "orchestration")
    |> Option.bind (fun o -> obj o "hosts")
    |> Option.bind (fun hs -> obj hs host)
    |> Option.bind (fun h -> match h["extra_args"] with :? JsonArray as a -> Some a | _ -> None)
    |> Option.map (fun a ->
        a
        |> Seq.choose (fun n ->
            match n with
            | :? JsonValue as v ->
                match v.TryGetValue<string>() with
                | true, s ->
                    match s with
                    | null -> None
                    | x when String.IsNullOrWhiteSpace x -> None
                    | x -> Some x
                | _ -> None
            | _ -> None)
        |> Seq.toList)
    |> Option.defaultValue []

// ---------------------------------------------------------------------------
// Dispatch
// ---------------------------------------------------------------------------

/// argv of a headless run (no shell): executable, fixed flags with the prompt, the project root for copilot, the
/// model flag when a model is set, then `extra` verbatim. Empty for a native or unsupported host.
let dispatchArgv (a: Adapter) (briefPath: string) (projectRoot: string) (model: string option) (extra: string list) : string list =
    let prompt = briefPrompt briefPath
    let modelArgs =
        match a.ModelFlag, model with
        | Some flag, Some m -> [ flag; m ]
        | _ -> []
    match a.Host, a.Executable with
    | "copilot", Some exe -> [ exe; "-p"; prompt; "-C"; projectRoot ] @ modelArgs @ extra
    | "gemini", Some exe -> [ exe; "-p"; prompt ] @ modelArgs @ extra
    | "opencode", Some exe -> [ exe; "run" ] @ modelArgs @ extra @ [ prompt ]
    | _ -> []

/// The card's `dispatch` object: host, isolation, status, the fixed prompt; `subagent_type` (and `model`) for a
/// native subagent; `argv` and `cwd` for a headless session.
let dispatchObject (a: Adapter) (agent: string) (briefPath: string) (projectRoot: string) (model: string option) (extra: string list) : JsonObject =
    let d = JsonObject()
    d["host"] <- JsonValue.Create(a.Host)
    d["isolation"] <- JsonValue.Create(a.Isolation)
    d["status"] <- JsonValue.Create(statusName a.Status)
    d["prompt"] <- JsonValue.Create(briefPrompt briefPath)
    if a.Isolation = nativeSubagent then
        d["subagent_type"] <- JsonValue.Create(agent)
    match model with
    | Some m when a.ModelSelection -> d["model"] <- JsonValue.Create(m)
    | _ -> ()
    if a.Isolation = headlessSession then
        let arr = JsonArray()
        for x in dispatchArgv a briefPath projectRoot model extra do arr.Add(JsonValue.Create(x))
        d["argv"] <- arr
        d["cwd"] <- JsonValue.Create(projectRoot)
    d
