module Agentic.Tool.IssueLifecycle

// Who claims and closes the `br` issue of an implement card: `reins` (spec 011 contracts/implement-lifecycle.md, owner
// decision of 2026-12-23). `step next` claims, `step done` closes after it accepted the work, and `tasks.md` is rendered
// once per command. A tracker that is broken never stops the work: it gives a WARN and a `tracker_mirror ok:false` event.
//
// A slow tracker may cost one command `commandBudgetMs` in all; after a call that did not answer in time no other one is made. Ids,
// labels and titles are data: argument lists only, and a value that `br` or `pwsh` could read as an option is not passed.

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Agentic.Tool.RunState

/// How long one `step next` or `step done` waits for a tracker that is slow or hangs, in all.
let commandBudgetMs = 10_000

/// A call that answers within this time costs nothing of it: a batch of many cards needs many calls.
let private quickMs = 1_000

/// The tracker work of one command.
type Work =
    { Project: string
      Tracker: Runs.Tracker
      BudgetMs: int
      mutable SpentMs: int
      /// Why no further call is made.
      mutable Stopped: string option
      /// Issues claimed or closed by this command: their features are rendered at its end.
      Changed: ResizeArray<string> }

let startWithin (budgetMs: int) (project: string) (tracker: Runs.Tracker) : Work =
    { Project = project; Tracker = tracker; BudgetMs = budgetMs; SpentMs = 0; Stopped = None; Changed = ResizeArray() }

let start (project: string) (tracker: Runs.Tracker) : Work = startWithin commandBudgetMs project tracker

let remainingMs (w: Work) : int = if w.Stopped.IsSome then 0 else max 0 (w.BudgetMs - w.SpentMs)

let private charged (w: Work) (f: int -> 'a) : 'a =
    let clock = Stopwatch.StartNew()
    try f (remainingMs w)
    finally w.SpentMs <- w.SpentMs + max 0 (int clock.ElapsedMilliseconds - quickMs)

/// Run a program within what is left of the time. Error: it was not run, did not start or did not end in time, or its answer was not
/// read whole; to a `close` the exit code is the answer.
let private call (w: Work) (exe: string) (args: string list) : Result<int * string, string> =
    match w.Stopped, remainingMs w with
    | Some why, _ -> Error why
    | None, 0 -> Error $"the tracker calls before took {w.BudgetMs / 1000} s"
    | None, _ ->
        let r = charged w (Tools.runArgv exe args w.Project)
        match r.ExitCode with
        | Some 0 when r.Cut && args.Head <> "close" -> Error $"{Path.GetFileNameWithoutExtension exe} {args.Head}: {Tools.cutWords}"
        | Some code -> Ok(code, r.Output)
        | None when r.TimedOut ->
            let why = $"{Path.GetFileNameWithoutExtension exe} did not answer in time"
            w.Stopped <- Some why
            Error why
        | None -> Error(defaultArg r.StartError "the call failed")

let private br (w: Work) (args: string list) : Result<int * string, string> =
    match w.Tracker.Exe |> Option.bind Tools.resolveExecutable with
    | None ->
        let name = defaultArg w.Tracker.Exe "(none in tools.yml)"
        Error $"tracker CLI {name} not found"
    | Some exe -> call w exe args

let private field (n: JsonNode | null) (name: string) : string =
    match n with
    | :? JsonObject as o ->
        match o[name] with
        | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>()
        | _ -> ""
    | _ -> ""

let private objectsWith (name: string) (output: string) : JsonObject list =
    Runs.jsonValues output |> List.choose (function :? JsonObject as o when o.ContainsKey name -> Some o | _ -> None)

/// `br`'s error: its code, its message and the reason in its context ("" where it has none).
let private errorOf (output: string) : (string * string * string) option =
    objectsWith "error" output
    |> List.tryHead
    |> Option.map (fun o -> field o["error"] "code", field o["error"] "message", (match o["error"] with :? JsonObject as e -> field e["context"] "reason" | _ -> ""))

let private failure (verb: string) (code: int) (output: string) : string =
    match errorOf output with
    | Some(_, message, _) when message <> "" -> $"br {verb}: {HandoffRules.oneLine message}"
    | _ -> $"br {verb} exited {code}"

// ---------------------------------------------------------------------------
// Which cards
// ---------------------------------------------------------------------------

/// A diagnose run looks for the cause of a defect and changes no code: its issue is claimed, and stays open for the fix.
let isDiagnose (card: JsonObject) : bool = card["diagnose"] |> Option.ofObj |> Option.map (fun n -> n.ToString()) = Some "true"

/// Does `reins` claim the issue of this card? The role is `implement`, it has a task id, and the tracker is beads.
let applies (tracker: Runs.Tracker) (role: string) (taskId: string option) : bool =
    tracker.Type = "beads" && role = "implement" && taskId |> Option.exists (fun id -> id.Trim() <> "")

/// `Runs.mirrorTracker` within the time of the command.
let mirror (w: Work) (now: DateTime) (result: string option) (run: Runs.Run) : Runs.Run * Journal.JournalEvent list =
    charged w (fun left -> Runs.mirrorTrackerWithin left w.Tracker w.Project now result run)

// ---------------------------------------------------------------------------
// Claim
// ---------------------------------------------------------------------------

type Claim =
    | Claimed
    /// The open issues it depends on.
    | BlockedBy of string list
    | AssignedTo of string
    /// `br` could not do it or was not there: the card goes out all the same, with a WARN.
    | NotClaimed of string

let claim (w: Work) (id: string) : Claim =
    if not (Runs.isIssueId id) then NotClaimed "it has not the form of a br id"
    else
        match br w [ "update"; id; "--claim"; "--json" ] with
        | Error why -> NotClaimed why
        | Ok(0, output) ->
            w.Changed.Add id
            match Runs.jsonValues output with
            | (:? JsonArray as a) :: _ when a.Count = 1 && field a[0] "id" <> "" && field a[0] "id" <> id ->
                let whole = field a[0] "id"
                NotClaimed $"it is not a whole id: br claimed {whole} for it"
            | _ -> Claimed
        | Ok(code, output) ->
            let reason = match errorOf output with Some(_, _, r) -> r | None -> ""
            let blocked = Regex.Match(reason, @"\Acannot claim blocked issue:\s*(.+)\z", RegexOptions.Singleline)
            let assigned = Regex.Match(reason, @"\Aissue \S+ already assigned to (.+)\z", RegexOptions.Singleline)
            if blocked.Success then
                BlockedBy(blocked.Groups[1].Value.Split(',') |> Array.map (fun x -> HandoffRules.oneLine (x.Trim())) |> Array.filter (fun x -> x <> "") |> Array.toList)
            elif assigned.Success then AssignedTo(HandoffRules.oneLine (assigned.Groups[1].Value.Trim()))
            else NotClaimed(failure "update --claim" code output)

/// Every blocked issue with the open ones it depends on. Empty when `br` cannot say: the claim will tell then.
let blockedIssues (w: Work) : Map<string, string list> =
    match br w [ "blocked"; "--limit"; "0"; "--json" ] with
    | Ok(0, output) ->
        match Runs.jsonValues output with
        | (:? JsonArray as issues) :: _ ->
            [ for i in issues do
                  match i with
                  | :? JsonObject as o when field o "id" <> "" ->
                      match o["blocked_by"] with
                      | :? JsonArray as by ->
                          let ids = [ for b in by do match b with :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> HandoffRules.oneLine (v.GetValue<string>()) | _ -> () ]
                          if not ids.IsEmpty then field o "id", ids
                      | _ -> ()
                  | _ -> () ]
            |> Map.ofList
        | _ -> Map.empty
    | _ -> Map.empty

/// What the claim says about the issue, written into the run.
let recordClaim (tracker: Runs.Tracker) (now: DateTime) (c: Claim) (run: Runs.Run) : Runs.Run * Journal.JournalEvent list =
    match run.TaskId, c with
    | None, _ -> run, []
    | Some id, Claimed -> Runs.recordMirror tracker now id true (Some "in_progress") "claimed, status in_progress" run
    | Some id, NotClaimed why -> Runs.recordMirror tracker now id false None $"not claimed: {why}" run
    | Some id, (BlockedBy _ | AssignedTo _) -> Runs.recordMirror tracker now id false None "not claimed" run

// ---------------------------------------------------------------------------
// Close
// ---------------------------------------------------------------------------

type Close =
    | IsClosed
    /// Why not, and whether another try can help.
    | StillOpen of why: string * again: bool

/// Never `--force`: an issue whose blocker is open stays open.
let close (w: Work) (session: string) (key: string) (id: string) : Close =
    if not (Runs.isIssueId id) then StillOpen("it has not the form of a br id", false)
    else
        match br w [ "close"; id; $"--reason=reins accepted run {key} of session {session}"; $"--session={session}"; "--json" ] with
        | Error why -> StillOpen(why, true)
        | Ok(0, _) ->
            w.Changed.Add id
            IsClosed
        | Ok(code, output) ->
            let skipped =
                objectsWith "skipped" output
                |> List.tryPick (fun o -> match o["skipped"] with :? JsonArray as a when a.Count > 0 -> Some(field a[0] "reason") | _ -> None)
            match skipped, errorOf output with
            | Some "already closed", _ -> IsClosed
            | Some "already tombstone", _ -> StillOpen("the issue was deleted in br", false)
            | Some why, _ when why <> "" -> StillOpen(HandoffRules.oneLine why, true)
            | _, Some("ISSUE_NOT_FOUND", _, _) -> StillOpen("br has no such issue", false)
            | _ -> StillOpen(failure "close" code output, true)

/// In `run.Extra`, written with the acceptance and taken away when the issue is closed: a crash in between, or a close that
/// failed, is made good by the next command of the session.
let closePending = "tracker_close"

let isClosePending (run: Runs.Run) : bool =
    match run.Extra[closePending] with
    | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>() = "pending"
    | _ -> false

let private withoutPending (run: Runs.Run) : Runs.Run =
    let extra = run.Extra.DeepClone().AsObject()
    extra.Remove closePending |> ignore
    { run with Extra = extra }

/// Close the issue of an accepted run and read its status back. The run is to be written by the caller.
let closeRun (w: Work) (session: string) (now: DateTime) (run: Runs.Run) : Runs.Run * Journal.JournalEvent list =
    match run.TaskId with
    | None -> withoutPending run, []
    | Some id ->
        match close w session run.Key id with
        | IsClosed ->
            mirror w now (Some "done") (withoutPending run)
        | StillOpen(why, again) ->
            let next = if again then "; the next step next or step done tries again" else ""
            Runs.recordMirror w.Tracker now id false None $"not closed: {why}{next}" (if again then run else withoutPending run)

/// Every run record of the session with its path: `runs/`, and `runs.archive/<engine run>/` of earlier engine runs.
let allRuns (sdir: string) : (string * Runs.Run) list =
    let folders (dir: string) = try Directory.GetDirectories dir |> Array.sort |> Array.toList with _ -> []
    [ for runs in Path.Combine(sdir, "runs") :: folders (Path.Combine(sdir, "runs.archive")) do
          for dir in folders runs do
              let path = Path.Combine(dir, "run.json")
              match Runs.tryReadRunAt path with
              | Some(Ok r) -> path, r
              | _ -> () ]

/// Close the issues of accepted runs that are still open. No call when there are none. A run whose task got a newer
/// implement run is left alone: the issue is open again for that one. Returns the WARN lines.
let repair (w: Work) (sdir: string) (session: string) (now: DateTime) : string list =
    if w.Tracker.Type <> "beads" then []
    else
        let runs = allRuns sdir
        [ for (path, run) in runs do
              if run.State = Closed && isClosePending run then
                  let newer =
                      runs |> List.exists (fun (_, r) -> r.TaskId = run.TaskId && r.Role = run.Role && String.CompareOrdinal(r.OpenedAt, run.OpenedAt) > 0)
                  if not newer then
                      let was = Runs.mirrorProblem run
                      let after, events = closeRun w session now run
                      Runs.writeRunAt path after
                      // The same trouble again is told again, and recorded once.
                      if Runs.mirrorProblem after <> was || was.IsNone then Runs.appendEvents sdir events
                      match Runs.mirrorWarning after with
                      | Some line -> yield line
                      | None -> () ]

// ---------------------------------------------------------------------------
// tasks.md
// ---------------------------------------------------------------------------

let private renderer = Path.Combine(".agents", "skills", "tasks-beads", "scripts", "Render-TasksFromBr.ps1")
let private labelPrefix = "speckit:"

/// The feature of a label `speckit:<feature>`: one folder name. Anything else (`..`, a path) names nothing in `specs/`.
let private isFeature (name: string) : bool = Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z")

let private labelsOf (w: Work) (ids: string list) : Result<string list, string> =
    match br w ([ "show" ] @ ids @ [ "--json" ]) with
    | Error why -> Error why
    | Ok(0, output) ->
        Ok
            [ match Runs.jsonValues output with
              | (:? JsonArray as issues) :: _ ->
                  for i in issues do
                      match i with
                      | :? JsonObject as o ->
                          match o["labels"] with
                          | :? JsonArray as ls -> for l in ls do match l with :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> v.GetValue<string>() | _ -> ()
                          | _ -> ()
                      | _ -> ()
              | _ -> () ]
    | Ok(code, output) -> Error(failure "show" code output)

/// Render `tasks.md` again for the features of the issues this command changed, once. Only a file the renderer wrote is
/// written. Returns the WARN lines.
let renderChanged (w: Work) : string list =
    let ids = w.Changed |> Seq.distinct |> Seq.toList
    if ids.IsEmpty then []
    else
        let warn (what: string) = $"WARN {what}. The issues in br are right; tasks.md shows their state after the next render"
        let one (feature: string) : string list =
            let specs = Path.Combine(w.Project, "specs")
            let file = Path.Combine(specs, feature, "tasks.md")
            let outFile = $"specs/{feature}/tasks.md"
            let ours =
                try File.Exists file && Dossier.isRendered (File.ReadAllText file) && PathSafety.isUnder (PathSafety.realPath specs) (PathSafety.realPath file)
                with _ -> false
            if not ours then []
            else
                let script = Path.Combine(w.Project, renderer)
                match (if File.Exists script then Tools.resolveExecutable "pwsh" else None) with
                | None ->
                    let missing = if File.Exists script then "pwsh is not installed" else $"{renderer} is missing (run: reins update)"
                    [ warn $"{outFile} was not rendered: {missing}" ]
                | Some pwsh ->
                    let title =
                        File.ReadLines file
                        |> Seq.tryPick (fun l -> if l.StartsWith("# Tasks: ", StringComparison.Ordinal) then Some(l.Substring(9).Trim()) else None)
                        |> Option.defaultValue feature
                    let args =
                        [ "-NoProfile"; "-NonInteractive"; "-File"; script; "-FeatureLabel"; labelPrefix + feature; "-OutFile"; outFile
                          // with a colon, or a title that starts with `-` is read as a parameter
                          $"-FeatureTitle:{title}"; "-SkipReadyAssert" ]
                    match call w pwsh args with
                    | Ok(0, _) ->
                        // pwsh wrote it for reins: with this content it is no card's change, whichever feature a card works on.
                        Protected.observe true file
                        []
                    | Ok(code, output) ->
                        let last = output.Split('\n') |> Array.map (fun l -> l.Trim()) |> Array.tryFind (fun l -> l.Contains("failed", StringComparison.Ordinal))
                        let why = match last with Some l -> HandoffRules.oneLine l | None -> $"the renderer exited {code}"
                        [ warn $"{outFile} was not rendered: {why}" ]
                    | Error why -> [ warn $"{outFile} was not rendered: {why}" ]
        match labelsOf w ids with
        | Error why -> [ warn $"tasks.md was not rendered: {why}" ]
        | Ok labels ->
            [ for label in List.distinct labels do
                  if label.StartsWith(labelPrefix, StringComparison.Ordinal) then
                      let feature = label.Substring labelPrefix.Length
                      if isFeature feature then yield! one feature
                      else yield $"WARN the label '{HandoffRules.oneLine label}' names no folder of specs/, so nothing is rendered for it" ]
