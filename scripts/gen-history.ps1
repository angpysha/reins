#!/usr/bin/env pwsh
# gen-history.ps1 — regenerate core/migrations/history.yml: content hashes of every committed version of the
# catalog skills, core agents and rules, read from the git history of this checkout (read-only git:
# `git log`, `git ls-tree`, `git cat-file`). The tool reads the file to tell a copy an older apply/sync made
# (removed or refreshed on update) from one the user edited (kept or moved). Run it before a release, after
# committing catalog changes; the output is deterministic (sorted, LF, no timestamps). Hashes the file holds
# already are kept, also when their commits are gone (a squashed branch).
#
# Hash definitions: see the header of src/Agentic.Tool/History.fs (the two must agree byte for byte).
#   -HashDir <folder>  print the tree hash of a folder instead (cross-check with the F# side).
#   -Check             regenerate in memory and compare with $Out: exit 1 (one line naming the fix) when they
#                      differ, exit 0 when equal. Writes nothing. Run it before every release.
param(
    [string]$Out = (Join-Path $PSScriptRoot '../core/migrations/history.yml'),
    [string]$HashDir = '',
    [switch]$Check
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Get-Lf([byte[]]$bytes) {
    $ms = [IO.MemoryStream]::new($bytes.Length)
    for ($i = 0; $i -lt $bytes.Length; $i++) {
        if ($bytes[$i] -eq 13 -and $i + 1 -lt $bytes.Length -and $bytes[$i + 1] -eq 10) { continue }
        $ms.WriteByte($bytes[$i])
    }
    return , $ms.ToArray()
}

function Get-Hex([byte[]]$bytes) {
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

function Get-FileHashLf([byte[]]$bytes) { return Get-Hex (Get-Lf $bytes) }

function Get-AgentHash([byte[]]$bytes) {
    $b = Get-Lf $bytes
    if ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF) { $b = $b[3..($b.Length - 1)] }
    $t = [Text.UTF8Encoding]::new($false).GetString($b).Replace("`r`n", "`n").TrimStart([char]0xFEFF).Trim()
    return Get-Hex ([Text.UTF8Encoding]::new($false).GetBytes($t))
}

# files: list of @(rel, fileHash)
function Get-TreeHash($files) {
    $lines = [string[]]@($files | ForEach-Object { $_[0].Replace('\', '/') + "`t" + $_[1] + "`n" })
    [Array]::Sort($lines, [StringComparer]::Ordinal)
    return Get-Hex ([Text.UTF8Encoding]::new($false).GetBytes([string]::Concat($lines)))
}

if ($HashDir) {
    $full = (Resolve-Path -LiteralPath $HashDir).Path
    $files = @(Get-ChildItem -LiteralPath $full -Recurse -File -Force | ForEach-Object {
            , @([IO.Path]::GetRelativePath($full, $_.FullName), (Get-FileHashLf ([IO.File]::ReadAllBytes($_.FullName))))
        })
    Write-Output (Get-TreeHash $files)
    exit 0
}

function Invoke-GitBytes([string[]]$GitArgs) {
    $psi = [Diagnostics.ProcessStartInfo]::new('git')
    foreach ($a in $GitArgs) { $psi.ArgumentList.Add($a) }
    $psi.WorkingDirectory = $root
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($psi)
    $ms = [IO.MemoryStream]::new()
    $errTask = $p.StandardError.ReadToEndAsync()
    $p.StandardOutput.BaseStream.CopyTo($ms)
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw "git $($GitArgs -join ' ') failed: $($errTask.Result)" }
    return , $ms.ToArray()
}

function Invoke-GitText([string[]]$GitArgs) {
    return [Text.UTF8Encoding]::new($false).GetString((Invoke-GitBytes $GitArgs))
}

$paths = @('core/skills', 'packs', 'core/agents', 'core/rules')
$commits = @((Invoke-GitText (@('log', '--format=%H', '--') + $paths)).Split("`n", [StringSplitOptions]::RemoveEmptyEntries))
$blobFile = @{}
$blobAgent = @{}
$skills = @{}
$agents = @{}
$rules = @{}
function Add-Hash($map, [string]$name, [string]$hash) {
    if (-not $map.ContainsKey($name)) { $map[$name] = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal) }
    [void]$map[$name].Add($hash)
}

# What the file holds already stays: a squashed branch has no commits of the versions that were released from it.
if (Test-Path -LiteralPath $Out) {
    $sections = @{ skills = $skills; agents = $agents; rules = $rules }
    $map = $null; $name = $null
    foreach ($line in [IO.File]::ReadAllLines($Out)) {
        if ($line -cmatch '^(skills|agents|rules):$') { $map = $sections[$Matches[1]]; $name = $null }
        elseif ($map -and $line -cmatch '^  (\S.*):$') { $name = $Matches[1] }
        elseif ($name -and $line -cmatch '^    - ([0-9a-f]{64})$') { Add-Hash $map $name $Matches[1] }
    }
}

foreach ($c in $commits) {
    $listing = Invoke-GitText (@('ls-tree', '-r', '-z', $c, '--') + $paths)
    $trees = @{}   # skill key -> list of @(rel, hash)
    foreach ($rec in $listing.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
        $meta, $path = $rec.Split("`t", 2)
        $mode, $type, $sha = $meta.Split(' ')
        if ($type -ne 'blob' -or $mode -eq '120000') { continue }
        $seg = $path.Split('/')
        $skillName = $null; $rel = $null; $skillKey = $null
        if ($seg.Length -ge 4 -and $seg[0] -eq 'core' -and $seg[1] -eq 'skills') {
            $skillName = $seg[2]; $rel = ($seg[3..($seg.Length - 1)] -join '/'); $skillKey = "core/$skillName"
        }
        elseif ($seg.Length -ge 5 -and $seg[0] -eq 'packs' -and $seg[2] -eq 'skills') {
            $skillName = $seg[3]; $rel = ($seg[4..($seg.Length - 1)] -join '/'); $skillKey = "packs/$($seg[1])/$skillName"
        }
        if ($skillName) {
            if (-not $blobFile.ContainsKey($sha)) { $blobFile[$sha] = Get-FileHashLf (Invoke-GitBytes @('cat-file', 'blob', $sha)) }
            if (-not $trees.ContainsKey($skillKey)) { $trees[$skillKey] = [Collections.Generic.List[object]]::new() }
            $trees[$skillKey].Add(@($rel, $blobFile[$sha]))
            continue
        }
        if ($seg.Length -eq 3 -and $seg[0] -eq 'core' -and $seg[1] -eq 'agents' -and $seg[2].EndsWith('.md')) {
            if (-not $blobAgent.ContainsKey($sha)) { $blobAgent[$sha] = Get-AgentHash (Invoke-GitBytes @('cat-file', 'blob', $sha)) }
            Add-Hash $agents $seg[2].Substring(0, $seg[2].Length - 3) $blobAgent[$sha]
            continue
        }
        $ruleFile = $null
        if ($seg.Length -eq 3 -and $seg[0] -eq 'core' -and $seg[1] -eq 'rules') { $ruleFile = $seg[2] }
        elseif ($seg.Length -eq 4 -and $seg[0] -eq 'packs' -and $seg[2] -eq 'rules') { $ruleFile = $seg[3] }
        if ($ruleFile) {
            if (-not $blobFile.ContainsKey($sha)) { $blobFile[$sha] = Get-FileHashLf (Invoke-GitBytes @('cat-file', 'blob', $sha)) }
            Add-Hash $rules $ruleFile $blobFile[$sha]
        }
    }
    foreach ($k in $trees.Keys) {
        Add-Hash $skills ($k.Split('/')[-1]) (Get-TreeHash $trees[$k])
    }
}

$sb = [Text.StringBuilder]::new()
[void]$sb.Append("# Generated by scripts/gen-history.ps1 from the git history of the catalog; do not edit by hand.`n")
[void]$sb.Append("# Hashes of every committed version of the catalog skills (tree hash), core agents (agent hash) and rules`n")
[void]$sb.Append("# (file hash), by name; definitions in src/Agentic.Tool/History.fs. update uses them to tell a copy an older`n")
[void]$sb.Append("# apply or sync made (removed or refreshed) from one the user edited (kept or moved, with a WARN).`n")
[void]$sb.Append("# A hash is only ever added: the commits of a released version may be gone.`n")
[void]$sb.Append("version: 1`n")
foreach ($section in @(@('skills', $skills), @('agents', $agents), @('rules', $rules))) {
    $name, $map = $section
    [void]$sb.Append("${name}:`n")
    $keys = [string[]]@($map.Keys)
    [Array]::Sort($keys, [StringComparer]::Ordinal)
    foreach ($k in $keys) {
        [void]$sb.Append("  ${k}:`n")
        foreach ($h in $map[$k]) { [void]$sb.Append("    - $h`n") }
    }
}
$text = $sb.ToString()
if ($Check) {
    $current = if (Test-Path -LiteralPath $Out) { [IO.File]::ReadAllText($Out, [Text.UTF8Encoding]::new($false)) } else { '' }
    if ($current -ceq $text) {
        Write-Host "OK core/migrations/history.yml is current ($($commits.Count) commit(s))"
        exit 0
    }
    Write-Host "FAIL core/migrations/history.yml is out of date with the git history of the catalog; fix: pwsh scripts/gen-history.ps1 (then commit core/migrations/history.yml)"
    exit 1
}
$dir = Split-Path $Out -Parent
New-Item -ItemType Directory -Force -Path $dir | Out-Null
[IO.File]::WriteAllText($Out, $text, [Text.UTF8Encoding]::new($false))
Write-Host "OK wrote $Out ($($skills.Count) skill(s), $($agents.Count) agent(s), $($rules.Count) rule file(s), $($commits.Count) commit(s))"
