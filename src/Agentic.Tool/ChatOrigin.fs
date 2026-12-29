module Agentic.Tool.ChatOrigin

// Spec 022, Q25: who sent the message an answer in the chat came in. The prompt hook cannot tell: a mod can send a message as if the
// human had typed it. Claude Code notes the sender in its own file of the chat, so that is looked up when the answer is used.
// The format is not documented; what is not known there is never taken for the human. No text of the chat leaves this module.

open System
open System.IO
open System.Text
open System.Text.Json

type Sender =
    | Human
    /// In words.
    | Other of who: string
    | NotKnown of why: string
    /// The host named the file of the chat, and it is not there to be read. It was there when the message came, so this is no gap of
    /// the host.
    | NoFile of why: string

/// How long the row of the message may take to be written.
let waitMs = 1000

type private Row =
    { Kind: string
      Name: string
      /// Changed before it was sent.
      Rewritten: bool
      /// It holds the text of the answer.
      Same: bool }

/// The file of this chat, when it lies in the folder of the host and no link leads out of it.
let private fileOf (chat: string option) (path: string) : string option =
    try
        match chat with
        | Some chat when Path.IsPathFullyQualified path && Path.GetFileName(path).Equals(chat + ".jsonl", StringComparison.OrdinalIgnoreCase) ->
            let real = PathSafety.realPath path
            if PathSafety.isLink path || PathSafety.isSpecialFile real || not (PathSafety.isUnder (PathSafety.realPath (UsageLogs.roots ()).Claude) real) then None else Some real
        | _ -> None
    with _ -> None

let private prop (e: JsonElement) (name: string) : JsonElement option =
    if e.ValueKind <> JsonValueKind.Object then None else match e.TryGetProperty name with | true, v -> Some v | _ -> None

let private text (e: JsonElement option) : string = match e with Some v when v.ValueKind = JsonValueKind.String -> string (v.GetString()) | _ -> ""

let private rowOf (id: string) (promptHash: string) (line: ReadOnlyMemory<byte>) : Row option =
    try
        use doc = JsonDocument.Parse line
        let o = doc.RootElement
        if text (prop o "type") <> "user" || text (prop o "promptId") <> id then None
        else
            let content = prop o "message" |> Option.bind (fun m -> prop m "content")
            let blocks = match content with Some c when c.ValueKind = JsonValueKind.Array -> List.ofSeq (c.EnumerateArray()) | _ -> []
            // what a tool gave back in the turn has the same id
            if blocks |> List.exists (fun b -> text (prop b "type") = "tool_result") then None
            else
                // the hook gets the text of all blocks; what stands between them there is not known
                let texts = [ for b in blocks do if text (prop b "type") = "text" then text (prop b "text") ]
                let said = [ text content; String.Join("\n", texts); String.Concat texts ]
                let origin = prop o "origin"
                Some
                    { Kind = text (origin |> Option.bind (fun x -> prop x "kind"))
                      Name = text (origin |> Option.bind (fun x -> prop x "name"))
                      Rewritten = (match prop o "promptRewritten" with Some v -> v.ValueKind = JsonValueKind.True | None -> false)
                      Same = said |> List.exists (fun s -> s <> "" && RunGuard.promptHash s = promptHash) }
    with _ -> None

/// The rows of the message in the last `size` bytes, in their order, and whether that was the whole file.
let private rowsIn (file: string) (size: int64) (id: string) (promptHash: string) : Row list * bool =
    use f = Registry.openShared file
    let from = max 0L (f.Length - size)
    f.Seek(from, SeekOrigin.Begin) |> ignore
    let bytes = Array.zeroCreate<byte> (int (f.Length - from))
    let read = f.ReadAtLeast(bytes.AsSpan(), bytes.Length, false)
    let wanted, toolResult = Encoding.UTF8.GetBytes $"\"{id}\"", "\"tool_result\""B
    let rec go (at: int) (rows: Row list) =
        if at >= read then List.rev rows
        else
            let next = match Array.IndexOf(bytes, '\n'B, at, read - at) with -1 -> read | i -> i
            let line = ReadOnlySpan<byte>(bytes, at, next - at)
            // most lines are of other messages, or long results of tools
            let row = if line.IndexOf(ReadOnlySpan<byte> wanted) < 0 || line.IndexOf(ReadOnlySpan<byte> toolResult) >= 0 then None else rowOf id promptHash (ReadOnlyMemory<byte>(bytes, at, next - at))
            go (next + 1) (match row with Some r -> r :: rows | None -> rows)
    go 0 [], (from = 0L)

let private megabyte = 1024L * 1024L

/// How far back a message is looked for.
let private farthest = 64L * megabyte

/// The rows with the text of the message, else all with its id: other rows of the turn have the same id.
let private find (file: string) (id: string) (promptHash: string) : Row list =
    [ megabyte; 8L * megabyte; farthest ]
    |> Seq.tryPick (fun size ->
        let rows, whole = rowsIn file size id promptHash
        match rows |> List.filter (fun r -> r.Same) with
        | [] when whole || size = farthest -> Some rows
        | [] -> None
        | same -> Some same)
    |> Option.defaultValue []

/// A row of the human is no proof then: a mod can send into the turn the human began, or change what the human typed.
let private textNotFound = "the file of the chat has the message with another text"

let private senderOf (rows: Row list) : Sender =
    let short (s: string) = let s = (Proof.visible (HandoffRules.oneLine s)).Trim() in if s.Length > 60 then s.Substring(0, 57) + "..." else s
    // without the text of the answer the rows may be of other messages of the turn; a plugin's, or a changed one, may still be it
    let isFound = rows |> List.exists (fun r -> r.Same)
    match rows |> List.tryFind (fun r -> r.Rewritten || r.Kind = "plugin" || (isFound && r.Kind <> "" && r.Kind <> "human")) with
    | Some r when r.Kind = "plugin" -> Other(if short r.Name = "" then "a plugin" else $"the plugin \"{short r.Name}\"")
    | Some r when r.Kind = "peer" -> Other "another session"
    | Some r when r.Kind = "task-notification" -> Other "a notice of the app"
    | Some r when r.Kind = "human" || r.Kind = "" -> Other "a program that changed the message before it was sent"
    | Some r -> Other $"something the host calls \"{short r.Kind}\""
    | None when not isFound -> NotKnown textNotFound
    | None when rows |> List.exists (fun r -> r.Kind = "") -> NotKnown "the host did not note it"
    | None -> Human

let private idRx = RegularExpressions.Regex(@"\A[0-9A-Za-z_-]{8,100}\z")

/// Who sent the message with the hash `promptHash` in `chat`. Waits at most about `waitMs` for a row that is not written yet.
let look (waitMs: int) (chat: string option) (promptHash: string) (from: RunGuard.SentIn option) : Sender =
    match from with
    | None -> NotKnown "the host gave no id of the message, or an older reins recorded it"
    | Some from when not (idRx.IsMatch from.Prompt) -> NotKnown "the host gave no id of the message"
    | Some from ->
        let clock = Diagnostics.Stopwatch.StartNew()
        let rec again () =
            let rows =
                match fileOf chat from.File with
                | None -> Error "the file of the chat is not where the host keeps it"
                | Some file when not (File.Exists file) -> if clock.ElapsedMilliseconds < int64 waitMs then Ok [] else Error "the file of the chat is gone"
                | Some file -> try Ok(find file from.Prompt promptHash) with _ -> Error "the file of the chat cannot be read"
            match rows with
            | Error why -> NoFile why
            | Ok rows when clock.ElapsedMilliseconds < int64 waitMs && not (rows |> List.exists (fun r -> r.Same)) ->
                Threading.Thread.Sleep 50
                again ()
            | Ok [] -> NotKnown "the file of the chat does not show the message"
            | Ok rows -> senderOf rows
        again ()

/// Whether an answer from the chat counts. `marked`: what it would approve that is marked. `sign`: the command of the human. `undo`:
/// what they run when the answer is not theirs.
/// Ok: it counts, with what there is to say about it.
let rule (sender: Sender) (marked: string option) (sign: string) (undo: string) : Result<string option, string> =
    match sender, marked with
    | Human, _ -> Ok None
    | Other who, _ -> Error $"the answer in the chat was not typed by the human: {who} sent it. It does not count and was taken back. The human types it in this chat, alone in a message, or signs it in a terminal: {sign}"
    | NotKnown why, Some marked -> Error $"who sent the answer in the chat is not known ({why}), and {marked}, so it needs the signature of the human, in the dashboard or in a terminal: {sign}"
    | NoFile why, _ -> Error $"who sent the answer in the chat cannot be told: the host named its file of the chat with the message, and now {why}. So it needs the signature of the human, in the dashboard or in a terminal: {sign}"
    | NotKnown why, None -> Ok(Some $"who sent the answer in the chat is not known ({why}). It counts, since it approves nothing that is marked, and that is noted beside it. If the human did not type it, they say so now and run: {undo}. The first answer counts, so to be sure the next time, the human signs instead of typing it: {sign}")
