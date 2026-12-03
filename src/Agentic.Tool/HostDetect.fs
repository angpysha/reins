module Agentic.Tool.HostDetect

open System
open System.IO
open Agentic.Tool.PipelineHome

type HostKind =
    | Cursor
    | Claude
    | Windsurf
    | Codex
    | AgentsMd
    | Manual
    /// GitHub Copilot CLI, Gemini CLI, OpenCode (D, T096): explicit manifest or `--host` selection only; no
    /// detection signal (`.github/copilot-instructions.md` stays a Codex signal).
    | Copilot
    | Gemini
    | OpenCode

let hostToString host =
    match host with
    | Cursor -> "cursor"
    | Claude -> "claude"
    | Windsurf -> "windsurf"
    | Codex -> "codex"
    | AgentsMd -> "agents-md"
    | Manual -> "manual"
    | Copilot -> "copilot"
    | Gemini -> "gemini"
    | OpenCode -> "opencode"

let knownHostNames = [ "cursor"; "claude"; "windsurf"; "codex"; "agents-md"; "manual"; "copilot"; "gemini"; "opencode" ]

let tryParseHostKind (value: string) =
    match value.Trim().ToLowerInvariant() with
    | "cursor" -> Some Cursor
    | "claude" -> Some Claude
    | "windsurf" -> Some Windsurf
    | "codex" -> Some Codex
    | "agents-md" -> Some AgentsMd
    | "manual" -> Some Manual
    | "copilot" -> Some Copilot
    | "gemini" -> Some Gemini
    | "opencode" -> Some OpenCode
    | _ -> None

/// Normalize a --host value. Accepts auto | all | one host | comma list (e.g. "cursor,claude").
/// Returns None for auto; Some "all"; or Some "<h1>,<h2>" (validated, de-duplicated, lowercase).
let parseHostArg (value: string) =
    match value.Trim().ToLowerInvariant() with
    | "auto" -> None
    | "all" -> Some "all"
    | raw ->
        let parts =
            raw.Split([| ','; ' ' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun p -> p.Trim())
            |> Array.distinct
        if parts.Length = 0 then
            raise (ArgumentException("empty --host value"))
        for p in parts do
            if not (List.contains p knownHostNames) then
                raise (ArgumentException($"unknown host: {p} (allowed: auto, all, {csv (knownHostNames)})"))
        if parts.Length > 1 && Array.contains "manual" parts then
            raise (ArgumentException("'manual' cannot be combined with other hosts"))
        Some(String.Join(",", parts))

let private hasCursorSignals (target: string) =
    Directory.Exists(Path.Combine(target, ".cursor"))
    || not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_TRACE_ID")))
    || not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_SESSION")))

let private hasClaudeSignals (target: string) =
    Directory.Exists(Path.Combine(target, ".claude"))
    || File.Exists(Path.Combine(target, "CLAUDE.md"))

let private hasWindsurfSignals (target: string) =
    Directory.Exists(Path.Combine(target, ".windsurf"))
    || File.Exists(Path.Combine(target, ".windsurfrules"))

let private hasCodexSignals (target: string) =
    Directory.Exists(Path.Combine(target, ".codex"))
    || File.Exists(Path.Combine(target, ".github", "copilot-instructions.md"))

let private hasAgentsMdOnly (target: string) =
    File.Exists(Path.Combine(target, "AGENTS.md"))
    && not (hasCursorSignals target)
    && not (hasClaudeSignals target)

let detectHosts (target: string) =
    let hosts = ResizeArray<HostKind>()
    if hasCursorSignals target then hosts.Add(Cursor)
    if hasClaudeSignals target then hosts.Add(Claude)
    if hasWindsurfSignals target then hosts.Add(Windsurf)
    if hasCodexSignals target then hosts.Add(Codex)
    if hosts.Count = 0 && hasAgentsMdOnly target then hosts.Add(AgentsMd)
    if hosts.Count = 0 then hosts.Add(Cursor)
    hosts |> Seq.toList

/// Hosts persisted in pipeline.manifest.json (`hosts` array, else legacy `host`).
let hostsFromManifest (target: string) : HostKind list =
    let manifest = Path.Combine(target, "pipeline.manifest.json")
    if not (File.Exists(manifest)) then
        []
    else
        try
            use doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest))
            let root = doc.RootElement
            let fromArray =
                match root.TryGetProperty("hosts") with
                | true, arr when arr.ValueKind = System.Text.Json.JsonValueKind.Array ->
                    arr.EnumerateArray()
                    |> Seq.choose (fun e -> e.GetString() |> Option.ofObj |> Option.bind tryParseHostKind)
                    |> Seq.distinct
                    |> Seq.toList
                | _ -> []
            if not fromArray.IsEmpty then
                fromArray
            else
                match root.TryGetProperty("host") with
                | true, h when h.ValueKind = System.Text.Json.JsonValueKind.String ->
                    h.GetString() |> Option.ofObj |> Option.bind tryParseHostKind |> Option.toList
                | _ -> []
        with _ ->
            []

/// Resolution order: explicit --host > manifest `hosts`/`host` > filesystem/env detection.
let resolveHosts (target: string) (hostArg: string option) =
    match hostArg with
    | Some "all" -> detectHosts target
    | Some list ->
        list.Split(',', StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose tryParseHostKind
        |> Array.toList
    | None ->
        match hostsFromManifest target with
        | [] -> detectHosts target
        | hosts -> hosts

let hostsToArg (hosts: HostKind list) =
    String.Join(",", hosts |> List.map hostToString)

let primaryHost hosts =
    match hosts with
    | [] -> "cursor"
    | h :: _ -> hostToString h
