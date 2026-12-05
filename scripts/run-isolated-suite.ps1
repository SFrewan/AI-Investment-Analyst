#requires -Version 7.0
<#
    ISOLATED TEST RUN (SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION, work package E).

    Creates ai_investment_t<12 hex>_tests on the main cluster AS aiinv_test (NOSUPERUSER, CREATEDB; no CONNECT on
    ai_investment or ai_investment_tests), stamps it with this run's nonce, exports the guard's expectations, runs
    dotnet test the way scripts\run-full-suite.cmd does, and drops the database afterwards whatever happened.
    tests\AI.Investment.Integration.Tests\DisposableTestDatabaseGuard.cs refuses anything else before the first
    migration or truncate. Prints no secret.

        pwsh -File scripts\run-isolated-suite.ps1                        # full solution
        pwsh -File scripts\run-isolated-suite.ps1 -Target tests\X\X.csproj -Filter "FullyQualifiedName~Foo"
#>
param([string] $Target = 'AI-Investment-Analyst.sln', [string] $Filter = '', [string] $Log = 'artifacts\verify\isolated-suite.log', [switch] $NoBuild,
    [string] $Trx = '', [int] $MaxThreads = 0)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo
$bin = 'C:\Program Files\PostgreSQL\16\bin'
$role = 'aiinv_test'
$secret = [Net.NetworkCredential]::new('', (Get-Content 'C:\PostgreSQL\main-16\credentials\aiinv_test.dpapi' | ConvertTo-SecureString)).Password

function Invoke-AsTest([string] $Db, [string] $Sql) {
    $psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $bin 'psql.exe'))
    foreach ($a in @('-h', '127.0.0.1', '-p', '5432', '-U', $role, '-d', $Db, '-X', '-q', '-A', '-t', '-v', 'ON_ERROR_STOP=1', '-c', $Sql)) { $psi.ArgumentList.Add($a) }
    $psi.Environment['PGPASSWORD'] = $secret
    $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($psi); $o = $p.StandardOutput.ReadToEnd(); $e = $p.StandardError.ReadToEnd(); $p.WaitForExit()
    if ($p.ExitCode) { throw "psql as $role failed: $(($e -split "`n")[0])" }
    $o.Trim()
}

$cluster = Invoke-AsTest 'postgres' 'select system_identifier from pg_control_system()'
if ($cluster -eq '7703897153962947100') { throw 'connected to the Paper cluster' }
if ((Invoke-AsTest 'postgres' "select rolsuper from pg_roles where rolname = current_user") -ne 'f') { throw "$role is a superuser" }
$nonce = [Guid]::NewGuid().ToString('N')
$db = "ai_investment_t$($nonce.Substring(0, 12))_tests"
Invoke-AsTest 'postgres' "CREATE DATABASE $db" | Out-Null
$exit = 99
try {
    Invoke-AsTest $db "COMMENT ON DATABASE $db IS 'aiinv-disposable-test nonce $nonce'" | Out-Null
    Write-Host "ISOLATED  database=$db role=$role cluster=$cluster nonce=$($nonce.Substring(0,8))…"
    $local = Join-Path $PSScriptRoot 'verify.local.ps1'
    if (Test-Path $local) { . $local *> $null }
    $cs = "Host=127.0.0.1;Port=5432;Database=$db;Username=$role;Password=$secret"
    $env:AIINV_TEST_POSTGRES = $cs
    $env:AIINV_TEST_RUN_NONCE = $nonce
    $env:AIINV_TEST_CLUSTER_ID = $cluster
    $env:AIINV_TEST_EXPECTED_ROLE = $role
    $env:Database__ConnectionString = $cs
    $env:Providers__Eodhd__Enabled = 'false'
    $env:Providers__SecEdgar__Enabled = 'false'
    $a = @('test', $Target, '-c', 'Release', '--nologo')
    if ($NoBuild) { $a += '--no-build' }
    if ($Filter) { $a += @('--filter', $Filter) }
    if ($Trx) { $a += @('--logger', "trx;LogFileName=$Trx", '--results-directory', (Join-Path $repo (Split-Path -Parent $Log))) }
    # Bounded resources: one test assembly at a time and, when asked, a capped xUnit thread count.
    $a += @('--', 'RunConfiguration.MaxCpuCount=1')
    if ($MaxThreads -gt 0) { $a += @("xUnit.MaxParallelThreads=$MaxThreads") }
    $logPath = Join-Path $repo $Log
    New-Item -ItemType Directory -Force (Split-Path -Parent $logPath) | Out-Null
    & dotnet @a *>&1 | ForEach-Object { $_.ToString().Replace($secret, '<redacted>') } | Set-Content -Encoding utf8 $logPath
    $exit = $LASTEXITCODE
    Select-String -Path $logPath -Pattern '^(Passed!|Failed!)|Total tests|^\s+(Passed|Failed|Skipped):' | ForEach-Object { Write-Host $_.Line.Trim() }
}
finally {
    foreach ($k in 'AIINV_TEST_POSTGRES', 'AIINV_TEST_RUN_NONCE', 'AIINV_TEST_CLUSTER_ID', 'Database__ConnectionString') { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
    Invoke-AsTest 'postgres' "DROP DATABASE IF EXISTS $db WITH (FORCE)" | Out-Null
    Write-Host "DROPPED   $db"
}
Write-Host "exit $exit"
exit $exit
