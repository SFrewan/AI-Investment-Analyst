using AI.Investment.Application.Observability;
using AI.Investment.Infrastructure.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace AI.Investment.Infrastructure.Persistence.Paper;

/// <summary>
/// PAPER-ENV-1: the running environment as the dashboard shows it - the declared class, whether this database holds
/// migration 16, and the execution switches, which are reported as their fixed safe values because nothing can change them.
/// </summary>
public sealed class ConfiguredRuntimeEnvironment : IRuntimeEnvironmentDescriptor
{
    private readonly IConfiguration _configuration;
    private readonly AppDbContext _db;

    public ConfiguredRuntimeEnvironment(IConfiguration configuration, AppDbContext db)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<RuntimeEnvironmentView> DescribeAsync(CancellationToken cancellationToken = default)
    {
        string migration;

        try
        {
            var applied = await _db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
            // PAPER-HARDENING-1A/1B: 18 applied, 17 applied (18 pending), 16 applied (17 and 18 pending), or none.
            // PAPER-REAL-READINESS-1: 19 applied (this build's schema).
            migration = applied.Contains(PaperPersistenceMigration.ReferenceData1Id, StringComparer.Ordinal) ? "Migration20Applied"
                : applied.Contains(PaperPersistenceMigration.RealReadiness1Id, StringComparer.Ordinal) ? "Migration19Applied"
                : applied.Contains(PaperPersistenceMigration.Hardening1BId, StringComparer.Ordinal) ? "Migration18Applied"
                : applied.Contains(PaperPersistenceMigration.HardeningId, StringComparer.Ordinal) ? "Migration17Applied"
                : applied.Contains(PaperPersistenceMigration.Id, StringComparer.Ordinal) ? "Migration16Applied"
                : "Migration16NotApplied";
        }
        catch (NpgsqlException)
        {
            migration = "Unavailable";
        }
        catch (InvalidOperationException)
        {
            migration = "Unavailable";
        }

        // PAPER-ENABLEMENT-1: the writer is Enabled only where the guard enables it, and then only for declared
        // controlled-paper instruments. Live stays Disabled and real-security paper Blocked everywhere.
        var writer = PaperEnvironmentGuard.WriterEnabled(_configuration);

        return new RuntimeEnvironmentView(PaperEnvironmentGuard.Classify(_configuration).ToString(), migration, writer ? "Enabled" : "NotWired", "Disabled", "Blocked",
            writer ? "DeclaredControlledInstrumentsOnly" : "None");
    }
}
