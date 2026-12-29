module Agentic.Tool.Setup

// Spec 008 setup agent (FR-009 to FR-017): the CLI side of the `pipeline-setup` skill.
//
//   reins setup detect  [--folders a,b] [--json] [--target DIR]   read-only: hosts, install state, lane session, old skills
//   reins setup record  --step S --answer A [--reason R] [--saw PATH] [--recommended T] [--target DIR]
//                                                                  one human decision into the 018 store (gate kind `setup`, source `chat`)
//   reins setup summary [--step NAME=STATUS[:NEXT]]... [--target DIR]   the FR-015 summary
//   reins setup style [--collect FILE | --write [--overwrite] [--create-index]] [--target DIR]   code-style step (SetupStyle.fs)
//   reins setup plugin [--host claude|copilot]                      the folder with the plugin for Claude Code or the canvas for Copilot, per user (ChatPlugin.fs)
//
// Nothing here installs, updates or edits a skill: the skill runs `install`, `update --preserve-user`, `skills add`,
// `memory reindex`, `map build` and `verify` itself, after the human's yes. Detect reads only inside the project
// root (a folder the human names is refused when it is absolute, has `..` or leads out through a link) and never
// reads a user-level folder (Q4). No secret and no chat text leaves it (FR-016): a skill is shown by name,
// description (secret-scanned, shortened) and size only.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// Hosts the `pipeline-setup` command is delivered to in v1 (Q5). Cursor is not one of them.
let setupHosts = [ "claude"; "copilot" ]

/// The folders the agent proposes to look in (Q4). The human confirms or edits the list; only those are read.
let proposedFolders = [ ".claude/skills"; ".github/skills"; ".agents/custom"; ".agents/custom/migrated" ]

/// The steps of the summary, in order (FR-015).
let summarySteps = [ "detect"; "prereq"; "install"; "packs"; "tools"; "old-skills"; "chat-import"; "chat-summary"; "memory-reindex"; "code-map"; "semantic"; "code-style"; "verify" ]

let summaryStatuses = [ "ok"; "fail"; "skip"; "not-available-yet" ]

/// Step names of a recorded decision, and the answers each may take.
let private fixedDecisionSteps =
    [ "folders"; "prereq"; "install"; "update"; "repos"; "packs"; "tools"; "memory-reindex"; "code-map"; "semantic-build"; "chat-import"; "chat-import-collect"
      "chat-accept"; "chat-summary"; "chat-summary-index"; "style"; "style-collect"; "style-write"; "style-overwrite"; "style-index" ]
let private oldSkillStep = Regex("^old-skill-[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled)
let private skillAnswers = [ "keep"; "catalog"; "skip" ]
let private yesNo = [ "yes"; "no" ]
/// Step `semantic`: the human's choice of the semantic provider (spec 014 plan item 2); none is the default.
let private semanticAnswers = Semantic.providerNames
/// Step `semantic-build` (the build is the human's, run by hand): yes = the human will run the printed command, no = declined,
/// skip-existing = a fresh index was found, nothing to build, done = the human ran it and `semantic status` was checked again.
let private semanticBuildAnswers = [ "yes"; "no"; "skip-existing"; "done" ]

/// Gate id of a decision step in the 018 store.
let gateOf (step: string) = "setup-" + step

let private lane = "setup"
let private session = "setup"

let private jsonOptions =
    JsonSerializerOptions(WriteIndented = true, NewLine = "\n", Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

// ---------------------------------------------------------------------------
// Detect
// ---------------------------------------------------------------------------

type OldSkill =
    { Name: string
      /// Project-relative folder of the skill, with `/`.
      Path: string
      Description: string
      EstTokens: int
      /// A catalog skill (any layer but the project's) has this name.
      Collides: bool
      /// `new` (no decision yet) | `kept_as_own` (a project skill of this name is bound) | `decided` (an answer is in the store).
      State: string
      /// The latest recorded answer, empty when none.
      Decision: string }

type Detect =
    { Root: string
      Hosts: string list
      /// `manifest` | `signals` | `default` (no signal: the tool would fall back to cursor).
      HostSource: string
      HostsOutsideV1: string list
      Installed: bool
      ProjectCatalogVersion: string
      ToolCatalogVersion: string
      /// An open lane session (session, run id); install and update stay human-only then (FR-010).
      LaneSessions: (string * string) list
      Proposed: (string * bool) list
      Scanned: string list
      /// A folder the human named that was not read, with the reason.
      Refused: (string * string) list
      OldSkills: OldSkill list
      /// Entries of a scanned folder that are the catalog's own copy, a link or a Spec Kit skill (not old skills).
      CatalogCopies: int
      Command: string
      CommandState: string }

/// A folder the human names, as a clean project-relative path with `/`, or the reason it is refused.
let normalizeFolder (root: string) (raw: string) : Result<string, string> =
    let f = (raw |> Option.ofObj |> Option.defaultValue "").Trim().Replace('\\', '/')
    if f = "" then Error "empty folder"
    elif f.StartsWith "/" || f.StartsWith "~" || Regex.IsMatch(f, "^[A-Za-z]:") then Error "outside the project (setup reads only inside the project root)"
    else
        let segs = f.Split('/', StringSplitOptions.RemoveEmptyEntries) |> Array.filter (fun s -> s <> ".")
        if segs.Length = 0 then Error "that is the project root itself; name a folder"
        elif segs |> Array.contains ".." then Error "outside the project (setup reads only inside the project root)"
        elif PathSafety.escapesProject root (String.Join("/", segs)) then Error "leads outside the project through a link"
        else Ok(String.Join("/", segs))

let private oneLine (s: string) : string =
    let c, _ = GateRecords.cleanReason s
    if c.Length > 160 then c.Substring(0, 157) + "..." else c

let private catalogVersionOf (catalog: string) =
    let p = Path.Combine(catalog, "VERSION")
    if File.Exists p then File.ReadAllText(p).Trim() else "unknown"

let private manifestString (root: string) (key: string) : string =
    try
        let p = Path.Combine(root, "pipeline.manifest.json")
        if File.Exists p then
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                match o[key] with
                | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> s | _ -> "")
                | _ -> ""
            | _ -> ""
        else ""
    with _ -> ""

let private hostSource (root: string) : string list * string =
    let fromManifest = HostDetect.hostsFromManifest root |> List.map HostDetect.hostToString
    if not fromManifest.IsEmpty then fromManifest, "manifest"
    else
        let detected = HostDetect.detectHosts root |> List.map HostDetect.hostToString
        // detectHosts falls back to cursor when nothing matched; say so instead of claiming a host
        if detected = [ "cursor" ] && not (Directory.Exists(Path.Combine(root, ".cursor"))) then [], "default"
        else detected, "signals"

/// Latest decision answer of a gate id, empty when none.
let private latestAnswer (all: GateRecords.Decision list) (gate: string) : string =
    all
    |> List.filter (fun d -> d.Record = "setup_decision" && d.Gate = gate)
    |> GateRecords.latestOf
    |> Option.map (fun d -> d.Answer)
    |> Option.defaultValue ""

let private frontmatterField (skillFile: string) (key: string) : string =
    SkillsCli.readFrontmatterKeys skillFile |> Map.tryFind key |> Option.map (fun s -> s.Trim()) |> Option.defaultValue ""

/// Skill folders directly under `folderRel` (a child that holds a SKILL.md); links are counted, never followed.
let private skillFoldersIn (root: string) (folderRel: string) : (string * string) list * int =
    let dir = Path.Combine(root, folderRel)
    if not (Directory.Exists dir) || PathSafety.isLink dir then [], 0
    else
        let kids = Directory.GetDirectories dir |> Array.sortWith (fun a b -> String.CompareOrdinal(Path.GetFileName a, Path.GetFileName b))
        let links = kids |> Array.filter PathSafety.isLink |> Array.length
        let real =
            kids
            |> Array.filter (fun d -> not (PathSafety.isLink d) && File.Exists(Path.Combine(d, "SKILL.md")))
            |> Array.map (fun d -> Path.GetFileName d, folderRel + "/" + Path.GetFileName d)
            |> Array.toList
        real, links

let detect (catalog: string) (root: string) (folders: string list option) : Detect =
    let hosts, source = hostSource root
    let installed = File.Exists(Path.Combine(root, "pipeline.manifest.json")) && Directory.Exists(Path.Combine(root, ".agents"))
    // install and update are the human's while a run is open here or in another folder of the same workspace
    let locks = RunGuard.openLocksAround root |> List.map (fun (_, session, run) -> session, run) |> List.distinct
    let all, _ = GateRecords.readAll root
    let entries, _ = SkillMeta.load catalog (Some root) (Lanes.manifestPacks root) Roles.vocabulary
    let catalogNames =
        entries |> List.filter (fun e -> e.Layer <> "project") |> List.map (fun e -> e.Name) |> Set.ofList
    let ownNames = entries |> List.filter (fun e -> e.Layer = "project") |> List.map (fun e -> e.Name) |> Set.ofList
    let proposed = proposedFolders |> List.map (fun f -> f, Directory.Exists(Path.Combine(root, f)))
    let refused = ResizeArray<string * string>()
    let scanned = ResizeArray<string>()
    let skills = ResizeArray<OldSkill>()
    let mutable copies = 0
    for raw in defaultArg folders [] do
        match normalizeFolder root raw with
        | Error why -> refused.Add((raw, why))
        | Ok f when scanned.Contains f -> ()
        | Ok f ->
            scanned.Add f
            let found, links = skillFoldersIn root f
            copies <- copies + links
            for (folderName, rel) in found do
                let skillFile = Path.Combine(root, rel, "SKILL.md")
                let name = match frontmatterField skillFile "name" with "" -> folderName | n -> n
                let catalogDir = Path.Combine(catalog, "core", "skills", folderName)
                let sameAsCatalog =
                    Directory.Exists catalogDir && Placement.hashFiles catalogDir = Placement.hashFiles (Path.Combine(root, rel))
                // Spec Kit's own skills (`speckit-<command>`, installed by `specify init` into the host folders) are the
                // tool's, not the human's: counted with the catalog copies, never asked about
                if sameAsCatalog || folderName.StartsWith("speckit-", StringComparison.Ordinal) then copies <- copies + 1
                else
                    let bytes = Encoding.UTF8.GetByteCount(File.ReadAllText(skillFile).Replace("\r\n", "\n"))
                    let decision = latestAnswer all (gateOf ("old-skill-" + folderName.ToLowerInvariant()))
                    let state =
                        if ownNames.Contains name || ownNames.Contains folderName then "kept_as_own"
                        elif decision <> "" then "decided"
                        else "new"
                    skills.Add
                        { Name = name
                          Path = rel
                          Description = oneLine (frontmatterField skillFile "description")
                          EstTokens = Budget.estTokens bytes
                          Collides = catalogNames.Contains name || catalogNames.Contains folderName
                          State = state
                          Decision = decision }
    let toolVersion = catalogVersionOf catalog
    let projectVersion = manifestString root "catalog_version"
    let command, state =
        if not installed then
            let h = hosts |> List.filter (fun x -> List.contains x setupHosts)
            $"""reins install --host {String.Join(",", (if h.IsEmpty then setupHosts else h))}""", "needed"
        elif projectVersion = toolVersion && toolVersion <> "unknown" then "reins update --preserve-user", "in_order"
        // an install that is not adapted yet records no catalog version: the human's earlier yes (018 store) says it was done
        elif projectVersion = "" && (latestAnswer all (gateOf "update") = "yes" || latestAnswer all (gateOf "install") = "yes") then
            "reins update --preserve-user", "in_order"
        else "reins update --preserve-user", "needed"
    { Root = root
      Hosts = hosts
      HostSource = source
      HostsOutsideV1 = hosts |> List.filter (fun h -> not (List.contains h setupHosts))
      Installed = installed
      ProjectCatalogVersion = projectVersion
      ToolCatalogVersion = toolVersion
      LaneSessions = locks
      Proposed = proposed
      Scanned = List.ofSeq scanned
      Refused = List.ofSeq refused
      OldSkills =
        List.ofSeq skills
        |> List.sortWith (fun a b -> match String.CompareOrdinal(a.Path, b.Path) with 0 -> String.CompareOrdinal(a.Name, b.Name) | c -> c)
      CatalogCopies = copies
      Command = command
      CommandState = (if not locks.IsEmpty && state = "needed" then "shown_only" else state) }

let detectJson (d: Detect) : JsonObject =
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    let hosts = JsonArray()
    for h in d.Hosts do hosts.Add(JsonValue.Create h)
    o["hosts"] <- hosts
    o["host_source"] <- JsonValue.Create d.HostSource
    let outside = JsonArray()
    for h in d.HostsOutsideV1 do outside.Add(JsonValue.Create h)
    o["hosts_outside_v1"] <- outside
    let inst = JsonObject()
    inst["installed"] <- JsonValue.Create d.Installed
    inst["catalog_version"] <- JsonValue.Create d.ProjectCatalogVersion
    inst["tool_catalog_version"] <- JsonValue.Create d.ToolCatalogVersion
    o["install"] <- inst
    let sessions = JsonArray()
    for (s, r) in d.LaneSessions do
        let x = JsonObject()
        x["session"] <- JsonValue.Create s
        x["run"] <- JsonValue.Create r
        sessions.Add x
    let lane = JsonObject()
    lane["in_progress"] <- JsonValue.Create(not d.LaneSessions.IsEmpty)
    lane["sessions"] <- sessions
    o["lane_session"] <- lane
    let step = JsonObject()
    step["command"] <- JsonValue.Create d.Command
    step["state"] <- JsonValue.Create d.CommandState
    // FR-010: install and update are human-only while a lane session runs; the agent shows and does not run
    step["human_only"] <- JsonValue.Create(not d.LaneSessions.IsEmpty)
    o["install_step"] <- step
    let proposed = JsonArray()
    for (f, e) in d.Proposed do
        let x = JsonObject()
        x["folder"] <- JsonValue.Create f
        x["exists"] <- JsonValue.Create e
        proposed.Add x
    o["proposed_folders"] <- proposed
    let scanned = JsonArray()
    for f in d.Scanned do scanned.Add(JsonValue.Create f)
    o["scanned_folders"] <- scanned
    let refused = JsonArray()
    for (f, why) in d.Refused do
        let x = JsonObject()
        x["folder"] <- JsonValue.Create f
        x["reason"] <- JsonValue.Create why
        refused.Add x
    o["refused_folders"] <- refused
    let skills = JsonArray()
    for s in d.OldSkills do
        let x = JsonObject()
        x["name"] <- JsonValue.Create s.Name
        x["path"] <- JsonValue.Create s.Path
        x["description"] <- JsonValue.Create s.Description
        x["est_tokens"] <- JsonValue.Create s.EstTokens
        x["collides_with_catalog"] <- JsonValue.Create s.Collides
        x["state"] <- JsonValue.Create s.State
        x["decision"] <- JsonValue.Create s.Decision
        skills.Add x
    o["old_skills"] <- skills
    o["catalog_copies_skipped"] <- JsonValue.Create d.CatalogCopies
    o["old_skills_to_decide"] <- JsonValue.Create(d.OldSkills |> List.filter (fun s -> s.State = "new") |> List.length)
    o

let private detectText (d: Detect) : string list =
    [ yield $"project: {d.Root}"
      yield $"""hosts: {(if d.Hosts.IsEmpty then "(none detected)" else String.Join(", ", d.Hosts))} (from {d.HostSource}); the setup command is delivered to {String.Join(", ", setupHosts)} in v1"""
      if not d.HostsOutsideV1.IsEmpty then yield $"""not covered in v1: {String.Join(", ", d.HostsOutsideV1)}"""
      yield
          (if d.Installed then $"""install: present, catalog {(if d.ProjectCatalogVersion = "" then "(none recorded yet)" else d.ProjectCatalogVersion)} (tool {d.ToolCatalogVersion})"""
           else "install: none")
      if d.LaneSessions.IsEmpty then yield "lane session: none in progress"
      else
          yield $"""lane session IN PROGRESS: {String.Join(", ", d.LaneSessions |> List.map (fun (s, r) -> s + "/" + r))}; install and update are human-only: show the command, do not run it"""
      yield $"next: {d.Command} ({d.CommandState})"
      yield "proposed folders (the human confirms which to scan): " + String.Join(", ", d.Proposed |> List.map (fun (f, e) -> f + (if e then "" else " (absent)")))
      for (f, why) in d.Refused do yield $"refused folder {f}: {why}"
      if d.Scanned.IsEmpty then yield "scanned: nothing yet (pass --folders a,b after the human confirms)"
      else
          yield "scanned: " + String.Join(", ", d.Scanned)
          let toDecide = d.OldSkills |> List.filter (fun s -> s.State = "new") |> List.length
          yield $"old skills: {d.OldSkills.Length}, to decide: {toDecide} ({d.CatalogCopies} catalog copy or link entries skipped)"
          for s in d.OldSkills do
              let col = if s.Collides then "; SAME NAME as a catalog skill" else ""
              let dec = if s.Decision <> "" then $"; answered: {s.Decision}" else ""
              yield $"- {s.Name} ({s.Path}) ~{s.EstTokens} tokens, {s.State}{col}{dec}: {s.Description}" ]

// ---------------------------------------------------------------------------
// Record (FR-017)
// ---------------------------------------------------------------------------

/// The answers a decision step takes; None for a step name that is not a setup decision.
let answersOf (step: string) : string list option =
    if oldSkillStep.IsMatch step then Some skillAnswers
    elif step = "semantic" then Some semanticAnswers
    elif step = "semantic-build" then Some semanticBuildAnswers
    elif List.contains step fixedDecisionSteps then Some yesNo
    else None

let record (root: string) (now: DateTime) (step: string) (answer: string) (reason: string) (saw: string list) (recommended: string) : Result<string, string> =
    match answersOf step with
    | None ->
        Error $"""unknown step '{step}' (one of: {String.Join(", ", fixedDecisionSteps)}, semantic, old-skill-<name>)"""
    | Some answers when not (List.contains answer answers) ->
        Error $"""step '{step}' takes the answer {String.Join(" | ", answers)}, not '{answer}'"""
    | Some _ ->
        let sawList =
            saw
            |> List.map (fun p ->
                match normalizeFolder root p with
                | Error why -> Error $"--saw {p}: {why}"
                | Ok rel ->
                    match GateRecords.sawFile root (Path.Combine(root, rel)) with
                    | Some s -> Ok s
                    | None -> Error $"--saw {p}: not a file in the project")
        match sawList |> List.tryPick (fun r -> match r with Error e -> Some e | _ -> None) with
        | Some e -> Error e
        | None ->
            let gate = gateOf step
            let prior = GateRecords.latestFor root "setup_decision" session gate
            let rec1, redacted = GateRecords.cleanReason recommended
            // the language gaps of the chosen semantic provider are recorded with the choice (the tool adds them, not the agent)
            let reason =
                if step = "semantic" then
                    match Semantic.coverageNote root answer with
                    | "" -> reason
                    | note -> (if reason = "" then note else reason + " | " + note)
                else reason
            let d =
                { GateRecords.basic root now session "setup_decision" gate lane with
                    Saw = sawList |> List.choose (fun r -> match r with Ok s -> Some s | _ -> None)
                    Recommendations = (if rec1 = "" then [] else [ rec1 ])
                    Answer = answer
                    Reason = reason
                    ReasonRedacted = redacted
                    // the human's word came through the chat, relayed by the agent; no hook attests it
                    Source = "chat"
                    Attestation = "unattested"
                    Supersedes = (match prior with Some p -> p.Id | None -> "") }
            GateRecords.write root d

// ---------------------------------------------------------------------------
// Summary (FR-015)
// ---------------------------------------------------------------------------

type StepResult = { Step: string; Status: string; Next: string }

let parseStepArg (a: string) : Result<StepResult, string> =
    let eq = a.IndexOf '='
    if eq <= 0 then Error $"--step {a}: expected NAME=STATUS[:NEXT COMMAND]"
    else
        let name = a.Substring(0, eq).Trim().ToLowerInvariant()
        let rest = a.Substring(eq + 1)
        let colon = rest.IndexOf ':'
        let status, next = if colon < 0 then rest.Trim().ToLowerInvariant(), "" else rest.Substring(0, colon).Trim().ToLowerInvariant(), rest.Substring(colon + 1).Trim()
        if not (List.contains name summarySteps) then Error $"""unknown step '{name}' (one of: {String.Join(", ", summarySteps)})"""
        elif not (List.contains status summaryStatuses) then Error $"""step '{name}': status '{status}' is not one of {String.Join(", ", summaryStatuses)}"""
        elif status = "fail" && next = "" then Error $"step '{name}': a fail needs the next command (NAME=fail:COMMAND)"
        else Ok { Step = name; Status = status; Next = next }

/// The summary lines; every step of `summarySteps` appears once, a step nobody reported counts as `skip`.
let summaryLines (results: StepResult list) : string list =
    let byName = results |> List.map (fun r -> r.Step, r) |> Map.ofList
    [ yield "Setup summary"
      for s in summarySteps do
          match Map.tryFind s byName with
          | Some r ->
              let next = if r.Next = "" then "" else (if r.Status = "fail" then $"; next: {r.Next}" else $" ({r.Next})")
              yield $"- {s}: {r.Status}{next}"
          | None -> yield $"- {s}: skip (not reported)"
      let fails = results |> List.filter (fun r -> r.Status = "fail") |> List.length
      yield (if fails = 0 then "result: no failed step" else $"result: {fails} failed step(s); run the next command of each, then run the setup again") ]

// ---------------------------------------------------------------------------
// A written summary that survives a failure (FR-008): `.agents/setup-summary.md` for the human, `.agents/setup-state.json`
// for the next run. `summary --write` merges what the run reported over the earlier state, so a rerun continues from the
// failed step: a step it does not report keeps its earlier status, a reported step replaces it.
// ---------------------------------------------------------------------------

let statePath (root: string) = Path.Combine(root, ".agents", "setup-state.json")
let summaryPath (root: string) = Path.Combine(root, ".agents", "setup-summary.md")

/// The steps of the last written summary (empty when none or unreadable).
let readState (root: string) : StepResult list =
    try
        if not (File.Exists(statePath root)) then []
        else
            match JsonNode.Parse(File.ReadAllText(statePath root)) with
            | :? JsonObject as o ->
                match o["steps"] with
                | :? JsonArray as a ->
                    [ for n in a do
                          match n with
                          | :? JsonObject as x ->
                              let g (k: string) = match x[k] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, t when not (isNull t) -> t | _ -> "") | _ -> ""
                              if List.contains (g "step") summarySteps && List.contains (g "status") summaryStatuses then
                                  yield { Step = g "step"; Status = g "status"; Next = g "next" }
                          | _ -> () ]
                | _ -> []
            | _ -> []
    with _ -> []

/// What this run reported over what the earlier run left: unreported steps keep their earlier status.
let mergeState (earlier: StepResult list) (reported: StepResult list) : StepResult list =
    let now = reported |> List.map (fun r -> r.Step) |> Set.ofList
    let carried = earlier |> List.filter (fun r -> not (now.Contains r.Step)) |> List.map (fun r -> if r.Status = "fail" then r else { r with Next = "earlier run" })
    reported @ carried

let writeState (root: string) (results: StepResult list) (lines: string list) : unit =
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    let a = JsonArray()
    for s in summarySteps do
        match results |> List.tryFind (fun r -> r.Step = s) with
        | Some r ->
            let x = JsonObject()
            x["step"] <- JsonValue.Create r.Step
            x["status"] <- JsonValue.Create r.Status
            x["next"] <- JsonValue.Create(fst (Secrets.redact r.Next))
            a.Add x
        | None -> ()
    o["steps"] <- a
    PathSafety.createDir (Path.Combine(root, ".agents"))
    PathSafety.SafeFile.Replace(statePath root, o.ToJsonString jsonOptions + "\n")
    PathSafety.SafeFile.Replace(summaryPath root, String.Join("\n", lines) + "\n")

// ---------------------------------------------------------------------------
// CLI
// ---------------------------------------------------------------------------

let private usage =
    "usage: reins setup detect [--folders a,b] [--json] | setup record --step S --answer A [--reason R] [--saw PATH] [--recommended T] | setup summary [--step NAME=STATUS[:NEXT]]... [--write] | setup prereq|packs|doctor [--json] [--target DIR] | setup plugin [--host claude|copilot]"

/// `--flag value` pairs (repeatable flags keep every value), bare `--json`, and the unknown rest.
let private parse (valued: string list) (args: string list) : Result<Map<string, string list> * bool, string> =
    let rec go (xs: string list) (m: Map<string, string list>) (json: bool) =
        match xs with
        | [] -> Ok(m, json)
        | "--json" :: r -> go r m true
        | "--write" :: r -> go r (Map.add "--write" [ "1" ] m) json
        | f :: v :: r when List.contains f valued -> go r (Map.add f ((Map.tryFind f m |> Option.defaultValue []) @ [ v ]) m) json
        | [ f ] when List.contains f valued -> Error $"missing value for {f}"
        | a :: _ -> Error $"unexpected argument '{a}'"
    go args Map.empty false

let runCli (catalog: string) (cwd: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (argv: string list) : int =
    let fail (msg: string) =
        err.WriteLine $"setup: {msg}"
        err.WriteLine usage
        2
    match argv with
    // spec 022 steps 5a-3 and 5b
    | [ "plugin" ] | [ "plugin"; "--host"; "claude" ] -> ChatPlugin.setup ChatPlugin.claude out err
    | [ "plugin"; "--host"; "copilot" ] -> ChatPlugin.setup ChatPlugin.copilot out err
    | "style" :: rest ->
        let rec target (xs: string list) (acc: string list) (t: string option) =
            match xs with
            | "--target" :: v :: r -> target r acc (Some v)
            | x :: r -> target r (x :: acc) t
            | [] -> t, List.rev acc
        let t, styleArgs = target rest [] None
        let root =
            match t with
            | Some t -> Path.GetFullPath(Path.Combine(cwd, t))
            | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd
        SetupStyle.run root now out err styleArgs
    | verb :: rest when List.contains verb [ "detect"; "record"; "summary" ] ->
        match parse [ "--target"; "--folders"; "--step"; "--answer"; "--reason"; "--saw"; "--recommended" ] rest with
        | Error e -> fail e
        | Ok(m, json) ->
            let one k = Map.tryFind k m |> Option.bind List.tryLast
            let root =
                match one "--target" with
                | Some t -> Path.GetFullPath(Path.Combine(cwd, t))
                | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd
            match verb with
            | "detect" ->
                let folders =
                    Map.tryFind "--folders" m
                    |> Option.map (List.collect (fun v -> v.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) |> Array.toList))
                let d = detect catalog root folders
                if json then out.WriteLine((detectJson d).ToJsonString jsonOptions)
                else for l in detectText d do out.WriteLine l
                0
            | "record" ->
                match one "--step", one "--answer" with
                | Some step, Some answer ->
                    match record root now (step.Trim().ToLowerInvariant()) (answer.Trim().ToLowerInvariant()) (defaultArg (one "--reason") "") (Map.tryFind "--saw" m |> Option.defaultValue []) (defaultArg (one "--recommended") "") with
                    | Ok name ->
                        out.WriteLine $"OK recorded {step}={answer} (gate kind setup, source chat): {name}"
                        0
                    | Error e ->
                        err.WriteLine $"setup record: {e}"
                        1
                | _ -> fail "record needs --step and --answer"
            | "summary" ->
                let parsed = (Map.tryFind "--step" m |> Option.defaultValue []) |> List.map parseStepArg
                match parsed |> List.tryPick (fun r -> match r with Error e -> Some e | _ -> None) with
                | Some e -> fail e
                | None ->
                    let reported = parsed |> List.choose (fun r -> match r with Ok x -> Some x | _ -> None)
                    let write = Map.containsKey "--write" m
                    let results = if write then mergeState (readState root) reported else reported
                    // FR-016: the summary carries no secret: the commands are scanned like any text the tool writes
                    let lines = summaryLines results |> List.map (fun l -> let red, _ = Secrets.redact l in red)
                    for l in lines do out.WriteLine l
                    if write then
                        writeState root results lines
                        out.WriteLine "written: .agents/setup-summary.md, .agents/setup-state.json (a rerun continues from the failed step)"
                    if results |> List.exists (fun r -> r.Status = "fail") then 1 else 0
            | _ -> fail "unknown verb"
    | _ -> fail "expected detect | record | summary | style | plugin"
