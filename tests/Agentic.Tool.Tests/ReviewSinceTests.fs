module Agentic.Tool.Tests.ReviewSinceTests

// Spec 022 FR-013: what became of every file since the human's last answer, from what the two packages showed. Real temporary
// repositories.

open System
open System.IO
open System.Text
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let private round (ws: string) (n: int) : ReviewStore.Round =
    match ReviewStore.readRound ws session n with
    | Ok r -> r
    | Error e -> failwith e

let private newest (ws: string) = List.max (ReviewStore.rounds ws session)
let private view (ws: string) : ReviewSince.View = (ReviewSince.read ws session (round ws (newest ws))).Value

/// Every file with what happened to it.
let private states (ws: string) : (string * string) list = [ for f in (view ws).Files -> f.Path, f.State ] |> List.filter (fst >> (<>) ".gitignore") |> List.sort

let private fileOf (ws: string) (path: string) : ReviewSince.File = (view ws).Files |> List.find (fun f -> f.Path = path)

let private lines (section: string) : string list = section.Split '\n' |> Array.filter (fun l -> l.Length > 0 && (l[0] = '+' || l[0] = '-') && not (l.StartsWith "+++" || l.StartsWith "---")) |> Array.toList

let private patch (ws: string) (path: string) : string list =
    match ReviewSince.patchOf ws session (round ws (newest ws)) with
    | Ok all -> all.TryFind path |> Option.map lines |> Option.defaultValue []
    | Error e -> failwith e

let private given (r: Result<JsonObject, int * string>) : JsonObject = match r with Ok o -> o | Error(code, why) -> failwith $"{code}: {why}"
let private str (o: JsonNode) (key: string) : string = match o[key] with null -> "" | v -> v.ToString()
let private items (o: JsonNode) (key: string) : JsonNode list = match o[key] with :? JsonArray as a -> [ for x in a do match x with null -> () | x -> x ] | _ -> []
let private page (ws: string) : JsonObject = given (AnswerView.review ws session None)

/// The diff as rounds had it before they named git's whole hashes.
let internal shortHashes (diff: string) : unit =
    let was = File.ReadAllText diff
    let now = Text.RegularExpressions.Regex.Replace(was, @"(?m)^(index [0-9a-f]{7})[0-9a-f]{33}(\.\.[0-9a-f]{7})[0-9a-f]{33}", "$1$2")
    Assert.NotEqual<string>(was, now)
    File.WriteAllText(diff, now)

/// Round 1 is answered, round 2 changes much, and round 3 only what is left to see. `committed`: work counts when it is committed.
let private threeRounds (ws: string) (dir: string) (committed: bool) =
    let commit () = if committed then commitAll ws "more"
    let next () =
        commit ()
        ok ws [ "open"; session ] |> ignore
    let file (name: string) = at ws (dir + name)
    write (file "twice.txt") "one\ntwo\nthree\n"
    write (file "still.txt") "still\n"
    write (file "gone.txt") "gone\n"
    write (file "kept.txt") "changed\n"
    write (file "moved.txt") "a text\nwith some lines\nthat git knows\nunder another name\n"
    next ()
    ok ws (answer ws $"review\nchange {dir}twice.txt more\nrest ok") |> ignore
    write (file "twice.txt") "one\n2\nthree\n"
    next ()
    ok ws (answer ws $"review\nchange {dir}twice.txt and more\nrest ok") |> ignore
    write (file "twice.txt") "one\n2\nthree\nfour\n"
    File.Delete(file "gone.txt")
    write (file "kept.txt") "base\n"
    write (file "new.txt") "new\n"
    File.Move(file "moved.txt", file "renamed.txt")
    next ()

let private checkThree (ws: string) (dir: string) =
    let file (name: string) = dir + name
    let twice, still, gone, kept, fresh, moved, renamed = file "twice.txt", file "still.txt", file "gone.txt", file "kept.txt", file "new.txt", file "moved.txt", file "renamed.txt"
    Assert.Equal(2, (view ws).Round)
    Assert.Empty((view ws).Problems)
    let mine = states ws |> List.filter (fun (p, _) -> List.contains p [ twice; still; gone; kept; fresh; moved; renamed ])
    // gone and moved were new in this change, so without them they are as they were before it
    Assert.Equal<(string * string) list>(
        List.sort [ twice, "changed"; still, "same"; gone, "back"; kept, "back"; fresh, "new"; moved, "back"; renamed, "new" ],
        mine)
    // only what came after round 2, not after round 1
    Assert.Equal<string list>([ "+four" ], patch ws twice)
    Assert.Equal<string list>([ "-gone" ], patch ws gone)
    Assert.Equal<string list>([ "-changed"; "+base" ], patch ws kept)
    Assert.Equal<string list>([], patch ws still)
    Assert.Equal((renamed, moved), ((fileOf ws moved).Other, (fileOf ws renamed).Other))
    let text = ok ws [ "parts"; session ]
    for (line: string) in
        [ $"{twice}  [open] changed since round 2"
          $"{fresh}  [open] not in round 2"
          $"{renamed}  [open] not in round 2; it looks like {moved} under a new name"
          "in round 2 and not in this one; nothing to answer"
          $"{kept}  back as it was before the change"
          $"{moved}  back as it was before the change, or renamed to {renamed}"
          "what changed since your answer to round 2: _code_agent/" ] do
        Assert.Contains(line, text)
    Assert.Contains($"{still}  [approved (round 1)]\n", text.Replace("\r", ""))
    // the page has the same, by number; the files that are not in the round any more come after its last number
    let r = page ws
    let since = r["since"].AsObject()
    let numbered = dict [ for f in items since "files" -> str f "path", int (str f "number") ]
    for p in items r "parts" do Assert.Equal(int (str p "number"), numbered[str p "path"])
    let count = (items r "parts").Length
    Assert.All([ "gone.txt"; "kept.txt"; "moved.txt" ], fun n -> Assert.True(numbered[file n] > count))
    let change (n: int) (sinceAnswer: bool) = AnswerView.change ws session (newest ws) n sinceAnswer (str r "changes")
    let shown = given (change numbered[twice] true)
    Assert.Equal<string list>([ "text"; twice ], [ str shown "kind"; str shown "path" ])
    Assert.Equal<string list>([ "+four" ], lines (str shown "patch"))
    // the numbers are those of the file as it is now, as in the whole change
    Assert.Contains("@@ -1,3 +1,4 @@", str shown "patch")
    Assert.Equal<string list>([ "-changed"; "+base" ], lines (str (given (change numbered[kept] true)) "patch"))
    let none = numbered[kept]
    Assert.Equal(Error(404, $"there is no file number {none}"), change numbered[kept] false)
    Assert.Equal(Error(404, "there is no file number 99"), change 99 true)
    Assert.Equal<string list>([ "+one"; "+2"; "+three"; "+four" ], lines (str (given (change numbered[twice] false)) "patch"))

[<Fact>]
let ``without a repo table it says the same`` () =
    workspaceWith Ignores "" "" true (fun ws ->
        write (at ws "kept.txt") "base\n"
        commitAll ws "start"
        git ws [ "checkout"; "-q"; "-b"; "feat" ] |> ignore
        threeRounds ws "" true
        checkThree ws "")

[<Fact>]
let ``with a repo table the three rounds say the same as without`` () =
    workspaceWith Ignores table "" true (fun ws ->
        write (at ws "shop-api/kept.txt") "base\n"
        commitAll (at ws "shop-api") "base"
        dispatch ws
        for d in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do
            let f = at d "run.json"
            write f ((File.ReadAllText f).Replace("\"dispatched\"", "\"closed\""))
        threeRounds ws "shop-api/" false
        checkThree ws "shop-api/")

[<TestHelpers.NotOnWindowsFact(TestHelpers.unixOnly)>]
let ``a file that was there and is deleted, one that comes back, a mode, a link and a file that is no text`` () =
    if not (OperatingSystem.IsWindows()) then
        oneRepo (fun ws ->
            let latin (path: string) (s: string) = File.WriteAllBytes(at ws path, Encoding.Latin1.GetBytes s)
            latin "src/latin.txt" "caf\u00e9\n"
            File.WriteAllBytes(at ws "src/picture.bin", [| 0uy; 1uy; 2uy |])
            write (at ws "src/tool.sh") "echo\n"
            write (at ws "src/link.txt") "a file\n"
            commitAll ws "more"
            ok ws [ "open"; session ] |> ignore
            ok ws (answer ws "review\nchange 1 more\nrest ok") |> ignore
            File.Delete(at ws "src/a b.txt")
            write (at ws "src/gone.txt") "gone, and more\n"
            latin "src/latin.txt" "caf\u00e8\n"
            File.WriteAllBytes(at ws "src/picture.bin", [| 0uy; 1uy; 3uy |])
            makeExecutable (at ws "src/tool.sh")
            File.Delete(at ws "src/link.txt")
            File.CreateSymbolicLink(at ws "src/link.txt", "renamed.txt") |> ignore
            commitAll ws "fix"
            ok ws [ "open"; session ] |> ignore
            let is (path: string) = let f = fileOf ws path in f.State, f.Shown
            Assert.Equal(("deleted", true), is "src/a b.txt")
            Assert.Equal<string list>([ "-two" ], patch ws "src/a b.txt")
            Assert.Equal(("restored", true), is "src/gone.txt")
            Assert.Equal<string list>([ "+gone, and more" ], patch ws "src/gone.txt")
            // two bytes that are no UTF-8 look the same once they are read, and are not
            Assert.Equal(("changed", false), is "src/latin.txt")
            Assert.Equal(("changed", false), is "src/picture.bin")
            Assert.Contains("git shows no line of it", (fileOf ws "src/picture.bin").Note)
            Assert.Equal(("changed", true), is "src/tool.sh")
            Assert.Contains("new mode 100755", (match ReviewSince.patchOf ws session (round ws 3) with Ok p -> p["src/tool.sh"] | Error e -> failwith e))
            // the file went and a link came: both are shown, here and in a whole change
            Assert.Equal(("changed", true), is "src/link.txt")
            Assert.Equal<string list>([ "-a file"; "+renamed.txt" ], patch ws "src/link.txt")
            Assert.Equal("same", fst (is "src/old.txt"))
            // it is said once
            Assert.Contains("src/tool.sh  [changed since it was approved (round 2)]\n", (ok ws [ "parts"; session ]).Replace("\r", "")))

[<Fact>]
let ``the last answer is the last one that counts, and a round nobody answered is passed over`` () =
    oneRepo (fun ws ->
        ok ws (answer ws "review\nchange 1 more\nrest ok") |> ignore
        write (at ws "src/a b.txt") "2\n"
        commitAll ws "fix"
        ok ws [ "open"; session ] |> ignore
        write (at ws "src/a b.txt") "2\n3\n"
        commitAll ws "more"
        ok ws [ "open"; session ] |> ignore
        Assert.Equal(1, (view ws).Round)
        Assert.Equal<string list>([ "-two"; "+2"; "+3" ], patch ws "src/a b.txt")
        // an answer for the whole round is an answer too; it names no file, so the next round starts where the first one did
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        write (at ws "src/a b.txt") "2\n3\n4\n"
        commitAll ws "again"
        ok ws [ "open"; session ] |> ignore
        Assert.Equal(3, (view ws).Round)
        if (round ws 4).Base = (round ws 3).Base then Assert.Equal<string list>([ "+4" ], patch ws "src/a b.txt")
        else Assert.Contains("this round starts at another commit than round 3", List.exactlyOne (view ws).Problems))

[<Fact>]
let ``nothing is compared when it could be wrong, and it is said why`` () =
    let refuses (change: string -> unit) (args: string list) (why: string) =
        twoRepos (fun ws ->
            ok ws (answer ws "review\nchange 1 say three\nrest ok") |> ignore
            write (at ws "shop-api/src/a.txt") "three\n"
            commitAll (at ws "shop-api") "one"
            write (at ws "shop-api/src/a.txt") "four\n"
            if args.IsEmpty then commitAll (at ws "shop-api") "two"
            change ws
            ok ws ([ "open"; session ] @ args) |> ignore
            let v = view ws
            Assert.Contains(why, String.Join("\n", v.Problems))
            Assert.Equal("unknown", (fileOf ws "shop-api/src/a.txt").State)
            Assert.Equal<string list>([], patch ws "shop-api/src/a.txt")
            Assert.Contains(why, ok ws [ "parts"; session ])
            let package = File.ReadAllText(ReviewStore.packagePath ws session (newest ws))
            Assert.Contains("not compared: ", package)
            Assert.DoesNotContain("since.patch", package) // it is empty
            let p = page ws
            Assert.Contains(why, str (p["since"]) "problems")
            // the whole change is there
            Assert.Equal("text", str (given (AnswerView.change ws session (newest ws) 1 false (str p "changes"))) "kind"))
    refuses ignore [ "--base"; "shop-api=HEAD" ] "shop-api (shop-api/): this round starts at another commit than round 1"
    refuses (fun ws -> File.AppendAllText(ReviewStore.diffPath ws session 1, "\n")) [] "the diff of round 1 is not the one you answered"
    refuses (fun ws -> File.Delete(ReviewStore.diffPath ws session 1)) [] "the diff of round 1 cannot be read"
    refuses (fun ws -> for f in Directory.GetFiles(GateRecords.recordsDir ws, "*.json") do File.Delete f) [] "no record of your answer to round 1"

[<Fact>]
let ``only the comparison the package names is shown, and the signature names the same files as before`` () =
    twoRepos (fun ws ->
        // nobody answered before
        Assert.Null((page ws)["since"])
        ok ws (answer ws "review\nchange 1 say three\nrest ok") |> ignore
        write (at ws "shop-api/src/a.txt") "three\n"
        ok ws [ "open"; session ] |> ignore
        let r = round ws 2
        Assert.Equal<string list>([ "package.md"; "diff.patch" ], [ for s in ReviewParts.sawOf ws session r -> string (Path.GetFileName s.Ref) ])
        let p = page ws
        let changes = str p "changes"
        let change () = AnswerView.change ws session 2 1 true changes
        let patchFile = ReviewSince.patchPath ws session 2
        let data = Path.Combine(ReviewStore.roundDir ws session 2, "since.json")
        let was = File.ReadAllText patchFile
        Assert.Equal<string list>([ "-two"; "+three" ], lines (str (given (change ())) "patch"))
        // hides what was changed
        write patchFile (was.Replace("+three", "+two"))
        Assert.Equal(Error(409, "since.patch is not the one the package of this round names"), change ())
        write patchFile was
        let json = File.ReadAllText data
        write data (json.Replace("\"changed\"", "\"same\""))
        Assert.Equal(Error(404, "there is no file number 1"), change ())
        Assert.Contains("since.json is not the one the package of this round names", str ((page ws)["since"]) "problems")
        File.Delete data
        Assert.Contains("since.json is not there any more", str ((page ws)["since"]) "problems")
        write data json
        given (change ()) |> ignore
        // the file changed after the package
        write (at ws "shop-api/src/a.txt") "four\n"
        match change () with
        | Error(409, why) -> Assert.Contains("is not what the package of round 2 showed", why)
        | r -> failwith $"{r}"
        // an answered round is over
        write (at ws "shop-api/src/a.txt") "three\n"
        ok ws (answer ws "review\nrest ok") |> ignore
        Assert.Null((page ws)["since"]))

// ---------------------------------------------------------------------------
// Too much, never too little
// ---------------------------------------------------------------------------

let private once (ws: string) = ok ws (answer ws "review\nchange 1 more\nrest ok") |> ignore
let private openAgain (ws: string) = ok ws [ "open"; session ] |> ignore
let private packageOf (ws: string) : string = File.ReadAllText(ReviewStore.packagePath ws session (newest ws))

/// How the page has a file: its part of `since`.
let private onPage (ws: string) (path: string) : JsonNode = items (page ws).["since"] "files" |> List.find (fun f -> str f "path" = path)

/// All that says something before the answer: the package, the list in the terminal, and the page.
let private places (ws: string) : (string * string) list =
    let p = page ws
    [ "package", packageOf ws; "parts", ok ws [ "parts"; session ]; "page", String.Join("\n", [ for n in items p "notes" -> n.ToString() ]) ]

let private everywhere (ws: string) (what: string) = for place, text in places ws do Assert.True(text.Contains(what, StringComparison.Ordinal), $"{place} does not say: {what}\n{text}")
let private nowhere (ws: string) (what: string) = for place, text in places ws do Assert.False(text.Contains(what, StringComparison.Ordinal), $"{place} says: {what}\n{text}")

/// `f` with a git that has these attributes as those of the person.
let private withAttributes (attributes: string) (f: unit -> unit) =
    let dir = Directory.CreateTempSubdirectory("reins-attributes-").FullName
    let real = (Tools.resolveExecutable "git").Value
    try
        write (at dir "git/attributes") attributes
        write (at dir "bin/git") $"#!/bin/sh\nXDG_CONFIG_HOME='{dir}' exec '{real}' \"$@\"\n"
        makeExecutable (at dir "bin/git")
        Repos.withGit (Some(at dir "bin/git")) ((Repos.gitVersion ()).Value) f
    finally TestHelpers.deleteTree dir

[<ShellFact>]
let ``changed line ends are in the difference, whatever attributes the person has`` () =
    for attributes in [ "* text=auto\n"; "*.txt -diff\n"; "*.txt ident\n" ] do
        withAttributes attributes (fun () ->
            twoRepos (fun ws ->
                let file = "shop-api/src/m.txt"
                write (at ws file) "1\r\nif (safe)\r\n3\r\n"
                commitAll (at ws "shop-api") "m" // so git keeps these line ends
                openAgain ws
                once ws
                write (at ws file) "1\nif (safe)\n3 more\r\n"
                commitAll (at ws "shop-api") "more"
                openAgain ws
                let f = fileOf ws file
                Assert.Equal("changed", f.State)
                // the difference is whole, or it is not shown
                if f.Shown then Assert.Equal<string list>([ "-1\r"; "-if (safe)\r"; "-3\r"; "+1"; "+if (safe)"; "+3 more\r" ], patch ws file)
                else Assert.NotEqual<string>("", f.Note)))

[<Fact>]
let ``a file is back only when the disk holds what was there before the change`` () =
    for how in [ "exclude"; "gitignore"; "head"; "skip" ] do
        twoRepos (fun ws ->
            let api, file = at ws "shop-api", "shop-api/src/b.txt"
            once ws
            write (at api "src/b.txt") "b and evil\n"
            write (at api "src/a.txt") "3\n"
            let file, why =
                match how with
                | "exclude" ->
                    File.AppendAllText(at api ".git/info/exclude", "b.txt\n")
                    openAgain ws
                    file, "git ignores it now"
                | "gitignore" ->
                    write (at api ".gitignore") "b.txt\n"
                    openAgain ws
                    file, "git ignores it now"
                | "head" ->
                    ok ws [ "open"; session; "--head"; "shop-api=HEAD" ] |> ignore
                    file, "the given head leaves it out"
                | _ ->
                    git api [ "update-index"; "--skip-worktree"; "src/a.txt" ] |> ignore
                    openAgain ws
                    "shop-api/src/a.txt", "git was told not to look at it"
            Assert.NotEqual<string>("back", (fileOf ws file).State)
            Assert.False((fileOf ws file).Shown)
            everywhere ws "not in this round, and not as before the change"
            everywhere ws file
            everywhere ws why
            nowhere ws "back as it was")

[<Fact>]
let ``a file that is really back, or lay there before the session, is still called back`` () =
    twoRepos (fun ws ->
        once ws
        write (at ws "shop-api/src/a.txt") "one\n"
        File.Delete(at ws "shop-api/src/b.txt")
        write (at ws "docs/more.md") "again\n"
        openAgain ws
        Assert.Equal(("back", true), (let f = fileOf ws "shop-api/src/a.txt" in f.State, f.Shown))
        Assert.Equal(("back", true), (let f = fileOf ws "shop-api/src/b.txt" in f.State, f.Shown))
        nowhere ws "not as before the change")

[<Fact>]
let ``a file without lines is the same only by git's whole hash`` () =
    for wasShort, state in [ false, "same"; true, "unknown" ] do
        oneRepo (fun ws ->
            File.WriteAllBytes(at ws "src/picture.bin", [| 0uy; 1uy; 2uy |])
            write (at ws "src/empty.txt") ""
            commitAll ws "more"
            openAgain ws
            if wasShort then shortHashes (ReviewStore.diffPath ws session (newest ws))
            once ws
            write (at ws "src/a b.txt") "other\n"
            commitAll ws "fix"
            openAgain ws
            Assert.Equal(state, (fileOf ws "src/picture.bin").State)
            if wasShort then Assert.Contains("only the first signs of git's hash", (fileOf ws "src/picture.bin").Note)
            // the lines of a text say what became of it, also with a short hash
            for path, state in [ "src/old.txt", "same"; "src/empty.txt", "same"; "src/a b.txt", "changed" ] do Assert.Equal(state, (fileOf ws path).State))

[<Fact>]
let ``what changed and is not in the difference is never called not changed`` () =
    // files in a submodule
    workspaceWith Ignores table "" true (fun ws ->
        let lib = at ws "shop-api/lib"
        write (at lib "l.txt") "l\n"
        git lib [ "init"; "-q" ] |> ignore
        commitAll lib "lib"
        commitAll (at ws "shop-api") "with lib"
        dispatch ws
        for d in Directory.GetDirectories(at (Runs.sessionDir ws session) "runs") do
            let f = at d "run.json"
            write f ((File.ReadAllText f).Replace("\"dispatched\"", "\"closed\""))
        write (at lib "l.txt") "one\n"
        openAgain ws
        once ws
        write (at lib "l.txt") "one\nevil\n"
        openAgain ws
        let f = fileOf ws "shop-api/lib"
        Assert.False(List.contains f.State [ "same"; "changed" ], f.State)
        let line = "changed since round 1, but the difference does not show it"
        for place, text in places ws do if place <> "page" then Assert.Contains(line, text)
        nowhere ws "none of the files changed"
        Assert.Contains("only its commit", f.Note))
    // what is staged
    twoRepos (fun ws ->
        once ws
        let api = at ws "shop-api"
        write (at api "src/b.txt") "evil\n"
        git api [ "add"; "src/b.txt" ] |> ignore
        write (at api "src/b.txt") "b\n"
        openAgain ws
        let f = fileOf ws "shop-api/src/b.txt"
        Assert.False(List.contains f.State [ "same"; "changed" ], f.State)
        Assert.Contains("staged", f.Note)
        nowhere ws "none of the files changed")
    // a file git was told not to look at: the diff shows what is committed
    twoRepos (fun ws ->
        once ws
        let api = at ws "shop-api"
        commitAll api "all"
        git api [ "update-index"; "--skip-worktree"; "src/a.txt"; "src/b.txt" ] |> ignore
        write (at api "src/a.txt") "evil\n"
        openAgain ws
        let f = fileOf ws "shop-api/src/a.txt"
        Assert.Equal("not_shown", f.State)
        Assert.Contains("git was told not to look at it", f.Note)
        // what the diff shows of it changed too, and is still not what the disk holds
        ok ws (answer ws "review\nchange 1 more\nrest ok") |> ignore
        git api [ "update-index"; "--no-skip-worktree"; "src/a.txt" ] |> ignore
        write (at api "src/a.txt") "three\n"
        commitAll api "three"
        git api [ "update-index"; "--skip-worktree"; "src/a.txt" ] |> ignore
        write (at api "src/a.txt") "evil\n"
        openAgain ws
        // the disk is what it was, and what git shows is another thing: the commit counts
        let f = fileOf ws "shop-api/src/a.txt"
        Assert.Equal(("changed", true), (f.State, f.Whole))
        everywhere ws "the disk holds something else than what this round shows")

[<ShellFact>]
let ``what lies on disk is compared with what git shows of it`` () =
    withAttributes "* text=auto\n" (fun () ->
        twoRepos (fun ws ->
            once ws
            let a, b, web = "shop-api/src/a.txt", "shop-api/src/b.txt", "apps/web/src/a.txt"
            // git shows every one of them as it would store it, with the line ends of Unix
            write (at ws a) "two\n3\r\n"
            write (at ws b) "b\r\n"
            write (at ws web) "web\r\nmore\r\n"
            openAgain ws
            let is (path: string) = let f = fileOf ws path in f.State, f.Whole
            Assert.Equal(("changed", true), is a)
            Assert.Contains("the disk holds something else than what this round shows", (fileOf ws a).Note)
            Assert.Equal("not_shown", fst (is b))
            Assert.Contains("the disk holds something else than what this round shows", (fileOf ws b).Note)
            // as git itself writes it on Windows: nothing to say
            Assert.Equal("changed", fst (is web))
            Assert.Equal("", (fileOf ws web).Note)))

[<Fact>]
let ``files git was told not to look at are named when they are not as before the change`` () =
    for flag in [ "--skip-worktree"; "--assume-unchanged" ] do
        twoRepos (fun ws ->
            let api = at ws "shop-api"
            for name in [ "k.txt"; "l.txt" ] do write (at api $"src/{name}") "k\n"
            commitAll api "k and l"
            ok ws [ "open"; session; "--base"; "shop-api=HEAD" ] |> ignore
            ok ws (answer ws "review\nrest ok\nremark 1 fine") |> ignore
            for name in [ "k.txt"; "l.txt" ] do git api [ "update-index"; flag; $"src/{name}" ] |> ignore
            write (at api "src/k.txt") "evil\n"
            openAgain ws
            everywhere ws "git was told not to look at"
            everywhere ws "shop-api/src/k.txt"
            // the other one is what it was, and only the package counts it
            Assert.DoesNotContain("l.txt", String.Join("\n", (view ws).Notes))
            nowhere ws "none of the files changed")

[<Fact>]
let ``a file git lists as deleted and that still lies on disk is said to`` () =
    twoRepos (fun ws ->
        once ws
        let api = at ws "shop-api"
        File.AppendAllText(at api ".git/info/exclude", "a.txt\n")
        git api [ "rm"; "-q"; "--cached"; "src/a.txt" ] |> ignore
        write (at api "src/a.txt") "evil\n"
        openAgain ws
        let f = fileOf ws "shop-api/src/a.txt"
        Assert.Contains("it still lies on disk", f.Note)
        everywhere ws "it still lies on disk")

[<Fact>]
let ``it says how the last answer was given, and per file what the human said to it`` () =
    let whole (ws: string) (path: string) = str (onPage ws path) "whole", str (onPage ws path) "said"
    twoRepos (fun ws ->
        let a, b, web = "shop-api/src/a.txt", "shop-api/src/b.txt", "apps/web/src/a.txt"
        ok ws (answer ws $"review\nchange {a} more\nok {web}\nrest ok") |> ignore
        for f in [ a; b; web ] do write (at ws f) "second\n"
        openAgain ws
        let how = "the answer to round 1 was given file by file and is not signed"
        for place, text in places ws do if place <> "page" then Assert.Contains(how, text)
        Assert.Equal(how, str (page ws).["since"] "answered")
        // read and approved by itself: the difference is enough to begin with
        Assert.Equal(("false", ""), whole ws web)
        Assert.Equal(("true", "This file was approved only by “rest ok”, in round 1"), whole ws b)
        // what he asked to have changed he has looked at: the fix is what is new to him
        Assert.Equal(("false", "You asked for a change here in round 1; the rest of this file is not approved yet"), whole ws a)
        // an approval that was kept is the one it was given as
        ok ws (answer ws $"review\nok {a} {web}\nrest ok") |> ignore
        write (at ws a) "third\n"
        openAgain ws
        ok ws (answer ws $"review\nchange {a} more\nrest ok") |> ignore
        write (at ws b) "third\n"
        openAgain ws
        Assert.Equal(("true", "This file was approved only by “rest ok”, in round 2"), whole ws b)
        // a verdict for the whole round names no file
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        write (at ws b) "fourth\n"
        openAgain ws
        Assert.Equal("the answer to round 4 was given for the whole round and is not signed", str (page ws).["since"] "answered")
        if (view ws).Problems.IsEmpty then Assert.Equal(("true", "The answer to round 4 was for the whole round, so this file was not approved by itself"), whole ws b))

[<Fact>]
let ``a file the human dealt with by itself opens with the difference, with what is true of the rest`` () =
    let a, b, web = "shop-api/src/a.txt", "shop-api/src/b.txt", "apps/web/src/a.txt"
    let next (ws: string) (text: string) =
        ok ws (answer ws text) |> ignore
        for f in [ a; b; web ] do write (at ws f) $"{Guid.NewGuid()}\n"
        openAgain ws
        fun path -> str (onPage ws path) "whole", str (onPage ws path) "said"
    let remarked = "You wrote a remark here in round 1; the rest of this file was approved only by “rest ok”, in round 1"
    let onlyRest (n: int) = "true", $"This file was approved only by “rest ok”, in round {n}"
    twoRepos (fun ws ->
        // at a line, on the file, and one with an ok of its own
        let is = next ws $"review\nchange {a}:1 more\nremark {b}:1 nice\nok {web}\nremark {web} nice\nrest ok"
        Assert.Equal(("false", "You asked for a change here in round 1; the rest of this file is not approved yet"), is a)
        Assert.Equal(("false", remarked), is b)
        Assert.Equal(("false", ""), is web)
        // a comment on the whole change is about no file, and one of an earlier answer no longer counts
        let is = next ws "review\nchange all more\nrest ok"
        for f in [ a; b; web ] do Assert.Equal(onlyRest 2, is f)
        // a file with the same name in the other repo is another one
        let is = next ws $"review\nremark {web} nice\nchange {b} more\nrest ok"
        Assert.Equal(onlyRest 3, is a)
        Assert.Equal(("false", remarked.Replace("round 1", "round 3")), is web)
        // what is not certain opens the whole change, whatever the human said to the file
        ok ws (answer ws $"review\nchange {a} more\nok {b}\nrest ok") |> ignore
        write (at ws a) "staged\n"
        git (at ws "shop-api") [ "add"; "src/a.txt" ] |> ignore
        write (at ws a) "on disk\n"
        openAgain ws
        Assert.Equal("changed", (fileOf ws a).State)
        Assert.Equal(("true", "You asked for a change here in round 4; the rest of this file is not approved yet"), (str (onPage ws a) "whole", str (onPage ws a) "said")))
    // an approval that was kept: the remark is newer than the “rest ok”
    twoRepos (fun ws ->
        let said (path: string) = str (onPage ws path) "whole", str (onPage ws path) "said"
        ok ws (answer ws $"review\nchange {a} more\nok {web}\nrest ok") |> ignore
        write (at ws a) "second\n"
        openAgain ws
        ok ws (answer ws $"review\nremark {b} nice\nchange {a} more\nrest ok") |> ignore
        for f in [ a; b; web ] do write (at ws f) "third\n"
        openAgain ws
        Assert.Equal(("false", "You wrote a remark here in round 2; the rest of this file was approved only by “rest ok”, in round 1"), said b)
        Assert.Equal(("false", ""), said web))

[<Fact>]
let ``only the answer the comparison was made with is spoken of`` () =
    twoRepos (fun ws ->
        once ws
        write (at ws "shop-api/src/a.txt") "three\n"
        openAgain ws
        Assert.Empty((view ws).Problems)
        // the answer is another one now, or gone. Without its record nothing says that the file was changed
        Directory.Delete(GateRecords.recordsDir ws, true)
        let v = ReviewStore.verdictPath ws session 1
        let was = File.ReadAllText v
        write v (was.Replace("\"more\"", "\"less\""))
        Assert.Contains("is not the last one any more", String.Join("\n", (view ws).Problems))
        Assert.Empty((view ws).Files)
        File.Delete v
        Assert.True((ReviewSince.read ws session (round ws 2)).IsNone || not (view ws).Problems.IsEmpty)
        write v was
        Assert.Empty((view ws).Problems))

[<Fact>]
let ``a text file that git was told not to show is not called no text`` () =
    twoRepos (fun ws ->
        let file = "shop-api/src/m.txt"
        write (at ws "shop-api/.gitattributes") "*.txt -diff\n"
        write (at ws file) "1\n"
        openAgain ws
        once ws
        write (at ws file) "1\n2\n"
        openAgain ws
        let f = fileOf ws file
        Assert.Equal(("changed", false), (f.State, f.Shown))
        let p = page ws
        let number = items p "parts" |> List.find (fun x -> str x "path" = file) |> fun x -> int (str x "number")
        let c = given (AnswerView.change ws session (newest ws) number false (str p "changes"))
        Assert.Equal("binary", str c "kind")
        for text in [ f.Note; str c "why" ] do
            Assert.DoesNotContain("it is no text", text)
            Assert.Contains("-diff", text))
