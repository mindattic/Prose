# Shared DB helpers for GSPL scripts. Dot-source it:
#
#     . "$PSScriptRoot\gspl_db.ps1"
#     $conn = Open-SS            # an OPEN connection to the Prose database
#     New-SSRow $conn 'PlaceAliases' @{ PlaceId = $id; Position = 0; Value = 'Banias' }
#
# WHY THIS EXISTS
#
# Two failure modes bit us on 2026-07-29 and both reported success:
#
# 1. IDENTITY columns. 152 tables in this DB have a bigint/int IDENTITY `Id`
#    (PlaceAliases, DeprecatedEntityNames, EntityProperties, every *Aliases and
#    *StoryHooks table, WoundLedger, Edges, Findings, Tags...). Supplying a value for
#    one raises "Operand type clash: uniqueidentifier is incompatible with bigint".
#    New-SSRow reads sys.columns and DROPS identity columns from the INSERT, so the
#    mistake cannot be made. Contrast: Beats/Nodes/BeatNodes use uniqueidentifier Ids
#    that you DO supply - hence the confusion.
#
# 2. Non-terminating .NET exceptions. A SqlException from ExecuteNonQuery() surfaces as
#    a MethodInvocationException, which by default does NOT stop the script. So the
#    write is skipped, the following statements run, and the script prints "APPLIED".
#    Assert-SSApplied throws on a terminating error AND on an unexpected row count.
#
# Set $ErrorActionPreference = 'Stop' in the calling script too - this file sets it for
# its own scope only.

# NOTE: deliberately no Set-StrictMode here. Dot-sourcing runs in the CALLER's scope, and
# strict mode leaks out of this file into everything downstream - it broke an unrelated
# $LASTEXITCODE probe the first time. $ErrorActionPreference = 'Stop' leaks too, but that
# leak is the point.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Data

$script:SSIdentityCache = @{}

# WHERE THE DATABASE IS
#
# The Vault Databases entry 'Prose' (%APPDATA%\MindAttic\Databases\providers.json) names the server,
# database and login; it is what Vault's ConnectionStrings:Prose carries to the app. Open-SS is the ONE
# way a script opens a connection, and it returns an OPEN connection. Never build a connection string
# in a script.
#
# The env var ConnectionStrings__Prose wins when it is set and the caller named no server or
# database, as it does in the app. -Server means that server with Windows sign-in; -Database alone
# means that database through the entry.

# The entry's connection string, built the way MindAttic.Vault's DatabaseRegistry.Resolve builds it
# (the script can't load that .NET assembly in Windows PowerShell), with the entry's passwordFile
# unsealed by DPAPI for the current user.
function Resolve-SSVaultProse {
    $bucket = Join-Path $env:APPDATA 'MindAttic\Databases'
    $providers = Join-Path $bucket 'providers.json'
    $e = $null
    if (Test-Path -LiteralPath $providers) { $e = (Get-Content -LiteralPath $providers -Raw | ConvertFrom-Json).Prose }
    if ($null -eq $e -or -not $e.host -or -not $e.database) {
        throw "Missing Vault ConnectionStrings:Prose: add the Prose entry (host, database) to $providers, or set ConnectionStrings__Prose."
    }
    $password = $e.password
    if (-not $password -and $e.passwordFile -and $e.user) {
        $path = [Environment]::ExpandEnvironmentVariables($e.passwordFile)
        if (-not [IO.Path]::IsPathRooted($path)) { $path = Join-Path $bucket $path }
        $sealed = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        if ($sealed.Login -ne $e.user) { throw "Vault Databases entry 'Prose': its passwordFile is for another login." }
        Add-Type -AssemblyName System.Security
        $hex = [string]$sealed.Protected
        $bytes = New-Object byte[] ($hex.Length / 2)
        for ($i = 0; $i -lt $bytes.Length; $i++) { $bytes[$i] = [Convert]::ToByte($hex.Substring($i * 2, 2), 16) }
        $password = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect($bytes, $null, 'CurrentUser'))
    }
    $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $b['Data Source'] = if ($e.port) { "$($e.host),$($e.port)" } else { $e.host }
    $b['Initial Catalog'] = $e.database
    $integrated = if ($null -ne $e.integratedSecurity) { [bool]$e.integratedSecurity } else { -not $e.user }
    if ($integrated) { $b['Integrated Security'] = $true }
    else { $b['User ID'] = $e.user; $b['Password'] = [string]$password }
    $b['Encrypt'] = $true
    $b['TrustServerCertificate'] = [string]$e.trustServerCertificate -eq 'True'
    if ($e.connectTimeout -gt 0) { $b['Connect Timeout'] = [int]$e.connectTimeout }
    $b['MultipleActiveResultSets'] = $true
    return $b.ConnectionString
}

function Open-SS {
    param([string]$Server, [string]$Database)
    if ($Server) {
        if (-not $Database) { $Database = 'Prose' }
        $cs = "Server=$Server;Database=$Database;Trusted_Connection=True;TrustServerCertificate=True;"
    }
    elseif ($env:ConnectionStrings__Prose -and -not $Database) { $cs = $env:ConnectionStrings__Prose }
    else {
        $cs = Resolve-SSVaultProse
        if ($Database) {
            $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($cs)
            $b['Initial Catalog'] = $Database
            $cs = $b.ConnectionString
        }
    }
    $c = New-Object System.Data.SqlClient.SqlConnection($cs)
    $c.Open()
    return $c
}

function Get-SSIdentityColumns {
    param([Parameter(Mandatory)]$Conn, [Parameter(Mandatory)][string]$Table)
    if ($script:SSIdentityCache.ContainsKey($Table)) { return $script:SSIdentityCache[$Table] }
    $cmd = $Conn.CreateCommand()
    $cmd.CommandText = "SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID(@t) AND c.is_identity = 1"
    [void]$cmd.Parameters.AddWithValue('@t', $Table)
    $rd = $cmd.ExecuteReader()
    $cols = New-Object System.Collections.Generic.List[string]
    while ($rd.Read()) { $cols.Add($rd.GetString(0)) }
    $rd.Close()
    # Computed and rowversion columns cannot be inserted into either.
    $cmd2 = $Conn.CreateCommand()
    $cmd2.CommandText = "SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID(@t) AND (c.is_computed = 1 OR c.generated_always_type <> 0)"
    [void]$cmd2.Parameters.AddWithValue('@t', $Table)
    $rd2 = $cmd2.ExecuteReader()
    while ($rd2.Read()) { $cols.Add($rd2.GetString(0)) }
    $rd2.Close()
    $script:SSIdentityCache[$Table] = $cols
    return $cols
}

# Runs a non-query and FAILS LOUDLY. Returns rows affected.
# -Expect asserts an exact row count; -AtLeast asserts a minimum.
function Invoke-SSNonQuery {
    param(
        [Parameter(Mandatory)]$Conn,
        [Parameter(Mandatory)][string]$Sql,
        [hashtable]$Params = @{},
        [int]$Expect = -1,
        [int]$AtLeast = -1,
        [string]$What = 'statement'
    )
    $cmd = $Conn.CreateCommand()
    $cmd.CommandText = $Sql
    foreach ($k in $Params.Keys) {
        $v = $Params[$k]
        if ($null -eq $v) { [void]$cmd.Parameters.AddWithValue("@$k", [System.DBNull]::Value) }
        else { [void]$cmd.Parameters.AddWithValue("@$k", $v) }
    }
    try {
        $rows = $cmd.ExecuteNonQuery()
    } catch {
        # Re-throw as a terminating error so the caller cannot sail past it.
        throw ("SS-DB FAILED [$What]: " + $_.Exception.Message + "`n  SQL: " + ($Sql -replace '\s+', ' ').Trim())
    }
    if ($Expect -ge 0 -and $rows -ne $Expect) {
        throw "SS-DB WRONG ROW COUNT [$What]: expected $Expect, got $rows"
    }
    if ($AtLeast -ge 0 -and $rows -lt $AtLeast) {
        throw "SS-DB WRONG ROW COUNT [$What]: expected at least $AtLeast, got $rows"
    }
    return $rows
}

function Invoke-SSScalar {
    param([Parameter(Mandatory)]$Conn, [Parameter(Mandatory)][string]$Sql, [hashtable]$Params = @{})
    $cmd = $Conn.CreateCommand()
    $cmd.CommandText = $Sql
    foreach ($k in $Params.Keys) { [void]$cmd.Parameters.AddWithValue("@$k", $Params[$k]) }
    try { return $cmd.ExecuteScalar() }
    catch { throw ("SS-DB FAILED [scalar]: " + $_.Exception.Message + "`n  SQL: " + ($Sql -replace '\s+', ' ').Trim()) }
}

# INSERT that automatically omits IDENTITY / computed columns, then verifies one row landed.
# Pass -Quiet to suppress the note about which columns were dropped.
function New-SSRow {
    param(
        [Parameter(Mandatory)]$Conn,
        [Parameter(Mandatory)][string]$Table,
        [Parameter(Mandatory)][hashtable]$Values,
        [switch]$Quiet
    )
    $identity = Get-SSIdentityColumns $Conn $Table
    $use = @{}
    $dropped = @()
    foreach ($k in $Values.Keys) {
        if ($identity -contains $k) { $dropped += $k; continue }
        $use[$k] = $Values[$k]
    }
    if ($dropped.Count -gt 0 -and -not $Quiet) {
        Write-Host ("    note: $Table." + ($dropped -join ',') + " is IDENTITY/computed - value ignored, DB assigns it")
    }
    if ($use.Count -eq 0) { throw "SS-DB: nothing to insert into $Table (all supplied columns were identity/computed)" }
    $cols = @($use.Keys)
    $sql = "INSERT INTO [$Table] (" + (($cols | ForEach-Object { "[$_]" }) -join ', ') + ") VALUES (" + (($cols | ForEach-Object { "@$_" }) -join ', ') + ")"
    return Invoke-SSNonQuery $Conn $sql $use -Expect 1 -What "insert $Table"
}

# Post-write verification. Throws unless the query returns the expected count.
function Assert-SSCount {
    param(
        [Parameter(Mandatory)]$Conn,
        [Parameter(Mandatory)][string]$Sql,
        [hashtable]$Params = @{},
        [Parameter(Mandatory)][int]$Expect,
        [string]$What = 'post-write check'
    )
    $got = [int](Invoke-SSScalar $Conn $Sql $Params)
    if ($got -ne $Expect) { throw "SS-DB VERIFY FAILED [$What]: expected $Expect, found $got" }
    Write-Host ("    verified: $What = $got")
}

function Get-SSSha256Hex {
    param([Parameter(Mandatory)][string]$Text)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    return ([System.BitConverter]::ToString($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Text.Trim()))) -replace '-', '').ToLower()
}
