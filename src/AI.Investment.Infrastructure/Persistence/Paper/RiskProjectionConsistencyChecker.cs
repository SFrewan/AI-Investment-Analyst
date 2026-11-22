using System.Data;
using AI.Investment.Application.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-HARDENING-1A: the deterministic, read-only risk projection consistency checker.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Authoritative</strong>: every <c>RiskAssessed</c> entry in a paper account's audit - covered by the account's audit
/// digest - which names the assessment id (<c>assessment=</c>) and its digest (the trailing <c>|digest=</c>).
/// <strong>Projection</strong>: <c>risk_assessments</c> and <c>risk_limit_results</c>.
/// </para>
/// <para>
/// Reported: missing rows (named by the audit, absent from the read model), unexpected rows (in the read model, named by no
/// audit - global scope only, since a read-model row carries no account), digest mismatches (stored digest differs from the
/// audit's), missing limit results, and limit rows without an assessment. Everything is read in one REPEATABLE READ snapshot.
/// </para>
/// <para>
/// <strong>No repair.</strong> The audit carries an assessment's id and digest but not its limit results, so a missing
/// assessment cannot be rebuilt from it; the checker says <see cref="RiskProjectionConsistency.RepairRequiresSourceEvidence"/>
/// and changes nothing. Atomic persistence (one transaction for the account and its assessment) makes new gaps impossible.
/// </para>
/// </remarks>
public sealed class RiskProjectionConsistencyChecker
{
    /// <summary>The most missing ids a report lists. The counts are always complete.</summary>
    public const int MaxListedIds = 200;

    private const string CountsSql = """
        WITH a AS (
            SELECT DISTINCT substring(detail from 'assessment=([0-9a-f-]{36})')::uuid AS id, substring(detail from '\|digest=([0-9a-f]{64})$') AS digest
            FROM paper_audit_entries
            WHERE kind = 'RiskAssessed' AND (@account IS NULL OR account_id = @account))
        SELECT
            (SELECT count(*) FROM a),
            (SELECT count(*) FROM risk_assessments r WHERE EXISTS (SELECT 1 FROM a WHERE a.id = r.assessment_id)),
            (SELECT count(*) FROM a WHERE NOT EXISTS (SELECT 1 FROM risk_assessments r WHERE r.assessment_id = a.id)),
            (CASE WHEN @account IS NULL THEN (SELECT count(*) FROM risk_assessments r WHERE NOT EXISTS (SELECT 1 FROM a WHERE a.id = r.assessment_id)) ELSE 0 END),
            (SELECT count(*) FROM a JOIN risk_assessments r ON r.assessment_id = a.id WHERE a.digest IS NULL OR r.assessment_digest <> a.digest),
            (SELECT count(*) FROM a JOIN risk_assessments r ON r.assessment_id = a.id WHERE NOT EXISTS (SELECT 1 FROM risk_limit_results l WHERE l.assessment_id = r.assessment_id)),
            (CASE WHEN @account IS NULL THEN (SELECT count(*) FROM risk_limit_results l WHERE NOT EXISTS (SELECT 1 FROM risk_assessments r WHERE r.assessment_id = l.assessment_id)) ELSE 0 END)
        """;

    private const string MissingSql = """
        SELECT DISTINCT substring(detail from 'assessment=([0-9a-f-]{36})')::uuid AS id
        FROM paper_audit_entries e
        WHERE kind = 'RiskAssessed' AND (@account IS NULL OR account_id = @account)
          AND NOT EXISTS (SELECT 1 FROM risk_assessments r WHERE r.assessment_id = substring(e.detail from 'assessment=([0-9a-f-]{36})')::uuid)
        ORDER BY 1
        LIMIT 200
        """;

    private const string ProjectedIdsSql = """
        SELECT DISTINCT r.assessment_id
        FROM paper_audit_entries e JOIN risk_assessments r ON r.assessment_id = substring(e.detail from 'assessment=([0-9a-f-]{36})')::uuid
        WHERE e.kind = 'RiskAssessed' AND (@account IS NULL OR e.account_id = @account)
        ORDER BY 1
        """;

    private readonly AppDbContext _db;

    public RiskProjectionConsistencyChecker(AppDbContext db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    /// <summary>
    /// Checks one account (<paramref name="accountId"/>) or every paper account (null). With
    /// <paramref name="verifyLimitDigests"/>, every projected assessment is rebuilt from its rows and must reproduce its stored
    /// digest - which binds every limit result - so an altered or missing limit row is found; without it (the dashboard's
    /// bounded check), an assessment with no limit row at all is.
    /// </summary>
    public async Task<RiskProjectionConsistency> CheckAsync(string? accountId, bool verifyLimitDigests, CancellationToken cancellationToken = default)
    {
        if (!await PaperPersistenceMigration.IsDeployedAsync(_db, cancellationToken).ConfigureAwait(false))
        {
            return RiskProjectionConsistency.Unavailable;
        }

        var ambient = _db.Database.CurrentTransaction;
        var transaction = ambient ?? await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);

        try
        {
            var counts = new long[7];

            await using (var command = Command(CountsSql, accountId, transaction))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

                for (var i = 0; i < counts.Length; i++)
                {
                    counts[i] = reader.GetInt64(i);
                }
            }

            var missing = new List<Guid>();

            await using (var command = Command(MissingSql, accountId, transaction))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    missing.Add(reader.GetGuid(0));
                }
            }

            var missingLimits = counts[5];

            if (verifyLimitDigests)
            {
                missingLimits = await DigestFailuresAsync(accountId, transaction, cancellationToken).ConfigureAwait(false);
            }

            if (ambient is null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            var report = new RiskProjectionConsistency(
                RiskProjectionConsistency.Healthy, accountId ?? "all-paper-accounts",
                counts[0], counts[1], counts[2], counts[3], counts[4], missingLimits, counts[6], verifyLimitDigests,
                counts[2] > 0 ? RiskProjectionConsistency.RepairRequiresSourceEvidence : "None",
                [.. missing.Take(MaxListedIds)]);

            return report with { State = report.Gaps == 0 ? RiskProjectionConsistency.Healthy : RiskProjectionConsistency.GapDetected };
        }
        finally
        {
            if (ambient is null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>Projected assessments whose rows (with their limit results) do not reproduce the stored digest.</summary>
    private async Task<long> DigestFailuresAsync(string? accountId, IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();

        await using (var command = Command(ProjectedIdsSql, accountId, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var failures = 0L;

        foreach (var chunk in ids.Chunk(500))
        {
            var rows = await _db.RiskAssessments.AsNoTracking().Where(r => chunk.Contains(r.AssessmentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
            var limits = (await _db.RiskLimitResults.AsNoTracking().Where(l => chunk.Contains(l.AssessmentId)).ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToLookup(l => l.AssessmentId);

            foreach (var row in rows)
            {
                try
                {
                    EfRiskAssessmentSource.Rebuild(row, limits[row.AssessmentId]);
                }
                catch (InvalidOperationException)
                {
                    failures++;
                }
                catch (ArgumentException)
                {
                    failures++;
                }
            }
        }

        return failures;
    }

    private NpgsqlCommand Command(string sql, string? accountId, IDbContextTransaction transaction)
    {
        var connection = (NpgsqlConnection)_db.Database.GetDbConnection();
        var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction)transaction.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("account", NpgsqlDbType.Text) { Value = (object?)accountId ?? DBNull.Value });

        return command;
    }
}
