#Requires -Version 5.1
<#
.SYNOPSIS
    PostBuild hook for .agent\run.json (PRS-T1133): runs after deploy-lib.ps1's Publish-AppConfig swaps the
    Release build into place at <Release folder>\Prose (MAT-T550: one flat Release deploy, no Debug copy).

.DESCRIPTION
    Hub, Writer and Launcher are published into one shared folder (the flat-layout constraint in
    docs/DEPLOY_LAYOUT.md: Writer and Launcher find Hub.exe beside them). A /release therefore rebuilds and
    restarts all three together, but a Hub started from anywhere else (a Run Debug from the repo) must not be
    answering at the same time (MAT-T360/PRS-T1135: every Hub binds 127.0.0.1:5900). This hook:

      1. Refreshes the Vault settings manifest (ported from the repo's own run.ps1), so Vault.Desktop keeps
         showing Prose's tab after a shared-menu release, not only after the repo's own run.ps1/run.bat.
      2. Warns, loudly, when a Hub outside the deploy folder is already running: it is not stopped
         (Publish-AppConfig only stops processes under the deploy folder), but starting the deployed Hub on top
         of it would only fight over the port.

.PARAMETER Config
    The config just built; deploy-lib always passes Release.

.PARAMETER Out
    The deploy folder just swapped in, <Release folder>\Prose.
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

$running = Get-Process Hub -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -ne $hubExe }
foreach ($p in $running) {
    Write-Host "  WARNING: another Hub ($($p.Path)) is already running and binds 127.0.0.1:5900 too." -ForegroundColor Yellow
    Write-Host "  Starting the deployed Hub now would fight it for the port - stop one first (PRS-T1133/PRS-T1135)." -ForegroundColor Yellow
}
