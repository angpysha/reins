#!/usr/bin/env pwsh
# test-validate-release-version.ps1 — table test for validate-release-version.ps1 (no Pester needed).
# Uses a temporary VERSION file holding 1.2.3, so it does not depend on the repository's current version.
#   pwsh .github/scripts/test-validate-release-version.ps1
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$validator = Join-Path $PSScriptRoot 'validate-release-version.ps1'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('relver-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($tmp)
$versionFile = Join-Path $tmp 'VERSION'
[IO.File]::WriteAllText($versionFile, "1.2.3`n")

$cases = @(
    @{ Tag = 'v1.2.3-beta.1'; Ok = $true; Out = 'version=1.2.3-beta.1' }
    @{ Tag = 'v1.2.3-rc.2'; Ok = $true; Out = 'version=1.2.3-rc.2' }
    @{ Tag = 'v1.2.3'; Ok = $false; Out = 'no prerelease suffix' }
    @{ Tag = 'v1.3.0-beta.1'; Ok = $false; Out = 'does not equal VERSION' }
    @{ Tag = '1.2.3-beta.1'; Ok = $false; Out = "does not start with 'v'" }
    @{ Tag = 'v1.2.3-beta.01'; Ok = $false; Out = 'not a valid SemVer' }
    @{ Tag = 'v1.2.3-beta.1+sha.abc'; Ok = $false; Out = 'not a valid SemVer' }
    @{ Tag = 'v01.2.3-beta.1'; Ok = $false; Out = 'not a valid SemVer' }
    @{ Tag = 'vgarbage'; Ok = $false; Out = 'not a valid SemVer' }
    @{ Tag = 'v1.2.3-beta.1; echo pwned'; Ok = $false; Out = 'not a valid SemVer' }
)

$failed = 0
$savedOutput = $env:GITHUB_OUTPUT
$env:GITHUB_OUTPUT = $null
try {
    foreach ($c in $cases) {
        $out = (& pwsh -NoProfile -NonInteractive -File $validator -Tag $c.Tag -VersionFile $versionFile) -join "`n"
        $code = $LASTEXITCODE
        $pass = (($code -eq 0) -eq $c.Ok) -and $out.Contains($c.Out)
        if (-not $pass) { $failed++ }
        Write-Output ("{0} {1,-28} exit={2} {3}" -f ($(if ($pass) { 'PASS' } else { 'FAIL' }), $c.Tag, $code, $out))
    }
}
finally {
    $env:GITHUB_OUTPUT = $savedOutput
    Remove-Item -LiteralPath $tmp -Recurse -Force
}
if ($failed -gt 0) { Write-Output "FAIL $failed case(s)"; exit 1 }
Write-Output "OK $($cases.Count) case(s)"
exit 0
