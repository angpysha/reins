module Agentic.Tool.Tests.VendoredTests

open System
open System.IO
open System.Text
open Xunit
open Agentic.Tool

let private content = "# Grilling\nAsk one question at a time.\n"

let private hash (s: string) = Vendored.sha256Hex (Encoding.UTF8.GetBytes s)

let private manifestYaml =
    String.Join(
        "\n",
        [ "license_file: LICENSE"
          "max_pin_age_days: 30"
          "marker_exempt: [grilling]"
          "sources:"
          "  - id: src"
          "    url: https://example.invalid/skills"
          "    version: v1.0.0"
          "    commit: abc"
          "    skills:"
          "      - name: grilling"
          "        upstream_path: skills/grilling"
          "        files: [SKILL.md]"
          "        sha256:"
          $"          SKILL.md: \"{hash content}\""
          "      - name: legacy"
          "        install: false"
          "        files: [SKILL.md]"
          "        sha256:"
          $"          SKILL.md: \"{hash content}\""
          "" ]
    )

let private temp () =
    let dir = Path.Combine(Path.GetTempPath(), "agentic-vendored-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    dir

let private writeBytes (path: string) (bytes: byte[]) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllBytes(path, bytes)

/// Catalog with `grilling` and `legacy` skill folders holding `content` and a LICENSE.
let private withFixture (f: string -> Vendored.Manifest -> unit) =
    let dir = temp ()
    try
        let manifestFile = Vendored.manifestPath dir
        Directory.CreateDirectory(Path.GetDirectoryName manifestFile) |> ignore
        File.WriteAllText(manifestFile, manifestYaml)
        for n in [ "grilling"; "legacy" ] do
            let skillDir = Path.Combine(dir, "core", "skills", n)
            writeBytes (Path.Combine(skillDir, "SKILL.md")) (Encoding.UTF8.GetBytes content)
            File.WriteAllText(Path.Combine(skillDir, "LICENSE"), "MIT")
        match Vendored.load manifestFile with
        | Ok m -> f dir m
        | Error e -> failwith e
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``load reads sources, skills and the new fields`` () =
    withFixture (fun _ m ->
        Assert.Equal("LICENSE", m.LicenseFile)
        Assert.Equal(30, m.MaxPinAgeDays)
        Assert.Equal<string list>([ "grilling" ], m.MarkerExempt)
        Assert.Equal<string list>([ "grilling"; "legacy" ], Vendored.skillNames m)
        let legacy = Vendored.allSkills m |> List.find (fun s -> s.Name = "legacy")
        Assert.False legacy.Install
        Assert.Equal("abc", m.Sources.Head.Commit))

[<Fact>]
let ``defaults apply when the new keys are absent`` () =
    let dir = temp ()
    try
        let file = Path.Combine(dir, "vendored.yml")
        File.WriteAllText(file, "sources: []\n")
        match Vendored.load file with
        | Ok m ->
            Assert.Equal("LICENSE", m.LicenseFile)
            Assert.Equal(90, m.MaxPinAgeDays)
            Assert.Empty m.MarkerExempt
        | Error e -> failwith e
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``matching catalog tree and copy have no errors`` () =
    withFixture (fun dir m ->
        Assert.Empty(Vendored.catalogHashErrors dir m)
        let copies = [ "grilling", Path.Combine(dir, "core", "skills", "grilling") ]
        Assert.Empty(Vendored.copyHashErrors m copies)
        Assert.Empty(Vendored.licenceErrors m copies))

[<Fact>]
let ``one changed byte fails and names the file`` () =
    withFixture (fun dir m ->
        let skillFile = Path.Combine(dir, "core", "skills", "grilling", "SKILL.md")
        writeBytes skillFile (Encoding.UTF8.GetBytes(content.Replace("one", "ONE")))
        let errors = Vendored.catalogHashErrors dir m
        Assert.Single errors |> ignore
        Assert.StartsWith("vendored:", errors.Head)
        Assert.Contains("core/skills/grilling/SKILL.md", errors.Head)
        Assert.Contains("mismatch", errors.Head))

[<Fact>]
let ``CRLF copy fails and names the line-ending cause`` () =
    withFixture (fun dir m ->
        let copy = Path.Combine(dir, "copy", "grilling")
        writeBytes (Path.Combine(copy, "SKILL.md")) (Encoding.UTF8.GetBytes(content.Replace("\n", "\r\n")))
        let errors = Vendored.copyHashErrors m [ "grilling", copy ]
        Assert.Single errors |> ignore
        Assert.Contains("line endings", errors.Head)
        Assert.Contains("CRLF", errors.Head))

[<Fact>]
let ``missing file in a copy fails`` () =
    withFixture (fun dir m ->
        let copy = Path.Combine(dir, "copy", "grilling")
        Directory.CreateDirectory copy |> ignore
        let errors = Vendored.copyHashErrors m [ "grilling", copy ]
        Assert.Contains("missing", errors.Head))

[<Fact>]
let ``missing licence fails and names the folder`` () =
    withFixture (fun dir m ->
        let copy = Path.Combine(dir, "copy", "grilling")
        writeBytes (Path.Combine(copy, "SKILL.md")) (Encoding.UTF8.GetBytes content)
        let errors = Vendored.licenceErrors m [ "grilling", copy; "unrelated", copy ]
        Assert.Single errors |> ignore
        // error paths are shown with '/' on every OS
        Assert.Contains(copy.Replace(Path.DirectorySeparatorChar, '/'), errors.Head)
        Assert.Contains("LICENSE", errors.Head))

[<Fact>]
let ``status cache round-trips and an old status warns`` () =
    withFixture (fun dir m ->
        let path = Vendored.statusPath dir
        let now = DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero)
        let fresh =
            { Vendored.Status.CheckedAt = now.AddDays(-1.0)
              Vendored.Status.Sources = [ { Id = "src"; Pinned = "v1.0.0"; Latest = Some "v1.0.0" } ] }
        Vendored.writeStatus path fresh
        Assert.DoesNotContain("\r", File.ReadAllText path)
        Assert.Equal(Some fresh, Vendored.readStatus path)
        Assert.Empty(Vendored.statusWarnings m (Some fresh) now)
        let old = { fresh with CheckedAt = now.AddDays(-45.0) }
        let warnings = Vendored.statusWarnings m (Some old) now
        Assert.Single warnings |> ignore
        Assert.Contains("45 days old", warnings.Head)
        let behind = { fresh with Sources = [ { Id = "src"; Pinned = "v1.0.0"; Latest = Some "v1.1.0" } ] }
        Assert.Contains("v1.1.0", (Vendored.statusWarnings m (Some behind) now).Head)
        Assert.Empty(Vendored.statusWarnings m None now)
        Assert.Equal(None, Vendored.readStatus (Path.Combine(dir, "nope.json"))))

[<Fact>]
let ``the real catalog manifest loads with six files and the new keys`` () =
    let rec up (d: DirectoryInfo) =
        if isNull d then None
        elif File.Exists(Vendored.manifestPath d.FullName) then Some d.FullName
        else up d.Parent
    match up (DirectoryInfo(AppContext.BaseDirectory)) with
    | None -> ()
    | Some root ->
        match Vendored.load (Vendored.manifestPath root) with
        | Ok m ->
            Assert.Equal("LICENSE", m.LicenseFile)
            Assert.Equal(90, m.MaxPinAgeDays)
            Assert.Contains("grilling", m.MarkerExempt)
            Assert.Equal(6, Vendored.allSkills m |> List.sumBy (fun s -> s.Files.Length))
        | Error e -> failwith e

// ---------------------------------------------------------------------------
// T085: skills outdated / update against a local bare upstream
// ---------------------------------------------------------------------------

[<Fact>]
let ``tag parsing picks the newest plain version and skips pre-releases`` () =
    let out = "aaa\trefs/tags/v1.2.0\nbbb\trefs/tags/v1.10.0\nccc\trefs/tags/v2.0.0-rc1\nddd\trefs/tags/v1.10.0^{}\n"
    let tags = Vendored.parseLsRemote out
    Assert.Equal<(string * string) list>([ "v1.10.0", "ddd"; "v1.2.0", "aaa"; "v2.0.0-rc1", "ccc" ], tags)
    Assert.Equal(Some "v1.10.0", Vendored.newestTag (tags |> List.map fst))
    Assert.True(Vendored.isNewerTag "v1.3.2" "v1.10.0")
    Assert.False(Vendored.isNewerTag "v1.10.0" "v1.10.0")
    Assert.False(Vendored.isNewerTag "v2.0.0" "v1.10.0")

[<Fact>]
let ``unified diff shows changed lines with hunk header and nothing for equal text`` () =
    Assert.Empty(Vendored.unifiedDiff "a" "b" "x\ny\n" "x\r\ny\r\n")
    let diff = Vendored.unifiedDiff "a/f" "b/f" "one\ntwo\nthree\n" "one\n2\nthree\n"
    Assert.Equal<string list>([ "--- a/f"; "+++ b/f"; "@@ -1,3 +1,3 @@"; " one"; "-two"; "+2"; " three" ], diff)

[<Fact>]
let ``rewriteManifest changes only the named source and keeps comments`` () =
    let text =
        String.Join(
            "\n",
            [ "# keep me"
              "sources:"
              "  - id: a"
              "    version: v1.0.0"
              "    commit: aaa"
              "    skills:"
              "      - name: s1"
              "        sha256:"
              $"          SKILL.md: \"{String('0', 64)}\""
              "  - id: b"
              "    version: v9.0.0"
              "    commit: bbb"
              "    skills:"
              "      - name: s2"
              "        sha256:"
              $"          SKILL.md: \"{String('1', 64)}\""
              "" ]
        )
    let newHash = String('f', 64)
    match Vendored.rewriteManifest text "a" "v1.1.0" "ccc" (Map.ofList [ "s1", Map.ofList [ "SKILL.md", newHash ] ]) with
    | None -> failwith "source a not found"
    | Some r ->
        Assert.Contains("# keep me", r)
        Assert.Contains("    version: v1.1.0", r)
        Assert.Contains("    commit: ccc", r)
        Assert.Contains($"SKILL.md: \"{newHash}\"", r)
        Assert.Contains("version: v9.0.0", r)
        Assert.Contains($"SKILL.md: \"{String('1', 64)}\"", r)
    Assert.True((Vendored.rewriteManifest text "zzz" "v1" "c" Map.empty).IsNone)

let private gitOk (cwd: string) (args: string list) =
    let r = Vendored.runGit (Some cwd) ([ "-c"; "user.name=t"; "-c"; "user.email=t@example.invalid"; "-c"; "commit.gpgsign=false"; "-c"; "tag.gpgsign=false" ] @ args)
    if r.Exit <> 0 then failwith $"git {String.Join(' ', args)} failed: {r.Err}"
    r.Out.Trim()

type private Upstream =
    { Root: string
      Bare: string
      Catalog: string
      Project: string
      NewCommit: string
      NewContent: string }

let private oldContent = "# Grilling\nAsk one question at a time.\n"
let private newContent = "# Grilling\nAsk one question at a time.\nThen wait.\n"

/// A bare upstream with tags v1.0.0 (old content) and v1.1.0 (new content), a catalog pinned at v1.0.0 and a project.
let private withUpstream (f: Upstream -> unit) =
    let root = temp ()
    try
        let work = Path.Combine(root, "work")
        Directory.CreateDirectory(Path.Combine(work, "skills", "grilling")) |> ignore
        gitOk work [ "init"; "--quiet" ] |> ignore
        File.WriteAllText(Path.Combine(work, "skills", "grilling", "SKILL.md"), oldContent)
        gitOk work [ "add"; "." ] |> ignore
        gitOk work [ "commit"; "--quiet"; "-m"; "one" ] |> ignore
        gitOk work [ "tag"; "v1.0.0" ] |> ignore
        File.WriteAllText(Path.Combine(work, "skills", "grilling", "SKILL.md"), newContent)
        gitOk work [ "commit"; "--quiet"; "-am"; "two" ] |> ignore
        gitOk work [ "tag"; "-a"; "v1.1.0"; "-m"; "v1.1.0" ] |> ignore
        let bare = Path.Combine(root, "upstream.git")
        gitOk root [ "clone"; "--quiet"; "--bare"; work; bare ] |> ignore
        let newCommit = gitOk work [ "rev-parse"; "v1.1.0^{commit}" ]
        let catalog = Path.Combine(root, "catalog")
        let skillDir = Path.Combine(catalog, "core", "skills", "grilling")
        Directory.CreateDirectory skillDir |> ignore
        File.WriteAllBytes(Path.Combine(skillDir, "SKILL.md"), Encoding.UTF8.GetBytes oldContent)
        let yaml =
            String.Join(
                "\n",
                [ "license_file: LICENSE"
                  "sources:"
                  "  - id: src"
                  $"    url: {bare}"
                  "    version: v1.0.0"
                  "    commit: 0000000000000000000000000000000000000000"
                  "    skills:"
                  "      - name: grilling"
                  "        upstream_path: skills/grilling"
                  "        files: [SKILL.md]"
                  "        sha256:"
                  $"          SKILL.md: \"{hash oldContent}\""
                  "" ]
            )
        File.WriteAllText(Vendored.manifestPath catalog, yaml)
        let project = Path.Combine(root, "project")
        Directory.CreateDirectory project |> ignore
        f { Root = root; Bare = bare; Catalog = catalog; Project = project; NewCommit = newCommit; NewContent = newContent }
    finally
        try
            for file in Directory.GetFiles(root, "*", SearchOption.AllDirectories) do
                File.SetAttributes(file, FileAttributes.Normal)
            Directory.Delete(root, true)
        with _ -> ()

let private noTerminal: Vendored.Terminal = { Interactive = false; ReadLine = fun () -> None }

let private typing (answers: string list) : Vendored.Terminal =
    let queue = Collections.Generic.Queue<string>(answers)
    { Interactive = true
      ReadLine = fun () -> if queue.Count > 0 then Some(queue.Dequeue()) else None }

let private runUpdate (u: Upstream) (accept: string option) (term: Vendored.Terminal) =
    let out = ResizeArray<string>()
    let err = ResizeArray<string>()
    let code = Vendored.update u.Catalog u.Project "src" accept term (DateTimeOffset.UtcNow) out.Add err.Add
    code, List.ofSeq out, List.ofSeq err

let private catalogFile (u: Upstream) = File.ReadAllText(Path.Combine(u.Catalog, "core", "skills", "grilling", "SKILL.md"))

[<Fact>]
let ``outdated lists the newer tag and writes the status cache`` () =
    withUpstream (fun u ->
        let out = ResizeArray<string>()
        let err = ResizeArray<string>()
        let code = Vendored.outdated u.Catalog u.Project None (DateTimeOffset.UtcNow) out.Add err.Add
        Assert.Equal(0, code)
        Assert.Contains(out, fun l -> l.Contains "v1.1.0" && l.Contains "skills update src")
        match Vendored.readStatus (Vendored.statusPath u.Project) with
        | Some st ->
            Assert.Equal(Some "v1.1.0", st.Sources.Head.Latest)
            Assert.Equal("v1.0.0", st.Sources.Head.Pinned)
        | None -> failwith "status cache not written")

[<Fact>]
let ``outdated with an unreachable upstream exits 1 and leaves the cache alone`` () =
    withUpstream (fun u ->
        let mf = Vendored.manifestPath u.Catalog
        File.WriteAllText(mf, File.ReadAllText(mf).Replace(u.Bare, Path.Combine(u.Root, "missing.git")))
        let err = ResizeArray<string>()
        let code = Vendored.outdated u.Catalog u.Project None (DateTimeOffset.UtcNow) ignore err.Add
        Assert.Equal(1, code)
        Assert.False(File.Exists(Vendored.statusPath u.Project)))

[<Fact>]
let ``update without a terminal and without accept exits 1 and changes nothing`` () =
    withUpstream (fun u ->
        let manifestBefore = File.ReadAllText(Vendored.manifestPath u.Catalog)
        let code, out, err = runUpdate u None noTerminal
        Assert.Equal(1, code)
        Assert.Contains(out, fun l -> l = "+Then wait.")
        Assert.Contains(err, fun l -> l.Contains $"--accept {u.NewCommit}")
        Assert.Equal(oldContent, catalogFile u)
        Assert.Equal(manifestBefore, File.ReadAllText(Vendored.manifestPath u.Catalog)))

[<Fact>]
let ``update with a wrong accept commit exits 1 and changes nothing`` () =
    withUpstream (fun u ->
        let manifestBefore = File.ReadAllText(Vendored.manifestPath u.Catalog)
        let code, _, err = runUpdate u (Some "deadbeef") noTerminal
        Assert.Equal(1, code)
        Assert.Contains(err, fun l -> l.Contains "does not equal")
        Assert.Equal(oldContent, catalogFile u)
        Assert.Equal(manifestBefore, File.ReadAllText(Vendored.manifestPath u.Catalog)))

[<Fact>]
let ``update with the right accept commit rewrites files pin commit and hashes`` () =
    withUpstream (fun u ->
        let code, out, _ = runUpdate u (Some u.NewCommit) noTerminal
        Assert.Equal(0, code)
        Assert.Contains(out, fun l -> l.Contains "run agentic-tool update")
        Assert.Equal(newContent, catalogFile u)
        let mf = File.ReadAllText(Vendored.manifestPath u.Catalog)
        Assert.Contains("version: v1.1.0", mf)
        Assert.Contains($"commit: {u.NewCommit}", mf)
        Assert.Contains(hash newContent, mf)
        match Vendored.load (Vendored.manifestPath u.Catalog) with
        | Ok m -> Assert.Empty(Vendored.catalogHashErrors u.Catalog m)
        | Error e -> failwith e)

[<Fact>]
let ``update in a terminal needs the typed word yes`` () =
    withUpstream (fun u ->
        let code, _, _ = runUpdate u None (typing [ "y" ])
        Assert.Equal(1, code)
        Assert.Equal(oldContent, catalogFile u)
        let code2, _, _ = runUpdate u None (typing [ "yes" ])
        Assert.Equal(0, code2)
        Assert.Equal(newContent, catalogFile u))

[<Fact>]
let ``update refreshes an existing status cache and reports up to date afterwards`` () =
    withUpstream (fun u ->
        Vendored.writeStatus
            (Vendored.statusPath u.Project)
            { CheckedAt = DateTimeOffset.UtcNow.AddDays(-5.0)
              Sources = [ { Id = "src"; Pinned = "v1.0.0"; Latest = Some "v1.1.0" } ] }
        runUpdate u (Some u.NewCommit) noTerminal |> ignore
        match Vendored.readStatus (Vendored.statusPath u.Project) with
        | Some st ->
            Assert.Equal("v1.1.0", st.Sources.Head.Pinned)
            Assert.Equal(Some "v1.1.0", st.Sources.Head.Latest)
        | None -> failwith "status cache missing"
        let code, out, _ = runUpdate u None noTerminal
        Assert.Equal(0, code)
        Assert.Contains(out, fun l -> l.Contains "up to date"))

[<Fact>]
let ``update of an unknown source exits 1`` () =
    withUpstream (fun u ->
        let err = ResizeArray<string>()
        let code = Vendored.update u.Catalog u.Project "nope" None noTerminal (DateTimeOffset.UtcNow) ignore err.Add
        Assert.Equal(1, code))
