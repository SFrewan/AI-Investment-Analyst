using System.Text;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// The two repairs SHAR-DATA-1D's flake gate required, held in place deterministically.
/// </summary>
public sealed class TestHostConfigurationTests
{
    /// <summary>
    /// No file configuration source of a real test host reloads on change, so no file-system watcher
    /// exists to race on parallel teardown.
    /// </summary>
    [Fact]
    public void A_test_host_starts_no_configuration_file_watchers()
    {
        Assert.Equal("false", Environment.GetEnvironmentVariable(TestHostConfiguration.ReloadVariable));

        using var factory = new ApiFactory();

        var root = Assert.IsAssignableFrom<IConfigurationRoot>(factory.Services.GetRequiredService<IConfiguration>());
        var fileSources = root.Providers.OfType<FileConfigurationProvider>().Select(p => p.Source).ToList();

        Assert.NotEmpty(fileSources);
        Assert.All(fileSources, source => Assert.False(source.ReloadOnChange, source.Path));
    }

    /// <summary>Only a sharing or lock violation is treated as transient.</summary>
    [Fact]
    public void Only_sharing_and_lock_violations_are_transient()
    {
        Assert.True(ExternalRawEvidenceStore.IsTransientSharingViolation(new IOException("x", unchecked((int)0x80070020))));
        Assert.True(ExternalRawEvidenceStore.IsTransientSharingViolation(new IOException("x", unchecked((int)0x80070021))));
        Assert.False(ExternalRawEvidenceStore.IsTransientSharingViolation(new IOException("disk full", unchecked((int)0x80070070))));
        Assert.False(ExternalRawEvidenceStore.IsTransientSharingViolation(new FileNotFoundException("gone")));
        Assert.False(ExternalRawEvidenceStore.IsTransientSharingViolation(new IOException("generic")));
    }

    /// <summary>A lock held briefly by another handle is waited out, and the object still verifies.</summary>
    [Fact]
    public async Task A_briefly_held_object_is_read_back_once_released()
    {
        var (store, root, destination, payload) = await Seeded("brief");

        try
        {
            var holder = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var release = Task.Run(async () =>
            {
                await Task.Delay(60);
                await holder.DisposeAsync();
            });

            var result = await store.WriteAsync(payload);

            await release;

            Assert.Equal(RawEvidenceWriteOutcome.Reused, result.Outcome);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A lock that outlasts every attempt still fails closed: nothing is assumed durable.</summary>
    [Fact]
    public async Task A_persistently_held_object_still_fails_closed()
    {
        var (store, root, destination, payload) = await Seeded("held");

        try
        {
            using (new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAsync<RawEvidencePersistenceException>(() => store.WriteAsync(payload));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(ExternalRawEvidenceStore Store, string Root, string Destination, byte[] Payload)> Seeded(string probe)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ai-investment-dom3f", Guid.NewGuid().ToString("n"));
        var store = new ExternalRawEvidenceStore(Options.Create(new RawEvidenceOptions { ExternalRootPath = root }));
        var payload = Encoding.UTF8.GetBytes("{\"probe\":\"" + probe + "\"}");
        var written = await store.WriteAsync(payload);

        return (store, root, written.Address.ResolveAgainst(root), payload);
    }
}
