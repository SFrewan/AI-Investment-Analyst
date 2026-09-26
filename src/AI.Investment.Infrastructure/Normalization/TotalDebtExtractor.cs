using System.Globalization;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>What scope an inline-XBRL debt fact was reported at.</summary>
/// <remarks>
/// A filing's debt note tabulates the same concept once per instrument, tranche or facility. Those
/// are components of a capital structure, not the consolidated balance, and only the context says
/// which is which.
/// </remarks>
public enum DebtFactScope
{
    /// <summary>Not classified. The zero value, and unusable.</summary>
    Unclassified = 0,

    /// <summary>No dimensions: the consolidated issuer balance.</summary>
    ConsolidatedEntity = 1,

    /// <summary>Dimensioned on some axis - an instrument, a subsidiary, a segment. Never the total.</summary>
    Dimensioned = 2,
}

/// <summary>Why a document did or did not yield a usable consolidated debt balance.</summary>
public enum TotalDebtOutcome
{
    /// <summary>Nothing usable was found. The zero value.</summary>
    NoFact = 0,

    /// <summary>An undimensioned consolidated balance was read.</summary>
    ConsolidatedPresent = 1,

    /// <summary>The concept appears only on dimensioned contexts. Refused.</summary>
    DimensionedOnly = 2,

    /// <summary>Two undimensioned facts on one instant disagree. Refused.</summary>
    ConflictingConsolidatedFacts = 3,

    /// <summary>A fact was found and its value is not a usable number. Refused.</summary>
    InvalidValue = 4,

    /// <summary>A fact was found and its context carries no resolvable instant. Refused.</summary>
    ContextUnresolved = 5,

    /// <summary>A fact was found and its unit is not a plain currency. Refused.</summary>
    UnitUnresolved = 6,
}

/// <summary>One debt fact, with everything that decides whether it may be used.</summary>
/// <param name="Amount">The value with any reporting scale and sign already applied.</param>
/// <param name="Concept">Which of the sealed canonical tags carried it.</param>
/// <param name="AsOfDate">The context instant: the balance-sheet date it speaks about.</param>
/// <param name="Currency">The ISO 4217 code its unit declared. Never converted.</param>
/// <param name="Scope">Whether this is the consolidated balance or a dimensioned component.</param>
/// <param name="Dimension">The axis it was dimensioned on, when it was.</param>
/// <param name="Member">The member on that axis.</param>
/// <param name="RawValue">The value exactly as written, before scale and sign.</param>
public sealed record TotalDebtFact(
    decimal Amount,
    string Concept,
    DateOnly AsOfDate,
    string Currency,
    DebtFactScope Scope,
    string? Dimension,
    string? Member,
    string RawValue);

/// <summary>What one filing yielded.</summary>
public sealed record TotalDebtReading(
    TotalDebtOutcome Outcome,
    TotalDebtFact? Consolidated,
    IReadOnlyList<TotalDebtFact> AllFacts,
    string? Reason);

/// <summary>
/// Reads the sealed canonical <c>TotalDebt</c> concept out of an inline-XBRL filing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This extractor does not define debt; it completes the evidence for a definition that was
/// already sealed.</strong> <see cref="Concepts"/> is the tag list
/// <c>SecEdgarCompanyFactsNormalizer</c> already maps to <c>financials.total-debt</c>, in the same
/// preference order, and a test asserts the two lists are identical so they cannot drift apart. The
/// tags are alternatives, never addends: the first one present wins and nothing is ever summed,
/// because a synthesised total is a figure no filer reported.
/// </para>
/// <para>
/// <strong>Only an undimensioned context is the consolidated balance.</strong> A real filing in this
/// corpus reports <c>us-gaap:LongTermDebt</c> twice on 2021-12-31: <c>748,511</c> thousand
/// undimensioned, and <c>1,355,000</c> thousand on
/// <c>us-gaap:DebtInstrumentAxis - CreditAgreementsAndConvertibleNotesMember</c>. The dimensioned
/// figure is the larger of the two, so taking the largest, the first, or the sum would each pick a
/// number the balance sheet does not carry, and each would be wrong silently.
/// </para>
/// <para>
/// <strong>Currency is preserved, never assumed.</strong> The unit is resolved to its ISO 4217
/// measure and returned as read. A unit that is a ratio, a share count or anything other than a
/// plain currency is refused rather than guessed at.
/// </para>
/// <para>
/// <strong>A negative balance is refused, not repaired.</strong> Debt presented with a negative sign
/// is a presentation convention this extractor is not entitled to reinterpret, and taking its
/// absolute value would silently invent a positive numerator.
/// </para>
/// </remarks>
public static class TotalDebtExtractor
{
    /// <summary>The extractor identity, changed when the reading rules change meaning.</summary>
    public const string ExtractorId = "TotalDebtExtractor@1";

    /// <summary>The canonical attribute this evidence belongs to.</summary>
    public const string Attribute = "financials.total-debt";

    /// <summary>
    /// The sealed canonical tags, in the sealed preference order.
    /// </summary>
    /// <remarks>
    /// Copied from the normalizer's mapping rather than chosen here, and held to it by test. No tag
    /// may be added to this list without the sealed definition changing first.
    /// </remarks>
    public static IReadOnlyList<string> Concepts { get; } =
        ["DebtLongtermAndShorttermCombinedAmount", "LongTermDebt"];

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

    private static readonly Regex Unit = new(
        """<(?:\w+:)?unit\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?unit>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Measure = new(
        """<(?:\w+:)?measure>\s*iso4217:(?<code>[A-Za-z]{3})\s*</(?:\w+:)?measure>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Divide = new(
        """<(?:\w+:)?divide\b""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Attr = new(
        @"(?<name>[\w:-]+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.Compiled);

    /// <summary>Reads one filing document.</summary>
    public static TotalDebtReading Read(string? document)
    {
        if (string.IsNullOrWhiteSpace(document)
            || !Concepts.Any(concept => document.Contains(concept, StringComparison.Ordinal)))
        {
            return new TotalDebtReading(
                TotalDebtOutcome.NoFact, null, Array.Empty<TotalDebtFact>(),
                "no sealed canonical debt tag appears in this document");
        }

        var contexts = ReadContexts(document);
        var units = ReadUnits(document);
        var facts = new List<TotalDebtFact>();
        var invalid = false;
        var unresolved = false;
        var unitless = false;

        foreach (Match match in Fact.Matches(document))
        {
            var attrs = ReadAttributes(match.Groups["attrs"].Value);

            if (!attrs.TryGetValue("name", out var name) || SealedConcept(name) is not { } concept)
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

            if (!attrs.TryGetValue("unitRef", out var unitRef)
                || !units.TryGetValue(unitRef, out var currency))
            {
                unitless = true;

                continue;
            }

            var raw = match.Groups["value"].Value.Trim();

            if (!TryValue(raw, attrs, out var amount))
            {
                invalid = true;

                continue;
            }

            facts.Add(new TotalDebtFact(
                amount,
                concept,
                asOf,
                currency,
                context.Dimension is null ? DebtFactScope.ConsolidatedEntity : DebtFactScope.Dimensioned,
                context.Dimension,
                context.Member,
                raw));
        }

        if (facts.Count == 0)
        {
            return new TotalDebtReading(
                invalid ? TotalDebtOutcome.InvalidValue
                    : unresolved ? TotalDebtOutcome.ContextUnresolved
                    : unitless ? TotalDebtOutcome.UnitUnresolved
                    : TotalDebtOutcome.NoFact,
                null,
                Array.Empty<TotalDebtFact>(),
                invalid ? "every fact carried an unusable value"
                    : unresolved ? "every fact referenced a context with no resolvable instant"
                    : unitless ? "every fact referenced a unit that is not a plain currency"
                    : "no fact of a sealed canonical tag was found");
        }

        var ordered = facts
            .OrderBy(fact => fact.AsOfDate)
            .ThenBy(fact => fact.Concept, StringComparer.Ordinal)
            .ThenBy(fact => fact.Member ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(fact => fact.Amount)
            .ToList();

        var consolidated = ordered.Where(fact => fact.Scope == DebtFactScope.ConsolidatedEntity).ToList();

        if (consolidated.Count == 0)
        {
            return new TotalDebtReading(
                TotalDebtOutcome.DimensionedOnly, null, ordered,
                "the concept appears only on dimensioned contexts, which are components rather "
                + "than the consolidated balance");
        }

        // The sealed tags are alternatives in preference order: the first one present wins outright,
        // and a lower-preference tag never supplements or overrides it.
        var preferred = Concepts.First(concept => consolidated.Any(fact => fact.Concept == concept));
        var candidates = consolidated.Where(fact => fact.Concept == preferred).ToList();

        // The latest instant wins: a balance sheet carries the prior year's comparative alongside.
        var latest = candidates.Max(fact => fact.AsOfDate);
        var atLatest = candidates.Where(fact => fact.AsOfDate == latest).ToList();

        if (atLatest.Select(fact => fact.Currency).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return new TotalDebtReading(
                TotalDebtOutcome.ConflictingConsolidatedFacts, null, ordered,
                "the consolidated balance is reported in more than one currency on one instant");
        }

        // An equivalent duplicate collapses; a genuine disagreement refuses rather than picking.
        return atLatest.Select(fact => fact.Amount).Distinct().Count() > 1
            ? new TotalDebtReading(
                TotalDebtOutcome.ConflictingConsolidatedFacts, null, ordered,
                "two undimensioned facts on the same instant state different amounts")
            : new TotalDebtReading(TotalDebtOutcome.ConsolidatedPresent, atLatest[0], ordered, null);
    }

    /// <summary>The sealed tag this fact name is, or null when it is some other concept.</summary>
    /// <remarks>
    /// Matched on the local name so that a namespace prefix is irrelevant, and matched whole so that
    /// <c>LongTermDebtNoncurrent</c> - a different concept the sealed definition does not name -
    /// cannot be mistaken for <c>LongTermDebt</c>.
    /// </remarks>
    private static string? SealedConcept(string name)
    {
        var local = name.Contains(':', StringComparison.Ordinal)
            ? name[(name.LastIndexOf(':') + 1)..]
            : name;

        return Concepts.FirstOrDefault(concept => string.Equals(local, concept, StringComparison.Ordinal));
    }

    private sealed record ContextInfo(DateOnly? Instant, string? Dimension, string? Member);

    private static Dictionary<string, ContextInfo> ReadContexts(string document)
    {
        var contexts = new Dictionary<string, ContextInfo>(StringComparer.Ordinal);

        foreach (Match match in Context.Matches(document))
        {
            var body = match.Groups["body"].Value;

            DateOnly? instant = Instant.Match(body) is { Success: true } found
                && DateOnly.TryParseExact(
                    found.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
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

    /// <summary>Unit identifiers resolved to a plain ISO 4217 code. Ratio units are deliberately absent.</summary>
    private static Dictionary<string, string> ReadUnits(string document)
    {
        var units = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match match in Unit.Matches(document))
        {
            var body = match.Groups["body"].Value;

            if (Divide.IsMatch(body))
            {
                continue;
            }

            var measure = Measure.Match(body);

            if (measure.Success)
            {
                units[match.Groups["id"].Value] = measure.Groups["code"].Value.ToUpperInvariant();
            }
        }

        return units;
    }

    private static Dictionary<string, string> ReadAttributes(string attrs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in Attr.Matches(attrs))
        {
            map[match.Groups["name"].Value] = match.Groups["value"].Value;
        }

        return map;
    }

    /// <summary>
    /// The written value with its reporting scale and sign applied.
    /// </summary>
    /// <remarks>
    /// Decimal throughout, and a value of zero or below is refused rather than made positive. Zero
    /// is refused because the sealed numerator is a reported balance: a filer carrying no debt does
    /// not tag the concept at all, so a tagged zero is more likely a presentation artefact than a
    /// debt-free balance sheet, and admitting it would manufacture a passing ratio.
    /// </remarks>
    private static bool TryValue(string raw, Dictionary<string, string> attrs, out decimal amount)
    {
        amount = 0m;

        var cleaned = raw.Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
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

        if (value <= 0m)
        {
            return false;
        }

        amount = value;

        return true;
    }
}
