<#
  SessionStart hook - keeps Prose.Mcp pre-built so its `--no-build` MCP registration
  (see src/Prose.Mcp/README.md) always launches against fresh code instead of failing
  the stdio handshake on `dotnet run`'s own restore/build preamble polluting stdout.
  Incremental build - a few seconds when nothing changed. Never blocks session start:
  a build failure is reported (see below) but does not stop the session.

  2026-08-24 - this hook was silently failing on EVERY session and had been since 2026-08-23.
  A long-lived Prose.Mcp.exe (the MCP server Claude Code launched in an earlier session and
  keeps alive across /clear and across new sessions) holds bin\Release\net10.0\*.dll open, so
  the incremental build compiles into obj\ and then dies on MSB3021/MSB3027 "the file is being
  used by another process" trying to copy into bin\. Three separate things hid that:

    * `*> $null` redirected ALL streams - stdout AND stderr - to null, so the "logged to
      stderr" this comment used to promise never happened;
    * `dotnet build` returning a non-zero EXIT CODE is not a PowerShell terminating error, so
      the try/catch never fired either; and
    * the stale server keeps answering normally, so nothing downstream looks broken.

  The consequence is worse than a failed build: the MCP server goes on advertising the schema
  it was built with, so every tool PARAMETER added since that build is missing from the schema,
  gets stripped from the call by the client, and the tool still returns ok:true having ignored
  it. That is how `create_character(aliases:)` - shipped 2026-08-24 - silently did nothing.

  So: capture the output, check $LASTEXITCODE, and when the build fails, say so in
  additionalContext (which the model reads) as well as stderr (which the user sees), naming the
  stale-schema consequence and the fix, rather than failing quietly.

  2026-12-07 (PRS-T1540) - the lock is designed out instead of reported. Every open session runs its
  own Prose.Mcp, so building into one bin folder fails whenever any session is open. Each build now
  goes into a fresh folder, %LOCALAPPDATA%\Prose\mcp-run\<stamp>\, and the directory junction
  mcp-run\current points at the newest good one. The MCP registration launches
  mcp-run\current\Prose.Mcp.exe, so a new session starts the newest build while older sessions keep
  running theirs from their own folder. Folders no running server holds are pruned.
  Register (once): claude mcp add prose -s local -- "%LOCALAPPDATA%\Prose\mcp-run\current\Prose.Mcp.exe"
#>
$ErrorActionPreference = 'Continue'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$proj     = Join-Path $repoRoot 'src\Prose.Mcp\Prose.Mcp.csproj'
$runRoot  = Join-Path $env:LOCALAPPDATA 'Prose\mcp-run'
$current  = Join-Path $runRoot 'current'
$notice   = ''

function Get-NewestSourceUtc {
    $newest = [DateTime]::MinValue
    foreach ($dir in 'Prose.Mcp', 'Prose.Core') {
        Get-ChildItem (Join-Path $repoRoot "src\$dir") -Recurse -File -Include *.cs, *.csproj, *.json -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\(bin|obj)\' } |
            ForEach-Object { if ($_.LastWriteTimeUtc -gt $newest) { $newest = $_.LastWriteTimeUtc } }
    }
    $newest
}

if (Test-Path $proj) {
    New-Item -ItemType Directory -Force $runRoot | Out-Null
    $currentExe = Join-Path $current 'Prose.Mcp.exe'
    $stale = -not (Test-Path $currentExe) -or ((Get-NewestSourceUtc) -gt (Get-Item $currentExe).LastWriteTimeUtc)

    if ($stale) {
        $out = Join-Path $runRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
        $buildLog = & dotnet build $proj --configuration Release -o $out 2>&1
        if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $out 'Prose.Mcp.exe'))) {
            # Repoint the junction. Removing a junction never touches the folder it points at.
            if (Test-Path $current) { cmd /c rmdir "$current" | Out-Null }
            cmd /c mklink /J "$current" "$out" | Out-Null
        } else {
            $tail = ($buildLog | Select-Object -Last 5) -join "`n"
            $notice = "[build-prose-mcp] BUILD FAILED (exit $LASTEXITCODE); the prose MCP server keeps the previous build " +
                      "and may lack tool parameters added since. Verify MCP writes by reading them back.`n$tail"
            Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
            Write-Error $notice
        }
    }

    # Prune: every build folder but the current one, unless a running server is using it.
    $target = (Get-Item $current -ErrorAction SilentlyContinue).Target | Select-Object -First 1
    $inUse  = @(Get-Process -Name 'Prose.Mcp' -ErrorAction SilentlyContinue | ForEach-Object { try { Split-Path $_.Path } catch {} })
    Get-ChildItem $runRoot -Directory | Where-Object {
        $_.Name -ne 'current' -and $_.FullName -ne $target -and $inUse -notcontains $_.FullName
    } | ForEach-Object { Remove-Item -Recurse -Force $_.FullName -ErrorAction SilentlyContinue }
}

# additionalContext puts the warning in front of the model too - stderr alone only reaches the
# user, and the model is the one about to trust an ok:true from a tool it cannot see is stale.
if ($notice) {
    @{ hookSpecificOutput = @{ hookEventName = 'SessionStart'; additionalContext = $notice } } |
        ConvertTo-Json -Depth 5 -Compress
} else {
    Write-Output '{}'
}
exit 0
