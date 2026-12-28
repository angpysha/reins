module Agentic.Tool.Queue

// `reins queue` (spec 022 FR-006, FR-007): what waits for the human in all registered workspaces. It is the attention list of
// the hub document, not a second source; only the state of git is left out, which no item needs. It answers nothing: every
// item says where and how it is answered.

open System
open System.Globalization
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions

let private usage = "usage: reins queue [--json]\n       reins queue later <item> [--until TIME] [--note TEXT]"

let str (o: JsonObject) (key: string) : string =
    match o[key] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> HandoffRules.oneLine s | _ -> "")
    | _ -> ""

let objects (o: JsonObject) (key: string) : JsonObject list =
    match o[key] with
    | :? JsonArray as a -> [ for n in a do match n with :? JsonObject as x -> x | _ -> () ]
    | _ -> []

/// No git: an item needs none, and it is what takes time.
let probes (real: HubData.Probes) : HubData.Probes =
    { real with SpecifyOnPath = (fun () -> false); GitState = (fun _ -> Error "not read") }

/// `30m`, `4h`, `2d`, or a date with or without a time; without a zone it is the time of this computer.
let parseUntil (now: DateTime) (text: string) : Result<DateTime, string> =
    let span = Regex.Match(text.Trim(), @"\A(\d{1,4})\s*([mhd])\z", RegexOptions.CultureInvariant)
    let time =
        if span.Success then
            let n = float (int span.Groups[1].Value)
            Some(now + (match span.Groups[2].Value with "m" -> TimeSpan.FromMinutes n | "h" -> TimeSpan.FromHours n | _ -> TimeSpan.FromDays n))
        else
            let formats = [| "yyyy-MM-dd"; "yyyy-MM-dd HH:mm"; "yyyy-MM-ddTHH:mm"; "yyyy-MM-ddTHH:mm:ss"; "yyyy-MM-ddTHH:mmK"; "yyyy-MM-ddTHH:mm:ssK" |]
            match DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal ||| DateTimeStyles.AdjustToUniversal) with
            | true, t -> Some t
            | _ -> None
    match time with
    | None -> Error $"'{HandoffRules.oneLine text}' is no time; write for example 4h, 2d, 2026-12-31 or \"2026-12-31 09:00\""
    | Some t when t <= now -> Error $"{HandoffRules.oneLine text} is not in the future"
    | Some t -> Ok t

let private local (stamp: string) : string =
    match DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal ||| DateTimeStyles.AssumeUniversal) with
    | true, t -> t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
    | _ -> "a time that is not known"

let laterText (item: JsonObject) : string option =
    match item["later"] with
    | :? JsonObject as l ->
        let until = match str l "until" with "" -> "" | t -> $" until {local t}"
        let note = match str l "note" with "" -> "" | n -> $": {n}"
        Some $"put off{until}{note}"
    | _ -> None

/// The list with the name and the folder of the workspace on every item, and the workspaces that could not be read.
let listOf (hub: JsonObject) : JsonObject list * JsonObject list =
    let workspaces = objects hub "workspaces"
    let byId = workspaces |> List.map (fun w -> str w "id", w) |> Map.ofList
    let items =
        [ for a in objects hub "attention" do
              let x = a.DeepClone().AsObject()
              x["workspace_name"] <- JsonValue.Create(byId.TryFind(str a "workspace") |> Option.map (fun w -> str w "name") |> Option.defaultValue (str a "workspace"))
              x ]
    let unread =
        [ for w in workspaces do
              if List.contains (str w "availability") [ "path_unavailable"; "manifest_error" ] then
                  let x = JsonObject()
                  x["name"] <- JsonValue.Create(str w "name")
                  x["path"] <- JsonValue.Create(str w "path")
                  x["why"] <- JsonValue.Create(match w["problems"] with :? JsonArray as p when p.Count > 0 -> HandoffRules.oneLine(string p[0]) | _ -> str w "availability")
                  x ]
    items, unread

let lines (o: JsonObject) (key: string) : string list = match o[key] with :? JsonArray as a -> [ for x in a -> HandoffRules.oneLine (string x) ] | _ -> []

/// What could not be read in the sessions, with the workspace and the session: a question there is not in the list. Temporary
/// workspaces are left out, as in the list.
let sessionProblems (hub: JsonObject) : (JsonObject * JsonObject * string) list =
    [ for w in objects hub "workspaces" do
          if not (match w["temporary"] with :? JsonValue as v -> v.GetValueKind() = Text.Json.JsonValueKind.True | _ -> false) then
              for s in objects w "sessions" do
                  for p in lines s "problems" do w, s, p ]

let problemText (w: JsonObject, s: JsonObject, problem: string) : string = $"""{str w "name"} / {str s "session"}: {problem}"""

/// What could not be read, beside whole workspaces.
let problemsOf (hub: JsonObject) : string list = lines hub "problems" @ (sessionProblems hub |> List.map problemText)

/// It asks for nothing.
let isWarning (i: JsonObject) : bool = List.contains (str i "kind") [ "usage_limit"; "key_change" ]

/// Not answered, or not so that it counts.
let waits (i: JsonObject) : bool = not (isWarning i) && str i "answer_recorded" = ""

let private render (out: TextWriter) (hub: JsonObject) =
    let items, unread = listOf hub
    let problems = problemsOf hub
    let waiting = items |> List.filter waits |> List.length
    let warnings = items |> List.filter isWarning |> List.length
    let answered = items.Length - waiting - warnings
    out.WriteLine(
        (if waiting = 0 then "Nothing waits for you" else (if waiting = 1 then "1 item waits for you" else $"{waiting} items wait for you"))
        + (if answered > 0 then $", {answered} answered and not picked up yet" else "")
        + (if warnings > 0 then ", " + ReviewParts.counted warnings "warning" else "")
        + (if problems.IsEmpty && unread.IsEmpty then "" else ", and something could not be read (see the end)"))
    for i in items do
        let place = [ (if str i "kind" = "key_change" then "your keys" else str i "workspace_name"); (match str i "repo" with "." -> "" | r -> r); str i "session" ] |> List.filter (fun s -> s <> "")
        out.WriteLine ""
        out.WriteLine $"""{str i "id"}  {String.Join(" / ", place)}  since {local (str i "since")}"""
        out.WriteLine $"""  asked:        {str i "asked"}"""
        if str i "detail" <> "" then out.WriteLine $"""  detail:       {str i "detail"}"""
        out.WriteLine $"""  stands still: {str i "blocks"}"""
        if str i "answer_recorded" <> "" then out.WriteLine $"""  answered:     {str i "answer_recorded"}; the agent has not picked it up yet"""
        out.WriteLine $"""  answer:       {str i "how"}"""
        if str i "folder" <> "" then out.WriteLine $"""  folder:       {str i "folder"}"""
        laterText i |> Option.iter (fun l -> out.WriteLine $"  later:        {l}")
    if not unread.IsEmpty then
        out.WriteLine ""
        for w in unread do out.WriteLine $"""not read: {str w "name"} ({str w "path"}): {str w "why"}"""
    for p in problems do out.WriteLine $"problem: {p}"

let asJson (doc: JsonObject) : JsonObject =
    let items, unread = listOf doc
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["generated_at"] <- (match doc["generated_at"] with null -> null | n -> n.DeepClone())
    o["items"] <- JsonArray([| for i in items -> i :> JsonNode | null |])
    o["not_read"] <- JsonArray([| for w in unread -> w :> JsonNode | null |])
    o["problems"] <- JsonArray([| for p in problemsOf doc -> JsonValue.Create p :> JsonNode | null |])
    o

type NotPutOff =
    | Wrong of string
    | NotThere of string
    | NotWritten of string

/// Marks an item as put off, for the console and the dashboard. Ok: the line that says so.
let later (hub: unit -> JsonObject) (now: DateTime) (id: string) (until: string option) (note: string option) : Result<string, NotPutOff> =
    let note = HandoffRules.oneLine((defaultArg note "").Trim())
    match (match until with Some u -> parseUntil now u |> Result.map Some | None -> Ok None) with
    | Error e -> Error(Wrong e)
    | Ok _ when note.Length > 200 -> Error(Wrong $"the note has {note.Length} characters; 200 are the limit")
    | Ok until ->
        match objects (hub ()) "attention" |> List.tryFind (fun i -> str i "id" = id.ToLowerInvariant()) with
        | None -> Error(NotThere $"no item '{HandoffRules.oneLine id}' waits now; reins queue shows them")
        | Some i ->
            HubData.putOff (str i "id") { Until = until; Note = note; At = now } now
            |> Result.mapError NotWritten
            |> Result.map (fun () ->
                let until = match until with Some t -> $" until {local (Runs.utcStamp t)}" | None -> ""
                let whose, goesOn = match str i "session" with "" -> "your keys", "" | s -> s, ", and its session goes on waiting"
                $"""marked {str i "id"} ({whose}: {str i "asked"}) as put off{until}. It stays in the list{goesOn}""")

/// `hub` builds the document. 0; 1 for an item that is not there or a mark that cannot be written; 2 for wrong arguments.
let runWith (hub: unit -> JsonObject) (out: TextWriter) (err: TextWriter) (now: DateTime) (args: string list) : int =
    let wrong (why: string) =
        err.WriteLine $"ERROR {why}\n{usage}"
        2
    match args with
    | [] ->
        render out (hub ())
        0
    | [ "--json" ] ->
        out.WriteLine((asJson (hub ())).ToJsonString PipelineHome.jsonOptions)
        0
    | "later" :: rest ->
        let rec parse (xs: string list) (item: string option) (until: string option) (note: string option) =
            match xs with
            | [] -> Ok(item, until, note)
            | "--until" :: v :: t -> parse t item (Some v) note
            | "--note" :: v :: t -> parse t item until (Some v)
            | x :: t when item.IsNone && not (x.StartsWith '-') -> parse t (Some x) until note
            | x :: _ -> Error $"unexpected argument '{x}'"
        match parse rest None None None with
        | Error e -> wrong e
        | Ok(None, _, _) -> wrong "queue later needs an item; reins queue shows them"
        | Ok(Some id, until, note) ->
            match later hub now id until note with
            | Ok line ->
                out.WriteLine line
                0
            | Error(Wrong e) -> wrong e
            | Error(NotThere e | NotWritten e) ->
                err.WriteLine $"ERROR {e}"
                1
    | x :: _ -> wrong $"unknown argument '{HandoffRules.oneLine x}'"

let run (home: string) (cwd: string) (args: string list) : int =
    let hub () = (HubData.Reader(probes (HubData.systemProbes ()))).Build(Dashboard.inputOf (Dashboard.parseArgs (Runs.projectRootFrom cwd |> Option.defaultValue cwd) []) home)
    runWith hub Console.Out Console.Error DateTime.UtcNow args
