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
let allowedCommands = [ "submit"; "wait"; "show" ]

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
    | Some exe -> { Installed = true; Run = fun argv timeoutMs -> Tools.runArgvStdout exe argv cwd timeoutMs }
    | None -> { Installed = false; Run = fun _ _ -> None, "" }

let private call (a: Arv) (argv: string list) (timeoutMs: int) : Result<int option * string, string> =
    match commandOf argv with
    | Some c when List.contains c allowedCommands -> Ok(a.Run argv timeoutMs)
    | other ->
        let shown = defaultArg other ""
        Error $"arv {shown} is not called by this tool (only submit, wait, show)"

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

type Shown =
    { Review: string option
      Round: int option
      Verdict: string option }

/// `arv --format json show`: the review, its round and the verdict. None when arv gives nothing readable.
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
                    Some { Review = text "review"; Round = round; Verdict = text "verdict" }
                | _ -> None
            with _ -> None
        | _ -> None
