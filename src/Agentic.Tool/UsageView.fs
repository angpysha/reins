module Agentic.Tool.UsageView

// Spec 020 FR-031 to FR-036: the collected usage as others see it: the hub document (contracts/hub-json.md) and
// `reins usage show`. Reads `usage.json` and the run records, never a log. No chat id and no mark is shown, and of a
// chat only the short names its agents were started with (FR-038).

open System
open System.Globalization
open System.IO
open System.Text.Json.Nodes
open Agentic.Tool.Usage
open Agentic.Tool.UsageLimits

/// What is known of a session: the file, and every card and attempt the file does not have yet, as one without data. A card
/// of the file that is not among the runs any more belongs to an earlier engine run (`Archive` has a value).
type SessionUsage =
    { State: string
      CollectedAt: string option
      Document: Document }

/// The page compares with this text (contracts/hub-json.md).
let private notCollected = "not collected yet"

let private missing (run: Runs.Run) (a: Attempts.Attempt option) : AttemptUsage =
    { Attempt = (match a with Some a -> a.N | None -> 1)
      Mark = None
      Agent = (match a with Some a -> a.Agent | None -> run.Agent)
      DispatchedAt = (match a with Some a -> a.DispatchedAt | None -> run.DispatchedAt |> Option.bind RunGuard.parseTime)
      Link = NoLink
      Why = Some notCollected
      From = None
      To = None
      Amounts = []
      Agents = [] }

/// Nothing is known.
let noUsage : SessionUsage =
    { State = "not_collected"; CollectedAt = None; Document = { CollectedAt = ""; Runs = []; Orchestration = []; Sources = []; Problems = [] } }

let sessionUsage (sessionDir: string) (runs: Runs.Run list) : SessionUsage =
    let state, document =
        match read sessionDir with
        | Collected d -> "collected", d
        | Absent -> "not_collected", { CollectedAt = ""; Runs = []; Orchestration = []; Sources = []; Problems = [] }
        | Damaged -> "damaged", { CollectedAt = ""; Runs = []; Orchestration = []; Sources = []; Problems = [ "usage.json is damaged: run reins usage collect" ] }
    let identityOf (key: string) (a: AttemptUsage) = identity key a.Mark a.Attempt a.DispatchedAt
    // `step next --fresh` moves the runs away, and a new card can have the key of an old one: the key alone says nothing
    let cards =
        runs
        |> List.filter (fun r -> r.Isolation <> "human")
        |> List.map (fun r ->
            let known (ids: string list) = document.Runs |> List.tryFind (fun k -> k.Archive.IsNone && k.Key = r.Key && k.Attempts |> List.exists (fun a -> List.contains (identityOf k.Key a) ids))
            match Attempts.ofRun r with
            | [] ->
                // An older record tells the last time the card went out only. The file has all its attempts, recovered.
                let out = r.DispatchedAt |> Option.bind RunGuard.parseTime
                match document.Runs |> List.tryFind (fun k -> k.Archive.IsNone && k.Key = r.Key && out.IsSome && (List.tryLast k.Attempts |> Option.bind (fun a -> a.DispatchedAt)) = out) with
                | Some k -> r, k.Attempts |> List.map (fun a -> identityOf k.Key a, a), Some k
                | None ->
                    let id = identity r.Key None 1 out
                    r, [ id, missing r None ], known [ id ]
            | all ->
                let attempts = all |> List.map (fun a -> identity r.Key a.Mark a.N a.DispatchedAt, missing r (Some a))
                r, attempts, known (List.map fst attempts))
    let current =
        cards
        |> List.map (fun (r, attempts, known) ->
            let find (id: string) = known |> Option.bind (fun k -> k.Attempts |> List.tryFind (fun a -> identityOf k.Key a = id))
            { Key = r.Key; Archive = None; Repo = (match known with Some k -> k.Repo | None -> Runs.repoOfRun r)
              Attempts = attempts |> List.map (fun (id, none) -> find id |> Option.defaultValue none) })
    let matched = cards |> List.choose (fun (_, _, known) -> known |> Option.map (fun k -> k.Key)) |> Set.ofList
    let earlier =
        document.Runs
        |> List.choose (fun k ->
            if k.Archive.IsSome then Some k
            // one that never went out is no earlier card: it may have gone out since
            elif matched.Contains k.Key || k.Attempts |> List.forall (fun a -> a.DispatchedAt.IsNone) then None
            else Some { k with Archive = Some "" })
    { State = state
      CollectedAt = (if state = "collected" then Some document.CollectedAt else None)
      Document = { document with Runs = current @ earlier } }

// ---------------------------------------------------------------------------
// JSON
// ---------------------------------------------------------------------------

let private text (s: string) : JsonNode | null = JsonValue.Create s
let private optText (s: string option) : JsonNode | null = match s with Some s -> JsonValue.Create s | None -> null
let private number (n: int64) : JsonNode | null = JsonValue.Create n
let private money (d: decimal option) : JsonNode | null = match d with Some d -> JsonValue.Create(Math.Round(d, 6) / 1.000000000000000000000000000000m) | None -> null
let private stamp (t: DateTime option) : JsonNode | null = match t with Some t -> JsonValue.Create(Runs.utcStamp t) | None -> null

let private object (fields: (string * (JsonNode | null)) list) : JsonObject =
    let o = JsonObject()
    for (k, v) in fields do o[k] <- v
    o

let private objects (items: JsonObject list) : JsonNode | null =
    let a = JsonArray()
    for i in items do a.Add i
    a

let private texts (items: string list) : JsonNode | null =
    let a = JsonArray()
    for i in items do a.Add(JsonValue.Create i)
    a

let sumJson (s: Sum) : JsonObject =
    object
        [ "calls", number s.Calls
          "tokens", number (tokensOf s)
          "input", number s.Input
          "cache_read", number s.CacheRead
          "cache_write", number s.CacheWrite
          "output", number s.Output
          "credits", money s.Credits
          "usd", money s.Usd
          "calls_without_credits", number s.CallsWithoutCredits
          "calls_without_usd", number s.CallsWithoutUsd ]

/// An amount of usage.json without what is the same in all of them.
let private amountFields (a: Amount) : (string * (JsonNode | null)) list =
    [ "day", text a.Day
      "host", text a.Host
      "model", text a.Model
      "calls", number a.Calls
      "input", number a.Input
      "cache_read", number a.CacheRead
      "cache_write", number a.CacheWrite
      "output", number a.Output
      "reasoning", (match a.Reasoning with Some n -> number n | None -> null)
      "credits", money a.Credits
      "usd", money a.Usd ]

let private amounts (xs: Amount list) : JsonNode | null = xs |> List.map (amountFields >> object) |> objects

let private agentJson (a: AgentUsage) : JsonObject =
    object
        [ "id", text a.Id
          "parent", optText a.Parent
          "agent", text a.Agent
          "title", optText a.Title
          "from", stamp a.From
          "to", stamp a.To
          "amounts", amounts a.Amounts ]

let private attemptJson (a: AttemptUsage) : JsonObject =
    object
        [ "attempt", number (int64 a.Attempt)
          "agent", text a.Agent
          "dispatched_at", stamp a.DispatchedAt
          "link", text (linkName a.Link)
          "why", optText a.Why
          "from", stamp a.From
          "to", stamp a.To
          "amounts", amounts a.Amounts
          "agents", a.Agents |> List.map agentJson |> objects ]

/// `Step.usage`: the attempts of a card of the current engine run; null for a gate.
let stepJson (u: SessionUsage) (key: string) : JsonNode | null =
    match u.Document.Runs |> List.tryFind (fun r -> r.Archive.IsNone && r.Key = key) with
    | Some r -> r.Attempts |> List.map attemptJson |> objects
    | None -> null

/// The attempts of a card after its first one: what doing it again cost.
let private later (r: RunUsage) : Amount list = r.Attempts |> List.filter (fun a -> a.Attempt > 1) |> List.collect (fun a -> a.Amounts)

/// `Session.usage`.
let sessionJson (limits: Limits) (u: SessionUsage) : JsonObject =
    let d = u.Document
    object
        [ "state", text u.State
          "collected_at", optText u.CollectedAt
          "cards", number (int64 d.Runs.Length)
          "cards_without_data", number (d.Runs |> List.filter lacksData |> List.length |> int64)
          "total", sumJson (sumOf (allAmounts d))
          "later_attempts", sumJson (sumOf (d.Runs |> List.collect later))
          "orchestration", amounts d.Orchestration
          "earlier_cards",
          d.Runs
          |> List.filter (fun r -> r.Archive.IsSome)
          |> List.map (fun r -> object [ "key", text r.Key; "repo", optText r.Repo; "attempts", r.Attempts |> List.map attemptJson |> objects ])
          |> objects
          "over_limits", texts (overLimits limits d)
          "problems", texts d.Problems ]

/// `Workspace.usage`: every session with the repo of its cards; `mainRepo` is the one of the orchestration. `rows` and
/// `card_counts` are what a page needs to add up any period, repo, agent or model itself.
let workspaceJson (limits: Limits) (mainRepo: string option) (sessions: (SessionUsage * (RunUsage -> string option)) list) : JsonObject =
    let cards =
        [ for (u, repoOf) in sessions do
              for r in u.Document.Runs do yield repoOf r, r ]
    let rows =
        [ for (repo, r) in cards do
              for a in r.Attempts do
                  for x in a.Amounts do yield (x.Day, repo, Some a.Agent, x.Host, x.Model, a.Attempt > 1), x
          for (u, _) in sessions do
              for x in u.Document.Orchestration do yield (x.Day, mainRepo, None, x.Host, x.Model, false), x ]
        |> List.groupBy fst
        |> List.sortBy fst
        |> List.map (fun ((day, repo, agent, host, model, again), xs) ->
            let s = sumOf (List.map snd xs)
            object
                [ "day", text day
                  "repo", optText repo
                  "agent", optText agent
                  "host", text host
                  "model", text model
                  "later_attempt", JsonValue.Create again
                  "calls", number s.Calls
                  "input", number s.Input
                  "cache_read", number s.CacheRead
                  "cache_write", number s.CacheWrite
                  "output", number s.Output
                  "credits", money s.Credits
                  "usd", money s.Usd
                  "calls_without_credits", number s.CallsWithoutCredits
                  "calls_without_usd", number s.CallsWithoutUsd ])
    let counts =
        cards
        |> List.groupBy (fun (repo, r) ->
            let first = r.Attempts |> List.tryHead
            first |> Option.bind (fun a -> a.DispatchedAt) |> Option.map (fun t -> t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), repo, (first |> Option.map (fun a -> a.Agent) |> Option.defaultValue ""))
        |> List.sortBy fst
        |> List.map (fun ((day, repo, agent), xs) ->
            object
                [ "day", optText day
                  "repo", optText repo
                  "agent", text agent
                  "cards", number (int64 xs.Length)
                  "without_data", number (xs |> List.filter (snd >> lacksData) |> List.length |> int64) ])
    object
        [ "total", sumJson (sumOf (sessions |> List.collect (fun (u, _) -> allAmounts u.Document)))
          "cards", number (int64 cards.Length)
          "cards_without_data", number (cards |> List.filter (snd >> lacksData) |> List.length |> int64)
          "limits", object [ "session_tokens", money limits.Tokens; "session_usd", money limits.Usd; "session_credits", money limits.Credits ]
          "rows", objects rows
          "card_counts", objects counts ]

// ---------------------------------------------------------------------------
// reins usage
// ---------------------------------------------------------------------------

let estimateNote = "USD is an estimate at API list price, not a bill. AI credits are what the host logged; the two are never added up."

/// One session as a table: a line per card, attempt, host and model, then the orchestration and the total.
let table (session: string) (u: SessionUsage) : string =
    let d = u.Document
    let missingWord = "unavailable"
    let usd (s: Sum) =
        match s.Usd with
        | _ when s.Calls = 0L -> "-"
        | Some x when s.CallsWithoutUsd = 0L -> usdText x + " estimated"
        | Some x -> $"{usdText x} estimated, {countText s.CallsWithoutUsd} call(s) {missingWord}"
        | None when s.CallsWithoutUsd > 0L -> missingWord
        | None -> "-"
    let credits (s: Sum) =
        match s.Credits with
        | Some x when s.CallsWithoutCredits = 0L -> creditsText x + " measured"
        | Some x -> $"{creditsText x} measured, {countText s.CallsWithoutCredits} call(s) {missingWord}"
        | None when s.CallsWithoutCredits > 0L -> missingWord
        | None -> "-"
    let line (card: string) (attempt: string) (agent: string) (model: string) (s: Sum) (tokens: string) =
        [ card; attempt; agent; model; countText s.Calls; countText s.Input; countText s.CacheRead; countText s.CacheWrite; countText s.Output; credits s; usd s; tokens ]
    let models (xs: Amount list) = xs |> List.groupBy (fun a -> a.Host, a.Model) |> List.sortBy fst |> List.map (fun ((_, model), ys) -> model, sumOf ys)
    let rows =
        [ yield [ "card"; "attempt"; "agent"; "model"; "calls"; "input"; "cache read"; "cache write"; "output"; "AI credits"; "USD"; "tokens" ]
          for r in d.Runs do
              let card = match r.Archive with Some _ -> r.Key + " (earlier run)" | None -> r.Key
              for a in r.Attempts do
                  match a.Link, models a.Amounts with
                  | NoLink, _ -> yield [ card; string a.Attempt; a.Agent; "-"; "-"; "-"; "-"; "-"; "-"; "-"; "-"; $"{missingWord}: {defaultArg a.Why notCollected}" ]
                  | _, [] -> yield [ card; string a.Attempt; a.Agent; "-"; "0"; "-"; "-"; "-"; "-"; "-"; "-"; "measured: no call yet" ]
                  | link, xs -> for (model, s) in xs do yield line card (string a.Attempt) a.Agent model s (if link = ByTime then "measured, found by time" else "measured")
          for (model, s) in models d.Orchestration do yield line "orchestration" "-" "main chat" model s "measured"
          let all = sumOf (allAmounts d)
          let lacking = d.Runs |> List.filter lacksData |> List.length
          yield line "total" "-" "-" "-" all (if lacking = 0 then "measured" else $"measured; {lacking} of {d.Runs.Length} card(s) without complete data") ]
    let widths = [ for i in 0..11 -> rows |> List.map (fun r -> r[i].Length) |> List.max ]
    let aligned (r: string list) =
        String.Join("  ", List.zip r widths |> List.mapi (fun i (c, w) -> if i >= 4 && i <= 8 then c.PadLeft w else c.PadRight w)).TrimEnd()
    let collected =
        match u.CollectedAt with
        | Some t -> $"collected {t}"
        | None -> $"not collected (run: reins usage collect {session})"
    let again = d.Runs |> List.collect later |> sumOf
    String.Join("\n",
        [ yield $"usage of session {session}, {collected}"
          for r in rows do yield aligned r
          if again.Calls > 0L then
              let price = match again.Usd, again.Credits with
                          | None, None -> ""
                          | dollars, creds -> String.Join("", [ (match dollars with Some x -> $", {usdText x} estimated" | None -> ""); (match creds with Some x -> $", {creditsText x} AI credits" | None -> "") ])
              yield $"later attempts, part of the total: {countText (tokensOf again)} tokens{price}"
          for p in d.Problems do yield $"note: {p}"
          yield estimateNote ])
    + "\n"

let private usage = "usage: reins usage collect [<session>] [--target DIR] | usage show [<session>] [--target DIR] [--json]"

let private sessionNames (project: string) : string list =
    let dir = Path.Combine(project, "_code_agent")
    try
        if Directory.Exists dir then
            Directory.GetDirectories dir |> Array.map (fun d -> string (Path.GetFileName d)) |> Array.filter (fun n -> not (n.StartsWith '.')) |> Array.sort |> Array.toList
        else []
    with _ -> []

/// `reins usage collect|show`. Exit 0; 1 when a session could not be collected; 2 for wrong arguments, an unknown session, or
/// a collection of another process that does not end.
let runCli (cwd: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let mutable target = cwd
    let mutable asJson = false
    let mutable session: string option = None
    let mutable bad: string option = None
    let rec parse (json: bool) (xs: string list) =
        match xs with
        | [] -> ()
        | "--json" :: tail when json -> asJson <- true; parse json tail
        | "--target" :: v :: tail -> target <- PipelineHome.normalizePath v; parse json tail
        | [ "--target" ] -> bad <- Some "missing value for --target"
        | flag :: _ when flag.StartsWith("--", StringComparison.Ordinal) -> bad <- Some $"unknown argument: {flag}"
        | name :: tail when session.IsNone -> session <- Some name; parse json tail
        | extra :: _ -> bad <- Some $"unexpected argument: {extra}"
    let fail (message: string) = err.WriteLine $"ERROR {message}"; 2
    let withSessions (f: string list -> int) =
        match bad, session with
        | Some message, _ -> fail $"{message} ({usage})"
        | None, Some name when not (List.contains name (sessionNames target)) -> fail $"no session '{name}' under _code_agent"
        | None, Some name -> f [ name ]
        | None, None -> f (sessionNames target)
    match args with
    | "collect" :: rest ->
        parse false rest
        withSessions (fun names ->
            let codes =
                [ for name in names do
                      match collect target name now with
                      | Ok(Written d) ->
                          let s = sumOf (allAmounts d)
                          let lacking = d.Runs |> List.filter lacksData |> List.length
                          out.WriteLine $"OK {name}: {countText s.Calls} call(s), {countText (tokensOf s)} tokens; {lacking} of {d.Runs.Length} card(s) without complete data"
                          for p in d.Problems do out.WriteLine $"   note: {p}"
                          yield 0
                      | Ok NothingToCollect ->
                          if session.IsSome then out.WriteLine $"{name}: nothing to collect: no card of this session has been handed out since reins records the chat"
                          yield 0
                      | Error e ->
                          err.WriteLine $"ERROR {name}: {e}"
                          yield if e.StartsWith("session is locked", StringComparison.Ordinal) then 2 else 1 ]
            if session.IsNone && names.IsEmpty then out.WriteLine "no session under _code_agent"
            if codes.IsEmpty then 0 else List.max codes)
    | "show" :: rest ->
        parse true rest
        withSessions (fun names ->
            let limits, _ = limitsOf (try (match JsonNode.Parse(File.ReadAllText(Repos.manifestPath target)) with :? JsonObject as o -> Some o | _ -> None) with _ -> None)
            let all = names |> List.map (fun name -> let dir = Runs.sessionDir target name in name, sessionUsage dir (fst (Runs.listRuns dir)))
            // without a name: only the sessions that have something to show
            let shown = if session.IsSome then all else all |> List.filter (fun (_, u) -> u.State <> "not_collected")
            if asJson then
                let rows =
                    shown
                    |> List.map (fun (name, u) ->
                        object
                            [ "session", text name
                              "usage", sessionJson limits u
                              "steps", u.Document.Runs |> List.filter (fun r -> r.Archive.IsNone) |> List.map (fun r -> object [ "key", text r.Key; "usage", stepJson u r.Key ]) |> objects ])
                out.WriteLine((object [ "note", text estimateNote; "sessions", objects rows ]).ToJsonString PipelineHome.jsonOptions)
            elif shown.IsEmpty then out.WriteLine "no usage collected (run: reins usage collect)"
            else out.Write(String.Join("\n", shown |> List.map (fun (name, u) -> table name u)))
            0)
    | [] -> fail $"missing subcommand ({usage})"
    | sub :: _ -> fail $"unknown usage subcommand: {sub} ({usage})"
