module Agentic.Tool.Routing

// Which repo a card works in and what follows from it (spec 021, FR-005 to FR-009): the repo table on the cards that plan
// the work, the check that a task stays in one repo, the warning about the order of tasks, and the packs, commands and
// branch of a routed card. A workspace without a repo table has no listed repo, and then nothing here says anything.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions

/// The repo of a set of declared files.
type Route =
    /// Files of the workspace itself, or none declared.
    | Workspace
    | Repo of Repos.Repo
    /// Only a card that was planned before the table (or by hand) has this: FR-007 refuses such a task.
    | Several of Repos.Repo list

/// The usable rows of the table.
let listed (manifest: JsonObject option) : Repos.Repo list =
    match manifest with
    | Some m -> (Repos.parse m).Repos |> List.filter (fun r -> (Repos.pathProblem r.Path).IsNone)
    | None -> []

/// FR-006: the repo of a declared set. A path names its repo by itself; nothing a handoff or a card states is read.
let routeOf (project: string) (repos: Repos.Repo list) (files: string list) : Route =
    match RepoChecks.reposOfEntries project repos files with
    | [] -> Workspace
    | [ r ] -> Repo r
    | several -> Several several

let private csv (items: string list) = String.Join(", ", items)
let private named (r: Repos.Repo) = $"'{r.Id}'"
/// A role text of at most `width` characters, never cut between the two halves of a character outside the basic plane.
let private shortRole (width: int) (t: string) =
    if t.Length <= width then t
    else t.Substring(0, (if Char.IsHighSurrogate t[width - 1] then width - 1 else width)).TrimEnd() + "..."
let private tokens (text: string) = Budget.estTokens (Encoding.UTF8.GetByteCount text)

// ---------------------------------------------------------------------------
// FR-005: the table on requirements, plan and tasks cards
// ---------------------------------------------------------------------------

let private planningRoles = set [ "requirements"; "design"; "planning" ]

/// The steps that plan the work are found by their role, which every lane shares, and the step that cuts the tasks also
/// by its output.
let carriesTable (repos: Repos.Repo list) (role: string) (requiredOutputs: string list) : bool =
    not repos.IsEmpty && (planningRoles.Contains role || List.contains "parallel_tasks" requiredOutputs)

/// The card field `repos`.
let tableJson (repos: Repos.Repo list) : JsonArray =
    let rows = JsonArray()
    for r in repos do
        let o = JsonObject()
        o["id"] <- JsonValue.Create r.Id
        o["path"] <- JsonValue.Create r.Path
        o["role"] <- (match r.Role with Some t -> JsonValue.Create t | None -> null)
        let deps = JsonArray()
        for d in r.DependsOn do deps.Add(JsonValue.Create d)
        o["depends_on"] <- deps
        rows.Add o
    rows

/// The table in a brief. The role texts are cut, and that is said, until the block takes at most `room` tokens. No repo is
/// ever left out: a table too long even without roles is returned as it is, and the brief is then over its budget.
let tableBlock (repos: Repos.Repo list) (cutsTasks: bool) (room: int) : string =
    let render (width: int option) =
        let role (r: Repos.Repo) =
            match r.Role, width with
            | None, _ | _, Some 0 -> ""
            | Some t, Some w -> ": " + shortRole w t
            | Some t, None -> ": " + t
        let cut = width |> Option.exists (fun w -> repos |> List.exists (fun r -> r.Role |> Option.exists (fun t -> t.Length > w)))
        let lines =
            [ yield "- Repos of this workspace, each a git repository of its own (declared files stay relative to the workspace, so a path names its repo):"
              for r in repos do
                  let deps = if r.DependsOn.IsEmpty then "" else $" (depends on {csv r.DependsOn})"
                  yield $"  - {r.Id} in {r.Path}/{role r}{deps}"
              if cut then
                  let how = if width = Some 0 then "left out" else "shortened"
                  yield $"  The role texts are {how} to fit the brief budget; the full ones: reins repos list"
              if cutsTasks then
                  yield "- One task, one repo: a parallel_tasks item with files in two of these repos is refused, and a folder or pattern above several repos counts for each of them; split it into one task per repo. Files of the workspace itself (specs/, docs/) count as no repo. List the tasks of a repo before those of a repo that depends on it." ]
        String.Join("\n", lines |> List.map HandoffRules.oneLine) + "\n"
    let texts = [ None; Some 80; Some 40; Some 0 ] |> List.map render
    texts |> List.tryFind (fun t -> tokens t <= room) |> Option.defaultValue (List.last texts)

// ---------------------------------------------------------------------------
// FR-007, FR-008: the tasks of a plan
// ---------------------------------------------------------------------------

/// The id and files of each `parallel_tasks` item of a handoff, in order. Items without them are the type check's business.
let tasksOf (handoff: JsonObject) : (string * string list) list =
    let text (n: JsonNode | null) =
        match n with
        | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
        | _ -> None
    match handoff["outputs"] with
    | :? JsonObject as o ->
        match o["parallel_tasks"] with
        | :? JsonArray as items ->
            [ for item in items do
                  match item with
                  | :? JsonObject as t ->
                      let files = match t["files"] with :? JsonArray as fs -> fs |> Seq.choose text |> Seq.toList | _ -> []
                      // an entry that is refused anyway is not looked up on disk
                      yield defaultArg (text t["id"]) "without an id", files |> List.filter (fun f -> (HandoffRules.fileEntryProblem f).IsNone)
                  | _ -> () ]
        | _ -> []
    | _ -> []

/// FR-007: the refusal of every task with files in more than one listed repo.
let splitReasons (project: string) (repos: Repos.Repo list) (tasks: (string * string list) list) : string list =
    [ for (id, files) in tasks do
          match routeOf project repos files with
          | Several several ->
              let where =
                  several
                  |> List.map (fun r ->
                      let own = files |> List.filter (fun f -> not (RepoChecks.reposOfEntries project [ r ] [ f ]).IsEmpty)
                      $"repo {named r} ({RepoChecks.shown 3 own})")
              yield
                  $"""task_in_two_repos: task {HandoffRules.oneLine id} names files in {String.Join(" and ", where)}; a task belongs to one repo: split it into one task per repo, and in place of a folder or pattern above several repos name the folder in the repo it means"""
          | _ -> () ]

type OrderWarning =
    { Repo: string
      DependsOn: string
      /// Tasks of `Repo` that come before a task of `DependsOn`, and those tasks.
      Early: string list
      Late: string list }

/// Every repo `id` depends on, over any number of steps; `id` itself is in it when the table has a cycle.
let private dependencies (repos: Repos.Repo list) (id: string) : Set<string> =
    let direct (i: string) = repos |> List.tryFind (fun r -> r.Id = i) |> Option.map (fun r -> r.DependsOn) |> Option.defaultValue []
    let rec go (seen: Set<string>) (todo: string list) =
        match todo with
        | [] -> seen
        | i :: rest when seen.Contains i -> go seen rest
        | i :: rest -> go (seen.Add i) (direct i @ rest)
    go Set.empty (direct id)

/// FR-008: the tasks of a repo that stand before those of one it depends on. Cards are handed out in list order, but the
/// tasks of one batch can run at the same time.
let orderWarnings (project: string) (repos: Repos.Repo list) (tasks: (string * string list) list) : OrderWarning list =
    if repos |> List.forall (fun r -> r.DependsOn.IsEmpty) then []
    else
        let placed = [ for (i, (id, files)) in List.indexed tasks do match routeOf project repos files with Repo r -> i, id, r.Id | _ -> () ]
        let needs = placed |> List.map (fun (_, _, r) -> r) |> List.distinct |> List.map (fun r -> r, dependencies repos r)
        [ for (repo, over) in needs do
              for (other, back) in needs do
                  if repo <> other && over.Contains other && not (back.Contains repo) then
                      let own = placed |> List.filter (fun (_, _, r) -> r = repo)
                      let theirs = placed |> List.filter (fun (_, _, r) -> r = other)
                      let index (i, _, _) = i
                      let early = own |> List.filter (fun t -> index t < (theirs |> List.map index |> List.max))
                      let late = theirs |> List.filter (fun t -> index t > (own |> List.map index |> List.min))
                      if not early.IsEmpty then
                          { Repo = repo; DependsOn = other; Early = early |> List.map (fun (_, id, _) -> id); Late = late |> List.map (fun (_, id, _) -> id) } ]

let orderText (w: OrderWarning) : string =
    $"repo '{w.Repo}' depends on '{w.DependsOn}', but task(s) {RepoChecks.shown 5 w.Early} of '{w.Repo}' stand before task(s) {RepoChecks.shown 5 w.Late} of '{w.DependsOn}' in the list. The list is only the order in which cards are handed out: tasks of one batch can run at the same time"

// ---------------------------------------------------------------------------
// FR-009: packs, agent, commands and branch of a routed card
// ---------------------------------------------------------------------------

/// The pack a placed skill or module comes from; None for the core, a vendored source and the project's own.
let packOf (item: Placement.Item) : string option =
    match item.Source.Replace('\\', '/').Split('/') |> Array.toList with
    | "packs" :: pack :: _ -> Some pack
    | _ -> None

/// The packs that decide for a routed card: those of its repo. None: the repo names none, so the workspace's apply and
/// nothing is left out.
let private ownPacks (route: Route) : string list option =
    match route with
    | Repo r when not r.Packs.IsEmpty -> Some r.Packs
    | _ -> None

/// The placed item belongs to the card's stack. What comes from no pack belongs to every stack.
let inStack (route: Route) (item: Placement.Item) : bool =
    match ownPacks route, packOf item with
    | Some packs, Some p -> List.contains p packs
    | _ -> true

let private foreign (kind: string) (route: Route) (lockEntries: Placement.Item list) (agent: string) : (string * string) list =
    [ for i in lockEntries do
          if i.Agent = agent && i.Kind = kind && not (inStack route i) then i.Name, defaultArg (packOf i) "" ]
    |> List.distinct

/// The modules in the agent's folder that belong to other stacks: (module, pack). A module the step requires is never one.
let foreignModules (route: Route) (lockEntries: Placement.Item list) (required: string list) (agent: string) : (string * string) list =
    foreign Placement.kindModule route lockEntries agent |> List.filter (fun (m, _) -> not (List.contains m required))

/// The skills of other stacks that a brief names. Those every agent reaches in `.agents/skills/` (the build and test scripts
/// of the packs) are not in the placement lock and come first; then those of the agent's own folder.
let foreignSkills (project: string) (route: Route) (lockEntries: Placement.Item list) (agent: string) : string list =
    let shared =
        match ownPacks route with
        | None -> []
        | Some own ->
            let dir = Path.Combine(project, ".agents", "skills")
            let names = if Directory.Exists dir then Directory.GetDirectories dir |> Array.map (Path.GetFileName >> string) |> Array.sort |> Array.toList else []
            [ for n in names do
                  match Repos.packsWithSkill project n with
                  | [] -> ()
                  | packs -> if not (packs |> List.exists (fun p -> List.contains p own)) then n ]
    (shared @ (foreign Placement.kindSkill route lockEntries agent |> List.map fst)) |> List.distinct

/// A handoff that says it loaded a module of another stack.
let foreignReasons (route: Route) (lockEntries: Placement.Item list) (required: string list) (agent: string) (loaded: string list) : string list =
    match route with
    | Repo r ->
        [ for (m, pack) in foreignModules route lockEntries required agent do
              if List.contains m loaded then
                  $"module_of_other_stack: {m} (pack {pack}), and this card works in repo '{r.Id}' with the pack(s) {csv r.Packs}; do the work by the modules of its own pack and list only those" ]
    | _ -> []

type Agent = { Name: string; Layer: string; Path: string }

/// The agent of `role` for a routed card. The registry's winner stays, unless it comes from a pack the repo does not name:
/// then an agent of the repo's packs, else the core's. An agent of the repo's own packs also goes before the core's. A
/// project agent always stays. None: keep the winner. Error: there is no agent for this stack.
let agentFor (registry: JsonObject) (role: string) (route: Route) : Result<Agent option, string> =
    let text (o: JsonObject) (key: string) =
        match o[key] with
        | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
        | _ -> None
    let winner = match registry["roles"] with :? JsonObject as rs -> (match rs[role] with :? JsonObject as w -> Some w | _ -> None) | _ -> None
    match ownPacks route, winner with
    | Some packs, Some w ->
        let layer = text w "layer"
        let winnerPack = if layer = Some "pack" then text w "pack" else None
        let fits (o: JsonObject) =
            let enabled = match o["enabled"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false
            let serves = match o["roles"] with :? JsonArray as rs -> rs |> Seq.exists (fun r -> not (isNull r) && r.ToString() = role) | _ -> false
            enabled && serves
        let candidates = match registry["agents"] with :? JsonArray as a -> [ for n in a do match n with :? JsonObject as o when fits o -> o | _ -> () ] | _ -> []
        let take (o: JsonObject) =
            match text o "name", text o "path" with
            | Some name, Some path -> Some { Name = name; Layer = defaultArg (text o "layer") ""; Path = path }
            | _ -> None
        if layer = Some "project" || winnerPack |> Option.exists (fun p -> List.contains p packs) then Ok None
        else
            let own = packs |> List.tryPick (fun p -> candidates |> List.tryFind (fun o -> text o "layer" = Some "pack" && text o "pack" = Some p) |> Option.bind take)
            match own, winnerPack with
            | Some a, _ -> Ok(Some a)
            | None, None -> Ok None
            | None, Some p ->
                match candidates |> List.tryFind (fun o -> text o "layer" = Some "core") |> Option.bind take with
                | Some a -> Ok(Some a)
                | None -> Error $"the agent of role '{role}' comes from pack '{p}', which is not a pack of the card's repo ({csv packs}), and neither those packs nor the core have one"
    | _ -> Ok None

/// The branch checked out in the repo now: one git call, made for a routed card only.
let branchOf (project: string) (repo: Repos.Repo) : string =
    match Repos.runGit (Repos.folderOf project repo) [ "branch"; "--show-current" ] 5_000 with
    | Ok b when b.Trim() <> "" -> $"branch {b.Trim()}"
    | Ok _ -> "no branch (detached HEAD)"
    | Error e -> $"branch unknown ({HandoffRules.oneLine e})"

/// The commands of the workspace: build, test, format.
type Commands = { Build: string option; Test: string option; Format: string option }

/// The gate scripts of the manifest (`gates.dev`, `gates.test`) that know `-Repo`: the shipped ones, by file name. A script
/// the user put in their place may not know it, and is not named.
let gateScripts (dev: string option) (test: string option) : (string * string) option =
    let shipped (name: string) (path: string option) = path |> Option.filter (fun p -> p.Replace('\\', '/').EndsWith("/" + name, StringComparison.Ordinal))
    match shipped "run-dev-gate.ps1" dev, shipped "run-test-gate.ps1" test with
    | Some d, Some t -> Some(d, t)
    | _ -> None

/// A script that works on the folder it is given (`-Folder`, or the variable REINS_REPO_FOLDER, which its text names), and
/// that does not come from a pack of another stack. The build, test and format scripts of the packs are such scripts.
let takesFolder (project: string) (route: Route) (script: string) : bool =
    let text = try File.ReadAllText(Path.Combine(project, script)) with _ -> ""
    let skill = match (script.Replace('\\', '/')).Split "/skills/" with [| _; rest |] -> Some(rest.Split('/')[0]) | _ -> None
    let packs = skill |> Option.map (Repos.packsWithSkill project) |> Option.defaultValue []
    text.Contains("REINS_REPO_FOLDER", StringComparison.Ordinal)
    && (packs.IsEmpty || ownPacks route |> Option.forall (fun own -> packs |> List.exists (fun p -> List.contains p own)))

/// A command of the workspace in the form that works on the repo in `folder`: every part of it is a script that takes the
/// folder. None: it cannot be known whether the command covers that repo. The gate scripts have the same rule
/// (`Test-FolderCommand` in repo-gate.ps1), but also accept `pwsh -Command "..."`, which the variable reaches.
let forFolder (takes: string -> bool) (folder: string) (command: string) : string option =
    let script = Regex @"([^\s'""`]+\.ps1)(?=[\s'""]|$)['""]?"
    let parts = Regex.Split(command, @"&&|\|\||[;|]") |> Array.filter (fun p -> p.Trim() <> "")
    let ready (part: string) =
        let m = script.Match part
        // `-Folder` given already; or a script inside the text of `pwsh -Command`
        m.Success && not (Regex.IsMatch(part, @"\s-(Folder|Command|c)\b", RegexOptions.IgnoreCase)) && takes m.Groups[1].Value
    if parts.Length = 0 || folder.Contains '\'' || not (Array.forall ready parts) then None
    else
        let name = if Regex.IsMatch(folder, @"^[A-Za-z0-9_./-]+$") then folder else $"'{folder}'"
        Some(String.Join("", [ for p in Regex.Split(command, @"(&&|\|\||[;|])") -> script.Replace(p, (fun (m: Match) -> $"{m.Value} -Folder {name}"), 1) ]))

/// What the brief of a routed card says about its repo; empty for any other card. `required`: the modules of the step;
/// `takes`: see `takesFolder`; `otherSkills`: see `foreignSkills`.
let repoBlock (route: Route) (branch: Repos.Repo -> string) (workspace: Commands) (takes: string -> bool) (gates: (string * string) option) (lockEntries: Placement.Item list) (installed: string list) (required: string list) (otherSkills: string list) (agent: string) : string =
    let lines =
        match route with
        | Workspace -> []
        | Several rs ->
            [ $"""- Repos: the files of this card lie in {String.Join(" and ", rs |> List.map (fun r -> $"{named r} ({r.Path}/)"))}, each a git repository with its own branch, packs and commands (reins repos list --json)""" ]
        | Repo r ->
            let role = match r.Role with Some t -> $" ({shortRole 80 t})" | None -> ""
            // The commands of the workspace are written for its folder; only a script that takes a folder is known to cover the repo.
            let mutable unsure = false
            let command (name: string) (own: string option) (fallback: string option) =
                match own, fallback with
                | Some c, _ -> $"{name}: `{c}` in {r.Path}/"
                | None, Some c ->
                    match forFolder takes r.Path c with
                    | Some own -> $"{name}: `{own}` in the workspace folder (the repo sets none; this is the workspace's, for this repo)"
                    | None ->
                        unsure <- true
                        $"{name}: `{c}` in the workspace folder (the repo sets none; this is the workspace's, and it may not cover this repo)"
                | None, None -> $"{name}: none set"
            let modulesOf (packs: string list) =
                [ for i in lockEntries do
                      if i.Agent = agent && i.Kind = Placement.kindModule && (packOf i |> Option.exists (fun p -> List.contains p packs)) then i.Name ]
                |> List.distinct
            let packs = ownPacks route |> Option.defaultValue installed
            let modules = match modulesOf packs with [] -> "none" | ms -> csv ms
            let missing = match packs |> List.filter (fun p -> not (List.contains p installed)) with [] -> "" | ms -> $". Not installed in the workspace, so without skills and modules: {csv ms}"
            let foreignM = match foreignModules route lockEntries required agent with [] -> "" | fs -> $". Do not load the modules of other stacks: {csv (fs |> List.map fst)}"
            let foreignS = match otherSkills with [] -> "" | names -> $". Do not use the skills of other stacks: {RepoChecks.shown 6 names}"
            let commands = $"""{command "build" r.Build workspace.Build}; {command "test" r.Test workspace.Test}; {command "format" r.Format workspace.Format}"""
            let say = if unsure then ". Say in the summary of the handoff whether a command that may not cover this repo did" else ""
            [ $"- Repo: {r.Id} in {r.Path}/{role}, a git repository of its own, {branch r}. The code of this card is there: run git and the search for code there; paths in the handoff stay relative to the workspace"
              $"""- Packs of the repo: {(if packs.IsEmpty then "none" else csv packs)}. Their modules for you: {modules}{missing}{foreignM}{foreignS}"""
              match gates with
              | Some(dev, test) -> $"- Gates of this card, run in the workspace folder: `pwsh {dev} -Repo {r.Id}` (its build and a secret scan of the repo) and `pwsh {test} -Repo {r.Id}` (its tests)"
              | None -> ()
              $"- Commands for this card, in place of build.command, test.command and format.command of the manifest and of the scripts a module names: {commands}{say}" ]
    if lines.IsEmpty then "" else String.Join("\n", lines |> List.map HandoffRules.oneLine) + "\n"

/// A card that changes, tests or ships code but declares no files (the `fix` step, the micro lane, a test step): nothing
/// says which repo it works in, so its brief lists them all.
let needsChoice (repos: Repos.Repo list) (role: string) (declared: string list) : bool =
    not repos.IsEmpty && List.isEmpty declared && List.contains role [ "implement"; "test"; "infra" ]

/// The repos such a card chooses from, with their own build and test commands. In at most `room` tokens: long commands go
/// first, then all of them, and that is said; a repo never goes (as in `tableBlock`).
let choiceBlock (repos: Repos.Repo list) (gates: (string * string) option) (room: int) : string =
    let render (width: int option) =
        let kept (c: string) = width |> Option.forall (fun w -> c.Length <= w)
        let own (r: Repos.Repo) = [ for (name, c) in [ "build", r.Build; "test", r.Test ] do match c with Some c -> name, c | None -> () ]
        let row (r: Repos.Repo) =
            match own r with
            | [] -> "no commands of its own"
            | cs -> String.Join(", ", [ for (name, c) in cs -> if kept c then $"{name} `{c}`" else $"{name} (own command)" ])
        let cut = repos |> List.exists (fun r -> own r |> List.exists (fun (_, c) -> not (kept c)))
        let lines =
            [ yield "- This card declares no files, so nothing says which repo of the workspace its work is in. Find that out first, work in the folder of that repo with its commands, and prefer one repo (where it sets none the workspace's applies, in the workspace folder: give a script of a pack the repo with -Folder <its folder>; any other may not cover the repo, and the handoff must say whether it did):"
              for r in repos do yield $"  - {r.Id} in {r.Path}/: {row r}"
              if cut then yield "  Commands are left out to fit the brief budget; all of them: reins repos list --json"
              match gates with
              | Some(dev, test) -> yield $"- Gates, run in the workspace folder: `pwsh {dev} -Repo <id>` (build, secret scan) and `pwsh {test} -Repo <id>` (tests); without -Repo they run every repo"
              | None -> () ]
        String.Join("\n", lines |> List.map HandoffRules.oneLine) + "\n"
    let texts = [ None; Some 60; Some 0 ] |> List.map render
    texts |> List.tryFind (fun t -> tokens t <= room) |> Option.defaultValue (List.last texts)
