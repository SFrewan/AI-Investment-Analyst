using System.Text.RegularExpressions;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SECURITY-REMEDIATION-AND-ICF-VERIFICATION-CLOSE: regression guards for the two 2026-12-05 incidents.
/// (1) A secret reached a transcript through PowerShell's DbConnectionStringBuilder (treated as a dictionary, so the whole
///     connection string became one "key") and through a helper named after a built-in alias (H = Get-History) whose error
///     echoed its argument. (2) A re-run overwrote a historical evidence log.
/// </summary>
public sealed partial class SecretHandlingRuleTests
{
    // Built-in PowerShell aliases that a helper function must never shadow (a call would silently run the cmdlet).
    private static readonly HashSet<string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "h", "r", "gc", "sc", "rd", "rm", "ri", "del", "ni", "gi", "ii", "cp", "mv", "cd", "md", "ls", "ps", "gm", "gl", "cls", "cat", "kill", "sort",
        "tee", "where", "select", "foreach", "echo", "diff", "sleep", "write", "type", "dir", "man", "help", "history", "clear", "copy", "move", "ren", "set",
    };

    [GeneratedRegex(@"^\s*function\s+([\w-]+)", RegexOptions.Multiline)]
    private static partial Regex FunctionName();

    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AI-Investment-Analyst.sln"))) { d = d.Parent; }
        return d?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static IEnumerable<string> Scripts() =>
        Directory.EnumerateFiles(Path.Combine(Root(), "scripts"), "*.ps1", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith("verify.local.ps1", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"<#.*?#>", RegexOptions.Singleline)]
    private static partial Regex BlockComment();

    private static IEnumerable<string> CodeLines(string path) =>
        BlockComment().Replace(File.ReadAllText(path), string.Empty).Split('\n').Select(l => l.TrimStart()).Where(l => !l.StartsWith('#'));

    [Fact]
    public void No_script_parses_a_connection_string_with_DbConnectionStringBuilder()
    {
        var offenders = Scripts().Where(s => CodeLines(s).Any(l => l.Contains("DbConnectionStringBuilder", StringComparison.Ordinal))).ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void No_script_defines_a_function_named_after_a_builtin_alias()
    {
        var offenders = Scripts().SelectMany(s => FunctionName().Matches(File.ReadAllText(s)).Select(m => Path.GetFileName(s) + ":" + m.Groups[1].Value))
            .Where(x => Aliases.Contains(x[(x.IndexOf(':', StringComparison.Ordinal) + 1)..])).ToList();
        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("scripts/credential-remediation.ps1")]
    [InlineData("scripts/run-isolated-suite.ps1")]
    [InlineData("scripts/production-restore-verify.ps1")]
    public void Credential_scripts_never_print_a_secret_variable(string relative)
    {
        var printing = CodeLines(Path.Combine(Root(), relative))
            .Where(l => Regex.IsMatch(l, @"\b(Write-Host|Write-Output|Write-Verbose|Out-Host)\b", RegexOptions.IgnoreCase))
            .Where(l => Regex.IsMatch(l, @"\$(secret|new|old|pw|probeSecret|ro|te)\b(?!\.)|\.password\b|\$cs\b|PGPASSWORD", RegexOptions.IgnoreCase))
            .ToList();
        Assert.Empty(printing);
    }

    [Fact]
    public void Gated_test_evidence_logs_are_never_overwritten()
    {
        var script = File.ReadAllText(Path.Combine(Root(), "scripts/rollout-paper-environment.ps1"));
        Assert.Contains("function Write-EvidenceLog", script, StringComparison.Ordinal);
        Assert.Contains("[IO.FileMode]::CreateNew", script, StringComparison.Ordinal);
        Assert.Contains("Write-EvidenceLog $dir $Tag $out", script, StringComparison.Ordinal);
        Assert.DoesNotContain("[IO.File]::WriteAllText((Join-Path $dir \"$Tag.log\")", script, StringComparison.Ordinal);
    }
}
