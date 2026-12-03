module Agentic.Tool.Tests.WriteScanTests

// Path safety is structural (decision 1 after T090 retest 2): every write goes through one helper set per
// language. These scans fail when a source file calls a raw write API outside the helpers.

open System
open System.IO
open System.Text.RegularExpressions
open Xunit

/// The checkout: the nearest ancestor of the test binaries holding src/Agentic.Tool/Agentic.Tool.fsproj.
let private root () =
    let rec up (d: DirectoryInfo) =
        if isNull d then failwith "checkout root not found"
        elif File.Exists(Path.Combine(d.FullName, "src", "Agentic.Tool", "Agentic.Tool.fsproj")) then d.FullName
        else up d.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

/// Lines that are not comments, with their 1-based numbers.
let private codeLines (comment: string) (file: string) =
    File.ReadAllLines file
    |> Array.mapi (fun i l -> i + 1, l)
    |> Array.filter (fun (_, l) -> not (l.TrimStart().StartsWith(comment, StringComparison.Ordinal)))

// ---------------------------------------------------------------------------
// F#
// ---------------------------------------------------------------------------

/// The guarded helper module itself.
let private fsHelper = "PathSafety.fs"

/// Explicit allow-list: file name -> reason.
let fsAllowList =
    Map.ofList
        [ "Registry.fs",
          "per-user state directory (workspace-registry.json under AGENTIC_PIPELINE_HOME, XDG_CONFIG_HOME or ~/.agentic-pipeline); it is outside every project by design, documented in contracts/registries.md Path safety" ]

let private fsRaw =
    Regex(
        @"(?<![A-Za-z.])(File|Directory)\.(Write\w*|Append\w*|Copy|Move|Delete|Create\w*|Replace|SetAttributes|Open|OpenWrite)\b"
        + @"|\bnew\s+FileStream\b|\bFileStream\s*\(|\bStreamWriter\b|\bFileInfo\([^)]*\)\.(Delete|Create|MoveTo|CopyTo)\b|\.MoveTo\(|\.CopyTo\("
    )

[<Fact>]
let ``F# sources write only through PathSafety (allow-list: per-user state)`` () =
    let src = Path.Combine(root (), "src", "Agentic.Tool")
    let hits =
        [ for f in Directory.GetFiles(src, "*.fs") |> Array.sort do
              let name = Path.GetFileName f
              if name <> fsHelper && not (fsAllowList.ContainsKey name) then
                  for (n, l) in codeLines "//" f do
                      if fsRaw.IsMatch l then yield $"{name}:{n}: {l.Trim()}" ]
    Assert.True(hits.IsEmpty, "raw write calls outside PathSafety.fs (route them through PathSafety.SafeFile/SafeDir):\n" + String.Join("\n", hits))

[<Fact>]
let ``the F# allow-list names only files that exist and still need it`` () =
    let src = Path.Combine(root (), "src", "Agentic.Tool")
    for KeyValue(name, _) in fsAllowList do
        let f = Path.Combine(src, name)
        Assert.True(File.Exists f, $"allow-listed {name} does not exist")
        Assert.True(codeLines "//" f |> Array.exists (fun (_, l) -> fsRaw.IsMatch l), $"allow-listed {name} has no raw write any more: drop it from the list")

// ---------------------------------------------------------------------------
// pwsh: the scripts apply installs into .agents/scripts/ (and install's scaffold), plus every lib file
// ---------------------------------------------------------------------------

let private psHelper = "SafeIO.ps1"

/// Explicit allow-list (empty): every installed script writes through SafeIO.ps1.
let psAllowList : Map<string, string> = Map.empty

let installedScripts () =
    let s = Path.Combine(root (), "scripts")
    [ for n in [ "sync-to-host"; "verify-pipeline"; "dashboard"; "session-ui"; "tools-check" ] do
          yield Path.Combine(s, n + ".ps1")
      yield! Directory.GetFiles(Path.Combine(s, "lib"), "*.ps1") |> Array.sort ]

let private psRaw =
    Regex(
        @"(?i)\b(Set-Content|Out-File|Add-Content|Copy-Item|Move-Item|Remove-Item|New-Item|Rename-Item|Clear-Content)\b"
        + @"|\[(System\.)?IO\.(File|Directory)\]::Create\s*\(|\]::(WriteAll\w*|AppendAll\w*|Delete|Move|Copy|Replace|CreateDirectory|CreateSymbolicLink|OpenWrite)\s*\("
    )

[<Fact>]
let ``installed pwsh scripts write only through SafeIO.ps1`` () =
    let hits =
        [ for f in installedScripts () do
              let name = Path.GetFileName f
              Assert.True(File.Exists f, $"installed script missing: {f}")
              if name <> psHelper && not (psAllowList.ContainsKey name) then
                  for (n, l) in codeLines "#" f do
                      if psRaw.IsMatch l then yield $"{name}:{n}: {l.Trim()}" ]
    Assert.True(hits.IsEmpty, "raw writes outside scripts/lib/SafeIO.ps1 (use New-SafeDirectory, Write-SafeText, Copy-SafeFile, Copy-SafeTree, Remove-SafeTree, Remove-SafeLink, New-SafeLink):\n" + String.Join("\n", hits))

// ---------------------------------------------------------------------------
// pwsh: no shipped script assigns a read-only or automatic variable (E3b)
// ---------------------------------------------------------------------------

/// `$home = ...` fails every call ($HOME is read-only); `$host`, `$args`, `$input`, `$PID`, `$error`, `$matches`
/// are automatic variables a script must not reuse: as an assignment target, a parameter name or a foreach variable.
let private psAutomaticAssign =
    Regex(
        @"(?i)(?<![\w:])\$(home|host|input|args|pid|error|matches)\s*(=(?!=)|\+=)"
        + @"|(?i)foreach\s*\(\s*\$(home|host|input|args|pid|error|matches)\s+in\b"
        + @"|(?i)\[[\w.\[\]]+\]\s*\$(home|host|input|args|pid|error|matches)\s*[,)=]"
    )

/// Every pwsh file the catalog ships (core/, packs/, scripts/).
let private shippedPwsh () =
    [ for d in [ "core"; "packs"; "scripts" ] do
          let dir = Path.Combine(root (), d)
          if Directory.Exists dir then
              for pattern in [ "*.ps1"; "*.psm1" ] do
                  yield! Directory.GetFiles(dir, pattern, SearchOption.AllDirectories) ]
    |> List.sort

[<Fact>]
let ``shipped pwsh never assigns $home, $host or another automatic variable`` () =
    let hits =
        [ for f in shippedPwsh () do
              for (n, l) in codeLines "#" f do
                  if psAutomaticAssign.IsMatch l then yield $"{Path.GetRelativePath(root (), f)}:{n}: {l.Trim()}" ]
    Assert.True(hits.IsEmpty, "automatic variable assigned or reused (rename it, e.g. $pipelineHome):\n" + String.Join("\n", hits))
    // the scan itself catches the E3b line
    Assert.Matches(psAutomaticAssign, "$home = Get-PipelineHome")
    Assert.Matches(psAutomaticAssign, "    $Host = 'x'")
    Assert.Matches(psAutomaticAssign, "param([string[]]$Args)")
    Assert.DoesNotMatch(psAutomaticAssign, "$pipelineHome = Get-PipelineHome")
    Assert.DoesNotMatch(psAutomaticAssign, "if ($home -eq $x) { }")
    Assert.DoesNotMatch(psAutomaticAssign, "$env:HOME = 'x'")

[<Fact>]
let ``apply installs the scripts the pwsh scan covers`` () =
    let apply = File.ReadAllText(Path.Combine(root (), "src", "Agentic.Tool", "Apply.fs"))
    let m = Regex.Match(apply, @"for scriptName in \[ ([^\]]+) \]")
    Assert.True(m.Success)
    let names = m.Groups[1].Value.Split(';') |> Array.map (fun x -> x.Trim().Trim('"')) |> Set.ofArray
    Assert.Equal<Set<string>>(set [ "sync-to-host"; "verify-pipeline"; "dashboard"; "session-ui"; "tools-check" ], names)
