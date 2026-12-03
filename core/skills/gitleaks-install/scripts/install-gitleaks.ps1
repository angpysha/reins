#!/usr/bin/env pwsh
# install-gitleaks.ps1 - install gitleaks (>= 8.20.0), the secret scanner the pipeline requires.
# Human-run. brew on macOS, winget (else scoop) on Windows, instructions elsewhere. Writes nothing in the project.
[CmdletBinding()]
param(
    [switch]$Force,    # reinstall/upgrade even when a good version is on PATH
    [switch]$DryRun,
    [switch]$Help
)

$ErrorActionPreference = 'Stop'
$MinVersion = [version]'8.20.0'
$Releases = 'https://github.com/gitleaks/gitleaks/releases'

if ($Help) {
    Write-Host @"
Usage: install-gitleaks.ps1 [-Force] [-DryRun]
Exit codes: 0 gitleaks >= $MinVersion on PATH, 1 no package manager (instructions printed), 2 install failed or version too old.
"@
    exit 0
}

function Get-GitleaksVersion {
    $cmd = Get-Command gitleaks -ErrorAction SilentlyContinue
    if (-not $cmd) { return $null }
    try {
        $out = (& gitleaks version 2>$null | Out-String)
        if ($out -match '(\d+\.\d+\.\d+)') { return [version]$Matches[1] }
    } catch { }
    return [version]'0.0.0'
}

function Invoke-Step {
    param([string]$Exe, [string[]]$Arguments)
    if ($DryRun) { Write-Host "DRY-RUN $Exe $($Arguments -join ' ')"; return 0 }
    & $Exe @Arguments
    return $LASTEXITCODE
}

$current = Get-GitleaksVersion
if ($current -and $current -ge $MinVersion -and -not $Force) {
    Write-Host "OK gitleaks $current already installed: $((Get-Command gitleaks).Source)"
    exit 0
}
if ($current) { Write-Host "gitleaks $current found; the pipeline needs >= $MinVersion" }

$code = $null
if ($IsMacOS) {
    if (Get-Command brew -ErrorAction SilentlyContinue) {
        $verb = if ($current) { 'upgrade' } else { 'install' }
        $code = Invoke-Step 'brew' @($verb, 'gitleaks')
    }
}
elseif ($IsWindows) {
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        $verb = if ($current) { 'upgrade' } else { 'install' }
        $code = Invoke-Step 'winget' @($verb, '--id', 'Gitleaks.Gitleaks', '-e')
    }
    elseif (Get-Command scoop -ErrorAction SilentlyContinue) {
        $verb = if ($current) { 'update' } else { 'install' }
        $code = Invoke-Step 'scoop' @($verb, 'gitleaks')
    }
}

if ($null -eq $code) {
    [Console]::Error.WriteLine("No supported package manager found (brew on macOS, winget or scoop on Windows).")
    [Console]::Error.WriteLine("Install gitleaks >= $MinVersion from $Releases and put 'gitleaks' on PATH, then run: agentic-tool tools check")
    exit 1
}
if ($DryRun) { exit 0 }
if ($code -ne 0) { [Console]::Error.WriteLine("ERROR the package manager exited $code; install gitleaks >= $MinVersion from $Releases"); exit 2 }

$after = Get-GitleaksVersion
if (-not $after) { [Console]::Error.WriteLine("ERROR 'gitleaks' is not on PATH after the install: restart the shell, then run agentic-tool tools check"); exit 2 }
if ($after -lt $MinVersion) { [Console]::Error.WriteLine("ERROR gitleaks $after is older than $MinVersion; install a newer release from $Releases"); exit 2 }
Write-Host "OK gitleaks $after ready"
exit 0
