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

let private patchMarkedBlock (filePath: string) (block: string) (forceWrite: bool) =
    if File.Exists(filePath) && not forceWrite then
        let existing = File.ReadAllText(filePath)
        if existing.Contains(markerBegin) then
            ()
        else
            File.AppendAllText(filePath, Environment.NewLine + block + Environment.NewLine)
    else
        if File.Exists(filePath) && forceWrite then
            let existing = File.ReadAllText(filePath)
            let beginIdx = existing.IndexOf(markerBegin)
            let endIdx = existing.IndexOf(markerEnd)
            if beginIdx >= 0 && endIdx > beginIdx then
                let before = existing.Substring(0, beginIdx)
                let after = existing.Substring(endIdx + markerEnd.Length)
                File.WriteAllText(filePath, before + block + after)
            else
                File.AppendAllText(filePath, Environment.NewLine + block + Environment.NewLine)
        else
            File.WriteAllText(filePath, block.Trim() + Environment.NewLine)

let projectAdaptSkill (target: string) (pipelineHome: string) (hosts: HostKind list) (forceWrite: bool) =
    let adaptSource = Path.Combine(pipelineHome, "core", "SKILL.md")
    let adaptTarget = Path.Combine(target, ".agents", "SKILL.md")
    copyFileIfExists adaptSource adaptTarget

    let intakeSource = Path.Combine(pipelineHome, "core", "skills", "project-intake", "SKILL.md")
    let specKitSource = Path.Combine(pipelineHome, "core", "skills", "spec-kit", "SKILL.md")

    for host in hosts do
        match host with
        | Cursor ->
            let skillDest = Path.Combine(target, ".cursor", "skills", "agents-adapt", "SKILL.md")
            ensureDir (Path.GetDirectoryName(skillDest))
            copyFileIfExists adaptSource skillDest
            let intakeDest = Path.Combine(target, ".cursor", "skills", "project-intake", "SKILL.md")
            ensureDir (Path.GetDirectoryName(intakeDest))
            copyFileIfExists intakeSource intakeDest
            let specKitDest = Path.Combine(target, ".cursor", "skills", "spec-kit", "SKILL.md")
            ensureDir (Path.GetDirectoryName(specKitDest))
            copyFileIfExists specKitSource specKitDest
        | Claude ->
            let skillDest = Path.Combine(target, ".claude", "skills", "agents-adapt", "SKILL.md")
            ensureDir (Path.GetDirectoryName(skillDest))
            copyFileIfExists adaptSource skillDest
            let intakeDest = Path.Combine(target, ".claude", "skills", "project-intake", "SKILL.md")
            ensureDir (Path.GetDirectoryName(intakeDest))
            copyFileIfExists intakeSource intakeDest
            let specKitDest = Path.Combine(target, ".claude", "skills", "spec-kit", "SKILL.md")
            ensureDir (Path.GetDirectoryName(specKitDest))
            copyFileIfExists specKitSource specKitDest

            let snippet = readTemplate pipelineHome "CLAUDE.md.snippet"
            if not (String.IsNullOrWhiteSpace(snippet)) then
                patchMarkedBlock (Path.Combine(target, "CLAUDE.md")) snippet forceWrite
        | Windsurf ->
            let skillDest = Path.Combine(target, ".windsurf", "skills", "agents-adapt", "SKILL.md")
            ensureDir (Path.GetDirectoryName(skillDest))
            copyFileIfExists adaptSource skillDest
        | Codex
        | AgentsMd
        | Manual ->
            ()

    let agentsTemplate = readTemplate pipelineHome "AGENTS.md.template"
    if not (String.IsNullOrWhiteSpace(agentsTemplate)) then
        patchMarkedBlock (Path.Combine(target, "AGENTS.md")) agentsTemplate forceWrite

let projectHosts (target: string) (pipelineHome: string) (hostArg: string option) (forceWrite: bool) =
    let hosts = resolveHosts target hostArg
    if List.contains Manual hosts then
        ()
    else
        projectAdaptSkill target pipelineHome hosts forceWrite
    primaryHost hosts
