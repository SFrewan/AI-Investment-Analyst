using System.Text.RegularExpressions;
using AI.Investment.Domain.Compliance.Shariah;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// What a Schedule 13D/13G primary document yielded.
/// </summary>
/// <remarks>
/// <see cref="CusipMissing"/> is the zero value. A schedule nobody read has no CUSIP, which is the
/// correct default: absence must never become an empty identifier.
/// </remarks>
public enum ScheduleIdentifierOutcome
{
    /// <summary>Not read, or read and no CUSIP found. The zero value.</summary>
    CusipMissing = 0,

    /// <summary>Exactly one checksum-valid CUSIP was found.</summary>
    CusipPresent = 1,

    /// <summary>A CUSIP-shaped value was found and fails its checksum.</summary>
    CusipMalformed = 2,

    /// <summary>More than one distinct valid CUSIP was found and nothing maps them to classes.</summary>
    CusipMultiple = 3,
}

/// <summary>What a Schedule read out of one primary document.</summary>
/// <param name="Outcome">Whether a usable CUSIP was found.</param>
/// <param name="Cusip">The single validated CUSIP, when there is exactly one.</param>
/// <param name="AllValidCusips">Every distinct validated CUSIP, canonically ordered.</param>
/// <param name="ClassTitle">The stated title of the class, as written, or null.</param>
/// <param name="RawCusipText">The value exactly as it appeared, before normalisation.</param>
public sealed record ScheduleIdentifierReading(
    ScheduleIdentifierOutcome Outcome,
    StableSecurityIdentifier? Cusip,
    IReadOnlyList<string> AllValidCusips,
    string? ClassTitle,
    string? RawCusipText);

/// <summary>
/// Reads the subject security's CUSIP and class title out of a Schedule 13D or 13G.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The cover page of a Schedule is a fixed form, and that is what makes this tractable.</strong>
/// It carries the name of the issuer, the title of the class of securities and the CUSIP number as
/// labelled fields, so the CUSIP is located by its label rather than by scanning for anything that
/// looks like one. A nine-character token elsewhere in the document - in a reporting person's
/// address, an exhibit, a share count - is never picked up.
/// </para>
/// <para>
/// <strong>Validation is delegated, not reimplemented.</strong> Every candidate goes through
/// <see cref="StableSecurityIdentifier"/>, which SHAR-DATA-1B-S built and checked against a real
/// filing-stated value. A second checksum implementation here would eventually disagree with that
/// one, and the disagreement would surface as a mysterious refusal.
/// </para>
/// <para>
/// <strong>Filers write CUSIPs in several shapes.</strong> The observed corpus contains
/// <c>35953D104</c>, <c>918640 301</c> and <c>739128106</c>, and the surrounding markup contributes
/// non-breaking spaces and numeric entities. Separators are stripped as presentation; anything that
/// is not a separator leaves the value malformed rather than repaired.
/// </para>
/// </remarks>
public static class ScheduleThirteenIdentifierExtractor
{
    /// <summary>The extractor identity, changed when the reading rules change meaning.</summary>
    public const string ExtractorId = "ScheduleThirteenIdentifierExtractor@1";

    private const int LabelWindow = 220;

    private static readonly Regex Tag = new("<[^>]*>", RegexOptions.Compiled);

    private static readonly Regex NumericEntity = new("&#x?[0-9A-Fa-f]+;", RegexOptions.Compiled);

    private static readonly Regex NamedEntity = new("&[a-zA-Z]+;", RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>A CUSIP as filers write it: nine characters, optionally grouped 6-2-1 or 6-3.</summary>
    private static readonly Regex CusipShaped = new(
        @"\b([0-9A-Z]{6})[ \-]?([0-9A-Z]{2})[ \-]?([0-9A-Z]{1})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CusipLabel = new(
        @"CUSIP\s*(?:No\.?|Number|#)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClassLabel = new(
        @"\(?\s*Title\s+of\s+(?:Class|Securities)(?:\s+of\s+Securities)?\s*\)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Reads one primary document.</summary>
    public static ScheduleIdentifierReading Read(string? document)
    {
        if (string.IsNullOrWhiteSpace(document))
        {
            return new ScheduleIdentifierReading(
                ScheduleIdentifierOutcome.CusipMissing, null, Array.Empty<string>(), null, null);
        }

        var text = Flatten(document);

        var valid = new List<string>();
        var raws = new List<string>();
        var sawShapedButInvalid = false;

        foreach (Match label in CusipLabel.Matches(text))
        {
            // Look on both sides: the cover page prints the value above the "(CUSIP Number)"
            // caption, and the per-page header prints it after "CUSIP No.".
            var from = Math.Max(0, label.Index - LabelWindow);
            var to = Math.Min(text.Length, label.Index + label.Length + LabelWindow);

            foreach (Match shaped in CusipShaped.Matches(text[from..to]))
            {
                var candidate = shaped.Groups[1].Value + shaped.Groups[2].Value + shaped.Groups[3].Value;

                if (StableSecurityIdentifier.TryCreate(
                    StableIdentifierScheme.Cusip, candidate, out var identifier))
                {
                    if (!valid.Contains(identifier!.Value, StringComparer.Ordinal))
                    {
                        valid.Add(identifier.Value);
                        raws.Add(shaped.Value.Trim());
                    }
                }
                else
                {
                    sawShapedButInvalid = true;
                }
            }
        }

        valid.Sort(StringComparer.Ordinal);

        var classTitle = ReadClassTitle(text);

        if (valid.Count == 1)
        {
            StableSecurityIdentifier.TryCreate(StableIdentifierScheme.Cusip, valid[0], out var only);

            return new ScheduleIdentifierReading(
                ScheduleIdentifierOutcome.CusipPresent, only, valid, classTitle, raws.FirstOrDefault());
        }

        if (valid.Count > 1)
        {
            return new ScheduleIdentifierReading(
                ScheduleIdentifierOutcome.CusipMultiple, null, valid, classTitle, null);
        }

        return new ScheduleIdentifierReading(
            sawShapedButInvalid
                ? ScheduleIdentifierOutcome.CusipMalformed
                : ScheduleIdentifierOutcome.CusipMissing,
            null,
            Array.Empty<string>(),
            classTitle,
            null);
    }

    /// <summary>
    /// The class title, which the cover page prints immediately before its caption.
    /// </summary>
    /// <remarks>
    /// Returned exactly as written rather than normalised into a category. Deciding that
    /// "Common Stock, $0.01 par value" and "Class A Common Stock" are or are not the same class is
    /// a judgement, and this type's job is to report what the filing says.
    /// </remarks>
    private static string? ReadClassTitle(string text)
    {
        var label = ClassLabel.Match(text);

        if (!label.Success)
        {
            return null;
        }

        var from = Math.Max(0, label.Index - LabelWindow);
        var preceding = text[from..label.Index].Trim();

        if (preceding.Length == 0)
        {
            return null;
        }

        // The caption sits after the value, and before it sits the issuer-name caption. Take what
        // follows the last closing parenthesis, which is where the class text begins.
        var lastCaption = preceding.LastIndexOf(')');

        if (lastCaption >= 0 && lastCaption < preceding.Length - 1)
        {
            preceding = preceding[(lastCaption + 1)..].Trim();
        }

        return preceding.Length == 0 ? null : preceding;
    }

    private static string Flatten(string document)
    {
        var text = Tag.Replace(document, " ");

        text = NumericEntity.Replace(text, " ");
        text = NamedEntity.Replace(text, " ");

        return Whitespace.Replace(text, " ");
    }
}
