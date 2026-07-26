# build-tool.ps1 — build (and optionally pack / install) Agentic.Tool
# Usage (from repo root):
#   pwsh ./scripts/build-tool.ps1
#   pwsh ./scripts/build-tool.ps1 -Pack
#   pwsh ./scripts/build-tool.ps1 -Pack -Install
#   pwsh ./scripts/build-tool.ps1 -Configuration Debug
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Pack,
    [switch]$Install,
    [switch]$Clean,
    [string]$ArtifactsDir = 'artifacts',
    [string]$Version = '0.8.4-local'
)

$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Project = Join-Path $RepoRoot 'src/Agentic.Tool/Agentic.Tool.fsproj'
$ArtifactsPath = Join-Path $RepoRoot $ArtifactsDir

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

Write-Host "=== Build Agentic.Tool ($Configuration) ==="
Invoke-DotNet @('build', $Project, '-c', $Configuration)

if ($Pack) {
    Write-Host "=== Pack to $ArtifactsPath ==="
    New-Item -ItemType Directory -Force -Path $ArtifactsPath | Out-Null
    $versionProp = "-p:Version=$Version"
    Invoke-DotNet @(
        'pack', $Project,
        '-c', $Configuration,
        '-o', $ArtifactsPath,
        $versionProp
    )

    $nupkg = Get-ChildItem -Path $ArtifactsPath -Filter 'Agentic.Tool.*.nupkg' |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($nupkg) {
        Write-Host "OK package: $($nupkg.FullName)"
    }
}

if ($Install) {
    if (-not $Pack) {
        Write-Error '-Install requires -Pack (local feed is ./artifacts)'
        exit 1
    }

    Write-Host "=== Install global tool (Agentic.Tool $Version) ==="

    $installed = dotnet tool list -g 2>$null | Select-String 'Agentic.Tool'
    if ($installed) {
        Write-Host ">> dotnet tool uninstall -g Agentic.Tool"
        & dotnet tool uninstall -g Agentic.Tool
        if ($LASTEXITCODE -ne 0) {
            throw 'dotnet tool uninstall failed'
        }
    }

    Invoke-DotNet @(
        'tool', 'install', '-g', 'Agentic.Tool',
        '--add-source', $ArtifactsPath,
        '--version', $Version
    )

    Write-Host '>> agentic-tool version'
    & agentic-tool version
    if ($LASTEXITCODE -ne 0) {
        throw 'agentic-tool not on PATH after install'
    }
}

Write-Host 'OK build-tool complete'
if (-not $Pack -and -not $Install) {
    Write-Host 'Tip: pwsh ./scripts/build-tool.ps1 -Pack -Install'
}
