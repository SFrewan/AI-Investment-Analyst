using System.Globalization;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>One revenue fact: the consolidated total, or one member of one axis.</summary>
public sealed record RevenueDisaggregationFact(
    string Accession, DateTime PublishedAtUtc, DateOnly PeriodStart, DateOnly PeriodEnd, string Concept,
    string? Axis, string? Member, decimal Amount, string Currency, int? Decimals)
{
    /// <summary>Half a unit of the stated precision; zero for INF; unknown precision is null.</summary>
    public decimal? HalfUnit => Decimals switch
    {
        null => null,
        int.MaxValue => 0m,
        var d => 0.5m * Pow10(-d.Value),
    };

    private static decimal Pow10(int exponent)
    {
        var value = 1m;

        for (var i = 0; i < Math.Abs(exponent); i++)
        {
            value = exponent > 0 ? value * 10m : value / 10m;
        }

        return value;
    }
}

/// <summary>What a period's revenue disaggregation establishes, as accounting evidence only.</summary>
public sealed record RevenueDisaggregationAssessment(
    bool HasActivityAxisRevenue,
    bool ExhaustiveActivityDisaggregation,
    IReadOnlyList<string> ExhaustiveAxes,
    int ActivityAxisMembers,
    bool ActivityClassifiable)
{
    /// <summary>Whether an explicit zero activity residual could be asserted: never without an activity authority.</summary>
    public bool PotentialExplicitZeroActivityResidual => ExhaustiveActivityDisaggregation && ActivityClassifiable;
}

/// <summary>
/// Reads revenue facts with at most one explicit dimension from held inline-XBRL filings, and
/// assesses whether a period's revenue is exhaustively disaggregated along an activity axis.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Evidence only, never a classification.</strong> A member name is an issuer's label. It
/// says nothing about whether the revenue is permissible, and no member is matched to any activity
/// by name. Classifying a member needs a sealed revenue-source authority, and none exists, so
/// <see cref="RevenueDisaggregationAssessment.ActivityClassifiable"/> is always false here.
/// </para>
/// <para>
/// <strong>Exhaustive means reconciled at source precision.</strong> The members of one axis are
/// exhaustive only when their sum equals the consolidated total of the same concept, period and
/// filing within the sum of each fact's half-unit of stated precision. There is no percentage
/// tolerance, and a fact with no stated precision cannot reconcile.
/// </para>
/// <para>
/// <strong>Activity axes are the two taxonomy axes that partition by line of business:</strong>
/// the business-segment axis and the product-or-service axis. A geographic axis partitions by place,
/// which bears on no activity.
/// </para>
/// </remarks>
public static class RevenueDisaggregationReader
{
    /// <summary>The reader identity.</summary>
    public const string ReaderId = "RevenueDisaggregationReader@1";

    /// <summary>The revenue concepts read, as the sealed revenue normalizer names them.</summary>
    public static IReadOnlyList<string> RevenueConcepts { get; } =
        ["RevenueFromContractWithCustomerExcludingAssessedTax", "Revenues", "SalesRevenueNet", "RevenueFromContractWithCustomerIncludingAssessedTax"];

    /// <summary>The activity axes, by local name.</summary>
    public static IReadOnlyList<string> ActivityAxes { get; } = ["StatementBusinessSegmentsAxis", "ProductOrServiceAxis"];

    private static readonly Regex Fact = new(
        """<ix:nonFraction\b(?<attrs>[^>]*?)>(?<value>.*?)</ix:nonFraction>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Context = new(
        """<(?:\w+:)?context\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?context>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Start = new("""<(?:\w+:)?startDate>\s*(?<d>\d{4}-\d{2}-\d{2})\s*<""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex End = new("""<(?:\w+:)?endDate>\s*(?<d>\d{4}-\d{2}-\d{2})\s*<""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Explicit = new(
        """<(?:\w+:)?explicitMember\b[^>]*\bdimension="(?<dim>[^"]+)"[^>]*>\s*(?<member>[^<\s]+)\s*</(?:\w+:)?explicitMember>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Typed = new("""<(?:\w+:)?typedMember\b""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Unit = new(
        """<(?:\w+:)?unit\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?unit>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex AnyMeasure = new("""<(?:\w+:)?measure>\s*(?<m>[^<\s]+)\s*</(?:\w+:)?measure>""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Namespace = new("""xmlns:(?<prefix>[\w.-]+)\s*=\s*"(?<uri>[^"]*)""", RegexOptions.Compiled);

    private static readonly Regex Attr = new(@"(?<name>[\w:-]+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.Compiled);

    private static readonly Regex Tag = new("<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex Iso = new("^iso4217:(?<c>[A-Za-z]{3})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Reads the undimensioned and single-dimension revenue facts of one filing.</summary>
    public static IReadOnlyList<RevenueDisaggregationFact> ReadFiling(string? document, string accession, DateTime acceptedUtc)
    {
        var facts = new List<RevenueDisaggregationFact>();

        if (string.IsNullOrWhiteSpace(document) || !RevenueConcepts.Any(c => document.Contains(c, StringComparison.Ordinal)))
        {
            return facts;
        }

        var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match m in Namespace.Matches(document))
        {
            namespaces.TryAdd(m.Groups["prefix"].Value, m.Groups["uri"].Value);
        }

        var contexts = new Dictionary<string, (DateOnly Start, DateOnly End, string? Axis, string? Member)>(StringComparer.Ordinal);

        foreach (Match m in Context.Matches(document))
        {
            var body = m.Groups["body"].Value;
            var members = Explicit.Matches(body);

            if (Typed.IsMatch(body) || members.Count > 1
                || Start.Match(body) is not { Success: true } s || End.Match(body) is not { Success: true } e
                || !DateOnly.TryParseExact(s.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                || !DateOnly.TryParseExact(e.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
            {
                continue;
            }

            contexts[m.Groups["id"].Value] = members.Count == 1
                ? (from, to, members[0].Groups["dim"].Value, members[0].Groups["member"].Value)
                : (from, to, null, null);
        }

        var units = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match m in Unit.Matches(document))
        {
            var measures = AnyMeasure.Matches(m.Groups["body"].Value);

            if (measures.Count == 1 && Iso.Match(measures[0].Groups["m"].Value) is { Success: true } iso)
            {
                units[m.Groups["id"].Value] = iso.Groups["c"].Value.ToUpperInvariant();
            }
        }

        foreach (Match m in Fact.Matches(document))
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match a in Attr.Matches(m.Groups["attrs"].Value))
            {
                attrs[a.Groups["name"].Value] = a.Groups["value"].Value;
            }

            if (!attrs.TryGetValue("name", out var name))
            {
                continue;
            }

            var colon = name.IndexOf(':', StringComparison.Ordinal);

            if (colon < 1 || !RevenueConcepts.Contains(name[(colon + 1)..], StringComparer.Ordinal)
                || !namespaces.TryGetValue(name[..colon], out var uri)
                || !uri.StartsWith(TotalDebtExtractorV2.UsGaapNamespacePrefix, StringComparison.Ordinal)
                || !attrs.TryGetValue("contextRef", out var contextRef) || !contexts.TryGetValue(contextRef, out var context)
                || !attrs.TryGetValue("unitRef", out var unitRef) || !units.TryGetValue(unitRef, out var currency)
                || !TryValue(Tag.Replace(m.Groups["value"].Value, string.Empty).Trim(), attrs, out var amount))
            {
                continue;
            }

            int? decimals = attrs.TryGetValue("decimals", out var dText)
                ? string.Equals(dText, "INF", StringComparison.OrdinalIgnoreCase) ? int.MaxValue
                    : int.TryParse(dText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : null
                : null;

            facts.Add(new RevenueDisaggregationFact(accession, acceptedUtc, context.Start, context.End, name[(colon + 1)..],
                context.Axis is null ? null : LocalName(context.Axis), context.Member, amount, currency, decimals));
        }

        return facts;
    }

    /// <summary>
    /// Assesses one annual period at one cutoff: the newest filing published by the cutoff that
    /// reports an activity-axis revenue breakdown for the period is the one assessed.
    /// </summary>
    public static RevenueDisaggregationAssessment Assess(IReadOnlyList<RevenueDisaggregationFact> facts, DateOnly period, DateTime cutoffUtc)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var known = facts.Where(f => f.PublishedAtUtc <= cutoffUtc && f.PeriodEnd == period
            && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber is >= 350 and <= 380).ToList();
        var activity = known.Where(f => f.Axis is not null && ActivityAxes.Contains(f.Axis, StringComparer.Ordinal)).ToList();

        if (activity.Count == 0)
        {
            return new RevenueDisaggregationAssessment(false, false, [], 0, false);
        }

        var newest = activity.Max(f => f.PublishedAtUtc);
        var filing = activity.Where(f => f.PublishedAtUtc == newest).Select(f => f.Accession).Order(StringComparer.Ordinal).First();
        var inFiling = known.Where(f => f.Accession == filing).ToList();
        var exhaustive = new List<string>();

        foreach (var group in inFiling.Where(f => f.Axis is not null && ActivityAxes.Contains(f.Axis, StringComparer.Ordinal))
                     .GroupBy(f => (f.Concept, f.Axis!)))
        {
            var total = inFiling.Where(f => f.Axis is null && f.Concept == group.Key.Concept).ToList();
            var members = group.GroupBy(f => f.Member, StringComparer.Ordinal).ToList();

            // One consolidated total and one value per member, all in one currency with stated precision.
            if (total.Select(f => (f.Amount, f.Currency)).Distinct().Count() != 1 || members.Count < 2
                || members.Any(m => m.Select(f => f.Amount).Distinct().Count() != 1)
                || group.Select(f => f.Currency).Append(total[0].Currency).Distinct().Count() != 1
                || group.Append(total[0]).Any(f => f.HalfUnit is null))
            {
                continue;
            }

            var sum = members.Sum(m => m.First().Amount);
            var tolerance = members.Sum(m => m.First().HalfUnit!.Value) + total[0].HalfUnit!.Value;

            if (Math.Abs(sum - total[0].Amount) <= tolerance)
            {
                exhaustive.Add(group.Key.Concept + "|" + group.Key.Item2);
            }
        }

        return new RevenueDisaggregationAssessment(true, exhaustive.Count > 0, exhaustive.Order(StringComparer.Ordinal).ToList(),
            activity.Where(f => f.Accession == filing).Select(f => f.Member).Distinct(StringComparer.Ordinal).Count(),
            ActivityClassifiable: NpiResidualCompleteness.ActivityRevenueSourceAuthority is not null);
    }

    private static string LocalName(string qname) => qname[(qname.IndexOf(':', StringComparison.Ordinal) + 1)..];

    private static bool TryValue(string raw, Dictionary<string, string> attrs, out decimal amount)
    {
        amount = 0m;

        var format = attrs.TryGetValue("format", out var f) ? f : string.Empty;

        if (format.EndsWith(":fixed-zero", StringComparison.OrdinalIgnoreCase) || format.EndsWith(":zerodash", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var cleaned = raw.Replace(",", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal);

        if (cleaned.Length == 0 || cleaned.Any(c => c is not (>= '0' and <= '9') and not '.')
            || !decimal.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        if (attrs.TryGetValue("scale", out var scaleText)
            && int.TryParse(scaleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale) && scale is not 0)
        {
            if (scale is < -12 or > 12)
            {
                return false;
            }

            for (var i = 0; i < Math.Abs(scale); i++)
            {
                value = scale > 0 ? value * 10m : value / 10m;
            }
        }

        // A sign is preserved, never discarded: a netted amount can be negative, and no abs() is taken.
        amount = attrs.TryGetValue("sign", out var sign) && sign == "-" ? -value : value;

        return true;
    }
}
