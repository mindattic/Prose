#Requires -Version 5.1
<#
.SYNOPSIS
    PostBuild hook for .agent\run.json (PRS-T1133): runs after deploy-lib.ps1's Publish-AppConfig swaps one
    config's folder into place at R:\MindAttic\Apps\Prose\<Config>.

.DESCRIPTION
    Hub, Writer and Launcher are published into one shared folder per config (the flat-layout constraint in
    docs/DEPLOY_LAYOUT.md: Writer and Launcher find Hub.exe beside them). A Redeploy therefore rebuilds and
    restarts all three together - there is no per-app redeploy in the shared run menu - but the two configs'
    Hubs still must not both be answering at once (MAT-T360/PRS-T1135: both bind 127.0.0.1:5900). This hook:

      1. Refreshes the Vault settings manifest (ported from the repo's own run.ps1), so Vault.Desktop keeps
         showing Prose's tab after a shared-menu Redeploy, not only after the repo's own run.ps1/run.bat.
      2. Warns, loudly, when the OTHER config's Hub is already running: it is not stopped (Publish-AppConfig
         only stops processes under the config just built), but starting this config's Hub on top of it would
         only fight over the port.

    Enforcing single-instance (a port per config, or a real lock) is left to the follow-up in
    docs/DEPLOY_LAYOUT.md ("Debug/Release Hub coexistence"); this hook only surfaces the conflict.

.PARAMETER Config
    The config just built and swapped in: Debug or Release.

.PARAMETER Out
    The deploy target just swapped in, e.g. R:\MindAttic\Apps\Prose\Debug.
#>
param(
    [Parameter(Mandatory)][ValidateSet('Debug', 'Release')][string]$Config,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'

$hubExe = Join-Path $Out 'Hub.exe'
if (Test-Path -LiteralPath $hubExe) {
    & $hubExe --write-settings-manifest | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  (Hub --write-settings-manifest exited $LASTEXITCODE; Prose writes it on its next start)" -ForegroundColor DarkYellow
    }
}

$otherConfig = if ($Config -eq 'Debug') { 'Release' } else { 'Debug' }
$otherHub = Join-Path (Join-Path (Split-Path -Parent $Out) $otherConfig) 'Hub.exe'
$running = Get-Process Hub -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -eq $otherHub }
if ($running) {
    Write-Host "  WARNING: the $otherConfig Hub ($otherHub) is already running and binds 127.0.0.1:5900 too." -ForegroundColor Yellow
    Write-Host "  Starting the $Config Hub now would fight it for the port - stop one first (PRS-T1133/PRS-T1135)." -ForegroundColor Yellow
}
