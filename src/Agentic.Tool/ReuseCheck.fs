module Agentic.Tool.ReuseCheck

// Spec 016 FR-021 (T037): the per-task check before an implement step. The brief lists existing code that may already do the
// job ("Possible existing code": path, symbol, why it matched), the shown candidates are stored on the card, and the implement
// handoff states `reuse | extend | new` per task in `outputs.reuse_check[]` (checked in HandoffRules.reuseCheckReasons).
// Candidates come from the 014 code map (`CodeMap.reuseCandidates`), else from the labelled word search.

open System
open System.Text
open System.Text.Json.Nodes

let private tokens (t: string) = Budget.estTokens (Encoding.UTF8.GetByteCount t)

let handoffRule =
    "  Handoff: outputs.reuse_check[] has one item for your task: {task, decision: reuse | extend | new, reason: one line, path (existing code used; required for reuse and extend), symbol (optional)}. step done refuses a missing item, a bad decision, an empty reason, and reuse or extend without a path that exists."

let private joined (xs: string list) = String.Join(", ", xs)

let private line (c: CodeMap.Candidate) =
    let where = if c.Line <> "" && c.Line <> "0" then $"{c.Path}:{c.Line}" else c.Path
    let sym = if c.Symbol <> "" then $" `{c.Symbol}`" else ""
    let semantic = c.Kind = "semantic"
    let kind = if c.Kind <> "" && c.Kind <> "definition" && not semantic then $" ({c.Kind})" else ""
    let tag = if semantic then "[semantic] " else ""
    $"  - {tag}{where}{sym}{kind} - {c.Why}"

let private label (set: CodeMap.CandidateSet) =
    match set.Provider with
    | "fallback" -> "fallback: word search over names, no callers"
    | "none" -> "no search"
    | p -> if (set.Note |> Option.exists (fun n -> n.Contains "STALE")) then $"{p}, STALE" else p

let private noneLine (set: CodeMap.CandidateSet) =
    let why = match set.Note with Some n -> $"; {n}" | None -> ""
    let terms = if set.Terms.IsEmpty then "" else $"; terms: {joined set.Terms}"
    $"- Possible existing code: none found (provider: {label set}{terms}{why}). State `new` with a reason in outputs.reuse_check."

/// The brief block and the candidates it shows, within `room` tokens. Never empty text when it fits: "none found" is said
/// plainly. When not even that fits, nothing is shown (and nothing is stored as shown).
let block (set: CodeMap.CandidateSet) (room: int) : string * CodeMap.Candidate list =
    if set.Items.IsEmpty then
        let t = noneLine set + "\n"
        (if tokens t <= room then t else ""), []
    else
        let note = match set.Note with Some n -> $"; {n}" | None -> ""
        let header = $"- Possible existing code (approximate; {label set}{note}; terms: {joined set.Terms}). Read each before writing new code:"
        let fixed' = tokens (header + "\n" + handoffRule + "\n")
        let rec take (acc: CodeMap.Candidate list) (used: int) (rest: CodeMap.Candidate list) =
            match rest with
            | c :: tl when used + tokens (line c + "\n") <= room -> take (c :: acc) (used + tokens (line c + "\n")) tl
            | _ -> List.rev acc, rest.Length
        let kept, dropped = take [] fixed' set.Items
        if kept.IsEmpty then
            let t = noneLine set + "\n"
            (if tokens t <= room then t else ""), []
        else
            let more = if dropped > 0 then [ $"  ({dropped} more not listed: brief budget)" ] else []
            String.Join("\n", header :: (kept |> List.map line) @ more @ [ handoffRule ]) + "\n", kept

/// Store what was shown on the card (card.json).
let putOnCard (card: JsonObject) (set: CodeMap.CandidateSet) (shown: CodeMap.Candidate list) : unit =
    let arr = JsonArray()
    for c in shown do
        let o = JsonObject()
        o["path"] <- JsonValue.Create(c.Path)
        o["symbol"] <- JsonValue.Create(c.Symbol)
        o["kind"] <- JsonValue.Create(c.Kind)
        o["line"] <- JsonValue.Create(c.Line)
        o["why"] <- JsonValue.Create(c.Why)
        arr.Add o
    card["reuse_candidates_shown"] <- arr
    card["reuse_provider"] <- JsonValue.Create(set.Provider)
    card["reuse_found"] <- JsonValue.Create(set.Found)

/// The candidates shown on a card, or None when the card has no reuse check.
let shownOnCard (card: JsonObject) : CodeMap.Candidate list option =
    match card["reuse_candidates_shown"] with
    | :? JsonArray as a ->
        let s (o: JsonObject) (k: string) = match o[k] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, x -> x | _ -> "") | _ -> ""
        Some(a |> Seq.choose (fun n -> match n with :? JsonObject as o -> Some({ Path = s o "path"; Symbol = s o "symbol"; Kind = s o "kind"; Line = s o "line"; Why = s o "why" }: CodeMap.Candidate) | _ -> None) |> Seq.toList)
    | _ -> None
