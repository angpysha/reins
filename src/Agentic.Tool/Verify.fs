module Agentic.Tool.Verify

// `reins verify` checks that need YAML parsing (spec 014 increment A, contracts/registries.md
// "Verify checks"). They run before `verify-pipeline.ps1`; the script keeps the structural checks.
//
// Severity in increment A (contract table):
//   FAIL  V1 V2 V3 V4 V5 V14, V15 caps (kernel, agent definitions), tool *data* (a tool that can be
//         required without a build for a supported OS; tools.yml errors), mandatory rule without an
//         enforcement point (FR-065) or with no `enforcement` value (SC-021), V7 (literal lane-id lists;
//         `literalLaneListSeverity`, Fail since D), V12 (generated lane docs drift; skipped without the doc),
//         V9 on lanes composed with pack and project overlays (T098).
//   WARN  V6 (Spec Kit outside speckit_verified),
//         tool *status* on this machine (not_installed, probe_failed, …): `verify` reports, `tools check`
//         exits 1. Neither blocks apply/update in A.
// A catalog that predates 014 (no footprint.yml / tools.yml / enforcement.yml) gets WARN "skipped".

open System
open System.IO
open System.Security.Cryptography
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.PipelineHome
open Agentic.Tool.Lanes

type Severity =
    | Pass
    | Warn
    | Fail

type Finding =
    { Check: string
      Severity: Severity
      Message: string }

/// V7 severity: Fail since increment D (T096), which removed the literal lists from coordinator.md and
/// sdlc-orchestrator; lane ids are read from `.agents/registry.json`.
let literalLaneListSeverity = Fail

/// Checks this verify implements; `verify:<id>` enforcement points must name one of them.
let implementedChecks =
    [ "V1"; "V2"; "V3"; "V4"; "V5"; "V6"; "V7"; "V8"; "V9"; "V10"; "V11"; "V12"; "V14"; "V15"; "V16"; "V17"; "V18"; "FR022"; "tier"; "tools"; "hosts"; "secrets"; "coverage"; "repos"; "speckit-presets"; "plugin"; "lane-only" ]

let private finding check severity message =
    { Check = check; Severity = severity; Message = message }

/// Map a registry error (stable prefix from Lanes.fs / Roles.fs) to its check id.
let classify (error: string) : string =
    if error.StartsWith("lane_dup:") then "V2"
    elif error.StartsWith("lane:") then (if error.Contains("budgets") then "V14" else "V1")
    elif error.StartsWith("roles_default:") then "V3warn"
    elif error.StartsWith("roles_missing:") || error.StartsWith("unknown_role:") then "V3"
    elif error.StartsWith("tie:") then "V4"
    elif error.StartsWith("uncovered:") then "V5"
    elif error.StartsWith("module:") then (if error.Contains("declared user_command") then "V16" else "V10")
    elif error.StartsWith("skill_class:") || error.StartsWith("skill_roles:") || error.StartsWith("skill_dup:") then "V16"
    elif error.StartsWith("tier:") || error.StartsWith("roles_yml:") then "tier"
    elif error.StartsWith("run_in:") then "hosts"
    else "registry"

let private manifestStrings (target: string) (key: string) : string list =
    match Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json")) with
    | Some node ->
        match node[key] with
        | :? Text.Json.Nodes.JsonArray as arr ->
            arr
            |> Seq.choose (fun x ->
                match x with
                | :? Text.Json.Nodes.JsonValue as v ->
                    match v.TryGetValue<string>() with
                    | true, s ->
                        match s with
                        | null -> None
                        | s when String.IsNullOrWhiteSpace(s) -> None
                        | s -> Some s
                    | _ -> None
                | _ -> None)
            |> Seq.toList
        | _ -> []
    | None -> []

/// Enabled agents as apply computes them: manifest `agents` (written by apply) + `agents_extra`,
/// minus `agents_disable`. None (= every core agent) when the manifest lists none.
let enabledAgents (target: string) : string list option * string list =
    let disabled = manifestStrings target "agents_disable"
    match manifestStrings target "agents" @ manifestStrings target "agents_extra" |> List.distinct with
    | [] -> None, disabled
    | xs -> Some(xs |> List.filter (fun a -> not (List.exists (fun d -> String.Equals(d, a, StringComparison.OrdinalIgnoreCase)) disabled))), disabled

// ---------------------------------------------------------------------------
// V7: literal lane-id lists in installed scripts, agents and skills
// ---------------------------------------------------------------------------

let private textExtensions = set [ ".md"; ".mdc"; ".ps1"; ".psm1"; ".sh"; ".yml"; ".yaml"; ".json"; ".txt"; ".toml" ]

/// Lines holding a lane-id list: >= 3 distinct lane ids as whole words (or all of them when fewer
/// lanes exist), or >= 2 distinct workflow ids. Single mentions ("the full lane") are not lists.
/// `roots` are absolute; hit paths are relative to `target`.
let literalListHitsIn (target: string) (roots: string list) (lanes: Lane list) : (string * int * string) list =
    if lanes.Length < 2 then
        []
    else
        let word (id: string) = Regex($@"(?<![A-Za-z0-9_\-]){Regex.Escape(id)}(?![A-Za-z0-9_\-])", RegexOptions.Compiled)
        let laneRx = lanes |> List.map (fun l -> word l.Lane)
        let wfRx = lanes |> List.map (fun l -> word l.Workflow) |> List.distinct
        let threshold = min 3 lanes.Length
        // Copies placed per agent (increment C) have the same bytes as their source: count a content once.
        let seen = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        [ for root in roots do
              if Directory.Exists(root) then
                  for file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) |> Seq.sort do
                      let fresh =
                          try seen.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes file))) with _ -> true
                      if fresh && textExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()) then
                          let lines = try File.ReadAllLines(file) with _ -> [||]
                          for i in 0 .. lines.Length - 1 do
                              let line = lines[i]
                              let laneCount = laneRx |> List.filter (fun r -> r.IsMatch(line)) |> List.length
                              let wfCount = wfRx |> List.filter (fun r -> r.IsMatch(line)) |> List.length
                              if laneCount >= threshold || wfCount >= 2 then
                                  yield Path.GetRelativePath(target, file).Replace('\\', '/'), i + 1, line.Trim() ]

/// V7 over the installed `.agents/scripts`, `.agents/agents` and `.agents/skills`.
let literalListHits (target: string) (lanes: Lane list) : (string * int * string) list =
    literalListHitsIn target ([ "scripts"; "agents"; "skills" ] |> List.map (fun d -> Path.Combine(target, ".agents", d))) lanes

// ---------------------------------------------------------------------------
// FR-065: mandatory rules and enforcement points
// ---------------------------------------------------------------------------

/// Parse YAML text to its root mapping (same result shape as `loadYamlRoot`, which reads a file).
let parseYamlText (text: string) : Result<YamlMappingNode, string> =
    try
        use reader = new StringReader(text)
        let stream = YamlStream()
        stream.Load(reader)
        if stream.Documents.Count = 0 then
            Error "empty document"
        else
            match stream.Documents[0].RootNode with
            | :? YamlMappingNode as m -> Ok m
            | _ -> Error "root is not a mapping"
    with ex ->
        Error ex.Message

type Rule =
    { Id: string
      Text: string
      EnforcedBy: string list
      /// SC-021: `full` (a tool or hook refuses or fails), `partial` (in part; `Gap` says what is not covered),
      /// `instruction` (text only). None when the rule declares no value (a FAIL).
      Enforcement: string option
      Gap: string option }

/// Allowed `enforcement:` values, strongest first.
let enforcementValues = [ "full"; "partial"; "instruction" ]

/// Parse `core/enforcement.yml` text.
let parseRules (text: string) : Result<Rule list, string> =
    match parseYamlText text with
    | Error e -> Error $"core/enforcement.yml does not parse: {e}"
    | Ok root ->
        match trySequence root "rules" with
        | None -> Error "core/enforcement.yml: missing 'rules' list"
        | Some seq ->
            seq.Children
            |> Seq.choose (fun n ->
                match n with
                | :? YamlDotNet.RepresentationModel.YamlMappingNode as m ->
                    let points =
                        trySequence m "enforced_by"
                        |> Option.map (fun s -> s.Children |> Seq.map scalarText |> Seq.filter (fun x -> x.Trim() <> "") |> Seq.toList)
                        |> Option.defaultValue []
                    let nonBlank (key: string) = tryScalar m key |> Option.map (fun s -> s.Trim()) |> Option.filter (fun s -> s <> "")
                    Some
                        { Id = defaultArg (tryScalar m "id") "(no id)"
                          Text = defaultArg (tryScalar m "rule") ""
                          EnforcedBy = points
                          Enforcement = nonBlank "enforcement"
                          Gap = nonBlank "gap" }
                | _ -> None)
            |> Seq.toList
            |> Ok

let loadRules (catalog: string) : Result<Rule list, string> option =
    let path = Path.Combine(catalog, "core", "enforcement.yml")
    if not (File.Exists(path)) then None else Some(parseRules (File.ReadAllText path))

let ruleFindings (rules: Rule list) : Finding list =
    [ for r in rules do
          match r.Enforcement with
          | None -> yield finding "FR065" Fail $"mandatory rule '{r.Id}' has no enforcement value (one of {csv enforcementValues}; SC-021)"
          | Some v when not (List.contains v enforcementValues) ->
              yield finding "FR065" Fail $"mandatory rule '{r.Id}': enforcement '{v}' is not one of {csv enforcementValues}"
          | Some "partial" when r.Gap.IsNone ->
              yield finding "FR065" Fail $"mandatory rule '{r.Id}' is enforcement: partial but has no gap: line saying what is not covered"
          | _ -> ()
          match r.EnforcedBy with
          | [] when r.Enforcement <> Some "instruction" ->
              yield finding "FR065" Fail $"mandatory rule '{r.Id}' has no enforcement point ({r.Text})"
          | points ->
              // `verify:V9 (overlay steps)`: the check id is the first word after `verify:`.
              let checkId (p: string) = p.Substring(7).Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.tryHead |> Option.defaultValue ""
              let unknown =
                  points
                  |> List.filter (fun p -> p.StartsWith("verify:") && not (List.contains (checkId p) implementedChecks))
              for p in unknown do
                  yield finding "FR065" Fail $"mandatory rule '{r.Id}': enforcement point '{p}' is not a check verify implements ({csv implementedChecks})" ]

/// FR-065 listing: one line per rule with its id, enforcement value and enforcement points (what `verify` prints).
let enforcementRows (rules: Rule list) : string list =
    [ for r in rules ->
        sprintf "            %-30s %-11s %s" r.Id (defaultArg r.Enforcement "(none)") (if r.EnforcedBy.IsEmpty then "(none)" else csv r.EnforcedBy) ]

/// SC-021 summary lines: one count per enforcement value, then every rule that is not `full` with its gap.
let enforcementSummary (rules: Rule list) : string list =
    let valueOf (r: Rule) = defaultArg r.Enforcement "(none)"
    let counts =
        (enforcementValues @ [ "(none)" ])
        |> List.map (fun v -> v, rules |> List.filter (fun r -> valueOf r = v) |> List.length)
        |> List.filter (fun (v, n) -> n > 0 || List.contains v enforcementValues)
    [ yield "  enforcement   rules"
      for (v, n) in counts do
          yield sprintf "  %-13s %d" v n
      let notFull = rules |> List.filter (fun r -> r.Enforcement <> Some "full")
      if not notFull.IsEmpty then
          yield "  not full:"
          for r in notFull do
              let gap =
                  match r.Enforcement, r.Gap with
                  | _, Some g -> g
                  | Some "instruction", None -> "text only; no tool or hook checks it"
                  | _ -> "(no gap given)"
              yield sprintf "    %-30s %-11s %s" r.Id (valueOf r) gap ]

// ---------------------------------------------------------------------------
// V9: step ids and control-flow bodies (registries.md "Rules", FR-039)
// ---------------------------------------------------------------------------

/// Step ids: no `_` and no `:`, so the run-key mapping (`:` to `__`) is injective.
let stepIdPattern = Regex("^[a-z0-9][a-z0-9-]*$", RegexOptions.Compiled)

let private loopTypes = set [ "do-while"; "while"; "fan-out" ]
let private controlFlowTypes = loopTypes |> Set.add "if" |> Set.add "switch"

let private mappingsOf (s: YamlSequenceNode) : YamlMappingNode list =
    [ for n in s.Children do
          match n with
          | :? YamlMappingNode as m -> yield m
          | _ -> () ]

/// The steps a control-flow step holds: `then`, `else`, `steps` (loops) and the fan-out template `step`.
let private bodiesOf (m: YamlMappingNode) : YamlMappingNode list =
    [ for (_, body) in LaneOverlays.nestedLists m do
          yield! body
      match tryMapping m "step" with
      | Some t -> yield t
      | None -> () ]

let private topSteps (root: YamlMappingNode) : YamlMappingNode list =
    match trySequence root "steps" with
    | Some s -> mappingsOf s
    | None -> []

/// True when any step at any depth of the workflow is `type: agent`.
let usesAgentStep (root: YamlMappingNode) : bool =
    let rec any (steps: YamlMappingNode list) =
        steps |> List.exists (fun m -> tryScalar m "type" = Some "agent" || any (bodiesOf m))
    any (topSteps root)

/// V9 problems of one workflow document: a step id outside the grammar (any depth), and a body step that
/// is not repeat-safe. A body (`if`, `do-while`, `while`, `fan-out`) may hold `agent`, nested control flow
/// and, outside loops and fan-out, `gate`; `shell`, `command` and any other type fail.
let v9Problems (root: YamlMappingNode) : string list =
    let problems = ResizeArray<string>()
    let rec walk (steps: YamlMappingNode list) (parent: string option) (inLoop: bool) =
        for m in steps do
            let id = tryScalar m "id"
            let kind = defaultArg (tryScalar m "type") ""
            let name = defaultArg id "(no id)"
            match id with
            | Some i when not (stepIdPattern.IsMatch(i)) ->
                problems.Add($"step id '{i}' must match ^[a-z0-9][a-z0-9-]*$ (no '_' and no ':')")
            | _ -> ()
            match parent with
            | Some p ->
                let allowed = kind = "agent" || controlFlowTypes.Contains(kind) || (kind = "gate" && not inLoop)
                if not allowed then
                    let shown = if kind = "" then "no type" else "type " + kind
                    problems.Add(
                        $"step '{name}' ({shown}) in the body of '{p}' is not repeat-safe: a body holds only agent, nested control flow and, outside loops and fan-out, gate"
                    )
            | None -> ()
            if controlFlowTypes.Contains(kind) then
                walk (bodiesOf m) (Some name) (inLoop || loopTypes.Contains(kind))
    walk (topSteps root) None false
    problems |> Seq.toList

/// Every step at every depth (nested lists and the fan-out template): (id, type, role).
let rec private stepsIn (steps: YamlMappingNode list) : (string * string * string option) list =
    [ for m in steps do
          yield defaultArg (tryScalar m "id") "(no id)", defaultArg (tryScalar m "type") "", tryScalar m "role"
          yield! stepsIn (bodiesOf m) ]

let private allStepsOf (root: YamlMappingNode) = stepsIn (topSteps root)

/// Every step node at every depth (nested lists and the fan-out template).
let rec private nodesIn (steps: YamlMappingNode list) : YamlMappingNode list =
    [ for m in steps do
          yield m
          yield! nodesIn (bodiesOf m) ]

/// The Spec Kit command that writes code (R7: it is implement work whatever role a step names).
let implementCommand = "speckit.implement"

let private idOf (m: YamlMappingNode) = defaultArg (tryScalar m "id") "(no id)"
let private kindOf (m: YamlMappingNode) = defaultArg (tryScalar m "type") ""
let private shownKind (k: string) = if k = "" then "no type" else "type " + k
let private isImplementStep (m: YamlMappingNode) = tryScalar m "role" = Some "implement" || tryScalar m "command" = Some implementCommand
let private isInfraStep (m: YamlMappingNode) = tryScalar m "role" = Some "infra"

/// Gate options as the engine reads them (default `[approve, reject]`); None when not a non-empty list of strings.
let private gateOptions (m: YamlMappingNode) : string list option =
    match tryNode m "options" with
    | None -> Some [ "approve"; "reject" ]
    | Some(:? YamlSequenceNode as s) ->
        let xs =
            s.Children
            |> Seq.map (fun n ->
                match n with
                | :? YamlScalarNode as sc ->
                    match LaneOverlays.scalarKind sc with
                    | LaneOverlays.YStr v -> Some v
                    | _ -> None
                | _ -> None)
            |> Seq.toList
        if xs.IsEmpty || xs |> List.exists Option.isNone then None else Some(xs |> List.choose id)
    | Some _ -> None

let private onRejectOf (m: YamlMappingNode) = defaultArg (tryScalar m "on_reject") "abort"

/// The engine's gate validation (`steps/gate`): options a non-empty list of strings, on_reject abort|skip|retry, and
/// with abort or retry a `reject` (or `abort`) option. The engine refuses the workflow otherwise; verify says so first.
let private gateEngineProblems (nodes: YamlMappingNode list) : string list =
    [ for m in nodes |> List.filter (fun m -> kindOf m = "gate") do
          let gid = idOf m
          match gateOptions m with
          | None -> yield $"gate '{gid}': options must be a non-empty list of strings (the engine refuses the lane)"
          | Some opts ->
              let r = onRejectOf m
              if not (List.contains r [ "abort"; "skip"; "retry" ]) then
                  yield $"gate '{gid}': on_reject '{r}' must be abort, skip or retry (the engine refuses the lane)"
              elif (r = "abort" || r = "retry") && not (opts |> List.exists (fun o -> o.ToLowerInvariant() = "reject" || o.ToLowerInvariant() = "abort")) then
                  yield $"gate '{gid}': on_reject {r} but its options have no reject or abort choice (the engine refuses the lane)" ]

/// I3: the final gate of a lane: its last top-level `type: gate` step (not inside any if, loop or fan-out).
let finalGateOf (root: YamlMappingNode) : (int * YamlMappingNode) option =
    topSteps root |> List.indexed |> List.filter (fun (_, m) -> kindOf m = "gate") |> List.tryLast

/// Spec 017 FR-008, SC-003 (pure): a review gate is a gate with id `review-code` or a `verdict_file`. It must declare
/// `verdict_file: review` (so `step done` reads the verdict file and refuses without it) and sit at the top level of the
/// lane, where no `if` can skip it.
let reviewGateProblems (root: YamlMappingNode) : string list =
    let top = topSteps root |> List.map idOf |> Set.ofList
    [ for m in nodesIn (topSteps root) |> List.filter (fun m -> kindOf m = "gate") do
          let gid = idOf m
          let vf = tryScalar m "verdict_file"
          // Spec 016 Q-P11: the prior-work gate reads its own file (`prior_work`) and sits inside an `if` on purpose.
          if vf <> Some "prior_work" && (gid = "review-code" || vf.IsSome) then
              if vf <> Some "review" then
                  let shown = defaultArg vf ""
                  yield $"review gate '{gid}' does not read the verdict file: it declares verdict_file '{shown}', not 'review'; a lane cannot pass its review gate without the tool's verdict.json (spec 017 FR-008, SC-003)"
              if not (top.Contains gid) then
                  yield $"review gate '{gid}' is inside an if, loop or fan-out; the review gate is a top-level step so it cannot be skipped" ]

/// The lanes of the catalog that carry the review gate (spec 017, decided 2026-12-16); `spike` and `micro` do not.
let reviewGateLanes = [ "pipeline-short"; "pipeline-fast"; "pipeline-full" ]
let noReviewGateLanes = [ "pipeline-spike"; "pipeline-micro" ]

/// Spec 016 FR-019, Q-P10 (decided 2026-12-17): short, fast and full carry the prior-work check; spike and micro do not.
let priorWorkLanes = [ "pipeline-short"; "pipeline-fast"; "pipeline-full" ]
let noPriorWorkLanes = [ "pipeline-spike"; "pipeline-micro" ]

/// The prior-work gate: a gate with `verdict_file: prior_work`, anywhere in the lane (it sits inside an `if`).
let hasPriorWorkGate (root: YamlMappingNode) : bool =
    nodesIn (topSteps root) |> List.exists (fun m -> kindOf m = "gate" && tryScalar m "verdict_file" = Some "prior_work")

/// I3 (pure, FR-023 "no push before final approval"), the positive lane invariants:
///   - every step with a role is `type: agent`, the role spelled exactly as in the vocabulary; every agent step has a
///     role; `command: speckit.implement` only with role implement (R7); gates pass the engine's validation;
///   - a lane that delivers code has a FINAL GATE (its last top-level gate) whose on_reject is not skip; no implement
///     step (role or command) after it at any depth; no infra step before it at any depth; after it only infra agent
///     steps and shell steps; at least one implement step (`withDelivers`; for a catalog base lane that is V1);
///   - a lane with `delivers_code: false` has neither role implement (`withDelivers`) nor command speckit.implement.
let laneInvariantProblems (withDelivers: bool) (deliversCode: bool) (root: YamlMappingNode) : string list =
    let nodes = nodesIn (topSteps root)
    [ for m in nodes do
          let sid = idOf m
          let kind = kindOf m
          let role = tryScalar m "role"
          // D3 (Q5): a lane that delivers no code has no closeout / push step either.
          if not deliversCode && role = Some "infra" then
              yield $"step '{sid}' uses role 'infra' (closeout, push, PR) but the lane has delivers_code: false; a lane without code has nothing to push"
          match role with
          | Some r when kind <> "agent" -> yield $"step '{sid}' has role '{r}' but {shownKind kind}; a step with a role is type: agent"
          | Some r when not (List.contains r Roles.vocabulary) ->
              yield $"step '{sid}' has role '{r}', which is not a role of the vocabulary ({csv Roles.vocabulary}); a role is spelled exactly as listed"
          | None when kind = "agent" -> yield $"agent step '{sid}' has no role; every agent step names one role (the engine refuses it)"
          | None when kind = "command" ->
              yield $"step '{sid}' is type: command (the legacy step); since D a /speckit.* step is type: agent with a command and a role"
          | _ -> ()
          if tryScalar m "command" = Some implementCommand then
              if not deliversCode then
                  yield $"step '{sid}' runs command {implementCommand} but the lane has delivers_code: false"
              elif role <> Some "implement" then
                  yield $"""step '{sid}' runs command {implementCommand} with role '{defaultArg role ""}'; only a role implement step may run it"""
      yield! gateEngineProblems nodes
      yield! reviewGateProblems root
      if withDelivers then
          let implement = nodes |> List.filter (fun m -> tryScalar m "role" = Some "implement")
          if not deliversCode then
              for m in implement do
                  yield $"step '{idOf m}' uses role 'implement' but the lane has delivers_code: false"
          elif implement.IsEmpty then
              yield "the lane has delivers_code: true but no step uses role 'implement'"
      if deliversCode then
          let top = topSteps root
          match finalGateOf root with
          | None ->
              yield "the lane delivers code but has no top-level gate step; the final human approval must come before closeout (no push before final approval, FR-023)"
          | Some(idx, g) ->
              let gateId = idOf g
              if onRejectOf g = "skip" then
                  yield $"the final gate '{gateId}' has on_reject: skip, so a reject would go on to closeout; the final gate's on_reject is abort (FR-023)"
              for (i, m) in List.indexed top do
                  if i < idx then
                      for s in nodesIn [ m ] do
                          if isInfraStep s then
                              yield $"step '{idOf s}' (role infra: closeout, push, PR) runs before the lane's last top-level gate '{gateId}'; it must come after the final human approval (FR-023)"
                  elif i > idx then
                      for s in nodesIn [ m ] do
                          if isImplementStep s then
                              yield $"step '{idOf s}' (role implement or command {implementCommand}) runs after the final gate '{gateId}'; code must not change after the final human approval (FR-023)"
                      let k = kindOf m
                      if not ((k = "agent" && isInfraStep m) || k = "shell") && not (isImplementStep m) then
                          let r = match tryScalar m "role" with Some r -> $", role {r}" | None -> ""
                          yield $"step '{idOf m}' ({shownKind k}{r}) comes after the final gate '{gateId}'; only closeout (role infra) agent steps and shell steps may follow the final human approval (FR-023)" ]

/// E6 (b)/(c) kept for callers and tests: the final-gate part of `laneInvariantProblems`.
let gateOrderProblems (deliversCode: bool) (root: YamlMappingNode) : string list =
    if not deliversCode then []
    else
        laneInvariantProblems false true root
        |> List.filter (fun p -> p.Contains("top-level gate") || p.Contains("final gate"))

/// E5/E6/E17/E18 (pure): the rules a lane workflow (base, or base composed with overlays) must pass to run: V9 (step
/// ids, repeat-safe bodies), every lane runs on agent steps, and I3 (`laneInvariantProblems`). `withDelivers` adds the
/// `delivers_code` role rules; for a catalog base lane they are V1 (Roles.fs), so V9 leaves them out there.
let laneRuleProblemsWith (withDelivers: bool) (deliversCode: bool) (root: YamlMappingNode) : string list =
    [ yield! v9Problems root
      if not (usesAgentStep root) then
          yield "has no type: agent step; every lane runs on agent steps (a /speckit.* step is an agent step with a command)"
      yield! laneInvariantProblems withDelivers deliversCode root ]

let laneRuleProblems (deliversCode: bool) (root: YamlMappingNode) : string list = laneRuleProblemsWith true deliversCode root

/// Every step at every depth with its container chain: each enclosing step as `id (type, condition, in <list>)`.
let rec private withChain (chain: string list) (steps: YamlMappingNode list) : (string * YamlMappingNode * string list) list =
    [ for m in steps do
          yield idOf m, m, chain
          for (label, body) in LaneOverlays.nestedLists m do
              let link = $"""{idOf m} ({kindOf m}, condition {defaultArg (tryScalar m "condition") "-"}, in {label})"""
              yield! withChain (chain @ [ link ]) body
          match tryMapping m "step" with
          | Some t -> yield! withChain (chain @ [ $"{idOf m} ({kindOf m} template)" ]) [ t ]
          | None -> () ]

let private gateSignature (m: YamlMappingNode) =
    let opts =
        match gateOptions m with
        | Some xs -> String.Join(", ", xs)
        | None -> "(invalid)"
    $"""options [{opts}], on_reject {onRejectOf m}, verdict_input {defaultArg (tryScalar m "verdict_input") "(none)"}"""

let private chainText (c: string list) = if c.IsEmpty then "top level" else String.Join(" > ", c)

/// I2 (pure): what an overlay set may do to a base lane. Only `agent` and `gate` steps are inserted (or brought by a
/// replace); only base `agent` steps are removed or replaced (never a gate, a shell step, a container or any other
/// type); every base gate is in the composed lane with the same id, type, options, on_reject, verdict_input and
/// container chain; and the composed lane's final gate is the base lane's final gate.
let overlayInvariantProblems (baseRoot: YamlMappingNode) (overlays: LaneOverlays.Overlay list) (composed: YamlMappingNode) : string list =
    let baseAll = withChain [] (topSteps baseRoot)
    let firstById (xs: (string * YamlMappingNode * string list) list) =
        xs |> List.rev |> List.map (fun (id, m, c) -> id, (m, c)) |> Map.ofList
    let baseById = firstById baseAll
    let composedById = firstById (withChain [] (topSteps composed))
    [ for o in LaneOverlays.applicationOrder overlays do
          for e in o.Edits do
              match Map.tryFind e.Anchor baseById with
              | Some(m, _) when e.Op = "remove" || e.Op = "replace" ->
                  match kindOf m with
                  | "agent" -> ()
                  | "gate" ->
                      yield $"{o.Source}: {e.Op} of gate step '{e.Anchor}'; an overlay may add steps around a gate but never remove or replace one (FR-023)"
                  | k ->
                      let held = nodesIn (bodiesOf m) |> List.filter (fun s -> kindOf s = "gate") |> List.map idOf
                      let holds = if held.IsEmpty then "" else $" (it holds gate(s) {csv held})"
                      yield $"{o.Source}: {e.Op} of {shownKind k} step '{e.Anchor}'{holds}; an overlay may remove or replace only agent steps (gates, shell steps and control-flow containers stay, FR-023)"
              | _ -> ()
              match e.Step with
              | Some s when kindOf s <> "agent" && kindOf s <> "gate" ->
                  yield $"{o.Source}: {e.Op} {e.Anchor} brings step '{idOf s}' of {shownKind (kindOf s)}; an overlay may insert only agent and gate steps (no shell step, no control flow; FR-023)"
              | _ -> ()
      for (gid, g, chain) in baseAll |> List.filter (fun (_, m, _) -> kindOf m = "gate") do
          match Map.tryFind gid composedById with
          | None -> yield $"gate '{gid}' of the base lane is not in the composed lane; overlays never drop a gate, also not with its container (FR-023)"
          | Some(cm, _) when kindOf cm <> "gate" ->
              yield $"gate '{gid}' of the base lane is {shownKind (kindOf cm)} in the composed lane; overlays never change a gate (FR-023)"
          | Some(cm, cchain) ->
              if gateSignature cm <> gateSignature g then
                  yield $"gate '{gid}' changed in the composed lane ({gateSignature g} -> {gateSignature cm}); overlays never change a gate (FR-023)"
              if cchain <> chain then
                  yield $"gate '{gid}' moved in the composed lane ({chainText chain} -> {chainText cchain}); overlays never move a gate or change its container (FR-023)"
      match finalGateOf baseRoot, finalGateOf composed with
      | Some(_, b), Some(_, c) when idOf b <> idOf c ->
          yield $"the composed lane's final gate is '{idOf c}', not the base lane's final gate '{idOf b}'; an overlay never adds a gate after the final gate (FR-023)"
      | _ -> () ]

/// E6 (a) kept for callers and tests: the remove/replace-a-gate part of `overlayInvariantProblems`.
let overlayGateProblems (baseRoot: YamlMappingNode) (overlays: LaneOverlays.Overlay list) : string list =
    let composed, _ = LaneOverlays.compose baseRoot overlays
    overlayInvariantProblems baseRoot overlays composed |> List.filter (fun p -> p.Contains(" of gate step '"))

/// Inputs the tool itself supplies at `workflow run` (never a gate's verdict).
let toolInputs = [ "session"; "spec"; "integration" ]

/// D3 (Q2) (pure): where a gate's verdict comes from. Every gate (any depth) names its own `verdict_input`: used by no
/// other gate, not an input the tool supplies (`session`, `spec`, `integration`), declared in `inputs` (in
/// `inputsRoot`, the lane file: overlays cannot add inputs), not `required`, and with no `default` other than "" — so
/// the only value that ever reaches it is the one the tool passes when the human answers the gate card.
let verdictInputProblems (inputsRoot: YamlMappingNode) (stepsRoot: YamlMappingNode) : string list =
    let inputs = tryMapping inputsRoot "inputs"
    let gates = nodesIn (topSteps stepsRoot) |> List.filter (fun m -> kindOf m = "gate")
    let byInput = gates |> List.choose (fun g -> tryScalar g "verdict_input" |> Option.filter (fun v -> v <> "") |> Option.map (fun v -> v, idOf g))
    [ for g in gates do
          let gid = idOf g
          match tryScalar g "verdict_input" |> Option.filter (fun v -> v <> "") with
          | None -> yield $"gate '{gid}' has no verdict_input; every gate takes its verdict from its own input, which only the tool sets when the human answers the card"
          | Some v ->
              let others = byInput |> List.filter (fun (i, id) -> i = v && id <> gid) |> List.map snd |> List.distinct
              if not others.IsEmpty then
                  yield $"gate '{gid}': verdict_input '{v}' is also the verdict input of gate(s) {csv others}; each gate has its own input (one approval must never answer another gate)"
              if List.contains v toolInputs then
                  yield $"gate '{gid}': verdict_input '{v}' is an input the tool sets at run start; a gate's verdict input is its own (e.g. {gid.Replace('-', '_')}_verdict)"
              else
                  match inputs |> Option.bind (fun i -> tryNode i v) with
                  | None -> yield $"gate '{gid}': verdict_input '{v}' is not declared under inputs (the engine refuses the lane)"
                  | Some(:? YamlMappingNode as d) ->
                      match tryNode d "default" with
                      | None -> ()
                      | Some(:? YamlScalarNode as s) when (match s.Value with null -> "" | x -> x) = "" || ((s.Value = "~" || s.Value = "null") && s.Style = YamlDotNet.Core.ScalarStyle.Plain) -> ()
                      | Some n ->
                          let shown = match n with :? YamlScalarNode as s -> (match s.Value with null -> "" | x -> x) | _ -> "(not a string)"
                          yield $"gate '{gid}': its verdict input '{v}' has default '{shown}'; a verdict input has no default (or default \"\"), so no gate is ever answered without the human"
                      match tryScalar d "required" with
                      | Some r when r.ToLowerInvariant() = "true" || r.ToLowerInvariant() = "yes" || r.ToLowerInvariant() = "on" ->
                          yield $"gate '{gid}': its verdict input '{v}' is required, so a value must be given at run start; a verdict input is not required"
                      | _ -> ()
                  | Some _ -> yield $"gate '{gid}': input '{v}' is not a mapping (type, enum, default)" ]

/// One edit of an overlay as if it were the only edit (D3, Q3): every edit's step is checked in its own position,
/// not only the edits that win the tool's composition, so a parsing difference cannot bring in an unchecked step.
let private singleEditProblems (withDelivers: bool) (deliversCode: bool) (baseRoot: YamlMappingNode) (o: LaneOverlays.Overlay) : string list =
    [ for e in o.Edits do
          let one = { o with Edits = [ e ] }
          let composed, composeProblems = LaneOverlays.compose baseRoot [ one ]
          if composeProblems.IsEmpty then
              let target = match e.Step |> Option.bind (fun s -> tryScalar s "id") with Some s -> $" (step '{s}')" | None -> ""
              for p in overlayInvariantProblems baseRoot [ one ] composed @ laneRuleProblemsWith withDelivers deliversCode composed do
                  if not (p.StartsWith(o.Source)) then yield $"{o.Source}: edit {e.Op} {e.Anchor}{target} on its own: {p}" ]

/// THE lane check (I1-I3 contract; FR-023), shared by `verify` (catalog lanes, composed catalog overlays, installed
/// lanes with installed overlays, project lane packages), `apply` (refuses to install) and `step next` (refuses to
/// start or restart a run): `baseRoot` composed with `overlays` as the engine does, then the overlay rules (I2) and
/// the lane rules (V9 and I3) on the composed lane, the verdict-input rules (D3) and every overlay edit on its own
/// (D3). Empty = the lane may run.
let laneProblemsWith (withDelivers: bool) (deliversCode: bool) (baseRoot: YamlMappingNode) (overlays: LaneOverlays.Overlay list) : string list =
    let active = LaneOverlays.applicationOrder overlays
    let composed, composeProblems = LaneOverlays.compose baseRoot active
    let combined =
        composeProblems
        @ (if active.IsEmpty then [] else overlayInvariantProblems baseRoot active composed)
        @ laneRuleProblemsWith withDelivers deliversCode composed
        @ verdictInputProblems baseRoot composed
    let perEdit = active |> List.collect (singleEditProblems withDelivers deliversCode baseRoot)
    combined @ (perEdit |> List.filter (fun p -> not (List.contains p combined))) |> List.distinct

/// Scalar fields of a step that is not an agent or gate step (shell `run`, a container's `condition`, `items`,
/// `max_iterations`, ...): what may not change between the base lane and the engine's run copy.
let private fixedSignature (m: YamlMappingNode) : string =
    let parts =
        [ for KeyValue(k, v) in m.Children do
              let key = scalarText k
              if not (List.contains key LaneOverlays.bodyKeys) && key <> "step" && key <> "cases" then
                  match v with
                  | :? YamlScalarNode as s -> yield $"{key}={s.Value}"
                  | :? YamlSequenceNode as s -> yield $"""{key}=[{String.Join(",", s.Children |> Seq.map scalarText)}]"""
                  | _ -> yield $"{key}=(mapping)" ]
    String.Join(";", parts |> List.sort)

/// D2 (pure): the engine's own composed definition (`.specify/workflows/runs/<run>/workflow.yml`) against the base lane
/// of the same id from its source layer: the lane rules on the run copy in full (V9, I3, verdict inputs); every base
/// gate present with the same id, options, on_reject, verdict_input and container chain and the same final gate; every
/// base shell step and container present and unchanged; every step that is not in the base an agent or gate step.
let runCopyProblems (deliversCode: bool) (baseRoot: YamlMappingNode) (runCopy: YamlMappingNode) : string list =
    let baseAll = withChain [] (topSteps baseRoot)
    let copyAll = withChain [] (topSteps runCopy)
    let baseById = baseAll |> List.rev |> List.map (fun (id, m, _) -> id, m) |> Map.ofList
    let copyIds = copyAll |> List.map (fun (id, _, _) -> id) |> Set.ofList
    [ yield! laneRuleProblemsWith true deliversCode runCopy
      yield! verdictInputProblems runCopy runCopy
      yield! overlayInvariantProblems baseRoot [] runCopy
      for (id, m, _) in copyAll do
          let k = kindOf m
          if k <> "agent" && k <> "gate" then
              match Map.tryFind id baseById with
              | None -> yield $"step '{id}' ({shownKind k}) is not in the base lane; only agent and gate steps may be added to a lane"
              | Some b when kindOf b <> k -> yield $"step '{id}' is {shownKind k} but {shownKind (kindOf b)} in the base lane"
              | Some b when fixedSignature b <> fixedSignature m -> yield $"step '{id}' ({shownKind k}) differs from the base lane ({fixedSignature b} -> {fixedSignature m})"
              | Some _ -> ()
      for (id, m, _) in baseAll do
          let k = kindOf m
          if k <> "agent" && not (copyIds.Contains id) then
              yield $"base step '{id}' ({shownKind k}) is missing from the run's composed lane" ]

let laneProblems (deliversCode: bool) (baseRoot: YamlMappingNode) (overlays: LaneOverlays.Overlay list) : string list =
    laneProblemsWith true deliversCode baseRoot overlays

/// Workflow ids installed in a project (`.specify/workflows/<id>/workflow.yml`), the engine's reserved folders left out.
let installedWorkflowIds (target: string) : string list =
    let root = Path.Combine(target, ".specify", "workflows")
    if Directory.Exists root then
        Directory.GetDirectories root
        |> Array.map (fun d -> Path.GetFileName(d) |> string)
        |> Array.filter (fun n -> not (LaneOverlays.reservedWorkflowIds.Contains n) && File.Exists(Path.Combine(root, n, "workflow.yml")))
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList
    else
        []

/// I1: two lane files are the same after line-ending normalisation.
let sameLaneText (a: string) (b: string) = a.Replace("\r\n", "\n") = b.Replace("\r\n", "\n")

/// A lane from the catalog (core or an enabled pack): its installed copy is tool-owned (I1).
let isCatalogLane (l: Lane) =
    match l.Layer with
    | Core
    | Pack _ -> true
    | Project -> false

/// I1 message of a hand-edited installed catalog lane.
let differsFromCatalog (laneId: string) = $"installed lane {laneId} differs from the catalog; run `reins update`"

/// I1 (IO): the installed copy of a catalog lane differs from its catalog source.
let installedDiffersFromCatalog (target: string) (l: Lane) : bool =
    let installed = Path.Combine(target, ".specify", "workflows", l.Workflow, "workflow.yml")
    let source = Path.Combine(l.SourceDir, "workflow.yml")
    isCatalogLane l && l.SourceDir <> "" && File.Exists installed && File.Exists source
    && not (sameLaneText (File.ReadAllText installed) (File.ReadAllText source))

/// The installed overlays of a project with the lane workflow each applies to, and the discovery problems tagged with
/// that workflow (None: a folder that is no lane's), see `LaneOverlays.scanInstalled`.
let scanProjectOverlays (target: string) (laneWorkflows: string list) : (string * LaneOverlays.Overlay) list * (string option * string) list =
    LaneOverlays.scanInstalled target laneWorkflows (installedWorkflowIds target |> List.filter (fun w -> not (List.contains w laneWorkflows)))

/// The lane file of a package as a path the user can open (Q14): `.agents/workflows/<dir>/workflow.yml` (project),
/// `core/workflows/<dir>/workflow.yml` or `packs/<p>/workflows/<dir>/workflow.yml` (catalog).
let laneSourceShown (l: Lane) : string =
    let dir = Path.GetFileName(l.SourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
    match l.Layer with
    | Project -> $".agents/workflows/{dir}/workflow.yml"
    | Core -> $"core/workflows/{dir}/workflow.yml"
    | Pack p -> $"packs/{p}/workflows/{dir}/workflow.yml"

/// The remedy of a lane package problem (Q14): a project package is the user's file; a catalog one is the tool's.
let laneSourceRemedy (l: Lane) : string =
    match l.Layer with
    | Project -> $"edit or delete {laneSourceShown l}, then run reins apply"
    | _ -> $"the catalog lane {laneSourceShown l} is broken: update the tool or the pack"

/// D3/I4: problems of one lane package's own file (base, no overlay), each prefixed with its shown path: the YAML
/// subset (no anchor, merge key, second document, BOM, tab, duplicate key), then the lane check.
let lanePackageProblems (withDelivers: bool) (l: Lane) : string list =
    let f = Path.Combine(l.SourceDir, "workflow.yml")
    let shown = laneSourceShown l
    if not (File.Exists f) then []
    else
        match LaneOverlays.fileSubsetProblems shown f with
        | _ :: _ as ps -> ps
        | [] ->
            match loadYamlRoot f with
            | Error e -> [ $"{shown} does not parse: {e}" ]
            | Ok root ->
                let hasReview = nodesIn (topSteps root) |> List.exists (fun m -> kindOf m = "gate" && tryScalar m "verdict_file" = Some "review")
                let own =
                    match l.Layer with
                    | Core when List.contains l.Workflow reviewGateLanes && not hasReview -> [ "the lane has no review gate (a top-level gate with verdict_file: review); short, fast and full carry it (spec 017)" ]
                    | Core when List.contains l.Workflow noReviewGateLanes && hasReview -> [ "the lane has a review gate; spike and micro have none (spec 017)" ]
                    | _ -> []
                let prior =
                    match l.Layer with
                    | Core when List.contains l.Workflow priorWorkLanes && not (hasPriorWorkGate root) -> [ "the lane has no prior-work gate (a gate with verdict_file: prior_work after the requirements step); short, fast and full carry it (spec 016 FR-019, Q-P10)" ]
                    | Core when List.contains l.Workflow noPriorWorkLanes && hasPriorWorkGate root -> [ "the lane has a prior-work gate; spike and micro have none (spec 016 Q-P10)" ]
                    | _ -> []
                (laneProblemsWith withDelivers l.DeliversCode root [] @ own @ prior) |> List.map (fun p -> $"{shown}: {p}")

/// The installed lane check of one workflow (`.specify/workflows/<wf>/workflow.yml` composed with the installed overlays
/// the engine would apply): the overlay discovery problems of that workflow (`withDiscovery`), then `laneProblems`.
/// None when the lane file is not installed.
let private installedCheck (target: string) (laneWorkflows: string list) (workflowId: string) (deliversCode: bool) (withDiscovery: bool) : string list option =
    let path = Path.Combine(target, ".specify", "workflows", workflowId, "workflow.yml")
    if not (File.Exists path) then None
    else
        let shown = $".specify/workflows/{workflowId}/workflow.yml"
        match LaneOverlays.fileSubsetProblems shown path, loadYamlRoot path with
        | (_ :: _ as ps), _ -> Some ps
        | [], Error e -> Some [ $"{shown} does not parse: {e}" ]
        | [], Ok baseRoot ->
            let found, problems = scanProjectOverlays target (List.distinct (workflowId :: laneWorkflows))
            let mine = found |> List.filter (fun (wf, _) -> wf = workflowId) |> List.map snd
            let discovery = if withDiscovery then problems |> List.filter (fun (wf, _) -> wf = Some workflowId) |> List.map snd else []
            Some(discovery @ laneProblems deliversCode baseRoot mine)

/// E5/E17: the problems of a lane as installed in a project, as the engine runs it. None when the lane file is not
/// installed. (I1 needs the lane's catalog source: see `installedLaneCheck`.)
let installedLaneProblems (target: string) (workflowId: string) (deliversCode: bool) : string list option =
    installedCheck target [ workflowId ] workflowId deliversCode true

/// I1-I3 for one resolved lane as installed (used by `step next` before it starts or restarts a run): I1 for a catalog
/// lane, the installed overlays of its workflow (I2, discovery included) and the composed lane (I3); for a project
/// lane package also its source (I4). Empty = may run; None = not installed.
let installedLaneCheck (target: string) (lanes: Lane list) (l: Lane) : string list option =
    let workflows = lanes |> List.map (fun x -> x.Workflow)
    let i4 =
        if l.Layer <> Core && l.SourceDir <> "" then lanePackageProblems true l
        else []
    match installedCheck target workflows l.Workflow l.DeliversCode true with
    | None when i4.IsEmpty -> None
    | None -> Some i4 // a project lane package apply refused to install: its source problems
    | Some ps ->
        let i1 = if installedDiffersFromCatalog target l then [ differsFromCatalog l.Lane ] else []
        Some(i1 @ i4 @ ps)

/// Q14: the remedy that actually works for a FAIL of an installed lane. A problem that names a project overlay file (or
/// any problem while the lane has project overlays) is fixed by editing or deleting that overlay (update keeps user
/// overlays); a project lane package by editing its source and `apply`; a hand-edited catalog lane by `update`.
let installedRemedy (l: Lane) (overlaySources: string list) (problem: string) : string =
    // An overlay the engine refuses (does not parse, outside the subset) is not among the parsed sources: its path in
    // the problem text names it.
    let inText =
        Regex.Matches(problem, @"\.specify/workflows/overlays/[^\s:;,()]+") |> Seq.map (fun m -> m.Value) |> Seq.distinct |> Seq.toList
    let named = (overlaySources |> List.filter (fun s -> problem.Contains s)) @ inText |> List.distinct
    match named, overlaySources with
    | n :: _, _ -> $"{n} is your overlay: edit or delete it; reins update keeps it"
    | [], (_ :: _ as all) -> $"""caused by the lane's overlay(s) {String.Join(", ", all)}: edit or delete the overlay; reins update keeps overlays"""
    | [], [] ->
        match l.Layer with
        | Project -> $"edit .agents/workflows/{Path.GetFileName l.SourceDir}/workflow.yml (or delete it), then run reins apply"
        | _ -> "run reins update to reinstall the lane"

/// The lane file of a package (since D the only one: the agent-step variant `workflow.agent.yml` is gone).
let private laneWorkflowFiles (l: Lane) : string list =
    [ Path.Combine(l.SourceDir, "workflow.yml") ] |> List.filter File.Exists

/// V9 on the lane packages (catalog and project, base only): `laneProblemsWith` with no overlay.
let v9Findings (lanes: Lane list) : Finding list =
    let files = lanes |> List.collect (fun l -> laneWorkflowFiles l |> List.map (fun f -> l, f))
    let problems =
        [ for (l, _) in files do
              for p in lanePackageProblems false l do
                  yield finding "V9" Fail $"{p} ({laneSourceRemedy l})"
          for l in lanes do
              if File.Exists(Path.Combine(l.SourceDir, "workflow.agent.yml")) then
                  yield finding "V9" Fail $"{l.Lane} still ships workflow.agent.yml; the agent-step variant is gone, workflow.yml is the lane" ]
    match problems with
    | [] -> [ finding "V9" Pass $"{files.Length} lane workflow file(s) on agent steps: step ids match ^[a-z0-9][a-z0-9-]*$; control-flow bodies hold only repeat-safe steps; a code lane ends with its final gate, then only closeout and shell steps (I3)" ]
    | ps -> ps

/// Spec 017 FR-022, T023/T025 (FR022): `feature_owner` of every lane against `core/feature-owner.yml` (the lane lists are
/// data, not code), and the owner steps of a lane with an owner. A catalog without the file is skipped with a warning.
let ownerFindings (catalog: string) (lanes: Lane list) : Finding list =
    match OwnerLane.loadRules catalog with
    | None -> [ finding "FR022" Warn "skipped: core/feature-owner.yml not in catalog (catalog predates 017 E)" ]
    | Some(Error e) -> [ finding "FR022" Fail e ]
    | Some(Ok rules) ->
        let problems =
            [ for l in lanes do
                  let wf = Path.Combine(l.SourceDir, "workflow.yml")
                  match (if File.Exists wf then loadYamlRoot wf else Error "") with
                  | Ok root ->
                      for p in OwnerLane.laneProblems rules l.Lane l.FeatureOwner root do
                          yield finding "FR022" Fail $"{laneSourceShown l}: {p}"
                  | Error _ -> () ]
        match problems with
        | [] -> [ finding "FR022" Pass $"feature_owner of {lanes.Length} lane(s) matches core/feature-owner.yml; a lane with an owner has an owner step before each of its {rules.Gates.Length} gates" ]
        | ps -> ps

/// I4/R16: lane folders under `.specify/workflows/` that hold a `lane.yml` but are no resolved lane (a deleted project
/// lane package whose copy the tool could not attribute).
let orphanLaneFolders (target: string) (lanes: Lane list) : string list =
    let root = Path.Combine(target, ".specify", "workflows")
    let resolved = lanes |> List.map (fun l -> l.Workflow) |> Set.ofList
    installedWorkflowIds target
    |> List.filter (fun w -> not (resolved.Contains w) && File.Exists(Path.Combine(root, w, "lane.yml")))

/// E17/I1/I2/I4: V9 on the lanes as installed in the project (`.specify/workflows/<wf>/workflow.yml` plus the installed
/// overlays), so a lane edited in the project is checked, not only the catalog. Overlay discovery problems are FAILs
/// (an overlay is never ignored silently). A lane not installed: no finding.
let v9InstalledFindings (target: string) (lanes: Lane list) : Finding list =
    let workflows = lanes |> List.map (fun l -> l.Workflow)
    let checkedLanes = ResizeArray<string>()
    let _, discovery = scanProjectOverlays target workflows
    let found, _ = scanProjectOverlays target workflows
    let fails =
        [ for (_, p) in discovery do
              yield finding "V9" Fail $"{p} (an overlay file the engine refuses or never applies: {LaneOverlays.editOrDelete}; update keeps it)"
          for l in lanes do
              if installedDiffersFromCatalog target l then
                  yield finding "V9" Fail (differsFromCatalog l.Lane)
              match installedCheck target workflows l.Workflow l.DeliversCode false with
              | None -> ()
              | Some ps ->
                  checkedLanes.Add l.Lane
                  let overlays = found |> List.filter (fun (wf, o) -> wf = l.Workflow && o.Enabled) |> List.map (fun (_, o) -> o.Source)
                  for p in ps do
                      yield finding "V9" Fail $"installed lane {l.Lane} (.specify/workflows/{l.Workflow}/): {p} ({installedRemedy l overlays p})" ]
    // Q16: an installed lane.yml is never read (the catalog or project package is); a hand edit is reported, update
    // (apply) restores it.
    let laneYmlWarns =
        [ for l in lanes do
              let installed = Path.Combine(target, ".specify", "workflows", l.Workflow, "lane.yml")
              let source = Path.Combine(l.SourceDir, "lane.yml")
              if l.SourceDir <> "" && File.Exists installed && File.Exists source && not (sameLaneText (File.ReadAllText installed) (File.ReadAllText source)) then
                  let src = (laneSourceShown l).Replace("workflow.yml", "lane.yml")
                  yield finding "V9" Warn $".specify/workflows/{l.Workflow}/lane.yml differs from {src}; the installed lane.yml is ignored (the tool reads {src}); reins update restores it" ]
    let warns =
        laneYmlWarns @
        [ for l in lanes |> List.filter (fun l -> l.Layer = Project && l.SourceDir <> "") do
              let installed = Path.Combine(target, ".specify", "workflows", l.Workflow, "workflow.yml")
              let source = Path.Combine(l.SourceDir, "workflow.yml")
              if File.Exists installed && File.Exists source && not (sameLaneText (File.ReadAllText installed) (File.ReadAllText source)) then
                  yield finding "V9" Warn $"installed lane {l.Lane} (.specify/workflows/{l.Workflow}/) differs from its project lane package .agents/workflows/{Path.GetFileName l.SourceDir}/; run reins apply to install the package"
          for w in orphanLaneFolders target lanes do
              yield finding "V9" Warn $".specify/workflows/{w}/ holds a lane copy that is no resolved lane (its project lane package was deleted?); the tool has no record of installing it, so it is kept: delete the folder if you no longer need it" ]
    match fails with
    | [] when checkedLanes.Count > 0 ->
        finding "V9" Pass $"{checkedLanes.Count} installed lane(s) with their installed overlays pass V9 and I1-I3 ({csv checkedLanes})" :: warns
    | [] -> warns
    | fs -> fs @ warns

/// V9 on the resolved lanes (T098, FR-019): pack overlays of the enabled packs (catalog) and overlays already in
/// the project's `.specify/workflows/overlays/` are composed onto their base lane as the engine does, and the
/// composed lane must pass `laneProblems` (I2, I3). Also: a pack overlay file is valid and its id starts with
/// `<pack>-`, it extends a resolved lane, and an inserted step role is served by an enabled agent (`servedRoles`;
/// empty = not checked). Installed overlay discovery problems are reported by `v9InstalledFindings`. No overlay: no
/// finding.
let v9OverlayFindings (catalog: string) (target: string) (packs: string list) (lanes: Lane list) (servedRoles: Set<string>) : Finding list =
    let fails = ResizeArray<Finding>()
    let fail (msg: string) = fails.Add(finding "V9" Fail msg)
    let fromPacks =
        [ for po in LaneOverlays.packOverlays catalog packs do
              let o, ps = LaneOverlays.packOverlayProblems po
              for p in ps do fail p
              match o with
              | Some o when ps.IsEmpty -> yield o
              | _ -> () ]
    let packIds = fromPacks |> List.map (fun o -> o.Extends, o.Id) |> Set.ofList
    let found, _ = scanProjectOverlays target (lanes |> List.map (fun l -> l.Workflow))
    let installed =
        [ for (wf, o) in found do
              if not (packIds.Contains(wf, o.Id)) then yield { o with Extends = wf } ]
    let all = fromPacks @ installed
    let byWorkflow = lanes |> List.map (fun l -> l.Workflow, l) |> Map.ofList
    for (wf, overlays) in all |> List.groupBy (fun o -> o.Extends) |> List.sortBy fst do
        match Map.tryFind wf byWorkflow with
        | None -> fail $"""overlay(s) {csv (overlays |> List.map (fun o -> o.Source))} extend '{wf}', which is not the workflow of a resolved lane"""
        | Some l ->
            match loadYamlRoot (Path.Combine(l.SourceDir, "workflow.yml")) with
            | Error e -> fail $"{l.Lane}/workflow.yml does not parse: {e}"
            | Ok baseRoot ->
                let active = LaneOverlays.applicationOrder overlays
                for p in laneProblems l.DeliversCode baseRoot overlays do
                    if p.StartsWith(".") || p.StartsWith("packs/") || p.StartsWith("overlay anchor conflict") then fail p
                    else fail $"{l.Lane} with overlay(s) {csv (active |> List.map (fun o -> o.Id))}: {p}"
                for (o, s) in LaneOverlays.insertedSteps active do
                    for (sid, role) in LaneOverlays.rolesIn s do
                        if not servedRoles.IsEmpty && List.contains role Roles.vocabulary && not (servedRoles.Contains role) then
                            fail $"{o.Source}: step '{sid}' uses role '{role}', which no enabled agent serves"
    if all.IsEmpty && fails.Count = 0 then []
    elif fails.Count = 0 then
        [ finding "V9" Pass $"""{all.Length} lane overlay(s) ({csv (all |> List.map (fun o -> o.Extends + "/" + o.Id))}): composed lanes pass V9 and I2-I3""" ]
    else
        fails |> Seq.toList

// ---------------------------------------------------------------------------
// V12: generated lane docs (FR-017, FR-050)
// ---------------------------------------------------------------------------

/// V12 for a catalog: when it holds `docs/reference/pipeline-flows.md`, the marked regions equal what the lane
/// packages generate. An installed project has no such file: skipped.
let v12Findings (catalog: string) : Finding list =
    let path = LaneDocs.docPath catalog
    if not (File.Exists path) then
        [ finding "V12" Pass $"skipped: no {LaneDocs.docRelPath} in the catalog (an installed project does not carry it)" ]
    else
        match LaneDocs.generate catalog with
        | Error e -> [ finding "V12" Fail $"{LaneDocs.docRelPath}: cannot generate the lane sections: {e}" ]
        | Ok sections ->
            match LaneDocs.drift (File.ReadAllText path) sections with
            | [] -> [ finding "V12" Pass $"{LaneDocs.docRelPath} §1 lane catalog and §5 phase flow equal the lane packages (drift 0)" ]
            | ds -> [ for d in ds -> finding "V12" Fail $"{LaneDocs.docRelPath} {d}" ]

// ---------------------------------------------------------------------------
// V8: the installed `agent` step type equals the catalog copy
// ---------------------------------------------------------------------------

/// Relative path (forward slashes) and SHA-256 of every file under `dir`; `__pycache__` and `*.pyc` are
/// left out (the engine writes them when it loads the step).
let dirFileHashes (dir: string) : (string * string) list =
    Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
    |> Seq.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'), f)
    |> Seq.filter (fun (rel, _) -> not (rel.Split('/') |> Array.contains "__pycache__") && not (rel.EndsWith(".pyc")))
    |> Seq.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    |> Seq.map (fun (rel, f) -> rel, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant())
    |> Seq.toList

/// What differs between the catalog copy and the installed copy: one line per file.
let dirDifferences (catalogDir: string) (installedDir: string) : string list =
    let want = dirFileHashes catalogDir |> Map.ofList
    let have = dirFileHashes installedDir |> Map.ofList
    [ for KeyValue(rel, hash) in want do
          match Map.tryFind rel have with
          | None -> yield $"{rel} is missing"
          | Some h when h <> hash -> yield $"{rel} differs from the catalog copy"
          | Some _ -> ()
      for KeyValue(rel, _) in have do
          if not (Map.containsKey rel want) then
              yield $"{rel} is not in the catalog copy" ]

/// A lane uses `type: agent` when its source `workflow.yml` or the installed `workflow.yml` has such a step (since D
/// every lane does; V9 fails a lane that does not).
let private laneUsesAgent (target: string) (l: Lane) : bool =
    let hasAgent (path: string) =
        File.Exists(path)
        && (match loadYamlRoot path with
            | Ok r -> usesAgentStep r
            | Error _ -> false)
    hasAgent (Path.Combine(l.SourceDir, "workflow.yml"))
    || hasAgent (Path.Combine(target, ".specify", "workflows", l.Workflow, "workflow.yml"))

let v8Findings (catalog: string) (target: string) (lanes: Lane list) : Finding list =
    let users = lanes |> List.filter (laneUsesAgent target) |> List.map (fun l -> l.Lane)
    let catalogDir = Path.Combine(catalog, "speckit-tools", "steps", "agent")
    let installedDir = Path.Combine(target, ".specify", "workflows", "steps", "agent")
    if users.IsEmpty then
        [ finding "V8" Pass "no lane uses type: agent; the agent step type is not required" ]
    elif not (Directory.Exists(catalogDir)) then
        [ finding "V8" Fail $"lane(s) {csv users} use type: agent but the catalog has no speckit-tools/steps/agent/ ({catalog})" ]
    elif not (Directory.Exists(installedDir)) then
        [ finding "V8" Fail $".specify/workflows/steps/agent/ is missing; lane(s) {csv users} use type: agent (run reins update)" ]
    else
        match dirDifferences catalogDir installedDir with
        | [] -> [ finding "V8" Pass $".specify/workflows/steps/agent/ equals the catalog copy ({(dirFileHashes catalogDir).Length} file(s)); used by lane(s) {csv users}" ]
        | diffs ->
            [ for d in diffs -> finding "V8" Fail $".specify/workflows/steps/agent/{d} (run reins apply to reinstall it)" ]

// ---------------------------------------------------------------------------
// Host adapters (T096): lane host, unverified rows, opt-in extra arguments
// ---------------------------------------------------------------------------

/// Findings about the manifest hosts and their adapter rows (HostAdapters.fs). Never FAIL: an unverified host is a
/// WARN, a bypass-type flag in `orchestration.hosts.<host>.extra_args` is a WARN naming it, and a project with no
/// lane host is a WARN (`step next` refuses it).
let hostFindings (manifest: Text.Json.Nodes.JsonObject option) (hosts: string list) : Finding list =
    [ match HostAdapters.chooseLaneHostFor manifest hosts with
      | Error msg when not hosts.IsEmpty || (HostAdapters.laneHostSetting manifest).IsSome || (HostAdapters.laneHostTypeProblem manifest).IsSome ->
          yield finding "hosts" Warn msg
      | _ -> ()
      for h in hosts do
          let a = HostAdapters.adapterFor h
          if a.Status = HostAdapters.Unverified then
              yield
                  finding
                      "hosts"
                      Warn
                      $"host {h}: lane adapter unverified (no live run yet); cards carry dispatch.argv for a headless {h} session; the adapter itself adds no approval-bypass flag (Q5)"
          let hits = HostAdapters.bypassHitsFor h (HostAdapters.extraArgs manifest h)
          match hits |> List.filter (fun x -> x.Certain) |> List.map (fun x -> x.Shown) with
          | [] -> ()
          | flags ->
              yield
                  finding
                      "hosts"
                      Warn
                      $"""host {h}: orchestration.hosts.{h}.extra_args holds approval-bypass flag(s) {String.Join(", ", flags)}: every headless run then acts without asking (your opt-in, Q5)"""
          // E11: a mode flag whose value is not a known asking mode: say "review", not that it bypasses for sure.
          match hits |> List.filter (fun x -> not x.Certain) |> List.map (fun x -> x.Shown) with
          | [] -> ()
          | flags ->
              yield
                  finding
                      "hosts"
                      Warn
                      $"""host {h}: orchestration.hosts.{h}.extra_args holds {String.Join(", ", flags)}: review it; depending on the value a headless run may act without asking (your opt-in, Q5)""" ]

/// D4 (pure): one WARN when the lane host cannot attest gate verdicts (not Claude Code, or our prompt-submit hook is not
/// installed): `step done --verdict` is then recorded `unattested`. No finding when there is no lane host.
let attestFinding (laneHost: Result<HostAdapters.Adapter, string>) (promptHookInstalled: bool) : Finding list =
    match laneHost with
    | Ok a when a.Host <> "claude" ->
        [ finding "gates" Warn $"gate verdicts are not human-attested on host {a.Host}: its gate answers are recorded unattested (only Claude Code's prompt hook records the human's own answer)" ]
    | Ok a when not promptHookInstalled ->
        [ finding "gates" Warn $"gate verdicts are not human-attested on host {a.Host}: the reins prompt-submit hook is not in .claude/settings.json (run reins apply); runs started now record gate answers unattested" ]
    | _ -> []

/// Spec 023: problems of `orchestration.run_in` (`errors`, from the registry build), and the hooks that tell the state of a
/// session, when a role runs in one; for Copilot the hooks at all, and the lists of what a role may do without asking.
let sessionFindings (target: string) (manifest: Text.Json.Nodes.JsonObject option) (hosts: string list) (errors: string list) : Finding list =
    [ for e in errors do finding "hosts" Fail e
      if List.contains "claude" hosts || List.contains "copilot" hosts then
          match Settings.hooksSwitchedOff hosts target with
          | Some file -> finding "hosts" Warn $"disableAllHooks is true in {file}, so no hook of reins runs and nothing checks what an agent edits and runs"
          | None -> ()
          match Settings.otherHooks (if List.contains "copilot" hosts then "copilot" else "claude") target with
          | [] -> ()
          | files ->
              let named = [ for file, events in files -> $"{file} ({csv events})" ]
              if files |> List.exists (snd >> List.exists (fun e -> List.contains e Settings.answeringEvents)) then
                  finding "hosts" Warn $"hooks that are not of reins stand in {csv named}; one on {csv Settings.answeringEvents} can allow what the host would ask about or deny, and the human knows whether it belongs there"
              else finding "hosts" Pass $"hooks that are not of reins stand in {csv named}; none of them can answer for the human"
      if HostAdapters.usesSessions manifest && List.contains "claude" hosts then
          match Settings.sessionHooksMissing target with
          | [] -> ()
          | missing -> finding "hosts" Warn $"orchestration.run_in: the reins hooks for {csv missing} are not in .claude/settings.json, so what the session of a card does is not seen (fix: reins update)"
      if List.contains "copilot" hosts then
          if not (Settings.promptHookInstalled target) then
              finding "hosts" Warn "the reins hooks are not in .claude/settings.json, which Copilot reads too, so nothing checks what Copilot does here (fix: reins update)"
          if HostAdapters.usesSessions manifest then
              match CopilotHost.rightsIn (HostAdapters.extraArgs manifest "copilot") with
              | Some arg -> finding "hosts" Fail $"orchestration.hosts.copilot.extra_args holds {arg}, with which no card goes out in a session: what one may do without asking stands in allow_tools only"
              | None -> ()
          for p in CopilotHost.allowProblems target manifest Roles.vocabulary do finding "hosts" Fail p
          for w in CopilotHost.wideRules manifest @ CopilotHost.linkedRules target manifest do finding "hosts" Warn w ]

let attestFindings (target: string) (manifest: Text.Json.Nodes.JsonObject option) (hosts: string list) : Finding list =
    attestFinding (HostAdapters.chooseLaneHostFor manifest hosts) (Settings.promptHookInstalled target)
    @ (if List.contains "claude" hosts && not (Settings.laterHookInstalled target) then
           [ finding "gates" Warn $"the reins hook for {Settings.moreToolsMatcher} is not in .claude/settings.json, so an agent can schedule an answer into its own chat, and a command it runs with another tool than Bash is not checked (fix: reins update)" ]
       else [])

/// Spec 019 (pure): the `secrets` findings from the missing Claude Code hooks (host claude only) and the pre-commit
/// status (severity "pass" | "warn" | "fail", message).
let secretFindingsOf (claudeHost: bool) (missingHooks: string list) (preCommit: string * string) : Finding list =
    [ if claudeHost then
          match missingHooks with
          | [] -> yield finding "secrets" Pass "Claude Code secret hooks installed (pre-edit, pre-bash, pre-read, prompt-submit, post-tool)"
          | ms -> for m in ms -> finding "secrets" Fail $"Claude Code hook missing: {m}; run reins apply (secret leak protection, spec 019)"
      let sev, msg = preCommit
      yield finding "secrets" (match sev with "pass" -> Pass | "fail" -> Fail | _ -> Warn) msg ]

/// Spec 019 (F2): the accepted allowlist snapshot: none taken (WARN), the project's allowlist differs from it (WARN, not in
/// effect), the accepted config replaces the default rules (WARN).
let allowlistFindings (target: string) : Finding list =
    match Secrets.readSnapshot target, Secrets.unnotedCopyText target with
    | None, Some text -> [ finding "secrets" Warn $"secret allowlist: {text}" ]
    | None, None ->
        [ finding "secrets" Warn "no accepted secret allowlist snapshot for this project: the checks use the default rules with no allowlist; run reins update (it takes the first snapshot) or reins secrets accept" ]
    | Some s, _ ->
        let state = Secrets.currentAllowlist target
        [ match Secrets.allowlistNoteOf target with
          | Some note -> yield finding "secrets" Warn $"secret allowlist: {note}"
          | None -> yield finding "secrets" Pass "secret allowlist: the project's .gitleaks.toml, .gitleaksignore and orchestration.secrets match the accepted snapshot"
          let usesDefault = match s.Meta["uses_default"] with :? Text.Json.Nodes.JsonValue as v -> (try v.GetValue<bool>() with _ -> true) | _ -> true
          if not usesDefault then
              yield finding "secrets" Warn "the accepted .gitleaks.toml does not extend the default rules ([extend] useDefault = true is missing): gitleaks uses only the rules written in it, so every default detection (cloud keys, tokens, private keys and the rest) is switched off at step done and at commit"
          for w in Secrets.allowlistWarnings state do
              if not (w.Contains("useDefault")) then yield finding "secrets" Warn (w.Substring(5)) ]

let secretFindings (target: string) (hosts: string list) : Finding list =
    let claude = List.contains "claude" hosts
    let missing = if claude then Settings.attestHooksMissing target @ Settings.secretHooksMissing target else []
    secretFindingsOf claude missing (Secrets.preCommitStatus target) @ allowlistFindings target

/// True when the manifest still has the removed switch `orchestration.dispatch` (ignored since D).
let hasDispatchKey (manifest: Text.Json.Nodes.JsonObject option) : bool =
    match manifest |> Option.map (fun m -> m["orchestration"]) with
    | Some(:? Text.Json.Nodes.JsonObject as o) -> o.ContainsKey("dispatch")
    | _ -> false

// ---------------------------------------------------------------------------
// FR-092: hosts that cannot choose a model per agent run
// ---------------------------------------------------------------------------

/// Hosts that select a model per agent run, from the adapter table (Claude Code: the Agent tool `model` parameter;
/// copilot `--model`, gemini and opencode `-m`, unverified with the host).
let hostsWithModelChoice = HostAdapters.hostsWithModelChoice ()

/// One warning when a manifest host has no per-run model choice: the tier is still recorded, the model is
/// not applied.
let modelChoiceFindings (target: string) : Finding list =
    let without =
        HostDetect.hostsFromManifest target
        |> List.map HostDetect.hostToString
        |> List.filter (fun h -> not (List.contains h hostsWithModelChoice))
    match without with
    | [] -> []
    | hs ->
        [ finding "tier" Warn $"host(s) {csv hs} cannot select a model per agent run: step cards record the tier but the model is not applied (FR-092)" ]

// ---------------------------------------------------------------------------
// V10, V11, V16: instruction modules and skill placement (increment C; FR-084 to FR-087, FR-106)
// ---------------------------------------------------------------------------
// Every message names the file or folder and the command that fixes it. Nothing here deletes a file.

/// Host skill directories (project-relative). A `run_only` skill or a module never belongs in one (FR-085).
let hostSkillDirs = [ ".agents/skills"; ".claude/skills"; ".cursor/skills"; ".windsurf/skills"; ".github/skills" ]

let private ord (a: string) (b: string) = String.CompareOrdinal(a, b)

let private subDirNames (dir: string) : string list =
    if Directory.Exists dir then
        Directory.GetDirectories dir
        |> Array.map (fun d -> Path.GetFileName(d) |> string)
        |> Array.sortWith ord
        |> Array.toList
    else
        []

let private skillEntryPath (catalog: string) (e: SkillMeta.SkillEntry) =
    Placement.sourceRel catalog (Path.Combine(e.SourceDir, "SKILL.md"))

/// Message of a `module:` registry error with the module file and the fix appended (V10).
let enrichModuleError (catalog: string) (entries: SkillMeta.SkillEntry list) (error: string) : string =
    let name =
        let d = Regex.Match(error, "directory '([^']+)'")
        if d.Success then d.Groups[1].Value
        else
            let q = Regex.Match(error, "'([^']+)'")
            if q.Success then q.Groups[1].Value else ""
    match entries |> List.tryFind (fun (e: SkillMeta.SkillEntry) -> e.Name = name && SkillMeta.isModule e) with
    | Some e ->
        $"{error} [file: {skillEntryPath catalog e}; fix: edit its frontmatter: name = folder name, one-line description of 20 to 200 chars, applies_to: [roles]]"
    | None -> $"{error} [fix: correct the module frontmatter (name, description 20 to 200 chars, applies_to)]"

/// Message of a `skill_class:`, `skill_roles:`, `skill_dup:` or user_command-module error with file and fix (V16).
let enrichSkillError (error: string) : string =
    let layer = Regex.Match(error, @"\((catalog|vendored|project)\)")
    let file =
        if layer.Success && layer.Groups[1].Value = "project" then ".agents/custom/skills.yml"
        elif layer.Success then "core/skills.yml (or packs/<pack>/skills.yml)"
        else "core/skills.yml, packs/<pack>/skills.yml or .agents/custom/skills.yml"
    if error.StartsWith("skill_class:") then
        let fix =
            if layer.Success && layer.Groups[1].Value = "project" then
                "reins skills bind <skill> --roles a,b | --all-roles (or class user_command)"
            else
                "declare exactly one `class: run_only` (with roles) or `class: user_command` for it"
        $"{error} [file: {file}; fix: {fix}]"
    elif error.StartsWith("skill_roles:") then
        $"{error} [file: {file}; fix: run_only needs `roles: [..]` or \"*\" (roles from core/roles.yml); user_command takes none; project skills: reins skills bind <skill> --roles a,b | --all-roles]"
    elif error.StartsWith("skill_dup:") then
        $"{error} [file: {file}; fix: keep one declaration; rename the project skill or remove it with reins skills remove <skill>]"
    else
        $"{error} [file: {file}; fix: a module (applies_to) is run_only; remove its user_command declaration]"

let private pathParts (p: string) : string * string * string * string =
    // `<agent>/<skills|modules>/<name>/<rest>` relative to `.agents/agents/`
    let seg = p.Split('/')
    let at i = if i < seg.Length then seg[i] else ""
    at 0, at 1, at 2, (if seg.Length > 3 then String.Join("/", seg[3..]) else "")

type private PlacementProblem =
    { Cid: string
      Kind: string
      Dir: string
      File: string
      Detail: string }

/// V10/V16 findings from the plan that brings the disk to the expected placement (pure; `Placement.plan`).
/// `isModuleName` tells a module copy found in a non-declaring folder from an undeclared skill.
let placementFindings (isModuleName: string -> bool) (actions: Placement.Action list) : Finding list =
    let dirOf (agent: string) (kind: string) (name: string) = $".agents/agents/{agent}/{kind}/{name}"
    let problems =
        [ for a in actions do
              match a with
              | Placement.Copy(it, rel) ->
                  let section = if it.Kind = Placement.kindModule then "modules" else "skills"
                  yield
                      { Cid = (if it.Kind = Placement.kindModule then "V10" else "V16")
                        Kind = "missing"
                        Dir = dirOf it.Agent section it.Name
                        File = rel
                        Detail = it.Source }
              | Placement.Replace(it, rel, _) ->
                  let section = if it.Kind = Placement.kindModule then "modules" else "skills"
                  yield
                      { Cid = (if it.Kind = Placement.kindModule then "V10" else "V16")
                        Kind = "differs"
                        Dir = dirOf it.Agent section it.Name
                        File = rel
                        Detail = it.Source }
              | Placement.RemoveOwned(p, _) ->
                  let agent, section, name, rest = pathParts p
                  yield
                      { Cid = (if section = "modules" then "V10" else "V16")
                        Kind = "stale"
                        Dir = dirOf agent section name
                        File = rest
                        Detail = agent }
              | Placement.ReportHandAdded p ->
                  let agent, section, name, rest = pathParts p
                  if section = "skills" || section = "modules" then
                      let isMod = section = "modules" && isModuleName name
                      yield
                          { Cid = (if isMod then "V10" else "V16")
                            Kind = (if isMod then "stray" else "extra")
                            Dir = dirOf agent section name
                            File = rest
                            Detail = agent }
                  else
                      yield
                          { Cid = "V16"
                            Kind = "extra"
                            Dir = $".agents/agents/{agent}"
                            File = (if name = "" then section else String.Join("/", [ section; name; rest ] |> List.filter (fun s -> s <> "")))
                            Detail = agent } ]
    [ for ((check, kind, dir), items) in
          problems |> List.groupBy (fun p -> p.Cid, p.Kind, p.Dir) |> List.sortWith (fun ((c1, k1, d1), _) ((c2, k2, d2), _) -> ord (c1 + k1 + d1) (c2 + k2 + d2)) do
          let files = items |> List.map (fun p -> p.File) |> List.filter (fun f -> f <> "") |> List.distinct
          let shown = csv (files |> List.truncate 3) + (if files.Length > 3 then $" (+{files.Length - 3} more)" else "")
          let head = items.Head
          match kind with
          | "missing" ->
              yield finding check Fail $"{dir}: copy is missing {shown} (expected from {head.Detail}); fix: reins apply"
          | "differs" ->
              let more = if files.Length > 1 then " (+" + string (files.Length - 1) + " more file(s))" else ""
              yield
                  finding
                      check
                      Fail
                      $"{dir}/{files.Head}: copy differs from its source {head.Detail}{more}; fix: reins apply restores it (own changes belong in a project skill: reins skills add <path>)"
          | "stale" ->
              yield finding check Fail $"{dir}: tool-placed copy that agent '{head.Detail}' no longer declares (role binding or winner changed); fix: reins apply removes it"
          | "stray" ->
              yield finding check Fail $"{dir}: module is in a folder of agent '{head.Detail}', which does not declare it in applies_to; fix: delete {dir} (modules are placed by reins apply only)"
          | _ ->
              yield
                  finding
                      check
                      Fail
                      $"{dir}: not placed by the tool (not in .agents/placement.lock.json): {shown}; kept, not deleted; to bind it to roles run: reins skills add {dir} (--roles a,b | --all-roles)" ]

/// Host skill directories: a `run_only` skill (V16) or a module (V10) in one, a skill in both a host directory
/// and an agent folder (V16), and a skill nobody declared (reported, WARN, names `skills add`; FR-106).
/// `knownCatalog name` = a catalog skill name of any pack or of a recorded version (History, D11): such a folder is
/// a leftover of a pack that is not enabled or of a retired skill, not a hand-dropped one.
let hostDirFindingsWith (knownCatalog: string -> bool) (entries: SkillMeta.SkillEntry list) (target: string) : Finding list =
    let byName = entries |> List.groupBy (fun (e: SkillMeta.SkillEntry) -> e.Name) |> Map.ofList
    let agentsDir = Path.Combine(target, ".agents", "agents")
    let agentSkills =
        [ for agent in subDirNames agentsDir do
              for name in subDirNames (Path.Combine(agentsDir, agent, "skills")) do
                  yield name, $".agents/agents/{agent}/skills/{name}" ]
    let hostHits =
        [ for rel in hostSkillDirs do
              for name in subDirNames (Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar))) do
                  yield name, $"{rel}/{name}" ]
    [ for (name, hits) in hostHits |> List.groupBy fst |> List.sortWith (fun (a, _) (b, _) -> ord a b) do
          let paths = hits |> List.map snd
          match Map.tryFind name byName with
          | Some(e :: _) when SkillMeta.isModule e ->
              yield
                  finding
                      "V10"
                      Fail
                      $"module '{name}' is in a host skill directory ({csv paths}); modules live only in .agents/agents/<agent>/modules/; fix: delete {paths.Head} and run reins apply"
          | Some(e :: _) when e.Support && not (SkillMeta.supportInHost entries e) ->
              yield
                  finding
                      "V16"
                      Fail
                      $"support folder '{name}' is in a host skill directory ({csv paths}) but no user_command skill uses it (used_by: {csv e.UsedBy}); it belongs only in the agent folders of those skills; fix: delete {paths.Head} and run reins apply"
          | Some(e :: _) when e.Class = SkillMeta.classRunOnly ->
              yield
                  finding
                      "V16"
                      Fail
                      $"run_only skill '{name}' is in a host skill directory ({csv paths}); it belongs only in the folders of the agents serving its roles (FR-085); fix: delete {paths.Head} and run reins apply"
          | Some _ -> ()
          | None when hits |> List.exists (fun (_, p) -> PathSafety.isLink (Path.Combine(target, p.Replace('/', Path.DirectorySeparatorChar)))) ->
              let linkPath = hits |> List.map snd |> List.find (fun p -> PathSafety.isLink (Path.Combine(target, p.Replace('/', Path.DirectorySeparatorChar))))
              let tgt = PathSafety.linkTarget (Path.Combine(target, linkPath.Replace('/', Path.DirectorySeparatorChar))) |> Option.defaultValue "?"
              yield finding "V16" Warn $"user link {linkPath} -> {tgt}, not managed by the tool (left as is; never followed or written through)"
          | None when knownCatalog name ->
              yield
                  finding
                      "V16"
                      Warn
                      $"skill '{name}' in {csv paths} is a catalog skill this install does not use (its pack is not enabled, or the catalog retired it); fix: reins update removes a copy the tool made; a copy you edited is kept: give it a name of your own in its SKILL.md and run reins skills add {paths.Head}"
          | None ->
              if not (name.StartsWith("speckit-", StringComparison.Ordinal)) then
                  yield
                      finding
                          "V16"
                          Warn
                          $"skill '{name}' in {csv paths} is not declared in any skills.yml (hand-dropped?); the tool does not manage it; to declare and bind it run: reins skills add {paths.Head}"
      // A support folder may sit in both by its declared kind (used by user_command and run_only skills).
      let isSupport (name: string) =
          match Map.tryFind name byName with
          | Some es -> es |> List.exists (fun (e: SkillMeta.SkillEntry) -> e.Support)
          | None -> false
      for (name, agentPaths) in agentSkills |> List.groupBy fst |> List.sortWith (fun (a, _) (b, _) -> ord a b) do
          match hostHits |> List.filter (fun (n, _) -> n = name) with
          | [] -> ()
          | _ when isSupport name -> ()
          | hs ->
              yield
                  finding
                      "V16"
                      Fail
                      $"skill '{name}' is in both a host skill directory ({csv (hs |> List.map snd)}) and an agent folder ({csv (agentPaths |> List.map snd)}); a skill has one class (FR-084); fix: keep one copy and delete the other, then run reins apply" ]

let hostDirFindings (entries: SkillMeta.SkillEntry list) (target: string) : Finding list =
    hostDirFindingsWith (fun _ -> false) entries target

/// Shared folders other than the host skill directories (D5, FR-087 "any shared folder"): `.agents/modules/` and
/// `.agents/scripts/`. A module copy there is V10, a skill copy V16 (FAIL); other content the tool does not own is
/// a WARN. `.agents/scripts/lib/` and the stable script folders of the lock (`scriptFiles`: folder -> files) are the
/// tool's; a file in one of those that is not in the lock is reported too.
let sharedFolderFindings (entries: SkillMeta.SkillEntry list) (target: string) (scriptFiles: Map<string, Set<string>>) : Finding list =
    let byName = entries |> List.groupBy (fun (e: SkillMeta.SkillEntry) -> e.Name) |> Map.ofList
    let classify (dir: string) (name: string) =
        match Map.tryFind name byName with
        | Some(e :: _) when SkillMeta.isModule e -> Some "module"
        | Some(e :: _) when not e.Support -> Some "skill"
        | _ when File.Exists(Path.Combine(dir, "SKILL.md")) -> Some "skill"
        | _ -> None
    [ for shared in [ ".agents/modules"; ".agents/scripts" ] do
          let root = Path.Combine(target, shared.Replace('/', Path.DirectorySeparatorChar))
          for name in subDirNames root do
              let dir = Path.Combine(root, name)
              let rel = $"{shared}/{name}"
              let owned = shared = ".agents/scripts" && (name = "lib" || scriptFiles.ContainsKey name)
              match classify dir name with
              | Some "module" when not owned ->
                  yield finding "V10" Fail $"module '{name}' is in a shared folder ({rel}); modules live only in .agents/agents/<agent>/modules/; fix: delete {rel} and run reins apply"
              | Some _ when not owned ->
                  yield finding "V16" Fail $"skill copy '{name}' is in a shared folder ({rel}); a skill lives in .agents/skills/ (user_command) or in agent folders (run_only); fix: delete {rel} and run reins apply"
              | _ when not owned ->
                  yield finding "V16" Warn $"{rel} is not placed by the tool (not in .agents/placement.lock.json); kept, not deleted"
              | _ ->
                  match Map.tryFind name scriptFiles with
                  | Some files ->
                      let extra =
                          Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                          |> Array.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'))
                          |> Array.filter (fun f -> not (files.Contains f))
                          |> Array.sortWith ord
                          |> Array.toList
                      if not extra.IsEmpty then
                          let more = if extra.Length > 3 then $" (+{extra.Length - 3} more)" else ""
                          yield finding "V16" Warn $"{rel}: file(s) not placed by the tool (not in .agents/placement.lock.json): {csv (extra |> List.truncate 3)}{more}; kept, not deleted"
                  | None -> () ]

/// R15: a host link the sync makes (`.<host>/<kind>/<name> -> .../.agents/<kind>/<name>`) whose real path leaves the
/// project root (it was made, or copied, pointing into another checkout, or its `.agents` source is such a link). A
/// link of another shape is the user's (WARNed elsewhere, never followed).
let hostLinkFindings (target: string) : Finding list =
    let rootReal = try PathSafety.realPath target with _ -> Path.GetFullPath target
    [ for top in PathSafety.scanRoots do
          let t = Path.Combine(target, top)
          if Directory.Exists t && not (PathSafety.isLink t) then
              for kind in PathSafety.hostKinds do
                  let k = Path.Combine(t, kind)
                  if Directory.Exists k && not (PathSafety.isLink k) then
                      for e in Directory.GetFileSystemEntries k |> Array.sortWith ord do
                          if PathSafety.isLink e then
                              let raw = (try (match (if Directory.Exists e then DirectoryInfo(e) :> FileSystemInfo else FileInfo(e) :> FileSystemInfo).LinkTarget with null -> "" | x -> x) with _ -> "").Replace('\\', '/').TrimEnd('/')
                              let ours = raw.Contains($".agents/{kind}/") && not (raw.Substring(raw.LastIndexOf($".agents/{kind}/") + $".agents/{kind}/".Length).Contains("/"))
                              if ours then
                                  let real = try Some(PathSafety.realPath e) with _ -> None
                                  match real with
                                  | Some r when PathSafety.isUnder rootReal r -> ()
                                  | _ ->
                                      let rel = Path.GetRelativePath(target, e).Replace('\\', '/')
                                      let shown = defaultArg real "(a link loop)"
                                      yield finding "V16" Fail $"{rel} -> {raw} is a host link the sync manages, and it resolves outside the project ({shown}); fix: replace the link in .agents/{kind}/ with a real file, then run reins sync (the tool never writes through it)" ]

/// D6: agent folders hold real copies only; a link inside one could point into another agent's folder.
let agentFolderLinkFindings (target: string) : Finding list =
    let agentsDir = Path.Combine(target, ".agents", "agents")
    let isLink (p: string) =
        try
            let info: FileSystemInfo =
                if Directory.Exists p then DirectoryInfo(p) :> FileSystemInfo else FileInfo(p) :> FileSystemInfo
            not (isNull info.LinkTarget)
        with _ -> false
    let rec walk (dir: string) : string list =
        [ for p in Directory.GetFileSystemEntries dir |> Array.sortWith ord do
              if isLink p then yield p
              elif Directory.Exists p then yield! walk p ]
    [ for agent in subDirNames agentsDir do
          let dir = Path.Combine(agentsDir, agent)
          if isLink dir then
              yield finding "V16" Fail $".agents/agents/{agent} is a link; agent folders hold real copies only; fix: delete it and run reins apply"
          else
              for p in walk dir do
                  let rel = Path.GetRelativePath(target, p).Replace('\\', '/')
                  yield finding "V16" Fail $"{rel} is a link inside an agent folder; agent folders hold real copies only (a link can reach another agent's files); fix: delete it and run reins apply" ]

/// D8 and D12 for project skills: a `user_command` project skill whose SKILL.md has `applies_to` (FR-084), and a
/// bound project skill whose source folder is missing.
let projectSkillFindings (entries: SkillMeta.SkillEntry list) : Finding list =
    [ for e in entries |> List.filter (fun (e: SkillMeta.SkillEntry) -> e.Layer = "project") |> List.sortWith (fun a b -> ord a.Name b.Name) do
          match SkillMeta.missingProjectSource e with
          | Some msg -> yield finding "V16" Warn msg
          | None ->
              if e.Class = SkillMeta.classUserCommand && SkillMeta.hasAppliesTo (Path.Combine(e.SourceDir, "SKILL.md")) then
                  yield
                      finding
                          "V16"
                          Fail
                          $"project skill '{e.Name}' is user_command but .agents/custom/skills/{e.Name}/SKILL.md has applies_to (a module key; FR-084); fix: remove applies_to, or bind it per agent with reins skills remove {e.Name} and skills add <path> --roles a,b" ]

/// True when the frontmatter of a SKILL.md carries `disable-model-invocation: true`.
let hasMarker (text: string) : bool =
    let t = text.Replace("\r\n", "\n")
    if t.StartsWith("---\n", StringComparison.Ordinal) then
        let e = t.IndexOf("\n---", 4, StringComparison.Ordinal)
        e > 0 && Regex.IsMatch(t.Substring(4, e - 4), @"^disable-model-invocation:\s*true\s*$", RegexOptions.Multiline)
    else
        false

/// FR-086: a `user_command` skill carries the marker when `claude` is a host. A vendored skill listed in
/// `marker_exempt` (cannot be edited, FR-075) is a WARN. The installed copy is checked when present, else the source.
let markerFindings (catalog: string) (target: string) (entries: SkillMeta.SkillEntry list) (markerExempt: string list) : Finding list =
    [ for e in entries |> List.sortWith (fun (a: SkillMeta.SkillEntry) b -> ord a.Name b.Name) do
          if e.Class = SkillMeta.classUserCommand && not (SkillMeta.isModule e) && not e.Support && e.Apply then
              let installed = Path.Combine(target, ".agents", "skills", e.Name, "SKILL.md")
              let file = if File.Exists installed then installed else Path.Combine(e.SourceDir, "SKILL.md")
              if File.Exists file && not (hasMarker (try File.ReadAllText file with _ -> "")) then
                  let shown =
                      if file.StartsWith(target, StringComparison.Ordinal) then Path.GetRelativePath(target, file).Replace('\\', '/')
                      else Placement.sourceRel catalog file
                  if e.Layer = "vendored" && List.contains e.Name markerExempt then
                      yield
                          finding
                              "V16"
                              Warn
                              $"vendored user_command skill '{e.Name}' ({shown}) has no `disable-model-invocation: true` marker; allowed by marker_exempt in core/vendored.yml (vendored files stay verbatim, FR-075)"
                  elif e.Layer = "vendored" then
                      yield
                          finding
                              "V16"
                              Fail
                              $"vendored user_command skill '{e.Name}' ({shown}) has no `disable-model-invocation: true` marker; vendored files cannot be edited: add '{e.Name}' to marker_exempt in core/vendored.yml"
                  else
                      yield
                          finding
                              "V16"
                              Fail
                              $"user_command skill '{e.Name}' ({shown}) lacks `disable-model-invocation: true` in its frontmatter (host claude); fix: add that line to the frontmatter" ]

/// V10: per agent `modules/INDEX.md` exists and lists exactly the modules the agent declares.
let indexFindings (target: string) (expected: Placement.Item list) : Finding list =
    let agents = expected |> List.map (fun (i: Placement.Item) -> i.Agent) |> List.filter (fun a -> a <> "") |> List.distinct |> List.sort
    [ for agent in agents do
          let mine = expected |> List.filter (fun (i: Placement.Item) -> i.Agent = agent)
          let modules = mine |> List.filter (fun i -> i.Kind = Placement.kindModule) |> List.map (fun i -> i.Name)
          let rel = $".agents/agents/{agent}/modules/INDEX.md"
          let file = Path.Combine(target, ".agents", "agents", agent, "modules", "INDEX.md")
          if File.Exists file then
              let listed = ModuleIndex.moduleNames (File.ReadAllText file)
              let shown (xs: string list) =
                  csv (xs |> List.truncate 4) + (if xs.Length > 4 then $" (+{xs.Length - 4} more)" else "")
              match modules |> List.filter (fun m -> not (List.contains m listed)) with
              | [] -> ()
              | missing -> yield finding "V10" Fail $"{rel}: module(s) not listed: {shown missing}; fix: reins apply regenerates the index"
              match listed |> List.filter (fun m -> not (List.contains m modules)) with
              | [] -> ()
              | extra ->
                  yield finding "V10" Fail $"{rel}: lists module(s) that agent '{agent}' does not declare: {shown extra}; fix: reins apply regenerates the index"
          elif not mine.IsEmpty then
              yield finding "V10" Fail $"{rel} is missing; fix: reins apply" ]

/// V11 (increment C): `## <pack> overlay` sections no longer exist in `.agents/agents/*.md` (they are modules).
/// Agent definition folders V11 reads: `.agents/agents/` and the host agent folders (D2), deduplicated by the
/// resolved file (a host link to `.agents/agents/x.md` is the same file).
let v11Dirs = [ ".agents/agents"; ".claude/agents"; ".cursor/agents"; ".windsurf/agents" ]

let v11Hits (target: string) (packNames: string list) : (string * int * string) list =
    let resolve (p: string) =
        try
            match FileInfo(p).ResolveLinkTarget(true) with
            | null -> Path.GetFullPath p
            | t -> Path.GetFullPath t.FullName
        with _ -> Path.GetFullPath p
    let files =
        [ for rel in v11Dirs do
              let dir = Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar))
              if Directory.Exists dir then
                  for file in Directory.GetFiles(dir, "*.md") |> Array.sortWith ord do
                      yield $"{rel}/{Path.GetFileName(file)}", file ]
        |> List.distinctBy (fun (_, f) -> resolve f)
    if files.IsEmpty then
        []
    else
        [ for (shown, file) in files do
              let lines = try File.ReadAllLines file with _ -> [||]
              let mutable fenced = false
              for i in 0 .. lines.Length - 1 do
                  let t = lines[i].Trim()
                  if t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal) then
                      fenced <- not fenced
                  elif not fenced then
                      match packNames |> List.tryFind (fun p -> t = $"## {p} overlay") with
                      | Some p -> yield shown, i + 1, p
                      | None -> () ]

let v11Findings (target: string) (packNames: string list) : Finding list =
    match v11Hits target packNames with
    | [] -> [ finding "V11" Pass "no `## <pack> overlay` section in .agents/agents/*.md or the host agent folders (pack overlays are modules since increment C)" ]
    | hits ->
        [ for (f, line, pack) in hits ->
              finding "V11" Fail $"{f}:{line} has a `## {pack} overlay` section; pack overlays are modules now; fix: reins apply (or update) migrates it, keeping your own text in .agents/instructions/" ]

let private catalogPackNames (catalog: string) (enabled: string list) : string list =
    let packsDir = Path.Combine(catalog, "packs")
    (subDirNames packsDir @ enabled) |> List.distinct

/// V10 and V16 for one target. `b` is the live registry build; placement is compared with the lock only once
/// `apply` has written `.agents/placement.lock.json` (before that one WARN says so).
let skillLayoutFindings (catalog: string) (target: string) (b: Roles.RegistryBuild) (markerOn: bool) : Finding list =
    let entries = b.Skills
    let lockFile = Placement.lockPath target
    let placement =
        if not (File.Exists lockFile) then
            [ finding "V16" Warn "per-agent placement not checked: .agents/placement.lock.json is missing; fix: reins apply" ]
        else
            let expected = Placement.expected catalog entries b.Resolution Placement.hashFiles
            let lock = Placement.readLock lockFile
            let keep (i: Placement.Item) = i.Kind = Placement.kindSkill || i.Kind = Placement.kindModule || i.Kind = Placement.kindSupport
            let agentsDir = Path.Combine(target, ".agents", "agents")
            let disk =
                Placement.scanDisk agentsDir
                |> Map.filter (fun p _ -> not (p.EndsWith("/modules/INDEX.md", StringComparison.Ordinal)))
            let actions = Placement.plan (expected |> List.filter keep) { Entries = lock.Entries |> List.filter keep } disk
            let moduleNames = entries |> List.filter SkillMeta.isModule |> List.map (fun e -> e.Name) |> Set.ofList
            placementFindings (fun n -> moduleNames.Contains n) actions @ indexFindings target expected
    let markers =
        if markerOn then
            let exempt =
                match Vendored.load (Vendored.manifestPath catalog) with
                | Result.Ok m -> m.MarkerExempt
                | Result.Error _ -> []
            markerFindings catalog target entries exempt
        else
            []
    let known = History.knownSkillNames catalog (History.load catalog)
    let scriptFiles =
        if File.Exists lockFile then
            (Placement.readLock lockFile).Entries
            |> List.filter (fun i -> i.Kind = Placement.kindScript)
            |> List.groupBy (fun i -> i.Name)
            |> List.map (fun (n, its) -> n, its |> List.collect (fun i -> i.Files |> Map.toList |> List.map fst) |> Set.ofList)
            |> Map.ofList
        else
            Map.empty
    placement
    @ hostDirFindingsWith known.Contains entries target
    @ sharedFolderFindings entries target scriptFiles
    @ agentFolderLinkFindings target
    @ hostLinkFindings target
    @ projectSkillFindings entries
    @ markers

// ---------------------------------------------------------------------------
// V17: always-loaded cap (FR-081, SC-024)
// ---------------------------------------------------------------------------

let v17Findings (caps: Footprint.Caps) (row: Footprint.Row) : Finding list =
    match caps.AlwaysCapBytes with
    | None -> [ finding "V17" Warn "skipped: core/footprint.yml has no always_loaded.cap_bytes (catalog predates C)" ]
    | Some cap ->
        let baseline = defaultArg caps.AlwaysBaselineBytes cap
        let limit = min (int64 cap) (int64 baseline)
        if row.Bytes > limit then
            let which = if row.Bytes > int64 cap then $"cap {cap}" else $"baseline {baseline}"
            [ finding
                  "V17"
                  Fail
                  $"always-loaded text is {row.Bytes} bytes (~{row.EstTokens} tokens), over {which} bytes (core/footprint.yml always_loaded); fix: set `alwaysApply: false` on a rule in .agents/rules/ or shorten skill descriptions in .agents/skills/ (cap and baseline: SC-024)" ]
        else
            [ finding "V17" Pass $"always-loaded text {row.Bytes} bytes (~{row.EstTokens} tokens) within cap {cap} and baseline {baseline}" ]

// ---------------------------------------------------------------------------
// V18: vendored skills (FR-075 to FR-079, SC-023); offline, reads the status cache only
// ---------------------------------------------------------------------------

/// Installed copies of vendored skills: host skill directories and agent folders (a link resolves to one path).
let vendoredCopies (target: string) (names: string list) : (string * string) list =
    let agentsDir = Path.Combine(target, ".agents", "agents")
    let dirs =
        [ for rel in hostSkillDirs do
              yield Path.Combine(target, rel.Replace('/', Path.DirectorySeparatorChar))
          for agent in subDirNames agentsDir do
              yield Path.Combine(agentsDir, agent, "skills") ]
    [ for d in dirs do
          for name in names do
              let p = Path.Combine(d, name)
              if Directory.Exists p then
                  yield name, p ]
    |> List.distinctBy (fun (_, p) ->
        try
            match Directory.ResolveLinkTarget(p, true) with
            | null -> Path.GetFullPath p
            | t -> t.FullName
        with _ -> Path.GetFullPath p)

let v18Findings (catalog: string) (target: string) (now: DateTimeOffset) : Finding list =
    let path = Vendored.manifestPath catalog
    if not (File.Exists path) then
        [ finding "V18" Warn "skipped: core/vendored.yml not in catalog (catalog predates C)" ]
    else
        match Vendored.load path with
        | Result.Error e -> [ finding "V18" Fail e ]
        | Result.Ok m ->
            let installable = Vendored.allSkills m |> List.filter (fun s -> s.Install)
            let names = installable |> List.map (fun s -> s.Name)
            let catalogDirs = names |> List.map (fun n -> n, Path.Combine(catalog, "core", "skills", n))
            let copies = vendoredCopies target names
            let relCopy (e: string) =
                e.Replace(target + string Path.DirectorySeparatorChar, "").Replace(target.Replace('\\', '/') + "/", "")
            let errors =
                [ for e in Vendored.catalogHashErrors catalog m ->
                      $"{e}; fix: restore the file from its pinned upstream version (core/vendored.yml)"
                  for e in Vendored.licenceErrors m catalogDirs ->
                      $"{e}; fix: restore the licence file from the pinned upstream version"
                  for e in Vendored.copyHashErrors m copies ->
                      $"{relCopy e}; fix: delete the copy and run reins apply (never edit vendored files)"
                  for e in Vendored.licenceErrors m copies ->
                      $"{relCopy e}; fix: restore the licence file from the catalog copy (core/skills/<skill>/) or delete the copy and run reins apply" ]
            let warns = Vendored.statusWarnings m (Vendored.readStatus (Vendored.statusPath target)) now
            let fails = errors |> List.map (fun e -> finding "V18" Fail e)
            let warnFindings = warns |> List.map (fun w -> finding "V18" Warn w)
            if fails.IsEmpty && warnFindings.IsEmpty then
                [ finding "V18" Pass $"{Vendored.allSkills m |> List.sumBy (fun s -> s.Files.Length)} vendored file(s) in the catalog and {copies.Length} installed copy(ies) match core/vendored.yml; licence present; pin status within {m.MaxPinAgeDays} days" ]
            elif fails.IsEmpty then
                finding "V18" Pass $"vendored files and {copies.Length} installed copy(ies) match core/vendored.yml; licence present" :: warnFindings
            else
                fails @ warnFindings

// ---------------------------------------------------------------------------
// Run
// ---------------------------------------------------------------------------

/// Spec 014 FR-062 (E1): the project's languages with no `map` and no `query` coverage. WARN, never FAIL: the agents
/// work in a labelled degraded mode there. `available` says a provider's program is on PATH.
let coverageFindings (project: string) (catalog: string) (available: string -> bool) : Finding list =
    let cfg, problems = CodeMap.readConfigChecked project
    let bad = problems |> List.map (fun p -> finding "coverage" Warn p)
    let langs = CodeMap.projectLanguages project
    if langs.IsEmpty then bad @ [ finding "coverage" Pass "no source language detected in the project files" ]
    else
        let rows = CodeMap.coverage cfg langs (CodeMap.toolLanguages catalog) available
        let gaps = rows |> List.filter (fun r -> r.Layers.IsEmpty)
        let gapFindings =
            gaps
            |> List.map (fun r ->
                finding "coverage" Warn $"language {r.Language} ({r.Files} file(s)) has no map and no query coverage; agents work in labelled degraded mode (fallback search, cited as evidence). Install a provider that covers it: codebase-memory-mcp (map) or serena (query), see `reins tools check`")
        let covered = rows |> List.filter (fun r -> not r.Layers.IsEmpty) |> List.map (fun r -> r.Language + ": " + String.Join("+", r.Layers))
        bad @ gapFindings @ (if covered.IsEmpty then [] else [ finding "coverage" Pass ("covered: " + String.Join("; ", covered)) ])

/// Spec 020 FR-036: a limit that is written wrong warns about nothing, so it is said here. Without limits nothing is printed.
let usageLimitFindings (target: string) : Finding list =
    let limits, problems = UsageLimits.limitsOf (Settings.tryParseObject (Repos.manifestPath target))
    match problems with
    | [] when limits = UsageLimits.noLimits -> []
    | [] -> [ finding "usage" Pass "usage.limits: a session over its limit is warned about, nothing is stopped" ]
    | wrong -> wrong |> List.map (fun p -> finding "usage" Warn $"{p}; fix: usage.limits in pipeline.manifest.json")

/// Spec 025 FR-001. Without the key, or with false, nothing is printed.
let laneOnlyFindings (target: string) : Finding list =
    match Settings.tryParseObject (Repos.manifestPath target) |> Option.map Settings.laneOnlyOf with
    | Some(_, Some wrong) -> [ finding "lane-only" Fail $"{wrong}; fix: reins lane-only on, or off" ]
    | Some(true, None) -> [ finding "lane-only" Pass "every change of an agent goes through a lane; the human frees a chat" ]
    | _ -> []

/// Spec 022 step 5: the plugin for Claude Code and the canvas for Copilot, which are of the user and not of the project. Without their folders there is nothing to say.
let chatPluginFindings () : Finding list =
    ChatPlugin.kits
    |> List.choose (fun kit ->
        match ChatPlugin.differences kit with
        | None -> None
        | Some [] -> Some(finding "plugin" Pass $"{kit.Name} is the one this reins ships")
        | Some names -> Some(finding "plugin" Warn $"{kit.Name} in {kit.Folder()} is another one than this reins ships ({csv names}). Its code runs in every chat; {kit.Command} writes it anew"))

/// Spec 021 FR-004: the repo table of the workspace. FAIL per problem of the table, WARN per repo
/// without a test command of its own and per git repository below the workspace that is not listed. Without a table there is nothing to check and nothing is printed.
let repoFindings (target: string) : Finding list =
    let table = Repos.load target
    if table.Repos.IsEmpty && table.Problems.IsEmpty then []
    else
        let problems = table.Problems |> List.map (fun p -> finding "repos" Fail $"{p.Message}; fix: workspace.repos in pipeline.manifest.json (reins repos list shows the table)")
        let unlisted =
            Repos.unlisted target table.Repos (Repos.detect target)
            |> List.map (fun p -> finding "repos" Warn $"git repository {p} is not in the repo table; list it: reins repos add \"{p}\"")
        let packs = Repos.packProblems target table.Repos |> List.map (fun p -> finding "repos" Fail p.Message)
        let untested = Repos.testWarnings table.Repos |> List.map (fun p -> finding "repos" Warn p.Message)
        let unlisted = packs @ untested @ unlisted
        if problems.IsEmpty then
            finding "repos" Pass $"{table.Repos.Length} listed repo(s) ({csv (table.Repos |> List.map (fun r -> r.Id))}): each path is a git repository inside the workspace, or a link to one outside it" :: unlisted
        else
            problems @ unlisted

/// T021: data findings of the tools check: a tool that can be `required` with no build for a supported OS FAILs.
let toolsStaticFindings (reqs: Tools.Requirements) : Finding list =
    match Tools.staticErrors reqs with
    | [] -> [ finding "tools" Pass $"{reqs.Tools.Length} tool requirement(s); every tool that can be required has a build for {csv reqs.SupportedPlatforms}" ]
    | errs -> errs |> List.map (finding "tools" Fail)

let printFinding (f: Finding) =
    let tag =
        match f.Severity with
        | Pass -> "OK  "
        | Warn -> "WARN"
        | Fail -> "FAIL"
    printfn "%s %-5s %s" tag f.Check f.Message

/// Spec 011: every host's Spec Kit commands hold the text of the catalog's presets. Reads files only. The presets of the
/// tracker are a FAIL: without their text `tasks.md` is written by hand and the issues are never made. A text that a preset
/// or a file of the user replaces is a WARN: they chose it, and `reins update` leaves it so. `hasSpecify`: the CLI is on PATH.
let speckitPresetFindingsWith (hasSpecify: bool) (catalog: string) (target: string) (hosts: string list) : Finding list =
    let check = "speckit-presets"
    let packages = SpecKitPackages.defaultPackagesFile catalog
    if not (File.Exists packages && SpecKitReady.specKitEnabled target && SpecKitReady.isInitialized target) then
        []
    else
        let keys = hosts |> List.filter SpecKitReady.hasIntegration |> List.map SpecKitReady.integrationKey |> List.distinct
        let entries = SpecKitPackages.loadPackageFile packages
        let install = if hasSpecify then "" else "install the Spec Kit CLI `specify` first (reins tools check shows how), then "
        let off =
            [ for e in SpecKitPackages.disabledPresets target entries ->
                  finding
                      check
                      (if e.AppliesIf.IsSome then Fail else Warn)
                      $"Spec Kit preset {e.Id} is disabled in this project. The commands get no text from it when they are written again; until then its text can still be in them. To use it: {install}specify preset enable {e.Id}, then run: reins update" ]
        match SpecKitPackages.commandGaps catalog target entries keys with
        | _ when keys.IsEmpty -> []
        | [] when not off.IsEmpty -> off
        | [] -> [ finding check Pass $"the Spec Kit commands of {csv keys} hold the text of the presets that apply to this project" ]
        | gaps ->
            let installed = SpecKitReady.installedIntegrations target
            let tried = hasSpecify && SpecKitPackages.rewriteDidNotHelp catalog target entries gaps
            let advice (g: SpecKitPackages.CommandGap) =
                if tried then SpecKitPackages.notHelpedText g
                elif hasSpecify && not (List.contains g.Integration installed) then
                    $"Spec Kit has no record of this host (.specify/integration.json), so reins update cannot repair it; run: specify integration install {g.Integration} --force, then reins update"
                else $"{install}repair it with: reins update"
            off
            @ [ for text in SpecKitPackages.hiddenTexts entries gaps ->
                    finding check Warn (if hasSpecify then text else text + ". For that, install the Spec Kit CLI `specify` first (reins tools check shows how)") ]
            @ [ for g in gaps do
                    if g.HiddenBy.IsNone then
                        yield finding check (if g.Conditional then Fail else Warn) $"{SpecKitPackages.gapText g}; {advice g}" ]

let speckitPresetFindings (catalog: string) (target: string) (hosts: string list) : Finding list =
    speckitPresetFindingsWith (Tools.resolveExecutable "specify").IsSome catalog target hosts

/// Run the increment-A checks for `target`; prints findings, the footprint table and the tool table.
/// Returns the number of FAIL findings.
let run (target: string) : int =
    let catalog = resolveTargetHome target
    let packs = manifestPacks target
    let enabled, disabled = enabledAgents target
    printfn "=== reins checks (registries, footprint, tools) @ %s ===" target
    printfn "INFO  catalog: %s; packs: %s" catalog (if packs.IsEmpty then "none" else csv packs)
    let findings = ResizeArray<Finding>()
    let add f =
        findings.Add(f)
        printFinding f
    // V1-V5, V14 from live discovery (YAML), so the result holds before and after apply.
    let b = Roles.build catalog target packs enabled disabled
    let byCheck = b.Errors |> List.groupBy classify |> Map.ofList
    let report (check: string) (okText: string) =
        match Map.tryFind check byCheck with
        | Some errs -> for e in errs do add (finding check Fail e)
        | None -> add (finding check Pass okText)
    report "V1" $"lane packages: {b.Discovery.Lanes.Length} resolved ({csv (b.Discovery.Lanes |> List.map (fun l -> l.Lane))}); no missing lane.yml field (packages with V14 errors are not resolved)"
    report "V2" "no duplicate lane id within a layer"
    report "V3" $"{b.Resolution.Agents.Length} enabled agent(s) declare roles from the vocabulary"
    // R9: a project agent without `roles:` is a WARN (treated as roles: []), not a FAIL.
    for e in Map.tryFind "V3warn" byCheck |> Option.defaultValue [] do
        add (finding "V3" Warn e)
    report "V4" "no same-layer role tie"
    report "V5" (
        let steps = b.Discovery.Lanes |> List.sumBy (fun l -> l.StepRoles.Length)
        let routing = b.Resolution.Roles |> List.map (fun (r, a) -> r + "->" + a.Name) |> csv
        $"{steps} lane step role(s) fulfilled ({routing})")
    report "V14" "lane budgets keys known, values positive"
    report "tier" "role tiers valid (core/roles.yml tiers, manifest orchestration.tiers)"
    for f in modelChoiceFindings target do add f
    let manifestNode = Settings.tryParseObject (Path.Combine(target, "pipeline.manifest.json"))
    for f in hostFindings manifestNode (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString) do add f
    for f in sessionFindings target manifestNode (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString) (Map.tryFind "hosts" byCheck |> Option.defaultValue []) do add f
    for f in Settings.unreadableHooks (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString) target do
        add (finding "hosts" Warn $"{f}, so which hooks are in it is not known; fix: correct the file")
    for f in attestFindings target manifestNode (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString) do add f
    for f in secretFindings target (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString) do add f
    for f in repoFindings target do add f
    for f in usageLimitFindings target do add f
    for f in laneOnlyFindings target do add f
    for f in speckitPresetFindings catalog target (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString) do add f
    if hasDispatchKey manifestNode then
        printfn "INFO  pipeline.manifest.json orchestration.dispatch is ignored since D: every lane runs on agent steps (the key can be deleted)"
    for f in v8Findings catalog target b.Discovery.Lanes do add f
    for f in v9Findings b.Discovery.Lanes do add f
    for f in ownerFindings catalog b.Discovery.Lanes do add f
    // I4: a project lane package that overrides a catalog lane id is allowed; it passes the same lane check.
    // Q8: a pack lane with a core lane's id overrides it too, and is named the same way. Shown only when the package
    // passes; a failing package has its FAILs instead (Q14).
    for l in b.Discovery.Lanes |> List.filter (fun l -> l.Layer <> Core) do
        match b.Discovery.Packages |> List.tryFind (fun p -> p.Lane = l.Lane && p.Layer <> l.Layer && (p.Layer = Core || l.Layer = Project)) with
        | Some p when (lanePackageProblems true l).IsEmpty ->
            printfn "INFO  %s lane package %s overrides the %s lane '%s' (it passes the same lane check, I4)" (layerName l.Layer) (laneSourceShown l) (layerName p.Layer) l.Lane
        | _ -> ()
    let served = b.Resolution.Roles |> List.map fst |> Set.ofList
    for f in v9OverlayFindings catalog target packs b.Discovery.Lanes served do add f
    for f in v9InstalledFindings target b.Discovery.Lanes do add f
    for f in v12Findings (LaneDocs.docCatalog (fun _ -> catalog) target) do add f
    // V10, V11, V16: modules and skill placement (increment C).
    let errorsOf check = Map.tryFind check byCheck |> Option.defaultValue []
    let layout =
        skillLayoutFindings catalog target b (HostDetect.hostsFromManifest target |> List.map HostDetect.hostToString |> List.contains "claude")
    let v10 =
        [ for e in errorsOf "V10" -> finding "V10" Fail (enrichModuleError catalog b.Skills e) ]
        @ (layout |> List.filter (fun f -> f.Check = "V10"))
    let v16 =
        [ for e in errorsOf "V16" -> finding "V16" Fail (enrichSkillError e) ]
        @ (layout |> List.filter (fun f -> f.Check = "V16"))
    let modules = b.Skills |> List.filter SkillMeta.isModule
    let runOnly = b.Skills |> List.filter (fun e -> e.Class = SkillMeta.classRunOnly && not (SkillMeta.isModule e))
    if v10.IsEmpty then
        add (finding "V10" Pass $"{modules.Length} module(s): frontmatter valid; copies equal the catalog source, only in the folders of declaring agents, listed in each modules/INDEX.md")
    else
        for f in v10 do add f
    if v16.IsEmpty then
        add (finding "V16" Pass $"{runOnly.Length} run_only skill(s) placed only in agent folders; every skill has one class and a role binding; no hand-added file")
    else
        for f in v16 do add f
    for f in v11Findings target (catalogPackNames catalog packs) do add f
    match Map.tryFind "registry" byCheck with
    | Some errs -> for e in errs do add (finding "registry" Fail e)
    | None -> ()
    if b.Discovery.Lanes.IsEmpty then
        add (finding "V1" Fail $"no lane package resolved (catalog {catalog}: core/workflows/*/lane.yml)")
    printfn
        "INFO  .agents/registry.json: %s"
        (if File.Exists(registryPath target) then "present (written by apply/update)" else "missing — run reins apply")
    // V6
    match Roles.speckitVerified catalog with
    | None -> add (finding "V6" Warn "speckit_verified {min,max} not declared in speckit-tools/packages.yml")
    | Some(lo, hi) ->
        match SpecKitReady.cliVersion () with
        | None -> add (finding "V6" Warn $"specify --version unavailable; cannot compare with speckit_verified {lo}..{hi}")
        | Some v ->
            match SpecKitReady.versionInRange v lo hi with
            | Result.Ok true -> add (finding "V6" Pass $"specify {v} inside speckit_verified {lo}..{hi}")
            | Result.Ok false -> add (finding "V6" Warn $"specify {v} outside speckit_verified {lo}..{hi} (unverified Spec Kit version)")
            | Result.Error e -> add (finding "V6" Warn e)
    // V7
    match literalListHits target b.Discovery.Lanes with
    | [] -> add (finding "V7" Pass "no literal lane-id list in .agents/ scripts, agents, skills")
    | hits ->
        let files = hits |> List.map (fun (f, _, _) -> f) |> List.distinct
        add (finding "V7" literalLaneListSeverity $"literal lane-id list in {files.Length} file(s), {hits.Length} line(s); read ids from .agents/registry.json (reins lanes)")
        for (f, line, _) in hits |> List.truncate 12 do
            printfn "            %s:%d" f line
        if hits.Length > 12 then printfn "            … %d more" (hits.Length - 12)
    // V15
    match Footprint.loadCaps catalog with
    | Error e when not (File.Exists(Footprint.footprintPath catalog)) ->
        add (finding "V15" Warn $"skipped: {e} (catalog predates 014)")
    | Error e -> add (finding "V15" Fail e)
    | Ok caps ->
        let rows = Footprint.compute catalog target caps b
        printfn "INFO  V15 static footprint (lines, est_tokens = bytes/4):"
        Footprint.printTable caps rows
        match rows |> List.filter Footprint.isOver with
        | [] -> add (finding "V15" Pass $"kernel cap {caps.KernelCap}, agent definition cap {caps.AgentCap}: all within")
        | over ->
            for r in over do
                add (finding "V15" Fail $"{Footprint.kindName r.Kind} '{r.Name}' {r.Path} has {r.Lines} lines, cap {r.Cap.Value} (core/footprint.yml)")
        match rows |> List.tryFind (fun r -> r.Kind = Footprint.AlwaysLoaded) with
        | Some r -> for f in v17Findings caps r do add f
        | None -> ()
    for f in v18Findings catalog target DateTimeOffset.UtcNow do add f
    // Tools: data checks FAIL, machine status WARN.
    if not (File.Exists(Path.Combine(catalog, "core", "tools.yml"))) then
        add (finding "tools" Warn "skipped: core/tools.yml not in catalog (catalog predates 014)")
    else
        let reqs = Tools.load catalog packs target
        for f in toolsStaticFindings reqs do add f
        // A health check: every probe runs (the probe-result cache is refreshed, never served).
        let report = Tools.runWith Tools.Refresh catalog packs target Tools.emptyContext
        Tools.writeStatus target report
        Tools.printTable report
        for t in report.Results |> List.filter (fun t -> t.Status <> Tools.Ok) do
            let detail = match t.Detail with Some d -> " (" + d + ")" | None -> ""
            add (
                finding
                    "tools"
                    Warn
                    $"{Tools.needName t.Need} tool '{t.Id}' is {Tools.statusName t.Status}{detail} — `reins tools check` exits 1 for required tools"
            )
    // FR-062: language coverage of the code-intelligence layers
    if File.Exists(Path.Combine(catalog, "core", "tools.yml")) then
        for f in coverageFindings target catalog (fun id -> (Tools.resolveExecutable id).IsSome) do add f
    for f in chatPluginFindings () do add f
    // FR-065
    match loadRules catalog with
    | None -> add (finding "FR065" Warn "skipped: core/enforcement.yml not in catalog (catalog predates 014)")
    | Some(Error e) -> add (finding "FR065" Fail e)
    | Some(Ok rules) ->
        printfn "INFO  mandatory rules and enforcement points (FR-065):"
        for l in enforcementRows rules do printfn "%s" l
        printfn "INFO  enforcement summary (SC-021):"
        for l in enforcementSummary rules do printfn "%s" l
        match ruleFindings rules with
        | [] -> add (finding "FR065" Pass $"{rules.Length} mandatory rule(s), each with an enforcement value and (unless instruction) an enforcement point")
        | fs -> for f in fs do add f
    let fails = findings |> Seq.filter (fun f -> f.Severity = Fail) |> Seq.length
    let warns = findings |> Seq.filter (fun f -> f.Severity = Warn) |> Seq.length
    printfn "--- checks: %d fail, %d warn ---" fails warns
    fails
