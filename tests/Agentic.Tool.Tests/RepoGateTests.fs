module Agentic.Tool.Tests.RepoGateTests

// Spec 021 step 3: the dev and test gate scripts in a workspace with a repo table, and unchanged without one. The scripts
// run in a real pwsh; folder names hold a blank. A fake gitleaks writes where it runs and finds a file named `leak`.

open System
open System.Diagnostics
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests

let private checkout () : string =
    let rec up (d: DirectoryInfo) = if File.Exists(at d.FullName "scripts/lib/PipelineScripts.ps1") then d.FullName else up d.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

/// A workspace without git: two repos and the installed gate scripts, in a folder with a blank in its name.
let private withGates (f: string -> unit) =
    let top = Path.Combine(PathSafety.realPath (Path.GetTempPath()), "gate-" + Guid.NewGuid().ToString "N")
    let ws = at top "my shop"
    try
        for r in [ "shop api"; "apps/web" ] do makeRepo (at ws r)
        let copy (from: string) (into: string) = for f in Directory.GetFiles from do write (at ws (into + "/" + Path.GetFileName f)) (File.ReadAllText f)
        copy (at (checkout ()) "core/skills/sdlc-gates/scripts") ".agents/scripts/sdlc-gates"
        copy (at (checkout ()) "scripts/lib") ".agents/scripts/lib"
        write (at top "bin/gitleaks") "#!/bin/sh\npwd -P >> \"$(dirname \"$0\")/scanned\"\n[ ! -e leak ]\n"
        makeExecutable (at top "bin/gitleaks")
        f ws
    finally
        TestHelpers.deleteTree top

/// Exit code and output of a gate script started in `cwd`; without `fake` there is no gitleaks on PATH.
let private runFrom (fake: bool) (cwd: string) (ws: string) (script: string) (args: string list) : int * string =
    let psi = ProcessStartInfo((Tools.resolveExecutable "pwsh").Value)
    psi.WorkingDirectory <- cwd
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.Environment["PATH"] <- (if fake then at (Path.GetDirectoryName ws) "bin" + ":" else "") + "/usr/bin:/bin"
    psi.Environment["NO_COLOR"] <- "1"
    for a in [ "-NoProfile"; "-NonInteractive"; "-File"; at ws $".agents/scripts/sdlc-gates/{script}" ] @ args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, (err.Result + out).Replace("\r\n", "\n")

let private run (ws: string) (script: string) (args: string list) = runFrom true ws ws script args
let private dev = "run-dev-gate.ps1"
let private test = "run-test-gate.ps1"

let private setManifest (ws: string) (build: string) (test: string) (repos: string) =
    let command (name: string) (c: string) = if c = "" then "" else $"\"{name}\":{{\"command\":\"{c}\"}},"
    write (at ws "pipeline.manifest.json") ("{" + command "build" build + command "test" test + "\"project\":{}" + (if repos = "" then "" else ",\"workspace\":{\"repos\":" + repos + "}") + "}")

let private scanned (ws: string) : string list =
    let log = at (Path.GetDirectoryName ws) "bin/scanned"
    let seen = if File.Exists log then File.ReadAllLines log |> Array.toList else []
    if File.Exists log then File.Delete log
    [ for s in seen -> Path.GetRelativePath(ws, s) ]

/// The lines after `=== ... by repo ===`.
let private summary (text: string) : string list =
    let lines = text.TrimEnd().Split '\n' |> Array.toList
    lines |> List.skipWhile (fun l -> not (l.EndsWith "by repo ===")) |> List.tail

/// `pwd` in quotes and a second native command: the folder, and that quotes and blanks of a command survive.
let private table =
    """[{"id":"api","path":"shop api","build":"sh -c 'echo \"api in $PWD\" > built'","test":"sh -c 'echo \"api  test\"; exit 3'"},{"id":"web","path":"apps\\web","build":"sh -c 'pwd -P > built'"}]"""

[<PwshFact>]
let ``every listed repo and then the workspace run, each named, and one failure fails the gate after all ran`` () =
    withGates (fun ws ->
        setManifest ws "sh -c 'pwd -P > built'" "sh -c 'echo workspace tests'" table
        let code, out = run ws dev []
        Assert.Equal<string list>(
            [ "OK   api: build"; "OK   web: build"; "OK   workspace: build"; "OK   api: secret scan"; "OK   web: secret scan"; "PASS: Dev gate OK" ],
            summary out)
        Assert.Equal(0, code)
        let built (r: string) = (File.ReadAllText(at ws (r + "/built"))).Trim()
        Assert.Equal(("api in " + at ws "shop api", at ws "apps/web", ws), (built "shop api", built "apps/web", built "."))
        // the root has no git, so it is not scanned
        Assert.Equal<string list>([ "shop api"; "apps/web" ], scanned ws)
        let code, out = run ws test []
        Assert.Equal<string list>([ "FAIL api: test (exit code 3)"; "NONE web: no test command of its own"; "OK   workspace: test"; "FAIL: Test gate" ], summary out)
        Assert.Contains("api  test\n", out)
        Assert.Contains("workspace tests\n", out)
        Assert.Equal(1, code)
        // a root with git is scanned too; a leak in one repo fails the gate
        makeRepo ws
        write (at ws "apps/web/leak") ""
        let code, out = run ws dev []
        Assert.Equal(1, code)
        Assert.Equal<string list>([ "shop api"; "apps/web"; "." ], scanned ws)
        Assert.Contains("FAIL web: secret scan (potential secrets, or the repository could not be scanned)", summary out)
        Assert.Contains("OK   workspace: secret scan", summary out))

[<PwshFact>]
let ``Repo runs one repo by the rule of the brief, also when started inside a repo, and an unknown id names the listed ones`` () =
    withGates (fun ws ->
        setManifest ws "sh -c 'pwd -P > built'" "sh -c 'pwd -P > tested'" table
        write (at ws "shop api/leak") ""
        let code, out = run ws dev [ "-Repo"; "web" ]
        Assert.Equal<string list>([ "OK   web: build"; "OK   web: secret scan"; "PASS: Dev gate OK" ], summary out)
        Assert.Equal(0, code)
        Assert.False(File.Exists(at ws "shop api/built"))
        Assert.False(File.Exists(at ws "built"))
        Assert.Equal<string list>([ "apps/web" ], scanned ws)
        // web sets no test command: the one of the workspace, in the workspace folder; the script is started in the repo
        let code, out = runFrom true (at ws "apps/web") ws test [ "-Repo"; "web" ]
        Assert.Equal<string list>([ "OK   web: test, with the workspace's command, which may not cover this repo"; "PASS: Test gate OK" ], summary out)
        Assert.Equal((0, ws), (code, (File.ReadAllText(at ws "tested")).Trim()))
        Assert.Equal(1, fst (run ws test [ "-Repo"; "api" ]))
        for script in [ dev; test ] do
            let code, out = run ws script [ "-Repo"; "shop" ]
            Assert.Equal((1, "FAIL: no repo 'shop' in the repo table; listed: api, web"), (code, out.Trim()))
        setManifest ws "" "sh -c 'exit 0'" ""
        let code, out = run ws test [ "-Repo"; "web" ]
        Assert.Equal((1, "FAIL: no repo 'web' in the repo table; listed: none, workspace.repos in pipeline.manifest.json is empty"), (code, out.Trim())))

[<PwshFact>]
let ``a command that exits, throws or changes the folder ends only its own repo`` () =
    withGates (fun ws ->
        setManifest ws "" "sh -c 'pwd -P > tested'"
            """[{"id":"api","path":"shop api","test":"cd src; exit 0"},{"id":"web","path":"apps/web","test":"no-such-program-here"},{"id":"gone","path":"gone","test":"echo x"},{"id":"out","path":"../x","test":"echo x"}]"""
        let code, out = run ws test []
        Assert.Equal<string list>(
            [ "OK   api: test"; "FAIL web: test (exit code 1)"; "FAIL gone: path 'gone' is not a git repository (reins repos list)"
              "FAIL out: path '../x' is not a folder inside the workspace (reins repos list)"; "OK   workspace: test"; "FAIL: Test gate" ],
            summary out)
        Assert.Equal((1, ws), (code, (File.ReadAllText(at ws "tested")).Trim())))

[<PwshFact>]
let ``with a table and no command anywhere the dev gate warns and the test gate fails, and without gitleaks staged changes are looked at`` () =
    withGates (fun ws ->
        setManifest ws "" "" """[{"id":"api","path":"shop api"},{"id":"web","path":"apps/web"}]"""
        let code, out = runFrom false ws ws dev []
        Assert.Contains("WARN: no build command in the repo table or in build.command of the manifest - skipping build step", out)
        Assert.Equal(0, code)
        let code, out = run ws test []
        Assert.Contains("FAIL no test command: neither a listed repo nor test.command in the manifest sets one", summary out)
        Assert.Equal(1, code)
        write (at ws "apps/web/key.txt") ("AKIA" + String.replicate 16 "A" + "\n")
        git (at ws "apps/web") [ "add"; "key.txt" ] |> ignore
        let code, out = runFrom false ws ws dev []
        Assert.Contains("OK   api: secret scan", summary out)
        Assert.Contains("FAIL web: secret scan (potential secrets, or the repository could not be scanned)", summary out)
        Assert.Equal(1, code))

/// The test, format and lint scripts of the packs as they are installed, and programs in their place that write where they
/// run and with what.
let private withPackScripts (f: string -> unit) =
    withGates (fun ws ->
        let top = Path.GetDirectoryName ws
        let skill (name: string) = $".agents/skills/{name}/scripts/{name}.ps1"
        for pack, name in [ "dotnet-minimal", "dotnet-unit-tests"; "dotnet-minimal", "dotnet-format"; "dotnet-minimal", "dotnet-dotgraph"; "ios-native", "swift-lint"; "ios-native", "swift-test"; "ios-native", "xcode-build"; "ios-native", "xc-archive" ] do
            write (at ws (skill name)) (File.ReadAllText(at (checkout ()) $"packs/{pack}/skills/{name}/scripts/{name}.ps1"))
        write (at ws ".agents/skills/lib/XcodeCommon.ps1") (File.ReadAllText(at (checkout ()) "packs/ios-native/skills/lib/XcodeCommon.ps1"))
        write (at ws ".agents/skills/dotnet-unit-tests/scripts/coverage.runsettings.xml") "<x/>"
        write (at ws ".agents/packs/registry.json") (File.ReadAllText(at (checkout ()) "core/packs/registry.json"))
        let note = "echo \"$(basename \"$0\") in ${PWD#" + "$(cd \"$(dirname \"$0\")/..\"; pwd -P)" + "/my shop} $*\" >> \"$(dirname \"$0\")/ran\"\n"
        // writes the two result files the test script reads afterwards
        write (at top "bin/dotnet")
            ("#!/bin/sh\n" + note + "for a in \"$@\"; do case \"$a\" in trx*) f=\"${a#*LogFileName=}\"; : > \"$f\"; echo '<coverage line-rate=\"1\" branch-rate=\"1\"/>' > \"$(dirname \"$f\")/coverage/coverage.cobertura.xml\";; esac; done\n")
        for tool in [ "swiftlint"; "swift"; "xcodebuild" ] do write (at top $"bin/{tool}") ("#!/bin/sh\n" + note)
        for tool in [ "dotnet"; "swiftlint"; "swift"; "xcodebuild" ] do makeExecutable (at top $"bin/{tool}")
        // the first solution of the workspace is not the one of the repo that is tested
        makeRepo (at ws "apps/admin")
        write (at ws "apps/admin/admin.slnx") "<Solution/>"
        write (at ws "shop api/api.slnx") "<Solution/>"
        f ws)

/// The calls of the programs since the last read.
let private ran (ws: string) : string list =
    let log = at (Path.GetDirectoryName ws) "bin/ran"
    let seen = if File.Exists log then File.ReadAllLines log |> Array.toList else []
    if File.Exists log then File.Delete log
    seen

/// A pack script started in `cwd`, with or without the variable.
let private script (ws: string) (cwd: string) (folder: string) (name: string) (args: string list) : int * string =
    let psi = ProcessStartInfo((Tools.resolveExecutable "pwsh").Value)
    psi.WorkingDirectory <- at ws cwd
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.Environment["PATH"] <- at (Path.GetDirectoryName ws) "bin" + ":/usr/bin:/bin"
    psi.Environment["NO_COLOR"] <- "1"
    psi.Environment["REINS_REPO_FOLDER"] <- folder
    for a in [ "-NoProfile"; "-NonInteractive"; "-File"; at ws $".agents/skills/{name}/scripts/{name}.ps1" ] @ args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, err.Result + out

let private three =
    """[{"id":"admin","path":"apps/admin"},{"id":"api","path":"shop api","format":"echo own-format"},{"id":"web","path":"apps/web","packs":["node-typescript"]}]"""

[<PwshFact>]
let ``a pack script does not guess the repo in a workspace with a table, and works only in the folder it is given`` () =
    withPackScripts (fun ws ->
        setManifest ws "" "" three
        for name, args in [ "dotnet-unit-tests", []; "dotnet-format", []; "dotnet-dotgraph", [ "diff" ]; "swift-lint", [ "-Mode"; "format" ]; "swift-test", []; "xcode-build", []; "xc-archive", [] ] do
            for cwd in [ "."; "shop api" ] do
                let code, out = script ws cwd "" name args
                Assert.Equal(1, code)
                Assert.Contains("FAIL: this workspace lists several repositories, and this script does not guess which one is meant. Name its folder: -Folder <path> (or set REINS_REPO_FOLDER). Listed: apps/admin, shop api, apps/web", out)
            // nothing ran on a project (swift is asked for its version only)
            Assert.DoesNotContain(ran ws, fun c -> not (c.Contains "--version"))
        // by parameter from the workspace, by a dot path from the repo, by the variable from anywhere
        for cwd, folder, args in [ ".", "", [ "-Folder"; "shop api" ]; "apps/web", "", [ "-Folder"; "shop api" ]; "shop api", "", [ "-Folder"; "." ]; "apps/web", at ws "shop api", [] ] do
            let code, out = script ws cwd folder "dotnet-unit-tests" args
            Assert.True((code = 0), out)
            let call = List.exactlyOne (ran ws)
            Assert.StartsWith("dotnet in /shop api test " + at ws "shop api/api.slnx", call)
            // the results go to the workspace, so the repo stays as it was
            Assert.Contains("--results-directory " + at ws "TestResults/shop api ", call)
            Assert.False(Directory.Exists(at ws "shop api/TestResults"))
        Assert.True(File.Exists(at ws "TestResults/shop api/azure-devops-results.json"))
        let code, out = script ws "." "" "dotnet-unit-tests" [ "-Folder"; "gone" ]
        Assert.Equal((1, true), (code, out.Contains("FAIL: the folder of the repo does not exist: " + at ws "gone")))
        Assert.Contains("no solution or test project found in " + at ws "apps/web", snd (script ws "." "" "dotnet-unit-tests" [ "-Folder"; "apps/web" ]))
        // format: the repo's own command first, else the solution of that repo
        Assert.Contains("own-format", snd (script ws "." "" "dotnet-format" [ "-Folder"; "shop api" ]))
        Assert.Empty(ran ws)
        Assert.Equal(0, fst (script ws "." "" "dotnet-format" [ "-Folder"; "apps/admin" ]))
        Assert.Equal<string list>([ "dotnet in /apps/admin format " + at ws "apps/admin/admin.slnx" ], ran ws)
        write (at ws "a.csproj") "<Project/>"
        write (at ws "apps/web/web.csproj") "<Project/>"
        Assert.Equal(0, fst (script ws "." "" "dotnet-format" [ "-Folder"; "apps/web" ]))
        Assert.Equal<string list>([ "dotnet in /apps/web format " + at ws "apps/web/web.csproj" ], ran ws)
        Assert.Equal(0, fst (script ws "." "" "swift-lint" [ "-Folder"; "apps/web" ]))
        Assert.Contains("swiftlint in /apps/web lint --strict", ran ws)
        write (at ws "apps/web/web.xcodeproj/x") ""
        write (at ws "apps/admin/admin.xcodeproj/x") ""
        script ws "." "" "xcode-build" [ "-Folder"; "apps/web"; "-Scheme"; "web" ] |> ignore
        Assert.StartsWith("xcodebuild in /apps/web -project " + at ws "apps/web/web.xcodeproj", List.exactlyOne (ran ws)))

[<PwshFact>]
let ``without a table a pack script does what it did`` () =
    withPackScripts (fun ws ->
        for repos in [ ""; "[]" ] do
            setManifest ws "" "" repos
            Assert.Equal(0, fst (script ws "shop api" "" "dotnet-unit-tests" []))
            let call = List.exactlyOne (ran ws)
            Assert.StartsWith("dotnet in  test ", call)
            Assert.Contains("--results-directory " + at ws "TestResults ", call)
            Assert.Equal(0, fst (script ws "." "" "swift-lint" []))
            Assert.Contains("swiftlint in  lint --strict", ran ws))

[<PwshFact>]
let ``the gate gives the workspace's pack script the repo, and runs it for each repo without a command instead of once`` () =
    withPackScripts (fun ws ->
        let tests = "pwsh -NoProfile .agents/skills/dotnet-unit-tests/scripts/dotnet-unit-tests.ps1"
        setManifest ws "" tests three
        let code, out = run ws test []
        Assert.Equal<string list>([ "OK   admin: test, with the workspace's command"; "OK   api: test, with the workspace's command"; "NONE web: no test command of its own"; "PASS: Test gate OK" ], summary out)
        Assert.Equal(0, code)
        Assert.Equal<string list>([ "dotnet in /apps/admin test"; "dotnet in /shop api test" ], [ for c in ran ws -> c.Substring(0, c.IndexOf " test" + 5) ])
        // one repo; of another stack the script finds nothing, and the line says whose command it was
        let code, out = run ws test [ "-Repo"; "api" ]
        Assert.Equal((0, "OK   api: test, with the workspace's command"), (code, List.head (summary out)))
        Assert.StartsWith("dotnet in /shop api test", List.exactlyOne (ran ws))
        let code, out = run ws test [ "-Repo"; "web" ]
        Assert.Equal((1, "FAIL web: test, with the workspace's command, which may not cover this repo (exit code 1)"), (code, List.head (summary out)))
        // every repo has its own: the script has nothing left to do; a repo's own command knows its folder too
        setManifest ws "" tests """[{"id":"api","path":"shop api","test":"pwsh -NoProfile ../.agents/skills/dotnet-unit-tests/scripts/dotnet-unit-tests.ps1"}]"""
        let code, out = run ws test []
        Assert.Equal<string list>([ "OK   api: test"; "NONE workspace: test.command works on one repo at a time, and no listed repo needs it"; "PASS: Test gate OK" ], summary out)
        Assert.StartsWith("dotnet in /shop api test", List.exactlyOne (ran ws))
        // any other command of the workspace still runs once in its folder, and no repo is named to it
        setManifest ws "" "sh -c 'echo repo=[$REINS_REPO_FOLDER]'" """[{"id":"api","path":"shop api","test":"sh -c 'echo repo=[$REINS_REPO_FOLDER]'"}]"""
        let _, out = run ws test []
        Assert.Contains("repo=[" + at ws "shop api" + "]\n", out)
        Assert.Contains("repo=[]\n", out))

/// The output of the scripts as they were before the repo table (checked against them).
[<PwshFact>]
let ``without a table the gates do and say what they did`` () =
    withGates (fun ws ->
        let same (repos: string) =
            setManifest ws "sh -c 'echo built'" "sh -c 'echo tested'" repos
            Assert.Equal((0, "=== Dev Gate ===\n+ sh -c 'echo built'\nbuilt\n=== Secret scan ===\ngitleaks: clean\nPASS: Dev gate OK\n"), run ws dev [])
            Assert.Equal<string list>([ "." ], scanned ws)
            Assert.Equal((0, "=== Test Gate ===\n+ sh -c 'echo tested'\ntested\nPASS: Test gate OK\n"), run ws test [])
        same ""
        same "[]"
        setManifest ws "sh -c 'exit 4'" "sh -c 'exit 4'" ""
        Assert.Equal((1, "=== Dev Gate ===\n+ sh -c 'exit 4'\nFAIL: build failed\n"), run ws dev [])
        Assert.Equal((1, "=== Test Gate ===\n+ sh -c 'exit 4'\nFAIL: tests failed\n"), run ws test [])
        write (at ws "pipeline.manifest.json") """{"build":{"command":""},"test":{"command":""}}"""
        Assert.Equal((0, "WARNING: WARN: no build.command in manifest — skipping build step\n"), (let code, out = run ws dev [] in code, (out.Split("=== Dev Gate ===\n")[1]).Split("=== Secret scan")[0]))
        Assert.Equal((1, "FAIL: no test.command in manifest\n"), run ws test []))
