module Agentic.Tool.ChatFolders

// Where Claude Code and Copilot keep the chats of the user (`UsageLogs` reads them), and Copilot its extensions (`ChatPlugin`).

open System
open System.IO

type Roots = { Claude: string; Copilot: string }

/// Tests only: other log folders (AsyncLocal, as the per-user state).
let private rootsOverride = Threading.AsyncLocal<Roots option>()

let withRoots (roots: Roots) (f: unit -> 'a) : 'a =
    let before = rootsOverride.Value
    rootsOverride.Value <- Some roots
    try f () finally rootsOverride.Value <- before

/// The folders the hosts use themselves: `CLAUDE_CONFIG_DIR` and `COPILOT_HOME`, else the ones below the home folder.
let roots () : Roots =
    match rootsOverride.Value with
    | Some r -> r
    | None ->
        let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
        let from (variable: string) (folder: string) =
            match Environment.GetEnvironmentVariable variable |> Option.ofObj with
            | Some v when v.Trim() <> "" -> v.Trim()
            | _ -> Path.Combine(home, folder)
        { Claude = Path.Combine(from "CLAUDE_CONFIG_DIR" ".claude", "projects")
          Copilot = Path.Combine(from "COPILOT_HOME" ".copilot", "session-state") }

/// Where Copilot keeps its settings, its sessions and the extensions of the user.
let copilotFolder () : string = string (Path.GetDirectoryName((roots ()).Copilot))
