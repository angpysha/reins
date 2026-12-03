# Checkpoint helper — delegates to agentic-tool (pwsh).
# No automatic variable ($home, $host, $args, $input, ...) is assigned or used as a parameter name: $HOME is
# read-only and assigning it fails every call.
param([Parameter(ValueFromRemainingArguments = $true)][string[]]$CheckpointArgs)

$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../../../../')).Path
Set-Location $root

function Get-PipelineHome {
    if ($env:AI_PIPELINE_HOME) { return $env:AI_PIPELINE_HOME }
    $hint = Join-Path $root '.agents/pipeline.home'
    if (Test-Path $hint) { return (Get-Content $hint -Raw).Trim() }
    return $root
}

if ($null -eq $CheckpointArgs) { $CheckpointArgs = @() }
$pipelineHome = Get-PipelineHome
$lib = Join-Path $pipelineHome 'scripts/lib/PipelineScripts.ps1'
if (Test-Path $lib) {
    . $lib
    $code = Invoke-AgenticTool -ToolArgs (@('checkpoint') + $CheckpointArgs)
    exit $code
}

if (Get-Command agentic-tool -ErrorAction SilentlyContinue) {
    & agentic-tool checkpoint @CheckpointArgs
    exit $LASTEXITCODE
}

$proj = Join-Path $pipelineHome 'src/Agentic.Tool/Agentic.Tool.fsproj'
if (Test-Path $proj) {
    $env:AI_PIPELINE_HOME = $pipelineHome
    dotnet run --project $proj -v q -- checkpoint @CheckpointArgs
    exit $LASTEXITCODE
}

Write-Error 'agentic-tool not found (PATH, AI_PIPELINE_HOME, or .agents/pipeline.home).'
exit 1
