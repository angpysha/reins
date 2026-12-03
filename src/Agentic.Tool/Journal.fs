module Agentic.Tool.Journal

// Events journal for dynamic agent dispatch: the typed envelope `{at, type, agent?, payload}`
// (data-model.md "Events"). Encode and parse are pure; only `append` and `readAll` touch the disk.
// The writer always ends a line with "\n"; the reader accepts "\n" and "\r\n".

open System
open System.IO
open System.Text.Json.Nodes

type JournalEvent =
    { At: string
      Type: string
      Agent: string option
      Payload: JsonObject }

/// Result of parsing one journal line.
type ParsedLine =
    | Event of JournalEvent
    /// Valid JSON object without a `type` (the older `{ts, phase, step, ...}` log lines): skipped silently.
    | Foreign
    /// Not valid JSON, not an object, or a broken envelope: skipped and reported.
    | Malformed of string

/// A skipped line: 1-based line number, the text and why it was skipped.
type MalformedLine =
    { LineNo: int
      Text: string
      Reason: string }

/// One compact JSON line (no trailing newline). Field order: at, type, agent (only when non-blank), payload.
/// The payload is cloned, so the caller's node keeps its parent.
let encode (e: JournalEvent) : string =
    let line = JsonObject()
    line["at"] <- JsonValue.Create(e.At)
    line["type"] <- JsonValue.Create(e.Type)
    match e.Agent with
    | Some a when not (String.IsNullOrWhiteSpace(a)) -> line["agent"] <- JsonValue.Create(a)
    | _ -> ()
    line["payload"] <- e.Payload.DeepClone()
    line.ToJsonString()

let private stringField (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v ->
        let mutable s = null
        if v.TryGetValue<string>(&s) && not (isNull s) then Some s else None
    | _ -> None

let parseLine (text: string) : ParsedLine =
    let parsed =
        try
            Ok(JsonNode.Parse(text))
        with ex ->
            Error ex.Message
    match parsed with
    | Error msg -> Malformed(sprintf "invalid json: %s" msg)
    | Ok(:? JsonObject as o) ->
        match o["type"] with
        | null -> Foreign
        | _ ->
            match stringField o "type", stringField o "at", o["payload"] with
            | Some t, Some at, (:? JsonObject as payload) ->
                Event
                    { At = at
                      Type = t
                      Agent = stringField o "agent"
                      Payload = payload.DeepClone().AsObject() }
            | None, _, _ -> Malformed "type is not a string"
            | _, None, _ -> Malformed "missing or non-string at"
            | _ -> Malformed "missing or non-object payload"
    | Ok _ -> Malformed "not a json object"

/// Parse a whole journal text. Blank lines are ignored; "\n" and "\r\n" both split lines.
let parseText (text: string) : JournalEvent list * MalformedLine list =
    let events = ResizeArray<JournalEvent>()
    let bad = ResizeArray<MalformedLine>()
    let lines = text.Split('\n')
    for i in 0 .. lines.Length - 1 do
        let line = lines[i].TrimEnd('\r')
        if not (String.IsNullOrWhiteSpace(line)) then
            match parseLine line with
            | Event e -> events.Add(e)
            | Foreign -> ()
            | Malformed reason -> bad.Add({ LineNo = i + 1; Text = line; Reason = reason })
    List.ofSeq events, List.ofSeq bad

let filterByType (eventType: string) (events: JournalEvent list) : JournalEvent list =
    events |> List.filter (fun e -> e.Type = eventType)

// ---------------------------------------------------------------------------
// File IO (the only impure part)
// ---------------------------------------------------------------------------

/// Append one line plus "\n", creating the directory when needed.
let appendLine (path: string) (line: string) : unit =
    let dir = Path.GetDirectoryName(path)
    if not (String.IsNullOrWhiteSpace(dir)) then
        PathSafety.SafeDir.CreateDirectory(dir) |> ignore
    PathSafety.SafeFile.AppendAllText(path, line + "\n")

/// Append one event as a single line.
let append (path: string) (e: JournalEvent) : unit = appendLine path (encode e)

/// Read every event; a missing file gives no events. Malformed lines are skipped and returned.
let readAll (path: string) : JournalEvent list * MalformedLine list =
    if File.Exists(path) then parseText (File.ReadAllText(path)) else [], []
