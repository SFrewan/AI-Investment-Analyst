<#
  ---------------------------------------------------------------------------
  PAPER-ENV-1: creates the owner-approved ControlledPaperEnvironment, exactly as declared in
  declarations/deployment/paper-environment-1.json. Nothing else.

  WHAT IT CREATES.
    - a separate PostgreSQL 16 cluster in C:\PostgreSQL\paper-16\data
    - listening only on 127.0.0.1 and ::1, port 5433; pg_hba: loopback only, scram-sha-256
    - Windows service postgresql-x64-16-paper (NetworkService, automatic)
    - roles paper_admin (bootstrap superuser of THIS cluster only), paper_migrator, paper_runtime
      (both NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS)
    - database ai_investment_paper owned by paper_migrator, EMPTY (no migration is applied)
    - C:\PostgreSQL\paper-16\backups

  WHAT IT REFUSES. An existing service, an existing data directory, a port other than 5433, a target
  name other than the approved ones. It never connects to port 5432 and never names ai_investment.

  CREDENTIALS. Generated here with a cryptographic random generator. Never printed, never written to the
  repository, never on a command line: passwords reach initdb through a user-only temporary file deleted at
  once, and psql through its child environment (\getenv). Stored:
    paper_runtime   -> the API's user-secrets, key PaperEnvironment:DatabaseConnection
    paper_migrator  -> user environment variable AIINV_PAPER_MIGRATION_DB (scripts only; not read by the app)
    paper_admin     -> C:\PostgreSQL\paper-16\credentials\paper_admin.dpapi (DPAPI, this user only)
  ---------------------------------------------------------------------------
#>
[CmdletBinding()]
param(
    [string] $PgBin = 'C:\Program Files\PostgreSQL\16\bin'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Port = 5433
$Service = 'postgresql-x64-16-paper'
$Root = 'C:\PostgreSQL\paper-16'
$Data = Join-Path $Root 'data'
$Backups = Join-Path $Root 'backups'
$Credentials = Join-Path $Root 'credentials'
$Database = 'ai_investment_paper'
$repo = Split-Path -Parent $PSScriptRoot

# ---- guards -------------------------------------------------------------------------------------------
if ($Port -ne 5433 -or $Database -ne 'ai_investment_paper' -or $Service -ne 'postgresql-x64-16-paper') { throw 'REFUSED: not the approved target.' }
if (Get-Service $Service -ErrorAction SilentlyContinue) { throw "REFUSED: service $Service already exists." }
if (Test-Path -LiteralPath $Root) { throw "REFUSED: $Root already exists." }
if (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) { throw "REFUSED: port $Port is already in use." }

function New-Secret {
    $bytes = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(30)
    return ([Convert]::ToBase64String($bytes)).Replace('+', 'A').Replace('/', 'B').Replace('=', '')
}

function Restrict-ToCurrentUser([string] $Path) {
    # Inheritance removed; only the current user. Used for the credentials directory and the admin credential file.
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $grant = if (Test-Path -LiteralPath $Path -PathType Container) { "${user}:(OI)(CI)F" } else { "${user}:F" }
    & icacls $Path /inheritance:r /grant:r $grant /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "could not restrict $Path" }
    # An elevated session leaves an explicit BUILTIN\Administrators entry; remove it so the path is this user's alone.
    & icacls $Path /remove:g '*S-1-5-32-544' /T /Q | Out-Null
}

function Invoke-Psql([string] $User, [string] $Password, [string] $Db, [string] $Sql, [hashtable] $Extra = @{}) {
    $start = New-Object System.Diagnostics.ProcessStartInfo (Join-Path $PgBin 'psql.exe')
    foreach ($a in @('-h', '127.0.0.1', '-p', "$Port", '-U', $User, '-d', $Db, '-X', '-q', '-v', 'ON_ERROR_STOP=1', '-f', '-')) { $start.ArgumentList.Add($a) }
    $start.Environment['PGPASSWORD'] = $Password
    foreach ($k in $Extra.Keys) { $start.Environment[$k] = $Extra[$k] }
    $start.RedirectStandardInput = $true; $start.RedirectStandardError = $true; $start.RedirectStandardOutput = $true; $start.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($start)
    $p.StandardInput.Write($Sql); $p.StandardInput.Close()
    $err = $p.StandardError.ReadToEnd(); $null = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw "psql as $User failed: $err" }
}

$adminPw = New-Secret; $migratorPw = New-Secret; $runtimePw = New-Secret

# ---- 1. directories ---------------------------------------------------------------------------------------
New-Item -ItemType Directory -Force $Root, $Backups, $Credentials | Out-Null
Restrict-ToCurrentUser $Credentials
Restrict-ToCurrentUser $Backups

# ---- 2. initdb (superuser password via a user-only temporary file, deleted immediately) -------------------
$pwFile = Join-Path $Credentials ('initdb-' + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    [IO.File]::WriteAllText($pwFile, $adminPw)
    & (Join-Path $PgBin 'initdb.exe') -D $Data -U paper_admin --auth-host=scram-sha-256 --auth-local=scram-sha-256 "--pwfile=$pwFile" -E UTF8 --locale=C *> (Join-Path $Root 'initdb.log')
    if ($LASTEXITCODE -ne 0) { throw 'initdb failed; see C:\PostgreSQL\paper-16\initdb.log' }
}
finally {
    Remove-Item -LiteralPath $pwFile -Force -ErrorAction SilentlyContinue
}

# ---- 3. loopback-only listener and loopback-only, SCRAM-only access ------------------------------------
Add-Content -LiteralPath (Join-Path $Data 'postgresql.conf') -Value @(
    '',
    '# PAPER-ENV-1 (owner-approved): loopback only, port 5433, SCRAM passwords.',
    "listen_addresses = '127.0.0.1,::1'",
    "port = $Port",
    "password_encryption = 'scram-sha-256'"
)
Set-Content -LiteralPath (Join-Path $Data 'pg_hba.conf') -Value @(
    '# PAPER-ENV-1 (owner-approved): loopback only, SCRAM-SHA-256 only. No trust, no replication, no LAN.',
    '# TYPE  DATABASE  USER  ADDRESS        METHOD',
    'host    all       all   127.0.0.1/32   scram-sha-256',
    'host    all       all   ::1/128        scram-sha-256'
)

# ---- 4. the Windows service, as NetworkService (the account the Production service uses) -----------------
# Only the data directory: the service account never gains access to credentials or backups. Inheritance from C:\
# (Authenticated Users: Modify) is removed so no other local user can read the cluster's files.
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
& icacls $Data /inheritance:r /grant:r "${me}:(OI)(CI)F" 'NT AUTHORITY\NetworkService:(OI)(CI)M' 'NT AUTHORITY\SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'could not set the data directory ACL' }
# Then every file and subdirectory inherits exactly that ACL. (/grant with (OI)(CI) does not apply to files.)
& icacls (Join-Path $Data '*') /reset /T /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'could not grant the service account access to the data directory' }
& (Join-Path $PgBin 'pg_ctl.exe') register -N $Service -U 'NT AUTHORITY\NetworkService' -D $Data -S auto -w | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'pg_ctl register failed' }
Start-Service $Service
(Get-Service $Service).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))

# ---- 5. roles and database ------------------------------------------------------------------------------
Invoke-Psql 'paper_admin' $adminPw 'postgres' @'
\getenv migrator_pw PAPER_MIGRATOR_PW
\getenv runtime_pw PAPER_RUNTIME_PW
CREATE ROLE paper_migrator LOGIN PASSWORD :'migrator_pw' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE paper_runtime  LOGIN PASSWORD :'runtime_pw'  NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE DATABASE ai_investment_paper OWNER paper_migrator;
REVOKE ALL ON DATABASE ai_investment_paper FROM PUBLIC;
REVOKE ALL ON DATABASE postgres FROM PUBLIC;
REVOKE ALL ON DATABASE template1 FROM PUBLIC;
GRANT CONNECT ON DATABASE ai_investment_paper TO paper_migrator, paper_runtime;
'@ @{ PAPER_MIGRATOR_PW = $migratorPw; PAPER_RUNTIME_PW = $runtimePw }

# Runtime gets USAGE on the schema and, for tables the migrator creates later, SELECT and INSERT only. UPDATE is
# granted per table and column by PAPER-ROLLOUT-1, once the tables exist; DELETE, TRUNCATE, CREATE are never granted.
Invoke-Psql 'paper_migrator' $migratorPw $Database @'
REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO paper_runtime;
ALTER DEFAULT PRIVILEGES FOR ROLE paper_migrator IN SCHEMA public GRANT SELECT, INSERT ON TABLES TO paper_runtime;
ALTER DEFAULT PRIVILEGES FOR ROLE paper_migrator IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO paper_runtime;
'@

# ---- 6. credentials ---------------------------------------------------------------------------------------
$runtime = "Host=127.0.0.1;Port=$Port;Database=$Database;Username=paper_runtime;Password=$runtimePw"
$migrator = "Host=127.0.0.1;Port=$Port;Database=$Database;Username=paper_migrator;Password=$migratorPw"

$id = (Select-String -Path (Join-Path $repo 'src\AI.Investment.Api\AI.Investment.Api.csproj') -Pattern '<UserSecretsId>(.*)</UserSecretsId>').Matches.Groups[1].Value
$secretsPath = Join-Path $env:APPDATA "Microsoft\UserSecrets\$id\secrets.json"
$secrets = if (Test-Path $secretsPath) { Get-Content $secretsPath -Raw | ConvertFrom-Json -AsHashtable } else { @{} }
$secrets['PaperEnvironment:DatabaseConnection'] = $runtime
$secrets | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $secretsPath -Encoding UTF8

[Environment]::SetEnvironmentVariable('AIINV_PAPER_MIGRATION_DB', $migrator, 'User')

$adminFile = Join-Path $Credentials 'paper_admin.dpapi'
(ConvertTo-SecureString $adminPw -AsPlainText -Force) | ConvertFrom-SecureString | Set-Content -LiteralPath $adminFile
Restrict-ToCurrentUser $adminFile

$adminPw = $null; $migratorPw = $null; $runtimePw = $null; $runtime = $null; $migrator = $null

Write-Host "Created $Service on 127.0.0.1/::1:$Port with an empty $Database. No migration was applied. No credential was printed."
