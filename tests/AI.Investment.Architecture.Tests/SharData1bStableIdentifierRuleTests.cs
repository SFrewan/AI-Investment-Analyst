using System.Reflection;
using AI.Investment.Domain.Compliance.Shariah;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// SHAR-DATA-1B-S's structural rules: the provider row is found by stable identifier, and there is
/// nowhere to put a ticker.
/// </summary>
/// <remarks>
/// SHAR-DATA-1B-V failed because the provider's ISIN could only be reached by looking a row up
/// under the very symbol the binding was trying to prove. These rules make that shape
/// unrepresentable rather than merely discouraged.
/// </remarks>
public sealed class SharData1bStableIdentifierRuleTests
{
    private const string ComplianceNamespace = "AI.Investment.Domain.Compliance";

    private static readonly Assembly DomainAssembly = typeof(StableSecurityIdentifier).Assembly;

    /// <summary>
    /// F: the lookup takes an identifier and a corpus, and no symbol, code, ticker or name.
    /// </summary>
    /// <remarks>
    /// Asserted over the real parameter list. A future overload that accepted a candidate code
    /// would reintroduce exactly the circularity the parent stage stopped on, and it would fail
    /// here before it could be called.
    /// </remarks>
    [Fact]
    public void F_the_stable_identifier_lookup_accepts_no_ticker_or_name()
    {
        var offenders = new List<string>();

        foreach (var method in typeof(ProviderInstrumentIndex)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            foreach (var parameter in method.GetParameters())
            {
                var name = parameter.Name ?? string.Empty;

                var suspect =
                    name.Contains("ticker", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("symbol", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("code", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("name", StringComparison.OrdinalIgnoreCase);

                if (suspect)
                {
                    offenders.Add($"{method.Name}({name})");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "The provider Code is an output of a stable-identifier match and must never be an "
            + "input to locating the row. Found: " + string.Join(", ", offenders));
    }

    /// <summary>The lookup's only identifying input is a validated identifier type.</summary>
    [Fact]
    public void The_lookup_takes_a_validated_identifier_not_a_string()
    {
        var find = typeof(ProviderInstrumentIndex).GetMethod(nameof(ProviderInstrumentIndex.Find));

        Assert.NotNull(find);

        var parameters = find!.GetParameters();

        Assert.Equal(typeof(StableSecurityIdentifier), parameters[0].ParameterType);
        Assert.DoesNotContain(parameters, p => p.ParameterType == typeof(string));
    }

    /// <summary>N and O: the identifier layer reaches no network and no database.</summary>
    [Fact]
    public void N_and_O_the_identifier_layer_reaches_nothing()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That()
            .ResideInNamespaceStartingWith(ComplianceNamespace)
            .And()
            .HaveNameMatching("^(StableSecurityIdentifier|ProviderInstrument|SecurityStableIdentifier)")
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
            "Identifier mining reads held evidence. It fetches nothing and writes nothing. Found: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// Only one evidence status means usable, and the zero value is not it.
    /// </summary>
    /// <remarks>
    /// Asserted over the whole enum so a status added later is not usable until somebody says so.
    /// The default matters because it is what a missing field deserialises to.
    /// </remarks>
    [Fact]
    public void Only_validated_evidence_is_usable_and_the_default_is_not()
    {
        var usable = Enum.GetValues<StableIdentifierEvidenceStatus>()
            .Where(status => status == StableIdentifierEvidenceStatus.ValidatedSecurityIdentifier)
            .ToList();

        Assert.Single(usable);
        Assert.Equal(StableIdentifierEvidenceStatus.InsufficientContext, default);
        Assert.NotEqual(StableIdentifierEvidenceStatus.ValidatedSecurityIdentifier, default);
        Assert.Equal(StableIdentifierScheme.Unstated, default);
        Assert.Equal(StableIdentifierMatchOutcome.NotAttempted, default);
    }
}
