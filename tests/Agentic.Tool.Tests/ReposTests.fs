module Agentic.Tool.Tests.ReposTests

// Spec 021 step 1 (FR-001 to FR-004, FR-018): the repo table of a workspace, on real temporary git repositories.

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private git (dir: string) (args: string list) =
    let psi = ProcessStartInfo("git")
    psi.WorkingDirectory <- dir
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    for a in args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    p.StandardOutput.ReadToEnd() |> ignore
    p.WaitForExit()
    if p.ExitCode <> 0 then failwithf "git %s failed: %s" (String.Join(' ', args)) err.Result

let private at (root: string) (rel: string) = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

/// A git repository on branch main with one commit.
let private makeRepo (dir: string) =
    Directory.CreateDirectory dir |> ignore
    git dir [ "init"; "-q"; "-b"; "main" ]
    git dir [ "config"; "user.email"; "test@example.com" ]
    git dir [ "config"; "user.name"; "test" ]
    git dir [ "config"; "commit.gpgsign"; "false" ]
    git dir [ "config"; "core.autocrlf"; "false" ]
    // else a commit starts it, and it goes on in the background while a test looks at the files
    git dir [ "config"; "maintenance.auto"; "false" ]
    git dir [ "config"; "gc.auto"; "0" ]
    write (Path.Combine(dir, "src", "a.txt")) "one\n"
    git dir [ "add"; "-A" ]
    git dir [ "commit"; "-q"; "-m"; "first" ]

let private withFolder (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "repos-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root
    finally TestHelpers.deleteTree root

let private manifest (repos: string) = "{\"project\": {\"name\": \"shop\"}, \"workspace\": {\"repos\": " + repos + "}}"
let private setManifest (root: string) (text: string) = write (Repos.manifestPath root) text

/// A workspace without git of its own, with the repositories shop-api and shop-web and an empty table.
let private withWorkspace (f: string -> unit) =
    withFolder (fun root ->
        makeRepo (at root "shop-api")
        makeRepo (at root "shop-web")
        setManifest root "{\"project\": {\"name\": \"shop\"}}"
        f root)

let private repo (id: string) (path: string) : Repos.Repo =
    { Id = id; Path = path; Role = None; Packs = []; Build = None; Test = None; Format = None; DependsOn = []; TargetBranch = None }

let private skipped (path: string) (reason: Repos.SkipReason) : Repos.Skipped = { Path = path; Reason = reason }

let private cli (root: string) (args: string list) : int * string * string =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Repos.runCli root out err args
    code, out.ToString(), err.ToString()

let private messages (ps: Repos.Problem list) = ps |> List.map (fun p -> p.Message)
let private object' (text: string) = JsonNode.Parse(text).AsObject()
let private has (part: string) (items: string list) = Assert.Contains(items, fun (m: string) -> m.Contains(part, StringComparison.Ordinal))

/// A directory link where the machine may make one (Windows needs a privilege for it).
let private tryLink (link: string) (target: string) =
    try
        Directory.CreateSymbolicLink(link, target) |> ignore
        true
    with :? IOException | :? UnauthorizedAccessException when OperatingSystem.IsWindows() -> false

// ---------------------------------------------------------------------------
// Reading
// ---------------------------------------------------------------------------

[<Fact>]
let ``no table is an empty list and no problem`` () =
    for text in [ "{}"; "{\"workspace\": {}}"; "{\"workspace\": {\"repos\": []}}"; "{\"workspace\": null}" ] do
        let t = Repos.parse (object' text)
        Assert.Empty t.Repos
        Assert.Empty t.Problems
    withFolder (fun root -> Assert.Equal(Repos.parse (object' "{}"), Repos.load root))

[<Fact>]
let ``every field of an entry is read`` () =
    let t =
        Repos.parse (object' (manifest """[{"id": "shop-web", "path": "./apps\\shop-web/", "role": "Storefront", "packs": ["node-typescript"], "build": "npm run build",
          "test": "npm test", "format": "npm run format", "depends_on": ["shop-api"], "target_branch": "develop", "note": "kept"}]"""))
    Assert.Empty t.Problems
    let expected: Repos.Repo =
        { Id = "shop-web"; Path = "apps/shop-web"; Role = Some "Storefront"; Packs = [ "node-typescript" ]; Build = Some "npm run build"
          Test = Some "npm test"; Format = Some "npm run format"; DependsOn = [ "shop-api" ]; TargetBranch = Some "develop" }
    Assert.Equal<Repos.Repo list>([ expected ], t.Repos)

[<Fact>]
let ``a bad entry is a problem, the others are kept`` () =
    let t =
        Repos.parse (object' (manifest """["x", {"path": "a"}, {"id": "b"}, {"id": "c", "path": ""}, {"id": "d", "path": 4},
          {"id": "e", "path": "e", "packs": "one", "build": 3, "depends_on": ["f", 1]}, {"id": "g", "id": "g", "path": "g"}, {"id": "ok", "path": "ok"}]"""))
    Assert.Equal<string list>([ "e"; "ok" ], t.Repos |> List.map (fun r -> r.Id))
    let m = messages t.Problems
    has "workspace.repos[0] must be an object" m
    has "workspace.repos[1]: id is missing" m
    has "repo 'b': path is missing" m
    has "repo 'c': path is missing" m
    has "repo 'd': path must be a string" m
    has "repo 'e': packs must be a list" m
    has "repo 'e': build must be a string" m
    has "repo 'e': depends_on must hold strings only" m
    has "workspace.repos[6]" m
    Assert.Contains(t.Problems, fun p -> p.Repo = Some "e")
    has "workspace.repos must be a list" (messages (Repos.parse (object' (manifest "{}"))).Problems)
    has "workspace must be an object" (messages (Repos.parse (object' "{\"workspace\": 1}")).Problems)

// ---------------------------------------------------------------------------
// Validation
// ---------------------------------------------------------------------------

[<Fact>]
let ``ids are short, safe in a URL and unique`` () =
    for id in [ "shop-api"; "a"; "7"; String('a', 40) ] do Assert.True(Repos.isValidId id, id)
    for id in [ ""; "."; ".."; "-a"; "Shop"; "a/b"; "a b"; "a.b"; "a\n"; "a%2f"; String('a', 41) ] do Assert.False(Repos.isValidId id, id)
    withWorkspace (fun root ->
        let m = Repos.validate root [ repo "x" "shop-api"; repo "x" "shop-web"; repo "Not Ok" "shop-api" ] |> messages
        has "repo 'x': the id is used by 2 repos" m
        has "repo 'Not Ok': the id must be" m
        has "path 'shop-api' is already listed as 'x'" m)

[<Fact>]
let ``a path is relative, inside the workspace and an own folder`` () =
    for p in [ "/etc"; "\\srv\\x"; "C:\\work"; "C:work"; "~/x"; "../x"; "a/../../x"; "a\\..\\b"; "."; "./"; ""; " "; "a\nb" ] do
        Assert.True((Repos.pathProblem p).IsSome, p)
    for p in [ "shop-api"; "./shop-api/"; "services\\shop-api"; "a..b/c"; ".hidden" ] do Assert.Equal(None, Repos.pathProblem p)

[<Fact>]
let ``valid repos have no problem; missing, plain, file, nested and linked paths each have one`` () =
    withWorkspace (fun root ->
        Assert.Empty(Repos.validate root [ repo "shop-api" "shop-api"; repo "shop-web" "shop-web" ])
        Directory.CreateDirectory(at root "plain") |> ignore
        write (at root "file.txt") "x"
        makeRepo (at root "shop-api/vendor/lib")
        let one path = Repos.validate root [ repo "shop-api" "shop-api"; repo "x" path ]
        for (path, part) in
            [ "gone", "does not exist"
              "plain", "is not a git repository"
              "file.txt", "is a file"
              "shop-api/vendor/lib", "is inside the listed repo 'shop-api'"
              "../x", "leaves the workspace" ] do
            let ps = one path
            has part (messages ps)
            Assert.All(ps, fun p -> Assert.Equal(Some "x", p.Repo))
        git (at root "shop-web") [ "worktree"; "add"; "-q"; at root "shop-web-feature" ]
        has "is a linked worktree" (messages (one "shop-web-feature"))
        Assert.True((Repos.gitState (at root "shop-web-feature")).IsOk)
        // an empty .git folder is no repository
        Directory.CreateDirectory(at root "plain/.git") |> ignore
        has "is not a git repository" (messages (one "plain"))
        if tryLink (at root "link-in") (at root "shop-web") then
            has "is a link to a place inside the workspace" (messages (one "link-in"))
            makeRepo (at root "real/deep")
            Directory.CreateSymbolicLink(at root "via", at root "real") |> ignore
            has "goes through the link 'via'" (messages (one "via/deep"))
        withFolder (fun outside ->
            makeRepo (at outside "billing")
            // decision D6: a link to a repository outside the workspace may be listed
            if tryLink (at root "link-out") (at outside "billing") then Assert.Empty(one "link-out")))

[<Fact>]
let ``D6 a listed link leads to the main folder of a repository outside the workspace, and to one of its own`` () =
    withFolder (fun top ->
        let root, old = at top "ws", at top "old"
        makeRepo (at old "shop-api")
        makeRepo (at old "shop-api/vendor/lib")
        makeRepo (at old "whole")
        git (at old "shop-api") [ "worktree"; "add"; "-q"; at old "feature" ]
        git (at old "whole") [ "-c"; "protocol.file.allow=always"; "submodule"; "--quiet"; "add"; at old "shop-api"; "sub" ]
        Directory.CreateDirectory(at old "plain") |> ignore
        write (at old "file.txt") "x"
        setManifest root "{\"project\": {\"name\": \"shop\"}}"
        makeRepo top
        if tryLink (at root "api") (at old "shop-api") then
            let link (name: string) (target: string) = Directory.CreateSymbolicLink(at root name, target) |> ignore
            let of' (entries: (string * string) list) = Repos.validate root [ for id, path in entries -> repo id path ]
            Assert.Empty(of' [ "api", "api" ])
            link "gone" (at old "nowhere")
            link "loop" (at root "loop")
            link "feature" (at old "feature")
            link "sub" (at old "whole/sub")
            link "plain" (at old "plain")
            link "above" top
            link "same" (at old "shop-api")
            link "lib" (at old "shop-api/vendor/lib")
            link "hop" (at root "same")
            File.CreateSymbolicLink(at root "file", at old "file.txt") |> ignore
            for name, part in
                [ "gone", "which does not exist"
                  "loop", "leads in a circle"
                  "feature", "to a linked worktree"
                  "sub", "to a submodule"
                  "plain", "which is not a git repository"
                  "file", "to a file"
                  "above", "the workspace lies in that folder" ] do
                has part (messages (of' [ name, name ]))
            has "goes through the link 'api'" (messages (of' [ "x", "api/vendor/lib" ]))
            // over another link it is the same folder
            for other in [ "same"; "hop" ] do has "is a link to the folder that is listed as 'api'" (messages (of' [ "api", "api"; "x", other ]))
            for order in [ [ "api", "api"; "lib", "lib" ]; [ "lib", "lib"; "api", "api" ] ] do
                has "path 'lib' is a link to a folder inside the listed repo 'api'" (messages (of' order))
            let id (path: string) = Repos.repoOf root [ repo "api" "api" ] path |> Option.map (fun r -> r.Id)
            Assert.Equal(Some "api", id "api/src/a.txt")
            Assert.Equal(Some "api", id (at old "shop-api/src/new.txt"))
            Assert.Equal(Some "api", id (PathSafety.realPath (at old "shop-api")))
            Assert.Equal(None, id (at old "shop-api-v2/x"))
            Assert.Equal(None, id (at old "whole/src/a.txt")))

[<Fact>]
let ``D6 detect, add and list show a link and where it leads, and add keeps its path`` () =
    withWorkspace (fun root ->
        withFolder (fun outside ->
            makeRepo (at outside "billing")
            let real = PathSafety.onDiskCase (PathSafety.realPath (at outside "billing"))
            if tryLink (at root "billing") (at outside "billing") then
                Directory.CreateSymbolicLink(at root "zbilling", at outside "billing") |> ignore
                let d = Repos.detect root
                Assert.Equal<string list>([ "billing"; "shop-api"; "shop-web" ], d.Found)
                Assert.Equal<(string * string) list>([ "billing", real ], Map.toList d.Links)
                Assert.Equal<Repos.Skipped list>([ skipped "zbilling" Repos.Link ], d.Skipped)
                Assert.Contains($"- billing (a link to {real}): not listed", (let _, out, _ = cli root [ "detect" ] in out))
                let found = object' (let _, out, _ = cli root [ "detect"; "--json" ] in out)
                Assert.Contains(System.Text.Json.JsonSerializer.Serialize real, found.ToJsonString())
                let before = File.ReadAllText(Repos.manifestPath root)
                let code, _, err = cli root [ "add"; "billing"; "--hook" ]
                Assert.Equal(1, code)
                Assert.Contains("no hook in a linked repo", err)
                Assert.Equal(before, File.ReadAllText(Repos.manifestPath root))
                let code, out, err = cli root [ "add"; "billing"; "--id"; "billing" ]
                Assert.True((code = 0), err)
                Assert.Contains("while a card is out", out)
                Assert.Equal<string list>([ "billing" ], (Repos.load root).Repos |> List.map (fun r -> r.Path))
                Assert.Empty (Repos.load root).Problems
                Assert.Equal(1, (let code, _, _ = cli root [ "add"; "billing"; "--hook" ] in code))
                Assert.False(File.Exists(at outside "billing/.git/hooks/pre-commit"))
                let _, out, _ = cli root [ "list" ]
                Assert.Contains($"- billing (billing, a link to {real}): main ", out)
                Assert.Contains(System.Text.Json.JsonSerializer.Serialize real, (object' (let _, out, _ = cli root [ "list"; "--json" ] in out)).ToJsonString())
                // the other link to the same folder stays an alias when that one is listed
                Assert.Equal<string list>([ "shop-api"; "shop-web" ], Repos.unlisted root (Repos.listed root) (Repos.detect root))
                Assert.Equal(1, (let code, _, _ = cli root [ "add"; "zbilling" ] in code))))

[<Fact>]
let ``depends_on names known ids and has no cycle`` () =
    withWorkspace (fun root ->
        makeRepo (at root "shop-lib")
        let r id deps = { repo id id with DependsOn = deps }
        Assert.Empty(Repos.validate root [ r "shop-web" [ "shop-api"; "shop-lib" ]; r "shop-api" [ "shop-lib" ]; r "shop-lib" [] ])
        has "depends_on names 'nope'" (messages (Repos.validate root [ r "shop-api" [ "nope" ] ]))
        has "cycle: shop-api -> shop-api" (messages (Repos.validate root [ r "shop-api" [ "shop-api" ] ]))
        let cyclic = Repos.validate root [ r "shop-web" [ "shop-api" ]; r "shop-api" [ "shop-lib" ]; r "shop-lib" [ "shop-api" ] ]
        // the repo that only leads into the cycle is not in it
        Assert.Equal<string option list>([ Some "shop-api"; Some "shop-lib" ], cyclic |> List.map (fun p -> p.Repo))
        has "cycle: shop-api -> shop-lib -> shop-api" (messages cyclic))

// ---------------------------------------------------------------------------
// Detection
// ---------------------------------------------------------------------------

[<Fact>]
let ``detect finds repos below the root and names what it skips`` () =
    withWorkspace (fun root ->
        makeRepo (at root "services/billing")
        makeRepo (at root "shop-api/vendor/inner") // inside a repo found: not searched
        makeRepo (at root "node_modules/pkg")
        makeRepo (at root ".claude/worktrees/x")
        makeRepo (at root "a/b/c/d/e/too-deep")
        Directory.CreateDirectory(at root "empty/.git") |> ignore
        write (at root "stale/.git") "gitdir: ../nowhere/.git/worktrees/stale\n"
        git (at root "shop-api") [ "worktree"; "add"; "-q"; at root "shop-api-feature" ]
        git (at root "shop-web") [ "-c"; "protocol.file.allow=always"; "submodule"; "--quiet"; "add"; at root "services/billing"; "libs/billing" ]
        let linked = tryLink (at root "zlink") (at root "shop-web")
        let d = Repos.detect root
        Assert.Equal<string list>([ "services/billing"; "shop-api"; "shop-web" ], d.Found)
        let expected: Repos.Skipped list =
            [ skipped ".claude" Repos.IgnoredFolder
              skipped "node_modules" Repos.IgnoredFolder
              skipped "shop-api-feature" Repos.LinkedWorktree
              skipped "shop-web/libs/billing" Repos.Submodule
              skipped "stale" Repos.BrokenRepository
              if linked then skipped "zlink" Repos.Link ]
        Assert.Equal<Repos.Skipped list>(expected, d.Skipped))

[<Fact>]
let ``a submodule of the workspace's own repository is skipped, but can be listed and is reported when it is not`` () =
    withFolder (fun root ->
        makeRepo root
        withFolder (fun outside ->
            makeRepo (at outside "shop-api")
            git root [ "-c"; "protocol.file.allow=always"; "submodule"; "--quiet"; "add"; at outside "shop-api"; "shop-api" ]
            let d = Repos.detect root
            Assert.Empty d.Found
            Assert.Equal<Repos.Skipped list>([ skipped "shop-api" Repos.Submodule ], d.Skipped)
            Assert.Equal<string list>([ "shop-api" ], Repos.unlisted root [] d)
            Assert.Empty(Repos.validate root [ repo "shop-api" "shop-api" ])
            Assert.Empty(Repos.unlisted root [ repo "shop-api" "shop-api" ] d)))

[<Fact>]
let ``proposed ids are valid and unique`` () =
    Assert.Equal("shop-api", Repos.suggestId [] "services/Shop.Api")
    Assert.Equal("services-api", Repos.suggestId [ "api" ] "services/api")
    Assert.Equal("api-2", Repos.suggestId [ "api"; "services-api" ] "services/api")
    for p in [ "___"; String('x', 90); "a/" + String('-', 50) ] do Assert.True(Repos.isValidId (Repos.suggestId [] p), p)

// ---------------------------------------------------------------------------
// File path to repo
// ---------------------------------------------------------------------------

[<Fact>]
let ``a file belongs to the repo with the longest matching path, at segment boundaries`` () =
    withFolder (fun root ->
        let repos = [ repo "api" "api"; repo "api-v2" "api-v2"; repo "web" "apps/web" ]
        let id (path: string) = Repos.repoOf root repos path |> Option.map (fun r -> r.Id)
        Assert.Equal(Some "api", id "api/src/Orders.cs")
        Assert.Equal(Some "api", id "./api/src/**/*.cs")
        Assert.Equal(Some "api", id "api")
        Assert.Equal(Some "api-v2", id "api-v2/x")
        Assert.Equal(Some "web", id "apps\\web\\src\\a.ts")
        Assert.Equal(Some "web", id "api/../apps/web/a.ts")
        for p in [ "apps/a.ts"; "apiary/x"; "specs/001/spec.md"; ""; "../api/x"; "." ] do Assert.Equal(None, id p)
        Assert.Equal(Some "api", id (at root "api/new/file.cs"))
        Assert.Equal(None, id (at root "api-v3/x"))
        Assert.Equal(None, id (Path.Combine(Path.GetTempPath(), "api", "x")))
        // two overlapping entries (refused by validate): the longest wins
        Assert.Equal(Some "inner", Repos.repoOf root [ repo "outer" "api"; repo "inner" "api/libs" ] "api/libs/x" |> Option.map (fun r -> r.Id))
        let ignoresCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        Assert.Equal((if ignoresCase then Some "api" else None), id "API/x"))

[<Fact>]
let ``an absolute path through a link to the workspace is matched`` () =
    withFolder (fun root ->
        Directory.CreateDirectory(at root "real/api") |> ignore
        if tryLink (at root "alias") (at root "real") then
            let id (r: string) (p: string) = Repos.repoOf r [ repo "api" "api" ] p |> Option.map (fun x -> x.Id)
            Assert.Equal(Some "api", id (at root "real") (at root "alias/api/new.cs"))
            Assert.Equal(Some "api", id (at root "alias") (at root "real/api/new.cs")))

// ---------------------------------------------------------------------------
// Git state
// ---------------------------------------------------------------------------

let private stateOf (dir: string) =
    match Repos.gitState dir with
    | Ok s -> s
    | Error e -> failwith e

[<Fact>]
let ``git state: branch, commit and changed files`` () =
    withFolder (fun root ->
        let dir = at root "shop-api"
        makeRepo dir
        let clean = stateOf dir
        Assert.Equal(Some "main", clean.Branch)
        Assert.Equal(Some 7, clean.Head |> Option.map String.length)
        Assert.Equal(0, clean.ChangedFiles)
        write (at dir ".gitignore") "out/\n"
        write (at dir "out/x") "x"
        write (at dir "new/one.txt") "1"
        write (at dir "new/two.txt") "2"
        git dir [ "mv"; "src/a.txt"; "src/b.txt" ]
        // .gitignore, two new files and one rename
        Assert.Equal(4, (stateOf dir).ChangedFiles)
        git dir [ "checkout"; "-q"; "--detach" ]
        Assert.Equal(None, (stateOf dir).Branch)
        let fresh = at root "fresh"
        Directory.CreateDirectory fresh |> ignore
        git fresh [ "init"; "-q"; "-b"; "main" ]
        let s = stateOf fresh
        Assert.Equal((Some "main", None, 0), (s.Branch, s.Head, s.ChangedFiles)))

[<Fact>]
let ``git state is never that of a parent repository, and a slow git is stopped`` () =
    withFolder (fun root ->
        makeRepo root
        let error (dir: string) = match Repos.gitState dir with Error e -> e | Ok s -> failwithf "unexpected state %A" s
        Directory.CreateDirectory(at root "plain") |> ignore
        Assert.Contains("not a git repository", error (at root "plain"))
        Assert.Contains("does not exist", error (at root "gone"))
        // a .git folder that looks like a repository but is none: git itself would walk up to the parent
        write (at root "broken/.git/HEAD") "ref: refs/heads/main\n"
        Assert.Contains("not a git repository", error (at root "broken"))
        // a git that never ends in time: the real one can be done before even a limit of 0 ms is looked at
        let slowly (f: unit -> unit) =
            if OperatingSystem.IsWindows() then f ()
            else
                let slow = at root "slow/git"
                write slow "#!/bin/sh\nexec sleep 30\n"
                TestHelpers.makeProgram slow
                Repos.withGit (Some slow) (2, 50) f
        slowly (fun () ->
            match Repos.gitStateWithin (if OperatingSystem.IsWindows() then 0 else 200) root with
            | Error e -> Assert.Contains("took too long", e)
            | Ok _ -> failwith "expected a timeout"))

// ---------------------------------------------------------------------------
// add, remove, list
// ---------------------------------------------------------------------------

[<Fact>]
let ``add and remove change workspace.repos only`` () =
    withWorkspace (fun root ->
        let before = "{\"zeta\": {\"b\": 1, \"a\": [1, 2]}, \"workspace\": {\"note\": \"mine\", \"repos\": [{\"id\": \"shop-api\", \"path\": \"shop-api\", \"extra\": {\"k\": true}}]}, \"alpha\": \"a && b\", \"packs\": [\"node-typescript\"]}"
        setManifest root before
        let code, out, err = cli root [ "add"; "shop-web/"; "--role"; "Storefront"; "--packs"; "node-typescript, generic"; "--test"; "npm test"; "--depends-on"; "shop-api"; "--target-branch"; "develop" ]
        Assert.Equal(0, code)
        // 021 FR-009: written all the same, and the pack that is not installed is named
        Assert.StartsWith("WARN repo 'shop-web': pack 'generic' is not installed in the workspace", err)
        Assert.DoesNotContain("node-typescript", err)
        Assert.Contains("added repo 'shop-web'", out)
        let after = object' (File.ReadAllText(Repos.manifestPath root))
        Assert.Equal<string list>([ "zeta"; "workspace"; "alpha"; "packs" ], after |> Seq.map (fun kv -> kv.Key) |> Seq.toList)
        let entry = after["workspace"].["repos"].[1]
        let expected = """{"id": "shop-web", "path": "shop-web", "role": "Storefront", "packs": ["node-typescript", "generic"], "test": "npm test", "depends_on": ["shop-api"], "target_branch": "develop"}"""
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse expected, entry), entry.ToJsonString())
        // refused while shop-web depends on it
        let bytes = File.ReadAllBytes(Repos.manifestPath root)
        let code, _, err = cli root [ "remove"; "shop-api" ]
        Assert.Equal(1, code)
        Assert.Contains("depends_on of shop-web", err)
        Assert.Equal<byte[]>(bytes, File.ReadAllBytes(Repos.manifestPath root))
        let code, _, _ = cli root [ "remove"; "shop-web" ]
        Assert.Equal(0, code)
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse before, JsonNode.Parse(File.ReadAllText(Repos.manifestPath root))))
        Assert.True(Directory.Exists(at root "shop-web")))

[<Fact>]
let ``add stores the path as the folder is spelled on disk`` () =
    withWorkspace (fun root ->
        if Directory.Exists(at root "SHOP-api") then // a case-insensitive file system
            match Repos.add root (repo "shop-api" "SHOP-api") with
            | Ok r -> Assert.Equal("shop-api", r.Path)
            | Error e -> failwith e)

[<Fact>]
let ``add refuses invalid input and writes nothing`` () =
    withWorkspace (fun root ->
        Directory.CreateDirectory(at root "plain") |> ignore
        Assert.Equal(0, (let c, _, _ = cli root [ "add"; "shop-api" ] in c))
        let bytes = File.ReadAllBytes(Repos.manifestPath root)
        for (args, code, part) in
            [ [ "add"; "gone" ], 1, "does not exist"
              [ "add"; "plain" ], 1, "is not a git repository"
              [ "add"; "../x" ], 1, "leaves the workspace"
              [ "add"; at root "shop-web" ], 1, "is absolute"
              [ "add"; "." ], 1, "is the workspace itself"
              [ "add"; "shop-api"; "--id"; "again" ], 1, "already listed as 'shop-api'"
              [ "add"; "shop-web"; "--id"; "shop-api" ], 1, "the id is used by 2 repos"
              [ "add"; "shop-web"; "--id"; "Shop/Web" ], 1, "the id must be"
              [ "add"; "shop-web"; "--depends-on"; "nope" ], 1, "depends_on names 'nope'"
              [ "add"; "shop-web"; "--role"; "a\nb" ], 1, "one line"
              [ "remove"; "nope" ], 1, "no repo 'nope' in the table (listed: shop-api)"
              [ "add" ], 2, "needs the path"
              [ "add"; "shop-web"; "--role" ], 2, "missing value for --role"
              [ "add"; "shop-web"; "--json" ], 2, "does not take --json"
              [ "list"; "--id"; "x" ], 2, "does not take --id"
              [ "list"; "--what" ], 2, "unknown argument --what"
              [ "what" ], 2, "usage:"
              [], 2, "usage:" ] do
            let c, _, err = cli root args
            Assert.Equal(code, c)
            Assert.Contains(part, err)
        Assert.Equal<byte[]>(bytes, File.ReadAllBytes(Repos.manifestPath root)))

[<Fact>]
let ``add needs a readable manifest and is not stopped by an older broken entry`` () =
    withWorkspace (fun root ->
        setManifest root (manifest """[{"id": "gone", "path": "gone"}]""")
        let code, _, err = cli root [ "add"; "shop-api"; "--test"; "make test" ]
        Assert.Equal((0, ""), (code, err))
        // adding the other half of a cycle is refused
        setManifest root (manifest """[{"id": "shop-api", "path": "shop-api", "depends_on": ["shop-web"]}]""")
        let code, _, err = cli root [ "add"; "shop-web"; "--depends-on"; "shop-api" ]
        Assert.Equal(1, code)
        Assert.Contains("cycle", err)
        setManifest root (manifest "{}")
        Assert.Contains("is not a list", (let _, _, e = cli root [ "add"; "shop-api" ] in e))
        setManifest root "not json"
        Assert.Contains("pipeline.manifest.json cannot be read (line 1: ", (let _, _, e = cli root [ "add"; "shop-api" ] in e))
        File.Delete(Repos.manifestPath root)
        Assert.Equal(1, (let c, _, _ = cli root [ "add"; "shop-api" ] in c))
        Assert.False(File.Exists(Repos.manifestPath root)))

[<Fact>]
let ``list and detect print what the dashboard and the setup skill read`` () =
    withWorkspace (fun root ->
        setManifest root (manifest """[{"id": "shop-api", "path": "shop-api", "role": "Orders", "test": "make test"}, {"id": "gone", "path": "gone", "test": "make test"}, 5]""")
        write (at root "shop-api/new.txt") "x"
        let code, out, _ = cli root [ "list"; "--json" ]
        Assert.Equal(0, code)
        let o = object' out
        let api = o["repos"].[0]
        Assert.Equal("main", api["git"].["branch"].GetValue<string>())
        Assert.Equal(1, api["git"].["changed_files"].GetValue<int>())
        Assert.Equal(0, api["problems"].AsArray().Count)
        Assert.Null(o["repos"].[1].["git"])
        Assert.Contains("does not exist", o["repos"].[1].["problems"].[0].GetValue<string>())
        Assert.Equal(1, o["problems"].AsArray().Count)
        let _, out, err = cli root [ "list" ]
        Assert.Contains("- shop-api (shop-api): main ", out)
        Assert.Contains("1 changed file(s); Orders", out)
        Assert.Contains("WARN repo 'gone'", err)
        let _, out, _ = cli root [ "detect"; "--json" ]
        let found = object' out
        let rows = found["repos"].AsArray() |> Seq.map (fun r -> r["id"].GetValue<string>(), r["listed"].GetValue<bool>()) |> Seq.toList
        Assert.Equal<(string * bool) list>([ "shop-api", true; "shop-web", false ], rows)
        let _, out, _ = cli root [ "detect" ]
        Assert.Contains("reins repos add shop-web --id shop-web", out))

// ---------------------------------------------------------------------------
// FR-003, verify, update, wrong workspace
// ---------------------------------------------------------------------------

/// Every file below `dir` with its content hash, `.git` included.
let private fingerprint (dir: string) =
    Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
    |> Array.sort
    |> Array.map (fun f -> Path.GetRelativePath(dir, f), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f)))

[<Fact>]
let ``no command writes into a repo`` () =
    withWorkspace (fun root ->
        // a touched file: a plain `git status` would refresh the index
        File.SetLastWriteTimeUtc(at root "shop-api/src/a.txt", DateTime.UtcNow.AddMinutes 5.0)
        let shot () = [ "shop-api"; "shop-web" ] |> List.map (fun r -> fingerprint (at root r))
        let before = shot ()
        for args in [ [ "detect" ]; [ "add"; "shop-api"; "--test"; "make test" ]; [ "add"; "shop-web"; "--depends-on"; "shop-api"; "--test"; "make test" ]; [ "list" ]; [ "list"; "--json" ]; [ "remove"; "shop-web" ] ] do
            let code, _, err = cli root args
            Assert.Equal((0, ""), (code, err))
        Verify.repoFindings root |> ignore
        Assert.Equal<(string * string)[] list>(before, shot ()))

[<Fact>]
let ``verify fails on a bad entry and warns on an unlisted repository, only with a table`` () =
    withWorkspace (fun root ->
        Assert.Contains("repos", Verify.implementedChecks)
        Assert.Empty(Verify.repoFindings root)
        setManifest root (manifest "[]")
        Assert.Empty(Verify.repoFindings root)
        setManifest root (manifest """[{"id": "shop-api", "path": "shop-api", "test": "make test"}]""")
        let warned = Verify.repoFindings root
        Assert.Equal<Verify.Severity list>([ Verify.Pass; Verify.Warn ], warned |> List.map (fun f -> f.Severity))
        Assert.Contains("git repository shop-web is not in the repo table", warned[1].Message)
        setManifest root (manifest """[{"id": "shop-api", "path": "shop-api", "test": "make test"}, {"id": "shop-web", "path": "shop-web", "test": "make test"}]""")
        Assert.Equal<Verify.Severity list>([ Verify.Pass ], Verify.repoFindings root |> List.map (fun f -> f.Severity))
        Directory.CreateDirectory(at root "plain") |> ignore
        setManifest root (manifest """[{"id": "a", "path": "gone", "test": "make test"}, {"id": "b", "path": "plain", "test": "make test"}, {"id": "c", "path": "../x", "test": "make test"}, {"id": "shop-api", "path": "shop-api", "test": "make test"}, {"id": "shop-web", "path": "shop-web", "test": "make test"}]""")
        let failed = Verify.repoFindings root
        Assert.All(failed, fun f -> Assert.Equal(Verify.Fail, f.Severity))
        Assert.Equal(3, failed.Length))

[<Fact>]
let ``update keeps the table when the manifest is written again from the template`` () =
    withWorkspace (fun root ->
        let table = """[{"id": "shop-api", "path": "shop-api", "role": "Orders"}]"""
        setManifest root (manifest table)
        let backup = Settings.snapshot root
        setManifest root "{\"project\": {\"name\": \"REPLACE_ME\"}, \"packs\": []}"
        Settings.enforce root backup |> ignore
        let after = object' (File.ReadAllText(Repos.manifestPath root))
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse table, after["workspace"].["repos"])))

[<Fact>]
let ``the wrong-workspace check does not flag a listed repo, by path or by its remote`` () =
    withWorkspace (fun root ->
        git (at root "shop-web") [ "remote"; "add"; "origin"; "https://github.com/acme/shop-web.git" ]
        setManifest root (manifest """[{"id": "shop-api", "path": "shop-api"}, {"id": "shop-web", "path": "shop-web"}]""")
        let hits (message: string) =
            Workspace.check (Workspace.facts root (Workspace.buildCard root)) message
            |> Workspace.withoutListedRepos root
            |> List.map (fun h -> h.Token)
        Assert.Empty(hits ("look at " + at root "shop-api/src/a.txt" + " please"))
        Assert.Empty(hits "see https://github.com/acme/shop-web/blob/main/src/a.txt")
        Assert.Equal<string list>([ "acme/billing" ], hits "see https://github.com/acme/billing/pull/3 and https://github.com/Acme/shop-web/pull/4")
        withFolder (fun outside ->
            makeRepo (at outside "billing")
            Assert.Single(hits ("look at " + at outside "billing/src/a.txt" + " please")) |> ignore)
        // the hook itself raises no notice
        let text = Workspace.promptSubmit root "see https://github.com/acme/shop-web/pull/4" true DateTime.UtcNow
        Assert.DoesNotContain("WRONG-WORKSPACE?", text)
        Assert.False(Workspace.noticePending root)
        // not listed any more: flagged as before
        setManifest root (manifest "[]")
        Assert.Equal<string list>([ "acme/shop-web" ], hits "see https://github.com/acme/shop-web/pull/4"))

[<Fact>]
let ``without --target the verb works on the workspace above the current folder`` () =
    withWorkspace (fun root ->
        Assert.Equal<string list>([ "repos"; "list"; "--target"; root ], Runs.withDefaultTarget (at root "shop-api/src") [ "repos"; "list" ])
        Assert.True((Help.tryFind "repos").IsSome)
        Assert.True((Setup.answersOf "repos").IsSome))
