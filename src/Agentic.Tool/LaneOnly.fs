module Agentic.Tool.LaneOnly

// Spec 025: no agent work outside a lane. Whether the rule is on in a workspace, which files need a lane, and the bypass that the
// human gives to one chat. `Hooks` asks here and knows whether a run is in progress; then the rules of 014 and 023 decide alone.

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

// ---------------------------------------------------------------------------
// The switch (FR-001)
// ---------------------------------------------------------------------------

/// One switch and one set of bypasses for a workspace and its session copies: an agent in a copy cannot change the one that counts.
let workspaceOf (root: string) : string = try Repos.workspaceOfCopy root |> Option.defaultValue root with _ -> root

/// Read from the manifest of the workspace, without git. One that cannot be read and names the key counts as on.
let isOn (root: string) : bool =
    let manifest = Repos.manifestPath (workspaceOf root)
    match Settings.readObject manifest with
    | Settings.JsonFile.Object o -> fst (Settings.laneOnlyOf o)
    | Settings.JsonFile.NotThere -> false
    | Settings.JsonFile.Unreadable _ -> (try File.ReadAllText(manifest).Contains "\"lane_only\"" with _ -> false)

let private set (workspace: string) (on: bool) : Result<unit, string> =
    let path = Repos.manifestPath workspace
    match Settings.tryParseObject path with
    | None -> Error(Repos.manifestFault workspace |> Option.defaultValue "pipeline.manifest.json not found (run `reins install` first)")
    | Some manifest ->
        try
            let write (orchestration: JsonObject) =
                orchestration["lane_only"] <- JsonValue.Create on
                PathSafety.withRoot workspace (fun () -> Settings.writeObject path manifest)
                Ok()
            match manifest["orchestration"] with
            | :? JsonObject as o -> write o
            | null ->
                let o = JsonObject()
                manifest["orchestration"] <- o
                write o
            | _ -> Error "orchestration in pipeline.manifest.json is not an object; correct it by hand first"
        with ex -> Error ex.Message

// ---------------------------------------------------------------------------
// Which files need a lane (FR-002)
// ---------------------------------------------------------------------------

type Place =
    { /// The workspace or the session copy that holds the file.
      Home: string
      /// The repository that is asked: `Home`, a listed repo, or a worktree of one. And the path in it.
      Repo: string
      Inside: string
      /// The path as it is named in the workspace.
      Rel: string }

/// Never blocked: tool state, specs and the pipeline's own files.
let exemptPrefixes = [ "_code_agent/"; "specs/"; ".agents/" ]

/// They switch the rule or the hooks off, so git ignoring them frees nothing.
let private switches = [ "pipeline.manifest.json"; ".claude/settings.json"; ".claude/settings.local.json" ]

let private real (path: string) : string = PathSafety.onDiskCase (Workspace.canonicalPath path)

/// Where a file (absolute) lies, by its real path; None outside the workspace, its copies and the listed repos. The deepest folder
/// wins: a worktree below `.claude/worktrees` is ignored by the repository around it, and its files are not.
let placeIn (root: string) : string -> Place option =
    let folders =
        lazy
            let homes = (try Repos.workspaceAndCopies root with _ -> [ root ]) |> List.distinct
            let repos = [ for home in homes do for r in (try Repos.listed home with _ -> []) do home, r.Path + "/", Repos.folderOf home r ]
            // the worktrees last: one that is the repo of a copy belongs to the copy, where the run may be
            [ for home in homes do real home, home, ""
              for home, prefix, folder in repos do real folder, home, prefix
              for home, prefix, folder in repos do for e in (try Repos.worktreeEntries folder with _ -> []) do real e.Folder, home, prefix ]
    fun file ->
        try
            let file = real file
            match folders.Value |> List.filter (fun (folder, _, _) -> PathSafety.isUnder folder file) with
            | [] -> None
            | holding ->
                let folder, home, prefix = holding |> List.maxBy (fun (folder, _, _) -> folder.Length)
                let inside = match Path.GetRelativePath(folder, file).Replace('\\', '/') with "." -> "" | rel -> rel
                Some { Home = home; Repo = folder; Inside = inside; Rel = prefix + inside }
        with _ -> None

let private gitMs = 1500

/// A change at this place needs a lane. `orFolder`: it may be the name of a folder that is not there yet, and a rule like `build/`
/// matches only what is a folder. Git is asked last; without an answer of git the file counts as one that it does not ignore.
let needsLane (orFolder: bool) (place: Place) : bool =
    let isOne (names: string list) = names |> List.exists (fun n -> n.Equals(place.Rel, StringComparison.OrdinalIgnoreCase))
    if exemptPrefixes |> List.exists (fun p -> (place.Rel + "/").StartsWith(p, StringComparison.OrdinalIgnoreCase)) then false
    elif place.Inside = "" || isOne switches then true
    else
        // `./`: a name may begin with a colon, which means something to git
        let asked = "./" + place.Inside
        let asked = asked :: (if orFolder && not (Path.Exists(Path.Combine(place.Repo, place.Inside))) then [ asked + "/reins-looks-here" ] else [])
        Repos.runGit place.Repo ("check-ignore" :: "--" :: asked) gitMs |> Result.isError

// ---------------------------------------------------------------------------
// The bypass (FR-007 to FR-010, FR-012)
// ---------------------------------------------------------------------------

let inChat = "chat"
let inTerminal = "terminal"

/// The paths kept for a chat; more are counted.
let filesCap = 200

type Bypass =
    { Begun: string
      Ended: string option
      /// `chat` or `terminal`.
      How: string
      /// It holds: given in a terminal, or `ChatOrigin` found that the human typed the message.
      Counts: bool
      PromptHash: string
      From: RunGuard.SentIn option
      Files: string list
      More: int }

type Record =
    { Chat: string
      /// None until the chat used it: a command in a terminal does not know the host.
      Host: string option
      /// The oldest first.
      Bypasses: Bypass list }

/// No name of a session begins with a dot.
let private folderOf (root: string) : string = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId (workspaceOf root), ".lane-only")

let private fileOf (root: string) (chat: string) : string option =
    if Attempts.isChatId chat then Some(Path.Combine(folderOf root, chat.ToLowerInvariant() + ".json")) else None

let private str (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
    | _ -> None

let private recordOf (o: JsonObject) : Record option =
    let bypass (b: JsonObject) =
        match str b "begun", str b "how" with
        | Some begun, Some how ->
            Some
                { Begun = begun
                  Ended = str b "ended"
                  How = how
                  Counts = (match b["counts"] with :? JsonValue as v -> v.GetValueKind() = JsonValueKind.True | _ -> false)
                  PromptHash = str b "prompt_hash" |> Option.defaultValue ""
                  From = RunGuard.sentInOf b
                  Files = (match b["files"] with :? JsonArray as a -> [ for f in a do match f with :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>() | _ -> () ] | _ -> [])
                  More = (match b["more"] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> n | _ -> 0) | _ -> 0) }
        | _ -> None
    match str o "chat", o["bypasses"] with
    | Some chat, (:? JsonArray as all) ->
        Some { Chat = chat; Host = str o "host"; Bypasses = all |> Seq.choose (fun b -> match b with :? JsonObject as b -> bypass b | _ -> None) |> Seq.toList }
    | _ -> None

let private toJson (r: Record) : string =
    let o = JsonObject()
    let put (o: JsonObject) (name: string) (value: string option) = value |> Option.iter (fun v -> o[name] <- JsonValue.Create v)
    o["version"] <- JsonValue.Create 1
    put o "chat" (Some r.Chat)
    put o "host" r.Host
    let all = JsonArray()
    for b in r.Bypasses do
        let x = JsonObject()
        put x "begun" (Some b.Begun)
        put x "ended" b.Ended
        put x "how" (Some b.How)
        x["counts"] <- JsonValue.Create b.Counts
        if b.PromptHash <> "" then put x "prompt_hash" (Some b.PromptHash)
        RunGuard.sentInTo x b.From
        let files = JsonArray()
        for f in b.Files do files.Add(JsonValue.Create f)
        x["files"] <- files
        x["more"] <- JsonValue.Create b.More
        all.Add x
    o["bypasses"] <- all
    o.ToJsonString PipelineHome.jsonOptions + "\n"

/// Error: it is there and cannot be read.
let private readFile (path: string) : Result<Record option, string> =
    let unreadable = Error $"the record of this chat cannot be read: {path}"
    try
        if not (File.Exists path) then Ok None
        else
            match JsonNode.Parse(Registry.readShared path) with
            | :? JsonObject as o -> (match recordOf o with Some r -> Ok(Some r) | None -> unreadable)
            | _ -> unreadable
    with _ -> unreadable

let private read (root: string) (chat: string option) : Record option =
    chat |> Option.bind (fileOf root) |> Option.bind (readFile >> Result.toOption) |> Option.flatten

let private openIn (r: Record) : Bypass option = r.Bypasses |> List.tryLast |> Option.filter (fun b -> b.Ended.IsNone)

/// Under a lock: subagents of one chat change files at the same time. `f` gives what to write, None for nothing.
let private change (root: string) (chat: string) (f: Record -> Record option * 'a) : Result<'a, string> =
    match fileOf root chat with
    | None -> Error $"'{chat}' is no id of a chat of Claude Code or Copilot"
    | Some path ->
        Registry.withUserStateLock (Path.ChangeExtension(path, ".lock")) 1_000 (fun () ->
            readFile path
            |> Result.bind (fun before ->
                match f (before |> Option.defaultValue { Chat = chat.ToLowerInvariant(); Host = None; Bypasses = [] }) with
                | None, v -> Ok v
                | Some after, v -> Registry.writeUserState path (toJson after) |> Result.map (fun () -> v)))
        |> Result.bind (Option.defaultValue (Error "another process holds the record of this chat; try again"))

let private replaceLast (r: Record) (last: Bypass list) : Record = { r with Bypasses = List.take (r.Bypasses.Length - 1) r.Bypasses @ last }

/// Ok true: it is new; false: the chat was free already. A message that did not count yet makes room for the new one.
let private begin' (root: string) (chat: string) (host: string option) (b: Bypass) : Result<bool, string> =
    change root chat (fun r ->
        let r = { r with Host = host |> Option.orElse r.Host }
        match openIn r with
        | Some o when o.Counts -> None, false
        | Some _ -> Some(replaceLast r [ b ]), true
        | None -> Some { r with Bypasses = r.Bypasses @ [ b ] }, true)

let private bypassAt (now: DateTime) (how: string) (counts: bool) (hash: string) (from: RunGuard.SentIn option) : Bypass =
    { Begun = Runs.utcStamp now; Ended = None; How = how; Counts = counts; PromptHash = hash; From = from; Files = []; More = 0 }

/// The human typed `reins off` as far as the hook can tell. It holds once `standing` found who sent it.
let beginInChat (root: string) (chat: string) (prompt: string) (from: RunGuard.SentIn option) (now: DateTime) : Result<bool, string> =
    begin' root chat (Some Attempts.claude) (bypassAt now inChat false (RunGuard.promptHash prompt) from)

let beginInTerminal (root: string) (chat: string) (now: DateTime) : Result<bool, string> = begin' root chat None (bypassAt now inTerminal true "" None)

/// Ok false: there was none. One that never counted let nothing through and leaves no trace.
let finish (root: string) (chat: string) (now: DateTime) : Result<bool, string> =
    change root chat (fun r ->
        match openIn r with
        | None -> None, false
        | Some b -> Some(replaceLast r (if b.Counts then [ { b with Ended = Some(Runs.utcStamp now) } ] else [])), true)

/// The chat has a bypass that holds. Reads one file.
let isFree (root: string) (chat: string option) : bool = read root chat |> Option.bind openIn |> Option.exists (fun b -> b.Counts)

/// `isFree`, and who sent a `reins off` that was not used yet is looked up now (FR-008). Error: why it does not count, None without one.
let standing (waitMs: int) (root: string) (chat: string option) : Result<unit, string option> =
    match chat, read root chat |> Option.bind openIn with
    | Some _, Some b when b.Counts -> Ok()
    | Some chat, Some b ->
        let settle (last: Bypass list) = change root chat (fun r -> (if openIn r = Some b then Some(replaceLast r last) else None), ()) |> ignore
        match ChatOrigin.look waitMs (Some chat) b.PromptHash b.From with
        | ChatOrigin.Human ->
            settle [ { b with Counts = true } ]
            Ok()
        | ChatOrigin.Other who ->
            settle []
            Error(Some $"{who} sent it, not the human")
        | ChatOrigin.NotKnown why
        | ChatOrigin.NoFile why -> Error(Some $"who sent it is not known ({why})")
    | _ -> Error None

/// FR-012: files that a chat with a bypass changed. Beyond the cap a file that is changed twice counts twice.
let noteFiles (root: string) (chat: string) (host: string) (files: string list) : unit =
    if not files.IsEmpty then
        change root chat (fun r ->
            match openIn r with
            | Some b when b.Counts ->
                let kept = r.Bypasses |> List.sumBy (fun b -> b.Files.Length)
                let fresh = files |> List.distinct |> List.filter (fun f -> not (List.contains f b.Files))
                let added = fresh |> List.truncate (max 0 (filesCap - kept))
                Some { replaceLast r [ { b with Files = b.Files @ added; More = b.More + fresh.Length - added.Length } ] with Host = Some host }, ()
            | _ -> None, ())
        |> ignore

/// The bypasses of a workspace that held, the newest first.
let bypasses (root: string) : (Record * Bypass) list =
    [ for f in (try Directory.GetFiles(folderOf root, "*.json") with _ -> [||]) do
          match readFile f with
          | Ok(Some r) -> for b in List.rev r.Bypasses do if b.Counts then r, b // of one second, the later first
          | _ -> () ]
    |> List.sortByDescending (fun (_, b) -> b.Begun)

// ---------------------------------------------------------------------------
// What is said (FR-004, FR-005)
// ---------------------------------------------------------------------------

let private commandFor (verb: string) (root: string) (chat: string) : string = $"reins lane-only {verb} --chat {chat} --target {PipelineHome.quote (workspaceOf root)}"

/// How the human frees a chat. `byWord`: its messages can prove who typed them.
let howToFree (root: string) (byWord: bool) (chat: string option) : string =
    let command = match chat |> Option.filter Attempts.isChatId with Some c -> commandFor "bypass" root c | None -> "reins lane-only bypass --chat ID"
    (if byWord then "types `reins off` as a whole message, or runs" else "runs") + $" in a terminal: {command}"

/// `what`: like "edit of a.fs blocked". `notCounted`: why the `reins off` of this chat does not count.
let blockMessage (root: string) (byWord: bool) (chat: string option) (notCounted: string option) (what: string) : string =
    let first =
        match notCounted with
        | Some why -> $" The `reins off` in this chat does not count: {why}."
        | None -> ""
    $"reins: {what}: in this workspace every change of an agent goes through a lane, and no run is in progress.{first} A small change: open a session with the lane micro yourself, by .agents/agents/coordinator.md. "
    + "A larger one: propose a lane to the human. A subagent stops and says this to the chat that started it. "
    + $"Only the human can free this chat, never you: the human {howToFree root (byWord && notCounted.IsNone) chat}"

let ruleLine =
    "reins: in this workspace every change of an agent goes through a lane; without a run in progress edits are blocked. A small change: open a session with the lane micro yourself, by .agents/agents/coordinator.md; for a larger one propose a lane to the human first."

let freeLine = "reins: the human freed this chat from the rule that every change goes through a lane, until they end it."

let private offRx = Regex(@"\breins['""]*\s+['""]*off\b", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

/// FR-011: a text that would come into a chat holds the words of the human.
let holdsOff (text: string) : bool = offRx.IsMatch text

// ---------------------------------------------------------------------------
// CLI: reins lane-only
// ---------------------------------------------------------------------------

let private usage = "usage: reins lane-only show | on | off | bypass --chat ID | end --chat ID [--target DIR]"

let runCli (cwd: string) (now: DateTime) (out: TextWriter) (err: TextWriter) (args: string list) : int =
    let fail (why: string) =
        err.WriteLine $"ERROR {why}"
        1
    let rec options (found: Map<string, string>) (rest: string list) =
        match rest with
        | [] -> Ok found
        | ("--chat" | "--target" as k) :: v :: t when not (v.StartsWith '-') -> options (found.Add(k, v)) t
        | other :: _ -> Error $"{other} is not understood ({usage})"
    match args with
    | (("show" | "on" | "off" | "bypass" | "end") as verb) :: rest ->
        match options Map.empty rest with
        | Error e -> fail e
        | Ok found ->
        let workspace = found.TryFind "--target" |> Option.map PipelineHome.normalizePath |> Option.defaultValue cwd |> workspaceOf
        let told (result: Result<string, string>) =
            match result with
            | Ok line ->
                out.WriteLine line
                0
            | Error e -> fail e
        if not (File.Exists(Repos.manifestPath workspace)) then fail $"there is no pipeline.manifest.json in {workspace}; run this in the workspace, or pass --target DIR"
        else
        match verb, found.TryFind "--chat" with
        | ("show" | "on" | "off"), Some _ -> fail $"lane-only {verb} takes no --chat ({usage})"
        | ("bypass" | "end"), None -> fail $"lane-only {verb} needs --chat ID ({usage})"
        | "show", _ ->
            out.WriteLine(if isOn workspace then "lane-only: on (every change of an agent goes through a lane)" else "lane-only: off")
            for r, b in bypasses workspace do
                let until = match b.Ended with Some at -> $"ended {at}" | None -> "open"
                out.WriteLine $"""  chat {r.Chat} ({defaultArg r.Host "host not known yet"}): begun {b.Begun} in the {b.How}, {until}, {b.Files.Length + b.More} file(s)"""
            0
        | "on", _ -> set workspace true |> Result.map (fun () -> "OK lane-only is on: orchestration.lane_only is true in pipeline.manifest.json") |> told
        | "off", _ -> set workspace false |> Result.map (fun () -> "OK lane-only is off: orchestration.lane_only is false in pipeline.manifest.json") |> told
        | "bypass", Some _ when not (isOn workspace) -> fail "lane-only is off in this workspace, so there is nothing to free a chat from"
        | "bypass", Some chat ->
            beginInTerminal workspace chat now
            |> Result.map (fun isNew -> if isNew then $"OK chat {chat} may change files without a lane, until: " + commandFor "end" workspace chat else $"OK chat {chat} was free already")
            |> told
        | _, Some chat ->
            finish workspace chat now
            |> Result.map (fun ended -> if ended then $"OK the bypass of chat {chat} is over" else $"OK chat {chat} had no open bypass")
            |> told
        | _ -> fail usage
    | [] -> fail $"missing subcommand ({usage})"
    | sub :: _ -> fail $"unknown lane-only subcommand: {sub} ({usage})"
