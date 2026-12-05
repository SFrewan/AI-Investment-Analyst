#requires -Version 7.0
<#
    PRODUCTION BACKUP RESTORE VERIFICATION (runbook DOM-5B section B, least-privilege form).

    1. Re-hash the dump and compare with its metadata sidecar.
    2. As aiinv_test (NOSUPERUSER, CREATEDB) create ai_investment_rv<12 hex>_tests, stamp it with a run nonce,
       and pg_restore --no-owner --no-privileges into it. Nothing else is ever a restore target.
    3. Census (same recipe as rollout-paper-environment.ps1 Get-Census) on the restored copy and on Production
       through aiinv_readonly, whose session is verified read-only by the server before any row is read.
    4. Compare restored vs Production vs the recorded census; drop the disposable database.
    Prints no secret. Writes artifacts\verify\security-remediation-and-icf-implementation\restore-verify.json.
#>
param([Parameter(Mandatory)][string] $Dump, [string] $ExpectedCensus = '322e95544e553d1b7b7af330cb624ff4c0383015a01b4a83821d3b272f7d8186')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$script:fail = $false
$bin = 'C:\Program Files\PostgreSQL\16\bin'
$cred = 'C:\PostgreSQL\main-16\credentials'
function Read-Protected([string] $Role) { [Net.NetworkCredential]::new('', (Get-Content (Join-Path $cred "$Role.dpapi") | ConvertTo-SecureString)).Password }
function Invoke-Tool([string] $Tool, [string] $Role, [string] $Db, [string[]] $ToolArgs, [string] $StdIn = $null, [switch] $ReadOnly) {
    $psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $bin $Tool))
    foreach ($a in @('-h', '127.0.0.1', '-p', '5432', '-U', $Role)) { $psi.ArgumentList.Add($a) }
    if ($Tool -eq 'psql.exe') { foreach ($a in @('-d', $Db, '-X', '-q', '-A', '-t', '-v', 'ON_ERROR_STOP=1')) { $psi.ArgumentList.Add($a) } }
    foreach ($a in $ToolArgs) { $psi.ArgumentList.Add($a) }
    $psi.Environment['PGPASSWORD'] = Read-Protected $Role
    if ($ReadOnly) { $psi.Environment['PGOPTIONS'] = '-c default_transaction_read_only=on' }
    $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.RedirectStandardInput = $true; $psi.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($psi); if ($StdIn) { $p.StandardInput.Write($StdIn) }; $p.StandardInput.Close()
    $outTask = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEnd(); $p.WaitForExit()
    [pscustomobject]@{ Exit = $p.ExitCode; Out = ($outTask.Result -replace "`r", '').TrimEnd("`n"); Err = $err }
}
function Sql([string] $Role, [string] $Db, [string] $Q, [switch] $ReadOnly) { $r = Invoke-Tool 'psql.exe' $Role $Db @('-c', $Q) -ReadOnly:$ReadOnly; if ($r.Exit) { throw "psql failed ($Role/$Db): $(($r.Err -split "`n")[0])" }; $r.Out }
function Get-Census([string] $Role, [string] $Db, [switch] $ReadOnly) {
    $tables = @((Sql $Role $Db "select table_name from information_schema.tables where table_schema='public' and table_type='BASE TABLE' order by 1" -ReadOnly:$ReadOnly) -split "`n" | Where-Object { $_ })
    $q = ($tables | ForEach-Object { "select '$_'||'='||count(*) from public.""$_""" }) -join ' union all '
    $sorted = [string[]]@((Sql $Role $Db $q -ReadOnly:$ReadOnly) -split "`n" | Where-Object { $_ }); [Array]::Sort($sorted, [StringComparer]::Ordinal)
    $total = ($sorted | ForEach-Object { [long]($_ -split '=')[1] } | Measure-Object -Sum).Sum
    [ordered]@{ Tables = $tables.Count; Migrations = [int](Sql $Role $Db 'select count(*) from "__EFMigrationsHistory"' -ReadOnly:$ReadOnly); Last = (Sql $Role $Db 'select max("MigrationId") from "__EFMigrationsHistory"' -ReadOnly:$ReadOnly)
        TotalRows = $total; Census = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($sorted -join "`n"))).ToLowerInvariant() }
}

$meta = Get-Content -Raw "$Dump.metadata.json" | ConvertFrom-Json
$hash = (Get-FileHash -Algorithm SHA256 $Dump).Hash.ToLowerInvariant()
$size = (Get-Item $Dump).Length
if ($hash -ne $meta.Sha256 -or $size -ne $meta.SizeBytes) { Write-Host 'REFUSED: dump digest or size differs from its metadata. Do not restore.'; exit 3 }
Write-Host "B1 digest  $hash  size $size  matches metadata"

$nonce = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$db = "ai_investment_rv$($nonce)_tests"
if ($db -notmatch '^ai_investment_rv[0-9a-f]{12}_tests$') { throw 'name' }
Sql 'aiinv_test' 'postgres' "CREATE DATABASE $db" | Out-Null
try {
    Sql 'aiinv_test' $db "COMMENT ON DATABASE $db IS 'restore-verify nonce $nonce'" | Out-Null
    $t0 = Get-Date
    $r = Invoke-Tool 'pg_restore.exe' 'aiinv_test' $db @('--no-owner', '--no-privileges', '--exit-on-error', '-d', $db, $Dump)
    $secs = [Math]::Round(((Get-Date) - $t0).TotalSeconds, 1)
    if ($r.Exit) { throw "pg_restore exit $($r.Exit): $(($r.Err -split "`n")[0])" }
    Write-Host "B2 restore into $db  exit 0  seconds $secs"
    $restored = Get-Census 'aiinv_test' $db
    $readOnlyState = Sql 'aiinv_readonly' 'ai_investment' 'show transaction_read_only' -ReadOnly
    if ($readOnlyState -ne 'on') { throw 'Production session is not server-side read-only' }
    $prod = Get-Census 'aiinv_readonly' 'ai_investment' -ReadOnly
    $okEqual = ($restored.Census -eq $prod.Census) -and ($restored.Migrations -eq $prod.Migrations) -and ($restored.Tables -eq $prod.Tables)
    Write-Host "B3 production  migrations=$($prod.Migrations) last=$($prod.Last) tables=$($prod.Tables) rows=$($prod.TotalRows) census=$($prod.Census) (session read-only=$readOnlyState)"
    Write-Host "B3 restored    migrations=$($restored.Migrations) last=$($restored.Last) tables=$($restored.Tables) rows=$($restored.TotalRows) census=$($restored.Census)"
    Write-Host "B3 restored==production: $okEqual   production==recorded($($ExpectedCensus.Substring(0,8))): $($prod.Census -eq $ExpectedCensus)"
    $out = Join-Path $repo 'artifacts\verify\security-remediation-and-icf-implementation'; New-Item -ItemType Directory -Force $out | Out-Null
    [ordered]@{ dump = (Split-Path -Leaf $Dump); sha256 = $hash; size = $size; restoreDatabase = $db; nonce = $nonce; restoreRole = 'aiinv_test'; restoreSeconds = $secs; production = $prod; restored = $restored; restoredEqualsProduction = $okEqual; productionEqualsRecorded = ($prod.Census -eq $ExpectedCensus); recordedCensus = $ExpectedCensus; productionSessionReadOnly = $readOnlyState; verifiedAtUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $out 'restore-verify.json')
    if (-not $okEqual) { $script:fail = $true }
}
finally {
    Sql 'aiinv_test' 'postgres' "DROP DATABASE IF EXISTS $db" | Out-Null
    Write-Host "B5 dropped $db"
}
if ($script:fail) { exit 4 }
