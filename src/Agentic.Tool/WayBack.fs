module Agentic.Tool.WayBack

// Spec 022 step 4d (FR-032): from files to who approved them, the hurried approvals first. It says where to look and never what the
// cause is, and nothing is decided by it. Git is asked only here, by `reins pace back`.

open System
open System.IO
open System.Security.Cryptography
open System.Text

/// An approval of files: a line of `reins pace`, or a decision record that has none.
type Approval =
    { /// `Pace.Line.Id`; "" for a decision record.
      Id: string
      At: string
      Workspace: string
      Session: string
      /// `gate <id>` or `review round <n>`
      Question: string
      Way: string
      /// `Pace.Line.Hurried`, `ReadAt` and `Asked`
      Hurried: string
      ReadAt: string
      Asked: string
      /// The decision record; "" when there is none.
      Record: string
      /// The commit a repository stood on, by its folder.
      Commits: (string * string) list
      /// The approved files with the hash of their content, "" for one that is deleted. None: not kept.
      Files: (string * string option) list
      /// A line of before: it does not say which workspace it was a copy of, so only the path counts.
      ByPathOnly: bool }

/// A file that is asked about.
type Sought =
    { Path: string
      /// The hash of its content; "" when it is not there.
      Now: string
      /// Of the content before the change that is asked about.
      Before: string option
      /// The names git knows that it had, each with the time until which it had it.
      Names: (string * DateTime) list }

type Content =
    | Same
    /// It was as approved until the change that is asked about.
    | SameBefore
    | Changed
    | NotKnown

/// A file of an approval, and the one that is asked about.
type Kin = { Path: string; Then: string; Hash: string option; Content: Content }

let private emptyHash = Convert.ToHexStringLower(SHA256.HashData [||])

/// The file of `a` that `s` was. `isThere`: the file is there now.
let private kinOf (isThere: string -> bool) (s: Sought) (a: Approval) : Kin option =
    let hadName (path: string) =
        s.Names |> List.exists (fun (name, until) -> name = path && not a.ByPathOnly && (match RunGuard.parseTime a.At with Some at -> at < until | None -> false))
    let isContent (hash: string option) =
        match hash with
        // much is empty and the same file for that reason alone
        | Some h -> h <> "" && h <> emptyHash && (h = s.Now || Some h = s.Before)
        | None -> false
    [ fun (path, _) -> path = s.Path
      fun (path, _) -> hadName path
      fun (path, hash) -> not a.ByPathOnly && isContent hash && not (isThere path) ]
    |> List.tryPick (fun fits -> List.tryFind fits a.Files)
    |> Option.map (fun (path, hash) ->
        { Path = s.Path
          Then = path
          Hash = hash
          Content = (match hash with None -> NotKnown | Some h when h = s.Now -> Same | Some h when Some h = s.Before -> SameBefore | Some _ -> Changed) })

let private isHurried (a: Approval) = a.Hurried <> "" && a.ReadAt = ""

/// The approvals of the files `sought` (pure): the hurried ones, then those whose questions nobody answered, then the others; the
/// newest first in each.
let find (isThere: string -> bool) (sought: Sought list) (approvals: Approval list) : (Approval * Kin list) list =
    let group (a: Approval) = if isHurried a then 0 elif a.Asked = "skipped" || a.Asked = Pace.notAsked then 1 else 2
    approvals
    |> List.choose (fun a -> match List.choose (fun s -> kinOf isThere s a) sought with [] -> None | kin -> Some(a, kin))
    |> List.sortWith (fun (a, _) (b, _) -> match compare (group a) (group b) with 0 -> String.CompareOrdinal(b.At, a.At) | n -> n)

// ---------------------------------------------------------------------------
// What is kept
// ---------------------------------------------------------------------------

/// Files of `reins` itself that a gate shows beside those it asks about.
let private isRunFile (path: string) = path.StartsWith(".specify/workflows/runs/", StringComparison.Ordinal)

/// The approvals of the workspace `main` and its session copies. `project`: where its decision records are read.
let approvalsOf (project: string) (main: string) (records: GateRecords.Decision list) : Approval list =
    let ids = set [ for d in records do d.Id ]
    let isOurs (l: Pace.Line) = l.Record <> "" && ids.Contains l.Record
    let isNamed (l: Pace.Line) = (if l.Main = "" then l.Workspace else l.Main) = main
    // the folder of a workspace can be moved; its decision records go with it
    let lines = Pace.read () |> List.filter (fun l -> isNamed l || isOurs l)
    let known = set [ for l in lines do l.Record ]
    [ for l in lines do
          if not l.Files.IsEmpty then
              { Id = l.Id; At = l.At; Workspace = (if isNamed l || Directory.Exists l.Workspace then l.Workspace else main); Session = l.Session; Question = l.Question; Way = l.Way; Hurried = l.Hurried; ReadAt = l.ReadAt; Asked = l.Asked
                Record = l.Record; Commits = l.Commits; Files = [ for path, hash in l.Files -> path, Some hash ]; ByPathOnly = (l.Main = "" && not (isOurs l)) }
      for d in GateRecords.current records do
          if not (known.Contains d.Id) then
              let approval (question: string) (files: (string * string option) list) =
                  { Id = ""; At = d.At; Workspace = Pace.workspaceOf project; Session = d.Session; Question = question; Way = d.Source; Hurried = ""; ReadAt = ""; Asked = ""
                    Record = d.Id; Commits = []; Files = files; ByPathOnly = false }
              match d.Record, d.Review with
              | "review_answer", Some r ->
                  let round = ReviewAnswer.intOf r "round"
                  match [ for p in fst (ReviewAnswer.from r) do if p.State = "approved" && (p.ApprovedIn |> Option.forall ((=) round)) then p.Path, None ] with
                  | [] -> ()
                  | files -> approval $"review round {round}" files
              | "gate_verdict", _ when d.Answer = "approve" ->
                  match [ for s in d.Saw do if s.Sha256 <> "" && not (isRunFile s.Ref) then s.Ref, Some s.Sha256 ] with
                  | [] -> ()
                  | files -> approval $"gate {d.Gate}" files
              | _ -> () ]

// ---------------------------------------------------------------------------
// Git
// ---------------------------------------------------------------------------

let private limitMs = 60_000

/// A repository of the workspace: its folder relative to it, "" for the workspace itself.
type private Place = { Path: string; Folder: string }

let private inPlace (p: Place) (path: string) : string = if p.Path = "" then path else p.Path + "/" + path

let private placesOf (project: string) : Place list =
    [ { Path = ""; Folder = project }
      for r in Repos.listed project do { Path = r.Path; Folder = Repos.folderOf project r } ]
    |> List.filter (fun p -> Repos.isGitRepository p.Folder)

/// The place that holds `path` (relative to the workspace), and its name there.
let private placeOf (places: Place list) (path: string) : (Place * string) option =
    places
    |> List.filter (fun p -> p.Path = "" || path.StartsWith(p.Path + "/", StringComparison.Ordinal))
    |> List.sortByDescending (fun p -> p.Path.Length)
    |> List.tryHead
    |> Option.map (fun p -> p, (if p.Path = "" then path else path.Substring(p.Path.Length + 1)))

let private git (p: Place) (args: string list) : Result<string, string> = Repos.runGit p.Folder args limitMs

let private names (text: string) : string list = text.Split '\000' |> Array.filter (fun n -> n <> "" && not (n.EndsWith '/')) |> Array.toList

let private hashOf (bytes: byte[]) : string = Convert.ToHexStringLower(SHA256.HashData bytes)

/// The hashes of files (relative to the workspace) in the commit that `rev` gives for their place; None: not there.
let private hashesAt (places: Place list) (rev: Place -> string option) (paths: string list) : Map<string, string> =
    [ for (place, _), files in paths |> List.filter (fun p -> not (p.Contains '\n')) |> List.choose (fun p -> placeOf places p |> Option.map (fun (place, own) -> place, own, p)) |> List.groupBy (fun (place, _, _) -> place, ()) do
          match rev place with
          | None -> ()
          | Some rev ->
              match Repos.blobsFor [] place.Folder [ for _, own, _ in files -> $"{rev}:./{own}" ] limitMs with
              | Ok found -> for (_, _, path), blob in List.zip files found do match blob with Some(_, bytes) -> path, hashOf bytes | None -> ()
              | Error _ -> () ]
    |> Map.ofList

/// The renames in the commits since `since`, the newest first, and before them those that are not committed.
let private renamesIn (since: DateTime) (p: Place) : Result<(string * string * DateTime) list, string> =
    let rows (text: string) (at: DateTime) =
        ((at, []), text.Split '\n')
        ||> Array.fold (fun (at, found) row ->
            match row.TrimEnd('\r').Split '\t' with
            | [| head |] when head.StartsWith '\001' -> DateTimeOffset.FromUnixTimeSeconds(int64 (head.Substring 1)).UtcDateTime, found
            // git writes a name with special signs in quotes
            | [| state; old; next |] when state.StartsWith 'R' && not (old.StartsWith '"') && not (next.StartsWith '"') -> at, (inPlace p old, inPlace p next, at) :: found
            | _ -> at, found)
        |> snd
        |> List.rev
    let ask (args: string list) = git p ([ "-c"; "core.quotePath=false" ] @ args @ [ "--relative"; "-M"; "--diff-filter=R"; "--name-status" ])
    ask [ "log"; "--format=%x01%ct"; "--since=" + Runs.utcStamp since ]
    |> Result.map (fun log ->
        let open' = ask [ "diff"; "HEAD" ] |> Result.map (fun s -> rows s DateTime.MaxValue) |> Result.defaultValue []
        open' @ rows log DateTime.MaxValue)

/// The names `path` had, by renames with the newest first.
let private namesOf (renames: (string * string * DateTime) list) (path: string) : (string * DateTime) list =
    ((path, []), renames) ||> List.fold (fun (name, had) (old, next, at) -> if next = name then old, (old, at) :: had else name, had) |> snd |> List.rev

// ---------------------------------------------------------------------------
// Which files are asked about
// ---------------------------------------------------------------------------

/// What the human asks about: in words, the files, and the commit that held them before, by place.
type private Asked = { What: string; Files: string list; Before: Place -> string option }

let private counted (n: int) (one: string) = if n = 1 then $"1 {one}" else $"{n} {one}s"
let private short (commit: string) = commit.Substring(0, min 10 commit.Length)
let private nameOf (p: Place) = if p.Path = "" then "the workspace itself" else p.Path

let private ofCommit (what: string) (place: Place) (commit: string) : Result<Asked, string> =
    let parent = git place [ "rev-parse"; "--verify"; "--quiet"; commit + "^1^{commit}" ] |> Result.map (fun s -> s.Trim()) |> Result.toOption |> Option.filter ((<>) "")
    let shape = [ "-r"; "--no-renames"; "--name-only"; "--relative"; "-z" ]
    git place (match parent with Some p -> [ "diff-tree" ] @ shape @ [ p; commit ] | None -> [ "diff-tree"; "--root"; "--no-commit-id" ] @ shape @ [ commit ])
    |> Result.map (fun text ->
        let files = names text |> List.map (inPlace place)
        { What = $"""{counted files.Length "file"} of {what} {short commit} in {nameOf place}"""; Files = files; Before = (fun p -> if p = place then parent else None) })

/// The repository the command runs in, when it is one of the table.
let private here (project: string) (places: Place list) (cwd: string) : Place option =
    Repos.repoOf project (Repos.listed project) cwd |> Option.bind (fun r -> places |> List.tryFind (fun p -> p.Path = r.Path))

let private commitGiven (project: string) (places: Place list) (cwd: string) (rev: string) : Result<Asked, string> =
    let found =
        [ for p in places do
              match git p [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options"; rev + "^{commit}" ] with
              | Ok s when s.Trim() <> "" -> p, s.Trim()
              | _ -> () ]
    let near = here project places cwd |> Option.orElse (places |> List.tryFind (fun p -> p.Path = ""))
    match found |> List.tryFind (fun (p, _) -> Some p = near), found with
    | Some(p, commit), _ | None, [ p, commit ] -> ofCommit "commit" p commit
    | None, [] -> Error $"no commit {HandoffRules.oneLine rev} is known here"
    | None, several -> Error $"""{HandoffRules.oneLine rev} is a commit in {String.Join(", ", [ for p, _ in several -> nameOf p ])}; run the command in the folder of one of them"""

/// What is changed and not committed; when that is nothing, the last commit.
let private byItself (project: string) (places: Place list) (cwd: string) : Result<Asked, string> =
    let listed = Repos.listed project
    let changed (p: Place) =
        // a repository without a commit yet
        let head = if (git p [ "rev-parse"; "--verify"; "--quiet"; "HEAD" ]).IsOk then "HEAD" else RepoDiff.emptyTree p.Folder |> Option.defaultValue "HEAD"
        match git p [ "diff"; head; "--name-only"; "--no-renames"; "--relative"; "-z" ], git p [ "ls-files"; "--others"; "--exclude-standard"; "-z" ] with
        // to the repository of the workspace a listed repo is one new entry, or a link
        | Ok a, Ok b -> Ok(names a @ names b |> List.map (inPlace p) |> List.filter (fun f -> p.Path <> "" || (Repos.repoOf project listed f).IsNone))
        | Error e, _ | _, Error e -> Error $"git could not say what is changed in {nameOf p}: {HandoffRules.oneLine e}"
    let changes = places |> List.map changed
    match changes |> List.tryPick (function Error e -> Some e | Ok _ -> None), changes |> List.collect (Result.defaultValue []) |> List.distinct with
    | Some e, _ -> Error e
    | None, [] ->
        let last (p: Place) =
            match git p [ "log"; "-1"; "--format=%ct %H" ] with
            | Ok s when s.Trim() <> "" -> (match s.Trim().Split ' ' with [| at; commit |] -> Some(int64 at, p, commit) | _ -> None)
            | _ -> None
        match (match here project places cwd with Some p -> [ p ] | None -> places) |> List.choose last |> List.sortByDescending (fun (at, _, _) -> at) with
        | (_, p, commit) :: _ -> ofCommit "the last commit" p commit
        | [] -> Error "nothing is changed and there is no commit; name a file: reins pace back <path>"
    | None, files -> Ok { What = $"""{counted files.Length "file"} changed and not committed"""; Files = files; Before = (fun _ -> Some "HEAD") }

/// The files the human named, relative to the workspace: from the folder of the command, else from the workspace.
let private byPath (project: string) (cwd: string) (approved: Set<string>) (paths: string list) : Result<Asked, string> =
    let inside (full: string) =
        [ project, full; PathSafety.realPath project, (try PathSafety.realPath full with _ -> full) ]
        |> List.map (fun (root, full) -> Path.GetRelativePath(root, full).Replace('\\', '/'))
        |> List.tryFind (fun rel -> rel <> ".." && not (rel.StartsWith "../") && not (Path.IsPathRooted rel))
        // named by its real path in a linked repo
        |> Option.orElseWith (fun () -> try Repos.throughLink (Repos.linked project) (PathSafety.realPath full) with _ -> None)
    let resolve (path: string) =
        let from (folder: string) = let full = Path.GetFullPath(Path.Combine(folder, path)) in inside full |> Option.map (fun rel -> rel, full)
        let both = List.choose from [ cwd; project ]
        match both |> List.tryFind (snd >> Path.Exists) |> Option.orElse (both |> List.tryFind (fst >> approved.Contains)) |> Option.orElse (List.tryHead both) with
        | None -> Error $"{HandoffRules.oneLine path} is not in this workspace"
        | Some(_, full) when Directory.Exists full -> Error $"{HandoffRules.oneLine path} is a folder; name the files"
        | Some(rel, _) -> Ok(Repos.onDisk project rel)
    match paths |> List.map resolve |> List.partition (fun r -> r.IsError) with
    | Error e :: _, _ -> Error e
    | _, files ->
        let files = files |> List.choose Result.toOption |> List.distinct
        Ok { What = counted files.Length "file"; Files = files; Before = (fun _ -> None) }

// ---------------------------------------------------------------------------
// The change as it was approved
// ---------------------------------------------------------------------------

/// The diff of the round of `a` by file, each with the line it begins at, while it is there and is the one that was answered.
let private diffOf (records: GateRecords.Decision list) (a: Approval) : (string * (string -> int option)) option =
    match (if a.Question.StartsWith("review round ", StringComparison.Ordinal) then Int32.TryParse(a.Question.Substring "review round ".Length) else (false, 0)) with
    | false, _ -> None
    | true, n ->
        try
            match ReviewStore.readRound a.Workspace a.Session n with
            | Error _ -> None
            | Ok r ->
                // a session of the same name could have begun anew
                let isThis = a.Record = "" || GateRecords.answersTo a.Session r.ReviewId n records |> List.exists (fun d -> d.Id = a.Record)
                match (if isThis then ReviewSince.answeredDiff a.Workspace a.Session r else Error "") with
                | Error _ -> None
                | Ok diff ->
                    let sections = lazy (ReviewStore.sectionsOf diff)
                    let line (path: string) =
                        sections.Value.TryFind path
                        |> Option.bind (fun section -> match diff.IndexOf(section, StringComparison.Ordinal) with -1 -> None | at -> Some(1 + (diff.AsSpan(0, at).Count '\n')))
                    Some(ReviewStore.diffPath a.Workspace a.Session n, line)
        with _ -> None

let private maxFiles = 5
let most = 5

/// `reins pace back`: what is found, as lines.
let private render (all: bool) (project: string) (places: Place list) (records: GateRecords.Decision list) (asked: Asked) (found: (Approval * Kin list) list) : string list =
    let shown = if all then found else List.truncate most found
    let name (path: string) = Proof.visible path
    [ asked.What
      if found.IsEmpty then "no approval of them is kept"
      else "Who approved them, the approvals in haste first. This says where to look, not what the cause is."
      for i, (a, kin) in List.indexed shown do
          let diff = diffOf records a
          let kin' = if all then kin else List.truncate maxFiles kin
          // of the files the diff does not show, those a commit of the round holds as they were approved
          let commitOf (p: Place) = a.Commits |> List.tryFind (fst >> (=) p.Path) |> Option.map snd
          let held = if diff.IsSome then Map.empty else hashesAt places commitOf [ for k in kin' -> k.Then ]
          let haste =
              if isHurried a then $"in haste: {a.Hurried}"
              elif a.Hurried <> "" then $"you have read it since; it looked hurried: {a.Hurried}"
              elif a.Id = "" then "not known whether in haste: it is not in the list of reins pace"
              else "not in haste, as far as reins can tell"
          $"{i + 1}. {haste}"
          if a.Asked = "skipped" || a.Asked = Pace.notAsked then $"   the questions about what it may destroy: {a.Asked}"
          "   " + Proof.visible $"{a.At}, {Path.GetFileName a.Workspace}, session {a.Session}, {a.Question}, {a.Way}"
          for k in kin' do
              let other = if k.Then = k.Path then "" else $"; its name was {name k.Then}"
              let content =
                  match k.Content with
                  | Same when k.Hash = Some "" -> "it was deleted, and is not there"
                  | Same -> "the same content"
                  | SameBefore -> "the same content until this change"
                  | Changed -> "changed since"
                  | NotKnown -> "not known whether it changed since"
              $"   {name k.Path}: {content}{other}"
              match diff |> Option.bind (fun (file, line) -> line k.Then |> Option.map (fun n -> file, n)), placeOf places k.Then with
              | Some(file, n), _ -> $"      as it was approved: {Proof.visible file}:{n}"
              | None, Some(place, own) when (commitOf place).IsSome && held.TryFind k.Then = k.Hash && k.Hash.IsSome ->
                  let commit = short (commitOf place).Value
                  match Pace.pasted (place.Folder.Replace('\\', '/')), Pace.pasted $"{commit}:./{own}" with
                  | Some folder, Some file -> $"      as it was approved: git -C {folder} show {file}"
                  | _ -> $"      as it was approved: in commit {commit} of {nameOf place}; its name does not go into a command as it is"
              | None, Some(place, _) when (commitOf place).IsSome -> $"      as it was approved: not kept; not found in commit {short (commitOf place).Value}, on which the round stood"
              | _ -> "      as it was approved: not kept"
          if kin.Length > kin'.Length then $"   and {kin.Length - kin'.Length} more of these files; all of them: add --all"
      match List.skip shown.Length found with
      | [] -> ()
      | rest ->
          let haste = match rest |> List.filter (fst >> isHurried) |> List.length with 0 -> "" | n -> $", {n} of them in haste"
          $"""and {counted rest.Length "more approval"}{haste}; all of them: add --all""" ]

let usage = "usage: reins pace back [--all] [<path>...] | reins pace back [--all] --commit <rev>"

let runWith (out: TextWriter) (err: TextWriter) (cwd: string) (args: string list) : int =
    let refused (why: string) =
        err.WriteLine $"pace back: {why}"
        1
    let all, args = List.contains "--all" args, args |> List.filter ((<>) "--all")
    let question =
        match args with
        | [ "--commit"; rev ] when not (rev.StartsWith '-') -> Some(Choice1Of2 rev)
        | _ when args |> List.exists (fun a -> a.StartsWith '-' || a = "") -> None
        | paths -> Some(Choice2Of2 paths)
    match question, Runs.projectRootFrom cwd with
    | None, _ ->
        err.WriteLine usage
        2
    | _, None -> refused "this folder is in no workspace of reins"
    | Some question, Some project ->
        let main = Pace.workspaceOf (Repos.workspaceOfCopy project |> Option.defaultValue project)
        let records, problems = GateRecords.readAll project
        for p in Option.toList (Pace.notRead ()) @ problems do err.WriteLine $"WARN {HandoffRules.oneLine p}"
        let approvals = approvalsOf project main records
        let places = placesOf project
        let asked =
            match question with
            | Choice1Of2 rev -> commitGiven project places cwd rev
            | Choice2Of2 [] -> byItself project places cwd
            | Choice2Of2 paths -> byPath project cwd (set [ for a in approvals do yield! List.map fst a.Files ]) paths
        match asked with
        | Error e -> refused e
        | Ok asked ->
            let before = hashesAt places asked.Before asked.Files
            let renames =
                match approvals |> List.choose (fun a -> RunGuard.parseTime a.At) with
                | [] -> []
                | times ->
                    [ for p in asked.Files |> List.choose (placeOf places) |> List.map fst |> List.distinct do
                          match renamesIn (List.min times) p with
                          | Ok found -> yield! found
                          | Error e -> err.WriteLine $"WARN the renames in {nameOf p} are not known, so older names are not followed: {HandoffRules.oneLine e}" ]
            let sought =
                [ for path in asked.Files ->
                      { Path = path
                        Now = RunGuard.fileHash (Path.Combine(project, path)) |> Option.defaultValue ""
                        Before = before.TryFind path
                        Names = namesOf renames path } ]
            for line in render all project places records asked (find (fun path -> Path.Exists(Path.Combine(project, path))) sought approvals) do out.WriteLine line
            0

/// `reins pace back …`.
let run (args: string list) : int = runWith Console.Out Console.Error (Directory.GetCurrentDirectory()) args
