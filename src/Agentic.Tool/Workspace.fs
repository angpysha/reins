module Agentic.Tool.Workspace

// Wrong-workspace guard (spec 014 FR-097–FR-101, T054).
//
// The workspace card (repository name, root, remote, id, packs, open sessions with their ticket ids) and
// the mechanical mismatch check over a human message are pure functions over data. The check is kept
// conservative, because false alarms teach people to ignore it. It flags only:
//   (a) an absolute path outside this repo root that lies inside another git repository,
//   (b) a ticket id in the tracker's id format that belongs to no open session and is not in the tracker
//       data available locally (beads `.beads/*.jsonl`; with no local data nothing is flagged),
//   (c) a session id in this tool's format (`yyyymmdd-slug`) with no `_code_agent/<id>/` here,
//   (d) an explicit repository: a git-host URL or `git@host:owner/name` naming another repo, or a bare
//       `owner/name` whose owner is this repo's remote owner and whose name differs.
// A relative path that does not exist is never a hit (people name files they are about to create).
// A topic that does not fit has no mechanical signal; FR-101 leaves that to the model (kernel rule).
//
// IO below the pure part: git remote, the pending notice `.agents/workspace.notice.json` (FR-099), the
// confirmed tokens `.agents/workspace.confirmed.json` (a confirmed token does not alarm again), and the
// `workspace_confirmed` event appended to every open session's events.jsonl.

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

// ---------------------------------------------------------------------------
// Pure: id, slug, card
// ---------------------------------------------------------------------------

/// Paths compare case-insensitively on Windows and macOS (their default file systems), else ordinal.
let caseInsensitiveFs () =
    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)

let normalizeRoot (caseInsensitive: bool) (root: string) : string =
    let r = root.Replace('\\', '/').TrimEnd('/')
    let r = if r = "" then "/" else r
    if caseInsensitive then r.ToLowerInvariant() else r

/// Stable id of a workspace: sha256 of the normalised repo root and the remote URL, first 16 hex chars.
let workspaceId (caseInsensitive: bool) (root: string) (remoteUrl: string option) : string =
    let text = normalizeRoot caseInsensitive root + "\n" + (defaultArg remoteUrl "").Trim()
    use sha = SHA256.Create()
    Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant().Substring(0, 16)

/// `owner/name` of a git remote URL (https, ssh `git@host:owner/name.git`, Azure `org/project/_git/name`).
let repoSlug (remoteUrl: string) : string option =
    let u = remoteUrl.Trim()
    let path =
        let m = Regex.Match(u, @"^[\w.-]+@[\w.-]+:(?<p>.+)$")
        if m.Success then Some m.Groups["p"].Value
        else
            match Uri.TryCreate(u, UriKind.Absolute) with
            | true, uri ->
                match uri with
                | null -> None
                | u when u.Scheme <> "file" -> Some(u.AbsolutePath)
                | _ -> None
            | _ -> None
    path
    |> Option.bind (fun p ->
        let parts =
            p.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun s -> s <> "_git")
            |> Array.map (fun s -> if s.EndsWith(".git", StringComparison.OrdinalIgnoreCase) then s.Substring(0, s.Length - 4) else s)
        if parts.Length >= 2 then Some(parts[parts.Length - 2] + "/" + parts[parts.Length - 1]) else None)

type SessionInfo = { Id: string; Tickets: string list }

type Card =
    { Name: string
      Root: string
      Remote: string option
      Id: string
      Packs: string list
      Sessions: SessionInfo list }

/// Size cap of the card (FR-097 "fixed size cap").
let cardCapChars = 600

/// The compact card text, at most `cardCapChars` (sessions are cut first, with a "+n more" note).
let renderCard (c: Card) : string =
    let packs = if c.Packs.IsEmpty then "none" else String.Join(", ", c.Packs)
    let head =
        [ $"workspace: {c.Name} (id {c.Id})"
          $"root: {c.Root}"
          $"""repo: {defaultArg c.Remote "(no remote)"}"""
          $"packs: {packs}" ]
    // E2: ticket ids come from run records (handoff task ids): never a raw line break in the hook output.
    let session (s: SessionInfo) =
        let text = if s.Tickets.IsEmpty then s.Id else s.Id + " [" + String.Join(", ", s.Tickets) + "]"
        HandoffRules.oneLine text
    let fixedText = String.Join("\n", head) + "\nsessions: "
    let rec fit (shown: SessionInfo list) =
        let more = c.Sessions.Length - shown.Length
        let body = if c.Sessions.IsEmpty then "none" else String.Join("; ", shown |> List.map session)
        let body = if more > 0 then body + $" (+{more} more)" else body
        let text = fixedText + body
        if text.Length <= cardCapChars || shown.IsEmpty then text else fit (List.take (shown.Length - 1) shown)
    let text = fit c.Sessions
    if text.Length <= cardCapChars then text else text.Substring(0, cardCapChars - 1) + "…"

// ---------------------------------------------------------------------------
// Pure: mismatch check
// ---------------------------------------------------------------------------

type Facts =
    { Root: string
      RepoName: string
      /// `owner/name` of this repo's remote, when it has one.
      RepoSlug: string option
      /// Ids of open sessions and every ticket id they name.
      SessionTickets: string list
      /// Tracker id prefix (beads: manifest `tracker.prefix`); None when the tracker format is not known.
      TicketPrefix: string option
      /// Some found/not-found from local tracker data; None when there is no local data.
      TrackerHas: string -> bool option
      SessionExists: string -> bool
      /// The git repository root that contains an absolute path (None: not in a repo or not on disk).
      RepoRootOf: string -> string option
      Home: string option
      /// Canonical form of a path (symlinks resolved; identity in tests).
      Canon: string -> string
      CaseInsensitive: bool
      /// Tokens a human already confirmed (lower case).
      Confirmed: Set<string> }

type Hit = { Kind: string; Token: string; Why: string }

let private gitHosts = [ "github.com"; "gitlab.com"; "bitbucket.org"; "dev.azure.com"; "ssh.dev.azure.com" ]

let private trimToken (s: string) = s.TrimEnd('.', ',', ';', ':', ')', ']', '}', '!', '?', '\'', '"', '`')

let private under (ci: bool) (root: string) (path: string) =
    let r = normalizeRoot ci root
    let p = normalizeRoot ci path
    p = r || p.StartsWith(r + "/", StringComparison.Ordinal)

let private absPathRx = Regex(@"(?<![\w.:/~\\-])(?:~/|/|[A-Za-z]:\\)[^\s'""`<>|,;()\[\]{}]+", RegexOptions.Compiled)
let private sessionRx = Regex(@"(?<![\w-])(20\d{6}-[a-z0-9][a-z0-9-]*[a-z0-9])(?![\w-])", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)
let private urlRx = Regex(@"https?://(?<host>[\w.-]+)/(?<path>[^\s'""`<>)]+)", RegexOptions.Compiled ||| RegexOptions.IgnoreCase)
let private sshRx = Regex(@"(?<![\w.-])[\w.-]+@(?<host>[\w.-]+):(?<path>[\w.-]+/[\w./-]+)", RegexOptions.Compiled)
let private bareSlugRx = Regex(@"(?<![\w./:@-])(?<owner>[A-Za-z0-9][\w.-]*)/(?<name>[A-Za-z0-9][\w.-]*)(?![\w/-])", RegexOptions.Compiled)

let private ticketRx (prefix: string) =
    // A digit is required so that words like "task-list" never match.
    Regex($@"(?<![\w-]){Regex.Escape(prefix)}-(?=[a-z0-9]*\d)[a-z0-9]+(?:\.\d+)*(?![\w-])", RegexOptions.IgnoreCase)

/// The slug a git-host URL names (host must be a known git host or the host of this repo's remote).
let private urlSlug (extraHosts: string list) (host: string) (path: string) : string option =
    let h = host.ToLowerInvariant()
    let known = gitHosts @ extraHosts |> List.exists (fun g -> h = g || h.EndsWith("." + g)) || h.EndsWith(".visualstudio.com")
    if not known then None
    else
        let parts = path.Split([| '/'; '?'; '#' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        let parts = parts |> List.map trimToken |> List.filter (fun s -> s <> "")
        let slug =
            match List.tryFindIndex (fun s -> s = "_git") parts with
            | Some i when i >= 1 && i + 1 < parts.Length -> Some(parts[i - 1] + "/" + parts[i + 1])
            | _ ->
                match parts with
                | owner :: name :: _ -> Some(owner + "/" + name)
                | _ -> None
        slug |> Option.map (fun s -> if s.EndsWith(".git", StringComparison.OrdinalIgnoreCase) then s.Substring(0, s.Length - 4) else s)

/// Mechanical mismatch hits in a human message (FR-098). Empty = no signal.
let check (f: Facts) (message: string) : Hit list =
    let hits = ResizeArray<Hit>()
    let add kind (token: string) why =
        let t = token.ToLowerInvariant()
        if not (f.Confirmed.Contains t) && not (hits |> Seq.exists (fun h -> h.Token.ToLowerInvariant() = t)) then
            hits.Add { Kind = kind; Token = token; Why = why }
    let sessionTickets = f.SessionTickets |> List.map (fun s -> s.ToLowerInvariant()) |> Set.ofList
    let mySlug = f.RepoSlug |> Option.map (fun s -> s.ToLowerInvariant())
    let otherRepo (slug: string) =
        let s = slug.ToLowerInvariant()
        match mySlug with
        | Some mine -> s <> mine
        | None -> not (s.EndsWith("/" + f.RepoName.ToLowerInvariant()))
    // (d) repositories named by URL or ssh remote; the paths inside URLs are not file paths.
    for m in urlRx.Matches(message) do
        match urlSlug [] m.Groups["host"].Value m.Groups["path"].Value with
        | Some slug when otherRepo slug -> add "repo" slug "a repository other than this one"
        | _ -> ()
    for m in sshRx.Matches(message) do
        match urlSlug [ m.Groups["host"].Value ] m.Groups["host"].Value m.Groups["path"].Value with
        | Some slug when otherRepo slug -> add "repo" slug "a repository other than this one"
        | _ -> ()
    let withoutUrls = sshRx.Replace(urlRx.Replace(message, " "), " ")
    match mySlug with
    | Some mine ->
        let owner = mine.Split('/')[0]
        for m in bareSlugRx.Matches(withoutUrls) do
            let o = m.Groups["owner"].Value.ToLowerInvariant()
            let n = trimToken m.Groups["name"].Value
            if o = owner && (o + "/" + n.ToLowerInvariant()) <> mine && n <> "" then
                add "repo" (m.Groups["owner"].Value + "/" + n) "another repository of the same owner"
    | None -> ()
    // (a) absolute paths outside the root that are inside another repository.
    for m in absPathRx.Matches(withoutUrls) do
        let raw = trimToken m.Value
        let path =
            if raw.StartsWith("~/") then f.Home |> Option.map (fun h -> Path.Combine(h, raw.Substring(2))) else Some raw
        match path with
        | Some p when raw.Length > 1 && not (under f.CaseInsensitive f.Root (f.Canon p)) ->
            match f.RepoRootOf p |> Option.map f.Canon with
            | Some other when not (under f.CaseInsensitive f.Root other) && not (under f.CaseInsensitive other f.Root) ->
                add "path" raw $"inside another repository ({other})"
            | _ -> ()
        | _ -> ()
    // (c) session ids of this tool's format that do not exist here.
    for m in sessionRx.Matches(withoutUrls) do
        let id = m.Groups[1].Value
        if not (f.SessionExists id) then add "session" id "no such session under _code_agent/"
    // (b) ticket ids that no open session names and the local tracker data does not hold.
    match f.TicketPrefix with
    | Some prefix ->
        for m in (ticketRx prefix).Matches(withoutUrls) do
            let id = m.Value
            if not (sessionTickets.Contains(id.ToLowerInvariant())) then
                match f.TrackerHas id with
                | Some false -> add "ticket" id "no open session has it and the local tracker data does not hold it"
                | _ -> ()
    | None -> ()
    hits |> Seq.toList

/// The notice line(s) for the agent (FR-098). Starts with `WRONG-WORKSPACE?`.
let noticeText (cardName: string) (root: string) (hits: Hit list) : string =
    let items = hits |> List.map (fun h -> $"{h.Kind} '{h.Token}' ({h.Why})")
    let joined = String.Join("; ", items)
    $"WRONG-WORKSPACE? This message names {joined}, which is not in this workspace ({cardName}, {root}). "
    + "Before doing anything else, ask the human whether the message is meant for this project or chat. "
    + "Edits and `reins step next` are blocked until the human runs: reins workspace confirm --reason TEXT"

// ---------------------------------------------------------------------------
// IO
// ---------------------------------------------------------------------------

let noticeRel = ".agents/workspace.notice.json"
let confirmedRel = ".agents/workspace.confirmed.json"

/// Tool state the guard writes; never part of a run's changed-file set (FR-095).
let stateFiles = [ noticeRel; confirmedRel ]

let noticePath (project: string) = Path.Combine(project, ".agents", "workspace.notice.json")
let confirmedPath (project: string) = Path.Combine(project, ".agents", "workspace.confirmed.json")

let noticePending (project: string) : bool = File.Exists(noticePath project)

let private tryObj (path: string) : JsonObject option =
    try
        if File.Exists(path) then
            match JsonNode.Parse(File.ReadAllText(path)) with
            | :? JsonObject as o -> Some o
            | _ -> None
        else None
    with _ -> None

let private str (o: JsonObject) (name: string) : string option =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s ->
            match s with
            | null -> None
            | s when s.Trim() <> "" -> Some s
            | _ -> None
        | _ -> None
    | _ -> None

let private writeJson (path: string) (o: JsonObject) =
    match Path.GetDirectoryName(path) with
    | null -> ()
    | d -> PathSafety.SafeDir.CreateDirectory(d) |> ignore
    PathSafety.SafeFile.Replace(path, o.ToJsonString(PipelineHome.jsonOptions).Replace("\r\n", "\n") + "\n")

let private git (project: string) (args: string list) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        let r = Tools.runArgv exe args project 3000
        if r.ExitCode = Some 0 then
            r.Output.Replace("\r\n", "\n").Split('\n') |> Array.map (fun s -> s.Trim()) |> Array.tryFind (fun s -> s <> "")
        else None

/// The canonical path (follow-up decision 4): absolute, every symlink component resolved, so that
/// /tmp/x and /private/tmp/x (macOS) are the same workspace. Never throws; a part that does not exist
/// is kept as written.
let canonicalPath (path: string) : string =
    // A link target may itself sit below a link (/var -> /private/var): resolve it again, bounded.
    let rec canon (depth: int) (p: string) : string =
        let full = Path.GetFullPath(p)
        let root = defaultArg (Option.ofObj (Path.GetPathRoot(full))) ""
        let parts = full.Substring(root.Length).Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)
        let mutable acc = root
        for part in parts do
            let next = Path.Combine(acc, part)
            let resolved =
                try
                    let info = DirectoryInfo(next)
                    if depth < 16 && (info.Exists || File.Exists(next)) && not (isNull info.LinkTarget) then
                        match info.ResolveLinkTarget(true) with
                        | null -> next
                        | t -> canon (depth + 1) t.FullName
                    else next
                with _ -> next
            acc <- resolved
        acc
    try canon 0 path with _ -> path

let remoteUrl (project: string) : string option = git project [ "config"; "--get"; "remote.origin.url" ]

/// The current workspace id (FR-100): this project root and its origin URL.
let currentId (project: string) : string =
    workspaceId (caseInsensitiveFs ()) (canonicalPath project) (remoteUrl project)

let private closedStatuses = set [ "completed"; "done"; "closed"; "aborted"; "cancelled"; "archived" ]

/// A session `status` that `openSessions` drops (any case).
let isClosedStatus (status: string) : bool = closedStatuses.Contains(status.ToLowerInvariant())

/// Open sessions: `_code_agent/<s>/state.json` whose `status` is not a closed one (session directories).
let openSessions (project: string) : string list =
    let root = Path.Combine(project, "_code_agent")
    if not (Directory.Exists(root)) then []
    else
        Directory.GetDirectories(root)
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> Array.filter (fun d ->
            match tryObj (Path.Combine(d, "state.json")) with
            | Some s -> not (isClosedStatus (defaultArg (str s "status") ""))
            | None -> false)
        |> Array.toList

/// Ticket and story ids of one session: state.json `linked_req`, `active_task`, run records' `task_id`.
let private sessionInfo (sdir: string) : SessionInfo =
    let state = tryObj (Path.Combine(sdir, "state.json"))
    let fromState = [ "linked_req"; "active_task"; "ticket"; "story" ] |> List.choose (fun k -> state |> Option.bind (fun s -> str s k))
    let runs, _ = Runs.listRuns sdir
    { Id = Path.GetFileName(sdir)
      Tickets = (fromState @ (runs |> List.choose (fun r -> r.TaskId))) |> List.distinct }

let buildCard (project: string) : Card =
    let root = (canonicalPath project).TrimEnd(Path.DirectorySeparatorChar)
    let remote = remoteUrl project
    { Name = DirectoryInfo(root).Name
      Root = root
      Remote = remote |> Option.bind repoSlug
      Id = workspaceId (caseInsensitiveFs ()) root remote
      Packs = Lanes.manifestPacks project
      Sessions = openSessions project |> List.map sessionInfo }

/// Repository root holding `path`: the nearest existing ancestor with a `.git` entry.
let repoRootOf (path: string) : string option =
    try
        let rec up (d: DirectoryInfo | null) =
            match d with
            | null -> None
            | d when d.Exists && (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git"))) -> Some d.FullName
            | d -> up d.Parent
        up (DirectoryInfo(Path.GetFullPath(path)))
    with _ -> None

let private confirmedTokens (project: string) : Set<string> =
    match tryObj (confirmedPath project) with
    | Some o ->
        match o["tokens"] with
        | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> (s |> Option.ofObj |> Option.map (fun x -> x.ToLowerInvariant())) | _ -> None) | _ -> None) |> Set.ofSeq
        | _ -> Set.empty
    | None -> Set.empty

/// beads keeps its issues as JSONL under `.beads/`; an id is "found" when one of those files names it.
let private trackerHas (project: string) : string -> bool option =
    let dir = Path.Combine(project, ".beads")
    let files = if Directory.Exists(dir) then Directory.GetFiles(dir, "*.jsonl") |> Array.toList else []
    if files.IsEmpty then fun _ -> None
    else
        let text = files |> List.map (fun f -> try File.ReadAllText(f) with _ -> "") |> String.concat "\n"
        fun id -> Some(text.Contains("\"" + id + "\"", StringComparison.OrdinalIgnoreCase))

let private manifestText (project: string) (path: string list) : string option =
    let rec walk (n: JsonNode | null) (keys: string list) : string option =
        match n, keys with
        | (:? JsonValue as v), [] -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None)
        | (:? JsonObject as o), k :: rest -> walk (o[k]) rest
        | _ -> None
    tryObj (Path.Combine(project, "pipeline.manifest.json")) |> Option.bind (fun m -> walk m path)

let facts (project: string) (card: Card) : Facts =
    let prefix =
        match manifestText project [ "tracker"; "type" ] with
        | Some "beads" -> Some(manifestText project [ "tracker"; "prefix" ] |> Option.filter (fun s -> s <> "") |> Option.defaultValue "bd")
        | _ -> None
    // a path in a linked repo is one of this workspace, also by the real folder
    let linked = lazy (Repos.linked project)
    let canon (path: string) =
        let real = canonicalPath path
        match Repos.throughLink linked.Value real with
        | Some rel -> Path.Combine(card.Root, rel)
        | None -> real
    { Root = card.Root
      RepoName = card.Name
      RepoSlug = card.Remote
      SessionTickets = card.Sessions |> List.collect (fun s -> s.Tickets)
      TicketPrefix = prefix
      TrackerHas = trackerHas project
      SessionExists = fun id -> Directory.Exists(Path.Combine(project, "_code_agent", id))
      RepoRootOf = repoRootOf
      Canon = canon
      Home = Some(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) |> Option.filter (fun s -> s <> "")
      CaseInsensitive = caseInsensitiveFs ()
      Confirmed = confirmedTokens project }

let private hitsArray (hits: Hit list) =
    let arr = JsonArray()
    for h in hits do
        let o = JsonObject()
        o["kind"] <- JsonValue.Create(h.Kind)
        o["token"] <- JsonValue.Create(h.Token)
        o["why"] <- JsonValue.Create(h.Why)
        arr.Add(o)
    arr

let private readHits (o: JsonObject) : Hit list =
    match o["hits"] with
    | :? JsonArray as a ->
        a
        |> Seq.choose (fun n ->
            match n with
            | :? JsonObject as h ->
                match str h "kind", str h "token" with
                | Some k, Some t -> Some { Kind = k; Token = t; Why = defaultArg (str h "why") "" }
                | _ -> None
            | _ -> None)
        |> Seq.toList
    | _ -> []

/// The pending notice's hits (empty when none is pending).
let pendingHits (project: string) : Hit list =
    tryObj (noticePath project) |> Option.map readHits |> Option.defaultValue []

let writeNotice (project: string) (now: DateTime) (hits: Hit list) =
    let existing = pendingHits project
    let all = existing @ (hits |> List.filter (fun h -> not (existing |> List.exists (fun e -> e.Token = h.Token))))
    let o = JsonObject()
    o["at"] <- JsonValue.Create(Runs.utcStamp now)
    o["hits"] <- hitsArray all
    writeJson (noticePath project) o

/// The refusal text for `step next` and the like while a notice is pending.
let pendingMessage (project: string) : string option =
    if not (noticePending project) then None
    else
        let tokens = pendingHits project |> List.map (fun h -> h.Token)
        Some(
            $"""a wrong-workspace notice is pending ({String.Join(", ", tokens)}): ask the human whether the request is meant for this project; """
            + "they clear it with: reins workspace confirm --reason TEXT"
        )

/// Spec 021 FR-018: the hits without those that name a listed repo of the workspace by its remote (`owner/name`, also
/// inside a URL). An absolute path inside a listed repo is never a hit: it lies below the root, and `check` flags only
/// paths outside it. The remotes are read only when there is a repo hit to compare.
let withoutListedRepos (project: string) (hits: Hit list) : Hit list =
    if not (hits |> List.exists (fun h -> h.Kind = "repo")) then hits
    else
        let slugs =
            (Repos.read project).Repos
            |> List.filter (fun r -> (Repos.pathProblem r.Path).IsNone)
            |> List.map (Repos.folderOf project)
            |> List.filter Repos.isGitRepository
            |> List.choose (remoteUrl >> Option.bind repoSlug)
        let listed (h: Hit) = h.Kind = "repo" && slugs |> List.exists (fun s -> String.Equals(s, h.Token, StringComparison.OrdinalIgnoreCase))
        hits |> List.filter (fun h -> not (listed h))

/// The UserPromptSubmit text: the card, then the notice on a hit (written to the pending file) or a
/// reminder while one is still pending.
let promptSubmit (project: string) (prompt: string) (mayRaise: bool) (now: DateTime) : string =
    let card = buildCard project
    let hits = if mayRaise then check (facts project card) prompt |> withoutListedRepos project else []
    if not hits.IsEmpty then writeNotice project now hits
    let tail =
        if not hits.IsEmpty then [ noticeText card.Name card.Root hits ]
        else
            match pendingMessage project with
            | Some m -> [ "WRONG-WORKSPACE? still pending: " + m ]
            | None -> []
    String.Join("\n", renderCard card :: tail) + "\n"

/// `workspace confirm`: clear the notice, remember its tokens, append `workspace_confirmed` to every open
/// session's events.jsonl. Returns the text to print.
let confirm (project: string) (reason: string option) (now: DateTime) : string =
    match tryObj (noticePath project) with
    | None -> "workspace: no wrong-workspace notice is pending\n"
    | Some notice ->
        let hits = readHits notice
        let known = confirmedTokens project
        let tokens = Set.union known (hits |> List.map (fun h -> h.Token.ToLowerInvariant()) |> Set.ofList)
        let c = JsonObject()
        let arr = JsonArray()
        for t in tokens do arr.Add(JsonValue.Create(t))
        c["tokens"] <- arr
        c["updated_at"] <- JsonValue.Create(Runs.utcStamp now)
        writeJson (confirmedPath project) c
        PathSafety.SafeFile.Delete(noticePath project)
        let sessions = openSessions project
        for s in sessions do
            let p = JsonObject()
            p["hits"] <- hitsArray hits
            match reason with
            | Some r -> p["reason"] <- JsonValue.Create(r)
            | None -> ()
            match str notice "at" with
            | Some a -> p["notice_at"] <- JsonValue.Create(a)
            | None -> ()
            Runs.appendEvents s [ { At = Runs.utcStamp now; Type = "workspace_confirmed"; Agent = Some "human"; Payload = p } ]
        let names = sessions |> List.map Path.GetFileName
        let recorded = if names.IsEmpty then "no open session to record it in" else "recorded in " + String.Join(", ", names)
        $"""workspace: confirmed ({String.Join(", ", hits |> List.map (fun h -> h.Token))}); notice cleared, {recorded}""" + "\nnext: continue with the human's request\n"

let private usage = "usage: reins workspace card [--target DIR] | workspace confirm [--reason TEXT] [--target DIR]"

/// `reins workspace card|confirm`.
let runCli (args: string list) : int =
    let rec parse (xs: string list) (target: string option) (reason: string option) (rest: string list) =
        match xs with
        | [] -> Ok(target, reason, List.rev rest)
        | "--target" :: v :: tail -> parse tail (Some v) reason rest
        | "--reason" :: v :: tail -> parse tail target (Some v) rest
        | ("--target" | "--reason") as f :: [] -> Error $"missing value for {f}"
        | f :: _ when f.StartsWith("--") -> Error $"unknown argument: {f}"
        | p :: tail -> parse tail target reason (p :: rest)
    try
        match parse args None None [] with
        | Error e ->
            eprintfn "ERROR %s (%s)" e usage
            1
        | Ok(target, reason, positional) ->
            let project = match target with Some t -> PipelineHome.normalizePath t | None -> Directory.GetCurrentDirectory()
            match positional with
            | [ "card" ] ->
                printfn "%s" (renderCard (buildCard project))
                match pendingMessage project with
                | Some m -> printfn "WRONG-WORKSPACE? pending: %s" m
                | None -> ()
                0
            | [ "confirm" ] ->
                Console.Out.Write(confirm project reason DateTime.UtcNow)
                0
            | _ ->
                eprintfn "ERROR %s" usage
                1
    with ex ->
        eprintfn "ERROR %s" ex.Message
        1
