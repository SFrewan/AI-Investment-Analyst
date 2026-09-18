<#
  ---------------------------------------------------------------------------
  A guarded, read-only backup of the production evidence database.

  WHY THIS EXISTS. DOM-5A wrote a rollback plan whose first step is "restore
  from the backup", and then could not take one: pg_dump against ai_investment
  is a production read, and this repository has no path that performs one
  deliberately. The choice was between weakening the migration guard - making
  the dangerous operation easier so the safe one became possible - and giving
  the safe operation its own door. This is the door.

  WHAT DECIDES. Nothing here. Every rule lives in
  ProductionBackupPolicy.Evaluate, in AI.Investment.Infrastructure, which is
  pure and has its own tests. This script loads that assembly and does what it
  is told, so the script and the tests can never disagree about what is
  allowed - which is the failure mode a hand-mirrored PowerShell guard has.

  WHAT IT REQUIRES.
    AIINV_PRODUCTION_BACKUP_DB     the target, explicitly. No fallback.
    AIINV_ALLOW_PRODUCTION_BACKUP  the exact acknowledgement token.
    AIINV_PRODUCTION_BACKUP_DIR    an absolute directory, outside bin/ obj/
                                   artifacts/ temp/ tmp/ .git/.

  WHAT IT CANNOT DO. It runs pg_dump and nothing else, inside a session pinned
  to default_transaction_read_only=on. There is no statement here that could
  create, alter, drop, insert, update or delete, and the architecture tests
  assert that there is not.

  WHAT IT NEVER PRINTS. The connection string, the password, or any part of
  either. Only the database name the policy parsed out, the file it wrote, that
  file's SHA-256 and size, and the tool versions.
  ---------------------------------------------------------------------------
#>

[CmdletBinding()]
param(
    # Where the PostgreSQL client tools live. Overridable because a machine may
    # have several versions and the one that took the backup is recorded.
    [string] $PgBin = 'C:\Program Files\PostgreSQL\16\bin'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src\AI.Investment.Infrastructure\bin\Release\net8.0\AI.Investment.Infrastructure.dll'

if (-not (Test-Path -LiteralPath $assembly)) {
    Write-Host "REFUSED: $assembly is not built. Run scripts\build-check.cmd first."
    exit 2
}

Add-Type -Path $assembly

$policy = [AI.Investment.Infrastructure.Persistence.ProductionBackupPolicy]

$target        = [Environment]::GetEnvironmentVariable($policy::TargetEnvironmentVariable)
$acknowledged  = [Environment]::GetEnvironmentVariable($policy::AcknowledgementEnvironmentVariable)
$destination   = [Environment]::GetEnvironmentVariable($policy::DestinationEnvironmentVariable)
$takenAtUtc    = [DateTime]::UtcNow

$exists = [Func[string, bool]] { param($path) Test-Path -LiteralPath $path -PathType Leaf }

$decision = $policy::Evaluate($target, $acknowledged, $destination, $takenAtUtc, $exists)

Write-Host '  --------------------------------------------------------------'
Write-Host '   production backup'
Write-Host "   database    : $(if ($decision.Database) { $decision.Database } else { '(not named)' })"
Write-Host "   destination : $(if ($destination) { $destination } else { '(not set)' })"
Write-Host "   file        : $(if ($decision.FileName) { $decision.FileName } else { '(none)' })"
Write-Host "   decision    : $(if ($decision.Allowed) { 'ALLOWED' } else { 'REFUSED' })"
Write-Host "   $($decision.Message)"
Write-Host '  --------------------------------------------------------------'

if (-not $decision.Allowed) { exit $decision.ExitCode }

# The connection string is parsed here and never leaves this scope. pg_dump takes
# the password through PGPASSWORD rather than an argument, so it cannot appear in
# a process listing.
$map = @{}
foreach ($part in $target.Split(';')) {
    if ($part -match '^\s*([^=]+)\s*=\s*(.*)\s*$') { $map[$Matches[1].Trim().ToLower()] = $Matches[2] }
}
foreach ($key in @('host', 'port', 'username', 'password')) {
    if (-not $map.ContainsKey($key)) {
        Write-Host "REFUSED: the target does not carry '$key'."
        exit $policy::ExitNoTarget
    }
}

$dump = Join-Path $destination $decision.FileName
$sidecar = $dump + '.metadata.json'

$pgDump = Join-Path $PgBin 'pg_dump.exe'
if (-not (Test-Path -LiteralPath $pgDump)) {
    Write-Host "REFUSED: pg_dump was not found at $pgDump."
    exit 2
}

if (-not (Test-Path -LiteralPath $destination -PathType Container)) {
    New-Item -ItemType Directory -Path $destination | Out-Null
}

$previousPassword = $env:PGPASSWORD
$previousOptions = $env:PGOPTIONS

try {
    $env:PGPASSWORD = $map['password']

    # Belt and braces. pg_dump has no write path, and this makes its session
    # incapable of one even if it did.
    $env:PGOPTIONS = '-c default_transaction_read_only=on'

    $toolVersion = (& $pgDump --version) -join ' '
    $started = [DateTime]::UtcNow

    & $pgDump `
        --host $map['host'] --port $map['port'] --username $map['username'] `
        --no-password --format=custom --no-owner --no-privileges `
        --file $dump --dbname $decision.Database

    if ($LASTEXITCODE -ne 0) {
        Write-Host "pg_dump failed with exit $LASTEXITCODE. No metadata was written."
        exit $LASTEXITCODE
    }

    $finished = [DateTime]::UtcNow
    $file = Get-Item -LiteralPath $dump
    $sha = (Get-FileHash -LiteralPath $dump -Algorithm SHA256).Hash.ToLowerInvariant()

    $serverVersion = & (Join-Path $PgBin 'psql.exe') `
        --host $map['host'] --port $map['port'] --username $map['username'] --dbname $decision.Database `
        --no-password --no-psqlrc --quiet --tuples-only --no-align --command 'select version()'

    # The sidecar is what the restore runbook checks against. It carries no
    # credential and no host: identity, size, digest and provenance only.
    [ordered]@{
        Schema          = 'production-backup@1'
        Database        = $decision.Database
        FileName        = $decision.FileName
        SizeBytes       = $file.Length
        Sha256          = $sha
        Format          = 'custom'
        TakenAtUtc      = $started.ToString('o')
        CompletedAtUtc  = $finished.ToString('o')
        DurationSeconds = [math]::Round(($finished - $started).TotalSeconds, 1)
        PgDumpVersion   = $toolVersion
        ServerVersion   = ($serverVersion -join ' ').Trim()
        ReadOnlySession = $true
        TakenBy         = 'scripts/backup-production.ps1'
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $sidecar -Encoding UTF8

    Write-Host ''
    Write-Host "   backup written : $($decision.FileName)"
    Write-Host "   bytes          : $($file.Length)"
    Write-Host "   sha256         : $sha"
    Write-Host "   pg_dump        : $toolVersion"
    Write-Host "   seconds        : $([math]::Round(($finished - $started).TotalSeconds, 1))"
    Write-Host "   metadata       : $(Split-Path -Leaf $sidecar)"
    Write-Host ''
    Write-Host '   Not yet a backup. Verify it by restoring it - see'
    Write-Host '   docs/Runbooks/DOM-5B-PRODUCTION-RESTORE.md, section B.'
}
finally {
    $env:PGPASSWORD = $previousPassword
    $env:PGOPTIONS = $previousOptions
}

exit 0
