# dotnet-format.ps1 — apply or verify dotnet format for the repo.
# -Folder: the repo to format, in a workspace that lists several.
param([switch]$Verify, [string]$Folder = '')

$ErrorActionPreference = 'Stop'

function Find-RepoRoot {
    $start = $PSScriptRoot
    $dir = $start
    while ($dir -and $dir -ne '/') {
        if ((Test-Path (Join-Path $dir 'pipeline.manifest.json')) -or
            (Test-Path (Join-Path $dir 'AGENTS.md')) -or
            (Test-Path (Join-Path $dir '.git')) -or
            (Test-Path (Join-Path $dir '.agents/pipeline.home')) -or
            (Test-Path (Join-Path $dir '.beads'))) {
            return (Resolve-Path $dir).Path
        }
        $dir = Split-Path $dir -Parent
    }
    return (Resolve-Path (Join-Path $PSScriptRoot '../../../../')).Path
}

# The repo to work in (spec 021; the same text in every pack script that looks for a project): -Folder, else the variable
# REINS_REPO_FOLDER, else ''. A workspace that lists its repositories needs one of them: the first project found there may
# belong to another repo. A path that starts with a dot counts from the current folder, any other from the workspace.
function Resolve-RepoFolder {
    param([string]$Folder)
    $workspace = $PSScriptRoot
    while ($workspace -and -not (Test-Path -LiteralPath (Join-Path $workspace 'pipeline.manifest.json'))) {
        $workspace = Split-Path $workspace -Parent
    }
    $chosen = $Folder
    if (-not $chosen) { $chosen = $env:REINS_REPO_FOLDER }
    if ($chosen) {
        $base = (Get-Location).ProviderPath
        if ($workspace -and -not $chosen.StartsWith('.')) { $base = $workspace }
        $full = [IO.Path]::GetFullPath([IO.Path]::Combine($base, $chosen))
        if (-not (Test-Path -LiteralPath $full -PathType Container)) {
            Write-Host "FAIL: the folder of the repo does not exist: $full"
            exit 1
        }
        return $full
    }
    $repos = $null
    if ($workspace) {
        try { $repos = (Get-Content -LiteralPath (Join-Path $workspace 'pipeline.manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json).workspace.repos }
        catch { $repos = $null }
    }
    if ($repos) {
        $paths = (@($repos) | ForEach-Object { $_.path }) -join ', '
        Write-Host "FAIL: this workspace lists several repositories, and this script does not guess which one is meant. Name its folder: -Folder <path> (or set REINS_REPO_FOLDER). Listed: $paths"
        exit 1
    }
    return ''
}

$RepoRoot = Find-RepoRoot
$RepoFolder = Resolve-RepoFolder $Folder
$SearchRoot = $RepoRoot
if ($RepoFolder) { $SearchRoot = $RepoFolder }
Set-Location $SearchRoot

function Get-FormatCommandFromManifest {
    $manifest = Join-Path $RepoRoot 'pipeline.manifest.json'
    if (-not (Test-Path $manifest)) { return '' }
    $json = Get-Content $manifest -Raw | ConvertFrom-Json
    if ($json.format -and $json.format.command) {
        return [string]$json.format.command
    }
    return ''
}

# The `format` of the named repo in workspace.repos[]; not one that runs this script again.
function Get-RepoFormatCommand {
    $manifest = Join-Path $RepoRoot 'pipeline.manifest.json'
    if (-not (Test-Path $manifest)) { return '' }
    $json = Get-Content $manifest -Raw | ConvertFrom-Json
    foreach ($row in @($json.workspace.repos)) {
        if (-not $row -or -not $row.path -or -not $row.format) { continue }
        $path = [IO.Path]::GetFullPath([IO.Path]::Combine($RepoRoot, [string]$row.path)).TrimEnd('/', '\')
        if ($path -eq $RepoFolder.TrimEnd('/', '\') -and $row.format -notmatch 'dotnet-format\.ps1') { return [string]$row.format }
    }
    return ''
}

function Get-FormatTarget {
    $sln = Get-ChildItem -Path $SearchRoot -Recurse -Depth 3 -Include '*.sln', '*.slnx' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '[\\/]\.git[\\/]' } |
        Select-Object -First 1
    if ($sln) { return $sln.FullName }

    $csproj = Get-ChildItem -Path $SearchRoot -Recurse -Depth 3 -Filter '*.csproj' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '[\\/]\.git[\\/]' } |
        Select-Object -First 1
    if ($csproj) { return $csproj.FullName }
    return ''
}

# The format command of the workspace is written for its own folder, so it is not used for a named repo.
if ($RepoFolder) { $custom = Get-RepoFormatCommand } else { $custom = Get-FormatCommandFromManifest }
$target = Get-FormatTarget

if ($custom) {
    $formatCmd = $custom
}
elseif ($target) {
    if ($Verify) {
        $formatCmd = "dotnet format `"$target`" --verify-no-changes"
    }
    else {
        $formatCmd = "dotnet format `"$target`""
    }
}
else {
    $formatCmd = if ($Verify) { 'dotnet format --verify-no-changes' } else { 'dotnet format' }
}

Write-Host "=== dotnet format @ $SearchRoot ==="
Write-Host "+ $formatCmd"
Invoke-Expression $formatCmd
if ($LASTEXITCODE -ne 0) {
    Write-Host 'FAIL: dotnet format failed'
    exit 1
}

if ($Verify) { Write-Host 'PASS: dotnet format verify OK' }
else { Write-Host 'PASS: dotnet format applied' }
