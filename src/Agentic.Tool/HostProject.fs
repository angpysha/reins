module Agentic.Tool.HostProject

open System
open System.IO
open Agentic.Tool.HostDetect
open Agentic.Tool.PipelineHome

let private markerBegin = "<!-- agentic-pipeline:begin -->"
let private markerEnd = "<!-- agentic-pipeline:end -->"

let private readTemplate pipelineHome fileName =
    let path = Path.Combine(pipelineHome, "core", "templates", fileName)
    if File.Exists(path) then File.ReadAllText(path) else ""

/// The marked block is tool-owned: it is refreshed on every install/update. Text outside the
/// markers is user-owned and never touched. Files without markers get the block appended.
let private patchMarkedBlock (filePath: string) (block: string) =
    let block = block.Trim()
    if not (File.Exists(filePath)) then
        PathSafety.SafeFile.WriteAllText(filePath, block + Environment.NewLine)
    else
        let existing = File.ReadAllText(filePath)
        let beginIdx = existing.IndexOf(markerBegin, StringComparison.Ordinal)
        let endIdx = existing.IndexOf(markerEnd, StringComparison.Ordinal)
        if beginIdx >= 0 && endIdx > beginIdx then
            let before = existing.Substring(0, beginIdx)
            let after = existing.Substring(endIdx + markerEnd.Length)
            let updated = before + block + after
            if updated <> existing then PathSafety.SafeFile.WriteAllText(filePath, updated)
        else
            let sep = if existing.EndsWith("\n") then Environment.NewLine else Environment.NewLine + Environment.NewLine
            PathSafety.SafeFile.AppendAllText(filePath, sep + block + Environment.NewLine)

let private hostDirName host =
    match host with
    | Cursor -> Some ".cursor"
    | Claude -> Some ".claude"
    | Windsurf -> Some ".windsurf"
    | Codex
    | AgentsMd
    | Manual
    | Gemini
    | OpenCode -> None // no folder projection: the brief points at .agents/ paths
    // Copilot: sync-to-host.ps1 projects the skills kind into `.github/skills/` (008 T012); `.github` is not made here,
    // it is the user's folder (workflows, Spec Kit skills), so the sync creates only `.github/skills/`.
    | Copilot -> None

/// Pre-0.10 installs copied the adapt skill to `<host>/skills/agents-adapt`. It is replaced by
/// the `pipeline-adapt` skill (projected by sync). Remove only our own copy (by frontmatter name).
let private removeLegacyAdaptSkill (pipelineHome: string) (target: string) (hostDir: string) (hosts: string list) =
    let dir = Path.Combine(target, hostDir, "skills", "agents-adapt")
    let skill = Path.Combine(dir, "SKILL.md")
    if Directory.Exists(dir) && File.Exists(skill) then
        let text = File.ReadAllText(skill)
        // N2: only when sync can link pipeline-adapt in its place in this command.
        if text.Contains("name: agents-adapt") && Directory.GetFileSystemEntries(dir).Length = 1
           && syncCanRun pipelineHome target hosts then
            PathSafety.SafeDir.Delete(dir, true)

/// Host docs only (AGENTS.md, CLAUDE.md). Skills/agents/rules are projected by sync-to-host
/// as relative links into `.agents/`, so nothing is copied per host here.
let projectHostDocs (target: string) (pipelineHome: string) (hosts: HostKind list) =
    for host in hosts do
        match hostDirName host with
        | Some dir ->
            ensureDir (Path.Combine(target, dir))
            removeLegacyAdaptSkill pipelineHome target dir (hosts |> List.map hostToString)
        | None -> ()
        if host = Claude then
            let snippet = readTemplate pipelineHome "CLAUDE.md.snippet"
            if not (String.IsNullOrWhiteSpace(snippet)) then
                patchMarkedBlock (Path.Combine(target, "CLAUDE.md")) snippet

    let agentsTemplate = readTemplate pipelineHome "AGENTS.md.template"
    if not (String.IsNullOrWhiteSpace(agentsTemplate)) then
        patchMarkedBlock (Path.Combine(target, "AGENTS.md")) agentsTemplate

/// Resolve hosts, write host docs, return the resolved host list (first = primary).
let projectHosts (target: string) (pipelineHome: string) (hostArg: string option) =
    let hosts = resolveHosts target hostArg
    if not (List.contains Manual hosts) then
        projectHostDocs target pipelineHome hosts
    hosts
