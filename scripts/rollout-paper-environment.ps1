<#
  ---------------------------------------------------------------------------
  PAPER-ROLLOUT-1: the controlled schema rollout to the dedicated paper environment, one step at a time.

  THE ONLY TARGET. ControlledPaperEnvironment: service postgresql-x64-16-paper, 127.0.0.1:5433, database
  ai_investment_paper, cluster system identifier as declared in declarations/deployment/paper-rollout-1.json. The
  target is read from AIINV_PAPER_MIGRATION_DB (paper_migrator) and checked by Assert-PaperRolloutTarget before every
  step that connects. There is no parameter that names a host, port, database or connection: nothing on the command
  line can move the target. Anything else - ai_investment, port 5432, another database, another cluster - refuses with
  PAPER_ROLLOUT_TARGET_MISMATCH (exit 10) before any statement is sent.

  CREDENTIALS. paper_migrator for every schema step (AIINV_PAPER_MIGRATION_DB). paper_runtime only for the denial
  probes (the API's user-secrets PaperEnvironment:DatabaseConnection). paper_admin (DPAPI) only to create and drop the
  disposable restore databases ai_investment_penv1_<12 hex>_disposable on the paper cluster - creating a database is
  the one thing paper_migrator may not do. Production (port 5432) is only read, in read-only sessions, through
  AIINV_TEST_POSTGRES. Passwords travel in a child process's PGPASSWORD only and are never printed or logged.

  STEPS (-Step):
    Guard          the target guard alone (no statement but identity reads)
    Census         paper and Production identity and counts (read-only)
    Apply15        generate migrations 0 -> 15 from the repository and apply them (empty database only)
    Backup         pg_dump of ai_investment_paper to C:\PostgreSQL\paper-16\backups (-Label pre16 | post16)
    RestoreVerify  restore -File into a disposable paper-cluster database, compare, drop it
    Preflight16    the manifest's preconditions for migration 16
    Apply16        the reviewed declarations/deployment/paper-persistence-1-migration-15-to-16.sql, timed
    Grants         paper_runtime's privileges exactly as declarations/deployment/paper-rollout-1-runtime-privileges.json
    Verify         schema, empty paper state, effective privileges, denial probes, migrator attributes
    RuntimeRehearsal  restore -File (post16) into a disposable paper-cluster database, apply the same grants, and run the
                   shipping paper workload as paper_runtime (PaperRuntimePrivilegeRehearsalTests); drop it
    AppStart       start the built API (Release) as a ControlledPaperEnvironment host, read health and the dashboard GET
                   endpoints, record its TCP peers, stop it; the full census before and after must be identical
    Retention      apply the declared backup retention (keep 10; never the only verified point)

  PAPER-ENABLEMENT-1 (-Database names only ai_investment_paper or a disposable ai_investment_penv1_<12 hex>_disposable on
  the same, guarded paper cluster; it cannot name a host, port or another cluster):
    Disposable       create a disposable paper-cluster copy from -File (a recorded backup) with the declared grants
    DropDisposable   drop the disposable -Database (never ai_investment_paper)
    ResetDisposable  the documented reset, rehearsed on a disposable -Database only: drop, recreate, restore -File, grant
    Scenario         one lifecycle (-Phase 1|2|3) of the controlled synthetic scenario through the real application on
                     -Database, in its own process, with OS-level sampling of every TCP peer of that process tree
    PrecisionSale    PAPER-PRECISION-1: -Phase 1 sell CPB 1 of 6 on the retained account, 2 verify after restart, 3 close
                     (disposable only), each through the real application in its own process
    SoakGenerate     PAPER-SOAK-1: write the Layer C soak declaration (generated; digest-pinned) to artifacts/verify/paper-soak-1
    SoakLayerB       the persistence soak on a FRESH disposable paper-cluster copy (-File post16 backup), dropped afterwards
    SoakLayerC       the real-environment soak: phases 1-5 on ai_investment_paper, one process each, with a long-running API
                     process for dashboard polling and process metrics, pg_stat_activity sampling and an idle tail
    SoakContinue     phase 6 on a disposable restore (-Database) of the post-soak backup
    PaperContent     the content digest of the paper tables, ledger and position events on -Database
    AppStart -WriterEnabled -Database   start the API with the writer enabled (or disabled) on -Database

  PAPER-HARDENING-1A (disposable copies ONLY - migration 17 is never applied to ai_investment_paper by this stage):
    Rehearse17       restore -File into disposable A, apply the reviewed 16 -> 17 script and policy-2 grants, prove every paper
                     row and account digest unchanged, run the rehearsal and real-role marker-guard tests as paper_runtime,
                     prove the downgrade refuses once V2 evidence exists; on disposable B prove the clean 17 -> 16 downgrade;
                     drop both
    SoakHardening    the bounded hardening soak on a fresh migration-17 disposable restore of -File; dropped afterwards

  PAPER-HARDENING-1B (disposable copies ONLY - neither migration 17 nor 18, nor any transition or snapshot, is ever applied to
  ai_investment_paper by this stage; the real environment stays at migration 16):
    Rehearse18       restore -File into disposable A; 16 -> 17 -> 18 with the reviewed scripts (policy-2 then policy-3 grants),
                     proving every row and @1 digest unchanged at each step; transition EVERY account on the copy (operator role)
                     and verify it as paper_runtime (PaperHardening1BRehearsalTests, phase transition); then three restarts, each
                     its own process (phase restart); the downgrade refuses with @2 data; on disposable B the policy-3 runtime
                     privilege rehearsal (paper_runtime with an operator-role setup); on disposable C the clean 18 -> 17 downgrade;
                     drop all three
    SoakHardening18  the migration-18 soak (>= 2,000 attempts, snapshot crossings, faults, restarts, bounded dashboard reader,
                     deep verifier) on a fresh migration-18 disposable restore of -File; dropped afterwards

  PAPER-HARDENING-ROLLOUT-PLAN-1 (PLANNED; executed against ai_investment_paper only in PAPER-HARDENING-ROLLOUT-1, after the
  owner's approvals). Against ai_investment_paper the mutating steps (HardeningApply17/Rollback17/Apply18/Rollback18/Validate18/
  Transition/Smoke) refuse with exit 9 unless -RolloutApproval AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT is given, and
  HardeningTransition (the no-return point) also unless -TransitionApproval AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION. Every step
  runs Assert-PaperRolloutTarget first; a disposable -Database runs them without approvals (the dress rehearsal).
    HardeningPreflight   read-only census: manifests, owner/roles, per-account @1 digests, risk, markers, writers, backups, Production
    HardeningQuiesce     refuses unless ActivePaperWriterSessions = 0 and no API process runs
    Backup -Label pre17 | post17 | prenoreturn | posttransition   (never overwrites; prenoreturn needs validated 18 with every account @1)
    HardeningApply17     regenerate 16 -> 17 = reviewed script, apply once (idempotent re-run verifies only), policy-2 grants, validate
    HardeningRollback17  the reviewed 17 -> 16 (refused by the migration itself once V2 evidence exists)
    HardeningApply18     requires M17ValidationGreen; regenerate 17 -> 18 = reviewed, apply once, policy-3 grants, validate
    HardeningRollback18  the reviewed 18 -> 17 (refused once any account is @2: PaperHardening1BRollbackRefusedAfterV2Transition)
    HardeningValidate18  every account @1, readable, write-refused (AccountRequiresDigestTransition), deep verifier green
    HardeningTransition -Account   ONE account, ascending AccountId order, after a restore-verified prenoreturn backup
    HardeningDeepVerify  every account @2 deep-verified; records heads and economics
    HardeningRestoreContinuation -File   restore the posttransition backup to a disposable copy, compare, continue there, drop it
    HardeningSmoke       one historical fill redelivered through the runtime (zero economic effect), deep verifier

  PAPER-HARDENING-ROLLOUT-CLOSE: the rollout was executed (PAPER-HARDENING-ROLLOUT-1); ai_investment_paper is at 18 with every
  account @2. Against such a completed database (Get-RolloutCompletion, read only) HardeningApply17/18 verify and apply nothing
  (exit 0, ALREADY APPLIED), HardeningValidate18 refuses (171), HardeningTransition of an @2 account refuses (172) and both
  rollbacks refuse (173) before any statement that could change it. Forward fix only.

  PAPER-REAL-READINESS-DEPLOY-CLOSE: the readiness deploy was executed (PAPER-REAL-READINESS-DEPLOY-1); ai_investment_paper is
  at 20 with the Security Master reference imported. Against it the hardening steps above still apply nothing or refuse
  (Get-RolloutCompletion counts 18, 19 and 20 as completed); ReadinessApply19/20 report ALREADY APPLIED and apply nothing
  (exit 0, before any quiesce, regeneration or SQL); ReadinessImportReference of a snapshot already held reports ALREADY
  IMPORTED (exit 0, read only), and the importer itself answers AlreadyImported. There is no 19/20 rollback step; the reviewed
  down scripts refuse inside their own transaction. -Step RehearseCompletedState proves all of it on a disposable restore.
  -Step Retention never removes a backup named Protected in paper-backup-protection-1.json (and refuses without it).
  ---------------------------------------------------------------------------
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Guard', 'Census', 'Apply15', 'Backup', 'RestoreVerify', 'Preflight16', 'Apply16', 'Grants', 'Verify', 'RuntimeRehearsal', 'AppStart', 'Retention',
        'Disposable', 'DropDisposable', 'ResetDisposable', 'Scenario', 'PaperContent', 'PrecisionSale', 'SoakGenerate', 'SoakLayerB', 'SoakLayerC', 'SoakContinue',
        'Rehearse17', 'SoakHardening', 'Rehearse18', 'SoakHardening18', 'Rehearse19',
        'ReferenceSnapshot', 'RehearseReadinessDeploy', 'ReadinessApply19', 'ReadinessApply20', 'ReadinessImportReference', 'ReadinessVerify', 'RehearseReadinessVerify', 'RehearseCompletedState',
        'HardeningPreflight', 'HardeningQuiesce', 'HardeningApply17', 'HardeningRollback17', 'HardeningApply18', 'HardeningRollback18', 'HardeningValidate18',
        'HardeningTransition', 'HardeningDeepVerify', 'HardeningRestoreContinuation', 'HardeningSmoke')]
    [string] $Step,
    [ValidateSet('pre16', 'post16', 'enablement', 'soak', 'hardening', 'hardening1b', 'pre17', 'post17', 'prenoreturn', 'posttransition', 'prereadiness', 'postreadiness')][string] $Label = 'pre16',
    [string] $File = '',
    [int] $ExpectedMigrations = -1,
    [ValidateRange(1, 6)][int] $Phase = 1,
    [ValidatePattern('^(ai_investment_paper|ai_investment_penv1_[0-9a-f]{12}_disposable)$')][string] $Database = 'ai_investment_paper',
    [switch] $WriterEnabled,
    [ValidatePattern('^controlled-paper-soak-[1-9]$')][string] $SoakAccount = 'controlled-paper-soak-1',
    [ValidatePattern('^controlled-paper-[a-z0-9-]{1,48}$')][string] $Account = '',
    [string] $RolloutApproval = '',
    [string] $TransitionApproval = '',
    [string] $ReadinessApproval = '',
    [string] $Snapshot = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# PAPER-HARDENING-ROLLOUT-PLAN-1: the owner's typed approvals, checked before anything connects. Against ai_investment_paper
# every step that changes it needs the rollout approval; the first @1 -> @2 transition (the no-return point) and every later
# one additionally needs the separate transition approval. A disposable -Database needs neither.
$RolloutToken = 'AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT'
$TransitionToken = 'AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION'
$HardeningLabels = @('pre17', 'post17', 'prenoreturn', 'posttransition', 'prereadiness', 'postreadiness')
# PAPER-REAL-READINESS-DEPLOY-PLAN-1: the data-foundation approval, checked before anything connects.
$ReadinessToken = 'AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19'
$ReadinessMutatingSteps = @('ReadinessApply19', 'ReadinessApply20', 'ReadinessImportReference')
if ($Database -eq 'ai_investment_paper' -and $Step -in $ReadinessMutatingSteps -and $ReadinessApproval -cne $ReadinessToken) { Write-Host "REFUSED: $Step on ai_investment_paper requires -ReadinessApproval $ReadinessToken (owner approval; it does not cover the dedicated account, real-security execution, network acquisition or Shari'ah approval)."; exit 9 }
$HardeningMutatingSteps = @('HardeningApply17', 'HardeningRollback17', 'HardeningApply18', 'HardeningRollback18', 'HardeningValidate18', 'HardeningTransition', 'HardeningSmoke')
if ($Database -eq 'ai_investment_paper' -and $Step -in $HardeningMutatingSteps) {
    if ($RolloutApproval -cne $RolloutToken) { Write-Host "REFUSED: $Step on ai_investment_paper requires -RolloutApproval $RolloutToken (owner approval)."; exit 9 }
    if ($Step -eq 'HardeningTransition' -and $TransitionApproval -cne $TransitionToken) { Write-Host "REFUSED: the @1 -> @2 transition is the no-return point; it requires -TransitionApproval $TransitionToken (separate owner approval)."; exit 9 }
}

$repo = Split-Path -Parent $PSScriptRoot
$pgBin = 'C:\Program Files\PostgreSQL\16\bin'
$declarationPath = Join-Path $repo 'declarations\deployment\paper-rollout-1.json'
$privilegePath = Join-Path $repo 'declarations\deployment\paper-rollout-1-runtime-privileges.json'
$privilegePath17 = Join-Path $repo 'declarations\deployment\paper-hardening-1a-runtime-privileges.json'
$manifest17Path = Join-Path $repo 'declarations\deployment\paper-hardening-1a-manifest.json'
$privilegePath18 = Join-Path $repo 'declarations\deployment\paper-hardening-1b-runtime-privileges.json'
$manifest18Path = Join-Path $repo 'declarations\deployment\paper-hardening-1b-manifest.json'
$backupDir = 'C:\PostgreSQL\paper-16\backups'
$stateFile = Join-Path $repo 'artifacts\verify\paper-rollout-1-state.json'

# The fixed identity of the one authorised target. Constants, not parameters.
$PaperService = 'postgresql-x64-16-paper'
$PaperDataDir = 'C:\PostgreSQL\paper-16\data'
$PaperPort = 5433
$PaperDatabase = 'ai_investment_paper'
$ProductionService = 'postgresql-x64-16'
$ProductionPort = 5432
$ProductionDatabase = 'ai_investment'
$Migration15 = '20260918135130_DOM5BCorporateActionSecurityFk'
$Migration16 = '20261103075910_PaperPersistence1'
$Migration17 = '20261122131100_PaperHardening1A'
$Migration18 = '20261123152034_PaperHardening1B'
$Migration19 = '20261123203502_PaperRealReadiness1'
$Migration20 = '20261124045601_PaperReferenceData1'
$privilegePath20 = Join-Path $repo 'declarations/deployment/paper-reference-data-1-runtime-privileges.json'
$manifest20Path = Join-Path $repo 'declarations/deployment/paper-reference-data-1-manifest.json'
# PAPER-REAL-READINESS-DEPLOY-CLOSE: the named recovery anchors that -Step Retention never removes.
$backupProtectionPath = Join-Path $repo 'declarations/deployment/paper-backup-protection-1.json'
$privilegePath19 = Join-Path $repo 'declarations/deployment/paper-real-readiness-1-runtime-privileges.json'
$manifest19Path = Join-Path $repo 'declarations/deployment/paper-real-readiness-1-manifest.json'
$Mismatch = 'PAPER_ROLLOUT_TARGET_MISMATCH'
# PAPER-HARDENING-ROLLOUT-PLAN-1 build / schema matrix (verified from each commit's migrations and EfPaperSources): the newest
# build that requires exactly 16, exactly 16+17, and 16+17+18.
$Schema16Build = 'a075b89c5a73fd6d9d4c965dbddf2dbfaf98031e'
$Schema17Build = '10454efb3596b6d4721ac016825576b2813c7d36'
$Schema18Build = '0a17ad2b5152e7c4e9230f46cba1d754a40adfec'

function Parts([string] $cs) { $h = @{}; foreach ($kv in ($cs -split ';')) { if ($kv -match '^\s*([^=]+?)\s*=\s*(.*)$') { $h[$matches[1].ToLowerInvariant().Replace(' ', '')] = $matches[2].Trim() } }; $h }

function Refuse([string] $Reason) {
    Write-Host "REFUSED: $Mismatch ($Reason)"
    exit 10
}

function Invoke-Pg([string] $Tool, [hashtable] $C, [string[]] $Arguments, [switch] $ReadOnly, [string] $Database = '') {
    $start = New-Object System.Diagnostics.ProcessStartInfo (Join-Path $pgBin $Tool)
    $db = if ($Database) { $Database } else { $C['database'] }
    $connect = if ($Tool -eq 'psql.exe') { @('-h', $C['host'], '-p', $C['port'], '-U', $C['username'], '-d', $db, '-X', '-q', '-A', '-t', '-v', 'ON_ERROR_STOP=1') }
               else { @('--host', $C['host'], '--port', $C['port'], '--username', $C['username']) }
    foreach ($a in $connect + $Arguments) { $start.ArgumentList.Add($a) }
    $start.Environment['PGPASSWORD'] = $C['password']
    $start.Environment['PGCONNECT_TIMEOUT'] = '10'
    if ($ReadOnly) { $start.Environment['PGOPTIONS'] = '-c default_transaction_read_only=on' }
    $start.RedirectStandardError = $true; $start.RedirectStandardOutput = $true; $start.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($start)
    $errTask = $p.StandardError.ReadToEndAsync(); $out = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
    $err = $errTask.Result
    if ($C['password']) { $err = $err.Replace($C['password'], '***'); $out = $out.Replace($C['password'], '***') }
    [pscustomobject]@{ Ok = ($p.ExitCode -eq 0); Code = $p.ExitCode; Out = $out.Trim(); Err = $err.Trim() }
}

function Sql([hashtable] $C, [string] $Query, [switch] $ReadOnly, [string] $Database = '') {
    $r = Invoke-Pg 'psql.exe' $C @('-c', $Query) -ReadOnly:$ReadOnly -Database $Database
    if (-not $r.Ok) { throw "psql failed ($($r.Code)): $($r.Err)" }
    $r.Out
}

function Sha256File([string] $Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant() }
function Sha256Text([string] $Text) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Text))).ToLowerInvariant() }
function Normalised([string] $Relative) { [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Join-Path $repo $Relative))).Replace("`r`n", "`n") }

function Load-State { if (Test-Path -LiteralPath $stateFile) { Get-Content -Raw $stateFile | ConvertFrom-Json -AsHashtable } else { @{} } }
function Save-State([hashtable] $S) { $dir = Split-Path -Parent $stateFile; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }; $S | ConvertTo-Json -Depth 8 | Set-Content -Encoding utf8 $stateFile }

# ---- credentials (never printed) ---------------------------------------------------------------------------------
$migratorCs = if ($env:AIINV_PAPER_MIGRATION_DB) { $env:AIINV_PAPER_MIGRATION_DB } else { [Environment]::GetEnvironmentVariable('AIINV_PAPER_MIGRATION_DB', 'User') }
if ([string]::IsNullOrWhiteSpace($migratorCs)) { Refuse 'AIINV_PAPER_MIGRATION_DB is not set' }
$migrator = Parts $migratorCs

# ---- 1. the hard target guard: pure checks first, before any connection -----------------------------------------
# The shape of the target, decided from the connection's parts alone - before any file is read or connection opened.
function Assert-PaperTargetShape {
    $h = "$($migrator['host'])".ToLowerInvariant()
    $port = "$($migrator['port'])"
    $db = "$($migrator['database'])"
    if ($db -eq $ProductionDatabase) { Refuse 'the target database is ai_investment (Production)' }
    if ($port -eq "$ProductionPort") { Refuse 'the target port is 5432 (Production)' }
    if ($h -notin @('127.0.0.1', 'localhost', '::1', '[::1]')) { Refuse "the target host is not loopback" }
    if ($port -ne "$PaperPort") { Refuse "the target port is not $PaperPort" }
    if ($db -ne $PaperDatabase) { Refuse "the target database is not $PaperDatabase" }
    if ($migrator['username'] -ne 'paper_migrator') { Refuse 'the migration credential is not paper_migrator' }
}
Assert-PaperTargetShape

function Assert-PaperRolloutTarget {
    Assert-PaperTargetShape

    $declaration = Get-Content -Raw $declarationPath | ConvertFrom-Json
    if ($declaration.EnvironmentClass -ne 'ControlledPaperEnvironment' -or $declaration.Production -ne $false -or $declaration.Port -ne $PaperPort -or $declaration.DatabaseLogicalName -ne $PaperDatabase -or $declaration.Service -ne $PaperService) {
        Refuse 'the rollout declaration does not name the approved ControlledPaperEnvironment'
    }

    # Windows service identity and data directory.
    $svc = Get-CimInstance Win32_Service -Filter "Name='$PaperService'"
    if ($null -eq $svc -or $svc.State -ne 'Running' -or $svc.PathName -notmatch [regex]::Escape($PaperDataDir)) { Refuse "service $PaperService is not running on $PaperDataDir" }
    $prodSvc = Get-CimInstance Win32_Service -Filter "Name='$ProductionService'"
    if ($null -ne $prodSvc -and $prodSvc.PathName -match [regex]::Escape($PaperDataDir)) { Refuse 'the Production service points at the paper data directory' }

    # Loopback-only listener owned by the paper service's postmaster.
    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $PaperPort -ErrorAction SilentlyContinue)
    if ($listeners.Count -eq 0 -or @($listeners | Where-Object { $_.LocalAddress -notin @('127.0.0.1', '::1') }).Count -gt 0) { Refuse "port $PaperPort is not loopback-only" }
    foreach ($pid_ in ($listeners | ForEach-Object OwningProcess | Sort-Object -Unique)) {
        $cmd = (Get-CimInstance Win32_Process -Filter "ProcessId=$pid_").CommandLine
        if ($cmd -notmatch [regex]::Escape('C:/PostgreSQL/paper-16/data') -and $cmd -notmatch [regex]::Escape($PaperDataDir)) { Refuse "port $PaperPort is owned by a process that is not the paper cluster" }
    }

    # The server's own answer, and the cluster identity against the declared one and against Production's.
    $who = Sql $migrator "select current_database()||'|'||current_user||'|'||inet_server_port()||'|'||(select system_identifier from pg_control_system())" -ReadOnly
    $w = $who -split '\|'
    if ($w[0] -ne $PaperDatabase -or $w[1] -ne 'paper_migrator' -or $w[2] -ne "$PaperPort") { Refuse 'the server does not identify as ai_investment_paper / paper_migrator / 5433' }
    if ($w[3] -ne "$($declaration.ClusterSystemIdentifier)") { Refuse 'the cluster system identifier is not the declared paper cluster' }
    $prodId = Sql $script:prod "select system_identifier||'|'||inet_server_port() from pg_control_system()" -ReadOnly -Database 'postgres'
    if (($prodId -split '\|')[0] -eq $w[3]) { Refuse 'the target cluster is the Production cluster' }

    Write-Host "GUARD PASS  ControlledPaperEnvironment  service=$PaperService  127.0.0.1:$PaperPort/$PaperDatabase  user=paper_migrator  cluster=$($w[3])  production-cluster=$(($prodId -split '\|')[0]):$(($prodId -split '\|')[1])"
}

# Production read-only identity (AIINV_TEST_POSTGRES, read-only sessions only).
. (Join-Path $repo 'scripts\verify.local.ps1') *> $null
$prod = Parts $env:AIINV_TEST_POSTGRES
if ($prod['port'] -ne "$ProductionPort") { Refuse 'AIINV_TEST_POSTGRES is not the 5432 cluster; the Production comparison cannot be made' }

function Get-Runtime { $id = (Select-String -Path (Join-Path $repo 'src\AI.Investment.Api\AI.Investment.Api.csproj') -Pattern '<UserSecretsId>(.*)</UserSecretsId>').Matches.Groups[1].Value
    Parts ((Get-Content (Join-Path $env:APPDATA "Microsoft\UserSecrets\$id\secrets.json") -Raw | ConvertFrom-Json -AsHashtable)['PaperEnvironment:DatabaseConnection']) }
function Get-Admin { @{ host = '127.0.0.1'; port = "$PaperPort"; username = 'paper_admin'; database = 'postgres'; password = [Net.NetworkCredential]::new('', (Get-Content 'C:\PostgreSQL\paper-16\credentials\paper_admin.dpapi' | ConvertTo-SecureString)).Password } }

# ---- measurements --------------------------------------------------------------------------------------------------
$FingerprintSql = @"
select 'C|'||c.table_name||'|'||c.column_name||'|'||c.data_type||'|'||coalesce(c.character_maximum_length::text,'')||'|'||coalesce(c.numeric_precision::text,'')||'|'||coalesce(c.numeric_scale::text,'')||'|'||c.is_nullable||'|'||coalesce(c.column_default,'')
from information_schema.columns c join information_schema.tables t on t.table_schema=c.table_schema and t.table_name=c.table_name and t.table_type='BASE TABLE' where c.table_schema='public'
union all
select 'K|'||tc.table_name||'|'||tc.constraint_type||'|'||tc.constraint_name||'|'||coalesce((select string_agg(k.column_name, ',' order by k.ordinal_position) from information_schema.key_column_usage k where k.constraint_schema=tc.constraint_schema and k.constraint_name=tc.constraint_name and k.table_name=tc.table_name),'')
from information_schema.table_constraints tc where tc.table_schema='public' and not (tc.constraint_type='CHECK' and tc.constraint_name like '%_not_null')
union all
select 'X|'||conrelid::regclass::text||'|'||conname||'|'||pg_get_constraintdef(oid) from pg_constraint where connamespace='public'::regnamespace and contype in ('c','f')
union all
select 'I|'||tablename||'|'||indexname||'|'||indexdef from pg_indexes where schemaname='public'
union all
select 'T|'||table_name from information_schema.tables where table_schema='public' and table_type='BASE TABLE'
"@

# Privilege-independent: columns, constraints (with definitions), indexes, tables. No ACL enters it.
# PostgreSQL deparses an IN-list check or partial-index predicate created by DDL as ((ARRAY['a'::character varying, ...])::text[]),
# and the same expression after a dump/restore round trip as ARRAY[('a'::character varying)::text, ...]: one meaning, two texts.
# The normalised digest maps both to (ARRAY['a'::character varying, ...]); a restore is schema-equal when the strict digests are
# equal, or the normalised ones are (the restore check reports how many lines differed only by that deparse form).
function Normalize-Deparse([string] $Line) {
    $x = [regex]::Replace($Line, "\('((?:[^']|'')*)'::character varying\)::text", "'`$1'::character varying")
    [regex]::Replace($x, '\(\(ARRAY\[([^\]]*)\]\)::text\[\]\)', '(ARRAY[$1])')
}

function Get-SchemaFingerprint([hashtable] $C, [string] $Database = '') {
    $lines = [string[]]@((Sql $C $FingerprintSql -ReadOnly -Database $Database) -split "`n" | ForEach-Object { $_.TrimEnd("`r") } | Where-Object { $_ -ne '' })
    [Array]::Sort($lines, [StringComparer]::Ordinal)
    $normalised = [string[]]@($lines | ForEach-Object { Normalize-Deparse $_ }); [Array]::Sort($normalised, [StringComparer]::Ordinal)
    @{ Lines = $lines.Count; Sha256 = (Sha256Text ($lines -join "`n")); Normalised = (Sha256Text ($normalised -join "`n")); DeparseVariant = @($lines | Where-Object { (Normalize-Deparse $_) -cne $_ }).Count }
}

function Get-Census([hashtable] $C, [string] $Database = '') {
    $tables = @((Sql $C "select table_name from information_schema.tables where table_schema='public' and table_type='BASE TABLE' order by 1" -ReadOnly -Database $Database) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $counts = [ordered]@{}
    if ($tables.Count -gt 0) {
        $q = ($tables | ForEach-Object { "select '$_'||'='||count(*) from public.""$_""" }) -join ' union all '
        foreach ($line in ((Sql $C $q -ReadOnly -Database $Database) -split "`n")) { $kv = $line.Trim() -split '='; if ($kv.Count -eq 2) { $counts[$kv[0]] = [long]$kv[1] } }
    }
    $sorted = [string[]]@($counts.Keys | ForEach-Object { "$_=$($counts[$_])" }); [Array]::Sort($sorted, [StringComparer]::Ordinal)
    $migrations = if ($counts.Contains('__EFMigrationsHistory')) { [int](Sql $C 'select count(*) from "__EFMigrationsHistory"' -ReadOnly -Database $Database) } else { 0 }
    $last = if ($migrations -gt 0) { Sql $C 'select max("MigrationId") from "__EFMigrationsHistory"' -ReadOnly -Database $Database } else { '' }
    @{ Tables = $tables.Count; Migrations = $migrations; LastMigration = $last; Rows = $counts; CensusSha256 = (Sha256Text ($sorted -join "`n")); TotalRows = ($counts.Values | Measure-Object -Sum).Sum }
}

$PaperTables = @('paper_accounts', 'paper_orders', 'paper_order_transitions', 'paper_fills', 'paper_audit_entries', 'paper_reconciliation_items', 'risk_assessments', 'risk_limit_results')

function Get-PaperActivity([hashtable] $C, [string] $Database = '') {
    $present = @((Sql $C "select table_name from information_schema.tables where table_schema='public' and table_name = any(array['$($PaperTables -join "','")'])" -ReadOnly -Database $Database) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $parts = @($present | ForEach-Object { "(select count(*) from public.""$_"")" })
    $hasPaperCols = [int](Sql $C "select count(*) from information_schema.columns where table_schema='public' and table_name='position_events' and column_name='paper_account_id'" -ReadOnly -Database $Database)
    $parts += "(select count(*) from public.position_events)"; $parts += "(select count(*) from public.ledger_entries)"
    if ($hasPaperCols -eq 1) { $parts += "(select count(*) from public.position_events where paper_account_id is not null or security_id is not null)"; $parts += "(select count(*) from public.ledger_entries where paper_account_id is not null)" }
    [long](Sql $C ("select " + ($parts -join ' + ')) -ReadOnly -Database $Database)
}

# A copy of a credential aimed at Production, used only by probes that must FAIL to connect.
function Retarget([hashtable] $C) { $x = @{} + $C; $x['port'] = "$ProductionPort"; $x['database'] = $ProductionDatabase; $x }

# paper_runtime's grants, generated from the declaration only. Revokes first, so the result is exactly the declaration.
function New-GrantSql($policy) {
    $sb = [Text.StringBuilder]::new()
    [void]$sb.AppendLine('BEGIN;')
    # No future table may reach the runtime automatically: the creation-time defaults are removed.
    [void]$sb.AppendLine('ALTER DEFAULT PRIVILEGES FOR ROLE paper_migrator IN SCHEMA public REVOKE ALL ON TABLES FROM paper_runtime;')
    [void]$sb.AppendLine('ALTER DEFAULT PRIVILEGES FOR ROLE paper_migrator IN SCHEMA public REVOKE ALL ON SEQUENCES FROM paper_runtime;')
    [void]$sb.AppendLine('ALTER DEFAULT PRIVILEGES FOR ROLE paper_migrator REVOKE ALL ON TABLES FROM paper_runtime;')
    [void]$sb.AppendLine('ALTER DEFAULT PRIVILEGES FOR ROLE paper_migrator REVOKE ALL ON SEQUENCES FROM paper_runtime;')
    [void]$sb.AppendLine('REVOKE ALL ON ALL TABLES IN SCHEMA public FROM paper_runtime;')
    [void]$sb.AppendLine('REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM paper_runtime;')
    [void]$sb.AppendLine('REVOKE ALL ON SCHEMA public FROM paper_runtime;')
    [void]$sb.AppendLine('GRANT USAGE ON SCHEMA public TO paper_runtime;')
    foreach ($t in $policy.Tables) {
        $table = '"' + $t.Table + '"'
        $whole = @(); if ($t.Select) { $whole += 'SELECT' }; if ($t.Insert) { $whole += 'INSERT' }
        if ($whole.Count) { [void]$sb.AppendLine("GRANT $($whole -join ', ') ON public.$table TO paper_runtime;") }
        if (@($t.UpdateColumns).Count) { [void]$sb.AppendLine("GRANT UPDATE ($((@($t.UpdateColumns) | ForEach-Object { '"' + $_ + '"' }) -join ', ')) ON public.$table TO paper_runtime;") }
    }
    foreach ($s in @($policy.Sequences)) { if ($s) { [void]$sb.AppendLine("GRANT $($s.Privileges -join ', ') ON SEQUENCE public.""$($s.Sequence)"" TO paper_runtime;") } }
    [void]$sb.AppendLine('COMMIT;')
    $grantSql = $sb.ToString().Replace("`r`n", "`n")
    $grantSql
}

# One application lifecycle of a gated harness test, in its own process, with OS-level sampling of its TCP peers.
function Invoke-HarnessLifecycle([string] $Filter, [hashtable] $Extra, [string] $Tag, [string] $Project = 'tests\AI.Investment.Api.Tests\AI.Investment.Api.Tests.csproj', [scriptblock] $Sampler = $null) {
    $runtime = Retarget-Database (Get-Runtime) $Database
    $rolloutDeclaration = Get-Content -Raw $declarationPath | ConvertFrom-Json
    $dir = Join-Path $repo 'artifacts\verify\paper-enablement-1'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
    $checkpoint = Join-Path $dir "$Database-checkpoint"
    $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
    foreach ($a in @('test', (Join-Path $repo $Project), '-c', 'Release', '--no-build', '--nologo', '--filter', $Filter, '--logger', 'console;verbosity=detailed')) { $start.ArgumentList.Add($a) }
    $start.Environment['AIINV_PAPER_SCENARIO_DB'] = "Host=127.0.0.1;Port=$PaperPort;Database=$Database;Username=$($runtime['username']);Password=$($runtime['password']);Pooling=false"
    $start.Environment['AIINV_PAPER_SOAK_DB'] = "Host=127.0.0.1;Port=$PaperPort;Database=$Database;Username=$($runtime['username']);Password=$($runtime['password'])"
    $start.Environment['AIINV_PAPER_SCENARIO_PHASE'] = "$Phase"
    foreach ($k in $Extra.Keys) { $start.Environment[$k] = $Extra[$k] }
    $start.Environment['AIINV_PAPER_SCENARIO_CHECKPOINT'] = $checkpoint
    $start.Environment['AIINV_PAPER_SCENARIO_CLUSTER'] = "$($rolloutDeclaration.ClusterSystemIdentifier)"
    foreach ($k in @('AIINV_TEST_POSTGRES', 'AIINV_DESIGNTIME_DB', 'AIINV_PAPER_MIGRATION_DB', 'AIINV_KILL_SWITCH', 'Database__ConnectionString', 'Providers__Eodhd__ApiKey', 'EODHD_API_TOKEN')) { $start.Environment.Remove($k) | Out-Null }
    $start.Environment['Providers__Eodhd__Enabled'] = 'false'; $start.Environment['Providers__SecEdgar__Enabled'] = 'false'
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
    $before = Get-PaperContent $migrator -Database $Database
    $t0 = [DateTime]::UtcNow
    $proc = [System.Diagnostics.Process]::Start($start)
    $outTask = $proc.StandardOutput.ReadToEndAsync(); $errTask = $proc.StandardError.ReadToEndAsync()
    # OS-level: every TCP peer of the test process tree, sampled while it runs.
    $peers = [System.Collections.Generic.HashSet[string]]::new(); $samples = 0
    while (-not $proc.HasExited) {
        $ids = Get-Descendants $proc.Id
        foreach ($c in @(Get-NetTCPConnection -OwningProcess $ids -ErrorAction SilentlyContinue | Where-Object { $_.RemotePort -ne 0 })) { [void]$peers.Add("$($c.RemoteAddress):$($c.RemotePort)") }
        $samples++
        if ($Sampler) { & $Sampler }
        Start-Sleep -Milliseconds 250
    }
    $proc.WaitForExit(); $t1 = [DateTime]::UtcNow
    $out = ($outTask.Result + "`n" + $errTask.Result).Replace($runtime['password'], '***')
    $runtime = $null
    [IO.File]::WriteAllText((Join-Path $dir "$Database-$Tag.log"), $out)
    $after = Get-PaperContent $migrator -Database $Database
    $productionPeers = @($peers | Where-Object { $_ -match ':5432$' })
    $externalPeers = @($peers | Where-Object { $_ -notmatch '^(127\.0\.0\.1|::1|\[::1\]):' })
    $summary = (($out -split "`n" | Where-Object { $_ -match '^\s*(Total tests|Passed|Failed|Skipped):' } | ForEach-Object { $_.Trim() }) -join ' ').Trim()
    Write-Host ("{5,-11} {0} phase {1}  exit={2}  ran_ms={3:N0}  {4}" -f $Database, $Phase, $proc.ExitCode, ($t1 - $t0).TotalMilliseconds, $summary, $Tag)
    ($out -split "`n" | Where-Object { $_ -match '^\s*P\d |checkpoint P\d|loaded:|sell:|precision ' }) | ForEach-Object { Write-Host ("  " + $_.Trim()) }
    Write-Host "PEERS       samples=$samples  distinct=$($peers.Count)  5432=$($productionPeers.Count)  non-loopback=$($externalPeers.Count)  [$(@($peers | Sort-Object) -join ', ')]"
    Write-Host "CONTENT     before=$($before.Sha256)  after=$($after.Sha256)"
    $state["$($Tag)_$($Database)"] = @{ Exit = $proc.ExitCode; Peers = @($peers); ProductionPeers = $productionPeers.Count; ExternalPeers = $externalPeers.Count; Samples = $samples; Content = $after.Sha256 }
    Save-State $state
    if ($proc.ExitCode -ne 0 -or $out -notmatch '(?m)^\s*Passed:\s+1\s*$' -or $out -match '(?m)^\s*(Failed|Skipped):\s+[1-9]') { Write-Host 'FAILED: the lifecycle did not pass.'; exit 90 }
    if ($productionPeers.Count -gt 0 -or $externalPeers.Count -gt 0) { Write-Host 'STOP RED: the paper process tree reached a non-paper peer.'; exit 91 }
}

function New-DisposableName { 'ai_investment_penv1_' + [Guid]::NewGuid().ToString('N').Substring(0, 12) + '_disposable' }

$DisposablePattern = '^ai_investment_penv1_[0-9a-f]{12}_disposable$'

# PAPER-ENABLEMENT-1: an order-independent digest of everything paper - the eight paper tables, the ledger and the
# position events - row by row. Equal digests mean equal orders, fills, cash, positions, risk and reconciliation.
$ContentTables = @('paper_accounts', 'paper_orders', 'paper_order_transitions', 'paper_fills', 'paper_audit_entries', 'paper_reconciliation_items', 'risk_assessments', 'risk_limit_results', 'ledger_entries', 'position_events')
function Get-PaperContent([hashtable] $C, [string] $Database = '') {
    $q = ($ContentTables | ForEach-Object { "select '$_'||'='||count(*)||':'||md5(coalesce(string_agg(t::text, E'\n' order by t::text), '')) from public.""$_"" t" }) -join ' union all '
    $lines = [string[]]@((Sql $C $q -ReadOnly -Database $Database) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    [Array]::Sort($lines, [StringComparer]::Ordinal)
    @{ Sha256 = (Sha256Text ($lines -join "`n")); Tables = $lines }
}

# A copy of the runtime credential aimed at another database on the same guarded cluster.
function Retarget-Database([hashtable] $C, [string] $Name) { if ($Name -ne $PaperDatabase -and $Name -notmatch $DisposablePattern) { Refuse "database $Name" }; $x = @{} + $C; $x['database'] = $Name; $x }

function Grant-Disposable([string] $Name, [string] $PolicyPath = $privilegePath) {
    if ($Name -notmatch $DisposablePattern) { Refuse "not a disposable database: $Name" }
    $policy = Get-Content -Raw $PolicyPath | ConvertFrom-Json
    $grantFile = Join-Path $repo 'artifacts\verify\paper-enablement-1-grants-disposable.sql'
    [IO.File]::WriteAllText($grantFile, (New-GrantSql $policy))
    $g = Invoke-Pg 'psql.exe' $migrator @('-f', $grantFile) -Database $Name
    if (-not $g.Ok) { throw "grants failed: $($g.Err)" }
}


# PAPER-HARDENING-1A: a disposable copy of a restore-verified backup (policy-1 grants, as deployed at 16), optionally taken to
# migration 17 with the REVIEWED script and policy-2 grants. Only ever a disposable name on the guarded paper cluster.
function Get-Manifest17 {
    $m = Get-Content -Raw $manifest17Path | ConvertFrom-Json
    $known17 = ($m.Classification -eq 'CREATED_NOT_DEPLOYED' -and $m.Migration17AppliedToRealPaper -eq $false) -or ($m.Classification -eq 'DEPLOYED_REAL_PAPER' -and $m.Migration17AppliedToRealPaper -eq $true)
    if ($m.Migration.MigrationId -ne $Migration17 -or -not $known17 -or $m.Migration17AppliedToProduction -ne $false -or $m.ProductionApplyAuthorized -ne $false) { Write-Host 'STOP: the migration 17 manifest does not declare migration 17 as created-not-deployed or deployed to real Paper only.'; exit 120 }
    foreach ($s in @($m.ReviewedScripts.Up, $m.ReviewedScripts.Down, $m.RuntimePrivilegePolicy)) { if ((Sha256Text (Normalised $s.Path)) -ne $s.Sha256) { Write-Host "STOP: $($s.Path) does not match its reviewed digest."; exit 121 } }
    $m
}

function New-Disposable17([string] $From, [switch] $Apply17) {
    $entry = $state.Values | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('File') -and $_['File'] -eq $From } | Select-Object -First 1
    if ($null -eq $entry -or -not $entry['RestoreVerified'] -or (Sha256File $From) -ne $entry['Sha256']) { Write-Host 'STOP: -File must be a restore-verified backup recorded by this script, unchanged.'; exit 122 }
    $admin = Get-Admin
    $name = New-DisposableName
    if ($name -notmatch $DisposablePattern) { throw 'refused: not a disposable name' }
    Sql $admin "create database ""$name"" owner paper_migrator" | Out-Null
    Sql $admin "revoke all on database ""$name"" from public; grant connect on database ""$name"" to paper_runtime" | Out-Null
    $admin = $null
    $r = Invoke-Pg 'pg_restore.exe' $migrator @('--no-owner', '--no-privileges', '--exit-on-error', '--dbname', $name, $From)
    if (-not $r.Ok) { Write-Host "FAILED: pg_restore: $($r.Err)"; exit 123 }
    Grant-Disposable $name
    if ($Apply17) { Invoke-Apply17 $name | Out-Null }
    $name
}

function Invoke-Apply17([string] $Name) {
    if ($Name -notmatch $DisposablePattern) { Refuse "migration 17 is applied to a disposable copy only in this stage, never $Name" }
    $m = Get-Manifest17
    $t0 = [DateTime]::UtcNow
    $r = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Up.Path)) -Database $Name
    $t1 = [DateTime]::UtcNow
    if (-not $r.Ok) { Write-Host "FAILED: 16 -> 17: $($r.Err)"; exit 124 }
    Grant-Disposable $Name $privilegePath17
    [int]($t1 - $t0).TotalMilliseconds
}

# PAPER-HARDENING-1B: migration 18 by its REVIEWED script, then policy-3 grants - on a disposable copy only.
# PAPER-REAL-READINESS-1: migration 19's manifest - created, applied to disposable copies only - with its reviewed digests.
function Get-Manifest19 {
    $m = Get-Content -Raw $manifest19Path | ConvertFrom-Json
    $known19 = ($m.Classification -eq 'CREATED_NOT_DEPLOYED' -and $m.Migration19AppliedToRealPaper -eq $false) -or ($m.Classification -eq 'DEPLOYED_REAL_PAPER' -and $m.Migration19AppliedToRealPaper -eq $true -and $m.Rollback.RollbackAllowed -eq $false)
    if ($m.Migration.MigrationId -ne $Migration19 -or $m.Migration.PreviousMigrationId -ne $Migration18 -or -not $known19 -or $m.Migration19AppliedToProduction -ne $false -or $m.ProductionApplyAuthorized -ne $false -or $m.RealPaperApplyAuthorized -ne $false) { Write-Host 'STOP: the migration 19 manifest does not declare migration 19 after 18 as created-not-deployed or deployed to real Paper only (rollback refused).'; exit 135 }
    foreach ($s in @($m.ReviewedScripts.Up, $m.ReviewedScripts.Down, $m.RuntimePrivilegePolicy)) { if ((Sha256Text (Normalised $s.Path)) -ne $s.Sha256) { Write-Host "STOP: $($s.Path) does not match its reviewed digest."; exit 136 } }
    $m
}

# PAPER-REAL-READINESS-1: one phase of the gated migration-19 rehearsal, in its own process, against two disposable copies.
function Invoke-Rehearse19([string] $Phase, [string] $A, [string] $B, [string] $Record, $Manifest) {
    if ($A -notmatch $DisposablePattern -or $B -notmatch $DisposablePattern) { Refuse 'the migration-19 rehearsal runs on disposable copies only' }
    $rt = Get-Runtime
    $envT = @{
        AIINV_PAPER_R19_PHASE = $Phase
        AIINV_PAPER_R19_RUNTIME_DB = "Host=127.0.0.1;Port=$PaperPort;Database=$A;Username=$($rt['username']);Password=$($rt['password']);Pooling=false"
        AIINV_PAPER_R19_OPERATOR_DB = "Host=127.0.0.1;Port=$PaperPort;Database=$A;Username=$($migrator['username']);Password=$($migrator['password']);Pooling=false"
        AIINV_PAPER_R19_CLEAN_DB = "Host=127.0.0.1;Port=$PaperPort;Database=$B;Username=$($migrator['username']);Password=$($migrator['password']);Pooling=false"
        AIINV_PAPER_R19_RECORD = $Record
        AIINV_PAPER_R19_DOWN_SQL = (Join-Path $repo $Manifest.ReviewedScripts.Down.Path)
    }
    Invoke-GatedTests 'FullyQualifiedName~PaperRealReadinessRehearsalTests.Migration_nineteen_rehearsal' $envT "r19-$Phase" @($rt['password'], $migrator['password']) 'artifacts/verify/paper-real-readiness-1'
    $rt = $null
}

# PAPER-REAL-READINESS-DEPLOY-PLAN-1: migration 20's manifest - created, applied to disposable copies only.
function Get-Manifest20 {
    $m = Get-Content -Raw $manifest20Path | ConvertFrom-Json
    $known20 = ($m.Classification -eq 'CREATED_NOT_DEPLOYED' -and $m.Migration20AppliedToRealPaper -eq $false) -or ($m.Classification -eq 'DEPLOYED_REAL_PAPER' -and $m.Migration20AppliedToRealPaper -eq $true -and $m.Rollback.RollbackAllowed -eq $false)
    if ($m.Migration.MigrationId -ne $Migration20 -or $m.Migration.PreviousMigrationId -ne $Migration19 -or -not $known20 -or $m.Migration20AppliedToProduction -ne $false -or $m.ProductionApplyAuthorized -ne $false -or $m.RealPaperApplyAuthorized -ne $false) { Write-Host 'STOP: the migration 20 manifest does not declare migration 20 after 19 as created-not-deployed or deployed to real Paper only (rollback refused).'; exit 138 }
    foreach ($s in @($m.ReviewedScripts.Up, $m.ReviewedScripts.Down, $m.RuntimePrivilegePolicy)) { if ((Sha256Text (Normalised $s.Path)) -ne $s.Sha256) { Write-Host "STOP: $($s.Path) does not match its reviewed digest."; exit 139 } }
    $m
}

# The read-only Production session the Security Master export uses: database ai_investment, default_transaction_read_only on.
function Get-ProductionReadOnly {
    "Host=$($prod['host']);Port=$ProductionPort;Database=$ProductionDatabase;Username=$($prod['username']);Password=$($prod['password']);Options=-c default_transaction_read_only=on;Pooling=false"
}

# One phase of the gated readiness-deploy rehearsal or operator action (PaperReadinessDeployRehearsalTests), in its own process.
function Invoke-ReadinessDeploy([string] $Phase, [hashtable] $Extra, [string] $Tag = '', [string] $LogDir = 'artifacts/verify/paper-real-readiness-deploy-plan-1') {
    $rt = Get-Runtime
    $envT = @{ AIINV_PAPER_RD_PHASE = $Phase }
    foreach ($k in $Extra.Keys) { $envT[$k] = $Extra[$k] }
    if (-not $Tag) { $Tag = "rd-$Phase" }
    Invoke-GatedTests 'FullyQualifiedName~PaperReadinessDeployRehearsalTests.Readiness_deploy_rehearsal' $envT $Tag @($rt['password'], $migrator['password'], $prod['password']) $LogDir
    $rt = $null
}

# PAPER-REAL-READINESS-DEPLOY-1: the read-only verification of $Name; both sessions are READ-ONLY on the server.
$readinessDeployLog = 'artifacts/verify/paper-real-readiness-deploy-1'
$readinessDeployDir = Join-Path $repo $readinessDeployLog
function Invoke-ReadinessVerify([string] $Name, [int] $Expected, [string] $Record, [string] $Snap) {
    if (-not (Test-Path $readinessDeployDir)) { New-Item -ItemType Directory -Force $readinessDeployDir | Out-Null }
    $ro = ';Options=-c default_transaction_read_only=on'
    $envV = @{ AIINV_PAPER_RD_RUNTIME_DB = (Get-PaperCs $Name 'paper_runtime') + $ro; AIINV_PAPER_RD_OPERATOR_DB = (Get-PaperCs $Name 'paper_migrator') + $ro
        AIINV_PAPER_RD_EXPECTED_MIGRATIONS = "$Expected"; AIINV_PAPER_RD_RECORD = $Record; AIINV_PAPER_RD_RECORD_MODE = $(if ($Expected -eq 18) { 'write' } else { 'compare' }) }
    if ($Snap) { $envV['AIINV_PAPER_RD_SNAPSHOT'] = $Snap }
    Invoke-ReadinessDeploy 'verify' $envV "rd-verify-$Expected-$Name" $readinessDeployLog
}

function Get-PaperCs([string] $Name, [string] $Role) {
    $c = if ($Role -eq 'paper_runtime') { Get-Runtime } else { $migrator }
    "Host=127.0.0.1;Port=$PaperPort;Database=$Name;Username=$($c['username']);Password=$($c['password']);Pooling=false"
}

# Applies one reviewed migration script to the target (real only after the guard, the approval and the quiesce) and its grants.
function Invoke-ReviewedApply([string] $Name, $Manifest, [string] $From, [string] $To, [int] $Expected, [string] $Policy) {
    Assert-ReviewedScript $From $To $Manifest.ReviewedScripts.Up
    $c = Get-Census $migrator -Database $Name
    if ($c.Migrations -eq $Expected -and $c.LastMigration -eq $To) { Write-Host "ALREADY     $To is applied to $Name; nothing applied"; return }
    if ($c.LastMigration -ne $From) { Write-Host "STOP: $Name is at $($c.Migrations) ($($c.LastMigration)), not $From."; exit 166 }
    $t0 = [DateTime]::UtcNow
    $r = Invoke-Pg 'psql.exe' $migrator @('-v', 'ON_ERROR_STOP=1', '-f', (Join-Path $repo $Manifest.ReviewedScripts.Up.Path)) -Database $Name
    if (-not $r.Ok) { Write-Host "FAILED: $From -> $To on $($Name): $($r.Err)"; exit 167 }
    Write-Host ("APPLIED     {0} -> {1} on {2} in {3:N0} ms" -f $From, $To, $Name, ([DateTime]::UtcNow - $t0).TotalMilliseconds)
    Grant-Target $Name $Policy
}

function Get-Manifest18 {
    $m = Get-Content -Raw $manifest18Path | ConvertFrom-Json
    $known18 = ($m.Classification -eq 'CREATED_NOT_DEPLOYED' -and $m.Migration18AppliedToRealPaper -eq $false) -or ($m.Classification -eq 'DEPLOYED_REAL_PAPER' -and $m.Migration18AppliedToRealPaper -eq $true -and $m.Rollback.RollbackAllowed -eq $false)
    if ($m.Migration.MigrationId -ne $Migration18 -or $m.Migration.PreviousMigrationId -ne $Migration17 -or -not $known18 -or $m.Migration18AppliedToProduction -ne $false -or $m.ProductionApplyAuthorized -ne $false) { Write-Host 'STOP: the migration 18 manifest does not declare migration 18 after 17 as created-not-deployed or deployed to real Paper only (rollback refused).'; exit 130 }
    foreach ($s in @($m.ReviewedScripts.Up, $m.ReviewedScripts.Down, $m.RuntimePrivilegePolicy)) { if ((Sha256Text (Normalised $s.Path)) -ne $s.Sha256) { Write-Host "STOP: $($s.Path) does not match its reviewed digest."; exit 131 } }
    $m
}

function Invoke-Apply18([string] $Name) {
    if ($Name -notmatch $DisposablePattern) { Refuse "migration 18 is applied to a disposable copy only in this stage, never $Name" }
    $m = Get-Manifest18
    $t0 = [DateTime]::UtcNow
    $r = Invoke-Pg 'psql.exe' $migrator @('-v', 'ON_ERROR_STOP=1', '-f', (Join-Path $repo $m.ReviewedScripts.Up.Path)) -Database $Name
    $t1 = [DateTime]::UtcNow
    if (-not $r.Ok) { Write-Host "FAILED: 17 -> 18: $($r.Err)"; exit 132 }
    Grant-Disposable $Name $privilegePath18
    [int]($t1 - $t0).TotalMilliseconds
}

# The header columns migrations 16 and 17 have, per account: what 18 must leave exactly as it was.
function Get-AccountDigests([string] $Name) { Sql $migrator "select string_agg(account_id||'='||currency||'/'||state||'/'||reconciliation_required||'/'||sequence||'/'||ledger_entry_count||'/'||state_digest||'/'||audit_digest, ';' order by account_id) from paper_accounts" -ReadOnly -Database $Name }

# PAPER-HARDENING-1B: the paper content with paper_accounts compared by its migration-16/17 columns (Get-AccountDigests) -
# migration 18 adds nullable/defaulted columns, so a whole-row text of paper_accounts differs by construction; every other
# table is compared row for row exactly as Get-PaperContent does.
function Get-EconomicContent([string] $Name) {
    $tables = @((Get-PaperContent $migrator -Database $Name).Tables | Where-Object { $_ -notlike 'paper_accounts=*' })
    Sha256Text (($tables -join "`n") + "`n" + (Get-AccountDigests $Name))
}

function Drop-Disposable([string] $Name) {
    if ($Name -match $DisposablePattern) { $admin = Get-Admin; Sql $admin "drop database if exists ""$Name"" with (force)" | Out-Null; $admin = $null; Write-Host "DROPPED     $Name (disposable only)" }
}

# A gated test class run in its own process with the given environment; its output (credentials masked) is kept.
# SECURITY-REMEDIATION-AND-ICF-VERIFICATION-CLOSE: evidence logs are never overwritten. The first run of a tag writes
# "<tag>.log"; any later run writes "<tag>-<UTC stamp>.log". CreateNew makes the refusal atomic (incident 2026-12-05:
# a re-run overwrote DEPLOY-1's rd-verify-20-ai_investment_paper.log).
function Write-EvidenceLog([string] $Dir, [string] $Tag, [string] $Text) {
    $path = Join-Path $Dir "$Tag.log"
    if (Test-Path -LiteralPath $path) { $path = Join-Path $Dir ("{0}-{1}.log" -f $Tag, [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ')) }
    $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try { $bytes = [Text.Encoding]::UTF8.GetBytes($Text); $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    Write-Host "LOG         $(Split-Path -Leaf $path)"
}
function Invoke-GatedTests([string] $Filter, [hashtable] $Environment, [string] $Tag, [string[]] $Secrets, [string] $LogDir = 'artifacts\verify\paper-hardening-1a') {
    $dir = Join-Path $repo $LogDir; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
    $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
    foreach ($a in @('test', (Join-Path $repo 'tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj'), '-c', 'Release', '--no-build', '--nologo', '--filter', $Filter, '--logger', 'console;verbosity=detailed')) { $start.ArgumentList.Add($a) }
    foreach ($k in @('AIINV_TEST_POSTGRES', 'AIINV_DESIGNTIME_DB', 'AIINV_PAPER_MIGRATION_DB', 'Database__ConnectionString', 'Providers__Eodhd__ApiKey', 'EODHD_API_TOKEN')) { $start.Environment.Remove($k) | Out-Null }
    foreach ($k in $Environment.Keys) { $start.Environment[$k] = $Environment[$k] }
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($start)
    $errTask = $p.StandardError.ReadToEndAsync(); $out = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
    $out = $out + "`n" + $errTask.Result
    foreach ($s in $Secrets) { if ($s) { $out = $out.Replace($s, '***') } }
    Write-EvidenceLog $dir $Tag $out
    $summary = (($out -split "`n" | Where-Object { $_ -match '^\s*(Total tests|Passed|Failed|Skipped):' } | ForEach-Object { $_.Trim() }) -join ' ').Trim()
    Write-Host ("TESTS       {0,-14} exit={1}  {2}" -f $Tag, $p.ExitCode, $summary)
    if ($p.ExitCode -ne 0 -or $out -match '(?m)^\s*(Failed|Skipped):\s+[1-9]' -or $out -notmatch '(?m)^\s*Passed:\s+[1-9]') { Write-Host "FAILED: $Tag did not pass in full."; exit 125 }
}
function Get-Descendants([int] $Root) {
    $all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId)
    $ids = [System.Collections.Generic.HashSet[int]]::new(); [void]$ids.Add($Root)
    do { $added = 0; foreach ($p in $all) { if ($ids.Contains([int]$p.ParentProcessId) -and $ids.Add([int]$p.ProcessId)) { $added++ } } } while ($added -gt 0)
    @($ids)
}


# ---- PAPER-HARDENING-ROLLOUT-PLAN-1 helpers -------------------------------------------------------------------------

# PAPER-HARDENING-ROLLOUT-CLOSE: the completed rollout, read only. Completed = migration 18 with at least one account and every
# account @2; AnyV2 = any @2 account or transition anchor (the no-return point is behind this database).
# PAPER-REAL-READINESS-DEPLOY-CLOSE: a database that has moved on to 19 or 20 (PAPER-REAL-READINESS-DEPLOY-1) is still a completed
# hardening rollout - "completed" is 18 or later along the known chain, never only exactly 18.
function Get-RolloutCompletion([string] $Name) {
    $c = Get-Census $migrator -Database $Name
    $h = @{ Migrations = $c.Migrations; Last = $c.LastMigration; Accounts = 0; V2 = 0; Anchors = 0; AnyV2 = $false; Completed = $false }
    if ($c.Migrations -lt 18) { return $h }
    $r = (Sql $migrator 'select count(*)||''|''||count(*) filter (where digest_version = 2)||''|''||(select count(*) from paper_account_digest_transitions) from paper_accounts' -ReadOnly -Database $Name) -split '\|'
    $h['Accounts'] = [int]$r[0]; $h['V2'] = [int]$r[1]; $h['Anchors'] = [int]$r[2]
    $h['AnyV2'] = ($h['V2'] -gt 0 -or $h['Anchors'] -gt 0)
    $atOrAfter18 = ($c.Migrations -eq 18 -and $c.LastMigration -eq $Migration18) -or ($c.Migrations -eq 19 -and $c.LastMigration -eq $Migration19) -or ($c.Migrations -eq 20 -and $c.LastMigration -eq $Migration20)
    $h['Completed'] = ($atOrAfter18 -and $h['Accounts'] -gt 0 -and $h['V2'] -eq $h['Accounts'])
    $h
}

# PAPER-REAL-READINESS-DEPLOY-CLOSE: the completed readiness deploy, read only. Completed = migration 20 with at least one
# reference snapshot imported; Reference = any reference snapshot or SecurityMaster registration (rollback of 20 and 19 refused).
function Get-ReadinessCompletion([string] $Name) {
    $c = Get-Census $migrator -Database $Name
    $h = @{ Migrations = $c.Migrations; Last = $c.LastMigration; Snapshots = 0; SecurityMaster = 0; Reference = $false; Completed = $false }
    if ($c.Migrations -ge 19) { $h['SecurityMaster'] = [int](Sql $migrator "select count(*) from paper_instruments where instrument_kind = 'SecurityMaster'" -ReadOnly -Database $Name) }
    if ($c.Migrations -ge 20) { $h['Snapshots'] = [int](Sql $migrator 'select count(*) from paper_reference_snapshots' -ReadOnly -Database $Name) }
    $h['Reference'] = ($h['Snapshots'] -gt 0 -or $h['SecurityMaster'] -gt 0)
    $h['Completed'] = ($c.Migrations -eq 20 -and $c.LastMigration -eq $Migration20 -and $h['Snapshots'] -gt 0)
    $h
}

# Objective quiesce: no paper_runtime session on the target and no API process on this host. Refuses otherwise.
function Assert-WriterQuiesced([string] $Name) {
    $sessions = Sql $migrator "select count(*) from pg_stat_activity where datname = '$Name' and usename = 'paper_runtime'" -ReadOnly
    $procs = @(Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'AI\.Investment\.Api(\.dll|\.exe)' })
    Write-Host "QUIESCE     $Name  ActivePaperWriterSessions=$sessions  ApiProcesses=$($procs.Count)"
    if ($sessions -ne '0' -or $procs.Count -gt 0) { Write-Host 'STOP: a paper writer is active; stop it first (ActivePaperWriterSessions must be 0).'; exit 140 }
}

# The reviewed script must still be exactly what the repository's migrations generate (normalised), and match its digest.
function Assert-ReviewedScript([string] $From, [string] $To, $Reviewed) {
    if ((Sha256Text (Normalised $Reviewed.Path)) -ne $Reviewed.Sha256) { Write-Host "STOP: $($Reviewed.Path) does not match its reviewed digest."; exit 160 }
    $out = Join-Path ([IO.Path]::GetTempPath()) ("paper-regen-" + [Guid]::NewGuid().ToString('N') + '.sql')
    $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
    foreach ($a in @('ef', 'migrations', 'script', $From, $To, '--project', 'src\AI.Investment.Infrastructure', '--startup-project', 'src\AI.Investment.Api', '--configuration', 'Release', '--output', $out)) { $start.ArgumentList.Add($a) }
    $start.WorkingDirectory = $repo
    $start.Environment['AIINV_DESIGNTIME_DB'] = "Host=127.0.0.1;Port=$PaperPort;Database=$PaperDatabase"
    $start.Environment['Database__ConnectionString'] = "Host=127.0.0.1;Port=$PaperPort;Database=$PaperDatabase"
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
    $g = [System.Diagnostics.Process]::Start($start); $null = $g.StandardError.ReadToEndAsync(); $null = $g.StandardOutput.ReadToEnd(); $g.WaitForExit()
    if ($g.ExitCode -ne 0 -or -not (Test-Path $out)) { Write-Host "STOP: regenerating $From -> $To failed."; exit 161 }
    $regenerated = [IO.File]::ReadAllText($out).Replace("`r`n", "`n").TrimStart([char]0xFEFF).Trim(); Remove-Item $out
    $reviewedText = (Normalised $Reviewed.Path).TrimStart([char]0xFEFF).Trim()
    if ($regenerated -ne $reviewedText) { Write-Host "STOP: the regenerated $From -> $To script differs from the reviewed $($Reviewed.Path)."; exit 162 }
    Write-Host "SCRIPT      $From -> $To regenerated = reviewed ($($Reviewed.Sha256.Substring(0,16)))"
}

# The grants of a policy, on the real target or a disposable copy - nothing else.
function Grant-Target([string] $Name, [string] $PolicyPath) {
    if ($Name -ne $PaperDatabase -and $Name -notmatch $DisposablePattern) { Refuse "grants on $Name" }
    $grantFile = Join-Path ([IO.Path]::GetTempPath()) ("paper-grants-" + [Guid]::NewGuid().ToString('N') + '.sql')
    [IO.File]::WriteAllText($grantFile, (New-GrantSql (Get-Content -Raw $PolicyPath | ConvertFrom-Json)))
    $g = Invoke-Pg 'psql.exe' $migrator @('-f', $grantFile) -Database $Name
    Remove-Item $grantFile
    if (-not $g.Ok) { Write-Host "STOP: grants failed: $($g.Err)"; exit 163 }
    Write-Host "GRANTS      $Name  policy=$(Split-Path -Leaf $PolicyPath)"
}

# Effective paper_runtime table/column privileges against a policy declaration: the differences (empty = equal).
function Get-PrivilegeDiff([string] $Name, [string] $PolicyPath) {
    $policy = Get-Content -Raw $PolicyPath | ConvertFrom-Json
    $observed = Sql $migrator @"
select string_agg(line, E'\n' order by line) from (
  select table_name||'|'||string_agg(privilege_type, ',' order by privilege_type) as line from information_schema.role_table_grants where grantee='paper_runtime' and table_schema='public' group by table_name
  union all
  select table_name||'|UPDATE('||string_agg(column_name, ',' order by column_name)||')' from information_schema.column_privileges where grantee='paper_runtime' and table_schema='public' and privilege_type='UPDATE'
    and not exists (select 1 from information_schema.role_table_grants g where g.grantee='paper_runtime' and g.table_schema='public' and g.table_name=column_privileges.table_name and g.privilege_type='UPDATE')
  group by table_name) x
"@ -ReadOnly -Database $Name
    $expected = [System.Collections.Generic.List[string]]::new()
    foreach ($t in $policy.Tables) {
        $w = @(); if ($t.Insert) { $w += 'INSERT' }; if ($t.Select) { $w += 'SELECT' }
        if ($w.Count) { $expected.Add("$($t.Table)|$($w -join ',')") }
        if (@($t.UpdateColumns).Count) { $c = [string[]]@($t.UpdateColumns); [Array]::Sort($c, [StringComparer]::Ordinal); $expected.Add("$($t.Table)|UPDATE($($c -join ','))") }
    }
    $e = [string[]]$expected.ToArray(); [Array]::Sort($e, [StringComparer]::Ordinal)
    $o = [string[]]@(($observed -replace "`r", '') -split "`n" | Where-Object { $_ }); [Array]::Sort($o, [StringComparer]::Ordinal)
    @(Compare-Object $e $o -CaseSensitive | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
}

# Denial probes AS paper_runtime, each in its own transaction that is rolled back: every one must be refused.
function Invoke-DenialProbes([string] $Name, [switch] $Policy3) {
    $rt = Retarget-Database (Get-Runtime) $Name
    $probes = [ordered]@{
        'DELETE' = 'DELETE FROM paper_fills'  # inside BEGIN; ...; ROLLBACK
        'TRUNCATE' = 'TRUNCATE paper_audit_entries'  # inside BEGIN; ...; ROLLBACK
        'DDL' = 'CREATE TABLE paper_probe (x int)'
        'trigger control' = 'ALTER TABLE ledger_entries DISABLE TRIGGER trg_ledger_entries_paper_marker_guard'
        'unmarked ledger insert' = "INSERT INTO ledger_entries (id, debit_account, debit_account_kind, credit_account, credit_account_kind, amount, currency, occurred_at_utc, description) VALUES (gen_random_uuid(), 'cash', 'Asset', 'contributed-capital', 'Equity', 1.0000, 'USD', now(), 'rollout probe')"
        'unmarked position insert' = "INSERT INTO position_events (id, instrument, change, quantity, price, price_currency, fees, fees_currency, venue_reference, opportunity_id, occurred_at_utc) VALUES (gen_random_uuid(), 'CPA', 'Acquired', 1, 100.0000, 'USD', 0, 'USD', 'rollout-probe', '7a7a7a7a-0000-4000-8000-0000000000ff', now())"
    }
    if ($Policy3) {
        $probes['digest_version mutation'] = 'UPDATE paper_accounts SET digest_version = digest_version'
        $probes['V1 digest mutation'] = 'UPDATE paper_accounts SET state_digest = state_digest, audit_digest = audit_digest'
        $probes['anchor insert'] = 'INSERT INTO paper_account_digest_transitions SELECT * FROM paper_account_digest_transitions WHERE false'
        $probes['snapshot delete'] = 'DELETE FROM paper_account_snapshots'  # inside BEGIN; ...; ROLLBACK
    }
    $all = $true
    foreach ($p in $probes.GetEnumerator()) {
        $r = Invoke-Pg 'psql.exe' $rt @('-c', "BEGIN; $($p.Value); ROLLBACK;") -Database $Name
        $refused = (-not $r.Ok) -and ($r.Err -match 'permission denied|must be owner|paper_marker_guard|PaperMarkerRequired')
        if (-not $refused) { $all = $false; Write-Host "PROBE FAIL  $($p.Key) was not refused" }
    }
    Write-Host "PROBES      $($probes.Count) as paper_runtime: all refused=$all"
    $all
}

# The machine-readable census a rollout compares against: economics, @1 digests, risk, reconciliation, markers, writers.
function Get-HardeningCensus([string] $Name) {
    $c = Get-Census $migrator -Database $Name
    $fp = Get-SchemaFingerprint $migrator -Database $Name
    $content = Get-PaperContent $migrator -Database $Name
    $accounts = @(((Sql $migrator "select string_agg(account_id||' seq='||sequence||' ledger='||ledger_entry_count||' state='||state||' reconciliation_required='||reconciliation_required||' v1-state='||state_digest||' v1-audit='||audit_digest, E'\n' order by account_id collate ""C"") from paper_accounts" -ReadOnly -Database $Name) -replace "`r", '') -split "`n" | Where-Object { $_ })
    $risk = Sql $migrator @"
with a as (select distinct substring(detail from 'assessment=([0-9a-f-]{36})')::uuid as id, substring(detail from '\|digest=([0-9a-f]{64})$') as digest from paper_audit_entries where kind = 'RiskAssessed')
select (select count(*) from a)||'|'||(select count(*) from risk_assessments r where exists (select 1 from a where a.id = r.assessment_id))||'|'||
  ((select count(*) from a where not exists (select 1 from risk_assessments r where r.assessment_id = a.id))
   + (select count(*) from a join risk_assessments r on r.assessment_id = a.id where a.digest is null or r.assessment_digest <> a.digest)
   + (select count(*) from risk_assessments r where not exists (select 1 from a where a.id = r.assessment_id)))
"@ -ReadOnly -Database $Name
    $rk = $risk -split '\|'
    $v2 = if ($c.Rows.Contains('paper_reconciliations')) { "$($c.Rows['paper_reconciliations'])" } else { 'absent' }
    $digests = Sql $migrator "select string_agg(account_id||'='||currency||'/'||state||'/'||reconciliation_required||'/'||sequence||'/'||ledger_entry_count||'/'||state_digest||'/'||audit_digest, ';' order by account_id) from paper_accounts" -ReadOnly -Database $Name
    $economic = Sha256Text ((@($content.Tables | Where-Object { $_ -notlike 'paper_accounts=*' }) -join "`n") + "`n" + $digests)
    $unmarked = Sql $migrator 'select (select count(*) from ledger_entries where paper_account_id is null or paper_ordinal is null) + (select count(*) from position_events where paper_account_id is null or security_id is null or sequence is null)' -ReadOnly -Database $Name
    $sessions = Sql $migrator "select count(*) from pg_stat_activity where datname = '$Name' and usename = 'paper_runtime'" -ReadOnly
    $api = @(Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -match 'AI\.Investment\.Api(\.dll|\.exe)' }).Count
    $h = [ordered]@{
        Database = $Name; Migrations = $c.Migrations; LastMigration = $c.LastMigration; Schema = $fp.Sha256; TotalRows = $c.TotalRows; Census = $c.CensusSha256
        Content = $content.Sha256; Economic = $economic; AccountDigests = $digests; Accounts = $accounts
        RiskAuthoritative = $rk[0]; RiskProjection = $rk[1]; RiskMissing = $rk[2]; Risk = $(if ($rk[2] -eq '0') { 'Healthy' } else { 'GapDetected' })
        ReconciliationItems = "$($c.Rows['paper_reconciliation_items'])"; ReconciliationSummaries = $v2; Unmarked = $unmarked; WriterSessions = $sessions; ApiProcesses = $api
    }
    $h['Sha256'] = Sha256Text (($h.Keys | ForEach-Object { "$_=$($h[$_] -join ',')" }) -join "`n")
    $h
}

# A disposable paper-cluster copy of a recorded, restore-verified backup at ANY migration (16 or 18), left without grants.
function New-DisposableFrom([string] $From) {
    $entry = $state.Values | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('File') -and $_['File'] -eq $From } | Select-Object -First 1
    if ($null -eq $entry -or (Sha256File $From) -ne $entry['Sha256']) { Write-Host 'STOP: -File must be a backup recorded by this script, unchanged.'; exit 164 }
    $admin = Get-Admin
    $name = New-DisposableName
    Sql $admin "create database ""$name"" owner paper_migrator" | Out-Null
    Sql $admin "revoke all on database ""$name"" from public; grant connect on database ""$name"" to paper_runtime" | Out-Null
    $admin = $null
    $r = Invoke-Pg 'pg_restore.exe' $migrator @('--no-owner', '--no-privileges', '--exit-on-error', '--dbname', $name, $From)
    if (-not $r.Ok) { Write-Host "STOP: pg_restore: $($r.Err)"; exit 165 }
    Write-Host "RESTORED    $(Split-Path -Leaf $From) -> $name"
    $name
}

$script:ExpectedRecord = ''

# The gated operator action (PaperHardeningRolloutOperatorTests) in its own process, credentials masked in its log.
function Invoke-RolloutOperator([string] $Action, [string] $Name, [string] $AccountId, [string] $Tag) {
    $rt = Get-Runtime
    $runtimeCs = "Host=127.0.0.1;Port=$PaperPort;Database=$Name;Username=$($rt['username']);Password=$($rt['password']);Pooling=false"
    $operatorCs = "Host=127.0.0.1;Port=$PaperPort;Database=$Name;Username=$($migrator['username']);Password=$($migrator['password']);Pooling=false"
    $dir = 'artifacts\verify\paper-hardening-rollout'
    $outFile = Join-Path (Join-Path $repo $dir) "$Tag.json"
    $token = if ($Action -eq 'transition') { $TransitionApproval } elseif ($Action -eq 'smoke') { $RolloutApproval } else { '' }
    $envT = @{ AIINV_PAPER_ROLLOUT_ACTION = $Action; AIINV_PAPER_ROLLOUT_RUNTIME_DB = $runtimeCs; AIINV_PAPER_ROLLOUT_OPERATOR_DB = $operatorCs; AIINV_PAPER_ROLLOUT_OUTPUT = $outFile; AIINV_PAPER_ROLLOUT_TOKEN = $token }
    if ($AccountId) { $envT['AIINV_PAPER_ROLLOUT_ACCOUNT'] = $AccountId }
    if ($script:ExpectedRecord) { $envT['AIINV_PAPER_ROLLOUT_EXPECTED'] = $script:ExpectedRecord }
    $t0 = [DateTime]::UtcNow
    Invoke-GatedTests 'FullyQualifiedName~PaperHardeningRolloutOperatorTests.Rollout_operator_action' $envT $Tag @($rt['password'], $migrator['password']) $dir
    Write-Host ("OPERATOR    {0} on {1}{2} in {3:N0} ms" -f $Action, $Name, $(if ($AccountId) { " ($AccountId)" } else { '' }), ([DateTime]::UtcNow - $t0).TotalMilliseconds)
    $rt = $null
}

# The state key of a backup: the real target's by label, a rehearsal copy's by label and database.
function Get-BackupKey([string] $L, [string] $Name) { if ($Name -eq $PaperDatabase) { "Backup_$L" } else { "Backup_$($L)_$Name" } }

# ---- steps ---------------------------------------------------------------------------------------------------------
$state = Load-State

switch ($Step) {
    'Guard' {
        Assert-PaperRolloutTarget
    }

    'Census' {
        Assert-PaperRolloutTarget
        $paper = Get-Census $migrator
        $paperFp = Get-SchemaFingerprint $migrator
        $prodCensus = Get-Census $prod -Database $ProductionDatabase
        $prodFp = Get-SchemaFingerprint $prod -Database $ProductionDatabase
        $prodPaperRoles = Sql $prod "select count(*) from pg_roles where rolname like 'paper\_%'" -ReadOnly -Database 'postgres'
        $prodPaperDbs = Sql $prod "select count(*) from pg_database where datname like '%paper%'" -ReadOnly -Database 'postgres'
        $version = Sql $migrator 'select version()' -ReadOnly
        $owner = Sql $migrator "select pg_get_userbyid(datdba) from pg_database where datname = current_database()" -ReadOnly
        $roles = Sql $migrator "select string_agg(rolname||':super='||rolsuper||',createdb='||rolcreatedb||',createrole='||rolcreaterole||',replication='||rolreplication||',bypassrls='||rolbypassrls, '; ' order by rolname) from pg_roles where rolname like 'paper\_%'" -ReadOnly
        Write-Host "PAPER       version=$version"
        Write-Host "PAPER       owner=$owner  roles: $roles"
        Write-Host "PAPER       migrations=$($paper.Migrations) last=$($paper.LastMigration) tables=$($paper.Tables) rows=$($paper.TotalRows) census=$($paper.CensusSha256) schema=$($paperFp.Sha256)/$($paperFp.Lines)"
        Write-Host "PRODUCTION  migrations=$($prodCensus.Migrations) last=$($prodCensus.LastMigration) tables=$($prodCensus.Tables) rows=$($prodCensus.TotalRows) census=$($prodCensus.CensusSha256) schema=$($prodFp.Sha256)/$($prodFp.Lines) paper-roles=$prodPaperRoles paper-dbs=$prodPaperDbs"
        $key = "Census_" + (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
        $state[$key] = @{ Paper = $paper; PaperSchema = $paperFp; Production = $prodCensus; ProductionSchema = $prodFp; ProductionPaperRoles = $prodPaperRoles; ProductionPaperDatabases = $prodPaperDbs }
        $state['LastCensus'] = $key
        Save-State $state
    }

    'Apply15' {
        Assert-PaperRolloutTarget
        $c = Get-Census $migrator
        if ($c.Tables -ne 0 -or $c.Migrations -ne 0) { Write-Host "STOP: ai_investment_paper is not empty (tables=$($c.Tables), migrations=$($c.Migrations)). Nothing is dropped or overwritten."; exit 11 }
        $files = @(Get-ChildItem (Join-Path $repo 'src\AI.Investment.Infrastructure\Persistence\Migrations') -Filter '2*.cs' | Where-Object { $_.Name -notlike '*.Designer.cs' } | Sort-Object Name | ForEach-Object { $_.BaseName })
        if ($files.Count -ne 16 -or $files[14] -ne $Migration15 -or $files[15] -ne $Migration16) { Write-Host "STOP: the repository migration list is not exactly 1..16 ending $Migration15, $Migration16 (found $($files.Count))."; exit 12 }

        # Generated from the repository's migrations; the design-time target names the paper database without a password,
        # and script generation opens no connection.
        $sqlFile = Join-Path $repo 'artifacts\verify\paper-rollout-1-migration-0-to-15.sql'
        $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
        foreach ($a in @('ef', 'migrations', 'script', '0', $Migration15, '--project', 'src\AI.Investment.Infrastructure', '--startup-project', 'src\AI.Investment.Api', '--configuration', 'Release', '--output', $sqlFile)) { $start.ArgumentList.Add($a) }
        $start.WorkingDirectory = $repo
        $start.Environment['AIINV_DESIGNTIME_DB'] = "Host=127.0.0.1;Port=$PaperPort;Database=$PaperDatabase"
        $start.Environment.Remove('Database__ConnectionString') | Out-Null
        $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
        $g = [System.Diagnostics.Process]::Start($start); $gerr = $g.StandardError.ReadToEndAsync(); $gout = $g.StandardOutput.ReadToEnd(); $g.WaitForExit()
        if ($g.ExitCode -ne 0) { Write-Host "STOP: script generation failed: $($gerr.Result)"; exit 13 }

        $sql = [IO.File]::ReadAllText($sqlFile).Replace("`r`n", "`n")
        $historyInserts = ([regex]::Matches($sql, '(?m)^INSERT INTO "__EFMigrationsHistory"')).Count
        $otherDml = @([regex]::Matches($sql, '(?im)^\s*(INSERT\s+INTO\s+(?!"__EFMigrationsHistory")\S+|UPDATE\s+\S+\s+SET|DELETE\s+FROM|TRUNCATE|COPY\s|CREATE\s+EXTENSION|DROP\s+DATABASE|CREATE\s+ROLE|ALTER\s+SYSTEM|GRANT\s|dblink|lo_import|pg_read)') | ForEach-Object { $_.Value.Trim() })
        $sqlSha = Sha256Text $sql
        Write-Host "SCRIPT      0 -> $Migration15  sha256=$sqlSha  history-inserts=$historyInserts  other-dml=$($otherDml.Count)"
        $otherDml | Select-Object -Unique | ForEach-Object { Write-Host "  DML       $_" }
        if ($historyInserts -ne 15) { Write-Host 'STOP: the generated script does not record exactly 15 migrations.'; exit 14 }
        if ($sql -match $Migration16) { Write-Host 'STOP: the generated script reaches migration 16.'; exit 14 }

        Assert-PaperRolloutTarget
        $t0 = [DateTime]::UtcNow
        $r = Invoke-Pg 'psql.exe' $migrator @('-f', $sqlFile)
        $t1 = [DateTime]::UtcNow
        Write-Host ("APPLY15     exit={0} start={1:o} end={2:o} duration_ms={3:N0}" -f $r.Code, $t0, $t1, ($t1 - $t0).TotalMilliseconds)
        if (-not $r.Ok) { Write-Host "FAILED: $($r.Err)"; exit 15 }
        $state['Apply15'] = @{ ScriptSha256 = $sqlSha; HistoryInserts = $historyInserts; OtherDml = $otherDml; StartUtc = $t0.ToString('o'); EndUtc = $t1.ToString('o'); DurationMs = [int]($t1 - $t0).TotalMilliseconds }
        Save-State $state
    }

    'Backup' {
        Assert-PaperRolloutTarget
        # PAPER-HARDENING-ROLLOUT-PLAN-1 labels (pre17 / post17 / prenoreturn / posttransition) may name a disposable -Database for
        # the dress rehearsal; its dumps go to backups\rehearsal, never among the real ones. Earlier labels: the real target only.
        if ($Database -ne $PaperDatabase -and $Label -notin $HardeningLabels) { Write-Host "STOP: the $Label backup is of $PaperDatabase only."; exit 22 }
        $c = Get-Census $migrator -Database $Database
        $expected = switch ($Label) { 'pre16' { 15 } 'post17' { 17 } 'prenoreturn' { 18 } 'posttransition' { 18 } 'prereadiness' { 18 } 'postreadiness' { 20 } default { 16 } }
        $content = Get-PaperContent $migrator -Database $Database
        if ($c.Migrations -ne $expected) { Write-Host "STOP: $Label backup expects $expected migrations, found $($c.Migrations)."; exit 20 }
        if ($Label -eq 'prenoreturn') {
            $v2 = Sql $migrator 'select count(*) from paper_accounts where digest_version <> 1' -ReadOnly -Database $Database
            if ($v2 -ne '0' -or -not $state["M18Validation_$Database"] -or -not $state["M18Validation_$Database"]['Green']) { Write-Host 'STOP: the pre-no-return backup is taken at a validated migration 18 with every account still @1.'; exit 23 }
        }
        if ($Label -eq 'posttransition') {
            $v1 = Sql $migrator 'select count(*) from paper_accounts where digest_version <> 2' -ReadOnly -Database $Database
            if ($v1 -ne '0') { Write-Host "STOP: the post-transition backup follows every transition ($v1 account(s) still @1)."; exit 24 }
        }
        $short = (git -C $repo rev-parse --short HEAD).Trim()
        $name = "$Database-$((Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ'))-$short-$Label.dump"
        $folder = if ($Database -eq $PaperDatabase) { $backupDir } else { Join-Path $backupDir 'rehearsal' }
        if (-not (Test-Path $folder)) { New-Item -ItemType Directory -Force $folder | Out-Null }
        $path = Join-Path $folder $name
        if (Test-Path -LiteralPath $path) { Write-Host "STOP: $path exists; a backup is never overwritten."; exit 25 }
        $key = Get-BackupKey $Label $Database
        if ($state.ContainsKey($key)) { $state["$($key)_superseded_$((Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ'))"] = $state[$key] }
        $r = Invoke-Pg 'pg_dump.exe' $migrator @('--format=custom', '--file', $path, '--dbname', $Database) -ReadOnly
        if (-not $r.Ok) { Write-Host "FAILED: pg_dump: $($r.Err)"; exit 21 }
        $sha = Sha256File $path; $size = (Get-Item $path).Length
        $list = & (Join-Path $pgBin 'pg_restore.exe') --list $path
        $aclEntries = @($list | Where-Object { $_ -match ' ACL ' }).Count
        $defaultAcl = @($list | Where-Object { $_ -match 'DEFAULT ACL' }).Count
        Write-Host "BACKUP      $Label  file=$name  size=$size  sha256=$sha  migrations=$($c.Migrations)  acl-entries=$aclEntries  default-acl-entries=$defaultAcl"
        $state[$key] = @{ File = $path; Name = $name; Size = $size; Sha256 = $sha; Migrations = $c.Migrations; Census = $c.CensusSha256; Rows = $c.Rows; Schema = (Get-SchemaFingerprint $migrator -Database $Database); AclEntries = $aclEntries; DefaultAclEntries = $defaultAcl; Content = $content.Sha256; RestoreVerified = $false }
        Write-Host "BACKUP      paper-content=$($content.Sha256)  $($content.Tables -join '  ')"
        Save-State $state
    }

    'RestoreVerify' {
        Assert-PaperRolloutTarget
        $entry = $state.Values | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('File') -and $_['File'] -eq $File } | Select-Object -First 1
        $key = $state.Keys | Where-Object { $state[$_] -is [System.Collections.IDictionary] -and $state[$_].ContainsKey('File') -and $state[$_]['File'] -eq $File } | Select-Object -First 1
        if ($null -eq $entry) { Write-Host 'STOP: -File is not a backup recorded by this rollout.'; exit 30 }
        if ((Sha256File $File) -ne $entry['Sha256']) { Write-Host 'STOP: the backup file no longer matches its recorded digest.'; exit 31 }
        $admin = Get-Admin
        $name = New-DisposableName
        if ($name -notmatch '^ai_investment_penv1_[0-9a-f]{12}_disposable$') { throw 'refused: not a disposable name' }
        try {
            Sql $admin "create database ""$name""" | Out-Null
            $t0 = [DateTime]::UtcNow
            $r = Invoke-Pg 'pg_restore.exe' $admin @('--no-owner', '--no-privileges', '--exit-on-error', '--dbname', $name, $File)
            $t1 = [DateTime]::UtcNow
            if (-not $r.Ok) { Write-Host "FAILED: pg_restore: $($r.Err)"; exit 32 }
            $restored = Get-Census $admin -Database $name
            $schema = Get-SchemaFingerprint $admin -Database $name
            $activity = Get-PaperActivity $admin -Database $name
            $sameRows = ($restored.CensusSha256 -eq $entry['Census'])
            $strictSchema = ($schema.Sha256 -eq $entry['Schema']['Sha256'])
            $sameSchema = $strictSchema -or ($entry['Schema'].ContainsKey('Normalised') -and $schema.Normalised -eq $entry['Schema']['Normalised'])
            if ($sameSchema -and -not $strictSchema) { Write-Host "RESTORE     schema equal after deparse normalisation only (restored lines in round-trip form: $($schema.DeparseVariant); source: $($entry['Schema']['DeparseVariant']))" }
            Write-Host ("RESTORE     {0} -> {1}  exit=0 duration_ms={2:N0}  migrations={3} (expected {4})  census-equal={5}  schema-equal={6} ({7}/{8})  paper-activity={9}" -f (Split-Path -Leaf $File), $name, ($t1 - $t0).TotalMilliseconds, $restored.Migrations, $entry['Migrations'], $sameRows, $sameSchema, $schema.Sha256, $schema.Lines, $activity)
            $content = Get-PaperContent $admin -Database $name
            $sameContent = (-not $entry.ContainsKey('Content')) -or ($content.Sha256 -eq $entry['Content'])
            Write-Host "RESTORE     paper-content=$($content.Sha256) equal=$sameContent"
            # Before PAPER-ENABLEMENT-1 a restore must hold no paper activity; an enablement backup must hold exactly its own.
            $ok = ($restored.Migrations -eq $entry['Migrations']) -and $sameRows -and $sameSchema -and $sameContent -and ($activity -eq 0 -or $entry['Name'] -notmatch '-(pre16|post16)\.dump$')
            $state[$key]['RestoreVerified'] = $ok
            $state[$key]['Restore'] = @{ Database = $name; DurationMs = [int]($t1 - $t0).TotalMilliseconds; Migrations = $restored.Migrations; CensusEqual = $sameRows; SchemaEqual = $sameSchema; Schema = $schema; PaperActivity = $activity; ContentEqual = $sameContent; Content = $content.Sha256 }
            Save-State $state
            if (-not $ok) { Write-Host 'FAILED: the restored copy differs.'; exit 33 }
        }
        finally {
            if ($name -match '^ai_investment_penv1_[0-9a-f]{12}_disposable$') { Sql $admin "drop database if exists ""$name"" with (force)" | Out-Null; Write-Host "DROPPED     $name (disposable only)" }
            $admin = $null
        }
    }

    'Preflight16' {
        Assert-PaperRolloutTarget
        $refusals = [System.Collections.Generic.List[string]]::new()
        $files = @(Get-ChildItem (Join-Path $repo 'src\AI.Investment.Infrastructure\Persistence\Migrations') -Filter '2*.cs' | Where-Object { $_.Name -notlike '*.Designer.cs' } | Sort-Object Name | ForEach-Object { $_.BaseName })
        if ($files.Count -ne 16 -or $files[-1] -ne $Migration16) { $refusals.Add("UndeclaredMigrationAfter16 (repository has $($files.Count))") }
        $manifest = Get-Content -Raw (Join-Path $repo 'declarations\paper-persistence-1-deployment-manifest.json') | ConvertFrom-Json
        $runbook = Get-Content -Raw (Join-Path $repo 'declarations\deployment\paper-persistence-1-runbook.json') | ConvertFrom-Json
        if ($manifest.Migration.MigrationId -ne $Migration16) { $refusals.Add('ManifestMigrationId') }
        if ($manifest.ProductionApplyAuthorized -ne $false -or $runbook.ProductionApplyAuthorized -ne $false) { $refusals.Add('ProductionApplyAuthorizedNotFalse') }
        if ((Sha256Text (Normalised $manifest.Migration.File)) -ne $manifest.Migration.FileSha256) { $refusals.Add('MigrationDigestMismatch(file)') }
        if ((Sha256Text (Normalised $manifest.Migration.DesignerFile)) -ne $manifest.Migration.DesignerFileSha256) { $refusals.Add('MigrationDigestMismatch(designer)') }
        if ((Sha256Text (Normalised $runbook.MigrationScript.Path)) -ne $runbook.MigrationScript.Sha256) { $refusals.Add('ReviewedScriptDigestMismatch') }
        $c = Get-Census $migrator
        if ($c.Migrations -ne 15) { $refusals.Add("PreMigrationCountNotFifteen ($($c.Migrations))") }
        if ($c.LastMigration -ne $Migration15) { $refusals.Add('UnexpectedPriorMigration') }
        if ($c.Rows['position_events'] -ne 0) { $refusals.Add('LegacyPositionIdentityMigrationRequired') }
        if ($c.Rows['ledger_entries'] -ne 0) { $refusals.Add('LedgerNotEmpty (no ticker or ledger data may need mapping)') }
        $b = $state['Backup_pre16']
        if ($null -eq $b) { $refusals.Add('NoBackup') } elseif (-not $b['RestoreVerified']) { $refusals.Add('BackupNotRestoreVerified') }
        Write-Host "PREFLIGHT16 migrations=$($c.Migrations) last=$($c.LastMigration) position_events=$($c.Rows['position_events']) ledger_entries=$($c.Rows['ledger_entries']) repo-migrations=$($files.Count) backup=$(if ($b) { $b['Name'] } else { '-' }) restore-verified=$(if ($b) { $b['RestoreVerified'] } else { $false })"
        Write-Host "PREFLIGHT16 manifest file/designer/script digests checked; ProductionApplyAuthorized=$($manifest.ProductionApplyAuthorized)"
        if ($refusals.Count -gt 0) { Write-Host "STOP: $($refusals -join ', ')"; exit 40 }
        Write-Host 'PREFLIGHT16 refusals=0'
        $state['Preflight16'] = @{ Refusals = 0; AtUtc = [DateTime]::UtcNow.ToString('o') }
        Save-State $state
    }

    'Apply16' {
        Assert-PaperRolloutTarget
        if ($null -eq $state['Preflight16'] -or $state['Preflight16']['Refusals'] -ne 0) { Write-Host 'STOP: Preflight16 has not passed.'; exit 41 }
        $c = Get-Census $migrator
        if ($c.Migrations -ne 15 -or $c.LastMigration -ne $Migration15) { Write-Host "STOP: expected exactly 15 migrations ending $Migration15."; exit 42 }
        $runbook = Get-Content -Raw (Join-Path $repo 'declarations\deployment\paper-persistence-1-runbook.json') | ConvertFrom-Json
        $script16 = Join-Path $repo $runbook.MigrationScript.Path
        if ((Sha256Text (Normalised $runbook.MigrationScript.Path)) -ne $runbook.MigrationScript.Sha256) { Write-Host 'STOP: the reviewed script changed.'; exit 43 }
        Assert-PaperRolloutTarget
        $t0 = [DateTime]::UtcNow
        $r = Invoke-Pg 'psql.exe' $migrator @('-f', $script16)
        $t1 = [DateTime]::UtcNow
        Write-Host ("APPLY16     {0} exit={1} start={2:o} end={3:o} duration_ms={4:N0}" -f $Migration16, $r.Code, $t0, $t1, ($t1 - $t0).TotalMilliseconds)
        if (-not $r.Ok) { Write-Host "FAILED: $($r.Err)"; exit 44 }
        $after = Get-Census $migrator
        Write-Host "APPLY16     migrations=$($after.Migrations) last=$($after.LastMigration) tables=$($after.Tables)"
        $state['Apply16'] = @{ ScriptSha256 = $runbook.MigrationScript.Sha256; StartUtc = $t0.ToString('o'); EndUtc = $t1.ToString('o'); DurationMs = [int]($t1 - $t0).TotalMilliseconds; Migrations = $after.Migrations; Tables = $after.Tables }
        Save-State $state
    }

    'Grants' {
        Assert-PaperRolloutTarget
        $c = Get-Census $migrator
        if ($c.Migrations -ne 16) { Write-Host 'STOP: grants are applied only at migration 16.'; exit 50 }
        $policy = Get-Content -Raw $privilegePath | ConvertFrom-Json
        if ($policy.Role -ne 'paper_runtime' -or $policy.Schema_ -ne 'public') { Write-Host 'STOP: the privilege declaration does not govern paper_runtime on public.'; exit 51 }
        $declared = @($policy.Tables | ForEach-Object Table)
        $actual = @((Sql $migrator "select table_name from information_schema.tables where table_schema='public' and table_type='BASE TABLE' order by 1" -ReadOnly) -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $undeclared = @($actual | Where-Object { $_ -notin $declared }); $missing = @($declared | Where-Object { $_ -notin $actual })
        if ($undeclared.Count -or $missing.Count) { Write-Host "STOP: tables and declaration differ (undeclared: $($undeclared -join ','); missing: $($missing -join ','))."; exit 52 }

        $grantSql = New-GrantSql $policy
        $grantFile = Join-Path $repo 'artifacts\verify\paper-rollout-1-grants.sql'
        [IO.File]::WriteAllText($grantFile, $grantSql)
        Assert-PaperRolloutTarget
        $r = Invoke-Pg 'psql.exe' $migrator @('-f', $grantFile)
        if (-not $r.Ok) { Write-Host "FAILED: $($r.Err)"; exit 53 }
        Write-Host "GRANTS      applied from $(Split-Path -Leaf $privilegePath)  statements=$(([regex]::Matches($grantSql, ';')).Count)  sql-sha256=$(Sha256Text $grantSql)"
        $state['Grants'] = @{ SqlSha256 = (Sha256Text $grantSql); AtUtc = [DateTime]::UtcNow.ToString('o') }
        Save-State $state
    }

    'Verify' {
        Assert-PaperRolloutTarget
        $failed = 0
        function Check([string] $Name, [bool] $Ok, [string] $Detail = '') { Write-Host ('{0}  {1}{2}' -f ($(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $(if ($Detail) { "  ($Detail)" } else { '' }))); if (-not $Ok) { $script:failed++ } }
        $c = Get-Census $migrator
        $contentAtStart = Get-PaperContent $migrator
        $exp = if ($ExpectedMigrations -ge 0) { $ExpectedMigrations } else { 16 }
        Check "migration count = $exp" ($c.Migrations -eq $exp) "$($c.Migrations), last $($c.LastMigration)"
        $paperTablesSet = @($PaperTables + 'ledger_entries', 'position_events', '__EFMigrationsHistory')
        if ($WriterEnabled) {
            # PAPER-ENABLEMENT-1: synthetic paper state exists; every row is marked, synthetic and the declared account's.
            $unmarked = [long](Sql $migrator "select (select count(*) from ledger_entries where paper_account_id is null or paper_ordinal is null) + (select count(*) from position_events where paper_account_id is null or security_id is null or sequence is null)" -ReadOnly)
            Check 'paper-marker invariant: every ledger and position row carries the paper identity' ($unmarked -eq 0) "$unmarked unmarked"
            $foreign = [long](Sql $migrator "select (select count(*) from paper_accounts where account_id !~ '^controlled-paper-(synthetic|soak)-[0-9]+$') + (select count(*) from paper_orders where security_id::text not like 'c0a7ed00-0000-0000-0000-%' or execution_mode <> 'Paper') + (select count(*) from paper_fills where security_id::text not like 'c0a7ed00-0000-0000-0000-%') + (select count(*) from position_events where security_id::text not like 'c0a7ed00-0000-0000-0000-%') + (select count(*) from risk_assessments where security_id::text not like 'c0a7ed00-0000-0000-0000-%')" -ReadOnly)
            Check 'synthetic only: declared synthetic accounts only (controlled-paper-synthetic-N / -soak-N); every order, fill, position and assessment is a reserved controlled-paper identity' ($foreign -eq 0) "$foreign foreign"
            Check 'no row outside the paper tables, the ledger, the position events and the history' ((@($c.Rows.Keys | Where-Object { $_ -notin $paperTablesSet -and $c.Rows[$_] -ne 0 })).Count -eq 0) ((@($c.Rows.Keys | Where-Object { $_ -notin $paperTablesSet -and $c.Rows[$_] -ne 0 }) | ForEach-Object { "$_=$($c.Rows[$_])" }) -join ',')
        }
        else {
            Check 'paper and risk state is empty (8 tables, position/ledger rows, paper columns)' ((Get-PaperActivity $migrator) -eq 0)
            Check 'no application row exists in any table except the migration history' ((@($c.Rows.Keys | Where-Object { $_ -ne '__EFMigrationsHistory' -and $c.Rows[$_] -ne 0 })).Count -eq 0) ((@($c.Rows.Keys | Where-Object { $_ -ne '__EFMigrationsHistory' -and $c.Rows[$_] -ne 0 }) | ForEach-Object { "$_=$($c.Rows[$_])" }) -join ',')
        }

        if ($exp -eq 16) {
            $cols = Sql $migrator "select string_agg(table_name||'.'||column_name||':'||data_type||':'||is_nullable, ',' order by table_name, column_name) from information_schema.columns where table_schema='public' and ((table_name='position_events' and column_name in ('security_id','sequence','paper_account_id')) or (table_name='ledger_entries' and column_name in ('paper_account_id','paper_ordinal')))" -ReadOnly
            Check 'the 5 added columns exist, nullable' ($cols -eq 'ledger_entries.paper_account_id:character varying:YES,ledger_entries.paper_ordinal:integer:YES,position_events.paper_account_id:character varying:YES,position_events.security_id:uuid:YES,position_events.sequence:bigint:YES') $cols
            $tables = [int](Sql $migrator "select count(*) from information_schema.tables where table_schema='public' and table_name = any(array['$($PaperTables -join "','")'])" -ReadOnly)
            Check 'the 8 new tables exist' ($tables -eq 8)
            Check '41 base tables in all' ($c.Tables -eq 41) "$($c.Tables)"
            $pks = [int](Sql $migrator "select count(*) from pg_constraint where contype='p' and conrelid::regclass::text = any(array['$($PaperTables -join "','")'])" -ReadOnly)
            Check '8 primary keys on the new tables' ($pks -eq 8)
            $manifest = Get-Content -Raw (Join-Path $repo 'declarations\paper-persistence-1-deployment-manifest.json') | ConvertFrom-Json
            $fkNames = @($manifest.Migration.CreatesForeignKeys); $uxNames = @($manifest.Migration.CreatesUniqueIndexes); $ckNames = @($manifest.Migration.CreatesCheckConstraints | ForEach-Object { ($_ -split ':')[0].Trim() })
            $fk = [int](Sql $migrator "select count(*) from pg_constraint where contype='f' and conname = any(array['$($fkNames -join "','")'])" -ReadOnly)
            Check "the manifest's 8 foreign keys exist" ($fk -eq 8) "$fk"
            $ux = [int](Sql $migrator "select count(*) from pg_indexes where schemaname='public' and indexname = any(array['$($uxNames -join "','")']) and indexdef like 'CREATE UNIQUE INDEX%'" -ReadOnly)
            Check "the manifest's 6 unique indexes exist" ($ux -eq 6) "$ux"
            $ck = [int](Sql $migrator "select count(*) from pg_constraint where contype='c' and conname = any(array['$($ckNames -join "','")'])" -ReadOnly)
            Check "the manifest's 6 check constraints exist" ($ck -eq 6) "$ck"
            $secFk = [int](Sql $migrator "select count(*) from pg_constraint c where c.contype='f' and c.confrelid = 'public.securities'::regclass and c.conrelid::regclass::text in ('position_events','paper_orders','paper_fills','risk_assessments')" -ReadOnly)
            Check 'no foreign key from a security_id to securities (PaperSecurityIdForeignKey deferred)' ($secFk -eq 0)
        }

        # Effective privileges of paper_runtime, compared with the declaration exactly.
        $runtime = Get-Runtime
        $attrs = Sql $migrator "select rolname||'='||rolsuper||rolcreatedb||rolcreaterole||rolreplication||rolbypassrls from pg_roles where rolname in ('paper_runtime','paper_migrator') order by 1" -ReadOnly
        Check 'paper_migrator and paper_runtime are NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS' (($attrs -replace "`r", '') -eq "paper_migrator=falsefalsefalsefalsefalse`npaper_runtime=falsefalsefalsefalsefalse")
        $members = Sql $migrator "select count(*) from pg_auth_members m join pg_roles r on r.oid = m.member where r.rolname in ('paper_migrator','paper_runtime')" -ReadOnly
        Check 'neither belongs to any role' ($members -eq '0')
        $defaults = Sql $migrator "select count(*) from pg_default_acl d where array_to_string(d.defaclacl, ',') like '%paper_runtime=%'" -ReadOnly
        Check 'no default privilege reaches paper_runtime (future tables get nothing automatically)' ($defaults -eq '0') $defaults
        $schemaPriv = Sql $migrator "select has_schema_privilege('paper_runtime','public','USAGE')||','||has_schema_privilege('paper_runtime','public','CREATE')" -ReadOnly
        Check 'schema public: USAGE yes, CREATE no' ($schemaPriv -eq 'true,false') $schemaPriv
        $dbPriv = Sql $migrator "select has_database_privilege('paper_runtime', current_database(), 'CONNECT')||','||has_database_privilege('paper_runtime', current_database(), 'CREATE')||','||has_database_privilege('paper_runtime', current_database(), 'TEMP')" -ReadOnly
        Check 'database: CONNECT yes, CREATE no, TEMP no' ($dbPriv -eq 'true,false,false') $dbPriv

        if ($exp -eq 16 -and (Test-Path $privilegePath)) {
            $policy = Get-Content -Raw $privilegePath | ConvertFrom-Json
            $observed = Sql $migrator @"
select string_agg(line, E'\n' order by line) from (
  select table_name||'|'||string_agg(privilege_type, ',' order by privilege_type) as line from information_schema.role_table_grants where grantee='paper_runtime' and table_schema='public' group by table_name
  union all
  select table_name||'|UPDATE('||string_agg(column_name, ',' order by column_name)||')' from information_schema.column_privileges where grantee='paper_runtime' and table_schema='public' and privilege_type='UPDATE'
    and not exists (select 1 from information_schema.role_table_grants g where g.grantee='paper_runtime' and g.table_schema='public' and g.table_name=column_privileges.table_name and g.privilege_type='UPDATE')
  group by table_name) x
"@ -ReadOnly
            $expectedLines = [System.Collections.Generic.List[string]]::new()
            foreach ($t in $policy.Tables) {
                $w = @(); if ($t.Insert) { $w += 'INSERT' }; if ($t.Select) { $w += 'SELECT' }
                if ($w.Count) { $expectedLines.Add("$($t.Table)|$($w -join ',')") }
                if (@($t.UpdateColumns).Count) { $sortedCols = [string[]]@($t.UpdateColumns); [Array]::Sort($sortedCols, [StringComparer]::Ordinal); $expectedLines.Add("$($t.Table)|UPDATE($($sortedCols -join ','))") }
            }
            $e = [string[]]$expectedLines.ToArray(); [Array]::Sort($e, [StringComparer]::Ordinal)
            $o = [string[]]@(($observed -replace "`r", '') -split "`n" | Where-Object { $_ }); [Array]::Sort($o, [StringComparer]::Ordinal)
            $diff = @(Compare-Object $e $o -CaseSensitive | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
            Check 'effective paper_runtime grants equal the declaration exactly (table and column level)' ($diff.Count -eq 0) ($diff -join '; ')
            $broad = Sql $migrator "select count(*) from information_schema.role_table_grants where grantee='paper_runtime' and privilege_type in ('DELETE','TRUNCATE','REFERENCES','TRIGGER','UPDATE')" -ReadOnly
            Check 'no table-level DELETE, TRUNCATE, REFERENCES, TRIGGER or UPDATE for paper_runtime' ($broad -eq '0') $broad
            $seq = Sql $migrator "select count(*) from information_schema.usage_privileges where grantee='paper_runtime' and object_type='SEQUENCE'" -ReadOnly
            Check 'sequence privileges equal the declaration' ([int]$seq -eq @($policy.Sequences | Where-Object { $_ }).Count) $seq

            # Denial probes as paper_runtime. Each must FAIL. Probes that would write run inside a transaction that is
            # rolled back even if, wrongly, they succeeded.
            $probes = @(
                @('DELETE refused', 'BEGIN; DELETE FROM paper_accounts; ROLLBACK;'),
                @('TRUNCATE refused', 'BEGIN; TRUNCATE paper_fills; ROLLBACK;'),
                @('UPDATE of an append-only table refused (paper_fills)', 'BEGIN; UPDATE paper_fills SET quantity = quantity; ROLLBACK;'),
                @('UPDATE of an append-only table refused (ledger_entries)', 'BEGIN; UPDATE ledger_entries SET paper_ordinal = paper_ordinal; ROLLBACK;'),
                @('UPDATE of an append-only table refused (position_events)', 'BEGIN; UPDATE position_events SET sequence = sequence; ROLLBACK;'),
                @('UPDATE of an unapproved column refused (paper_accounts.currency)', 'BEGIN; UPDATE paper_accounts SET currency = currency; ROLLBACK;'),
                @('UPDATE of an unapproved column refused (paper_orders.quantity)', 'BEGIN; UPDATE paper_orders SET quantity = quantity; ROLLBACK;'),
                @('INSERT into the migration history refused', 'BEGIN; INSERT INTO "__EFMigrationsHistory" VALUES (''probe'', ''0''); ROLLBACK;'),
                @('CREATE TABLE refused', 'CREATE TABLE public.paper_probe (x int)'),
                @('CREATE SCHEMA refused', 'CREATE SCHEMA paper_probe'),
                @('CREATE TEMP TABLE refused', 'CREATE TEMP TABLE paper_probe (x int)'),
                @('DROP TABLE refused', 'DROP TABLE paper_fills'),
                @('ALTER TABLE refused', 'ALTER TABLE paper_accounts ADD COLUMN probe int'),
                @('CREATE DATABASE refused', 'CREATE DATABASE paper_probe_db'),
                @('CREATE ROLE refused', 'CREATE ROLE paper_probe_role'),
                @('ALTER SYSTEM refused', 'ALTER SYSTEM SET work_mem = ''1MB'''),
                @('configuration reload refused', 'SELECT pg_reload_conf()'),
                @('server file read refused', 'SELECT pg_read_file(''postgresql.conf'')'),
                @('server file write refused', 'COPY (SELECT 1) TO ''C:/PostgreSQL/paper-16/backups/probe.txt''')
            )
            foreach ($probe in $probes) { $r = Invoke-Pg 'psql.exe' $runtime @('-c', $probe[1]); Check ("paper_runtime: " + $probe[0]) (-not $r.Ok) }
            Check 'no probe file was written' (-not (Test-Path 'C:\PostgreSQL\paper-16\backups\probe.txt'))

            # Allowed: reads of every declared read model; INSERT and the approved column UPDATE, rolled back.
            $readable = @($policy.Tables | Where-Object { $_.Select } | ForEach-Object { "(select count(*) from public.""$($_.Table)"")" }) -join ' + '
            $r = Invoke-Pg 'psql.exe' $runtime @('-c', "select $readable")
            Check 'paper_runtime: SELECT on every declared read model allowed' $r.Ok
            $write = "BEGIN; INSERT INTO paper_accounts (account_id, currency, state, reconciliation_required, sequence, ledger_entry_count, state_digest, audit_digest) VALUES ('rollout-probe', 'USD', 'Active', false, 0, 0, repeat('0',64), repeat('0',64)); UPDATE paper_accounts SET state = 'Active', reconciliation_required = false, sequence = 1, ledger_entry_count = 0, state_digest = repeat('1',64), audit_digest = repeat('1',64) WHERE account_id = 'rollout-probe' AND sequence = 0; ROLLBACK;"
            $r = Invoke-Pg 'psql.exe' $runtime @('-c', $write)
            Check 'paper_runtime: INSERT and the approved header UPDATE allowed (rolled back)' $r.Ok $r.Err
            $activityNow = Get-PaperContent $migrator
            Check 'nothing the probes did remains' ($(if ($WriterEnabled) { $activityNow.Sha256 -eq $contentAtStart.Sha256 } else { (Get-PaperActivity $migrator) -eq 0 }))
            $toProd = Invoke-Pg 'psql.exe' (Retarget $runtime) @('-c', 'select 1')
            Check 'paper_runtime cannot connect to Production (127.0.0.1:5432/ai_investment)' (-not $toProd.Ok)
        }

        # Migrator: manages the paper schema (rolled back), cannot create databases or roles.
        $m = Invoke-Pg 'psql.exe' $migrator @('-c', 'BEGIN; CREATE TABLE public.rollout_probe (x int); ALTER TABLE public.rollout_probe ADD COLUMN y int; DROP TABLE public.rollout_probe; ROLLBACK;')
        Check 'paper_migrator can manage the paper schema (rolled back)' $m.Ok
        $mdb = Invoke-Pg 'psql.exe' $migrator @('-c', 'CREATE DATABASE paper_probe_db'); $mrole = Invoke-Pg 'psql.exe' $migrator @('-c', 'CREATE ROLE paper_probe_role'); $msys = Invoke-Pg 'psql.exe' $migrator @('-c', 'ALTER SYSTEM SET work_mem = ''1MB''')
        Check 'paper_migrator cannot CREATE DATABASE, CREATE ROLE or ALTER SYSTEM' ((-not $mdb.Ok) -and (-not $mrole.Ok) -and (-not $msys.Ok))
        $mProd = Invoke-Pg 'psql.exe' (Retarget $migrator) @('-c', 'select 1')
        Check 'paper_migrator cannot connect to Production' (-not $mProd.Ok)

        Write-Host ("VERIFY      {0} failed" -f $failed)
        exit $failed
    }

    'RuntimeRehearsal' {
        Assert-PaperRolloutTarget
        $entry = $state['Backup_post16']
        if ($null -eq $entry -or $entry['File'] -ne $File -or -not $entry['RestoreVerified']) { Write-Host 'STOP: -File must be the restore-verified post16 backup.'; exit 60 }
        $policy = Get-Content -Raw $privilegePath | ConvertFrom-Json
        $admin = Get-Admin
        $runtime = Get-Runtime
        $name = New-DisposableName
        if ($name -notmatch '^ai_investment_penv1_[0-9a-f]{12}_disposable$') { throw 'refused: not a disposable name' }
        try {
            Sql $admin "create database ""$name"" owner paper_migrator" | Out-Null
            Sql $admin "revoke all on database ""$name"" from public; grant connect on database ""$name"" to paper_runtime" | Out-Null
            $r = Invoke-Pg 'pg_restore.exe' $migrator @('--no-owner', '--no-privileges', '--exit-on-error', '--dbname', $name, $File)
            if (-not $r.Ok) { Write-Host "FAILED: pg_restore: $($r.Err)"; exit 61 }
            $grantFile = Join-Path $repo 'artifacts\verify\paper-rollout-1-grants-rehearsal.sql'
            [IO.File]::WriteAllText($grantFile, (New-GrantSql $policy))
            $g = Invoke-Pg 'psql.exe' $migrator @('-f', $grantFile) -Database $name
            if (-not $g.Ok) { Write-Host "FAILED: grants: $($g.Err)"; exit 62 }
            $target = "Host=127.0.0.1;Port=$PaperPort;Database=$name;Username=$($runtime['username']);Password=$($runtime['password']);Pooling=false"
            $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
            foreach ($a in @('test', (Join-Path $repo 'tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj'), '-c', 'Release', '--nologo', '--filter', 'FullyQualifiedName~PaperRuntimePrivilegeRehearsalTests')) { $start.ArgumentList.Add($a) }
            $start.Environment['AIINV_PAPER_RUNTIME_REHEARSAL_DB'] = $target
            $start.Environment.Remove('AIINV_TEST_POSTGRES') | Out-Null
            $start.Environment.Remove('AIINV_DESIGNTIME_DB') | Out-Null
            $start.Environment['Providers__Eodhd__Enabled'] = 'false'; $start.Environment['Providers__SecEdgar__Enabled'] = 'false'
            $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
            $t = [System.Diagnostics.Process]::Start($start); $terr = $t.StandardError.ReadToEndAsync(); $tout = $t.StandardOutput.ReadToEnd(); $t.WaitForExit()
            $tout = $tout.Replace($runtime['password'], '***')
            $summary = (($tout -split "`n" | Where-Object { $_ -match 'Passed!|Failed!|Error Message|Assert' }) -join ' ').Trim()
            $rows = Get-Census $migrator -Database $name
            Write-Host "REHEARSAL   $name  as paper_runtime  exit=$($t.ExitCode)  $summary  paper-rows-written=$(($PaperTables | ForEach-Object { $rows.Rows[$_] } | Measure-Object -Sum).Sum)"
            if ($t.ExitCode -ne 0 -or $tout -notmatch 'Passed:\s+1,') { Write-Host $tout; exit 63 }
            $state['RuntimeRehearsal'] = @{ Database = $name; Passed = $true; PaperRows = ($PaperTables | ForEach-Object { $rows.Rows[$_] } | Measure-Object -Sum).Sum }
            Save-State $state
        }
        finally {
            if ($name -match '^ai_investment_penv1_[0-9a-f]{12}_disposable$') { Sql $admin "drop database if exists ""$name"" with (force)" | Out-Null; Write-Host "DROPPED     $name (disposable only)" }
            $admin = $null; $runtime = $null
        }
    }

    'AppStart' {
        Assert-PaperRolloutTarget
        $dll = Join-Path $repo 'src\AI.Investment.Api\bin\Release\net8.0\AI.Investment.Api.dll'
        if (-not (Test-Path $dll)) { Write-Host 'STOP: build the API in Release first.'; exit 70 }
        $before = Get-Census $migrator -Database $Database
        $contentBefore = Get-PaperContent $migrator -Database $Database
        $prodBefore = Get-Census $prod -Database $ProductionDatabase
        $key = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)).ToLowerInvariant()
        $appRuntime = Retarget-Database (Get-Runtime) $Database
        $rolloutDeclaration = Get-Content -Raw $declarationPath | ConvertFrom-Json
        $port = 5199
        $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
        $start.ArgumentList.Add($dll)
        $start.WorkingDirectory = Join-Path $repo 'src\AI.Investment.Api'
        # Development so the API's user-secrets load: they carry PaperEnvironment:DatabaseConnection (paper_runtime) AND the
        # machine's Production Database:ConnectionString - the deliberate decoy the guard must ignore.
        $env_ = @{
            'ASPNETCORE_ENVIRONMENT' = 'Development'; 'ASPNETCORE_URLS' = "http://127.0.0.1:$port"
            'Environment__Class' = 'ControlledPaperEnvironment'
            'PaperEnvironment__ExecutionMode' = 'Disabled'; 'PaperEnvironment__PaperRuntimeWriterEnabled' = 'false'
            'PaperEnvironment__RealSecurityPaperEnabled' = 'false'; 'PaperEnvironment__LiveVenueEnabled' = 'false'
            'PaperPersistence__ObservedAccountId' = $(if ($WriterEnabled -or $Database -ne $PaperDatabase) { 'controlled-paper-synthetic-1' } else { 'paper-rollout-observed' })
            'PaperEnvironment__DatabaseConnection' = "Host=127.0.0.1;Port=$PaperPort;Database=$Database;Username=$($appRuntime['username']);Password=$($appRuntime['password'])"
            'PaperEnvironment__ExpectedDatabaseName' = $Database
            'Providers__Eodhd__Enabled' = 'false'; 'Providers__SecEdgar__Enabled' = 'false'; 'Providers__PriceHistory__Enabled' = 'false'
            'DataPlane__SeedSourcesOnStartup' = 'false'; 'DataPlane__RunRetentionSweep' = 'false'
            'OperationsHost__RunCycles' = 'false'; 'OperationsHost__RunOutboxDispatcher' = 'false'
            'Operators__Accounts__0__Id' = 'rollout-observer'; 'Operators__Accounts__0__DisplayName' = 'Rollout observer'
            'Operators__Accounts__0__KeySha256' = (Sha256Text $key); 'Operators__Accounts__0__Privileges__0' = 'ViewPortfolio'
        }
        if ($WriterEnabled) {
            $env_['PaperEnvironment__ExecutionMode'] = 'Paper'; $env_['PaperEnvironment__PaperRuntimeWriterEnabled'] = 'true'
            $env_['PaperEnvironment__ClusterSystemIdentifier'] = "$($rolloutDeclaration.ClusterSystemIdentifier)"
            $env_['PaperEnvironment__ControlledPaperDeclarationPath'] = (Join-Path $repo 'declarations\deployment\paper-enablement-1-controlled-paper.json')
            $env_['Safety__KillSwitchEngaged'] = 'false'; $env_['Safety__Capabilities__0__Capability'] = 'SimulatedExecution'
            $env_['Safety__Capabilities__0__Enabled'] = 'true'; $env_['Safety__Capabilities__0__MaxAutoExecuteRiskTier'] = 'Medium'
        }
        foreach ($k in $env_.Keys) { $start.Environment[$k] = $env_[$k] }
        foreach ($k in @('AIINV_KILL_SWITCH', 'AIINV_DESIGNTIME_DB', 'Database__ConnectionString', 'AIINV_TEST_POSTGRES', 'AIINV_PAPER_MIGRATION_DB', 'Providers__Eodhd__ApiKey', 'EODHD_API_TOKEN')) { $start.Environment.Remove($k) | Out-Null }
        $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true; $start.UseShellExecute = $false
        $log = Join-Path $repo ('artifacts\verify\' + $(if ($WriterEnabled -or $Database -ne $PaperDatabase) { "paper-enablement-1-appstart-$($Database)-writer-$($WriterEnabled.IsPresent).log" } else { 'paper-rollout-1-appstart-host.log' }))
        $t0 = [DateTime]::UtcNow
        $proc = [System.Diagnostics.Process]::Start($start)
        $outTask = $proc.StandardOutput.ReadToEndAsync(); $errTask = $proc.StandardError.ReadToEndAsync()
        $client = [Net.Http.HttpClient]::new(); $client.Timeout = [TimeSpan]::FromSeconds(10)
        $live = $false
        for ($i = 0; $i -lt 60 -and -not $proc.HasExited; $i++) {
            try { if (($client.GetAsync("http://127.0.0.1:$port/health/live").Result).IsSuccessStatusCode) { $live = $true; break } } catch { }
            Start-Sleep -Milliseconds 500
        }
        $results = [ordered]@{}
        $peers = @()
        if ($live) {
            $ready = $client.GetAsync("http://127.0.0.1:$port/health/ready").Result
            $results['health/ready'] = [int]$ready.StatusCode
            $client.DefaultRequestHeaders.Add('X-Operator-Key', $key)
            foreach ($route in 'status', 'paper', 'risk') {
                $resp = $client.GetAsync("http://127.0.0.1:$port/api/observability/$route").Result
                $results[$route] = @{ Code = [int]$resp.StatusCode; Body = $resp.Content.ReadAsStringAsync().Result }
            }
            $anon = [Net.Http.HttpClient]::new(); $results['status-anonymous'] = [int]($anon.GetAsync("http://127.0.0.1:$port/api/observability/status").Result.StatusCode); $anon.Dispose()
            $post = $client.PostAsync("http://127.0.0.1:$port/api/observability/status", [Net.Http.StringContent]::new('{}')).Result
            $results['status-POST'] = [int]$post.StatusCode
            $peers = @(Get-NetTCPConnection -OwningProcess $proc.Id -ErrorAction SilentlyContinue | Where-Object { $_.RemotePort -ne 0 } | ForEach-Object { "$($_.RemoteAddress):$($_.RemotePort)" } | Sort-Object -Unique)
        }
        $client.Dispose(); $key = $null; $appRuntime = $null; $env_ = $null
        if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force; $proc.WaitForExit() }
        $t1 = [DateTime]::UtcNow
        [IO.File]::WriteAllText($log, ($outTask.Result + "`n" + $errTask.Result))
        $after = Get-Census $migrator -Database $Database
        $contentAfter = Get-PaperContent $migrator -Database $Database
        $prodAfter = Get-Census $prod -Database $ProductionDatabase
        $hostLog = $outTask.Result + $errTask.Result
        Write-Host "APPSTART    database=$Database writer=$($WriterEnabled.IsPresent) paper-content before=$($contentBefore.Sha256) after=$($contentAfter.Sha256) equal=$($contentBefore.Sha256 -eq $contentAfter.Sha256)"
        Write-Host ("APPSTART    live={0} ran_ms={1:N0} health/ready={2} status={3} paper={4} risk={5} anonymous={6} POST={7}" -f $live, ($t1 - $t0).TotalMilliseconds, $results['health/ready'], $results['status'].Code, $results['paper'].Code, $results['risk'].Code, $results['status-anonymous'], $results['status-POST'])
        foreach ($route in 'status', 'paper', 'risk') { if ($results.Contains($route)) { Write-Host "BODY $route  $($results[$route].Body)" } }
        Write-Host "TCP PEERS   $($peers -join ', ')"
        Write-Host "CENSUS      paper before=$($before.CensusSha256) after=$($after.CensusSha256) equal=$($before.CensusSha256 -eq $after.CensusSha256) migrations=$($after.Migrations)"
        Write-Host "CENSUS      production before=$($prodBefore.CensusSha256) after=$($prodAfter.CensusSha256) equal=$($prodBefore.CensusSha256 -eq $prodAfter.CensusSha256) migrations=$($prodAfter.Migrations)"
        Write-Host "HOST LOG    permission-denied=$(([regex]::Matches($hostLog, '(?i)permission denied')).Count) migrate-mentions=$(([regex]::Matches($hostLog, '(?i)Applying migration')).Count) errors=$(([regex]::Matches($hostLog, '(?m)^\s*(fail|crit):|\[ERR\]|\[FTL\]')).Count)"
        $state["AppStart_$($Database)_$($WriterEnabled.IsPresent)"] = @{ Live = $live; ContentEqual = ($contentBefore.Sha256 -eq $contentAfter.Sha256); Content = $contentAfter.Sha256; Results = $results; Peers = $peers; PaperCensusEqual = ($before.CensusSha256 -eq $after.CensusSha256); ProductionCensusEqual = ($prodBefore.CensusSha256 -eq $prodAfter.CensusSha256); Migrations = $after.Migrations }
        Save-State $state
    }

    'Disposable' {
        Assert-PaperRolloutTarget
        $entry = $state.Values | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('File') -and $_['File'] -eq $File } | Select-Object -First 1
        if ($null -eq $entry -or -not $entry['RestoreVerified']) { Write-Host 'STOP: -File must be a restore-verified backup recorded by this script.'; exit 80 }
        $admin = Get-Admin
        $name = New-DisposableName
        if ($name -notmatch $DisposablePattern) { throw 'refused: not a disposable name' }
        Sql $admin "create database ""$name"" owner paper_migrator" | Out-Null
        Sql $admin "revoke all on database ""$name"" from public; grant connect on database ""$name"" to paper_runtime" | Out-Null
        $admin = $null
        $r = Invoke-Pg 'pg_restore.exe' $migrator @('--no-owner', '--no-privileges', '--exit-on-error', '--dbname', $name, $File)
        if (-not $r.Ok) { Write-Host "FAILED: pg_restore: $($r.Err)"; exit 81 }
        Grant-Disposable $name
        $c = Get-Census $migrator -Database $name
        Write-Host "DISPOSABLE  $name  from=$(Split-Path -Leaf $File)  migrations=$($c.Migrations)  paper-content=$((Get-PaperContent $migrator -Database $name).Sha256)"
        $state["Disposable_$name"] = @{ Database = $name; From = $File; CreatedUtc = [DateTime]::UtcNow.ToString('o') }
        Save-State $state
    }

    'DropDisposable' {
        Assert-PaperRolloutTarget
        if ($Database -notmatch $DisposablePattern) { Refuse "DropDisposable acts on a disposable database only, never $Database" }
        $admin = Get-Admin
        if ($Database -match $DisposablePattern) { Sql $admin "drop database if exists ""$Database"" with (force)" | Out-Null; Write-Host "DROPPED     $Database (disposable only)" }
        $admin = $null
        $state.Remove("Disposable_$Database"); Save-State $state
    }

    'ResetDisposable' {
        Assert-PaperRolloutTarget
        if ($Database -notmatch $DisposablePattern) { Refuse "the reset is rehearsed on a disposable database only, never $Database" }
        $before = Get-PaperContent $migrator -Database $Database
        $admin = Get-Admin
        if ($Database -match $DisposablePattern) { Sql $admin "drop database if exists ""$Database"" with (force)" | Out-Null }
        Sql $admin "create database ""$Database"" owner paper_migrator" | Out-Null
        Sql $admin "revoke all on database ""$Database"" from public; grant connect on database ""$Database"" to paper_runtime" | Out-Null
        $admin = $null
        $r = Invoke-Pg 'pg_restore.exe' $migrator @('--no-owner', '--no-privileges', '--exit-on-error', '--dbname', $Database, $File)
        if (-not $r.Ok) { Write-Host "FAILED: pg_restore: $($r.Err)"; exit 82 }
        Grant-Disposable $Database
        $c = Get-Census $migrator -Database $Database
        $after = Get-PaperContent $migrator -Database $Database
        Write-Host "RESET       $Database  before=$($before.Sha256)  after=$($after.Sha256)  migrations=$($c.Migrations)  paper-activity=$(Get-PaperActivity $migrator -Database $Database)  from=$(Split-Path -Leaf $File)"
    }

    'SoakGenerate' {
        Assert-PaperRolloutTarget
        $dir = Join-Path $repo 'artifacts\verify\paper-soak-1'
        if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $start = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
        foreach ($a in @('test', (Join-Path $repo 'tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj'), '-c', 'Release', '--no-build', '--nologo', '--filter', 'FullyQualifiedName~PaperSoakTests.Generate_the_layer_C', '--logger', 'console;verbosity=detailed')) { $start.ArgumentList.Add($a) }
        $start.Environment['AIINV_PAPER_SOAK_GENERATE'] = (Join-Path $dir "soak-declaration-$SoakAccount.json")
        $start.Environment['AIINV_PAPER_SOAK_ACCOUNT'] = $SoakAccount
        foreach ($k in @('AIINV_TEST_POSTGRES', 'AIINV_DESIGNTIME_DB', 'AIINV_PAPER_MIGRATION_DB')) { $start.Environment.Remove($k) | Out-Null }
        $start.RedirectStandardOutput = $true; $start.UseShellExecute = $false
        $g = [System.Diagnostics.Process]::Start($start); $out = $g.StandardOutput.ReadToEnd(); $g.WaitForExit()
        ($out -split "`n" | Where-Object { $_ -match 'declaration |Passed:|Failed:' }) | ForEach-Object { Write-Host ("GENERATE    " + $_.Trim()) }
        if ($g.ExitCode -ne 0) { exit 95 }
        Write-Host "GENERATE    $SoakAccount file sha256=$(Sha256File (Join-Path $dir "soak-declaration-$SoakAccount.json"))"
    }

    'SoakLayerB' {
        Assert-PaperRolloutTarget
        if ($Database -notmatch $DisposablePattern) { Refuse 'Layer B runs on a disposable paper-cluster copy only' }
        $dir = Join-Path $repo 'artifacts\verify\paper-soak-1'
        Invoke-HarnessLifecycle 'FullyQualifiedName~PaperSoakTests.Layer_B' @{ AIINV_PAPER_SOAK_LAYER_B = (Join-Path $dir 'layer-b.json') } 'SoakLayerB' 'tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj'
    }

    'SoakLayerC' {
        Assert-PaperRolloutTarget
        if ($Database -ne $PaperDatabase) { Refuse 'Layer C runs on ai_investment_paper' }
        $dir = Join-Path $repo 'artifacts\verify\paper-soak-1'
        $soakDeclaration = Join-Path $dir "soak-declaration-$SoakAccount.json"
        $dir = Join-Path $dir $SoakAccount; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        if (-not (Test-Path $soakDeclaration)) { Write-Host 'STOP: run -Step SoakGenerate first.'; exit 96 }
        $rolloutDeclaration = Get-Content -Raw $declarationPath | ConvertFrom-Json
        # The long-running API process: writer enabled, observing the soak account; it serves the dashboard while the harness writes.
        $dll = Join-Path $repo 'src\AI.Investment.Api\bin\Release\net8.0\AI.Investment.Api.dll'
        $apiKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)).ToLowerInvariant()
        $apiRuntime = Get-Runtime
        $apiStart = New-Object System.Diagnostics.ProcessStartInfo 'dotnet'
        $apiStart.ArgumentList.Add($dll); $apiStart.WorkingDirectory = Join-Path $repo 'src\AI.Investment.Api'
        $apiEnv = @{
            'ASPNETCORE_ENVIRONMENT' = 'Development'; 'ASPNETCORE_URLS' = 'http://127.0.0.1:5198'; 'Environment__Class' = 'ControlledPaperEnvironment'
            'PaperEnvironment__DatabaseConnection' = "Host=127.0.0.1;Port=$PaperPort;Database=$PaperDatabase;Username=$($apiRuntime['username']);Password=$($apiRuntime['password'])"
            'PaperEnvironment__ExecutionMode' = 'Paper'; 'PaperEnvironment__PaperRuntimeWriterEnabled' = 'true'; 'PaperEnvironment__RealSecurityPaperEnabled' = 'false'; 'PaperEnvironment__LiveVenueEnabled' = 'false'
            'PaperEnvironment__ClusterSystemIdentifier' = "$($rolloutDeclaration.ClusterSystemIdentifier)"; 'PaperEnvironment__ControlledPaperDeclarationPath' = $soakDeclaration
            'PaperPersistence__ObservedAccountId' = $SoakAccount
            'Safety__KillSwitchEngaged' = 'false'; 'Safety__Capabilities__0__Capability' = 'SimulatedExecution'; 'Safety__Capabilities__0__Enabled' = 'true'; 'Safety__Capabilities__0__MaxAutoExecuteRiskTier' = 'Medium'
            'Providers__Eodhd__Enabled' = 'false'; 'Providers__SecEdgar__Enabled' = 'false'; 'Providers__PriceHistory__Enabled' = 'false'
            'DataPlane__SeedSourcesOnStartup' = 'false'; 'DataPlane__RunRetentionSweep' = 'false'; 'OperationsHost__RunCycles' = 'false'; 'OperationsHost__RunOutboxDispatcher' = 'false'
            'Operators__Accounts__0__Id' = 'soak-observer'; 'Operators__Accounts__0__DisplayName' = 'Soak observer'; 'Operators__Accounts__0__KeySha256' = (Sha256Text $apiKey); 'Operators__Accounts__0__Privileges__0' = 'ViewPortfolio'
        }
        foreach ($k in $apiEnv.Keys) { $apiStart.Environment[$k] = $apiEnv[$k] }
        foreach ($k in @('AIINV_KILL_SWITCH', 'AIINV_DESIGNTIME_DB', 'Database__ConnectionString', 'AIINV_TEST_POSTGRES', 'AIINV_PAPER_MIGRATION_DB', 'Providers__Eodhd__ApiKey', 'EODHD_API_TOKEN')) { $apiStart.Environment.Remove($k) | Out-Null }
        $apiStart.RedirectStandardOutput = $true; $apiStart.RedirectStandardError = $true; $apiStart.UseShellExecute = $false
        $api = [System.Diagnostics.Process]::Start($apiStart)
        $apiOut = $api.StandardOutput.ReadToEndAsync(); $apiErr = $api.StandardError.ReadToEndAsync()
        $apiEnv = $null; $apiRuntime = $null
        $http = [Net.Http.HttpClient]::new(); $http.Timeout = [TimeSpan]::FromSeconds(30)
        for ($i = 0; $i -lt 60; $i++) { try { if ($http.GetAsync('http://127.0.0.1:5198/health/live').Result.IsSuccessStatusCode) { break } } catch { }; Start-Sleep -Milliseconds 500 }
        $http.DefaultRequestHeaders.Add('X-Operator-Key', $apiKey); $apiKey = $null
        $script:soakSamples = [System.Collections.Generic.List[object]]::new(); $script:lastSample = [DateTime]::MinValue; $script:apiPeers = [System.Collections.Generic.HashSet[string]]::new()
        $script:phaseLabel = 'warmup'
        $sampler = {
            if (([DateTime]::UtcNow - $script:lastSample).TotalSeconds -lt 2) { return }
            $script:lastSample = [DateTime]::UtcNow
            $w = [Diagnostics.Stopwatch]::StartNew(); $ok = $true
            foreach ($route in 'status', 'paper', 'risk') { try { if (-not $http.GetAsync("http://127.0.0.1:5198/api/observability/$route").Result.IsSuccessStatusCode) { $ok = $false } } catch { $ok = $false } }
            $ms = $w.Elapsed.TotalMilliseconds
            $api.Refresh()
            $act = Sql $migrator "select count(*)||'|'||count(*) filter (where state = 'active')||'|'||count(*) filter (where state like 'idle in transaction%')||'|'||count(*) filter (where xact_start < now() - interval '30 seconds') from pg_stat_activity where datname = current_database()" -ReadOnly
            $a = $act -split '\|'
            foreach ($c in @(Get-NetTCPConnection -OwningProcess $api.Id -ErrorAction SilentlyContinue | Where-Object { $_.RemotePort -ne 0 })) { [void]$script:apiPeers.Add("$($c.RemoteAddress):$($c.RemotePort)") }
            $script:soakSamples.Add([ordered]@{ at = [DateTime]::UtcNow.ToString('o'); phase = $script:phaseLabel; dashboardOk = $ok; dashboardMs = [Math]::Round($ms, 2); apiWorkingSet = $api.WorkingSet64; apiPrivate = $api.PrivateMemorySize64; apiThreads = $api.Threads.Count; apiHandles = $api.HandleCount; dbSessions = [int]$a[0]; dbActive = [int]$a[1]; dbIdleInTransaction = [int]$a[2]; dbLongTransactions = [int]$a[3] })
        }
        $script:lastSample = [DateTime]::MinValue; & $sampler
        try {
            foreach ($ph in 1..5) {
                $script:Phase = $ph; $Phase = $ph; $script:phaseLabel = "phase$ph"
                Invoke-HarnessLifecycle 'FullyQualifiedName~PaperSoakHarnessTests.One_soak_lifecycle' @{ AIINV_PAPER_SOAK_PHASE = "$ph"; AIINV_PAPER_SOAK_DECLARATION = $soakDeclaration; AIINV_PAPER_SOAK_OUT = $dir; AIINV_PAPER_SOAK_ACCOUNT = $SoakAccount } "SoakC-P$ph" 'tests\AI.Investment.Api.Tests\AI.Investment.Api.Tests.csproj' $sampler
            }
            # Idle tail: the API stays up with no writer activity; samples keep coming.
            $script:phaseLabel = 'idle'
            $idleUntil = [DateTime]::UtcNow.AddSeconds(90)
            while ([DateTime]::UtcNow -lt $idleUntil) { & $sampler; Start-Sleep -Milliseconds 500 }
        }
        finally {
            $http.Dispose()
            if (-not $api.HasExited) { Stop-Process -Id $api.Id -Force; $api.WaitForExit() }
            $hostLog = ($apiOut.Result + "`n" + $apiErr.Result)
            [IO.File]::WriteAllText((Join-Path $dir 'layer-c-api.log'), $hostLog)
            $soakJson = [ordered]@{ samples = $script:soakSamples; apiPeers = @($script:apiPeers) } | ConvertTo-Json -Depth 6
            [IO.File]::WriteAllText((Join-Path $dir 'layer-c-samples.json'), $soakJson)
            Write-Host "SOAK C      samples=$($script:soakSamples.Count) api-peers=[$(@($script:apiPeers | Sort-Object) -join ', ')] api-log errors=$(([regex]::Matches($hostLog, '(?m)^\s*(fail|crit):|\[ERR\]|\[FTL\]|Unhandled|OutOfMemory')).Count)"
        }
    }

    'SoakContinue' {
        Assert-PaperRolloutTarget
        if ($Database -notmatch $DisposablePattern) { Refuse 'the continuation runs on a disposable restore only' }
        $dir = Join-Path $repo 'artifacts\verify\paper-soak-1'
        $Phase = 6
        Invoke-HarnessLifecycle 'FullyQualifiedName~PaperSoakHarnessTests.One_soak_lifecycle' @{ AIINV_PAPER_SOAK_PHASE = '6'; AIINV_PAPER_SOAK_DECLARATION = (Join-Path $dir "soak-declaration-$SoakAccount.json"); AIINV_PAPER_SOAK_OUT = (Join-Path $dir $SoakAccount); AIINV_PAPER_SOAK_ACCOUNT = $SoakAccount } 'SoakC-P6'
    }
    'Rehearse17' {
        Assert-PaperRolloutTarget
        $m = Get-Manifest17
        $real = Get-Census $migrator
        if ($real.Migrations -ne 16) { Write-Host "STOP: ai_investment_paper is expected at 16 (found $($real.Migrations)); this stage never migrates it."; exit 126 }
        $dir = Join-Path $repo 'artifacts\verify\paper-hardening-1a'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $rt = Get-Runtime
        $a = $null; $b = $null
        $result = [ordered]@{ From = (Split-Path -Leaf $File); FromSha256 = (Sha256File $File) }
        try {
            # ---- disposable A: 16 -> 17 on a copy of the real environment --------------------------------------
            $a = New-Disposable17 $File
            $c16 = Get-Census $migrator -Database $a
            $content16 = Get-PaperContent $migrator -Database $a
            $schema16 = Get-SchemaFingerprint $migrator -Database $a
            $digests = Sql $migrator "select string_agg(account_id||'='||state_digest||'/'||audit_digest, ';' order by account_id) from paper_accounts" -ReadOnly -Database $a
            $v1 = Sql $migrator "select count(distinct (account_id, sequence))||'/'||count(*) from paper_reconciliation_items" -ReadOnly -Database $a
            Write-Host "A16         $a  migrations=$($c16.Migrations)  rows=$($c16.TotalRows)  paper-content=$($content16.Sha256)  schema=$($schema16.Sha256)/$($schema16.Lines)  v1-reconciliations/items=$v1"
            $ms = Invoke-Apply17 $a
            $c17 = Get-Census $migrator -Database $a
            $content17 = Get-PaperContent $migrator -Database $a
            $digests17 = Sql $migrator "select string_agg(account_id||'='||state_digest||'/'||audit_digest, ';' order by account_id) from paper_accounts" -ReadOnly -Database $a
            $guard = Sql $migrator "select count(*) from pg_trigger where tgname in ('trg_ledger_entries_paper_marker_guard','trg_position_events_paper_marker_guard') and tgenabled = 'O'" -ReadOnly -Database $a
            $v2 = Sql $migrator 'select count(*) from paper_reconciliations' -ReadOnly -Database $a
            $preserved = @($c16.Rows.Keys | Where-Object { $_ -ne '__EFMigrationsHistory' -and $c16.Rows[$_] -ne $c17.Rows[$_] })
            $ok = ($c17.Migrations -eq 17) -and ($c17.LastMigration -eq $Migration17) -and ($content17.Sha256 -eq $content16.Sha256) -and ($digests17 -eq $digests) -and ($guard -eq '2') -and ($v2 -eq '0') -and ($preserved.Count -eq 0) -and ($c17.Rows['__EFMigrationsHistory'] -eq $c16.Rows['__EFMigrationsHistory'] + 1)
            Write-Host ("A17         applied 16->17 in {0:N0} ms  migrations={1} last={2}  tables={3}  paper-content-equal={4}  account-digests-equal={5}  guard-triggers={6}  v2-rows={7}  changed-tables={8}" -f $ms, $c17.Migrations, $c17.LastMigration, $c17.Tables, ($content17.Sha256 -eq $content16.Sha256), ($digests17 -eq $digests), $guard, $v2, $preserved.Count)
            $result['A'] = @{ Migrations16 = $c16.Migrations; Migrations17 = $c17.Migrations; ApplyMs = $ms; PaperContent = $content16.Sha256; PaperContentEqual = ($content17.Sha256 -eq $content16.Sha256); AccountDigestsEqual = ($digests17 -eq $digests); GuardTriggers = $guard; V2Rows = $v2; V1 = $v1; ChangedTables = $preserved.Count }
            if (-not $ok) { Write-Host 'STOP RED: migration 17 changed existing paper state or did not install exactly.'; exit 127 }

            # ---- as paper_runtime: every account reloads unchanged, V2 continues; then the real-role marker guard ---
            $runtimeCs = "Host=127.0.0.1;Port=$PaperPort;Database=$a;Username=$($rt['username']);Password=$($rt['password']);Pooling=false"
            $ownerCs = "Host=127.0.0.1;Port=$PaperPort;Database=$a;Username=$($migrator['username']);Password=$($migrator['password']);Pooling=false"
            Invoke-GatedTests 'FullyQualifiedName~PaperHardening1ARehearsalTests' @{ AIINV_PAPER_REHEARSAL_DB = $runtimeCs; AIINV_PAPER_REHEARSAL_EXPECTED = $digests } 'rehearsal-17' @($rt['password'])
            Invoke-GatedTests 'FullyQualifiedName~PaperMarkerGuardTests' @{ AIINV_PAPER_MARKER_DB = $runtimeCs; AIINV_PAPER_MARKER_OWNER_DB = $ownerCs } 'marker-guard' @($rt['password'], $migrator['password'])
            $runtimeCs = $null; $ownerCs = $null

            # ---- the downgrade with V2 evidence present refuses and changes nothing -------------------------------
            $withV2 = (Get-PaperContent $migrator -Database $a).Sha256 + '|' + (Sql $migrator 'select count(*) from paper_reconciliations' -ReadOnly -Database $a)
            $down = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Down.Path)) -Database $a
            $afterRefusal = (Get-PaperContent $migrator -Database $a).Sha256 + '|' + (Sql $migrator 'select count(*) from paper_reconciliations' -ReadOnly -Database $a)
            $refused = (-not $down.Ok) -and ($down.Err -match 'PaperHardening1ARollbackRefused') -and ($withV2 -eq $afterRefusal) -and ((Get-Census $migrator -Database $a).Migrations -eq 17)
            Write-Host "ROLLBACK-A  with V2 evidence: refused=$refused  unchanged=$($withV2 -eq $afterRefusal)  ($((($down.Err -split "`n") | Select-String 'PaperHardening1ARollbackRefused' | Select-Object -First 1)))"
            $result['RollbackWithV2'] = @{ Refused = $refused; Unchanged = ($withV2 -eq $afterRefusal) }
            if (-not $refused) { Write-Host 'STOP RED: a downgrade with V2 evidence was not refused.'; exit 128 }

            # ---- disposable B: 16 -> 17 -> 16 with no V2 evidence is clean --------------------------------------
            $b = New-Disposable17 $File -Apply17
            $down = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Down.Path)) -Database $b
            $cb = Get-Census $migrator -Database $b
            $schemaB = Get-SchemaFingerprint $migrator -Database $b
            $contentB = Get-PaperContent $migrator -Database $b
            $clean = $down.Ok -and ($cb.Migrations -eq 16) -and ($cb.CensusSha256 -eq $c16.CensusSha256) -and ($schemaB.Sha256 -eq $schema16.Sha256) -and ($contentB.Sha256 -eq $content16.Sha256)
            Write-Host "ROLLBACK-B  without V2 evidence: exit-ok=$($down.Ok) migrations=$($cb.Migrations) census-equal-16=$($cb.CensusSha256 -eq $c16.CensusSha256) schema-equal-16=$($schemaB.Sha256 -eq $schema16.Sha256) content-equal=$($contentB.Sha256 -eq $content16.Sha256)"
            $result['RollbackWithoutV2'] = @{ Clean = $clean; Migrations = $cb.Migrations; CensusEqual = ($cb.CensusSha256 -eq $c16.CensusSha256); SchemaEqual = ($schemaB.Sha256 -eq $schema16.Sha256); ContentEqual = ($contentB.Sha256 -eq $content16.Sha256) }
            if (-not $clean) { Write-Host 'STOP RED: the clean 17 -> 16 downgrade did not restore the migration-16 state exactly.'; exit 129 }
        }
        finally {
            if ($a) { Drop-Disposable $a }
            if ($b) { Drop-Disposable $b }
            $rt = $null
            $after = Get-Census $migrator
            Write-Host "REAL PAPER  migrations=$($after.Migrations) last=$($after.LastMigration) census=$($after.CensusSha256) (before $($real.CensusSha256))"
            $result['RealPaper'] = @{ MigrationsBefore = $real.Migrations; MigrationsAfter = $after.Migrations; CensusUnchanged = ($after.CensusSha256 -eq $real.CensusSha256) }
            [IO.File]::WriteAllText((Join-Path $dir 'rehearse-17.json'), ($result | ConvertTo-Json -Depth 6))
            $state['Rehearse17'] = $result; Save-State $state
        }
    }

    'SoakHardening' {
        Assert-PaperRolloutTarget
        $m = Get-Manifest17
        $dir = Join-Path $repo 'artifacts\verify\paper-hardening-1a'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $name = $null
        try {
            $name = New-Disposable17 $File -Apply17
            $Database = $name
            Write-Host "SOAK-H      $name  migrations=$((Get-Census $migrator -Database $name).Migrations)  from=$(Split-Path -Leaf $File)"
            Invoke-HarnessLifecycle 'FullyQualifiedName~PaperSoakTests.Hardening_soak' @{ AIINV_PAPER_HARDENING_SOAK = (Join-Path $dir 'hardening-soak.json') } 'SoakHardening' 'tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj'
            $down = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Down.Path)) -Database $name
            Write-Host "SOAK-H      downgrade after the soak's V2 evidence: refused=$((-not $down.Ok) -and ($down.Err -match 'PaperHardening1ARollbackRefused'))"
        }
        finally {
            if ($name) { Drop-Disposable $name }
        }
    }
    'Rehearse18' {
        Assert-PaperRolloutTarget
        $m18 = Get-Manifest18
        $m17 = Get-Manifest17
        $real = Get-Census $migrator
        if ($real.Migrations -ne 16) { Write-Host "STOP: ai_investment_paper is expected at 16 (found $($real.Migrations)); this stage never migrates it."; exit 133 }
        $dir = Join-Path $repo 'artifacts\verify\paper-hardening-1b-impl'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $rt = Get-Runtime
        $a = $null; $b = $null; $c = $null
        $result = [ordered]@{ From = (Split-Path -Leaf $File); FromSha256 = (Sha256File $File) }
        try {
            # ---- disposable A: the real environment's copy, 16 -> 17 -> 18 ----------------------------------------------
            $a = New-Disposable17 $File
            $c16 = Get-Census $migrator -Database $a
            $content16 = Get-PaperContent $migrator -Database $a
            $economic16 = Get-EconomicContent $a
            $digests16 = Get-AccountDigests $a
            $accounts = @((Sql $migrator 'select string_agg(account_id, '','' order by account_id) from paper_accounts' -ReadOnly -Database $a) -split ',' | Where-Object { $_ })
            Write-Host "A16         $a  migrations=$($c16.Migrations)  rows=$($c16.TotalRows)  accounts=$($accounts.Count) [$($accounts -join ', ')]  paper-content=$($content16.Sha256)"
            $ms17 = Invoke-Apply17 $a
            $c17 = Get-Census $migrator -Database $a
            $content17 = Get-PaperContent $migrator -Database $a
            $ok17 = ($c17.Migrations -eq 17) -and ($content17.Sha256 -eq $content16.Sha256) -and ((Get-AccountDigests $a) -eq $digests16)
            Write-Host ("A17         applied 16->17 in {0:N0} ms  migrations={1}  paper-content-equal={2}  account-headers-equal={3}" -f $ms17, $c17.Migrations, ($content17.Sha256 -eq $content16.Sha256), ((Get-AccountDigests $a) -eq $digests16))
            if (-not $ok17) { Write-Host 'STOP RED: migration 17 changed existing paper state.'; exit 134 }
            $ms18 = Invoke-Apply18 $a
            $c18 = Get-Census $migrator -Database $a
            $economic18 = Get-EconomicContent $a
            $v1 = Sql $migrator 'select count(*) from paper_accounts where digest_version = 1 and last_snapshot_sequence = 0 and history_head is null and state_digest_v2 is null' -ReadOnly -Database $a
            $fabricated = Sql $migrator 'select (select count(*) from paper_account_snapshots) + (select count(*) from paper_account_digest_transitions)' -ReadOnly -Database $a
            $changed = @($c17.Rows.Keys | Where-Object { $_ -ne '__EFMigrationsHistory' -and $c17.Rows[$_] -ne $c18.Rows[$_] })
            $ok18 = ($c18.Migrations -eq 18) -and ($c18.LastMigration -eq $Migration18) -and ($economic18 -eq $economic16) -and ((Get-AccountDigests $a) -eq $digests16) -and ($v1 -eq "$($accounts.Count)") -and ($fabricated -eq '0') -and ($changed.Count -eq 0)
            Write-Host ("A18         applied 17->18 in {0:N0} ms  migrations={1} last={2}  economic-content-equal={3}  account-headers-equal={4}  accounts-still-v1={5}/{6}  snapshots+anchors={7}  changed-tables={8}" -f $ms18, $c18.Migrations, $c18.LastMigration, ($economic18 -eq $economic16), ((Get-AccountDigests $a) -eq $digests16), $v1, $accounts.Count, $fabricated, $changed.Count)
            $result['A'] = [ordered]@{ Accounts = $accounts; Migrations16 = $c16.Migrations; Apply17Ms = $ms17; Apply18Ms = $ms18; Migrations18 = $c18.Migrations; PaperContent = $content16.Sha256; EconomicContent = $economic16; EconomicContentEqual = ($economic18 -eq $economic16); AccountHeadersEqual = ((Get-AccountDigests $a) -eq $digests16); AccountsStillV1 = $v1; Fabricated = $fabricated; ChangedTables = $changed.Count }
            if (-not $ok18) { Write-Host 'STOP RED: migration 18 changed existing paper state, transitioned an account or fabricated a snapshot.'; exit 135 }

            # ---- every account: verify @1, transition (operator role), verify @2 (paper_runtime); then restarts --------------
            $runtimeCs = "Host=127.0.0.1;Port=$PaperPort;Database=$a;Username=$($rt['username']);Password=$($rt['password']);Pooling=false"
            $ownerCs = "Host=127.0.0.1;Port=$PaperPort;Database=$a;Username=$($migrator['username']);Password=$($migrator['password']);Pooling=false"
            $out = Join-Path $dir 'rehearse-18-accounts.json'
            $envT = @{ AIINV_PAPER_REHEARSAL18_RUNTIME_DB = $runtimeCs; AIINV_PAPER_REHEARSAL18_OPERATOR_DB = $ownerCs; AIINV_PAPER_REHEARSAL18_OUTPUT = $out; AIINV_PAPER_REHEARSAL18_PHASE = 'transition' }
            Invoke-GatedTests 'FullyQualifiedName~PaperHardening1BRehearsalTests' $envT 'rehearse-18-transition' @($rt['password'], $migrator['password']) 'artifacts\verify\paper-hardening-1b-impl'
            foreach ($i in 1..3) {
                $envT['AIINV_PAPER_REHEARSAL18_PHASE'] = 'restart'
                Invoke-GatedTests 'FullyQualifiedName~PaperHardening1BRehearsalTests' $envT "rehearse-18-restart-$i" @($rt['password'], $migrator['password']) 'artifacts\verify\paper-hardening-1b-impl'
            }
            $anchors = Sql $migrator 'select count(*) from paper_account_digest_transitions' -ReadOnly -Database $a
            $frozen = Sql $migrator "select count(*) from paper_accounts a join paper_account_digest_transitions t using (account_id) where a.digest_version = 2 and a.state_digest = t.v1_state_digest and a.audit_digest = t.v1_audit_digest" -ReadOnly -Database $a
            # The transitions write anchors, snapshots and the header's @2 columns only: every economic row is unchanged.
            $economicAfter = Get-EconomicContent $a
            Write-Host "A-TRANS     accounts=$($accounts.Count) anchors=$anchors v1-evidence-frozen=$frozen economic-content-unchanged=$($economicAfter -eq $economic16)"
            $result['Transitions'] = [ordered]@{ Accounts = $accounts.Count; Anchors = $anchors; V1EvidenceFrozen = $frozen; EconomicContentUnchanged = ($economicAfter -eq $economic16); Restarts = 3 }
            if ($anchors -ne "$($accounts.Count)" -or $frozen -ne "$($accounts.Count)" -or $economicAfter -ne $economic16) { Write-Host 'STOP RED: the transitions did not preserve the evidence and every economic row.'; exit 136 }

            # ---- the downgrade with @2 data refuses and changes nothing --------------------------------------------------
            $before = (Get-PaperContent $migrator -Database $a).Sha256 + '|' + $anchors + '|' + (Sql $migrator 'select count(*) from paper_account_snapshots' -ReadOnly -Database $a)
            $down = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m18.ReviewedScripts.Down.Path)) -Database $a
            $after = (Get-PaperContent $migrator -Database $a).Sha256 + '|' + (Sql $migrator 'select count(*) from paper_account_digest_transitions' -ReadOnly -Database $a) + '|' + (Sql $migrator 'select count(*) from paper_account_snapshots' -ReadOnly -Database $a)
            $refused = (-not $down.Ok) -and ($down.Err -match 'PaperHardening1BRollbackRefusedAfterV2Transition') -and ($before -eq $after) -and ((Get-Census $migrator -Database $a).Migrations -eq 18)
            Write-Host "ROLLBACK-A  after the transitions: refused=$refused  unchanged=$($before -eq $after)"
            $result['RollbackAfterTransition'] = @{ Refused = $refused; Unchanged = ($before -eq $after) }
            if (-not $refused) { Write-Host 'STOP RED: a downgrade after @2 transitions was not refused.'; exit 137 }
            $runtimeCs = $null; $ownerCs = $null; $envT = $null

            # ---- disposable B: the policy-3 runtime privilege rehearsal ----------------------------------------------------
            $b = New-Disposable17 $File -Apply17
            Invoke-Apply18 $b | Out-Null
            $runtimeB = "Host=127.0.0.1;Port=$PaperPort;Database=$b;Username=$($rt['username']);Password=$($rt['password']);Pooling=false"
            $ownerB = "Host=127.0.0.1;Port=$PaperPort;Database=$b;Username=$($migrator['username']);Password=$($migrator['password']);Pooling=false"
            Invoke-GatedTests 'FullyQualifiedName~PaperRuntimePrivilegeRehearsalTests' @{ AIINV_PAPER_RUNTIME_REHEARSAL_DB = $runtimeB; AIINV_PAPER_OPERATOR_REHEARSAL_DB = $ownerB } 'runtime-privileges-18' @($rt['password'], $migrator['password']) 'artifacts\verify\paper-hardening-1b-impl'
            $runtimeB = $null; $ownerB = $null
            $result['RuntimePrivileges18'] = 'Passed'

            # ---- disposable C: 16 -> 17 -> 18 -> 17 with no @2 data is clean ----------------------------------------------
            $c = New-Disposable17 $File -Apply17
            $c17c = Get-Census $migrator -Database $c
            $schema17 = Get-SchemaFingerprint $migrator -Database $c
            Invoke-Apply18 $c | Out-Null
            $down = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m18.ReviewedScripts.Down.Path)) -Database $c
            $cc = Get-Census $migrator -Database $c
            $schemaC = Get-SchemaFingerprint $migrator -Database $c
            $contentC = Get-PaperContent $migrator -Database $c
            $clean = $down.Ok -and ($cc.Migrations -eq 17) -and ($cc.CensusSha256 -eq $c17c.CensusSha256) -and ($schemaC.Sha256 -eq $schema17.Sha256) -and ($contentC.Sha256 -eq $content16.Sha256)
            Write-Host "ROLLBACK-C  without @2 data: exit-ok=$($down.Ok) migrations=$($cc.Migrations) census-equal-17=$($cc.CensusSha256 -eq $c17c.CensusSha256) schema-equal-17=$($schemaC.Sha256 -eq $schema17.Sha256) content-equal=$($contentC.Sha256 -eq $content16.Sha256)"
            $result['RollbackWithoutV2'] = @{ Clean = $clean; Migrations = $cc.Migrations; CensusEqual = ($cc.CensusSha256 -eq $c17c.CensusSha256); SchemaEqual = ($schemaC.Sha256 -eq $schema17.Sha256); ContentEqual = ($contentC.Sha256 -eq $content16.Sha256) }
            if (-not $clean) { Write-Host 'STOP RED: the clean 18 -> 17 downgrade did not restore the migration-17 state exactly.'; exit 138 }
        }
        finally {
            foreach ($n in @($a, $b, $c)) { if ($n) { Drop-Disposable $n } }
            $rt = $null
            $afterReal = Get-Census $migrator
            Write-Host "REAL PAPER  migrations=$($afterReal.Migrations) last=$($afterReal.LastMigration) census=$($afterReal.CensusSha256) (before $($real.CensusSha256))"
            $result['RealPaper'] = @{ MigrationsBefore = $real.Migrations; MigrationsAfter = $afterReal.Migrations; CensusUnchanged = ($afterReal.CensusSha256 -eq $real.CensusSha256) }
            [IO.File]::WriteAllText((Join-Path $dir 'rehearse-18.json'), ($result | ConvertTo-Json -Depth 6))
            $state['Rehearse18'] = $result; Save-State $state
        }
    }

    'SoakHardening18' {
        Assert-PaperRolloutTarget
        $m18 = Get-Manifest18
        $dir = Join-Path $repo 'artifacts\verify\paper-hardening-1b-impl'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $name = $null
        try {
            $name = New-Disposable17 $File -Apply17
            Invoke-Apply18 $name | Out-Null
            $Database = $name
            Write-Host "SOAK-18     $name  migrations=$((Get-Census $migrator -Database $name).Migrations)  from=$(Split-Path -Leaf $File)"
            Invoke-HarnessLifecycle 'FullyQualifiedName~PaperSoakTests.Hardening_soak_on_migration_eighteen' @{ AIINV_PAPER_HARDENING18_SOAK = (Join-Path $dir 'soak-18.json') } 'SoakHardening18' 'tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj'
            $down = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m18.ReviewedScripts.Down.Path)) -Database $name
            Write-Host "SOAK-18     downgrade after the soak's @2 accounts: refused=$((-not $down.Ok) -and ($down.Err -match 'PaperHardening1BRollbackRefusedAfterV2Transition'))"
        }
        finally {
            if ($name) { Drop-Disposable $name }
            $after = Get-Census $migrator
            Write-Host "REAL PAPER  migrations=$($after.Migrations) last=$($after.LastMigration) census=$($after.CensusSha256)"
        }
    }
    'PaperContent' {
        Assert-PaperRolloutTarget
        $content = Get-PaperContent $migrator -Database $Database
        Write-Host "CONTENT     $Database  $($content.Sha256)"
        $content.Tables | ForEach-Object { Write-Host "  $_" }
    }

    'Scenario' {
        Assert-PaperRolloutTarget
        Invoke-HarnessLifecycle 'FullyQualifiedName~ControlledPaperRuntimeHarnessTests.One_lifecycle' @{} "Scenario-P$Phase"
    }

    'PrecisionSale' {
        Assert-PaperRolloutTarget
        $stepName = @{ 1 = 'sell'; 2 = 'verify'; 3 = 'close' }[$Phase]
        if ($stepName -eq 'close' -and $Database -notmatch $DisposablePattern) { Refuse 'the residual close is rehearsed on a disposable copy only' }
        Invoke-HarnessLifecycle 'FullyQualifiedName~ControlledPaperRuntimeHarnessTests.A_controlled_difficult_partial_sale' @{ AIINV_PAPER_PRECISION_STEP = $stepName } "Precision-$stepName"
    }

    'Retention' {        $keep = 10
        $dumps = @(Get-ChildItem $backupDir -Filter "$PaperDatabase-*.dump" | Sort-Object Name -Descending)
        $verified = @($state.Values | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('File') -and $_['RestoreVerified'] } | ForEach-Object { $_['File'] })
        $protection = if (Test-Path -LiteralPath $backupProtectionPath) { Get-Content -Raw $backupProtectionPath | ConvertFrom-Json } else { $null }
        $protected = @($protection.Protected | ForEach-Object { $_.File } | Where-Object { $_ })
        if ($protected.Count -eq 0) { Write-Host 'STOP: no backup protection declaration; nothing is removed without the protected recovery anchors.'; exit 179 }
        $remove = @($dumps | Select-Object -Skip $keep | Where-Object { $_.FullName -notin $verified -and $_.Name -notin $protected })
        if ($verified.Count -eq 0) { $remove = @() }
        foreach ($d in $remove) { if ($d.DirectoryName -eq $backupDir -and $d.Name -like "$PaperDatabase-*.dump" -and $d.Name -notin $protected) { Remove-Item -LiteralPath $d.FullName } }
        Write-Host "RETENTION   protected=$($protected.Count) kept=$($dumps.Count - $remove.Count) removed=$($remove.Count) limit=$keep verified-points=$($verified.Count) (only $backupDir; Production backups are never listed)"
    }

    # ===================================================================================================================
    # PAPER-HARDENING-ROLLOUT-PLAN-1: the steps of the controlled 16 -> 17 -> 18 rollout and the @1 -> @2 transitions.
    # PLANNED, NOT EXECUTED against ai_investment_paper in this stage. Against ai_investment_paper every mutating step needs
    # -RolloutApproval AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT, and HardeningTransition additionally -TransitionApproval
    # AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION - both checked at load, before any connection (exit 9). On a disposable copy
    # (-Database ai_investment_penv1_<12 hex>_disposable) they run without, which is how the plan is dress-rehearsed.
    # ===================================================================================================================

    # PAPER-REAL-READINESS-1 §30: migration 19 on two DISPOSABLE restores of -File (a recorded backup of the real paper data).
    # Never ai_investment_paper: the copies are created here, used, and dropped. Copy A: record the 18 state, apply the reviewed
    # 18 -> 19 script and policy-4 grants, prove everything unchanged, execute with a strategy as paper_runtime, and prove the
    # downgrade refused; copy B: the same apply, then the clean 19 -> 18 downgrade.
    'Rehearse19' {
        Assert-PaperRolloutTarget
        $m = Get-Manifest19
        Assert-ReviewedScript $Migration18 $Migration19 $m.ReviewedScripts.Up
        $dir = Join-Path $repo 'artifacts/verify/paper-real-readiness-1'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $record = Join-Path $dir 'r19-pre-state.json'
        $a = $null; $b = $null
        try {
            $a = New-DisposableFrom $File
            $b = New-DisposableFrom $File
            foreach ($x in @($a, $b)) { Grant-Target $x $privilegePath18 }
            Invoke-Rehearse19 'pre' $a $b $record $m
            foreach ($x in @($a, $b)) {
                $t0 = [DateTime]::UtcNow
                $r = Invoke-Pg 'psql.exe' $migrator @('-v', 'ON_ERROR_STOP=1', '-f', (Join-Path $repo $m.ReviewedScripts.Up.Path)) -Database $x
                if (-not $r.Ok) { Write-Host "FAILED: 18 -> 19 on ${x}: $($r.Err)"; exit 137 }
                Write-Host ("APPLIED     18 -> 19 on {0} in {1:N0} ms" -f $x, ([DateTime]::UtcNow - $t0).TotalMilliseconds)
                Grant-Target $x $privilegePath19
            }
            Invoke-Rehearse19 'post' $a $b $record $m
        }
        finally { foreach ($x in @($a, $b)) { if ($x) { Drop-Disposable $x } } }
    }

    # ===================================================================================================================
    # PAPER-REAL-READINESS-DEPLOY-PLAN-1: the data foundation (migrations 19 and 20, policy-5 grants, the Security Master
    # reference import). Against ai_investment_paper every step here refuses at load without -ReadinessApproval
    # AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19 (exit 9). That approval covers 19, 20, their grants and the import - NOT the
    # dedicated account, NOT real-security execution, NOT network acquisition, NOT Shari'ah approval.
    # ===================================================================================================================

    # Read only: the canonical Security Master snapshot from Production, through a read-only session. No write anywhere.
    'ReferenceSnapshot' {
        Assert-PaperRolloutTarget
        $dir = Join-Path $repo 'artifacts/verify/paper-real-readiness-deploy-plan-1'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $out = if ($File) { $File } else { Join-Path $dir 'security-master-snapshot.json' }
        if (Test-Path -LiteralPath $out) { Write-Host "STOP: $out exists; a snapshot is never overwritten."; exit 168 }
        $before = Get-Census $prod -Database $ProductionDatabase
        Invoke-ReadinessDeploy 'export' @{ AIINV_PAPER_RD_PRODUCTION_DB = (Get-ProductionReadOnly); AIINV_PAPER_RD_SNAPSHOT = $out }
        $after = Get-Census $prod -Database $ProductionDatabase
        if ($after.CensusSha256 -ne $before.CensusSha256) { Write-Host 'STOP: the Production census changed during a read-only export.'; exit 169 }
        Write-Host "SNAPSHOT    $out sha256=$(Sha256File $out)  production-census-unchanged=$($after.CensusSha256 -eq $before.CensusSha256) ($($after.Migrations) migrations)"
    }

    # Disposable only: the whole foundation on two restores of -File, with -Snapshot; both dropped afterwards.
    'RehearseReadinessDeploy' {
        Assert-PaperRolloutTarget
        if (-not $Snapshot -or -not (Test-Path -LiteralPath $Snapshot)) { Write-Host 'STOP: -Snapshot names a security-master snapshot from -Step ReferenceSnapshot.'; exit 170 }
        $m19 = Get-Manifest19
        $m20 = Get-Manifest20
        $dir = Join-Path $repo 'artifacts/verify/paper-real-readiness-deploy-plan-1'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        $record = Join-Path $dir 'rd-pre-state.json'
        $a = $null; $b = $null
        try {
            $a = New-DisposableFrom $File
            $b = New-DisposableFrom $File
            foreach ($x in @($a, $b)) { Grant-Target $x $privilegePath18 }
            $common = @{ AIINV_PAPER_RD_RUNTIME_DB = (Get-PaperCs $a 'paper_runtime'); AIINV_PAPER_RD_OPERATOR_DB = (Get-PaperCs $a 'paper_migrator'); AIINV_PAPER_RD_CLEAN_DB = (Get-PaperCs $b 'paper_migrator')
                AIINV_PAPER_RD_SNAPSHOT = $Snapshot; AIINV_PAPER_RD_RECORD = $record
                AIINV_PAPER_RD_DOWN19_SQL = (Join-Path $repo $m19.ReviewedScripts.Down.Path); AIINV_PAPER_RD_DOWN20_SQL = (Join-Path $repo $m20.ReviewedScripts.Down.Path) }
            Invoke-ReadinessDeploy 'pre' $common
            foreach ($x in @($a, $b)) {
                Invoke-ReviewedApply $x $m19 $Migration18 $Migration19 19 $privilegePath19
                Invoke-ReviewedApply $x $m20 $Migration19 $Migration20 20 $privilegePath20
            }
            Invoke-ReadinessDeploy 'post' $common
        }
        finally { foreach ($x in @($a, $b)) { if ($x) { Drop-Disposable $x } } }
    }

    # FUTURE (PAPER-REAL-READINESS-DEPLOY): 18 -> 19 on the target, after a restore-verified prereadiness backup.
    'ReadinessApply19' {
        Assert-PaperRolloutTarget
        $ready = Get-ReadinessCompletion $Database
        if (($ready.Migrations -eq 19 -and $ready.Last -eq $Migration19) -or ($ready.Migrations -eq 20 -and $ready.Last -eq $Migration20)) { Write-Host "ALREADY APPLIED  (completed readiness deploy) ${Database}: migrations=$($ready.Migrations) last=$($ready.Last) securitymaster=$($ready.SecurityMaster) reference-snapshots=$($ready.Snapshots) - 18 -> 19 applies nothing; PAPER-REAL-READINESS-DEPLOY-1 is closed"; exit 0 }
        Assert-WriterQuiesced $Database
        $pre = $state[(Get-BackupKey 'prereadiness' $Database)]
        if ($Database -eq $PaperDatabase -and ($null -eq $pre -or -not $pre['RestoreVerified'] -or (Sha256File $pre['File']) -ne $pre['Sha256'])) { Write-Host 'STOP: a fresh, restore-verified prereadiness backup is required first.'; exit 171 }
        Invoke-ReviewedApply $Database (Get-Manifest19) $Migration18 $Migration19 19 $privilegePath19
        Write-Host "READINESS19 $Database at $((Get-Census $migrator -Database $Database).Migrations) migrations; RealSecurityPaperEnabled stays false"
    }

    'ReadinessApply20' {
        Assert-PaperRolloutTarget
        $ready = Get-ReadinessCompletion $Database
        if ($ready.Migrations -eq 20 -and $ready.Last -eq $Migration20) { Write-Host "ALREADY APPLIED  (completed readiness deploy) ${Database}: migrations=$($ready.Migrations) last=$($ready.Last) securitymaster=$($ready.SecurityMaster) reference-snapshots=$($ready.Snapshots) - 19 -> 20 applies nothing; PAPER-REAL-READINESS-DEPLOY-1 is closed"; exit 0 }
        Assert-WriterQuiesced $Database
        Invoke-ReviewedApply $Database (Get-Manifest20) $Migration19 $Migration20 20 $privilegePath20
        Write-Host "READINESS20 $Database at $((Get-Census $migrator -Database $Database).Migrations) migrations"
    }

    # FUTURE: the operator import of a -Snapshot into the target at migration 20. Registers SecurityMaster instruments; makes nothing eligible.
    'ReadinessImportReference' {
        Assert-PaperRolloutTarget
        if (-not $Snapshot -or -not (Test-Path -LiteralPath $Snapshot)) { Write-Host 'STOP: -Snapshot names a security-master snapshot.'; exit 172 }
        # PAPER-REAL-READINESS-DEPLOY-CLOSE: the same canonical snapshot again is NoChange - decided read only, before any quiesce or
        # operator connection. (The importer itself also answers AlreadyImported inside its locked transaction, writing nothing.)
        $offered = (Get-Content -Raw -LiteralPath $Snapshot | ConvertFrom-Json).ContentDigest
        if ($offered -notmatch '^[0-9a-f]{64}$') { Write-Host 'STOP: -Snapshot carries no canonical content digest.'; exit 176 }
        $ready = Get-ReadinessCompletion $Database
        if ($ready.Migrations -eq 20 -and (Sql $migrator "select count(*) from paper_reference_snapshots where snapshot_digest = '$offered'" -ReadOnly -Database $Database) -ne '0') { Write-Host "ALREADY IMPORTED  ${Database}: snapshot $offered is already held (securitymaster=$($ready.SecurityMaster) reference-snapshots=$($ready.Snapshots)) - NoChange; nothing imported"; exit 0 }
        # SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION: the readiness token is consumed. On real Paper it covers only the historical
        # snapshot (answered NoChange above); any other snapshot needs an owner-signed paper-mutation-authorization@2 (none issued).
        if ($Database -eq $PaperDatabase -and $offered -ne 'a4363de16c6c0177ff63fdacc3f50f80d6ab4bf89826ab253719576d5d690c02') { Write-Host 'REFUSED: the readiness token is consumed and covers only snapshot a4363de1...; a new snapshot needs an owner-signed authorization.'; exit 9 }
        Assert-WriterQuiesced $Database
        $token = if ($Database -eq $PaperDatabase) { $ReadinessApproval } else { '' }
        Invoke-ReadinessDeploy 'import' @{ AIINV_PAPER_RD_OPERATOR_DB = (Get-PaperCs $Database 'paper_migrator'); AIINV_PAPER_RD_SNAPSHOT = $Snapshot; AIINV_PAPER_RD_TOKEN = $token } "rd-import-$Database" $readinessDeployLog
    }

    # PAPER-REAL-READINESS-DEPLOY-1: read-only verification through server-enforced READ-ONLY sessions; no approval needed.
    # -ExpectedMigrations 18 records the existing paper state (never overwritten); -ExpectedMigrations 20 -Snapshot <imported>
    # proves it unchanged, history and risk GREEN, the registry and identities sound, and the wall 0 executable.
    'ReadinessVerify' {
        Assert-PaperRolloutTarget
        if ($ExpectedMigrations -notin 18, 20) { Write-Host 'STOP: -ExpectedMigrations is 18 (record) or 20 (compare).'; exit 174 }
        $key = "ReadinessRecord_$Database"
        if ($ExpectedMigrations -eq 18) {
            $record = Join-Path $readinessDeployDir "state-$Database-$((Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')).json"
            Invoke-ReadinessVerify $Database 18 $record ''
            $state[$key] = $record; Save-State $state; Write-Host "RECORDED    $record"
        }
        else {
            if (-not $state.ContainsKey($key) -or -not (Test-Path -LiteralPath $state[$key])) { Write-Host 'STOP: no state record; run -ExpectedMigrations 18 before the deploy.'; exit 175 }
            if (-not $Snapshot -or -not (Test-Path -LiteralPath $Snapshot)) { Write-Host 'STOP: -Snapshot names the imported security-master snapshot.'; exit 172 }
            Invoke-ReadinessVerify $Database 20 $state[$key] $Snapshot
        }
        Write-Host "VERIFIED    $Database at $ExpectedMigrations (read-only)"
    }

    # Disposable only: the real deploy sequence with its verification on ONE restore of -File (policy-3 grants first):
    # verify 18 (record) -> 18->19 -> 19->20 -> import -Snapshot -> verify 20 (compare); the copy is dropped afterwards.
    'RehearseReadinessVerify' {
        Assert-PaperRolloutTarget
        if (-not $Snapshot -or -not (Test-Path -LiteralPath $Snapshot)) { Write-Host 'STOP: -Snapshot names a security-master snapshot from -Step ReferenceSnapshot.'; exit 170 }
        $m19 = Get-Manifest19
        $m20 = Get-Manifest20
        $a = $null
        try {
            $a = New-DisposableFrom $File
            Grant-Target $a $privilegePath18
            $record = Join-Path $readinessDeployDir "rehearsal-state-$a.json"
            Invoke-ReadinessVerify $a 18 $record ''
            Invoke-ReviewedApply $a $m19 $Migration18 $Migration19 19 $privilegePath19
            Invoke-ReviewedApply $a $m20 $Migration19 $Migration20 20 $privilegePath20
            Invoke-ReadinessDeploy 'import' @{ AIINV_PAPER_RD_OPERATOR_DB = (Get-PaperCs $a 'paper_migrator'); AIINV_PAPER_RD_SNAPSHOT = $Snapshot; AIINV_PAPER_RD_TOKEN = '' } 'rd-rehearsal-import' $readinessDeployLog
            Invoke-ReadinessVerify $a 20 $record $Snapshot
            Write-Host "REHEARSED   verify 18 -> 19 -> 20 -> import -> verify 20 on $a"
        }
        finally { if ($a) { Drop-Disposable $a } }
    }

    # PAPER-REAL-READINESS-DEPLOY-CLOSE, disposable only: every post-completion path against ONE restore of -File (a recorded,
    # completed migration-20 backup), each in its own process exactly as an operator would run it, then the importer itself
    # (bypassing the read-only precheck) and both reviewed down scripts. The copy's census must not change; it is dropped.
    'RehearseCompletedState' {
        Assert-PaperRolloutTarget
        if (-not $Snapshot -or -not (Test-Path -LiteralPath $Snapshot)) { Write-Host 'STOP: -Snapshot names the imported security-master snapshot.'; exit 170 }
        $m19 = Get-Manifest19
        $m20 = Get-Manifest20
        $a = $null
        $failed = 0
        try {
            $a = New-DisposableFrom $File
            Grant-Target $a $privilegePath20
            $ready = Get-ReadinessCompletion $a
            if (-not $ready.Completed) { Write-Host "STOP: $(Split-Path -Leaf $File) is not a completed migration-20 backup (migrations=$($ready.Migrations), reference-snapshots=$($ready.Snapshots))."; exit 177 }
            $before = Get-Census $migrator -Database $a
            $cases = @(
                @{ Step = 'HardeningApply17'; Extra = @(); Expected = 0 }, @{ Step = 'HardeningApply18'; Extra = @(); Expected = 0 },
                @{ Step = 'HardeningValidate18'; Extra = @(); Expected = 171 }, @{ Step = 'HardeningTransition'; Extra = @('-Account', 'controlled-paper-soak-1'); Expected = 172 },
                @{ Step = 'HardeningRollback17'; Extra = @(); Expected = 173 }, @{ Step = 'HardeningRollback18'; Extra = @(); Expected = 173 },
                @{ Step = 'ReadinessApply19'; Extra = @(); Expected = 0 }, @{ Step = 'ReadinessApply20'; Extra = @(); Expected = 0 },
                @{ Step = 'ReadinessImportReference'; Extra = @('-Snapshot', $Snapshot); Expected = 0 })
            foreach ($case in $cases) {
                $out = @(& pwsh -NoProfile -File $PSCommandPath -Step $case.Step -Database $a @($case.Extra) 2>&1 | ForEach-Object { "$_" })
                $code = $LASTEXITCODE
                $line = @($out | Where-Object { $_ -notmatch '^GUARD PASS' -and $_.Trim() }) | Select-Object -Last 1
                $ok = ($code -eq $case.Expected); if (-not $ok) { $failed++ }
                Write-Host ("CASE        {0,-26} exit={1,-4} expected={2,-4} {3}  {4}" -f $case.Step, $code, $case.Expected, $(if ($ok) { 'OK  ' } else { 'FAIL' }), $line)
            }
            # The importer itself, past the read-only precheck: the same canonical snapshot inside its locked transaction.
            Invoke-ReadinessDeploy 'import' @{ AIINV_PAPER_RD_OPERATOR_DB = (Get-PaperCs $a 'paper_migrator'); AIINV_PAPER_RD_SNAPSHOT = $Snapshot; AIINV_PAPER_RD_TOKEN = '' } 'rd-close-reimport' $readinessDeployLog
            $again = Select-String -Path (Join-Path $readinessDeployDir 'rd-close-reimport.log') -Pattern ': AlreadyImported SameContentDigestAlreadyImported' -Quiet
            if (-not $again) { $failed++ }
            Write-Host "CASE        importer re-import (same snapshot)  AlreadyImported=$again"
            # The reviewed down scripts refuse inside their own transaction once reference evidence exists.
            foreach ($d in @(@{ Path = $m20.ReviewedScripts.Down.Path; Code = 'PaperReferenceData1RollbackRefused' }, @{ Path = $m19.ReviewedScripts.Down.Path; Code = 'PaperRealReadiness1RollbackRefused' })) {
                $r = Invoke-Pg 'psql.exe' $migrator @('-v', 'ON_ERROR_STOP=1', '-f', (Join-Path $repo $d.Path)) -Database $a
                $refused = (-not $r.Ok) -and ("$($r.Err)" -match $d.Code)
                if (-not $refused) { $failed++ }
                Write-Host "CASE        down $(Split-Path -Leaf $d.Path)  refused=$refused ($($d.Code))"
            }
            $after = Get-Census $migrator -Database $a
            $same = ($after.CensusSha256 -eq $before.CensusSha256 -and $after.Migrations -eq 20)
            if (-not $same) { $failed++ }
            Write-Host "CENSUS      $a before=$($before.CensusSha256) after=$($after.CensusSha256) equal=$same migrations=$($after.Migrations)"
        }
        finally { if ($a) { Drop-Disposable $a } }
        if ($failed -gt 0) { Write-Host "FAILED: $failed post-completion case(s) did not behave as declared."; exit 178 }
        Write-Host 'REHEARSED   every post-completion path is a no-op or a refusal; the completed state is unchanged'
    }

    'HardeningPreflight' {
        Assert-PaperRolloutTarget
        $m17 = Get-Manifest17
        $m18 = Get-Manifest18
        $census = Get-HardeningCensus $Database
        $prodCensus = Get-Census $prod -Database $ProductionDatabase
        $prodRoles = Sql $prod "select count(*) from pg_roles where rolname like 'paper\_%'" -ReadOnly -Database 'postgres'
        $prodDbs = Sql $prod "select count(*) from pg_database where datname like '%paper%'" -ReadOnly -Database 'postgres'
        $owner = Sql $migrator "select pg_get_userbyid(datdba) from pg_database where datname = '$Database'" -ReadOnly
        $roles = Sql $migrator "select string_agg(rolname||':super='||rolsuper||',createdb='||rolcreatedb||',createrole='||rolcreaterole||',replication='||rolreplication||',bypassrls='||rolbypassrls||',login='||rolcanlogin, '; ' order by rolname) from pg_roles where rolname in ('paper_migrator','paper_runtime')" -ReadOnly
        $size = Sql $migrator "select pg_database_size('$Database')" -ReadOnly
        $verifiedFiles = @($state.Values | Where-Object { $_ -is [System.Collections.IDictionary] -and $_.ContainsKey('File') -and $_['RestoreVerified'] } | ForEach-Object { $_['File'] })
        $backups = @(Get-ChildItem $backupDir -Filter "$PaperDatabase-*.dump" | Sort-Object Name | ForEach-Object { "$($_.Name) size=$($_.Length) restore-verified=$($_.FullName -in $verifiedFiles)" })
        $head = (git -C $repo rev-parse HEAD).Trim()
        git -C $repo diff --quiet $Schema18Build HEAD -- src; $srcSame = ($LASTEXITCODE -eq 0)
        $dirty = @(git -C $repo status --porcelain -- src).Count
        Write-Host "BUILD       HEAD=$head  src-equals-schema18-build($($Schema18Build.Substring(0,7)))=$srcSame  dirty-src-files=$dirty  schema16-build=$($Schema16Build.Substring(0,7)) schema17-build=$($Schema17Build.Substring(0,7))"
        Write-Host "MANIFESTS   17=$($m17.Migration.MigrationId) 18=$($m18.Migration.MigrationId) reviewed-digests=verified policy2=$($m17.RuntimePrivilegePolicy.Sha256.Substring(0,16)) policy3=$($m18.RuntimePrivilegePolicy.Sha256.Substring(0,16))"
        Write-Host "TARGET      $Database owner=$owner size=$size roles: $roles"
        Write-Host "CENSUS      migrations=$($census.Migrations) last=$($census.LastMigration) schema=$($census.Schema) rows=$($census.TotalRows) content=$($census.Content) economic=$($census.Economic) digest=$($census.Sha256)"
        foreach ($a in $census.Accounts) { Write-Host "ACCOUNT     $a" }
        Write-Host "RISK        authoritative=$($census.RiskAuthoritative) projection=$($census.RiskProjection) missing=$($census.RiskMissing) -> $($census.Risk)"
        Write-Host "RECON       v1-items=$($census.ReconciliationItems) v2-summaries=$($census.ReconciliationSummaries)  MARKERS unmarked=$($census.Unmarked)  WRITERS sessions=$($census.WriterSessions) api-processes=$($census.ApiProcesses)"
        Write-Host "BACKUPS     $($backups.Count): $($backups -join '; ')"
        Write-Host "PRODUCTION  migrations=$($prodCensus.Migrations) census=$($prodCensus.CensusSha256) paper-roles=$prodRoles paper-dbs=$prodDbs"
        $dir = Join-Path $repo 'artifacts\verify\paper-hardening-rollout'; if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
        [IO.File]::WriteAllText((Join-Path $dir "preflight-$Database.json"), (@{ Census = $census; Production = @{ Migrations = $prodCensus.Migrations; Census = $prodCensus.CensusSha256; PaperRoles = $prodRoles; PaperDatabases = $prodDbs }; Owner = $owner; Roles = $roles; Size = $size; Backups = $backups } | ConvertTo-Json -Depth 6))
    }

    'HardeningQuiesce' {
        Assert-PaperRolloutTarget
        Assert-WriterQuiesced $Database
        Write-Host "QUIESCED    ${Database}: ActivePaperWriterSessions=0, no API process"
    }

    'HardeningApply17' {
        Assert-PaperRolloutTarget
        $done = Get-RolloutCompletion $Database
        if ($done.Completed) { Write-Host "ALREADY APPLIED  (completed rollout) ${Database}: migrations=$($done.Migrations) last=$($done.Last) accounts @2=$($done.V2)/$($done.Accounts) anchors=$($done.Anchors) - 16 -> 17 applies nothing; PAPER-HARDENING-ROLLOUT-1 is closed"; exit 0 }
        $m = Get-Manifest17
        Assert-WriterQuiesced $Database
        Assert-ReviewedScript $Migration16 $Migration17 $m.ReviewedScripts.Up
        $c = Get-Census $migrator -Database $Database
        $key = "Hardening17_$Database"
        if ($c.Migrations -eq 17 -and $c.LastMigration -eq $Migration17 -and $state.ContainsKey($key)) {
            Write-Host "ALREADY     migration 17 is applied to $Database; verifying only (no second apply)"
            $pre = $state[$key]
        }
        elseif ($c.Migrations -ne 16 -or $c.LastMigration -ne $Migration16) { Write-Host "STOP: $Database is at $($c.Migrations) ($($c.LastMigration)), not migration 16."; exit 141 }
        else {
            $pre = Get-HardeningCensus $Database
            if ($pre.Risk -ne 'Healthy' -or $pre.Unmarked -ne '0') { Write-Host 'STOP: the pre-17 census is not Healthy.'; exit 142 }
            $t0 = [DateTime]::UtcNow
            $r = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Up.Path)) -Database $Database
            $ms = [int]([DateTime]::UtcNow - $t0).TotalMilliseconds
            if (-not $r.Ok) { Write-Host "STOP: 16 -> 17 failed (the script is one transaction; nothing applied): $($r.Err)"; exit 143 }
            $pre['ApplyMs'] = $ms
            $state[$key] = $pre; Save-State $state
            Write-Host "APPLIED     16 -> 17 on $Database in $ms ms"
        }
        Grant-Target $Database $privilegePath17
        $post = Get-HardeningCensus $Database
        $guard = Sql $migrator "select count(*) from pg_trigger where tgname in ('trg_ledger_entries_paper_marker_guard','trg_position_events_paper_marker_guard') and tgenabled = 'O'" -ReadOnly -Database $Database
        $privileges = @(Get-PrivilegeDiff $Database $privilegePath17)
        $probes = Invoke-DenialProbes $Database
        $ok = ($post.Migrations -eq 17) -and ($post.Content -eq $pre.Content) -and ($post.AccountDigests -eq $pre.AccountDigests) -and ($post.Risk -eq 'Healthy') -and ($post.Unmarked -eq '0') -and ($guard -eq '2') -and ($post.ReconciliationSummaries -eq '0') -and ($privileges.Count -eq 0) -and $probes
        Write-Host "VERIFY-17   migrations=$($post.Migrations) content-equal=$($post.Content -eq $pre.Content) account-digests-equal=$($post.AccountDigests -eq $pre.AccountDigests) risk=$($post.Risk) unmarked=$($post.Unmarked) guard-triggers=$guard v2-summaries=$($post.ReconciliationSummaries) policy2-diff=$($privileges.Count) denial-probes=$probes"
        $state["M17Validation_$Database"] = @{ Green = $ok; At = [DateTime]::UtcNow.ToString('o') }; Save-State $state
        if (-not $ok) { Write-Host 'M17ValidationGreen = NO. STOP: do not continue to 18; see the recovery matrix (HardeningRollback17 while no V2 evidence exists).'; exit 144 }
        Write-Host 'M17ValidationGreen = YES'
    }

    'HardeningRollback17' {
        Assert-PaperRolloutTarget
        $done = Get-RolloutCompletion $Database
        if ($done.AnyV2) { Write-Host "REFUSED_COMPLETED_STATE  17 -> 16 on ${Database}: @2 data exists (accounts @2=$($done.V2)/$($done.Accounts), anchors=$($done.Anchors)); NoReturnPointCrossed - forward fix only, or an owner-approved restore of the prenoreturn backup"; exit 173 }
        $m = Get-Manifest17
        Assert-WriterQuiesced $Database
        $c = Get-Census $migrator -Database $Database
        if ($c.Migrations -ne 17) { Write-Host "STOP: $Database is at $($c.Migrations), not 17."; exit 145 }
        $r = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Down.Path)) -Database $Database
        if (-not $r.Ok) { Write-Host "REFUSED     17 -> 16 ($(($r.Err -split "`n" | Select-String 'Refused' | Select-Object -First 1))): forward fix only."; exit 146 }
        Grant-Target $Database $privilegePath
        Write-Host "ROLLED BACK 17 -> 16 on $Database; restore the schema-16 build (a075b89) before any writer starts."
    }

    'HardeningApply18' {
        Assert-PaperRolloutTarget
        $done = Get-RolloutCompletion $Database
        if ($done.Completed) { Write-Host "ALREADY APPLIED  (completed rollout) ${Database}: migrations=$($done.Migrations) last=$($done.Last) accounts @2=$($done.V2)/$($done.Accounts) anchors=$($done.Anchors) - 17 -> 18 applies nothing; PAPER-HARDENING-ROLLOUT-1 is closed"; exit 0 }
        $m = Get-Manifest18
        Assert-WriterQuiesced $Database
        if (-not $state["M17Validation_$Database"] -or -not $state["M17Validation_$Database"]['Green']) { Write-Host 'STOP: M17ValidationGreen is not YES for this database.'; exit 147 }
        Assert-ReviewedScript $Migration17 $Migration18 $m.ReviewedScripts.Up
        $c = Get-Census $migrator -Database $Database
        $key = "Hardening18_$Database"
        if ($c.Migrations -eq 18 -and $c.LastMigration -eq $Migration18 -and $state.ContainsKey($key)) {
            Write-Host "ALREADY     migration 18 is applied to $Database; verifying only (no second apply)"
            $pre = $state[$key]
        }
        elseif ($c.Migrations -ne 17 -or $c.LastMigration -ne $Migration17) { Write-Host "STOP: $Database is at $($c.Migrations) ($($c.LastMigration)), not migration 17."; exit 148 }
        else {
            $pre = Get-HardeningCensus $Database
            $t0 = [DateTime]::UtcNow
            $r = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Up.Path)) -Database $Database
            $ms = [int]([DateTime]::UtcNow - $t0).TotalMilliseconds
            if (-not $r.Ok) { Write-Host "STOP: 17 -> 18 failed (one transaction; nothing applied): $($r.Err)"; exit 149 }
            $pre['ApplyMs'] = $ms
            $state[$key] = $pre; Save-State $state
            Write-Host "APPLIED     17 -> 18 on $Database in $ms ms"
        }
        Grant-Target $Database $privilegePath18
        $post = Get-HardeningCensus $Database
        $v1 = Sql $migrator 'select count(*) from paper_accounts where digest_version = 1 and last_snapshot_sequence = 0 and history_head is null' -ReadOnly -Database $Database
        $fabricated = Sql $migrator 'select (select count(*) from paper_account_snapshots) + (select count(*) from paper_account_digest_transitions)' -ReadOnly -Database $Database
        $guard = Sql $migrator "select count(*) from pg_trigger where tgname in ('trg_ledger_entries_paper_marker_guard','trg_position_events_paper_marker_guard') and tgenabled = 'O'" -ReadOnly -Database $Database
        $privileges = @(Get-PrivilegeDiff $Database $privilegePath18)
        $probes = Invoke-DenialProbes $Database -Policy3
        $ok = ($post.Migrations -eq 18) -and ($post.Economic -eq $pre.Economic) -and ($post.AccountDigests -eq $pre.AccountDigests) -and ("$v1" -eq "$($post.Accounts.Count)") -and ($fabricated -eq '0') -and ($guard -eq '2') -and ($post.Risk -eq 'Healthy') -and ($post.Unmarked -eq '0') -and ($privileges.Count -eq 0) -and $probes
        Write-Host "VERIFY-18   migrations=$($post.Migrations) economic-equal=$($post.Economic -eq $pre.Economic) account-digests-equal=$($post.AccountDigests -eq $pre.AccountDigests) accounts-@1=$v1/$($post.Accounts.Count) snapshots+anchors=$fabricated guard-triggers=$guard risk=$($post.Risk) unmarked=$($post.Unmarked) policy3-diff=$($privileges.Count) denial-probes=$probes"
        $state["M18Validation_$Database"] = @{ Green = $ok; At = [DateTime]::UtcNow.ToString('o') }; Save-State $state
        if (-not $ok) { Write-Host 'M18ValidationGreen = NO. STOP: no transition; see the recovery matrix (HardeningRollback18 while no @2 data exists).'; exit 150 }
        Write-Host 'M18ValidationGreen = YES'
    }

    'HardeningRollback18' {
        Assert-PaperRolloutTarget
        $done = Get-RolloutCompletion $Database
        if ($done.AnyV2) { Write-Host "REFUSED_COMPLETED_STATE  18 -> 17 on ${Database}: @2 data exists (accounts @2=$($done.V2)/$($done.Accounts), anchors=$($done.Anchors)); NoReturnPointCrossed - forward fix only, or an owner-approved restore of the prenoreturn backup"; exit 173 }
        $m = Get-Manifest18
        Assert-WriterQuiesced $Database
        $c = Get-Census $migrator -Database $Database
        if ($c.Migrations -ne 18) { Write-Host "STOP: $Database is at $($c.Migrations), not 18."; exit 151 }
        $r = Invoke-Pg 'psql.exe' $migrator @('-f', (Join-Path $repo $m.ReviewedScripts.Down.Path)) -Database $Database
        if (-not $r.Ok) { Write-Host "REFUSED     18 -> 17 ($(($r.Err -split "`n" | Select-String 'PaperHardening1BRollbackRefusedAfterV2Transition' | Select-Object -First 1))): the no-return point is behind us - forward fix only."; exit 152 }
        Grant-Target $Database $privilegePath17
        Write-Host "ROLLED BACK 18 -> 17 on $Database; only the schema-17 build (10454ef) may run against it."
    }

    'HardeningValidate18' {
        Assert-PaperRolloutTarget
        $done = Get-RolloutCompletion $Database
        if ($done.AnyV2) { Write-Host "REFUSED_COMPLETED_STATE  the @1 validation on ${Database}: @2 data exists (accounts @2=$($done.V2)/$($done.Accounts), anchors=$($done.Anchors)); NoReturnPointCrossed - forward fix only, or an owner-approved restore of the prenoreturn backup"; exit 171 }
        if (-not $state["M18Validation_$Database"] -or -not $state["M18Validation_$Database"]['Green']) { Write-Host 'STOP: M18ValidationGreen is not YES for this database.'; exit 153 }
        Assert-WriterQuiesced $Database
        Invoke-RolloutOperator 'validate18' $Database '' "validate18-$Database"
        $state["V1Validation_$Database"] = [DateTime]::UtcNow.ToString('o'); Save-State $state
    }

    'HardeningTransition' {
        Assert-PaperRolloutTarget
        if (-not $Account) { Write-Host 'STOP: -Account names the one account to transition.'; exit 154 }
        $done = Get-RolloutCompletion $Database
        if ($done.Migrations -ge 18 -and (Sql $migrator "select count(*) from paper_accounts where account_id = '$Account' and digest_version = 2" -ReadOnly -Database $Database) -eq '1') { Write-Host "REFUSED_COMPLETED_STATE  $Account on ${Database} is already @2 (accounts @2=$($done.V2)/$($done.Accounts)); nothing to transition"; exit 172 }
        $pnr = $state[(Get-BackupKey 'prenoreturn' $Database)]
        if ($null -eq $pnr -or -not $pnr['RestoreVerified'] -or (Sha256File $pnr['File']) -ne $pnr['Sha256']) { Write-Host 'STOP: the MANDATORY pre-no-return backup of this database is missing, changed or not restore-verified.'; exit 159 }
        if (-not $state["M18Validation_$Database"] -or -not $state["M18Validation_$Database"]['Green'] -or -not $state["V1Validation_$Database"]) { Write-Host 'STOP: M18ValidationGreen and HardeningValidate18 must both be recorded for this database.'; exit 153 }
        Assert-WriterQuiesced $Database
        $accounts = @((Sql $migrator 'select string_agg(account_id, '','' order by account_id collate "C") from paper_accounts' -ReadOnly -Database $Database) -split ',' | Where-Object { $_ })
        if ($Account -notin $accounts) { Write-Host "STOP: $Account is not an account of $Database."; exit 155 }
        $prior = @($accounts | Where-Object { [string]::CompareOrdinal($_, $Account) -lt 0 })
        $pendingPrior = @($prior | Where-Object { (Sql $migrator "select digest_version from paper_accounts where account_id = '$_'" -ReadOnly -Database $Database) -ne '2' })
        if ($pendingPrior.Count -gt 0) { Write-Host "STOP: accounts transition in ascending AccountId order; $($pendingPrior -join ', ') must transition (and verify) first."; exit 156 }
        Invoke-RolloutOperator 'transition' $Database $Account "transition-$Account-$Database"
        $state["NoReturnPointCrossed_$Database"] = $true; Save-State $state
        Write-Host "TRANSITION  $Account on $Database verified. NoReturnPointCrossed = YES: no Migration 18 rollback, no @1-only build, forward fix only."
    }

    'HardeningDeepVerify' {
        Assert-PaperRolloutTarget
        Invoke-RolloutOperator 'verify' $Database '' "deep-verify-$Database"
    }

    'HardeningRestoreContinuation' {
        Assert-PaperRolloutTarget
        $dir = Join-Path $repo 'artifacts\verify\paper-hardening-rollout'
        $expected = Join-Path $dir "deep-verify-$Database.json"
        if (-not (Test-Path $expected)) { Write-Host 'STOP: run HardeningDeepVerify on the source first (its record is the expectation).'; exit 157 }
        $copy = $null
        try {
            $copy = New-DisposableFrom $File
            Grant-Target $copy $privilegePath18
            $script:ExpectedRecord = $expected
            Invoke-RolloutOperator 'verify' $copy '' "restore-verify-$Database"
            $script:ExpectedRecord = ''
            Invoke-RolloutOperator 'continuation' $copy '' "restore-continuation-$Database"
        }
        finally { if ($copy) { Drop-Disposable $copy } }
    }

    'HardeningSmoke' {
        Assert-PaperRolloutTarget
        $pending = Sql $migrator 'select count(*) from paper_accounts where digest_version <> 2' -ReadOnly -Database $Database
        if ($pending -ne '0') { Write-Host "STOP: $pending account(s) are still @1; the smoke follows the transitions."; exit 158 }
        Assert-WriterQuiesced $Database
        Invoke-RolloutOperator 'smoke' $Database $Account "smoke-$Database"
    }
}
