using System.Globalization;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Compliance.Shariah;

/// <summary>Which stable security identifier scheme a value belongs to.</summary>
public enum StableIdentifierScheme
{
    /// <summary>Not stated. The zero value, and refusing.</summary>
    Unstated = 0,

    /// <summary>A nine-character CUSIP.</summary>
    Cusip = 1,

    /// <summary>A twelve-character ISO 6166 ISIN.</summary>
    Isin = 2,
}

/// <summary>
/// Why a candidate identifier occurrence is or is not usable for cross-source binding.
/// </summary>
/// <remarks>
/// <see cref="InsufficientContext"/> is the zero value. An occurrence nobody scoped is not usable,
/// which is the correct default: a nine-character token in a filing is not evidence about anything
/// until something says what instrument it belongs to.
/// </remarks>
public enum StableIdentifierEvidenceStatus
{
    /// <summary>Found, and nothing establishes what instrument it names. The zero value.</summary>
    InsufficientContext = 0,

    /// <summary>Validated, scoped to the issuer's common equity, and usable.</summary>
    ValidatedSecurityIdentifier = 1,

    /// <summary>The value fails its own scheme's validation.</summary>
    MalformedIdentifier = 2,

    /// <summary>Scoped to the issuer rather than to a security.</summary>
    IssuerScopeOnly = 3,

    /// <summary>Scoped to an instrument that is not the common equity - a note, preferred, warrant.</summary>
    WrongInstrumentType = 4,

    /// <summary>More than one class is in scope and nothing says which.</summary>
    ClassAmbiguous = 5,

    /// <summary>Usable as a value, with no evidence of when it was valid.</summary>
    HistoricalValidityUnproven = 6,

    /// <summary>Two held sources state different identifiers for the same security.</summary>
    ConflictingIdentifiers = 7,

    /// <summary>The filing refers to an identifier without stating its value.</summary>
    ValueNotStated = 8,

    /// <summary>A stated reason none of the above describes.</summary>
    OtherExplicitReason = 9,
}

/// <summary>
/// A validated stable security identifier.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Validation is arithmetic, not pattern matching.</strong> Both schemes carry a check
/// digit, and both are verified here rather than assumed from shape - a nine-character token that
/// looks like a CUSIP but fails its checksum is a transcription error, and binding a price series
/// on one would be worse than not binding at all.
/// </para>
/// <para>
/// <strong>Nothing here is repaired.</strong> A malformed value is refused. A masked or partial
/// value is refused. There is no nearest-valid-identifier behaviour, because the whole purpose of
/// a stable identifier is that it either matches exactly or does not.
/// </para>
/// </remarks>
public sealed class StableSecurityIdentifier
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ*@#";

    private StableSecurityIdentifier(StableIdentifierScheme scheme, string value)
    {
        Scheme = scheme;
        Value = value;
    }

    public StableIdentifierScheme Scheme { get; }

    /// <summary>The normalised value: upper case, no separators.</summary>
    public string Value { get; }

    /// <summary>Whether a candidate is a valid identifier of the named scheme.</summary>
    public static bool TryCreate(
        StableIdentifierScheme scheme, string? candidate, out StableSecurityIdentifier? identifier)
    {
        identifier = null;

        if (string.IsNullOrWhiteSpace(candidate) || !Enum.IsDefined(scheme)
            || scheme == StableIdentifierScheme.Unstated)
        {
            return false;
        }

        // Filings write CUSIPs as 47733C-20-7 and ISINs unseparated. Hyphens and spaces are
        // presentation; anything else is not a separator and the value is refused rather than
        // cleaned up.
        var normalised = candidate.Trim().ToUpperInvariant().Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        var valid = scheme switch
        {
            StableIdentifierScheme.Cusip => IsValidCusip(normalised),
            StableIdentifierScheme.Isin => IsValidIsin(normalised),
            _ => false,
        };

        if (!valid)
        {
            return false;
        }

        identifier = new StableSecurityIdentifier(scheme, normalised);

        return true;
    }

    /// <summary>
    /// A nine-character CUSIP whose ninth character is the modulus-10 double-add-double check digit.
    /// </summary>
    public static bool IsValidCusip(string value)
    {
        if (value.Length != 9 || !value.All(c => Alphabet.Contains(c, StringComparison.Ordinal)))
        {
            return false;
        }

        var sum = 0;

        for (var i = 0; i < 8; i++)
        {
            var v = Alphabet.IndexOf(value[i], StringComparison.Ordinal);

            if (i % 2 == 1)
            {
                v *= 2;
            }

            sum += (v / 10) + (v % 10);
        }

        return (10 - (sum % 10)) % 10 == value[8] - '0';
    }

    /// <summary>
    /// A twelve-character ISIN: two letters, nine alphanumerics, and a Luhn check digit computed
    /// over the letter-expanded body.
    /// </summary>
    public static bool IsValidIsin(string value)
    {
        if (value.Length != 12
            || !char.IsAsciiLetterUpper(value[0]) || !char.IsAsciiLetterUpper(value[1])
            || !value.Take(11).All(char.IsAsciiLetterOrDigit)
            || !char.IsAsciiDigit(value[11]))
        {
            return false;
        }

        var expanded = string.Concat(value[..11].Select(c =>
            char.IsAsciiDigit(c)
                ? c.ToString()
                : (c - 'A' + 10).ToString(CultureInfo.InvariantCulture)));

        var sum = 0;
        var doubling = true;

        for (var i = expanded.Length - 1; i >= 0; i--)
        {
            var digit = expanded[i] - '0';

            if (doubling)
            {
                digit *= 2;

                if (digit > 9)
                {
                    digit -= 9;
                }
            }

            doubling = !doubling;
            sum += digit;
        }

        return (10 - (sum % 10)) % 10 == value[11] - '0';
    }

    /// <summary>
    /// The US ISIN that carries this CUSIP as its national number, or null when this is not a
    /// CUSIP or the result would not validate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A US ISIN is the country prefix <c>US</c>, the nine-character CUSIP, and a check digit over
    /// the whole. The relationship is computed here and the result is validated by the same
    /// routine any other ISIN goes through, so the derivation cannot produce a value the validator
    /// would reject.
    /// </para>
    /// <para>
    /// This is what makes a filing-stated CUSIP usable against a provider corpus that publishes
    /// only ISINs - and it is the only bridge between the two, which is why it is computed rather
    /// than assumed.
    /// </para>
    /// </remarks>
    public StableSecurityIdentifier? ToUnitedStatesIsin()
    {
        if (Scheme != StableIdentifierScheme.Cusip)
        {
            return null;
        }

        var body = "US" + Value;

        for (var check = 0; check <= 9; check++)
        {
            var candidate = body + check.ToString(CultureInfo.InvariantCulture);

            if (IsValidIsin(candidate))
            {
                return new StableSecurityIdentifier(StableIdentifierScheme.Isin, candidate);
            }
        }

        return null;
    }

    /// <summary>The CUSIP a US ISIN carries, or null when this is not a US ISIN.</summary>
    public StableSecurityIdentifier? ToCusip()
    {
        if (Scheme != StableIdentifierScheme.Isin
            || !Value.StartsWith("US", StringComparison.Ordinal))
        {
            return null;
        }

        var body = Value.Substring(2, 9);

        return IsValidCusip(body) ? new StableSecurityIdentifier(StableIdentifierScheme.Cusip, body) : null;
    }

    public override string ToString() => $"{Scheme}:{Value}";
}

/// <summary>
/// One provider reference row, reduced to the fields the corpus actually carries.
/// </summary>
/// <remarks>
/// Deliberately not a full instrument model. The provider payload was measured in SHAR-DATA-1B-V
/// and carries Code, Name, Country, Exchange, Currency, Type and Isin - and no CIK, CUSIP, class
/// title or listing date. Modelling fields the payload does not have would invite code that
/// assumes them.
/// </remarks>
public sealed record ProviderInstrumentRow(
    string Code, string Name, string Exchange, string Currency, string Type, string? Isin,
    ProviderCorpusSource Source = ProviderCorpusSource.Active);

/// <summary>Which provider reference corpus a row came from.</summary>
/// <remarks>
/// Kept on every row because section 5 forbids concatenating the two lists and silently
/// de-duplicating them. An instrument present in both is a fact worth reporting - a relisting, a
/// provider duplicate or a security transition - and collapsing them would hide it.
/// </remarks>
public enum ProviderCorpusSource
{
    /// <summary>The present-tense listed-instrument list.</summary>
    Active = 0,

    /// <summary>The inactive or delisted instrument list.</summary>
    Delisted = 1,
}

/// <summary>
/// The outcome of looking a stable identifier up in the provider corpus.
/// </summary>
public enum StableIdentifierMatchOutcome
{
    /// <summary>Nothing was looked up. The zero value.</summary>
    NotAttempted = 0,

    /// <summary>Exactly one provider row carries this identifier.</summary>
    SingleRow = 1,

    /// <summary>No provider row carries it.</summary>
    NoRow = 2,

    /// <summary>More than one row carries it, and nothing independently settles which.</summary>
    MultipleRows = 3,
}

/// <summary>
/// Finds provider instrument rows by stable identifier, and by nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This type exists to make circular proof impossible by construction.</strong>
/// SHAR-DATA-1B-V failed because the provider's ISIN could only be reached by looking a row up
/// under the very symbol the binding was trying to prove. The lookup here accepts a
/// <see cref="StableSecurityIdentifier"/> and a corpus, and nothing else - there is no parameter a
/// caller could pass a ticker or a name in, so the non-circularity is a property of the signature
/// rather than of the caller's discipline.
/// </para>
/// <para>
/// <strong>Multiple rows are never resolved by picking one.</strong> The measured corpus has 32
/// ISINs carried by more than one row - in one case a warrant and its common share an identifier -
/// so first-row selection would silently bind the wrong instrument. The outcome is reported and
/// the caller must refuse or disambiguate on independent evidence.
/// </para>
/// </remarks>
public sealed class ProviderInstrumentIndex
{
    private readonly Dictionary<string, List<ProviderInstrumentRow>> _byIsin;

    private ProviderInstrumentIndex(Dictionary<string, List<ProviderInstrumentRow>> byIsin)
        => _byIsin = byIsin;

    /// <summary>How many rows the corpus held.</summary>
    public int Rows { get; private init; }

    /// <summary>How many carried a syntactically valid ISIN.</summary>
    public int RowsWithValidIsin { get; private init; }

    /// <summary>How many distinct valid ISINs the corpus carries.</summary>
    public int UniqueIsins => _byIsin.Count;

    /// <summary>How many of those are carried by more than one row.</summary>
    public int DuplicateIsins => _byIsin.Count(entry => entry.Value.Count > 1);

    /// <summary>Built once, from the whole corpus. Never per candidate.</summary>
    public static ProviderInstrumentIndex Build(IReadOnlyList<ProviderInstrumentRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var index = new Dictionary<string, List<ProviderInstrumentRow>>(StringComparer.Ordinal);
        var valid = 0;

        foreach (var row in rows)
        {
            if (!StableSecurityIdentifier.TryCreate(StableIdentifierScheme.Isin, row.Isin, out var isin))
            {
                continue;
            }

            valid++;

            if (!index.TryGetValue(isin!.Value, out var bucket))
            {
                index[isin.Value] = bucket = new List<ProviderInstrumentRow>();
            }

            bucket.Add(row);
        }

        foreach (var bucket in index.Values)
        {
            bucket.Sort((a, b) => string.CompareOrdinal(a.Code, b.Code));
        }

        return new ProviderInstrumentIndex(index) { Rows = rows.Count, RowsWithValidIsin = valid };
    }

    /// <summary>
    /// The rows carrying this identifier. A CUSIP is bridged to its US ISIN first.
    /// </summary>
    public StableIdentifierMatchOutcome Find(
        StableSecurityIdentifier identifier, out IReadOnlyList<ProviderInstrumentRow> rows)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        var isin = identifier.Scheme == StableIdentifierScheme.Cusip
            ? identifier.ToUnitedStatesIsin()
            : identifier;

        if (isin is null || !_byIsin.TryGetValue(isin.Value, out var bucket))
        {
            rows = Array.Empty<ProviderInstrumentRow>();

            return StableIdentifierMatchOutcome.NoRow;
        }

        rows = bucket;

        return bucket.Count == 1
            ? StableIdentifierMatchOutcome.SingleRow
            : StableIdentifierMatchOutcome.MultipleRows;
    }

    /// <summary>The identity of the index, so two environments can be shown to hold one corpus.</summary>
    public string Digest() => SemanticDigest.Of(
        "shar-data-1b-s-provider-isin-index@1",
        _byIsin
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}={string.Join(',', entry.Value.Select(row => row.Code))}")
            .ToList());
}

/// <summary>
/// A candidate stable identifier found in an issuer filing, with the scope that decides whether it
/// may be used.
/// </summary>
/// <remarks>
/// <strong>Scope is the whole point.</strong> Both of the research members whose filings mention a
/// CUSIP failed on scope rather than on format: one names a CUSIP only for Series A Preferred
/// Stock, and the other states that its common stock's CUSIP "remained unchanged" without ever
/// giving the value. Neither is a defect in extraction; both are correct refusals, and a model
/// without a scope field would have recorded them as finds.
/// </remarks>
public sealed class SecurityStableIdentifierEvidence
{
    private SecurityStableIdentifierEvidence(
        string companyReference,
        StableSecurityIdentifier? identifier,
        StableIdentifierEvidenceStatus status,
        string instrumentScope,
        string sourceDocumentDigest,
        string reason)
    {
        CompanyReference = companyReference;
        Identifier = identifier;
        Status = status;
        InstrumentScope = instrumentScope;
        SourceDocumentDigest = sourceDocumentDigest;
        Reason = reason;
    }

    public string CompanyReference { get; }

    /// <summary>The validated identifier, or null for every refusing status.</summary>
    public StableSecurityIdentifier? Identifier { get; }

    public StableIdentifierEvidenceStatus Status { get; }

    /// <summary>What instrument the filing says the identifier names.</summary>
    public string InstrumentScope { get; }

    public string SourceDocumentDigest { get; }

    public string Reason { get; }

    /// <summary>Whether this evidence may be used to look up a provider row.</summary>
    public bool IsUsable =>
        Status == StableIdentifierEvidenceStatus.ValidatedSecurityIdentifier && Identifier is not null;

    public static SecurityStableIdentifierEvidence Create(
        string companyReference,
        StableSecurityIdentifier? identifier,
        StableIdentifierEvidenceStatus status,
        string instrumentScope,
        string sourceDocumentDigest,
        string reason)
    {
        if (!Enum.IsDefined(status))
        {
            throw new DomainValidationException(nameof(status), $"'{status}' is not an evidence status.");
        }

        if (status == StableIdentifierEvidenceStatus.ValidatedSecurityIdentifier && identifier is null)
        {
            throw new DomainRuleViolationException(
                "StableIdentifier.ValidatedWithoutValue",
                "Evidence recorded as validated must carry the identifier. A filing that refers to "
                + "an identifier without stating it is ValueNotStated, which is a different thing.");
        }

        if (status != StableIdentifierEvidenceStatus.ValidatedSecurityIdentifier && identifier is not null)
        {
            throw new DomainRuleViolationException(
                "StableIdentifier.RefusedEvidenceCarriesValue",
                $"A {status} occurrence may not carry an identifier. A refused value that is still "
                + "present is one query away from being used.");
        }

        return new SecurityStableIdentifierEvidence(
            ShariahInterpretationQuestion.Text(companyReference, nameof(companyReference)),
            identifier,
            status,
            ShariahInterpretationQuestion.Text(instrumentScope, nameof(instrumentScope)),
            ShariahInterpretationQuestion.Digest64(sourceDocumentDigest, nameof(sourceDocumentDigest)),
            ShariahInterpretationQuestion.Text(reason, nameof(reason)));
    }

    public override string ToString() => $"{CompanyReference} {Status} ({InstrumentScope})";
}
