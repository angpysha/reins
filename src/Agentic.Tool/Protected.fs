module Agentic.Tool.Protected

// P1 (fifth fix round of spec 014 increment D; contracts/agent-step-and-cli.md "Protected areas"): every agent step,
// whatever its role and lane, is checked for changes to the protected areas between its dispatch and its `step done`,
// by a FINGERPRINT of those areas kept in the per-user run state, not by git (so `.git/`, gitignored and untracked files
// are covered).
//
// - The protected set is one list (`roots`), minus the host/tool volatile files (`volatileEntries`), minus the engine run
//   folders the run locks guard, with the session rules of `_code_agent/` (`isProtected`).
// - The fingerprint is relative path + kind + size + mtime, plus SHA-256 for files up to `hashLimit`; links are never
//   followed (their target is recorded as text).
// - The tool writes protected files too (cards, run records, events of a sibling's `step next`/`step done`, `update`
//   mid-run). Every write the tool makes through PathSafety is recorded with its resulting content in a per-user journal
//   (`<state>/runs/<project-id>/toolwrites.jsonl`); a changed path whose content is what the tool last wrote is the
//   tool's. Before the tool overwrites a file it checks that the file still holds what it last wrote there; if not, a
//   `tamper` line is journaled, so an agent's edit is not laundered by a later tool write. `install`/`update`/`apply`/
//   `sync` also run pwsh and `specify`; their changes are journaled from a fingerprint taken before and after them.

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Agentic.Tool.RunState

// ---------------------------------------------------------------------------
// The protected set (pure)
// ---------------------------------------------------------------------------

/// Files under `_code_agent/<session>/` that only the tool writes (anywhere in the session folder).
let toolOwnedSessionFiles = [ "card.json"; "run.json"; "brief.md"; "map-slice.md"; "events.jsonl"; "budget.json"; "overrides.json"; "report.md" ]

/// Host folders and the kinds of host projection files under each.
let hostDirs = [ ".claude"; ".cursor"; ".windsurf"; ".gemini"; ".opencode" ]
let hostKinds = [ "settings.json"; "hooks.json"; "mcp.json"; "agents/"; "skills/"; "rules/"; "commands/"; "hooks/"; "workflows/" ]

/// The protected roots (project-relative, `/`, lower case; a trailing `/` is a folder).
let roots : string list =
    [ ".git/hooks/"; ".git/config"; ".git/info/"
      ".specify/workflows/"; ".specify/memory/"; ".specify/templates/"; ".specify/scripts/"; ".specify/extensions/"; ".specify/integrations/"
      ".agents/" ]
    @ [ for h in hostDirs do
            for k in hostKinds do
                yield h + "/" + k ]
    @ [ ".github/hooks/"; ".github/skills/"; ".github/agents/"; "pipeline.manifest.json"; ".mcp.json"; "_code_agent/" ]
    // Spec 019: the gitleaks allowlist files are the human's (an agent step that changes them is refused).
    @ [ ".gitleaks.toml"; ".gitleaksignore" ]

/// Version of `roots`, stored in every print (`roots_v`). A print taken by an older build (no `roots_v`, version 1) did
/// not walk the roots added since, so their entries are left out of its comparison: an existing `.gitleaksignore` is
/// not "added" for a card dispatched before the upgrade.
let rootsVersion = 2

/// Roots added after a given roots version.
let rootsAddedAfter (v: int) : string list = if v < 2 then [ ".gitleaks.toml"; ".gitleaksignore" ] else []

/// Host and tool files that change in normal use while a card is out; never protected (U5). The tool status files
/// among them are therefore writable by an agent (core/enforcement.yml says so).
let volatileEntries =
    [ ".claude/settings.local.json"; ".claude/projects/"; ".claude/todos/"; ".claude/shell-snapshots/"; ".claude/worktrees/"
      ".claude/statsig/"; ".agents/tools.status.json"; ".agents/.backup/"; ".agents/workspace.notice.json"
      ".agents/workspace.confirmed.json"; ".agents/vendored.status.json" ]

let private under (entry: string) (key: string) =
    if entry.EndsWith("/") then key.StartsWith(entry, StringComparison.Ordinal) || key = entry.TrimEnd('/')
    else key = entry

let key (rel: string) : string = HandoffRules.pathKey rel

/// The path lies in a protected root (before any exemption).
let inRoots (rel: string) : bool = let k = key rel in roots |> List.exists (fun r -> under r k)

let isVolatile (rel: string) : bool = let k = key rel in volatileEntries |> List.exists (fun r -> under r k)

/// Who is at work while a card is out: the card's own session, the other sessions with an agent card out (their agents'
/// files are theirs), and the engine run ids a run lock (or the legacy list) guards.
type Context =
    { Own: string
      AtWork: Set<string>
      Guarded: Set<string> }

let private runsPrefix = ".specify/workflows/runs/"

/// The engine run id of a path under `.specify/workflows/runs/<id>/`.
let engineRunOf (k: string) : string option =
    if k.StartsWith(runsPrefix, StringComparison.Ordinal) then
        let rest = k.Substring(runsPrefix.Length)
        let i = rest.IndexOf('/')
        Some(if i < 0 then rest else rest.Substring(0, i))
    else None

let private isToolOwnedName (name: string) =
    List.contains name toolOwnedSessionFiles || (name.EndsWith(".tmp") && List.contains (name.Substring(0, name.Length - 4)) toolOwnedSessionFiles)

/// P1 (pure): is a changed path protected for a card of session `ctx.Own`? `rel` is project-relative.
let isProtected (ctx: Context) (rel: string) : bool =
    let k = key rel
    if not (roots |> List.exists (fun r -> under r k)) || volatileEntries |> List.exists (fun r -> under r k) then false
    else
        match engineRunOf k with
        | Some id -> not (ctx.Guarded.Contains(id.ToLowerInvariant()))
        | None ->
            if k.StartsWith("_code_agent/", StringComparison.Ordinal) then
                let rest = k.Substring("_code_agent/".Length)
                match rest.IndexOf('/') with
                | -1 -> true // a file right under _code_agent/
                | i ->
                    let session = rest.Substring(0, i)
                    let inner = rest.Substring(i + 1)
                    let name = inner.Substring(inner.LastIndexOf('/') + 1)
                    if inner = ".lock" then false
                    elif session = ctx.Own.ToLowerInvariant() || ctx.AtWork.Contains session then
                        isToolOwnedName name || inner.StartsWith("runs.archive/", StringComparison.Ordinal)
                    else true
            else true

// ---------------------------------------------------------------------------
// Fingerprint
// ---------------------------------------------------------------------------

/// Files up to this size are hashed; larger ones are compared by size and mtime only.
let hashLimit = 256L * 1024L

type Entry =
    { Path: string
      /// `f` file, `l` link.
      Kind: string
      Size: int64
      MTime: int64
      Hash: string option
      Link: string option }

let private sha (path: string) : string option =
    try
        use s = File.OpenRead path
        Some(Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant())
    with _ -> None

let private relOf (project: string) (full: string) =
    Path.GetRelativePath(project, full).Replace('\\', '/').Normalize(NormalizationForm.FormC)

/// Walk the protected roots of `project` (links never entered), skipping volatile entries, session lock files and the
/// guarded engine run folders. At most `maxEntries` entries.
let maxEntries = 50000

let rec walk (project: string) (guarded: Set<string>) : Entry list = walkRoots project guarded roots

/// `walk` over other roots (project-relative, `/`, a trailing `/` is a folder).
and walkRoots (project: string) (guarded: Set<string>) (roots: string list) : Entry list =
    let acc = ResizeArray<Entry>()
    let skip (rel: string) =
        let k = key rel
        volatileEntries |> List.exists (fun r -> under r k)
        || k.EndsWith("/.lock") && k.StartsWith("_code_agent/", StringComparison.Ordinal)
        || (match engineRunOf k with Some id when id <> "" -> guarded.Contains(id.ToLowerInvariant()) | _ -> false)
    let add (full: string) =
        let rel = relOf project full
        if acc.Count < maxEntries && not (skip rel) then
            if PathSafety.isLink full then
                acc.Add { Path = rel; Kind = "l"; Size = 0L; MTime = 0L; Hash = None; Link = Some(defaultArg (PathSafety.linkTarget full) "?") }
            elif File.Exists full then
                let fi = FileInfo(full)
                let h = if fi.Length <= hashLimit then sha full else None
                acc.Add { Path = rel; Kind = "f"; Size = fi.Length; MTime = fi.LastWriteTimeUtc.Ticks; Hash = h; Link = None }
    let rec walkDir (dir: string) =
        for e in (try Directory.GetFileSystemEntries dir |> Array.sort with _ -> [||]) do
            let rel = relOf project e
            if acc.Count < maxEntries && not (skip rel) then
                if PathSafety.isLink e || File.Exists e then add e
                elif Directory.Exists e then walkDir e
    for r in roots do
        let full = Path.Combine(project, r.TrimEnd('/'))
        // Roots are spelled in lower case; on a case-sensitive disk only that spelling is a root.
        if PathSafety.isLink full then add full
        elif r.EndsWith("/") && Directory.Exists full then walkDir full
        elif File.Exists full then add full
    acc |> Seq.distinctBy (fun e -> e.Path) |> Seq.toList

/// Equal for the fingerprint: same kind; a link's target; a file's size and hash (both hashed) or mtime.
let sameEntry (a: Entry) (b: Entry) : bool =
    a.Kind = b.Kind
    && (match a.Kind with
        | "l" -> a.Link = b.Link
        | _ -> a.Size = b.Size && (match a.Hash, b.Hash with Some x, Some y -> x = y | _ -> a.MTime = b.MTime))

type Change = { Path: string; What: string }

/// P1 (pure): the entries added, removed or changed between two fingerprints.
let diff (before: Entry list) (after: Entry list) : Change list =
    let b = before |> List.map (fun e -> key e.Path, e) |> Map.ofList
    let a = after |> List.map (fun e -> key e.Path, e) |> Map.ofList
    [ for KeyValue(k, e) in a do
          match Map.tryFind k b with
          | None -> yield { Path = e.Path; What = "added" }
          | Some old when not (sameEntry old e) -> yield { Path = e.Path; What = "changed" }
          | Some _ -> ()
      for KeyValue(k, e) in b do
          if not (a.ContainsKey k) then yield { Path = e.Path; What = "removed" } ]

let private entryToJson (e: Entry) : JsonNode =
    let o = JsonObject()
    o["p"] <- JsonValue.Create(e.Path)
    o["k"] <- JsonValue.Create(e.Kind)
    o["s"] <- JsonValue.Create(e.Size)
    o["m"] <- JsonValue.Create(e.MTime)
    match e.Hash with Some h -> o["h"] <- JsonValue.Create(h) | None -> ()
    match e.Link with Some l -> o["l"] <- JsonValue.Create(l) | None -> ()
    o

let private sval (o: JsonObject) (k: string) =
    match o[k] with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when not (isNull s) -> Some s | _ -> None)
    | _ -> None

let private lval (o: JsonObject) (k: string) =
    match o[k] with
    | :? JsonValue as v -> (match v.TryGetValue<int64>() with | true, n -> n | _ -> 0L)
    | _ -> 0L

let private entryOfJson (n: JsonNode | null) : Entry option =
    match n with
    | :? JsonObject as o ->
        match sval o "p", sval o "k" with
        | Some p, Some k -> Some { Path = p; Kind = k; Size = lval o "s"; MTime = lval o "m"; Hash = sval o "h"; Link = sval o "l" }
        | _ -> None
    | _ -> None

/// One card's fingerprint, taken at its first dispatch (kept across re-issues, escalation and a plain `--retry`; taken
/// again only after `--retry KEY --accept-protected`).
type CardPrint =
    { TakenAt: string
      AtWork: string list
      Guarded: string list
      Entries: Entry list
      Ms: int64
      /// `rootsVersion` of the build that took it (1: an older build).
      RootsV: int }

let private strs (n: JsonNode | null) =
    match n with
    | :? JsonArray as a -> a |> Seq.choose (fun x -> match x with :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> None) | _ -> None) |> Seq.toList
    | _ -> []

let private arr (xs: string list) =
    let a = JsonArray()
    for x in xs do a.Add(JsonValue.Create(x))
    a

let printToJson (p: CardPrint) : JsonObject =
    let o = JsonObject()
    o["taken_at"] <- JsonValue.Create(p.TakenAt)
    o["at_work"] <- arr p.AtWork
    o["guarded"] <- arr p.Guarded
    o["ms"] <- JsonValue.Create(p.Ms)
    o["roots_v"] <- JsonValue.Create(int64 p.RootsV)
    let es = JsonArray()
    for e in p.Entries do es.Add(entryToJson e)
    o["entries"] <- es
    o

let printOfJson (o: JsonObject) : CardPrint option =
    match sval o "taken_at" with
    | Some at ->
        let es = match o["entries"] with :? JsonArray as a -> a |> Seq.choose entryOfJson |> Seq.toList | _ -> []
        let rv = match lval o "roots_v" with 0L -> 1 | n -> int n
        Some { TakenAt = at; AtWork = strs o["at_work"]; Guarded = strs o["guarded"]; Entries = es; Ms = lval o "ms"; RootsV = rv }
    | None -> None

// ---------------------------------------------------------------------------
// Context of a project (IO)
// ---------------------------------------------------------------------------

/// Sessions (lower case) other than `own` with an agent card out (a dispatched or stale run that is not a gate).
let sessionsAtWork (project: string) (own: string) : Set<string> =
    let root = Path.Combine(project, "_code_agent")
    try
        if not (Directory.Exists root) then Set.empty
        else
            Directory.GetDirectories root
            |> Array.filter (fun d -> not (String.Equals(Path.GetFileName d, own, StringComparison.OrdinalIgnoreCase)))
            |> Array.filter (fun d ->
                let runs, _ = Runs.listRuns d
                runs |> List.exists (fun r -> (r.State = Dispatched || r.State = Stale) && r.Isolation <> "human"))
            |> Array.map (fun d -> (Path.GetFileName d |> string).ToLowerInvariant())
            |> Set.ofArray
    with _ -> Set.empty

/// Engine run ids (lower case) a run lock of this project guards, plus the legacy runs of the marker.
let guardedRuns (project: string) : Set<string> =
    try
        let dir = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId project)
        let locked =
            if Directory.Exists dir then
                [ for s in Directory.GetDirectories dir do
                      for f in Directory.GetFiles(s, "*.json") do
                          let n = Path.GetFileName f
                          // `<run>.json` only (not `.answers.json`, `.fp.json`, `chat.json`).
                          if n.IndexOf('.') = n.Length - 5 && n <> "chat.json" then yield n.Substring(0, n.Length - 5).ToLowerInvariant() ]
            else []
        let legacy = RunGuard.readMarker project |> Option.map (fun m -> m.LegacyRuns) |> Option.defaultValue [] |> List.map (fun s -> s.ToLowerInvariant())
        Set.ofList (locked @ legacy)
    with _ -> Set.empty

/// Fingerprint of `project` now for a card of session `own`.
let take (project: string) (own: string) (now: DateTime) : CardPrint =
    let sw = Stopwatch.StartNew()
    let guarded = guardedRuns project
    let entries = walk project guarded
    sw.Stop()
    { TakenAt = now.ToUniversalTime().ToString("o")
      AtWork = sessionsAtWork project own |> Set.toList
      Guarded = guarded |> Set.toList
      Entries = entries
      Ms = sw.ElapsedMilliseconds
      RootsV = rootsVersion }

// ---------------------------------------------------------------------------
// Card prints in the per-user state: `<state>/runs/<project-id>/<session>/<engine-run-id>.fp.json` { key: print }
// ---------------------------------------------------------------------------

let printsPath (project: string) (session: string) (runId: string) : string option =
    match RunGuard.lockPath project session runId with
    | Some p -> Some(p.Substring(0, p.Length - 5) + ".fp.json")
    | None -> None

let readPrints (project: string) (session: string) (runId: string) : Map<string, CardPrint> =
    try
        match printsPath project session runId with
        | Some p when File.Exists p ->
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o ->
                o |> Seq.choose (fun (KeyValue(k, v)) -> match v with :? JsonObject as x -> printOfJson x |> Option.map (fun pr -> k, pr) | _ -> None) |> Map.ofSeq
            | _ -> Map.empty
        | _ -> Map.empty
    with _ -> Map.empty

let private writePrints (project: string) (session: string) (runId: string) (prints: Map<string, CardPrint>) : Result<unit, string> =
    match printsPath project session runId with
    | None -> Error "fingerprint path refused"
    | Some p ->
        let o = JsonObject()
        for KeyValue(k, pr) in prints do o[k] <- printToJson pr
        Registry.writeUserState p (o.ToJsonString() + "\n")

/// Record the card's print once (an existing one is kept: the first dispatch counts).
let ensurePrint (project: string) (session: string) (runId: string) (key: string) (make: unit -> CardPrint) : CardPrint option =
    let prints = readPrints project session runId
    match Map.tryFind key prints with
    | Some p -> Some p
    | None ->
        let p = make ()
        match writePrints project session runId (Map.add key p prints) with
        | Ok() -> Some p
        | Error _ -> None

/// Drop the print of a card that was accepted (best effort).
let dropPrint (project: string) (session: string) (runId: string) (key: string) =
    let prints = readPrints project session runId
    if prints.ContainsKey key then writePrints project session runId (Map.remove key prints) |> ignore

// ---------------------------------------------------------------------------
// G1 (seventh fix round of D): the session baseline, `<state>/runs/<project-id>/<session>/session.baseline.json` (one
// print, kept across the session's engine runs). Taken when the session's first agent-step run is locked; advanced only
// by an accepted agent `step done` (to the state that check verified) and by the human's `--accept-protected`; the
// tool's journaled writes are excused against it. Every agent card's first dispatch, in this run or a restarted one, is
// compared with it, so a protected change made between steps (also before a restart) is never adopted.
// ---------------------------------------------------------------------------

let baselinePath (project: string) (session: string) : string option =
    match RunGuard.endedPath project session with
    | Some p -> Some(Path.Combine(Path.GetDirectoryName p |> Option.ofObj |> Option.defaultValue "", "session.baseline.json"))
    | None -> None

let readBaseline (project: string) (session: string) : CardPrint option =
    try
        match baselinePath project session with
        | Some p when File.Exists p ->
            match JsonNode.Parse(File.ReadAllText p) with
            | :? JsonObject as o -> printOfJson o
            | _ -> None
        | _ -> None
    with _ -> None

let writeBaseline (project: string) (session: string) (p: CardPrint) : Result<unit, string> =
    match baselinePath project session with
    | None -> Error "baseline path refused"
    | Some path -> Registry.writeUserState path ((printToJson p).ToJsonString() + "\n")

/// P1 (pure): between steps only the tool-owned files count under `_code_agent/` (a coordinator creating a session
/// folder, or a session's `state.json`, is not a protected change of this session's baseline).
let countsBetweenSteps (rel: string) : bool =
    let k = key rel
    if not (k.StartsWith("_code_agent/", StringComparison.Ordinal)) then true
    else
        let name = k.Substring(k.LastIndexOf('/') + 1)
        isToolOwnedName name || k.Contains("/runs.archive/")

/// The refusal of a card's first dispatch after an unexplained protected change between steps.
let betweenStepsText (session: string) (changes: (string * string) list) : string =
    let shown = changes |> List.map (fun (p, what) -> $"{HandoffRules.oneLine p} ({what})")
    $"""protected_area_touched: {String.Join(", ", shown)}: changed between steps (after the session's last accepted step or the human's last acceptance, and before this card's dispatch; no step accepted it, and a restart does not); no card is issued. No step may change a protected file: undo the change (git checkout, or delete what was added; a file the tool installs is restored when the human runs agentic-tool update in a terminal); if the human made it on purpose, the human runs in a terminal: agentic-tool step next {session} --accept-protected"""

// ---------------------------------------------------------------------------
// The journal of the tool's own writes
// ---------------------------------------------------------------------------

let journalPath (project: string) : string = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId project, "toolwrites.jsonl")

/// The state of one path on disk: `-` absent, `d` folder, `l:<target>` link, `f:<sha256>` file.
let stateOf (full: string) : string =
    if PathSafety.isLink full then "l:" + defaultArg (PathSafety.linkTarget full) "?"
    elif File.Exists full then "f:" + defaultArg (sha full) "?"
    elif Directory.Exists full then "d"
    else "-"

/// The journal state of a fingerprint entry; `?` for a file over the hash limit (never equal to a journaled state).
let printedState (e: Entry) : string =
    match e.Kind with
    | "l" -> "l:" + defaultArg e.Link "?"
    | _ ->
        match e.Hash with
        | Some h -> "f:" + h
        | None -> "?"

type Journal =
    { /// key -> (state, at) of the tool's last write.
      Last: Map<string, string * DateTime>
      /// key -> (at, the state found before the tool overwrote it) for each tamper line.
      Tampers: (string * DateTime * string) list }

let emptyJournal = { Last = Map.empty; Tampers = [] }

let private parseAt (s: string option) = s |> Option.bind RunGuard.parseTime |> Option.defaultValue DateTime.MinValue

let parseJournal (text: string) : Journal =
    let mutable last = Map.empty
    let tampers = ResizeArray<string * DateTime * string>()
    for line in text.Split('\n') do
        if line.Trim() <> "" then
            try
                match JsonNode.Parse(line) with
                | :? JsonObject as o ->
                    match sval o "p" with
                    | Some p ->
                        let at = parseAt (sval o "at")
                        match sval o "x", sval o "s" with
                        | Some "tamper", _ -> tampers.Add((p, at, defaultArg (sval o "found") "?"))
                        // G1: the tool takes back a write it made of content it did not author (see `recordAround`).
                        | Some "forget", _ -> last <- Map.remove p last
                        | _, Some st -> last <- Map.add p (st, at) last
                        | _ -> ()
                    | None -> ()
                | _ -> ()
            with _ -> ()
    { Last = last; Tampers = tampers |> Seq.toList }

let readJournal (project: string) : Journal =
    try
        let p = journalPath project
        if File.Exists p then parseJournal (File.ReadAllText p) else emptyJournal
    with _ -> emptyJournal

let private line (fields: (string * string) list) =
    let o = JsonObject()
    for (k, v) in fields do o[k] <- JsonValue.Create(v)
    o.ToJsonString()

let private appendJournal (project: string) (fields: (string * string) list) =
    Registry.appendUserState (journalPath project) (line fields) |> ignore

/// The journal is rewritten (last state per path, tamper lines of the last 7 days) once it is over this size.
let compactBytes = 4L * 1024L * 1024L

let compactJournal (project: string) (now: DateTime) =
    try
        let p = journalPath project
        if File.Exists p && FileInfo(p).Length > compactBytes then
            let j = readJournal project
            let sb = StringBuilder()
            for KeyValue(k, (st, at)) in j.Last do sb.Append(line [ "p", k; "s", st; "at", at.ToString("o") ]).Append('\n') |> ignore
            for (k, at, found) in j.Tampers do
                if at > now.AddDays(-7.0) then sb.Append(line [ "p", k; "x", "tamper"; "found", found; "at", at.ToString("o") ]).Append('\n') |> ignore
            Registry.writeUserState p (sb.ToString()) |> ignore
    with _ -> ()

/// P1 (pure): sessions (lower case) other than `own` the tool wrote run records for after `since` (a session that
/// started and finished agent work while a card was out; its agents wrote their own files then). From the journal in
/// the per-user state, never from file times in the project (an agent can touch those).
let sessionsActiveSince (journal: Journal) (own: string) (since: DateTime) : Set<string> =
    journal.Last
    |> Map.toList
    |> List.choose (fun (k, (_, at)) ->
        if at > since && k.StartsWith("_code_agent/", StringComparison.Ordinal) && k.EndsWith("/run.json", StringComparison.Ordinal) then
            let rest = k.Substring("_code_agent/".Length)
            match rest.IndexOf('/') with
            | -1 -> None
            | i -> let s = rest.Substring(0, i) in if s = own.ToLowerInvariant() then None else Some s
        else None)
    |> Set.ofList

/// Per process: the project's journal as last read, and project ids by root (the observer runs on every write).
let private cache = Dictionary<string, Journal>()
let private cacheLock = obj ()

/// The PathSafety observer: before a write, a file whose content is not what the tool last wrote there gets a `tamper`
/// line; after it, the new state is journaled. Only paths inside the guarded project root. Never throws.
let observe (after: bool) (path: string) : unit =
    try
        match PathSafety.root () with
        | None -> ()
        | Some root ->
            let full = Path.GetFullPath path
            let parent = Path.GetDirectoryName full |> Option.ofObj |> Option.defaultValue full
            let real = try Path.Combine(PathSafety.realPath parent, Path.GetFileName full) with _ -> full
            if PathSafety.isUnder root real then
                let rel = relOf root real
                // `usage.jsonl` (post-tool hook, on every subagent tool call) is only written for a dispatched run, whose
                // session is then at work, so it is never protected: not journaled, and the hook stays cheap.
                if rel <> "." && not (rel.StartsWith("..")) && not (rel.EndsWith("/usage.jsonl", StringComparison.OrdinalIgnoreCase)) then
                    let k = key rel
                    let now = DateTime.UtcNow.ToString("o")
                    lock cacheLock (fun () ->
                        if not after then
                            if inRoots rel && not (isVolatile rel) then
                                let j = match cache.TryGetValue root with | true, j -> j | _ -> (let j = readJournal root in cache[root] <- j; j)
                                let current = stateOf real
                                let differs (jr: Journal) = match Map.tryFind k jr.Last with Some(st, _) -> st <> current | None -> false
                                if differs j then
                                    // Another tool process may have written it since this one read the journal: read again.
                                    let fresh = readJournal root
                                    cache[root] <- fresh
                                    if differs fresh then appendJournal root [ "p", k; "x", "tamper"; "found", current; "at", now ]
                        else
                            let st = stateOf real
                            appendJournal root [ "p", k; "s", st; "at", now ]
                            match cache.TryGetValue root with
                            | true, j -> cache[root] <- { j with Last = Map.add k (st, DateTime.UtcNow) j.Last }
                            | _ -> ())
    with _ -> ()

/// Install the observer for this process (Program.main) or one test flow.
let install () = PathSafety.setWriteObserver (Some observe)

/// Every protected entry under `within` (project-relative roots) that changed while `f` ran is journaled as the tool's
/// write (a fingerprint before and after). The engine writes the card stubs of a session's paused agent steps
/// (`_code_agent/<session>/runs/<key>/card.json`) during `specify workflow run|resume`. Returns `f`'s result.
let recordAroundWhere (project: string) (within: string list) (keep: string -> bool) (f: unit -> 'a) : 'a =
    let walkAll () = try walkRoots project Set.empty within with _ -> []
    let before = if Directory.Exists project then walkAll () else []
    let result = f ()
    try
        if Directory.Exists project then
            let after = walkAll ()
            let now = DateTime.UtcNow.ToString("o")
            for c in diff before after do
                if keep (key c.Path) then
                    let full = Path.Combine(project, c.Path)
                    appendJournal project [ "p", key c.Path; "s", stateOf full; "at", now ]
    with _ -> ()
    result

/// `install`/`update`/`apply`/`sync` also run pwsh and `specify`: every protected root, every change.
/// G1 (seventh fix round of D): a protected file the command left with the content it found (a user overlay stashed
/// and restored, a file rewritten unchanged) keeps the authorship the journal gave it before the command: the tool's
/// rewrite of content it did not author (an agent's file between steps) is never counted as the tool's write.
let recordAround (project: string) (f: unit -> 'a) : 'a =
    let exists = Directory.Exists project
    let before = if exists then (try walkRoots project Set.empty roots with _ -> []) else []
    let journalBefore = if exists then readJournal project else emptyJournal
    let result = recordAroundWhere project roots (fun _ -> true) f
    try
        if exists then
            let after = (try walkRoots project Set.empty roots with _ -> []) |> List.map (fun e -> key e.Path, e) |> Map.ofList
            let journalAfter = readJournal project
            let now = DateTime.UtcNow.ToString("o")
            for e in before do
                let k = key e.Path
                match Map.tryFind k after with
                | Some a when printedState e <> "?" && printedState e = printedState a ->
                    let was = Map.tryFind k journalBefore.Last
                    if (Map.tryFind k journalAfter.Last |> Option.map fst) <> (was |> Option.map fst) then
                        match was with
                        | Some(st, at) -> appendJournal project [ "p", k; "s", st; "at", at.ToUniversalTime().ToString("o") ]
                        | None -> appendJournal project [ "p", k; "x", "forget"; "at", now ]
                | _ -> ()
    with _ -> ()
    result

/// The engine run of a session (`specify workflow run|resume`) writes the card stubs of its paused agent steps: only
/// `card.json` files under the session's `runs/` are journaled (an agent writing anything else meanwhile is not).
let recordEngineCards (project: string) (session: string) (f: unit -> 'a) : 'a =
    recordAroundWhere project [ $"_code_agent/{session}/runs/" ] (fun k -> k.EndsWith("/card.json", StringComparison.Ordinal)) f

// ---------------------------------------------------------------------------
// The check at `step done`
// ---------------------------------------------------------------------------

/// P1 (pure over two prints, the journal and the contexts): the protected paths changed since the card's print that the
/// tool did not write, as (path, what). `stateNow` gives a path's state now (for files over the hash limit).
let violations
    (own: string)
    (print: CardPrint)
    (nowEntries: Entry list)
    (atWorkNow: Set<string>)
    (guardedNow: Set<string>)
    (journal: Journal)
    (stateNow: string -> string)
    : (string * string) list =
    let since = parseAt (Some print.TakenAt)
    let ctx =
        { Own = own
          AtWork = Set.union (Set.ofList print.AtWork) atWorkNow
          Guarded = Set.union (Set.ofList (print.Guarded |> List.map (fun s -> s.ToLowerInvariant()))) guardedNow }
    let before = print.Entries |> List.map (fun e -> key e.Path, e) |> Map.ofList
    let tamperedInWindow (k: string) =
        journal.Tampers
        |> List.exists (fun (p, at, found) ->
            p = k && at > since
            && (match Map.tryFind k before with
                | Some e -> printedState e <> found
                | None -> found <> "-"))
    let newerRoots = rootsAddedAfter print.RootsV
    let changed =
        [ for c in diff print.Entries nowEntries do
              if isProtected ctx c.Path && not (newerRoots |> List.exists (fun r -> under r (key c.Path))) then
                  let k = key c.Path
                  let byTool =
                      match Map.tryFind k journal.Last with
                      | Some(st, _) -> st = stateNow c.Path
                      | None -> false
                  if tamperedInWindow k || not byTool then yield c.Path, c.What ]
    let reported = changed |> List.map (fst >> key) |> Set.ofList
    let rewritten =
        journal.Tampers
        |> List.choose (fun (k, _, _) -> if not (reported.Contains k) && isProtected ctx k && tamperedInWindow k then Some k else None)
        |> List.distinct
        |> List.map (fun k -> k, "changed by something other than the tool, then rewritten by the tool")
    changed @ rewritten

/// The refusal reason of one protected change. `siblings`: other cards of the batch that were out at the same time.
let reasonText (path: string) (what: string) (siblings: string list) : string =
    let shared =
        if siblings.IsEmpty then ""
        else $"""; cards {String.Join(", ", siblings)} were out at the same time and no card declares it, so each of them is refused until it is undone"""
    $"protected_area_touched: {HandoffRules.oneLine path} ({what} after this card was dispatched; no step may change a protected file: undo the change (git checkout, or delete what was added; a file the tool installs is restored when the human runs agentic-tool update in a terminal){shared})"

/// The reason when a card has no print (dispatched by an older build): the card is issued again with one.
let unverifiedText =
    "protected_area_unverified: this card has no protected-area fingerprint (it was dispatched by an older agentic-tool); it is issued again with one: run agentic-tool step next and dispatch it again"

/// G1 (pure over the baseline, the walk now, the contexts and the journal): the unexplained protected changes since
/// the session baseline (`violations` with the between-steps scope of `_code_agent/`).
let betweenSteps
    (own: string)
    (baseline: CardPrint)
    (nowEntries: Entry list)
    (atWorkNow: Set<string>)
    (guardedNow: Set<string>)
    (journal: Journal)
    (stateNow: string -> string)
    : (string * string) list =
    let atBaseline =
        baseline.Entries |> List.map (fun e -> key e.Path, printedState e) |> Map.ofList
    violations own baseline nowEntries atWorkNow guardedNow journal stateNow
    |> List.filter (fun (p, _) -> countsBetweenSteps p)
    // A file the tool has written back to its baseline content (the human ran update after an agent's edit) is the
    // same as an undo: nothing is left to adopt.
    |> List.filter (fun (p, _) ->
        match Map.tryFind (key p) atBaseline with
        | Some st when st <> "?" -> st <> stateNow p
        | _ -> true)

/// G1 (IO): the session's unexplained protected changes since its baseline (None: no baseline yet), plus the print
/// they were found in (what a human acceptance advances the baseline to).
let betweenStepsNow (project: string) (session: string) (now: DateTime) : ((string * string) list * CardPrint) option =
    match readBaseline project session with
    | None -> None
    | Some b ->
        let print = take project session now
        let journal = readJournal project
        let since = RunGuard.parseTime b.TakenAt |> Option.defaultValue DateTime.MinValue
        let atWork = Set.union (sessionsAtWork project session) (sessionsActiveSince journal session since)
        let guardedNow = print.Guarded |> Set.ofList
        Some(betweenSteps session b print.Entries atWork guardedNow journal (fun p -> stateOf (Path.Combine(project, p))), print)
