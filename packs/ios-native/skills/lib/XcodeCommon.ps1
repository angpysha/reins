# XcodeCommon.ps1 — shared xcodebuild resolution for ios-native skills.
# Dot-source from skill scripts: . (Join-Path $PSScriptRoot '../lib/XcodeCommon.ps1')

$ErrorActionPreference = 'Stop'

function Test-XcodeCommand {
    if (-not (Get-Command xcodebuild -ErrorAction SilentlyContinue)) {
        throw 'xcodebuild not found. Requires macOS with Xcode installed.'
    }
}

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

# The results of a named repo go below the results folder of the workspace, by the path of the repo: no file of the repo
# changes, and two repos do not overwrite each other.
function Get-RepoResultsDir {
    param([string]$Base, [string]$Dir, [string]$Folder)
    $root = $Base.TrimEnd('/', '\')
    $name = Split-Path $Folder -Leaf
    if ($Folder.TrimEnd('/', '\') -eq $root) { $name = '' }
    elseif ($Folder.StartsWith($root + [IO.Path]::DirectorySeparatorChar)) { $name = $Folder.Substring($root.Length + 1) }
    return [IO.Path]::Combine($Base, $Dir, $name)
}

function Resolve-XcodeContainer {
    param(
        [string]$Workspace = '',
        [string]$Project = ''
    )
    if (-not $Workspace -and -not $Project) {
        $ws = Get-ChildItem -Path . -Filter *.xcworkspace -Depth 2 -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch 'project\.xcworkspace$' } | Select-Object -First 1
        if ($ws) { $Workspace = $ws.FullName }
        else {
            $proj = Get-ChildItem -Path . -Filter *.xcodeproj -Depth 2 -ErrorAction SilentlyContinue |
                Select-Object -First 1
            if ($proj) { $Project = $proj.FullName }
        }
    }
    if ($Workspace) { return @{ Args = @('-workspace', $Workspace); Workspace = $Workspace; Project = '' } }
    if ($Project) { return @{ Args = @('-project', $Project); Workspace = ''; Project = $Project } }
    throw 'No .xcworkspace/.xcodeproj found. Pass -Workspace or -Project.'
}

function Resolve-XcodeScheme {
    param(
        [string[]]$ContainerArgs,
        [string]$Scheme = ''
    )
    if ($Scheme) { return $Scheme }
    try {
        $info = (& xcodebuild @ContainerArgs -list -json 2>$null | Out-String) | ConvertFrom-Json
        $schemes = if ($info.workspace) { $info.workspace.schemes } else { $info.project.schemes }
        if ($schemes.Count -gt 0) {
            $detected = $schemes[0]
            Write-Host ">> auto-detected scheme: $detected"
            return $detected
        }
    }
    catch { }
    throw 'Could not auto-detect a scheme. Pass -Scheme.'
}

function Get-XcodePlatformDestination {
    param(
        [ValidateSet('iOS', 'macOS', 'tvOS', 'watchOS', 'visionOS')]
        [string]$Platform = 'iOS'
    )
    switch ($Platform) {
        'iOS' { return 'generic/platform=iOS' }
        'macOS' { return 'generic/platform=macOS' }
        'tvOS' { return 'generic/platform=tvOS' }
        'watchOS' { return 'generic/platform=watchOS' }
        'visionOS' { return 'generic/platform=visionOS' }
    }
}

function Get-XcodeExportTemplateName {
    param(
        [ValidateSet('development', 'ad-hoc', 'app-store-connect', 'enterprise', 'developer-id', 'mac-application')]
        [string]$Method
    )
    @{
        'development'       = 'ExportOptions.development.plist'
        'ad-hoc'              = 'ExportOptions.adhoc.plist'
        'app-store-connect'   = 'ExportOptions.appstore.plist'
        'enterprise'          = 'ExportOptions.enterprise.plist'
        'developer-id'        = 'ExportOptions.developer-id.plist'
        'mac-application'     = 'ExportOptions.mac-application.plist'
    }[$Method]
}

function Get-XcodeDistributionLabel {
    param([string]$Method)
    @{
        'development'       = 'Development (local / registered devices)'
        'ad-hoc'            = 'Ad-hoc (registered devices, OTA)'
        'app-store-connect' = 'TestFlight / App Store Connect'
        'enterprise'        = 'Enterprise (in-house)'
        'developer-id'      = 'Developer ID (macOS, outside Mac App Store)'
        'mac-application'   = 'Mac App Store'
    }[$Method]
}
