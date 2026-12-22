# sync-to-host.ps1 — project .agents/ into one or more agent hosts (pwsh).
# Every skill/agent/rule lives ONCE in .agents/; hosts get one RELATIVE symlink per entry
# (e.g. .claude/skills/checkpoint -> ../../.agents/skills/checkpoint). Host-only entries
# (user skills, Spec Kit commands, hooks, settings) are never modified or deleted.
#
# Usage: pwsh -File sync-to-host.ps1 [-Target DIR] [-AgentHost auto|all|manual|cursor,claude,...] [-Check]
#   -Check  dry check of the sync inputs (no write): .agents/ present, hosts known, every host folder inside the
#           project. Exit 0 when sync can run. `apply` runs it before it removes host copies (N2).
param(
    [string]$Target = (Get-Location).Path,
    [string]$AgentHost = 'auto',
    [switch]$Check
)

# Q12: a library that does not load (missing, unparsable) stops this script with a clear message and a non-zero exit;
# it never goes on half-working. The F# caller treats a non-zero exit as FAIL.
$libPath = Join-Path $PSScriptRoot 'lib/PipelineScripts.ps1'
$eapBefore = $ErrorActionPreference
try {
    $ErrorActionPreference = 'Stop'
    . $libPath
} catch {
    [Console]::Error.WriteLine("FAIL cannot load $libPath : $($_.Exception.Message) (the script library is broken or missing; restore it with: reins update)")
    exit 3
} finally {
    $ErrorActionPreference = $eapBefore
}
foreach ($fn in @('Sync-LinkedEntries', 'Test-IsLink', 'Get-LinkTargetFull', 'Assert-InsideProject')) {
    if (-not (Get-Command $fn -CommandType Function -ErrorAction SilentlyContinue)) {
        [Console]::Error.WriteLine("FAIL $libPath does not define $fn (the script library is broken; restore it with: reins update)")
        exit 3
    }
}

$Target = (Resolve-Path $Target).Path
$Src = Join-Path $Target '.agents'

if (-not (Test-Path $Src)) {
    Write-Error "$Src not found — run 'reins install' first"
    exit 1
}

# Catalog root, used only to recognise host-side copies of skills that left .agents/skills/.
function Get-CatalogRoot {
    $candidates = @($env:AI_PIPELINE_HOME)
    $homeFile = Join-Path $Src 'pipeline.home'
    if (Test-Path -LiteralPath $homeFile) { $candidates += (Get-Content -LiteralPath $homeFile -Raw).Trim() }
    $candidates += (Split-Path $PSScriptRoot -Parent)
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath (Join-Path (Join-Path $c 'core') 'skills'))) { return (Resolve-Path -LiteralPath $c).Path }
    }
    return ''
}
$CatalogRoot = Get-CatalogRoot

# gemini, opencode (D): no folder projection; their briefs point at .agents/ paths.
# copilot (008 T012): only the skills kind, into .github/skills/<name> (the folder Spec Kit's `speckit-*` skills and the
# user's own skills share). A record in .agents/host-projection.json names what the tool projected there.
$Known = @('cursor', 'claude', 'windsurf', 'codex', 'agents-md', 'manual', 'copilot', 'gemini', 'opencode')

function Get-DetectedHosts {
    $hosts = [System.Collections.Generic.List[string]]::new()
    if (Test-Path (Join-Path $Target '.cursor')) { $hosts.Add('cursor') }
    if ((Test-Path (Join-Path $Target '.claude')) -or (Test-Path (Join-Path $Target 'CLAUDE.md'))) { $hosts.Add('claude') }
    if (Test-Path (Join-Path $Target '.windsurf')) { $hosts.Add('windsurf') }
    if ($hosts.Count -eq 0) { $hosts.Add('cursor') }
    return $hosts
}

function Get-ManifestHosts {
    $path = Join-Path $Target 'pipeline.manifest.json'
    if (-not (Test-Path $path)) { return @() }
    try {
        $m = Get-Content $path -Raw | ConvertFrom-Json
        if ($m.PSObject.Properties.Name -contains 'hosts' -and $m.hosts) { return @($m.hosts) }
        if ($m.PSObject.Properties.Name -contains 'host' -and $m.host) { return @($m.host) }
    }
    catch { }
    return @()
}

# Host layout: kind -> (dest subdir, extension mapping for rules)
$Layouts = @{
    cursor   = @{ root = '.cursor';   kinds = @(@('skills', '', ''), @('agents', '', ''), @('rules', '', '')) }
    claude   = @{ root = '.claude';   kinds = @(@('skills', '', ''), @('agents', '', ''), @('rules', '.mdc', '.md')) }
    windsurf = @{ root = '.windsurf'; kinds = @(@('skills', '', ''), @('agents', '', ''), @('rules', '.mdc', '.md')) }
    copilot  = @{ root = '.github';   kinds = @(,@('skills', '', '')); shared = $true }
}

function Invoke-HostSync {
    param([string]$Name)
    if (-not $Layouts.ContainsKey($Name)) {
        Write-Host "INFO $Name — no folder projection (reads AGENTS.md / .agents/ directly)"
        return
    }
    $layout = $Layouts[$Name]
    foreach ($kind in $layout.kinds) {
        $sub, $fromExt, $toExt = $kind
        $dest = Join-Path (Join-Path $Target $layout.root) $sub
        $extra = @{}
        if ($sub -eq 'agents') { $extra.FilesOnly = $true }   # per-agent folders never reach a host
        if ($layout.ContainsKey('shared') -and $layout.shared) {
            # A folder other tools write to: never prune by catalog hash, never touch speckit-*; only the record's copies go.
            $extra.ExcludePrefix = @('speckit-')
            $extra.RecordFile = Join-Path $Src 'host-projection.json'
            $extra.RecordKey = "$Name-$sub"
        }
        elseif ($sub -eq 'skills' -and $CatalogRoot) { $extra.PruneCatalogCopies = $CatalogRoot }
        $s = Sync-LinkedEntries -SourceDir (Join-Path $Src $sub) -DestDir $dest -AgentsRoot $Src -ProjectRoot $Target -FromExtension $fromExt -ToExtension $toExt @extra
        $rel = [IO.Path]::GetRelativePath($Target, $dest)
        Write-Host ("sync -> {0,-18} linked={1} unchanged={2} deduped={3} kept={4} stale-removed={5} fallback={6}" -f `
                $rel, $s.linked, $s.unchanged, $s.replaced, $s.kept, $s.removed, $s.fallback)
    }
}

$hosts = switch ($AgentHost) {
    'auto' {
        $m = @(Get-ManifestHosts)
        if ($m.Count -gt 0) { $m } else { Get-DetectedHosts }
    }
    'all' { @('cursor', 'claude', 'windsurf') }
    default { $AgentHost.Split(',', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim().ToLowerInvariant() } }
}

foreach ($h in $hosts) {
    if ($h -notin $Known) { Write-Error "unknown host: $h"; exit 1 }
}
if ($hosts -contains 'manual') {
    Write-Host 'INFO manual host — no projection (.agents/ only)'
    exit 0
}

if ($Check) {
    foreach ($h in ($hosts | Select-Object -Unique)) {
        if (-not $Layouts.ContainsKey($h)) { continue }
        foreach ($kind in $Layouts[$h].kinds) {
            $dest = Join-Path (Join-Path $Target $Layouts[$h].root) $kind[0]
            Assert-InsideProject -ProjectRoot $Target -Path $dest -Parent
        }
    }
    foreach ($sub in @('skills', 'agents', 'rules')) {
        $d = Join-Path $Src $sub
        if (Test-Path -LiteralPath $d) { Get-ChildItem -LiteralPath $d -Force | Out-Null }
    }
    Write-Host "OK sync check ($((@($hosts) | Select-Object -Unique) -join ','))"
    exit 0
}

foreach ($h in ($hosts | Select-Object -Unique)) { Invoke-HostSync $h }
Write-Host "OK sync complete ($((@($hosts) | Select-Object -Unique) -join ','))"
