module Agentic.Tool.LaneOverlays

// Pack lane overlays (spec 014 T098, FR-019). Spec Kit 0.16.4 composes workflow overlays at run time
// (`specify_cli/workflows/overlays/`): one YAML file per overlay in `.specify/workflows/overlays/<workflow-id>/`,
// `{id, extends, priority (default 10, lower wins), enabled, edits[]}` with `insert_before`, `insert_after`,
// `replace` and `remove` on base step ids. `specify workflow resolve <id>` prints each step's source as `base` or
// `project:<overlay-id>`; the engine has only that one overlay tier, so a pack overlay is attributed to its pack by
// its id, which must start with `<pack>-`.
//
// A pack ships `packs/<pack>/workflows/overlays/<workflow-id>/<overlay-id>.yml`; `apply` copies it to the engine
// folder. Lane discovery ignores that folder (it has no lane.yml). This module parses overlays and composes them the
// way the engine does, so `verify` V9 can check the resolved lane, not only the base file.

open System
open System.IO
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

/// The engine's overlay id grammar (`overlays/schema.py`).
let overlayIdPattern = Regex("^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", RegexOptions.Compiled)

let operations = [ "insert_after"; "insert_before"; "replace"; "remove" ]

type Edit =
    { Op: string
      Anchor: string
      Step: YamlMappingNode option }

type Overlay =
    { Id: string
      Extends: string
      Priority: int
      Enabled: bool
      Edits: Edit list
      /// Shown in messages: `packs/<pack>/workflows/overlays/<wf>/<file>` or `.specify/workflows/overlays/<wf>/<file>`.
      Source: string }

let private yamlFiles (dir: string) =
    if Directory.Exists dir then
        Directory.GetFiles(dir)
        |> Array.filter (fun f ->
            let e = Path.GetExtension(f).ToLowerInvariant()
            e = ".yml" || e = ".yaml")
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.toList
    else
        []

let private subDirs (dir: string) =
    if Directory.Exists dir then
        Directory.GetDirectories(dir) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) |> Array.toList
    else
        []

/// Overlay folder of a pack in the catalog.
let packOverlayRoot (catalog: string) (pack: string) = Path.Combine(catalog, "packs", pack, "workflows", "overlays")

/// Engine overlay folder of a project.
let installedOverlayRoot (target: string) = Path.Combine(target, ".specify", "workflows", "overlays")

/// `(workflow id, file)` of every overlay file under an overlay root (`<root>/<workflow-id>/*.yml`).
let overlayFiles (root: string) : (string * string) list =
    [ for d in subDirs root do
          for f in yamlFiles d do
              yield Path.GetFileName(d), f ]

// ---------------------------------------------------------------------------
// YAML 1.1 typing of plain scalars (the engine loads overlays with PyYAML `safe_load`)
// ---------------------------------------------------------------------------

let private yamlNull = set [ ""; "~"; "null"; "Null"; "NULL" ]
let private yamlTrue = set [ "yes"; "Yes"; "YES"; "true"; "True"; "TRUE"; "on"; "On"; "ON" ]
let private yamlFalse = set [ "no"; "No"; "NO"; "false"; "False"; "FALSE"; "off"; "Off"; "OFF" ]
let private yamlInt = Regex(@"^[-+]?(?:0|[1-9][0-9_]*|0[0-7_]+|0x[0-9a-fA-F_]+|0b[01_]+)$", RegexOptions.Compiled)
let private yamlFloat = Regex(@"^(?:[-+]?(?:[0-9][0-9_]*)?\.[0-9_]*(?:[eE][-+][0-9]+)?|[-+]?\.(?:inf|Inf|INF)|\.(?:nan|NaN|NAN))$", RegexOptions.Compiled)

/// What PyYAML makes of a scalar node: `str` for a quoted or block scalar, else by the YAML 1.1 resolvers.
type ScalarKind =
    | YStr of string
    | YBool of bool
    | YInt of string
    | YFloat of string
    | YNull

let scalarKind (n: YamlScalarNode) : ScalarKind =
    let v = match n.Value with null -> "" | s -> s
    match n.Style with
    | YamlDotNet.Core.ScalarStyle.Plain
    | YamlDotNet.Core.ScalarStyle.Any ->
        let tag = try (if n.Tag.IsEmpty then "" else n.Tag.Value) with _ -> ""
        if tag = "!!str" || tag = "tag:yaml.org,2002:str" then YStr v
        elif yamlNull.Contains v then YNull
        elif yamlTrue.Contains v then YBool true
        elif yamlFalse.Contains v then YBool false
        elif yamlInt.IsMatch v then YInt v
        elif yamlFloat.IsMatch v then YFloat v
        else YStr v
    | _ -> YStr v

/// The value of `key` when PyYAML reads it as a non-empty string.
let private strField (m: YamlMappingNode) (key: string) : string option =
    match tryNode m key with
    | Some(:? YamlScalarNode as s) ->
        match scalarKind s with
        | YStr v when v <> "" -> Some v
        | _ -> None
    | _ -> None

// ---------------------------------------------------------------------------
// D3: a narrow YAML subset for overlays and lane packages, so the tool (YamlDotNet) and the engine (PyYAML) can never
// read one file differently: no BOM, no tab in indentation, one document, no anchor, alias, merge key (`<<`) or
// explicit tag, no duplicate or complex key. Every problem names the file and, when known, line and column.
// ---------------------------------------------------------------------------

/// The remedy that works for a project file (Q14): the file is the user's, `update` never rewrites it.
let editOrDelete = "edit or delete that file"

/// Problems of one YAML text under the narrow subset (pure; `bytes` is the raw file content).
let yamlSubsetProblems (shown: string) (bytes: byte[]) : string list =
    let problems = ResizeArray<string>()
    let at (m: YamlDotNet.Core.Mark) = $"line {m.Line}, column {m.Column}"
    if bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy then
        problems.Add($"{shown}: starts with a byte-order mark (BOM); save it as UTF-8 without BOM")
    let text =
        let t = Text.Encoding.UTF8.GetString(bytes)
        if t.Length > 0 && t[0] = '﻿' then t.Substring(1) else t
    let lines = text.Replace("\r\n", "\n").Split('\n')
    for (i, l) in Array.indexed lines do
        let lead = l |> Seq.takeWhile (fun c -> c = ' ' || c = '\t') |> Seq.toArray
        if Array.contains '\t' lead then
            problems.Add($"{shown}: line {i + 1} is indented with a tab; indent with spaces")
    // Mapping frames: (keys seen, expecting a key next); sequence frames: None.
    let stack = Collections.Generic.Stack<(Collections.Generic.HashSet<string> * bool ref) option>()
    let mutable docs = 0
    let report (msg: string) = if not (problems.Contains msg) then problems.Add msg
    let enterValue () =
        // A node in a mapping: flip key/value expectation.
        if stack.Count > 0 then
            match stack.Peek() with
            | Some(_, expectKey) -> expectKey.Value <- not expectKey.Value
            | None -> ()
    let isKeyPosition () =
        stack.Count > 0 && (match stack.Peek() with Some(_, k) -> k.Value | None -> false)
    try
        let parser = YamlDotNet.Core.Parser(new StringReader(text))
        while parser.MoveNext() do
            match parser.Current with
            | :? YamlDotNet.Core.Events.DocumentStart as d ->
                docs <- docs + 1
                if docs = 2 then report $"{shown}: holds more than one YAML document ({at d.Start}); keep one document"
            | :? YamlDotNet.Core.Events.AnchorAlias as a ->
                report $"{shown}: uses the alias *{a.Value} ({at a.Start}); anchors and aliases are not allowed, write the value out"
                enterValue ()
            | :? YamlDotNet.Core.Events.NodeEvent as n ->
                if not n.Anchor.IsEmpty then
                    report $"{shown}: defines the anchor &{n.Anchor} ({at n.Start}); anchors and aliases are not allowed, write the value out"
                if not n.Tag.IsEmpty then
                    report $"{shown}: uses the explicit tag {n.Tag} ({at n.Start}); explicit tags are not allowed"
                let keyPos = isKeyPosition ()
                match n with
                | :? YamlDotNet.Core.Events.Scalar as s ->
                    if keyPos then
                        let (seen, _) = stack.Peek().Value
                        if s.Value = "<<" && s.Style = YamlDotNet.Core.ScalarStyle.Plain then
                            report $"{shown}: uses a merge key << ({at s.Start}); merge keys are not allowed, write the keys out"
                        elif not (seen.Add s.Value) then
                            report $"{shown}: duplicate key '{s.Value}' ({at s.Start}); each key once"
                    enterValue ()
                | :? YamlDotNet.Core.Events.MappingStart ->
                    if keyPos then report $"{shown}: uses a complex (non-scalar) key ({at n.Start}); keys are plain strings"
                    enterValue ()
                    stack.Push(Some(Collections.Generic.HashSet<string>(StringComparer.Ordinal), ref true))
                | :? YamlDotNet.Core.Events.SequenceStart ->
                    if keyPos then report $"{shown}: uses a complex (non-scalar) key ({at n.Start}); keys are plain strings"
                    enterValue ()
                    stack.Push(None)
                | _ -> ()
            | :? YamlDotNet.Core.Events.MappingEnd
            | :? YamlDotNet.Core.Events.SequenceEnd -> if stack.Count > 0 then stack.Pop() |> ignore
            | _ -> ()
    with
    | :? YamlDotNet.Core.YamlException as ex ->
        report $"{shown} does not parse at line {ex.Start.Line}, column {ex.Start.Column}: {ex.Message}"
    | ex -> report $"{shown} does not parse: {ex.Message}"
    problems |> Seq.toList

/// `yamlSubsetProblems` of a file on disk (unreadable: one problem).
let fileSubsetProblems (shown: string) (path: string) : string list =
    try yamlSubsetProblems shown (File.ReadAllBytes path)
    with ex -> [ $"{shown} cannot be read: {ex.Message}" ]

/// D3: `priority`, when present, is a plain decimal integer >= 1 without sign, leading zero, `_`, `:` or prefix, so
/// YamlDotNet and PyYAML's YAML 1.1 int resolver (`010` octal, `0x10`, `1:30` sexagesimal, `1_0`) read the same number.
let priorityPattern = Regex("^[1-9][0-9]{0,8}$", RegexOptions.Compiled)

let priorityProblem (shown: string) (m: YamlMappingNode) : string option =
    match tryNode m "priority" with
    | None -> None
    | Some(:? YamlScalarNode as s) when s.Style = YamlDotNet.Core.ScalarStyle.Plain && priorityPattern.IsMatch(match s.Value with null -> "" | v -> v) -> None
    | Some n ->
        let shownValue = match n with :? YamlScalarNode as s -> (match s.Value with null -> "" | v -> v) | _ -> "(not a scalar)"
        Some $"{shown}: priority '{shownValue}' must be a plain decimal integer from 1 (no sign, no leading zero, no quotes, no _ : 0x 0b); the engine's YAML 1.1 reader would see another number"

/// `normalize_priority` (specify_cli/extensions): an int >= 1 (a numeric string or a float is truncated), else 10.
let private priorityOf (m: YamlMappingNode) : int =
    match tryNode m "priority" with
    | Some(:? YamlScalarNode as s) ->
        let asInt (t: string) =
            match Int32.TryParse(t.Trim().Replace("_", "")) with
            | true, n when n >= 1 -> n
            | _ -> 10
        match scalarKind s with
        | YInt v -> asInt v
        | YStr v -> asInt v
        | YFloat v ->
            match Double.TryParse(v.Replace("_", ""), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, d when not (Double.IsNaN d) && not (Double.IsInfinity d) && d >= 1.0 && d < 2147483647.0 -> int (Math.Truncate d)
            | _ -> 10
        | _ -> 10
    | _ -> 10

/// True when the overlay is `enabled: false` as the engine reads it (a YAML bool false): it is skipped before any
/// other validation, as the engine does.
let isDisabled (m: YamlMappingNode) : bool =
    match tryNode m "enabled" with
    | Some(:? YamlScalarNode as s) -> scalarKind s = YBool false
    | _ -> false

/// Reserved workflow ids of the engine (`overlays/schema.py`).
let reservedWorkflowIds = set [ "overlays"; "runs"; "steps" ]

/// Parse one overlay the way the engine validates it (`overlays/schema.py`, `layer_sources.py`); `extendsDir` is the
/// folder name it sits in (the engine requires `extends` to equal the workflow id it resolves). A disabled overlay
/// (`enabled: false`) parses to `Enabled = false` with no edits and no other check, as the engine skips it.
let parseOverlay (shown: string) (extendsDir: string) (path: string) : Result<Overlay, string list> =
    match fileSubsetProblems shown path with
    | _ :: _ as ps -> Error ps
    | [] ->
    match loadYamlRoot path with
    | Error e -> Error [ $"{shown} does not parse: {e}" ]
    | Ok m when (priorityProblem shown m).IsSome -> Error [ (priorityProblem shown m).Value ]
    | Ok m when isDisabled m ->
        Ok
            { Id = defaultArg (strField m "id") ""
              Extends = defaultArg (strField m "extends") ""
              Priority = priorityOf m
              Enabled = false
              Edits = []
              Source = shown }
    | Ok m ->
        let problems = ResizeArray<string>()
        let id = defaultArg (strField m "id") ""
        if not (overlayIdPattern.IsMatch id) || id = "overlays" then
            problems.Add($"{shown}: id '{id}' must be a string matching ^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$ (not 'overlays')")
        let extends = defaultArg (strField m "extends") ""
        if not (overlayIdPattern.IsMatch extends) || reservedWorkflowIds.Contains extends then
            problems.Add($"{shown}: extends '{extends}' must be a workflow id (lowercase letters, digits and '-')")
        if extends <> extendsDir then
            problems.Add($"{shown}: extends '{extends}' must equal its folder name '{extendsDir}'")
        let priority = priorityOf m
        match tryNode m "enabled" with
        | None -> ()
        | Some(:? YamlScalarNode as s) when (match scalarKind s with YBool _ -> true | _ -> false) -> ()
        | Some _ -> problems.Add($"{shown}: enabled must be a YAML boolean (true or false, not quoted); the engine refuses this overlay")
        let edits =
            match tryNode m "edits" with
            | Some(:? YamlSequenceNode as s) when s.Children.Count > 0 ->
                [ for (idx, n) in Seq.indexed s.Children do
                      match n with
                      | :? YamlMappingNode as e ->
                          let shorts = operations |> List.filter (fun op -> (tryNode e op).IsSome)
                          let hasOp = (tryNode e "operation").IsSome
                          let op, anchor =
                              match shorts, hasOp with
                              | [ one ], false -> Some one, strField e one
                              | [], true -> strField e "operation", strField e "anchor"
                              | _ -> None, None
                          let step = tryNode e "step"
                          if shorts.Length > 1 then
                              problems.Add($"""{shown}: edit {idx} has more than one operation ({String.Join(", ", shorts)}); the engine refuses this overlay""")
                          elif not shorts.IsEmpty && hasOp then
                              problems.Add($"{shown}: edit {idx} mixes a shorthand operation with 'operation'; the engine refuses this overlay")
                          else
                              match op, anchor with
                              | None, _ ->
                                  problems.Add(shown + $": edit {idx} has no operation (" + String.Join(", ", operations) + ")")
                              | Some o, _ when not (List.contains o operations) -> problems.Add($"{shown}: edit {idx} has invalid operation '{o}'")
                              | Some o, None -> problems.Add($"{shown}: edit {idx} ({o}) has no anchor step id (a non-empty string)")
                              | Some "remove", Some a when step.IsSome -> problems.Add($"{shown}: remove {a} must not carry a step")
                              | Some "remove", Some a -> yield { Op = "remove"; Anchor = a; Step = None }
                              | Some o, Some a ->
                                  match step with
                                  | Some(:? YamlMappingNode as sm) ->
                                      match strField sm "id" with
                                      | None -> problems.Add($"{shown}: the step of {o} {a} has no id (a non-empty string)")
                                      | Some sid when sid.Contains(':') -> problems.Add($"{shown}: step id '{sid}' must not contain ':'")
                                      | Some _ -> yield { Op = o; Anchor = a; Step = Some sm }
                                  | _ -> problems.Add($"{shown}: {o} {a} needs a step mapping")
                      | _ -> problems.Add($"{shown}: edit {idx} is not a mapping") ]
            | _ ->
                problems.Add($"{shown}: edits must be a non-empty list")
                []
        if problems.Count > 0 then
            Error(problems |> Seq.toList)
        else
            Ok
                { Id = id
                  Extends = extends
                  Priority = priority
                  Enabled = true
                  Edits = edits
                  Source = shown }

// ---------------------------------------------------------------------------
// Composition (mirrors overlays/composer.py and merge.py for what V9 needs)
// ---------------------------------------------------------------------------

/// Keys of a step that hold a nested step list (`merge.py` `_NESTED_LIST_KEYS`); `cases.<k>` (switch) too.
let bodyKeys = [ "then"; "else"; "steps"; "default" ]

let private mappings (s: YamlSequenceNode) =
    [ for n in s.Children do
          match n with
          | :? YamlMappingNode as m -> yield m
          | _ -> () ]

/// The nested step lists of a step, labelled by where they sit: `then`, `else`, `steps`, `default`, `cases.<k>`.
/// The fan-out template (`step`) is not one of them (the engine does not anchor into it).
let nestedLists (m: YamlMappingNode) : (string * YamlMappingNode list) list =
    [ for key in bodyKeys do
          match trySequence m key with
          | Some s -> yield key, mappings s
          | None -> ()
      match tryMapping m "cases" with
      | Some cases ->
          for KeyValue(k, v) in cases.Children do
              match v with
              | :? YamlSequenceNode as s -> yield "cases." + scalarText k, mappings s
              | _ -> ()
      | None -> () ]

/// Ids of every base step an overlay may anchor on: all depths through the nested lists, not into the
/// fan-out template (the engine does not search it).
let anchorIds (root: YamlMappingNode) : string list =
    let rec walk (steps: YamlMappingNode list) =
        [ for m in steps do
              match tryScalar m "id" with
              | Some id -> yield id
              | None -> ()
              for (_, body) in nestedLists m do
                  yield! walk body ]
    match trySequence root "steps" with
    | Some s -> walk (mappings s)
    | None -> []

/// Every step id at every depth, fan-out templates included.
let allIds (root: YamlMappingNode) : string list =
    let rec walk (steps: YamlMappingNode list) =
        [ for m in steps do
              match tryScalar m "id" with
              | Some id -> yield id
              | None -> ()
              for (_, body) in nestedLists m do
                  yield! walk body
              match tryMapping m "step" with
              | Some t -> yield! walk [ t ]
              | None -> () ]
    match trySequence root "steps" with
    | Some s -> walk (mappings s)
    | None -> []

/// Enabled overlays in the engine's application order: `(-priority, id)`; the last applied wins a replace/remove.
let applicationOrder (overlays: Overlay list) : Overlay list =
    overlays
    |> List.filter (fun o -> o.Enabled)
    |> List.sortWith (fun a b ->
        match compare b.Priority a.Priority with
        | 0 -> String.CompareOrdinal(a.Id, b.Id)
        | c -> c)

/// The composed workflow (a new root holding only `steps`) and the problems the engine would also refuse:
/// an anchor that is not a base step, an inserted id that is already a step id.
let compose (baseRoot: YamlMappingNode) (overlays: Overlay list) : YamlMappingNode * string list =
    let ordered = applicationOrder overlays
    let anchors = anchorIds baseRoot |> Set.ofList
    let existing = allIds baseRoot |> Set.ofList
    let problems = ResizeArray<string>()
    // `merge.py`: edits grouped by anchor in merge order; the last one is the winner of its anchor.
    let byAnchor = Collections.Generic.Dictionary<string, ResizeArray<Overlay * Edit>>()
    let inserted = Collections.Generic.HashSet<string>()
    for o in ordered do
        for e in o.Edits do
            if not (anchors.Contains e.Anchor) then
                problems.Add($"{o.Source}: {e.Op} anchor '{e.Anchor}' is not a step of the base workflow '{o.Extends}' (fan-out template steps cannot be anchors)")
            else
                match e.Step |> Option.bind (fun s -> tryScalar s "id") with
                | Some sid when e.Op <> "replace" && (existing.Contains sid || inserted.Contains sid) ->
                    problems.Add($"{o.Source}: inserted step id '{sid}' is already a step id of '{o.Extends}'")
                | Some sid when e.Op = "replace" && sid <> e.Anchor && (existing.Contains sid || inserted.Contains sid) ->
                    problems.Add($"{o.Source}: replacement step id '{sid}' is already a step id of '{o.Extends}'")
                | _ ->
                    e.Step |> Option.bind (fun s -> tryScalar s "id") |> Option.iter (inserted.Add >> ignore)
                    match byAnchor.TryGetValue e.Anchor with
                    | true, xs -> xs.Add((o, e))
                    | _ -> byAnchor[e.Anchor] <- ResizeArray [ (o, e) ]
    let winnerOf (id: string) =
        match byAnchor.TryGetValue id with
        | true, xs when xs.Count > 0 -> Some(snd xs[xs.Count - 1])
        | _ -> None
    // `_check_anchor_conflicts`: an ancestor whose winning edit replaces or removes it, and a descendant anchor.
    let rec descendants (m: YamlMappingNode) : string list =
        [ for (_, body) in nestedLists m do
              for c in body do
                  match tryScalar c "id" with
                  | Some id -> yield id
                  | None -> ()
                  yield! descendants c ]
    let rec findStep (steps: YamlMappingNode list) (id: string) : YamlMappingNode option =
        steps
        |> List.tryPick (fun m ->
            if tryScalar m "id" = Some id then Some m
            else nestedLists m |> List.tryPick (fun (_, body) -> findStep body id))
    let baseSteps = match trySequence baseRoot "steps" with Some s -> mappings s | None -> []
    for KeyValue(anchor, _) in byAnchor |> Seq.sortBy (fun kv -> kv.Key) do
        match winnerOf anchor with
        | Some w when w.Op = "replace" || w.Op = "remove" ->
            match findStep baseSteps anchor with
            | Some m ->
                for child in descendants m |> List.distinct |> List.sort do
                    if byAnchor.ContainsKey child then
                        problems.Add($"overlay anchor conflict: '{anchor}' is an ancestor of '{child}' (the engine refuses this overlay set)")
            | None -> ()
        | _ -> ()
    let rec composeSeq (steps: YamlMappingNode list) : YamlMappingNode list =
        [ for m in steps do
              let id = defaultArg (tryScalar m "id") ""
              let edits = match byAnchor.TryGetValue id with | true, xs -> xs |> Seq.toList | _ -> []
              match winnerOf id with
              | Some { Op = "remove" } -> () // the winner removes the step; every other edit on it is dropped
              | winning ->
                  for (_, e) in edits do
                      match e.Op, e.Step with
                      | "insert_before", Some s -> yield s
                      | _ -> ()
                  match winning with
                  | Some { Op = "replace"; Step = Some s } -> yield s
                  | _ -> yield composeStep m
                  // insert_after: groups of one overlay keep their order; groups apply in reverse merge order.
                  let groups =
                      edits
                      |> List.filter (fun (_, e) -> e.Op = "insert_after")
                      |> List.fold
                          (fun (acc: (Overlay * Edit list) list) (o, e) ->
                              match acc with
                              | (lo, es) :: rest when obj.ReferenceEquals(lo, o) -> (lo, es @ [ e ]) :: rest
                              | _ -> (o, [ e ]) :: acc)
                          []
                  for (_, es) in groups do
                      for e in es do
                          match e.Step with
                          | Some s -> yield s
                          | None -> () ]
    and composeStep (m: YamlMappingNode) : YamlMappingNode =
        if not (nestedLists m).IsEmpty then
            let copy = YamlMappingNode()
            for KeyValue(k, v) in m.Children do
                let key = scalarText k
                match v with
                | :? YamlSequenceNode as s when List.contains key bodyKeys -> copy.Add(k, YamlSequenceNode(composeSeq (mappings s) |> Seq.cast<YamlNode>))
                | :? YamlMappingNode as cases when key = "cases" ->
                    let c = YamlMappingNode()
                    for KeyValue(ck, cv) in cases.Children do
                        match cv with
                        | :? YamlSequenceNode as s -> c.Add(ck, YamlSequenceNode(composeSeq (mappings s) |> Seq.cast<YamlNode>))
                        | _ -> c.Add(ck, cv)
                    copy.Add(k, c)
                | _ -> copy.Add(k, v)
            copy
        else
            m
    let root = YamlMappingNode()
    let steps =
        match trySequence baseRoot "steps" with
        | Some s -> composeSeq (mappings s)
        | None -> []
    root.Add("steps", YamlSequenceNode(steps |> Seq.cast<YamlNode>))
    root, problems |> Seq.toList

/// Steps the overlays bring in (inserted and replacement steps), for role checks.
let insertedSteps (overlays: Overlay list) : (Overlay * YamlMappingNode) list =
    [ for o in applicationOrder overlays do
          for e in o.Edits do
              match e.Step with
              | Some s -> yield o, s
              | None -> () ]

/// `role:` of a step and every step nested in it.
let rec rolesIn (m: YamlMappingNode) : (string * string) list =
    [ match tryScalar m "role" with
      | Some r -> yield defaultArg (tryScalar m "id") "(no id)", r
      | None -> ()
      for key in bodyKeys do
          match trySequence m key with
          | Some s -> for c in mappings s do yield! rolesIn c
          | None -> ()
      match tryMapping m "step" with
      | Some t -> yield! rolesIn t
      | None -> () ]

// ---------------------------------------------------------------------------
// Pack overlays: what a catalog ships, what apply installs
// ---------------------------------------------------------------------------

type PackOverlay =
    { Pack: string
      Workflow: string
      /// Absolute source file in the catalog.
      File: string
      /// `packs/<pack>/workflows/overlays/<wf>/<file>`.
      Shown: string }

/// Overlay files of the enabled packs, sorted by pack, workflow, file.
let packOverlays (catalog: string) (packs: string list) : PackOverlay list =
    [ for p in packs |> List.distinct |> List.sort do
          for (wf, f) in overlayFiles (packOverlayRoot catalog p) do
              yield
                  { Pack = p
                    Workflow = wf
                    File = f
                    Shown = $"packs/{p}/workflows/overlays/{wf}/{Path.GetFileName f}" } ]

/// Problems of one pack overlay that are not about the composed result: parse errors and the pack prefix
/// (attribution in `specify workflow resolve` comes from the id).
let packOverlayProblems (po: PackOverlay) : Overlay option * string list =
    match parseOverlay po.Shown po.Workflow po.File with
    | Error ps -> None, ps
    | Ok o ->
        if o.Id.StartsWith(po.Pack + "-", StringComparison.Ordinal) then Some o, []
        else Some o, [ $"{po.Shown}: id '{o.Id}' must start with '{po.Pack}-' so specify workflow resolve names the pack (project:{po.Pack}-...)" ]

/// Installed file name of a pack overlay: its id (the engine's own `overlay add` uses `<extends>/<id>.yml`).
let installedName (o: Overlay) = o.Id + ".yml"

// ---------------------------------------------------------------------------
// I2: overlay discovery in a project, as the engine finds overlays (any file system)
// ---------------------------------------------------------------------------

let private isLinkPath (p: string) =
    try
        let info: FileSystemInfo = if Directory.Exists p then DirectoryInfo(p) :> FileSystemInfo else FileInfo(p) :> FileSystemInfo
        not (isNull info.LinkTarget) || (info.Exists && info.Attributes.HasFlag FileAttributes.ReparsePoint)
    with _ -> false

/// The project's overlays (`.specify/workflows/overlays/<folder>/<file>`) with the lane workflow each applies to,
/// and every overlay file the engine would refuse or that sits where it should not. A folder is matched to a lane
/// workflow id ignoring case (on a case-insensitive file system the engine opens `overlays/<id>` and reads it), but a
/// folder whose name is not exactly the id is a problem; a folder that names no known workflow is a problem; a
/// folder of another known workflow (`otherWorkflows`, e.g. Spec Kit's own `speckit`) is the user's and is not read.
/// Nothing is ignored silently: a mis-filed, unparseable, duplicate or linked overlay is a problem naming the file.
let scanInstalled (target: string) (laneWorkflows: string list) (otherWorkflows: string list) : (string * Overlay) list * (string option * string) list =
    let root = installedOverlayRoot target
    let problems = ResizeArray<string option * string>()
    let found = ResizeArray<string * Overlay>()
    if Directory.Exists root || isLinkPath root then
        if isLinkPath root then
            problems.Add(None, ".specify/workflows/overlays is a link; the engine refuses every overlay through it: replace it with a real folder")
        else
            for f in Directory.GetFiles(root) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
                let e = Path.GetExtension(f).ToLowerInvariant()
                if e = ".yml" || e = ".yaml" then
                    problems.Add(None, $".specify/workflows/overlays/{Path.GetFileName f} is not in a workflow folder, so no lane reads it: move it to .specify/workflows/overlays/<workflow-id>/")
            for d in subDirs root do
                let name = Path.GetFileName d
                let exact = laneWorkflows |> List.tryFind (fun w -> String.Equals(w, name, StringComparison.Ordinal))
                let folded = laneWorkflows |> List.tryFind (fun w -> String.Equals(w, name, StringComparison.OrdinalIgnoreCase))
                let wf =
                    match exact, folded with
                    | Some w, _ -> Some w
                    | None, Some w ->
                        problems.Add(Some w, $".specify/workflows/overlays/{name}/ differs in case from lane workflow '{w}'; on a case-insensitive file system the engine applies its overlays to '{w}': rename the folder to '{w}' (or delete it)")
                        Some w
                    | None, None when otherWorkflows |> List.exists (fun w -> String.Equals(w, name, StringComparison.Ordinal)) -> None
                    | None, None when not (Directory.GetFiles(d) |> Array.exists (fun f -> let e = Path.GetExtension(f).ToLowerInvariant() in e = ".yml" || e = ".yaml")) ->
                        None // an empty or non-overlay folder applies nothing
                    | None, None ->
                        problems.Add(None, $".specify/workflows/overlays/{name}/ is not the id of an installed workflow, so its overlays are never applied: rename it to a workflow id (see agentic-tool lanes) or delete it")
                        None
                match wf with
                | None -> ()
                | Some w when isLinkPath d ->
                    problems.Add(Some w, $".specify/workflows/overlays/{name} is a link; the engine refuses overlays in a linked folder: replace it with a real folder")
                | Some w ->
                    let ids = Collections.Generic.Dictionary<string, string>()
                    for f in Directory.GetFiles(d) |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b)) do
                        let file = Path.GetFileName f
                        let shown = $".specify/workflows/overlays/{name}/{file}"
                        let ext = Path.GetExtension f
                        if ext = ".yml" || ext = ".yaml" then
                            if isLinkPath f then
                                problems.Add(Some w, $"{shown} is a link; the engine refuses a linked overlay file: replace it with a real file")
                            else
                                match parseOverlay shown w f with
                                | Error ps -> for p in ps do problems.Add(Some w, p)
                                | Ok o ->
                                    match ids.TryGetValue o.Id with
                                    | true, first when o.Enabled -> problems.Add(Some w, $"{shown}: overlay id '{o.Id}' is also declared in {first}; the engine refuses duplicate ids")
                                    | _ ->
                                        if o.Enabled then ids[o.Id] <- shown
                                        found.Add((w, o))
                        elif ext.ToLowerInvariant() = ".yml" || ext.ToLowerInvariant() = ".yaml" then
                            problems.Add(Some w, $"{shown}: the engine reads only files ending in lowercase .yml or .yaml, so this overlay is never applied: rename it")
    found |> Seq.toList, problems |> Seq.toList
