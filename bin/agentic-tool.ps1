#!/usr/bin/env pwsh
# Thin wrapper — runs the F# implementation from source (cross-platform).
$ErrorActionPreference = 'Stop'

$Self = Split-Path -Parent $MyInvocation.MyCommand.Path
$PipelineHome = if ($env:AI_PIPELINE_HOME) { $env:AI_PIPELINE_HOME } else { Resolve-Path (Join-Path $Self '..') }
$Project = Join-Path $PipelineHome 'src/Agentic.Tool/Agentic.Tool.fsproj'

if (-not (Test-Path $Project)) {
    Write-Error "missing F# tool project: $Project"
    exit 1
}

$env:AI_PIPELINE_HOME = $PipelineHome
dotnet run --project $Project -v q -- @args
exit $LASTEXITCODE
