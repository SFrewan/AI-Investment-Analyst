using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.DependencyInjection;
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
    [InlineData("eodhd", "https://eodhd.com/api/eod/X.US", "source-approval.not-permitted")]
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
        var unapproved = await RunAsync(script, Approval("sec-edgar", "data.sec.gov", status: "BLOCKED"));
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

    private sealed class Counting : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    /// <summary>SEC-TARGETED-ACQUISITION-1 §4: the .NET guard, refusing for the same reasons as the script.</summary>
    [Fact]
    public async Task The_dotnet_guard_sends_only_what_a_permitted_record_covers()
    {
        var file = Path.Combine(_dir, "approvals.json");
        async Task<(string? Reason, int Sent)> Send(string approvals, string url)
        {
            await File.WriteAllTextAsync(file, approvals);
            using var counting = new Counting();
            using var client = new HttpClient(AcquisitionSourceGuard.Guarded(counting, file, _dir));
            try { using var r = await client.GetAsync(new Uri(url)); return (null, counting.Sent); }
            catch (AcquisitionRefusedException e) { Assert.DoesNotContain("secret", e.Message, StringComparison.Ordinal); return (e.Reason, counting.Sent); }
        }

        Assert.Equal((null, 1), await Send(Approval("control", Control), $"https://{Control}/ok/x"));
        Assert.Equal(("source-approval.not-permitted", 0), await Send(Approval("control", Control, status: "BLOCKED"), $"https://{Control}/ok/x?token=secret"));
        Assert.Equal(("source-approval.not-permitted", 0), await Send(Approval("control", Control), "https://other.invalid/ok/x"));
        Assert.Equal(("source-approval.path-not-covered", 0), await Send(Approval("control", Control), $"https://{Control}/other/x"));
        Assert.Equal(("source-approval.host-not-covered", 0), await Send(Approval("control", Control), $"http://{Control}/ok/x"));
        Assert.Equal(("source-approval.no-permitted-use-basis", 0), await Send(Approval("control", Control, use: " "), $"https://{Control}/ok/x"));
        Assert.Equal(("source-approval.terms-not-held", 0), await Send(Approval("control", Control, termsHeld: false), $"https://{Control}/ok/x"));
        Assert.Equal(("source-approval.unreadable", 0), await Send("{ not json", $"https://{Control}/ok/x"));

        // Terms under review open their exact URLs and nothing else.
        const string Review = """{"Sources":[{"SourceId":"control","Status":"TERMS_REVIEW","TermsUrls":["https://approval-control.invalid/terms"]}]}""";
        Assert.Equal((null, 1), await Send(Review, $"https://{Control}/terms"));
        Assert.Equal(("source-approval.not-permitted", 0), await Send(Review, $"https://{Control}/terms/x"));

        // The real records.
        foreach (var url in new[] { "https://eodhd.com/api/eod/X.US?api_token=secret", "https://www.nasdaqtrader.com/Trader.aspx", "https://www.nyse.com/regulation/delistings" })
        {
            Assert.Equal(("source-approval.not-permitted", 0), await Send(Declaration("acquisition-source-approvals-1.json"), url));
        }
    }

    [Fact]
    public async Task The_guard_fronts_every_client_of_a_composition_whatever_the_registration_order()
    {
        using var counting = new Counting();
        var services = new ServiceCollection();
        services.AddAcquisitionSourceGuard();
        services.AddHttpClient("vendor").ConfigurePrimaryHttpMessageHandler(() => counting);
        await using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("vendor");
        await Assert.ThrowsAsync<AcquisitionRefusedException>(() => client.GetAsync(new Uri("https://eodhd.com/api/eod/X.US")));
        Assert.Equal(0, counting.Sent);
    }

    /// <summary>The bypass inventory, kept closed: a tool that can enable a provider, a live host or a probe's own client has the guard.</summary>
    [Fact]
    public void No_tool_probe_or_script_reaches_a_provider_around_the_guard()
    {
        var root = Root();
        static bool Source(string f) => !f.Contains(@"\obj\", StringComparison.Ordinal) && !f.Contains(@"\bin\", StringComparison.Ordinal);

        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "tools"), "*.cs", SearchOption.AllDirectories).Where(Source))
        {
            var text = File.ReadAllText(f);
            if (!text.Contains("services.AddInfrastructure(", StringComparison.Ordinal)) { continue; }
            var bothOff = text.Contains("[\"Providers:Eodhd:Enabled\"] = \"false\"", StringComparison.Ordinal) && text.Contains("[\"Providers:SecEdgar:Enabled\"] = \"false\"", StringComparison.Ordinal);
            Assert.True(bothOff || text.Contains("AddAcquisitionSourceGuard(", StringComparison.Ordinal), f);
        }

        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "tests", "AI.Investment.Api.Tests"), "*.cs", SearchOption.AllDirectories).Where(Source))
        {
            var text = File.ReadAllText(f);
            Assert.False(text.Contains("InnerHandler = new HttpClientHandler", StringComparison.Ordinal) || text.Contains("InnerHandler = new SocketsHttpHandler", StringComparison.Ordinal), f);
            Assert.True(!text.Contains("builder.UseEnvironment(\"Development\")", StringComparison.Ordinal) || text.Contains("AddAcquisitionSourceGuard(", StringComparison.Ordinal), f);
        }

        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "scripts"), "*.ps1").Where(f => !f.EndsWith("verify.local.ps1", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(f);
            var request = text.IndexOf("-Uri 'https://", StringComparison.Ordinal);
            var check = text.IndexOf("Get-SourceRefusal '", StringComparison.Ordinal);
            Assert.True(request < 0 || (check >= 0 && check < request), f);
        }
    }

    [Fact]
    public void The_records_permit_only_iso_and_the_sec_and_the_quarantine_is_the_nine_documents()
    {
        using var approvals = JsonDocument.Parse(Declaration("acquisition-source-approvals-1.json"));
        var permitted = approvals.RootElement.GetProperty("Sources").EnumerateArray().Where(s => s.GetProperty("Status").GetString() == "PERMITTED").ToList();
        Assert.Equal(["iso-10383", "sec-edgar"], permitted.Select(s => s.GetProperty("SourceId").GetString()));
        Assert.All(permitted, s => Assert.False(EvidenceQuarantine.Contains(s.GetProperty("TermsSha256").GetString())));

        using var held = JsonDocument.Parse(Declaration("official-evidence-1.json"));
        var exchange = held.RootElement.GetProperty("Documents").EnumerateArray().Select(d => d.GetString()!.Split('|')).Where(f => f[3] is "nyse-group" or "nasdaq-trader").Select(f => f[0]);
        Assert.Equal(9, EvidenceQuarantine.Digests.Count);
        Assert.Equal(exchange.Order(StringComparer.Ordinal), EvidenceQuarantine.Digests.Order(StringComparer.Ordinal));
    }
}