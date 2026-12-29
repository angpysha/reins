module Agentic.Tool.Attempts

// Spec 020 FR-026: which host chat an attempt ran in, and the mark that finds its agent in the logs of the host.
//
// `run.json` field `attempts`, one entry per card that really went out (a reprint adds none), oldest first:
//   {n, attempt, mark, agent, host, chat, agent_chat, way, folder, dispatched_at, start_again_at, resumed_at, done_at, done_chat}
// `n` counts on for ever, `attempt` starts again at 1 after a human `--retry`. A gate has an entry without a mark.
// An agent can write run.json, so every value is checked again when it is read: a chat id becomes part of a path.

open System
open System.Globalization
open System.Security.Cryptography
open System.Text.Json.Nodes
open System.Text.RegularExpressions

let claude = "claude"
let copilot = "copilot"

/// A chat of a host. The id is one that `isChatId` accepts.
type Chat = { Host: string; Id: string }

type Attempt =
    { N: int
      Attempt: int
      /// None for a gate.
      Mark: string option
      Agent: string
      Host: string
      /// The chat of the orchestrator at `step next`; None when it is not known.
      Chat: Chat option
      /// A chat that holds this attempt and nothing else (headless Copilot, started with `--session-id`; a session of Claude
      /// Code, once it is known).
      AgentChat: string option
      /// Spec 023: `subagent`, also for a record that does not say, or `session`.
      Way: string
      /// Where the card works.
      Folder: string option
      DispatchedAt: DateTime option
      /// A start of the session failed, and the card went out once more.
      StartAgainAt: DateTime option
      /// The session broke off, and the card went out once more to go on in the same chat.
      ResumedAt: DateTime option
      DoneAt: DateTime option
      DoneChat: Chat option }

// ---------------------------------------------------------------------------
// Mark
// ---------------------------------------------------------------------------

/// Letters and digits that cannot be read as another one.
let private alphabet = "23456789abcdefghjkmnpqrstuvwxyz"
let private markLength = 10

let newMark () : string = String(Array.init markLength (fun _ -> alphabet[RandomNumberGenerator.GetInt32 alphabet.Length]))

let isMark (s: string) : bool = Regex.IsMatch(s, @"\A[2-9a-hjkmnp-z]{10}\z")

/// The start of a mark as it stands in a text.
let markPrefix = "[reins:"

/// The mark as it stands in the text for the agent.
let markText (mark: string) : string = markPrefix + mark + "]"

let private markInText = Regex(@"\[reins:([2-9a-hjkmnp-z]{10})\]", RegexOptions.Compiled)

/// The marks in a text, each once.
let marksIn (text: string) : string list = [ for m in markInText.Matches text -> m.Groups[1].Value ] |> List.distinct

let private cardInText = Regex(@"_code_agent[\\/]+([A-Za-z0-9_][A-Za-z0-9_.-]{0,127})[\\/]+runs[\\/]+([A-Za-z0-9_][A-Za-z0-9_.-]{0,127})[\\/]+(brief\.md\b)?", RegexOptions.Compiled)

/// A card as it is kept from a log: a hash, since what stands in a path there can be any words. With a `/`, which no mark has.
let cardName (session: string) (key: string) : string =
    "/" + Convert.ToHexString(SHA256.HashData(Text.Encoding.UTF8.GetBytes(session + "/" + key))).ToLowerInvariant().Substring(0, 32)

/// The cards whose folder a text names (`cardName`), each once: with a brief only the ones whose brief it is. Before
/// there were marks this was all a prompt said about its card. The text can also name the card of somebody else.
let cardsIn (text: string) : string list =
    let all = [ for m in cardInText.Matches text -> cardName m.Groups[1].Value m.Groups[2].Value, m.Groups[3].Success ]
    let briefs = all |> List.filter snd
    (if briefs.IsEmpty then all else briefs) |> List.map fst |> List.distinct |> List.truncate 8

// ---------------------------------------------------------------------------
// Chat
// ---------------------------------------------------------------------------

/// Both hosts name a chat by a UUID. Nothing else is taken: the id becomes a file name.
let isChatId (s: string) : bool = Regex.IsMatch(s, @"\A[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\z")

/// Tests only: the chat ids of Claude Code and Copilot CLI instead of the environment (AsyncLocal, as the state folder).
let private chatOverride = Threading.AsyncLocal<(string option * string option) option>()

let withChats (claudeChat: string option) (copilotChat: string option) (f: unit -> 'a) : 'a =
    let before = chatOverride.Value
    chatOverride.Value <- Some(claudeChat, copilotChat)
    try f () finally chatOverride.Value <- before

/// The chat this command runs in. Each host sets a variable for the commands of its agent. With both (one host started
/// from the other) only the pre-bash hook of Claude Code can tell, and it also helps when none is set. Not sure: None.
let currentChat (project: string) (session: string) (now: DateTime) : Chat option =
    let env (name: string) = Environment.GetEnvironmentVariable name |> Option.ofObj
    let claudeId, copilotId =
        match chatOverride.Value with
        | Some ids -> ids
        | None -> env "CLAUDE_CODE_SESSION_ID", env "COPILOT_AGENT_SESSION_ID"
    // two minutes: a command that names no chat may as well be the human's, in a terminal
    let bound = lazy (RunGuard.chatBindingWithin 120.0 project session now |> Option.filter isChatId)
    match claudeId |> Option.filter isChatId, copilotId |> Option.filter isChatId with
    | Some c, None -> Some { Host = claude; Id = c }
    | None, Some c -> Some { Host = copilot; Id = c }
    | Some c, Some _ when bound.Value = Some c -> Some { Host = claude; Id = c }
    | Some _, Some _ -> None
    | None, None -> bound.Value |> Option.map (fun c -> { Host = claude; Id = c })

// ---------------------------------------------------------------------------
// run.json
// ---------------------------------------------------------------------------

let field = "attempts"

/// With milliseconds: a call of the chat in the same second is before or after the command.
let private stamp (t: DateTime) : string = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)

let private str (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

let private num (o: JsonObject) (name: string) : int option =
    match o[name] with
    | :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> Some n | _ -> None)
    | _ -> None

let private chatOf (o: JsonObject) (name: string) : Chat option =
    match o[name] with
    | :? JsonObject as c ->
        match str c "host", str c "id" with
        | Some host, Some id when (host = claude || host = copilot) && isChatId id -> Some { Host = host; Id = id }
        | _ -> None
    | _ -> None

let private chatJson (c: Chat option) : JsonNode | null =
    match c with
    | Some c ->
        let o = JsonObject()
        o["host"] <- JsonValue.Create c.Host
        o["id"] <- JsonValue.Create c.Id
        o
    | None -> null

let private text (s: string option) : JsonNode | null = match s with Some s -> JsonValue.Create s | None -> null

let private entries (run: Runs.Run) : JsonObject list =
    match run.Extra[field] with
    | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonObject as o -> Some o | _ -> None) |> Seq.toList
    | _ -> []

let ofRun (run: Runs.Run) : Attempt list =
    entries run
    |> List.mapi (fun i o ->
        let time (name: string) = str o name |> Option.bind RunGuard.parseTime
        { N = i + 1
          Attempt = num o "attempt" |> Option.defaultValue 1
          Mark = str o "mark" |> Option.filter isMark
          Agent = str o "agent" |> Option.defaultValue ""
          Host = str o "host" |> Option.defaultValue ""
          Chat = chatOf o "chat"
          AgentChat = str o "agent_chat" |> Option.filter isChatId
          Way = (match str o "way" with Some w when w = HostAdapters.sessionWay -> w | _ -> HostAdapters.subagentWay)
          Folder = str o "folder"
          DispatchedAt = time "dispatched_at"
          StartAgainAt = time "start_again_at"
          ResumedAt = time "resumed_at"
          DoneAt = time "done_at"
          DoneChat = chatOf o "done_chat" })

/// How many sessions of the card ended without a handoff before this attempt, in a row (spec 023 FR-007).
let endedBefore (run: Runs.Run) : int = entries run |> List.tryLast |> Option.bind (fun o -> num o "sessions_ended") |> Option.defaultValue 0

let private last (run: Runs.Run) : Attempt option = ofRun run |> List.tryLast

/// What the text and the command line of the attempt that is out carry: its mark and its own chat id.
let currentMark (run: Runs.Run) : string option * string option =
    match last run with
    | Some a -> a.Mark, a.AgentChat
    | None -> None, None

/// The card goes out again: a new entry. Changes `extra`, the caller writes the run.
let add (now: DateTime) (chat: Chat option) (run: Runs.Run) (host: string) (agent: string) (mark: string option) (agentChat: string option) (extra: JsonObject) : unit =
    let all = match extra[field] with :? JsonArray as a -> a | _ -> JsonArray()
    let o = JsonObject()
    o["n"] <- JsonValue.Create(all.Count + 1)
    o["attempt"] <- JsonValue.Create run.Attempt
    o["mark"] <- text mark
    o["agent"] <- JsonValue.Create agent
    o["host"] <- JsonValue.Create host
    o["chat"] <- chatJson chat
    o["agent_chat"] <- text agentChat
    o["dispatched_at"] <- JsonValue.Create(stamp now)
    o["done_at"] <- null
    o["done_chat"] <- null
    all.Add o
    if isNull all.Parent then extra[field] <- all

let private lastEntry (extra: JsonObject) : JsonObject option =
    match extra[field] with
    | :? JsonArray as a when a.Count > 0 -> (match a[a.Count - 1] with :? JsonObject as o -> Some o | _ -> None)
    | _ -> None

/// How and where the attempt that `add` wrote last runs.
let setWay (way: string) (folder: string) (extra: JsonObject) : unit =
    lastEntry extra
    |> Option.iter (fun o ->
        o["way"] <- JsonValue.Create way
        o["folder"] <- JsonValue.Create folder)

let setEndedBefore (n: int) (extra: JsonObject) : unit = lastEntry extra |> Option.iter (fun o -> o["sessions_ended"] <- JsonValue.Create n)

let setResumed (now: DateTime) (extra: JsonObject) : unit = lastEntry extra |> Option.iter (fun o -> o["resumed_at"] <- JsonValue.Create(stamp now))

let setStartAgain (now: DateTime) (extra: JsonObject) : unit = lastEntry extra |> Option.iter (fun o -> o["start_again_at"] <- JsonValue.Create(stamp now))

/// The session of the last attempt, when it was not known before.
let setAgentChat (chat: string) (extra: JsonObject) : unit =
    lastEntry extra |> Option.iter (fun o -> if isNull o["agent_chat"] then o["agent_chat"] <- JsonValue.Create chat)

/// `step done` takes the handoff of the attempt that is out. A run record from before FR-026 stays as it is.
let markDone (now: DateTime) (chat: Chat option) (run: Runs.Run) : unit =
    match entries run |> List.tryLast with
    | Some o ->
        o["done_at"] <- JsonValue.Create(stamp now)
        o["done_chat"] <- chatJson chat
    | None -> ()
