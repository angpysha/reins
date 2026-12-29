module Agentic.Tool.CodePlaces

// Spec 022 step 5a: where Claude Code and Copilot take code from that runs in a chat by itself (mods, plugins, extensions, hooks).
// Such code can send a message as if the human had typed it. While a run is open no agent writes there (Hooks), and what came
// or changed since the session began is named once (Steps). The places are those of their docs, read on 2026-12-27.

open System
open System.Globalization
open System.IO
open System.Text.RegularExpressions

let private ofUser () : string list =
    let roots = UsageLogs.roots ()
    let beside (sessions: string) (names: string list) = [ for n in names -> Path.Combine(string (Path.GetDirectoryName sessions), n) ]
    beside roots.Claude [ "dev-mods"; "plugins"; "skills"; "settings.json" ]
    @ (match Environment.GetEnvironmentVariable "CLAUDE_CODE_PLUGIN_CACHE_DIR" |> Option.ofObj with
       | Some d when Path.IsPathRooted d -> [ d ]
       | _ -> [])
    @ [ Registry.claudePluginDirectory () ]
    @ beside roots.Copilot [ "extensions"; "installed-plugins"; "hooks"; "settings.json" ]

let private inProject = [ ".claude/skills"; ".claude/plugins"; ".github/extensions" ]

/// The project, and for a session copy its workspace: the chats of the human run there.
let private homes (project: string) : string list = project :: Option.toList (Repos.workspaceOfCopy project)

/// The folders and files, as full paths.
let all (project: string) : string list = ofUser () @ [ for home in homes project do for p in inProject -> Path.Combine(home, p) ]

/// What the plugins of Claude Code keep for themselves; it is replaced and read by them, and is no code of a plugin.
let private data () : string = Path.Combine(string (Path.GetDirectoryName (UsageLogs.roots ()).Claude), "plugins", "data")

/// Whether a path lies in one of the places, or is one. A link that leads there counts, and so does one that lies there, also where its
/// source is somewhere else: who changes it changes what the host finds. The source under its own name does not count.
let isIn (project: string) : string -> bool =
    let cmp = if OperatingSystem.IsLinux() then StringComparison.Ordinal else StringComparison.OrdinalIgnoreCase
    let canon (p: string) = (Workspace.canonicalPath p).TrimEnd('/', '\\')
    let under (place: string) (p: string) = place <> "" && (p.Equals(place, cmp) || p.StartsWith(place + "/", cmp) || p.StartsWith(place + string Path.DirectorySeparatorChar, cmp))
    let places, data = lazy (all project |> List.map canon), lazy (canon (data ()))
    let isPlace (p: string) = places.Value |> List.exists (fun place -> under place p)
    let folders = Collections.Generic.Dictionary<string, string>() // the words of a command lie in few
    let canonFolder (dir: string) =
        match folders.TryGetValue dir with
        | true, real -> real
        | _ -> (let real = canon dir in folders[dir] <- real; real)
    // the links on the way followed, the last name as it stands
    let parted (p: string) = Path.GetDirectoryName p |> Option.ofObj |> Option.map (fun dir -> dir, Path.Combine(canonFolder dir, string (Path.GetFileName p)))
    let rec onTheWay (p: string) = match parted p with Some(dir, name) -> isPlace name || onTheWay dir | None -> false
    fun path ->
        try
            let full = Path.TrimEndingDirectorySeparator(Path.GetFullPath path)
            not (parted full |> Option.exists (snd >> under data.Value)) && (isPlace (canon full) || onTheWay full)
        with _ -> false

/// A file in which Claude Code keeps a chat, or (`folders`) a folder that holds some. They say who sent a message (`ChatOrigin`). The
/// memory beside them is no part of it.
let isChat (folders: bool) (path: string) : bool =
    try
        let root, real = PathSafety.realPath (UsageLogs.roots ()).Claude, PathSafety.realPath path
        PathSafety.isUnder root real
        && not (Path.GetRelativePath(root, real).Split('/', '\\') |> Array.exists (fun part -> part.Equals("memory", StringComparison.OrdinalIgnoreCase)))
        && (Path.GetExtension(real).Equals(".jsonl", StringComparison.OrdinalIgnoreCase) || (folders && Directory.Exists real && (Directory.EnumerateFiles(real, "*.jsonl", SearchOption.AllDirectories) |> Seq.isEmpty |> not)))
    with _ -> false

/// Whether a text that a script holds names a place: the full path, or the part below the home folder or the project.
let isNamedIn (project: string) : string -> bool =
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    let names =
        [ for place in all project do
              place
              for top in home :: homes project do
                  if top <> "" && PathSafety.isUnder top place then Path.GetRelativePath(top, place) ]
        |> List.map (fun p -> Regex(Regex.Escape(p.Replace('\\', '/')) + @"(?![\w-])", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant))
    fun text -> names |> List.exists (fun rx -> rx.IsMatch text) && not (text.Contains("/plugins/data/", StringComparison.OrdinalIgnoreCase))

/// `Content`: of our own plugin, what is another than this reins ships; "" for the others, which are told by the time.
type Mod = { Name: string; Newest: DateTime; Content: string }

/// The mods and extensions that are there, by their folders, each with the newest time of its files. A skill without a manifest of a
/// plugin runs nothing by itself. A folder of our own (`ChatPlugin`) is named only when it is not what this reins ships. What was installed from a marketplace is not looked at: Claude Code updates it by itself at the start
/// of a session.
let mods (project: string) : Mod list =
    let folders (d: string) = try (if Directory.Exists d then List.ofArray (Directory.GetDirectories d) else []) with _ -> []
    let isMod (d: string) = File.Exists(Path.Combine(d, ".claude-plugin", "plugin.json"))
    let roots = UsageLogs.roots ()
    let claude, copilot = string (Path.GetDirectoryName roots.Claude), string (Path.GetDirectoryName roots.Copilot)
    let homes = homes project
    let found =
        List.filter isMod
            [ yield! folders (Path.Combine(claude, "dev-mods")) |> List.collect folders
              for d in Path.Combine(claude, "skills") :: [ for h in homes -> Path.Combine(h, ".claude", "skills") ] do yield! folders d ]
        @ [ for d in Path.Combine(copilot, "extensions") :: [ for h in homes -> Path.Combine(h, ".github", "extensions") ] do yield! folders d ]
    let ours = [ for kit in ChatPlugin.kits do if (ChatPlugin.differences kit).IsSome then Path.GetFullPath(kit.Folder()), ChatPlugin.otherContent kit ]
    let found = found |> List.filter (fun d -> ours |> List.forall (fun (folder, _) -> folder <> Path.GetFullPath d))
    let newest (d: string) =
        try
            let all = EnumerationOptions(RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint)
            Seq.append [ DirectoryInfo d :> FileSystemInfo ] (DirectoryInfo(d).EnumerateFileSystemInfos("*", all))
            |> Seq.truncate 5000
            |> Seq.map (fun f -> max f.LastWriteTimeUtc f.CreationTimeUtc)
            |> Seq.max
        with _ -> DateTime.MinValue
    let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    let shown (d: string) =
        if PathSafety.isUnder project d then Path.GetRelativePath(project, d)
        elif home <> "" && PathSafety.isUnder home d then "~/" + Path.GetRelativePath(home, d)
        else d
    [ for d, content in [ for d in found -> d, "" ] @ List.filter (fun (_, content) -> content <> "") ours -> { Name = (shown d).Replace('\\', '/'); Newest = newest d; Content = content } ] |> List.sort

/// One of `mods` as reins keeps it: another time or content under the same name is another one.
let stamped (m: Mod) : string = m.Newest.ToString("o", CultureInfo.InvariantCulture) + " " + m.Name + (if m.Content = "" then "" else " " + m.Content)
