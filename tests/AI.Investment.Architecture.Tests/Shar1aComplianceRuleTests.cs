using System.Reflection;
using AI.Investment.Domain.Actions;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Compliance.Shariah;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Research.Ranking;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-1A's rules: a religious ruling cannot be invented, and uncertainty cannot become consent.
/// </summary>
/// <remarks>
/// <para>
/// <strong>This subsystem's failure mode is not a wrong number, it is a wrong permission.</strong>
/// Every other layer of this platform can be wrong and produce a bad research result. This one can
/// be wrong and put a user's money into something they believe is forbidden, on the authority of a
/// threshold somebody half-remembered. The guards below are about that, and almost all of them
/// close a path by which a permission could be granted that nobody with standing ever gave.
/// </para>
/// </remarks>
public sealed class Shar1aComplianceRuleTests
{
    internal const string ShariahNamespace = "AI.Investment.Domain.Compliance.Shariah";

    private static readonly Assembly DomainAssembly = typeof(ShariahEligibility).Assembly;

    private static List<Type> ShariahTypes() => DomainAssembly
        .GetTypes()
        .Where(type => string.Equals(type.Namespace, ShariahNamespace, StringComparison.Ordinal))
        .ToList();

    // ---- no invented ruling -----------------------------------------------------------------

    /// <summary>
    /// Nothing shippable declares a Shariah threshold.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The guard that matters most. A threshold is a religious ruling, and a ruling that lives in
    /// a constant is one nobody with standing reviewed. Every number a screen compares against
    /// must arrive on a <see cref="ShariahMethodologyDefinition"/>, which must arrive with an
    /// authoritative source.
    /// </para>
    /// <para>
    /// Asserted over the compiled fields: any non-zero numeric constant in the Shariah namespace
    /// is a candidate threshold and fails. Scale and length bounds are structural rather than
    /// religious and are named explicitly rather than pattern-matched.
    /// </para>
    /// <para>
    /// SHAR-1B sealed an authoritative source and did not retire this guard - it made the guard
    /// satisfiable. AAOIFI's thresholds live in
    /// <c>declarations/shariah-methodology-aaoifi-ss21.json</c>, each beside the clause it was
    /// read from, and are verified against the sealed source documents before they can be used.
    /// Nothing about having a real methodology makes it acceptable to write one of its numbers
    /// into a field.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_shipped_type_declares_a_shariah_threshold_as_a_constant()
    {
        // Length bounds on how much text a citation may carry. Structural rather than religious:
        // neither is compared against anything a company is measured by.
        var structural = new[] { "MaxReferenceLength", "MaxTranscriptionLength" };

        var fields = ShariahTypes()
            .SelectMany(type => type
                .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(field => (Type: type, Field: field)))
            .ToList();

        var offenders = fields
            .Where(entry => entry.Field.IsLiteral && !entry.Field.IsInitOnly)
            .Where(entry => entry.Field.FieldType == typeof(decimal)
                || entry.Field.FieldType == typeof(double)
                || entry.Field.FieldType == typeof(float)
                || (entry.Field.FieldType == typeof(int) && !structural.Contains(entry.Field.Name)))
            .Select(entry => $"{entry.Type.Name}.{entry.Field.Name}")
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "A numeric constant in the Shariah namespace is a candidate religious threshold, and a "
            + "threshold in code is a ruling nobody reviewed. Every number must arrive on a "
            + "methodology bound to an authoritative source. Found: " + string.Join(", ", offenders));

        // And the same rule for a threshold hiding one keyword away. `const decimal` is refused
        // above, but `static readonly decimal` is not a literal and would have walked straight
        // past the filter while behaving identically at every call site.
        var hidden = fields
            .Where(entry => entry.Field.IsStatic && entry.Field.IsInitOnly)
            .Where(entry => entry.Field.FieldType == typeof(decimal)
                || entry.Field.FieldType == typeof(double)
                || entry.Field.FieldType == typeof(float))
            .Select(entry => $"{entry.Type.Name}.{entry.Field.Name}")
            .ToList();

        Assert.True(
            hidden.Count == 0,
            "A static readonly fractional field in the Shariah namespace is a threshold that "
            + "avoided the constant check by one keyword. Found: " + string.Join(", ", hidden));
    }

    /// <summary>A methodology cannot be canonical without a source bound by content digest.</summary>
    [Fact]
    public void Canonical_status_is_derived_from_an_authoritative_source_and_cannot_be_set()
    {
        var canonical = typeof(ShariahMethodologyDefinition)
            .GetProperty(nameof(ShariahMethodologyDefinition.IsCanonical))!;

        // Derived only: there is no setter a caller could use to assert it.
        Assert.Null(canonical.SetMethod);

        var source = typeof(ShariahMethodologyDefinition)
            .GetProperty(nameof(ShariahMethodologyDefinition.Source))!;

        Assert.Null(source.SetMethod);

        // And the digest of the source is mandatory on the source type itself.
        Assert.NotNull(typeof(MethodologySource).GetProperty(nameof(MethodologySource.ContentDigest)));
    }

    /// <summary>The synthetic prefix exists, is loud, and is enforced by the domain.</summary>
    [Fact]
    public void A_synthetic_methodology_cannot_become_canonical()
    {
        Assert.Contains("SYNTHETIC", ShariahMethodologyDefinition.SyntheticKeyPrefix, StringComparison.Ordinal);
        Assert.Contains("TEST", ShariahMethodologyDefinition.SyntheticKeyPrefix, StringComparison.Ordinal);

        // No shipping assembly references the fixtures: they live in the test project, so the
        // strongest form of the guarantee is that the domain has no path to them at all.
        Assert.DoesNotContain(
            DomainAssembly.GetTypes(),
            type => type.Name.Contains("Synthetic", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The compliance context ships no methodology instance at all.
    /// </summary>
    /// <remarks>
    /// There is no catalogue, no default and no "commonly used" profile. While no authoritative
    /// source is sealed, the honest number of shipped methodologies is zero, and a default that
    /// existed would eventually be executed.
    /// </remarks>
    [Fact]
    public void No_methodology_instance_ships_while_no_source_is_sealed()
    {
        var instances = ShariahTypes()
            .SelectMany(type => type
                .GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(property => property.PropertyType == typeof(ShariahMethodologyDefinition))
                .Select(property => $"{type.Name}.{property.Name}"))
            .ToList();

        Assert.True(
            instances.Count == 0,
            "A shipped methodology would be executable, and no authoritative source is sealed. "
            + "Found: " + string.Join(", ", instances));
    }

    // ---- fail closed ---------------------------------------------------------------------------

    /// <summary>Every default in the subsystem is the refusing value.</summary>
    /// <remarks>
    /// Checked by reflection over every enum in the namespace rather than by listing them, so an
    /// enum added later whose zero value means "allowed" fails without anybody remembering this
    /// test exists.
    /// </remarks>
    [Fact]
    public void Every_default_enum_value_fails_closed()
    {
        var permissive = new[]
        {
            "Eligible", "Yes", "Permitted", "Allowed", "NoObjection", "Approved", "Pass",
            "StructurePermissible", "Ready", "Compliant", "Permissible",
        };

        foreach (var type in ShariahTypes().Where(type => type.IsEnum))
        {
            var zero = Enum.GetName(type, Activator.CreateInstance(type)!);

            Assert.NotNull(zero);

            Assert.DoesNotContain(
                permissive,
                name => string.Equals(name, zero, StringComparison.Ordinal));
        }
    }

    /// <summary>Automatic investability is derived from eligibility and cannot be assigned.</summary>
    [Fact]
    public void Auto_investability_cannot_be_set_independently_of_eligibility()
    {
        var auto = typeof(CompanyShariahAssessment)
            .GetProperty(nameof(CompanyShariahAssessment.AutoInvestable))!;

        Assert.Null(auto.SetMethod);

        // An assessment can only come from the aggregator: no public constructor, and the only
        // public factory is Aggregate, which computes both fields together.
        Assert.Empty(typeof(CompanyShariahAssessment)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        var factories = typeof(CompanyShariahAssessment)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(CompanyShariahAssessment))
            .Select(method => method.Name)
            .ToList();

        Assert.Equal<string>([nameof(CompanyShariahAssessment.Aggregate)], factories);
    }

    /// <summary>A screen result cannot be manufactured from outside the engine.</summary>
    [Fact]
    public void A_screen_result_can_only_come_from_the_engine()
    {
        foreach (var type in new[] { typeof(FinancialScreenResult), typeof(BusinessActivityResult) })
        {
            Assert.Empty(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));

            Assert.DoesNotContain(
                type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly),
                method => method.ReturnType == type);
        }
    }

    // ---- nothing can override the veto -------------------------------------------------------------

    /// <summary>The Shariah layer holds no override, exemption or bypass of any kind.</summary>
    /// <remarks>
    /// Named for the shapes an override takes. A gate with an escape hatch is a gate whose
    /// refusals are advisory, and the one thing this layer must never be is advisory.
    /// </remarks>
    [Fact]
    public void Nothing_in_the_shariah_layer_offers_an_override()
    {
        var banned = new[]
        {
            "Override", "Bypass", "Force", "Waive", "Exempt", "Suppress", "Ignore", "Disable",
            "SkipShariah", "Unsafe",
        };

        var offenders = ShariahTypes()
            .SelectMany(type => type
                .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(member => $"{type.Name}.{member.Name}"))
            .Concat(ShariahTypes()
                .Where(type => type.IsEnum)
                .SelectMany(type => Enum.GetNames(type).Select(name => $"{type.Name}.{name}")))
            .Where(name => banned.Any(word => name.Split('.').Last().Contains(word, StringComparison.Ordinal)))
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    /// <summary>No AI or autonomy type can reach the Shariah layer.</summary>
    /// <remarks>
    /// <para>
    /// The dependency runs one way and must stay that way. An agent, an autonomy grant or a
    /// promotion warrant that could construct or influence an assessment would be able to grant
    /// itself a permission the whole subsystem exists to withhold.
    /// </para>
    /// </remarks>
    [Fact]
    public void No_ai_or_autonomy_type_can_influence_a_shariah_result()
    {
        var shariah = ShariahTypes().ToHashSet();

        var offenders = DomainAssembly
            .GetTypes()
            .Where(type => type.Namespace is { } ns
                && (ns.StartsWith("AI.Investment.Domain.Ai", StringComparison.Ordinal)
                    || ns.StartsWith("AI.Investment.Domain.Autonomy", StringComparison.Ordinal)))
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => shariah.Contains(x.referenced))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        // And the reverse: the Shariah layer names no agent, model or prompt, so no ruling can be
        // produced by asking one.
        var banned = new[] { "Agent", "Llm", "OpenAi", "Anthropic", "Completion", "Prompt", "ChatModel" };

        var reached = ShariahTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => x.referenced.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .ToList();

        Assert.True(reached.Count == 0, "Found: " + string.Join(", ", reached));
    }

    /// <summary>
    /// The Shariah gate is a veto and never an authorisation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Its permissive outcome is named <c>NoObjection</c> rather than <c>Approved</c>, and the
    /// distinction is load-bearing: the existing <see cref="PolicyEngine"/> chain still has to run
    /// afterwards, and a compliance layer whose pass reads as permission would eventually be
    /// treated as one.
    /// </para>
    /// <para>
    /// The gate is deliberately not yet wired into <see cref="PolicyEngine"/>, because
    /// <see cref="Capability.FinancialExecution"/> is already refused structurally and there is no
    /// execution path to gate. What is asserted here is that the refusal still stands, so no
    /// order can be placed while the veto is unwired.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_gate_is_a_veto_and_execution_remains_structurally_refused()
    {
        Assert.Contains(
            Enum.GetNames<ShariahGateOutcome>(),
            name => string.Equals(name, "NoObjection", StringComparison.Ordinal));

        Assert.DoesNotContain(
            Enum.GetNames<ShariahGateOutcome>(),
            name => name.Contains("Approv", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Authoris", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Permit", StringComparison.OrdinalIgnoreCase));

        // The execution path the gate will eventually guard is still closed by PolicyEngine, so
        // nothing can execute in the window before the veto is wired in.
        Assert.Contains(
            typeof(PolicyEngine).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.IsLiteral)
                .Select(field => (string)field.GetValue(null)!),
            value => value == "policy.financial-execution-unavailable@1");
    }

    // ---- separation of layers --------------------------------------------------------------------------

    /// <summary>Company, instrument and transaction eligibility are three separate types.</summary>
    [Fact]
    public void Company_instrument_and_transaction_eligibility_are_separate()
    {
        Assert.NotEqual(typeof(ShariahEligibility), typeof(InstrumentEligibility));
        Assert.NotEqual(typeof(InstrumentEligibility), typeof(TransactionEligibility));

        // The gate takes all three, so none can be inferred from another.
        var parameters = typeof(ShariahExecutionGate)
            .GetMethod(nameof(ShariahExecutionGate.Evaluate))!
            .GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToList();

        Assert.Contains(typeof(CompanyShariahAssessment), parameters);
        Assert.Contains(typeof(InstrumentEligibility), parameters);
        Assert.Contains(typeof(TransactionEligibility), parameters);
    }

    // ---- no sector, no leakage, no provider, no persistence ----------------------------------------------

    /// <summary>
    /// Current sector and industry cannot become a historical religious ruling.
    /// </summary>
    /// <remarks>
    /// <c>Company.Sector</c> is current-state descriptive data with no membership history. A
    /// screen that read it would date a 2026 classification to a 2022 cutoff, and the resulting
    /// "historical" eligibility would be a projection wearing a timestamp. The activity screen
    /// consumes explicit evidence carrying its own publication instant instead.
    /// </remarks>
    [Fact]
    public void Current_sector_classification_cannot_reach_a_shariah_screen()
    {
        var offenders = ShariahTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => x.referenced == typeof(Company) || x.referenced == typeof(CompanyId))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        // The activity evidence carries its own publication instant, which is what makes the
        // point-in-time filter possible at all.
        Assert.NotNull(typeof(BusinessActivityEvidence)
            .GetProperty(nameof(BusinessActivityEvidence.PublishedAtUtc)));
    }

    /// <summary>The compliance layer is pure: no database, clock, provider or model.</summary>
    [Fact]
    public void The_compliance_layer_is_pure()
    {
        var banned = new[]
        {
            "DbContext", "DbSet", "HttpClient", "IDataProvider", "IClock", "Npgsql",
            "Repository", "Store", "UnitOfWork",
        };

        var offenders = ShariahTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => x.referenced.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    /// <summary>Nothing a Shariah digest hashes can be a surrogate key or an execution instant.</summary>
    [Fact]
    public void No_shariah_type_binds_a_surrogate_key()
    {
        var banned = new[] { "Guid", "ClaimId", "ObservationId", "RunId", "CorrelationId", "SecurityId" };

        var offenders = ShariahTypes()
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => banned.Any(name => string.Equals(x.referenced.Name, name, StringComparison.Ordinal)))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));
    }

    /// <summary>The compliance layer produces no ranking, score, order or position.</summary>
    [Fact]
    public void The_compliance_layer_produces_no_investment_output()
    {
        // "Capital" alone is not banned: market capitalisation is a denominator several
        // methodologies use, and the concept has to be nameable for a screen to require it. What
        // is banned is capital being deployed.
        var banned = new[]
        {
            "Buy", "Sell", "Trade", "Order", "Position", "Portfolio", "Allocation", "Rank",
            "Score", "ExpectedReturn", "Profit", "CapitalDeployment", "DeployCapital",
        };

        var offenders = ShariahTypes()
            .SelectMany(type => type
                .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(member => $"{type.Name}.{member.Name}")
                .Append(type.Name))
            .Distinct(StringComparer.Ordinal)
            .Where(name => banned.Any(word => name.Split('.').Last().Contains(word, StringComparison.Ordinal)))
            .ToList();

        Assert.True(offenders.Count == 0, "Found: " + string.Join(", ", offenders));

        // And the research ranking layer knows nothing about compliance either: the two are
        // joined by a later stage, not by one reaching into the other.
        var shariah = ShariahTypes().ToHashSet();

        var rankingOffenders = DomainAssembly
            .GetTypes()
            .Where(type => string.Equals(type.Namespace, Int1cRankingRuleTests.RankingNamespace, StringComparison.Ordinal))
            .SelectMany(type => Int1aResearchRuleTests.Referenced(type).Select(referenced => new { type, referenced }))
            .Where(x => shariah.Contains(x.referenced))
            .Select(x => $"{x.type.Name} -> {x.referenced.Name}")
            .ToList();

        Assert.True(rankingOffenders.Count == 0, "Found: " + string.Join(", ", rankingOffenders));
    }

    /// <summary>The compliance layer is in the domain, not in a delivery project.</summary>
    [Fact]
    public void The_compliance_layer_is_where_the_architecture_placed_it()
    {
        Assert.NotEmpty(ShariahTypes());

        Assert.All(
            new[]
            {
                typeof(ShariahMethodologyDefinition), typeof(FinancialScreenRule),
                typeof(BusinessActivityRule), typeof(ShariahScreenEngine),
                typeof(CompanyShariahAssessment), typeof(ShariahExecutionGate),
                typeof(ShariahReadinessCensus),
            },
            type =>
            {
                Assert.Equal(ShariahNamespace, type.Namespace);
                Assert.Equal("AI.Investment.Domain", type.Assembly.GetName().Name);
            });
    }
}
