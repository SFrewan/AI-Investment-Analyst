using System.Reflection;
using AI.Investment.Application.Abstractions;
using AI.Investment.Application.Evidence;
using AI.Investment.Application.Normalization;
using AI.Investment.Domain.Companies;
using AI.Investment.Domain.Evidence;
using AI.Investment.Infrastructure.Normalization;
using AI.Investment.Infrastructure.Persistence;
using AI.Investment.Infrastructure.Persistence.Repositories;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The boundaries of the F6w evidence-landing foundation.
/// </summary>
/// <remarks>
/// <para>
/// Four failure modes are worth a rule each. The first is AI: a model that selected a filing, classified a
/// statement or satisfied a rule would put judgement where the F6v contract requires a named deterministic
/// rule. The second is reach: a rule that touched a store, a socket or a provider could not be replayed.
/// The third is persistence arriving quietly - a configuration or <c>DbSet</c> for filing evidence that no
/// gate authorised. The fourth is a competing model: a second landing store beside the existing evidence
/// spine, or a type whose name claims resolution the contract says is unavailable.
/// </para>
/// </remarks>
public sealed class EvidenceLandingRuleTests
{
    private const string LandingNamespace = "AI.Investment.Application.Evidence";

    private static readonly Assembly ApplicationAssembly = typeof(GateSixResolutionContract).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(AppDbContext).Assembly;
    private static readonly Assembly DomainAssembly = typeof(Company).Assembly;

    [Fact]
    public void The_landing_rules_depend_on_no_ai_no_network_no_store_no_provider_and_no_acquisition()
    {
        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace(LandingNamespace)
            .ShouldNot()
            .HaveDependencyOnAny(
                "AI.Investment.Application.Ai",
                "AI.Investment.Domain.Ai",
                "AI.Investment.Application.Ingestion",
                "AI.Investment.Application.Actions",
                "AI.Investment.Application.Approvals",
                "AI.Investment.Application.Abstractions",
                "System.Net",
                "System.Net.Http",
                "System.IO",
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "Microsoft.Extensions.Logging")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "The evidence-landing rules must be pure and model-free: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void The_filing_document_parser_reaches_no_network_no_store_no_provider_and_no_ai()
    {
        var result = Types.InAssembly(InfrastructureAssembly)
            .That().HaveName(nameof(SecFilingDocumentEvidenceParser))
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Net.Http",
                "System.Net.Sockets",
                "System.IO",
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "AI.Investment.Infrastructure.Ingestion",
                "AI.Investment.Infrastructure.Persistence",
                "AI.Investment.Infrastructure.Ai",
                "AI.Investment.Application.Ai")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "The parser must be a pure function of bytes and a pointer: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void No_confidence_or_ai_output_type_appears_on_any_landing_type()
    {
        var offenders = ApplicationAssembly.GetTypes()
            .Where(t => t.Namespace == LandingNamespace)
            .SelectMany(t => t.GetProperties().Select(p => (Type: t, Property: p)))
            .Where(x => x.Property.PropertyType.Name.Contains("Confidence", StringComparison.Ordinal)
                || x.Property.PropertyType.Namespace?.Contains(".Ai", StringComparison.Ordinal) == true
                || x.Property.Name.Contains("Confidence", StringComparison.Ordinal)
                || x.Property.Name.Contains("Score", StringComparison.Ordinal))
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.True(offenders.Count == 0, "A deterministic landing rule carries no confidence or score: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Filing_evidence_adds_no_persistence_mapping_and_no_domain_model()
    {
        var configurations = InfrastructureAssembly.GetTypes()
            .Where(t => t.Name.EndsWith("Configuration", StringComparison.Ordinal))
            .Where(t => t.GetInterfaces().Any(i => i.IsGenericType
                && i.GetGenericArguments().Any(a => a.Namespace == LandingNamespace)))
            .Select(t => t.Name)
            .ToList();

        Assert.Empty(configurations);

        Assert.DoesNotContain(
            typeof(AppDbContext).GetProperties().Select(p => p.PropertyType.GetGenericArguments().FirstOrDefault()?.Namespace),
            ns => ns == LandingNamespace);

        var domainNames = DomainAssembly.GetTypes().Select(t => t.Name).ToList();

        Assert.DoesNotContain(domainNames, n =>
            n.Contains("FilingEvidence", StringComparison.Ordinal)
            || n.Contains("IssuerEvent", StringComparison.Ordinal));
    }

    /// <summary>
    /// The landing rules own no corporate-action model, and cannot reach the one that exists.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This replaces a blanket ban on the name <c>CorporateAction</c> appearing anywhere in
    /// the Domain.</strong> That ban was right when it was written and had stopped being right by
    /// the time it failed. Its purpose, stated in this class's own remarks, is to prevent "a
    /// competing model ... or a type whose name claims resolution the contract says is unavailable"
    /// - and at F6w no corporate-action contract existed, so any such type would have been exactly
    /// that. DOM-1 is the stage that supplies the contract: the master architecture lists
    /// <c>Domain/CorporateActions</c> as a target namespace and marks <c>CorporateAction</c> as an
    /// authoritative concept, so the type is now the contract rather than a claim that outruns one.
    /// </para>
    /// <para>
    /// What the rule was actually protecting is kept, and tightened. The landing namespace must
    /// still own no corporate-action type of its own, and must not depend on the one in the Domain -
    /// a filing-evidence rule that reached for corporate actions would be inferring an issuer event
    /// from a filing, which is the inference the evidence contract does not support.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_landing_namespace_owns_no_corporate_action_model_and_cannot_reach_one()
    {
        var landingTypes = ApplicationAssembly.GetTypes()
            .Where(t => t.Namespace == LandingNamespace)
            .Select(t => t.Name)
            .ToList();

        // The landing namespace owns the CANDIDATE contract - CorporateActionCandidate, its verdict,
        // its refusals and its rule - and that is F6v's design, not a leak. What it must not own is a
        // persisted entity: a second CorporateAction beside the Domain's would be the competing model
        // this class exists to prevent.
        Assert.DoesNotContain(landingTypes, n => string.Equals(n, "CorporateAction", StringComparison.Ordinal));

        var result = Types.InAssembly(ApplicationAssembly)
            .That().ResideInNamespace(LandingNamespace)
            .ShouldNot()
            .HaveDependencyOn("AI.Investment.Domain.CorporateActions")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "A filing-evidence landing rule that reached for corporate actions would be inferring "
            + "an issuer event from a filing. Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// F7: the persistence adapter for landed evidence is named for what it lands, and the single-determination rule
    /// still holds with it present.
    /// </summary>
    [Fact]
    public void The_landing_store_persists_the_existing_determination_under_a_name_that_is_not_a_second_model()
    {
        var store = typeof(EfFilingEvidenceLandingStore);

        Assert.True(typeof(IFilingEvidenceLandingStore).IsAssignableFrom(store));
        Assert.DoesNotContain("Determination", store.Name, StringComparison.Ordinal);
        Assert.DoesNotContain("Determination", typeof(IFilingEvidenceLandingStore).Name, StringComparison.Ordinal);

        Assert.DoesNotContain(
            InfrastructureAssembly.GetTypes().Concat(DomainAssembly.GetTypes()),
            t => t.Name.Contains("Determination", StringComparison.Ordinal)
                && !t.Name.EndsWith("Configuration", StringComparison.Ordinal)
                && t.Namespace?.Contains("Migrations", StringComparison.Ordinal) != true
                && t != typeof(Determination)
                && t != typeof(DeterminationId));
    }

    /// <summary>
    /// F7: landing reaches the archive, the store and the gateway, and nothing that talks to a vendor, a model or a
    /// dashboard.
    /// </summary>
    [Fact]
    public void The_landing_path_depends_on_no_network_no_provider_no_ai_and_no_dashboard()
    {
        var landingTypes = new[]
        {
            typeof(FilingDocumentLanding),
            typeof(FilingEvidenceLandingPlanner),
            typeof(SecFilingDocumentEvidenceReader),
            typeof(EfFilingEvidenceLandingStore),
        };

        var selected = Types.InAssemblies([ApplicationAssembly, InfrastructureAssembly])
            .That().HaveNameMatching("^(" + string.Join("|", landingTypes.Select(t => t.Name)) + ")$")
            .GetTypes()
            .Count();

        Assert.Equal(landingTypes.Length, selected);

        var result = Types.InAssemblies([ApplicationAssembly, InfrastructureAssembly])
            .That().HaveNameMatching("^(" + string.Join("|", landingTypes.Select(t => t.Name)) + ")$")
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Net",
                "System.Net.Http",
                "System.Net.Sockets",
                "AI.Investment.Infrastructure.Ingestion.Providers",
                "AI.Investment.Application.Ingestion",
                "AI.Investment.Application.Ai",
                "AI.Investment.Infrastructure.Ai",
                "AI.Investment.Dashboard")
            .GetResult();

        Assert.True(result.IsSuccessful, "The landing path must not reach a network, provider, model or dashboard: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>F7: the narrow filing-document observation guard exists, beside the determination guard.</summary>
    [Fact]
    public void An_append_only_guard_rule_exists_for_filing_document_observations()
    {
        var predicate = typeof(AppDbContext).GetMethod("IsFilingDocumentObservationRecord", BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(predicate);
        Assert.Equal(typeof(bool), predicate.ReturnType);
    }

    /// <summary>F7 must not change Gate-6: the coverage evaluation reads no landed evidence.</summary>
    [Fact]
    public void Gate_six_coverage_evaluation_does_not_depend_on_filing_evidence()
    {
        var result = Types.InAssembly(DomainAssembly)
            .That().ResideInNamespace("AI.Investment.Domain.Coverage")
            .ShouldNot()
            .HaveDependencyOnAny("AI.Investment.Domain.Evidence.Determination", "AI.Investment.Application", "AI.Investment.Infrastructure")
            .GetResult();

        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }

    /// <summary>
    /// F8.3: candidate-explanation classification reads parsed evidence and a company binding, and reaches nothing that
    /// could move Gate 6, adjust a price, or create a security, listing or corporate action.
    /// </summary>
    [Fact]
    public void Candidate_explanation_classification_reaches_no_gate_six_evaluator_security_listing_store_or_provider()
    {
        var types = new[]
        {
            typeof(CandidateExplanationClassifier),
            typeof(CandidateExplanationClassification),
            typeof(CandidateExplanationSet),
            typeof(CandidateExplanationStatus),
        };

        var selected = Types.InAssembly(ApplicationAssembly)
            .That().HaveNameMatching("^(" + string.Join("|", types.Select(t => t.Name)) + ")$")
            .GetTypes()
            .Count();

        Assert.Equal(types.Length, selected);

        var result = Types.InAssembly(ApplicationAssembly)
            .That().HaveNameMatching("^(" + string.Join("|", types.Select(t => t.Name)) + ")$")
            .ShouldNot()
            .HaveDependencyOnAny(
                "AI.Investment.Domain.Coverage",
                "AI.Investment.Domain.Opportunities",
                "AI.Investment.Domain.Securities",
                "AI.Investment.Domain.Evidence",
                "AI.Investment.Domain.Observations",
                "AI.Investment.Application.Evidence.ListingEventCandidate",
                "AI.Investment.Application.Evidence.CorporateActionCandidate",
                "AI.Investment.Application.Evidence.SecurityBindingRule",
                "AI.Investment.Application.Evidence.FilingEvidenceLandingPlanner",
                "AI.Investment.Infrastructure",
                "Microsoft.EntityFrameworkCore",
                "System.Net")
            .GetResult();

        Assert.True(result.IsSuccessful, "Candidate-explanation classification must stay downstream and record nothing: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void No_landing_type_or_state_claims_resolution_attribution_or_reconciliation()
    {
        // Type names and the state enums are where a breach state would be expressed. Identity-binding and
        // validation reasons (the *Failure and *Refusal enums, "IsResolved", "NoResolvedIdentifierAssertion")
        // describe whether a company or security was identified, which is a different question from
        // resolving a Gate-6 breach, and are not checked here.
        var types = ApplicationAssembly.GetTypes().Where(t => t.Namespace == LandingNamespace).ToList();

        var names = types.Select(t => t.Name)
            .Concat(types
                .Where(t => t.IsEnum
                    && !t.Name.EndsWith("Failure", StringComparison.Ordinal)
                    && !t.Name.EndsWith("Refusal", StringComparison.Ordinal))
                .SelectMany(Enum.GetNames))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.DoesNotContain(names, n =>
            n.Contains("Resolved", StringComparison.Ordinal)
            || n.Contains("Resolution", StringComparison.Ordinal) && !n.Equals(nameof(GateSixResolutionContract), StringComparison.Ordinal)
            || n.Contains("Attribution", StringComparison.Ordinal)
            || n.Contains("Reconcil", StringComparison.Ordinal)
            || n.Contains("Explained", StringComparison.Ordinal));
    }
}
