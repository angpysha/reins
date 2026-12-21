# SafeIO.ps1 - the only place where the pipeline scripts installed into a project write, copy, move, link or
# delete files (path safety, contracts/registries.md). Every helper takes the project root and refuses
# (throws, nothing written) when the real path - links followed on every segment - leaves it. Recursive deletes
# and copies never traverse a link (symlink, junction or any reparse point). Dot-sourced by PipelineScripts.ps1
# and by the scripts that do not use the rest of that library (dashboard.ps1, session-ui.ps1).
# A scan test (tests/Agentic.Tool.Tests, "installed pwsh scripts write only through SafeIO.ps1") fails on any
# raw Set-Content, Out-File, Add-Content, Copy-Item, Move-Item, Remove-Item or New-Item outside this file.

# --- Path safety (N1): never write through a link that leaves the project; never traverse a link when deleting. ---

function Get-RealPath {
    # Canonical path: links followed on every segment (at most 40 hops); a missing tail is kept as written.
    param([string]$Path)
    $full = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetPathRoot($full)
    $segs = [Collections.Generic.List[string]]::new()
    foreach ($x in $full.Substring($root.Length).Split([char[]]@('/', '\'), [StringSplitOptions]::RemoveEmptyEntries)) { $segs.Add($x) }
    $cur = $root; $hops = 0; $i = 0
    while ($i -lt $segs.Count) {
        $next = Join-Path $cur $segs[$i]
        $item = Get-Item -LiteralPath $next -Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and $item.LinkTarget) {
            if (++$hops -gt 40) { throw "link loop at $next" }
            $t = [string]$item.LinkTarget
            if (-not [IO.Path]::IsPathRooted($t)) { $t = Join-Path $cur $t }
            $t = [IO.Path]::GetFullPath($t)
            $tRoot = [IO.Path]::GetPathRoot($t)
            $rest = @($t.Substring($tRoot.Length).Split([char[]]@('/', '\'), [StringSplitOptions]::RemoveEmptyEntries))
            if ($i + 1 -lt $segs.Count) { $rest += $segs.GetRange($i + 1, $segs.Count - $i - 1) }
            $segs = [Collections.Generic.List[string]]::new(); foreach ($x in $rest) { $segs.Add($x) }
            $cur = $tRoot; $i = 0
            continue
        }
        $cur = $next; $i++
    }
    return $cur
}

function Test-PathUnder {
    param([string]$Root, [string]$Path)
    $cmp = if ($IsLinux) { [StringComparison]::Ordinal } else { [StringComparison]::OrdinalIgnoreCase }
    $r = $Root.TrimEnd([IO.Path]::DirectorySeparatorChar)
    $p = $Path.TrimEnd([IO.Path]::DirectorySeparatorChar)
    return ($p.Equals($r, $cmp) -or $p.StartsWith($r + [IO.Path]::DirectorySeparatorChar, $cmp))
}

function Assert-InsideProject {
    # Throws when the real path of $Path (its parent when -Parent) leaves the project root.
    param([string]$ProjectRoot, [string]$Path, [switch]$Parent)
    $rootReal = Get-RealPath $ProjectRoot
    $probe = if ($Parent) { Join-Path (Get-RealPath (Split-Path ([IO.Path]::GetFullPath($Path)) -Parent)) (Split-Path $Path -Leaf) } else { Get-RealPath $Path }
    if (-not (Test-PathUnder $rootReal $probe)) {
        throw "path safety: refused to write $Path, it resolves to $probe outside the project $rootReal"
    }
}

function Remove-LinkOnly {
    param([string]$Path)
    (Get-Item -LiteralPath $Path -Force).Delete()
}

function Remove-TreeNoFollow {
    # Recursive delete that never traverses a link or junction: a link is deleted as a link.
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) { return }
    if ($item.LinkTarget -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $item.Delete(); return }
    if ($item.PSIsContainer) {
        foreach ($c in Get-ChildItem -LiteralPath $Path -Force) { Remove-TreeNoFollow $c.FullName }
        [IO.Directory]::Delete($Path)
    }
    else { [IO.File]::Delete($Path) }
}

function New-SafeLink {
    # Create Link -> relative path to Source. Falls back to junction (dirs, Windows w/o symlink
    # privilege) or copy (files). Returns 'link' | 'junction' | 'copy'.
    param([string]$ProjectRoot, [string]$Link, [string]$Source)
    $parent = Split-Path $Link -Parent
    New-SafeDirectory -ProjectRoot $ProjectRoot -Path $parent
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $Link -Parent
    # Relative path between the REAL folders, so a linked parent can never make the link point at itself.
    $realParent = Get-RealPath $parent
    $realSource = Get-RealPath $Source
    $realLink = Join-Path $realParent (Split-Path $Link -Leaf)
    if (Test-PathUnder $realLink $realSource) {
        throw "path safety: refused to create link $Link -> $Source, it would point to itself or inside itself ($realSource)"
    }
    $relative = [IO.Path]::GetRelativePath($realParent, $realSource)
    $isDir = Test-Path -LiteralPath $Source -PathType Container
    # REINS_NO_LINKS=1 forces the copy fallback (tests simulate a host that cannot make links).
    $noLinks = $env:REINS_NO_LINKS -eq '1'
    try {
        if ($noLinks) { throw 'links disabled by REINS_NO_LINKS' }
        if ($isDir) { [IO.Directory]::CreateSymbolicLink($Link, $relative) | Out-Null }
        else { [IO.File]::CreateSymbolicLink($Link, $relative) | Out-Null }
        return 'link'
    }
    catch {
        if ($isDir -and $IsWindows -and -not $noLinks) {
            New-Item -ItemType Junction -Path $Link -Target $Source | Out-Null
            return 'junction'
        }
        if ($isDir) { Copy-SafeTree -ProjectRoot $ProjectRoot -Source $Source -Destination $Link }
        else { Copy-SafeFile -ProjectRoot $ProjectRoot -Source $Source -Destination $Link }
        return 'copy'
    }
}

function New-SafeDirectory {
    param([string]$ProjectRoot, [string]$Path)
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $Path
    [void][IO.Directory]::CreateDirectory($Path)
}

function Write-SafeText {
    # Same bytes as `Set-Content -Encoding utf8`: UTF-8 without BOM plus one platform newline.
    param([string]$ProjectRoot, [string]$Path, [string]$Value)
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $Path
    [IO.File]::WriteAllText($Path, $Value + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
}

function Copy-SafeFile {
    param([string]$ProjectRoot, [string]$Source, [string]$Destination)
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $Destination
    [IO.File]::Copy($Source, $Destination, $true)
}

function Copy-SafeTree {
    # Recursive copy that skips links in the source and guards every target.
    param([string]$ProjectRoot, [string]$Source, [string]$Destination)
    New-SafeDirectory -ProjectRoot $ProjectRoot -Path $Destination
    foreach ($c in Get-ChildItem -LiteralPath $Source -Force) {
        if ($c.LinkTarget -or ($c.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        $d = Join-Path $Destination $c.Name
        if ($c.PSIsContainer) { Copy-SafeTree -ProjectRoot $ProjectRoot -Source $c.FullName -Destination $d }
        else { Copy-SafeFile -ProjectRoot $ProjectRoot -Source $c.FullName -Destination $d }
    }
}

function Remove-SafeLink {
    # Deletes a link itself (never its target); its folder must be inside the project.
    param([string]$ProjectRoot, [string]$Path)
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $Path -Parent
    Remove-LinkOnly $Path
}

function Remove-SafeTree {
    param([string]$ProjectRoot, [string]$Path)
    Assert-InsideProject -ProjectRoot $ProjectRoot -Path $Path -Parent
    Remove-TreeNoFollow $Path
}
