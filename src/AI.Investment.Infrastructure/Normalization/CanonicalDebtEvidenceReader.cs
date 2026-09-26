using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>What a filing held that the V3 evidence universe could not admit, and why.</summary>
public sealed record CanonicalDebtReadRejects(int Dimensioned, int NotUsGaap, int NoInstant, int NotCurrency, int Unusable, int Negative);

/// <summary>
/// Reads the four canonical debt concepts, at consolidated issuer scope only, out of the two
/// evidence families already held: inline-XBRL filings and SEC companyfacts payloads.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Scope is enforced here, so the policy never sees a component of the capital
/// structure.</strong> From a filing, only a fact on an undimensioned context - no explicit and no
/// typed member - bound to a FASB US-GAAP namespace, with a single ISO 4217 unit and an instant,
/// is admitted. A figure on a debt instrument, a facility, a subsidiary or a segment is not
/// issuer-level evidence and so can neither establish a total nor contradict one.
/// </para>
/// <para>
/// <strong>Companyfacts is admitted on measured scope.</strong> SHAR-DATA-1C-G compared every
/// companyfacts fact for these concepts against the held filing of the same accession: each one
/// that could be compared matched an undimensioned fact, none matched a dimensioned one, and every
/// undimensioned filing fact appeared in companyfacts. It carries no precision, so its facts have
/// unknown decimals, and it is published on its <c>filed</c> date at midnight UTC - the convention
/// the V1 normalized layer already uses.
/// </para>
/// <para>
/// <strong>Every fact is read, not only the preferred one.</strong> The sealed normalizer applies
/// the tag preference once per company, so one combined-debt fact anywhere hides every long-term
/// debt fact a company ever filed. Here the preference is applied by the policy, per filing and
/// date, exactly as the V1 filing extractor applies it.
/// </para>
/// </remarks>
public static class CanonicalDebtEvidenceReader
{
    /// <summary>The reader identity.</summary>
    public const string ReaderId = "CanonicalDebtEvidenceReader@1";

    private static readonly Dictionary<string, CanonicalDebtConcept> Concepts = new(StringComparer.Ordinal)
    {
        ["DebtLongtermAndShorttermCombinedAmount"] = CanonicalDebtConcept.CombinedLongAndShortTerm,
        ["LongTermDebt"] = CanonicalDebtConcept.LongTerm,
        ["LongTermDebtCurrent"] = CanonicalDebtConcept.LongTermCurrent,
        ["LongTermDebtNoncurrent"] = CanonicalDebtConcept.LongTermNoncurrent,
    };

    private static readonly Regex Fact = new(
        """<ix:nonFraction\b(?<attrs>[^>]*?)>(?<value>.*?)</ix:nonFraction>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Context = new(
        """<(?:\w+:)?context\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?context>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Instant = new(
        """<(?:\w+:)?instant>\s*(?<d>\d{4}-\d{2}-\d{2})\s*</(?:\w+:)?instant>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnyMember = new(
        """<(?:\w+:)?(?:explicitMember|typedMember)\b""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Unit = new(
        """<(?:\w+:)?unit\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?unit>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex AnyMeasure = new(
        """<(?:\w+:)?measure>\s*(?<m>[^<\s]+)\s*</(?:\w+:)?measure>""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Divide = new("""<(?:\w+:)?divide\b""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Namespace = new("""xmlns:(?<prefix>[\w.-]+)\s*=\s*"(?<uri>[^"]*)""", RegexOptions.Compiled);

    private static readonly Regex Attr = new(@"(?<name>[\w:-]+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.Compiled);

    private static readonly Regex Tag = new("<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex Iso = new("^iso4217:(?<c>[A-Za-z]{3})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Reads one inline-XBRL filing.</summary>
    public static (IReadOnlyList<CanonicalDebtFact> Facts, CanonicalDebtReadRejects Rejects) ReadFiling(
        string? document, string accession, DateTime acceptedUtc)
    {
        var facts = new List<CanonicalDebtFact>();
        int dimensioned = 0, notUsGaap = 0, noInstant = 0, notCurrency = 0, unusable = 0, negative = 0;

        if (string.IsNullOrWhiteSpace(document) || !Concepts.Keys.Any(c => document.Contains(c, StringComparison.Ordinal)))
        {
            return (facts, new CanonicalDebtReadRejects(0, 0, 0, 0, 0, 0));
        }

        var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match m in Namespace.Matches(document))
        {
            namespaces.TryAdd(m.Groups["prefix"].Value, m.Groups["uri"].Value);
        }

        var contexts = new Dictionary<string, (DateOnly? Instant, bool Dimensioned)>(StringComparer.Ordinal);

        foreach (Match m in Context.Matches(document))
        {
            var body = m.Groups["body"].Value;
            DateOnly? instant = Instant.Match(body) is { Success: true } i
                && DateOnly.TryParseExact(i.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d
                    : null;

            contexts[m.Groups["id"].Value] = (instant, AnyMember.IsMatch(body));
        }

        var units = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match m in Unit.Matches(document))
        {
            var measures = AnyMeasure.Matches(m.Groups["body"].Value);

            if (!Divide.IsMatch(m.Groups["body"].Value) && measures.Count == 1
                && Iso.Match(measures[0].Groups["m"].Value) is { Success: true } iso)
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

            if (colon < 1 || !Concepts.TryGetValue(name[(colon + 1)..], out var concept))
            {
                continue;
            }

            if (!namespaces.TryGetValue(name[..colon], out var uri)
                || !uri.StartsWith(TotalDebtExtractorV2.UsGaapNamespacePrefix, StringComparison.Ordinal))
            {
                notUsGaap++;

                continue;
            }

            if (!attrs.TryGetValue("contextRef", out var contextRef) || !contexts.TryGetValue(contextRef, out var context)
                || context.Instant is not { } instant)
            {
                noInstant++;

                continue;
            }

            if (context.Dimensioned)
            {
                dimensioned++;

                continue;
            }

            if (!attrs.TryGetValue("unitRef", out var unitRef) || !units.TryGetValue(unitRef, out var currency))
            {
                notCurrency++;

                continue;
            }

            var raw = Tag.Replace(m.Groups["value"].Value, string.Empty).Trim();

            if (!TryValue(raw, attrs, out var amount))
            {
                unusable++;

                continue;
            }

            if (amount < 0m)
            {
                negative++;

                continue;
            }

            facts.Add(new CanonicalDebtFact(accession, acceptedUtc, instant, concept, amount, currency,
                Decimals(attrs), "filing"));
        }

        return (facts, new CanonicalDebtReadRejects(dimensioned, notUsGaap, noInstant, notCurrency, unusable, negative));
    }

    /// <summary>Reads one companyfacts payload's canonical debt facts.</summary>
    public static IReadOnlyList<CanonicalDebtFact> ReadCompanyFacts(string json)
    {
        using var document = JsonDocument.Parse(json);
        var facts = new List<CanonicalDebtFact>();

        if (!document.RootElement.TryGetProperty("facts", out var all) || !all.TryGetProperty("us-gaap", out var gaap))
        {
            return facts;
        }

        foreach (var (name, concept) in Concepts)
        {
            if (!gaap.TryGetProperty(name, out var element) || !element.TryGetProperty("units", out var units))
            {
                continue;
            }

            foreach (var unit in units.EnumerateObject())
            {
                if (unit.Name.Length != 3 || !unit.Name.All(char.IsAsciiLetterUpper))
                {
                    continue;
                }

                foreach (var fact in unit.Value.EnumerateArray())
                {
                    if (!fact.TryGetProperty("accn", out var accn) || !fact.TryGetProperty("end", out var end)
                        || !fact.TryGetProperty("val", out var val) || !fact.TryGetProperty("filed", out var filed)
                        || !val.TryGetDecimal(out var amount) || amount < 0m
                        || !DateOnly.TryParseExact(end.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
                        || !DateOnly.TryParseExact(filed.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var filedOn))
                    {
                        continue;
                    }

                    facts.Add(new CanonicalDebtFact(
                        accn.GetString()!, filedOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), instant, concept,
                        DebtEvidencePolicyV3.Canonical(amount), unit.Name, null, "companyfacts"));
                }
            }
        }

        return facts;
    }

    private static int? Decimals(Dictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("decimals", out var text))
        {
            return null;
        }

        if (string.Equals(text, "INF", StringComparison.OrdinalIgnoreCase))
        {
            return int.MaxValue;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>The written value, scale and sign applied; the inline zero formats and a written "no" are zero.</summary>
    private static bool TryValue(string raw, Dictionary<string, string> attrs, out decimal amount)
    {
        amount = 0m;

        var format = attrs.TryGetValue("format", out var f) ? f : string.Empty;

        if (format.EndsWith(":fixed-zero", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith(":zerodash", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith(":numdash", StringComparison.OrdinalIgnoreCase)
            || (format.Contains("numwords", StringComparison.OrdinalIgnoreCase)
                && raw.Trim().ToLowerInvariant() is "no" or "none" or "zero"))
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
            && int.TryParse(scaleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale) && scale != 0)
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

        amount = DebtEvidencePolicyV3.Canonical(attrs.TryGetValue("sign", out var sign) && sign == "-" ? -value : value);

        return true;
    }
}
