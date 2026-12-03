#Requires -Version 7.0
<#
.SYNOPSIS
  Readiness step of the agent-step micro lane (`specify-ready`): runs `agentic-tool tools check --lane <lane>` and,
  when it fails, says what is wrong and how to fix it.
.DESCRIPTION
  A bare "exit code 1" from a shell step does not tell an old `agentic-tool` binary (no `tools` command) from a
  missing tool. Works the same in pwsh on Windows and macOS/Linux; installed to `.agents/scripts/` by `agentic-tool apply`.
#>
param([string]$Lane = 'micro')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path

function Get-Ver([string]$text) {
    if ($text -match '(\d+)\.(\d+)\.(\d+)') { return [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])" }
    return $null
}

if (-not (Get-Command agentic-tool -ErrorAction SilentlyContinue)) {
    Write-Host 'FAIL agentic-tool is not on PATH: install or update it (scripts/install-local.ps1 in the ai-dev-pipeline checkout), then run: agentic-tool update'
    exit 1
}

$out = & agentic-tool tools check --lane $Lane 2>&1 | Out-String
$code = $LASTEXITCODE
if ($out.Trim()) { Write-Host $out.TrimEnd() }
if ($code -eq 0) { exit 0 }

$toolRaw = (& agentic-tool version 2>&1 | Out-String).Trim()
$catalogRaw = ''
$manifest = Join-Path $root 'pipeline.manifest.json'
if (Test-Path $manifest) {
    try { $catalogRaw = [string]((Get-Content $manifest -Raw | ConvertFrom-Json).catalog_version) } catch { $catalogRaw = '' }
}
$toolVer = Get-Ver $toolRaw
$catalogVer = Get-Ver $catalogRaw
$noVerb = $out -match 'unknown command'

if ($noVerb) {
    # `agentic-tool version` prints the catalog version of the tool's home, not the binary's, so no version is named here.
    Write-Host "FAIL the agentic-tool binary on PATH has no 'tools' command: it is older than this catalog ($catalogRaw). Update the tool (scripts/install-local.ps1 in the ai-dev-pipeline checkout), then run: agentic-tool update"
} elseif ($toolVer -and $catalogVer -and $toolVer -lt $catalogVer) {
    Write-Host "FAIL agentic-tool $toolRaw is older than catalog $catalogRaw`: update the tool (scripts/install-local.ps1 in the ai-dev-pipeline checkout), then run: agentic-tool update"
} else {
    Write-Host "FAIL 'agentic-tool tools check --lane $Lane' exited $code`: a required tool is missing or failed its probe (listed above); fix it, then run: agentic-tool tools check --lane $Lane"
}
exit 1
