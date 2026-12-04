# RunView.ps1 - read-only run data for dashboard.ps1 and session-ui.ps1 (spec 014, agent steps).
#
# The data comes from `agentic-tool runs --snapshot --target <project>`: one JSON document with every session's run
# status, open cards, steps, gates and secret events. That command takes no session lock, never persists `stale` and
# writes nothing (not in the project, not in the per-user state). This file writes nothing either.
#
# The dashboard is read-only with respect to runs: it never resumes an engine run and never supplies a gate verdict.
# A gate is answered by the human in the host chat with the gate word; the run is advanced by
# `agentic-tool step next <session>`.
#
# Every value taken from a session file is HTML-encoded before it is put in a page. Secret events carry the rule,
# file and line only (the tool copies no other field); a secret value is never read or shown.

function Get-AgenticToolCommand {
    # The binary that launched the dashboard (AGENTIC_TOOL_EXE, plus AGENTIC_TOOL_DLL under the dotnet host), else
    # agentic-tool on PATH. $null when there is none.
    if ($env:AGENTIC_TOOL_EXE -and (Test-Path -LiteralPath $env:AGENTIC_TOOL_EXE)) {
        $prefix = @()
        if ($env:AGENTIC_TOOL_DLL -and (Test-Path -LiteralPath $env:AGENTIC_TOOL_DLL)) { $prefix = @($env:AGENTIC_TOOL_DLL) }
        return [pscustomobject]@{ Exe = $env:AGENTIC_TOOL_EXE; Prefix = $prefix }
    }
    $cmd = Get-Command agentic-tool -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return [pscustomobject]@{ Exe = $cmd.Source; Prefix = @() } }
    return $null
}

function Get-RunSnapshot {
    # Returns @{ ok; error; sessions = @{ <name> = <session object> } }. Never throws.
    param([string]$Root, [string]$Session = '')
    $result = @{ ok = $false; error = $null; sessions = @{} }
    $tool = Get-AgenticToolCommand
    if (-not $tool) {
        $result.error = 'agentic-tool not found (run the dashboard through agentic-tool dashboard, or put agentic-tool on PATH)'
        return $result
    }
    $toolArgs = @($tool.Prefix) + @('runs', '--snapshot')
    if ($Session) { $toolArgs += @($Session) }
    $toolArgs += @('--target', $Root)
    try {
        $out = & $tool.Exe @toolArgs 2>$null
        $code = $LASTEXITCODE
        if ($code -ne 0) {
            $result.error = "agentic-tool runs --snapshot exited $code (an older agentic-tool without --snapshot?)"
            return $result
        }
        $doc = ($out -join "`n") | ConvertFrom-Json -ErrorAction Stop
        foreach ($s in @($doc.sessions)) {
            if ($s -and $s.session) { $result.sessions[[string]$s.session] = $s }
        }
        $result.ok = $true
    } catch {
        $result.error = "run snapshot unavailable: $($_.Exception.Message)"
    }
    return $result
}

function ConvertTo-RunViewHtml {
    param($Value)
    if ($null -eq $Value) { return '' }
    # ConvertFrom-Json turns ISO time stamps into DateTime: show them as UTC ISO again, not in the local culture.
    if ($Value -is [datetime]) { return $Value.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture) }
    return [System.Net.WebUtility]::HtmlEncode([string]$Value)
}

function Get-RunStatusLabel {
    param([string]$Status)
    switch ($Status) {
        'in_progress'     { return @{ text = 'in progress'; cls = 'ok' } }
        'waiting_on_gate' { return @{ text = 'waiting on gate'; cls = 'warn' } }
        'failed'          { return @{ text = 'failed'; cls = 'bad' } }
        'refused'         { return @{ text = 'failed (run refused at start)'; cls = 'bad' } }
        'completed'       { return @{ text = 'completed'; cls = 'ok' } }
        'closed'          { return @{ text = 'closed'; cls = 'meta' } }
        'released'        { return @{ text = 'closed (released by step close)'; cls = 'meta' } }
        'superseded'      { return @{ text = 'superseded (restarted)'; cls = 'meta' } }
        default           { return @{ text = '—'; cls = 'meta' } }
    }
}

function Get-RunCurrentText {
    param($Snap)
    if (-not $Snap) { return '' }
    $parts = @(@($Snap.current) | Where-Object { $_ } | ForEach-Object {
        $role = if ($_.role) { " ($($_.role))" } else { '' }
        "$($_.key)$role"
    })
    return ($parts -join ', ')
}

function Get-RunSummaryText {
    # One line for the hub: "<session>: <status> · <current card(s)>", or '—'.
    param($Snap)
    if (-not $Snap -or -not $Snap.status -or $Snap.status -eq 'none') { return '—' }
    $label = (Get-RunStatusLabel ([string]$Snap.status)).text
    $line = "$($Snap.session): $label"
    $cur = Get-RunCurrentText $Snap
    if ($cur) { $line += " · $cur" }
    return $line
}

function Format-RunDuration {
    param($Seconds)
    if ($null -eq $Seconds) { return '—' }
    $s = [int]$Seconds
    if ($s -lt 60) { return "${s}s" }
    if ($s -lt 3600) { return ('{0}m {1}s' -f [math]::Floor($s / 60), ($s % 60)) }
    return ('{0}h {1}m' -f [math]::Floor($s / 3600), [math]::Floor(($s % 3600) / 60))
}

function Get-RunNextHint {
    param([string]$SessionName)
    $s = ConvertTo-RunViewHtml $SessionName
    return "Read-only view. A gate is answered by the human in the host chat with the gate word (e.g. <code>approve</code> or <code>reject</code>); the run is advanced only by <code>agentic-tool step next $s</code>."
}

function New-RunViewHtml {
    # The run section of one session (a fragment). $Snap may be $null (old session or no snapshot): '—' everywhere.
    param($Snap, [string]$SessionName, [string]$SessionDir, [string]$SnapshotError = '')
    $e = { param($v) ConvertTo-RunViewHtml $v }
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.Append('<div class="run-view">')
    if (-not $Snap) {
        $why = if ($SnapshotError) { " ($(& $e $SnapshotError))" } else { '' }
        [void]$sb.Append("<p class=`"meta`">Run status: —$why</p>")
        [void]$sb.Append("<p class=`"meta`">$(Get-RunNextHint $SessionName)</p></div>")
        return $sb.ToString()
    }
    $label = Get-RunStatusLabel ([string]$Snap.status)
    $engine = if ($Snap.engine_run_id) { "engine run <code>$(& $e $Snap.engine_run_id)</code> ($(& $e $Snap.engine_status))" } else { 'engine run —' }
    $wfId = if ($Snap.workflow_id) { " · lane <code>$(& $e $Snap.workflow_id)</code>" } else { '' }
    [void]$sb.Append("<p>Run status: <strong class=`"run-status $($label.cls)`">$(& $e $label.text)</strong> · $engine$wfId")
    if ($Snap.lock -and $Snap.lock -ne 'none') { [void]$sb.Append(" · run lock $(& $e $Snap.lock)") }
    if ($Snap.legacy) { [void]$sb.Append(' · legacy run (no run lock; gates not attested)') }
    if ($Snap.ended) { [void]$sb.Append(" · ended: $(& $e $Snap.ended.how) at $(& $e $Snap.ended.at)") }
    [void]$sb.Append('</p>')
    if ($Snap.engine_error) { [void]$sb.Append("<p class=`"warn`">Engine error: $(& $e $Snap.engine_error)</p>") }
    $cur = @(@($Snap.current) | Where-Object { $_ })
    if ($cur.Count -gt 0) {
        $items = ($cur | ForEach-Object { "<code>$(& $e $_.key)</code> role $(& $e $_.role) ($(& $e $_.state))" }) -join ', '
        [void]$sb.Append("<p>Current: $items</p>")
    } else {
        [void]$sb.Append('<p>Current: —</p>')
    }

    $steps = @(@($Snap.steps) | Where-Object { $_ })
    if ($steps.Count -gt 0) {
        [void]$sb.Append('<table class="run-steps"><thead><tr><th>Step</th><th>Role</th><th>Agent</th><th>State</th><th>Attempt</th><th>Refusals</th><th>Duration</th></tr></thead><tbody>')
        foreach ($st in $steps) {
            $state = [string]$st.state
            if ($st.gate_outcome) { $state += " ($($st.gate_outcome))" }
            [void]$sb.Append("<tr><td><code>$(& $e $st.key)</code></td><td>$(& $e $st.role)</td><td>$(& $e $st.agent)</td><td>$(& $e $state)</td><td>$(& $e $st.attempt)</td><td>$(& $e $st.refusals)</td><td>$(& $e (Format-RunDuration $st.duration_s))</td></tr>")
        }
        [void]$sb.Append('</tbody></table>')
    } else {
        [void]$sb.Append('<p class="meta">Steps: —</p>')
    }

    $gates = @(@($Snap.gates) | Where-Object { $_ })
    if ($gates.Count -gt 0) {
        [void]$sb.Append('<table class="run-gates"><thead><tr><th>Gate</th><th>State</th><th>Verdict</th><th>Source</th><th>At</th></tr></thead><tbody>')
        foreach ($g in $gates) {
            $state = [string]$g.state
            if ($g.answer_recorded) { $state += " (human answered $($g.answer_recorded) in chat; not yet in the gate ledger)" }
            [void]$sb.Append("<tr><td><code>$(& $e $g.gate)</code></td><td>$(& $e $state)</td><td>$(& $e $g.verdict)</td><td>$(& $e $g.source)</td><td>$(& $e $g.at)</td></tr>")
        }
        [void]$sb.Append('</tbody></table>')
        [void]$sb.Append('<p class="meta">The typed gate word is not stored; the verdict is the option it maps to and the source says how it was recorded.</p>')
    } else {
        [void]$sb.Append('<p class="meta">Gates: —</p>')
    }

    $secrets = @(@($Snap.secret_events) | Where-Object { $_ })
    if ($secrets.Count -gt 0) {
        [void]$sb.Append('<table class="run-secrets"><thead><tr><th>At</th><th>Event</th><th>Rule</th><th>Where</th><th>Step / tool</th></tr></thead><tbody>')
        foreach ($s in $secrets) {
            $where = if ($s.file) { if ($null -ne $s.line) { "$($s.file):$($s.line)" } else { [string]$s.file } } else { '' }
            if ($s.commit) { $where += " (commit $($s.commit))" }
            if ($s.reason) { $where = if ($where) { "$where; $($s.reason)" } else { [string]$s.reason } }
            $who = if ($s.key) { [string]$s.key } elseif ($s.tool) { [string]$s.tool } else { '' }
            [void]$sb.Append("<tr><td>$(& $e $s.at)</td><td><code>$(& $e $s.type)</code></td><td>$(& $e $s.rule)</td><td>$(& $e $where)</td><td>$(& $e $who)</td></tr>")
        }
        [void]$sb.Append('</tbody></table>')
    } else {
        [void]$sb.Append('<p class="meta">Secret events: none</p>')
    }

    $problems = @(@($Snap.problems) | Where-Object { $_ })
    if ($problems.Count -gt 0) {
        [void]$sb.Append("<p class=`"warn`">Snapshot notes: $(& $e ($problems -join '; '))</p>")
    }

    if ($Snap.report -and $SessionDir) {
        $reportPath = Join-Path $SessionDir 'report.md'
        if (Test-Path -LiteralPath $reportPath) {
            $text = ''
            try { $text = Get-Content -LiteralPath $reportPath -Raw -ErrorAction Stop } catch { $text = '' }
            $max = 65536
            $cut = ''
            if ($text.Length -gt $max) { $text = $text.Substring(0, $max); $cut = ' (first 64 KB)' }
            $u = $reportPath -replace '\\', '/'
            if (-not $u.StartsWith('/')) { $u = '/' + $u }
            $uri = 'file://' + ($u -replace '%', '%25' -replace ' ', '%20' -replace '#', '%23' -replace '\?', '%3F')
            [void]$sb.Append("<details class=`"run-report`"><summary>report.md$cut — <a href=`"$(& $e $uri)`">open file</a></summary><pre>$(& $e $text)</pre></details>")
        }
    } else {
        [void]$sb.Append('<p class="meta">report.md: — (write it with <code>agentic-tool runs &lt;session&gt; --report</code>)</p>')
    }
    [void]$sb.Append("<p class=`"meta`">$(Get-RunNextHint $SessionName)</p>")
    [void]$sb.Append('</div>')
    return $sb.ToString()
}
