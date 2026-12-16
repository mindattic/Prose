<#
.SYNOPSIS
    Syncs MindAttic.Docs (every repo's README + docs) into the MindAttic Docs wiki, https://mindattic.com/wiki/docs/
    (MAT-T353). The Scheduler job MindAttic.Docs.Wiki.Sync runs it every 5 minutes.

.DESCRIPTION
    1. Picks what to publish without touching MindAttic.Docs's working tree: origin/main after a fetch (what was
       pushed), else the checkout's HEAD, else (a repo with no commits yet) the working tree as it is.
    1b. Change check (MAT-T352): compares every public repo's README.md + docs/ object ids (one GitHub GraphQL
       query, MindAttic.Docs tools/docs-signatures.ps1) with origin/main's tools/sources.json and, when one moved,
       starts an incremental MindAttic.Docs rebuild (`gh workflow run docs.yml`). A later tick publishes the commit
       it pushes, so a docs edit anywhere is on the wiki in about 10 minutes. -NoRebuildCheck skips this.
    2. Does nothing when that commit is the one last synced, unless the last full run is a day old or -Force.
    3. Exports that tree into the state folder and runs md2wiki.py: secret scan, markdown -> wikitext, push only the
       changed pages, upload images, delete pages gone upstream, put llms.txt live, all checked.

    State: %LOCALAPPDATA%\MindAttic\Prose\wiki\docs\ (out\pushed.json, out\manifest.json, out\secret-scan.txt,
    sync.log, watch.json). Logins: the Vault, %APPDATA%\MindAttic\Wiki\docs.json and %APPDATA%\MindAttic\Ftp\ftp.json.

.EXAMPLE
    powershell -File tools\wiki\sync-docs-wiki.ps1             # what the Scheduler runs
    powershell -File tools\wiki\sync-docs-wiki.ps1 -Force      # sync even if nothing changed
    powershell -File tools\wiki\sync-docs-wiki.ps1 -NoPush     # build pages and llms.txt into the state folder only
#>
param(
    [string]$Source = (Join-Path (Split-Path (Split-Path (Split-Path $PSScriptRoot))) 'MindAttic.Docs'),
    [switch]$Force,
    [switch]$NoPush,
    [switch]$WorkTree,
    [int]$DailyHours = 24,
    [switch]$NoRebuildCheck,
    [int]$RebuildRetryMinutes = 60
)
$ErrorActionPreference = 'Stop'
$state = Join-Path $env:LOCALAPPDATA 'MindAttic\Prose\wiki\docs'
$out = Join-Path $state 'out'
$watchFile = Join-Path $state 'watch.json'
New-Item -ItemType Directory -Force -Path $out | Out-Null
if (-not (Test-Path (Join-Path $Source '.git'))) { throw "not a git checkout: $Source" }

try {
    $lock = [IO.File]::Open((Join-Path $state 'sync.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
} catch [IO.IOException] {
    Write-Host 'another docs wiki sync is already running; not starting a second one.'
    exit 3
}
Start-Transcript -Path (Join-Path $state 'sync.log') -Force | Out-Null
function Write-Step([string]$Text) { Write-Host "[$((Get-Date).ToString('HH:mm:ss'))] $Text" }
function Invoke-Git { & git -C $Source @args 2>$null }

try {
    # ---- what to publish ----------------------------------------------------------------------------------------
    $ref = $null
    if (-not $WorkTree) {
        if (Invoke-Git remote) {
            $ErrorActionPreference = 'Continue'; Invoke-Git fetch --quiet origin | Out-Null; $ErrorActionPreference = 'Stop'
            if (Invoke-Git rev-parse --verify --quiet origin/main) { $ref = 'origin/main' }
        }
        if (-not $ref -and (Invoke-Git rev-parse --verify --quiet HEAD)) { $ref = 'HEAD' }
    }
    $commit = if ($ref) { (Invoke-Git rev-parse $ref).Trim() } else { 'worktree' }

    $w = if (Test-Path $watchFile) { Get-Content $watchFile -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }

    # ---- did any repo's docs change since MindAttic.Docs last built? (MAT-T352) --------------------------------
    # One GraphQL query (MindAttic.Docs tools/docs-signatures.ps1) gives every wip repo's README.md + docs/ object
    # ids; tools/sources.json on origin/main records the ones the hub was built from. When a public repo's differs,
    # start an incremental rebuild there; the commit it pushes is published by a later tick of this same job.
    # Skipped while a rebuild is queued or running, and the same set of changes is not re-requested within
    # $RebuildRetryMinutes, so a failing rebuild cannot turn into a dispatch every tick.
    if ($ref -eq 'origin/main' -and -not $NoRebuildCheck) {
        # 'Continue' for the whole check: Windows PowerShell turns a native command's stderr chatter into a
        # terminating error under 'Stop'; failures are caught through exit codes and the catch below.
        $ErrorActionPreference = 'Continue'
        try {
            $recordedJson = Invoke-Git show 'origin/main:tools/sources.json'
            $sigScript = Join-Path $Source 'tools\docs-signatures.ps1'
            if ($recordedJson -and (Test-Path $sigScript)) {
                $recorded = ($recordedJson | Out-String) | ConvertFrom-Json
                $live = @(& $sigScript | Where-Object { $_.visibility -eq 'PUBLIC' -and $_.name -ne 'MindAttic.Docs' })
                $changed = @($live | Where-Object {
                    $p = $recorded.PSObject.Properties[$_.name]
                    -not $p -or $p.Value -ne $_.signature
                } | ForEach-Object { $_.name })
                if ($changed.Count) {
                    $key = (($changed | ForEach-Object { "$_=" + ($live | Where-Object name -eq $_).signature }) -join ';')
                    $active = & gh run list -R mindattic/MindAttic.Docs --workflow docs.yml --limit 5 --json status --jq '[.[] | select(.status != "completed")] | length'
                    $recent = $w.PSObject.Properties['rebuildKey'] -and $w.rebuildKey -eq $key -and
                        ((Get-Date).ToUniversalTime() - [datetime]::Parse($w.rebuildAt).ToUniversalTime()).TotalMinutes -lt $RebuildRetryMinutes
                    if ([int]$active -gt 0) {
                        Write-Step "docs changed in $($changed -join ', '); a MindAttic.Docs rebuild is already queued or running"
                    } elseif ($recent) {
                        Write-Step "docs changed in $($changed -join ', '); rebuild already requested at $($w.rebuildAt), not asking again yet"
                    } else {
                        & gh workflow run docs.yml -R mindattic/MindAttic.Docs --ref main -f full=false
                        if ($LASTEXITCODE) { throw "gh workflow run exited $LASTEXITCODE" }
                        Write-Step "docs changed in $($changed -join ', '); started an incremental MindAttic.Docs rebuild"
                        $w | Add-Member -Force -NotePropertyName rebuildKey -NotePropertyValue $key
                        $w | Add-Member -Force -NotePropertyName rebuildAt -NotePropertyValue (Get-Date).ToUniversalTime().ToString('o')
                        $w | ConvertTo-Json | Set-Content $watchFile -Encoding utf8
                    }
                }
            }
        } catch {
            Write-Step "docs change check failed (the wiki sync carries on): $_"
        } finally { $ErrorActionPreference = 'Stop' }
    }
    $last = if ($w.PSObject.Properties['lastSync']) { [datetime]::Parse($w.lastSync).ToUniversalTime() } else { $null }
    $daily = -not $last -or ((Get-Date).ToUniversalTime() - $last).TotalHours -ge $DailyHours
    if (-not $Force -and -not $daily -and $commit -ne 'worktree' -and $w.PSObject.Properties['commit'] -and $w.commit -eq $commit) {
        Write-Step "nothing new ($ref = $($commit.Substring(0, 8)), synced $($last.ToString('u')))"
        exit 0
    }

    # ---- the tree -----------------------------------------------------------------------------------------------
    if ($ref) {
        $tree = Join-Path $state 'source'
        if (Test-Path $tree) { Remove-Item $tree -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tree | Out-Null
        $tar = Join-Path $state 'source.tar'
        Invoke-Git archive --format=tar -o $tar $ref
        & tar -xf $tar -C $tree
        if ($LASTEXITCODE -ne 0) { throw "could not unpack $ref" }
        Remove-Item $tar
        Write-Step "publishing MindAttic.Docs $ref ($($commit.Substring(0, 8)))"
    } else {
        $tree = $Source
        Write-Step 'publishing MindAttic.Docs working tree (the repo has no commits yet)'
    }

    # ---- stamp the landing page (PRS-T1300) ----------------------------------------------------------------------
    # Only on a real push: -NoPush builds into the state folder but never syncs, so there is nothing to time.
    # index.md is regenerated from scratch by MindAttic.Docs's own tools/build-hub.ps1 every run, so the stamp goes
    # on this exported tree copy, not the source repo.
    if (-not $NoPush) {
        $indexPath = Join-Path $tree 'index.md'
        if (Test-Path $indexPath) {
            $content = Get-Content $indexPath -Raw
            $content = $content -replace '(?m)^_Last reviewed:.*_\r?\n(\r?\n)?', ''
            $stamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
            $content = $content -replace '(?m)^(Rebuilt automatically)', "_Last reviewed: $stamp`_`n`n`$1"
            Set-Content $indexPath -Value $content -Encoding utf8 -NoNewline
        }
    }

    # ---- build, scan, push --------------------------------------------------------------------------------------
    $py = @('-E', '-P', '-u', (Join-Path $PSScriptRoot 'md2wiki.py'), '--source', $tree, '--out', $out)
    if (-not $NoPush) { $py += @('--push', '--llms') }
    $ErrorActionPreference = 'Continue'
    & python @py 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code -ne 0) { throw "md2wiki exited $code" }

    if (-not $NoPush) {
        $prev = $w
        $w = [pscustomobject]@{ commit = $commit; ref = $ref; lastSync = (Get-Date).ToUniversalTime().ToString('o') }
        foreach ($k in 'rebuildKey', 'rebuildAt') {
            if ($prev.PSObject.Properties[$k]) { $w | Add-Member -NotePropertyName $k -NotePropertyValue $prev.$k }
        }
        $w | ConvertTo-Json | Set-Content $watchFile -Encoding utf8
    }
    Write-Step "done. Secret-scan log: $(Join-Path $out 'secret-scan.txt')"
} finally {
    Stop-Transcript | Out-Null
    $lock.Close()
}
