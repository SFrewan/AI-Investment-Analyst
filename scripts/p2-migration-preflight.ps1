#requires -Version 5.1
<#
    P2 PRODUCTION MIGRATION - PREFLIGHT AND EXECUTION GUARD.

    Applies the six pending D/E closure migrations to ai_investment, and refuses to do so unless
    every guard below passes. Verify-only by default: it takes an explicit -Execute to apply
    anything, and it re-runs every guard immediately before it does.

    WHY IT EXISTS.

    The P1 rehearsal proved the deployment is safe and produced the exact figures it must reproduce.
    It also turned up two ways the same deployment could go wrong while looking fine:

      1. A bare 'dotnet ef database update' in this repository resolved to ai_investment, because
         the design-time factory falls through to the API project's user secrets. Closed in code by
         DesignTimeTargetPolicy; this script additionally refuses to proceed unless the operator has
         set the target and the acknowledgement deliberately.

      2. 'dotnet ef ... --no-build' loaded a Debug assembly built before the six migrations existed,
         reported "No migrations were applied. The database is already up to date." against a
         7-migration database, and exited 0. Nothing was harmed, but in P2 that is indistinguishable
         from a successful deployment. This script NEVER passes --no-build, and it refuses unless EF
         reports all 13 migrations with exactly the expected six pending.

    WHAT IT VERIFIES (all of it, before anything is applied):

      - repository HEAD matches -ExpectedHead, when supplied, and the tree is clean
      - the EF design-time target is explicitly ai_investment, and the acknowledgement is exact
      - providers are disabled
      - production has exactly the 7 expected migration IDs
      - the production census equals the P1 pre-deployment digest
      - companies holds 0 rows (the precondition for the destructive D4 migration)
      - the deployment backup exists, and its size and SHA-256 match P1's
      - the solution builds in Release
      - EF sees all 13 migrations with exactly the expected 6 pending

    AFTER a successful -Execute it verifies the post-deployment state: 13 migrations, the expected
    post-deployment census, and __EFMigrationsHistory as the only table whose contents moved.

    IT NEVER PRINTS A CONNECTION STRING OR A PASSWORD.

    EXIT CODES
      0   all guards passed (verify-only), or the migration applied and verified
      2   repository state wrong (HEAD mismatch, dirty tree)
      3   the design-time target is not explicitly ai_investment
      4   the production acknowledgement is missing or wrong
      5   production is not in the expected pre-deployment state
      6   the backup is missing or does not match
      7   the build failed
      8   EF does not see the expected 13 migrations / 6 pending
      9   providers are not disabled
      10  the migration itself failed
      11  post-deployment verification failed
#>

[CmdletBinding()]
param(
    # Apply the migrations. Without it this script only verifies, which is the default on purpose.
    [switch] $Execute,

    # The commit P2 is expected to deploy from. Reported either way; enforced when supplied.
    [string] $ExpectedHead = '',

    [string] $RepoRoot = '',

    # The deployment backup created in P1.
    [string] $BackupPath = 'C:\Users\localadmin\aiinv-schema-backups\de-deployment-20260916T151844Z\ai_investment.pgdump'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $here = Split-Path -Parent $MyInvocation.MyCommand.Path
    $RepoRoot = Split-Path -Parent $here
}

# ---------------------------------------------------------------------------------------------
# THE CONTRACT. Every one of these came from the P1 rehearsal and is not to be edited to make a
# run pass - a mismatch is the finding, not the obstacle.
# ---------------------------------------------------------------------------------------------
$ProductionDatabase = 'ai_investment'
$AckVariable = 'AIINV_ALLOW_PRODUCTION_MIGRATIONS'
$AckToken = 'I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE'

$PreCensus = 'b96e7720c3f005d08650ae9a8d1cbfd40d240333f41ea8b6b7f1c66a3bf210c3'
$PostCensus = 'ab915267a8dce11a83c026ad4a62bce43e6cd6b797515245434da61c45973637'

$BackupSizeBytes = 47164473
$BackupSha256 = 'a845e63531cc3e6e23b5858bb87c84d1b63f0925068eaaa8787c8b81f8b59dae'

$Gate6Inputs = 'e014674e343a65fd0cb5f559dcef96b21b7b82b161485074e73a76827319d62f'
$Gate6Result = '71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711'

$AppliedMigrations = @(
    '20260825023757_InitialCreate'
    '20260826141143_DataPlane'
    '20260828025509_Phase5OpportunityApprovalCapital'
    '20260828075324_Phase6ContinuousOperation'
    '20260828155059_Phase8BoundedAutonomy'
    '20260828232546_Block3PositionAndPortfolio'
    '20260908141540_ProviderExchangeProvenance'
)

$PendingMigrations = @(
    '20260911040906_D1ReferenceModelSecurityMaster'
    '20260911045844_D2UniverseAndMembership'
    '20260911054907_StageEDeterminationPersistence'
    '20260911071110_D3CompanyCik'
    '20260911133537_D4CompanyNarrowing'
    '20260911153604_G2SecurityIdentifierPersistence'
)

$ExpectedTotalMigrations = $AppliedMigrations.Count + $PendingMigrations.Count   # 13

# The eight tables the six migrations create. All must be empty afterwards: schema deployment is
# not identity backfill.
$NewTables = @(
    'securities', 'security_identifiers', 'venues', 'listings', 'listing_events',
    'universes', 'universe_memberships', 'determinations'
)

# ---------------------------------------------------------------------------------------------
$script:Failures = 0
$script:FirstFailureCode = 0

function Write-Section {
    param([string] $Title)
    Write-Host ''
    Write-Host ('  ' + ('-' * 72))
    Write-Host ("   $Title")
    Write-Host ('  ' + ('-' * 72))
}

function Assert-Guard {
    param(
        [string] $Label,
        [bool] $Condition,
        [string] $Detail = '',
        [int] $Code = 1
    )

    if ($Condition) {
        Write-Host ('   [ OK ]  {0,-54} {1}' -f $Label, $Detail)
    }
    else {
        Write-Host ('   [FAIL]  {0,-54} {1}' -f $Label, $Detail)
        $script:Failures++
        if ($script:FirstFailureCode -eq 0) { $script:FirstFailureCode = $Code }
    }
}

<#
    Reads the database name out of a connection string with a regex, never a builder: the builder's
    indexer throws for a key it has not seen, and a guard that throws before it can refuse is not a
    guard. Same reasoning as Resolve-ScaffoldTarget.ps1, which records the observed failure.
#>
function Get-ConnectionDatabase {
    param([string] $ConnectionString)

    if ([string]::IsNullOrWhiteSpace($ConnectionString)) { return '' }

    $found = @()

    foreach ($m in [regex]::Matches($ConnectionString, '(?i)(^|;)\s*(database|db|initial\s+catalog)\s*=\s*([^;]*)')) {
        $v = $m.Groups[3].Value.Trim().Trim('"').Trim("'").Trim()
        if ($v -and ($found -notcontains $v)) { $found += $v }
    }

    # More than one distinct name means this script and the driver could disagree about the target.
    # Disagreement is the bypass, so it is reported as "not named".
    if ($found.Count -eq 1) { return $found[0] }
    return ''
}

<#
    Takes a read-only census of production with the committed replay-six tool.

    The environment juggling is load-bearing, not tidiness. replay-six refuses to run if ANY
    AIINV_* variable other than AIINV_REPLAY_TARGET is present, or if an ambient
    Database__ConnectionString is - a deliberate guard, so that the database it reads cannot be
    confused with one named somewhere else. This script requires exactly those variables to be set,
    so the two guards are in direct conflict and the census silently produced nothing until this
    function existed. Everything is restored afterwards, so the conflict is contained here.
#>
function Invoke-Census {
    param([string] $ConnectionString)

    $saved = @{}

    foreach ($entry in [Environment]::GetEnvironmentVariables().GetEnumerator()) {
        $name = [string]$entry.Key

        if (($name -like 'AIINV_*' -and $name -ne 'AIINV_REPLAY_TARGET') -or
            $name -eq 'Database__ConnectionString' -or $name -like 'ConnectionStrings__*') {
            $saved[$name] = [string]$entry.Value
            Set-Item -Path ("Env:" + $name) -Value ''
            Remove-Item -Path ("Env:" + $name) -ErrorAction SilentlyContinue
        }
    }

    $outFile = Join-Path $env:TEMP ('p2-census-' + [Guid]::NewGuid().ToString('n') + '.json')
    $previousTarget = $env:AIINV_REPLAY_TARGET

    try {
        $env:AIINV_REPLAY_TARGET = $ConnectionString
        Push-Location $RepoRoot
        $output = & dotnet run --project tools/replay-six --configuration Release -- `
            --census --repository $RepoRoot --out $outFile 2>&1 | Out-String
        Pop-Location

        if (Test-Path -LiteralPath $outFile) {
            $digest = (Get-Content -Raw -LiteralPath $outFile | ConvertFrom-Json).Digest
            Remove-Item -LiteralPath $outFile -Force -ErrorAction SilentlyContinue
            return $digest
        }

        # The census failing is itself a finding, so say why rather than reporting a bare absence.
        Write-Host '   census tool produced no output. Last lines:'
        ($output -split "`r?`n" | Where-Object { $_ -ne '' } | Select-Object -Last 6) |
            ForEach-Object { Write-Host "     | $_" }
        return ''
    }
    finally {
        $env:AIINV_REPLAY_TARGET = $previousTarget

        foreach ($name in $saved.Keys) {
            Set-Item -Path ("Env:" + $name) -Value $saved[$name]
        }
    }
}

function Invoke-ProductionRead {
    param([string] $Sql)

    $psql = 'C:\Program Files\PostgreSQL\16\bin\psql.exe'
    $prevPassword = $env:PGPASSWORD
    $prevOptions = $env:PGOPTIONS

    try {
        $env:PGPASSWORD = $script:PgPassword
        $env:PGOPTIONS = '-c default_transaction_read_only=on'

        $out = & $psql --host $script:PgHost --port $script:PgPort --username $script:PgUser `
            --dbname $ProductionDatabase --no-password --no-psqlrc --quiet --tuples-only --no-align `
            --set ON_ERROR_STOP=1 --command $Sql 2>&1

        return ($out | Out-String).Trim()
    }
    finally {
        $env:PGPASSWORD = $prevPassword
        $env:PGOPTIONS = $prevOptions
    }
}

Write-Host ''
Write-Host '  ================================================================'
Write-Host '   P2 PRODUCTION MIGRATION - PREFLIGHT AND EXECUTION GUARD'
if ($Execute) {
    Write-Host '   MODE: EXECUTE  (migrations WILL be applied if every guard passes)'
}
else {
    Write-Host '   MODE: VERIFY-ONLY  (nothing will be applied)'
}
Write-Host '  ================================================================'

# ---------------------------------------------------------------------------------------------
Write-Section '1. REPOSITORY STATE'
# ---------------------------------------------------------------------------------------------
Push-Location $RepoRoot
try {
    $head = (& git rev-parse HEAD 2>&1 | Out-String).Trim()
    $status = (& git status --porcelain 2>&1 | Out-String).Trim()

    Write-Host "   HEAD = $head"

    if ([string]::IsNullOrWhiteSpace($ExpectedHead)) {
        Write-Host '   [ -- ]  -ExpectedHead was not supplied; HEAD is reported but not enforced.'
        Write-Host '           P2 must supply it, so that what is deployed is what was reviewed.'
    }
    else {
        Assert-Guard 'HEAD matches -ExpectedHead' ($head -eq $ExpectedHead.Trim()) $ExpectedHead 2
    }

    Assert-Guard 'working tree is clean' ([string]::IsNullOrWhiteSpace($status)) `
        $(if ($status) { 'uncommitted changes present' } else { 'clean' }) 2
}
finally {
    Pop-Location
}

# ---------------------------------------------------------------------------------------------
Write-Section '2. EXPLICIT TARGET AND ACKNOWLEDGEMENT'
# ---------------------------------------------------------------------------------------------
# Both halves, deliberately. Either one alone is something an operator can arrive at without
# having decided anything: a connection string can be inherited from a shell that dot-sourced
# scripts\verify.local.ps1, and an acknowledgement can be left set from an earlier run.
$designTime = $env:AIINV_DESIGNTIME_DB
$databaseEnv = $env:Database__ConnectionString

$targetCs = if (-not [string]::IsNullOrWhiteSpace($designTime)) { $designTime } else { $databaseEnv }
$targetVariable = if (-not [string]::IsNullOrWhiteSpace($designTime)) { 'AIINV_DESIGNTIME_DB' } else { 'Database__ConnectionString' }
$targetDatabase = Get-ConnectionDatabase -ConnectionString $targetCs

Write-Host "   target variable = $targetVariable"
Write-Host "   target database = $(if ($targetDatabase) { $targetDatabase } else { '(not named)' })"
Write-Host '   (the connection string itself is deliberately not printed - it carries a password)'

Assert-Guard 'an explicit design-time target is set' (-not [string]::IsNullOrWhiteSpace($targetCs)) `
    'set AIINV_DESIGNTIME_DB or Database__ConnectionString' 3

Assert-Guard "the explicit target names '$ProductionDatabase'" `
    ($targetDatabase -and ($targetDatabase.ToLowerInvariant() -eq $ProductionDatabase)) `
    'P2 deploys to production, deliberately and explicitly' 3

$ack = [Environment]::GetEnvironmentVariable($AckVariable)
# Case-sensitive: a half-remembered lowercase version does not open the evidence database.
$ackOk = (-not [string]::IsNullOrWhiteSpace($ack)) -and ($ack.Trim() -ceq $AckToken)
Assert-Guard "$AckVariable is exact" $ackOk `
    $(if ($ackOk) { 'supplied' } else { "set it to $AckToken" }) 4

# ---------------------------------------------------------------------------------------------
Write-Section '3. PROVIDERS DISABLED'
# ---------------------------------------------------------------------------------------------
$eodhd = $env:Providers__Eodhd__Enabled
$sec = $env:Providers__SecEdgar__Enabled
Assert-Guard 'Providers__Eodhd__Enabled = false' ($eodhd -eq 'false') "[$eodhd]" 9
Assert-Guard 'Providers__SecEdgar__Enabled = false' ($sec -eq 'false') "[$sec]" 9

# ---------------------------------------------------------------------------------------------
Write-Section '4. PRODUCTION PRE-DEPLOYMENT STATE (read-only)'
# ---------------------------------------------------------------------------------------------
$parts = @{}
foreach ($piece in $targetCs -split ';') {
    if ($piece -match '^\s*([^=]+)\s*=\s*(.*)\s*$') { $parts[$Matches[1].Trim().ToLowerInvariant()] = $Matches[2] }
}
$script:PgHost = if ($parts.ContainsKey('host')) { $parts['host'] } else { 'localhost' }
$script:PgPort = if ($parts.ContainsKey('port')) { $parts['port'] } else { '5432' }
$script:PgUser = if ($parts.ContainsKey('username')) { $parts['username'] } else { 'postgres' }
$script:PgPassword = if ($parts.ContainsKey('password')) { $parts['password'] } else { '' }

$historyIds = @((Invoke-ProductionRead -Sql 'select "MigrationId" from "__EFMigrationsHistory" order by "MigrationId";') `
        -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })

Assert-Guard 'production migration count = 7' ($historyIds.Count -eq $AppliedMigrations.Count) `
    "$($historyIds.Count)" 5
Assert-Guard 'production migration IDs are exactly the expected 7' `
    (($historyIds -join ',') -eq (($AppliedMigrations | Sort-Object) -join ',')) '' 5

$companyRows = (Invoke-ProductionRead -Sql 'select count(*)::text from companies;').Trim()
# The precondition for D4CompanyNarrowing, which DROPS companies.ticker and companies.exchange.
# Destructive and architecture-authorised, with a blast radius of zero only while this is 0.
Assert-Guard 'companies row count = 0 (D4 precondition)' ($companyRows -eq '0') "$companyRows" 5

$present = (Invoke-ProductionRead -Sql ("select coalesce(string_agg(table_name,','),'NONE') from information_schema.tables where table_schema='public' and table_name in ('" + ($NewTables -join "','") + "');")).Trim()
Assert-Guard 'no D/E tables present yet' ($present -eq 'NONE') "$present" 5

# ---------------------------------------------------------------------------------------------
Write-Section '5. PRODUCTION CENSUS (read-only)'
# ---------------------------------------------------------------------------------------------
$censusDigest = Invoke-Census -ConnectionString $targetCs
Write-Host "   census digest = $(if ($censusDigest) { $censusDigest } else { '(none)' })"
Assert-Guard 'production census equals the P1 pre-deployment digest' ($censusDigest -eq $PreCensus) '' 5

# ---------------------------------------------------------------------------------------------
Write-Section '6. DEPLOYMENT BACKUP'
# ---------------------------------------------------------------------------------------------
$backupExists = Test-Path -LiteralPath $BackupPath
Assert-Guard 'backup file exists' $backupExists $BackupPath 6

if ($backupExists) {
    $item = Get-Item -LiteralPath $BackupPath
    Assert-Guard 'backup size matches' ($item.Length -eq $BackupSizeBytes) "$($item.Length) bytes" 6

    $sha = (Get-FileHash -LiteralPath $BackupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert-Guard 'backup SHA-256 matches' ($sha -eq $BackupSha256) $sha 6
}

# ---------------------------------------------------------------------------------------------
Write-Section '7. BUILD (never --no-build)'
# ---------------------------------------------------------------------------------------------
# LOW-1 from P1: --no-build loaded a Debug assembly predating the six migrations and reported
# "already up to date" against a 7-migration database. A stale assembly is why this is built here
# and why no EF invocation in this script passes --no-build.
Push-Location $RepoRoot
$buildOut = & dotnet build AI-Investment-Analyst.sln -c Release --nologo 2>&1 | Out-String
$buildCode = $LASTEXITCODE
Pop-Location
Assert-Guard 'solution builds in Release' ($buildCode -eq 0) "exit $buildCode" 7

if ($buildCode -ne 0) {
    Write-Host ($buildOut -split "`r?`n" | Select-Object -Last 15 | Out-String)
}

# ---------------------------------------------------------------------------------------------
Write-Section '8. EF MIGRATION VIEW (built assembly, not a stale one)'
# ---------------------------------------------------------------------------------------------
Push-Location $RepoRoot
$listOut = & dotnet ef migrations list --project src/AI.Investment.Infrastructure `
    --startup-project src/AI.Investment.Api 2>&1 | Out-String
$listCode = $LASTEXITCODE
Pop-Location

$listLines = @($listOut -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\d{14}_' })
$seen = @($listLines | ForEach-Object { ($_ -split '\s+')[0] })
$pendingSeen = @($listLines | Where-Object { $_ -match '\(Pending\)' } | ForEach-Object { ($_ -split '\s+')[0] })

Write-Host "   EF reports $($seen.Count) migrations, $($pendingSeen.Count) pending"

Assert-Guard 'dotnet ef migrations list succeeded' ($listCode -eq 0) "exit $listCode" 8
Assert-Guard "EF sees all $ExpectedTotalMigrations migrations" ($seen.Count -eq $ExpectedTotalMigrations) `
    "$($seen.Count) - fewer means a STALE assembly" 8
Assert-Guard 'EF sees exactly the expected 6 as pending' `
    ((($pendingSeen | Sort-Object) -join ',') -eq (($PendingMigrations | Sort-Object) -join ',')) `
    "$($pendingSeen.Count) pending" 8

# ---------------------------------------------------------------------------------------------
Write-Section 'PREFLIGHT RESULT'
# ---------------------------------------------------------------------------------------------
if ($script:Failures -gt 0) {
    Write-Host ''
    Write-Host "   REFUSED: $($script:Failures) guard(s) failed. Nothing was applied."
    Write-Host '   Production was not migrated. Resolve every failure and run again.'
    Write-Host ''
    exit $script:FirstFailureCode
}

Write-Host ''
Write-Host '   ALL GUARDS PASSED.'

if (-not $Execute) {
    Write-Host '   VERIFY-ONLY: nothing was applied. Re-run with -Execute to deploy.'
    Write-Host ''
    exit 0
}

# ---------------------------------------------------------------------------------------------
Write-Section '9. RE-VERIFYING IMMEDIATELY BEFORE APPLYING'
# ---------------------------------------------------------------------------------------------
# Everything above may have taken minutes - the build alone does. The state that matters is the
# state at the moment of the write, so the cheap decisive guards are taken again here.
$script:Failures = 0
$script:FirstFailureCode = 0

$historyNow = @((Invoke-ProductionRead -Sql 'select "MigrationId" from "__EFMigrationsHistory" order by "MigrationId";') `
        -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
Assert-Guard 're-check: production still at 7 migrations' ($historyNow.Count -eq 7) "$($historyNow.Count)" 5

$companyNow = (Invoke-ProductionRead -Sql 'select count(*)::text from companies;').Trim()
Assert-Guard 're-check: companies still 0 rows' ($companyNow -eq '0') "$companyNow" 5

$ackNow = [Environment]::GetEnvironmentVariable($AckVariable)
Assert-Guard 're-check: acknowledgement still exact' `
    ((-not [string]::IsNullOrWhiteSpace($ackNow)) -and ($ackNow.Trim() -ceq $AckToken)) '' 4

$targetNow = Get-ConnectionDatabase -ConnectionString $(if ($env:AIINV_DESIGNTIME_DB) { $env:AIINV_DESIGNTIME_DB } else { $env:Database__ConnectionString })
Assert-Guard 're-check: target still names production' `
    ($targetNow -and ($targetNow.ToLowerInvariant() -eq $ProductionDatabase)) "$targetNow" 3

if ($script:Failures -gt 0) {
    Write-Host ''
    Write-Host '   REFUSED at the final gate. Nothing was applied.'
    Write-Host ''
    exit $script:FirstFailureCode
}

# ---------------------------------------------------------------------------------------------
Write-Section '10. APPLYING THE SIX MIGRATIONS'
# ---------------------------------------------------------------------------------------------
Write-Host "   start $(([DateTime]::UtcNow).ToString('o'))"
Push-Location $RepoRoot
# No --no-build. See section 7.
& dotnet ef database update --project src/AI.Investment.Infrastructure `
    --startup-project src/AI.Investment.Api
$migrateCode = $LASTEXITCODE
Pop-Location
Write-Host "   end   $(([DateTime]::UtcNow).ToString('o'))"
Write-Host "   exit  $migrateCode"

if ($migrateCode -ne 0) {
    Write-Host ''
    Write-Host '   MIGRATION FAILED. STOP. DO NOT RETRY BLIND.'
    Write-Host '   Each migration runs in its own transaction, so the state is partial but'
    Write-Host '   internally consistent: whatever succeeded is recorded in __EFMigrationsHistory.'
    Write-Host '   Read that table, then decide. The documented recovery is to RESTORE from'
    Write-Host "   $BackupPath with explicit owner confirmation - NOT an ad-hoc Down(), which"
    Write-Host '   cannot be relied on: D4CompanyNarrowing.Down() re-adds a UNIQUE ticker index and'
    Write-Host '   fails once companies holds more than one row.'
    Write-Host ''
    exit 10
}

# ---------------------------------------------------------------------------------------------
Write-Section '11. POST-DEPLOYMENT VERIFICATION'
# ---------------------------------------------------------------------------------------------
$script:Failures = 0
$script:FirstFailureCode = 0

$historyAfter = @((Invoke-ProductionRead -Sql 'select "MigrationId" from "__EFMigrationsHistory" order by "MigrationId";') `
        -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
Assert-Guard 'production migration count = 13' ($historyAfter.Count -eq $ExpectedTotalMigrations) `
    "$($historyAfter.Count)" 11
Assert-Guard 'migration history delta is exactly the expected 6' `
    ((($historyAfter | Sort-Object) -join ',') -eq ((($AppliedMigrations + $PendingMigrations) | Sort-Object) -join ',')) '' 11

foreach ($t in $NewTables) {
    $n = (Invoke-ProductionRead -Sql "select count(*)::text from $t;").Trim()
    # Schema deployment is not identity backfill. Any row here was invented, not migrated.
    Assert-Guard "new table '$t' is empty" ($n -eq '0') "$n rows" 11
}

$writes = (Invoke-ProductionRead -Sql "select 'upd='||coalesce(sum(n_tup_upd),0)::text||' del='||coalesce(sum(n_tup_del),0)::text from pg_stat_user_tables;").Trim()
Assert-Guard 'no UPDATE and no DELETE on user tables' ($writes -eq 'upd=0 del=0') "$writes" 11

$afterDigest = Invoke-Census -ConnectionString $targetCs
Write-Host "   post-deployment census = $(if ($afterDigest) { $afterDigest } else { '(none)' })"
# NOT the pre-deployment digest. __EFMigrationsHistory is one of the 24 census tables, so a correct
# deployment MUST change it. Requiring the old digest here would fail a good run; accepting any
# digest would miss a real mutation. The expected value is the P1 measurement.
Assert-Guard 'census equals the expected post-deployment digest' ($afterDigest -eq $PostCensus) '' 11

Write-Host ''
if ($script:Failures -gt 0) {
    Write-Host "   POST-DEPLOYMENT VERIFICATION FAILED: $($script:Failures) check(s)."
    Write-Host '   Preserve evidence. Do not run anything else against production.'
    Write-Host ''
    exit 11
}

Write-Host '   DEPLOYMENT VERIFIED.'
Write-Host "   Gate-6 must still be $Gate6Inputs / $Gate6Result -"
Write-Host '   evaluate it once, separately, and confirm before declaring P2 complete.'
Write-Host ''
exit 0
