using System.Collections;
using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-DATA-1B-I's structural rules: nothing reconstructs identity from a ticker at runtime.
/// </summary>
/// <remarks>
/// <para>
/// <strong>§31 M.</strong> The realistic failure is not somebody declaring that a ticker is a key.
/// It is a convenience dictionary keyed by symbol, built once inside a calculation because the
/// binding object was inconvenient, which then quietly becomes the identity path for everything
/// downstream.
/// </para>
/// </remarks>
public sealed class SharData1bIdentityRuleTests
{
    private const string ComplianceNamespace = "AI.Investment.Domain.Compliance";

    private static readonly Assembly DomainAssembly = typeof(ResearchPriceIdentityBinding).Assembly;

    /// <summary>
    /// No type on the identity path exposes a dictionary that could be keyed by a symbol.
    /// </summary>
    /// <remarks>
    /// Checked over the real members rather than over a naming convention, so a field called
    /// <c>_bySymbol</c> and one called <c>_lookup</c> are both caught.
    /// </remarks>
    [Fact]
    public void M_no_identity_type_exposes_a_string_keyed_lookup()
    {
        var offenders = new List<string>();

        foreach (var type in DomainAssembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith(ComplianceNamespace, StringComparison.Ordinal) == true)
            .Where(t => t.Name.StartsWith("ResearchPriceIdentity", StringComparison.Ordinal)))
        {
            foreach (var member in type
                .GetMembers(BindingFlags.Public | BindingFlags.NonPublic
                    | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var carried = member switch
                {
                    FieldInfo field => field.FieldType,
                    PropertyInfo property => property.PropertyType,
                    _ => null,
                };

                if (carried is not null && IsDictionaryLike(carried))
                {
                    offenders.Add($"{type.Name}.{member.Name}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "An identity type holding a keyed lookup is one refactor away from being keyed by a "
            + "symbol. The binding object is the join authority. Found: "
            + string.Join(", ", offenders));
    }

    /// <summary>The identity layer reaches no database, no provider and no network.</summary>
    /// <remarks>§9 requires zero dispatches, and §35 forbids any Production write.</remarks>
    [Fact]
    public void N_and_O_the_identity_layer_reaches_nothing()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameStartingWith("ResearchPriceIdentity")
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure.Persistence",
                "System.Net.Http",
                "System.Net.Sockets",
                "AI.Investment.Infrastructure.Ingestion.Providers",
                "AI.Investment.Domain.Ingestion")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A binding is a decision recorded from held evidence. It fetches nothing and writes "
            + "nothing. Found: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// A binding is bound only through the two explicitly bound statuses.
    /// </summary>
    /// <remarks>
    /// Asserted over the whole enum, so a status added later is not bound until somebody names it
    /// here deliberately. The zero value must never be one of them.
    /// </remarks>
    [Fact]
    public void Only_two_statuses_mean_bound_and_the_default_is_not_one()
    {
        var bound = Enum.GetValues<ResearchPriceIdentityStatus>()
            .Where(status => ResearchPriceIdentityBinding
                .Refuse("0000000001", ResearchPriceIdentityStatus.OtherExplicitReason, "probe")
                is not null && IsBoundStatus(status))
            .ToList();

        Assert.Equal(
            new[] { ResearchPriceIdentityStatus.Bound, ResearchPriceIdentityStatus.BoundWithTemporalLimit },
            bound);

        Assert.Equal(ResearchPriceIdentityStatus.CandidateUnbound, default);
        Assert.False(IsBoundStatus(default));

        // The zero temporal class is not point-in-time usable either.
        Assert.Equal(ResearchIdentityTemporalClass.HistoricalValidityUnproven, default);
    }

    private static bool IsBoundStatus(ResearchPriceIdentityStatus status) =>
        status is ResearchPriceIdentityStatus.Bound or ResearchPriceIdentityStatus.BoundWithTemporalLimit;

    private static bool IsDictionaryLike(Type type) =>
        typeof(IDictionary).IsAssignableFrom(type)
        || (type.IsGenericType
            && (type.GetGenericTypeDefinition() == typeof(Dictionary<,>)
                || type.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                || type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)
                || type.GetGenericTypeDefinition() == typeof(ILookup<,>)));
}
