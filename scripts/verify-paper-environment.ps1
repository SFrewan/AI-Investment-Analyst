<#
  ---------------------------------------------------------------------------
  PAPER-ENV-1: mechanical verification of the ControlledPaperEnvironment against the owner's approval
  conditions. Read-only except for statements that are EXPECTED TO FAIL (privilege probes) and one
  CREATE TABLE inside a transaction that is rolled back (migrator capability). Prints PASS/FAIL lines only -
  never a credential, a connection string or a password hash.

  Production (port 5432) is only read, through AIINV_TEST_POSTGRES in a read-only session, to compare server
  identities.
  ---------------------------------------------------------------------------
#>
[CmdletBinding()]
param([string] $PgBin = 'C:\Program Files\PostgreSQL\16\bin')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$results = [System.Collections.Generic.List[string]]::new()
$failed = 0

function Check([string] $Name, [bool] $Ok, [string] $Detail = '') {
    $line = ('{0}  {1}{2}' -f ($(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $(if ($Detail) { "  ($Detail)" } else { '' })))
    $script:results.Add($line); Write-Host $line
    if (-not $Ok) { $script:failed++ }
}

function Parts([string] $cs) { $h = @{}; foreach ($kv in $cs -split ';') { if ($kv -match '^\s*([^=]+?)\s*=\s*(.*)$') { $h[$matches[1].ToLowerInvariant()] = $matches[2] } }; $h }

function Psql([string] $HostName, [int] $Port, [string] $User, [string] $Password, [string] $Db, [string] $Sql, [switch] $ReadOnly) {
    $start = New-Object System.Diagnostics.ProcessStartInfo (Join-Path $PgBin 'psql.exe')
    foreach ($a in @('-h', $HostName, '-p', "$Port", '-U', $User, '-d', $Db, '-X', '-q', '-A', '-t', '-v', 'ON_ERROR_STOP=1', '-c', $Sql)) { $start.ArgumentList.Add($a) }
    $start.Environment['PGPASSWORD'] = $Password
    $start.Environment['PGCONNECT_TIMEOUT'] = '5'
    if ($ReadOnly) { $start.Environment['PGOPTIONS'] = '-c default_transaction_read_only=on' }
    $start.RedirectStandardError = $true; $start.RedirectStandardOutput = $true; $start.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($start)
    $out = $p.StandardOutput.ReadToEnd(); $err = $p.StandardError.ReadToEnd(); $p.WaitForExit()
    [pscustomobject]@{ Ok = ($p.ExitCode -eq 0); Out = $out.Trim(); Err = $err }
}

# ---- credentials, from their stores (never printed) --------------------------------------------------------
$id = (Select-String -Path (Join-Path $repo 'src\AI.Investment.Api\AI.Investment.Api.csproj') -Pattern '<UserSecretsId>(.*)</UserSecretsId>').Matches.Groups[1].Value
$secrets = Get-Content (Join-Path $env:APPDATA "Microsoft\UserSecrets\$id\secrets.json") -Raw | ConvertFrom-Json -AsHashtable
$runtime = Parts $secrets['PaperEnvironment:DatabaseConnection']
$migrator = Parts ([Environment]::GetEnvironmentVariable('AIINV_PAPER_MIGRATION_DB', 'User'))
$adminPw = [Net.NetworkCredential]::new('', (Get-Content 'C:\PostgreSQL\paper-16\credentials\paper_admin.dpapi' | ConvertTo-SecureString)).Password
. (Join-Path $repo 'scripts\verify.local.ps1') *> $null
$prod = Parts $env:AIINV_TEST_POSTGRES

Check 'runtime credential is paper_runtime on 127.0.0.1:5433/ai_investment_paper' ($runtime['username'] -eq 'paper_runtime' -and $runtime['port'] -eq '5433' -and $runtime['host'] -eq '127.0.0.1' -and $runtime['database'] -eq 'ai_investment_paper')
Check 'migrator credential is paper_migrator on 127.0.0.1:5433/ai_investment_paper' ($migrator['username'] -eq 'paper_migrator' -and $migrator['port'] -eq '5433' -and $migrator['database'] -eq 'ai_investment_paper')
Check 'admin credential is not in user-secrets or the user environment' (-not (($secrets.Values -join ' ') -match 'paper_admin') -and -not ([Environment]::GetEnvironmentVariables('User').Values -join ' ' -match 'paper_admin'))

# ---- 1. service, listener, network ------------------------------------------------------------------------
$svc = Get-CimInstance Win32_Service -Filter "Name='postgresql-x64-16-paper'"
Check 'service postgresql-x64-16-paper exists and is running' ($null -ne $svc -and $svc.State -eq 'Running')
Check 'service runs as NetworkService on C:\PostgreSQL\paper-16\data' ($svc.StartName -eq 'NT AUTHORITY\NetworkService' -and $svc.PathName -match [regex]::Escape('C:\PostgreSQL\paper-16\data'))
$listeners = @(Get-NetTCPConnection -State Listen -LocalPort 5433 -ErrorAction SilentlyContinue)
Check 'port 5433 listens only on 127.0.0.1 and ::1' ($listeners.Count -gt 0 -and @($listeners | Where-Object { $_.LocalAddress -notin @('127.0.0.1', '::1') }).Count -eq 0) (($listeners | ForEach-Object LocalAddress | Sort-Object -Unique) -join ',')
Check 'only the paper service owns port 5433' (@($listeners | ForEach-Object OwningProcess | Sort-Object -Unique | ForEach-Object { (Get-CimInstance Win32_Process -Filter "ProcessId=$_").CommandLine } | Where-Object { $_ -notmatch [regex]::Escape('C:/PostgreSQL/paper-16/data') -and $_ -notmatch [regex]::Escape('C:\PostgreSQL\paper-16\data') }).Count -eq 0)

$external = @(Get-NetIPAddress -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notmatch '^(127\.|::1$|fe80:)' -and $_.AddressState -eq 'Preferred' } | ForEach-Object IPAddress)
$reachable = @()
foreach ($ip in $external) {
    $client = [Net.Sockets.TcpClient]::new()
    try { if ($client.ConnectAsync($ip, 5433).Wait(2000) -and $client.Connected) { $reachable += $ip } } catch { } finally { $client.Dispose() }
}
Check 'port 5433 is not reachable on any non-loopback address' ($reachable.Count -eq 0) ("probed $($external.Count) address(es)")
Check 'no firewall rule mentions 5433 or the paper service' (@(Get-NetFirewallPortFilter -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -eq '5433' }).Count -eq 0)

$prodSvc = Get-CimInstance Win32_Service -Filter "Name='postgresql-x64-16'"
Check 'Production service is still postgresql-x64-16 on its original data directory' ($prodSvc.State -eq 'Running' -and $prodSvc.PathName -match [regex]::Escape('C:\Program Files\PostgreSQL\16\data'))

# ---- 2. configuration of the paper cluster ----------------------------------------------------------------
$cfg = Psql '127.0.0.1' 5433 'paper_admin' $adminPw 'postgres' "select current_setting('listen_addresses')||'|'||current_setting('port')||'|'||current_setting('password_encryption')||'|'||current_setting('data_directory')" -ReadOnly
Check 'listen_addresses = 127.0.0.1,::1; port 5433; scram-sha-256; data directory C:/PostgreSQL/paper-16/data' ($cfg.Ok -and $cfg.Out -eq "127.0.0.1,::1|5433|scram-sha-256|C:/PostgreSQL/paper-16/data")
$hba = Psql '127.0.0.1' 5433 'paper_admin' $adminPw 'postgres' "select string_agg(type||' '||array_to_string(database,',')||' '||array_to_string(user_name,',')||' '||coalesce(address,'-')||' '||coalesce(netmask,'-')||' '||auth_method, ';' order by line_number) from pg_hba_file_rules" -ReadOnly
Check 'pg_hba: loopback only, SCRAM only, no trust, no replication' ($hba.Ok -and $hba.Out -eq 'host all all 127.0.0.1 255.255.255.255 scram-sha-256;host all all ::1 ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff scram-sha-256')
$scram = Psql '127.0.0.1' 5433 'paper_admin' $adminPw 'postgres' "select count(*) from pg_authid where rolname in ('paper_admin','paper_migrator','paper_runtime') and rolpassword like 'SCRAM-SHA-256`$%'" -ReadOnly
Check 'all three role passwords are SCRAM-SHA-256' ($scram.Ok -and $scram.Out -eq '3')
$attrs = Psql '127.0.0.1' 5433 'paper_admin' $adminPw 'postgres' "select string_agg(rolname||'='||rolsuper||rolcreatedb||rolcreaterole||rolreplication||rolbypassrls||rolcanlogin, ',' order by rolname) from pg_roles where rolname like 'paper_%'" -ReadOnly
Check 'paper_migrator and paper_runtime: NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS LOGIN' ($attrs.Ok -and $attrs.Out -match 'paper_migrator=falsefalsefalsefalsefalsetrue' -and $attrs.Out -match 'paper_runtime=falsefalsefalsefalsefalsetrue')
$members = Psql '127.0.0.1' 5433 'paper_admin' $adminPw 'postgres' "select count(*) from pg_auth_members m join pg_roles r on r.oid = m.member where r.rolname in ('paper_migrator','paper_runtime')" -ReadOnly
Check 'paper_migrator and paper_runtime belong to no role (no pg_read_server_files, pg_write_server_files, pg_execute_server_program, ...)' ($members.Ok -and $members.Out -eq '0')

# ---- 3. identity and isolation ------------------------------------------------------------------------------
$paperId = Psql '127.0.0.1' 5433 'paper_admin' $adminPw 'postgres' "select system_identifier from pg_control_system()" -ReadOnly
$prodId = Psql $prod['host'] ([int]$prod['port']) $prod['username'] $prod['password'] 'postgres' "select system_identifier||'|'||current_setting('port')||'|'||current_setting('data_directory') from pg_control_system()" -ReadOnly
$p = if ($prodId.Ok) { $prodId.Out -split '\|' } else { @('', '', '') }
Check 'Production identity was read (read-only session)' ($prodId.Ok -and $p.Count -eq 3) $(if (-not $prodId.Ok) { 'psql failed' } else { '' })
Check 'paper and Production are different PostgreSQL clusters (system identifier)' ($paperId.Ok -and $prodId.Ok -and $p[0] -ne $paperId.Out -and $paperId.Out.Length -gt 0)
Check 'Production is still on port 5432 and C:/Program Files/PostgreSQL/16/data' ($p[1] -eq '5432' -and $p[2] -eq 'C:/Program Files/PostgreSQL/16/data')
$prodRoles = Psql $prod['host'] ([int]$prod['port']) $prod['username'] $prod['password'] 'postgres' "select count(*) from pg_roles where rolname like 'paper_%'" -ReadOnly
Check 'no paper role exists on the Production cluster' ($prodRoles.Ok -and $prodRoles.Out -eq '0')
$prodDbs = Psql $prod['host'] ([int]$prod['port']) $prod['username'] $prod['password'] 'postgres' "select count(*) from pg_database where datname like '%paper%'" -ReadOnly
Check 'no paper database exists on the Production cluster' ($prodDbs.Ok -and $prodDbs.Out -eq '0')

$who = Psql '127.0.0.1' 5433 $runtime['username'] $runtime['password'] 'ai_investment_paper' "select current_database()||'|'||current_user||'|'||current_setting('port')" -ReadOnly
Check 'runtime connects: current_database() = ai_investment_paper, user paper_runtime, port 5433' ($who.Ok -and $who.Out -eq 'ai_investment_paper|paper_runtime|5433')
$toProd = Psql '127.0.0.1' 5432 $runtime['username'] $runtime['password'] 'ai_investment' 'select 1'
Check 'paper_runtime cannot connect to Production (127.0.0.1:5432/ai_investment)' (-not $toProd.Ok)
$toPostgres = Psql '127.0.0.1' 5433 $runtime['username'] $runtime['password'] 'postgres' 'select 1'
Check 'paper_runtime cannot connect to the paper cluster''s postgres database' (-not $toPostgres.Ok)

# ---- 4. runtime least privilege (each statement must FAIL) --------------------------------------------------
foreach ($probe in @(
    @('CREATE DATABASE fails', 'CREATE DATABASE paper_probe_db'),
    @('CREATE ROLE fails', 'CREATE ROLE paper_probe_role'),
    @('DROP DATABASE fails', 'DROP DATABASE ai_investment_paper'),
    @('CREATE TABLE in public fails', 'CREATE TABLE public.paper_probe (x int)'),
    @('CREATE SCHEMA fails', 'CREATE SCHEMA paper_probe'),
    @('server file read fails', "SELECT pg_read_file('postgresql.conf')"),
    @('server file write (COPY TO) fails', "COPY (SELECT 1) TO 'C:/PostgreSQL/paper-16/backups/probe.txt'"),
    @('configuration reload (pg_reload_conf) fails', 'SELECT pg_reload_conf()'),
    @('ALTER SYSTEM fails', 'ALTER SYSTEM SET work_mem = ''1MB''')
)) {
    $r = Psql '127.0.0.1' 5433 $runtime['username'] $runtime['password'] 'ai_investment_paper' $probe[1]
    $ok = -not $r.Ok
    Check ("paper_runtime: " + $probe[0]) $ok
}
Check 'no probe file was written' (-not (Test-Path 'C:\PostgreSQL\paper-16\backups\probe.txt'))

# ---- 5. migrator capability ---------------------------------------------------------------------------------
$mig = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' 'BEGIN; CREATE TABLE public.paper_probe (x int); ROLLBACK;'
Check 'paper_migrator can create tables in ai_investment_paper (rehearsed in a rolled-back transaction)' $mig.Ok
$migDb = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' 'CREATE DATABASE paper_probe_db'
$migRole = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' 'CREATE ROLE paper_probe_role'
Check 'paper_migrator cannot CREATE DATABASE or CREATE ROLE' ((-not $migDb.Ok) -and (-not $migRole.Ok))

# ---- 6. state: since PAPER-ROLLOUT-1, migrations 1-16 and no paper state; grants exactly as declared ------------
$tables = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' "select count(*) from information_schema.tables where table_schema = 'public' and table_type = 'BASE TABLE'" -ReadOnly
$history = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' "select count(*)||'|'||max(""MigrationId"") from ""__EFMigrationsHistory""" -ReadOnly
Check 'ai_investment_paper holds migrations 1-16 (PAPER-ROLLOUT-1): 41 tables, last 20261103075910_PaperPersistence1' ($tables.Ok -and $tables.Out -eq '41' -and $history.Ok -and $history.Out -eq '16|20261103075910_PaperPersistence1')
$paperRows = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' "select (select count(*) from paper_accounts)+(select count(*) from paper_orders)+(select count(*) from paper_order_transitions)+(select count(*) from paper_fills)+(select count(*) from paper_audit_entries)+(select count(*) from paper_reconciliation_items)+(select count(*) from risk_assessments)+(select count(*) from risk_limit_results)+(select count(*) from position_events)+(select count(*) from ledger_entries)" -ReadOnly
# PAPER-ENABLEMENT-1: the environment now holds the controlled synthetic scenario (kept for PAPER-SOAK-1). Every paper row must be
# the declared synthetic account's, every security a reserved controlled-paper identity, every ledger and position row marked.
$foreign = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' "select (select count(*) from paper_accounts where account_id !~ '^controlled-paper-(synthetic|soak)-[0-9]+$') + (select count(*) from paper_orders where security_id::text not like 'c0a7ed00-0000-0000-0000-%' or execution_mode <> 'Paper') + (select count(*) from position_events where paper_account_id is null or security_id is null or sequence is null or security_id::text not like 'c0a7ed00-0000-0000-0000-%') + (select count(*) from ledger_entries where paper_account_id is null or paper_ordinal is null) + (select count(*) from risk_assessments where security_id::text not like 'c0a7ed00-0000-0000-0000-%')" -ReadOnly
Check 'paper state is synthetic only: the declared account, reserved instruments, every ledger and position row marked' ($paperRows.Ok -and $foreign.Ok -and $foreign.Out -eq '0') "paper rows $($paperRows.Out)"
$defaults = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' "select count(*) from pg_default_acl where array_to_string(defaclacl, ',') like '%paper_runtime=%'" -ReadOnly
Check 'no default privilege reaches paper_runtime (grants are per table and column, declarations/deployment/paper-rollout-1-runtime-privileges.json)' ($defaults.Ok -and $defaults.Out -eq '0')
$noDelete = Psql '127.0.0.1' 5433 $migrator['username'] $migrator['password'] 'ai_investment_paper' "select count(*) from information_schema.role_table_grants where grantee = 'paper_runtime' and privilege_type in ('DELETE','TRUNCATE','UPDATE','REFERENCES','TRIGGER')" -ReadOnly
Check 'paper_runtime holds no table-level DELETE, TRUNCATE, UPDATE, REFERENCES or TRIGGER' ($noDelete.Ok -and $noDelete.Out -eq '0')

# ---- 7. directories ---------------------------------------------------------------------------------------------
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
foreach ($dir in 'C:\PostgreSQL\paper-16\backups', 'C:\PostgreSQL\paper-16\credentials') {
    $acl = (Get-Acl $dir).Access
    Check ("$dir exists and is readable only by $me") ((Test-Path $dir) -and @($acl | Where-Object { $_.IdentityReference.Value -ne $me }).Count -eq 0)
}


# ---- 8. the application's own guard against this environment (gated test, child process only) ----------------
$start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
foreach ($a in @('test', (Join-Path $repo 'tests\AI.Investment.Api.Tests\AI.Investment.Api.Tests.csproj'), '-c', 'Release', '--nologo', '--filter', 'FullyQualifiedName~RealPaperEnvironmentTests')) { $start.ArgumentList.Add($a) }
$start.Environment['AIINV_PAPER_ENV_VERIFY_DB'] = $secrets['PaperEnvironment:DatabaseConnection']
$start.Environment['Providers__Eodhd__Enabled'] = 'false'; $start.Environment['Providers__SecEdgar__Enabled'] = 'false'
$start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
$t = [System.Diagnostics.Process]::Start($start); $tout = $t.StandardOutput.ReadToEnd(); $null = $t.StandardError.ReadToEnd(); $t.WaitForExit()
Check 'application guard: the real paper environment validates, resolves to ai_investment_paper:5433, reports Migration16Applied, writer NotWired (guard config), synthetic paper state only' ($t.ExitCode -eq 0 -and $tout -match 'Passed:\s+1,') (($tout -split "`n" | Where-Object { $_ -match 'Passed!|Failed!' }) -join ' ').Trim()

$adminPw = $null
Write-Host ''
Write-Host ("{0} checks, {1} failed" -f $results.Count, $failed)
exit $failed
