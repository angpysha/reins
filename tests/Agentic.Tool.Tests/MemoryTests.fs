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
    let _, o, _ = recall r [ "cache"; "--session"; "s-1" ]
    Assert.Contains(d, o)
    Assert.Contains(f, o)
    Assert.DoesNotContain(p, o)
    Assert.DoesNotContain(x, o)
    Assert.Contains("author=human", o)
    let _, o2, _ = recall r [ "cache"; "--scope"; "session"; "--session"; "s-1" ]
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

// ---------------------------------------------------------------------------
// T006: body limit and full round trip
// ---------------------------------------------------------------------------

let private addRaw (r: string) (body: string) = mem r [ "add"; "--type"; "fact"; "--body"; body ]

[<Fact>]
let ``body of two sentences is accepted and three are refused`` () =
    let r = tmp ()
    Assert.Equal(0, (let c, _, _ = addRaw r "We use PostgreSQL. It runs on port 5432." in c))
    Assert.Equal(0, (let c, _, _ = addRaw r "Is it fast? Yes it is!" in c))
    let c, _, e = addRaw r "One thing. Two things. Three things."
    Assert.Equal(1, c)
    Assert.Contains("sentences", e)
    Assert.Equal(3, Memory.sentenceCount "One thing. Two things! 3 things?")

[<Fact>]
let ``body full of dotted paths and versions counts as one sentence`` () =
    let r = tmp ()
    let body = "Entries live in .agents/memory/entries/m-1.md and v1.2 of src/Agentic.Tool/Memory.fs reads them, e.g. x.y and a.b.c."
    Assert.Equal(1, Memory.sentenceCount body)
    Assert.Equal(0, (let c, _, _ = addRaw r body in c))

[<Fact>]
let ``body over 400 characters is refused`` () =
    let r = tmp ()
    let c, _, e = addRaw r (String.replicate 41 "abcdefghi ")
    Assert.Equal(1, c)
    Assert.Contains("400", e)
    Assert.Equal(0, (let c, _, _ = addRaw r (String.replicate 39 "abcdefghi " + "end") in c))

[<Fact>]
let ``round trip keeps every field including provenance origin and chat reference`` () =
    let r = tmp ()
    let old = add r [ "--type"; "fact"; "--body"; "Old fact." ]
    let args =
        [ "--type"; "decision"; "--scope"; "feature"; "--scope-ref"; "016-x"; "--state"; "proposed"; "--origin"; "chat_import"
          "--author"; "agent"; "--date"; "2026-12-01"; "--session"; "s-9"; "--run"; "run-3"; "--commit"; "abc1234"
          "--chat-host"; "claude"; "--chat-session"; "c-77"; "--chat-turn"; "2026-12-01T10:00:00Z"; "--supersedes"; old
          "--body"; "Use REST. Keep it simple." ]
    let i = add r args
    let entries, bad = Memory.loadAll r
    Assert.Empty bad
    let e = entries |> List.find (fun e -> Memory.id e = i)
    for (k, v) in
        [ "type", "decision"; "scope", "feature"; "scope_ref", "016-x"; "state", "proposed"; "origin", "chat_import"; "author", "agent"
          "date", "2026-12-01"; "session", "s-9"; "run", "run-3"; "commit", "abc1234"; "chat_host", "claude"; "chat_session", "c-77"
          "chat_turn", "2026-12-01T10:00:00Z"; "supersedes", old ] do
        Assert.Equal(v, Memory.field k e)
    Assert.Equal("Use REST. Keep it simple.", e.Body)
    let _, s, _ = mem r [ "show"; i ]
    for t in [ "origin=chat_import"; "author=agent"; "session=s-9"; "run=run-3"; "commit=abc1234"; "chat_host=claude"; "chat_session=c-77"; "chat_turn=2026-12-01T10:00:00Z"; $"supersedes={old}"; "Keep it simple." ] do
        Assert.Contains(t, s)

// ---------------------------------------------------------------------------
// T008: git-ignore and location
// ---------------------------------------------------------------------------

let private runGit (cwd: string) (args: string list) =
    let r = Tools.runArgv "git" args cwd 30000
    Assert.True((r.ExitCode = Some 0), "git " + String.concat " " args + " failed: " + r.Output)
    r

let private gitRepo () =
    let r = tmp ()
    runGit r [ "init"; "-q" ] |> ignore
    runGit r [ "config"; "user.email"; "t@example.com" ] |> ignore
    runGit r [ "config"; "user.name"; "t" ] |> ignore
    File.WriteAllText(Path.Combine(r, "a.txt"), "a")
    runGit r [ "add"; "-A" ] |> ignore
    runGit r [ "commit"; "-q"; "-m"; "init" ] |> ignore
    r

[<Fact>]
let ``git status shows nothing under agents memory after entries are written`` () =
    let r = gitRepo ()
    add r [ "--type"; "fact"; "--body"; "Stored locally." ] |> ignore
    recall r [ "stored" ] |> ignore
    Assert.True(Directory.Exists(Path.Combine(r, ".agents", "memory", "entries")))
    let st = runGit r [ "status"; "--porcelain"; "--untracked-files=all" ]
    Assert.DoesNotContain(".agents", st.Output)

[<Fact>]
let ``entries are shared between the main checkout and a linked worktree`` () =
    let main = gitRepo ()
    let wt = Path.Combine(tmp (), "wt")
    runGit main [ "worktree"; "add"; "-q"; "-b"; "side"; wt ] |> ignore
    Assert.True(File.Exists(Path.Combine(wt, ".git")))
    // as the command runs: only the worktree is open to it, and the memory lies outside
    let fromWt = PathSafety.withRoot wt (fun () -> add wt [ "--type"; "fact"; "--body"; "Added from the worktree." ])
    let fromMain = add main [ "--type"; "fact"; "--body"; "Added from the main checkout." ]
    Assert.False(Directory.Exists(Path.Combine(wt, ".agents")))
    let _, lm, _ = mem main [ "list" ]
    Assert.Contains(fromWt, lm)
    let _, lw, _ = mem wt [ "list" ]
    Assert.Contains(fromMain, lw)
    let _, rw, _ = recall wt [ "main"; "checkout" ]
    Assert.Contains(fromMain, rw)
    let st = runGit main [ "status"; "--porcelain"; "--untracked-files=all" ]
    Assert.DoesNotContain(".agents", st.Output)

[<Fact>]
let ``apply ignore list holds agents memory and ensureIgnored writes it`` () =
    Assert.Contains(".agents/memory/", Apply.ignoreEntries)
    let r = gitRepo ()
    let lines = Apply.ensureIgnored r Apply.ignoreEntries
    Assert.NotEmpty lines
    Assert.Contains(".agents/memory/", File.ReadAllText(Path.Combine(r, ".gitignore")))
    Assert.DoesNotContain(".agents/memory/", Apply.missingIgnores (File.ReadAllText(Path.Combine(r, ".gitignore"))) Apply.ignoreEntries)

// ---------------------------------------------------------------------------
// T009: delete of a superseded entry
// ---------------------------------------------------------------------------

let private supersedePair () =
    let r = tmp ()
    let a = add r [ "--type"; "decision"; "--body"; "Use REST for the api." ]
    let b = add r [ "--type"; "decision"; "--body"; "Use gRPC for the api."; "--supersedes"; a ]
    r, a, b

[<Fact>]
let ``delete of an entry another entry supersedes is refused and names it`` () =
    let r, a, b = supersedePair ()
    let c, _, e = mem r [ "delete"; a ]
    Assert.Equal(1, c)
    Assert.Contains(b, e)
    Assert.True(File.Exists(Path.Combine(r, ".agents", "memory", "entries", a + ".md")))

[<Fact>]
let ``delete with force removes the entry and the dangling supersedes reference`` () =
    let r, a, b = supersedePair ()
    let c, _, _ = mem r [ "delete"; a; "--force" ]
    Assert.Equal(0, c)
    Assert.False(File.Exists(Path.Combine(r, ".agents", "memory", "entries", a + ".md")))
    let text = File.ReadAllText(Path.Combine(r, ".agents", "memory", "entries", b + ".md"))
    Assert.DoesNotContain("supersedes", text)
    let entries, bad = Memory.loadAll r
    Assert.Empty bad
    Assert.Equal(1, entries.Length)

[<Fact>]
let ``deleting the superseding entry is allowed and clears the mark`` () =
    let r, a, b = supersedePair ()
    Assert.Contains("superseded_by", File.ReadAllText(Path.Combine(r, ".agents", "memory", "entries", a + ".md")))
    let c, _, _ = mem r [ "delete"; b ]
    Assert.Equal(0, c)
    Assert.DoesNotContain("superseded_by", File.ReadAllText(Path.Combine(r, ".agents", "memory", "entries", a + ".md")))

// ---------------------------------------------------------------------------
// T011: scope resolution
// ---------------------------------------------------------------------------

[<Fact>]
let ``session scope entry is returned only for its own session`` () =
    let r = tmp ()
    let s = add r [ "--type"; "fact"; "--scope"; "session"; "--scope-ref"; "s-1"; "--body"; "Zebra note." ]
    let p = add r [ "--type"; "fact"; "--body"; "Zebra project note." ]
    let _, none, _ = recall r [ "zebra" ]
    Assert.DoesNotContain(s, none)
    Assert.Contains(p, none)
    let _, other, _ = recall r [ "zebra"; "--session"; "s-2" ]
    Assert.DoesNotContain(s, other)
    let _, own, _ = recall r [ "zebra"; "--session"; "s-1" ]
    Assert.Contains(s, own)

[<Fact>]
let ``feature scope entry is returned only for its feature`` () =
    let r = tmp ()
    let f = add r [ "--type"; "fact"; "--scope"; "feature"; "--scope-ref"; "016-session-memory"; "--body"; "Yak note." ]
    let _, none, _ = recall r [ "yak" ]
    Assert.DoesNotContain(f, none)
    let _, other, _ = recall r [ "yak"; "--feature"; "017-local-review" ]
    Assert.DoesNotContain(f, other)
    let _, own, _ = recall r [ "yak"; "--feature"; "016-session-memory" ]
    Assert.Contains(f, own)
    // the current feature comes from .specify/feature.json when --feature is not given
    Directory.CreateDirectory(Path.Combine(r, ".specify")) |> ignore
    File.WriteAllText(Path.Combine(r, ".specify", "feature.json"), """{ "feature_directory": "specs/016-session-memory" }""")
    let _, fromFile, _ = recall r [ "yak" ]
    Assert.Contains(f, fromFile)
    File.WriteAllText(Path.Combine(r, ".specify", "feature.json"), """{ "feature_directory": "specs/017-local-review" }""")
    let _, wrong, _ = recall r [ "yak" ]
    Assert.DoesNotContain(f, wrong)

[<Fact>]
let ``all-scopes returns entries of every scope`` () =
    let r = tmp ()
    let s = add r [ "--type"; "fact"; "--scope"; "session"; "--scope-ref"; "s-1"; "--body"; "Owl note." ]
    let f = add r [ "--type"; "fact"; "--scope"; "feature"; "--scope-ref"; "016-x"; "--body"; "Owl feature note." ]
    let p = add r [ "--type"; "fact"; "--body"; "Owl project note." ]
    let _, o, _ = recall r [ "owl"; "--all-scopes" ]
    for i in [ s; f; p ] do
        Assert.Contains(i, o)

// ---------------------------------------------------------------------------
// Increment C: documents as index sources (T019, T020, T022, T023, T025, T026)
// ---------------------------------------------------------------------------

let private write (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel)
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private docsFixture () =
    let r = tmp ()
    write r "specs/001-demo/spec.md" "# Demo spec\n\nIntro words.\n\n## Storage\n\nThe zebrafish cache lives in memory only.\n\n## Limits\n\nLimits are generous and unremarkable.\n"
    write r "specs/001-demo/plan.md" "# Plan\n\n## Approach\n\nBuild the walrus module first.\n"
    write r "specs/001-demo/tasks.md" "# Tasks\n\n- [ ] T001 Write the narwhal parser\n"
    write r "docs/adr/0001-db.md" "# Use SQLite\n\n## Decision\n\nWe pick SQLite for the pangolin store.\n"
    write r "GLOSSARY.md" "# Glossary\n\n## Quokka\n\nA small marsupial used as a term.\n"
    r

[<Fact>]
let ``documents give one record per section with source path and heading`` () =
    let r = docsFixture ()
    let res = Memory.reindexAll r
    let recs = Memory.loadIndexAll r |> snd
    Assert.Equal(res.Sections, recs.Length)
    Assert.All(recs, fun x -> Assert.False(String.IsNullOrEmpty x.Source); Assert.False(String.IsNullOrEmpty x.Path); Assert.False(String.IsNullOrEmpty x.Heading); Assert.False(String.IsNullOrEmpty x.Hash))
    let sources = recs |> List.map (fun x -> x.Source) |> List.distinct |> List.sort
    Assert.Equal<string list>([ "adr"; "glossary"; "plan"; "spec"; "tasks" ], sources)
    Assert.Contains(recs, fun x -> x.Source = "spec" && x.Path = "specs/001-demo/spec.md" && x.Heading = "Storage")
    // a project without a glossary just has no glossary records
    File.Delete(Path.Combine(r, "GLOSSARY.md"))
    let recs2 = Memory.loadIndexAll r |> snd
    Assert.DoesNotContain(recs2, fun x -> x.Source = "glossary")

[<Fact>]
let ``the handoff sources are defined but nothing is indexed for them`` () =
    Assert.Contains("run_handoff", MemoryDocs.sources)
    Assert.Contains("session_handoff", MemoryDocs.sources)
    Assert.Equal(8, MemoryDocs.sources.Length)
    let r = docsFixture ()
    let c, o, _ = recall r [ "zebrafish"; "--source"; "run_handoff" ]
    Assert.Equal(0, c)
    Assert.Contains("0 hits", o)
    let c2, _, e2 = recall r [ "zebrafish"; "--source"; "bogus" ]
    Assert.Equal(1, c2)
    Assert.Contains("--source", e2)

[<Fact>]
let ``editing one section re-indexes only that section and a renamed heading drops the old record`` () =
    let r = docsFixture ()
    let first = Memory.reindexAll r
    Assert.Equal(first.Sections, first.Reindexed.Length) // the first build indexes every section
    let again = Memory.reindexAll r
    Assert.Empty again.Reindexed
    let spec = Path.Combine(r, "specs/001-demo/spec.md")
    File.WriteAllText(spec, File.ReadAllText(spec).Replace("zebrafish cache", "okapi cache"))
    // recall alone notices the change and re-indexes that one section
    let _, o, _ = recall r [ "okapi" ]
    Assert.Contains("[spec] specs/001-demo/spec.md § Storage", o)
    let after = Memory.reindexAll r
    Assert.Empty after.Reindexed // recall already did it; nothing else changed
    File.WriteAllText(spec, File.ReadAllText(spec).Replace("Limits are generous", "Limits are tight"))
    let r2 = Memory.reindexAll r
    Assert.Equal<string list>([ "specs/001-demo/spec.md#Limits" ], r2.Reindexed)
    File.WriteAllText(spec, File.ReadAllText(spec).Replace("## Storage", "## Persistence"))
    let r3 = Memory.reindexAll r
    Assert.Equal<string list>([ "specs/001-demo/spec.md#Persistence" ], r3.Reindexed)
    Assert.Equal(1, r3.Dropped)
    let recs = Memory.loadIndexAll r |> snd
    Assert.DoesNotContain(recs, fun x -> x.Heading = "Storage")

[<Fact>]
let ``every hit shows its source and --source filters`` () =
    let r = docsFixture ()
    add r [ "--type"; "decision"; "--body"; "The narwhal and the walrus share a cache." ] |> ignore
    let _, all, _ = recall r [ "narwhal walrus cache"; "--limit"; "10" ]
    let heads = all.Split('\n') |> Array.map (fun l -> l.TrimEnd('\r')) |> Array.filter (fun l -> l <> "" && not (l.StartsWith " ") && not (l.EndsWith " hits"))
    Assert.True(heads.Length >= 3)
    Assert.All(heads, fun l -> Assert.Matches(@"^\[(spec|plan|tasks|glossary|adr|run_handoff|session_handoff|entry)\] ", l))
    Assert.Contains("[entry] ", all)
    Assert.Contains("[plan] ", all)
    Assert.Contains("[tasks] ", all)
    let _, onlyPlan, _ = recall r [ "narwhal walrus cache"; "--source"; "plan" ]
    Assert.Contains("[plan] ", onlyPlan)
    Assert.DoesNotContain("[tasks]", onlyPlan)
    Assert.DoesNotContain("[entry]", onlyPlan)
    let _, onlyEntry, _ = recall r [ "narwhal walrus cache"; "--source"; "entry" ]
    Assert.DoesNotContain("[plan]", onlyEntry)
    Assert.Contains("[entry] ", onlyEntry)
    // the text of a hit comes from the file
    Assert.Contains("Build the walrus module first.", onlyPlan)

[<Fact>]
let ``authority breaks ties spec plan adr then entries then handoffs`` () =
    let a = MemoryDocs.authority
    Assert.True(a "spec" = a "plan" && a "plan" = a "adr")
    Assert.True(a "adr" < a "entry")
    Assert.True(a "entry" < a "run_handoff")
    Assert.True(a "run_handoff" = a "session_handoff")
    // identical text in an entry and an ADR section: the ADR hit comes first
    let r = tmp ()
    write r "docs/adr/0001-x.md" "# Note\n\nGryphon\n"
    add r [ "--type"; "fact"; "--body"; "Gryphon" ] |> ignore
    let _, o, _ = recall r [ "gryphon" ]
    Assert.True(o.IndexOf "[adr]" < o.IndexOf "[entry]", o)

[<Fact>]
let ``SC-001 deleting the index and rebuilding gives identical recall over entries and documents`` () =
    let r = docsFixture ()
    add r [ "--type"; "decision"; "--body"; "We keep the pangolin store in SQLite." ] |> ignore
    add r [ "--type"; "fact"; "--body"; "The quokka glossary term is small." ] |> ignore
    let queries = [ [ "pangolin" ]; [ "sqlite store" ]; [ "zebrafish cache" ]; [ "quokka" ]; [ "narwhal parser" ]; [ "walrus"; "--source"; "plan" ]; [ "limits" ] ]
    let run () = queries |> List.map (fun q -> let _, o, _ = recall r q in o)
    let before = run ()
    Assert.Contains(before, fun o -> o.Contains "[entry]")
    Assert.Contains(before, fun o -> o.Contains "[spec]")
    Directory.Delete(Path.GetDirectoryName(Memory.indexFile r), true)
    Assert.Equal<string list>(before, run ())
    Directory.Delete(Path.GetDirectoryName(Memory.indexFile r), true)
    Memory.reindexAll r |> ignore
    Assert.Equal<string list>(before, run ())

[<Fact>]
let ``SC-001 over all eight sources: entries, five documents and both handoffs`` () =
    let r = docsFixture ()
    add r [ "--type"; "decision"; "--body"; "We keep the pangolin store in SQLite." ] |> ignore
    // an accepted run handoff (stamped by step done), a refused one moved aside, and a session handoff
    write r "_code_agent/s1/runs/implement/handoff.json" "{\"result\":\"done\",\"summary\":\"Wired the axolotl scheduler.\",\"accepted\":true}"
    write r "_code_agent/s1/runs/implement/handoff.rejected.1.json" "{\"result\":\"done\",\"summary\":\"Refused ibex text.\",\"accepted\":true}"
    write r "_code_agent/s1/session-handoff.json" "{\"memory\":[{\"type\":\"preference\",\"body\":\"Prefer the heron naming.\",\"scope\":\"project\"}]}"
    let queries =
        [ [ "pangolin" ]; [ "sqlite store" ]; [ "zebrafish cache" ]; [ "quokka" ]; [ "narwhal parser" ]; [ "walrus"; "--source"; "plan" ]
          [ "axolotl scheduler" ]; [ "heron naming" ]; [ "ibex" ]; [ "scheduler"; "--source"; "run_handoff" ]
          [ "naming"; "--source"; "session_handoff" ]; [ "limits" ] ]
    let run () = queries |> List.map (fun q -> let _, o, _ = recall r q in o)
    let before = run ()
    // all eight sources are present (entries are in the same index file as the sections)
    let recs = Memory.loadIndexAll r |> snd
    let seen = (recs |> List.map (fun x -> x.Source)) @ [ "entry" ] |> List.distinct |> List.sort
    Assert.Equal<string list>(MemoryDocs.sources |> List.sort, seen)
    Assert.Contains(before, fun o -> o.Contains "[run_handoff]")
    Assert.Contains(before, fun o -> o.Contains "[session_handoff]")
    Assert.Contains(before, fun o -> o.Contains "[entry]")
    // a refused handoff is not a source
    Assert.DoesNotContain(before, fun o -> o.Contains "rejected")
    Directory.Delete(Path.GetDirectoryName(Memory.indexFile r), true)
    Assert.Equal<string list>(before, run ())
    Directory.Delete(Path.GetDirectoryName(Memory.indexFile r), true)
    Memory.reindexAll r |> ignore
    Assert.Equal<string list>(before, run ())
    // one record per handoff however often the index is rebuilt
    Memory.reindexAll r |> ignore
    Memory.reindexAll r |> ignore
    let recs2 = Memory.loadIndexAll r |> snd
    Assert.Equal(1, recs2 |> List.filter (fun x -> x.Source = "run_handoff") |> List.length)
    Assert.Equal(1, recs2 |> List.filter (fun x -> x.Source = "session_handoff") |> List.length)

[<Fact>]
let ``the index file holds no section text`` () =
    let r = docsFixture ()
    Memory.reindexAll r |> ignore
    let idx = File.ReadAllText(Memory.indexFile r)
    Assert.DoesNotContain("The zebrafish cache lives in memory only.", idx)
    Assert.DoesNotContain("zebrafish cache lives", idx)
    Assert.DoesNotContain("Build the walrus module first", idx)
    Assert.DoesNotContain("A small marsupial", idx)
    // the tokens, the heading and the path are there
    Assert.Contains("zebrafish", idx)
    Assert.Contains("specs/001-demo/spec.md", idx)
    Assert.Contains("Storage", idx)

let private git (dir: string) (args: string list) =
    let psi = Diagnostics.ProcessStartInfo("git", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false)
    for a in [ "-C"; dir; "-c"; "user.name=t"; "-c"; "user.email=t@example.com"; "-c"; "commit.gpgsign=false" ] @ args do
        psi.ArgumentList.Add a
    use p = Diagnostics.Process.Start psi
    let o = p.StandardOutput.ReadToEnd()
    p.StandardError.ReadToEnd() |> ignore
    p.WaitForExit()
    Assert.Equal(0, p.ExitCode)
    o.Trim()

[<Fact>]
let ``a cited file changed after the entry commit flags check`` () =
    let r = tmp ()
    git r [ "init"; "-q" ] |> ignore
    write r "src/Cache.fs" "let x = 1\n"
    write r "src/Other.fs" "let y = 1\n"
    git r [ "add"; "-A" ] |> ignore
    git r [ "commit"; "-q"; "-m"; "first" ] |> ignore
    let sha = git r [ "rev-parse"; "HEAD" ]
    add r [ "--type"; "fact"; "--commit"; sha; "--body"; "The eviction rule is in src/Cache.fs." ] |> ignore
    let _, before, _ = recall r [ "eviction" ]
    Assert.Contains("[entry] ", before)
    Assert.DoesNotContain("check", before)
    // an unrelated file changing does not flag it
    write r "src/Other.fs" "let y = 2\n"
    git r [ "commit"; "-q"; "-am"; "other" ] |> ignore
    let _, unrelated, _ = recall r [ "eviction" ]
    Assert.DoesNotContain("check", unrelated)
    // touching the cited file does
    write r "src/Cache.fs" "let x = 2\n"
    let _, dirty, _ = recall r [ "eviction" ]
    Assert.Contains("check: src/Cache.fs", dirty)
    git r [ "commit"; "-q"; "-am"; "cache" ] |> ignore
    let _, committed, _ = recall r [ "eviction" ]
    Assert.Contains("check: src/Cache.fs", committed)

[<Fact>]
let ``outside git there is no check flag`` () =
    let r = tmp ()
    write r "src/Cache.fs" "let x = 1\n"
    add r [ "--type"; "fact"; "--commit"; "abc1234"; "--body"; "The eviction rule is in src/Cache.fs." ] |> ignore
    let _, o, _ = recall r [ "eviction" ]
    Assert.Contains("[entry] ", o)
    Assert.DoesNotContain("check", o)

// ---------------------------------------------------------------------------
// Increment D (spec 016 T027-T031): recall in the loop
// ---------------------------------------------------------------------------

open System.Text.Json.Nodes

let private cardOf (task: string) =
    JsonNode.Parse($"{{\"step_id\":\"requirements\",\"role\":\"requirements\",\"task\":\"{task}\",\"inputs\":[\"spec.md\"]}}").AsObject()

let private found (root: string) (card: JsonObject) =
    Memory.recallSources root None (Some "s1") false (Some [ "entry" ]) (Steps.memoryBriefQuery card) None None false 5

let private baseBrief = "# Step requirements\n- card line\n\nHandoff schema: {}\n"

[<Fact>]
let ``T027 a fixture preference is listed in the brief by path with provenance and check`` () =
    let r = tmp ()
    let i = add r [ "--type"; "preference"; "--body"; "Prefer SQLite storage for the cache."; "--run"; "run-7" ]
    let f = found r (cardOf "choose cache storage")
    let block = Steps.memoryBlock f 1000
    Assert.Contains($"entry:{i}", block)
    Assert.Contains($".agents/memory/entries/{i}.md", block)
    for k in [ "author="; "origin="; "date="; "run=run-7"; "check=ok" ] do Assert.Contains(k, block)
    Assert.DoesNotContain("SQLite", block) // by path, not pasted
    let brief = Steps.withMemoryBlock baseBrief block
    Assert.True(brief.IndexOf("entry:") < brief.IndexOf("Handoff schema:"))

[<Fact>]
let ``T028 a changed cited file shows in the check state of the entry line`` () =
    let r = tmp ()
    add r [ "--type"; "fact"; "--body"; "Cache lives in src/Cache.fs." ] |> ignore
    let f = found r (cardOf "cache") |> List.map (fun x -> { x with Check = [ "src/Cache.fs" ] })
    Assert.Contains("check=changed: src/Cache.fs", Steps.memoryBlock f 1000)

[<Fact>]
let ``T027 a brief at its budget drops entries lowest ranked first and keeps the card`` () =
    let r = tmp ()
    let ids = [ for n in 1..4 -> add r [ "--type"; "decision"; "--body"; $"Cache storage choice number {n} uses SQLite." ] ]
    let f = found r (cardOf "cache storage choice")
    Assert.Equal(4, f.Length)
    let tok (t: string) = Budget.estTokens (Text.Encoding.UTF8.GetByteCount t)
    let full = Steps.memoryBlock f 100000
    let small = Steps.memoryBlock f (tok full - 45)
    Assert.True(tok small <= tok full - 45)
    Assert.Contains(Memory.citation (Memory.id f.Head.Indexed.Value.Entry), small)
    Assert.Contains("more not listed", small)
    let last = Memory.citation (Memory.id (List.last f).Indexed.Value.Entry)
    Assert.DoesNotContain(last, small)
    // the card is untouched and the block's tokens are part of the brief's tokens
    let brief = Steps.withMemoryBlock baseBrief small
    Assert.StartsWith("# Step requirements\n- card line\n", brief)
    Assert.EndsWith("Handoff schema: {}\n", brief)
    Assert.Equal(tok baseBrief + tok small, tok brief)
    // no room at all: nothing is added, the brief is the card
    Assert.Equal(baseBrief, Steps.withMemoryBlock baseBrief (Steps.memoryBlock f 0))
    ignore ids

[<Fact>]
let ``T027 the brief says in one short line when there are no entries and creates nothing`` () =
    let r = tmp ()
    Assert.False(Memory.hasEntries r)
    let block = Steps.memoryBlock [] 1000
    Assert.Equal(Steps.memoryNoneLine + "\n", block)
    Assert.True(Budget.estTokens (Text.Encoding.UTF8.GetByteCount block) <= 20)
    Assert.False(Directory.Exists(Path.Combine(r, ".agents", "memory")))
    // only accepted, in-scope entries are listed: a proposed one and another session's one are not
    add r [ "--type"; "preference"; "--state"; "proposed"; "--body"; "Prefer quokka caching." ] |> ignore
    add r [ "--type"; "preference"; "--scope"; "session"; "--scope-ref"; "other"; "--body"; "Prefer quokka caching." ] |> ignore
    Assert.Empty(found r (cardOf "quokka caching"))

let private estTok (t: string) = Budget.estTokens (Text.Encoding.UTF8.GetByteCount t)

[<Fact>]
let ``T027 briefWithMemory lists an accepted project preference as entry id with provenance and check`` () =
    let r = tmp ()
    let i = add r [ "--type"; "preference"; "--body"; "Prefer SQLite storage for the cache."; "--run"; "run-7" ]
    let out = Steps.briefWithMemory r "s1" (cardOf "choose cache storage") baseBrief 100000
    Assert.Contains($"entry:{i}", out)
    for k in [ "author="; "origin="; "date="; "run=run-7"; "check=ok" ] do Assert.Contains(k, out)
    Assert.True(out.IndexOf("entry:") < out.IndexOf("Handoff schema:"))
    Assert.StartsWith("# Step requirements\n- card line\n", out)

[<Fact>]
let ``T027 briefWithMemory lists session entries of the current session and not of another`` () =
    let r = tmp ()
    let mine = add r [ "--type"; "fact"; "--scope"; "session"; "--scope-ref"; "s1"; "--body"; "Quokka caching runs per session." ]
    let other = add r [ "--type"; "fact"; "--scope"; "session"; "--scope-ref"; "s2"; "--body"; "Quokka caching runs elsewhere." ]
    let out = Steps.briefWithMemory r "s1" (cardOf "quokka caching") baseBrief 100000
    Assert.Contains($"entry:{mine}", out)
    Assert.DoesNotContain($"entry:{other}", out)

[<Fact>]
let ``T027 briefWithMemory near the limit drops entries, keeps the card and stays within the limit`` () =
    let r = tmp ()
    for n in 1..4 do add r [ "--type"; "decision"; "--body"; $"Cache storage choice number {n} uses SQLite." ] |> ignore
    let card = cardOf "cache storage choice"
    let full = Steps.briefWithMemory r "s1" card baseBrief 100000
    let limit = estTok full - 45
    Assert.True(limit > estTok baseBrief)
    let out = Steps.briefWithMemory r "s1" card baseBrief limit
    Assert.True(estTok out <= limit)
    Assert.Contains("more not listed", out)
    Assert.StartsWith("# Step requirements\n- card line\n", out)
    Assert.EndsWith("Handoff schema: {}\n", out)
    Assert.True(out.Length < full.Length)

[<Fact>]
let ``T027 briefWithMemory leaves a card exactly at its budget unchanged, with or without entries`` () =
    let r = tmp ()
    let limit = estTok baseBrief
    // no store at all
    Assert.Equal(baseBrief, Steps.briefWithMemory r "s1" (cardOf "cache") baseBrief limit)
    // entries exist but no room is left
    add r [ "--type"; "decision"; "--body"; "Cache storage uses SQLite." ] |> ignore
    Assert.Equal(baseBrief, Steps.briefWithMemory r "s1" (cardOf "cache") baseBrief limit)
    // entries exist but none match: the "no entries" line must not push a full card over
    Assert.Equal(baseBrief, Steps.briefWithMemory r "s1" (cardOf "zzzunmatched") baseBrief limit)
    Assert.Equal(baseBrief, Steps.briefWithMemory r "s1" (cardOf "cache") baseBrief (limit - 3))

[<Fact>]
let ``T029 recall before-ask records recall_asked with the hash hit or miss and the ids, never the text`` () =
    let r = tmp ()
    let i = add r [ "--type"; "decision"; "--body"; "We deploy with Docker compose." ]
    let events () =
        let es, _ = Journal.readAll (Runs.eventsPath (Runs.sessionDir r "s1"))
        es |> List.filter (fun e -> e.Type = "recall_asked")
    let q = "How do we  deploy with Docker?"
    let c, o, _ = recall r [ "--before-ask"; q; "--session"; "s1" ]
    Assert.Equal(0, c)
    Assert.Contains(i, o)
    let c2, _, _ = recall r [ "--before-ask"; "zebra unicycle"; "--session"; "s1" ]
    Assert.Equal(0, c2)
    match events () with
    | [ hit; miss ] ->
        Assert.Equal(Memory.questionHash q, hit.Payload["question_hash"].GetValue<string>())
        Assert.Equal(64, hit.Payload["question_hash"].GetValue<string>().Length)
        Assert.True(hit.Payload["hit"].GetValue<bool>())
        Assert.Equal<string list>([ i ], [ for n in hit.Payload["entry_ids"].AsArray() -> n.GetValue<string>() ])
        Assert.False(miss.Payload["hit"].GetValue<bool>())
        Assert.Empty(miss.Payload["entry_ids"].AsArray())
    | other -> failwithf "expected two events, got %d" other.Length
    let raw = File.ReadAllText(Runs.eventsPath (Runs.sessionDir r "s1"))
    Assert.DoesNotContain("Docker", raw)
    Assert.DoesNotContain("zebra", raw)
    // a plain recall writes no event; --before-ask without --session is refused
    recall r [ "docker" ] |> ignore
    Assert.Equal(2, events().Length)
    let c3, _, e3 = recall r [ "--before-ask"; "x" ]
    Assert.Equal(1, c3)
    Assert.Contains("--session", e3)

let private catalogRoot () =
    let rec up (d: string) = if File.Exists(Path.Combine(d, "core", "roles.yml")) then d else up (Path.GetDirectoryName d)
    up AppContext.BaseDirectory

[<Fact>]
let ``T030 the memory-recall module is bound to the roles that ask the human`` () =
    let root = catalogRoot ()
    let entries, errors = SkillMeta.load root None [] Roles.vocabulary
    Assert.Empty(errors |> List.filter (fun e -> e.Contains "memory-recall"))
    let m = entries |> List.find (fun e -> e.Name = "memory-recall")
    Assert.Equal<string list>([ "design"; "owner"; "planning"; "requirements" ], m.AppliesTo |> List.sort)
    let coordinator = File.ReadAllText(Path.Combine(root, "core", "agents", "coordinator.md"))
    Assert.Contains("memory-recall", coordinator)

[<Fact>]
let ``T031 the FR-007 row is partial with its gap and a verify point that exists`` () =
    let root = catalogRoot ()
    match Verify.loadRules root with
    | Some(Ok rules) ->
        let r = rules |> List.find (fun r -> r.Id = "recall-before-asking")
        Assert.Equal(Some "partial", r.Enforcement)
        Assert.Contains("no hook or command can see a question", r.Gap.Value)
        Assert.Contains(r.EnforcedBy, fun p -> p.Contains "recall --before-ask")
    | other -> failwithf "rules did not load: %A" other

// --- T023: Q-P8 conflict marking by explicit links only ---

[<Fact>]
let ``T023 a decision that names an ADR section in conflicts_with is returned marked and below the ADR`` () =
    let r = tmp ()
    write r "docs/adr/0001-db.md" "# Use SQLite\n\n## Decision\n\nWe pick SQLite for the pangolin store.\n"
    // the entry matches the query better than the ADR, yet it must not rank above the ADR it disagrees with
    let i = add r [ "--type"; "decision"; "--body"; "pangolin pangolin pangolin store uses Postgres."; "--conflicts-with"; "docs/adr/0001-db.md" ]
    let other = add r [ "--type"; "fact"; "--body"; "The pangolin store is nice." ]
    let hits = Memory.recallSources r None None false None "pangolin store" None None false 5
    let at (pred: Memory.Found -> bool) = hits |> List.findIndex pred
    let adr = at (fun h -> h.Source = "adr")
    let ent = at (fun h -> h.Path = i)
    Assert.True(adr < ent, "the ADR ranks above the conflicting entry")
    Assert.Equal<string list>([ "docs/adr/0001-db.md" ], hits[ent].Conflict)
    Assert.Empty(hits[adr].Conflict)
    Assert.Empty((hits |> List.find (fun h -> h.Path = other)).Conflict) // no link, no mark: nothing is guessed
    let _, o, _ = recall r [ "pangolin store" ]
    Assert.Contains("CONFLICTING with docs/adr/0001-db.md", o)
    Assert.Equal(1, o.Split("CONFLICTING").Length - 1)

[<Fact>]
let ``T023 supersedes conflicts_with and a shared topic mark the lower hit, text alone never does`` () =
    let r = tmp ()
    let older = add r [ "--type"; "decision"; "--date"; "2026-01-01"; "--topic"; "db"; "--body"; "The store is Postgres." ]
    let newer = add r [ "--type"; "decision"; "--date"; "2026-02-01"; "--topic"; "db"; "--body"; "The store is SQLite." ]
    let same = add r [ "--type"; "decision"; "--date"; "2026-03-01"; "--topic"; "db"; "--body"; "The store is SQLite." ]
    let free = add r [ "--type"; "decision"; "--body"; "Never use the store; use a flat file instead." ]
    let hits = Memory.recallSources r None None false (Some [ "entry" ]) "store" None None false 10
    let mark (i: string) = (hits |> List.find (fun h -> h.Path = i)).Conflict
    // same topic, different decision: the older one loses to the newest
    Assert.Equal<string list>([ $"entry:{same}" ], mark older)
    Assert.Empty(mark newer) // the same decision as the newest is agreement, not conflict
    Assert.Empty(mark same) // the winner is not marked
    Assert.Empty(mark free) // contradicting words without a link are not a conflict
    Assert.True(
        (hits |> List.findIndex (fun h -> h.Path = same)) < (hits |> List.findIndex (fun h -> h.Path = older)),
        "the loser ranks below the winner")
    // an explicit conflicts_with between two entries marks the older one
    let a = add r [ "--type"; "fact"; "--date"; "2026-01-05"; "--body"; "Walrus module is async." ]
    let b = add r [ "--type"; "fact"; "--date"; "2026-01-06"; "--conflicts-with"; a; "--body"; "Walrus module is sync." ]
    let hits2 = Memory.recallSources r None None false (Some [ "entry" ]) "walrus module" None None false 10
    Assert.Equal<string list>([ $"entry:{b}" ], (hits2 |> List.find (fun h -> h.Path = a)).Conflict)
    Assert.Empty((hits2 |> List.find (fun h -> h.Path = b)).Conflict)

// --- T029 / Q-P13: a repeated question is an exact id match ---

[<Fact>]
let ``T029 Q-P13 the same question id twice is a repeat and a rephrased question is not`` () =
    let r = tmp ()
    let i = add r [ "--type"; "preference"; "--body"; "Tabs, not spaces." ]
    let events () =
        let es, _ = Journal.readAll (Runs.eventsPath (Runs.sessionDir r "s1"))
        es |> List.filter (fun e -> e.Type = "recall_asked")
    let ask q extra = recall r ([ "--before-ask"; q; "--session"; "s1" ] @ extra)
    let _, o1, _ = ask "tabs or spaces" [ "--question-id"; "indent-style" ]
    Assert.DoesNotContain("repeated question", o1)
    let _, o2, _ = ask "tabs or spaces" [ "--question-id"; "indent-style" ]
    Assert.Contains("repeated question", o2)
    let _, o3, _ = ask "which indentation do we use" [] // another id: not detected
    Assert.DoesNotContain("repeated question", o3)
    let _, o4, _ = ask "which indentation do we use" [] // the same text, so the same hash id
    Assert.Contains("repeated question", o4)
    let _, o5, _ = ask "anything" [ "--question-id"; i ] // an entry with that id exists
    Assert.Contains("repeated question", o5)
    Assert.Equal<bool list>([ false; true; false; true; true ], events () |> List.map (fun e -> e.Payload["repeat"].GetValue<bool>()))

// --- T048: the numbers in the report ---

[<Fact>]
let ``T048 runs report shows recall hits, repeated questions and stale entries from the event log`` () =
    let es =
        [ Memory.recallAskedEvent DateTime.UtcNow "q1" "k1" false true [ "m-1" ] [ "m-1" ]
          Memory.recallAskedEvent DateTime.UtcNow "q1" "k1" true true [ "m-1" ] [ "m-1" ]
          Memory.recallAskedEvent DateTime.UtcNow "q2" "k2" false false [] [] ]
    let text = Report.render { Session = "s1"; Runs = []; Events = es; BriefLimit = 1500; HandoffLimit = 1200; StepOrder = Map.empty }
    Assert.Contains("## Memory", text)
    Assert.Contains("- recall before asking: 3 question(s), 2 with a hit", text)
    Assert.Contains("- repeated questions (same question id): 1", text)
    Assert.Contains("- stale (`check`) entries cited: 2", text)
    Assert.DoesNotContain("## Memory", Report.render { Session = "s1"; Runs = []; Events = []; BriefLimit = 1500; HandoffLimit = 1200; StepOrder = Map.empty })

[<Fact>]
let ``T031 SC-002 trace on a fixture feature: an in-scope preference answers the question and no question repeats`` () =
    let r = tmp ()
    let pref = add r [ "--type"; "preference"; "--scope"; "feature"; "--scope-ref"; "042-export"; "--body"; "Export files use UTF-8 with a BOM." ]
    let events () = fst (Journal.readAll (Runs.eventsPath (Runs.sessionDir r "s1"))) |> List.filter (fun e -> e.Type = "recall_asked")
    let report () = Report.render { Session = "s1"; Runs = []; Events = events (); BriefLimit = 1500; HandoffLimit = 1200; StepOrder = Map.empty }
    // the orchestrator recalls before asking: the entry is in scope and answers, so the human is not asked again
    let c, o, _ = recall r [ "--before-ask"; "which encoding do export files use"; "--question-id"; "export-encoding"; "--session"; "s1"; "--feature"; "042-export" ]
    Assert.Equal(0, c)
    Assert.Contains(pref, o)
    Assert.Contains("- repeated questions (same question id): 0", report ())
    // the same question id again is what the trace flags
    recall r [ "--before-ask"; "export encoding again"; "--question-id"; "export-encoding"; "--session"; "s1"; "--feature"; "042-export" ] |> ignore
    Assert.Contains("- repeated questions (same question id): 1", report ())
    // an entry of another feature does not answer it (scope rule), so that recall is a miss
    let c2, o2, _ = recall r [ "--before-ask"; "which encoding do export files use"; "--session"; "s1"; "--feature"; "099-other" ]
    Assert.Equal(0, c2)
    Assert.DoesNotContain(pref, o2)
