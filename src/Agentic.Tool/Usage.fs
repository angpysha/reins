module Agentic.Tool.Usage

// Spec 020 stage 2: what the agents of a session spent (contracts/usage-json.md).
//
// `_code_agent/<session>/usage.json` is made only here, from two things: the attempts in the run records (Attempts.fs) and
// the calls read from the logs of the host (UsageLogs.fs). The calls are kept in the per-user state, so a call counted once
// stays counted when the host deletes its log. The file holds sums; every other command reads the file and never a log.

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Agentic.Tool.UsageLimits
open Agentic.Tool.UsageLogs

// ---------------------------------------------------------------------------
// The document
// ---------------------------------------------------------------------------

type Amount =
    { /// UTC, yyyy-MM-dd.
      Day: string
      Host: string
      Model: string
      Calls: int64
      Input: int64
      CacheRead: int64
      CacheWrite: int64
      /// None: the host does not say.
      CacheWrite1h: int64 option
      Output: int64
      Reasoning: int64 option
      Credits: decimal option
      Usd: decimal option
      PriceFrom: string option }

type Link =
    | Exact
    | ByTime
    | NoLink

let linkName (l: Link) = match l with Exact -> "exact" | ByTime -> "by_time" | NoLink -> "none"

/// An agent that worked on an attempt: the card's own, or one that was started by another.
type AgentUsage =
    { /// `UsageLogs.agentId` of its log.
      Id: string
      /// The agent of the same attempt that started it.
      Parent: string option
      /// Its type; empty when the host does not tell.
      Agent: string
      Title: string option
      /// Its first message in this attempt, and its last call.
      From: DateTime option
      To: DateTime option
      Amounts: Amount list }

type AttemptUsage =
    { Attempt: int
      Mark: string option
      Agent: string
      DispatchedAt: DateTime option
      Link: Link
      Why: string option
      From: DateTime option
      To: DateTime option
      Amounts: Amount list
      /// Who made the calls, by start. Empty: not known.
      Agents: AgentUsage list }

type RunUsage =
    { Key: string
      /// Folder in `runs.archive/` of an earlier engine run of the session; None for the current one.
      Archive: string option
      Repo: string option
      Attempts: AttemptUsage list }

type Document =
    { CollectedAt: string
      Runs: RunUsage list
      Orchestration: Amount list
      /// Host, chat, file, size, read to, hash of the first bytes.
      Sources: (string * string * string * int64 * int64 * string) list
      Problems: string list }

let fileName = "usage.json"
let usagePath (sessionDir: string) : string = Path.Combine(sessionDir, fileName)

let private isoMs (t: DateTime) = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
let private dayOf (t: DateTime) = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)

let private textNode (s: string option) : JsonNode | null = match s with Some s -> JsonValue.Create s | None -> null
let private int64Node (n: int64 option) : JsonNode | null = match n with Some n -> JsonValue.Create n | None -> null

/// Money and credits with at most six decimals and no zeros at the end.
let private moneyNode (d: decimal option) : JsonNode | null =
    match d with
    | Some d -> JsonValue.Create(Math.Round(d, 6) / 1.000000000000000000000000000000m)
    | None -> null

let private arrayOf (items: JsonNode seq) : JsonArray =
    let a = JsonArray()
    for i in items do a.Add i
    a

let amountJson (a: Amount) : JsonObject =
    let o = JsonObject()
    o["day"] <- JsonValue.Create a.Day
    o["host"] <- JsonValue.Create a.Host
    o["model"] <- JsonValue.Create a.Model
    o["calls"] <- JsonValue.Create a.Calls
    o["input"] <- JsonValue.Create a.Input
    o["cache_read"] <- JsonValue.Create a.CacheRead
    o["cache_write"] <- JsonValue.Create a.CacheWrite
    o["cache_write_1h"] <- int64Node a.CacheWrite1h
    o["output"] <- JsonValue.Create a.Output
    o["reasoning"] <- int64Node a.Reasoning
    o["tokens"] <- JsonValue.Create "measured"
    o["credits"] <- moneyNode a.Credits
    o["usd"] <- moneyNode a.Usd
    o["usd_basis"] <- JsonValue.Create(if a.Usd.IsSome then "estimated" else "unavailable")
    o["price_from"] <- textNode a.PriceFrom
    o

let private toJson (d: Document) : JsonObject =
    let amounts (xs: Amount list) = xs |> List.map (fun a -> amountJson a :> JsonNode) |> arrayOf
    let o = JsonObject()
    o["version"] <- JsonValue.Create 1
    o["collected_at"] <- JsonValue.Create d.CollectedAt
    o["runs"] <-
        d.Runs
        |> List.map (fun r ->
            let x = JsonObject()
            x["key"] <- JsonValue.Create r.Key
            x["archive"] <- textNode r.Archive
            x["repo"] <- textNode r.Repo
            x["attempts"] <-
                r.Attempts
                |> List.map (fun a ->
                    let y = JsonObject()
                    y["attempt"] <- JsonValue.Create a.Attempt
                    y["mark"] <- textNode a.Mark
                    y["agent"] <- JsonValue.Create a.Agent
                    y["dispatched_at"] <- textNode (a.DispatchedAt |> Option.map isoMs)
                    y["link"] <- JsonValue.Create(linkName a.Link)
                    y["why"] <- textNode a.Why
                    y["from"] <- textNode (a.From |> Option.map isoMs)
                    y["to"] <- textNode (a.To |> Option.map isoMs)
                    y["amounts"] <- amounts a.Amounts
                    y["agents"] <-
                        a.Agents
                        |> List.map (fun g ->
                            let z = JsonObject()
                            z["id"] <- JsonValue.Create g.Id
                            z["parent"] <- textNode g.Parent
                            z["agent"] <- JsonValue.Create g.Agent
                            z["title"] <- textNode g.Title
                            z["from"] <- textNode (g.From |> Option.map isoMs)
                            z["to"] <- textNode (g.To |> Option.map isoMs)
                            z["amounts"] <- amounts g.Amounts
                            z :> JsonNode)
                        |> arrayOf
                    y :> JsonNode)
                |> arrayOf
            x :> JsonNode)
        |> arrayOf
    o["orchestration"] <- amounts d.Orchestration
    o["sources"] <-
        d.Sources
        |> List.map (fun (host, chat, file, size, readTo, head) ->
            let x = JsonObject()
            x["host"] <- JsonValue.Create host
            x["chat"] <- JsonValue.Create chat
            x["file"] <- JsonValue.Create file
            x["size"] <- JsonValue.Create size
            x["read_to"] <- JsonValue.Create readTo
            x["head"] <- JsonValue.Create head
            x :> JsonNode)
        |> arrayOf
    o["problems"] <- d.Problems |> List.map (fun p -> JsonValue.Create p :> JsonNode) |> arrayOf
    o

/// Which attempt it is, in whatever folder its run lies: its mark. An attempt without one has its card, number and time.
let identity (key: string) (mark: string option) (n: int) (dispatchedAt: DateTime option) : string =
    mark |> Option.defaultWith (fun () -> $"{key}|{n}|{dispatchedAt |> Option.map isoMs |> Option.defaultValue String.Empty}")

let private ofJson (root: JsonElement) : Document =
    let get (name: string) (e: JsonElement) = e.GetProperty name
    let text (name: string) (e: JsonElement) = match (get name e).GetString() with null -> failwith "a text is missing" | s -> s
    let orNull (name: string) (f: JsonElement -> 'a) (e: JsonElement) = match get name e with v when v.ValueKind = JsonValueKind.Null -> None | v -> Some(f v)
    let optText (name: string) = orNull name (fun v -> string (v.GetString()))
    let time (name: string) (e: JsonElement) = optText name e |> Option.bind RunGuard.parseTime
    let many (name: string) (f: JsonElement -> 'a) (e: JsonElement) = [ for x in (get name e).EnumerateArray() -> f x ]
    let amount (e: JsonElement) : Amount =
        let n (name: string) = match (get name e).GetInt64() with v when v < 0L -> failwith "a count below zero" | v -> v
        { Day = text "day" e; Host = text "host" e; Model = text "model" e; Calls = n "calls"; Input = n "input"; CacheRead = n "cache_read"
          CacheWrite = n "cache_write"; CacheWrite1h = orNull "cache_write_1h" (fun v -> v.GetInt64()) e; Output = n "output"
          Reasoning = orNull "reasoning" (fun v -> v.GetInt64()) e; Credits = orNull "credits" (fun v -> v.GetDecimal()) e
          Usd = orNull "usd" (fun v -> v.GetDecimal()) e; PriceFrom = optText "price_from" e }
    let agent (e: JsonElement) : AgentUsage =
        { Id = text "id" e; Parent = optText "parent" e; Agent = text "agent" e; Title = optText "title" e; From = time "from" e; To = time "to" e
          Amounts = many "amounts" amount e }
    if (get "version" root).GetInt32() <> 1 then failwith "another version"
    { CollectedAt = text "collected_at" root
      Runs =
        root
        |> many "runs" (fun r ->
            { Key = text "key" r
              Archive = optText "archive" r
              Repo = optText "repo" r
              Attempts =
                r
                |> many "attempts" (fun a ->
                    { Attempt = (get "attempt" a).GetInt32()
                      Mark = optText "mark" a
                      Agent = text "agent" a
                      DispatchedAt = time "dispatched_at" a
                      Link = (match text "link" a with "exact" -> Exact | "by_time" -> ByTime | "none" -> NoLink | _ -> failwith "not a link")
                      Why = optText "why" a
                      From = time "from" a
                      To = time "to" a
                      Amounts = many "amounts" amount a
                      // a file of an older reins has none
                      Agents = (match a.TryGetProperty "agents" with | true, _ -> many "agents" agent a | _ -> []) }) })
      Orchestration = many "orchestration" amount root
      Sources = root |> many "sources" (fun s -> text "host" s, text "chat" s, text "file" s, (get "size" s).GetInt64(), (get "read_to" s).GetInt64(), text "head" s)
      Problems = root |> many "problems" (fun p -> string (p.GetString())) }

type Stored =
    /// Not collected yet, or nothing to collect.
    | Absent
    | Damaged
    | Collected of Document

/// The usage of a session as it was collected last. Reads this one file and never throws.
let read (sessionDir: string) : Stored =
    let path = usagePath sessionDir
    try
        if not (File.Exists path) then Absent
        elif PathSafety.isLink path then Damaged
        else
            use stream = Registry.openShared path
            use doc = JsonDocument.Parse stream
            Collected(ofJson doc.RootElement)
    with _ -> Damaged

// ---------------------------------------------------------------------------
// Amounts
// ---------------------------------------------------------------------------

/// The calls added up by day, host and model. Each call has a price of its own; one without makes the dollars of its sum
/// unknown, since a sum that leaves it out would be too low.
let amountsOf (prices: Pricing.Table) (host: string) (rows: Row list) : Amount list =
    let sumIfAll (f: Row -> 'a option) (add: 'a list -> 'a) (rows: Row list) = if rows |> List.forall (fun r -> (f r).IsSome) then Some(rows |> List.choose f |> add) else None
    rows
    |> List.groupBy (fun r -> dayOf r.At, r.Model)
    |> List.sortBy fst
    |> List.map (fun ((day, model), rows) ->
        let priced =
            if host <> Attempts.claude then [ None ]
            else
                rows
                |> List.map (fun r ->
                    Pricing.priceOf prices
                        { Model = r.Model; Day = DateOnly.FromDateTime r.At; Input = r.Input; CacheRead = r.CacheRead; Write5m = r.Write5m; Write1h = r.Write1h
                          Output = r.Output; WebSearches = r.WebSearches; Modifiers = r.Modifiers })
        let allPriced = priced |> List.forall Option.isSome
        let sum (f: Row -> int64) = rows |> List.sumBy f
        { Day = day
          Host = host
          Model = model
          Calls = sum (fun r -> r.Calls)
          Input = sum (fun r -> r.Input)
          CacheRead = sum (fun r -> r.CacheRead)
          CacheWrite = sum (fun r -> r.Write5m + r.Write1h)
          CacheWrite1h = (if host = Attempts.claude then Some(sum (fun r -> r.Write1h)) else None)
          Output = sum (fun r -> r.Output)
          Reasoning = sumIfAll (fun r -> r.Reasoning) List.sum rows
          Credits = sumIfAll (fun r -> r.NanoCredits) List.sum rows |> Option.map (fun n -> decimal n / 1_000_000_000m)
          Usd = (if allPriced then Some(Math.Round(priced |> List.sumBy (fun p -> fst p.Value), 6)) else None)
          PriceFrom = (if allPriced then Some((priced |> List.map (fun p -> snd p.Value) |> List.max).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) else None) })

// ---------------------------------------------------------------------------
// Whose call it is (FR-029)
// ---------------------------------------------------------------------------

/// An attempt of any session of the workspace that ran in one of the chats.
type private Known =
    { Session: string
      Archive: string option
      RunKey: string
      Of: Attempts.Attempt
      /// What names the attempt in the logs: its mark, or `Attempts.cardName` and its number for one from before there were marks.
      Name: string option
      /// When its agent had to be ready: `step done`, or the next attempt of the card.
      End: DateTime option }

type private Owner =
    /// Not started by reins, or not known whose.
    | Nobody
    | Several of Known list
    | Whose of Known * Link

/// The owner of the rows of each subagent log, in order, and from which time on (for the agents it started itself).
type private Split =
    { Rows: (Row * Owner) list
      Turns: (DateTime * Owner) list
      Chat: string
      /// The agent, by the name of its file: a resumed chat and a renamed project folder have the same agent once more.
      Agent: string
      /// Another agent started it, or the one that started that, and nothing says which.
      Orphan: bool
      /// Started by another agent, whose owner it has.
      Inherited: bool }

/// Cards that messages name by their folder, as the attempt they stand for: the one of the agent's type that was out at the
/// time. A message that names none such, or several, says nothing. Neither does one that comes while the attempt of the
/// agent is still out: it may as well name the card of somebody else.
let private withNames (known: Known list) (l: Log) : Log =
    if not (l.Marks |> List.exists (snd >> isCardName)) then l
    else
        let isOut (at: DateTime) (k: Known) = k.Of.DispatchedAt |> Option.exists (fun d -> d <= at) && not (k.End |> Option.exists (fun e -> e < at))
        let mine = known |> List.filter (fun k -> k.Of.Mark.IsNone && k.Name.IsSome && k.Of.Agent = l.AgentType)
        let mutable current: Known option = None
        let marks =
            [ for (at, m) in l.Marks do
                  if not (isCardName m) then yield at, m
                  elif not (current |> Option.exists (isOut at)) then
                      let cards = m.Split '+'
                      match mine |> List.filter (fun k -> isOut at k && Array.contains (Attempts.cardName k.Session k.RunKey) cards) with
                      | [ k ] ->
                          current <- Some k
                          yield at, k.Name.Value
                      | _ -> () ]
        let named = marks |> List.filter (snd >> isCardName)
        let nameAt (t: DateTime) = named |> List.filter (fun (at, _) -> at <= t) |> List.tryLast |> Option.map snd |> Option.defaultValue ""
        { l with Marks = marks; Rows = l.Rows |> List.map (fun r -> if isCardName r.Mark then { r with Mark = nameAt r.At } else r) }

let private splitAgents (known: Known list) (logs: Log list) : Map<string, Split> =
    let agents = logs |> List.filter isSubagent
    let nameOf (l: Log) = l.Folder + "/" + l.Chat + "/" + l.File
    let byMark = known |> List.choose (fun k -> k.Name |> Option.map (fun m -> m, k)) |> List.distinctBy fst |> Map.ofList
    let allMarks = agents |> List.collect (fun l -> l.Marks |> List.map snd)
    let seen = allMarks |> Set.ofList
    /// Attempts whose mark is nowhere: only the time can tell where they are.
    let lost =
        known
        |> List.filter (fun k ->
            k.Of.Agent <> "human" && k.Of.AgentChat.IsNone && k.Of.Way <> HostAdapters.sessionWay && k.Of.Chat |> Option.exists (fun c -> c.Host = Attempts.claude)
            && not (k.Name |> Option.exists (fun m -> seen |> Set.exists (fun s -> s = m || s.Split '+' |> Array.contains m))))
    let fits (chat: string) (agent: string) (t: DateTime) =
        if agent = "" then []
        else
            lost
            |> List.filter (fun k ->
                k.Of.Agent = agent
                && (k.Of.Chat |> Option.exists (fun c -> c.Id = chat) || k.Of.DoneChat |> Option.exists (fun c -> c.Id = chat))
                && k.Of.DispatchedAt |> Option.exists (fun d -> d <= t)
                && not (k.End |> Option.exists (fun e -> e < t)))
    let ownerOfMark (mark: string) : Owner =
        match mark.Split '+' |> Array.toList |> List.choose byMark.TryFind with
        | [ k ] when not (mark.Contains '+') -> Whose(k, Exact)
        | [] -> Nobody
        | ks -> Several ks
    // An agent goes on with the next card and nobody repeated the mark: calls after `step done` of its card belong to the
    // one card that is open for such an agent.
    let along (chat: string) (start: Owner) (rows: Row list) : (Row * Owner) list =
        let mutable owner = start
        let mutable mark = if rows.IsEmpty then "" else rows.Head.Mark
        [ for r in rows do
              if r.Mark <> mark then
                  mark <- r.Mark
                  owner <- if mark = "" then Nobody else ownerOfMark mark
              match owner with
              | Whose(k, _) when k.End |> Option.exists (fun e -> e < r.At) ->
                  match fits chat k.Of.Agent r.At |> List.filter (fun x -> x <> k) with
                  | [] -> ()
                  | [ next ] -> owner <- Whose(next, ByTime)
                  | several -> owner <- Several several
              | _ -> ()
              yield r, owner ]
    let done' = Dictionary<string, Split>()
    let turnsOf (first: DateTime option) (start: Owner) (l: Log) (rows: (Row * Owner) list) =
        [ yield defaultArg first DateTime.MinValue, start
          for (at, mark) in l.Marks do yield at, ownerOfMark mark
          for (r, o) in rows do yield r.At, o ]
        |> List.sortBy fst
    let rec split (depth: int) (l: Log) : Split =
        match done'.TryGetValue(nameOf l) with
        | true, s -> s
        | _ ->
            let parent = l.Parent |> Option.bind (fun p -> agents |> List.tryFind (fun x -> x.Folder = l.Folder && x.Chat = l.Chat && x.File = $"agent-{p}.jsonl"))
            let start =
                if not l.Marks.IsEmpty then Nobody
                else
                    match parent, l.First with
                    // what a card's agent starts is the card's
                    | Some p, Some t when depth < 20 ->
                        (split (depth + 1) p).Turns |> List.filter (fun (at, _) -> at <= t) |> List.tryLast |> Option.map snd |> Option.defaultValue Nobody
                    | None, Some t when l.Parent.IsNone ->
                        match fits l.Chat l.AgentType t with
                        | [] -> Nobody
                        | [ k ] -> Whose(k, ByTime)
                        | ks -> Several ks
                    | _ -> Nobody
            let start = if l.Marks.IsEmpty then start else (if l.Rows.IsEmpty || l.Rows.Head.Mark = "" then Nobody else ownerOfMark l.Rows.Head.Mark)
            let rows = along l.Chat start (l.Rows |> List.sortBy (fun r -> r.At))
            let orphan =
                l.Marks.IsEmpty
                && (match parent with
                    | Some p when depth < 20 -> (split (depth + 1) p).Orphan
                    | _ -> l.Nested)
            let s = { Rows = rows; Turns = turnsOf l.First start l rows; Chat = l.Chat; Agent = l.File; Orphan = orphan; Inherited = l.Marks.IsEmpty && l.Parent.IsSome }
            done'[nameOf l] <- s
            s
    [ for l in agents do yield nameOf l, split 0 l ] |> Map.ofList

/// Attempts that by time have more than one agent, or share one: nobody can say whose the calls are.
let private unclear (splits: Map<string, Split>) : Known list =
    let byTime =
        [ for KeyValue(_, s) in splits do
              for (_, o) in (if s.Inherited then [] else s.Rows) do
                  match o with
                  | Whose(k, ByTime) -> yield k, s.Agent
                  | _ -> () ]
        |> List.distinct
    let twice = byTime |> List.countBy fst |> List.filter (fun (_, n) -> n > 1) |> List.map fst
    let several = [ for KeyValue(_, s) in splits do for (_, o) in s.Turns do match o with Several ks -> yield! ks | _ -> () ]
    twice @ several |> List.distinct

// ---------------------------------------------------------------------------
// The document of a session
// ---------------------------------------------------------------------------

module private Why =
    let old = "the run is from before usage was collected"
    let host = "this host leaves no usage that can be read"
    let noChat = "the host chat of the attempt is not known"
    let noLog = "the log of the chat is not there"
    let unclear = "several cards or agents fit, and no mark tells which"
    let notFound = "no agent of the chat has the mark or names the card, and none fits by time"

type private Work =
    { Runs: (string option * Runs.Run) list
      Known: Known list
      Session: string
      Opened: DateTime
      Logs: Log list
      /// Of the main chats of other sessions: the calls that are in `Logs` too.
      Elsewhere: Log list
      Prices: Pricing.Table }

/// An agent with its counted calls in one attempt. `File` names it, also in `By`.
type private Worker =
    { File: string
      Kind: string
      Name: string option
      By: string option
      Since: DateTime option
      Calls: Row list }

/// The agents that made the calls, and those that started one of them, also when they made none.
let private agentsOf (prices: Pricing.Table) (host: string) (workers: Worker list) : AgentUsage list =
    let byFile = workers |> List.map (fun w -> w.File, w) |> Map.ofList
    let rec withStarters (seen: Set<string>) (file: string) : Set<string> =
        match byFile.TryFind file with
        | Some w when not (seen.Contains file) -> w.By |> Option.fold withStarters (seen.Add file)
        | _ -> seen
    let shown = workers |> List.filter (fun w -> not w.Calls.IsEmpty) |> List.fold (fun seen w -> withStarters seen w.File) Set.empty
    let parentOf (w: Worker) = w.By |> Option.filter (fun p -> shown.Contains p && not ((withStarters Set.empty p).Contains w.File))
    workers
    |> List.filter (fun w -> shown.Contains w.File)
    |> List.map (fun w ->
        let times = w.Calls |> List.map (fun r -> r.At)
        { Id = agentId w.File; Parent = parentOf w |> Option.map agentId; Agent = w.Kind; Title = w.Name
          From = (match Option.toList w.Since @ times with [] -> None | ts -> Some(List.min ts)); To = (if times.IsEmpty then None else Some(List.max times))
          Amounts = amountsOf prices host w.Calls })
    |> List.sortBy (fun a -> a.From |> Option.defaultValue DateTime.MaxValue, a.Parent.IsSome, a.Id)

let private documentOf (w: Work) (problems: ResizeArray<string>) (now: DateTime) : Document =
    // the session of a card, with the agents it started (spec 023): all of it is one attempt
    let cardChats = w.Known |> List.choose (fun k -> if k.Of.Host = Attempts.claude then k.Of.AgentChat else None) |> Set.ofList
    let cardLogs, claudeLogs = w.Logs |> List.filter (fun l -> l.Host = Attempts.claude) |> List.partition (fun l -> cardChats.Contains l.Chat)
    let claudeLogs = claudeLogs |> List.map (withNames w.Known)
    let copilotLogs = w.Logs |> List.filter (fun l -> l.Host = Attempts.copilot)
    let splits = splitAgents w.Known claudeLogs
    let cannotTell = unclear splits
    // One answer can stand in several files (a resumed or forked chat copies the old messages). It counts once: in the main
    // chat if it is there, else where its owner is known.
    let answers = Dictionary<string, Row list * Owner * string * Set<string>>() // rows, owner, its agent, main chats it stands in
    let rank (o: Owner) = match o with Whose(_, Exact) -> 0 | Whose _ -> 1 | Several _ -> 2 | Nobody -> 3
    for l in claudeLogs |> List.filter (isSubagent >> not) do
        for (id, rows) in l.Rows |> List.groupBy (fun r -> answerOf r.Id) do
            match answers.TryGetValue id with
            | true, (known, owner, agent, chats) -> answers[id] <- (better known rows, owner, agent, chats.Add l.Chat)
            | _ -> answers[id] <- (rows, Nobody, "", Set.singleton l.Chat)
    for l in w.Elsewhere |> List.filter (fun l -> l.Host = Attempts.claude) do
        for (id, rows) in l.Rows |> List.groupBy (fun r -> answerOf r.Id) do
            match answers.TryGetValue id with
            | true, (known, owner, agent, chats) -> answers[id] <- (better known rows, owner, agent, chats.Add l.Chat)
            | _ -> ()
    for KeyValue(_, s) in splits do
        for (id, rows) in s.Rows |> List.groupBy (fun (r, _) -> answerOf r.Id) do
            let owner = snd rows.Head
            let rows = List.map fst rows
            match answers.TryGetValue id with
            | true, (known, old, agent, chats) ->
                let owner, agent = if chats.IsEmpty && rank owner < rank old then owner, s.Agent else old, agent
                answers[id] <- (better known rows, owner, agent, chats)
            | _ -> answers[id] <- (rows, owner, s.Agent, Set.empty)
    let mine = Dictionary<Known * Link, ResizeArray<string * Row>>() // the agent that made it
    let main = ResizeArray<Row list * Set<string>>()
    for KeyValue(_, (rows, owner, agent, chats)) in answers do
        if not chats.IsEmpty then main.Add(rows, chats)
        else
            match owner with
            | Whose(k, link) when k.Session = w.Session && not (link = ByTime && List.contains k cannotTell) ->
                let rows = rows |> List.map (fun r -> agent, r)
                match mine.TryGetValue((k, link)) with
                | true, l -> l.AddRange rows
                | _ -> mine[(k, link)] <- ResizeArray rows
            | _ -> ()
    /// Every agent that was at work for an attempt at some time, with its calls in it. One agent can have several logs, all with
    /// the same name (a resumed chat, a renamed project folder).
    let logsOf = claudeLogs |> List.filter isSubagent |> List.groupBy (fun l -> l.File) |> Map.ofList
    // thousands of calls follow each other under one owner: the first one says since when
    let changes (turns: (DateTime * Owner) list) =
        (match turns with first :: _ -> [ first ] | [] -> []) @ (List.pairwise turns |> List.choose (fun ((_, before), (at, o)) -> if Object.ReferenceEquals(before, o) then None else Some(at, o)))
    let turnsOfAgent = [ for KeyValue(_, s) in splits -> s.Agent, changes s.Turns ] |> List.groupBy fst |> List.map (fun (file, xs) -> file, List.collect snd xs)
    let workersOf (k: Known) (link: Link) (rows: (string * Row) list) : Worker list =
        let calls = rows |> List.groupBy fst |> List.map (fun (file, xs) -> file, List.map snd xs) |> Map.ofList
        [ for (file, turns) in turnsOfAgent do
              match turns |> List.choose (fun (at, o) -> match o with Whose(x, l) when l = link && x = k -> Some at | _ -> None) with
              | [] -> ()
              | times ->
                  let logs = logsOf[file]
                  { File = file
                    Kind = logs |> List.map (fun l -> l.AgentType) |> List.tryFind ((<>) "") |> Option.defaultValue ""
                    Name = logs |> List.tryPick (fun l -> l.Title)
                    By = logs |> List.tryPick (fun l -> l.Parent) |> Option.map (fun p -> $"agent-{p}.jsonl")
                    Since = times |> List.filter ((<>) DateTime.MinValue) |> List.sort |> List.tryHead
                    Calls = calls.TryFind file |> Option.defaultValue [] } ]
    /// The agents of a card in a session of its own. What the main chat started names no parent.
    let workersOfChat (a: Attempts.Attempt) (logs: Log list) (rows: (string * Row) list) : Worker list =
        let own = logs |> List.tryFind (isSubagent >> not) |> Option.map (fun l -> l.File)
        [ for (file, logs) in logs |> List.groupBy (fun l -> l.File) do
              let isOwn = Some file = own
              { File = file
                Kind = (if isOwn then a.Agent else logs |> List.map (fun l -> l.AgentType) |> List.tryFind ((<>) "") |> Option.defaultValue "")
                Name = logs |> List.tryPick (fun l -> l.Title)
                By =
                  (if isOwn then None
                   else
                       match logs |> List.tryPick (fun l -> l.Parent) with
                       | Some p -> Some $"agent-{p}.jsonl"
                       | None when logs |> List.exists (fun l -> l.Nested) -> None
                       | None -> own)
                Since = logs |> List.choose (fun l -> l.First) |> List.sort |> List.tryHead
                Calls = rows |> List.filter (fun (f, _) -> f = file) |> List.map snd } ]
    let marksSeen = claudeLogs |> List.collect (fun l -> l.Marks |> List.map snd) |> Set.ofList
    // The main chat belongs to the session that is at work: the one whose `step` command comes next in it, or in another
    // chat that holds the same call. After the last command of all nobody is, so a chat that goes on with something else is
    // not counted.
    let commands =
        [ for k in w.Known do
              match k.Of.Chat, k.Of.DispatchedAt with Some c, Some t -> yield (c.Host, c.Id), (t, k.Session) | _ -> ()
              match k.Of.DoneChat, k.Of.DoneAt with Some c, Some t -> yield (c.Host, c.Id), (t, k.Session) | _ -> () ]
        |> List.groupBy fst
        |> List.map (fun (chat, xs) -> chat, xs |> List.map snd |> List.sort)
        |> Map.ofList
    let atWork (host: string) (chats: Set<string>) (t: DateTime) =
        t >= w.Opened
        && ([ for c in chats do yield! commands.TryFind(host, c) |> Option.defaultValue [] |> List.tryFind (fun (at, _) -> at >= t) |> Option.toList ]
            |> List.sort |> List.tryHead |> Option.map snd) = Some w.Session
    let orchestration =
        let claudeRows = [ for (rows, chats) in main do if atWork Attempts.claude chats rows.Head.At then yield! rows ]
        // a chat that is an attempt is not the orchestrator's, also when its agent ran `step done` itself
        let ofAttempts = w.Known |> List.choose (fun k -> k.Of.AgentChat) |> Set.ofList
        let copilotMain = copilotLogs |> List.filter (fun l -> not (ofAttempts.Contains l.Chat))
        let chatsOf =
            [ for l in copilotMain @ (w.Elsewhere |> List.filter (fun l -> l.Host = Attempts.copilot)) do for r in l.Rows -> r.Id, l.Chat ]
            |> List.groupBy fst
            |> List.map (fun (id, xs) -> id, xs |> List.map snd |> Set.ofList)
            |> Map.ofList
        let seen = HashSet<string>()
        let copilotRows =
            [ for l in copilotMain do
                  let rows = l.Rows |> List.filter (fun r -> not (isTotal r) && atWork Attempts.copilot chatsOf[r.Id] r.At && seen.Add r.Id)
                  // the total of a whole chat cannot be split by time
                  if l.Rows |> List.exists isTotal && commands.ContainsKey(l.Host, l.Chat) then
                      problems.Add "a Copilot chat logs only its total: the orchestration in it is not counted"
                  else
                      if l.HasSubagents && not rows.IsEmpty then
                          problems.Add "a Copilot chat started subagents: its log does not tell their calls apart, so they are counted under orchestration"
                      yield! rows ]
        amountsOf w.Prices Attempts.claude claudeRows @ amountsOf w.Prices Attempts.copilot copilotRows
    let usageOf (archive: string option) (run: Runs.Run) (a: Attempts.Attempt) : AttemptUsage =
        let result (link: Link) (why: string option) (host: string) (rows: Row list) (workers: Worker list) =
            let times = rows |> List.map (fun r -> r.At)
            { Attempt = a.N; Mark = a.Mark; Agent = a.Agent; DispatchedAt = a.DispatchedAt; Link = link; Why = why
              From = (if times.IsEmpty then None else Some(List.min times)); To = (if times.IsEmpty then None else Some(List.max times))
              Amounts = amountsOf w.Prices host rows; Agents = agentsOf w.Prices host workers }
        let none why = result NoLink (Some why) "" [] []
        match a.AgentChat with
        | Some chat when a.Host = Attempts.claude ->
            match cardLogs |> List.filter (fun l -> l.Chat = chat) with
            | [] -> none Why.noLog
            | logs ->
                // an answer that is also in the main log is the main chat's
                let logs = logs |> List.sortBy isSubagent
                let rows =
                    [ for l in logs do for (id, rows) in l.Rows |> List.groupBy (fun r -> answerOf r.Id) -> id, (l.File, rows) ]
                    |> List.groupBy fst
                    |> List.collect (fun (_, found) ->
                        let file = fst (snd found.Head)
                        found |> List.map (snd >> snd) |> List.reduce better |> List.map (fun r -> file, r))
                result Exact None Attempts.claude (List.map snd rows) (workersOfChat a logs rows)
        | None when a.Way = HostAdapters.sessionWay && a.Host = Attempts.claude -> none Why.noChat
        | Some chat ->
            // a chat of its own: everything in it is this attempt
            match copilotLogs |> List.tryFind (fun l -> l.Chat = chat) with
            | Some l ->
                // every log of this host has the same name, so the chat goes with it
                let only = { File = l.Chat + "/" + l.File; Kind = a.Agent; Name = None; By = None; Since = l.First; Calls = l.Rows }
                result Exact None Attempts.copilot l.Rows [ only ]
            | None -> none Why.noLog
        | None when a.Host <> Attempts.claude -> none Why.host
        | None ->
            match w.Known |> List.tryFind (fun k -> k.Session = w.Session && k.Archive = archive && k.RunKey = run.Key && k.Of.N = a.N) with
            | None -> none Why.noChat
            | Some k ->
                let rows (link: Link) = match mine.TryGetValue((k, link)) with | true, l -> List.ofSeq l | _ -> []
                let counted (link: Link) = let rows = rows link in result link None Attempts.claude (List.map snd rows) (workersOf k link rows)
                match a.Chat with
                | _ when k.Name |> Option.exists marksSeen.Contains -> counted Exact
                | None -> none Why.noChat
                | Some c when c.Host <> Attempts.claude -> none Why.host
                | Some _ when List.contains k cannotTell -> none Why.unclear
                | Some _ when not (rows ByTime).IsEmpty -> counted ByTime
                | Some c when not (claudeLogs |> List.exists (fun l -> l.Chat = c.Id)) -> none Why.noLog
                | Some _ -> none Why.notFound
    let runs =
        w.Runs
        |> List.filter (fun (_, r) -> r.Isolation <> "human")
        |> List.map (fun (archive, r) ->
            let attempts =
                match w.Known |> List.filter (fun k -> k.Session = w.Session && k.Archive = archive && k.RunKey = r.Key) with
                | [] ->
                    [ { Attempt = 1; Mark = None; Agent = r.Agent; DispatchedAt = r.DispatchedAt |> Option.bind RunGuard.parseTime; Link = NoLink; Why = Some Why.old
                        From = None; To = None; Amounts = []; Agents = [] } ]
                | all -> all |> List.map (fun k -> usageOf archive r k.Of)
            { Key = r.Key; Archive = archive; Repo = Runs.repoOfRun r; Attempts = attempts })
    let orphans =
        let known = [ for KeyValue(_, s) in splits do if not s.Orphan then yield s.Agent ] |> Set.ofList
        [ for KeyValue(_, s) in splits do
              if s.Orphan && not (known.Contains s.Agent) then
                  for (r, _) in s.Rows do
                      match answers.TryGetValue(answerOf r.Id) with
                      | true, (_, Nobody, _, chats) when chats.IsEmpty && atWork Attempts.claude (Set.singleton s.Chat) r.At -> yield s.Agent, r.Id
                      | _ -> () ]
    if not orphans.IsEmpty then
        problems.Add $"{orphans |> List.distinctBy snd |> List.length} call(s) of {orphans |> List.distinctBy fst |> List.length} agent(s) that another agent started are not counted: the logs do not say which one"
    match w.Logs |> List.sumBy (fun l -> l.Unreadable) with
    | 0 -> ()
    | n -> problems.Add $"{n} line(s) with a call were left out: its id, its time or its numbers are missing"
    let damaged = w.Logs |> List.sumBy (fun l -> l.Damaged)
    if damaged > 0 then problems.Add $"{damaged} damaged line(s) in the logs were left out"
    match w.Logs |> List.filter (fun l -> l.Gone) |> List.length with
    | 0 -> ()
    | n -> problems.Add $"{n} log file(s) are gone: what was counted from them before stays"
    { CollectedAt = isoMs now
      Runs = runs
      Orchestration = orchestration
      Sources = w.Logs |> List.map (fun l -> l.Host, l.Chat, l.File, l.Size, l.ReadTo, l.Head)
      Problems = problems |> Seq.distinct |> Seq.toList }

let private tokensIn (a: Amount) = a.Input + a.CacheRead + a.CacheWrite + a.Output

/// Per day, host and model the higher one of two amounts, as a whole. True: one of `kept` is.
let private higher (kept: Amount list) (now: Amount list) : Amount list * bool =
    let place (a: Amount) = a.Day, a.Host, a.Model
    let size (a: Amount) = tokensIn a, a.Calls
    let used = kept |> List.filter (fun k -> now |> List.tryFind (fun n -> place n = place k) |> Option.forall (fun n -> size k > size n))
    if used.IsEmpty then now, false
    else
        let places = used |> List.map place |> Set.ofList
        (now |> List.filter (fun n -> not (places.Contains(place n)))) @ used |> List.sortBy (fun a -> a.Host <> Attempts.claude, a.Day, a.Model), true

/// `kept`: numbers of a collection whose calls cannot be counted again, since the per-user state was lost. The higher one
/// stands, so the work since then is neither lost nor counted twice. True: at least one of them is in use.
let private withKept (kept: Document) (now: Document) : Document * bool =
    let mutable used = false
    let old = [ for r in kept.Runs do for a in r.Attempts -> identity r.Key a.Mark a.Attempt a.DispatchedAt, a ] |> List.distinctBy fst |> Map.ofList
    let both (f: DateTime -> DateTime -> DateTime) (a: DateTime option) (b: DateTime option) = match a, b with Some a, Some b -> Some(f a b) | _ -> Option.orElse b a
    let runs =
        now.Runs
        |> List.map (fun r ->
            { r with
                Attempts =
                    r.Attempts
                    |> List.map (fun a ->
                        match old.TryFind(identity r.Key a.Mark a.Attempt a.DispatchedAt) with
                        | None -> a
                        | Some k ->
                            match higher k.Amounts a.Amounts with
                            | _, false -> a
                            | amounts, true ->
                                used <- true
                                // The agents of the kept numbers go with them. When only a part of the numbers is kept, or
                                // the agents were not known then, their amounts add up to less than those of the attempt.
                                { a with Link = (if a.Link = NoLink then k.Link else a.Link); Why = None; Amounts = amounts; Agents = k.Agents; From = both min a.From k.From; To = both max a.To k.To }) })
    let orchestration, more = higher kept.Orchestration now.Orchestration
    { now with Runs = runs; Orchestration = orchestration }, used || more

// ---------------------------------------------------------------------------
// Collecting
// ---------------------------------------------------------------------------

/// `<state>/runs/<project-id>/<session>/session.usage.json`. The second dot keeps it apart from the run locks.
let statePath (project: string) (session: string) : string option =
    RunGuard.chatPath project session |> Option.map (fun p -> Path.Combine(string (Path.GetDirectoryName p), "session.usage.json"))

/// What is kept between two collections.
type private State =
    { /// None: not known yet.
      Opened: DateTime option
      /// False: only the first card says when the work began.
      OpenedKnown: bool
      /// The attempts of the session (`identity`). A session that has none of them is another one with the same name.
      Cards: string list
      /// Numbers that cannot be counted again.
      Kept: Document option
      Logs: Log list }

let private isMain (l: Log) : bool = not (isSubagent l)

let private readState (path: string) : State option =
    try
        if not (File.Exists path) then None
        else
            use stream = Registry.openShared path
            use doc = JsonDocument.Parse stream
            let root = doc.RootElement
            let field (name: string) = match root.TryGetProperty name with | true, v when v.ValueKind <> JsonValueKind.Null -> Some v | _ -> None
            if root.GetProperty("version").GetInt32() <> 1 then None
            else
                Some
                    { Opened = root.GetProperty("opened").GetString() |> Option.ofObj |> Option.bind RunGuard.parseTime
                      OpenedKnown = (field "opened_known" |> Option.forall (fun v -> v.GetBoolean()))
                      Cards = (match field "cards" with Some a -> [ for c in a.EnumerateArray() -> string (c.GetString()) ] | None -> [])
                      Kept = field "kept" |> Option.map ofJson
                      Logs = [ for l in root.GetProperty("logs").EnumerateArray() -> readLog l ] }
    with _ -> None

/// `main_from` and `main_to` stand at the start: the first and the last call of the main chats, for a quick look (`sharing`).
let private writeState (path: string) (s: State) : Result<unit, string> =
    use buffer = new MemoryStream()
    (use w = new Utf8JsonWriter(buffer)
     let times = [ for l in s.Logs do if isMain l then for r in l.Rows -> r.At ]
     w.WriteStartObject()
     w.WriteNumber("version", 1)
     if not times.IsEmpty then
         w.WriteString("main_from", isoMs (List.min times))
         w.WriteString("main_to", isoMs (List.max times))
     w.WriteString("opened", s.Opened |> Option.map isoMs |> Option.toObj)
     w.WriteBoolean("opened_known", s.OpenedKnown)
     w.WriteStartArray "cards"
     for c in s.Cards do w.WriteStringValue c
     w.WriteEndArray()
     s.Kept |> Option.iter (fun k ->
         w.WritePropertyName "kept"
         (toJson { k with Sources = []; Problems = [] }).WriteTo w)
     w.WriteStartArray "logs"
     for l in s.Logs do writeLog w l
     w.WriteEndArray()
     w.WriteEndObject())
    Registry.writeUserState path (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, int buffer.Length) + "\n")

let private runsOf (sessionDir: string) : (string option * Runs.Run) list =
    IssueLifecycle.allRuns sessionDir
    |> List.map (fun (path, run) ->
        let folder = string (Path.GetDirectoryName(string (Path.GetDirectoryName path)))
        let inArchive = string (Path.GetFileName(string (Path.GetDirectoryName folder))) = "runs.archive"
        (if inArchive then Some(string (Path.GetFileName folder)) else None), run)

/// The chats of a session that its per-user state names.
let private chatsSeen (project: string) (session: string) : (DateTime * string) list =
    RunGuard.chatsSeen project session |> List.filter (fun (_, c) -> Attempts.isChatId c)

/// The attempts of a card on Claude Code from before `step next` recorded them. When each went out and came back stands in
/// the journal of the session; the last one is in the run record too. The chat is the one the per-user state names. With
/// several it is the one named both before and after the time, else it is not known. There is no mark: an agent is found by
/// the folder of the card in its prompt, else by time.
let private recovered (seen: (DateTime * string) list) (events: Lazy<Journal.JournalEvent list>) (run: Runs.Run) : Attempts.Attempt list =
    let opened = RunGuard.parseTime run.OpenedAt
    let closed = run.ClosedAt |> Option.bind RunGuard.parseTime
    let dispatched = run.DispatchedAt |> Option.bind RunGuard.parseTime
    if run.Host <> Attempts.claude || seen.IsEmpty then []
    else
        let chatAt (t: DateTime) : Attempts.Chat option =
            let before = seen |> List.filter (fun (at, _) -> at <= t) |> List.tryLast |> Option.map snd
            let after = seen |> List.tryFind (fun (at, _) -> at >= t) |> Option.map snd
            match before, after with
            | Some a, Some b when a <> b -> None
            | _ -> Option.orElse after before |> Option.map (fun id -> { Attempts.Host = Attempts.claude; Attempts.Id = id })
        let timesOf (kind: string) =
            [ for e in events.Value do
                  if e.Type = kind && (match e.Payload["key"] with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, k -> k = run.Key | _ -> false) | _ -> false) then
                      match RunGuard.parseTime e.At with
                      // the key can stand for a card of an earlier engine run too
                      | Some t when opened |> Option.forall (fun o -> o <= t) && closed |> Option.forall (fun c -> t <= c) -> yield t
                      | _ -> () ]
            |> List.sort
        let out = (timesOf "run_dispatched" @ Option.toList dispatched) |> List.distinct |> List.sort
        let refused = timesOf "handoff_rejected"
        out
        |> List.mapi (fun i t ->
            let back =
                match List.tryItem (i + 1) out with
                | None -> closed
                | Some next -> refused |> List.filter (fun r -> r >= t && r <= next) |> List.tryLast
            { N = i + 1; Attempt = i + 1; Mark = None; Agent = run.Agent; Host = run.Host; Chat = chatAt t; AgentChat = None
              Way = HostAdapters.subagentWay; Folder = None; DispatchedAt = Some t; StartAgainAt = None; ResumedAt = None
              DoneAt = back; DoneChat = back |> Option.bind chatAt })

let private knownOf (project: string) (session: string) (runs: (string option * Runs.Run) list) : Known list =
    // the run record gets the session of a card on Claude Code only when the card is done
    let withChat (a: Attempts.Attempt) =
        match a.AgentChat, a.Mark with
        | None, Some mark when a.Way = HostAdapters.sessionWay -> { a with AgentChat = StepSessions.bindingOf project session mark |> Option.map (fun b -> b.Chat) }
        | _ -> a
    let seen = lazy (chatsSeen project session)
    let events = lazy (try fst (Journal.readAll (Runs.eventsPath (Runs.sessionDir project session))) with _ -> [])
    [ for (archive, run) in runs do
          let attempts, nameOf =
              match Attempts.ofRun run with
              | [] -> recovered seen.Value events run, (fun (a: Attempts.Attempt) -> if a.Agent = "human" then None else Some $"{Attempts.cardName session run.Key}#{a.N}")
              | recorded -> List.map withChat recorded, (fun a -> a.Mark)
          for (i, a) in List.indexed attempts do
              let next = attempts |> List.tryItem (i + 1) |> Option.bind (fun n -> n.DispatchedAt)
              yield { Session = session; Archive = archive; RunKey = run.Key; Of = a; Name = nameOf a; End = a.DoneAt |> Option.orElse next } ]

let private cardsOf (known: Known list) : string list = known |> List.map (fun k -> identity k.RunKey k.Of.Mark k.Of.N k.Of.DispatchedAt) |> List.distinct

/// The state is of the session with these attempts, not of one that had the same name before.
let private isOf (known: Known list) (s: State) : bool = s.Cards.IsEmpty || (let cards = Set.ofList (cardsOf known) in s.Cards |> List.exists cards.Contains)

/// Attempts of the other sessions of the workspace that ran in one of `chats`. Most sessions name none of them, and their run
/// records are not parsed.
let private knownElsewhere (project: string) (session: string) (chats: Attempts.Chat list) : Known list =
    let ids = chats |> List.map (fun c -> c.Id) |> List.distinct
    let folders (dir: string) = try Directory.GetDirectories dir |> Array.toList with _ -> []
    [ for sdir in folders (Path.Combine(project, "_code_agent")) do
          let name = string (Path.GetFileName sdir)
          if name <> session then
              let files = [ for runs in Path.Combine(sdir, "runs") :: folders (Path.Combine(sdir, "runs.archive")) do for d in folders runs -> Path.Combine(d, "run.json") ]
              let named = files |> List.exists (fun f -> try File.Exists f && (let t = Registry.readShared f in ids |> List.exists t.Contains) with _ -> false)
              // the record of an older run names no chat, the per-user state does
              if named || chatsSeen project name |> List.exists (fun (_, c) -> List.contains c ids) then yield! knownOf project name (runsOf sdir) ]

/// Since when the main chat may be at work for the session: when `state.json` says it was made, but not before its folder
/// was and not after its first card. An agent writes `state.json`, so the time alone is not enough. It often holds a day
/// only: then the folder says when. False: the start is not
/// known, and the first card stands for it. That is so for a copied folder, and where the file system does not keep when a
/// folder was made (.NET gives the time of its last change then, which is after the first card).
let private openedAt (sessionDir: string) (runs: (string option * Runs.Run) list) : DateTime * bool =
    let first = runs |> List.choose (fun (_, r) -> RunGuard.parseTime r.OpenedAt) |> List.sort |> List.tryHead |> Option.defaultValue DateTime.UtcNow
    let created =
        try
            use doc = JsonDocument.Parse(Registry.readShared (Path.Combine(sessionDir, "state.json")))
            match doc.RootElement.TryGetProperty "created" with
            // a day alone does not say when
            | true, v when v.ValueKind = JsonValueKind.String && string (v.GetString()) |> Seq.contains 'T' -> RunGuard.parseTime (string (v.GetString()))
            | _ -> None
        with _ -> None
    let folder = try Directory.GetCreationTimeUtc sessionDir with _ -> DateTime.MaxValue
    // the time of a card has no parts of a second
    min first (max (defaultArg created folder) folder), folder < first.AddSeconds 1.0

let private stateHead = Regex("""\A\{"version":1,"main_from":"([^"]+)","main_to":"([^"]+)""", RegexOptions.Compiled)

/// The first and the last call of the main chats in a state file, from its first bytes.
let private mainTimes (path: string) : (DateTime * DateTime) option =
    try
        use stream = Registry.openShared path
        let bytes = Array.zeroCreate<byte> 160
        let n = stream.ReadAtLeast(Span bytes, bytes.Length, false)
        match stateHead.Match(Encoding.UTF8.GetString(bytes, 0, n)) with
        | m when m.Success -> Option.map2 (fun a b -> a, b) (RunGuard.parseTime m.Groups[1].Value) (RunGuard.parseTime m.Groups[2].Value)
        | _ -> None
    with _ -> None

/// The other sessions with calls in their main chats that `logs` has in main chats too: a chat that was resumed or forked
/// into a new one has the old messages in it. From their stored state; no log is read. Second: how many were not looked at.
let private sharing (late: unit -> bool) (project: string) (session: string) (logs: Log list) : (string * Log list) list * int =
    let idOf (host: string) (row: string) = host + "|" + answerOf row
    let rows = [ for l in logs do if isMain l then for r in l.Rows do if not (isTotal r) then yield l.Host, r ]
    if rows.IsEmpty then [], 0
    else
        let ids = HashSet(rows |> Seq.map (fun (host, r) -> idOf host r.Id))
        let times = rows |> List.map (fun (_, r) -> r.At)
        let first, last = List.min times, List.max times
        let mutable skipped = 0
        let found =
            [ for dir in (try Directory.GetDirectories(Path.Combine(project, "_code_agent")) |> Array.sort with _ -> [||]) do
                  let name = string (Path.GetFileName dir)
                  match (if name = session then None else statePath project name) with
                  | Some path when mainTimes path |> Option.exists (fun (from, till) -> from <= last && till >= first) ->
                      if late () then skipped <- skipped + 1
                      else
                          match readState path with
                          | Some s ->
                              let shared =
                                  [ for l in s.Logs do
                                        if isMain l then
                                            match l.Rows |> List.filter (fun r -> ids.Contains(idOf l.Host r.Id)) with
                                            | [] -> ()
                                            | rows -> yield { l with Rows = rows } ]
                              if not shared.IsEmpty && isOf (knownOf project name (runsOf dir)) s then yield name, shared
                          | None -> ()
                  | _ -> () ]
        found, skipped

type Outcome =
    | Written of Document
    /// No attempt is recorded, and none can be recovered: the session is from before usage was collected.
    | NothingToCollect

let lockWaitMs = 5000

let private write (sessionDir: string) (d: Document) =
    let path = usagePath sessionDir
    PathSafety.SafeFile.WriteAllText(path + ".tmp", (toJson d).ToJsonString(PipelineHome.jsonOptions).Replace("\r\n", "\n") + "\n")
    PathSafety.SafeFile.Move(path + ".tmp", path, true)

let private withUsageLock (sessionDir: string) (waitMs: int) (f: unit -> 'a) : Result<'a, string> =
    Runs.withLockAt (Path.Combine(sessionDir, Runs.usageLockName)) (Some Runs.usageLockMaxAge) sessionDir (fun () -> DateTime.UtcNow) waitMs f

let private mainChatsOf (own: Known list) : Attempts.Chat list =
    // the session of a card is no main chat, also when it ran `step done` itself
    let ofCards = own |> List.choose (fun k -> if k.Of.Way = HostAdapters.sessionWay then k.Of.AgentChat else None)
    own |> List.collect (fun k -> Option.toList k.Of.Chat @ Option.toList k.Of.DoneChat) |> List.filter (fun c -> not (List.contains c.Id ofCards)) |> List.distinct

/// The document from what is in the state, and the sessions that have calls of its main chats in theirs.
let private compute
    (late: unit -> bool)
    (project: string)
    (session: string)
    (runs: (string option * Runs.Run) list)
    (state: State)
    (opened: DateTime)
    (prices: Pricing.Table)
    (problems: ResizeArray<string>)
    (now: DateTime)
    : Document * bool * string list =
    let own = knownOf project session runs
    let shared, skipped = sharing late project session state.Logs
    if skipped > 0 then problems.Add $"the calls of {skipped} other session(s) are not compared yet: the next collection does it"
    let elsewhere = List.collect snd shared
    let chats = mainChatsOf own @ (elsewhere |> List.map (fun l -> { Attempts.Host = l.Host; Attempts.Id = l.Chat })) |> List.distinct
    let work =
        { Runs = runs; Known = own @ knownElsewhere project session chats; Session = session; Opened = opened; Logs = state.Logs; Elsewhere = elsewhere; Prices = prices }
    let document = documentOf work problems now
    match state.Kept |> Option.map (fun k -> withKept k document) with
    | Some(d, true) -> { d with Problems = d.Problems @ [ "numbers of an earlier collection are kept, since its calls cannot be counted again: they may be too low" ] }, true, List.map fst shared
    | _ -> document, false, List.map fst shared

/// Another session has been collected for the first time, or in one more chat, and calls that stood here are its own: the
/// orchestration of this session is counted again, from its stored state. No log is read. Never throws.
let private settle (late: unit -> bool) (project: string) (session: string) (prices: Pricing.Table) (now: DateTime) : unit =
    let sessionDir = Runs.sessionDir project session
    // out of time in the middle: a call would be taken for one that no other session has
    let cut = ref false
    let lateNow () =
        if late () then cut.Value <- true
        cut.Value
    try
        // the lock makes the folder: one that was deleted a moment ago must not come back
        if File.Exists(usagePath sessionDir) then
            withUsageLock sessionDir 250 (fun () ->
                match statePath project session |> Option.bind readState, read sessionDir with
                | Some({ Opened = Some opened } as state), Collected before ->
                    let after, _, _ = compute lateNow project session (runsOf sessionDir) state opened prices (ResizeArray()) now
                    if not cut.Value && after.Orchestration <> before.Orchestration then write sessionDir { before with Orchestration = after.Orchestration }
                | _ -> ())
            |> ignore
    with _ -> ()

/// Read what is new in the logs and write `usage.json`. `late`: stop reading; what was read counts and the next call goes on.
let collectWith (late: unit -> bool) (waitMs: int) (project: string) (session: string) (now: DateTime) : Result<Outcome, string> =
    let sessionDir = Runs.sessionDir project session
    match statePath project session with
    | None -> Error "the session name is refused"
    | Some state ->
    let runs = runsOf sessionDir
    if (knownOf project session runs).IsEmpty then Ok NothingToCollect
    else
        let prices, noPrices =
            match Pricing.shipped () with
            | Ok t -> t, None
            | Error e -> Pricing.noPrices, Some $"{e}: no dollars"
        withUsageLock sessionDir waitMs (fun () ->
            let problems = ResizeArray<string>()
            // read again: another collection may have ended while this one waited
            let runs = runsOf sessionDir
            let own = knownOf project session runs
            let stored = readState state |> Option.filter (isOf own)
            let opened, openedKnown =
                match stored with
                | Some { Opened = Some t; OpenedKnown = known } -> t, known
                | _ -> openedAt sessionDir runs
            let agentChats = own |> List.choose (fun k -> k.Of.AgentChat |> Option.map (fun id -> { Attempts.Host = k.Of.Host; Attempts.Id = id }))
            let mainChats = mainChatsOf own
            if not openedKnown && not mainChats.IsEmpty then problems.Add "the start of the session is not known: the main chat counts from its first card on"
            let old = stored |> Option.map (fun s -> s.Logs) |> Option.defaultValue []
            let same (a: Log) (b: Log) = a.Host = b.Host && a.Chat = b.Chat && a.Folder = b.Folder && a.File = b.File
            let found = [ for c in List.distinct (mainChats @ agentChats) do yield! filesOf c ]
            let mutable unread = 0
            // the small files first: a long main chat may use up the time
            let logs =
                found
                |> List.sortBy (fun (_, l) -> not (isSubagent l))
                |> List.choose (fun (path, l) ->
                    let before = old |> List.tryFind (same l)
                    // nothing in it can be of this session
                    let tooOld = before.IsNone && (try File.GetLastWriteTimeUtc path < opened with _ -> false)
                    if tooOld then None
                    elif late () then
                        unread <- unread + 1
                        before |> Option.map (withTitle l)
                    else
                        try
                            let log, finished = readOn path l before late
                            if not finished then unread <- unread + 1
                            // what a chat did before the session is no concern of ours, and is not kept
                            Some(if isSubagent log then log else { log with Rows = log.Rows |> List.filter (fun r -> r.At >= opened) })
                        with _ ->
                            problems.Add "a log file could not be read"
                            before |> Option.map (withTitle l))
            let gone = old |> List.filter (fun o -> not (found |> List.exists (fun (_, l) -> same l o))) |> List.map (fun l -> { l with Gone = true })
            let logs = logs @ gone |> List.sortBy (fun l -> l.Host, l.Chat, l.Folder, l.File)
            if unread > 0 then problems.Add $"{unread} log file(s) are not read to the end yet: the next collection goes on"
            noPrices |> Option.iter problems.Add
            let kept =
                match stored with
                | Some s -> s.Kept
                | None -> (match read sessionDir with Collected before -> Some before | _ -> None)
            let next = { Opened = Some opened; OpenedKnown = openedKnown; Cards = cardsOf own; Kept = kept; Logs = logs }
            // first the state: with a newer file and an older state the next collection only counts again. Two sessions that are
            // collected at the same time also see each other this way
            match writeState state next with
            | Error e -> Error e
            | Ok() ->
                let document, used, shared = compute late project session runs next opened prices problems now
                write sessionDir document
                // everything is counted again: what comes next is measured, and may also be lower
                if kept.IsSome && not used && unread = 0 then writeState state { next with Kept = None } |> ignore
                Ok(Written document, shared))
        |> Result.bind id
        |> Result.map (fun (outcome, shared) ->
            // Without the own lock, so that two sessions never wait for each other. In any order: with too many for the time of
            // a `step done`, the last ones by name would never get their turn.
            for other in List.randomShuffle shared do
                if not (late ()) then settle late project other prices now
            outcome)

let collect (project: string) (session: string) (now: DateTime) : Result<Outcome, string> =
    try collectWith (fun () -> false) lockWaitMs project session now
    with ex -> Error $"the usage could not be collected ({ex.GetType().Name})"

/// `step done` collects within this time, and leaves the rest to the next collection.
let quietBudgetMs = 1500
let private quietLimitMs = 1900

/// After `step done`: never an error, never a word, never longer than two seconds.
let collectQuietly (project: string) (session: string) : unit =
    try
        let clock = Diagnostics.Stopwatch.StartNew()
        let work =
            // not of the pool: a busy one would not begin in time
            Piped.onThread (fun () ->
                try collectWith (fun () -> clock.ElapsedMilliseconds > int64 quietBudgetMs) 0 project session DateTime.UtcNow |> ignore
                with _ -> ())
        // A disk that hangs is left behind: both files are written by a rename, so neither is ever half done.
        work.Wait quietLimitMs |> ignore
    with _ -> ()

// ---------------------------------------------------------------------------
// Sums (FR-031, FR-035) and limits (FR-036)
// ---------------------------------------------------------------------------

/// A sum over amounts. Dollars and credits add up what is known; the counts beside them say what is missing.
type Sum =
    { Calls: int64
      Input: int64
      CacheRead: int64
      CacheWrite: int64
      Output: int64
      /// None: no call has any. They are never added up with the dollars.
      Credits: decimal option
      Usd: decimal option
      CallsWithoutCredits: int64
      CallsWithoutUsd: int64 }

let tokensOf (s: Sum) : int64 = s.Input + s.CacheRead + s.CacheWrite + s.Output

let sumOf (amounts: Amount list) : Sum =
    let sum (f: Amount -> int64) = amounts |> List.sumBy f
    let known (f: Amount -> decimal option) = match amounts |> List.choose f with [] -> None | xs -> Some(List.sum xs)
    let without (host: string) (f: Amount -> decimal option) = amounts |> List.filter (fun a -> a.Host = host && (f a).IsNone) |> List.sumBy (fun a -> a.Calls)
    { Calls = sum (fun a -> a.Calls)
      Input = sum (fun a -> a.Input)
      CacheRead = sum (fun a -> a.CacheRead)
      CacheWrite = sum (fun a -> a.CacheWrite)
      Output = sum (fun a -> a.Output)
      Credits = known (fun a -> a.Credits)
      Usd = known (fun a -> a.Usd)
      CallsWithoutCredits = without Attempts.copilot (fun a -> a.Credits)
      CallsWithoutUsd = without Attempts.claude (fun a -> a.Usd) }

/// A card whose sum lacks at least one attempt.
let lacksData (r: RunUsage) : bool = r.Attempts |> List.exists (fun a -> a.Link = NoLink)

let allAmounts (d: Document) : Amount list = (d.Runs |> List.collect (fun r -> r.Attempts |> List.collect (fun a -> a.Amounts))) @ d.Orchestration

let private invariant (f: FormattableString) : string = FormattableString.Invariant f

let usdText (d: decimal) : string = invariant $"${Math.Round(d, 2):N2}"
let creditsText (d: decimal) : string = invariant $"{Math.Round(d, 2):N2}"
let countText (n: int64) : string = invariant $"{n:N0}"

/// The limits a session is over, one text each. Nothing is stopped.
let overLimits (limits: Limits) (d: Document) : string list =
    let s = sumOf (allAmounts d)
    let lacking =
        [ match d.Runs |> List.filter lacksData |> List.length with 0 -> () | n -> yield $"{n} of {d.Runs.Length} card(s) have no complete data" ]
    let note (more: string list) = match more @ lacking with [] -> "" | xs -> $""" ({String.Join("; ", xs)}, so it is more)"""
    let missing (n: int64) (what: string) = if n > 0L then [ $"{countText n} call(s) have no {what}" ] else []
    [ match limits.Tokens with
      | Some l when decimal (tokensOf s) > l -> yield $"{countText (tokensOf s)} tokens, over usage.limits.session_tokens {countText (int64 l)}{note []}"
      | _ -> ()
      match limits.Usd, s.Usd with
      | Some l, Some usd when usd > l -> yield $"""{usdText usd} at API list price, over usage.limits.session_usd {usdText l}{note (missing s.CallsWithoutUsd "price")}"""
      | _ -> ()
      match limits.Credits, s.Credits with
      | Some l, Some credits when credits > l -> yield $"""{creditsText credits} AI credits, over usage.limits.session_credits {creditsText l}{note (missing s.CallsWithoutCredits "credits")}"""
      | _ -> () ]

let private manifestOf (project: string) : JsonObject option =
    try (match JsonNode.Parse(File.ReadAllText(Repos.manifestPath project)) with :? JsonObject as o -> Some o | _ -> None) with _ -> None

/// The WARN lines of a session for `step next` and `reins runs`. Reads two files and never throws.
let limitWarnings (project: string) (session: string) : string list =
    try
        match limitsOf (manifestOf project) |> fst with
        | { Tokens = None; Usd = None; Credits = None } -> []
        | limits ->
            match read (Runs.sessionDir project session) with
            | Collected d -> overLimits limits d |> List.map (fun t -> $"WARN usage of session {session}: {t}. Tell the human; nothing is stopped")
            | _ -> []
    with _ -> []
