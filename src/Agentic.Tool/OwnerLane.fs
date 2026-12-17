module Agentic.Tool.OwnerLane

// Spec 017 FR-022 (T023, T025): which lanes have a feature owner, and the owner steps a lane with one carries.
// The lane list and the four gates come from `<catalog>/core/feature-owner.yml`; nothing here names a lane.

open System
open System.IO
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

type Rules =
    { Mandatory: string list
      Absent: string list
      /// gate name -> id of the gate step it precedes, in file order
      Gates: (string * string) list }

let rulesPath (catalog: string) = Path.Combine(catalog, "core", "feature-owner.yml")

let private names (m: YamlMappingNode) (key: string) =
    match trySequence m key with
    | Some s -> s.Children |> Seq.map scalarText |> Seq.filter (fun x -> x <> "") |> Seq.toList
    | None -> []

/// None when the catalog has no file (a catalog that predates 017 E); Error when it does not parse.
let loadRules (catalog: string) : Result<Rules, string> option =
    let p = rulesPath catalog
    if not (File.Exists p) then
        None
    else
        match loadYamlRoot p with
        | Error e -> Some(Error $"core/feature-owner.yml does not parse: {e}")
        | Ok root ->
            let gates =
                match tryMapping root "gates" with
                | Some g -> [ for KeyValue(k, v) in g.Children -> scalarText k, scalarText v ]
                | None -> []
            if gates.IsEmpty then
                Some(Error "core/feature-owner.yml: missing field 'gates' (gate name: gate step id)")
            else
                Some(Ok { Mandatory = names root "mandatory"; Absent = names root "absent"; Gates = gates })

let private steps (root: YamlMappingNode) : YamlMappingNode list =
    match trySequence root "steps" with
    | Some s -> [ for c in s.Children do match c with :? YamlMappingNode as m -> yield m | _ -> () ]
    | None -> []

let rec private everyStep (items: YamlMappingNode list) : YamlMappingNode list =
    [ for m in items do
          yield m
          for key in [ "steps"; "then"; "else" ] do
              match trySequence m key with
              | Some s -> yield! everyStep [ for c in s.Children do match c with :? YamlMappingNode as x -> yield x | _ -> () ]
              | None -> ()
          match tryMapping m "step" with
          | Some inner -> yield! everyStep [ inner ]
          | None -> () ]

let private idOf (m: YamlMappingNode) = defaultArg (tryScalar m "id") ""

/// The lane rule (pure): the declared `feature_owner` against the catalog rules, and the owner steps against the flag.
let laneProblems (rules: Rules) (laneId: string) (featureOwner: bool) (root: YamlMappingNode) : string list =
    let top = steps root
    let ownerSteps = everyStep top |> List.filter (fun m -> tryScalar m "role" = Some "owner")
    let topIds = top |> List.map idOf
    [ if List.contains laneId rules.Mandatory && not featureOwner then
          yield $"lane '{laneId}' must declare feature_owner: true; the feature owner is mandatory in it (spec 017 FR-022, core/feature-owner.yml)"
      if List.contains laneId rules.Absent && featureOwner then
          yield $"lane '{laneId}' must declare feature_owner: false; it has no feature owner (spec 017 FR-022, core/feature-owner.yml)"
      if not featureOwner then
          for m in ownerSteps do
              yield $"step '{idOf m}' has role owner but the lane declares no feature_owner: true"
      else
          let known = rules.Gates |> List.map fst
          let knownText = String.Join(", ", known)
          for m in ownerSteps do
              if not (List.contains (idOf m) topIds) then
                  yield $"owner step '{idOf m}' is inside an if, loop or fan-out; an owner step is a top-level step so it cannot be skipped"
              match tryScalar m "owner_gate" with
              | None -> yield $"owner step '{idOf m}' has no owner_gate (one of {knownText})"
              | Some g when not (List.contains g known) ->
                  yield $"owner step '{idOf m}' has owner_gate '{g}', not one of {knownText}"
              | Some _ -> ()
          for (gate, gateStep) in rules.Gates do
              match List.tryFindIndex (fun id -> id = gateStep) topIds with
              | None -> yield $"the lane declares feature_owner: true but has no top-level gate '{gateStep}' (owner gate '{gate}')"
              | Some gi ->
                  let before =
                      top |> List.indexed
                      |> List.exists (fun (i, m) -> i < gi && tryScalar m "role" = Some "owner" && tryScalar m "owner_gate" = Some gate && tryScalar m "type" = Some "agent")
                  if not before then
                      yield $"no owner step (type: agent, role: owner, owner_gate: {gate}) before gate '{gateStep}'; the owner assesses at the four gates (spec 017 FR-017, Q-R11)" ]

/// The gate name an owner step assesses, read from the step of a workflow.
let ownerGateOf (step: YamlMappingNode) : string option = tryScalar step "owner_gate"
