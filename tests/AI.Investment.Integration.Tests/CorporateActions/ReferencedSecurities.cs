using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Securities;
using AI.Investment.Infrastructure.Actions;
using AI.Investment.Infrastructure.Persistence;

namespace AI.Investment.Integration.Tests.CorporateActions;

/// <summary>
/// Creates the <c>securities</c> rows that a corporate-action fixture's SecurityIds refer to.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why this exists.</strong> These tests were written against a schema in which
/// <c>corporate_actions.security_id</c> carried no foreign key, so a fixture could name any GUID and
/// the database would accept it. DOM-5B added the constraint, which made that shortcut a dangling
/// reference - the thing the constraint was added to prevent.
/// </para>
/// <para>
/// <strong>Nothing about what those tests assert has changed.</strong> They are about ratios
/// surviving a <c>numeric(28,10)</c> round-trip, supersession chains, the unique fingerprint, the
/// append-only refusals and the determination's reproducibility. None of them was ever an assertion
/// that an action may name a security that does not exist; the fabricated id was a convenience. This
/// supplies the row the fixture always implied, so the tests now run against the shape production
/// will have.
/// </para>
/// <para>
/// The issuer is minimal and obviously synthetic. A corporate action names a Security and reads
/// nothing from the Company behind it, so inventing plausible issuer detail would suggest these
/// tests depend on something they do not.
/// </para>
/// </remarks>
internal static class ReferencedSecurities
{
    /// <summary>Adds a Company and a Security for each id, inside the caller's authorisation window.</summary>
    /// <remarks>
    /// Staged rather than saved: the caller owns the <c>SaveChangesAsync</c>, because reference data
    /// is a domain write and the write guard refuses one without an open authorisation.
    /// </remarks>
    internal static void Stage(AppDbContext context, DateTime nowUtc, params SecurityId[] securities)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(securities);

        foreach (var security in securities)
        {
            var company = CompanyId.New();

            context.Companies.Add(Company.Create(company, $"Fixture issuer {security.Value:D}", nowUtc));
            context.Securities.Add(Security.Create(security, company, nowUtc));
        }
    }

    /// <summary>Opens a window, stages the rows and saves them.</summary>
    internal static async Task EnsureAsync(
        PostgresFixture fixture,
        DateTime nowUtc,
        params SecurityId[] securities)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var authorization = new ScopedWriteAuthorization();

        await using var context = fixture.CreateContext(authorization);

        using (authorization.Authorize(SeamTestDecisions.ExecuteDecision(nowUtc)))
        {
            Stage(context, nowUtc, securities);
            await context.SaveChangesAsync();
        }
    }
}
