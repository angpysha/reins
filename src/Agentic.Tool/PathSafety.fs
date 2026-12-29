module Agentic.Tool.PathSafety

// Path safety (spec 014, fixes after the T090 retest: N1).
//
// Rule: the tool never creates, changes or deletes anything whose canonical (fully resolved) path is outside the
// project root it was given. The only exception is the per-user state directory (workspace registry, hub), which
// is written by Registry.fs and never through these helpers.
//   (a) every write, copy, delete, move under the project goes through `guardWrite` / `guardDelete`: the real
//       path (links followed on every segment) must stay inside the real project root, else `UnsafePath`;
//   (b) a link in `.agents/` or a host folder that resolves outside the root (or loops) is never followed:
//       `repairLinks` deletes the link itself, WARNs with link and target, and puts an empty real folder in place
//       of a folder link so the tool rebuilds the entry locally;
//   (c) `deleteTree` and `copyTree` never traverse a link (a link is deleted, or skipped when copying);
//   (d) links are made only by the pwsh sync, which refuses a link whose target resolves to itself or inside itself.
// A link is anything with a link target or the reparse-point attribute (Windows junctions and directory symlinks).

open System
open System.IO

exception UnsafePath of string

let private sep = string Path.DirectorySeparatorChar

let private trimSep (p: string) = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

/// True for a symbolic link, a junction or any reparse point (never follows it).
let isLink (path: string) : bool =
    try
        let info: FileSystemInfo =
            if Directory.Exists path then DirectoryInfo(path) :> FileSystemInfo else FileInfo(path) :> FileSystemInfo
        info.Exists && (not (isNull info.LinkTarget) || info.Attributes.HasFlag FileAttributes.ReparsePoint)
        || (not info.Exists && not (isNull info.LinkTarget)) // a dangling link
    with _ ->
        false

/// The target of one link, absolute (a relative target is resolved from the link's folder); None for no link.
let linkTarget (path: string) : string option =
    try
        let info: FileSystemInfo =
            if Directory.Exists path then DirectoryInfo(path) :> FileSystemInfo else FileInfo(path) :> FileSystemInfo
        match info.LinkTarget with
        | null -> None
        | t ->
            let parent = Path.GetDirectoryName(Path.GetFullPath path) |> Option.ofObj |> Option.defaultValue "."
            Some(Path.GetFullPath(if Path.IsPathRooted t then t else Path.Combine(parent, t)))
    with _ ->
        None

/// Canonical path: every link on every segment followed (at most 40 hops). A path that does not exist yet keeps
/// its missing tail as written. A link loop raises `UnsafePath`.
let realPath (path: string) : string =
    let full = Path.GetFullPath path
    let root = Path.GetPathRoot full |> Option.ofObj |> Option.defaultValue sep
    let rec walk (cur: string) (rest: string list) (hops: int) : string =
        match rest with
        | [] -> cur
        | seg :: tail ->
            let next = Path.Combine(cur, seg)
            match linkTarget next with
            | Some t ->
                if hops > 40 then raise (UnsafePath $"link loop at {next}")
                // restart from the target, which may itself contain links
                let tFull = Path.GetFullPath t
                let tRoot = Path.GetPathRoot tFull |> Option.ofObj |> Option.defaultValue sep
                let tSegs = tFull.Substring(tRoot.Length).Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList
                walk tRoot (tSegs @ tail) (hops + 1)
            | None -> walk next tail hops
    let segs = full.Substring(root.Length).Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries) |> Array.toList
    walk root segs 0

module private NativeName =
    open System.Runtime.InteropServices

    [<DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)>]
    extern int getattrlist(string path, byte[] attributes, byte[] buffer, unativeint size, uint32 options)

/// The file systems that answer the call below with the name as stored. ExFAT, FAT and others give back the spelling they
/// were asked with, so a wrong one would pass for right.
let private namingSystems = set [ "apfs"; "hfs" ]

/// The file system of the folder at `path` keeps names in a way that `storedName` can ask for. Decided for each folder, not
/// once for a path: a mounted volume can lie anywhere below. False when it is not known.
let givesStoredNames (path: string) : bool =
    OperatingSystem.IsMacOS()
    && (try namingSystems.Contains((DriveInfo path).DriveFormat.ToLowerInvariant()) with _ -> false)

/// The name of an entry as its folder holds it, asked for with one call; None when the entry cannot be read. A link is not
/// followed. Only where `givesStoredNames` holds for the folder and for the entry (it can be a mounted volume).
let storedName (path: string) : string option =
    if not (OperatingSystem.IsMacOS()) then None
    else
        try
            let wanted = Array.zeroCreate<byte> 24
            wanted[0] <- 5uy // ATTR_BIT_MAP_COUNT
            wanted[4] <- 1uy // ATTR_CMN_NAME
            let answer = Array.zeroCreate<byte> 1100
            if NativeName.getattrlist(path, wanted, answer, unativeint answer.Length, 1u (* FSOPT_NOFOLLOW *)) <> 0 then None
            else
                // the length of the answer, then where the name starts (counted from here) and its length with the final zero
                let start = 4 + BitConverter.ToInt32(answer, 4)
                let length = int (BitConverter.ToUInt32(answer, 8)) - 1
                Some(Text.Encoding.UTF8.GetString(answer, start, length))
        with _ ->
            None

/// `onDiskCase` with the two questions to the file system given, so that a test can play a volume that echoes names.
let onDiskCaseWith (gives: string -> bool) (stored: string -> string option) (path: string) : string =
    let full = Path.GetFullPath path
    let root = Path.GetPathRoot full |> Option.ofObj |> Option.defaultValue sep
    let segs = full.Substring(root.Length).Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)
    let mutable cur = root
    let mutable onDisk = true
    for seg in segs do
        let next = Path.Combine(cur, seg)
        // The name is right as written: the folder, which may hold thousands of entries, need not be read.
        if onDisk && gives cur && gives next && stored next = Some seg then cur <- next
        elif onDisk then
            let entries = try (if Directory.Exists cur then Directory.GetFileSystemEntries cur else [||]) with _ -> [||]
            let exact = entries |> Array.exists (fun e -> String.Equals(Path.GetFileName e, seg, StringComparison.Ordinal))
            let present = File.Exists next || Directory.Exists next
            if exact then cur <- next
            else
                match entries |> Array.filter (fun e -> String.Equals(Path.GetFileName e, seg, StringComparison.OrdinalIgnoreCase)) with
                | [| one |] when present -> cur <- Path.Combine(cur, Path.GetFileName one)
                | _ ->
                    cur <- next
                    onDisk <- present
        else
            cur <- next
    cur

/// E13: `path` (made absolute) with every existing segment spelled as the directory lists it. On a case-insensitive
/// file system (macOS default, Windows) `SRC/A.txt` and `src/a.txt` name the same file; this gives the one spelling
/// git and every string comparison see. A segment is respelled only when the given spelling exists and the folder
/// holds exactly one entry equal to it ignoring case (so a case-sensitive file system is never changed).
let onDiskCase (path: string) : string = onDiskCaseWith givesStoredNames storedName path

/// True when `a` and `b` name the same entry of `folder`: letters of another case are the same name only on a disk that does
/// not tell them apart, and the disk is asked (macOS has both kinds). `exists` answers for a path.
let sameNameWith (exists: string -> bool) (folder: string) (a: string) (b: string) : bool =
    let flipped (name: string) = name |> String.map (fun c -> if Char.IsUpper c then Char.ToLowerInvariant c else Char.ToUpperInvariant c)
    let rec ignoresCase (dir: string) =
        match Path.GetDirectoryName(dir.TrimEnd('/', '\\')) |> Option.ofObj with
        | None -> false
        | Some parent ->
            let name = Path.GetFileName(dir.TrimEnd('/', '\\')) |> string
            if flipped name <> name && exists dir then exists (Path.Combine(parent, flipped name)) else ignoresCase parent
    a = b || (a.Equals(b, StringComparison.OrdinalIgnoreCase) && ignoresCase folder)

let sameName (folder: string) (a: string) (b: string) : bool = sameNameWith Path.Exists folder a b

let private comparison =
    if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then StringComparison.OrdinalIgnoreCase
    else StringComparison.Ordinal

/// True when `path` (already canonical) is `root` or inside it (both canonical).
let isUnder (root: string) (path: string) : bool =
    let r = trimSep root
    let p = trimSep path
    String.Equals(r, p, comparison) || p.StartsWith(r + sep, comparison)

/// Where `rel` lies on the disk, for a reader that follows no link. None: it is a link, lies behind one or outside `root`, or no file
/// can have this name. `rel` is the path as git writes it, so on Windows it has no backslash, and its slashes are turned:
/// no place would be equal to its real path else.
let plainPlace (root: string) (rel: string) : string option =
    try
        let root = realPath root
        let file = Path.Combine(root, (if OperatingSystem.IsWindows() then rel.Replace('/', '\\') else rel))
        if (OperatingSystem.IsWindows() && rel.Contains '\\') || isLink file || realPath file <> file || not (isUnder root file) then None else Some file
    with _ -> None

/// R4: true when the project-relative `rel` (a declared file, a glob, an artifact) leads outside `root` through the
/// file system: the real path (links followed on every existing segment) of its literal part, the segments before the
/// first wildcard, is not inside the real project root. A link loop counts as outside. Lexical checks
/// (`HandoffRules.fileEntryProblem`) come first; this one needs the disk.
let escapesProject (root: string) (rel: string) : bool =
    if String.IsNullOrWhiteSpace rel then false
    else
        let segs =
            rel.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun s -> s <> ".")
            |> Array.takeWhile (fun s -> not (s.Contains('*') || s.Contains('?') || s.Contains('[')))
        if segs.Length = 0 then false
        else
            try
                let rootReal = realPath root
                let real = realPath (Path.Combine(Array.append [| root |] segs))
                not (isUnder rootReal real)
            with _ ->
                true

// ---------------------------------------------------------------------------
// Q11: hard-link count of a regular file (a second name of a file outside the project). .NET has no API for it, so
// one native call per OS: GetFileInformationByHandle (Windows), lstat (macOS: `lstat$INODE64` on x64, st_nlink u16 at
// offset 6; Linux glibc: x64 st_nlink u64 at offset 16, arm64 u32 at offset 20). None when it cannot be read
// (other platforms, older libc): the caller then does not refuse on it.
// ---------------------------------------------------------------------------

module private Native =
    open System.Runtime.InteropServices

    [<DllImport("libc", EntryPoint = "lstat", SetLastError = true)>]
    extern int lstat(string path, byte[] buf)

    [<DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)>]
    extern int lstat64mac(string path, byte[] buf)

    [<DllImport("libc", EntryPoint = "link", SetLastError = true)>]
    extern int link(string existing, string name)

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type ByHandleFileInformation =
        val mutable FileAttributes: uint32
        val mutable CreationTimeLow: uint32
        val mutable CreationTimeHigh: uint32
        val mutable LastAccessTimeLow: uint32
        val mutable LastAccessTimeHigh: uint32
        val mutable LastWriteTimeLow: uint32
        val mutable LastWriteTimeHigh: uint32
        val mutable VolumeSerialNumber: uint32
        val mutable FileSizeHigh: uint32
        val mutable FileSizeLow: uint32
        val mutable NumberOfLinks: uint32
        val mutable FileIndexHigh: uint32
        val mutable FileIndexLow: uint32

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, ByHandleFileInformation& info)

/// What `lstat` says of a path, and where its mode stands in it: in two bytes on macOS, in four on Linux. None when that is not known.
let private statOf (path: string) : (byte[] * int) option =
    let buf = Array.zeroCreate<byte> 512
    let isX64 = Runtime.InteropServices.RuntimeInformation.ProcessArchitecture = Runtime.InteropServices.Architecture.X64
    let isArm = Runtime.InteropServices.RuntimeInformation.ProcessArchitecture = Runtime.InteropServices.Architecture.Arm64
    if OperatingSystem.IsMacOS() then (if (if isX64 then Native.lstat64mac(path, buf) else Native.lstat(path, buf)) = 0 then Some(buf, 4) else None)
    elif OperatingSystem.IsLinux() && (isX64 || isArm) && Native.lstat(path, buf) = 0 then Some(buf, (if isX64 then 24 else 16))
    else None

/// A pipe, a socket or a device, also behind a link: whoever opens a pipe to read it waits until somebody writes. False when that is
/// not known.
let isSpecialFile (path: string) : bool =
    try
        match statOf (if isLink path then realPath path else path) with
        | Some(buf, mode) -> (let kind = int (BitConverter.ToUInt16(buf, mode)) &&& 0xF000 in kind <> 0x8000 && kind <> 0x4000)
        | None -> false
    with _ -> false

/// Number of hard links of a regular file (never follows a link); None when unknown.
let hardLinkCount (path: string) : int option =
    try
        if not (File.Exists path) || isLink path then None
        elif OperatingSystem.IsWindows() then
            use h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            let mutable info = Native.ByHandleFileInformation()
            if Native.GetFileInformationByHandle(h, &info) then Some(int info.NumberOfLinks) else None
        else
            match statOf path with
            | Some(buf, 4) -> Some(int (BitConverter.ToUInt16(buf, 6)))
            | Some(buf, 24) -> Some(int (BitConverter.ToUInt64(buf, 16)))
            | Some(buf, _) -> Some(int (BitConverter.ToUInt32(buf, 20)))
            | None -> None
    with _ ->
        None

/// The project root the current command works on (set once per command); None = no guard (unit tests of
/// unrelated modules, catalog-only commands).
/// Per async flow (AsyncLocal), so parallel tests do not see each other's root.
let private rootCell = Threading.AsyncLocal<string option>()

let root () : string option =
    match box rootCell.Value with
    | null -> None
    | _ -> rootCell.Value

let setRoot (r: string) = rootCell.Value <- Some(realPath r)
let clearRoot () = rootCell.Value <- None

/// Inside `withFolder`: the one folder that may be written.
let private folderCell = Threading.AsyncLocal<string option>()

let private refuse (op: string) (path: string) (real: string) (r: string) =
    raise (
        UnsafePath
            $"refused to {op} {path}: it resolves to {real}, outside the project {r}; nothing was written. Replace the link on that path with a real file or folder inside the project, then run the command again (path safety, contracts/registries.md)"
    )

/// Run `f` with `r` as the guarded root (a catalog checkout for `skills update`, a temp clone folder), then restore.
let withRoot (r: string) (f: unit -> 'a) : 'a =
    let before = root ()
    setRoot r
    try
        f ()
    finally
        match before with
        | Some b -> rootCell.Value <- Some b
        | None -> clearRoot ()

/// Run `f` with the project `owner` as the guarded root, and of it only `folder` (inside it, links followed): what a
/// command writes into the main folder of a linked worktree, such as the memory.
let withFolder (owner: string) (folder: string) (f: unit -> 'a) : 'a =
    let real, r = realPath folder, realPath owner
    if not (isUnder r real) then refuse "write in" folder real r
    let before = folderCell.Value
    folderCell.Value <- Some real
    try withRoot owner f finally folderCell.Value <- before

/// The guarded root, or the one folder of it that is open now, when `real` is outside of it.
let private outside (r: string) (real: string) : string option =
    match folderCell.Value with
    | _ when not (isUnder r real) -> Some r
    | Some only when not (isUnder only real) -> Some only
    | _ -> None

/// P1 (fourth fix round of D): an observer told about every path the tool wrote, moved or deleted through this
/// module (after the operation). `Protected.fs` installs it to record the tool's own writes, so the protected-area
/// fingerprint check at `step done` can tell the tool's writes from an agent's by content. Per async flow, like the root.
/// The observer gets `false` right before a file operation (the content the tool is about to replace) and `true`
/// right after it.
let private observerCell = Threading.AsyncLocal<(bool -> string -> unit) option>()

let setWriteObserver (f: (bool -> string -> unit) option) = observerCell.Value <- f

/// Run `f` without the observer: writes outside any project, whose journal would be nobody's.
let unobserved (f: unit -> 'a) : 'a =
    let before = observerCell.Value
    observerCell.Value <- None
    try f () finally observerCell.Value <- before

let private notify (after: bool) (path: string) =
    match box observerCell.Value with
    | null -> ()
    | _ ->
        match observerCell.Value with
        | Some f -> (try f after path with _ -> ())
        | None -> ()

let private observed (path: string) = notify true path
let private observing (path: string) = notify false path

/// Every file below `dir` (links listed, never entered), for observing a directory move.
let private filesBelow (dir: string) : string list =
    let acc = ResizeArray<string>()
    let rec walk (d: string) =
        for e in (try Directory.GetFileSystemEntries d with _ -> [||]) do
            if isLink e || File.Exists e then acc.Add e
            elif Directory.Exists e then walk e
    (try walk dir with _ -> ())
    acc |> Seq.toList

/// Before writing or copying to `path`: the real path, links followed also on the last segment, stays inside.
let guardWrite (op: string) (path: string) =
    match root () with
    | None -> ()
    | Some r ->
        let real = try realPath path with UnsafePath m -> raise (UnsafePath $"refused to {op} {path}: {m}")
        outside r real |> Option.iter (refuse op path real)

/// Before deleting `path`: the real path of its parent stays inside (the entry itself may be a link: only the
/// link is deleted).
let guardDelete (op: string) (path: string) =
    match root () with
    | None -> ()
    | Some r ->
        let full = Path.GetFullPath path
        let parent = Path.GetDirectoryName full |> Option.ofObj |> Option.defaultValue full
        let real = try Path.Combine(realPath parent, Path.GetFileName full) with UnsafePath m -> raise (UnsafePath $"refused to {op} {path}: {m}")
        outside r real |> Option.iter (refuse op path real)

/// Delete a link itself, never its target.
let deleteLink (path: string) =
    guardDelete "delete link" path
    let info: FileSystemInfo =
        if Directory.Exists path || DirectoryInfo(path).Attributes.HasFlag FileAttributes.Directory then
            DirectoryInfo(path) :> FileSystemInfo
        else
            FileInfo(path) :> FileSystemInfo
    info.Delete()

/// Recursive delete that never traverses a link: a link (also a junction) is deleted as a link.
let rec deleteTree (path: string) =
    if isLink path then
        deleteLink path
        observed path
    elif Directory.Exists path then
        guardDelete "delete" path
        for e in Directory.GetFileSystemEntries path do
            deleteTree e
        Directory.Delete path
    elif File.Exists path then
        guardDelete "delete" path
        File.SetAttributes(path, FileAttributes.Normal)
        File.Delete path
        observed path

/// Delete a file. A file link whose target leaves the project (a state file linked elsewhere) is refused, not
/// removed: the user decides what to do with it (decision 2 after retest 2).
let deleteFile (path: string) =
    if isLink path then
        guardWrite "delete" path
        deleteLink path
        observed path
    elif File.Exists path then
        guardDelete "delete" path
        observing path
        File.Delete path
        observed path

let createDir (path: string) =
    guardWrite "create" path
    Directory.CreateDirectory path |> ignore

let writeAllText (path: string) (text: string) =
    guardWrite "write" path
    observing path
    File.WriteAllText(path, text)
    observed path

let private temporaryRx = Text.RegularExpressions.Regex(@"\A(.+)\.[0-9a-f]{32}\.tmp\z", Text.RegularExpressions.RegexOptions.Singleline)

/// The file that a temporary one was to become, when a write that was cut off left `path` (`replaceTextWith`, `SafeFile.WriteNew`).
let becomes (path: string) : string option = match temporaryRx.Match path with m when m.Success -> Some m.Groups[1].Value | _ -> None

/// All of `text`, or the file as it was: written beside it and then renamed, so no reader meets half of it. A link stays a link
/// (its target is written), and the rights stay. Not guarded: see `SafeFile.Replace`.
let replaceTextWith (rename: string -> string -> unit) (path: string) (text: string) =
    let target = if isLink path then realPath path else path
    if hardLinkCount target |> Option.exists (fun n -> n > 1) then File.WriteAllText(target, text)
    else
        let isThere = File.Exists target
        // a rename asks nobody for the right to write the file itself
        if isThere then (new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite ||| FileShare.Delete)).Dispose()
        let part = $"{target}.{Guid.NewGuid():N}.tmp"
        try
            try
                let how = FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None)
                let mode = if isThere && not (OperatingSystem.IsWindows()) then Some(File.GetUnixFileMode target) else None
                mode |> Option.iter (fun m -> how.UnixCreateMode <- m)
                using (new StreamWriter(part, how)) (fun w -> w.Write text)
                // the file is made without the rights of the umask
                mode |> Option.iter (fun m -> File.SetUnixFileMode(part, m))
                // a program that looks into it, or a file system that cannot replace a file
                try rename part target with :? IOException when File.Exists target -> File.WriteAllText(target, text)
            // nobody may make a file in this folder
            with :? UnauthorizedAccessException -> File.WriteAllText(target, text)
        finally
            File.Delete part

let replaceText = replaceTextWith (fun part target -> File.Move(part, target, true))

let writeAllTextEnc (path: string) (text: string) (enc: Text.Encoding) =
    guardWrite "write" path
    observing path
    File.WriteAllText(path, text, enc)
    observed path

let copyFile (src: string) (dst: string) (overwrite: bool) =
    guardWrite "copy to" dst
    observing dst
    File.Copy(src, dst, overwrite)
    observed dst

let moveDir (src: string) (dst: string) =
    guardDelete "move" src
    guardWrite "move to" dst
    let before = filesBelow src
    Directory.Move(src, dst)
    for f in before do observed f
    for f in filesBelow dst do observed f

/// Rename a folder in place, with everything in it. Nothing is told to the write observer: only the name changes, and a
/// walk over a large tree would take the time the rename saves.
let renameDir (src: string) (dst: string) =
    guardDelete "move" src
    guardWrite "move to" dst
    Directory.Move(src, dst)

/// Recursive copy that never traverses a link in the source (links are skipped) and guards every target.
let rec copyTree (src: string) (dst: string) =
    if Directory.Exists src && not (isLink src) then
        createDir dst
        for f in Directory.GetFiles src do
            if not (isLink f) then copyFile f (Path.Combine(dst, Path.GetFileName f)) true
        for d in Directory.GetDirectories src do
            if not (isLink d) then copyTree d (Path.Combine(dst, Path.GetFileName d))

/// What `repairLinks` found for one link (pure description, for tests and output).
type LinkFix =
    { Link: string
      Target: string
      /// The link pointed at a folder (or nothing): an empty real folder is put in its place.
      WasFolder: bool
      Reason: string }

/// The host folders `repairLinks` checks (decision 3 after retest 2: only folders and entries the tool manages).
let scanRoots = [ ".claude"; ".cursor"; ".windsurf" ]

/// The kind folders inside a host folder that the tool manages.
let hostKinds = [ "agents"; "skills"; "rules" ]

/// True when a link target follows the old sync pattern `<some path>/.agents/<kind>[/<name>]`.
let isOldSyncTarget (kind: string) (rawTarget: string) : bool =
    let t = rawTarget.Replace('\\', '/').TrimEnd('/')
    let marker = $"/.agents/{kind}"
    let i = t.LastIndexOf(marker, StringComparison.Ordinal)
    i >= 0
    && (let rest = t.Substring(i + marker.Length)
        rest = "" || (rest.StartsWith("/") && not (rest.Substring(1).Contains("/"))))

/// Classify one link against the canonical project root: None = safe (resolves inside, no loop).
let classifyLink (rootReal: string) (link: string) : LinkFix option =
    let target = defaultArg (linkTarget link) "?"
    let folderish = Directory.Exists link || DirectoryInfo(link).Attributes.HasFlag FileAttributes.Directory || not (File.Exists link)
    match (try Ok(realPath link) with UnsafePath m -> Error m) with
    | Error m -> Some { Link = link; Target = target; WasFolder = folderish; Reason = $"loops ({m})" }
    | Ok real ->
        if not (isUnder rootReal real) then
            Some { Link = link; Target = real; WasFolder = folderish; Reason = "resolves outside the project" }
        elif isUnder real (Path.GetFullPath link) && not (String.Equals(trimSep real, trimSep (Path.GetFullPath link), comparison)) then
            Some { Link = link; Target = real; WasFolder = folderish; Reason = "points into itself" }
        else
            None

/// (b) as narrowed by decision 3: a host folder (`.claude`), its kind folders (`.claude/skills`) and the entries of
/// those whose name the tool manages (`managed kind name`) or whose target follows the old sync pattern are the
/// tool's. Such a link that resolves outside `target`, loops or points into itself is removed (the link only), with a
/// WARN; a folder or kind-folder link becomes an empty real folder that apply/sync fill. Every other link is the
/// user's and is left exactly as it is (writes through it are refused by the guard). Returns what was fixed.
let repairLinks (target: string) (managed: string -> string -> bool) (warn: string -> unit) : LinkFix list =
    let rootReal = realPath target
    let fixes = ResizeArray<LinkFix>()
    let fix (p: string) (makeFolder: bool) =
        match classifyLink rootReal p with
        | Some f ->
            let info: FileSystemInfo =
                if Directory.Exists p || DirectoryInfo(p).Attributes.HasFlag FileAttributes.Directory then
                    DirectoryInfo(p) :> FileSystemInfo
                else
                    FileInfo(p) :> FileSystemInfo
            info.Delete()
            if makeFolder then Directory.CreateDirectory p |> ignore
            let rel = Path.GetRelativePath(target, p).Replace('\\', '/')
            let tail = if makeFolder then "; an empty folder is in its place and is filled again by apply/sync" else "; sync links the project's own copy again"
            warn $"WARN removed link {rel} -> {f.Target} ({f.Reason}); the tool never writes through it{tail}"
            fixes.Add f
        | None -> ()
    for top in scanRoots do
        let t = Path.Combine(target, top)
        if isLink t then fix t true
        if Directory.Exists t && not (isLink t) then
            for kind in hostKinds do
                let k = Path.Combine(t, kind)
                if isLink k then
                    // R15: a kind-folder link is the tool's only when the old sync made it (`<x>/.agents/<kind>`) or it
                    // is unusable (loops, points into itself). A user's own folder link (`.claude/agents -> <elsewhere>`)
                    // is kept: never deleted, never followed; sync then skips that kind with a WARN.
                    let raw = defaultArg (linkTarget k) ""
                    match classifyLink rootReal k with
                    | Some f when isOldSyncTarget kind raw || f.Reason <> "resolves outside the project" -> fix k true
                    | Some f ->
                        let rel = Path.GetRelativePath(target, k).Replace('\\', '/')
                        warn $"WARN kept user link {rel} -> {f.Target} (it leaves the project and was not made by the tool): {kind} cannot be projected into it; replace it with a real folder to project them (the tool never writes through it)"
                    | None -> ()
                if Directory.Exists k && not (isLink k) then
                    for e in Directory.GetFileSystemEntries k |> Array.sort do
                        if isLink e then
                            let name = Path.GetFileName e
                            let raw = defaultArg (linkTarget e) ""
                            // E16: only a link the tool made may go: a managed name (catalog or project entry) whose
                            // target is the old sync's `<x>/.agents/<kind>/<same name>`, or one that loops or points
                            // into itself (unusable for anyone). Any other link is the user's: left, never followed.
                            let lastSeg = Path.GetFileName(raw.Replace('\\', '/').TrimEnd('/'))
                            let oldSync = isOldSyncTarget kind raw && String.Equals(lastSeg, name, comparison)
                            if managed kind name then
                                match classifyLink rootReal e with
                                | Some f when f.Reason <> "resolves outside the project" || oldSync -> fix e false
                                | Some f ->
                                    let rel = Path.GetRelativePath(target, e).Replace('\\', '/')
                                    warn $"WARN link {rel} -> {f.Target} resolves outside the project and was not made by the tool; left as is (the tool never writes through it)"
                                | None -> ()
    List.ofSeq fixes

/// D14: whole-folder links `.<host>/<kind> -> <project>/.agents/<kind>` that the old sync made for a host that is
/// not installed now. Removed only when the link resolves exactly to this project's `.agents/<kind>`; any other
/// link of such a host is left (WARN).
let removeOldHostFolderLinks (target: string) (installedHosts: string list) (out: string -> unit) (warn: string -> unit) =
    let rootReal = realPath target
    for (host, folder) in [ "cursor", ".cursor"; "claude", ".claude"; "windsurf", ".windsurf" ] do
        if not (List.contains host installedHosts) then
            let hostDir = Path.Combine(target, folder)
            if Directory.Exists hostDir && not (isLink hostDir) then
                for kind in [ "agents"; "skills"; "rules" ] do
                    let l = Path.Combine(hostDir, kind)
                    if isLink l then
                        let expected = Path.Combine(rootReal, ".agents", kind)
                        match (try Some(realPath l) with UnsafePath _ -> None) with
                        | Some real when String.Equals(trimSep real, trimSep expected, comparison) ->
                            DirectoryInfo(l).Delete()
                            out $"OK removed {folder}/{kind} (a whole-folder link the old sync made for host {host}, which is not installed; it exposed .agents/{kind} to that host)"
                        | _ ->
                            warn $"WARN {folder}/{kind} is a link for host {host}, which is not installed, and not the old sync's link to .agents/{kind}; left as is"

/// Drop-in replacements for the `File` and `Directory` calls of the modules that write under the project (Apply,
/// Placement, LegacyCleanup, OverlayPreserve, PipelineHome helpers, SkillsCli): same shape, every call guarded.
type SafeFile =
    static member WriteAllText(path: string, text: string) = writeAllText path text
    static member Replace(path: string, text: string) =
        guardWrite "write" path
        observing path
        replaceText path text
        observed path
    static member AppendAllText(path: string, text: string) =
        guardWrite "append to" path
        observing path
        File.AppendAllText(path, text)
        observed path
    static member WriteAllBytes(path: string, bytes: byte[]) =
        guardWrite "write" path
        observing path
        File.WriteAllBytes(path, bytes)
        observed path
    static member Move(src: string, dst: string, overwrite: bool) =
        guardDelete "move" src
        guardWrite "move to" dst
        observing src
        observing dst
        File.Move(src, dst, overwrite)
        observed src
        observed dst
    static member SetAttributes(path: string, a: FileAttributes) =
        guardWrite "change" path
        File.SetAttributes(path, a)
    /// A new file opened for writing (fails when it exists): the session lock file.
    static member CreateNewForWrite(path: string) : FileStream =
        guardWrite "create" path
        new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    /// A new file with this content (fails when it exists). Observed like every write, unlike an open stream. It gets its name
    /// only when all of it is written: a program that ends in between leaves a `.tmp` beside it, and never half a file.
    static member WriteNew(path: string, bytes: byte array) =
        guardWrite "create" path
        let write (file: string) =
            use fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            fs.Write(bytes, 0, bytes.Length)
        let part = $"{path}.{Guid.NewGuid():N}.tmp"
        try
            write part
            // Of two writers one must fail. The rename of Windows does that. Elsewhere `File.Move` looks first and then renames, so
            // both would win; a second name (`link`) is given only when the name is free. On a file system without such names the
            // file is written in place: one writer still fails, but a cut can leave half a file there.
            if OperatingSystem.IsWindows() then File.Move(part, path)
            elif (try Native.link(part, path) with _ -> -1) <> 0 then write path
        finally
            File.Delete part
        observed path
    static member WriteAllText(path: string, text: string, enc: Text.Encoding) = writeAllTextEnc path text enc
    static member Copy(src: string, dst: string, overwrite: bool) = copyFile src dst overwrite
    static member Copy(src: string, dst: string) = copyFile src dst false
    static member Delete(path: string) = deleteFile path
    static member Move(src: string, dst: string) =
        guardDelete "move" src
        guardWrite "move to" dst
        observing src
        observing dst
        File.Move(src, dst)
        observed src
        observed dst

type SafeDir =
    static member CreateDirectory(path: string) : DirectoryInfo =
        guardWrite "create" path
        Directory.CreateDirectory path
    /// Recursive or not, never traverses a link (a link is deleted as a link).
    static member Delete(path: string, recursive: bool) =
        if recursive || isLink path then deleteTree path
        else
            guardDelete "delete" path
            Directory.Delete path
    static member Delete(path: string) = SafeDir.Delete(path, false)
    static member Move(src: string, dst: string) = moveDir src dst
    static member Rename(src: string, dst: string) = renameDir src dst
