#requires -Version 7.0
<#
    CREDENTIAL REMEDIATION (SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION, work package A).

    Rotates database credentials WITHOUT any secret value passing through a person, an agent or a log:
      - new secrets are generated here (40 chars, alphanumeric, CSPRNG) and never printed;
      - the server receives a SCRAM-SHA-256 verifier, never the plaintext (nothing to leak via SQL logs);
      - psql receives credentials only through a child process's PGPASSWORD and SQL only through stdin;
      - secrets at rest: DPAPI (CurrentUser) files under C:\PostgreSQL\main-16\credentials, ACL owner+SYSTEM only,
        plus the consumer stores that already held a credential (API user-secrets, untracked verify.local.ps1).
    Output is booleans, role names, counts and SHA-256 digests of non-secret records only.

    Steps (each refuses unless its preconditions hold; each is idempotent or refuses on replay):
      Inventory            read-only: roles, sessions, listen surface, consumer key presence (no values)
      RotateMainSuperuser  postgres on postgresql-x64-16 (5432); authenticates ONCE with the current consumer secret
      CreateRoles          aiinv_backup, aiinv_readonly, aiinv_test (least privilege) via the DPAPI superuser path
      UpdateConsumers      re-points consumer stores: API -> postgres(new); DESIGNTIME -> aiinv_readonly; TEST -> aiinv_test
      RotatePaperRuntime   paper_runtime on postgresql-x64-16-paper (5433) via paper_admin DPAPI; updates the API user-secret
      RestrictListen       ALTER SYSTEM listen_addresses='localhost' + restart of the MAIN cluster only, after quiesce checks
      Verify               every consumer path connects; old main secret refused; read-only roles are read-only
#>
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Inventory', 'RotateMainSuperuser', 'CreateRoles', 'UpdateConsumers', 'RotatePaperRuntime', 'RestrictListen', 'Verify')][string] $Step)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$psql = 'C:\Program Files\PostgreSQL\16\bin\psql.exe'
$credDir = 'C:\PostgreSQL\main-16\credentials'
$paperAdminFile = 'C:\PostgreSQL\paper-16\credentials\paper_admin.dpapi'
$recordDir = Join-Path $repo 'artifacts\verify\security-remediation-and-icf-implementation\credential'
$secretsFile = Join-Path $env:APPDATA 'Microsoft\UserSecrets\ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600\secrets.json'
$verifyLocal = Join-Path $PSScriptRoot 'verify.local.ps1'
$MainService = 'postgresql-x64-16'
$MainSystemId = $null

function Refuse([string] $Why) { Write-Host "REFUSED: $Why"; exit 2 }
function Parts([string] $cs) { $h = [ordered]@{}; foreach ($kv in ($cs -split ';')) { if ($kv -match '^\s*([^=]+?)\s*=\s*(.*)$') { $h[$matches[1].ToLowerInvariant().Replace(' ', '')] = $matches[2].Trim() } }; $h }
function New-Secret { $a = [char[]]'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'; -join (1..40 | ForEach-Object { $a[[Security.Cryptography.RandomNumberGenerator]::GetInt32($a.Length)] }) }
function Get-ScramVerifier([string] $Password) {
    if ($Password -notmatch '^[A-Za-z0-9]+$') { Refuse 'verifier input must be alphanumeric ASCII (SASLprep identity)' }
    $salt = [Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
    $salted = [Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2([Text.Encoding]::UTF8.GetBytes($Password), $salt, 4096, [Security.Cryptography.HashAlgorithmName]::SHA256, 32)
    $clientKey = [Security.Cryptography.HMACSHA256]::HashData($salted, [Text.Encoding]::ASCII.GetBytes('Client Key'))
    $storedKey = [Security.Cryptography.SHA256]::HashData($clientKey)
    $serverKey = [Security.Cryptography.HMACSHA256]::HashData($salted, [Text.Encoding]::ASCII.GetBytes('Server Key'))
    'SCRAM-SHA-256$4096:' + [Convert]::ToBase64String($salt) + '$' + [Convert]::ToBase64String($storedKey) + ':' + [Convert]::ToBase64String($serverKey)
}
function Protect-ToFile([string] $Path, [string] $Secret) {
    if (-not (Test-Path $credDir)) {
        New-Item -ItemType Directory -Force $credDir | Out-Null
        $acl = [Security.AccessControl.DirectorySecurity]::new(); $acl.SetAccessRuleProtection($true, $false)
        foreach ($id in @([Security.Principal.WindowsIdentity]::GetCurrent().Name, 'NT AUTHORITY\SYSTEM')) { $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($id, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')) }
        Set-Acl -Path $credDir -AclObject $acl
    }
    $tmp = "$Path.new"; ConvertTo-SecureString -String $Secret -AsPlainText -Force | ConvertFrom-SecureString | Set-Content -NoNewline -Encoding ascii $tmp
    Move-Item -Force $tmp $Path
}
function Read-Protected([string] $Path) { [Net.NetworkCredential]::new('', (Get-Content $Path | ConvertTo-SecureString)).Password }
function Conn([string] $User, [string] $Password, [string] $Db, [int] $Port = 5432) { @{ host = '127.0.0.1'; port = "$Port"; username = $User; password = $Password; database = $Db } }
function Invoke-Sql([hashtable] $C, [string] $Sql, [switch] $AllowFail) {
    $psi = [Diagnostics.ProcessStartInfo]::new($psql)
    foreach ($a in @('-h', $C.host, '-p', $C.port, '-U', $C.username, '-d', $C.database, '-X', '-q', '-A', '-t', '-v', 'ON_ERROR_STOP=1', '-f', '-')) { $psi.ArgumentList.Add($a) }
    $psi.Environment['PGPASSWORD'] = $C.password; $psi.Environment['PGCONNECT_TIMEOUT'] = '10'
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.UseShellExecute = $false
    $p = [Diagnostics.Process]::Start($psi); $p.StandardInput.Write($Sql); $p.StandardInput.Close()
    $out = $p.StandardOutput.ReadToEnd(); $err = $p.StandardError.ReadToEnd(); $p.WaitForExit()
    if ($p.ExitCode -ne 0) {
        if ($AllowFail) { return $null }
        # psql error text can echo SQL; the SQL here never carries plaintext secrets, but keep only the first line.
        Refuse ("psql as {0} on {1}:{2}/{3} failed: {4}" -f $C.username, $C.host, $C.port, $C.database, (($err -split "`n")[0]).Trim())
    }
    ($out -replace "`r", '').TrimEnd("`n")
}
function Get-Secrets { Get-Content -Raw $secretsFile | ConvertFrom-Json -AsHashtable }
function Save-Secrets([hashtable] $S) { $tmp = "$secretsFile.new"; ($S | ConvertTo-Json -Depth 4) | Set-Content -Encoding utf8 $tmp; Move-Item -Force $tmp $secretsFile }
function Record([string] $Name, [hashtable] $Data) {
    if (-not (Test-Path $recordDir)) { New-Item -ItemType Directory -Force $recordDir | Out-Null }
    $Data['recordedAtUtc'] = [DateTime]::UtcNow.ToString('o'); $Data['step'] = $Name
    $Data | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 (Join-Path $recordDir "$Name.json")
}
function Get-Super { $f = Join-Path $credDir 'postgres.dpapi'; if (-not (Test-Path $f)) { Refuse 'no DPAPI superuser credential; run RotateMainSuperuser first' }; Conn 'postgres' (Read-Protected $f) 'postgres' }
function Get-PaperAdmin { Conn 'paper_admin' (Read-Protected $paperAdminFile) 'postgres' 5433 }
function Test-Login([hashtable] $C) { $null -ne (Invoke-Sql $C 'select 1' -AllowFail) }
function Assert-NoClientSessions([hashtable] $C) {
    $n = Invoke-Sql $C "select count(*) from pg_stat_activity where backend_type = 'client backend' and pid <> pg_backend_pid()"
    if ($n -ne '0') { Refuse "other client sessions are active ($n); refusing to change credentials or restart under an active writer" }
    if (Get-Process | Where-Object { $_.ProcessName -match '^(AI\.Investment\.|testhost)' }) { Refuse 'an application or test host process is running' }
}

switch ($Step) {
    'Inventory' {
        $s = Get-Secrets
        Write-Host "consumer API Database:ConnectionString present=$($s.ContainsKey('Database:ConnectionString')) user=$((Parts $s['Database:ConnectionString']).username)"
        Write-Host "consumer API PaperEnvironment:DatabaseConnection present=$($s.ContainsKey('PaperEnvironment:DatabaseConnection')) user=$((Parts $s['PaperEnvironment:DatabaseConnection']).username)"
        $vl = pwsh -NoProfile -Command { param($f) . $f *> $null; foreach ($k in 'AIINV_TEST_POSTGRES', 'AIINV_DESIGNTIME_DB') { $v = [Environment]::GetEnvironmentVariable($k); $u = if ($v -match '(?i)username=([^;]+)') { $matches[1] } else { '' }; $d = if ($v -match '(?i)database=([^;]+)') { $matches[1] } else { '' }; "$k user=$u db=$d" } } -args $verifyLocal
        $vl | ForEach-Object { Write-Host "consumer verify.local.ps1 $_" }
        Write-Host "DPAPI superuser present=$(Test-Path (Join-Path $credDir 'postgres.dpapi'))"
        Write-Host "listen: $((Get-NetTCPConnection -LocalPort 5432 -State Listen | ForEach-Object LocalAddress) -join ',')"
    }
    'RotateMainSuperuser' {
        $target = Join-Path $credDir 'postgres.dpapi'
        if (Test-Path $target) { Refuse 'already rotated (DPAPI superuser credential exists); refusing to rotate again without a fresh decision' }
        $s = Get-Secrets; $p = Parts $s['Database:ConnectionString']
        if ($p.username -ne 'postgres' -or $p.port -ne '5432') { Refuse 'API consumer does not hold the main-cluster postgres credential' }
        $old = Conn 'postgres' $p.password 'postgres'
        $sysid = Invoke-Sql $old 'select system_identifier from pg_control_system()'
        if ($sysid -eq '7703897153962947100') { Refuse 'connected to the Paper cluster' }
        Assert-NoClientSessions $old
        # Self-test of the verifier construction on a throwaway NOLOGIN->LOGIN role before touching postgres.
        $probe = 'aiinv_scram_selftest_' + [Guid]::NewGuid().ToString('N').Substring(0, 8); $probeSecret = New-Secret
        Invoke-Sql $old ("CREATE ROLE $probe LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE CONNECTION LIMIT 1 PASSWORD '" + (Get-ScramVerifier $probeSecret) + "';") | Out-Null
        $selfTest = Test-Login (Conn $probe $probeSecret 'postgres')
        $selfTestNeg = -not (Test-Login (Conn $probe (New-Secret) 'postgres'))
        Invoke-Sql $old "DROP ROLE $probe;" | Out-Null
        if (-not ($selfTest -and $selfTestNeg)) { Refuse "SCRAM verifier self-test failed (accept=$selfTest rejectWrong=$selfTestNeg); postgres untouched" }
        Write-Host "verifier self-test passed (accept=$selfTest rejectWrong=$selfTestNeg)"
        $new = New-Secret
        Protect-ToFile "$target.pending" $new
        if ((Read-Protected "$target.pending") -ne $new) { Refuse 'DPAPI round trip failed' }
        Invoke-Sql $old ("ALTER ROLE postgres PASSWORD '" + (Get-ScramVerifier $new) + "';") | Out-Null
        $okNew = Test-Login (Conn 'postgres' $new 'postgres')
        if (-not $okNew) { Refuse 'new secret does not authenticate; DPAPI pending file kept for recovery' }
        Move-Item -Force "$target.pending" $target
        $okOldRefused = -not (Test-Login $old)
        Write-Host "ROTATED postgres  newLogin=$okNew  oldRefused=$okOldRefused  clusterId=$sysid"
        Record 'rotate-main-superuser' @{ role = 'postgres'; cluster = $MainService; port = 5432; systemIdentifier = $sysid; method = 'ALTER ROLE ... PASSWORD <SCRAM-SHA-256 verifier>; secret generated in-process (40 chars CSPRNG), never printed'; newLoginVerified = $okNew; oldSecretRefused = $okOldRefused; secretStore = "$target (DPAPI CurrentUser)"; oldSecretUsedFor = 'authenticating this ALTER ROLE only' }
    }
    'CreateRoles' {
        $su = Get-Super
        $sysid = Invoke-Sql $su 'select system_identifier from pg_control_system()'
        if ($sysid -eq '7703897153962947100') { Refuse 'Paper cluster' }
        $roles = [ordered]@{
            aiinv_backup   = "LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS INHERIT CONNECTION LIMIT 2"
            aiinv_readonly = "LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS INHERIT CONNECTION LIMIT 8"
            aiinv_test     = "LOGIN NOSUPERUSER CREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS INHERIT CONNECTION LIMIT 40"
        }
        foreach ($r in $roles.Keys) {
            $file = Join-Path $credDir "$r.dpapi"
            $exists = (Invoke-Sql $su "select count(*) from pg_roles where rolname = '$r'") -eq '1'
            if ($exists -and (Test-Path $file)) { Write-Host "role $r exists with DPAPI credential; attributes re-asserted"; Invoke-Sql $su "ALTER ROLE $r $($roles[$r]);" | Out-Null; continue }
            if ($exists) { Refuse "role $r exists without a DPAPI credential; unexpected state" }
            $secret = New-Secret; Protect-ToFile $file $secret
            Invoke-Sql $su ("CREATE ROLE $r $($roles[$r]) PASSWORD '" + (Get-ScramVerifier $secret) + "';") | Out-Null
            Write-Host "role $r created"
        }
        $sql = @'
GRANT pg_read_all_data TO aiinv_backup;
GRANT pg_read_all_data TO aiinv_readonly;
ALTER ROLE aiinv_backup SET default_transaction_read_only = on;
ALTER ROLE aiinv_readonly SET default_transaction_read_only = on;
REVOKE CONNECT, TEMPORARY ON DATABASE ai_investment FROM PUBLIC;
REVOKE CONNECT, TEMPORARY ON DATABASE ai_investment_tests FROM PUBLIC;
GRANT CONNECT ON DATABASE ai_investment TO aiinv_backup, aiinv_readonly;
REVOKE ALL ON DATABASE ai_investment FROM aiinv_test;
REVOKE ALL ON DATABASE ai_investment_tests FROM aiinv_test;
'@
        Invoke-Sql $su $sql | Out-Null
        $attrs = Invoke-Sql $su "select string_agg(rolname||'='||rolsuper||'/'||rolcreatedb||'/'||rolcreaterole||'/'||rolreplication||'/'||rolbypassrls, ';' order by rolname) from pg_roles where rolname like 'aiinv_%'"
        $members = Invoke-Sql $su "select string_agg(m.rolname||'>'||g.rolname, ';' order by 1) from pg_auth_members a join pg_roles m on m.oid=a.member join pg_roles g on g.oid=a.roleid where m.rolname like 'aiinv_%'"
        $dbacl = Invoke-Sql $su "select string_agg(datname||'='||coalesce(array_to_string(datacl, ','), 'default'), ' | ' order by datname) from pg_database where datname in ('ai_investment','ai_investment_tests')"
        Write-Host "attributes: $attrs"; Write-Host "memberships: $members"; Write-Host "database ACLs: $dbacl"
        Record 'create-roles' @{ systemIdentifier = $sysid; attributes = $attrs; memberships = $members; databaseAcls = $dbacl; secretsStore = $credDir }
    }
    'UpdateConsumers' {
        $su = Get-Super
        $s = Get-Secrets
        $s['Database:ConnectionString'] = "Host=localhost;Port=5432;Database=ai_investment;Username=postgres;Password=$($su.password)"
        Save-Secrets $s
        $ro = Read-Protected (Join-Path $credDir 'aiinv_readonly.dpapi'); $te = Read-Protected (Join-Path $credDir 'aiinv_test.dpapi')
        $lines = Get-Content $verifyLocal
        $hit = 0
        $lines = $lines | ForEach-Object {
            if ($_ -match '^\$env:AIINV_DESIGNTIME_DB\s*=') { $hit++; "`$env:AIINV_DESIGNTIME_DB = 'Host=127.0.0.1;Port=5432;Database=ai_investment;Username=aiinv_readonly;Password=$ro'" }
            elseif ($_ -match '^\$env:AIINV_TEST_POSTGRES\s*=') { $hit++; "# Least-privilege test role: it owns only the disposable databases it creates (scripts\run-isolated-suite.ps1 sets the per-run name)." ; "`$env:AIINV_TEST_POSTGRES = 'Host=127.0.0.1;Port=5432;Database=ai_investment_tests;Username=aiinv_test;Password=$te'" }
            else { $_ }
        }
        if ($hit -ne 2) { Refuse "expected 2 consumer lines in verify.local.ps1, found $hit" }
        $tmp = "$verifyLocal.new"; $lines | Set-Content -Encoding utf8 $tmp; Move-Item -Force $tmp $verifyLocal
        Write-Host 'consumers updated: API Database:ConnectionString -> postgres(rotated); AIINV_DESIGNTIME_DB -> aiinv_readonly; AIINV_TEST_POSTGRES -> aiinv_test'
        Record 'update-consumers' @{ api = 'Database:ConnectionString -> postgres (rotated secret)'; designTime = 'AIINV_DESIGNTIME_DB -> aiinv_readonly'; test = 'AIINV_TEST_POSTGRES -> aiinv_test'; files = @($secretsFile, $verifyLocal) }
    }
    'RotatePaperRuntime' {
        $admin = Get-PaperAdmin
        $sysid = Invoke-Sql $admin 'select system_identifier from pg_control_system()'
        if ($sysid -ne '7703897153962947100') { Refuse "not the Paper cluster ($sysid)" }
        $n = Invoke-Sql $admin "select count(*) from pg_stat_activity where usename = 'paper_runtime'"
        if ($n -ne '0') { Refuse "paper_runtime has $n active sessions" }
        if (Get-Process | Where-Object { $_.ProcessName -match '^AI\.Investment\.' }) { Refuse 'an application process is running' }
        $s = Get-Secrets; $p = Parts $s['PaperEnvironment:DatabaseConnection']
        if ($p.username -ne 'paper_runtime' -or $p.port -ne '5433') { Refuse 'API consumer does not hold paper_runtime' }
        $oldRt = Conn 'paper_runtime' $p.password $p.database 5433
        $new = New-Secret
        Invoke-Sql $admin ("ALTER ROLE paper_runtime PASSWORD '" + (Get-ScramVerifier $new) + "';") | Out-Null
        $okNew = Test-Login (Conn 'paper_runtime' $new $p.database 5433)
        if (-not $okNew) { Refuse 'new paper_runtime secret does not authenticate; consumer NOT updated' }
        $s['PaperEnvironment:DatabaseConnection'] = (($s['PaperEnvironment:DatabaseConnection'] -split ';' | Where-Object { $_ } | ForEach-Object { if ($_ -match '^\s*password\s*=') { "Password=$new" } else { $_ } }) -join ';')
        Save-Secrets $s
        $okOldRefused = -not (Test-Login $oldRt)
        $okConsumer = Test-Login (Conn 'paper_runtime' (Parts (Get-Secrets)['PaperEnvironment:DatabaseConnection']).password $p.database 5433)
        Write-Host "ROTATED paper_runtime  newLogin=$okNew  consumerLogin=$okConsumer  oldRefused=$okOldRefused  clusterId=$sysid"
        Record 'rotate-paper-runtime' @{ role = 'paper_runtime'; cluster = 'postgresql-x64-16-paper'; port = 5433; systemIdentifier = $sysid; reason = 'secret displayed in an agent transcript on 2026-12-05 (agent error); rotated the same session'; newLoginVerified = $okNew; consumerLoginVerified = $okConsumer; oldSecretRefused = $okOldRefused; applicationDataChanged = $false }
    }
    'RestrictListen' {
        $su = Get-Super
        Assert-NoClientSessions $su
        $current = Invoke-Sql $su 'show listen_addresses'
        if ($current -eq 'localhost') { Write-Host 'already localhost'; exit 0 }
        $nonLoopback = Get-NetTCPConnection -LocalPort 5432 -State Established -ErrorAction SilentlyContinue | Where-Object { $_.RemoteAddress -notin @('127.0.0.1', '::1') }
        if ($nonLoopback) { Refuse 'a non-loopback client is connected' }
        Invoke-Sql $su "ALTER SYSTEM SET listen_addresses = 'localhost';" | Out-Null
        Restart-Service $MainService
        $deadline = [DateTime]::UtcNow.AddSeconds(60); $ok = $false
        while (-not $ok -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Seconds 2; $ok = Test-Login $su }
        if (-not $ok) { Refuse 'main cluster did not come back; recovery: ALTER SYSTEM RESET via local service or remove the line from postgresql.auto.conf' }
        $listen = (Get-NetTCPConnection -LocalPort 5432 -State Listen | ForEach-Object LocalAddress | Sort-Object) -join ','
        Write-Host "listen_addresses=$(Invoke-Sql $su 'show listen_addresses')  sockets=$listen"
        Record 'restrict-listen' @{ before = $current; after = (Invoke-Sql $su 'show listen_addresses'); sockets = $listen; method = 'ALTER SYSTEM (postgresql.auto.conf) + service restart'; paperClusterTouched = $false }
    }
    'Verify' {
        $results = [ordered]@{}
        $su = Get-Super
        $results.superuserDpapi = Test-Login $su
        foreach ($r in 'aiinv_backup', 'aiinv_readonly', 'aiinv_test') {
            $c = Conn $r (Read-Protected (Join-Path $credDir "$r.dpapi")) $(if ($r -eq 'aiinv_test') { 'postgres' } else { 'ai_investment' })
            $results["${r}_login"] = Test-Login $c
            if ($r -ne 'aiinv_test') {
                $results["${r}_readOnlyDefault"] = (Invoke-Sql $c 'show default_transaction_read_only') -eq 'on'
                $results["${r}_canRead"] = $null -ne (Invoke-Sql $c 'select count(*) from "__EFMigrationsHistory"' -AllowFail)
                $results["${r}_writeRefused"] = $null -eq (Invoke-Sql $c 'BEGIN READ WRITE; CREATE TEMP TABLE _probe(x int); ROLLBACK;' -AllowFail)
            }
            else {
                $results.aiinv_test_prodRefused = -not (Test-Login (Conn $r $c.password 'ai_investment'))
                $results.aiinv_test_testsDbRefused = -not (Test-Login (Conn $r $c.password 'ai_investment_tests'))
            }
        }
        $s = Get-Secrets
        $results.apiProductionConsumer = Test-Login (Conn 'postgres' (Parts $s['Database:ConnectionString']).password 'ai_investment')
        $pp = Parts $s['PaperEnvironment:DatabaseConnection']
        $results.apiPaperConsumer = Test-Login (Conn $pp.username $pp.password $pp.database 5433)
        $vl = pwsh -NoProfile -Command { param($f) . $f *> $null; $env:AIINV_DESIGNTIME_DB; $env:AIINV_TEST_POSTGRES } -args $verifyLocal
        $d = Parts $vl[0]; $results.designTimeConsumer = Test-Login (Conn $d.username $d.password $d.database)
        $t = Parts $vl[1]; $results.testConsumerLoginToPostgresDb = Test-Login (Conn $t.username $t.password 'postgres')
        $su2 = @{} + $su; $su2.database = 'ai_investment'; $results.migrationsProduction = Invoke-Sql $su2 'select count(*) from "__EFMigrationsHistory"'
        $results.listen = Invoke-Sql $su 'show listen_addresses'
        $results.GetEnumerator() | ForEach-Object { Write-Host ("{0,-34} {1}" -f $_.Key, $_.Value) }
        Record 'verify' @{ results = $results }
    }
}
