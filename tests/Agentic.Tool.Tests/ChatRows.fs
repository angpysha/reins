module Agentic.Tool.Tests.ChatRows

// Rows as Claude Code keeps them in its own file of a chat (seen on 2026-12-27, 2.1.354), made up for each test. Never a copy.

open System
open System.IO
open System.Text.Json.Nodes
open Agentic.Tool

let fileOf (chat: string) : string = Path.Combine((UsageLogs.roots ()).Claude, "-made-up-ws", chat + ".jsonl")

let row (id: string) (text: string) (more: (string * string) list) : string =
    let o = JsonNode.Parse("""{"parentUuid":null,"isSidechain":false,"type":"user","message":{"role":"user","content":""},"uuid":"u","timestamp":"2026-12-24T12:00:00.000Z","userType":"external","entrypoint":"claude-desktop","version":"2.1.354"}""").AsObject()
    o["promptId"] <- JsonValue.Create id
    o["message"]["content"] <- JsonValue.Create text
    for k, json in more do o[k] <- JsonNode.Parse json
    o.ToJsonString()

let typed = [ "origin", """{"kind":"human"}"""; "promptSource", "\"sdk\"" ]
let byMod (name: string) = [ "origin", $"""{{"kind":"plugin","name":{JsonValue.Create(name).ToJsonString()},"asUser":true}}"""; "promptSource", "\"system\"" ]

let addLine (chat: string) (line: string) =
    let file = fileOf chat
    Directory.CreateDirectory(Path.GetDirectoryName file |> string) |> ignore
    File.AppendAllText(file, line + "\n")

/// The fields of the hook for a message, and its row; without a made-up folder of the host there is none.
let sent (chat: string) (text: string) (more: (string * string) list) : RunGuard.SentIn option =
    if not (Path.IsPathRooted (UsageLogs.roots ()).Claude) then None
    else
        let id = Guid.NewGuid().ToString()
        addLine chat (row id text more)
        Some { Prompt = id; File = fileOf chat }

let into (o: JsonObject) (from: RunGuard.SentIn option) =
    from |> Option.iter (fun f ->
        o["prompt_id"] <- JsonValue.Create f.Prompt
        o["transcript_path"] <- JsonValue.Create f.File)
