module Agentic.Tool.ReviewArv

// arv as the human review surface (spec 017 T036, decided 2026-12-16). arv is an optional local tool: `arv submit -m
// <summary>` opens a review round, the human comments and gives a verdict in its browser UI, `arv wait` returns it
// (exit 0 approved, 2 changes requested, 3 timeout) and `arv --format json show` names the review and round.
// Only argument lists, never a shell. `arv init` is never run and arv's hooks are never installed (they gate every
// commit of the repository); `.arv/arv.db` is never read. The program is reached through a record so tests use a fake.

open System
open System.Text.Json.Nodes

/// `Run argv timeoutMs`: argv without the program name; the exit code (None: did not start or timed out) and stdout.
type Arv =
    { Installed: bool
      Run: string list -> int -> int option * string }

/// The subcommands this tool calls. Anything else is refused before it reaches the program.
let allowedCommands = [ "submit"; "wait"; "show"; "gate"; "lesson" ]

/// `arv lesson` is allowed only as `lesson list` (a read of the approved lessons). `lesson propose` is the agent's
/// call in arv's own review, never this tool's: the pipeline proposes and approves no lesson (spec 017 increment D).
let private lessonList = [ "--format"; "json"; "lesson"; "list" ]

let private commandOf (argv: string list) : string option =
    let rec go (xs: string list) =
        match xs with
        | "--format" :: _ :: r -> go r
        | x :: _ -> Some x
        | [] -> None
    go argv

/// The real arv on PATH (an absent arv: `Installed = false`).
let real (cwd: string) : Arv =
    match Tools.resolveExecutable "arv" with
    | Some exe -> { Installed = true; Run = fun argv timeoutMs -> Tools.runArgvStdoutLenient exe argv cwd timeoutMs }
    | None -> { Installed = false; Run = fun _ _ -> None, "" }

/// `argv` is these words and nothing else, but for the format of the output.
let private isJust (words: string list) (argv: string list) : bool =
    match argv with
    | "--format" :: _ :: rest -> rest = words
    | _ -> argv = words

/// The only way to the program.
let call (a: Arv) (argv: string list) (timeoutMs: int) : Result<int option * string, string> =
    match commandOf argv with
    | Some "lesson" when not (isJust [ "lesson"; "list" ] argv) -> Error "arv lesson is called by this tool only as 'lesson list'"
    // `--hook` and `--pre-push` are for the hooks that this tool never installs
    | Some "gate" when not (isJust [ "gate" ] argv) -> Error "arv gate is called by this tool only without an option"
    | Some c when List.contains c allowedCommands -> Ok(a.Run argv timeoutMs)
    | other ->
        let shown = defaultArg other ""
        Error $"arv {shown} is not called by this tool (only submit, wait, show, gate, lesson list)"

/// `arv submit -m <summary>`: opens the review round the human works in. Ok: arv's own output line.
let submit (a: Arv) (summary: string) : Result<string, string> =
    if not a.Installed then
        Error "arv is not installed"
    else
        match call a [ "submit"; "-m"; summary ] 120_000 with
        | Error e -> Error e
        | Ok(Some 0, out) -> Ok(out.Trim())
        | Ok(Some code, out) -> Error $"arv submit exited {code}: {out.Trim()}"
        | Ok(None, _) -> Error "arv submit did not start or timed out"

type Waited =
    | Approved
    | ChangesRequested
    | TimedOut
    | Failed of string

/// `arv wait [--timeout s]`. No timeout given: arv waits for the human.
let wait (a: Arv) (timeoutSeconds: int option) : Waited =
    if not a.Installed then
        Failed "arv is not installed"
    else
        let argv = [ "wait" ] @ (match timeoutSeconds with Some s -> [ "--timeout"; string s ] | None -> [])
        let ms = match timeoutSeconds with Some s -> (s + 60) * 1000 | None -> 24 * 3600 * 1000
        match call a argv ms with
        | Error e -> Failed e
        | Ok(Some 0, _) -> Approved
        | Ok(Some 2, _) -> ChangesRequested
        | Ok(Some 3, _) -> TimedOut
        | Ok(Some code, out) -> Failed $"arv wait exited {code}: {out.Trim()}"
        | Ok(None, _) -> Failed "arv wait did not start or timed out"

let private strOfNode (n: JsonNode | null) : string option =
    match n with
    | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s -> Some s | _ -> Some(v.ToJsonString().Trim('"')))
    | _ -> None

/// `arv gate`: Ok when the files on disk are those the human approved in arv, else why not. Everything but exit 0 is a no.
let gate (a: Arv) : Result<unit, string> =
    if not a.Installed then
        Error "arv is not installed, so whether the files are still those approved in it is not known"
    else
        match call a [ "--format"; "json"; "gate" ] 120_000 with
        | Error e -> Error e
        | Ok(Some 0, _) -> Ok()
        | Ok(code, out) ->
            let reason =
                try
                    match JsonNode.Parse out with
                    | :? JsonObject as o -> strOfNode o["reason"]
                    | _ -> None
                with _ -> None
            match code, reason with
            | _, Some why -> Error $"arv says: {(HandoffRules.oneLine why).TrimEnd '.'}"
            | Some code, None -> Error $"arv gate ended with {code} and gave no reason, so whether the files are still those approved in it is not known"
            | None, None -> Error "arv gate did not start or timed out, so whether the files are still those approved in it is not known"

/// A thread the human marked as a lesson, waiting for a lesson proposal (arv 007 `lessons` table of show and wait).
type LessonRequest =
    { Thread: string
      File: string
      Lines: string
      Note: string option
      Body: string }

type Shown =
    { Review: string option
      Round: int option
      Verdict: string option
      /// Empty when the output has no `lessons` key (arv older than 007, or nothing waiting).
      Lessons: LessonRequest list }

/// The `lessons` array of an arv JSON object. A missing key, or entries that are not objects with a thread, give nothing;
/// `lines` may be a number or a string; `note` is a string or null.
let parseLessons (o: JsonObject) : LessonRequest list =
    match o["lessons"] with
    | :? JsonArray as a ->
        [ for n in (a |> Seq.map (fun (x: JsonNode | null) -> x) |> List.ofSeq) do
            match n with
            | :? JsonObject as l ->
                match strOfNode l["thread"] with
                | Some t when t <> "" ->
                    yield
                        { Thread = t
                          File = strOfNode l["file"] |> Option.defaultValue ""
                          Lines = strOfNode l["lines"] |> Option.defaultValue ""
                          Note = strOfNode l["note"] |> Option.filter (fun x -> x <> "")
                          Body = strOfNode l["body"] |> Option.defaultValue "" }
                | _ -> ()
            | _ -> () ]
    | _ -> []

/// `parseLessons` over a whole stdout (the JSON of `show` or `wait`); nothing when it is not a JSON object.
let parseLessonsText (out: string) : LessonRequest list =
    try
        match JsonNode.Parse(out) with
        | :? JsonObject as o -> parseLessons o
        | _ -> []
    with _ -> []

/// `arv --format json show`: the review, its round, the verdict and the lessons waiting for a proposal. None when arv
/// gives nothing readable.
let show (a: Arv) : Shown option =
    if not a.Installed then
        None
    else
        match call a [ "--format"; "json"; "show" ] 60_000 with
        | Ok(Some 0, out) ->
            try
                match JsonNode.Parse(out) with
                | :? JsonObject as o ->
                    let text (k: string) =
                        match o[k] with
                        | :? JsonValue as v -> (match v.TryGetValue<string>() with | true, s when s <> "" -> Some s | _ -> Some(v.ToJsonString().Trim('"')))
                        | _ -> None
                    let round =
                        match o["round"] with
                        | :? JsonValue as v -> (match v.TryGetValue<int>() with | true, n -> Some n | _ -> None)
                        | _ -> None
                    Some { Review = text "review"; Round = round; Verdict = text "verdict"; Lessons = parseLessons o }
                | _ -> None
            with _ -> None
        | _ -> None

/// An approved lesson as `arv --format json lesson list` names it (contract 007 cli.md): id, count, title and the file.
type LessonRef = { Id: string; Count: int; Title: string; File: string }

/// `arv --format json lesson list`: Ok (lessons, skipped files). Error: arv absent, too old for 007 (no `lesson`
/// command: exit 1), or output that is not the contract's JSON.
let lessonsList (a: Arv) : Result<LessonRef list * string list, string> =
    if not a.Installed then
        Error "arv is not installed"
    else
        match call a lessonList 60_000 with
        | Error e -> Error e
        | Ok(Some 0, out) ->
            try
                match JsonNode.Parse(out) with
                | :? JsonObject as o ->
                    match o["lessons"] with
                    | :? JsonArray as arr ->
                        let items =
                            [ for n in (arr |> Seq.map (fun (x: JsonNode | null) -> x) |> List.ofSeq) do
                                match n with
                                | :? JsonObject as l ->
                                    match strOfNode l["id"], strOfNode l["file"] with
                                    | Some id, Some f when id <> "" && f <> "" ->
                                        yield
                                            { Id = id
                                              Count = (match l["count"] with :? JsonValue as v -> (match v.TryGetValue<int>() with | true, c -> c | _ -> 1) | _ -> 1)
                                              Title = strOfNode l["title"] |> Option.defaultValue ""
                                              File = f }
                                    | _ -> ()
                                | _ -> () ]
                        let skipped =
                            match o["skipped"] with
                            | :? JsonArray as sk -> [ for n in (sk |> Seq.map (fun (x: JsonNode | null) -> x) |> List.ofSeq) do match strOfNode n with Some s -> yield s | None -> () ]
                            | _ -> []
                        Ok(items, skipped)
                    | _ -> Error "arv lesson list: no 'lessons' array in the output"
                | _ -> Error "arv lesson list: the output is not a JSON object"
            with _ -> Error "arv lesson list: the output is not JSON"
        | Ok(Some code, out) -> Error $"arv lesson list exited {code} (arv older than 007?): {out.Trim()}"
        | Ok(None, _) -> Error "arv lesson list did not start or timed out"
