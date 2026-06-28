module Agentic.Tool.HostDetect

open System
open System.IO

type HostKind =
    | Cursor
    | Claude
    | Windsurf
    | Codex
    | AgentsMd
    | Manual

let hostToString host =
    match host with
    | Cursor -> "cursor"
    | Claude -> "claude"
    | Windsurf -> "windsurf"
    | Codex -> "codex"
    | AgentsMd -> "agents-md"
    | Manual -> "manual"

let parseHostArg (value: string) =
    match value.ToLowerInvariant() with
    | "auto" -> None
    | "all" -> Some "all"
    | "cursor" -> Some "cursor"
    | "claude" -> Some "claude"
    | "windsurf" -> Some "windsurf"
    | "codex" -> Some "codex"
    | "agents-md" -> Some "agents-md"
    | "manual" -> Some "manual"
    | other -> raise (ArgumentException($"unknown host: {other}"))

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
    File.Exists(Path.Combine(target, ".github", "copilot-instructions.md"))
    || File.Exists(Path.Combine(target, "AGENTS.md"))
       && File.Exists(Path.Combine(target, ".github"))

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

let resolveHosts (target: string) (hostArg: string option) =
    match hostArg with
    | Some "manual" -> [ Manual ]
    | Some "cursor" -> [ Cursor ]
    | Some "claude" -> [ Claude ]
    | Some "windsurf" -> [ Windsurf ]
    | Some "codex" -> [ Codex ]
    | Some "agents-md" -> [ AgentsMd ]
    | Some "all" -> detectHosts target
    | None -> detectHosts target
    | Some other -> raise (ArgumentException($"unknown host: {other}"))

let primaryHost hosts =
    match hosts with
    | [] -> "cursor"
    | h :: _ -> hostToString h
