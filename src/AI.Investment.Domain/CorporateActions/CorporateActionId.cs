namespace AI.Investment.Domain.CorporateActions;

/// <summary>The durable identity of a corporate action. A surrogate, deliberately.</summary>
/// <remarks>
/// <para>
/// <strong>Every natural candidate is wrong, and wrong in a way that matters more here than
/// anywhere else.</strong> A ticker is rewritten by the very events this type records - a split is
/// frequently accompanied by a symbol change - so keying an action by ticker would mean the key
/// changed because of the event it identifies. A vendor's own row identifier belongs to the vendor
/// and is not guaranteed stable across their re-publications; two vendors describing the same
/// corporate event have no shared identifier at all.
/// </para>
/// <para>
/// So identity carries no meaning. What a claim is <em>about</em> lives in
/// <see cref="CorporateAction.SecurityId"/>; who said it lives in the evidence; and whether two
/// claims are the same claim is answered by the deduplication fingerprint, which is a third thing
/// again. Those three are kept apart on purpose - collapsing any two of them is how a corrected
/// vendor row silently overwrites the original.
/// </para>
/// <para>
/// Shaped after <c>SecurityId</c> so the two read alike and neither can be passed where the other is
/// expected.
/// </para>
/// </remarks>
public readonly record struct CorporateActionId(Guid Value)
{
    public static CorporateActionId New() => new(Guid.NewGuid());

    public static CorporateActionId Create(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("A corporate action id may not be the empty GUID.", nameof(value));
        }

        return new CorporateActionId(value);
    }

    public override string ToString() =>
        Value.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
}
