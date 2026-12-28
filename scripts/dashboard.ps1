# dashboard.ps1 — thin call of `reins dashboard` (spec 020), kept for those who start the dashboard as a script.
# Usage:
#   pwsh ./scripts/dashboard.ps1
#   pwsh ./scripts/dashboard.ps1 -Port 8765 -RepoRoot /path/to/repo
#   pwsh ./scripts/dashboard.ps1 -Smoke
#   pwsh ./scripts/dashboard.ps1 -GenerateOnly
#   pwsh ./scripts/dashboard.ps1 -Serve
#   pwsh ./scripts/dashboard.ps1 -Detail /path/to/workspace
#
# Everything is done by the tool, which is read-only with respect to runs: see `reins help dashboard`.

[CmdletBinding()]   # an unknown parameter (e.g. the removed resume parameters) is an error, not ignored
param(
    [string]$RepoRoot = '',
    [int]$Port = 8765,
    [switch]$GenerateOnly,
    [switch]$Smoke,
    [switch]$Serve,
    [string]$Detail = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib/RunView.ps1')  # Get-AgenticToolCommand

# A reins from before spec 020 runs this script for `reins dashboard`: calling it back would never end.
if ($env:REINS_DASHBOARD_SCRIPT) {
    [Console]::Error.WriteLine('ERROR this reins is older than the dashboard script; update it: dotnet tool update -g Reins')
    exit 2
}

$tool = Get-AgenticToolCommand
if (-not $tool) {
    [Console]::Error.WriteLine('ERROR reins not found on PATH; install it: see docs/install.md')
    exit 2
}

$toolArgs = @($tool.Prefix) + @('dashboard', '--port', "$Port")
if ($RepoRoot) { $toolArgs += @('--target', $RepoRoot) }
if ($Detail) { $toolArgs += @('--detail', $Detail) }
if ($GenerateOnly) { $toolArgs += '--generate-only' }
if ($Smoke) { $toolArgs += '--smoke' }
if ($Serve) { $toolArgs += '--serve' }

$env:REINS_DASHBOARD_SCRIPT = '1'
try {
    & $tool.Exe @toolArgs
    $code = $LASTEXITCODE
} finally {
    $env:REINS_DASHBOARD_SCRIPT = $null
}
exit $code
