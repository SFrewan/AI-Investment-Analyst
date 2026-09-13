using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AI.Investment.Domain.Evidence;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Observations;

namespace AI.Investment.Application.Evidence;

/// <summary>The shape of a filing fact's canonical value.</summary>
public enum FilingFactKind
{
    /// <summary>Unset. Refused by <see cref="FilingFact.Create"/>.</summary>
    Unknown = 0,

    /// <summary>Normalised text.</summary>
    Text = 1,

    /// <summary>A calendar date, <c>yyyy-MM-dd</c>.</summary>
    Date = 2,

    /// <summary>A UTC instant, round-trip form.</summary>
    Instant = 3,
}

/// <summary>
/// One canonical statement about a filing document: an attribute, a value kind, and a canonical value.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Canonical at construction, so equality is semantic.</strong> Text is Unicode-NFC, trimmed,
/// and every whitespace run - including a non-breaking space - becomes one space. Dates are
/// <c>yyyy-MM-dd</c> and instants are UTC round-trip text, both invariant. Two facts that differ only in
/// formatting are therefore the same record and hash alike; two that differ in meaning never are.
/// </para>
/// <para>
/// The attribute is the dotted-name shape <c>Observation</c> already uses, so a fact can become an
/// observation without renaming anything.
/// </para>
/// </remarks>
public sealed partial record FilingFact
{
    /// <summary>The longest attribute, matching <see cref="Observation.MaxAttributeLength"/>.</summary>
    public const int MaxAttributeLength = Observation.MaxAttributeLength;

    private FilingFact(string attribute, FilingFactKind kind, string value)
    {
        Attribute = attribute;
        Kind = kind;
        Value = value;
    }

    public string Attribute { get; }

    public FilingFactKind Kind { get; }

    /// <summary>The canonical value. Never contains a tab or a line break.</summary>
    public string Value { get; }

    public static FilingFact Create(string attribute, FilingFactKind kind, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attribute);
        ArgumentNullException.ThrowIfNull(value);

        if (!AttributePattern().IsMatch(attribute) || attribute.Length > MaxAttributeLength)
        {
            throw new ArgumentException(
                $"A filing fact attribute is dotted lower-case text of at most {MaxAttributeLength} characters. Received '{attribute}'.",
                nameof(attribute));
        }

        if (kind == FilingFactKind.Unknown)
        {
            throw new ArgumentException("A filing fact must state its value kind.", nameof(kind));
        }

        var canonical = CanonicalValue.Normalise(value);

        if (canonical.Length == 0)
        {
            throw new ArgumentException("A filing fact must have a value. An absence is not recorded as a fact.", nameof(value));
        }

        return new FilingFact(attribute, kind, canonical);
    }

    public static FilingFact OfText(string attribute, string value) => Create(attribute, FilingFactKind.Text, value);

    public static FilingFact OfDate(string attribute, DateOnly value) =>
        Create(attribute, FilingFactKind.Date, CanonicalDate.Text(value));

    public static FilingFact OfInstant(string attribute, DateTime valueUtc)
    {
        if (valueUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("A filing fact instant must be UTC.", nameof(valueUtc));
        }

        return Create(attribute, FilingFactKind.Instant, valueUtc.ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>The line this fact contributes to a digest.</summary>
    public string CanonicalLine =>
        string.Concat(Attribute, "\t", Kind.ToString(), "\t", Value);

    [GeneratedRegex(@"^[a-z0-9]+([.-][a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex AttributePattern();
}

/// <summary>Text normalisation shared by every canonical value.</summary>
internal static class CanonicalValue
{
    /// <summary>NFC, every whitespace run to one space, trimmed.</summary>
    public static string Normalise(string value)
    {
        var composed = value.Normalize(NormalizationForm.FormC);
        var builder = new StringBuilder(composed.Length);
        var pendingSpace = false;

        foreach (var c in composed)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>Escapes the composite separators so a composite value has one parse.</summary>
    public static string EscapeComponent(string? value) =>
        value is null
            ? string.Empty
            : Normalise(value)
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("|", "\\|", StringComparison.Ordinal)
                .Replace(";", "\\;", StringComparison.Ordinal)
                .Replace("=", "\\=", StringComparison.Ordinal);
}

/// <summary>
/// The deterministic digest over a set of filing facts.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A set, ordered canonically.</strong> Facts are de-duplicated and sorted ordinally by
/// attribute, then kind, then value, so the order a parser emitted them in cannot move the digest.
/// Each contributes one <c>attribute TAB kind TAB value</c> line; lines are joined by a line feed after
/// a versioned header. Canonical values contain neither separator, so the joined text has exactly one
/// parse. The hash is <see cref="ContentHash.Compute"/> - the archive's own SHA-256, no new scheme.
/// </para>
/// <para>
/// <strong>What is deliberately outside it.</strong> The document's own hash, the retrieval instant and
/// every excerpt. The first two describe bytes and fetching, not what was stated; excerpts are audit
/// text whose sentence boundaries a parser may refine without the statements changing.
/// </para>
/// </remarks>
public static class FilingFactDigest
{
    /// <summary>The digest scheme's header line. Changing the scheme changes this, never silently.</summary>
    public const string Header = "filing-fact-set@1";

    public static ContentHash Compute(IEnumerable<FilingFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        return ContentHash.Compute(Encoding.UTF8.GetBytes(CanonicalText(facts)));
    }

    /// <summary>The exact text that is hashed.</summary>
    public static string CanonicalText(IEnumerable<FilingFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var lines = facts
            .Select(f => f.CanonicalLine)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(l => l, StringComparer.Ordinal);

        return string.Join('\n', new[] { Header }.Concat(lines));
    }
}

/// <summary>
/// Expresses a document's evidence as canonical facts, and - only when asked - as observations.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Attributes are closed.</strong> Every name below is fixed here; nothing is generated from
/// document text except the item code, which is validated against the item catalogue's shape.
/// </para>
/// <para>
/// <strong>Observations are produced, never stored.</strong> <see cref="ToObservations"/> exists so the
/// landing into the existing evidence model is demonstrated and checked by <c>Claims.Fact</c>'s own
/// ordering rules. It writes nothing, and nothing calls it on the acquisition path.
/// </para>
/// </remarks>
public static class FilingEvidenceFacts
{
    /// <summary>The observation subject kind, matching the connector's filing-document subject.</summary>
    public const string SubjectKind = "FilingDocument";

    public static IReadOnlyList<FilingFact> From(FilingDocumentEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        var facts = new List<FilingFact>
        {
            FilingFact.OfText("filing-document.source-id", FilingDocumentEvidence.SourceId),
            FilingFact.OfText("filing-document.parser", evidence.ParserId),
            FilingFact.OfText("filing-document.cik", evidence.Key.Cik),
            FilingFact.OfText("filing-document.accession-number", evidence.Key.AccessionNumber),
            FilingFact.OfText("filing-document.primary-document", evidence.Key.PrimaryDocument),
            FilingFact.OfText("filing.form", evidence.Filing.Form),
            FilingFact.OfDate("filing.date", evidence.Filing.FilingDate),
        };

        if (evidence.Filing.ReportDate is { } reportDate)
        {
            facts.Add(FilingFact.OfDate("filing.report-date", reportDate));
        }

        if (evidence.Filing.AcceptedAtUtc is { } accepted)
        {
            facts.Add(FilingFact.OfInstant("filing.accepted-at", accepted));
        }

        facts.AddRange(evidence.Filing.Items.Select(i => FilingFact.OfText("filing.item", i)));

        var cover = evidence.Cover;
        AddText(facts, "filing-document.cover.registrant-name", cover.RegistrantName);
        AddText(facts, "filing-document.cover.cik", cover.CentralIndexKey);
        AddText(facts, "filing-document.cover.document-type", cover.DocumentType);
        AddText(facts, "filing-document.cover.file-number", cover.FileNumber);
        AddText(facts, "filing-document.cover.incorporation-state-country-code", cover.IncorporationStateCountryCode);
        AddText(facts, "filing-document.cover.tax-identification-number", cover.TaxIdentificationNumber);

        if (cover.DocumentPeriodEndDate is { } periodEnd)
        {
            facts.Add(FilingFact.OfDate("filing-document.cover.document-period-end-date", periodEnd));
        }

        foreach (var row in evidence.RegisteredClasses)
        {
            facts.Add(FilingFact.OfText(
                "filing-document.cover.registered-class",
                string.Concat(
                    "title=", CanonicalValue.EscapeComponent(row.Title),
                    ";symbol=", CanonicalValue.EscapeComponent(row.TradingSymbol),
                    ";exchange=", CanonicalValue.EscapeComponent(row.ExchangeName),
                    ";member=", CanonicalValue.EscapeComponent(row.ClassMember))));
        }

        foreach (var item in evidence.Items)
        {
            var prefix = "filing-document.item." + item.Code;

            facts.Add(FilingFact.OfText("filing-document.item", item.Code));
            facts.Add(FilingFact.OfText(prefix + ".category", item.Category.ToString()));
            facts.Add(FilingFact.OfText(prefix + ".scope", FilingItemCatalogue.ScopeOf(item.Code).ToString()));

            if (item.EventDate is { } eventDate)
            {
                facts.Add(FilingFact.OfDate(prefix + ".event-date", eventDate));
            }

            facts.AddRange(item.StatedDates.Select(d => FilingFact.OfDate(prefix + ".stated-date", d)));

            facts.AddRange(item.EffectiveDates.Select(e => FilingFact.OfText(
                prefix + ".effective-date",
                string.Concat(CanonicalDate.Text(e.Date), "|", e.Qualifier.ToString()))));

            facts.AddRange(item.Statements.Select(s => FilingFact.OfText(
                prefix + ".statement",
                string.Concat(s.Classification.ToString(), "|", s.RuleId))));
        }

        return facts
            .DistinctBy(f => f.CanonicalLine, StringComparer.Ordinal)
            .OrderBy(f => f.CanonicalLine, StringComparer.Ordinal)
            .ToList()
            .AsReadOnly();
    }

    /// <summary>
    /// The facts as unrecorded observations in the existing evidence model.
    /// </summary>
    /// <remarks>
    /// Provenance follows the submissions normaliser: publication is the acceptance instant, the period
    /// is the report date when it is at or before acceptance and the acceptance instant otherwise, and
    /// the record id is the accession number. A document with no acceptance instant has no honest
    /// publication time, so it produces no observations rather than a guessed one.
    /// </remarks>
    public static IReadOnlyList<Observation> ToObservations(FilingDocumentEvidence evidence, DateTime retrievedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        if (retrievedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("The retrieval instant must be UTC.", nameof(retrievedAtUtc));
        }

        if (evidence.Filing.AcceptedAtUtc is not { } published)
        {
            return [];
        }

        var reportStart = evidence.Filing.ReportDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var asOf = reportStart is { } start && start <= published ? start : published;

        var provenance = Provenance.Create(
            FilingDocumentEvidence.SourceId,
            asOf,
            published,
            retrievedAtUtc,
            evidence.Key.AccessionNumber);

        var subject = IngestionSubject.Create(SubjectKind, evidence.Key.Identifier);

        return evidence.Facts
            .Select(f => Observation.RecordFact(
                subject,
                f.Attribute,
                f.Kind == FilingFactKind.Instant
                    ? ObservationValue.Timestamp(DateTime.Parse(f.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
                    : ObservationValue.Text(f.Value),
                provenance))
            .ToList()
            .AsReadOnly();
    }

    private static void AddText(List<FilingFact> facts, string attribute, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            facts.Add(FilingFact.OfText(attribute, value));
        }
    }
}
