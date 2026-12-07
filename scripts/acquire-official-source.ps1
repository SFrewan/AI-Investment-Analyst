#requires -Version 7
<#
    OFFICIAL-EVIDENCE-AND-IDENTITY-REFRESH-1. Fetches public official listing-source documents, one at a time.

    - HTTPS GET only, and only under a verified permitted-use record for the source (source-approval.ps1), checked before
      every request and every redirect. An unapproved source sends nothing; the script then exits 3.
    - Generic User-Agent. No cookies, credentials, referrer or body. A URL with an address or user information is refused.
    - A redirect is never followed blindly: each hop is checked against the same rules and counted as a request.
    - The ledger (append-only JSON lines) counts every dispatch, including failures. 250 requests / 256 MiB per ledger.
    - A URL already fetched is answered from the held object, re-hashed, without a dispatch (-Refetch overrides).
    - Two 403s, or one 401/407/429/451, close the host: later calls refuse it. The User-Agent is never changed to get around one.
    - Bytes go to <EvidenceRoot>\sha256\aa\bb\<sha>.raw with the archive's receipt beside them. Nothing is overwritten.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string[]] $Url,
    [Parameter(Mandatory)] [string] $SourceId,
    [Parameter(Mandatory)] [string] $Ledger,
    [string] $EvidenceRoot = 'C:\AIInvestmentEvidence',
    [int] $DelaySeconds = 3,
    [switch] $Refetch
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$UserAgent = 'AI-Investment-Analyst-Research/1.0'
. (Join-Path $PSScriptRoot 'source-approval.ps1')
$refused = 0
$MaxRequests = 250
$MaxBytes = 256MB
$MaxResponse = 32MB
$MinFreeDisk = 5GB
$MaxHops = 5

if ($SourceId -notmatch '^[a-z0-9][a-z0-9-]{1,63}$') { throw 'SourceId must be a registry slug.' }

function Test-Target([uri] $u) {
    $u.IsAbsoluteUri -and $u.Scheme -eq 'https' -and $u.IsDefaultPort -and $u.UserInfo -eq '' -and
        [uri]::UnescapeDataString($u.OriginalString) -notmatch '@'
}

function Read-Ledger { if (Test-Path -LiteralPath $Ledger) { @(Get-Content -LiteralPath $Ledger | ForEach-Object { $_ | ConvertFrom-Json -DateKind String }) } else { @() } }

function Add-Ledger($entry) { Add-Content -LiteralPath $Ledger -Value ($entry | ConvertTo-Json -Compress) -Encoding utf8NoBOM }

function Get-Sha([byte[]] $b) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($b)).ToLowerInvariant() }

function Get-ObjectPath([string] $sha) { Join-Path $EvidenceRoot "sha256\$($sha.Substring(0, 2))\$($sha.Substring(2, 2))\$sha.raw" }

function Write-New([string] $path, [byte[]] $bytes) {
    if (Test-Path -LiteralPath $path) { return $false }
    $tmp = "$path.tmp-$([guid]::NewGuid().ToString('n'))"
    try {
        $s = [IO.FileStream]::new($tmp, 'CreateNew', 'Write', 'None')
        try { $s.Write($bytes, 0, $bytes.Length); $s.Flush($true) } finally { $s.Dispose() }
        [IO.File]::Move($tmp, $path, $false)
    } finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp } }
    $true
}

$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false; $handler.UseCookies = $false; $handler.UseDefaultCredentials = $false
$handler.AutomaticDecompression = [Net.DecompressionMethods]::All
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(120)
$client.MaxResponseContentBufferSize = $MaxResponse

try {
    foreach ($requested in $Url) {
        $target = [uri]$requested
        for ($hop = 0; $hop -le $MaxHops; $hop++) {
            if (-not (Test-Target $target)) { "REFUSED  not an allowed target: $target"; $refused++; break }
            $refusal = Get-SourceRefusal $SourceId $target $EvidenceRoot
            if ($refusal) { "REFUSED  $refusal (no request sent): $target"; $refused++; break }
            $log = @(Read-Ledger)

            $held = $log | Where-Object { $_.Url -eq $target.AbsoluteUri -and $_.Outcome -eq 'Stored' } | Select-Object -Last 1
            if ($held -and -not $Refetch) {
                $path = Get-ObjectPath $held.Sha256
                if ((Test-Path -LiteralPath $path) -and (Get-Sha ([IO.File]::ReadAllBytes($path))) -eq $held.Sha256) { "HELD     $($held.Sha256) $target (no dispatch)"; break }
                throw "The ledger names $($held.Sha256) for $target but the held object is missing or altered."
            }

            $spent = ($log | Measure-Object -Property Bytes -Sum)
            if ($log.Count -ge $MaxRequests) { throw "Request budget reached ($MaxRequests)." }
            $remaining = $MaxBytes - [long]($spent ? $spent.Sum : 0)
            if ($remaining -lt $MaxResponse) { throw 'Byte budget reached.' }
            $refusals = @($log | Where-Object { $_.Host -eq $target.Host -and $_.Status -in 401, 403, 407, 429, 451 })
            if ($refusals.Count -ge 2 -or ($refusals | Where-Object { $_.Status -ne 403 })) { "STOPPED  $($target.Host) refused an earlier request; lane closed"; break }
            if ((Get-PSDrive ([IO.Path]::GetPathRoot($EvidenceRoot).Substring(0, 1))).Free -lt $MinFreeDisk) { throw 'Disk reserve reached.' }

            if ($log.Count -gt 0) { Start-Sleep -Seconds $DelaySeconds }
            $entry = [ordered]@{ N = $log.Count + 1; SourceId = $SourceId; Url = $target.AbsoluteUri; Host = $target.Host; RetrievedAtUtc = $null; Status = 0; Bytes = 0; Outcome = 'Failed'; Sha256 = $null; MediaType = $null; LastModified = $null; Detail = $null }
            $next = $null
            try {
                $m = [Net.Http.HttpRequestMessage]::new('GET', $target)
                [void]$m.Headers.TryAddWithoutValidation('User-Agent', $UserAgent)
                $r = $client.SendAsync($m).GetAwaiter().GetResult()
                $bytes = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                $at = [DateTime]::UtcNow
                $entry.RetrievedAtUtc = $at.ToString('O'); $entry.Status = [int]$r.StatusCode; $entry.Bytes = $bytes.Length
                $entry.MediaType = $r.Content.Headers.ContentType ? $r.Content.Headers.ContentType.MediaType : $null
                $entry.LastModified = $r.Content.Headers.LastModified ? $r.Content.Headers.LastModified.UtcDateTime.ToString('O') : $null
                if ($entry.Status -in 301, 302, 303, 307, 308 -and $r.Headers.Location) {
                    $next = [uri]::new($target, $r.Headers.Location); $entry.Outcome = 'Redirect'; $entry.Detail = $next.AbsoluteUri
                } elseif ($entry.Status -eq 200 -and $bytes.Length -gt 0) {
                    $sha = Get-Sha $bytes; $path = Get-ObjectPath $sha
                    [void][IO.Directory]::CreateDirectory((Split-Path $path))
                    $new = Write-New $path $bytes
                    if ((Get-Sha ([IO.File]::ReadAllBytes($path))) -ne $sha) { throw "Stored object $sha does not match its digest." }
                    $media = $entry.MediaType ? $entry.MediaType : 'application/octet-stream'
                    $receipt = [ordered]@{ SourceId = $SourceId; MediaType = $media; RetrievedAtUtc = $entry.RetrievedAtUtc; ByteLength = $bytes.Length } | ConvertTo-Json -Compress
                    [void](Write-New ([IO.Path]::ChangeExtension($path, '.json')) ([Text.Encoding]::UTF8.GetBytes($receipt)))
                    $entry.Sha256 = $sha; $entry.Outcome = 'Stored'; $entry.Detail = $new ? 'new object' : 'bytes already held'
                }
            } catch { $entry.Detail = $_.Exception.GetBaseException().GetType().Name } finally { Add-Ledger $entry }
            "{0,-8} {1} {2,9} {3} {4}" -f $entry.Outcome, $entry.Status, $entry.Bytes, ($entry.Sha256 ? $entry.Sha256 : '-'), $target
            if (-not $next) { break }
            $target = $next
        }
    }
} finally { $client.Dispose() }
if ($refused) { exit 3 }
