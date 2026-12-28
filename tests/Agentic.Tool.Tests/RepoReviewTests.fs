module Agentic.Tool.Tests.RepoReviewTests

// Spec 021 step 4 (FR-014, FR-015, SC-001, SC-004, SC-005): the review package, the code map, the evidence check and the
// reuse check in a workspace that holds several git repositories. Real temporary repositories; the provider of the map is
// a fake.

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests

let private checkout () : string =
    let rec up (d: DirectoryInfo) = if Directory.Exists(at d.FullName "tests/Agentic.Tool.Tests/fixtures") then d.FullName else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

// ---------------------------------------------------------------------------
// SC-005: a workspace without a repo table
// ---------------------------------------------------------------------------

/// Set to the Agentic.Tool.dll of an older build, the golden text below is written with it instead of compared.
let private olderBuild = Environment.GetEnvironmentVariable "REINS_GOLDEN_FROM" |> Option.ofObj

/// The built tool in a process of its own, with only the programs of `bin` and of the system on its PATH: so every git call
/// of the command is seen, whatever part of the tool makes it.
let private cli (ws: string) (args: string list) : string =
    let top = Path.GetDirectoryName ws
    let host = match Environment.ProcessPath |> Option.ofObj with Some p when Path.GetFileNameWithoutExtension p = "dotnet" -> p | _ -> (Tools.resolveExecutable "dotnet").Value
    let psi = ProcessStartInfo(host)
    psi.WorkingDirectory <- ws
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.StandardOutputEncoding <- Text.UTF8Encoding(false)
    for a in (olderBuild |> Option.defaultValue (at AppContext.BaseDirectory "Agentic.Tool.dll")) :: args do psi.ArgumentList.Add a
    psi.Environment["PATH"] <- at top "bin" + ":/usr/bin:/bin"
    psi.Environment["AGENTIC_PIPELINE_HOME"] <- at top "state"
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    $"$ reins {String.Join(' ', args)}\n{out}{err.Result}exit {p.ExitCode}\n"

/// A codebase-memory-mcp that answers from the text of the query, as the fake of CodeMapTests does.
let private shellProvider = """#!/bin/sh
echo "$*" >> "CALLS"
case "$*" in
  --version) echo "codebase-memory-mcp 0.13.0" ;;
  *list_projects*) echo '{"projects":[{"name":"fake-proj"}]}' ;;
  *index_repository*) echo '{}' ;;
  *r:CALLS*) echo '{"columns":["caller","caller_file","caller_line","target","target_file"],"rows":[["go","src/Use.fs","2","orderTotal","src/Core.fs"]]}' ;;
  *r:USAGE*) echo '{"columns":[],"rows":[]}' ;;
  *) echo '{"columns":["name","kind","file","line"],"rows":[["orderTotal","[\"Function\"]","src/Core.fs","2"]]}' ;;
esac
"""

let private mapKeys = "\"code_intel\":{\"map\":{\"provider\":\"codebase-memory-mcp\",\"version\":\"0.13.0\"}}"

[<ShellFact>]
let ``SC-005 without a repo table the package, the map, the slice and their git calls are what they were`` () =
    workspaceWith Ignores "" "      reuse_check: check\n" true (fun ws ->
        let top = Path.GetDirectoryName ws
        let program (name: string) (text: string) =
            write (at top $"bin/{name}") text
            makeExecutable (at top $"bin/{name}")
        let gitCalls = at top "git-calls"
        let mapCalls = at top "map-calls"
        let realGit = (Tools.resolveExecutable "git").Value
        program "git" $"#!/bin/sh\necho \"$*\" >> \"{gitCalls}\"\nexec \"{realGit}\" \"$@\"\n"
        program "codebase-memory-mcp" (shellProvider.Replace("CALLS\"\ncase", mapCalls + "\"\ncase"))
        write (Repos.manifestPath ws) ((manifestText "").TrimEnd('}') + "}," + mapKeys + "}")
        // the workspace is its own folder of reins; without this `step next` warns that no tool is checked
        write (at ws "core/tools.yml") "tools: []\n"
        write (at ws "src/Core.fs") "module Core\nlet orderTotal x = x + 1\n"
        write (at ws "src/Use.fs") "module Use\nlet go () = Core.orderTotal 1\n"
        write (at ws "specs/x/tasks.md") "# Tasks\n\n- [ ] T001 Order total\n"
        commitAll ws "code"
        git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore
        write (at ws "src/Core.fs") "module Core\nlet orderTotal x = x + 2\nlet other = 1\n"
        write (at ws "src/New.fs") "module New\n"
        commitAll ws "change"
        // neither is in the package: it holds commits
        write (at ws "src/Use.fs") "module Use\nlet go () = Core.orderTotal 3\n"
        write (at ws "src/untracked.fs") "module Untracked\n"
        let stub = at (Runs.sessionDir ws session) "runs/fan__impl__1/card.json"
        write stub ((File.ReadAllText stub).Replace("shop-api/src/**", "src/Core.fs").Replace("\"title\":\"task\"", "\"title\":\"Change `orderTotal`\""))
        let round (n: int) = [ for f in [ "package.md"; "diff.patch"; "round.json" ] -> at (Runs.sessionDir ws session) $"review/round-{n}/{f}" ]
        let sections = ResizeArray<string>()
        let noCommits (text: string) = Regex.Replace(text, @"\b[0-9a-f]{40}\b", "<commit>")
        let command (args: string list) =
            for f in [ gitCalls; mapCalls ] do File.Delete f
            sections.Add(cli ws args)
            for (name, f) in [ "git", gitCalls; "map", mapCalls ] do
                // sorted, because the tool check runs beside other work; and its own git call is left out: `step next` does the
                // check once or twice, by whether the clock passes a full second between the cards
                if File.Exists f then sections.Add(String.Join("\n", Array.append [| $"-- {name} calls" |] (File.ReadAllLines f |> Array.filter (fun l -> l <> "rev-parse --short HEAD") |> Array.map noCommits |> Array.sort)) + "\n")
        let files (paths: string list) = for f in paths do sections.Add $"== {Path.GetFileName f}\n{File.ReadAllText f}"
        command [ "review"; "open"; session; "--feature"; "specs/x" ]
        files (round 1)
        command [ "review"; "submit"; session ]
        command [ "review"; "verdict"; session; "changes_requested" ]
        files [ at (Runs.sessionDir ws session) "review/round-1/verdict.json" ]
        commitAll ws "after the review"
        command [ "review"; "open"; session; "--feature"; "specs/x"; "--task"; "T001" ]
        files (round 2)
        command [ "map"; "status" ]
        command [ "map"; "build" ]
        command [ "map"; "status" ]
        command [ "step"; "next"; session ]
        files [ for f in [ "card.json"; "brief.md"; "map-slice.md" ] -> at (Runs.sessionDir ws session) $"runs/fan__impl__1/{f}" ]
        let text = String.Join("\n", sections)
        let id = Regex.Match(text, "rev-[0-9a-f]{8}").Value
        let workspaceId = (JsonNode.Parse(File.ReadAllText stub)).AsObject()["workspace_id"] |> string
        let text = text.Replace("/private" + ws, "<ws>").Replace(ws, "<ws>").Replace("/private" + top, "<top>").Replace(top, "<top>").Replace(id, "<review>").Replace(workspaceId, "<id>").Replace("workspace_id: \"<id>\"", "workspace_id: <id>") // YAML quotes an id that looks like a number
        let text = Regex.Replace(text, @"\d{4}-\d\d-\d\dT[\d:.]+Z?", "<time>")
        let text = Regex.Replace(text, @"maps/[0-9a-f]{16}", "maps/<store>")
        // it holds the hash of the verdict, which has its time
        let text = Regex.Replace(text, "(holds this list as data, sha256 )[0-9a-f]{64}", "$1<hash>")
        let text = noCommits text
        // the paths in it are as long as the temporary folder of the machine
        let noSize (text: string) = Regex.Replace(text, @"\b\d+(?=/30000 est_tokens)", "<size>")
        let text = noSize text
        // spec 020: another mark and chat id each time
        let text = Regex.Replace(text, @"\[reins:[2-9a-hjkmnp-z]{10}\]", "[reins:<mark>]")
        let text = Regex.Replace(text, @"\b[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\b", "<chat>")
        let expected = at (checkout ()) "tests/Agentic.Tool.Tests/fixtures/review-without-repos.txt"
        if olderBuild.IsSome then File.WriteAllText(expected, text)
        // Written by the build before spec 021 step 4; since then only the mark and the chat id of spec 020 came to a card (and its size to the budget).
        // Spec 022: `review open` names `review parts`, a verdict is said to be given in a terminal and records its engine run;
        // `review open` looks once for files it must name as not in the package (the git calls with `--no-optional-locks`);
        // the package of round 2 ends with what changed since the answer to round 1; `review open` asks once for files git was told not to look at;
        // it says that no rule marked a file, and its package names `marks.json` with its hash;
        // its diff names git's whole hashes.
        // Spec 023: `step next` says that no hook checks what Copilot does here.
        Assert.Equal((File.ReadAllText expected).Replace("\r\n", "\n") |> noSize, text))

// ---------------------------------------------------------------------------
// FR-014: the review package
// ---------------------------------------------------------------------------

let private now = DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc)

let private noOptions: ReviewPackage.Options = { Base = None; Head = None; Task = None; Feature = None; TestFiles = []; MinorCap = None }

/// The next review round: its package text, its diff and its record.
let private openWith (given: RepoDiff.Given) (ws: string) : string * string * ReviewStore.Round =
    match ReviewPackage.buildWith given ws session now noOptions with
    | Ok b -> File.ReadAllText b.PackageFile, File.ReadAllText b.DiffFile, b.Round
    | Error e -> failwith e

let private openRound (ws: string) = openWith Map.empty ws

let private refusal (ws: string) (given: RepoDiff.Given) : string =
    match ReviewPackage.buildWith given ws session now noOptions with
    | Ok _ -> failwith "a package was built"
    | Error e -> e

let private giveOut (ws: string) =
    match nextOf ws None false with
    | Ok keys -> Assert.Contains("fan__impl__1", keys)
    | Error e -> failwith e

let private headOf (repo: string) = git repo [ "rev-parse"; "HEAD" ]
let private rangeOf (r: ReviewStore.Round) (id: string) = r.Repos |> List.find (fun x -> x.Id = id)

let private reviewCli (ws: string) (args: string list) : int * string =
    let out = new StringWriter()
    let arv: ReviewArv.Arv = { Installed = true; Run = fun argv _ -> failwith $"arv was called: {argv}" }
    let code = ReviewCli.runFull (Some arv) None out out now ws args
    code, out.ToString().ReplaceLineEndings "\n"

/// The cards are not needed any more; a run in progress would hold the verdict back.
let private closeRuns (ws: string) =
    for run in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do
        let file = at run "run.json"
        if File.Exists file then write file ((File.ReadAllText file).Replace("\"dispatched\"", "\"closed\""))

module Package =
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``FR-014 the package holds every changed repo from the first card on, committed or not, whatever the root is`` (kind: string) =
        let kind = match kind with "ignores" -> Ignores | "gitlinks" -> Gitlinks | _ -> NoGit
        workspaceWith kind table "" true (fun ws ->
            let api = at ws "shop-api"
            let start = headOf api
            giveOut ws
            write (at api "src/a.txt") "one\ntwo\nthree\n"
            commitAll api "work"
            write (at api "src/new file.txt") "new\n"
            // a name that git writes in quotes; Windows has no file with such a name, so there one without a line
            let quoted, text = if OperatingSystem.IsWindows() then "empty.txt", "" else "\"quoted\".txt", "q\n"
            write (at api $"src/{quoted}") text
            File.WriteAllBytes(at api "src/b.bin", [| 0uy; 1uy; 2uy |])
            write (at ws "docs/notes.md") "notes\nmore\n"
            let print = fingerprint api, fingerprint (at ws "apps/web")
            let package, diff, round = openRound ws
            Assert.Equal(print, (fingerprint api, fingerprint (at ws "apps/web")))
            for repo in [ api; at ws "apps/web"; ws ] do Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), Repos.indexCopyName repo + "*"))
            let repo = rangeOf round "shop-api"
            Assert.Equal((start, headOf api, true, 4), (repo.Base, repo.Head, repo.WorkTree, repo.Files))
            Assert.Contains("where it was when the first card of the session went out", repo.BaseFrom)
            Assert.Contains("--- a/shop-api/src/a.txt\n+++ b/shop-api/src/a.txt\n@@ -1 +1,3 @@\n one\n+two\n+three\n", diff)
            Assert.Contains("+++ b/shop-api/src/new file.txt", diff)
            Assert.Contains($"  - base: {start} (where it was when the first card", package)
            Assert.Contains("- shop-api/src/new file.txt\n", package)
            Assert.Contains("- shop-api/src/b.bin - no line of it is in the diff", package)
            Assert.Contains($"- shop-api/src/{quoted} - no line of it is in the diff", package)
            Assert.Contains("- web (apps/web/): unchanged; base: ", package)
            Assert.Equal(0, (rangeOf round "web").Files)
            Assert.DoesNotContain("b/_code_agent", diff)
            if kind = NoGit then
                Assert.Contains("- the workspace itself: it has no git, so changes of its own files are not in this package", package)
                Assert.Equal("", round.Head)
            else
                Assert.Contains("+++ b/docs/notes.md", diff)
                // the commit of the repo that the root records is no change of the root
                Assert.DoesNotContain("Subproject", diff)
                Assert.Equal<string list>([ "docs/notes.md" ], [ for l in package.Split '\n' do if l.StartsWith "- docs/" then l.Substring 2 ])
            // findings, their checks and the record keep the paths of the workspace
            let add (location: string) = ReviewStore.addFinding ws session 1 now { Location = location; Severity = "major"; Claim = "c"; Evidence = "e"; Suggest = "s" }
            Assert.Equal("shop-api/src/new file.txt", (match add "shop-api/src/new file.txt:1" with Ok f -> f.File | Error e -> failwith $"{e}"))
            Assert.True((add "src/a.txt:2").IsError)
            Assert.True((add "shop-api/src/a.txt:9").IsError)
            Assert.Equal<ReviewStore.RepoRange list>(round.Repos, (match ReviewStore.readRound ws session 1 with Ok r -> r.Repos | Error e -> failwith e)))

    [<Theory>]
    [<InlineData false>]
    [<InlineData true>]
    let ``FR-014 the repos are no part of the workspace's own diff, also when the root says nothing about them or is a folder of a larger repository`` (inside: bool) =
        workspaceWith NoGit table "" true (fun ws ->
            let top = if inside then Path.GetDirectoryName ws else ws
            git top [ "init"; "-q"; "-b"; "main" ] |> ignore
            write (at ws ".gitignore") "_code_agent/\n.specify/\n"
            git top [ "add"; "--"; at ws "docs"; at ws ".gitignore"; Repos.manifestPath ws ] |> ignore
            git top [ "commit"; "-q"; "-m"; "workspace" ] |> ignore
            write (at ws "shop-api/src/a.txt") "two\n"
            write (at ws "docs/notes.md") "more\n"
            write (at ws "docs/new.md") "new\n"
            if inside then write (at top "elsewhere.txt") "not of the workspace\n"
            let print = fingerprint (at top ".git")
            let package, diff, round = openRound ws
            Assert.Equal(print, fingerprint (at top ".git"))
            Assert.Contains("+++ b/docs/notes.md", diff)
            Assert.Contains("+++ b/docs/new.md", diff)
            Assert.DoesNotContain("elsewhere", diff)
            Assert.Equal(1, Regex.Matches(diff, "shop-api/src/a.txt\n@@").Count)
            Assert.DoesNotContain("not in the table", package)
            Assert.Equal(1, (rangeOf round "shop-api").Files))

    [<Fact>]
    let ``FR-014 the base is what the human gave, the verdict, the first card, or the merge base with the target branch`` () =
        let table = """[{"id":"shop-api","path":"shop-api","target_branch":"release"},{"id":"web","path":"apps/web"}]"""
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            let first = headOf api
            git api [ "branch"; "release" ] |> ignore
            write (at api "src/a.txt") "two\n"
            commitAll api "second"
            // no card went out yet
            let package, _, round = openRound ws
            Assert.Equal(first, (rangeOf round "shop-api").Base)
            Assert.Contains("the first card of the session did not record it, so the merge base with release", package)
            Assert.Contains("so the merge base with main", (rangeOf round "web").BaseFrom)
            giveOut ws
            let second = headOf api
            write (at api "src/a.txt") "three\n"
            commitAll api "third"
            Assert.Equal(second, (let _, _, r = openRound ws in (rangeOf r "shop-api").Base))
            // given for one repo: the other keeps its rule; with a head only commits are shown, and that is said
            let package, diff, round = openWith (Map.ofList [ "shop-api", (Some "release", Some "HEAD~1") ]) ws
            Assert.Equal((first, second, false), (let r = rangeOf round "shop-api" in r.Base, r.Head, r.WorkTree))
            Assert.Contains("+two", diff)
            Assert.DoesNotContain("three", diff)
            Assert.Contains("(given with --base)", package)
            write (at api "src/later.txt") "x\n"
            let package, _, _ = openWith (Map.ofList [ "shop-api", (None, Some "HEAD") ]) ws
            Assert.Contains("only a part is shown: 0 commit(s) and 1 file(s) after the given head are left out", package)
            Assert.Contains("cannot resolve 'nope' to a commit", refusal ws (Map.ofList [ "shop-api", (Some "nope", None) ]))
            Assert.Contains("give them per repo: --base <id>=REV", refusal ws (Map.ofList [ "", (Some "HEAD", None) ])))

    [<Theory>]
    [<InlineData false>]
    [<InlineData true>]
    let ``FR-014 a package up to a given head names what is left out and cannot be approved`` (dirty: bool) =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            // the human's own files: one stays and is in no package, one goes
            write (at api "mine.txt") "x\n"
            if dirty then write (at api "gone.txt") "x\n"
            match nextOf ws None true with Ok _ -> () | Error e -> failwith e
            for name in [ "one"; "two"; "three" ] do
                write (at api $"src/{name}.txt") "x\n"
                git api [ "add"; "src" ] |> ignore
                git api [ "commit"; "-q"; "-m"; name ] |> ignore
            if dirty then write (at api "src/dirty.txt") "x\n"
            File.Delete(at api "gone.txt")
            let files, names = if dirty then 4, "shop-api/src/three.txt, shop-api/src/two.txt, shop-api/src/dirty.txt, shop-api/gone.txt" else 2, "shop-api/src/three.txt, shop-api/src/two.txt"
            let told = $"only a part is shown: 2 commit(s) and {files} file(s) after the given head are left out, so this round cannot be approved"
            let code, text = reviewCli ws [ "open"; session; "--head"; "shop-api=HEAD~2" ]
            Assert.Equal(0, code)
            Assert.Contains($"shop-api (shop-api/): 1 file(s), ", text)
            Assert.Contains($"; WARNING: {told}; ", text)
            Assert.Contains($"; after the given head, not in the diff: {names}\n", text)
            let package = File.ReadAllText(ReviewStore.packagePath ws session 1)
            Assert.Contains($"  - WARNING: {told}\n", package)
            Assert.Contains($"  - note: after the given head, not in the diff: {names}\n", package)
            Assert.Contains("have not changed since; they are not in the diff: shop-api/mine.txt\n", package)
            let round = match ReviewStore.readRound ws session 1 with Ok r -> r | Error e -> failwith e
            Assert.Equal((Some(2, files), None), ((rangeOf round "shop-api").LeftOut, (rangeOf round "web").LeftOut))
            Assert.Contains(told, snd (reviewCli ws [ "submit"; session ]))
            closeRuns ws
            let refused = $"the package of round 1 showed only a part: shop-api (shop-api/): 2 commit(s) and {files} file(s) after the given head are left out; run reins review open {session} again without --head"
            let code, text = reviewCli ws [ "verdict"; session; "approved" ]
            Assert.Equal(1, code)
            Assert.Contains($"approved is refused: {refused}", text)
            // a verdict file from elsewhere does not help
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "changes_requested" ]))
            let verdict = ReviewStore.verdictPath ws session 1
            write verdict ((File.ReadAllText verdict).Replace("changes_requested", "approved"))
            Assert.Contains("and its decision record do not agree, so it does not count", (Steps.reviewGateRefusal ws session "review-gate").Value)
            // nor when nothing is left of the record of the answer
            Directory.Delete(GateRecords.recordsDir ws, true)
            Assert.Contains($"approve is refused: {refused}", (Steps.reviewGateRefusal ws session "review-gate").Value)
            File.Delete verdict
            // everything up to the head that is checked out, and nothing uncommitted: the whole change
            if dirty then
                git api [ "add"; "src" ] |> ignore
                git api [ "commit"; "-q"; "-m"; "four" ] |> ignore
                write (at api "gone.txt") "x\n"
            for r in [ "--head"; "shop-api=HEAD" ] :: [ "--head"; "shop-api=main" ] :: [ [] ] do
                Assert.Equal(0, fst (reviewCli ws ([ "open"; session ] @ r)))
                Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
                Assert.Equal(None, Steps.reviewGateRefusal ws session "review-gate"))

    [<Fact>]
    let ``FR-014 a given head with no change up to it is not called unchanged`` () =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            giveOut ws
            write (at api "src/a.txt") "two\n"
            commitAll api "work"
            let package, _, _ = openWith (Map.ofList [ "shop-api", (None, Some "HEAD~1") ]) ws
            Assert.Contains("- shop-api (shop-api/): no change found; base: ", package)
            Assert.Contains("only a part is shown: 1 commit(s) and 1 file(s)", package))

    [<Fact>]
    let ``FR-014 a given base after the start of the session is told, and stops nothing`` () =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            let start = headOf api
            giveOut ws
            for name in [ "one"; "two"; "three" ] do
                write (at api $"src/{name}.txt") "x\n"
                commitAll api name
            let given (rev: string) = let p, _, _ = openWith (Map.ofList [ "shop-api", (Some rev, None) ]) ws in p
            Assert.Contains($"--base leaves out 2 commit(s) made before it: without it the diff would start earlier ({start}, where it was when the first card of the session went out)", given "HEAD~1")
            Assert.DoesNotContain("--base leaves out", given start)
            // the same without a recorded start: nothing is known, so nothing is said
            for run in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do File.Delete(at run "run.json")
            Assert.DoesNotContain("--base leaves out", given "HEAD~1")
            closeRuns ws
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ])))

    [<Fact>]
    let ``FR-014 a new baseline after --retry does not move the start of the review`` () =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            let start = headOf api
            giveOut ws
            write (at api "src/a.txt") "first attempt\n"
            commitAll api "first attempt"
            write (at ws "apps/web/src/a.txt") "outside\n"
            write (Runs.handoffPath (Runs.sessionDir ws session) "fan__impl__1") """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}"""
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "fan__impl__1"; Verdict = None } now with
            | Ok r -> has "file_outside_declared_set: apps/web/src/a.txt" r.Reasons
            | Error e -> failwith e.Message
            match nextOf ws (Some "fan__impl__1") true with
            | Ok keys -> Assert.Contains("fan__impl__1", keys)
            | Error e -> failwith e
            // only the archive still knows it
            let runs = at (Runs.sessionDir ws session) "runs"
            Directory.CreateDirectory(at (Runs.sessionDir ws session) "runs.archive") |> ignore
            Directory.Delete(at runs "fan__impl__9", true)
            Directory.Move(runs, at (Runs.sessionDir ws session) "runs.archive/r0")
            let _, diff, round = openRound ws
            Assert.Equal(start, (rangeOf round "shop-api").Base)
            Assert.Contains("+first attempt", diff)
            Assert.Contains("+outside", diff))

    [<Fact>]
    let ``FR-014 a repo that cannot be read stops the package and is named`` () =
        workspaceWith Ignores table "" true (fun ws ->
            giveOut ws
            let web = at ws "apps/web"
            // the history the session started from is gone
            git web [ "checkout"; "-q"; "--orphan"; "other" ] |> ignore
            write (at web "src/a.txt") "other\n"
            commitAll web "other"
            Assert.Contains("HEAD does not follow from the base", (let p, _, _ = openRound ws in p))
            git web [ "branch"; "-D"; "main" ] |> ignore
            git web [ "reflog"; "expire"; "--expire=now"; "--all" ] |> ignore
            git web [ "gc"; "-q"; "--prune=now" ] |> ignore
            let why = refusal ws Map.empty
            Assert.Contains("repo 'web' (apps/web): its history does not hold the commit", why)
            Assert.Contains("--base web=REV", why)
            let _, _, round = openWith (Map.ofList [ "web", (Some "HEAD", None) ]) ws
            Assert.Equal(0, (rangeOf round "web").Files)
            File.Delete(at web ".git/HEAD")
            Assert.Contains("web", refusal ws Map.empty)
            TestHelpers.deleteTree web
            Assert.Contains("path 'apps/web' does not exist", refusal ws Map.empty)
            Assert.Equal(2, (ReviewStore.rounds ws session).Length))

    [<Fact>]
    let ``FR-014 what lay in a repo before the first card is named, and a file nobody touched is not shown`` () =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            // whatever the person's own ignore file says
            write (at api ".git/info/exclude") "!mine.env\n"
            write (at api "mine.env") "PASSWORD=mine\n"
            write (at api "draft.txt") "draft\n"
            write (at api "src/a.txt") "edited before\n"
            match nextOf ws None true with Ok _ -> () | Error e -> failwith e
            write (at api "draft.txt") "draft\nused by the card\n"
            let package, diff, round = openRound ws
            Assert.DoesNotContain("PASSWORD", diff)
            Assert.Contains("1 untracked file(s) lay there before the first card of the session and have not changed since; they are not in the diff: shop-api/mine.env", package)
            Assert.Contains("+used by the card", diff)
            Assert.Contains("+edited before", diff)
            Assert.Contains("1 file(s) had uncommitted changes before the first card of the session; these are in the diff too: shop-api/src/a.txt", package)
            Assert.Equal(2, (rangeOf round "shop-api").Files))

    [<Fact>]
    let ``FR-014 submodules, clones that are not listed and a repo without a commit are named`` () =
        let table = """[{"id":"shop-api","path":"shop-api"},{"id":"billing","path":"billing"}]"""
        workspaceWith NoGit "" "" true (fun ws ->
            let api = at ws "shop-api"
            makeRepo (at ws "library")
            git api [ "submodule"; "add"; "-q"; "../library"; "lib" ] |> ignore
            commitAll api "submodule"
            Directory.CreateDirectory(at ws "billing") |> ignore
            git (at ws "billing") [ "init"; "-q"; "-b"; "main" ] |> ignore
            setTable ws table
            giveOut ws
            write (at api "lib/src/a.txt") "changed\n"
            commitAll (at api "lib") "in the submodule"
            makeRepo (at api "tools/clone")
            write (at ws "billing/first.txt") "1\n"
            let package, diff, round = openRound ws
            Assert.Contains("- shop-api/lib - a submodule: only its commit is shown, its code is not in this package", package)
            Assert.Contains("git repositories inside it that are not in the table; their code is not in this package: shop-api/tools/clone/", package)
            Assert.Contains("+++ b/billing/first.txt\n@@ -0,0 +1 @@\n+1\n", diff)
            Assert.Contains("base: none, everything is new (it had no commit when the first card of the session went out)", package)
            Assert.Equal(("", ""), (let r = rangeOf round "billing" in r.Base, r.Head)))

    [<Fact>]
    let ``FR-014 the next round starts at the commits of the verdict, and arv is not asked`` () =
        workspaceWith Ignores table "" true (fun ws ->
            giveOut ws
            let api = at ws "shop-api"
            write (at api "src/a.txt") "reviewed\n"
            commitAll api "reviewed"
            write (at ws "apps/web/src/a.txt") "never committed\n"
            write (at ws "apps/web/src/View.fs") "module View\n"
            // a changed test in one repo says nothing about the other
            write (at api "tests/ApiTests.fs") "module ApiTests\n"
            let code, text = reviewCli ws [ "open"; session ]
            Assert.Equal((0, true), (code, text.Contains "  shop-api (shop-api/): 2 file(s), "))
            Assert.Contains("FILE starts at the workspace folder", text)
            let code, text = reviewCli ws [ "submit"; session ]
            Assert.Equal(0, code)
            Assert.Contains("arv shows one git repository, and this change lies in the repos of the workspace", text)
            Assert.Contains("- change in shop-api (shop-api/): ", text)
            Assert.Contains(text.Split '\n', fun l -> l.Contains "[tool] source changed, no test file changed: apps/web/src/View.fs")
            // reins itself added a line to the ignore file of the workspace
            Assert.Contains("- change in the workspace itself: ", text)
            Assert.Contains("- diff: _code_agent/s1/review/round-1/diff.patch", text)
            let code, text = reviewCli ws [ "verdict"; session; "--arv" ]
            Assert.Equal(1, code)
            Assert.Contains("a verdict given there does not cover it", text)
            // not for the gate card either: arv would write its folder into the workspace, a file no package showed
            let asked: ReviewArv.Arv = { Installed = true; Run = fun argv _ -> failwith $"arv was called: {argv}" }
            Assert.Contains("arv shows one git repository", ReviewRequest.gateTextWith (Some asked) ws session "pipeline-full" true)
            // a commit after the package was built: nobody has reviewed it
            let shown = headOf api
            write (at api "src/late.txt") "late\n"
            commitAll api "late"
            // the cards are not needed any more; a run in progress would hold the verdict back
            for run in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do
                let file = at run "run.json"
                write file ((File.ReadAllText file).Replace("\"dispatched\"", "\"closed\""))
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "changes_requested" ]))
            Assert.Contains("work that was not committed then is shown again", ReviewRequest.gateTextWith None ws session "pipeline-full" true)
            write (at api "src/b.txt") "fix\n"
            commitAll api "fix"
            let code, _ = reviewCli ws [ "open"; session ]
            Assert.Equal(0, code)
            let round = match ReviewStore.readRound ws session 2 with Ok r -> r | Error e -> failwith e
            Assert.Equal((shown, "where the round with the last changes_requested verdict ended"), (let r = rangeOf round "shop-api" in r.Base, r.BaseFrom))
            let diff = File.ReadAllText(ReviewStore.diffPath ws session 2)
            Assert.Contains("+fix", diff)
            Assert.Contains("+late", diff)
            Assert.DoesNotContain("+reviewed", diff)
            Assert.Contains("+never committed", diff)
            // on the command line too, a commit is given per repo
            let code, _ = reviewCli ws [ "open"; session; "--base"; "shop-api=HEAD"; "--base"; "web=HEAD" ]
            Assert.Equal(0, code)
            Assert.Equal<int list>([ 0; 2; 1 ], (match ReviewStore.readRound ws session 3 with Ok r -> [ for x in r.Repos -> x.Files ] | Error e -> failwith e)))

/// The history of `repo` as if it had been made an hour ago: git writes the time of each move of HEAD into the reflog.
let private anHourOld (repo: string) =
    let log = at repo ".git/logs/HEAD"
    File.WriteAllText(log, Regex.Replace(File.ReadAllText log, @"> (\d+) ", fun m -> $"> {int64 m.Groups[1].Value - 3600L} "))
    File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddHours -1.0)

let private finishCard (ws: string) : string list =
    write (Runs.handoffPath (Runs.sessionDir ws session) "fan__impl__1") """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}"""
    match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "fan__impl__1"; Verdict = None } DateTime.UtcNow with
    | Ok r -> r.Reasons
    | Error e -> failwith e.Message

let private retryAcceptingAll (ws: string) =
    match Steps.nextWith true { nextOptions ws (Some "fan__impl__1") with AcceptProtected = true } DateTime.UtcNow with
    | Ok r -> Assert.NotEmpty r.Cards
    | Error e -> failwith e.Message

module Start =
    /// The first card goes out with `firstTable`; the agent commits in shop-api and leaves a new file; then the human lists it.
    let private listedLate (firstTable: string) (f: string -> string -> unit) =
        workspaceWith Ignores firstTable "" true (fun ws ->
            let api = at ws "shop-api"
            for r in [ api; at ws "apps/web" ] do anHourOld r
            let start = headOf api
            giveOut ws
            write (at api "src/a.txt") "agent committed\n"
            commitAll api "agent"
            write (at api "src/agent.txt") "agent wrote this\n"
            setTable ws table
            has "repo_not_checked" (finishCard ws)
            retryAcceptingAll ws
            f ws start)

    [<Theory>]
    [<InlineData """[{"id":"web","path":"apps/web"}]""">]
    [<InlineData "">]
    let ``FR-014 a repo listed while a card was out starts where its reflog says it was, not at the baseline of the retry`` (firstTable: string) =
        listedLate firstTable (fun ws start ->
            let package, diff, round = openRound ws
            let r = rangeOf round "shop-api"
            Assert.Equal((start, true, 2), (r.Base, r.StartKnown, r.Files))
            Assert.Contains("by its reflog when the first card of the session went out", r.BaseFrom)
            Assert.Contains("+agent committed", diff)
            Assert.Contains("+agent wrote this", diff)
            // nothing recorded what lay there before, so nothing is called older
            Assert.DoesNotContain("lay there before", package)
            Assert.DoesNotContain("WARNING", package))

    [<Theory>]
    [<InlineData "none">]
    [<InlineData "short">]
    [<InlineData "gap">]
    [<InlineData "backdated">]
    let ``FR-014 without a record and a usable reflog the package says that commits may be missing`` (reflog: string) =
        listedLate "" (fun ws _ ->
            let api = at ws "shop-api"
            let log = at api ".git/logs/HEAD"
            let lines = File.ReadAllLines log
            match reflog with
            | "none" -> File.Delete log
            | "short" -> File.WriteAllLines(log, Array.skip 1 lines)
            | "gap" -> File.WriteAllLines(log, [| lines[0]; lines[1].Replace(lines[1].Substring(0, 40), String('a', 40)) |])
            // a commit with a date of its own: its entry looks older than the card
            | _ -> File.WriteAllText(log, Regex.Replace(File.ReadAllText log, @"> (\d+) ", fun m -> $"> {int64 m.Groups[1].Value - 7200L} "))
            write (at api "src/a.txt") "agent committed\n"
            File.Delete(at api "src/agent.txt")
            let package, _, round = openRound ws
            let r = rangeOf round "shop-api"
            Assert.Equal((headOf api, false, 0), (r.Base, r.StartKnown, r.Files))
            let warning = "commits made in the session may be missing: it is not known where it was when the session started; if there are any, open the review again with --base shop-api=REV"
            Assert.Contains($"- shop-api (shop-api/): no change found; base: ", package)
            Assert.Contains("  - WARNING: " + warning, package)
            Assert.DoesNotContain("shop-api (shop-api/): unchanged", package)
            Assert.Equal(r, (match ReviewStore.readRound ws session 1 with Ok x -> rangeOf x "shop-api" | Error e -> failwith e))
            let _, text = reviewCli ws [ "open"; session ]
            Assert.Contains("  shop-api (shop-api/): no change found; WARNING: " + warning, text)
            let _, text = reviewCli ws [ "submit"; session ]
            Assert.Contains("- no change found in shop-api (shop-api/); " + warning, text)
            // given: where the package starts is known, and still not what lies before it
            let package, diff, _ = openWith (Map.ofList [ "shop-api", (Some "HEAD~1", None) ]) ws
            Assert.Contains("+agent committed", diff)
            Assert.DoesNotContain("commits made in the session may be missing", package)
            Assert.Contains("- WARNING: not known what was left out before ", package))

    [<Theory>]
    [<InlineData(false, true)>]
    [<InlineData(true, true)>]
    [<InlineData(true, false)>]
    let ``FR-014 a later card does not move the start, wherever its folder sorts`` (sameSecond: bool, commits: bool) =
        workspaceWith Ignores table "" true (fun ws ->
            for r in [ at ws "shop-api"; at ws "apps/web" ] do anHourOld r
            let api = at ws "shop-api"
            let start = headOf api
            giveOut ws
            if commits then
                write (at api "src/a.txt") "agent committed\n"
                commitAll api "agent"
            write (at api "src/agent.txt") "agent wrote this\n"
            let mark = (Secrets.contentMark true (at api "src/agent.txt")).Value
            // two more cards, opened later, or in the same second, with what was there then as their baseline
            let runs = at (Runs.sessionDir ws session) "runs"
            let first = JsonNode.Parse(File.ReadAllText(at runs "fan__impl__1/run.json")).AsObject()
            for key in [ "a__impl__1"; "z__impl__1" ] do
                let later = JsonNode.Parse(first.ToJsonString().Replace(start, headOf api)).AsObject()
                later["key"] <- JsonValue.Create key
                if not sameSecond then later["opened_at"] <- JsonValue.Create(DateTime.UtcNow.AddHours(1.0).ToString "yyyy-MM-ddTHH:mm:ssZ")
                let entry = (RepoChecks.recorded (Some(later["dispatch_baseline"].AsObject()))).Value["shop-api"]
                entry["dirty"] <- JsonNode.Parse $"{{\"src/agent.txt\":\"{mark}\"}}"
                write (at runs (key + "/run.json")) (later.ToJsonString())
            let _, diff, round = openRound ws
            Assert.Equal(start, (rangeOf round "shop-api").Base)
            Assert.Equal(commits, diff.Contains "+agent committed")
            Assert.Contains("+agent wrote this", diff))

    [<Fact>]
    let ``FR-014 a repo with another path keeps its start, also after a verdict`` () =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            let start = headOf api
            write (at api "mine.txt") "human\n"
            match nextOf ws None true with Ok _ -> () | Error e -> failwith e
            write (at api "src/a.txt") "agent committed\n"
            git api [ "add"; "src" ] |> ignore
            git api [ "commit"; "-q"; "-m"; "agent" ] |> ignore
            Directory.Move(api, at ws "orders")
            setTable ws """[{"id":"shop-api","path":"orders"},{"id":"web","path":"apps/web"}]"""
            let package, diff, round = openRound ws
            Assert.Equal((start, true), (let r = rangeOf round "shop-api" in r.Base, r.StartKnown))
            Assert.Contains("+++ b/orders/src/a.txt", diff)
            Assert.Contains("have not changed since; they are not in the diff: orders/mine.txt", package)
            closeRuns ws
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "changes_requested" ]))
            let reviewed = headOf (at ws "orders")
            Directory.Move(at ws "orders", at ws "sales")
            setTable ws """[{"id":"shop-api","path":"sales"},{"id":"web","path":"apps/web"}]"""
            write (at ws "sales/src/b.txt") "fix\n"
            commitAll (at ws "sales") "fix"
            let _, _, round = openRound ws
            Assert.Equal((reviewed, "where the round with the last changes_requested verdict ended"), (let r = rangeOf round "shop-api" in r.Base, r.BaseFrom)))

    [<Fact>]
    let ``FR-014 a workspace without a commit at the first card shows everything that is new since`` () =
        workspaceWith NoGit table "" true (fun ws ->
            git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
            write (at ws ".gitignore") "_code_agent/\n.specify/\n/shop-api/\n/apps/web/\n"
            write (at ws "mine.txt") "human\n"
            giveOut ws
            write (at ws "docs/notes.md") "agent wrote this\n"
            git ws [ "add"; "docs" ] |> ignore
            git ws [ "commit"; "-q"; "-m"; "agent" ] |> ignore
            let package, diff, round = openRound ws
            Assert.Contains("+agent wrote this", diff)
            Assert.DoesNotContain("+human", diff)
            Assert.Contains("- the workspace itself: ", package)
            Assert.Equal(("", true), (let r = rangeOf round "" in r.Base, r.StartKnown))
            Assert.Contains(package.Split '\n', fun l -> l.Contains "lay there before the first card" && l.Contains "mine.txt"))

    [<Fact>]
    let ``FR-014 the same when the table came later: the first card said that there was no commit`` () =
        workspaceWith NoGit "" "" true (fun ws ->
            git ws [ "init"; "-q"; "-b"; "main" ] |> ignore
            write (at ws ".gitignore") "_code_agent/\n.specify/\n/shop-api/\n/apps/web/\n"
            giveOut ws
            write (at ws "docs/notes.md") "agent wrote this\n"
            setTable ws table
            commitAll ws "agent"
            File.Delete(at ws ".git/logs/HEAD")
            let package, diff, round = openRound ws
            Assert.Equal(("", true, "it had no commit when the first card of the session went out"), (let r = rangeOf round "" in r.Base, r.StartKnown, r.BaseFrom))
            Assert.Contains("+agent wrote this", diff)
            Assert.DoesNotContain("--base REV", package))

    /// A commit whose time git takes as `at'`.
    let private commitIn (repo: string) (at': DateTime) (file: string) (text: string) =
        write (at repo file) text
        git repo [ "add"; "-A" ] |> ignore
        let env = [ for who in [ "AUTHOR"; "COMMITTER" ] do
                        $"GIT_{who}_NAME", "test"
                        $"GIT_{who}_EMAIL", "test@example.com"
                        $"GIT_{who}_DATE", at'.ToString "yyyy-MM-ddTHH:mm:ssZ" ]
        match Repos.runGitWith env repo [ "commit"; "-q"; "--no-gpg-sign"; "-m"; file ] 60_000 with
        | Ok _ -> ()
        | Error e -> failwith e

    [<Theory>]
    // recorded by the first card; listed later, so its reflog tells; two cards in the second of the first that do not agree
    [<InlineData("recorded")>]
    [<InlineData("listed late")>]
    [<InlineData("two cards")>]
    [<InlineData("no reflog")>]
    let ``a commit of the human in the second of the first card can show too much, and never too little`` (how: string) =
        workspaceWith Ignores (if how = "listed late" then "" else table) "" true (fun ws ->
            let api = at ws "shop-api"
            for r in [ api; at ws "apps/web" ] do anHourOld r
            // the last tenth of a second, to see that nothing is rounded up
            let second = DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc)
            commitIn api (second.AddSeconds -1.0) "src/before.txt" "human, a second earlier\n"
            let earlier = headOf api
            commitIn api second "src/same.txt" "human, in the same second\n"
            let start = headOf api
            match Steps.nextWith true (nextOptions ws None) (second.AddMilliseconds 900.0) with
            | Ok r -> Assert.NotEmpty r.Cards
            | Error e -> failwith e.Message
            commitIn api second "src/agent.txt" "agent, in the same second\n"
            if how = "listed late" then setTable ws table
            if how = "two cards" || how = "no reflog" then
                let runs = at (Runs.sessionDir ws session) "runs"
                write (at runs "z__impl__1/run.json") ((File.ReadAllText(at runs "fan__impl__1/run.json")).Replace(start, headOf api).Replace("fan__impl__1", "z__impl__1"))
            if how = "no reflog" then File.Delete(at api ".git/logs/HEAD")
            let package, diff, round = openRound ws
            let r = rangeOf round "shop-api"
            Assert.True(diff.Contains "+agent, in the same second" || (how = "no reflog" && not r.StartKnown && package.Contains "commits made in the session may be missing"), $"{r}")
            Assert.Equal((if how = "recorded" then start elif how = "no reflog" then headOf api else earlier), r.Base)
            Assert.Equal((how = "listed late" || how = "two cards"), diff.Contains "+human, in the same second")
            Assert.DoesNotContain("+human, a second earlier", diff))

    [<Theory>]
    [<InlineData("shop-api", " in shop-api")>]
    [<InlineData("", "")>]
    let ``a base that was given is told for each repo of which nobody knows where the session started`` (id: string, where: string) =
        workspaceWith Ignores table "" true (fun ws ->
            let repo = if id = "" then ws else at ws id
            for r in [ ws; at ws "shop-api"; at ws "apps/web" ] do anHourOld r
            let start = headOf repo
            giveOut ws
            write (at repo "docs/agent.md") "agent\n"
            git repo [ "add"; "docs/agent.md" ] |> ignore
            git repo [ "commit"; "-q"; "-m"; "agent" ] |> ignore
            let given = headOf repo
            let runs = at (Runs.sessionDir ws session) "runs"
            write (at runs "z__impl__1/run.json") ((File.ReadAllText(at runs "fan__impl__1/run.json")).Replace(start, given).Replace("fan__impl__1", "z__impl__1"))
            let told (given: RepoDiff.Given) = let _, _, round = openWith given ws in RepoDiff.leftOutBefore ws session round
            // its reflog tells: the line that names the file, and not the other
            let line = Assert.Single(told (Map.ofList [ id, (Some "HEAD", None) ]))
            Assert.Contains("docs/agent.md; reins review open", line)
            File.Delete(at repo ".git/logs/HEAD")
            let named = if id = "" then "" else id + "="
            Assert.Equal<string list>(
                [ $"not known what was left out before {given.Substring(0, 12)}, the commit given with --base: neither a card nor the reflog says where the session started{where}; reins review open {session} --base {named}REV with an earlier commit shows more" ],
                told (Map.ofList [ id, (Some "HEAD", None) ]))
            // nobody gave a commit: the package says by itself where it starts
            Assert.Equal<string list>([], told Map.empty))

    [<Fact>]
    let ``a given base at HEAD is told in the rounds after it too`` () =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            for r in [ ws; api; at ws "apps/web" ] do anHourOld r
            let start = headOf api
            giveOut ws
            closeRuns ws
            let work (file: string) =
                write (at api file) "agent\n"
                git api [ "add"; file ] |> ignore
                git api [ "commit"; "-q"; "-m"; file ] |> ignore
            work "src/hidden.txt"
            let given = headOf api
            let runs = at (Runs.sessionDir ws session) "runs"
            write (at runs "z__impl__1/run.json") ((File.ReadAllText(at runs "fan__impl__1/run.json")).Replace(start, given).Replace("fan__impl__1", "z__impl__1"))
            File.Delete(at api ".git/logs/HEAD")
            let mutable given' = Map.ofList [ "shop-api", (Some "HEAD", None) ]
            for file in [ "src/one.txt"; "src/two.txt"; "src/three.txt" ] do
                let _, _, round = openWith given' ws
                let line = Assert.Single(RepoDiff.leftOutBefore ws session round)
                Assert.StartsWith($"not known what was left out before {given.Substring(0, 12)}, the commit given with --base", line)
                Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "changes_requested" ]))
                work file
                given' <- Map.empty)

    [<Theory>]
    [<InlineData false>]
    [<InlineData true>]
    let ``what the package of the workspace itself leaves out is told, also when two cards of one second do not agree`` (twoCards: bool) =
        workspaceWith Ignores table "" true (fun ws ->
            anHourOld ws
            let second = DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc)
            let start = headOf ws
            match Steps.nextWith true (nextOptions ws None) second with
            | Ok r -> Assert.NotEmpty r.Cards
            | Error e -> failwith e.Message
            commitIn ws second "docs/agent.md" "agent\n"
            if twoCards then
                let runs = at (Runs.sessionDir ws session) "runs"
                write (at runs "z__impl__1/run.json") ((File.ReadAllText(at runs "fan__impl__1/run.json")).Replace(start, headOf ws).Replace("fan__impl__1", "z__impl__1"))
            let _, diff, round = openWith (Map.ofList [ "", (Some "HEAD", None) ]) ws
            Assert.DoesNotContain("+agent", diff)
            let told = String.Join("\n", RepoDiff.leftOutBefore ws session round)
            Assert.Contains($"docs/agent.md; reins review open {session} --base {start} shows it all", told))

    /// `headAt` for a reflog of these moves (before, after, seconds from `at'`; one letter stands for a commit).
    let private log (lines: (string * string * int64) list) (head: string) (at': DateTime) =
        let dir = Path.Combine(Path.GetTempPath(), "reflog-" + Guid.NewGuid().ToString "N")
        try
            makeRepo dir
            let oid (c: string) = String(c[0], 40)
            let file = at dir ".git/logs/HEAD"
            let now = DateTimeOffset(at').ToUnixTimeSeconds()
            File.WriteAllLines(file, [ for (a, b, seconds) in lines -> $"{oid a} {oid b} t <t@example.com> {now + seconds} +0000\tcommit: x" ])
            File.SetLastWriteTimeUtc(file, at'.AddDays -1.0)
            RepoDiff.headAt dir at' (Some(oid head)) |> Option.map (Option.map (fun c -> c.Substring(0, 1)))
        finally TestHelpers.deleteTree dir

    [<Fact>]
    let ``FR-014 a reflog is trusted only when its times never go back and it ends at HEAD`` () =
        let since = DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc)
        let found lines head = log lines head since
        Assert.Equal(Some(Some "b"), found [ "a", "b", -100L; "b", "c", 100L; "c", "d", 200L ] "d")
        Assert.Equal(Some(Some "b"), found [ "a", "b", -100L; "b", "c", 0L; "c", "d", 0L ] "d")
        // nothing since
        Assert.Equal(Some(Some "c"), found [ "a", "b", -200L; "b", "c", -100L ] "c")
        // it goes back before the start, across it, after it
        Assert.Equal(None, found [ "a", "b", -100L; "b", "c", -200L; "c", "d", 100L ] "d")
        Assert.Equal(None, found [ "a", "b", -100L; "b", "c", -200L ] "c")
        Assert.Equal(None, found [ "a", "b", -100L; "b", "c", 100L; "c", "d", -50L ] "d")
        Assert.Equal(None, found [ "a", "b", -100L; "b", "c", 300L; "c", "d", 200L ] "d")
        // HEAD moved without it, before and after the start
        Assert.Equal(None, found [ "a", "b", -100L; "b", "c", 100L ] "d")
        Assert.Equal(None, found [ "a", "b", -200L; "b", "c", -100L ] "d")
        // an entry is missing: at the start, and after it; one long before it does not matter
        Assert.Equal(None, found [ "a", "b", -100L; "c", "d", 100L; "d", "e", 200L ] "e")
        Assert.Equal(None, found [ "a", "b", -100L; "b", "c", 100L; "d", "e", 200L ] "e")
        Assert.Equal(Some(Some "d"), found [ "a", "b", -300L; "c", "d", -200L; "d", "e", 200L ] "e")
        Assert.Equal(Some(Some "d"), found [ "a", "b", -300L; "c", "d", -200L ] "d")

module Contents =
    /// Names and bytes below `dir`. Not the times: git sets the time of a shared index when it reads it, as `git status` does.
    let private bytesOf (dir: string) =
        [ for f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories) |> Array.sort ->
              Path.GetRelativePath(dir, f), Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes f)) ]

    [<Theory>]
    [<InlineData "now">]
    [<InlineData "2.weeks.ago">]
    let ``FR-014 a split index stays as it is`` (expire: string) =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            for (k, v) in [ "core.splitIndex", "true"; "splitIndex.sharedIndexExpire", expire; "splitIndex.maxPercentChange", "0" ] do git api [ "config"; k; v ] |> ignore
            git api [ "update-index"; "--split-index" ] |> ignore
            Assert.NotEmpty(Directory.GetFiles(at api ".git", "sharedindex.*"))
            // old enough to expire
            for f in Directory.GetFiles(at api ".git", "sharedindex.*") do File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays -30.0)
            write (at api "src/a.txt") "two\n"
            write (at api "src/new.txt") "new\n"
            let before = bytesOf (at api ".git")
            let _, diff, round = openRound ws
            Assert.Equal<(string * string) list>(before, bytesOf (at api ".git"))
            Assert.Equal(2, (rangeOf round "shop-api").Files)
            Assert.Contains("+new", diff)
            closeRuns ws
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            Assert.Equal<(string * string) list>(before, bytesOf (at api ".git"))
            git api [ "status" ] |> ignore)

    [<Fact>]
    let ``FR-014 what only the index holds is listed, and so is what git was told not to look at`` () =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            for f in [ "back"; "cached"; "assumed"; "skipped" ] do write (at api $"src/{f}.txt") "one\n"
            commitAll api "more"
            giveOut ws
            write (at api "src/back.txt") "staged and taken back\n"
            write (at api "src/ghost.txt") "staged, then deleted\n"
            git api [ "add"; "-A" ] |> ignore
            write (at api "src/back.txt") "one\n"
            File.Delete(at api "src/ghost.txt")
            git api [ "rm"; "-q"; "--cached"; "src/cached.txt" ] |> ignore
            git api [ "update-index"; "--assume-unchanged"; "src/assumed.txt" ] |> ignore
            git api [ "update-index"; "--skip-worktree"; "src/skipped.txt" ] |> ignore
            write (at api "src/assumed.txt") "hidden\n"
            File.Delete(at api "src/skipped.txt")
            let package, _, round = openRound ws
            Assert.Equal(3, (rangeOf round "shop-api").Files)
            for f in [ "back"; "ghost" ] do
                Assert.Contains($"- shop-api/src/{f}.txt - its staged content is not the one on disk, which is what this package shows; a commit would take the staged one", package)
            Assert.Contains("- shop-api/src/cached.txt - it is staged as deleted, but the file is on disk; a commit would take the deletion", package)
            Assert.Contains("2 file(s) are marked assume-unchanged or skip-worktree (1 of them not on disk), so git does not look at them on disk, and the diff has only what is committed or staged of them: shop-api/src/assumed.txt, shop-api/src/skipped.txt", package))

    [<Fact>]
    let ``FR-014 a file with a merge conflict is named`` () =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            git api [ "checkout"; "-q"; "-b"; "other" ] |> ignore
            write (at api "src/a.txt") "theirs\n"
            commitAll api "theirs"
            git api [ "checkout"; "-q"; "main" ] |> ignore
            write (at api "src/a.txt") "ours\n"
            commitAll api "ours"
            giveOut ws
            Assert.ThrowsAny<exn>(fun () -> git api [ "merge"; "other" ] |> ignore) |> ignore
            let package, _, round = openRound ws
            Assert.Equal(1, (rangeOf round "shop-api").Files)
            Assert.Contains("- shop-api/src/a.txt - it has an unsolved merge conflict; look at the file itself", package))

    [<Theory>]
    [<InlineData true>]
    [<InlineData false>]
    let ``FR-014 a conflict of a changed and a deleted file is named, though the diff has nothing about it`` (deletedHere: bool) =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            git api [ "checkout"; "-q"; "-b"; "other" ] |> ignore
            let change () = write (at api "src/a.txt") "changed\n"
            let remove () = File.Delete(at api "src/a.txt")
            (if deletedHere then change () else remove ())
            commitAll api "theirs"
            git api [ "checkout"; "-q"; "main" ] |> ignore
            (if deletedHere then remove () else change ())
            commitAll api "ours"
            giveOut ws
            Assert.ThrowsAny<exn>(fun () -> git api [ "merge"; "other" ] |> ignore) |> ignore
            if deletedHere then File.Delete(at api "src/a.txt")
            let package, _, round = openRound ws
            Assert.Equal(1, (rangeOf round "shop-api").Files)
            Assert.Contains("- shop-api/src/a.txt - it has an unsolved merge conflict; look at the file itself", package))

    [<ShellFact>]
    let ``FR-014 when git crashes the signal is named, not the advice it printed before`` () =
        workspaceWith NoGit table "" true (fun ws ->
            let wrapper = at (Path.GetDirectoryName ws) "git"
            let real = (Tools.resolveExecutable "git").Value
            write wrapper $"#!/bin/sh\ncase \"$*\" in *--intent-to-add*) echo 'hint: a slow operation' >&2; kill -SEGV $$;; esac\nexec \"{real}\" \"$@\"\n"
            makeExecutable wrapper
            write (at ws "shop-api/src/new.txt") "x\n"
            let why = Repos.withGit (Some wrapper) (2, 50) (fun () -> refusal ws Map.empty)
            Assert.Contains("its diff could not be made: git was stopped by signal 11", why)
            Assert.DoesNotContain("hint", why))
        Assert.Equal("git exited with code 1", Repos.failureLine "hint: a\nhint: b\n" 1)
        Assert.Equal("fatal: bad", Repos.failureLine "hint: a\nfatal: bad\n" 128)

    [<Theory>]
    [<InlineData false>]
    [<InlineData true>]
    let ``FR-014 a new file outside the folders of a sparse checkout is shown`` (sparseIndex: bool) =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            write (at api "other/x.txt") "x\n"
            commitAll api "more"
            git api ([ "sparse-checkout"; "set"; "--cone" ] @ (if sparseIndex then [ "--sparse-index" ] else []) @ [ "src" ]) |> ignore
            write (at api "other/new.txt") "outside\n"
            let _, diff, _ = openRound ws
            Assert.Contains("+outside", diff))

    [<Fact>]
    let ``FR-014 an untracked file of the human that is gone is in the package, and step done refuses it`` () =
        workspaceWith Ignores table "" true (fun ws ->
            write (at ws "shop-api/mine.txt") "human notes\n"
            write (at ws "root-notes.txt") "human notes\n"
            match nextOf ws None true with Ok _ -> () | Error e -> failwith e
            File.Delete(at ws "shop-api/mine.txt")
            File.Delete(at ws "root-notes.txt")
            let package, _, round = openRound ws
            Assert.Equal(1, (rangeOf round "shop-api").Files)
            for f in [ "shop-api/mine.txt"; "root-notes.txt" ] do
                Assert.Contains($"- {f} - deleted; git did not track it, so its content cannot be shown", package)
            let reasons = finishCard ws
            has "file_outside_declared_set: shop-api/mine.txt" reasons
            has "file_outside_declared_set: root-notes.txt" reasons)

    [<Theory>]
    [<InlineData "{\"workspace\": broken">]
    [<InlineData "[]">]
    let ``FR-014 a manifest that cannot be read stops the package`` (manifest: string) =
        workspaceWith Ignores table "" true (fun ws ->
            write (Repos.manifestPath ws) manifest
            let code, text = reviewCli ws [ "open"; session ]
            Assert.Equal(1, code)
            Assert.Contains("pipeline.manifest.json cannot be read (", text)
            Assert.Empty(ReviewStore.rounds ws session)
            // no manifest at all: as before, the workspace is one repository
            File.Delete(Repos.manifestPath ws)
            Assert.Equal(0, fst (reviewCli ws [ "open"; session ])))

    [<Fact>]
    let ``FR-014 the diff shows the text git stores, not what a textconv program makes of it`` () =
        workspaceWith NoGit table "" true (fun ws ->
            let api = at ws "shop-api"
            write (at api ".gitattributes") "*.txt diff=upper\n"
            commitAll api "attributes"
            git api [ "config"; "diff.upper.textconv"; "echo CONVERTED; :" ] |> ignore
            giveOut ws
            write (at api "src/a.txt") "real text\n"
            let _, diff, _ = openRound ws
            Assert.Contains("+real text", diff)
            Assert.DoesNotContain("CONVERTED", diff))

    [<Fact>]
    let ``FR-014 the must-verify list has the files the diff shows no line of`` () =
        workspaceWith Ignores table "" true (fun ws ->
            giveOut ws
            let api = at ws "shop-api"
            File.WriteAllBytes(at api "x.pfx", [| 0uy; 1uy; 0uy; 255uy |])
            write (at api "src/Empty.fs") ""
            write (at ws "apps/web/src/Staged.fs") "let a = 1\n"
            git (at ws "apps/web") [ "add"; "src/Staged.fs" ] |> ignore
            File.Delete(at ws "apps/web/src/Staged.fs")
            openRound ws |> ignore
            let card = ReviewRequest.gateTextWith None ws session "pipeline-full" true
            Assert.Contains("[tool] marked shop-api/x.pfx: access: ", card)
            Assert.Contains("[tool] source changed, no test file changed: shop-api/src/Empty.fs", card)
            Assert.Contains("[tool] source changed, no test file changed: apps/web/src/Staged.fs", card))

module Shown =
    let private gate (ws: string) = Steps.reviewGateRefusal ws session "review-gate"

    /// The gate as if the human had approved the newest round.
    let private gateOfApproved (ws: string) =
        match ReviewStore.latestRound ws session with
        | Ok r -> ReviewShown.staleness ws session r
        | Error e -> failwith e

    /// A package with one changed file, and no run in progress.
    let private withRound (kind: Root) (f: string -> unit) =
        workspaceWith kind table "" true (fun ws ->
            giveOut ws
            write (at ws "shop-api/src/a.txt") "reviewed\n"
            write (at ws "shop-api/src/new.txt") "new\n"
            Assert.Equal(0, fst (reviewCli ws [ "open"; session ]))
            closeRuns ws
            f ws)

    let private refusedFor (ws: string) (parts: string list) =
        let code, text = reviewCli ws [ "verdict"; session; "approved" ]
        Assert.Equal(1, code)
        for p in "approved is refused: the workspace is not what the package of round 1 showed" :: $"run reins review open {session} again" :: parts do Assert.Contains(p, text)
        Assert.True((ReviewStore.readVerdict ws session 1).IsNone)

    [<Theory>]
    [<InlineData("change", "shop-api (shop-api/): 1 file(s): shop-api/src/a.txt")>]
    [<InlineData("new", "shop-api (shop-api/): 1 file(s): shop-api/src/late.txt")>]
    [<InlineData("delete", "shop-api (shop-api/): 1 file(s): shop-api/src/new.txt")>]
    [<InlineData("mode", "shop-api (shop-api/): 1 file(s): shop-api/src/a.txt")>]
    [<InlineData("stage", "shop-api (shop-api/): 1 file(s): shop-api/src/a.txt")>]
    [<InlineData("commit", "shop-api (shop-api/): 1 file(s): shop-api/src/late.txt")>]
    [<InlineData("hide", "web (apps/web/): 1 file(s): apps/web/src/a.txt")>]
    [<InlineData("root", "the workspace itself: 1 file(s): docs/notes.md")>]
    [<InlineData("ignore", "the workspace itself: 1 file(s): .gitignore")>]
    [<InlineData("many", "shop-api (shop-api/): 12 file(s): shop-api/src/late0.txt")>]
    [<InlineData("unlisted", "web (apps/web/) was in the repo table and is not there now")>]
    [<InlineData("commit another", "shop-api (shop-api/): 1 file(s): shop-api/src/a.txt")>]
    [<InlineData("ignore staged", "the workspace itself: 1 file(s): .gitignore")>]
    [<InlineData("ignore committed", "the workspace itself: 1 file(s): .gitignore")>]
    let ``FR-014 a change nobody has seen stops approved, not changes_requested`` (what: string, told: string) =
        if what <> "mode" || not (OperatingSystem.IsWindows()) then
            withRound Ignores (fun ws ->
                let api = at ws "shop-api"
                match what with
                | "change" -> write (at api "src/a.txt") "changed after the package\n"
                | "new" -> write (at api "src/late.txt") "x\n"
                | "delete" -> File.Delete(at api "src/new.txt")
                | "mode" -> makeExecutable (at api "src/a.txt")
                | "stage" ->
                    write (at api "src/a.txt") "staged only\n"
                    git api [ "add"; "src/a.txt" ] |> ignore
                    write (at api "src/a.txt") "reviewed\n"
                | "commit" ->
                    write (at api "src/late.txt") "x\n"
                    commitAll api "late"
                | "hide" ->
                    git (at ws "apps/web") [ "update-index"; "--assume-unchanged"; "src/a.txt" ] |> ignore
                    write (at ws "apps/web/src/a.txt") "hidden\n"
                | "root" -> write (at ws "docs/notes.md") "late\n"
                | "ignore" -> File.AppendAllText(at ws ".gitignore", "*.secret\n")
                // the shown text is on disk all the time, and another one gets into the history
                | "commit another" ->
                    write (at api "src/a.txt") "committed only\n"
                    git api [ "commit"; "-q"; "-a"; "-m"; "other text" ] |> ignore
                    write (at api "src/a.txt") "reviewed\n"
                | "ignore staged"
                | "ignore committed" ->
                    let text = File.ReadAllText(at ws ".gitignore")
                    write (at ws ".gitignore") (text + "*.secret\n")
                    git ws [ "add"; ".gitignore" ] |> ignore
                    write (at ws ".gitignore") text
                    if what = "ignore committed" then
                        git ws [ "commit"; "-q"; "-m"; "ignore" ] |> ignore
                        git ws [ "add"; ".gitignore" ] |> ignore
                | "many" -> for i in 0 .. 11 do write (at api $"src/late{i}.txt") "x\n"
                | _ -> setTable ws """[{"id":"shop-api","path":"shop-api"}]"""
                refusedFor ws ([ told ] @ (if what = "many" then [ "and 2 more" ] else []))
                Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "changes_requested" ])))

    [<Fact>]
    let ``FR-014 the gate refuses an approved round when something changed after the verdict`` () =
        withRound Ignores (fun ws ->
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            Assert.Equal(None, gate ws)
            // committing exactly what was shown is no change
            commitAll (at ws "shop-api") "as reviewed"
            Assert.Equal(None, gate ws)
            write (at ws "shop-api/src/a.txt") "changed after the verdict\n"
            match gate ws with
            | Some why ->
                Assert.Contains("approve is refused: the workspace is not what the package of round 1 showed: shop-api (shop-api/): 1 file(s): shop-api/src/a.txt", why)
                Assert.Contains("the human gives a new verdict", why)
            | None -> failwith "the gate passes"
            // a round that does not say what it showed
            write (at ws "shop-api/src/a.txt") "reviewed\n"
            Assert.Equal(None, gate ws)
            File.Delete(ReviewShown.shownPath ws session 1)
            Assert.Contains("does not say what its package showed", (gate ws).Value))

    [<Fact>]
    let ``FR-014 what reins writes between the package and the gate stops nothing`` () =
        withRound Ignores (fun ws ->
            write (at ws "specs/x/tasks.md") "# Tasks\n\n> **Authority:** beads rust (`br`)\n\n- [ ] T001 One\n"
            commitAll ws "spec"
            write (Repos.manifestPath ws) ((manifestText table).TrimEnd('}') + "}" + ""","tracker":{"type":"beads"}}""")
            // a workspace that keeps these files in git, where no ignore rule hides them
            let kept = [ "_code_agent/s1/notes.json"; ".specify/workflows/runs/r9/state.json"; ".agents/memory/kept.md"; ".codesearch.db/kept.json" ]
            for f in kept do write (at ws f) "before\n"
            git ws ([ "add"; "-f"; "--" ] @ kept) |> ignore
            commitAll ws "tracker"
            Assert.Equal(0, fst (reviewCli ws [ "open"; session ]))
            for (line, claim) in [ 1, "wrong"; 2, "slow" ] do
                let file = if line = 1 then "shop-api/src/a.txt:1" else "shop-api/src/new.txt:1"
                Assert.Equal(0, fst (reviewCli ws [ "findings"; "add"; session; "--at"; file; "--severity"; "major"; "--claim"; claim; "--evidence"; "e"; "--suggest"; "s" ]))
            let ids = match ReviewStore.latestRound ws session with Ok r -> [ for f in r.Findings -> f.Id ] | Error e -> failwith e
            let out = new StringWriter()
            let triage (args: string list) =
                // the tracker writes its files, and tasks.md is rendered again
                let create: ReviewTriage.CreateTask = fun _ _ ->
                    write (at ws ".beads/issues.jsonl") "{}\n"
                    write (at ws "specs/x/tasks.md") "# Tasks\n\n> **Authority:** beads rust (`br`)\n\n- [x] T001 One\n- [ ] T002 Fix\n"
                    Ok "bd-1"
                Assert.True(ReviewCli.runWithTracker (Some(Some create, "fake")) out out now ws ("triage" :: session :: args) = 0, out.ToString())
            triage [ ids[0]; "discuss"; "--message"; "why?" ]
            triage [ ids[0]; "accept" ]
            triage [ ids[1]; "reject"; "--reason"; "it is fast enough" ]
            Assert.True(File.Exists(at ws ".beads/issues.jsonl"))
            Assert.NotEmpty(Directory.GetFiles(at ws ".agents/memory", "*", SearchOption.AllDirectories))
            Assert.Equal(0, fst (reviewCli ws [ "submit"; session ]))
            // `step next`: ignore lines, the state of the tools and of the engine
            for line in Apply.ensureIgnored ws Apply.ignoreEntries do Assert.StartsWith("OK", line)
            write (at ws ".agents/tools.status.json") "{}\n"
            for f in kept do write (at ws f) "{}\n"
            // the feature owner writes the dossier after the verdict
            write (at ws "specs/x/dossier.md") "# Dossier\n"
            // the finding and the protected areas are marked, so each file has an ok of its own
            let answer = at (Path.GetDirectoryName ws) "answer.txt"
            let parts = match ReviewStore.latestRound ws session |> Result.bind (ReviewParts.listOf ws session) with Ok ps -> ps | Error e -> failwith e
            write answer ("review\nok " + String.Join(" ", [ for p in parts -> p.Number ]))
            Assert.Equal((0, ""), (let code, text = reviewCli ws [ "answer"; session; "--round"; string (List.last (ReviewStore.rounds ws session)); "--file"; answer ] in code, (if code = 0 then "" else text)))
            Assert.Equal(None, gate ws))

    /// shop-api has the submodule `lib`, which has the submodule `deep`, and a clone nobody lists; the workspace has the
    /// submodule `tool`. `before`: more, before the first card goes out.
    let private withSubmodules (before: string -> unit) (f: string -> unit) =
        workspaceWith Ignores table "" true (fun ws ->
            let top = Path.GetDirectoryName ws
            for name in [ "library"; "deeper"; "tools" ] do makeRepo (at top name)
            git (at top "library") [ "submodule"; "add"; "-q"; at top "deeper"; "deep" ] |> ignore
            commitAll (at top "library") "deep"
            let api = at ws "shop-api"
            git api [ "submodule"; "add"; "-q"; at top "library"; "lib" ] |> ignore
            git api [ "submodule"; "update"; "-q"; "--init"; "--recursive" ] |> ignore
            commitAll api "lib"
            git ws [ "submodule"; "add"; "-q"; at top "tools"; "tool" ] |> ignore
            commitAll ws "tool"
            makeRepo (at api "vendor/clone")
            before ws
            match nextOf ws None true with Ok _ -> () | Error e -> failwith e
            write (at api "src/a.txt") "reviewed\n"
            f ws)

    let private openAndClose (ws: string) =
        Assert.Equal(0, fst (reviewCli ws [ "open"; session ]))
        closeRuns ws

    [<Theory>]
    [<InlineData("shop-api/lib/src/a.txt", "shop-api (shop-api/): 1 file(s): shop-api/lib/src/a.txt")>]
    [<InlineData("shop-api/lib/new.txt", "shop-api (shop-api/): 1 file(s): shop-api/lib/new.txt")>]
    [<InlineData("shop-api/lib/deep/src/a.txt", "shop-api (shop-api/): 1 file(s): shop-api/lib/deep/src/a.txt")>]
    [<InlineData("shop-api/vendor/clone/src/a.txt", "shop-api (shop-api/): 1 file(s): shop-api/vendor/clone/src/a.txt")>]
    [<InlineData("tool/src/a.txt", "the workspace itself: 1 file(s): tool/src/a.txt")>]
    let ``FR-014 an edit inside a submodule or an unlisted clone after the package stops approved`` (file: string, told: string) =
        withSubmodules ignore (fun ws ->
            openAndClose ws
            Assert.DoesNotContain("hold uncommitted or new files", File.ReadAllText(ReviewStore.packagePath ws session 1))
            write (at ws file) "never reviewed\n"
            refusedFor ws [ told ]
            // there when the package is made: named in it, and known from then on
            openAndClose ws
            let repo = if file.StartsWith "tool" then "tool" else file.Substring(0, file.LastIndexOf(if file.Contains "/src/" then "/src/" else "/new"))
            Assert.Contains($"git repositories inside it hold uncommitted or new files; what they are is not in this package, look at them there: {repo} (1 file(s): {file.Substring(repo.Length + 1)})", File.ReadAllText(ReviewStore.packagePath ws session 2))
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            Assert.Equal(None, gate ws)
            write (at ws file) "changed again\n"
            Assert.Contains($"is not what the package of round 2 showed: {told}", (gate ws).Value)
            // hidden from git
            write (at ws file) "never reviewed\n"
            Assert.Equal(None, gate ws)
            write (at ws $"{repo}/src/b.txt") "one\n"
            Assert.Contains($"{repo}/src/b.txt", (gate ws).Value))

    [<Fact>]
    let ``FR-014 what is committed as it was shown is no change, also with a submodule; a new commit inside one is`` () =
        let before (ws: string) =
            write (at ws "shop-api/lib/notes.txt") "stays uncommitted\n"
            File.AppendAllText(at ws ".gitignore", "*.secret\n")
            git ws [ "update-index"; "--assume-unchanged"; "tool" ] |> ignore
        withSubmodules before (fun ws ->
            let api, lib = at ws "shop-api", at ws "shop-api/lib"
            write (at lib "src/a.txt") "moved on\n"
            git lib [ "commit"; "-q"; "-a"; "-m"; "moved on" ] |> ignore
            openAndClose ws
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            git api [ "add"; "src"; "lib" ] |> ignore
            git api [ "commit"; "-q"; "-m"; "as shown" ] |> ignore
            git ws [ "add"; ".gitignore" ] |> ignore
            git ws [ "commit"; "-q"; "-m"; "as shown" ] |> ignore
            Assert.Equal(None, gate ws)
            commitAll lib "nobody saw it"
            Assert.Contains("shop-api/lib", (gate ws).Value)
            // git was told to say nothing about this one
            write (at ws "tool/src/a.txt") "moved on\n"
            commitAll (at ws "tool") "nobody saw it"
            Assert.Contains("the workspace itself: 1 file(s): tool", (gate ws).Value))

    [<Fact>]
    let ``FR-014 the programs a clone brings are not run before anybody judged it`` () =
        withSubmodules ignore (fun ws ->
            let ran = at (Path.GetDirectoryName ws) "ran"
            let bring () =
                let clone = at ws "shop-api/vendor/late"
                makeRepo clone
                write (at clone ".gitattributes") "*.txt filter=bad\n"
                git clone [ "config"; "filter.bad.clean"; $"touch '{ran}'; cat" ] |> ignore
                write (at clone "src/a.txt") "two\n" // the same size, so git has to read it
            openAndClose ws
            bring ()
            refusedFor ws [ "nested git repository shop-api/vendor/late: no card has recorded it, and its own config names programs git would run on its files (filter.bad.clean)" ]
            let code, text = reviewCli ws [ "open"; session ]
            Assert.Equal(1, code)
            Assert.Contains("shop-api/vendor/late: no card has recorded it", text)
            Assert.False(File.Exists ran)
            // no card recorded any repository: the human reviews what is there
            for run in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do File.Delete(at run "run.json")
            Assert.Equal(0, fst (reviewCli ws [ "open"; session; "--base"; "HEAD"; "--base"; "shop-api=HEAD"; "--base"; "web=HEAD" ])))

    [<Fact>]
    let ``FR-014 a file the desktop writes by itself is no change until git tracks it`` () =
        withSubmodules ignore (fun ws ->
            let api = at ws "shop-api"
            let name = ".DS_Store"
            write (at api $"src/{name}") "1\n"
            openAndClose ws
            Assert.DoesNotContain("hold uncommitted or new files", File.ReadAllText(ReviewStore.packagePath ws session 1))
            for other in [ "Thumbs.db"; "desktop.ini"; "Desktop.ini" ] do write (at api $"src/{other}") "x\n"
            // it is in the diff, and it changes, goes and comes
            write (at api $"src/{name}") "2\n"
            for f in [ name; $"shop-api/{name}"; $"shop-api/lib/{name}"; $"tool/{name}" ] do write (at ws f) "x\n"
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            Assert.Equal(None, gate ws)
            File.Delete(at api $"src/{name}")
            Assert.Equal(None, gate ws)
            write (at api $"src/{name}") "1\n"
            for f in [ name; "src/Thumbs.db"; "src/desktop.ini"; "src/Desktop.ini" ] do File.Delete(at api f)
            git api [ "add"; "src" ] |> ignore
            git api [ "commit"; "-q"; "-m"; "as shown" ] |> ignore
            Assert.Equal(None, gate ws)
            write (at api $"src/{name}") "tracked now\n"
            Assert.Contains($"shop-api/src/{name}", (gate ws).Value)
            git api [ "checkout"; "-q"; "--"; "src" ] |> ignore
            write (at api name) "never shown\n"
            Assert.Equal(None, gate ws)
            git api [ "add"; name ] |> ignore
            Assert.Contains($"shop-api/{name}", (gate ws).Value)
            git api [ "commit"; "-q"; "-m"; "never shown" ] |> ignore
            Assert.Contains($"shop-api/{name}", (gate ws).Value)
            // a given head: such a file alone does not make it a part, and neither does a clone, which is never shown
            git api [ "reset"; "-q"; "HEAD~1" ] |> ignore
            let _, _, round = openWith (Map.ofList [ "shop-api", (None, Some "HEAD") ]) ws
            Assert.Equal(None, (rangeOf round "shop-api").LeftOut))

    [<Fact>]
    let ``the change is whole, whatever a setting or a replaced commit says to git`` () =
        workspaceWith NoGit "" "" true (fun ws ->
            let top = Path.GetDirectoryName ws
            git top [ "init"; "-q"; "-b"; "main" ] |> ignore
            write (at top ".gitignore") "/state/\n/ws/_code_agent/\n/ws/.specify/\n"
            commitAll top "start"
            let start = headOf top
            write (at top "other/x.txt") "x\n"
            write (at ws "docs/x.txt") "x\n"
            commitAll top "change"
            let shows (what: string) =
                Assert.Equal(0, fst (reviewCli ws [ "open"; session; "--base"; start ]))
                let dir = ReviewStore.roundDir ws session (ReviewStore.rounds ws session |> List.last)
                let diff = File.ReadAllText(at dir "diff.patch")
                for file in [ "other/x.txt"; "ws/docs/x.txt" ] do Assert.True(diff.Contains $"+++ b/{file}", $"{what} hides {file}")
            shows "nothing"
            File.AppendAllText(at top ".git/config", "[diff]\n\trelative = true\n")
            shows "diff.relative"
            // the same commit, as if it had the files of the start
            git top [ "replace"; headOf top; start ] |> ignore
            shows "a replaced commit")

    [<Fact>]
    let ``FR-014 of a larger repository the files of the workspace folder are compared, not its commits`` () =
        workspaceWith NoGit table "" true (fun ws ->
            let top = Path.GetDirectoryName ws
            git top [ "init"; "-q"; "-b"; "main" ] |> ignore
            write (at top ".gitignore") "/state/\n/ws/_code_agent/\n/ws/.specify/\n/ws/shop-api/\n/ws/apps/\n"
            write (at top "other/x.txt") "x\n"
            write (at ws "docs/more.md") "more\n"
            commitAll top "all"
            makeRepo (at ws "vendor")
            match nextOf ws None true with Ok _ -> () | Error e -> failwith e
            write (at ws "docs/notes.md") "reviewed\n"
            openAndClose ws
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            // another folder of it, and a file that was only written again
            write (at top "other/x.txt") "elsewhere\n"
            git top [ "commit"; "-q"; "-m"; "elsewhere"; "--"; "other" ] |> ignore
            File.SetLastWriteTimeUtc(at ws "docs/more.md", DateTime.UtcNow.AddMinutes 1.0)
            Assert.Equal(None, gate ws)
            git top [ "add"; "ws/docs" ] |> ignore
            git top [ "commit"; "-q"; "-m"; "as shown" ] |> ignore
            Assert.Equal(None, gate ws)
            let refuses (file: string) = Assert.Contains($"the workspace itself: 1 file(s): {file}", (gate ws).Value)
            write (at ws "docs/more.md") "never shown\n"
            refuses "docs/more.md"
            git top [ "commit"; "-q"; "-a"; "-m"; "never shown" ] |> ignore
            refuses "docs/more.md"
            git top [ "reset"; "-q"; "--hard"; "HEAD~1" ] |> ignore
            Assert.Equal(None, gate ws)
            // staged only, of a file that was shown
            git top [ "reset"; "-q"; "--soft"; "HEAD~1" ] |> ignore
            Assert.Equal(None, gate ws)
            write (at ws "docs/notes.md") "staged\n"
            git top [ "add"; "ws/docs" ] |> ignore
            write (at ws "docs/notes.md") "reviewed\n"
            refuses "docs/notes.md"
            git top [ "reset"; "-q" ] |> ignore
            write (at ws "vendor/src/a.txt") "never shown\n"
            refuses "vendor/src/a.txt")

    [<Fact>]
    let ``FR-014 a file reins wrote before the package does not excuse going back to it`` () =
        withRound Ignores (fun ws ->
            let notes = at ws "docs/notes.md"
            PathSafety.SafeFile.WriteAllText(notes, "by reins, before\n")
            write notes "by the agent\n"
            openAndClose ws
            write notes "by reins, before\n"
            Assert.Contains("docs/notes.md", (gateOfApproved ws).Value)
            write notes "by the agent\n"
            Assert.Equal(None, gateOfApproved ws)
            // written by reins after the package: its own
            PathSafety.SafeFile.WriteAllText(notes, "by reins, after\n")
            Assert.Equal(None, gateOfApproved ws))

    [<Fact>]
    let ``FR-014 the gate card tells that the approved work has changed`` () =
        let step = "  - id: review-final\n    type: gate\n    message: Final check\n    options: [approve, reject]\n    verdict_input: final_verdict\n    verdict_file: review\n"
        workspaceWith Ignores table step true (fun ws ->
            giveOut ws
            write (at ws "shop-api/src/a.txt") "reviewed\n"
            openAndClose ws
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            write (at ws ".specify/workflows/runs/r1/state.json")
                """{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"review-final","created_at":"2026-12-22T08:00:00Z","step_results":{"review-final":{"type":"gate","status":"paused"}}}"""
            write (at ws "shop-api/src/a.txt") "changed after the verdict\n"
            match Steps.nextWith true { nextOptions ws None with AcceptProtected = true } DateTime.UtcNow with
            | Ok r -> Assert.NotEmpty r.Cards
            | Error e -> failwith e.Message
            let text = File.ReadAllText(at (Runs.sessionDir ws session) "runs/review-final/card.json")
            Assert.Contains("REVIEW GATE: the verdict is approved, but approve is refused: the workspace is not what the package of round 1 showed: shop-api (shop-api/): 1 file(s): shop-api/src/a.txt", text)
            Assert.Contains("or reply reject to abort the run", text))

    [<Fact>]
    let ``FR-014 without a repo table the verdict and the gate need everything committed and shown`` () =
        workspaceWith Ignores "" "" true (fun ws ->
            Assert.Equal(0, fst (reviewCli ws [ "open"; session ]))
            Assert.False(File.Exists(ReviewShown.shownPath ws session 1))
            write (at ws "docs/notes.md") "late\n"
            // spec 022: nobody saw it, since the package holds commits only
            let code, text = reviewCli ws [ "verdict"; session; "approved" ]
            Assert.Equal(1, code)
            Assert.Contains("docs/notes.md", text)
            commitAll ws "late"
            Assert.Equal(0, fst (reviewCli ws [ "open"; session; "--base"; "HEAD~1" ]))
            Assert.Equal(0, fst (reviewCli ws [ "verdict"; session; "approved" ]))
            Assert.Equal(None, gate ws)
            write (at ws "docs/notes.md") "later\n"
            Assert.Contains("docs/notes.md", (gate ws).Value))

// ---------------------------------------------------------------------------
// FR-015: map, evidence and reuse check
// ---------------------------------------------------------------------------

/// A provider with one index per store, as the real one: each repo's index holds the rows given for it, with paths
/// relative to the indexed folder. It answers for the names and the files the query asks for.
type private Maps(ws: string, rows: (string * (string * string * int) list) list) =
    member val Built: string list = [] with get, set
    member val Queries: (string * string) list = [] with get, set
    member this.Provider: CodeMap.Provider =
        { Name = "codebase-memory-mcp"
          Installed = true
          Version = fun () -> Some "0.13.0"
          Run =
            fun argv _ ->
                match argv with
                | [ "cli"; "--quiet"; "index_repository"; "--repo-path"; path ] ->
                    this.Built <- this.Built @ [ Path.GetRelativePath(ws, path).Replace('\\', '/') ]
                    Some 0, "{}"
                | "cli" :: "--quiet" :: "list_projects" :: _ -> Some 0, $"{{\"projects\":[{{\"name\":\"{List.last this.Built}\"}}]}}"
                | "cli" :: "--quiet" :: "query_graph" :: "--project" :: name :: "--query" :: q :: _ ->
                    this.Queries <- this.Queries @ [ name, q ]
                    let own = rows |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd |> Option.defaultValue []
                    if q.Contains "[r:CALLS]" then
                        Some 0, "{\"columns\":[\"caller\",\"caller_file\",\"caller_line\",\"target\",\"target_file\"],\"rows\":["
                                + String.Join(",", [ for (sym, file, line) in own do if q.Contains $"b.file_path = '{file}'" then $"[\"caller\",\"src/Use.fs\",\"9\",\"{sym}\",\"{file}\"]" ]) + "]}"
                    elif q.Contains "[r:USAGE]" then Some 0, """{"columns":[],"rows":[]}"""
                    else
                        let asked (sym: string, file: string) =
                            not (q.Contains "WHERE") || q.Contains $"n.file_path = '{file}'" || q.Contains $"n.name = '{sym}'"
                            || Regex.Matches(q, "CONTAINS '([^']+)'") |> Seq.exists (fun m -> sym.Contains m.Groups[1].Value)
                        Some 0, "{\"columns\":[\"name\",\"kind\",\"file\",\"line\"],\"rows\":["
                                + String.Join(",", [ for (sym, file, line) in own do if asked (sym, file) then $"[\"{sym}\",\"Function\",\"{file}\",\"{line}\"]" ]) + "]}"
                | _ -> None, "" }

let private mapTable = """[{"id":"shop-api","path":"shop-api","depends_on":["billing"]},{"id":"web","path":"apps/web"},{"id":"billing","path":"billing"}]"""

/// shop-api uses `chargeCard` of billing; the web repo has a name of its own that sounds alike.
let private withCode (kind: Root) (mapped: bool) (f: string -> unit) =
    workspaceWith kind "" "" true (fun ws ->
        makeRepo (at ws "billing")
        write (at ws "shop-api/src/Order.fs") "module Order\nlet orderTotal x = chargeCard x\n"
        write (at ws "shop-api/src/Use.fs") "module Use\nlet caller () = orderTotal 1\n"
        write (at ws "billing/src/Charge.fs") "module Charge\nlet chargeCard x = x\nlet unusedThing = 1\n"
        write (at ws "apps/web/src/View.fs") "module View\nlet orderTotalView = 1\n"
        for repo in [ "shop-api"; "billing"; "apps/web" ] do
            write (at ws $"{repo}/.gitignore") "generated/\n"
            commitAll (at ws repo) "code"
        write (Repos.manifestPath ws) ((manifestText mapTable).TrimEnd('}') + "}" + (if mapped then "," + mapKeys else "") + "}")
        f ws)

let private rowsOfCode =
    [ "shop-api", [ "orderTotal", "src/Order.fs", 2; "caller", "src/Use.fs", 2 ]
      "billing", [ "chargeCard", "src/Charge.fs", 2; "unusedThing", "src/Charge.fs", 3 ]
      "apps/web", [ "orderTotalView", "src/View.fs", 2 ]
      // the root's index also walked into a repo
      ".", [ "orderTotal", "shop-api/src/Order.fs", 2; "rootThing", "docs/tool.fs", 1 ] ]

let private slice (ws: string) (files: string list) = (CodeMap.sliceFor ws "T001: Change the order total" files [] 3000).Value

/// The evidence check of a cause in shop-api that names `symbol`.
let private cited (ws: string) (symbol: string) : Evidence.Outcome =
    let block = """{"cause":[{"file":"shop-api/src/Order.fs","line":2,"symbol":"SYMBOL"}]}""".Replace("SYMBOL", symbol)
    Evidence.check ws None Evidence.Implement (Some((JsonNode.Parse block).AsObject()))

module CodeOfRepos =
    [<Theory>]
    [<InlineData("ignores")>]
    [<InlineData("gitlinks")>]
    [<InlineData("nogit")>]
    let ``FR-015 the slice is about the repo of the card, then what it uses of the repos it depends on`` (kind: string) =
        withCode (match kind with "ignores" -> Ignores | "gitlinks" -> Gitlinks | _ -> NoGit) true (fun ws ->
            let maps = Maps(ws, rowsOfCode)
            CodeMap.withProvider maps.Provider (fun () ->
                let print = fingerprint (at ws "shop-api"), fingerprint (at ws "billing")
                let s = slice ws [ "shop-api/src/Order.fs" ]
                Assert.Equal((None, false, true), (s.FallbackReason, s.Stale, s.Rebuilt))
                Assert.Equal(headOf (at ws "shop-api"), s.MapCommit)
                Assert.Contains("- shop-api/src/Order.fs:2 `orderTotal` (Function)", s.Text)
                Assert.Contains("- caller (shop-api/src/Use.fs:9) -> orderTotal [CALLS]", s.Text)
                Assert.Contains("## Used of billing (billing/), a repo it depends on (map commit ", s.Text)
                Assert.Contains("- billing/src/Charge.fs:2 `chargeCard` (Function)", s.Text)
                Assert.DoesNotContain("unusedThing", s.Text)
                Assert.True(s.Text.IndexOf "`orderTotal`" < s.Text.IndexOf "`chargeCard`")
                Assert.DoesNotContain("apps/web", s.Text)
                Assert.Contains("callers in other repos are not listed", s.Text)
                // the provider knows each file by its path in the repo
                Assert.Contains(maps.Queries, fun (name, q) -> name = "shop-api" && q.Contains "n.file_path = 'src/Order.fs'")
                Assert.DoesNotContain(maps.Queries, fun (_, q) -> q.Contains "shop-api/")
                Assert.Equal<string list>([ "shop-api"; "billing" ], maps.Built)
                Assert.Equal(print, (fingerprint (at ws "shop-api"), fingerprint (at ws "billing")))
                // a commit in one repo makes only its map stale
                write (at ws "billing/src/Other.fs") "module Other\n"
                commitAll (at ws "billing") "more"
                Assert.False((slice ws [ "apps/web/src/View.fs" ]).Stale)
                slice ws [ "shop-api/src/Order.fs" ] |> ignore
                Assert.Equal<string list>([ "shop-api"; "billing"; "apps/web"; "billing" ], maps.Built)))

    [<Fact>]
    let ``FR-015 without a map the slice searches the repo of the card and those it depends on`` () =
        withCode NoGit false (fun ws ->
            let s = slice ws [ "shop-api/src/Order.fs" ]
            Assert.Equal(("fallback", "none"), (s.Provider, s.MapCommit))
            Assert.Contains("- shop-api/src/Use.fs — 1 reference(s)", s.Text)
            Assert.Contains("- billing/src/Charge.fs `chargeCard`", s.Text)
            Assert.DoesNotContain("apps/web", s.Text)
            // a card of the workspace itself: its own files, not those of the repos
            write (at ws "docs/tool.fs") "let orderTotal = 1\n"
            write (at ws "docs/other.fs") "let x = orderTotal\n"
            let s = slice ws [ "docs/tool.fs" ]
            Assert.Contains("- docs/other.fs — 1 reference(s)", s.Text)
            Assert.DoesNotContain("shop-api", s.Text))

    [<Fact>]
    let ``FR-015 map build and status speak of every repo`` () =
        withCode NoGit true (fun ws ->
            let maps = Maps(ws, rowsOfCode)
            let cli (verb: string) =
                let out = new StringWriter()
                let code = CodeMap.runCli ws out out [ verb ]
                code, out.ToString()
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Contains("map of billing (billing/): not built", snd (cli "status"))
                let code, text = cli "build"
                Assert.Equal(0, code)
                Assert.Contains("map of web: built at " + headOf (at ws "apps/web"), text)
                Assert.Contains("map of the workspace itself: not built: the workspace folder has no git", text)
                write (at ws "billing/src/More.fs") "module More\n"
                commitAll (at ws "billing") "more"
                let status = snd (cli "status")
                Assert.True(status.Contains "map of billing (billing/): stale", status)
                Assert.Contains("map of web (apps/web/): fresh", snd (cli "status"))))


    [<Fact>]
    let ``FR-015 what the session wrote and nobody committed is evidence, read from the file itself`` () =
        withCode Ignores true (fun ws ->
            let maps = Maps(ws, rowsOfCode)
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Equal(0, CodeMap.runCli ws TextWriter.Null TextWriter.Null [ "build" ])
                let check (json: string) = Evidence.check ws None Evidence.Implement (Some((JsonNode.Parse json).AsObject()))
                let cite (file: string) (symbol: string) = check ("""{"cause":[{"file":"FILE","line":1,"symbol":"SYMBOL"}]}""".Replace("FILE", file).Replace("SYMBOL", symbol))
                Assert.Equal((Some "map", None), (let o = cited ws "orderTotal" in o.Basis, o.Note))
                write (at ws "shop-api/src/New.fs") "module New\nlet brandNewName = 1\n"
                write (at ws "shop-api/src/Order.fs") "module Order\nlet renamedTotal x = chargeCard x\n"
                git (at ws "shop-api") [ "add"; "src/Order.fs" ] |> ignore
                write (at ws "docs/fresh.fs") "let ofTheRoot = 1\n"
                File.SetLastWriteTimeUtc(at ws "shop-api/src/Use.fs", DateTime.UtcNow) // git would like to refresh its index
                let print = fingerprint (at ws "shop-api")
                for (file, symbol) in [ "shop-api/src/New.fs", "New.brandNewName"; "shop-api/src/Order.fs", "renamedTotal"; "docs/fresh.fs", "ofTheRoot" ] do
                    let o = cite file symbol
                    Assert.Equal<string list>([], o.Reasons)
                    Assert.Equal(Some "map_stale", o.Basis)
                    Assert.Contains($"1 file(s) changed after the code map was built, so the files themselves were read and symbols looked for by word: {file}", o.Note.Value)
                slice ws [ "shop-api/src/Order.fs" ] |> ignore
                CodeMap.reuseCandidatesFor ws [ "shop-api/src/Order.fs" ] "Change `renamedTotal`" 8 |> ignore
                Assert.Equal(print, fingerprint (at ws "shop-api"))
                // the map still has the old name, the file does not
                has "unknown_symbol: orderTotal is not in shop-api/src/Order.fs (the file changed after the code map was built" (cite "shop-api/src/Order.fs" "orderTotal").Reasons
                has "unknown_symbol: orderTotal is not in the code map" (check """{"symbols":["orderTotal"]}""").Reasons
                // a name without a file is looked for in the changed files too
                let o = check """{"symbols":["brandNewName","chargeCard"]}"""
                Assert.Equal<string list>([], o.Reasons)
                Assert.Contains("shop-api/src/New.fs", o.Note.Value)
                write (at ws "shop-api/notes.md") "madeUp is a good name\n" // a note is no code
                has "unknown_symbol: madeUp is not in the code map" (check """{"symbols":["madeUp"]}""").Reasons
                // cited in a file that is as the map saw it: the changed files do not answer for that file
                let use' = cite "shop-api/src/Use.fs"
                has "unknown_symbol: brandNewName is not in the code map (map commit " (use' "brandNewName").Reasons
                has "and shop-api/src/Use.fs has not changed since; cite the file that holds it" (use' "brandNewName").Reasons
                Assert.Equal<string list>([], (use' "caller").Reasons)
                // a disk without cases finds it by another spelling, and then it is the changed file
                if File.Exists(at ws "Shop-API/src/new.fs") then Assert.Equal<string list>([], (cite "Shop-API/src/new.fs" "brandNewName").Reasons)
                has "unknown_symbol: New. has no name after the last dot" (cite "shop-api/src/New.fs" "New.").Reasons
                // committed: the map is older than HEAD, and the file decides all the same
                commitAll (at ws "shop-api") "work"
                Assert.Equal<string list>([], (cite "shop-api/src/New.fs" "brandNewName").Reasons)))

    [<Fact>]
    let ``FR-015 the slice and the reuse check name what changed since the map and search it by word`` () =
        withCode Ignores true (fun ws ->
            let maps = Maps(ws, rowsOfCode)
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Equal(0, CodeMap.runCli ws TextWriter.Null TextWriter.Null [ "build" ])
                Assert.DoesNotContain("Changed since", (slice ws [ "shop-api/src/Order.fs" ]).Text)
                write (at ws "shop-api/src/Late.fs") "module Late\nlet late () = orderTotal 2\n"
                write (at ws "shop-api/src/Order.fs") "module Order\nlet orderTotal x = chargeCard x + refundCard x\nlet orderTax = 1\n"
                write (at ws "billing/src/Charge.fs") "module Charge\nlet refundCard x = x\n"
                let s = (slice ws [ "shop-api/src/Order.fs" ]).Text
                Assert.Contains("## Changed since the commit of the map (word search, not in the sections above)", s)
                Assert.Contains("- shop-api/src/Order.fs (declared; it defines orderTotal, orderTax)", s)
                Assert.Contains("- shop-api/src/Late.fs — 1 reference(s)", s)
                Assert.Contains("2 file(s) are new or changed since the commit of the map; what the map says about them may be wrong", s)
                // the repo it depends on: not the name the map still has, but the one the file defines now
                Assert.Contains("1 file(s) changed since then, searched by word)", s)
                Assert.Contains("- billing/src/Charge.fs `refundCard`", s)
                Assert.DoesNotContain("`chargeCard`", s)
                let c = CodeMap.reuseCandidatesFor ws [ "shop-api/src/Order.fs" ] "Compute the `orderTax` and refund" 8
                Assert.Contains(c.Items, fun i -> i.Path = "shop-api/src/Order.fs" && i.Symbol = "orderTax")
                Assert.Contains(c.Items, fun i -> i.Path = "billing/src/Charge.fs" && i.Symbol = "refundCard")
                Assert.Contains("changed since the map was built, searched by word: billing/src/Charge.fs, shop-api/src/Late.fs, shop-api/src/Order.fs", c.Note.Value)))

    [<Fact>]
    let ``FR-015 when git cannot say what changed since the map, that is told`` () =
        withCode NoGit true (fun ws ->
            let maps = Maps(ws, rowsOfCode)
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Equal(0, CodeMap.runCli ws TextWriter.Null TextWriter.Null [ "build" ])
                // the commit of the map is gone from the history
                let stamp = CodeMap.stampPath (CodeMap.storeDir (at ws "shop-api") (CodeMap.readConfig ws))
                write stamp ((File.ReadAllText stamp).Replace(headOf (at ws "shop-api"), String('a', 40)))
                let o = cited ws "orderTotal"
                Assert.Equal<string list>([], o.Reasons)
                Assert.Equal(Some "map_stale", o.Basis)
                Assert.Contains("which files of shop-api changed since the map was built is not known: ", o.Note.Value)
                has "unknown_symbol: madeUp has no word match (which files of shop-api changed" (cited ws "madeUp").Reasons
                Assert.Contains("which files of shop-api changed", (CodeMap.reuseCandidatesFor ws [] "Change `orderTotal`" 8).Note.Value)))

    [<Fact>]
    let ``FR-015 a row of the workspace's own map does not answer for a listed repo`` () =
        // the root's index walked into shop-api, whose own map does not have the name any more
        withCode Ignores true (fun ws ->
            let maps = Maps(ws, [ for (repo, rows) in rowsOfCode -> repo, (if repo = "." then [ "goneName", "shop-api/src/Order.fs", 9; "rootThing", "docs/tool.fs", 1 ] else rows) ])
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Equal(0, CodeMap.runCli ws TextWriter.Null TextWriter.Null [ "build" ])
                has "unknown_symbol: goneName is not in the code map" (cited ws "goneName").Reasons
                Assert.Equal<string list>([], (cited ws "rootThing").Reasons)))

    [<Fact>]
    let ``FR-015 the reuse check finds code in every repo, that of the card's repo first, then of those it depends on`` () =
        withCode Ignores true (fun ws ->
            let candidates () = CodeMap.reuseCandidatesFor ws [ "shop-api/src/Order.fs" ] "Change `orderTotal` and the charge of a card" 8
            let paths (s: CodeMap.CandidateSet) = [ for c in s.Items -> c.Path ] |> List.distinct
            let maps = Maps(ws, rowsOfCode)
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Equal(0, CodeMap.runCli ws TextWriter.Null TextWriter.Null [ "build" ])
                let s = candidates ()
                Assert.Equal(("codebase-memory-mcp", None), (s.Provider, s.Note))
                // the row of the root's map that lies in a repo is counted once, from the map of that repo
                Assert.Equal<string list>([ "shop-api/src/Order.fs"; "apps/web/src/View.fs"; "billing/src/Charge.fs" ], paths s |> List.sortBy (fun p -> if p.StartsWith "shop" then 0 elif p.StartsWith "apps" then 1 else 2)))
            // no provider: the word search over the files of every repo
            CodeMap.withProvider { maps.Provider with Installed = false } (fun () ->
                let s = candidates ()
                Assert.Equal("fallback", s.Provider)
                for p in [ "shop-api/src/Order.fs"; "apps/web/src/View.fs"; "billing/src/Charge.fs" ] do Assert.Contains(p, paths s))
            // equal matches: the card's repo, the one it depends on, the rest
            write (at ws "apps/web/src/invoice.fs") "x\n"
            write (at ws "billing/src/invoice.fs") "x\n"
            write (at ws "shop-api/src/invoice.fs") "x\n"
            CodeMap.withProvider { maps.Provider with Installed = false } (fun () ->
                Assert.Equal<string list>(
                    [ "shop-api/src/invoice.fs"; "billing/src/invoice.fs"; "apps/web/src/invoice.fs" ],
                    paths (CodeMap.reuseCandidatesFor ws [ "shop-api/src/Order.fs" ] "print the invoice" 8))))

    [<Fact>]
    let ``FR-015 the files of a repo are read by its own ignore rules, new ones too, and a repo that cannot be read is said`` () =
        withCode Ignores false (fun ws ->
            write (at ws "shop-api/src/Fresh.fs") "let freshName = 1\n"
            write (at ws "shop-api/generated/Made.fs") "let madeName = 1\n"
            let files = CodeMap.projectFiles ws
            for f in [ "shop-api/src/Fresh.fs"; "billing/src/Charge.fs"; "apps/web/src/View.fs"; "docs/notes.md" ] do Assert.Contains(f, files)
            Assert.DoesNotContain("shop-api/generated/Made.fs", files)
            Assert.Equal(files.Length, (List.distinct files).Length)
            Assert.Equal((true, []), CodeMap.existsInFiles ws (fun f -> f = "shop-api/src/Fresh.fs"))
            File.WriteAllText(at ws "billing/.git/index", "broken")
            let files, notes = CodeMap.projectFilesWithNotes ws
            Assert.Contains("shop-api/src/Order.fs", files)
            Assert.StartsWith("repo 'billing' (billing) could not be read: ", List.exactlyOne notes)
            let s = CodeMap.reuseCandidatesFor ws [ "shop-api/src/Order.fs" ] "charge the order" 8
            Assert.Contains("repo 'billing' (billing) could not be read", s.Note.Value)
            // the evidence check does not call a name invented without saying where it could not look
            let block = """{"symbols":["nowhereAtAll"]}"""
            let o = Evidence.check ws None Evidence.Implement (Some((JsonNode.Parse block).AsObject()))
            Assert.Contains("repo 'billing' (billing) could not be read", List.exactlyOne o.Reasons))

    [<Fact>]
    let ``FR-015 the evidence check finds a symbol by the map of the repo that holds it`` () =
        withCode Gitlinks true (fun ws ->
            let maps = Maps(ws, rowsOfCode)
            CodeMap.withProvider maps.Provider (fun () ->
                Assert.Equal(0, CodeMap.runCli ws TextWriter.Null TextWriter.Null [ "build" ])
                let both (o: Evidence.Outcome) = o.Reasons, o.Basis
                // the name is in another repo than the cited file
                Assert.Equal(([], Some "map"), both (cited ws "chargeCard"))
                Assert.StartsWith("unknown_symbol: nowhereAtAll", List.exactlyOne (cited ws "nowhereAtAll").Reasons)
                // one repo moved on: a name only its files hold is found there, and the basis says so
                write (at ws "shop-api/src/Order.fs") "module Order\nlet lateName = 1\n"
                commitAll (at ws "shop-api") "late"
                Assert.Equal(([], Some "map_stale"), both (cited ws "lateName"))))

    [<Fact>]
    let ``FR-015 the limit of a word search is shared, so a large repo does not hide a small one`` () =
        let share = CodeMap.shareCap 10 [ [ 1..100 ]; [ 1..2 ]; []; [ 1..50 ] ]
        Assert.Equal<int list>([ 4; 2; 0; 4 ], List.map List.length share)
        Assert.Equal<int list>([ 3; 2 ], CodeMap.shareCap 10 [ [ 1..3 ]; [ 1..2 ] ] |> List.map List.length)
        withCode NoGit false (fun ws ->
            for i in 1 .. CodeMap.maxSearched + 50 do File.WriteAllText(at ws $"apps/web/src/n%05d{i}.fs", "x\n")
            let s = CodeMap.reuseCandidatesFor ws [] "charge a card" 8
            Assert.Contains(s.Items, fun c -> c.Path = "billing/src/Charge.fs")
            Assert.Contains("web", s.Note.Value))

module OtherPlaces =
    [<Fact>]
    let ``FR-015 a memory entry that cites a file of a repo is checked in that repo, or said not to be`` () =
        workspaceWith Ignores table "" true (fun ws ->
            let api = at ws "shop-api"
            let body = "See shop-api/src/a.txt, shop-api/src/new.fs and docs/notes.md."
            let check (marks: string) = MemoryDocs.checkRepoFiles ws marks body
            write (at api "src/new.fs") "let one = 1\n" // the session's own file, not known to git
            let marks = MemoryDocs.repoFileMarks ws body
            Assert.DoesNotContain("docs/notes.md", marks)
            let print = fingerprint api
            Assert.Equal<string list>([], check marks)
            Assert.Equal(print, fingerprint api)
            // a commit alone changes no file
            commitAll api "two"
            Assert.Equal<string list>([], check marks)
            write (at api "src/new.fs") "let one = 2\n"
            Assert.Equal<string list>([ "shop-api/src/new.fs" ], check marks)
            File.Delete(at api "src/a.txt")
            Assert.Equal<string list>([ "shop-api/src/a.txt"; "shop-api/src/new.fs" ], check marks)
            Assert.Equal<string list>([ "shop-api/src/a.txt not checked"; "shop-api/src/new.fs not checked" ], check "")
            write (at api "src/a.txt") "one\n"
            // a human's entry has the marks too, and keeps them when only its state is edited
            let memory (args: string list) =
                use o = new StringWriter()
                Assert.Equal(0, Memory.runMemory ws DateTime.UtcNow o TextWriter.Null args)
                string o
            let id = (memory [ "add"; "--type"; "fact"; "--body"; "The gateway is in shop-api/src/new.fs." ]).Trim().Split(' ') |> Array.last
            let entry () = Memory.loadAll ws |> fst |> List.find (fun e -> Memory.id e = id)
            let first = Memory.field "repo_files" (entry ())
            Assert.Matches("^[0-9a-f]{16}:shop-api/src/new.fs$", first)
            write (at api "src/new.fs") "let one = 3\n"
            memory [ "edit"; id; "--state"; "accepted"; "--topic"; "gateway" ] |> ignore
            Assert.Equal(first, Memory.field "repo_files" (entry ()))
            Assert.Contains(Memory.recallSources ws None None true None "gateway" None None false 5, fun h -> h.Check = [ "shop-api/src/new.fs" ])
            // an entry of a card's handoff has them as well
            commitAll api "clean"
            giveOut ws
            write (Runs.handoffPath (Runs.sessionDir ws session) "fan__impl__1")
                """{"task_id":"T001","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{},"memory":[{"type":"decision","scope":"project","body":"Totals are rounded in shop-api/src/a.txt."}]}"""
            match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "fan__impl__1"; Verdict = None } now with
            | Ok r -> accepted r
            | Error e -> failwith e.Message
            let own = Memory.recallSources ws None None true (Some [ "entry" ]) "totals rounded" None None false 5 |> List.exactlyOne
            Assert.Equal<string list>([], own.Check)
            Assert.Matches("^[0-9a-f]{16}:shop-api/src/a.txt$", own.Indexed.Value.Entry.Fields["repo_files"])
            write (at api "src/a.txt") "three\n"
            Assert.Equal<string list>([ "shop-api/src/a.txt" ], (Memory.recallSources ws None None true (Some [ "entry" ]) "totals rounded" None None false 5 |> List.exactlyOne).Check))

    [<Fact>]
    let ``FR-015 a commit in any repo makes the semantic index stale`` () =
        workspaceWith Ignores table "" true (fun ws ->
            write (Repos.manifestPath ws) ((manifestText table).TrimEnd('}') + """},"code_intel":{"semantic":{"provider":"codesearch"}}}""")
            let provider: Semantic.Provider = { Name = "codesearch"; Installed = true; Version = (fun () -> Some "1.0.0"); Run = (fun _ _ _ -> Some 0, "") }
            Semantic.withProvider provider (fun () ->
                let cfg = Semantic.readConfig ws
                let stale () = match Semantic.status ws cfg with Semantic.Built(_, _, s) -> s | other -> failwith $"{other}"
                let print = fingerprint (at ws "shop-api")
                Semantic.detect ws cfg provider |> ignore
                match Semantic.build ws cfg provider with Ok s -> Assert.Contains("shop-api " + headOf (at ws "shop-api"), s.Commit) | Error e -> failwith e
                Assert.False(stale ())
                Assert.Equal(print, fingerprint (at ws "shop-api"))
                write (at ws "apps/web/src/a.txt") "two\n"
                commitAll (at ws "apps/web") "two"
                Assert.True(stale ())))

    /// The scripts that take the folder they are started in as the project and write there. Not the Azure DevOps ones: they
    /// push `git -C <that folder>`, so in a listed repo they must go on stopping for want of a manifest.
    [<Fact>]
    let ``SC-001 a script started in a listed repo works for the workspace, not for the repo`` () =
        match Tools.resolveExecutable "pwsh" with
        | None -> Console.Error.WriteLine "SKIP: pwsh is not installed"
        | Some pwsh ->
            let rec up (d: string) = if File.Exists(at d "core/enforcement.yml") then d else up (Path.GetDirectoryName d)
            let home = up AppContext.BaseDirectory
            let scripts =
                [ "core/skills/sdlc-gates/scripts/sdlc-session.ps1"; "core/skills/graphql-contract/scripts/scaffold-graphql.ps1"
                  "core/skills/openapi-contract/scripts/scaffold-openapi.ps1"; "core/skills/grpc-contract/scripts/scaffold-grpc.ps1"
                  "core/skills/codesearch-install/scripts/install-codesearch.ps1"; "scripts/session-ui.ps1" ]
            let rule (f: string) =
                let t = (File.ReadAllText(at home f)).Replace("\r\n", "\n")
                let i = t.IndexOf "# The workspace whose manifest lists the repository we stand in"
                t.Substring(i, t.IndexOf("\n}\n", i) - i)
            Assert.Single(scripts |> List.map rule |> List.distinct) |> ignore
            workspaceWith Ignores table "" true (fun ws ->
                let list = String.Join(",", [ for f in scripts -> $"'{at home f}'" ])
                let text =
                    "Set-StrictMode -Version Latest; $ErrorActionPreference='Stop'; foreach ($f in @(" + list + ")) { "
                    + "$ast=[System.Management.Automation.Language.Parser]::ParseFile($f,[ref]$null,[ref]$null); "
                    + "$ast.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Find-RepoRoot','Find-ListingWorkspace'},$true) | ForEach-Object { . ([scriptblock]::Create($_.Extent.Text)) }; "
                    + "$a=@{}; if ((Get-Command Find-RepoRoot).Parameters.ContainsKey('Start')) { $a['Start']=(Get-Location).Path }; Write-Output (Find-RepoRoot @a) }"
                let roots (folder: string) = (Tools.runArgv pwsh [ "-NoProfile"; "-NonInteractive"; "-Command"; text ] folder 60000).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun l -> RunGuard.canonicalRoot (l.Trim())) |> Array.toList
                Assert.Equal<string list>([ for _ in scripts -> RunGuard.canonicalRoot ws ], roots (at ws "shop-api"))
                Assert.Equal<string list>([ for _ in scripts -> RunGuard.canonicalRoot ws ], roots (at ws "apps/web/src"))
                // a repo the table does not have is its own root, also when its name starts like that of a listed one
                write (at ws "shop-api-client/src/a.txt") "one\n"
                git (at ws "shop-api-client") [ "init"; "-q"; "-b"; "main" ] |> ignore
                Assert.Equal<string list>([ for _ in scripts -> RunGuard.canonicalRoot (at ws "shop-api-client") ], roots (at ws "shop-api-client"))
                // no table, one that is no list, and an entry without a path change nothing: the folder with the .git it is
                for bad in [ manifestText ""; """{"workspace":{"repos":{"id":"shop-api","path":"shop-api"}}}"""; """{"workspace":{"repos":[{"id":"shop-api","path":"shop-api"},{"id":"x"}]}}"""; "{" ] do
                    write (Repos.manifestPath ws) bad
                    Assert.Equal<string list>([ for _ in scripts -> RunGuard.canonicalRoot (at ws "shop-api") ], roots (at ws "shop-api")))
