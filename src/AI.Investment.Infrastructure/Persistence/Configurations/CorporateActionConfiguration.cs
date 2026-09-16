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
/// <strong>No foreign key to <c>securities</c>.</strong> Deliberate, and the same choice
/// <c>listing_events</c> and <c>determinations</c> make. Evidence about a security may legitimately
/// arrive before the reference row does, and a foreign key would turn an ordering detail of
/// acquisition into a refusal to record evidence the platform already holds.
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
    }
}
