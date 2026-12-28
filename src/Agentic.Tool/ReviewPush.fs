module Agentic.Tool.ReviewPush

// Spec 022 FR-037: what the human approved is what goes out.
//
// - `review open` keeps what every file of the package holds, as git would store it (`record`), and the package names the hash.
// - `reins review push` compares the commit of every repository with that, and pushes exactly the commits it compared (`push`).
// - `step done` of a step after the gate compares once more, and asks the remotes (`doneFault`).
//
// Nothing here says who pushed: an agent of the same account can do it by itself. What this gives is that a push of something
// else is refused when it goes this way, and noticed when it does not.

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes

let private limitMs = 120_000
/// A push waits for hooks of the person and for a server.
let private pushMs = 600_000

let private hashOf (bytes: byte array) : string = (Convert.ToHexString(SHA256.HashData bytes)).ToLowerInvariant()
let private str (o: JsonObject) (key: string) : string = match o[key] with null -> "" | v -> v.ToString()
let private list (o: JsonObject) (key: string) : JsonObject list = match o[key] with :? JsonArray as a -> [ for x in a do match x with :? JsonObject as x -> x | _ -> () ] | _ -> []
let private short (commit: string) : string = commit.Substring(0, min 10 commit.Length)

// ---------------------------------------------------------------------------
// What a round showed, file by file
// ---------------------------------------------------------------------------

/// One repository of a round. `Files`: path, relative to it, -> what it held (`RepoDiff.entries`). `Kept`: files that are in no diff
/// because they are as before, although a branch that was merged changed them; the round named them.
type Shown = { Id: string; Path: string; Base: string; Head: string; Files: Map<string, string>; Kept: Map<string, string> }

let private contentPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "approved.json")
let private recordPath (project: string) (session: string) (round: int) : string = Path.Combine(ReviewStore.roundDir project session round, "push.json")

/// The states of a repository in the record of a push.
let private pushed, private notPushed, private compared = "pushed", "not pushed", "compared"

let private lineStart = "- what an approval covers, file by file: approved.json next to this file, sha256 "

/// git in one repository of the workspace; `id` "" is the workspace itself, which can be a folder of a larger repository.
let private place (project: string) (id: string) (path: string) : string * (string * string) list =
    (if path = "" then project else Path.Combine(project, path)),
    (if id = "" && Repos.gitFolder project = Repos.NoGit then [ "GIT_CEILING_DIRECTORIES", "" ] else [])

let private gitAt (folder: string, env: (string * string) list) (args: string list) : Result<string, string> = Repos.runGitWith env folder ([ "-c"; "core.quotepath=false" ] @ args) limitMs
let private gitFed (folder: string, env: (string * string) list) (args: string list) (lines: string list) : Result<string, string> = Repos.runGitFed env folder args (String.Join("\n", lines) + "\n") limitMs
let private lineOf (r: Result<string, string>) : string option = r |> Result.toOption |> Option.map (fun s -> s.Trim()) |> Option.filter (fun s -> s <> "")

/// Path, before, after of every file that differs between two commits; `from` "": there was none.
let private between (at: string * (string * string) list) (from: string) (until: string) : Result<(string * string * string) list, string> =
    (if from <> "" then Ok from else RepoDiff.emptyTree (fst at) |> Option.map Ok |> Option.defaultValue (Error "git does not say what an empty tree is"))
    |> Result.bind (fun from -> gitAt at [ "diff-tree"; "-r"; "-z"; "--raw"; "--no-abbrev"; "--no-renames"; "--ignore-submodules=none"; from; until ])
    |> Result.map RepoDiff.entries

/// What round `r` showed. None: an older `reins` opened it. Error: it is not what the package names.
let read (project: string) (session: string) (r: ReviewStore.Round) : Result<Shown list, string> option =
    let package = try File.ReadAllLines(ReviewStore.packagePath project session r.Round) with _ -> [||]
    let first (start: string) = package |> Array.tryFind (fun l -> l.StartsWith(start, StringComparison.Ordinal))
    let changed = Some(Error $"approved.json of round {r.Round} is not there or not the one its package names")
    /// Without a repo table the package names two commits, and these say what every file holds.
    let named () =
        if first "- base: " <> Some $"- base: {r.Base}" || first "- head: " <> Some $"- head: {r.Head}" then Error $"round {r.Round} names other commits than its package"
        else between (place project "" "") r.Base r.Head |> Result.map (fun files -> Map.ofList [ for p, _, after in files -> p, after ])
    match first lineStart, (try Some(File.ReadAllBytes(contentPath project session r.Round)) with _ -> None) with
    | None, None -> None
    | None, Some _ when not r.Repos.IsEmpty -> None
    | None, Some _ -> Some(named () |> Result.map (fun files -> [ { Id = ""; Path = ""; Base = r.Base; Head = r.Head; Files = files; Kept = Map.empty } ]))
    | Some line, Some bytes when line = lineStart + hashOf bytes ->
        (try
            let files (key: string) (o: JsonObject) = match o[key] with :? JsonObject as f -> Map.ofList [ for KeyValue(p, _) in f -> p, str f p ] | _ -> Map.empty
            let o = match JsonNode.Parse(Encoding.UTF8.GetString bytes) with :? JsonObject as o -> o | _ -> JsonObject()
            let shown = [ for x in list o "repos" -> { Id = str x "id"; Path = str x "path"; Base = str x "base"; Head = str x "head"; Files = files "files" x; Kept = files "kept" x } ]
            Some(if r.Repos.IsEmpty then named () |> Result.map (fun files -> [ for x in shown -> { x with Base = r.Base; Head = r.Head; Files = files } ]) else Ok shown)
         with _ -> changed)
    | Some _, _ -> changed

/// How the answer that approved round `r` was given, and a note when it came after the gate and nothing proves who gave it: then the
/// human answered another round at the gate. Error: the package is not the one that answer was given to, or nothing says so.
let private answered (project: string) (session: string) (r: ReviewStore.Round) : Result<string * string list, string> =
    let again (why: string) = Error $"{why}; run reins review open {session} again, so that the human answers what is there now"
    match GateRecords.sawFile project (ReviewStore.packagePath project session r.Round) with
    | None -> again $"the package of round {r.Round} is not there"
    | Some now ->
        let all = GateRecords.readAll project |> fst
        match ReviewStore.recordOf project session r with
        | None -> again $"no decision record names the package of round {r.Round}, so nothing says what the human saw or that they answered"
        | Some(d, _) when d.Answer <> "approved" -> again $"the record of the answer to round {r.Round} is no approval"
        | Some(d, _) when not (d.Saw |> List.exists (fun s -> s.Ref = now.Ref)) -> again $"no decision record names the package of round {r.Round}, so nothing says what the human saw"
        | Some(d, _) when not (List.contains now d.Saw) -> again $"the package of round {r.Round} is not the one the human answered"
        | Some(d, signature) ->
            let isUnsigned, how =
                match signature with
                | GateRecords.Valid key -> false, $"signed with {key}"
                | GateRecords.NotChecked why -> true, $"signed, and the signature could not be checked: {why}"
                | _ when d.Source = "chat" -> true, (if d.Attestation = "human-attested" then "from the chat" elif d.Attestation = GateRecords.senderUnknown then "from the chat, its sender is not known" else "from the chat, not proven")
                | _ when d.Source = "arv" -> true, "in arv, not proven"
                | _ -> true, "typed in a terminal, not proven"
            // an id starts with the time
            let isLater (gate: GateRecords.Decision) = String.CompareOrdinal(d.Id, gate.Id) > 0
            Ok(
                $"compared with round {r.Round}, which the human approved ({how})",
                [ match all |> List.filter (fun x -> x.Record = "gate_verdict" && x.Session = session && x.Gate = d.Gate && x.EngineRun = d.EngineRun) |> GateRecords.latestOf with
                  | Some gate when isUnsigned && isLater gate -> $"NOTE round {r.Round} was answered after the gate '{gate.Gate}' ({how}). If you did not give that answer, a program did"
                  | _ -> () ]
            )

// ---------------------------------------------------------------------------
// The commit against it
// ---------------------------------------------------------------------------

/// What a merge or a rebase brought from a branch of the remote that the work goes into.
type Merge =
    { /// The name of that branch.
      From: string
      /// The newest commit of it that is in the history.
      Commit: string
      /// Files that differ from the start of the round and are as that branch has them: those no round shows, and those this one shows.
      Files: string list
      InRound: string list }

/// What is wrong with a version of a file that only a commit in between has.
type Version =
    /// Another version of a file a round shows.
    | Shown
    /// Of a file that goes through without an approval.
    | Passing
    /// Of a file no round shows.
    | Unseen

/// One repository with the commit that goes out.
type Judged =
    { Repo: Shown
      Commit: string
      /// Files no human approved and that go through all the same, each with the reason.
      Through: (string * string) list
      Merge: Merge option
      /// Files that are as they were before the merge although that branch changed them, with what the commit has, and that no round shows.
      TakenBack: (string * string) list
      /// Files that are as a round showed them, without what that branch changed in them after it.
      Without: string list
      /// Content only a commit in between has: the file, that commit, and what it is.
      Between: (string * string * Version) list
      /// Where one commit without that history starts.
      From: string
      /// Commits from before the round that the remote does not have.
      Earlier: int
      Faults: string list }

/// What the remotes have, as far as this repository has it too.
type private Theirs =
    { /// The last commit of every branch there.
      All: string list
      /// Those of which every human there knows: all, without the tip of the own branch when another push put it there.
      Known: string list
      /// Name and last commit of the branches the work can go into, the likeliest first.
      Into: (string * string) list
      /// The likeliest one, when this repository does not have its last commit.
      Away: string option }

/// Where the change of a repository started: the start of the round, or of the first one that leads to it.
let private startOf (project: string) (session: string) (r: ReviewStore.Round) (repo: Shown) : string =
    match RepoDiff.chain project session r.Round repo.Id repo.Base |> List.tryLast with Some(_, from) -> from | None -> repo.Base

let nameOf (s: Shown) : string = if s.Id = "" then "the workspace itself" else $"{s.Id} ({s.Path}/)"

let private isPlainFile (entry: string) = entry.StartsWith("100644 ", StringComparison.Ordinal)

/// Why a file of the workspace itself may go out although no human approved it: `reins` or closeout writes it after the gate. Error:
/// it is one of these, and `reins` writes no program and no link there.
let private byClosing (project: string) (session: string) (at: string * (string * string) list) : string -> string -> Result<string, string> option =
    let own = ReviewShown.isReinsOwn project
    let beads = ReviewShown.usesBeads project
    let under (folder: string) (p: string) = p.StartsWith(folder, StringComparison.Ordinal)
    let inSpecs (name: string) (p: string) = under "specs/" p && p.EndsWith("/" + name, StringComparison.Ordinal)
    let kindOf (path: string) (entry: string) =
        if under "docs/sdlc/" path then
            // `publish-sdlc.ps1` copies them
            let final = Path.Combine(Runs.sessionDir project session, "artifacts", "sdlc", path.Substring "docs/sdlc/".Length)
            if entry = RepoDiff.gone || not (File.Exists final) || PathSafety.isLink final then None
            else
                match lineOf (gitAt at [ "hash-object"; $"--path={path}"; "--"; final ]) with
                | Some id when entry.EndsWith(" " + id, StringComparison.Ordinal) -> Some "the copy of a final of this session"
                | _ -> None
        elif inSpecs "tasks.md" path then
            // what the commit has of it counts, not the file on disk
            if beads && isPlainFile entry && (match Repos.blobFor (snd at) (fst at) (entry.Substring 7) limitMs with Ok bytes -> Dossier.isRendered (Encoding.UTF8.GetString bytes) | Error _ -> false) then Some "rendered from the tracker"
            else None
        elif not (own path) then None
        elif under "_code_agent/" path then Some "a session folder"
        elif under ".agents/memory/" path then Some "the memory"
        elif under ".specify/workflows/runs/" path then Some "the state of the engine"
        elif path = ".beads/issues.jsonl" then Some "the export of the tracker"
        elif inSpecs "dossier.md" path then Some "the dossier"
        else None
    // with a repo table no package has the session folders
    let way (path: string) = if under "_code_agent/" path && not (Repos.listed project).IsEmpty then ", which no round shows: leave them out of the commit; for a script git update-index --chmod=-x is enough" else ""
    fun path entry ->
        kindOf path entry
        |> Option.map (fun kind -> if isPlainFile entry || entry = RepoDiff.gone then Ok kind else Error $"a program or a link, which reins writes nowhere ({kind}{way path})")

/// Every version of a file that a commit after `start` has and nothing in `known`: path from the top of the repository, commit, content.
/// Of a merge only what differs from all it merges.
let private versions (at: string * (string * string) list) (start: string) (commit: string) (known: string list) : Result<(string * string * string) list, string> =
    // a commit id, then what that commit changed
    let rec go (found: (string * string * string) list) (commit: string) (tokens: string list) =
        match tokens with
        | meta :: path :: rest when meta.StartsWith ':' -> (let _, _, entry = List.head (RepoDiff.entries $"{meta}\000{path}") in go ((path, commit, entry) :: found) commit rest)
        | id :: rest -> go found (if id = "" then commit else id) rest
        | [] -> List.rev found
    gitFed at [ "rev-list"; "--stdin" ] (commit :: (if start = "" then [] else [ "^" + start ]) @ [ for c in known -> "^" + c ])
    |> Result.map (fun s -> s.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
    |> Result.bind (fun commits -> if commits.IsEmpty then Ok "" else gitFed at [ "diff-tree"; "--stdin"; "-r"; "-c"; "--raw"; "--no-abbrev"; "--no-renames"; "--root"; "-z" ] commits)
    |> Result.map (fun walked -> go [] "" (walked.Split '\000' |> Array.toList))

/// Those of `versions` that neither `start` nor `commit` has. `ends`: what these two have of the files in which they differ.
let private inBetween (at: string * (string * string) list) (start: string) (commit: string) (known: string list) (ends: Map<string, string list>) : Result<(string * string * string) list, string> =
    versions at start commit known
    |> Result.bind (fun all ->
        let odd = all |> List.filter (fun (p, _, entry) -> entry <> RepoDiff.gone && not (ends.TryFind p |> Option.exists (List.contains entry)))
        // a file that ends as it was differs in nothing: what the last commit has of it
        if odd |> List.forall (fun (p, _, _) -> ends.ContainsKey p) then Ok odd
        else
            gitAt at [ "ls-tree"; "-r"; "-z"; "--full-tree"; commit ]
            |> Result.map (fun text ->
                let last = Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)
                for l in text.Split '\000' do
                    match l.IndexOf '\t' with
                    | -1 -> ()
                    | i -> last[l.Substring(i + 1)] <- (let facts = l.Substring(0, i).Split ' ' in facts[2])
                odd |> List.filter (fun (p, _, entry) -> not (last.ContainsKey p && entry.EndsWith(" " + last[p], StringComparison.Ordinal)))))

/// The command that runs git in this repository, from the workspace folder.
let private gitOf (repo: Shown) : string = if repo.Path = "" then "git" else $"git -C {Repos.quoted repo.Path}"

/// First what a reader should look at: names other than texts and data come first.
let private worthFirst (paths: string list) : string list =
    let isText (p: string) = p.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
    let texts, others = paths |> List.partition isText
    others @ texts

/// Names of files for an output, or all of them for the record.
let private names (all: bool) (paths: string list) : string = RepoChecks.shown (if all then Int32.MaxValue else 20) (worthFirst paths)

/// What a merge of three versions of a file gives, by `entries`: what both sides started from, the own one, and the other one.
/// Some true: the own one, so it holds what the other side changed. Some false: something else, so it does not. None: there is no
/// such merge without a hand (a conflict, a deletion, a file that is no text).
let private holdsBoth (at: string * (string * string) list) (was: string) (own: string) (other: string) : bool option =
    if other = was || other = own then Some true
    elif own = was then Some false
    elif not ([ was; own; other ] |> List.forall (fun e -> e.StartsWith("100", StringComparison.Ordinal))) then None
    else
        let modeOf (e: string) = e.Substring(0, 6)
        let mode = if modeOf other <> modeOf was then modeOf other else modeOf own
        let temp = Path.Combine(Path.GetTempPath(), "reins-merge-" + Guid.NewGuid().ToString("N"))
        let inTemp (f: unit -> unit) = PathSafety.withRoot (Path.GetTempPath()) f
        try
            try
                let blobs = [ for e in [ own; was; other ] -> Repos.blobFor (snd at) (fst at) (e.Substring 7) limitMs ]
                match blobs with
                | [ Ok a; Ok b; Ok c ] ->
                    let files = [ for name in [ "own"; "was"; "other" ] -> Path.Combine(temp, name) ]
                    inTemp (fun () ->
                        PathSafety.SafeDir.CreateDirectory temp |> ignore
                        List.iter2 (fun (f: string) (bytes: byte array) -> PathSafety.SafeFile.WriteAllBytes(f, bytes)) files [ a; b; c ])
                    match gitAt at ([ "merge-file"; "-p"; "-q" ] @ files) with
                    | Ok merged -> Some(mode = modeOf own && merged.TrimStart '\uFEFF' = (Encoding.UTF8.GetString a).TrimStart '\uFEFF')
                    | Error _ -> None
                | _ -> None
            with _ -> None
        finally
            try (if Directory.Exists temp then inTemp (fun () -> PathSafety.deleteTree temp)) with _ -> ()

/// Files the commit has as they were before `name` was merged.
let private asBefore (repo: Shown) (name: string) (m: string) (files: string list) : string =
    let git = gitOf repo
    $"'{name}' was merged ({short m}), and these files are not as it has them, so the work would take back what others did there: {names false files}. When that is not meant, take them from there ({git} checkout {short m} -- <file>, or {git} rm <file> for one it deleted) and {git} commit --amend"

/// Compares `commit` with what round `r` showed of `repo`. `outgoing`: the commits of the listed repos in the same push, by path.
/// `walk`: also the commits in between.
let private judge (project: string) (session: string) (r: ReviewStore.Round) (repo: Shown) (commit: string) (outgoing: Map<string, string>) (theirs: Theirs) (walk: bool) : Result<Judged, string> =
    let at = place project repo.Id repo.Path
    let earlier = RepoDiff.chain project session r.Round repo.Id repo.Base
    // what the rounds before this one showed: a file that did not change since is as one of them had it
    let before =
        earlier
        |> List.collect (fun (n, _) ->
            match ReviewStore.readRound project session n |> Result.map (read project session) with
            | Ok(Some(Ok shown)) -> [ for s in shown do if s.Id = repo.Id then s.Files ]
            | _ -> [])
    // a round of an older reins says nothing, so what it covered is not compared
    let start = if before.Length = earlier.Length then startOf project session r repo else repo.Base
    // git names files from the top of the repository, a round from the workspace folder
    let prefix = if repo.Id = "" then lineOf (gitAt at [ "rev-parse"; "--show-prefix" ]) |> Option.defaultValue "" else ""
    let within (files: (string * string * string) list) =
        if prefix = "" then files, []
        else
            let mine, others = files |> List.partition (fun (p, _, _) -> p.StartsWith(prefix, StringComparison.Ordinal))
            [ for p, a, b in mine -> p.Substring prefix.Length, a, b ], [ for p, _, _ in others -> p ]
    let holds (older: string) (newer: string) = (gitAt at [ "merge-base"; "--is-ancestor"; older; newer ]).IsOk
    /// The branch that was merged since the start, with its last commit in the history; what it changed since then, with what was there
    /// before; what it changed that the approved round does not have; and what it has otherwise than the commit, with that of the commit.
    let merged =
        if start = "" then Ok None
        else
            theirs.Into
            |> List.tryPick (fun (name, id) -> lineOf (gitAt at [ "merge-base"; commit; id ]) |> Option.filter (fun m -> not (holds m start)) |> Option.map (fun m -> name, m))
            |> function
               | None -> Ok None
               | Some(name, m) ->
                   let common = lineOf (gitAt at [ "merge-base"; start; m ]) |> Option.defaultValue ""
                   // an approval covers a merge before its round, which `record` tells the human of
                   let known = (if repo.Head = "" then None else lineOf (gitAt at [ "merge-base"; repo.Head; m ])) |> Option.defaultValue common
                   let wasOf (files: (string * string * string) list) = Map.ofList [ for p, was, _ in files -> p, was ]
                   match between at common m, (if known = common then Ok [] else between at known m), between at m commit with
                   | Error e, _, _
                   | _, Error e, _
                   | _, _, Error e -> Error e
                   | Ok changed, Ok later, Ok other ->
                       let changed = wasOf changed
                       Ok(Some(name, m, changed, (known, (if known = common then changed else wasOf later)), Map.ofList [ for p, theirs, after in other -> p, (theirs, after) ]))
    match between at repo.Base commit, (if start = repo.Base then Ok [] else between at start commit), merged with
    | Error e, _, _
    | _, Error e, _
    | _, _, Error e -> Error e
    | Ok allNow, Ok allWhole, Ok merged ->
        let now, outside = within allNow
        let whole = if start = repo.Base then now else fst (within allWhole)
        let changedNow = Map.ofList [ for p, _, after in now -> p, after ]
        /// As that branch has it, and it changed there since the start; `p` from the top of the repository.
        let brought (p: string) = match merged with Some(_, _, changed, _, other) -> changed.ContainsKey p && not (other.ContainsKey p) | None -> false
        let differs = set [ for p, _, _ in allNow @ allWhole -> p ]
        let takenBack =
            match merged with
            | None -> []
            | Some(_, _, changed, _, other) ->
                fst (within [ for KeyValue(p, (theirs, entry)) in other do if changed.ContainsKey p && not (differs.Contains p) && holdsBoth at changed[p] entry theirs <> Some true then p, "", entry ]) |> List.map (fun (p, _, entry) -> p, entry)
        /// Files a round showed as the commit has them, and that branch changed them after it: nobody was told that this is not in them.
        let withoutTheirs =
            match merged with
            | None -> []
            | Some(_, _, _, (_, later), other) ->
                let approved (p: string) (entry: string) = match repo.Files.TryFind p with Some a -> a = entry | None -> before |> List.exists (fun f -> f.TryFind p = Some entry)
                fst (within [ for KeyValue(p, (theirs, entry)) in other do if later.ContainsKey p && differs.Contains p then p, theirs, entry ])
                |> List.filter (fun (p, theirs, entry) -> approved p entry && holdsBoth at later[prefix + p] entry theirs <> Some true)
                |> List.map (fun (p, _, _) -> p)
        let closing = if repo.Id = "" then byClosing project session at else (fun _ _ -> None)
        let told (path: string) (entry: string) =
            repo.Id = "" && r.Repos.IsEmpty && entry.StartsWith("100", StringComparison.Ordinal)
            && (match Repos.blobFor (snd at) (fst at) (entry.Substring(entry.IndexOf ' ' + 1)) limitMs with Ok bytes -> RepoDiff.wasTold project session r.Round path bytes | Error _ -> false)
        /// The commit of a listed repo that goes out in the same push, or one before it.
        let isPointer (path: string) (entry: string) =
            match outgoing.TryFind path with
            | Some last when entry = last -> true
            | Some last when entry.StartsWith("160000 ", StringComparison.Ordinal) ->
                Repos.listed project |> List.exists (fun x -> x.Path = path && (gitAt (place project x.Id x.Path) [ "merge-base"; "--is-ancestor"; entry.Substring 7; last.Substring 7 ]).IsOk)
            | _ -> false
        /// Why it may go out without an approval; Error: why it may not, when that is another reason than that nobody saw it.
        let through (path: string) (entry: string) : Result<string, string option> =
            match closing path entry with
            | Some(Ok why) -> Ok why
            | Some(Error why) -> Error(Some why)
            | None when isPointer path entry -> Ok "the commit of a repo that goes out too, or one before it"
            | None when told path entry -> Ok "named in the round as not committed, and unchanged"
            | None -> Error None
        let judged =
            [ for KeyValue(p, approved) in repo.Files do
                  match changedNow.TryFind p with
                  | Some entry when entry = approved -> ()
                  | Some entry -> p, entry, "with other content than what was approved"
                  | None -> p, "", (if approved = RepoDiff.gone then "deleted in what was approved, and still there" else "approved, and not in the commit")
              for p, _, entry in now do if not (repo.Files.ContainsKey p || brought (prefix + p)) then p, entry, "in no round that was approved"
              for p, _, entry in whole do
                  if not (repo.Files.ContainsKey p || changedNow.ContainsKey p || brought (prefix + p) || before |> List.exists (fun f -> f.TryFind p = Some entry)) then
                      p, entry, "changed before this round, and not as a round showed it" ]
            |> List.map (fun (p, entry, why) ->
                match (if entry = "" then Error None else through p entry) with
                | Ok reason -> p, why, Some reason
                | Error other -> p, defaultArg other why, None)
        let named, takenBack =
            takenBack
            |> List.filter (fun (p, entry) -> not (repo.Files.ContainsKey p || (through p entry).IsOk))
            |> List.partition (fun (p, entry) -> repo.Kept.TryFind p = Some entry && not (match merged with Some(_, _, _, (_, later), _) -> later.ContainsKey(prefix + p) | None -> false))
        let outside = outside |> List.filter (brought >> not)
        let faults =
            [ for why, files in judged |> List.filter (fun (_, _, t) -> t.IsNone) |> List.groupBy (fun (_, why, _) -> why) do $"{why}: {names false [ for p, _, _ in files -> p ]}"
              match merged, takenBack with
              | Some(name, m, _, _, _), _ :: _ -> asBefore repo name m (List.map fst takenBack)
              | _ -> ()
              match merged, withoutTheirs with
              | Some(name, m, _, (known, _), _), _ :: _ ->
                  $"approved, but without what '{name}' ({short m}) changed in the same files: {names false withoutTheirs}. {gitOf repo} diff {short known} {short m} -- <file> shows what is missing. Take it in, or leave it out on purpose: both need a new round, so that the human knows"
              | _ -> ()
              if not outside.IsEmpty then $"outside of the workspace folder, so in no round: {names false outside}" ]
        let theirsHere = [ for p, _, _ in now @ whole do if brought (prefix + p) then p ] |> List.distinct
        let judgedNow =
            { Repo = repo; Commit = commit; From = start; Earlier = 0; Faults = faults; Between = []; TakenBack = takenBack; Without = withoutTheirs
              Through =
                [ for p, _, t in judged do match t with Some why -> p, why | None -> ()
                  for p, _ in named do p, "as before a merge that changed it, as the round said" ]
              Merge = merged |> Option.map (fun (name, m, _, _, _) -> { From = name; Commit = m; Files = theirsHere |> List.filter (repo.Files.ContainsKey >> not); InRound = theirsHere |> List.filter repo.Files.ContainsKey }) }
        if not walk then Ok judgedNow
        else
            let ends = [ for p, was, after in allWhole @ allNow do (p, was); (p, after) ] |> List.groupBy fst |> List.map (fun (p, es) -> p, List.map snd es) |> Map.ofList
            let count = if start = "" then Ok 0 else gitFed at [ "rev-list"; "--count"; "--stdin" ] (start :: [ for c in theirs.All -> "^" + c ]) |> Result.map (fun n -> int (n.Trim()))
            match count, inBetween at start commit theirs.Known ends with
            | Error e, _
            | _, Error e -> Error e
            | Ok count, Ok odd ->
                Ok
                    { judgedNow with
                        Earlier = count
                        Between =
                            [ for p, commit, entry in odd do
                                  let inFolder = p.StartsWith(prefix, StringComparison.Ordinal)
                                  // `:/` as git names a path from the top of the repository: outside of the workspace folder
                                  let path = if inFolder then p.Substring prefix.Length else ":/" + p
                                  if repo.Files.TryFind path = Some entry || (inFolder && isPointer path entry) then ()
                                  elif repo.Files.ContainsKey path || before |> List.exists (fun f -> f.ContainsKey path) then path, commit, Shown
                                  elif inFolder && (match closing path entry with Some(Ok _) -> true | _ -> false) then path, commit, Passing
                                  else path, commit, Unseen ]
                            |> List.distinct }

let private inCommits (all: bool) (files: (string * string * Version) list) : string =
    let commits = files |> List.groupBy (fun (p, _, _) -> p) |> Map.ofList
    worthFirst (files |> List.map (fun (p, _, _) -> p) |> List.distinct)
    |> List.map (fun p -> $"""{p} in {String.Join(", ", commits[p] |> List.truncate (if all then Int32.MaxValue else 3) |> List.map (fun (_, c, _) -> short c))}""")
    |> RepoChecks.shown (if all then Int32.MaxValue else 20)

let private ofKind (kind: Version) (j: Judged) = j.Between |> List.filter (fun (_, _, k) -> k = kind)

/// What the human must know about a repository that goes out. `all`: every name, for the record.
let private namedOf (all: bool) (j: Judged) : string list =
    [ for why, files in j.Through |> List.groupBy snd do $"not approved, goes out all the same ({why}): {names all (List.map fst files)}"
      match j.Merge with
      | Some m when not m.Files.IsEmpty -> $"came with '{m.From}' ({short m.Commit}) and is as it has it: {names all m.Files}"
      | _ -> ()
      match ofKind Shown j with
      | [] -> ()
      | listed -> $"in the history that goes out, versions of approved files other than the approved one: {inCommits all listed}"
      match ofKind Passing j with
      | [] -> ()
      | listed -> $"in the history that goes out, versions nobody approved of files that need no approval: {inCommits all listed}"
      if j.Earlier > 0 then $"{j.Earlier} commit(s) from before the round go out too, which the remote does not have" ]

/// The commands that make one commit of what is there, and what they cost. `tip`: what the branch on the remote is at; that stays.
let private oneCommit (project: string) (j: Judged) (tip: string option) : string =
    let folder = place project j.Repo.Id j.Repo.Path
    let at = if j.Repo.Path = "" then "" else $" -C {Repos.quoted j.Repo.Path}"
    match tip |> Option.orElse (j.Merge |> Option.map (fun m -> m.Commit)) |> Option.defaultValue j.From with
    | "" -> "make one commit of what was approved on a new branch"
    | from ->
        let commits = gitAt folder [ "log"; "--format=%P%x09%an"; $"{from}..{j.Commit}" ] |> Result.map (fun s -> [ for l in s.Split('\n', StringSplitOptions.RemoveEmptyEntries) do match l.Split '\t' with [| parents; name |] -> parents.Contains ' ', name | _ -> () ]) |> Result.defaultValue []
        let merges = commits |> List.filter fst |> List.length
        let others = commits |> List.map snd |> List.distinct
        let cost =
            [ if merges > 0 then $"{merges} merge(s)"
              if others.Length > 1 then $"""the commits of {String.Join(", ", List.truncate 5 others)}""" ]
        $"git{at} reset --soft {short from}, git{at} commit"
        + (if cost.IsEmpty then "" else $""" (this makes one commit of {commits.Length}, with {String.Join(" and ", cost)}; to keep them the human takes the commits out in a terminal: git{at} rebase -i --rebase-merges {short from})""")

/// Files that came and went between the start and the commit: no human ever saw them, and a push would bring them.
let private unseen (project: string) (j: Judged) (branch: string) (tip: string option) : string option =
    match ofKind Unseen j with
    | [] -> None
    | files ->
        let at = place project j.Repo.Id j.Repo.Path
        let isOut = match tip with Some tip -> files |> List.exists (fun (_, c, _) -> (gitAt at [ "merge-base"; "--is-ancestor"; c; tip ]).IsOk) | None -> false
        let way =
            if isOut then
                let git = gitOf j.Repo
                $"The branch '{branch}' on the remote holds it already, by another push, and nothing is pushed with force: tell the human, who decides about that branch. For the work make a branch of another name, with one commit of what was approved: {git} switch -c {branch}-2, {oneCommit project j None}, then this command again"
            else $"Make one commit of what was approved, which changes no file: {oneCommit project j tip}, then this command again"
        Some $"in the history only, taken back since, and in no round that was approved, so a push would bring what nobody saw: {inCommits false files}. {way}"

// ---------------------------------------------------------------------------
// The remotes
// ---------------------------------------------------------------------------

/// A remote as it answers now, or as it was at the last fetch.
type private Remote = { Name: string; Heads: Map<string, string>; Default: string option }

let private setting (at: string * (string * string) list) (key: string) : string option = lineOf (gitAt at [ "config"; "--get"; key ])

/// The remote a push of this branch goes to; None: there is none.
let private remoteOf (at: string * (string * string) list) (branch: string) : Result<string option, string> =
    let names = gitAt at [ "remote" ] |> Result.map (fun s -> s.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun l -> l.Trim()) |> Array.toList)
    match names with
    | Error e -> Error e
    | Ok [] -> Ok None
    | Ok names ->
        match [ $"branch.{branch}.pushRemote"; "remote.pushDefault"; $"branch.{branch}.remote" ] |> List.tryPick (setting at) |> Option.filter (fun n -> n <> ".") with
        | Some name when List.contains name names -> Ok(Some name)
        | Some name -> Error $"its settings name the remote '{name}', and there is none of that name"
        | None when List.contains "origin" names -> Ok(Some "origin")
        | None when names.Length = 1 -> Ok(Some names.Head)
        | None -> Error $"""it has the remotes {String.Join(", ", names)}, and none is named origin; set branch.{branch}.pushRemote or remote.pushDefault"""

let private ask (at: string * (string * string) list) (name: string) : Result<Remote, string> =
    let urls (more: string list) = gitAt at ([ "remote"; "get-url"; "--all" ] @ more @ [ name ]) |> Result.map (fun s -> s.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.toList) |> Result.defaultValue []
    // a remote can be read at one address and written at another
    match urls [ "--push" ] with
    | _ :: _ :: _ as several -> Error $"the remote '{name}' has {several.Length} addresses to push to, and git would push to all of them with one command: they cannot be asked and compared as one. Give each of them a remote of its own, and name one with branch.<name>.pushRemote or remote.pushDefault"
    | push ->
        let target = match push with [ push ] when urls [] <> [ push ] -> push | _ -> name
        Repos.serverGit (snd at) (fst at) [ "ls-remote"; "--symref"; "--"; target; "HEAD"; "refs/heads/*" ] limitMs
        |> Result.mapError (fun e -> $"the remote '{name}' could not be asked: {e}")
        |> Result.map (fun text ->
            let rows = [ for l in text.Split '\n' do match l.Trim().Split '\t' with [| a; b |] -> a, b | _ -> () ]
            { Name = name
              Heads = Map.ofList [ for id, r in rows do if r.StartsWith("refs/heads/", StringComparison.Ordinal) && not (id.StartsWith "ref:") then r.Substring "refs/heads/".Length, id ]
              Default = rows |> List.tryPick (fun (a, b) -> if b = "HEAD" && a.StartsWith("ref: refs/heads/", StringComparison.Ordinal) then Some(a.Substring "ref: refs/heads/".Length) else None) })

/// What the last fetch of every remote left here.
let private fetched (at: string * (string * string) list) : Remote list =
    let names = gitAt at [ "remote" ] |> Result.map (fun s -> s.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.toList) |> Result.defaultValue []
    let rows = gitAt at [ "for-each-ref"; "--format=%(refname)%09%(objectname)%09%(symref)"; "refs/remotes" ] |> Result.map (fun s -> [ for l in s.Split '\n' do match l.TrimEnd('\r').Split '\t' with [| r; id; link |] -> r, id, link | _ -> () ]) |> Result.defaultValue []
    [ for name in names do
          let under = $"refs/remotes/{name}/"
          let mine = [ for r, id, link in rows do if r.StartsWith(under, StringComparison.Ordinal) then r.Substring under.Length, id, link ]
          { Name = name
            Heads = Map.ofList [ for r, id, link in mine do if link = "" then r, id ]
            Default = mine |> List.tryPick (fun (r, _, link) -> if r = "HEAD" && link.StartsWith(under, StringComparison.Ordinal) then Some(link.Substring under.Length) else None) } ]

let private manifestPr (project: string) (key: string) : string option =
    Settings.tryParseObject (Repos.manifestPath project) |> Option.bind (fun m -> match m["pr"] with :? JsonObject as pr -> Some(str pr key) | _ -> None) |> Option.filter (fun v -> v <> "")

let private isManual (project: string) : bool = manifestPr project "type" = Some "manual"

/// The branches the work of a repository can go into, the likeliest first.
let private mainBranches (project: string) (id: string) (remote: Remote option) : string list =
    let listed = Repos.listed project |> List.tryFind (fun x -> x.Id = id)
    Option.toList (listed |> Option.bind (fun x -> x.TargetBranch)) @ Option.toList (manifestPr project "target_branch") @ Option.toList (remote |> Option.bind (fun x -> x.Default)) @ [ "main"; "master" ]
    |> List.distinct

/// The commits this session compared and sent to a branch of a repository, by the records of its rounds.
let private sentBefore (project: string) (session: string) (id: string) (branch: string) : string list =
    [ for n in ReviewStore.rounds project session do
          let o = try (match JsonNode.Parse(File.ReadAllText(recordPath project session n)) with :? JsonObject as o -> o | _ -> JsonObject()) with _ -> JsonObject()
          for x in list o "repos" do if str x "id" = id && str x "branch" = branch && str x "state" <> notPushed then str x "commit" ]

/// `remotes`: the one the push goes to first; what `ask` or `fetched` gave.
let private theirsOf (project: string) (session: string) (id: string) (at: string * (string * string) list) (branch: string) (remotes: Remote list) : Theirs =
    let own = remotes |> List.tryHead |> Option.bind (fun x -> x.Heads.TryFind branch)
    let heads = [ for x in remotes do yield! x.Heads.Values ] |> List.distinct
    // those this repository has too
    let here =
        if heads.IsEmpty then Set.empty
        else
            match gitFed at [ "cat-file"; "--batch-check" ] heads with
            | Ok text -> set [ for l in text.Split '\n' do match l.Trim().Split ' ' with [| id; "commit"; _ |] -> id | _ -> () ]
            | Error _ -> Set.empty
    let into = match remotes with [] -> [] | first :: _ -> mainBranches project id (Some first) |> List.choose (fun b -> first.Heads.TryFind b |> Option.map (fun commit -> b, commit))
    let bySomebodyElse = match own with Some tip -> not (List.contains tip (sentBefore project session id branch)) | None -> false
    let others = set [ for i, x in List.indexed remotes do for KeyValue(b, commit) in x.Heads do if i > 0 || b <> branch then commit ]
    { All = heads |> List.filter here.Contains
      Known = heads |> List.filter (fun c -> here.Contains c && not (bySomebodyElse && Some c = own && not (others.Contains c)))
      Into = into |> List.filter (snd >> here.Contains)
      Away = into |> List.tryHead |> Option.filter (snd >> here.Contains >> not) |> Option.map fst }

// ---------------------------------------------------------------------------
// When a round is opened
// ---------------------------------------------------------------------------

/// Files a merge left without what the other side changed in them. `What` was merged, with its commit, and `Was` is where both sides
/// started.
type private Left = { What: string; Commit: string; Was: string; Files: string list }

/// The files of the round for which a merge since the start dropped what the merged side changed, and that still are without it. The
/// diff of a round starts before the merge, so it shows such a file as if nobody else had touched it. Files that are as at the start
/// and that a main branch changed are `TakenBack` of `judge`.
let private leftOut (project: string) (session: string) (r: ReviewStore.Round) (s: Shown) (theirs: Theirs) : Result<Left list, string> =
    let at = place project s.Id s.Path
    let start = startOf project session r s
    let prefix = if s.Id = "" then lineOf (gitAt at [ "rev-parse"; "--show-prefix" ]) |> Option.defaultValue "" else ""
    let own = if s.Id = "" then ReviewShown.isReinsOwn project else (fun _ -> false)
    let holds (older: string) (newer: string) = (gitAt at [ "merge-base"; "--is-ancestor"; older; newer ]).IsOk
    let baseOf (a: string) (b: string) = lineOf (gitAt at [ "merge-base"; a; b ])
    /// Path, what both sides started from, what the merged side has, what the last commit has.
    let differing (was: string) (merged: string) =
        match between at was merged, between at merged s.Head with
        | Ok changed, Ok now ->
            let now = Map.ofList [ for p, _, entry in now -> p, entry ]
            Ok [ for p, before, after in changed do match now.TryFind p with Some entry -> p, before, after, entry | None -> () ]
        | Error e, _
        | _, Error e -> Error e
    /// Only files of this folder, and not one that is put right on disk.
    let ours (p: string) (theirEntry: string) = p.StartsWith(prefix, StringComparison.Ordinal) && (let p = p.Substring prefix.Length in not (own p || s.Files.TryFind p = Some theirEntry))
    let left (what: string) (commit: string) (was: string) (files: string list) = { What = what; Commit = commit; Was = was; Files = [ for p in files -> p.Substring prefix.Length ] }
    // a merge that was made one commit, or a rebase, is no merge any more: what a merge without a hand would have given tells it
    let main = theirs.Into |> List.tryPick (fun (name, tip) -> baseOf s.Head tip |> Option.filter (fun m -> start <> "" && not (holds m start)) |> Option.map (fun m -> name, tip, m))
    let plain =
        match main with
        | None -> Ok []
        | Some(name, _, m) ->
            let was = baseOf start m |> Option.defaultValue ""
            differing was m |> Result.map (fun files -> [ left $"'{name}'" m was [ for p, before, after, now in files do if now <> before && ours p after && holdsBoth at before now after = Some false then p ] ])
    // and what the round before this one held, when it was opened before that merge
    let byRound =
        match main with
        | None -> Ok []
        | Some(name, _, m) ->
            ReviewStore.rounds project session
            |> List.filter (fun n -> n < r.Round)
            |> List.sortDescending
            |> List.tryPick (fun n ->
                match ReviewStore.readRound project session n with
                | Ok earlier -> (match read project session earlier with Some(Ok shown) -> shown |> List.tryFind (fun x -> x.Id = s.Id && x.Path = s.Path) |> Option.map (fun x -> earlier, x) | _ -> None)
                | Error _ -> None)
            |> function
               | None -> Ok []
               | Some(earlier, shown) ->
                   let was = (if shown.Head = "" then None else baseOf shown.Head m) |> Option.defaultValue ""
                   match judge project session earlier shown s.Head Map.empty theirs false, differing was m with
                   | Error e, _
                   | _, Error e -> Error e
                   | Ok j, Ok files -> Ok [ left $"'{name}'" m was [ for p, _, after, _ in files do if ours p after && List.contains (p.Substring prefix.Length) j.Without then p ] ]
    let plain = match plain, byRound with Ok a, Ok b -> Ok(a @ b) | Error e, _ | _, Error e -> Error e
    // the merges of others inside a main branch are theirs
    let merges = gitAt at ([ "rev-list"; "--merges"; "--parents"; s.Head ] @ (if start = "" then [] else [ "^" + start ]) @ [ for _, tip in theirs.Into -> "^" + tip ])
    let one (merge: string) (parents: string list) =
        let isMain (p: string) = theirs.Into |> List.tryFind (fun (_, tip) -> holds p tip)
        let sides = match parents |> List.filter (isMain >> Option.isSome) with [] -> List.tail parents | mains when mains.Length = parents.Length -> List.tail parents | mains -> mains
        [ for side in sides do
              for mine in parents do
                  if not (List.contains mine sides) then
                      match baseOf mine side with
                      | None -> ()
                      | Some was ->
                          // what that branch has by now, as far as it is in the history
                          let what, last = match isMain side with Some(name, tip) -> $"'{name}'", (baseOf s.Head tip |> Option.defaultValue side) | None -> "other work", side
                          match differing was last, between at mine merge with
                          | Error e, _
                          | _, Error e -> Error e
                          | Ok files, Ok taken ->
                              let taken = set [ for p, _, _ in taken -> p ]
                              Ok(left what last was [ for p, before, after, now in files do if not (taken.Contains p) && ours p after && holdsBoth at before now after <> Some true then p ]) ]
    merges
    |> Result.bind (fun text ->
        let found = [ for l in text.Split('\n', StringSplitOptions.RemoveEmptyEntries) do match l.Trim().Split ' ' |> Array.toList with merge :: parents when parents.Length > 1 -> yield! one merge parents | _ -> () ]
        match plain, found |> List.tryPick (function Error e -> Some e | Ok _ -> None) with
        | Error e, _
        | _, Some e -> Error e
        | Ok plain, None ->
            // each file once, by the newest merge
            let seen = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
            Ok [ for l in plain @ List.choose Result.toOption found do match l.Files |> List.filter seen.Add with [] -> () | files -> { l with Files = files } ])

/// Keeps what the round shows. The line that names it in the package; None without a repo table, where the package names two
/// commits that say the same, unless there is more to keep. And what the human must know of the commits so far: a file that came
/// and went is in no diff, and neither is one that a merge should have changed and did not; `RepoDiff.beyond` tells both. What a merge
/// brought is a note of the package.
let record (project: string) (session: string) (r: ReviewStore.Round) (parts: RepoDiff.Part list) : string option * string list =
    let shown =
        if parts.IsEmpty then
            let files = if r.Base = r.Head then [] else between (place project "" "") r.Base r.Head |> Result.defaultValue []
            [ { Id = ""; Path = ""; Base = r.Base; Head = r.Head; Files = Map.ofList [ for p, _, after in files -> p, after ]; Kept = Map.empty } ]
        else [ for p in parts do if p.NoGit.IsNone then { Id = p.Range.Id; Path = p.Range.Path; Base = p.Range.Base; Head = p.Range.Head; Files = Map.ofList p.Content; Kept = Map.empty } ]
    let looked =
        [ for s in shown do
              let at = place project s.Id s.Path
              let branch = lineOf (gitAt at [ "symbolic-ref"; "--quiet"; "--short"; "HEAD" ]) |> Option.defaultValue ""
              if s.Head = "" || s.Head = startOf project session r s then s, None
              else
                  let first = match remoteOf at branch with Ok(Some name) -> name | _ -> "origin"
                  let remotes = fetched at |> List.sortBy (fun x -> x.Name <> first)
                  let theirs = theirsOf project session s.Id at branch remotes
                  s,
                  Some(
                      judge project session r s s.Head Map.empty theirs true |> Result.map (fun j -> j, remotes |> List.tryHead |> Option.bind (fun x -> x.Heads.TryFind branch)),
                      leftOut project session r s theirs
                  ) ]
    let warnings =
        [ for s, looked in looked do
              match looked with
              | None -> ()
              | Some(judged, left) ->
                  match judged, left with
                  | Error e, _
                  | _, Error e -> $"{nameOf s}: what the commits so far hold beside the diff is not known: {e}"
                  | _, Ok left ->
                      let told = match judged with Ok(j, _) -> List.map fst j.TakenBack | Error _ -> []
                      for l in left |> List.map (fun l -> { l with Files = List.except told l.Files }) |> List.filter (fun l -> not l.Files.IsEmpty) do
                          $"{nameOf s}: a merge of {l.What} ({short l.Commit}) left these files without what was changed there: {names false l.Files}. No diff shows that; {gitOf s} diff {short l.Was} {short l.Commit} -- <file> does. An approval of this round covers them as they are"
                  match judged with
                  | Error _ -> ()
                  | Ok(j, tip) ->
                  match ofKind Unseen j with
                  | [] -> ()
                  | files -> $"{nameOf s}: in commits only, taken back since, so not in this round: {inCommits false files}. A push would bring it, so reins review push refuses it, whatever is approved. One commit leaves it behind: {oneCommit project j tip}"
                  match j.Merge, j.TakenBack with
                  | Some m, _ :: _ -> $"{nameOf s}: {asBefore s m.From m.Commit (List.map fst j.TakenBack)}. An approval of this round covers them as they are"
                  | _ -> () ]
    let more (s: Shown) = looked |> List.tryPick (fun (x, l) -> if x.Id = s.Id && x.Path = s.Path then (match l with Some(Ok(j, _), _) -> Some j.TakenBack | _ -> None) else None) |> Option.defaultValue []
    let isNamed = not parts.IsEmpty || shown |> List.exists (fun s -> not (more s).IsEmpty)
    let filesOf (files: (string * string) list) = let o = JsonObject() in (for p, entry in files do o[p] <- JsonValue.Create entry); o
    let o = JsonObject()
    o["v"] <- JsonValue.Create 1
    if not warnings.IsEmpty then o["told"] <- JsonArray([| for w in warnings -> JsonValue.Create w :> JsonNode | null |])
    o["repos"] <-
        JsonArray(
            [| for s in shown do
                   let x = JsonObject()
                   for key, value in [ "id", s.Id; "path", s.Path; "base", s.Base; "head", s.Head ] do x[key] <- JsonValue.Create value
                   if not parts.IsEmpty then x["files"] <- filesOf (Map.toList s.Files)
                   if not (more s).IsEmpty then x["kept"] <- filesOf (more s)
                   x :> JsonNode | null |])
    let bytes = Encoding.UTF8.GetBytes(o.ToJsonString PipelineHome.jsonOptions)
    PathSafety.SafeFile.WriteAllBytes(contentPath project session r.Round, bytes)
    (if isNamed then Some(lineStart + hashOf bytes) else None),
    [ for s, looked in looked do
          match looked with
          | Some(Ok({ Merge = Some m }, _), _) when not m.InRound.IsEmpty -> $"{nameOf s}: '{m.From}' was merged ({short m.Commit}); of the files here these are as it has them: {names false m.InRound}"
          | _ -> () ]

// ---------------------------------------------------------------------------
// The push
// ---------------------------------------------------------------------------

type private Plan =
    { Judged: Judged
      Branch: string
      /// None: nothing is pushed for it.
      Remote: Remote option
      /// What the branch on the remote is at.
      Tip: string option }

    member p.There: bool = p.Tip = Some p.Judged.Commit

let private commitOf (at: string * (string * string) list) : string option = lineOf (gitAt at [ "rev-parse"; "--verify"; "--quiet"; "HEAD^{commit}" ])

let private onceMore = "then this command again"

/// The history since the start holds commits of others, as far as this repository knows: a merge, or what the last fetch had of the
/// branch the work goes into. Without the newest commit of that branch they cannot be told from the work.
let private bringsMore (project: string) (session: string) (r: ReviewStore.Round) (repo: Shown) (at: string * (string * string) list) (commit: string) (theirs: Theirs) (remote: string) : bool =
    let start = startOf project session r repo
    let since = if start = "" then [] else [ "^" + start ]
    (match gitAt at ([ "rev-list"; "--merges"; "--max-count=1"; commit ] @ since) with Ok found -> found.Trim() <> "" | Error _ -> true)
    || (match lineOf (gitAt at [ "merge-base"; commit; $"refs/remotes/{remote}/{theirs.Away.Value}" ]) with
        | Some m when start <> "" -> not (gitAt at [ "merge-base"; "--is-ancestor"; m; start ]).IsOk
        | _ -> false)

/// The diagrams of a session in the commits that go out (spec 022 FR-035), also one that a later commit takes out again: file, commit.
/// `known`: what the remote has.
let private diagramsIn (at: string * (string * string) list) (commit: string) (known: string list) : Result<(string * string) list, string> =
    let rec go (found: (string * string) list) (commit: string) (tokens: string list) =
        match tokens with
        | t :: rest when t.StartsWith '\001' -> go found (t.Substring 1) rest
        | "" :: rest -> go found commit rest
        | file :: rest -> go ((file, commit) :: found) commit rest
        | [] -> List.rev found
    gitFed at
        [ "log"; "--stdin"; "--no-show-signature"; "--full-history"; "-c"; "--no-renames"; "--diff-filter=d"; "--name-only"; "-z"; "--format=%x01%H"; "--"; ":(top,icase,glob)**/_code_agent/*/diagrams/**" ]
        (commit :: [ for c in known -> "^" + c ])
    |> Result.map (fun text -> go [] "" [ for t in text.Split '\000' -> t.Trim '\n' ])

/// What goes out of one repository. Ok None: nothing. Error: why nothing may.
let private planOf (project: string) (session: string) (r: ReviewStore.Round) (manual: bool) (outgoing: Map<string, string>) (repo: Shown) : Result<Plan option, string list> =
    let at = place project repo.Id repo.Path
    match commitOf at with
    | None when repo.Files.IsEmpty -> Ok None
    | None -> Error [ "it has no commit; commit what was approved" ]
    | Some commit when commit = startOf project session r repo && repo.Files.IsEmpty -> Ok None
    | Some commit ->
        match lineOf (gitAt at [ "symbolic-ref"; "--quiet"; "--short"; "HEAD" ]) with
        | None -> Error [ "no branch is checked out there, so it is not known where the commit belongs" ]
        | Some branch ->
            match remoteOf at branch with
            | Error e -> Error [ e ]
            | Ok None when repo.Id <> "" && not manual -> Error [ "it has no remote to push to" ]
            // the workspace folder is often a repository of this computer only
            | Ok None when not manual -> Ok None
            | Ok name ->
            match (match name with Some name when not manual -> ask at name |> Result.map Some | _ -> Ok None) with
            | Error e -> Error [ e ]
            | Ok remote ->
                // nothing is asked for a push the human makes: what the last fetch left here
                let remotes = match remote with Some x -> [ x ] | None -> fetched at |> List.sortBy (fun x -> Some x.Name <> name)
                let theirs = theirsOf project session repo.Id at branch remotes
                let tip = remotes |> List.tryHead |> Option.bind (fun x -> x.Heads.TryFind branch)
                let away = theirs.Away |> Option.map (fun main -> $"the newest '{main}' of '{remotes.Head.Name}' is not in this repository, so what came from it is not told from the work; {gitOf repo} fetch {remotes.Head.Name}, {onceMore}")
                match away with
                | Some away when bringsMore project session r repo at commit theirs remotes.Head.Name -> Error [ away ]
                | _ ->
                match judge project session r repo commit outgoing theirs true with
                | Error e -> Error [ e ]
                | Ok j ->
                    // without a remote it is not known what it has
                    let j = if manual && theirs.All.IsEmpty then { j with Earlier = 0 } else j
                    let diagrams =
                        let known = if manual && theirs.All.IsEmpty then [ startOf project session r repo ] |> List.filter ((<>) "") else theirs.All
                        match diagramsIn at commit known with
                        | Error e -> [ $"whether its commits hold diagrams is not known: {e}" ]
                        | Ok [] -> []
                        | Ok files ->
                            let folder = files |> List.map (fst >> Path.GetDirectoryName >> string) |> List.distinct |> List.map (fun f -> Repos.quoted (":/" + f.Replace('\\', '/')))
                            [ $"""diagrams are not committed: {RepoChecks.shown 20 [ for f, c in files -> $"{HandoffRules.oneLine f} in {short c}" ]}. {gitOf repo} rm -r --cached --ignore-unmatch -- {String.Join(" ", folder)} takes them out and leaves them on the disk; out of the history they go with one commit: {oneCommit project j tip}""" ]
                    let faults =
                        [ yield! j.Faults
                          yield! diagrams
                          if not manual && List.contains branch (mainBranches project repo.Id remote) then
                              let prefix = manifestPr project "branch_prefix" |> Option.defaultValue ""
                              $"the work is on '{branch}', which is never pushed from here; give it a branch of its own: git switch -c {prefix}{session}"
                          match tip with
                          | Some id when not manual && id <> commit && not (List.contains id theirs.All && (gitAt at [ "merge-base"; "--is-ancestor"; id; commit ]).IsOk) ->
                              $"the branch '{branch}' on '{remote.Value.Name}' is at {short id}, which this commit does not follow, and nothing is pushed with force"
                          | _ -> yield! Option.toList (unseen project j branch tip)
                          if j.Faults |> List.exists (fun f -> not (f.StartsWith("approved, ", StringComparison.Ordinal))) && (ofKind Unseen j).IsEmpty then
                              $"what was not approved leaves the history with one commit, made when it is taken out: {oneCommit project j tip}" ]
                    if faults.IsEmpty then Ok(Some { Judged = j; Branch = branch; Remote = remote; Tip = (if manual then None else tip) }) else Error(Option.toList away @ faults)

let private pushArgs (p: Plan) (trial: bool) : string list =
    [ "push" ] @ (if trial then [ "--dry-run"; "--no-verify" ] else []) @ [ "--no-follow-tags"; "--recurse-submodules=no"; "--"; p.Remote.Value.Name; $"{p.Judged.Commit}:refs/heads/{p.Branch}" ]

/// What became of a call. `Code` 0: all of it is out, or compared; 1: refused, or not all of it; 3: there is nothing to compare with.
type Outcome = { Code: int; Lines: string list }

/// Why there is nothing to compare with, for a caller that pushes as before.
let nothingToCompare (why: string) : Outcome =
    { Code = 3; Lines = [ $"nothing was compared and nothing was pushed: {why}. This step pushes as before; look at the pull request" ] }

let private writeRecord (project: string) (session: string) (now: DateTime) (r: ReviewStore.Round) (manual: bool) (repos: (Plan * string) list) : unit =
    let o = JsonObject()
    o["v"] <- JsonValue.Create 1
    o["at"] <- JsonValue.Create(Runs.utcStamp now)
    o["round"] <- JsonValue.Create r.Round
    o["review_id"] <- JsonValue.Create r.ReviewId
    o["verdict_sha256"] <- JsonValue.Create(hashOf (File.ReadAllBytes(ReviewStore.verdictPath project session r.Round)))
    (match ReviewStore.signature project session r.Round with GateRecords.Valid key -> o["signed_with"] <- JsonValue.Create(Proof.visible key) | _ -> ())
    o["manual"] <- JsonValue.Create manual
    o["repos"] <-
        JsonArray(
            [| for p, state in repos ->
                   let x = JsonObject()
                   for key, value in [ "id", p.Judged.Repo.Id; "path", p.Judged.Repo.Path; "branch", p.Branch; "remote", (match p.Remote with Some m -> m.Name | None -> ""); "commit", p.Judged.Commit; "state", state ] do x[key] <- JsonValue.Create value
                   p.Judged.Merge |> Option.iter (fun m -> x["merged_from"] <- JsonValue.Create m.From; x["merged"] <- JsonValue.Create m.Commit)
                   x["named"] <- JsonArray([| for l in namedOf true p.Judged -> JsonValue.Create l :> JsonNode | null |])
                   x :> JsonNode | null |])
    PathSafety.SafeFile.WriteAllText(recordPath project session r.Round, o.ToJsonString PipelineHome.jsonOptions + "\n")

/// Compares every repository of the approved round `r` with its commit and pushes these commits, or none. `branch`: one that must be
/// among those that go out, for the pull request that comes next.
let push (project: string) (session: string) (now: DateTime) (r: ReviewStore.Round) (branch: string option) : Outcome =
    let manual = isManual project
    let refused (lines: string list) = { Code = 1; Lines = lines @ [ "nothing was pushed" ] }
    match read project session r, answered project session r with
    // `pr.type` and the repo table are in it
    | _ when (Repos.manifestFault project).IsSome -> refused [ (Repos.manifestFault project).Value ]
    | None, _ -> nothingToCompare $"round {r.Round} was opened by an older reins, which did not keep what it showed"
    | Some(Error e), _ -> refused [ $"{e}; run reins review open {session} again, so that the human answers what is there now" ]
    | _, Error why -> refused [ why ]
    | Some(Ok shown), Ok(how, late) ->
        // a round that is open and not answered takes nothing back
        let newest = ReviewStore.rounds project session |> List.fold max r.Round
        let isOpen = late @ if newest = r.Round then [] else [ $"NOTE round {newest} is open and not answered yet, so it does not count" ]
        let listed = Repos.listed project
        let outgoing = Map.ofList [ for s in shown do if s.Id <> "" then match commitOf (place project s.Id s.Path) with Some c -> s.Path, "160000 " + c | None -> () ]
        let plans =
            [ for s in shown ->
                  s,
                  (if s.Id <> "" && not (listed |> List.exists (fun x -> x.Id = s.Id && x.Path = s.Path)) then Error [ "it is not at its place in the repo table any more" ]
                   else planOf project session r manual outgoing s) ]
        let out = [ for _, p in plans do match p with Ok(Some p) -> p | _ -> () ]
        let stays = [ for s, p in plans do if p = Ok None && not s.Files.IsEmpty then $"{nameOf s}: it has no remote, so its change stays on this computer" ]
        let about (p: Plan) = $"{nameOf p.Judged.Repo}: {p.Judged.Commit} on {p.Branch}"
        match [ for s, p in plans do match p with Error why -> s, why | Ok _ -> () ] with
        | _ :: _ as faults ->
            refused
                [ for s, why in faults do for w in why do $"{nameOf s}: {w}"
                  for p in out do $"{about p}: is as approved, and waits for the others"
                  if faults |> List.exists (fun (_, why) -> why |> List.exists (fun w -> not (w.EndsWith(onceMore, StringComparison.Ordinal) && w.StartsWith("the newest ", StringComparison.Ordinal)))) then
                      $"commit what was approved and take out what was not, then run this command again. One more commit leaves it in the history: when it is in the last commit only, git commit --amend; else the commands above. Or, when the change is right as it is: reins review open {session}, so that the human answers it"
                  yield! isOpen ]
        | [] when branch |> Option.exists (fun b -> not (out |> List.exists (fun p -> p.Branch = b))) ->
            refused [ $"""the branch '{branch.Value}' is none of those that go out ({match out with [] -> "there is nothing to push" | _ -> String.Join(", ", [ for p in out -> $"{p.Branch} of {nameOf p.Judged.Repo}" ])}), so a pull request for it would show what nobody compared""" ]
        | [] when out.IsEmpty ->
            writeRecord project session now r manual []
            { Code = 0; Lines = how :: stays @ isOpen @ [ "nothing to push" ] }
        | [] ->
            let notes =
                [ for p in out do
                      match p.Tip with
                      | Some tip when not p.There -> $"NOTE {nameOf p.Judged.Repo}: the branch '{p.Branch}' was on '{p.Remote.Value.Name}' already; it moves from {short tip} to {short p.Judged.Commit}"
                      | _ -> ()
                      for n in namedOf false p.Judged do $"NOTE {nameOf p.Judged.Repo}: {n}"
                  yield! isOpen ]
            if manual then
                writeRecord project session now r true [ for p in out -> p, compared ]
                { Code = 0
                  Lines = how :: [ for p in out do $"{about p}: as approved" ] @ notes @ [ "pr.type is manual, so nothing was pushed. The human pushes these commits: git push <remote> <commit>:refs/heads/<branch>" ] }
            else
            let run (trial: bool) (p: Plan) = let at = place project p.Judged.Repo.Id p.Judged.Repo.Path in Repos.serverGit (snd at) (fst at) (pushArgs p trial) pushMs
            let waiting = out |> List.filter (fun p -> not p.There)
            match [ for p in waiting do match run true p with Error e -> $"{nameOf p.Judged.Repo}: a trial push to '{p.Remote.Value.Name}' failed: {e}" | Ok _ -> () ] with
            | _ :: _ as faults -> refused faults
            | [] ->
                // the first that fails ends it: the ones after it stay here
                let rec go (done': (Plan * string) list) (plans: Plan list) =
                    match plans with
                    | [] -> List.rev done', None
                    | p :: rest when p.There -> go ((p, pushed) :: done') rest
                    | p :: rest ->
                        match run false p with
                        | Ok _ -> go ((p, pushed) :: done') rest
                        | Error e -> List.rev done' @ [ for x in p :: rest -> x, (if x.There then pushed else notPushed) ], Some(p, e)
                let ended, failed = go [] out
                writeRecord project session now r false ended
                let lines =
                    [ how
                      yield! stays
                      for p, state in ended do
                          let to' = $"{about p} at '{p.Remote.Value.Name}'"
                          if state <> pushed then $"NOT pushed: {to'}" elif p.There then $"there already: {to'}" else $"pushed: {to'}" ]
                match failed with
                | None -> { Code = 0; Lines = lines @ notes @ [ $"recorded in {Path.GetRelativePath(project, recordPath project session r.Round).Replace('\\', '/')}. Next: the pull request, for these branches" ] }
                | Some(p, e) ->
                    { Code = 1
                      Lines = lines @ notes @ [ $"{nameOf p.Judged.Repo}: '{p.Remote.Value.Name}' did not take it: {e}"; "git cannot push several repositories as one: what is out stays out. Tell the human, and open no pull request before the rest is out; the same command goes on from here" ] }

// ---------------------------------------------------------------------------
// After it
// ---------------------------------------------------------------------------

/// The round of the record and whether everything it names is out; None: there is no record for this answer.
let private recorded (project: string) (session: string) (r: ReviewStore.Round) : JsonObject option =
    try
        match JsonNode.Parse(File.ReadAllText(recordPath project session r.Round)) with
        | :? JsonObject as o when str o "verdict_sha256" = hashOf (File.ReadAllBytes(ReviewStore.verdictPath project session r.Round)) -> Some o
        | _ -> None
    with _ -> None

/// Everything of the approved round is out, by the record.
let isOut (project: string) (session: string) (r: ReviewStore.Round) : bool =
    match recorded project session r with
    | Some o -> list o "repos" |> List.forall (fun x -> str x "state" <> notPushed)
    | None -> false

/// Whether `reins` kept what the round showed, so that a push of it can be compared.
let isKept (project: string) (session: string) (r: ReviewStore.Round) : bool = File.Exists(contentPath project session r.Round) || (read project session r).IsSome

/// Why a step after the gate is not done yet: what the human approved is not what is out, or nobody knows. And what the human
/// must know when nothing stops it.
let doneFault (project: string) (session: string) (r: ReviewStore.Round) : Result<string list, string> =
    let next = $"\nnext: run reins review push {session} and put right what it names, then step done again"
    match read project session r with
    | None -> Ok [ $"NOTE what this step pushed was not compared with what the human approved: round {r.Round} was opened by an older reins" ]
    | Some(Error e) -> Error e
    | Some(Ok shown) ->
        match recorded project session r with
        | None -> Error $"what was pushed is not known to be what the human approved in round {r.Round}{next}"
        | Some o when str o "manual" = "true" && not (isManual project) -> Error $"the commits were compared and not pushed{next}"
        | Some o ->
            let repos = list o "repos"
            let outgoing = Map.ofList [ for x in repos -> str x "path", "160000 " + str x "commit" ]
            let results =
                [ for s in shown do
                      match repos |> List.tryFind (fun x -> str x "id" = s.Id && str x "path" = s.Path) with
                      | None ->
                          // the workspace itself may have no remote
                          if not s.Files.IsEmpty && (s.Id <> "" || (remoteOf (place project s.Id s.Path) "") <> Ok None) then Error $"{nameOf s}: approved work in it, and no push of it is recorded"
                      | Some x ->
                          let at, branch, commit = place project s.Id s.Path, str x "branch", str x "commit"
                          let isPushed = str x "state" = pushed
                          match (if isPushed then ask at (str x "remote") |> Result.map (fun remote -> [ remote ]) else Ok(fetched at)) with
                          | Error e -> Error $"{nameOf s}: {e}"
                          | Ok remotes ->
                              let theirs = theirsOf project session s.Id at branch remotes
                              // the branch went on, or the work is in it by now: the commit of it that was merged then, when it is one of its commits
                              let merged = str x "merged"
                              let isTheirs = theirs.Into |> List.exists (fun (_, id) -> (gitAt at [ "merge-base"; "--is-ancestor"; merged; id ]).IsOk)
                              let into = if merged = "" || not (isTheirs || theirs.Away.IsSome) then [] else [ str x "merged_from", merged ]
                              match judge project session r s commit outgoing { theirs with Into = into } false with
                              | Error e -> Error $"{nameOf s}: {e}"
                              | Ok j when not j.Faults.IsEmpty -> Error $"""{nameOf s}: {short commit} is not what was approved: {String.Join("; ", j.Faults)}"""
                              | Ok _ when str x "state" = notPushed -> Error $"{nameOf s}: {short commit} was not pushed"
                              | Ok _ when not isPushed -> ()
                              | Ok _ ->
                                  match theirs.Away with
                                  | Some main when merged <> "" && not isTheirs -> Ok $"NOTE {nameOf s}: '{main}' went on since the push, so what came from it was not compared again"
                                  | _ -> ()
                                  match remotes.Head.Heads.TryFind branch with
                                  | Some id when id = commit -> ()
                                  | Some id -> Error $"{nameOf s}: '{branch}' on '{remotes.Head.Name}' is at {short id}, and what was compared and pushed is {short commit}"
                                  | None -> Ok $"NOTE {nameOf s}: there is no '{branch}' on '{remotes.Head.Name}' any more (merged and deleted?), so it was not compared" ]
            match results |> List.choose (function Error e -> Some e | Ok _ -> None) with
            | [] -> Ok((match answered project session r with Ok(_, late) -> late | Error _ -> []) @ (results |> List.choose Result.toOption))
            | faults -> Error $"""{String.Join(". ", faults)}{next}"""
