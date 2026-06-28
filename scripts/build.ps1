# build.ps1 — build Agentic.Tool and create local NuGet package (./artifacts).
# Usage (from repo root):
#   pwsh ./scripts/build.ps1
#   pwsh ./scripts/build.ps1 -Configuration Debug
#   pwsh ./scripts/build.ps1 -Clean
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Clean,
    [string]$ArtifactsDir = 'artifacts',
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Project = Join-Path $RepoRoot 'src/Agentic.Tool/Agentic.Tool.fsproj'

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projXml = Get-Content $Project
    $Version = ($projXml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Could not read Version from $Project"
    }
}

& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'build-tool.ps1') `
    -Configuration $Configuration `
    -Pack `
    -Clean:$Clean `
    -ArtifactsDir $ArtifactsDir `
    -Version $Version

exit $LASTEXITCODE
