<#
.SYNOPSIS
    Syncs MindAttic.Docs (every repo's README + docs) into the MindAttic Docs wiki, https://mindattic.com/wiki/docs/
    (MAT-T353). The Scheduler job MindAttic.Docs.Wiki.Sync runs it every 15 minutes.

.DESCRIPTION
    1. Picks what to publish without touching MindAttic.Docs's working tree: origin/main after a fetch (what was
       pushed), else the checkout's HEAD, else (a repo with no commits yet) the working tree as it is.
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
    [int]$DailyHours = 24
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

    # ---- build, scan, push --------------------------------------------------------------------------------------
    $py = @('-I', '-u', (Join-Path $PSScriptRoot 'md2wiki.py'), '--source', $tree, '--out', $out)
    if (-not $NoPush) { $py += @('--push', '--llms') }
    $ErrorActionPreference = 'Continue'
    & python @py 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code -ne 0) { throw "md2wiki exited $code" }

    if (-not $NoPush) {
        $w = [pscustomobject]@{ commit = $commit; ref = $ref; lastSync = (Get-Date).ToUniversalTime().ToString('o') }
        $w | ConvertTo-Json | Set-Content $watchFile -Encoding utf8
    }
    Write-Step "done. Secret-scan log: $(Join-Path $out 'secret-scan.txt')"
} finally {
    Stop-Transcript | Out-Null
    $lock.Close()
}
