module Agentic.Tool.Tests.MemoryCaptureTests

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool

let private tmp () =
    let d = Path.Combine(Path.GetTempPath(), "memcap-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    d

let private prov key : MemoryCapture.Provenance = { Session = "s1"; Run = key; Commit = Some "abc1234" }
let private date = "2026-12-16"

let private handoff (items: string list) =
    JsonNode.Parse("{\"result\":\"done\",\"memory\":[" + String.Join(",", items) + "]}").AsObject()

let private item t b = $"{{\"type\":\"{t}\",\"body\":\"{b}\",\"scope\":\"project\"}}"

let private parse (h: JsonObject) =
    match MemoryCapture.parseItems h with
    | Ok i -> i
    | Error m -> failwithf "%A" m

let private entries (root: string) = fst (Memory.loadAll root)

[<Fact>]
let ``handoff without the field gives no items and no problems`` () =
    let h = JsonNode.Parse("{\"result\":\"done\"}").AsObject()
    Assert.Equal<MemoryCapture.Item list>([], parse h)
    Assert.Empty(MemoryCapture.handoffProblems date (prov "k") h)

[<Fact>]
let ``two items give two entries with provenance`` () =
    let r = tmp ()
    let h = handoff [ item "decision" "Use SQLite."; item "dead_end" "Redis did not fit." ]
    Assert.Empty(MemoryCapture.handoffProblems date (prov "run-1") h)
    let o = MemoryCapture.write r date 10 (prov "run-1") (parse h) |> Result.defaultWith failwith
    Assert.Equal(2, o.Written.Length)
    Assert.Equal(0, o.Dropped)
    let es = entries r
    Assert.Equal(2, es.Length)
    for e in es do
        Assert.Equal("handoff", Memory.field "origin" e)
        Assert.Equal("agent", Memory.field "author" e)
        Assert.Equal("accepted", Memory.field "state" e)
        Assert.Equal("run-1", Memory.field "run" e)
        Assert.Equal("abc1234", Memory.field "commit" e)
        Assert.Equal("s1", Memory.field "session" e)

[<Theory>]
[<InlineData(9, 0)>]
[<InlineData(10, 0)>]
[<InlineData(12, 2)>]
let ``cap: under, at and over`` (n: int, dropped: int) =
    let r = tmp ()
    let h = handoff [ for i in 1..n -> item "fact" $"Fact number {i}." ]
    let o = MemoryCapture.write r date 10 (prov "run-c") (parse h) |> Result.defaultWith failwith
    Assert.Equal(dropped, o.Dropped)
    Assert.Equal(n - dropped, (entries r).Length)

[<Fact>]
let ``cap counts entries of earlier runs of the same session`` () =
    let r = tmp ()
    MemoryCapture.write r date 3 (prov "a") (parse (handoff [ item "fact" "One."; item "fact" "Two." ])) |> ignore
    let o = MemoryCapture.write r date 3 (prov "b") (parse (handoff [ item "fact" "Three."; item "fact" "Four." ])) |> Result.defaultWith failwith
    Assert.Equal(1, o.Written.Length)
    Assert.Equal(1, o.Dropped)

[<Fact>]
let ``a secret in an item is a problem naming the item and writes nothing`` () =
    let r = tmp ()
    let key = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"
    let h = handoff [ item "fact" "Fine."; item "fact" $"The key is {key} here." ]
    let ps = MemoryCapture.handoffProblems date (prov "k") h
    Assert.Contains(ps, fun p -> p.StartsWith "memory[1]:" && p.Contains "secret")
    Assert.DoesNotContain(ps, fun p -> p.Contains key)
    Assert.False(Directory.Exists(Memory.entriesDir r))

[<Fact>]
let ``an invalid item is named`` () =
    let h = handoff [ item "fact" "Fine."; item "nonsense" "Ok." ]
    let ps = MemoryCapture.handoffProblems date (prov "k") h
    Assert.Contains(ps, fun p -> p.StartsWith "memory[1]:" && p.Contains "type")
    let long = handoff [ item "fact" (String.replicate 450 "a") ]
    Assert.Contains(MemoryCapture.handoffProblems date (prov "k") long, fun p -> p.StartsWith "memory[0]:")

[<Fact>]
let ``a refused handoff writes nothing because only write persists`` () =
    // step done calls write only on the accepted path; validation alone never touches the store.
    let r = tmp ()
    let h = handoff [ item "fact" "Fine."; item "bogus" "Ok." ]
    Assert.NotEmpty(MemoryCapture.handoffProblems date (prov "k") h)
    Assert.False(Directory.Exists(Memory.entriesDir r))

[<Fact>]
let ``re-accepting the same handoff writes no duplicate`` () =
    let r = tmp ()
    let items = parse (handoff [ item "decision" "Use SQLite."; item "fact" "It is fast." ])
    let a = MemoryCapture.write r date 10 (prov "run-9") items |> Result.defaultWith failwith
    let b = MemoryCapture.write r date 10 (prov "run-9") items |> Result.defaultWith failwith
    Assert.Equal(2, a.Written.Length)
    Assert.Empty(b.Written)
    Assert.Equal(2, b.Existing.Length)
    Assert.Equal(2, (entries r).Length)

[<Fact>]
let ``session handoff writes typed entries once`` () =
    let r = tmp ()
    let f = Path.Combine(r, "mem.json")
    File.WriteAllText(f, "{\"memory\":[" + item "preference" "Use short commits." + "]}")
    let run () =
        let o, e = new StringWriter(), new StringWriter()
        let code = MemoryCapture.runSessionHandoff r DateTime.UtcNow o e (Map.ofList [ "--session", "sess"; "--file", f ])
        code, o.ToString(), e.ToString()
    let c1, o1, _ = run ()
    Assert.Equal(0, c1)
    Assert.Contains("1 entries written", o1)
    let c2, _, _ = run ()
    Assert.Equal(0, c2)
    let es = entries r
    Assert.Equal(1, es.Length)
    Assert.Equal("preference", Memory.field "type" es.Head)
    Assert.Equal("handoff", Memory.field "origin" es.Head)
    Assert.Equal("sess", Memory.field "session" es.Head)

[<Fact>]
let ``session handoff with a malformed item is refused and writes nothing`` () =
    let r = tmp ()
    let f = Path.Combine(r, "mem.json")
    File.WriteAllText(f, "[" + item "fact" "Fine." + ",{\"type\":\"fact\"}]")
    let o, e = new StringWriter(), new StringWriter()
    let code = MemoryCapture.runSessionHandoff r DateTime.UtcNow o e (Map.ofList [ "--session", "sess"; "--file", f ])
    Assert.Equal(1, code)
    Assert.Contains("memory[1]", e.ToString())
    Assert.False(Directory.Exists(Memory.entriesDir r))

// ---------------------------------------------------------------------------
// T015 end to end, T021, T017 checkpoint, T018 verify listing
// ---------------------------------------------------------------------------

let private put (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private sections (root: string) = Memory.loadIndexAll root |> snd
let private runHandoffs (root: string) = sections root |> List.filter (fun r -> r.Source = "run_handoff")
let private sessionHandoffs (root: string) = sections root |> List.filter (fun r -> r.Source = "session_handoff")

/// The accept path of `step done`: `Steps.complete` needs a Spec Kit engine run, a gate ledger, gitleaks and a protected-area
/// print, so no test can drive it on a fixture. What it calls once the handoff is accepted and stamped is `acceptRun`
/// (`Steps.fs` calls nothing else for memory), and that is what runs here on a handoff written the way `step done` writes it.
let private acceptedHandoff (items: string list) =
    let h = JsonNode.Parse("{\"result\":\"done\",\"summary\":\"Built the walrus queue.\",\"memory\":[" + String.Join(",", items) + "]}").AsObject()
    h["accepted"] <- JsonValue.Create true
    h

[<Fact>]
let ``accept path: two memory items give two entries with run key and commit, the handoff is indexed once`` () =
    let r = tmp ()
    let rel = "_code_agent/s1/runs/implement/handoff.json"
    let h = acceptedHandoff [ item "decision" "Use SQLite."; item "dead_end" "Redis did not fit." ]
    put r rel (h.ToJsonString())
    Memory.reindexAll r |> ignore // an index exists, so accept refreshes it now
    let line = MemoryCapture.acceptRun r date 10 (prov "implement") h
    Assert.Contains("2 entries written", line)
    let es = entries r
    Assert.Equal(2, es.Length)
    for e in es do
        Assert.Equal("implement", Memory.field "run" e)
        Assert.Equal("abc1234", Memory.field "commit" e)
    let recs = runHandoffs r
    Assert.Equal(1, recs.Length)
    Assert.Equal(rel, recs.Head.Path)
    // accepting again: no duplicate entry, no second record
    let again = MemoryCapture.acceptRun r date 10 (prov "implement") h
    Assert.Contains("already recorded", again)
    Assert.Equal(2, (entries r).Length)
    Assert.Equal(1, (runHandoffs r).Length)
    // the index holds tokens, never the text of the handoff
    Assert.DoesNotContain("walrus queue", File.ReadAllText(Memory.indexFile r))
    Assert.Contains("walrus", File.ReadAllText(Memory.indexFile r))

[<Fact>]
let ``accept path: a refused handoff writes no entry and is not indexed`` () =
    let r = tmp ()
    let bad = acceptedHandoff [ item "decision" "Fine."; "{\"type\":\"nope\",\"body\":\"x\",\"scope\":\"project\"}" ]
    // step done refuses on these problems and never calls acceptRun
    Assert.NotEmpty(MemoryCapture.handoffProblems date (prov "implement") bad)
    // what a refusal leaves on disk: the handoff moved aside, or one that was never stamped
    put r "_code_agent/s1/runs/implement/handoff.rejected.1.json" (bad.ToJsonString())
    let unstamped = JsonNode.Parse("{\"result\":\"done\",\"summary\":\"Unstamped walrus.\"}").AsObject()
    put r "_code_agent/s1/runs/review/handoff.json" (unstamped.ToJsonString())
    Memory.reindexAll r |> ignore
    Assert.Empty(entries r)
    Assert.Empty(runHandoffs r)

[<Fact>]
let ``a run handoff with a secret in it is not indexed`` () =
    let r = tmp ()
    let key = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"
    let h = acceptedHandoff []
    h["summary"] <- JsonValue.Create($"Key {key} was used.")
    put r "_code_agent/s1/runs/implement/handoff.json" (h.ToJsonString())
    Memory.reindexAll r |> ignore
    Assert.Empty(runHandoffs r)
    Assert.DoesNotContain("Zx9Qw3", File.ReadAllText(Memory.indexFile r))

[<Fact>]
let ``session handoff is indexed once; deleting the index and reindexing gives the same record`` () =
    let r = tmp ()
    let rel = Memory.sessionHandoffPath "sess"
    put r rel ("{\"memory\":[" + item "preference" "Use short commits." + "]}")
    let run () =
        let o, e = new StringWriter(), new StringWriter()
        MemoryCapture.runSessionHandoff r DateTime.UtcNow o e (Map.ofList [ "--session", "sess" ]) // --file defaults to the convention
    Assert.Equal(0, run ())
    Assert.Equal(0, run ())
    Assert.Equal(1, (entries r).Length)
    let recs = sessionHandoffs r
    Assert.Equal(1, recs.Length)
    Assert.Equal(rel, recs.Head.Path)
    Directory.Delete(Path.GetDirectoryName(Memory.indexFile r), true)
    Memory.reindexAll r |> ignore
    Assert.Equal<string list>([ rel ], sessionHandoffs r |> List.map (fun x -> x.Path))

[<Fact>]
let ``a refused session handoff and a file outside the convention path are not indexed`` () =
    let r = tmp ()
    put r (Memory.sessionHandoffPath "bad") ("[" + item "fact" "Fine." + ",{\"type\":\"fact\"}]")
    let o, e = new StringWriter(), new StringWriter()
    Assert.Equal(1, MemoryCapture.runSessionHandoff r DateTime.UtcNow o e (Map.ofList [ "--session", "bad" ]))
    put r "notes/other.json" ("[" + item "fact" "Elsewhere." + "]")
    Assert.Equal(0, MemoryCapture.runSessionHandoff r DateTime.UtcNow o e (Map.ofList [ "--session", "other"; "--file", "notes/other.json" ]))
    Assert.Equal(1, (entries r).Length)
    Memory.reindexAll r |> ignore
    Assert.Empty(sessionHandoffs r)

[<Fact>]
let ``recall ranks a handoff hit below an entry on a tie`` () =
    let r = tmp ()
    let b = "Quokka routing uses the ring."
    MemoryCapture.write r date 10 (prov "k1") (parse (handoff [ item "fact" b ])) |> Result.defaultWith failwith |> ignore
    // a handoff whose only indexed text is the same words, so both score alike
    put r (Memory.sessionHandoffPath "t") ("{\"memory\":[" + item "fact" b + "]}")
    let e = new StringWriter()
    let out = new StringWriter()
    Assert.Equal(0, Memory.runRecall r out e [ "quokka routing ring"; "--limit"; "5" ])
    let text = out.ToString()
    Assert.True(text.IndexOf "[entry]" >= 0 && text.IndexOf "[session_handoff]" > text.IndexOf "[entry]", text)

[<Fact>]
let ``checkpoint done captures the session handoff when its file exists and only then`` () =
    let r = tmp ()
    let run args =
        let o, e = new StringWriter(), new StringWriter()
        MemoryCapture.atCheckpoint r DateTime.UtcNow o e args, o.ToString()
    // no file: nothing happens
    Assert.False(fst (run [ "done"; "s1"; "p"; "st"; "sum" ]))
    put r (Memory.sessionHandoffPath "s1") ("{\"memory\":[" + item "decision" "Ship on Fridays." + "]}")
    // other subcommands do not capture
    Assert.False(fst (run [ "log"; "s1"; "p"; "st"; "text" ]))
    let ran, outText = run [ "done"; "s1"; "p"; "st"; "sum" ]
    Assert.True ran
    Assert.Contains("1 entries written", outText)
    Assert.Equal(1, (entries r).Length)
    Assert.Equal(1, (sessionHandoffs r).Length)

let private listing (rows: string list) (id: string) = rows |> List.tryFind (fun l -> l.Trim().StartsWith(id + " "))

let private fixtureRules () =
    // a fixture project catalog: only core/enforcement.yml, copied from the real one
    let cat = tmp ()
    let real = Agentic.Tool.Tests.SkillMetaTests.realCatalogRoot ()
    put cat "core/enforcement.yml" (File.ReadAllText(Path.Combine(real, "core", "enforcement.yml")))
    match Verify.loadRules cat with
    | Some(Ok rules) -> rules
    | other -> failwithf "enforcement.yml did not load: %A" other

[<Fact>]
let ``verify lists memory-capture-handoffs as partial with its enforcement points and gap sentence`` () =
    let rules = fixtureRules ()
    let row = listing (Verify.enforcementRows rules) "memory-capture-handoffs" |> Option.defaultWith (fun () -> failwith "row missing")
    Assert.Contains("partial", row)
    Assert.Contains("agentic-tool step done", row)
    Assert.Contains("agentic-tool memory add --session-handoff", row)
    let gap = listing (Verify.enforcementSummary rules) "memory-capture-handoffs" |> Option.defaultWith (fun () -> failwith "gap missing")
    Assert.Contains("partial", gap)
    Assert.Contains("no hook runs at session end on any host today", gap)
    Assert.Empty(Verify.ruleFindings rules)
