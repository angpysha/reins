module Agentic.Tool.LaunchEntry

// The entry of the dashboard in `.claude/launch.json` (spec 022 step 5a): the desktop app of Claude lists what stands there as
// servers to start with a click. The file belongs to the project, so one that is there keeps every sign it has.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

type Outcome =
    /// There was no file.
    | Made
    /// `autoVerify` is on in the file, or not said, which is the same.
    | Added of autoVerify: bool
    /// An entry with this name starts the dashboard already.
    | There of name: string
    | NotWritten of why: string

let private name = "reins dashboard"

/// The entry, each line but the first behind `indent`.
let entry (indent: string) : string =
    let unit = if indent.Contains '\t' then "\t" else "  "
    [ "{"
      $"{unit}\"name\": \"{name}\","
      unit + "\"runtimeExecutable\": \"reins\","
      unit + "\"runtimeArgs\": [\"dashboard\", \"--serve\", \"--port\", \"8765\"],"
      unit + "\"port\": 8765,"
      unit + "\"autoPort\": true"
      "}" ]
    |> String.concat ("\n" + indent)

let private textOf (n: JsonNode | null) =
    match n with
    | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>()
    | _ -> ""

let private startsDashboard (e: JsonObject) : bool =
    let list (key: string) = match e[key] with :? JsonArray as a -> a |> Seq.map textOf |> Seq.toList | _ -> []
    let command = String.Join(" ", textOf e["runtimeExecutable"] :: list "runtimeArgs")
    Regex.IsMatch(command, """(^|[\s/\\"'])reins(\.\w+)?["']?\s+dashboard\b""")

/// Where the list `configurations` ends and where its last entry begins, counted in bytes. The text was parsed before.
let private placesIn (json: byte[]) : int * int option =
    let mutable r = Utf8JsonReader(ReadOnlySpan<byte> json)
    let mutable inside = false
    let mutable last = None
    let mutable close = -1
    while close < 0 && r.Read() do
        if not inside then
            if r.CurrentDepth = 1 && r.TokenType = JsonTokenType.PropertyName && r.ValueTextEquals "configurations" then
                inside <- true
                r.Read() |> ignore // its `[`
        elif r.CurrentDepth = 1 then close <- int r.TokenStartIndex
        elif r.CurrentDepth = 2 && r.TokenType <> JsonTokenType.EndObject && r.TokenType <> JsonTokenType.EndArray then last <- Some(int r.TokenStartIndex)
    close, last

/// `text` with the entry behind the others.
let private withEntry (text: string) : string =
    let json = Encoding.UTF8.GetBytes text
    let chars (bytes: int) = Encoding.UTF8.GetCharCount(json, 0, bytes)
    let close, last = placesIn json
    let close, last = chars close, Option.map chars last
    let kept = text.Substring(0, close).TrimEnd() // up to the last entry, or to the `[`
    let newline = if text.Contains "\r\n" then "\r\n" else "\n"
    /// What stands before `at` in its line.
    let before (at: int) = text.Substring(0, at).Split('\n') |> Array.last
    let onOneLine = Regex.Replace(entry "", @"\n\s*", " ")
    let added =
        match last with
        | Some at when before at |> Seq.forall Char.IsWhiteSpace && before at <> "" -> $",\n{before at}{entry (before at)}" + text.Substring(kept.Length, close - kept.Length)
        | Some _ -> ", " + onOneLine + text.Substring(kept.Length, close - kept.Length)
        | None when text.Contains '\n' ->
            let outer = String(before close |> Seq.takeWhile Char.IsWhiteSpace |> Seq.toArray)
            let inner = outer + (if outer.Contains '\t' then "\t" else "  ")
            $"\n{inner}{entry inner}\n{outer}"
        | None -> onOneLine
    // the parts taken from the text have its line ends already
    kept + added.Replace("\r\n", "\n").Replace("\n", newline) + text.Substring close

let private strict = UTF8Encoding(false, true)

let private entriesOf (o: JsonObject) : JsonObject list =
    match o["configurations"] with
    | :? JsonArray as list -> list |> Seq.choose (function :? JsonObject as e -> Some e | _ -> None) |> Seq.toList
    | _ -> []

/// The entry that starts the dashboard, in a file with comments, which is read and not changed.
let private thereBesideComments (file: string) : string option =
    try
        match JsonNode.Parse(File.ReadAllText file, documentOptions = JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)) with
        | :? JsonObject as o -> entriesOf o |> List.tryFind startsDashboard |> Option.map (fun e -> textOf e["name"])
        | _ -> None
    with _ -> None

/// Puts the entry into the file of this folder. What cannot be changed without losing something stays as it is.
let add (folder: string) : string * Outcome =
    let file = Path.Combine(folder, ".claude", "launch.json")
    let change () =
        if not (File.Exists file) then
            PathSafety.SafeDir.CreateDirectory(Path.GetDirectoryName file) |> ignore
            let text = $"{{\n  \"version\": \"0.0.1\",\n  \"autoVerify\": false,\n  \"configurations\": [\n    {entry (String(' ', 4))}\n  ]\n}}\n"
            PathSafety.SafeFile.WriteNew(file, strict.GetBytes text)
            Made
        else
            let text = strict.GetString(File.ReadAllBytes file)
            let start = if text.StartsWith '\uFEFF' then 1 else 0
            match JsonNode.Parse(text.Substring start, documentOptions = JsonDocumentOptions(AllowDuplicateProperties = false)) with
            | :? JsonObject as o ->
                match o["configurations"] with
                | :? JsonArray ->
                    let entries = entriesOf o
                    match entries |> List.tryFind startsDashboard, entries |> List.exists (fun e -> textOf e["name"] = name) with
                    | Some e, _ -> There(textOf e["name"])
                    | None, true -> NotWritten $"an entry with the name \"{name}\" is in it and starts something else"
                    | None, false ->
                        PathSafety.SafeFile.Replace(file, text.Substring(0, start) + withEntry (text.Substring start))
                        Added(match o["autoVerify"] with :? JsonValue as v -> v.GetValueKind() <> JsonValueKind.False | _ -> true)
                | _ -> NotWritten "it has no list \"configurations\""
            | _ -> NotWritten "it is no JSON object"
    file,
    try PathSafety.withRoot folder change with
    | :? JsonException ->
        match thereBesideComments file with
        | Some name -> There name
        | None -> NotWritten "it is no plain JSON, or it has comments, which would be lost"
    | :? DecoderFallbackException -> NotWritten "it is no UTF-8"
    | :? IOException | :? UnauthorizedAccessException as e -> NotWritten e.Message
    | PathSafety.UnsafePath why -> NotWritten why
