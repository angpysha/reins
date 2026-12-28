module Agentic.Tool.Tests.StoredRoundTests

// Spec 022 step 4: rounds, answers and signatures that an older build stored stay what they were. The files under
// `fixtures/review-before-marks` were written by the build before the marks (commit 596730b), by `make` below:
//   REINS_STORED_ROUNDS=<folder> dotnet test --filter "DisplayName~stored rounds are made"
// The key in them was made for this and is in no other place. The commits have fixed dates, so they have the same names again.

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.HubDataTests
open Agentic.Tool.Tests.KeysTests

let private now = DateTime(2026, 12, 26, 9, 0, 0, DateTimeKind.Utc)

/// git without the settings of the person, at a fixed time.
let private fixedGit (dir: string) (args: string list) : string =
    let psi = ProcessStartInfo("git", WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true)
    for k, v in
        [ "GIT_CONFIG_GLOBAL", "/dev/null"; "GIT_CONFIG_NOSYSTEM", "1"; "GIT_AUTHOR_NAME", "test"; "GIT_AUTHOR_EMAIL", "test@example.com"; "GIT_AUTHOR_DATE", "2026-12-01T10:00:00Z"
          "GIT_COMMITTER_NAME", "test"; "GIT_COMMITTER_EMAIL", "test@example.com"; "GIT_COMMITTER_DATE", "2026-12-01T10:00:00Z" ] do
        psi.Environment[k] <- v
    for a in args do psi.ArgumentList.Add a
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    if p.ExitCode <> 0 then failwithf "git %s failed: %s" (String.Join(' ', args)) err.Result
    out.Trim()

let private commit (ws: string) (message: string) =
    fixedGit ws [ "add"; "src"; "db" ] |> ignore
    fixedGit ws [ "commit"; "-q"; "-m"; message ] |> ignore

/// Two of its three changed files would have a mark today: the name of one, and what the other does.
let private workspace (root: string) : string * string =
    let ws = Path.Combine(root, "shop")
    write (Path.Combine(ws, "src", "a.txt")) "one\n"
    write (Path.Combine(ws, "db", "old.sql")) "select 1;\n"
    fixedGit ws [ "init"; "-q"; "--object-format=sha1"; "-b"; "main" ] |> ignore
    commit ws "first"
    let start = fixedGit ws [ "rev-parse"; "HEAD" ]
    setManifest ws """{"project":{"name":"Shop"}}"""
    paused ws "s1"
    write (Path.Combine(ws, ".specify", "workflows", "runs", "r1", "workflow.yml"))
        "schema_version: \"1.0\"\nworkflow:\n  id: pipeline-micro\nsteps:\n  - id: impl\n    type: agent\n    agent_role: implement\n    depends_on: []\n  - id: review-impl\n    type: gate\n    message: \"Final review.\"\n    options: [approve, reject]\n    verdict_input: v\n    verdict_file: review\n    on_reject: abort\n"
    writeLock ws (lock ws "s1" [ "review-impl", "2026-11-01T09:30:00Z" ])
    write (Path.Combine(ws, "src", "a.txt")) "two\n"
    write (Path.Combine(ws, "src", "auth", "login.cs")) "class Login { }\n"
    write (Path.Combine(ws, "db", "down.sql")) "DROP TABLE orders;\n"
    commit ws "second"
    ws, start

let private fixIt (ws: string) =
    write (Path.Combine(ws, "src", "a.txt")) "three\n"
    commit ws "third"

let private cli (desk: Desk) (ws: string) (args: string list) : int * string * string =
    let out, err = new StringWriter(), new StringWriter()
    let code = ReviewCli.runSigned (Some desk.At) None None out err now ws args
    code, out.ToString(), err.ToString()

let private answer (root: string) (round: int) (text: string) : string list =
    File.WriteAllText(Path.Combine(root, "answer.txt"), text)
    [ "answer"; "s1"; "--round"; string round; "--file"; Path.Combine(root, "answer.txt") ]

let private copyTree (from: string) (into: string) =
    for f in Directory.GetFiles(from, "*", SearchOption.AllDirectories) do write (Path.Combine(into, Path.GetRelativePath(from, f))) (File.ReadAllText f)

let private listNow (ws: string) : ReviewParts.Part list * string =
    match ReviewStore.latestRound ws "s1" |> Result.bind (fun r -> ReviewParts.listOf ws "s1" r |> Result.map (fun ps -> ps, ReviewParts.listHash r ps)) with
    | Ok x -> x
    | Error e -> failwith e

let private showAndAnswer (desk: Desk) (ws: string) =
    Assert.Equal(Ok(), RunGuard.writeChatBinding ws "s1" "c1" now)
    ok (cli desk ws [ "parts"; "s1" ]) |> ignore
    Assert.Contains("recorded your answer", ReviewParts.promptReviewFrom (ChatRows.sent "c1" "review\nrest ok" ChatRows.typed) ws [ "s1" ] "review\nrest ok" (Some "c1") now |> String.concat "\n")

/// What the examples are: the name, and what was done before they were kept.
let private stories : (string * (string -> Desk -> string -> unit)) list =
    [ // shown and answered in the chat, not stored yet
      "chat",
      (fun _ desk ws ->
          showAndAnswer desk ws)
      // answered by file with a signature, and the round after it is open
      "by-file",
      (fun root desk ws ->
          ok (cli desk ws (answer root 1 "review\nok 1\nchange src/a.txt:1 say three\nremark all fine\nrest ok" @ [ "--sign" ])) |> ignore
          fixIt ws
          ok (cli desk ws [ "open"; "s1" ]) |> ignore)
      // one signed verdict for the whole round
      "whole", (fun _ desk ws -> ok (cli desk ws [ "verdict"; "s1"; "approved"; "--sign" ]) |> ignore) ]

let private shownFile (ws: string) = (ReviewParts.shownPath ws "s1" "r1").Value

[<Fact>]
let ``the stored rounds are made`` () =
    match Environment.GetEnvironmentVariable "REINS_STORED_ROUNDS" with
    | null | "" -> ()
    | into ->
        for name, story in stories do
            withDesk (fun root desk ->
                let ws, start = workspace root
                ok (desk.Key [ "add"; "ssh"; makeKey root "mine" "open sesame" ]) |> ignore
                ok (cli desk ws [ "open"; "s1"; "--base"; start ]) |> ignore
                story root desk ws
                let kept = Path.Combine(into, name)
                copyTree (ReviewStore.reviewDir ws "s1") (Path.Combine(kept, "review"))
                if Directory.Exists(GateRecords.recordsDir ws) then copyTree (GateRecords.recordsDir ws) (Path.Combine(kept, "records"))
                write (Path.Combine(kept, "keys.json")) ((File.ReadAllText(Keys.path ())).Replace(root + "/", ""))
                if File.Exists(shownFile ws) then write (Path.Combine(kept, "shown.json")) (File.ReadAllText(shownFile ws))
                let parts, hash = listNow ws
                write (Path.Combine(kept, "list.txt")) (String.Join("\n", hash :: [ for p in parts -> $"{p.Number} {p.Path} {p.State} {defaultArg p.ApprovedIn 0}" ]) + "\n"))

/// A workspace as it was, with what the older build stored in it, and the state of the user as it was then.
let private withStored (name: string) (f: string -> Desk -> string -> string list -> unit) =
    withDesk (fun root desk ->
        let kept = Path.Combine(checkout (), "tests", "Agentic.Tool.Tests", "fixtures", "review-before-marks", name)
        let ws, _ = workspace root
        if Directory.Exists(Path.Combine(kept, "review", "round-2")) then fixIt ws
        copyTree (Path.Combine(kept, "review")) (ReviewStore.reviewDir ws "s1")
        if Directory.Exists(Path.Combine(kept, "records")) then copyTree (Path.Combine(kept, "records")) (GateRecords.recordsDir ws)
        write (Keys.path ()) (File.ReadAllText(Path.Combine(kept, "keys.json")))
        if File.Exists(Path.Combine(kept, "shown.json")) then write (shownFile ws) (File.ReadAllText(Path.Combine(kept, "shown.json")))
        f root desk ws (List.ofArray (File.ReadAllLines(Path.Combine(kept, "list.txt")))))

let private sameList (ws: string) (stored: string list) =
    let parts, hash = listNow ws
    Assert.Equal<string list>(stored, hash :: [ for p in parts -> $"{p.Number} {p.Path} {p.State} {defaultArg p.ApprovedIn 0}" ])

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a round an older build opened has no marks, and an answer to a list that no chat had shown is given again`` () =
    withStored "chat" (fun root desk ws stored ->
        UsageLogs.withRoots { Claude = Path.Combine(root, "chats"); Copilot = Path.Combine(root, "none") } <| fun () ->
        sameList ws stored
        // spec 023 FR-013: this example was made without a chat
        Assert.Contains("no chat had shown", (let (_, _, err) = cli desk ws [ "answer"; "s1" ] in err))
        let shown = ok (cli desk ws [ "parts"; "s1" ])
        Assert.Contains("nobody looked for marks", shown)
        Assert.DoesNotContain("destructive", shown)
        showAndAnswer desk ws
        Assert.Contains("verdict approved recorded for round 1", ok (cli desk ws [ "answer"; "s1" ])))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a signed answer by file of an older build stays valid, and the round after it can be answered as before`` () =
    withStored "by-file" (fun root desk ws stored ->
        Assert.Equal(GateRecords.Valid "mine", ReviewStore.signature ws "s1" 1)
        Assert.Equal<string list>([ "approved"; "changes"; "approved" ], [ for p in (ReviewStore.readAnswer ws "s1" 1).Value.Parts -> p.State ])
        sameList ws stored
        // one of its two approvals came from `rest ok`, and it stays: that round had no marks
        // (without a signature: the private part of the key is of the computer that made this example, and is not kept)
        Assert.Contains("verdict approved recorded for round 2", ok (cli desk ws (answer root 2 "review\nrest ok")))
        Assert.True((ReviewStore.readAnswer ws "s1" 2).Value.Parts |> List.forall (fun p -> p.Marks.IsEmpty)))

[<TestHelpers.NotOnWindowsFact(KeysTests.noKeys)>]
let ``a signed verdict of an older build for a whole round stays valid`` () =
    withStored "whole" (fun _ _ ws stored ->
        Assert.Equal(GateRecords.Valid "mine", ReviewStore.signature ws "s1" 1)
        Assert.Equal("approved", (ReviewStore.readVerdict ws "s1" 1).Value.Verdict)
        sameList ws stored)
