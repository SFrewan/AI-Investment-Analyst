using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Securities;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;

namespace AI.Investment.Tests.Evidence;

/// <summary>One instrument the cumulative identity evidence supports, with all its issuer claims.</summary>
/// <param name="VendorSymbol">The EODHD symbol the split candidate is keyed by.</param>
/// <param name="Cik">The issuer's CIK. Identifies a Company, never a Security.</param>
/// <param name="IssuerName">The issuer name at the seal, for the Company.</param>
/// <param name="SeriesFirst">The vendor series' first bar date, when a series is held.</param>
/// <param name="SeriesLast">The vendor series' last bar date, when a series is held.</param>
/// <param name="Stage">Which stage's evidence this identity came from.</param>
/// <param name="IssuerClaims">The issuer-stated identifiers, with their filing-dated intervals.</param>
internal sealed record Dom4dIdentity(
    string VendorSymbol,
    string Cik,
    string IssuerName,
    DateOnly? SeriesFirst,
    DateOnly? SeriesLast,
    string Stage,
    IReadOnlyList<IssuerStatedIdentifier> IssuerClaims)
{
    internal bool HasVendorSeries => SeriesFirst is not null;

    /// <summary>The identifier the resolver is asked for, and the source it belongs to.</summary>
    /// <remarks>
    /// The vendor's claim and the issuer's claim are never merged: a symbol resolves through
    /// <c>eodhd-eod</c> over the series extent, and an issuer ticker through <c>sec-edgar</c> over the
    /// interval its two filings bound. SHPW.US is the case that needs the second route - it has no
    /// vendor series, and none was fabricated to give it one.
    /// </remarks>
    internal (SecurityIdentifierKind Kind, string Value, SourceId Source) ResolutionPath =>
        HasVendorSeries
            ? (SecurityIdentifierKind.VendorSymbol, VendorSymbol, Dom4dLandingSet.EodhdEod)
            : (SecurityIdentifierKind.Ticker, IssuerClaims[0].Value, Dom4dLandingSet.SecEdgar);
}

/// <summary>One landed split, exactly as the DOM-4D declaration records it.</summary>
internal sealed record Dom4dDeclaredLanding(
    string VendorSymbol,
    DateOnly Effective,
    SplitRatioHalves Ratio,
    string RawEvidenceSha256,
    string IdentityStage,
    string IdentityResolutionPath,
    string SourceRecordId,
    string ActionType);

/// <summary>
/// The DOM-4D landing, re-derived from the declarations rather than read from a report.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Re-derivation, not reuse.</strong> DOM-4D's own harness lives in the integration project
/// and is bound by an architecture rule to the exact text it was written with, so it is not shared
/// into this one. What binds the two instead is stronger than shared code: this type recomputes
/// DOM-4D's three digests from the declaration's own stated rules and refuses to hand out a landing
/// set that does not reproduce them. A divergence in either derivation shows up as a digest
/// mismatch, which sharing a helper would have hidden.
/// </para>
/// <para>
/// <strong>Files only.</strong> No store, no provider, no clock. The identity comes from the four
/// evidence declarations, the halves from the verified durable archive, and the scope from the
/// landing declaration.
/// </para>
/// </remarks>
internal static class Dom4dLandingSet
{
    internal const string LandingDeclaration = "declarations/corporate-action-landing-dom4d.json";

    private const string Dom4aEvidence = "declarations/security-identity-evidence-dom4a.json";
    private const string Dom4bEvidence = "declarations/security-identity-evidence-dom4b.json";
    private const string Dom4cEvidence = "declarations/security-identity-continuity-evidence-dom4c.json";
    private const string IdentityDeclaration = "declarations/security-identity-sample400-2021-2026-v2.json";
    private const string SplitCorpus = "declarations/split-candidate-corpus-2021-2026.json";

    /// <summary>DOM-4F's instrument evidence for the Gate 6-relevant gap.</summary>
    internal const string Dom4fEvidence = "declarations/security-identity-evidence-dom4f.json";

    /// <summary>The sealed 400-member universe's identity table.</summary>
    internal const string UniverseIdentity = "artifacts/universe/identity-sample400.json";

    /// <summary>The digest rule lines, exactly as the declaration and the DOM-4D report state them.</summary>
    private const string LandingDigestSchema = "corporate-action-landing-dom4d@1";

    private const string CandidateDigestSchema = "corporate-action-v2-candidates-dom4d@1";

    private const string ResolvedSetDigestSchema = "dom4d-resolved-candidate-set@1";

    internal static readonly SourceId EodhdEod = SourceId.Create("eodhd-eod");

    internal static readonly SourceId EodhdSplits = SourceId.Create("eodhd-splits");

    internal static readonly SourceId SecEdgar = SourceId.Create("sec-edgar");

    private static readonly string[] ProvenOutcomes = ["IdentityProven", "PartiallyProvenSomeEvents"];

    /// <summary>Reads a declaration from the repository, by its repository-relative path.</summary>
    internal static JsonElement Read(string relative)
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            relative.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"The declaration {relative} is missing.", path);
        }

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    /// <summary>Publication: the effective session close, as the splits normaliser stamps it.</summary>
    internal static DateTime PublishedAt(DateOnly effective) =>
        DateTime.SpecifyKind(effective.ToDateTime(new TimeOnly(20, 0)), DateTimeKind.Utc);

    /// <summary>Every split candidate of the 2021-2026 corpus, in declaration order.</summary>
    internal static List<(string Symbol, DateOnly EventDate)> Corpus() =>
        [.. Read(SplitCorpus).GetProperty("Candidates").EnumerateArray()
            .Select(entry => (
                entry.GetProperty("VendorSymbol").GetString()!,
                Date(entry.GetProperty("EventDate").GetString()!)))];

    /// <summary>
    /// The cumulative identity evidence of DOM-3A, DOM-4A, DOM-4B and DOM-4C.
    /// </summary>
    /// <remarks>
    /// Order matters and is deliberate: DOM-4C's continuity cases come first because they carry two
    /// issuer intervals for one Security and a later single-interval claim for the same symbol would
    /// state less. DOM-3A comes last and is restricted to corpus symbols, because it contributes a
    /// vendor series and no issuer claim at all.
    /// </remarks>
    internal static List<Dom4dIdentity> CumulativeIdentity() => CumulativeIdentity(includeDom4f: false);

    /// <summary>
    /// The cumulative identity, optionally including DOM-4F's newly proven instruments.
    /// </summary>
    /// <param name="includeDom4f">
    /// When true, adds the members DOM-4F proved. They resolve through the issuer's own ticker over the
    /// interval its two anchors bound and carry no vendor identifier, which is what keeps resolution
    /// event-specific: a member with three split events and two proven anchors resolves the two events
    /// the anchors bracket and refuses the third, instead of a series extent sweeping up all three.
    /// </param>
    internal static List<Dom4dIdentity> CumulativeIdentity(bool includeDom4f)
    {
        var identities = new List<Dom4dIdentity>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var corpus = Corpus().Select(entry => entry.Symbol).ToHashSet(StringComparer.Ordinal);

        if (includeDom4f)
        {
            foreach (var identity in Dom4fIdentities())
            {
                if (seen.Add(identity.VendorSymbol))
                {
                    identities.Add(identity);
                }
            }
        }

        foreach (var claim in Read(Dom4cEvidence).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("Outcome").GetString() == "ContinuityProven"))
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            if (!seen.Add(symbol))
            {
                continue;
            }

            var title = claim.GetProperty("Security12bTitleAtAnchors").GetString() ?? string.Empty;

            identities.Add(new Dom4dIdentity(
                symbol,
                claim.GetProperty("Cik").GetString()!,
                claim.GetProperty("IssuerNameAtSeal").GetString()!,
                Date(claim.GetProperty("VendorSeriesFirstBarDate").GetString()!),
                Date(claim.GetProperty("VendorSeriesLastBarDate").GetString()!),
                "DOM-4C",
                [
                    new IssuerStatedIdentifier(
                        SecurityIdentifierKind.Ticker,
                        claim.GetProperty("OldIdentifier").GetString()!,
                        Date(claim.GetProperty("OldIdentifierValidFrom").GetString()!),
                        Date(claim.GetProperty("OldIdentifierValidTo").GetString()!),
                        SecEdgar,
                        title,
                        string.Empty),
                    new IssuerStatedIdentifier(
                        SecurityIdentifierKind.Ticker,
                        claim.GetProperty("NewIdentifier").GetString()!,
                        Date(claim.GetProperty("NewIdentifierValidFrom").GetString()!),
                        Date(claim.GetProperty("NewIdentifierValidTo").GetString()!),
                        SecEdgar,
                        title,
                        string.Empty),
                ]));
        }

        foreach (var (relative, stage) in new[] { (Dom4aEvidence, "DOM-4A"), (Dom4bEvidence, "DOM-4B") })
        {
            foreach (var claim in Read(relative).GetProperty("Claims").EnumerateArray()
                .Where(claim => ProvenOutcomes.Contains(claim.GetProperty("Outcome").GetString())))
            {
                var symbol = claim.GetProperty("VendorSymbol").GetString()!;

                if (!seen.Add(symbol))
                {
                    continue;
                }

                var identity = claim.GetProperty("InstrumentIdentity");
                var first = claim.GetProperty("VendorSeriesFirstBarDate").GetString();
                var last = claim.GetProperty("VendorSeriesLastBarDate").GetString();

                identities.Add(new Dom4dIdentity(
                    symbol,
                    claim.GetProperty("Cik").GetString()!,
                    claim.GetProperty("IssuerNameAtSeal").GetString()!,
                    string.IsNullOrWhiteSpace(first) ? null : Date(first),
                    string.IsNullOrWhiteSpace(last) ? null : Date(last),
                    stage,
                    [
                        new IssuerStatedIdentifier(
                            SecurityIdentifierKind.Ticker,
                            identity.GetProperty("TradingSymbol").GetString()!,
                            Date(claim.GetProperty("IssuerStatedValidFrom").GetString()!),
                            Date(claim.GetProperty("IssuerStatedValidTo").GetString()!),
                            SecEdgar,
                            identity.GetProperty("Security12bTitle").GetString()!,
                            identity.GetProperty("XbrlClassMember").GetString()!),
                    ]));
            }
        }

        foreach (var member in Read(IdentityDeclaration).GetProperty("Members").EnumerateArray()
            .Where(member => member.GetProperty("IdentityClass").GetString() == "issuer-stated-security-identity"
                && member.TryGetProperty("VendorSeriesEvidence", out var series)
                && series.ValueKind == JsonValueKind.Object
                && series.TryGetProperty("Value", out var value)
                && value.ValueKind == JsonValueKind.String))
        {
            var series = member.GetProperty("VendorSeriesEvidence");
            var symbol = series.GetProperty("Value").GetString()!;

            if (!corpus.Contains(symbol) || !seen.Add(symbol))
            {
                continue;
            }

            identities.Add(new Dom4dIdentity(
                symbol,
                member.GetProperty("Cik").GetString()!,
                member.GetProperty("IssuerNameAtSeal").GetString()!,
                Date(series.GetProperty("SeriesFirstBarDate").GetString()!),
                Date(series.GetProperty("SeriesLastBarDate").GetString()!),
                "DOM-3A",
                []));
        }

        return identities;
    }

    /// <summary>
    /// The instruments DOM-4F proved, as identities the materialiser can take.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>The interval is the two anchors, and nothing wider.</strong> It runs from the earliest
    /// filing date among the proven anchors to the latest, because those are the dates on which the
    /// issuer actually said this. Extending it to the vendor series, or to "now", would assert
    /// something no filing states.
    /// </para>
    /// <para>
    /// <strong>No vendor identifier is asserted.</strong> DOM-4F's evidence is the issuer's own cover
    /// statement, not a vendor series, and the two are never merged. SHPW set this precedent in DOM-4D.
    /// </para>
    /// </remarks>
    internal static List<Dom4dIdentity> Dom4fIdentities()
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            Dom4fEvidence.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
        {
            return [];
        }

        var identities = new List<Dom4dIdentity>();

        foreach (var claim in Read(Dom4fEvidence).GetProperty("Claims").EnumerateArray())
        {
            if (claim.GetProperty("ResolvedEventCount").GetInt32() == 0)
            {
                continue;
            }

            var anchors = claim.GetProperty("EventVerdicts").EnumerateArray()
                .Where(verdict => verdict.GetProperty("Proven").GetBoolean())
                .SelectMany(verdict => new[] { verdict.GetProperty("EarlierAnchor"), verdict.GetProperty("LaterAnchor") })
                .Where(anchor => anchor.ValueKind == JsonValueKind.String)
                .Select(anchor => Date(anchor.GetString()!.Split('|')[0]))
                .ToList();

            if (anchors.Count == 0)
            {
                continue;
            }

            var proven = claim.GetProperty("InstrumentClaims").EnumerateArray()
                .FirstOrDefault(entry => entry.ValueKind == JsonValueKind.Object);

            if (proven.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            identities.Add(new Dom4dIdentity(
                claim.GetProperty("VendorSymbol").GetString()!,
                claim.GetProperty("Cik").GetString()!,
                claim.GetProperty("IssuerNameAtSeal").GetString()!,
                null,
                null,
                "DOM-4F",
                [
                    new IssuerStatedIdentifier(
                        SecurityIdentifierKind.Ticker,
                        claim.GetProperty("VendorTicker").GetString()!,
                        anchors.Min(),
                        anchors.Max(),
                        SecEdgar,
                        proven.GetProperty("SecurityTitle").GetString()!,
                        proven.TryGetProperty("ClassMember", out var member) && member.ValueKind == JsonValueKind.String
                            ? member.GetString()!
                            : string.Empty),
                ]));
        }

        return identities;
    }

    /// <summary>
    /// The candidates DOM-4F proved, as corpus keys, from its own evidence declaration.
    /// </summary>
    /// <remarks>
    /// The second of two independent derivations of DOM-4G's landing scope. The first is the set
    /// difference between what the production resolver resolves today and what DOM-4D landed; this one
    /// is what the evidence declaration says was proven. They have to agree before anything is landed,
    /// which is a stronger guarantee than either derivation alone.
    /// </remarks>
    internal static List<string> Dom4fProvenCandidates()
    {
        var path = Path.Combine(
            DurableSplitArchive.Anchor(),
            Dom4fEvidence.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
        {
            return [];
        }

        var proven = new List<string>();

        foreach (var claim in Read(Dom4fEvidence).GetProperty("Claims").EnumerateArray())
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            foreach (var date in claim.GetProperty("ResolvedEventDates").EnumerateArray())
            {
                proven.Add(string.Create(CultureInfo.InvariantCulture, $"{symbol}|{date.GetString()}"));
            }
        }

        return [.. proven.Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Every sealed-universe member's vendor symbol, by the universe's own symbol rule.
    /// </summary>
    /// <remarks>
    /// <c>AcquisitionPlanning.SymbolFor</c>: the ticker upper-cased, with <c>.US</c> appended unless it
    /// already carries a market suffix. Restated here because that helper lives in another test
    /// assembly; a test asserts the two agree member for member.
    /// </remarks>
    internal static Dictionary<string, string> SealedUniverse()
    {
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var member in Read(UniverseIdentity).GetProperty("Members").EnumerateArray())
        {
            if (!member.TryGetProperty("Ticker", out var ticker) || ticker.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var value = ticker.GetString();

            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var trimmed = value.Trim().ToUpperInvariant();

            symbols[trimmed.Contains('.', StringComparison.Ordinal) ? trimmed : trimmed + ".US"] =
                member.GetProperty("Cik").GetString() ?? string.Empty;
        }

        return symbols;
    }

    /// <summary>Every archived split entry, keyed by symbol and effective date, with its document hash.</summary>
    internal static Dictionary<string, (SplitRatioHalves Ratio, string Sha256)> ArchiveHalves()
    {
        var archive = DurableSplitArchive.Read();

        if (!string.Equals(archive.SourceArchiveManifestDigest, archive.RecomputedDigest, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The durable split archive does not reproduce its own manifest digest.");
        }

        return archive.Documents
            .Where(document => document.SubjectIdentifier is not null)
            .SelectMany(document => document.Entries.Select(entry => (
                Key: Key(document.SubjectIdentifier!, entry.Effective),
                entry.Ratio,
                document.Sha256)))
            .ToDictionary(row => row.Key, row => (row.Ratio, row.Sha256), StringComparer.Ordinal);
    }

    /// <summary>The canonical key of one candidate: symbol and effective date.</summary>
    internal static string Key(string symbol, DateOnly effective) =>
        string.Create(CultureInfo.InvariantCulture, $"{symbol}|{effective:yyyy-MM-dd}");

    /// <summary>
    /// The 65 landed events, after the declaration has reproduced all three of its own digests.
    /// </summary>
    /// <remarks>
    /// Nothing is returned unless the declaration recomputes. §5 requires the shadow evaluator's scope
    /// to be bound to <c>DOM4DLandingDeclarationDigest</c>, <c>DOM4DResolvedCandidateSetDigest</c> and
    /// <c>CorporateActionV2CandidateDigest</c>, and binding means refusing rather than reporting.
    /// </remarks>
    internal static List<Dom4dDeclaredLanding> DeclaredLandings()
    {
        var declaration = Read(LandingDeclaration);

        VerifyDigests(declaration);

        return
        [
            .. declaration.GetProperty("Entries").EnumerateArray()
                .Select(entry => new Dom4dDeclaredLanding(
                    entry.GetProperty("VendorSymbol").GetString()!,
                    Date(entry.GetProperty("EffectiveDate").GetString()!),
                    new SplitRatioHalves(
                        decimal.Parse(entry.GetProperty("RatioNumerator").GetString()!, CultureInfo.InvariantCulture),
                        decimal.Parse(entry.GetProperty("RatioDenominator").GetString()!, CultureInfo.InvariantCulture)),
                    entry.GetProperty("RawEvidenceSha256").GetString()!,
                    entry.GetProperty("IdentityStage").GetString()!,
                    entry.GetProperty("IdentityResolutionPath").GetString()!,
                    entry.GetProperty("SourceRecordId").GetString()!,
                    entry.GetProperty("ActionType").GetString()!))
                .OrderBy(entry => entry.VendorSymbol, StringComparer.Ordinal)
                .ThenBy(entry => entry.Effective)
        ];
    }

    /// <summary>The 30 candidates the identity gate refused, by symbol and date.</summary>
    internal static List<(string Symbol, DateOnly EventDate)> DeclaredExclusions() =>
        [.. Read(LandingDeclaration).GetProperty("ExcludedUnresolvedCandidates").EnumerateArray()
            .Select(entry => (
                entry.GetProperty("VendorSymbol").GetString()!,
                Date(entry.GetProperty("EffectiveDate").GetString()!)))
            .OrderBy(entry => entry.Item1, StringComparer.Ordinal)
            .ThenBy(entry => entry.Item2)];

    /// <summary>
    /// Recomputes DOM-4D's three digests from the declaration's own stated rules.
    /// </summary>
    /// <remarks>
    /// The landing digest's rule is stated in the declaration's <c>DigestRule</c>. The other two are
    /// stated in the DOM-4D report - the @2 candidate digest "binds each candidate's two halves to the
    /// SHA-256 of the raw document they came from", and the resolved-set digest binds each candidate
    /// "to the identity stage and the exact resolution path used". All three are recomputed here and
    /// all three must agree.
    /// </remarks>
    internal static void VerifyDigests(JsonElement declaration)
    {
        var ordered = declaration.GetProperty("Entries").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ThenBy(entry => entry.GetProperty("EffectiveDate").GetString(), StringComparer.Ordinal)
            .ToList();

        Require(
            declaration.GetProperty("DOM4DLandingDeclarationDigest").GetString()!,
            Digest(LandingDigestSchema, ordered,
                ["VendorSymbol", "EffectiveDate", "RatioNumerator", "RatioDenominator", "RawEvidenceSha256", "LandingOutcome"]),
            "DOM4DLandingDeclarationDigest");

        Require(
            declaration.GetProperty("CorporateActionV2CandidateDigest").GetString()!,
            Digest(CandidateDigestSchema, ordered,
                ["VendorSymbol", "EffectiveDate", "RatioNumerator", "RatioDenominator", "RawEvidenceSha256"]),
            "CorporateActionV2CandidateDigest");

        Require(
            declaration.GetProperty("DOM4DResolvedCandidateSetDigest").GetString()!,
            Digest(ResolvedSetDigestSchema, ordered,
                ["VendorSymbol", "EffectiveDate", "IdentityStage", "IdentityResolutionPath"]),
            "DOM4DResolvedCandidateSetDigest");
    }

    private static void Require(string declared, string recomputed, string name)
    {
        if (!string.Equals(declared, recomputed, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{name} does not recompute from the declaration's own rule. Declared {declared}, recomputed "
                + $"{recomputed}. The landing scope cannot be bound, so no comparison is reported.");
        }
    }

    private static string Digest(string schema, List<JsonElement> ordered, string[] fields)
    {
        var text = new StringBuilder();

        text.Append(schema).Append('\n');
        text.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            for (var field = 0; field < fields.Length; field++)
            {
                if (field > 0)
                {
                    text.Append('\t');
                }

                text.Append(ordered[index].GetProperty(fields[field]).GetString());
            }

            if (index < ordered.Count - 1)
            {
                text.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }
}
