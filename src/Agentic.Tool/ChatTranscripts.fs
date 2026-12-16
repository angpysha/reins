/// Read-only adapters for the chat transcripts of coding hosts (spec 016, FR-022..FR-025).
/// An adapter finds the transcripts of one project and returns normalized turns. It only reads:
/// files are opened with FileAccess.Read and nothing under a host directory is written, moved or deleted.
/// Host formats are not a public contract: a record that is not understood is skipped and counted (FR-025).
module Agentic.Tool.ChatTranscripts

open System
open System.IO
open System.Text
open System.Text.Json

type Role =
    | Human
    | Agent

type Turn =
    { Role: Role
      Text: string
      Time: DateTimeOffset option
      /// The host's own chat session id.
      SessionId: string
      Host: string }

/// What one transcript file gave.
type Transcript =
    { Host: string
      SessionId: string
      /// File name only (no directories), for the listing.
      Source: string
      Turns: Turn list
      /// Records that were read but not understood.
      Skipped: int
      /// A non-empty transcript of which no record was understood (FR-025).
      FormatMismatch: bool }

type HostResult =
    { Host: string
      Transcripts: Transcript list
      /// Transcripts that could not be tied to the project (FR-024); skipped, not read further.
      OtherProjects: int }

/// One contract for every host: find the transcripts of a project root.
type Adapter =
    { Host: string
      Find: string -> HostResult }

// ---------------------------------------------------------------- shared helpers

let private trimEnd (p: string) = p.TrimEnd('/', '\\')

let private norm (p: string) =
    (try Path.GetFullPath p with _ -> p) |> trimEnd

/// `path` is the project root or inside it.
let isInside (root: string) (path: string) =
    let r = norm root
    let p = norm path
    if r = "" || p = "" then false
    else
        let cmp = if OperatingSystem.IsLinux() then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase
        p.Equals(r, cmp) || p.StartsWith(r + string Path.DirectorySeparatorChar, cmp) || p.StartsWith(r + "/", cmp)

/// A linked git worktree of the project elsewhere on disk: its `.git` file names `<root>/.git/worktrees/<n>`.
let private isWorktreeOf (root: string) (path: string) =
    try
        let g = Path.Combine(path, ".git")
        if File.Exists g then
            let line = File.ReadLines g |> Seq.tryHead |> Option.defaultValue ""
            line.StartsWith "gitdir:" && isInside (Path.Combine(root, ".git")) (line.Substring(7).Trim())
        else false
    with _ -> false

let belongsTo (root: string) (path: string) =
    isInside root path || isWorktreeOf root path

/// Lines of a file, read-only; an unreadable file gives no lines.
let private readLines (path: string) : string list =
    try
        // StreamReader(path) opens the file for reading only.
        use sr = new StreamReader(path, Encoding.UTF8)
        [ let mutable line = sr.ReadLine()
          while not (isNull line) do
              if line.Trim() <> "" then yield line
              line <- sr.ReadLine() ]
    with _ -> []

let private parse (text: string) : JsonElement option =
    try
        use d = JsonDocument.Parse text
        Some(d.RootElement.Clone())
    with _ -> None

let private prop (name: string) (e: JsonElement) =
    if e.ValueKind = JsonValueKind.Object then
        match e.TryGetProperty name with
        | true, v -> Some v
        | _ -> None
    else None

let private str (name: string) (e: JsonElement) =
    match prop name e with
    | Some v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
    | _ -> None

let private isTrue (name: string) (e: JsonElement) =
    match prop name e with
    | Some v -> v.ValueKind = JsonValueKind.True
    | None -> false

let private isoTime (s: string option) =
    match s with
    | Some t ->
        match DateTimeOffset.TryParse(t, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.AssumeUniversal) with
        | true, v -> Some v
        | _ -> None
    | None -> None

let private msTime (e: JsonElement option) =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Number ->
        match v.TryGetInt64() with
        | true, ms -> (try Some(DateTimeOffset.FromUnixTimeMilliseconds ms) with _ -> None)
        | _ -> None
    | _ -> None

let private mismatch host sid src skipped =
    { Host = host; SessionId = sid; Source = src; Turns = []; Skipped = skipped; FormatMismatch = true }

// ---------------------------------------------------------------- claude

let claudeHost = "claude"

/// Text of a Claude message content: a string, or an array of blocks of which `type: text` count.
let private claudeText (content: JsonElement) =
    match content.ValueKind with
    | JsonValueKind.String -> content.GetString()
    | JsonValueKind.Array ->
        [ for b in content.EnumerateArray() do
              if str "type" b = Some "text" then
                  match str "text" b with
                  | Some t -> yield t
                  | None -> () ]
        |> String.concat "\n"
    | _ -> ""

type private ClaudeScan =
    { Cwds: string list
      Turns: Turn list
      Skipped: int
      Understood: int }

let private scanClaude (file: string) (sid: string) =
    let mutable cwds = []
    let mutable turns = []
    let mutable skipped = 0
    let mutable understood = 0
    for line in readLines file do
        match parse line with
        | Some r when r.ValueKind = JsonValueKind.Object ->
            let note = function Some (c: string) -> cwds <- c :: cwds | None -> ()
            match str "type" r with
            | Some ("user" | "assistant" as kind) ->
                if isTrue "isSidechain" r then
                    skipped <- skipped + 1
                else
                    understood <- understood + 1
                    note (str "cwd" r)
                    let role = if kind = "user" then Human else Agent
                    match prop "message" r |> Option.bind (prop "content") with
                    | Some c ->
                        let text = (claudeText c).Trim()
                        if text <> "" then
                            turns <-
                                { Role = role; Text = text; Time = isoTime (str "timestamp" r)
                                  SessionId = defaultArg (str "sessionId" r) sid; Host = claudeHost }
                                :: turns
                    | None -> skipped <- skipped + 1
            | Some "relocated" ->
                note (str "relocatedCwd" r)
                skipped <- skipped + 1
            | _ -> skipped <- skipped + 1
        | _ -> skipped <- skipped + 1
    { Cwds = cwds; Turns = List.rev turns; Skipped = skipped; Understood = understood }

/// `projectsRoot` is `~/.claude/projects`.
let claudeAdapter (projectsRoot: string) : Adapter =
    { Host = claudeHost
      Find =
        fun root ->
            let files =
                if Directory.Exists projectsRoot then
                    Directory.EnumerateDirectories projectsRoot
                    |> Seq.sort
                    |> Seq.collect (fun d -> Directory.EnumerateFiles(d, "*.jsonl") |> Seq.sort)
                    |> Seq.toList
                else []
            let mutable other = 0
            let found =
                [ for f in files do
                      let sid = Path.GetFileNameWithoutExtension f
                      let s = scanClaude f sid
                      if s.Understood = 0 && s.Cwds.IsEmpty && (FileInfo f).Length > 0L && s.Skipped > 0 then
                          // Nothing understood: it cannot be tied to a project, and it is not a known shape.
                          yield mismatch claudeHost sid (Path.GetFileName f) s.Skipped
                      elif s.Cwds |> List.exists (belongsTo root) then
                          yield
                              { Host = claudeHost; SessionId = sid; Source = Path.GetFileName f
                                Turns = s.Turns; Skipped = s.Skipped; FormatMismatch = false }
                      else other <- other + 1 ]
            { Host = claudeHost; Transcripts = found; OtherProjects = other } }

// ---------------------------------------------------------------- copilot

let copilotHost = "copilot"

/// `key: value` from a simple YAML file; no YAML library (only two keys are needed).
let private yamlKey (key: string) (lines: string list) =
    lines
    |> List.tryPick (fun l ->
        if l.StartsWith(key + ":") then
            let v = l.Substring(key.Length + 1).Trim().Trim('"', '\'')
            if v = "" then None else Some v
        else None)

let private cliKnownPrefixes =
    [ "session."; "tool."; "hook."; "assistant.turn"; "system."; "instruction."; "subagent."; "skill."; "permission." ]

let private scanCopilotCli (file: string) (sid: string) =
    let mutable turns = []
    let mutable skipped = 0
    let mutable understood = 0
    let mutable chat = sid
    for line in readLines file do
        match parse line with
        | Some r when r.ValueKind = JsonValueKind.Object ->
            match str "type" r with
            | Some t ->
                let data = prop "data" r
                let time = isoTime (str "timestamp" r)
                let add role (text: string) =
                    if text.Trim() <> "" then
                        turns <- { Role = role; Text = text.Trim(); Time = time; SessionId = chat; Host = copilotHost } :: turns
                match t with
                | "user.message" | "assistant.message" ->
                    understood <- understood + 1
                    // Observed: data.content is the text of the turn; an assistant message may only carry tool requests.
                    match data |> Option.bind (str "content") with
                    | Some text -> add (if t = "user.message" then Human else Agent) text
                    | None -> if data.IsNone then skipped <- skipped + 1
                | "session.start" ->
                    understood <- understood + 1
                    match data |> Option.bind (str "sessionId") with
                    | Some s -> chat <- s
                    | None -> ()
                | _ when cliKnownPrefixes |> List.exists t.StartsWith -> understood <- understood + 1
                | _ -> skipped <- skipped + 1
            | None -> skipped <- skipped + 1
        | _ -> skipped <- skipped + 1
    List.rev turns, skipped, understood

/// One VS Code request: the human text (None = no message), the response parts joined, the time.
type private VsReq = { Msg: string option; Resp: string; Time: DateTimeOffset option }

let private vsReqOf (r: JsonElement) (extraParts: JsonElement list) =
    let resp =
        [ match prop "response" r with
          | Some a when a.ValueKind = JsonValueKind.Array -> yield! a.EnumerateArray() |> Seq.toList
          | _ -> ()
          yield! extraParts ]
    let text =
        [ for p in resp do
              let kind = str "kind" p
              if kind.IsNone || kind = Some "markdownContent" then
                  match str "value" p with
                  | Some v -> yield v
                  | None ->
                      match prop "content" p |> Option.bind (str "value") with
                      | Some v -> yield v
                      | None -> () ]
        |> String.concat ""
    { Msg = prop "message" r |> Option.bind (str "text"); Resp = text; Time = msTime (prop "timestamp" r) }

/// Requests of a VS Code chat session. `.json`: one document. `.jsonl`: a first record `{kind:0, v:<session>}`
/// then patches; appended requests (`k:["requests"]`) and appended response parts (`k:["requests",i,"response"]`)
/// are applied, the other patches are not needed for the text and are ignored.
let private vscodeRequests (file: string) : VsReq list * int * bool =
    if file.EndsWith ".json" then
        let text = try File.ReadAllText file with _ -> ""
        match parse text with
        | Some d when (prop "requests" d |> Option.map (fun r -> r.ValueKind = JsonValueKind.Array)) = Some true ->
            (prop "requests" d).Value.EnumerateArray() |> Seq.map (fun r -> vsReqOf r []) |> Seq.toList, 0, true
        | Some _ -> [], 1, false
        | None -> [], (if text.Trim() = "" then 0 else 1), false
    else
        let reqs = Collections.Generic.List<JsonElement>()
        let extra = Collections.Generic.Dictionary<int, Collections.Generic.List<JsonElement>>()
        let mutable skipped = 0
        let mutable ok = false
        for line in readLines file do
            match parse line with
            | Some r when r.ValueKind = JsonValueKind.Object ->
                match prop "kind" r, prop "v" r with
                | Some k, Some v when k.ValueKind = JsonValueKind.Number ->
                    match k.GetInt32(), prop "k" r with
                    | 0, _ ->
                        match prop "requests" v with
                        | Some a when a.ValueKind = JsonValueKind.Array ->
                            ok <- true
                            for x in a.EnumerateArray() do reqs.Add x
                        | _ -> skipped <- skipped + 1
                    | 2, Some path when path.ValueKind = JsonValueKind.Array && v.ValueKind = JsonValueKind.Array ->
                        match path.EnumerateArray() |> Seq.toList with
                        | [ s ] when s.ValueKind = JsonValueKind.String && s.GetString() = "requests" ->
                            ok <- true
                            for x in v.EnumerateArray() do reqs.Add x
                        | [ s; i; t ] when s.ValueKind = JsonValueKind.String && s.GetString() = "requests"
                                           && i.ValueKind = JsonValueKind.Number && t.ValueKind = JsonValueKind.String
                                           && t.GetString() = "response" ->
                            let idx = i.GetInt32()
                            if not (extra.ContainsKey idx) then extra[idx] <- Collections.Generic.List()
                            for x in v.EnumerateArray() do extra[idx].Add x
                        | _ -> ()
                    | _ -> ()
                | _ -> skipped <- skipped + 1
            | _ -> skipped <- skipped + 1
        [ for i in 0 .. reqs.Count - 1 -> vsReqOf reqs[i] (if extra.ContainsKey i then Seq.toList extra[i] else []) ], skipped, ok

let private scanVscode (file: string) (sid: string) =
    let reqs, skipped0, ok = vscodeRequests file
    let mutable skipped = skipped0
    let turns =
        [ for r in reqs do
              match r.Msg with
              | Some t ->
                  if t.Trim() <> "" then
                      yield { Role = Human; Text = t.Trim(); Time = r.Time; SessionId = sid; Host = copilotHost }
                  if r.Resp.Trim() <> "" then
                      yield { Role = Agent; Text = r.Resp.Trim(); Time = r.Time; SessionId = sid; Host = copilotHost }
              | None -> skipped <- skipped + 1 ]
    turns, skipped, ok

let private folderFromUri (uri: string) =
    try
        let u = Uri uri
        if u.IsFile then Some u.LocalPath else None
    with _ -> None

/// `cliRoot` is `~/.copilot/session-state`; `vscodeUserDir` is the VS Code `User` directory.
let copilotAdapter (cliRoot: string) (vscodeUserDir: string) : Adapter =
    { Host = copilotHost
      Find =
        fun root ->
            let mutable other = 0
            let cli =
                [ if Directory.Exists cliRoot then
                      for d in Directory.EnumerateDirectories cliRoot |> Seq.sort do
                          let events = Path.Combine(d, "events.jsonl")
                          if File.Exists events then
                              let sid = Path.GetFileName d
                              let yaml = readLines (Path.Combine(d, "workspace.yaml"))
                              let paths = [ yamlKey "cwd" yaml; yamlKey "git_root" yaml ] |> List.choose id
                              if paths |> List.exists (belongsTo root) then
                                  let turns, skipped, understood = scanCopilotCli events sid
                                  if understood = 0 && skipped > 0 then
                                      yield mismatch copilotHost sid "events.jsonl" skipped
                                  else
                                      let sid2 = match turns with t :: _ -> t.SessionId | [] -> sid
                                      yield { Host = copilotHost; SessionId = sid2; Source = "events.jsonl"; Turns = turns; Skipped = skipped; FormatMismatch = false }
                              else other <- other + 1 ]
            let storage = Path.Combine(vscodeUserDir, "workspaceStorage")
            let vs =
                [ if Directory.Exists storage then
                      for ws in Directory.EnumerateDirectories storage |> Seq.sort do
                          let chats = Path.Combine(ws, "chatSessions")
                          if Directory.Exists chats then
                              let folder =
                                  readLines (Path.Combine(ws, "workspace.json")) |> String.concat "\n"
                                  |> parse |> Option.bind (str "folder") |> Option.bind folderFromUri
                              let files =
                                  Directory.EnumerateFiles chats
                                  |> Seq.filter (fun f -> f.EndsWith ".json" || f.EndsWith ".jsonl")
                                  |> Seq.sort |> Seq.toList
                              if folder |> Option.exists (belongsTo root) then
                                  for f in files do
                                      let sid = Path.GetFileNameWithoutExtension f
                                      let turns, skipped, ok = scanVscode f sid
                                      let nonEmpty = (FileInfo f).Length > 0L
                                      if not ok && nonEmpty then yield mismatch copilotHost sid (Path.GetFileName f) skipped
                                      else yield { Host = copilotHost; SessionId = sid; Source = Path.GetFileName f; Turns = turns; Skipped = skipped; FormatMismatch = false }
                              else other <- other + files.Length ]
            { Host = copilotHost; Transcripts = cli @ vs; OtherProjects = other } }

// ---------------------------------------------------------------- defaults

let private home () = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

let vscodeUserDirDefault () =
    if OperatingSystem.IsMacOS() then Path.Combine(home (), "Library", "Application Support", "Code", "User")
    elif OperatingSystem.IsWindows() then
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.ApplicationData, "Code", "User")
    else Path.Combine(home (), ".config", "Code", "User")

let defaultAdapters () =
    [ claudeAdapter (Path.Combine(home (), ".claude", "projects"))
      copilotAdapter (Path.Combine(home (), ".copilot", "session-state")) (vscodeUserDirDefault ()) ]

// ---------------------------------------------------------------- memory import --dry-run

let private count role (t: Transcript) = t.Turns |> List.filter (fun x -> x.Role = role) |> List.length

/// Runs `memory import` with the given adapters; `target` is the project root.
/// Returns the exit code. Prints counts and transcript ids only, never chat text.
let runWith (adapters: Adapter list) (defaultTarget: string) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let rec parseArgs (xs: string list) dry host target =
        match xs with
        | [] -> Ok(dry, host, target)
        | "--dry-run" :: t -> parseArgs t true host target
        | "--host" :: v :: t -> parseArgs t dry (Some v) target
        | "--target" :: v :: t -> parseArgs t dry host (Some v)
        | [ ("--host" | "--target") as f ] -> Error $"missing value for {f}"
        | x :: _ -> Error $"unknown option for memory import: {x}"
    match parseArgs args false None None with
    | Error m ->
        err.WriteLine $"ERROR {m}"
        1
    | Ok(dry, host, target) ->
        let known = adapters |> List.map (fun a -> a.Host)
        match host with
        | Some h when not (List.contains h known) ->
            let names = String.concat ", " known
            err.WriteLine $"ERROR unknown --host '{h}' (use: {names})"
            1
        | _ when not dry ->
            err.WriteLine "ERROR memory import: not implemented yet: only --dry-run is available"
            1
        | _ ->
            let root = target |> Option.defaultValue defaultTarget |> Path.GetFullPath
            let selected = adapters |> List.filter (fun a -> host.IsNone || host = Some a.Host)
            out.WriteLine $"memory import --dry-run (read-only, no model called) for {root}"
            let mutable total = 0
            let mutable human = 0
            let mutable agent = 0
            let mutable skipped = 0
            let mutable mismatches = 0
            for a in selected do
                let r = a.Find root
                out.WriteLine ""
                out.WriteLine $"[{a.Host}] {r.Transcripts.Length} transcript(s) of this project, {r.OtherProjects} of other projects ignored"
                for t in r.Transcripts do
                    total <- total + 1
                    skipped <- skipped + t.Skipped
                    if t.FormatMismatch then
                        mismatches <- mismatches + 1
                        out.WriteLine $"  {t.SessionId}  FORMAT MISMATCH: no record understood ({t.Skipped} skipped) - the host format may have changed"
                    else
                        let h, g = count Human t, count Agent t
                        human <- human + h
                        agent <- agent + g
                        out.WriteLine $"  {t.SessionId}  human {h}, agent {g}, skipped {t.Skipped}"
            out.WriteLine ""
            out.WriteLine $"total: {total} transcript(s), {human} human turn(s), {agent} agent turn(s), {skipped} skipped record(s), {mismatches} format mismatch(es)"
            0
