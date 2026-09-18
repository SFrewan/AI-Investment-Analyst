using AI.Investment.Domain.CorporateActions;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AI.Investment.Infrastructure.Persistence.Configurations;

/// <summary>
/// Maps <see cref="CorporateAction"/> to <c>corporate_actions</c>, append-only.
/// </summary>
/// <remarks>
/// <para>
/// This table is in the write guard's append-only set. Nothing here may be updated or deleted, for
/// the same reason a listing event may not be: a corporate action is what a source said on a date,
/// and a claim that can be edited answers a past question with today's opinion. A correction is a
/// new row naming its predecessor.
/// </para>
/// <para>
/// <strong>The unique index is on the fingerprint, and only on the fingerprint.</strong> That choice
/// is the difference between idempotency and data loss. A unique index on
/// (security, type, effective date) would look tighter and would be wrong: two vendors claiming the
/// same split on the same day are two pieces of evidence, and the second would be rejected. The
/// fingerprint folds the source in, so re-reading one vendor's row collides with itself - which is
/// what makes re-ingestion safe - while a second vendor lands beside it.
/// </para>
/// <para>
/// <strong>A foreign key to <c>securities</c>, on delete restrict.</strong> DOM-1 declined one on
/// the grounds that evidence about a security may legitimately arrive before the reference row, and
/// that <c>listing_events</c> and <c>determinations</c> had made the same choice. DOM-5B measured
/// all three claims and none of them held.
/// </para>
/// <para>
/// The ordering claim is contradicted by the only code that writes here.
/// <c>CorporateActionLandingService</c> resolves identity <em>first</em> and refuses
/// <c>IdentityUnresolved</c> - "a corporate action is never attached to a symbol, and no security is
/// created here" - so the SecurityId on every landed row already came out of <c>securities</c>. The
/// ordering an FK would have forbidden is an ordering the landing path forbids anyway.
/// </para>
/// <para>
/// The precedent was half wrong and half inapplicable. <c>listing_events</c> does declare a foreign
/// key, <c>FK_listing_events_listings_security_id_venue_id</c>, through the listing that owns it.
/// <c>determinations</c> declines foreign keys for a reason specific to determinations: their inputs
/// are named by content hash, never by row reference, because "a foreign key is a query" and a hash
/// is not. A <c>SecurityId</c> is a surrogate row reference - it <em>is</em> a query - so the rule
/// that protects a determination's inputs says nothing about this column.
/// </para>
/// <para>
/// <strong>Restrict, and never cascade.</strong> A corporate action is immutable historical evidence
/// and must not disappear because a reference row was removed; the guard below already refuses to
/// delete one through the model, and cascade would delete it around the model. Restrict is also what
/// every other foreign key in this schema uses, the single exception being the identifiers a Security
/// owns. So a Security that any corporate action cites can no longer be deleted at all, which is the
/// intended meaning: the evidence outranks the reference row.
/// </para>
/// <para>
/// <strong>The split ratio is two <c>numeric</c> columns, never one.</strong> Storing the quotient is
/// what the existing normaliser does, and it cannot represent one-for-three without rounding - a
/// rounding done on the way in is permanent and invisible. Both halves are nullable together: they
/// are present exactly when the row is a split.
/// </para>
/// </remarks>
public sealed class CorporateActionConfiguration : IEntityTypeConfiguration<CorporateAction>
{
    /// <summary>Wide enough for any share count a ratio names, and exact rather than approximate.</summary>
    private const int RatioPrecision = 28;

    private const int RatioScale = 10;

    public void Configure(EntityTypeBuilder<CorporateAction> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("corporate_actions");

        builder.HasKey(a => a.Id);

        // Rebuilt from the two halves on read; the halves are the stored form.
        builder.Ignore(a => a.SplitRatio);
        builder.Ignore(a => a.IsSuperseding);

        builder.Property(a => a.Id)
            .HasColumnName("id")
            .HasConversion(id => id.Value, value => CorporateActionId.Create(value))
            .ValueGeneratedNever();

        builder.Property(a => a.SecurityId)
            .HasColumnName("security_id")
            .HasConversion(id => id.Value, value => SecurityId.Create(value))
            .IsRequired();

        builder.Property(a => a.Type)
            .HasColumnName("type")
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(a => a.SplitNewShares)
            .HasColumnName("split_new_shares")
            .HasPrecision(RatioPrecision, RatioScale);

        builder.Property(a => a.SplitOldShares)
            .HasColumnName("split_old_shares")
            .HasPrecision(RatioPrecision, RatioScale);

        // ---- the instants, each distinct --------------------------------------------------
        builder.Property(a => a.EffectiveDate).HasColumnName("effective_date").IsRequired();

        builder.Property(a => a.PublishedAtUtc).HasColumnName("published_at_utc").IsRequired();

        builder.Property(a => a.RecordedAtUtc).HasColumnName("recorded_at_utc").IsRequired();

        // Nullable because the only source the platform acquires states none of them. A column
        // nobody fills is honest; a column filled with the effective date would be invented.
        builder.Property(a => a.AnnouncedAtUtc).HasColumnName("announced_at_utc");

        builder.Property(a => a.ExDate).HasColumnName("ex_date");

        builder.Property(a => a.RecordDate).HasColumnName("record_date");

        builder.Property(a => a.PayableDate).HasColumnName("payable_date");

        // ---- where the claim came from ----------------------------------------------------
        builder.Property(a => a.SourceId)
            .HasColumnName("source_id")
            .HasMaxLength(SourceId.MaxLength)
            .HasConversion(id => id.Value, value => SourceId.Create(value))
            .IsRequired();

        builder.Property(a => a.SourceRecordId)
            .HasColumnName("source_record_id")
            .HasMaxLength(CorporateActionEvidence.MaxSourceRecordIdLength)
            .IsRequired();

        builder.Property(a => a.EvidenceContentHash)
            .HasColumnName("evidence_content_hash")
            .HasMaxLength(ContentHash.HexLength)
            .HasConversion(hash => hash.Value, value => ContentHash.Create(value))
            .IsRequired();

        builder.Property(a => a.NormalizationRule)
            .HasColumnName("normalization_rule")
            .HasMaxLength(CorporateActionEvidence.MaxRuleVersionLength)
            .IsRequired();

        // ---- the relationship a correction carries ----------------------------------------
        builder.Property(a => a.SupersedesId)
            .HasColumnName("supersedes_id")
            .HasConversion(
                id => id == null ? (Guid?)null : id.Value.Value,
                value => value == null ? null : CorporateActionId.Create(value.Value));

        builder.Property(a => a.SupersessionKind)
            .HasColumnName("supersession_kind")
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(a => a.SupersessionReason)
            .HasColumnName("supersession_reason")
            .HasMaxLength(CorporateActionSupersession.MaxReasonLength);

        builder.Property(a => a.DeduplicationFingerprint)
            .HasColumnName("deduplication_fingerprint")
            .HasMaxLength(ContentHash.HexLength)
            .IsRequired();

        // ---- indexes ----------------------------------------------------------------------

        // Idempotency. See the remarks: the fingerprint folds the source in, so this cannot reject
        // a second source's independent claim about the same event.
        builder.HasIndex(a => a.DeduplicationFingerprint)
            .IsUnique()
            .HasDatabaseName("ux_corporate_actions_fingerprint");

        // The query this model exists to serve - the actions for one security in an effective
        // window - composite for that reason rather than one index per column.
        builder.HasIndex(a => new { a.SecurityId, a.EffectiveDate })
            .HasDatabaseName("ix_corporate_actions_security_effective");

        // The point-in-time filter. Every as-known-at read narrows on this column.
        builder.HasIndex(a => a.PublishedAtUtc)
            .HasDatabaseName("ix_corporate_actions_published_at_utc");

        // Walking a supersession chain is a lookup by predecessor. Not unique: two sources may each
        // correct the same claim, and both corrections are evidence.
        builder.HasIndex(a => a.SupersedesId)
            .HasDatabaseName("ix_corporate_actions_supersedes");

        // Reaching every claim read out of one archived document.
        builder.HasIndex(a => a.EvidenceContentHash)
            .HasDatabaseName("ix_corporate_actions_evidence_content_hash");

        // ---- referential integrity --------------------------------------------------------

        // No navigation on either side. A corporate action names the security it is about; it does
        // not hold one, and a Security does not carry a collection of the events that restated its
        // price series. The reference is the FK column and nothing more, which is also why appending
        // an action never needs the Security to be loaded.
        builder.HasOne<Security>()
            .WithMany()
            .HasForeignKey(a => a.SecurityId)
            .HasConstraintName("FK_corporate_actions_securities_security_id")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
