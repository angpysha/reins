# install-local.ps1 — install Agentic.Tool globally from ./artifacts (local NuGet feed).
# Usage (from repo root):
#   pwsh ./scripts/install-local.ps1
#   pwsh ./scripts/install-local.ps1 -SkipBuild
#   pwsh ./scripts/install-local.ps1 -Configuration Debug
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$SkipBuild,
    [switch]$Clean,
    [string]$ArtifactsDir = 'artifacts',
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Project = Join-Path $RepoRoot 'src/Agentic.Tool/Agentic.Tool.fsproj'

if (-not (Test-Path -LiteralPath $Project)) { throw "Project not found: $Project" }
if ([string]::IsNullOrWhiteSpace($Version)) {
    # single version source: root VERSION file; local builds carry the -local suffix
    $Version = ([IO.File]::ReadAllText((Join-Path $RepoRoot 'VERSION'))).Trim() + '-local'
}

if (-not $SkipBuild) {
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'build.ps1') `
        -Configuration $Configuration `
        -Clean:$Clean `
        -ArtifactsDir $ArtifactsDir `
        -Version $Version
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsDir, $RepoRoot)
$nupkg = Join-Path $ArtifactsPath "Agentic.Tool.$Version.nupkg"
if (-not (Test-Path $nupkg)) {
    Write-Error "Package not found: $nupkg (run without -SkipBuild or pwsh ./scripts/build.ps1 first)"
    exit 1
}

Write-Host "=== Install global tool (Agentic.Tool $Version) ==="

$installed = dotnet tool list -g 2>$null | Select-String 'Agentic.Tool'
if ($installed) {
    Write-Host '>> dotnet tool uninstall -g Agentic.Tool'
    & dotnet tool uninstall -g Agentic.Tool
    if ($LASTEXITCODE -ne 0) {
        throw 'dotnet tool uninstall failed'
    }
}

Write-Host ">> dotnet tool install -g Agentic.Tool --add-source $ArtifactsPath --version $Version"
& dotnet tool install -g Agentic.Tool --add-source $ArtifactsPath --version $Version
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet tool install failed'
}

Write-Host '>> agentic-tool version'
& agentic-tool version
if ($LASTEXITCODE -ne 0) {
    throw 'agentic-tool not on PATH after install'
}

Write-Host "OK installed Agentic.Tool $Version from $nupkg"
exit 0
