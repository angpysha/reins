# swift-test.ps1 — run Swift Testing / XCTest unit+integration tests via xcodebuild,
# produce JUnit (PublishTestResults@2), Cobertura coverage (PublishCodeCoverageResults@2),
# and a machine-readable TestResults/azure-devops-results.json summary.
#
# Auto-detects workspace/project and scheme when not supplied. macOS + Xcode required.
#
# Usage (from repo root, PowerShell Core):
#   pwsh .agents/skills/swift-test/scripts/swift-test.ps1
#   pwsh .agents/skills/swift-test/scripts/swift-test.ps1 -Scheme MyApp -Destination 'platform=iOS Simulator,name=iPhone 16'
#   pwsh .agents/skills/swift-test/scripts/swift-test.ps1 -Filter MyAppTests/CounterModelTests -NoCoverage
param(
    [string]$Workspace = '',
    [string]$Project = '',
    [string]$Scheme = '',
    [string]$Destination = 'platform=iOS Simulator,name=iPhone 16',
    [string]$Configuration = 'Debug',
    [string]$ResultsDir = 'TestResults',
    [string]$Filter = '',
    [switch]$NoCoverage,
    [string]$Folder = ''   # the repo to test (else REINS_REPO_FOLDER), in a workspace that lists several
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

function Test-Command([string]$Name) { return [bool](Get-Command $Name -ErrorAction SilentlyContinue) }

if (-not (Test-Command 'xcodebuild')) {
    Write-Error 'xcodebuild not found. This skill requires macOS with Xcode installed.'
    exit 1
}

# --- Folder of the repo: only needed when the project is looked for -------------------
if ($Folder -or (-not $Workspace -and -not $Project)) {
    $repoFolder = Resolve-RepoFolder $Folder
    if ($repoFolder) {
        $ResultsDir = Get-RepoResultsDir -Base (Get-Location).ProviderPath -Dir $ResultsDir -Folder $repoFolder
        Set-Location $repoFolder
        Write-Host ">> folder: $repoFolder"
    }
}

# --- Resolve container (workspace preferred, else project) ----------------------------
if (-not $Workspace -and -not $Project) {
    $ws = Get-ChildItem -Path . -Filter *.xcworkspace -Depth 2 -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch 'project\.xcworkspace$' } | Select-Object -First 1
    if ($ws) {
        $Workspace = $ws.FullName
    }
    else {
        $proj = Get-ChildItem -Path . -Filter *.xcodeproj -Depth 2 -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($proj) { $Project = $proj.FullName }
    }
}

$containerArgs = @()
if ($Workspace) { $containerArgs = @('-workspace', $Workspace) }
elseif ($Project) { $containerArgs = @('-project', $Project) }
else {
    # Standalone Swift package: fall back to `swift test`.
    Write-Host '>> no .xcworkspace/.xcodeproj found — running `swift test`'
    & swift test --enable-code-coverage
    exit $LASTEXITCODE
}

# --- Resolve scheme -------------------------------------------------------------------
if (-not $Scheme) {
    $listJson = & xcodebuild @containerArgs -list -json 2>$null | Out-String
    try {
        $info = $listJson | ConvertFrom-Json
        $schemes = if ($info.workspace) { $info.workspace.schemes } else { $info.project.schemes }
        if ($schemes -and $schemes.Count -gt 0) { $Scheme = $schemes[0] }
    }
    catch { }
    if (-not $Scheme) {
        Write-Error 'Could not auto-detect a scheme. Pass -Scheme explicitly.'
        exit 1
    }
    Write-Host ">> auto-detected scheme: $Scheme"
}

# --- Prepare output dirs --------------------------------------------------------------
$null = New-Item -ItemType Directory -Force -Path $ResultsDir
$coverageDir = Join-Path $ResultsDir 'coverage'
$null = New-Item -ItemType Directory -Force -Path $coverageDir
$xcresult = Join-Path $ResultsDir 'Test.xcresult'
if (Test-Path $xcresult) { Remove-Item -Recurse -Force $xcresult }

# --- Build xcodebuild test args -------------------------------------------------------
$testArgs = @() + $containerArgs + @(
    '-scheme', $Scheme,
    '-configuration', $Configuration,
    '-destination', $Destination,
    '-resultBundlePath', $xcresult,
    '-skipPackagePluginValidation'
)
if (-not $NoCoverage) { $testArgs += @('-enableCodeCoverage', 'YES') }
if ($Filter) { $testArgs += @('-only-testing', $Filter) }

Write-Host ">> xcodebuild test -scheme $Scheme -destination '$Destination'"

$junit = Join-Path $ResultsDir 'junit.xml'
$exitCode = 0

if (Test-Command 'xcbeautify') {
    # xcbeautify emits JUnit; preserve xcodebuild's real exit code via PIPESTATUS-style check.
    & xcodebuild test @testArgs | & xcbeautify --report junit --report-path $ResultsDir --junit-report-filename junit.xml
    $exitCode = $LASTEXITCODE
    # When piped, $LASTEXITCODE is xcbeautify's; re-derive pass/fail from the result bundle below.
}
else {
    Write-Warning 'xcbeautify not found — running raw xcodebuild (no JUnit report). Install via `brew install xcbeautify`.'
    & xcodebuild test @testArgs
    $exitCode = $LASTEXITCODE
}

# --- Parse results from the xcresult bundle ------------------------------------------
$passed = $true
$total = 0; $failures = 0
$lineCoveragePct = $null; $linesValid = $null; $linesCovered = $null

if (Test-Path $xcresult) {
    try {
        $summary = & xcrun xcresulttool get test-results summary --path $xcresult 2>$null | ConvertFrom-Json
        if ($null -ne $summary) {
            $passed = ($summary.result -eq 'Passed')
            if ($null -ne $summary.totalTestCount) { $total = [int]$summary.totalTestCount }
            if ($null -ne $summary.failedTests) { $failures = [int]$summary.failedTests }
        }
    }
    catch {
        # Older Xcode: fall back to legacy flag.
        try {
            $legacy = & xcrun xcresulttool get --legacy --format json --path $xcresult 2>$null | ConvertFrom-Json
            $passed = (& { try { $legacy.metrics.testsFailedCount._value } catch { $null } } ) -in @($null, 0)
        }
        catch { }
    }

    if (-not $NoCoverage) {
        try {
            $cov = & xcrun xccov view --report --json $xcresult 2>$null | ConvertFrom-Json
            if ($null -ne $cov.lineCoverage) {
                $lineCoveragePct = [math]::Round([double]$cov.lineCoverage * 100, 2)
                $linesValid = [int]$cov.executableLines
                $linesCovered = [int]$cov.coveredLines
            }
        }
        catch { Write-Warning "Coverage extraction failed: $($_.Exception.Message)" }

        # Optional Cobertura conversion if a converter is available (xcresultparser / xccov2cobertura).
        $cobertura = Join-Path $coverageDir 'cobertura.xml'
        if (Test-Command 'xcresultparser') {
            & xcresultparser -o cobertura $xcresult 2>$null | Out-File -Encoding utf8 $cobertura
        }
        elseif (Test-Command 'xccov2cobertura') {
            & xcov2cobertura --xcresult $xcresult --output $cobertura 2>$null
        }
        else {
            Write-Warning 'No Cobertura converter found (xcresultparser / xccov2cobertura). Coverage % captured in summary JSON only.'
        }
    }
}
else {
    # No bundle => infer from exit code.
    $passed = ($exitCode -eq 0)
}

# --- Emit Azure DevOps summary JSON ---------------------------------------------------
$result = [ordered]@{
    schemaVersion = '1'
    passed        = $passed
    exitCode      = if ($passed) { 0 } else { 1 }
    tests         = [ordered]@{ total = $total; failed = $failures }
    azureDevOps   = [ordered]@{
        publishTestResults        = [ordered]@{
            testResultsFormat = 'JUnit'
            testResultsFiles  = (Join-Path $ResultsDir 'junit.xml')
        }
        publishCodeCoverageResults = [ordered]@{
            codeCoverageTool    = 'Cobertura'
            summaryFileLocation = (Join-Path $coverageDir 'cobertura.xml')
        }
    }
    coverage      = [ordered]@{
        lineCoveragePercent = $lineCoveragePct
        linesValid          = $linesValid
        linesCovered        = $linesCovered
    }
    xcresult      = $xcresult
}

$summaryPath = Join-Path $ResultsDir 'azure-devops-results.json'
$result | ConvertTo-Json -Depth 6 | Out-File -Encoding utf8 $summaryPath
Write-Host "OK summary: $summaryPath (passed=$passed, tests=$total, failed=$failures, lineCoverage=$lineCoveragePct%)"

if (-not $passed) {
    Write-Error 'Tests failed.'
    exit 1
}
exit 0
