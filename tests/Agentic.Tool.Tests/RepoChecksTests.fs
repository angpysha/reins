module Agentic.Tool.Tests.RepoChecksTests

// Spec 021 step 2 (FR-010 to FR-013, FR-016, SC-002, SC-003): the checks of `step next` and `step done` in a workspace
// that holds several git repositories. Real temporary repositories; the engine's files are written by the test and
// gitleaks is a fake that finds a marker word in the staged files and in the commits git lists for it.

open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.RunState

// ---------------------------------------------------------------------------
// Helpers (those that are not private are shared with RoutingTests.fs and WorktreeTests.fs)
// ---------------------------------------------------------------------------

let private runGit (env: (string * string) list) (dir: string) (args: string list) : int * string =
    let psi = ProcessStartInfo("git")
    psi.WorkingDirectory <- dir
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.StandardOutputEncoding <- Text.UTF8Encoding(false)
    for (k, v) in env do (if v = "" then psi.Environment.Remove k |> ignore else psi.Environment[k] <- v)
    for a in args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, (if p.ExitCode = 0 then out else err.Result)

/// The identity is given per command; no background work of git changes a repo behind a test.
let git (dir: string) (args: string list) : string =
    let fixedArgs =
        [ "-c"; "user.name=test"; "-c"; "user.email=test@example.com"; "-c"; "commit.gpgsign=false"; "-c"; "core.autocrlf=false"
          "-c"; "gc.auto=0"; "-c"; "maintenance.auto=false"; "-c"; "protocol.file.allow=always" ]
    match runGit [] dir (fixedArgs @ args) with
    | 0, out -> out.Trim()
    | _, err -> failwithf "git %s failed: %s" (String.Join(' ', args)) err

let at (root: string) (rel: string) = Path.Combine(root, rel)

let write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    // git for Windows hides a `.git` file, and a hidden file cannot be written over there
    if OperatingSystem.IsWindows() && File.Exists path then File.SetAttributes(path, FileAttributes.Normal)
    File.WriteAllText(path, text)

let commitAll (dir: string) (message: string) =
    git dir [ "add"; "-A" ] |> ignore
    git dir [ "commit"; "-q"; "-m"; message ] |> ignore

let private isExecutable (path: string) =
    not (OperatingSystem.IsWindows()) && File.GetUnixFileMode path &&& UnixFileMode.UserExecute <> UnixFileMode.None

let makeExecutable (path: string) =
    TestHelpers.makeProgram path

/// The files of a repository on branch main with one commit, made once: a copy is much cheaper than three git calls.
let private template : Lazy<(string * byte array * bool) list * string list> =
    lazy
        (let dir = Path.Combine(Path.GetTempPath(), "repo-template-" + Guid.NewGuid().ToString("N"))
         Directory.CreateDirectory dir |> ignore
         try
             git dir [ "init"; "-q"; "-b"; "main" ] |> ignore
             write (at dir "src/a.txt") "one\n"
             commitAll dir "first"
             let inside (p: string) = Path.GetRelativePath(dir, p)
             [ for f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories) -> inside f, File.ReadAllBytes f, isExecutable f ],
             [ for d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories) -> inside d ]
         finally
             TestHelpers.deleteTree dir)

let makeRepo (dir: string) =
    let files, folders = template.Value
    Directory.CreateDirectory dir |> ignore
    for d in folders do Directory.CreateDirectory(at dir d) |> ignore
    for (f, bytes, executable) in files do
        File.WriteAllBytes(at dir f, bytes)
        // git's examples of hooks: nobody starts them
        if executable then File.SetUnixFileMode(at dir f, File.GetUnixFileMode(at dir f) ||| UnixFileMode.UserExecute)

/// Every file and folder below `dir`, `.git` included, with content and time.
let fingerprint (dir: string) : string =
    use sha = SHA256.Create()
    let lines =
        Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories)
        |> Array.sort
        |> Array.map (fun f ->
            if Directory.Exists f then f
            else $"{f} {File.GetLastWriteTimeUtc(f).Ticks} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes f))}")
    Convert.ToHexString(sha.ComputeHash(Text.Encoding.UTF8.GetBytes(String.Join("\n", lines))))

/// The marker the fake gitleaks finds; no real rule knows it.
let secret = "FAKE-TOKEN-0001"

/// `gitleaks dir` over the staged files, `gitleaks git` over what `git log -p` prints for the same options.
let fakeGitleaks : Secrets.Runner =
    fun _exe args cwd env _timeout ->
        let after (name: string) = args |> List.tryFindIndex (fun a -> a = name) |> Option.map (fun i -> args[i + 1])
        let findings = JsonArray()
        let add (file: string) (line: int) (commit: string) =
            let o = JsonObject()
            o["File"] <- JsonValue.Create file
            o["StartLine"] <- JsonValue.Create line
            o["EndLine"] <- JsonValue.Create line
            o["RuleID"] <- JsonValue.Create "fake-token"
            o["Commit"] <- JsonValue.Create commit
            findings.Add o
        if args.Head = "dir" then
            for f in Directory.GetFiles(cwd, "*", SearchOption.AllDirectories) do
                File.ReadAllLines f |> Array.iteri (fun i l -> if l.Contains secret then add (Path.GetRelativePath(cwd, f).Replace('\\', '/')) (i + 1) "")
        else
            let what =
                match after "--log-opts" with
                | Some opts -> [ "log"; "-p"; "-U0"; "--format=commit %H" ] @ List.ofArray (opts.Split ' ')
                | None -> [ "diff"; "-U0"; "--staged" ]
            match runGit env cwd ([ "-c"; "core.quotepath=false" ] @ what) with
            // as the real one: a range git cannot read is reported as clean
            | code, _ when code <> 0 -> ()
            | _, out ->
                let mutable file, line, commit = "", 0, ""
                for l in out.Split '\n' do
                    if l.StartsWith "commit " then commit <- l.Substring 7
                    elif l.StartsWith "+++ " then file <- (let f = l.Substring(4).Trim('"', '\t') in if f.StartsWith "b/" then f.Substring 2 else f)
                    elif l.StartsWith "@@ " then line <- int ((l.Split('+')[1]).Split(',', ' ')[0])
                    elif l.StartsWith "+" then
                        if l.Contains secret then add file line commit
                        line <- line + 1
        write (after "--report-path").Value (findings.ToJsonString())
        if findings.Count = 0 then Some 0 else Some Secrets.findingsExit

type Root =
    /// The root has git and ignores the repos.
    | Ignores
    /// The root records the commits of the repos.
    | Gitlinks
    | NoGit

let private kindOf (name: string) = match name with "ignores" -> Ignores | "gitlinks" -> Gitlinks | _ -> NoGit

let session = "s1"
let table = """[{"id":"shop-api","path":"shop-api"},{"id":"web","path":"apps/web"}]"""

let manifestText (repos: string) =
    """{"host":"copilot","hosts":["copilot"],"project":{"name":"shop"}""" + (if repos = "" then "" else ",\"workspace\":{\"repos\":" + repos + "}") + "}"

let setTable (ws: string) (repos: string) = write (Repos.manifestPath ws) (manifestText repos)

/// Card stubs as the engine writes them, one per (item number, declared files); an extra card of the root stays open, so
/// the batch never ends and the engine is not called.
let setCards (ws: string) (cards: (int * string list) list) =
    let sdir = Runs.sessionDir ws session
    let all = if cards |> List.exists (fun (n, _) -> n = 9) then cards else cards @ [ 9, [ "docs/notes.md" ] ]
    for (n, files) in all do
        let o = JsonObject()
        o["key"] <- JsonValue.Create $"fan__impl__{n}"
        o["step_id"] <- JsonValue.Create $"fan:impl:{n}"
        o["role"] <- JsonValue.Create "implement"
        o["inside_fan_out"] <- JsonValue.Create true
        let item = JsonObject()
        item["id"] <- JsonValue.Create $"T00{n}"
        item["title"] <- JsonValue.Create "task"
        let fs = JsonArray()
        for f in files do fs.Add(JsonValue.Create f)
        item["files"] <- fs
        o["item"] <- item
        write (at sdir $"runs/fan__impl__{n}/card.json") (o.ToJsonString())
    let steps = String.Join(",", all |> List.map (fun (n, _) -> $"\"fan:impl:{n}\":{{\"type\":\"agent\",\"status\":\"paused\"}}"))
    write (at ws ".specify/workflows/runs/r1/state.json") ("""{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"fan","created_at":"2026-12-22T08:00:00Z","step_results":{""" + steps + "}}")

/// Stands in for `specify`, which a machine may not have, and does what it does with these workspaces: the items of their fan-out are
/// no list, so the run ends as failed, and nothing else changes.
let engineThatStops (project: string) (args: string list) : Result<string, string> =
    match args with
    | "workflow" :: "resume" :: run :: _ ->
        let file = at project $".specify/workflows/runs/{run}/state.json"
        let state = JsonNode.Parse(File.ReadAllText file).AsObject()
        state["status"] <- JsonValue.Create "failed"
        state["error"] <- JsonValue.Create "Fan-out step 'fan': 'items' must resolve to a list"
        File.WriteAllText(file, state.ToJsonString())
        Ok(state.ToJsonString())
    | _ -> failwith $"the engine of the tests knows no {args}"

/// A workspace with the repos shop-api and web, a session whose engine run waits at an implement batch, and its run lock.
let workspaceWith (kind: Root) (repos: string) (extraStep: string) (deliversCode: bool) (f: string -> unit) =
    let top = Path.Combine(Path.GetTempPath(), "repo-checks-" + Guid.NewGuid().ToString("N"))
    let ws = Path.Combine(top, "ws")
    Directory.CreateDirectory ws |> ignore
    try
        UsageLogs.withRoots { Claude = Path.Combine(top, "claude", "projects"); Copilot = Path.Combine(top, "copilot", "session-state") } (fun () -> Registry.withStateDirectory (Path.Combine(top, "state")) (fun () ->
            makeRepo (at ws "shop-api")
            makeRepo (at ws "apps/web")
            setTable ws repos
            write (at ws ".agents/pipeline.home") ws
            write (at ws ".agents/agents/developer.md") "developer\n"
            write (at ws ".agents/registry.json")
                ("""{"roles":{"implement":{"agent":"developer","layer":"core","path":".agents/agents/developer.md","tier":"simple"}},"lanes":[{"lane":"full","workflow":"wf","layer":"core","path":"x","when":"x","delivers_code":"""
                 + (if deliversCode then "true" else "false") + "}]}")
            write (at ws "docs/notes.md") "notes\n"
            let sdir = Runs.sessionDir ws session
            write (at sdir "state.json") """{"session":"s1","status":"in_progress","lane_status":"confirmed","flow":"full","workflow":{"id":"wf","run_id":"r1","status":"paused"}}"""
            write (at ws ".specify/workflows/runs/r1/workflow.yml")
                ("workflow:\n  id: wf\nsteps:\n  - id: fan\n    type: fan-out\n    step:\n      id: impl\n      type: agent\n      role: implement\n" + extraStep)
            write (at ws ".specify/workflows/runs/r1/inputs.json") """{"inputs":{}}"""
            setCards ws [ 1, [ "shop-api/src/**" ] ]
            if kind <> NoGit then
                git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
                write (at ws ".gitignore") ("_code_agent/\n.specify/\n" + (if kind = Ignores then "/shop-api/\n/apps/web/\n" else ""))
                commitAll ws "workspace"
            let lock: RunGuard.RunLock =
                { ProjectRoot = RunGuard.canonicalRoot ws; Session = session; RunId = "r1"; WorkflowId = "wf"; Status = "locked"; Reason = None
                  Hash = (RunGuard.fileHash (at ws ".specify/workflows/runs/r1/workflow.yml")).Value
                  Gates = []; Conditions = []; Ledger = []; CreatedAt = "2026-12-22T08:00:00Z"; Attest = RunGuard.attestNone; GateWords = []; OpenGates = []; AllowlistOwner = None; OtherCode = None }
            Assert.Equal(Ok(), RunGuard.write ws lock)
            // as the CLI runs: the tool's own writes are journaled
            PathSafety.withRoot ws (fun () ->
                Protected.install ()
                try Steps.withEngine engineThatStops (fun () -> f ws) finally PathSafety.setWriteObserver None)))
    finally
        TestHelpers.deleteTree top

let private workspace (kind: Root) (f: string -> unit) = workspaceWith kind table "" true f

let nextOptions (ws: string) (retry: string option) : Steps.NextOptions =
    { Project = ws; Session = session; Spec = None; Retry = retry; AcceptProtected = false; Fresh = false }

let nextOf (ws: string) (retry: string option) (acceptDirty: bool) : Result<string list, string> =
    match Steps.nextWith acceptDirty (nextOptions ws retry) DateTime.UtcNow with
    | Ok r -> Ok(r.Cards |> List.choose (fun c -> c["key"] |> Option.ofObj |> Option.map (fun k -> k.GetValue<string>())))
    | Error e -> Error e.Message

let card1 = "fan__impl__1"

let dispatch (ws: string) =
    match nextOf ws None false with
    | Ok keys -> Assert.Contains(card1, keys)
    | Error e -> failwith $"step next was refused: {e}"

let runOf (ws: string) (key: string) : Runs.Run =
    match Runs.tryReadRun (Runs.sessionDir ws session) key with
    | Some(Ok r) -> r
    | other -> failwith $"no run {key}: {other}"

let private handoff (ws: string) (key: string) (task: string) (artifacts: string) =
    write (Runs.handoffPath (Runs.sessionDir ws session) key)
        ("""{"task_id":"TASK","result":"done","summary":"did it","artifacts":[ARTS],"modules_loaded":[],"outputs":{}}""".Replace("TASK", task).Replace("ARTS", artifacts))

let doneWith (ws: string) (key: string) (artifacts: string) : Steps.DoneResult =
    handoff ws key ("T00" + key.Substring(key.Length - 1)) artifacts
    match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = key; Verdict = None } DateTime.UtcNow with
    | Ok r -> r
    | Error e -> failwith $"step done was refused without a record: {e.Message}"

let finish (ws: string) : Steps.DoneResult = doneWith ws card1 ""

/// As if the answers of the session were given in the engine run `run`: in the verdicts and in their records.
let answeredIn (run: string) (ws: string) =
    for file in Seq.append [ for n in ReviewStore.rounds ws session -> ReviewStore.verdictPath ws session n ] (Directory.GetFiles(GateRecords.recordsDir ws)) do
        if File.Exists file then
            let o = JsonNode.Parse(File.ReadAllText file).AsObject()
            o["engine_run"] <- JsonValue.Create run
            File.SetAttributes(file, FileAttributes.Normal)
            File.WriteAllText(file, o.ToJsonString())

let has (part: string) (reasons: string list) =
    Assert.True(reasons |> List.exists (fun r -> r.Contains(part, StringComparison.Ordinal)), $"""no reason holds '{part}': {String.Join(" | ", reasons)}""")

let hasNot (part: string) (reasons: string list) =
    Assert.False(reasons |> List.exists (fun r -> r.Contains(part, StringComparison.Ordinal)), $"""a reason holds '{part}': {String.Join(" | ", reasons)}""")

let accepted (r: Steps.DoneResult) = Assert.Equal<string list>([], r.Reasons)

/// The way out of every refusal that needs the human: a new baseline, then a clean `step done`.
let private retryAndFinish (ws: string) =
    match nextOf ws (Some card1) false with
    | Ok keys -> Assert.Contains(card1, keys)
    | Error e -> failwith $"--retry was refused: {e}"
    accepted (finish ws)

// ---------------------------------------------------------------------------
// SC-002 and SC-003 over the three kinds of root
// ---------------------------------------------------------------------------

module Matrix =
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``a clean step in its own repo is accepted, and no repo gets a file or a write`` (kind: string) =
        workspace (kindOf kind) (fun ws ->
            let web = at ws "apps/web"
            let api = at ws "shop-api"
            let before = fingerprint web, fingerprint api
            dispatch ws
            Assert.Equal(before, (fingerprint web, fingerprint api))
            write (at api "src/new.txt") "fine\n"
            write (at api "src/a.txt") "one\ntwo\n"
            let changed = fingerprint web, fingerprint api
            accepted (finish ws)
            Assert.Equal(changed, (fingerprint web, fingerprint api)))

    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``SC-002 a secret in a changed file, an untracked file or a new commit of either repo is refused`` (kind: string) =
        workspace (kindOf kind) (fun ws ->
            dispatch ws
            for repo in [ "shop-api"; "apps/web" ] do
                let dir = at ws repo
                // committed, and gone again from the files: only the history holds it
                write (at dir "src/b.txt") $"key = {secret}\n"
                commitAll dir "two"
                File.Delete(at dir "src/b.txt")
                commitAll dir "three"
                write (at dir "src/a.txt") $"one\nkey = {secret}\n"
                write (at dir "src/new.txt") $"key = {secret}\n"
            let r = finish ws
            Assert.Equal("rejected", r.State)
            for repo in [ "shop-api"; "apps/web" ] do
                has $"secret_detected: {repo}/src/a.txt:2 (fake-token)" r.Reasons
                has $"secret_detected: {repo}/src/new.txt:1 (fake-token)" r.Reasons
                has $"secret_detected: {repo}/src/b.txt:1 (fake-token, in commit " r.Reasons)

    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``SC-003 a change in the repo a card is not routed to is refused and named, by file or by commit`` (kind: string) =
        workspace (kindOf kind) (fun ws ->
            dispatch ws
            write (at ws "shop-api/src/new.txt") "mine\n"
            write (at ws "apps/web/src/committed.txt") "x\n"
            commitAll (at ws "apps/web") "two"
            write (at ws "apps/web/src/a.txt") "changed\n"
            let r = finish ws
            for file in [ "a.txt"; "committed.txt" ] do
                has $"file_outside_declared_set: apps/web/src/{file}" r.Reasons
            has "it is in repo 'web', and this card works in repo 'shop-api'" r.Reasons
            hasNot "file_outside_declared_set: shop-api" r.Reasons)

    [<Fact>]
    let ``a secret already committed at dispatch does not count, one on a changed line does`` () =
        workspace Ignores (fun ws ->
            let api = at ws "shop-api"
            write (at api "src/old.txt") $"known = {secret}\n"
            commitAll api "with an old finding"
            dispatch ws
            write (at api "src/old.txt") $"known = {secret}\nmore\n"
            accepted (finish ws))


// ---------------------------------------------------------------------------
// Repositories that are not listed (FR-012)
// ---------------------------------------------------------------------------

module Unlisted =
    /// A root with a submodule `lib` (its own commit, no table).
    let private withSubmodule (f: string -> unit) =
        workspaceWith Ignores "" "" true (fun ws ->
            let origin = at (Path.GetDirectoryName ws) "lib-origin"
            makeRepo origin
            git ws [ "submodule"; "add"; "-q"; origin; "lib" ] |> ignore
            commitAll ws "submodule"
            setCards ws [ 1, [ "lib/src/new.txt" ] ]
            f ws)

    [<Fact>]
    let ``FR-012 without a table: a submodule is read as a repo, not taken as one declared folder`` () =
        withSubmodule (fun ws ->
            dispatch ws
            // a clean one is in the baseline too: git status stops naming a submodule when the step breaks it
            Assert.True((RepoChecks.recorded (Some((runOf ws card1).Extra["dispatch_baseline"].AsObject()))).Value.ContainsKey "lib")
            write (at ws "lib/src/new.txt") "declared\n"
            write (at ws "lib/src/a.txt") $"one\nkey = {secret}\n"
            let r = finish ws
            has "secret_detected: lib/src/a.txt:2" r.Reasons
            has "file_outside_declared_set: lib/src/a.txt" r.Reasons
            hasNot "lib/src/new.txt" r.Reasons)
        withSubmodule (fun ws ->
            dispatch ws
            write (at ws "lib/src/new.txt") $"key = {secret}\n"
            commitAll (at ws "lib") "two"
            write (at ws "lib/src/new.txt") "clean now\n"
            commitAll (at ws "lib") "three"
            has "secret_detected: lib/src/new.txt:1 (fake-token, in commit " (finish ws).Reasons)
        withSubmodule (fun ws ->
            dispatch ws
            write (at ws "lib/src/new.txt") "declared\n"
            accepted (finish ws))

    [<Fact>]
    let ``a submodule that git status is told to ignore is seen all the same, and one dirty at dispatch has its own baseline`` () =
        withSubmodule (fun ws ->
            git ws [ "config"; "-f"; ".gitmodules"; "submodule.lib.ignore"; "all" ] |> ignore
            commitAll ws "ignore it"
            dispatch ws
            write (at ws "lib/src/a.txt") $"key = {secret}\n"
            has "secret_detected: lib/src/a.txt:1" (finish ws).Reasons)
        withSubmodule (fun ws ->
            write (at ws "lib/src/a.txt") "the human's change\n"
            dispatch ws
            Assert.Equal<string list>([ "lib" ], (RepoChecks.recorded (Some((runOf ws card1).Extra["dispatch_baseline"].AsObject()))).Value |> Map.toList |> List.map fst)
            write (at ws "lib/src/b.txt") "new\n"
            let r = finish ws
            has "file_outside_declared_set: lib/src/b.txt" r.Reasons
            hasNot "lib/src/a.txt" r.Reasons)

    [<Fact>]
    let ``an unlisted nested clone is scanned whole when the step made it, by its changes when it was there`` () =
        let origin (ws: string) =
            let o = at (Path.GetDirectoryName ws) "clone-origin"
            makeRepo o
            write (at o "deep/x.txt") $"key = {secret}\n"
            commitAll o "secret"
            o
        for repos in [ ""; table ] do
            workspaceWith Ignores repos "" true (fun ws ->
                let o = origin ws
                dispatch ws
                git ws [ "clone"; "-q"; o; "vendor/clone" ] |> ignore
                let r = finish ws
                has "secret_detected: vendor/clone/deep/x.txt:1" r.Reasons
                has "file_outside_declared_set: vendor/clone/src/a.txt" r.Reasons)
            workspaceWith Ignores repos "" true (fun ws ->
                git ws [ "clone"; "-q"; origin ws; "vendor/clone" ] |> ignore
                dispatch ws
                write (at ws "shop-api/src/new.txt") "x\n"
                accepted (finish ws))
            workspaceWith Ignores repos "" true (fun ws ->
                git ws [ "clone"; "-q"; origin ws; "vendor/clone" ] |> ignore
                dispatch ws
                write (at ws "vendor/clone/y.txt") $"key = {secret}\n"
                let r = finish ws
                has "secret_detected: vendor/clone/y.txt:1" r.Reasons
                hasNot "deep/x.txt" r.Reasons)

    [<Fact>]
    let ``under a root without a commit a clone that was there is judged by its changes, not as new`` () =
        for repos, touched in [ "", false; "", true; table, true ] do
            workspaceWith NoGit repos "" true (fun ws ->
                makeRepo (at ws "vendor/clone")
                write (at ws "vendor/clone/old.txt") $"key = {secret}\n"
                commitAll (at ws "vendor/clone") "an old finding"
                write (at ws ".gitignore") "_code_agent/\n.specify/\n/shop-api/\n/apps/web/\n"
                git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
                dispatch ws
                write (at ws "shop-api/src/new.txt") "x\n"
                if touched then write (at ws "vendor/clone/y.txt") $"key = {secret}\n"
                let r = finish ws
                hasNot "old.txt" r.Reasons
                if touched then has "secret_detected: vendor/clone/y.txt:1" r.Reasons else hasNot "vendor/clone" r.Reasons)

    [<Fact>]
    let ``a nested clone inside a listed repo is read too`` () =
        workspace Ignores (fun ws ->
            dispatch ws
            makeRepo (at ws "apps/web/tools/inner")
            write (at ws "apps/web/tools/inner/k.txt") $"key = {secret}\n"
            let r = finish ws
            has "secret_detected: apps/web/tools/inner/k.txt:1" r.Reasons
            has "file_outside_declared_set: apps/web/tools/inner/src/a.txt" r.Reasons)

    [<Fact>]
    let ``a handoff that names an unread git repository as artifact is refused`` () =
        workspaceWith Ignores "" "" true (fun ws ->
            dispatch ws
            // ignored by the root and in no table: git names it nowhere
            has "repository_not_read: shop-api" (doneWith ws card1 "\"shop-api\"").Reasons
            let run = runOf ws card1
            match Steps.secretScanWith fakeGitleaks (Some "gitleaks") ws (Runs.sessionDir ws session) card1 run [ "shop-api" ] with
            | Secrets.ScanFailed why -> Assert.Contains("git repository of its own", why)
            | other -> failwith $"a folder with a repository was reported as {other}")


// ---------------------------------------------------------------------------
// States of a repo
// ---------------------------------------------------------------------------

module States =
    [<Fact>]
    let ``a file dirty at dispatch counts only when its content changed again`` () =
        let dirty (step: string -> unit) (check: Steps.DoneResult -> unit) =
            workspace Ignores (fun ws ->
                write (at ws "apps/web/src/a.txt") "the human's change\n"
                write (at ws "apps/web/src/draft.txt") "draft\n"
                dispatch ws
                step (at ws "apps/web")
                check (finish ws))
        dirty ignore accepted
        dirty (fun web -> write (at web "src/a.txt") $"key = {secret}\n") (fun r ->
            has "file_outside_declared_set: apps/web/src/a.txt" r.Reasons
            has "secret_detected: apps/web/src/a.txt:1" r.Reasons
            hasNot "draft.txt" r.Reasons)
        // git does not track it: a log that grows is no change of the step, but what comes into it is scanned
        dirty (fun web -> File.AppendAllText(at web "src/draft.txt", "more\n")) accepted
        dirty (fun web -> File.AppendAllText(at web "src/draft.txt", secret + "\n")) (fun r ->
            has "secret_detected: apps/web/src/draft.txt:2" r.Reasons
            hasNot "file_outside_declared_set" r.Reasons)
        dirty (fun web -> File.Delete(at web "src/a.txt")) (fun r -> has "file_outside_declared_set: apps/web/src/a.txt" r.Reasons)
        // the human's untracked file that is gone cannot be brought back from git
        dirty (fun web -> File.Delete(at web "src/draft.txt")) (fun r -> has "file_outside_declared_set: apps/web/src/draft.txt" r.Reasons)

    [<Fact>]
    let ``a repo without a commit is a baseline: everything after it is new`` () =
        let unborn (step: string -> unit) (check: Steps.DoneResult -> unit) =
            workspaceWith NoGit """[{"id":"shop-api","path":"shop-api"},{"id":"fresh","path":"fresh"}]""" "" true (fun ws ->
                Directory.CreateDirectory(at ws "fresh") |> ignore
                git (at ws "fresh") [ "init"; "-q"; "-b"; "main" ] |> ignore
                dispatch ws
                step (at ws "fresh")
                check (finish ws))
        unborn ignore accepted
        unborn (fun d -> write (at d "k.txt") $"{secret}\n") (fun r -> has "secret_detected: fresh/k.txt:1" r.Reasons)
        unborn
            (fun d ->
                write (at d "k.txt") $"{secret}\n"
                commitAll d "one"
                write (at d "k.txt") "clean\n"
                commitAll d "two")
            (fun r ->
                has "secret_detected: fresh/k.txt:1 (fake-token, in commit " r.Reasons
                has "file_outside_declared_set: fresh/k.txt" r.Reasons)

    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``the shallow-fix signals read the changes inside a repo, and git writes nothing for it`` (kind: string) =
        workspace (kindOf kind) (fun ws ->
            let api = at ws "shop-api"
            write (at api "tests/ATests.cs") "Assert.Equal(1, x);\nvar kept = 1;\n"
            write (at api "tests/[b]Tests.cs") "Assert.Equal(2, x);\n"
            commitAll api "tests"
            dispatch ws
            write (at api "tests/ATests.cs") "var kept = 1;\n"
            commitAll api "weaker"
            write (at api "tests/[b]Tests.cs") "\n"
            write (at api "tests/CTests.cs") "[Fact(Skip = \"later\")]\n"
            let before = fingerprint api
            let run = runOf ws card1
            let diff = Steps.stepChanges ws run
            match Steps.judgedChanges diff with
            | Error e -> failwith e
            | Ok(files, untracked, _) ->
                let mine = files |> List.filter (fun f -> f.StartsWith "shop-api/")
                let changes, unread = Steps.shallowChanges ws (Steps.baselineOfRun run) diff.Nested mine untracked
                Assert.Empty unread
                Assert.Equal<string list>([ "shop-api/tests/ATests.cs"; "shop-api/tests/CTests.cs"; "shop-api/tests/[b]Tests.cs" ], changes |> List.map (fun c -> c.Path) |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
                let removed = changes |> List.collect (fun c -> c.Removed)
                Assert.Contains(removed, fun l -> $"{l}".Contains "Assert.Equal(1, x);")
                Assert.Contains(removed, fun l -> $"{l}".Contains "Assert.Equal(2, x);")
            Assert.Equal(before, fingerprint api))

    [<Fact>]
    let ``a HEAD moved to another branch: its commits are scanned, although the baseline is no ancestor`` () =
        workspace Ignores (fun ws ->
            let api = at ws "shop-api"
            git api [ "checkout"; "-q"; "-b"; "old" ] |> ignore
            git api [ "checkout"; "-q"; "main" ] |> ignore
            write (at api "src/c.txt") "c\n"
            commitAll api "ahead of old"
            dispatch ws
            git api [ "checkout"; "-q"; "old" ] |> ignore
            write (at api "src/d.txt") $"{secret}\n"
            commitAll api "secret"
            write (at api "src/d.txt") "clean\n"
            commitAll api "gone"
            has "secret_detected: shop-api/src/d.txt:1 (fake-token, in commit " (finish ws).Reasons)
        // an orphan branch without a commit: every file of the baseline is gone from HEAD
        workspace Ignores (fun ws ->
            dispatch ws
            git (at ws "apps/web") [ "checkout"; "-q"; "--orphan"; "empty" ] |> ignore
            has "file_outside_declared_set: apps/web/src/a.txt" (finish ws).Reasons)

    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``a repo that is gone, lost its .git or was replaced is refused, and the human's retry goes on`` (kind: string) =
        let broken (step: string -> unit) (reason: string) (repair: string -> unit) =
            workspace (kindOf kind) (fun ws ->
                dispatch ws
                step (at ws "apps/web")
                let r = finish ws
                has "repo_not_checked: repo 'web' (apps/web): " r.Reasons
                has reason r.Reasons
                Assert.Equal("rejected", r.State)
                Assert.StartsWith("next: stop and ask the human", r.Next)
                Assert.Contains($"reins step next {session} --retry {card1}", r.Next)
                repair (at ws "apps/web")
                retryAndFinish ws)
        broken
            (fun web -> TestHelpers.deleteTree web)
            "does not exist"
            (fun web ->
                // one line per area of the repo that is gone, not one per hook file
                let ws = Path.GetDirectoryName(Path.GetDirectoryName web)
                let events, _ = Journal.readAll (Runs.eventsPath (Runs.sessionDir ws session))
                let text = String.Join("\n", events |> List.map (fun e -> e.Payload.ToJsonString()))
                Assert.Contains("apps/web/.git/hooks/ (removed", text)
                Assert.DoesNotContain("pre-commit.sample", text)
                makeRepo web)
        broken (fun web -> TestHelpers.deleteTree (at web ".git")) "is not a git repository" (fun web -> git web [ "init"; "-q" ] |> ignore; commitAll web "again")
        broken
            (fun web ->
                TestHelpers.deleteTree (at web ".git")
                git web [ "init"; "-q"; "-b"; "main" ] |> ignore
                write (at web "other.txt") "another history\n"
                commitAll web "other")
            "does not contain the commit"
            ignore

    [<Fact>]
    let ``a retry is refused before it changes anything while a listed repo cannot be read`` () =
        workspace NoGit (fun ws ->
            dispatch ws
            TestHelpers.deleteTree (at ws "apps/web/.git")
            Assert.Equal("rejected", (finish ws).State)
            match nextOf ws (Some card1) false with
            | Error e ->
                Assert.Contains("repo 'web'", e)
                Assert.Contains("is not a git repository", e)
                Assert.Contains("reins repos remove <id>", e)
            | Ok _ -> failwith "expected a refusal"
            Assert.NotNull((runOf ws card1).Extra["dispatch_baseline"])
            // the other way out: the repo leaves the table
            setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
            Protected.writeBaseline ws session (Protected.take ws session DateTime.UtcNow) |> ignore
            match Steps.nextWith false { nextOptions ws (Some card1) with AcceptProtected = true } DateTime.UtcNow with
            | Ok _ -> accepted (finish ws)
            | Error e -> failwith e.Message)

    [<Fact>]
    let ``a card is not dispatched while a listed repo cannot be recorded, and nothing of it is written`` () =
        let refused (break': string -> unit) (reason: string) =
            workspace Ignores (fun ws ->
                break' ws
                match nextOf ws None false with
                | Error e ->
                    Assert.Contains("no card is dispatched", e)
                    Assert.Contains(reason, e)
                | Ok _ -> failwith "expected a refusal"
                Assert.True((Runs.tryReadRun (Runs.sessionDir ws session) card1).IsNone)
                Assert.False(File.Exists(at (Runs.sessionDir ws session) $"runs/{card1}/brief.md")))
        refused (fun ws -> TestHelpers.deleteTree (at ws "apps/web")) "does not exist"
        refused (fun ws -> TestHelpers.deleteTree (at ws "apps/web/.git")) "is not a git repository"
        // git's own failure: a .git folder that looks like one and is none
        refused
            (fun ws ->
                TestHelpers.deleteTree (at ws "apps/web/.git")
                write (at ws "apps/web/.git/HEAD") "ref: refs/heads/main\n")
            "git failed"
        refused (fun ws -> setTable ws """[{"id":"shop-api"}]""") "path is missing"

    [<Fact>]
    let ``a repo added while the card is out, or a card of an older build, is refused with a way out`` () =
        workspaceWith Ignores """[{"id":"shop-api","path":"shop-api"}]""" "" true (fun ws ->
            dispatch ws
            setTable ws table
            // the human's own edit of the manifest is not what this test is about
            Protected.dropPrint ws session "r1" card1
            Protected.ensurePrint ws session "r1" card1 (fun () -> Protected.take ws session DateTime.UtcNow) |> ignore
            write (at ws "apps/web/src/a.txt") $"{secret}\n"
            let r = finish ws
            has "repo_not_checked: repo 'web' (apps/web): no baseline was recorded" r.Reasons
            // issuing the card again as it is would never end
            match nextOf ws None false with
            | Error e -> Assert.Contains($"--retry {card1}", e)
            | Ok _ -> failwith "expected a refusal"
            git (at ws "apps/web") [ "checkout"; "-q"; "--"; "." ] |> ignore
            Protected.writeBaseline ws session (Protected.take ws session DateTime.UtcNow) |> ignore
            retryAndFinish ws)
        // the same card, still out: the retry works without a handoff
        workspace NoGit (fun ws ->
            dispatch ws
            let sdir = Runs.sessionDir ws session
            let run = runOf ws card1
            run.Extra["dispatch_baseline"].AsObject().Remove "repos" |> ignore
            Runs.writeRun sdir run
            Assert.Equal(Dispatched, run.State)
            match nextOf ws (Some card1) false with
            | Ok _ -> ()
            | Error e -> failwith e
            accepted (finish ws))

    [<Fact>]
    let ``a repo taken out of the table while the card is out is still checked`` () =
        workspace NoGit (fun ws ->
            dispatch ws
            setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
            write (at ws "apps/web/src/a.txt") $"{secret}\n"
            write (at ws "apps/web/.git/hooks/pre-commit") "#!/bin/sh\n"
            let r = finish ws
            has "secret_detected: apps/web/src/a.txt:1" r.Reasons
            has "file_outside_declared_set: apps/web/src/a.txt" r.Reasons
            has "protected_area_touched: apps/web/.git/hooks/pre-commit" r.Reasons)

    [<Fact>]
    let ``a re-issued card keeps the baseline of its repos when the root has no git`` () =
        workspace NoGit (fun ws ->
            dispatch ws
            write (at ws "apps/web/src/a.txt") "wrong repo\n"
            has "file_outside_declared_set: apps/web/src/a.txt" (finish ws).Reasons
            dispatch ws
            has "file_outside_declared_set: apps/web/src/a.txt" (finish ws).Reasons)


// ---------------------------------------------------------------------------
// Everything that works on the change set
// ---------------------------------------------------------------------------

module Consumers =
    [<Fact>]
    let ``parallel siblings in two repos: each answers for its own files`` () =
        workspace NoGit (fun ws ->
            setCards ws [ 1, [ "shop-api/src/" ]; 2, [ "apps/web/src/" ] ]
            dispatch ws
            write (at ws "shop-api/src/one.txt") "1\n"
            write (at ws "apps/web/src/two.txt") "2\n"
            accepted (finish ws)
            write (at ws "shop-api/other.txt") "nobody's\n"
            let r = doneWith ws "fan__impl__2" ""
            has "file_outside_declared_set: shop-api/other.txt" r.Reasons
            hasNot "one.txt" r.Reasons)

    [<Fact>]
    let ``a lane that delivers no code may not change a file in a repo, also when the root has no git`` () =
        workspaceWith NoGit table "" false (fun ws ->
            setCards ws [ 1, [] ]
            dispatch ws
            write (at ws "docs/notes.md") "more\n"
            write (at ws "shop-api/docs/x.md") "x\n"
            let r = finish ws
            has "non_code_lane_changed_file: shop-api/docs/x.md" r.Reasons
            hasNot "docs/notes.md" r.Reasons)

    [<Fact>]
    let ``a diagnose run may leave untracked notes in a repo but changes no tracked file`` () =
        workspace NoGit (fun ws ->
            dispatch ws
            let run = runOf ws card1
            write (at ws "apps/web/note.txt") "note\n"
            write (at ws "apps/web/src/a.txt") "changed\n"
            match Steps.judgedChanges (Steps.stepChanges ws run) with
            | Error e -> failwith e
            | Ok(files, untracked, rootSkipped) ->
                Assert.True rootSkipped.IsSome
                let reasons = Steps.diagnoseReasonsOf files untracked
                has "diagnose_changed_tracked_file: apps/web/src/a.txt" reasons
                hasNot "note.txt" reasons)

    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``links and hard links made in a repo are refused`` () =
        if not (OperatingSystem.IsWindows()) then
            workspace NoGit (fun ws ->
                dispatch ws
                File.CreateSymbolicLink(at ws "shop-api/src/link.txt", "a.txt") |> ignore
                use ln = Process.Start("ln", [ at ws "apps/web/src/a.txt"; at ws "shop-api/src/hard.txt" ])
                ln.WaitForExit()
                let r = finish ws
                has "changed_path_is_link: shop-api/src/link.txt" r.Reasons
                has "changed_path_hard_link: shop-api/src/hard.txt" r.Reasons)

    [<Fact>]
    let ``odd file names in a repo are seen, scanned and named`` () =
        workspace Ignores (fun ws ->
            let api = at ws "shop-api"
            let names =
                [ "src/with blank.txt"; "src/файл.txt"; "src/ends .d/x.txt" ]
                @ (if OperatingSystem.IsWindows() then [] else [ "src/quo\"te's.txt"; "src/line\nbreak.txt"; "src/[a]*.txt" ])
            dispatch ws
            for n in names do write (at api n) $"{secret}\n"
            let c = Steps.stepChanges ws (runOf ws card1)
            Assert.Equal<Set<string>>(names |> List.map (fun n -> "shop-api/" + n) |> Set.ofList, Set.ofList c.Nested.Files)
            let r = finish ws
            for n in names do has $"secret_detected: shop-api/{HandoffRules.oneLine n}:1" r.Reasons
            commitAll api "odd names"
            let after = Steps.stepChanges ws (runOf ws card1)
            Assert.Equal<Set<string>>(Set.ofList c.Nested.Files, Set.ofList after.Nested.Files))
        if not (OperatingSystem.IsWindows()) then
            workspace Ignores (fun ws ->
                dispatch ws
                write (at ws "shop-api/src/back\\slash.txt") $"{secret}\n"
                has "file_name_not_checkable: shop-api/src/back\\slash.txt" (finish ws).Reasons)

    [<Fact>]
    let ``replaced objects do not hide a change`` () =
        workspace NoGit (fun ws ->
            dispatch ws
            let web = at ws "apps/web"
            let old = git web [ "rev-parse"; "HEAD" ]
            write (at web "src/a.txt") "changed\n"
            commitAll web "two"
            git web [ "replace"; old; "HEAD" ] |> ignore
            has "file_outside_declared_set: apps/web/src/a.txt" (finish ws).Reasons)


// ---------------------------------------------------------------------------
// Protected areas and hooks
// ---------------------------------------------------------------------------

module ProtectedAndHooks =
    [<Fact>]
    let ``git hooks, config and info of a listed repo are protected, a repo listed later is no change`` () =
        workspace Ignores (fun ws ->
            dispatch ws
            write (at ws "apps/web/.git/hooks/pre-commit") "#!/bin/sh\n"
            write (at ws "shop-api/.git/info/exclude") "hidden.txt\n"
            git (at ws "shop-api") [ "config"; "core.hooksPath"; "/elsewhere" ] |> ignore
            let r = finish ws
            has "protected_area_touched: apps/web/.git/hooks/pre-commit (added" r.Reasons
            has "protected_area_touched: shop-api/.git/info/exclude (" r.Reasons
            has "protected_area_touched: shop-api/.git/config (changed" r.Reasons)
        workspaceWith Ignores """[{"id":"shop-api","path":"shop-api"}]""" "" true (fun ws ->
            let print = Protected.take ws session DateTime.UtcNow
            setTable ws table
            let entries, kept = Protected.walkFor ws Set.empty print
            let changes = Protected.violations session print entries Set.empty Set.empty Protected.emptyJournal (fun _ -> "?")
            Assert.Equal<string list>([ "pipeline.manifest.json" ], changes |> List.map fst)
            // the next baseline covers it
            Assert.Contains(kept, fun (e: Protected.Entry) -> e.Path = "apps/web/.git/config")
            // the marks of the covered roots survive the state file
            Assert.Equal(Some print, Protected.printOfJson (Protected.printToJson print)))

    [<Fact>]
    let ``the git directory of a listed submodule is protected where it lies`` () =
        workspaceWith Ignores "" "" true (fun ws ->
            let origin = at (Path.GetDirectoryName ws) "lib-origin"
            makeRepo origin
            git ws [ "submodule"; "add"; "-q"; origin; "lib" ] |> ignore
            commitAll ws "submodule"
            setTable ws """[{"id":"lib","path":"lib"}]"""
            setCards ws [ 1, [ "lib/src/" ] ]
            dispatch ws
            write (at ws ".git/modules/lib/hooks/pre-commit") "#!/bin/sh\n"
            write (at ws "lib/src/a.txt") "changed\n"
            let r = finish ws
            has "protected_area_touched: .git/modules/lib/hooks/pre-commit" r.Reasons
            hasNot "lib/src/a.txt" r.Reasons)

    [<Fact>]
    let ``no declared entry names anything under a .git folder`` () =
        for bad in [ "shop-api/.git/hooks/pre-commit"; "shop-api/.git"; "a/b/.GIT/config"; "shop-api/*/.git/config"; ".git/x" ] do
            Assert.Equal(Some "protected:.git/", HandoffRules.declaredAreaProblem bad)
        for good in [ "shop-api/.gitignore"; "shop-api/.git*"; "shop-api/.github/workflows/ci.yml"; "shop-api/src/**"; "shop-api/*/x.txt"; "digit/x"; "src/*.*/Program.cs"; "packages/.*/config.json"; "src/???t/x.cs"; "shop-api/.g*/x" ] do
            Assert.Equal(None, HandoffRules.declaredAreaProblem good)
        Assert.Equal(Some ".git/", Hooks.guardedArea "shop-api/.git/hooks/pre-commit")

    let private editPayload (ws: string) (file: string) (agent: string option) =
        let agentField = match agent with Some a -> $",\"agent_id\":\"{a}\"" | None -> ""
        let path = (at ws file).Replace("\\", "\\\\")
        "{\"tool_name\":\"Write\",\"cwd\":\"" + ws.Replace("\\", "\\\\") + "\",\"tool_input\":{\"file_path\":\"" + path + "\",\"content\":\"x\"}" + agentField + "}"

    [<Fact>]
    let ``FR-013 the edit hook decides tracked in the repo that holds the file`` () =
        for kind in [ Ignores; Gitlinks; NoGit ] do
            workspace kind (fun ws ->
                dispatch ws
                let hook (file: string) (agent: string option) = Hooks.handleIn 60_000 "pre-edit" (editPayload ws file agent) DateTime.UtcNow
                let blocked = hook "apps/web/src/a.txt" None
                Assert.Equal(2, blocked.Code)
                Assert.Contains("edit of tracked source apps/web/src/a.txt", blocked.Err)
                Assert.Equal(0, (hook "apps/web/src/a.txt" (Some "agent-1")).Code)
                Assert.Equal(0, (hook "apps/web/src/new.txt" None).Code)
                Assert.Equal(2, (hook "apps/web/.git/hooks/pre-commit" (Some "agent-1")).Code)
                // a repo that cannot be read: judged as tracked, not waved through
                TestHelpers.deleteTree (at ws "apps/web/.git")
                Assert.Equal(2, (hook "apps/web/src/a.txt" None).Code))

    [<Fact>]
    let ``a tracked env file of a listed repo is readable like one of the root`` () =
        workspace Ignores (fun ws ->
            write (at ws "apps/web/.env") "MODE=dev\n"
            let read () = Secrets.protectedReadOf Secrets.emptyConfig (Some ws) None (at ws "apps/web/.env")
            Assert.True((read ()).IsSome)
            git (at ws "apps/web") [ "add"; "-f"; ".env" ] |> ignore
            Assert.Equal(None, read ()))

    [<Fact>]
    let ``the Bash guard answers a git bypass in a repo as it does in the workspace`` () =
        workspace NoGit (fun ws ->
            let code (command: string) =
                let input = JsonObject()
                input["command"] <- JsonValue.Create command
                let o = JsonObject()
                o["tool_name"] <- JsonValue.Create "Bash"
                o["cwd"] <- JsonValue.Create ws
                o["tool_input"] <- input
                (Hooks.handleIn 60_000 "pre-bash" (o.ToJsonString()) DateTime.UtcNow).Code
            for c in
                [ "git commit --no-verify -m x"; "git -C shop-api commit --no-verify -m x"; "cd shop-api && git commit -n -m x"
                  "git -C shop-api -c core.hooksPath=/x commit -m x"; "echo x > shop-api/.gitleaksignore" ] do
                Assert.True((code c = 2), c)
            // not blocked in the workspace either: the fingerprint of the card reports what such a command writes
            for c in [ "echo x > .git/hooks/pre-commit"; "echo x > shop-api/.git/hooks/pre-commit"; "git config core.hooksPath x"; "git -C shop-api config core.hooksPath x" ] do
                Assert.True((code c = 0), c))

    [<Fact>]
    let ``the Bash guard blocks what only the human runs`` () =
        for c in
            [ "reins repos add x"; "reins repos --target . add x --hook"; "cd ws && reins repos remove web"; "reins step next s1 --accept-dirty"
              "reins step next --accept-dirty s1" ] do
            match Hooks.bashGuardHit [] c with
            | Some why -> Assert.Contains("human-only command", why)
            | None -> failwith $"not blocked: {c}"
        for c in [ "reins repos list"; "reins repos detect --json"; "reins repos list --target . ; git add x"; "reins step next s1"; "echo \"reins repos add x\"" ] do
            Assert.Equal(None, Hooks.bashGuardHit [] c)


// ---------------------------------------------------------------------------
// FR-016
// ---------------------------------------------------------------------------

module FirstCard =
    let private events (ws: string) = fst (Journal.readAll (Runs.eventsPath (Runs.sessionDir ws session)))

    [<Fact>]
    let ``FR-016 a repo with changes of someone else gets no first implement card until the human decides`` () =
        let dirty (f: string -> unit) =
            workspace NoGit (fun ws ->
                setCards ws [ 1, [ "shop-api/src/" ]; 2, [ "shop-api/docs/" ]; 3, [ "apps/web/src/" ] ]
                write (at ws "shop-api/src/a.txt") "the human's change\n"
                // the cards of the clean repo and of the workspace go out, both cards of the dirty one wait
                Assert.Equal<Result<string list, string>>(Ok [ "fan__impl__3"; "fan__impl__9" ], nextOf ws None false)
                Assert.True((Runs.tryReadRun (Runs.sessionDir ws session) card1).IsNone)
                f ws)
        dirty (fun ws ->
            // way out 1: the human commits
            commitAll (at ws "shop-api") "mine"
            Assert.Equal<Result<string list, string>>(Ok [ card1; "fan__impl__2"; "fan__impl__3"; "fan__impl__9" ], nextOf ws None false)
            Assert.DoesNotContain(events ws, fun e -> e.Type = "repo_changes_accepted"))
        dirty (fun ws ->
            // way out 2: the human takes them over
            Assert.Equal<Result<string list, string>>(Ok [ card1; "fan__impl__2"; "fan__impl__3"; "fan__impl__9" ], nextOf ws None true)
            let e = Assert.Single(events ws |> List.filter (fun e -> e.Type = "repo_changes_accepted"))
            Assert.Equal("shop-api", (e.Payload["repo"].GetValue<string>()))
            let paths = e.Payload["paths"].AsArray() |> Seq.map (fun n -> n.GetValue<string>()) |> Seq.toList
            Assert.Equal<string list>([ "shop-api/src/a.txt" ], paths)
            accepted (finish ws)
            // the repo is not asked about again: its changes are the session's now
            write (at ws "shop-api/src/b.txt") "b\n"
            match nextOf ws None false with
            | Ok _ -> ()
            | Error e -> failwith e)

    [<Fact>]
    let ``FR-016 with no other live card the refusal names repo, files and both ways out`` () =
        workspace Ignores (fun ws ->
            setCards ws [ 1, [ "shop-api/src/" ]; 9, [ "shop-api/docs/" ] ]
            for n in 10 .. 25 do write (at ws $"shop-api/new{n}.txt") "x\n"
            match nextOf ws None false with
            | Error e ->
                Assert.Contains("repo 'shop-api' has 16 uncommitted change(s)", e)
                Assert.Contains("shop-api/new10.txt", e)
                Assert.DoesNotContain("shop-api/new25.txt", e)
                Assert.Contains("commits or stashes", e)
                Assert.Contains($"reins step next {session} --accept-dirty", e)
            | Ok keys -> failwith $"handed out {keys}")

    [<Fact>]
    let ``FR-016 changes covered by an earlier run of the session are its own`` () =
        workspace NoGit (fun ws ->
            let sdir = Runs.sessionDir ws session
            let archived = at sdir "runs.archive/r0/spec"
            write (at archived "run.json") "{}"
            write (at archived "card.json") """{"key":"spec","step_id":"spec","role":"requirements","inside_fan_out":true,"item":{"files":["shop-api/docs/"]}}"""
            write (at ws "shop-api/docs/spec.md") "written by the session\n"
            dispatch ws)
        workspace NoGit (fun ws ->
            let archived = at (Runs.sessionDir ws session) "runs.archive/r0/spec"
            write (at archived "run.json") "{}"
            write (at archived "card.json") """{"key":"spec","step_id":"spec","role":"requirements","inside_fan_out":true,"item":{"files":["shop-api/docs/"]}}"""
            write (at ws "shop-api/docs/spec.md") "written by the session\n"
            write (at ws "shop-api/src/a.txt") "not the session's\n"
            Assert.Equal<Result<string list, string>>(Ok [ "fan__impl__9" ], nextOf ws None false))


// ---------------------------------------------------------------------------
// D2: reins repos add --hook
// ---------------------------------------------------------------------------

module HookInstall =
    let private cli (ws: string) (args: string list) : int * string * string =
        use out = new StringWriter()
        use err = new StringWriter()
        let hooks: Repos.HookTools =
            { Install = Secrets.installRepoHook
              Status = fun folder -> let status, text = Secrets.preCommitStatus folder in status = "pass", text
              CannotScan = Secrets.cannotScanRepo
              CardsOut = Runs.cardsOut }
        let code = Repos.runCliWith (Some hooks) ws out err args
        code, out.ToString(), err.ToString()

    [<Fact>]
    let ``D2 --hook installs the pre-commit hook in the repo, never without the flag, and a session does not report it`` () =
        workspaceWith Ignores """[{"id":"shop-api","path":"shop-api"}]""" "" true (fun ws ->
            let hookOf (r: string) = at ws $"{r}/.git/hooks/pre-commit"
            let code, _, err = cli ws [ "add"; "apps/web"; "--id"; "web" ]
            Assert.True((code = 0), err)
            Assert.False(File.Exists(hookOf "apps/web"))
            let _, listed, _ = cli ws [ "list" ]
            Assert.Contains("no pre-commit secret hook", listed)
            dispatch ws
            // already listed: --hook alone installs just the hook, and the manifest stays as it is
            let manifest = File.ReadAllText(Repos.manifestPath ws)
            let code, _, err = cli ws [ "add"; "shop-api"; "--hook" ]
            Assert.True((code = 0), err)
            Assert.True(File.Exists(hookOf "shop-api"))
            Assert.False(File.Exists(hookOf "apps/web"))
            Assert.Equal(manifest, File.ReadAllText(Repos.manifestPath ws))
            accepted (finish ws))

    [<Fact>]
    let ``D2 a hooks folder set elsewhere is refused and left alone`` () =
        workspace NoGit (fun ws ->
            git (at ws "shop-api") [ "config"; "core.hooksPath"; ".husky" ] |> ignore
            let before = fingerprint (at ws "shop-api")
            let code, out, err = cli ws [ "add"; "shop-api"; "--hook" ]
            Assert.Equal(1, code)
            Assert.Contains("hooksPath", out + err)
            Assert.Equal(before, (fingerprint (at ws "shop-api"))))

    [<Fact>]
    let ``a step refused for many files can be issued again: its brief stays within the budget`` () =
        workspace NoGit (fun ws ->
            dispatch ws
            for n in 1 .. 60 do write (at ws $"apps/web/other/file{n}.txt") "x\n"
            Assert.Equal(60, (finish ws).Reasons.Length)
            dispatch ws
            let brief = File.ReadAllText(at (Runs.sessionDir ws session) $"runs/{card1}/brief.md")
            Assert.Contains("file_outside_declared_set: apps/web/other/file1.txt", brief)
            Assert.Contains("more reason(s), all of them in the last handoff_rejected event", brief))
        let length (rs: string list) = String.Join(";", rs).Length
        Assert.Equal<string list>([ "a"; "b" ], Steps.refusedToFit length 10 [ "a"; "b" ])
        Assert.StartsWith("and 1 more", Assert.Single(Steps.refusedToFit length 10 [ String('x', 50) ]))

    [<Fact>]
    let ``D2 the hook in a listed repo names workspace paths and uses the allowlist the workspace accepted`` () =
        workspace NoGit (fun ws ->
            let api = at ws "shop-api"
            write (at ws ".gitleaksignore") "shop-api/src/known.txt:fake-token:1\n"
            Assert.Equal(0, Secrets.acceptCli ws DateTime.UtcNow)
            write (at api ".gitleaksignore") "src/elsewhere.txt:fake-token:1\n"
            write (at api "src/k.txt") $"{secret}\n"
            git api [ "add"; "src/k.txt" ] |> ignore
            let mutable ignored = ""
            let runner: Secrets.Runner =
                fun exe args cwd env timeout ->
                    let i = args |> List.findIndex (fun a -> a = "--gitleaks-ignore-path")
                    let file = if Directory.Exists args[i + 1] then at args[i + 1] ".gitleaksignore" else args[i + 1]
                    ignored <- File.ReadAllText file
                    fakeGitleaks exe args cwd env timeout
            let code, text = Secrets.gitPreCommitWith runner (Some "gitleaks") api
            Assert.Equal(1, code)
            Assert.Contains("shop-api/src/k.txt:1 (fake-token)", text)
            Assert.Contains("shop-api/src/known.txt:fake-token:1", ignored)
            Assert.DoesNotContain("elsewhere.txt", ignored))

// ---------------------------------------------------------------------------
// What must not be refused: worktrees, git's own files, older cards, files dirty before
// ---------------------------------------------------------------------------

module FalseRefusals =
    let private baselineOf (ws: string) = (runOf ws card1).Extra["dispatch_baseline"].AsObject()

    let private acceptProtected (ws: string) =
        match Steps.nextWith false { nextOptions ws (Some card1) with AcceptProtected = true } DateTime.UtcNow with
        | Ok _ -> ()
        | Error e -> failwith $"--retry --accept-protected was refused: {e.Message}"

    [<Fact>]
    let ``a linked worktree is no nested repo: another session works there`` () =
        for repos in [ ""; table ] do
            for owner, there in [ ".", true; ".", false; "shop-api", true; "shop-api", false ] do
                workspaceWith Ignores repos "" true (fun ws ->
                    let folder = "wt/w1"
                    let make () = git (at ws owner) [ "worktree"; "add"; "-q"; "-b"; "other"; at ws folder ] |> ignore
                    if there then make ()
                    dispatch ws
                    if not there then make ()
                    write (at ws (folder + "/src/a.txt")) $"key = {secret}\n"
                    commitAll (at ws folder) "work of another session"
                    write (at ws (folder + "/src/b.txt")) $"key = {secret}\n"
                    // without a table the root does not know shop-api, so its worktree is a repo like any other
                    if owner = "." || repos <> "" then accepted (finish ws) else has "secret_detected: wt/w1/src/b.txt:1" (finish ws).Reasons)
        // in the folder of the host: neither read nor scanned, below a listed repo too
        workspace Ignores (fun ws ->
            dispatch ws
            write (at ws "apps/web/.claude/worktrees/x/notes.txt") $"{secret}\n"
            write (at ws "shop-api/.claude/settings.local.json") "{}"
            accepted (finish ws))

    [<Fact>]
    let ``a clone that poses as a linked worktree is read`` () =
        workspace Ignores (fun ws ->
            let entry = at ws ".git/worktrees/w1"
            dispatch ws
            git ws [ "worktree"; "add"; "-q"; "-b"; "other"; at ws "wt/w1" ] |> ignore
            Assert.True(Repos.isWorktreeOf ws (at ws "wt/w1"))
            // a second folder with the same .git file: the entry points back to the first
            write (at ws "wt/w2/.git") (File.ReadAllText(at ws "wt/w1/.git"))
            Assert.False(Repos.isWorktreeOf ws (at ws "wt/w2"))
            // a repository elsewhere whose folder only looks like an entry
            makeRepo (at ws "vendor/x")
            Assert.False(Repos.isWorktreeOf ws (at ws "vendor/x"))
            Directory.Move(at ws "vendor/x/.git", at (Path.GetDirectoryName ws) "elsewhere/worktrees/x" |> fun d -> (Directory.CreateDirectory(Path.GetDirectoryName d) |> ignore; d))
            write (at ws "vendor/x/.git") ("gitdir: " + at (Path.GetDirectoryName ws) "elsewhere/worktrees/x" + "\n")
            Assert.False(Repos.isWorktreeOf ws (at ws "vendor/x"))
            write (at ws "vendor/x/k.txt") $"{secret}\n"
            has "secret_detected: vendor/x/k.txt:1" (finish ws).Reasons
            Assert.True(Directory.Exists entry))

    [<Fact>]
    let ``what git writes for itself is no violation, every other setting is`` () =
        for repo in [ "."; "apps/web" ] do
            let area = if repo = "." then ".git/" else repo + "/.git/"
            let after (step: string -> unit) (check: Steps.DoneResult -> unit) =
                workspace Ignores (fun ws ->
                    let origin = at (Path.GetDirectoryName ws) "origin.git"
                    git ws [ "init"; "-q"; "--bare"; origin ] |> ignore
                    git (at ws repo) [ "remote"; "add"; "origin"; origin ] |> ignore
                    git (at ws repo) [ "push"; "-q"; "-u"; "origin"; "main" ] |> ignore
                    git (at ws repo) [ "branch"; "--track"; "old"; "origin/main" ] |> ignore
                    dispatch ws
                    step (at ws repo)
                    check (finish ws))
            after
                (fun dir ->
                    git dir [ "switch"; "-q"; "-c"; "feature"; "--track"; "origin/main" ] |> ignore
                    git dir [ "push"; "-q"; "-u"; "origin"; "feature" ] |> ignore
                    git dir [ "branch"; "-d"; "old" ] |> ignore
                    git dir [ "update-server-info" ] |> ignore
                    Assert.True(File.Exists(at dir ".git/info/refs")))
                accepted
            for args in [ [ "core.hooksPath"; "/elsewhere" ]; [ "branch2.x.y"; "1" ]; [ "remote.origin.pushurl"; "/elsewhere" ] ] do
                after (fun dir -> git dir ([ "config" ] @ args) |> ignore) (fun r -> has $"protected_area_touched: {area}config (changed" r.Reasons)
            // one git cannot parse is compared as a file (in the root the id of the workspace cannot be read any more either)
            if repo <> "." then
              after (fun dir -> File.AppendAllText(at dir ".git/config", "[broken\n")) (fun r -> has $"protected_area_touched: {area}config (changed" r.Reasons)

    [<Fact>]
    let ``a change in git's own files names the command that works, not git checkout`` () =
        workspace Ignores (fun ws ->
            dispatch ws
            git (at ws "apps/web") [ "config"; "core.hooksPath"; "/elsewhere" ] |> ignore
            let r = finish ws
            let reason = r.Reasons |> List.find (fun x -> x.StartsWith "protected_area_touched: apps/web/.git/config")
            let command = $"reins step next {session} --retry {card1} --accept-protected"
            Assert.Contains(command, reason)
            Assert.Contains("git checkout does not bring them back", reason)
            Assert.Contains(command, r.Next)
            // the plain retry says the same and changes nothing
            match nextOf ws (Some card1) false with
            | Error e ->
                Assert.Contains(command, e)
                Assert.DoesNotContain("(git checkout", e)
            | Ok _ -> failwith "a plain --retry took a protected change over"
            acceptProtected ws
            accepted (finish ws))
        Assert.Contains("git checkout", Protected.reasonTextWith (Some "x") ".agents/registry.json" "changed" [])
        Assert.Equal("git checkout, or delete what was added", Protected.undoHint [ ".agents/registry.json" ])
        Assert.DoesNotContain("delete what was added", Protected.undoHint [ ".git/config" ])

    [<Fact>]
    let ``a repo that cannot be checked beside a protected change names the retry that works`` () =
        workspace Ignores (fun ws ->
            dispatch ws
            TestHelpers.deleteTree (at ws "apps/web/.git")
            let r = finish ws
            has $"--retry {card1} --accept-protected (it takes a new baseline" r.Reasons
            Assert.Contains($"--retry {card1} --accept-protected", r.Next)
            // gone from the table, the hint to take it out is not repeated
            setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
            acceptProtected ws
            let r = finish ws
            hasNot "repo_not_checked" r.Reasons)

    /// The baseline as a build without the repo checks wrote it.
    let private asOldBuild (ws: string) =
        let run = runOf ws card1
        let b = run.Extra["dispatch_baseline"].AsObject()
        for key in [ "repos"; "loose"; "shallow" ] do b.Remove key |> ignore
        Runs.writeRun (Runs.sessionDir ws session) run

    [<Fact>]
    let ``a card of an older build goes on without a table and is announced with one`` () =
        workspaceWith Ignores "" "" true (fun ws ->
            makeRepo (at ws "vendor/clone")
            write (at ws "vendor/clone/mine.txt") "dirty before\n"
            dispatch ws
            asOldBuild ws
            Assert.True((RepoChecks.recorded (Some(baselineOf ws))).IsNone)
            write (at ws "vendor/clone/more.txt") "x\n"
            write (at ws "shop-api/src/new.txt") "x\n"
            accepted (finish ws))
        workspaceWith Ignores "" "" true (fun ws ->
            dispatch ws
            asOldBuild ws
            makeRepo (at ws "vendor/clone")
            // the folder as a whole, as before
            has "file_outside_declared_set: vendor/clone/" (finish ws).Reasons)
        workspace Ignores (fun ws ->
            dispatch ws
            Assert.Equal<Repos.Repo list>([], RepoChecks.unrecorded ws (Some(baselineOf ws)))
            asOldBuild ws
            Assert.Equal<string list>([ "shop-api"; "web" ], RepoChecks.unrecorded ws (Some(baselineOf ws)) |> List.map (fun r -> r.Id))
            has "no baseline was recorded for it at dispatch" (finish ws).Reasons
            retryAndFinish ws)

    [<Fact>]
    let ``the way out over the table is named for a listed repo only`` () =
        let problems (p: RepoChecks.Problem) =
            Steps.repoProblemReasons "reins step next s1 --retry k"
                { Root = Error "x"; RootStatus = []; RootHead = None; Nested = { RepoChecks.noChanges with Problems = [ p ] }; HasRepos = true }
        has "reins repos remove <id>" (problems { Text = "x"; Listed = true })
        hasNot "repos remove" (problems { Text = "x"; Listed = false })

    [<Fact>]
    let ``a file dirty at dispatch without a content hash is still compared`` () =
        let web (before: string -> unit) (step: string -> unit) (check: Steps.DoneResult -> unit) =
            workspace Ignores (fun ws ->
                before (at ws "apps/web")
                dispatch ws
                step (at ws "apps/web")
                check (finish ws))
        let outside (name: string) (r: Steps.DoneResult) = has $"file_outside_declared_set: apps/web/{name}" r.Reasons
        // deleted before, and back with a secret
        let deleted (d: string) = File.Delete(at d "src/a.txt")
        web deleted ignore accepted
        web deleted (fun d -> write (at d "src/a.txt") $"{secret}\n") (fun r ->
            outside "src/a.txt" r
            has "secret_detected: apps/web/src/a.txt:1" r.Reasons)
        // over the limit of the hash: size and time
        let big (d: string) = write (at d "src/a.txt") (String.replicate (6 * 1024 * 1024 / 8) "1234567\n")
        web big ignore accepted
        web big (fun d -> File.AppendAllText(at d "src/a.txt", "more\n")) (outside "src/a.txt")
        if not (OperatingSystem.IsWindows()) then
            let link (target: string) (d: string) =
                File.Delete(at d "src/a.txt")
                File.CreateSymbolicLink(at d "src/a.txt", target) |> ignore
            web (link "one") ignore accepted
            web (link "one") (link "two") (outside "src/a.txt")
        // not readable at dispatch: nothing to compare with, so it is scanned
        workspace Ignores (fun ws ->
            write (at ws "apps/web/src/draft.txt") $"{secret}\n"
            dispatch ws
            accepted (finish ws))
        workspace Ignores (fun ws ->
            write (at ws "apps/web/src/draft.txt") $"{secret}\n"
            dispatch ws
            let run = runOf ws card1
            run.Extra["dispatch_baseline"].["repos"].["apps/web"].["dirty"].AsObject().Remove "src/draft.txt" |> ignore
            Runs.writeRun (Runs.sessionDir ws session) run
            let r = finish ws
            has "secret_detected: apps/web/src/draft.txt:1" r.Reasons
            hasNot "file_outside_declared_set" r.Reasons)

    [<Fact>]
    let ``only what stops a check stops the dispatch`` () =
        let one (extra: string) = """[{"id":"shop-api","path":"shop-api"EXTRA},{"id":"web","path":"apps/web"}]""".Replace("EXTRA", extra)
        workspaceWith Ignores (one ",\"depends_on\":[\"gone\"]") "" true (fun ws ->
            Assert.Contains(RepoChecks.tableWarnings ws, fun (w: string) -> w.Contains "depends_on names 'gone'")
            dispatch ws
            accepted (finish ws))
        workspaceWith Ignores """[{"id":"shop-api","path":"shop-api"},{"id":"web","path":"apps/none"}]""" "" true (fun ws ->
            match nextOf ws None false with
            | Error e ->
                Assert.Contains("does not exist", e)
                // once, not per card
                Assert.Equal(2, e.Split("does not exist").Length)
            | Ok _ -> failwith "dispatched without a repo")
        // no git at all: one text of its own
        workspace NoGit (fun ws ->
            Repos.withGit None (2, 50) (fun () ->
                match nextOf ws None false with
                | Error e ->
                    Assert.Contains("git is not on PATH", e)
                    Assert.DoesNotContain("repos remove", e)
                    Assert.Equal(2, e.Split("git is not on PATH").Length)
                | Ok _ -> failwith "dispatched without git")
            dispatch ws
            Repos.withGit None (2, 50) (fun () ->
                let r = finish ws
                has "git is not on PATH" r.Reasons
                Assert.Single(r.Reasons |> List.filter (fun x -> x.Contains "git is not on PATH")) |> ignore))
        workspaceWith NoGit "" "" true (fun ws -> Repos.withGit None (2, 50) (fun () -> dispatch ws))

    [<Fact>]
    let ``a folder of another owner is named with git's own remedy`` () =
        workspace Ignores (fun ws ->
            match Repos.runGitFor [ "GIT_TEST_ASSUME_DIFFERENT_OWNER", "1" ] (at ws "shop-api") [ "status" ] 15_000 with
            | Error e ->
                Assert.Contains("dubious ownership", e)
                Assert.Contains("git config --global --add safe.directory", e)
            | Ok _ -> failwith "git did not take the folder for another owner's")

    [<Fact>]
    let ``FR-016 leaves files alone that a tool generates`` () =
        workspace NoGit (fun ws ->
            let manifest = JsonNode.Parse(manifestText table).AsObject()
            manifest["orchestration"] <- JsonNode.Parse """{"generated_files":["shop-api/obj/**"]}"""
            write (Repos.manifestPath ws) (manifest.ToJsonString())
            write (at ws "shop-api/obj/cache.json") "{}"
            dispatch ws)

    [<Fact>]
    let ``a table path in another case than on disk names the same repo`` () =
        workspaceWith NoGit """[{"id":"shop-api","path":"Shop-API"},{"id":"web","path":"apps/web"}]""" "" true (fun ws ->
            // only where the disk itself takes both for one folder
            if Directory.Exists(at ws "Shop-API") then
                setCards ws [ 1, [ "shop-api/src/" ] ]
                dispatch ws
                write (at ws "shop-api/src/new.txt") "x\n"
                accepted (finish ws)
                Assert.Equal<string list>([ "apps/web"; "shop-api" ], (RepoChecks.recorded (Some(baselineOf ws))).Value |> Map.toList |> List.map fst))

    [<Fact>]
    let ``a file another program writes is hashed and staged`` () =
        workspace NoGit (fun ws ->
            let path = at ws "shop-api/src/app.log"
            write path "line\n"
            use writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite ||| FileShare.Delete)
            Assert.True((Secrets.fileSha path).IsSome)
            Assert.True((Secrets.contentMark true path).IsSome)
            Assert.Equal(Secrets.Clean, Secrets.scanFiles fakeGitleaks (Some "gitleaks") ws [ "shop-api/src/app.log" ] (fun _ _ -> false))
            writer.WriteByte 65uy)

// ---------------------------------------------------------------------------
// What must not pass in silence
// ---------------------------------------------------------------------------

module SilentPasses =
    let private rightsApply (path: string) =
        // root reads everything
        try (use s = File.OpenRead path in false) with _ -> true

    let private noRights (path: string) (f: unit -> unit) =
        if not (OperatingSystem.IsWindows()) then
            let mode = File.GetUnixFileMode path
            File.SetUnixFileMode(path, UnixFileMode.None)
            try f () finally File.SetUnixFileMode(path, mode)

    [<Fact>]
    let ``a file or a folder that cannot be read is a refusal`` () =
        workspace Ignores (fun ws ->
            let file = at ws "shop-api/src/new.txt"
            write file "x\n"
            noRights file (fun () ->
                if rightsApply file then
                    match Secrets.scanFiles fakeGitleaks (Some "gitleaks") ws [ "shop-api/src/a.txt"; "shop-api/src/new.txt" ] (fun _ _ -> false) with
                    | Secrets.ScanFailed why -> Assert.Contains("shop-api/src/new.txt", why)
                    | other -> failwith $"an unread file was passed over: {other}"))
        for folder, who in [ "apps/web/closed", "repo 'web' (apps/web)"; "closed", "the workspace's own repository" ] do
            workspace Ignores (fun ws ->
                dispatch ws
                write (at ws (folder + "/k.txt")) $"{secret}\n"
                noRights (at ws folder) (fun () ->
                    if (try Directory.GetFiles(at ws folder) |> ignore; false with _ -> true) then
                        has $"repo_not_checked: {who}: git warning: could not open directory" (finish ws).Reasons))

    /// A filter of git that leaves a mark when it runs.
    let private filter (mark: string) = $"echo ran > '{mark}'; cat"

    [<Fact>]
    let ``git does not run what a step put into a git config`` () =
        for repo in [ "."; "apps/web" ] do
            workspace Ignores (fun ws ->
                let mark = at (Path.GetDirectoryName ws) "mark"
                let dir = at ws repo
                dispatch ws
                git dir [ "config"; "filter.x.clean"; filter mark ] |> ignore
                write (at dir ".git/info/attributes") "* filter=x\n"
                write (at dir "src/a.txt") $"{secret}\n"
                File.SetLastWriteTimeUtc(at dir "src/a.txt", DateTime.UtcNow.AddMinutes 1.0)
                let r = finish ws
                has "protected_area_touched" r.Reasons
                Assert.False(File.Exists mark, $"git ran the filter in {repo}"))
        // a repository the step brings with its own programs
        workspace Ignores (fun ws ->
            let mark = at (Path.GetDirectoryName ws) "mark"
            dispatch ws
            makeRepo (at ws "vendor/new")
            git (at ws "vendor/new") [ "config"; "filter.x.clean"; filter mark ] |> ignore
            write (at ws "vendor/new/.git/info/attributes") "* filter=x\n"
            write (at ws "vendor/new/src/a.txt") $"{secret}\n"
            let r = finish ws
            has "nested git repository vendor/new: it appeared after the card was dispatched, and its own config names programs" r.Reasons
            Assert.False(File.Exists mark, "git ran the filter of a new repository"))

    [<Fact>]
    let ``every file git obeys is part of the fingerprint`` () =
        for repo in [ "."; "shop-api" ] do
            let area = if repo = "." then ".git/" else repo + "/.git/"
            let after (before: string -> unit) (step: string -> unit) (reason: string) =
                workspace Ignores (fun ws ->
                    before (at ws repo)
                    dispatch ws
                    step (at ws repo)
                    has reason (finish ws).Reasons)
            after ignore (fun d -> write (at d ".git/commondir") "../elsewhere\n") $"protected_area_touched: {area}commondir (added"
            // named by include.path
            after
                (fun d ->
                    write (at d ".git/extra.cfg") "[user]\n\tname = x\n"
                    git d [ "config"; "include.path"; "extra.cfg" ] |> ignore)
                (fun d -> write (at d ".git/extra.cfg") "[core]\n\thooksPath = /elsewhere\n")
                $"protected_area_touched: {area}extra.cfg (changed"
            after
                (fun d ->
                    write (at d ".git/extra.cfg") "[user]\n\tname = x\n"
                    git d [ "config"; "includeIf.gitdir:/x/.path"; "extra.cfg" ] |> ignore)
                (fun d -> write (at d ".git/extra.cfg") "[core]\n\thooksPath = /elsewhere\n")
                $"protected_area_touched: {area}extra.cfg (changed"
            // a hook over the size limit that keeps its size and time
            let size = 6 * 1024 * 1024
            after
                (fun d -> write (at d ".git/hooks/big") (String('a', size)))
                (fun d ->
                    let hook = at d ".git/hooks/big"
                    let time = File.GetLastWriteTimeUtc hook
                    write hook (String('b', size))
                    File.SetLastWriteTimeUtc(hook, time))
                $"protected_area_touched: {area}hooks/big (changed"
            if not (OperatingSystem.IsWindows()) then
                after
                    (fun d ->
                        write (at d ".git/hooks/pre-commit") "#!/bin/sh\n"
                        makeExecutable (at d ".git/hooks/pre-commit"))
                    (fun d -> File.SetUnixFileMode(at d ".git/hooks/pre-commit", UnixFileMode.UserRead ||| UnixFileMode.UserWrite))
                    $"protected_area_touched: {area}hooks/pre-commit (made not executable"

    [<Fact>]
    let ``a print of an older build is no violation, and still finds one`` () =
        workspace Ignores (fun ws ->
            // as the build before wrote it: the hash alone, no mode, no newer roots
            let now = Protected.take ws session DateTime.UtcNow
            let older =
                { now with
                    RootsV = 2
                    Entries =
                        now.Entries
                        |> List.filter (fun e -> e.Kind <> "r" || not (e.Path.EndsWith "/commondir" || e.Path.EndsWith "/config.worktree"))
                        |> List.map (fun e -> { e with Hash = e.Hash |> Option.map (fun h -> (h.Split '|')[0]); Link = (if e.Kind = "f" then None else e.Link) }) }
            let changes () =
                let entries, _ = Protected.walkFor ws Set.empty older
                Protected.violations session older entries Set.empty Set.empty Protected.emptyJournal (fun _ -> "?") |> List.map fst
            Assert.Equal<string list>([], changes ())
            git (at ws "shop-api") [ "config"; "core.hooksPath"; "/elsewhere" ] |> ignore
            git ws [ "config"; "core.hooksPath"; "/elsewhere" ] |> ignore
            Assert.Equal<string list>([ ".git/config"; "shop-api/.git/config" ], changes () |> List.sort)
            Assert.Equal(Some now, Protected.printOfJson (Protected.printToJson now)))

    let private withSubmodule (repos: string) (f: string -> unit) =
        workspaceWith Ignores repos "" true (fun ws ->
            let origin = at (Path.GetDirectoryName ws) "lib-origin"
            makeRepo origin
            git ws [ "submodule"; "add"; "-q"; origin; "lib" ] |> ignore
            commitAll ws "submodule"
            f ws)

    [<Fact>]
    let ``a submodule is read whether or not the repository around it names it`` () =
        for repos in [ ""; table ] do
            // the index says: do not look
            withSubmodule repos (fun ws ->
                dispatch ws
                git ws [ "update-index"; "--assume-unchanged"; "lib" ] |> ignore
                write (at ws "lib/src/a.txt") $"{secret}\n"
                commitAll (at ws "lib") "secret"
                has "secret_detected: lib/src/a.txt:1" (finish ws).Reasons)
            // its own config narrows the answer
            withSubmodule repos (fun ws ->
                git (at ws "lib") [ "config"; "status.showUntrackedFiles"; "no" ] |> ignore
                dispatch ws
                write (at ws "lib/k.txt") $"{secret}\n"
                has "secret_detected: lib/k.txt:1" (finish ws).Reasons)
            // no .git any more: git would say nothing about the folder
            withSubmodule repos (fun ws ->
                dispatch ws
                File.Delete(at ws "lib/.git")
                write (at ws "lib/k.txt") $"{secret}\n"
                has "repo_not_checked: the workspace's own repository: lib is recorded as a repository of its own" (finish ws).Reasons)
            withSubmodule repos (fun ws ->
                File.Delete(at ws "lib/.git")
                dispatch ws
                accepted (finish ws))
            // taken out by the step: nothing is left to check
            withSubmodule repos (fun ws ->
                dispatch ws
                TestHelpers.deleteTree (at ws "lib")
                hasNot "repo_not_checked" (finish ws).Reasons)
            withSubmodule repos (fun ws ->
                dispatch ws
                write (at ws ".git/modules/lib/hooks/pre-commit") "#!/bin/sh\n"
                has "protected_area_touched: .git/modules/lib/hooks/pre-commit (added" (finish ws).Reasons)

    [<Fact>]
    let ``a history cut short inside the new commits is refused, one made whole is not`` () =
        workspace Ignores (fun ws ->
            let api = at ws "shop-api"
            setCards ws [ 1, [ "shop-api/" ] ]
            dispatch ws
            write (at api "src/k.txt") $"{secret}\n"
            commitAll api "secret"
            write (at api "src/k.txt") "clean\n"
            commitAll api "gone"
            write (at api ".git/shallow") (git api [ "rev-parse"; "HEAD" ] + "\n")
            has "its history was cut short inside the commits made since the card was dispatched" (finish ws).Reasons)
        workspace Ignores (fun ws ->
            let origin = at (Path.GetDirectoryName ws) "origin"
            makeRepo origin
            write (at origin "src/b.txt") "b\n"
            commitAll origin "second"
            TestHelpers.deleteTree (at ws "apps/web")
            git ws [ "clone"; "-q"; "--depth"; "1"; Uri(origin).AbsoluteUri; "apps/web" ] |> ignore
            Assert.True(File.Exists(at ws "apps/web/.git/shallow"))
            dispatch ws
            git (at ws "apps/web") [ "fetch"; "-q"; "--unshallow" ] |> ignore
            accepted (finish ws))

    [<Fact>]
    let ``a root git cannot read stops the dispatch and the handoff, with or without a table`` () =
        for repos in [ ""; table ] do
            workspaceWith Ignores repos "" true (fun ws ->
                let index = File.ReadAllBytes(at ws ".git/index")
                File.WriteAllText(at ws ".git/index", "broken")
                match nextOf ws None false with
                | Error e -> Assert.Contains("the workspace's own repository: git status failed", e)
                | Ok _ -> failwith "dispatched with an unreadable root"
                File.WriteAllBytes(at ws ".git/index", index)
                dispatch ws
                File.WriteAllText(at ws ".git/index", "broken")
                has "repo_not_checked: the workspace's own repository: git status failed" (finish ws).Reasons
                File.WriteAllBytes(at ws ".git/index", index)
                retryAndFinish ws)
        // no .git, or none with a commit: as before
        workspaceWith NoGit "" "" true (fun ws ->
            dispatch ws
            write (at ws "anywhere.txt") "x\n"
            accepted (finish ws))

    [<Fact>]
    let ``a workspace that is a folder of a larger repository: the tool's own status files count for nobody`` () =
        workspaceWith NoGit "" "" true (fun ws ->
            let top = Path.GetDirectoryName ws
            write (at top ".gitignore") "/state/\n_code_agent/\n.specify/\n"
            git top [ "init"; "-q"; "-b"; "main" ] |> ignore
            commitAll top "all"
            dispatch ws
            write (at ws ".agents/tools.status.json") "{}"
            write (at ws ".claude/settings.local.json") "{}"
            accepted (finish ws))

    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``a file name of the root that cannot be passed on is refused`` () =
        if not (OperatingSystem.IsWindows()) then
            workspaceWith Ignores "" "" true (fun ws ->
                dispatch ws
                write (at ws "docs/a\\b.txt") $"{secret}\n"
                has "file_name_not_checkable: docs/a\\b.txt" (finish ws).Reasons)

    [<Fact>]
    let ``git that takes another folder as the working tree of a repo is a problem of it`` () =
        workspace Ignores (fun ws ->
            write (at ws "elsewhere/a.txt") "x\n"
            git (at ws "apps/web") [ "config"; "core.worktree"; at ws "elsewhere" ] |> ignore
            match nextOf ws None false with
            | Error e -> Assert.Contains("repo 'web' (apps/web): git takes another folder as its working tree", e)
            | Ok _ -> failwith "dispatched although git reads another folder")

    [<Fact>]
    let ``repositories in too many levels or numbers are a problem at step done too`` () =
        workspace Ignores (fun ws ->
            dispatch ws
            let mutable d = at ws "apps/web"
            for _ in 1 .. 12 do
                d <- at d "n"
                makeRepo d
            has "levels of them inside each other, are below the workspace, so not all of them could be checked" (finish ws).Reasons)

    [<Fact>]
    let ``a repo taken out of the table between two steps is no violation, one changed before is`` () =
        for touched in [ false; true ] do
            workspace Ignores (fun ws ->
                dispatch ws
                accepted (finish ws)
                if touched then write (at ws "apps/web/.git/hooks/pre-commit") "#!/bin/sh\n"
                setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
                match Protected.betweenStepsNow ws session DateTime.UtcNow with
                | Some(changes, _) ->
                    let expected = (if touched then [ "apps/web/.git/hooks/pre-commit" ] else []) @ [ "pipeline.manifest.json" ]
                    Assert.Equal<string list>(expected, changes |> List.map fst |> List.sort)
                | None -> failwith "no session baseline")

    [<Fact>]
    let ``the Bash guard reads a command as the shell does`` () =
        for c in
            [ "reins 'repos' remove web"; "reins \"step\" next s1 --accept-dirty"; "reins step next s1 --accept-dir\"\"ty"
              "reins step next s1 \\--accept-dirty"; "re\\ins repos remove web"; "reins $'repos' remove web"; "reins repos \\\n  remove web"
              "dotnet Agentic.Tool.dll repos remove web"; "dotnet run --project src/Agentic.Tool -- repos remove web"
              "'/opt/x/reins' repos remove web" ] do
            Assert.True((Hooks.bashGuardHit [] c).IsSome, $"not blocked: {c}")
        for c in
            [ "grep -rn \"reins repos remove\" docs"; "grep 'accept-dirty' src/*.fs"; "rg 'reins \"step\" next --accept-dirty'"
              "echo 'reins repos remove web'"; "git commit -m 'docs: reins repos remove'"; "reins 'repos' list"; "ls \"my reins\" repos" ] do
            Assert.Equal(None, Hooks.bashGuardHit [] c)

    [<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
    let ``a pre-commit hook that git does not run is reported and repaired`` () =
        if not (OperatingSystem.IsWindows()) then
            workspace NoGit (fun ws ->
                let api = at ws "shop-api"
                Assert.True(fst (Secrets.installRepoHook api))
                Assert.Equal("pass", fst (Secrets.preCommitStatus api))
                File.SetUnixFileMode(at api ".git/hooks/pre-commit", UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                let status, text = Secrets.preCommitStatus api
                Assert.Equal("fail", status)
                Assert.Contains("not executable", text)
                Assert.True(fst (Secrets.installRepoHook api))
                Assert.Equal("pass", fst (Secrets.preCommitStatus api)))

// ---------------------------------------------------------------------------
// The scan of commits: paths, the allowlist and an older git
// ---------------------------------------------------------------------------

module HistoryScan =
    let private blank = """[{"id":"shop-api","path":"shop-api"},{"id":"my","path":"My Shop"}]"""

    /// Git before 2.45 does not know the settings for the prefix of a path.
    let private known (version: int * int) (env: (string * string) list) =
        env |> List.map (fun (k, v) -> k, (if version < (2, 45) && (v = "diff.srcPrefix" || v = "diff.dstPrefix") then "diff.unknown" else v))

    /// A commit with a secret in the repo at `path`, made while a card is out.
    let private committed (ws: string) (path: string) (file: string) =
        write (at ws $"{path}/{file}") $"{secret}\n"
        commitAll (at ws path) "secret"
        write (at ws $"{path}/{file}") "clean\n"
        commitAll (at ws path) "gone"

    [<Fact>]
    let ``findings carry workspace paths and the allowlist applies, with an older git and a blank in the path too`` () =
        for version in [ 2, 43; 2, 45 ] do
            for path in [ "shop-api"; "My Shop" ] do
                workspaceWith Ignores blank "" true (fun ws ->
                    Repos.withGit (Tools.resolveExecutable "git") version (fun () ->
                        makeRepo (at ws "My Shop")
                        write (at ws ".gitleaksignore") $"{path}/src/known.txt:fake-token:1\nsrc/new.txt:fake-token:1\n"
                        Assert.Equal(0, Secrets.acceptCli ws DateTime.UtcNow)
                        let mutable honours = ""
                        let runner: Secrets.Runner =
                            fun exe args cwd env timeout ->
                                match args |> List.tryFindIndex (fun a -> a = "--gitleaks-ignore-path") with
                                | Some i when args.Head = "git" ->
                                    let file = at args[i + 1] ".gitleaksignore"
                                    honours <- if File.Exists file then File.ReadAllText file else "none"
                                | _ -> ()
                                fakeGitleaks exe args cwd (known version env) timeout
                        let head = git (at ws path) [ "rev-parse"; "HEAD" ]
                        committed ws path "src/new.txt"
                        // an entry relative to the repo allows nothing in a workspace
                        match Secrets.scanRepoHistory runner (Some "gitleaks") ws path (Some head) "HEAD" with
                        | Secrets.Findings [ f ] ->
                            Assert.Equal($"{path}/src/new.txt", f.File)
                            Assert.Equal(1, f.Line)
                        | other -> failwith $"{version} {path}: {other}"
                        // gitleaks gets the entries only when it sees the paths they are written for
                        let printed = version >= (2, 45) || not (path.Contains ' ')
                        Assert.Equal(printed, honours.Contains "known.txt")
                        let head = git (at ws path) [ "rev-parse"; "HEAD" ]
                        committed ws path "src/known.txt"
                        // the fake reports what gitleaks would drop by itself
                        match Secrets.scanRepoHistory runner (Some "gitleaks") ws path (Some head) "HEAD" with
                        | Secrets.Clean when not printed -> ()
                        | Secrets.Findings _ when printed -> ()
                        | other -> failwith $"{version} {path}: {other}"))

    [<Fact>]
    let ``the hook in a repo applies the allowlist itself with an older git`` () =
        for version in [ 2, 43; 2, 45 ] do
            workspace NoGit (fun ws ->
                Repos.withGit (Tools.resolveExecutable "git") version (fun () ->
                    let api = at ws "shop-api"
                    write (at ws ".gitleaksignore") "shop-api/src/known.txt:fake-token:1\nsrc/new.txt:fake-token:1\n"
                    Assert.Equal(0, Secrets.acceptCli ws DateTime.UtcNow)
                    let commit (file: string) =
                        write (at api file) $"{secret}\n"
                        git api [ "add"; file ] |> ignore
                        let mutable entries = ""
                        let runner: Secrets.Runner =
                            fun exe args cwd env timeout ->
                                let folder = args[(args |> List.findIndex (fun a -> a = "--gitleaks-ignore-path")) + 1]
                                entries <- (let f = at folder ".gitleaksignore" in if File.Exists f then File.ReadAllText f else "")
                                fakeGitleaks exe args cwd (known version env) timeout
                        let code, text = Secrets.gitPreCommitWith runner (Some "gitleaks") api
                        git api [ "reset"; "-q" ] |> ignore
                        code, text, entries
                    // the fake drops nothing: an older git leaves it to the tool, a newer one to gitleaks
                    let code, text, entries = commit "src/known.txt"
                    if version < (2, 45) then
                        Assert.True((code = 0), text)
                        Assert.Equal("", entries)
                    else
                        Assert.Contains("shop-api/src/known.txt:fake-token:1", entries)
                    // an entry for a path in the repo alone allows nothing
                    let code, text, _ = commit "src/new.txt"
                    Assert.Equal(1, code)
                    Assert.Contains("shop-api/src/new.txt:1 (fake-token)", text)))

    [<Fact>]
    let ``path rules, a blank and an older git are refused before the work, with the reason`` () =
        workspaceWith Ignores blank "" true (fun ws ->
            makeRepo (at ws "My Shop")
            write (at ws ".gitleaks.toml") "[extend]\nuseDefault = true\n[[allowlists]]\npaths = ['''fixtures/''']\n"
            Assert.Equal(0, Secrets.acceptCli ws DateTime.UtcNow)
            Repos.withGit (Tools.resolveExecutable "git") (2, 43) (fun () ->
                match nextOf ws None false with
                | Error e -> Assert.Contains("need git 2.45 or newer", e)
                | Ok _ -> failwith "dispatched although step done could not scan the repo"
                use out = new StringWriter()
                use err = new StringWriter()
                let hooks: Repos.HookTools = { Install = (fun _ -> true, []); Status = (fun _ -> true, ""); CannotScan = Secrets.cannotScanRepo; CardsOut = Runs.cardsOut }
                setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
                Assert.Equal(1, Repos.runCliWith (Some hooks) ws out err [ "add"; "My Shop" ])
                Assert.Contains("need git 2.45 or newer", out.ToString() + err.ToString())
                Assert.DoesNotContain("My Shop", File.ReadAllText(Repos.manifestPath ws))
                setTable ws blank)
            dispatch ws)

    [<Fact>]
    let ``repos add warns about cards that are out`` () =
        workspaceWith Ignores """[{"id":"shop-api","path":"shop-api"}]""" "" true (fun ws ->
            dispatch ws
            use out = new StringWriter()
            use err = new StringWriter()
            let hooks: Repos.HookTools = { Install = (fun _ -> true, []); Status = (fun _ -> true, ""); CannotScan = Secrets.cannotScanRepo; CardsOut = Runs.cardsOut }
            Assert.Equal(0, Repos.runCliWith (Some hooks) ws out err [ "add"; "apps/web"; "--id"; "web" ])
            Assert.Contains($"reins step next {session} --retry {card1}", out.ToString() + err.ToString()))

    [<Fact>]
    let ``git prints for the scan what gitleaks reads, whatever the settings say`` () =
        workspace NoGit (fun ws ->
            let mutable env = []
            let runner: Secrets.Runner = fun exe args cwd e timeout -> (if args.Head = "git" then env <- e); fakeGitleaks exe args cwd e timeout
            let head = git (at ws "shop-api") [ "rev-parse"; "HEAD" ]
            committed ws "shop-api" "src/new.txt"
            Secrets.scanRepoHistory runner (Some "gitleaks") ws "shop-api" (Some head) "HEAD" |> ignore
            let setting (name: string) =
                env
                |> List.tryPick (fun (k, v) -> if v = name && k.StartsWith "GIT_CONFIG_KEY_" then Some(k.Replace("KEY", "VALUE")) else None)
                |> Option.bind (fun key -> env |> List.tryFind (fun (k, _) -> k = key) |> Option.map snd)
            for name, value in
                [ "color.ui", "false"; "color.diff", "false"; "diff.noprefix", "false"; "diff.srcPrefix", "a/shop-api/"; "diff.dstPrefix", "b/shop-api/"; "core.commitGraph", "false" ] do
                Assert.Equal(Some value, setting name)
            // each name once: the scanner's own repository wins over a cleared variable
            Assert.Equal(env.Length, env |> List.distinctBy fst |> List.length))

    [<Fact>]
    let ``the git settings of the developer do not reach the tests`` () =
        workspace NoGit (fun ws -> Assert.Equal("", git (at ws "shop-api") [ "config"; "--default"; ""; "--get"; "user.signingkey" ]))
        Assert.Equal("1", Environment.GetEnvironmentVariable "GIT_CONFIG_NOSYSTEM")
        Assert.False(String.IsNullOrEmpty(Environment.GetEnvironmentVariable "GIT_CONFIG_GLOBAL"))

// ---------------------------------------------------------------------------
// The real gitleaks
// ---------------------------------------------------------------------------

/// Skipped, and listed as skipped, where gitleaks is not installed.
type GitleaksFactAttribute() as this =
    inherit FactAttribute()
    do if (Tools.resolveExecutable "gitleaks").IsNone then this.Skip <- "gitleaks is not installed"

module RealGitleaks =
    /// A token no file of this repository holds.
    let private token () =
        let letters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz0123456789"
        "ghp" + "_" + String(Array.init 36 (fun _ -> letters[RandomNumberGenerator.GetInt32 letters.Length]))

    let private settings : (string * (string -> unit)) list =
        [ "plain", ignore
          "colours", fun d -> git d [ "config"; "color.ui"; "always" ] |> ignore
          "no diff", fun d -> write (at d ".git/info/attributes") "* -diff\n"
          "textconv", fun d ->
              write (at d ".git/info/attributes") "* diff=x\n"
              git d [ "config"; "diff.x.textconv"; "true" ] |> ignore
          "external", fun d -> git d [ "config"; "diff.external"; "true" ] |> ignore
          "no prefix", fun d -> git d [ "config"; "diff.noprefix"; "true" ] |> ignore ]

    [<GitleaksFact>]
    let ``a secret committed and then removed is found, whatever the settings`` () =
        for name, set in settings do
            for repo in [ "shop-api"; "." ] do
                workspace Ignores (fun ws ->
                    let dir = at ws repo
                    set dir
                    let head = git dir [ "rev-parse"; "HEAD" ]
                    write (at dir "src/k.txt") $"first line\ntoken = \"{token ()}\"\n"
                    commitAll dir "secret"
                    write (at dir "src/k.txt") "first line\n"
                    commitAll dir "gone"
                    let outcome =
                        if repo = "." then Secrets.scanHistory Secrets.realRunner (Secrets.gitleaksExe ()) ws head
                        else Secrets.scanRepoHistory Secrets.realRunner (Secrets.gitleaksExe ()) ws repo (Some head) "HEAD"
                    match outcome with
                    | Secrets.Findings(f :: _) ->
                        Assert.Equal((if repo = "." then "src/k.txt" else "shop-api/src/k.txt"), f.File)
                        Assert.Equal(2, f.Line)
                        Assert.True(f.Commit.IsSome, name)
                    | other -> failwith $"{name} in {repo}: {other}")

    [<GitleaksFact>]
    let ``the pre-commit hook finds a staged secret, whatever the settings`` () =
        for name, set in settings do
            workspace NoGit (fun ws ->
                let api = at ws "shop-api"
                set api
                write (at api "src/clean.txt") "nothing\n"
                git api [ "add"; "." ] |> ignore
                let code, text = Secrets.gitPreCommit api
                Assert.True((code = 0), $"{name}: {text}")
                write (at api "src/k.txt") $"first line\ntoken = \"{token ()}\"\n"
                git api [ "add"; "." ] |> ignore
                let code, text = Secrets.gitPreCommit api
                Assert.Equal(1, code)
                Assert.True(text.Contains "shop-api/src/k.txt:2 (github-pat)", $"{name}: {text}"))

    [<GitleaksFact>]
    let ``a range git cannot read is a failed scan, not a clean one`` () =
        workspace Ignores (fun ws ->
            match Secrets.scanHistory Secrets.realRunner (Secrets.gitleaksExe ()) ws (String('1', 40)) with
            | Secrets.ScanFailed _ -> ()
            | other -> failwith $"{other}")

[<Fact>]
let ``history of a repo whose baseline commit is gone is a failed scan, never a clean one`` () =
    workspace NoGit (fun ws ->
        let head = git (at ws "shop-api") [ "rev-parse"; "HEAD" ]
        let scan (from: string option) = Secrets.scanRepoHistory fakeGitleaks (Some "gitleaks") ws "shop-api" from head
        Assert.Equal(Secrets.Clean, scan (Some head))
        Assert.Equal(Secrets.Clean, scan None)
        match scan (Some(String('1', 40))) with
        | Secrets.ScanFailed _ -> ()
        | other -> failwith $"expected a failed scan, got {other}")

[<Fact>]
let ``in a workspace without git the record of a gate answer is the tool's own write`` () =
    workspace NoGit (fun ws ->
        dispatch ws
        accepted (finish ws)
        let d = { GateRecords.basic ws DateTime.UtcNow session "gate_verdict" "review-spec" "wf" with Answer = "approve" }
        Assert.True((GateRecords.write ws d) |> Result.isOk)
        match Protected.betweenStepsNow ws session DateTime.UtcNow with
        | Some(changes, _) -> Assert.Equal<string list>([], changes |> List.map fst)
        | None -> failwith "no session baseline")

// ---------------------------------------------------------------------------
// Spec 011: the ids of parallel_tasks against the tracker
// ---------------------------------------------------------------------------

/// Skipped, and listed as skipped, on Windows: the fake `br` is a shell script.
type ShellFactAttribute() as this =
    inherit FactAttribute()
    do if OperatingSystem.IsWindows() then this.Skip <- "the fake br is a shell script"

[<ShellFact>]
let ``with tracker beads step done refuses a task id br does not find, and only warns when br cannot be asked`` () =
    workspaceWith NoGit table "      required_outputs: [parallel_tasks]\n" true (fun ws ->
        let br = at ws "bin/br"
        let setBr (body: string) =
            write br ("#!/bin/sh\n" + body)
            makeExecutable br
        write (at ws ".agents/tools.yml") ("tools:\n  - id: br\n    kind: tracker-cli\n    applies_if: \"tracker.type=beads\"\n    probe: { argv: [\"" + br + "\", \"capabilities\"], expect_exit: 0 }\n")
        let setTracker (kind: string) = write (Repos.manifestPath ws) ((manifestText table).TrimEnd('}') + "},\"tracker\":{\"type\":\"" + kind + "\"}}")
        setTracker "beads"
        setBr "case \"$2\" in demo-1) echo '[{\"id\":\"demo-1\"}]' ;; *) printf '{\"error\":{\"code\":\"ISSUE_NOT_FOUND\",\"context\":{\"searched_id\":\"%s\"}}}' \"$2\" >&2; exit 3 ;; esac\n"
        let card = at (Runs.sessionDir ws session) $"runs/{card1}/card.json"
        dispatch ws
        Assert.Contains("\"task_ids\"", File.ReadAllText card)
        Assert.Contains("never a T001 label", File.ReadAllText(at (Runs.sessionDir ws session) $"runs/{card1}/brief.md"))
        let finishWith (id: string) =
            write (Runs.handoffPath (Runs.sessionDir ws session) card1)
                ("""{"task_id":"T001","result":"done","summary":"plan","artifacts":[],"modules_loaded":[],"outputs":{"parallel_tasks":[{"id":"ID","title":"x","files":["a"]}]}}""".Replace("ID", id))
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = card1; Verdict = None } DateTime.UtcNow with
            | Ok r -> r
            | Error e -> failwith e.Message
        let refused = finishWith "T007"
        Assert.Equal("rejected", refused.State)
        has "unknown_task_id: `br show T007`" refused.Reasons
        // br fails for another reason: visible, no refusal
        setBr "echo locked; exit 5\n"
        match nextOf ws (Some card1) false with
        | Ok keys -> Assert.Contains(card1, keys)
        | Error e -> failwith e
        let warned = finishWith "T007"
        accepted warned
        Assert.Contains("WARN the task ids of", warned.Next)
        // T039: the run's own issue could not be checked either, and the human is told, here and in the report.
        Assert.Contains($"WARN the tracker does not match the run '{card1}': task T001: not closed: br close exited 5", warned.Next)
        let run = match Runs.tryReadRun (Runs.sessionDir ws session) card1 with Some(Ok r) -> r | other -> failwith $"{other}"
        Assert.Contains($"- `{card1}`: task T001: not closed: br close exited 5; the next step next or step done tries again", Report.trackerSection [ run ])
        let check (status: string) =
            setBr $"echo '[{{\"id\":\"T001\",\"status\":\"{status}\"}}]'\n"
            let tracker: Runs.Tracker = { Type = "beads"; Exe = Some br }
            fst (Runs.mirrorTracker tracker ws DateTime.UtcNow (Some "done") run)
        Assert.Equal(None, Runs.mirrorWarning (check "closed"))
        Assert.Empty(Report.trackerSection [ check "closed" ])
        Assert.Contains("expected closed for result done", (Runs.mirrorWarning (check "open")).Value)
        Assert.Contains("task_ids_unchecked", File.ReadAllText(at (Runs.sessionDir ws session) "events.jsonl")))

// ---------------------------------------------------------------------------
// Spec 011: what claiming, closing and rendering write is no card's change
// ---------------------------------------------------------------------------

/// Skipped, and listed as skipped, without the real `br` and `pwsh`.
type RealTrackerFactAttribute() as this =
    inherit FactAttribute()
    do
        if (Tools.resolveExecutable "br").IsNone || (Tools.resolveExecutable "pwsh").IsNone || OperatingSystem.IsWindows() then
            this.Skip <- "br or pwsh is not installed"

module TrackerFiles =
    let private tasksFile = "specs/001-x/tasks.md"
    let private outside (path: string) = $"file_outside_declared_set: {path}"

    let private rendered (state: string) =
        "# Tasks: x\n\n> **Authority:** beads rust (`br`) holds the task graph. This file is **rendered** from it.\n\n## Task checklist\n\n- [" + state + "] T001 `demo-1` Model\n"

    let private handmade (state: string) = "# Tasks: x\n\n- [" + state + "] T001 Model\n"

    /// The root holds `.beads/` and a committed `tasks.md`; two cards of a batch are out, each in a repo of its own.
    let private withTracker (tracker: string) (deliversCode: bool) (tasks: string) (f: string -> unit) =
        workspaceWith Ignores table "" deliversCode (fun ws ->
            write (Repos.manifestPath ws) ("""{"host":"copilot","hosts":["copilot"],"workspace":{"repos":""" + table + "},\"tracker\":{\"type\":\"" + tracker + "\"}}")
            setCards ws [ 1, [ "shop-api/src/**" ]; 2, [ "apps/web/src/**" ] ]
            write (at ws ".specify/feature.json") """{"feature_directory":"specs/001-x"}"""
            write (at ws tasksFile) tasks
            write (at ws ".beads/issues.jsonl") "{\"id\":\"demo-1\",\"status\":\"open\"}\n"
            commitAll ws "plan"
            dispatch ws
            f ws)

    /// What the text of the implement preset has an agent do: claim, render, close, render.
    let private claimAndClose (ws: string) (tasks: string) =
        write (at ws ".beads/issues.jsonl") "{\"id\":\"demo-1\",\"status\":\"closed\"}\n"
        write (at ws ".beads/last-touched") "demo-1\n"
        write (at ws tasksFile) tasks

    let private card2 = "fan__impl__2"

    [<Fact>]
    let ``with tracker beads parallel cards that claim, close and render are accepted`` () =
        withTracker "beads" true (rendered " ") (fun ws ->
            write (at ws "shop-api/src/a.txt") "card 1\n"
            write (at ws "apps/web/src/a.txt") "card 2\n"
            claimAndClose ws (rendered "x")
            // a file nobody declares still counts, for each of them
            write (at ws "docs/other.md") "x\n"
            for key in [ card1; card2 ] do Assert.Equal<string list>([ "docs/other.md" ], (doneWith ws key "").Reasons |> List.map (fun r -> r.Split(' ')[1])))
        withTracker "beads" true (rendered " ") (fun ws ->
            write (at ws "shop-api/src/a.txt") "card 1\n"
            write (at ws "apps/web/src/a.txt") "card 2\n"
            claimAndClose ws (rendered "x")
            for key in [ card1; card2 ] do accepted (doneWith ws key ""))

    [<Fact>]
    let ``with another tracker the same files are outside the declared set`` () =
        for tracker in [ "none"; "github" ] do
            withTracker tracker true (rendered " ") (fun ws ->
                claimAndClose ws (rendered "x")
                let r = finish ws
                has (outside ".beads/issues.jsonl") r.Reasons
                has (outside tasksFile) r.Reasons)

    [<Fact>]
    let ``a tasks file that is hand-made before or after the card is still counted`` () =
        for before, after in [ handmade " ", handmade "x"; handmade " ", rendered "x"; rendered " ", handmade "x" ] do
            withTracker "beads" true before (fun ws ->
                claimAndClose ws after
                let r = finish ws
                has (outside tasksFile) r.Reasons
                hasNot ".beads" r.Reasons)

    [<Fact>]
    let ``only the tasks file of the active feature is excused`` () =
        withTracker "beads" true (rendered " ") (fun ws ->
            claimAndClose ws (rendered "x")
            write (at ws "specs/002-y/tasks.md") (rendered " ")
            write (at ws "shop-api/.beads/issues.jsonl") "{}\n"
            let r = finish ws
            has (outside "specs/002-y/tasks.md") r.Reasons
            has (outside "shop-api/.beads/issues.jsonl") r.Reasons
            hasNot tasksFile r.Reasons)

    [<Fact>]
    let ``a secret in the tracker database or the rendered file is found`` () =
        withTracker "beads" true (rendered " ") (fun ws ->
            claimAndClose ws (rendered "x" + secret + "\n")
            write (at ws ".beads/issues.jsonl") $"{{\"id\":\"demo-1\",\"title\":\"{secret}\"}}\n"
            let r = finish ws
            has "secret_detected: .beads/issues.jsonl:1" r.Reasons
            has $"secret_detected: {tasksFile}" r.Reasons)

    [<Fact>]
    let ``a lane without code and a diagnose run may write the tracker database`` () =
        withTracker "beads" false (rendered " ") (fun ws ->
            claimAndClose ws (rendered "x")
            write (at ws "other.txt") "x\n"
            let r = finish ws
            has "non_code_lane_changed_file: other.txt" r.Reasons
            hasNot ".beads" r.Reasons)
        for tracker, refused in [ "beads", false; "none", true ] do
            withTracker tracker true (rendered " ") (fun ws ->
                let card = at (Runs.sessionDir ws session) $"runs/{card1}/card.json"
                write card ("{\"diagnose\":true," + (File.ReadAllText card).Substring(1))
                claimAndClose ws (rendered "x")
                let r = finish ws
                (if refused then has else hasNot) "diagnose_changed_tracked_file: .beads/issues.jsonl" r.Reasons
                (if refused then has else hasNot) $"diagnose_changed_tracked_file: {tasksFile}" r.Reasons)

    [<Fact>]
    let ``without a record of the active feature every rendered tasks file is excused, a hand-made one is not`` () =
        withTracker "beads" true (rendered " ") (fun ws ->
            File.Delete(at ws ".specify/feature.json")
            write (at ws "specs/002-y/tasks.md") (handmade " ")
            commitAll ws "another feature"
            // a retry takes a new baseline, with the rendered files of that moment
            write (at ws "docs/other.md") "x\n"
            has (outside "docs/other.md") (finish ws).Reasons
            File.Delete(at ws "docs/other.md")
            match nextOf ws (Some card1) false with
            | Ok keys -> Assert.Contains(card1, keys)
            | Error e -> failwith e
            claimAndClose ws (rendered "x")
            write (at ws "specs/002-y/tasks.md") (handmade "x")
            let r = finish ws
            has (outside "specs/002-y/tasks.md") r.Reasons
            hasNot tasksFile r.Reasons)

    [<Fact>]
    let ``after a retry the tracker's files are still excused`` () =
        withTracker "beads" true (rendered " ") (fun ws ->
            write (at ws "docs/other.md") "x\n"
            has (outside "docs/other.md") (finish ws).Reasons
            File.Delete(at ws "docs/other.md")
            match nextOf ws (Some card1) false with
            | Ok keys -> Assert.Contains(card1, keys)
            | Error e -> failwith e
            claimAndClose ws (rendered "x")
            accepted (finish ws))

    /// The whole text of the implement preset with the real programs, in a project without a repo table.
    [<RealTrackerFact>]
    let ``an implement card that claims, renders, closes and renders with the real br is accepted`` () =
        let script =
            let rec up (d: DirectoryInfo) =
                let f = Path.Combine(d.FullName, "core", "skills", "tasks-beads", "scripts", "Render-TasksFromBr.ps1")
                if File.Exists f && Directory.Exists(Path.Combine(d.FullName, "tests")) then f else up d.Parent
            up (DirectoryInfo AppContext.BaseDirectory)
        for feature in [ true; false ] do
            workspaceWith Gitlinks "" "" true (fun ws ->
                let run (exe: string) (args: string list) =
                    let code, out = Tools.runArgvStdout (Tools.resolveExecutable exe).Value args ws 60000
                    Assert.True((code = Some 0), $"{exe}: {out}")
                    out.Trim()
                let br (args: string list) = run "br" args
                write (Repos.manifestPath ws) """{"host":"copilot","hosts":["copilot"],"tracker":{"type":"beads"}}"""
                br [ "init"; "--prefix"; "demo" ] |> ignore
                let id = br [ "create"; "First"; "-t"; "task"; "-l"; "speckit:x"; "--silent" ]
                br [ "create"; "Second"; "-t"; "task"; "-l"; "speckit:x"; "--silent" ] |> ignore
                let render () =
                    run "pwsh" [ "-NoProfile"; "-NonInteractive"; "-File"; script; "-FeatureLabel"; "speckit:x"; "-OutFile"; "specs/x/tasks.md"; "-FeatureTitle"; "Demo" ] |> ignore
                render ()
                if feature then write (at ws ".specify/feature.json") """{"feature_directory":"specs/x"}"""
                let card = at (Runs.sessionDir ws session) $"runs/{card1}/card.json"
                write card (File.ReadAllText(card).Replace("\"T001\"", "\"" + id + "\"").Replace("shop-api/src/**", "src/**"))
                commitAll ws "base"
                dispatch ws
                br [ "update"; id; "--claim" ] |> ignore
                render ()
                write (at ws "src/new.txt") "fine\n"
                br [ "close"; id; "--reason"; "done" ] |> ignore
                render ()
                Assert.Contains("- [x] T001", File.ReadAllText(at ws "specs/x/tasks.md"))
                Assert.Contains("issues.jsonl", git ws [ "status"; "--porcelain"; "-uall" ])
                handoff ws card1 id ""
                match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = card1; Verdict = None } DateTime.UtcNow with
                | Ok r -> accepted r
                | Error e -> failwith e.Message)

/// Spec 011: the need of `python-yaml` in the catalog's own tools.yml, with a probe that fails.
[<ShellFact>]
let ``without PyYAML an implement card is handed out and a tasks card is not`` () =
    for role, needed in [ "implement", false; "planning", true ] do
        workspace NoGit (fun ws ->
            let catalog =
                let rec up (d: DirectoryInfo) =
                    if File.Exists(at d.FullName "core/tools.yml") && Directory.Exists(at d.FullName "tests") then at d.FullName "core/tools.yml" else up d.Parent
                File.ReadAllText(up (DirectoryInfo AppContext.BaseDirectory)).Replace("\r\n", "\n")
            let entry = catalog.Substring(catalog.IndexOf("  - id: python-yaml\n", StringComparison.Ordinal))
            let entry = entry.Substring(0, entry.IndexOf("\n\n", StringComparison.Ordinal))
            Assert.Contains("probe: { builtin: python_yaml }", entry)
            write (at ws ".agents/tools.yml") ("tools:\n" + entry.Replace("{ builtin: python_yaml }", "{ argv: [\"false\"], expect_exit: 0 }") + "\n")
            for file in [ ".agents/registry.json"; $"_code_agent/{session}/runs/{card1}/card.json"; $"_code_agent/{session}/runs/fan__impl__9/card.json" ] do
                write (at ws file) (File.ReadAllText(at ws file).Replace("\"implement\"", "\"" + role + "\""))
            match nextOf ws None false with
            | Ok keys when not needed -> Assert.Contains(card1, keys)
            | Error e when needed -> Assert.Contains("required tool 'python-yaml'", e)
            | other -> failwith $"{role}: {other}")

// ---------------------------------------------------------------------------
// Spec 011 contracts/implement-lifecycle.md: reins claims and closes the issue of an implement card
// ---------------------------------------------------------------------------

/// Skipped, and listed as skipped, without `pwsh`.
type PwshFactAttribute() as this =
    inherit FactAttribute()
    do if (Tools.resolveExecutable "pwsh").IsNone || OperatingSystem.IsWindows() then this.Skip <- "pwsh is not installed"

module IssueLifecycleCards =
    let private card2 = "fan__impl__2"
    let private card9 = "fan__impl__9"

    /// A fake `br` (`capabilities` is the probe of the catalog, once in a while) that keeps a status per issue in `bin/state-<id>`, writes every call to `bin/calls`, and answers with
    /// `bin/<verb>-<id>` when that script is there.
    let private fakeBr = """#!/bin/sh
d=$(dirname "$0")
echo "$*" >> "$d/calls"
status() { cat "$d/state-$1" 2>/dev/null || echo open; }
reason() { printf '{"error":{"code":"VALIDATION_FAILED","message":"m","context":{"reason":"%s"}}}' "$1" >&2; exit 4; }
needs() { [ "$(status "$2")" = closed ] || reason "cannot claim blocked issue: $2"; }
if [ -f "$d/$1-$2" ]; then . "$d/$1-$2"; fi
case "$1" in
  update) echo in_progress > "$d/state-$2"; echo "[{\"id\":\"$2\",\"status\":\"in_progress\"}]" ;;
  close) echo closed > "$d/state-$2"; echo "[{\"id\":\"$2\",\"status\":\"closed\"}]" ;;
  show)
    shift; sep=; printf '['
    for id in "$@"; do
      [ "$id" = --json ] || { printf '%s{"id":"%s","status":"%s","labels":["speckit:001-x"]}' "$sep" "$id" "$(status "$id")"; sep=,; }
    done
    echo ']' ;;
  blocked) cat "$d/blocked" 2>/dev/null ;;
esac
"""

    let private withBrStep (extraStep: string) (tracker: string) (cards: (int * string list) list) (f: string -> unit) =
        workspaceWith Ignores table extraStep true (fun ws ->
            write (at ws "bin/br") fakeBr
            makeExecutable (at ws "bin/br")
            write (at ws ".agents/tools.yml") ("tools:\n  - id: br\n    kind: tracker-cli\n    applies_if: \"tracker.type=beads\"\n    probe: { argv: [\"" + at ws "bin/br" + "\", \"capabilities\"], expect_exit: 0 }\n")
            write (Repos.manifestPath ws) ("""{"host":"copilot","hosts":["copilot"],"workspace":{"repos":""" + table + "},\"tracker\":{\"type\":\"" + tracker + "\"}}")
            write (at ws ".gitignore") (File.ReadAllText(at ws ".gitignore") + "/bin/\n/.agents/\n")
            setCards ws cards
            commitAll ws "plan"
            f ws)

    let private withBr = withBrStep ""

    let private answer (ws: string) (call: string) (script: string) = write (at ws $"bin/{call}") script
    let private noAnswer (ws: string) (call: string) = File.Delete(at ws $"bin/{call}")

    let private calls (ws: string) : string list =
        let f = at ws "bin/calls"
        if File.Exists f then File.ReadAllLines f |> Array.filter (fun l -> l <> "capabilities") |> Array.toList else []

    let private forget (ws: string) = File.Delete(at ws "bin/calls")
    let private statusIn (ws: string) (id: string) = (File.ReadAllText(at ws $"bin/state-{id}")).Trim()
    let private events (ws: string) (kind: string) =
        File.ReadAllLines(at (Runs.sessionDir ws session) "events.jsonl") |> Array.filter (fun l -> l.Contains $"\"{kind}\"") |> Array.toList

    let private next (ws: string) (retry: string option) =
        match Steps.nextWith false (nextOptions ws retry) DateTime.UtcNow with
        | Ok r -> r
        | Error e -> failwith $"step next was refused: {e.Message}"

    let private keysOf (r: Steps.NextResult) = r.Cards |> List.map (fun c -> c["key"].GetValue<string>())
    let private hasRun (ws: string) (key: string) = File.Exists(Runs.runPath (Runs.sessionDir ws session) key)
    /// (mirrored, detail) of the run's last tracker check.
    let private mirrorOf (ws: string) (key: string) : bool * string =
        let t = (runOf ws key).Extra["tracker"].AsObject()
        let mirrored = t["mirrored"].GetValue<bool>()
        let detail = t["detail"].GetValue<string>()
        mirrored, detail
    let private three = [ 1, [ "shop-api/src/**" ]; 2, [ "apps/web/src/**" ] ]
    let private one = [ 1, [ "shop-api/src/**" ] ]

    [<ShellFact>]
    let ``an implement card is claimed once, a card that is out makes no call, an accepted one is closed`` () =
        withBr "beads" one (fun ws ->
            Assert.Equal<string list>([ card1; card9 ], keysOf (next ws None))
            Assert.Equal<string list>([ "update T001 --claim --json"; "update T009 --claim --json" ], calls ws |> List.filter (fun c -> c.StartsWith "update"))
            Assert.True(fst (mirrorOf ws card1))
            let brief = File.ReadAllText(at (Runs.sessionDir ws session) $"runs/{card1}/brief.md")
            Assert.Contains("- Tracker: reins claimed the br issue T001 and closes it after it accepts your handoff", brief)
            Assert.Contains("Do not claim, close or render", brief)
            forget ws
            Assert.Equal<string list>([ card1; card9 ], keysOf (next ws None))
            Assert.Empty(calls ws)
            write (at ws "shop-api/src/a.txt") "work\n"
            accepted (finish ws)
            Assert.Equal<string list>(
                [ $"close T001 --reason=reins accepted run {card1} of session s1 --session=s1 --json"; "show T001 --json"; "show T001 --json" ], calls ws)
            Assert.Equal("closed", statusIn ws "T001")
            Assert.False(IssueLifecycle.isClosePending (runOf ws card1))
            Assert.Equal((true, "status closed"), mirrorOf ws card1)
            // nothing is left to do for a closed issue
            forget ws
            accepted (finish ws)
            next ws None |> ignore
            Assert.Empty(calls ws))

    [<ShellFact>]
    let ``a rejected handoff changes nothing in br, and the card that goes out again is not claimed again`` () =
        withBr "beads" one (fun ws ->
            next ws None |> ignore
            forget ws
            write (at ws "docs/other.md") "x\n"
            has "docs/other.md" (finish ws).Reasons
            Assert.Empty(calls ws)
            Assert.Contains(card1, keysOf (next ws None))
            Assert.Empty(calls ws)
            Assert.Equal("in_progress", statusIn ws "T001"))

    [<ShellFact>]
    let ``another tracker and a card without a task id make no call`` () =
        for tracker, role, task, claims in
            [ "beads", "implement", Some "demo-1", true; "beads", "infra", Some "demo-1", false; "beads", "test", Some "demo-1", false
              "none", "implement", Some "demo-1", false; "beads", "implement", None, false; "beads", "implement", Some " ", false ] do
            Assert.Equal(claims, IssueLifecycle.applies { Type = tracker; Exe = None } role task)
        for tracker in [ "none"; "github" ] do
            withBr tracker one (fun ws ->
                next ws None |> ignore
                Assert.DoesNotContain("- Tracker:", File.ReadAllText(at (Runs.sessionDir ws session) $"runs/{card1}/brief.md"))
                accepted (finish ws)
                Assert.Empty(calls ws))
        withBr "beads" one (fun ws ->
            for key in [ card1; card9 ] do
                let card = at (Runs.sessionDir ws session) $"runs/{key}/card.json"
                let o = JsonNode.Parse(File.ReadAllText card).AsObject()
                o["item"].AsObject().Remove "id" |> ignore
                write card (o.ToJsonString())
            next ws None |> ignore
            Assert.Empty(calls ws))

    [<ShellFact>]
    let ``a card whose issue waits for a card of the batch is held and offered when that one is closed`` () =
        withBr "beads" three (fun ws ->
            answer ws "update-T002" "needs T002 T001\n"
            let first = next ws None
            Assert.Equal<string list>([ card1; card9 ], keysOf first)
            let h = Assert.Single first.Held
            Assert.Equal((card2, "T002", "T001", card1, None), (h.Key, h.TaskId, h.HeldBy, h.HeldByKey, h.Overlap))
            Assert.Empty first.NotIssued
            Assert.False(hasRun ws card2)
            Assert.Single(events ws "batch_serialized") |> fun e -> Assert.Contains("\"reason\":\"dependency\"", e)
            let text = Steps.render session false first
            Assert.Contains("do not dispatch the held cards fan__impl__2 (waits for T001): their issues depend on it", text)
            // still held, and told once in the journal
            Assert.Single((next ws None).Held) |> ignore
            Assert.Single(events ws "batch_serialized") |> ignore
            // a br that fails now does not let it go: the blocker is known, and its card is still out
            answer ws "update-T002" "exit 5\n"
            Assert.Equal<string list>([ card2 ], (next ws None).Held |> List.map (fun h -> h.Key))
            Assert.False(hasRun ws card2)
            answer ws "update-T002" "needs T002 T001\n"
            write (at ws "shop-api/src/a.txt") "work\n"
            accepted (finish ws)
            let later = next ws None
            Assert.Contains(card2, keysOf later)
            Assert.Empty later.Held
            Assert.Equal("in_progress", statusIn ws "T002")
            write (at ws "apps/web/src/a.txt") "work\n"
            accepted (doneWith ws card2 "")
            Assert.Equal("closed", statusIn ws "T002"))

    [<ShellFact>]
    let ``a card blocked from outside or assigned to somebody else is not handed out, the others are`` () =
        withBr "beads" three (fun ws ->
            answer ws "update-T001" "reason 'cannot claim blocked issue: T077, T078'\n"
            answer ws "update-T002" "reason 'issue T002 already assigned to Some One'\n"
            let r = next ws None
            Assert.Equal<string list>([ card9 ], keysOf r)
            Assert.Empty r.Held
            Assert.Equal<string list>([ card1; card2 ], r.NotIssued |> List.map (fun n -> n.Key))
            for key in [ card1; card2 ] do Assert.False(hasRun ws key)
            let text = Steps.render session true r
            Assert.Contains("not_issued", text)
            Assert.Contains("T001 is blocked in br by T077, T078", text)
            Assert.Contains("br dep remove T001 T078", text)
            Assert.Contains("T002 is assigned to Some One in br", text)
            next ws None |> ignore
            Assert.Equal(2, (events ws "card_not_issued").Length)
            // the human removed the dependency
            noAnswer ws "update-T001"
            Assert.Contains(card1, keysOf (next ws None)))

    [<ShellFact>]
    let ``cards with a blocked issue are left out with one call, before they are prepared`` () =
        withBr "beads" three (fun ws ->
            let blocked (pairs: (string * string) list) =
                let one (id: string, by: string) = $"{{\"id\":\"{id}\",\"status\":\"open\",\"blocked_by\":[\"{by}\"]}}"
                write (at ws "bin/blocked") $"""[{String.Join(",", List.map one pairs)}]"""
            blocked [ "T002", "T001"; "T009", "T077" ]
            let r = next ws None
            Assert.Equal<string list>([ card1 ], keysOf r)
            Assert.Equal((card2, "T001"), (Assert.Single r.Held |> fun h -> h.Key, h.HeldBy))
            Assert.Equal(card9, (Assert.Single r.NotIssued).Key)
            Assert.Equal<string list>([ "blocked --limit 0 --json"; "update T001 --claim --json" ], calls ws |> List.truncate 2)
            Assert.DoesNotContain(calls ws, fun c -> c.StartsWith "update T002" || c.StartsWith "update T009")
            // a card that is out stays out, whatever br says now
            blocked [ "T001", "T077"; "T002", "T001"; "T009", "T077" ]
            Assert.Equal<string list>([ card1 ], keysOf (next ws None)))

    [<ShellFact>]
    let ``when no card can go out step next stops with what the human can do`` () =
        withBr "beads" three (fun ws ->
            answer ws "update-T001" "reason 'cannot claim blocked issue: T077'\n"
            answer ws "update-T002" "needs T002 T001\n"
            answer ws "update-T009" "reason 'issue T009 already assigned to someone'\n"
            for _ in 1..2 do
                match nextOf ws None false with
                | Error e ->
                    Assert.Contains("no card can be handed out, stop and ask the human", e)
                    Assert.Contains("T077 is not in this batch: the human finishes it, or removes the dependency (br dep remove T001 T077)", e)
                    Assert.Contains($"card {card2} waits for the issue T001 of card {card1}", e)
                    Assert.Contains("assigned to someone", e)
                | Ok keys -> failwith $"handed out: {keys}"
            for key in [ card1; card2; card9 ] do Assert.False(hasRun ws key))

    [<ShellFact>]
    let ``a card held for its files goes out when the card it waits for is blocked`` () =
        withBr "beads" [ 1, [ "shop-api/src/**" ]; 2, [ "shop-api/src/a.txt" ] ] (fun ws ->
            // T001 is offered first and overlaps T002, and its issue waits for T002
            answer ws "update-T001" "needs T001 T002\n"
            let r = next ws None
            Assert.Equal<string list>([ card2; card9 ], keysOf r |> List.sort)
            let h = Assert.Single r.Held
            Assert.Equal((card1, "T002"), (h.Key, h.HeldBy))
            write (at ws "shop-api/src/a.txt") "work\n"
            accepted (doneWith ws card2 "")
            Assert.Contains(card1, keysOf (next ws None)))

    [<ShellFact>]
    let ``a tracker that fails, is gone or hangs does not stop the card`` () =
        let check (name: string) (prepare: string -> unit) (detail: string) =
            withBr "beads" one (fun ws ->
                prepare ws
                Assert.Contains(card1, keysOf (next ws None))
                let mirrored, told = mirrorOf ws card1
                Assert.False(mirrored, name)
                Assert.Contains(detail, told)
                Assert.NotEmpty(events ws "tracker_mirror" |> List.filter (fun e -> e.Contains(card1) && e.Contains("\"ok\":false")))
                accepted (finish ws))
        check "unknown" (fun ws -> answer ws "update-T001" "echo '{\"error\":{\"code\":\"ISSUE_NOT_FOUND\",\"message\":\"Issue not found: T001\"}}' >&2; exit 3\n") "Issue not found: T001"
        check "locked" (fun ws -> answer ws "update-T001" "echo locked; exit 5\n") "br update --claim exited 5"
        check "missing" (fun ws -> File.Delete(at ws "bin/br")) "not found"

    [<ShellFact>]
    let ``a hanging tracker costs one command its time limit, once`` () =
        withBr "beads" one (fun ws ->
            for id in [ "a"; "b" ] do answer ws $"update-{id}" "sleep 30\n"
            let work = IssueLifecycle.startWithin 700 ws { Type = "beads"; Exe = Some (at ws "bin/br") }
            let clock = Diagnostics.Stopwatch.StartNew()
            for id in [ "a"; "b" ] do
                match IssueLifecycle.claim work id with
                | IssueLifecycle.NotClaimed why -> Assert.Contains("did not answer in time", why)
                | other -> failwith $"{other}"
            Assert.InRange(clock.ElapsedMilliseconds, 600L, 6000L)
            Assert.Equal<string list>([ "update a --claim --json" ], calls ws)
            Assert.Equal(0, IssueLifecycle.remainingMs work))

    [<ShellFact>]
    let ``a slow tracker uses up the time of the command, a quick one does not`` () =
        withBr "beads" one (fun ws ->
            answer ws "update-slow" "sleep 2\n"
            let work = IssueLifecycle.startWithin 9000 ws { Type = "beads"; Exe = Some (at ws "bin/br") }
            Assert.Equal(IssueLifecycle.Claimed, IssueLifecycle.claim work "quick")
            let before = IssueLifecycle.remainingMs work
            Assert.Equal(IssueLifecycle.Claimed, IssueLifecycle.claim work "slow")
            Assert.InRange(IssueLifecycle.remainingMs work, 1, before - 900))

    [<ShellFact>]
    let ``a close that fails leaves the work accepted and is tried again by the next command`` () =
        withBr "beads" one (fun ws ->
            next ws None |> ignore
            answer ws "close-T001" "echo '{\"closed\":[],\"skipped\":[{\"id\":\"T001\",\"reason\":\"blocked by: T077\"}]}'; echo '{\"error\":{\"code\":\"NOTHING_TO_DO\",\"message\":\"m\"}}' >&2; exit 3\n"
            let r = finish ws
            accepted r
            Assert.Equal("closed", r.State)
            Assert.Contains("not closed: blocked by: T077", r.Next)
            Assert.True(IssueLifecycle.isClosePending (runOf ws card1))
            let recorded = (events ws "tracker_mirror").Length
            next ws None |> ignore
            Assert.Equal(recorded, (events ws "tracker_mirror").Length)
            noAnswer ws "close-T001"
            next ws None |> ignore
            Assert.Equal("closed", statusIn ws "T001")
            Assert.Equal(None, Runs.mirrorWarning (runOf ws card1))
            forget ws
            next ws None |> ignore
            Assert.Empty(calls ws))

    [<ShellFact>]
    let ``already closed is in order, a deleted issue is told once and given up`` () =
        let skipped (why: string) = $"echo '{{\"closed\":[],\"skipped\":[{{\"id\":\"T001\",\"reason\":\"{why}\"}}]}}'; exit 3\n"
        withBr "beads" one (fun ws ->
            next ws None |> ignore
            write (at ws "bin/state-T001") "closed\n"
            answer ws "close-T001" (skipped "already closed")
            accepted (finish ws)
            Assert.Equal(None, Runs.mirrorWarning (runOf ws card1)))
        withBr "beads" one (fun ws ->
            next ws None |> ignore
            answer ws "close-T001" (skipped "already tombstone")
            Assert.Contains("the issue was deleted in br", (finish ws).Next)
            Assert.False(IssueLifecycle.isClosePending (runOf ws card1)))

    [<ShellFact>]
    let ``a crash between the acceptance and the close is made good by the next command`` () =
        for repairedBy in [ "next"; "done" ] do
            withBr "beads" one (fun ws ->
                next ws None |> ignore
                // the process ends in the middle of the close: the acceptance is on disk by then
                answer ws "close-T001" "cp \"$d/../_code_agent/s1/runs/fan__impl__1/run.json\" \"$d/run-at-close.json\"; exit 5\n"
                accepted (finish ws)
                let atClose = match Runs.tryReadRunAt (at ws "bin/run-at-close.json") with Some(Ok r) -> r | other -> failwith $"{other}"
                Assert.Equal(RunState.Closed, atClose.State)
                Assert.True(IssueLifecycle.isClosePending atClose)
                Runs.writeRun (Runs.sessionDir ws session) atClose
                noAnswer ws "close-T001"
                (if repairedBy = "next" then next ws None |> ignore else accepted (finish ws))
                Assert.Equal("closed", statusIn ws "T001")
                Assert.False(IssueLifecycle.isClosePending (runOf ws card1)))

    [<ShellFact>]
    let ``a pending close of an earlier engine run is made good, unless the task got a newer run`` () =
        for newer in [ false; true ] do
            withBr "beads" one (fun ws ->
                next ws None |> ignore
                accepted (finish ws)
                let run = runOf ws card1
                let extra = run.Extra.DeepClone().AsObject()
                extra[IssueLifecycle.closePending] <- JsonValue.Create "pending"
                let old = { run with Extra = extra; OpenedAt = "2026-01-01T00:00:00Z" }
                Runs.writeRunAt (at (Runs.sessionDir ws session) $"runs.archive/r0/{card1}/run.json") old
                if not newer then Directory.Delete(at (Runs.sessionDir ws session) $"runs/{card1}", true)
                forget ws
                let work = IssueLifecycle.start ws { Type = "beads"; Exe = Some (at ws "bin/br") }
                Assert.Empty(IssueLifecycle.repair work (Runs.sessionDir ws session) session DateTime.UtcNow)
                Assert.Equal(not newer, calls ws |> List.exists (fun c -> c.StartsWith "close T001")))

    [<ShellFact>]
    let ``a run with result failed is not closed, and a run the human starts again is claimed again`` () =
        withBr "beads" one (fun ws ->
            next ws None |> ignore
            write (Runs.handoffPath (Runs.sessionDir ws session) card1)
                """{"task_id":"T001","result":"failed","summary":"no","artifacts":[],"modules_loaded":[],"outputs":{}}"""
            Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = card1; Verdict = None } DateTime.UtcNow |> ignore
            Assert.DoesNotContain(calls ws, fun c -> c.StartsWith "close")
            Assert.Equal("in_progress", statusIn ws "T001")
            Assert.Contains($"- `{card1}`: task T001", Report.trackerSection [ { runOf ws card1 with State = RunState.Failed } ])
            // what `--retry` of a failed run leaves (it calls the engine): state dispatched, with the mark
            let run = runOf ws card1
            run.Extra[Steps.claimAgain] <- JsonValue.Create true
            Runs.writeRun (Runs.sessionDir ws session) { run with State = RunState.Dispatched; Attempt = 1 }
            forget ws
            // first somebody took the issue over, then it is free
            answer ws "update-T001" "reason 'issue T001 already assigned to someone'\n"
            let taken = next ws None
            Assert.Equal<string list>([ card9 ], keysOf taken)
            Assert.Equal(card1, (Assert.Single taken.NotIssued).Key)
            noAnswer ws "update-T001"
            Assert.Contains(card1, keysOf (next ws None))
            Assert.Equal(2, calls ws |> List.filter (fun c -> c = "update T001 --claim --json") |> List.length)
            forget ws
            next ws None |> ignore
            Assert.Empty(calls ws))

    [<ShellFact>]
    let ``the issue of a diagnose run is claimed and stays open for the fix`` () =
        withBrStep "      diagnose: true\n" "beads" one (fun ws ->
            next ws None |> ignore
            Assert.Contains("- Tracker: reins claimed the br issue T001 and leaves it open for the fix", File.ReadAllText(at (Runs.sessionDir ws session) $"runs/{card1}/brief.md"))
            forget ws
            // reins itself wrote .gitignore meanwhile (the folder of the code map): not the run's change either
            accepted (finish ws)
            Assert.DoesNotContain(calls ws, fun c -> c.StartsWith "close")
            Assert.Equal((true, "status in_progress"), mirrorOf ws card1)
            Assert.False(IssueLifecycle.isClosePending (runOf ws card1)))

    [<ShellFact>]
    let ``a card that is refused for another reason leaves no claimed issue`` () =
        withBr "beads" one (fun ws ->
            write (at ws "shop-api/src/a.txt") "changed by the human\n"
            Assert.Equal<string list>([ card9 ], keysOf (next ws None))
            Assert.Equal<string list>([ "update T009 --claim --json" ], calls ws |> List.filter (fun c -> c.StartsWith "update")))
        withBr "beads" one (fun ws ->
            Directory.Delete(at ws "shop-api/.git", true)
            Assert.True((nextOf ws None false) |> Result.isError)
            Assert.DoesNotContain(calls ws, fun c -> c.StartsWith "update"))

    [<ShellFact>]
    let ``an id that br could read as an option is not passed on`` () =
        withBr "beads" one (fun ws ->
            let work = IssueLifecycle.start ws { Type = "beads"; Exe = Some (at ws "bin/br") }
            for id in [ "--help"; "-x"; "a b"; "a;b"; "../x"; "a\n" ] do
                match IssueLifecycle.claim work id, IssueLifecycle.close work session card1 id with
                | IssueLifecycle.NotClaimed _, IssueLifecycle.StillOpen(_, false) -> ()
                | other -> failwith $"{id}: {other}"
            let reasons, _ = Runs.checkTaskIds { Type = "beads"; Exe = Some (at ws "bin/br") } ws [ "--help" ]
            has "unknown_task_id" reasons
            Assert.Empty(calls ws))

    // ---- tasks.md

    let private tasksFile = "specs/001-x/tasks.md"
    let private notice = "# Tasks: -My: title\n\n> **Authority:** beads rust (`br`) holds the task graph. This file is **rendered** from it.\n\n## Task checklist\n\n- [ ] T001 `T001` Model\n"

    /// A renderer that writes its parameters into the file, with the notice.
    let private withRenderer (f: string -> unit) =
        withBr "beads" three (fun ws ->
            write (at ws ".agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1")
                ("param([string]$FeatureLabel,[string]$OutFile,[string]$FeatureTitle,[switch]$SkipReadyAssert)\n"
                 + "Add-Content bin/renders \"$FeatureLabel|$OutFile|$FeatureTitle|$SkipReadyAssert\"\n"
                 + "if (Test-Path bin/render-fails) { Write-Host 'Render failed: no'; exit 1 }\n"
                 + "Add-Content $OutFile \"rendered again\"\n")
            f ws)

    let private renders (ws: string) = let f = at ws "bin/renders" in if File.Exists f then File.ReadAllLines f |> Array.toList else []

    [<PwshFact>]
    let ``tasks.md is rendered once per command, with its title, and is no card's change`` () =
        withRenderer (fun ws ->
            write (at ws tasksFile) notice
            commitAll ws "tasks"
            next ws None |> ignore
            let line = $"speckit:001-x|{tasksFile}|-My: title|True"
            Assert.Equal<string list>([ line ], renders ws)
            next ws None |> ignore
            Assert.Equal<string list>([ line ], renders ws)
            write (at ws "shop-api/src/a.txt") "work\n"
            write (at ws "apps/web/src/a.txt") "work\n"
            write (at ws ".beads/issues.jsonl") "{}\n"
            accepted (finish ws)
            Assert.Equal(2, (renders ws).Length)
            // the sibling was out while reins wrote both
            accepted (doneWith ws card2 "")
            Assert.Equal(3, (renders ws).Length))

    [<PwshFact>]
    let ``the rendered file of another feature than the active one is no card's change either`` () =
        withRenderer (fun ws ->
            write (at ws tasksFile) notice
            write (at ws "specs/002-y/plan.md") "# Plan\n"
            write (at ws ".specify/feature.json") """{"feature_directory":"specs/002-y"}"""
            commitAll ws "tasks"
            next ws None |> ignore
            accepted (finish ws)
            Assert.Equal(2, (renders ws).Length)
            accepted (doneWith ws card2 "")
            // an agent's edit still counts
            next ws None |> ignore
            File.AppendAllText(at ws tasksFile, "by hand\n")
            has $"file_outside_declared_set: {tasksFile}" (doneWith ws card9 "").Reasons)

    [<PwshFact>]
    let ``a hand-made tasks.md is not rendered, and a renderer that fails only warns`` () =
        withRenderer (fun ws ->
            write (at ws tasksFile) "# Tasks: x\n\n- [ ] T001 Model\n"
            commitAll ws "tasks"
            next ws None |> ignore
            Assert.Empty(renders ws)
            Assert.DoesNotContain("rendered again", File.ReadAllText(at ws tasksFile))
            write (at ws tasksFile) notice
            write (at ws "bin/render-fails") ""
            let work = IssueLifecycle.start ws { Type = "beads"; Exe = Some (at ws "bin/br") }
            Assert.Equal(IssueLifecycle.Claimed, IssueLifecycle.claim work "T001")
            let warn = Assert.Single(IssueLifecycle.renderChanged work)
            Assert.StartsWith($"WARN {tasksFile} was not rendered: Render failed: no", warn)
            File.Delete(at ws ".agents/skills/tasks-beads/scripts/Render-TasksFromBr.ps1")
            Assert.Contains("is missing (run: reins update)", Assert.Single(IssueLifecycle.renderChanged work)))

    [<PwshFact>]
    let ``a feature label that leaves specs is ignored with a warning`` () =
        withRenderer (fun ws ->
            write (at ws "tasks.md") notice
            write (at ws "other/tasks.md") notice
            let work = IssueLifecycle.start ws { Type = "beads"; Exe = Some (at ws "bin/br") }
            for label in [ ".."; "../other"; "a/b"; "-x"; "" ] do
                answer ws "show-T001" $"echo '[{{\"id\":\"T001\",\"labels\":[\"speckit:{label}\",\"other\"]}}]'; exit 0\n"
                IssueLifecycle.claim work "T001" |> ignore
                Assert.Contains("names no folder of specs/", Assert.Single(IssueLifecycle.renderChanged work))
            Assert.Empty(renders ws))
