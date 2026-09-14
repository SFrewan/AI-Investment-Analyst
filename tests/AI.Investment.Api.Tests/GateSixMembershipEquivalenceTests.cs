using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That the shared Gate 6 member list is exactly the list the sealed post-batch review built.
/// </summary>
/// <remarks>
/// <para>
/// <strong>An independent reference, not the helper compared with itself.</strong> The expected digest below was
/// computed (F8.8B) by compiling the original, pre-extraction <c>PostBatchReviewTests.MembersAsync</c> - taken verbatim
/// from commit <c>a484f99</c> - in a separate program, over the identity table and sealed manifest whose SHA-256 values
/// are pinned beside it. It is SHA-256 over one canonical line per member, in the order produced:
/// <c>cik|ready-or-not-ready|symbol-or-dash|security-kind-or-dash|span-from|span-to</c>, dates <c>yyyy-MM-dd</c>.
/// </para>
/// <para>
/// Files only, no store. The reference holds only for those exact input bytes: if either file differs, the test skips
/// and says so rather than passing or failing on data it was not pinned against.
/// </para>
/// </remarks>
public sealed class GateSixMembershipEquivalenceTests
{
    private const string IdentitySha256 = "af047f60af49bc99eaaac601aa075ac765f168a866ffd7fa6910ee2b87dfba50";
    private const string ManifestSha256 = "c3667215b1e28c2093ed430e7ade180c40dfe616aef1f8d64e485721938f68db";

    /// <summary>The original builder's output over those inputs: 400 members, 355 ready.</summary>
    private const string OriginalBuilderDigest = "c9bfb59fb3c03e171bd9989430006cf9a32d361dac6d5ffae0019dbe642e96e5";

    private const int OriginalBuilderMembers = 400;
    private const int OriginalBuilderReady = 355;

    private static readonly DateTime WindowStart = new(2021, 9, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2026, 8, 31, 0, 0, 0, DateTimeKind.Utc);

    [SkippableFact]
    public async Task The_shared_member_list_equals_the_original_post_batch_review_member_list()
    {
        var identityPath = Universe.RepositoryPath("artifacts", "universe", "identity-sample400.json");
        var manifestPath = Universe.RepositoryPath("declarations", "universe-sample400-2021-2026.json");

        Skip.IfNot(File.Exists(identityPath) && File.Exists(manifestPath), "The local identity table or sealed manifest is absent.");
        Skip.IfNot(
            Sha256(File.ReadAllBytes(identityPath)) == IdentitySha256 && Sha256(File.ReadAllBytes(manifestPath)) == ManifestSha256,
            "The identity table or manifest differs from the bytes the original builder's reference was computed over.");

        var members = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        var lines = members.Select(m => string.Join('|',
            m.Cik,
            m.Ready ? "ready" : "not-ready",
            m.Symbol ?? "-",
            m.SecurityKind ?? "-",
            m.SpanFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            m.SpanTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

        Assert.Equal(OriginalBuilderMembers, members.Count);
        Assert.Equal(OriginalBuilderReady, members.Count(m => m.Ready));
        Assert.Equal(OriginalBuilderDigest, Sha256(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    /// <summary>The review's own builder is the shared one, field for field - so the pin above covers it too.</summary>
    [SkippableFact]
    public async Task The_post_batch_review_delegates_to_the_shared_member_list()
    {
        Skip.IfNot(
            File.Exists(Universe.RepositoryPath("artifacts", "universe", "identity-sample400.json"))
            && File.Exists(Universe.RepositoryPath("declarations", "universe-sample400-2021-2026.json")),
            "The local identity table or sealed manifest is absent.");

        var method = typeof(PostBatchReviewTests).GetMethod("MembersAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        var task = (Task)method!.Invoke(null, null)!;
        await task;

        var review = ((System.Collections.IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!).Cast<object>().ToList();
        var shared = await GateSixMembership.LoadAsync(WindowStart, WindowEnd);

        Assert.Equal(shared.Count, review.Count);

        foreach (var (s, r) in shared.Zip(review))
        {
            var type = r.GetType();
            Assert.Equal(s.Cik, type.GetProperty("Cik")!.GetValue(r));
            Assert.Equal(s.Ready, type.GetProperty("Ready")!.GetValue(r));
            Assert.Equal(s.Symbol, type.GetProperty("Symbol")!.GetValue(r));
            Assert.Equal(s.SecurityKind, type.GetProperty("SecurityKind")!.GetValue(r));
            Assert.Equal(s.SpanFrom, type.GetProperty("SpanFrom")!.GetValue(r));
            Assert.Equal(s.SpanTo, type.GetProperty("SpanTo")!.GetValue(r));
        }
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
