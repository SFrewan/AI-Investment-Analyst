#requires -Version 7.0
<#
    Self-test for scripts\secret-scan.ps1's structural classifier. Proves the precision rules did not open a hole:
    realistic secrets, a default-password word, an out-of-scope placeholder and an uppercase variant all stay FINDINGs.
    Exit 0 = all cases pass. Reads no file other than the scanner; prints no secret (all inputs are fabricated).
#>
$ErrorActionPreference = 'Stop'
$scanner = Join-Path $PSScriptRoot 'secret-scan.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($scanner, [ref]$null, [ref]$null)
foreach ($name in 'placeholderTokens', 'placeholderScopes') {
    $assign = $ast.Find({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq "`$$name" }, $true)
    Invoke-Expression $assign.Extent.Text
}
Invoke-Expression $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Get-MatchClass' }, $true).Extent.Text
$cases = @(
    @('tests/A.cs', 'var c = "Host=a;Password=Xk29fjs82kdQ;";', 'FINDING'),
    @('tests/A.cs', 'var c = "Host=a;Password=password;";', 'FINDING'),
    @('tests/A.cs', 'var c = "Host=a;Password=postgres;";', 'FINDING'),
    @('tests/A.cs', 'var c = "Host=a;Password=Key;";', 'FINDING'),
    @('scripts/a.ps1', '$cs = "Host=a;Password=none"', 'FINDING'),
    @('src/A.cs', 'var c = "Password=p";', 'FINDING'),
    @('tests/A.cs', 'new() { ApiKey = "abcdef123" }', 'FINDING'),
    @('tests/A.cs', 'var c = "Password=P";', 'FINDING'),
    @('tests/A.cs', 'var c = "Password=fabricated-test-onlyX";', 'FINDING'),
    @('tests/A.cs', 'var c = "Password=fabricated-test-only-x";', 'FABRICATED'),
    @('tests/A.cs', 'new() { ApiKey = Key, }', 'CODE_IDENTIFIER'),
    @('scripts/a.ps1', '$cs = "Password=$pw"', 'EXPRESSION'),
    @('tests/A.cs', 'var c = "Password=p";', 'PLACEHOLDER'),
    @('tests/A.cs', '[GeneratedRegex(@"(?i)password=[^;]+")]', 'REGEX_SOURCE')
)
$fail = 0
foreach ($c in $cases) {
    $m = [regex]::Match($c[1], '(?i)(Password\s*=\s*[^;"''\s]|ApiKey\s*[:=]\s*["'']?[A-Za-z0-9])')
    $got = Get-MatchClass $c[0] $c[1] $m
    if ($got -ne $c[2]) { $fail++ }
    Write-Host ('{0}  {1,-15} {2}' -f $(if ($got -eq $c[2]) { 'PASS' } else { "FAIL(got $got)" }), $c[2], $c[0])
}
Write-Host "cases=$($cases.Count) failures=$fail"
exit $fail
