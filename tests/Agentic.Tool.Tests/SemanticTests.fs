module Agentic.Tool.Tests.SemanticTests

// Spec 014 plan item 2 and spec 016 T024: the optional semantic layer. No test needs a real provider: both are fake
// records whose answers are SYNTHETIC (shaped from each provider's documented JSON), not recorded from the real binaries;
// the real shapes were checked by hand (tasks.md, "Increment E3"). Temp git projects are removed with TestHelpers.deleteTree.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private git (cwd: string) (args: string list) =
    match Tools.resolveExecutable "git" with
    | Some g ->
        let r = Tools.runArgv g args cwd 30_000
        if r.ExitCode <> Some 0 then failwith $"git {String.Join(' ', args)} failed: {r.Output}"
    | None -> failwith "git is not installed"

let private commit (dir: string) (msg: string) =
    git dir [ "add"; "-A" ]
    git dir [ "-c"; "user.name=t"; "-c"; "user.email=t@example.test"; "-c"; "commit.gpgsign=false"; "commit"; "-q"; "-m"; msg ]

let private manifestWith (provider: string) =
    $"""{{"code_intel":{{"semantic":{{"provider":"{provider}"}}}}}}"""

/// The project of the running test: the fake provider writes its index there (as the real one does).
let private currentProject = new Threading.AsyncLocal<string>()

let private withProject (manifest: string) (f: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-sem-" + Guid.NewGuid().ToString("N"))
    let dir = Path.Combine(root, "proj")
    Directory.CreateDirectory(Path.Combine(dir, "src")) |> ignore
    try
        git dir [ "init"; "-q" ]
        File.WriteAllText(Path.Combine(dir, "pipeline.manifest.json"), manifest)
        File.WriteAllText(Path.Combine(dir, "src", "Billing.fs"), "module Billing\nlet renderInvoicePdf x = x\nlet other = 1\n")
        File.WriteAllText(Path.Combine(dir, "src", "Mail.fs"), "module Mail\nlet sendReceipt x = x\n")
        commit dir "first"
        currentProject.Value <- dir
        Registry.withStateDirectory (Path.Combine(root, "userstate")) (fun () -> f dir)
    finally
        deleteTree root

let private codesearchJson = """{"query":"q","results":[{"path":"src/Billing.fs","start_line":2,"end_line":2,"score":0.81},{"path":"src/Mail.fs","start_line":2,"score":0.5},{"path":"../outside.fs","start_line":1,"score":0.4}]}"""

let private mcpWrap (inner: string) =
    let content = JsonObject()
    content["type"] <- JsonValue.Create "text"
    content["text"] <- JsonValue.Create inner
    let arr = JsonArray()
    arr.Add content
    let result = JsonObject()
    result["content"] <- arr
    let resp = JsonObject()
    resp["jsonrpc"] <- JsonValue.Create "2.0"
    resp["id"] <- JsonValue.Create 2
    resp["result"] <- result
    "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n" + resp.ToJsonString() + "\n"

let private mcpAnswer =
    mcpWrap """{"results":[{"filePath":"src/Billing.fs","startLine":2,"endLine":3,"similarityScore":0.92},{"filePath":"src/Mail.fs","startLine":2,"endLine":2,"similarityScore":0.61}],"totalResults":2}"""

let private iso (t: DateTimeOffset) = t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")

/// Shaped from the real `list_codebases` of mcp-codebase-search 0.1.15 (name, path, chunkCount, lastIngested, lastModified, status).
let private listAnswer (codebases: (string * string * string) list) =
    let items =
        codebases
        |> List.map (fun (name, path, ingested) ->
            let ts = if ingested = "" then "" else $""","lastIngested":"{ingested}","lastModified":"{ingested}" """
            $"""{{"name":"{name}","path":{System.Text.Json.JsonSerializer.Serialize path},"chunkCount":12,"fileCount":2,"status":"active"{ts}}}""")
    mcpWrap ("""{"codebases":[""" + String.Join(",", items) + "]}")

/// What the real codesearch keeps in `.codesearch.db/metadata.json` (seen on a real index: indexed_at, model_name, partial).
let private writeDb (dir: string) (at: DateTimeOffset) (partial: bool) =
    let db = Path.Combine(dir, ".codesearch.db")
    Directory.CreateDirectory db |> ignore
    let p = if partial then "true" else "false"
    File.WriteAllText(Path.Combine(db, "metadata.json"), $"""{{"dimensions":384,"indexed_at":"{at.ToString("o")}","model_name":"sentence-transformers/all-MiniLM-L6-v2 (quantized)","partial":{p},"total_chunks":3}}""")

/// A fake provider. `Calls` keeps (argv, stdin) of every call that passed the guard, `Refused` the others.
type private Fake(name: string, ?installed: bool, ?searchFails: bool) =
    member val Calls: (string list * string option) list = [] with get, set
    member val Refused: string list list = [] with get, set
    /// What `list_codebases` returns: (name, path, lastIngested iso or ""). An ingest adds or refreshes the entry.
    member val Codebases: (string * string * string) list = [] with get, set
    member val ListFails = false with get, set
    member val StatsNoDb = false with get, set
    member this.Provider: Semantic.Provider =
        { Name = name
          Installed = defaultArg installed true
          Version = fun () -> Some(if name = "codesearch" then "1.7.9" else "0.1.19")
          Run =
            fun argv stdin _ ->
                if not (Semantic.allowedArgv name argv stdin) then
                    this.Refused <- this.Refused @ [ argv ]
                    None, ""
                else
                    this.Calls <- this.Calls @ [ argv, stdin ]
                    match argv with
                    | [ "codesearch"; "-q"; "stats" ] -> Some 0, (if this.StatsNoDb then "No database found!\n" else "Database Statistics\nIndexed: Yes\n")
                    | [ "codesearch"; "-q"; "index"; "." ] ->
                        if not (isNull currentProject.Value) then writeDb currentProject.Value (DateTimeOffset.UtcNow.AddMinutes 1.0) false
                        Some 0, "Codesearch Indexer\n Project: x\n Model: sentence-transformers/all-MiniLM-L6-v2 (quantized) (384 dims)\nDone\n"
                    | "codesearch" :: _ :: "search" :: _ -> if defaultArg searchFails false then Some 1, "" else Some 0, codesearchJson
                    | "mcp-codebase-ingest" :: _ :: path :: _ :: n :: _ ->
                        this.Codebases <- (this.Codebases |> List.filter (fun (x, _, _) -> x <> n)) @ [ n, path, iso (DateTimeOffset.UtcNow.AddMinutes 1.0) ]
                        Some 0, "Ingested 2 files\n"
                    | [ "mcp-codebase-search" ] when (match stdin with Some t -> t.Contains "list_codebases" | None -> false) ->
                        if this.ListFails then Some 1, "" else Some 0, listAnswer this.Codebases
                    | [ "mcp-codebase-search" ] -> Some 0, mcpAnswer
                    | _ -> Some 0, "" }

let private runCli (dir: string) (args: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = Semantic.runCli dir o e args
    code, o.ToString().Replace("\r\n", "\n"), e.ToString().Replace("\r\n", "\n")

// ---------------------------------------------------------------------------
// Manifest key and guard
// ---------------------------------------------------------------------------

[<Fact>]
let ``the default is none and a bad value is reported`` () =
    withProject "{}" (fun dir ->
        Assert.Equal("none", (Semantic.readConfig dir).Provider)
        let _, out, _ = runCli dir [ "status" ]
        Assert.Contains("semantic: none (default)", out))
    withProject (manifestWith "faiss") (fun dir ->
        let cfg, problems = Semantic.readConfigChecked dir
        Assert.Equal("none", cfg.Provider)
        Assert.Contains("allowed: none | codesearch | mcp-codebase-search", String.Join("\n", problems)))

[<Fact>]
let ``use sets the manifest key and keeps the other keys`` () =
    withProject """{"code_intel":{"map":{"provider":"none"}},"x":1}""" (fun dir ->
        let code, out, _ = runCli dir [ "use"; "mcp-codebase-search" ]
        Assert.Equal(0, code)
        Assert.Contains("mcp-codebase-search", out)
        Assert.Equal("mcp-codebase-search", (Semantic.readConfig dir).Provider)
        Assert.Contains("\"x\": 1", File.ReadAllText(Path.Combine(dir, "pipeline.manifest.json")))
        let bad, _, err = runCli dir [ "use"; "faiss" ]
        Assert.Equal(1, bad)
        Assert.Contains("unknown provider", err))

[<Fact>]
let ``the argv guard allows the fixed calls and refuses install, config, serve and model verbs`` () =
    let ok p argv stdin = Semantic.allowedArgv p argv stdin
    Assert.True(ok "codesearch" [ "codesearch"; "--version" ] None)
    Assert.True(ok "codesearch" [ "codesearch"; "-q"; "index"; "." ] None)
    Assert.True(ok "codesearch" [ "codesearch"; "-q"; "search"; "--json"; "--max-results"; "5"; "--create-index=false"; "--"; "where is x" ] None)
    for bad in
        [ [ "codesearch"; "setup" ]
          [ "codesearch"; "-q"; "serve" ]
          [ "codesearch"; "mcp" ]
          [ "codesearch"; "-q"; "clear" ]
          [ "codesearch"; "hooks"; "install" ]
          [ "codesearch"; "-q"; "index"; "list" ]
          [ "codesearch"; "--model"; "jina-code"; "-q"; "index"; "." ]
          [ "codesearch"; "-q"; "search"; "--json"; "--max-results"; "5"; "--store"; "x"; "--"; "q" ]
          [ "codesearch"; "-q"; "search"; "--json"; "--max-results"; "five"; "--create-index=false"; "--"; "q" ]
          [ "npm"; "install"; "-g"; "@teknologika/mcp-codebase-search" ]
          [ "sh"; "-c"; "codesearch index ." ] ] do
        Assert.False(ok "codesearch" bad None, String.Join(" ", bad))
    Assert.True(ok "mcp-codebase-search" [ "mcp-codebase-ingest"; "--path"; "/p"; "--name"; "proj-1a2b3c4d" ] None)
    Assert.True(ok "mcp-codebase-search" [ "mcp-codebase-ingest"; "--path"; "/p"; "--name"; "proj-1a2b3c4d"; "--rescan" ] None)
    Assert.False(ok "mcp-codebase-search" [ "mcp-codebase-ingest"; "--path"; "/p"; "--name"; "Bad Name" ] None)
    Assert.False(ok "mcp-codebase-search" [ "mcp-codebase-ingest"; "--path"; "--no-gitignore"; "--name"; "x" ] None)
    Assert.False(ok "mcp-codebase-search" [ "mcp-codebase-manager" ] None)
    // the stdio server only with a handshake and read-only calls
    let call name = $"""{{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{{"name":"{name}","arguments":{{}}}}}}"""
    Assert.False(ok "mcp-codebase-search" [ "mcp-codebase-search" ] None)
    Assert.True(ok "mcp-codebase-search" [ "mcp-codebase-search" ] (Some(call "search_codebases" + "\n")))
    Assert.False(ok "mcp-codebase-search" [ "mcp-codebase-search" ] (Some(call "delete_codebase" + "\n")))
    Assert.False(ok "mcp-codebase-search" [ "mcp-codebase-search" ] (Some "not json\n"))
    // another provider's verbs never pass under this provider's name
    Assert.False(ok "mcp-codebase-search" [ "codesearch"; "-q"; "index"; "." ] None)

// ---------------------------------------------------------------------------
// Build, status, stale
// ---------------------------------------------------------------------------

[<Fact>]
let ``codesearch build records the model, ignores the index and goes stale after a commit`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        Semantic.withProvider fake.Provider (fun () ->
            let code, out, _ = runCli dir [ "build" ]
            Assert.Equal(0, code)
            Assert.Contains("built at", out)
            Assert.Contains("sentence-transformers/all-MiniLM-L6-v2 (quantized)", out)
            Assert.Equal<string list list>([ [ "codesearch"; "-q"; "index"; "." ] ], fake.Calls |> List.map fst |> List.filter (fun a -> a.Length = 4))
            // git ignores the index (the project's .gitignore, or a rule the machine already has: never committed either way)
            let ignored = Tools.runArgv (Tools.resolveExecutable "git").Value [ "check-ignore"; "-q"; "--no-index"; "--"; ".codesearch.db/x" ] dir 10_000
            Assert.Equal(Some 0, ignored.ExitCode)
            Assert.Contains(".codesearch.db/", Apply.ignoreEntries)
            let _, s1, _ = runCli dir [ "status" ]
            Assert.Contains("semantic model: sentence-transformers/all-MiniLM-L6-v2 (quantized)", s1)
            Assert.Contains("semantic index: fresh", s1)
            Assert.Contains("reins stamp: built at HEAD", s1)
            File.WriteAllText(Path.Combine(dir, "src", "New.fs"), "module New\n")
            commit dir "second"
            // the fake stamps its index a minute ahead (robust against whole-second commit times): put the provider's time before the commit
            writeDb dir (DateTimeOffset.UtcNow.AddHours -1.0) false
            let _, s2, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: stale", s2)
            Assert.Empty(fake.Refused)))

[<Fact>]
let ``mcp-codebase-search build uses ingest with a worktree name, rescans, and says the model is not reported`` () =
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        Semantic.withProvider fake.Provider (fun () ->
            Assert.Equal(0, (let c, _, _ = runCli dir [ "build" ] in c))
            Assert.Equal(0, (let c, _, _ = runCli dir [ "build" ] in c))
            let ingests = fake.Calls |> List.map fst |> List.filter (fun a -> a.Head = "mcp-codebase-ingest")
            Assert.Equal(2, ingests.Length)
            Assert.DoesNotContain("--rescan", ingests[0])
            Assert.Contains("--rescan", ingests[1])
            Assert.Equal(Semantic.indexName dir, ingests[0][4])
            Assert.False(File.Exists(Path.Combine(dir, ".gitignore")), "the store is outside the project: no gitignore line needed")
            let _, s, _ = runCli dir [ "status" ]
            Assert.Contains("not reported by the provider (default model)", s)
            Assert.Empty(fake.Refused)))

[<Fact>]
let ``no provider chosen, absent binary, never built: said plainly, exit 0`` () =
    withProject "{}" (fun dir ->
        let c, o, _ = runCli dir [ "build" ]
        Assert.Equal(0, c)
        Assert.Contains("nothing built", o))
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch", installed = false)).Provider (fun () ->
            let _, b, _ = runCli dir [ "build" ]
            Assert.Contains("not installed", b)
            let _, s, _ = runCli dir [ "status" ]
            Assert.Contains("DEGRADED", s)))
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch")).Provider (fun () ->
            let _, s, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: absent", s)))

// ---------------------------------------------------------------------------
// Search parsing
// ---------------------------------------------------------------------------

[<Fact>]
let ``codesearch json is parsed, a path outside the project is dropped`` () =
    withProject "{}" (fun dir ->
        match Semantic.parseHits dir codesearchJson with
        | Ok hits ->
            Assert.Equal(2, hits.Length)
            Assert.Equal("src/Billing.fs", hits[0].Path)
            Assert.Equal(2, hits[0].Line)
            Assert.Equal(Some 0.81, hits[0].Score)
        | Error e -> failwith e)

[<Fact>]
let ``an absolute path inside the project becomes relative`` () =
    withProject "{}" (fun dir ->
        let abs = Path.Combine(dir, "src", "Billing.fs").Replace('\\', '/')
        match Semantic.parseHits dir ("[{\"file\":\"" + abs + "\",\"line\":3}]") with
        | Ok [ h ] -> Assert.Equal("src/Billing.fs", h.Path)
        | other -> failwith $"{other}")

[<Fact>]
let ``the mcp answer is read out of the json-rpc response`` () =
    withProject "{}" (fun dir ->
        match Semantic.parseHits dir mcpAnswer with
        | Ok hits ->
            Assert.Equal(2, hits.Length)
            Assert.Equal(3, hits[0].EndLine)
            Assert.Equal(Some 0.92, hits[0].Score)
        | Error e -> failwith e
        Assert.True((Semantic.parseHits dir "no json here" |> Result.isError)))

[<Fact>]
let ``search through the cli prints labelled leads and json, with each provider's argv`` () =
    for provider in [ "codesearch"; "mcp-codebase-search" ] do
        withProject (manifestWith provider) (fun dir ->
            let fake = Fake(provider)
            Semantic.withProvider fake.Provider (fun () ->
                runCli dir [ "build" ] |> ignore
                let code, out, _ = runCli dir [ "search"; "render"; "invoice"; "pdf"; "--limit"; "1" ]
                Assert.Equal(0, code)
                Assert.Contains("leads only", out)
                Assert.Contains("[semantic] src/Billing.fs:2", out)
                Assert.DoesNotContain("src/Mail.fs", out)
                let _, json, _ = runCli dir [ "search"; "invoice"; "--json" ]
                let o = JsonNode.Parse(json) :?> JsonObject
                Assert.True(o["lead_only"].GetValue<bool>())
                let hits = o["hits"] :?> JsonArray
                let first = (hits.Item 0).AsObject().Item("path").ToString()
                Assert.Equal("src/Billing.fs", first)
                let searches = fake.Calls |> List.filter (fun (a, _) -> a.Head <> "mcp-codebase-ingest" && not (a |> List.contains "index"))
                Assert.NotEmpty searches
                if provider = "codesearch" then
                    Assert.Contains("--create-index=false", fst searches.Head)
                    Assert.Equal("render invoice pdf", List.last (fst searches.Head))
                else
                    Assert.Contains("search_codebases", (snd searches.Head).Value)
                Assert.Empty(fake.Refused)))

[<Fact>]
let ``search with no index or no provider builds nothing and says so`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        Semantic.withProvider fake.Provider (fun () ->
            let _, o, _ = runCli dir [ "search"; "invoice" ]
            Assert.Contains("not built", o)
            Assert.Empty fake.Calls))
    withProject "{}" (fun dir ->
        let _, o, _ = runCli dir [ "search"; "invoice" ]
        Assert.Contains("none", o)
        Assert.Equal(2, (let c, _, _ = runCli dir [ "search" ] in c)))

// ---------------------------------------------------------------------------
// Leads in the brief
// ---------------------------------------------------------------------------

let private plain (path: string) (symbol: string) : CodeMap.Candidate =
    { Path = path; Symbol = symbol; Kind = "definition"; Line = "1"; Why = "name matches invoice" }

let private emptySet (items: CodeMap.Candidate list) : CodeMap.CandidateSet =
    { Provider = "fallback"; Terms = [ "invoice" ]; Items = items; Found = items.Length; Note = None }

[<Fact>]
let ``fresh leads are merged after the full-text candidates, labelled, within the max`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch")).Provider (fun () ->
            runCli dir [ "build" ] |> ignore
            let leads = Semantic.leads dir "render invoice pdf" 5
            Assert.Equal("fresh", leads.State)
            let set = emptySet [ plain "src/A.fs" "a"; plain "src/B.fs" "b"; plain "src/C.fs" "c"; plain "src/D.fs" "d"; plain "src/E.fs" "e" ]
            let merged = Semantic.mergeReuse leads set 5
            Assert.Equal(5, merged.Items.Length)
            Assert.Equal(2, merged.Items |> List.filter (fun c -> c.Kind = "semantic") |> List.length)
            Assert.Contains("[semantic] codesearch, fresh", defaultArg merged.Note "")
            let block, shown = ReuseCheck.block merged 2000
            Assert.Contains("[semantic] src/Billing.fs:2", block)
            Assert.Contains("lead only", block)
            Assert.Equal(5, shown.Length)
            // a path the full-text search already listed is not repeated
            let again = Semantic.mergeReuse leads (emptySet [ plain "src/Billing.fs" "renderInvoicePdf" ]) 5
            Assert.Equal(1, again.Items |> List.filter (fun c -> c.Path = "src/Billing.fs") |> List.length)))

[<Fact>]
let ``leads fit the brief budget: the block drops them and says how many`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch")).Provider (fun () ->
            runCli dir [ "build" ] |> ignore
            let merged = Semantic.mergeReuse (Semantic.leads dir "invoice" 5) (emptySet [ plain "src/A.fs" "a" ]) 5
            let full, _ = ReuseCheck.block merged 2000
            let room = Budget.estTokens (Text.Encoding.UTF8.GetByteCount full) - 20
            let cut, shown = ReuseCheck.block merged room
            Assert.True(shown.Length < merged.Items.Length)
            Assert.Contains("not listed: brief budget", cut)))

[<Fact>]
let ``a stale, unbuilt or unavailable index gives no leads and the brief says so`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        Semantic.withProvider fake.Provider (fun () ->
            let nb = Semantic.leads dir "invoice" 5
            Assert.Equal("not-built", nb.State)
            Assert.Empty nb.Items
            runCli dir [ "build" ] |> ignore
            File.WriteAllText(Path.Combine(dir, "src", "New.fs"), "module New\n")
            commit dir "second"
            let st = Semantic.leads dir "invoice" 5
            Assert.Equal("stale", st.State)
            Assert.Empty st.Items
            let merged = Semantic.mergeReuse st (emptySet []) 5
            let block, _ = ReuseCheck.block merged 2000
            Assert.Contains("STALE", block)
            Assert.DoesNotContain("[semantic] src", block)
            let searched = fake.Calls |> List.filter (fun (a, _) -> a |> List.contains "search")
            Assert.Empty searched))
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        Semantic.withProvider (Fake("mcp-codebase-search", installed = false)).Provider (fun () ->
            let un = Semantic.leads dir "invoice" 5
            Assert.Equal("unavailable", un.State)
            let block, _ = ReuseCheck.block (Semantic.mergeReuse un (emptySet []) 5) 2000
            Assert.Contains("unavailable", block)))

[<Fact>]
let ``provider none leaves the candidates and the brief unchanged`` () =
    withProject "{}" (fun dir ->
        let leads = Semantic.leads dir "invoice" 5
        Assert.Equal("off", leads.State)
        let set = emptySet [ plain "src/A.fs" "a" ]
        Assert.Equal(set, Semantic.mergeReuse leads set 5)
        let block, _ = ReuseCheck.block set 2000
        Assert.DoesNotContain("semantic", block))

[<Fact>]
let ``a failing search is a labelled degraded state, never an exception`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch", searchFails = true)).Provider (fun () ->
            runCli dir [ "build" ] |> ignore
            let l = Semantic.leads dir "invoice" 5
            Assert.Equal("error", l.State)
            Assert.Empty l.Items
            Assert.Contains("no semantic leads", defaultArg l.Note "")))

[<Fact>]
let ``prior-work candidates get labelled semantic leads next to the full-text hits`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch")).Provider (fun () ->
            runCli dir [ "build" ] |> ignore
            let check = MemoryPrior.run dir "s1" [ "render the invoice as a pdf file" ]
            Assert.Contains(("semantic", 2), check.Candidates)
            // leads are hints: not in the shown hits, so the handoff need not judge them and no verdict on them can stop the lane
            Assert.Empty(check.Shown |> List.filter (fun s -> s.Source = "semantic"))
            Assert.Contains("src/Billing.fs:2", check.Leads)
            let block, shown = MemoryPrior.block check 2000
            Assert.Contains("[semantic] src/Billing.fs:2", block)
            Assert.Contains("not judged", block)
            Assert.Contains("[semantic] codesearch, fresh", block)
            Assert.Empty shown
            let card = JsonObject()
            MemoryPrior.putOnCard card check shown
            Assert.Equal(0, (card["prior_work_shown"] :?> JsonArray).Count)
            Assert.Equal(check.Leads.Length, (card["prior_work_leads"] :?> JsonArray).Count)
            // the budget cuts the leads first
            let none, _ = MemoryPrior.block check 40
            Assert.DoesNotContain("src/Billing.fs", none)))
    withProject "{}" (fun dir ->
        let check = MemoryPrior.run dir "s1" [ "render the invoice as a pdf file" ]
        Assert.Equal<(string * int) list>([ "fulltext", 0 ], check.Candidates))

// ---------------------------------------------------------------------------
// A semantic hit is never evidence by itself
// ---------------------------------------------------------------------------

let private ev (json: string) : JsonObject option = Some(JsonNode.Parse(json) :?> JsonObject)

[<Fact>]
let ``semantic-only evidence is refused, a confirmed citation passes the exact file and line checks`` () =
    withProject "{}" (fun dir ->
        let check json = Evidence.check dir (Some "feature") Evidence.Implement (ev json)
        let by = check """{"blast_radius":{"found_by":"semantic"}}"""
        Assert.Contains(by.Reasons, fun r -> r.StartsWith "semantic_only:")
        let unconfirmed = check """{"citations":[{"file":"src/Billing.fs","line":2,"source":"semantic"}]}"""
        Assert.Contains(unconfirmed.Reasons, fun r -> r.StartsWith "unconfirmed_semantic:")
        let wrong = check """{"citations":[{"file":"src/Billing.fs","line":2,"source":"semantic","confirmed_by":"hunch"}]}"""
        Assert.Contains(wrong.Reasons, fun r -> r.StartsWith "unconfirmed_semantic:")
        let cause = check """{"cause":{"file":"src/Billing.fs","line":2,"source":"semantic"}}"""
        Assert.Contains(cause.Reasons, fun r -> r.StartsWith "unconfirmed_semantic:")
        // confirmed by an exact search AND the line exists: accepted
        let ok = check """{"citations":[{"file":"src/Billing.fs","line":2,"source":"semantic","confirmed_by":"exact"}]}"""
        Assert.Empty ok.Reasons
        // confirmed but the line does not exist: the E2 file:line check still refuses it
        let gone = check """{"citations":[{"file":"src/Billing.fs","line":99,"source":"semantic","confirmed_by":"exact"}]}"""
        Assert.Contains(gone.Reasons, fun r -> r.StartsWith "bad_citation:")
        Assert.True(Evidence.isEvidenceReason "semantic_only: x" && Evidence.isEvidenceReason "unconfirmed_semantic: x"))

[<Fact>]
let ``the report names the semantic layer: fresh as leads only, anything else as degraded`` () =
    let run (state: string) (model: string) : Runs.Run =
        let now = DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc)
        let n: Runs.NewRun =
            { Key = "implement"; Session = "s1"; EngineRunId = None; StepId = "implement"; TaskId = None; Role = "implement"; Agent = "developer"
              AgentLayer = "core"; Isolation = "subagent"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
        let r, _ = Runs.newRun now n
        let extra = r.Extra.DeepClone().AsObject()
        extra["metrics"] <- JsonNode.Parse($"""{{"code_intel":{{"query":"available","map":"none","semantic":{{"provider":"codesearch","state":"{state}","model":"{model}"}}}}}}""")
        { r with Extra = extra }
    let text (r: Runs.Run) = String.Join("\n", Report.codeIntelSection [ r ])
    let fresh = text (run "fresh" "all-MiniLM-L6-v2")
    Assert.Contains("semantic codesearch ([semantic] leads only, model all-MiniLM-L6-v2)", fresh)
    let stale = text (run "stale" "")
    Assert.Contains("**degraded**: stale, no semantic leads", stale)
    Assert.DoesNotContain("leads only", stale)

// ---------------------------------------------------------------------------
// Language coverage and the build time limit (owner decisions 2026-12-22)
// ---------------------------------------------------------------------------

[<Fact>]
let ``coverage names the languages each provider does not index before the choice`` () =
    withProject "{}" (fun dir ->
        File.WriteAllText(Path.Combine(dir, "tool.py"), "def f(): pass\n")
        File.WriteAllText(Path.Combine(dir, "App.cs"), "class A {}\n")
        commit dir "more"
        let code, out, _ = runCli dir [ "coverage" ]
        Assert.Equal(0, code)
        Assert.Contains("project languages: fsharp (2)", out)
        // codesearch: F# is not indexed (checked by hand); Python is; C# is not verified
        Assert.Contains("WARNING: codesearch does not index: fsharp (2 files)", out)
        Assert.Contains("codesearch covers: python (1 files).", out)
        Assert.Contains("codesearch support is not verified for: csharp (1 files).", out)
        // mcp-codebase-search: README lists C# and Python, not F#
        Assert.Contains("WARNING: mcp-codebase-search does not index: fsharp (2 files)", out)
        Assert.Contains("mcp-codebase-search covers: csharp (1 files), python (1 files).", out)
        // `use` prints the same warning, `none` prints none
        let _, used, _ = runCli dir [ "use"; "codesearch" ]
        Assert.Contains("WARNING: codesearch does not index: fsharp", used)
        let _, none, _ = runCli dir [ "use"; "none" ]
        Assert.DoesNotContain("WARNING", none)
        Assert.DoesNotContain("WARNING", String.Join("\n", Semantic.coverageLines dir "none")))

[<Fact>]
let ``setup record stores the language gap of the chosen provider with the answer`` () =
    withProject "{}" (fun dir ->
        let now = DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc)
        let reasonOf (answer: string) =
            match Setup.record dir now "semantic" answer "my words" [] "" with
            | Ok _ -> (GateRecords.latestFor dir "setup_decision" "setup" (Setup.gateOf "semantic")).Value.Reason
            | Error e -> failwith e
        let r = reasonOf "codesearch"
        Assert.Contains("my words", r)
        Assert.Contains("WARNING: codesearch does not index: fsharp (2 files)", r)
        Assert.DoesNotContain("WARNING", reasonOf "none"))

let private timingOut (seen: ResizeArray<string list * int>) : Semantic.Provider =
    { Name = "codesearch"
      Installed = true
      Version = fun () -> Some "1.7.9"
      Run =
        fun argv _ ms ->
            seen.Add(argv, ms)
            None, "" }

[<Fact>]
let ``a build has no time limit: the provider is given an infinite wait and a stopped run records nothing`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        let seen = ResizeArray()
        Semantic.withProvider (timingOut seen) (fun () ->
            let code, _, err = runCli dir [ "build" ]
            Assert.Equal(1, code)
            Assert.Contains("there is no time limit, Ctrl+C stops it", err)
            Assert.Contains("did not run to the end", err)
            Assert.DoesNotContain("minutes and was stopped", err)
            Assert.Equal(Threading.Timeout.Infinite, snd seen[0])
            let _, status, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: absent", status)))

[<Fact>]
let ``the build limit key is gone: an old manifest gets a one-line ignored warning, never an error`` () =
    withProject """{"code_intel":{"semantic":{"provider":"codesearch","build_timeout_minutes":3}}}""" (fun dir ->
        let cfg, problems = Semantic.readConfigChecked dir
        Assert.Equal("codesearch", cfg.Provider)
        Assert.Equal(1, problems.Length)
        Assert.Contains("build_timeout_minutes is ignored", problems.Head)
        Assert.Contains("no time limit", problems.Head)
        let seen = ResizeArray()
        Semantic.withProvider (timingOut seen) (fun () ->
            let _, _, err = runCli dir [ "build" ]
            Assert.Contains("WARN code_intel.semantic.build_timeout_minutes is ignored", err)
            Assert.Equal(Threading.Timeout.Infinite, snd seen[0])))
    // a bad old value is the same warning, not a parse error
    withProject """{"code_intel":{"semantic":{"provider":"codesearch","build_timeout_minutes":"ten"}}}""" (fun dir ->
        let cfg, problems = Semantic.readConfigChecked dir
        Assert.Equal("codesearch", cfg.Provider)
        Assert.Equal(1, problems.Length))
    withProject (manifestWith "codesearch") (fun dir -> Assert.Empty(snd (Semantic.readConfigChecked dir)))
    let rec up (d: string) = if File.Exists(Path.Combine(d, "pipeline.manifest.template.json")) then d else up (Path.GetDirectoryName d)
    let template = Path.Combine(up AppContext.BaseDirectory, "pipeline.manifest.template.json")
    Assert.DoesNotContain("build_timeout_minutes", File.ReadAllText template)

// ---------------------------------------------------------------------------
// The setup step
// ---------------------------------------------------------------------------

[<Fact>]
let ``setup records the provider choice and the build answer, and the summary lists the step`` () =
    let root = Path.Combine(Path.GetTempPath(), "agentic-sem-setup-" + Guid.NewGuid().ToString("N"))
    try
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let now = DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc)
            let setup args =
                let o, e = new StringWriter(), new StringWriter()
                let code = Setup.runCli root project now o e args
                code, o.ToString().Replace("\r\n", "\n"), e.ToString()
            for answer in [ "none"; "codesearch"; "mcp-codebase-search" ] do
                let code, _, err = setup [ "record"; "--step"; "semantic"; "--answer"; answer; "--reason"; "chosen" ]
                Assert.True((code = 0), $"{answer}: {err}")
            let bad, _, err = setup [ "record"; "--step"; "semantic"; "--answer"; "yes" ]
            Assert.Equal(1, bad)
            Assert.Contains("none | codesearch | mcp-codebase-search", err)
            Assert.Equal(0, (let c, _, _ = setup [ "record"; "--step"; "semantic-build"; "--answer"; "yes" ] in c))
            Assert.Equal(1, (let c, _, _ = setup [ "record"; "--step"; "semantic-build"; "--answer"; "codesearch" ] in c))
            let _, summary, _ = setup [ "summary"; "--step"; "semantic=ok" ]
            Assert.Contains("- semantic: ok", summary.Split('\n'))
            let names = Setup.summarySteps
            let at (n: string) = List.findIndex (fun x -> x = n) names
            Assert.Equal(at "code-map" + 1, at "semantic"))
    finally
        deleteTree root

[<Fact>]
let ``the setup skill keeps its size, names the step and its module`` () =
    let rec up (d: string) = if File.Exists(Path.Combine(d, "core", "skills", "pipeline-setup", "SKILL.md")) then d else up (Path.GetDirectoryName d)
    let root = up (AppContext.BaseDirectory)
    let skill = File.ReadAllText(Path.Combine(root, "core", "skills", "pipeline-setup", "SKILL.md")).Replace("\r\n", "\n")
    Assert.True(skill.Split('\n').Length <= 80, "SKILL.md stays short: details live in the module")
    Assert.Contains("## 8. Semantic index (optional)", skill)
    Assert.Contains("modules/semantic-index.md", skill)
    for needle in [ "--step semantic"; "reins tools check"; "reins semantic use"; "reins semantic build"; "none" ] do Assert.Contains(needle, skill)
    let m = File.ReadAllText(Path.Combine(root, "core", "skills", "pipeline-setup", "modules", "semantic-index.md")).Replace("\r\n", "\n")
    for needle in [ "local Rust binary"; "npm package"; "Offline"; "default"; "--step semantic-build" ] do Assert.Contains(needle, m)

// ---------------------------------------------------------------------------
// E3c: an index that already exists (status), the manual build command (--print), the setup branch
// ---------------------------------------------------------------------------

let private json (out: string) = JsonNode.Parse(out).AsObject()
let private jstr (o: JsonObject) (k: string) = o[k].GetValue<string>()
/// Read at each use: a time taken once, when the run starts, is older than the commits of a test that runs a minute later.
let private now () = DateTimeOffset.UtcNow
let private never (fake: Fake) =
    // status and print never build
    Assert.DoesNotContain(fake.Calls, fun (a, _) -> a |> List.contains "index" || a.Head = "mcp-codebase-ingest")
    Assert.Empty fake.Refused

[<Fact>]
let ``codesearch status: absent, fresh, stale, partial and unknown, each with its basis, and never a build`` () =
    // absent: no .codesearch.db
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: absent", out)
            Assert.Contains("no .codesearch.db", out)
            Assert.Equal("absent", jstr (json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)) "state")
            never fake))
    // absent: the folder exists but the provider says there is no database
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        fake.StatsNoDb <- true
        writeDb dir ((now ()).AddMinutes 1.0) false
        Semantic.withProvider fake.Provider (fun () ->
            Assert.Contains("semantic index: absent", (let _, o, _ = runCli dir [ "status" ] in o))))
    // fresh by the provider's timestamp: built outside reins, no stamp yet
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        writeDb dir ((now ()).AddMinutes 1.0) false
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: fresh", out)
            Assert.Contains("basis: provider timestamp: .codesearch.db/metadata.json indexed_at", out)
            Assert.Contains("is not older than the last change to tracked files", out)
            Assert.Contains("semantic model: sentence-transformers/all-MiniLM-L6-v2 (quantized)", out)
            never fake))
    // stale by the provider's timestamp
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        writeDb dir (DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)) false
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: stale", out)
            Assert.Contains("is older than the last change to tracked files", out)
            Assert.Contains("reins semantic build --print", out)
            Assert.Equal("manual-build", jstr (json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)) "setup_action")
            never fake))
    // stale: the provider marks the index partial, whatever its time
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        writeDb dir ((now ()).AddMinutes 1.0) true
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: stale", out)
            Assert.Contains("partial", out)))
    // stale by the reins stamp: built by reins at an older commit, no readable provider time
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        Semantic.withProvider fake.Provider (fun () ->
            runCli dir [ "build" ] |> ignore
            File.Delete(Path.Combine(dir, ".codesearch.db", "metadata.json"))
            File.WriteAllText(Path.Combine(dir, "src", "New.fs"), "module New\n")
            commit dir "second"
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: stale", out)
            Assert.Contains("basis: reins stamp: built at commit", out)))
    // exists, freshness unknown: a database folder, no metadata, no stamp
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        Directory.CreateDirectory(Path.Combine(dir, ".codesearch.db")) |> ignore
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: exists, freshness unknown", out)
            let j = json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)
            Assert.Equal("exists-unknown", jstr j "state")
            Assert.Equal("manual-build", jstr j "setup_action")
            Assert.False(File.Exists(Semantic.stampPath dir), "no stamp is written when freshness is not known")
            never fake))

[<Fact>]
let ``mcp-codebase-search status: absent, fresh by path under another name, stale, unknown, and an unreadable list`` () =
    let me (dir: string) = Path.GetFullPath(dir).Replace('\\', '/')
    // absent: the list holds only another project
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.Codebases <- [ "other-proj", "/somewhere/else", iso (now ()) ]
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: absent", out)
            Assert.Contains("list_codebases has no codebase with this project's path or name", out)
            Assert.Equal("absent", jstr (json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)) "state")
            never fake))
    // fresh: ingested earlier under the human's own name, matched by path; the stamp is written with that name
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.Codebases <- [ "my-old-name", me dir, iso ((now ()).AddMinutes 1.0) ]
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: fresh", out)
            Assert.Contains("basis: provider timestamp: list_codebases lastIngested", out)
            Assert.Contains("index name: my-old-name", out)
            Assert.Contains("reins stamp: written from this check", out)
            let stamp = (Semantic.readStamp dir).Value
            Assert.Equal("my-old-name", stamp.Name)
            Assert.Equal(CodeMap.headCommit dir |> Option.get, stamp.Commit)
            // the leads now search that name
            let leads = Semantic.leads dir "invoice" 5
            Assert.Equal("fresh", leads.State)
            let search = fake.Calls |> List.filter (fun (a, i) -> a = [ "mcp-codebase-search" ] && (defaultArg i "").Contains "search_codebases" && true) |> List.head |> snd |> Option.get
            Assert.Contains("\"codebaseName\":\"my-old-name\"", search.Replace(" ", ""))
            never fake))
    // fresh, matched by the worktree name when the path differs
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.Codebases <- [ Semantic.indexName dir, "/moved/away", iso ((now ()).AddMinutes 1.0) ]
        Semantic.withProvider fake.Provider (fun () ->
            Assert.Contains("semantic index: fresh", (let _, o, _ = runCli dir [ "status" ] in o))))
    // stale: the provider's own time is older than the last change
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.Codebases <- [ "p", me dir, "2020-01-01T00:00:00.000Z" ]
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: stale", out)
            Assert.Contains("is older than the last change to tracked files", out)
            Assert.False(File.Exists(Semantic.stampPath dir))
            never fake))
    // exists, freshness unknown: listed, with no time
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.Codebases <- [ "p", me dir, "" ]
        Semantic.withProvider fake.Provider (fun () ->
            let j = json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)
            Assert.Equal("exists-unknown", jstr j "state")
            Assert.Equal("p", jstr j "index_name")
            never fake))
    // the list cannot be read: absent, and the reason is said (nothing is invented)
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.ListFails <- true
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("semantic index: absent", out)
            Assert.Contains("the provider's list could not be read", out)))

[<Fact>]
let ``status of none and of a provider that is not installed says so in json too`` () =
    withProject "{}" (fun dir ->
        Assert.Equal("off", jstr (json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)) "state"))
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch", installed = false)).Provider (fun () ->
            let j = json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)
            Assert.Equal("unavailable", jstr j "state")
            Assert.Contains("not installed", jstr j "reason")))

[<Fact>]
let ``an index built outside reins gets the reins stamp from the status check, and the leads work`` () =
    withProject (manifestWith "codesearch") (fun dir ->
        let fake = Fake("codesearch")
        writeDb dir ((now ()).AddMinutes 1.0) false
        Semantic.withProvider fake.Provider (fun () ->
            Assert.Equal("not-built", (Semantic.leads dir "invoice" 5).State)
            let _, out, _ = runCli dir [ "status" ]
            Assert.Contains("reins stamp: written from this check", out)
            let stamp = (Semantic.readStamp dir).Value
            Assert.Equal(CodeMap.headCommit dir |> Option.get, stamp.Commit)
            Assert.Equal("codesearch", stamp.Provider)
            Assert.Equal("sentence-transformers/all-MiniLM-L6-v2 (quantized)", stamp.Model)
            Assert.Equal("1.7.9", stamp.ProviderVersion)
            let ignored = Tools.runArgv (Tools.resolveExecutable "git").Value [ "check-ignore"; "-q"; "--no-index"; "--"; ".codesearch.db/x" ] dir 10_000
            Assert.Equal(Some 0, ignored.ExitCode)
            // a second check changes nothing and says the stamp is the basis
            let _, again, _ = runCli dir [ "status" ]
            Assert.DoesNotContain("written from this check", again)
            Assert.Contains("basis: reins stamp: built at HEAD", again)
            Assert.Equal("fresh", (Semantic.leads dir "invoice" 5).State)
            never fake))

[<Fact>]
let ``build --print gives the exact command for each provider and OS and runs nothing`` () =
    let cases =
        [ "windows", "PowerShell", "Set-Location -LiteralPath"
          "macos", "sh (bash or zsh)", "cd '"
          "linux", "sh (bash or zsh)", "cd '" ]
    for provider in [ "codesearch"; "mcp-codebase-search" ] do
        for os, shell, cd in cases do
            withProject (manifestWith provider) (fun dir ->
                let fake = Fake(provider)
                Semantic.withProvider fake.Provider (fun () ->
                    let code, out, _ = runCli dir [ "build"; "--print"; "--os"; os ]
                    Assert.Equal(0, code)
                    let lines = out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    Assert.Contains($"run these lines in your own terminal ({shell}, {os}); reins runs nothing here", lines[0])
                    let shownDir = Path.GetFullPath(dir).Replace('\\', '/')
                    Assert.DoesNotContain("\\", lines[1])
                    Assert.Equal((if os = "windows" then $"  Set-Location -LiteralPath '{shownDir}'" else $"  cd '{shownDir}'"), lines[1])
                    Assert.StartsWith("  " + cd.Substring(0, 2), lines[1])
                    if provider = "codesearch" then
                        Assert.Equal("  codesearch -q index .", lines[2])
                        Assert.Contains(".codesearch.db/", out)
                    else
                        Assert.Equal($"  mcp-codebase-ingest --path '{shownDir}' --name {Semantic.indexName dir}", lines[2])
                    Assert.Contains("8 minutes", out)
                    Assert.Contains("no time limit", out)
                    Assert.Contains("reins semantic status", out)
                    never fake))
    // an existing mcp codebase is reused: its name and --rescan
    withProject (manifestWith "mcp-codebase-search") (fun dir ->
        let fake = Fake("mcp-codebase-search")
        fake.Codebases <- [ "my-old-name", Path.GetFullPath(dir).Replace('\\', '/'), "2020-01-01T00:00:00.000Z" ]
        Semantic.withProvider fake.Provider (fun () ->
            let _, out, _ = runCli dir [ "build"; "--print"; "--os"; "linux" ]
            Assert.Contains("--name my-old-name --rescan", out)
            never fake))
    // json form, none, a bad option
    withProject (manifestWith "codesearch") (fun dir ->
        Semantic.withProvider (Fake("codesearch")).Provider (fun () ->
            let j = json (let _, o, _ = runCli dir [ "build"; "--print"; "--json"; "--os"; "linux" ] in o)
            Assert.Equal("linux", jstr j "os")
            Assert.True(j["runs_nothing"].GetValue<bool>())
            Assert.Equal(2, j["commands"].AsArray().Count)
            let bad, _, err = runCli dir [ "build"; "--print"; "--os"; "plan9" ]
            Assert.Equal(2, bad)
            Assert.Contains("usage:", err)))
    withProject "{}" (fun dir ->
        let code, out, _ = runCli dir [ "build"; "--print" ]
        Assert.Equal(0, code)
        Assert.Contains("nothing to print", out))

[<Fact>]
let ``a path with a quote is quoted for each shell`` () =
    let cfg : Semantic.Config = { Provider = "codesearch" }
    // the command shows the full path, so on a Windows host "/tmp" gains the current drive ("D:/tmp")
    let root = Path.GetFullPath("/tmp").Replace('\\', '/')
    let unix = Semantic.buildCommand Semantic.Linux "/tmp/it's here" cfg None
    Assert.Equal($"cd '{root}/it'\\''s here'", unix.Lines[0])
    let win = Semantic.buildCommand Semantic.Windows "/tmp/it's here" cfg None
    Assert.Equal($"Set-Location -LiteralPath '{root}/it''s here'", win.Lines[0])

[<Fact>]
let ``setup branch: a fresh index skips the build, every other state shows the manual command`` () =
    let table =
        [ Semantic.Fresh, "skip-existing"
          Semantic.Stale, "manual-build"
          Semantic.ExistsUnknown, "manual-build"
          Semantic.Absent, "manual-build" ]
    for (st, action) in table do
        Assert.Equal(action, fst (Semantic.setupAction st))
    Assert.Equal("reins semantic build --print", snd (Semantic.setupAction Semantic.Absent))
    // the branch as the tool reports it, for each state (codesearch)
    let actionFor (setup: string -> unit) (dir: string) =
        setup dir
        Semantic.withProvider (Fake("codesearch")).Provider (fun () ->
            jstr (json (let _, o, _ = runCli dir [ "status"; "--json" ] in o)) "setup_action")
    withProject (manifestWith "codesearch") (fun dir -> Assert.Equal("skip-existing", actionFor (fun d -> writeDb d ((now ()).AddMinutes 1.0) false) dir))
    withProject (manifestWith "codesearch") (fun dir -> Assert.Equal("manual-build", actionFor (fun d -> writeDb d (DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)) false) dir))
    withProject (manifestWith "codesearch") (fun dir -> Assert.Equal("manual-build", actionFor (fun d -> Directory.CreateDirectory(Path.Combine(d, ".codesearch.db")) |> ignore) dir))
    withProject (manifestWith "codesearch") (fun dir -> Assert.Equal("manual-build", actionFor ignore dir))
    // the answers of `semantic-build`
    let root = Path.Combine(Path.GetTempPath(), "agentic-sem-setup2-" + Guid.NewGuid().ToString("N"))
    try
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () ->
            let rec' (answer: string) =
                let o, e = new StringWriter(), new StringWriter()
                Setup.runCli root project (DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc)) o e [ "record"; "--step"; "semantic-build"; "--answer"; answer ]
            for a in [ "yes"; "no"; "skip-existing"; "done" ] do Assert.Equal(0, rec' a)
            Assert.Equal(1, rec' "fresh"))
    finally
        deleteTree root

[<Fact>]
let ``the setup skill and module: the human builds, the agent shows the print command and never runs the build`` () =
    let rec up (d: string) = if File.Exists(Path.Combine(d, "core", "skills", "pipeline-setup", "SKILL.md")) then d else up (Path.GetDirectoryName d)
    let root = up (AppContext.BaseDirectory)
    let read (parts: string list) = File.ReadAllText(Path.Combine(root :: parts |> List.toArray)).Replace("\r\n", "\n")
    let skill = read [ "core"; "skills"; "pipeline-setup"; "SKILL.md" ]
    let m = read [ "core"; "skills"; "pipeline-setup"; "modules"; "semantic-index.md" ]
    Assert.True(skill.Split('\n').Length <= 80, "SKILL.md stays within its cap")
    for needle in [ "reins semantic status"; "reins semantic build --print"; "skip-existing"; "you never run `reins semantic build`"; "wait" ] do Assert.Contains(needle, skill)
    for needle in [ "semantic-build=skip(existing)"; "`fresh`"; "`stale`"; "exists, freshness unknown"; "`absent`"; "reins semantic build --print"; "the human, by hand"; "never runs it"; "--answer done"; "--answer skip-existing" ] do Assert.Contains(needle, m)
    // the old way (ask, then run the build) is gone
    Assert.DoesNotContain("on yes `reins semantic build`", skill)
    Assert.DoesNotContain("On yes run `reins semantic build`", m)
