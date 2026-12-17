module Agentic.Tool.Tests.WorkspaceTests

open System
open System.IO
open Xunit
open Agentic.Tool.Workspace

let private root = "/work/shop-api"

let private baseFacts =
    { Root = root
      RepoName = "shop-api"
      RepoSlug = Some "acme/shop-api"
      SessionTickets = [ "task-7"; "task-8" ]
      TicketPrefix = Some "task"
      TrackerHas = fun id -> Some(id = "task-9")
      SessionExists = fun id -> id = "20261117-fix-login"
      RepoRootOf =
        fun p ->
            if p.StartsWith("/work/billing/") then Some "/work/billing"
            elif p.StartsWith("/work/shop-api") then Some root
            else None
      Home = Some "/home/u"
      Canon = id
      CaseInsensitive = false
      Confirmed = Set.empty }

let private kinds (hits: Hit list) = hits |> List.map (fun h -> h.Kind, h.Token)

[<Fact>]
let ``a plain message about this repo has no hit`` () =
    let msg = "Fix the token refresh in src/Auth/Refresh.cs and add tests under tests/new-folder/; see docs/reference and task-7."
    Assert.Empty(check baseFacts msg)

[<Fact>]
let ``relative paths, even missing ones, are never hits`` () =
    Assert.Empty(check baseFacts "create src/NewThing/Missing.cs and core/agents/x.md")

[<Fact>]
let ``(a) an absolute path inside another repository is a hit; inside this one or in no repo is not`` () =
    Assert.Equal<(string * string) list>([ "path", "/work/billing/src/Invoice.cs" ], kinds (check baseFacts "look at /work/billing/src/Invoice.cs."))
    Assert.Empty(check baseFacts "edit /work/shop-api/src/a.cs")
    Assert.Empty(check baseFacts "the log is in /tmp/build.log")
    Assert.Empty(check baseFacts "see https://github.com/acme/shop-api/blob/main/src/a.cs")

[<Fact>]
let ``(a) ~ paths expand to the home directory`` () =
    let f = { baseFacts with RepoRootOf = fun p -> if p.Replace('\\', '/').StartsWith("/home/u/other") then Some "/home/u/other" else None }
    Assert.Equal<(string * string) list>([ "path", "~/other/x.fs" ], kinds (check f "open ~/other/x.fs"))

[<Fact>]
let ``(b) a ticket of no session that the local tracker lacks is a hit`` () =
    Assert.Equal<(string * string) list>([ "ticket", "task-42" ], kinds (check baseFacts "please do task-42 next"))
    // known locally, or named by a session: no hit
    Assert.Empty(check baseFacts "please do task-9 and TASK-8")
    // words that only look like the prefix
    Assert.Empty(check baseFacts "a task-list and task-based planning")

[<Fact>]
let ``(b) with no local tracker data or no known id format nothing is flagged`` () =
    Assert.Empty(check { baseFacts with TrackerHas = fun _ -> None } "please do task-42")
    Assert.Empty(check { baseFacts with TicketPrefix = None } "please do task-42")

[<Fact>]
let ``(c) a session id of this tool's format that does not exist is a hit`` () =
    Assert.Equal<(string * string) list>([ "session", "20261120-billing-export" ], kinds (check baseFacts "resume 20261120-billing-export"))
    Assert.Empty(check baseFacts "resume 20261117-fix-login")

[<Fact>]
let ``(d) explicit other repositories are hits, this one is not`` () =
    Assert.Equal<(string * string) list>([ "repo", "acme/billing" ], kinds (check baseFacts "see https://github.com/acme/billing/pull/3"))
    Assert.Equal<(string * string) list>([ "repo", "acme/billing" ], kinds (check baseFacts "clone git@github.com:acme/billing.git"))
    Assert.Equal<(string * string) list>([ "repo", "acme/billing" ], kinds (check baseFacts "this is for acme/billing, not here"))
    Assert.Empty(check baseFacts "see https://github.com/acme/shop-api/issues/4 and acme/shop-api")
    // a non-git host URL and a bare slug of another owner are not repository names
    Assert.Empty(check baseFacts "docs at https://learn.microsoft.com/en-us/dotnet and feature/login or and/or")

[<Fact>]
let ``(d) Azure DevOps _git URLs name project/repo`` () =
    let f = { baseFacts with RepoSlug = Some "Shop/shop-api" }
    Assert.Equal<(string * string) list>([ "repo", "Shop/billing" ], kinds (check f "see https://dev.azure.com/org/Shop/_git/billing"))
    Assert.Empty(check f "see https://dev.azure.com/org/Shop/_git/shop-api")

[<Fact>]
let ``confirmed tokens do not alarm again`` () =
    let f = { baseFacts with Confirmed = set [ "task-42" ] }
    Assert.Empty(check f "please do TASK-42")

[<Fact>]
let ``repoSlug reads https, ssh and Azure remotes`` () =
    Assert.Equal(Some "acme/shop-api", repoSlug "https://github.com/acme/shop-api.git")
    Assert.Equal(Some "acme/shop-api", repoSlug "git@github.com:acme/shop-api.git")
    Assert.Equal(Some "Shop/shop-api", repoSlug "https://org@dev.azure.com/org/Shop/_git/shop-api")
    Assert.Equal(None, repoSlug "not a url")

[<Fact>]
let ``workspace id is stable, root-normalised and changes with the remote`` () =
    let a = workspaceId false "/work/shop-api" (Some "git@github.com:acme/shop-api.git")
    Assert.Equal(16, a.Length)
    Assert.Equal(a, workspaceId false "/work/shop-api/" (Some "git@github.com:acme/shop-api.git"))
    Assert.NotEqual<string>(a, workspaceId false "/work/shop-api" None)
    Assert.NotEqual<string>(a, workspaceId false "/work/other" (Some "git@github.com:acme/shop-api.git"))
    Assert.Equal(workspaceId true "C:\\Work\\Shop" None, workspaceId true "c:/work/shop" None)

[<Fact>]
let ``a symlinked spelling of the root gives the same canonical path and workspace id`` () =
    let real = Path.Combine(Path.GetTempPath(), "ws-real-" + Guid.NewGuid().ToString("N"))
    let link = Path.Combine(Path.GetTempPath(), "ws-link-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(Path.Combine(real, "src")) |> ignore
    try
        Directory.CreateSymbolicLink(link, real) |> ignore
        let ci = caseInsensitiveFs ()
        Assert.Equal(normalizeRoot ci (canonicalPath real), normalizeRoot ci (canonicalPath link))
        Assert.Equal(workspaceId ci (canonicalPath real) None, workspaceId ci (canonicalPath link) None)
        // a path below the link, and one that does not exist yet, resolve through the link too
        Assert.Equal(normalizeRoot ci (canonicalPath (Path.Combine(real, "src", "new.fs"))), normalizeRoot ci (canonicalPath (Path.Combine(link, "src", "new.fs"))))
    finally
        (try Directory.Delete(link) with _ -> ())
        Directory.Delete(real, true)

[<Fact>]
let ``a path hit compares canonical forms`` () =
    // /alias/shop-api is a symlinked spelling of the root: not another repository
    let f =
        { baseFacts with
            Canon = (fun (p: string) -> p.Replace("/alias/", "/work/"))
            RepoRootOf = (fun (p: string) -> if p.StartsWith("/alias/shop-api") then Some "/alias/shop-api" else None) }
    Assert.Empty(check f "edit /alias/shop-api/src/a.cs")

[<Fact>]
let ``card is compact and capped`` () =
    let card =
        { Name = "shop-api"; Root = root; Remote = Some "acme/shop-api"; Id = "0123456789abcdef"; Packs = [ "dotnet-minimal" ]
          Sessions = [ { Id = "20261117-fix-login"; Tickets = [ "task-7" ] } ] }
    let text = renderCard card
    Assert.Contains("workspace: shop-api (id 0123456789abcdef)", text)
    Assert.Contains("sessions: 20261117-fix-login [task-7]", text)
    let many = { card with Sessions = [ for i in 1..60 -> { Id = $"2026111{i % 10}-session-{i}"; Tickets = [ $"task-{i}" ] } ] }
    let big = renderCard many
    Assert.True(big.Length <= cardCapChars, $"length {big.Length}")
    Assert.Contains("more)", big)

[<Fact>]
let ``notice text starts with WRONG-WORKSPACE? and names the confirm command`` () =
    let t = noticeText "shop-api" root [ { Kind = "ticket"; Token = "task-42"; Why = "x" } ]
    Assert.StartsWith("WRONG-WORKSPACE?", t)
    Assert.Contains("agentic-tool workspace confirm", t)
    Assert.Contains("ask the human", t)

[<Fact>]
let ``notice round trip: write, pending, confirm clears it and records the event`` () =
    let dir = Path.Combine(Path.GetTempPath(), "ws-" + Guid.NewGuid().ToString("N"))
    let sdir = Path.Combine(dir, "_code_agent", "s1")
    Directory.CreateDirectory(sdir) |> ignore
    File.WriteAllText(Path.Combine(sdir, "state.json"), "{\"status\":\"in_progress\"}")
    try
        Assert.False(noticePending dir)
        writeNotice dir DateTime.UtcNow [ { Kind = "ticket"; Token = "task-42"; Why = "x" } ]
        Assert.True(noticePending dir)
        Assert.Contains("agentic-tool workspace confirm", (pendingMessage dir).Value)
        let out = confirm dir (Some "it is ours") DateTime.UtcNow
        Assert.Contains("confirmed (task-42)", out)
        Assert.False(noticePending dir)
        let events = File.ReadAllText(Path.Combine(sdir, "events.jsonl"))
        Assert.Contains("\"workspace_confirmed\"", events)
        Assert.Contains("it is ours", events)
        Assert.Contains("task-42", File.ReadAllText(confirmedPath dir))
        Assert.Contains("no wrong-workspace notice", confirm dir None DateTime.UtcNow)
    finally
        Directory.Delete(dir, true)
