# Tester gate: test.command from pipeline.manifest.json.
# In a workspace that lists its repositories (workspace.repos[]) every repo runs, or the one -Repo <id> names.
param([string]$Repo = '')
$ErrorActionPreference = 'Stop'

. "$PSScriptRoot/sdlc-session.ps1"   # Find-RepoRoot: depth-independent (runs from .agents/scripts/sdlc-gates/)
. "$PSScriptRoot/repo-gate.ps1"
$repoRoot = Resolve-GateRoot (Find-RepoRoot)
Set-Location $repoRoot

# Script library: installed location first (.agents/scripts/lib/), catalog checkout second (scripts/lib/).
$pipelineLib = @(
    (Join-Path $repoRoot '.agents/scripts/lib/PipelineScripts.ps1'),
    (Join-Path $repoRoot 'scripts/lib/PipelineScripts.ps1')
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $pipelineLib) {
    Write-Host "FAIL: PipelineScripts.ps1 not found in $repoRoot/.agents/scripts/lib/ or $repoRoot/scripts/lib/ — run reins apply (or update) to install it"
    exit 1
}
. $pipelineLib

$manifest = Join-Path $repoRoot 'pipeline.manifest.json'
if (-not (Test-Path $manifest)) {
    Write-Host 'FAIL: pipeline.manifest.json not found'
    exit 1
}

$oneRepo = $PSBoundParameters.ContainsKey('Repo')
$table = Get-RepoTable -ManifestPath $manifest
if ($table.Has -or $oneRepo) {
    exit (Invoke-RepoGate -Kind test -Root $repoRoot -Table $table -OneRepo $oneRepo -Repo $Repo)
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
