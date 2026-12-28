module Agentic.Tool.Tests.PaceTests

// Spec 022 step 4c (FR-030 to FR-033): what is kept of every answer of the human, and which approvals look hurried. A mark
// refuses nothing; it is said once where the answer is given, and is in no file of the project.

open System
open System.IO
open System.Net
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let private t0 = DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)
let private stamp (minutes: float) = Runs.utcStamp (t0.AddMinutes minutes)

// ---------------------------------------------------------------------------
// The mark: a function over the list and the new answer
// ---------------------------------------------------------------------------

/// An approval in the chat, an hour apart from the others.
let private line (n: int) (lines: int) (seconds: float) : Pace.Line =
    { Id = $"{n}"; At = stamp (float (n - 1000) * 60.0); Workspace = "/w"; Main = "/w"; Commits = []; Session = "s1"; Question = "review round 1"; Way = "chat"; Answer = "approved"; Proven = true
      Seconds = Some seconds; Lines = lines; Opened = []; Before = 0; Record = ""; Files = []; Hurried = ""; ReadAt = ""; Asked = "" }

/// `count` approvals of that size.
let private many (count: int) (lines: int) (seconds: float) = [ for n in 1..count -> line n lines seconds ]

let private fresh (lines: int) (seconds: float) = line 1000 lines seconds
let private marked (history: Pace.Line list) (line: Pace.Line) = (Pace.mark id history line).IsSome

[<Fact>]
let ``the places to read are the marked files, then the largest that nobody opened, three at most`` () =
    let files = [ "small.txt", 3, false; "opened.txt", 900, true; "db/drop.sql", 1, true; "none.bin", 0, false; "long.txt", 500, false; "more.txt", 40, false ]
    for name, opened, marked, files, expected in
        [ "nothing is marked", false, [], files, [ "long.txt", "500 lines"; "more.txt", "40 lines"; "small.txt", "3 lines" ]
          "the marked ones come first in their order", false, [ "none.bin", "access"; "db/drop.sql", "destructive"; "elsewhere.sql", "money" ], files, [ "none.bin", "access"; "db/drop.sql", "destructive"; "long.txt", "500 lines" ]
          "only three", false, [ for i in 1..5 -> $"{i}", "money" ], [ for i in 1..5 -> $"{i}", 10, false ], [ for i in 1..3 -> $"{i}", "money" ]
          "all were opened", true, [], [ "a", 1, true; "b", 30, true ], [ "b", "30 lines"; "a", "1 line" ]
          "the opened ones were too fast", true, [ "none.bin", "access"; "opened.txt", "money" ], files @ [ "b", 30, true ], [ "opened.txt", "money"; "b", "30 lines"; "db/drop.sql", "1 line" ]
          "all but a marked one were opened", false, [ "db/drop.sql", "destructive" ], [ "db/drop.sql", 1, false; "b", 30, true ], [ "db/drop.sql", "destructive" ] ] do
        let haste: Pace.Haste = { Why = "x"; Opened = opened; Files = files }
        Assert.Equal<string * (string * string) list>((name, expected), (name, Pace.placesOf marked haste))

[<Fact>]
let ``the lines of a change are the added and the removed ones, not the head of the diff`` () =
    for section, count in
        [ "", 0
          "diff --git a/a.txt b/a.txt\nindex 1..2 100644\n--- a/a.txt\n+++ b/a.txt\n@@ -1,2 +1,2 @@\n one\n-two\n+three\n", 2
          // a removed line that begins with two hyphens, and an added one with two plus signs
          "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n--- x\n+++ y\n\\ No newline at end of file\n", 2
          "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-a\n@@ -9 +9 @@\n+b\n", 2
          // a file that became a link: two pieces with a head each
          "diff --git a/a b/a\n--- a/a\n+++ /dev/null\n@@ -1 +0,0 @@\n-a\ndiff --git a/a b/a\n--- /dev/null\n+++ b/a\n@@ -0,0 +1 @@\n+b\n", 2
          "diff --git a/a.bin b/a.bin\nBinary files a/a.bin and b/a.bin differ\n", 0 ] do
        Assert.Equal((section, count), (section, Pace.changedLines section))

[<Fact>]
let ``nothing is marked before 30 answers, for a small change, for slow reading, or without a time`` () =
    let slow n = many n 400 400.0
    for name, history, answer, expected in
        [ "the first 29", slow 29, fresh 800 10.0, false
          "after 30", slow 30, fresh 800 10.0, true
          "29 lines", slow 40, fresh 29 1.0, false
          "30 lines", slow 40, fresh 30 1.0, true
          "20 lines per second", slow 40, fresh 800 40.0, false
          "a little faster", slow 40, fresh 800 39.0, true
          "no time", slow 40, { fresh 800 1.0 with Seconds = None }, false
          "no approval", slow 40, fresh 0 1.0, false
          // the clock of a computer can go back
          "less than nothing", slow 40, fresh 800 -5.0, true
          "nobody proved it: it teaches nothing", [ for l in slow 40 -> { l with Proven = false } ], fresh 800 10.0, false
          "nobody proved this one", slow 40, { fresh 800 10.0 with Proven = false }, true
          "30 answers, and 9 of them approvals", many 21 0 5.0 @ slow 9, fresh 800 10.0, false
          "30 answers, and 10 of them approvals", many 20 0 5.0 @ slow 10, fresh 800 10.0, true ] do
        Assert.Equal((name, expected), (name, marked history answer))

[<Fact>]
let ``an answer is held against the human's own pace, for a change of a like size`` () =
    // large changes fast, small ones slowly
    let large = many 30 3000 100.0
    let small n = many n 100 100.0
    for name, history, answer, expected in
        [ "who is always fast is not marked", many 40 800 20.0, fresh 800 20.0, false
          "a small one as fast as the large ones", large @ small 10, fresh 100 4.0, true
          "too few of a like size: all count", large @ small 9, fresh 100 4.0, false
          "three times as large is alike", large @ small 10, fresh 300 10.0, true
          "more is not", large @ small 10, fresh 301 11.0, false
          "a third is alike", large @ small 10, fresh 34 1.0, true
          // 5 of 100
          "faster than 96 of 100", many 96 400 400.0 @ many 4 400 4.0, fresh 400 5.0, true
          "faster than 95 of 100", many 95 400 400.0 @ many 5 400 4.0, fresh 400 5.0, false
          // the base: the first 100, marked or not
          "the first 100, marked or not", many 90 400 400.0 @ [ for l in many 10 400 4.0 -> { l with Hurried = "x" } ], fresh 400 5.0, false
          "what comes later teaches nothing", many 100 400 400.0 @ many 40 400 4.0, fresh 400 5.0, true
          "nor when it is marked", many 100 400 400.0 @ [ for l in many 40 400 4.0 -> { l with Hurried = "x" } ], fresh 400 5.0, true
          "the human took the marks off", many 100 400 400.0 @ [ for l in many 10 400 4.0 -> { l with Hurried = "x"; ReadAt = stamp 0.0 } ], fresh 400 5.0, false
          "one without a time is not of the 100", [ for l in many 100 400 4.0 -> { l with Seconds = None } ] @ many 100 400 400.0, fresh 400 5.0, true
          "nor one without a proof", [ for l in many 100 400 4.0 -> { l with Proven = false } ] @ many 100 400 400.0, fresh 400 5.0, true ] do
        Assert.Equal((name, expected), (name, marked history answer))

/// The speeds of a human with a steady pace: median 8 lines per second, one of ten above 30. The same numbers every time.
let private steady (count: int) =
    [ for n in 1..count ->
          let u = float n * 0.6180339887498949 % 1.0
          8.0 * Math.Exp(0.6 * Math.Log(u / (1.0 - u))) ]

/// One answer after the other, each held against those before: which are marked.
let private marksOf (speeds: float list) : bool list =
    speeds
    |> List.indexed
    |> List.mapFold (fun history (n, speed) ->
        let l = { line (n + 1) 600 (600.0 / speed) with Hurried = "" }
        let reason = Pace.mark id (List.rev history) l
        reason.IsSome, { l with Hurried = defaultArg reason "" } :: history) []
    |> fst

let private marksIn (first: int) (count: int) (marks: bool list) = marks |> List.skip first |> List.take count |> List.filter id |> List.length

[<Fact>]
let ``a steady pace is not marked more and more often, and a faster one later is`` () =
    let marks = marksOf (steady 800)
    let early, late = marksIn 100 175 marks, marksIn 625 175 marks
    Assert.True(early > 0 && late <= early + 3 && late * 100 <= 175 * 8, $"{early} marks of 175 at first, {late} of 175 at last")
    let hurried = marksOf (steady 300 @ [ for s in steady 200 -> s * 6.0 ]) |> marksIn 300 200
    Assert.True(hurried > 80, $"{hurried} of 200")

[<Fact>]
let ``what was opened counts from the opening on, and the rest from the showing`` () =
    let history = many 40 400 400.0
    let opened lines seconds : Pace.Opened = { Path = $"{lines}.txt"; Lines = lines; Seconds = seconds }
    let day = 86400.0
    for name, answer, part in
        [ "read for a day", fresh 800 day, ""
          "lay there for a day, opened and approved", { fresh 800 day with Opened = [ opened 700 9.0 ] }, "700 lines, 9 seconds after they were opened"
          "from the first opening on", { fresh 800 day with Opened = [ opened 400 500.0; opened 300 2.0 ] }, ""
          "a small file opened, the large ones not", { fresh 800 12.0 with Opened = [ opened 20 9.0 ] }, "780 lines that were not opened, 12 seconds"
          "the faster part", { fresh 800 12.0 with Opened = [ opened 400 2.0 ] }, "400 lines, 2 seconds after they were opened" ] do
        let reason = Pace.mark id history answer
        if part = "" then Assert.Equal((name, None), (name, reason)) else Assert.Equal((name, Some part), (name, reason |> Option.map (fun r -> r.Split(';')[0])))

[<Fact>]
let ``the reason names the answers in a row and a late hour, and neither is a mark`` () =
    let history = many 40 400 400.0
    let justBefore (minutes: float list) = history @ [ for m in minutes -> { line 1 1 60.0 with At = stamp m; Lines = 0 } ]
    let at (hour: float) = { fresh 812 15.0 with At = Runs.utcStamp (t0.Date.AddHours hour) }
    let inARow = Pace.mark id (justBefore [ -11.0; -9.0; -7.0; -5.0; -3.0; -1.0 ]) { fresh 812 15.0 with At = stamp 0.0; Before = 5 }
    Assert.Equal(Some "812 lines, 15 seconds; the 6th answer in 9 minutes", inARow)
    // what a program can give is not counted, and is not the 6th either
    Assert.Equal(Some "812 lines, 15 seconds", Pace.mark id (justBefore [ -11.0; -9.0; -7.0; -5.0; -3.0; -1.0 ]) { fresh 812 15.0 with At = stamp 0.0; Before = 5; Proven = false })
    let unproven = history @ [ for m in [ -9.0; -7.0; -5.0 ] -> { line 1 0 60.0 with At = stamp m; Proven = false } ]
    Assert.Equal(Some "812 lines, 15 seconds", Pace.mark id unproven { fresh 812 15.0 with At = stamp 0.0; Before = 0 })
    for hour, said in [ 1.5, "; at 01:30"; 6.0, ""; 21.99, ""; 22.0, "; at 22:00" ] do
        Assert.Equal((hour, Some("812 lines, 15 seconds" + said)), (hour, Pace.mark id history (at hour)))
    Assert.Equal(None, Pace.mark id (justBefore [ -4.0; -3.0; -2.0; -1.0 ]) { fresh 812 900.0 with At = Runs.utcStamp (t0.Date.AddHours 1.5); Before = 4 })
    for seconds, said in [ 1.0, "1 second"; 119.0, "119 seconds"; 121.0, "2 minutes" ] do
        Assert.Equal((seconds, Some $"9000 lines, {said}"), (seconds, Pace.mark id history (fresh 9000 seconds)))

// ---------------------------------------------------------------------------
// What is kept
// ---------------------------------------------------------------------------

let private cliAt (seconds: float) (ws: string) (args: string list) : string =
    let out, err = new StringWriter(), new StringWriter()
    match ReviewCli.runWith out err (t0.AddSeconds seconds) ws args with
    | 0 -> out.ToString()
    | code -> failwith $"{args}: exit {code}\n{out}{err}"

let private paceDir () = Path.Combine(Registry.userRunsDirectory (), "pace")
let private names (l: Pace.Line) = [ for path, _ in l.Files -> path ]

/// `reins pace ...`: exit code and output.
let private pace (args: string list) : int * string =
    let out, err = new StringWriter(), new StringWriter()
    let code = Pace.runWith out err (t0.AddDays 1.0) args
    code, out.ToString() + err.ToString()

/// `f` with a state folder of its own.
let private withState (f: unit -> 'a) : 'a =
    let dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pace-" + Guid.NewGuid().ToString "N")).FullName
    try Registry.withStateDirectory dir f finally Directory.Delete(dir, true)

/// 40 answers of somebody who reads.
let private teach () = for l in many 40 400 400.0 do Pace.add l

/// Round 1 with one more file, of 400 lines.
let private withLongFile (ws: string) =
    write (at ws "shop-api/src/long.txt") (String.replicate 400 "x\n")
    cliAt 0.0 ws [ "open"; session ] |> ignore

[<Fact>]
let ``an answer to a review is kept with its time, its size and the approved files`` () =
    twoRepos (fun ws ->
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        // shown again: the clock goes on
        cliAt 60.0 ws [ "parts"; session ] |> ignore
        cliAt 100.0 ws (answer ws "review\nchange shop-api/src/a.txt no\nok shop-api/src/b.txt\nremark apps/web/src/a.txt:1 a good name\nrest ok") |> ignore
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal<string list>([ session; "review round 1"; "terminal"; "changes_requested"; ""; "" ], [ l.Session; l.Question; l.Way; l.Answer; l.Hurried; l.ReadAt ])
        Assert.Equal((Some 100.0, false, 0), (l.Seconds, l.Proven, l.Before))
        Assert.Equal<string list>([ "shop-api/src/b.txt"; "apps/web/src/a.txt"; ".gitignore"; "docs/more.md" ], names l)
        Assert.Equal(RunGuard.fileHash (at ws "docs/more.md"), Some(snd (List.last l.Files)))
        // what has a comment on a line was read
        let size (path: string) = Pace.changedLines ((ReviewStore.sectionsOf (File.ReadAllText(ReviewStore.diffPath ws session 1)))[path])
        Assert.Equal(size "shop-api/src/b.txt" + size ".gitignore" + size "docs/more.md", l.Lines)
        Assert.Equal((GateRecords.readAll ws |> fst |> List.exactlyOne).Id, l.Record)
        // no word of the change and none of the comment
        let kept = File.ReadAllText(Path.Combine(paceDir (), "answers.jsonl"))
        for word in [ "a good name"; "more\\n"; "\"no\"" ] do Assert.DoesNotContain(word, kept))

[<Fact>]
let ``an answer that goes on counts from the first showing, and only what it approves itself`` () =
    twoRepos (fun ws ->
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        cliAt 10.0 ws (answer ws "review\nok 1 2 3\nrest unread") |> ignore
        cliAt 200.0 ws [ "parts"; session ] |> ignore
        cliAt 300.0 ws (answer ws "review\nrest ok") |> ignore
        match Pace.read () with
        | [ first; second ] ->
            Assert.Equal<string list>([ "unread"; "approved" ], [ first.Answer; second.Answer ])
            Assert.Equal<float option list>([ Some 10.0; Some 300.0 ], [ first.Seconds; second.Seconds ])
            Assert.Equal<string list>([ ".gitignore"; "docs/more.md" ], names second)
            // nobody proved the first one, so it is not counted
            Assert.Equal((0, 0), (first.Before, second.Before))
        | other -> failwith $"{other}"
        // a new round has a clock of its own, and does not count what stayed approved
        write (at ws "docs/more.md") "more\nand more\n"
        cliAt 400.0 ws [ "open"; session ] |> ignore
        cliAt 500.0 ws [ "parts"; session ] |> ignore
        cliAt 520.0 ws (answer ws "review\nok docs/more.md\nrest ok") |> ignore
        let l = List.last (Pace.read ())
        Assert.Equal<string list>([ "review round 2"; "docs/more.md" ], l.Question :: names l)
        Assert.Equal(Some 20.0, l.Seconds))

/// The answers so far, as if each had come with a proof.
let private prove () =
    let path = Path.Combine(paceDir (), "answers.jsonl")
    let text = File.ReadAllText path
    File.WriteAllText(path, text.Replace("\"proven\":false", "\"proven\":true"))

[<Fact>]
let ``a second look at a review is as large as what changed since the human answered the file`` () =
    let path = "shop-api/src/long.txt"
    let long (changed: int) = String.Join("\n", [ for i in 1..400 -> if i <= changed then $"new {i}" else $"line {i}" ]) + "\n"
    /// `steps`: `open`, `edit N`, `cut N`, `proven`, `read`, `spoil`, `verdict V`, or an answer; each with its second. The size of the last answer.
    let play (name: string) (steps: (float * string) list) (size: int) =
        twoRepos (fun ws ->
            write (at ws path) (long 0)
            teach ()
            for seconds, step in steps do
                match step.Split ' ' with
                | [| "open" |] ->
                    cliAt seconds ws [ "open"; session ] |> ignore
                    cliAt seconds ws [ "parts"; session ] |> ignore
                | [| "edit"; n |] -> write (at ws path) (long (int n))
                | [| "cut"; n |] -> write (at ws path) (String.replicate (int n) "short\n")
                | [| "proven" |] -> prove ()
                | [| "read" |] -> Assert.Equal(0, fst (pace [ "read"; (List.last (Pace.read ())).Id ]))
                | [| "spoil" |] -> File.AppendAllText(ReviewStore.diffPath ws session (List.max (ReviewStore.rounds ws session)), "x")
                | [| "verdict"; v |] -> cliAt seconds ws [ "verdict"; session; v ] |> ignore
                | _ -> cliAt seconds ws (answer ws ("review\n" + step)) |> ignore
            let l = List.last (Pace.read ())
            Assert.Contains(path, names l)
            // all of it: the 400 lines and the few of the other files
            if size = 400 then Assert.True(l.Lines >= 400 && l.Lines < 420 && l.Hurried <> "", $"{name}: {l}")
            else Assert.Equal((name, size, size >= 40), (name, l.Lines, l.Hurried <> "")))
    let second (n: int) = [ 700.0, $"edit {n}"; 700.0, "open"; 702.0, "rest ok" ]
    let after (seconds: float) (first: string) (rest: string list) (n: int) = [ 0.0, "open"; seconds, first ] @ [ for r in rest -> 600.0, r ] @ second n
    let comment, others = $"change {path}:1 no\nrest ok", "change shop-api/src/a.txt no\nrest ok"
    play "a comment" (after 600.0 comment [ "proven" ] 5) 10
    play "rest ok" (after 600.0 others [ "proven" ] 5) 10
    play "much changed" (after 600.0 others [ "proven" ] 60) 120
    // nothing shows that the human looked at the file
    play "no proof" (after 600.0 comment [] 5) 400
    play "in haste" (after 2.0 others [ "proven" ] 5) 400
    play "in haste, and read since" (after 2.0 others [ "proven"; "read" ] 5) 10
    play "all of it" (after 600.0 "verdict changes_requested" [ "proven" ] 5) 400
    play "a change for all of it" (after 600.0 "ok shop-api/src/b.txt\nchange all no\nrest unread" [ "proven" ] 5) 400
    play "unread" (after 600.0 "ok shop-api/src/b.txt\nrest unread" [ "proven" ] 5) 400
    // the diff it was answered to is not that one any more
    play "another diff" (after 600.0 others [ "proven"; "spoil" ] 5) 400
    // the last answer to the file itself counts, whatever came between
    play "three rounds" ([ 0.0, "open"; 600.0, comment; 601.0, "edit 5"; 601.0, "open"; 690.0, $"change {path}:2 no\nrest ok"; 690.0, "proven" ] @ second 9) 8
    play "unread between" ([ 0.0, "open"; 600.0, comment; 601.0, "edit 5"; 601.0, "open"; 690.0, "rest unread"; 690.0, "proven" ] @ second 9) 18
    // what is gone does not have to be read
    play "shorter" ([ 0.0, "open"; 600.0, others; 600.0, "proven"; 700.0, "cut 3"; 700.0, "open"; 702.0, "rest ok" ]) 3

[<Fact>]
let ``a file that only got another name counts nothing`` () =
    workspaceWith Ignores table "" true (fun ws ->
        let repo = at ws "shop-api"
        write (at repo "src/old.txt") (String.Join("\n", [ 1..40 ]))
        write (at repo "src/gone.txt") (String.replicate 7 "gone\n")
        commitAll repo "more"
        dispatch ws
        closeRuns ws
        git repo [ "mv"; "src/old.txt"; "src/new.txt" ] |> ignore
        File.Delete(at repo "src/gone.txt")
        write (at repo "src/fresh.txt") "x\ny\nz\n"
        cliAt 5.0 ws [ "open"; session ] |> ignore
        let sections = ReviewStore.sectionsOf (File.ReadAllText(ReviewStore.diffPath ws session 1))
        Assert.Equal<int list>([ 40; 40; 7; 3 ], [ for f in [ "old"; "new"; "gone"; "fresh" ] -> Pace.changedLines sections[$"shop-api/src/{f}.txt"] ])
        cliAt 10.0 ws [ "parts"; session ] |> ignore
        cliAt 20.0 ws (answer ws "review\nrest ok") |> ignore
        let all = [ for KeyValue(path, s) in sections do if path <> "" then Pace.changedLines s ] |> List.sum
        Assert.Equal(all - 80, (List.last (Pace.read ())).Lines))

[<Fact>]
let ``an answer names the workspace a session copy is of, and the commits of the round`` () =
    twoRepos (fun ws ->
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        cliAt 9.0 ws (answer ws "review\nrest ok") |> ignore
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal((l.Workspace, Pace.workspaceOf ws), (l.Main, l.Workspace))
        let head (folder: string) = (git (at ws folder) [ "rev-parse"; "HEAD" ]).Trim()
        Assert.Equal<(string * string) list>([ "", head "."; "apps/web", head "apps/web"; "shop-api", head "shop-api" ], List.sort l.Commits)
        let copy = Path.Combine(string (Path.GetDirectoryName ws), "copy")
        git ws [ "worktree"; "add"; "-q"; copy; "-b"; "copy" ] |> ignore
        Pace.record t0 (fun () -> { Project = copy; Session = session; Question = "gate g"; Content = "c"; Way = "chat"; Answer = "approve"; Proven = true; At = Some t0; Shown = None; Left = []; Earlier = []; Files = []; Texts = []; Commits = []; Record = ""; Open = false; Destroys = false }) |> ignore
        let l = List.last (Pace.read ())
        Assert.Equal((Pace.workspaceOf copy, Pace.workspaceOf ws), (l.Workspace, l.Main))
        // a line of before has neither
        let path = Path.Combine(paceDir (), "answers.jsonl")
        let old = JsonNode.Parse((File.ReadAllLines path)[0]).AsObject()
        for key in [ "main"; "commits"; "asked" ] do Assert.True(old.Remove key)
        File.WriteAllText(path, old.ToJsonString() + "\n")
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal(("", true, "review round 1", ""), (l.Main, l.Commits.IsEmpty, l.Question, l.Asked)))

[<Fact>]
let ``the time of an answer in the chat is that of the message`` () =
    twoRepos (fun ws ->
        attested ws (Some "c1")
        cliAt -40.0 ws [ "parts"; session ] |> ignore
        // the hook of the tests writes at 12:00
        message ws "c1" false "review\nrest ok" |> ignore
        cliAt 700.0 ws [ "answer"; session ] |> ignore
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal(("chat", true, Some 40.0, stamp 0.0), (l.Way, l.Proven, l.Seconds, l.At)))

[<Fact>]
let ``a verdict for the whole round has all its files, and without a showing no time`` () =
    twoRepos (fun ws ->
        cliAt 50.0 ws [ "verdict"; session; "approved" ] |> ignore
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal<string list>([ "terminal"; "approved" ], [ l.Way; l.Answer ])
        Assert.Equal((None, 5), (l.Seconds, l.Files.Length))
        Assert.True(l.Lines >= 5))

/// The lines that say that an approval looks hurried.
let private said (out: string) : string list =
    let lines = out.Split '\n' |> Array.toList |> List.map (fun l -> l.TrimEnd '\r')
    lines |> List.filter (fun l -> l.Contains("hurried", StringComparison.Ordinal) || l.Contains("orth reading", StringComparison.Ordinal))

/// A small file that takes a table away, and the long one.
let private withDrop (ws: string) =
    write (at ws "shop-api/db/drop.sql") "DROP TABLE orders;\n"
    withLongFile ws

[<Fact>]
let ``a hurried approval is stored like any other, and said in two lines below it`` () =
    twoRepos (fun ws ->
        withDrop ws
        teach ()
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        let out = cliAt 9.0 ws (answer ws "review\nok shop-api/db/drop.sql\nrest ok")
        Assert.Contains("verdict approved recorded", out)
        let l = List.last (Pace.read ())
        Assert.Matches("^4\\d\\d lines, 9 seconds$", l.Hurried)
        match said out with
        | [ why; places ] ->
            Assert.Equal($"This approval looks hurried: {l.Hurried}. It counts all the same.", why)
            // what cannot be taken back comes first, however small it is
            Assert.Matches("^Worth reading: \"shop-api/db/drop.sql\": destructive: the table 'orders' and its rows.*; \"shop-api/src/long.txt\": 400 lines; \"[^;]+\": \\d+ lines?\\. To take it back, a new round: reins review open s1, then `unread N` or `change N TEXT` with the numbers of its list\\.$", places)
            Assert.True(out.IndexOf("verdict approved recorded", StringComparison.Ordinal) < out.IndexOf("hurried", StringComparison.Ordinal))
        | other -> failwith $"{other}"
        // nothing of it is in the project
        for f in Directory.EnumerateFiles(ws, "*", SearchOption.AllDirectories) do
            if (FileInfo f).Length < 1_000_000L then
                let text = File.ReadAllText f
                Assert.False(text.Contains l.Hurried || text.Contains "hurried", f)
        Assert.DoesNotContain("9 seconds", ReviewRequest.gateText ws session "" false)
        Assert.DoesNotContain("9 seconds", (HubDataTests.build [ ws ]).ToJsonString()))

[<Fact>]
let ``it is said for a verdict of the whole round too, and not for an answer that was read, left unread or not kept`` () =
    twoRepos (fun ws ->
        withLongFile ws
        teach ()
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        Assert.Empty(said (cliAt 5.0 ws (answer ws "review\nrest unread")))
        Assert.Empty(said (cliAt 4000.0 ws (answer ws "review\nrest ok"))))
    twoRepos (fun ws ->
        withLongFile ws
        teach ()
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        Assert.Equal(2, (said (cliAt 9.0 ws [ "verdict"; session; "approved" ])).Length))
    twoRepos (fun ws ->
        withLongFile ws
        teach ()
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        pace [ "off" ] |> ignore
        Assert.Empty(said (cliAt 9.0 ws (answer ws "review\nrest ok"))))

[<Fact>]
let ``in the chat the hook says it once, as text to give on that asks for nothing`` () =
    twoRepos (fun ws ->
        withDrop ws
        teach ()
        attested ws (Some "c1")
        cliAt -9.0 ws [ "parts"; session ] |> ignore
        Assert.Empty(said (message ws "c1" false "review\nrest unread"))
        let out = message ws "c1" false "review\nok shop-api/db/drop.sql\nrest ok"
        match said out with
        | [ why; places ] ->
            Assert.Matches("^reins: .*once, .*no request to ask again: this approval looks hurried: 4\\d\\d lines, 9 seconds.*\\. It is recorded all the same\\.$", why)
            Assert.Matches("^reins: worth reading: \"shop-api/db/drop.sql\": destructive: .*long.txt\": 400 lines.*To take it back, a new round: reins review open s1, then `unread N` or `change N TEXT` with the numbers of its list\\.$", places)
            Assert.True(out.IndexOf("recorded your answer", StringComparison.Ordinal) < out.IndexOf("hurried", StringComparison.Ordinal))
        | other -> failwith $"{other}: {out}"
        // the agent stores it: nothing is said a second time, and the line has the same reason
        let stored = cliAt 60.0 ws [ "answer"; session ]
        Assert.Contains("verdict approved recorded", stored)
        Assert.Empty(said stored)
        Assert.Contains((List.last (Pace.read ())).Hurried, out)
        // that way back is one, and the other is told and not passed over
        for gates in [ true; false ] do
            if not gates then
                match RunGuard.read ws session "r1" with
                | Ok(Some l) -> Assert.Equal(Ok(), RunGuard.write ws { l with OpenGates = [] })
                | other -> failwith $"{other}"
            for text in [ "review\nunread 1\nrest ok"; $"review {session}\nunread 1" ] do
                let out = message ws "c1" false text
                for part in [ "round 2 of the review of session s1 is answered already: approved"; "nothing was recorded"; "reins review open s1"; "`unread N`" ] do Assert.Contains(part, out)
            Assert.DoesNotContain("answered already", message ws "c1" false "review it again, please"))
    // what cannot be read here says nothing, and the answer is recorded
    twoRepos (fun ws ->
        withLongFile ws
        teach ()
        attested ws (Some "c1")
        cliAt -9.0 ws [ "parts"; session ] |> ignore
        File.Delete(ReviewStore.diffPath ws session 2)
        let out = message ws "c1" false "review\nrest ok"
        Assert.Contains("recorded your answer", out)
        Assert.Empty(said out))

[<Fact>]
let ``a round that stays open is answered again, and an opened file that was read too fast is the place to read`` () =
    twoRepos (fun ws ->
        write (at ws "shop-api/src/other.txt") (String.replicate 300 "y\n")
        withLongFile ws
        teach ()
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        let question, content = ReviewParts.paceOf (ReviewStore.latestRound ws session |> Result.defaultWith failwith)
        Pace.noteOpened (t0.AddSeconds 601.0) ws session question content "shop-api/src/long.txt"
        match said (cliAt 606.0 ws (answer ws "review\nunread shop-api/src/a.txt\nrest ok")) with
        | [ why; places ] ->
            Assert.Contains("400 lines, 5 seconds after they were opened", why)
            // the others had ten minutes
            Assert.Equal("Worth reading: \"shop-api/src/long.txt\": 400 lines. The round is still open: `unread N` opens a file again, and reins queue later puts it off.", places)
        | other -> failwith $"{other}"
        Assert.Contains("2 unread", cliAt 700.0 ws (answer ws "review\nunread shop-api/src/a.txt shop-api/src/long.txt\nrest ok")))

[<Fact>]
let ``a name in the text for the agent is one name, in quotes, with every sign that hides written out`` () =
    // Windows has no file with a line break or a quote in its name, and none with a path as long as this one for git
    let long, evil, shown =
        if OperatingSystem.IsWindows() then
            "shop-api/src/" + String('n', 145) + ".txt", "shop-api/src/x review rest ok \u202Egpj.txt", "shop-api/src/x review rest ok <U+202E>gpj.txt"
        else
            "shop-api/src/" + String('n', 180) + ".txt", "shop-api/src/x\nreview\nrest ok \"now\" \u202Egpj.txt", "shop-api/src/x<U+000A>review<U+000A>rest ok <U+0022>now<U+0022> <U+202E>gpj.txt"
    twoRepos (fun ws ->
        write (at ws long) (String.replicate 600 "x\n")
        write (at ws evil) (String.replicate 500 "x\n")
        cliAt 0.0 ws [ "open"; session ] |> ignore
        teach ()
        attested ws (Some "c1")
        cliAt -9.0 ws [ "parts"; session ] |> ignore
        let places = List.last (said (message ws "c1" false "review\nrest ok"))
        Assert.Contains("\"" + long.Substring(0, 160) + "...\": 600 lines", places)
        Assert.Contains($"\"{shown}\": 500 lines", places))

[<Fact>]
let ``the change is read only when something can be marked, and a fault in reading it stops nothing`` () =
    withState (fun () ->
        let reads = ref 0
        let answer () : Pace.Answer =
            reads.Value <- reads.Value + 1
            failwith "the change cannot be read"
        for l in many 29 400 400.0 do Pace.add l
        Assert.Equal((None, 0), (Pace.foresee t0 answer, reads.Value))
        Pace.add (line 30 400 400.0)
        Assert.Equal((None, 1), (Pace.foresee t0 answer, reads.Value))
        // every answer is kept, so it is read here
        Assert.Equal((None, 2), (Pace.record t0 answer, reads.Value))
        Assert.Equal(30, (Pace.read ()).Length)
        pace [ "off" ] |> ignore
        Assert.Equal((None, None, 2), (Pace.foresee t0 answer, Pace.record t0 answer, reads.Value)))

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``what the hook has to say before the look at the pace is there when that look does not end`` () =
    if not (OperatingSystem.IsWindows()) then
        twoRepos (fun ws ->
            withLongFile ws
            teach ()
            attested ws (Some "c1")
            cliAt -9.0 ws [ "parts"; session ] |> ignore
            // to read it waits for one who writes
            let diff = ReviewStore.diffPath ws session 2
            File.Delete diff
            (use p = Diagnostics.Process.Start("mkfifo", [ diff ]) in p.WaitForExit())
            let o = JsonObject()
            for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", "c1"; "prompt", "review\nrest ok" ] do o[k] <- JsonValue.Create v
            let r = Hooks.handleIn 15_000 "prompt-submit" (o.ToJsonString()) t0
            (use _ = new FileStream(diff, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite) in ())
            Assert.Contains("timed out", r.Err)
            Assert.StartsWith("workspace: ", r.Out)
            Assert.Contains("recorded your answer to review round 2", r.Out))

[<Fact>]
let ``what cannot be kept stops no answer`` () =
    twoRepos (fun ws ->
        // a file where the folder belongs
        Directory.CreateDirectory(Registry.userRunsDirectory ()) |> ignore
        File.WriteAllText(paceDir (), "x")
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        Assert.Contains("verdict approved recorded", cliAt 9.0 ws (answer ws "review\nrest ok"))
        Assert.Empty(Pace.read ()))

// ---------------------------------------------------------------------------
// Gates
// ---------------------------------------------------------------------------

let private planGate = "  - id: approve-plan\n    type: gate\n    message: \"Is DOCS/plan.md right?\"\n    options: [approve, reject]\n    verdict_input: v\n    on_reject: abort\n"

/// The engine waits at a gate that asks about a file of 50 lines.
let private atPlan (f: string -> unit) =
    workspaceWith Ignores table planGate true (fun ws ->
        write (at ws "DOCS/plan.md") (String.replicate 50 "a step\n")
        write (at ws ".specify/workflows/runs/r1/state.json")
            """{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"approve-plan","created_at":"2026-12-22T08:00:00Z","step_results":{"fan:impl:1":{"type":"agent","status":"completed"},"fan:impl:2":{"type":"agent","status":"completed"},"fan:impl:9":{"type":"agent","status":"completed"},"approve-plan":{"type":"gate","status":"paused"}}}"""
        f ws)

let private next (ws: string) (seconds: float) =
    match Steps.nextWith false (nextOptions ws None) (t0.AddSeconds seconds) with
    | Ok r -> Assert.Equal<string list>([ "approve-plan" ], [ for c in r.Cards -> string c["key"] ])
    | Error e -> failwith e.Message

/// The engine of these tests cannot go on; the answer is stored before it is called.
let private say (ws: string) (seconds: float) (verdict: string) =
    Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "approve-plan"; Verdict = Some verdict } (t0.AddSeconds seconds) |> ignore

[<Fact>]
let ``a gate counts from the first step next, and its size is the files it asks about`` () =
    atPlan (fun ws ->
        next ws 0.0
        next ws 30.0
        say ws 90.0 "approve"
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal<string list>([ "gate approve-plan"; "terminal"; "approve" ], [ l.Question; l.Way; l.Answer ])
        Assert.Equal((Some 90.0, 50), (l.Seconds, l.Lines))
        Assert.Equal<string list>([ "DOCS/plan.md" ], names l)
        Assert.NotEqual<string>("", l.Record)
        // said twice: one answer
        say ws 95.0 "approve"
        Assert.Single(Pace.read ()) |> ignore)

[<Fact>]
let ``other files are another question at a gate, and a rejection approves nothing`` () =
    atPlan (fun ws ->
        next ws 0.0
        write (at ws "DOCS/plan.md") (String.replicate 60 "a step\n")
        next ws 300.0
        say ws 310.0 "reject"
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal((Some 10.0, 0, "reject"), (l.Seconds, l.Lines, l.Answer))
        Assert.Empty l.Files)

[<Fact>]
let ``a file that was approved with the same content does not count again`` () =
    atPlan (fun ws ->
        let hash = (RunGuard.fileHash (at ws "DOCS/plan.md")).Value
        let was session = { line 1 50 60.0 with Workspace = Pace.workspaceOf ws; Session = session; Files = [ "DOCS/plan.md", hash ] }
        Pace.add (was "another")
        next ws 0.0
        say ws 5.0 "approve"
        Assert.Equal(50, (List.last (Pace.read ())).Lines))
    atPlan (fun ws ->
        Pace.add { line 1 50 60.0 with Workspace = Pace.workspaceOf ws; Session = session; Files = [ "DOCS/plan.md", (RunGuard.fileHash (at ws "DOCS/plan.md")).Value ] }
        next ws 0.0
        say ws 5.0 "approve"
        let l = List.last (Pace.read ())
        Assert.Equal((0, 1), (l.Lines, l.Files.Length)))
    // an approval that nobody proved, or that was given in haste, is no reading; one that was read since is
    for proven, hurried, readAt, size in [ false, "", "", 50; true, "50 lines, 1 second", "", 50; true, "50 lines, 1 second", "2026-12-24T11:00:00Z", 0 ] do
        atPlan (fun ws ->
            Pace.add { line 1 50 60.0 with Workspace = Pace.workspaceOf ws; Session = session; Files = [ "DOCS/plan.md", (RunGuard.fileHash (at ws "DOCS/plan.md")).Value ]; Proven = proven; Hurried = hurried; ReadAt = readAt }
            next ws 0.0
            say ws 5.0 "approve"
            Assert.Equal((proven, hurried, readAt, size), (proven, hurried, readAt, (List.last (Pace.read ())).Lines)))

[<Fact>]
let ``a file that changed since the human read it at a gate is as large as the difference`` () =
    let plan (changed: int) = String.Join("\n", [ for i in 1..300 -> if i <= changed then $"another step {i}" else $"step {i}" ]) + "\n"
    let second (proven: bool) (seconds: float) (text: string) (readSince: bool) : Pace.Line =
        withState (fun () ->
            teach ()
            let answer (gate: string) (start: float) (took: float) (proven: bool) (text: string) =
                let hash = Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes text))
                Pace.noteShown (t0.AddSeconds start) "/w" session gate hash
                let at = t0.AddSeconds(start + took)
                Pace.record at (fun () -> { Project = "/w"; Session = session; Question = gate; Content = hash; Way = "chat"; Answer = "approve"; Proven = proven; At = Some at; Shown = None; Left = []; Earlier = []; Record = ""; Commits = []; Open = false; Destroys = false
                                            Files = [ { Path = "plan.md"; Hash = hash; Lines = text.Split('\n').Length - 1; Read = false } ]; Texts = [ "plan.md", text ] }) |> ignore
                List.last (Pace.read ())
            let first = answer "gate one" 0.0 seconds proven (plan 0)
            Assert.Equal((300, seconds < 10.0), (first.Lines, first.Hurried <> ""))
            if readSince then Assert.Equal(0, fst (pace [ "read"; first.Id ]))
            let l = answer "gate two" 3600.0 2.0 true text
            // the text itself is kept nowhere
            for f in Directory.GetFiles(paceDir (), "*", SearchOption.AllDirectories) do Assert.DoesNotContain("another step 2", File.ReadAllText f)
            l)
    let more = plan 3 + "one more\n"
    let read = second true 600.0 more false
    Assert.Equal((7, "", Some 2.0), (read.Lines, read.Hurried, read.Seconds))
    // no proof, or in haste: the human may see it for the first time now
    for l in [ second false 600.0 more false; second true 2.0 more false ] do Assert.Equal((301, "301 lines, 2 seconds"), (l.Lines, l.Hurried))
    // what is gone does not have to be read
    Assert.Equal(5, (second true 600.0 (String.replicate 5 "short\n") false).Lines)

[<Fact>]
let ``an answer to a gate without a proof is no reading for the next gate`` () =
    let gate (id: string) = planGate.Replace("approve-plan", id)
    workspaceWith Ignores table (gate "approve-draft" + gate "approve-plan") true (fun ws ->
        let engine = at ws ".specify/workflows/runs/r1/state.json"
        let atGate (id: string) =
            write engine ("""{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"GATE","created_at":"2026-12-22T08:00:00Z","step_results":{"fan:impl:1":{"type":"agent","status":"completed"},"fan:impl:2":{"type":"agent","status":"completed"},"fan:impl:9":{"type":"agent","status":"completed"},"GATE":{"type":"gate","status":"paused"}}}""".Replace("GATE", id))
        let answerAt (id: string) (seconds: float) =
            atGate id
            match Steps.nextWith false (nextOptions ws None) (t0.AddSeconds seconds) with
            | Ok r -> Assert.Equal<string list>([ id ], [ for c in r.Cards -> string c["key"] ])
            | Error e -> failwith e.Message
            Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = id; Verdict = Some "approve" } (t0.AddSeconds(seconds + 2.0)) |> ignore
            List.last (Pace.read ())
        teach ()
        let plan (changed: int) = String.Join("\n", [ for i in 1..300 -> if i <= changed then $"another step {i}" else $"step {i}" ]) + "\n"
        write (at ws "DOCS/plan.md") (plan 0)
        let first = answerAt "approve-draft" 0.0
        Assert.Equal((300, "300 lines, 2 seconds"), (first.Lines, first.Hurried))
        write (at ws "DOCS/plan.md") (plan 3 + "one more\n")
        let second = answerAt "approve-plan" 3600.0
        Assert.Equal((301, "301 lines, 2 seconds", Some 2.0), (second.Lines, second.Hurried, second.Seconds)))

[<Fact>]
let ``a hurried gate is told in the chat and in the terminal, and no way is named that is none`` () =
    let isTold (lines: string list) =
        match lines with
        | [ why; places ] ->
            Assert.Contains("this approval looks hurried: 50 lines, 1 second", why.Replace("This", "this"))
            Assert.EndsWith("orth reading: \"DOCS/plan.md\": 50 lines.", places)
        | other -> failwith $"{other}"
    atPlan (fun ws ->
        teach ()
        next ws -1.0
        match RunGuard.read ws session "r1" with
        | Ok(Some l) ->
            let gate: RunGuard.OpenGate = { Gate = "approve-plan"; Options = [ "approve"; "reject" ]; IssuedAt = "2026-12-24T11:00:00.0000000Z"; Chat = Some "c1" }
            Assert.Equal(Ok(), RunGuard.write ws { l with Attest = RunGuard.attestHook; OpenGates = [ gate ] })
        | other -> failwith $"{other}"
        Assert.Empty(said (message ws "c1" false "reject"))
        isTold (said (message ws "c1" false "approve")))
    atPlan (fun ws ->
        teach ()
        next ws 0.0
        let before, err = Console.Error, new StringWriter()
        // other tests may write there at the same time
        Console.SetError(TextWriter.Synchronized err)
        try say ws 1.0 "approve" finally Console.SetError before
        isTold (said (err.ToString())))

// ---------------------------------------------------------------------------
// The dashboard
// ---------------------------------------------------------------------------

/// The requests of the page, with what they give back.
let private withPage (ws: string) (f: (string -> JsonObject) -> unit) =
    let hub () = HubDataTests.build [ ws ]
    let routes, stop = AnswerWindow.forDashboard DashboardTests.page hub
    match Dashboard.Server.StartWith(0, DashboardTests.page, Some hub, routes) with
    | Error e -> failwith e
    | Ok server ->
        try
            f (fun target ->
                let r = DashboardTests.send IPAddress.Loopback server.Port "GET" (target.Replace("WHERE", $"workspace={HubData.workspaceId ws}&session={session}")) [ "Host", $"localhost:{server.Port}" ] ""
                Assert.Equal((target, 200), (target, r.Code))
                JsonNode.Parse(r.Body).AsObject())
        finally
            stop ignore
            server.Stop()

[<Fact>]
let ``the dashboard counts from its page, and an opened file from its opening`` () =
    twoRepos (fun ws ->
        withLongFile ws
        withPage ws (fun get ->
            let round = List.max (ReviewStore.rounds ws session)
            let page = get "/api/review?WHERE"
            Assert.Empty(Pace.openedNow ws session $"review round {round}")
            get $"""/api/review/change?WHERE&round={round}&part=1&changes={page["changes"]}""" |> ignore
            get $"""/api/review/change?WHERE&round={round}&part=1&changes={page["changes"]}""" |> ignore
            let path = (partsNow ws).Head.Path
            Assert.Equal<string list>([ path ], Pace.openedNow ws session $"review round {round}")
            // an older round is only looked at
            get "/api/review?WHERE&round=1" |> ignore
            let late = (DateTime.UtcNow.AddSeconds 3600.0 - t0).TotalSeconds
            cliAt late ws (answer ws "review\nrest ok") |> ignore
            let l = List.exactlyOne (Pace.read ())
            Assert.InRange(l.Seconds.Value, 3595.0, 7200.0)
            let o = List.exactlyOne l.Opened
            Assert.Equal(path, o.Path)
            Assert.True(o.Lines > 0 && o.Seconds <= l.Seconds.Value)
            // answered: looking at it again starts nothing
            get "/api/review?WHERE" |> ignore
            Assert.Empty(Directory.GetFiles(Path.Combine(paceDir (), "shown")))))

[<Fact>]
let ``a gate on the page of the dashboard is shown and its file opened`` () =
    atPlan (fun ws ->
        withPage ws (fun get ->
            let page = get "/api/gate?WHERE&gate=approve-plan"
            let number = [ for f in page["files"].AsArray() -> string f["path"], int (string f["number"]) ] |> List.find (fst >> (=) "DOCS/plan.md") |> snd
            get $"""/api/gate/file?WHERE&gate=approve-plan&file={number}&seen={page["seen"]}""" |> ignore
            Assert.Equal<string list>([ "DOCS/plan.md" ], Pace.openedNow ws session "gate approve-plan")))

/// The page of the dashboard that asks for a window: what the window shows, or None when it was refused.
let private withAsking (ws: string) (f: (string -> string) -> ((string * JsonNode) list -> JsonObject) -> string -> unit) =
    let key = ProofTests.SoftwarePasskey(-7, ProofTests.apple)
    WindowTests.addKey (WindowTests.listed "phone" 0u key ProofTests.apple true)
    let hub () = HubDataTests.build [ ws ]
    let routes, stop = AnswerWindow.forDashboard DashboardTests.page hub
    match Dashboard.Server.StartWith(0, DashboardTests.page, Some hub, routes) with
    | Error e -> failwith e
    | Ok server ->
        let id = HubData.workspaceId ws
        let get (port: int) (target: string) =
            let r = DashboardTests.send IPAddress.Loopback port "GET" (target.Replace("WHERE", $"workspace={id}&session={session}")) [ "Host", $"localhost:{port}" ] ""
            Assert.Equal((target, 200), (target, r.Code))
            r.Body
        let ask (fields: (string * JsonNode) list) =
            let o = JsonObject()
            for name, value in [ "workspace", (JsonValue.Create id :> JsonNode); "session", JsonValue.Create session ] @ fields do o[name] <- value
            let body = o.ToJsonString()
            let r =
                DashboardTests.send IPAddress.Loopback server.Port "POST" "/api/window"
                    [ "Host", $"localhost:{server.Port}"; "Origin", $"http://localhost:{server.Port}"; "Content-Type", "application/json"; "Content-Length", string (Text.Encoding.UTF8.GetByteCount body) ] body
            Assert.True((r.Code = 200), r.Body)
            // the dashboard itself only names the window
            Assert.Equal<string list>([ "port"; "expires" ], [ for KeyValue(k, _) in JsonNode.Parse(r.Body).AsObject() -> k ])
            JsonNode.Parse(get (int (JsonNode.Parse(r.Body).AsObject()["port"])) "/api/answer").AsObject()
        try f (get server.Port) ask $"http://localhost:{server.Port}"
        finally
            stop ignore
            server.Stop()

let private text (s: string) : JsonNode = JsonValue.Create s

/// What a window says of a hurried approval: the reason, and each place with its why.
let private hurriedIn (window: JsonObject) : string * (string * string) list =
    match window["hurried"] with
    | :? JsonObject as h ->
        Assert.Equal<string list>([ "why"; "places" ], [ for KeyValue(k, _) in h -> k ])
        let places = h["places"].AsArray()
        string h["why"], [ for p in places -> string p["path"], string p["why"] ]
    | _ -> failwith "the window says nothing of haste"

[<Fact>]
let ``the window says it before the answer is signed, for that answer alone, and the dashboard says nothing of it`` () =
    twoRepos (fun ws ->
        write (at ws "shop-api/db/drop.sql") "DROP TABLE orders;\n"
        // so long that a busy computer is quick enough
        write (at ws "shop-api/src/long.txt") (String.replicate 20_000 "x\n")
        cliAt 0.0 ws [ "open"; session ] |> ignore
        teach ()
        withAsking ws (fun get ask home ->
            let round = List.max (ReviewStore.rounds ws session)
            get "/api/review?WHERE" |> ignore
            let window = ask [ "round", JsonValue.Create round; "answer", text "review\nok shop-api/db/drop.sql\nrest ok" ]
            let why, places = hurriedIn window
            Assert.Matches("^20\\d\\d\\d lines, \\d+ (second|minute)s?", why)
            Assert.Equal<string list>([ "shop-api/db/drop.sql"; "shop-api/src/long.txt" ], places |> List.map fst |> List.truncate 2)
            Assert.StartsWith("destructive: ", snd places.Head)
            // where the links lead
            Assert.Equal<string list>([ home; HubData.workspaceId ws ], [ string window["dashboard"]; string window["workspace_id"] ])
            // asking kept nothing, and what is signed is as before
            Assert.Equal(40, (Pace.read ()).Length)
            Assert.DoesNotContain("hurried", string window["text"])
            Assert.Null((ask [ "round", JsonValue.Create round; "answer", text "review\nrest unread" ])["hurried"])
            // nothing else that the dashboard gives out has a word of it
            for target in [ "/api/hub"; "/api/review?WHERE"; "/api/diagrams?WHERE" ] do Assert.DoesNotContain("hurried", get target)))
    atPlan (fun ws ->
        write (at ws "DOCS/plan.md") (String.replicate 20_000 "a step\n")
        teach ()
        next ws (DateTime.UtcNow - t0).TotalSeconds
        withAsking ws (fun get ask _ ->
            Assert.DoesNotContain("hurried", get "/api/gate?WHERE&gate=approve-plan")
            let window = ask [ "gate", text "approve-plan"; "verdict", text "approve" ]
            Assert.Equal<(string * string) list>([ "DOCS/plan.md", "20000 lines" ], snd (hurriedIn window))
            Assert.Null((ask [ "gate", text "approve-plan"; "verdict", text "reject" ])["hurried"])))

[<Fact>]
let ``what the window of a gate did not say its page says after the signature`` () =
    atPlan (fun ws ->
        write (at ws "DOCS/plan.md") (String.replicate 20_000 "a step\n")
        teach ()
        let shown () = next ws (DateTime.UtcNow - t0).TotalSeconds
        shown ()
        Directory.Delete(Path.Combine(paceDir (), "shown"), true)
        let key = ProofTests.SoftwarePasskey(-7, ProofTests.apple)
        WindowTests.withWindows key (fun windows _ ->
            let human = WindowTests.Human(key, (WindowTests.opened windows ws (AnswerWindow.Gate("approve-plan", "approve"))).Port)
            Assert.Null(human.Get()["hurried"])
            shown ()
            Assert.Equal(200, human.Sign().Code)
            let page = human.After()
            Assert.Contains("approve is recorded for gate approve-plan", WindowTests.lines page)
            Assert.Contains($"This approval looks hurried: {(List.last (Pace.read ())).Hurried}. It counts all the same.", WindowTests.lines page)))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a signed answer is kept with its way, and the gate after a review asks for no reading of its own`` () =
    SignedAnswerTests.withGateOf "" RunGuard.attestNone (fun _ desk ws ->
        let started = Diagnostics.Stopwatch.StartNew()
        Steps.completeSigned (Some(Signing.answer desk.At None)) Secrets.realRunner None { Project = ws; Session = "s1"; Key = "approve-plan"; Verdict = Some "approve" } t0 |> ignore
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal(("terminal", true, SignedAnswerTests.theRecord(ws).Id), (l.Way, l.Proven, l.Record))
        // it was shown by the signing, and the time of the signing is in it
        // it is kept to a tenth of a second
        Assert.InRange(l.Seconds.Value, 0.0, started.Elapsed.TotalSeconds + 0.05))
    SignedAnswerTests.withRound (fun root desk ws ->
        let code, _, err = SignedAnswerTests.cli desk ws (SignedAnswerTests.answerFile root "review\nrest ok" @ [ "--sign" ])
        Assert.True((code = 0), err)
        let l = List.exactlyOne (Pace.read ())
        Assert.Equal(("terminal", true, true), (l.Way, l.Proven, l.Seconds.IsSome))
        Assert.True(l.Lines > 0))

// ---------------------------------------------------------------------------
// reins pace
// ---------------------------------------------------------------------------

[<Fact>]
let ``reins pace says what is kept, how many answers are missing, and what looks hurried`` () =
    twoRepos (fun ws ->
        let code, out = pace []
        Assert.Equal(0, code)
        for part in [ "on"; "reins pace off"; "0 answers"; "nothing is marked before 30 answers"; "0 of 100" ] do Assert.Contains(part, out)
        teach ()
        withLongFile ws
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        cliAt 9.0 ws (answer ws "review\nrest ok") |> ignore
        let l = List.last (Pace.read ())
        let code, out = pace []
        Assert.Equal(0, code)
        for part in [ "41 answers"; "40 of 100"; "1 line per second"; l.Id; session; "review round 2"; l.Hurried; $"reins pace read {l.Id}" ] do Assert.Contains(part, out)
        Assert.DoesNotContain("nothing is marked before", out)
        // read since: the mark goes, and when it was said stays
        let code, out = pace [ "read"; l.Id ]
        Assert.Equal(0, code)
        Assert.Contains("review round 2", out)
        let after = Pace.read ()
        Assert.Equal((41, stamp (24.0 * 60.0), l.Hurried), (after.Length, (List.last after).ReadAt, (List.last after).Hurried))
        Assert.DoesNotContain("reins pace read", snd (pace []))
        // the base is full: how to begin a new one
        for l in many 70 400 400.0 do Pace.add l
        let _, out = pace []
        for part in [ "the first 100 approvals of these"; "reins pace delete" ] do Assert.Contains(part, out)
        Assert.DoesNotContain("of 100", out)
        for id in [ "nothing"; "1" ] do
            let code, out = pace [ "read"; id ]
            Assert.Equal(1, code)
            Assert.Contains("reins pace shows them", out))

[<Fact>]
let ``off keeps nothing, on goes on, and delete takes all of it away`` () =
    twoRepos (fun ws ->
        teach ()
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        let code, out = pace [ "off" ]
        Assert.Equal(0, code)
        Assert.Contains("reins pace delete", out)
        Assert.Contains("off", snd (pace []))
        cliAt 0.0 ws [ "parts"; session ] |> ignore
        cliAt 9.0 ws (answer ws "review\nrest unread") |> ignore
        Assert.Equal(40, (Pace.read ()).Length)
        Assert.Equal(0, fst (pace [ "delete" ]))
        Assert.Empty(Pace.read ())
        Assert.False(Directory.Exists(Path.Combine(paceDir (), "shown")))
        // the switch stays as it was
        Assert.Contains("is off", snd (pace []))
        Assert.Equal(0, fst (pace [ "on" ]))
        cliAt 20.0 ws [ "parts"; session ] |> ignore
        cliAt 29.0 ws (answer ws "review\nrest ok") |> ignore
        Assert.Equal(Some 9.0, (List.exactlyOne (Pace.read ())).Seconds)
        // whatever else is there goes too, and what does not is said
        File.WriteAllText(Path.Combine(paceDir (), "answers.jsonl.tmp"), "a copy")
        Assert.Equal(0, fst (pace [ "delete" ]))
        Assert.Equal<string list>([ ".lock" ], [ for f in Directory.GetFileSystemEntries(paceDir ()) -> string (Path.GetFileName f) ])
        if not (OperatingSystem.IsWindows()) then
            let kept = Path.Combine(paceDir (), "shown")
            write (Path.Combine(kept, "x.json")) "{}"
            Pace.add (line 1 400 9.0)
            File.SetUnixFileMode(kept, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)
            try
                let code, out = pace [ "delete" ]
                Assert.Equal(1, code)
                Assert.Contains("shown", out)
                Assert.DoesNotContain("deleted: all", out)
                Assert.Empty(Pace.read ())
            finally
                File.SetUnixFileMode(kept, UnixFileMode.UserRead ||| UnixFileMode.UserExecute ||| UnixFileMode.UserWrite)
        for wrong in [ [ "of" ]; [ "read" ]; [ "off"; "x" ]; [ "delete"; "--all" ] ] do
            let code, out = pace wrong
            Assert.Equal(2, code)
            Assert.Contains("usage: reins pace", out))

[<Fact>]
let ``a line that cannot be read is passed over, and stays when another one changes`` () =
    twoRepos (fun _ ->
        Pace.add { line 1 400 9.0 with Id = "aaaa0001"; Hurried = "x" }
        File.AppendAllText(Path.Combine(paceDir (), "answers.jsonl"), "{\"id\":\n[]\n")
        Pace.add { line 2 400 9.0 with Id = "aaaa0002"; Hurried = "x" }
        Assert.Equal<string list>([ "aaaa0001"; "aaaa0002" ], [ for l in Pace.read () -> l.Id ])
        Assert.Equal(0, fst (pace [ "read"; "aaaa0002" ]))
        Assert.Contains("{\"id\":\n[]\n", File.ReadAllText(Path.Combine(paceDir (), "answers.jsonl")))
        Assert.Equal<bool list>([ false; true ], [ for l in Pace.read () -> l.ReadAt <> "" ]))

[<Fact>]
let ``a last line without its end takes no answer with it`` () =
    twoRepos (fun _ ->
        Directory.CreateDirectory(paceDir ()) |> ignore
        File.WriteAllText(Path.Combine(paceDir (), "answers.jsonl"), "{\"id\":\"x\"")
        Pace.add { line 1 400 9.0 with Id = "aaaa0001" }
        Pace.add { line 2 400 9.0 with Id = "aaaa0002" }
        Assert.Equal<string list>([ "aaaa0001"; "aaaa0002" ], [ for l in Pace.read () -> l.Id ])
        Assert.StartsWith("{\"id\":\"x\"\n{", File.ReadAllText(Path.Combine(paceDir (), "answers.jsonl"))))

// ---------------------------------------------------------------------------
// It is the human's: the guards
// ---------------------------------------------------------------------------

[<Fact>]
let ``an agent runs no form of reins pace`` () =
    let blocked (command: string) = Hooks.bashSecretDecision (Secrets.loadConfig None) command <> Hooks.Allow
    for command, expected in
        [ "reins pace", true
          "reins pace off", true
          "reins pace read 3f2a91c0", true
          "reins pace back src/a.txt", true
          "reins pace back --commit HEAD", true
          "reins pace; echo done", true
          "cd /w && reins pace | head", true
          "/usr/local/bin/reins pace delete", true
          "dotnet /x/Agentic.Tool.dll pace", true
          "dotnet run --project src/Agentic.Tool -- pace on", true
          "bash -c 'reins pace'", true
          "x=$(reins pace)", true
          "echo off | xargs reins pace", true
          "\"/opt/my tools/reins\" pace", true
          "reins queue", false
          "reins gates decisions", false
          "reins step next pace", false
          "reins review parts pace", false
          "grep -rn 'reins pace' docs", false
          "git commit -m 'reins pace shows the state'", false
          // text that is only said or written down
          "git add -A && git commit -m \"reins pace: a sentence\"", false
          "cd /w && git commit -q -m \"$(cat <<'EOF'\nPace\n\nreins pace delete takes all; `reins pace` shows it\nEOF\n)\"", false
          "git commit -F - <<'EOF'\nreins pace off\nEOF", false
          "gh pr create --title \"reins pace\" --body \"what reins pace shows\"", false
          "gh pr edit 5 --body \"$(cat <<'EOF'\n- `reins pace off`\nEOF\n)\" | cat", false
          "br create --title=\"reins pace delete leaves a file\" --type=bug", false
          "cat > notes.md <<'EOF'\nreins pace shows it\nEOF", false
          "grep -rn \"reins pace\" docs | head -5", false
          "echo 'then: reins pace' >> notes.md; git status", false
          // and text that runs
          "bash <<'EOF'\nreins pace\nEOF", true
          "cat <<'EOF' | bash\nreins pace\nEOF", true
          "cat <<EOF > notes.md\n$(reins pace)\nEOF", true
          "echo 'reins pace' | sh", true
          "bash <(echo 'reins pace')", true
          "eval \"$(echo 'reins pace')\"", true
          "git commit -m \"$(reins pace)\"", true
          "git commit -m \"`reins pace`\"", true
          "git commit -m \"$(cat <<EOF\n$(reins pace)\nEOF\n)\"", true
          "echo \"\\\\$(reins pace)\"", true
          "echo \"\\$(reins pace)\"", false
          "git commit -m \"$(reins pace) $(cat <<'EOF'\nx\nEOF\n)\"", true
          "git commit -m \"$(cat <<'EOF' | sh\nreins pace\nEOF\n)\"", true
          "git commit -m \"$(cat <<'EOF'\nx\nEOF\nreins pace\ncat <<'EOF'\nEOF\n)\"", true
          "cat > f <<EOF\n<<'x'\n$(reins pace)\nEOF", true
          "printf -v c '%s' 'reins pace off'; $c", true
          "printf -v c 'reins pace off' && $c", true
          "echo 'reins pace off'; $_", true
          "echo 'reins pace off'; ${_}", true
          "echo 'reins pace off'; bash -c \"$_\"", true
          "echo 'reins pace off'; eval $_", true
          "read -r c <<< 'reins pace off'; eval $c", true
          "git commit -m 'reins pace: no eval, no printf -v'", false
          "printf 'reins pace shows it' >> notes.md", false
          "git commit -m x && reins pace", true
          "git commit -m 'reins pace' && reins pace", true
          "git -c alias.x='!reins pace' x", true
          "git rebase --exec 'reins pace' main", true
          "rg --pre 'reins pace' x", true
          "git grep -O'reins pace' x", true
          "GIT_EDITOR='reins pace' git commit", true
          "echo '\0017\002 reins pace' && reins pace", true
          "ssh host 'reins pace'", true
          "python3 -c \"import os; os.system('reins pace')\"", true ] do
        Assert.Equal((command, expected), (command, blocked command))

let private hook (event: string) (ws: string) (tool: string) (fields: (string * string) list) : int * string =
    let input, o = JsonObject(), JsonObject()
    for key, value in fields do input[key] <- JsonValue.Create value
    o["cwd"] <- JsonValue.Create ws
    o["tool_name"] <- JsonValue.Create tool
    o["tool_input"] <- input
    let r = Hooks.handleIn 60_000 event (o.ToJsonString()) DateTime.UtcNow
    r.Code, r.Err

[<Fact>]
let ``no tool of an agent reads the list, whether a run is open or not`` () =
    let check (ws: string) =
        let state, dir = Registry.registryDirectory (), paceDir ()
        let list = Path.Combine(dir, "answers.jsonl")
        for command, expected in
            [ $"cat {list}", 2
              $"cat '{list}'", 2
              $"cat {state}/runs/*/answers.jsonl", 2
              $"cat {state}/runs/p*/answers.jsonl", 2
              $"grep -r approved {state}/runs", 2
              $"cp -R {state} /tmp/x", 2
              $"cd {dir} && cat answers.jsonl", 2
              $"cd {state}/runs && jq . pace/answers.jsonl", 2
              $"bash -c 'cat {list}'", 2
              $"python3 -c \"print(open('{list}').read())\"", 2
              $"echo x > {list}", 2
              $"rm -r {dir}", 2 ] do
            let code, err = hook "pre-bash" ws "Bash" [ "command", command ]
            Assert.True((code = expected), $"{command}: {code} {err}")
        for tool, key, path in [ "Read", "file_path", list; "Grep", "path", dir; "Grep", "path", state; "Grep", "path", Path.Combine(state, "runs"); "Glob", "path", dir; "Read", "file_path", Path.Combine(state, "runs", "x", "..", "pace", "answers.jsonl") ] do
            let code, err = hook "pre-read" ws tool [ key, path ]
            Assert.True((code = 2 && err.Contains "how fast the human answers"), $"{tool} {path}: {code} {err}")
        Assert.Equal(2, fst (hook "pre-edit" ws "Write" [ "file_path", list; "content", "" ]))
    twoRepos (fun ws ->
        Pace.add (line 1 400 9.0)
        check ws
        // no run is open: other files of the state may be read, as before
        let elsewhere = Path.Combine(Path.GetTempPath(), "pace-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory elsewhere |> ignore
        try
            check elsewhere
            let state = TestHelpers.inShell (Registry.registryDirectory ())
            for command in [ $"ls {state}/runs"; $"ls -la {state}"; $"cat {state}/runs/0123/s1/r1.json"; $"cat {state}/config.toml"; "cat pace/answers.jsonl" ] do
                let code, err = hook "pre-bash" elsewhere "Bash" [ "command", command ]
                Assert.True((code = 0), $"{command}: {err}")
            // a pattern for the folder of the project that no file of the list can match
            for command, expected in [ $"cat {state}/runs/*/s1/r1.json", 0; $"jq . {state}/runs/*/project.json", 0; $"cat {state}/runs/*/s*", 2; $"cat {state}/runs/*/*.jsonl", 2; $"grep -r x {state}/runs/*", 2; $"cat {state}/runs/pace/x", 2 ] do
                let code, err = hook "pre-bash" elsewhere "Bash" [ "command", command ]
                Assert.True((code = expected), $"{command}: {code} {err}")
            // a search from above gets into the folder, unless it looks for other files
            let above = string (Path.GetDirectoryName state)
            for tool, fields, expected in
                [ "Grep", [ "path", above; "pattern", "x" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "glob", "*.jsonl" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "glob", "**/*.{md,json}" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "glob", "!*.md" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "glob", "*.{ts,tsx}" ], 0
                  "Grep", [ "path", above; "pattern", "answers.jsonl"; "glob", "*.fs" ], 0
                  "Grep", [ "path", above; "pattern", "x"; "glob", "*.ts,*.tsx" ], 0
                  "Grep", [ "path", above; "pattern", "x"; "glob", "*.ts, *.jsonl" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "glob", "*.ts,*.json" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "type", "ts" ], 0
                  "Grep", [ "path", above; "pattern", "x"; "type", "json" ], 2
                  "Grep", [ "path", above; "pattern", "x"; "type", "all" ], 2
                  "Glob", [ "path", above; "pattern", "**/*" ], 2
                  "Glob", [ "path", above; "pattern", "**/*.jsonl" ], 2
                  "Glob", [ "path", above; "pattern", "**/*.md" ], 0
                  "Glob", [ "pattern", state + "/runs/*/*" ], 2
                  "Glob", [ "pattern", "**/*" ], 0 ] do
                let code, err = hook "pre-read" elsewhere tool fields
                Assert.True((code = expected), $"{tool} {fields}: {code} {err}")
        finally
            Directory.Delete(elsewhere, true)
        let code, err = hook "pre-read" ws "Read" [ "file_path", at ws "docs/more.md" ]
        Assert.True((code = 0), err))

[<Fact>]
let ``reins pace says only what holds for the answers that are there`` () =
    let shown (history: Pace.Line list) (off: bool) =
        let mutable text = ""
        twoRepos (fun _ ->
            for l in history do Pace.add l
            if off then pace [ "off" ] |> ignore
            text <- snd (pace []))
        text
    let without (n: int) = [ for l in many n 400 400.0 -> { l with Lines = 0 } ]
    // both that is missing
    Assert.Contains("nothing is marked before 30 answers and 10 approvals of changes of these; 10 and 8 to go", shown (without 18 @ many 2 400 400.0) false)
    Assert.Contains("nothing is marked before 30 answers and 10 approvals of changes of these; 10 and 0 to go", shown (many 20 400 400.0) false)
    Assert.Contains("nothing is marked before 30 answers and 10 approvals of changes of these; 0 and 5 to go", shown (without 35 @ many 5 400 400.0) false)
    // the pace of the ones it holds against, which a year later is not the usual one
    let full = shown (many 100 400 400.0) false
    Assert.Contains("later approvals are held against the first 100 approvals of these, and against those of these you said you have read", full)
    Assert.Contains("the pace of these: 1 line per second", full)
    for text in [ full; shown [] false ] do Assert.DoesNotContain("usual", text)
    // off: nothing is held against anything
    let off = shown (many 100 400 400.0) true
    Assert.Contains("is off", off)
    for word in [ "to go"; "held against"; "nothing is marked" ] do
        Assert.DoesNotContain(word, off)
        Assert.DoesNotContain(word, shown [] true)

[<Fact>]
let ``a mark taken off an approval without a proof is not counted, and that is said`` () =
    twoRepos (fun _ ->
        for proven, id in [ true, "aaaa0001"; false, "aaaa0002" ] do
            Pace.add { fresh 800 1.0 with Id = id; Hurried = "x"; Proven = proven }
            let code, text = pace [ "read"; id ]
            Assert.Equal(0, code)
            Assert.Equal(not proven, text.Contains "it was neither signed nor given in the chat, so later approvals are not held against it"))

// ---------------------------------------------------------------------------
// The questions before the gate, when a hurried approval may destroy something (FR-034)
// ---------------------------------------------------------------------------

let private reviewGate = "  - id: review-final\n    type: gate\n    message: \"Final review.\"\n    options: [approve, reject]\n    verdict_input: v\n    verdict_file: review\n    on_reject: abort\n"

/// Round 1 with a dropped table and a long file, shown in the chat `c1` so many seconds before 12:00; the engine waits at the review gate.
let atReviewFor (shown: float) (f: string -> unit) =
    workspaceWith Ignores table reviewGate true (fun ws ->
        StepSessionsTests.allHooks ws
        dispatch ws
        closeRuns ws
        write (at ws ".specify/workflows/runs/r1/state.json")
            """{"run_id":"r1","workflow_id":"wf","status":"paused","current_step_id":"review-final","created_at":"2026-12-22T08:00:00Z","step_results":{"fan:impl:1":{"type":"agent","status":"completed"},"fan:impl:2":{"type":"agent","status":"completed"},"fan:impl:9":{"type":"agent","status":"completed"},"review-final":{"type":"gate","status":"paused"}}}"""
        withDrop ws
        teach ()
        // the runs were closed by hand
        match Steps.nextWith false { nextOptions ws None with AcceptProtected = true } (t0.AddSeconds -10.0) with
        | Ok r -> Assert.Equal<string list>([ "review-final" ], [ for c in r.Cards -> string c["key"] ])
        | Error e -> failwith e.Message
        attested ws (Some "c1")
        cliAt -shown ws [ "parts"; session ] |> ignore
        f ws)

let atReview = atReviewFor 9.0

/// The human's answer in the chat at 12:00, and what the agent reads when it stores it.
let private inChat (ws: string) (text: string) : string =
    let said = message ws "c1" false text
    Assert.True(said.Contains("recorded your answer", StringComparison.Ordinal), said)
    cliAt 5.0 ws [ "answer"; session ]

let allOk = "review\nok shop-api/db/drop.sql\nrest ok"
let private approvedAtGate (ws: string) = [ for a in RunGuard.readAnswers ws session "r1" -> a.Verdict ]
let private lastAsked () = (List.last (Pace.read ())).Asked

let private inOrder (parts: string list) (text: string) =
    (0, parts) ||> List.fold (fun from part ->
        match text.IndexOf(part, from, StringComparison.Ordinal) with
        | -1 -> failwith $"'{part}' is not there, or not after the one before it:\n{text}"
        | i -> i + part.Length) |> ignore

[<Fact>]
let ``a hurried approval in the chat that may destroy something brings the facts and the questions before the gate`` () =
    atReview (fun ws ->
        let out = inChat ws allOk
        inOrder
            [ "verdict approved recorded"; "next: "; "shop-api/db/drop.sql"; "what is lost: the table 'orders' and its rows"; "the way back: no way back found"; "a copy: not known"
              "at most three questions, one at a time"; "One word"; "skip"
              // the way out that ends less comes first
              $"reins review open {session}"; "change N"; "unread N"; "reject"
              $"run reins step next {session} again, then show the gate"; $"reins step done {session} review-final --verdict"; "--asked answered"; "--asked skipped" ]
            out
        Assert.Equal(Pace.notAsked, lastAsked ())
        // it is stored like any other, and nothing waits
        Assert.Equal("approved", (ReviewStore.readVerdict ws session 1).Value.Verdict))

[<Fact>]
let ``no question is asked when one of the three is missing`` () =
    let none (name: string) (out: string) =
        Assert.False(out.Contains("questions", StringComparison.Ordinal), $"{name}: {out}")
        Assert.Equal((name, ""), (name, lastAsked ()))
    atReview (fun ws -> none "a terminal" (cliAt 5.0 ws (answer ws allOk)))
    atReview (fun ws -> none "the destructive file is not approved" (inChat ws "review\nunread shop-api/db/drop.sql\nrest ok"))
    atReviewFor 4000.0 (fun ws -> none "no haste" (inChat ws allOk))
    twoRepos (fun ws ->
        withLongFile ws
        teach ()
        attested ws (Some "c1")
        cliAt -9.0 ws [ "parts"; session ] |> ignore
        let out = inChat ws "review\nrest ok"
        Assert.NotEqual<string>("", (List.last (Pace.read ())).Hurried)
        none "nothing is destroyed" out)

[<Fact>]
let ``when other files wait for an answer the questions come first, and the word for the gate later`` () =
    atReview (fun ws ->
        let out = inChat ws "review\nok shop-api/db/drop.sql shop-api/src/long.txt\nrest unread"
        inOrder [ "what is lost"; "at most three questions"; "unread"; $"reins step next {session}"; $"reins step done {session} review-final --verdict V --asked answered"; "--asked skipped" ] out
        Assert.Equal(Pace.notAsked, lastAsked ())
        // as it says, the next answer takes the approval back
        Assert.Contains("1 unread", inChat ws "review\nunread shop-api/db/drop.sql\nrest ok"))

/// Another session of the workspace that waits at a gate of its own, shown in `chat`.
let beside (ws: string) (name: string) (chat: string) =
    let run, sdir = "run-" + name, Runs.sessionDir ws name
    let folder = $".specify/workflows/runs/{run}"
    write (at sdir "state.json") ("""{"session":"NAME","status":"in_progress","lane_status":"confirmed","flow":"full","workflow":{"id":"wf","run_id":"RUN","status":"paused"}}""".Replace("NAME", name).Replace("RUN", run))
    write (at ws $"{folder}/workflow.yml") ("workflow:\n  id: wf\nsteps:\n" + planGate)
    write (at ws $"{folder}/inputs.json") """{"inputs":{}}"""
    write (at ws $"{folder}/state.json") ("""{"run_id":"RUN","workflow_id":"wf","status":"paused","current_step_id":"approve-plan","step_results":{"approve-plan":{"type":"gate","status":"paused"}},"error":null}""".Replace("RUN", run))
    let ours = match RunGuard.read ws session "r1" with Ok(Some l) -> l | other -> failwith $"{other}"
    let gate: RunGuard.OpenGate = { Gate = "approve-plan"; Options = [ "approve"; "reject" ]; IssuedAt = "2026-12-24T11:00:00.0000000Z"; Chat = Some chat }
    let hash = (RunGuard.fileHash (at ws $"{folder}/workflow.yml")).Value
    Assert.Equal(Ok(), RunGuard.write ws { ours with Session = name; RunId = run; Hash = hash; Gates = [ "approve-plan" ]; Ledger = []; OpenGates = [ gate ] })
    let n: Runs.NewRun =
        { Key = "approve-plan"; Session = name; EngineRunId = Some run; StepId = "approve-plan"; TaskId = None; Role = "gate"; Agent = "human"; AgentLayer = "core"
          Isolation = "none"; Host = "claude"; RetryCap = 2; StaleAfterMin = 30; Tier = Escalation.Strong; Model = None }
    Assert.True((Runs.openRun sdir t0 n).IsOk)
    Assert.True((Runs.dispatchRun sdir t0 "approve-plan").IsOk)
    write (at (Runs.runDir sdir "approve-plan") "card.json")
        """{"key":"approve-plan","step_id":"approve-plan","kind":"gate","workflow_id":"wf","gate":{"message":"Is the plan right?","options":["approve","reject"],"verdict_input":"v"}}"""

/// A message of the human so many seconds after 12:00.
let private types (ws: string) (chat: string) (seconds: float) (text: string) : string =
    let o = JsonObject()
    for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", chat; "prompt", text ] do o[k] <- JsonValue.Create v
    ChatRows.sent chat text ChatRows.typed |> ChatRows.into o
    (Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) (t0.AddSeconds seconds)).Out

let private given (ws: string) (name: string) = [ for a in RunGuard.readAnswers ws name ("run-" + name) do if a.Verdict <> "" then a.Verdict ]

/// `step done` at the review gate, one minute after the answer. The engine of these tests cannot go on after it.
let private doneAtReview (ws: string) (asked: string) (verdict: string) : string =
    match Steps.completeAsked asked fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "review-final"; Verdict = Some verdict } (t0.AddSeconds 60.0) with
    | Ok _ -> ""
    | Error e -> e.Message

let private ledger (ws: string) = match RunGuard.read ws session "r1" with Ok(Some l) -> [ for e in l.Ledger -> e.Verdict ] | other -> failwith $"{other}"

/// The agent runs `reins step next` in `chat`, so many seconds after 12:00.
let nextIn (ws: string) (chat: string) (seconds: float) =
    Assert.Equal(Ok(), RunGuard.writeChatBinding ws session chat (t0.AddSeconds(seconds - 1.0)))
    match Steps.nextWith false { nextOptions ws None with AcceptProtected = true } (t0.AddSeconds seconds) with
    | Ok _ -> ()
    | Error e -> failwith e.Message

let private atGate (ws: string) = [ for a in RunGuard.readAnswers ws session "r1" do if a.Verdict <> "" then a.Verdict ]

[<Fact>]
let ``while the questions may go on, nothing typed in their chat answers a gate, until step next shows it again`` () =
    atReview (fun ws ->
        beside ws "s2" "c1"
        beside ws "s3" "c3"
        inChat ws allOk |> ignore
        for word in [ "approve"; "Approve."; "reject"; "review-final approve"; "s1 approve"; "s2 approve"; "yes"; "так"; "no"; "there is no copy" ] do
            let out = types ws "c1" 10.0 word
            Assert.Equal<string * string list>((word, []), (word, atGate ws @ given ws "s2"))
            // it says which session, why, and what to do
            for part in [ "questions about session s1"; $"The gate is shown again after the questions: let the agent run, with its Bash tool: reins step next {session}" ] do Assert.Contains(part, out)
            Assert.DoesNotContain("reply with just: approve | reject", out)
        // the agent cannot pass on what is not there
        Assert.Empty(ledger ws)
        // the other chats and sessions are not touched
        types ws "c3" 11.0 "yes" |> ignore
        Assert.Equal<string list>([ "approve" ], given ws "s3")
        // shown again in another chat: this one waits as before
        nextIn ws "c4" 20.0
        types ws "c1" 21.0 "s2 approve" |> ignore
        Assert.Empty(given ws "s2")
        nextIn ws "c1" 30.0
        types ws "c1" 31.0 "s2 approve" |> ignore
        Assert.Equal<string list>([ "approve" ], given ws "s2")
        types ws "c1" 32.0 "review-final approve" |> ignore
        Assert.Equal<string list>([ "approve" ], atGate ws))

[<Fact>]
let ``step next opens the gate anew after the questions, so an older answer counts no more`` () =
    let issued (ws: string) = match RunGuard.read ws session "r1" with Ok(Some l) -> [ for g in l.OpenGates -> g.IssuedAt ] | other -> failwith $"{other}"
    atReview (fun ws ->
        let before = issued ws
        nextIn ws "c1" -5.0
        Assert.Equal<string list>(before, issued ws)
        inChat ws allOk |> ignore
        // whoever wrote it, and however it came there
        let word: RunGuard.Attestation = { RunId = "r1"; Gate = "review-final"; Verdict = "approve"; At = (t0.AddSeconds 10.0).ToString "o"; PromptHash = "x"; Chat = Some "c1"; From = None }
        Assert.Equal(Ok(), RunGuard.appendAnswer ws session word)
        nextIn ws "c1" 20.0
        Assert.Equal<string list>([ (t0.AddSeconds 20.0).ToString "o" ], issued ws)
        let lock = match RunGuard.read ws session "r1" with Ok(Some l) -> l | other -> failwith $"{other}"
        Assert.Equal(None, RunGuard.attestationFor lock (RunGuard.readAnswers ws session "r1") "review-final")
        // once: shown again later it keeps the answer that is there
        nextIn ws "c1" 30.0
        Assert.Equal<string list>([ (t0.AddSeconds 20.0).ToString "o" ], issued ws))

[<Fact>]
let ``after that only the option itself answers the review gate, until a new round, and no other gate is held`` () =
    // without the questions other words are an answer, as always
    atReview (fun ws ->
        inChat ws "review\nunread shop-api/db/drop.sql\nrest ok" |> ignore
        types ws "c1" 10.0 "yes" |> ignore
        Assert.Equal<string list>([ "approve" ], atGate ws))
    atReview (fun ws ->
        inChat ws allOk |> ignore
        nextIn ws "c1" 10.0
        // the human takes the list of their answers away, and the files are shown once more
        Assert.Equal(0, fst (pace [ "delete" ]))
        cliAt 11.0 ws [ "parts"; session ] |> ignore
        for word in [ "yes"; "ok"; "Ok."; "так"; "no"; "ні"; "lgtm"; "skip"; "review-final yes" ] do
            let out = types ws "c1" 12.0 word
            Assert.Equal<string * string list>((word, []), (word, atGate ws))
            Assert.Contains("reply with just: approve | reject", out)
            Assert.Equal(word <> "skip", out.Contains $"For the gate review-final (session {session}) the human types the option itself: approve or reject")
        // a yes that may be meant for this gate is none for another one in this chat; by name it is
        beside ws "s2" "c1"
        types ws "c1" 13.0 "yes" |> ignore
        Assert.Empty(given ws "s2")
        types ws "c1" 14.0 "s2 yes" |> ignore
        Assert.Equal<string list>([ "approve" ], given ws "s2")
        Assert.Empty(atGate ws)
        types ws "c1" 15.0 "review-final approve" |> ignore
        Assert.Equal<string list>([ "approve" ], atGate ws))
    atReview (fun ws ->
        inChat ws allOk |> ignore
        nextIn ws "c1" 10.0
        cliAt 20.0 ws [ "open"; session ] |> ignore
        types ws "c1" 21.0 "yes" |> ignore
        Assert.Equal<string list>([ "approve" ], atGate ws))

[<Fact>]
let ``when the way back is taken the gate is still shown again first, and a session that is closed holds nothing`` () =
    atReview (fun ws ->
        inChat ws allOk |> ignore
        for verb in [ "open"; "parts" ] do cliAt 20.0 ws [ verb; session ] |> ignore
        types ws "c1" 21.0 "approve" |> ignore
        Assert.Empty(atGate ws)
        // a review is answered as always, and what comes after it says how the gate is shown
        Assert.Contains("recorded your answer", types ws "c1" 4000.0 "review\nok shop-api/db/drop.sql .claude/settings.json\nrest ok")
        Assert.Contains($"reins step next {session}", cliAt 4001.0 ws [ "answer"; session ]))
    atReview (fun ws ->
        beside ws "s2" "c1"
        inChat ws allOk |> ignore
        types ws "c1" 10.0 "yes" |> ignore
        Assert.Empty(given ws "s2")
        Assert.Contains("closed", Steps.closeSession ws session (t0.AddSeconds 20.0))
        types ws "c1" 21.0 "yes" |> ignore
        Assert.Equal<string list>([ "approve" ], given ws "s2"))

[<Fact>]
let ``the questions hold the chat that got them, also when the answer was typed in another one`` () =
    atReview (fun ws ->
        beside ws "s2" "c1"
        beside ws "s3" "c2"
        message ws "c1" false allOk |> ignore
        let o = JsonObject()
        for k, v in [ "cwd", ws; "hook_event_name", "PreToolUse"; "tool_name", "Bash"; "session_id", "c2" ] do o[k] <- JsonValue.Create v
        let input = JsonObject()
        input["command"] <- JsonValue.Create $"reins review answer {session}"
        o["tool_input"] <- input
        Assert.Equal(0, (Hooks.handleIn 60_000 "pre-bash" (o.ToJsonString()) (t0.AddSeconds 4.0)).Code)
        Assert.Equal(Some "c2", RunGuard.chatBinding ws session (t0.AddSeconds 5.0))
        cliAt 5.0 ws [ "answer"; session ] |> ignore
        types ws "c2" 10.0 "yes" |> ignore
        Assert.Empty(given ws "s3")
        types ws "c1" 11.0 "s2 yes" |> ignore
        Assert.Equal<string list>([ "approve" ], given ws "s2"))

[<Fact>]
let ``all that is lost is named, however much it is`` () =
    twoRepos (fun ws ->
        write (at ws "shop-api/db/drop.sql") (String.Join("\n", [ for i in 1..10 -> $"DROP TABLE a_rather_long_table_name_{i};" ]) + "\n")
        withLongFile ws
        teach ()
        attested ws (Some "c1")
        cliAt -9.0 ws [ "parts"; session ] |> ignore
        let said = message ws "c1" false allOk
        let out = cliAt 5.0 ws [ "answer"; session ]
        for i in 1..10 do
            Assert.Contains($"a_rather_long_table_name_{i}'", out)
            // the place worth reading that the hook names
            Assert.Contains($"a_rather_long_table_name_{i}'", said)
        // a lane without a review gate: only the chat is held, and it says how that ends
        Assert.Contains($"reins step next {session}", out)
        Assert.DoesNotContain("--asked", out)
        beside ws "s2" "c1"
        types ws "c1" 10.0 "s2 yes" |> ignore
        Assert.Empty(given ws "s2")
        nextIn ws "c1" 20.0
        types ws "c1" 21.0 "s2 yes" |> ignore
        Assert.Equal<string list>([ "approve" ], given ws "s2"))

[<Fact>]
let ``who does not want it any more has the files open again in a new round, and the old approval passes no gate then`` () =
    for said, state in [ "change shop-api/db/drop.sql keep the table", "changes"; "unread shop-api/db/drop.sql", "unread" ] do
        atReview (fun ws ->
            inChat ws allOk |> ignore
            runsIn ws "c1"
            cliAt 20.0 ws [ "open"; session ] |> ignore
            nextIn ws "c1" 21.0
            types ws "c1" 22.0 "approve" |> ignore
            Assert.Contains("round 2 has no verdict file", doneAtReview ws "answered" "approve")
            Assert.Empty(ledger ws)
            Assert.Equal(Pace.notAsked, lastAsked ())
            cliAt 25.0 ws [ "parts"; session ] |> ignore
            // it was approved in round 1, and takes another answer now
            Assert.Contains("recorded your answer", message ws "c1" false $"review\n{said}\nrest unread")
            Assert.Contains("recorded for round 2", cliAt 30.0 ws [ "answer"; session ])
            Assert.Equal(state, ((ReviewStore.readAnswer ws session 2).Value.Parts |> List.find (fun p -> p.Path = "shop-api/db/drop.sql")).State)
            types ws "c1" 40.0 "approve" |> ignore
            Assert.Contains("approve is refused", doneAtReview ws "" "approve")
            Assert.Empty(ledger ws))
    // or the gate is answered with reject
    atReview (fun ws ->
        inChat ws allOk |> ignore
        nextIn ws "c1" 10.0
        types ws "c1" 11.0 "reject" |> ignore
        let said = doneAtReview ws "answered" "reject"
        Assert.Equal<string * string list>((said, [ "reject" ]), (said, ledger ws)))

[<Fact>]
let ``step done keeps whether the questions were answered or skipped, and without the word that they were not asked`` () =
    for asked, kept in [ "answered", "answered"; "skipped", "skipped"; "", Pace.notAsked ] do
        atReview (fun ws ->
            inChat ws allOk |> ignore
            message ws "c1" false "yes, there is one in the cellar" |> ignore
            nextIn ws "c1" 10.0
            types ws "c1" 11.0 "approve" |> ignore
            let said = doneAtReview ws asked "approve"
            Assert.Equal<string * string list>((said, [ "approve" ]), (said, ledger ws))
            let review = Pace.read () |> List.find (fun l -> l.Question = "review round 1" && l.Hurried <> "")
            Assert.Equal((asked, kept), (asked, review.Asked))
            // it takes no mark off, and the list says it
            Assert.False(Pace.hasLooked review)
            Assert.Contains($"the questions: {kept}", snd (pace []))
            // said again it changes nothing
            doneAtReview ws "skipped" "approve" |> ignore
            Assert.Equal(kept, (Pace.read () |> List.find (fun l -> l.Id = review.Id)).Asked)
            // no word of the human
            for f in Directory.EnumerateFiles(Registry.userRunsDirectory (), "*", SearchOption.AllDirectories) do Assert.DoesNotContain("cellar", File.ReadAllText f))

[<Fact>]
let ``--asked is for the round whose questions were given out last, and no older line gets it`` () =
    let asked () = [ for l in Pace.read () do if l.Hurried <> "" && l.Asked <> "" then l.Question, l.Asked ]
    atReview (fun ws ->
        inChat ws allOk |> ignore
        write (at ws "shop-api/db/drop.sql") "DROP TABLE orders;\nDROP TABLE customers;\n"
        write (at ws "shop-api/src/long.txt") (String.replicate 900 "y\n")
        for verb in [ "open"; "parts" ] do cliAt 20.0 ws [ verb; session ] |> ignore
        let said = types ws "c1" 30.0 "review\nok shop-api/db/drop.sql .claude/settings.json\nrest ok"
        Assert.True(said.Contains "recorded your answer", said)
        Assert.Contains("at most three questions", cliAt 31.0 ws [ "answer"; session ])
        types ws "c1" 35.0 "there is a copy" |> ignore
        nextIn ws "c1" 40.0
        types ws "c1" 41.0 "approve" |> ignore
        doneAtReview ws "answered" "approve" |> ignore
        Assert.Equal<(string * string) list>([ "review round 1", Pace.notAsked; "review round 2", "answered" ], asked ()))

[<Fact>]
let ``another word after --asked is refused with the usage, and nothing is stored`` () =
    atReview (fun ws ->
        inChat ws allOk |> ignore
        nextIn ws "c1" 10.0
        types ws "c1" 11.0 "approve" |> ignore
        for asked in [ "yes"; "not asked"; "Answered" ] do
            Assert.Equal(1, Steps.runCli [ "done"; session; "review-final"; "--verdict"; "approve"; "--target"; ws; "--asked"; asked ])
        Assert.Empty(ledger ws)
        Assert.Equal(Pace.notAsked, lastAsked ()))

/// What `f` writes for the human beside its result.
let private warned (f: unit -> 'a) : 'a * string =
    let before, err = Console.Error, new StringWriter()
    // other tests may write there at the same time
    Console.SetError(TextWriter.Synchronized err)
    let result = try f () finally Console.SetError before
    result, err.ToString()

// Here for `warned`: standard error is one for all, and no other class of tests puts something else there.
[<Fact>]
let ``an answer of an unknown sender counts where nothing marked is approved, and one line says so`` () =
    let unknown = "who sent the answer in the chat is not known"
    let sends (ws: string) (chat: string) (text: string) =
        let o = JsonObject()
        for k, v in [ "cwd", ws; "hook_event_name", "UserPromptSubmit"; "session_id", chat; "prompt", text ] do o[k] <- JsonValue.Create v
        Assert.Contains("recorded your answer", (Hooks.handleIn 60_000 "prompt-submit" (o.ToJsonString()) (t0.AddSeconds 10.0)).Out)
    atReview (fun ws ->
        beside ws "s2" "c1"
        sends ws "c1" "s2 approve"
        let run () = Steps.completeAsked "" fakeGitleaks (Some "gitleaks") { Project = ws; Session = "s2"; Key = "approve-plan"; Verdict = Some "approve" } (t0.AddSeconds 60.0)
        let said = snd (warned run)
        for part in [ unknown; "If the human did not type it, they say so now and run: reins step close s2"; "reins step done s2 approve-plan --verdict approve --sign" ] do Assert.Contains(part, said)
        match RunGuard.read ws "s2" "run-s2" with
        | Ok(Some l) -> Assert.Equal<(string * string) list>([ "approve", "sender-unknown" ], [ for e in l.Ledger -> e.Verdict, e.Source ])
        | other -> failwith $"{other}"
        sends ws "c1" "review\nchange shop-api/db/drop.sql no\nrest ok"
        let out, said = warned (fun () -> cliAt 30.0 ws [ "answer"; session ])
        Assert.Contains("verdict changes_requested", out)
        for part in [ unknown; $"reins review open {session}"; $"reins review answer {session} --round 1 --file FILE --sign" ] do Assert.Contains(part, said))

[<Fact>]
let ``when step next is refused the hook says how the other gates are answered`` () =
    for name, path in [ "the state of the engine", ".specify/workflows/runs/r1/state.json"; "the manifest", "pipeline.manifest.json" ] do
        atReview (fun ws ->
            beside ws "s2" "c1"
            inChat ws allOk |> ignore
            File.WriteAllText(at ws path, "{")
            let next = try (Steps.nextWith false { nextOptions ws None with AcceptProtected = true } (t0.AddSeconds 20.0)).IsOk with _ -> false
            Assert.Equal((name, false), (name, next))
            let out = types ws "c1" 21.0 "s2 approve"
            Assert.Empty(given ws "s2")
            Assert.Contains("When that is refused, the other gates are answered in another chat or in the dashboard, or the human ends session s1 in a terminal: reins step close s1", out)
            // and that is so
            Steps.closeSession ws session (t0.AddSeconds 22.0) |> ignore
            types ws "c1" 23.0 "s2 approve" |> ignore
            Assert.Equal<string * string list>((name, [ "approve" ]), (name, given ws "s2")))

[<Fact>]
let ``a gate that another chat shows by now is answered there, and then the chat of the questions is free`` () =
    let gateIn (ws: string) = match RunGuard.read ws session "r1" with Ok(Some l) -> [ for g in l.OpenGates -> g.Chat ] | other -> failwith $"{other}"
    for others in [ true; false ] do
        atReview (fun ws ->
            if others then beside ws "s2" "c1"
            inChat ws allOk |> ignore
            types ws "c1" 10.0 "there is a copy" |> ignore
            nextIn ws "c2" 20.0
            for word in [ "s2 approve"; "approve" ] do
                let out = types ws "c1" 21.0 word
                Assert.Contains("the gate review-final of session s1 is shown in another chat by now, and is answered there", out)
                // that would take the gate away from there
                Assert.DoesNotContain("reins step next s1", out)
            if others then Assert.Empty(given ws "s2")
            Assert.Equal<string option list>([ Some "c2" ], gateIn ws)
            types ws "c2" 22.0 "approve" |> ignore
            let said = doneAtReview ws "answered" "approve"
            Assert.Equal<string * string list>((said, [ "approve" ]), (said, ledger ws))
            Assert.Equal("answered", (Pace.read () |> List.find (fun l -> l.Question = "review round 1" && l.Hurried <> "")).Asked)
            if others then
                types ws "c1" 100.0 "s2 approve" |> ignore
                Assert.Equal<string list>([ "approve" ], given ws "s2"))

[<Fact>]
let ``a chat that ran something for the session before the human answered does not get the questions`` () =
    for name, seconds, held in [ "before the answer", -300.0, "c1"; "after it", 3.0, "c2" ] do
        atReview (fun ws ->
            beside ws "s2" "c1"
            beside ws "s3" "c2"
            message ws "c1" false allOk |> ignore
            Assert.Equal(Ok(), RunGuard.writeChatBinding ws session "c2" (t0.AddSeconds seconds))
            // no hook saw this one
            cliAt 5.0 ws [ "answer"; session ] |> ignore
            for chat, other in [ "c1", "s2"; "c2", "s3" ] do
                types ws chat 10.0 $"{other} approve" |> ignore
                Assert.Equal<string * string * string list>((name, chat, (if chat = held then [] else [ "approve" ])), (name, chat, given ws other)))

[<Fact>]
let ``a gate shown before anybody said a word to the questions is warned about, and they are not kept as answered`` () =
    let kept () = (Pace.read () |> List.find (fun l -> l.Question = "review round 1" && l.Hurried <> "")).Asked
    let noWord = "WARN no message came in this chat since the questions"
    for name, said, asked, expected in
        [ "at once", [], "answered", Pace.notAsked
          "only a note of the host", [ "c1", "<task-notification>done</task-notification>" ], "answered", Pace.notAsked
          "a word in another chat", [ "c3", "there is a copy" ], "answered", Pace.notAsked
          "skipped is no answer in any case", [], "skipped", "skipped"
          "a word", [ "c1", "there is a copy" ], "answered", "answered" ] do
        atReview (fun ws ->
            inChat ws allOk |> ignore
            for chat, text in said do types ws chat 6.0 text |> ignore
            let _, err = warned (fun () -> nextIn ws "c1" 8.0)
            let heard = (name = "a word")
            Assert.Equal((name, not heard), (name, err.Contains noWord))
            // once, and what comes later was no word to the questions
            Assert.DoesNotContain(noWord, snd (warned (fun () -> nextIn ws "c1" 9.0)))
            types ws "c1" 30.0 "approve" |> ignore
            let result, err = warned (fun () -> doneAtReview ws asked "approve")
            // it refuses nothing
            Assert.Equal<string * string list>((result, [ "approve" ]), (result, ledger ws))
            Assert.Equal((name, expected), (name, kept ()))
            Assert.Equal((name, asked <> expected), (name, err.Contains "WARN --asked answered is kept as \"not asked\"")))
    // what an older build wrote does not say it
    atReview (fun ws ->
        inChat ws allOk |> ignore
        let path = (Directory.GetFiles(Registry.userRunsDirectory (), "*.review.json", SearchOption.AllDirectories) |> Array.exactlyOne)
        let o = JsonNode.Parse(File.ReadAllText path).AsObject()
        Assert.True(o.Remove "asks_at")
        File.WriteAllText(path, o.ToJsonString())
        Assert.DoesNotContain(noWord, snd (warned (fun () -> nextIn ws "c1" 8.0)))
        types ws "c1" 30.0 "approve" |> ignore
        doneAtReview ws "answered" "approve" |> ignore
        Assert.Equal("answered", kept ()))

[<Fact>]
let ``when the gate is shown in another chat than the questions, nothing is said of whether they were asked`` () =
    let kept () = (Pace.read () |> List.find (fun l -> l.Question = "review round 1" && l.Hurried <> "")).Asked
    for asked, expected in [ "answered", "answered"; "skipped", "skipped"; "", "not known" ] do
        atReview (fun ws ->
            inChat ws allOk |> ignore
            types ws "c9" 6.0 "there is a copy" |> ignore
            let _, first = warned (fun () -> nextIn ws "c9" 8.0)
            types ws "c9" 30.0 "approve" |> ignore
            let result, second = warned (fun () -> doneAtReview ws asked "approve")
            Assert.Equal<string * string list>((result, [ "approve" ]), (result, ledger ws))
            Assert.DoesNotContain("WARN no message came", first)
            Assert.DoesNotContain("WARN --asked", second)
            Assert.Equal((asked, expected), (asked, kept ())))
