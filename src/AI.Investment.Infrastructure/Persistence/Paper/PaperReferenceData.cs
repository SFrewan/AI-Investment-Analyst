using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: one imported Security Master reference snapshot - where it came from, as of when,
/// what it held and its content digest. Append-only; written only by the operator import.
/// </summary>
public sealed class PaperReferenceSnapshotRecord
{
    /// <summary>The snapshot's canonical content digest (SHA-256, lower-case hex). Its identity.</summary>
    public string SnapshotDigest { get; set; } = string.Empty;

    public string SchemaVersion { get; set; } = string.Empty;

    /// <summary>The source cluster's system identifier and database (Production, read-only). No credential.</summary>
    public string SourceIdentity { get; set; } = string.Empty;

    public DateTime AsOfUtc { get; set; }

    public DateTime ProducedAtUtc { get; set; }

    public int SecurityCount { get; set; }

    public int CompanyCount { get; set; }

    public int IdentifierCount { get; set; }

    public DateTime ImportedAtUtc { get; set; }
}

/// <summary>
/// PAPER-REAL-READINESS-DEPLOY-PLAN-1: the point-in-time reference state of one security, per snapshot in which it changed.
/// Append-only: a later snapshot that drops a security appends a version with <see cref="Present"/> = false; nothing is
/// deleted, so historical paper evidence stays resolvable. The state at a time is the latest version whose snapshot is as
/// of that time or earlier.
/// </summary>
public sealed class PaperSecurityReferenceVersionRecord
{
    public Guid SecurityId { get; set; }

    public int Version { get; set; }

    public string SnapshotDigest { get; set; } = string.Empty;

    /// <summary>The snapshot's as-of time: when this version took effect in the reference model.</summary>
    public DateTime EffectiveFromAsOfUtc { get; set; }

    /// <summary>Whether the snapshot lists the security. False is an ended security - never a deleted one.</summary>
    public bool Present { get; set; }

    /// <summary>Unknown unless an authoritative source classified it; never guessed.</summary>
    public string InstrumentClass { get; set; } = string.Empty;

    public string InstrumentClassSource { get; set; } = string.Empty;

    /// <summary>The canonical digest of this security's record in the snapshot (null when it is not present).</summary>
    public string? RecordDigest { get; set; }
}

public sealed class PaperReferenceSnapshotRecordConfiguration : IEntityTypeConfiguration<PaperReferenceSnapshotRecord>
{
    public void Configure(EntityTypeBuilder<PaperReferenceSnapshotRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_reference_snapshots", table =>
        {
            table.HasCheckConstraint("ck_paper_reference_snapshots_digest", "snapshot_digest ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint("ck_paper_reference_snapshots_counts", "security_count >= 0 AND company_count >= 0 AND identifier_count >= 0");
        });
        builder.HasKey(s => s.SnapshotDigest);
        builder.Property(s => s.SnapshotDigest).HasColumnName("snapshot_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().ValueGeneratedNever();
        builder.Property(s => s.SchemaVersion).HasColumnName("schema_version").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(s => s.SourceIdentity).HasColumnName("source_identity").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(s => s.AsOfUtc).HasColumnName("as_of_utc").IsRequired();
        builder.Property(s => s.ProducedAtUtc).HasColumnName("produced_at_utc").IsRequired();
        builder.Property(s => s.SecurityCount).HasColumnName("security_count").IsRequired();
        builder.Property(s => s.CompanyCount).HasColumnName("company_count").IsRequired();
        builder.Property(s => s.IdentifierCount).HasColumnName("identifier_count").IsRequired();
        builder.Property(s => s.ImportedAtUtc).HasColumnName("imported_at_utc").IsRequired();
        builder.HasIndex(s => s.AsOfUtc).HasDatabaseName("ix_paper_reference_snapshots_as_of");
    }
}

public sealed class PaperSecurityReferenceVersionRecordConfiguration : IEntityTypeConfiguration<PaperSecurityReferenceVersionRecord>
{
    public void Configure(EntityTypeBuilder<PaperSecurityReferenceVersionRecord> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("paper_security_reference_versions", table =>
        {
            table.HasCheckConstraint("ck_paper_security_reference_versions_version", "version >= 1");
            table.HasCheckConstraint("ck_paper_security_reference_versions_class",
                "instrument_class IN ('Unknown', 'CommonEquity', 'PreferredEquity', 'Etf', 'Fund', 'Adr', 'Reit', 'Bond', 'Option', 'Other')");
            table.HasCheckConstraint("ck_paper_security_reference_versions_not_reserved", "security_id::text NOT LIKE '" + PaperInstrumentRecordConfiguration.ReservedPrefixPattern + "'");
            table.HasCheckConstraint("ck_paper_security_reference_versions_present_digest", "(present AND record_digest IS NOT NULL) OR (NOT present AND record_digest IS NULL)");
        });
        builder.HasKey(v => new { v.SecurityId, v.Version });
        builder.Property(v => v.SecurityId).HasColumnName("security_id");
        builder.Property(v => v.Version).HasColumnName("version");
        builder.Property(v => v.SnapshotDigest).HasColumnName("snapshot_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength().IsRequired();
        builder.Property(v => v.EffectiveFromAsOfUtc).HasColumnName("effective_from_as_of_utc").IsRequired();
        builder.Property(v => v.Present).HasColumnName("present").IsRequired();
        builder.Property(v => v.InstrumentClass).HasColumnName("instrument_class").HasMaxLength(20).IsRequired();
        builder.Property(v => v.InstrumentClassSource).HasColumnName("instrument_class_source").HasMaxLength(PaperColumns.VersionLength).IsRequired();
        builder.Property(v => v.RecordDigest).HasColumnName("record_digest").HasMaxLength(PaperColumns.DigestLength).IsFixedLength();
        builder.HasIndex(v => new { v.SecurityId, v.SnapshotDigest }).IsUnique().HasDatabaseName("ux_paper_security_reference_versions_snapshot");
        builder.HasOne<PaperReferenceSnapshotRecord>().WithMany().HasForeignKey(v => v.SnapshotDigest).OnDelete(DeleteBehavior.Restrict);
    }
}
