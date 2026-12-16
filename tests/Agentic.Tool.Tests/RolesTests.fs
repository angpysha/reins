module Agentic.Tool.Tests.RolesTests

open System
open System.IO
open Xunit
open Agentic.Tool

let private rolesYml =
    String.Join(
        "\n",
        [ "version: 1"
          "tiers:"
          "  requirements: strong"
          "  design: strong"
          "  planning: strong"
          "  implement: simple"
          "  review: strong"
          "  test: strong"
          "  security: strong"
          "  infra: simple"
          "  docs: simple"
          "  owner: strong"
          "escalate_after: 2"
          "strong_attempts: 1"
          "stale_after_min: 30"
          "" ]
    )

let private temp () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-roles-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(Path.Combine(dir, "core")) |> ignore
    dir

let private tier (l: Roles.RoleLimits) (role: string) =
    l.Tiers |> List.find (fun (r, _) -> r = role) |> snd

[<Fact>]
let ``loadLimits reads tiers and the three numbers`` () =
    let catalog = temp ()
    try
        File.WriteAllText(Roles.rolesPath catalog, rolesYml)
        match Roles.loadLimits catalog with
        | Ok l ->
            Assert.Equal("simple", tier l "implement")
            Assert.Equal("strong", tier l "review")
            Assert.Equal(2, l.EscalateAfter)
            Assert.Equal(1, l.StrongAttempts)
            Assert.Equal(30, l.StaleAfterMin)
        | Error e -> failwith e
    finally
        Directory.Delete(catalog, true)

[<Fact>]
let ``loadLimits names the missing field`` () =
    let catalog = temp ()
    try
        File.WriteAllText(Roles.rolesPath catalog, rolesYml.Replace("stale_after_min: 30", ""))
        match Roles.loadLimits catalog with
        | Ok _ -> failwith "expected an error"
        | Error e -> Assert.Contains("stale_after_min", e)
    finally
        Directory.Delete(catalog, true)

[<Fact>]
let ``manifest override changes one tier and bad values are reported`` () =
    let catalog = temp ()
    let target = temp ()
    try
        File.WriteAllText(Roles.rolesPath catalog, rolesYml)
        File.WriteAllText(
            Path.Combine(target, "pipeline.manifest.json"),
            """{ "orchestration": { "tiers": { "implement": "strong", "docs": "huge", "nope": "simple" } } }"""
        )
        let limits = (Roles.loadLimits catalog |> Result.defaultWith failwith)
        let over, errors = Roles.applyTierOverrides target limits
        Assert.Equal("strong", tier over "implement")
        Assert.Equal("simple", tier over "docs")
        Assert.Equal("strong", tier over "review")
        Assert.Equal(2, errors.Length)
        Assert.All(errors, fun e -> Assert.StartsWith("tier:", e))
    finally
        Directory.Delete(catalog, true)
        Directory.Delete(target, true)

let private writeText (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

[<Fact>]
let ``registry lists skills and modules, is diff-stable and reports a skill without class`` () =
    let catalog = temp ()
    let target = temp ()
    try
        File.WriteAllText(Roles.rolesPath catalog, rolesYml)
        writeText
            (Path.Combine(catalog, "core", "skills.yml"))
            "skills:\n  - { name: tool-skill, class: user_command, roles: [] }\n  - { name: run-skill, class: run_only, roles: [implement] }\n"
        writeText (Path.Combine(catalog, "core", "skills", "tool-skill", "SKILL.md")) "---\nname: tool-skill\n---\n"
        writeText (Path.Combine(catalog, "core", "skills", "run-skill", "SKILL.md")) "---\nname: run-skill\n---\n"
        writeText
            (Path.Combine(catalog, "core", "skills", "mod-a", "SKILL.md"))
            "---\nname: mod-a\ndescription: Load when the task touches module A files here.\napplies_to: [implement, review]\n---\n"
        writeText
            (Path.Combine(target, ".agents", "custom", "skills.yml"))
            "skills:\n  - { name: classless }\n  - { name: mine, class: run_only, roles: \"*\" }\n"
        let b1 = Roles.writeRegistry catalog target [] (Some []) []
        let path = Lanes.registryPath target
        let first = File.ReadAllText path
        let doc = System.Text.Json.Nodes.JsonNode.Parse(first).AsObject()
        let names (key: string) =
            doc[key].AsArray() |> Seq.map (fun n -> n["name"].GetValue<string>()) |> Seq.toList
        Assert.Equal<string list>([ "classless"; "mine"; "run-skill"; "tool-skill" ], (names "skills"))
        Assert.Equal<string list>([ "mod-a" ], (names "modules"))
        let run = doc["skills"].AsArray() |> Seq.find (fun n -> n["name"].GetValue<string>() = "run-skill")
        Assert.Equal("core/skills/run-skill", run["path"].GetValue<string>())
        let runRoles = run["roles"].AsArray()
        Assert.Equal("implement", runRoles[0].GetValue<string>())
        let mine = doc["skills"].AsArray() |> Seq.find (fun n -> n["name"].GetValue<string>() = "mine")
        Assert.Equal("*", mine["roles"].GetValue<string>())
        Assert.Equal(".agents/custom/skills/mine", mine["path"].GetValue<string>())
        let m = doc["modules"].AsArray()[0]
        let applies = m["applies_to"].AsArray()
        Assert.Equal("implement", applies[0].GetValue<string>())
        // the skill without a class is an error, not a crash
        Assert.Contains(b1.Errors, fun e -> e.StartsWith "skill_class:" && e.Contains "classless")
        Assert.Contains(doc["errors"].AsArray(), fun n -> n.GetValue<string>().StartsWith "skill_class:")
        // second run: the file is left untouched
        Roles.writeRegistry catalog target [] (Some []) [] |> ignore
        Assert.Equal(first, File.ReadAllText path)
    finally
        Directory.Delete(catalog, true)
        Directory.Delete(target, true)

// Spec 017 T001: the owner role carries its tier into the generated registry, and the manifest can override it.
let private ownerRegistryTier (manifest: string option) : string =
    let catalog = temp ()
    let target = temp ()
    try
        File.WriteAllText(Roles.rolesPath catalog, rolesYml)
        writeText
            (Path.Combine(catalog, "core", "agents", "feature-owner.md"))
            "---\nname: feature-owner\ndescription: Owner.\nroles: [owner]\n---\n# Feature Owner\n"
        manifest |> Option.iter (fun m -> File.WriteAllText(Path.Combine(target, "pipeline.manifest.json"), m))
        Roles.writeRegistry catalog target [] None [] |> ignore
        let text = File.ReadAllText(Lanes.registryPath target)
        let doc = System.Text.Json.Nodes.JsonNode.Parse(text).AsObject()
        let role = doc["roles"]["owner"]
        role["tier"].GetValue<string>()
    finally
        Directory.Delete(catalog, true)
        Directory.Delete(target, true)

[<Fact>]
let ``registry shows roles owner tier strong on a fixture`` () =
    Assert.Equal("strong", ownerRegistryTier None)

[<Fact>]
let ``manifest override of the owner tier changes it in the registry`` () =
    Assert.Equal("simple", ownerRegistryTier (Some """{ "orchestration": { "tiers": { "owner": "simple" } } }"""))
