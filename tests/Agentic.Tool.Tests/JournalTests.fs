module Agentic.Tool.Tests.JournalTests

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool.Journal

let private payload (json: string) = JsonNode.Parse(json).AsObject()

let private tempFile () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-journal-" + Guid.NewGuid().ToString("N"))
    Path.Combine(dir, "sub", "events.jsonl")

let private cleanup (path: string) =
    let root = Path.GetDirectoryName(Path.GetDirectoryName(path))
    if Directory.Exists(root) then Directory.Delete(root, true)

/// Captured from the pre-T033 `checkpoint event <s> role_resolved --agent developer '<payload>'` output,
/// with the timestamp fixed. `at` is the only field that varies.
let private baselineLine =
    "{\"at\":\"2026-11-23T20:07:32Z\",\"type\":\"role_resolved\",\"agent\":\"developer\",\"payload\":{\"key\":\"x\",\"n\":1,\"nested\":{\"a\":[1,2]}}}"

[<Fact>]
let ``encode matches the pre-journal checkpoint event line byte for byte`` () =
    let e =
        { At = "2026-11-23T20:07:32Z"
          Type = "role_resolved"
          Agent = Some "developer"
          Payload = payload "{\"key\":\"x\",\"n\":1,\"nested\":{\"a\":[1,2]}}" }
    Assert.Equal(baselineLine, encode e)

[<Fact>]
let ``encode leaves out a blank or missing agent and keeps field order`` () =
    let p = payload "{\"k\":1}"
    let line a = encode { At = "t"; Type = "gate"; Agent = a; Payload = p }
    Assert.Equal("{\"at\":\"t\",\"type\":\"gate\",\"payload\":{\"k\":1}}", line None)
    Assert.Equal("{\"at\":\"t\",\"type\":\"gate\",\"payload\":{\"k\":1}}", line (Some "  "))
    Assert.Equal("{\"at\":\"t\",\"type\":\"gate\",\"agent\":\"coordinator\",\"payload\":{\"k\":1}}", line (Some "coordinator"))

[<Fact>]
let ``parse round trips an encoded event`` () =
    match parseLine baselineLine with
    | Event e ->
        Assert.Equal("role_resolved", e.Type)
        Assert.Equal(Some "developer", e.Agent)
        Assert.Equal(baselineLine, encode e)
    | other -> failwithf "unexpected %A" other

[<Fact>]
let ``append then read all round trip in a temp dir`` () =
    let path = tempFile ()
    try
        append path { At = "t1"; Type = "run_opened"; Agent = None; Payload = payload "{\"key\":\"a\"}" }
        append path { At = "t2"; Type = "run_closed"; Agent = Some "developer"; Payload = payload "{\"key\":\"a\"}" }
        let events, bad = readAll path
        Assert.Empty(bad)
        Assert.Equal<string list>([ "run_opened"; "run_closed" ], events |> List.map (fun e -> e.Type))
        Assert.Equal<string list>([ "run_closed" ], filterByType "run_closed" events |> List.map (fun e -> e.Type))
        Assert.Equal(1, (filterByType "run_opened" events).Length)
        Assert.Empty(filterByType "nope" events)
    finally
        cleanup path

[<Fact>]
let ``written file uses lf line endings only`` () =
    let path = tempFile ()
    try
        append path { At = "t1"; Type = "a"; Agent = None; Payload = payload "{}" }
        append path { At = "t2"; Type = "b"; Agent = None; Payload = payload "{}" }
        let text = File.ReadAllText(path)
        Assert.DoesNotContain("\r", text)
        Assert.EndsWith("\n", text)
        Assert.Equal(2, text.Split('\n').Length - 1)
    finally
        cleanup path

[<Fact>]
let ``missing file reads as empty`` () =
    let events, bad = readAll (tempFile ())
    Assert.Empty(events)
    Assert.Empty(bad)

[<Fact>]
let ``malformed lines are skipped and reported with their line number`` () =
    let text =
        "{\"at\":\"t1\",\"type\":\"a\",\"payload\":{}}\n"
        + "{ broken\n"
        + "\n"
        + "[1,2]\n"
        + "{\"at\":\"t2\",\"type\":\"b\"}\n"
        + "{\"at\":\"t3\",\"type\":\"c\",\"payload\":{}}\n"
    let events, bad = parseText text
    Assert.Equal<string list>([ "a"; "c" ], events |> List.map (fun e -> e.Type))
    Assert.Equal<int list>([ 2; 4; 5 ], bad |> List.map (fun b -> b.LineNo))
    Assert.Equal("{ broken", bad[0].Text)

[<Fact>]
let ``malformed line in a file is skipped and reported`` () =
    let path = tempFile ()
    try
        append path { At = "t1"; Type = "a"; Agent = None; Payload = payload "{}" }
        appendLine path "not json at all"
        append path { At = "t2"; Type = "b"; Agent = None; Payload = payload "{}" }
        let events, bad = readAll path
        Assert.Equal(2, events.Length)
        Assert.Equal(1, bad.Length)
        Assert.Equal(2, bad[0].LineNo)
    finally
        cleanup path

[<Fact>]
let ``crlf journals parse the same as lf`` () =
    let text = "{\"at\":\"t1\",\"type\":\"a\",\"payload\":{}}\r\n{\"at\":\"t2\",\"type\":\"b\",\"payload\":{}}\r\n"
    let events, bad = parseText text
    Assert.Empty(bad)
    Assert.Equal<string list>([ "a"; "b" ], events |> List.map (fun e -> e.Type))

[<Fact>]
let ``older log lines without a type are skipped silently`` () =
    let text =
        "{\"ts\":\"t\",\"phase\":\"p\",\"step\":\"s\",\"agent\":\"a\",\"event\":\"e\",\"summary\":\"x\"}\n"
        + "{\"at\":\"t1\",\"type\":\"a\",\"payload\":{}}\n"
    let events, bad = parseText text
    Assert.Equal(1, events.Length)
    Assert.Empty(bad)
