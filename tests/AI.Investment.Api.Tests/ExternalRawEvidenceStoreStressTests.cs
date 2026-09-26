using System.Text;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace AI.Investment.Api.Tests;

/// <summary>
/// Repeats the concurrent-identical-write scenario many times, so a race that shows up once in a
/// few suite runs shows up here on demand.
/// </summary>
/// <remarks>
/// Gated, because it writes and removes thousands of files. SHAR-DATA-1D's flake gate caught
/// <c>Concurrent_identical_writes_converge_on_one_object</c> failing once in five runs with a
/// sharing violation on read-back; this is the harness that reproduced it and proves the repair.
/// </remarks>
public sealed class ExternalRawEvidenceStoreStressTests
{
    internal const string GateVariable = "AIINV_RAW_STORE_STRESS";

    private readonly ITestOutputHelper _output;

    public ExternalRawEvidenceStoreStressTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task Concurrent_identical_writes_converge_every_time()
    {
        Skip.IfNot(
            string.Equals(Environment.GetEnvironmentVariable(GateVariable), "1", StringComparison.Ordinal),
            $"The raw store stress run is off. Set {GateVariable}=1.");

        const int Iterations = 400;
        const int Writers = 16;

        var failures = new List<string>();
        var parent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ai-investment-stress", Guid.NewGuid().ToString("n"));

        try
        {
            for (var i = 0; i < Iterations; i++)
            {
                var root = Path.Combine(parent, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var store = new ExternalRawEvidenceStore(Options.Create(new RawEvidenceOptions { ExternalRootPath = root }));
                var payload = Encoding.UTF8.GetBytes("{\"probe\":\"stress-" + i + "\"}");

                try
                {
                    await Task.WhenAll(Enumerable.Range(0, Writers).Select(_ => Task.Run(() => store.WriteAsync(payload))));

                    if (Directory.GetFiles(root, "*.raw", SearchOption.AllDirectories).Length != 1
                        || Directory.GetFiles(root, "*.tmp-*", SearchOption.AllDirectories).Length != 0)
                    {
                        failures.Add(i + ": did not converge on exactly one object");
                    }
                }
                catch (Exception exception)
                {
                    failures.Add(i + ": " + exception.GetType().Name + ": " + exception.Message
                        + (exception.InnerException is { } inner ? " <- " + inner.GetType().Name + ": " + inner.Message : string.Empty));
                }
            }
        }
        finally
        {
            if (Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }
        }

        _output.WriteLine($"iterations {Iterations}, writers {Writers}, failures {failures.Count}");

        foreach (var failure in failures.Take(10))
        {
            _output.WriteLine("  " + failure);
        }

        Assert.Empty(failures);
    }
}
