module Agentic.Tool.Tests.OverlayMigrateTests

open System
open System.IO
open Xunit
open Agentic.Tool

let private packs = [ "ios-native"; "node-typescript" ]

let private lf (xs: string list) = String.Join("\n", xs) + "\n"

[<Fact>]
let ``R4 layout: local overlay then two pack sections`` () =
    let content =
        lf
            [ "# Developer"
              ""
              "Catalog text."
              ""
              "## local overlay"
              ""
              "My own rule."
              "- keep this"
              ""
              ""
              "## ios-native overlay"
              ""
              "Swift guidance."
              ""
              "## node-typescript overlay"
              ""
              "Node guidance." ]
    let stripped, removed = OverlayMigrate.strip packs content
    let expected =
        lf [ "# Developer"; ""; "Catalog text."; ""; "## local overlay"; ""; "My own rule."; "- keep this" ]
    Assert.Equal(expected, stripped)
    Assert.Equal<string list>([ "ios-native"; "node-typescript" ], removed |> List.map (fun r -> r.Pack))
    Assert.Equal("Swift guidance.", removed[0].Body)
    Assert.Equal("Node guidance.", removed[1].Body)

[<Fact>]
let ``section in the middle ends at the next heading and keeps it`` () =
    let content =
        lf [ "# A"; ""; "## ios-native overlay"; ""; "Swift."; ""; "## other"; ""; "Keep." ]
    let stripped, removed = OverlayMigrate.strip packs content
    Assert.Equal(lf [ "# A"; ""; "## other"; ""; "Keep." ], stripped)
    Assert.Equal(1, removed.Length)

[<Fact>]
let ``code fence with a level-2 line does not end a section`` () =
    let content =
        lf [ "# A"; ""; "## ios-native overlay"; ""; "```md"; "## not a heading"; "```"; "tail" ]
    let stripped, removed = OverlayMigrate.strip packs content
    Assert.Equal(lf [ "# A" ], stripped)
    Assert.Contains("## not a heading", removed[0].Body)
    Assert.EndsWith("tail", removed[0].Body)

[<Fact>]
let ``user-edited section is classified by hash`` () =
    let original = "Swift guidance.\n"
    let hashes = Set.ofList [ OverlayMigrate.hashBody original ]
    let content =
        lf [ "# A"; ""; "## ios-native overlay"; ""; "Swift guidance."; ""; "## node-typescript overlay"; ""; "Node, edited by me." ]
    let _, removed = OverlayMigrate.strip packs content
    Assert.Equal(OverlayMigrate.Catalog, OverlayMigrate.classify hashes removed[0])
    Assert.Equal(OverlayMigrate.UserEdited, OverlayMigrate.classify hashes removed[1])

[<Fact>]
let ``CRLF input is stripped and hashes equal the LF hash`` () =
    let lfText = lf [ "# A"; ""; "## local overlay"; ""; "Mine."; ""; "## ios-native overlay"; ""; "Swift guidance."; "More." ]
    let crlf = lfText.Replace("\n", "\r\n")
    let stripped, removed = OverlayMigrate.strip packs crlf
    Assert.Equal("# A\r\n\r\n## local overlay\r\n\r\nMine.\r\n", stripped)
    Assert.Equal(OverlayMigrate.hashBody "Swift guidance.\nMore.", removed[0].Hash)
    Assert.DoesNotContain("\r", removed[0].Body)

[<Fact>]
let ``no pack section leaves the same bytes`` () =
    let content = "# A\r\n\r\n## local overlay\r\n\r\nMine.  \r\n\r\n\r\n"
    let stripped, removed = OverlayMigrate.strip packs content
    Assert.Equal(content, stripped)
    Assert.Empty removed
    let noEol = "# A\n## ios overlay (not a pack here)"
    Assert.Equal(noEol, fst (OverlayMigrate.strip packs noEol))

[<Fact>]
let ``migratedFile names the file and the index row`` () =
    let path, row = OverlayMigrate.migratedFile "ios-native" "developer"
    Assert.Equal(".agents/instructions/migrated-ios-native-developer.md", path)
    Assert.StartsWith("| migrated-ios-native-developer.md |", row)

[<Fact>]
let ``loadCatalogHashes reads the migration file and tolerates a missing one`` () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-ovmig-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    try
        let file = Path.Combine(dir, "pack-overlays.yml")
        File.WriteAllText(file, lf [ "overlays:"; "  - pack: ios-native"; "    agent: developer"; "    sha256:"; "      - ABC123"; "      - def456" ])
        Assert.Equal<Set<string>>(Set.ofList [ "abc123"; "def456" ], OverlayMigrate.loadCatalogHashes file)
        Assert.Empty(OverlayMigrate.loadCatalogHashes (Path.Combine(dir, "missing.yml")))
    finally
        Directory.Delete(dir, true)

// Overlay body of packs/node-typescript/agents/developer.overlay.md as of commit c48c925 (git show HEAD:...), LF.
let private nodeTypescriptOverlay =
    lf [ "# Developer overlay — Node + TypeScript"
         ""
         "Appended to the core `developer` agent when this pack is active."
         ""
         "## Stack rules"
         ""
         "- `strict` TypeScript; explicit public return types; no implicit `any`."
         "- Small modules, pure functions; follow `rules/typescript-style.mdc`."
         ""
         "## Steps 7.5 / 7.6"
         ""
         "- Unit tests with Vitest/Jest; integration tests at I/O boundaries (HTTP, DB, fs)."
         ""
         "## 7.7 polish"
         ""
         "`tsc --noEmit` clean; ESLint + Prettier applied; no warnings." ]

[<Fact>]
let ``real catalog hash file contains a known historical overlay body`` () =
    let root = SkillMetaTests.realCatalogRoot ()
    let hashes = OverlayMigrate.loadCatalogHashes (Path.Combine(root, "core", "migrations", "pack-overlays.yml"))
    Assert.NotEmpty hashes
    Assert.Contains(OverlayMigrate.hashBody nodeTypescriptOverlay, hashes)
    // the same text with CRLF line endings and trailing blank lines hashes the same
    Assert.Contains(OverlayMigrate.hashBody (nodeTypescriptOverlay.Replace("\n", "\r\n") + "\r\n\r\n"), hashes)
    // an edited body is not a catalog version
    Assert.DoesNotContain(OverlayMigrate.hashBody (nodeTypescriptOverlay + "extra"), hashes)

[<Fact>]
let ``installed overlays with their own headings are stripped whole, user text kept`` () =
    let root = SkillMetaTests.realCatalogRoot ()
    let hashes = OverlayMigrate.loadCatalogHashes (Path.Combine(root, "core", "migrations", "pack-overlays.yml"))
    let user = "# Developer\n\nBase.\n\n## local overlay\n\nMy rule.\n"
    let appended pack body = $"\n\n## {pack} overlay\n\n" + body
    let content = user + appended "node-typescript" nodeTypescriptOverlay + appended "ios-native" "# Developer overlay — iOS\n\n## Swift\n\nEdited by the user.\n"
    let stripped, removed = OverlayMigrate.stripInstalled hashes packs content
    Assert.Equal(user, stripped)
    Assert.Equal<string list>([ "node-typescript"; "ios-native" ], removed |> List.map (fun r -> r.Pack))
    Assert.Equal(OverlayMigrate.Catalog, OverlayMigrate.classify hashes removed[0])
    Assert.Equal(OverlayMigrate.UserEdited, OverlayMigrate.classify hashes removed[1])
    Assert.Contains("Edited by the user.", removed[1].Body)
    Assert.Contains("## Swift", removed[1].Body)
    Assert.Equal(user, fst (OverlayMigrate.stripInstalled hashes packs user))

[<Fact>]
let ``user artifact detection ignores Spec Kit skills and catalog skills that apply does not install`` () =
    let root = Path.Combine(Path.GetTempPath(), "agentic-detect-" + Guid.NewGuid().ToString("N"))
    try
        let mk (rel: string) =
            let p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))
            Directory.CreateDirectory(Path.GetDirectoryName(p)) |> ignore
            File.WriteAllText(p, "x")
        for d in [ ".agents/skills"; ".claude/skills" ] do
            mk $"{d}/speckit-plan/SKILL.md"
            mk $"{d}/pipeline-adapt/SKILL.md"
            mk $"{d}/checkpoint/SKILL.md"
        let owned: OverlayPreserve.PackageOwnedSet =
            { Skills = Collections.Generic.HashSet<string>([ "checkpoint"; "pipeline-adapt" ], StringComparer.Ordinal)
              Agents = Collections.Generic.HashSet<string>([ "developer" ], StringComparer.Ordinal)
              Rules = Collections.Generic.HashSet<string>(StringComparer.Ordinal) }
        // a clean tree reports nothing
        Assert.Empty(OverlayPreserve.detectUserArtifacts root owned |> List.filter (fun a -> a.Kind = OverlayPreserve.Skill))
        // a real user skill and a user agent are still found
        mk ".agents/skills/my-own-skill/SKILL.md"
        mk ".agents/agents/my-agent.md"
        mk ".agents/agents/developer.md"
        let found = OverlayPreserve.detectUserArtifacts root owned
        Assert.Equal<string list>([ "my-agent"; "my-own-skill" ], found |> List.map (fun a -> a.Name) |> List.sort)
    finally
        Directory.Delete(root, true)
