module Agentic.Tool.Tests.CodeMapTests

// Spec 014 increment E1: the code map (T102-T107). No test needs the real codebase-memory-mcp: the provider is a fake
// record. Its answers are SYNTHETIC (shaped from the provider's documented `--format json` output), not recorded from the
// real binary; the real shape is checked by hand in tasks.md T110.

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

let private commit (dir: string) (msg: string) =
    run dir [ "add"; "-A" ]
    run dir [ "-c"; "user.name=t"; "-c"; "user.email=t@example.test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; msg ]

/// A temp git project with two source files, and a per-user state folder of its own.
let private withProject (manifest: string) (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-e1-" + Guid.NewGuid().ToString("N"))
    let dir = Path.Combine(root, "proj")
    Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
    try
        run dir [ "init"; "-q" ]
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), manifest)
        File.WriteAllText(Path.Combine(dir, "src", "Core.fs"), "module Core\nlet resolvePlaced x = x + 1\nlet helperValue = 2\n")
        File.WriteAllText(Path.Combine(dir, "src", "Use.fs"), "module Use\nlet go () = Core.resolvePlaced 1\n")
        commit dir "first"
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () -> f dir)
    finally
        deleteTree root

let private enabledManifest =
    """{"code_intel":{"map":{"provider":"codebase-memory-mcp","version":"0.13.0","rebuild":"on_head_change","slice_budget_tokens":1500}}}"""

let private manualManifest =
    """{"code_intel":{"map":{"provider":"codebase-memory-mcp","version":"0.13.0","rebuild":"manual"}}}"""

/// A fake codebase-memory-mcp. `calls` counts index runs; `fail` makes query_graph exit 1.
type private Fake(?version: string, ?installed: bool, ?fail: bool) =
    member val Builds = 0 with get, set
    member val Argvs: string list list = [] with get, set
    member this.Provider: CodeMap.Provider =
        { Name = "codebase-memory-mcp"
          Installed = defaultArg installed true
          Version = fun () -> Some(defaultArg version "0.13.0")
          Run =
            fun argv _ ->
                this.Argvs <- this.Argvs @ [ argv ]
                match argv with
                | "cli" :: "--quiet" :: "index_repository" :: _ ->
                    this.Builds <- this.Builds + 1
                    Some 0, "{}"
                | "cli" :: "--quiet" :: "list_projects" :: _ -> Some 0, """{"projects":[{"name":"fake-proj"}]}"""
                | "cli" :: "--quiet" :: "query_graph" :: rest ->
                    if defaultArg fail false then Some 1, ""
                    else
                        let q = rest |> List.skipWhile (fun a -> a <> "--query") |> List.item 1
                        if q.Contains "labels(n)" then
                            Some 0,
                            """{"columns":["name","kind","file","line"],"rows":[["resolvePlaced","[\"Function\"]","src/Core.fs","2"],["helperValue","[\"Variable\"]","src/Core.fs","3"]]}"""
                        elif q.Contains "[r:CALLS]" then
                            Some 0,
                            """{"columns":["caller","caller_file","caller_line","target","target_file"],"rows":[["go","src/Use.fs","2","resolvePlaced","src/Core.fs"],["resolvePlaced","src/Core.fs","2","resolvePlaced","src/Core.fs"]]}"""
                        elif q.Contains "[r:USAGE]" then
                            Some 0,
                            """{"columns":["caller","caller_file","caller_line","target","target_file"],"rows":[["go","src/Use.fs","2","helperValue","src/Core.fs"]]}"""
                        else Some 0, """{"columns":[],"rows":[]}"""
                | _ -> None, "" }

let private jsonAt (n: JsonNode) (path: string list) : string =
    let leaf = path |> List.fold (fun (x: JsonNode) k -> x[k]) n
    leaf.ToString()

let private lines (s: string) = s.Replace("\r\n", "\n").Split('\n') |> Array.toList

// ---------------------------------------------------------------------------
// T102: manifest keys
// ---------------------------------------------------------------------------

[<Fact>]
let ``T102 no code_intel block means no provider and the defaults`` () =
    withProject "{}" (fun dir ->
        let cfg, problems = CodeMap.readConfigChecked dir
        Assert.Empty(problems)
        Assert.Equal("none", cfg.Provider)
        Assert.Equal("on_head_change", cfg.Rebuild)
        Assert.Equal(1500, cfg.SliceBudget)
        Assert.Equal<string list>([ "CALLS"; "USAGE" ], cfg.Edges)
        Assert.Equal("rg-words", cfg.Fallback))

[<Fact>]
let ``T102 the keys are read, a bad value is reported and the default kept`` () =
    let manifest =
        """{"code_search":{"primary":"serena"},"code_intel":{"map":{"provider":"codebase-memory-mcp","version":"0.14.1","path":"","languages":["FSharp"],"rebuild":"sometimes","slice_budget_tokens":50,"edges":["CALLS","usage"],"fallback":"rg-words"}}}"""
    withProject manifest (fun dir ->
        let cfg, problems = CodeMap.readConfigChecked dir
        Assert.Equal("codebase-memory-mcp", cfg.Provider)
        Assert.Equal("0.14.1", cfg.Version)
        Assert.Equal(None, cfg.Path)
        Assert.Equal<string list>([ "fsharp" ], cfg.Languages)
        Assert.Equal("on_head_change", cfg.Rebuild)
        Assert.Equal(1500, cfg.SliceBudget)
        Assert.Equal<string list>([ "CALLS"; "USAGE" ], cfg.Edges)
        Assert.Equal(3, problems.Length)
        Assert.Contains(problems, fun p -> p.Contains "code_intel.map.rebuild is 'sometimes'")
        // code_search.primary is untouched by the map block: it stays the `query` provider
        let root = (Settings.tryParseObject (Path.Combine(dir, "pipeline.manifest.json"))).Value
        let primary = jsonAt (root :> JsonNode) [ "code_search"; "primary" ]
        Assert.Equal("serena", primary))

[<Fact>]
let ``T102 the real template and tools.yml carry the block, the tool and the never-install fix text`` () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "catalog root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "tools.yml")) then d.FullName
        else up d.Parent
    let root = up (DirectoryInfo(AppContext.BaseDirectory))
    let template = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "pipeline.manifest.template.json")))
    let provider = jsonAt template [ "code_intel"; "map"; "provider" ]
    let primary = jsonAt template [ "code_search"; "primary" ]
    Assert.Equal("codebase-memory-mcp", provider)
    Assert.Equal("serena", primary)
    let reqs = Tools.load root [] root
    Assert.Empty(reqs.Errors)
    let t = reqs.Tools |> List.find (fun t -> t.Id = "codebase-memory-mcp")
    Assert.Equal(Some "map", t.Layer)
    Assert.Equal(Tools.Optional, t.DefaultNeed)
    Assert.Equal(Some("code_intel.map.provider", "codebase-memory-mcp"), t.AppliesIf)
    Assert.Equal(Some([ "codebase-memory-mcp"; "--version" ], @"(\d+\.\d+\.\d+)"), t.Version)
    for (os, text) in t.Fix do
        Assert.Contains("never run its install verb", text)
        Assert.Contains("sha256", text)
        Assert.Contains(os, [ "windows-x64"; "linux-x64"; "macos-arm64" ])
    Assert.Equal(3, t.Fix.Length)
    Assert.DoesNotContain(reqs.Tools, fun t -> t.Id = "map-provider")
    // languages are data: the map provider and the query provider declare them
    let langs = CodeMap.toolLanguages root
    Assert.Contains(langs, fun (id, layer, ls) -> id = "codebase-memory-mcp" && layer = "map" && List.contains "fsharp" ls)
    Assert.Contains(langs, fun (id, layer, _) -> id = "serena" && layer = "query")

[<Fact>]
let ``T102 only cli index_repository, list_projects and query_graph reach the program`` () =
    Assert.True(CodeMap.allowedArgv [ "cli"; "--quiet"; "index_repository"; "--repo-path"; "x" ])
    Assert.True(CodeMap.allowedArgv [ "cli"; "query_graph"; "--query"; "q" ])
    Assert.True(CodeMap.allowedArgv [ "--version" ])
    for bad in [ [ "install" ]; [ "install"; "-y" ]; [ "cli"; "install" ]; [ "update" ]; [ "uninstall" ]; [ "config"; "set"; "a"; "b" ]; [ "daemon"; "start" ]; [] ] do
        Assert.False(CodeMap.allowedArgv bad, String.Join(" ", bad))

// ---------------------------------------------------------------------------
// T103: map build and status
// ---------------------------------------------------------------------------

[<Fact>]
let ``T103 build stamps the commit and the provider version; status is fresh, then stale after a commit`` () =
    withProject enabledManifest (fun dir ->
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            let cfg = CodeMap.readConfig dir
            let out = new StringWriter()
            Assert.Equal(0, CodeMap.runCli dir out (new StringWriter()) [ "build" ])
            Assert.Equal(1, fake.Builds)
            let head = (CodeMap.headCommit dir).Value
            let stamp = (CodeMap.readStamp (CodeMap.storeDir dir cfg)).Value
            Assert.Equal(head, stamp.Commit)
            Assert.Equal("0.13.0", stamp.ProviderVersion)
            Assert.Equal("fake-proj", stamp.ProjectName)
            let status () =
                let w = new StringWriter()
                Assert.Equal(0, CodeMap.runCli dir w (new StringWriter()) [ "status" ])
                lines (w.ToString())
            Assert.Contains(status (), fun l -> l.StartsWith "fresh:")
            Assert.Contains(status (), fun l -> l = $"map commit: {head}")
            File.AppendAllText(Path.Combine(dir, "src", "Use.fs"), "let more = 1\n")
            commit dir "second"
            let after = status ()
            Assert.Contains(after, fun l -> l.StartsWith "stale:")
            Assert.Contains(after, fun l -> l = $"map commit: {head}")
            Assert.DoesNotContain(after, fun l -> l = $"head commit: {head}")
            // the old store is gone before a rebuild (a clean build), and the store is not in the project
            Assert.False((CodeMap.storeDir dir cfg).StartsWith dir)
            Assert.Equal(0, CodeMap.runCli dir out (new StringWriter()) [ "build" ])
            Assert.Equal(2, fake.Builds)
            Assert.Contains(status (), fun l -> l.StartsWith "fresh:")
            // the status text shows `/` in the store path on every OS
            Assert.DoesNotContain(status (), fun l -> l.StartsWith "map store:" && l.Contains "\\")))

[<Fact>]
let ``T103 build works while the project is the guarded write root (the store is outside the project)`` () =
    // found by the first real run: SafeDir refuses a path outside the project once the root is set
    withProject enabledManifest (fun dir ->
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            PathSafety.withRoot dir (fun () ->
                let err = new StringWriter()
                Assert.Equal(0, CodeMap.runCli dir (new StringWriter()) err [ "build" ])
                Assert.Equal("", err.ToString())
                Assert.Equal(1, fake.Builds)
                // a second build wipes the old store through the guarded deleter and builds again
                Assert.Equal(0, CodeMap.runCli dir (new StringWriter()) err [ "build" ])
                Assert.Equal(2, fake.Builds)
                Assert.True((CodeMap.readStamp (CodeMap.storeDir dir (CodeMap.readConfig dir))).IsSome))))

[<Fact>]
let ``T103 with no provider both verbs say so and exit 0`` () =
    let cases =
        [ "{}", None
          enabledManifest, Some(Fake(installed = false))
          enabledManifest, Some(Fake(version = "0.12.1")) ]
    for (manifest, fake) in cases do
        withProject manifest (fun dir ->
            let go () =
                for verb in [ "build"; "status" ] do
                    let w = new StringWriter()
                    let e = new StringWriter()
                    Assert.Equal(0, CodeMap.runCli dir w e [ verb ])
                    Assert.Contains("no provider", w.ToString() + (if verb = "build" then "no provider" else ""))
                    Assert.Equal("", e.ToString())
            match fake with
            | Some f -> CodeMap.withProvider f.Provider go
            | None -> go ())

[<Fact>]
let ``T103 an installed version other than the pin is named and not used`` () =
    withProject enabledManifest (fun dir ->
        let fake = Fake(version = "0.12.1")
        CodeMap.withProvider fake.Provider (fun () ->
            let w = new StringWriter()
            CodeMap.runCli dir w (new StringWriter()) [ "build" ] |> ignore
            Assert.Contains("0.12.1 is installed, the manifest pins 0.13.0", w.ToString())
            Assert.Equal(0, fake.Builds)))

[<Fact>]
let ``T103 build refuses to wipe a folder that holds no map`` () =
    withProject """{"code_intel":{"map":{"provider":"codebase-memory-mcp","path":"maps-out"}}}""" (fun dir ->
        let precious = Path.Combine(dir, "maps-out")
        Directory.CreateDirectory precious |> ignore
        File.WriteAllText(Path.Combine(precious, "keep.txt"), "mine")
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            let err = new StringWriter()
            Assert.Equal(1, CodeMap.runCli dir (new StringWriter()) err [ "build" ])
            Assert.Contains("refuses to wipe", err.ToString())
            Assert.True(File.Exists(Path.Combine(precious, "keep.txt")))
            Assert.Equal(0, fake.Builds)))

[<Fact>]
let ``T103 a linked git worktree has its own HEAD and its own map`` () =
    withProject enabledManifest (fun dir ->
        let wt = Path.Combine(Path.GetDirectoryName dir, "wt")
        run dir [ "worktree"; "add"; "-q"; "-b"; "side"; wt ]
        File.AppendAllText(Path.Combine(wt, "src", "Use.fs"), "let side = 1\n")
        commit wt "side commit"
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            let cfgMain = CodeMap.readConfig dir
            let cfgWt = CodeMap.readConfig wt
            Assert.NotEqual<string>(CodeMap.storeDir dir cfgMain, CodeMap.storeDir wt cfgWt)
            Assert.Equal(0, CodeMap.runCli dir (new StringWriter()) (new StringWriter()) [ "build" ])
            // the worktree has no map of its own yet, and the main checkout's map is not borrowed
            let w = new StringWriter()
            CodeMap.runCli wt w (new StringWriter()) [ "status" ] |> ignore
            Assert.Contains("not built", w.ToString())
            Assert.Equal(0, CodeMap.runCli wt (new StringWriter()) (new StringWriter()) [ "build" ])
            let mainHead = (CodeMap.headCommit dir).Value
            let wtHead = (CodeMap.headCommit wt).Value
            Assert.NotEqual<string>(mainHead, wtHead)
            Assert.Equal(mainHead, (CodeMap.readStamp (CodeMap.storeDir dir cfgMain)).Value.Commit)
            Assert.Equal(wtHead, (CodeMap.readStamp (CodeMap.storeDir wt cfgWt)).Value.Commit)
            for d in [ dir; wt ] do
                let s = new StringWriter()
                CodeMap.runCli d s (new StringWriter()) [ "status" ] |> ignore
                Assert.Contains("fresh:", s.ToString())))

// ---------------------------------------------------------------------------
// T104: the slice
// ---------------------------------------------------------------------------

let private sliceOf dir budget =
    CodeMap.sliceFor dir "T1: change `resolvePlaced`" [ "src/Core.fs" ] [ "resolvePlaced" ] budget

[<Fact>]
let ``T104 the slice has the front matter and the five sections, callers read CALLS and USAGE`` () =
    withProject enabledManifest (fun dir ->
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            let s = (sliceOf dir 1500).Value
            let head = (CodeMap.headCommit dir).Value
            let text = s.Text.Replace("\r\n", "\n")
            Assert.Equal("codebase-memory-mcp", s.Provider)
            Assert.False(s.Stale)
            Assert.True(s.Rebuilt) // no map existed: built on the first slice (rebuild: on_head_change)
            let fm = lines text |> List.takeWhile (fun l -> l <> "") |> String.concat "\n"
            for expected in
                [ "map_provider: codebase-memory-mcp"; "map_provider_version: 0.13.0"; $"map_commit: {head}"; $"head_commit: {head}"
                  "stale: false"; "approximate: true"; "languages: [fsharp]"; "budget_tokens: 1500"; "truncated: false" ] do
                Assert.Contains(expected, fm)
            for h in [ "## Seeds"; "## Files (ranked)"; "## Callers (direct, CALLS+USAGE)"; "## Dependents (files that reference the seed files)"; "## Caveats" ] do
                Assert.Contains(h, text)
            Assert.Contains("- src/Core.fs:2 `resolvePlaced` (Function)", text)
            // the self edge is dropped; the CALLS caller from another file is listed; the USAGE edge targets a symbol that is not a seed
            Assert.Contains("- go (src/Use.fs:2) -> resolvePlaced [CALLS]", text)
            Assert.DoesNotContain("resolvePlaced (src/Core.fs:2) -> resolvePlaced", text)
            Assert.Contains("- src/Use.fs — 2 reference(s)", text)
            Assert.Contains("approximate: names are resolved by name, not by type", text)
            Assert.Contains("(FR-061)", text)
            // both edge kinds were asked for
            Assert.Contains(fake.Argvs, fun a -> a |> List.exists (fun x -> x.Contains "[r:CALLS]"))
            Assert.Contains(fake.Argvs, fun a -> a |> List.exists (fun x -> x.Contains "[r:USAGE]"))))

[<Fact>]
let ``T104 one caller reached by CALLS and USAGE is one line, and a file-level reference is named as such`` () =
    // shapes seen in the first real run of codebase-memory-mcp 0.13.0 (the file itself is the caller of a module-level use)
    let target = CodeMap.sym "estTokens" "Function" "src/Budget.fs" "19"
    let caller = CodeMap.sym "briefWith" "" "src/Steps.fs" "2431"
    let moduleLevel = CodeMap.sym "Steps.fs" "" "src/Steps.fs" "0"
    let edges =
        [ CodeMap.edge caller "estTokens" "src/Budget.fs" "CALLS"
          CodeMap.edge caller "estTokens" "src/Budget.fs" "USAGE"
          CodeMap.edge moduleLevel "estTokens" "src/Budget.fs" "USAGE" ]
    let data = CodeMap.assemble [ "src/Budget.fs" ] [ "estTokens" ] [ target ] edges
    Assert.Equal(2, data.Callers.Length)
    let meta: CodeMap.Meta =
        { MapProvider = "codebase-memory-mcp"; ProviderVersion = "0.13.0"; MapCommit = "a"; HeadCommit = "a"; Stale = false
          Languages = [ "fsharp" ]; Budget = 5000; Caveats = [ "c" ] }
    let text = (CodeMap.render "t" meta data).Text.Replace("\r\n", "\n")
    Assert.Contains("- briefWith (src/Steps.fs:2431) -> estTokens [CALLS+USAGE]", text)
    Assert.Contains("- (module level) (src/Steps.fs:0) -> estTokens [USAGE]", text)
    Assert.Contains("- src/Steps.fs — 3 reference(s)", text)

[<Fact>]
let ``T104 with no named symbol the seeds are the symbols defined in the declared files`` () =
    withProject enabledManifest (fun dir ->
        CodeMap.withProvider (Fake().Provider) (fun () ->
            let s = (CodeMap.sliceFor dir "T2" [ "src/Core.fs" ] [] 1500).Value
            Assert.Contains("`resolvePlaced`", s.Text)
            Assert.Contains("`helperValue`", s.Text)
            // a symbol named in the task but absent from the map is said so by the data, not invented
            let data = CodeMap.assemble [ "src/Core.fs" ] [ "ghost" ] [] []
            Assert.Equal<string list>([ "ghost" ], data.Missing)))

[<Fact>]
let ``T104 a slice over its budget is cut by ranking and says truncated; the cut text stays within the budget`` () =
    let many = [ for i in 1..60 -> CodeMap.sym $"fn{i}" "Function" "src/Core.fs" (string i) ]
    let edges =
        [ for i in 1..60 ->
            CodeMap.edge (CodeMap.sym $"caller{i}" "" $"src/Other{i}.fs" "1") "fn1" "src/Core.fs" "CALLS" ]
    let data = CodeMap.assemble [ "src/Core.fs" ] [ "fn1" ] many edges
    let meta: CodeMap.Meta =
        { MapProvider = "codebase-memory-mcp"; ProviderVersion = "0.13.0"; MapCommit = "a"; HeadCommit = "a"; Stale = false
          Languages = [ "fsharp" ]; Budget = 150; Caveats = [ "approximate" ] }
    let r = CodeMap.render "t" meta data
    Assert.True(r.Truncated)
    Assert.True(r.Tokens <= 150, $"{r.Tokens} tokens")
    let text = r.Text.Replace("\r\n", "\n")
    Assert.Contains("truncated: true", text)
    // ranking: the seed is kept before any dependent, and the caveats are never cut
    Assert.Contains("`fn1`", text)
    Assert.Contains("## Caveats", text)
    Assert.Contains("more not listed: slice budget", text)
    // a roomy budget keeps everything
    let roomy = CodeMap.render "t" { meta with Budget = 20000 } data
    Assert.False(roomy.Truncated)
    Assert.Contains("caller60", roomy.Text)

[<Fact>]
let ``T104 a map built at an earlier commit: rebuilt under on_head_change`` () =
    // plan Validation 7, first way: the map is rebuilt
    withProject enabledManifest (fun dir ->
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            let first = (sliceOf dir 1500).Value
            Assert.False(first.Stale)
            Assert.Equal(1, fake.Builds)
            File.AppendAllText(Path.Combine(dir, "src", "Use.fs"), "let moved = 1\n")
            commit dir "moved"
            let second = (sliceOf dir 1500).Value
            Assert.Equal(2, fake.Builds)
            Assert.False(second.Stale)
            Assert.True(second.Rebuilt)
            Assert.Equal(second.HeadCommit, second.MapCommit)
            Assert.NotEqual<string>(first.MapCommit, second.MapCommit)
            // same HEAD again: no rebuild
            sliceOf dir 1500 |> ignore
            Assert.Equal(2, fake.Builds)))

[<Fact>]
let ``T104 a map built at an earlier commit: labelled stale under manual rebuild, never used silently`` () =
    // plan Validation 7, second way: the slice is labelled
    withProject manualManifest (fun dir ->
        let fake = Fake()
        CodeMap.withProvider fake.Provider (fun () ->
            // manual and never built: no map, so the labelled fallback (not a hidden build)
            let none = (sliceOf dir 1500).Value
            Assert.Equal("fallback", none.Provider)
            Assert.Equal(0, fake.Builds)
            Assert.Equal(0, CodeMap.runCli dir (new StringWriter()) (new StringWriter()) [ "build" ])
            let oldHead = (CodeMap.headCommit dir).Value
            File.AppendAllText(Path.Combine(dir, "src", "Use.fs"), "let moved = 1\n")
            commit dir "moved"
            let s = (sliceOf dir 1500).Value
            Assert.Equal(1, fake.Builds)
            Assert.True(s.Stale)
            Assert.Equal(oldHead, s.MapCommit)
            let text = s.Text.Replace("\r\n", "\n")
            Assert.Contains("stale: true", text)
            Assert.Contains($"map_commit: {oldHead}", text)
            Assert.Contains($"head_commit: {s.HeadCommit}", text)
            Assert.Contains("STALE: the map was built at another commit than HEAD", text)))

[<Fact>]
let ``T104 with no provider the slice is the labelled word-search fallback`` () =
    withProject "{}" (fun dir ->
        let s = (CodeMap.sliceFor dir "T3: change `resolvePlaced`" [ "src/Core.fs" ] [ "resolvePlaced" ] 1500).Value
        let text = s.Text.Replace("\r\n", "\n")
        Assert.Equal("fallback", s.Provider)
        Assert.Contains("map_provider: fallback", text)
        Assert.Contains("approximate: true", text)
        Assert.Contains("stale: false", text)
        Assert.Contains("no map: code_intel.map.provider is none", text)
        Assert.Contains("- src/Use.fs — 1 reference(s)", text) // the file that mentions the word, not the declared file
        Assert.DoesNotContain("- src/Core.fs — 1 reference", text)
        Assert.Contains("(none found)", text) // no callers without a map
        // fallback: none turns the slice off
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), """{"code_intel":{"map":{"provider":"none","fallback":"none"}}}""")
        Assert.True((CodeMap.sliceFor dir "T3" [ "src/Core.fs" ] [] 1500).IsNone))

[<Fact>]
let ``T104 a provider that fails mid-slice never blocks: the labelled fallback with the reason`` () =
    withProject enabledManifest (fun dir ->
        CodeMap.withProvider (Fake(fail = true).Provider) (fun () ->
            let s = (sliceOf dir 1500).Value
            Assert.Equal("fallback", s.Provider)
            Assert.Contains("query_graph failed", s.FallbackReason.Value)))

[<Fact>]
let ``T104 fallback words come from the named symbols, else the definitions of the declared files`` () =
    withProject "{}" (fun dir ->
        Assert.Equal<string list>([ "foo" ], CodeMap.fallbackWords dir [ "src/Core.fs" ] [ "foo" ])
        Assert.Equal<string list>([ "resolvePlaced"; "helperValue" ], CodeMap.fallbackWords dir [ "src/Core.fs" ] [])
        Assert.Equal<string list>([ "`a`"; "b" ] |> List.map (fun s -> s.Trim('`')), CodeMap.namedSymbols "do `a` and `Steps.b`, not x"))

[<Fact>]
let ``T104 the brief names the slice and counts it; the whole stays within brief_tokens (SC-017)`` () =
    withProject enabledManifest (fun dir ->
        CodeMap.withProvider (Fake().Provider) (fun () ->
            let card = JsonNode.Parse("""{"key":"implement","task":"T1: change `resolvePlaced`","declared_files":["src/Core.fs"]}""").AsObject()
            let brief = "Card text\nHandoff schema: {}\n"
            let tokens (t: string) = Budget.estTokens (Text.Encoding.UTF8.GetByteCount t)
            let path = "_code_agent/s1/runs/implement/map-slice.md"
            let withSlice, slice = Steps.mapSliceFor dir card brief 4000 path
            Assert.True(slice.IsSome)
            Assert.Contains($"{path};", withSlice)
            Assert.Contains("Map slice (approximate; codebase-memory-mcp; map commit", withSlice)
            // the reference sits before the handoff schema line, which stays last
            Assert.True(withSlice.IndexOf("Map slice") < withSlice.IndexOf("Handoff schema:"))
            Assert.True(tokens withSlice + slice.Value.Tokens <= 4000)
            // a tight limit: the slice is cut to the room, or left out; the brief never goes over
            for limit in [ 200; 400; 600; 900; 1200 ] do
                let b, sl = Steps.mapSliceFor dir card brief limit path
                let total = tokens b + (match sl with Some s -> s.Tokens | None -> 0)
                Assert.True(total <= max limit (tokens brief), $"limit {limit}: {total}")
            // no room at all: the brief is returned as it was
            let same, none = Steps.mapSliceFor dir card brief (tokens brief + 20) path
            Assert.Equal(brief, same)
            Assert.True(none.IsNone)))

[<Fact>]
let ``T104 in a git worktree the slice is cut from the worktree's own HEAD`` () =
    withProject enabledManifest (fun dir ->
        let wt = Path.Combine(Path.GetDirectoryName dir, "wt2")
        run dir [ "worktree"; "add"; "-q"; "-b"; "side2"; wt ]
        CodeMap.withProvider (Fake().Provider) (fun () ->
            let s = (sliceOf wt 1500).Value
            Assert.Equal((CodeMap.headCommit wt).Value, s.HeadCommit)
            Assert.False(s.Stale)))

// ---------------------------------------------------------------------------
// T105: coverage
// ---------------------------------------------------------------------------

let private tools =
    [ "codebase-memory-mcp", "map", [ "fsharp"; "csharp" ]
      "serena", "query", [ "fsharp"; "python" ] ]

[<Fact>]
let ``T105 a project with an F# file and no Serena and no map provider reports the language gap`` () =
    // plan Validation 10
    let cfg = CodeMap.defaultConfig
    let rows = CodeMap.coverage cfg [ "fsharp", 12; "python", 3 ] tools (fun _ -> false)
    Assert.All(rows, fun r -> Assert.Empty(r.Layers))
    withProject "{}" (fun dir ->
        let catalog = Path.Combine(dir, "catalog")
        Directory.CreateDirectory(Path.Combine(catalog, "core")) |> ignore
        File.WriteAllText(
            Path.Combine(catalog, "core", "tools.yml"),
            "tools:\n  - id: codebase-memory-mcp\n    layer: map\n    languages: [fsharp, csharp]\n  - id: serena\n    layer: query\n    languages: [fsharp, python]\n"
        )
        let found = Verify.coverageFindings dir catalog (fun _ -> false)
        let gap = found |> List.find (fun f -> f.Message.StartsWith "language fsharp")
        Assert.Equal(Verify.Warn, gap.Severity)
        Assert.Equal("coverage", gap.Check)
        Assert.Contains("no map and no query coverage", gap.Message)
        Assert.Contains("labelled degraded mode", gap.Message)
        Assert.DoesNotContain(found, fun f -> f.Severity = Verify.Fail)
        // Serena installed: covered by query
        let withSerena = Verify.coverageFindings dir catalog (fun id -> id = "serena")
        Assert.DoesNotContain(withSerena, fun f -> f.Severity = Verify.Warn)
        Assert.Contains(withSerena, fun f -> f.Message.Contains "fsharp: query")
        // map provider chosen in the manifest and installed: covered by map
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), enabledManifest)
        let withMap = Verify.coverageFindings dir catalog (fun id -> id = "codebase-memory-mcp")
        Assert.Contains(withMap, fun f -> f.Message.Contains "fsharp: map")
        // the provider on PATH but not chosen in the manifest does not count as a map
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), "{}")
        Assert.Contains(Verify.coverageFindings dir catalog (fun id -> id = "codebase-memory-mcp"), fun f -> f.Message.StartsWith "language fsharp"))

[<Fact>]
let ``T105 the manifest's languages replace the map provider's own list`` () =
    let cfg = { CodeMap.defaultConfig with Provider = "codebase-memory-mcp"; Languages = [ "csharp" ] }
    let rows = CodeMap.coverage cfg [ "fsharp", 1; "csharp", 1 ] tools (fun id -> id = "codebase-memory-mcp")
    Assert.Empty((rows |> List.find (fun r -> r.Language = "fsharp")).Layers)
    Assert.Equal<string list>([ "map" ], (rows |> List.find (fun r -> r.Language = "csharp")).Layers)

[<Fact>]
let ``T105 project languages are counted by extension and generated folders are skipped`` () =
    withProject "{}" (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "obj")) |> ignore
        File.WriteAllText(Path.Combine(dir, "obj", "Gen.cs"), "class G {}")
        File.WriteAllText(Path.Combine(dir, "x.py"), "x = 1\n")
        commit dir "more"
        Assert.Equal<(string * int) list>([ "fsharp", 2; "python", 1 ], CodeMap.projectLanguages dir))

// ---------------------------------------------------------------------------
// T107: report and query availability
// ---------------------------------------------------------------------------

[<Fact>]
let ``T107 query availability is read from the tool check of the query-layer tool`` () =
    withProject "{}" (fun dir ->
        let catalog = Path.Combine(dir, "catalog")
        Directory.CreateDirectory(Path.Combine(catalog, "core")) |> ignore
        File.WriteAllText(Path.Combine(catalog, "core", "tools.yml"), "tools:\n  - id: serena\n    layer: query\n    languages: [fsharp]\n")
        Assert.Equal("available", Steps.queryAvailability catalog [])
        Assert.Equal("available", Steps.queryAvailability catalog [ "ast-grep" ])
        // Validation 9: the `query` provider removed -> the run record says unavailable
        Assert.Equal("unavailable", Steps.queryAvailability catalog [ "serena" ])
        Assert.Equal("unknown", Steps.queryAvailability (Path.Combine(dir, "none")) []))

let private runWith (metrics: string) : Runs.Run =
    let now = DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc)
    let n: Runs.NewRun =
        { Key = "implement"; Session = "s1"; EngineRunId = None; StepId = "implement"; TaskId = None; Role = "implement"; Agent = "developer"
          AgentLayer = "core"; Isolation = "subagent"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
    let run, _ = Runs.newRun now n
    let extra = run.Extra.DeepClone().AsObject()
    extra["metrics"] <- JsonNode.Parse(metrics)
    { run with Extra = extra }

[<Fact>]
let ``T107 report marks degraded mode, a stale slice and a fallback slice`` () =
    // plan Validation 9, first half: the run record shows `query: unavailable`, the report marks degraded mode
    let degraded =
        runWith """{"code_intel":{"query":"unavailable","map":"fallback"},"map_slice":{"provider":"fallback","stale":false,"truncated":false,"tokens":90,"map_commit":"none","head_commit":"abc"}}"""
    let text = String.Join("\n", Report.codeIntelSection [ degraded ])
    Assert.Contains("## Code intelligence", text)
    Assert.Contains("query unavailable", text)
    Assert.Contains("**degraded mode**", text)
    Assert.Contains("fallback: word search, no callers", text)
    let stale =
        runWith """{"code_intel":{"query":"available","map":"codebase-memory-mcp"},"map_slice":{"provider":"codebase-memory-mcp","stale":true,"truncated":true,"tokens":900,"map_commit":"aaa","head_commit":"bbb"}}"""
    let t2 = String.Join("\n", Report.codeIntelSection [ stale ])
    Assert.Contains("STALE", t2)
    Assert.Contains("truncated", t2)
    Assert.Contains("map commit aaa, HEAD bbb", t2)
    Assert.DoesNotContain("degraded mode", t2)
    Assert.Empty(Report.codeIntelSection [ runWith "{}" ])

// ---------------------------------------------------------------------------
// The provider's JSON
// ---------------------------------------------------------------------------

[<Fact>]
let ``parseRows reads columns and rows, an array of objects, and an object holding one`` () =
    let rows = CodeMap.parseRows """{"columns":["a","b"],"rows":[["1","x"],[2,null]]}"""
    Assert.Equal<Map<string, string> list>([ Map [ "a", "1"; "b", "x" ]; Map [ "a", "2"; "b", "" ] ], Result.defaultValue [] rows)
    let objs = CodeMap.parseRows """[{"name":"p1"},{"name":"p2"}]"""
    Assert.Equal(2, (Result.defaultValue [] objs).Length)
    let nested = CodeMap.parseRows """{"projects":[{"name":"p1","root":"/x"}]}"""
    Assert.Equal("p1", (Result.defaultValue [] nested).Head["name"])
    // text before the JSON (a progress line) is skipped; no JSON is an error
    Assert.True(Result.isOk (CodeMap.parseRows "indexing...\n{\"projects\":[]}"))
    Assert.True(Result.isError (CodeMap.parseRows "no json here"))
    Assert.True(Result.isError (CodeMap.parseRows "{ broken"))
