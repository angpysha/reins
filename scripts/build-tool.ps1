# build-tool.ps1 — build (and optionally pack / install) Agentic.Tool
# Usage (from repo root):
#   pwsh ./scripts/build-tool.ps1
#   pwsh ./scripts/build-tool.ps1 -Pack
#   pwsh ./scripts/build-tool.ps1 -Pack -Install
#   pwsh ./scripts/build-tool.ps1 -Configuration Debug
#   pwsh ./scripts/build-tool.ps1 -Pack -Version 0.11.1-beta.1 -ArtifactsDir /tmp/out -RepositoryUrl https://github.com/<owner>/<repo>
#
# Version: the root VERSION file is the single source. Without -Version the package is <VERSION>-local
# (the same value the fsproj computes); the release workflow passes the tag version (e.g. 0.11.1-beta.1).
# -Pack builds the dashboard page in web/ first (npm, Node 22.12 or newer); a build without -Pack does not need Node.
# -ArtifactsDir may be relative to the repo root or absolute.
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Pack,
    [switch]$Install,
    [switch]$Clean,
    [string]$ArtifactsDir = 'artifacts',
    [string]$Version = '',
    [string]$RepositoryUrl = ''
)

$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Project = Join-Path $RepoRoot 'src/Agentic.Tool/Agentic.Tool.fsproj'
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsDir, $RepoRoot)
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = ([IO.File]::ReadAllText((Join-Path $RepoRoot 'VERSION'))).Trim() + '-local'
}

if (-not (Test-Path $Project)) {
    Write-Error "Project not found: $Project"
    exit 1
}

function Invoke-DotNet {
    param([string[]]$DotnetArgs)
    Write-Host ">> dotnet $($DotnetArgs -join ' ')"
    & dotnet @DotnetArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet failed with exit code $LASTEXITCODE"
    }
}

Set-Location $RepoRoot

if ($Clean) {
    Invoke-DotNet @('clean', $Project, '-c', $Configuration)
}

if ($Pack) {
    # The package ships the dashboard page (spec 020, FR-025).
    if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
        throw 'npm not found: the package ships the dashboard page, which is built in web/ with Node 22.12 or newer. Install Node (https://nodejs.org), then run this again.'
    }
    Write-Host '=== Build the dashboard page (web/) ==='
    Push-Location (Join-Path $RepoRoot 'web')
    try {
        foreach ($npmArgs in @(@('ci'), @('run', 'build'))) {
            Write-Host ">> npm $($npmArgs -join ' ')"
            & npm @npmArgs
            if ($LASTEXITCODE -ne 0) { throw "npm $($npmArgs -join ' ') failed with exit code $LASTEXITCODE" }
        }
    } finally {
        Pop-Location
    }
}

Write-Host "=== Build Agentic.Tool ($Configuration) ==="
Invoke-DotNet @('build', $Project, '-c', $Configuration)

if ($Pack) {
    Write-Host "=== Pack to $ArtifactsPath ==="
    New-Item -ItemType Directory -Force -Path $ArtifactsPath | Out-Null
    $packArgs = @(
        'pack', $Project,
        '-c', $Configuration,
        '-o', $ArtifactsPath,
        "-p:Version=$Version"
    )
    if (-not [string]::IsNullOrWhiteSpace($RepositoryUrl)) {
        $packArgs += "-p:RepositoryUrl=$RepositoryUrl"
        $packArgs += "-p:PackageProjectUrl=$RepositoryUrl"
    }
    Invoke-DotNet $packArgs

    $nupkg = Join-Path $ArtifactsPath "Reins.$Version.nupkg"
    if (-not (Test-Path -LiteralPath $nupkg)) {
        throw "expected package not found: $nupkg"
    }
    Write-Host "OK package: $nupkg"
}

if ($Install) {
    if (-not $Pack) {
        Write-Error '-Install requires -Pack (local feed is ./artifacts)'
        exit 1
    }

    Write-Host "=== Install global tool (Reins $Version) ==="

    $installed = dotnet tool list -g 2>$null | Select-String 'Reins'
    if ($installed) {
        Write-Host ">> dotnet tool uninstall -g Reins"
        & dotnet tool uninstall -g Reins
        if ($LASTEXITCODE -ne 0) {
            throw 'dotnet tool uninstall failed'
        }
    }

    Invoke-DotNet @(
        'tool', 'install', '-g', 'Reins',
        '--add-source', $ArtifactsPath,
        '--version', $Version
    )

    Write-Host '>> reins version'
    & reins version
    if ($LASTEXITCODE -ne 0) {
        throw 'reins not on PATH after install'
    }
}

Write-Host 'OK build-tool complete'
if (-not $Pack -and -not $Install) {
    Write-Host 'Tip: pwsh ./scripts/build-tool.ps1 -Pack -Install'
}
