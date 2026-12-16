module Agentic.Tool.MemoryCapture

// Spec 016 increment B (FR-003, FR-004): capture from handoffs.
//
// A run handoff may carry an optional typed field `memory[]` written by the agent (Q-P6, decided 2026-12-16): items
// `{type, body, scope, scope_ref?}`. No model reads prose. `step done` validates every item with the rules of
// `Memory.validate` and the secret scan before it accepts the handoff; only an accepted handoff writes entries.
// Entries are keyed by run key and item index, so a retried or re-accepted step never writes a duplicate.
// The per-session cap keeps the first items and drops the rest, counted.
// The session handoff (`memory add --session-handoff`) writes the same typed items from a JSON file.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes

/// Default per-session cap of captured entries (FR-004); a project overrides it with `memory.session_cap` in the manifest.
let defaultCap = 10

type Item =
    { Index: int
      Type: string
      Body: string
      Scope: string
      ScopeRef: string }

type Provenance =
    { Session: string
      Run: string
      Commit: string option }

type Outcome =
    { /// Ids written now.
      Written: string list
      /// Ids that were already on disk (an earlier acceptance of the same handoff).
      Existing: string list
      /// Items over the per-session cap, not written.
      Dropped: int }

let private str (n: JsonNode | null) : string option =
    match n with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> Some s
        | _ -> None
    | _ -> None

/// The items of a handoff's `memory` array. A handoff without the field gives []; a malformed item is an error naming it.
let parseItems (handoff: JsonObject) : Result<Item list, string list> =
    match handoff["memory"] with
    | null -> Ok []
    | :? JsonArray as arr ->
        let problems = ResizeArray<string>()
        let items = ResizeArray<Item>()
        arr
        |> Seq.iteri (fun i n ->
            match n with
            | :? JsonObject as o ->
                let get (k: string) = o[k] |> str
                for k in o |> Seq.map (fun kv -> kv.Key) do
                    if not (List.contains k [ "type"; "body"; "scope"; "scope_ref" ]) then
                        problems.Add $"memory[{i}]: unknown key '{k}' (allowed: type, body, scope, scope_ref)"
                for k in [ "type"; "body"; "scope" ] do
                    if (get k |> Option.defaultValue "").Trim() = "" then problems.Add $"memory[{i}]: {k} is missing or not a string"
                if o.ContainsKey "scope_ref" && (get "scope_ref").IsNone then problems.Add $"memory[{i}]: scope_ref is not a string"
                items.Add
                    { Index = i
                      Type = (get "type" |> Option.defaultValue "").Trim()
                      Body = (get "body" |> Option.defaultValue "").Trim()
                      Scope = (get "scope" |> Option.defaultValue "").Trim()
                      ScopeRef = (get "scope_ref" |> Option.defaultValue "").Trim() }
            | _ -> problems.Add $"memory[{i}]: is not an object")
        if problems.Count > 0 then Error(List.ofSeq problems) else Ok(List.ofSeq items)
    | _ -> Error [ "memory: is not an array" ]

/// Deterministic id of the entry for item `index` of run `key` (a retry maps to the same file).
let entryId (key: string) (index: int) : string =
    let h = SHA256.HashData(Encoding.UTF8.GetBytes key) |> Convert.ToHexString |> fun s -> s.Substring(0, 12).ToLowerInvariant()
    $"h-{h}-{index}"

/// Id of a session-handoff entry: keyed by session and content, so the same item at checkpoint and at session end is one entry.
let contentId (session: string) (it: Item) : string =
    let text = String.Join("\n", [ session; it.Type; it.Scope; it.ScopeRef; it.Body ])
    let h = SHA256.HashData(Encoding.UTF8.GetBytes text) |> Convert.ToHexString |> fun s -> s.Substring(0, 12).ToLowerInvariant()
    $"hs-{h}"

let private toEntry (id: string) (date: string) (p: Provenance) (it: Item) : Memory.Entry =
    let fields =
        [ "id", id; "type", it.Type; "scope", it.Scope; "scope_ref", it.ScopeRef; "state", "accepted"; "origin", "handoff"
          "author", "agent"; "date", date; "session", p.Session; "run", p.Run; "commit", defaultArg p.Commit "" ]
        |> List.filter (fun (_, v) -> v <> "")
    { Fields = Map.ofList fields; Body = it.Body }

/// Check every item with the Entry table rules and the secret scan. Messages name the item and never carry matched text.
let problems (date: string) (p: Provenance) (items: Item list) : string list =
    [ for it in items do
          let e = toEntry (entryId p.Run it.Index) date p it
          match Memory.validate e with
          | [] ->
              match Memory.secretHits e with
              | "" -> ()
              | hits -> yield $"memory[{it.Index}]: matches secret rule(s): {hits} (the matched text is not shown)"
          | ms -> for m in ms do yield $"memory[{it.Index}]: {m}" ]

/// Validate a handoff's `memory[]` for `step done`: [] when the field is absent or every item is valid.
let handoffProblems (date: string) (p: Provenance) (handoff: JsonObject) : string list =
    match parseItems handoff with
    | Error ms -> ms
    | Ok items -> problems date p items

/// Write the items under the per-session cap. Items are assumed valid (`problems` is []); one that fails anyway is an
/// error and nothing after it is written.
let writeWith (idOf: Item -> string) (root: string) (date: string) (cap: int) (p: Provenance) (items: Item list) : Result<Outcome, string> =
    let own = items |> List.map idOf |> Set.ofList
    let others =
        let all, _ = Memory.loadAll root
        all
        |> List.filter (fun e -> Memory.field "origin" e = "handoff" && Memory.field "session" e = p.Session && not (own.Contains(Memory.id e)))
        |> List.length
    let room = max 0 (cap - others)
    let kept = items |> List.truncate room
    let dropped = items.Length - kept.Length
    let written = ResizeArray<string>()
    let existing = ResizeArray<string>()
    let mutable err = None
    for it in kept do
        if err.IsNone then
            let id = idOf it
            if Memory.entryExists root id then existing.Add id
            else
                match Memory.tryWriteEntry root (toEntry id date p it) with
                | Ok() -> written.Add id
                | Error m -> err <- Some $"memory[{it.Index}]: {m}"
    match err with
    | Some m -> Error m
    | None -> Ok { Written = List.ofSeq written; Existing = List.ofSeq existing; Dropped = dropped }

/// Run handoff: entries keyed by run key and item index.
let write (root: string) (date: string) (cap: int) (p: Provenance) (items: Item list) : Result<Outcome, string> =
    writeWith (fun it -> entryId p.Run it.Index) root date cap p items

/// One line for the `step done` output; "" when the handoff carried no items.
let summaryLine (cap: int) (itemCount: int) (o: Outcome) : string =
    if itemCount = 0 then ""
    else
        let dropped = if o.Dropped > 0 then $", {o.Dropped} dropped over the cap of {cap} per session" else ""
        let again = if o.Existing.IsEmpty then "" else $", {o.Existing.Length} already recorded"
        $"memory: {o.Written.Length} entries written{again}{dropped}"

/// T021: the handoff files are found on disk by `Memory.handoffSections`, so a handoff has one record whatever the number of
/// calls. When an index exists it is brought up to date now (a missing index is built from the disk on the next `recall`).
let refreshIndex (root: string) : unit =
    try
        if File.Exists(Memory.indexFile root) then Memory.reindexAll root |> ignore
    with _ -> ()

/// What `step done` calls once it has accepted a run handoff and stamped it on disk: writes the `memory[]` entries (T015) and
/// indexes the handoff once as source `run_handoff` (T021). Returns the line for the output, "" when there is nothing to say.
let acceptRun (root: string) (date: string) (cap: int) (p: Provenance) (handoff: JsonObject) : string =
    let line =
        match parseItems handoff with
        | Ok(_ :: _ as items) ->
            match write root date cap p items with
            | Ok oc -> summaryLine cap items.Length oc + "\n"
            | Error m -> $"memory: not written ({m})\n"
        | _ -> ""
    refreshIndex root
    line

// ---------------------------------------------------------------------------
// Session handoff: `memory add --session-handoff` (FR-003)
// ---------------------------------------------------------------------------

/// Items of a session handoff file: either `{"memory": [...]}` or a bare array.
let private readSessionFile (path: string) : Result<Item list, string list> =
    try
        match JsonNode.Parse(File.ReadAllText path) with
        | :? JsonArray as a ->
            let o = JsonObject()
            o["memory"] <- a.DeepClone()
            parseItems o
        | :? JsonObject as o -> parseItems o
        | _ -> Error [ "the session handoff file is not a JSON object or array" ]
    with e -> Error [ $"cannot read the session handoff file: {e.Message}" ]

/// Session handoff for checkpoint and session end. Entries are `origin: handoff`, author `agent`, state `accepted`, provenance
/// `session`, and keyed by session and content, so a repeated call writes nothing twice.
/// Without `--file` the file is `_code_agent/ID/session-handoff.json` (`Memory.sessionHandoffPath`); a valid file at that path
/// is also indexed once as source `session_handoff` (T021).
/// Usage: memory add --session-handoff --session ID [--file PATH] [--commit SHA] [--cap N] [--target DIR]
let runSessionHandoff (root: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (opts: Map<string, string>) : int =
    let get k = Map.tryFind k opts
    match get "--session" with
    | Some session when session.Trim() <> "" ->
        let file = get "--file" |> Option.defaultValue (Memory.sessionHandoffPath (session.Trim()))
        let path = if Path.IsPathRooted file then file else Path.Combine(root, file)
        let cap = get "--cap" |> Option.bind (fun s -> match Int32.TryParse s with | true, n when n > 0 -> Some n | _ -> None) |> Option.defaultValue defaultCap
        let p = { Session = session.Trim(); Run = "session-" + session.Trim(); Commit = get "--commit" }
        let date = now.ToString("yyyy-MM-dd")
        match readSessionFile path with
        | Error ms ->
            for m in ms do err.WriteLine $"refused: {m}"
            err.WriteLine "Nothing was written."
            1
        | Ok items ->
            match problems date p items with
            | _ :: _ as ms ->
                for m in ms do err.WriteLine $"refused: {m}"
                err.WriteLine "Nothing was written."
                1
            | [] ->
                match writeWith (contentId p.Session) root date cap p items with
                | Error m ->
                    err.WriteLine $"refused: {m}"
                    1
                | Ok o ->
                    refreshIndex root
                    out.WriteLine(
                        (summaryLine cap items.Length o |> fun s -> if s = "" then "memory: 0 entries written" else s)
                        + (if o.Written.IsEmpty then "" else " (" + String.Join(", ", o.Written) + ")"))
                    0
    | _ ->
        err.WriteLine "usage: agentic-tool memory add --session-handoff --session ID [--file PATH] [--commit SHA] [--cap N] [--target DIR]"
        1

/// `checkpoint done <session> ...` captures the session handoff when its file `_code_agent/<session>/session-handoff.json`
/// exists (spec 016 T017). `Checkpoint.fs` compiles before `Memory.fs`, so `Program.fs` calls this after `Checkpoint.run`. A
/// refused or failing capture is reported and never changes the checkpoint's exit code. Returns true when a capture ran.
let atCheckpoint (root: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (args: string list) : bool =
    match args with
    | "done" :: session :: _ when File.Exists(Path.Combine(root, Memory.sessionHandoffPath session)) ->
        runSessionHandoff root now out err (Map.ofList [ "--session", session ]) |> ignore
        true
    | _ -> false
