module Agentic.Tool.LaneDocs

// Generated lane docs (spec 014 T097, FR-017, FR-050): `docs/reference/pipeline-flows.md` §1 (lane catalog) and
// §5 (phase flow by lane) are rendered from the core lane packages (`core/workflows/*/{lane.yml,workflow.yml}`)
// between markers, visual-first (a table or a diagram before any prose). `verify` V12 regenerates them in memory
// and compares; `reins lanes --doc --write` rewrites the marked regions.
//
// Output is deterministic: lanes in `order` then id, steps in file order, LF line endings, no timestamps and
// no absolute paths, so Windows and macOS produce the same bytes.

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open YamlDotNet.RepresentationModel
open Agentic.Tool.Lanes

/// One step of a lane workflow, nested bodies included.
type Step =
    { Id: string
      Type: string
      Role: string option
      Command: string option
      Options: string list
      OnReject: string option
      /// `review`: a review gate (spec 017), passed only with the tool's verdict file.
      VerdictFile: string option
      Condition: string option
      Items: string option
      MaxConcurrency: string option
      MaxIterations: string option
      /// Named bodies in file order: `then`, `else`, `steps` (loops).
      Bodies: (string * Step list) list
      /// The fan-out template step.
      Template: Step option }

let rec private parseStep (m: YamlMappingNode) : Step =
    let seqOf (key: string) =
        match trySequence m key with
        | Some s ->
            [ for n in s.Children do
                  match n with
                  | :? YamlMappingNode as c -> yield parseStep c
                  | _ -> () ]
        | None -> []
    { Id = defaultArg (tryScalar m "id") "(no id)"
      Type = defaultArg (tryScalar m "type") ""
      Role = tryScalar m "role"
      Command = tryScalar m "command"
      Options =
        match trySequence m "options" with
        | Some s -> s.Children |> Seq.map scalarText |> Seq.toList
        | None -> []
      OnReject = tryScalar m "on_reject"
      VerdictFile = tryScalar m "verdict_file"
      Condition = tryScalar m "condition"
      Items = tryScalar m "items"
      MaxConcurrency = tryScalar m "max_concurrency"
      MaxIterations = tryScalar m "max_iterations"
      Bodies =
        [ for key in [ "then"; "else"; "steps" ] do
              if (trySequence m key).IsSome then yield key, seqOf key ]
      Template =
        match tryMapping m "step" with
        | Some t -> Some(parseStep t)
        | None -> None }

/// Top-level steps of a workflow document.
let parseSteps (root: YamlMappingNode) : Step list =
    match trySequence root "steps" with
    | Some s ->
        [ for n in s.Children do
              match n with
              | :? YamlMappingNode as m -> yield parseStep m
              | _ -> () ]
    | None -> []

/// Every step at every depth, in file order (control-flow steps and fan-out templates included).
let rec allSteps (steps: Step list) : Step list =
    [ for s in steps do
          yield s
          for (_, body) in s.Bodies do
              yield! allSteps body
          match s.Template with
          | Some t -> yield! allSteps [ t ]
          | None -> () ]

/// Gates with a flag: true when the gate sits inside an `if`, `switch` or loop body (it may not be shown).
let rec gatesOf (conditional: bool) (steps: Step list) : (Step * bool) list =
    [ for s in steps do
          if s.Type = "gate" then yield s, conditional
          let inner = conditional || s.Type <> ""
          for (_, body) in s.Bodies do
              yield! gatesOf inner body
          match s.Template with
          | Some t -> yield! gatesOf true [ t ]
          | None -> () ]

// ---------------------------------------------------------------------------
// Text helpers
// ---------------------------------------------------------------------------

let private stepRef = Regex(@"steps\.([A-Za-z0-9_-]+)\.output\.([A-Za-z0-9_]+)", RegexOptions.Compiled)
let private defaultCall = Regex(@"\s*\|\s*default\(\s*([^)]*?)\s*\)", RegexOptions.Compiled)
let private literal = Regex(@"^(true|false|-?\d+|'[^']*'|""[^""]*"")$", RegexOptions.Compiled)

/// An engine expression in reader form: `{{ steps.tasks.output.touches_security | default(true) }}` becomes
/// `tasks.touches_security (default true)`; a non-literal default reads `a or b`.
let simplifyExpr (expr: string) : string =
    let t = expr.Trim()
    let t = if t.StartsWith("{{") then t.Substring(2) else t
    let t = if t.EndsWith("}}") then t.Substring(0, t.Length - 2) else t
    let t = stepRef.Replace(t.Trim(), "$1.$2")
    let t =
        defaultCall.Replace(
            t,
            MatchEvaluator(fun m ->
                let arg = m.Groups[1].Value
                let bare = arg.Trim([| '\''; '"' |])
                if arg.Trim() = "[]" then " (empty when absent)"
                elif literal.IsMatch(arg) then $" (default {bare})"
                else $" or {arg}")
        )
    Regex.Replace(t, @"\s+", " ").Trim()

/// Mermaid label text: no double quotes, no line breaks.
let private label (s: string) = s.Replace("\"", "'").Replace("\r", " ").Replace("\n", " ")

/// Markdown table cell: `|` escaped, no line breaks.
let private cell (s: string) = s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ")

let private code (s: string) = if s = "" then "" else $"`{s}`"

// ---------------------------------------------------------------------------
// Mermaid flowchart
// ---------------------------------------------------------------------------

/// Flowchart of one lane: agent steps `id (role)`, gates as hexagons (approve continues, reject aborts), `if` and
/// loops as diamonds with their condition and cap, bodies and the fan-out as subgraphs.
let renderMermaid (steps: Step list) : string =
    let defs = ResizeArray<string>()
    let edges = ResizeArray<string>()
    let mutable counter = 0
    let fresh (prefix: string) =
        counter <- counter + 1
        $"{prefix}{counter}"
    let edge (from: string) (lbl: string option) (to': string) =
        match lbl with
        | Some l -> edges.Add($"  {from} -->|{label l}| {to'}")
        | None -> edges.Add($"  {from} --> {to'}")
    let connect (exits: (string * string option) list) (entry: string) =
        for (n, l) in exits do edge n l entry
    let rec renderSeq (indent: string) (steps: Step list) : string option * (string * string option) list =
        let mutable first = None
        let mutable prev: (string * string option) list = []
        for s in steps do
            let entry, exits = renderStep indent s
            if first.IsNone then first <- Some entry
            connect prev entry
            prev <- exits
        first, prev
    and body (indent: string) (title: string) (steps: Step list) =
        let sg = fresh "g"
        defs.Add($"{indent}subgraph {sg} [\"{label title}\"]")
        let r = renderSeq (indent + "  ") steps
        defs.Add($"{indent}end")
        r
    and shape (indent: string) (n: string) (openS: string) (closeS: string) (text: string) =
        defs.Add(indent + n + openS + "\"" + label text + "\"" + closeS)
    and renderStep (indent: string) (s: Step) : string * (string * string option) list =
        let roleText = match s.Role with Some r -> $" ({r})" | None -> ""
        match s.Type with
        | "agent" ->
            let n = fresh "n"
            shape indent n "[" "]" (s.Id + roleText)
            n, [ n, None ]
        | "shell" ->
            let n = fresh "n"
            shape indent n "[/" "/]" (s.Id + " (shell)")
            n, [ n, None ]
        | "gate" ->
            let n = fresh "n"
            shape indent n "{{" "}}" s.Id
            n, [ n, Some "approve" ]
        | "fan-in" ->
            let n = fresh "n"
            shape indent n "([" "])" (s.Id + " (fan-in)")
            n, [ n, None ]
        | "fan-out" ->
            let items = s.Items |> Option.map simplifyExpr |> Option.defaultValue "items"
            let cap = match s.MaxConcurrency with Some c -> $", max {c} at once" | None -> ""
            let tpl = match s.Template with Some t -> [ t ] | None -> []
            match body indent $"{s.Id}: one run per item of {items}{cap}" tpl with
            | Some entry, exits -> entry, exits
            | None, _ ->
                let n = fresh "n"
                shape indent n "[" "]" (s.Id + " (fan-out)")
                n, [ n, None ]
        | "while"
        | "do-while" ->
            let cond = s.Condition |> Option.map simplifyExpr |> Option.defaultValue "?"
            let cap = match s.MaxIterations with Some c -> $", max {c}" | None -> ""
            let d = fresh "n"
            shape indent d "{" "}" (s.Id + ": " + s.Type + " " + cond + cap)
            let inner = s.Bodies |> List.collect snd
            let entry, exits = body indent $"{s.Id} body" inner
            match entry with
            | Some e ->
                edge d (Some "yes") e
                connect exits d
                (if s.Type = "do-while" then e else d), [ d, Some "no" ]
            | None -> d, [ d, Some "no" ]
        | "if" ->
            let cond = s.Condition |> Option.map simplifyExpr |> Option.defaultValue "?"
            let d = fresh "n"
            shape indent d "{" "}" (s.Id + ": if " + cond)
            let branch (key: string) = s.Bodies |> List.tryFind (fun (k, _) -> k = key) |> Option.map snd |> Option.defaultValue []
            let thenEntry, thenExits = body indent $"{s.Id} then" (branch "then")
            let thenOut =
                match thenEntry with
                | Some e ->
                    edge d (Some "yes") e
                    thenExits
                | None -> [ d, Some "yes" ]
            let elseSteps = branch "else"
            let elseOut =
                if elseSteps.IsEmpty then
                    [ d, Some "no" ]
                else
                    match body indent $"{s.Id} else" elseSteps with
                    | Some e, xs ->
                        edge d (Some "no") e
                        xs
                    | None, _ -> [ d, Some "no" ]
            d, thenOut @ elseOut
        | other ->
            let n = fresh "n"
            let kind = if other = "" then "no type" else other
            shape indent n "[" "]" (s.Id + " (" + kind + ")")
            n, [ n, None ]
    let _, exits = renderSeq "  " steps
    let done' = fresh "n"
    defs.Add($"  {done'}([\"done\"])")
    connect exits done'
    let sb = StringBuilder()
    sb.Append("```mermaid\nflowchart TD\n") |> ignore
    for l in defs do sb.Append(l).Append('\n') |> ignore
    for l in edges do sb.Append(l).Append('\n') |> ignore
    sb.Append("```\n") |> ignore
    sb.ToString()

// ---------------------------------------------------------------------------
// Step table
// ---------------------------------------------------------------------------

/// Compact step table: order (`11.2` = second step of the body of step 11), id, type, role, command, gate options,
/// condition (`if` / loop / fan-out expression, or the step it sits inside).
let renderStepTable (steps: Step list) : string =
    let sb = StringBuilder()
    sb.Append("| # | Step | Type | Role | Command | Gate options | Condition |\n") |> ignore
    sb.Append("|---|------|------|------|---------|--------------|-----------|\n") |> ignore
    let rec rows (prefix: string) (parent: string option) (steps: Step list) =
        steps
        |> List.iteri (fun i s ->
            let num = if prefix = "" then string (i + 1) else $"{prefix}.{i + 1}"
            let gate =
                if s.Type = "gate" then
                    let opts = String.Join(" / ", s.Options)
                    let review =
                        match s.VerdictFile with
                        | Some "prior_work" -> "; needs the human's prior-work answer file (stop | extend | proceed)"
                        | Some _ -> "; needs an approved review verdict file"
                        | None -> ""
                    match s.OnReject with
                    | Some r -> $"{opts} (reject: {r}){review}"
                    | None -> opts + review
                else ""
            let cond =
                let expr = s.Condition |> Option.map simplifyExpr
                match s.Type, expr with
                | "if", Some c -> $"if {c}"
                | ("while" | "do-while"), Some c ->
                    let cap = match s.MaxIterations with Some n -> $" (max {n})" | None -> ""
                    $"{s.Type} {c}{cap}"
                | "fan-out", _ ->
                    let items = s.Items |> Option.map simplifyExpr |> Option.defaultValue "items"
                    let cap = match s.MaxConcurrency with Some n -> $" (max {n} at once)" | None -> ""
                    $"for each item of {items}{cap}"
                | _, Some c -> c
                | _ ->
                    match parent with
                    | Some p -> $"inside {p}"
                    | None -> ""
            let roleText = defaultArg s.Role ""
            let cmd = defaultArg s.Command ""
            sb.Append($"| {num} | {cell (code s.Id)} | {cell s.Type} | {cell roleText} | {cell (code cmd)} | {cell gate} | {cell cond} |\n") |> ignore
            for (key, body) in s.Bodies do
                let where = if key = "steps" then s.Id else $"{s.Id} ({key})"
                // With both `then` and `else` the branch name keeps each row number unique.
                rows (if s.Bodies.Length > 1 then $"{num}.{key}" else num) (Some where) body
            match s.Template with
            | Some t -> rows num (Some s.Id) [ t ]
            | None -> ())
    rows "" None steps
    sb.ToString()

// ---------------------------------------------------------------------------
// Sections
// ---------------------------------------------------------------------------

let private budgetsText (b: Budgets option) =
    match b with
    | None -> "none"
    | Some b ->
        let tokens =
            [ "orchestrator", b.OrchestratorTokens; "brief", b.BriefTokens; "handoff", b.HandoffTokens ]
            |> List.choose (fun (k, v) -> v |> Option.map (fun n -> $"{k} {n}"))
        let lines =
            match b.ArtifactLines with
            | [] -> []
            | xs -> [ "lines " + String.Join(", ", xs |> List.map (fun (k, n) -> $"{k} {n}")) ]
        match tokens, lines with
        | [], [] -> "none"
        | t, l -> String.Join("; ", [ (if t.IsEmpty then [] else [ "tokens " + String.Join(", ", t) ]); l ] |> List.concat)

/// §1: one table, one row per core lane.
let renderCatalog (lanes: (Lane * Step list) list) : string =
    let sb = StringBuilder()
    sb.Append("| Lane | Workflow | When to use | Delivers code | Cost rank | Steps: all (agent) | Human gates: all (conditional) | Roles used | Budgets (estimates) |\n") |> ignore
    sb.Append("|------|----------|-------------|---------------|-----------|--------------------|--------------------------------|------------|---------------------|\n") |> ignore
    for (l, steps) in lanes do
        let all = allSteps steps
        let agents = all |> List.filter (fun s -> s.Type = "agent") |> List.length
        let gates = gatesOf false steps
        let conditional = gates |> List.filter snd |> List.length
        let roles = cell (String.Join(", ", all |> List.choose (fun s -> s.Role) |> List.distinct))
        let delivers = if l.DeliversCode then "yes" else "no"
        let budgets = cell (budgetsText l.Budgets)
        sb.Append(
            $"| **{cell l.Lane}** | {code l.Workflow} | {cell l.When} | {delivers} | {l.CostRank} | {all.Length} ({agents}) | {gates.Length} ({conditional}) | {roles} | {budgets} |\n"
        )
        |> ignore
    sb.ToString()

/// §5: legend table, then per lane a flowchart and its step table.
let renderFlows (lanes: (Lane * Step list) list) : string =
    let sb = StringBuilder()
    sb.Append("| Shape | Meaning |\n|-------|---------|\n") |> ignore
    sb.Append("| rectangle `id (role)` | agent step: one isolated run of the agent serving that role |\n") |> ignore
    sb.Append("| hexagon | human gate: `approve` continues, `reject` aborts the run |\n") |> ignore
    sb.Append("| diamond | `if` or loop with its condition and cap; `yes` enters the body |\n") |> ignore
    sb.Append("| parallelogram | shell step |\n") |> ignore
    sb.Append("| box | body of a loop, an `if` or a fan-out (one run per item) |\n") |> ignore
    for (l, steps) in lanes do
        sb.Append($"\n### {l.Lane} (`{l.Workflow}`)\n\n") |> ignore
        sb.Append(renderMermaid steps) |> ignore
        sb.Append('\n') |> ignore
        sb.Append(renderStepTable steps) |> ignore
    sb.ToString()

let catalogMarker = "lane-catalog"
let flowsMarker = "lane-flows"

let startMarker (name: string) = $"<!-- generated:{name}:start -->"
let endMarker (name: string) = $"<!-- generated:{name}:end -->"

/// Note inside each region (an HTML comment: it renders as nothing, so the table or diagram comes first).
let private provenance =
    "<!-- generated by `reins lanes --doc --write` from core/workflows/*/ (lane.yml, workflow.yml); do not edit by hand -->\n"

/// Docs file of a catalog that carries the generated regions.
let docRelPath = "docs/reference/pipeline-flows.md"

let docPath (catalog: string) = Path.Combine(catalog, "docs", "reference", "pipeline-flows.md")

/// The catalog whose lane docs `lanes --doc` and V12 use: the target itself when it is a catalog checkout (it holds
/// `core/workflows/` and the doc), else the target's catalog home (`resolveHome target`).
let docCatalog (resolveHome: string -> string) (target: string) : string =
    if Directory.Exists(Path.Combine(target, "core", "workflows")) && File.Exists(docPath target) then target
    else resolveHome target

/// Core lanes of `catalog` with their parsed steps, in lane order. Error when discovery fails or finds none.
let coreLanes (catalog: string) : Result<(Lane * Step list) list, string> =
    let d = discover catalog [] None
    let core = d.Lanes |> List.filter (fun l -> l.Layer = Core)
    match d.Errors with
    | e :: _ -> Error $"lane packages do not parse: {e}"
    | [] when core.IsEmpty -> Error("no core lane package under " + Path.Combine(catalog, "core", "workflows"))
    | [] ->
        let parsed =
            core
            |> List.map (fun l ->
                match loadYamlRoot (Path.Combine(l.SourceDir, "workflow.yml")) with
                | Ok root -> Ok(l, parseSteps root)
                | Error e -> Error $"{l.Lane}/workflow.yml does not parse: {e}")
        match parsed |> List.tryPick (fun r -> match r with Error e -> Some e | Ok _ -> None) with
        | Some e -> Error e
        | None -> Ok(parsed |> List.choose (fun r -> match r with Ok x -> Some x | Error _ -> None))

/// Generated sections (name, region text with a trailing LF) for lanes already loaded.
let sectionsOf (lanes: (Lane * Step list) list) : (string * string) list =
    [ catalogMarker, provenance + renderCatalog lanes
      flowsMarker, provenance + renderFlows lanes ]

/// Generated sections from the core lane packages of `catalog`.
let generate (catalog: string) : Result<(string * string) list, string> = coreLanes catalog |> Result.map sectionsOf

/// Text printed by `lanes --doc`: each section between its markers.
let renderDoc (sections: (string * string) list) : string =
    let sb = StringBuilder()
    for (name, text) in sections do
        sb.Append(startMarker name).Append('\n').Append(text).Append(endMarker name).Append('\n').Append('\n') |> ignore
    sb.ToString().TrimEnd('\n') + "\n"

let private lf (s: string) = s.Replace("\r\n", "\n")

/// Region bounds in an LF text: (content start, content end) where content sits between the line after the start
/// marker and the start of the end-marker line.
let private regionBounds (doc: string) (name: string) : Result<int * int, string> =
    let s = doc.IndexOf(startMarker name, StringComparison.Ordinal)
    let e = doc.IndexOf(endMarker name, StringComparison.Ordinal)
    if s < 0 && e < 0 then Error $"markers {startMarker name} / {endMarker name} are missing"
    elif s < 0 then Error $"marker {startMarker name} is missing"
    elif e < 0 then Error $"marker {endMarker name} is missing"
    elif e < s then Error $"marker {endMarker name} comes before {startMarker name}"
    elif doc.IndexOf(startMarker name, s + 1, StringComparison.Ordinal) >= 0 then Error $"marker {startMarker name} appears twice"
    else
        let afterStart = s + (startMarker name).Length
        let contentStart = if afterStart < doc.Length && doc[afterStart] = '\n' then afterStart + 1 else afterStart
        Ok(contentStart, e)

/// Content of one marked region (LF), or why it cannot be read.
let extractRegion (doc: string) (name: string) : Result<string, string> =
    let d = lf doc
    regionBounds d name |> Result.map (fun (a, b) -> d.Substring(a, b - a))

/// First differing line (1-based within the region) of two region texts, with both lines.
let firstDifference (expected: string) (actual: string) : (int * string * string) option =
    let a = expected.Split('\n')
    let b = actual.Split('\n')
    let n = max a.Length b.Length
    let at (xs: string[]) i = if i < xs.Length then xs[i] else "(end of region)"
    seq { 0 .. n - 1 } |> Seq.tryFind (fun i -> at a i <> at b i) |> Option.map (fun i -> i + 1, at a i, at b i)

/// Drift of a doc against generated sections: one message per section that differs or has no markers.
let drift (doc: string) (sections: (string * string) list) : string list =
    [ for (name, text) in sections do
          match extractRegion doc name with
          | Error e -> yield $"{name}: {e}"
          | Ok actual ->
              match firstDifference text actual with
              | None -> ()
              | Some(line, want, have) ->
                  yield $"{name}: region line {line} differs: generated '{want}', file has '{have}' (run: reins lanes --doc --write)" ]

/// The doc with every marked region replaced by its generated text (LF). Error when a marker is missing.
let replaceRegions (doc: string) (sections: (string * string) list) : Result<string, string> =
    let rec go (d: string) (rest: (string * string) list) =
        match rest with
        | [] -> Ok d
        | (name, text) :: tail ->
            match regionBounds d name with
            | Error e -> Error $"{name}: {e}"
            | Ok(a, b) -> go (d.Substring(0, a) + text + d.Substring(b)) tail
    go (lf doc) sections
