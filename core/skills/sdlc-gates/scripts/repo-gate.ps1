# repo-gate.ps1 - the dev and test gate of a workspace that lists several repositories (workspace.repos[] in
# pipeline.manifest.json, spec 021). Dot-sourced by run-dev-gate.ps1 and run-test-gate.ps1; without a repo table
# they do not call it. No syntax newer than Windows PowerShell 5.1 here.

# The workspace to run in. An agent may start the script inside a listed repo: that folder has a .git and no manifest,
# and then the workspace this script is installed in counts, when it has a repo table.
function Resolve-GateRoot {
    param([string]$Found)
    if (Test-Path -LiteralPath (Join-Path $Found 'pipeline.manifest.json')) { return $Found }
    $dir = Split-Path $PSScriptRoot -Parent
    while ($dir) {
        $manifest = Join-Path $dir 'pipeline.manifest.json'
        if (Test-Path -LiteralPath $manifest) {
            if ((Get-RepoTable -ManifestPath $manifest).Has) { return $dir }
            return $Found
        }
        $dir = Split-Path $dir -Parent
    }
    return $Found
}

# A property of a JSON object, or $null. PipelineScripts.ps1 turns strict mode on, where a missing one is an error.
function Get-GateProperty {
    param($Object, [string]$Name)
    if ($null -eq $Object -or $null -eq $Object.PSObject.Properties[$Name]) { return $null }
    return , $Object.PSObject.Properties[$Name].Value
}

function Get-GateText {
    param($Object, [string]$Name)
    $Value = Get-GateProperty $Object $Name
    if ($Value -is [string] -and -not [string]::IsNullOrWhiteSpace($Value)) { return $Value.Trim() }
    return ''
}

# The commands of the workspace and the rows of workspace.repos[], and why a row cannot be used. `Has` is false without a table (no key, or an empty list).
function Get-RepoTable {
    param([string]$ManifestPath)
    $table = [pscustomobject]@{ Has = $false; Repos = @(); Problems = @(); Build = ''; Test = '' }
    $root = Split-Path $ManifestPath -Parent
    $json = Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $table.Build = Get-GateText (Get-GateProperty $json 'build') 'command'
    $table.Test = Get-GateText (Get-GateProperty $json 'test') 'command'
    $rows = Get-GateProperty (Get-GateProperty $json 'workspace') 'repos'
    if ($null -eq $rows) { return $table }
    if ($rows -isnot [array]) {
        $table.Has = $true
        $table.Problems = @('workspace.repos must be a list')
        return $table
    }
    if ($rows.Count -eq 0) { return $table }
    $table.Has = $true
    $index = -1
    foreach ($row in $rows) {
        $index++
        $id = Get-GateText $row 'id'
        $path = (Get-GateText $row 'path').Replace('\', '/')
        $name = $id
        if (-not $name) { $name = "workspace.repos[$index]" }
        $segments = @($path.Split('/') | Where-Object { $_ -ne '' -and $_ -ne '.' })
        $problem = ''
        $folder = ''
        if (-not $id -or -not $path) { $problem = 'id or path is missing' }
        elseif ($path.StartsWith('/') -or $path.StartsWith('~') -or $path -match '^[A-Za-z]:') { $problem = "path '$path' is not relative to the workspace" }
        elseif ($segments -contains '..' -or $segments.Count -eq 0) { $problem = "path '$path' is not a folder inside the workspace" }
        else {
            $folder = Join-Path $root ($segments -join [IO.Path]::DirectorySeparatorChar)
            if (-not (Test-Path -LiteralPath (Join-Path $folder '.git'))) { $problem = "path '$path' is not a git repository" }
        }
        $table.Repos += [pscustomobject]@{
            Id = $id; Name = $name; Path = ($segments -join '/'); Folder = $folder; Problem = $problem
            Build = (Get-GateText $row 'build'); Test = (Get-GateText $row 'test')
            Packs = @(Get-GateProperty $row 'packs' | ForEach-Object { $_ } | Where-Object { $_ -is [string] })
        }
    }
    return $table
}

# The packs whose row in the catalog's registry names a skill, in its skills or in a default command.
function Get-SkillPacks {
    param([string]$Root, [string]$Skill)
    $file = Join-Path $Root '.agents/packs/registry.json'
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return }
    $packs = Get-GateProperty (Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json) 'packs'
    if ($null -eq $packs) { return }
    foreach ($pack in $packs.PSObject.Properties) {
        $row = $pack.Value | ConvertTo-Json -Depth 20 -Compress
        if ($row.Contains("`"$Skill`"") -or $row.Contains("/skills/$Skill/")) { $pack.Name }
    }
}

# True when every part of the command is a script that works on the repo REINS_REPO_FOLDER names, as the test, build and
# format scripts of the packs do, and none has its folder already. Such a command covers any repo, but one whose packs do
# not hold the script; another command of the workspace may cover none. Routing.fs has the same rule for the brief.
function Test-FolderCommand {
    param([string]$Command, [string]$Root, [string[]]$Packs = @())
    $parts = @($Command -split '&&|\|\||[;|]' | Where-Object { $_.Trim() })
    if ($parts.Count -eq 0) { return $false }
    foreach ($part in $parts) {
        if ($part -match '\s-Folder\b' -or $part -notmatch '([^\s''"`]+\.ps1)(?=[\s''"]|$)') { return $false }
        $script = [IO.Path]::Combine($Root, $Matches[1])
        if (-not (Test-Path -LiteralPath $script -PathType Leaf)) { return $false }
        if (-not (Select-String -LiteralPath $script -Pattern 'REINS_REPO_FOLDER' -SimpleMatch -Quiet)) { return $false }
        if ($Packs.Count -gt 0 -and $script.Replace('\', '/') -match '/skills/([^/]+)/') {
            $owners = @(Get-SkillPacks -Root $Root -Skill $Matches[1])
            if ($owners.Count -gt 0 -and @($owners | Where-Object { $Packs -ccontains $_ }).Count -eq 0) { return $false }
        }
    }
    return $true
}

# Runs a command in a folder; returns its exit code. In a process of its own: an `exit`, a `cd` or an error in the
# command of one repo must not end the gate or reach the next repo. The variable REINS_REPO_FOLDER names the repo for a
# script that looks for a project; it is empty for a run that belongs to no repo.
function Invoke-GateCommand {
    param([string]$Command, [string]$Folder, [string]$RepoFolder)
    $text = "`$ErrorActionPreference = 'Stop'`n`$global:LASTEXITCODE = 0`n$Command`nif (`$LASTEXITCODE) { exit `$LASTEXITCODE }"
    # Encoded: Windows PowerShell drops the quotes of a plain -Command argument.
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($text))
    $shell = 'powershell'
    if ($PSVersionTable.PSEdition -eq 'Core') { $shell = 'pwsh' }
    # The same shell as this one; a dotnet tool install keeps its program elsewhere, so then the one on PATH.
    $exe = @((Join-Path $PSHOME $shell), (Join-Path $PSHOME "$shell.exe")) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (-not $exe) { $exe = $shell }
    Write-Host "+ $Command"
    $before = $env:REINS_REPO_FOLDER
    Push-Location -LiteralPath $Folder
    try {
        $env:REINS_REPO_FOLDER = $RepoFolder
        & $exe -NoProfile -OutputFormat Text -EncodedCommand $encoded | Out-Host
        return $LASTEXITCODE
    }
    finally {
        $env:REINS_REPO_FOLDER = $before
        Pop-Location
    }
}

# The secret scan of the dev gate in one git repository; true when it is clean.
function Test-GateSecrets {
    param([string]$Folder)
    Push-Location -LiteralPath $Folder
    try {
        # git and gitleaks write to stderr; Windows PowerShell makes that an error under Stop.
        $ErrorActionPreference = 'Continue'
        if (Get-Command gitleaks -ErrorAction SilentlyContinue) {
            & gitleaks detect --no-banner --redact 2>$null | Out-Host
            return ($LASTEXITCODE -eq 0)
        }
        $pattern = '(AKIA[0-9A-Z]{16}|-----BEGIN [A-Z ]*PRIVATE KEY-----|password\s*=\s*["''][^"'']{6,})'
        if (-not (Get-Command git -ErrorAction SilentlyContinue)) { return $false }
        $diff = & git diff --cached -U0 2>$null
        if ($LASTEXITCODE -ne 0) { return $false }
        return -not ($diff -match $pattern)
    }
    finally { Pop-Location }
}

# The gate of a workspace with a repo table; returns its exit code. With -Repo: that repo, by the rule of the card's brief
# (its own command in its folder, else the command of the workspace in the workspace folder). Without: every listed repo
# with a command of its own, then the command of the workspace once. A command of the workspace that takes the folder of
# a repo (Test-FolderCommand) runs for each repo without one instead, never for the workspace as a whole: it would stop
# there. Everything runs; one failure fails the gate.
function Invoke-RepoGate {
    param(
        [ValidateSet('build', 'test')][string]$Kind,
        [string]$Root,
        $Table,
        [bool]$OneRepo,
        [string]$Repo
    )
    $title = 'Dev gate'
    $WorkspaceCommand = $Table.Build
    if ($Kind -eq 'test') { $title = 'Test gate'; $WorkspaceCommand = $Table.Test }
    $repos = @($Table.Repos)
    if ($OneRepo) {
        $ids = @($repos | Where-Object { $_.Id } | ForEach-Object { $_.Id })
        $repos = @($repos | Where-Object { $_.Id -and $_.Id -ceq $Repo })
        if ($repos.Count -eq 0) {
            $list = 'none, workspace.repos in pipeline.manifest.json is empty'
            if ($ids.Count -gt 0) { $list = $ids -join ', ' }
            Write-Host "FAIL: no repo '$Repo' in the repo table; listed: $list"
            return 1
        }
    }
    $results = @()
    if (-not $OneRepo) { foreach ($p in $Table.Problems) { $results += "FAIL workspace: $p" } }
    $commands = 0
    $takesFolder = Test-FolderCommand -Command $WorkspaceCommand -Root $Root
    $borrowed = $false
    foreach ($r in $repos) {
        if ($r.Problem) { $results += "FAIL $($r.Name): $($r.Problem) (reins repos list)"; continue }
        $own = $r.Build
        if ($Kind -eq 'test') { $own = $r.Test }
        $command = $own
        $folder = $r.Folder
        $where = "$($r.Path)/"
        $whose = ''
        $covers = $takesFolder -and (Test-FolderCommand -Command $WorkspaceCommand -Root $Root -Packs $r.Packs)
        if (-not $own -and $WorkspaceCommand -and ($OneRepo -or $covers)) {
            $borrowed = $true
            $whose = ", with the workspace's command"
            if (-not $covers) { $whose = ", with the workspace's command, which may not cover this repo" }
            $command = $WorkspaceCommand
            $folder = $Root
            $where = 'the workspace folder, the repo sets none'
        }
        if ($command) {
            $commands++
            Write-Host "=== $($r.Id): $Kind (in $where) ==="
            $code = Invoke-GateCommand -Command $command -Folder $folder -RepoFolder $r.Folder
            if ($code -eq 0) { $results += "OK   $($r.Id): $Kind$whose" } else { $results += "FAIL $($r.Id): $Kind$whose (exit code $code)" }
        }
        elseif (-not $OneRepo) { $results += "NONE $($r.Id): no $Kind command of its own" }
    }
    if (-not $OneRepo -and $takesFolder) {
        if (-not $borrowed) { $results += "NONE workspace: $Kind.command works on one repo at a time, and no listed repo needs it" }
    }
    elseif (-not $OneRepo -and $WorkspaceCommand) {
        $commands++
        Write-Host "=== workspace: $Kind ==="
        $code = Invoke-GateCommand -Command $WorkspaceCommand -Folder $Root
        if ($code -eq 0) { $results += "OK   workspace: $Kind" } else { $results += "FAIL workspace: $Kind (exit code $code)" }
    }
    if ($commands -eq 0 -and @($results | Where-Object { $_.StartsWith('FAIL') }).Count -eq 0) {
        if ($Kind -eq 'test') { $results += 'FAIL no test command: neither a listed repo nor test.command in the manifest sets one' }
        else { Write-Warning 'WARN: no build command in the repo table or in build.command of the manifest - skipping build step' }
    }
    if ($Kind -eq 'build') {
        $scans = @($repos | Where-Object { -not $_.Problem } | ForEach-Object { [pscustomobject]@{ Name = $_.Id; Folder = $_.Folder } })
        if (-not $OneRepo -and (Test-Path -LiteralPath (Join-Path $Root '.git'))) { $scans += [pscustomobject]@{ Name = 'workspace'; Folder = $Root } }
        foreach ($s in $scans) {
            Write-Host "=== $($s.Name): secret scan ==="
            if (Test-GateSecrets -Folder $s.Folder) { $results += "OK   $($s.Name): secret scan" }
            else { $results += "FAIL $($s.Name): secret scan (potential secrets, or the repository could not be scanned)" }
        }
    }
    Write-Host "=== $title, by repo ==="
    foreach ($line in $results) { Write-Host $line }
    if (@($results | Where-Object { $_.StartsWith('FAIL') }).Count -gt 0) {
        Write-Host "FAIL: $title"
        return 1
    }
    Write-Host "PASS: $title OK"
    return 0
}
