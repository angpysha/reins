module Agentic.Tool.Tests.SkillsCliTests

open System
open System.IO
open Xunit
open Agentic.Tool
open Agentic.Tool.SkillMeta

// ---------------------------------------------------------------------------
// Fixtures: a synthetic catalog (one catalog skill) and an empty project; apply is a counting stub.
// ---------------------------------------------------------------------------

type private Fx =
    { Root: string
      Catalog: string
      Project: string
      Out: ResizeArray<string>
      Err: ResizeArray<string>
      ApplyCalls: int ref }

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private skillMd (name: string) (description: string) (extra: string) =
    let desc = if description = "" then "" else $"description: {description}\n"
    $"---\nname: {name}\n{desc}{extra}---\n# {name}\nBody.\n"

let private withFx (f: Fx -> unit) =
    let root = Path.Combine(Path.GetTempPath(), "agentic-skillscli-" + Guid.NewGuid().ToString("N"))
    try
        let catalog = Path.Combine(root, "catalog")
        write
            (Path.Combine(catalog, "core", "skills.yml"))
            "version: 1\nskills:\n  - { name: catskill, class: run_only, roles: [implement] }\n"
        write (Path.Combine(catalog, "core", "skills", "catskill", "SKILL.md")) (skillMd "catskill" "A catalog skill for tests" "")
        write (Path.Combine(catalog, "core", "skills", "undeclared", "SKILL.md")) (skillMd "undeclared" "A folder not in skills.yml" "")
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        f
            { Root = root
              Catalog = catalog
              Project = project
              Out = ResizeArray()
              Err = ResizeArray()
              ApplyCalls = ref 0 }
    finally
        try Directory.Delete(root, true) with _ -> ()

let private noTerminal: Vendored.Terminal = { Interactive = false; ReadLine = fun () -> None }

let private typing (answers: string list) : Vendored.Terminal =
    let queue = Collections.Generic.Queue<string>(answers)
    { Interactive = true
      ReadLine = fun () -> if queue.Count > 0 then Some(queue.Dequeue()) else None }

let private ctx (fx: Fx) (term: Vendored.Terminal) : SkillsCli.Ctx =
    { Target = fx.Project
      Catalog = fx.Catalog
      Term = term
      RunApply = fun () -> fx.ApplyCalls.Value <- fx.ApplyCalls.Value + 1; 0
      Out = fx.Out.Add
      Err = fx.Err.Add }

/// A skill folder outside the project to add.
let private makeSkill (fx: Fx) (name: string) (md: string) =
    let dir = Path.Combine(fx.Root, "mine", name)
    write (Path.Combine(dir, "SKILL.md")) md
    write (Path.Combine(dir, "scripts", "run.sh")) "echo hi\n"
    dir

let private entries (fx: Fx) =
    SkillMeta.load fx.Catalog (Some fx.Project) [] Roles.vocabulary |> fst

let private projectEntry (fx: Fx) (name: string) =
    entries fx |> List.tryFind (fun e -> e.Name = name && e.Layer = "project")

let private errText (fx: Fx) = String.Join("\n", fx.Err)

let private custom (fx: Fx) = Path.Combine(fx.Project, ".agents", "custom")

[<Fact>]
let ``add with roles copies the folder, writes the binding and runs apply`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "my-skill" (skillMd "my-skill" "Does my thing" "")
        let before = Placement.hashFiles dir
        let code = SkillsCli.add (ctx fx noTerminal) [ dir; "--roles"; "implement,test" ]
        Assert.Equal(0, code)
        Assert.Equal(1, fx.ApplyCalls.Value)
        Assert.True((before = Placement.hashFiles (Path.Combine(custom fx, "skills", "my-skill"))))
        Assert.True((before = Placement.hashFiles dir))
        match projectEntry fx "my-skill" with
        | Some e ->
            Assert.Equal(classRunOnly, e.Class)
            Assert.Equal(RoleList [ "implement"; "test" ], e.Roles)
        | None -> failwith "binding not read back"
        Assert.Contains("est. tokens", String.Join("\n", fx.Out)))

[<Fact>]
let ``add with all-roles stores the wildcard`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "wide" (skillMd "wide" "Serves every role" "")
        Assert.Equal(0, SkillsCli.add (ctx fx noTerminal) [ dir; "--all-roles" ])
        Assert.Contains("roles: \"*\"", File.ReadAllText(Path.Combine(custom fx, "skills.yml")))
        Assert.Equal(AllRoles, (projectEntry fx "wide").Value.Roles))

[<Fact>]
let ``add without a terminal and without flags exits 1 and prints the flags`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "my-skill" (skillMd "my-skill" "Does my thing" "")
        let code = SkillsCli.add (ctx fx noTerminal) [ dir ]
        Assert.Equal(1, code)
        Assert.Contains("--all-roles", errText fx)
        Assert.Contains("--roles a,b", errText fx)
        Assert.False(Directory.Exists(custom fx))
        Assert.Equal(0, fx.ApplyCalls.Value))

[<Fact>]
let ``add in a terminal asks for the roles`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "ask-me" (skillMd "ask-me" "Interactive binding" "")
        let code = SkillsCli.add (ctx fx (typing [ "implement, test" ])) [ dir ]
        Assert.Equal(0, code)
        Assert.Contains("  implement", fx.Out)
        Assert.Equal(RoleList [ "implement"; "test" ], (projectEntry fx "ask-me").Value.Roles)
        let dir2 = makeSkill fx "ask-all" (skillMd "ask-all" "Interactive all roles" "")
        Assert.Equal(0, SkillsCli.add (ctx fx (typing [ "all" ])) [ dir2 ])
        Assert.Equal(AllRoles, (projectEntry fx "ask-all").Value.Roles))

[<Fact>]
let ``add in a terminal with an empty or unknown answer refuses`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "ask-me" (skillMd "ask-me" "Interactive binding" "")
        Assert.Equal(1, SkillsCli.add (ctx fx (typing [ "" ])) [ dir ])
        Assert.Equal(1, SkillsCli.add (ctx fx (typing [ "wizard" ])) [ dir ])
        Assert.True((projectEntry fx "ask-me").IsNone)
        Assert.False(Directory.Exists(Path.Combine(custom fx, "skills", "ask-me"))))

[<Fact>]
let ``add refuses a name that collides with a catalog skill or folder`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "catskill" (skillMd "catskill" "Shadows the catalog" "")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--all-roles" ])
        Assert.Contains("catalog", errText fx)
        let dir2 = makeSkill fx "undeclared" (skillMd "undeclared" "Shadows a catalog folder" "")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir2; "--all-roles" ])
        Assert.False(Directory.Exists(custom fx))
        Assert.Equal(0, fx.ApplyCalls.Value))

[<Fact>]
let ``add twice with the same name refuses the second`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "once" (skillMd "once" "Added once only" "")
        Assert.Equal(0, SkillsCli.add (ctx fx noTerminal) [ dir; "--all-roles" ])
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--all-roles" ]))

[<Fact>]
let ``add refuses a skill without description or name`` () =
    withFx (fun fx ->
        let noDesc = makeSkill fx "nodesc" (skillMd "nodesc" "" "")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ noDesc; "--all-roles" ])
        Assert.Contains("no description", errText fx)
        let noName = makeSkill fx "noname" "---\ndescription: has none\n---\nBody\n"
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ noName; "--all-roles" ])
        Assert.Contains("no name", errText fx)
        let noFile = Path.Combine(fx.Root, "empty")
        Directory.CreateDirectory noFile |> ignore
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ noFile; "--all-roles" ]))

[<Fact>]
let ``add refuses an unknown role and an unknown class`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "my-skill" (skillMd "my-skill" "Does my thing" "")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--roles"; "implement,wizard" ])
        Assert.Contains("unknown role 'wizard'", errText fx)
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--class"; "both"; "--all-roles" ])
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--all-roles"; "--roles"; "test" ]))

[<Fact>]
let ``add of a user_command skill refuses role flags`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "cmd" (skillMd "cmd" "A host command" "disable-model-invocation: true\n")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--class"; "user_command"; "--roles"; "implement" ])
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--class"; "user_command"; "--all-roles" ])
        Assert.False(Directory.Exists(custom fx)))

[<Fact>]
let ``add of a user_command skill on a claude host needs the marker`` () =
    withFx (fun fx ->
        Directory.CreateDirectory(Path.Combine(fx.Project, ".claude")) |> ignore
        let dir = makeSkill fx "cmd" (skillMd "cmd" "A host command" "")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--class"; "user_command" ])
        Assert.Contains("disable-model-invocation: true", errText fx)
        Assert.False(Directory.Exists(custom fx))
        let ok = makeSkill fx "cmd2" (skillMd "cmd2" "A marked host command" "disable-model-invocation: true\n")
        Assert.Equal(0, SkillsCli.add (ctx fx noTerminal) [ ok; "--class"; "user_command" ])
        let e = (projectEntry fx "cmd2").Value
        Assert.Equal(classUserCommand, e.Class)
        Assert.Equal(RoleList [], e.Roles)
        Assert.True(File.Exists(Path.Combine(fx.Project, ".agents", "skills", "cmd2", "SKILL.md"))))

[<Fact>]
let ``add of a user_command skill refuses applies_to (D8)`` () =
    withFx (fun fx ->
        let dir = makeSkill fx "cmdmod" (skillMd "cmdmod" "A host command with a module key" "applies_to: [implement]\n")
        Assert.Equal(1, SkillsCli.add (ctx fx noTerminal) [ dir; "--class"; "user_command" ])
        Assert.Contains("applies_to", errText fx)
        Assert.False(Directory.Exists(custom fx))
        Assert.Equal(0, fx.ApplyCalls.Value))

[<Fact>]
let ``add warns above the token limit but still adds`` () =
    withFx (fun fx ->
        let big = skillMd "big" "A very long skill" "" + String('x', 4 * SkillsCli.skillTokenWarnLimit + 100)
        let dir = makeSkill fx "big" big
        Assert.Equal(0, SkillsCli.add (ctx fx noTerminal) [ dir; "--all-roles" ])
        Assert.Contains(fx.Err, fun l -> l.StartsWith "WARN" && l.Contains "est. tokens")
        let small = makeSkill fx "small" (skillMd "small" "A short skill" "")
        let before = fx.Err.Count
        Assert.Equal(0, SkillsCli.add (ctx fx noTerminal) [ small; "--all-roles" ])
        Assert.Equal(before, fx.Err.Count))

// ---------------------------------------------------------------------------
// T087: bind, remove, list
// ---------------------------------------------------------------------------

let private added (fx: Fx) (name: string) (flags: string list) =
    let marker = if List.contains "user_command" flags then "disable-model-invocation: true\n" else ""
    let dir = makeSkill fx name (skillMd name $"Skill {name} for tests" marker)
    Assert.Equal(0, SkillsCli.add (ctx fx noTerminal) (dir :: flags))
    fx.ApplyCalls.Value <- 0

[<Fact>]
let ``bind rewrites the binding keeps the other entries and runs apply`` () =
    withFx (fun fx ->
        added fx "one" [ "--all-roles" ]
        added fx "two" [ "--roles"; "test" ]
        Assert.Equal(0, SkillsCli.bind (ctx fx noTerminal) [ "one"; "--roles"; "implement,test" ])
        Assert.Equal(1, fx.ApplyCalls.Value)
        Assert.Equal(RoleList [ "implement"; "test" ], (projectEntry fx "one").Value.Roles)
        Assert.Equal(RoleList [ "test" ], (projectEntry fx "two").Value.Roles)
        Assert.Equal(0, SkillsCli.bind (ctx fx noTerminal) [ "two"; "--all-roles" ])
        Assert.Equal(AllRoles, (projectEntry fx "two").Value.Roles))

[<Fact>]
let ``bind refuses unknown skill role catalog skill user_command and missing flags`` () =
    withFx (fun fx ->
        added fx "one" [ "--all-roles" ]
        added fx "cmd" [ "--class"; "user_command" ]
        Assert.Equal(1, SkillsCli.bind (ctx fx noTerminal) [ "nope"; "--all-roles" ])
        Assert.Equal(1, SkillsCli.bind (ctx fx noTerminal) [ "one"; "--roles"; "wizard" ])
        Assert.Equal(1, SkillsCli.bind (ctx fx noTerminal) [ "catskill"; "--all-roles" ])
        Assert.Equal(1, SkillsCli.bind (ctx fx noTerminal) [ "cmd"; "--all-roles" ])
        Assert.Equal(1, SkillsCli.bind (ctx fx noTerminal) [ "one" ])
        Assert.Contains("--all-roles", errText fx)
        Assert.Equal(AllRoles, (projectEntry fx "one").Value.Roles)
        Assert.Equal(0, fx.ApplyCalls.Value))

[<Fact>]
let ``remove drops the binding and keeps the source unless delete-source`` () =
    withFx (fun fx ->
        added fx "one" [ "--all-roles" ]
        added fx "two" [ "--all-roles" ]
        let one = Path.Combine(custom fx, "skills", "one")
        let two = Path.Combine(custom fx, "skills", "two")
        Assert.Equal(0, SkillsCli.remove (ctx fx noTerminal) [ "one" ])
        Assert.True((projectEntry fx "one").IsNone)
        Assert.True(Directory.Exists one)
        Assert.Equal(0, SkillsCli.remove (ctx fx noTerminal) [ "two"; "--delete-source" ])
        Assert.False(Directory.Exists two)
        Assert.Equal(2, fx.ApplyCalls.Value)
        Assert.Equal(1, SkillsCli.remove (ctx fx noTerminal) [ "catskill" ])
        Assert.Equal(1, SkillsCli.remove (ctx fx noTerminal) [ "ghost" ]))

[<Fact>]
let ``remove of a user_command skill deletes its host copy`` () =
    withFx (fun fx ->
        added fx "cmd" [ "--class"; "user_command" ]
        let host = Path.Combine(fx.Project, ".agents", "skills", "cmd")
        Assert.True(Directory.Exists host)
        Assert.Equal(0, SkillsCli.remove (ctx fx noTerminal) [ "cmd" ])
        Assert.False(Directory.Exists host)
        Assert.True(Directory.Exists(Path.Combine(custom fx, "skills", "cmd"))))

[<Fact>]
let ``list shows layer class roles and location with dash for user_command`` () =
    withFx (fun fx ->
        added fx "mine" [ "--roles"; "implement,test" ]
        added fx "cmd" [ "--class"; "user_command" ]
        // The lock says which agent folders hold copies (written by apply in real use).
        let item agent : Placement.Item =
            { Agent = agent; Kind = Placement.kindSkill; Name = "mine"; Layer = "project"; Source = "x"; Files = Map.empty; SourceDir = "" }
        Placement.writeLock (Placement.lockPath fx.Project) { Entries = [ item "tester"; item "developer" ] } |> ignore
        let rows = SkillsCli.rows (ctx fx noTerminal)
        let find n = rows |> List.find (fun r -> r.Name = n)
        let check (r: SkillsCli.Row) (layer: string) (cls: string) (roles: string) (location: string) =
            Assert.Equal<string list>([ layer; cls; roles; location ], [ r.Layer; r.Class; r.Roles; r.Location ])
        check (find "mine") "project" "run_only" "implement,test" "developer,tester"
        check (find "cmd") "project" "user_command" "-" "host"
        check (find "catskill") "catalog" "run_only" "implement" "-"
        fx.Out.Clear()
        Assert.Equal(0, SkillsCli.list (ctx fx noTerminal) [])
        Assert.Contains(fx.Out, fun l -> l.StartsWith "NAME" && l.Contains "LOCATION")
        Assert.Contains(fx.Out, fun l -> l.StartsWith "cmd" && l.Contains "user_command  -" && l.EndsWith "host")
        fx.Out.Clear()
        Assert.Equal(0, SkillsCli.list (ctx fx noTerminal) [ "--json" ])
        let json = System.Text.Json.Nodes.JsonNode.Parse(String.Join("\n", fx.Out)) :?> System.Text.Json.Nodes.JsonArray
        Assert.Equal(3, json.Count))

[<Fact>]
let ``runWith dispatches verbs refuses a bare yes and prints usage for an unknown verb`` () =
    withFx (fun fx ->
        let err = ResizeArray<string>()
        let run (args: string list) =
            SkillsCli.runWith noTerminal (fun _ _ -> 0) ignore err.Add (fun _ -> fx.Catalog) DateTimeOffset.UtcNow ([ "--target"; fx.Project ] @ args)
        Assert.Equal(0, run [ "list" ])
        Assert.Equal(1, run [ "update"; "src"; "--yes" ])
        Assert.Contains(err, fun l -> l.Contains "no --yes")
        Assert.Equal(1, run [ "frobnicate" ])
        Assert.Equal(1, run [])
        Assert.Equal(1, run [ "outdated" ]))
