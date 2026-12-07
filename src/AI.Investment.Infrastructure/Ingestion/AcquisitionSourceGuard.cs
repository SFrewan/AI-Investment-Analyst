using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>A request the acquisition records do not permit. Thrown before anything is sent; carries no query string.</summary>
public sealed class AcquisitionRefusedException(string reason, Uri? target)
    : InvalidOperationException($"{reason} (no request sent): {target?.Host}{target?.AbsolutePath}")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// SEC-TARGETED-ACQUISITION-1 §4: scripts/source-approval.ps1 for .NET clients. The one-off tools and gated probes compose
/// HTTP clients outside the ingestion gateway, so its source-licence check never sees them; this does. A request leaves only
/// if exactly one PERMITTED record covers its host and path and that record's terms are held and re-hash. The deployed
/// application does not use it: there the gateway's own licence check applies, unchanged.
/// </summary>
public static class AcquisitionSourceGuard
{
    public const string DefaultEvidenceRoot = @"C:\AIInvestmentEvidence";

    /// <summary>Null when the request may be sent, otherwise why not. Anything missing, unreadable or duplicated refuses.</summary>
    public static string? Refusal(Uri? target, string approvalsPath, string evidenceRoot)
    {
        try
        {
            if (target is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "" })
            {
                return "source-approval.host-not-covered";
            }

            using var document = JsonDocument.Parse(File.ReadAllText(approvalsPath));
            var records = document.RootElement.GetProperty("Sources").EnumerateArray().ToList();

            // Reading a source's terms comes before permission. Exact published URLs only, and only while under review.
            if (records.Any(r => Text(r, "Status") == "TERMS_REVIEW" && Items(r, "TermsUrls").Contains(target.AbsoluteUri, StringComparer.Ordinal)))
            {
                return null;
            }

            var covering = records.Where(r => Text(r, "Status") == "PERMITTED" && Items(r, "Hosts").Contains(target.Host, StringComparer.Ordinal)).ToList();

            if (covering.Count != 1)
            {
                return "source-approval.not-permitted";
            }

            var record = covering[0];

            if (records.Count(r => Text(r, "SourceId") == Text(record, "SourceId")) != 1)
            {
                return "source-approval.no-record";
            }

            var sha = Text(record, "TermsSha256");

            if (string.IsNullOrWhiteSpace(Text(record, "PermittedUse")) || string.IsNullOrWhiteSpace(Text(record, "TermsReviewedOn")) || sha is not { Length: 64 } || !sha.All(char.IsAsciiHexDigitLower))
            {
                return "source-approval.no-permitted-use-basis";
            }

            var terms = Path.Combine(evidenceRoot, "sha256", sha[..2], sha[2..4], sha + ".raw");

            if (!File.Exists(terms) || !string.Equals(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(terms))), sha, StringComparison.OrdinalIgnoreCase))
            {
                return "source-approval.terms-not-held";
            }

            return Items(record, "PathPrefixes").Any(p => p.Length > 0 && target.AbsolutePath.StartsWith(p, StringComparison.Ordinal)) ? null : "source-approval.path-not-covered";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return "source-approval.unreadable";
        }
    }

    /// <summary>Puts the guard in front of every HTTP client of a composition, and stops redirects being followed unseen.</summary>
    public static IServiceCollection AddAcquisitionSourceGuard(this IServiceCollection services) =>
        services.PostConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(builder =>
        {
            StopRedirects(builder.PrimaryHandler);
            builder.AdditionalHandlers.Insert(0, new GuardHandler(ApprovalsPath(), DefaultEvidenceRoot));
        }));

    /// <summary>The guard around a directly constructed handler.</summary>
    public static DelegatingHandler Guarded(HttpMessageHandler inner) => Guarded(inner, ApprovalsPath(), DefaultEvidenceRoot);

    public static DelegatingHandler Guarded(HttpMessageHandler inner, string approvalsPath, string evidenceRoot)
    {
        ArgumentNullException.ThrowIfNull(inner);
        StopRedirects(inner);
        return new GuardHandler(approvalsPath, evidenceRoot) { InnerHandler = inner };
    }

    private static void StopRedirects(HttpMessageHandler handler)
    {
        if (handler is HttpClientHandler client) { client.AllowAutoRedirect = false; }
        if (handler is SocketsHttpHandler sockets) { sockets.AllowAutoRedirect = false; }
    }

    /// <summary>The tracked record file above the running binary. Outside a checkout there is none, and everything refuses.</summary>
    private static string ApprovalsPath()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "AI-Investment-Analyst.sln"))) { d = d.Parent; }
        return Path.Combine(d?.FullName ?? AppContext.BaseDirectory, "declarations", "reference", "acquisition-source-approvals-1.json");
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;

    private static List<string> Items(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];

    private sealed class GuardHandler(string approvalsPath, string evidenceRoot) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Refusal(request.RequestUri, approvalsPath, evidenceRoot) is { } reason
                ? throw new AcquisitionRefusedException(reason, request.RequestUri)
                : base.SendAsync(request, cancellationToken);
    }
}
