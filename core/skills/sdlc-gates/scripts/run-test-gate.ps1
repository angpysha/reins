# Tester gate: test.command from pipeline.manifest.json.
$ErrorActionPreference = 'Stop'

. "$PSScriptRoot/sdlc-session.ps1"   # Find-RepoRoot: depth-independent (runs from .agents/scripts/sdlc-gates/)
$repoRoot = Find-RepoRoot
Set-Location $repoRoot

# Script library: installed location first (.agents/scripts/lib/), catalog checkout second (scripts/lib/).
$pipelineLib = @(
    (Join-Path $repoRoot '.agents/scripts/lib/PipelineScripts.ps1'),
    (Join-Path $repoRoot 'scripts/lib/PipelineScripts.ps1')
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $pipelineLib) {
    Write-Host "FAIL: PipelineScripts.ps1 not found in $repoRoot/.agents/scripts/lib/ or $repoRoot/scripts/lib/ — run agentic-tool apply (or update) to install it"
    exit 1
}
. $pipelineLib

$manifest = Join-Path $repoRoot 'pipeline.manifest.json'
if (-not (Test-Path $manifest)) {
    Write-Host 'FAIL: pipeline.manifest.json not found'
    exit 1
}

$testCmd = Read-ManifestValue -ManifestPath $manifest -Keys @('test', 'command')
if ([string]::IsNullOrWhiteSpace($testCmd)) {
    Write-Host 'FAIL: no test.command in manifest'
    exit 1
}

Write-Host '=== Test Gate ==='
if (-not (Invoke-ManifestCommand $testCmd)) {
    Write-Host 'FAIL: tests failed'
    exit 1
}

Write-Host 'PASS: Test gate OK'
