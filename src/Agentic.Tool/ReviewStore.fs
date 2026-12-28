module Agentic.Tool.ReviewStore

// Review state (spec 017 FR-001, FR-004, SC-001; tasks T008, T011).
// One folder per session: `<session>/review/round-<n>/` with `round.json` (review id, round, base, head, task,
// minor cap, package path, findings, and the places reserved for triage, threads and verdict that later
// increments fill), `package.md` and `diff.patch`. Written only by `reins review ...`.
// A finding is stored only when its location is in the diff of the round and its evidence is not empty.

open System
open System.IO
open System.Text.Json.Nodes

/// Default cap on `minor` findings per round (Q-R13, decided 2026-12-16); `review open --minor-cap N` changes it.
let defaultMinorCap = 10

let severities = [ "blocker"; "major"; "minor"; "question" ]

/// A finding that matches a point already rejected in the same feature (T017, SC-002): the reason of that rejection.
type PrevRejected = { Reason: string; From: string }

type Finding =
    { Id: string
      File: string
      Line: int
      Severity: string
      Claim: string
      Evidence: string
      Suggest: string
      At: string
      PrevRejected: PrevRejected option }

/// Spec 021 (FR-014): one repository of the workspace in a review round.
type RepoRange =
    { /// Id of the listed repo; "" for the workspace itself.
      Id: string
      /// Relative to the workspace; "" for the workspace itself.
      Path: string
      /// "" when there is no commit.
      Base: string
      Head: string
      /// Which rule gave the base.
      BaseFrom: string
      /// False: it is not known where the repo was when the session started, so commits of the session may be missing.
      StartKnown: bool
      /// The diff also holds what is not committed: changed and new files.
      WorkTree: bool
      /// Commits and files after a head the human gave: the diff has none of them. None: nothing is left out.
      LeftOut: (int * int) option
      Files: int
      /// Their names, relative to the workspace, also of those the diff shows no line of.
      Changed: string list }

/// `RepoRange.BaseFrom` of a base that was given.
let givenWithBase = "given with --base"

type Round =
    { ReviewId: string
      Round: int
      /// With a repo table: those of the workspace itself, "" when it has no git. Every repo is in `Repos`.
      Base: string
      Head: string
      /// Without a repo table: the base was given with `--base`, for this round or for the one whose start it keeps. With one,
      /// `BaseFrom` of a repo says it.
      BaseGiven: bool
      /// Empty without a repo table.
      Repos: RepoRange list
      Task: string option
      /// Feature directory name of the session (T016): scope of a rejected point. None when the session has no feature.
      Feature: string option
      MinorCap: int
      Package: string
      /// The engine run in which `review open` made the marks of the round ("" without one). None: an older `reins`, which made none.
      Marks: string option
      Findings: Finding list
      /// Reserved for later increments: kept as they are on read and written back.
      Triage: JsonNode option
      Threads: JsonNode option
      Verdict: JsonNode option }

let private checkSession (session: string) =
    if String.IsNullOrWhiteSpace session || session.Contains('/') || session.Contains('\\') || session.Contains("..") then
        raise (ArgumentException($"invalid session '{session}'"))

let reviewDir (project: string) (session: string) : string =
    checkSession session
    Path.Combine(Runs.sessionDir project session, "review")

let roundDir (project: string) (session: string) (round: int) : string =
    Path.Combine(reviewDir project session, $"round-{round}")

let roundPath (project: string) (session: string) (round: int) : string = Path.Combine(roundDir project session round, "round.json")
let packagePath (project: string) (session: string) (round: int) : string = Path.Combine(roundDir project session round, "package.md")
let diffPath (project: string) (session: string) (round: int) : string = Path.Combine(roundDir project session round, "diff.patch")

/// Round numbers present on disk, ascending.
let rounds (project: string) (session: string) : int list =
    let dir = reviewDir project session
    if not (Directory.Exists dir) then
        []
    else
        Directory.GetDirectories dir
        |> Array.choose (fun d ->
            let n = Path.GetFileName d
            if n.StartsWith("round-", StringComparison.Ordinal) then
                match Int32.TryParse(n.Substring 6) with
                | true, v when File.Exists(Path.Combine(d, "round.json")) -> Some v
                | _ -> None
            else
                None)
        |> Array.sort
        |> List.ofArray

// ---------------------------------------------------------------------------
// JSON
// ---------------------------------------------------------------------------

let private str (o: JsonObject) (name: string) : string =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<string>() with
        | true, s -> s
        | _ -> ""
    | _ -> ""

let private int' (o: JsonObject) (name: string) : int =
    match o[name] with
    | :? JsonValue as v ->
        match v.TryGetValue<int>() with
        | true, n -> n
        | _ -> 0
    | _ -> 0

let private findingToJson (f: Finding) : JsonNode =
    let o = JsonObject()
    o["id"] <- JsonValue.Create f.Id
    o["file"] <- JsonValue.Create f.File
    o["line"] <- JsonValue.Create f.Line
    o["severity"] <- JsonValue.Create f.Severity
    o["claim"] <- JsonValue.Create f.Claim
    o["evidence"] <- JsonValue.Create f.Evidence
    o["suggested_change"] <- JsonValue.Create f.Suggest
    o["at"] <- JsonValue.Create f.At
    match f.PrevRejected with
    | Some p ->
        let x = JsonObject()
        x["reason"] <- JsonValue.Create p.Reason
        x["from"] <- JsonValue.Create p.From
        o["previously_rejected"] <- x
    | None -> ()
    o :> JsonNode

let private findingOfJson (o: JsonObject) : Finding =
    { Id = str o "id"
      File = str o "file"
      Line = int' o "line"
      Severity = str o "severity"
      Claim = str o "claim"
      Evidence = str o "evidence"
      Suggest = str o "suggested_change"
      At = str o "at"
      PrevRejected =
        match o["previously_rejected"] with
        | :? JsonObject as x -> Some { Reason = str x "reason"; From = str x "from" }
        | _ -> None }

let private clone (n: JsonNode option) : JsonNode | null =
    match n with
    | Some x -> x.DeepClone()
    | None -> null

let toJson (r: Round) : JsonObject =
    let o = JsonObject()
    o["review_id"] <- JsonValue.Create r.ReviewId
    o["round"] <- JsonValue.Create r.Round
    o["base"] <- JsonValue.Create r.Base
    o["head"] <- JsonValue.Create r.Head
    if r.BaseGiven then o["base_given"] <- JsonValue.Create true
    if not r.Repos.IsEmpty then
        let repos = JsonArray()
        for x in r.Repos do
            let e = JsonObject()
            e["id"] <- JsonValue.Create x.Id
            e["path"] <- JsonValue.Create x.Path
            e["base"] <- JsonValue.Create x.Base
            e["head"] <- JsonValue.Create x.Head
            e["base_from"] <- JsonValue.Create x.BaseFrom
            e["start_known"] <- JsonValue.Create x.StartKnown
            e["work_tree"] <- JsonValue.Create x.WorkTree
            match x.LeftOut with
            | Some(commits, files) ->
                let left = JsonObject()
                left["commits"] <- JsonValue.Create commits
                left["files"] <- JsonValue.Create files
                e["left_out"] <- left
            | None -> ()
            e["files"] <- JsonValue.Create x.Files
            e["changed"] <- JsonArray([| for f in x.Changed -> JsonValue.Create f :> JsonNode | null |])
            repos.Add e
        o["repos"] <- repos
    o["task"] <- (match r.Task with Some t -> JsonValue.Create t :> JsonNode | None -> null)
    o["feature"] <- (match r.Feature with Some t -> JsonValue.Create t :> JsonNode | None -> null)
    o["minor_cap"] <- JsonValue.Create r.MinorCap
    o["package"] <- JsonValue.Create r.Package
    r.Marks |> Option.iter (fun run -> o["marks_run"] <- JsonValue.Create run)
    let fs = JsonArray()
    for f in r.Findings do
        fs.Add(findingToJson f)
    o["findings"] <- fs
    o["triage"] <- clone r.Triage
    o["threads"] <- (match r.Threads with Some t -> t.DeepClone() | None -> JsonArray() :> JsonNode)
    o["verdict"] <- clone r.Verdict
    o

let ofJson (o: JsonObject) : Result<Round, string> =
    if str o "review_id" = "" || int' o "round" < 1 then
        Error "round.json lacks review_id or round"
    else
        let keep (name: string) =
            match o[name] with
            | null -> None
            | n -> Some(n.DeepClone())
        let findings =
            match o["findings"] with
            | :? JsonArray as a -> a |> Seq.choose (fun n -> match n with :? JsonObject as f -> Some(findingOfJson f) | _ -> None) |> List.ofSeq
            | _ -> []
        Ok
            { ReviewId = str o "review_id"
              Round = int' o "round"
              Base = str o "base"
              Head = str o "head"
              BaseGiven = (match o["base_given"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false)
              Repos =
                (match o["repos"] with
                 | :? JsonArray as a ->
                     [ for n in a do
                           match n with
                           | :? JsonObject as x ->
                               { Id = str x "id"; Path = str x "path"; Base = str x "base"; Head = str x "head"; BaseFrom = str x "base_from"
                                 StartKnown = (match x["start_known"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> true) | _ -> true)
                                 WorkTree = (match x["work_tree"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false)
                                 LeftOut = (match x["left_out"] with :? JsonObject as l -> Some(int' l "commits", int' l "files") | _ -> None)
                                 Files = int' x "files"
                                 Changed = (match x["changed"] with :? JsonArray as fs -> fs |> Seq.choose (function :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Option.ofObj s | _ -> None) | _ -> None) |> List.ofSeq | _ -> []) }
                           | _ -> () ]
                 | _ -> [])
              Task = (match str o "task" with "" -> None | t -> Some t)
              Feature = (match str o "feature" with "" -> None | t -> Some t)
              MinorCap = (let c = int' o "minor_cap" in if c > 0 then c else defaultMinorCap)
              Package = str o "package"
              Marks = (match o["marks_run"] with null -> None | _ -> Some(str o "marks_run"))
              Findings = findings
              Triage = keep "triage"
              Threads = keep "threads"
              Verdict = keep "verdict" }

let writeRound (project: string) (session: string) (r: Round) : unit =
    let dir = roundDir project session r.Round
    PathSafety.SafeDir.CreateDirectory dir |> ignore
    let path = roundPath project session r.Round
    let tmp = path + ".tmp"
    PathSafety.SafeFile.WriteAllText(tmp, (toJson r).ToJsonString(PipelineHome.jsonOptions) + "\n")
    PathSafety.SafeFile.Move(tmp, path, true)

let readRound (project: string) (session: string) (round: int) : Result<Round, string> =
    let path = roundPath project session round
    if not (File.Exists path) then
        Error $"no review round {round} for session '{session}' (run: reins review open {session})"
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o -> ofJson o
            | _ -> Error $"{path} is not a JSON object"
        with ex -> Error $"{path} does not parse: {ex.Message}"

let latestRound (project: string) (session: string) : Result<Round, string> =
    match rounds project session |> List.tryLast with
    | Some n -> readRound project session n
    | None -> Error $"no review for session '{session}' (run: reins review open {session})"

/// The review id of a session's earlier rounds, or a new one. The round after the last one.
let nextRoundIdentity (project: string) (session: string) : string * int =
    match rounds project session |> List.tryLast with
    | Some n ->
        match readRound project session n with
        | Ok r -> r.ReviewId, n + 1
        | Error _ -> $"rev-{Guid.NewGuid():N}".Substring(0, 12), n + 1
    | None -> $"rev-{Guid.NewGuid():N}".Substring(0, 12), 1

// ---------------------------------------------------------------------------
// Triage and threads (spec 017 FR-005..FR-007; T014-T017)
// ---------------------------------------------------------------------------

/// What the human decided about one finding. Stored in `triage.<finding id>` of round.json.
type TriageRecord =
    { Decision: string // accept | reject
      Reason: string option
      At: string
      /// Fix task id in the tracker (accept with `br`).
      Task: string option
      /// An accepted finding without a tracker task: listed as an open fix item.
      OpenFix: bool
      /// 016 entry id of a rejection.
      MemoryEntry: string option }

type Message = { Author: string; At: string; Text: string }

/// Lower case, every run of non-alphanumeric characters one space: the claim text two findings are compared by.
let normClaim (s: string) : string =
    Text.RegularExpressions.Regex.Replace((if isNull s then "" else s).ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim()

let private triageObject (r: Round) : JsonObject =
    match r.Triage with
    | Some(:? JsonObject as o) -> o
    | _ -> JsonObject()

let private strOpt (o: JsonObject) (k: string) = match str o k with "" -> None | v -> Some v

/// Triage records of a round. An entry that is not an object (a hand-edited file) is skipped.
let triageOf (r: Round) : Map<string, TriageRecord> =
    triageObject r
    |> Seq.choose (fun kv ->
        match kv.Value with
        | :? JsonObject as o ->
            Some(kv.Key,
                 { Decision = str o "decision"
                   Reason = strOpt o "reason"
                   At = str o "at"
                   Task = strOpt o "task"
                   OpenFix = (match o["open_fix"] with :? JsonValue as v -> (match v.TryGetValue<bool>() with | true, b -> b | _ -> false) | _ -> false)
                   MemoryEntry = strOpt o "memory_entry" })
        | _ -> None)
    |> Map.ofSeq

let setTriage (r: Round) (findingId: string) (t: TriageRecord) : Round =
    let o = (triageObject r).DeepClone().AsObject()
    let x = JsonObject()
    x["decision"] <- JsonValue.Create t.Decision
    x["reason"] <- (match t.Reason with Some v -> JsonValue.Create v :> JsonNode | None -> null)
    x["at"] <- JsonValue.Create t.At
    x["task"] <- (match t.Task with Some v -> JsonValue.Create v :> JsonNode | None -> null)
    x["open_fix"] <- JsonValue.Create t.OpenFix
    x["memory_entry"] <- (match t.MemoryEntry with Some v -> JsonValue.Create v :> JsonNode | None -> null)
    o[findingId] <- x
    { r with Triage = Some(o :> JsonNode) }

/// Threads: `threads.<finding id>` is an array of `{author, at, message}`. A threads value that is not an object
/// (the empty array a fresh round carries) holds no thread yet.
let private threadsObject (r: Round) : JsonObject =
    match r.Threads with
    | Some(:? JsonObject as o) -> o
    | _ -> JsonObject()

let threadOf (r: Round) (findingId: string) : Message list =
    match (threadsObject r)[findingId] with
    | :? JsonArray as a ->
        a |> Seq.choose (fun n -> match n with :? JsonObject as m -> Some { Author = str m "author"; At = str m "at"; Text = str m "message" } | _ -> None) |> List.ofSeq
    | _ -> []

let addThreadMessage (r: Round) (findingId: string) (m: Message) : Round =
    let o = (threadsObject r).DeepClone().AsObject()
    let arr =
        match o[findingId] with
        | :? JsonArray as a -> a
        | _ -> JsonArray()
    let x = JsonObject()
    x["author"] <- JsonValue.Create m.Author
    x["at"] <- JsonValue.Create m.At
    x["message"] <- JsonValue.Create m.Text
    arr.Add x
    o[findingId] <- arr
    { r with Threads = Some(o :> JsonNode) }

/// A point rejected by the human in some session of the feature.
type RejectedPoint =
    { Session: string
      Round: int
      FindingId: string
      File: string
      Line: int
      Claim: string
      Reason: string }

/// Rejected points of a feature, over every session's review rounds under `_code_agent/`. Structured data only:
/// a rejection recorded in `triage` with its finding; no judgement. Oldest first.
let rejectedPoints (project: string) (feature: string) : RejectedPoint list =
    let root = Path.Combine(project, "_code_agent")
    if not (Directory.Exists root) then
        []
    else
        [ for d in Directory.GetDirectories root |> Array.sort do
            let session = Path.GetFileName d
            for n in (try rounds project session with _ -> []) do
                match readRound project session n with
                | Ok r when r.Feature = Some feature ->
                    for kv in triageOf r do
                        match kv.Value.Decision, kv.Value.Reason, r.Findings |> List.tryFind (fun f -> f.Id = kv.Key) with
                        | "reject", Some reason, Some f ->
                            yield { Session = session; Round = n; FindingId = f.Id; File = f.File; Line = f.Line; Claim = f.Claim; Reason = reason }
                        | _ -> ()
                | _ -> () ]

// ---------------------------------------------------------------------------
// Diff locations
// ---------------------------------------------------------------------------

let private normPath (p: string) : string =
    let p = p.Trim().Replace('\\', '/')
    if p.StartsWith("./", StringComparison.Ordinal) then p.Substring 2 else p

/// Lines a finding may point at, per file: the new-side lines of every hunk (added and context lines), and the
/// old-side lines of a deleted file. Read from a unified diff.
let diffLocations (diff: string) : Map<string, Set<int>> =
    let hunk = Text.RegularExpressions.Regex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")
    let mutable map: Map<string, Set<int>> = Map.empty
    let mutable oldFile = ""
    let mutable file: string option = None
    let mutable deleted = false
    let mutable oldLine = 0
    let mutable newLine = 0
    let mutable inHunk = false
    let add (f: string) (n: int) =
        map <- map |> Map.add f (defaultArg (Map.tryFind f map) Set.empty |> Set.add n)
    let stripPrefix (p: string) =
        if p.StartsWith("a/", StringComparison.Ordinal) || p.StartsWith("b/", StringComparison.Ordinal) then p.Substring 2 else p
    for raw in diff.Replace("\r\n", "\n").Split('\n') do
        if raw.StartsWith("diff --git ", StringComparison.Ordinal) then
            inHunk <- false
            file <- None
            deleted <- false
        elif not inHunk && raw.StartsWith("--- ", StringComparison.Ordinal) then
            oldFile <- raw.Substring 4 |> fun s -> s.Split('\t').[0] |> stripPrefix
        elif not inHunk && raw.StartsWith("+++ ", StringComparison.Ordinal) then
            let p = raw.Substring 4 |> fun s -> s.Split('\t').[0]
            if p = "/dev/null" then
                deleted <- true
                file <- Some(normPath oldFile)
            else
                file <- Some(normPath (stripPrefix p))
        else
            let m = hunk.Match raw
            if m.Success then
                inHunk <- true
                oldLine <- int m.Groups[1].Value
                newLine <- int m.Groups[2].Value
            elif inHunk && file.IsSome then
                let f = file.Value
                if raw.StartsWith("+", StringComparison.Ordinal) then
                    if not deleted then add f newLine
                    newLine <- newLine + 1
                elif raw.StartsWith("-", StringComparison.Ordinal) then
                    if deleted then add f oldLine
                    oldLine <- oldLine + 1
                elif raw.StartsWith(" ", StringComparison.Ordinal) then
                    if not deleted then add f newLine
                    oldLine <- oldLine + 1
                    newLine <- newLine + 1
    map

/// What a patch line `diff --git` names: both sides are the same file, since no package looks for renames. Git writes a name
/// with a control character, a quote or a backslash in quotes, and without `core.quotepath=false` one with other letters too.
let private nameIn (header: string) : string =
    let unquoted (s: string) =
        if not (s.StartsWith '"' && s.EndsWith '"' && s.Length > 1) then s
        else
            let bytes = Collections.Generic.List<byte>()
            let plain (c: string) = bytes.AddRange(Text.Encoding.UTF8.GetBytes c)
            let rec go (i: int) =
                if i < s.Length - 1 then
                    match s[i] with
                    | '\\' when i + 3 < s.Length && s[i + 1] >= '0' && s[i + 1] <= '3' ->
                        bytes.Add(Convert.ToByte(s.Substring(i + 1, 3), 8))
                        go (i + 4)
                    | '\\' ->
                        plain (match s[i + 1] with 'a' -> "\a" | 'b' -> "\b" | 't' -> "\t" | 'n' -> "\n" | 'v' -> "\v" | 'f' -> "\f" | 'r' -> "\r" | c -> string c)
                        go (i + 2)
                    | c when Char.IsHighSurrogate c && i + 1 < s.Length ->
                        plain (s.Substring(i, 2))
                        go (i + 2)
                    | c ->
                        plain (string c)
                        go (i + 1)
            go 1
            Text.Encoding.UTF8.GetString(bytes.ToArray())
    let both = header.Substring "diff --git ".Length
    let half = both.Length / 2
    if both.Length % 2 = 0 || both[half] <> ' ' then ""
    else
        let a, b = unquoted (both.Substring(0, half)), unquoted (both.Substring(half + 1))
        if a.StartsWith("a/", StringComparison.Ordinal) && b.StartsWith("b/", StringComparison.Ordinal) && a.Substring 2 = b.Substring 2 then a.Substring 2
        elif a = b then a // diff.noprefix
        else ""

/// The pieces of a patch that begin with `diff --git`. A line of a file begins with a blank, a sign or a backslash there, never so.
let pieces (patch: string) : string list =
    let from =
        [ if patch.StartsWith("diff --git ", StringComparison.Ordinal) then 0
          let mutable i = patch.IndexOf("\ndiff --git ", StringComparison.Ordinal)
          while i >= 0 do
              i + 1
              i <- patch.IndexOf("\ndiff --git ", i + 1, StringComparison.Ordinal) ]
    if from.IsEmpty then [] else List.map2 (fun (a: int) (b: int) -> patch.Substring(a, b - a)) from (from.Tail @ [ patch.Length ])

let firstLine (piece: string) : string = match piece.IndexOf '\n' with -1 -> piece | e -> piece.Substring(0, e)

/// The change of each file of a patch. A file that became another kind of thing (a link, say) has two pieces.
let sectionsOf (patch: string) : Map<string, string> =
    pieces patch |> List.groupBy (firstLine >> nameIn) |> List.map (fun (path, of') -> path, String.Join("", of')) |> Map.ofList

// ---------------------------------------------------------------------------
// Findings
// ---------------------------------------------------------------------------

type FindingInput =
    { Location: string
      Severity: string
      Claim: string
      Evidence: string
      Suggest: string }

/// `file:line` split at the last colon.
let parseLocation (s: string) : (string * int) option =
    let s = (if isNull s then "" else s).Trim()
    let i = s.LastIndexOf ':'
    if i <= 0 then
        None
    else
        match Int32.TryParse(s.Substring(i + 1)) with
        | true, n when n > 0 -> Some(normPath (s.Substring(0, i)), n)
        | _ -> None

/// Every reason a finding is refused, in a fixed order (empty list: valid). Pure.
let validate (locations: Map<string, Set<int>>) (minorCap: int) (existing: Finding list) (input: FindingInput) : string list =
    let blank (s: string) = String.IsNullOrWhiteSpace s
    let reasons = ResizeArray<string>()
    match (if blank input.Location then None else parseLocation input.Location) with
    | None -> reasons.Add "no_location: a finding needs file:line (for example src/a.fs:12)"
    | Some(f, n) ->
        match Map.tryFind f locations with
        | None -> reasons.Add $"location_not_in_diff: {f} is not in the diff of this round"
        | Some lines when not (lines.Contains n) -> reasons.Add $"location_not_in_diff: line {n} of {f} is not in the diff of this round"
        | Some _ -> ()
    if blank input.Severity || not (List.contains (input.Severity.Trim()) severities) then
        reasons.Add("unknown_severity: '" + input.Severity + "' (use blocker | major | minor | question)")
    if blank input.Claim then reasons.Add "no_claim: a finding needs a claim"
    if blank input.Evidence then reasons.Add "no_evidence: a finding needs evidence (what you read or ran that shows the claim)"
    if blank input.Suggest then reasons.Add "no_suggested_change: a finding needs a suggested change"
    if input.Severity.Trim() = "minor" then
        let minors = existing |> List.filter (fun f -> f.Severity = "minor") |> List.length
        if minors >= minorCap then
            reasons.Add $"minor_cap_reached: {minors} minor findings already stored, the cap is {minorCap}; merge or drop minor points"
    List.ofSeq reasons

/// Validate and store one finding in a round. Nothing is stored when it is refused.
let addFinding (project: string) (session: string) (round: int) (now: DateTime) (input: FindingInput) : Result<Finding, string list> =
    match readRound project session round with
    | Error e -> Error [ e ]
    | Ok r ->
        let feature = r.Feature |> Option.orElse (Memory.currentFeature project None)
        let dp = diffPath project session round
        let locations = if File.Exists dp then diffLocations (File.ReadAllText dp) else Map.empty
        match validate locations r.MinorCap r.Findings input with
        | [] ->
            let file, line = (parseLocation input.Location).Value
            let f =
                { Id = "F" + (r.Findings.Length + 1).ToString("000")
                  File = file
                  Line = line
                  Severity = input.Severity.Trim()
                  Claim = input.Claim.Trim()
                  Evidence = input.Evidence.Trim()
                  Suggest = input.Suggest.Trim()
                  At = Runs.utcStamp now
                  PrevRejected = None }
            let prev =
                match feature with
                | Some feat ->
                    let key = normClaim f.Claim
                    rejectedPoints project feat
                    |> List.tryFind (fun p -> p.File = f.File && normClaim p.Claim = key)
                    |> Option.map (fun p -> { Reason = p.Reason; From = $"{p.Session} round {p.Round} {p.FindingId}" })
                | None -> None
            let f = { f with PrevRejected = prev }
            writeRound project session { r with Findings = r.Findings @ [ f ] }
            Ok f
        | reasons -> Error reasons

// ---------------------------------------------------------------------------
// Verdict (spec 017 FR-008, SC-003; tasks T019, T036)
// ---------------------------------------------------------------------------

/// The human's verdict of one round, stored as `round-<n>/verdict.json`. Written only by the tool: from arv's verdict
/// (source `arv`) or by `review verdict approved|changes_requested` (source `cli`). Once per round.
type VerdictRecord =
    { Verdict: string // approved | changes_requested | unread (an answer by file that ends no round)
      Source: string // arv | cli
      ReviewId: string
      Round: int
      ArvReview: string option
      ArvRound: int option
      /// The commit the work tree was at when the verdict was recorded; a re-review diffs from here (FR-009).
      Head: string
      At: string }

/// What a verdict for a whole round can be.
let verdictValues = [ "approved"; "changes_requested" ]

let verdictPath (project: string) (session: string) (round: int) : string = Path.Combine(roundDir project session round, "verdict.json")

let private verdictToJson (v: VerdictRecord) : JsonObject =
    let o = JsonObject()
    o["verdict"] <- JsonValue.Create v.Verdict
    o["source"] <- JsonValue.Create v.Source
    o["review_id"] <- JsonValue.Create v.ReviewId
    o["round"] <- JsonValue.Create v.Round
    o["arv_review"] <- (match v.ArvReview with Some a -> JsonValue.Create a :> JsonNode | None -> null)
    o["arv_round"] <- (match v.ArvRound with Some a -> JsonValue.Create a :> JsonNode | None -> null)
    o["head"] <- JsonValue.Create v.Head
    o["at"] <- JsonValue.Create v.At
    o

/// `unread` is a verdict only of the files that are, and nothing else is one while a file is unread: such a file was made by no
/// answer, and a reader must not take it for an approval.
let private isVerdict (o: JsonObject) : bool =
    let parts, comments = ReviewAnswer.from o
    let v = str o "verdict"
    if v = ReviewAnswer.unread || parts |> List.exists (fun p -> p.State = ReviewAnswer.unread) then ReviewAnswer.verdictOf parts comments = v
    else List.contains v verdictValues

/// What the verdict file of a round says of itself. None: no file, or a file that is not a verdict.
let private inFile (project: string) (session: string) (round: int) : (VerdictRecord * JsonObject) option =
    let path = verdictPath project session round
    if not (File.Exists path) then
        None
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o when isVerdict o ->
                Some(
                    { Verdict = str o "verdict"
                      Source = str o "source"
                      ReviewId = str o "review_id"
                      Round = int' o "round"
                      ArvReview = (match str o "arv_review" with "" -> None | s -> Some s)
                      ArvRound = (match int' o "arv_round" with 0 -> None | n -> Some n)
                      Head = str o "head"
                      At = str o "at" },
                    o)
            | _ -> None
        with _ -> None

let private withHeads (heads: (string * string) list) (o: JsonObject) : JsonObject =
    if not heads.IsEmpty then
        // A list: gitleaks reads `"shop-api": "<commit>"` as an API key. Older builds wrote it like that.
        let list = JsonArray()
        for (path, commit) in heads do
            let one = JsonObject()
            one["path"] <- JsonValue.Create path
            one["head"] <- JsonValue.Create commit
            list.Add one
        o["repo_heads"] <- list
    o

/// Spec 022: the answer to one file of a round, and what the human wrote about one.
type PartAnswer = ReviewAnswer.PartAnswer
type Comment = ReviewAnswer.Comment

/// An answer given file by file. The verdict of the round follows from it.
type Answer =
    { Parts: PartAnswer list
      Comments: Comment list
      /// `chat` | `terminal` | `ssh_key` (signed in a terminal)
      Origin: string
      /// `human-attested` | `GateRecords.senderUnknown` | `unattested`
      Attestation: string
      /// The engine run the session was in; "" when there is none.
      EngineRun: string }

let private answerInto (a: Answer) (o: JsonObject) : JsonObject =
    o["origin"] <- JsonValue.Create a.Origin
    o["attestation"] <- JsonValue.Create a.Attestation
    o["engine_run"] <- JsonValue.Create a.EngineRun
    ReviewAnswer.into a.Parts a.Comments o
    o

let saysSigned (v: VerdictRecord) : bool = List.contains v.Source [ "ssh_key"; "passkey" ]

/// What the human said about round `r`: the record that holds, out of all that this computer has for it, and what its signature is
/// worth. The gate, the push, the queue, the hub and the next round go by this one, and the verdict file is a copy that must agree.
let recordOf (project: string) (session: string) (r: Round) : (GateRecords.Decision * GateRecords.Signature) option =
    GateRecords.readAll project |> fst |> GateRecords.answersTo session r.ReviewId r.Round |> GateRecords.standing

/// Why the answer to a round does not count.
type Fault =
    /// The verdict file is not there, and a decision record holds the answer.
    | Lost
    /// There is a verdict file, and it holds no verdict.
    | NotReadable
    /// The verdict file and the decision record say two things.
    | Differs
    /// It is of another round, or signed with a signature that is not valid.
    | NotOfThisRound

/// An answer that does not count. `File`: what the verdict file says. `Record`: the record that holds, when there is one.
type CountsNot = { Fault: Fault; Why: string; File: VerdictRecord option; Record: (GateRecords.Decision * GateRecords.Signature) option }

/// Where a round stands with its answer.
type State =
    | NotAnswered
    | Counts of (VerdictRecord * JsonObject) * GateRecords.Signature
    | DoesNotCount of CountsNot

/// What the verdict file of round `r` is worth. Any program can write it, so it counts only as far as it says what the record of the
/// round says (`recordOf`): which round, which engine run, how it was given, the verdict, every file and every comment. Without a
/// record it counts as an answer nobody signed: a round of an older `reins` has none.
let private judged (project: string) (r: Round) (record: (GateRecords.Decision * GateRecords.Signature) option) (v: VerdictRecord, o: JsonObject) : State =
    let not' (fault: Fault) (why: string) = DoesNotCount { Fault = fault; Why = why; File = Some v; Record = record }
    if v.ReviewId <> r.ReviewId || v.Round <> r.Round then
        not' NotOfThisRound $"it names round {v.Round} of review '{Proof.visible v.ReviewId}', and this is round {r.Round} of review '{r.ReviewId}'"
    else
        let notRead = GateRecords.readAll project |> snd
        // the names come from the folder, and any program can write there
        let unread = $"""not readable: {String.Join(", ", notRead |> List.truncate 3 |> List.map Proof.visible)}{(if notRead.Length > 3 then $" and {notRead.Length - 3} more" else "")}"""
        match record with
        | None when not (saysSigned v) -> Counts((v, o), GateRecords.Unsigned)
        | None when notRead.IsEmpty -> not' NotOfThisRound "no decision record holds an answer to this round"
        | None -> Counts((v, o), GateRecords.NotChecked $"no decision record that can be read holds an answer to this round; {unread}")
        | Some(d, signature) ->
            // a comment that looked like a secret is another one in the record
            let answerIn (o: JsonObject) = let parts, comments = ReviewAnswer.from o in parts, (if d.ReasonRedacted then [] else comments)
            let here, recorded = answerIn o, answerIn d.Review.Value
            let text (verdict: string) (parts, comments) = String.Join("\n", ReviewAnswer.lines r.Round verdict parts comments |> List.map Proof.visible)
            let changed = Proof.changedLines (text d.Answer recorded) (text v.Verdict here)
            let named (s: string) = if s = "" then "none" else Proof.visible s
            let differences =
                [ for what, file, record in
                      [ "how it was given", v.Source, d.Source
                        "how it was given", (if o.ContainsKey "origin" then str o "origin" else d.Source), d.Source
                        "the proof", (if o.ContainsKey "attestation" then str o "attestation" else d.Attestation), d.Attestation
                        "the engine run", str o "engine_run", d.EngineRun ] do
                      if file <> record then $"{what}: {named file} in the file, {named record} in the record"
                  for l in changed do
                      if l.StartsWith("was: ", StringComparison.Ordinal) then "only in the record: " + l.Substring 5
                      elif l.StartsWith("now: ", StringComparison.Ordinal) then "only in the file: " + l.Substring 5
                      else l
                  // the lines do not tell everything apart: not the order, and not a file that holds what no answer can
                  if changed.IsEmpty && here <> recorded then "the same lines, put together in another way" ]
                |> List.distinct
            match signature with
            | GateRecords.NotValid why when differences.IsEmpty -> not' NotOfThisRound $"its decision record does not hold: {why}"
            | _ when differences.IsEmpty -> Counts((v, o), signature)
            | _ ->
                // whoever wrote the file chose its length
                let text = String.Join("; ", differences)
                not' Differs ((if text.Length > 800 then text.Substring(0, 800) + " and more" else text) + (if notRead.IsEmpty then "" else "; " + unread))

/// Where a round stands: not answered, answered, or answered and that counts for nothing. The one place that decides it, from the
/// verdict file and the decision records. No verdict file alone does not mean that nobody answered: a write can fail and a file
/// can get lost, and to take that for "not answered" would bring back what the human said before it.
let stateOf (project: string) (session: string) (round: int) : State =
    let path = verdictPath project session round
    let once () =
        let not' (record: (GateRecords.Decision * GateRecords.Signature) option) (fault: Fault) (why: string) = DoesNotCount { Fault = fault; Why = why; File = None; Record = record }
        match inFile project session round, readRound project session round with
        | None, Error _ when not (File.Exists(roundPath project session round)) -> NotAnswered
        | file, Error e -> DoesNotCount { Fault = NotOfThisRound; Why = $"the state of round {round} cannot be read: {e}"; File = Option.map fst file; Record = None }
        | file, Ok r ->
            let record = recordOf project session r
            let held (d: GateRecords.Decision, s: GateRecords.Signature) = $"its decision record {Proof.visible d.Id} holds the answer {Proof.visible d.Answer} of {Proof.visible d.At} ({Proof.visible (GateRecords.wayText s d)})"
            match file, record with
            | Some file, _ -> judged project r record file
            | None, _ when File.Exists path -> not' record NotReadable (match record with Some x -> held x | None -> "no decision record says what the answer was")
            | None, Some x -> not' record Lost (held x)
            | None, None -> NotAnswered
    match once () with
    | DoesNotCount _ as first ->
        // an answer can be stored right now, and its record comes before the file
        let being () = Runs.isHeld (Path.Combine(roundDir project session round, "verdict.lock"))
        let mutable waited = 0
        while waited < 200 && being () do
            Threading.Thread.Sleep 10
            waited <- waited + 1
        if GateRecords.readAnew project || waited > 0 then once () else first
    | x -> x

/// The answer to a round, when there is one that does not count.
let private faulty (project: string) (session: string) (round: int) : CountsNot option = match stateOf project session round with DoesNotCount x -> Some x | _ -> None

/// What the signature under the verdict of a round is worth; `NotValid` whenever an answer does not count, and `Unsigned` also when
/// there is none.
let signature (project: string) (session: string) (round: int) : GateRecords.Signature =
    match stateOf project session round with
    | NotAnswered -> GateRecords.Unsigned
    | Counts(_, s) -> s
    | DoesNotCount x -> GateRecords.NotValid x.Why

/// The verdict file, when the answer counts. One whose signature could not be checked counts.
let private counted (project: string) (session: string) (round: int) : (VerdictRecord * JsonObject) option =
    match stateOf project session round with Counts(file, _) -> Some file | _ -> None

/// What the verdict file of a round says, whatever its signature is worth.
let readVerdictFile (project: string) (session: string) (round: int) : VerdictRecord option = inFile project session round |> Option.map fst

/// The verdict of a round. None: not answered, or the answer does not count. Who has to tell these two apart asks `stateOf`.
let readVerdict (project: string) (session: string) (round: int) : VerdictRecord option = counted project session round |> Option.map fst

/// The answer by file of a round. None: no verdict that counts, one for the whole round, or a file that does not hold what it should.
let readAnswer (project: string) (session: string) (round: int) : Answer option =
    counted project session round
    |> Option.bind (fun (_, o) ->
        match ReviewAnswer.from o with
        | [], _ -> None
        | parts, comments -> Some { Parts = parts; Comments = comments; Origin = str o "origin"; Attestation = str o "attestation"; EngineRun = str o "engine_run" })

/// When the answer was given that this one goes on from; "" for the first answer of a round.
let wentOnFrom (project: string) (session: string) (round: int) : string =
    try match JsonNode.Parse(File.ReadAllText(verdictPath project session round)) with :? JsonObject as o -> str o "after" | _ -> "" with _ -> ""

/// `3 files are unread (4 src/a.cs, 7 src/b.cs, ...)`
let unreadText (files: PartAnswer list) : string =
    let names = files |> List.truncate 5 |> List.map (fun p -> $"{p.Number} {HandoffRules.oneLine p.Path}")
    let more = if files.Length > names.Length then $" and {files.Length - names.Length} more" else ""
    (if files.Length = 1 then "1 file is" else $"{files.Length} files are") + $""" unread ({String.Join(", ", names)}{more})"""

/// Where a verdict that counts came from, for a reader.
let sourceShown (project: string) (session: string) (v: VerdictRecord) : string =
    if (signature project session v.Round).IsNotChecked then "signature_not_checked" else v.Source

/// Makes room for a new answer when the verdict file does not count (`readVerdict`) or is none. It is kept beside, under another name.
let setAside (project: string) (session: string) (round: int) : unit =
    if File.Exists(verdictPath project session round) && (counted project session round).IsNone then
        let beside (i: int) = Path.Combine(roundDir project session round, $"verdict-not-valid-{i}.json")
        let free = Seq.initInfinite (fun i -> beside (i + 1)) |> Seq.find (File.Exists >> not)
        PathSafety.SafeFile.Move(verdictPath project session round, free)

/// The key of the run that fixes one repo after a round.
let fixKey (round: int) (repo: string) : string = $"review-fix-{round}" + (if repo = "" then "" else "__" + repo)

/// A fix of this round was given out, so a new answer to it would give out nothing.
let fixGivenOut (project: string) (session: string) (round: int) : bool =
    fst (Runs.listRuns (Runs.sessionDir project session)) |> List.exists (fun r -> r.Key = fixKey round "" || r.Key.StartsWith(fixKey round "" + "__", StringComparison.Ordinal))

/// What is wrong with a verdict of another round or signature, before the reason.
let private claims (x: CountsNot) : string = if x.File |> Option.exists saysSigned then "says it is signed, and the signature is not valid" else "is not one of this round"

/// Why the answer to a round does not count, in a few words after "a verdict". None: it counts, or there is none.
let whyNotCounted (project: string) (session: string) (round: int) : string option =
    faulty project session round
    |> Option.map (fun x ->
        match x.Fault with
        | Lost -> "whose file is not there"
        | NotReadable -> "whose file cannot be read"
        | Differs -> "that does not agree with its decision record"
        | NotOfThisRound -> "that " + claims x)

/// What is wrong with the answer to a round, as a word for the page and `--json` ("" when it counts or there is none), and why.
let problemOf (project: string) (session: string) (round: int) : string * string =
    match stateOf project session round with
    | DoesNotCount x -> (match x.Fault with Lost -> "verdict_lost" | NotReadable -> "verdict_not_readable" | Differs -> "not_as_recorded" | NotOfThisRound -> "signature_not_valid"), x.Why
    | Counts(_, GateRecords.NotChecked why) -> "signature_not_checked", why
    | _ -> "", ""

/// The engine run a session is in, from its state.json; "" when there is none.
let engineRunOf (project: string) (session: string) : string =
    try
        match JsonNode.Parse(File.ReadAllText(Path.Combine(Runs.sessionDir project session, "state.json"))) with
        | :? JsonObject as o -> (match o["workflow"] with :? JsonObject as wf -> str wf "run_id" | _ -> "")
        | _ -> ""
    with _ -> ""

/// The command that makes the verdict file again from the record of the answer, when that record proves whose answer it is. None
/// also when it is refused: the answer counts as it is, is from an earlier run, or a fix of it was given out.
let fromRecordCommand (project: string) (session: string) (round: int) : string option =
    match faulty project session round |> Option.bind (fun x -> x.Record) with
    | Some(d, GateRecords.Valid _) when d.EngineRun = engineRunOf project session && not (fixGivenOut project session round) -> Some $"reins review answer {session} --from-record"
    | _ -> None

/// The answer that does not count was given in an earlier engine run of the session.
let private ofEarlierRun (project: string) (session: string) (x: CountsNot) : bool =
    match x.Record with Some(d, _) -> d.EngineRun <> "" && d.EngineRun <> engineRunOf project session | None -> false

/// The human answers a new round, since this one takes no answer that would do anything: why, or None.
let newRoundOnly (project: string) (session: string) (round: int) : string option =
    match faulty project session round with
    | Some x when ofEarlierRun project session x -> Some "It was given in an earlier run of this session"
    | Some _ when fixGivenOut project session round -> Some "A fix of it was given out already"
    | _ -> None

/// What the human is told of an answer that does not count, with `how` to answer it again. None: there is none.
let notCountedWith (how: string) (project: string) (session: string) (round: int) : string option =
    faulty project session round
    |> Option.map (fun x ->
        let again (the: string) = $"{the} human answers round {round} again{how}; the approvals and remarks of round {round} must be given again"
        let next =
            match newRoundOnly project session round, fromRecordCommand project session round with
            | Some why, _ -> $"{why}, so the human answers a new round: reins review open {session}"
            | None, Some back -> $"The record of the signed answer is there, and the human puts that answer back in a terminal: {back}. Or " + again "the"
            | None, None -> again "The"
        let either = "That can be a write that failed or an edit"
        match x.Fault with
        | Lost -> $"the verdict file of round {round} is not there, and {x.Why}. The round is answered, and without the file that answer does not count. {either}. {next}"
        | NotReadable -> $"the verdict file of round {round} cannot be read, so the answer does not count; {x.Why}. {either}. {next}"
        | Differs -> $"the verdict file of round {round} and its decision record do not agree, so it does not count: {x.Why}. {either}. {next}"
        | NotOfThisRound -> $"round {round} has a verdict that {claims x}, so it does not count: {x.Why}. {next}")

let notCounted = notCountedWith ""

/// An answer that was stored right now, read back: why it does not count. None: it does.
let storedFault (project: string) (session: string) (round: int) : string option =
    match stateOf project session round with
    | Counts _ -> None
    | _ -> notCounted project session round |> Option.orElse (Some $"the verdict file of round {round} is not there")

/// Why an answer that comes by `origin` without a signature is not stored for round `r`: the round has one with a signature, or, for
/// one from a terminal, one from the chat. Else whoever deletes the verdict file could answer in the place of the human; and the chat
/// takes no place of a signature, since a record that names the chat proves nothing by itself.
let provenBefore (origin: string) (project: string) (session: string) (r: Round) : string option =
    let signature = GateRecords.signatures ()
    let how (d: GateRecords.Decision) =
        match signature d with
        | GateRecords.Valid key -> Some($"signed with {Proof.visible key}", "")
        | GateRecords.NotChecked _ -> Some("signed", "")
        | GateRecords.Unsigned when origin <> "chat" && d.Source = "chat" && GateRecords.isAttested d.Attestation -> Some("given in the chat", ", or answer in the chat of the session")
        | _ -> None
    match GateRecords.readAll project |> fst |> GateRecords.answersTo session r.ReviewId r.Round |> List.rev |> List.tryPick (fun d -> how d |> Option.map (fun how -> d, how)) with
    | None -> None
    | Some(d, (how, orChat)) ->
        let command = if origin = "chat" then $"in a terminal: reins review answer {session} --round {r.Round} --file FILE --sign" else "the same command with --sign"
        Some $"round {r.Round} has an answer that was {how} ({Proof.visible d.Answer}, {Proof.visible d.Id}), and one without a proof does not take its place. Sign it ({command}){orChat}; or open a new round, which takes any answer: reins review open {session}"

/// What a command for an answer to round `r` in a terminal needs so that it is not refused: ` --sign`, or nothing.
let signWord (project: string) (session: string) (r: Round) : string = if (provenBefore "terminal" project session r).IsSome then " --sign" else ""

/// The command for a verdict for the whole round, which the human runs in a terminal.
let wholeCommand (project: string) (session: string) (r: Round) : string = $"reins review verdict {session} approved|changes_requested{signWord project session r}"

/// The verdict of round `round` was given in an earlier engine run of the session. A verdict of an older build does not say
/// its run, and then this is false.
let fromEarlierRun (project: string) (session: string) (round: int) : bool =
    match stateOf project session round with
    | Counts((_, o), _) -> (match str o "engine_run" with "" -> false | run -> run <> engineRunOf project session)
    | DoesNotCount x -> ofEarlierRun project session x
    | NotAnswered -> false

/// The verdict that ends a round. An answer with files that are unread ends none: the human answers the same round again. Only in
/// the same run: a new one starts a new review, and takes over no approval of the one before.
let settled (project: string) (session: string) (round: int) : VerdictRecord option =
    readVerdict project session round |> Option.filter (fun v -> v.Verdict <> ReviewAnswer.unread || fromEarlierRun project session round)

/// The files that are unread in the answer to a round, when that answer left it open.
let unreadIn (project: string) (session: string) (round: int) : PartAnswer list =
    match readAnswer project session round with
    | Some a when (settled project session round).IsNone -> a.Parts |> List.filter (fun p -> p.State = ReviewAnswer.unread)
    | _ -> []

/// The rounds before `before` that somebody answered, the newest first, each with its verdict or why that counts for nothing. Who
/// looks for the last answer stops at such a round: to pass it over would bring back what was said before it.
let private answersBefore (project: string) (session: string) (before: int) : (int * Result<VerdictRecord, string>) seq =
    rounds project session
    |> List.filter (fun n -> n < before)
    |> List.rev
    |> Seq.choose (fun n ->
        match stateOf project session n with
        | NotAnswered -> None
        | Counts((v, _), _) -> Some(n, Ok v)
        | DoesNotCount x ->
            let what =
                match x.Fault with
                | Lost -> "its verdict file is not there, and "
                | NotReadable -> "its verdict file cannot be read; "
                | Differs -> "its verdict file and its decision record do not agree: "
                | NotOfThisRound -> $"it {claims x}: "
            Some(n, Error(what + x.Why)))

/// The newest verdict before round `before`, when it was given file by file in this engine run. A verdict for a whole round in
/// between ends what was approved by file before it, and a new engine run starts a new review.
let answeredBefore (project: string) (session: string) (before: int) : (Round * Answer) option =
    match Seq.tryHead (answersBefore project session before) with
    | Some(n, Ok _) ->
        match readRound project session n, readAnswer project session n with
        | Ok r, Some a when a.EngineRun = engineRunOf project session -> Some(r, a)
        | _ -> None
    | _ -> None

/// What the human is told in round `before` when the newest answer before it counts for nothing.
let notCountedBefore (project: string) (session: string) (before: int) : string option =
    match Seq.tryHead (answersBefore project session before) with
    | Some(n, Error why) -> Some $"the answer to round {n} does not count: {why}. So round {before} takes over nothing that was approved or asked for before it, and nothing is compared with it"
    | _ -> None

/// The round the human answered last before `before`, by file or as a whole, in this engine run. Error: that answer counts for
/// nothing, or its round cannot be read. None: there is none.
let lastAnswer (project: string) (session: string) (before: int) : Result<Round, string> option =
    match Seq.tryHead (answersBefore project session before) with
    | None -> None
    | Some(n, Error why) -> Some(Error $"the answer to round {n} does not count: {why}")
    | Some(n, Ok _) when fromEarlierRun project session n -> None
    | Some(n, Ok _) -> Some(readRound project session n)

/// The round whose start the next package keeps: the one answered last, when it was answered file by file.
let sameStart (project: string) (session: string) : Round option = answeredBefore project session Int32.MaxValue |> Option.map fst

/// The verdict file as it is, to know it again. "" when there is none.
let verdictFile (project: string) (session: string) (round: int) : string =
    try Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes(verdictPath project session round))) with _ -> ""

let answeredMeanwhile = "the round got another answer meanwhile, and nothing of this one was stored; look at the files again"

/// Store the verdict of a round. Refused when the round has no state, or already has a verdict file (once per round,
/// FR-008); all of it happens under a lock, and the file is created exclusively, so two writers cannot both succeed. `first`: what
/// is written before the verdict that makes it count, when nothing else speaks against the answer. `over`: the `verdictFile` of an answer with
/// unread files, which the new answer goes on from and takes the place of; it is refused when there is another one now.
/// `heads`: with a repo table, the commit each repo had in the round (path, commit; "" is the workspace itself). Not the one
/// at the time of the verdict: a commit made in between was not in the package, so the next one must show it.
let writeAnswerAfter (first: unit -> Result<unit, string>) (over: string) (answer: Answer option) (heads: (string * string) list) (project: string) (session: string) (v: VerdictRecord) : Result<unit, string> =
    if not (List.contains v.Verdict verdictValues || (v.Verdict = ReviewAnswer.unread && answer.IsSome)) then
        Error $"verdict must be approved or changes_requested, got '{v.Verdict}'"
    elif not (File.Exists(roundPath project session v.Round)) then
        Error $"no review round {v.Round} for session '{session}' (run: reins review open {session})"
    else
        let path = verdictPath project session v.Round
        let bytes (after: string) =
            let o = withHeads heads (verdictToJson v) |> (match answer with Some a -> answerInto a | None -> id)
            (match engineRunOf project session with "" -> () | run -> o["engine_run"] <- JsonValue.Create run)
            if after <> "" then o["after"] <- JsonValue.Create after
            Text.UTF8Encoding(false).GetBytes(o.ToJsonString(PipelineHome.jsonOptions) + "\n")
        let folder = roundDir project session v.Round
        let store () =
            if over <> "" then
                match inFile project session v.Round with
                | Some(old, _) when old.Verdict = ReviewAnswer.unread && verdictFile project session v.Round = over ->
                    first ()
                    |> Result.map (fun () ->
                        // the old answer is there until the new one is there whole
                        let part = $"{path}.{Guid.NewGuid():N}.tmp"
                        PathSafety.SafeFile.WriteAllBytes(part, bytes old.At)
                        PathSafety.SafeFile.Move(part, path, true))
                | _ -> Error answeredMeanwhile
            elif File.Exists path then
                Error $"round {v.Round} already has a verdict ({path}); a verdict is given once per round. Open a new round with: reins review open {session}"
            else first () |> Result.map (fun () -> PathSafety.SafeFile.WriteNew(path, bytes ""))
        try Runs.withLockAt (Path.Combine(folder, "verdict.lock")) None folder (fun () -> DateTime.UtcNow) Runs.lockWaitMs store |> Result.bind id
        with
        | :? IOException when over = "" && File.Exists path -> Error $"round {v.Round} already has a verdict; a verdict is given once per round"
        | ex -> Error $"verdict file could not be written: {ex.Message}"

let writeAnswer (over: string) = writeAnswerAfter (fun () -> Ok()) over

let writeVerdictOf (answer: Answer option) = writeAnswer "" answer

let writeVerdictWith (heads: (string * string) list) (project: string) (session: string) (v: VerdictRecord) : Result<unit, string> = writeVerdictOf None heads project session v

let writeVerdict (project: string) (session: string) (v: VerdictRecord) : Result<unit, string> = writeVerdictWith [] project session v

/// The newest round with its verdict (None when the round has none yet).
let latestVerdict (project: string) (session: string) : (Round * VerdictRecord option) option =
    match latestRound project session with
    | Ok r -> Some(r, readVerdict project session r.Round)
    | Error _ -> None

/// The commit HEAD of the project, or None when git cannot tell.
let headCommit (project: string) : string option =
    match Tools.resolveExecutable "git" with
    | None -> None
    | Some exe ->
        match Tools.runArgvStdout exe [ "rev-parse"; "--verify"; "--quiet"; "HEAD^{commit}" ] project 30_000 with
        | Some 0, out when out.Trim() <> "" -> Some(out.Trim())
        | _ -> None

/// The `changes_requested` verdicts a re-review can start from, the last first (FR-009). [] when the newest round with a
/// verdict was approved, or its answer counts for nothing, or no round has one.
let private changesRequested (project: string) (session: string) : VerdictRecord list =
    answersBefore project session Int32.MaxValue
    |> Seq.map (snd >> Result.toOption)
    |> Seq.takeWhile (Option.exists (fun v -> v.Verdict = "changes_requested" && not (fromEarlierRun project session v.Round)))
    |> Seq.choose id
    |> List.ofSeq

/// The head of the last such round, not the commit of the verdict: what was committed in between was in no package. A round
/// without a commit in it showed nothing, so it says nothing about what came before it and is passed over.
let lastChangesRequestedHead (project: string) (session: string) : string option =
    changesRequested project session
    |> List.tryPick (fun v ->
        match readRound project session v.Round with
        | Ok r when r.Repos.IsEmpty && r.Head <> "" && r.Base = r.Head -> None
        | Ok r when r.Head <> "" -> Some r.Head
        | _ -> None)

/// The same per repo: its id, its path in that round and the commit; id and path "" are the workspace itself. The round says it and
/// not the verdict, which any program can write. Empty when the round names no repo.
let lastChangesRequestedHeads (project: string) (session: string) : (string * string * string) list =
    match List.tryHead (changesRequested project session) |> Option.map (fun v -> readRound project session v.Round) with
    | Some(Ok r) -> [ for x in r.Repos do if x.Head <> "" then x.Id, x.Path, x.Head ]
    | _ -> []

/// The round shows code of listed repos, or cannot tell for one of them whether there is any.
let changesRepos (r: Round) : bool = r.Repos |> List.exists (fun x -> x.Id <> "" && (x.Files > 0 || not x.StartKnown))

/// What a reader must know when the start of the session is not known in a repo; "" when it is.
let startWarning (x: RepoRange) : string =
    if x.StartKnown then ""
    else
        let give = if x.Id = "" then "--base REV" else $"--base {x.Id}=REV"
        $"commits made in the session may be missing: it is not known where it was when the session started; if there are any, open the review again with {give}"

/// What a reader must know when the human gave a head and the repo has more than that; "" when nothing is left out.
let partText (x: RepoRange) : string =
    match x.LeftOut with
    | None -> ""
    | Some(commits, files) -> $"only a part is shown: {commits} commit(s) and {files} file(s) after the given head are left out, so this round cannot be approved"

/// `base .. head` of one repo in a sentence.
let rangeText (x: RepoRange) : string =
    let short (commit: string) = if commit = "" then "nothing (no commit)" else commit.Substring(0, min 10 commit.Length)
    let files = if x.WorkTree then " and its uncommitted and new files" else ""
    $"{short x.Base} .. {short x.Head}{files}"
