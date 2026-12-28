module Agentic.Tool.Tests.LinkedReposTests

// Spec 021 D6: a listed repo may be a link to a repository outside the workspace. The checks of a card, the hooks, the review and
// the session copies see it as they see a folder. Real temporary repositories; gitleaks is the fake of RepoChecksTests.fs.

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

/// A directory link where the machine may make one (Windows needs a privilege for it).
let private tryLink (link: string) (target: string) : bool =
    try
        Directory.CreateSymbolicLink(link, target) |> ignore
        true
    with :? IOException | :? UnauthorizedAccessException when OperatingSystem.IsWindows() -> false

let private relink (link: string) (target: string) =
    Directory.Delete link
    Assert.True(tryLink link target)

/// The folder of the older setup, next to the workspace: shop-api and billing lie there.
let private oldOf (ws: string) = at (Path.GetDirectoryName ws) "old"

/// The workspace of RepoChecksTests, whose shop-api is a link into the folder of an older setup. `f` gets the workspace and the
/// real folder of the repo, as git names it.
let private linkedIn (kind: Root) (f: string -> string -> unit) =
    workspaceWith kind table "" true (fun ws ->
        let old = oldOf ws
        Directory.CreateDirectory old |> ignore
        Directory.Move(at ws "shop-api", at old "shop-api")
        makeRepo (at old "billing")
        if tryLink (at ws "shop-api") (at old "shop-api") then f ws (PathSafety.realPath (at old "shop-api")))

let private rejected (r: Steps.DoneResult) (part: string) =
    Assert.Equal("rejected", r.State)
    has part r.Reasons

let private kindOf (name: string) = if name = "ignores" then Ignores else NoGit

let private hook (event: string) (cwd: string) (tool: string) (input: (string * string) list) : Hooks.HookResult =
    let given = JsonObject()
    for k, v in input do given[k] <- JsonValue.Create v
    let o = JsonObject()
    o["tool_name"] <- JsonValue.Create tool
    o["cwd"] <- JsonValue.Create cwd
    o["tool_input"] <- given
    Hooks.handleIn 60_000 event (o.ToJsonString()) DateTime.UtcNow

// ---------------------------------------------------------------------------
// The checks of a card
// ---------------------------------------------------------------------------

module Card =
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("nogit")>]
    let ``D6 a card in a linked repo: a clean change is accepted, a secret and a file outside the declared set are refused`` (kind: string) =
        linkedIn (kindOf kind) (fun ws real ->
            dispatch ws
            write (at real "src/new.txt") "fine\n"
            write (at ws "shop-api/src/a.txt") "one\ntwo\n"
            accepted (finish ws))
        linkedIn (kindOf kind) (fun ws real ->
            dispatch ws
            write (at real "src/new.txt") $"key = {secret}\n"
            write (at real "src/a.txt") $"one\nkey = {secret}\n"
            write (at real "src/gone.txt") $"key = {secret}\n"
            commitAll real "two"
            File.Delete(at real "src/gone.txt")
            commitAll real "three"
            write (at real "src/late.txt") $"key = {secret}\n"
            write (at real "other.txt") "x\n"
            let r = finish ws
            for part in
                [ "secret_detected: shop-api/src/late.txt:1"; "secret_detected: shop-api/src/new.txt:1"; "secret_detected: shop-api/src/a.txt:2"
                  "shop-api/src/gone.txt"; "file_outside_declared_set: shop-api/other.txt" ] do
                rejected r part)

    [<Fact>]
    let ``D6 the files of a linked repo are scanned, and never dropped as files outside the workspace`` () =
        linkedIn Ignores (fun ws real ->
            write (at real "src/key.txt") $"key = {secret}\n"
            match Secrets.scanFiles fakeGitleaks (Some "gitleaks") ws [ "shop-api/src/key.txt" ] (fun _ _ -> false) with
            | Secrets.Clean -> failwith "the file was dropped"
            | other -> Assert.Contains("shop-api/src/key.txt", $"%A{other}"))

    [<Fact>]
    let ``D6 a place in a linked repo is inside, one that a link in it leads out of is not`` () =
        linkedIn NoGit (fun ws real ->
            let out = Repos.escapes ws
            for p in [ "shop-api"; "shop-api/"; "shop-api/src/a.txt"; "shop-api/new/x.txt"; "shop-api/src/**"; "apps/web/src/a.txt"; "docs/x.md"; "*/src/**" ] do
                Assert.False(out p, p)
            Directory.CreateSymbolicLink(at real "src/out", at (oldOf ws) "billing") |> ignore
            Directory.CreateSymbolicLink(at real "src/back", at ws "docs") |> ignore
            Directory.CreateSymbolicLink(at real "src/same", at real "src") |> ignore
            Directory.CreateSymbolicLink(at ws "aside", at (oldOf ws) "billing") |> ignore
            let out = Repos.escapes ws
            for p in [ "shop-api/src/out/src/a.txt"; "shop-api/src/out/**"; "shop-api/src/back/notes.md"; "aside/src/a.txt"; "shop-api/../../x" ] do Assert.True(out p, p)
            Assert.False(out "shop-api/src/same/a.txt")
            let plain = Repos.plainPlace ws
            Assert.Equal(Some(at real (Path.Combine("src", "a.txt"))), plain "shop-api/src/a.txt")
            for p in [ "shop-api/src/out/src/a.txt"; "shop-api/src/same/a.txt"; "aside/src/a.txt" ] do Assert.Equal(None, plain p))

    [<Fact>]
    let ``D6 a link in a linked repo opens nothing to a card, also behind a wildcard, and one made by the card is refused`` () =
        for files in [ "shop-api/src/out/**"; "shop-api/src/**"; "apps/**"; "apps/*/src/**" ] do
            linkedIn NoGit (fun ws _ ->
                Directory.Move(at ws "apps/web", at (oldOf ws) "web")
                Assert.True(tryLink (at ws "apps/web") (at (oldOf ws) "web"))
                let repo = if files.StartsWith "apps" then "apps/web" else "shop-api"
                Directory.CreateSymbolicLink(at ws $"{repo}/src/out", at (oldOf ws) "billing") |> ignore
                setCards ws [ 1, [ files ] ]
                match nextOf ws None true with
                | Ok _ -> failwith $"the card went out: {files}"
                | Error e ->
                    Assert.Contains("declares a file that is refused", e)
                    // the link of the repo itself is not what has to go
                    Assert.True(e.Contains $"remove the link {repo}/src/out (", $"{files}: {e}"))
        // without such a link the wildcard is walked through the repo and is fine
        linkedIn NoGit (fun ws _ ->
            Directory.Move(at ws "apps/web", at (oldOf ws) "web")
            Assert.True(tryLink (at ws "apps/web") (at (oldOf ws) "web"))
            setCards ws [ 1, [ "apps/*/src/**" ] ]
            for files in [ "apps/**"; "*/src/**"; "shop-api" ] do Assert.Empty(Steps.declaredLinksOutside ws files)
            dispatch ws)
        linkedIn NoGit (fun ws real ->
            dispatch ws
            Directory.CreateSymbolicLink(at real "src/out", at (oldOf ws) "billing") |> ignore
            rejected (finish ws) "shop-api/src/out")

    [<Fact>]
    let ``D6 a declared path through a link inside the linked repo keeps the place of the repo in front`` () =
        linkedIn NoGit (fun ws real ->
            Directory.CreateSymbolicLink(at real "alias", at real "src") |> ignore
            Assert.Equal("shop-api/src/x.txt", RepoChecks.canonicalEntry ws "shop-api/alias/x.txt")
            Assert.Equal("shop-api/src/**", RepoChecks.canonicalEntry ws "shop-api/alias/**")
            Assert.Equal("shop-api/src/a.txt", RepoChecks.canonicalEntry ws "shop-api/src/a.txt"))

    [<Fact>]
    let ``D6 changed hooks and config of a linked repo are found, also a file the config includes from its real place`` () =
        linkedIn Ignores (fun ws real ->
            write (at (oldOf ws) "shared.cfg") "[user]\n\tname = x\n"
            git real [ "config"; "include.path"; "../../shared.cfg" ] |> ignore
            dispatch ws
            write (at real ".git/hooks/pre-commit") "#!/bin/sh\n"
            write (at (oldOf ws) "shared.cfg") "[core]\n\thooksPath = /elsewhere\n"
            let r = finish ws
            rejected r "protected_area_touched: shop-api/.git/hooks/pre-commit"
            has "shared.cfg" r.Reasons)

    [<Fact>]
    let ``D6 a linked repo that leads elsewhere at step done is refused`` () =
        let after (part: string) (step: string -> string -> unit) =
            linkedIn NoGit (fun ws real ->
                dispatch ws
                step ws real
                rejected (finish ws) part)
        after "it leads to" (fun ws _ -> relink (at ws "shop-api") (at (oldOf ws) "billing"))
        // the same commit in another folder is another folder
        after "it is no link to a folder now" (fun ws _ ->
            Directory.Delete(at ws "shop-api")
            makeRepo (at ws "shop-api"))
        after "it is no link to a folder now" (fun ws _ -> Directory.Delete(at ws "shop-api"))
        after "was taken out of the table" (fun ws _ -> setTable ws """[{"id":"web","path":"apps/web"}]""")
        // a folder that became a link
        workspaceWith NoGit table "" true (fun ws ->
            dispatch ws
            Directory.CreateDirectory(oldOf ws) |> ignore
            Directory.Move(at ws "shop-api", at (oldOf ws) "shop-api")
            if tryLink (at ws "shop-api") (at (oldOf ws) "shop-api") then rejected (finish ws) "it was none when the card was dispatched")

    [<Fact>]
    let ``D6 the baseline of an older build names no folder: a link is refused, a folder is judged as before`` () =
        let withoutFolder (ws: string) =
            let run = runOf ws card1
            for KeyValue(_, repo) in run.Extra["dispatch_baseline"].["repos"].AsObject() do repo.AsObject().Remove "real" |> ignore
            Runs.writeRun (Runs.sessionDir ws session) run
        linkedIn NoGit (fun ws _ ->
            dispatch ws
            withoutFolder ws
            rejected (finish ws) "it was none when the card was dispatched"
            // the way out
            Assert.True((nextOf ws (Some card1) false).IsOk)
            accepted (finish ws))
        workspaceWith NoGit table "" true (fun ws ->
            dispatch ws
            Assert.False((runOf ws card1).Extra["dispatch_baseline"].["repos"].["shop-api"].AsObject().ContainsKey "real")
            write (at ws "shop-api/src/new.txt") "x\n"
            accepted (finish ws))

    [<Fact>]
    let ``D6 a workspace that has the link itself in git works too`` () =
        linkedIn NoGit (fun ws real ->
            git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
            write (at ws ".gitignore") "_code_agent/\n.specify/\n/apps/web/\n"
            commitAll ws "workspace"
            Assert.StartsWith("120000", git ws [ "ls-files"; "-s"; "shop-api" ])
            dispatch ws
            write (at real "src/new.txt") "fine\n"
            accepted (finish ws))

// ---------------------------------------------------------------------------
// The hooks
// ---------------------------------------------------------------------------

module Hook =
    [<Fact>]
    let ``D6 an edit by the real path of a linked repo is judged like one through the link`` () =
        linkedIn Ignores (fun ws real ->
            dispatch ws
            for cwd in [ ws; at ws "shop-api" ] do
                for file in [ at ws "shop-api/src/a.txt"; at real "src/a.txt" ] do
                    let r = hook "pre-edit" cwd "Write" [ "file_path", file; "content", "x" ]
                    Assert.Equal(2, r.Code)
                    Assert.Contains("edit of tracked source shop-api/src/a.txt", r.Err)
                for file in [ at ws "shop-api/.git/hooks/pre-commit"; at real ".git/hooks/pre-commit" ] do
                    Assert.Equal(2, (hook "pre-edit" cwd "Write" [ "file_path", file; "content", "x" ]).Code)
                // new files, and a repository nobody listed
                for file in [ at real "src/new.txt"; at (oldOf ws) "billing/src/a.txt" ] do
                    Assert.Equal(0, (hook "pre-edit" cwd "Write" [ "file_path", file; "content", "x" ]).Code))

    [<Fact>]
    let ``D6 a shell in the real folder of a linked repo belongs to the workspace the chat was opened in`` () =
        linkedIn NoGit (fun ws real ->
            let same (a: string option) (b: string) = Assert.Equal(Some(PathSafety.realPath b), a |> Option.map PathSafety.realPath)
            same (Hooks.findProjectFrom (Some ws) (Some(at real "src"))) ws
            Assert.Equal(None, Hooks.findProjectFrom None (Some(at real "src")))
            Assert.Equal(None, Hooks.findProjectFrom (Some ws) (Some(at (oldOf ws) "billing")))
            // the older setup has an install of its own
            write (Repos.manifestPath (oldOf ws)) "{}"
            same (Hooks.findProjectFrom (Some ws) (Some(at real "src"))) ws
            same (Hooks.findProjectFrom (Some(oldOf ws)) (Some(at real "src"))) (oldOf ws)
            same (Hooks.findProjectFrom (Some ws) (Some(at (oldOf ws) "billing"))) (oldOf ws))

    [<Fact>]
    let ``D6 a tracked env file of a linked repo is readable, one that git does not know is not`` () =
        linkedIn NoGit (fun ws real ->
            write (at real ".env") "MODE=dev\n"
            let read (path: string) = Secrets.protectedReadOf Secrets.emptyConfig (Some ws) None path
            let both = [ at ws "shop-api/.env"; at real ".env" ]
            for p in both do Assert.True((read p).IsSome, p)
            git real [ "add"; "-f"; ".env" ] |> ignore
            for p in both do Assert.Equal(None, read p)
            write (at (oldOf ws) "billing/.env") "MODE=dev\n"
            git (at (oldOf ws) "billing") [ "add"; "-f"; ".env" ] |> ignore
            Assert.True((read (at (oldOf ws) "billing/.env")).IsSome))

    [<Fact>]
    let ``D6 the wrong-workspace check does not flag a path in a linked repo, by either name`` () =
        linkedIn NoGit (fun ws real ->
            let hits (path: string) =
                Workspace.check (Workspace.facts ws (Workspace.buildCard ws)) $"look at {path} please" |> Workspace.withoutListedRepos ws
            Assert.Empty(hits (at ws "shop-api/src/a.txt"))
            Assert.Empty(hits (at real "src/a.txt"))
            Assert.Single(hits (at (PathSafety.realPath (oldOf ws)) "billing/src/a.txt")) |> ignore)

// ---------------------------------------------------------------------------
// The review and what else reads the files
// ---------------------------------------------------------------------------

module Review =
    [<Fact>]
    let ``D6 the review package, the answer page and the drawings hold the files of a linked repo`` () =
        linkedIn Ignores (fun ws real ->
            dispatch ws
            write (at real "src/a.txt") "one\ntwo\n"
            commitAll real "work"
            write (at real "src/new.txt") "new\n"
            accepted (finish ws)
            let options: ReviewPackage.Options = { Base = None; Head = None; Task = None; Feature = None; TestFiles = []; MinorCap = None }
            let built = match ReviewPackage.buildWith Map.empty ws session DateTime.UtcNow options with Ok b -> b | Error e -> failwith e
            let diff, package = File.ReadAllText built.DiffFile, File.ReadAllText built.PackageFile
            Assert.Contains("+++ b/shop-api/src/a.txt", diff)
            Assert.Contains("+two", diff)
            Assert.Contains("+++ b/shop-api/src/new.txt", diff)
            // the link is no change of the workspace
            Assert.DoesNotContain("120000", diff)
            Assert.DoesNotContain("not in the table", package)
            Assert.Equal(2, (built.Round.Repos |> List.find (fun r -> r.Id = "shop-api")).Files)
            match ReviewStore.addFinding ws session 1 DateTime.UtcNow { Location = "shop-api/src/new.txt:1"; Severity = "major"; Claim = "c"; Evidence = "e"; Suggest = "s" } with
            | Ok f -> Assert.Equal("shop-api/src/new.txt", f.File)
            | Error e -> failwith $"{e}"
            match AnswerView.review ws session None with
            | Ok page -> Assert.Contains("shop-api/src/new.txt", page.ToJsonString())
            | Error(_, e) -> failwith e
            match ReviewStore.latestRound ws session with
            | Ok round ->
                Assert.Equal(None, ReviewShown.staleness ws session round |> Option.map (fun s -> $"%A{s}"))
                write (at real "src/new.txt") "newer\n"
                Assert.True((ReviewShown.staleness ws session round).IsSome)
            | Error e -> failwith e)

    [<Fact>]
    let ``D6 a gate record keeps the files of a linked repo that its text names, and none behind a link that leaves it`` () =
        linkedIn NoGit (fun ws real ->
            Directory.CreateSymbolicLink(at real "src/out", at (oldOf ws) "billing") |> ignore
            let seen = GateRecords.sawNamed ws "see shop-api/src/a.txt and shop-api/src/out/src/a.txt"
            Assert.Equal<string list>([ "shop-api/src/a.txt" ], seen |> List.map (fun s -> s.Ref)))

    [<Fact>]
    let ``D6 a changed file is found by its real path in a linked repo, and the link is no changed file`` () =
        linkedIn Ignores (fun ws real ->
            write (at real "src/a.txt") "two\n"
            let run (args: string list) =
                use out = new StringWriter()
                WayBack.runWith out out ws args |> ignore
                out.ToString()
            Assert.StartsWith("1 file\n", (run [ at real "src/a.txt" ]).ReplaceLineEndings "\n")
            Assert.Contains("1 file changed and not committed", run []))

// ---------------------------------------------------------------------------
// Session copies
// ---------------------------------------------------------------------------

module Copy =
    let private add (ws: string) = Worktree.add { Root = ws; Session = "one"; Branch = None; From = None } DateTime.UtcNow
    let private text (e: string list) = String.Join(" | ", e)
    let private copyOf (ws: string) = at (ws + ".sessions") "one"

    /// As a person has it: the link is ignored (`/shop-api/` in .gitignore names a folder only).
    let private readyIn (f: string -> string -> unit) =
        linkedIn Ignores (fun ws real ->
            write (at ws ".gitignore") "_code_agent/\n.specify/\n.agents/pipeline.home\n/shop-api\n/apps/web/\n"
            git ws [ "rm"; "-q"; "--cached"; ".agents/pipeline.home" ] |> ignore
            commitAll ws "ignore the link"
            f ws real)

    [<Fact>]
    let ``D6 a copy has a worktree of the linked repo in place of the link, and goes again`` () =
        readyIn (fun ws real ->
            match add ws with
            | Error e -> failwith (text e)
            | Ok _ ->
                let copy = at (copyOf ws) "shop-api"
                Assert.False(PathSafety.isLink copy)
                Assert.Equal(Repos.LinkedWorktreeFolder, Repos.gitFolder copy)
                Assert.Empty((Repos.load (copyOf ws)).Problems)
                Assert.Equal("one", git copy [ "branch"; "--show-current" ])
                // the older setup keeps its branch and its files
                Assert.Equal("main", git real [ "branch"; "--show-current" ])
                write (at copy "src/a.txt") "in the copy\n"
                Assert.Equal("one\n", File.ReadAllText(at real "src/a.txt"))
                git copy [ "checkout"; "-q"; "--"; "." ] |> ignore
                use out = new StringWriter()
                Assert.Equal(0, Worktree.runCli ws out out [ "list" ])
                Assert.Contains("one", out.ToString())
                match Worktree.removeWatched ignore { Workspace = ws; Session = "one"; DropIgnored = false; FolderGone = false } DateTime.UtcNow with
                | Error e -> failwith (text e)
                | Ok _ ->
                    Assert.False(Directory.Exists(copyOf ws))
                    Assert.True(PathSafety.isLink (at ws "shop-api"))
                    Assert.Single((git real [ "worktree"; "list"; "--porcelain" ]).Split '\n' |> Array.filter (fun l -> l.StartsWith "worktree ")) |> ignore
                    Assert.Equal("one\n", File.ReadAllText(at real "src/a.txt")))

    [<Fact>]
    let ``D6 a link that is committed in the workspace is refused before anything is made`` () =
        readyIn (fun ws real ->
            write (at ws ".gitignore") "_code_agent/\n.specify/\n.agents/pipeline.home\n/apps/web/\n"
            commitAll ws "the link too"
            match add ws with
            | Ok _ -> failwith "the copy was made"
            | Error e ->
                Assert.Contains("git rm --cached", text e)
                Assert.Contains("shop-api", text e)
                Assert.False(Directory.Exists(copyOf ws))
                Assert.Equal("", git real [ "branch"; "--list"; "one" ]))

    [<Fact>]
    let ``D6 in a copy a link at the place of a repo is refused, and the copy is not completed over it`` () =
        readyIn (fun ws real ->
            let copy = copyOf ws
            git ws [ "worktree"; "add"; "-q"; "-b"; "one"; copy ] |> ignore
            Assert.True(tryLink (at copy "shop-api") real)
            has "path 'shop-api' is a link and this folder is a copy of the workspace" (Repos.validate copy (Repos.listed copy) |> List.map (fun p -> p.Message))
            match Worktree.add { Root = copy; Session = "one"; Branch = None; From = None } DateTime.UtcNow with
            | Ok _ -> failwith "completed over a link"
            | Error e -> Assert.Contains("is a link", text e))
