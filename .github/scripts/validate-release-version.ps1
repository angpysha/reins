#!/usr/bin/env pwsh
# validate-release-version.ps1 — derive the package version from a release tag and validate it.
# Called by .github/workflows/release.yml; runnable locally (no network, writes nothing but $env:GITHUB_OUTPUT):
#   pwsh .github/scripts/validate-release-version.ps1 -Tag v0.11.1-beta.1
# Rules:
#   1. the tag is v<SemVer 2.0.0> (the leading v is stripped; build metadata "+..." is rejected: NuGet ignores it);
#   2. MAJOR.MINOR.PATCH equals the content of the root VERSION file;
#   3. while the project is in beta, the version must carry a prerelease suffix (e.g. -beta.1).
# Exit 0 and print "version=<version>" (also appended to $env:GITHUB_OUTPUT when set); exit 1 with one FAIL line.
param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [string]$VersionFile = (Join-Path $PSScriptRoot '../../VERSION')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Beta rule: set to $false when stable releases (tags without a prerelease suffix) are allowed.
$RequirePrerelease = $true

function Fail([string]$why) {
    Write-Output "FAIL $why"
    exit 1
}

if (-not $Tag.StartsWith('v')) { Fail "tag '$Tag' does not start with 'v' (expected vMAJOR.MINOR.PATCH[-prerelease])" }
$version = $Tag.Substring(1)

# SemVer 2.0.0 (semver.org regex) without build metadata.
$semver = '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?\z'
$m = [regex]::Match($version, $semver)
if (-not $m.Success) { Fail "'$version' (from tag '$Tag') is not a valid SemVer version without build metadata" }

$base = "$($m.Groups[1].Value).$($m.Groups[2].Value).$($m.Groups[3].Value)"
$prerelease = $m.Groups[4].Value

if (-not (Test-Path -LiteralPath $VersionFile)) { Fail "VERSION file not found: $VersionFile" }
$catalog = ([IO.File]::ReadAllText($VersionFile)).Trim()
if ($base -cne $catalog) { Fail "tag base version $base does not equal VERSION ($catalog); bump VERSION or fix the tag" }

if ($RequirePrerelease -and [string]::IsNullOrEmpty($prerelease)) {
    Fail "'$version' has no prerelease suffix; while in beta tag as v$base-beta.N"
}

Write-Output "version=$version"
if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "version=$version" -Encoding utf8NoBOM
}
exit 0
