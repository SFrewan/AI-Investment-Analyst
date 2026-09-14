#requires -Version 7.0
<#
    CONTROLLED DISPOSABLE-DATABASE VERIFICATION
    Design: artifacts/verify/stage-f8.4a-...md. First run: F8.4B. Review: F8.4C. Hardening (Y1-Y9): F8.4D.

    WHAT IT DOES
      Runs the database-backed tests against two freshly generated, short-lived PostgreSQL databases on the
      local server, one at a time, and drops each by its generated name when its run has been verified:
        #1  aiinv_f84d_<run id>_int_tests  -> tests/AI.Investment.Integration.Tests
        #2  aiinv_f84d_<run id>_api_tests  -> tests/AI.Investment.Api.Tests
      then runs the five database-free test assemblies. <run id> = UTC stamp to the millisecond + 6 random hex digits.

    WHAT IT NEVER DOES
      - target ai_investment, ai_investment_tests, postgres, template0 or template1, or any name it did not generate;
      - read the API user secrets, AIINV_DESIGNTIME_DB or an inherited Database__ConnectionString;
      - run dotnet ef, create a migration, or pre-create a database (PostgresFixture drops a database that exists
        with no applied migrations, so each fixture's own MigrateAsync creates its database);
      - pass any AIINV_* variable to a test process except AIINV_TEST_POSTGRES;
      - change the persistent user or machine environment, user secrets, configuration, source, tests or Git;
      - drop a database on failure (databases are kept for diagnosis; -DropOnly removes them with proof).

    HARDENING (F8.4C section 10)
      Y1 fresh run directory; refuses a non-empty -OutputDirectory; monitor evidence must be this run's, sampled, and cover
         every child run.
      Y2 a test run passes only with exit code 0 AND a current, complete TRX with no failed/error/timeout/aborted result.
      Y3 try/finally: the monitor is stopped (by flag, then by process id), the running child is terminated, report.json is
         written, the lock is released; unhandled errors exit 9.
      Y4 -DropOnly requires the run record (run.json) naming the database, the same server identity, and a migration history
         that is absent or a prefix of the repository's.
      Y5 the runner process sets POWERSHELL_TELEMETRY_OPTOUT=1 and DOTNET_CLI_TELEMETRY_OPTOUT=1 (process scope); the monitor
         also watches pwsh and powershell processes.
      Y6 an exclusive lock file (atomic CreateNew) refuses a second runner; stale or malformed locks are refused, never deleted.
      Y7 child test processes and the monitor start from a cleared environment plus an OS allow-list.
      Y8 before each child run the stored per-user (HKCU) environment is checked; gates, database, provider-enable and
         environment-name overrides stored there are refused; stored credential names are recorded (never values).
      Y9 set comparisons tolerate empty sets; -Execute:$false is refused; every skipped test must name an AIINV_* gate.

    USAGE (PowerShell 7, Visual Studio closed, Release build present)
      pwsh -NoProfile -File scripts\run-disposable-db-verification.ps1 -SelfTest
      pwsh -NoProfile -File scripts\run-disposable-db-verification.ps1 -Execute [-OutputDirectory <new or empty dir>]
      pwsh -NoProfile -File scripts\run-disposable-db-verification.ps1 -DropOnly <generated name> -RunRecord <run.json>
      To apply the PowerShell telemetry opt-out to the host itself, launch with POWERSHELL_TELEMETRY_OPTOUT=1 already set.

    EXIT CODES
      0 verified   2 precondition (incl. lock, output directory, stored environment)   3 guard refused
      4 migration identity   5 test failure or invalid test evidence (databases kept)   6 protected-database change
      7 network activity or invalid monitor evidence   8 cleanup refused or incomplete   9 internal error
#>
[CmdletBinding(DefaultParameterSetName = 'SelfTest')]
param(
    [Parameter(ParameterSetName = 'SelfTest')] [switch] $SelfTest,
    [Parameter(ParameterSetName = 'Execute')] [switch] $Execute,
    [Parameter(ParameterSetName = 'Execute')] [string] $OutputDirectory,
    [Parameter(ParameterSetName = 'DropOnly', Mandatory = $true)] [string] $DropOnly,
    [Parameter(ParameterSetName = 'DropOnly', Mandatory = $true)] [string] $RunRecord
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

class RunnerStop : System.Exception {
    [int] $Code
    RunnerStop([int] $code, [string] $message) : base($message) { $this.Code = $code }
}

$Root = Split-Path -Parent $PSScriptRoot

# ---------------------------------------------------------------------------------------------------------------
# Identity rules (F8.4A section 11; run id per Y6)
# ---------------------------------------------------------------------------------------------------------------

$ProtectedDatabases = @('ai_investment', 'ai_investment_tests', 'postgres', 'template0', 'template1')
$RunIdPattern = '^\d{8}t\d{9}z_[0-9a-f]{6}$'
$DisposablePattern = '^aiinv_f84d_\d{8}t\d{9}z_[0-9a-f]{6}_(int|api)_tests$'
$AllowedHosts = @('127.0.0.1', 'localhost')
$AllowedPort = 5432
$MaintenanceDatabase = 'postgres'
$EvidenceDatabase = 'ai_investment_tests'
$RunRecordSchema = 'aiinv-disposable-db-run@1'
$DefaultLockPath = Join-Path ([IO.Path]::GetTempPath()) 'aiinv-disposable-db-runner.lock'
$MonitorProcessNames = @('dotnet', 'testhost', 'testhost.x86', 'pwsh', 'powershell')

$OsVariables = @('ALLUSERSPROFILE', 'APPDATA', 'CommonProgramFiles', 'CommonProgramFiles(x86)', 'CommonProgramW6432', 'COMPUTERNAME', 'ComSpec',
    'HOMEDRIVE', 'HOMEPATH', 'LOCALAPPDATA', 'NUMBER_OF_PROCESSORS', 'OS', 'Path', 'PATHEXT', 'PROCESSOR_ARCHITECTURE', 'PROCESSOR_IDENTIFIER',
    'PROCESSOR_LEVEL', 'PROCESSOR_REVISION', 'ProgramData', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432', 'PUBLIC', 'SystemDrive',
    'SystemRoot', 'TEMP', 'TMP', 'USERDOMAIN', 'USERNAME', 'USERPROFILE', 'windir', 'DOTNET_ROOT', 'NUGET_PACKAGES')

$script:ReportPath = $null
$script:Report = $null

function Stop-Run([int] $Code, [string] $Why) { throw [RunnerStop]::new($Code, $Why) }

function Get-RunnerStop([System.Exception] $Exception) {
    $e = $Exception
    while ($null -ne $e) {
        if ($e -is [RunnerStop]) { return $e }
        $e = $e.InnerException
    }
    return $null
}

function Resolve-ExitCode([System.Exception] $Exception) {
    $stop = Get-RunnerStop $Exception
    if ($stop) { return $stop.Code }
    return 9
}

function Write-Report([string] $Line) {
    Write-Host $Line
    if ($script:ReportPath) { Add-Content -LiteralPath $script:ReportPath -Value $Line }
}

function Get-ConnectionValue([string] $ConnectionString, [string[]] $Keys) {
    if ([string]::IsNullOrWhiteSpace($ConnectionString)) { return '' }
    foreach ($key in $Keys) {
        if ($ConnectionString -match ('(?i)(^|;)\s*' + [regex]::Escape($key) + '\s*=\s*([^;]+)')) { return $Matches[2].Trim() }
    }
    return ''
}

<# G1-G6: a pure decision over one connection string and the name this run generated. No connection is opened. #>
function Test-DisposableIdentity([string] $ConnectionString, [string] $ExpectedName) {
    $hostName = Get-ConnectionValue $ConnectionString @('Host', 'Server')
    $port = Get-ConnectionValue $ConnectionString @('Port')
    $database = Get-ConnectionValue $ConnectionString @('Database')
    $user = Get-ConnectionValue $ConnectionString @('Username', 'User ID', 'User')

    $refuse = {
        param($reason)
        [pscustomobject]@{ Allowed = $false; Reason = $reason; Host = $hostName; Port = $port; Database = $database }
    }

    if (-not $hostName -or -not $port -or -not $database -or -not $user) { return & $refuse 'G1: host, port, database and user must all be named' }
    if ($AllowedHosts -notcontains $hostName.ToLowerInvariant()) { return & $refuse ("G2: host '" + $hostName + "' is not loopback") }
    if ($port -ne [string]$AllowedPort) { return & $refuse ("G3: port '" + $port + "' is not " + $AllowedPort) }
    if ($ProtectedDatabases -contains $database.Trim().ToLowerInvariant()) { return & $refuse ("G4: '" + $database + "' is a protected database") }
    if ($database -cnotmatch $DisposablePattern) { return & $refuse ("G5: '" + $database + "' does not match the disposable pattern") }
    if ([string]::IsNullOrEmpty($ExpectedName) -or $database -cne $ExpectedName) { return & $refuse ("G6: '" + $database + "' is not the name this run generated") }

    return [pscustomobject]@{ Allowed = $true; Reason = 'G1-G6 pass'; Host = $hostName; Port = $port; Database = $database }
}

function Assert-DisposableIdentity([string] $ConnectionString, [string] $ExpectedName, [string] $Stage) {
    $result = Test-DisposableIdentity $ConnectionString $ExpectedName
    Write-Report ("  guard [" + $Stage + "] " + $ExpectedName + ": " + $(if ($result.Allowed) { 'ALLOW' } else { 'REFUSE' }) + " - " + $result.Reason +
        " (host=" + $result.Host + " port=" + $result.Port + " database=" + $result.Database + ")")
    if ($script:Report) { $script:Report.Guards += [pscustomobject]@{ Stage = $Stage; Name = $ExpectedName; Allowed = $result.Allowed; Reason = $result.Reason } }
    if (-not $result.Allowed) { Stop-Run 3 ("identity guard refused at " + $Stage + ": " + $result.Reason) }
}

# ---------------------------------------------------------------------------------------------------------------
# Y9: set comparison and switch handling
# ---------------------------------------------------------------------------------------------------------------

function Test-SameSet([object[]] $A, [object[]] $B) {
    $left = @($A | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_ } | Sort-Object -CaseSensitive)
    $right = @($B | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_ } | Sort-Object -CaseSensitive)
    return (($left -join "`n") -ceq ($right -join "`n"))
}

function Test-ExecuteSwitch([string] $ParameterSetName, [bool] $ExecuteValue) {
    if ($ParameterSetName -eq 'Execute' -and -not $ExecuteValue) { return '-Execute:$false was supplied; nothing is executed without -Execute' }
    return $null
}

function Test-SkipReasons($Skipped) {
    $problems = @()
    foreach ($s in @($Skipped)) {
        if ($s.Reason -notmatch 'AIINV_[A-Z0-9_]+') { $problems += ("skip without a named AIINV_* gate: " + $s.Test + " (" + $s.Reason + ")") }
    }
    return , $problems
}

# ---------------------------------------------------------------------------------------------------------------
# Y7: explicit child and monitor environments
# ---------------------------------------------------------------------------------------------------------------

function New-OsEnvironmentMap([scriptblock] $Lookup) {
    $map = [ordered]@{}
    foreach ($name in $OsVariables) {
        $value = & $Lookup $name
        if ($null -ne $value) { $map[$name] = [string]$value }
    }
    return $map
}

function New-ChildEnvironmentMap([scriptblock] $Lookup, [string] $DatabaseConnection) {
    $map = New-OsEnvironmentMap $Lookup
    $map['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $map['DOTNET_NOLOGO'] = '1'
    $map['Providers__Eodhd__Enabled'] = 'false'
    $map['Providers__SecEdgar__Enabled'] = 'false'
    if ($DatabaseConnection) {
        $map['AIINV_TEST_POSTGRES'] = $DatabaseConnection
        $map['Database__ConnectionString'] = $DatabaseConnection
    }
    return $map
}

<# The environment a child test process receives: built from the allow-list, then refused (exit 3) unless G9 passes. #>
function New-VerifiedChildEnvironment([scriptblock] $Lookup, [string] $DatabaseConnection, [string] $Label) {
    $map = New-ChildEnvironmentMap $Lookup $DatabaseConnection
    $problems = Test-ChildEnvironment $map $DatabaseConnection
    if ($problems.Count -gt 0) { Stop-Run 3 ("G9 child environment refused for ${Label}: " + ($problems -join '; ')) }
    return $map
}

function Get-EnvironmentValue($Environment, [string] $Key) {
    if ($Environment.Contains($Key)) { return $Environment[$Key] }
    return $null
}

<# G9: the child environment. Exactly one AIINV_* variable may exist, and only when it names this run's database. #>
function Test-ChildEnvironment($Environment, [string] $ExpectedDatabaseConnection) {
    $problems = @()
    foreach ($key in @($Environment.Keys)) {
        if ($key -like 'AIINV_*' -and $key -ne 'AIINV_TEST_POSTGRES') { $problems += "unexpected $key" }
        if ($key -like 'ConnectionStrings__*') { $problems += "unexpected $key" }
        if ($key -like 'Database__*' -and $key -ne 'Database__ConnectionString') { $problems += "unexpected $key" }
        if ($key -like 'RawArchive__*') { $problems += "unexpected $key" }
        if ($key -like 'Providers__*' -and $key -notin @('Providers__Eodhd__Enabled', 'Providers__SecEdgar__Enabled')) { $problems += "unexpected $key" }
        if ($key -in @('ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT')) { $problems += "unexpected $key" }
        if ($key -match '(?i)(api_?key|token|secret|password)' -and $key -notin @('AIINV_TEST_POSTGRES', 'Database__ConnectionString')) { $problems += "credential-shaped $key" }
    }
    if ((Get-EnvironmentValue $Environment 'Providers__Eodhd__Enabled') -ne 'false') { $problems += 'EODHD not disabled' }
    if ((Get-EnvironmentValue $Environment 'Providers__SecEdgar__Enabled') -ne 'false') { $problems += 'SEC not disabled' }
    if ((Get-EnvironmentValue $Environment 'DOTNET_CLI_TELEMETRY_OPTOUT') -ne '1') { $problems += 'telemetry not opted out' }
    if ($ExpectedDatabaseConnection) {
        if ((Get-EnvironmentValue $Environment 'AIINV_TEST_POSTGRES') -cne $ExpectedDatabaseConnection) { $problems += 'AIINV_TEST_POSTGRES is not this run''s disposable database' }
        if ((Get-EnvironmentValue $Environment 'Database__ConnectionString') -cne $ExpectedDatabaseConnection) { $problems += 'Database__ConnectionString is not this run''s disposable database' }
    }
    else {
        if ($Environment.Contains('AIINV_TEST_POSTGRES') -or $Environment.Contains('Database__ConnectionString')) { $problems += 'a database variable is present for a database-free run' }
    }
    return , $problems
}

# ---------------------------------------------------------------------------------------------------------------
# Y8: stored per-user (HKCU) environment
# ---------------------------------------------------------------------------------------------------------------

function Get-StoredUserEnvironmentNames {
    $key = Get-Item -LiteralPath 'HKCU:\Environment' -ErrorAction SilentlyContinue
    if ($null -eq $key) { return , @() }
    return , @($key.GetValueNames())
}

function Test-StoredEnvironment([string[]] $Names) {
    $problems = @()
    $credentials = @()
    foreach ($n in @($Names)) {
        if ($n -like 'AIINV_*' -or $n -like 'Database__*' -or $n -like 'ConnectionStrings__*' -or $n -match '^(?i)Providers__.+__Enabled$' -or $n -in @('ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT')) {
            $problems += "stored user environment contains $n"
        }
        if ($n -match '^(?i)Providers__.+__ApiKey$' -or $n -match '(?i)(api_?key|token|secret|password)') { $credentials += $n }
    }
    return [pscustomobject]@{ Problems = $problems; CredentialNames = @($credentials | Sort-Object) }
}

function Assert-StoredEnvironment([string] $Stage) {
    $result = Test-StoredEnvironment (Get-StoredUserEnvironmentNames)
    if ($result.Problems.Count -gt 0) { Stop-Run 2 ("Y8 stored user environment refused at ${Stage}: " + ($result.Problems -join '; ')) }
    Write-Report ("  stored user environment [$Stage]: no gate/database/provider-enable/environment override; credential-shaped names present (values not read): " +
        $(if ($result.CredentialNames.Count) { $result.CredentialNames -join ', ' } else { '(none)' }))
    return $result
}

# ---------------------------------------------------------------------------------------------------------------
# Y1: output directory and monitor evidence
# ---------------------------------------------------------------------------------------------------------------

function Test-OutputDirectoryFresh([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return "$Path exists and is not a directory" }
    $entries = @(Get-ChildItem -LiteralPath $Path -Force -Name)
    if ($entries.Count -gt 0) { return ("$Path is not empty (" + (($entries | Select-Object -First 5) -join ', ') + "); a previous run's output is never reused") }
    return $null
}

function Read-JsonFile([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try { return (Get-Content -LiteralPath $Path -Raw) | ConvertFrom-Json } catch { return 'unreadable' }
}

<# Timestamps are UTC ticks (integers) so a JSON round trip cannot change their precision or kind. #>
function Test-MonitorEvidence($Started, $Summary, [string] $RunId, [int] $MonitorPid, [datetime] $RunStartUtc, [datetime] $FirstChildStartUtc, [datetime] $LastChildEndUtc) {
    $problems = @()
    if ($null -eq $Started -or $Started -is [string]) { return , @('monitor.started missing or unreadable') }
    if ($null -eq $Summary -or $Summary -is [string]) { return , @('monitor.summary missing or unreadable') }
    foreach ($p in @('runId', 'pid', 'startedUtcTicks')) { if (-not ($Started.PSObject.Properties.Name -contains $p)) { return , @("monitor.started lacks $p") } }
    foreach ($p in @('runId', 'pid', 'samples', 'processesSeen', 'lines', 'firstSampleUtcTicks', 'lastSampleUtcTicks')) { if (-not ($Summary.PSObject.Properties.Name -contains $p)) { return , @("monitor.summary lacks $p") } }
    if ([string]$Started.runId -cne $RunId -or [string]$Summary.runId -cne $RunId) { $problems += 'monitor evidence belongs to another run' }
    if ([int]$Started.pid -ne $MonitorPid -or [int]$Summary.pid -ne $MonitorPid) { $problems += 'monitor evidence was written by another process' }
    if ([int64]$Started.startedUtcTicks -lt $RunStartUtc.Ticks) { $problems += 'monitor.started predates the run start' }
    if ([int]$Summary.samples -le 0) { $problems += 'monitor recorded zero samples' }
    if ([int]$Summary.processesSeen -le 0) { $problems += 'monitor observed zero processes' }
    if ([int]$Summary.samples -gt 0) {
        if ([int64]$Summary.firstSampleUtcTicks -gt $FirstChildStartUtc.Ticks) { $problems += 'monitor began sampling after the first child run started' }
        if ([int64]$Summary.lastSampleUtcTicks -lt $LastChildEndUtc.Ticks) { $problems += 'monitor stopped sampling before the last child run ended' }
    }
    return , $problems
}

# ---------------------------------------------------------------------------------------------------------------
# Y2: test-run evidence (exit code AND a current, complete TRX)
# ---------------------------------------------------------------------------------------------------------------

function Test-TestRunEvidence([int] $ExitCode, [string] $TrxText, [datetime] $RunStartUtc, $TrxWriteUtc) {
    $problems = @()
    $result = [pscustomobject]@{ Valid = $false; Problems = $null; Total = 0; Passed = 0; Failed = @(); Skipped = @() }
    if ($ExitCode -ne 0) { $problems += "exit code $ExitCode" }
    if ([string]::IsNullOrEmpty($TrxText)) { $problems += 'TRX missing'; $result.Problems = $problems; return $result }
    if ($null -eq $TrxWriteUtc -or ([datetime]$TrxWriteUtc) -lt $RunStartUtc) { $problems += 'TRX is not from this run' }
    try { [xml]$trx = $TrxText } catch { $problems += 'TRX unreadable'; $result.Problems = $problems; return $result }

    $nsm = [System.Xml.XmlNamespaceManager]::new($trx.NameTable)
    $nsm.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
    $summary = $trx.SelectSingleNode('//t:ResultSummary', $nsm)
    $counters = $trx.SelectSingleNode('//t:ResultSummary/t:Counters', $nsm)
    if ($null -eq $summary -or $null -eq $counters) { $problems += 'TRX has no ResultSummary/Counters'; $result.Problems = $problems; return $result }
    if ($summary.GetAttribute('outcome') -cne 'Completed') { $problems += ("TRX ResultSummary outcome " + $summary.GetAttribute('outcome')) }
    foreach ($c in @('failed', 'error', 'timeout', 'aborted', 'notRunnable', 'disconnected', 'passedButRunAborted', 'inProgress', 'pending', 'inconclusive')) {
        $v = $counters.GetAttribute($c)
        if ($v -and [int]$v -gt 0) { $problems += "TRX counter $c=$v" }
    }

    $results = @($trx.SelectNodes('//t:UnitTestResult', $nsm))
    $result.Total = $results.Count
    if ($results.Count -eq 0) { $problems += 'TRX contains no test results' }
    if ([string]$results.Count -ne $counters.GetAttribute('total')) { $problems += ("TRX result count " + $results.Count + " differs from counter total " + $counters.GetAttribute('total')) }
    $result.Passed = @($results | Where-Object { $_.outcome -eq 'Passed' }).Count
    $result.Failed = @($results | Where-Object { $_.outcome -notin @('Passed', 'NotExecuted') } | ForEach-Object { $_.outcome + ': ' + $_.testName })
    if ($result.Failed.Count -gt 0) { $problems += ("TRX results not Passed/NotExecuted: " + $result.Failed.Count) }
    $result.Skipped = @($results | Where-Object { $_.outcome -eq 'NotExecuted' } | ForEach-Object {
        $message = $_.SelectSingleNode('t:Output/t:ErrorInfo/t:Message', $nsm)
        if (-not $message) { $message = $_.SelectSingleNode('t:Output/t:StdOut', $nsm) }
        [pscustomobject]@{ Test = $_.testName; Reason = $(if ($message) { ($message.InnerText -replace '\s+', ' ').Trim() } else { '' }) }
    })
    $result.Problems = $problems
    $result.Valid = ($problems.Count -eq 0)
    return $result
}

# ---------------------------------------------------------------------------------------------------------------
# Y6: exclusive lock file
# ---------------------------------------------------------------------------------------------------------------

function Test-LockContent([string] $Text, [scriptblock] $IsProcessAlive) {
    try { $lock = $Text | ConvertFrom-Json } catch { return [pscustomobject]@{ State = 'malformed'; Detail = 'lock content is not JSON' } }
    if ($null -eq $lock -or $lock -isnot [pscustomobject] -or -not ($lock.PSObject.Properties.Name -contains 'runId') -or -not ($lock.PSObject.Properties.Name -contains 'pid') -or -not ($lock.PSObject.Properties.Name -contains 'processStartUtcTicks')) {
        return [pscustomobject]@{ State = 'malformed'; Detail = 'lock is missing runId, pid or processStartUtcTicks' }
    }
    if ([string]$lock.runId -cnotmatch $RunIdPattern) { return [pscustomobject]@{ State = 'malformed'; Detail = 'lock runId does not match the run-id pattern' } }
    if (& $IsProcessAlive ([int]$lock.pid) ([int64]$lock.processStartUtcTicks)) {
        return [pscustomobject]@{ State = 'held'; Detail = ("run " + $lock.runId + " (pid " + $lock.pid + ") is active") }
    }
    return [pscustomobject]@{ State = 'stale'; Detail = ("run " + $lock.runId + " (pid " + $lock.pid + ") is not running; confirm no runner is active, then remove the lock file manually") }
}

$DefaultIsProcessAlive = {
    param([int] $ProcessId, [int64] $StartUtcTicks)
    # A pid is reused by Windows, so the process must also have started at the recorded instant.
    $p = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $p) { return $false }
    try { return ([math]::Abs($p.StartTime.ToUniversalTime().Ticks - $StartUtcTicks) -lt [TimeSpan]::TicksPerSecond) }
    catch { return $true }
}

function New-RunLock([string] $Path, [string] $RunId, [scriptblock] $IsProcessAlive) {
    $content = [ordered]@{ schema = 'aiinv-disposable-db-lock@1'; runId = $RunId; pid = $PID; processStartUtcTicks = (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks; createdUtcTicks = [DateTime]::UtcNow.Ticks } | ConvertTo-Json -Compress
    try {
        $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes($content)
            $stream.Write($bytes, 0, $bytes.Length)
        }
        finally { $stream.Dispose() }
        return [pscustomobject]@{ Acquired = $true; State = 'acquired'; Detail = $Path }
    }
    catch [System.IO.IOException] {
        $existing = ''
        try { $existing = [IO.File]::ReadAllText($Path) } catch { $existing = '' }
        $classified = Test-LockContent $existing $IsProcessAlive
        return [pscustomobject]@{ Acquired = $false; State = $classified.State; Detail = $classified.Detail }
    }
}

function Remove-RunLock([string] $Path, [string] $RunId) {
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    try { $lock = [IO.File]::ReadAllText($Path) | ConvertFrom-Json } catch { return $false }
    if ([string]$lock.runId -cne $RunId -or [int]$lock.pid -ne $PID) { return $false }
    Remove-Item -LiteralPath $Path -Force
    return $true
}

# ---------------------------------------------------------------------------------------------------------------
# Y4: drop-only proof
# ---------------------------------------------------------------------------------------------------------------

function Test-MigrationPrefix([string[]] $Applied, [string[]] $Expected) {
    $a = @($Applied); $e = @($Expected)
    if ($a.Count -gt $e.Count) { return $false }
    for ($i = 0; $i -lt $a.Count; $i++) { if ($a[$i] -cne $e[$i]) { return $false } }
    return $true
}

function Test-DropOnlyProof([string] $Name, $Record, $Credentials, $LiveServer, [bool] $Exists, [string] $CurrentDatabase, [string[]] $Applied, [string[]] $Expected) {
    $problems = @()
    if ($null -eq $Record -or $Record -is [string]) { return , @('run record missing or unreadable') }
    if ([string]$Record.schema -cne $RunRecordSchema) { $problems += 'run record schema mismatch' }
    if ([string]$Record.runId -cnotmatch $RunIdPattern) { $problems += 'run record runId malformed' }
    $recorded = @()
    if ($Record.PSObject.Properties.Name -contains 'databases') { $recorded = @($Record.databases.PSObject.Properties | ForEach-Object { [string]$_.Value }) }
    if ($recorded -cnotcontains $Name) { $problems += "run record does not name $Name" }
    elseif ($Name -cnotlike ("aiinv_f84d_" + $Record.runId + "_*")) { $problems += 'database name does not carry the recorded runId' }
    $identity = Test-DisposableIdentity ("Host=" + $Credentials.Host + ";Port=" + $Credentials.Port + ";Username=" + $Credentials.Username + ";Database=" + $Name) $Name
    if (-not $identity.Allowed) { $problems += $identity.Reason }
    if ([string]$Record.host -cne [string]$Credentials.Host -or [string]$Record.port -ne [string]$Credentials.Port) { $problems += 'run record host/port differ from the configured server' }
    if ($null -eq $LiveServer) { $problems += 'live server identity unavailable' }
    else {
        if ([string]$LiveServer.address -cne [string]$Record.serverAddress -or [string]$LiveServer.port -ne [string]$Record.serverPort) { $problems += 'live server address/port differ from the run record' }
        if ([string]$LiveServer.systemIdentifier -cne [string]$Record.systemIdentifier) { $problems += 'live server system identifier differs from the run record' }
    }
    if (-not $Exists) { $problems += "$Name does not exist" }
    elseif ($CurrentDatabase -cne $Name) { $problems += 'current_database() does not equal the name' }
    if ($Exists -and -not (Test-MigrationPrefix $Applied $Expected)) { $problems += 'migration history is not absent or a prefix of the repository list' }
    return , $problems
}

# ---------------------------------------------------------------------------------------------------------------
# Y5: runner host telemetry
# ---------------------------------------------------------------------------------------------------------------

function Set-RunnerHostTelemetry {
    # Process scope only. The PowerShell host reads its own opt-out at startup; set it before launching pwsh for that.
    [Environment]::SetEnvironmentVariable('POWERSHELL_TELEMETRY_OPTOUT', '1', [EnvironmentVariableTarget]::Process)
    [Environment]::SetEnvironmentVariable('DOTNET_CLI_TELEMETRY_OPTOUT', '1', [EnvironmentVariableTarget]::Process)
}

# ---------------------------------------------------------------------------------------------------------------
# Monitor (Y1, Y3, Y5, Y7)
# ---------------------------------------------------------------------------------------------------------------

$MonitorScriptText = @'
$dir = $args[0]; $runId = $args[1]
$log = Join-Path $dir 'monitor.txt'; Set-Content -LiteralPath $log -Value ''
$names = @('__NAMES__'); $samples = 0; $seen = @{}; $first = $null; $last = $null
while ($true) {
  # The stop flag is read before sampling, so the final sample is always taken after the flag was written.
  $stopRequested = Test-Path -LiteralPath (Join-Path $dir 'monitor.stop')
  $now = [DateTime]::UtcNow; if ($null -eq $first) { $first = $now }
  $current = @{}; Get-Process -Name $names -ErrorAction SilentlyContinue | ForEach-Object { $current[$_.Id] = $_.ProcessName; $seen[$_.Id] = $_.ProcessName }
  if ($current.Count -gt 0) {
    netstat -ano -p TCP | ForEach-Object {
      $f = @(($_ -split '\s+') | Where-Object { $_ -ne '' })
      if ($f.Count -ge 5 -and $f[0] -eq 'TCP' -and $current.ContainsKey([int]$f[4]) -and $f[2] -notmatch '^(127\.|0\.0\.0\.0:|\[::1\]:|\[::\]:|\*:)') {
        Add-Content -LiteralPath $log -Value ("{0:o} pid={1} {2} -> {3} {4}" -f [DateTime]::UtcNow, $f[4], $current[[int]$f[4]], $f[2], $f[3])
      }
    }
  }
  $samples++; $last = [DateTime]::UtcNow
  if ($samples -eq 1) { Set-Content -LiteralPath (Join-Path $dir 'monitor.started') -Value (@{ runId = $runId; pid = $PID; startedUtcTicks = $first.Ticks; startedUtc = $first.ToString('o') } | ConvertTo-Json -Compress) }
  if ($stopRequested) { break }
  Start-Sleep -Milliseconds 250
}
$lines = @(Get-Content -LiteralPath $log | Where-Object { $_ -ne '' }).Count
$summary = @{ runId = $runId; pid = $PID; samples = $samples; processesSeen = $seen.Count; lines = $lines; firstSampleUtcTicks = $first.Ticks; lastSampleUtcTicks = $last.Ticks; firstSampleUtc = $first.ToString('o'); lastSampleUtc = $last.ToString('o') }
Set-Content -LiteralPath (Join-Path $dir 'monitor.summary') -Value ($summary | ConvertTo-Json -Compress)
'@

function Start-MonitorProcess([string] $Directory, [string] $RunId, [datetime] $RunStartUtc) {
    foreach ($f in @('monitor.stop', 'monitor.started', 'monitor.summary', 'monitor.txt')) {
        if (Test-Path -LiteralPath (Join-Path $Directory $f)) { Stop-Run 7 "Y1: $f already exists in $Directory" }
    }
    $scriptPath = Join-Path $Directory 'monitor.ps1'
    Set-Content -LiteralPath $scriptPath -Value ($MonitorScriptText -replace "'__NAMES__'", (($MonitorProcessNames | ForEach-Object { "'" + $_ + "'" }) -join ','))
    $psi = [System.Diagnostics.ProcessStartInfo]::new('powershell.exe')
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    foreach ($a in @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $scriptPath, $Directory, $RunId)) { $psi.ArgumentList.Add($a) }
    $psi.Environment.Clear()
    $monitorEnvironment = New-OsEnvironmentMap { param($n) [Environment]::GetEnvironmentVariable($n) }
    foreach ($k in $monitorEnvironment.Keys) { $psi.Environment[$k] = $monitorEnvironment[$k] }
    $process = [System.Diagnostics.Process]::Start($psi)

    $deadline = (Get-Date).AddSeconds(60)
    while ($true) {
        $started = Read-JsonFile (Join-Path $Directory 'monitor.started')
        if ($started -and $started -isnot [string] -and [string]$started.runId -ceq $RunId -and [int]$started.pid -eq $process.Id) { break }
        if ($process.HasExited) { Stop-Run 7 'Y1: monitor exited before recording a sample' }
        if ((Get-Date) -gt $deadline) { Stop-Run 7 'Y1: monitor did not record a first sample' }
        Start-Sleep -Milliseconds 200
    }
    return $process
}

function Stop-MonitorProcess($Process, [string] $Directory) {
    if ($null -eq $Process) { return 'not started' }
    Set-Content -LiteralPath (Join-Path $Directory 'monitor.stop') -Value 'stop'
    if ($Process.WaitForExit(30000)) { return 'stopped by flag' }
    try { $Process.Kill($true) } catch { }
    $null = $Process.WaitForExit(10000)
    return 'terminated by process id'
}

<# Y3: the one cleanup routine used by -Execute's finally block and by the self-test. #>
function Complete-RunCleanup($State) {
    $notes = @()
    if ($State.CurrentChild -and -not $State.CurrentChild.HasExited) {
        try { $State.CurrentChild.Kill($true); $notes += 'running child terminated' } catch { $notes += 'running child could not be terminated' }
    }
    if ($State.MonitorProcess) {
        $notes += ('monitor ' + (Stop-MonitorProcess $State.MonitorProcess $State.Directory))
        $State.MonitorProcess = $null
    }
    if ($State.LockPath -and $State.LockAcquired) {
        if (Remove-RunLock $State.LockPath $State.RunId) { $notes += 'lock released' } else { $notes += 'lock not released (not owned)' }
        $State.LockAcquired = $false
    }
    if ($State.Directory -and (Test-Path -LiteralPath $State.Directory)) {
        $State.Report.Cleanup = @($notes + 'report.json written')
        $State.Report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $State.Directory 'report.json')
        $notes += 'report.json written'
    }
    return , $notes
}

# ---------------------------------------------------------------------------------------------------------------
# Self-test: guard, hardening and cleanup decisions; no database, no provider
# ---------------------------------------------------------------------------------------------------------------

function Invoke-SelfTest {
    $script:SelfTestCount = 0
    $script:SelfTestFailures = 0
    $check = {
        param([string] $Area, [string] $Name, [bool] $Ok, [string] $Detail)
        $script:SelfTestCount++
        if (-not $Ok) { $script:SelfTestFailures++ }
        Write-Host ('  ' + $(if ($Ok) { 'PASS' } else { 'FAIL' }) + '  [' + $Area + '] ' + $Name + $(if ($Detail) { ' -> ' + $Detail } else { '' }))
    }
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('aiinv-f84d-selftest-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null

    try {
        # ---- identity guard (F8.4B cases, pattern updated to f84d) ----
        $runId = '20260913t201500123z_0a1b2c'
        $good = "aiinv_f84d_${runId}_int_tests"
        $base = 'Host=127.0.0.1;Port=5432;Username=u;Password=p;Database='
        $cases = @(
            @{ N = 'generated name accepted'; Cs = $base + $good; E = $good; A = $true },
            @{ N = 'api generated name accepted'; Cs = $base + "aiinv_f84d_${runId}_api_tests"; E = "aiinv_f84d_${runId}_api_tests"; A = $true },
            @{ N = 'ai_investment refused'; Cs = $base + 'ai_investment'; E = 'ai_investment'; A = $false },
            @{ N = 'ai_investment_tests refused'; Cs = $base + 'ai_investment_tests'; E = 'ai_investment_tests'; A = $false },
            @{ N = 'AI_INVESTMENT_TESTS (case) refused'; Cs = $base + 'AI_INVESTMENT_TESTS'; E = 'AI_INVESTMENT_TESTS'; A = $false },
            @{ N = 'postgres refused'; Cs = $base + 'postgres'; E = 'postgres'; A = $false },
            @{ N = 'template0 refused'; Cs = $base + 'template0'; E = 'template0'; A = $false },
            @{ N = 'template1 refused'; Cs = $base + 'template1'; E = 'template1'; A = $false },
            @{ N = 'other _tests name refused'; Cs = $base + 'someone_else_tests'; E = 'someone_else_tests'; A = $false },
            @{ N = 'pattern-shaped but not generated refused'; Cs = $base + 'aiinv_f84d_20260101t000000000z_ffffff_int_tests'; E = $good; A = $false },
            @{ N = 'uppercase pattern refused'; Cs = $base + $good.ToUpperInvariant(); E = $good.ToUpperInvariant(); A = $false },
            @{ N = 'old f84b name refused'; Cs = $base + 'aiinv_f84b_20260913t202035z_int_tests'; E = 'aiinv_f84b_20260913t202035z_int_tests'; A = $false },
            @{ N = 'remote host refused'; Cs = 'Host=10.0.0.5;Port=5432;Username=u;Password=p;Database=' + $good; E = $good; A = $false },
            @{ N = 'other port refused'; Cs = 'Host=127.0.0.1;Port=5433;Username=u;Password=p;Database=' + $good; E = $good; A = $false },
            @{ N = 'missing database refused'; Cs = 'Host=127.0.0.1;Port=5432;Username=u;Password=p'; E = $good; A = $false },
            @{ N = 'missing user refused'; Cs = 'Host=127.0.0.1;Port=5432;Password=p;Database=' + $good; E = $good; A = $false }
        )
        foreach ($c in $cases) { $r = Test-DisposableIdentity $c.Cs $c.E; & $check 'guard' $c.N ($r.Allowed -eq $c.A) $r.Reason }
        $generated = New-RunId
        & $check 'guard' 'generated run id matches the run-id pattern' ($generated -cmatch $RunIdPattern) $generated
        & $check 'guard' 'two generated run ids differ' ((New-RunId) -cne (New-RunId)) ''

        # ---- Y1 ----
        $dir = Join-Path $tmp 'y1-stop'; New-Item -ItemType Directory $dir | Out-Null; Set-Content (Join-Path $dir 'monitor.stop') 'stop'
        & $check 'Y1' 'leftover monitor.stop refuses the output directory' ($null -ne (Test-OutputDirectoryFresh $dir)) (Test-OutputDirectoryFresh $dir)
        $dir = Join-Path $tmp 'y1-monitor'; New-Item -ItemType Directory $dir | Out-Null; Set-Content (Join-Path $dir 'monitor.summary') '{"samples":999}'
        & $check 'Y1' 'stale monitor output refuses the output directory' ($null -ne (Test-OutputDirectoryFresh $dir)) ''
        $dir = Join-Path $tmp 'y1-trx'; New-Item -ItemType Directory $dir | Out-Null; Set-Content (Join-Path $dir 'int-full.trx') '<TestRun/>'
        & $check 'Y1' 'stale TRX refuses the output directory' ($null -ne (Test-OutputDirectoryFresh $dir)) ''
        $dir = Join-Path $tmp 'y1-empty'; New-Item -ItemType Directory $dir | Out-Null
        & $check 'Y1' 'empty or new output directory accepted' ($null -eq (Test-OutputDirectoryFresh $dir) -and $null -eq (Test-OutputDirectoryFresh (Join-Path $tmp 'y1-new'))) ''
        $runStart = [datetime]::Parse('2026-09-13T20:00:00.0000000Z', $null, [Globalization.DateTimeStyles]::RoundtripKind)
        $childStart = $runStart.AddSeconds(10); $childEnd = $runStart.AddSeconds(100)
        $newStarted = { param($ticks) [pscustomobject]@{ runId = $runId; pid = 4242; startedUtcTicks = $ticks } }
        $newSummary = {
            param($id, $samples, $seen, $lastTicks)
            [pscustomobject]@{ runId = $id; pid = 4242; samples = $samples; processesSeen = $seen; lines = 0; firstSampleUtcTicks = $runStart.AddSeconds(1).Ticks; lastSampleUtcTicks = $lastTicks }
        }
        $started = & $newStarted $runStart.AddSeconds(1).Ticks
        $summaryOk = & $newSummary $runId 300 12 $runStart.AddSeconds(101).Ticks
        $p = Test-MonitorEvidence $started $summaryOk $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'valid monitor with samples accepted' ($p.Count -eq 0) ($p -join '; ')
        $p = Test-MonitorEvidence $started (& $newSummary $runId 0 0 $runStart.AddSeconds(101).Ticks) $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'zero-sample, zero-process monitor refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence $started $null $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'missing monitor summary refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence $null $summaryOk $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'missing monitor.started refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence $started 'unreadable' $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'unreadable monitor summary refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence (& $newStarted $runStart.AddHours(-1).Ticks) $summaryOk $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'monitor.started predating the run refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence $started (& $newSummary '20260101t000000000z_ffffff' 300 12 $runStart.AddSeconds(101).Ticks) $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'monitor evidence of another run refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence $started $summaryOk $runId 5151 $runStart $childStart $childEnd
        & $check 'Y1' 'monitor evidence written by another process refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-MonitorEvidence $started (& $newSummary $runId 300 12 $runStart.AddSeconds(50).Ticks) $runId 4242 $runStart $childStart $childEnd
        & $check 'Y1' 'monitor not covering the last child run refused' ($p.Count -gt 0) ($p -join '; ')

        # ---- Y2 ----
        $trx = {
            param([string] $SummaryOutcome, [string] $Counters, [string[]] $Outcomes)
            $rows = ($Outcomes | ForEach-Object { '<UnitTestResult testName="T' + [guid]::NewGuid().ToString('N') + '" outcome="' + $_ + '"><Output><ErrorInfo><Message>Set AIINV_GATE=1 to run.</Message></ErrorInfo></Output></UnitTestResult>' }) -join ''
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>' + $rows + '</Results><ResultSummary outcome="' + $SummaryOutcome + '"><Counters ' + $Counters + ' /></ResultSummary></TestRun>'
        }
        $now = $runStart.AddMinutes(5)
        $validTrx = & $trx 'Completed' 'total="3" executed="2" passed="2" failed="0" error="0" timeout="0" aborted="0" notRunnable="0"' @('Passed', 'Passed', 'NotExecuted')
        $r = Test-TestRunEvidence 0 $validTrx $runStart $now
        & $check 'Y2' 'exit 0 with a valid, current TRX accepted' ($r.Valid -and $r.Total -eq 3 -and $r.Passed -eq 2 -and $r.Skipped.Count -eq 1) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 1 $validTrx $runStart $now
        & $check 'Y2' 'exit code 1 refused even with a valid TRX' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 $null $runStart $null
        & $check 'Y2' 'missing TRX refused' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 (& $trx 'Aborted' 'total="2" passed="1" aborted="1"' @('Passed', 'Aborted')) $runStart $now
        & $check 'Y2' 'aborted result refused' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 (& $trx 'Failed' 'total="2" passed="1" error="1"' @('Passed', 'Error')) $runStart $now
        & $check 'Y2' 'error result refused' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 (& $trx 'Failed' 'total="2" passed="1" timeout="1"' @('Passed', 'Timeout')) $runStart $now
        & $check 'Y2' 'timeout result refused' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 (& $trx 'Completed' 'total="2" passed="2" aborted="1"' @('Passed', 'Passed')) $runStart $now
        & $check 'Y2' 'aborted counter refused even when every row passed' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 $validTrx $runStart $runStart.AddMinutes(-5)
        & $check 'Y2' 'TRX older than the run refused' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 (& $trx 'Completed' 'total="5" passed="2"' @('Passed', 'Passed')) $runStart $now
        & $check 'Y2' 'incomplete TRX (rows fewer than total) refused' (-not $r.Valid) ($r.Problems -join '; ')
        $r = Test-TestRunEvidence 0 '<not-xml' $runStart $now
        & $check 'Y2' 'unreadable TRX refused' (-not $r.Valid) ($r.Problems -join '; ')

        # ---- Y3 ----
        & $check 'Y3' 'RunnerStop exit code preserved' ((Resolve-ExitCode ([RunnerStop]::new(5, 'x'))) -eq 5) ''
        & $check 'Y3' 'unexpected exception maps to exit 9' ((Resolve-ExitCode ([System.InvalidOperationException]::new('x'))) -eq 9) ''
        & $check 'Y3' 'wrapped RunnerStop exit code preserved' ((Resolve-ExitCode ([System.Management.Automation.RuntimeException]::new('outer', [RunnerStop]::new(7, 'inner')))) -eq 7) ''
        $dir = Join-Path $tmp 'y3-monitor'; New-Item -ItemType Directory $dir | Out-Null
        $state = [pscustomobject]@{ RunId = $runId; Directory = $dir; MonitorProcess = $null; CurrentChild = $null; LockPath = $null; LockAcquired = $false; Report = [pscustomobject]@{ Outcome = 'self-test'; Cleanup = @() } }
        $monitorPid = 0; $notes = @(); $failureSeen = $false
        try {
            $state.MonitorProcess = Start-MonitorProcess $dir $runId ([DateTime]::UtcNow.AddSeconds(-5))
            $monitorPid = $state.MonitorProcess.Id
            throw [System.InvalidOperationException]::new('simulated failure after the monitor started')
        }
        catch { $failureSeen = ((Resolve-ExitCode $_.Exception) -eq 9) }
        finally { $notes = Complete-RunCleanup $state }
        $alive = ($monitorPid -gt 0) -and ($null -ne (Get-Process -Id $monitorPid -ErrorAction SilentlyContinue))
        $written = Read-JsonFile (Join-Path $dir 'report.json')
        & $check 'Y3' 'monitor stopped and report written after a failure' ($failureSeen -and $monitorPid -gt 0 -and -not $alive -and (Test-Path (Join-Path $dir 'monitor.stop')) -and $written -and $written -isnot [string] -and @($written.Cleanup).Count -ge 2) ("pid $monitorPid; " + ($notes -join '; '))

        # ---- Y1 against a real monitor process ----
        $dir = Join-Path $tmp 'y1-real-stop'; New-Item -ItemType Directory $dir | Out-Null; Set-Content (Join-Path $dir 'monitor.stop') 'stop'
        $code = 0
        try { $null = Start-MonitorProcess $dir $runId ([DateTime]::UtcNow) } catch { $code = Resolve-ExitCode $_.Exception }
        & $check 'Y1' 'monitor refuses to start beside a leftover monitor.stop (exit 7)' ($code -eq 7) "exit $code"
        $dir = Join-Path $tmp 'y1-real'; New-Item -ItemType Directory $dir | Out-Null
        $realStart = [DateTime]::UtcNow
        $monitor = Start-MonitorProcess $dir $runId $realStart
        $windowStart = [DateTime]::UtcNow
        Start-Sleep -Milliseconds 1200
        $windowEnd = [DateTime]::UtcNow
        $stopped = Stop-MonitorProcess $monitor $dir
        $p = Test-MonitorEvidence (Read-JsonFile (Join-Path $dir 'monitor.started')) (Read-JsonFile (Join-Path $dir 'monitor.summary')) $runId $monitor.Id $realStart $windowStart $windowEnd
        $s = Read-JsonFile (Join-Path $dir 'monitor.summary')
        & $check 'Y1' 'real monitor produces valid evidence covering the window' ($stopped -eq 'stopped by flag' -and $p.Count -eq 0) ("$stopped; samples=" + $(if ($s -and $s -isnot [string]) { $s.samples } else { '?' }) + '; ' + ($p -join '; '))
        $p = Test-MonitorEvidence (Read-JsonFile (Join-Path $dir 'monitor.started')) (Read-JsonFile (Join-Path $dir 'monitor.summary')) '20260101t000000000z_ffffff' $monitor.Id $realStart $windowStart $windowEnd
        & $check 'Y1' 'real monitor evidence refused when reused by another run' ($p.Count -gt 0) ($p -join '; ')

        # ---- Y4 ----
        $record = [pscustomobject]@{ schema = $RunRecordSchema; runId = $runId; databases = [pscustomobject]@{ int = $good; api = "aiinv_f84d_${runId}_api_tests" }; host = '127.0.0.1'; port = '5432'; serverAddress = '127.0.0.1'; serverPort = '5432'; systemIdentifier = '7400000000000000001' }
        $creds = [pscustomobject]@{ Host = '127.0.0.1'; Port = 5432; Username = 'postgres' }
        $live = [pscustomobject]@{ address = '127.0.0.1'; port = '5432'; systemIdentifier = '7400000000000000001' }
        $repo = @('m1', 'm2', 'm3')
        $p = Test-DropOnlyProof $good $record $creds $live $true $good @('m1', 'm2', 'm3') $repo
        & $check 'Y4' 'recorded, generated, same-server database with full history allowed' ($p.Count -eq 0) ($p -join '; ')
        $p = Test-DropOnlyProof $good $record $creds $live $true $good @('m1') $repo
        & $check 'Y4' 'partially migrated recorded database allowed (prefix)' ($p.Count -eq 0) ($p -join '; ')
        $p = Test-DropOnlyProof 'ai_investment_tests' $record $creds $live $true 'ai_investment_tests' @() $repo
        & $check 'Y4' 'protected database refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-DropOnlyProof 'aiinv_f84d_backup_int_tests' $record $creds $live $true 'aiinv_f84d_backup_int_tests' @() $repo
        & $check 'Y4' 'look-alike database refused' ($p.Count -gt 0) ($p -join '; ')
        $unproven = 'aiinv_f84d_20260101t000000000z_abcdef_int_tests'
        $p = Test-DropOnlyProof $unproven $record $creds $live $true $unproven @() $repo
        & $check 'Y4' 'generated-looking but unrecorded database refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-DropOnlyProof $good $record $creds ([pscustomobject]@{ address = '127.0.0.1'; port = '5432'; systemIdentifier = '7499999999999999999' }) $true $good @() $repo
        & $check 'Y4' 'wrong server identity refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-DropOnlyProof $good $record $creds $live $true $good @('m1', 'other') $repo
        & $check 'Y4' 'foreign migration history refused' ($p.Count -gt 0) ($p -join '; ')
        $p = Test-DropOnlyProof $good $null $creds $live $true $good @() $repo
        & $check 'Y4' 'missing run record refused' ($p.Count -gt 0) ($p -join '; ')

        # ---- Y5 ----
        $saved = @{ P = [Environment]::GetEnvironmentVariable('POWERSHELL_TELEMETRY_OPTOUT', 'Process'); D = [Environment]::GetEnvironmentVariable('DOTNET_CLI_TELEMETRY_OPTOUT', 'Process') }
        Set-RunnerHostTelemetry
        & $check 'Y5' 'runner process telemetry opt-outs set (process scope)' ($env:POWERSHELL_TELEMETRY_OPTOUT -eq '1' -and $env:DOTNET_CLI_TELEMETRY_OPTOUT -eq '1') ''
        [Environment]::SetEnvironmentVariable('POWERSHELL_TELEMETRY_OPTOUT', $saved.P, 'Process'); [Environment]::SetEnvironmentVariable('DOTNET_CLI_TELEMETRY_OPTOUT', $saved.D, 'Process')
        & $check 'Y5' 'monitor watches pwsh and powershell as well as dotnet/testhost' (($MonitorProcessNames -contains 'pwsh') -and ($MonitorProcessNames -contains 'powershell') -and ($MonitorProcessNames -contains 'dotnet') -and ($MonitorProcessNames -contains 'testhost')) ($MonitorProcessNames -join ',')

        # ---- Y6 ----
        $lockPath = Join-Path $tmp 'runner.lock'
        $alwaysAlive = { param($id, $start) $true }
        $neverAlive = { param($id, $start) $false }
        $l = New-RunLock $lockPath $runId $DefaultIsProcessAlive
        & $check 'Y6' 'valid lock acquired' ($l.Acquired) $l.State
        $l2 = New-RunLock $lockPath '20260913t201500999z_ffffff' $DefaultIsProcessAlive
        & $check 'Y6' 'existing lock held by a live runner refuses' ((-not $l2.Acquired) -and $l2.State -eq 'held') $l2.Detail
        & $check 'Y6' 'lock not released by a different run' (-not (Remove-RunLock $lockPath '20260913t201500999z_ffffff') -and (Test-Path $lockPath)) ''
        & $check 'Y6' 'own lock released' ((Remove-RunLock $lockPath $runId) -and -not (Test-Path $lockPath)) ''
        Set-Content -LiteralPath $lockPath -Value 'not json'
        $l = New-RunLock $lockPath $runId $DefaultIsProcessAlive
        & $check 'Y6' 'malformed lock refused and kept' ((-not $l.Acquired) -and $l.State -eq 'malformed' -and (Test-Path $lockPath)) $l.Detail
        Set-Content -LiteralPath $lockPath -Value (@{ runId = '20260101t000000000z_abcdef'; pid = 999999; processStartUtcTicks = 638000000000000000 } | ConvertTo-Json -Compress)
        $l = New-RunLock $lockPath $runId $neverAlive
        & $check 'Y6' 'stale lock refused and kept (never deleted)' ((-not $l.Acquired) -and $l.State -eq 'stale' -and (Test-Path $lockPath)) $l.Detail
        Remove-Item -LiteralPath $lockPath -Force
        $raceLock = Join-Path $tmp 'race.lock'
        $newRunLock = ${function:New-RunLock}.ToString(); $testLockContent = ${function:Test-LockContent}.ToString(); $pattern = $RunIdPattern
        $outcomes = 1..8 | ForEach-Object -ThrottleLimit 8 -Parallel {
            ${function:Test-LockContent} = $using:testLockContent
            ${function:New-RunLock} = $using:newRunLock
            $RunIdPattern = $using:pattern
            (New-RunLock $using:raceLock ('20260913t201500' + ('{0:000}' -f (100 + $_)) + 'z_00000' + $_) { param($id, $start) $true }).Acquired
        }
        $wins = @($outcomes | Where-Object { $_ }).Count
        & $check 'Y6' 'eight concurrent acquisitions: exactly one wins' ($wins -eq 1) "winners=$wins"

        # ---- Y7 ----
        $fakeParent = @{ Path = 'C:\x'; TEMP = 'C:\t'; USERPROFILE = 'C:\u'; Providers__Eodhd__ApiKey = 'SECRET'; EODHD_API_TOKEN = 'SECRET'; SEC_API_KEY = 'SECRET'; AIINV_LIVE_SMOKE = '1'; AIINV_DESIGNTIME_DB = 'Host=x;Database=ai_investment'; Database__ConnectionString = 'Host=x;Database=ai_investment'; ASPNETCORE_ENVIRONMENT = 'Development' }
        $lookup = { param($n) if ($fakeParent.ContainsKey($n)) { $fakeParent[$n] } else { $null } }.GetNewClosure()
        $disposable = 'Host=127.0.0.1;Port=5432;Username=u;Password=p;Database=' + $good
        $child = New-ChildEnvironmentMap $lookup $disposable
        $leaked = @($child.Keys | Where-Object { $_ -in @('Providers__Eodhd__ApiKey', 'EODHD_API_TOKEN', 'SEC_API_KEY', 'AIINV_LIVE_SMOKE', 'AIINV_DESIGNTIME_DB', 'ASPNETCORE_ENVIRONMENT') })
        $p = Test-ChildEnvironment $child $disposable
        & $check 'Y7' 'child environment built from a credential-laden parent carries no key, gate or override' ($leaked.Count -eq 0 -and $p.Count -eq 0 -and $child['Database__ConnectionString'] -ceq $disposable -and $child['Path'] -eq 'C:\x') ("keys: " + ($child.Keys -join ','))
        $monitorEnv = New-OsEnvironmentMap $lookup
        & $check 'Y7' 'monitor environment carries only OS variables' (@($monitorEnv.Keys | Where-Object { $_ -notin $OsVariables }).Count -eq 0 -and -not $monitorEnv.Contains('Providers__Eodhd__ApiKey')) ($monitorEnv.Keys -join ',')
        $code = 0; $verified = $null
        try { $verified = New-VerifiedChildEnvironment $lookup $disposable 'self-test-db' } catch { $code = Resolve-ExitCode $_.Exception }
        & $check 'Y7' 'verified child environment for a database run is accepted as used by Invoke-TestRun' ($code -eq 0 -and $null -ne $verified -and $verified['AIINV_TEST_POSTGRES'] -ceq $disposable) "exit $code"
        $code = 0; $verified = $null
        try { $verified = New-VerifiedChildEnvironment $lookup $null 'self-test-nodb' } catch { $code = Resolve-ExitCode $_.Exception }
        & $check 'Y7' 'verified child environment for a database-free run carries no database variable' ($code -eq 0 -and $null -ne $verified -and -not $verified.Contains('AIINV_TEST_POSTGRES') -and -not $verified.Contains('Database__ConnectionString')) "exit $code"
        $bad = New-ChildEnvironmentMap $lookup $disposable; $bad['EODHD_API_TOKEN'] = 'SECRET'
        $p = Test-ChildEnvironment $bad $disposable
        & $check 'Y7' 'credential-shaped variable in a child environment refused' ($p.Count -gt 0) ($p -join '; ')

        # ---- Y8 ----
        $s = Test-StoredEnvironment @('Path', 'TEMP', 'TMP', 'OneDrive', 'EODHD_API_TOKEN', 'Providers__Eodhd__ApiKey')
        & $check 'Y8' 'stored credentials only: allowed, names recorded' ($s.Problems.Count -eq 0 -and $s.CredentialNames.Count -eq 2) ($s.CredentialNames -join ', ')
        foreach ($n in @('AIINV_LIVE_SMOKE', 'Database__ConnectionString', 'ConnectionStrings__Default', 'Providers__Eodhd__Enabled', 'ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT')) {
            $s = Test-StoredEnvironment @('Path', $n)
            & $check 'Y8' "stored $n refused" ($s.Problems.Count -gt 0) ($s.Problems -join '; ')
        }

        # ---- Y9 ----
        & $check 'Y9' 'empty sets compare equal without error' ((Test-SameSet @() @()) -and -not (Test-SameSet @() @('a')) -and (Test-SameSet @('b', 'a') @('a', 'b'))) ''
        & $check 'Y9' '-Execute:$false refused' ($null -ne (Test-ExecuteSwitch 'Execute' $false) -and $null -eq (Test-ExecuteSwitch 'Execute' $true)) ''
        $p = Test-SkipReasons @([pscustomobject]@{ Test = 'A'; Reason = 'Set AIINV_BACKFILL=1 to run it' })
        & $check 'Y9' 'skip naming an AIINV_* gate accepted' ($p.Count -eq 0) ''
        $p = Test-SkipReasons @([pscustomobject]@{ Test = 'B'; Reason = 'Could not start a PostgreSQL container' })
        & $check 'Y9' 'skip without a named gate refused' ($p.Count -gt 0) ($p -join '; ')

        # ---- G9 environment (F8.4B cases) ----
        $cleanDb = $base + $good
        $envGood = [ordered]@{ AIINV_TEST_POSTGRES = $cleanDb; Database__ConnectionString = $cleanDb; Providers__Eodhd__Enabled = 'false'; Providers__SecEdgar__Enabled = 'false'; DOTNET_CLI_TELEMETRY_OPTOUT = '1'; Path = 'x' }
        $envBad = [ordered]@{} + $envGood; $envBad['AIINV_LIVE_SMOKE'] = '1'; $envBad['ASPNETCORE_ENVIRONMENT'] = 'Development'
        $envNoTelemetry = [ordered]@{} + $envGood; $envNoTelemetry.Remove('DOTNET_CLI_TELEMETRY_OPTOUT')
        & $check 'G9' 'clean child environment accepted' ((Test-ChildEnvironment $envGood $cleanDb).Count -eq 0) ''
        & $check 'G9' 'gate + Development refused' ((Test-ChildEnvironment $envBad $cleanDb).Count -gt 0) ''
        & $check 'G9' 'telemetry not opted out refused' ((Test-ChildEnvironment $envNoTelemetry $cleanDb).Count -gt 0) ''
    }
    finally {
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host ('  self-test: ' + $script:SelfTestCount + ' checks, ' + $script:SelfTestFailures + ' failed')
    exit $(if ($script:SelfTestFailures -eq 0) { 0 } else { 9 })
}

function New-RunId {
    $stamp = [DateTime]::UtcNow.ToString("yyyyMMdd't'HHmmssfff'z'", [Globalization.CultureInfo]::InvariantCulture)
    $bytes = [byte[]]::new(3)
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    return $stamp + '_' + ([BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
}

if ($PSCmdlet.ParameterSetName -eq 'SelfTest') { Invoke-SelfTest }

$switchProblem = Test-ExecuteSwitch $PSCmdlet.ParameterSetName ([bool]$Execute)
if ($switchProblem) { Write-Host ('STOP (exit 2): ' + $switchProblem); exit 2 }

# ---------------------------------------------------------------------------------------------------------------
# Database plumbing
# ---------------------------------------------------------------------------------------------------------------

function Import-Npgsql {
    $bin = Join-Path $Root 'tests\AI.Investment.Api.Tests\bin\Release\net8.0'
    $npgsql = Join-Path $bin 'Npgsql.dll'
    if (-not (Test-Path -LiteralPath $npgsql)) { Stop-Run 2 ('Npgsql.dll not found at ' + $npgsql + '. Build Release first.') }
    [System.AppDomain]::CurrentDomain.add_AssemblyResolve({
        param($sender, $eventArgs)
        $candidate = Join-Path $bin ((New-Object System.Reflection.AssemblyName($eventArgs.Name)).Name + '.dll')
        if (Test-Path -LiteralPath $candidate) { return [System.Reflection.Assembly]::LoadFrom($candidate) }
        return $null
    }.GetNewClosure())
    Add-Type -Path $npgsql
}

function Get-TemplateCredentials {
    $cs = $env:AIINV_TEST_POSTGRES
    if ([string]::IsNullOrWhiteSpace($cs)) {
        $local = Join-Path $PSScriptRoot 'verify.local.ps1'
        if (-not (Test-Path -LiteralPath $local)) { Stop-Run 2 'AIINV_TEST_POSTGRES is not set and scripts\verify.local.ps1 is absent' }
        $tokens = $null; $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($local, [ref]$tokens, [ref]$errors)
        $assignment = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$env:AIINV_TEST_POSTGRES' }, $true) | Select-Object -First 1
        if (-not $assignment -or $assignment.Right.Expression -isnot [System.Management.Automation.Language.StringConstantExpressionAst]) { Stop-Run 2 'AIINV_TEST_POSTGRES is not a literal in scripts\verify.local.ps1' }
        $cs = $assignment.Right.Expression.Value
    }
    $template = [Npgsql.NpgsqlConnectionStringBuilder]::new($cs)
    return [pscustomobject]@{ Host = $template.Host; Port = $template.Port; Username = $template.Username; Password = $template.Password }
}

function New-ConnectionString($Credentials, [string] $Database, [switch] $ReadOnly) {
    $b = [Npgsql.NpgsqlConnectionStringBuilder]::new()
    $b.Host = $Credentials.Host
    $b.Port = $Credentials.Port
    $b.Username = $Credentials.Username
    $b.Password = $Credentials.Password
    $b.Database = $Database
    if ($ReadOnly) { $b.Options = '-c default_transaction_read_only=on'; $b.Pooling = $false }
    return $b.ConnectionString
}

function Invoke-Query([string] $ConnectionString, [string] $Sql, [hashtable] $Parameters = @{}) {
    $connection = [Npgsql.NpgsqlConnection]::new($ConnectionString)
    $connection.Open()
    try {
        $command = $connection.CreateCommand()
        $command.CommandText = $Sql
        foreach ($name in $Parameters.Keys) { $null = $command.Parameters.AddWithValue($name, $Parameters[$name]) }
        $reader = $command.ExecuteReader()
        $rows = @()
        while ($reader.Read()) {
            $row = [ordered]@{}
            for ($i = 0; $i -lt $reader.FieldCount; $i++) { $row[$reader.GetName($i)] = if ($reader.IsDBNull($i)) { $null } else { $reader.GetValue($i) } }
            $rows += [pscustomobject]$row
        }
        $reader.Close()
        return , $rows
    }
    finally { $connection.Dispose() }
}

function Test-DatabaseExists($Credentials, [string] $Name) {
    $rows = Invoke-Query (New-ConnectionString $Credentials $MaintenanceDatabase -ReadOnly) 'SELECT count(*) AS n FROM pg_database WHERE datname = @name' @{ name = $Name }
    return ([int64]$rows[0].n -gt 0)
}

function Get-DatabaseList($Credentials) {
    return @((Invoke-Query (New-ConnectionString $Credentials $MaintenanceDatabase -ReadOnly) 'SELECT datname FROM pg_database ORDER BY datname') | ForEach-Object { $_.datname })
}

function Get-LiveServerIdentity($Credentials) {
    $rows = Invoke-Query (New-ConnectionString $Credentials $MaintenanceDatabase -ReadOnly) "SELECT host(inet_server_addr()) AS address, inet_server_port()::text AS port, (SELECT system_identifier::text FROM pg_control_system()) AS system_identifier"
    return [pscustomobject]@{ address = [string]$rows[0].address; port = [string]$rows[0].port; systemIdentifier = [string]$rows[0].system_identifier }
}

function Get-ProtectedStatistics($Credentials) {
    return Invoke-Query (New-ConnectionString $Credentials $MaintenanceDatabase -ReadOnly) @'
SELECT datname, numbackends, xact_commit, tup_inserted, tup_updated, tup_deleted, COALESCE(stats_reset::text, '') AS stats_reset
FROM pg_stat_database WHERE datname IN ('ai_investment', 'ai_investment_tests') ORDER BY datname
'@
}

function Get-EvidenceCensus($Credentials) {
    $cs = New-ConnectionString $Credentials $EvidenceDatabase -ReadOnly
    $identity = Invoke-Query $cs "SELECT current_database() AS db, current_setting('transaction_read_only') AS ro"
    if ($identity[0].db -ne $EvidenceDatabase -or $identity[0].ro -ne 'on') { Stop-Run 6 'evidence census session is not a read-only session on ai_investment_tests' }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $hash = { param($text) ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))) -replace '-', '').ToLowerInvariant() }
    $counts = [ordered]@{}
    foreach ($t in @('observations', 'companies', 'securities', 'security_identifiers', 'listing_events', 'quarantined_payloads', 'processed_actions', 'ingestion_runs')) {
        $counts[$t] = [int64](Invoke-Query $cs ('SELECT count(*) AS n FROM ' + $t))[0].n
    }
    foreach ($r in (Invoke-Query $cs 'SELECT rule_id, rule_version, count(*) AS n FROM determinations GROUP BY 1, 2 ORDER BY 1')) { $counts[('determinations ' + $r.rule_id + '@' + $r.rule_version)] = [int64]$r.n }
    $factSets = Invoke-Query $cs "SELECT output_canonical FROM determinations WHERE rule_id = 'sec-8k-document-evidence' ORDER BY output_content_hash"
    $counts['sealed fact lines'] = @($factSets | ForEach-Object { $_.output_canonical -split "`n" } | Where-Object { $_ -match "`t" }).Count
    foreach ($r in (Invoke-Query $cs "SELECT substring(output_canonical from 'state=[A-Za-z]+$') AS state, count(*) AS n FROM determinations WHERE rule_id = 'gate6.breach-evidence-link' GROUP BY 1 ORDER BY 1")) { $counts[('links ' + $r.state)] = [int64]$r.n }
    $dumps = [ordered]@{
        factsets     = "SELECT inputs::text || '|' || output_content_hash || '|' || as_of_utc::text || '|' || output_canonical AS x FROM determinations WHERE rule_id = 'sec-8k-document-evidence' ORDER BY as_of_utc, output_content_hash"
        links        = "SELECT output_canonical AS x FROM determinations WHERE rule_id = 'gate6.breach-evidence-link' ORDER BY output_canonical"
        breachseals  = "SELECT output_content_hash || '|' || as_of_utc::text || '|' || output_canonical AS x FROM determinations WHERE rule_id = 'gate6.breach' ORDER BY output_canonical"
        observations = "SELECT subject_identifier || '|' || attribute || '|' || value::text AS x FROM observations ORDER BY subject_identifier, attribute, value::text"
    }
    $hashes = [ordered]@{}
    foreach ($k in $dumps.Keys) { $hashes[$k] = & $hash ((@(Invoke-Query $cs $dumps[$k]) | ForEach-Object { $_.x }) -join "`n") }
    $migrations = Invoke-Query $cs 'SELECT count(*) AS n, max("MigrationId") AS latest FROM "__EFMigrationsHistory"'
    return [pscustomobject]@{ Counts = $counts; DumpSha256 = $hashes; Migrations = [int64]$migrations[0].n; LatestMigration = $migrations[0].latest }
}

function Get-ExpectedMigrations {
    $dir = Join-Path $Root 'src\AI.Investment.Infrastructure\Persistence\Migrations'
    return @(Get-ChildItem -LiteralPath $dir -Filter '*.cs' | Where-Object { $_.Name -notlike '*.Designer.cs' -and $_.Name -notlike '*ModelSnapshot.cs' } | ForEach-Object { $_.BaseName } | Sort-Object)
}

function Get-AppliedMigrations($Credentials, [string] $Name) {
    $cs = New-ConnectionString $Credentials $Name -ReadOnly
    $exists = Invoke-Query $cs "SELECT to_regclass('public.""__EFMigrationsHistory""') IS NOT NULL AS present"
    if (-not $exists[0].present) { return , @() }
    return , @((Invoke-Query $cs 'SELECT "MigrationId" AS id FROM "__EFMigrationsHistory" ORDER BY "MigrationId"') | ForEach-Object { [string]$_.id })
}

function Assert-DisposableDatabase($Credentials, [string] $Name, [string] $ChildConnection, [string] $Stage) {
    Assert-DisposableIdentity $ChildConnection $Name $Stage
    if (-not (Test-DatabaseExists $Credentials $Name)) { Stop-Run 4 ("$Name does not exist at $Stage") }
    $cs = New-ConnectionString $Credentials $Name -ReadOnly
    $identity = Invoke-Query $cs "SELECT current_database() AS db, host(inet_server_addr()) AS addr, inet_server_port() AS port, current_setting('transaction_read_only') AS ro"
    if ($identity[0].db -cne $Name -or $identity[0].addr -ne '127.0.0.1' -or [int]$identity[0].port -ne $AllowedPort -or $identity[0].ro -ne 'on') {
        Stop-Run 4 ("$Stage server identity mismatch: database=" + $identity[0].db + ' addr=' + $identity[0].addr + ' port=' + $identity[0].port)
    }
    $applied = Get-AppliedMigrations $Credentials $Name
    $expected = Get-ExpectedMigrations
    if ($applied.Count -eq 0 -or -not (Test-SameSet $applied $expected) -or (($applied -join "`n") -cne ($expected -join "`n"))) {
        Stop-Run 4 ("$Stage migration history differs from the repository: applied " + $applied.Count + ', expected ' + $expected.Count)
    }
    Write-Report ("  identity [$Stage] $Name : current_database=" + $identity[0].db + ' server=' + $identity[0].addr + ':' + $identity[0].port + ' migrations=' + $applied.Count + ' latest=' + $applied[-1])
    return $applied
}

function Get-DisposableCensus($Credentials, [string] $Name) {
    $cs = New-ConnectionString $Credentials $Name -ReadOnly
    $tables = @((Invoke-Query $cs "SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename") | ForEach-Object { $_.tablename })
    $census = [ordered]@{}
    foreach ($t in $tables) {
        if ($t -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { continue }
        $census[$t] = [int64](Invoke-Query $cs ('SELECT count(*) AS n FROM "public"."' + $t + '"'))[0].n
    }
    $stat = Invoke-Query (New-ConnectionString $Credentials $MaintenanceDatabase -ReadOnly) 'SELECT xact_commit, tup_inserted, tup_updated, tup_deleted FROM pg_stat_database WHERE datname = @name' @{ name = $Name }
    return [pscustomobject]@{ Tables = $census; Statistics = $stat[0] }
}

function Invoke-GuardedDrop($Credentials, [string] $Name, [string] $Stage) {
    $childShape = New-ConnectionString $Credentials $Name
    Assert-DisposableIdentity $childShape $Name ($Stage + ' pre-drop')
    if ($Name -cnotmatch $DisposablePattern) { Stop-Run 8 'drop refused: name outside the disposable pattern' }
    if (-not (Test-DatabaseExists $Credentials $Name)) { Stop-Run 8 ("drop refused: $Name does not exist") }
    $current = Invoke-Query (New-ConnectionString $Credentials $Name -ReadOnly) 'SELECT current_database() AS db'
    if ($current[0].db -cne $Name) { Stop-Run 8 'drop refused: G10 current_database mismatch' }

    $connection = [Npgsql.NpgsqlConnection]::new((New-ConnectionString $Credentials $MaintenanceDatabase))
    $connection.Open()
    try {
        $command = $connection.CreateCommand()
        # The identifier is embedded only after matching the disposable pattern, so it cannot carry a quote.
        $command.CommandText = 'DROP DATABASE "' + $Name + '" WITH (FORCE)'
        $null = $command.ExecuteNonQuery()
    }
    finally { $connection.Dispose() }

    if (Test-DatabaseExists $Credentials $Name) { Stop-Run 8 ("$Name still exists after DROP") }
    Write-Report ("  dropped $Name ; present in pg_database afterwards: no")
}

# ---------------------------------------------------------------------------------------------------------------
# Child test runs (Y2, Y7, Y8, Y9)
# ---------------------------------------------------------------------------------------------------------------

function Invoke-TestRun($State, [string] $Label, [string] $Project, [string] $DatabaseConnection, [string] $Filter) {
    $null = Assert-StoredEnvironment $Label
    $trxName = $Label + '.trx'
    $trxPath = Join-Path $State.Directory $trxName
    if (Test-Path -LiteralPath $trxPath) { Stop-Run 5 "Y1: $trxName already exists before its run" }

    $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    $psi.WorkingDirectory = $Root
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    foreach ($a in @('test', $Project, '-c', 'Release', '--no-build', '--nologo', '--logger', 'console;verbosity=normal',
            '--logger', ('trx;LogFileName=' + $trxName), '--results-directory', $State.Directory)) { $psi.ArgumentList.Add($a) }
    if ($Filter) { $psi.ArgumentList.Add('--filter'); $psi.ArgumentList.Add($Filter) }

    $map = New-VerifiedChildEnvironment { param($n) [Environment]::GetEnvironmentVariable($n) } $DatabaseConnection $Label
    $psi.Environment.Clear()
    foreach ($k in $map.Keys) { $psi.Environment[$k] = $map[$k] }
    Write-Report ("  child [$Label] environment: " + $psi.Environment.Count + ' variables (' + (($psi.Environment.Keys | Sort-Object) -join ',') + '); AIINV_* present: ' +
        ((@($psi.Environment.Keys | Where-Object { $_ -like 'AIINV_*' }) -join ',') -replace '^$', '(none)'))

    $childStart = [DateTime]::UtcNow
    if ($null -eq $State.FirstChildStartUtc) { $State.FirstChildStartUtc = $childStart }
    $process = [System.Diagnostics.Process]::Start($psi)
    $State.CurrentChild = $process
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $State.CurrentChild = $null
    $State.LastChildEndUtc = [DateTime]::UtcNow
    $log = Join-Path $State.Directory ($Label + '.log')
    Set-Content -LiteralPath $log -Value ($stdout.Result + $stderr.Result)

    $trxText = $null; $trxWrite = $null
    if (Test-Path -LiteralPath $trxPath) { $trxText = Get-Content -LiteralPath $trxPath -Raw; $trxWrite = (Get-Item -LiteralPath $trxPath).LastWriteTimeUtc }
    $evidence = Test-TestRunEvidence $process.ExitCode $trxText $childStart $trxWrite
    Write-Report ("  result [$Label] exit=" + $process.ExitCode + ' total=' + $evidence.Total + ' passed=' + $evidence.Passed + ' failed=' + $evidence.Failed.Count + ' skipped=' + $evidence.Skipped.Count + ' evidence=' + $(if ($evidence.Valid) { 'valid' } else { 'INVALID' }))
    $State.Report.Runs += [pscustomobject]@{ Label = $Label; Project = $Project; Filter = $Filter; ExitCode = $process.ExitCode; Total = $evidence.Total; Passed = $evidence.Passed; Failed = $evidence.Failed; Skipped = $evidence.Skipped; Problems = $evidence.Problems }
    foreach ($f in $evidence.Failed) { Write-Report ("    NOT PASSED  $f") }
    if (-not $evidence.Valid) { Stop-Run 5 ("Y2 test evidence invalid for ${Label}: " + ($evidence.Problems -join '; ')) }
    $skipProblems = Test-SkipReasons $evidence.Skipped
    if ($skipProblems.Count -gt 0) { Stop-Run 5 ("Y9 ${Label}: " + ($skipProblems -join '; ')) }
    return $evidence
}

# ---------------------------------------------------------------------------------------------------------------
# -DropOnly (Y4)
# ---------------------------------------------------------------------------------------------------------------

function Invoke-DropOnly {
    Set-RunnerHostTelemetry
    if ($DropOnly -cnotmatch $DisposablePattern) { Stop-Run 3 'DropOnly name outside the disposable pattern' }
    Import-Npgsql
    $credentials = Get-TemplateCredentials
    $record = Read-JsonFile $RunRecord
    $live = Get-LiveServerIdentity $credentials
    $exists = Test-DatabaseExists $credentials $DropOnly
    $current = ''
    $applied = @()
    if ($exists) {
        $current = [string](Invoke-Query (New-ConnectionString $credentials $DropOnly -ReadOnly) 'SELECT current_database() AS db')[0].db
        $applied = Get-AppliedMigrations $credentials $DropOnly
    }
    $problems = Test-DropOnlyProof $DropOnly $record $credentials $live $exists $current $applied (Get-ExpectedMigrations)
    if ($problems.Count -gt 0) { Stop-Run 8 ('Y4 drop refused: ' + ($problems -join '; ')) }
    Write-Report ("  drop-only proof for $DropOnly : run record " + $record.runId + ', server ' + $live.address + ':' + $live.port + ' system ' + $live.systemIdentifier + ', migrations ' + $applied.Count)
    Invoke-GuardedDrop $credentials $DropOnly 'drop-only'
}

# ---------------------------------------------------------------------------------------------------------------
# -Execute
# ---------------------------------------------------------------------------------------------------------------

function Invoke-ExecuteRun($State) {
    Set-RunnerHostTelemetry
    if (Get-Process -Name devenv -ErrorAction SilentlyContinue) { Stop-Run 2 'Visual Studio (devenv) is running' }

    $lock = New-RunLock $State.LockPath $State.RunId $DefaultIsProcessAlive
    if (-not $lock.Acquired) { Stop-Run 2 ("Y6 lock refused (" + $lock.State + "): " + $lock.Detail) }
    $State.LockAcquired = $true

    New-Item -ItemType Directory -Force -Path $State.Directory | Out-Null
    $script:ReportPath = Join-Path $State.Directory 'report.txt'
    Write-Report ('Disposable-database verification  run=' + $State.RunId + '  output=' + $State.Directory + '  lock=' + $State.LockPath)

    $State.Report.StoredEnvironment = (Assert-StoredEnvironment 'start').CredentialNames
    Import-Npgsql
    $credentials = Get-TemplateCredentials
    Write-Report ('  server template: host=' + $credentials.Host + ' port=' + $credentials.Port + ' user=' + $credentials.Username + ' (password not printed)')

    $names = [ordered]@{ int = "aiinv_f84d_$($State.RunId)_int_tests"; api = "aiinv_f84d_$($State.RunId)_api_tests" }
    $live = Get-LiveServerIdentity $credentials
    if ($live.address -ne '127.0.0.1' -or [int]$live.port -ne $AllowedPort -or [string]::IsNullOrEmpty($live.systemIdentifier)) { Stop-Run 3 'server identity is not 127.0.0.1:5432 with a system identifier' }
    $record = [ordered]@{ schema = $RunRecordSchema; runId = $State.RunId; databases = $names; host = [string]$credentials.Host; port = [string]$credentials.Port; username = [string]$credentials.Username
        serverAddress = $live.address; serverPort = $live.port; systemIdentifier = $live.systemIdentifier; runnerPid = $PID; startedUtc = $State.RunStartUtc.ToString('o')
        runnerSha256 = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant() }
    $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $State.Directory 'run.json')
    Write-Report ('  run record: run.json (server ' + $live.address + ':' + $live.port + ', system identifier ' + $live.systemIdentifier + ')')

    $expectedMigrations = Get-ExpectedMigrations
    Write-Report ('  repository migrations: ' + $expectedMigrations.Count + ' (latest ' + $expectedMigrations[-1] + ')')
    $databasesBefore = Get-DatabaseList $credentials
    Write-Report ('  pg_database before: ' + ($databasesBefore -join ', '))
    foreach ($n in $names.Values) {
        Assert-DisposableIdentity (New-ConnectionString $credentials $n) $n 'pre-create'
        if (Test-DatabaseExists $credentials $n) { Stop-Run 3 ("G7: $n already exists") }
    }
    $protectedBefore = Get-ProtectedStatistics $credentials
    $evidenceBefore = Get-EvidenceCensus $credentials
    $spool = Join-Path $env:USERPROFILE '.dotnet\TelemetryStorageService'
    $spoolBefore = @(if (Test-Path -LiteralPath $spool) { Get-ChildItem -LiteralPath $spool -Name | Sort-Object })
    foreach ($row in $protectedBefore) { Write-Report ("  protected before " + $row.datname + ": xact_commit=" + $row.xact_commit + ' tup_inserted=' + $row.tup_inserted + ' tup_updated=' + $row.tup_updated + ' tup_deleted=' + $row.tup_deleted + ' stats_reset=' + $row.stats_reset) }
    Write-Report ('  evidence before: ' + (($evidenceBefore.Counts.GetEnumerator() | ForEach-Object { $_.Key + '=' + $_.Value }) -join '; ') + '; migrations=' + $evidenceBefore.Migrations)

    $State.MonitorProcess = Start-MonitorProcess $State.Directory $State.RunId $State.RunStartUtc
    $monitorPid = $State.MonitorProcess.Id
    Write-Report ("  network monitor started: pid $monitorPid, processes watched: " + ($MonitorProcessNames -join ','))

    $plan = @(
        [pscustomobject]@{ Key = 'int'; Project = 'tests/AI.Investment.Integration.Tests/AI.Investment.Integration.Tests.csproj'
            Bootstrap = 'FullyQualifiedName=AI.Investment.Integration.Tests.Evidence.FilingEvidenceLandingTests.The_landing_tests_run_only_against_a_database_named_for_tests' },
        [pscustomobject]@{ Key = 'api'; Project = 'tests/AI.Investment.Api.Tests/AI.Investment.Api.Tests.csproj'
            Bootstrap = 'FullyQualifiedName=AI.Investment.Api.Tests.PortfolioReadModelTests.The_portfolio_endpoint_answers_with_a_snapshot' }
    )

    foreach ($step in $plan) {
        $name = $names[$step.Key]
        $childConnection = New-ConnectionString $credentials $name
        Write-Report ''
        Write-Report ("== disposable database " + $step.Key + ": " + $name + " (host=" + $credentials.Host + " port=" + $credentials.Port + ")")
        Assert-DisposableIdentity $childConnection $name 'pre-migration'
        if (Test-DatabaseExists $credentials $name) { Stop-Run 3 ("G7: $name exists before its bootstrap") }

        # The existing fixture creates the database and applies the migrations on first use.
        $bootstrap = Invoke-TestRun $State ($step.Key + '-bootstrap') $step.Project $childConnection $step.Bootstrap
        if ($bootstrap.Passed -lt 1) { Stop-Run 5 ("bootstrap for $name ran no passing test; database kept for diagnosis") }

        $applied = Assert-DisposableDatabase $credentials $name $childConnection 'post-migration'
        $null = Assert-DisposableDatabase $credentials $name $childConnection 'pre-test'
        $outcome = Invoke-TestRun $State ($step.Key + '-full') $step.Project $childConnection $null

        $census = Get-DisposableCensus $credentials $name
        $State.Report.Databases += [pscustomobject]@{ Key = $step.Key; Name = $name; Migrations = $applied.Count; LatestMigration = $applied[-1]; Tables = $census.Tables; Statistics = $census.Statistics }
        Write-Report ("  census $name : " + (($census.Tables.GetEnumerator() | Where-Object { $_.Value -gt 0 } | ForEach-Object { $_.Key + '=' + $_.Value }) -join '; ') +
            ' | pg_stat xact_commit=' + $census.Statistics.xact_commit + ' tup_inserted=' + $census.Statistics.tup_inserted + ' tup_deleted=' + $census.Statistics.tup_deleted)
        if ([int64]$census.Statistics.tup_inserted -le 0) { Stop-Run 6 ("$name recorded no inserted rows: the tests did not use it") }

        $null = Assert-DisposableDatabase $credentials $name $childConnection 'pre-drop'
        $liveNow = Get-LiveServerIdentity $credentials
        if ($liveNow.systemIdentifier -cne $live.systemIdentifier) { Stop-Run 8 'server system identifier changed since the run record' }
        Invoke-GuardedDrop $credentials $name $step.Key

        $evidenceNow = Get-EvidenceCensus $credentials
        if (($evidenceNow.DumpSha256 | ConvertTo-Json) -ne ($evidenceBefore.DumpSha256 | ConvertTo-Json) -or ($evidenceNow.Counts | ConvertTo-Json) -ne ($evidenceBefore.Counts | ConvertTo-Json)) {
            Stop-Run 6 "ai_investment_tests changed during the $($step.Key) run"
        }
        Write-Report "  ai_investment_tests unchanged after the $($step.Key) run (census and dump hashes)"
    }

    Write-Report ''
    Write-Report '== database-free assemblies'
    foreach ($p in @('Domain.UnitTests', 'Application.UnitTests', 'Dashboard.Tests', 'Architecture.Tests', 'Safety.Tests')) {
        $null = Invoke-TestRun $State ('nodb-' + $p) ("tests/AI.Investment.$p/AI.Investment.$p.csproj") $null $null
    }

    $stopped = Stop-MonitorProcess $State.MonitorProcess $State.Directory
    $State.MonitorProcess = $null
    $started = Read-JsonFile (Join-Path $State.Directory 'monitor.started')
    $summary = Read-JsonFile (Join-Path $State.Directory 'monitor.summary')
    $State.Report.Network = [pscustomobject]@{ Stop = $stopped; Started = $started; Summary = $summary }
    Write-Report ('  network monitor ' + $stopped + ': ' + $(if ($summary -and $summary -isnot [string]) { 'samples=' + $summary.samples + ' processes-seen=' + $summary.processesSeen + ' lines=' + $summary.lines + ' first=' + $summary.firstSampleUtc + ' last=' + $summary.lastSampleUtc } else { 'no summary' }))
    if ($stopped -ne 'stopped by flag') { Stop-Run 7 ('Y1 monitor did not stop cleanly: ' + $stopped) }
    $monitorProblems = Test-MonitorEvidence $started $summary $State.RunId $monitorPid $State.RunStartUtc $State.FirstChildStartUtc $State.LastChildEndUtc
    if ($monitorProblems.Count -gt 0) { Stop-Run 7 ('Y1 monitor evidence invalid: ' + ($monitorProblems -join '; ')) }
    if ([int]$summary.lines -gt 0) {
        foreach ($l in @(Get-Content -LiteralPath (Join-Path $State.Directory 'monitor.txt') | Where-Object { $_ -ne '' })) { Write-Report ('    ' + $l) }
        Stop-Run 7 'non-loopback connection observed from a monitored process'
    }

    Start-Sleep -Seconds 3
    $protectedAfter = Get-ProtectedStatistics $credentials
    $evidenceAfter = Get-EvidenceCensus $credentials
    $databasesAfter = Get-DatabaseList $credentials
    $spoolAfter = @(if (Test-Path -LiteralPath $spool) { Get-ChildItem -LiteralPath $spool -Name | Sort-Object })
    foreach ($row in $protectedAfter) { Write-Report ("  protected after " + $row.datname + ": xact_commit=" + $row.xact_commit + ' tup_inserted=' + $row.tup_inserted + ' tup_updated=' + $row.tup_updated + ' tup_deleted=' + $row.tup_deleted + ' stats_reset=' + $row.stats_reset) }
    Write-Report ('  pg_database after: ' + ($databasesAfter -join ', '))

    $before = @{}; foreach ($r in $protectedBefore) { $before[$r.datname] = $r }
    foreach ($r in $protectedAfter) {
        $b = $before[$r.datname]
        if ($r.tup_inserted -ne $b.tup_inserted -or $r.tup_updated -ne $b.tup_updated -or $r.tup_deleted -ne $b.tup_deleted -or $r.stats_reset -ne $b.stats_reset) { Stop-Run 6 ("write counters changed on " + $r.datname) }
        if ($r.datname -eq 'ai_investment' -and $r.xact_commit -ne $b.xact_commit) { Stop-Run 6 'ai_investment recorded a transaction during the run' }
    }
    if (-not (Test-SameSet $databasesBefore $databasesAfter)) { Stop-Run 8 'pg_database differs from before the run' }
    if (($evidenceAfter.DumpSha256 | ConvertTo-Json) -ne ($evidenceBefore.DumpSha256 | ConvertTo-Json) -or ($evidenceAfter.Counts | ConvertTo-Json) -ne ($evidenceBefore.Counts | ConvertTo-Json) -or $evidenceAfter.Migrations -ne $evidenceBefore.Migrations) {
        Stop-Run 6 'ai_investment_tests census or dumps changed'
    }
    if (-not (Test-SameSet $spoolBefore $spoolAfter)) { Stop-Run 7 'the .NET telemetry spool changed' }

    $totals = [ordered]@{ Passed = 0; Failed = 0; Skipped = 0; Total = 0 }
    foreach ($run in @($State.Report.Runs | Where-Object { $_.Label -notlike '*-bootstrap' })) { $totals.Passed += $run.Passed; $totals.Failed += $run.Failed.Count; $totals.Skipped += $run.Skipped.Count; $totals.Total += $run.Total }
    $State.Report.Totals = $totals
    Write-Report ('  evidence after: unchanged; telemetry spool unchanged: ' + $spoolAfter.Count + ' entries')
    Write-Report ('  totals (full runs, verified TRX): passed=' + $totals.Passed + ' failed=' + $totals.Failed + ' skipped=' + $totals.Skipped + ' total=' + $totals.Total)
    $State.Report.Outcome = 'VERIFIED'
    Write-Report 'VERIFIED'
}

# ---------------------------------------------------------------------------------------------------------------
# Entry
# ---------------------------------------------------------------------------------------------------------------

if ($PSCmdlet.ParameterSetName -eq 'DropOnly') {
    $code = 0
    try { Invoke-DropOnly }
    catch {
        $code = Resolve-ExitCode $_.Exception
        Write-Host ('STOP (exit ' + $code + '): ' + $_.Exception.Message)
    }
    exit $code
}

$runId = New-RunId
$runStart = [DateTime]::UtcNow
if ($OutputDirectory) {
    $freshness = Test-OutputDirectoryFresh $OutputDirectory
    if ($freshness) { Write-Host ('STOP (exit 2): Y1 ' + $freshness); exit 2 }
    $directory = $OutputDirectory
}
else {
    $directory = Join-Path ([IO.Path]::GetTempPath()) ('aiinv-f84d-' + $runId)
    if (Test-Path -LiteralPath $directory) { Write-Host ('STOP (exit 2): Y1 ' + $directory + ' already exists'); exit 2 }
}

$state = [pscustomobject]@{
    RunId = $runId; RunStartUtc = $runStart; Directory = $directory; LockPath = $DefaultLockPath; LockAcquired = $false
    MonitorProcess = $null; CurrentChild = $null; FirstChildStartUtc = $null; LastChildEndUtc = $null
    Report = [pscustomobject]@{ RunId = $runId; Guards = @(); Runs = @(); Databases = @(); StoredEnvironment = @(); Network = $null; Totals = $null; Outcome = 'INCOMPLETE'; Cleanup = @() }
}
$script:Report = $state.Report

$exitCode = 9
try {
    Invoke-ExecuteRun $state
    $exitCode = 0
}
catch {
    $exitCode = Resolve-ExitCode $_.Exception
    $state.Report.Outcome = "STOP $exitCode " + $_.Exception.Message
    Write-Report ('STOP (exit ' + $exitCode + '): ' + $_.Exception.Message + $(if ($exitCode -eq 9) { ' at ' + $_.InvocationInfo.PositionMessage } else { '' }))
}
finally {
    $state.Report.Cleanup = Complete-RunCleanup $state
    Write-Host ('  cleanup: ' + ($state.Report.Cleanup -join '; '))
}
exit $exitCode
