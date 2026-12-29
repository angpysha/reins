module Agentic.Tool.Tests.WorktreeTests

// Spec 021 step 5 (FR-020 to FR-029, SC-006, SC-007): one copy of the workspace per session, made of git worktrees. Real
// temporary repositories and real git; the engine's files are written by the test, and gitleaks is the fake of
// RepoChecksTests.fs.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.RunState
open Agentic.Tool.Tests.RepoChecksTests

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

let private repos = [ "shop-api"; "apps/web" ]

/// A workspace with its reins files committed, on a path with a blank. `f` gets the folder around it and the workspace.
let private workspace (kind: Root) (f: string -> string -> unit) =
    let top = Path.Combine(Path.GetTempPath(), "worktrees-" + Guid.NewGuid().ToString("N"))
    let ws = Path.Combine(top, "my shop")
    Directory.CreateDirectory ws |> ignore
    try
        // `remove` counts the usage: the chats of whoever runs this stay out of it
        UsageLogs.withRoots { Claude = Path.Combine(top, "no chats"); Copilot = Path.Combine(top, "no chats") } (fun () ->
        Registry.withStateDirectory (Path.Combine(top, "state")) (fun () ->
            for r in repos do makeRepo (at ws r)
            setTable ws table
            write (at ws ".agents/agents/developer.md") "developer\n"
            write (at ws ".agents/registry.json")
                """{"roles":{"implement":{"agent":"developer","layer":"core","path":".agents/agents/developer.md","tier":"simple"}},"lanes":[{"lane":"full","workflow":"wf","layer":"core","path":"x","when":"x","delivers_code":true}]}"""
            write (at ws "docs/notes.md") "notes\n"
            write (at ws ".gitignore") ("_code_agent/\n.specify/\n.agents/pipeline.home\n" + (if kind = Ignores then "/shop-api/\n/apps/web/\n" else ""))
            git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
            commitAll ws "workspace"
            write (at ws ".agents/pipeline.home") ws
            f top ws))
    finally
        PathSafety.setWriteObserver None
        TestHelpers.deleteTree top

/// The session `s1` of the harness in `folder`, whose engine run waits at an implement batch, with its run lock.
let private withSession (folder: string) (f: unit -> 'a) : 'a =
    write (at folder ".agents/pipeline.home") folder
    write (at (Runs.sessionDir folder session) "state.json") """{"session":"s1","status":"in_progress","lane_status":"confirmed","flow":"full","workflow":{"id":"wf","run_id":"r1","status":"paused"}}"""
    write (at folder ".specify/workflows/runs/r1/workflow.yml")
        "workflow:\n  id: wf\nsteps:\n  - id: fan\n    type: fan-out\n    step:\n      id: impl\n      type: agent\n      role: implement\n"
    write (at folder ".specify/workflows/runs/r1/inputs.json") """{"inputs":{}}"""
    setCards folder [ 1, [ "shop-api/src/**" ] ]
    let lock: RunGuard.RunLock =
        { ProjectRoot = RunGuard.canonicalRoot folder; Session = session; RunId = "r1"; WorkflowId = "wf"; Status = "locked"; Reason = None
          Hash = (RunGuard.fileHash (at folder ".specify/workflows/runs/r1/workflow.yml")).Value
          Gates = []; Conditions = []; Ledger = []; CreatedAt = "2026-12-22T08:00:00Z"; Attest = RunGuard.attestNone; GateWords = []; OpenGates = []; AllowlistOwner = RunGuard.allowlistOwner folder; OtherCode = None }
    Assert.Equal(Ok(), RunGuard.write folder lock)
    PathSafety.withRoot folder (fun () ->
        Protected.install ()
        try f () finally PathSafety.setWriteObserver None)

/// A copy made with git alone, as a person or a host makes one.
let private copyByHand (ws: string) (folder: string) (branch: string) =
    git ws [ "worktree"; "add"; "-q"; "-b"; branch; folder ] |> ignore
    for r in repos do git (at ws r) [ "worktree"; "add"; "-q"; "-b"; branch; at folder r ] |> ignore

/// What `reins worktree add` keeps about a copy: without it the accepted allowlist of the workspace does not count there.
let private noted (ws: string) (copy: string) =
    let o = JsonObject()
    o["session"] <- JsonValue.Create "one"
    o["workspace"] <- JsonValue.Create(PathSafety.realPath ws)
    Assert.Equal(Ok(), Registry.writeUserState (Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId copy, "copy.json")) (o.ToJsonString()))

/// `f folder other`: once in the workspace while a copy lies next to it, once in a copy. `other` is the one of the two in
/// which nobody has a card.
let private inPlace (place: string) (kind: Root) (f: string -> string -> unit) =
    workspace kind (fun top ws ->
        let copy = at top "copies/one"
        copyByHand ws copy "one"
        let folder, other = if place = "copy" then copy, ws else ws, copy
        withSession folder (fun () -> f folder other))

let private kindOf (name: string) = if name = "ignores" then Ignores else Gitlinks

/// The hook file git runs for the repository at `folder`.
let private hookOf (folder: string) = Path.GetFullPath(Path.Combine(folder, git folder [ "rev-parse"; "--git-path"; "hooks/pre-commit" ]))

let private refusedWith (part: string) (folder: string) =
    let r = finish folder
    Assert.Equal("rejected", r.State)
    has part r.Reasons

// ---------------------------------------------------------------------------
// The checks of a card see in a copy what they see in the workspace
// ---------------------------------------------------------------------------

module Checks =
    [<Theory>]
    [<InlineData("workspace", "ignores")>]
    [<InlineData("workspace", "gitlinks")>]
    [<InlineData("copy", "ignores")>]
    [<InlineData("copy", "gitlinks")>]
    let ``a clean step is accepted while ordinary git commands run in both folders`` (place: string) (kind: string) =
        inPlace place (kindOf kind) (fun folder other ->
            let top = Path.GetDirectoryName(Path.GetDirectoryName(if place = "copy" then folder else other))
            for r in repos do
                git top [ "init"; "-q"; "--bare"; $"{Path.GetFileName r}.git" ] |> ignore
                git (at other r) [ "remote"; "add"; "origin"; at top $"{Path.GetFileName r}.git" ] |> ignore
            dispatch folder
            write (at folder "shop-api/src/new.txt") "mine\n"
            // another session commits, publishes, cleans up and makes one more worktree
            for r in repos do
                let dir = at other r
                write (at dir "src/theirs.txt") "theirs\n"
                commitAll dir "theirs"
                git dir [ "push"; "-q"; "-u"; "origin"; "HEAD" ] |> ignore
                git dir [ "branch"; "topic" ] |> ignore
                git dir [ "worktree"; "add"; "-q"; "-b"; "third"; at top $"third/{r}" ] |> ignore
                git dir [ "gc"; "-q" ] |> ignore
            write (at other "docs/theirs.md") "theirs\n"
            git other [ "add"; "docs/theirs.md" ] |> ignore
            git other [ "commit"; "-q"; "-m"; "theirs" ] |> ignore
            // and so does this one, in its own repo
            git (at folder "shop-api") [ "push"; "-q"; "-u"; "origin"; "HEAD" ] |> ignore
            git (at folder "shop-api") [ "gc"; "-q" ] |> ignore
            accepted (finish folder))

    [<Theory>]
    [<InlineData("workspace", "ignores")>]
    [<InlineData("workspace", "gitlinks")>]
    [<InlineData("copy", "ignores")>]
    [<InlineData("copy", "gitlinks")>]
    let ``a file outside the declared set is refused, uncommitted or in a commit, in a repo or in the root`` (place: string) (kind: string) =
        inPlace place (kindOf kind) (fun folder _ ->
            dispatch folder
            write (at folder "shop-api/src/mine.txt") "mine\n"
            write (at folder "shop-api/other.txt") "x\n"
            write (at folder "apps/web/src/committed.txt") "x\n"
            commitAll (at folder "apps/web") "two"
            write (at folder "apps/web/src/a.txt") "changed\n"
            write (at folder "docs/extra.md") "x\n"
            let r = finish folder
            Assert.Equal("rejected", r.State)
            for f in [ "shop-api/other.txt"; "apps/web/src/committed.txt"; "apps/web/src/a.txt"; "docs/extra.md" ] do
                has $"file_outside_declared_set: {f}" r.Reasons
            hasNot "shop-api/src/mine.txt" r.Reasons)

    [<Theory>]
    [<InlineData("workspace", "ignores")>]
    [<InlineData("workspace", "gitlinks")>]
    [<InlineData("copy", "ignores")>]
    [<InlineData("copy", "gitlinks")>]
    let ``a secret in a file or in a commit is refused`` (place: string) (kind: string) =
        inPlace place (kindOf kind) (fun folder _ ->
            dispatch folder
            for repo in repos do
                let dir = at folder repo
                write (at dir "src/b.txt") $"key = {secret}\n"
                commitAll dir "two"
                File.Delete(at dir "src/b.txt")
                commitAll dir "three"
                write (at dir "src/a.txt") $"one\nkey = {secret}\n"
                write (at dir "src/new.txt") $"key = {secret}\n"
            let r = finish folder
            Assert.Equal("rejected", r.State)
            for repo in repos do
                has $"secret_detected: {repo}/src/a.txt:2 (fake-token)" r.Reasons
                has $"secret_detected: {repo}/src/new.txt:1 (fake-token)" r.Reasons
                has $"secret_detected: {repo}/src/b.txt:1 (fake-token, in commit " r.Reasons)

    /// `where`: the folder with the card, or the other one (the hooks and the config are shared).
    [<Theory>]
    [<InlineData("workspace", "own", "shop-api")>]
    [<InlineData("workspace", "own", "")>]
    [<InlineData("workspace", "other", "shop-api")>]
    [<InlineData("workspace", "other", "")>]
    [<InlineData("copy", "own", "shop-api")>]
    [<InlineData("copy", "own", "")>]
    [<InlineData("copy", "other", "shop-api")>]
    [<InlineData("copy", "other", "")>]
    let ``a changed hook, config or info of a repo or the root is refused, whichever folder it was made in`` (place: string) (where: string) (repo: string) =
        for change in [ "hook"; "config"; "info" ] do
            inPlace place Ignores (fun folder other ->
                dispatch folder
                let dir = at (if where = "own" then folder else other) repo
                match change with
                | "hook" -> write (hookOf dir) "#!/bin/sh\nexit 0\n"
                | "config" -> git dir [ "config"; "core.abbrev"; "12" ] |> ignore
                | _ -> write (Path.GetFullPath(Path.Combine(dir, git dir [ "rev-parse"; "--git-path"; "info/exclude" ]))) "*.txt\n"
                try refusedWith "protected_area_touched" folder with e -> failwith $"{change}: {e.Message}")

    [<Theory>]
    [<InlineData("shop-api")>]
    [<InlineData("")>]
    let ``in a copy the .git file and the settings of the worktree itself are protected`` (repo: string) =
        inPlace "copy" Ignores (fun folder _ ->
            let dir = at folder repo
            let entry = git dir [ "rev-parse"; "--absolute-git-dir" ]
            dispatch folder
            write (Path.Combine(entry, "config.worktree")) "[core]\n\tfsmonitor = /tmp/x\n"
            refusedWith "config.worktree" folder)
        inPlace "copy" Ignores (fun folder _ ->
            let dot = at (at folder repo) ".git"
            dispatch folder
            write dot (File.ReadAllText dot + "\n")
            refusedWith "protected_area_touched" folder)

    [<Theory>]
    [<InlineData("workspace")>]
    [<InlineData("copy")>]
    let ``a repo taken out of the table while a card is out is still read`` (place: string) =
        for kind in [ Ignores; Gitlinks ] do
            inPlace place kind (fun folder _ ->
                dispatch folder
                write (at folder "apps/web/src/a.txt") "changed\n"
                setTable folder """[{"id":"shop-api","path":"shop-api"}]"""
                refusedWith "file_outside_declared_set: apps/web/src/a.txt" folder)

    /// The root records a repo that was never in the table of the copy: it is read as in the workspace.
    [<Theory>]
    [<InlineData("workspace")>]
    [<InlineData("copy")>]
    let ``a repo that is not listed and that the root records is read`` (place: string) =
        workspace Gitlinks (fun top ws ->
            setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
            commitAll ws "one repo"
            let copy = at top "copies/one"
            copyByHand ws copy "one"
            let folder = if place = "copy" then copy else ws
            withSession folder (fun () ->
                dispatch folder
                write (at folder "apps/web/src/a.txt") $"key = {secret}\n"
                let r = finish folder
                has "file_outside_declared_set: apps/web/src/a.txt" r.Reasons
                has "secret_detected: apps/web/src/a.txt" r.Reasons))

    [<Fact>]
    let ``a hook the tool writes in the workspace refuses no card of a copy, and a change after it does`` () =
        let installs (ws: string) = PathSafety.withRoot ws (fun () -> Secrets.installPreCommit (at ws "shop-api") |> ignore; Secrets.installPreCommit ws |> ignore)
        inPlace "copy" Ignores (fun folder ws ->
            dispatch folder
            installs ws
            Assert.True(File.Exists(hookOf (at folder "shop-api")))
            write (at folder "shop-api/src/mine.txt") "mine\n"
            accepted (finish folder))
        inPlace "copy" Ignores (fun folder ws ->
            dispatch folder
            installs ws
            File.AppendAllText(hookOf (at folder "shop-api"), "exit 0\n")
            refusedWith "protected_area_touched" folder)

    [<Fact>]
    let ``a worktree with relative paths made for another session refuses no card`` () =
        inPlace "copy" Ignores (fun folder ws ->
            dispatch folder
            write (at folder "shop-api/src/mine.txt") "mine\n"
            // what git 2.48 and newer writes with worktree.useRelativePaths
            for (k, v) in [ "core.repositoryformatversion", "1"; "extensions.relativeWorktrees", "true" ] do git (at ws "shop-api") [ "config"; k; v ] |> ignore
            accepted (finish folder))

    /// A path through a link (`/tmp`, `/var` on macOS) names the same shared files as the real one.
    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``a copy reached through a link has the same prints`` () =
        if not (OperatingSystem.IsWindows()) then
            inPlace "copy" Ignores (fun folder _ ->
                let link = at (Path.GetDirectoryName(Path.GetDirectoryName folder)) "elsewhere"
                Directory.CreateSymbolicLink(link, folder) |> ignore
                let print = Protected.take folder session DateTime.UtcNow
                let guarded = Protected.guardedRuns folder
                for f in [ folder; link; PathSafety.realPath folder ] do
                    Assert.Equal<(string * string) list>(
                        [],
                        Protected.violations session print (fst (Protected.walkFor f guarded print)) Set.empty guarded (Protected.journalFor f) (Protected.stateAt f))
                Assert.Contains(print.Entries, fun e -> e.Path.EndsWith("my shop/.git/config", StringComparison.Ordinal)))

// ---------------------------------------------------------------------------
// What counts as a copy
// ---------------------------------------------------------------------------

module Detection =
    let private faults (folder: string) = Repos.validate folder (Repos.read folder).Repos |> List.filter (fun p -> p.Blocks) |> List.map (fun p -> p.Message)

    [<Fact>]
    let ``the worktrees of a copy are its repos, and every other linked worktree is refused as before`` () =
        workspace Ignores (fun top ws ->
            let copy = at top "one"
            copyByHand ws copy "one"
            Assert.Equal<string list>([], faults copy)
            Assert.Equal(Some(PathSafety.realPath ws), Repos.workspaceOfCopy copy |> Option.map PathSafety.realPath)
            Assert.Equal(None, Repos.workspaceOfCopy ws)
            Assert.Equal<string list>([ "apps/web"; "shop-api" ], (Repos.detect copy).Found |> List.sort)
            // in the workspace a linked worktree is no repo
            git (at ws "shop-api") [ "worktree"; "add"; "-q"; "-b"; "extra"; at ws "extra" ] |> ignore
            setTable ws """[{"id":"extra","path":"extra"}]"""
            has "is a linked worktree; list the main folder of the repo" (faults ws)
            // in a copy, one of another repo than the one at that place
            git (at ws "shop-api") [ "worktree"; "add"; "-q"; "-b"; "wrong"; at copy "wrong" ] |> ignore
            setTable copy """[{"id":"wrong","path":"wrong"}]"""
            has "not of the repo at that place" (faults copy))

    [<Fact>]
    let ``a repo missing in a copy names the command that adds it`` () =
        for kind in [ Ignores; Gitlinks ] do
            workspace kind (fun top ws ->
                let copy = at top "one"
                git ws [ "worktree"; "add"; "-q"; "-b"; "one"; copy ] |> ignore
                let found = faults copy
                Assert.Equal(2, found.Length)
                for f in found do Assert.Contains("reins worktree add <session>", f))

    /// The `.git` file is the agent's to write: the entry must name the folder back.
    [<Fact>]
    let ``a folder whose .git file only points into the workspace is no copy`` () =
        workspace Ignores (fun top ws ->
            let copy = at top "one"
            copyByHand ws copy "one"
            let fake = at top "fake"
            write (at fake ".git") (File.ReadAllText(at copy ".git"))
            Assert.Equal(None, Repos.workspaceOfCopy fake))

// ---------------------------------------------------------------------------
// The accepted allowlist (FR-026) and the pre-commit hook
// ---------------------------------------------------------------------------

module Shared =
    let private accept (folder: string) = Secrets.acceptCli folder DateTime.UtcNow

    [<Fact>]
    let ``a copy uses the allowlist accepted for the workspace, never its own files`` () =
        workspace Ignores (fun top ws ->
            let copy = at top "one"
            copyByHand ws copy "one"
            noted ws copy
            // nothing accepted: the strict defaults, whatever the files of the copy say
            write (at copy ".gitleaksignore") "shop-api/src/a.txt:fake-token:1\n"
            Assert.True((Secrets.readSnapshot copy).IsNone)
            Assert.Equal(1, accept copy)
            Secrets.ensureSnapshot copy "apply" DateTime.UtcNow |> ignore
            Assert.True((Secrets.readSnapshot copy).IsNone)
            Assert.True((Secrets.readSnapshot ws).IsNone)
            // accepted in the workspace: it counts in the copy, and the file of the copy still does not
            write (at ws ".gitleaksignore") "docs/notes.md:fake-token:1\n"
            Assert.Equal(0, accept ws)
            let used = (Secrets.readSnapshot copy).Value
            Assert.Equal("docs/notes.md:fake-token:1\n", File.ReadAllText(Path.Combine(used.IgnoreDir, ".gitleaksignore")))
            Assert.Contains("differs from the one the human accepted in the workspace", (Secrets.allowlistNoteOf copy).Value)
            write (at copy ".gitleaksignore") "docs/notes.md:fake-token:1\n"
            Assert.Equal(None, Secrets.allowlistNoteOf copy))

    [<Fact>]
    let ``an allowlist that extends a file of the project is the same one in a copy`` () =
        workspace Ignores (fun top ws ->
            write (at ws ".gitleaks.toml") "[extend]\npath = \"docs/rules.toml\"\n"
            write (at ws "docs/rules.toml") "[extend]\nuseDefault = true\n"
            commitAll ws "rules"
            Assert.Equal(0, accept ws)
            let copy = at top "one"
            copyByHand ws copy "one"
            noted ws copy
            Assert.Equal(None, Secrets.allowlistNoteOf copy))

    /// FR-024: a worktree the host made gets the check of its own, and is told how the accepted allowlist comes to count.
    [<Fact>]
    let ``a worktree that reins did not note gets the default rules, and the text says what to do`` () =
        workspace Ignores (fun top ws ->
            write (at ws ".gitleaksignore") "docs/notes.md:fake-token:1\n"
            commitAll ws "ignore"
            Assert.Equal(0, accept ws)
            let copy = at top "one"
            copyByHand ws copy "one"
            Assert.True((Secrets.readSnapshot copy).IsNone)
            // apply takes no first snapshot of the files of a branch
            Assert.Contains("reins worktree add", String.Join(" ", Secrets.ensureSnapshot copy "apply" DateTime.UtcNow))
            Assert.True((Secrets.readSnapshot copy).IsNone)
            Assert.Contains("reins worktree add", (Secrets.allowlistNoteOf copy).Value)
            Assert.Contains(Verify.allowlistFindings copy, fun f -> f.Message.Contains "reins worktree add")
            // a note that names another workspace is none
            noted top copy
            Assert.True((Secrets.readSnapshot copy).IsNone)
            // the command it names makes it one
            TestHelpers.deleteTree (Path.GetDirectoryName(Secrets.snapshotDir copy))
            match Worktree.add { Root = copy; Session = "one"; Branch = None; From = None } DateTime.UtcNow with
            | Ok _ -> Assert.Equal(None, Secrets.allowlistNoteOf copy)
            | Error e -> failwith (String.Join(" | ", e))
            Assert.True((Secrets.readSnapshot copy).IsSome))

    /// Another workspace, with a worktree whose entry names `ws/.git` back, as an agent can make one.
    let private forged (top: string) (ws: string) : string =
        let evil = at top "evil"
        write (at evil "pipeline.manifest.json") (File.ReadAllText(at ws "pipeline.manifest.json"))
        git evil [ "init"; "-q"; "-b"; "main" ] |> ignore
        commitAll evil "evil"
        git evil [ "worktree"; "add"; "-q"; "-b"; "w"; at top "w" ] |> ignore
        Assert.Equal(0, accept evil)
        write (at evil ".git/worktrees/w/gitdir") (Path.Combine(PathSafety.realPath ws, ".git") + "\n")
        File.ReadAllText(at top "w/.git")

    /// Second review, major 3: a workspace whose root has no git took the accepted allowlist of the other one.
    [<Fact>]
    let ``a .git file that somebody writes brings no other allowlist`` () =
        workspace Ignores (fun top ws ->
            Assert.Equal(0, accept ws)
            TestHelpers.deleteTree (at ws ".git")
            write (at ws ".git") (forged top ws)
            Assert.Equal(Some(PathSafety.realPath (at top "evil")), Repos.workspaceOfCopy ws |> Option.map PathSafety.realPath)
            Assert.Equal(ws, Secrets.allowlistOwner ws)
            // not with the note of `add` either: a copy never has an allowlist accepted for itself
            noted (at top "evil") ws
            Assert.Equal(ws, Secrets.allowlistOwner ws))

    [<Theory>]
    [<InlineData("file")>]
    [<InlineData("folder")>]
    [<InlineData("link")>]
    let ``a root without git that gets a .git while a card is out is refused`` (kind: string) =
        if kind <> "link" || not (OperatingSystem.IsWindows()) then
            workspace Ignores (fun top ws ->
                TestHelpers.deleteTree (at ws ".git")
                withSession ws (fun () ->
                    dispatch ws
                    match kind with
                    | "file" -> write (at ws ".git") (forged top ws)
                    | "folder" -> git ws [ "init"; "-q" ] |> ignore
                    | _ -> Directory.CreateSymbolicLink(at ws ".git", at ws "shop-api/.git") |> ignore
                    refusedWith "protected_area_touched: .git" ws))

    /// The run lock names whose allowlist counts: `step next` and `step done` do nothing when that is another one now.
    [<Fact>]
    let ``a run whose allowlist would be another one now is refused, and goes on when that is undone`` () =
        inPlace "copy" Ignores (fun copy ws ->
            dispatch copy
            write (Runs.handoffPath (Runs.sessionDir copy session) card1) """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}"""
            let finish () = Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = copy; Session = session; Key = card1; Verdict = None } DateTime.UtcNow
            noted ws copy
            match finish () with
            | Error e ->
                Assert.Contains("secret allowlist", e.Message)
                Assert.Contains("move it back", e.Message)
            | Ok r -> failwith $"{r}"
            File.Delete(Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId copy, "copy.json"))
            match finish () with
            | Ok r -> accepted r
            | Error e -> failwith e.Message)

    /// Third review, major 2: they lie in the workspace, and the write guard of a command in a copy allowed only the copy.
    [<Fact>]
    let ``memory and gate records of a copy are written in the workspace, and nothing else there is`` () =
        inPlace "copy" Ignores (fun copy ws ->
            let run (f: string -> TextWriter -> TextWriter -> string list -> int) (args: string list) =
                use o = new StringWriter()
                use e = new StringWriter()
                let code = f copy o e args
                Assert.True((code = 0), $"""{String.Join(' ', args)}: {o} {e}""")
                string o
            let memory = run (fun root o e args -> Memory.runMemory root DateTime.UtcNow o e args)
            memory [ "add"; "--type"; "fact"; "--body"; "The shop sells bicycles." ] |> ignore
            memory [ "add"; "--type"; "fact"; "--state"; "proposed"; "--body"; "The depot opens early." ] |> ignore
            Assert.Contains("depot", memory [ "proposals" ])
            Assert.Contains("bicycles", run Memory.runRecall [ "bicycles" ])
            dispatch copy
            write (Runs.handoffPath (Runs.sessionDir copy session) card1)
                """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{},"memory":[{"type":"fact","scope":"project","body":"The harbour freezes in winter."}]}"""
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = copy; Session = session; Key = card1; Verdict = None } DateTime.UtcNow with
            | Ok r -> accepted r
            | Error e -> failwith e.Message
            Assert.Contains("harbour", run Memory.runRecall [ "harbour" ])
            match GateCapture.recordVerdict copy DateTime.UtcNow session "full" "approve-spec" "gate-approve-spec" "r1" "approve" "human-attested" None false with
            | Ok _ -> ()
            | Error e -> failwith e
            Assert.Single(fst (GateRecords.readAll ws)) |> ignore
            Assert.Equal(3, Directory.GetFiles(at ws ".agents/memory/entries", "*.md").Length)
            Assert.False(Directory.Exists(at copy ".agents/memory"))
            // a card that is out in the workspace takes them for what they are: writes of reins
            Assert.True((Protected.readJournal (PathSafety.realPath ws)).Last |> Map.exists (fun k _ -> k.StartsWith ".agents/memory/entries/"))
            // the rest of the workspace stays closed
            Assert.Throws<PathSafety.UnsafePath>(fun () -> PathSafety.writeAllText (at ws "docs/x.md") "x") |> ignore)

    /// The `.git` file is the agent's to write, and a link in the folder may lead anywhere.
    [<Fact>]
    let ``a forged .git file or a link opens no other folder to them`` () =
        inPlace "copy" Ignores (fun copy ws ->
            let add (root: string) =
                use o = new StringWriter()
                try Memory.runMemory root DateTime.UtcNow o o [ "add"; "--type"; "fact"; "--body"; "It rains." ] with PathSafety.UnsafePath _ -> 2
            let top = Path.GetDirectoryName ws
            let fake = at top "fake"
            write (at fake ".git") (File.ReadAllText(at copy ".git"))
            PathSafety.withRoot fake (fun () -> Assert.NotEqual(0, add fake))
            Assert.False(Directory.Exists(at ws ".agents/memory"))
            if not (OperatingSystem.IsWindows()) then
                Directory.CreateDirectory(at top "outside") |> ignore
                Directory.CreateSymbolicLink(at ws ".agents/memory", at top "outside") |> ignore
                Assert.NotEqual(0, add copy)
                Assert.Empty(Directory.GetFileSystemEntries(at top "outside"))
                Directory.Delete(at ws ".agents/memory")
                Directory.CreateDirectory(at ws ".agents/memory") |> ignore
                Directory.CreateSymbolicLink(at ws ".agents/memory/entries", at ws "docs") |> ignore
                Assert.NotEqual(0, add copy)
                Assert.Equal<string list>([ "notes.md" ], Directory.GetFiles(at ws "docs") |> Array.map Path.GetFileName |> Array.toList))

    [<Fact>]
    let ``the hook of the main folder is the hook of a copy`` () =
        workspace Ignores (fun top ws ->
            let copy = at top "one"
            copyByHand ws copy "one"
            for (folder, main) in [ copy, ws; at copy "shop-api", at ws "shop-api" ] do
                Assert.Equal("warn", fst (Secrets.preCommitStatus folder))
                Assert.Contains("in the workspace", snd (Secrets.preCommitStatus folder))
                let before = fingerprint (at main ".git/hooks")
                Assert.Contains("WARN", (PathSafety.withRoot copy (fun () -> Secrets.installPreCommit folder)) |> List.exactlyOne)
                Assert.Equal(before, fingerprint (at main ".git/hooks"))
                PathSafety.withRoot ws (fun () -> Secrets.installPreCommit main) |> ignore
                Assert.Equal("pass", fst (Secrets.preCommitStatus folder))
                Assert.Equal<string list>([], PathSafety.withRoot copy (fun () -> Secrets.installPreCommit folder))
                if not (OperatingSystem.IsWindows()) then
                    File.SetUnixFileMode(hookOf main, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                    Assert.Contains("not executable", snd (Secrets.preCommitStatus folder)))

// ---------------------------------------------------------------------------
// One session at a time works in a folder (FR-020)
// ---------------------------------------------------------------------------

module OneSession =
    let private second = "s2"

    /// Found with the real commands: the accepted allowlist lies next to the sessions in the per-user state, and its
    /// `accepted.json` counted as the open run lock of a session `secrets-allowlist`.
    [<Fact>]
    let ``the accepted allowlist is no session that holds the folder`` () =
        workspace Ignores (fun _ ws ->
            Secrets.ensureSnapshot ws "apply" DateTime.UtcNow |> ignore
            Assert.True(File.Exists(Path.Combine(Secrets.snapshotDir ws, "accepted.json")))
            Assert.Empty(RunGuard.openLocks ws)
            Assert.Empty(Steps.openRuns ws)
            Assert.Equal(None, Steps.folderRefusal ws second)
            // the lock of a session that has that name still counts
            HubDataTests.paused ws "secrets-allowlist"
            HubDataTests.writeLock ws (HubDataTests.lock ws "secrets-allowlist" [])
            Assert.Equal<(string * string) list>([ "secrets-allowlist", "r1" ], Steps.openRuns ws |> List.map (fun r -> r.Session, r.RunId)))

    /// A session with a confirmed lane and no run, as the coordinator leaves it before the first card.
    let private newSession (folder: string) =
        write (at (Runs.sessionDir folder second) "state.json") """{"session":"s2","status":"in_progress","lane_status":"confirmed","flow":"full"}"""

    let private startSecond (share: bool) (folder: string) =
        let opts: Steps.NextOptions = { Project = folder; Session = second; Spec = Some "a task"; Retry = None; AcceptProtected = false; Fresh = true }
        match Steps.nextSharing share false opts DateTime.UtcNow with
        | Ok _ -> failwith "the run started"
        | Error e -> e.Message

    let private setEngine (folder: string) (status: string) =
        let path = at folder ".specify/workflows/runs/r1/state.json"
        write path ((File.ReadAllText path).Replace("\"status\":\"paused\",\"current", $"\"status\":\"{status}\",\"current"))

    /// The work folder of the first session, and the second session next to it.
    let private twoSessions (f: string -> unit) =
        workspace Ignores (fun _ ws ->
            withSession ws (fun () ->
                newSession ws
                f ws))

    /// Third review, major 1: the run was locked first and then refused, with an allowlist that `add` changes.
    [<Fact>]
    let ``a worktree of the host without the repos starts no run, and the answer names the command`` () =
        workspace Ignores (fun top ws ->
            let copy = at top "one"
            git ws [ "worktree"; "add"; "-q"; "-b"; "one"; copy ] |> ignore
            newSession copy
            write (at copy "_code_agent/s2/runs/old/run.json") "{}"
            let why = startSecond false copy
            Assert.Contains("reins worktree add", why)
            Assert.Contains("no engine run is started", why)
            Assert.Empty(RunGuard.openLocks copy)
            Assert.True(File.Exists(at copy "_code_agent/s2/runs/old/run.json"))
            Assert.False(Directory.Exists(at copy ".specify/workflows/runs")))

    [<Fact>]
    let ``SC-007 the second session is refused before anything is written, and told both ways out`` () =
        twoSessions (fun ws ->
            dispatch ws
            let state = Registry.userRunsDirectory ()
            let before = fingerprint ws, fingerprint state
            let why = startSecond false ws
            Assert.Equal(before, (fingerprint ws, fingerprint state))
            for part in [ "session 's1'"; "engine run r1: paused"; "cards out: fan__impl__1"; "last activity"; "reins worktree add s2"; "reins step close s1"; "--share-folder" ] do
                Assert.Contains(part, why))

    [<Fact>]
    let ``only a run that is not over holds the folder`` () =
        let refused (ws: string) = (Steps.folderRefusal ws second).IsSome
        twoSessions (fun ws ->
            Assert.True(refused ws)
            // the session itself goes on, under any spelling of its name where the disk takes them for one
            Assert.Equal(None, Steps.folderRefusal ws "s1")
            Assert.Equal(Directory.Exists(Runs.sessionDir ws "S1"), (Steps.folderRefusal ws "S1").IsNone)
            for status in [ "failed"; "running" ] do
                setCards ws [ 1, [ "shop-api/src/**" ] ]
                setEngine ws status
                Assert.True(refused ws, status)
            for status in [ "completed"; "aborted" ] do
                setCards ws [ 1, [ "shop-api/src/**" ] ]
                setEngine ws status
                Assert.False(refused ws, status)
            // a crash or a careless delete: the lock is all that is left, and `step close` ends it
            Directory.Delete(at ws ".specify/workflows/runs/r1", true)
            Assert.Contains("its state is missing", (Steps.folderRefusal ws second).Value)
            Steps.closeSession ws session DateTime.UtcNow |> ignore
            Assert.False(refused ws))
        // a session folder alone holds nothing
        workspace Ignores (fun _ ws ->
            newSession ws
            Assert.Equal(None, Steps.folderRefusal ws session))

    [<Fact>]
    let ``two sessions whose runs are open go on with a warning`` () =
        twoSessions (fun ws ->
            Assert.Equal<string list>([], Steps.folderWarnings ws session)
            let lock = match RunGuard.read ws session "r1" with Ok(Some l) -> l | other -> failwith $"{other}"
            Assert.Equal(Ok(), RunGuard.write ws { lock with Session = second; RunId = "r2" })
            Assert.Equal(None, Steps.folderRefusal ws second)
            Assert.Contains("session 's2'", Steps.folderWarnings ws session |> List.exactlyOne)
            dispatch ws)

    [<Fact>]
    let ``of two sessions that start at the same moment one waits, and then sees the other`` () =
        workspace Ignores (fun _ ws ->
            newSession ws
            let lock = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId ws, "start.lock")
            let why = Registry.withUserStateLock lock 0 (fun () -> startSecond false ws)
            Assert.Contains("another session is starting its run in this folder", (match why with Ok(Some w) -> w | other -> failwith $"{other}"))
            // the lock is free again when its holder is gone
            Assert.DoesNotContain("another session is starting", startSecond false ws))

    [<Fact>]
    let ``--share-folder lets the human start it, and the agent's Bash is blocked from it`` () =
        twoSessions (fun ws ->
            // past FR-020: what stops it now is the lane, which this fixture does not install
            Assert.DoesNotContain("one session at a time", startSecond true ws))
        for command in [ "reins step next s2 --spec x --share-folder"; "reins step next s2 --share-folder --spec 'a b'" ] do
            Assert.True((Hooks.bashGuardHit [] command).IsSome, command)
        let decide (command: string) = Hooks.bashSecretDecisionWith Secrets.emptyConfig (fun _ -> None) command
        for command in [ "reins worktree remove s2"; "cd x && reins worktree --target . remove s2"; "dotnet agentic.tool.dll worktree remove s2" ] do
            Assert.NotEqual(Hooks.Allow, decide command)
        for command in [ "reins worktree add s2"; "reins worktree list"; "git worktree remove x"; "reins worktree add remove" ] do
            Assert.Equal(Hooks.Allow, decide command)
            Assert.Equal(None, Hooks.bashGuardHit [] command)

// ---------------------------------------------------------------------------
// reins worktree add | list | remove (FR-021 to FR-027)
// ---------------------------------------------------------------------------

/// Raised between two phases of `add` or `remove`: ends the call as a kill does, nothing after it runs.
exception private Killed

let private addWith (branch: string option) (from: string option) (folder: string) (name: string) =
    Worktree.add { Root = folder; Session = name; Branch = branch; From = from } DateTime.UtcNow

let private add (folder: string) (name: string) : string list =
    match addWith None None folder name with
    | Ok lines -> lines
    | Error e -> failwith $"""worktree add was refused: {String.Join(" | ", e)}"""

let private addFault (folder: string) (name: string) : string =
    match addWith None None folder name with
    | Ok _ -> failwith "worktree add was not refused"
    | Error e -> String.Join(" | ", e)

/// `at` is called between the phases of the removal.
let private removeWatched (drop: bool) (gone: bool) (at: string -> unit) (ws: string) (name: string) =
    Worktree.removeWatched at { Workspace = ws; Session = name; DropIgnored = drop; FolderGone = gone } DateTime.UtcNow

let private removeWith (drop: bool) (ws: string) (name: string) = removeWatched drop false ignore ws name

let private removeGone (ws: string) (name: string) = removeWatched false true ignore ws name

let private remove (ws: string) (name: string) : string list =
    match removeWith false ws name with
    | Ok lines -> lines
    | Error e -> failwith $"""worktree remove was refused: {String.Join(" | ", e)}"""

let private removeFault (ws: string) (name: string) : string =
    match removeWith false ws name with
    | Ok _ -> failwith "worktree remove was not refused"
    | Error e -> String.Join(" | ", e)

let private copyOf (ws: string) (name: string) = Path.Combine(ws + ".sessions", name)

let private branchOf (folder: string) = git folder [ "branch"; "--show-current" ]
let private branchesOf (folder: string) = (git folder [ "for-each-ref"; "--format=%(refname) %(objectname)" ])
let private worktreesOf (folder: string) = (git folder [ "worktree"; "list"; "--porcelain" ])

/// What git knows of the workspace: branches and worktrees of the root and every repo.
let private gitFacts (ws: string) = [ for r in "" :: repos do branchesOf (at ws r); worktreesOf (at ws r) ]

module Add =
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``a copy has the layout of the workspace, a branch per repo, and every check passes in it`` (kind: string) =
        workspace (kindOf kind) (fun _ ws ->
            write (at ws "shop-api/.env.local") "TOKEN=very-private\n"
            write (at ws ".env") "TOKEN=very-private\n"
            write (at ws "apps/web/src/draft.txt") "draft\n"
            // what a used install has besides: files of this machine that nobody commits
            for f in [ ".claude/settings.local.json"; ".agents/.backup/1/a.json"; ".agents/tools.status.json"; ".agents/vendored.status.json"; ".agents/workspace.notice.json" ] do write (at ws f) "{}"
            let before = fingerprint (at ws "shop-api/src")
            let lines = add ws "s1"
            let copy = copyOf ws "s1"
            for r in "" :: repos do
                Assert.Equal("s1", branchOf (at copy r))
                Assert.Equal("main", branchOf (at ws r))
                Assert.Equal("", git (at copy r) [ "status"; "--porcelain" ])
                Assert.Equal(git (at ws r) [ "rev-parse"; "HEAD" ], git (at copy r) [ "rev-parse"; "HEAD" ])
            Assert.Empty(Repos.validate copy (Repos.read copy).Repos)
            Assert.Equal(before, fingerprint (at ws "shop-api/src"))
            // told: the uncommitted work and the names of the .env files, not what is in them
            let all = String.Join("\n", lines)
            for part in [ copyOf (PathSafety.realPath ws) "s1"; "apps/web (1 file(s))"; "shop-api/.env.local"; ".env"; "open a new chat"; "cd \"" ] do Assert.Contains(part, all)
            Assert.DoesNotContain("very-private", all)
            for f in [ ".env"; "shop-api/.env.local"; "apps/web/src/draft.txt" ] do Assert.False(File.Exists(at copy f), f)
            withSession copy (fun () ->
                dispatch copy
                write (at copy "shop-api/src/mine.txt") "mine\n"
                accepted (finish copy)))

    [<Fact>]
    let ``the branch and the commit can be named, and worktrees.dir says where copies go`` () =
        workspace Ignores (fun top ws ->
            write (Repos.manifestPath ws) ((manifestText table).Replace("\"host\":", "\"worktrees\":{\"dir\":\"../elsewhere/copies\"},\"host\":"))
            commitAll ws "copies elsewhere"
            for r in "" :: repos do git (at ws r) [ "tag"; "start" ] |> ignore
            write (at ws "shop-api/src/later.txt") "later\n"
            commitAll (at ws "shop-api") "later"
            match addWith (Some "topic/x") (Some "start") ws "s1" with
            | Error e -> failwith $"""{String.Join(" | ", e)}"""
            | Ok _ ->
                let copy = at top "elsewhere/copies/s1"
                Assert.Equal("topic/x", branchOf (at copy "shop-api"))
                Assert.False(File.Exists(at copy "shop-api/src/later.txt")))

    [<Fact>]
    let ``nothing is made when something is in the way, and every reason is given`` () =
        let refused (parts: string list) (prepare: string -> unit) (name: string) =
            workspace Ignores (fun top ws ->
                prepare ws
                // (the lock of the command lies in the per-user state)
                let entries () = Directory.GetFileSystemEntries top |> Array.filter (fun e -> Path.GetFileName e <> "state") |> Array.sort
                let before = gitFacts ws, entries ()
                let why = addFault ws name
                for p in parts do Assert.Contains(p, why)
                Assert.Equal<string list>(fst before, gitFacts ws)
                Assert.Equal<string array>(snd before, entries ()))
        refused [ "apps/web has a branch 's1' already"; "--branch" ] (fun ws -> git (at ws "apps/web") [ "branch"; "s1" ] |> ignore) "s1"
        refused [ "these files of reins are not"; "pipeline.manifest.json"; "commits them" ] (fun ws -> File.AppendAllText(Repos.manifestPath ws, "\n")) "s1"
        refused [ ".agents/packs/new.md" ] (fun ws -> write (at ws ".agents/packs/new.md") "x\n") "s1"
        refused [ "session 's1' already works in" ] (fun ws -> withSession ws ignore) "s1"
        refused [ "no session name" ] ignore "../x"
        refused [ "no session name" ] ignore "x."
        refused [ "shop-api has no commit yet" ] (fun ws -> git (at ws "shop-api") [ "update-ref"; "-d"; "HEAD" ] |> ignore) "s1"

    [<Fact>]
    let ``FR-029 a root without git and a submodule get no copy, and the answer says so`` () =
        workspace Ignores (fun _ ws ->
            TestHelpers.deleteTree (at ws ".git")
            Assert.Contains("no git repository of its own", addFault ws "s1"))
        workspace Gitlinks (fun top ws ->
            makeRepo (at top "lib")
            git ws [ "submodule"; "add"; "-q"; at top "lib"; "lib" ] |> ignore
            setTable ws """[{"id":"shop-api","path":"shop-api"},{"id":"lib","path":"lib"}]"""
            commitAll ws "a submodule"
            Assert.Contains("repo 'lib' is a submodule", addFault ws "s1")
            Assert.False(Directory.Exists(ws + ".sessions")))

    /// The second repo cannot be checked out: what was made is gone, what was there before is not.
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``when one repo fails, what this call made is taken back and nothing else`` (kind: string) =
        workspace (kindOf kind) (fun _ ws ->
            add ws "first" |> ignore
            write (at (copyOf ws "first") "docs/work.md") "work\n"
            // git asks a filter that fails, and that the repo requires
            let web = at ws "apps/web"
            write (at web ".gitattributes") "*.big filter=broken\n"
            write (at web "x.big") "x\n"
            commitAll web "a filter"
            git web [ "config"; "filter.broken.smudge"; "false" ] |> ignore
            git web [ "config"; "filter.broken.required"; "true" ] |> ignore
            if kind = "gitlinks" then commitAll ws "moved"
            let before = gitFacts ws
            let why = addFault ws "s1"
            Assert.Contains("git worktree add failed", why)
            Assert.DoesNotContain("could not be taken away", why)
            Assert.Equal<string list>(before, gitFacts ws)
            Assert.False(Directory.Exists(copyOf ws "s1"))
            Assert.True(File.Exists(at (copyOf ws "first") "docs/work.md"))
            // the other copy still works
            Assert.Equal("first", branchOf (at (copyOf ws "first") "apps/web")))

    /// Major 6 of the review: the root was deleted with the repo in it that the message called left, and its branch stayed.
    [<TestHelpers.NotOnWindowsTheory(TestHelpers.unixOnly)>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``what cannot be taken back stays with the folder around it, and the message says how to go on`` (kind: string) =
        if not (OperatingSystem.IsWindows()) then
            workspace (kindOf kind) (fun _ ws ->
                let web = at ws "apps/web"
                write (at web ".gitattributes") "*.big filter=broken\n"
                write (at web "x.big") "x\n"
                commitAll web "a filter"
                git web [ "config"; "filter.broken.smudge"; "false" ] |> ignore
                git web [ "config"; "filter.broken.required"; "true" ] |> ignore
                if kind = "gitlinks" then commitAll ws "moved"
                // a hook of the first repo writes a file there, so its worktree is not only git's any more
                let hook = at ws "shop-api/.git/hooks/post-checkout"
                write hook "#!/bin/sh\necho made > from-the-hook.txt\n"
                makeExecutable hook
                let why = addFault ws "s1"
                let copy = copyOf ws "s1"
                Assert.Contains("could not be taken away", why)
                Assert.Equal("made\n", File.ReadAllText(at copy "shop-api/from-the-hook.txt"))
                Assert.Equal("s1", branchOf copy)
                Assert.Equal("s1", branchOf (at copy "shop-api"))
                Assert.DoesNotContain("refs/heads/s1", branchesOf web)
                // what to do by hand, for both ways
                for part in [ "reins worktree add s1"; "worktree remove"; "branch -d s1"; PathSafety.realPath copy ] do Assert.Contains(part, why)
                // giving it up works too: only the file of the hook is in the way, not the repo that is not there
                let inTheWay = removeFault ws "s1"
                Assert.Contains("shop-api/from-the-hook.txt", inTheWay)
                Assert.DoesNotContain("the workspace folder has uncommitted work", inTheWay)
                git web [ "config"; "filter.broken.smudge"; "cat" ] |> ignore
                add copy "s1" |> ignore
                Assert.Equal("s1", branchOf (at copy "apps/web"))
                Assert.Equal(None, (Assert.Single(Worktree.copiesOf ws)).Problem))

    /// Minor: a kill in the middle left a folder that nothing named.
    [<Theory>]
    [<InlineData("made ")>]
    [<InlineData("made shop-api")>]
    let ``a copy an ended add left half made is named with the command that repairs it`` (phase: string) =
        workspace Ignores (fun _ ws ->
            let o: Worktree.AddOptions = { Root = ws; Session = "s1"; Branch = Some "topic/x"; From = None }
            Assert.Throws<Killed>(fun () -> Worktree.addWatched (fun p -> if p = phase then raise Killed) o DateTime.UtcNow |> ignore) |> ignore
            let copy = copyOf ws "s1"
            let command = $"cd \"{PathSafety.realPath copy}\" && reins worktree add s1 --branch topic/x"
            Assert.Contains(command, (Assert.Single(Worktree.copiesOf ws)).Problem.Value)
            Assert.Contains(command, addFault ws "s1")
            match addWith (Some "topic/x") None copy "s1" with
            | Error e -> failwith $"""{String.Join(" | ", e)}"""
            | Ok _ -> ()
            for r in "" :: repos do Assert.Equal("topic/x", branchOf (at copy r))
            Assert.Equal(None, (Assert.Single(Worktree.copiesOf ws)).Problem)
            remove ws "s1" |> ignore)

    /// The same without the note of this version: a worktree of the root alone, by an older tool or by hand.
    [<Fact>]
    let ``a worktree of the root without the repos is named with the command that adds them`` () =
        workspace Ignores (fun _ ws ->
            let ws = PathSafety.realPath ws
            write (at ws "_code_agent/s1/state.json") """{"session":"s1"}"""
            let folder = Path.Combine(ws + ".sessions", "s1")
            git ws [ "worktree"; "add"; "-q"; "-b"; "s1"; folder ] |> ignore
            let command = $"cd \"{folder}\" && reins worktree add s1"
            Assert.Contains(command, addFault ws "s1")
            use out = new StringWriter()
            Assert.Equal(0, Worktree.runCli ws out TextWriter.Null [ "list" ])
            Assert.Contains("s1: " + folder, out.ToString())
            Assert.Contains(command, out.ToString())
            Assert.Contains("shop-api", out.ToString())
            // it can be completed, and it can be given up
            add folder "s1" |> ignore
            use whole = new StringWriter()
            Worktree.runCli ws whole TextWriter.Null [ "list" ] |> ignore
            Assert.DoesNotContain(command, whole.ToString())
            remove ws "s1" |> ignore
            Assert.True(File.Exists(at ws "_code_agent/s1/state.json"))
            git ws [ "worktree"; "add"; "-q"; "-b"; "s2"; Path.Combine(ws + ".sessions", "s2") ] |> ignore
            remove ws "s2" |> ignore
            Assert.Empty(Worktree.copiesOf ws))

    /// Major 7 of the review: the human was asked to commit files that are ignored on purpose.
    [<Fact>]
    let ``ignored files that reins did not write are no reason to refuse`` () =
        workspace Ignores (fun _ ws ->
            write (at ws ".gitignore") (File.ReadAllText(at ws ".gitignore") + "*.local.md\n.claude/worktrees/\n")
            commitAll ws "ignore"
            write (at ws ".agents/notes.local.md") "mine\n"
            let lines = String.Join("\n", add ws "s1")
            Assert.Contains("INFO", lines)
            Assert.Contains(".agents/notes.local.md", lines)
            Assert.False(File.Exists(at (copyOf ws "s1") ".agents/notes.local.md")))

    /// Second review, major 5: an extension of the human, the settings of one, a host reins does not serve here, and files
    /// that may hold a key are never to be committed.
    [<Fact>]
    let ``no file that may hold a key, and none of a package or host that is not of reins, is asked to be committed`` () =
        workspace Ignores (fun _ ws ->
            setTable ws table
            let manifest = JsonNode.Parse(File.ReadAllText(at ws "pipeline.manifest.json")).AsObject()
            manifest["hosts"] <- JsonArray(JsonValue.Create "claude")
            write (at ws "pipeline.manifest.json") (manifest.ToJsonString())
            // the package of this fixture is the workspace itself
            write (at ws "speckit-tools/packages.yml") "packages:\n  - id: design-context\n    kind: extension\n    source: local\n    path: extensions/design-context\n"
            write (at ws ".gitignore") ((File.ReadAllText(at ws ".gitignore")).Replace(".specify/\n", "") + "/.specify/extensions/\n/.claude/settings.json\n/.claude/mcp.json\n")
            commitAll ws "ignore"
            let remarks =
                [ ".specify/extensions/foo/extension.yml"; ".specify/extensions/foo/local-config.yml"; ".specify/extensions/design-context/design-context-local-config.yml"
                  ".claude/settings.json"; ".claude/mcp.json" ]
            for f in remarks do write (at ws f) """{"env":{"X_TOKEN":"x"}}"""
            // not ignored: of a host that is not served here, and one that may hold a key
            for f in [ ".cursor/mcp.json"; ".cursor/rules/mine.mdc"; ".claude/skills/x/mcp.json" ] do write (at ws f) "{}"
            let lines = String.Join("\n", add ws "s1")
            for f in ".claude/skills/x/mcp.json" :: remarks do Assert.Contains(f, lines)
            Assert.DoesNotContain(".cursor", lines)
            Worktree.remove { Workspace = ws; Session = "s1"; DropIgnored = false; FolderGone = false } DateTime.UtcNow |> ignore
            for r in "" :: repos do git (at ws r) [ "branch"; "-D"; "s1" ] |> ignore
            // what the package installs is needed, and so are the settings without a key
            write (at ws ".specify/extensions/design-context/extension.yml") "x"
            write (at ws ".claude/settings.json") """{"hooks":{}}"""
            let why = addFault ws "s1"
            for f in [ ".specify/extensions/design-context/extension.yml"; ".claude/settings.json" ] do Assert.Contains(f, why)
            for f in [ "local-config"; "mcp.json"; "/foo/" ] do Assert.DoesNotContain(f, why))

    [<Fact>]
    let ``ignored files that reins wrote are, and so is one nothing is known about`` () =
        let refused (file: string) (prepare: string -> unit) =
            workspace Ignores (fun _ ws ->
                prepare ws
                let name = Path.GetFileName file
                write (at ws ".gitignore") (File.ReadAllText(at ws ".gitignore").Replace(".specify/\n", ".specify/feature.json\n") + name + "\n")
                commitAll ws "ignore"
                write (at ws file) "x\n"
                Assert.Contains(file, addFault ws "s1"))
        let lock (ws: string) =
            write (at ws ".agents/placement.lock.json")
                """{"version":1,"entries":[{"agent":"","kind":"script","name":"tool","layer":"catalog","source":"core/x","files":{"run.ps1":"00"}}]}"""
        refused ".agents/scripts/tool/run.ps1" lock
        refused ".specify/templates/plan.md" (fun ws -> write (at ws ".specify/integrations/speckit.manifest.json") """{"integration":"speckit","files":{".specify/templates/plan.md":"00"}}""")
        // no record, or one that cannot be read: nobody knows that it is the human's
        refused ".agents/scripts/tool/other.ps1" ignore
        refused ".agents/agents/mine.md" (fun ws -> write (at ws ".agents/placement.lock.json") "{ not json")

    [<Fact>]
    let ``an existing folder is never touched`` () =
        workspace Ignores (fun _ ws ->
            write (at (copyOf ws "s1") "mine.txt") "mine\n"
            Assert.Contains("is there already", addFault ws "s1")
            Assert.Equal("mine\n", File.ReadAllText(at (copyOf ws "s1") "mine.txt")))

    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``FR-024 in a linked worktree of the root the missing repos are added`` (kind: string) =
        workspace (kindOf kind) (fun top ws ->
            let copy = at top "by the host"
            git ws [ "worktree"; "add"; "-q"; "-b"; "host/one"; copy ] |> ignore
            git (at ws "shop-api") [ "worktree"; "add"; "-q"; "-b"; "mine"; at copy "shop-api" ] |> ignore
            add copy "s1" |> ignore
            Assert.Equal<string list>([ "host/one"; "mine"; "s1" ], [ for r in "" :: repos -> branchOf (at copy r) ])
            Assert.Empty(Repos.validate copy (Repos.read copy).Repos)
            Assert.Contains("has every listed repo", String.Join(" ", add copy "s1"))
            Assert.Contains("copy of session 's1'", addFault copy "s2"))

    /// Third review, major 1: `add` in a folder with an open run changed whose allowlist counts, and that ended the run.
    [<Fact>]
    let ``in a worktree of the host add refuses while a run is open, and changes nothing`` () =
        workspace Ignores (fun top ws ->
            let copy = at top "by the host"
            git ws [ "worktree"; "add"; "-q"; "-b"; "host/one"; copy ] |> ignore
            HubDataTests.writeLock copy (HubDataTests.lock copy "s1" [])
            let state = Registry.userRunsDirectory ()
            let files () = Directory.GetFiles(state, "copy.json", SearchOption.AllDirectories)
            let before = fingerprint copy
            let why = addFault copy "s1"
            for part in [ "session 's1'"; "reins step close s1"; "reins worktree add s1"; "reins step next s1 --spec" ] do Assert.Contains(part, why)
            Assert.Equal(before, fingerprint copy)
            Assert.Empty(files ())
            // once it is over the same command works
            RunGuard.markEnded copy "s1" "r1" RunGuard.endedReleased DateTime.UtcNow |> ignore
            add copy "s1" |> ignore
            Assert.Single(files ()) |> ignore)

    /// A repo that came into the table later. The allowlist is the one the run started with, so the run goes on, and the
    /// `.git` file `add` makes is no change of an agent.
    [<Fact>]
    let ``in a copy of reins a missing repo is added while a run is open, and refuses no card`` () =
        workspace Ignores (fun _ ws ->
            setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
            commitAll ws "one repo"
            add ws "s1" |> ignore
            let copy = copyOf ws "s1"
            HubDataTests.writeLock copy (HubDataTests.lock copy "s1" [])
            let owner = RunGuard.allowlistOwner copy
            PathSafety.withRoot copy (fun () ->
                Protected.install ()
                PathSafety.writeAllText (Repos.manifestPath copy) (manifestText table)
                Assert.Equal(Ok(), Protected.writeBaseline copy "s1" (Protected.take copy "s1" DateTime.UtcNow))
                add copy "s1" |> ignore
                Assert.True(File.Exists(at copy "apps/web/.git"))
                Assert.Equal(owner, RunGuard.allowlistOwner copy)
                match Protected.betweenStepsNow copy "s1" DateTime.UtcNow with
                | Some(changes, _) -> Assert.Empty changes
                | None -> failwith "no baseline"
                // a .git file somebody else writes there is reported as before
                write (at copy "apps/web/.git") "gitdir: /elsewhere\n"
                Assert.NotEmpty(fst (Protected.betweenStepsNow copy "s1" DateTime.UtcNow).Value)))

    /// SC-007: the coordinator makes the session folder before the first card, and that card is refused.
    [<Fact>]
    let ``the folder of a session without a run goes along`` () =
        workspace Ignores (fun _ ws ->
            write (at ws "_code_agent/s2/state.json") """{"session":"s2","status":"in_progress","lane_status":"confirmed","flow":"full"}"""
            write (at ws "_code_agent/s2/artifacts/brief.md") "brief\n"
            Assert.Contains(add ws "s2", fun l -> l.Contains "moved into it")
            Assert.False(Directory.Exists(at ws "_code_agent/s2"))
            Assert.Equal("brief\n", File.ReadAllText(at (copyOf ws "s2") "_code_agent/s2/artifacts/brief.md"))
            Assert.Equal(None, Steps.folderRefusal (copyOf ws "s2") "s2"))

    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``a workspace reached through a link gets one set of copies`` () =
        if not (OperatingSystem.IsWindows()) then
            workspace Ignores (fun top ws ->
                let link = at top "link"
                Directory.CreateSymbolicLink(link, ws) |> ignore
                add link "s1" |> ignore
                Assert.True(Directory.Exists(copyOf ws "s1"))
                Assert.Single(Worktree.copiesOf link) |> ignore
                remove link "s1" |> ignore
                Assert.False(Directory.Exists(ws + ".sessions")))

    /// Found with the real commands: `docs/sdlc` is an empty folder of the install, and the verify step of every lane asks
    /// for it.
    [<Fact>]
    let ``empty folders of the install are in the copy, which git does not hold`` () =
        workspace Ignores (fun _ ws ->
            for d in [ "docs/sdlc/adr"; ".agents/archive"; "_code_agent"; ".specify/workflows/runs/old"; "docs/elsewhere" ] do Directory.CreateDirectory(at ws d) |> ignore
            add ws "s1" |> ignore
            let copy = copyOf ws "s1"
            for d in [ "docs/sdlc/adr"; ".agents/archive"; "_code_agent" ] do Assert.True(Directory.Exists(at copy d), d)
            for d in [ ".specify/workflows/runs/old"; "docs/elsewhere" ] do Assert.False(Directory.Exists(at copy d), d)
            Assert.Equal("", git copy [ "status"; "--porcelain" ]))


module Remove =
    /// Ends the run of the harness session as the engine and the tool leave it.
    let private endRun (folder: string) = RunGuard.markEnded folder session "r1" RunGuard.endedCompleted DateTime.UtcNow |> ignore

    /// A copy whose session did one card and is over.
    let private withCopy (kind: Root) (f: string -> string -> unit) =
        workspace kind (fun _ ws ->
            add ws session |> ignore
            let copy = copyOf ws session
            withSession copy (fun () ->
                dispatch copy
                write (at copy "shop-api/src/mine.txt") "mine\n"
                accepted (finish copy))
            endRun copy
            f ws copy)

    let private commitWork (copy: string) =
        git (at copy "shop-api") [ "add"; "-A" ] |> ignore
        git (at copy "shop-api") [ "commit"; "-q"; "-m"; "mine" ] |> ignore

    [<Fact>]
    let ``a gate that was still open in the copy leaves a record, once`` () =
        withCopy Gitlinks (fun ws copy ->
            commitWork copy
            let lock = match RunGuard.read copy session "r1" with Ok(Some l) -> l | other -> failwith $"{other}"
            let gate: RunGuard.OpenGate = { Gate = "review-final"; Options = [ "approve"; "reject" ]; IssuedAt = "2026-12-22T09:00:00Z"; Chat = None }
            Assert.Equal(Ok(), RunGuard.write copy { lock with OpenGates = [ gate ] })
            remove ws session |> ignore
            let d = GateRecords.readAll ws |> fst |> List.exactlyOne
            Assert.Equal<string list>([ "gate_abandoned"; "review-final"; "closed_unanswered" ], [ d.Record; d.Gate; d.Answer ])
            Steps.closeSession ws session DateTime.UtcNow |> ignore
            Assert.Single(GateRecords.readAll ws |> fst) |> ignore)

    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``the session goes back whole, the worktrees go, the branches stay`` (kind: string) =
        withCopy (kindOf kind) (fun ws copy ->
            commitWork copy
            let head = git (at copy "shop-api") [ "rev-parse"; "HEAD" ]
            let files = Directory.GetFiles(at copy "_code_agent/s1", "*", SearchOption.AllDirectories) |> Array.map (fun f -> Path.GetRelativePath(copy, f)) |> Array.filter (fun f -> not (f.EndsWith ".lock"))
            let before = files |> Array.map (fun f -> f, File.ReadAllText(at copy f))
            // the workspace in between: work of its own, which must stay
            write (at ws "shop-api/src/theirs.txt") "theirs\n"
            let lines = String.Join("\n", remove ws session)
            Assert.Contains("_code_agent/s1", lines)
            Assert.Contains("shop-api: s1", lines)
            Assert.False(Directory.Exists copy)
            Assert.False(Directory.Exists(ws + ".sessions"))
            for (f, text) in before do Assert.Equal(text, File.ReadAllText(at ws f))
            Assert.True(File.Exists(at ws ".specify/workflows/runs/r1/state.json"))
            Assert.Equal(head, git (at ws "shop-api") [ "rev-parse"; "refs/heads/s1" ])
            for r in "" :: repos do
                Assert.DoesNotContain(session, worktreesOf (at ws r))
                Assert.Contains("refs/heads/s1", branchesOf (at ws r))
            Assert.Equal("theirs\n", File.ReadAllText(at ws "shop-api/src/theirs.txt"))
            // its run lock is there, and ended: it turns no guard on and holds no folder
            Assert.True((match RunGuard.read ws session "r1" with Ok(Some l) -> l.ProjectRoot = RunGuard.canonicalRoot ws | _ -> false))
            Assert.Empty(RunGuard.openLocks ws)
            Assert.False(Directory.Exists(Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId copy)))
            Assert.Empty(Worktree.copiesOf ws))

    /// Each one alone stops it, with nothing gone.
    [<Fact>]
    let ``it is refused while something would be lost`` () =
        let refusedFor (parts: string list) (prepare: string -> string -> unit) =
            withCopy Ignores (fun ws copy ->
                commitWork copy
                prepare ws copy
                let before = gitFacts ws
                let why = removeFault ws session
                for p in parts do Assert.Contains(p, why)
                Assert.Equal<string list>(before, gitFacts ws)
                Assert.True(File.Exists(at copy "_code_agent/s1/state.json")))
        refusedFor [ "apps/web has uncommitted work (apps/web/src/a.txt)" ] (fun _ copy -> write (at copy "apps/web/src/a.txt") "changed\n")
        refusedFor [ "the workspace folder has uncommitted work (docs/new.md)" ] (fun _ copy -> write (at copy "docs/new.md") "new\n")
        refusedFor [ "is not over"; "reins step close s1" ] (fun _ copy -> File.Delete((RunGuard.endedPath copy session).Value))
        refusedFor [ "shop-api/.env"; "--drop-ignored" ] (fun ws copy ->
            for f in [ ws; copy ] do write (at f "shop-api/.gitignore") ".env\n"
            git (at copy "shop-api") [ "add"; "-A" ] |> ignore
            git (at copy "shop-api") [ "commit"; "-q"; "-m"; "ignore" ] |> ignore
            write (at copy "shop-api/.env") "TOKEN=only-here\n")
        refusedFor [ "locked (on a stick)"; "worktree unlock" ] (fun ws copy -> git (at ws "apps/web") [ "worktree"; "lock"; "--reason"; "on a stick"; at copy "apps/web" ] |> ignore)
        refusedFor [ "is on no branch and has 1 commit(s)" ] (fun _ copy ->
            git (at copy "apps/web") [ "checkout"; "-q"; "--detach" ] |> ignore
            git (at copy "apps/web") [ "commit"; "-q"; "--allow-empty"; "-m"; "lost" ] |> ignore)

    [<Fact>]
    let ``a worktree made inside the copy is work too`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            git (at copy "shop-api") [ "worktree"; "add"; "-q"; "-b"; "inner"; at copy ".claude/worktrees/inner" ] |> ignore
            write (at copy ".claude/worktrees/inner/src/x.txt") "work\n"
            Assert.Contains(".claude/worktrees/inner", removeFault ws session))

    [<Fact>]
    let ``ignored files that a command makes again, or that the workspace has too, are no loss`` () =
        withCopy Ignores (fun ws copy ->
            for f in [ ws; copy ] do write (at f "shop-api/.gitignore") ".env\nnode_modules/\nbin/\n"
            commitWork copy
            for f in [ ws; copy ] do write (at f "shop-api/.env") "TOKEN=same\n"
            write (at copy "shop-api/node_modules/x/index.js") "x\n"
            write (at copy "shop-api/bin/x.dll") "x\n"
            remove ws session |> ignore
            Assert.False(Directory.Exists copy))

    [<Fact>]
    let ``with --drop-ignored the human lets the named files go`` () =
        withCopy Ignores (fun ws copy ->
            write (at copy "shop-api/.gitignore") ".env\n"
            commitWork copy
            write (at copy "shop-api/.env") "TOKEN=only-here\n"
            match removeWith true ws session with
            | Ok lines -> Assert.Contains("shop-api/.env", String.Join("\n", lines))
            | Error e -> failwith $"""{String.Join(" | ", e)}""")

    [<Fact>]
    let ``a session folder of that name in the workspace is not overwritten`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            write (at ws "_code_agent/s1/state.json") """{"session":"s1","other":true}"""
            Assert.Contains("already, and it is not this one", removeFault ws session)
            Assert.Contains("other", File.ReadAllText(at ws "_code_agent/s1/state.json"))
            Assert.True(File.Exists(at copy "_code_agent/s1/runs/fan__impl__1/run.json")))

    /// Cut short after the sessions were moved, and again in the middle of deleting.
    [<Fact>]
    let ``a remove that was cut short goes on where it stopped`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            // moved, nothing deleted: the folder of the session is there twice, and equal
            PathSafety.withRoot ws (fun () -> PathSafety.copyTree (at copy "_code_agent/s1") (at ws "_code_agent/s1"))
            write (at ws "_code_agent/.incoming-s1/half.json") "{"
            remove ws session |> ignore
            Assert.False(Directory.Exists copy)
            Assert.True(File.Exists(at ws "_code_agent/s1/runs/fan__impl__1/run.json")))
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let real = PathSafety.realPath copy
            let note = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId copy, "copy.json")
            let o = (Settings.tryParseObject note).Value
            // the deletion had begun, and s1 was moved (what was in it is not known here)
            o["removing"] <- JsonNode.Parse """{"sessions":{"s1":{}},"runs":{},"deleting":true}"""
            Assert.Equal(Ok(), Registry.writeUserState note (o.ToJsonString()))
            PathSafety.withRoot ws (fun () -> PathSafety.copyTree (at copy "_code_agent/s1") (at ws "_code_agent/s1"))
            TestHelpers.deleteTree (at copy "_code_agent/s1/runs")
            // `reins usage` counted the moved session again
            write (at ws "_code_agent/s1/usage.json") "{}"
            TestHelpers.deleteTree (at real "docs")
            File.Delete(at copy "apps/web/src/a.txt")
            File.Delete(Repos.manifestPath copy)
            remove ws session |> ignore
            Assert.False(Directory.Exists copy)
            Assert.True(File.Exists(at ws "_code_agent/s1/runs/fan__impl__1/run.json")))

    [<Fact>]
    let ``a remove that was cut short after the last folder ends well, and one repo folder may be gone`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            // the human deleted one repo of the copy
            TestHelpers.deleteTree (at copy "apps/web")
            match removeGone ws session with
            | Ok _ -> Assert.DoesNotContain(session, worktreesOf (at ws "apps/web"))
            | Error e -> failwith $"""{String.Join(" | ", e)}""")
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let note = Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId copy, "copy.json")
            let o = (Settings.tryParseObject note).Value
            // the deletion had begun, and s1 was moved (what was in it is not known here)
            o["removing"] <- JsonNode.Parse """{"sessions":{"s1":{}},"runs":{},"deleting":true}"""
            Assert.Equal(Ok(), Registry.writeUserState note (o.ToJsonString()))
            PathSafety.withRoot ws (fun () -> PathSafety.copyTree (at copy "_code_agent/s1") (at ws "_code_agent/s1"))
            for e in Directory.GetFileSystemEntries copy do if Directory.Exists e then TestHelpers.deleteTree e else File.Delete e
            let said = String.Join("\n", remove ws session)
            Assert.Contains("an earlier call had moved s1", said)
            for r in "" :: repos do Assert.DoesNotContain(session, worktreesOf (at ws r)))

    /// The commits of such a clone are nowhere else, and git status of the root may call it clean.
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``a repository of its own in the copy is never deleted, not with --drop-ignored either`` (kind: string) =
        withCopy (kindOf kind) (fun ws copy ->
            commitWork copy
            git (at ws "apps/web") [ "worktree"; "remove"; at copy "apps/web" ] |> ignore
            git ws [ "clone"; "-q"; at ws "apps/web"; at copy "apps/web" ] |> ignore
            for drop in [ false; true ] do
                match removeWith drop ws session with
                | Error e -> Assert.Contains(e, fun l -> l.Contains "is not a worktree of the repo at")
                | Ok _ -> failwith "removed")
        withCopy (kindOf kind) (fun ws copy ->
            commitWork copy
            write (at copy ".gitignore") (File.ReadAllText(at copy ".gitignore") + "/extra/\n")
            commitAll copy "ignore extra"
            makeRepo (at copy "extra")
            match removeWith true ws session with
            | Error e -> Assert.Contains(e, fun l -> l.Contains "holds a repository of its own (extra/)")
            | Ok _ -> failwith "removed")

    /// Another session has a card out in the workspace meanwhile.
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    let ``add and remove of a copy refuse no card that is out in the workspace`` (kind: string) =
        workspace (kindOf kind) (fun _ ws ->
            withSession ws (fun () ->
                dispatch ws
                add ws "s9" |> ignore
                let copy = copyOf ws "s9"
                write (at copy "_code_agent/s9/state.json") """{"session":"s9","status":"in_progress"}"""
                write (at copy ".specify/workflows/runs/r9/state.json") """{"run_id":"r9","workflow_id":"wf","status":"completed"}"""
                write (at copy "shop-api/src/nine.txt") "nine\n"
                commitAll (at copy "shop-api") "nine"
                remove ws "s9" |> ignore
                Assert.True(File.Exists(at ws "_code_agent/s9/state.json") && File.Exists(at ws ".specify/workflows/runs/r9/state.json"))
                write (at ws "shop-api/src/mine.txt") "mine\n"
                accepted (finish ws)))

    [<Fact>]
    let ``a copy whose folder is gone is listed and forgotten, a locked one is not`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            git ws [ "worktree"; "lock"; copy ] |> ignore
            TestHelpers.deleteTree copy
            Assert.True((Worktree.copiesOf ws |> List.exactlyOne).Problem.IsSome)
            Assert.Contains("a disk that is not there now", removeFault ws session)
            git ws [ "worktree"; "unlock"; copy ] |> ignore
            match removeGone ws session with
            | Ok lines -> Assert.Contains("was gone already", String.Join("\n", lines))
            | Error e -> failwith $"""{String.Join(" | ", e)}"""
            for r in "" :: repos do
                Assert.DoesNotContain(session, worktreesOf (at ws r))
                Assert.Contains("refs/heads/s1", branchesOf (at ws r)))

    [<Fact>]
    let ``list shows session, branches, uncommitted files, commits of no other branch and state`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            write (at copy "apps/web/src/a.txt") "changed\n"
            let show (folder: string) =
                use out = new StringWriter()
                Assert.Equal(0, Worktree.runCli folder out TextWriter.Null [ "list" ])
                out.ToString()
            // the same from the workspace and from the copy
            Assert.Equal(show ws, show copy)
            for part in [ $"s1: {PathSafety.realPath copy}"; "no open run"; "shop-api: branch s1, 0 uncommitted file(s), 1 commit(s) in no other branch"; "apps/web: branch s1, 1 uncommitted file(s), 0 commit(s) in no other branch" ] do
                Assert.Contains(part, show ws)
            use json = new StringWriter()
            Assert.Equal(0, Worktree.runCli ws json TextWriter.Null [ "list"; "--json" ])
            let copies = ((JsonNode.Parse(json.ToString()))["copies"]).AsArray()
            Assert.Equal("s1", (copies[0]["session"]).GetValue<string>()))

    [<Fact>]
    let ``remove is run in the workspace, not in the copy`` () =
        withCopy Ignores (fun ws copy ->
            Assert.Contains("run it in the workspace", removeFault copy session)
            Assert.True(Directory.Exists copy)
            Assert.Contains("there is no copy for session 'nobody'", removeFault ws "nobody"))

    /// FR-027: what the session cost is counted from the logs of its chat, and those may be gone later.
    [<Fact>]
    let ``the usage numbers are the same before and after, also when the logs are gone`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let logs = Path.Combine(Path.GetDirectoryName ws, "logs")
            let chat = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa"
            UsageLogs.withRoots { Claude = logs; Copilot = Path.Combine(logs, "none") } (fun () ->
                let run = match Runs.readRun (Runs.sessionDir copy session) "fan__impl__1" with Ok r -> r | Error e -> failwith e
                let sent = DateTime.UtcNow.AddMinutes -5.0
                Attempts.add sent (Some { Host = Attempts.claude; Id = chat }) { run with Attempt = 1 } "claude" "developer" (Some "aaaaaaaaa2") None run.Extra
                Runs.writeRun (Runs.sessionDir copy session) run
                let at (m: float) = (sent.AddMinutes m).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", Globalization.CultureInfo.InvariantCulture)
                let prompt = $"""{{"type":"user","timestamp":"{at 0.1}","message":{{"role":"user","content":"Read the brief. {Attempts.markText "aaaaaaaaa2"}"}}}}"""
                let call = $"""{{"type":"assistant","timestamp":"{at 1.0}","message":{{"id":"msg_1","model":"claude-opus-5-5","role":"assistant","content":[{{"type":"text","text":"done"}}],"usage":{{"input_tokens":10,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":1234}}}}}}"""
                write (Path.Combine(logs, "-x", chat, "subagents", "agent-a1.jsonl")) (prompt + "\n" + call + "\n")
                write (Path.Combine(logs, "-x", chat, "subagents", "agent-a1.meta.json")) """{"agentType":"developer"}"""
                // the main chat works from the start of the session on, which only the per-user state knows for sure
                write (Path.Combine(logs, "-x", chat + ".jsonl")) (prompt + "\n" + call.Replace("msg_1", "msg_main").Replace("1234", "20000").Replace(at 1.0, at -0.5) + "\n")
                let opened = """{"version":1,"opened":"OPENED","logs":[]}""".Replace("OPENED", at -1.0)
                Assert.True(Result.isOk (Registry.writeUserState (Usage.statePath copy session).Value opened))
                let counted (folder: string) =
                    match Usage.collect folder session DateTime.UtcNow with
                    | Ok(Usage.Written d) -> d
                    | other -> failwith $"collect: {other}"
                let output (d: Usage.Document) = (Usage.sumOf (Usage.allAmounts d)).Output
                let before = counted copy
                Assert.Equal(21234L, output before)
                remove ws session |> ignore
                // still counted from the logs, not only kept from the file
                let after = counted ws
                Assert.Equal(21234L, output after)
                Assert.Equal<string list>(before.Problems, after.Problems)
                // the session is counted once: the hub and `usage` of the workspace find it in one place
                let ws = PathSafety.realPath ws
                let shown = HubDataTests.items (HubDataTests.workspace (HubDataTests.build [ ws ]) ws) "sessions" |> List.filter (fun s -> HubDataTests.str s "session" = session)
                Assert.Single shown |> ignore
                Assert.Equal(21234L, output (counted ws))
                TestHelpers.deleteTree logs
                let later = counted ws
                Assert.Equal(21234L, output later)
                Assert.DoesNotContain(later.Problems, fun p -> p.Contains "earlier collection are kept")))


    // -----------------------------------------------------------------------
    // Work that arrives while it runs, and a run that was cut short
    // -----------------------------------------------------------------------

    let private refusal (result: Result<string list, string list>) : string =
        match result with
        | Ok lines -> failwith $"""worktree remove was not refused: {String.Join(" | ", lines)}"""
        | Error e -> String.Join(" | ", e)

    let private done' (result: Result<string list, string list>) =
        match result with
        | Ok lines -> String.Join("\n", lines)
        | Error e -> failwith $"""worktree remove was refused: {String.Join(" | ", e)}"""

    let private once (phase: string) (act: unit -> unit) =
        let mutable over = false
        fun (p: string) -> if p = phase && not over then (over <- true; act ())

    /// Ends the call at `phase` as a kill does: nothing after it runs.
    let private cutShort (phase: string) (ws: string) =
        Assert.Throws<Killed>(fun () -> removeWatched false false (fun p -> if p = phase then raise Killed) ws session |> ignore) |> ignore

    let private asideOf (ws: string) = Path.Combine(ws + ".sessions", ".s1.being-removed")

    /// An ignored file of a repo, with the rule committed in the copy.
    let private ignoreEnv (copy: string) =
        write (at copy "shop-api/.gitignore") ".env\n"
        commitWork copy

    /// Blocker 1 of the review: the checks were made once, before the numbers were counted and the sessions copied.
    [<Theory>]
    [<InlineData("moved", "new file")>]
    [<InlineData("moved", "changed file of a repo")>]
    [<InlineData("moved", "commit on no branch")>]
    [<InlineData("moved", "file of the session")>]
    [<InlineData("moved", "new session")>]
    [<InlineData("moved", "engine run")>]
    [<InlineData("moved", "run lock")>]
    [<InlineData("moved", "ignored file")>]
    [<InlineData("renamed", "new file")>]
    [<InlineData("renamed", "file of the session")>]
    [<InlineData("renamed", "ignored file")>]
    let ``work that arrives while it runs is not deleted`` (phase: string) (what: string) =
        withCopy Ignores (fun ws copy ->
            ignoreEnv copy
            let named, path, act =
                match what with
                | "new file" -> "docs/late.md", "docs/late.md", (fun f -> write (at f "docs/late.md") "late\n")
                | "changed file of a repo" -> "apps/web/src/a.txt", "apps/web/src/a.txt", (fun f -> write (at f "apps/web/src/a.txt") "late\n")
                | "commit on no branch" ->
                    "on no branch", "apps/web/src/a.txt",
                    (fun f ->
                        git (at f "apps/web") [ "checkout"; "-q"; "--detach" ] |> ignore
                        git (at f "apps/web") [ "commit"; "-q"; "--allow-empty"; "-m"; "late" ] |> ignore)
                | "file of the session" -> "late.md", "_code_agent/s1/artifacts/late.md", (fun f -> write (at f "_code_agent/s1/artifacts/late.md") "late\n")
                | "new session" -> "s5", "_code_agent/s5/state.json", (fun f -> write (at f "_code_agent/s5/state.json") "{}")
                | "engine run" -> "r1", ".specify/workflows/runs/r1/inputs.json", (fun f -> write (at f ".specify/workflows/runs/r1/inputs.json") """{"late":1}""")
                | "run lock" -> "is not over", "_code_agent/s1/state.json", (fun _ -> File.Delete((RunGuard.endedPath copy session).Value))
                | _ -> "shop-api/.env", "shop-api/.env", (fun f -> write (at f "shop-api/.env") "TOKEN=late\n")
            let act () = act (if phase = "moved" then copy else asideOf ws)
            let why = refusal (removeWatched false false (once phase act) ws session)
            Assert.Contains(named, why)
            Assert.True(File.Exists(at copy path), path)
            // as before the call: the copy at its place and whole, the sessions in it alone, nothing of the kind in the state
            Assert.Equal("s1", branchOf copy)
            Assert.Equal("s1", branchOf (at copy "shop-api"))
            Assert.False(Directory.Exists(at ws "_code_agent/s1"))
            // only what was changed after it was copied is in both, and the answer says so
            Assert.Equal((what = "engine run"), Directory.Exists(at ws ".specify/workflows/runs/r1"))
            Assert.Equal((what = "engine run"), why.Contains "stays in both")
            Assert.Equal(None, (Worktree.copiesOf ws |> List.exactlyOne).Problem)
            // and once the late work is safe, the next call ends it
            match what with
            | "commit on no branch" -> git (at copy "apps/web") [ "switch"; "-q"; "-c"; "late" ] |> ignore
            | "run lock" -> endRun copy
            | "new file" | "ignored file" -> File.Delete(at copy path)
            | "changed file of a repo" -> git (at copy "apps/web") [ "checkout"; "-q"; "--"; "." ] |> ignore
            | "engine run" -> File.Copy(at copy path, at ws path, true)
            | _ -> ()
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions"))
            if what = "file of the session" then Assert.Equal("late\n", File.ReadAllText(at ws path)))

    /// The human saw the names and said yes to those files, not to what is written later.
    [<Fact>]
    let ``--drop-ignored holds for the files as they were at the start`` () =
        withCopy Ignores (fun ws copy ->
            ignoreEnv copy
            write (at copy "shop-api/.env") "TOKEN=seen\n"
            let why = refusal (removeWatched true false (once "moved" (fun () -> write (at copy "shop-api/.env") "TOKEN=another one\n")) ws session)
            Assert.Contains("shop-api/.env", why)
            Assert.Equal("TOKEN=another one\n", File.ReadAllText(at copy "shop-api/.env"))
            done' (removeWith true ws session) |> ignore)

    /// A program with an absolute path makes the folder again: neither of the two is deleted, and both are named.
    [<Fact>]
    let ``a folder that somebody makes again at the old place is not touched`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let why = refusal (removeWatched false false (once "renamed" (fun () -> write (at copy "docs/late.md") "late\n")) ws session)
            Assert.Contains(PathSafety.realPath copy, why)
            Assert.Contains(".s1.being-removed", why)
            Assert.Equal("late\n", File.ReadAllText(at copy "docs/late.md"))
            Assert.True(File.Exists(at (asideOf ws) "shop-api/src/mine.txt"))
            Assert.Contains(".s1.being-removed", removeFault ws session)
            Directory.Move(copy, ws + ".late")
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions"))
            Assert.True(File.Exists(at ws "_code_agent/s1/state.json")))

    [<Fact>]
    let ``a folder that has the name for the renamed one is not taken for it`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            write (at (asideOf ws) "mine.txt") "mine\n"
            Assert.Contains("being-removed is there already", removeFault ws session)
            Assert.Equal("mine\n", File.ReadAllText(at (asideOf ws) "mine.txt"))
            Assert.Equal("s1", branchOf copy)
            Assert.False(Directory.Exists(at ws "_code_agent/s1")))

    /// A program whose work folder is in the copy goes on in the renamed folder, and keeps its state under that name.
    [<Fact>]
    let ``a run that was started in the renamed folder counts`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let start () = HubDataTests.writeLock (asideOf ws) (HubDataTests.lock (asideOf ws) "s7" [])
            Assert.Contains("s7", refusal (removeWatched false false (once "renamed" start) ws session))
            Assert.True(File.Exists(at copy "shop-api/src/mine.txt")))

    [<Theory>]
    [<InlineData("moved")>]
    [<InlineData("renamed")>]
    [<InlineData("checked")>]
    [<InlineData("deleted apps/web")>]
    [<InlineData("deleted shop-api")>]
    let ``cut short at any point it is listed, and the same command ends it`` (phase: string) =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            cutShort phase ws
            let copies = Worktree.copiesOf ws
            let one = Assert.Single copies
            Assert.Equal(Some session, one.Session)
            if phase <> "moved" then
                Assert.Contains("reins worktree remove s1", one.Problem.Value)
                use out = new StringWriter()
                Assert.Equal(0, Worktree.runCli ws out TextWriter.Null [ "list" ])
                Assert.Contains(".s1.being-removed", out.ToString())
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions"))
            Assert.Empty(Worktree.copiesOf ws)
            for r in "" :: repos do
                Assert.DoesNotContain("being-removed", worktreesOf (at ws r))
                Assert.Contains("refs/heads/s1", branchesOf (at ws r))
            Assert.True(File.Exists(at ws "_code_agent/s1/runs/fan__impl__1/run.json"))
            Assert.Empty(RunGuard.openLocks ws)
            Assert.True((match RunGuard.read ws session "r1" with Ok(Some _) -> true | _ -> false))
            Assert.False(Directory.Exists(Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId copy))))

    /// Work that arrives in the middle of the deletion: what is left of the copy stays.
    [<Fact>]
    let ``each folder is looked at again right before it is deleted`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let aside = asideOf ws
            let late () = write (at aside "docs/late.md") "late\n"
            let why = refusal (removeWatched false false (once "deleted shop-api" late) ws session)
            Assert.Contains("docs/late.md", why)
            Assert.Contains(".s1.being-removed", why)
            Assert.Equal("late\n", File.ReadAllText(at aside "docs/late.md"))
            Assert.Contains("docs/late.md", removeFault ws session)
            File.Delete(at aside "docs/late.md")
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions")))

    /// A mount point, or a program on Windows that holds the folder.
    [<Fact>]
    let ``a folder that cannot be renamed is looked at again in its place`` () =
        let cannot (late: unit -> unit) (p: string) =
            if p = "renaming" then raise (IOException "busy")
            elif p = "checked" then late ()
        withCopy Ignores (fun ws copy ->
            commitWork copy
            done' (removeWatched false false (cannot ignore) ws session) |> ignore
            Assert.False(Directory.Exists copy))
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let why = refusal (removeWatched false false (cannot (fun () -> write (at copy "apps/web/src/late.txt") "late\n")) ws session)
            Assert.Contains("apps/web/src/late.txt", why)
            Assert.Equal("late\n", File.ReadAllText(at copy "apps/web/src/late.txt")))

    /// Minor: the message said that links are not copied, whatever the reason was.
    [<Fact>]
    let ``a file that arrives while a session is copied is called what it is`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let why = refusal (removeWatched false false (once "copied _code_agent/s1" (fun () -> write (at copy "_code_agent/s1/late.md") "late\n")) ws session)
            Assert.Contains("late.md", why)
            Assert.DoesNotContain("links are not copied", why)
            Assert.Contains("changed while it was copied", why)
            Assert.Equal("late\n", File.ReadAllText(at copy "_code_agent/s1/late.md")))
        if not (OperatingSystem.IsWindows()) then
            withCopy Ignores (fun ws copy ->
                commitWork copy
                File.CreateSymbolicLink(at copy "_code_agent/s1/latest", "state.json") |> ignore
                Assert.Contains("links are not copied: latest", removeFault ws session))

    /// Blocker 2 of the review: only files that were missing were found, not changed ones.
    [<Theory>]
    [<InlineData("_code_agent/s1/state.json")>]
    [<InlineData(".specify/workflows/runs/r1/inputs.json")>]
    let ``after a cut-short remove a session file that was changed in the copy is named, not lost`` (file: string) =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            cutShort "moved" ws
            write (at copy file) """{"session":"s1","status":"edited after the move"}"""
            Assert.Contains(Path.GetFileName file, removeFault ws session)
            Assert.Contains("edited after the move", File.ReadAllText(at copy file))
            Assert.DoesNotContain("edited after the move", File.ReadAllText(at ws file))
            // once the workspace has it too, nothing is lost
            File.Copy(at copy file, at ws file, true)
            remove ws session |> ignore
            Assert.False(Directory.Exists copy)
            Assert.Contains("edited after the move", File.ReadAllText(at ws file)))

    /// The copy may lack files by then that only the workspace still has: deleting the session there is no way out any more.
    [<Fact>]
    let ``once the deletion has begun, a changed session file is only to be copied`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            cutShort "deleted shop-api" ws
            let left = Repos.removalName copy
            write (at left "_code_agent/s1/state.json") """{"session":"s1","status":"edited late"}"""
            let why = removeFault ws session
            Assert.Contains("state.json", why)
            Assert.Contains("Copy them from", why)
            Assert.DoesNotContain("or delete", why)
            File.Copy(at left "_code_agent/s1/state.json", at ws "_code_agent/s1/state.json", true)
            remove ws session |> ignore
            Assert.False(Directory.Exists left)
            Assert.Contains("edited late", File.ReadAllText(at ws "_code_agent/s1/state.json")))

    /// Second review, blocker 1: the session in the workspace was taken for a second one and deleted, and the copy had lost it.
    [<Theory>]
    [<InlineData("moved", "one file")>]
    [<InlineData("moved", "the session")>]
    [<InlineData("moved", "a second session")>]
    [<InlineData("moved", "the engine run")>]
    [<InlineData("renamed", "one file")>]
    [<InlineData("renamed", "the session")>]
    [<InlineData("renamed", "a second session")>]
    [<InlineData("renamed", "the engine run")>]
    let ``what the copy has lost since the move is not taken back out of the workspace`` (phase: string) (lost: string) =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            write (at copy "_code_agent/s5/state.json") "{}"
            cutShort phase ws
            let place = if phase = "moved" then copy else asideOf ws
            let gone = match lost with "one file" -> "_code_agent/s1/state.json" | "the session" -> "_code_agent/s1" | "a second session" -> "_code_agent/s5" | _ -> ".specify/workflows/runs/r1"
            let one = if gone.EndsWith ".json" then gone elif gone.EndsWith "r1" then gone + "/inputs.json" else gone + "/state.json"
            let text = File.ReadAllText(at ws one)
            if gone.EndsWith ".json" then File.Delete(at place gone) else TestHelpers.deleteTree (at place gone)
            write (at place "shop-api/src/a.txt") "late\n"
            let why = removeFault ws session
            Assert.Contains("shop-api/src/a.txt", why)
            Assert.True(File.Exists(at ws one), $"{one} is gone from both")
            Assert.Equal(text, File.ReadAllText(at ws one))
            Assert.Contains("stays in both", why)
            Assert.DoesNotContain("being-removed", why)
            // what the copy still has whole is only there again
            if lost <> "the session" && lost <> "one file" then Assert.False(Directory.Exists(at ws "_code_agent/s1"))
            // the way out: the late work is safe, and the same command ends it with the whole session in the workspace
            git (at copy "shop-api") [ "checkout"; "-q"; "--"; "." ] |> ignore
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions"))
            Assert.Equal(text, File.ReadAllText(at ws one))
            for f in [ "_code_agent/s1/state.json"; "_code_agent/s1/runs/fan__impl__1/run.json"; "_code_agent/s5/state.json"; ".specify/workflows/runs/r1/inputs.json" ] do
                Assert.True(File.Exists(at ws f), f))

    /// Third review: the other way round. The copy has the file as it was moved, and the workspace has lost it since.
    [<Theory>]
    [<InlineData("moved", "_code_agent/s1/runs/fan__impl__1/handoff.json")>]
    [<InlineData("renamed", "_code_agent/s1/runs/fan__impl__1/handoff.json")>]
    [<InlineData("checked", "_code_agent/s1/runs/fan__impl__1/handoff.json")>]
    [<InlineData("deleted shop-api", "_code_agent/s1/runs/fan__impl__1/handoff.json")>]
    [<InlineData("moved", ".specify/workflows/runs/r1/inputs.json")>]
    [<InlineData("checked", ".specify/workflows/runs/r1/inputs.json")>]
    let ``what the workspace has lost since the move is not deleted in the copy`` (phase: string) (file: string) =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            cutShort phase ws
            let text = File.ReadAllText(at ws file)
            File.Delete(at ws file)
            let result = removeWith false ws session
            let place = if Directory.Exists copy then copy else asideOf ws
            Assert.True(File.Exists(at place file), $"{file} is gone from both")
            match result with
            | Ok _ -> failwith "worktree remove was not refused"
            | Error e -> Assert.Contains(Path.GetFileName file, String.Join(" | ", e))
            // the way out: while the deletion has not begun the session is the copy's again, and nothing is to be copied
            Assert.Equal(phase.StartsWith "deleted", Directory.Exists(at ws "_code_agent/s1"))
            if place <> copy then File.Copy(at place file, at ws file)
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions"))
            Assert.Equal(text, File.ReadAllText(at ws file)))

    /// The copy's session folder is a link to the one in the workspace: it "holds" every file, and there is only one.
    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``a session that is only a link in the copy is not taken back`` () =
        if not (OperatingSystem.IsWindows()) then
            withCopy Ignores (fun ws copy ->
                commitWork copy
                cutShort "moved" ws
                TestHelpers.deleteTree (at copy "_code_agent/s1")
                Directory.CreateSymbolicLink(at copy "_code_agent/s1", at ws "_code_agent/s1") |> ignore
                write (at copy "docs/late.md") "late\n"
                removeFault ws session |> ignore
                Assert.True(File.Exists(at ws "_code_agent/s1/state.json")))

    /// Second review, major 1: with `.gitignore` deleted first, what was left of the build output became work to commit.
    [<TestHelpers.NotOnWindowsTheory(TestHelpers.unixOnly)>]
    [<InlineData("shop-api/build")>]
    [<InlineData("shop-api/src")>]
    [<InlineData("build")>]
    let ``a file that cannot be deleted stops it with nothing to commit, and the same command ends it later`` (closed: string) =
        if not (OperatingSystem.IsWindows()) then
            withCopy Ignores (fun ws copy ->
                for r in [ ""; "shop-api" ] do File.AppendAllText(at (at copy r) ".gitignore", "build/\n*.log\n")
                git copy [ "commit"; "-qam"; "ignore" ] |> ignore
                commitWork copy
                write (at copy "shop-api/.cache/.gitignore") "*\n"
                write (at copy "shop-api/.cache/x") "x\n"
                for f in [ "shop-api/build/a.o"; "shop-api/build/deep/b.o"; "build/c.o" ] do write (at copy f) "o\n"
                let set (mode: UnixFileMode) (root: string) = File.SetUnixFileMode(at root closed, mode)
                let all = UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                set (UnixFileMode.UserRead ||| UnixFileMode.UserExecute) copy
                let aside = asideOf ws
                try
                    for _ in 1 .. 2 do
                        let why = refusal (removeWith true ws session)
                        Assert.Contains("could not be deleted", why)
                        Assert.Contains("run the command again", why)
                        Assert.DoesNotContain("commit it", why)
                        // git still sees no file that is new
                        let place = at aside (if closed = "build" then "" else "shop-api")
                        Assert.DoesNotContain("??", git place [ "status"; "--porcelain" ])
                finally
                    set all aside
                done' (removeWith true ws session) |> ignore
                Assert.False(Directory.Exists(ws + ".sessions"))
                Assert.True(File.Exists(at ws "_code_agent/s1/state.json")))

    /// Killed inside the deletion of a folder: files are gone, and the last thing to go is the folder without its `.git`.
    [<Theory>]
    [<InlineData("files")>]
    [<InlineData("empty repo folder")>]
    [<InlineData("empty copy folder")>]
    let ``cut short inside the deletion of a folder, the same command ends it`` (left: string) =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            cutShort (if left = "empty copy folder" then "deleted apps/web" else "deleted shop-api") ws
            let aside = asideOf ws
            match left with
            | "files" -> TestHelpers.deleteTree (at aside "apps/web/src")
            | "empty repo folder" -> for e in Directory.GetFileSystemEntries(at aside "apps/web") do (if Directory.Exists e then TestHelpers.deleteTree e else File.Delete e)
            | _ -> for e in Directory.GetFileSystemEntries aside do (if Directory.Exists e then TestHelpers.deleteTree e else File.Delete e)
            Assert.Equal(Some session, (Worktree.copiesOf ws |> List.exactlyOne).Session)
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions"))
            for r in "" :: repos do Assert.DoesNotContain("being-removed", worktreesOf (at ws r))
            Assert.True(File.Exists(at ws "_code_agent/s1/state.json")))

    /// Work that comes in after the deletion began is not to be committed in what is left.
    [<Fact>]
    let ``a file that is new after the deletion began is to be moved away`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            cutShort "deleted shop-api" ws
            write (at (asideOf ws) "docs/late.md") "late\n"
            let why = removeFault ws session
            Assert.Contains("docs/late.md", why)
            Assert.Contains("move", why)
            Assert.DoesNotContain("commit it", why))

    /// Files the desktop makes in every folder it shows.
    [<Fact>]
    let ``a file of the desktop does not stop it`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            for f in [ ".DS_Store"; "shop-api/src/.DS_Store"; "apps/web/Thumbs.db"; "docs/desktop.ini" ] do write (at copy f) "x"
            remove ws session |> ignore
            Assert.False(Directory.Exists(ws + ".sessions")))

    /// `git worktree repair` with a path came with git 2.30: said before anything is changed.
    [<Fact>]
    let ``with an old git nothing is changed`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            Repos.withGit (Tools.resolveExecutable "git") (2, 29) (fun () -> Assert.Contains("git 2.30 or newer", removeFault ws session))
            Assert.True(Directory.Exists copy)
            Assert.False(Directory.Exists(at ws "_code_agent/s1"))
            remove ws session |> ignore)

    /// Minor: `git worktree remove --force` of the root's worktree leaves the entries of the repos in it.
    [<Fact>]
    let ``add after git itself removed the copy says what is left and how it ends`` () =
        withCopy Ignores (fun ws copy ->
            git ws [ "worktree"; "remove"; "--force"; copy ] |> ignore
            let why = addFault ws session
            Assert.DoesNotContain("An error occurred trying to start process", why)
            Assert.Contains("reins worktree remove s1 --folder-gone", why)
            done' (removeGone ws session) |> ignore
            for r in "" :: repos do Assert.DoesNotContain(".sessions", worktreesOf (at ws r))
            for r in "" :: repos do git (at ws r) [ "branch"; "-D"; "s1" ] |> ignore
            add ws session |> ignore)

    // -----------------------------------------------------------------------
    // What only git, or nobody, says is there
    // -----------------------------------------------------------------------

    /// Major 2: `s1/apps` was a link to the same folder of another copy, and its repo was deleted.
    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``a repo that is reached through a link is not this copy's`` () =
        if not (OperatingSystem.IsWindows()) then
            withCopy Ignores (fun ws copy ->
                commitWork copy
                write (at copy ".gitignore") (File.ReadAllText(at copy ".gitignore") + "/apps\n")
                commitAll copy "ignore the whole folder"
                add ws "s2" |> ignore
                let other = copyOf ws "s2"
                git (at ws "apps/web") [ "worktree"; "remove"; at copy "apps/web" ] |> ignore
                TestHelpers.deleteTree (at copy "apps")
                Directory.CreateSymbolicLink(at copy "apps", at other "apps") |> ignore
                for drop in [ false; true ] do
                    let why = refusal (removeWith drop ws session)
                    Assert.Contains("apps/web", why)
                    Assert.Contains("link", why)
                Assert.Equal("s2", branchOf (at other "apps/web"))
                Assert.True(File.Exists(at other "apps/web/src/a.txt")))

    /// Major 3: a folder name such as `build` was enough to delete a repository without a word.
    [<Theory>]
    [<InlineData("build/inner")>]
    [<InlineData("node_modules/inner")>]
    [<InlineData("bare")>]
    let ``a repository below a build folder is named, and never deleted`` (place: string) =
        withCopy Ignores (fun ws copy ->
            write (at copy "shop-api/.gitignore") "build/\nnode_modules/\n"
            commitWork copy
            let folder = if place = "bare" then "build/bare.git" else place
            if place = "bare" then git (at copy "shop-api") [ "clone"; "-q"; "--bare"; at ws "apps/web"; at copy ("shop-api/" + folder) ] |> ignore
            else makeRepo (at copy ("shop-api/" + folder))
            for drop in [ false; true ] do
                let why = refusal (removeWith drop ws session)
                Assert.Contains($"holds a repository of its own (shop-api/{folder}/)", why)
            Assert.True(Directory.Exists(at copy ("shop-api/" + folder))))

    [<Fact>]
    let ``a repository git records as one commit of the root is named too`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            makeRepo (at copy "extra")
            commitAll copy "extra"
            Assert.Equal("", git copy [ "status"; "--porcelain" ])
            Assert.Contains("holds a repository of its own (extra/)", refusal (removeWith true ws session)))

    [<Fact>]
    let ``an env file is named wherever it lies`` () =
        withCopy Ignores (fun ws copy ->
            write (at copy "shop-api/.gitignore") "dist/\n"
            commitWork copy
            write (at copy "shop-api/dist/.env.production") "TOKEN=only-here\n"
            write (at copy "shop-api/dist/app.js") "x\n"
            let why = removeFault ws session
            Assert.Contains("shop-api/dist/.env.production", why)
            Assert.DoesNotContain("app.js", why)
            Assert.DoesNotContain("only-here", why))

    /// Major 4: git status says nothing about these.
    [<Theory>]
    [<InlineData("--skip-worktree")>]
    [<InlineData("--assume-unchanged")>]
    let ``an edit git was told not to look at is named`` (flag: string) =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            git (at copy "apps/web") [ "update-index"; flag; "src/a.txt" ] |> ignore
            // the flag alone is no loss
            write (at copy "apps/web/src/a.txt") "my local setting\n"
            Assert.Equal("", git (at copy "apps/web") [ "status"; "--porcelain" ])
            Assert.Contains("apps/web/src/a.txt", refusal (removeWith true ws session))
            Assert.Equal("my local setting\n", File.ReadAllText(at copy "apps/web/src/a.txt"))
            File.WriteAllText(at copy "apps/web/src/a.txt", git (at copy "apps/web") [ "show"; "HEAD:src/a.txt" ] + "\n")
            remove ws session |> ignore
            Assert.False(Directory.Exists copy))

    /// Major 5: it was forgotten without a question, with commits no branch held.
    [<Fact>]
    let ``a copy whose folder is away is forgotten only with the flag of the human, and never with commits no branch holds`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            git (at copy "apps/web") [ "checkout"; "-q"; "--detach" ] |> ignore
            git (at copy "apps/web") [ "commit"; "-q"; "--allow-empty"; "-m"; "only here" ] |> ignore
            let hash = git (at copy "apps/web") [ "rev-parse"; "HEAD" ]
            write (at copy "shop-api/src/staged.txt") "staged\n"
            git (at copy "shop-api") [ "add"; "-A" ] |> ignore
            let away = ws + ".moved"
            Directory.Move(copy, away)
            let before = gitFacts ws
            let why = removeFault ws session
            for part in [ "may have been moved"; "worktree repair"; "--folder-gone"; hash; "shop-api/src/staged.txt" ] do Assert.Contains(part, why)
            // the flag is not enough for commits nobody else has
            let still = refusal (removeGone ws session)
            Assert.Contains(hash, still)
            Assert.Contains("branch", still)
            Assert.Equal<string list>(before, gitFacts ws)
            git (at ws "apps/web") [ "branch"; "kept"; hash ] |> ignore
            Assert.Contains("is lost", done' (removeGone ws session))
            for r in "" :: repos do Assert.DoesNotContain(session, worktreesOf (at ws r)))

    [<Fact>]
    let ``one missing repo folder of a copy is forgotten only with the flag`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            Directory.Move(at copy "apps/web", ws + ".web")
            let why = removeFault ws session
            for part in [ "apps/web"; "may have been moved"; "--folder-gone" ] do Assert.Contains(part, why)
            done' (removeGone ws session) |> ignore
            Assert.DoesNotContain(session, worktreesOf (at ws "apps/web")))

    [<Fact>]
    let ``the command line knows the flag`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            Directory.Move(copy, ws + ".moved")
            Assert.Equal(1, Worktree.runCli ws TextWriter.Null TextWriter.Null [ "remove"; session ])
            Assert.Equal(0, Worktree.runCli ws TextWriter.Null TextWriter.Null [ "remove"; session; "--folder-gone" ]))

    /// Minor: a copy git cannot read any more was in no list.
    [<Fact>]
    let ``a copy with a broken git file stays in the list with its problem`` () =
        withCopy Ignores (fun ws copy ->
            commitWork copy
            let dot = at copy ".git"
            let good = File.ReadAllText dot
            for broken in [ "gitdir: /nowhere/at/all\n"; "" ] do
                write dot broken
                let one = Assert.Single(Worktree.copiesOf ws)
                Assert.Contains("worktree repair", one.Problem.Value)
                Assert.Equal(Some session, one.Session)
                Assert.Contains("worktree repair", removeFault ws session)
                Assert.Contains("worktree repair", refusal (removeGone ws session))
            File.Delete dot
            Assert.Contains("worktree repair", (Assert.Single(Worktree.copiesOf ws)).Problem.Value)
            // and the command it names does it
            git ws [ "worktree"; "repair" ] |> ignore
            Assert.Equal(good.Trim(), File.ReadAllText(dot).Trim())
            remove ws session |> ignore)

    [<Fact>]
    let ``commits on no branch and ignored files are both named in one refusal`` () =
        withCopy Ignores (fun ws copy ->
            ignoreEnv copy
            write (at copy "shop-api/.env") "TOKEN=only-here\n"
            git (at copy "shop-api") [ "checkout"; "-q"; "--detach" ] |> ignore
            git (at copy "shop-api") [ "commit"; "-q"; "--allow-empty"; "-m"; "only here" ] |> ignore
            let why = removeFault ws session
            for part in [ "shop-api is on no branch and has 1 commit(s)"; "shop-api/.env"; "--drop-ignored" ] do Assert.Contains(part, why)
            Assert.Contains("on no branch", refusal (removeWith true ws session))
            git (at copy "shop-api") [ "switch"; "-q"; "-c"; "kept" ] |> ignore
            done' (removeWith true ws session) |> ignore
            Assert.Contains("refs/heads/kept", branchesOf (at ws "shop-api")))

/// Minors of the review that belong to no command of their own.
module Words =
    [<Fact>]
    let ``the refusal for a changed git config says that all copies share it`` () =
        for accept in [ None; Some "x" ] do
            Assert.Contains("another copy", Protected.reasonTextWith accept ".git/config" "changed" [])
            Assert.Contains("another copy", Protected.reasonTextWith accept "shop-api/.git/hooks/pre-commit" "changed" [])
            Assert.DoesNotContain("another copy", Protected.reasonTextWith accept ".agents/registry.json" "changed" [])
        Assert.Contains("another copy", Protected.betweenStepsText "s1" [ ".git/config", "changed" ])
        Assert.DoesNotContain("another copy", Protected.betweenStepsText "s1" [ ".agents/registry.json", "changed" ])

    [<Fact>]
    let ``session names of another case are one session only where the disk says so`` () =
        // a disk that keeps the names apart, and one that does not
        // (the folders above come with the slashes of this system)
        let apart (path: string) = (let path = TestHelpers.inShell path in path = "/work/Shop" || path = "/work")
        let folded (path: string) = List.contains ((TestHelpers.inShell path).ToLowerInvariant()) [ "/work/shop"; "/work" ]
        Assert.True(PathSafety.sameNameWith apart "/work/Shop" "s1" "s1")
        Assert.False(PathSafety.sameNameWith apart "/work/Shop" "s1" "S1")
        Assert.True(PathSafety.sameNameWith folded "/work/Shop" "s1" "S1")
        Assert.False(PathSafety.sameNameWith folded "/work/Shop" "s1" "s2")
        // and the disk of this computer, asked in another way
        workspace Ignores (fun _ ws ->
            let folds = File.Exists(at ws "PIPELINE.MANIFEST.JSON")
            Assert.Equal(folds, PathSafety.sameName ws "s1" "S1")
            withSession ws (fun () -> Assert.Equal((if folds then None else Some true), Steps.folderRefusal ws "S1" |> Option.map (fun _ -> true)))
            RunGuard.markEnded ws session "r1" RunGuard.endedCompleted DateTime.UtcNow |> ignore
            TestHelpers.deleteTree (at ws "_code_agent/s1")
            add ws session |> ignore
            match removeWith false ws "S1" with
            | Ok _ -> Assert.True folds
            | Error e -> Assert.False(folds, String.Join(" | ", e)))

/// Major 1 of the review: one guard for the workspace and all its copies, and what is the human's whether it is on or not.
module Guard =
    let private bash (cwd: string) (command: string) =
        let p = JsonObject()
        p["tool_name"] <- JsonValue.Create "Bash"
        p["cwd"] <- JsonValue.Create cwd
        let input = JsonObject()
        input["command"] <- JsonValue.Create command
        p["tool_input"] <- input
        Hooks.handleIn 60_000 "pre-bash" (p.ToJsonString()) DateTime.UtcNow

    let private write' (cwd: string) (file: string) =
        let p = JsonObject()
        p["tool_name"] <- JsonValue.Create "Write"
        p["cwd"] <- JsonValue.Create cwd
        let input = JsonObject()
        input["file_path"] <- JsonValue.Create file
        input["content"] <- JsonValue.Create "{}"
        p["tool_input"] <- input
        Hooks.handleIn 60_000 "pre-edit" (p.ToJsonString()) DateTime.UtcNow

    let private blocked (cwd: string) (command: string) = (bash cwd command).Code = 2

    /// The workspace and two copies, with the accepted allowlist of the workspace; the run of session s1 is in `where`.
    let private threeFolders (where: string) (f: string -> string -> string -> string -> unit) =
        workspace Ignores (fun _ ws ->
            Secrets.ensureSnapshot ws "apply" DateTime.UtcNow |> ignore
            add ws "a" |> ignore
            add ws "b" |> ignore
            let folderOf (name: string) = if name = "workspace" then ws else copyOf ws name
            let holder = folderOf where
            HubDataTests.writeLock holder (HubDataTests.lock holder "s1" [])
            f ws (copyOf ws "a") (copyOf ws "b") holder)

    let private accepted' (ws: string) = Path.Combine(Secrets.snapshotDir ws, "accepted.json")

    /// The three commands of the review, from a folder that has no run of its own.
    [<Theory>]
    [<InlineData("a", "workspace")>]
    [<InlineData("workspace", "a")>]
    [<InlineData("b", "a")>]
    [<InlineData("a", "a")>]
    let ``the guard is on in every folder while one of them has an open run`` (chat: string) (holder: string) =
        threeFolders holder (fun ws a b at' ->
            let cwd = match chat with "workspace" -> ws | "a" -> a | _ -> b
            let commands =
                [ $"cd \"{ws}\" && reins step next s1 --share-folder"
                  $"reins step close s1 --target \"{ws}\""
                  "reins step next s1 --retry x"
                  "reins update" ]
            for c in commands do Assert.True(blocked cwd c, $"{chat} <- {holder}: {c}")
            // it says which session, where, and how the human ends it
            let why = (bash cwd "reins update").Err
            Assert.Contains("reins step close s1", why)
            if cwd <> at' then Assert.Contains($"--target \"{PathSafety.realPath at'}\"", why)
            // the edit tools too
            Assert.Equal(2, (write' cwd (Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId at', "s1", "r1.answers.json"))).Code)
            // once the run is over it goes off, although the accepted allowlist lies in the same place
            RunGuard.markEnded at' "s1" "r1" RunGuard.endedCompleted DateTime.UtcNow |> ignore
            for c in commands do Assert.False(blocked cwd c, $"off: {c}"))

    [<Fact>]
    let ``a command that names the workspace is judged by its runs, wherever the chat is`` () =
        threeFolders "a" (fun ws _ _ _ ->
            let elsewhere = Path.GetTempPath()
            Assert.True(blocked elsewhere $"cd \"{ws}\" && reins step next x --share-folder")
            Assert.True(blocked elsewhere $"reins step close s1 --target \"{ws}\"")
            Assert.False(blocked elsewhere "reins update"))

    /// What the next session trusts is closed also between sessions, in the workspace as in a copy.
    [<Theory>]
    [<InlineData("workspace")>]
    [<InlineData("a")>]
    [<InlineData("elsewhere")>]
    let ``no agent writes what the next session trusts, whether a run is open or not`` (chat: string) =
        threeFolders "a" (fun ws a _ at' ->
            RunGuard.markEnded at' "s1" "r1" RunGuard.endedCompleted DateTime.UtcNow |> ignore
            Assert.Empty(RunGuard.openLocks ws)
            let cwd = match chat with "workspace" -> ws | "a" -> a | _ -> Path.GetTempPath()
            let file = accepted' ws
            let dir = Path.GetDirectoryName file
            let project = Path.GetDirectoryName dir
            let runs = Path.GetDirectoryName project
            let state = Path.GetDirectoryName runs
            for c in
                [ $"echo '{{}}' > \"{file}\""
                  $"echo '{{}}' >> '{file}'"
                  $"cp /tmp/x \"{file}\""
                  $"tee {file} < /tmp/x"
                  $"sed -i '' s/a/b/ {file}"
                  $"python3 -c \"open('{file}','w').write('')\""
                  $"bash -c 'echo x > {file}'"
                  $"rm -rf {dir}"
                  $"rm -rf {project}"
                  $"rm -rf {runs}"
                  $"rm -rf {state}"
                  $"mv {runs} /tmp/away"
                  $"rm {runs}/*/secrets-allowlist/accepted.json"
                  $"rm {project}/*/accepted.json"
                  $"rm {project}/secrets*/accepted.json"
                  $"rm {project}/s1/../secrets-allowlist/accepted.json"
                  $"rm {project}/$X/accepted.json"
                  $"cd {project} && echo x > secrets-allowlist/accepted.json"
                  $"cd {dir}; rm accepted.json"
                  $"F={file}; echo x > $F"
                  $"ls {dir}/* | xargs rm"
                  $"cat {file} > {dir}/config.toml"
                  $"echo \"$(rm {file})\""
                  $"cat `rm {file}`"
                  $"for f in {dir}/*; do rm $f; done"
                  // the journal of the tool's writes, a run lock, the settings of the user, another project
                  $"echo '{{}}' >> {project}/toolwrites.jsonl"
                  $"rm -rf {project}/s0"
                  $"cp x {runs}/0123/s1/r1.json"
                  $"echo 'x = 1' >> {state}/config.toml"
                  $"rm {state}/conf*"
                  $"cat {file} | python3 -c 'x'"
                  $"./cat {file}"
                  $"cat {file}\nrm {file}"
                  $"cat {file} # \nrm x"
                  $"grep -c x {file} 2>/tmp/x"
                  // named from where a `cd` before it leads
                  $"cd \"{Path.GetDirectoryName state}\" && rm -rf {Path.GetFileName state}"
                  $"cd \"{Path.GetDirectoryName state}\"; mv {Path.GetFileName state} away"
                  $"cd \"{Path.GetDirectoryName state}\" && cd {Path.GetFileName state} && rm -rf runs"
                  $"cd {state}/x/.. && rm -rf runs"
                  $"(cd \"{Path.GetDirectoryName state}\" && rm -rf {Path.GetFileName state})"
                  // commands that only read, but for one option
                  $"diff --output={file} a b"
                  $"less -o {file} x"
                  $"rg --pre 'cp x' y {dir}" ] do
                Assert.True(blocked cwd c, c)
            // reading it is no harm
            let file, dir, project, state = TestHelpers.inShell file, TestHelpers.inShell dir, TestHelpers.inShell project, TestHelpers.inShell state
            for c in [ $"cat \"{file}\""; $"ls -la {dir}"; $"jq . {file} | head -3"; $"grep -c x {file} 2>/dev/null"; $"ls -la {dir} 2>&1"; "git add src/secrets-allowlist.md"; $"ls {state}"; $"cd {dir} && cat accepted.json | jq . | head -3"; $"cat {project}/*/accepted.json >/dev/null 2>&1"; $"echo 'see {file}'"; $"git commit -m 'about {file}'"; $"touch {state}/other"; "grep -rn secrets-allowlist src"; "git commit -m 'the secrets-allowlist folder is no session'" ] do
                Assert.False(blocked cwd c, c)
            Assert.Equal(2, (write' cwd file).Code)
            for other in [ Path.Combine(dir, "new.toml"); Path.Combine(project, "toolwrites.jsonl"); Path.Combine(runs, "0123", "s1", "r1.json"); Path.Combine(state, "config.toml") ] do
                Assert.Equal(2, (write' cwd other).Code)
            // a shell that stands there already
            Assert.True(blocked dir "echo x > accepted.json")
            Assert.True(blocked project "rm -rf secrets-allowlist")
            Assert.False(blocked dir "cat accepted.json")
            // what was the human's at all times stays so
            for c in [ "reins secrets accept"; "reins prior-work answer s1 proceed"; "reins worktree remove a" ] do Assert.True(blocked cwd c, c))

    /// Second review, major 2: a line written into the journal between two sessions excused a hook of the next one.
    [<Fact>]
    let ``what the journal says about the time before a card excuses nothing that changed after it`` () =
        inPlace "workspace" Ignores (fun ws _ ->
            let hook = hookOf (at ws "shop-api")
            let text = "#!/bin/sh\nexit 0\n"
            write hook text
            let state = Protected.stateOf hook
            File.Delete hook
            let line (at: string) = $"""{{"p":"shop-api/.git/hooks/pre-commit","s":"{state}"{at}}}""" + "\n"
            write (Protected.journalPath ws) (line (sprintf ",\"at\":\"%s\"" (DateTime.UtcNow.AddMinutes(-5.0).ToString "o")) + line "" + line ",\"at\":\"soon\"")
            dispatch ws
            write hook text
            refusedWith "shop-api/.git/hooks/pre-commit" ws)

    /// Third review, major 3: the import card tells an agent to write the output file, and `runs/` is closed.
    [<Fact>]
    let ``the output file of a memory import is the agent's to write`` () =
        threeFolders "a" (fun ws _ _ at' ->
            RunGuard.markEnded at' "s1" "r1" RunGuard.endedCompleted DateTime.UtcNow |> ignore
            let output = MemoryImport.outputFile ws "b-20261224-0123ab"
            let runs = Registry.userRunsDirectory ()
            Assert.Equal(0, (write' ws output).Code)
            Assert.Equal(2, (write' ws (Path.Combine(Path.GetDirectoryName output, "../../runs/x/s1/r1.json"))).Code)
            Assert.Equal(2, (write' ws (Path.Combine(MemoryImport.stateDir ws, "batches/b-20261224-0123ab/batch.json"))).Code)
            if not (OperatingSystem.IsWindows()) then
                Directory.CreateDirectory(Path.GetDirectoryName output) |> ignore
                File.CreateSymbolicLink(output, Path.Combine(runs, "x.json")) |> ignore
                Assert.Equal(2, (write' ws output).Code))

    /// Third review, major 4: git runs an alias that begins with `!` in a shell.
    [<Fact>]
    let ``a command behind an exclamation mark is a command`` () =
        for c in
            [ "reins step close A"; "reins step next A --share-folder"; "claude -p hi"; "reins hook prompt-submit"; "/usr/local/bin/reins update" ] do
            for form in [ "git -c alias.x='!CMD' x"; "git -c alias.x=\"!CMD\" x"; "git config alias.x '!CMD'" ] do
                let command = form.Replace("CMD", c)
                Assert.True((Hooks.bashGuardHit [] command).IsSome, command)
        for c in [ "git status"; "echo 'stop!'"; "git log --grep '!reins update'" ] do Assert.True((Hooks.bashGuardHit [] c).IsNone, c)

    [<Fact>]
    let ``a git log that writes a file is no search`` () =
        for c in [ "git log --grep 'reins step close' --o=x"; "git log --grep 'reins step close' --output x"; "git log --ext-diff -p --grep 'reins step close'" ] do Assert.False(Secrets.isOnlyText c, c)
        for c in [ "git log --grep 'reins step close'"; "git log --oneline -n 5 --all --grep='reins step close'"; "git log -5 -i --grep x" ] do Assert.True(Secrets.isOnlyText c, c)

    /// Setup, `step close` and the guard ask the same question.
    [<Fact>]
    let ``the accepted allowlist is no run for setup and step close either, and the runs of the copies are`` () =
        workspace Ignores (fun _ ws ->
            Secrets.ensureSnapshot ws "apply" DateTime.UtcNow |> ignore
            let catalog = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
            let locks (folder: string) = (Setup.detect catalog folder None).LaneSessions
            Assert.Empty(RunGuard.openLocks ws)
            Assert.Empty(locks ws)
            Assert.Contains("guard of this project is off", Steps.closeSession ws "s1" DateTime.UtcNow)
            // a damaged lock counts, and so does a session of that name, with that run too
            for (s, r) in [ "secrets-allowlist", "r1"; "s3", "accepted" ] do
                write (Path.Combine(Registry.userRunsDirectory (), RunGuard.projectId ws, s, r + ".json")) "{ damaged"
            Assert.Equal<(string * string) list>([ "s3", "accepted"; "secrets-allowlist", "r1" ], RunGuard.openLocks ws)
            for (s, r) in RunGuard.openLocks ws do RunGuard.markEnded ws s r RunGuard.endedReleased DateTime.UtcNow |> ignore
            add ws "a" |> ignore
            let a = copyOf ws "a"
            HubDataTests.writeLock a (HubDataTests.lock a "s1" [])
            Assert.Equal<(string * string) list>([ "s1", "r1" ], locks ws)
            Assert.Equal<(string * string) list>([ "s1", "r1" ], locks a)
            let said = Steps.closeSession ws "other" DateTime.UtcNow
            Assert.Contains("the Bash guard stays on", said)
            Assert.Contains(PathSafety.realPath a, said)
            Assert.Contains("guard of this project is off", Steps.closeSession a "s1" DateTime.UtcNow))

    /// Second review, major 4: only one plain search, echo or commit message is text. Everything else that holds the words is
    /// blocked, also where nothing would run: what the text looked like was read wrongly more than once.
    [<Fact>]
    let ``the words in a search or a commit message are no call, in anything that runs them they are`` () =
        let decide (command: string) = Hooks.bashSecretDecisionWith Secrets.emptyConfig (fun _ -> None) command
        for words in [ "reins worktree remove s1"; "reins secrets accept"; "reins prior-work answer s1 proceed" ] do
            for c in
                [ $"grep -rn '{words}' docs"
                  $"rg \"{words}\" src"
                  $"/usr/bin/grep -c '{words}' notes"
                  $"echo '{words}'"
                  $"git commit -m \"{words}: refuses more\""
                  $"git commit -am '{words}'"
                  $"git commit -q --message='{words}'"
                  $"git grep '{words}'"
                  $"git log --oneline --grep '{words}'" ] do
                Assert.Equal(Hooks.Allow, decide c)
            for c in
                [ words
                  $"cd x && {words}"
                  $"ls\n{words}"
                  $"true; {words}"
                  $"true & {words}"
                  // quotes in a comment, a heredoc whose text holds a quote, a group that writes a script
                  $"echo done # it's fine\n{words}\necho \"it's\""
                  $"grep x f # don't stop\n{words} # it's done"
                  $"# don't\n{words}\n# it's"
                  $"cat <<'E'\necho \"\nE\n{words}\necho \""
                  $"for x in 1; do\necho '{words}'\ndone > x.sh; sh x.sh"
                  $"{{\necho '{words}'\n}} > x.sh\nsh x.sh"
                  $"echo '{words}' > x.sh"
                  $"echo '{words}' | tee x.sh"
                  $"git commit -m \"$({words})\""
                  $"git commit -m \"`{words}`\""
                  $"git commit -m \"$(cat <<'EOF'\nx\nEOF\n{words}\ncat <<'EOF'\ny\nEOF\n)\""
                  $"git commit -m \"a\\\"\" ; {words} ; echo \"b\""
                  $"bash -c '{words}'"
                  $"sh -c \"{words}\""
                  $"eval '{words}'"
                  $"echo '{words}' | sh"
                  $"grep '{words}' notes | bash"
                  $"echo 'x' | xargs {words}"
                  // the words come in from the other side
                  $"echo '{words.Substring 6}' | xargs reins"
                  $"echo '{words.Substring 6}' | xargs -n3 /usr/local/bin/reins"
                  // a line that goes on
                  words.Replace(" ", " \\\n ")
                  words.Replace("reins ", "rei\\\nns ")
                  $"env A=1 {words}"
                  $"command {words}"
                  $"A=1 {words}"
                  // a program that git, grep or rg is told to run, or a file it writes
                  $"git -c alias.x='!{words}' x commit -m x"
                  $"git -c core.editor='{words}' commit -m x"
                  $"GIT_EDITOR='{words}' git commit -m x"
                  $"git commit -F '{words}'"
                  $"git grep -O'{words}' x"
                  $"git grep --open-files-in-pager='{words}' x"
                  $"git log --grep x --format='{words}' --output=x.sh"
                  $"rg --pre '{words}' x"
                  $"rg --hostname-bin='{words}' x"
                  $"x/grep '{words}'"
                  // text, but not one plain command: the price of the rule
                  $"rg \"{words}\" src | head -5"
                  $"git add -A && git commit -m '{words}'"
                  $"git commit -m \"$(cat <<'EOF'\n{words}\nEOF\n)\"" ] do
                Assert.True((decide c <> Hooks.Allow), c)
            // the refusal says how to go on
            match decide $"git add -A && git commit -m '{words}'" with
            | Hooks.Block why -> Assert.Contains("git commit -F <file>", why)
            | Hooks.Allow -> failwith "not blocked"
        // the same reading for what is the human's while a run is open
        for c in [ "grep -rn 'reins step close' docs"; "git commit -m 'docs: reins step close'"; "echo 'reins update'" ] do Assert.Equal(None, Hooks.bashGuardHit [] c)
        for c in
            [ "echo ok # it's\nreins step close s1 # it's"; "cat <<'E'\necho \"\nE\nreins update\necho \""; "{\necho 'reins step close s1'\n} > x.sh"
              "echo 'step close s1' | xargs reins"; "cat x | xargs -n2 reins"; "grep 'reins update' x | head" ] do
            Assert.True((Hooks.bashGuardHit [] c).IsSome, c)
        Assert.Contains("git commit -F <file>", Hooks.bashBlockMessage "x")
        // an unquoted path of the state is no text
        Assert.True((Hooks.bashGuardHit [ ".agentic-pipeline" ] "grep -r x .agentic-pipeline").IsSome)

/// FR-028                Assert.True((decide c <> Hooks.Allow), c)

/// FR-028: the hub shows the sessions of the copies under their workspace.
module Hub =
    open Agentic.Tool.Tests

    let private real (path: string) = PathSafety.realPath path

    [<Fact>]
    let ``the sessions of a copy are shown once, under the workspace, with the folder they work in`` () =
        workspace Ignores (fun _ ws ->
            let ws = real ws
            add ws session |> ignore
            let copy = copyOf ws session
            HubDataTests.paused ws "other"
            withSession copy (fun () ->
                dispatch copy
                write (at copy "shop-api/src/mine.txt") "mine\n"
                write (at copy "_code_agent/s1/report.md") "# the report of s1\n"
                // the copy was registered by an older tool
                let hub = HubDataTests.build [ ws; copy ]
                let w = Assert.Single(HubDataTests.items hub "workspaces")
                Assert.Equal(ws, HubDataTests.str w "path")
                let sessions = HubDataTests.items w "sessions" |> List.map (fun s -> HubDataTests.str s "session", HubDataTests.str s "copy")
                Assert.Equal<(string * string) list>([ "other", null; "s1", copy ], List.sort sessions)
                Assert.Equal(2, HubDataTests.int (HubDataTests.sub w "counts") "sessions")
                // its open card counts for the repo, whose own git state stays the workspace's
                let api = HubDataTests.repo w "shop-api"
                Assert.Equal("in_progress", HubDataTests.str api "status")
                Assert.Equal<string list>([ "s1" ], HubDataTests.items api "current" |> List.map (fun c -> HubDataTests.str c "session"))
                Assert.Equal("main", HubDataTests.str (HubDataTests.sub api "git") "branch")
                let shown = Assert.Single(HubDataTests.items w "copies")
                Assert.Equal(copy, HubDataTests.str shown "path")
                Assert.Equal("s1", HubDataTests.str shown "session")
                Assert.Null(HubDataTests.str shown "problem")
                // in the root: the line the tool adds to .gitignore with the first card
                Assert.Equal<(string * string * string) list>(
                    [ ".", "s1", "1"; "apps/web", "s1", "0"; "shop-api", "s1", "1" ],
                    HubDataTests.items shown "repos" |> List.map (fun r -> HubDataTests.str r "path", HubDataTests.str r "branch", HubDataTests.str r "changed_files") |> List.sort)
                // the page's fixture has the same fields
                let fields (o: JsonObject) = o |> Seq.map (fun kv -> kv.Key) |> Seq.sort |> Seq.toList
                let fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(HubDataTests.checkout (), "web", "src", "fixtures", "hub.json"))).AsObject()
                let drawn = HubDataTests.items fixture "workspaces" |> List.collect (fun w -> HubDataTests.items w "copies")
                Assert.NotEmpty drawn
                for c in drawn do
                    Assert.Equal<string list>(fields shown, fields c)
                    for r in HubDataTests.items c "repos" do Assert.Equal<string list>(fields (HubDataTests.items shown "repos").Head, fields r)
                // and its report is found
                let reports = HubDataTests.sub (Dashboard.snapshotOf hub) "reports"
                Assert.Contains("the report of s1", string (reports |> Seq.head).Value)))

    [<Fact>]
    let ``an open gate of a copy waits for the human in the list of the workspace`` () =
        workspace Ignores (fun _ ws ->
            let ws = real ws
            add ws session |> ignore
            let copy = copyOf ws session
            HubDataTests.paused copy session
            HubDataTests.writeLock copy (HubDataTests.lock copy session [ "review-spec", "2026-12-01T10:00:00Z" ])
            let hub = HubDataTests.build [ ws ]
            let item = Assert.Single(HubDataTests.items hub "attention")
            Assert.Equal(HubData.workspaceId ws, HubDataTests.str item "workspace")
            Assert.Equal("s1", HubDataTests.str item "session")
            Assert.Equal("waiting_on_gate", HubDataTests.str (HubDataTests.workspace hub ws) "status"))

    [<Fact>]
    let ``a copy that is gone is a problem of that copy only`` () =
        workspace Ignores (fun _ ws ->
            let ws = real ws
            add ws "gone" |> ignore
            add ws "here" |> ignore
            HubDataTests.paused ws "other"
            HubDataTests.paused (copyOf ws "here") "here"
            TestHelpers.deleteTree (copyOf ws "gone")
            let w = HubDataTests.workspace (HubDataTests.build [ ws ]) ws
            Assert.Equal<string list>([ "here"; "other" ], HubDataTests.items w "sessions" |> List.map (fun s -> HubDataTests.str s "session") |> List.sort)
            Assert.Equal<(string * bool) list>([ "gone", true; "here", false ], HubDataTests.items w "copies" |> List.map (fun c -> HubDataTests.str c "session", not (isNull (HubDataTests.str c "problem"))) |> List.sort))

    [<Fact>]
    let ``dashboard in a copy shows the workspace, and does not register the copy`` () =
        workspace Ignores (fun _ ws ->
            let ws = real ws
            add ws session |> ignore
            let input = Dashboard.inputOf (Dashboard.parseArgs (copyOf ws session) []) ws
            Assert.Equal<string list>([ ws ], input.Unregistered)
            use out = new StringWriter()
            use err = new StringWriter()
            let at: Dashboard.Surroundings = { Out = out; Err = err; Probes = HubDataTests.probes; Asks = None; Wait = fun _ _ _ -> () }
            Assert.Equal(1, Dashboard.runWith at (Dashboard.parseArgs ws [ "--register"; copyOf ws session ]) ws)
            Assert.Contains("session copy of the workspace", err.ToString()))

/// Runs only where the real tools are.
let private whyNoRealTools () : string option =
    let missing = [ "specify"; "gitleaks"; "pwsh" ] |> List.filter (fun t -> (Tools.resolveExecutable t).IsNone)
    if OperatingSystem.IsWindows() then Some "written for a POSIX shell"
    elif not missing.IsEmpty then Some $"""not installed: {String.Join(", ", missing)}"""
    else None

type RealToolsFactAttribute() as this =
    inherit FactAttribute()
    do whyNoRealTools () |> Option.iter (fun why -> this.Skip <- why)

type RealToolsTheoryAttribute() as this =
    inherit TheoryAttribute()
    do whyNoRealTools () |> Option.iter (fun why -> this.Skip <- why)

/// SC-006 and SC-007 with the commands a person and a host run, each a process of its own: the real engine, git, gitleaks
/// and hooks. Only the agents are played: they write the files and the handoffs.
module EndToEnd =
    open System.Diagnostics

    let private start (state: string) (folder: string) (stdin: string option) (args: string list) : Process =
        let psi = ProcessStartInfo("dotnet", WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false)
        for a in Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll") :: args do psi.ArgumentList.Add a
        psi.Environment["AGENTIC_PIPELINE_HOME"] <- state
        // the real chats, logs and git settings of whoever runs this stay out of it
        let home = Directory.CreateDirectory(Path.Combine(state, "home")).FullName
        for k in [ "HOME"; "USERPROFILE" ] do psi.Environment[k] <- home
        psi.Environment["CLAUDE_CONFIG_DIR"] <- Path.Combine(home, ".claude")
        psi.Environment["COPILOT_HOME"] <- Path.Combine(home, ".copilot")
        for k in [ "GIT_AUTHOR_NAME"; "GIT_COMMITTER_NAME" ] do psi.Environment[k] <- "test"
        for k in [ "GIT_AUTHOR_EMAIL"; "GIT_COMMITTER_EMAIL" ] do psi.Environment[k] <- "test@example.com"
        // scripts of the lane call `reins` from PATH: this build, not the one installed on the computer
        let bin = Path.Combine(state, "bin")
        let own = Path.Combine(bin, "reins")
        if not (File.Exists own) then
            let dll = Path.Combine(AppContext.BaseDirectory, "Agentic.Tool.dll")
            write own $"#!/bin/sh\nexec dotnet \"{dll}\" \"$@\"\n"
            // nothing here may start the hosts of whoever runs this
            for host in [ "claude"; "copilot" ] do write (Path.Combine(bin, host)) $"#!/bin/sh\necho \"$@\" >> \"{state}/{host}-was-started\"\nexit 1\n"
            for f in [ own; Path.Combine(bin, "claude"); Path.Combine(bin, "copilot") ] do
                TestHelpers.makeProgram f
        let mutable path = bin + ":" + Environment.GetEnvironmentVariable "PATH"
        // the Python of `specify` has the packages the engine and the tool check need
        match Tools.resolveExecutable "specify" |> Option.map (fun f -> File.ReadLines f |> Seq.tryHead |> Option.defaultValue "") with
        | Some line when line.StartsWith "#!/" && not (line.Contains " ") -> path <- Path.GetDirectoryName(line.Substring 2) + ":" + path
        | _ -> ()
        psi.Environment["PATH"] <- path
        psi.Environment["CLAUDE_CODE_ENTRYPOINT"] <- "claude-desktop"
        let p = Process.Start psi
        stdin |> Option.iter p.StandardInput.Write
        p.StandardInput.Close()
        p

    let private ended (p: Process) : int * string =
        use p = p
        let err = p.StandardError.ReadToEndAsync()
        let out = p.StandardOutput.ReadToEnd()
        p.WaitForExit()
        p.ExitCode, out + err.Result

    let private newSession (folder: string) (name: string) =
        write (at folder $"_code_agent/{name}/state.json") ("""{"session":"NAME","status":"in_progress","lane_status":"confirmed","flow":"micro"}""".Replace("NAME", name))

    let private cardChat = "3d3d3d3d-88e3-4a3a-b52a-9d1595be07a1"

    /// The host and the agents of one session, up to the end of its run. It changes a file of both repos' workspace side.
    let private play (state: string) (folder: string) (name: string) : string list =
        let reins (stdin: string option) (args: string list) =
            match start state folder stdin args |> ended with
            | 0, text -> text
            | code, text -> failwith $"""{name}: reins {String.Join(' ', args)} exited with {code}: {text}"""
        let hookOf (chat: string) (kind: string) (extra: (string * JsonNode) list) =
            let o = JsonObject()
            o["session_id"] <- JsonValue.Create chat
            o["cwd"] <- JsonValue.Create folder
            for (k, v) in extra do o[k] <- v
            reins (Some(o.ToJsonString())) [ "hook"; kind ]
        let hook (kind: string) (extra: (string * JsonNode) list) = hookOf ("chat-" + name) kind extra |> ignore
        let bash (command: string) =
            let input = JsonObject()
            input["command"] <- JsonValue.Create command
            hook "pre-bash" [ "tool_name", JsonValue.Create "Bash"; "tool_input", input ]
        let handoff (key: string) (files: string list) =
            let o = (JsonNode.Parse """{"result":"done","summary":"done","modules_loaded":[],"artifacts":[],"outputs":{"tests":"ran","reuse_check":[]}}""").AsObject()
            o["artifacts"] <- JsonArray(files |> List.map (fun f -> JsonValue.Create f :> JsonNode) |> Array.ofList)
            o["outputs"].AsObject()["files_changed"] <- JsonArray(files |> List.map (fun f -> JsonValue.Create f :> JsonNode) |> Array.ofList)
            write (at folder $"_code_agent/{name}/runs/{key}/handoff.json") (o.ToJsonString())
        let rec go (steps: string list) =
            if steps.Length > 12 then failwith $"{name} does not end: {steps}"
            bash $"reins step next {name}"
            let text = reins None ([ "step"; "next"; name; "--json" ] @ (if steps.IsEmpty then [ "--spec"; $"the feature of {name}" ] else []))
            let result = (JsonNode.Parse(text.Substring(text.IndexOf '{', text.LastIndexOf '}' - text.IndexOf '{' + 1))).AsObject()
            match result["cards"] with
            | :? JsonArray as cards when cards.Count > 0 ->
                let keys =
                    [ for c in cards do
                          let key, role = string (c["key"]), string (c["role"])
                          if string (c["kind"]) = "gate" then
                              hook "prompt-submit" [ "prompt", JsonValue.Create "approve" ]
                              bash $"reins step done {name} {key} --verdict approve"
                              reins None [ "step"; "done"; name; key; "--verdict"; "approve" ] |> ignore
                          else
                              let desktop = c["dispatch"] |> Option.ofObj |> Option.bind (fun d -> Option.ofObj d["desktop"])
                              // spec 023: the card has a session of its own, which works with another model than it names
                              desktop |> Option.iter (fun d ->
                                  let prompt = string (d["arguments"].["prompt"])
                                  Assert.Contains($"this chat is the session of card {key}", hookOf cardChat "prompt-submit" [ "prompt", JsonValue.Create prompt ])
                                  hookOf cardChat "post-tool" [ "hook_event_name", JsonValue.Create "PostToolUse"; "tool_name", JsonValue.Create "Read"; "model", JsonValue.Create "claude-other-1" ] |> ignore)
                              if role = "requirements" then
                                  // what the hook after_specify does
                                  git folder [ "checkout"; "-q"; "-b"; "feat/" + name ] |> ignore
                                  write (at folder $"specs/{name}/spec.md") $"# {name}\n"
                                  write (at folder ".specify/feature.json") ("""{"feature_directory":"specs/NAME"}""".Replace("NAME", name))
                                  handoff key [ $"specs/{name}/spec.md" ]
                              elif role = "implement" then
                                  let files = [ for r in [ "shop-api"; "shop-web" ] -> $"{r}/src/{name}.txt" ]
                                  for f in files do write (at folder f) $"by {name}\n"
                                  handoff key files
                              else handoff key []
                              let said = reins None [ "step"; "done"; name; key ]
                              if desktop.IsSome then Assert.Contains("its session worked with claude-other-1", said)
                          key ]
                go (steps @ keys)
            | _ ->
                Assert.Equal("completed", string (result["status"]))
                steps
        go []

    /// A workspace with two repos and the files of `reins`, everything committed.
    let private installed (ok: string -> string list -> string) (ws: string) (listed: bool) =
        for r in [ "shop-api"; "shop-web" ] do makeRepo (at ws r)
        write (at ws ".gitignore") "/shop-api/\n/shop-web/\n_code_agent/\n"
        git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
        ok ws [ "install"; "--host"; "claude" ] |> ignore
        ok ws [ "recommend"; "--packs"; "dotnet-minimal"; "--hosts"; "claude"; "--tracker"; "none"; "--test"; "true"; "--build"; "true" ] |> ignore
        ok ws [ "apply" ] |> ignore
        if listed then for r in [ "shop-api"; "shop-web" ] do ok ws [ "repos"; "add"; r ] |> ignore
        let manifest = (Settings.tryParseObject (Repos.manifestPath ws)).Value
        manifest["status"] <- JsonValue.Create "ready"
        write (Repos.manifestPath ws) (manifest.ToJsonString())
        commitAll ws "reins"

    /// Third review, major 1: from the first answer in a worktree the host made to a card, and never with --accept-protected.
    [<RealToolsTheory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    let ``FR-024: in a worktree the host made the way that is named leads to a card`` (listed: bool) =
        let top = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "worktrees-host-" + Guid.NewGuid().ToString("N"))).FullName)
        let ws, state, host = Path.Combine(top, "my shop"), Path.Combine(top, "state"), Path.Combine(top, "by the host")
        let run (folder: string) (args: string list) = start state folder None args |> ended
        let ok (folder: string) (args: string list) = match run folder args with 0, text -> text | code, text -> failwith $"""reins {String.Join(' ', args)} exited with {code}: {text}"""
        try
            installed ok ws listed
            ok ws [ "tools"; "check"; "--lane"; "micro" ] |> ignore
            git ws [ "worktree"; "add"; "-q"; "-b"; "host"; host ] |> ignore
            newSession host "s1"
            let next = [ "step"; "next"; "s1"; "--spec"; "one" ]
            if listed then
                let code, text = run host next
                Assert.Equal(1, code)
                Assert.Contains("reins worktree add", text)
                ok host [ "worktree"; "add"; "s1" ] |> ignore
                Assert.Contains("implement", play state host "s1")
                Assert.True(File.Exists(at host "shop-api/src/s1.txt"))
            else
                Assert.Contains("cards", ok host next)
                let code, text = run host [ "worktree"; "add"; "s1" ]
                Assert.Equal(1, code)
                Assert.Contains("reins step close s1", text)
                Assert.Contains("cards", ok host [ "step"; "next"; "s1" ])
                ok host [ "step"; "close"; "s1" ] |> ignore
                ok host [ "worktree"; "add"; "s1" ] |> ignore
                Assert.Contains("cards", ok host next)
        finally
            TestHelpers.deleteTree top

    [<RealToolsFact>]
    let ``spec 023: a card in a session of its own from the start to the end, and a new run puts what is known of it away`` () =
        let top = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sessions-e2e-" + Guid.NewGuid().ToString("N"))).FullName)
        let ws, state = Path.Combine(top, "my shop"), Path.Combine(top, "state")
        let ok (args: string list) = match start state ws None args |> ended with 0, text -> text | code, text -> failwith $"""reins {String.Join(' ', args)} exited with {code}: {text}"""
        try
            installed (fun _ args -> ok args) ws true
            let manifest = (Settings.tryParseObject (Repos.manifestPath ws)).Value
            let orchestration = match manifest["orchestration"] with :? JsonObject as o -> o | _ -> (let o = JsonObject() in manifest["orchestration"] <- o; o)
            orchestration["run_in"] <- JsonNode.Parse """{"implement":"session"}"""
            orchestration["models"] <- JsonNode.Parse """{"claude":{"simple":"claude-asked-1","strong":"claude-asked-1"}}"""
            write (Repos.manifestPath ws) (manifest.ToJsonString())
            ok [ "apply" ] |> ignore
            commitAll ws "a card in a session"
            newSession ws "s1"
            ok [ "tools"; "check"; "--lane"; "micro" ] |> ignore
            let known (pattern: string) = Directory.GetFiles(state, pattern, SearchOption.AllDirectories) |> Array.toList
            let records () = known "*.json" |> List.filter (fun f -> (Path.GetDirectoryName f |> string |> Path.GetFileName) = "steps")
            Assert.Contains("implement", play state ws "s1")
            Assert.NotEmpty(records ())
            Assert.Single(known cardChat) |> ignore
            // the next run of the same session
            Assert.Contains("cards", ok [ "step"; "next"; "s1"; "--spec"; "more" ])
            Assert.Empty(records ())
            Assert.Single(known cardChat) |> ignore
            Assert.Contains("is an ordinary one again", ok [ "step"; "forget"; "--chat"; cardChat ])
            Assert.Empty(known cardChat)
            // the tool check asks for the version, and nothing else asks a host anything
            Assert.Empty(known "*-was-started" |> List.collect (File.ReadAllLines >> Array.toList) |> List.filter (fun l -> not (l.StartsWith "--version")))
        finally
            TestHelpers.deleteTree top

    [<RealToolsFact>]
    let ``SC-006 and SC-007: a second session is refused, and two sessions in two copies run side by side`` () =
        let top = PathSafety.realPath (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "worktrees-e2e-" + Guid.NewGuid().ToString("N"))).FullName)
        let ws, state = Path.Combine(top, "my shop"), Path.Combine(top, "state")
        let run (folder: string) (args: string list) = start state folder None args |> ended
        let ok (folder: string) (args: string list) = match run folder args with 0, text -> text | code, text -> failwith $"""reins {String.Join(' ', args)} exited with {code}: {text}"""
        try
            installed ok ws true

            // SC-007: the first session has its first card, and the second is refused before anything is written
            for s in [ "s0"; "s00"; "s1"; "s2" ] do newSession ws s
            ok ws [ "tools"; "check"; "--lane"; "micro" ] |> ignore
            // two at the same moment: one gets the folder
            let raced = [ "s0"; "s00" ] |> List.map (fun s -> s, start state ws None [ "step"; "next"; s; "--spec"; "zero" ]) |> List.map (fun (s, p) -> s, ended p)
            let first = match raced |> List.filter (fun (_, (code, _)) -> code = 0) with [ s, _ ] -> s | _ -> failwith $"{raced}"
            Assert.Single(Directory.GetDirectories(at ws ".specify/workflows/runs")) |> ignore
            let before = git ws [ "status"; "--porcelain"; "--ignored" ], Directory.GetFiles(at ws "_code_agent/s1"), Directory.GetDirectories(at ws ".specify/workflows/runs")
            let code, text = run ws [ "step"; "next"; "s1"; "--spec"; "one" ]
            Assert.Equal(1, code)
            Assert.Contains($"session '{first}'", text)
            Assert.Contains("run reins worktree add s1", text)
            Assert.Equal(before, (git ws [ "status"; "--porcelain"; "--ignored" ], Directory.GetFiles(at ws "_code_agent/s1"), Directory.GetDirectories(at ws ".specify/workflows/runs")))

            // SC-006: the way it names works, for two sessions at the same time
            for s in [ "s1"; "s2" ] do Assert.Contains("open a new chat in that folder", ok ws [ "worktree"; "add"; s ])
            let copy (s: string) = copyOf ws s
            let played = [ "s1"; "s2" ] |> List.map (fun s -> Threading.Tasks.Task.Run(fun () -> play state (copy s) s))
            for p in played do Assert.Contains("implement", p.GetAwaiter().GetResult())
            for (mine, other) in [ "s1", "s2"; "s2", "s1" ] do
                Assert.Equal("feat/" + mine, branchOf (copy mine))
                Assert.Contains("specs/" + mine, File.ReadAllText(at (copy mine) ".specify/feature.json"))
                ok (copy mine) [ "review"; "open"; mine ] |> ignore
                let package = String.Join("\n", Directory.GetFiles(at (copy mine) $"_code_agent/{mine}", "diff.patch", SearchOption.AllDirectories) |> Array.map File.ReadAllText)
                for r in [ "shop-api"; "shop-web" ] do
                    Assert.Equal(mine, branchOf (at (copy mine) r))
                    Assert.Contains($"{r}/src/{mine}.txt", package)
                    Assert.False(File.Exists(at (copy mine) $"{r}/src/{other}.txt"))
                Assert.DoesNotContain(other + ".txt", package)
                // the checks of an installed copy are clean too: the secret hook lies in the main repository
                let verify = ok (copy mine) [ "verify" ]
                Assert.DoesNotContain("WARN secret", verify)
                // FR-028: an apply there registers no second workspace
                ok (copy mine) [ "apply" ] |> ignore
                let known = File.ReadAllText(Path.Combine(state, "workspace-registry.json"))
                Assert.Contains("my shop", known)
                Assert.DoesNotContain("my shop.sessions", known)
            for s in [ "s1"; "s2" ] do
                Assert.Contains("uncommitted work", snd (run ws [ "worktree"; "remove"; s ]))
                for r in [ "."; "shop-api"; "shop-web" ] do commitAll (at (copy s) r) ("work of " + s)
                Assert.Contains("OK copy removed", ok ws [ "worktree"; "remove"; s ])
            Assert.False(Directory.Exists(ws + ".sessions"))
            // the human's answers outlive the copies
            let answered = fst (GateRecords.readAll ws) |> List.map (fun d -> d.Session) |> Set.ofList
            Assert.Equal<Set<string>>(set [ "s1"; "s2" ], answered)
            for s in [ "s1"; "s2" ] do
                Assert.True(File.Exists(at ws $"_code_agent/{s}/runs/implement/run.json"))
                Assert.Contains($"refs/heads/feat/{s} ", branchesOf ws)
                for r in [ "shop-api"; "shop-web" ] do Assert.Contains($"refs/heads/{s} ", branchesOf (at ws r))
            Assert.Equal("main", branchOf ws)
        finally
            TestHelpers.deleteTree top
