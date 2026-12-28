module Agentic.Tool.Tests.SpecKitTasksTests

// Spec 011: `/speckit.tasks` makes the task graph in `br` and renders `tasks.md`. The presets of the catalog, their
// installation and repair, the ids of the tasks step, the renderer and the readers of its output. The tests marked
// `SpecifyFact` run the real `specify`; the ones that need a failure at one call use a fake that keeps the same files.

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private checkout =
    lazy
        (let rec up (d: DirectoryInfo) =
            if isNull d then failwith "checkout root not found"
            elif File.Exists(Path.Combine(d.FullName, "speckit-tools", "packages.yml")) && Directory.Exists(Path.Combine(d.FullName, "tests")) then d.FullName
            else up d.Parent
         up (DirectoryInfo(AppContext.BaseDirectory)))

let private presetsDir () = Path.Combine(checkout.Value, "speckit-tools", "presets")
let private packagesFile () = SpecKitPackages.defaultPackagesFile checkout.Value
let private entries () = SpecKitPackages.loadPackageFile (packagesFile ())

let private at (root: string) (rel: string) = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))

let private write (root: string) (rel: string) (text: string) =
    let p = at root rel
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private read (root: string) (rel: string) = File.ReadAllText(at root rel).Replace("\r\n", "\n")

let rec private copyTree (src: string) (dst: string) =
    Directory.CreateDirectory dst |> ignore
    for f in Directory.GetFiles src do File.Copy(f, Path.Combine(dst, Path.GetFileName f), true)
    for d in Directory.GetDirectories src do copyTree d (Path.Combine(dst, Path.GetFileName d))

let private withDir (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "reins-tasks-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try f root finally deleteTree root

let private setTracker (root: string) (tracker: string) =
    write root "pipeline.manifest.json" ("""{"tracker":{"type":"TRACKER"}}""".Replace("TRACKER", tracker))

let private ofPreset (id: string) (results: SpecKitPackages.EntryResult list) = results |> List.find (fun r -> r.Id = id)

let private text (id: string) (command: string) =
    SpecKitPackages.presetCommands (Path.Combine(presetsDir (), id)) |> List.find (fun (c, _) -> c = command) |> snd

/// A program that a test puts on a path of its own; `body` is a POSIX shell script.
let private script (dir: string) (name: string) (body: string) =
    let p = Path.Combine(dir, name)
    Directory.CreateDirectory dir |> ignore
    File.WriteAllText(p, "#!/bin/sh\n" + body.Replace("\r\n", "\n"))
    File.SetUnixFileMode(p, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
    p

/// Skipped, and listed as skipped, where a program is missing.
type NeedsFactAttribute(program: string) as this =
    inherit FactAttribute()
    do if (Tools.resolveExecutable program).IsNone then this.Skip <- program + " is not installed"

type SpecifyFactAttribute() =
    inherit NeedsFactAttribute("specify")

type PwshFactAttribute() as this =
    inherit NeedsFactAttribute("pwsh")
    do if OperatingSystem.IsWindows() then this.Skip <- "the fake br is a shell script"

type UnixFactAttribute() as this =
    inherit FactAttribute()
    do if OperatingSystem.IsWindows() then this.Skip <- "the fake programs are shell scripts"

// ---------------------------------------------------------------------------
// The catalog
// ---------------------------------------------------------------------------

[<Fact>]
let ``every file in a preset's commands folder is declared where Spec Kit reads it`` () =
    let dirs = Directory.GetDirectories(presetsDir ())
    Assert.Equal(5, dirs.Length)
    for dir in dirs do
        let manifest = File.ReadAllText(Path.Combine(dir, "preset.yml"))
        // Spec Kit reads `provides.templates` only, and says nothing about another key.
        Assert.DoesNotMatch(@"(?m)^\s+commands:\s*$", manifest)
        let declared = SpecKitPackages.presetCommands dir |> List.map snd
        let files = Directory.GetFiles(Path.Combine(dir, "commands"))
        Assert.NotEmpty files
        for f in files do
            Assert.Contains(File.ReadAllText(f).Replace("\r\n", "\n").Trim(), declared)

[<Fact>]
let ``the script paths in the preset texts are those of an installed project`` () =
    let paths =
        [ for f in Directory.GetFiles(presetsDir (), "*.md", SearchOption.AllDirectories) do
              for m in Text.RegularExpressions.Regex.Matches(File.ReadAllText f, @"[\w./-]+\.ps1") do
                  if m.Value.Contains '/' then yield Path.GetRelativePath(presetsDir (), f), m.Value ]
    Assert.NotEmpty paths
    for (file, p) in paths do
        Assert.True(p.StartsWith(".agents/skills/", StringComparison.Ordinal), $"{file}: {p}")
        // `apply` copies core/skills/<name> to .agents/skills/<name>
        Assert.True(File.Exists(at checkout.Value (p.Replace(".agents/skills/", "core/skills/"))), $"{file}: {p}")

[<Fact>]
let ``the beads presets are for tracker beads only and are listed in the order of their text`` () =
    let beads = entries () |> List.filter (fun e -> e.AppliesIf = Some("tracker.type", "beads"))
    Assert.Equal<string list>([ "br-task-graph"; "render-tasks"; "grill-tasks"; "implement-br-task" ], beads |> List.map (fun e -> e.Id))
    let priority id = (beads |> List.find (fun e -> e.Id = id)).Priority.Value
    Assert.True(priority "br-task-graph" > priority "render-tasks" && priority "render-tasks" > priority "grill-tasks")
    // A user's preset has 10 by default and keeps precedence.
    Assert.All(beads, fun e -> Assert.True(e.Priority.Value > 10))

// ---------------------------------------------------------------------------
// Installation and repair with the real specify
// ---------------------------------------------------------------------------

let private specify (root: string) (args: string list) =
    let ok, message = SpecKitReady.specifyRunner root args
    Assert.True(ok, $"""specify {String.Join(" ", args)}: {message}""")

let private sync (root: string) = SpecKitPackages.syncPresets (SpecKitReady.specifyRunner root) checkout.Value root (entries ())

/// A project with Spec Kit for `hosts` and the catalog's presets, made once per host set and copied for each test.
let private made (hosts: string list) (withPresets: bool) =
    lazy
        (let root = Path.Combine(Path.GetTempPath(), "reins-speckit-template-" + Guid.NewGuid().ToString("N"))
         Directory.CreateDirectory root |> ignore
         try
             setTracker root "beads"
             specify root [ "init"; "--here"; "--force"; "--integration"; hosts.Head ]
             SpecKitReady.ensureIntegrationsWith (SpecKitReady.specifyRunner root) root hosts
             if withPresets then
                 for r in sync root do Assert.True((r.Status = SpecKitPackages.Ok), $"{r.Id}: {r.Message}")
             [ for f in Directory.GetFiles(root, "*", SearchOption.AllDirectories) -> Path.GetRelativePath(root, f), File.ReadAllBytes f ]
         finally
             deleteTree root)

let private claudeOnly = made [ "claude" ] true
let private copilotOnly = made [ "copilot" ] true
let private both = made [ "claude"; "copilot" ] true
let private bothPlain = made [ "claude"; "copilot" ] false

let private inProject (template: Lazy<(string * byte array) list>) (f: string -> unit) =
    let files = template.Value
    withDir (fun root ->
        for (rel, bytes) in files do
            let p = Path.Combine(root, rel)
            Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
            File.WriteAllBytes(p, bytes)
        f root)

let private commandText (root: string) (host: string) (command: string) =
    match SpecKitPackages.commandFile root host command with
    | Some f -> read root f
    | None -> failwith $"{host} has no file for {command}"

/// The stock text first, then ours in the order graph, render, grill; the implement text in its command.
let private assertComplete (root: string) (host: string) =
    let tasks = commandText root host "speckit.tasks"
    let position (part: string) =
        let i = tasks.IndexOf(part, StringComparison.Ordinal)
        Assert.True(i >= 0, $"{host}: not in the tasks command: {part.Split('\n').[0]}")
        Assert.Equal(i, tasks.LastIndexOf(part, StringComparison.Ordinal))
        i
    let order =
        [ position "Checklist Format (REQUIRED)"
          position (text "br-task-graph" "speckit.tasks")
          position (text "render-tasks" "speckit.tasks")
          position (text "grill-tasks" "speckit.tasks") ]
    Assert.Equal<int list>(List.sort order, order)
    Assert.Contains(text "implement-br-task" "speckit.implement", commandText root host "speckit.implement")
    Assert.Contains(text "branch-format" "speckit.specify", commandText root host "speckit.specify")

let private noGaps (root: string) (hosts: string list) =
    Assert.Equal<string list>([], SpecKitPackages.commandGaps checkout.Value root (entries ()) hosts |> List.map SpecKitPackages.gapText)

[<SpecifyFact>]
let ``claude gets the stock command and then the graph, render and grill text, once each`` () =
    inProject claudeOnly (fun root -> assertComplete root "claude")

[<SpecifyFact>]
let ``copilot gets the same texts`` () =
    inProject copilotOnly (fun root -> assertComplete root "copilot")

[<SpecifyFact>]
let ``with claude and copilot both get the texts, claude stays active, and a second run changes nothing`` () =
    inProject both (fun root ->
        assertComplete root "claude"
        assertComplete root "copilot"
        Assert.Equal(Some "claude", SpecKitReady.activeIntegration root)
        let calls = ResizeArray<string list>()
        let results = SpecKitPackages.syncPresets (fun args -> calls.Add args; false, "not expected") checkout.Value root (entries ())
        Assert.Empty calls
        Assert.All(results, fun r -> Assert.Equal("up to date", r.Message))
        // the packages a user runs on their own go through the same code
        Assert.False(Directory.Exists(at root ".agents/.backup")))

[<SpecifyFact>]
let ``an old install with the commands under provides.commands is found, reported and repaired`` () =
    inProject bothPlain (fun root ->
        withDir (fun old ->
            for id in [ "br-task-graph"; "render-tasks" ] do
                copyTree (Path.Combine(presetsDir (), id)) (Path.Combine(old, id))
                let manifest = Path.Combine(old, id, "preset.yml")
                // what the catalog shipped before: a key Spec Kit skips without a word
                let t = File.ReadAllText manifest
                let i = t.IndexOf("    - type: \"command\"", StringComparison.Ordinal)
                Assert.True(i > 0, t)
                File.WriteAllText(manifest, t.Insert(i, "  commands:\n"))
                specify root [ "preset"; "add"; "--dev"; Path.Combine(old, id) ])
        Assert.DoesNotContain("## Task graph in `br` first", commandText root "claude" "speckit.tasks")
        let findings = Verify.speckitPresetFindings checkout.Value root [ "claude"; "copilot" ]
        for host in [ "claude"; "copilot" ] do
            Assert.Contains(
                findings,
                fun f -> f.Severity = Verify.Fail && f.Message.Contains $"{host}: speckit.tasks" && f.Message.Contains "br-task-graph" && f.Message.EndsWith "reins update"
            )
        let results = sync root
        Assert.StartsWith("replaced", (ofPreset "br-task-graph" results).Message)
        Assert.Equal("installed", (ofPreset "grill-tasks" results).Message)
        Assert.DoesNotContain(results, fun r -> r.Status = SpecKitPackages.Failed)
        assertComplete root "claude"
        assertComplete root "copilot"
        Assert.Equal(Some "claude", SpecKitReady.activeIntegration root)
        Assert.All(Verify.speckitPresetFindings checkout.Value root [ "claude"; "copilot" ], fun f -> Assert.Equal(Verify.Pass, f.Severity)))

[<SpecifyFact>]
let ``a command file without the text is a failure of verify and is written again, the old file is kept`` () =
    inProject both (fun root ->
        let file = (SpecKitPackages.commandFile root "copilot" "speckit.implement").Value
        write root file "my own words\n"
        match Verify.speckitPresetFindings checkout.Value root [ "claude"; "copilot" ] with
        | [ f ] ->
            Assert.Equal(Verify.Fail, f.Severity)
            Assert.Contains("copilot: speckit.implement", f.Message)
            Assert.EndsWith("repair it with: reins update", f.Message)
        | other -> failwith $"{other}"
        sync root |> ignore
        noGaps root [ "claude"; "copilot" ]
        let kept = Directory.GetFiles(at root ".agents/.backup", Path.GetFileName file, SearchOption.AllDirectories) |> Array.map File.ReadAllText
        Assert.Contains("my own words\n", kept))

[<SpecifyFact>]
let ``a user's edit of the active host's command is kept before a preset is added`` () =
    inProject bothPlain (fun root ->
        let file = (SpecKitPackages.commandFile root "claude" "speckit.tasks").Value
        write root file (read root file + "my own words\n")
        sync root |> ignore
        assertComplete root "claude"
        match Directory.GetFiles(at root ".agents/.backup", "*", SearchOption.AllDirectories) with
        | [| one |] -> Assert.Contains("my own words", File.ReadAllText one) // the untouched stock files are not copied
        | other -> failwith $"{other.Length} files")

[<SpecifyFact>]
let ``another tracker takes the beads presets away and leaves branch-format and the user's own`` () =
    inProject both (fun root ->
        withDir (fun mine ->
            write mine "mine/preset.yml" (
                "schema_version: \"1.0\"\npreset:\n  id: mine\n  name: \"Mine\"\n  version: \"1.0.0\"\n  description: \"d\"\nrequires:\n  speckit_version: \">=0.6.0\"\n"
                + "provides:\n  templates:\n    - type: \"command\"\n      name: \"speckit.tasks\"\n      file: \"commands/t.md\"\n      description: \"d\"\n      strategy: \"append\"\n")
            write mine "mine/commands/t.md" "## My own rule for tasks\n"
            specify root [ "preset"; "add"; "--dev"; Path.Combine(mine, "mine") ])
        setTracker root "none"
        let results = sync root
        Assert.DoesNotContain(results, fun r -> r.Status = SpecKitPackages.Failed)
        for host in [ "claude"; "copilot" ] do
            let tasks = commandText root host "speckit.tasks"
            Assert.Contains("Checklist Format (REQUIRED)", tasks)
            Assert.Contains("## My own rule for tasks", tasks)
            Assert.DoesNotContain("Assert-BeadsReady", tasks)
            Assert.DoesNotContain("Assert-BeadsReady", commandText root host "speckit.implement")
            Assert.Contains(text "branch-format" "speckit.specify", commandText root host "speckit.specify")
        Assert.True(Directory.Exists(at root ".specify/presets/mine"))
        Assert.False(Directory.Exists(at root ".specify/presets/br-task-graph"))
        Assert.All(Verify.speckitPresetFindings checkout.Value root [ "claude"; "copilot" ], fun f -> Assert.Equal(Verify.Pass, f.Severity))
        // and back, with the user's preset still there
        setTracker root "beads"
        sync root |> ignore
        assertComplete root "copilot"
        Assert.Contains("## My own rule for tasks", commandText root "copilot" "speckit.tasks"))

[<SpecifyFact>]
let ``a preset the user disabled stays disabled, and verify says how to enable it`` () =
    inProject claudeOnly (fun root ->
        specify root [ "preset"; "disable"; "grill-tasks" ]
        let results = sync root
        Assert.Equal(SpecKitPackages.Skipped, (ofPreset "grill-tasks" results).Status)
        Assert.Contains(
            Verify.speckitPresetFindings checkout.Value root [ "claude" ],
            fun f -> f.Severity = Verify.Fail && f.Message.Contains "specify preset enable grill-tasks"
        ))

[<SpecifyFact>]
let ``a deleted host skills folder comes back with the preset text, the other host is untouched`` () =
    inProject both (fun root ->
        let folder = at root ((SpecKitPackages.commandFile root "copilot" "speckit.tasks").Value.Split('/').[0..1] |> String.concat "/")
        deleteTree folder
        let claude = commandText root "claude" "speckit.tasks"
        SpecKitReady.ensureIntegrationsWith (SpecKitReady.specifyRunner root) root [ "claude"; "copilot" ]
        sync root |> ignore
        noGaps root [ "claude"; "copilot" ]
        // the commands without a preset text are back too
        for f in SpecKitReady.integrationFiles root "copilot" do Assert.True(File.Exists(at root f), f)
        assertComplete root "copilot"
        Assert.Equal(claude, commandText root "claude" "speckit.tasks")
        Assert.Equal(Some "claude", SpecKitReady.activeIntegration root))

// ---------------------------------------------------------------------------
// Failures halfway, with a specify that fails at one call
// ---------------------------------------------------------------------------

/// Keeps the files `specify` keeps for presets and integrations, for the calls the sync makes. `fail` picks the calls
/// that fail; what it did is in `calls`.
let private fakeSpecify (root: string) (calls: ResizeArray<string list>) (fail: string list -> bool) : SpecKitReady.Runner =
    let registry = at root ".specify/presets/.registry"
    let edit (path: string) (f: JsonObject -> unit) =
        let o = JsonNode.Parse(File.ReadAllText path).AsObject()
        f o
        File.WriteAllText(path, o.ToJsonString())
    fun args ->
        calls.Add args
        if fail args then
            false, "Error: made to fail"
        else
            match args with
            | [ "preset"; "remove"; id ] ->
                deleteTree (at root $".specify/presets/{id}")
                edit registry (fun o -> o["presets"].AsObject().Remove id |> ignore)
                true, ""
            | [ "preset"; "add"; "--dev"; dir; "--priority"; priority ] ->
                let id = Path.GetFileName dir
                copyTree dir (at root $".specify/presets/{id}")
                edit registry (fun o ->
                    let p = JsonObject()
                    p["priority"] <- JsonValue.Create(int priority)
                    p["enabled"] <- JsonValue.Create true
                    o["presets"].AsObject()[id] <- p)
                true, ""
            | [ "integration"; "use"; key ] ->
                edit (at root ".specify/integration.json") (fun o -> o["integration"] <- JsonValue.Create key)
                true, ""
            | other -> failwith $"unexpected call {other}"

/// A project of the fake with claude (active) and copilot and an old `br-task-graph` with a file of the user in it.
let private inFakeProject (f: string -> unit) =
    withDir (fun root ->
        setTracker root "beads"
        write root ".specify/integration.json" """{"integration":"claude","installed_integrations":["claude","copilot"]}"""
        write root ".specify/presets/.registry" """{"presets":{"br-task-graph":{"priority":7,"enabled":true}}}"""
        copyTree (Path.Combine(presetsDir (), "br-task-graph")) (at root ".specify/presets/br-task-graph")
        write root ".specify/presets/br-task-graph/commands/speckit.tasks.append.md" "old text\n"
        f root)

let private graphEntry () = entries () |> List.filter (fun e -> e.Id = "br-task-graph")

let private isAddOf (part: string) (args: string list) =
    match args with
    | "preset" :: "add" :: "--dev" :: dir :: _ -> dir.Contains(part, StringComparison.Ordinal)
    | _ -> false

[<Fact>]
let ``when the new version cannot be added the old preset is put back with its priority`` () =
    inFakeProject (fun root ->
        let calls = ResizeArray()
        let run = fakeSpecify root calls (isAddOf (presetsDir ()))
        let r = SpecKitPackages.syncPresets run checkout.Value root (graphEntry ()) |> ofPreset "br-task-graph"
        Assert.Equal(SpecKitPackages.Failed, r.Status)
        Assert.Contains("the old one was put back", r.Message)
        Assert.Contains("made to fail", r.Message)
        Assert.Equal("old text\n", read root ".specify/presets/br-task-graph/commands/speckit.tasks.append.md")
        Assert.Contains("\"priority\":7", read root ".specify/presets/.registry"))

[<Fact>]
let ``when the old preset cannot be put back either it is kept and the message has the command`` () =
    inFakeProject (fun root ->
        let run = fakeSpecify root (ResizeArray()) (isAddOf "")
        let r = SpecKitPackages.syncPresets run checkout.Value root (graphEntry ()) |> ofPreset "br-task-graph"
        Assert.Equal(SpecKitPackages.Failed, r.Status)
        let m = Text.RegularExpressions.Regex.Match(r.Message, @"specify preset add --dev (\S+) --priority 7")
        Assert.True(m.Success, r.Message)
        Assert.Equal("old text\n", read root (m.Groups[1].Value + "/commands/speckit.tasks.append.md")))

[<Fact>]
let ``when a preset cannot be removed nothing is added over it`` () =
    inFakeProject (fun root ->
        let calls = ResizeArray()
        let run = fakeSpecify root calls (fun a -> List.truncate 2 a = [ "preset"; "remove" ])
        let r = SpecKitPackages.syncPresets run checkout.Value root (graphEntry ()) |> ofPreset "br-task-graph"
        Assert.Equal(SpecKitPackages.Failed, r.Status)
        Assert.DoesNotContain(calls, fun a -> isAddOf "" a)
        Assert.Equal("old text\n", read root ".specify/presets/br-task-graph/commands/speckit.tasks.append.md"))

[<Fact>]
let ``when a host's commands cannot be written the active integration is still set back`` () =
    inFakeProject (fun root ->
        let calls = ResizeArray()
        let run = fakeSpecify root calls ((=) [ "integration"; "use"; "copilot" ])
        let results = SpecKitPackages.syncPresets run checkout.Value root (graphEntry ())
        Assert.Contains(results, fun r -> r.Status = SpecKitPackages.Failed && r.Message.Contains "integration use copilot" && r.Message.Contains "made to fail")
        Assert.Equal<string list>([ "integration"; "use"; "claude" ], Seq.last calls)
        Assert.Equal(Some "claude", SpecKitReady.activeIntegration root))

[<Fact>]
let ``a refused integration is installed with --force only where no speckit file could be overwritten`` () =
    withDir (fun root ->
        write root ".specify/integration.json" """{"integration":"claude","installed_integrations":["claude"]}"""
        let calls = ResizeArray<string list>()
        let run: SpecKitReady.Runner =
            fun args ->
                calls.Add args
                if List.contains "--force" args then true, "" else false, "Error: not multi-install safe. Retry with --force"
        SpecKitReady.ensureIntegrationsWith run root [ "claude"; "copilot" ]
        Assert.Equal<string list list>([ [ "integration"; "install"; "copilot" ]; [ "integration"; "install"; "copilot"; "--force" ] ], List.ofSeq calls)
        calls.Clear()
        write root ".github/skills/speckit-tasks/SKILL.md" "the user's own\n"
        SpecKitReady.ensureIntegrationsWith run root [ "claude"; "copilot" ]
        Assert.Empty calls)

// ---------------------------------------------------------------------------
// PyYAML
// ---------------------------------------------------------------------------

/// A `python3` that runs as Python 3 and answers the import question with `answer`.
let private fakePython (dir: string) (name: string) (answer: string) =
    script dir name ("case \"$2\" in *version_info*) exit 0 ;; *) echo " + answer + " ;; esac\n")

[<UnixFact>]
let ``python-yaml is needed only with a preset, and the command fits the interpreter`` () =
    withDir (fun root ->
        let find (answer: string) (name: string) = if name = "python3" then Some(fakePython (at root ("bin-" + answer)) name answer) else None
        Assert.True((Tools.pythonYamlProbe (find "plain") root).IsOk)
        write root ".specify/presets/branch-format/preset.yml" "x: 1\n"
        Assert.True((Tools.pythonYamlProbe (find "yaml") root).IsOk)
        match Tools.pythonYamlProbe (find "managed") root with
        | Error(problem, Some command) ->
            Assert.Contains("has no PyYAML", problem)
            Assert.EndsWith("bin-managed/python3 -m pip install --user --break-system-packages pyyaml", command)
        | other -> failwith $"{other}"
        match Tools.pythonYamlProbe (find "plain") root with
        | Error(_, Some command) -> Assert.EndsWith("bin-plain/python3 -m pip install pyyaml", command)
        | other -> failwith $"{other}"
        match Tools.pythonYamlProbe (fun _ -> None) root with
        | Error(problem, _) -> Assert.Contains("no Python 3", problem)
        | other -> failwith $"{other}")

[<UnixFact>]
let ``the interpreter is the one the scripts take: python3 that runs, else python`` () =
    withDir (fun root ->
        let broken = script (at root "bin") "python3" "exit 1\n"
        let good = fakePython (at root "bin") "python" "yaml"
        let find name = match name with "python3" -> Some broken | "python" -> Some good | _ -> None
        Assert.Equal(Some(good, []), Tools.specKitPython find root))

[<Fact>]
let ``python-yaml is required for the roles whose Spec Kit scripts read templates, with a fix for each system`` () =
    let t = (Tools.load checkout.Value [] checkout.Value).Tools |> List.find (fun t -> t.Id = "python-yaml")
    let needOf (role: string) = Tools.needFor { Tools.emptyContext with Lane = Some "full"; Role = Some role } t
    for role in [ "requirements"; "design"; "planning" ] do Assert.Equal(Tools.Required, needOf role)
    for role in [ "implement"; "test"; "review"; "docs"; "infra"; "owner"; "security" ] do Assert.Equal(Tools.Optional, needOf role)
    Assert.Equal(Some(Tools.Builtin "python_yaml"), t.Probe)
    Assert.NotEmpty t.Fix

// ---------------------------------------------------------------------------
// The ids of the tasks step
// ---------------------------------------------------------------------------

/// `br show <ids> --json` as br 0.2.10 answers it: a list in the order of the ids, `1` is a part of the id demo-1, and one
/// id it does not find spoils the whole answer. demo-lock fails for another reason. `calls` gets a line per call.
let private showScript =
    "d=$(dirname \"$0\")\necho \"$*\" >> \"$d/calls\"\nshift\nout=''\nfor id in \"$@\"; do\n  case \"$id\" in\n    --json) ;;\n"
    + "    demo-1|1) out=\"$out,{\\\"id\\\":\\\"demo-1\\\",\\\"status\\\":\\\"open\\\",\\\"dependencies\\\":[{\\\"id\\\":\\\"demo-9\\\",\\\"status\\\":\\\"tombstone\\\"}]}\" ;;\n"
    + "    demo-closed) out=\"$out,{\\\"id\\\":\\\"demo-closed\\\",\\\"status\\\":\\\"closed\\\",\\\"issue_type\\\":\\\"task\\\"}\" ;;\n"
    + "    demo-gone) out=\"$out,{\\\"id\\\":\\\"demo-gone\\\",\\\"status\\\":\\\"tombstone\\\",\\\"issue_type\\\":\\\"task\\\"}\" ;;\n"
    + "    demo-epic) out=\"$out,{\\\"id\\\":\\\"demo-epic\\\",\\\"status\\\":\\\"open\\\",\\\"issue_type\\\":\\\"epic\\\"}\" ;;\n"
    + "    demo-lock) echo '{\"error\":{\"code\":\"DATABASE_LOCKED\"}}' >&2; exit 5 ;;\n"
    + "    *) printf '{\"error\":{\"code\":\"ISSUE_NOT_FOUND\",\"context\":{\"searched_id\":\"%s\"}}}' \"$id\" >&2; exit 3 ;;\n"
    + "  esac\ndone\necho \"[${out#,}]\"\necho 'a warning on stderr' >&2\n"

let private beads (exe: string) : Runs.Tracker = { Type = "beads"; Exe = Some exe }

[<UnixFact>]
let ``an id br does not find is refused with what to do, a part of an id too`` () =
    withDir (fun root ->
        let br = script (at root "bin") "br" showScript
        Assert.Equal((([]: string list), (None: string option)), Runs.checkTaskIds (beads br) root [ "demo-1" ])
        match Runs.checkTaskIds (beads br) root [ "demo-1"; "T001"; "1" ] with
        | [ unknown; part ], None ->
            Assert.StartsWith("unknown_task_id: `br show T001`", unknown)
            Assert.Contains("write its id in outputs.parallel_tasks", unknown)
            Assert.Contains("the issue is demo-1", part)
        | other -> failwith $"{other}")

[<UnixFact>]
let ``all ids are asked for in one call, and again only without one that is not found`` () =
    withDir (fun root ->
        let br = script (at root "bin") "br" showScript
        let calls () = File.ReadAllLines(at root "bin/calls").Length
        Assert.Equal((([]: string list), (None: string option)), Runs.checkTaskIds (beads br) root [ "demo-1"; "demo-closed"; "demo-1" ])
        Assert.Equal(1, calls ())
        File.Delete(at root "bin/calls")
        match Runs.checkTaskIds (beads br) root [ "T001"; "demo-1"; "demo-gone"; "T002"; "demo-epic"; "demo-closed" ] with
        | [ first; gone; second; epic ], None ->
            Assert.StartsWith("unknown_task_id: `br show T001`", first)
            Assert.StartsWith("deleted_task_id: the issue demo-gone was deleted", gone)
            Assert.StartsWith("unknown_task_id: `br show T002`", second)
            Assert.StartsWith("epic_task_id: demo-epic is an epic", epic)
        | other -> failwith $"{other}"
        Assert.Equal(3, calls ())
        // an unknown id given twice is asked for once more, and has one reason
        File.Delete(at root "bin/calls")
        Assert.Equal(1, (fst (Runs.checkTaskIds (beads br) root [ "T001"; "demo-1"; "T001" ])).Length)
        Assert.Equal(2, calls ())
        Assert.Contains("show T001 demo-1 --json", File.ReadAllText(at root "bin/calls")))

[<UnixFact>]
let ``a task listed before one it waits for is refused, other relations and closed issues are no order`` () =
    withDir (fun root ->
        // the shape of br 0.2.10: every issue with its dependencies
        let show (kind: string) (status: string) =
            "shift; sep=; printf '['\nfor id in \"$@\"; do case \"$id\" in --json) ;; demo-2) printf '%s{\"id\":\"demo-2\",\"status\":\"open\",\"dependencies\":[{\"id\":\"demo-1\",\"status\":\"STATUS\",\"dependency_type\":\"KIND\"}]}' \"$sep\"; sep=, ;; *) printf '%s{\"id\":\"%s\",\"status\":\"open\"}' \"$sep\" \"$id\"; sep=, ;; esac; done\necho ']'\n"
                .Replace("STATUS", status).Replace("KIND", kind)
        let check kind status ids = Runs.checkTaskIds (beads (script (at root "bin") "br" (show kind status))) root ids
        match check "blocks" "open" [ "demo-2"; "demo-3"; "demo-1" ] with
        | [ why ], None -> Assert.StartsWith("task_order: demo-2 waits for demo-1 in `br`, but demo-1 comes later", why)
        | other -> failwith $"{other}"
        for kind, status, ids in
            [ "blocks", "open", [ "demo-1"; "demo-2" ]; "blocks", "open", [ "demo-2"; "demo-3" ]
              "blocks", "closed", [ "demo-2"; "demo-1" ]; "parent-child", "open", [ "demo-2"; "demo-1" ] ] do
            Assert.Equal((([]: string list), (None: string option)), check kind status ids))

[<UnixFact>]
let ``a br that is missing or fails is a reason not to judge, and another tracker is not asked`` () =
    withDir (fun root ->
        let br = script (at root "bin") "br" showScript
        let bad, why = Runs.checkTaskIds (beads br) root [ "demo-lock"; "T001" ]
        Assert.Empty bad
        Assert.Contains("exited 5", why.Value)
        let bad, why = Runs.checkTaskIds (beads (at root "nowhere/br")) root [ "T001" ]
        Assert.Empty bad
        Assert.Contains("not found", why.Value)
        File.Delete(at root "bin/calls")
        for tracker in [ "none"; "github"; "azure-devops" ] do
            Assert.Equal((([]: string list), (None: string option)), Runs.checkTaskIds { Type = tracker; Exe = Some br } root [ "T001" ])
        Assert.False(File.Exists(at root "bin/calls")))

// ---------------------------------------------------------------------------
// The renderer and the readers of tasks.md
// ---------------------------------------------------------------------------

type private Issue = { Id: string; Title: string; Status: string; Kind: string; Needs: string list; Created: int; Text: string }

let private issue id title needs created =
    { Id = id; Title = title; Status = "open"; Kind = "task"; Needs = needs; Created = created; Text = "" }

/// A `br` that answers `list`, `ready` and `dep list` for these issues, in the shapes of br 0.2.10.
let private fakeBr (dir: string) (issues: Issue list) =
    let j (o: obj) = JsonSerializer.Serialize o
    let row (i: Issue) =
        j {| id = i.Id; title = i.Title; description = i.Text; status = i.Status; issue_type = i.Kind; created_at = $"2026-01-01T00:00:{i.Created:D2}Z" |}
    let closed id = issues |> List.exists (fun i -> i.Id = id && i.Status = "closed")
    let ready = issues |> List.filter (fun i -> i.Status = "open" && i.Needs |> List.forall closed)
    let list (rows: string list) = "[" + String.Join(",", rows) + "]"
    let answer (name: string) (json: string) = File.WriteAllText(Path.Combine(dir, name), json)
    Directory.CreateDirectory dir |> ignore
    answer "list.json" ("{\"issues\":" + list (issues |> List.map row) + "}")
    answer "ready.json" (list (ready |> List.map row))
    for i in issues do
        let edges =
            (i.Needs |> List.map (fun n -> j {| issue_id = i.Id; depends_on_id = n; ``type`` = "blocks" |}))
            // every task hangs under the epic: not an order between tasks
            @ (if i.Kind = "epic" then [] else [ j {| issue_id = i.Id; depends_on_id = "demo-e"; ``type`` = "parent-child" |} ])
        answer $"dep-{i.Id}.json" (list edges)
    script dir "br" (
        "d=$(dirname \"$0\")\necho 'a warning on stderr' >&2\ncase \"$1\" in\n  list) cat \"$d/list.json\" ;;\n  ready) cat \"$d/ready.json\" ;;\n"
        + "  dep) cat \"$d/dep-$3.json\" ;;\n  lint) exit 0 ;;\n  *) exit 9 ;;\nesac\n")
    |> ignore

let private pwsh (root: string) (command: string) : int option * string =
    let quoted = (at root "bin").Replace("'", "''")
    let r =
        Tools.runArgv (Tools.resolveExecutable "pwsh").Value
            [ "-NoProfile"; "-NonInteractive"; "-Command"; $"$env:PATH = '{quoted}:' + $env:PATH; {command}; exit $LASTEXITCODE" ] root 120000
    r.ExitCode, r.Output

let private render (root: string) : string list =
    let file = Path.Combine(checkout.Value, "core", "skills", "tasks-beads", "scripts", "Render-TasksFromBr.ps1").Replace("'", "''")
    match pwsh root $"& '{file}' -SkipReadyAssert -FeatureLabel 'speckit:x' -OutFile 'specs/x/tasks.md' -FeatureTitle 'Demo'" with
    | Some 0, _ -> (read root "specs/x/tasks.md").Split('\n') |> Array.filter (fun l -> l.StartsWith("- [", StringComparison.Ordinal)) |> List.ofArray
    | code, out -> failwith $"render exited {code}: {out}"

let private epic = { issue "demo-e" "The feature" [] 0 with Kind = "epic" }

[<PwshFact>]
let ``the renderer gives each issue one stable label in dependency order, and its br id`` () =
    withDir (fun root ->
        // demo-a is the newest and has nothing before it in `br list`, but it needs both others
        let issues =
            [ issue "demo-a" "T001 Ship it" [ "demo-b"; "demo-c" ] 1
              epic
              { issue "demo-b" "Model" [] 2 with Text = "Tables and keys\nfiles: src/m.ts, src/k.ts" }
              issue "demo-c" "T001 Login [US1]" [] 3 ]
        fakeBr (at root "bin") issues
        Assert.Equal<string list>(
            [ "- [ ] T001 [P] `demo-b` Model - Tables and keys (files: src/m.ts, src/k.ts)"
              "- [ ] T002 [P] `demo-c` T001 Login [US1]"
              "- [ ] T003 `demo-a` T001 Ship it" ],
            render root
        )
        let first = read root "specs/x/tasks.md"
        Assert.Equal<string list>(render root, render root)
        Assert.Equal(first, read root "specs/x/tasks.md")
        // one is closed and a new one comes in before the last: the labels people already use stay
        let later =
            issue "demo-d" "Tests" [ "demo-b" ] 4
            :: (issues |> List.map (fun i ->
                    match i.Id with
                    | "demo-b" -> { i with Status = "closed" }
                    | "demo-a" -> { i with Needs = "demo-d" :: i.Needs }
                    | _ -> i))
        fakeBr (at root "bin") later
        Assert.Equal<string list>(
            [ "- [x] T001 `demo-b` Model - Tables and keys (files: src/m.ts, src/k.ts)"
              "- [ ] T002 [P] `demo-c` T001 Login [US1]"
              "- [ ] T004 [P] `demo-d` Tests"
              "- [ ] T003 `demo-a` T001 Ship it" ],
            render root
        ))

/// Skipped where one of them is missing.
type RealBrFactAttribute() as this =
    inherit NeedsFactAttribute("br")
    do if (Tools.resolveExecutable "pwsh").IsNone then this.Skip <- "pwsh is not installed"

[<RealBrFact>]
let ``with the real br the issues of the preset text are rendered and their ids are found`` () =
    withDir (fun root ->
        let exe = (Tools.resolveExecutable "br").Value
        let br (args: string list) =
            let code, out = Tools.runArgvStdout exe args root 60000
            Assert.True((code = Some 0), out)
            out
        let create (title: string) (more: string list) =
            let out = br ([ "create"; title; "-l"; "speckit:x"; "--json" ] @ more)
            // one object, or a list with one
            let node = match JsonNode.Parse out with :? JsonArray as a -> a[0] | o -> o
            (node["id"]).GetValue<string>()
        br [ "init"; "--prefix"; "demo" ] |> ignore
        let epic = create "Feature" [ "-t"; "epic" ]
        let task (title: string) = create title [ "-t"; "task"; "--parent"; epic; "-d"; "One line\nfiles: a.txt" ]
        let last = task "[US1] Last"
        let first = task "[US1] First"
        br [ "dep"; "add"; last; first ] |> ignore
        let file = Path.Combine(checkout.Value, "core", "skills", "tasks-beads", "scripts", "Render-TasksFromBr.ps1")
        let r =
            Tools.runArgv (Tools.resolveExecutable "pwsh").Value
                [ "-NoProfile"; "-NonInteractive"; "-File"; file; "-FeatureLabel"; "speckit:x"; "-OutFile"; "specs/x/tasks.md"; "-FeatureTitle"; "Demo" ] root 120000
        Assert.True((r.ExitCode = Some 0), r.Output)
        let tasks = (read root "specs/x/tasks.md").Split('\n') |> Array.choose Dossier.taskOnLine |> List.ofArray
        Assert.Equal<(string * string option) list>([ "T001", Some first; "T002", Some last ], tasks)
        // `last` has a parent and a dependency in the answer of `br show`: its own id counts
        Assert.Equal((([]: string list), (None: string option)), Runs.checkTaskIds (beads exe) root (tasks |> List.choose snd))
        let refused, _ = Runs.checkTaskIds (beads exe) root [ "T001"; (first.Split('-', 2))[1] ]
        Assert.Equal(2, refused.Length)
        // closed is accepted; deleted, an epic and unknown ones each have their reason, in the order asked
        br [ "close"; first; "--reason"; "done" ] |> ignore
        let gone = task "Gone"
        // without --force an issue under an epic is only named, not deleted
        br [ "delete"; gone; "--reason"; "not needed"; "--force" ] |> ignore
        match Runs.checkTaskIds (beads exe) root [ "T001"; first; gone; "demo-nope"; epic; last ] with
        | reasons, None ->
            Assert.Equal<string list>([ "unknown_task_id"; "deleted_task_id"; "unknown_task_id"; "epic_task_id" ], reasons |> List.map (fun r -> r.Split(':')[0]))
        | other -> failwith $"{other}")

[<PwshFact>]
let ``a task under another task does not wait for it`` () =
    withDir (fun root ->
        fakeBr (at root "bin") [ issue "demo-b" "Part" [] 1; issue "demo-c" "Whole" [] 2 ]
        write root "bin/dep-demo-b.json" """[{"issue_id":"demo-b","depends_on_id":"demo-c","type":"parent-child"}]"""
        Assert.Equal<string list>([ "- [ ] T001 [P] `demo-b` Part"; "- [ ] T002 [P] `demo-c` Whole" ], render root)
        Assert.DoesNotContain("-->", read root "specs/x/tasks.md"))

[<PwshFact>]
let ``the dossier and the review package read a rendered file, by label and by br id`` () =
    ReviewPackageTests.withProject false (fun root ->
        fakeBr (at root "bin") [ epic; issue "demo-a.1" "Model" [] 1; issue "demo-b" "T001 Login" [] 2 ]
        render root |> ignore
        Assert.Equal<string list>([ "T001"; "T002" ], Dossier.taskIds (read root "specs/x/tasks.md") |> List.map (fun e -> e.Id))
        for task, line in [ "demo-a.1", "`demo-a.1` Model"; "T001", "`demo-a.1` Model"; "demo-b", "`demo-b` T001 Login" ] do
            let o: ReviewPackage.Options = { Base = None; Head = None; Task = Some task; Feature = Some "specs/x"; TestFiles = []; MinorCap = None }
            match ReviewPackage.build root "s1" (DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)) o with
            | Ok built -> Assert.Contains(line, File.ReadAllText(at root built.PackageFile))
            | Error e -> failwith e
        // a dossier may name a task by either
        write root "specs/x/spec.md" "# Spec\n"
        let missing (coverage: string) =
            write root "specs/x/dossier.md" ("# Dossier\n## Request\n- x\n## Goal and scope\n- x\n## Coverage\n" + coverage)
            match Dossier.evaluate (at root "specs/x") with
            | Ok r -> r.Missing
            | Error e -> failwith e
        Assert.Equal<string list>([], missing "- demo-a.1: the model\n- T002: login\n")
        Assert.Equal<string list>([ "T002" ], missing "- demo-a.1: the model\n"))

[<Fact>]
let ``task lines of stock and rendered files, old and new, are read`` () =
    for line, expected in
        [ "- [ ] T012 [P] [US1] Create the model in src/a.py", Some("T012", None)
          "- [X] T001 Create the project", Some("T001", None)
          "- T003 third", Some("T003", None)
          "- [ ] T001 [P] `demo-a.1` Model", Some("T001", Some "demo-a.1")
          "- [x] T004 `my-app-x7k` Model", Some("T004", Some "my-app-x7k")
          "- [ ] [P] T002 Model", Some("T002", None)
          "- [ ] T005 `config.json` is read", Some("T005", None)
          "- `demo-a.1` (T001)", None
          "  T001 --> T002", None ] do
        Assert.Equal(expected, Dossier.taskOnLine line)

[<PwshFact>]
let ``a cycle or a failing br stops the renderer and leaves the file as it was`` () =
    withDir (fun root ->
        write root "specs/x/tasks.md" "as it was\n"
        fakeBr (at root "bin") [ issue "demo-a" "A" [ "demo-b" ] 1; issue "demo-b" "B" [ "demo-a" ] 2 ]
        let e = Assert.ThrowsAny<exn>(fun () -> render root |> ignore)
        Assert.Contains("cycle", e.Message)
        fakeBr (at root "bin") [ issue "demo-a" "A" [] 1 ]
        File.Delete(at root "bin/dep-demo-a.json")
        let e = Assert.ThrowsAny<exn>(fun () -> render root |> ignore)
        Assert.Contains("dep list demo-a", e.Message)
        Assert.Equal("as it was\n", read root "specs/x/tasks.md"))

[<PwshFact>]
let ``validate-tasks counts the issues br lists, and asks for none with another tracker`` () =
    withDir (fun root ->
        setTracker root "beads"
        write root "_code_agent/s1/artifacts/sdlc/design/IMPLEMENTATION-PLAN-0001.md" "```mermaid\nflowchart TD\n```\n"
        let gate = Path.Combine(checkout.Value, "core", "skills", "sdlc-gates", "scripts", "validate-tasks.ps1").Replace("'", "''")
        let run () = pwsh root $"& '{gate}' 0001 -Session s1"
        fakeBr (at root "bin") [ issue "demo-a" "A" [] 1; issue "demo-b" "B" [] 2; issue "demo-c" "C" [] 3 ]
        let code, out = run ()
        Assert.True((code = Some 0), out)
        Assert.Contains("3 open issue(s)", out)
        fakeBr (at root "bin") []
        let code, out = run ()
        Assert.True((code = Some 1), out)
        setTracker root "none"
        let code, out = run ()
        Assert.True((code = Some 0), out))

// ---------------------------------------------------------------------------
// What a `specify` call takes away from the user
// ---------------------------------------------------------------------------

let private mark = "my own words"

let private filesBelow (root: string) (rel: string) : string list =
    if Directory.Exists(at root rel) then
        [ for f in Directory.GetFiles(at root rel, "*", SearchOption.AllDirectories) -> Path.GetRelativePath(root, f).Replace('\\', '/') ]
    else []

/// The copies of the project: the path in the project and the path of the copy.
let private copies (root: string) : (string * string) list =
    [ for f in filesBelow root ".agents/.backup" do
          match f.Split("/speckit/", 2) with
          | [| _; rel |] -> yield rel, f
          | _ -> failwith $"not a copy of a Spec Kit file: {f}" ]

let private userExtension (dir: string) (words: string) =
    write dir "extension.yml" (
        "schema_version: \"1.0\"\nextension:\n  id: mine\n  name: \"Mine\"\n  version: \"1.0.0\"\n  description: \"d\"\nrequires:\n  speckit_version: \">=0.6.0\"\n"
        + "provides:\n  commands:\n    - name: \"speckit.mine.go\"\n      file: \"commands/go.md\"\n      description: \"d\"\n")
    write dir "commands/go.md" ("---\ndescription: \"d\"\n---\n\n" + words + "\n")

/// claude and copilot with the catalog's presets and an extension of the user.
let private withExtension =
    lazy
        (let mutable files = []
         inProject both (fun root ->
             withDir (fun ext ->
                 userExtension ext "Go."
                 specify root [ "extension"; "add"; "--dev"; ext ])
             for host in [ "copilot"; "claude" ] do specify root [ "integration"; "use"; host ]
             files <- [ for f in Directory.GetFiles(root, "*", SearchOption.AllDirectories) -> Path.GetRelativePath(root, f), File.ReadAllBytes f ])
         files)

/// Each host's file for a command, by name: Spec Kit's records may be gone.
let private commandsOf (root: string) =
    [ ".claude"; ".github" ]
    |> List.collect (filesBelow root)
    |> List.filter (fun f -> f.Contains "speckit" && f.EndsWith(".md", StringComparison.Ordinal))

/// Put the mark in every command of both hosts and in files of an installed preset, and return those files.
let private editAll (root: string) =
    let edited = commandsOf root @ [ ".specify/presets/br-task-graph/commands/speckit.tasks.append.md" ]
    Assert.True(edited.Length > 20, $"{edited.Length} files")
    for f in edited do File.AppendAllText(at root f, mark + "\n")
    write root ".specify/presets/br-task-graph/.note" (mark + "\n")
    edited @ [ ".specify/presets/br-task-graph/.note" ]

/// Nothing with the mark is gone: it is where it was, or in a copy at the same path.
let private assertKept (root: string) (edited: string list) =
    let kept = copies root
    for f in edited do
        let here = File.Exists(at root f) && (read root f).Contains mark
        Assert.True(here || kept |> List.exists (fun (rel, copy) -> rel = f && (read root copy).Contains mark), $"lost: {f}")

[<SpecifyFact>]
let ``an edit of any command of any host is in place or in the backup, and nothing else is in it`` () =
    inProject withExtension (fun root ->
        let edited = editAll root
        write root ".specify/templates/plan-template.md" (mark + "\n")
        let results = sync root
        Assert.DoesNotContain(results, fun r -> r.Status = SpecKitPackages.Failed)
        assertComplete root "claude"
        assertComplete root "copilot"
        assertKept root edited
        Assert.Equal(mark + "\n", read root ".specify/templates/plan-template.md")
        let kept = copies root
        // a command of the user's extension is written again too
        Assert.Contains(".claude/skills/speckit-mine-go/SKILL.md", kept |> List.map fst)
        for (rel, copy) in kept do
            if not (rel.StartsWith(".specify/presets/", StringComparison.Ordinal)) then
                Assert.Contains(mark, read root copy)
                Assert.True(not (File.Exists(at root rel)) || read root rel <> read root copy, $"not changed, and copied: {rel}")
        // the second run has nothing to do
        let calls = ResizeArray<string list>()
        SpecKitPackages.syncPresets (fun args -> calls.Add args; false, "not expected") checkout.Value root (entries ()) |> ignore
        Assert.Empty calls
        Assert.Equal<(string * string) list>(kept, copies root)
        Assert.False(File.Exists(SpecKitBackup.statePath root)))

[<SpecifyFact>]
let ``without a readable record of Spec Kit no edit is lost either`` () =
    let records = [ ".specify/presets/.registry"; ".specify/integration.json"; ".specify/integrations/copilot.manifest.json" ]
    for record in records do
        for corrupt in [ false; true ] do
            inProject withExtension (fun root ->
                let edited = editAll root
                (if corrupt then write root record "{ not json" else File.Delete(at root record))
                SpecKitBackup.guarded root (SpecKitReady.specifyRunner root) (fun run ->
                    SpecKitReady.ensureIntegrationsWith run root [ "claude"; "copilot" ]
                    SpecKitPackages.syncPresets run checkout.Value root (entries ()) |> ignore)
                assertKept root edited)

[<Fact>]
let ``a copy that cannot be made stops the call`` () =
    inFakeProject (fun root ->
        write root ".agents/.backup" "a file where the folder has to be"
        let calls = ResizeArray()
        let results = SpecKitPackages.syncPresets (fakeSpecify root calls (fun _ -> false)) checkout.Value root (graphEntry ())
        Assert.Empty calls
        Assert.Contains("could not be copied", (ofPreset "br-task-graph" results).Message))

/// Skipped on Windows: it has no execute bit.
let private isExecutable (path: string) = File.GetUnixFileMode(path).HasFlag UnixFileMode.UserExecute

[<UnixFact>]
let ``scripts that lose the execute bit in a call, or lost it before, get it back`` () =
    let plainMode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.GroupRead ||| UnixFileMode.OtherRead
    let stock = ".specify/scripts/bash/setup-plan.sh"
    let put (root: string) =
        write root stock "#!/usr/bin/env bash\n"
        File.SetUnixFileMode(at root stock, plainMode)
    // lost in the call
    inFakeProject (fun root ->
        put root
        File.SetUnixFileMode(at root stock, plainMode ||| UnixFileMode.UserExecute)
        let fake = fakeSpecify root (ResizeArray()) (fun _ -> false)
        let run args = (let r = fake args in (if List.truncate 2 args = [ "integration"; "use" ] then put root); r)
        SpecKitPackages.syncPresets run checkout.Value root (graphEntry ()) |> ignore
        Assert.True(isExecutable (at root stock)))
    // lost by an earlier build, and no call to make; a text file and a file nobody else may read stay as they are
    withDir (fun root ->
        put root
        write root ".specify/scripts/bash/notes.sh" "no script\n"
        write root ".specify/scripts/private.sh" "#!/bin/sh\n"
        File.SetUnixFileMode(at root ".specify/scripts/private.sh", UnixFileMode.UserRead)
        SpecKitBackup.guarded root (fun _ -> failwith "no call") ignore
        Assert.Equal(
            plainMode ||| UnixFileMode.UserExecute ||| UnixFileMode.GroupExecute ||| UnixFileMode.OtherExecute,
            File.GetUnixFileMode(at root stock)
        )
        Assert.False(isExecutable (at root ".specify/scripts/bash/notes.sh"))
        Assert.Equal(UnixFileMode.UserRead ||| UnixFileMode.UserExecute, File.GetUnixFileMode(at root ".specify/scripts/private.sh")))

[<SpecifyFact>]
let ``after integration use the stock scripts still run`` () =
    if not (OperatingSystem.IsWindows()) then
        inProject both (fun root ->
            write root (SpecKitPackages.commandFile root "copilot" "speckit.implement").Value "x\n"
            sync root |> ignore
            let scripts = filesBelow root ".specify/scripts" |> List.filter (fun f -> f.EndsWith(".sh", StringComparison.Ordinal))
            Assert.NotEmpty scripts
            for f in scripts do Assert.True(isExecutable (at root f), f))

/// A preset of the user for one command.
let private userPreset (root: string) (id: string) (strategy: string) (priority: int) =
    withDir (fun dir ->
        write dir $"{id}/preset.yml" (
            $"schema_version: \"1.0\"\npreset:\n  id: {id}\n  name: \"Mine\"\n  version: \"1.0.0\"\n  description: \"d\"\nrequires:\n  speckit_version: \">=0.6.0\"\n"
            + $"provides:\n  templates:\n    - type: \"command\"\n      name: \"speckit.tasks\"\n      file: \"commands/t.md\"\n      description: \"d\"\n{strategy}")
        write dir $"{id}/commands/t.md" "---\ndescription: \"d\"\n---\n\n## My own command\n"
        specify root [ "preset"; "add"; "--dev"; Path.Combine(dir, id); "--priority"; string priority ])

[<SpecifyFact>]
let ``a user's preset that replaces our command is named, and no run writes or copies again because of it`` () =
    inProject both (fun root ->
        userPreset root "mine" "" 10 // no strategy means replace
        sync root |> ignore
        let before = copies root
        let calls = ResizeArray<string list>()
        let results = SpecKitPackages.syncPresets (fun args -> calls.Add args; false, "not expected") checkout.Value root (entries ())
        Assert.Empty calls
        Assert.Equal<(string * string) list>(before, copies root)
        Assert.DoesNotContain(results, fun r -> r.Status = SpecKitPackages.Failed)
        let hidden = results |> List.filter (fun r -> r.Id = "host-commands")
        Assert.Equal(1, hidden.Length)
        Assert.Contains("your preset mine (priority 10) replaces the whole command", hidden.Head.Message)
        Assert.Contains("specify preset set-priority mine 24", hidden.Head.Message)
        let findings = Verify.speckitPresetFindingsWith true checkout.Value root [ "claude"; "copilot" ]
        Assert.All(findings, fun f -> Assert.Equal(Verify.Warn, f.Severity); Assert.Contains("your preset mine", f.Message))
        Assert.All(findings, fun f -> Assert.DoesNotContain("install the Spec Kit CLI", f.Message))
        Assert.All(
            Verify.speckitPresetFindingsWith false checkout.Value root [ "claude"; "copilot" ],
            fun f -> Assert.Contains("install the Spec Kit CLI `specify` first", f.Message)
        )
        // what the message says to do does it
        specify root [ "preset"; "set-priority"; "mine"; "24" ]
        Assert.DoesNotContain(sync root, fun r -> r.Status = SpecKitPackages.Failed)
        noGaps root [ "claude"; "copilot" ])

[<SpecifyFact>]
let ``a user's preset hides ours only when it goes first and replaces`` () =
    for strategy, priority in [ "      strategy: \"append\"\n", 10; "      strategy: \"replace\"\n", 90 ] do
        inProject claudeOnly (fun root ->
            userPreset root "mine" strategy priority
            write root (SpecKitPackages.commandFile root "claude" "speckit.tasks").Value "x\n"
            Assert.All(SpecKitPackages.commandGaps checkout.Value root (entries ()) [ "claude" ], fun g -> Assert.Equal(None, g.HiddenBy))
            sync root |> ignore
            noGaps root [ "claude" ])

[<SpecifyFact>]
let ``a command file of the project that replaces ours is named`` () =
    inProject claudeOnly (fun root ->
        write root ".specify/templates/overrides/speckit.tasks.md" "---\ndescription: \"d\"\n---\n\n## The project's own\n"
        specify root [ "integration"; "use"; "claude" ]
        let calls = ResizeArray<string list>()
        let results = SpecKitPackages.syncPresets (fun args -> calls.Add args; false, "not expected") checkout.Value root (entries ())
        Assert.Empty calls
        Assert.Contains(results, fun r -> r.Status = SpecKitPackages.Skipped && r.Message.Contains "your file .specify/templates/overrides/speckit.tasks.md"))

[<Fact>]
let ``gaps that writing again does not close are tried once, until something changes`` () =
    inFakeProject (fun root ->
        // the fake writes no command, so the gaps stay
        write root ".claude/skills/speckit-tasks/SKILL.md" "stock\n"
        write root ".github/skills/speckit-tasks/SKILL.md" "stock\n"
        let calls = ResizeArray()
        let run () =
            calls.Clear()
            SpecKitPackages.syncPresets (fakeSpecify root calls (fun _ -> false)) checkout.Value root (graphEntry ())
            |> List.filter (fun r -> r.Status = SpecKitPackages.Failed)
        Assert.Equal(2, (run ()).Length)
        Assert.NotEmpty calls
        let before = copies root
        let again = run ()
        Assert.Empty calls
        Assert.Equal<(string * string) list>(before, copies root)
        Assert.All(again, fun r -> Assert.Contains("was tried and did not help", r.Message))
        write root ".claude/skills/speckit-tasks/SKILL.md" "stock, other\n"
        run () |> ignore
        Assert.NotEmpty calls)

[<Fact>]
let ``a switch that was not undone is undone by the next run, and then no state file is left`` () =
    inFakeProject (fun root ->
        let withText = text "br-task-graph" "speckit.tasks"
        for host in [ ".claude"; ".github" ] do write root $"{host}/skills/speckit-tasks/SKILL.md" withText
        let calls = ResizeArray()
        SpecKitPackages.syncPresets (fakeSpecify root calls ((=) [ "integration"; "use"; "claude" ])) checkout.Value root (graphEntry ()) |> ignore
        Assert.Equal(Some "copilot", SpecKitReady.activeIntegration root)
        Assert.Equal(Some "claude", (SpecKitBackup.readState root).Active)
        calls.Clear()
        let results = SpecKitPackages.syncPresets (fakeSpecify root calls (fun _ -> false)) checkout.Value root (graphEntry ())
        Assert.DoesNotContain(results, fun r -> r.Status = SpecKitPackages.Failed)
        Assert.Equal<string list list>([ [ "integration"; "use"; "claude" ] ], List.ofSeq calls)
        Assert.Equal(Some "claude", SpecKitReady.activeIntegration root)
        Assert.False(File.Exists(SpecKitBackup.statePath root)))

[<Fact>]
let ``an integration the user chose after a failed run stays`` () =
    inFakeProject (fun root ->
        for host in [ ".claude"; ".github"; ".gemini" ] do write root $"{host}/skills/speckit-tasks/SKILL.md" (text "br-task-graph" "speckit.tasks")
        SpecKitPackages.syncPresets (fakeSpecify root (ResizeArray()) (fun _ -> false)) checkout.Value root (graphEntry ()) |> ignore
        SpecKitBackup.writeState root { SpecKitBackup.noState with Active = Some "claude"; Switched = [ "copilot" ] }
        write root ".specify/integration.json" """{"integration":"gemini","installed_integrations":["claude","copilot","gemini"]}"""
        let calls = ResizeArray()
        SpecKitPackages.syncPresets (fakeSpecify root calls (fun _ -> false)) checkout.Value root (graphEntry ()) |> ignore
        Assert.DoesNotContain([ "integration"; "use"; "claude" ], calls)
        Assert.Equal(Some "gemini", SpecKitReady.activeIntegration root))

[<Fact>]
let ``the update of one extension keeps a copy of the edited one`` () =
    withDir (fun root ->
        withDir (fun source ->
            userExtension (at source "mine") "Go."
            write source "packages.yml" ("version: 1\npackages:\n  - id: mine\n    kind: extension\n    source: local\n    path: " + at source "mine" + "\n")
            write root ".specify/integration.json" """{"integration":"claude","installed_integrations":["claude"]}"""
            userExtension (at root ".specify/extensions/mine") mark
            write root ".specify/extensions/other/extension.yml" "x: 1\n"
            write root ".specify/extensions.yml" "# a comment\nhooks: {}\n"
            let run (args: string list) =
                Assert.Equal<string list>([ "extension"; "add"; "--dev"; at source "mine"; "--force" ], args)
                deleteTree (at root ".specify/extensions/mine")
                copyTree (at source "mine") (at root ".specify/extensions/mine")
                write root ".specify/extensions.yml" "hooks: {}\n"
                true, ""
            Assert.Equal(0, SpecKitPackages.runInstallOrUpdateWith run checkout.Value root (at source "packages.yml") (Some "mine") true)
            let kept = copies root |> Map.ofList
            Assert.Contains(mark, read root kept[".specify/extensions/mine/commands/go.md"])
            Assert.Contains("# a comment", read root kept[".specify/extensions.yml"])
            // whole, so that it can be added again; the one that did not change is not there
            Assert.True(kept.ContainsKey ".specify/extensions/mine/extension.yml")
            Assert.Equal(3, kept.Count)))

[<Fact>]
let ``the copies of Spec Kit files are not among the backups that go when there are too many`` () =
    withDir (fun root ->
        write root ".agents/.backup/20200101T000000Z/speckit/.claude/skills/speckit-tasks/SKILL.md" mark
        for i in 1 .. 9 do write root $".agents/.backup/2021010{i}T000000Z/tools.yml" "x\n"
        Settings.snapshot root |> ignore
        Assert.Equal(mark, read root ".agents/.backup/20200101T000000Z/speckit/.claude/skills/speckit-tasks/SKILL.md")
        Assert.False(Directory.Exists(at root ".agents/.backup/20210101T000000Z")))

[<SpecifyFact>]
let ``verify says to install specify first where it is missing`` () =
    inProject both (fun root ->
        write root (SpecKitPackages.commandFile root "copilot" "speckit.implement").Value "x\n"
        for has in [ true; false ] do
            match Verify.speckitPresetFindingsWith has checkout.Value root [ "claude"; "copilot" ] with
            | [ f ] ->
                Assert.EndsWith("reins update", f.Message)
                Assert.Equal(not has, f.Message.Contains "install the Spec Kit CLI `specify` first")
            | other -> failwith $"{other}")

// ---------------------------------------------------------------------------
// The renderer over a file that is there
// ---------------------------------------------------------------------------

[<PwshFact>]
let ``a hand-made tasks file is copied before the first render, never over another copy`` () =
    withDir (fun root ->
        fakeBr (at root "bin") [ issue "demo-a" "A" [] 1 ]
        let mine = "# Tasks\n\n- [X] T001 Done by hand\n"
        write root "specs/x/tasks.md" mine
        render root |> ignore
        Assert.Equal(mine, read root "specs/x/tasks.handmade.md")
        // a rendered file is not copied
        render root |> ignore
        Assert.Equal(2, (Directory.GetFiles(at root "specs/x")).Length)
        write root "specs/x/tasks.md" "second\n"
        let file = Path.Combine(checkout.Value, "core", "skills", "tasks-beads", "scripts", "Render-TasksFromBr.ps1").Replace("'", "''")
        let _, out = pwsh root $"& '{file}' -SkipReadyAssert -FeatureLabel 'speckit:x' -OutFile 'specs/x/tasks.md' -FeatureTitle 'Demo'"
        Assert.Contains("tasks.handmade.2.md", out)
        Assert.Equal(mine, read root "specs/x/tasks.handmade.md")
        Assert.Equal("second\n", read root "specs/x/tasks.handmade.2.md"))

[<PwshFact>]
let ``labels of the earlier line form stay, and the label of a deleted issue is not given again`` () =
    withDir (fun root ->
        let a, b, c = issue "demo-a" "A" [] 1, issue "demo-b" "B" [] 2, issue "demo-c" "C" [] 3
        write root "specs/x/tasks.md" "> **Authority:** beads rust (`br`). This file is **rendered** from `br`.\n\n- [ ] [P] T005 `demo-a` A\n- [ ] T001 `demo-b` B\n"
        fakeBr (at root "bin") [ a; b ]
        Assert.Equal<string list>([ "- [ ] T005 [P] `demo-a` A"; "- [ ] T001 [P] `demo-b` B" ], render root)
        Assert.False(File.Exists(at root "specs/x/tasks.handmade.md"))
        fakeBr (at root "bin") [ a; b; c ]
        Assert.Contains("- [ ] T006 [P] `demo-c` C", render root)
        // the issue with the highest label goes, the file is rendered without it, then a new issue comes
        fakeBr (at root "bin") [ a; b ]
        render root |> ignore
        fakeBr (at root "bin") [ a; b; issue "demo-d" "D" [] 4 ]
        Assert.Contains("- [ ] T007 [P] `demo-d` D", render root))

[<PwshFact>]
let ``claiming and closing leave the dossier fresh, a changed task makes it stale`` () =
    withDir (fun root ->
        let a, b = issue "demo-a" "A" [] 1, issue "demo-b" "B" [ "demo-a" ] 2
        let c = issue "demo-c" "C" [] 3
        let state (issues: Issue list) =
            fakeBr (at root "bin") issues
            render root |> ignore
            Dossier.hashOf (at root "specs/x/tasks.md"), Dossier.taskItems (read root "specs/x/tasks.md")
        let first = state [ a; b; c ]
        Assert.Equal(first, state [ { a with Status = "in_progress" }; b; c ])
        Assert.Equal(first, state [ { a with Status = "closed" }; b; { c with Status = "closed" } ])
        Assert.NotEqual(first, state [ { a with Title = "A, more" }; b; c ])
        Assert.NotEqual(first, state [ a; { b with Needs = [] }; c ]))

[<Fact>]
let ``the hash of a tasks file nobody rendered is the hash of its text`` () =
    withDir (fun root ->
        let sha (t: string) = Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes t)).ToLowerInvariant()
        let stock = "# Tasks\n\n## Parallel execution\n\n- [X] T001 [P] Create `a.b` in src\n- [ ] T002 [P] `demo-a` Model\n"
        write root "specs/x/tasks.md" stock
        Assert.Equal(sha stock, Dossier.hashOf (at root "specs/x/tasks.md"))
        Assert.Contains("- [ ] T002 [P] `demo-a` Model", Dossier.taskItems stock |> List.map snd))
