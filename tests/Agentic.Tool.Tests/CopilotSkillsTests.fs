module Agentic.Tool.Tests.CopilotSkillsTests

// 008 T012: `sync-to-host.ps1` projects the skills of `.agents/skills/` into `.github/skills/` for the copilot host.
// The folder is shared with Spec Kit's `speckit-*` skills and the user's own skills. These tests run the real script
// with pwsh (skipped, with a note, when pwsh is not installed).

open System
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.TestHelpers

let private checkout () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "checkout root not found"
        elif File.Exists(Path.Combine(d.FullName, "scripts", "sync-to-host.ps1")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

let private write (root: string) (rel: string) (text: string) =
    let p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))
    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
    File.WriteAllText(p, text)

let private read (root: string) (rel: string) =
    File.ReadAllText(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))).Replace("\r\n", "\n")

let private exists (root: string) (rel: string) = Directory.Exists(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)))

let private isLinkAt (root: string) (rel: string) = PathSafety.isLink (Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)))

/// A scratch project with two catalog skills in `.agents/skills/`, one Spec Kit skill and one user skill in `.github/skills/`.
let private withProject (body: string -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "reins-copilot-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore
    try
        // The sync resolves real paths: use the canonical form (macOS /var -> /private/var).
        let root = (DirectoryInfo(root)).ResolveLinkTarget(true) |> Option.ofObj |> Option.map (fun t -> t.FullName) |> Option.defaultValue root
        write root ".agents/skills/pipeline-setup/SKILL.md" "---\nname: pipeline-setup\n---\nsetup\n"
        write root ".agents/skills/checkpoint/SKILL.md" "---\nname: checkpoint\n---\ncheckpoint\n"
        write root ".github/skills/speckit-plan/SKILL.md" "speckit plan\n"
        write root ".github/skills/mine/SKILL.md" "my own skill\n"
        body root
    finally
        deleteTree root

/// Runs sync-to-host.ps1 for the copilot host; `noLinks` simulates a machine that cannot create links (REINS_NO_LINKS).
let private syncHost (host: string) (root: string) (noLinks: bool) : string =
    match Tools.resolveExecutable "pwsh" with
    | None -> failwith "pwsh missing"
    | Some pwsh ->
        let script = Path.Combine(checkout (), "scripts", "sync-to-host.ps1")
        let env = if noLinks then "$env:REINS_NO_LINKS='1'; " else "$env:REINS_NO_LINKS=''; "
        let cmd = env + "& '" + script.Replace("'", "''") + "' -Target '" + root.Replace("'", "''") + "' -AgentHost " + host + "; exit $LASTEXITCODE"
        let r = Tools.runArgv pwsh [ "-NoProfile"; "-NonInteractive"; "-Command"; cmd ] root 120000
        Assert.True((r.ExitCode = Some 0), $"sync failed: {r.Output}")
        r.Output

let private sync = syncHost "copilot"

let private whenPwsh (body: unit -> unit) =
    match Tools.resolveExecutable "pwsh" with
    | None -> Console.Error.WriteLine("SKIP copilot sync test: pwsh is not installed")
    | Some _ -> body ()

[<Fact>]
let ``copilot sync puts pipeline-setup under .github/skills`` () =
    whenPwsh (fun () ->
        withProject (fun root ->
            sync root false |> ignore
            Assert.True(File.Exists(Path.Combine(root, ".github", "skills", "pipeline-setup", "SKILL.md")))
            Assert.Contains("name: pipeline-setup", read root ".github/skills/pipeline-setup/SKILL.md")
            Assert.True(isLinkAt root ".github/skills/pipeline-setup", "a relative link where links work")
            Assert.True(File.Exists(Path.Combine(root, ".agents", "host-projection.json")))
            // Only the skills kind is projected: no .github/agents or .github/rules is made.
            Assert.False(exists root ".github/agents")
            Assert.False(exists root ".github/rules")))

[<Fact>]
let ``a speckit folder and a user folder stay untouched`` () =
    whenPwsh (fun () ->
        withProject (fun root ->
            // A catalog source that starts with speckit- is never projected over Spec Kit's names.
            write root ".agents/skills/speckit-plan/SKILL.md" "catalog impostor\n"
            // A user folder with the name of a catalog skill (and different content) is kept, not replaced.
            write root ".github/skills/checkpoint/SKILL.md" "user checkpoint\n"
            let out = sync root false
            sync root false |> ignore
            Assert.Equal("speckit plan\n", read root ".github/skills/speckit-plan/SKILL.md")
            Assert.False(isLinkAt root ".github/skills/speckit-plan")
            Assert.Equal("my own skill\n", read root ".github/skills/mine/SKILL.md")
            Assert.Equal("user checkpoint\n", read root ".github/skills/checkpoint/SKILL.md")
            Assert.False(isLinkAt root ".github/skills/checkpoint")
            Assert.Contains("kept host copy", out)
            // Not recorded: update never removes them later.
            let record = read root ".agents/host-projection.json"
            Assert.DoesNotContain("checkpoint", record)
            Assert.DoesNotContain("speckit-plan", record)
            Assert.DoesNotContain("mine", record)))

[<Fact>]
let ``update is idempotent and removes a stale projected skill, never a user one`` () =
    whenPwsh (fun () ->
        withProject (fun root ->
            sync root false |> ignore
            let record1 = read root ".agents/host-projection.json"
            let out2 = sync root false
            Assert.Contains("linked=0 unchanged=2", out2)
            Assert.Equal(record1, read root ".agents/host-projection.json")
            // The skill leaves the catalog: its projection goes, the user's and Spec Kit's folders stay.
            deleteTree (Path.Combine(root, ".agents", "skills", "checkpoint"))
            sync root false |> ignore
            Assert.False(exists root ".github/skills/checkpoint")
            Assert.False(isLinkAt root ".github/skills/checkpoint")
            Assert.True(isLinkAt root ".github/skills/pipeline-setup")
            Assert.DoesNotContain("checkpoint", read root ".agents/host-projection.json")
            Assert.Equal("my own skill\n", read root ".github/skills/mine/SKILL.md")
            Assert.Equal("speckit plan\n", read root ".github/skills/speckit-plan/SKILL.md")))

[<Fact>]
let ``the copy fallback projects, refreshes and removes copies when links are unavailable`` () =
    whenPwsh (fun () ->
        withProject (fun root ->
            sync root true |> ignore
            Assert.False(isLinkAt root ".github/skills/pipeline-setup")
            Assert.Contains("name: pipeline-setup", read root ".github/skills/pipeline-setup/SKILL.md")
            Assert.Contains("\"mode\": \"copy\"", read root ".agents/host-projection.json")
            // Idempotent: a second run changes nothing a reader can see.
            sync root true |> ignore
            Assert.Contains("name: pipeline-setup", read root ".github/skills/pipeline-setup/SKILL.md")
            // update refreshes a copy when the source changed.
            write root ".agents/skills/pipeline-setup/SKILL.md" "---\nname: pipeline-setup\n---\nsetup v2\n"
            sync root true |> ignore
            Assert.Contains("setup v2", read root ".github/skills/pipeline-setup/SKILL.md")
            // A copy the user edited is kept (not overwritten, not removed).
            write root ".github/skills/checkpoint/SKILL.md" "edited by the user\n"
            deleteTree (Path.Combine(root, ".agents", "skills", "checkpoint"))
            sync root true |> ignore
            Assert.Equal("edited by the user\n", read root ".github/skills/checkpoint/SKILL.md")
            // An untouched copy of a skill that left the catalog is removed.
            deleteTree (Path.Combine(root, ".agents", "skills", "pipeline-setup"))
            sync root true |> ignore
            Assert.False(exists root ".github/skills/pipeline-setup")
            Assert.Equal("my own skill\n", read root ".github/skills/mine/SKILL.md")
            Assert.Equal("speckit plan\n", read root ".github/skills/speckit-plan/SKILL.md")))

[<Fact>]
let ``agent edits of .github/skills stay guarded and verify scans the folder`` () =
    Assert.Equal(Some ".github/skills/", Hooks.guardedArea ".github/skills/pipeline-setup/SKILL.md")
    Assert.Contains(".github/skills", Verify.hostSkillDirs)

[<Fact>]
let ``the sync of a host with a folder of its own raises no error`` () =
    whenPwsh (fun () -> withProject (fun root -> Assert.DoesNotContain("Exception", syncHost "claude" root false)))

/// Runs sync-to-host.ps1 for an arbitrary host; returns exit code and output.
let private syncFor (root: string) (hostName: string) : int option * string =
    match Tools.resolveExecutable "pwsh" with
    | None -> failwith "pwsh missing"
    | Some pwsh ->
        let script = Path.Combine(checkout (), "scripts", "sync-to-host.ps1")
        let cmd = "& '" + script.Replace("'", "''") + "' -Target '" + root.Replace("'", "''") + "' -AgentHost " + hostName + "; exit $LASTEXITCODE"
        let r = Tools.runArgv pwsh [ "-NoProfile"; "-NonInteractive"; "-Command"; cmd ] root 120000
        r.ExitCode, r.Output

// First end-to-end run (014 E2 tails): a host layout without a `shared` key (every host but copilot) made the script read a missing
// hashtable key under StrictMode: "PropertyNotFoundException ... 'shared'" three times per host on every install and update.
[<Fact>]
let ``claude sync runs without a PropertyNotFoundException for the shared key`` () =
    whenPwsh (fun () ->
        withProject (fun root ->
            let code, out = syncFor root "claude"
            Assert.Equal(Some 0, code)
            Assert.DoesNotContain("PropertyNotFoundException", out)
            Assert.DoesNotContain("'shared'", out)
            Assert.Contains("sync complete (claude)", out)
            Assert.True(isLinkAt root ".claude/skills/checkpoint" || File.Exists(Path.Combine(root, ".claude", "skills", "checkpoint", "SKILL.md")))))
