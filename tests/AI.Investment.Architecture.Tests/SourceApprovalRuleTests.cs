using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Securities;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §3: a source without a verified permitted-use record sends nothing. The real
/// scripts run from a temporary copy with every proxy variable pointing at a local listener, so a request would be counted
/// there and could not leave the machine. The positive control uses a reserved .invalid host and proves the listener counts.
/// </summary>
public sealed class SourceApprovalRuleTests : IDisposable
{
    private const string Control = "approval-control.invalid";
    private readonly string _dir = Directory.CreateTempSubdirectory("aiinv-approval-").FullName;

    private static readonly string[] Paths = ["/ok/"];
    private bool _stubApproval;

    public void Dispose() => Directory.Delete(_dir, true);

    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AI-Investment-Analyst.sln"))) { d = d.Parent; }
        return d?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Declaration(string name) => File.ReadAllText(Path.Combine(Root(), "declarations", "reference", name));

    private async Task<(int Exit, string Output, int Connections, bool Ledger)> RunAsync(string script, string approvals, params string[] arguments)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "scripts"));
        Directory.CreateDirectory(Path.Combine(_dir, "declarations", "reference"));
        foreach (var s in new[] { script, "source-approval.ps1" }) { File.Copy(Path.Combine(Root(), "scripts", s), Path.Combine(_dir, "scripts", s), true); }
        await File.WriteAllTextAsync(Path.Combine(_dir, "declarations", "reference", "acquisition-source-approvals-1.json"), approvals);

        if (_stubApproval) { await File.WriteAllTextAsync(Path.Combine(_dir, "scripts", "source-approval.ps1"), "function Get-SourceRefusal { }"); }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connections = 0;
        var accepting = Task.Run(async () =>
        {
            try { while (true) { using var c = await listener.AcceptTcpClientAsync(); Interlocked.Increment(ref connections); } }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        });

        var start = new ProcessStartInfo(File.Exists(@"C:\Program Files\PowerShell\7\pwsh.exe") ? @"C:\Program Files\PowerShell\7\pwsh.exe" : "pwsh")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _dir };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(_dir, "scripts", script) }.Concat(arguments)) { start.ArgumentList.Add(a); }
        foreach (var k in new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY" }) { start.Environment[k] = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"; }
        foreach (var k in new[] { "NO_PROXY", "AIINV_SEC_CONTACT" }) { start.Environment.Remove(k); }

        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync() + await stderr;
        await process.WaitForExitAsync();
        listener.Stop();
        await accepting;
        return (process.ExitCode, output, connections, File.Exists(Path.Combine(_dir, "ledger.jsonl")));
    }

    private Task<(int Exit, string Output, int Connections, bool Ledger)> AcquireAsync(string approvals, string sourceId, string url) =>
        RunAsync("acquire-official-source.ps1", approvals, "-Url", url, "-SourceId", sourceId, "-Ledger", Path.Combine(_dir, "ledger.jsonl"), "-EvidenceRoot", _dir, "-DelaySeconds", "0");

    /// <summary>One record for a source, with its terms held unless told otherwise.</summary>
    private string Approval(string sourceId, string host, string status = "PERMITTED", string use = "Test use", bool termsHeld = true)
    {
        var bytes = "terms"u8.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var path = Path.Combine(_dir, "sha256", sha[..2], sha[2..4], sha + ".raw");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, termsHeld ? bytes : "altered"u8.ToArray());
        return JsonSerializer.Serialize(new { Sources = new[] { new { SourceId = sourceId, Status = status, PermittedUse = use, TermsSha256 = sha, TermsReviewedOn = "2026-12-07", Hosts = new[] { host }, PathPrefixes = Paths } } });
    }

    [Theory]
    [InlineData("nasdaq-trader", "https://www.nasdaqtrader.com/Trader.aspx", "source-approval.not-permitted")]
    [InlineData("nyse-group", "https://www.nyse.com/regulation/delistings", "source-approval.not-permitted")]
    [InlineData("sec-edgar", "https://data.sec.gov/submissions/CIK0000320193.json", "source-approval.not-permitted")]
    [InlineData("never-assessed", "https://www.iso20022.org/market-identifier-codes", "source-approval.no-record")]
    public async Task An_unapproved_source_sends_no_request_under_the_real_records(string sourceId, string url, string reason)
    {
        var r = await AcquireAsync(Declaration("acquisition-source-approvals-1.json"), sourceId, url);
        Assert.Contains(reason, r.Output, StringComparison.Ordinal);
        Assert.Equal((3, 0, false), (r.Exit, r.Connections, r.Ledger));
    }

    [Fact]
    public async Task An_allowed_host_name_alone_sends_no_request()
    {
        foreach (var (approval, url, reason) in new (Func<string>, string, string)[]
        {
            (() => Approval("control", Control, status: "BLOCKED"), $"https://{Control}/ok/x", "not-permitted"),
            (() => Approval("control", Control, use: " "), $"https://{Control}/ok/x", "no-permitted-use-basis"),
            (() => Approval("control", Control), $"https://{Control}/other/x", "path-not-covered"),
            (() => Approval("control", Control), "https://other.invalid/ok/x", "host-not-covered"),
            (() => "{ not json", $"https://{Control}/ok/x", "unreadable"),
            (() => Approval("control", Control, termsHeld: false), $"https://{Control}/ok/x", "terms-not-held"),
        })
        {
            var r = await AcquireAsync(approval(), "control", url);
            Assert.Contains("source-approval." + reason, r.Output, StringComparison.Ordinal);
            Assert.Equal((3, 0, false), (r.Exit, r.Connections, r.Ledger));
        }
    }

    [Fact]
    public async Task The_listener_does_see_a_request_from_an_approved_source()
    {
        var r = await AcquireAsync(Approval("control", Control), "control", $"https://{Control}/ok/x");
        Assert.True(r.Connections > 0, r.Output);
        Assert.True(r.Ledger);
    }

    [Theory]
    [InlineData("run-sec-backfill.ps1")]
    [InlineData("probe-sec-companyfacts.ps1")]
    public async Task The_sec_scripts_send_nothing_without_an_approved_source_and_a_project_contact(string script)
    {
        var unapproved = await RunAsync(script, Declaration("acquisition-source-approvals-1.json"));
        Assert.Contains("source-approval.not-permitted", unapproved.Output, StringComparison.Ordinal);
        Assert.Equal((3, 0), (unapproved.Exit, unapproved.Connections));

        // With the source check stubbed out, a missing contact and a personal mailbox each still stop the script.
        _stubApproval = true;
        var missing = await RunAsync(script, "{}");
        Assert.Contains("AIINV_SEC_CONTACT is not set", missing.Output, StringComparison.Ordinal);
        Assert.Equal((2, 0), (missing.Exit, missing.Connections));

        await File.WriteAllTextAsync(Path.Combine(_dir, "scripts", "verify.local.ps1"), "$env:AIINV_SEC_CONTACT = 'nobody' + '@' + 'gmail.com'");
        var personal = await RunAsync(script, "{}");
        Assert.Contains("AIINV_SEC_CONTACT is a personal mailbox", personal.Output, StringComparison.Ordinal);
        Assert.Equal((2, 0), (personal.Exit, personal.Connections));
    }

    [Fact]
    public void The_records_keep_the_exchanges_and_the_sec_closed_and_the_quarantine_is_the_nine_documents()
    {
        using var approvals = JsonDocument.Parse(Declaration("acquisition-source-approvals-1.json"));
        var permitted = approvals.RootElement.GetProperty("Sources").EnumerateArray().Where(s => s.GetProperty("Status").GetString() == "PERMITTED").ToList();
        Assert.Equal("iso-10383", Assert.Single(permitted).GetProperty("SourceId").GetString());
        Assert.False(EvidenceQuarantine.Contains(permitted[0].GetProperty("TermsSha256").GetString()));

        using var held = JsonDocument.Parse(Declaration("official-evidence-1.json"));
        var exchange = held.RootElement.GetProperty("Documents").EnumerateArray().Select(d => d.GetString()!.Split('|')).Where(f => f[3] is "nyse-group" or "nasdaq-trader").Select(f => f[0]);
        Assert.Equal(9, EvidenceQuarantine.Digests.Count);
        Assert.Equal(exchange.Order(StringComparer.Ordinal), EvidenceQuarantine.Digests.Order(StringComparer.Ordinal));
    }
}