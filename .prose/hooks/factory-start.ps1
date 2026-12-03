# SessionStart: open a factory session and inject the factory's live next action (RFC 0015 section 6).
# The plan is not a document: it is computed by the Hub from the book's state. If the Hub is
# unreachable, say so plainly and tell the session not to work from memory. Never blocks start.
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$hub = 'http://127.0.0.1:5900'
# Deploy root. Override with $env:PROSE_DEPLOY_ROOT if Prose is ever published somewhere else;
# <Release folder>\Prose is the default (MAT-T550), same pattern as PROSE_MUTABLE_DATA_ROOT
# in FileSystemPathProvider.cs (and src\tools\launch-app.ps1 / src\tools\install-shortcuts.ps1).
$deployRoot = if ($env:PROSE_DEPLOY_ROOT) { $env:PROSE_DEPLOY_ROOT } else {
    . (Join-Path $PSScriptRoot '..\..\..\mindattic-agent-standard\shared\paths.ps1'); Join-Path (Get-MindAtticRelease) 'Prose'
}
$sessionId = ''
try { $raw = [Console]::In.ReadToEnd(); if ($raw) { $sessionId = ($raw | ConvertFrom-Json).session_id } } catch { }

$head = ''
try { $head = (& git -C 'D:\Projects\MindAttic\Prose' rev-parse HEAD 2>$null) } catch { }

# This runs in parallel with the SessionStart hook that actually launches the Hub
# (.prose/hooks/start-prose-hub.ps1), not after it - a 6s wait lost that race on a cold
# start or a real redeploy, printing FACTORY UNREACHABLE even though the other hook was
# about to succeed. 90s (well under this hook's 300s SessionStart timeout) gives that
# hook room to deploy-if-stale, start the exe, and come up healthy before this gives up.
$ready = $false
for ($i = 0; $i -lt 90 -and -not $ready; $i++) {
    try { $h = Invoke-RestMethod -Uri "$hub/api/health" -TimeoutSec 2; $ready = ($h.status -eq 'ok') } catch { Start-Sleep -Milliseconds 1000 }
}
if (-not $ready) {
    Write-Output "FACTORY UNREACHABLE - the Prose Hub is not answering at $hub."
    Write-Output "Start it: powershell -NoProfile -File D:\Projects\MindAttic\Prose\run.ps1 -Apps Hub -Start Hub"
    Write-Output "  (or run $deployRoot\run.bat Hub)"
    Write-Output "Do no story work from memory until the factory answers."
    exit 0
}

$body = @{ claudeSessionId = $sessionId; gitHead = "$head".Trim() } | ConvertTo-Json -Compress
# Right after a cold Hub boot, /api/health can answer long before this endpoint does -
# its first call pays for EF Core query compilation and UniverseGraphService warmup that
# /api/health never touches. One retry at a longer timeout covers that warmup cost
# instead of surfacing a spurious FACTORY ERROR for a Hub that is actually fine.
$lastError = $null
$block = $null
foreach ($timeoutSec in 20, 60) {
    try {
        $block = Invoke-RestMethod -Method Post -Uri "$hub/api/factory/session/start" -Body $body -ContentType 'application/json' -TimeoutSec $timeoutSec
        $lastError = $null
        break
    } catch { $lastError = $_ }
}
if ($lastError) {
    Write-Output "FACTORY ERROR - $($lastError.Exception.Message). Run: prose --factory next"
} else {
    Write-Output $block
}
exit 0
