# xcode-build.ps1 — build / archive / export an Apple app with xcodebuild.
# Manual signing for release; designed for Azure DevOps self-hosted Mac agents where the
# InstallAppleCertificate@2 / InstallAppleProvisioningProfile@1 tasks export
# APPLE_CERTIFICATE_SIGNING_IDENTITY and APPLE_PROV_PROFILE_UUID.
#
# Actions:
#   build   : compile (no signing) — fast feedback / PR gate
#   archive : create a signed .xcarchive (manual signing)
#   export  : export an .ipa from the archive using an ExportOptions plist
#
# Usage (from repo root, PowerShell Core):
#   pwsh .cursor/skills/xcode-build/scripts/xcode-build.ps1 -Action build
#   pwsh .cursor/skills/xcode-build/scripts/xcode-build.ps1 -Action archive -Scheme MyApp -Method app-store-connect
#   pwsh .cursor/skills/xcode-build/scripts/xcode-build.ps1 -Action export  -Method ad-hoc
param(
    [ValidateSet('build', 'archive', 'export')]
    [string]$Action = 'build',
    [string]$Workspace = '',
    [string]$Project = '',
    [string]$Scheme = '',
    [string]$Configuration = 'Release',
    [string]$Destination = 'generic/platform=iOS',
    [string]$OutputDir = 'build',
    [ValidateSet('app-store-connect', 'ad-hoc', 'enterprise', 'development')]
    [string]$Method = 'app-store-connect',
    [string]$TeamId = $env:APPLE_TEAM_ID,
    [string]$SigningIdentity = $env:APPLE_CERTIFICATE_SIGNING_IDENTITY,
    [string]$ProvisioningProfileUuid = $env:APPLE_PROV_PROFILE_UUID,
    [string]$ProvisioningProfileName = '',
    [string]$ExportOptionsPlist = ''
)

$ErrorActionPreference = 'Stop'

function Test-Command([string]$Name) { return [bool](Get-Command $Name -ErrorAction SilentlyContinue) }

if (-not (Test-Command 'xcodebuild')) {
    Write-Error 'xcodebuild not found. This skill requires macOS with Xcode installed.'
    exit 1
}

# --- Resolve container -----------------------------------------------------------------
if (-not $Workspace -and -not $Project) {
    $ws = Get-ChildItem -Path . -Filter *.xcworkspace -Depth 2 -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch 'project\.xcworkspace$' } | Select-Object -First 1
    if ($ws) { $Workspace = $ws.FullName }
    else {
        $proj = Get-ChildItem -Path . -Filter *.xcodeproj -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($proj) { $Project = $proj.FullName }
    }
}
$containerArgs = @()
if ($Workspace) { $containerArgs = @('-workspace', $Workspace) }
elseif ($Project) { $containerArgs = @('-project', $Project) }
else { Write-Error 'No .xcworkspace/.xcodeproj found. Pass -Workspace or -Project.'; exit 1 }

# --- Resolve scheme --------------------------------------------------------------------
if (-not $Scheme) {
    try {
        $info = (& xcodebuild @containerArgs -list -json 2>$null | Out-String) | ConvertFrom-Json
        $schemes = if ($info.workspace) { $info.workspace.schemes } else { $info.project.schemes }
        if ($schemes.Count -gt 0) { $Scheme = $schemes[0]; Write-Host ">> auto-detected scheme: $Scheme" }
    }
    catch { }
    if (-not $Scheme) { Write-Error 'Could not auto-detect a scheme. Pass -Scheme.'; exit 1 }
}

$null = New-Item -ItemType Directory -Force -Path $OutputDir
$archivePath = Join-Path $OutputDir "$Scheme.xcarchive"

switch ($Action) {
    'build' {
        $xcArgs = @() + $containerArgs + @(
            '-scheme', $Scheme,
            '-configuration', $Configuration,
            '-destination', $Destination,
            'CODE_SIGNING_ALLOWED=NO',          # PR/build gate: no signing needed
            'build'
        )
        Write-Host ">> xcodebuild build -scheme $Scheme (no signing)"
        & xcodebuild @xcArgs
        exit $LASTEXITCODE
    }

    'archive' {
        $xcArgs = @() + $containerArgs + @(
            '-scheme', $Scheme,
            '-configuration', $Configuration,
            '-destination', $Destination,
            '-archivePath', $archivePath,
            'archive',
            'CODE_SIGN_STYLE=Manual'
        )
        if ($TeamId) { $xcArgs += "DEVELOPMENT_TEAM=$TeamId" }
        if ($SigningIdentity) { $xcArgs += "CODE_SIGN_IDENTITY=$SigningIdentity" }
        if ($ProvisioningProfileName) { $xcArgs += "PROVISIONING_PROFILE_SPECIFIER=$ProvisioningProfileName" }
        elseif ($ProvisioningProfileUuid) { $xcArgs += "PROVISIONING_PROFILE=$ProvisioningProfileUuid" }
        Write-Host ">> xcodebuild archive -scheme $Scheme (manual signing) -> $archivePath"
        & xcodebuild @xcArgs
        exit $LASTEXITCODE
    }

    'export' {
        if (-not (Test-Path $archivePath)) {
            Write-Error "Archive not found: $archivePath. Run -Action archive first."
            exit 1
        }
        if (-not $ExportOptionsPlist) {
            # Map method to a bundled template.
            $tmplDir = Join-Path $PSScriptRoot '..' 'templates'
            $map = @{
                'app-store-connect' = 'ExportOptions.appstore.plist'
                'ad-hoc'            = 'ExportOptions.adhoc.plist'
                'enterprise'        = 'ExportOptions.enterprise.plist'
                'development'       = 'ExportOptions.development.plist'
            }
            $ExportOptionsPlist = Join-Path $tmplDir $map[$Method]
        }
        if (-not (Test-Path $ExportOptionsPlist)) {
            Write-Error "ExportOptions plist not found: $ExportOptionsPlist"
            exit 1
        }
        $exportDir = Join-Path $OutputDir 'export'
        $null = New-Item -ItemType Directory -Force -Path $exportDir
        $xcArgs = @(
            '-exportArchive',
            '-archivePath', $archivePath,
            '-exportPath', $exportDir,
            '-exportOptionsPlist', $ExportOptionsPlist
        )
        Write-Host ">> xcodebuild -exportArchive ($Method) -> $exportDir"
        & xcodebuild @xcArgs
        if ($LASTEXITCODE -eq 0) {
            $ipa = Get-ChildItem -Path $exportDir -Filter *.ipa -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($ipa) { Write-Host "OK IPA: $($ipa.FullName)" }
        }
        exit $LASTEXITCODE
    }
}
