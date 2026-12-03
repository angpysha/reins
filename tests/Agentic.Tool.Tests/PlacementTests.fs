module Agentic.Tool.Tests.PlacementTests

open System
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.Placement

let private agent (name: string) (layer: Lanes.Layer) (roles: string list) : Roles.Agent =
    { Name = name
      Layer = layer
      SourcePath = $"/c/{name}.md"
      Path = $".agents/agents/{name}.md"
      Roles = Some roles }

let private resolution (pairs: (string * Roles.Agent) list) : Roles.Resolution =
    { Roles = pairs
      Agents = pairs |> List.map snd |> List.distinct
      Errors = [] }

let private skill (name: string) (cls: string) (roles: SkillMeta.RoleBinding) : SkillMeta.SkillEntry =
    { Name = name
      Layer = "catalog"
      Class = cls
      Roles = roles
      AppliesTo = []
      SourceDir = $"/cat/core/skills/{name}"
      Support = false
      Apply = true
      StableScripts = false
      UsedBy = []
      Description = "" }

let private runOnly name roles = skill name "run_only" (SkillMeta.RoleList roles)

let private moduleEntry (name: string) (appliesTo: string list) : SkillMeta.SkillEntry =
    { skill name "run_only" (SkillMeta.RoleList appliesTo) with
        AppliesTo = appliesTo
        Description = "A module for tests, long enough." }

/// Every source dir holds `SKILL.md` with a hash derived from the dir name.
let private hashDir (dir: string) : Map<string, string> = Map.ofList [ "SKILL.md", "h:" + dir ]

let private dev = agent "developer" Lanes.Core [ "implement" ]
let private tester = agent "tester" Lanes.Core [ "test" ]

let private sampleResolution =
    resolution [ "implement", dev; "review", dev; "test", tester ]

let private paths (items: Item list) =
    items |> List.collect (fun it -> it.Files |> Map.toList |> List.map (fun (rel, _) -> filePath it rel))

let private diskOf (items: Item list) : Map<string, string> =
    [ for it in items do
          for KeyValue(rel, h) in it.Files do
              yield filePath it rel, h ]
    |> Map.ofList

let private lockOf (items: Item list) = (nextLock items [])

[<Fact>]
let ``two agents with an overlapping set each get the shared skill`` () =
    let entries =
        [ runOnly "openapi-contract" [ "implement"; "test" ]
          runOnly "only-test" [ "test" ]
          runOnly "unbound" [ "docs" ]
          skill "host-skill" "user_command" (SkillMeta.RoleList [])
          moduleEntry "mod-impl" [ "implement"; "review" ]
          moduleEntry "mod-test" [ "test" ] ]
    let items = expected "/cat" entries sampleResolution hashDir
    Assert.Equal<string list>(
        [ "developer/modules/mod-impl/SKILL.md"; "developer/skills/openapi-contract/SKILL.md"
          "tester/modules/mod-test/SKILL.md"; "tester/skills/only-test/SKILL.md"; "tester/skills/openapi-contract/SKILL.md" ]
        |> List.sort,
        paths items |> List.sort
    )
    let shared = items |> List.filter (fun i -> i.Name = "openapi-contract")
    Assert.Equal(2, shared.Length)
    Assert.Equal(shared[0].Files, shared[1].Files)
    Assert.Equal("core/skills/openapi-contract", shared[0].Source)

[<Fact>]
let ``a star skill reaches an agent added later`` () =
    let entries = [ runOnly "everywhere" [ "*" ] ]
    let star = { entries.Head with Roles = SkillMeta.AllRoles }
    let first = expected "/cat" [ star ] sampleResolution hashDir
    Assert.Equal(2, first.Length)
    let writer = agent "tech-writer" Lanes.Core [ "docs" ]
    let later = expected "/cat" [ star ] (resolution (("docs", writer) :: sampleResolution.Roles)) hashDir
    Assert.Equal(3, later.Length)
    Assert.Contains("tech-writer/skills/everywhere/SKILL.md", paths later)
    // the first plan is a prefix of the later one: only the new agent gets copies
    let actions = plan later (lockOf first) (diskOf first)
    Assert.Equal(1, actions.Length)
    match actions.Head with
    | Copy(it, _) -> Assert.Equal("tech-writer", it.Agent)
    | a -> failwithf "unexpected %A" a

[<Fact>]
let ``a project layer winner gets the copies and the shadowed agent is emptied of owned files`` () =
    let entries = [ runOnly "impl-skill" [ "implement" ]; moduleEntry "impl-mod" [ "implement" ] ]
    let before = expected "/cat" entries (resolution [ "implement", dev ]) hashDir
    let flutter = agent "flutter-dev" Lanes.Project [ "implement" ]
    let after = expected "/cat" entries (resolution [ "implement", flutter ]) hashDir
    Assert.All(after, fun i -> Assert.Equal("flutter-dev", i.Agent))
    let actions = plan after (lockOf before) (diskOf before)
    let copies = actions |> List.filter (function Copy _ -> true | _ -> false)
    let removes = actions |> List.choose (function RemoveOwned(p, _) -> Some p | _ -> None)
    Assert.Equal(2, copies.Length)
    Assert.Equal<string list>(paths before |> List.sort, removes |> List.sort)

[<Fact>]
let ``a skill no longer bound is removed`` () =
    let bound = [ runOnly "keep" [ "implement" ]; runOnly "drop" [ "implement" ] ]
    let before = expected "/cat" bound (resolution [ "implement", dev ]) hashDir
    let after = expected "/cat" [ bound.Head ] (resolution [ "implement", dev ]) hashDir
    let actions = plan after (lockOf before) (diskOf before)
    Assert.Equal<Action list>([ RemoveOwned("developer/skills/drop/SKILL.md", false) ], actions)

[<Fact>]
let ``a hand-added file is reported and kept, and not written into the lock`` () =
    let entries = [ runOnly "s" [ "implement" ] ]
    let items = expected "/cat" entries (resolution [ "implement", dev ]) hashDir
    let disk = diskOf items |> Map.add "developer/skills/x/SKILL.md" "mine"
    let actions = plan items (lockOf items) disk
    Assert.Equal<Action list>([ ReportHandAdded "developer/skills/x/SKILL.md" ], actions)
    // a foreign file sitting on an expected path is kept too, and left out of the next lock
    let clash = diskOf items |> Map.add "developer/skills/s/SKILL.md" "foreign"
    let clashActions = plan items emptyLock clash
    Assert.Equal<Action list>([ ReportHandAdded "developer/skills/s/SKILL.md" ], clashActions)
    Assert.Empty((nextLock items clashActions).Entries)
    Assert.Equal(1, (nextLock items actions).Entries.Length)

[<Fact>]
let ``a lock-listed file edited by hand is replaced`` () =
    let items = expected "/cat" [ runOnly "s" [ "implement" ] ] (resolution [ "implement", dev ]) hashDir
    let disk = diskOf items |> Map.add "developer/skills/s/SKILL.md" "edited"
    match plan items (lockOf items) disk with
    | [ Replace(it, "SKILL.md", true) ] -> Assert.Equal("s", it.Name)
    | other -> failwithf "unexpected %A" other
    // source changed, disk equals the lock: quiet update
    let changed = items |> List.map (fun i -> { i with Files = Map.ofList [ "SKILL.md", "new" ] })
    match plan changed (lockOf items) (diskOf items) with
    | [ Replace(_, "SKILL.md", false) ] -> ()
    | other -> failwithf "unexpected %A" other

[<Fact>]
let ``an up-to-date disk plans nothing, also for disabled agents with no owned files`` () =
    let items = expected "/cat" [ runOnly "s" [ "implement" ]; moduleEntry "m" [ "implement" ] ] (resolution [ "implement", dev ]) hashDir
    Assert.Empty(plan items (lockOf items) (diskOf items))
    // the agent is no longer a winner: all its owned files go
    let removed = plan [] (lockOf items) (diskOf items)
    Assert.Equal(2, removed.Length)
    Assert.All(removed, fun a -> Assert.True(match a with RemoveOwned _ -> true | _ -> false))

[<Fact>]
let ``support folder is placed only beside a placed run_only skill that names it in used_by`` () =
    let packSkill = { runOnly "swift" [ "implement" ] with SourceDir = "/cat/packs/p/skills/swift" }
    let other = { runOnly "other" [ "implement" ] with SourceDir = "/cat/packs/p/skills/other" }
    let lib = { runOnly "lib" [] with SourceDir = "/cat/packs/p/skills/lib"; Class = ""; Support = true; UsedBy = [ "swift" ] }
    let foreign = { lib with SourceDir = "/cat/packs/q/skills/lib" }
    let withSkill = expected "/cat" [ packSkill; lib; foreign ] (resolution [ "implement", dev ]) hashDir
    Assert.Equal<string list>(
        [ "developer/skills/lib/SKILL.md"; "developer/skills/swift/SKILL.md" ],
        paths withSkill |> List.sort
    )
    Assert.Equal("packs/p/skills/lib", (withSkill |> List.find (fun i -> i.Kind = kindSupport)).Source)
    // a placed skill of the same pack that does not use it: no support copy (D3)
    let notUser = expected "/cat" [ other; { lib with UsedBy = [ "xcode-build" ] } ] (resolution [ "implement", dev ]) hashDir
    Assert.Equal<string list>([ "developer/skills/other/SKILL.md" ], paths notUser)
    let without = expected "/cat" [ lib ] (resolution [ "implement", dev ]) hashDir
    Assert.Empty without

[<Fact>]
let ``support folder goes to the host directory when a user_command skill uses it`` () =
    let lib = { runOnly "lib" [] with Class = ""; Support = true; UsedBy = [ "xcode-build" ] }
    let uc = skill "xcode-build" "user_command" (SkillMeta.RoleList [])
    let ro = runOnly "swift" [ "implement" ]
    Assert.True(SkillMeta.supportInHost [ lib; uc; ro ] lib)
    Assert.False(SkillMeta.supportInHost [ { lib with UsedBy = [ "swift" ] }; uc; ro ] { lib with UsedBy = [ "swift" ] })

[<Fact>]
let ``apply false skills and shadowed or role-less agents get nothing`` () =
    let off = { runOnly "off" [ "implement" ] with Apply = false }
    Assert.Empty(expected "/cat" [ off ] (resolution [ "implement", dev ]) hashDir)
    // an agent that wins no role (stack-selector with roles: [] or a shadowed core agent) has no entry in Roles
    let items = expected "/cat" [ runOnly "s" [ "implement"; "design" ] ] (resolution [ "implement", dev ]) hashDir
    Assert.Equal<string list>([ "developer" ], items |> List.map (fun i -> i.Agent) |> List.distinct)

let private temp () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-place-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    dir

[<Fact>]
let ``lock round trips with LF text and execute copies, replaces, removes and prunes`` () =
    let root = temp ()
    try
        let src = Path.Combine(root, "src", "s")
        Directory.CreateDirectory(Path.Combine(src, "scripts")) |> ignore
        File.WriteAllText(Path.Combine(src, "SKILL.md"), "skill\n")
        File.WriteAllText(Path.Combine(src, "scripts", "run.ps1"), "run\n")
        let entry = { runOnly "s" [ "implement" ] with SourceDir = src }
        let items = expected root [ entry ] (resolution [ "implement", dev ]) hashFiles
        let agentsDir = Path.Combine(root, ".agents", "agents")
        let actions = plan items emptyLock (scanDisk agentsDir)
        Assert.Equal(2, actions.Length)
        execute agentsDir Map.empty actions
        Assert.Equal("run\n", File.ReadAllText(Path.Combine(agentsDir, "developer", "skills", "s", "scripts", "run.ps1")))
        Assert.Equal(hashFiles src, hashFiles (Path.Combine(agentsDir, "developer", "skills", "s")))
        let lockFile = lockPath root
        Assert.True(writeLock lockFile (nextLock items actions))
        Assert.False(writeLock lockFile (nextLock items actions))
        Assert.DoesNotContain("\r", File.ReadAllText lockFile)
        let lock = readLock lockFile
        Assert.Equal<string list>(
            (items |> List.map (fun i -> i.Name)),
            (lock.Entries |> List.map (fun i -> i.Name))
        )
        Assert.Empty(plan items lock (scanDisk agentsDir))
        // hand-added file survives removal of everything owned
        File.WriteAllText(Path.Combine(agentsDir, "developer", "skills", "s", "mine.md"), "mine")
        let removal = plan [] lock (scanDisk agentsDir)
        execute agentsDir Map.empty removal
        Assert.True(File.Exists(Path.Combine(agentsDir, "developer", "skills", "s", "mine.md")))
        Assert.False(File.Exists(Path.Combine(agentsDir, "developer", "skills", "s", "SKILL.md")))
        Assert.False(Directory.Exists(Path.Combine(agentsDir, "developer", "skills", "s", "scripts")))
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``stable scripts are planned outside the agent folders and owned through the lock`` () =
    let entry = { runOnly "azure" [ "infra" ] with StableScripts = true }
    // the skill has `scripts/` (create-pr.ps1) and `catalog/` (recipes.json); a skill without scripts places nothing
    let hash (d: string) =
        if d.EndsWith("scripts") then Map.ofList [ "create-pr.ps1", "h:" + d ]
        elif d.EndsWith("catalog") then Map.ofList [ "recipes.json", "h:" + d; "samples/a.json", "h2" ]
        else Map.empty
    let items = expectedScripts "/cat" [ entry; runOnly "plain" [ "infra" ] ] hash
    Assert.Equal(2, items.Length)
    Assert.Equal<string list>(
        [ "../scripts/azure/create-pr.ps1"; "../scripts/azure/catalog/recipes.json"; "../scripts/azure/catalog/samples/a.json" ] |> List.sort,
        paths items |> List.sort
    )
    Assert.Equal("core/skills/azure/scripts", items.Head.Source)
    Assert.Equal("core/skills/azure/catalog", items[1].Source)
    // the data copy is read from the skill folder: `<skill>/catalog/recipes.json`
    Assert.Equal("/cat/core/skills/azure", items[1].SourceDir.Replace('\\', '/'))
    Assert.Equal(3, (plan items emptyLock Map.empty).Length)
    let removal = plan [] (lockOf items) (diskOf items)
    Assert.Equal(3, removal.Length)
    Assert.Contains(RemoveOwned("../scripts/azure/create-pr.ps1", false), removal)

[<Fact>]
let ``execute keeps a folder that holds a hand-added file`` () =
    let root = temp ()
    try
        let agentsDir = Path.Combine(root, "agents")
        Directory.CreateDirectory(Path.Combine(agentsDir, "developer", "skills", "s")) |> ignore
        File.WriteAllText(Path.Combine(agentsDir, "developer", "skills", "s", "mine.md"), "mine")
        Directory.CreateDirectory(Path.Combine(agentsDir, "tester", "skills", "t")) |> ignore
        execute agentsDir Map.empty []
        Assert.True(File.Exists(Path.Combine(agentsDir, "developer", "skills", "s", "mine.md")))
        Assert.False(Directory.Exists(Path.Combine(agentsDir, "tester")))
    finally
        Directory.Delete(root, true)
