module Agentic.Tool.Panel

// `reins panel --json [--chat ID]` (spec 022 step 5a-2): the few fields for a panel beside a chat, cut from the hub document with words
// ready to be shown. It is asked after every turn, so it reads only what is written down: no git, and nothing is noted. A question in a
// panel was not shown to the human, so no clock starts here.

open System
open System.Globalization
open System.IO
open System.Text.Json.Nodes

let private usage = "usage: reins panel --json [--chat ID]"

let private maxItems = 5

let private text (s: string) : JsonNode | null = JsonValue.Create(Proof.visible s)
let private orNull (s: string option) : JsonNode | null = match s with Some s -> text s | None -> null
let private texts (items: string list) : JsonNode = JsonArray([| for s in items -> text s |])
/// A name in the row, so that what waits still has its place. The end stays too: it tells it from others that begin the same.
let private short (name: string) : string =
    let name = Globalization.StringInfo(Proof.visible name)
    if name.LengthInTextElements <= 24 then name.String else name.SubstringByTextElements(0, 12) + "…" + name.SubstringByTextElements(name.LengthInTextElements - 11)
let private str = Queue.str
let private objects = Queue.objects

/// The folder a session works in: its copy, or the workspace.
let private folderOf (w: JsonObject) (s: JsonObject) : string = match str s "copy" with "" -> str w "path" | copy -> copy

/// The session of the chat, and the key of the card when the chat works on one. Of several the one that still runs, then the newest.
let private sessionOf (w: JsonObject) (chat: string) : (JsonObject * string option) option =
    let sessions = objects w "sessions" |> List.sortBy (fun s -> HubData.sessionRollup (str s "status") = HubData.Idle) // stable
    let runsHere (s: JsonObject) = RunGuard.lastChat (folderOf w s) (str s "session") |> Option.exists (StepSessions.sameChat chat)
    match sessions |> List.tryFind runsHere with
    | Some s -> Some(s, None)
    | None ->
        sessions
        |> List.map (folderOf w)
        |> List.distinct
        |> List.tryPick (fun folder ->
            StepSessions.ofChat folder chat
            |> List.filter (fun b -> not b.Refused)
            |> List.tryPick (fun b -> sessions |> List.tryFind (fun s -> folderOf w s = folder && str s "session" = b.Session) |> Option.map (fun s -> s, Some b.Key)))

/// What deserves attention in the review the human is asked for (FR-028, FR-034), and the mark of haste as the page has it (FR-032).
let private marksOf (folder: string) (s: JsonObject) : string list =
    match s["review"] with
    | :? JsonObject as r ->
        match r["parts"] with
        | :? JsonArray ->
            let parts = objects r "parts"
            let kinds (p: JsonObject) = objects p "marks" |> List.map (fun m -> str m "kind")
            let marked = parts |> List.filter (fun p -> not (kinds p).IsEmpty) |> List.length
            let total = match r["parts_total"] with :? JsonValue as n -> n.GetValue<int>() | _ -> parts.Length
            [ if marked > 0 then $"""{marked} of {total} files {(if marked = 1 then "is" else "are")} marked"""
              match parts |> List.filter (fun p -> List.contains ReviewMarks.destructive (kinds p)) with
              | [] -> ()
              | [ p ] -> $"""a destructive operation: {str p "path"}"""
              | first :: rest -> $"""destructive operations: {str first "path"} and {ReviewParts.counted rest.Length "more file"}"""
              if not (Pace.hurriedBefore folder (str s "session") [ for p in parts -> str p "path" ]).IsEmpty then "a file of it was approved in haste before" ]
        | _ -> [ "nobody listed the files yet, so what is marked is not known" ]
    | _ -> []

let private usageOf (s: JsonObject) : string option =
    match s["usage"] with
    | :? JsonObject as u ->
        match u["total"] with
        | :? JsonObject as t when t["calls"].GetValue<int64>() > 0L ->
            let usd = match t["usd"] with :? JsonValue as v -> $", {Usage.usdText (v.GetValue<decimal>())} estimated" | _ -> ""
            Some $"""{Usage.countText (t["tokens"].GetValue<int64>())} tokens{usd}"""
        | _ -> None
    | _ -> None

/// `here`: the folder of the workspace the chat is in.
let document (hub: JsonObject) (here: string option) (chat: string option) : JsonObject =
    let items, unread = Queue.listOf hub
    let waiting = items |> List.filter Queue.waits
    let hereId = here |> Option.map (Dashboard.ofWorkspace >> HubData.workspaceId) |> Option.defaultValue ""
    let workspace = objects hub "workspaces" |> List.tryFind (fun w -> str w "id" = hereId && str w "availability" = "ok")
    let session = Option.map2 sessionOf workspace chat |> Option.flatten
    let isMine (i: JsonObject) = session |> Option.exists (fun (s, _) -> str i "workspace" = hereId && str i "session" = str s "session")
    let mine, others = waiting |> List.partition isMine
    let waiting = mine @ others
    // of the session of this chat the row says it too; of another one the pane, or one old file would hold the row in every chat
    let mineBroken, othersBroken = Queue.sessionProblems hub |> List.partition (fun (w, s, _) -> str w "id" = hereId && session |> Option.exists (fun (mine, _) -> str mine "session" = str s "session"))
    // a journal line that was cut short takes nothing from what waits, and stays for ever
    let hides = mineBroken |> List.tryPick (fun (_, s, p) -> if p.StartsWith("events.jsonl", StringComparison.Ordinal) then None else Some($"""{short (str s "session")} could not be read in full""", p))
    let row =
        waiting
        |> List.tryFind (fun i -> (Queue.laterText i).IsNone)
        |> Option.map (fun i ->
            let place = if isMine i then short (str i "session") else $"""{short (str i "workspace_name")} / {short (str i "session")}"""
            let asked = (str i "asked").TrimEnd '.'
            let asked = if asked.Length > 80 then asked.Substring(0, 77) + "..." else asked
            $"reins: {place} waits: {asked}" + (if waiting.Length > 1 then $" · {waiting.Length} in the queue" else "") + (match hides with Some(what, _) -> $" · {what}" | None -> ""))
        |> Option.orElse (hides |> Option.map (fun (what, why) -> $"reins: {what}: {why}"))
    let itemJson (i: JsonObject) : JsonNode =
        let o = JsonObject()
        o["id"] <- text (str i "id")
        o["asked"] <- text (str i "asked")
        o["workspace"] <- text (str i "workspace_name")
        o["session"] <- text (str i "session")
        o["since"] <- orNull (match str i "since" with "" -> None | t -> Some t)
        o["later"] <- orNull (Queue.laterText i)
        o["here"] <- JsonValue.Create(isMine i)
        o
    let sessionJson (w: JsonObject) (s: JsonObject, card: string option) : JsonNode =
        let question = items |> List.tryFind (fun i -> str i "workspace" = hereId && str i "session" = str s "session" && str i "kind" <> "usage_limit")
        let steps = objects s "current" |> List.filter (fun c -> card |> Option.forall ((=) (str c "key"))) |> List.map (fun c -> $"""{str c "key"}: {str c "state"}""")
        let o = JsonObject()
        o["name"] <- text (str s "session")
        o["state"] <- text ((str s "status").Replace('_', ' '))
        o["steps"] <- texts (if steps.Length > 4 then List.truncate 3 steps @ [ $"and {steps.Length - 3} more" ] else steps)
        o["question"] <-
            match question with
            | Some i ->
                let q = JsonObject()
                q["id"] <- text (str i "id")
                q["asked"] <- text (str i "asked")
                q["answered"] <- JsonValue.Create(str i "answer_recorded" <> "")
                q :> JsonNode
            | None -> null
        o["marks"] <- texts (match question with Some i when Queue.waits i && str i "kind" = "gate" -> marksOf (folderOf w s) s | _ -> [])
        o["usage"] <- orNull (usageOf s)
        o
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["generated_at"] <- text (str hub "generated_at")
    let read = match DateTimeOffset.TryParse(str hub "generated_at", CultureInfo.InvariantCulture) with true, at -> at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) | _ -> ""
    o["read"] <- text read
    o["row"] <- orNull row
    o["workspace"] <- orNull (workspace |> Option.map (fun w -> str w "name"))
    o["session"] <- (Option.map2 sessionJson workspace session |> Option.toObj)
    o["waiting"] <- JsonValue.Create waiting.Length
    o["items"] <- JsonArray([| for i in List.truncate maxItems waiting -> itemJson i |])
    o["more"] <- JsonValue.Create(max 0 (waiting.Length - maxItems))
    // by which rules this workspace is checked is a warning too: it hides nothing that waits
    let home = match workspace with Some w -> PipelineHome.homeLines (str w "path") | None -> []
    o["warnings"] <- texts (home @ (items |> List.filter Queue.isWarning |> List.map (fun i -> str i "asked") |> List.distinct))
    o["problems"] <- texts (List.map Queue.problemText mineBroken @ [ for w in unread -> $"""not read: {str w "name"}: {str w "why"}""" ] @ Queue.lines hub "problems" @ List.map Queue.problemText othersBroken)
    o

/// `hub` builds the document. 0, or 2 for wrong arguments.
let runWith (hub: unit -> JsonObject) (here: string option) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let rec parse (rest: string list) (json: bool) (chat: string option) =
        match rest with
        | [] when json -> Ok chat
        | "--json" :: tail -> parse tail true chat
        | "--chat" :: id :: tail when id.Trim() <> "" -> parse tail json (Some(id.Trim()))
        | [] -> Error "the panel is for a program; --json says so. For yourself: reins queue"
        | x :: _ -> Error $"unknown or incomplete argument '{HandoffRules.oneLine x}'"
    match parse args false None with
    | Error e ->
        err.WriteLine $"ERROR {e}\n{usage}"
        2
    | Ok chat ->
        out.WriteLine((document (hub ()) here chat).ToJsonString PipelineHome.jsonOptions)
        0

let run (home: string) (cwd: string) (args: string list) : int =
    let here = Runs.projectRootFrom cwd
    let hub () = (HubData.Reader(Queue.probes (HubData.systemProbes ()))).Build(Dashboard.inputOf (Dashboard.parseArgs (defaultArg here cwd) []) home)
    runWith hub here Console.Out Console.Error args
