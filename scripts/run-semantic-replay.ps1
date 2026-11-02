#requires -Version 5.1
<#
    SEMANTIC REPLAY (REPRO-SEAL-1). READ ONLY. NO NETWORK.

    Rebuilds the replay inputs of the MarketCap, Debt V1/V2/V3 and Rule 3/4/4 V1/V2 receipts from the
    durable evidence store, tracked declarations and read-only Production, then runs the existing gated
    bulk tests over them in dependency order and checks every receipt against the tracked manifests in
    declarations\reproducibility\.

    What it needs:
      - the durable evidence root: -EvidenceRoot, or AIINV_EVIDENCE_ROOT (scripts\verify.local.ps1 may set it);
      - AIINV_DESIGNTIME_DB (from scripts\verify.local.ps1), naming the Production database. A
        read-only session is forced (default_transaction_read_only=on) and re-checked server-side
        before any row is read.

    What it never does: write to any database, touch ai_investment_tests, fetch from any network host.
    Outbound HTTP is pointed at a closed local port, so an accidental request fails instead of leaving.

    Generated inputs and receipts go to a temporary workspace (-Workspace, default a new temp directory).
    Delete it freely; the recipe that rebuilds it is the tracked code and manifests.

    Exit code 0 = every receipt reproduced. Non-zero = refused; the failing step's log names the reason.
    Connection strings are never printed.
#>
[CmdletBinding()]
param(
    [string]$EvidenceRoot = $env:AIINV_EVIDENCE_ROOT,
    [string]$Workspace = (Join-Path ([System.IO.Path]::GetTempPath()) ("semantic-replay-" + [Guid]::NewGuid().ToString('N'))),
    [switch]$Reverse,
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$local = Join-Path $PSScriptRoot 'verify.local.ps1'
if (Test-Path $local) { . $local *> $null }
if ([string]::IsNullOrWhiteSpace($EvidenceRoot)) { $EvidenceRoot = $env:AIINV_EVIDENCE_ROOT }

if ([string]::IsNullOrWhiteSpace($EvidenceRoot) -or -not (Test-Path $EvidenceRoot)) {
    Write-Host 'STOPPING. No durable evidence root. Pass -EvidenceRoot or set AIINV_EVIDENCE_ROOT.'
    exit 2
}

if ([string]::IsNullOrWhiteSpace($env:AIINV_DESIGNTIME_DB)) {
    Write-Host 'STOPPING. AIINV_DESIGNTIME_DB is not set, so no read-only Production source is configured.'
    exit 2
}

# ---- isolation: read-only Production, no test database, no network, no providers -----------------
$env:AIINV_EVIDENCE_ROOT = $EvidenceRoot
$env:AIINV_REPLAY_PRODUCTION_DB = $env:AIINV_DESIGNTIME_DB.TrimEnd(';') + ';Options=-c default_transaction_read_only=on'
Remove-Item Env:AIINV_TEST_POSTGRES -ErrorAction SilentlyContinue
Remove-Item Env:AIINV_DESIGNTIME_DB -ErrorAction SilentlyContinue
$env:HTTP_PROXY = 'http://127.0.0.1:9'; $env:HTTPS_PROXY = 'http://127.0.0.1:9'; $env:ALL_PROXY = 'http://127.0.0.1:9'; $env:NO_PROXY = ''
$env:Providers__Eodhd__Enabled = 'false'; $env:Providers__SecEdgar__Enabled = 'false'

New-Item -ItemType Directory -Force -Path $Workspace | Out-Null
foreach ($d in 'v2', 'v3', 'npi', 'logs') { New-Item -ItemType Directory -Force -Path (Join-Path $Workspace $d) | Out-Null }

$project = 'tests\AI.Investment.Api.Tests\AI.Investment.Api.Tests.csproj'
$summary = Join-Path $Workspace 'replay-summary.txt'
"semantic replay  sdk $(dotnet --version)  reverse=$([bool]$Reverse)" | Out-File -Encoding utf8 $summary

if (-not $NoBuild) {
    dotnet build $project -c Release --nologo -v q 2>&1 | Out-File -Encoding utf8 (Join-Path $Workspace 'logs\build.log')
    if ($LASTEXITCODE -ne 0) { Write-Host 'STOPPING. The build failed; see logs\build.log.'; exit 3 }
}

function Step([string]$Name, [string]$Filter, [hashtable]$Vars) {
    foreach ($k in $Vars.Keys) { Set-Item "Env:$k" $Vars[$k] }
    $log = Join-Path $Workspace "logs\$Name.log"
    dotnet test $project -c Release --no-build --nologo --filter "FullyQualifiedName~$Filter" --logger 'console;verbosity=detailed' 2>&1 |
        Out-File -Encoding utf8 $log
    $code = $LASTEXITCODE
    foreach ($k in $Vars.Keys) { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }

    $text = Get-Content $log -Raw
    $passed = ([regex]::Matches($text, '(?m)^\s+Passed AI\.')).Count
    $other = ([regex]::Matches($text, '(?m)^\s+(Failed|Skipped) AI\.')).Count
    $line = '{0,-16} exit {1}  passed {2}  failed/skipped {3}' -f $Name, $code, $passed, $other
    $line | Tee-Object -FilePath $summary -Append

    if ($code -ne 0 -or $passed -lt 1 -or $other -ne 0) {
        Write-Host "REFUSED at $Name. See $log"
        exit 1
    }
}

$ev = $EvidenceRoot
$active = Join-Path $ev 'provider\eodhd-fundamentals\2afed18265f45ae57175ffa4e9612d128b3d865ced774aa7130d6e78d75ada20.json'
$delisted = Join-Path $ev 'provider\eodhd-fundamentals\db4e1a989f757954cba98c0d1b4d5ea3306c405ca8ffd5eb38709850a6790a3c.json'
$base = @{ AIINV_MARKETCAP_INPUTS = $Workspace; AIINV_MARKETCAP_STORE = (Join-Path $ev 'sha256') }
$sched = @{ AIINV_SCHED13_READ = '1'; AIINV_SCHED13_MANIFEST = (Join-Path $Workspace 'sched13-manifest.txt'); AIINV_SCHED13_STORE = (Join-Path $ev 'sec-schedule13'); AIINV_PROVIDER_SYMBOLS = $active }
$npi = $base + @{ AIINV_NPI_REVENUE = (Join-Path $Workspace 'revenue.txt'); AIINV_NPI_DEBT_V3_RECEIPT = (Join-Path $Workspace 'v3\debt-v3-receipt.txt'); AIINV_NPI_OUT = (Join-Path $Workspace 'npi') }

Step 'build-inputs'   'SemanticReplayInputBuildTests.Replay_inputs_are_rebuilt' ($base + @{ AIINV_REPLAY_BUILD = '1'; AIINV_REPLAY_REVERSE = $(if ($Reverse) { '1' } else { '0' }) })
Step 'sched13-active'  'ScheduleThirteenBulkReadTests' ($sched + @{ AIINV_SCHED13_RECEIPT = (Join-Path $Workspace 'sched-crossbind.txt') })
Step 'sched13-unified' 'ScheduleThirteenBulkReadTests' ($sched + @{ AIINV_PROVIDER_DELISTED = $delisted; AIINV_SCHED13_RECEIPT = (Join-Path $Workspace 'sched-crossbind-unified.txt') })
Step 'marketcap'      'MarketCapitalisationBulkTests' ($base + @{ AIINV_MARKETCAP_BUILD = '1'; AIINV_MARKETCAP_RECEIPT = (Join-Path $Workspace 'marketcap.sealed.txt') })
Step 'debt-v1'        'TotalDebtBulkTests.' ($base + @{ AIINV_DEBT_BUILD = '1'; AIINV_DEBT_RECEIPT = (Join-Path $Workspace 'debt-v1-receipt.txt') })
Step 'debt-v2'        'TotalDebtV2BulkTests' ($base + @{ AIINV_DEBT_V2_BUILD = '1'; AIINV_DEBT_V2_OUT = (Join-Path $Workspace 'v2') })
Step 'debt-v3'        'TotalDebtV3BulkTests' ($base + @{ AIINV_DEBT_V3_BUILD = '1'; AIINV_DEBT_V3_OUT = (Join-Path $Workspace 'v3') })
Step 'npi-1d'         'NonPermissibleIncomeBulkTests' ($npi + @{ AIINV_NPI_BUILD = '1' })
Step 'rule344-v1'     'NpiResearchInterpretationBulkTests' ($npi + @{ AIINV_NPI_RESEARCH = '1' })
Step 'rule344-v2'     'NpiResidualAuthorityBulkTests' ($npi + @{ AIINV_NPI_RESIDUAL = '1' })
Step 'receipts'       'SemanticReplayInputBuildTests.Replay_receipts_equal' ($base + @{ AIINV_REPLAY_VERIFY = '1' })

'' | Out-File -Encoding utf8 -Append $summary
foreach ($log in Get-ChildItem (Join-Path $Workspace 'logs') -Filter '*.log') {
    Select-String -Path $log.FullName -Pattern '^\s+(input |receipt |verified |object sets|InputDigest|TotalDebtV[123](Definition|Result)Digest|TotalDebtEvidencePolicyV3Digest|Rule344ResearchResult|MarketCapReadyPairs|IdentityReadyPairs|computable \d+, pass|ResearchFail\s|ResearchPass\s)' |
        ForEach-Object { "{0,-16}{1}" -f $log.BaseName, $_.Line.Trim() } | Out-File -Encoding utf8 -Append $summary
}

Write-Host "ALL RECEIPTS REPRODUCED. Workspace: $Workspace"
exit 0
