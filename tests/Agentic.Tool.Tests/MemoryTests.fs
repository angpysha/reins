module Agentic.Tool.Tests.MemoryTests

open System
open System.IO
open Xunit
open Agentic.Tool

let private tmp () =
    let d = Path.Combine(Path.GetTempPath(), "memory-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory d |> ignore
    d

let private mem (root: string) (args: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = Memory.runMemory root DateTime.UtcNow o e args
    code, o.ToString(), e.ToString()

let private recall (root: string) (args: string list) =
    let o, e = new StringWriter(), new StringWriter()
    let code = Memory.runRecall root o e args
    code, o.ToString(), e.ToString()

let private add (root: string) (args: string list) =
    let code, o, e = mem root ("add" :: args)
    Assert.True((code = 0), e)
    o.Trim().Substring("added ".Length)

[<Fact>]
let ``add list show edit delete round trip`` () =
    let r = tmp ()
    let i = add r [ "--type"; "decision"; "--body"; "We use PostgreSQL for storage." ]
    Assert.True(File.Exists(Path.Combine(r, ".agents", "memory", "entries", i + ".md")))
    let _, l, _ = mem r [ "list" ]
    Assert.Contains(i, l)
    let _, s, _ = mem r [ "show"; i ]
    Assert.Contains("PostgreSQL", s)
    Assert.Contains("author=human", s)
    Assert.Equal(0, (let c, _, _ = mem r [ "edit"; i; "--body"; "We use SQLite for storage." ] in c))
    let _, s2, _ = mem r [ "show"; i ]
    Assert.Contains("SQLite", s2)
    Assert.DoesNotContain("PostgreSQL", s2)
    Assert.Equal(0, (let c, _, _ = mem r [ "delete"; i ] in c))
    Assert.False(File.Exists(Path.Combine(r, ".agents", "memory", "entries", i + ".md")))
    let c, _, e = mem r [ "show"; i ]
    Assert.Equal(1, c)
    Assert.Contains("no entry", e)

[<Fact>]
let ``invalid type scope state and missing scope ref are rejected`` () =
    let r = tmp ()
    for args, text in
        [ [ "--type"; "idea"; "--body"; "x" ], "type"
          [ "--type"; "fact"; "--scope"; "galaxy"; "--body"; "x" ], "scope"
          [ "--type"; "fact"; "--state"; "maybe"; "--body"; "x" ], "state"
          [ "--type"; "fact"; "--scope"; "feature"; "--body"; "x" ], "scope-ref" ] do
        let c, _, e = mem r ("add" :: args)
        Assert.Equal(1, c)
        Assert.Contains(text, e)
    let c, _, _ = mem r [ "add"; "--type"; "fact"; "--scope"; "feature"; "--scope-ref"; "016-session-memory"; "--body"; "ok" ]
    Assert.Equal(0, c)
    let i = add r [ "--type"; "fact"; "--body"; "ok" ]
    let c2, _, _ = mem r [ "edit"; i; "--type"; "nonsense" ]
    Assert.Equal(1, c2)

[<Fact>]
let ``secret in body or field is refused and not echoed`` () =
    let r = tmp ()
    let secret = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1" + "Hf6Jg4Ys0Pe3Uaq"
    let c, _, e = mem r [ "add"; "--type"; "fact"; "--body"; "token is " + secret ]
    Assert.Equal(1, c)
    Assert.Contains("secret rule", e)
    Assert.DoesNotContain(secret, e)
    let c2, _, e2 = mem r [ "add"; "--type"; "fact"; "--body"; "fine"; "--session"; secret ]
    Assert.Equal(1, c2)
    Assert.DoesNotContain(secret, e2)
    let i = add r [ "--type"; "fact"; "--body"; "fine" ]
    let c3, _, e3 = mem r [ "edit"; i; "--body"; "key " + secret ]
    Assert.Equal(1, c3)
    Assert.DoesNotContain(secret, e3)
    let _, s, _ = mem r [ "show"; i ]
    Assert.Contains("fine", s)
    let all = Directory.GetFiles(Path.Combine(r, ".agents"), "*", SearchOption.AllDirectories) |> Array.map File.ReadAllText
    Assert.True(all |> Array.forall (fun t -> not (t.Contains secret)))

[<Fact>]
let ``supersede keeps and marks the old entry`` () =
    let r = tmp ()
    let a = add r [ "--type"; "decision"; "--body"; "Use REST for the api." ]
    let b = add r [ "--type"; "decision"; "--body"; "Use gRPC for the api."; "--supersedes"; a ]
    let _, s, _ = mem r [ "show"; a ]
    Assert.Contains($"superseded-by={b}", s)
    let text = File.ReadAllText(Path.Combine(r, ".agents", "memory", "entries", a + ".md"))
    Assert.Contains($"superseded_by: {b}", text)
    let _, l, _ = recall r [ "api" ]
    Assert.Contains(b, l)
    Assert.DoesNotContain(a, l)
    let _, la, _ = recall r [ "api"; "--all" ]
    Assert.Contains(a, la)
    // deleting the newer entry brings the old one back
    mem r [ "delete"; b ] |> ignore
    let _, l2, _ = recall r [ "api" ]
    Assert.Contains(a, l2)
    Assert.DoesNotContain("superseded_by", File.ReadAllText(Path.Combine(r, ".agents", "memory", "entries", a + ".md")))
    let c, _, e = mem r [ "add"; "--type"; "fact"; "--body"; "x"; "--supersedes"; "m-none" ]
    Assert.Equal(1, c)
    Assert.Contains("no entry", e)

[<Fact>]
let ``recall honours filters and returns only accepted entries`` () =
    let r = tmp ()
    let d = add r [ "--type"; "decision"; "--body"; "Cache invalidation uses a version stamp." ]
    let f = add r [ "--type"; "fact"; "--scope"; "session"; "--scope-ref"; "s-1"; "--body"; "Cache lives in redis." ]
    let p = add r [ "--type"; "fact"; "--state"; "proposed"; "--origin"; "chat_import"; "--chat-host"; "claude"; "--chat-session"; "c1"; "--chat-turn"; "2026-01-01T00:00:00Z"; "--body"; "Cache is proposed only." ]
    let x = add r [ "--type"; "fact"; "--state"; "rejected"; "--body"; "Cache was rejected." ]
    let _, o, _ = recall r [ "cache" ]
    Assert.Contains(d, o)
    Assert.Contains(f, o)
    Assert.DoesNotContain(p, o)
    Assert.DoesNotContain(x, o)
    Assert.Contains("author=human", o)
    let _, o2, _ = recall r [ "cache"; "--scope"; "session" ]
    Assert.Contains(f, o2)
    Assert.DoesNotContain(d, o2)
    let _, o3, _ = recall r [ "cache"; "--type"; "decision" ]
    Assert.Contains(d, o3)
    Assert.DoesNotContain(f, o3)
    let _, o4, _ = recall r [ "cache"; "--all" ]
    Assert.Contains(p, o4)
    Assert.Contains(x, o4)
    let _, o5, _ = recall r [ "cache"; "--limit"; "1" ]
    Assert.Contains("1 hits", o5)
    let c, _, _ = recall r [ "cache"; "--scope"; "bogus" ]
    Assert.Equal(1, c)
    let _, o6, _ = recall r [ "unrelatedterm" ]
    Assert.Contains("0 hits", o6)

[<Fact>]
let ``SC-001 rebuilt index gives identical recall`` () =
    let r = tmp ()
    for (t, b) in [ "decision", "Deploy with blue green releases."; "fact", "Releases are tagged weekly."; "dead_end", "Canary releases failed on the old cluster." ] do
        add r [ "--type"; t; "--body"; b ] |> ignore
    let _, before, _ = recall r [ "releases"; "--all" ]
    Assert.True(File.Exists(Memory.indexFile r))
    Directory.Delete(Path.Combine(r, ".agents", "memory", "index"), true)
    let _, after, _ = recall r [ "releases"; "--all" ]
    Assert.True(File.Exists(Memory.indexFile r))
    Assert.Equal(before, after)
    mem r [ "reindex" ] |> ignore
    let _, again, _ = recall r [ "releases"; "--all" ]
    Assert.Equal(before, again)

[<Fact>]
let ``index is rebuilt when entries change`` () =
    let r = tmp ()
    let i = add r [ "--type"; "fact"; "--body"; "Alpha is first." ]
    recall r [ "alpha" ] |> ignore
    mem r [ "edit"; i; "--body"; "Omega is last." ] |> ignore
    let _, o, _ = recall r [ "omega" ]
    Assert.Contains(i, o)
    let _, o2, _ = recall r [ "alpha" ]
    Assert.Contains("0 hits", o2)
    // a hand edit of the file is picked up too
    let p = Path.Combine(r, ".agents", "memory", "entries", i + ".md")
    File.WriteAllText(p, File.ReadAllText(p).Replace("Omega", "Zeta"))
    let _, o3, _ = recall r [ "zeta" ]
    Assert.Contains(i, o3)

[<Fact>]
let ``memory directory is git-ignored by itself`` () =
    let r = tmp ()
    add r [ "--type"; "fact"; "--body"; "x1" ] |> ignore
    let g = Path.Combine(r, ".agents", "memory", ".gitignore")
    Assert.True(File.Exists g)
    Assert.Contains("*", File.ReadAllText g)
    Assert.False(File.Exists(Path.Combine(r, ".gitignore")))

[<Fact>]
let ``bad ids cannot escape the entries folder`` () =
    let r = tmp ()
    let c, _, _ = mem r [ "show"; "../../x" ]
    Assert.Equal(1, c)
    let c2, _, _ = mem r [ "delete"; "..\\x" ]
    Assert.Equal(1, c2)
