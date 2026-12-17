module Agentic.Tool.Tests.ReuseCheckTests

// Spec 016 FR-021 (T037): the per-task reuse check. No test needs the real codebase-memory-mcp: the map provider is a fake
// record (synthetic answers, as in CodeMapTests). Temp git projects are removed with TestHelpers.deleteTree.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private run (cwd: string) (args: string list) =
    match Tools.resolveExecutable "git" with
    | Some git ->
        let r = Tools.runArgv git args cwd 30_000
        if r.ExitCode <> Some 0 then failwith $"git {String.Join(' ', args)} failed: {r.Output}"
    | None -> failwith "git is not installed"

/// A temp git project whose `src/Core.fs` already holds a function, and a per-user state folder of its own.
let private withProject (manifest: string) (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-t037-" + Guid.NewGuid().ToString("N"))
    let dir = Path.Combine(root, "proj")
    Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
    try
        run dir [ "init"; "-q" ]
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), manifest)
        File.WriteAllText(Path.Combine(dir, "src", "Core.fs"), "module Core\nlet resolvePlaced x = x + 1\nlet helperValue = 2\n")
        File.WriteAllText(Path.Combine(dir, "src", "Use.fs"), "module Use\nlet go () = Core.resolvePlaced 1\n")
        run dir [ "add"; "-A" ]
        run dir [ "-c"; "user.name=t"; "-c"; "user.email=t@example.test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; "first" ]
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () -> f dir)
    finally
        deleteTree root

/// A fake map provider: every symbol query answers with the one function of Core.fs.
let private fake: CodeMap.Provider =
    { Name = "codebase-memory-mcp"
      Installed = true
      Version = fun () -> Some "0.13.0"
      Run =
        fun argv _ ->
            match argv with
            | "cli" :: "--quiet" :: "index_repository" :: _ -> Some 0, "{}"
            | "cli" :: "--quiet" :: "list_projects" :: _ -> Some 0, """{"projects":[{"name":"fake-proj"}]}"""
            | "cli" :: "--quiet" :: "query_graph" :: _ ->
                Some 0, """{"columns":["name","kind","file","line"],"rows":[["resolvePlaced","[\"Function\"]","src/Core.fs","2"],["unrelatedThing","[\"Function\"]","src/Other.fs","9"]]}"""
            | _ -> None, "" }

let private mapManifest = """{"code_intel":{"map":{"provider":"codebase-memory-mcp","version":"0.13.0","rebuild":"on_head_change"}}}"""

let private text (s: string) = s.Replace("\r\n", "\n")

// ---------------------------------------------------------------------------
// The candidates and the brief block
// ---------------------------------------------------------------------------

[<Fact>]
let ``terms come from the task words and split camel case names, stop words dropped`` () =
    let terms = CodeMap.reuseTerms "T3: Add a way to resolve `resolvePlaced` for the agent"
    Assert.Contains("resolveplaced", terms)
    Assert.Contains("resolve", terms)
    Assert.Contains("placed", terms)
    Assert.Contains("agent", terms)
    Assert.DoesNotContain("the", terms)
    Assert.DoesNotContain("add", terms)

[<Fact>]
let ``with no map the labelled word search lists a function that already exists, with path, symbol and why`` () =
    withProject "{}" (fun dir ->
        let set = CodeMap.reuseCandidates dir "T1: resolve placed modules for an agent" 5
        Assert.Equal("fallback", set.Provider)
        let c = set.Items |> List.find (fun c -> c.Symbol = "resolvePlaced")
        Assert.Equal("src/Core.fs", c.Path)
        Assert.Equal("2", c.Line)
        Assert.Contains("name matches", c.Why)
        let block, shown = ReuseCheck.block set 2000
        let block = text block
        Assert.Contains("Possible existing code", block)
        Assert.Contains("fallback: word search", block)
        Assert.Contains("src/Core.fs:2 `resolvePlaced`", block)
        Assert.Contains("outputs.reuse_check", block)
        Assert.NotEmpty shown
        // stored on the card and read back
        let card = JsonObject()
        ReuseCheck.putOnCard card set shown
        let back = (ReuseCheck.shownOnCard card).Value
        Assert.Equal<string list>(shown |> List.map (fun c -> c.Path + c.Symbol), back |> List.map (fun c -> c.Path + c.Symbol))
        Assert.Equal("fallback", card["reuse_provider"].ToString()))

[<Fact>]
let ``a task with no existing match says so plainly and shows nothing`` () =
    withProject "{}" (fun dir ->
        let set = CodeMap.reuseCandidates dir "T9: zyxwvut quuxlorem" 5
        Assert.Empty set.Items
        let block, shown = ReuseCheck.block set 2000
        Assert.Contains("none found", text block)
        Assert.Contains("State `new`", text block)
        Assert.Empty shown)

[<Fact>]
let ``with a map the symbols whose name matches are listed, an unrelated symbol is not`` () =
    withProject mapManifest (fun dir ->
        CodeMap.withProvider fake (fun () ->
            Assert.Equal(0, CodeMap.runCli dir (new StringWriter()) (new StringWriter()) [ "build" ])
            let set = CodeMap.reuseCandidates dir "T1: resolve placed modules" 5
            Assert.Equal("codebase-memory-mcp", set.Provider)
            Assert.Equal<string list>([ "resolvePlaced" ], set.Items |> List.map (fun c -> c.Symbol))
            let block, _ = ReuseCheck.block set 2000
            Assert.Contains("codebase-memory-mcp", block)
            Assert.DoesNotContain("unrelatedThing", block)))

[<Fact>]
let ``a map that is not built falls back, labelled with the reason`` () =
    withProject mapManifest (fun dir ->
        CodeMap.withProvider fake (fun () ->
            let set = CodeMap.reuseCandidates dir "T1: resolve placed modules" 5
            Assert.Equal("fallback", set.Provider)
            Assert.Contains("no map built", set.Note.Value)))

[<Fact>]
let ``at most N candidates come from the manifest and the rest is counted`` () =
    let manifest = """{"code_intel":{"map":{"reuse_candidates":1}}}"""
    withProject manifest (fun dir ->
        File.WriteAllText(Path.Combine(dir, "src", "More.fs"), "module More\nlet resolvePlacedAgain x = x\n")
        run dir [ "add"; "-A" ]
        let cfg = CodeMap.readConfig dir
        Assert.Equal(1, cfg.ReuseCandidates)
        let set = CodeMap.reuseCandidates dir "T1: resolve placed modules" cfg.ReuseCandidates
        Assert.Equal(1, set.Items.Length)
        Assert.True(set.Found >= 2))
    withProject """{"code_intel":{"map":{"reuse_candidates":0}}}""" (fun dir ->
        let cfg, problems = CodeMap.readConfigChecked dir
        Assert.Equal(5, cfg.ReuseCandidates)
        Assert.Contains(problems, fun p -> p.Contains "reuse_candidates"))

[<Fact>]
let ``the block fits the room it is given`` () =
    withProject "{}" (fun dir ->
        let set = CodeMap.reuseCandidates dir "T1: resolve placed modules" 5
        for room in [ 0; 20; 80; 150; 400 ] do
            let block, _ = ReuseCheck.block set room
            Assert.True(Budget.estTokens (Text.Encoding.UTF8.GetByteCount block) <= room, $"room {room}"))

// ---------------------------------------------------------------------------
// The handoff: reuse_check[]
// ---------------------------------------------------------------------------

let private card: HandoffRules.CardInfo =
    { TaskId = Some "T1"; RequiredOutputs = [ "reuse_check" ]; DeclaredFiles = []; Modules = []; KnownModules = None; DeliversCode = true }

let private handoff (outputs: string) =
    $"""{{ "result": "done", "task_id": "T1", "summary": "ok", "artifacts": [], "modules_loaded": [], "outputs": {outputs} }}"""

let private exists (p: string) = p = "src/Core.fs"

let private reasons (outputs: string) =
    (HandoffRules.checkWith (fun _ -> false) (handoff outputs) card exists 5000 []).Reasons

[<Fact>]
let ``a valid handoff has zero reasons for reuse, extend and new`` () =
    Assert.Empty(reasons """{ "reuse_check": [ {"task":"T1","decision":"reuse","reason":"resolvePlaced already does it.","path":"src/Core.fs","symbol":"resolvePlaced"} ] }""")
    Assert.Empty(reasons """{ "reuse_check": [ {"task":"T1","decision":"extend","reason":"Add a parameter.","path":"src/Core.fs"} ] }""")
    Assert.Empty(reasons """{ "reuse_check": [ {"task":"T1","decision":"new","reason":"Nothing like it exists."} ] }""")

[<Fact>]
let ``a handoff without the statement is refused and names the task`` () =
    Assert.Equal<string list>([ "missing_output: reuse_check" ], (HandoffRules.checkWith (fun _ -> false) (handoff "{}") card exists 5000 []).Reasons)
    let r = reasons """{ "reuse_check": [] }"""
    Assert.Contains(r, fun x -> x.StartsWith "reuse_check_missing: T1")

[<Fact>]
let ``a decision outside reuse, extend and new is refused`` () =
    let r = reasons """{ "reuse_check": [ {"task":"T1","decision":"copy","reason":"x"} ] }"""
    Assert.Contains(r, fun x -> x.Contains "decision 'copy' is not reuse | extend | new")

[<Theory>]
[<InlineData("\"reason\":\"\"")>]
[<InlineData("\"reason\":\"   \"")>]
[<InlineData("\"other\":1")>]
let ``an empty or missing reason is refused`` (reasonPart: string) =
    let r = reasons $"""{{ "reuse_check": [ {{"task":"T1","decision":"new",{reasonPart}}} ] }}"""
    Assert.Contains(r, fun x -> x.Contains "reason")

[<Fact>]
let ``reuse or extend without a path is refused`` () =
    for d in [ "reuse"; "extend" ] do
        let r = reasons $"""{{ "reuse_check": [ {{"task":"T1","decision":"{d}","reason":"x"}} ] }}"""
        Assert.Contains(r, fun x -> x.StartsWith "reuse_check_no_path:")

[<Fact>]
let ``reuse or extend citing a path that does not exist is refused`` () =
    let r = reasons """{ "reuse_check": [ {"task":"T1","decision":"reuse","reason":"x","path":"src/Nowhere.fs"} ] }"""
    Assert.Contains(r, fun x -> x.StartsWith "reuse_check_path_missing: src/Nowhere.fs")
    let up = reasons """{ "reuse_check": [ {"task":"T1","decision":"reuse","reason":"x","path":"../outside.fs"} ] }"""
    Assert.Contains(up, fun x -> x.StartsWith "reuse_check_path_missing:")

[<Fact>]
let ``an item for another task and a repeated item are refused`` () =
    let other = reasons """{ "reuse_check": [ {"task":"T1","decision":"new","reason":"x"}, {"task":"T2","decision":"new","reason":"x"} ] }"""
    Assert.Contains(other, fun x -> x.StartsWith "reuse_check_unknown_task: T2")
    let dup = reasons """{ "reuse_check": [ {"task":"T1","decision":"new","reason":"x"}, {"task":"T1","decision":"new","reason":"y"} ] }"""
    Assert.Contains(dup, fun x -> x.StartsWith "reuse_check_duplicate_item: T1")

[<Fact>]
let ``a card that does not require reuse_check is unchanged`` () =
    let plain = { card with RequiredOutputs = [] }
    Assert.Empty((HandoffRules.checkWith (fun _ -> false) (handoff "{}") plain exists 5000 []).Reasons)

// ---------------------------------------------------------------------------
// The lanes
// ---------------------------------------------------------------------------

let private lane (name: string) =
    let root = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
    text (File.ReadAllText(Path.Combine(root, "core", "workflows", $"pipeline-{name}", "workflow.yml")))

[<Fact>]
let ``short, fast and full check reuse in the implement task step; spike and micro stay light`` () =
    for l in [ "short"; "fast"; "full" ] do
        let t = lane l
        Assert.Contains("reuse_check: check", t)
        Assert.Contains("required_outputs: [reuse_check]", t)
    for l in [ "spike"; "micro" ] do
        Assert.DoesNotContain("reuse_check", lane l)
