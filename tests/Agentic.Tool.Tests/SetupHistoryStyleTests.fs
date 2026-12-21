module Agentic.Tool.Tests.SetupHistoryStyleTests

// Spec 008 FR-018..FR-022, SC-007: the chat summary, the code-style step, and the decisions of the guided steps.
// Everything is synthetic: temp projects, invented entries and transcripts, a fake map provider and hand-written
// "subagent outputs". No model and no network.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.ChatTranscripts
open Agentic.Tool.Tests.TestHelpers

let private now = DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc)

/// A fake token the built-in rules flag, assembled so the source holds no literal key.
let private fakeSecret = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private norm (s: string) = s.Replace("\r\n", "\n")

type private Fx = { Root: string; Project: string }

let private withFx (f: Fx -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-hs-" + Guid.NewGuid().ToString("N"))
    try
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        Registry.withStateDirectory (Path.Combine(root, "state")) (fun () -> f { Root = root; Project = project })
    finally
        deleteTree root

let private cap (f: TextWriter -> TextWriter -> int) =
    let o, e = new StringWriter(), new StringWriter()
    let code = f o e
    code, norm (o.ToString()), norm (e.ToString())

// ---------------------------------------------------------------------------
// memory summary
// ---------------------------------------------------------------------------

let private entry (fx: Fx) (id: string) (typ: string) (state: string) (date: string) (body: string) (extra: (string * string) list) =
    let fields =
        [ "id", id; "type", typ; "scope", "project"; "state", state; "origin", "chat_import"; "author", "agent"; "date", date
          "chat_host", "claude"; "chat_session", "3fa9c1d2-aaaa-bbbb-cccc-0123456789ab"; "chat_turn", "12@2026-11-03T10:00:00Z" ]
        @ extra
    match Memory.tryWriteEntry fx.Project { Fields = Map.ofList fields; Body = body } with
    | Ok() -> ()
    | Error m -> failwith m

let private summary (fx: Fx) (args: string list) = cap (fun o e -> MemorySummary.run fx.Project o e args)

let private seed (fx: Fx) =
    entry fx "d-old" "decision" "accepted" "2026-10-01" "Use the outbox pattern for exports." []
    entry fx "d-new" "decision" "accepted" "2026-11-03" "Exports run on a nightly schedule." []
    entry fx "p-1" "preference" "accepted" "2026-11-04" "Keep comments short and in English." []
    entry fx "x-1" "dead_end" "accepted" "2026-11-05" "Polling the queue was dropped: it hid failures." []
    entry fx "q-1" "open_question" "accepted" "2026-11-06" "Who owns the retention policy?" []
    entry fx "d-prop" "decision" "proposed" "2026-11-07" "A proposal nobody accepted yet." []
    entry fx "d-rej" "decision" "rejected" "2026-11-07" "A rejected decision." []
    // d-old is replaced by d-gone, so it must not be listed
    entry fx "d-gone" "decision" "accepted" "2026-11-08" "Exports use a queue instead." [ "supersedes", "d-old" ]

[<Fact>]
let ``summary groups accepted entries by type with counts, newest first, and leaves out proposed, rejected and superseded`` () =
    withFx (fun fx ->
        seed fx
        let code, text, _ = summary fx [ "--json" ]
        Assert.Equal(0, code)
        let j = JsonNode.Parse(text).AsObject()
        Assert.Equal(5, j.["entries"].GetValue<int>())
        let g = j["groups"].AsObject()
        let ids (k: string) = [ for i in g.[k].["items"].AsArray() -> i.["id"].GetValue<string>() ]
        Assert.Equal<string list>([ "d-gone"; "d-new" ], (ids "decision"))
        Assert.Equal<string list>([ "p-1" ], (ids "preference"))
        Assert.Equal<string list>([ "x-1" ], (ids "dead_end"))
        Assert.Equal<string list>([ "q-1" ], (ids "open_question"))
        Assert.Equal(2, g.["decision"].["count"].GetValue<int>())
        // no chat reference in the summary: only the entry id and the date
        let first = g.["decision"].["items"].AsArray().[0].AsObject()
        Assert.False(first.ContainsKey "chat")
        Assert.Equal("2026-11-08", first.["date"].GetValue<string>())
        Assert.DoesNotContain("3fa9c1d2", text)
        Assert.DoesNotContain("aaaa-bbbb", text))

[<Fact>]
let ``summary text shows the counts, entry ids and dates; no write without --write`` () =
    withFx (fun fx ->
        seed fx
        let code, text, _ = summary fx []
        Assert.Equal(0, code)
        Assert.StartsWith(MemorySummary.marker, text)
        Assert.Contains("Counts: decisions 2, preferences 1, dead ends 1, open questions 1", text)
        Assert.Contains("## Decisions (2)", text)
        Assert.Contains("- Exports run on a nightly schedule. (entry:d-new, 2026-11-03)", text)
        Assert.DoesNotContain("proposal nobody", text)
        Assert.False(Directory.Exists(Path.Combine(fx.Project, ".agents", "instructions"))))

[<Fact>]
let ``summary --write writes the file; INDEX.md is created only with --create-index; reruns change nothing`` () =
    withFx (fun fx ->
        seed fx
        let target = Path.Combine(fx.Project, ".agents", "instructions", "chat-summary.md")
        let index = Path.Combine(fx.Project, ".agents", "instructions", "INDEX.md")
        let code, out, _ = summary fx [ "--write" ]
        Assert.Equal(0, code)
        Assert.True(File.Exists target)
        Assert.False(File.Exists index)
        Assert.Contains("INDEX.md: absent", out)
        let code2, out2, _ = summary fx [ "--write"; "--create-index" ]
        Assert.Equal(0, code2)
        Assert.Contains("is up to date", out2)
        Assert.Contains("INDEX.md: created", out2)
        let idx = norm (File.ReadAllText index)
        Assert.Contains("| chat-summary.md | all roles |", idx)
        let before = File.ReadAllText target, File.ReadAllText index
        let _, out3, _ = summary fx [ "--write"; "--create-index" ]
        Assert.Contains("already linked", out3)
        Assert.Equal(before, (File.ReadAllText target, File.ReadAllText index))
        // one row only
        Assert.Equal(1, idx.Split("chat-summary.md").Length - 1))

[<Fact>]
let ``summary --write adds a row to an existing INDEX.md and regenerates the file when entries change`` () =
    withFx (fun fx ->
        seed fx
        let index = Path.Combine(fx.Project, ".agents", "instructions", "INDEX.md")
        write index "# Project instructions\n\n| File | Audience | Summary |\n|------|----------|---------|\n| team.md | all | Team rules |\n"
        Assert.Equal(0, (let c, _, _ = summary fx [ "--write" ] in c))
        let idx = norm (File.ReadAllText index)
        Assert.Contains("| team.md | all | Team rules |\n| chat-summary.md |", idx)
        entry fx "p-2" "preference" "accepted" "2026-12-01" "Prefer small pull requests." []
        let _, out, _ = summary fx [ "--write" ]
        Assert.Contains("wrote", out)
        Assert.Contains("Prefer small pull requests.", File.ReadAllText(Path.Combine(fx.Project, ".agents", "instructions", "chat-summary.md"))))

[<Fact>]
let ``summary refuses to replace a hand-written chat-summary.md`` () =
    withFx (fun fx ->
        seed fx
        let target = Path.Combine(fx.Project, ".agents", "instructions", "chat-summary.md")
        write target "my own notes\n"
        let code, _, err = summary fx [ "--write" ]
        Assert.Equal(1, code)
        Assert.Contains("not generated by reins", err)
        Assert.Equal("my own notes\n", File.ReadAllText target))

[<Fact>]
let ``summary refuses to write a secret and names the rule, not the text`` () =
    withFx (fun fx ->
        seed fx
        // an entry file edited by hand (the add path would have refused it)
        let leaked: Memory.Entry =
            { Fields = Map.ofList [ "id", "leak-1"; "type", "decision"; "scope", "project"; "state", "accepted"; "origin", "human"; "author", "human"; "date", "2026-12-02" ]
              Body = "Deploy with token " + fakeSecret + " for now." }
        write (Path.Combine(fx.Project, ".agents", "memory", "entries", "leak-1.md")) (Memory.render leaked)
        let code, _, err = summary fx [ "--write" ]
        Assert.Equal(1, code)
        Assert.Contains("secret rule", err)
        Assert.DoesNotContain(fakeSecret, err)
        Assert.False(File.Exists(Path.Combine(fx.Project, ".agents", "instructions", "chat-summary.md"))))

[<Fact>]
let ``summary with no accepted entry writes nothing`` () =
    withFx (fun fx ->
        entry fx "d-prop" "decision" "proposed" "2026-11-07" "Only proposed." []
        let code, out, _ = summary fx [ "--write" ]
        Assert.Equal(0, code)
        Assert.Contains("nothing written", out)
        Assert.False(Directory.Exists(Path.Combine(fx.Project, ".agents", "instructions"))))

// ---------------------------------------------------------------------------
// setup style: facts and card
// ---------------------------------------------------------------------------

let private style (fx: Fx) (args: string list) = cap (fun o e -> SetupStyle.run fx.Project now o e args)

let private styleProject (fx: Fx) =
    write (Path.Combine(fx.Project, ".editorconfig")) "root = true\n[*.cs]\nindent_size = 4\n"
    write (Path.Combine(fx.Project, ".prettierrc")) "{\"semi\": true}\n"
    write (Path.Combine(fx.Project, "src", "OrderService.cs")) "// SYNTHETIC-BODY-MARKER\npublic class OrderService { }\npublic interface IOrderStore { }\n"
    write (Path.Combine(fx.Project, "src", "PaymentGateway.cs")) "public class PaymentGateway { }\n"
    write (Path.Combine(fx.Project, "web", "order-list.ts")) "export function renderOrderList() {}\nexport class OrderListView {}\n"
    write (Path.Combine(fx.Project, "node_modules", "dep", "index.js")) "function ignoredThing() {}\n"

let private factsOf (fx: Fx) : JsonObject =
    let id = (SetupStyle.latestId fx.Project).Value
    JsonNode.Parse(File.ReadAllText(Path.Combine(MemoryImport.stateDir fx.Project, "style", id, "facts.json"))).AsObject()

[<Fact>]
let ``style collects languages, config paths and capped samples, names and paths only, and prints a card`` () =
    withFx (fun fx ->
        styleProject fx
        let code, out, _ = style fx []
        Assert.Equal(0, code)
        let f = factsOf fx
        let langs = [ for l in f["languages"].AsArray() -> l["language"].GetValue<string>(), l["files"].GetValue<int>() ]
        Assert.Contains(("csharp", 2), langs)
        Assert.Contains(("typescript", 1), langs)
        Assert.Equal<string list>([ ".editorconfig"; ".prettierrc" ], [ for c in f["configs"].AsArray() -> c.GetValue<string>() ])
        let samples = f["samples"].AsObject()
        Assert.Equal("scan", samples["symbol_source"].GetValue<string>())
        let names = [ for s in samples["symbols"].AsArray() -> s["name"].GetValue<string>() ]
        Assert.Contains("OrderService", names)
        Assert.DoesNotContain("ignoredThing", names)
        let text = norm (f.ToJsonString())
        // no content, no absolute path, no vendored folder
        Assert.DoesNotContain("SYNTHETIC-BODY-MARKER", text)
        Assert.DoesNotContain(fx.Root.Replace('\\', '/'), text.Replace("\\\\", "/"))
        Assert.DoesNotContain("node_modules", text)
        Assert.Contains("convention", text)
        // the card: one cheap subagent, fixed tools, the collect command
        Assert.Contains("STYLE CARD s-20261222-", out)
        Assert.Contains("tier: simple", out)
        Assert.Contains("   - Write: ", out)
        Assert.Contains("reins setup style --collect ", out)
        // nothing was written to the project by the card
        Assert.False(Directory.Exists(Path.Combine(fx.Project, ".agents"))))

[<Fact>]
let ``style facts respect the caps`` () =
    withFx (fun fx ->
        for i in 1 .. 120 do
            write (Path.Combine(fx.Project, "src", $"Module{i:D3}.cs")) $"public class Widget{i:D3}A {{ }}\npublic class Widget{i:D3}B {{ }}\n"
        for i in 1 .. 55 do
            write (Path.Combine(fx.Project, $"area{i:D2}", ".editorconfig")) "root = false\n"
        let code, _, _ = style fx [ "--json" ]
        Assert.Equal(0, code)
        let f = factsOf fx
        Assert.Equal(SetupStyle.maxConfigs, f["configs"].AsArray().Count)
        Assert.Equal(55, f["configs_total"].GetValue<int>())
        let s = f["samples"].AsObject()
        Assert.True(s["files"].AsArray().Count <= SetupStyle.maxSampleFiles)
        Assert.True(s["symbols"].AsArray().Count <= SetupStyle.maxSymbols)
        Assert.True(s["layout"].AsArray().Count <= SetupStyle.maxLayoutDirs))

let private mapProvider : CodeMap.Provider =
    { Name = "codebase-memory-mcp"
      Installed = true
      Version = fun () -> Some "0.13.0"
      Run =
        fun argv _ ->
            match argv with
            | "cli" :: "--quiet" :: "index_repository" :: _ -> Some 0, "{}"
            | "cli" :: "--quiet" :: "list_projects" :: _ -> Some 0, """{"projects":[{"name":"fake-proj"}]}"""
            | "cli" :: "--quiet" :: "query_graph" :: _ ->
                Some 0, """{"columns":["name","kind","file","line"],"rows":[["BuildInvoice","[\"Function\"]","src/Billing.cs","4"],["invoice_total","[\"Function\"]","src/Billing.cs","9"]]}"""
            | _ -> None, "" }

[<Fact>]
let ``style takes the symbol samples from the built map when there is one`` () =
    withFx (fun fx ->
        write (Path.Combine(fx.Project, "pipeline.manifest.json"))
            """{"code_intel":{"map":{"provider":"codebase-memory-mcp","version":"0.13.0","rebuild":"manual"}}}"""
        write (Path.Combine(fx.Project, "src", "Billing.cs")) "public class Billing { }\n"
        CodeMap.withProvider mapProvider (fun () ->
            Assert.Equal(0, CodeMap.runCli fx.Project (new StringWriter()) (new StringWriter()) [ "build" ])
            let code, _, _ = style fx [ "--json" ]
            Assert.Equal(0, code)
            let s = (factsOf fx).["samples"].AsObject()
            Assert.Equal("map", s["symbol_source"].GetValue<string>())
            let syms = [ for x in s["symbols"].AsArray() -> x["name"].GetValue<string>(), x["convention"].GetValue<string>() ]
            Assert.Contains(("BuildInvoice", "PascalCase"), syms)
            Assert.Contains(("invoice_total", "snake_case"), syms)))

// ---------------------------------------------------------------------------
// setup style --collect and --write
// ---------------------------------------------------------------------------

let private goodDraft =
    String.concat "\n"
        [ "# Code style"
          "## Languages"
          "- C# and TypeScript are the main languages. [source: languages]"
          "## Naming"
          "- C# types use PascalCase. [source: samples]"
          "- TypeScript files use kebab-case. [source: samples]"
          "## Layout"
          "- C# sources live under src/, web code under web/. [source: samples]"
          "## Formatting"
          "- C# indents with 4 spaces. [source: .editorconfig]"
          "- Semicolons are required in TypeScript. [source: .prettierrc]"
          "## Open questions"
          "- Which linter should run in CI?"
          "" ]

let private collectDraft (fx: Fx) (text: string) =
    let file = Path.Combine(fx.Root, "draft.raw.md")
    File.WriteAllText(file, text)
    style fx [ "--collect"; file ]

let private ready (fx: Fx) =
    styleProject fx
    Assert.Equal(0, (let c, _, _ = style fx [] in c))

let private noInstructions (fx: Fx) = Assert.False(Directory.Exists(Path.Combine(fx.Project, ".agents", "instructions")))

[<Fact>]
let ``collect accepts a valid draft, shows it, and writes nothing to the project`` () =
    withFx (fun fx ->
        ready fx
        let code, out, _ = collectDraft fx goodDraft
        Assert.Equal(0, code)
        Assert.Contains("is valid: 6 rule(s) with a source, 1 open question(s)", out)
        Assert.Contains("- C# indents with 4 spaces. [source: .editorconfig]", out)
        noInstructions fx)

let private refused (fx: Fx) (text: string) (expected: string) =
    let code, _, err = collectDraft fx text
    Assert.Equal(1, code)
    Assert.Contains(expected, err)
    noInstructions fx
    // a refused draft is never kept: --write has nothing to write
    let wcode, _, werr = style fx [ "--write" ]
    Assert.Equal(1, wcode)
    Assert.Contains("no validated draft", werr)
    noInstructions fx

[<Fact>]
let ``collect refuses a rule without evidence`` () =
    withFx (fun fx ->
        ready fx
        refused fx (goodDraft.Replace(" [source: samples]\n- TypeScript", "\n- TypeScript")) "no evidence: rule(s) without a [source: ...]")

[<Fact>]
let ``collect refuses a source that is not in the facts`` () =
    withFx (fun fx ->
        ready fx
        refused fx (goodDraft.Replace("[source: .editorconfig]", "[source: .eslintrc.json]")) "source not in the facts: line 10: .eslintrc.json")

[<Fact>]
let ``collect refuses a draft with no rule at all`` () =
    withFx (fun fx ->
        ready fx
        let empty = "# Code style\n## Languages\n## Naming\n## Layout\n## Formatting\n## Open questions\n- Anything?\n"
        refused fx empty "no evidence: the draft has no rule")

[<Fact>]
let ``collect refuses a draft over the size caps`` () =
    withFx (fun fx ->
        ready fx
        let many = goodDraft.Replace("## Open questions", String.concat "\n" [ for i in 1 .. 130 -> $"- extra rule {i}. [source: samples]" ] + "\n## Open questions")
        let code, _, err = collectDraft fx many
        Assert.Equal(1, code)
        Assert.Contains("too big", err)
        let longLine = goodDraft.Replace("- C# types use PascalCase.", "- C# types use PascalCase " + String('x', 400) + ".")
        refused fx longLine "longer than"
        noInstructions fx)

[<Fact>]
let ``collect refuses a secret and a missing section and a code block`` () =
    withFx (fun fx ->
        ready fx
        refused fx (goodDraft.Replace("- C# indents with 4 spaces.", "- Use " + fakeSecret + " to publish.")) "secret: the draft matches secret rule(s)"
        refused fx (goodDraft.Replace("## Layout\n- C# sources live under src/, web code under web/. [source: samples]\n", "")) "missing section(s): ## Layout"
        refused fx (goodDraft.Replace("## Open questions", "```\ncode\n```\n## Open questions")) "a code block"
        let _, _, err = collectDraft fx (goodDraft.Replace("- C# indents with 4 spaces.", "- Use " + fakeSecret + " to publish."))
        Assert.DoesNotContain(fakeSecret, err))

let private codeStylePath (fx: Fx) = Path.Combine(fx.Project, ".agents", "instructions", "code-style.md")

[<Fact>]
let ``write creates code-style.md, links INDEX.md only with --create-index, and says so`` () =
    withFx (fun fx ->
        ready fx
        Assert.Equal(0, (let c, _, _ = collectDraft fx goodDraft in c))
        let code, out, _ = style fx [ "--write" ]
        Assert.Equal(0, code)
        Assert.Contains("INDEX.md: absent", out)
        let text = norm (File.ReadAllText(codeStylePath fx))
        Assert.Contains("- C# types use PascalCase. [source: samples]", text)
        Assert.StartsWith("<!-- reins setup style s-", text)
        Assert.False(File.Exists(Path.Combine(fx.Project, ".agents", "instructions", "INDEX.md")))
        let _, out2, _ = style fx [ "--write"; "--create-index" ]
        Assert.Contains("already holds this draft", out2)
        Assert.Contains("INDEX.md: created", out2)
        Assert.Contains("| code-style.md |", norm (File.ReadAllText(Path.Combine(fx.Project, ".agents", "instructions", "INDEX.md")))))

[<Fact>]
let ``an existing different code-style.md is shown as a diff and never overwritten without --overwrite`` () =
    withFx (fun fx ->
        ready fx
        write (codeStylePath fx) "# Our style\n- Tabs everywhere.\n"
        Assert.Equal(0, (let c, _, _ = collectDraft fx goodDraft in c))
        let code, out, err = style fx [ "--write" ]
        Assert.Equal(1, code)
        Assert.Contains("exists and differs", out)
        Assert.Contains("- - Tabs everywhere.", out)
        Assert.Contains("+ - C# types use PascalCase. [source: samples]", out)
        Assert.Contains("not overwritten", err)
        Assert.Equal("# Our style\n- Tabs everywhere.\n", norm (File.ReadAllText(codeStylePath fx)))
        // only the explicit second yes replaces it
        let code2, out2, _ = style fx [ "--write"; "--overwrite" ]
        Assert.Equal(0, code2)
        Assert.Contains("wrote", out2)
        Assert.Contains("PascalCase", File.ReadAllText(codeStylePath fx)))

[<Fact>]
let ``a draft that only differs in the run id is not a difference`` () =
    withFx (fun fx ->
        ready fx
        Assert.Equal(0, (let c, _, _ = collectDraft fx goodDraft in c))
        Assert.Equal(0, (let c, _, _ = style fx [ "--write" ] in c))
        // a second style run gets a new id when the facts change; the same text is still "already holds"
        write (Path.Combine(fx.Project, "src", "Extra.cs")) "public class Extra { }\n"
        Assert.Equal(0, (let c, _, _ = style fx [] in c))
        Assert.Equal(0, (let c, _, _ = collectDraft fx goodDraft in c))
        let code, out, _ = style fx [ "--write" ]
        Assert.Equal(0, code)
        Assert.Contains("already holds this draft", out))

// ---------------------------------------------------------------------------
// The decisions of the guided steps (FR-017, SC-007)
// ---------------------------------------------------------------------------

[<Fact>]
let ``every decision of the four steps is recorded and listed by gates decisions`` () =
    withFx (fun fx ->
        let steps =
            [ "chat-import"; "chat-import-collect"; "chat-accept"; "chat-summary"; "chat-summary-index"; "memory-reindex"; "code-map"
              "style"; "style-collect"; "style-write"; "style-overwrite"; "style-index" ]
        for s in steps do
            let code, _, err = cap (fun o e -> Setup.runCli fx.Root fx.Project now o e [ "record"; "--step"; s; "--answer"; "yes"; "--reason"; "ok" ])
            Assert.True((code = 0), $"{s}: {err}")
        // a refused answer and an unknown step write nothing
        let bad, _, _ = cap (fun o e -> Setup.runCli fx.Root fx.Project now o e [ "record"; "--step"; "style"; "--answer"; "maybe" ])
        Assert.Equal(1, bad)
        let unknown, _, _ = cap (fun o e -> Setup.runCli fx.Root fx.Project now o e [ "record"; "--step"; "style-everything"; "--answer"; "yes" ])
        Assert.Equal(1, unknown)
        let o, e = new StringWriter(), new StringWriter()
        Assert.Equal(0, GateRecords.runDecisions o e fx.Project [ "--json"; "--gate"; "setup"; "--target"; fx.Project ])
        let text = o.ToString()
        for s in steps do Assert.Contains($"setup-{s}", text)
        Assert.DoesNotContain("setup-style-everything", text))

[<Fact>]
let ``the setup summary knows the new steps`` () =
    withFx (fun fx ->
        let code, out, _ =
            cap (fun o e -> Setup.runCli fx.Root fx.Project now o e [ "summary"; "--step"; "chat-summary=ok"; "--step"; "code-style=fail:reins setup style" ])
        Assert.Equal(1, code)
        Assert.Contains("- chat-summary: ok", out)
        Assert.Contains("- code-style: fail; next: reins setup style", out))

// ---------------------------------------------------------------------------
// The whole history flow on synthetic transcripts: dry run, import, card, collect, accept, summary
// ---------------------------------------------------------------------------

[<Fact>]
let ``history flow on a synthetic chat: import, collect, accept, then the summary and its INDEX row`` () =
    withFx (fun fx ->
        let home = Path.Combine(fx.Root, "home")
        let adapters = [ claudeAdapter (Path.Combine(home, "claude")); copilotAdapter (Path.Combine(home, "copilot")) (Path.Combine(home, "vscode-none")) ]
        let sid = "9c1e77aa-1111-2222-3333-444455556666"
        let turn (role: string) (text: string) =
            let msg = JsonObject()
            msg["role"] <- JsonValue.Create role
            msg["content"] <- JsonValue.Create text
            let o = JsonObject()
            o["type"] <- JsonValue.Create role
            o["cwd"] <- JsonValue.Create fx.Project
            o["sessionId"] <- JsonValue.Create sid
            o["timestamp"] <- JsonValue.Create "2026-11-10T10:00:00Z"
            o["message"] <- msg
            o.ToJsonString()
        write (Path.Combine(home, "claude", "-proj", sid + ".jsonl"))
            (String.concat "\n" [ turn "user" "Which database for the export service?"; turn "assistant" "I would suggest PostgreSQL."; turn "user" "Use PostgreSQL, and keep the schema in migrations." ] + "\n")
        let imp (args: string list) = cap (fun o e -> MemoryImport.run adapters fx.Project now o e args)
        let c0, dry, _ = imp [ "--dry-run" ]
        Assert.Equal(0, c0)
        Assert.Contains("1 transcript", dry)
        let _, card, _ = imp []
        Assert.Contains("EXTRACTION CARD", card)
        Assert.Contains("tier: simple", card)
        let batch = card.Split('\n') |> Array.pick (fun l -> if l.StartsWith "batch: " then Some(l.Substring(7).Trim()) else None)
        // the "subagent": a file the test writes
        let item = JsonObject()
        item["type"] <- JsonValue.Create "decision"
        item["body"] <- JsonValue.Create "The export service uses PostgreSQL with the schema kept in migrations."
        item["host"] <- JsonValue.Create "claude"
        item["chat"] <- JsonValue.Create sid
        item["turn"] <- JsonValue.Create 3
        let arr = JsonArray()
        arr.Add item
        let o = JsonObject()
        o["batch"] <- JsonValue.Create batch
        o["entries"] <- arr
        let out = Path.Combine(fx.Root, "out.json")
        File.WriteAllText(out, o.ToJsonString())
        let c1, col, _ = imp [ "--collect"; batch; "--file"; out ]
        Assert.Equal(0, c1)
        Assert.Contains("1 proposed", col)
        // proposals are not summarized until accepted
        Assert.Contains("decisions 0", (let _, t, _ = summary fx [] in t))
        let acc, _, _ = cap (fun o e -> Memory.runMemory fx.Project now o e [ "accept"; "--all" ])
        Assert.Equal(0, acc)
        let code, text, _ = summary fx [ "--write"; "--create-index" ]
        Assert.Equal(0, code)
        Assert.Contains("wrote .agents/instructions/chat-summary.md", text)
        let body = norm (File.ReadAllText(Path.Combine(fx.Project, ".agents", "instructions", "chat-summary.md")))
        Assert.Contains("The export service uses PostgreSQL", body)
        Assert.DoesNotContain("9c1e77aa", body)
        Assert.Contains("(entry:ci-", body)
        Assert.DoesNotContain("Which database", body)
        Assert.DoesNotContain("I would suggest", body)
        Assert.DoesNotContain(sid, body))
