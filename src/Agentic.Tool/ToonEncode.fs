module Agentic.Tool.ToonEncode

// Shared JSON → TOON encoding via Cysharp.AI.ToonEncoder (encode-only).

open System
open System.IO
open System.Text.Json
open Cysharp.AI

/// Encode a JSON string to TOON format.
let encodeJsonString (json: string) : string =
    if String.IsNullOrWhiteSpace(json) then
        raise (ArgumentException("JSON input is empty"))
    use doc = JsonDocument.Parse(json)
    ToonEncoder.Encode(doc.RootElement)

/// Rough token estimate: character count / 4 (same heuristic as common LLM estimators).
let estimateTokens (text: string) : int =
    if String.IsNullOrEmpty(text) then 0 else (text.Length + 3) / 4

type EncodeOptions =
    { FilePath: string option
      UseStdin: bool
      ShowStats: bool }

let private readInput (options: EncodeOptions) : string =
    match options.FilePath, options.UseStdin with
    | Some path, _ ->
        if not (File.Exists(path)) then
            raise (FileNotFoundException($"File not found: {path}"))
        File.ReadAllText(path)
    | None, true ->
        Console.In.ReadToEnd()
    | None, false ->
        raise (ArgumentException("Specify --file PATH or --stdin"))

let parseEncodeArgs (args: string list) : EncodeOptions =
    let mutable filePath: string option = None
    let mutable useStdin = false
    let mutable showStats = false
    let mutable i = 0
    let arr = args |> List.toArray

    while i < arr.Length do
        match arr.[i] with
        | "--file" ->
            if i + 1 >= arr.Length then
                raise (ArgumentException("missing value for --file"))
            filePath <- Some(arr.[i + 1])
            i <- i + 2
        | "--stdin" ->
            useStdin <- true
            i <- i + 1
        | "--stats" ->
            showStats <- true
            i <- i + 1
        | unknown ->
            raise (ArgumentException($"unknown arg: {unknown}"))

    { FilePath = filePath
      UseStdin = useStdin
      ShowStats = showStats }

let runEncode (args: string list) : int =
    let options = parseEncodeArgs args
    let json = readInput options
    let toon = encodeJsonString json

    if options.ShowStats then
        let jsonTokens = estimateTokens json
        let toonTokens = estimateTokens toon
        let saved =
            if jsonTokens > 0 then
                int (float (jsonTokens - toonTokens) / float jsonTokens * 100.0)
            else
                0
        eprintfn "# tokens json=%d toon=%d saved=%d%%" jsonTokens toonTokens saved

    Console.Out.Write(toon)
    if not (toon.EndsWith('\n')) then
        Console.Out.WriteLine()
    0
