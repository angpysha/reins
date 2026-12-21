module Agentic.Tool.Tests.SkillMetaTests

open System
open System.IO
open Xunit
open Agentic.Tool

let private vocab =
    [ "requirements"; "design"; "planning"; "implement"; "review"; "test"; "security"; "infra"; "docs"; "owner" ]

let private lines (xs: string list) = String.Join("\n", xs) + "\n"

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let private moduleSkill (name: string) (desc: string) (appliesTo: string) =
    lines [ "---"; $"name: {name}"; $"description: {desc}"; $"applies_to: {appliesTo}"; "---"; "Body" ]

let private plainSkill (name: string) =
    lines [ "---"; $"name: {name}"; "description: A plain skill for tests"; "---"; "Body" ]

let private temp () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-skillmeta-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    dir

let private withCatalog (core: string list) (f: string -> unit) =
    let dir = temp ()
    try
        write (Path.Combine(dir, "core", "skills.yml")) (lines core)
        f dir
    finally
        Directory.Delete(dir, true)

let private hasPrefix (prefix: string) (errors: string list) =
    errors |> List.exists (fun e -> e.StartsWith(prefix, StringComparison.Ordinal))

[<Fact>]
let ``valid two-layer fixture loads with zero errors`` () =
    withCatalog
        [ "skills:"
          "  - name: checkpoint"
          "    class: user_command"
          "  - name: openapi-contract"
          "    class: run_only"
          "    roles: [design, review]"
          "  - name: grilling"
          "    class: user_command"
          "  - name: lib"
          "    support: true"
          "    used_by: [checkpoint]" ]
        (fun dir ->
            write
                (Path.Combine(dir, "core", "vendored.yml"))
                (lines [ "sources:"; "  - id: s"; "    skills:"; "      - name: grilling" ])
            write
                (Path.Combine(dir, "core", "skills", "implement-guide", "SKILL.md"))
                (moduleSkill "implement-guide" "Load when implementing code in this project" "[implement, review]")
            write (Path.Combine(dir, "core", "skills", "checkpoint", "SKILL.md")) (plainSkill "checkpoint")
            write
                (Path.Combine(dir, ".agents", "custom", "skills.yml"))
                (lines [ "skills:"; "  - name: my-skill"; "    class: run_only"; "    roles: \"*\"" ])
            let skills, errors = SkillMeta.load dir (Some dir) [] vocab
            Assert.Empty errors
            let find n = skills |> List.find (fun s -> s.Name = n)
            Assert.Equal("vendored", (find "grilling").Layer)
            Assert.Equal("catalog", (find "checkpoint").Layer)
            Assert.Equal("project", (find "my-skill").Layer)
            Assert.Equal(SkillMeta.AllRoles, (find "my-skill").Roles)
            Assert.Equal(SkillMeta.RoleList [ "design"; "review" ], (find "openapi-contract").Roles)
            Assert.True (find "lib").Support
            let m = find "implement-guide"
            Assert.True(SkillMeta.isModule m)
            Assert.Equal<string list>([ "implement"; "review" ], m.AppliesTo)
            Assert.Equal("run_only", m.Class))

[<Fact>]
let ``skill_class errors: no class, unknown class, two classes`` () =
    withCatalog
        [ "skills:"
          "  - name: a"
          "  - name: b"
          "    class: weird"
          "  - name: c"
          "    class: [run_only, user_command]"
          "    roles: [test]" ]
        (fun dir ->
            let _, errors = SkillMeta.load dir None [] vocab
            Assert.Contains(errors, fun e -> e.StartsWith "skill_class:" && e.Contains "'a'" && e.Contains "no class")
            Assert.Contains(errors, fun e -> e.StartsWith "skill_class:" && e.Contains "'b'" && e.Contains "unknown class")
            Assert.Contains(errors, fun e -> e.StartsWith "skill_class:" && e.Contains "'c'" && e.Contains "two classes"))

[<Fact>]
let ``skill_roles errors: run_only without roles, user_command with roles, unknown role`` () =
    withCatalog
        [ "skills:"
          "  - name: a"
          "    class: run_only"
          "  - name: b"
          "    class: user_command"
          "    roles: [test]"
          "  - name: c"
          "    class: run_only"
          "    roles: [wizard]" ]
        (fun dir ->
            let _, errors = SkillMeta.load dir None [] vocab
            Assert.Contains(errors, fun e -> e.StartsWith "skill_roles:" && e.Contains "'a'" && e.Contains "no roles")
            Assert.Contains(errors, fun e -> e.StartsWith "skill_roles:" && e.Contains "'b'")
            Assert.Contains(errors, fun e -> e.StartsWith "skill_roles:" && e.Contains "'c'" && e.Contains "wizard"))

[<Fact>]
let ``module errors: empty applies_to, bad description, name differs from dir`` () =
    withCatalog [ "skills: []" ] (fun dir ->
        let skills = Path.Combine(dir, "core", "skills")
        write (Path.Combine(skills, "m-empty", "SKILL.md")) (moduleSkill "m-empty" "Load when something happens here" "[]")
        write (Path.Combine(skills, "m-short", "SKILL.md")) (moduleSkill "m-short" "too short" "[test]")
        write
            (Path.Combine(skills, "m-long", "SKILL.md"))
            (moduleSkill "m-long" (String('x', 201)) "[test]")
        write
            (Path.Combine(skills, "m-name", "SKILL.md"))
            (moduleSkill "other-name" "Load when something happens here" "[test]")
        write
            (Path.Combine(skills, "m-multi", "SKILL.md"))
            (lines
                [ "---"
                  "name: m-multi"
                  "description: |"
                  "  first line of the description"
                  "  second line of the description"
                  "applies_to: [test]"
                  "---" ])
        let _, errors = SkillMeta.load dir None [] vocab
        Assert.Contains(errors, fun e -> e.StartsWith "module:" && e.Contains "m-empty" && e.Contains "empty applies_to")
        Assert.Contains(errors, fun e -> e.StartsWith "module:" && e.Contains "m-short" && e.Contains "20 to 200")
        Assert.Contains(errors, fun e -> e.StartsWith "module:" && e.Contains "m-long" && e.Contains "20 to 200")
        Assert.Contains(errors, fun e -> e.StartsWith "module:" && e.Contains "does not equal")
        Assert.Contains(errors, fun e -> e.StartsWith "module:" && e.Contains "m-multi" && e.Contains "one line"))

[<Fact>]
let ``module declared user_command is a module error`` () =
    withCatalog [ "skills:"; "  - name: m"; "    class: user_command" ] (fun dir ->
        write
            (Path.Combine(dir, "core", "skills", "m", "SKILL.md"))
            (moduleSkill "m" "Load when something happens here" "[test]")
        let _, errors = SkillMeta.load dir None [] vocab
        Assert.True(hasPrefix "module:" errors))

[<Fact>]
let ``skill_dup errors: same name in two catalog files, project named like catalog or vendored`` () =
    withCatalog
        [ "skills:"
          "  - name: dup"
          "    class: user_command"
          "  - name: grilling"
          "    class: user_command"
          "  - name: cat"
          "    class: user_command" ]
        (fun dir ->
            write
                (Path.Combine(dir, "core", "vendored.yml"))
                (lines [ "sources:"; "  - id: s"; "    skills:"; "      - name: grilling" ])
            write
                (Path.Combine(dir, "packs", "p", "skills.yml"))
                (lines [ "skills:"; "  - name: dup"; "    class: user_command" ])
            write
                (Path.Combine(dir, ".agents", "custom", "skills.yml"))
                (lines
                    [ "skills:"
                      "  - name: cat"
                      "    class: user_command"
                      "  - name: grilling"
                      "    class: user_command" ])
            let _, errors = SkillMeta.load dir (Some dir) [ "p" ] vocab
            Assert.Contains(errors, fun e -> e.StartsWith "skill_dup:" && e.Contains "'dup'")
            Assert.Contains(errors, fun e -> e.StartsWith "skill_dup:" && e.Contains "'cat'" && e.Contains "catalog")
            Assert.Contains(errors, fun e -> e.StartsWith "skill_dup:" && e.Contains "'grilling'" && e.Contains "vendored"))

[<Fact>]
let ``pack skills load only for enabled packs`` () =
    withCatalog [ "skills: []" ] (fun dir ->
        write
            (Path.Combine(dir, "packs", "p", "skills.yml"))
            (lines [ "skills:"; "  - name: ps"; "    class: run_only"; "    roles: [implement]" ])
        let off, _ = SkillMeta.load dir None [] vocab
        let on, errors = SkillMeta.load dir None [ "p" ] vocab
        Assert.Empty off
        Assert.Empty errors
        Assert.Equal(Path.Combine(dir, "packs", "p", "skills", "ps"), (on |> List.head).SourceDir))

/// Catalog root of this checkout: the nearest ancestor of the test binaries holding `core/skills.yml`.
let realCatalogRoot () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "catalog root not found"
        elif File.Exists(Path.Combine(d.FullName, "core", "skills.yml")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

[<Fact>]
let ``real catalog with all packs loads with zero errors`` () =
    let root = realCatalogRoot ()
    let packs =
        Directory.GetDirectories(Path.Combine(root, "packs")) |> Array.map Path.GetFileName |> Array.toList
    let entries, errors = SkillMeta.load root None packs Roles.vocabulary
    Assert.Empty errors
    Assert.NotEmpty entries
    // ios-native `lib` is a support folder without a class
    let lib = entries |> List.find (fun e -> e.Name = "lib")
    Assert.True lib.Support
    Assert.Equal("", lib.Class)
    // D3: lib is read only by user_command skills, so it stays in the host skill directory only
    Assert.True(SkillMeta.supportInHost entries lib)
    // every skill that apply installs has a source directory
    for e in entries do
        if e.Apply && not e.Support && not (SkillMeta.isModule e) then
            Assert.True(Directory.Exists e.SourceDir, $"missing source dir for {e.Name}: {e.SourceDir}")

[<Fact>]
let ``apply installs the same core skills as the former alwaysSkills literal`` () =
    let root = realCatalogRoot ()
    let before =
        [ "sdlc-orchestrator"; "checkpoint"; "code-search"; "codesearch-install"; "spec-kit"; "branch-format"
          "tasks-beads"; "spec-kit-packages"; "design-context"; "grill-with-docs"; "spec-grilling"; "grilling"
          "domain-modeling"; "grill-me"; "editorconfig-install"; "project-intake"; "openapi-contract"
          "graphql-contract"; "grpc-contract"; "api-local-test"; "azure-devops-cli"; "agent-reconcile"; "sdlc-gates"
          "gitleaks-install"
          // spec 008 setup agent (user_command, delivered by install and apply)
          "pipeline-setup" ]
        |> Set.ofList
    let owned = Apply.packageOwnedSkillNames root []
    Assert.Equal<Set<string>>(before, Set.ofSeq owned)

[<Fact>]
let ``the micro agent workflow readiness step runs the installed script that explains an old tool`` () =
    // the test binaries carry a copy of `core/` only: find the repository root for scripts/ and src/
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "repository root not found"
        elif File.Exists(Path.Combine(d.FullName, "src", "Agentic.Tool", "Apply.fs")) then d.FullName
        else up d.Parent
    let root = up (DirectoryInfo(AppContext.BaseDirectory))
    let workflow = File.ReadAllText(Path.Combine(root, "core", "workflows", "pipeline-micro", "workflow.yml"))
    Assert.Contains(".agents/scripts/tools-check.ps1", workflow)
    let script = File.ReadAllText(Path.Combine(root, "scripts", "tools-check.ps1"))
    Assert.Contains("is older than catalog", script)
    Assert.Contains("reins update", script)
    // apply installs it next to verify-pipeline.ps1
    Assert.Contains("\"tools-check\"", File.ReadAllText(Path.Combine(root, "src", "Agentic.Tool", "Apply.fs")))

[<Fact>]
let ``the azure-devops-cli recipe catalog is placed beside the stable scripts`` () =
    let root = realCatalogRoot ()
    let entries, errors = SkillMeta.load root None [] Roles.vocabulary
    Assert.Empty(errors)
    let items = Placement.expectedScripts root entries Placement.hashFiles
    let paths = items |> List.collect (fun i -> i.Files |> Map.toList |> List.map (fun (rel, _) -> Placement.filePath i rel))
    Assert.Contains("../scripts/azure-devops-cli/create-pr.ps1", paths)
    Assert.Contains("../scripts/azure-devops-cli/catalog/recipes.json", paths)
    let data = items |> List.find (fun i -> i.Files.ContainsKey "catalog/recipes.json")
    Assert.True(File.Exists(Path.Combine(data.SourceDir, "catalog", "recipes.json")))

[<Fact>]
let ``the contract validators are placed as stable scripts`` () =
    let root = realCatalogRoot ()
    let entries, errors = SkillMeta.load root None [] Roles.vocabulary
    Assert.Empty(errors)
    let items = Placement.expectedScripts root entries Placement.hashFiles
    let paths = items |> List.collect (fun i -> i.Files |> Map.toList |> List.map (fun (rel, _) -> Placement.filePath i rel))
    Assert.Contains("../scripts/openapi-contract/validate-openapi.ps1", paths)
    Assert.Contains("../scripts/graphql-contract/validate-graphql.ps1", paths)
    Assert.Contains("../scripts/grpc-contract/validate-grpc.ps1", paths)

[<Fact>]
let ``support folder needs used_by naming skills of the same file`` () =
    withCatalog
        [ "skills:"
          "  - { name: checkpoint, class: user_command }"
          "  - { name: lib, support: true }"
          "  - { name: lib2, support: true, used_by: [nope] }"
          "  - { name: other, class: user_command, used_by: [checkpoint] }" ]
        (fun dir ->
            let _, errors = SkillMeta.load dir None [] vocab
            Assert.Contains(errors, fun e -> e.Contains("support folder 'lib'") && e.Contains("no used_by"))
            Assert.Contains(errors, fun e -> e.Contains("'lib2'") && e.Contains("'nope'"))
            Assert.Contains(errors, fun e -> e.Contains("'other'") && e.Contains("only a support folder")))
