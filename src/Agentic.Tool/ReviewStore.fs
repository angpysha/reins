module Agentic.Tool.ReviewStore

// Review state (spec 017 FR-001, FR-004, SC-001; tasks T008, T011).
// One folder per session: `<session>/review/round-<n>/` with `round.json` (review id, round, base, head, task,
// minor cap, package path, findings, and the places reserved for triage, threads and verdict that later
// increments fill), `package.md` and `diff.patch`. Written only by `agentic-tool review ...`.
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

type Round =
    { ReviewId: string
      Round: int
      Base: string
      Head: string
      Task: string option
      /// Feature directory name of the session (T016): scope of a rejected point. None when the session has no feature.
      Feature: string option
      MinorCap: int
      Package: string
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
    o["task"] <- (match r.Task with Some t -> JsonValue.Create t :> JsonNode | None -> null)
    o["feature"] <- (match r.Feature with Some t -> JsonValue.Create t :> JsonNode | None -> null)
    o["minor_cap"] <- JsonValue.Create r.MinorCap
    o["package"] <- JsonValue.Create r.Package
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
              Task = (match str o "task" with "" -> None | t -> Some t)
              Feature = (match str o "feature" with "" -> None | t -> Some t)
              MinorCap = (let c = int' o "minor_cap" in if c > 0 then c else defaultMinorCap)
              Package = str o "package"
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
        Error $"no review round {round} for session '{session}' (run: agentic-tool review open {session})"
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o -> ofJson o
            | _ -> Error $"{path} is not a JSON object"
        with ex -> Error $"{path} does not parse: {ex.Message}"

let latestRound (project: string) (session: string) : Result<Round, string> =
    match rounds project session |> List.tryLast with
    | Some n -> readRound project session n
    | None -> Error $"no review for session '{session}' (run: agentic-tool review open {session})"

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
    { Verdict: string // approved | changes_requested
      Source: string // arv | cli
      ReviewId: string
      Round: int
      ArvReview: string option
      ArvRound: int option
      /// The commit the work tree was at when the verdict was recorded; a re-review diffs from here (FR-009).
      Head: string
      At: string }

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

/// The verdict of a round. None: no file, or a file that is not a valid verdict (it never counts as one).
let readVerdict (project: string) (session: string) (round: int) : VerdictRecord option =
    let path = verdictPath project session round
    if not (File.Exists path) then
        None
    else
        try
            match JsonNode.Parse(File.ReadAllText path) with
            | :? JsonObject as o when List.contains (str o "verdict") verdictValues ->
                Some
                    { Verdict = str o "verdict"
                      Source = str o "source"
                      ReviewId = str o "review_id"
                      Round = int' o "round"
                      ArvReview = (match str o "arv_review" with "" -> None | s -> Some s)
                      ArvRound = (match int' o "arv_round" with 0 -> None | n -> Some n)
                      Head = str o "head"
                      At = str o "at" }
            | _ -> None
        with _ -> None

/// Store the verdict of a round. Refused when the round has no state, or already has a verdict file (once per round,
/// FR-008); the file is created exclusively, so two writers cannot both succeed.
let writeVerdict (project: string) (session: string) (v: VerdictRecord) : Result<unit, string> =
    if not (List.contains v.Verdict verdictValues) then
        Error $"verdict must be approved or changes_requested, got '{v.Verdict}'"
    elif not (File.Exists(roundPath project session v.Round)) then
        Error $"no review round {v.Round} for session '{session}' (run: agentic-tool review open {session})"
    else
        let path = verdictPath project session v.Round
        if File.Exists path then
            Error $"round {v.Round} already has a verdict ({path}); a verdict is given once per round. Open a new round with: agentic-tool review open {session}"
        else
            try
                use fs = PathSafety.SafeFile.CreateNewForWrite path
                let bytes = Text.UTF8Encoding(false).GetBytes((verdictToJson v).ToJsonString(PipelineHome.jsonOptions) + "\n")
                fs.Write(bytes, 0, bytes.Length)
                Ok()
            with
            | :? IOException when File.Exists path -> Error $"round {v.Round} already has a verdict; a verdict is given once per round"
            | ex -> Error $"verdict file could not be written: {ex.Message}"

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

/// The verdict a re-review starts from: the head recorded by the last `changes_requested` verdict of the session
/// (FR-009). None when the newest round with a verdict was approved, or no round has one.
let lastChangesRequestedHead (project: string) (session: string) : string option =
    rounds project session
    |> List.rev
    |> List.tryPick (fun n -> readVerdict project session n)
    |> Option.filter (fun v -> v.Verdict = "changes_requested" && v.Head <> "")
    |> Option.map (fun v -> v.Head)
