module Agentic.Tool.SpecKitBackup

// What a `specify` call can take away from the user, kept (spec 011).
//
// `specify integration use` writes the commands of a host again: ours, the core ones a preset extends, and those of the
// user's presets and extensions (for Claude Code; Copilot keeps the ones of extensions). `preset add|remove` and `extension
// add --force` do it for the active host and replace the package folder; the last one also writes `.specify/extensions.yml`
// again (specify 0.16.4). None of them asks or says so.
// So the first call that can write is preceded by a copy on disk, found by folder and not by Spec Kit's records, which may
// be missing. Afterwards the copies of files that did not change, or that held Spec Kit's own stock text, are deleted.
// A run that is killed leaves the whole copy; the state file below tells the next run about it.

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes

/// Runs `specify` with an argument list; true when it exits 0, and all it printed. Spec Kit writes its errors to stdout,
/// so both streams are read. A parameter of the functions that call it, so that tests can fail a single call.
type Runner = string list -> bool * string

// ---------------------------------------------------------------------------
// State between runs: exists only while something is unfinished or could not be repaired
// ---------------------------------------------------------------------------

/// `_code_agent/speckit-sync.json` (machine-local, not in git).
type State =
    { /// Copy made by a run that did not come to its end, relative to the project.
      Backup: string option
      /// The integration that was active before the commands of `Switched` were written, one after the other.
      Active: string option
      Switched: string list
      /// Fingerprint of the gaps that writing the commands again did not close.
      Unrepaired: string option }

let noState = { Backup = None; Active = None; Switched = []; Unrepaired = None }

let stateFile = "_code_agent/speckit-sync.json"
let statePath (target: string) = Path.Combine(target, stateFile)

let readState (target: string) : State =
    match Settings.tryParseObject (statePath target) with
    | None -> noState
    | Some o ->
        let text (name: string) =
            match o[name] with
            | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> Some(v.GetValue<string>())
            | _ -> None
        { Backup = text "backup"
          Active = text "active"
          Switched =
            (match o["switched"] with
             | :? JsonArray as a -> [ for x in a do match x with :? JsonValue as v when v.GetValueKind() = JsonValueKind.String -> yield v.GetValue<string>() | _ -> () ]
             | _ -> [])
          Unrepaired = text "unrepaired" }

let writeState (target: string) (s: State) : unit =
    let path = statePath target
    if s = noState then
        if File.Exists path then PathSafety.deleteFile path
    else
        let o = JsonObject()
        let put (name: string) (v: string option) = match v with Some x -> o[name] <- JsonValue.Create x | None -> ()
        put "backup" s.Backup
        put "active" s.Active
        if not s.Switched.IsEmpty then
            let a = JsonArray()
            for x in s.Switched do a.Add(JsonValue.Create x)
            o["switched"] <- a
        put "unrepaired" s.Unrepaired
        PathSafety.createDir (Path.GetDirectoryName path |> string)
        PathSafety.writeAllText path (o.ToJsonString() + "\n")

/// `readState` before a call that writes the file back.
let private readToWrite (target: string) : State =
    Settings.stopWhenUnreadable "the Spec Kit step" target [ stateFile ]
    readState target

let updateState (target: string) (f: State -> State) : unit =
    let s = readToWrite target
    let next = f s
    if next <> s then writeState target next

// ---------------------------------------------------------------------------
// Execute bits
// ---------------------------------------------------------------------------

/// `integration use` writes Spec Kit's stock scripts with mode 0644, and a command that runs one then stops with exit 126.
/// Gives every `.sh` with a `#!` line below `.specify/scripts` that has no execute bit one for each class that may read it,
/// as `specify init` does. Returns how many. Nothing to do on Windows.
let restoreExecuteBits (target: string) : int =
    let root = Path.Combine(target, ".specify", "scripts")
    if OperatingSystem.IsWindows() || not (Directory.Exists root) || PathSafety.isLink root then
        0
    else
        let execute = UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute ||| UnixFileMode.OtherExecute
        let isScript (f: string) =
            use s = File.OpenRead f
            s.ReadByte() = int '#' && s.ReadByte() = int '!'
        let mutable n = 0
        for f in Directory.GetFiles(root, "*.sh", SearchOption.AllDirectories) do
            try
                if not (PathSafety.isLink f) && PathSafety.isUnder (PathSafety.realPath root) (PathSafety.realPath f) && isScript f then
                    let mode = File.GetUnixFileMode f
                    if mode &&& execute = UnixFileMode.None then
                        let forRead (read: UnixFileMode) (exec: UnixFileMode) = if mode.HasFlag read then exec else UnixFileMode.None
                        File.SetUnixFileMode(
                            f,
                            mode
                            ||| UnixFileMode.UserExecute
                            ||| forRead UnixFileMode.GroupRead UnixFileMode.GroupExecute
                            ||| forRead UnixFileMode.OtherRead UnixFileMode.OtherExecute
                        )
                        n <- n + 1
            with ex ->
                eprintfn "WARN the execute bit of %s could not be set: %s" (Path.GetRelativePath(target, f)) ex.Message
        n

// ---------------------------------------------------------------------------
// The copy
// ---------------------------------------------------------------------------

let private sha (path: string) : string = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes path)).ToLowerInvariant()

/// Every record of Spec Kit (`.specify/integrations/*.manifest.json`): path -> sha256 of the stock text it wrote. A
/// command with preset text, or one the user edited, has another hash. An unreadable record says nothing.
let private stockHashes (target: string) : Set<string * string> =
    let dir = Path.Combine(target, ".specify", "integrations")
    if not (Directory.Exists dir) then
        Set.empty
    else
        Set.ofList
            [ for f in Directory.GetFiles(dir, "*.manifest.json") do
                  match Settings.tryParseObject f with
                  | Some o ->
                      match o["files"] with
                      | :? JsonObject as files ->
                          for KeyValue(path, hash) in files do
                              match hash with
                              | :? JsonValue as v when v.GetValueKind() = JsonValueKind.String ->
                                  yield path.Replace('\\', '/'), v.GetValue<string>().ToLowerInvariant()
                              | _ -> ()
                      | _ -> ()
                  | None -> () ]

let private entriesOf (dir: string) = try Directory.GetFileSystemEntries dir |> Array.toList with _ -> []

/// The files below `dir`, or `path` itself; folders for which `skip` holds and links to folders are left out.
let rec private filesOf (skip: string -> bool) (path: string) : string list =
    if Directory.Exists path then
        entriesOf path
        |> List.collect (fun e ->
            if Directory.Exists e && (PathSafety.isLink e || skip (string (Path.GetFileName e))) then [] else filesOf skip e)
    elif File.Exists path then [ path ]
    else []

/// Every `speckit*` command file of the project: the entries with that name in `.<host>/<folder>/` and one level deeper,
/// whatever host it is and whether Spec Kit knows it (`.agents/.backup` aside), and the files of Spec Kit's records.
let private commandFiles (target: string) (records: Set<string * string>) : string list =
    let isDir (p: string) = Directory.Exists p
    let ours (p: string) = (string (Path.GetFileName p)).StartsWith("speckit", StringComparison.OrdinalIgnoreCase)
    let hosts =
        entriesOf target
        |> List.filter (fun d ->
            let name = string (Path.GetFileName d)
            name.StartsWith '.' && name <> ".git" && name <> ".specify" && isDir d)
    let folders = hosts |> List.collect entriesOf |> List.filter (fun d -> isDir d && Path.GetFileName d <> Settings.backupDirName)
    let deeper = folders |> List.collect entriesOf |> List.filter (fun d -> isDir d && not (ours d))
    let named = (folders @ deeper) |> List.collect entriesOf |> List.filter ours |> List.collect (filesOf (fun _ -> false))
    let recorded =
        records
        |> Set.toList
        |> List.map (fun (p, _) -> Path.Combine(target, p))
        |> List.filter File.Exists
    named @ recorded

/// What a call can change besides the commands. The scripts and templates are here because Spec Kit replaces its stock
/// ones (another version of `specify`); the folders of the extensions only before a call with `--force`, which replaces one.
let private sharedFiles (target: string) (withExtensions: bool) : string list =
    let at (rel: string) = Path.Combine(target, ".specify", rel)
    let packages (folder: string) (own: string) =
        entriesOf (at folder)
        |> List.filter (fun d -> Directory.Exists d && not ((string (Path.GetFileName d)).StartsWith '.'))
        |> List.collect (filesOf (fun name -> name = own))
    [ yield! filesOf (fun _ -> false) (at "scripts")
      yield! filesOf (fun _ -> false) (at "templates")
      yield! filesOf (fun _ -> false) (at "extensions.yml")
      yield! packages "presets" ".composed"
      if withExtensions then yield! packages "extensions" ".specify-dev" ]

type private Kept = { Rel: string; Sha: string; Stock: bool }

type private Session =
    { Target: string
      mutable Root: string option
      mutable Files: Map<string, Kept>
      mutable Base: bool
      mutable Extensions: bool }

/// The session of the outermost `guarded`: the calls inside share one copy.
let private current = Threading.AsyncLocal<Session option>()

let private relTo (target: string) (path: string) = Path.GetRelativePath(target, path).Replace('\\', '/')

let private newRoot (target: string) =
    let backups = Path.Combine(target, ".agents", Settings.backupDirName)
    let stamp = DateTime.UtcNow.ToString "yyyyMMdd'T'HHmmss'Z'"
    Seq.initInfinite (fun i -> Path.Combine(backups, (if i = 0 then stamp else $"{stamp}-{i + 1}"), "speckit"))
    |> Seq.find (Directory.Exists >> not)

/// Make the copy, once per session (and once more for the extension folders).
let private before (s: Session) (withExtensions: bool) : unit =
    if not s.Base || (withExtensions && not s.Extensions) then
        let records = stockHashes s.Target
        let rootReal = PathSafety.realPath s.Target
        // A link that leads out of the project: Spec Kit replaces the link and never the file behind it.
        let inside (p: string) = try PathSafety.isUnder rootReal (PathSafety.realPath p) with _ -> false
        let files =
            (if s.Base then [] else commandFiles s.Target records) @ sharedFiles s.Target withExtensions
            |> List.map (fun p -> relTo s.Target p, p)
            |> List.distinctBy fst
            |> List.filter (fun (rel, p) -> not (s.Files.ContainsKey rel) && inside p)
        for (rel, path) in files do
            let root =
                match s.Root with
                | Some r -> r
                | None ->
                    let r = newRoot s.Target
                    s.Root <- Some r
                    updateState s.Target (fun st -> { st with Backup = Some(relTo s.Target r) })
                    r
            let copy = Path.Combine(root, rel)
            PathSafety.createDir (Path.GetDirectoryName copy |> string)
            PathSafety.copyFile path copy true
            let hash = sha copy
            s.Files <- s.Files.Add(rel, { Rel = rel; Sha = hash; Stock = records.Contains(rel, hash) })
        s.Base <- true
        s.Extensions <- s.Extensions || withExtensions

/// Where the copy of a file or folder of this session is, once it was made.
let copyOf (target: string) (rel: string) : string option =
    match current.Value with
    | Some s when s.Target = target -> s.Root |> Option.map (fun r -> Path.Combine(r, rel)) |> Option.filter (fun p -> Directory.Exists p || File.Exists p)
    | _ -> None

let rec private deleteEmptyFolders (dir: string) : unit =
    for d in Directory.GetDirectories dir do deleteEmptyFolders d
    if Array.isEmpty (Directory.GetFileSystemEntries dir) then PathSafety.deleteTree dir

/// `.specify/presets/<id>` of a file in it: a package is kept whole or not at all, so that it can be installed again.
let private packageOf (rel: string) : string option =
    match rel.Split '/' |> Array.toList with
    | ".specify" :: ("presets" | "extensions" as kind) :: id :: _ :: _ -> Some $".specify/{kind}/{id}"
    | _ -> None

/// Delete the copies nobody needs; the paths that are left and really changed or went away.
let private prune (s: Session) (root: string) : string list =
    let lost =
        [ for KeyValue(rel, k) in s.Files do
              let now = Path.Combine(s.Target, rel)
              if not k.Stock && not (File.Exists now && sha now = k.Sha) then yield rel ]
    let packages = lost |> List.choose packageOf |> Set.ofList
    let keep = Set.ofList lost
    for KeyValue(rel, _) in s.Files do
        if not (keep.Contains rel) && not (packageOf rel |> Option.exists packages.Contains) then
            PathSafety.deleteFile (Path.Combine(root, rel))
    deleteEmptyFolders root
    let stamp = Path.GetDirectoryName root |> string
    if Directory.Exists stamp && Array.isEmpty (Directory.GetFileSystemEntries stamp) then PathSafety.deleteTree stamp
    lost

let private finish (s: Session) : unit =
    try
        restoreExecuteBits s.Target |> ignore
        match s.Root with
        | None -> ()
        | Some root ->
            let rel = relTo s.Target root
            match prune s root with
            | [] -> ()
            | lost ->
                let shown = String.Join(", ", lost |> List.truncate 3) + (if lost.Length > 3 then ", ..." else "")
                printfn "OK Spec Kit changed or removed %d file(s) that were not its stock text; they are kept as they were in %s: %s" lost.Length rel shown
            updateState s.Target (fun st -> { st with Backup = None })
    with ex ->
        eprintfn "WARN the copies made before the Spec Kit calls were not tidied up (%s); see .agents/%s" ex.Message Settings.backupDirName

let private start (target: string) : Session =
    let earlier = readToWrite target
    match earlier.Backup with
    | None -> ()
    | Some rel ->
        if Directory.Exists(Path.Combine(target, rel)) then
            printfn "NOTE an earlier run was interrupted while it changed Spec Kit's files. All of them, as they were before it, are in %s" rel
        updateState target (fun st -> { st with Backup = None })
    match restoreExecuteBits target with
    | 0 -> ()
    | n -> printfn "OK set the execute bit again on %d Spec Kit script(s) that had lost it" n
    { Target = target; Root = None; Files = Map.empty; Base = false; Extensions = false }

let private wrap (s: Session) (run: Runner) : Runner =
    fun args ->
        match (try before s (List.contains "extension" args && List.contains "--force" args); None with ex -> Some ex.Message) with
        | None -> run args
        | Some why -> false, $"not run, because the files it may change could not be copied to .agents/{Settings.backupDirName} first: {why}"

/// Run `body` with a runner that makes the copy before its first call. A `guarded` inside another one of the same project
/// joins it, so that one command makes one copy and one message.
let guarded (target: string) (run: Runner) (body: Runner -> 'a) : 'a =
    match current.Value with
    | Some s when s.Target = target -> body (wrap s run)
    | outer ->
        let s = start target
        current.Value <- Some s
        try
            body (wrap s run)
        finally
            current.Value <- outer
            finish s
