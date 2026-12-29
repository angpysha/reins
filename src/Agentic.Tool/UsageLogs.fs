module Agentic.Tool.UsageLogs

// Spec 020 FR-027, FR-028: what the logs of a host say about its model calls.
//
// Only numbers, model names, times and ids leave this file, and the short name an agent was started with (FR-038, `titleOf`).
// The text of a line is looked at for one thing, the mark of an attempt (Attempts.fs), and is then gone. An exception of the JSON reader or the file system quotes a line or a path, so
// none of its text is passed on: a problem here is a count or a fixed sentence.
//
// Claude Code: `<config>/projects/<folder>/<chat>.jsonl`, its subagents in `<chat>/subagents/agent-<id>.jsonl` with
// `.meta.json`. Copilot CLI: `<home>/session-state/<chat>/events.jsonl`.

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

// ---------------------------------------------------------------------------
// What is kept of a log
// ---------------------------------------------------------------------------

/// One model call. `Id` is unique over all logs of the host; the parts of one answer share what stands before `#`.
type Row =
    { Id: string
      At: DateTime
      Model: string
      /// More than 1 only for a total of a Copilot version that logs no single calls.
      Calls: int64
      /// Not cached.
      Input: int64
      CacheRead: int64
      /// For five minutes, and with Copilot, which does not say for how long, every write.
      Write5m: int64
      Write1h: int64
      Output: int64
      Reasoning: int64 option
      WebSearches: int64
      Modifiers: Pricing.Modifier list
      /// Copilot: 1e9 = one AI credit.
      NanoCredits: int64 option
      /// The mark the agent worked under: empty before the first one, `a+b` when one message held two. Without marks the
      /// cards its messages name (`isCardName`).
      Mark: string }

/// One log file, how far it is read, and what was in it.
type Log =
    { Host: string
      Chat: string
      /// Which project folder it lies in, as a hash: one chat can be in two.
      Folder: string
      File: string
      Size: int64
      ReadTo: int64
      /// Hashes of the first bytes and of those before `ReadTo`. Others now mean another file: it is read from the start.
      HeadLength: int
      Head: string
      Tail: string
      /// Of a subagent: its type, and the agent that started it.
      AgentType: string
      Parent: string option
      /// The short name it was started with (`titleOf`).
      Title: string option
      /// Started by another agent, whether or not the log says by which one.
      Nested: bool
      /// Time of the first message, else of the first record. Claude Code puts records before the message that can be hours
      /// older than the agent.
      First: DateTime option
      /// A Copilot chat that started subagents: their calls cannot be told from its own.
      HasSubagents: bool
      /// Lines that look like a call and cannot be read.
      Damaged: int
      /// Lines with a call that lacks its id, its time or its numbers.
      Unreadable: int
      /// The marks in their order, with the time each was given.
      Marks: (DateTime * string) list
      Rows: Row list
      /// Not on disk any more. Not stored.
      Gone: bool }

let isSubagent (l: Log) : bool = l.Host = Attempts.claude && l.File.StartsWith("agent-", StringComparison.Ordinal)

/// The part of an id that names the answer.
let answerOf (id: string) : string = match id.IndexOf '#' with -1 -> id | i -> id.Substring(0, i)

// ---------------------------------------------------------------------------
// Where the logs are
// ---------------------------------------------------------------------------

type Roots = ChatFolders.Roots
let withRoots (roots: Roots) (f: unit -> 'a) : 'a = ChatFolders.withRoots roots f
let roots () : Roots = ChatFolders.roots ()

/// Copilot's own settings file beside its sessions.
let copilotConfig () : string = Path.Combine(ChatFolders.copilotFolder (), "config.json")

let private agentFile = Regex(@"\Aagent-[A-Za-z0-9_-]{1,80}\.jsonl\z", RegexOptions.Compiled)

let private shaOf (bytes: ReadOnlySpan<byte>) : string = Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant().Substring(0, 32)

/// A regular file with something in it that lies in the log folder, reached through no link. A pipe or a device has no
/// length, so it is never opened (opening a pipe waits for ever).
let private isLogFile (root: string) (path: string) : bool =
    try
        File.Exists path && not (PathSafety.isLink path) && FileInfo(path).Length > 0L && PathSafety.isUnder (PathSafety.realPath root) (PathSafety.realPath path)
    with _ -> false

let private subfolders (dir: string) : string list =
    try (if Directory.Exists dir then Directory.GetDirectories dir |> Array.filter (PathSafety.isLink >> not) |> Array.sort |> Array.toList else [])
    with _ -> []

let private notRead (host: string) (chat: string) (folder: string) (file: string) : Log =
    { Host = host; Chat = chat; Folder = folder; File = file; Size = 0L; ReadTo = 0L; HeadLength = 0; Head = ""; Tail = ""; AgentType = ""; Parent = None; Title = None; Nested = false
      First = None; HasSubagents = false; Damaged = 0; Unreadable = 0; Marks = []; Rows = []; Gone = false }

/// What names an agent in our files: a hash, so that no id of the host is shown.
let agentId (name: string) : string = (shaOf (ReadOnlySpan(Encoding.UTF8.GetBytes name))).Substring(0, 12)

let maxTitleChars = 120

/// FR-038: the short name an agent was started with, as one line in which nothing hides. None: it is empty, or it looks like a
/// secret, as it is written or as it would be shown.
let titleOf (raw: string) : string option =
    let sb = StringBuilder()
    for r in raw.EnumerateRunes() do
        match Rune.GetUnicodeCategory r with
        | UnicodeCategory.Control | UnicodeCategory.LineSeparator | UnicodeCategory.ParagraphSeparator | UnicodeCategory.SpaceSeparator -> sb.Append ' ' |> ignore
        | UnicodeCategory.Format | UnicodeCategory.OtherNotAssigned | UnicodeCategory.PrivateUse -> ()
        | _ -> if not (Proof.looksBlank r) then sb.Append(r.ToString()) |> ignore
    let line = String.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
    if line = "" || not (Secrets.scan raw).IsEmpty || not (Secrets.scan line).IsEmpty then None
    elif line.Length <= maxTitleChars then Some line
    else Some((line.Substring(0, (if Char.IsHighSurrogate line[maxTitleChars - 1] then maxTitleChars - 1 else maxTitleChars))).TrimEnd())

type private Meta =
    { Kind: string
      StartedBy: string option
      Name: string option
      IsNested: bool }

/// Type, parent and short name of a subagent, and whether another agent started it. A type or parent that is no plain name is
/// left out.
let private metaOf (path: string) : Meta =
    try
        if not (File.Exists path) || PathSafety.isLink path || FileInfo(path).Length > 1_000_000L then { Kind = ""; StartedBy = None; Name = None; IsNested = false }
        else
            use stream = Registry.openShared path
            use doc = JsonDocument.Parse stream
            let text (name: string) =
                match doc.RootElement.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() |> Option.ofObj |> Option.filter (fun s -> Regex.IsMatch(s, @"\A[A-Za-z0-9_.:-]{1,100}\z"))
                | _ -> None
            let depth =
                match doc.RootElement.TryGetProperty "spawnDepth" with
                | true, v when v.ValueKind = JsonValueKind.Number -> (match v.TryGetInt32() with | true, n -> n | _ -> 0)
                | _ -> 0
            let parent = text "parentAgentId"
            let name =
                // half a character is an error of its own, and costs only the name
                try
                    match doc.RootElement.TryGetProperty "description" with
                    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() |> Option.ofObj |> Option.bind titleOf
                    | _ -> None
                with _ -> None
            { Kind = text "agentType" |> Option.defaultValue ""; StartedBy = parent; Name = name; IsNested = parent.IsSome || depth > 1 }
    with _ -> { Kind = ""; StartedBy = None; Name = None; IsNested = false }

/// The logs of one chat on disk: (path, log as not read yet). The chat id has passed `Attempts.isChatId`.
let filesOf (chat: Attempts.Chat) : (string * Log) list =
    if not (Attempts.isChatId chat.Id) then []
    elif chat.Host = Attempts.claude then
        let root = (roots ()).Claude
        [ for project in subfolders root do
              let folder = (shaOf (ReadOnlySpan(Encoding.UTF8.GetBytes(string (Path.GetFileName project))))).Substring(0, 12)
              let main = Path.Combine(project, chat.Id + ".jsonl")
              if isLogFile root main then yield main, notRead chat.Host chat.Id folder (chat.Id + ".jsonl")
              let own = Path.Combine(project, chat.Id)
              let agents = Path.Combine(own, "subagents")
              if Directory.Exists agents && not (PathSafety.isLink own) && not (PathSafety.isLink agents) then
                  for file in (try Directory.GetFiles(agents, "agent-*.jsonl") |> Array.sort with _ -> [||]) do
                      let name = string (Path.GetFileName file)
                      if agentFile.IsMatch name && isLogFile root file then
                          let meta = metaOf (Path.ChangeExtension(file, ".meta.json"))
                          yield file, { notRead chat.Host chat.Id folder name with AgentType = meta.Kind; Parent = meta.StartedBy; Title = meta.Name; Nested = meta.IsNested } ]
    elif chat.Host = Attempts.copilot then
        let root = (roots ()).Copilot
        let own = Path.Combine(root, chat.Id)
        let file = Path.Combine(own, "events.jsonl")
        if Directory.Exists own && not (PathSafety.isLink own) && isLogFile root file then [ file, notRead chat.Host chat.Id "" "events.jsonl" ] else []
    else []

// ---------------------------------------------------------------------------
// One line
// ---------------------------------------------------------------------------

let private prop (name: string) (e: JsonElement) : JsonElement option =
    if e.ValueKind <> JsonValueKind.Object then None
    else
        match e.TryGetProperty name with
        | true, v when v.ValueKind <> JsonValueKind.Null -> Some v
        | _ -> None

let private str (name: string) (e: JsonElement) : string option =
    match prop name e with
    | Some v when v.ValueKind = JsonValueKind.String -> Option.ofObj (v.GetString())
    | _ -> None

let private int64Of (name: string) (e: JsonElement) : int64 option =
    match prop name e with
    | Some v when v.ValueKind = JsonValueKind.Number -> (match v.TryGetInt64() with | true, n when n >= 0L -> Some n | _ -> None)
    | _ -> None

let private count (name: string) (e: JsonElement) : int64 = int64Of name e |> Option.defaultValue 0L
let private isTrue (name: string) (e: JsonElement) : bool = match prop name e with Some v -> v.ValueKind = JsonValueKind.True | None -> false

/// To the millisecond, as the logs write it.
let private time (e: JsonElement) : DateTime option =
    match str "timestamp" e with
    | Some s ->
        match DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal ||| DateTimeStyles.AssumeUniversal) with
        | true, t -> Some(DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc))
        | _ -> None
    | None -> None

let private plainId = Regex(@"\A[A-Za-z0-9_.:-]{1,100}\z", RegexOptions.Compiled)
let private plainModel = Regex(@"\A[A-Za-z0-9][A-Za-z0-9_.:/@\[\]-]{0,199}\z", RegexOptions.Compiled)
/// The model's own name in the last part of an id of a cloud or a gateway.
let private ownName = Regex(@"\A(?:(?:[a-z-]+\.)?anthropic\.)?((?:claude|gpt|gemini)-[a-z0-9.-]+?)(?:-v\d+(?::\d+)*)?(@\d{8})?(\[1m\])?\z", RegexOptions.Compiled)
let private longNumber = Regex(@"\d{9,}", RegexOptions.Compiled)

/// An id as it is, or its hash: whatever stands in its place in a log, text does not get into our files.
let private safeId (id: string) : string = if plainId.IsMatch id then id else "x-" + shaOf (ReadOnlySpan(Encoding.UTF8.GetBytes id))

/// A model whose name is no plain name cannot be shown.
let unknownModel = "unknown"

/// The name of a model, and whether it was called through a cloud, which has prices of its own. The id of a cloud can hold
/// an account number, a project or a name somebody chose there: only the model's own name is taken out of it.
let private modelOf (raw: string option) : string * bool =
    match raw |> Option.filter plainModel.IsMatch with
    | None -> unknownModel, false
    | Some raw ->
        let arn = raw.StartsWith("arn:", StringComparison.OrdinalIgnoreCase)
        let last = raw.Substring(raw.LastIndexOf '/' + 1)
        let cloud = arn || raw.Contains '/' || raw.Contains ':' || raw.StartsWith("anthropic.", StringComparison.Ordinal) || raw.Contains(".anthropic.", StringComparison.Ordinal)
        let name =
            if not cloud then raw
            // a resource with a name of its own can be called after a model too
            elif arn && not (last.Contains("anthropic.", StringComparison.Ordinal)) then unknownModel
            else
                match ownName.Match last with
                | m when m.Success -> m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value
                | _ -> unknownModel
        (if longNumber.IsMatch name then unknownModel else name), cloud

/// Fast mode, batch and the region change the price of a call. "Not told" and the plain values change nothing.
let private modifiersOf (usage: JsonElement) : Pricing.Modifier list =
    [ match str "speed" usage with
      | None | Some("" | "standard") -> ()
      | Some "fast" -> yield Pricing.Fast
      | Some _ -> yield Pricing.Unknown
      match str "service_tier" usage with
      | None | Some("" | "standard") -> ()
      | Some "batch" -> yield Pricing.Batch
      | Some _ -> yield Pricing.Unknown
      match str "inference_geo" usage with
      | None | Some("" | "global" | "not_available") -> ()
      | Some "us" -> yield Pricing.UsOnly
      | Some _ -> yield Pricing.Unknown ]

/// The rows of an answer: `own` are its requests to its own model, `advisor` the ones to another model.
let private rowsOf (message: JsonElement) (usage: JsonElement) (advisor: JsonElement list) (own: JsonElement list) (id: string) (at: DateTime) (mark: string) : Row list =
    let modifiers = modifiersOf usage
    let row (id: string) (raw: string option) (u: JsonElement) (reasoning: int64 option) (searches: int64) : Row =
        let model, cloud = modelOf raw
        let modifiers = if cloud then Pricing.Unknown :: modifiers else modifiers
        let written = count "cache_creation_input_tokens" u
        let split = prop "cache_creation" u
        let hour = split |> Option.map (count "ephemeral_1h_input_tokens") |> Option.defaultValue 0L
        let short = split |> Option.map (count "ephemeral_5m_input_tokens") |> Option.defaultValue 0L
        // the two kinds have different prices: without a split that adds up there is no price
        let known = hour + short = written
        { Id = id; At = at; Model = model; Calls = 1L; Input = count "input_tokens" u; CacheRead = count "cache_read_input_tokens" u
          Write5m = (if known then short else written); Write1h = (if known then hour else 0L); Output = count "output_tokens" u; Reasoning = reasoning
          WebSearches = searches; Modifiers = (if known then modifiers else Pricing.Unknown :: modifiers); NanoCredits = None; Mark = mark }
    let reasoning = prop "output_tokens_details" usage |> Option.bind (int64Of "thinking_tokens")
    let searches = prop "server_tool_use" usage |> Option.map (count "web_search_requests") |> Option.defaultValue 0L
    let model = str "model" message
    let ownRows =
        match own with
        | [] -> [ row id model usage reasoning searches ]
        | _ -> own |> List.mapi (fun n i -> row (if n = 0 then id else $"{id}#{n}") model i (if n = 0 then reasoning else Some 0L) (if n = 0 then searches else 0L))
    ownRows @ (advisor |> List.mapi (fun n i -> row $"{id}#a{n}" (str "model" i) i None 0L))

/// The calls of one line of Claude Code. The numbers at the top leave out a call to an advisor model, which has its own
/// model, and in some lines they are all zero: the entries of `iterations` are the calls when there are any. Each is a
/// request of its own, which matters for a price that depends on the length of the prompt. None: there is a call, and its
/// id, its time or its numbers are missing. That is not a call with zero tokens.
let private claudeRows (line: JsonElement) (mark: string) : Row list option =
    match str "type" line, prop "message" line with
    | Some "assistant", Some message ->
        match prop "usage" message with
        | Some usage when usage.ValueKind = JsonValueKind.Object && str "model" message <> Some "<synthetic>" ->
            let parts =
                match prop "iterations" usage with
                | Some a when a.ValueKind = JsonValueKind.Array -> a.EnumerateArray() |> Seq.filter (fun i -> i.ValueKind = JsonValueKind.Object) |> Seq.toList
                | _ -> []
            let advisor, own = parts |> List.partition (fun i -> str "type" i = Some "advisor_message")
            let told = (if own.IsEmpty then [ usage ] else own) @ advisor |> List.forall (fun u -> (int64Of "input_tokens" u).IsSome && (int64Of "output_tokens" u).IsSome)
            match str "id" message, time line with
            | Some id, Some at when told -> Some(rowsOf message usage advisor own (safeId id) at mark)
            | _ -> None
        | _ -> Some []
    | _ -> Some []

/// The text of a message to the agent: of a user record, or one that was sent while it worked. A tool result, a summary of
/// the chat and a notice about a finished task are no such message, although a mark can stand in them.
let private messageText (line: JsonElement) : string option =
    let textOf (content: JsonElement) =
        if content.ValueKind = JsonValueKind.String then Option.ofObj (content.GetString())
        elif content.ValueKind = JsonValueKind.Array then
            let parts = content.EnumerateArray() |> Seq.filter (fun p -> str "type" p = Some "text") |> Seq.choose (str "text") |> Seq.toList
            if parts.IsEmpty then None else Some(String.Join("\n", parts))
        else None
    let isNotice (e: JsonElement) = (prop "origin" e |> Option.bind (str "kind")) = Some "task-notification"
    match str "type" line with
    | Some "user" when not (isTrue "isCompactSummary" line) && not (isNotice line) -> prop "message" line |> Option.bind (prop "content") |> Option.bind textOf
    | Some "attachment" ->
        match prop "attachment" line with
        | Some a when str "type" a = Some "queued_command" && not (isNotice a) && not (isNotice line) -> prop "prompt" a |> Option.bind textOf
        | _ -> None
    | _ -> None

/// Cards that a message names by their folder stand for a mark (`Attempts.cardsIn`). A mark has none of this letter.
let isCardName (mark: string) : bool = mark.Contains '/'

/// `cards`: no mark was given yet, so the folder of a card counts too.
let private marksOf (cards: bool) (line: JsonElement) : string =
    match messageText line with
    | None -> ""
    | Some text ->
        match Attempts.marksIn text with
        | [] when cards -> String.Join('+', Attempts.cardsIn text |> List.sort)
        | marks -> String.Join('+', List.sort marks)

/// Does Copilot say at least how many tokens went in and came out?
let private isTold (u: JsonElement) : bool = (int64Of "inputTokens" u).IsSome && (int64Of "outputTokens" u).IsSome

/// A call of Copilot CLI. Its input counts the cache, so that is taken out. None: its id, its time or its numbers are missing.
let private copilotRow (line: JsonElement) : Row option =
    match prop "data" line |> Option.bind (prop "usage"), time line with
    | Some u, Some at when isTold u ->
        let id = prop "accounting" u |> Option.bind (str "usageId") |> Option.orElse (str "id" line)
        let read = count "cacheReadTokens" u
        let written = count "cacheWriteTokens" u
        let nano =
            match str "aiCreditsStatus" u with
            | None | Some "complete" -> prop "copilotUsage" u |> Option.bind (int64Of "totalNanoAiu")
            | Some _ -> None
        id
        |> Option.map (fun id ->
            { Id = safeId id; At = at; Model = fst (modelOf (str "responseModel" u |> Option.orElse (str "model" u))); Calls = 1L
              Input = max 0L (count "inputTokens" u - read - written); CacheRead = read; Write5m = written; Write1h = 0L; Output = count "outputTokens" u
              Reasoning = int64Of "reasoningTokens" u; WebSearches = 0L; Modifiers = []; NanoCredits = nano; Mark = "" })
    | _ -> None

/// Ids of rows made from the totals at the end of a chat.
let private totalPrefix = "total#"
let isTotal (r: Row) : bool = r.Id.StartsWith(totalPrefix, StringComparison.Ordinal)

/// The totals an older Copilot CLI writes when a chat ends: tokens, and no credits. False: some have no time or no numbers.
let private copilotTotals (line: JsonElement) : Row list * bool =
    match prop "data" line |> Option.bind (prop "modelMetrics") with
    | Some models when models.ValueKind = JsonValueKind.Object ->
        let all = [ for m in models.EnumerateObject() -> m.Name, prop "usage" m.Value |> Option.filter isTold, prop "requests" m.Value |> Option.map (count "count") |> Option.defaultValue 0L ]
        [ for (name, usage, calls) in all do
              match usage, time line with
              | Some u, Some at ->
                  let read = count "cacheReadTokens" u
                  let written = count "cacheWriteTokens" u
                  let model = fst (modelOf (Some name))
                  yield
                      { Id = totalPrefix + model; At = at; Model = model; Calls = calls
                        Input = max 0L (count "inputTokens" u - read - written); CacheRead = read; Write5m = written; Write1h = 0L; Output = count "outputTokens" u
                        Reasoning = int64Of "reasoningTokens" u; WebSearches = 0L; Modifiers = []; NanoCredits = None; Mark = "" }
              | _ -> () ],
        (all.IsEmpty || (time line).IsSome) && all |> List.forall (fun (_, usage, _) -> usage.IsSome)
    | _ -> [], true

// ---------------------------------------------------------------------------
// Reading on
// ---------------------------------------------------------------------------

/// The line with the most output is the last state of an answer; the same line again changes nothing.
let private outranks (a: Row list) (b: Row list) : bool =
    let weight (rows: Row list) = struct (rows |> List.sumBy (fun r -> r.Output), rows |> List.sumBy (fun r -> r.Input + r.CacheRead + r.Write5m + r.Write1h))
    weight a > weight b

/// The better of two readings of an answer, at the time it began.
let better (a: Row list) (b: Row list) : Row list =
    let best = if outranks b a then b else a
    let at = min a.Head.At b.Head.At
    best |> List.map (fun r -> { r with At = at })

/// The name found now, else the one known before: a host deletes what it wrote about an agent too.
let withTitle (found: Log) (before: Log) : Log = { before with Title = found.Title |> Option.orElse before.Title }

let private chunk = 1 <<< 20

/// A longer line is no record of a model call: it is stepped over.
let private maxLine = 256 <<< 20

/// Gives each whole line from `start` on to `onLine` and returns where the last one ended, and whether the end of the file
/// was reached. What stands after the last line end is half written and waits. `late` is asked between blocks.
let private readLines (stream: Stream) (start: int64) (late: unit -> bool) (onLine: ReadOnlyMemory<byte> -> unit) : int64 * bool =
    let mutable buffer = Array.zeroCreate<byte> chunk
    let mutable filled = 0
    let mutable at = start
    let mutable skipping = false
    let mutable go = true
    stream.Seek(start, SeekOrigin.Begin) |> ignore
    while go && not (late ()) do
        if filled = buffer.Length then
            if buffer.Length >= maxLine then
                at <- at + int64 filled
                filled <- 0
                skipping <- true
            else Array.Resize(&buffer, buffer.Length * 2)
        let got = stream.Read(buffer, filled, min chunk (buffer.Length - filled))
        if got = 0 then go <- false
        else
            let scanned = filled
            filled <- filled + got
            let mutable from = 0
            let mutable search = scanned
            let mutable more = true
            while more do
                match Array.IndexOf(buffer, 10uy, search, filled - search) with
                | -1 -> more <- false
                | i ->
                    if skipping then skipping <- false else onLine (ReadOnlyMemory(buffer, from, i - from))
                    from <- i + 1
                    search <- from
            if from > 0 then
                Buffer.BlockCopy(buffer, from, buffer, 0, filled - from)
                filled <- filled - from
                at <- at + int64 from
    // inside a line that is stepped over: its rest is taken for a line next time, and is no record either
    at, not go

let private bytesOf (s: string) = Encoding.UTF8.GetBytes s
let private assistantBytes = bytesOf "\"assistant\""
let private usageBytes = bytesOf "\"usage\""
let private markBytes = bytesOf Attempts.markPrefix
let private cardBytes = bytesOf "_code_agent"
let private userBytes = bytesOf "\"user\""
let private recordBytes = bytesOf "\"session.usage_record\""
let private shutdownBytes = bytesOf "\"session.shutdown\""
let private subagentBytes = bytesOf "\"subagent.started\""

let private headBytes = 4096
let private tailBytes = 256

let private hashAt (stream: Stream) (from: int64) (length: int) : string =
    let bytes = Array.zeroCreate<byte> length
    stream.Seek(from, SeekOrigin.Begin) |> ignore
    let mutable n = 0
    let mutable go = true
    while go && n < length do
        match stream.Read(bytes, n, length - n) with
        | 0 -> go <- false
        | got -> n <- n + got
    shaOf (ReadOnlySpan(bytes, 0, n))

/// The log read on from where the last reading stopped (`before`), or from the start when the file is another one now. What
/// was counted before stays: a host may have shortened or replaced the file. True: read to its end.
let readOn (path: string) (found: Log) (before: Log option) (late: unit -> bool) : Log * bool =
    use stream = Registry.openShared path
    let size = stream.Length
    let old = before |> Option.defaultValue found
    let tailOf (readTo: int64) = int (min (int64 tailBytes) readTo)
    let goesOn =
        old.ReadTo > 0L && size >= old.ReadTo
        && hashAt stream 0L old.HeadLength = old.Head
        && hashAt stream (old.ReadTo - int64 (tailOf old.ReadTo)) (tailOf old.ReadTo) = old.Tail
    let start = if goesOn then old.ReadTo else 0L
    let answers = Dictionary<string, Row list>()
    let order = ResizeArray<string>()
    let put (fresh: bool) (rows: Row list) =
        match rows with
        | [] -> ()
        | first :: _ ->
            let id = if isTotal first then first.Id else answerOf first.Id
            match answers.TryGetValue id with
            | true, known ->
                // read again from the start: where the mark stands now is what counts
                let mark = if fresh && not goesOn then first.Mark else known.Head.Mark
                let rows = if isTotal first then rows else better known rows
                answers[id] <- rows |> List.map (fun r -> { r with Mark = mark })
            | _ ->
                answers[id] <- rows
                order.Add id
    old.Rows |> List.groupBy (fun r -> if isTotal r then r.Id else answerOf r.Id) |> List.iter (fun (_, rows) -> put false rows)
    let marks = ResizeArray(if goesOn then old.Marks else [])
    let mutable mark = if marks.Count = 0 then "" else snd marks[marks.Count - 1]
    let mutable first = if goesOn then old.First else None
    let mutable begun = first.IsSome
    let mutable damaged = if goesOn then old.Damaged else 0
    let mutable unreadable = if goesOn then old.Unreadable else 0
    let mutable unreadableTotals = 0
    let mutable subagents = old.HasSubagents
    let agent = isSubagent found
    let parse (line: ReadOnlyMemory<byte>) (counts: bool) (f: JsonElement -> unit) =
        try
            use doc = JsonDocument.Parse line
            f doc.RootElement
        with _ -> if counts then damaged <- damaged + 1
    let has (line: ReadOnlyMemory<byte>) (what: byte[]) = line.Span.IndexOf(ReadOnlySpan what) >= 0
    let onLine (line: ReadOnlyMemory<byte>) =
        if first.IsNone && not line.IsEmpty then parse line false (fun e -> first <- time e)
        if agent && not begun && has line userBytes then
            parse line false (fun e ->
                match (if str "type" e = Some "user" then time e else None) with
                | Some t ->
                    first <- Some t
                    begun <- true
                | None -> ())
        if found.Host = Attempts.claude then
            if has line assistantBytes && has line usageBytes then
                // a side chain in the main file (an older version) is a subagent, which cannot be told apart there
                parse line true (fun e -> if agent || not (isTrue "isSidechain" e) then (match claudeRows e mark with Some rows -> put true rows | None -> unreadable <- unreadable + 1))
            elif agent && (has line markBytes || has line cardBytes) then
                parse line (has line markBytes) (fun e ->
                    match marksOf (mark = "" || isCardName mark) e with
                    | "" -> ()
                    | m ->
                        mark <- m
                        marks.Add((time e |> Option.orElse first |> Option.defaultValue DateTime.MinValue), m))
        else
            if has line recordBytes then parse line true (fun e -> if str "type" e = Some "session.usage_record" then (match copilotRow e with Some r -> put true [ r ] | None -> unreadable <- unreadable + 1))
            elif has line shutdownBytes then
                parse line true (fun e ->
                    if str "type" e = Some "session.shutdown" then
                        let rows, whole = copilotTotals e
                        if not whole then unreadableTotals <- unreadableTotals + 1
                        for r in rows do put true [ r ])
            elif has line subagentBytes then subagents <- true
    let readTo, finished = readLines stream start late onLine
    let rows = [ for id in order do yield! answers[id] ]
    // the totals only stand in for single calls
    let single = rows |> List.exists (isTotal >> not)
    let rows = if single then rows |> List.filter (isTotal >> not) else rows
    let headLength = int (min (int64 headBytes) readTo)
    { found with
        Size = size
        ReadTo = readTo
        HeadLength = headLength
        Head = hashAt stream 0L headLength
        Tail = hashAt stream (readTo - int64 (tailOf readTo)) (tailOf readTo)
        AgentType = (if found.AgentType = "" then old.AgentType else found.AgentType)
        Parent = found.Parent |> Option.orElse old.Parent
        Title = found.Title |> Option.orElse old.Title
        Nested = found.Nested || old.Nested
        First = first |> Option.orElse old.First
        HasSubagents = subagents
        Damaged = damaged
        Unreadable = (if single then unreadable else unreadable + unreadableTotals)
        Marks = (if marks.Count = 0 then old.Marks else List.ofSeq marks)
        Rows = rows },
    finished

// ---------------------------------------------------------------------------
// As text, for the per-user state
// ---------------------------------------------------------------------------

let private ms (t: DateTime) : string = (t.Ticks / TimeSpan.TicksPerMillisecond).ToString(CultureInfo.InvariantCulture)
let private ofMs (s: string) : DateTime = DateTime(Int64.Parse(s, CultureInfo.InvariantCulture) * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc)

let private modifierCode (m: Pricing.Modifier) = match m with Pricing.Fast -> "f" | Pricing.Batch -> "b" | Pricing.UsOnly -> "u" | Pricing.Unknown -> "x"

/// A row as one string: there are thousands, and no field can hold a `|`.
let rowText (r: Row) : string =
    let n (v: int64) = v.ToString CultureInfo.InvariantCulture
    let opt (v: int64 option) = match v with Some v -> n v | None -> ""
    String.Join('|',
        [ r.Id; ms r.At; r.Model; n r.Calls; n r.Input; n r.CacheRead; n r.Write5m; n r.Write1h; n r.Output; opt r.Reasoning; n r.WebSearches
          String.Join("", r.Modifiers |> List.map modifierCode); opt r.NanoCredits; r.Mark ])

/// Throws on a text that is no row.
let rowOf (s: string) : Row =
    let f = s.Split '|'
    if f.Length <> 14 then failwith "not a row"
    let n (i: int) = Int64.Parse(f[i], CultureInfo.InvariantCulture)
    let opt (i: int) = if f[i] = "" then None else Some(n i)
    let modifiers =
        [ for c in f[11] -> match c with 'f' -> Pricing.Fast | 'b' -> Pricing.Batch | 'u' -> Pricing.UsOnly | _ -> Pricing.Unknown ]
    { Id = f[0]; At = ofMs f[1]; Model = f[2]; Calls = n 3; Input = n 4; CacheRead = n 5; Write5m = n 6; Write1h = n 7; Output = n 8; Reasoning = opt 9
      WebSearches = n 10; Modifiers = modifiers; NanoCredits = opt 12; Mark = f[13] }

let writeLog (w: Utf8JsonWriter) (l: Log) : unit =
    w.WriteStartObject()
    w.WriteString("host", l.Host)
    w.WriteString("chat", l.Chat)
    w.WriteString("folder", l.Folder)
    w.WriteString("file", l.File)
    w.WriteNumber("size", l.Size)
    w.WriteNumber("read_to", l.ReadTo)
    w.WriteNumber("head_length", l.HeadLength)
    w.WriteString("head", l.Head)
    w.WriteString("tail", l.Tail)
    w.WriteString("agent_type", l.AgentType)
    l.Parent |> Option.iter (fun p -> w.WriteString("parent", p))
    l.Title |> Option.iter (fun t -> w.WriteString("title", t))
    l.First |> Option.iter (fun t -> w.WriteString("first", ms t))
    w.WriteBoolean("has_subagents", l.HasSubagents)
    w.WriteNumber("damaged", l.Damaged)
    if l.Unreadable > 0 then w.WriteNumber("unreadable", l.Unreadable)
    if l.Nested then w.WriteBoolean("nested", true)
    w.WriteStartArray "marks"
    for (at, mark) in l.Marks do w.WriteStringValue(ms at + "|" + mark)
    w.WriteEndArray()
    w.WriteStartArray "rows"
    for r in l.Rows do w.WriteStringValue(rowText r)
    w.WriteEndArray()
    w.WriteEndObject()

/// Throws on what is no log.
let readLog (e: JsonElement) : Log =
    let text (name: string) = str name e |> Option.defaultWith (fun () -> failwith "a field is missing")
    let strings (name: string) = match prop name e with Some a -> [ for x in a.EnumerateArray() -> string (x.GetString()) ] | None -> []
    { Host = text "host"
      Chat = text "chat"
      Folder = text "folder"
      File = text "file"
      Size = count "size" e
      ReadTo = count "read_to" e
      HeadLength = int (count "head_length" e)
      Head = text "head"
      Tail = text "tail"
      AgentType = text "agent_type"
      Parent = str "parent" e
      Title = str "title" e
      First = str "first" e |> Option.map ofMs
      HasSubagents = isTrue "has_subagents" e
      Damaged = int (count "damaged" e)
      Unreadable = int (count "unreadable" e)
      Nested = isTrue "nested" e
      Marks = strings "marks" |> List.map (fun s -> match s.Split '|' with [| at; mark |] -> ofMs at, mark | _ -> failwith "not a mark")
      Rows = strings "rows" |> List.map rowOf
      Gone = false }
