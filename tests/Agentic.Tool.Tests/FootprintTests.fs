module Agentic.Tool.Tests.FootprintTests

open System
open System.IO
open Xunit
open Agentic.Tool.Footprint

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private withDir (f: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-footprint-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    try f dir finally (try Directory.Delete(dir, true) with _ -> ())

let private caps: Caps =
    { KernelAgent = "coordinator"
      KernelCap = 190
      AgentCap = 150
      Exempt = []
      BaselineLines = 637
      BaselineFiles = []
      AlwaysCapBytes = Some 15600
      AlwaysBaselineBytes = Some 15600 }

let private rule (always: bool) (body: string) =
    let flag = if always then "true" else "false"
    "---\ndescription: r\nalwaysApply: " + flag + "\n---\n" + body + "\n"

let private skill (desc: string) = "---\nname: s\ndescription: " + desc + "\n---\nBody that is never counted.\n"

[<Fact>]
let ``always-loaded bytes: always-apply rules whole, skills by description only`` () =
    let r1 = rule true "aaaa"
    let r2 = rule true "bbbbbbbb"
    let r3 = rule false "never counted"
    let skills = [ skill "one"; skill "two words"; skill "three" ]
    let expected = int64 (r1.Length + r2.Length + "one".Length + "two words".Length + "three".Length)
    Assert.Equal(expected, alwaysLoadedBytes [ r1; r2; r3 ] skills)
    Assert.Equal(0L, alwaysLoadedBytes [] [])

[<Fact>]
let ``always-loaded row reads installed rules and skills and carries the cap`` () =
    withDir (fun dir ->
        write (Path.Combine(dir, ".agents", "rules", "a.mdc")) (rule true "aaaa")
        write (Path.Combine(dir, ".agents", "rules", "b.mdc")) (rule true "bbbbbbbb")
        write (Path.Combine(dir, ".agents", "rules", "c.mdc")) (rule false "cc")
        for n, d in [ "s1", "one"; "s2", "two words"; "s3", "three" ] do
            write (Path.Combine(dir, ".agents", "skills", n, "SKILL.md")) (skill d)
        let row = alwaysLoadedRow caps dir
        let expected = int64 ((rule true "aaaa").Length + (rule true "bbbbbbbb").Length + 3 + 9 + 5)
        Assert.Equal(AlwaysLoaded, row.Kind)
        Assert.Equal(expected, row.Bytes)
        Assert.Equal(Some 15600, row.CapBytes)
        Assert.False(isOverBytes row)
        Assert.False(isOver row) // V15 stays line-based
        Assert.True(isOverBytes { row with CapBytes = Some 10 })
        Assert.Equal("always_loaded", kindName row.Kind))

[<Fact>]
let ``module index rows come from each agent folder`` () =
    withDir (fun dir ->
        write (Path.Combine(dir, ".agents", "agents", "developer", "modules", "INDEX.md")) "# idx\n- a\n"
        write (Path.Combine(dir, ".agents", "agents", "architect", "modules", "INDEX.md")) "# idx\n"
        write (Path.Combine(dir, ".agents", "agents", "tester", "skills", "x", "SKILL.md")) "x" // no index: no row
        write (Path.Combine(dir, ".agents", "modules", "old.md")) "legacy path is ignored"
        let rows = moduleIndexRows dir
        Assert.Equal<string list>([ "architect"; "developer" ], rows |> List.map (fun r -> r.Name))
        Assert.All(rows, fun r -> Assert.Equal(ModuleIndex, r.Kind))
        Assert.Equal(".agents/agents/developer/modules/INDEX.md", (rows |> List.find (fun r -> r.Name = "developer")).Path))

[<Fact>]
let ``real footprint.yml loads with the always-loaded block`` () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "catalog root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "footprint.yml")) then d.FullName
        else up d.Parent
    match loadCaps (up (DirectoryInfo(AppContext.BaseDirectory))) with
    | Ok c ->
        Assert.Equal(Some 15600, c.AlwaysCapBytes)
        Assert.Equal(Some 15600, c.AlwaysBaselineBytes)
    | Error e -> failwith e
