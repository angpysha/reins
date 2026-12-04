#!/usr/bin/env pwsh
# install-git-hooks.ps1 — one-time step after cloning ai-dev-pipeline: activate the versioned git hooks.
# Sets `git config core.hooksPath .githooks` for this clone (the pre-commit hook there scans staged changes
# with gitleaks) and checks that gitleaks >= 8.20.0 is on PATH. Idempotent. If core.hooksPath already points
# somewhere else it stops and changes nothing.
#   pwsh ./scripts/install-git-hooks.ps1
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$minGitleaks = [version]'8.20.0'
$wanted = '.githooks'

function Invoke-Git([string[]]$GitArgs) {
    $out = & git -C $repoRoot @GitArgs 2>$null
    return @{ Code = $LASTEXITCODE; Out = (($out | Out-String).Trim()) }
}

if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    Write-Output 'FAIL git is not on PATH'
    exit 1
}
$top = Invoke-Git @('rev-parse', '--show-toplevel')
if ($top.Code -ne 0) {
    Write-Output "FAIL $repoRoot is not a git work tree"
    exit 1
}
if (-not (Test-Path -LiteralPath (Join-Path $repoRoot "$wanted/pre-commit"))) {
    Write-Output "FAIL $wanted/pre-commit is missing in $repoRoot"
    exit 1
}

$hookState = 'unknown'
# The effective value, wherever it is set (local, global, system): any other value is the user's, never overwritten.
$current = Invoke-Git @('config', '--get', 'core.hooksPath')
if ($current.Code -eq 0 -and $current.Out -ne '') {
    $normalized = $current.Out.Replace('\', '/').TrimEnd('/')
    if ($normalized -eq $wanted -or $normalized -eq "./$wanted") {
        $hookState = "already active (core.hooksPath = $($current.Out))"
    }
    else {
        $origin = (Invoke-Git @('config', '--show-origin', '--get', 'core.hooksPath')).Out
        Write-Output "STOP core.hooksPath is already set to '$($current.Out)' ($origin); not overwriting it."
        Write-Output "     Add the gitleaks line from $wanted/pre-commit to that hook yourself, or run: git config core.hooksPath $wanted"
        exit 1
    }
}
else {
    $set = Invoke-Git @('config', '--local', 'core.hooksPath', $wanted)
    if ($set.Code -ne 0) {
        Write-Output 'FAIL git config --local core.hooksPath .githooks failed'
        exit 1
    }
    $hookState = "activated (core.hooksPath = $wanted)"
}
Write-Output "OK   git hooks: $hookState"

$gitleaks = Get-Command gitleaks -ErrorAction SilentlyContinue
if (-not $gitleaks) {
    Write-Output "FAIL gitleaks is not on PATH: every commit will be refused until it is installed (>= $minGitleaks)."
    Write-Output '     macOS: brew install gitleaks | Windows: winget install --id Gitleaks.Gitleaks -e | other: https://github.com/gitleaks/gitleaks/releases'
    exit 1
}
$raw = ((& $gitleaks.Source version 2>$null) | Out-String).Trim()
$m = [regex]::Match($raw, '(\d+)\.(\d+)\.(\d+)')
if (-not $m.Success) {
    Write-Output "FAIL cannot read the gitleaks version (output: '$raw'); need >= $minGitleaks"
    exit 1
}
$found = [version]"$($m.Groups[1].Value).$($m.Groups[2].Value).$($m.Groups[3].Value)"
if ($found -lt $minGitleaks) {
    Write-Output "FAIL gitleaks ${found} is older than ${minGitleaks}; update it, or commits may be scanned incorrectly"
    exit 1
}
Write-Output "OK   gitleaks $found (>= $minGitleaks) at $($gitleaks.Source)"
exit 0
