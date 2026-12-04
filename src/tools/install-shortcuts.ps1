#Requires -Version 5.1
<#
.SYNOPSIS
    Creates or updates the desktop shortcuts for the MindAttic apps.

.DESCRIPTION
    One icon per app, each pointing at the generated `run.bat` in that app's deploy folder
    (<Release folder>\Prose\run.bat with the app as its argument; the repo's run.bat for
    the other repos). run.bat opens a menu first: 1) Release republishes from source what changed
    (the repo's run.ps1, what /release does) and launches nothing; 2) Run launches the deployed
    build as it is; 3) Quit; 12 = Release, then Run. When the repo is missing or the publish fails,
    Release then Run still launches the existing build.

    run.bat is written by each repo's run.ps1. This script regenerates the Prose one first
    with `run.ps1 -LauncherOnly` (writes the launcher only - nothing is built or stopped), so
    the shortcuts always open the current launcher. On a fresh machine run the other repos'
    run.ps1 once before this script; entries whose run.bat does not exist yet are skipped.

    Idempotent - safe to re-run. It rewrites the target/icon of a shortcut it already owns and
    reports what it changed. Entries whose .bat or icon is missing are skipped with a reason
    rather than silently producing a broken icon.

.PARAMETER Desktop
    Where to write. Defaults to the real Desktop, which is redirected on this machine, so resolve
    it rather than assuming $env:USERPROFILE\Desktop.

.PARAMETER WhatIf
    Show what would change without touching anything.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File src\tools\install-shortcuts.ps1
    powershell -ExecutionPolicy Bypass -File src\tools\install-shortcuts.ps1 -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$Desktop = [Environment]::GetFolderPath('Desktop')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$mindAttic = 'D:\Projects\MindAttic'
# Deploy root. Override with $env:PROSE_DEPLOY_ROOT if Prose is ever published somewhere else;
# <Release folder>\Prose is the default (MAT-T550), same pattern as PROSE_MUTABLE_DATA_ROOT
# in FileSystemPathProvider.cs (and src\tools\launch-app.ps1).
$proseRoot = if ($env:PROSE_DEPLOY_ROOT) { $env:PROSE_DEPLOY_ROOT } else {
    . (Join-Path $mindAttic 'mindattic-agent-standard\shared\paths.ps1'); Join-Path (Get-MindAtticRelease) 'Prose'
}
$prose     = Join-Path $proseRoot 'run.bat'
$proseDeploy = Join-Path $mindAttic 'Prose\run.ps1'

# Name is the .lnk's filename AND its label, so changing one renames the icon on the desktop.
# Args is passed to run.bat: the Prose run.bat takes the app; no argument offers to deploy
# all of them, then opens the Launcher.
$shortcuts = @(
    @{ Name = 'Prose Writer'; Bat = $prose;                          Args = 'Writer'; Icon = "$mindAttic\Prose\assets\writer.ico"
       Desc = 'Release, or Run, the Prose book editor' }
    @{ Name = 'Prose Hub';    Bat = $prose;                          Args = 'Hub';    Icon = "$mindAttic\Prose\assets\hub.ico"
       Desc = 'Release, or Run, the Prose Hub (serves /writer and /repo)' }
    @{ Name = 'Deploy Prose'; Bat = $prose;                          Args = '';       Icon = "$mindAttic\Prose\assets\M.ico"
       Desc = 'Release every Prose app, or Run the launcher' }
    @{ Name = 'KdpPublish';   Bat = "$mindAttic\KdpPublish\run.bat"; Args = '';    Icon = "$mindAttic\Prose\assets\kdp.ico"
       Desc = 'Redeploy, Run Debug or Run Release KdpPublish' }
    @{ Name = 'IdiotProof';   Bat = "$mindAttic\IdiotProof\run.bat"; Args = '';       Icon = "$mindAttic\IdiotProof\idiotproof.ico"
       Desc = 'Deploy & Run, or Run, IdiotProof (Monitor + Blazor)' }
    # The game builds and plays from its repo (no Release folder deploy); the icon is the packaged
    # build's exe, falling back to run.bat's own icon until tools\package.ps1 has made one.
    @{ Name = 'Playground';   Bat = "$mindAttic\Unreal.Playground\run.bat"; Args = ''; Icon = "$mindAttic\Unreal.Playground\Builds\Cpp\Windows\Unreal.Playground.Cpp.exe"
       Desc = 'Build & Run, or Run, Unreal.Playground (filmed by MindAttic.Media.Capture)' }
)

if (-not (Test-Path $Desktop)) {
    Write-Host "  Desktop not found at $Desktop" -ForegroundColor Red
    exit 1
}

# Regenerate the Prose launcher so the shortcuts open the current one. -LauncherOnly writes the
# .bat and exits: no build, no process stopped.
if ((Test-Path $proseDeploy) -and $PSCmdlet.ShouldProcess($prose, 'Regenerate launcher')) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $proseDeploy -LauncherOnly | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  Could not regenerate $prose (exit $LASTEXITCODE) - keeping the existing one." -ForegroundColor DarkYellow
    }
}

Write-Host ''
Write-Host "  Desktop shortcuts -> $Desktop" -ForegroundColor Cyan
Write-Host ''

$shell   = New-Object -ComObject WScript.Shell
$changed = 0
$skipped = 0

foreach ($s in $shortcuts) {
    if (-not (Test-Path $s.Bat)) {
        Write-Host ("    {0,-14} skipped - no {1}" -f $s.Name, $s.Bat) -ForegroundColor DarkYellow
        $skipped++
        continue
    }

    $lnk     = Join-Path $Desktop "$($s.Name).lnk"
    $existed = Test-Path $lnk

    # An icon is cosmetic: a missing .ico is not a reason to skip the shortcut itself.
    $icon = if (Test-Path $s.Icon) { "$($s.Icon),0" } else { "$($s.Bat),0" }
    if (-not (Test-Path $s.Icon)) {
        Write-Host ("    {0,-14} note - icon not found at {1}" -f '', $s.Icon) -ForegroundColor DarkYellow
    }

    if (-not $PSCmdlet.ShouldProcess($lnk, $(if ($existed) { 'Update shortcut' } else { 'Create shortcut' }))) { continue }

    $sc = $shell.CreateShortcut($lnk)
    $sc.TargetPath       = $s.Bat
    $sc.Arguments        = $s.Args
    $sc.WorkingDirectory = Split-Path $s.Bat
    $sc.IconLocation     = $icon
    # Normal window (1), never minimized (7): run.bat opens a 1) Release / 2) Run / 3) Quit menu, and a
    # minimized console would hide it while it waits for a key.
    $sc.WindowStyle      = 1
    $sc.Description      = $s.Desc
    $sc.Save()

    $verb = if ($existed) { 'updated' } else { 'created' }
    Write-Host ("    {0,-14} {1,-8} -> {2} {3}" -f $s.Name, $verb, $s.Bat, $s.Args) -ForegroundColor Gray
    $changed++
}

Write-Host ''
Write-Host "  $changed shortcut(s) written$(if ($skipped) { ", $skipped skipped" })." -ForegroundColor Green
Write-Host ''
