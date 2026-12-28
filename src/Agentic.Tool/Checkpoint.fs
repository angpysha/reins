module Agentic.Tool.Checkpoint

// Hierarchical, per-step checkpoint storage for SDLC pipeline runs.
//
// Design:
//   - JSON files are the source of truth (writable + re-readable). TOON is encode-only
//     (Cysharp.AI.ToonEncoder), so it is used only to render token-efficient projections
//     for resuming a run in another chat.
//   - Each step lives in its own folder with separate input / output / logs files so the
//     coordinator can resume from any point across chats.

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Cysharp.AI
open Agentic.Tool.ToonEncode

// ---------------------------------------------------------------------------
// Paths & helpers
// ---------------------------------------------------------------------------

let private jsonOptions = JsonSerializerOptions(WriteIndented = true)

let private utcNow () =
    DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")

/// Make a string safe to use as a folder name (phase / step ids).
let private safeName (value: string) =
    let sb = StringBuilder(value.Length)
    for ch in value do
        if Char.IsLetterOrDigit(ch) || ch = '.' || ch = '-' || ch = '_' then
            sb.Append(ch) |> ignore
        else
            sb.Append('-') |> ignore
    let result = sb.ToString().Trim('-')
    if String.IsNullOrEmpty(result) then "_" else result

let private root () = Directory.GetCurrentDirectory()

let private sessionDir session =
    Path.Combine(root (), "_code_agent", session)

let private stepDir session phase step =
    Path.Combine(sessionDir session, "steps", safeName phase, safeName step)

let private ensureDir (path: string) =
    PathSafety.SafeDir.CreateDirectory(path) |> ignore

// ---------------------------------------------------------------------------
// JSON node helpers
// ---------------------------------------------------------------------------

let private readObject (path: string) : JsonObject =
    match Settings.readObject path with
    | Settings.JsonFile.Object o -> o
    | Settings.JsonFile.NotThere -> JsonObject()
    // it is written back
    | Settings.JsonFile.Unreadable why -> raise (InvalidDataException($"{path} cannot be read ({why}); nothing was written. Correct the file, then run the command again"))

let private writeNode (path: string) (node: JsonNode) =
    let dir = Path.GetDirectoryName(path)
    if not (String.IsNullOrWhiteSpace(dir)) then
        ensureDir dir
    PathSafety.SafeFile.Replace(path, node.ToJsonString(jsonOptions))

let private appendLine (path: string) (line: string) =
    let dir = Path.GetDirectoryName(path)
    if not (String.IsNullOrWhiteSpace(dir)) then
        ensureDir dir
    PathSafety.SafeFile.AppendAllText(path, line + "\n")

/// Encode any JsonNode to token-efficient TOON via the Cysharp ToonEncoder.
let private toToon (node: JsonNode) : string =
    encodeJsonString (node.ToJsonString())

// ---------------------------------------------------------------------------
// State
// ---------------------------------------------------------------------------

let private statePath session = Path.Combine(sessionDir session, "state.json")
let private eventsPath session = Path.Combine(sessionDir session, "events.jsonl")
let private viewsDir session = Path.Combine(sessionDir session, "views")

let private artifactsDir session = Path.Combine(sessionDir session, "artifacts")

/// Resolve a path under `{session}/artifacts/`; reject traversal outside that root.
let private resolveArtifactPath session (relative: string) =
    if String.IsNullOrWhiteSpace(relative) then
        raise (ArgumentException("artifact path is required"))
    let rootFull = Path.GetFullPath(artifactsDir session)
    let combined = Path.GetFullPath(Path.Combine(rootFull, relative.TrimStart('/', '\\')))
    if not (combined.StartsWith(rootFull, StringComparison.Ordinal)) then
        raise (ArgumentException($"artifact path escapes session dir: {relative}"))
    combined

let private artifactRelPath session (fullPath: string) =
    let rootFull = Path.GetFullPath(artifactsDir session) + Path.DirectorySeparatorChar.ToString()
    let full = Path.GetFullPath(fullPath)
    if full.StartsWith(rootFull, StringComparison.Ordinal) then
        full.Substring(rootFull.Length)
    else
        fullPath

let private scanArtifacts session : JsonArray =
    let arr = JsonArray()
    let root = artifactsDir session
    if Directory.Exists(root) then
        for file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) do
            let rel = artifactRelPath session file
            let row = JsonObject()
            row["path"] <- JsonValue.Create(rel)
            let info = FileInfo(file)
            row["bytes"] <- JsonValue.Create(info.Length)
            row["updated"] <- JsonValue.Create(info.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            arr.Add(row)
    arr

let private initStateAt (path: string) (session: string) =
    if not (File.Exists(path)) then
        let state = JsonObject()
        state["session_code"] <- JsonValue.Create(session)
        state["linked_req"] <- null
        state["title"] <- JsonValue.Create("")
        // Unset until a workflow twin maps to a registry lane (no default lane).
        state["lane"] <- null
        state["current_phase"] <- JsonValue.Create("1")
        state["current_step"] <- null
        state["status"] <- JsonValue.Create("in_progress")
        state["active_task"] <- null
        state["next_action"] <- JsonValue.Create("")
        state["updated_at"] <- JsonValue.Create(utcNow ())
        writeNode path state

let private initStateIfMissing session = initStateAt (statePath session) session

let private updateStateAt (path: string) (session: string) (mutate: JsonObject -> unit) =
    initStateAt path session
    let state = readObject path
    mutate state
    state["updated_at"] <- JsonValue.Create(utcNow ())
    writeNode path state

let private updateState session (mutate: JsonObject -> unit) =
    updateStateAt (statePath session) session mutate

let private upsertArtifactIndex session (relative: string) =
    let full = resolveArtifactPath session relative
    if not (File.Exists(full)) then
        raise (FileNotFoundException($"artifact not found: {relative}"))
    updateState session (fun s ->
        let index =
            match s["artifacts_index"] with
            | :? JsonArray as existing -> existing
            | _ -> JsonArray()
        let filtered = JsonArray()
        for item in index do
            match item with
            | :? JsonObject as o ->
                let p =
                    match o["path"] with
                    | null -> ""
                    | node -> node.GetValue<string>()
                if p <> relative then filtered.Add(o.DeepClone())
            | _ -> ()
        let row = JsonObject()
        row["path"] <- JsonValue.Create(relative)
        let info = FileInfo(full)
        row["bytes"] <- JsonValue.Create(info.Length)
        row["updated"] <- JsonValue.Create(info.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"))
        filtered.Add(row)
        s["artifacts_index"] <- filtered)

let private appendStepArtifact session phase step (relative: string) =
    let dir = stepDir session phase step
    ensureDir dir
    let stepPath = Path.Combine(dir, "step.json")
    let stepObj = readObject stepPath
    let artifacts =
        match stepObj["artifacts"] with
        | :? JsonArray as existing -> existing
        | _ -> JsonArray()
    let already =
        artifacts
        |> Seq.exists (fun n ->
            match n with
            | :? JsonValue as v -> v.GetValue<string>() = relative
            | _ -> false)
    if not already then
        artifacts.Add(JsonValue.Create(relative))
    stepObj["artifacts"] <- artifacts
    writeNode stepPath stepObj

let private appendEvent session (phase: string) (step: string) (agent: string) (event: string) (summary: string) =
    let line = JsonObject()
    line["ts"] <- JsonValue.Create(utcNow ())
    line["phase"] <- JsonValue.Create(phase)
    line["step"] <- JsonValue.Create(step)
    line["agent"] <- JsonValue.Create(agent)
    line["event"] <- JsonValue.Create(event)
    line["summary"] <- JsonValue.Create(summary)
    appendLine (eventsPath session) (line.ToJsonString())

/// Slice-2 typed session event: `{ at, type, agent?, payload }` per data-model.md.
let private appendTypedEvent session (eventType: string) (agent: string option) (payload: JsonObject) =
    Journal.append
        (eventsPath session)
        { At = utcNow ()
          Type = eventType
          Agent = agent
          Payload = payload }

// ---------------------------------------------------------------------------
// Step index & resume projection
// ---------------------------------------------------------------------------

let private collectSteps session : JsonArray =
    let arr = JsonArray()
    let stepsRoot = Path.Combine(sessionDir session, "steps")
    if Directory.Exists(stepsRoot) then
        let stepFiles =
            Directory.GetFiles(stepsRoot, "step.json", SearchOption.AllDirectories)
            |> Array.sortBy (fun f -> f)
        for file in stepFiles do
            let o = readObject file
            let row = JsonObject()
            row["phase"] <- (o["phase"] |> Option.ofObj |> Option.map (fun n -> n.DeepClone()) |> Option.toObj)
            row["step"] <- (o["step"] |> Option.ofObj |> Option.map (fun n -> n.DeepClone()) |> Option.toObj)
            row["agent"] <- (o["agent"] |> Option.ofObj |> Option.map (fun n -> n.DeepClone()) |> Option.toObj)
            row["status"] <- (o["status"] |> Option.ofObj |> Option.map (fun n -> n.DeepClone()) |> Option.toObj)
            row["summary"] <- (o["summary"] |> Option.ofObj |> Option.map (fun n -> n.DeepClone()) |> Option.toObj)
            arr.Add(row)
    arr

let private recentEvents session (count: int) : JsonArray =
    let arr = JsonArray()
    let path = eventsPath session
    if File.Exists(path) then
        let lines = File.ReadAllLines(path)
        let tail = if lines.Length > count then lines[lines.Length - count ..] else lines
        for line in tail do
            if not (String.IsNullOrWhiteSpace(line)) then
                match JsonNode.Parse(line) with
                | null -> ()
                | node -> arr.Add(node)
    arr

/// Build the resume projection (state + step index + recent events) and persist its TOON.
let private buildResumeProjection session : JsonObject =
    initStateIfMissing session
    let projection = JsonObject()
    let state = readObject (statePath session)
    if isNull state["artifacts_index"] then
        state["artifacts_index"] <- scanArtifacts session
    projection["state"] <- state.DeepClone()
    projection["steps"] <- collectSteps session
    projection["recent_events"] <- recentEvents session 10
    projection

let private writeResumeView session =
    let projection = buildResumeProjection session
    let dir = viewsDir session
    ensureDir dir
    PathSafety.SafeFile.WriteAllText(Path.Combine(dir, "resume.toon"), toToon projection)

// ---------------------------------------------------------------------------
// Commands
// ---------------------------------------------------------------------------

let private cmdStart (session: string) (phase: string) (step: string) (agent: string) (summary: string) =
    initStateIfMissing session
    let dir = stepDir session phase step
    ensureDir dir

    let stepObj = readObject (Path.Combine(dir, "step.json"))
    stepObj["phase"] <- JsonValue.Create(phase)
    stepObj["step"] <- JsonValue.Create(step)
    stepObj["agent"] <- JsonValue.Create(agent)
    stepObj["status"] <- JsonValue.Create("in_progress")
    stepObj["summary"] <- JsonValue.Create(summary)
    if isNull stepObj["started_at"] then
        stepObj["started_at"] <- JsonValue.Create(utcNow ())
    stepObj["ended_at"] <- null
    if isNull stepObj["artifacts"] then
        stepObj["artifacts"] <- JsonArray()
    writeNode (Path.Combine(dir, "step.json")) stepObj

    // Ensure the per-step files exist so the coordinator can fill them in.
    for fileName in [ "input.md"; "output.md"; "logs.md" ] do
        let p = Path.Combine(dir, fileName)
        if not (File.Exists(p)) then
            PathSafety.SafeFile.WriteAllText(p, sprintf "# %s — %s/%s\n\n" (Path.GetFileNameWithoutExtension(fileName)) phase step)

    appendEvent session phase step agent "started" summary
    updateState session (fun s ->
        s["current_phase"] <- JsonValue.Create(phase)
        s["current_step"] <- JsonValue.Create(step)
        s["status"] <- JsonValue.Create("in_progress")
        s["next_action"] <- JsonValue.Create(summary))
    writeResumeView session
    printfn "checkpoint started: %s %s/%s" session phase step
    0

let private cmdDone (session: string) (phase: string) (step: string) (summary: string) (artifacts: string list) =
    let dir = stepDir session phase step
    ensureDir dir
    let stepObj = readObject (Path.Combine(dir, "step.json"))
    stepObj["phase"] <- JsonValue.Create(phase)
    stepObj["step"] <- JsonValue.Create(step)
    stepObj["status"] <- JsonValue.Create("completed")
    stepObj["summary"] <- JsonValue.Create(summary)
    stepObj["ended_at"] <- JsonValue.Create(utcNow ())
    let artifactsArray = JsonArray()
    for a in artifacts do
        artifactsArray.Add(JsonValue.Create(a))
    stepObj["artifacts"] <- artifactsArray
    writeNode (Path.Combine(dir, "step.json")) stepObj

    let agent =
        match stepObj["agent"] with
        | null -> "coordinator"
        | node -> node.GetValue<string>()

    appendEvent session phase step agent "completed" summary
    updateState session (fun s ->
        s["current_phase"] <- JsonValue.Create(phase)
        s["current_step"] <- JsonValue.Create(step)
        s["next_action"] <- JsonValue.Create(""))
    writeResumeView session
    printfn "checkpoint done: %s %s/%s" session phase step
    0

let private appendToFile (session: string) (phase: string) (step: string) (fileName: string) (text: string) =
    let dir = stepDir session phase step
    ensureDir dir
    let p = Path.Combine(dir, fileName)
    let stamp = sprintf "\n<!-- %s -->\n%s\n" (utcNow ()) text
    PathSafety.SafeFile.AppendAllText(p, stamp)

let private cmdLog session phase step text =
    appendToFile session phase step "logs.md" text
    appendEvent session phase step "coordinator" "log" text
    printfn "checkpoint log: %s %s/%s" session phase step
    0

let private cmdInput session phase step text =
    appendToFile session phase step "input.md" text
    printfn "checkpoint input: %s %s/%s" session phase step
    0

let private cmdOutput session phase step text =
    appendToFile session phase step "output.md" text
    printfn "checkpoint output: %s %s/%s" session phase step
    0

let private cmdGate (session: string) (result: string) (gate: string) (task: string option) =
    initStateIfMissing session
    let event = if result = "fail" then "gate_fail" else "gate_pass"
    let summary = sprintf "%s %s%s" gate result (match task with Some t -> sprintf " (%s)" t | None -> "")
    appendEvent session "gate" gate "coordinator" event summary
    let payload = JsonObject()
    payload["gate"] <- JsonValue.Create(gate)
    payload["result"] <- JsonValue.Create(result)
    match task with
    | Some t -> payload["task"] <- JsonValue.Create(t)
    | None -> ()
    appendTypedEvent session "gate" (Some "coordinator") payload
    writeResumeView session
    printfn "checkpoint gate %s: %s" result gate
    0

let private parseEventArgs (rest: string list) =
    let mutable agent: string option = None
    let payloadParts = ResizeArray<string>()
    let mutable i = 0
    let arr = List.toArray rest
    while i < arr.Length do
        if arr.[i] = "--agent" && i + 1 < arr.Length then
            agent <- Some arr.[i + 1]
            i <- i + 2
        else
            payloadParts.Add(arr.[i])
            i <- i + 1
    let payloadText = String.Join(" ", payloadParts).Trim()
    let payload =
        if String.IsNullOrWhiteSpace(payloadText) then
            JsonObject()
        elif payloadText.StartsWith("{", StringComparison.Ordinal) then
            match JsonNode.Parse(payloadText) with
            | :? JsonObject as o -> o
            | _ ->
                let wrap = JsonObject()
                wrap["value"] <- JsonValue.Create(payloadText)
                wrap
        else
            let wrap = JsonObject()
            wrap["summary"] <- JsonValue.Create(payloadText)
            wrap
    agent, payload

let private cmdEvent (session: string) (eventType: string) (rest: string list) =
    initStateIfMissing session
    let agent, payload = parseEventArgs rest
    let agentOrDefault =
        match agent with
        | Some _ -> agent
        | None -> Some "coordinator"
    appendTypedEvent session eventType agentOrDefault payload
    writeResumeView session
    printfn "checkpoint event: %s type=%s" session eventType
    0

let private cmdResume session =
    let projection = buildResumeProjection session
    writeResumeView session
    // Print the TOON projection — token-efficient context for a fresh chat.
    printfn "%s" (toToon projection)
    0

let private truncateText (text: string) (maxChars: int) =
    if text.Length <= maxChars then
        text, false
    else
        text.Substring(0, maxChars), true

let private cmdView session (phase: string option) (step: string option) (includeBodies: bool) (maxChars: int) =
    match phase, step with
    | Some p, Some s ->
        let dir = stepDir session p s
        let stepObj = readObject (Path.Combine(dir, "step.json"))
        let readMeta name =
            let path = Path.Combine(dir, name)
            let row = JsonObject()
            row["path"] <- JsonValue.Create(path)
            if File.Exists(path) then
                let info = FileInfo(path)
                row["bytes"] <- JsonValue.Create(info.Length)
            else
                row["bytes"] <- JsonValue.Create(0L)
            row
        let view = JsonObject()
        view["step"] <- stepObj.DeepClone()
        if includeBodies then
            let readText name =
                let path = Path.Combine(dir, name)
                if File.Exists(path) then File.ReadAllText(path) else ""
            let inputText, inputTrunc = truncateText (readText "input.md") maxChars
            let outputText, outputTrunc = truncateText (readText "output.md") maxChars
            let logsText, logsTrunc = truncateText (readText "logs.md") maxChars
            view["input"] <- JsonValue.Create(inputText)
            view["output"] <- JsonValue.Create(outputText)
            view["logs"] <- JsonValue.Create(logsText)
            view["truncated"] <-
                JsonValue.Create(inputTrunc || outputTrunc || logsTrunc)
        else
            view["input"] <- readMeta "input.md"
            view["output"] <- readMeta "output.md"
            view["logs"] <- readMeta "logs.md"
        printfn "%s" (toToon view)
        0
    | _ ->
        cmdResume session

let private cmdSave session relative mode args =
    let dest = resolveArtifactPath session relative
    ensureDir (Path.GetDirectoryName(dest))
    match mode with
    | "from" ->
        let src = List.head args
        if not (File.Exists(src)) then
            raise (FileNotFoundException($"source not found: {src}"))
        PathSafety.SafeFile.Copy(src, dest, true)
    | "text" ->
        let text = String.Join(" ", args)
        PathSafety.SafeFile.WriteAllText(dest, text)
    | _ ->
        raise (ArgumentException("save mode must be --from or --text"))
    upsertArtifactIndex session relative
    let info = FileInfo(dest)
    printfn "saved artifact: artifacts/%s (%d bytes)" relative info.Length
    0

let private cmdRead session relative maxChars =
    let full = resolveArtifactPath session relative
    if not (File.Exists(full)) then
        raise (FileNotFoundException($"artifact not found: {relative}"))
    let text = File.ReadAllText(full)
    let body, truncated = truncateText text maxChars
    let view = JsonObject()
    view["path"] <- JsonValue.Create(relative)
    view["bytes"] <- JsonValue.Create(int64 text.Length)
    view["truncated"] <- JsonValue.Create(truncated)
    view["content"] <- JsonValue.Create(body)
    printfn "%s" (toToon view)
    0

let private cmdLs session prefix =
    let arr = JsonArray()
    let root = artifactsDir session
    if Directory.Exists(root) then
        for file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories) do
            let rel = artifactRelPath session file
            if String.IsNullOrWhiteSpace(prefix) || rel.StartsWith(prefix, StringComparison.Ordinal) then
                let row = JsonObject()
                row["path"] <- JsonValue.Create(rel)
                let info = FileInfo(file)
                row["bytes"] <- JsonValue.Create(info.Length)
                row["updated"] <- JsonValue.Create(info.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"))
                arr.Add(row)
    let view = JsonObject()
    view["artifacts"] <- arr
    printfn "%s" (toToon view)
    0

let private cmdLink session phase step relative =
    upsertArtifactIndex session relative
    appendStepArtifact session phase step relative
    appendEvent session phase step "coordinator" "artifact" relative
    writeResumeView session
    printfn "linked artifact: %s -> %s/%s" relative phase step
    0

let private cmdMetrics session =
    let path = eventsPath session
    let counts = System.Collections.Generic.Dictionary<string, int>()
    if File.Exists(path) then
        for line in File.ReadAllLines(path) do
            if not (String.IsNullOrWhiteSpace(line)) then
                match JsonNode.Parse(line) with
                | :? JsonObject as o ->
                    let ev =
                        match o["event"] with
                        | null -> "?"
                        | node -> node.GetValue<string>()
                    counts[ev] <- (match counts.TryGetValue(ev) with
                                   | true, v -> v + 1
                                   | _ -> 1)
                | _ -> ()
    let summary = JsonObject()
    let events = JsonObject()
    for kv in counts do
        let count: int = kv.Value
        events[kv.Key] <- JsonValue.Create(count)
    summary["events"] <- events
    let failures: int =
        match counts.TryGetValue("gate_fail") with
        | true, v -> v
        | _ -> 0
    summary["gate_failures"] <- JsonValue.Create(failures)
    printfn "%s" (toToon summary)
    0

// ---------------------------------------------------------------------------
// Entry
// ---------------------------------------------------------------------------

let private parseMaxChars (args: string array) =
    let mutable maxChars = 4096
    let rest = ResizeArray<string>()
    let mutable i = 0
    while i < args.Length do
        if args.[i] = "--max-chars" && i + 1 < args.Length then
            maxChars <- Int32.Parse(args.[i + 1])
            i <- i + 2
        else
            rest.Add(args.[i])
            i <- i + 1
    maxChars, rest |> Seq.toList

let private usage () =
    eprintfn "Usage: reins checkpoint <command> <session> [args...]"
    eprintfn "Commands:"
    eprintfn "  start  <session> <phase> <step> <agent> <summary>"
    eprintfn "  done   <session> <phase> <step> <summary> [artifact...]"
    eprintfn "  log    <session> <phase> <step> <text>"
    eprintfn "  input  <session> <phase> <step> <text>"
    eprintfn "  output <session> <phase> <step> <text>"
    eprintfn "  save   <session> <artifact-rel> --from <src> | --text <content>"
    eprintfn "  read   <session> <artifact-rel> [--max-chars N]  (default 4096)"
    eprintfn "  ls     <session> [prefix]"
    eprintfn "  link   <session> <phase> <step> <artifact-rel>"
    eprintfn "  gate   <session> pass|fail <gate> [task]"
    eprintfn "  event  <session> <type> [--agent name] [{json}|summary text]"
    eprintfn "         types: lane | gate | agent_switch | phase | …"
    eprintfn "  resume <session>"
    eprintfn "  workflow-set <session> <workflow-id> <run_id> [status]"
    eprintfn "  workflow-sync <session>   # refresh twin status from .specify/workflows/runs/<run_id>"
    eprintfn "  view   <session> [phase] [step] [full] [--max-chars N]"
    eprintfn "  metrics <session>"
    1

/// Lane id whose registry entry installs `workflowId` (`.agents/registry.json`, else live discovery).
let private laneForWorkflow (project: string) (workflowId: string) =
    let _, lanes, _ = Lanes.loadForTarget project
    lanes
    |> List.tryFind (fun l -> String.Equals(l.Workflow, workflowId, StringComparison.OrdinalIgnoreCase))
    |> Option.map (fun l -> l.Lane)

/// Write the session workflow twin (`state.json` `workflow{id, run_id, status}`, plus `flow` and an unset
/// `lane` from the registry) under `<project>/_code_agent/<session>/`. Prints nothing; returns the lane id
/// the workflow maps to, None when it is not a registry lane. Used by `checkpoint workflow-set` and
/// `step next` (session-workflow-twin.md rule 1).
let writeWorkflowTwin (project: string) (session: string) (workflowId: string) (runId: string) (status: string) : string option =
    let dir = Path.Combine(project, "_code_agent", session)
    ensureDir dir
    let laneOpt = laneForWorkflow project workflowId
    updateStateAt (Path.Combine(dir, "state.json")) session (fun (s: JsonObject) ->
        let wf = JsonObject()
        wf["id"] <- JsonValue.Create(workflowId : string)
        wf["run_id"] <- JsonValue.Create(runId : string)
        wf["status"] <- JsonValue.Create(status : string)
        s["workflow"] <- wf
        match laneOpt with
        | Some lane ->
            s["flow"] <- JsonValue.Create(lane : string)
            match s["lane"] with
            | null -> s["lane"] <- JsonValue.Create(lane : string)
            | n when String.IsNullOrWhiteSpace(n.ToString()) -> s["lane"] <- JsonValue.Create(lane : string)
            | _ -> ()
        | None -> ())
    laneOpt

let private cmdWorkflowSet (session: string) (workflowId: string) (runId: string) (status: string) =
    let laneOpt = writeWorkflowTwin (root ()) session workflowId runId status
    printfn "OK workflow twin set: %s run=%s status=%s" workflowId runId status
    if laneOpt.IsNone then
        eprintfn "WARN workflow '%s' is not a lane in the registry — lane/flow left unset (see: reins lanes)" workflowId
    0

let private cmdWorkflowSync (session: string) =
    let path = statePath session
    if not (File.Exists(path)) then
        eprintfn "ERROR no state.json for session %s" session
        2
    else
        let state = readObject path
        match state["workflow"] with
        | :? JsonObject as wf ->
            let runId =
                match wf["run_id"] with
                | null -> ""
                | n -> n.GetValue<string>()
            if String.IsNullOrWhiteSpace(runId) then
                eprintfn "ERROR workflow.run_id missing"
                2
            else
                let runStatePath =
                    Path.Combine(Directory.GetCurrentDirectory(), ".specify", "workflows", "runs", runId, "state.json")
                if not (File.Exists(runStatePath)) then
                    eprintfn "ERROR Spec Kit run state not found: %s" runStatePath
                    2
                else
                    match JsonNode.Parse(File.ReadAllText(runStatePath)) with
                    | :? JsonObject as run ->
                        let status =
                            match run["status"] with
                            | null -> "unknown"
                            | n -> n.ToString().Trim('"')
                        let stepOpt =
                            match run["current_step_id"] with
                            | null -> None
                            | n ->
                                let s = n.ToString().Trim('"')
                                if String.IsNullOrWhiteSpace(s) then None else Some s
                        let wid =
                            match run["workflow_id"] with
                            | null ->
                                match wf["id"] with
                                | null -> ""
                                | n -> n.GetValue<string>()
                            | n -> n.ToString().Trim('"')
                        updateState session (fun (s: JsonObject) ->
                            let o = JsonObject()
                            o["id"] <- JsonValue.Create(wid : string)
                            o["run_id"] <- JsonValue.Create(runId : string)
                            o["status"] <- JsonValue.Create(status : string)
                            match stepOpt with
                            | Some step -> o["step"] <- JsonValue.Create(step : string)
                            | None -> ()
                            s["workflow"] <- o)
                        let stepLabel = defaultArg stepOpt ""
                        printfn "OK workflow twin synced: %s run=%s status=%s step=%s" wid runId status stepLabel
                        0
                    | _ ->
                        eprintfn "ERROR invalid run state JSON"
                        2
        | _ ->
            eprintfn "ERROR no workflow twin on session %s — use workflow-set first" session
            2

/// Route `reins checkpoint ...` subcommands. `args` excludes the leading "checkpoint".
let run (args: string list) : int =
    match args with
    | "start" :: session :: phase :: step :: agent :: rest when not (List.isEmpty rest) ->
        cmdStart session phase step agent (String.Join(" ", rest))
    | "done" :: session :: phase :: step :: summary :: artifacts ->
        cmdDone session phase step summary artifacts
    | "log" :: session :: phase :: step :: rest when not (List.isEmpty rest) ->
        cmdLog session phase step (String.Join(" ", rest))
    | "input" :: session :: phase :: step :: rest when not (List.isEmpty rest) ->
        cmdInput session phase step (String.Join(" ", rest))
    | "output" :: session :: phase :: step :: rest when not (List.isEmpty rest) ->
        cmdOutput session phase step (String.Join(" ", rest))
    | "gate" :: session :: result :: gate :: rest ->
        cmdGate session result gate (List.tryHead rest)
    | "event" :: session :: eventType :: rest ->
        cmdEvent session eventType rest
    | "resume" :: session :: _ ->
        cmdResume session
    | "workflow-set" :: session :: workflowId :: runId :: status :: _ ->
        cmdWorkflowSet session workflowId runId status
    | "workflow-set" :: session :: workflowId :: runId :: _ ->
        cmdWorkflowSet session workflowId runId "running"
    | "workflow-sync" :: session :: _ ->
        cmdWorkflowSync session
    | "save" :: session :: relative :: "--from" :: src :: _ ->
        cmdSave session relative "from" [ src ]
    | "save" :: session :: relative :: "--text" :: rest when not (List.isEmpty rest) ->
        cmdSave session relative "text" rest
    | "read" :: session :: relative :: rest ->
        let maxChars, _ = parseMaxChars (List.toArray rest)
        cmdRead session relative maxChars
    | "ls" :: session :: prefix :: _ ->
        cmdLs session prefix
    | "ls" :: session :: _ ->
        cmdLs session ""
    | "link" :: session :: phase :: step :: relative :: _ ->
        cmdLink session phase step relative
    | "view" :: session :: phase :: step :: "full" :: rest ->
        let maxChars, _ = parseMaxChars (List.toArray rest)
        cmdView session (Some phase) (Some step) true maxChars
    | "view" :: session :: phase :: step :: _ ->
        cmdView session (Some phase) (Some step) false 0
    | "view" :: session :: _ ->
        cmdView session None None false 0
    | "metrics" :: session :: _ ->
        cmdMetrics session
    | _ ->
        usage ()
