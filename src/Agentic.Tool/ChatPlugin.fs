module Agentic.Tool.ChatPlugin

// Spec 022 steps 5a-3 and 5b: what shows in a chat what waits. For Claude Code a plugin (claude-plugin/ in the repo), as a folder in the per-user
// state that Claude Code takes for a marketplace; for GitHub Copilot a canvas (copilot-extension/), in the folder where the app and the CLI look for
// extensions of the user. `reins setup plugin` makes the folder, `reins update` keeps it in step, `reins verify` compares it.
// The files are in the program itself: no variable and no file beside it says what comes to run in the chats of the human.

open System
open System.IO

/// What Finder leaves where the human looked is no file of ours, neither in the folder nor in a build.
let private isFinders (path: string) : bool = Path.GetFileName path = ".DS_Store"

let private shipped (top: string) : Map<string, byte[]> =
    let assembly = Reflection.Assembly.GetExecutingAssembly()
    Map.ofList
        [ for name in assembly.GetManifestResourceNames() do
              let path = name.Replace('\\', '/')
              if path.StartsWith(top, StringComparison.Ordinal) && not (isFinders path) then
                  use from = assembly.GetManifestResourceStream name
                  use into = new MemoryStream()
                  from.CopyTo into
                  path.Substring top.Length, into.ToArray() ]

type Kit =
    { Name: string
      /// How a chat that is open takes a new one.
      Anew: string
      Command: string
      Folder: unit -> string
      Files: Lazy<Map<string, byte[]>>
      /// Of a folder where others put things too: a file, and words in it by which it is ours.
      Mark: (string * string) option
      /// What `reins setup plugin` says after the first line.
      Words: string -> string list }

let claude: Kit =
    { Name = "the plugin for Claude Code"
      Anew = "a chat that is open takes it with /reload-plugins"
      Command = "reins setup plugin"
      Folder = Registry.claudePluginDirectory
      Files = lazy (shipped "claude-plugin/")
      Mark = None
      Words =
        fun folder ->
            [ "It shows a row above the prompt when something waits for you, and /reins opens the list. It answers nothing: each item opens in the dashboard."
              "To use it, run these two in a terminal, once for this computer. They change your settings of Claude Code, so reins runs neither:"
              $"  claude plugin marketplace add \"{folder}\""
              "  claude plugin install reins@reins"
              "They need Claude Code 2.1.331 or newer, an older one refuses the plugin; claude --version says which one the terminal has. The desktop app has its own."
              "It is there in a new chat, and in an open one after /reload-plugins. To take it out: claude plugin uninstall reins@reins" ] }

let copilot: Kit =
    { Name = "the canvas for GitHub Copilot"
      Anew = "a new session of Copilot takes it"
      Command = "reins setup plugin --host copilot"
      Folder = fun () -> Path.Combine(ChatFolders.copilotFolder (), "extensions", "reins")
      Files = lazy (shipped "copilot-extension/reins/")
      Mark = Some("extension.mjs", "// The canvas of reins for GitHub Copilot")
      Words =
        fun folder ->
            [ "It shows beside the chat what waits for you. It answers nothing: each item opens in the dashboard."
              "The Copilot app and Copilot CLI look there when a session starts, so there is no command to run. Copilot may ask you first whether it may run; that is its question, not one of reins."
              "To open it: /reins. If the app does not know that command, look there under Customize: Browse or Installed, then New session beside the canvas."
              "In Copilot CLI (1.0.71 or newer) extensions are there only with experimental features on: /settings experimental on"
              $"To take it out, delete the folder {folder}." ] }

let kits = [ claude; copilot ]

/// Every file and every link below the folder, with `/`; no link is followed. A `\` in a name stays where it is no separator.
let private found (folder: string) : string list =
    let rec below (dir: string) =
        [ for e in Directory.GetFileSystemEntries dir do
              if Directory.Exists e && not (PathSafety.isLink e) then yield! below e
              elif not (isFinders e) then Path.GetRelativePath(folder, e).Replace(Path.DirectorySeparatorChar, '/') ]
    below folder

/// A folder of that name that somebody else made. It is left alone. Without the marked file it is ours when a file in it is, byte for
/// byte, or is the beginning of the marked one: a first write that was interrupted.
let private isOthers (kit: Kit) (folder: string) : bool =
    match kit.Mark with
    | Some(file, words) when Directory.Exists folder ->
        let there = found folder
        let plain (name: string) = (let path = Path.Combine(folder, name) in if File.Exists path && not (PathSafety.isSpecialFile path) then Some path else None)
        let isOurs (name: string) =
            match Map.tryFind name kit.Files.Value, plain name with
            | Some bytes, Some path -> FileInfo(path).Length = int64 bytes.Length && File.ReadAllBytes path = bytes
            | None, Some path when name = file + ".tmp" ->
                let whole = kit.Files.Value[file]
                FileInfo(path).Length <= int64 whole.Length && whole.AsSpan().StartsWith(ReadOnlySpan(File.ReadAllBytes path))
            | _ -> false
        if List.contains file there then not (plain file |> Option.exists (fun path -> File.ReadAllText(path).Contains words))
        else not there.IsEmpty && not (List.exists isOurs there)
    | _ -> false

let private look (kit: Kit) (folder: string) : string list option =
    if not (Directory.Exists folder) then None
    else
        let there = found folder
        let isOurs (name: string) (bytes: byte[]) =
            let file = FileInfo(Path.Combine(folder, name))
            file.LinkTarget = null && file.Length = int64 bytes.Length && File.ReadAllBytes file.FullName = bytes
        let isWrong (name: string) = match Map.tryFind name kit.Files.Value with Some bytes -> not (isOurs name bytes) | None -> true
        let missing = [ for KeyValue(name, _) in kit.Files.Value -> name ] |> List.except there
        Some(List.filter isWrong there @ missing |> List.sort)

/// The files that are missing there, are others than this reins ships, or are none of it. None: there is no folder of ours.
let differences (kit: Kit) : string list option =
    try (let folder = kit.Folder() in if isOthers kit folder then None else look kit folder)
    with :? IOException | :? UnauthorizedAccessException -> Some [ "(it could not be read)" ]

/// What is another than this reins ships, by content: the times of files can be set. "" when nothing is.
let otherContent (kit: Kit) : string =
    match differences kit with
    | None | Some [] -> ""
    | Some names ->
        use all = Security.Cryptography.IncrementalHash.CreateHash Security.Cryptography.HashAlgorithmName.SHA256
        for name in names do
            all.AppendData(Text.Encoding.UTF8.GetBytes(name + "\n"))
            try
                use file = Registry.openShared (Path.Combine(kit.Folder(), name))
                all.AppendData(Security.Cryptography.SHA256.HashData file)
            with _ -> () // it is not there, or cannot be read
        (Convert.ToHexString(all.GetHashAndReset())).Substring(0, 16)

/// Of our files, by their names.
type Written = { Written: string list; TakenAway: string list }

let private inWords (w: Written) : string =
    String.Join("; ", [ for what, names in [ "written now", w.Written; "taken away", w.TakenAway ] do if not names.IsEmpty then $"""{what}: {String.Join(", ", names)}""" ])

/// Makes the folder what this reins ships. A file that is right is not touched. Where a link, a folder or a file stands in the way of
/// ours, nothing is written: what is there may be somebody's.
let write (kit: Kit) : Result<Written, string> =
    let folder = kit.Folder()
    try
        let names = look kit folder |> Option.defaultValue [ for KeyValue(name, _) in kit.Files.Value -> name ]
        let ours, others = names |> List.partition kit.Files.Value.ContainsKey
        let full (name: string) = Path.Combine(folder, name)
        let rec aFileAbove (path: string) =
            match Path.GetDirectoryName path |> Option.ofObj with
            | Some dir when File.Exists dir -> Some $"{dir} is a file, and a folder of the plugin belongs there"
            | Some dir when dir.Length > folder.Length -> aFileAbove dir
            | _ -> None
        let inTheWay (path: string) = if Directory.Exists path then Some $"{path} is a folder, and a file of the plugin belongs there" else aFileAbove path
        let problem =
            if isOthers kit folder then Some $"{folder} holds files, and none of them says that it is {kit.Name}"
            else List.tryPick (full >> Registry.codeProblem folder) names |> Option.orElse (List.tryPick (full >> inTheWay) ours)
        match problem with
        | Some why -> Error $"{why}. So nothing was written; move it away yourself, then run this again"
        | None ->
            // first the file by which the folder is ours: what an interruption leaves can then be repaired
            let isMark (name: string) = kit.Mark |> Option.exists (fun (file, _) -> file = name)
            let result =
                [ for name in List.sortBy (isMark >> not) ours do fun () -> Registry.writeCode folder (full name) (Text.Encoding.UTF8.GetString kit.Files.Value[name])
                  for name in others do fun () -> Registry.deleteCode folder (full name) ]
                |> List.tryPick (fun change -> match change () with Error e -> Some e | Ok() -> None)
            match result with
            | Some e -> Error e
            | None -> Ok { Written = ours; TakenAway = others }
    with :? IOException | :? UnauthorizedAccessException as ex -> Error ex.Message

/// For `reins update`: a folder that is there follows this reins; none is made.
let keep () : string list =
    kits
    |> List.collect (fun kit ->
        match differences kit with
        | None | Some [] -> []
        | Some _ ->
            match write kit with
            | Ok w -> [ $"{kit.Name} was brought in step ({inWords w}); {kit.Anew}" ]
            | Error e -> [ $"{kit.Name} was not brought in step: {e}" ])

/// `reins setup plugin`: 0, or 1 when the folder could not be written.
let setup (kit: Kit) (out: TextWriter) (err: TextWriter) : int =
    match write kit with
    | Error e ->
        err.WriteLine $"ERROR {e}"
        1
    | Ok w ->
        let folder = kit.Folder()
        out.WriteLine $"""{Char.ToUpperInvariant kit.Name[0]}{kit.Name.Substring 1} is in {folder} ({(match inWords w with "" -> "it was up to date" | said -> said)}). reins update keeps it in step."""
        for line in kit.Words folder do out.WriteLine line
        0
