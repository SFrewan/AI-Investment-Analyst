using System.Text;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure.Ingestion;

namespace AI.Investment.Tools.Int1cAcquisition;

/// <summary>
/// Serves SEC CompanyFacts documents the platform already holds, instead of fetching them.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is not a second SEC client.</strong> It constructs no URL, opens no socket and
/// knows nothing about EDGAR. It answers one question - "which held object is this CIK's
/// CompanyFacts document" - by reading the durable store and matching the CIK each document
/// declares in its own first field. Everything downstream of it is the shipped pipeline.
/// </para>
/// <para>
/// <strong>Why it exists.</strong> INT-1C′ spent 48 provider requests and the 24 distinct
/// documents it obtained are durably held and hash-verified. Re-fetching them to prove a repaired
/// pipeline would spend 24 more requests on a public service to obtain bytes the platform already
/// owns, and would prove less: a replay is the stronger test, because it is the case where the
/// archive must be able to produce what it claims to hold.
/// </para>
/// <para>
/// It registers as an ordinary <see cref="IDataProvider"/> under the <c>sec-edgar</c> source id,
/// so the gateway's four admission gates, the rate limiter, the action and policy seam, the
/// archive's read-back receipt and the normalisation pipeline all apply exactly as they would to a
/// network fetch. The only difference is where the bytes come from.
/// </para>
/// </remarks>
internal sealed class DurableReplayProvider : IDataProvider
{
    private readonly ExternalRawEvidenceStore _store;
    private readonly IClock _clock;
    private readonly Lazy<IReadOnlyDictionary<string, string>> _index;

    public DurableReplayProvider(ExternalRawEvidenceStore store, IClock clock)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        _index = new Lazy<IReadOnlyDictionary<string, string>>(BuildIndex);
    }

    public SourceId SourceId { get; } = SourceId.Create("sec-edgar");

    /// <summary>
    /// Exactly what the SEC connector declares for this category, and nothing more.
    /// </summary>
    /// <remarks>
    /// Narrowed to <see cref="DataCategory.FinancialStatements"/> deliberately. A replay provider
    /// that claimed the connector's whole surface could silently answer a filings or profile
    /// request with nothing, and the run would record an empty success.
    /// </remarks>
    public ProviderCapabilities Capabilities { get; } = ProviderCapabilities.Create(
        [DataCategory.FinancialStatements],
        [Region.UnitedStates],
        ["Company"],
        supportsWindow: false,
        maxWindowDuration: null,
        quota: null);

    public Task<ProviderResponse> FetchAsync(
        IngestionRequest request,
        string? continuationToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cik = NormaliseCik(request.Subject.Identifier)
            ?? throw new InvalidOperationException(
                $"'{request.Subject}' does not contain a CIK. Replay addresses held documents by "
                + "the subject they declare, so an unresolvable subject has nothing to match.");

        if (!_index.Value.TryGetValue(cik, out var path))
        {
            throw new InvalidOperationException(
                $"No held CompanyFacts document declares CIK {cik}. Replay never falls back to the "
                + "network: a target whose bytes are not held is a target this mode cannot serve, "
                + "and pretending otherwise would turn an offline proof into a silent acquisition.");
        }

        var payload = File.ReadAllBytes(path);

        return Task.FromResult(ProviderResponse.Create(
            payload,
            "application/json",

            // The retrieval instant is now, because this is when the platform read the bytes. The
            // publication instants that matter for point-in-time selection come from the document's
            // own `filed` fields during normalisation, and nothing here invents or overrides them.
            _clock.UtcNow));
    }

    /// <summary>
    /// Every held CompanyFacts document, indexed by the CIK it declares.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The subject is read from the content, never from a filename or a manifest entry. A
    /// content-addressed object's name is its hash, which says nothing about whose accounts it
    /// holds, and a manifest is a claim about an object rather than the object.
    /// </para>
    /// <para>
    /// Built once and lazily, because the store holds several hundred objects and most of them are
    /// market-price series that are not candidates.
    /// </para>
    /// </remarks>
    private IReadOnlyDictionary<string, string> BuildIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        var root = Path.Combine(_store.Root(), "sha256");

        if (!Directory.Exists(root))
        {
            return index;
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.raw", SearchOption.AllDirectories))
        {
            if (DeclaredCik(file) is { } cik)
            {
                index[cik] = file;
            }
        }

        return index;
    }

    /// <summary>A ten-digit CIK, or null when the identifier does not contain one.</summary>
    /// <remarks>
    /// The connector's own rule, restated rather than reached for: SecEdgarEndpoints is internal
    /// to Infrastructure. Replay matches a subject to a held document and never builds a URL, so it
    /// needs the identity rule and none of the endpoint construction that type exists for.
    /// </remarks>
    private static string? NormaliseCik(string? identifier)
    {
        var digits = new string((identifier ?? string.Empty).Where(char.IsAsciiDigit).ToArray());

        return digits.Length is 0 or > 10 ? null : digits.PadLeft(10, '0');
    }

    private static string? DeclaredCik(string file)
    {
        Span<byte> head = stackalloc byte[256];

        using var stream = File.OpenRead(file);

        var read = stream.Read(head);

        if (read <= 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(head[..read]);

        const string Marker = "\"cik\":";

        var start = text.IndexOf(Marker, StringComparison.Ordinal);

        if (start < 0)
        {
            return null;
        }

        var digits = text[(start + Marker.Length)..].TrimStart();
        var end = 0;

        while (end < digits.Length && char.IsAsciiDigit(digits[end]))
        {
            end++;
        }

        return end == 0 ? null : digits[..end].PadLeft(10, '0');
    }
}
