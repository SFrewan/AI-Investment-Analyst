<#
  ---------------------------------------------------------------------------
  PAPER-DEPLOY-REVIEW-1: the controlled deployment rehearsal of migration 16.

  WHAT IT DOES. Runs PaperDeployRehearsalTests (tests/AI.Investment.Integration.Tests) with a chosen migration-15
  source: pg_dump of the source, pg_restore into a disposable clone, preflight, timed 15 -> 16, schema and
  preservation checks, idempotent re-apply, rollback with and without paper data, representative paper state through
  the real service, backup at 16 and restore into a second clone, and the protections on the restored copy.

  WHAT IT TOUCHES. The source is only read (pg_dump). Every database written is a disposable clone named
  ai_investment_pdr1_<12 hex>_disposable and is dropped afterwards. ai_investment is refused by name before any
  process starts - Production is backed up only through scripts/backup-production.ps1 and its own token.

  -Source  a *_tests database at migration 15 (default: a seeded disposable clone, as in the full suite).
           ai_investment_int1c_crossenv_tests is a Production-shaped copy (1,514,464 observations).

  WHAT IT NEVER PRINTS. A password or a connection string. The log carries database names, sizes, digests and times.
  ---------------------------------------------------------------------------
#>
[CmdletBinding()]
param(
    [string] $Source = '',
    [string] $Log = 'artifacts\verify\paper-deploy-review-1-rehearsal.log'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

if ($Source -eq 'ai_investment') {
    Write-Host 'REFUSED: ai_investment is Production. The rehearsal never reads or writes it.'
    exit 4
}

if ($Source -and -not $Source.EndsWith('_tests')) {
    Write-Host "REFUSED: '$Source' is not a *_tests database."
    exit 4
}

$local = Join-Path $repo 'scripts\verify.local.ps1'
if (Test-Path -LiteralPath $local) { . $local *> $null }

if ([string]::IsNullOrWhiteSpace($env:AIINV_TEST_POSTGRES)) {
    Write-Host 'STOPPING. AIINV_TEST_POSTGRES is not set.'
    exit 2
}

# The design-time variable names the evidence database on this machine; nothing here needs it.
Remove-Item Env:AIINV_DESIGNTIME_DB -ErrorAction SilentlyContinue
Remove-Item Env:Providers__Eodhd__ApiKey -ErrorAction SilentlyContinue
Remove-Item Env:EODHD_API_TOKEN -ErrorAction SilentlyContinue
$env:Providers__Eodhd__Enabled = 'false'
$env:Providers__SecEdgar__Enabled = 'false'

if ($Source) { $env:AIINV_REHEARSAL_SOURCE_DB = $Source } else { Remove-Item Env:AIINV_REHEARSAL_SOURCE_DB -ErrorAction SilentlyContinue }

$logDir = Split-Path -Parent (Join-Path $repo $Log)
if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Force $logDir | Out-Null }

dotnet test tests\AI.Investment.Integration.Tests\AI.Investment.Integration.Tests.csproj -c Release --nologo `
    --filter "FullyQualifiedName~PaperDeployRehearsalTests.The_controlled_rehearsal" `
    --logger "console;verbosity=detailed" *> (Join-Path $repo $Log)

$code = $LASTEXITCODE
Select-String -Path (Join-Path $repo $Log) -Pattern '^\s+(source|backup|restore|migrate)|Passed!|Failed!' | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique
exit $code
