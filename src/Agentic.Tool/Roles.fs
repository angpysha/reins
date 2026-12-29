module Agentic.Tool.Roles

// Role registry (spec 014, contracts/registries.md "Role registry") and the writer of the
// generated `.agents/registry.json` (distinct from `.agents/packs/registry.json`).
//
// Agents come from three layers, the layer derived from the source path:
//   core    <catalog>/core/agents/*.md
//   pack    <catalog>/packs/<enabled>/agents/*.md   (`*.overlay.md` are overlays, not agents)
//   project <project>/.agents/agents/*.md whose stem is not a catalog agent (apply copies catalog
//           agents into the same folder; those copies stay in their catalog layer)
// A role resolves project > pack > core after `agents_disable` is removed. Error strings carry a
// stable prefix so `verify` can classify them: `roles_missing:`, `unknown_role:`, `tie:`, `uncovered:`
// (plus the lane prefixes from Lanes.fs).

open System
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes
open YamlDotNet.RepresentationModel
open Agentic.Tool.PipelineHome
open Agentic.Tool.Lanes

/// Role vocabulary (data-model.md "Role"). Fixed enum; not a lane list.
let vocabulary =
    [ "requirements"; "design"; "planning"; "implement"; "review"; "test"; "security"; "infra"; "docs"; "owner" ]

type Agent =
    { Name: string
      Layer: Layer
      SourcePath: string
      /// Project-relative installed path, forward slashes.
      Path: string
      /// `None` when the frontmatter has no `roles` key.
      Roles: string list option }

type Resolution =
    { /// role → winning agent, vocabulary order; unfulfilled or tied roles are absent.
      Roles: (string * Agent) list
      Agents: Agent list
      Errors: string list }

let private sortedStems (dir: string) (keep: string -> bool) =
    if Directory.Exists(dir) then
        Directory.GetFiles(dir, "*.md")
        |> Array.map Path.GetFileName
        |> Array.filter keep
        |> Array.map Path.GetFileNameWithoutExtension
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList
    else
        []

let private isOverlay (fileName: string) =
    fileName.EndsWith(".overlay.md", StringComparison.OrdinalIgnoreCase)

/// Core agent names: file stems of `<catalog>/core/agents/*.md` (replaces the old literal list).
let coreAgentNames (catalog: string) : string list =
    sortedStems (Path.Combine(catalog, "core", "agents")) (fun _ -> true)

/// Agent definitions shipped by a pack (`packs/<p>/agents/*.md` minus overlays).
let packAgentNames (catalog: string) (pack: string) : string list =
    sortedStems (Path.Combine(catalog, "packs", pack, "agents")) (fun f -> not (isOverlay f))

let private allPackNames (catalog: string) =
    let dir = Path.Combine(catalog, "packs")
    if Directory.Exists(dir) then
        Directory.GetDirectories(dir) |> Array.map Path.GetFileName |> Array.sort |> Array.toList
    else
        []

/// `roles:` from the YAML frontmatter (text between the first two `---` lines).
/// Returns Ok None when there is no `roles` key; Error on unparsable frontmatter.
let readFrontmatterRoles (path: string) : Result<string list option, string> =
    try
        let lines = File.ReadAllLines(path)
        let start = lines |> Array.tryFindIndex (fun l -> l.Trim() = "---")
        match start with
        | Some s when lines[0 .. s] |> Array.forall (fun l -> l.Trim() = "" || l.Trim() = "---") ->
            match lines |> Array.skip (s + 1) |> Array.tryFindIndex (fun l -> l.Trim() = "---") with
            | None -> Error "frontmatter is not closed with ---"
            | Some len ->
                let text = String.Join("\n", lines[s + 1 .. s + len])
                let stream = YamlStream()
                use reader = new StringReader(text)
                stream.Load(reader)
                if stream.Documents.Count = 0 then
                    Ok None
                else
                    match stream.Documents[0].RootNode with
                    | :? YamlMappingNode as m ->
                        match tryNode m "roles" with
                        | None -> Ok None
                        | Some(:? YamlSequenceNode as seq) ->
                            seq.Children
                            |> Seq.choose (fun n -> match n with :? YamlScalarNode as sc -> sc.Value |> Option.ofObj | _ -> None)
                            |> Seq.map (fun r -> r.Trim())
                            |> Seq.filter (fun r -> r <> "")
                            |> Seq.toList
                            |> Some
                            |> Ok
                        | Some(:? YamlScalarNode as sc) when String.IsNullOrWhiteSpace(sc.Value) -> Ok(Some [])
                        | Some _ -> Error "roles must be a list"
                    | _ -> Error "frontmatter is not a mapping"
        | _ -> Error "no YAML frontmatter"
    with ex ->
        Error ex.Message

let private agentPath (name: string) = $".agents/agents/{name}.md"

/// Collect agent definitions across the three layers.
/// `enabled`: when Some, core agents not in the set are skipped (the recommendation's agent list).
/// `disabled`: manifest `agents_disable`, removed from every layer before resolution.
let discoverAgents
    (catalog: string)
    (packs: string list)
    (project: string option)
    (enabled: string list option)
    (disabled: string list)
    : Agent list * string list =
    let errors = ResizeArray<string>()
    let off = Collections.Generic.HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase)
    let on = enabled |> Option.map (fun e -> Collections.Generic.HashSet<string>(e, StringComparer.OrdinalIgnoreCase))
    let load (layer: Layer) (dir: string) (names: string list) =
        names
        |> List.filter (fun n -> not (off.Contains(n)))
        |> List.choose (fun n ->
            let src = Path.Combine(dir, n + ".md")
            match readFrontmatterRoles src with
            | Ok None when layer = Project ->
                // R9: a project (user) agent without `roles:` serves no role; one WARN (`roles_default:`), never a FAIL
                // (an upgrade from a tool that did not need the key must not make update exit 1). Catalog agents FAIL.
                errors.Add(
                    $"roles_default: agent '{n}' (project) has no roles key in its frontmatter, so it is treated as roles: [] and serves no role; fix: add `roles: [<role>, ...]` (vocabulary: {csv vocabulary}) to the frontmatter of .agents/agents/{n}.md"
                )
                Some { Name = n; Layer = layer; SourcePath = src; Path = agentPath n; Roles = Some [] }
            | Ok roles ->
                if roles.IsNone then
                    errors.Add($"roles_missing: agent '{n}' ({layerName layer}) has no roles key in its frontmatter")
                Some { Name = n; Layer = layer; SourcePath = src; Path = agentPath n; Roles = roles }
            | Error e ->
                errors.Add($"roles_missing: agent '{n}' ({layerName layer}): {e}")
                Some { Name = n; Layer = layer; SourcePath = src; Path = agentPath n; Roles = None })
    let coreNames = coreAgentNames catalog
    let core =
        coreNames
        |> List.filter (fun n -> match on with Some s -> s.Contains(n) | None -> true)
        |> load Core (Path.Combine(catalog, "core", "agents"))
    let pack =
        packs
        |> List.distinct
        |> List.sort
        |> List.collect (fun p -> load (Pack p) (Path.Combine(catalog, "packs", p, "agents")) (packAgentNames catalog p))
    let catalogNames =
        Collections.Generic.HashSet<string>(
            coreNames @ (allPackNames catalog |> List.collect (packAgentNames catalog)),
            StringComparer.OrdinalIgnoreCase
        )
    let projectAgents =
        match project with
        | Some root ->
            let dir = Path.Combine(root, ".agents", "agents")
            sortedStems dir (fun f -> not (isOverlay f))
            |> List.filter (fun n -> not (catalogNames.Contains(n)))
            |> load Project dir
        | None -> []
    core @ pack @ projectAgents, errors |> Seq.toList

/// The agent that alone fulfils the `owner` role (spec 017 FR-023).
let ownerRole = "owner"
let ownerAgent = "feature-owner"

/// FR-023: no agent other than `feature-owner` declares `owner`, and `feature-owner` declares no other role.
/// Error prefix `owner_role:` (verify files it under the generic registry check).
let ownerExclusivityErrors (agents: Agent list) : string list =
    [ for a in agents do
        let roles = defaultArg a.Roles []
        if a.Name <> ownerAgent && List.contains ownerRole roles then
            yield $"owner_role: agent '{a.Name}' ({layerName a.Layer}) declares 'owner'; only '{ownerAgent}' may fulfil the owner role (spec 017 FR-023)"
        if a.Name = ownerAgent then
            for r in roles |> List.filter (fun r -> r <> ownerRole) do
                yield $"owner_role: agent '{ownerAgent}' ({layerName a.Layer}) declares '{r}'; it may declare only 'owner' (spec 017 FR-023)" ]

/// Resolve role → agent (project > pack > core). Lanes supply the step roles checked for coverage.
let resolve (agents: Agent list) (lanes: Lane list) : Resolution =
    let errors = ResizeArray<string>()
    for a in agents do
        for r in defaultArg a.Roles [] do
            if not (List.contains r vocabulary) then
                errors.Add($"unknown_role: agent '{a.Name}' ({layerName a.Layer}) declares '{r}' (vocabulary: {csv vocabulary})")
    errors.AddRange(ownerExclusivityErrors agents)
    let roles =
        vocabulary
        |> List.choose (fun role ->
            let candidates = agents |> List.filter (fun a -> List.contains role (defaultArg a.Roles []))
            if candidates.IsEmpty then
                None
            else
                let top = candidates |> List.map (fun a -> layerRank a.Layer) |> List.max
                match candidates |> List.filter (fun a -> layerRank a.Layer = top) with
                | [ winner ] -> Some(role, winner)
                | tied ->
                    let names = tied |> List.map (fun a -> a.Name) |> List.sort
                    errors.Add($"tie: role '{role}' is declared by {csv names} in layer {layerName tied.Head.Layer}")
                    None)
    let resolved = roles |> List.map fst |> Set.ofList
    for lane in lanes do
        // registries.md: a `delivers_code: false` lane MUST NOT contain an implement-role step.
        if not lane.DeliversCode then
            for s in lane.StepRoles |> List.filter (fun s -> s.Role = "implement") do
                errors.Add($"lane: lane '{lane.Lane}' has delivers_code: false but step '{s.StepId}' uses role 'implement'")
        // E18: and a `delivers_code: true` lane MUST contain at least one implement-role step.
        elif not (lane.StepRoles |> List.exists (fun s -> s.Role = "implement")) then
            errors.Add($"lane: lane '{lane.Lane}' has delivers_code: true but no step uses role 'implement'")
        for s in lane.StepRoles do
            if not (List.contains s.Role vocabulary) then
                errors.Add($"unknown_role: lane '{lane.Lane}' step '{s.StepId}' uses '{s.Role}' (vocabulary: {csv vocabulary})")
            elif not (resolved.Contains(s.Role)) then
                let tied = agents |> List.exists (fun a -> List.contains s.Role (defaultArg a.Roles []))
                let why = if tied then "its agents tie (see tie:)" else "no enabled agent fulfils it"
                errors.Add($"uncovered: lane '{lane.Lane}' step '{s.StepId}' needs role '{s.Role}' and {why}")
    { Roles = roles; Agents = agents; Errors = errors |> Seq.toList }

// ---------------------------------------------------------------------------
// .agents/registry.json
// ---------------------------------------------------------------------------

let private catalogVersion (catalog: string) =
    let p = Path.Combine(catalog, "VERSION")
    if File.Exists(p) then File.ReadAllText(p).Trim() else "unknown"

/// `speckit_verified {min,max}` from `speckit-tools/packages.yml` when declared (T014), else None.
let speckitVerified (catalog: string) : (string * string) option =
    let p = Path.Combine(catalog, "speckit-tools", "packages.yml")
    if not (File.Exists(p)) then
        None
    else
        match loadYamlRoot p with
        | Ok root ->
            tryMapping root "speckit_verified"
            |> Option.bind (fun m ->
                match tryScalar m "min", tryScalar m "max" with
                | Some lo, Some hi -> Some(lo, hi)
                | _ -> None)
        | Error _ -> None

let laneToJson (l: Lane) : JsonObject =
    let o = JsonObject()
    o["lane"] <- JsonValue.Create(l.Lane)
    o["workflow"] <- JsonValue.Create(l.Workflow)
    o["layer"] <- JsonValue.Create(layerName l.Layer)
    match l.Layer with
    | Pack p -> o["pack"] <- JsonValue.Create(p)
    | _ -> ()
    o["path"] <- JsonValue.Create(l.Path)
    o["cost_rank"] <- JsonValue.Create(l.CostRank)
    o["order"] <- JsonValue.Create(l.Order)
    o["delivers_code"] <- JsonValue.Create(l.DeliversCode)
    o["feature_owner"] <- JsonValue.Create(l.FeatureOwner)
    o["self_start"] <- JsonValue.Create(l.SelfStart)
    o["when"] <- JsonValue.Create(l.When)
    o["risks_if_wrong"] <- JsonValue.Create(l.RisksIfWrong)
    o

// ---------------------------------------------------------------------------
// Role tiers and run limits (`<catalog>/core/roles.yml`, decisions Q-B1, Q-B4, Q-B10)
// ---------------------------------------------------------------------------

/// Tier names as written in `roles.yml` and the manifest (the typed form is `Escalation.Tier`).
let tierNames = [ "simple"; "strong" ]

type RoleLimits =
    { /// role → tier name, vocabulary order, defaults before any manifest override.
      Tiers: (string * string) list
      EscalateAfter: int
      StrongAttempts: int
      StaleAfterMin: int }

let rolesPath (catalog: string) = Path.Combine(catalog, "core", "roles.yml")

/// Load `core/roles.yml`. Catalog files reach the tool as content next to the binary (like
/// `core/footprint.yml`), so this reads `<catalog>/core/roles.yml`. Error names the file and the field.
let loadLimits (catalog: string) : Result<RoleLimits, string> =
    let path = rolesPath catalog
    if not (File.Exists(path)) then
        Error $"core/roles.yml not found in catalog {catalog}"
    else
        match loadYamlRoot path with
        | Error e -> Error $"core/roles.yml does not parse: {e}"
        | Ok root ->
            let positive (key: string) =
                tryScalar root key
                |> Option.bind (fun s -> match Int32.TryParse(s) with | true, n when n >= 1 -> Some n | _ -> None)
            let tiers = tryMapping root "tiers"
            let problems =
                [ if tiers.IsNone then yield "missing field 'tiers'"
                  else
                      for role in vocabulary do
                          match tryScalar tiers.Value role with
                          | Some t when List.contains t tierNames -> ()
                          | Some t -> yield $"tiers.{role} is '{t}' (expected {csv tierNames})"
                          | None -> yield $"tiers.{role} is missing"
                  for key in [ "escalate_after"; "strong_attempts"; "stale_after_min" ] do
                      if (positive key).IsNone then yield $"missing or non-positive field '{key}'" ]
            match problems with
            | [] ->
                Ok
                    { Tiers = vocabulary |> List.map (fun r -> r, (tryScalar tiers.Value r).Value)
                      EscalateAfter = (positive "escalate_after").Value
                      StrongAttempts = (positive "strong_attempts").Value
                      StaleAfterMin = (positive "stale_after_min").Value }
            | _ -> Error("core/roles.yml: " + String.Join("; ", problems))

/// Apply the manifest override `orchestration.tiers.{role}` (simple | strong) over the catalog tiers.
/// Unknown roles and invalid values are returned as `tier:` errors and ignored.
let applyTierOverrides (target: string) (limits: RoleLimits) : RoleLimits * string list =
    match Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json")) with
    | Some manifest ->
        match manifest["orchestration"] with
        | :? JsonObject as orch ->
            match orch["tiers"] with
            | :? JsonObject as over ->
                let errors = ResizeArray<string>()
                let value (n: JsonNode | null) =
                    match n with
                    | :? JsonValue as v ->
                        match v.TryGetValue<string>() with
                        | true, s -> Option.ofObj s
                        | _ -> None
                    | _ -> None
                let tiers =
                    limits.Tiers
                    |> List.map (fun (role, tier) ->
                        match over[role] with
                        | null -> role, tier
                        | n ->
                            match value n with
                            | Some t when List.contains t tierNames -> role, t
                            | _ ->
                                errors.Add($"tier: manifest orchestration.tiers.{role} must be one of {csv tierNames}")
                                role, tier)
                for KeyValue(role, _) in over |> Seq.toList do
                    if not (List.contains role vocabulary) then
                        errors.Add($"tier: manifest orchestration.tiers.{role} is not a role (vocabulary: {csv vocabulary})")
                { limits with Tiers = tiers }, errors |> Seq.toList
            | _ -> limits, []
        | _ -> limits, []
    | None -> limits, []

/// Problems of the manifest's `orchestration.run_in` (spec 023 FR-005).
let runInErrors (target: string) : string list =
    HostAdapters.runInProblems (Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json"))) vocabulary |> List.map (fun e -> "run_in: " + e)

type RegistryBuild =
    { Discovery: Discovery
      Resolution: Resolution
      /// Every discovered agent (core, enabled packs, project) with whether it took part in resolution.
      AllAgents: (Agent * bool) list
      /// Catalog limits with the manifest tier overrides applied; None when `core/roles.yml` is unusable.
      Limits: RoleLimits option
      /// Skills and modules of the catalog, enabled packs and `.agents/custom/skills.yml` (SkillMeta, T063).
      Skills: SkillMeta.SkillEntry list
      Errors: string list }

/// Discover lanes and agents and resolve roles for a target, without writing anything.
let build
    (catalog: string)
    (target: string)
    (packs: string list)
    (enabledAgents: string list option)
    (disabledAgents: string list)
    : RegistryBuild =
    let discovery = discover catalog packs (Some target)
    let agents, agentErrors = discoverAgents catalog packs (Some target) enabledAgents disabledAgents
    let resolution = resolve agents discovery.Lanes
    let limits, limitErrors =
        match loadLimits catalog with
        | Ok l ->
            let l2, errs = applyTierOverrides target l
            Some l2, errs
        | Error e -> None, [ $"roles_yml: {e}" ]
    let skills, skillErrors = SkillMeta.load catalog (Some target) packs vocabulary
    let errors =
        discovery.Errors @ agentErrors @ resolution.Errors @ limitErrors @ runInErrors target @ skillErrors
        |> List.distinct
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
    // Same scan without the enabled/disabled filters: agents[] lists disabled ones too (enabled: false).
    // Their frontmatter problems are not errors; only agents that take part in resolution are checked.
    let everyAgent, _ = discoverAgents catalog packs (Some target) None []
    let isEnabled (a: Agent) =
        agents |> List.exists (fun e -> e.Name = a.Name && layerRank e.Layer = layerRank a.Layer)
    { Discovery = discovery
      Resolution = resolution
      AllAgents = everyAgent |> List.map (fun a -> a, isEnabled a)
      Limits = limits
      Skills = skills
      Errors = errors }

/// Registry document. Lanes by (order, id), roles in vocabulary order, errors sorted.
let toJson (catalog: string) (b: RegistryBuild) : JsonObject =
    let root = JsonObject()
    root["generated_by"] <- JsonValue.Create($"reins {PipelineHome.packageVersion ()}")
    root["catalog_version"] <- JsonValue.Create(catalogVersion catalog)
    root["generated_at"] <- JsonValue.Create(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
    match speckitVerified catalog with
    | Some(lo, hi) ->
        let o = JsonObject()
        o["min"] <- JsonValue.Create(lo)
        o["max"] <- JsonValue.Create(hi)
        root["speckit_verified"] <- o
    | None -> root["speckit_verified"] <- null
    let lanes = JsonArray()
    for l in b.Discovery.Lanes do lanes.Add(laneToJson l)
    root["lanes"] <- lanes
    let roles = JsonObject()
    for (role, a) in b.Resolution.Roles do
        let o = JsonObject()
        o["agent"] <- JsonValue.Create(a.Name)
        o["layer"] <- JsonValue.Create(layerName a.Layer)
        match a.Layer with
        | Pack p -> o["pack"] <- JsonValue.Create(p)
        | _ -> ()
        o["path"] <- JsonValue.Create(a.Path)
        match b.Limits |> Option.bind (fun l -> l.Tiers |> List.tryFind (fun (r, _) -> r = role)) with
        | Some(_, tier) -> o["tier"] <- JsonValue.Create(tier)
        | None -> ()
        roles[role] <- o
    root["roles"] <- roles
    let agentsArr = JsonArray()
    for (a, enabled) in b.AllAgents do
        let o = JsonObject()
        o["name"] <- JsonValue.Create(a.Name)
        o["layer"] <- JsonValue.Create(layerName a.Layer)
        match a.Layer with
        | Pack p -> o["pack"] <- JsonValue.Create(p)
        | _ -> ()
        match a.Roles with
        | Some rs ->
            let arr = JsonArray()
            for r in rs do arr.Add(JsonValue.Create(r))
            o["roles"] <- arr
        | None -> o["roles"] <- null
        o["enabled"] <- JsonValue.Create(enabled)
        o["path"] <- JsonValue.Create(a.Path)
        agentsArr.Add(o)
    root["agents"] <- agentsArr
    let relPath (e: SkillMeta.SkillEntry) =
        let full = e.SourceDir.Replace('\\', '/')
        let cat = (catalog.Replace('\\', '/')).TrimEnd('/') + "/"
        if full.StartsWith(cat, StringComparison.OrdinalIgnoreCase) then full.Substring(cat.Length)
        else
            let i = full.IndexOf("/.agents/", StringComparison.Ordinal)
            if i >= 0 then full.Substring(i + 1) else full
    let strings (xs: string list) =
        let arr = JsonArray()
        for x in xs do arr.Add(JsonValue.Create(x))
        arr
    let byName (a: SkillMeta.SkillEntry) (b: SkillMeta.SkillEntry) =
        match String.CompareOrdinal(a.Name, b.Name) with
        | 0 -> String.CompareOrdinal(a.Layer, b.Layer)
        | c -> c
    let skillsArr = JsonArray()
    for e in b.Skills |> List.filter (fun e -> not (SkillMeta.isModule e)) |> List.sortWith byName do
        let o = JsonObject()
        o["name"] <- JsonValue.Create(e.Name)
        o["layer"] <- JsonValue.Create(e.Layer)
        o["class"] <- (if e.Support then JsonValue.Create("support") else JsonValue.Create(e.Class))
        match e.Roles with
        | SkillMeta.AllRoles -> o["roles"] <- JsonValue.Create("*")
        | SkillMeta.RoleList rs -> o["roles"] <- strings rs
        o["path"] <- JsonValue.Create(relPath e)
        skillsArr.Add(o)
    root["skills"] <- skillsArr
    let modulesArr = JsonArray()
    for e in b.Skills |> List.filter SkillMeta.isModule |> List.sortWith byName do
        let o = JsonObject()
        o["name"] <- JsonValue.Create(e.Name)
        o["description"] <- JsonValue.Create(e.Description)
        o["applies_to"] <- strings e.AppliesTo
        o["layer"] <- JsonValue.Create(e.Layer)
        o["path"] <- JsonValue.Create(relPath e)
        modulesArr.Add(o)
    root["modules"] <- modulesArr
    let errs = JsonArray()
    for e in b.Errors do errs.Add(JsonValue.Create(e))
    root["errors"] <- errs
    // Run limits from core/roles.yml (decisions Q-B1, Q-B2, Q-B10); appended after the existing fields.
    match b.Limits with
    | Some l ->
        let o = JsonObject()
        o["escalate_after"] <- JsonValue.Create(l.EscalateAfter)
        o["strong_attempts"] <- JsonValue.Create(l.StrongAttempts)
        o["stale_after_min"] <- JsonValue.Create(l.StaleAfterMin)
        root["orchestration"] <- o
    | None -> ()
    root

let private withoutTimestamp (node: JsonObject) =
    let c = node.DeepClone().AsObject()
    c.Remove("generated_at") |> ignore
    c.ToJsonString()

/// Write `.agents/registry.json`. The file is left untouched when only `generated_at` would change,
/// so repeated applies are diff-stable. Returns the build (errors included) for the caller to report.
let writeRegistry
    (catalog: string)
    (target: string)
    (packs: string list)
    (enabledAgents: string list option)
    (disabledAgents: string list)
    : RegistryBuild =
    let b = build catalog target packs enabledAgents disabledAgents
    let doc = toJson catalog b
    let path = registryPath target
    let unchanged =
        match Settings.tryParseObject path with
        | Some existing -> withoutTimestamp existing = withoutTimestamp doc
        | None -> false
    if not unchanged then
        ensureDir (Path.Combine(target, ".agents"))
        PathSafety.SafeFile.WriteAllText(path, doc.ToJsonString(jsonOptions) + Environment.NewLine)
    b
