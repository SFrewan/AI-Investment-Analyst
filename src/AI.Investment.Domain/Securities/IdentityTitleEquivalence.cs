namespace AI.Investment.Domain.Securities;

/// <summary>How two raw class titles compare, and which permitted formatting differences were set aside.</summary>
public sealed record IdentityTitleComparison(string LeftRaw, string RightRaw, bool Equivalent, string Reason, IReadOnlyList<string> Normalizations);

/// <summary>
/// SEC-IDENTITY-REFRESH-AND-EVIDENCE-CLOSURE-1 §4 (owner-approved 2026-12-07): when two class titles differ only in formatting.
/// It reads titles with the closed <see cref="IcfTitleGrammar"/> but is stricter than classification: a par value stated on one
/// side only is a missing attribute, never a match. Equal titles are never an identity on their own.
/// </summary>
public static class IdentityTitleEquivalence
{
    public const string RuleId = "identity-title-equivalence@1";

    public const string Equivalent = "TitleEquivalent";
    public const string OutsideGrammar = "TitleOutsideGrammar";
    public const string AttachedRights = "AttachedRights";
    public const string BaseTermDiffers = "BaseTermDiffers";
    public const string ClassDesignationDiffers = "ClassDesignationDiffers";
    public const string ParValueMissing = "ParValueMissingOnOneSide";
    public const string ParValueDiffers = "ParValueDiffers";

    public const string Capitalization = "capitalization";
    public const string Whitespace = "whitespace";
    public const string ParValueFormat = "par-value-format";
    public const string PerShareSuffix = "per-share-suffix";
    public const string DecimalFormat = "decimal-format";

    private static readonly string[] Keywords = ["class", "common stock", "common shares", "par value", "per share"];

    public static IdentityTitleComparison Compare(string left, string right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var (l, r) = (IcfTitleGrammar.Parse(left), IcfTitleGrammar.Parse(right));

        // The grammar accepts US-dollar par values only, so another currency is outside it.
        var refusal =
            l.RefusalReason == IcfTitleGrammar.AttachedRights || r.RefusalReason == IcfTitleGrammar.AttachedRights ? AttachedRights
            : l.Rule == IcfTitleRule.Refused || r.Rule == IcfTitleRule.Refused ? OutsideGrammar
            : l.Rule != r.Rule ? BaseTermDiffers
            : l.ClassLetter != r.ClassLetter ? ClassDesignationDiffers
            : (l.ParValue is null) != (r.ParValue is null) ? ParValueMissing
            : l.ParValue != r.ParValue ? ParValueDiffers
            : null;

        return refusal is null ? new(left, right, true, Equivalent, Differences(left, right, l, r)) : new(left, right, false, refusal, []);
    }

    private static string[] Differences(string left, string right, IcfTitleParse l, IcfTitleParse r)
    {
        var (a, b) = (IcfTitleGrammar.Prepare(left), IcfTitleGrammar.Prepare(right));
        var found = new List<string>();

        if (Keywords.Any(k => Printed(a, k) is { } x && Printed(b, k) is { } y && !string.Equals(x, y, StringComparison.Ordinal))) { found.Add(Capitalization); }
        if (!string.Equals(a, left, StringComparison.Ordinal) || !string.Equals(b, right, StringComparison.Ordinal)) { found.Add(Whitespace); }
        if (l.ParForm != r.ParForm) { found.Add(ParValueFormat); }
        if ((Printed(a, "per share") is null) != (Printed(b, "per share") is null)) { found.Add(PerShareSuffix); }
        if (!string.Equals(Amount(a), Amount(b), StringComparison.Ordinal)) { found.Add(DecimalFormat); }

        return [.. found];
    }

    private static string? Printed(string title, string keyword) =>
        title.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) is >= 0 and var at ? title.Substring(at, keyword.Length) : null;

    private static string Amount(string title) => new([.. title.SkipWhile(c => c != '$').Skip(1).TakeWhile(c => c is '.' or (>= '0' and <= '9'))]);
}