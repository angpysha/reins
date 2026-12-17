module Agentic.Tool.Tests.ReviewLessonsTests

// Spec 017 increment D: arv 007 lessons. arv is never the real binary: the installed one predates 007 (no `lesson`
// command), so a fake answers from the contract (agentic-prs specs/007-lessons/contracts).

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.ReviewPackageTests

let private now = DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc)

let private lessonText (title: string) (body: string) (extra: string) =
    $"---\ntitle: {title}\ncount: 2\ncreated: 2026-11-25\nupdated: 2026-11-26\n{extra}---\n\n{body}\n\n## Occurrences\n\n- 2026-11-25 3f9a0c1b2d4e/r_1/t3 claude/x src/a.fs:3\n- 2026-11-26 3f9a0c1b2d4e/r_4/t2 feature/y src/with space.fs:12-14\n"

let private writeLesson (root: string) (id: string) (text: string) =
    let d = Path.Combine(root, ".arv", "lessons")
    Directory.CreateDirectory d |> ignore
    File.WriteAllText(Path.Combine(d, id + ".md"), text)

let private listJson (ids: string list) =
    let items = ids |> List.map (fun i -> $"""{{"id":"{i}","count":2,"title":"T {i}","file":".arv/lessons/{i}.md"}}""")
    "{\"lessons\":[" + String.Join(",", items) + "],\"next\":\"n\"}"

/// A fake arv answering `lesson list` with `list` and `show` with `show`; every argument list is recorded.
let private fake (list: string) (show: string) =
    let calls = ResizeArray<string list>()
    let run (argv: string list) (_: int) =
        calls.Add argv
        match argv with
        | [ "--format"; "json"; "lesson"; "list" ] -> Some 0, list
        | _ when List.contains "show" argv -> Some 0, show
        | _ -> Some 1, "unexpected"
    ({ Installed = true; Run = run }: ReviewArv.Arv), calls

let private oldArv: ReviewArv.Arv =
    { Installed = true; Run = fun _ _ -> Some 1, "arv: unknown command 'lesson'. Run 'arv --help'." }

let private runCli (arv: ReviewArv.Arv) root (args: string list) =
    let o = new StringWriter()
    let e = new StringWriter()
    let code = ReviewCli.runFull (Some arv) (Some(None, "tracker none")) o e now root args
    code, o.ToString(), e.ToString()

let private showWith = """{"review":"r_1","round":2,"verdict":"approved","summary":"s","threads":[],"lessons":[{"thread":"t3","file":"src/Auth/Token.cs","lines":"41-48","note":null,"body":"Compare strings ordinally.\nMore."},{"thread":"t5","file":"src/b.fs","lines":7,"note":"too vague\nx","body":"Second"}],"next":"n"}"""
let private showWithout = """{"review":"r_1","round":2,"verdict":"approved","summary":"s","threads":[],"next":"n"}"""

// ---------------------------------------------------------------------------
// Parsing show
// ---------------------------------------------------------------------------

[<Fact>]
let ``show parses the lessons table`` () =
    let arv, _ = fake "" showWith
    let sh = (ReviewArv.show arv).Value
    Assert.Equal(Some "r_1", sh.Review)
    Assert.Equal(Some 2, sh.Round)
    Assert.Equal(2, sh.Lessons.Length)
    let a = sh.Lessons[0]
    Assert.Equal("t3", a.Thread)
    Assert.Equal("src/Auth/Token.cs", a.File)
    Assert.Equal("41-48", a.Lines)
    Assert.Equal(None, a.Note)
    Assert.StartsWith("Compare strings ordinally.", a.Body)
    // a numeric `lines` and a note are read too
    Assert.Equal("7", sh.Lessons[1].Lines)
    Assert.Equal(Some "too vague\nx", sh.Lessons[1].Note)

[<Fact>]
let ``show without a lessons table parses as before`` () =
    let arv, _ = fake "" showWithout
    let sh = (ReviewArv.show arv).Value
    Assert.Equal(Some "approved", sh.Verdict)
    Assert.Empty(sh.Lessons)

[<Fact>]
let ``wait output with a lessons table gives the same requests`` () =
    Assert.Equal(2, (ReviewArv.parseLessonsText showWith).Length)
    Assert.Empty(ReviewArv.parseLessonsText showWithout)
    Assert.Empty(ReviewArv.parseLessonsText "not json")

[<Fact>]
let ``only lesson list is allowed of the lesson commands`` () =
    let arv, calls = fake (listJson [ "a-b" ]) showWithout
    Assert.True((ReviewArv.lessonsList arv).IsOk)
    Assert.Equal<string list list>([ [ "--format"; "json"; "lesson"; "list" ] ], List.ofSeq calls)
    // a program that only knows older commands: the error names it, nothing throws
    match ReviewArv.lessonsList oldArv with
    | Error m -> Assert.Contains("older than 007", m)
    | Ok _ -> failwith "expected an error"

// ---------------------------------------------------------------------------
// Lesson file
// ---------------------------------------------------------------------------

[<Fact>]
let ``lesson file is parsed per the contract and a damaged one is refused`` () =
    let l = ReviewLessons.parseLessonFile "x" (lessonText "Ordinal" "Use Ordinal.\nAlways." "") |> Result.defaultWith failwith
    Assert.Equal("Ordinal", l.Title)
    Assert.Equal(2, l.Count)
    Assert.Equal("Use Ordinal.\nAlways.", l.Body)
    Assert.Equal<string list>([ "src/a.fs"; "src/with space.fs" ], l.Files)
    Assert.True((ReviewLessons.parseLessonFile "x" "no header").IsError)
    Assert.True((ReviewLessons.parseLessonFile "x" "---\ntitle: t\ncount: 0\n---\nb").IsError)
    Assert.True((ReviewLessons.parseLessonFile "x" "---\ncount: 1\n---\nb").IsError)

// ---------------------------------------------------------------------------
// Import
// ---------------------------------------------------------------------------

let private entries root = fst (Memory.loadAll root)

[<Fact>]
let ``import writes human decision entries with the lesson id as source ref and is idempotent`` () =
    withProject false (fun root ->
        writeLesson root "ordinal" (lessonText "Compare ordinally" "Pass StringComparison.Ordinal to every comparison." "")
        writeLesson root "no-tree" (lessonText "Keep the tree" "Do not change the working tree." "type: preference\n")
        let arv, _ = fake (listJson [ "ordinal"; "no-tree" ]) showWithout
        let c, out, _ = runCli arv root [ "lessons"; "import" ]
        Assert.Equal(0, c)
        Assert.Contains("2 imported, 0 already imported, 0 refused", out)
        let es = entries root
        Assert.Equal(2, es.Length)
        let e = es |> List.find (fun e -> Memory.field "source_ref" e = "arv-lesson:ordinal")
        Assert.Equal("decision", Memory.field "type" e)
        Assert.Equal("human", Memory.field "origin" e)
        Assert.Equal("project", Memory.field "scope" e)
        Assert.Equal("accepted", Memory.field "state" e)
        Assert.Equal("arv-ordinal", Memory.id e)
        let p = es |> List.find (fun e -> Memory.field "source_ref" e = "arv-lesson:no-tree")
        Assert.Equal("preference", Memory.field "type" p)
        // second run: nothing is written again
        let c2, out2, _ = runCli arv root [ "lessons"; "import" ]
        Assert.Equal(0, c2)
        Assert.Contains("0 imported, 2 already imported, 0 refused", out2)
        Assert.Equal(2, (entries root).Length))

[<Fact>]
let ``a feature scoped lesson without a scope ref is refused`` () =
    withProject false (fun root ->
        writeLesson root "f1" (lessonText "T" "Short text." "scope: feature\n")
        writeLesson root "f2" (lessonText "T" "Short text." "scope: feature\nscope_ref: x\n")
        let arv, _ = fake (listJson [ "f1"; "f2" ]) showWithout
        let c, _, err = runCli arv root [ "lessons"; "import" ]
        Assert.Equal(1, c)
        Assert.Contains("refused f1", err)
        let es = entries root
        Assert.Equal(1, es.Length)
        Assert.Equal("feature", Memory.field "scope" es.Head)
        Assert.Equal("x", Memory.field "scope_ref" es.Head))

[<Fact>]
let ``a lesson with a secret is refused, the secret is not shown and nothing is written`` () =
    withProject false (fun root ->
        let token = "gh" + "p_" + "Zx9Qw3Lm7Rt2Vb5Nc8Kd1Hf6Jg4Ys0Pe3Uaq"
        writeLesson root "leaky" (lessonText "Leaky" ("Use the token " + token + " for CI.") "")
        writeLesson root "fine" (lessonText "Fine" "Plain rule." "")
        let arv, _ = fake (listJson [ "leaky"; "fine" ]) showWithout
        let c, out, err = runCli arv root [ "lessons"; "import" ]
        Assert.Equal(1, c)
        Assert.Contains("refused leaky", err)
        Assert.Contains("secret", err)
        Assert.DoesNotContain(token, err + out)
        Assert.Equal<string list>([ "arv-fine" ], entries root |> List.map Memory.id))

[<Fact>]
let ``a lesson over the body limit is refused and not truncated`` () =
    withProject false (fun root ->
        writeLesson root "long" (lessonText "Long" (String('x', 450)) "")
        let arv, _ = fake (listJson [ "long" ]) showWithout
        let c, _, err = runCli arv root [ "lessons"; "import" ]
        Assert.Equal(1, c)
        Assert.Contains("longer than 400", err)
        Assert.Empty(entries root))

[<Fact>]
let ``import reads the lesson files when arv is older than 007 or absent`` () =
    withProject false (fun root ->
        writeLesson root "ordinal" (lessonText "Compare ordinally" "Use Ordinal." "")
        let c, out, _ = runCli oldArv root [ "lessons"; "import" ]
        Assert.Equal(0, c)
        Assert.Contains("not available", out)
        Assert.Equal(1, (entries root).Length)
        let c2, out2, _ = runCli { Installed = false; Run = fun _ _ -> None, "" } root [ "lessons"; "import" ]
        Assert.Equal(0, c2)
        Assert.Contains("1 already imported", out2))

[<Fact>]
let ``a file name outside the lessons folder is refused`` () =
    withProject false (fun root ->
        let arv, _ = fake """{"lessons":[{"id":"evil","count":1,"title":"t","file":"../secret.md"}]}""" showWithout
        let c, _, err = runCli arv root [ "lessons"; "import" ]
        Assert.Equal(1, c)
        Assert.Contains("refused evil", err))

// ---------------------------------------------------------------------------
// Use
// ---------------------------------------------------------------------------

let private importOrdinal root =
    writeLesson root "ordinal" (lessonText "Compare ordinally" "Pass StringComparison.Ordinal to every comparison." "")
    let arv, _ = fake (listJson [ "ordinal" ]) showWithout
    Assert.Equal(0, (let c, _, _ = runCli arv root [ "lessons"; "import" ] in c))

[<Fact>]
let ``the summary flags a changed file an approved lesson covers`` () =
    withProject false (fun root ->
        importOrdinal root
        let c, _, _ = runCli { Installed = false; Run = fun _ _ -> None, "" } root [ "open"; "s1"; "--feature"; "specs/x" ]
        Assert.Equal(0, c)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        let s = (ReviewRequest.summary root "s1" "short" r) |> Result.defaultWith failwith
        Assert.Contains("[tool] an approved lesson covers this file: src/a.fs (lesson arv-ordinal \"Compare ordinally\")", s)
        // src/b.fs is not named by the lesson
        Assert.DoesNotContain("covers this file: src/b.fs", s)
        Assert.Contains("[lesson] Compare ordinally (entry:arv-ordinal)", s))

[<Fact>]
let ``without lessons the summary has no lesson lines`` () =
    withProject false (fun root ->
        let c, _, _ = runCli { Installed = false; Run = fun _ _ -> None, "" } root [ "open"; "s1"; "--feature"; "specs/x" ]
        Assert.Equal(0, c)
        let r = (ReviewStore.latestRound root "s1") |> Result.defaultWith failwith
        let s = (ReviewRequest.summary root "s1" "short" r) |> Result.defaultWith failwith
        Assert.DoesNotContain("[lesson]", s)
        Assert.DoesNotContain("approved lesson covers", s))

[<Fact>]
let ``the reviewer package lists the approved lessons`` () =
    withProject false (fun root ->
        importOrdinal root
        let b = build root opts
        let pkg = File.ReadAllText b.PackageFile
        Assert.Contains("## 7. Approved lessons", pkg)
        Assert.Contains("Pass StringComparison.Ordinal", pkg)
        Assert.Contains("entry:arv-ordinal", pkg))

[<Fact>]
let ``the package states when no lesson is imported`` () =
    withProject false (fun root ->
        let pkg = File.ReadAllText((build root opts).PackageFile)
        Assert.Contains("## 7. Approved lessons", pkg)
        Assert.Contains("none: no approved arv lesson", pkg))

[<Fact>]
let ``the gate card lists the lessons to propose and the tool proposes nothing`` () =
    withProject false (fun root ->
        let c, _, _ = runCli { Installed = false; Run = fun _ _ -> None, "" } root [ "open"; "s1"; "--feature"; "specs/x" ]
        Assert.Equal(0, c)
        let arv, calls = fake "" showWith
        let card = ReviewRequest.gateTextWith (Some arv) root "s1" "pipeline-short" true
        Assert.Contains("Lessons to propose (2", card)
        Assert.Contains("t3 src/Auth/Token.cs:41-48  Compare strings ordinally.", card)
        Assert.Contains("rejected before: too vague", card)
        Assert.DoesNotContain(calls, fun a -> List.contains "propose" a)
        let none, _ = fake "" showWithout
        Assert.DoesNotContain("Lessons to propose", ReviewRequest.gateTextWith (Some none) root "s1" "pipeline-short" true)
        Assert.DoesNotContain("Lessons to propose", ReviewRequest.gateTextWith None root "s1" "pipeline-short" false))
