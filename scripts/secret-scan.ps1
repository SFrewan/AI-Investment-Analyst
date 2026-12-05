<#
    Checks that no credential remains in tracked files, and reports what is still in git history.

    Written as a script rather than done by eye because "I looked and there was nothing" is not a
    verification result. It writes artifacts\verify\secret-scan.log, which .gitignore excludes.

    IT NEVER PRINTS A SECRET. Every finding is reported as a file path and a line number; the
    matched text is not written to the log, because a log that quotes the credential is a second
    copy of the problem.

        powershell -ExecutionPolicy Bypass -File scripts\secret-scan.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Continue'

$repo = Split-Path -Parent $PSScriptRoot
Set-Location -Path $repo

$outDir = Join-Path $repo 'artifacts\verify'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$log = Join-Path $outDir 'secret-scan.log'
$marker = Join-Path $outDir 'SECRET-SCAN-DONE.txt'

Remove-Item -Path $marker -ErrorAction SilentlyContinue

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("[secret-scan] started $(Get-Date -Format o)")

# Patterns that indicate a credential embedded in configuration or a script. Deliberately broad:
# a false positive costs one line of reading, and a false negative is the whole point of the scan.
$patterns = @(
    'Password\s*=\s*[^;"''\s]',
    'Pwd\s*=\s*[^;"''\s]',
    'ApiKey\s*[:=]\s*["'']?[A-Za-z0-9]',
    'client_secret',
    'BEGIN [A-Z ]*PRIVATE KEY'
)

# Only tracked files are scanned: an ignored file is not what reaches the remote, and bin/obj are
# build output rather than source.
# The known-safe files, each allowed by exact path rather than by pattern, and each carrying the
# reason it is allowed. Allowing by name means adding one is a deliberate act that shows up in a
# diff and is read with its justification; allowing by pattern would let a future file become exempt
# by accident. The reason is printed with every allowance, so the log states why rather than merely
# that. NOTHING HERE IS A CREDENTIAL: each entry was opened and checked before it was added.
$allowed = [ordered]@{
    'scripts/verify.local.example.ps1' =
        'the tracked example, whose purpose is the shape, not a value'
    'docs/SECURITY.md' =
        'the document quotes the shapes it is telling you to avoid'
    'tests/AI.Investment.Application.UnitTests/Ingestion/IngestionGatewayTests.cs' =
        'a fabricated provider credential inside the test proving a provider exception message is never copied into the ingestion ledger; the literal is the thing under test'
    'tests/AI.Investment.Safety.Tests/KillSwitchTests.cs' =
        'a deliberately unreachable connection string (loopback, port 1, user "nobody") whose whole purpose is that nothing can connect with it'
    'scripts/secret-scan.ps1' =
        'this scanner; its pattern list is by definition a list of the shapes it searches for, and its comments name the placeholders it allows'
    'docs/Phases/VERIFICATION-LOG.md' =
        'the append-only verification record narrates what past scans found and therefore quotes those shapes; it is a record rather than configuration, and it is never edited'
}

# STRUCTURAL CLASSIFICATION (SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION, work package B).
# A match is NOT a finding only when the matched right-hand side is provably not a stored value:
#   EXPRESSION        the value is computed at run time: it starts with $ { ( @ [, or is a call, or a code keyword
#   REGEX_SOURCE      the line declares a regular expression (the scanner shapes themselves, in tests that enforce them)
#   CODE_IDENTIFIER   an unquoted C# identifier on the right-hand side (ApiKey = Key,) - a reference, not a literal
#   FABRICATED        the value starts with the sentinel 'fabricated-test-only-' (see docs/SECURITY.md)
#   PLACEHOLDER       the value is EXACTLY one of the fixed tokens below, in a test or a refusal-case script
# Everything else stays a FINDING. There is no class allowance by file type or length: a real credential would
# have to be literally 'p', 'x', 'none' (etc.) or start with the sentinel to escape, and each such use is visible here.
$placeholderTokens = @('p', 'u', 'x', 'y', 'z', 'none', 'secret', 'SECRET')
$placeholderScopes = '^(tests/|tools/|scripts/run-disposable-db-verification\.ps1$)'
function Get-MatchClass([string] $File, [string] $Line, [System.Text.RegularExpressions.Match] $Match) {
    if ($Line -match 'GeneratedRegex\(|new Regex\(|\[regex\]') { return 'REGEX_SOURCE' }
    $rest = $Line.Substring($Match.Index)
    if ($rest -notmatch '^(?i)(?:\w*Password|Pwd|ApiKey)\s*[:=]\s*(\\?["'']?)([^;"''\s,)\\]*)') { return 'FINDING' }
    $quoted = $matches[1] -ne ''; $value = $matches[2]
    if (-not $quoted -and ($value -match '^[\$\{\(@\[]' -or $value -match '^\w+\(' -or $value -cin @('if', 'switch', 'null', '$null'))) { return 'EXPRESSION' }
    if (-not $quoted -and $File -like '*.cs' -and $value -match '^[A-Za-z_]\w*$' -and $Line -notmatch '"[^"]*' + [regex]::Escape($Match.Value)) { return 'CODE_IDENTIFIER' }
    if ($value.StartsWith('fabricated-test-only-', [StringComparison]::Ordinal)) { return 'FABRICATED' }
    if ($File -match $placeholderScopes -and $placeholderTokens -ccontains $value) { return 'PLACEHOLDER' }
    'FINDING'
}

$tracked = & git ls-files
$lines.Add("[secret-scan] tracked files: $($tracked.Count)")

$findings = 0
$classified = [ordered]@{ EXPRESSION = 0; REGEX_SOURCE = 0; CODE_IDENTIFIER = 0; FABRICATED = 0; PLACEHOLDER = 0 }

foreach ($file in $tracked) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
    if ($file -match '^(artifacts/|.*\.zip$)') { continue }

    foreach ($pattern in $patterns) {
        $hits = Select-String -LiteralPath $file -Pattern $pattern -AllMatches -ErrorAction SilentlyContinue

        foreach ($hit in $hits) {
            if ($allowed.Contains($file)) {
                $lines.Add("[secret-scan] ALLOWED  $file`:$($hit.LineNumber) ($($allowed[$file]))")
                continue
            }
            foreach ($m in $hit.Matches) {
                $class = Get-MatchClass $file $hit.Line $m
                if ($class -eq 'FINDING') {
                    $findings++
                    $lines.Add("[secret-scan] FINDING  $file`:$($hit.LineNumber) matched /$pattern/")
                }
                else {
                    $classified[$class]++
                    $lines.Add("[secret-scan] $class  $file`:$($hit.LineNumber) matched /$pattern/")
                }
            }
        }
    }
}

$lines.Add("[secret-scan] findings in the working tree: $findings")
foreach ($k in $classified.Keys) { $lines.Add("[secret-scan] classified $k`: $($classified[$k])") }

# History. Removing a value from the working tree does not un-disclose it, so the scan reports what
# is still reachable from the current branch rather than implying it is gone.
$lines.Add('[secret-scan] --- history ---')

$historyHits = & git log --all --oneline -S 'Password=' -- 'src/AI.Investment.Api/appsettings.json' 'src/AI.Investment.Api/appsettings.Development.json' 'scripts/verify.ps1' 2>&1

if ($LASTEXITCODE -eq 0 -and $historyHits) {
    foreach ($line in $historyHits) {
        $lines.Add("[secret-scan] history commit touching a credential line: $line")
    }
}
else {
    $lines.Add('[secret-scan] no history search result (git unavailable, or no such commits)')
}

$rotation = Join-Path $repo 'artifacts\verify\security-remediation-and-icf-implementation\credential\rotate-main-superuser.json'
if (Test-Path $rotation) {
    $r = Get-Content -Raw $rotation | ConvertFrom-Json
    $lines.Add("[secret-scan] history exposure status: postgres rotated $($r.recordedAtUtc); old secret refused=$($r.oldSecretRefused). The value remains readable in history.")
}
else {
    $lines.Add('[secret-scan] history exposure status: NO rotation record; treat the historical credential as live.')
}

$lines.Add("[secret-scan] finished $(Get-Date -Format o)")

$lines | Set-Content -Path $log -Encoding utf8
"findings=$findings" | Set-Content -Path $marker -Encoding utf8

Write-Host "[secret-scan] done. findings=$findings"
