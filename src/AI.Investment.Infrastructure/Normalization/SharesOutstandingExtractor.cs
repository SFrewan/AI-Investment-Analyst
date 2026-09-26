using System.Globalization;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>What scope an inline-XBRL shares fact was reported at.</summary>
/// <remarks>
/// The distinction is the whole reason this type exists. A cover page commonly carries several
/// <c>EntityCommonStockSharesOutstanding</c> facts, and only some of them are the issuer's own
/// common shares.
/// </remarks>
public enum SharesFactScope
{
    /// <summary>Not classified. The zero value, and unusable.</summary>
    Unclassified = 0,

    /// <summary>No dimensions: the issuer's total common shares outstanding.</summary>
    EntityTotal = 1,

    /// <summary>Dimensioned on the class-of-stock axis: one share class.</summary>
    ShareClass = 2,

    /// <summary>Dimensioned on some other axis - a subsidiary, a segment. Never the issuer total.</summary>
    OtherDimension = 3,
}

/// <summary>Why a document did or did not yield a usable issuer share count.</summary>
public enum SharesOutstandingOutcome
{
    /// <summary>Nothing usable was found. The zero value.</summary>
    NoFact = 0,

    /// <summary>Exactly one undimensioned entity-total fact.</summary>
    EntityTotalPresent = 1,

    /// <summary>No entity total, but one or more class-dimensioned facts.</summary>
    ClassFactsOnly = 2,

    /// <summary>More than one entity-total fact, disagreeing. Refused.</summary>
    ConflictingEntityTotals = 3,

    /// <summary>A fact was found and its value is not a usable number. Refused.</summary>
    InvalidValue = 4,

    /// <summary>A fact was found and its context carries no resolvable instant. Refused.</summary>
    ContextUnresolved = 5,
}

/// <summary>One shares fact, with the scope and instant that decide whether it may be used.</summary>
/// <param name="Shares">The value with any reporting scale already applied.</param>
/// <param name="AsOfDate">The context instant: the date the count speaks about.</param>
/// <param name="Scope">Whether this is the issuer total, one class, or something else.</param>
/// <param name="Dimension">The axis it was dimensioned on, when it was.</param>
/// <param name="Member">The member on that axis.</param>
/// <param name="RawValue">The value exactly as written, before scale.</param>
public sealed record SharesFact(
    decimal Shares,
    DateOnly AsOfDate,
    SharesFactScope Scope,
    string? Dimension,
    string? Member,
    string RawValue);

/// <summary>What one filing yielded.</summary>
public sealed record SharesOutstandingReading(
    SharesOutstandingOutcome Outcome,
    SharesFact? EntityTotal,
    IReadOnlyList<SharesFact> ClassFacts,
    IReadOnlyList<SharesFact> AllFacts,
    string? Reason);

/// <summary>
/// Reads <c>dei:EntityCommonStockSharesOutstanding</c> out of an inline-XBRL filing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The dimensional context is the load-bearing part, not the number.</strong> A real filing
/// in this corpus carries two facts on the same instant: <c>64,770,730</c> in an undimensioned
/// context, and <c>689,437</c> in one dimensioned
/// <c>srt:ConsolidatedEntitiesAxis → srt:SubsidiariesMember</c>. The second is a subsidiary's
/// shares. Taking the first match, the largest, or the sum would each be wrong, and each would be
/// wrong silently.
/// </para>
/// <para>
/// <strong>Only an undimensioned context is the issuer total.</strong> Facts on the class-of-stock
/// axis are individual classes and are returned separately, because a company market capitalisation
/// needs every material class priced and that is the caller's decision to make or refuse. Facts on
/// any other axis are returned classified and are never usable as an issuer total.
/// </para>
/// <para>
/// <strong>This is not an EPS share count.</strong> The weighted-average concepts are period
/// averages and are a different fact entirely; this extractor reads only the cover-page instant
/// concept, and nothing here can fall back to one.
/// </para>
/// </remarks>
public static class SharesOutstandingExtractor
{
    /// <summary>The extractor identity, changed when the reading rules change meaning.</summary>
    public const string ExtractorId = "SharesOutstandingExtractor@1";

    /// <summary>The only concept this reads. Named once so it cannot drift.</summary>
    public const string Concept = "EntityCommonStockSharesOutstanding";

    /// <summary>The axis that means "this fact is one share class".</summary>
    private const string ClassAxis = "StatementClassOfStockAxis";

    private static readonly Regex Fact = new(
        """<ix:nonFraction\b(?<attrs>[^>]*?)>(?<value>[^<]*)</ix:nonFraction>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Context = new(
        """<(?:\w+:)?context\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?context>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Instant = new(
        """<(?:\w+:)?instant>\s*(?<d>\d{4}-\d{2}-\d{2})\s*</(?:\w+:)?instant>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Member = new(
        """<(?:\w+:)?explicitMember\b[^>]*\bdimension="(?<dim>[^"]+)"[^>]*>(?<mem>[^<]*)<""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Attribute = new(
        @"(?<name>[\w:-]+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.Compiled);

    /// <summary>Reads one filing document.</summary>
    public static SharesOutstandingReading Read(string? document)
    {
        if (string.IsNullOrWhiteSpace(document) || !document.Contains(Concept, StringComparison.Ordinal))
        {
            return new SharesOutstandingReading(
                SharesOutstandingOutcome.NoFact, null, Array.Empty<SharesFact>(),
                Array.Empty<SharesFact>(), "the concept does not appear in this document");
        }

        var contexts = ReadContexts(document);
        var facts = new List<SharesFact>();
        var invalid = false;
        var unresolved = false;

        foreach (Match match in Fact.Matches(document))
        {
            var attrs = ReadAttributes(match.Groups["attrs"].Value);

            if (!attrs.TryGetValue("name", out var name)
                || !name.EndsWith(Concept, StringComparison.Ordinal))
            {
                continue;
            }

            if (!attrs.TryGetValue("contextRef", out var contextRef)
                || !contexts.TryGetValue(contextRef, out var context)
                || context.Instant is not { } asOf)
            {
                unresolved = true;

                continue;
            }

            var raw = match.Groups["value"].Value.Trim();

            if (!TryValue(raw, attrs, out var shares))
            {
                invalid = true;

                continue;
            }

            var scope = context.Dimension is null
                ? SharesFactScope.EntityTotal
                : context.Dimension.EndsWith(ClassAxis, StringComparison.Ordinal)
                    ? SharesFactScope.ShareClass
                    : SharesFactScope.OtherDimension;

            facts.Add(new SharesFact(shares, asOf, scope, context.Dimension, context.Member, raw));
        }

        if (facts.Count == 0)
        {
            return new SharesOutstandingReading(
                invalid ? SharesOutstandingOutcome.InvalidValue
                    : unresolved ? SharesOutstandingOutcome.ContextUnresolved
                    : SharesOutstandingOutcome.NoFact,
                null, Array.Empty<SharesFact>(), Array.Empty<SharesFact>(),
                invalid ? "every fact carried an unusable value"
                    : unresolved ? "every fact referenced a context with no resolvable instant"
                    : "no fact of this concept was found");
        }

        var ordered = facts
            .OrderBy(fact => fact.AsOfDate)
            .ThenBy(fact => fact.Member ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(fact => fact.Shares)
            .ToList();

        var totals = ordered.Where(fact => fact.Scope == SharesFactScope.EntityTotal).ToList();
        var classes = ordered.Where(fact => fact.Scope == SharesFactScope.ShareClass).ToList();

        // The latest instant wins: a filing may restate the cover-page count for a later date.
        if (totals.Count > 0)
        {
            var latest = totals.Max(fact => fact.AsOfDate);
            var atLatest = totals.Where(fact => fact.AsOfDate == latest).ToList();

            if (atLatest.Select(fact => fact.Shares).Distinct().Count() > 1)
            {
                return new SharesOutstandingReading(
                    SharesOutstandingOutcome.ConflictingEntityTotals, null, classes, ordered,
                    "two undimensioned facts on the same instant state different counts");
            }

            return new SharesOutstandingReading(
                SharesOutstandingOutcome.EntityTotalPresent, atLatest[0], classes, ordered, null);
        }

        return classes.Count > 0
            ? new SharesOutstandingReading(
                SharesOutstandingOutcome.ClassFactsOnly, null, classes, ordered,
                "no undimensioned total; the filing reports per class")
            : new SharesOutstandingReading(
                SharesOutstandingOutcome.NoFact, null, Array.Empty<SharesFact>(), ordered,
                "every fact was dimensioned on an axis that is not a share class");
    }

    private sealed record ContextInfo(DateOnly? Instant, string? Dimension, string? Member);

    private static Dictionary<string, ContextInfo> ReadContexts(string document)
    {
        var contexts = new Dictionary<string, ContextInfo>(StringComparer.Ordinal);

        foreach (Match match in Context.Matches(document))
        {
            var body = match.Groups["body"].Value;

            DateOnly? instant = Instant.Match(body) is { Success: true } m
                && DateOnly.TryParseExact(
                    m.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed)
                    ? parsed
                    : null;

            var member = Member.Match(body);

            contexts[match.Groups["id"].Value] = new ContextInfo(
                instant,
                member.Success ? member.Groups["dim"].Value : null,
                member.Success ? member.Groups["mem"].Value.Trim() : null);
        }

        return contexts;
    }

    private static Dictionary<string, string> ReadAttributes(string attrs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in Attribute.Matches(attrs))
        {
            map[match.Groups["name"].Value] = match.Groups["value"].Value;
        }

        return map;
    }

    /// <summary>
    /// The written value with its reporting scale and sign applied.
    /// </summary>
    /// <remarks>
    /// Decimal throughout. A share count multiplied by a price becomes a market capitalisation, and
    /// binary floating point has no business anywhere near that arithmetic.
    /// </remarks>
    private static bool TryValue(string raw, Dictionary<string, string> attrs, out decimal shares)
    {
        shares = 0m;

        var cleaned = raw.Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (cleaned.Length == 0
            || !decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        if (attrs.TryGetValue("scale", out var scaleText)
            && int.TryParse(scaleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale)
            && scale != 0)
        {
            if (scale is < -12 or > 12)
            {
                return false;
            }

            value *= (decimal)Math.Pow(10, scale);
        }

        if (attrs.TryGetValue("sign", out var sign) && sign == "-")
        {
            value = -value;
        }

        // A share count of zero or below is not a usable denominator input and is never repaired.
        if (value <= 0m)
        {
            return false;
        }

        shares = value;

        return true;
    }
}
