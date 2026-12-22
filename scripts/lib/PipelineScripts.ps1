# Shared helpers for pipeline PowerShell scripts (pwsh 7+).
# Dot-source: . (Join-Path $PSScriptRoot '..\lib\PipelineScripts.ps1')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Every write these scripts make goes through the guarded helpers of SafeIO.ps1 (path safety).
. (Join-Path $PSScriptRoot 'SafeIO.ps1')

function Get-RepoRootFromScript {
    param([int]$LevelsUp = 4)
    $dir = $PSScriptRoot
    for ($i = 0; $i -lt $LevelsUp; $i++) {
        $dir = Split-Path $dir -Parent
    }
    return (Resolve-Path $dir).Path
}

function Read-ManifestValue {
    param(
        [string]$ManifestPath = 'pipeline.manifest.json',
        [string[]]$Keys
    )
    if (-not (Test-Path $ManifestPath)) { return '' }
    $json = Get-Content $ManifestPath -Raw | ConvertFrom-Json
    $cur = $json
    foreach ($k in $Keys) {
        if ($null -eq $cur) { return '' }
        $cur = $cur.$k
    }
    if ($null -eq $cur) { return '' }
    return [string]$cur
}

function Resolve-GateScriptPath {
    param([string]$Path)
    if (Test-Path $Path) { return (Resolve-Path $Path).Path }
    return $Path
}

function Test-GateScriptReady {
    param([string]$Path)
    $resolved = Resolve-GateScriptPath $Path
    if (-not (Test-Path $resolved)) { return $false }
    return $true
}

function Get-TreeHash {
    # Content hash of a file or directory (relative paths + bytes); used to detect host edits.
    param([string]$Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        if (Test-Path -LiteralPath $Path -PathType Leaf) {
            return [Convert]::ToHexString($sha.ComputeHash([IO.File]::ReadAllBytes($Path)))
        }
        $root = (Resolve-Path -LiteralPath $Path).Path
        $files = Get-ChildItem -LiteralPath $root -Recurse -File -Force | Sort-Object { $_.FullName.Substring($root.Length).Replace('\', '/') }
        $ms = [IO.MemoryStream]::new()
        foreach ($f in $files) {
            $rel = [Text.Encoding]::UTF8.GetBytes($f.FullName.Substring($root.Length).Replace('\', '/'))
            $ms.Write($rel, 0, $rel.Length)
            $bytes = [IO.File]::ReadAllBytes($f.FullName)
            $ms.Write($bytes, 0, $bytes.Length)
        }
        $ms.Position = 0
        return [Convert]::ToHexString($sha.ComputeHash($ms))
    }
    finally { $sha.Dispose() }
}

function Test-IsLink {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    return ($null -ne $item -and $null -ne $item.LinkType -and $item.LinkType -ne '')
}

function Get-LinkTargetFull {
    # Absolute, normalized target of a symlink/junction (relative targets resolved from the link's folder).
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force
    $t = [string]$item.Target
    if (-not [IO.Path]::IsPathRooted($t)) { $t = Join-Path (Split-Path $Path -Parent) $t }
    return [IO.Path]::GetFullPath($t)
}

function Sync-LinkedEntries {
    <#
      Project every entry of SourceDir (a .agents/ subtree) into DestDir as one relative link
      per entry. Never deletes host-only entries (user/Spec Kit skills, hooks, ...).
        - missing                         -> create link
        - link into .agents (any target)  -> re-point if needed
        - stale link into .agents         -> removed (its source is gone)
        - real copy identical to source   -> replaced by link (dedupe legacy copies)
        - real copy that differs          -> KEPT (host-local edit) + warning
        - link pointing outside .agents   -> KEPT (user link) + warning
      RenameExtension maps e.g. '.mdc' -> '.md' (Claude/Windsurf rules).
      -FilesOnly: project files only (the 'agents' kind). Per-agent folders under
        .agents/agents/<agent>/ hold modules and run-only skills and must never reach a host,
        so they are not projected, and our old links or identical copies of them are removed.
      -ExcludePrefix: source entries whose name starts with one of these are never projected (Spec Kit's `speckit-*`).
      -RecordFile / -RecordKey: a JSON record of what this call projected (name -> mode link|copy, tree hash of a
        copy). Only a recorded copy that still equals its recorded hash is the tool's: it is refreshed or, when its
        source is gone, removed. A folder the record does not name (user's, Spec Kit's) is never removed or replaced
        unless it equals the source. Used for hosts whose folder is shared with other tools (copilot `.github/skills`).
      -PruneCatalogCopies <catalog root>: a real folder in DestDir whose source left SourceDir
        (a skill that became run-only) is removed when its tree hash equals a catalog source
        (core/skills/<name> or packs/*/skills/<name>). A folder that differs is kept.
    #>
    param(
        [string]$SourceDir,
        [string]$DestDir,
        [string]$AgentsRoot,
        [string]$FromExtension = '',
        [string]$ToExtension = '',
        [string[]]$Exclude = @('available', 'archive', '.overlay-stash', '.backup', '.hand-added'),
        [switch]$FilesOnly,
        [string]$PruneCatalogCopies = '',
        [string]$ProjectRoot = '',
        [string[]]$ExcludePrefix = @(),
        [string]$RecordFile = '',
        [string]$RecordKey = ''
    )
    $stats = @{ linked = 0; unchanged = 0; replaced = 0; kept = 0; removed = 0; fallback = 0 }
    if (-not (Test-Path -LiteralPath $SourceDir)) { return $stats }
    if (-not $ProjectRoot) { $ProjectRoot = Split-Path ([IO.Path]::GetFullPath($AgentsRoot)) -Parent }
    $rootReal = Get-RealPath $ProjectRoot
    $agentsFull = [IO.Path]::GetFullPath($AgentsRoot).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    # The host folder (.claude, ...) itself must be inside the project (the tool removes outside links first).
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $DestDir -Parent

    # Legacy: whole destination folder was a link (to .agents/<kind>, or after a copy of the project to another
    # project): never write through it. Remove the link only, then use a real folder.
    if (Test-IsLink $DestDir) {
        $target = Get-LinkTargetFull $DestDir
        $real = try { Get-RealPath $DestDir } catch { '' }
        $kindLeaf = Split-Path -Leaf $DestDir
        $oldSync = ($target + [IO.Path]::DirectorySeparatorChar).StartsWith($agentsFull) -or ($target.TrimEnd('\', '/') -match ('[\\/]\.agents[\\/]' + [regex]::Escape($kindLeaf) + '$'))
        if ($oldSync) {
            if (-not ($real -and (Test-PathUnder $rootReal $real))) {
                Write-Warning "removed link $DestDir -> $target (an old sync link that leaves the project); a real folder is used instead"
            }
            Remove-SafeLink -ProjectRoot $ProjectRoot -Path $DestDir
        }
        elseif (-not ($real -and (Test-PathUnder $rootReal $real))) {
            # R15: a folder link the tool did not make is the user's: kept, never followed, never written through.
            Write-Warning "kept user link $DestDir -> $target (it leaves the project and was not made by the tool): nothing is projected into it; replace it with a real folder to project $kindLeaf"
            $stats.kept++
            return $stats
        }
    }
    New-SafeDirectory -ProjectRoot $ProjectRoot -Path $DestDir

    # What an earlier call recorded for this key (name -> @{ mode; hash }); the new record is built as we go.
    $prevRecord = @{}
    $newRecord = [ordered]@{}
    $recordDoc = $null
    if ($RecordFile -and $RecordKey) {
        Assert-InsideProject -ProjectRoot $ProjectRoot -Path $RecordFile
        if (Test-Path -LiteralPath $RecordFile -PathType Leaf) {
            try {
                $recordDoc = Get-Content -LiteralPath $RecordFile -Raw | ConvertFrom-Json -AsHashtable
                if ($recordDoc.ContainsKey($RecordKey) -and $recordDoc[$RecordKey] -is [System.Collections.IDictionary]) { $prevRecord = $recordDoc[$RecordKey] }
            }
            catch { Write-Warning "ignored unreadable projection record ${RecordFile}: $($_.Exception.Message)"; $recordDoc = $null }
        }
    }

    $expected = @{}
    $sourceEntries = if ($FilesOnly) { Get-ChildItem -LiteralPath $SourceDir -Force -File } else { Get-ChildItem -LiteralPath $SourceDir -Force }
    foreach ($entry in $sourceEntries) {
        if ($entry.Name -in $Exclude -or $entry.Name.EndsWith('.hand-added')) { continue }
        $skip = $false
        foreach ($pre in $ExcludePrefix) { if ($entry.Name.StartsWith($pre, [StringComparison]::Ordinal)) { $skip = $true } }
        if ($skip) { continue }
        $name = $entry.Name
        if ($FromExtension -and -not $entry.PSIsContainer -and $name.EndsWith($FromExtension)) {
            $name = $name.Substring(0, $name.Length - $FromExtension.Length) + $ToExtension
        }
        $expected[$name] = $true
        $dest = Join-Path $DestDir $name
        $source = $entry.FullName

        if (Test-IsLink $dest) {
            $current = Get-LinkTargetFull $dest
            $currentReal = try { Get-RealPath $dest } catch { '' }
            if ($current -eq [IO.Path]::GetFullPath($source) -and $currentReal -and (Test-PathUnder $rootReal $currentReal)) { $stats.unchanged++; $newRecord[$name] = [ordered]@{ mode = 'link' }; continue }
            if ($current.StartsWith($agentsFull)) {
                Remove-SafeLink -ProjectRoot $ProjectRoot -Path $dest
            }
            elseif (-not ($currentReal -and (Test-PathUnder $rootReal $currentReal))) {
                # A link that leaves the project (or loops) is never kept as the entry: remove the link only.
                Write-Warning "removed link $dest -> $current (it leaves the project or loops); relinked to $source"
                Remove-SafeLink -ProjectRoot $ProjectRoot -Path $dest
            }
            else {
                Write-Warning "kept user link $dest -> $current"
                $stats.kept++; continue
            }
        }
        elseif (Test-Path -LiteralPath $dest) {
            $destHash = Get-TreeHash $dest
            $ownedCopy = $prevRecord.ContainsKey($name) -and $prevRecord[$name] -is [System.Collections.IDictionary] -and $prevRecord[$name]['mode'] -eq 'copy' -and $prevRecord[$name]['hash'] -eq $destHash
            if ($destHash -eq (Get-TreeHash $source) -or $ownedCopy) {
                # identical to the source (legacy copy), or our own recorded copy that nobody edited (refresh it)
                Remove-SafeTree -ProjectRoot $ProjectRoot -Path $dest
                $stats.replaced++
            }
            else {
                Write-Warning "kept host copy $dest (differs from $source; move edits into .agents or a '## local overlay' to relink)"
                $stats.kept++; continue
            }
        }
        # R15: a source that resolves outside the project (a link in .agents/ into another checkout) is never linked:
        # the host link would lead out of the project.
        $sourceReal = try { Get-RealPath $source } catch { '' }
        if (-not ($sourceReal -and (Test-PathUnder $rootReal $sourceReal))) {
            Write-Warning "skipped ${dest}: its source $source resolves outside the project ($sourceReal); not linked (replace that link in .agents with a real file)"
            $stats.kept++; continue
        }
        $mode = New-SafeLink -ProjectRoot $ProjectRoot -Link $dest -Source $source
        if ($mode -eq 'link') { $stats.linked++; $newRecord[$name] = [ordered]@{ mode = 'link' } }
        elseif ($mode -eq 'junction') { $stats.linked++; $newRecord[$name] = [ordered]@{ mode = 'link' } }
        else { $stats.fallback++; $newRecord[$name] = [ordered]@{ mode = 'copy'; hash = (Get-TreeHash $dest) } }
    }

    # A recorded copy whose source is gone: removed when it still equals what we wrote; an edited one is kept.
    foreach ($name in @($prevRecord.Keys)) {
        if ($expected.ContainsKey($name)) { continue }
        $rec = $prevRecord[$name]
        if (-not ($rec -is [System.Collections.IDictionary]) -or $rec['mode'] -ne 'copy') { continue }
        $stale = Join-Path $DestDir $name
        if (-not (Test-Path -LiteralPath $stale) -or (Test-IsLink $stale)) { continue }
        if ((Get-TreeHash $stale) -eq $rec['hash']) {
            Remove-SafeTree -ProjectRoot $ProjectRoot -Path $stale
            $stats.removed++
        }
        else {
            Write-Warning "kept host copy $stale (no longer in .agents, but edited since the tool copied it)"
            $stats.kept++
        }
    }

    # Remove only OUR stale links (into .agents, source gone). Never touch anything else.
    foreach ($item in Get-ChildItem -LiteralPath $DestDir -Force) {
        if ($expected.ContainsKey($item.Name)) { continue }
        if (Test-IsLink $item.FullName) {
            $t = Get-LinkTargetFull $item.FullName
            $tReal = try { Get-RealPath $item.FullName } catch { '' }
            if (-not ($tReal -and (Test-PathUnder $rootReal $tReal))) {
                # Only a link the old sync made is ours: target <path>/.agents/<kind>/<name> AND the link carries that
                # same <name> (the old sync always named a link after its target; E16). Any other is the user's and is
                # left exactly as it is (never followed, never written through).
                $leaf = Split-Path -Leaf ($t.TrimEnd('\', '/'))
                $mappedLeaf = if ($FromExtension -and $leaf.EndsWith($FromExtension)) { $leaf.Substring(0, $leaf.Length - $FromExtension.Length) + $ToExtension } else { $leaf }
                if ($t -match '[\\/]\.agents[\\/][^\\/]+[\\/][^\\/]+$' -and ($item.Name -eq $leaf -or $item.Name -eq $mappedLeaf)) {
                    Write-Warning "removed link $($item.FullName) -> $t (an old sync link that leaves the project or loops)"
                    Remove-SafeLink -ProjectRoot $ProjectRoot -Path $item.FullName
                    $stats.removed++
                }
                continue
            }
            if (-not $t.StartsWith($agentsFull)) { continue }
            # Stale (source gone), or a directory link in a files-only kind (old agent folder link).
            if (-not (Test-Path -LiteralPath $t) -or ($FilesOnly -and (Test-Path -LiteralPath $t -PathType Container))) {
                Remove-SafeLink -ProjectRoot $ProjectRoot -Path $item.FullName
                $stats.removed++
            }
            continue
        }
        if (-not $item.PSIsContainer) { continue }
        if ($FilesOnly) {
            # Windows copy fallback of an agent folder: remove only an identical copy.
            $srcFolder = Join-Path $SourceDir $item.Name
            if ((Test-Path -LiteralPath $srcFolder -PathType Container) -and (Get-TreeHash $item.FullName) -eq (Get-TreeHash $srcFolder)) {
                Remove-SafeTree -ProjectRoot $ProjectRoot -Path $item.FullName
                $stats.removed++
            }
        }
        elseif ($PruneCatalogCopies) {
            $candidates = @(Join-Path (Join-Path (Join-Path $PruneCatalogCopies 'core') 'skills') $item.Name)
            $packsDir = Join-Path $PruneCatalogCopies 'packs'
            if (Test-Path -LiteralPath $packsDir) {
                foreach ($p in Get-ChildItem -LiteralPath $packsDir -Directory -Force) {
                    $candidates += (Join-Path (Join-Path $p.FullName 'skills') $item.Name)
                }
            }
            $hash = $null
            foreach ($c in $candidates) {
                if (-not (Test-Path -LiteralPath $c -PathType Container)) { continue }
                if ($null -eq $hash) { $hash = Get-TreeHash $item.FullName }
                if ((Get-TreeHash $c) -eq $hash) {
                    Remove-SafeTree -ProjectRoot $ProjectRoot -Path $item.FullName
                    $stats.removed++
                    break
                }
            }
        }
    }
    if ($RecordFile -and $RecordKey) {
        # Stale links were removed above; drop names that are gone, keep the record of other keys.
        $doc = if ($recordDoc) { $recordDoc } else { @{} }
        $doc['version'] = 1
        $doc[$RecordKey] = $newRecord
        New-SafeDirectory -ProjectRoot $ProjectRoot -Path (Split-Path $RecordFile -Parent)
        Write-SafeText -ProjectRoot $ProjectRoot -Path $RecordFile -Value (($doc | ConvertTo-Json -Depth 6))
    }
    return $stats
}

function Invoke-ManifestCommand {
    param([string]$Command)
    if ([string]::IsNullOrWhiteSpace($Command)) { return $true }
    Write-Host "+ $Command"
    # A command made only of pwsh builtins (echo) never sets $LASTEXITCODE; under StrictMode reading it would throw.
    $global:LASTEXITCODE = 0
    # Output goes to the host: in the pipeline it would become part of the return value (a non-empty array is
    # truthy, so a failing command that prints anything would pass the gate).
    Invoke-Expression $Command | Out-Host
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { return $false }
    return $true
}

function Invoke-AgenticTool {
    param([string[]]$ToolArgs)

    # The tool's own output goes to the host (Out-Host), so the function returns the exit code only: a caller's
    # `exit (Invoke-AgenticTool ...)` must not swallow the output or exit with an array.
    if (Get-Command reins -ErrorAction SilentlyContinue) {
        & reins @ToolArgs | Out-Host
        return $LASTEXITCODE
    }

    $root = Get-Location
    # Not $home: it is PowerShell's read-only automatic variable.
    $pipelineHome = $env:AI_PIPELINE_HOME
    if ([string]::IsNullOrWhiteSpace($pipelineHome) -and (Test-Path (Join-Path $root '.agents/pipeline.home'))) {
        $pipelineHome = (Get-Content (Join-Path $root '.agents/pipeline.home') -Raw).Trim()
    }
    if ([string]::IsNullOrWhiteSpace($pipelineHome)) {
        Write-Error 'reins not found (PATH, AI_PIPELINE_HOME, or .agents/pipeline.home).'
        return 1
    }

    $proj = Join-Path $pipelineHome 'src/Agentic.Tool/Agentic.Tool.fsproj'
    if (Test-Path $proj) {
        $env:AI_PIPELINE_HOME = $pipelineHome
        dotnet run --project $proj -v q -- @ToolArgs | Out-Host
        return $LASTEXITCODE
    }

    # `bin/reins.ps1` since the rename; an older checkout still has `bin/agentic-tool.ps1`
    $psWrapper = Join-Path $pipelineHome 'bin/reins.ps1'
    if (-not (Test-Path $psWrapper)) { $psWrapper = Join-Path $pipelineHome 'bin/agentic-tool.ps1' }
    if (Test-Path $psWrapper) {
        $env:AI_PIPELINE_HOME = $pipelineHome
        & pwsh -NoProfile -File $psWrapper @ToolArgs | Out-Host
        return $LASTEXITCODE
    }

    Write-Error 'reins not found (PATH, AI_PIPELINE_HOME, or .agents/pipeline.home).'
    return 1
}
