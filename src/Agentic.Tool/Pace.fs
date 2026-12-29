module Agentic.Tool.Pace

// Spec 022 step 4c (FR-030 to FR-033): how fast the human answers, kept per user and nowhere else (`<state>/runs/pace/`), and
// the mark of an approval that looks hurried. It never stops an answer: what cannot be written is a warning.
//
//   answers.jsonl          one line for an answer; no text of a change and no comment
//   shown/<hash>.json      when a question was shown first, and which of its files were opened in the dashboard
//   seen/<hash>.json       of a session: a hash for each line of the files that were answered at a gate, and no text
//   off                    is there while it is switched off

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes

/// A file of the size that was opened in the dashboard, with the seconds from there to the answer.
type Opened = { Path: string; Lines: int; Seconds: float }

type Line =
    { Id: string
      At: string
      Workspace: string
      /// The workspace `Workspace` is a session copy of, or itself. "" in a line of before.
      Main: string
      /// The commits a round of a review stood on, by the folder of the repository; "" for the workspace itself.
      Commits: (string * string) list
      Session: string
      /// `gate <id>` or `review round <n>`
      Question: string
      /// `chat` | `terminal` | `dashboard` | `arv`
      Way: string
      Answer: string
      /// The hook recorded it as the human's message, or the human signed it.
      Proven: bool
      /// From the first time it was shown; None: not known.
      Seconds: float option
      /// The size: what this answer approves and was not approved or commented on before. 0: no approval.
      Lines: int
      Opened: Opened list
      /// The answers with a proof in the ten minutes before.
      Before: int
      /// The id of the decision record; "" when there is none.
      Record: string
      /// The approved files, with the hash of their content; "" for one that is deleted.
      Files: (string * string) list
      /// Why it looks hurried; "" when it does not.
      Hurried: string
      /// When the human said that they have read it since; "" before.
      ReadAt: string
      /// Of the questions about what a hurried approval in the chat may destroy (FR-034): `notAsked`, or what `step done --asked` said.
      /// "" when there were none to ask. An agent says it, so it is no proof and nothing is decided by it.
      Asked: string }

let notAsked = "not asked"
/// The gate was shown in another chat than the questions, and there nobody said what became of them.
let askedNotKnown = "not known"
/// The values of `step done --asked`.
let askedValues = [ "answered"; "skipped" ]

let minAnswers = 30
/// So many approvals are the base.
let baseSize = 100
let minAlike = 10
let minLines = 30
let maxFactor = 3
let minSpeed = 20.0
let before = TimeSpan.FromMinutes 10.0

/// The human answered, by a proof, and not in haste, or read it since.
let hasLooked (l: Line) : bool = l.Proven && (l.Hurried = "" || l.ReadAt <> "")

let private changesIn (section: string) : string[] =
    let mutable inHunk = false
    [| for l in section.Split '\n' do
           if l.StartsWith("diff --git ", StringComparison.Ordinal) then inHunk <- false
           elif l.StartsWith("@@", StringComparison.Ordinal) then inHunk <- true
           elif inHunk && l <> "" && (l[0] = '+' || l[0] = '-') then l |]

/// The added and removed lines of one file in a diff.
let changedLines (section: string) : int = (changesIn section).Length

/// The lines that only one of the two has. One that only moved is none.
let private difference (a: string[]) (b: string[]) : int =
    let count (lines: string[]) = lines |> Array.countBy id |> Map.ofArray
    let a, b = count a, count b
    let of' (m: Map<string, int>) key = m.TryFind key |> Option.defaultValue 0
    Seq.append a.Keys b.Keys |> Seq.distinct |> Seq.sumBy (fun key -> abs (of' a key - of' b key))

/// The lines that are new to who read the change `was` of the same file, and never more than `now` has.
let changedSince (was: string) (now: string) : int = min (changedLines now) (difference (changesIn was) (changesIn now))

// ---------------------------------------------------------------------------
// The mark
// ---------------------------------------------------------------------------

/// What was looked at in one go: the files that were opened, or the rest.
type private Part = { Size: int; Took: float; IsOpened: bool }

let private speedOf (p: Part) : float = float p.Size / max 1.0 p.Took

let private partsOf (l: Line) : Part list =
    match l.Seconds with
    | None -> []
    | Some seconds ->
        let opened = l.Opened |> List.sumBy (fun o -> o.Lines)
        [ if opened > 0 then { Size = opened; Took = l.Opened |> List.map (fun o -> o.Seconds) |> List.max; IsOpened = true }
          if l.Lines > opened then { Size = l.Lines - opened; Took = seconds; IsOpened = false } ]

/// The base: the first approvals, marked or not, and later ones whose mark the human took off. Nothing else that comes later: with
/// it haste would teach itself, and with it but for the marked ones the limit would creep down.
let private basis (history: Line list) : Line list * Line list =
    let approvals = history |> List.filter (fun l -> l.Proven && l.Lines > 0 && l.Seconds.IsSome)
    let first, later = List.splitAt (min baseSize approvals.Length) approvals
    first, later |> List.filter (fun l -> l.ReadAt <> "")

/// What the base says of the pace.
let private pattern (history: Line list) : Part list =
    let first, read = basis history
    first @ read |> List.collect partsOf

let private plural (n: int) (one: string) : string = if n = 1 then $"1 {one}" else $"{n} {one}s"

let private duration (seconds: float) : string =
    let s = int (Math.Round(min 1e8 (max 1.0 seconds)))
    if s <= 120 then plural s "second" else plural (int (Math.Round(float s / 60.0))) "minute"

let private ordinal (n: int) : string =
    let ending = match n % 10, n % 100 with _, (11 | 12 | 13) -> "th" | 1, _ -> "st" | 2, _ -> "nd" | 3, _ -> "rd" | _ -> "th"
    $"{n}{ending}"

/// The answers of `history` in the ten minutes before `at`: those with a proof, since a program can give others.
let private justBefore (at: DateTime) (history: Line list) : DateTime list =
    history |> List.filter (fun l -> l.Proven) |> List.choose (fun l -> RunGuard.parseTime l.At) |> List.filter (fun t -> t <= at && at - t <= before)

let private areEnough (history: Line list) : bool = (history |> List.filter (fun l -> l.Proven) |> List.length) >= minAnswers

/// Why `line` looks hurried beside the answers before it, and whether it is what was opened that was read too fast. `toLocal`: the
/// time of this computer.
let private judged (toLocal: DateTime -> DateTime) (history: Line list) (line: Line) : (string * bool) option =
    let known = pattern history
    let isFast (p: Part) =
        let alike = known |> List.filter (fun k -> k.Size * maxFactor >= p.Size && k.Size <= p.Size * maxFactor)
        let beside = if alike.Length >= minAlike then alike else known
        let speed = speedOf p
        p.Size >= minLines && speed > minSpeed
        && beside.Length >= minAlike
        // faster than 95 of 100
        && (beside |> List.filter (fun k -> speedOf k >= speed) |> List.length) * 20 < beside.Length
    if not (areEnough history) then None
    else
        match partsOf line |> List.filter isFast |> List.sortByDescending speedOf with
        | [] -> None
        | p :: _ ->
            let at = RunGuard.parseTime line.At
            let what = if p.IsOpened || line.Opened.IsEmpty then "" else " that were not opened"
            [ Some $"""{plural p.Size "line"}{what}, {duration p.Took}{(if p.IsOpened then " after they were opened" else "")}"""
              (match at |> Option.map (fun at -> at, justBefore at history) with
               | Some(at, (_ :: _ as times)) when line.Before >= 2 && line.Proven ->
                   Some $"""the {ordinal (line.Before + 1)} answer in {plural (max 1 (int (Math.Ceiling((at - List.min times).TotalMinutes)))) "minute"}"""
               | _ -> None)
              (match at |> Option.map toLocal with
               | Some t when t.Hour >= 22 || t.Hour < 6 -> Some("at " + t.ToString("HH:mm", CultureInfo.InvariantCulture))
               | _ -> None) ]
            |> List.choose id
            |> String.concat "; "
            |> fun why -> Some(why, p.IsOpened)

/// Why `line` looks hurried, or None.
let mark (toLocal: DateTime -> DateTime) (history: Line list) (line: Line) : string option = judged toLocal history line |> Option.map fst

// ---------------------------------------------------------------------------
// The files
// ---------------------------------------------------------------------------

let private folder () : string = Path.Combine(Registry.userRunsDirectory (), "pace")
let private answersPath () = Path.Combine(folder (), "answers.jsonl")
let private offPath () = Path.Combine(folder (), "off")
let private shownFolder () = Path.Combine(folder (), "shown")

let isOff () : bool = File.Exists(offPath ())

let workspaceOf (project: string) : string = RunGuard.canonicalRoot project

/// `f` while no other command writes here.
let private locked (waitMs: int) (f: unit -> Result<unit, string>) : Result<unit, string> =
    match Registry.withUserStateLock (Path.Combine(folder (), ".lock")) waitMs f with
    | Ok(Some r) -> r
    | Ok None -> Error "another command holds the list"
    | Error e -> Error e

let private toJson (l: Line) : string =
    let o = JsonObject()
    let put (key: string) (value: string) = o[key] <- JsonValue.Create value
    let number (n: float) : JsonNode = JsonValue.Create(Math.Round(n, 1))
    put "id" l.Id
    put "at" l.At
    put "workspace" l.Workspace
    put "main" l.Main
    o["commits"] <-
        JsonArray(
            [| for path, commit in l.Commits ->
                   let y = JsonObject()
                   y["path"] <- JsonValue.Create path
                   y["commit"] <- JsonValue.Create commit
                   y :> JsonNode | null |])
    put "session" l.Session
    put "question" l.Question
    put "way" l.Way
    put "answer" l.Answer
    o["proven"] <- JsonValue.Create l.Proven
    l.Seconds |> Option.iter (fun s -> o["seconds"] <- number s)
    o["lines"] <- JsonValue.Create l.Lines
    o["opened"] <-
        JsonArray(
            [| for x in l.Opened ->
                   let y = JsonObject()
                   y["path"] <- JsonValue.Create x.Path
                   y["lines"] <- JsonValue.Create x.Lines
                   y["seconds"] <- number x.Seconds
                   y :> JsonNode | null |])
    o["before"] <- JsonValue.Create l.Before
    put "record" l.Record
    o["files"] <-
        JsonArray(
            [| for path, hash in l.Files ->
                   let y = JsonObject()
                   y["path"] <- JsonValue.Create path
                   y["hash"] <- JsonValue.Create hash
                   y :> JsonNode | null |])
    put "hurried" l.Hurried
    put "read_at" l.ReadAt
    put "asked" l.Asked
    o.ToJsonString()

let private ofJson (text: string) : Line option =
    try
        use doc = JsonDocument.Parse text
        let o = doc.RootElement
        let has (key: string) = fst (o.TryGetProperty key)
        let text (o: JsonElement) (key: string) = match o.GetProperty(key).GetString() with null -> "" | s -> s
        Some
            { Id = text o "id"; At = text o "at"; Workspace = text o "workspace"; Main = (if has "main" then text o "main" else "")
              Commits = (if has "commits" then [ for x in o.GetProperty("commits").EnumerateArray() -> text x "path", text x "commit" ] else [])
              Session = text o "session"; Question = text o "question"; Way = text o "way"; Answer = text o "answer"
              Proven = o.GetProperty("proven").GetBoolean()
              Seconds = (match o.TryGetProperty "seconds" with | true, s -> Some(s.GetDouble()) | _ -> None)
              Lines = o.GetProperty("lines").GetInt32()
              Opened = [ for x in o.GetProperty("opened").EnumerateArray() -> { Path = text x "path"; Lines = x.GetProperty("lines").GetInt32(); Seconds = x.GetProperty("seconds").GetDouble() } ]
              Before = o.GetProperty("before").GetInt32()
              Record = text o "record"
              Files = [ for x in o.GetProperty("files").EnumerateArray() -> text x "path", text x "hash" ]
              Hurried = text o "hurried"
              ReadAt = text o "read_at"
              Asked = (if has "asked" then text o "asked" else "") }
    with _ -> None

/// The oldest first. A line that cannot be read is passed over.
let read () : Line list =
    try (if File.Exists(answersPath ()) then (Registry.readShared (answersPath ())).Split '\n' |> Array.toList |> List.choose ofJson else [])
    with _ -> []

/// What `read` passed over, in words.
let notRead () : string option =
    try
        if not (File.Exists(answersPath ())) then None
        else
            match (Registry.readShared (answersPath ())).Split '\n' |> Array.filter (fun row -> row.Trim() <> "" && (ofJson row).IsNone) |> Array.length with
            | 0 -> None
            | n -> Some $"""{n} line{(if n = 1 then "" else "s")} of the list of reins pace cannot be read"""
    with ex -> Some $"the list of reins pace cannot be read: {ex.Message}"

/// A last line without its end stays a line of its own.
let private append (line: Line) : Result<unit, string> =
    let path = answersPath ()
    let isOpen =
        File.Exists path
        && (use f = Registry.openShared path
            f.Length > 0L && (f.Seek(-1L, SeekOrigin.End) |> ignore; f.ReadByte() <> 10))
    Registry.appendUserState path ((if isOpen then "\n" else "") + toJson line)

let add (line: Line) : unit = locked 5000 (fun () -> append line) |> ignore

/// Writes the lines that `change` changes, and gives them back as they were; the caller holds the lock. The other lines stay byte
/// for byte, also those that cannot be read.
let private rewriteHeld (change: Line -> Line option) : Result<Line list, string> =
    let found = ResizeArray<Line>()
    let rows = if File.Exists(answersPath ()) then (Registry.readShared (answersPath ())).Split '\n' else [||]
    let next =
        rows
        |> Array.map (fun row ->
            match ofJson row |> Option.bind (fun l -> change l |> Option.map (fun next -> l, next)) with
            | Some(l, next) ->
                found.Add l
                toJson next
            | None -> row)
    (if found.Count = 0 then Ok() else Registry.writeUserState (answersPath ()) (String.Join("\n", next)))
    |> Result.map (fun () -> List.ofSeq found)

let private rewrite (change: Line -> Line option) : Result<Line list, string> =
    let result = ref []
    locked 5000 (fun () -> rewriteHeld change |> Result.map (fun lines -> result.Value <- lines))
    |> Result.map (fun () -> result.Value)

let private fileOf (parts: string list) : string = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("\n", parts)))) + ".json"

/// When a question was shown first, when which file was opened, and whether earlier haste was told with it.
type private Showing =
    { Content: string
      At: DateTime
      Opened: (string * DateTime) list
      /// `hurriedOnce` said what it had to say.
      SaidBack: bool }

let private showingPath (project: string) (session: string) (question: string) : string =
    Path.Combine(shownFolder (), fileOf [ workspaceOf project; session; question ])

let private readShowing (path: string) : Showing option =
    try
        if not (File.Exists path) then None
        else
            use doc = JsonDocument.Parse(Registry.readShared path)
            let o = doc.RootElement
            let time (e: JsonElement) = e.GetString() |> Option.ofObj |> Option.bind RunGuard.parseTime
            time (o.GetProperty "shown_at")
            |> Option.map (fun at ->
                { Content = (match o.GetProperty("content").GetString() with null -> "" | s -> s)
                  At = at
                  Opened = [ for p in o.GetProperty("opened").EnumerateObject() do match time p.Value with Some t -> p.Name, t | None -> () ]
                  SaidBack = fst (o.TryGetProperty "said_back") })
    with _ -> None

let private stamp (t: DateTime) : string = t.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)

let private writeShowing (path: string) (s: Showing) : Result<unit, string> =
    let o, opened = JsonObject(), JsonObject()
    for file, at in s.Opened do opened[file] <- JsonValue.Create(stamp at)
    o["content"] <- JsonValue.Create s.Content
    o["shown_at"] <- JsonValue.Create(stamp s.At)
    o["opened"] <- opened
    if s.SaidBack then o["said_back"] <- JsonValue.Create true
    Registry.writeUserState path (o.ToJsonString())

/// What was noted of a question before stays, unless its content is another one now. `change`: what comes to it, None for nothing.
let private note (now: DateTime) (project: string) (session: string) (question: string) (content: string) (change: Showing -> Showing option) : unit =
    try
        if not (isOff ()) then
            let path = showingPath project session question
            let next () =
                let was = readShowing path |> Option.filter (fun s -> s.Content = content)
                let s = was |> Option.defaultValue { Content = content; At = now; Opened = []; SaidBack = false }
                change s |> Option.orElse (if was.IsNone then Some s else None)
            if (next ()).IsSome then
                // a page or a card does not wait long for this
                locked 500 (fun () -> match next () with Some s -> writeShowing path s | None -> Ok()) |> ignore
    with _ -> ()

let noteShown (now: DateTime) (project: string) (session: string) (question: string) (content: string) : unit = note now project session question content (fun _ -> None)

/// The human opened a file of the question in the dashboard.
let noteOpened (now: DateTime) (project: string) (session: string) (question: string) (content: string) (path: string) : unit =
    note now project session question content (fun s -> if s.Opened |> List.exists (fst >> (=) path) then None else Some { s with Opened = s.Opened @ [ path, now ] })

/// The files of an open question that were opened in the dashboard.
let openedNow (project: string) (session: string) (question: string) : string list =
    readShowing (showingPath project session question) |> Option.map (fun s -> List.map fst s.Opened) |> Option.defaultValue []

/// An approved file of an answer. `Read`: the human wrote about a line of it.
type Approved = { Path: string; Hash: string; Lines: int; Read: bool }

type Answer =
    { Project: string
      Session: string
      Question: string
      /// What makes the question the same one: another round or other files have another one.
      Content: string
      Way: string
      Answer: string
      Proven: bool
      /// None: when it was given is not known, only that it came by now.
      At: DateTime option
      /// When it was shown at the latest, when nothing is noted: a signature shows it.
      Shown: DateTime option
      Files: Approved list
      Record: string
      /// `Line.Commits`
      Commits: (string * string) list
      /// The text of the files a gate asks about, by path.
      Texts: (string * string) list
      /// The files it leaves without an approval, and the decision records of the answers to the same question before it: an approval of
      /// theirs was taken back.
      Left: string list
      Earlier: string list
      /// The question stays open, so its clock goes on.
      Open: bool
      /// It was given in the chat and approves a destructive change (FR-034).
      Destroys: bool }

let private seenPath (project: string) (session: string) : string = Path.Combine(folder (), "seen", fileOf [ workspaceOf project; session ])

/// The files that the human answered at a gate (`hasLooked`), as they were then: the first 8 signs of a hash for each line.
let private readSeen (path: string) : Map<string, string[]> =
    try
        use doc = JsonDocument.Parse(Registry.readShared path)
        Map.ofList [ for p in doc.RootElement.EnumerateObject() -> p.Name, (match p.Value.GetString() with null -> [||] | s -> s |> Seq.chunkBySize 8 |> Seq.map String |> Array.ofSeq) ]
    with _ -> Map.empty

let private writeSeen (path: string) (seen: Map<string, string[]>) : Result<unit, string> =
    let o = JsonObject()
    for KeyValue(file, lines) in seen do o[file] <- JsonValue.Create(String.Join("", lines))
    Registry.writeUserState path (o.ToJsonString())

let private hashesOf (text: string) : string[] =
    let lines = text.Split '\n'
    (if text.EndsWith '\n' || text = "" then Array.truncate (lines.Length - 1) lines else lines)
    |> Array.map (fun l -> Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(l.TrimEnd '\r'))).Substring(0, 8))

/// An approval that looks hurried: why, and the files it approves that nobody approved or commented on before, each with its lines
/// and whether it was opened in the dashboard. `Opened`: the opened ones were read too fast, and not the rest.
type Haste = { Why: string; Opened: bool; Files: (string * int * bool) list }

/// The line of an answer, and what makes it look hurried. `showing`: what is noted of its question.
/// `seen`: the files as they were answered at a gate before.
let private lineOf (now: DateTime) (history: Line list) (showing: Showing option) (seen: Map<string, string[]>) (a: Answer) : Line * Haste option =
    let at = defaultArg a.At now
    let workspace = workspaceOf a.Project
    let since (t: DateTime) = match (at - t.ToUniversalTime()).TotalSeconds with s when s >= 0.0 && a.At.IsSome -> Some s | _ -> None
    let approvedBefore = set [ for l in history do if l.Workspace = workspace && l.Session = a.Session && hasLooked l then yield! l.Files ]
    let texts = Map.ofList a.Texts
    let approved =
        [ for f in a.Files do
              if not f.Read && not (approvedBefore.Contains((f.Path, f.Hash))) then
                  match seen.TryFind f.Path, texts.TryFind f.Path with
                  | Some was, Some text -> { f with Lines = min f.Lines (difference was (hashesOf text)) }
                  | _ -> f ]
    let size = approved |> List.filter (fun f -> f.Lines > 0)
    let line =
        { Id = Guid.NewGuid().ToString("N").Substring(0, 8)
          At = Runs.utcStamp at
          Workspace = workspace
          Main = workspaceOf (Repos.workspaceOfCopy a.Project |> Option.defaultValue a.Project)
          Commits = a.Commits
          Session = a.Session
          Question = a.Question
          Way = a.Way
          Answer = a.Answer
          Proven = a.Proven
          Seconds = showing |> Option.map (fun s -> s.At) |> Option.orElse a.Shown |> Option.bind since
          Lines = size |> List.sumBy (fun f -> f.Lines)
          Opened =
            [ for f in size do
                  match showing |> Option.bind (fun s -> s.Opened |> List.tryFind (fst >> (=) f.Path)) |> Option.bind (snd >> since) with
                  | Some seconds -> { Path = f.Path; Lines = f.Lines; Seconds = seconds }
                  | None -> () ]
          Before = (justBefore at history).Length
          Record = a.Record
          Files = [ for f in a.Files -> f.Path, f.Hash ]
          Hurried = ""
          ReadAt = ""
          Asked = "" }
    match judged (fun t -> t.ToLocalTime()) history line with
    | None -> line, None
    | Some(why, opened) -> { line with Hurried = why; Asked = (if a.Destroys then notAsked else "") }, Some { Why = why; Opened = opened; Files = [ for f in approved -> f.Path, f.Lines, line.Opened |> List.exists (fun o -> o.Path = f.Path) ] }

let private showingOf (a: Answer) : Showing option =
    readShowing (showingPath a.Project a.Session a.Question) |> Option.filter (fun s -> s.Content = a.Content)

let private seenOf (a: Answer) : Map<string, string[]> = if a.Texts.IsEmpty then Map.empty else readSeen (seenPath a.Project a.Session)

/// What `record` would say of an answer that is given now. Nothing is kept. `answer` reads the change, which can be large, so it is
/// asked for only when something can be marked.
let foresee (now: DateTime) (answer: unit -> Answer) : Haste option =
    try
        if isOff () then None
        else
            let history = read ()
            if not (areEnough history) then None
            else
                let answer = answer ()
                snd (lineOf now history (showingOf answer) (seenOf answer) answer)
    with _ -> None

/// Keeps an answer, and says whether it looks hurried. It is stored already, so nothing here may stop it, `answer` neither: what goes
/// wrong is one warning.
let record (now: DateTime) (answer: unit -> Answer) : Haste option =
    let haste = ref None
    let kept =
        try
            if isOff () then Ok()
            else
                let answer = answer ()
                locked 2000 (fun () ->
                    let seen = seenOf answer
                    let line, found = lineOf now (read ()) (showingOf answer) seen answer
                    haste.Value <- found
                    let isBack (l: Line) (path: string) = l.Record <> "" && List.contains l.Record answer.Earlier && List.contains path answer.Left
                    let takeBack (l: Line) = if l.Files |> List.exists (fst >> isBack l) then Some { l with Files = l.Files |> List.filter (fst >> isBack l >> not) } else None
                    (if answer.Left.IsEmpty || answer.Earlier.IsEmpty then Ok [] else rewriteHeld takeBack)
                    |> Result.bind (fun _ -> append line)
                    |> Result.bind (fun () ->
                        if not answer.Texts.IsEmpty && hasLooked line then
                            // without it the next look at these files is taken for the first one
                            (seen, answer.Texts) ||> List.fold (fun m (file, text) -> m.Add(file, hashesOf text)) |> writeSeen (seenPath answer.Project answer.Session) |> ignore
                        if answer.Open then Ok() else Registry.deleteUserState (showingPath answer.Project answer.Session answer.Question)))
        with ex -> Error ex.Message
    match kept with
    | Ok() -> ()
    | Error e -> eprintfn "WARN the answer counts, but it is not in the list of reins pace: %s" (HandoffRules.oneLine e)
    haste.Value

// ---------------------------------------------------------------------------
// What is said of it, once for an answer (FR-031)
// ---------------------------------------------------------------------------

/// At most three places to read, each with its why.
type Told =
    { Why: string
      Places: (string * string) list
      /// How the human takes it back once it is given, in a sentence; "" when there is no way.
      Back: string }

/// Without a model: the marked files in their order, then the largest that nobody opened. `marked`: path and why. When the opened ones
/// were read too fast, all of them are of those.
let placesOf (marked: (string * string) list) (h: Haste) : (string * string) list =
    let files = h.Files |> List.filter (fun (_, _, opened) -> opened || not h.Opened)
    let first = marked |> List.filter (fun (path, _) -> files |> List.exists (fun (p, _, _) -> p = path))
    let rest = files |> List.filter (fun (p, lines, opened) -> lines > 0 && opened = h.Opened && not (first |> List.exists (fun (path, _) -> path = p)))
    first @ [ for path, lines, _ in rest |> List.sortByDescending (fun (_, lines, _) -> lines) -> path, plural lines "line" ] |> List.truncate 3

/// A file of a gate has no mark, and an answer to a gate is not taken back.
let toldAtGate (h: Haste) : Told = { Why = h.Why; Places = placesOf [] h; Back = "" }

/// A name in a text for an agent, which could read it as words of its own.
let quoted (name: string) : string = "\"" + Proof.cut ((Proof.visible name).Replace("\"", "<U+0022>")) + "\""

let private toRead (t: Told) : string =
    let named = String.Join("; ", [ for path, why in t.Places -> $"{quoted path}: {Proof.visible why}" ])
    $"orth reading: {named}. {t.Back}".TrimEnd()

let private whyLine (why: string) : string = $"This approval looks hurried: {why}. It counts all the same."

/// The two lines below an answer in a terminal.
let belowAnswer (t: Told) : string list = [ whyLine t.Why; "W" + toRead t ]

/// The first of them, of the last answer to a question that was kept since `at`; None when that one is not marked.
let keptSince (at: DateTime) (project: string) (session: string) (question: string) : string option =
    let workspace = workspaceOf project
    read ()
    |> List.tryFindBack (fun l -> l.Workspace = workspace && l.Session = session && l.Question = question)
    |> Option.filter (fun l -> l.Hurried <> "" && String.CompareOrdinal(l.At, Runs.utcStamp at) >= 0)
    |> Option.map (fun l -> whyLine l.Hurried)

/// The two lines the hook gives to the agent.
let toGiveOn (t: Told) : string list =
    [ $"reins: give the human these two lines on once, as information and no request to ask again: this approval looks hurried: {t.Why}. It is recorded all the same."
      "reins: w" + toRead t ]

/// `text` as one word of a command that a human can paste into a shell; None when the shell would read more into it.
let pasted (text: string) : string option =
    if Proof.visible text <> text || text.IndexOfAny [| '"'; '$'; '`'; '\\'; '!'; '%' |] >= 0 then None else Some(Repos.quoted text)

/// The files `paths` that were approved in haste in another session of this workspace, and nobody read since: a line for each, three at
/// most (FR-032). This is all a chat or an endpoint gets to know. It goes by the path alone: git is asked by the command only.
let hurriedBefore (project: string) (session: string) (paths: string list) : string list =
    try
        if isOff () || not (File.Exists(answersPath ())) then []
        else
            let main = workspaceOf (Repos.workspaceOfCopy project |> Option.defaultValue project)
            let records = lazy (GateRecords.recordsDir project)
            // the last after the files, since it looks at the disk: a moved workspace is known by its records
            let isHere (l: Line) = (if l.Main = "" then l.Workspace else l.Main) = main || (l.Record <> "" && File.Exists(Path.Combine(records.Value, l.Record + ".json")))
            let paths = set paths
            let rows = (Registry.readShared (answersPath ())).Split '\n' |> Array.indexed |> Array.rev
            let found =
                rows
                // most lines have no mark, and to read them all as JSON takes much longer
                |> Seq.filter (fun (_, row) -> row <> "" && not (row.Contains("\"hurried\":\"\"", StringComparison.Ordinal)))
                |> Seq.choose (fun (i, row) -> ofJson row |> Option.map (fun l -> i, l))
                |> Seq.filter (fun (_, l) -> l.Hurried <> "" && l.ReadAt = "" && l.Session <> session)
                |> Seq.collect (fun (i, l) -> [ for path, hash in l.Files do if paths.Contains path then path, (hash, i, l) ])
                |> Seq.filter (fun (_, (_, _, l)) -> isHere l)
                |> Seq.distinctBy fst
                |> List.ofSeq
            // the files that were looked at later, with the same content; again only the lines that can name one are read
            let looked =
                if found.IsEmpty then Set.empty
                else
                    let first = found |> List.map (fun (_, (_, i, _)) -> i) |> List.min
                    let hashes = Buffers.SearchValues.Create(ReadOnlySpan<string> [| for _, (hash, _, _) in found -> $"\"hash\":\"{hash}\"" |], StringComparison.Ordinal)
                    set
                        [ for i, row in rows do
                              if i > first && row.AsSpan().ContainsAny hashes then
                                  match ofJson row with
                                  | Some l when hasLooked l ->
                                      let same = [ for path, (hash, at, _) in found do if at < i && List.contains (path, hash) l.Files then path ]
                                      if not same.IsEmpty && isHere l then yield! same
                                  | _ -> () ]
            found
            |> List.filter (fun (path, _) -> not (looked.Contains path))
            |> List.truncate 3
            |> List.map (fun (path, (_, _, l)) ->
                // a name that begins with a dash would be an option
                let command = match pasted (if path.StartsWith '-' then "./" + path else path) with Some word -> $"reins pace back {word}" | None -> "reins pace back, with its path"
                $"approved in haste before: {quoted path}, session {l.Session}, {l.At.Substring(0, 10)}; {command}")
    with _ -> []

/// The same for a list that is shown again and again: only once for a showing of the question.
let hurriedOnce (now: DateTime) (project: string) (session: string) (question: string) (content: string) (paths: string list) : string list =
    match readShowing (showingPath project session question) with
    | Some s when s.Content = content && s.SaidBack -> []
    | _ ->
        match hurriedBefore project session paths with
        | [] -> []
        | lines ->
            note now project session question content (fun s -> Some { s with SaidBack = true })
            lines

// ---------------------------------------------------------------------------
// `reins pace`
// ---------------------------------------------------------------------------

let usage = "usage: reins pace [on|off|delete|read <id>|back [--all] [<path>...|--commit <rev>]]"

let private speedText (speed: float) : string =
    let n = if speed >= 10.0 then Math.Round speed else Math.Round(speed, 1)
    if n = 1.0 then "1 line per second" else n.ToString("0.#", CultureInfo.InvariantCulture) + " lines per second"

let private place (l: Line) : string = $"{Path.GetFileName l.Workspace}, session {l.Session}, {l.Question}, {l.At}"

let private show (out: TextWriter) : unit =
    let lines = read ()
    let known = pattern lines
    if isOff () then out.WriteLine "The pace of your answers is off: nothing new is kept. On again: reins pace on"
    else out.WriteLine "The pace of your answers is on: reins notes how long you took for an answer and how large the change was. It stays on this computer. Off: reins pace off; all of it away: reins pace delete"
    let proven = lines |> List.filter (fun l -> l.Proven) |> List.length
    out.WriteLine $"""{plural lines.Length "answer"} kept, {proven} of them signed or read from the chat"""
    if not (isOff ()) then
        if proven < minAnswers || known.Length < minAlike then
            out.WriteLine $"nothing is marked before {minAnswers} answers and {minAlike} approvals of changes of these; {max 0 (minAnswers - proven)} and {max 0 (minAlike - known.Length)} to go"
        match (fst (basis lines)).Length with
        | n when n < baseSize -> out.WriteLine $"{n} of {baseSize} approvals are there that later ones are held against"
        | _ -> out.WriteLine $"later approvals are held against the first {baseSize} approvals of these, and against those of these you said you have read; to begin anew: reins pace delete"
    if not known.IsEmpty then out.WriteLine $"the pace of these: {speedText ((known |> List.map speedOf |> List.sort)[known.Length / 2])}"
    match lines |> List.filter (fun l -> l.Hurried <> "" && l.ReadAt = "") with
    | [] -> out.WriteLine "no approval looks hurried"
    | hurried ->
        out.WriteLine "These approvals look hurried. That is a sign and no proof: when you read the change elsewhere, or read it now, take the mark off."
        for l in hurried do
            out.WriteLine $"  {l.Id}  {l.Hurried}"
            out.WriteLine $"            {place l}"
            let by = if List.contains l.Asked askedValues then ", says the agent" else ""
            if l.Asked <> "" then out.WriteLine $"            the questions: {l.Asked}{by}"
            out.WriteLine $"            read: reins pace read {l.Id}"

/// Takes the mark of one approval off.
let private markRead (now: DateTime) (id: string) : Result<Line, string> =
    match rewrite (fun l -> if l.Id = id && l.Hurried <> "" && l.ReadAt = "" then Some { l with ReadAt = Runs.utcStamp now } else None) with
    | Ok(l :: _) -> Ok l
    | Ok [] -> Error $"no approval that looks hurried has the id {HandoffRules.oneLine id}; reins pace shows them"
    | Error e -> Error e

/// `step done --asked`: `said` is kept with the approvals at `question` that had brought questions. False: there are none.
let noteAsked (project: string) (session: string) (question: string) (said: string) : bool =
    let workspace = workspaceOf project
    match (try rewrite (fun l -> if l.Workspace = workspace && l.Session = session && l.Asked = notAsked && l.Question = question then Some { l with Asked = said } else None) with ex -> Error ex.Message) with
    | Ok(_ :: _) -> true
    | _ -> false

let runWith (out: TextWriter) (err: TextWriter) (now: DateTime) (args: string list) : int =
    let after (said: string) (result: Result<unit, string>) =
        match result with
        | Ok() ->
            out.WriteLine said
            0
        | Error e ->
            err.WriteLine $"pace: {e}"
            1
    match args with
    | [] ->
        show out
        0
    | [ "on" ] -> Registry.deleteUserState (offPath ()) |> after "on: your answers are kept from now on"
    | [ "off" ] -> Registry.writeUserState (offPath ()) "" |> after "off: nothing is kept from now on, and nothing is marked. What was kept is still there; take it away with: reins pace delete"
    | [ "delete" ] ->
        try
            locked 5000 (fun () ->
                let kept () = [ for f in Directory.GetFileSystemEntries(folder ()) do if not (List.contains (string (Path.GetFileName f)) [ ".lock"; "off" ]) then f ]
                for f in kept () do Registry.deleteUserStateTree f
                match kept () with
                | [] -> Ok()
                | left -> Error $"""not all of it could be taken away; still there: {String.Join(", ", left)}""")
            |> after "deleted: all that was kept of your answers, and the marks with it. The decision records of your projects stay"
        with ex -> after "" (Error ex.Message)
    | [ "read"; id ] ->
        match markRead now id with
        | Ok l ->
            let counts = if l.Proven then "" else "; it was neither signed nor given in the chat, so later approvals are not held against it"
            after $"the mark is off: {place l}{counts}" (Ok())
        | Error e -> after "" (Error e)
    | _ ->
        err.WriteLine usage
        2

/// `reins pace …`.
let run (args: string list) : int = runWith Console.Out Console.Error DateTime.UtcNow args
