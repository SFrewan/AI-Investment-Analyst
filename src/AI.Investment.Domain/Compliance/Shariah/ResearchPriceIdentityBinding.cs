using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>
/// Whether a research company's price series is identified well enough to be used.
/// </summary>
/// <remarks>
/// <see cref="CandidateUnbound"/> is the zero value. A member nobody evaluated is not bound, and a
/// deserialiser producing a default never produces a usable binding.
/// </remarks>
public enum ResearchPriceIdentityStatus
{
    /// <summary>Not evaluated, or evaluated and not bound. The zero value.</summary>
    CandidateUnbound = 0,

    /// <summary>Bound for the whole interval the evidence covers.</summary>
    Bound = 1,

    /// <summary>Bound, but only within a narrower interval than the research window.</summary>
    BoundWithTemporalLimit = 2,

    /// <summary>No issuer-stated identifier of sufficient authority is held.</summary>
    MissingIssuerIdentifier = 3,

    /// <summary>An identifier is held and no vendor price series resolves under it.</summary>
    MissingPriceSeries = 4,

    /// <summary>
    /// A series exists under a symbol that looks right, and no held evidence attaches that series
    /// to this issuer's security. The common refusal, and the honest one.
    /// </summary>
    VendorMappingUnproven = 5,

    /// <summary>The issuer has more than one class and the evidence does not say which this is.</summary>
    ClassAmbiguous = 6,

    /// <summary>More than one security is a plausible target and nothing settles it.</summary>
    MultipleSecurityCandidates = 7,

    /// <summary>The exchange the filing states and the exchange the venue evidence states disagree.</summary>
    ExchangeMismatch = 8,

    /// <summary>The binding holds for some of the window and the rest is unevidenced.</summary>
    HistoricalValidityGap = 9,

    /// <summary>Two held sources disagree about the identity.</summary>
    ConflictingEvidence = 10,

    /// <summary>The instrument is a structure this research path does not handle.</summary>
    UnsupportedInstrumentStructure = 11,

    /// <summary>A stated reason none of the above describes.</summary>
    OtherExplicitReason = 12,
}

/// <summary>
/// How well a binding's temporal validity is established, which is separate from whether it is
/// correct.
/// </summary>
/// <remarks>
/// <para>
/// <strong>SHAR-DATA-1B-I §11 requires these kept apart.</strong> "This series belongs to this
/// security" and "that was knowable at the cutoff" are different claims, and a research screen
/// that silently used the second where it only had the first would be using a 2026 fact to decide
/// a 2022 question.
/// </para>
/// </remarks>
public enum ResearchIdentityTemporalClass
{
    /// <summary>Not established. The zero value.</summary>
    HistoricalValidityUnproven = 0,

    /// <summary>Valid at the date, and the evidence for it was knowable by then.</summary>
    HistoricallyValidAndPitKnowable = 1,

    /// <summary>Valid at the date, established only by evidence published later.</summary>
    HistoricallyValidRetrospectiveOnly = 2,
}

/// <summary>
/// An explicit, evidence-backed decision that a research company's equity is priced by a named
/// vendor series over a stated interval.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This object is the join authority. A ticker never is.</strong> The repository's own
/// contracts say so - <c>SecurityIdentifierKind.Ticker</c> is "recycled between issuers, and never
/// a key", and <c>FeatureSubjectScope.Security</c> is "never keyed by ticker". Downstream work
/// consumes <see cref="Digest"/>, not a symbol string, so a calculation cannot reconstruct
/// identity by comparing tickers at runtime.
/// </para>
/// <para>
/// <strong>A symbol that matches is not a symbol that is proven.</strong> The sealed identity
/// evidence records why: the vendor back-fills a full history under the issuer's <em>current</em>
/// key, so a series under <c>LGMK.US</c> carries bars from 2021 although the security traded as
/// <c>NXTD</c> until 2022-03-01. A vendor-series assertion bounded by the series extent is true;
/// a ticker assertion bounded by it would be false. <see cref="ResearchPriceIdentityStatus.VendorMappingUnproven"/>
/// exists for exactly that gap and is a legitimate outcome, not a failure to try hard enough.
/// </para>
/// </remarks>
public sealed class ResearchPriceIdentityBinding
{
    /// <summary>The algorithm identity, changed when the binding rules change meaning.</summary>
    public const string BindingMethod = "research-price-identity@1";

    private ResearchPriceIdentityBinding(
        string companyReference,
        string? securityReference,
        string? vendorSymbol,
        string? issuerStatedTicker,
        string? exchange,
        string? classTitle,
        DateOnly? validFrom,
        DateOnly? validTo,
        ResearchPriceIdentityStatus status,
        ResearchIdentityTemporalClass temporalClass,
        IReadOnlyList<string> evidence,
        string reason)
    {
        CompanyReference = companyReference;
        SecurityReference = securityReference;
        VendorSymbol = vendorSymbol;
        IssuerStatedTicker = issuerStatedTicker;
        Exchange = exchange;
        ClassTitle = classTitle;
        ValidFrom = validFrom;
        ValidTo = validTo;
        Status = status;
        TemporalClass = temporalClass;
        Evidence = evidence;
        Reason = reason;
    }

    /// <summary>
    /// The filer this security belongs to, as its SEC identifier value.
    /// </summary>
    /// <remarks>
    /// Named a reference rather than a CIK deliberately. A CIK identifies a Company and never a
    /// Security, and one filer may issue several - so a binding, which is per-security, must not
    /// look like it carries company identity. The architecture rule that enforces this is
    /// <c>CompanyIdentityRuleTests</c>, and it caught this type when the property was called Cik.
    /// </remarks>
    public string CompanyReference { get; }

    /// <summary>The security this binds to, where one is established.</summary>
    public string? SecurityReference { get; }

    /// <summary>The vendor price-series key, where a bound one is established.</summary>
    public string? VendorSymbol { get; }

    /// <summary>The issuer's own stated trading symbol. Evidence, never the key.</summary>
    public string? IssuerStatedTicker { get; }

    public string? Exchange { get; }

    public string? ClassTitle { get; }

    public DateOnly? ValidFrom { get; }

    public DateOnly? ValidTo { get; }

    public ResearchPriceIdentityStatus Status { get; }

    public ResearchIdentityTemporalClass TemporalClass { get; }

    /// <summary>The evidence references this decision rests on, canonically ordered.</summary>
    public IReadOnlyList<string> Evidence { get; }

    /// <summary>Why, in words, stated for every outcome including the bound ones.</summary>
    public string Reason { get; }

    /// <summary>Whether a price series may be read for this member at all.</summary>
    public bool IsBound =>
        Status is ResearchPriceIdentityStatus.Bound or ResearchPriceIdentityStatus.BoundWithTemporalLimit;

    /// <summary>
    /// Whether this binding may be used at a research cutoff.
    /// </summary>
    /// <remarks>
    /// Requires the binding to be bound, the cutoff to fall inside the evidenced interval, and the
    /// temporal class to be point-in-time knowable. Retrospective-only identity is deliberately
    /// refused here rather than quietly admitted.
    /// </remarks>
    public bool UsableAt(DateOnly cutoff) =>
        IsBound
        && TemporalClass == ResearchIdentityTemporalClass.HistoricallyValidAndPitKnowable
        && (ValidFrom is not { } from || cutoff >= from)
        && (ValidTo is not { } to || cutoff <= to);

    /// <summary>A bound decision. Every argument that makes it usable is required.</summary>
    public static ResearchPriceIdentityBinding Create(
        string companyReference,
        string? securityReference,
        string? vendorSymbol,
        string? issuerStatedTicker,
        string? exchange,
        string? classTitle,
        DateOnly? validFrom,
        DateOnly? validTo,
        ResearchPriceIdentityStatus status,
        ResearchIdentityTemporalClass temporalClass,
        IReadOnlyList<string> evidence,
        string reason)
    {
        if (!Enum.IsDefined(status))
        {
            throw new DomainValidationException(nameof(status), $"'{status}' is not a binding status.");
        }

        if (!Enum.IsDefined(temporalClass))
        {
            throw new DomainValidationException(nameof(temporalClass), $"'{temporalClass}' is not a temporal class.");
        }

        var bound = status is ResearchPriceIdentityStatus.Bound
            or ResearchPriceIdentityStatus.BoundWithTemporalLimit;

        var ordered = (evidence ?? Array.Empty<string>())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToList();

        if (bound)
        {
            if (string.IsNullOrWhiteSpace(securityReference))
            {
                throw new DomainRuleViolationException(
                    "ResearchPriceIdentity.BoundWithoutSecurity",
                    "A bound decision must name the security it binds. A company is not a security: "
                    + "one issuer may register several classes, and binding at company level would "
                    + "silently pick one.");
            }

            if (string.IsNullOrWhiteSpace(vendorSymbol))
            {
                throw new DomainRuleViolationException(
                    "ResearchPriceIdentity.BoundWithoutVendorSeries",
                    "A bound decision must name the vendor series it binds to. Without one there is "
                    + "nothing to read a price from.");
            }

            if (ordered.Count == 0)
            {
                throw new DomainRuleViolationException(
                    "ResearchPriceIdentity.BoundWithoutEvidence",
                    "A bound decision must cite the evidence it rests on. A binding nobody can "
                    + "follow back to a source is indistinguishable from a guess.");
            }

            if (status == ResearchPriceIdentityStatus.BoundWithTemporalLimit && validTo is null && validFrom is null)
            {
                throw new DomainRuleViolationException(
                    "ResearchPriceIdentity.TemporalLimitWithoutInterval",
                    "A binding limited in time must state the interval that limits it.");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(vendorSymbol))
            {
                throw new DomainRuleViolationException(
                    "ResearchPriceIdentity.UnboundNamesVendorSeries",
                    $"A {status} decision may not name a vendor series. A refused binding that still "
                    + "carries a symbol is one query away from being used as though it were bound.");
            }
        }

        if (validFrom is { } f && validTo is { } t && t < f)
        {
            throw new DomainValidationException(nameof(validTo), "must not precede ValidFrom.");
        }

        return new ResearchPriceIdentityBinding(
            ShariahInterpretationQuestion.Text(companyReference, nameof(companyReference)),
            Trimmed(securityReference),
            Trimmed(vendorSymbol),
            Trimmed(issuerStatedTicker),
            Trimmed(exchange),
            Trimmed(classTitle),
            validFrom,
            validTo,
            status,
            temporalClass,
            ordered,
            ShariahInterpretationQuestion.Text(reason, nameof(reason)));
    }

    /// <summary>A refusal, which never carries a vendor series.</summary>
    public static ResearchPriceIdentityBinding Refuse(
        string companyReference,
        ResearchPriceIdentityStatus status,
        string reason,
        string? issuerStatedTicker = null,
        IReadOnlyList<string>? evidence = null)
        => Create(
            companyReference, securityReference: null, vendorSymbol: null, issuerStatedTicker,
            exchange: null, classTitle: null, validFrom: null, validTo: null,
            status, ResearchIdentityTemporalClass.HistoricalValidityUnproven,
            evidence ?? Array.Empty<string>(), reason);

    /// <summary>The semantic identity of this decision.</summary>
    public string Digest() => SemanticDigest.Of("shar-data-1b-i-binding@1", Canonical());

    private List<string> Canonical()
    {
        var lines = new List<string>
        {
            $"cik={CompanyReference}",
            $"security={SecurityReference ?? "-"}",
            $"vendorSymbol={VendorSymbol ?? "-"}",
            $"ticker={IssuerStatedTicker ?? "-"}",
            $"exchange={Exchange ?? "-"}",
            $"class={ClassTitle ?? "-"}",
            $"validFrom={Day(ValidFrom)}",
            $"validTo={Day(ValidTo)}",
            $"status={Status}",
            $"temporal={TemporalClass}",
            $"method={BindingMethod}",
            $"reason={Reason}",
        };

        lines.AddRange(Evidence.Select(item => $"evidence={item}"));

        return lines;
    }

    private static string Day(DateOnly? value) =>
        value is { } day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-";

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public override string ToString() => $"{CompanyReference} {Status} ({VendorSymbol ?? "no series"})";
}

/// <summary>
/// The whole binding decision for a research population, and its identity.
/// </summary>
public sealed class ResearchPriceIdentityBindingSet
{
    private ResearchPriceIdentityBindingSet(IReadOnlyList<ResearchPriceIdentityBinding> bindings)
        => Bindings = bindings;

    /// <summary>Every decision, canonically ordered by CIK.</summary>
    public IReadOnlyList<ResearchPriceIdentityBinding> Bindings { get; }

    /// <summary>The members whose price series may be read.</summary>
    public IReadOnlyList<ResearchPriceIdentityBinding> Bound =>
        Bindings.Where(binding => binding.IsBound).ToList();

    public static ResearchPriceIdentityBindingSet Create(IReadOnlyList<ResearchPriceIdentityBinding> bindings)
    {
        var ordered = (bindings ?? Array.Empty<ResearchPriceIdentityBinding>())
            .OrderBy(binding => binding.CompanyReference, StringComparer.Ordinal)
            .ThenBy(binding => binding.VendorSymbol ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var duplicate = ordered
            .GroupBy(binding => binding.CompanyReference, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count(binding => binding.IsBound) > 1
                && group.Select(binding => binding.VendorSymbol).Distinct(StringComparer.Ordinal).Count() == 1);

        if (duplicate is not null)
        {
            throw new DomainRuleViolationException(
                "ResearchPriceIdentity.DuplicateBinding",
                $"{duplicate.Key} holds more than one bound decision for the same series.");
        }

        return new ResearchPriceIdentityBindingSet(ordered);
    }

    /// <summary>The identity of the rules, independent of what they were run over.</summary>
    public static string DefinitionDigest() => SemanticDigest.Of(
        "shar-data-1b-i-binding-definition@1",
        new List<string>
        {
            $"method={ResearchPriceIdentityBinding.BindingMethod}",
            "tickerIsEvidenceNotKey=True",
            "nameMatchingIsNotAuthority=True",
            "vendorSeriesRequiresIdentifierAssertion=True",
            "companyDoesNotImplyExactlyOneSecurity=True",
            "retrospectiveIdentityIsNotPointInTime=True",
        });

    /// <summary>The identity of this particular set of decisions.</summary>
    public string ResultDigest() => SemanticDigest.Of(
        "shar-data-1b-i-binding-result@1",
        Bindings.Select(binding => $"{binding.CompanyReference}={binding.Digest()}").ToList());

    /// <summary>How many members fell in each status, canonically ordered.</summary>
    public IReadOnlyList<KeyValuePair<ResearchPriceIdentityStatus, int>> Census() => Bindings
        .GroupBy(binding => binding.Status)
        .OrderBy(group => group.Key)
        .Select(group => new KeyValuePair<ResearchPriceIdentityStatus, int>(group.Key, group.Count()))
        .ToList();
}
