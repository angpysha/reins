module Agentic.Tool.PlanTasks

// Spec 020 FR-037: the tasks of an accepted plan: what each is, how far it is, and which other ones it waits for. An order is
// only what somebody wrote down: the tracker's exported issues, or a card `step next` held back. Pure, but for `trackerOrders`.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.RunState

type Item =
    { Id: string
      Title: string
      Files: string list
      WorkKind: string option }

let private text (n: JsonNode | null) : string option =
    match n with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

/// The items of `outputs.parallel_tasks` of a handoff, in their order.
let itemsOf (handoff: JsonObject) : Result<Item list, string> =
    match handoff["outputs"] with
    | :? JsonObject as o ->
        match o["parallel_tasks"] with
        | :? JsonArray as items ->
            let read =
                [ for n in items ->
                      match n with
                      | :? JsonObject as t ->
                          text t["id"]
                          |> Option.filter (fun id -> id.Trim() <> "")
                          |> Option.map (fun id ->
                              let title = text t["title"]
                              { Id = id; Title = defaultArg title ""
                                Files = (match t["files"] with :? JsonArray as fs -> fs |> Seq.choose text |> Seq.toList | _ -> [])
                                // as on its card: a `[fix]` in the title counts too
                                WorkKind = fst (Evidence.resolveWorkKind (text t["work_kind"]) title None) })
                      | _ -> None ]
            if read |> List.forall Option.isSome then Ok(read |> List.choose id |> List.distinctBy (fun i -> i.Id)) else Error "an item of parallel_tasks has no id"
        | _ -> Error "outputs.parallel_tasks is not a list"
    | _ -> Error "it has no outputs"

// ---------------------------------------------------------------------------
// How far a task is
// ---------------------------------------------------------------------------

/// A run record of the task. `Implements`: its card makes the change; else it is a diagnose card, or one that only looks at it.
type Card = { Implements: bool; State: RunState }

/// What is known of the run as a whole.
type Stand =
    { /// The lane has a gate that reads the review.
      HasReview: bool
      Approved: bool
      Completed: bool }

/// The implement card was accepted.
let isAccepted (cards: Card list) : bool = cards |> List.exists (fun c -> c.Implements && c.State = Closed)

/// The state in the words of the contract. `held`: something it waits for is open.
let stateOf (stand: Stand) (held: bool) (cards: Card list) : string =
    let isOut (c: Card) = match c.State with Opened | Dispatched | Rejected | Stale -> true | Closed | Failed | Aborted -> false
    if cards |> List.exists (fun c -> c.State = Failed) then "failed"
    elif cards |> List.exists isOut then "in_progress"
    elif isAccepted cards then (if stand.HasReview && not stand.Approved && not stand.Completed then "in_review" else "done")
    elif held then "waiting"
    else "ready"

// ---------------------------------------------------------------------------
// What it waits for
// ---------------------------------------------------------------------------

type Why =
    | Tracker
    | Files

let whyName (w: Why) = match w with Tracker -> "tracker" | Files -> "files"

/// The other tasks of the plan a task waits for, in the order of the plan. `tracker` and `held` give what it waits for by id;
/// the tracker goes before a card that was held back.
let waitsOf (plan: Item list) (tracker: string -> string list) (held: string -> (string * Why) list) (id: string) : (string * Why) list =
    let named = [ for x in tracker id -> x, Tracker ] @ held id
    [ for other in plan do
          if other.Id <> id then
              match named |> List.filter (fun (x, _) -> x = other.Id) |> List.map snd with
              | [] -> ()
              | whys -> yield other.Id, (if List.contains Tracker whys then Tracker else Files) ]

/// The cards `step next` held back (`batch_serialized`) since `since`: the task, and the one it was held for. The journal goes
/// on over a restart of the lane and an event does not name its run, but no card of a plan is held before the plan began.
let heldSince (since: DateTime) (events: Journal.JournalEvent list) : Map<string, (string * Why) list> =
    [ for e in events do
          if e.Type = "batch_serialized" && RunGuard.parseTime e.At |> Option.exists (fun t -> t >= since) then
              match text e.Payload["task_id"], text e.Payload["held_by"] with
              | Some id, Some by -> yield id, (by, (if text e.Payload["reason"] = Some "dependency" then Tracker else Files))
              | _ -> () ]
    |> List.groupBy fst
    |> List.map (fun (id, xs) -> id, List.map snd xs)
    |> Map.ofList

/// The kinds of a dependency that make an issue wait, as in `Runs.checkTaskIds`.
let private waiting = set [ "blocks"; "conditional-blocks"; "waits-for" ]

/// The orders in one line of `.beads/issues.jsonl`: the issue, and the one it waits for. A line that cannot be read has none.
let ordersIn (line: string) : (string * string) list =
    if not (line.Contains "depends_on_id") then []
    else
        try
            use doc = JsonDocument.Parse line
            let str (e: JsonElement) (name: string) =
                match e.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> string (v.GetString())
                | _ -> ""
            match doc.RootElement.TryGetProperty "dependencies" with
            | true, deps when deps.ValueKind = JsonValueKind.Array ->
                [ for d in deps.EnumerateArray() do
                      if d.ValueKind = JsonValueKind.Object && waiting.Contains(str d "type") then
                          match str d "issue_id", str d "depends_on_id" with
                          | "", _ | _, "" -> ()
                          | order -> yield order ]
            | _ -> []
        with _ -> []

/// So much of the export is read.
let maxExportBytes = 20 <<< 20

type Orders =
    { Of: Map<string, string list>
      /// The export is longer than what is read of it.
      Cut: bool }

let noOrders : Orders = { Of = Map.empty; Cut = false }

/// The orders in the exported issues of beads. No export: none. Throws when it is there and cannot be read.
let trackerOrders (workspace: string) : Orders =
    let path = Path.Combine(workspace, ".beads", "issues.jsonl")
    if not (File.Exists path) then noOrders
    else
        use stream = Registry.openShared path
        let bytes = Array.zeroCreate<byte> (int (min (int64 maxExportBytes) stream.Length))
        let n = stream.ReadAtLeast(Span bytes, bytes.Length, false)
        use reader = new StreamReader(new MemoryStream(bytes, 0, n), Encoding.UTF8)
        let found = ResizeArray<string * string>()
        let mutable line = reader.ReadLine()
        while not (isNull line) do
            found.AddRange(ordersIn (string line))
            line <- reader.ReadLine()
        { Of = found |> Seq.toList |> List.groupBy fst |> List.map (fun (id, xs) -> id, List.map snd xs) |> Map.ofList; Cut = stream.Length > int64 maxExportBytes }
