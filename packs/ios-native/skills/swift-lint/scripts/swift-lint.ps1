# swift-lint.ps1 — SwiftLint + swift-format runner (lint / format / check).
# Modes:
#   format : swift-format in place + SwiftLint autocorrect (--fix)        [writes files]
#   lint   : SwiftLint (strict) — CI gate, non-zero on any violation       [read-only]
#   check  : swift-format --lint + SwiftLint strict                        [read-only]
# Usage (from repo root, PowerShell Core):
#   pwsh .agents/skills/swift-lint/scripts/swift-lint.ps1 -Mode lint
#   pwsh .agents/skills/swift-lint/scripts/swift-lint.ps1 -Mode format -Paths Sources Tests
param(
    [ValidateSet('format', 'lint', 'check')]
    [string]$Mode = 'lint',
    [string[]]$Paths = @('.'),
    [string]$SwiftLintConfig = '.swiftlint.yml',
    [string]$SwiftFormatConfig = '.swift-format.json',
    [string]$Folder = ''   # the repo to check (else REINS_REPO_FOLDER), in a workspace that lists several
)

$ErrorActionPreference = 'Stop'

# The repo to work in (spec 021; the same text in every pack script that looks for a project): -Folder, else the variable
# REINS_REPO_FOLDER, else ''. A workspace that lists its repositories needs one of them: the first project found there may
# belong to another repo. A path that starts with a dot counts from the current folder, any other from the workspace.
function Resolve-RepoFolder {
    param([string]$Folder)
    $workspace = $PSScriptRoot
    while ($workspace -and -not (Test-Path -LiteralPath (Join-Path $workspace 'pipeline.manifest.json'))) {
        $workspace = Split-Path $workspace -Parent
    }
    $chosen = $Folder
    if (-not $chosen) { $chosen = $env:REINS_REPO_FOLDER }
    if ($chosen) {
        $base = (Get-Location).ProviderPath
        if ($workspace -and -not $chosen.StartsWith('.')) { $base = $workspace }
        $full = [IO.Path]::GetFullPath([IO.Path]::Combine($base, $chosen))
        if (-not (Test-Path -LiteralPath $full -PathType Container)) {
            Write-Host "FAIL: the folder of the repo does not exist: $full"
            exit 1
        }
        return $full
    }
    $repos = $null
    if ($workspace) {
        try { $repos = (Get-Content -LiteralPath (Join-Path $workspace 'pipeline.manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json).workspace.repos }
        catch { $repos = $null }
    }
    if ($repos) {
        $paths = (@($repos) | ForEach-Object { $_.path }) -join ', '
        Write-Host "FAIL: this workspace lists several repositories, and this script does not guess which one is meant. Name its folder: -Folder <path> (or set REINS_REPO_FOLDER). Listed: $paths"
        exit 1
    }
    return ''
}

$repoFolder = Resolve-RepoFolder $Folder
if ($repoFolder) { Set-Location $repoFolder }

function Test-Command([string]$Name) {
    return [bool](Get-Command $Name -ErrorAction SilentlyContinue)
}

# Resolve swift-format invocation: prefer toolchain `swift format`, fall back to standalone
# binary. Returns the command plus the leading args ("prefix") that select the tool.
function Get-SwiftFormat {
    if (Test-Command 'swift') {
        & swift format --version *> $null   # exits 0 when the subcommand exists
        if ($LASTEXITCODE -eq 0) { return @{ Cmd = 'swift'; Prefix = @('format') } }
    }
    if (Test-Command 'swift-format') { return @{ Cmd = 'swift-format'; Prefix = @() } }
    return $null
}

# Run swift-format in the given sub-mode ('format' or 'lint'), splatting a real array.
function Invoke-SwiftFormat {
    param([hashtable]$Tool, [string]$SubMode, [string[]]$ExtraArgs)
    $sfArgs = @($Tool.Prefix) + @($SubMode) + $ExtraArgs
    & $Tool.Cmd @sfArgs
    return $LASTEXITCODE
}

$hasSwiftLint = Test-Command 'swiftlint'
$swiftFormat = Get-SwiftFormat
$failed = $false

$fmtConfigArgs = @()
if (Test-Path $SwiftFormatConfig) { $fmtConfigArgs = @('--configuration', $SwiftFormatConfig) }

$lintConfigArgs = @()
if (Test-Path $SwiftLintConfig) { $lintConfigArgs = @('--config', $SwiftLintConfig) }

Write-Host "=== swift-lint (mode: $Mode) ==="
if ($repoFolder) { Write-Host ">> folder: $repoFolder" }

switch ($Mode) {
    'format' {
        if ($swiftFormat) {
            Write-Host '>> swift-format (in place)'
            $code = Invoke-SwiftFormat -Tool $swiftFormat -SubMode 'format' `
                -ExtraArgs (@('--in-place', '--recursive') + $fmtConfigArgs + $Paths)
            if ($code -ne 0) { $failed = $true }
        }
        else {
            Write-Warning 'swift-format not found — skipping format. Install via Swift toolchain or `brew install swift-format`.'
        }
        if ($hasSwiftLint) {
            Write-Host '>> swiftlint --fix'
            & swiftlint --fix @lintConfigArgs
            # --fix returns non-zero if remaining violations; report but do not hard-fail format mode
        }
        else {
            Write-Warning 'swiftlint not found — skipping autocorrect. Install via `brew install swiftlint`.'
        }
    }
    'check' {
        if ($swiftFormat) {
            Write-Host '>> swift-format --lint (diff-only)'
            $code = Invoke-SwiftFormat -Tool $swiftFormat -SubMode 'lint' `
                -ExtraArgs (@('--strict', '--recursive') + $fmtConfigArgs + $Paths)
            if ($code -ne 0) { $failed = $true }
        }
        else {
            Write-Warning 'swift-format not found — skipping format check.'
        }
        if ($hasSwiftLint) {
            Write-Host '>> swiftlint --strict'
            & swiftlint lint --strict @lintConfigArgs
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
        else {
            Write-Error 'swiftlint is required for check mode. Install via `brew install swiftlint`.'
            $failed = $true
        }
    }
    'lint' {
        if ($hasSwiftLint) {
            Write-Host '>> swiftlint --strict'
            & swiftlint lint --strict @lintConfigArgs
            if ($LASTEXITCODE -ne 0) { $failed = $true }
        }
        else {
            Write-Error 'swiftlint is required for lint mode. Install via `brew install swiftlint`.'
            $failed = $true
        }
    }
}

if ($failed) {
    Write-Error "swift-lint failed (mode: $Mode)."
    exit 1
}

Write-Host "OK swift-lint passed (mode: $Mode)."
exit 0
