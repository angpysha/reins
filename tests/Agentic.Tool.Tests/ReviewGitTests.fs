module Agentic.Tool.Tests.ReviewGitTests

// Spec 022: what a round says of the work does not depend on who started `reins`, and names what git does not show.
// Real temporary repositories.

open System
open System.Diagnostics
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let private contains (part: string) (text: string) = Assert.True(text.Contains(part, StringComparison.Ordinal), $"not there: {part}\n{text}")
let private package (ws: string) (round: int) = File.ReadAllText(ReviewStore.packagePath ws session round)
let private notes (ws: string) : string = match AnswerView.review ws session None with Ok o -> (match o["notes"] with null -> "" | n -> n.ToJsonString()) | Error(_, e) -> failwith e

/// `f` for a workspace with one repo in its table, and for one without a table whose work is committed on a branch: the workspace,
/// the repository, and what stands before its paths.
let private withAndWithoutTable (prepare: string -> unit) (f: string -> string -> string -> unit) =
    for repos in [ """[{"id":"shop-api","path":"shop-api"}]"""; "" ] do
        workspaceWith Ignores repos "" true (fun ws ->
            let repo = if repos = "" then ws else at ws "shop-api"
            prepare repo
            commitAll repo "base"
            if repos = "" then git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore else (dispatch ws; CommittedOtherwiseTests.closeRuns ws)
            f ws repo (if repos = "" then "" else "shop-api/"))

[<ShellFact>]
let ``every file of the change is counted and named, also one git shows no line of`` () =
    withAndWithoutTable
        (fun repo ->
            write (at repo ".gitattributes") "*.key -diff\n"
            write (at repo "src/run.sh") "echo\n"
            write (at repo "src/none.txt") "")
        (fun ws repo pre ->
            write (at repo "src/a.txt") "two\n"
            File.WriteAllBytes(at repo "src/logo.png", [| 0uy; 1uy; 2uy |])
            write (at repo "src/server.key") "k\n"
            write (at repo "src/empty.txt") ""
            write (at repo "src/a\"b.txt") "q\n"
            File.Delete(at repo "src/none.txt")
            makeExecutable (at repo "src/run.sh")
            commitAll repo "work"
            ok ws [ "open"; session ] |> ignore
            let text = package ws 1
            // with a table the workspace itself has one more
            contains (if pre = "" then "(7 file(s) changed)" else "(8 file(s) changed)") text
            contains $"- {pre}src/a.txt\n" text
            for name in [ "logo.png"; "server.key"; "empty.txt"; "none.txt"; "run.sh" ] do contains $"- {pre}src/{name} - no line of it is in the diff" text
            contains $"{pre}src/a\"b.txt" text
            // the summary for the human sees the key, too
            let round = match ReviewStore.latestRound ws session with Ok r -> r | Error e -> failwith e
            match ReviewRequest.summary ws session "full" round with
            | Error e -> failwith e
            | Ok s ->
                contains "7 file(s)" s
                contains $"[tool] marked {pre}src/server.key: access: " s)

[<Fact>]
let ``no git call takes from the surroundings what changes its answer`` () =
    let psi = ProcessStartInfo("git")
    let given = [ "GIT_DIR"; "GIT_DIFF_OPTS"; "GIT_ATTR_SOURCE"; "GIT_EXTERNAL_DIFF"; "GIT_CONFIG_PARAMETERS"; "GIT_REDIRECT_STDOUT"; "GIT_CONFIG_COUNT"; "GIT_CONFIG_KEY_0"; "GIT_CONFIG_VALUE_0"; "GIT_CONFIG_KEY_7" ]
    for v in given do psi.Environment[v] <- "x"
    psi.Environment["GIT_AUTHOR_NAME"] <- "T"
    GitEnv.cleanGit psi
    Assert.Empty(given |> List.filter psi.Environment.ContainsKey)
    Assert.Equal("T", psi.Environment["GIT_AUTHOR_NAME"])

[<Fact>]
let ``of the settings a caller gives only those stay that cannot hide a line, and the others a person can need are named`` () =
    let given = [ "Core.AutoCRLF", "true"; "core.eol", "crlf"; "core.fileMode", "false"; "core.excludesfile", "/x"; "diff.context", "0"; "core.fsmonitor", "x" ]
    Assert.Equal<(string * string) list>(List.take 2 given, GitEnv.keptOf given)
    contains "since it can hide a change: core.fileMode, core.excludesfile. If that is why, the human sets it in a config file of git" (GitEnv.leftOutOf given)
    Assert.Equal("", GitEnv.leftOutOf (List.take 2 given))

/// `f` while the process has these variables. Only such as do no harm to the tests that run at the same time.
let private surroundedBy (variables: (string * string) list) (f: unit -> unit) =
    let before = [ for n, _ in variables -> n, Environment.GetEnvironmentVariable n ]
    try
        for n, v in variables do Environment.SetEnvironmentVariable(n, v)
        f ()
    finally for n, v in before do Environment.SetEnvironmentVariable(n, v)

[<Fact>]
let ``a round shows the same whatever variables of git the caller has`` () =
    let lines (changed: string) = String.Join("\n", [ for n in 1..9 -> if n = 5 then changed else string n ]) + "\n"
    withAndWithoutTable
        (fun repo -> write (at repo "src/n.txt") (lines "5"))
        (fun ws repo _ ->
            write (at repo "src/n.txt") (lines "five")
            commitAll repo "work"
            let settings = [ "diff.context", "0"; "safe.directory", "/somewhere"; "diff.noprefix", "true" ]
            surroundedBy ([ "GIT_DIFF_OPTS", "--unified=0" ] @ GitEnv.gitConfigVariables settings) (fun () ->
                // what a container needs stays, and nothing else
                Assert.Equal<(string * string) list>([ "safe.directory", "/somewhere" ], GitEnv.keptGitConfig ())
                let asked = [ "config"; "--get-regexp"; "^(diff\\.context|safe\\.directory)$" ]
                Assert.Equal(Ok "safe.directory /somewhere", Repos.runGit repo asked 30_000 |> Result.map (fun s -> s.Trim()))
                Assert.Equal(Ok "safe.directory /somewhere", ReviewRequest.git repo asked |> Result.map (fun s -> s.Trim()))
                ok ws [ "open"; session ] |> ignore)
            contains "@@ -2,7 +2,7 @@" (File.ReadAllText(ReviewStore.diffPath ws session 1)))

[<Fact>]
let ``the refusal names a setting of the caller that is not used`` () =
    withAndWithoutTable (fun repo -> write (at repo "src/b.txt") "b\n") (fun ws repo pre ->
        if pre <> "" then
            write (at repo "src/a.txt") "EVIL\n"
            commitAll repo "evil"
            write (at repo "src/a.txt") "two\n"
            surroundedBy (GitEnv.gitConfigVariables [ "core.excludesFile", "/nowhere" ]) (fun () ->
                contains "Given to git with GIT_CONFIG_COUNT and not used here, since it can hide a change: core.excludesFile" (refused ws [ "open"; session ])))

[<Theory>]
[<InlineData("--skip-worktree")>]
[<InlineData("--assume-unchanged")>]
let ``the first round names files git was told not to look at that hold something else`` (flag: string) =
    withAndWithoutTable
        (fun repo -> for name in [ "local"; "same"; "missing"; "work" ] do write (at repo $"src/{name}.txt") $"{name}\n")
        (fun ws repo pre ->
            write (at repo "src/work.txt") "committed\n"
            commitAll repo "work"
            git repo [ "update-index"; flag; "src/local.txt"; "src/same.txt"; "src/missing.txt"; "src/work.txt" ] |> ignore
            write (at repo "src/local.txt") "other\n"
            write (at repo "src/work.txt") "other than committed\n"
            File.Delete(at repo "src/missing.txt")
            ok ws [ "open"; session ] |> ignore
            let line = $"that hold something else on disk than git has of them: {pre}src/local.txt, {pre}src/work.txt"
            for text in [ package ws 1; ok ws [ "parts"; session ]; notes ws ] do contains line text
            contains "+committed" (File.ReadAllText(ReviewStore.diffPath ws session 1))
            // a package without a table shows commits, so such a file of it is not what was shown
            if pre = "" then contains "src/work.txt is not what the package of round 1 showed" (refused ws (answer ws "review\nrest ok"))
            else
            // in the next round the same, and nothing that sounds as if it were not so
            ok ws (answer ws "review\nremark 1 fine\nrest ok") |> ignore
            ok ws [ "open"; session ] |> ignore
            for text in [ package ws 2; ok ws [ "parts"; session ]; notes ws ] do contains line text
            let work = match ReviewSince.read ws session (match ReviewStore.latestRound ws session with Ok r -> r | Error e -> failwith e) with Some v -> v.Files |> List.find (fun f -> f.Path = pre + "src/work.txt") | None -> failwith "not compared"
            Assert.Equal("same", work.State)
            Assert.StartsWith("both rounds show the same of it, and the disk holds something else; git was told not to look at it", work.Note))
