module Agentic.Tool.Tests.SetupDoctorTests

// Spec 008 FR-001, FR-002, FR-004, FR-006, FR-008: prereq, packs, doctor and the written summary of a failed run.
// Synthetic fixtures: a catalog with its own tools.yml and one pack, and temp projects.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private now = DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc)

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private toolsYml (extra: string) =
    "version: 1\nsupported_platforms: [windows-x64, linux-x64, macos-arm64]\ntools:\n"
    + "  - id: ok-tool\n    kind: script-runtime\n    need: { default: required }\n    platforms: [windows-x64, linux-x64, macos-arm64]\n    probe: { builtin: always_ok }\n"
    + extra

let private ghost =
    "  - id: ghost-tool\n    kind: spec-kit-cli\n    need: { default: required }\n    platforms: [windows-x64, linux-x64, macos-arm64]\n"
    + "    version: { argv: [reins-no-such-tool-xyz, --version], regex: '(\\d+\\.\\d+\\.\\d+)' }\n"
    + "    probe: { argv: [reins-no-such-tool-xyz, --version], expect_exit: 0 }\n"
    + "    fix:\n      windows-x64: \"install ghost for windows\"\n      linux-x64: \"install ghost for linux\"\n      macos-arm64: \"install ghost for macos\"\n"

type private Fx = { Root: string; Catalog: string; Project: string }

let private withFx (tools: string) (f: Fx -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-doctor-" + Guid.NewGuid().ToString("N"))
    try
        let catalog = Path.Combine(root, "catalog")
        write (Path.Combine(catalog, "VERSION")) "0.2.0\n"
        write (Path.Combine(catalog, "core", "skills.yml")) "version: 1\nskills: []\n"
        write (Path.Combine(catalog, "core", "tools.yml")) tools
        write (Path.Combine(catalog, "packs", "dotnet-fx", "pack.json"))
            """{"name":"dotnet-fx","description":"A .NET pack","signals":["*.csproj","Minimal API"],"optional_features":{"native-aot":{"signals":["PublishAot"]},"unused":{"signals":["Nothing here"]}}}"""
        write (Path.Combine(catalog, "packs", "other-fx", "pack.json")) """{"name":"other-fx","description":"No match","signals":["pubspec.yaml"]}"""
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () -> f { Root = root; Catalog = catalog; Project = project })
    finally
        deleteTree root

/// Installed, adapted and at the catalog version.
let private healthy (fx: Fx) =
    write (Path.Combine(fx.Project, "pipeline.manifest.json")) """{"catalog_version":"0.2.0","status":"ready","hosts":["claude"]}"""
    write (Path.Combine(fx.Project, ".agents", "pipeline.recommendation.json")) """{"packs":[{"name":"dotnet-fx","features":[]}]}"""

let private snapshot (dir: string) : (string * string) list =
    Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
    |> Array.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'), Placement.sha256Hex (File.ReadAllBytes f))
    |> Array.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    |> Array.toList

let private doctorCli (fx: Fx) (verb: string) (args: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = SetupDoctor.runCli fx.Catalog fx.Project o e verb ([ "--target"; fx.Project ] @ args)
    code, o.ToString().Replace("\r\n", "\n"), e.ToString().Replace("\r\n", "\n")

let private setupCli (fx: Fx) (argv: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = Setup.runCli fx.Catalog fx.Project now o e argv
    code, o.ToString().Replace("\r\n", "\n"), e.ToString().Replace("\r\n", "\n")

let private currentFix =
    match Tools.currentOs () with
    | "windows-x64" -> "install ghost for windows"
    | "linux-x64" -> "install ghost for linux"
    | _ -> "install ghost for macos"

// ---------------------------------------------------------------------------
// A fresh project
// ---------------------------------------------------------------------------

[<Fact>]
let ``fresh project: prereq names the missing tool with the install line of this OS, and writes nothing`` () =
    withFx (toolsYml ghost) (fun fx ->
        let before = snapshot fx.Root
        let code, o, _ = doctorCli fx "prereq" []
        Assert.Equal(1, code)
        Assert.Contains("NEEDS ATTENTION prereq: required tool 'ghost-tool' is not_installed", o)
        Assert.Contains("command: " + currentFix, o)
        Assert.DoesNotContain("ok-tool", o)
        Assert.Equal<(string * string) list>(before, snapshot fx.Root))

[<Fact>]
let ``fresh project: doctor says install is needed with the install command, in JSON too`` () =
    withFx (toolsYml "") (fun fx ->
        let code, o, _ = doctorCli fx "doctor" [ "--json" ]
        Assert.Equal(1, code)
        let j = JsonNode.Parse(o).AsObject()
        let items = j["items"].AsArray() |> Seq.map (fun n -> n.AsObject()) |> Seq.toList
        let inst = items |> List.find (fun i -> i["step"].GetValue<string>() = "install")
        Assert.Equal("attention", inst["state"].GetValue<string>())
        Assert.Equal("reins install --host claude,copilot", inst["command"].GetValue<string>()))

// ---------------------------------------------------------------------------
// Packs
// ---------------------------------------------------------------------------

[<Fact>]
let ``packs: evidence from files and PROJECT.md, only matching packs and features, no recommendation written`` () =
    withFx (toolsYml "") (fun fx ->
        write (Path.Combine(fx.Project, "src", "App", "App.csproj")) "<Project />"
        write (Path.Combine(fx.Project, "node_modules", "x", "Skip.csproj")) "<Project />"
        write (Path.Combine(fx.Project, "PROJECT.md")) "# Brief\nA Minimal API service with PublishAot.\n"
        let before = snapshot fx.Project
        let code, o, _ = doctorCli fx "packs" []
        Assert.Equal(0, code)
        Assert.Contains("pack dotnet-fx: A .NET pack", o)
        Assert.Contains("evidence: src/App/App.csproj (signal *.csproj)", o)
        Assert.Contains("evidence: PROJECT.md mentions \"Minimal API\"", o)
        Assert.Contains("feature native-aot:", o)
        Assert.DoesNotContain("node_modules", o)
        Assert.DoesNotContain("feature unused", o)
        Assert.DoesNotContain("other-fx", o)
        Assert.Contains("/pipeline-adapt", o)
        Assert.Equal<(string * string) list>(before, snapshot fx.Project))

[<Fact>]
let ``packs: nothing matches, the human is asked`` () =
    withFx (toolsYml "") (fun fx ->
        let _, o, _ = doctorCli fx "packs" []
        Assert.Contains("no pack matches", o))

[<Fact>]
let ``doctor: an installed project that was not adapted points to /pipeline-adapt`` () =
    withFx (toolsYml "") (fun fx ->
        write (Path.Combine(fx.Project, "pipeline.manifest.json")) """{"catalog_version":"0.2.0","status":"needs_adapt"}"""
        Directory.CreateDirectory(Path.Combine(fx.Project, ".agents")) |> ignore
        let items = SetupDoctor.doctor fx.Catalog fx.Project None
        let p = items |> List.find (fun i -> i.Step = "packs")
        Assert.Equal("attention", p.State)
        Assert.Equal("/pipeline-adapt mode=init", p.Command))

// ---------------------------------------------------------------------------
// A healthy project
// ---------------------------------------------------------------------------

[<Fact>]
let ``healthy project: doctor reports nothing to do and changes nothing`` () =
    withFx (toolsYml "") (fun fx ->
        healthy fx
        let before = snapshot fx.Root
        let code, o, _ = doctorCli fx "doctor" []
        Assert.Equal(0, code)
        Assert.Contains("every checked step is in order; nothing to do", o)
        Assert.DoesNotContain("NEEDS ATTENTION", o)
        Assert.Equal<(string * string) list>(before, snapshot fx.Root))

// ---------------------------------------------------------------------------
// A stale index and a missing tool
// ---------------------------------------------------------------------------

let private mem (fx: Fx) (args: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = Memory.runMemory fx.Project now o e args
    Assert.True((code = 0), e.ToString())

[<Fact>]
let ``stale memory index and a missing tool: both listed with their command, the rest stays quiet`` () =
    withFx (toolsYml ghost) (fun fx ->
        healthy fx
        mem fx [ "add"; "--type"; "fact"; "--body"; "First entry." ]
        mem fx [ "reindex" ]
        // fresh right after the reindex
        Assert.DoesNotContain(SetupDoctor.doctor fx.Catalog fx.Project None, fun i -> i.Step = "memory-reindex" && i.State = "attention")
        mem fx [ "add"; "--type"; "fact"; "--body"; "Second entry." ]
        let code, o, _ = doctorCli fx "doctor" []
        Assert.Equal(1, code)
        Assert.Contains("NEEDS ATTENTION memory-reindex: memory index is stale (2 entries)", o)
        Assert.Contains("command: reins memory reindex", o)
        Assert.Contains("NEEDS ATTENTION tools: required tool 'ghost-tool' is not_installed", o)
        Assert.Contains("command: " + currentFix, o)
        // what is in order is not listed
        Assert.DoesNotContain("install:", o)
        Assert.DoesNotContain("packs:", o))

// ---------------------------------------------------------------------------
// A rerun after a failure (FR-008)
// ---------------------------------------------------------------------------

[<Fact>]
let ``a failed run is written with what was done, what failed and the retry command; a rerun continues from there`` () =
    withFx (toolsYml "") (fun fx ->
        healthy fx
        // run 1: detect and install ok, chat-import fails
        let c1, o1, _ =
            setupCli fx [ "summary"; "--write"; "--step"; "detect=ok"; "--step"; "install=ok"; "--step"; "chat-import=fail:reins memory import --dry-run" ]
        Assert.Equal(1, c1)
        Assert.Contains("written: .agents/setup-summary.md", o1)
        let md = File.ReadAllText(Setup.summaryPath fx.Project).Replace("\r\n", "\n")
        Assert.Contains("- detect: ok", md)
        Assert.Contains("- chat-import: fail; next: reins memory import --dry-run", md)
        // the doctor lists the earlier failure with its command
        let _, d, _ = doctorCli fx "doctor" []
        Assert.Contains("NEEDS ATTENTION chat-import: failed in the last setup run", d)
        Assert.Contains("command: reins memory import --dry-run", d)
        // run 2 reports only the retried step: what was ok stays ok (earlier run), the failure is replaced
        let c2, o2, _ = setupCli fx [ "summary"; "--write"; "--step"; "chat-import=ok" ]
        Assert.Equal(0, c2)
        Assert.Contains("- detect: ok (earlier run)", o2)
        Assert.Contains("- chat-import: ok", o2)
        Assert.Contains("result: no failed step", o2)
        let _, d2, _ = doctorCli fx "doctor" []
        Assert.DoesNotContain("chat-import", d2))

[<Fact>]
let ``summary without --write writes nothing and a fail without its next command is still refused`` () =
    withFx (toolsYml "") (fun fx ->
        let before = snapshot fx.Root
        let c, _, _ = setupCli fx [ "summary"; "--step"; "detect=ok" ]
        Assert.Equal(0, c)
        let c2, _, _ = setupCli fx [ "summary"; "--write"; "--step"; "tools=fail" ]
        Assert.Equal(2, c2)
        Assert.Equal<(string * string) list>(before, snapshot fx.Root))

[<Fact>]
let ``packs: the fallback pack's bare wildcard is no evidence`` () =
    withFx (toolsYml "") (fun fx ->
        write (Path.Combine(fx.Catalog, "packs", "generic-fx", "pack.json")) """{"name":"generic-fx","description":"Fallback","signals":["*"]}"""
        write (Path.Combine(fx.Project, "a.txt")) "x"
        let found = SetupDoctor.packEvidence fx.Catalog fx.Project
        Assert.DoesNotContain(found, fun p -> p.Pack = "generic-fx"))

[<Fact>]
let ``doctor: a fresh install that is not adapted gets one command (adapt), not a second update`` () =
    withFx (toolsYml "") (fun fx ->
        write (Path.Combine(fx.Project, "pipeline.manifest.json")) """{"status":"needs_adapt","hosts":["claude"]}"""
        Directory.CreateDirectory(Path.Combine(fx.Project, ".agents")) |> ignore
        let items = SetupDoctor.doctor fx.Catalog fx.Project None
        Assert.DoesNotContain(items, fun i -> i.Step = "install")
        Assert.Contains(items, fun i -> i.Step = "packs" && i.State = "attention"))
