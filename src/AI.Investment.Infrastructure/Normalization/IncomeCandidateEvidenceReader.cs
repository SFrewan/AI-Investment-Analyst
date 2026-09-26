using System.Globalization;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>What the accounting definition of a candidate concept says about its composition.</summary>
public enum IncomeCandidateComposition
{
    /// <summary>Not stated. The zero value.</summary>
    Unstated = 0,

    /// <summary>One kind of income, gross.</summary>
    SingleKindGross = 1,

    /// <summary>Several kinds of income combined in one amount.</summary>
    Mixed = 2,

    /// <summary>Income net of expense or loss, so it can be negative.</summary>
    Netted = 3,
}

/// <summary>An observed income-like concept and what its accounting definition establishes. Not a Shariah class.</summary>
public sealed record IncomeCandidateConcept(string Concept, string AccountingMeaning, IncomeCandidateComposition Composition);

/// <summary>One income-like fact read from a filing: accounting evidence only.</summary>
public sealed record IncomeCandidateFact(
    string Accession, DateTime PublishedAtUtc, DateOnly PeriodStart, DateOnly PeriodEnd, string Concept,
    decimal Amount, string Currency, int? Decimals, IncomeCandidateComposition Composition)
{
    /// <summary>
    /// Always <see cref="IncomeEvidenceClass.AccountingCandidateOnly"/>. An accounting concept's
    /// name or definition never classifies income as permissible or prohibited.
    /// </summary>
    public IncomeEvidenceClass Class { get; } = IncomeEvidenceClass.AccountingCandidateOnly;
}

/// <summary>
/// Reads income-like accounting facts, at consolidated issuer scope, out of held filings, for the
/// candidate inventory of clause 3/4/4.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This reader finds evidence; it classifies nothing.</strong> Every fact it returns is
/// <see cref="IncomeEvidenceClass.AccountingCandidateOnly"/>. Interest income is not prohibited
/// income because of its name, other income is not permissible because of its name, and nothing
/// here maps any concept to <c>NonPermissibleIncome</c>. That mapping needs an authority the
/// sealed sources do not provide.
/// </para>
/// <para>
/// The candidate list is the set of standard income-like concepts actually observed in the held
/// filings of the research population, each with its composition as the SEC definition states it,
/// so that a mixed or netted amount is recognised as one before anyone is tempted to use it.
/// </para>
/// </remarks>
public static class IncomeCandidateEvidenceReader
{
    /// <summary>The reader identity.</summary>
    public const string ReaderId = "IncomeCandidateEvidenceReader@1";

    /// <summary>Observed income-like US-GAAP concepts, with their accounting composition.</summary>
    public static IReadOnlyList<IncomeCandidateConcept> Candidates { get; } =
    [
        new("InvestmentIncomeInterest", "interest income on investments", IncomeCandidateComposition.SingleKindGross),
        new("InterestIncomeOther", "interest income classified as other", IncomeCandidateComposition.SingleKindGross),
        new("InterestIncomeOperating", "interest income from operating activity", IncomeCandidateComposition.SingleKindGross),
        new("InvestmentIncomeDividend", "dividend income", IncomeCandidateComposition.SingleKindGross),
        new("InvestmentIncomeInterestAndDividend", "interest and dividend income combined", IncomeCandidateComposition.Mixed),
        new("InterestAndDividendIncomeOperating", "interest and dividend income, operating, combined", IncomeCandidateComposition.Mixed),
        new("InterestAndOtherIncome", "interest and other income combined", IncomeCandidateComposition.Mixed),
        new("OtherNonoperatingIncome", "other nonoperating income, unspecified kinds", IncomeCandidateComposition.Mixed),
        new("InterestIncomeExpenseNet", "interest income net of interest expense", IncomeCandidateComposition.Netted),
        new("InterestIncomeExpenseNonoperatingNet", "nonoperating interest income net of expense", IncomeCandidateComposition.Netted),
        new("OtherNonoperatingIncomeExpense", "other nonoperating income net of expense", IncomeCandidateComposition.Netted),
        new("NonoperatingIncomeExpense", "all nonoperating income net of expense", IncomeCandidateComposition.Netted),
        new("IncomeLossFromEquityMethodInvestments", "share of investees' result, income or loss", IncomeCandidateComposition.Netted),
        new("GainLossOnInvestments", "gain or loss on investments", IncomeCandidateComposition.Netted),
    ];

    private static readonly Dictionary<string, IncomeCandidateConcept> ByName =
        Candidates.ToDictionary(c => c.Concept, StringComparer.Ordinal);

    private static readonly Regex Fact = new(
        """<ix:nonFraction\b(?<attrs>[^>]*?)>(?<value>.*?)</ix:nonFraction>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Context = new(
        """<(?:\w+:)?context\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?context>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Start = new(
        """<(?:\w+:)?startDate>\s*(?<d>\d{4}-\d{2}-\d{2})\s*<""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex End = new(
        """<(?:\w+:)?endDate>\s*(?<d>\d{4}-\d{2}-\d{2})\s*<""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnyMember = new(
        """<(?:\w+:)?(?:explicitMember|typedMember)\b""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Unit = new(
        """<(?:\w+:)?unit\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?unit>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex AnyMeasure = new(
        """<(?:\w+:)?measure>\s*(?<m>[^<\s]+)\s*</(?:\w+:)?measure>""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Namespace = new("""xmlns:(?<prefix>[\w.-]+)\s*=\s*"(?<uri>[^"]*)""", RegexOptions.Compiled);

    private static readonly Regex Attr = new(@"(?<name>[\w:-]+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.Compiled);

    private static readonly Regex Tag = new("<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex Iso = new("^iso4217:(?<c>[A-Za-z]{3})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Reads the candidate facts of one filing.</summary>
    public static IReadOnlyList<IncomeCandidateFact> ReadFiling(string? document, string accession, DateTime acceptedUtc)
    {
        var facts = new List<IncomeCandidateFact>();

        if (string.IsNullOrWhiteSpace(document) || !Candidates.Any(c => document.Contains(c.Concept, StringComparison.Ordinal)))
        {
            return facts;
        }

        var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match m in Namespace.Matches(document))
        {
            namespaces.TryAdd(m.Groups["prefix"].Value, m.Groups["uri"].Value);
        }

        var contexts = new Dictionary<string, (DateOnly Start, DateOnly End)>(StringComparer.Ordinal);

        foreach (Match m in Context.Matches(document))
        {
            var body = m.Groups["body"].Value;

            if (AnyMember.IsMatch(body)
                || Start.Match(body) is not { Success: true } s || End.Match(body) is not { Success: true } e
                || !DateOnly.TryParseExact(s.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                || !DateOnly.TryParseExact(e.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
            {
                continue;
            }

            contexts[m.Groups["id"].Value] = (from, to);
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

            if (colon < 1 || !ByName.TryGetValue(name[(colon + 1)..], out var concept)
                || !namespaces.TryGetValue(name[..colon], out var uri)
                || !uri.StartsWith(TotalDebtExtractorV2.UsGaapNamespacePrefix, StringComparison.Ordinal)
                || !attrs.TryGetValue("contextRef", out var contextRef) || !contexts.TryGetValue(contextRef, out var period)
                || !attrs.TryGetValue("unitRef", out var unitRef) || !units.TryGetValue(unitRef, out var currency)
                || !TryValue(Tag.Replace(m.Groups["value"].Value, string.Empty).Trim(), attrs, out var amount))
            {
                continue;
            }

            int? decimals = attrs.TryGetValue("decimals", out var dText)
                ? string.Equals(dText, "INF", StringComparison.OrdinalIgnoreCase) ? int.MaxValue
                    : int.TryParse(dText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : null
                : null;

            facts.Add(new IncomeCandidateFact(accession, acceptedUtc, period.Start, period.End, concept.Concept,
                DebtEvidencePolicyV3.Canonical(amount), currency, decimals, concept.Composition));
        }

        return facts;
    }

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
