using System.Globalization;
using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>How a V2 total-debt figure came to exist. The distinction is never collapsed.</summary>
public enum TotalDebtProvenance
{
    /// <summary>No figure. The zero value.</summary>
    None = 0,

    /// <summary>A sealed V1 tag, reported by the filer as a consolidated balance.</summary>
    DirectReportedTotalDebt = 1,

    /// <summary>
    /// A different concept proven to be the same quantity. Declared so the category exists and is
    /// distinguishable; V2 accepted no such alias, so nothing carries it.
    /// </summary>
    DirectEquivalentAlias = 2,

    /// <summary>Calculated here from reported components. Never presented as reported.</summary>
    CalculatedTotalDebtFromComponents = 3,
}

/// <summary>Why a filing yielded no V2 figure. There is no generic "missing" bucket.</summary>
public enum TotalDebtRefusal
{
    /// <summary>Not refused. The zero value, and only ever paired with a figure.</summary>
    None = 0,

    /// <summary>Neither a sealed tag nor a calculable component appears in any form.</summary>
    NoCanonicalDebtConcept = 1,

    /// <summary>Debt-like concepts appear, none of them proven equivalent.</summary>
    NoSemanticallyEquivalentConcept = 2,

    /// <summary>One component appears without the other on any common instant.</summary>
    ComponentSetIncomplete = 3,

    /// <summary>A component set whose members might overlap. Structurally unreachable in V2.</summary>
    ComponentOverlapRisk = 4,

    /// <summary>The only facts sit on a non-instrument axis such as a legal entity or segment.</summary>
    WrongEntityScope = 5,

    /// <summary>The only facts sit on a debt instrument, facility or tranche axis.</summary>
    DebtInstrumentDimensionOnly = 6,

    /// <summary>A component name appears only on a non-US-GAAP namespace.</summary>
    IssuerExtensionUnmapped = 7,

    /// <summary>Two facts of equal authority disagree.</summary>
    ConflictingDebtFacts = 8,

    /// <summary>Components exist only on different instants. Structurally never summed.</summary>
    ContextMismatch = 9,

    /// <summary>The components are in different currencies. Never converted.</summary>
    CurrencyMismatch = 10,

    /// <summary>Evidence exists but none of it was published by the cutoff.</summary>
    HistoricalEvidenceTooLate = 11,

    /// <summary>Some other reason, always stated.</summary>
    OtherExplicitReason = 12,
}

/// <summary>What one filing yielded under the V2 definition.</summary>
/// <param name="Provenance">How the figure came to exist, or <c>None</c>.</param>
/// <param name="Value">The figure. For a calculated figure, the concept names both components.</param>
/// <param name="Components">The component facts summed, empty unless calculated.</param>
/// <param name="Refusal">Why there is no figure, or <c>None</c>.</param>
/// <param name="Reason">A plain statement of the refusal.</param>
/// <param name="V1">The unchanged V1 reading of the same document.</param>
public sealed record TotalDebtV2Reading(
    TotalDebtProvenance Provenance,
    TotalDebtFact? Value,
    IReadOnlyList<TotalDebtFact> Components,
    TotalDebtRefusal Refusal,
    string? Reason,
    TotalDebtReading V1);

/// <summary>
/// Reads canonical <c>TotalDebt</c> under the V2 definition: V1 first and unchanged, then one
/// calculated rule where V1 reads nothing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>V1 is called, not copied.</strong> Whatever <see cref="TotalDebtExtractor"/> reads is the
/// V2 answer whenever it reads a consolidated fact, and a V1 conflict stays a refusal. The calculated
/// rule can therefore only add evidence to a filing V1 had none for; it can never replace a figure
/// the filer reported under a sealed tag.
/// </para>
/// <para>
/// <strong>The calculated rule is exactly one formula.</strong>
/// <c>LongTermDebtCurrent + LongTermDebtNoncurrent</c> is <c>LongTermDebt</c> by SEC's own
/// definitions: the three share a measurement basis, an inclusion list and a capital-lease
/// exclusion, and differ only in the current/noncurrent classification, which partitions the
/// balance. No third addend exists, so overlap cannot arise; <c>ShortTermBorrowings</c>,
/// <c>DebtCurrent</c>, finance-lease and lease-inclusive concepts are never read.
/// </para>
/// <para>
/// <strong>Context is part of the concept's identity.</strong> Both components must be undimensioned
/// - no explicit member and no typed member - on the same instant of the same document, in the same
/// currency, and bound to the FASB US-GAAP namespace. A same-named extension concept is not the
/// standard concept, whatever its label says.
/// </para>
/// </remarks>
public static class TotalDebtExtractorV2
{
    /// <summary>The extractor identity.</summary>
    public const string ExtractorId = "TotalDebtExtractor@2";

    /// <summary>The current-maturities component.</summary>
    public const string CurrentComponent = "LongTermDebtCurrent";

    /// <summary>The noncurrent component.</summary>
    public const string NoncurrentComponent = "LongTermDebtNoncurrent";

    /// <summary>The concept name a calculated figure carries.</summary>
    public const string CalculatedConcept = CurrentComponent + "+" + NoncurrentComponent;

    /// <summary>The namespace prefix every FASB US-GAAP taxonomy year shares.</summary>
    public const string UsGaapNamespacePrefix = "http://fasb.org/us-gaap/";

    private static readonly string[] InstrumentAxes =
    [
        "DebtInstrumentAxis", "LongtermDebtTypeAxis", "ShortTermDebtTypeAxis", "LineOfCreditFacilityAxis",
        "CreditFacilityAxis",
    ];

    private static readonly Regex Fact = new(
        """<ix:nonFraction\b(?<attrs>[^>]*?)>(?<value>.*?)</ix:nonFraction>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Context = new(
        """<(?:\w+:)?context\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?context>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Instant = new(
        """<(?:\w+:)?instant>\s*(?<d>\d{4}-\d{2}-\d{2})\s*</(?:\w+:)?instant>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExplicitMember = new(
        """<(?:\w+:)?explicitMember\b[^>]*\bdimension="(?<dim>[^"]+)"[^>]*>(?<mem>[^<]*)<""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TypedMember = new(
        """<(?:\w+:)?typedMember\b[^>]*\bdimension="(?<dim>[^"]+)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Unit = new(
        """<(?:\w+:)?unit\b[^>]*\bid="(?<id>[^"]+)"(?<body>.*?)</(?:\w+:)?unit>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex Measure = new(
        """<(?:\w+:)?measure>\s*iso4217:(?<code>[A-Za-z]{3})\s*</(?:\w+:)?measure>""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnyMeasure = new(
        """<(?:\w+:)?measure>""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Divide = new(
        """<(?:\w+:)?divide\b""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Namespace = new(
        """xmlns:(?<prefix>[\w.-]+)\s*=\s*"(?<uri>[^"]*)""", RegexOptions.Compiled);

    private static readonly Regex Attr = new(
        @"(?<name>[\w:-]+)\s*=\s*""(?<value>[^""]*)""", RegexOptions.Compiled);

    private static readonly Regex Tag = new("<[^>]+>", RegexOptions.Compiled);

    /// <summary>Reads one filing document under the V2 definition.</summary>
    public static TotalDebtV2Reading Read(string? document)
    {
        var v1 = TotalDebtExtractor.Read(document);

        if (v1.Outcome == TotalDebtOutcome.ConsolidatedPresent)
        {
            return new TotalDebtV2Reading(
                TotalDebtProvenance.DirectReportedTotalDebt, v1.Consolidated, Array.Empty<TotalDebtFact>(),
                TotalDebtRefusal.None, null, v1);
        }

        if (v1.Outcome == TotalDebtOutcome.ConflictingConsolidatedFacts)
        {
            return Refuse(TotalDebtRefusal.ConflictingDebtFacts, "the V1 reading itself conflicts: " + v1.Reason, v1);
        }

        if (string.IsNullOrWhiteSpace(document)
            || (!document.Contains(CurrentComponent, StringComparison.Ordinal)
                && !document.Contains(NoncurrentComponent, StringComparison.Ordinal)))
        {
            return v1.Outcome == TotalDebtOutcome.DimensionedOnly
                ? Refuse(TotalDebtRefusal.DebtInstrumentDimensionOnly, v1.Reason!, v1)
                : NothingEquivalent(document, v1);
        }

        return Calculate(document, v1);
    }

    /// <summary>
    /// Distinguishes "no debt concept at all" from "debt concepts that are not TotalDebt", so the
    /// refusal names the semantic cause rather than hiding it in a generic absence.
    /// </summary>
    private static TotalDebtV2Reading NothingEquivalent(string? document, TotalDebtReading v1)
    {
        if (!string.IsNullOrWhiteSpace(document) && RejectedBalanceReported(document) is { } concept)
        {
            return Refuse(TotalDebtRefusal.NoSemanticallyEquivalentConcept,
                concept + " is reported, and it is not the same quantity as TotalDebt", v1);
        }

        return Refuse(TotalDebtRefusal.NoCanonicalDebtConcept,
            "neither a sealed tag, a calculable component, nor any debt-like balance is reported", v1);
    }

    /// <summary>The first rejected concept reported as an undimensioned US-GAAP balance, or null.</summary>
    private static string? RejectedBalanceReported(string document)
    {
        var rejected = TotalDebtDefinition.RejectedConcepts
            .Select(r => r[..r.IndexOf('|', StringComparison.Ordinal)])
            .Where(c => c is not (CurrentComponent or NoncurrentComponent))
            .ToHashSet(StringComparer.Ordinal);

        if (!rejected.Any(c => document.Contains(c, StringComparison.Ordinal)))
        {
            return null;
        }

        var namespaces = ReadNamespaces(document);
        var contexts = ReadContexts(document);
        var found = new SortedSet<string>(StringComparer.Ordinal);

        foreach (Match match in Fact.Matches(document))
        {
            var attrs = ReadAttributes(match.Groups["attrs"].Value);

            if (!attrs.TryGetValue("name", out var name))
            {
                continue;
            }

            var colon = name.IndexOf(':', StringComparison.Ordinal);

            if (colon < 0)
            {
                continue;
            }

            if (rejected.Contains(name[(colon + 1)..])
                && namespaces.TryGetValue(name[..colon], out var uri)
                && uri.StartsWith(UsGaapNamespacePrefix, StringComparison.Ordinal)
                && attrs.TryGetValue("contextRef", out var contextRef)
                && contexts.TryGetValue(contextRef, out var context)
                && context.Instant is not null
                && context.Dimension is null)
            {
                found.Add(name[(colon + 1)..]);
            }
        }

        return found.Count == 0 ? null : found.Min;
    }

    private static TotalDebtV2Reading Calculate(string document, TotalDebtReading v1)
    {
        var namespaces = ReadNamespaces(document);
        var contexts = ReadContexts(document);
        var units = ReadUnits(document);
        var components = new List<TotalDebtFact>();
        var extension = false;
        var unusable = false;

        foreach (Match match in Fact.Matches(document))
        {
            var attrs = ReadAttributes(match.Groups["attrs"].Value);

            if (!attrs.TryGetValue("name", out var name))
            {
                continue;
            }

            var colon = name.IndexOf(':', StringComparison.Ordinal);
            var prefix = colon < 0 ? string.Empty : name[..colon];
            var local = colon < 0 ? name : name[(colon + 1)..];

            if (local is not (CurrentComponent or NoncurrentComponent))
            {
                continue;
            }

            // The standard concept is a namespace and a name. The same name elsewhere is not it.
            if (!namespaces.TryGetValue(prefix, out var uri)
                || !uri.StartsWith(UsGaapNamespacePrefix, StringComparison.Ordinal))
            {
                extension = true;

                continue;
            }

            if (!attrs.TryGetValue("contextRef", out var contextRef)
                || !contexts.TryGetValue(contextRef, out var context)
                || context.Instant is not { } asOf
                || !attrs.TryGetValue("unitRef", out var unitRef)
                || !units.TryGetValue(unitRef, out var currency))
            {
                unusable = true;

                continue;
            }

            var raw = Tag.Replace(match.Groups["value"].Value, string.Empty).Trim();

            if (!TryComponentValue(raw, attrs, out var amount))
            {
                unusable = true;

                continue;
            }

            components.Add(new TotalDebtFact(
                amount, local, asOf, currency,
                context.Dimension is null ? DebtFactScope.ConsolidatedEntity : DebtFactScope.Dimensioned,
                context.Dimension, context.Member, raw));
        }

        var ordered = components
            .OrderBy(fact => fact.AsOfDate)
            .ThenBy(fact => fact.Concept, StringComparer.Ordinal)
            .ThenBy(fact => fact.Member ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(fact => fact.Amount)
            .ToList();

        var consolidated = ordered.Where(fact => fact.Scope == DebtFactScope.ConsolidatedEntity).ToList();

        if (consolidated.Count == 0)
        {
            if (ordered.Count > 0)
            {
                return ordered.All(fact => IsInstrumentAxis(fact.Dimension))
                    || v1.Outcome == TotalDebtOutcome.DimensionedOnly
                    ? Refuse(TotalDebtRefusal.DebtInstrumentDimensionOnly,
                        "every component fact is dimensioned; a component of the capital structure is not the issuer balance", v1)
                    : Refuse(TotalDebtRefusal.WrongEntityScope,
                        "every component fact is dimensioned on a non-instrument axis", v1);
            }

            return v1.Outcome == TotalDebtOutcome.DimensionedOnly
                ? Refuse(TotalDebtRefusal.DebtInstrumentDimensionOnly, v1.Reason!, v1)
                : extension
                    ? Refuse(TotalDebtRefusal.IssuerExtensionUnmapped,
                        "a component name appears only on an issuer namespace, which is not the standard concept", v1)
                    : unusable
                        ? Refuse(TotalDebtRefusal.OtherExplicitReason,
                            "every component fact had an unresolvable context, unit or value", v1)
                        : NothingEquivalent(document, v1);
        }

        // The latest instant that carries both components. A component is never paired across
        // instants, so a current balance from one date cannot meet a noncurrent one from another.
        var instants = consolidated.Select(fact => fact.AsOfDate).Distinct().OrderByDescending(d => d);

        foreach (var instant in instants)
        {
            var current = consolidated.Where(f => f.AsOfDate == instant && f.Concept == CurrentComponent).ToList();
            var noncurrent = consolidated.Where(f => f.AsOfDate == instant && f.Concept == NoncurrentComponent).ToList();

            if (current.Count == 0 || noncurrent.Count == 0)
            {
                continue;
            }

            if (current.Select(f => (f.Amount, f.Currency)).Distinct().Count() > 1
                || noncurrent.Select(f => (f.Amount, f.Currency)).Distinct().Count() > 1)
            {
                return Refuse(TotalDebtRefusal.ConflictingDebtFacts,
                    "a component is reported twice on one instant with different amounts or currencies", v1);
            }

            if (!string.Equals(current[0].Currency, noncurrent[0].Currency, StringComparison.Ordinal))
            {
                return Refuse(TotalDebtRefusal.CurrencyMismatch,
                    "the components are in different currencies, and nothing is converted", v1);
            }

            var sum = current[0].Amount + noncurrent[0].Amount;

            if (sum <= 0m)
            {
                return Refuse(TotalDebtRefusal.OtherExplicitReason,
                    "both components are zero; a calculated zero would manufacture a passing ratio", v1);
            }

            var value = new TotalDebtFact(
                sum, CalculatedConcept, instant, current[0].Currency, DebtFactScope.ConsolidatedEntity, null, null,
                current[0].RawValue + " + " + noncurrent[0].RawValue);

            return new TotalDebtV2Reading(
                TotalDebtProvenance.CalculatedTotalDebtFromComponents, value, [current[0], noncurrent[0]],
                TotalDebtRefusal.None, null, v1);
        }

        var concepts = consolidated.Select(f => f.Concept).Distinct(StringComparer.Ordinal).Count();

        return concepts == 2
            ? Refuse(TotalDebtRefusal.ContextMismatch,
                "both components appear, but never on a common instant", v1)
            : Refuse(TotalDebtRefusal.ComponentSetIncomplete,
                "only " + consolidated[0].Concept + " is reported; one component is not the total", v1);
    }

    private static TotalDebtV2Reading Refuse(TotalDebtRefusal refusal, string reason, TotalDebtReading v1) =>
        new(TotalDebtProvenance.None, null, Array.Empty<TotalDebtFact>(), refusal, reason, v1);

    private static bool IsInstrumentAxis(string? dimension)
    {
        if (dimension is null)
        {
            return false;
        }

        var local = dimension[(dimension.LastIndexOf(':') + 1)..];

        return InstrumentAxes.Contains(local, StringComparer.Ordinal);
    }

    private sealed record ContextInfo(DateOnly? Instant, string? Dimension, string? Member);

    private static Dictionary<string, string> ReadNamespaces(string document)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match match in Namespace.Matches(document))
        {
            map.TryAdd(match.Groups["prefix"].Value, match.Groups["uri"].Value);
        }

        return map;
    }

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

            // Any member, explicit or typed, makes the context something other than the issuer.
            var explicitMember = ExplicitMember.Match(body);
            var typedMember = TypedMember.Match(body);

            contexts[match.Groups["id"].Value] = explicitMember.Success
                ? new ContextInfo(instant, explicitMember.Groups["dim"].Value, explicitMember.Groups["mem"].Value.Trim())
                : typedMember.Success
                    ? new ContextInfo(instant, typedMember.Groups["dim"].Value, "typed")
                    : new ContextInfo(instant, null, null);
        }

        return contexts;
    }

    private static Dictionary<string, string> ReadUnits(string document)
    {
        var units = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match match in Unit.Matches(document))
        {
            var body = match.Groups["body"].Value;

            if (Divide.IsMatch(body) || AnyMeasure.Matches(body).Count != 1)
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
    /// A component's written value with scale and sign applied.
    /// </summary>
    /// <remarks>
    /// Unlike a total, a component may legitimately be zero - a filer with no current maturities tags
    /// the current line as a dash - so the inline-XBRL zero formats are read as zero. A negative
    /// component is refused and never made positive. Only the sum is required to be positive.
    /// </remarks>
    private static bool TryComponentValue(string raw, Dictionary<string, string> attrs, out decimal amount)
    {
        amount = 0m;

        var format = attrs.TryGetValue("format", out var f) ? f : string.Empty;

        if (format.EndsWith(":fixed-zero", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith(":zerodash", StringComparison.OrdinalIgnoreCase)
            || format.EndsWith(":numdash", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var cleaned = raw.Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (cleaned.Length == 0
            || cleaned.Any(c => c is not (>= '0' and <= '9') and not '.')
            || !decimal.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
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

        if (attrs.TryGetValue("sign", out var sign) && sign == "-" && value != 0m)
        {
            return false;
        }

        amount = value;

        return true;
    }
}
