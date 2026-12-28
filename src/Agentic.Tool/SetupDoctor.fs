module Agentic.Tool.SetupDoctor

// Spec 008 FR-001, FR-002, FR-004, FR-006, FR-008: the read-only side of the wizard parts of the setup agent.
//
//   reins setup prereq [--json] [--target DIR]     what is missing before install, with this OS's install line (core/tools.yml)
//   reins setup packs  [--json] [--target DIR]     stack packs and features the project's files point to, with the evidence
//   reins setup doctor [--json] [--folders a,b] [--target DIR]   every step checked; only what needs attention is listed
//
// Nothing here writes into the project or runs an install line. `packs` is evidence for the human's confirmation, not a
// recommender: the recommendation is still written by `reins recommend` through `/pipeline-adapt`. `doctor` reuses `detect`,
// `tools check`, `memory`, `map` and `semantic` status; `reins verify` stays a separate read-only command the agent runs.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

let private jsonOptions =
    JsonSerializerOptions(WriteIndented = true, NewLine = "\n", Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

/// One checked thing. `State`: `ok` (in order, not listed by the text output), `attention` (the human has something to do),
/// `info` (optional; not a problem).
type Item =
    { Step: string
      State: string
      Detail: string
      /// The exact command or instruction; empty when nothing to run.
      Command: string
      /// The agent shows the command and runs nothing (a lane session is open).
      HumanOnly: bool }

let private item step state detail command = { Step = step; State = state; Detail = detail; Command = command; HumanOnly = false }

// ---------------------------------------------------------------------------
// Prerequisites (FR-001, FR-006)
// ---------------------------------------------------------------------------

/// Tools that are not ok, as items. A required tool is `attention`, an optional one `info`. The install line is the tools.yml
/// `fix` of the current OS.
let toolItems (step: string) (r: Tools.Report) : Item list =
    [ for t in r.Results do
          if t.Status <> Tools.Ok then
              let need = Tools.needName t.Need
              let why = match t.Detail with Some d -> " (" + d + ")" | None -> ""
              let state = if t.Need = Tools.Required then "attention" else "info"
              item step state $"{need} tool '{t.Id}' is {Tools.statusName t.Status}{why}" (defaultArg t.Fix "") ]

let private toolReport (catalog: string) (root: string) : Tools.Report =
    Tools.run catalog (Lanes.manifestPacks root) root Tools.emptyContext

/// `prereq`: the whole tools.yml checked for this OS. Required first, then optional; the install lines are for the human to run.
let prereq (catalog: string) (root: string) : Item list * Tools.Report =
    let r = toolReport catalog root
    let items = toolItems "prereq" r |> List.sortBy (fun i -> if i.State = "attention" then 0 else 1)
    let errs = r.Errors |> List.map (fun e -> item "prereq" "attention" e "")
    errs @ items, r

// ---------------------------------------------------------------------------
// Packs (FR-002): evidence from the files, never a decision
// ---------------------------------------------------------------------------

type PackEvidence =
    { Pack: string
      Description: string
      /// Evidence lines for the pack itself (project-relative file with `/`, or a PROJECT.md phrase).
      Evidence: string list
      /// Optional features with their own evidence; only the ones that have some.
      Features: (string * string list) list }

let private skippedDirs = set [ ".git"; "node_modules"; "bin"; "obj"; ".agents"; ".claude"; ".cursor"; ".github"; ".idea"; ".vs"; "packs"; "TestResults" ]

/// Project files down to depth 4 (project-relative, `/`), ordinal order; skips tool and build folders and links.
let private projectFiles (root: string) : string list =
    let acc = ResizeArray<string>()
    let rec walk (dir: string) (depth: int) =
        if depth <= 4 then
            for f in Directory.GetFiles dir do
                if not (PathSafety.isLink f) then acc.Add(Path.GetRelativePath(root, f).Replace('\\', '/'))
            for d in Directory.GetDirectories dir do
                let name = Path.GetFileName d
                if not (skippedDirs.Contains name) && not (PathSafety.isLink d) then walk d (depth + 1)
    if Directory.Exists root then walk root 0
    acc |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Seq.toList

let private looksLikeFile (signal: string) =
    Regex.IsMatch(signal, @"^[\w.*\-/]+$") && (signal.Contains '.' || signal.Contains '*' || signal.Contains '/')

let private globRegex (signal: string) =
    Regex("^" + Regex.Escape(signal).Replace(@"\*", "[^/]*") + "$", RegexOptions.IgnoreCase ||| RegexOptions.Compiled)

/// Evidence for one signal: up to three files, or one PROJECT.md mention.
let private evidenceFor (files: string list) (brief: string) (signal: string) : string list =
    // a signal with no literal character (`*`: the fallback pack matches every project) is no evidence
    if Regex.IsMatch(signal, @"^[*.\s]*$") then []
    elif looksLikeFile signal then
        let rx = globRegex signal
        let hits = files |> List.filter (fun f -> rx.IsMatch f || rx.IsMatch(Path.GetFileName f))
        hits |> List.truncate 3 |> List.map (fun f -> $"{f} (signal {signal})")
    elif brief <> "" && brief.IndexOf(signal, StringComparison.OrdinalIgnoreCase) >= 0 then [ $"PROJECT.md mentions \"{signal}\"" ]
    else []

let private strOf (n: JsonNode) : string =
    match n with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, t when not (isNull t) -> t | _ -> "")
    | _ -> ""

let private strings (n: JsonNode) : string list =
    match n with
    | :? JsonArray as a -> [ for x in a do
                                 let t = strOf x
                                 if t <> "" then yield t ]
    | _ -> []

/// Packs of the catalog whose `signals` match the project, most evidence first (ties by name, ordinal).
let packEvidence (catalog: string) (root: string) : PackEvidence list =
    let files = projectFiles root
    let briefPath = Path.Combine(root, "PROJECT.md")
    let brief = if File.Exists briefPath && not (PathSafety.isSpecialFile briefPath) then File.ReadAllText briefPath else ""
    [ for name in Recommend.availablePacks catalog do
          match Settings.tryParseObject (Path.Combine(catalog, "packs", name, "pack.json")) with
          | None -> ()
          | Some o ->
              let own = strings o["signals"] |> List.collect (evidenceFor files brief) |> List.distinct
              let feats =
                  match o["optional_features"] with
                  | :? JsonObject as fo ->
                      [ for kv in fo do
                            match kv.Value with
                            | :? JsonObject as f ->
                                let ev = strings f["signals"] |> List.collect (evidenceFor files brief) |> List.distinct
                                if not ev.IsEmpty then yield kv.Key, ev
                            | _ -> () ]
                      |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
                  | _ -> []
              if not own.IsEmpty then
                  let desc = strOf o["description"]
                  yield { Pack = name; Description = desc; Evidence = own; Features = feats } ]
    |> List.sortWith (fun a b ->
        match compare b.Evidence.Length a.Evidence.Length with
        | 0 -> String.CompareOrdinal(a.Pack, b.Pack)
        | c -> c)

/// The packs of the recommendation the project already has, and its manifest status.
let currentPacks (root: string) : string list * string =
    let status =
        match Settings.tryParseObject (Path.Combine(root, "pipeline.manifest.json")) with
        | Some o -> strOf o["status"]
        | None -> ""
    let packs =
        match Settings.tryParseObject (Path.Combine(root, ".agents", "pipeline.recommendation.json")) with
        | Some o ->
            match o["packs"] with
            | :? JsonArray as a ->
                [ for p in a do
                      match p with
                      | :? JsonObject as po ->
                          let n = strOf po["name"]
                          if n <> "" then yield n
                      | _ -> () ]
            | _ -> []
        | None -> []
    packs, status

// ---------------------------------------------------------------------------
// Doctor (FR-004, FR-008)
// ---------------------------------------------------------------------------

/// Every step checked. Read-only: the tool probe cache is the only thing written, outside the project.
let doctor (catalog: string) (root: string) (folders: string list option) : Item list =
    let d = Setup.detect catalog root folders
    let items = ResizeArray<Item>()
    // install
    let packsNow, statusNow = currentPacks root
    let notAdapted = d.Installed && (packsNow.IsEmpty || statusNow = "needs_adapt")
    if not d.Installed then items.Add(item "install" "attention" "no install in this project" d.Command)
    elif d.CommandState = "in_order" then items.Add(item "install" "ok" $"catalog {d.ProjectCatalogVersion}" "")
    // a fresh install records no catalog version until it is adapted: the adapt run applies the catalog, so no second command
    elif notAdapted && d.ProjectCatalogVersion = "" then ()
    else
        items.Add { item "install" "attention" $"""catalog {(if d.ProjectCatalogVersion = "" then "(none recorded)" else d.ProjectCatalogVersion)} differs from the tool's {d.ToolCatalogVersion}""" d.Command with HumanOnly = (d.CommandState = "shown_only") }
    // tools (required ones need attention, optional ones are information)
    let r = toolReport catalog root
    let tools = toolItems "tools" r
    for e in r.Errors do items.Add(item "tools" "attention" e "")
    if tools.IsEmpty && r.Errors.IsEmpty then items.Add(item "tools" "ok" "every tool is ok" "")
    items.AddRange tools
    // packs: an installed project without a recommendation was never adapted (the `skills add` gap)
    if d.Installed then
        let packs, status = packsNow, statusNow
        if notAdapted then
            items.Add(item "packs" "attention" "the project is installed but not adapted: no recommendation or manifest status needs_adapt" "/pipeline-adapt mode=init")
        else items.Add(item "packs" "ok" ("packs: " + String.Join(", ", packs)) "")
    // old skills (only when the human confirmed folders)
    let toDecide = d.OldSkills |> List.filter (fun s -> s.State = "new")
    for s in toDecide do items.Add(item "old-skills" "attention" $"{s.Name} ({s.Path}) has no decision yet" "decide it in /pipeline-setup (keep as own, catalog version, skip)")
    if not d.Scanned.IsEmpty && toDecide.IsEmpty then items.Add(item "old-skills" "ok" "no undecided old skill" "")
    // memory index
    match Memory.indexStatus root with
    | "none", _ -> ()
    | "fresh", n -> items.Add(item "memory-reindex" "ok" $"index fresh, {n} entries" "")
    | state, n -> items.Add(item "memory-reindex" "attention" $"memory index is {state} ({n} entries)" "reins memory reindex")
    // code map
    if d.Installed then
        let cfg = CodeMap.readConfig root
        match CodeMap.status root cfg with
        | CodeMap.NoProvider why -> items.Add(item "code-map" "info" $"no map provider: {why}" "")
        | CodeMap.NotBuilt -> items.Add(item "code-map" "attention" "the code map is not built" "reins map build")
        | CodeMap.Built(_, _, true) -> items.Add(item "code-map" "attention" "the code map was built at another commit" "reins map build")
        | CodeMap.Built(_, _, false) -> items.Add(item "code-map" "ok" "map is fresh" "")
        // semantic index: the build is the human's
        let scfg, _ = Semantic.readConfigChecked root
        if scfg.Provider = "none" then ()
        else
            match Semantic.resolveProvider root scfg with
            | Error why -> items.Add(item "semantic" "attention" $"semantic provider {scfg.Provider} is not usable: {why}" "reins tools check")
            | Ok p ->
                let det = Semantic.detect root scfg p
                match det.State with
                | Semantic.Fresh -> items.Add(item "semantic" "ok" "semantic index is fresh" "")
                | st ->
                    items.Add(item "semantic" "attention" $"semantic index: {Semantic.stateText st}; the build is yours, not the agent's" "reins semantic build --print")
    // an earlier run that failed and was not repeated (FR-008): listed unless a check above already covers the step
    let covered = items |> Seq.filter (fun i -> i.State = "attention") |> Seq.map (fun i -> i.Step) |> Set.ofSeq
    for r in Setup.readState root do
        if r.Status = "fail" && not (covered.Contains r.Step) then
            items.Add(item r.Step "attention" "failed in the last setup run" r.Next)
    List.ofSeq items

let private itemJson (i: Item) : JsonObject =
    let o = JsonObject()
    o["step"] <- JsonValue.Create i.Step
    o["state"] <- JsonValue.Create i.State
    o["detail"] <- JsonValue.Create(fst (Secrets.redact i.Detail))
    o["command"] <- JsonValue.Create(fst (Secrets.redact i.Command))
    o["human_only"] <- JsonValue.Create i.HumanOnly
    o

let private itemsJson (kind: string) (items: Item list) (extra: JsonObject -> unit) : string =
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["kind"] <- JsonValue.Create kind
    o["needs_attention"] <- JsonValue.Create(items |> List.filter (fun i -> i.State = "attention") |> List.length)
    let a = JsonArray()
    for i in items do a.Add(itemJson i)
    o["items"] <- a
    extra o
    o.ToJsonString jsonOptions

let private itemLines (items: Item list) : string list =
    [ for i in items do
          if i.State <> "ok" then
              let mark = if i.State = "attention" then "NEEDS ATTENTION" else "info"
              let only = if i.HumanOnly then " [human runs it; the agent runs nothing]" else ""
              yield $"{mark} {i.Step}: {i.Detail}"
              if i.Command <> "" then yield $"  command: {fst (Secrets.redact i.Command)}{only}" ]

let private packsJson (found: PackEvidence list) (current: string list) (status: string) : JsonObject -> unit =
    fun o ->
        o["manifest_status"] <- JsonValue.Create status
        let cur = JsonArray()
        for p in current do cur.Add(JsonValue.Create p)
        o["current_packs"] <- cur
        let a = JsonArray()
        for p in found do
            let x = JsonObject()
            x["pack"] <- JsonValue.Create p.Pack
            x["description"] <- JsonValue.Create p.Description
            let ev = JsonArray()
            for e in p.Evidence do ev.Add(JsonValue.Create e)
            x["evidence"] <- ev
            let fs = JsonArray()
            for (f, es) in p.Features do
                let y = JsonObject()
                y["feature"] <- JsonValue.Create f
                let ys = JsonArray()
                for e in es do ys.Add(JsonValue.Create e)
                y["evidence"] <- ys
                fs.Add y
            x["features"] <- fs
            a.Add x
        o["proposals"] <- a

// ---------------------------------------------------------------------------
// CLI
// ---------------------------------------------------------------------------

let runCli (catalog: string) (cwd: string) (out: TextWriter) (err: TextWriter) (verb: string) (args: string list) : int =
    let rec parse (xs: string list) (json: bool) (target: string option) (folders: string list option) =
        match xs with
        | [] -> Ok(json, target, folders)
        | "--json" :: r -> parse r true target folders
        | "--target" :: v :: r -> parse r json (Some v) folders
        | "--folders" :: v :: r ->
            parse r json target (Some(v.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) |> Array.toList))
        | a :: _ -> Error $"unexpected argument '{a}'"
    match parse args false None None with
    | Error e ->
        err.WriteLine $"setup {verb}: {e}"
        err.WriteLine $"usage: reins setup {verb} [--json] [--target DIR]"
        2
    | Ok(json, target, folders) ->
        let root =
            match target with
            | Some t -> Path.GetFullPath(Path.Combine(cwd, t))
            | None -> Runs.projectRootFrom cwd |> Option.defaultValue cwd
        match verb with
        | "prereq" ->
            let items, r = prereq catalog root
            if json then out.WriteLine(itemsJson "prereq" items (fun o -> o["os"] <- JsonValue.Create r.Os))
            else
                out.WriteLine $"prerequisites for {r.Os} (the install lines are yours to run; nothing was installed)"
                let lines = itemLines items
                if lines.IsEmpty then out.WriteLine "every prerequisite is ok" else for l in lines do out.WriteLine l
            if items |> List.exists (fun i -> i.State = "attention") then 1 else 0
        | "packs" ->
            let found = packEvidence catalog root
            let current, status = currentPacks root
            if json then out.WriteLine(itemsJson "packs" [] (packsJson found current status))
            else
                out.WriteLine $"""manifest status: {(if status = "" then "(no manifest)" else status)}; recommendation packs: {(if current.IsEmpty then "none" else String.Join(", ", current))}"""
                if found.IsEmpty then out.WriteLine "no pack matches the files or PROJECT.md: ask the human which stack this is (`reins recommend --list` names the valid packs)"
                for p in found do
                    out.WriteLine $"pack {p.Pack}: {p.Description}"
                    for e in p.Evidence do out.WriteLine $"  evidence: {e}"
                    for (f, es) in p.Features do
                        out.WriteLine $"  feature {f}:"
                        for e in es do out.WriteLine $"    evidence: {e}"
                out.WriteLine "next: show this to the human, confirm packs and features, then /pipeline-adapt writes the recommendation with `reins recommend` and applies it with `reins update`"
            0
        | _ ->
            let items = doctor catalog root folders
            let attention = items |> List.filter (fun i -> i.State = "attention")
            if json then out.WriteLine(itemsJson "doctor" items (fun _ -> ()))
            else
                if attention.IsEmpty then out.WriteLine "doctor: every checked step is in order; nothing to do"
                else
                    out.WriteLine $"doctor: {attention.Length} step(s) need attention"
                for l in itemLines (items |> List.filter (fun i -> i.State = "attention")) do out.WriteLine l
                let info = items |> List.filter (fun i -> i.State = "info")
                if not info.IsEmpty then
                    out.WriteLine $"""optional, not needed: {String.Join("; ", info |> List.map (fun i -> i.Detail))} (`reins setup prereq` shows the install lines)"""
            if attention.IsEmpty then 0 else 1
