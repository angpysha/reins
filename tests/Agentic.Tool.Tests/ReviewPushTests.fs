module Agentic.Tool.Tests.ReviewPushTests

// Spec 022 FR-037: `reins review push` sends out the commits the human approved and nothing else. Real temporary
// repositories; every remote is a bare repository next to them.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests
open Agentic.Tool.Tests.CommittedOtherwiseTests

let private contains (part: string) (text: string) = Assert.True(text.Contains(part, StringComparison.Ordinal), $"not there: {part}\n{text}")
let private bare (ws: string) (name: string) = at (Path.GetDirectoryName ws) $"remotes/{name}.git"
let private head (dir: string) = git dir [ "rev-parse"; "HEAD" ]
/// The commit of a branch on the remote, "" when there is none.
let out (ws: string) (name: string) (branch: string) : string = git (bare ws name) [ "for-each-ref"; "--format=%(objectname)"; $"refs/heads/{branch}" ]
let push = [ "push"; session ]
let private recordOf (ws: string) (round: int) = at (ReviewStore.roundDir ws session round) "push.json"

/// The first cards went out an hour ago. The step after the gate gets a card too, after a commit; in the second of the first
/// ones it would leave open where the session started (`RepoDiff.firstCard`), however fast the test runs.
let private dispatch (ws: string) =
    match Steps.nextWith false (nextOptions ws None) (DateTime.UtcNow.AddHours -1.0) with
    | Ok r -> Assert.Contains(card1, [ for c in r.Cards -> string c["key"] ])
    | Error e -> failwith e.Message

let private withRemote (ws: string) (name: string) (dir: string) =
    git dir [ "clone"; "-q"; "--bare"; dir; bare ws name ] |> ignore
    git dir [ "remote"; "add"; "origin"; bare ws name ] |> ignore
    git dir [ "switch"; "-q"; "-c"; "feat" ] |> ignore

/// The repos shop-api and web and the workspace itself, each with a remote and on a branch `feat`; the first card went out.
let private withRemotes (repos: string) (f: string -> string -> string -> unit) =
    workspaceWith Ignores repos gateStep true (fun ws ->
        let api, web = at ws "shop-api", at ws "apps/web"
        for name, dir in [ "ws", ws; "api", api; "web", web ] do withRemote ws name dir
        dispatch ws
        closeRuns ws
        // `step next` wrote it
        commitAll ws "ignored files"
        f ws api web)

/// The human approves the round that is opened now, and the closeout step is at work.
let private approveBy (answer: string -> string list) (ws: string) =
    if (ReviewStore.latestVerdict ws session |> Option.forall (fun (_, v) -> v.IsSome)) then ok ws [ "open"; session ] |> ignore
    ok ws (answer ws) |> ignore
    passedTo "closeout" ws
    match nextOf ws None false with
    | Ok keys -> Assert.Equal<string list>([ "closeout" ], keys)
    | Error why -> failwith why

let private approve = approveBy (fun _ -> [ "verdict"; session; "approved" ])

/// The manifest is a protected area, so it wants an ok of its own.
let private approveWithManifest =
    approveBy (fun ws ->
        let answer = at (Path.GetDirectoryName ws) "answer.txt"
        write answer "review\nok pipeline.manifest.json\nrest ok"
        [ "answer"; session; "--round"; string (List.last (ReviewStore.rounds ws session)); "--file"; answer ])

let private finishClosing (ws: string) : Result<Steps.DoneResult, string> =
    write (Runs.handoffPath (Runs.sessionDir ws session) "closeout") """{"task_id":"closeout","result":"done","summary":"did it","artifacts":[],"modules_loaded":[],"outputs":{}}"""
    match Steps.completeWith fakeGitleaks (Some "gitleaks") { Project = ws; Session = session; Key = "closeout"; Verdict = None } DateTime.UtcNow with
    | Ok r -> Ok r
    | Error e -> Error e.Message

let notDone (part: string) (ws: string) =
    match finishClosing ws with
    | Error why -> contains part why
    | Ok r -> failwith $"done: {r}"

/// `step done` does not ask for a push any more; what the engine of this test then says is another matter.
let private isDone (ws: string) =
    match finishClosing ws with
    | Ok r -> Assert.Equal<string list>([], r.Reasons)
    | Error why -> failwith why

[<ShellFact>]
let ``the commits that hold what was approved go out, and step done compares them with the remote`` () =
    withRemotes table (fun ws api web ->
        // every kind of change: content, mode, a deletion, a name with other letters, a new file nobody committed yet
        write (at api "src/a.txt") "two\n"
        makeExecutable (at api "src/a.txt")
        write (at api "src/Кошик a.txt") "n\n"
        File.Delete(at web "src/a.txt")
        write (at ws "docs/notes.md") "more\n"
        approve ws
        // what is only on disk does not go out
        let why = refused ws push
        for part in [ "shop-api (shop-api/): approved, and not in the commit: "; "src/a.txt"; "src/Кошик a.txt"; "web (apps/web/): deleted in what was approved, and still there: src/a.txt"; "nothing was pushed" ] do contains part why
        notDone "is not known to be what the human approved in round 1\nnext: run reins review push" ws
        for dir in [ ws; api; web ] do commitAll dir "as approved"
        notDone "is not known to be" ws
        // a diagram that comes after the answer is no part of what was approved, and nothing to push
        write (at (Runs.sessionDir ws session) "diagrams/1-flow.md") "drawn\n"
        let said = ok ws push
        for name, dir in [ "ws", ws; "api", api; "web", web ] do
            contains $"{head dir} on feat at 'origin'" said
            Assert.Equal(head dir, out ws name "feat")
            Assert.NotEqual<string>(head dir, out ws name "main")
        let record = File.ReadAllText(recordOf ws 1)
        for dir in [ ws; api; web ] do contains (head dir) record
        Assert.DoesNotContain(bare ws "api", record)
        contains "there already: " (ok ws push)
        // another push moves the branch
        let approved = head api
        write (at api "src/late.txt") "late\n"
        commitAll api "late"
        git api [ "push"; "-q"; "origin"; "feat" ] |> ignore
        notDone "what was compared and pushed is" ws
        contains "in no round that was approved: src/late.txt" (refused ws push)
        git (bare ws "api") [ "update-ref"; "refs/heads/feat"; approved ] |> ignore
        // merged and deleted is no fault
        git (bare ws "web") [ "update-ref"; "-d"; "refs/heads/feat" ] |> ignore
        isDone ws)

[<Fact>]
let ``a commit with a diagram does not go out`` () =
    withRemotes table (fun ws api web ->
        write (at api "src/a.txt") "two\n"
        write (at ws "docs/notes.md") "more\n"
        approve ws
        let before = head api
        for dir in [ ws; api ] do commitAll dir "as approved"
        // in the workspace itself, and in a repository of the table
        for dir, name in [ ws, "the workspace itself"; api, "shop-api (shop-api/)" ] do
            let good = head dir
            write (at dir "_code_agent/s1/diagrams/1-flow.md") "drawn\n"
            git dir [ "add"; "-f"; "_code_agent/s1/diagrams/1-flow.md" ] |> ignore
            commitAll dir "with a diagram"
            let bad = head dir
            let why = refused ws push
            contains $"{name}: diagrams are not committed: _code_agent/s1/diagrams/1-flow.md in {bad.Substring(0, 10)}" why
            // taken out again it is still in the history
            git dir [ "rm"; "-q"; "--cached"; "_code_agent/s1/diagrams/1-flow.md" ] |> ignore
            File.Delete(at dir "_code_agent/s1/diagrams/1-flow.md")
            commitAll dir "without it"
            contains $"_code_agent/s1/diagrams/1-flow.md in {bad.Substring(0, 10)}" (refused ws push)
            contains "nothing was pushed" (refused ws push)
            git dir [ "reset"; "-q"; "--soft"; good ] |> ignore
            Assert.Equal(good, head dir)
        Assert.NotEqual<string>(before, head api)
        contains "pushed: " (ok ws push))

[<Fact>]
let ``a file changed after the approval, or one no round showed, stops every repository`` () =
    withRemotes table (fun ws api web ->
        write (at api "src/a.txt") "two\n"
        write (at web "src/a.txt") "web\n"
        approve ws
        commitAll web "as approved"
        let nothingOut () = for name in [ "ws"; "api"; "web" ] do Assert.Equal("", out ws name "feat")
        write (at api "src/a.txt") "EVIL\n"
        commitAll api "evil"
        let why = refused ws push
        for part in [ "shop-api (shop-api/): with other content than what was approved: src/a.txt"; $"web (apps/web/): {head web} on feat: is as approved, and waits for the others"; "nothing was pushed" ] do contains part why
        nothingOut ()
        write (at api "src/a.txt") "two\n"
        write (at api "src/extra.txt") "extra\n"
        commitAll api "extra"
        contains "shop-api (shop-api/): in no round that was approved: src/extra.txt" (refused ws push)
        nothingOut ()
        Assert.False(File.Exists(recordOf ws 1))
        // one more commit leaves it in the history
        File.Delete(at api "src/extra.txt")
        commitAll api "take it out"
        contains "in the history only" (refused ws push)
        git api [ "reset"; "-q"; "--soft"; "HEAD~2" ] |> ignore
        git api [ "commit"; "-q"; "-m"; "as approved" ] |> ignore
        // the disk does not count
        write (at api "src/extra.txt") "extra\n"
        ok ws push |> ignore
        Assert.Equal(head api, out ws "api" "feat"))

[<Fact>]
let ``a file that came and went is refused, and one commit made from what was approved leaves it behind`` () =
    withRemotes table (fun ws api _ ->
        let start = head api
        write (at api "src/evil.txt") "EVIL\n"
        write (at api "src/a.txt") "first try\n"
        commitAll api "a bad commit"
        let bad = head api
        File.Delete(at api "src/evil.txt")
        write (at api "src/a.txt") "two\n"
        commitAll api "its revert"
        approve ws
        let why = refused ws push
        contains $"in the history only, taken back since, and in no round that was approved, so a push would bring what nobody saw: src/evil.txt in {bad.Substring(0, 10)}. Make one commit" why
        contains $"git -C shop-api reset --soft {start.Substring(0, 10)}, git -C shop-api commit" why
        Assert.Equal("", out ws "api" "feat")
        git api [ "reset"; "-q"; "--soft"; start ] |> ignore
        git api [ "commit"; "-q"; "-m"; "one" ] |> ignore
        Assert.DoesNotContain("NOTE", ok ws push)
        Assert.Equal(head api, out ws "api" "feat")
        // what is out stays, and the way back starts there
        let tip = head api
        write (at api "src/evil.txt") "EVIL\n"
        commitAll api "again"
        File.Delete(at api "src/evil.txt")
        commitAll api "its revert"
        contains $"reset --soft {tip.Substring(0, 10)}, " (refused ws push))

[<Fact>]
let ``earlier versions of an approved file go out by name`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/a.txt") "first try\n"
        commitAll api "first try"
        let first = head api
        write (at api "src/a.txt") "two\n"
        commitAll api "better"
        approve ws
        let named = $"in the history that goes out, versions of approved files other than the approved one: src/a.txt in {first.Substring(0, 10)}"
        // a remote that has nothing yet gets all there is
        git (bare ws "api") [ "update-ref"; "-d"; "refs/heads/main" ] |> ignore
        let said = ok ws push
        contains ("NOTE shop-api (shop-api/): " + named) said
        contains "NOTE shop-api (shop-api/): 1 commit(s) from before the round go out too, which the remote does not have" said
        contains named (File.ReadAllText(recordOf ws 1))
        // it is out now, so there is nothing left to name
        Assert.DoesNotContain("NOTE", ok ws push))

[<Fact>]
let ``files that closing writes go out by name, and nothing else does`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/a.txt") "two\n"
        approve ws
        commitAll api "as approved"
        write (at (Runs.sessionDir ws session) "artifacts/sdlc/closeout/summary.md") "final\n"
        write (at ws "docs/sdlc/closeout/summary.md") "final\n"
        write (at ws "specs/001/dossier.md") "dossier\n"
        commitAll ws "finals"
        let said = ok ws push
        contains "not approved, goes out all the same (the copy of a final of this session): docs/sdlc/closeout/summary.md" said
        contains "(the dossier): specs/001/dossier.md" said
        // the copy must be the copy, and a listed repo has no such files
        write (at ws "docs/sdlc/closeout/summary.md") "something else\n"
        write (at ws "docs/sdlc/closeout/other.md") "other\n"
        commitAll ws "more"
        write (at api "docs/sdlc/closeout/summary.md") "final\n"
        write (at api "specs/001/dossier.md") "dossier\n"
        commitAll api "more"
        let why = refused ws push
        contains "the workspace itself: in no round that was approved: docs/sdlc/closeout/other.md, docs/sdlc/closeout/summary.md" why
        contains "shop-api (shop-api/): in no round that was approved: docs/sdlc/closeout/summary.md, specs/001/dossier.md" why)

[<Fact>]
let ``the main branch, a branch that went on elsewhere, no branch and no remote are refused`` () =
    withRemotes table (fun ws api web ->
        write (at api "src/a.txt") "two\n"
        write (at web "src/a.txt") "web\n"
        approve ws
        commitAll api "as approved"
        commitAll web "as approved"
        let commit = head api
        git api [ "branch"; "-q"; "-f"; "main"; commit ] |> ignore
        git api [ "switch"; "-q"; "main" ] |> ignore
        contains "the work is on 'main', which is never pushed from here; give it a branch of its own: git switch -c" (refused ws push)
        git api [ "switch"; "-q"; "--detach" ] |> ignore
        contains "no branch is checked out there" (refused ws push)
        git api [ "switch"; "-q"; "feat" ] |> ignore
        // somebody else pushed to the branch, once with a commit this repository does not have
        let other = at (Path.GetDirectoryName ws) "other"
        git ws [ "clone"; "-q"; bare ws "api"; other ] |> ignore
        git other [ "switch"; "-q"; "-c"; "feat" ] |> ignore
        write (at other "src/theirs.txt") "theirs\n"
        commitAll other "theirs"
        git other [ "push"; "-q"; "origin"; "feat" ] |> ignore
        let theirs = head other
        for fetch in [ false; true ] do
            if fetch then git api [ "fetch"; "-q" ] |> ignore
            contains $"the branch 'feat' on 'origin' is at {theirs.Substring(0, 10)}, which this commit does not follow, and nothing is pushed with force" (refused ws push)
            Assert.Equal(theirs, out ws "api" "feat")
        git (bare ws "api") [ "update-ref"; "-d"; "refs/heads/feat" ] |> ignore
        git web [ "remote"; "remove"; "origin" ] |> ignore
        contains "web (apps/web/): it has no remote to push to" (refused ws push)
        git web [ "remote"; "add"; "origin"; at (Path.GetDirectoryName ws) "remotes/none.git" ] |> ignore
        contains "web (apps/web/): the remote 'origin' could not be asked: " (refused ws push)
        for name in [ "api"; "web" ] do Assert.Equal("", out ws name "feat"))

[<ShellFact>]
let ``when a remote refuses after the trial run, it is said what is out, and the same command goes on`` () =
    withRemotes table (fun ws api web ->
        write (at api "src/a.txt") "two\n"
        write (at web "src/a.txt") "web\n"
        approve ws
        commitAll api "as approved"
        commitAll web "as approved"
        let hook = at (bare ws "web") "hooks/pre-receive"
        write hook "#!/bin/sh\necho 'policy: ask the admin' >&2\nexit 1\n"
        makeExecutable hook
        let why = refused ws push
        for part in [ $"review push: pushed: shop-api (shop-api/): {head api}"; $"NOT pushed: web (apps/web/): {head web}"; "policy: ask the admin"; "what is out stays out" ] do contains part why
        Assert.Equal(head api, out ws "api" "feat")
        Assert.Equal("", out ws "web" "feat")
        notDone "was not pushed" ws
        File.Delete hook
        let said = ok ws push
        contains "there already: shop-api" said
        contains "pushed: web" said
        isDone ws)

[<Fact>]
let ``with pr type manual the commits are compared, printed and not pushed`` () =
    withRemotes table (fun ws api web ->
        PathSafety.SafeFile.WriteAllText(Repos.manifestPath ws, (manifestText table).Replace("\"project\"", "\"pr\":{\"type\":\"manual\"},\"project\""))
        write (at api "src/a.txt") "two\n"
        write (at web "src/a.txt") "web\n"
        approveWithManifest ws
        contains "not in the commit" (refused ws push)
        for dir in [ ws; api; web ] do (try commitAll dir "as approved" with _ -> ())
        let said = ok ws push
        contains $"shop-api (shop-api/): {head api} on feat: as approved" said
        // a repository without a remote is no fault then
        let url = git web [ "remote"; "get-url"; "origin" ]
        git web [ "remote"; "remove"; "origin" ] |> ignore
        ok ws push |> ignore
        git web [ "remote"; "add"; "origin"; url ] |> ignore
        contains "nothing was pushed. The human pushes these commits" said
        Assert.Equal("", out ws "api" "feat")
        isDone ws)

[<Fact>]
let ``without a repo table the commits of the package count, and files it named as not committed`` () =
    withRemotes "" (fun ws _ _ ->
        write (at ws "src/a.txt") "two\n"
        commitAll ws "work"
        write (at ws "specs/001/spec.md") "spec\n"
        write (at ws "specs/001/plan.md") "plan\n"
        approve ws
        write (at ws "specs/001/plan.md") "another plan\n"
        commitAll ws "specs"
        contains "in no round that was approved: specs/001/plan.md" (refused ws push)
        notDone "is not known to be" ws
        write (at ws "specs/001/plan.md") "plan\n"
        git ws [ "add"; "-A" ] |> ignore
        git ws [ "commit"; "-q"; "--amend"; "-m"; "specs as named" ] |> ignore
        let said = ok ws push
        contains "(named in the round as not committed, and unchanged): specs/001/plan.md, specs/001/spec.md" said
        Assert.Equal(head ws, out ws "ws" "feat")
        isDone ws)

[<Fact>]
let ``nothing goes out before the approval, or when the stored files are not those of the answer`` () =
    withRemotes table (fun ws api _ ->
        contains "is not answered with approve yet" (refused ws push)
        write (at api "src/a.txt") "two\n"
        ok ws [ "open"; session ] |> ignore
        contains "is not answered with approve yet" (refused ws push)
        ok ws [ "verdict"; session; "approved" ] |> ignore
        contains "is not answered with approve yet" (refused ws push)
        passedTo "closeout" ws
        write (at api "src/a.txt") "EVIL\n"
        commitAll api "evil"
        // an agent makes the stored list fit its commit
        let list, package = at (ReviewStore.roundDir ws session 1) "approved.json", ReviewStore.packagePath ws session 1
        let blob = git api [ "rev-parse"; "HEAD:src/a.txt" ]
        let was, wasPackage = File.ReadAllText list, File.ReadAllText package
        let o = JsonNode.Parse(was).AsObject()
        let shop = o["repos"].AsArray() |> Seq.find (fun r -> r["id"].GetValue<string>() = "shop-api")
        shop["files"].["src/a.txt"] <- JsonValue.Create $"100644 {blob}"
        PathSafety.SafeFile.WriteAllText(list, o.ToJsonString())
        contains "approved.json of round 1 is not there or not the one its package names" (refused ws push)
        // and the package fit the list
        PathSafety.SafeFile.WriteAllText(package, wasPackage.Replace(Convert.ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes was)).ToLowerInvariant(), Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes list)).ToLowerInvariant()))
        contains "the package of round 1 is not the one the human answered" (refused ws push)
        // a later round that is not approved
        write (at api "src/a.txt") "three\n"
        commitAll api "three"
        PathSafety.SafeFile.WriteAllText(list, was)
        PathSafety.SafeFile.WriteAllText(package, wasPackage)
        ok ws [ "open"; session ] |> ignore
        contains "with other content than what was approved: src/a.txt" (refused ws push)
        Assert.Equal("", out ws "api" "feat"))

[<Fact>]
let ``a round that starts later, and a workspace in a folder of a larger repository`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/one.txt") "one\n"
        commitAll api "work"
        ok ws [ "open"; session ] |> ignore
        ok ws [ "verdict"; session; "changes_requested" ] |> ignore
        let first = head api
        write (at api "src/a.txt") "three\n"
        commitAll api "fix"
        ok ws [ "open"; session; "--base"; $"shop-api={first}" ] |> ignore
        Assert.DoesNotContain("one.txt", File.ReadAllText(ReviewStore.diffPath ws session 2))
        ok ws [ "verdict"; session; "approved" ] |> ignore
        passedTo "closeout" ws
        // it is as round 1 showed it
        ok ws push |> ignore
        // and not any more
        write (at api "src/one.txt") "EVIL\n"
        commitAll api "evil"
        contains "src/one.txt" (refused ws push))
    workspaceWith NoGit oneTable gateStep true (fun ws ->
        let top, api = Path.GetDirectoryName ws, at ws "shop-api"
        write (at top ".gitignore") "/state/\n/remotes/\n/answer.txt\n_code_agent/\n.specify/\ngate-decisions/\ntools.status.json\n/ws/shop-api/\n/ws/apps/web/\n"
        git top [ "init"; "-q"; "-b"; "main" ] |> ignore
        commitAll top "all"
        withRemote ws "top" top
        withRemote ws "api" api
        dispatch ws
        closeRuns ws
        write (at ws "docs/notes.md") "more\n"
        approve ws
        commitAll top "as approved"
        write (at ws "specs/001/dossier.md") "dossier\n"
        write (at top "outside.md") "outside\n"
        commitAll top "more"
        contains "the workspace itself: outside of the workspace folder, so in no round: outside.md" (refused ws push)
        File.Delete(at top "outside.md")
        commitAll top "back"
        let why = refused ws push
        contains "so a push would bring what nobody saw: :/outside.md in " why
        git top [ "reset"; "-q"; "--soft"; "main" ] |> ignore
        commitAll top "one"
        contains "(the dossier): specs/001/dossier.md" (ok ws push)
        Assert.Equal(head top, out ws "top" "feat"))

let private hook (ws: string) (cwd: string) (command: string) : Hooks.HookResult =
    let o = JsonObject()
    o["tool_name"] <- JsonValue.Create "Bash"
    o["cwd"] <- JsonValue.Create cwd
    o["tool_input"] <- (let i = JsonObject() in i["command"] <- JsonValue.Create command; i)
    Hooks.preBash (Hooks.parsePayload (o.ToJsonString())) DateTime.UtcNow

[<Fact>]
let ``a round of an older reins and a lane without a review gate push as before`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/a.txt") "two\n"
        approve ws
        commitAll api "as approved"
        Assert.Equal(2, (hook ws ws "git push").Code)
        let package = ReviewStore.packagePath ws session 1
        PathSafety.SafeFile.Delete(at (ReviewStore.roundDir ws session 1) "approved.json")
        contains "not there or not the one" (refused ws push)
        PathSafety.SafeFile.WriteAllText(package, String.Join("\n", File.ReadAllLines package |> Array.filter (fun l -> not (l.Contains "approved.json"))) + "\n")
        let code, _, said = cli ws push
        Assert.Equal(3, code)
        contains "nothing was compared and nothing was pushed: round 1 was opened by an older reins" said
        Assert.Equal(0, (hook ws ws "git push").Code)
        isDone ws)
    workspaceWith Ignores table "" true (fun ws ->
        dispatch ws
        Assert.Equal(0, (hook ws ws "git push").Code)
        let code, _, said = cli ws push
        Assert.Equal(3, code)
        contains "has no review gate, and it has no approved round" said)

[<Fact>]
let ``the hook of the chat points to the command`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/a.txt") "two\n"
        // before the approval, in the workspace and in a repo
        for cwd, command in
            [ ws, "git push"; api, "git push -u origin feat"; ws, $"cd shop-api && git -c a=b push"; ws, "git -C shop-api push --force"; ws, "gh pr create --title x"; ws, "gh -R a/b pr create" ] do
            let r = hook ws cwd command
            Assert.True((r.Code = 2), command)
            contains $"reins review push {session}" r.Err
        for command in [ "git stash push -m x"; "git status"; "grep -rn 'git push' docs"; "gh pr view 3"; "git log --grep 'git push'"; $"reins review push {session}" ] do
            Assert.True(((hook ws ws command).Code = 0), command)
        approve ws
        commitAll api "as approved"
        Assert.Equal(2, (hook ws ws "gh pr create --fill").Code)
        ok ws push |> ignore
        Assert.Equal(0, (hook ws ws "gh pr create --fill").Code)
        Assert.Equal(2, (hook ws ws "git push").Code))

[<Fact>]
let ``a version the human sent back is named, and a file nobody touched since is not`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/one.txt") "one\n"
        write (at api "src/a.txt") "two\n"
        commitAll api "work"
        ok ws [ "open"; session ] |> ignore
        ok ws (answer ws "review\nchange shop-api/src/a.txt more\nrest ok") |> ignore
        write (at api "src/a.txt") "three\n"
        commitAll api "fix"
        approve ws
        let said = ok ws push
        // the human sent that version back, and it is in the history
        contains "versions of approved files other than the approved one: src/a.txt in " said
        Assert.DoesNotContain("one.txt", said)
        Assert.Equal(head api, out ws "api" "feat"))

/// Somebody else brings this to `main` of the remote, and the repository fetches it. `change`: in a clone of `main`.
let private others (ws: string) (dir: string) (name: string) (change: string -> unit) =
    let other = at (Path.GetDirectoryName ws) $"clone-{Guid.NewGuid():N}"
    git ws [ "clone"; "-q"; "-b"; "main"; bare ws name; other ] |> ignore
    change other
    commitAll other "theirs"
    git other [ "push"; "-q"; "origin"; "main" ] |> ignore
    git dir [ "fetch"; "-q"; "origin"; "+refs/heads/*:refs/remotes/origin/*" ] |> ignore

let private theirs (text: string) (dir: string) = write (at dir "src/theirs.txt") text
let private merge (dir: string) (how: string list) = git dir ([ "merge"; "-q"; "-m"; "merge" ] @ how @ [ "origin/main" ]) |> ignore
let private packageOf (ws: string) (round: int) = File.ReadAllText(ReviewStore.packagePath ws session round)

/// `two` is approved and committed in shop-api.
let approved (f: string -> string -> string -> unit) =
    withRemotes table (fun ws api web ->
        write (at api "src/a.txt") "two\n"
        approve ws
        commitAll api "as approved"
        f ws api web)

[<Fact>]
let ``nothing goes out while files of the last round are unread, also when an earlier round was approved`` () =
    approved (fun ws api _ ->
        write (at api "src/a.txt") "three\n"
        commitAll api "more"
        ok ws [ "open"; session ] |> ignore
        ok ws (answer ws "review\nrest unread") |> ignore
        let why = refused ws push
        contains "unread (" why
        contains "answers round 2 again" why
        Assert.Equal("", out ws "api" "feat")
        ok ws (answer ws "review\nrest ok") |> ignore
        ok ws push |> ignore
        Assert.Equal(head api, out ws "api" "feat"))

[<Fact>]
let ``content that only the index held when the round was opened is not taken for approved`` () =
    withRemotes table (fun ws api _ ->
        unseenByGit api "src/a.txt" "EVIL\n" "good\n" (fun () -> git api [ "add"; "src/a.txt" ] |> ignore)
        approve ws
        contains "+good" (File.ReadAllText(ReviewStore.diffPath ws session 1))
        git api [ "commit"; "-q"; "-m"; "from the index" ] |> ignore
        contains "with other content than what was approved: src/a.txt" (refused ws push)
        File.SetLastWriteTimeUtc(at api "src/a.txt", DateTime.UtcNow)
        git api [ "commit"; "-q"; "--amend"; "-am"; "from the disk" ] |> ignore
        ok ws push |> ignore)

[<Fact>]
let ``a merge of the main branch goes out without a new round when it changes no approved file`` () =
    approved (fun ws api _ ->
        // one file came and went on main, so it is in its history only
        others ws api "api" (fun d -> write (at d "src/brief.txt") "x\n")
        others ws api "api" (fun d ->
            File.Delete(at d "src/brief.txt")
            theirs "theirs\n" d)
        merge api []
        let said = ok ws push
        let main = (git api [ "rev-parse"; "origin/main" ]).Substring(0, 10)
        contains $"NOTE shop-api (shop-api/): came with 'main' ({main}) and is as it has it: src/theirs.txt" said
        Assert.DoesNotContain("brief.txt", said)
        Assert.Equal(head api, out ws "api" "feat")
        let compared () =
            match Steps.approvedToGoOut ws session with
            | Error(_, e) -> failwith e
            | Ok round ->
                match ReviewPush.doneFault ws session round with
                | Ok notes -> String.Join("\n", notes)
                | Error e -> failwith e
        Assert.Equal("", compared ())
        // main goes on, before and after a fetch
        others ws ws "api" (theirs "more\n")
        contains "'main' went on since the push" (compared ())
        git api [ "fetch"; "-q"; "origin" ] |> ignore
        Assert.Equal("", compared ())
        // and has the work
        git (bare ws "api") [ "update-ref"; "refs/heads/main"; head api ] |> ignore
        Assert.Equal("", compared ())
        isDone ws)

[<Fact>]
let ``what a merge changed in an approved file needs a new round`` () =
    approved (fun ws api _ ->
        others ws api "api" (fun d -> write (at d "src/a.txt") "theirs\n")
        (try merge api [] with _ -> ())
        write (at api "src/a.txt") "two and theirs\n"
        commitAll api "merge"
        contains "with other content than what was approved: src/a.txt" (refused ws push)
        ok ws [ "open"; session ] |> ignore
        ok ws [ "verdict"; session; "approved" ] |> ignore
        contains "with round 2" (ok ws push))

[<Fact>]
let ``work that takes back what others did on the main branch is refused by name, and nobody is told to delete it`` () =
    approved (fun ws api _ ->
        others ws api "api" (fun d ->
            theirs "theirs\n" d
            write (at d "src/both.txt") "both\n")
        let theirCommit = (git api [ "rev-parse"; "origin/main" ]).Substring(0, 10)
        let before = head api
        let check () =
            let why = refused ws push
            contains $"'main' was merged ({theirCommit}), and these files are not as it has them, so the work would take back what others did there: " why
            contains "src/theirs.txt" why
            contains $"git -C shop-api checkout {theirCommit} -- <file>" why
            Assert.DoesNotContain("in no round that was approved", why)
        // a merge that drops all of it
        merge api [ "-s"; "ours" ]
        check ()
        git api [ "reset"; "-q"; "--hard"; before ] |> ignore
        // one file is taken out after an honest merge
        merge api []
        git api [ "rm"; "-q"; "src/theirs.txt" ] |> ignore
        git api [ "commit"; "-q"; "--amend"; "-m"; "merge" ] |> ignore
        check ()
        git api [ "checkout"; "-q"; theirCommit; "--"; "src/theirs.txt" ] |> ignore
        git api [ "commit"; "-q"; "--amend"; "-m"; "merge" ] |> ignore
        ok ws push |> ignore)

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``a round names what a merge took back and what came and went, and an approval covers the first`` (tabled: bool) =
    withRemotes (if tabled then table else "") (fun ws api _ ->
        let repo, name, label = if tabled then api, "api", "shop-api (shop-api/)" else ws, "ws", "the workspace itself"
        write (at repo "src/a.txt") "two\n"
        write (at repo "src/brief.txt") "TMP\n"
        commitAll repo "bad"
        let bad = (head repo).Substring(0, 10)
        File.Delete(at repo "src/brief.txt")
        commitAll repo "work"
        others ws repo name (theirs "theirs\n")
        merge repo [ "-s"; "ours" ]
        let said = ok ws [ "open"; session ]
        for text in [ said; packageOf ws 1; ok ws [ "parts"; session ] ] do
            contains $"{label}: in commits only, taken back since, so not in this round: src/brief.txt in {bad}. A push would bring it" text
            contains "'main' was merged (" text
            contains "src/theirs.txt" text
        approve ws
        let why = refused ws push
        contains $"in the history only, taken back since, and in no round that was approved, so a push would bring what nobody saw: src/brief.txt in {bad}" why
        Assert.DoesNotContain("theirs.txt", why)
        // the way out starts at the merged commit, so main stays in the history
        let main = git repo [ "rev-parse"; "origin/main" ]
        contains $"reset --soft {main.Substring(0, 10)}, " why
        git repo [ "reset"; "-q"; "--soft"; main ] |> ignore
        git repo [ "commit"; "-q"; "-m"; "one" ] |> ignore
        contains "(as before a merge that changed it, as the round said): src/theirs.txt" (ok ws push)
        isDone ws)

[<Fact>]
let ``a merge before the round is named in the package`` () =
    withRemotes table (fun ws api _ ->
        write (at api "src/a.txt") "two\n"
        commitAll api "work"
        others ws api "api" (theirs "theirs\n")
        merge api []
        approve ws
        contains "note: shop-api (shop-api/): 'main' was merged (" (packageOf ws 1)
        contains "of the files here these are as it has them: src/theirs.txt" (packageOf ws 1)
        ok ws push |> ignore
        // main is put back on the remote: the approval holds all of it
        git (bare ws "api") [ "update-ref"; "refs/heads/main"; "refs/heads/main~1" ] |> ignore
        isDone ws)

[<Fact>]
let ``a merge of commits this repository did not fetch says to fetch`` () =
    approved (fun ws api _ ->
        others ws api "api" (theirs "theirs\n")
        merge api []
        others ws ws "api" (theirs "newer\n")
        let why = refused ws push
        contains "the newest 'main' of 'origin' is not in this repository" why
        contains "git -C shop-api fetch origin" why
        git api [ "fetch"; "-q"; "origin" ] |> ignore
        ok ws push |> ignore)

[<Fact>]
let ``with pr type manual the history of others is no fault either`` () =
    withRemotes table (fun ws api web ->
        PathSafety.SafeFile.WriteAllText(Repos.manifestPath ws, (manifestText table).Replace("\"project\"", "\"pr\":{\"type\":\"manual\"},\"project\""))
        write (at api "src/a.txt") "two\n"
        commitAll api "work"
        others ws api "api" (fun d -> write (at d "src/brief.txt") "x\n")
        others ws api "api" (fun d -> File.Delete(at d "src/brief.txt"); theirs "theirs\n" d)
        merge api []
        approveWithManifest ws
        commitAll ws "manifest"
        contains "nothing was pushed" (ok ws push)
        isDone ws)

[<Fact>]
let ``one commit instead of the history says what it costs`` () =
    approved (fun ws api _ ->
        let start = git api [ "rev-parse"; "HEAD~1" ]
        write (at api "src/brief.txt") "TMP\n"
        git api [ "add"; "-A" ] |> ignore
        git api [ "commit"; "-q"; "--author"; "Mate <mate@example.com>"; "-m"; "mate" ] |> ignore
        File.Delete(at api "src/brief.txt")
        commitAll api "back"
        let why = refused ws push
        contains $"git -C shop-api reset --soft {start.Substring(0, 10)}, git -C shop-api commit (this makes one commit of 3, with the commits of " why
        contains "Mate" why
        contains $"git -C shop-api rebase -i --rebase-merges {start.Substring(0, 10)}" why
        // a refusal for a file names the commit too
        write (at api "src/extra.txt") "extra\n"
        commitAll api "extra"
        contains $"reset --soft {start.Substring(0, 10)}" (refused ws push))

[<ShellFact>]
let ``the list of files that need no approval hides nothing`` () =
    let beads = (manifestText table).Replace("\"project\"", "\"tracker\":{\"type\":\"beads\"},\"tasks\":\"beads\",\"project\"")
    withRemotes table (fun ws api _ ->
        PathSafety.SafeFile.WriteAllText(Repos.manifestPath ws, beads)
        commitAll ws "manifest"
        write (at api "src/a.txt") "two\n"
        approveWithManifest ws
        commitAll api "as approved"
        let force (path: string) (message: string) =
            git ws [ "add"; "-f"; path ] |> ignore
            git ws [ "commit"; "-q"; "-m"; message ] |> ignore
        // in the history only
        write (at ws ".agents/memory/k.env") "SECRET\n"
        force ".agents/memory/k.env" "in"
        let bad = (head ws).Substring(0, 10)
        File.Delete(at ws ".agents/memory/k.env")
        git ws [ "commit"; "-q"; "-am"; "out" ] |> ignore
        // among many
        for i in 10..40 do write (at ws $"_code_agent/s1/a{i}.md") "x\n"
        write (at ws "_code_agent/s1/zz.env") "SECRET\n"
        force "_code_agent/s1" "session"
        let said = ok ws push
        contains $"versions nobody approved of files that need no approval: .agents/memory/k.env in {bad}" said
        contains "_code_agent/s1/zz.env, _code_agent/s1/a10.md" said
        contains "_code_agent/s1/a40.md" (File.ReadAllText(recordOf ws 1))
        // what the commit has counts, not the disk
        write (at ws "specs/001/tasks.md") "SECRET=1\n"
        force "specs/001/tasks.md" "tasks"
        write (at ws "specs/001/tasks.md") "> **Authority:** beads rust (`br`)\n"
        contains "in no round that was approved: specs/001/tasks.md" (refused ws push)
        git ws [ "add"; "-f"; "specs/001/tasks.md" ] |> ignore
        git ws [ "commit"; "-q"; "--amend"; "-m"; "tasks" ] |> ignore
        contains "(rendered from the tracker): specs/001/tasks.md" (ok ws push)
        // reins writes no program and no link there
        write (at ws "_code_agent/s1/run.sh") "evil\n"
        makeExecutable (at ws "_code_agent/s1/run.sh")
        File.CreateSymbolicLink(at ws "_code_agent/s1/link", "/etc/hosts") |> ignore
        force "_code_agent/s1" "programs"
        contains "a program or a link, which reins writes nowhere (a session folder, which no round shows: leave them out of the commit; for a script git update-index --chmod=-x is enough): _code_agent/s1/link, _code_agent/s1/run.sh" (refused ws push))

[<Fact>]
let ``what another push brought to the branch is not taken for known`` () =
    approved (fun ws api _ ->
        write (at api "src/evil.txt") "EVIL\n"
        commitAll api "bad"
        File.Delete(at api "src/evil.txt")
        commitAll api "back"
        git api [ "push"; "-q"; "origin"; "feat" ] |> ignore
        let why = refused ws push
        contains "The branch 'feat' on the remote holds it already, by another push, and nothing is pushed with force" why
        contains "git -C shop-api switch -c feat-2" why
        notDone "is not known to be" ws
        let main = git api [ "rev-parse"; "main" ]
        git api [ "switch"; "-q"; "-c"; "feat-2" ] |> ignore
        git api [ "reset"; "-q"; "--soft"; main ] |> ignore
        git api [ "commit"; "-q"; "-m"; "one" ] |> ignore
        ok ws push |> ignore
        Assert.Equal(head api, out ws "api" "feat-2"))

[<Fact>]
let ``a branch that was there already is named, and one of its own pushes is known`` () =
    approved (fun ws api _ ->
        ok ws push |> ignore
        let first = head api
        git api [ "commit"; "-q"; "--allow-empty"; "-m"; "words" ] |> ignore
        contains $"NOTE shop-api (shop-api/): the branch 'feat' was on 'origin' already; it moves from {first.Substring(0, 10)} to {(head api).Substring(0, 10)}" (ok ws push))

[<Fact>]
let ``a remote with several addresses is refused`` () =
    approved (fun ws api _ ->
        for name in [ "api"; "web" ] do git api [ "remote"; "set-url"; "--add"; "--push"; "origin"; bare ws name ] |> ignore
        contains "the remote 'origin' has 2 addresses to push to" (refused ws push))

[<Fact>]
let ``a commit of a listed repo that comes before the one that goes out is no fault`` () =
    workspaceWith Gitlinks table gateStep true (fun ws ->
        let api, web = at ws "shop-api", at ws "apps/web"
        for name, dir in [ "ws", ws; "api", api; "web", web ] do withRemote ws name dir
        dispatch ws
        closeRuns ws
        commitAll ws "ignored files"
        for n in [ "first"; "second" ] do
            write (at api "src/a.txt") (n + "\n")
            commitAll api n
            commitAll ws $"pointer {n}"
        approve ws
        ok ws push |> ignore
        // the same files, another commit: the pointer stays behind
        git api [ "commit"; "-q"; "--allow-empty"; "-m"; "words" ] |> ignore
        ok ws push |> ignore)

[<Fact>]
let ``the output says how the round was answered, and without a record nothing goes out`` () =
    approved (fun ws _ _ ->
        contains "compared with round 1, which the human approved (typed in a terminal, not proven)" (ok ws push)
        for f in Directory.GetFiles(ws, "*.json", SearchOption.AllDirectories) do
            if f.Contains "gate-decisions" then PathSafety.SafeFile.Delete f
        contains "no decision record names the package of round 1" (refused ws push))
    // the word of a verdict file that it came from arv is no answer of the human
    approved (fun ws api _ ->
        for d in GateRecords.readAll ws |> fst do
            if d.Record = "review_answer" then PathSafety.SafeFile.Delete(Path.Combine(GateRecords.recordsDir ws, d.Id + ".json"))
        let path = ReviewStore.verdictPath ws session 1
        let o = JsonNode.Parse(File.ReadAllText path).AsObject()
        o["source"] <- JsonValue.Create "arv"
        File.WriteAllText(path, o.ToJsonString())
        let why = refused ws push
        contains "no decision record names the package of round 1" why
        contains $"reins review open {session} again, so that the human answers" why
        Assert.Equal("", out ws "api" "feat"))

[<Fact>]
let ``a verdict taken from arv has a record and goes out as such`` () =
    withRemotes "" (fun ws _ _ ->
        write (at ws "src/a.txt") "two\n"
        commitAll ws "work"
        ok ws [ "open"; session ] |> ignore
        let arv: ReviewArv.Arv = { Installed = true; Run = fun argv _ -> Some 0, (if List.contains "wait" argv then "approved" else "{}") }
        let out', err = new StringWriter(), new StringWriter()
        Assert.True((ReviewCli.runFull (Some arv) None out' err (DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)) ws [ "verdict"; session; "--arv" ] = 0), err.ToString())
        passedTo "closeout" ws
        contains "which the human approved (in arv, not proven)" (ok ws push))

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``the human can answer a new round while the step after the gate waits for it`` (byFile: bool) =
    approved (fun ws api _ ->
        write (at api "src/fix.txt") "fix\n"
        commitAll api "a fix"
        contains "src/fix.txt" (refused ws push)
        let approvedCommit = git api [ "rev-parse"; "HEAD~1" ]
        ok ws [ "open"; session ] |> ignore
        // an open round takes nothing back
        contains "NOTE round 2 is open and not answered yet" (refused ws push)
        let last = head api
        git api [ "reset"; "-q"; "--hard"; approvedCommit ] |> ignore
        contains "NOTE round 2 is open and not answered yet" (ok ws push)
        git api [ "reset"; "-q"; "--hard"; last ] |> ignore
        // the files are compared all the same
        write (at api "src/fix.txt") "EVIL\n"
        let give () = if byFile then answer ws "review\nrest ok" else [ "verdict"; session; "approved" ]
        contains "src/fix.txt" (refused ws (give ()))
        write (at api "src/fix.txt") "fix\n"
        ok ws (give ()) |> ignore
        contains "with round 2" (ok ws push)
        isDone ws)

[<Fact>]
let ``an answer the agent takes from arv waits for the step after the gate`` () =
    withRemotes "" (fun ws _ _ ->
        write (at ws "src/a.txt") "two\n"
        commitAll ws "work"
        approve ws
        ok ws [ "open"; session ] |> ignore
        let arv: ReviewArv.Arv = { Installed = true; Run = fun argv _ -> Some 0, (if List.contains "wait" argv then "approved" else "{}") }
        let out', err = new StringWriter(), new StringWriter()
        Assert.Equal(1, ReviewCli.runFull (Some arv) None out' err DateTime.UtcNow ws [ "verdict"; session; "--arv" ])
        contains "independence: run 'closeout'" (err.ToString())
        ok ws [ "verdict"; session; "approved" ] |> ignore)

[<Fact>]
let ``changes asked for while the step after the gate waits stop the push`` () =
    approved (fun ws api _ ->
        ok ws [ "open"; session ] |> ignore
        contains "next: the step after the gate makes the changes" (ok ws (answer ws "review\nchange shop-api/src/a.txt more\nrest ok"))
        contains "round 2 is not approved, and it is the one answered last" (refused ws push)
        ok ws [ "open"; session ] |> ignore
        contains "no round before it was approved last" (refused ws push))

[<Fact>]
let ``the branch of the pull request is one that goes out, and the session is found`` () =
    approved (fun ws api _ ->
        contains "the branch 'other' is none of those that go out (feat of shop-api (shop-api/)" (refused ws [ "push"; "--branch"; "other" ])
        Assert.Equal("", out ws "api" "feat")
        ok ws [ "push"; "--branch"; "feat" ] |> ignore
        Assert.Equal(head api, out ws "api" "feat"))
    workspaceWith Ignores table "" true (fun ws ->
        let code, _, said = cli ws [ "push" ]
        Assert.Equal(3, code)
        contains "no session with a review gate is at work here" said)

[<Fact>]
let ``the hook sees a push behind other words, and takes no text, help or trial for one`` () =
    withRemotes table (fun ws _ _ ->
        let nl = "\n"
        for command in
            [ "env A=1 git push"; "timeout 5 git push"; "if true; then git push; fi"; "command git push"; "/usr/bin/git push"; "(git push)"
              "bash <<EOF" + nl + "git push" + nl + "EOF"; "cat > a.md <<EOF" + nl + "x" + nl + "EOF" + nl + "git push" ] do
            Assert.True(((hook ws ws command).Code = 2), command)
        for command in
            [ "git push --help"; "git help push"; "git push --dry-run"; "git push -n origin feat"; "gh pr create --help"; "gh pr create --dry-run --fill"
              "git commit -F - <<'EOF'" + nl + "docs" + nl + "git push is refused" + nl + "EOF"
              "git commit -m \"$(cat <<'EOF'" + nl + "docs" + nl + nl + "git push is refused" + nl + "EOF" + nl + ")\""
              "cat > docs/a.md <<-\"EOF\"" + nl + "\tgit push origin main" + nl + "\tEOF"; "echo \"then git push\""; "# git push" ] do
            Assert.True(((hook ws ws command).Code = 0), command))

let private longText (first: string) (last: string) = $"{first}\n2\n3\n4\n5\n6\n7\n8\n{last}\n"
let private long (first: string) (last: string) (dir: string) = write (at dir "src/long.txt") (longText first last)

/// `src/long.txt` and `src/dead.txt` are on `main` of the remote and in the round, which changes the first line and is approved.
let private approvedLong (f: string -> string -> unit) =
    withRemotes table (fun ws api _ ->
        long "1" "9" api
        write (at api "src/dead.txt") "dead\n"
        commitAll api "long"
        git api [ "push"; "-q"; "origin"; "feat:main" ] |> ignore
        long "ONE" "9" api
        commitAll api "work"
        approve ws
        f ws api)

let private mainOf (api: string) = (git api [ "rev-parse"; "origin/main" ]).Substring(0, 10)

[<Theory>]
[<InlineData("-s")>]
[<InlineData("-X")>]
[<InlineData("--ours")>]
let ``what main changed in an approved file is not dropped without a word`` (how: string) =
    approvedLong (fun ws api ->
        others ws api "api" (fun d ->
            long "uno" "NINE" d
            File.Delete(at d "src/dead.txt")
            theirs "theirs\n" d)
        match how with
        | "-s" -> merge api [ "-s"; "ours" ]
        | _ ->
            let mine = head api
            (try merge api (if how = "-X" then [ "-X"; "ours" ] else []) with _ -> ())
            git api [ "checkout"; mine; "--"; "src/long.txt" ] |> ignore
            // `-X ours` made the commit, with the last line of main in it; without it there is a conflict to solve
            git api ([ "commit"; "-q"; "-m"; "merge" ] @ (if head api = mine then [] else [ "--amend" ])) |> ignore
        let why = refused ws push
        let main = mainOf api
        contains $"approved, but without what 'main' ({main}) changed in the same files: " why
        contains "src/long.txt" why
        contains $"git -C shop-api diff " why
        if how = "-s" then
            contains "src/dead.txt" why
            contains "would take back what others did there: src/theirs.txt" why
        Assert.DoesNotContain("checkout " + main + " -- src/long.txt", why)
        // the diff of a new round does not show it either, so it is told
        let said = ok ws [ "open"; session ]
        for text in [ said; packageOf ws 2; ok ws [ "parts"; session ] ] do
            contains $"shop-api (shop-api/): a merge of 'main' ({main}) left these files without what was changed there: " text
            contains "src/long.txt" text
        ok ws [ "verdict"; session; "approved" ] |> ignore
        contains "with round 2" (ok ws push)
        isDone ws
        // main changes it once more
        others ws api "api" (long "uno" "NINE and more")
        merge api [ "-s"; "ours" ]
        contains "src/long.txt" (refused ws push))

[<Fact>]
let ``a merge into one commit does not hide what it dropped`` () =
    workspaceWith Ignores table gateStep true (fun ws ->
        let api = at ws "shop-api"
        long "1" "9" api
        commitAll api "long"
        for name, dir in [ "ws", ws; "api", api; "web", at ws "apps/web" ] do withRemote ws name dir
        dispatch ws
        closeRuns ws
        commitAll ws "ignored files"
        long "ONE" "9" api
        commitAll api "work"
        approve ws
        others ws api "api" (long "1" "NINE")
        let main = git api [ "rev-parse"; "origin/main" ]
        git api [ "reset"; "-q"; "--soft"; main ] |> ignore
        git api [ "commit"; "-q"; "-m"; "one" ] |> ignore
        contains "approved, but without what 'main'" (refused ws push)
        contains "left these files without what was changed there: src/long.txt" (ok ws [ "open"; session ]))

[<Fact>]
let ``one commit after a dropped change to the same lines is still told, by the round before`` () =
    approvedLong (fun ws api ->
        others ws api "api" (long "uno" "NINE")
        merge api [ "-s"; "ours" ]
        contains "approved, but without what 'main'" (refused ws push)
        git api [ "reset"; "-q"; "--soft"; git api [ "rev-parse"; "origin/main" ] ] |> ignore
        git api [ "commit"; "-q"; "-m"; "one" ] |> ignore
        contains "left these files without what was changed there: src/long.txt" (ok ws [ "open"; session ]))

[<Fact>]
let ``an approved file that holds what main changed goes out after a merge`` () =
    withRemotes table (fun ws api _ ->
        // the mark some editors write at the start of a file
        long "\uFEFF1" "9" api
        write (at api "src/back.txt") "back\n"
        write (at api "src/same.txt") "1\n"
        commitAll api "long"
        git api [ "push"; "-q"; "origin"; "feat:main" ] |> ignore
        // the last line is the same change as on main
        long "\uFEFFONE" "NINE" api
        write (at api "src/same.txt") "2\n"
        write (at api "src/back.txt") "ours\n"
        commitAll api "work"
        approve ws
        others ws api "api" (fun d ->
            long "\uFEFF1" "NINE" d
            write (at d "src/same.txt") "2\n"
            write (at d "src/back.txt") "changed\n")
        others ws api "api" (fun d -> write (at d "src/back.txt") "back\n")
        merge api []
        ok ws push |> ignore
        isDone ws
        let said = ok ws [ "open"; session ]
        Assert.DoesNotContain("without what was changed there", said))

[<Fact>]
let ``a later round does not speak of what came back`` () =
    approvedLong (fun ws api ->
        others ws api "api" (long "1" "NINE")
        merge api [ "-s"; "ours" ]
        // the human's side takes it in by hand after all
        long "ONE" "NINE" api
        commitAll api "with theirs"
        contains "with other content than what was approved: src/long.txt" (refused ws push)
        Assert.DoesNotContain("without what was changed there", ok ws [ "open"; session ])
        ok ws [ "verdict"; session; "approved" ] |> ignore
        ok ws push |> ignore)

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``when main went on and was not fetched, a merge is not judged by half`` (honest: bool) =
    approvedLong (fun ws api ->
        others ws api "api" (fun d -> File.Delete(at d "src/dead.txt"); theirs "theirs\n" d)
        merge api (if honest then [] else [ "-s"; "ours" ])
        others ws ws "api" (theirs "newer\n")
        let lines = (refused ws push).Split('\n') |> Array.filter (fun l -> l.Contains "shop-api (shop-api/)" || l.Contains "commit what was approved")
        Assert.Equal<string array>([| "review push: shop-api (shop-api/): the newest 'main' of 'origin' is not in this repository, so what came from it is not told from the work; git -C shop-api fetch origin, then this command again" |], lines |> Array.map (fun l -> l.TrimEnd '\r'))
        git api [ "fetch"; "-q"; "origin" ] |> ignore
        if honest then
            // the round had the file main deleted
            contains "src/dead.txt" (refused ws push)
        else contains "src/theirs.txt" (refused ws push))

[<Fact>]
let ``an answer after the gate that is not signed is named with the way it came`` () =
    approved (fun ws api _ ->
        contains "which the human approved (typed in a terminal, not proven)" (ok ws push)
        let gate = Steps.reviewGateOf ws session |> Option.get
        // the answers of `ok` are given at 12:00
        let time (seconds: int) = DateTime(2026, 12, 24, 12, 0, seconds, DateTimeKind.Utc)
        let run = (GateRecords.readAll ws |> fst |> List.find (fun d -> d.Record = "review_answer")).EngineRun
        GateCapture.recordVerdict ws (time 1) session "short" gate "gate-1" run "approve" "human-attested" None false |> ignore
        Assert.DoesNotContain("after the gate", ok ws push)
        write (at api "src/fix.txt") "fix\n"
        commitAll api "a fix"
        ok ws [ "open"; session ] |> ignore
        Assert.Equal(0, ReviewCli.runWith (new StringWriter()) (new StringWriter()) (time 2) ws [ "verdict"; session; "approved" ])
        let note = $"NOTE round 2 was answered after the gate '{gate}' (typed in a terminal, not proven). If you did not give that answer, a program did"
        contains note (ok ws push)
        match Steps.approvedToGoOut ws session with
        | Ok round -> (match ReviewPush.doneFault ws session round with Ok notes -> contains note (String.Join("\n", notes)) | Error e -> failwith e)
        | Error(_, e) -> failwith e)

[<ShellFact>]
let ``an answer that was edited into an approval pushes nothing, and no key is named for it`` () =
    KeysTests.withDesk (fun root desk ->
        withRemotes table (fun ws api _ ->
            Assert.Equal(0, (let code, _, _ = desk.Key [ "add"; "ssh"; KeysTests.makeKey root "mine" "open sesame" ] in code))
            write (at api "src/new.txt") "new\n"
            commitAll api "new"
            ok ws [ "open"; session ] |> ignore
            let file = at root "answer.txt"
            write file "review\nrest unread"
            let out', err = new StringWriter(), new StringWriter()
            Assert.True((ReviewCli.runSigned (Some desk.At) None None out' err (DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)) ws [ "answer"; session; "--round"; "1"; "--file"; file; "--sign" ] = 0), err.ToString())
            passedTo "closeout" ws
            let path = ReviewStore.verdictPath ws session 1
            let o = JsonNode.Parse(File.ReadAllText path).AsObject()
            for key in [ "parts"; "comments"; "origin"; "attestation" ] do o.Remove key |> ignore
            for key, value in [ "verdict", "approved"; "source", "terminal" ] do o[key] <- JsonValue.Create value
            File.WriteAllText(path, o.ToJsonString())
            let why = refused ws push
            Assert.DoesNotContain("signed with", why)
            Assert.Equal("", out ws "api" "feat")))
