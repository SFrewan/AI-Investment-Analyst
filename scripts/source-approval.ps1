<#
    SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §3. Dot-source, then call Get-SourceRefusal BEFORE any request.

    Returns $null when the request may be sent, otherwise the reason it may not. A host name is never enough: the source needs
    one PERMITTED record in declarations\reference\acquisition-source-approvals-1.json that states the permitted use and names
    the terms that were read, those terms must be held and re-hash to their digest, and the URL must fall under that record.
    Anything missing, unreadable or duplicated refuses. The record file is fixed: no parameter can point elsewhere.
#>
$SourceApprovals = Join-Path (Split-Path -Parent $PSScriptRoot) 'declarations\reference\acquisition-source-approvals-1.json'

function Get-SourceRefusal([string] $SourceId, [uri] $Url, [string] $EvidenceRoot = 'C:\AIInvestmentEvidence') {
    try {
        $records = @((Get-Content -LiteralPath $SourceApprovals -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json).Sources | Where-Object { $_.SourceId -ceq $SourceId })
        if ($records.Count -ne 1) { return 'source-approval.no-record' }
        $a = $records[0]
        if ($a.Status -cne 'PERMITTED') { return 'source-approval.not-permitted' }
        if ([string]::IsNullOrWhiteSpace($a.PermittedUse) -or [string]::IsNullOrWhiteSpace($a.TermsReviewedOn) -or $a.TermsSha256 -cnotmatch '^[0-9a-f]{64}$') { return 'source-approval.no-permitted-use-basis' }
        $terms = Join-Path $EvidenceRoot ('sha256\' + $a.TermsSha256.Substring(0, 2) + '\' + $a.TermsSha256.Substring(2, 2) + '\' + $a.TermsSha256 + '.raw')
        if (-not (Test-Path -LiteralPath $terms) -or (Get-FileHash -LiteralPath $terms -Algorithm SHA256 -ErrorAction Stop).Hash -ne $a.TermsSha256) { return 'source-approval.terms-not-held' }
        if ($Url.Scheme -ne 'https' -or @($a.Hosts) -cnotcontains $Url.Host) { return 'source-approval.host-not-covered' }
        if (@($a.PathPrefixes | Where-Object { $_ -and $Url.AbsolutePath.StartsWith($_, [StringComparison]::Ordinal) }).Count -eq 0) { return 'source-approval.path-not-covered' }
        return $null
    } catch { return 'source-approval.unreadable' }
}