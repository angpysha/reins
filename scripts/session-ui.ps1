# session-ui.ps1 — Basic local file-backed session UI over _code_agent/
# Usage:
#   pwsh ./scripts/session-ui.ps1
#   pwsh ./scripts/session-ui.ps1 -Port 8765 -RepoRoot /path/to/repo
#   pwsh ./scripts/session-ui.ps1 -GenerateOnly   # write HTML under .session-ui/ and exit
#
# Serves list + detail on http://127.0.0.1:<port>/ (re-reads disk each request).
# No tokens/hooks required (epic 006 optional later).

param(
    [string]$RepoRoot = '',
    [int]$Port = 8765,
    [switch]$GenerateOnly,
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'

function Find-RepoRoot {
    param([string]$Start)
    $dir = if ($Start) { (Resolve-Path $Start).Path } else { (Get-Location).Path }
    while ($dir) {
        if ((Test-Path (Join-Path $dir '.git')) -or
            (Test-Path (Join-Path $dir 'pipeline.manifest.json')) -or
            (Test-Path (Join-Path $dir '.specify'))) {
            return $dir
        }
        $parent = Split-Path $dir -Parent
        if (-not $parent -or $parent -eq $dir) { break }
        $dir = $parent
    }
    return (Get-Location).Path
}

if (-not $RepoRoot) { $RepoRoot = Find-RepoRoot }
$RepoRoot = (Resolve-Path $RepoRoot).Path
$CodeAgent = Join-Path $RepoRoot '_code_agent'
$OutDir = Join-Path $RepoRoot '.session-ui'

$SecretKeyPattern = '(?i)(password|secret|token|pat|api[_-]?key|authorization|credential|private[_-]?key)'

function Test-SecretKeyName {
    param([string]$Name)
    return [regex]::IsMatch($Name, $SecretKeyPattern)
}

function ConvertTo-SafeHtml {
    param($Value)
    if ($null -eq $Value) { return '' }
    $s = [string]$Value
    return ($s -replace '&', '&amp;' -replace '<', '&lt;' -replace '>', '&gt;' -replace '"', '&quot;')
}

function Get-RedactedObject {
    param($Obj, [int]$Depth = 0)
    if ($Depth -gt 8 -or $null -eq $Obj) { return $Obj }
    if ($Obj -is [string] -or $Obj -is [ValueType]) { return $Obj }
    if ($Obj -is [System.Collections.IDictionary]) {
        $out = [ordered]@{}
        foreach ($k in $Obj.Keys) {
            $key = [string]$k
            if (Test-SecretKeyName $key) { $out[$key] = '[redacted]' }
            else { $out[$key] = Get-RedactedObject $Obj[$k] ($Depth + 1) }
        }
        return $out
    }
    if ($Obj -is [System.Collections.IEnumerable] -and -not ($Obj -is [string])) {
        $list = @()
        foreach ($item in $Obj) { $list += ,(Get-RedactedObject $item ($Depth + 1)) }
        return $list
    }
    # PSCustomObject from ConvertFrom-Json
    $props = $Obj.PSObject.Properties
    if ($props) {
        $out = [ordered]@{}
        foreach ($p in $props) {
            if (Test-SecretKeyName $p.Name) { $out[$p.Name] = '[redacted]' }
            else { $out[$p.Name] = Get-RedactedObject $p.Value ($Depth + 1) }
        }
        return $out
    }
    return $Obj
}

function ConvertTo-PrettyJson {
    param($Obj)
    try {
        return ($Obj | ConvertTo-Json -Depth 12)
    } catch {
        return [string]$Obj
    }
}

function Get-SessionSummaries {
    $rows = [System.Collections.Generic.List[object]]::new()
    if (-not (Test-Path $CodeAgent)) { return @() }

    $dirs = Get-ChildItem -Path $CodeAgent -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notmatch '^\.' } |
        Sort-Object Name -Descending

    $byFeature = @{}
    foreach ($d in $dirs) {
        $statePath = Join-Path $d.FullName 'state.json'
        $row = [ordered]@{
            id               = $d.Name
            path             = $d.FullName
            ok               = $true
            error            = $null
            lane             = 'unconfirmed'
            lane_status      = $null
            feature_directory = $null
            phase            = $null
            owner_agent      = $null
            updated          = $d.LastWriteTimeUtc.ToString('o')
            is_latest        = $false
        }

        if (-not (Test-Path $statePath)) {
            $row.ok = $false
            $row.error = 'missing state.json'
            $rows.Add([pscustomobject]$row)
            continue
        }

        try {
            $raw = Get-Content -LiteralPath $statePath -Raw -ErrorAction Stop
            $state = $raw | ConvertFrom-Json -ErrorAction Stop
            $feature = $null
            if ($state.feature_directory) { $feature = [string]$state.feature_directory }
            elseif ($state.spec_kit -and $state.spec_kit.feature_directory) {
                $feature = [string]$state.spec_kit.feature_directory
            }
            $laneStatus = if ($state.lane_status) { [string]$state.lane_status } else { $null }
            $flow = if ($state.flow) { [string]$state.flow } else { $null }
            $lane = if ($flow) { $flow }
                elseif ($laneStatus -eq 'confirmed') { 'confirmed (no flow)' }
                elseif ($laneStatus) { "unconfirmed ($laneStatus)" }
                else { 'unconfirmed' }

            $row.lane = $lane
            $row.lane_status = $laneStatus
            $row.feature_directory = $feature
            $row.phase = if ($state.phase) { [string]$state.phase } else { $null }
            $row.owner_agent = if ($state.owner_agent) { [string]$state.owner_agent } else { $null }
            if ($state.updated) { $row.updated = [string]$state.updated }
            elseif ($state.created) { $row.updated = [string]$state.created }

            if ($feature) {
                if (-not $byFeature.ContainsKey($feature)) { $byFeature[$feature] = [System.Collections.Generic.List[object]]::new() }
                $byFeature[$feature].Add([pscustomobject]$row)
            }
        } catch {
            $row.ok = $false
            $row.error = "bad state.json: $($_.Exception.Message)"
        }
        $rows.Add([pscustomobject]$row)
    }

    foreach ($feature in @($byFeature.Keys)) {
        $group = @($byFeature[$feature] | Sort-Object { $_.updated } -Descending)
        if ($group.Count -gt 0) {
            $latestId = $group[0].id
            foreach ($r in $rows) {
                if ($r.id -eq $latestId -and $r.feature_directory -eq $feature) {
                    $r.is_latest = $true
                }
            }
        }
    }

    return @($rows)
}

function Get-SessionDetail {
    param([string]$SessionId)
    $dir = Join-Path $CodeAgent $SessionId
    if (-not (Test-Path $dir)) {
        return [pscustomobject]@{ ok = $false; error = "session not found: $SessionId"; id = $SessionId }
    }

    $detail = [ordered]@{
        ok                = $true
        id                = $SessionId
        path              = $dir
        error             = $null
        state             = $null
        state_raw_ok      = $false
        lane              = 'unconfirmed'
        lane_status       = $null
        flow              = $null
        feature_directory = $null
        phase             = 'not set'
        owner_agent       = 'not set'
        blockers          = @('not set')
        last_gate         = 'not set'
        steps             = @()
        events_truncated  = $false
        events            = @()
        usage_note        = 'Usage / tokens unavailable (epic 006 not required for this UI).'
    }

    $statePath = Join-Path $dir 'state.json'
    if (Test-Path $statePath) {
        try {
            $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -ErrorAction Stop
            $detail.state_raw_ok = $true
            $detail.state = Get-RedactedObject $state
            if ($state.feature_directory) { $detail.feature_directory = [string]$state.feature_directory }
            elseif ($state.spec_kit -and $state.spec_kit.feature_directory) {
                $detail.feature_directory = [string]$state.spec_kit.feature_directory
            }
            $detail.lane_status = if ($state.lane_status) { [string]$state.lane_status } else { $null }
            $detail.flow = if ($state.flow) { [string]$state.flow } else { $null }
            $detail.lane = if ($detail.flow) { $detail.flow }
                elseif ($detail.lane_status -eq 'confirmed') { 'confirmed (no flow)' }
                elseif ($detail.lane_status) { "unconfirmed ($($detail.lane_status))" }
                else { 'unconfirmed' }
            if ($state.phase) { $detail.phase = [string]$state.phase }
            if ($state.owner_agent) { $detail.owner_agent = [string]$state.owner_agent }
            if ($state.blockers) {
                $detail.blockers = @($state.blockers | ForEach-Object { [string]$_ })
                if ($detail.blockers.Count -eq 0) { $detail.blockers = @('not set') }
            }
            if ($state.last_gate) { $detail.last_gate = [string]$state.last_gate }
            elseif ($state.lastGate) { $detail.last_gate = [string]$state.lastGate }
        } catch {
            $detail.ok = $true  # soft-fail detail: still show steps
            $detail.error = "bad state.json: $($_.Exception.Message)"
            $detail.state_raw_ok = $false
        }
    } else {
        $detail.error = 'missing state.json'
    }

    $stepsDir = Join-Path $dir 'steps'
    $steps = [System.Collections.Generic.List[object]]::new()
    if (Test-Path $stepsDir) {
        Get-ChildItem -Path $stepsDir -Recurse -File -ErrorAction SilentlyContinue |
            Sort-Object FullName |
            ForEach-Object {
                $rel = $_.FullName.Substring($dir.Length).TrimStart([char]'\', [char]'/')
                $relNorm = $rel.Replace('\', '/')
                $steps.Add([pscustomobject]@{
                    path     = $relNorm
                    name     = $_.Name
                    modified = $_.LastWriteTimeUtc.ToString('o')
                    size     = $_.Length
                })
            }
    }
    # Also list top-level checkpoint-ish folders
    foreach ($extra in @('checkpoints', 'gates')) {
        $extraDir = Join-Path $dir $extra
        if (Test-Path $extraDir) {
            Get-ChildItem -Path $extraDir -Recurse -File -ErrorAction SilentlyContinue |
                Sort-Object FullName |
                ForEach-Object {
                    $rel = $_.FullName.Substring($dir.Length).TrimStart([char]'\', [char]'/')
                    $relNorm = $rel.Replace('\', '/')
                    $steps.Add([pscustomobject]@{
                        path     = $relNorm
                        name     = $_.Name
                        modified = $_.LastWriteTimeUtc.ToString('o')
                        size     = $_.Length
                    })
                }
        }
    }
    $detail.steps = @($steps)

    $eventsPath = Join-Path $dir 'events.jsonl'
    if (Test-Path $eventsPath) {
        $lines = Get-Content -LiteralPath $eventsPath -ErrorAction SilentlyContinue
        $max = 100
        if ($lines.Count -gt $max) {
            $detail.events_truncated = $true
            $lines = $lines | Select-Object -Last $max
        }
        $ev = [System.Collections.Generic.List[object]]::new()
        foreach ($line in $lines) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            try {
                $obj = $line | ConvertFrom-Json -ErrorAction Stop
                $ev.Add((Get-RedactedObject $obj))
            } catch {
                $ev.Add([pscustomobject]@{ raw = [string]$line; parse_error = $true })
            }
        }
        $detail.events = @($ev)
    }

    return [pscustomobject]$detail
}

function Get-SharedCss {
    return @'
:root {
  --bg: #f6f4ef;
  --ink: #1c1b19;
  --muted: #5c574e;
  --line: #d9d2c5;
  --card: #fffdf8;
  --accent: #0b5f4a;
  --warn: #8a4b12;
  --bad: #8b1e1e;
  --ok: #0b5f4a;
  --mono: "SF Mono", "Menlo", "Consolas", monospace;
  --sans: "Iowan Old Style", "Palatino Linotype", Palatino, Georgia, serif;
}
* { box-sizing: border-box; }
body {
  margin: 0; padding: 2rem 1.25rem 3rem;
  font-family: var(--sans); color: var(--ink); background:
    radial-gradient(ellipse at top left, #efe8d8 0%, transparent 55%),
    linear-gradient(180deg, #faf7f0, var(--bg));
  line-height: 1.45;
}
main { max-width: 920px; margin: 0 auto; }
h1 { font-size: 1.75rem; margin: 0 0 0.35rem; letter-spacing: -0.02em; }
h2 { font-size: 1.15rem; margin: 1.75rem 0 0.6rem; }
.lead { color: var(--muted); margin: 0 0 1.5rem; }
a { color: var(--accent); }
.meta { font-family: var(--mono); font-size: 0.8rem; color: var(--muted); }
table { width: 100%; border-collapse: collapse; background: var(--card);
  border: 1px solid var(--line); }
th, td { text-align: left; padding: 0.65rem 0.75rem; border-bottom: 1px solid var(--line);
  vertical-align: top; font-size: 0.95rem; }
th { font-size: 0.75rem; text-transform: uppercase; letter-spacing: 0.04em; color: var(--muted); }
tr:last-child td { border-bottom: 0; }
.badge {
  display: inline-block; padding: 0.1rem 0.45rem; border: 1px solid var(--line);
  border-radius: 999px; font-size: 0.75rem; font-family: var(--mono);
}
.badge.warn { color: var(--warn); border-color: #e0b888; }
.badge.bad { color: var(--bad); border-color: #e0a0a0; background: #fff5f5; }
.badge.ok { color: var(--ok); border-color: #9ccbb8; }
.badge.latest { color: var(--accent); border-color: #9ccbb8; }
.empty {
  padding: 1.5rem; border: 1px dashed var(--line); background: var(--card);
  color: var(--muted);
}
pre {
  background: #1c1b19; color: #f3efe6; padding: 1rem; overflow: auto;
  font-family: var(--mono); font-size: 0.78rem; line-height: 1.4;
  border-radius: 4px;
}
.grid { display: grid; gap: 0.75rem; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); }
.field {
  background: var(--card); border: 1px solid var(--line); padding: 0.75rem;
}
.field .label { font-size: 0.72rem; text-transform: uppercase; letter-spacing: 0.04em;
  color: var(--muted); margin-bottom: 0.25rem; }
.field .value { font-family: var(--mono); font-size: 0.9rem; word-break: break-word; }
.nav { margin-bottom: 1.25rem; }
.hint { font-size: 0.85rem; color: var(--muted); margin-top: 1rem; }
'@
}

function Write-IndexHtml {
    param([object[]]$Sessions)
    $css = Get-SharedCss
    $rowsHtml = ''
    if (-not $Sessions -or $Sessions.Count -eq 0) {
        $rowsHtml = '<div class="empty"><strong>No sessions yet.</strong><br/>Create a session under <code>_code_agent/{session}/</code> with a <code>state.json</code>, then refresh.</div>'
    } else {
        $trs = foreach ($s in $Sessions) {
            $id = ConvertTo-SafeHtml $s.id
            if (-not $s.ok) {
                $laneBadge = '<span class="badge bad">bad state</span>'
                $feature = ConvertTo-SafeHtml $s.error
                $link = "<a href=`"/session/$id`">$id</a>"
            } else {
                $lane = ConvertTo-SafeHtml $s.lane
                $laneClass = if ($s.lane -match 'unconfirmed') { 'warn' } else { 'ok' }
                $laneBadge = "<span class=`"badge $laneClass`">$lane</span>"
                if ($s.is_latest) { $laneBadge += ' <span class="badge latest">latest</span>' }
                $feature = if ($s.feature_directory) { ConvertTo-SafeHtml $s.feature_directory } else { '<em>not set</em>' }
                $link = "<a href=`"/session/$id`">$id</a>"
            }
            $updated = ConvertTo-SafeHtml $s.updated
            "<tr><td>$link</td><td>$laneBadge</td><td class=`"meta`">$feature</td><td class=`"meta`">$updated</td></tr>"
        }
        $rowsHtml = "<table><thead><tr><th>Session</th><th>Lane</th><th>Spec Kit feature</th><th>Updated</th></tr></thead><tbody>$($trs -join '')</tbody></table>"
    }

    $root = ConvertTo-SafeHtml $CodeAgent
    return @"
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<title>Pipeline sessions</title>
<style>$css</style>
</head>
<body>
<main>
  <h1>Pipeline sessions</h1>
  <p class="lead">Local read-only view of <code>_code_agent/</code>. Tokens/hooks not required.</p>
  $rowsHtml
  <p class="hint meta">Source: $root</p>
</main>
</body>
</html>
"@
}

function Write-DetailHtml {
    param($Detail)
    $css = Get-SharedCss
    $id = ConvertTo-SafeHtml $Detail.id

    if (-not $Detail.ok -and $Detail.error -match 'not found') {
        return @"
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"/><title>Not found</title><style>$css</style></head>
<body><main>
<div class="nav"><a href="/">&larr; Sessions</a></div>
<h1>Session not found</h1>
<p class="empty">$(ConvertTo-SafeHtml $Detail.error)</p>
</main></body></html>
"@
    }

    $errBanner = ''
    if ($Detail.error) {
        $errBanner = "<p><span class=`"badge bad`">soft-fail</span> $(ConvertTo-SafeHtml $Detail.error)</p>"
    }

    $feature = if ($Detail.feature_directory) {
        $fd = ConvertTo-SafeHtml $Detail.feature_directory
        $href = '/' + ($Detail.feature_directory -replace '\\', '/')
        # File links are path references only (browser can't open repo files); show copyable path
        "<span class=`"meta`">$fd</span>"
    } else { '<em>not set</em>' }

    $blockers = ($Detail.blockers | ForEach-Object { ConvertTo-SafeHtml $_ }) -join ', '
    $laneClass = if ($Detail.lane -match 'unconfirmed') { 'warn' } else { 'ok' }

    $stepsRows = ''
    if (-not $Detail.steps -or $Detail.steps.Count -eq 0) {
        $stepsRows = '<div class="empty">No steps/checkpoints on disk yet.</div>'
    } else {
        $trs = foreach ($st in $Detail.steps) {
            "<tr><td class=`"meta`">$(ConvertTo-SafeHtml $st.path)</td><td class=`"meta`">$(ConvertTo-SafeHtml $st.modified)</td><td class=`"meta`">$($st.size)</td></tr>"
        }
        $stepsRows = "<table><thead><tr><th>Path</th><th>Modified (UTC)</th><th>Bytes</th></tr></thead><tbody>$($trs -join '')</tbody></table>"
    }

    $eventsHtml = ''
    if ($Detail.events -and $Detail.events.Count -gt 0) {
        $note = if ($Detail.events_truncated) { '<p class="hint">Showing last 100 events.</p>' } else { '' }
        $eventsHtml = "<h2>Events</h2>$note<pre>$(ConvertTo-SafeHtml (ConvertTo-PrettyJson $Detail.events))</pre>"
    }

    $stateJson = if ($Detail.state) { ConvertTo-SafeHtml (ConvertTo-PrettyJson $Detail.state) } else { '' }

    return @"
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<title>Session $id</title>
<style>$css</style>
</head>
<body>
<main>
  <div class="nav"><a href="/">&larr; Sessions</a></div>
  <h1>$id</h1>
  <p class="lead">Session detail — file-backed, offline.</p>
  $errBanner
  <div class="grid">
    <div class="field"><div class="label">Lane</div><div class="value"><span class="badge $laneClass">$(ConvertTo-SafeHtml $Detail.lane)</span></div></div>
    <div class="field"><div class="label">Lane status</div><div class="value">$(ConvertTo-SafeHtml $(if ($Detail.lane_status) { $Detail.lane_status } else { 'not set' }))</div></div>
    <div class="field"><div class="label">Phase</div><div class="value">$(ConvertTo-SafeHtml $Detail.phase)</div></div>
    <div class="field"><div class="label">Owner agent</div><div class="value">$(ConvertTo-SafeHtml $Detail.owner_agent)</div></div>
    <div class="field"><div class="label">Last gate</div><div class="value">$(ConvertTo-SafeHtml $Detail.last_gate)</div></div>
    <div class="field"><div class="label">Blockers</div><div class="value">$blockers</div></div>
  </div>
  <h2>Spec Kit</h2>
  <p>Feature directory: $feature</p>
  <h2>Checkpoints / steps</h2>
  $stepsRows
  $eventsHtml
  <h2>Agent handoff (state)</h2>
  <pre>$stateJson</pre>
  <p class="hint">$(ConvertTo-SafeHtml $Detail.usage_note)</p>
</main>
</body>
</html>
"@
}

function Write-StaticSite {
    if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }
    $sessions = @(Get-SessionSummaries)
    Set-Content -LiteralPath (Join-Path $OutDir 'index.html') -Value (Write-IndexHtml -Sessions $sessions) -Encoding utf8
    $sessionsDir = Join-Path $OutDir 'session'
    if (-not (Test-Path $sessionsDir)) { New-Item -ItemType Directory -Path $sessionsDir | Out-Null }
    foreach ($s in $sessions) {
        $detail = Get-SessionDetail -SessionId $s.id
        Set-Content -LiteralPath (Join-Path $sessionsDir "$($s.id).html") -Value (Write-DetailHtml -Detail $detail) -Encoding utf8
    }
    # Soft-fail demo: if someone asks for unknown, static site won't have it; server handles dynamically
    Write-Host "Wrote static site to $OutDir ($($sessions.Count) session(s))"
}

function Invoke-Smoke {
    Write-Host "Smoke: scanning $CodeAgent"
    $sessions = @(Get-SessionSummaries)
    Write-Host "  sessions: $($sessions.Count)"
    $target = $sessions | Where-Object { $_.id -eq '20260719-stable-flow' } | Select-Object -First 1
    if (-not $target) {
        Write-Host "  WARN sample session 20260719-stable-flow not present — list-only smoke"
        if ($sessions.Count -eq 0) {
            $empty = Write-IndexHtml -Sessions @()
            if ($empty -notmatch 'No sessions yet') { throw 'Empty state HTML missing hint' }
        }
        return
    }
    if (-not $target.ok) { throw "sample session soft-failed unexpectedly: $($target.error)" }
    if ($target.feature_directory -notmatch '005-stable-flow') {
        Write-Host "  WARN feature_directory unexpected: $($target.feature_directory)"
    }
    $detail = Get-SessionDetail -SessionId $target.id
    if (-not $detail.feature_directory) { throw 'detail missing feature_directory' }
    if (-not ($detail.steps | Where-Object { $_.path -match 'steps/' })) {
        Write-Host '  WARN no steps/* files (ok if session has none)'
    } else {
        Write-Host "  steps: $($detail.steps.Count)"
    }
    $html = Write-DetailHtml -Detail $detail
    if ($html -notmatch 'Usage / tokens unavailable') { throw 'detail missing usage placeholder' }
    if ($html -notmatch [regex]::Escape($target.id)) { throw 'detail missing session id' }

    # Soft-fail row
    $badDir = Join-Path $CodeAgent '_smoke-bad-state'
    $created = $false
    try {
        New-Item -ItemType Directory -Path $badDir -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $badDir 'state.json') -Value '{not-json' -Encoding utf8
        $created = $true
        $all = @(Get-SessionSummaries)
        $bad = $all | Where-Object { $_.id -eq '_smoke-bad-state' } | Select-Object -First 1
        if (-not $bad -or $bad.ok) { throw 'expected soft-fail row for bad state.json' }
        $good = $all | Where-Object { $_.id -eq '20260719-stable-flow' -and $_.ok } | Select-Object -First 1
        if (-not $good) { throw 'good session disappeared when bad row present' }
        Write-Host '  soft-fail bad state.json: OK'
    } finally {
        if ($created -and (Test-Path $badDir)) { Remove-Item -LiteralPath $badDir -Recurse -Force }
    }
    Write-Host 'Smoke OK'
}

function Start-SessionUiServer {
    $prefix = "http://127.0.0.1:$Port/"
    $listener = [System.Net.HttpListener]::new()
    $listener.Prefixes.Add($prefix)
    try {
        $listener.Start()
    } catch {
        throw "Failed to bind $prefix — $($_.Exception.Message). Try -Port another value."
    }
    Write-Host "Session UI: $prefix  (Ctrl+C to stop)"
    Write-Host "Repo: $RepoRoot"
    Write-Host "Sessions: $CodeAgent"

    try {
        while ($listener.IsListening) {
            $ctx = $listener.GetContext()
            $req = $ctx.Request
            $res = $ctx.Response
            try {
                $path = [System.Uri]::UnescapeDataString($req.Url.AbsolutePath.TrimEnd('/'))
                if ([string]::IsNullOrEmpty($path)) { $path = '/' }

                if ($path -eq '/' -or $path -eq '/index.html') {
                    $body = Write-IndexHtml -Sessions @(Get-SessionSummaries)
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
                    $res.ContentType = 'text/html; charset=utf-8'
                    $res.StatusCode = 200
                    $res.OutputStream.Write($bytes, 0, $bytes.Length)
                }
                elseif ($path -match '^/session/([^/]+)$') {
                    $sid = $Matches[1]
                    $detail = Get-SessionDetail -SessionId $sid
                    $body = Write-DetailHtml -Detail $detail
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($body)
                    $res.ContentType = 'text/html; charset=utf-8'
                    $res.StatusCode = if ($detail.error -match 'not found') { 404 } else { 200 }
                    $res.OutputStream.Write($bytes, 0, $bytes.Length)
                }
                elseif ($path -eq '/health') {
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes('ok')
                    $res.ContentType = 'text/plain'
                    $res.StatusCode = 200
                    $res.OutputStream.Write($bytes, 0, $bytes.Length)
                }
                else {
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes('Not found')
                    $res.StatusCode = 404
                    $res.ContentType = 'text/plain'
                    $res.OutputStream.Write($bytes, 0, $bytes.Length)
                }
            } catch {
                $msg = "error: $($_.Exception.Message)"
                $bytes = [System.Text.Encoding]::UTF8.GetBytes($msg)
                $res.StatusCode = 500
                $res.ContentType = 'text/plain'
                try { $res.OutputStream.Write($bytes, 0, $bytes.Length) } catch { }
            } finally {
                try { $res.OutputStream.Close() } catch { }
                try { $res.Close() } catch { }
            }
        }
    } finally {
        $listener.Stop()
        $listener.Close()
    }
}

# --- main ---
if ($Smoke) {
    Invoke-Smoke
    exit 0
}

Write-StaticSite

if ($GenerateOnly) {
    Write-Host "Open file://$((Join-Path $OutDir 'index.html') -replace ' ', '%20')"
    exit 0
}

Start-SessionUiServer
