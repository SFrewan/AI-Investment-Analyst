using System.Reflection;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Design;
using NetArchTest.Rules;
using Xunit;

namespace AI.Investment.Architecture.Tests;

/// <summary>
/// The design-time targeting guard must protect the EF tooling and must not reach the running
/// application. That separation is asserted structurally here rather than argued in a comment.
/// </summary>
/// <remarks>
/// <para>
/// The guard in <see cref="DesignTimeTargetPolicy"/> refuses to let the EF tooling target the
/// evidence database without a two-part opt-in. Applied in the wrong place it would be a new way
/// for the API to fail to start, which is a worse defect than the one it fixes. These tests pin
/// both halves of the requirement: the guard IS wired into the design-time path, and it is reachable
/// from nowhere else.
/// </para>
/// <para>
/// A structural test rather than a heuristic about who is calling, which is what makes the
/// separation trustworthy: <see cref="DesignTimeDbContextFactory"/> is constructed by the EF tooling
/// and by nothing in the composition root, so a rule about which types may depend on the policy is
/// a rule about when the policy can run.
/// </para>
/// </remarks>
public sealed class DesignTimeTargetRuleTests
{
    private static readonly Assembly InfrastructureAssembly = typeof(AppDbContext).Assembly;
    private static readonly Assembly ApiAssembly = typeof(AI.Investment.Api.Program).Assembly;

    private static readonly string PolicyName = typeof(DesignTimeTargetPolicy).FullName!;

    /// <summary>
    /// The guard is actually wired in. Without this, every other test in this file would still
    /// pass against a policy nobody consults.
    /// </summary>
    [Fact]
    public void The_design_time_factory_consults_the_targeting_policy()
    {
        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(PolicyName)
            .GetTypes()
            .Select(t => t.FullName)
            .ToList();

        Assert.Contains(typeof(DesignTimeDbContextFactory).FullName, dependents);
    }

    /// <summary>
    /// CASE 10, the half that matters most: normal application startup semantics are unchanged.
    /// </summary>
    /// <remarks>
    /// <c>AddInfrastructure</c> is the composition root the API calls from <c>Program.cs</c>. If it
    /// depended on the targeting policy, launching the API against its configured production
    /// connection would start demanding a migration acknowledgement - turning a migration guard into
    /// an outage. It must not, and this is the assertion that keeps it so.
    /// </remarks>
    [Fact]
    public void The_runtime_composition_root_does_not_depend_on_the_design_time_guard()
    {
        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(PolicyName)
            .GetTypes()
            .Select(t => t.FullName)
            .ToList();

        Assert.DoesNotContain(typeof(DependencyInjection).FullName, dependents);
    }

    /// <summary>
    /// Nothing outside the design-time surface may reach the policy. Stated as an allow-list, so a
    /// future caller is a deliberate act with a red test attached rather than a quiet widening.
    /// </summary>
    [Fact]
    public void Only_the_design_time_surface_depends_on_the_targeting_policy()
    {
        var permitted = new[]
        {
            typeof(DesignTimeDbContextFactory).FullName,
            typeof(DesignTimeTargetPolicy).FullName,
            typeof(DesignTimeTargetDecision).FullName,
            typeof(DesignTimeTargetInterceptor).FullName,

            // DOM-5B, and the deliberate act this allow-list was written to require. The guarded
            // backup path borrows exactly two things: ReadDatabaseName, which is a parser, and
            // ProtectedDatabases, which it shares rather than copies so that a database becoming
            // protected also becomes the only one backup-able, and neither list can drift from the
            // other. It borrows no part of the migration decision - it has its own token, its own
            // variables and its own exit codes - and the rule below keeps it away from the runtime.
            typeof(ProductionBackupPolicy).FullName,
            typeof(ProductionBackupDecision).FullName,
        };

        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(PolicyName)
            .GetTypes()
            .Select(t => t.FullName)
            .Where(name => !permitted.Contains(name, StringComparer.Ordinal))
            .ToList();

        Assert.True(
            dependents.Count == 0,
            "Only the EF design-time surface may depend on DesignTimeTargetPolicy. Unexpected: "
            + string.Join(", ", dependents));
    }

    /// <summary>
    /// The backup policy borrows from the targeting policy without becoming part of the runtime.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The condition under which DOM-5B's entry in the allow-list above is safe, asserted rather than
    /// assumed. The hazard the design-time guard exists to prevent is a runtime path acquiring it and
    /// turning a migration guard into an outage; adding a second permitted dependent is only harmless
    /// while that second dependent stays as far from the composition root as the first.
    /// </para>
    /// <para>
    /// Nothing in <c>src/</c> calls the backup policy at all - its one caller is
    /// <c>scripts/backup-production.ps1</c>, which loads the built assembly. If that ever changes, this
    /// fails before the allow-list entry becomes a way in.
    /// </para>
    /// </remarks>
    [Fact]
    public void The_backup_policy_is_not_reachable_from_the_runtime()
    {
        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(typeof(ProductionBackupPolicy).FullName)
            .GetTypes()
            .Select(type => type.FullName)
            .Where(name => name != typeof(ProductionBackupPolicy).FullName)
            .ToList();

        Assert.True(
            dependents.Count == 0,
            "Nothing in the Infrastructure assembly may depend on ProductionBackupPolicy: its only "
            + "caller is the backup script, which loads the built assembly. Unexpected: "
            + string.Join(", ", dependents));

        Assert.DoesNotContain(typeof(DependencyInjection).FullName, dependents);

        // It also takes none of the migration decision with it. Its opt-in is its own, so an operator
        // holding one token never silently holds the other.
        Assert.NotEqual(
            DesignTimeTargetPolicy.AcknowledgementToken,
            ProductionBackupPolicy.AcknowledgementToken);

        Assert.NotEqual(
            DesignTimeTargetPolicy.AcknowledgementEnvironmentVariable,
            ProductionBackupPolicy.AcknowledgementEnvironmentVariable);
    }

    /// <summary>
    /// The connection-time half must be attached, or the tooling's <c>--connection</c> argument is a
    /// way around the factory's decision - which it demonstrably was before the interceptor existed.
    /// </summary>
    [Fact]
    public void The_design_time_factory_attaches_the_connection_interceptor()
    {
        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(typeof(DesignTimeTargetInterceptor).FullName)
            .GetTypes()
            .Select(t => t.FullName)
            .ToList();

        Assert.Contains(typeof(DesignTimeDbContextFactory).FullName, dependents);
    }

    /// <summary>
    /// The interceptor must not be attached to anything the application runs. It is design-time
    /// defence; on a runtime connection it would be a new way for the API to fail to start.
    /// </summary>
    [Fact]
    public void The_runtime_composition_root_does_not_attach_the_connection_interceptor()
    {
        var dependents = Types.InAssembly(InfrastructureAssembly)
            .That()
            .HaveDependencyOn(typeof(DesignTimeTargetInterceptor).FullName)
            .GetTypes()
            .Select(t => t.FullName)
            .ToList();

        Assert.DoesNotContain(typeof(DependencyInjection).FullName, dependents);
    }

    /// <summary>
    /// The API assembly - the running application - must not reach the guard at all.
    /// </summary>
    [Fact]
    public void The_api_assembly_does_not_depend_on_the_design_time_guard()
    {
        var dependents = Types.InAssembly(ApiAssembly)
            .That()
            .HaveDependencyOn(PolicyName)
            .GetTypes()
            .Select(t => t.FullName)
            .ToList();

        Assert.True(
            dependents.Count == 0,
            "The running application must not depend on the design-time targeting guard. Found: "
            + string.Join(", ", dependents));
    }

    /// <summary>
    /// The design-time factory is what the EF tooling goes through, and it is the only such type.
    /// Two factories would mean the guard protected whichever one EF happened to pick.
    /// </summary>
    [Fact]
    public void There_is_exactly_one_design_time_context_factory()
    {
        var factories = InfrastructureAssembly.GetTypes()
            .Concat(ApiAssembly.GetTypes())
            .Where(t => t is { IsAbstract: false, IsInterface: false })
            .Where(t => t.GetInterfaces().Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDesignTimeDbContextFactory<>)))
            .ToList();

        var single = Assert.Single(factories);
        Assert.Equal(typeof(DesignTimeDbContextFactory), single);
    }
}
