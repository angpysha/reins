<#
.SYNOPSIS
  Render specs/<feature>/tasks.md as a projection of the canonical br task graph.

.DESCRIPTION
  Asserts beads readiness first. Never imports markdown into br. Never uses bd.

  One line per issue with the feature label, epics aside, in dependency order:
    - [ ] T001 [P] `<br id>` Title - first line of the description (files: a, b)
  `T001` is a label for people. An issue keeps the label it has in the present OutFile; a new issue gets the next
  free number, so on the first run the numbers follow the dependency order. The file keeps the highest number given so
  far, so the label of a deleted issue is not used again. A `T001` in an issue's title is ignored.

  An OutFile that this script did not write (it lacks the authority notice) is not lost: it is copied to
  <name>.handmade.md first (.handmade.2.md and so on when that name is taken).

.PARAMETER FeatureLabel
  Label scoping feature issues (e.g. speckit:011-speckit-tasks-beads).

.PARAMETER OutFile
  Destination tasks.md path.

.PARAMETER FeatureTitle
  Title line for the document.

.PARAMETER WorkingDirectory
  Repo root (default: current directory).

.PARAMETER SkipReadyAssert
  Skip Assert-BeadsReady.ps1 (not recommended).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$FeatureLabel,

    [Parameter(Mandatory = $true)]
    [string]$OutFile,

    [string]$FeatureTitle = 'Feature tasks',

    [string]$WorkingDirectory = (Get-Location).Path,

    [switch]$SkipReadyAssert
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-BrJson {
    # stdout as JSON; stderr goes into the error text only, so a warning never breaks the parse.
    param([string[]]$Arguments)
    $all = @(& br @Arguments 2>&1)
    $code = $LASTEXITCODE
    $err = (@($all | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }) | Out-String).Trim()
    $out = (@($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Out-String).Trim()
    if ($code -ne 0) { throw "br $($Arguments -join ' ') failed (exit $code): $out $err" }
    if (-not $out) { return $null }
    return ($out | ConvertFrom-Json)
}

function Get-Items {
    # br 0.2.10 answers `list` with { "issues": [...] } and `ready` with a plain array.
    param($Parsed)
    if ($null -eq $Parsed) { return @() }
    if ($Parsed -isnot [System.Array] -and $Parsed.PSObject.Properties.Name -contains 'issues') { return @($Parsed.issues) }
    return @($Parsed)
}

function Get-Field {
    param($Item, [string]$Name)
    if ($Item.PSObject.Properties.Name -contains $Name -and $null -ne $Item.$Name) { return $Item.$Name }
    return ''
}

function New-IdSet {
    param([string[]]$Ids = @())
    $set = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($i in $Ids) { [void]$set.Add($i) }
    return , $set
}

function Test-Rendered {
    # The authority notice of this script, in its present and its earlier wording.
    param([string]$Path)
    foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
        if ($line -cmatch '^> \*\*Authority:\*\* beads rust \(`br`\)') { return $true }
    }
    return $false
}

function Save-Handmade {
    # Copy a file people wrote next to itself; never over another copy.
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path) -or (Test-Rendered $Path) -or -not ([System.IO.File]::ReadAllText($Path)).Trim()) { return }
    $folder = Split-Path -Parent $Path
    $name = [System.IO.Path]::GetFileNameWithoutExtension($Path)
    $ext = [System.IO.Path]::GetExtension($Path)
    $copy = Join-Path $folder "$name.handmade$ext"
    for ($k = 2; Test-Path -LiteralPath $copy; $k++) { $copy = Join-Path $folder "$name.handmade.$k$ext" }
    [System.IO.File]::Copy($Path, $copy, $false)
    Write-Host "$Path was not written by this script, so it was copied to $copy before the file is rendered from br. Its done marks and notes are only there: move what still counts into the issues."
}

function Get-LastLabel {
    # The highest number given so far, as the file records it; 0 when it does not.
    param([string]$Path)
    if (Test-Path -LiteralPath $Path) {
        foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
            if ($line -cmatch '^> Last label: `T(\d+)`') { return [int]$Matches[1] }
        }
    }
    return 0
}

function Get-OldLabels {
    # br id -> label of the lines this script wrote before; the first use of a label counts. Its earlier version put
    # `[P]` before the label.
    param([string]$Path)
    $labels = @{}
    $used = New-IdSet
    if (Test-Path -LiteralPath $Path) {
        foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
            if ($line -cmatch '^- \[[ xX]\] (?:\[P\] )?(T\d+)(?: \[P\])? `([^`]+)`' -and -not $labels.ContainsKey($Matches[2]) -and $used.Add($Matches[1])) {
                $labels[$Matches[2]] = $Matches[1]
            }
        }
    }
    return $labels
}

function Get-Summary {
    param($Issue)
    $text = ([string]$Issue.title -replace '\s+', ' ').Trim()
    $lines = @(([string](Get-Field $Issue 'description')) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $files = @($lines | Where-Object { $_ -match '^files?\s*:' } | Select-Object -First 1)
    $first = @($lines | Where-Object { $_ -notmatch '^files?\s*:' } | Select-Object -First 1)
    if ($first.Count -gt 0 -and $first[0] -ne $text) { $text = "$text - $($first[0])" }
    if ($files.Count -gt 0) { $text = "$text (files: $(($files[0] -replace '^files?\s*:\s*', '').Trim()))" }
    return $text
}

Push-Location $WorkingDirectory
try {
    if (-not $SkipReadyAssert) {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Assert-BeadsReady.ps1') -WorkingDirectory $WorkingDirectory
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    # Closed issues too, so that the file shows what is done.
    $all = @(Get-Items (Invoke-BrJson @('list', '-l', $FeatureLabel, '-a', '--limit', '0', '--json')))
    $epics = @($all | Where-Object { (Get-Field $_ 'issue_type') -eq 'epic' })
    $issues = @($all | Where-Object { (Get-Field $_ 'issue_type') -ne 'epic' })
    if ($issues.Count -eq 0) {
        Write-Error "No br tasks found with label '$FeatureLabel'. Create the graph before rendering."
        exit 2
    }

    $byId = @{}
    foreach ($i in $issues) { $byId[[string]$i.id] = $i }
    $depsById = @{}
    foreach ($id in $byId.Keys) {
        # `parent-child` puts a task under its epic; it is not an order between tasks.
        $rows = @(Get-Items (Invoke-BrJson @('dep', 'list', $id, '--direction', 'down', '--format', 'json')))
        $depsById[$id] = @($rows | Where-Object { (Get-Field $_ 'type') -ne 'parent-child' } |
                ForEach-Object { [string](Get-Field $_ 'depends_on_id') } | Where-Object { $byId.ContainsKey($_) } | Sort-Object -Unique -CaseSensitive)
    }

    # Dependency order; tasks that are free at the same moment go by creation time, then id.
    $rank = @{}
    $n = 0
    foreach ($id in ($byId.Keys | Sort-Object { ([datetime](Get-Field $byId[$_] 'created_at')).ToUniversalTime() }, { $_ })) { $rank[$id] = $n++ }
    $order = [System.Collections.Generic.List[string]]::new()
    $left = [System.Collections.Generic.List[string]]::new([string[]]@($byId.Keys | Sort-Object { $rank[$_] }))
    while ($left.Count -gt 0) {
        $next = $left | Where-Object { -not @($depsById[$_] | Where-Object { $left.Contains($_) }) } | Select-Object -First 1
        if (-not $next) { throw "the dependencies between these issues form a cycle: $($left -join ', ')" }
        $order.Add($next)
        [void]$left.Remove($next)
    }

    # Parallel: more than one task that may start now.
    $readyNow = New-IdSet @(Get-Items (Invoke-BrJson @('ready', '--limit', '0', '--json')) | ForEach-Object { [string]$_.id })
    $parallel = New-IdSet @($order | Where-Object { $readyNow.Contains($_) -and (Get-Field $byId[$_] 'status') -ne 'closed' })
    if ($parallel.Count -lt 2) { $parallel.Clear() }

    $absOut = if ([System.IO.Path]::IsPathRooted($OutFile)) { $OutFile } else { Join-Path $WorkingDirectory $OutFile }
    $labels = Get-OldLabels $absOut
    $last = Get-LastLabel $absOut
    foreach ($l in $labels.Values) { $last = [Math]::Max($last, [int]$l.Substring(1)) }
    foreach ($id in $order) {
        if (-not $labels.ContainsKey($id)) { $last++; $labels[$id] = 'T{0:D3}' -f $last }
    }

    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine("# Tasks: $FeatureTitle")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('> **Authority:** beads rust (`br`) holds the task graph. This file is **rendered** from it: do not edit it, change the issue in `br` and render again. A task is found by its `br` id; `T001` is a label. Never use `bd`.')
    [void]$sb.AppendLine('>')
    [void]$sb.AppendLine("> Feature label: ``$FeatureLabel``")
    [void]$sb.AppendLine(('> Last label: `T{0:D3}` (the next new task gets the number after it; a label is never used again)' -f $last))
    foreach ($e in $epics) { [void]$sb.AppendLine("> Epic: ``$($e.id)`` $($e.title)") }
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## Parallel execution')
    [void]$sb.AppendLine()
    if ($parallel.Count -eq 0) {
        [void]$sb.AppendLine('_Fewer than two tasks may start now (see `br ready`)._')
    }
    else {
        [void]$sb.AppendLine('Tasks marked `[P]` may start now, at the same time:')
        [void]$sb.AppendLine()
        # The id first: a list item that starts with `T001` is read as a task line.
        foreach ($id in ($order | Where-Object { $parallel.Contains($_) })) { [void]$sb.AppendLine("- ``$id`` ($($labels[$id]))") }
    }
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## Task checklist')
    [void]$sb.AppendLine()
    foreach ($id in $order) {
        $done = if ((Get-Field $byId[$id] 'status') -eq 'closed') { 'x' } else { ' ' }
        $p = if ($parallel.Contains($id)) { ' [P]' } else { '' }
        [void]$sb.AppendLine("- [$done] $($labels[$id])$p ``$id`` $(Get-Summary $byId[$id])")
    }

    [void]$sb.AppendLine()
    [void]$sb.AppendLine('## Dependency graph')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('An arrow goes from a task to the one that waits for it.')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('```mermaid')
    [void]$sb.AppendLine('flowchart TD')
    foreach ($id in $order) {
        $text = ("{0} {1}: {2}" -f $labels[$id], $id, $byId[$id].title) -replace '["\[\]`]', '' -replace '\s+', ' '
        [void]$sb.AppendLine("  $($labels[$id])[`"$($text.Trim())`"]")
    }
    foreach ($id in $order) {
        foreach ($dep in ($order | Where-Object { $depsById[$id] -ccontains $_ })) { [void]$sb.AppendLine("  $($labels[$dep]) --> $($labels[$id])") }
    }
    [void]$sb.AppendLine('```')
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('_Rendered by Render-TasksFromBr.ps1 (skill tasks-beads)._')

    $parent = Split-Path -Parent $absOut
    if ($parent -and -not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    Save-Handmade $absOut
    [System.IO.File]::WriteAllText($absOut, $sb.ToString())
    Write-Host "Wrote projection: $absOut ($($order.Count) tasks)"
    exit 0
}
finally {
    Pop-Location
}
