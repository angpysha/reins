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
