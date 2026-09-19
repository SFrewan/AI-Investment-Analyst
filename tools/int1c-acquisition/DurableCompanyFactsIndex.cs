using System.Security.Cryptography;
using System.Text;
using AI.Investment.Infrastructure.Ingestion;

namespace AI.Investment.Tools.Int1cAcquisition;

/// <summary>
/// Which CIKs the durable store holds a verified CompanyFacts document for.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Read from the bytes, never from a manifest or a filename.</strong> A CompanyFacts
/// document names its own CIK in its first field, so the subject is derived from the content; the
/// object is then hashed and compared with the address it is filed under, because an object that
/// does not hash to its own name is not the object anything claimed it was.
/// </para>
/// <para>
/// <strong>This is the second evidence axis, in the acquisition planner.</strong> INT-1C″
/// established that observation coverage and raw durability are independent: 27 sealed members
/// have financial figures whose authoritative bytes the DOM-3C wipe destroyed. A planner that
/// skipped a target because its figures exist would never re-acquire those bytes, and the
/// durability debt would survive the very stage meant to clear it. The canary proved that
/// concretely - six targets were skipped on coverage alone before this existed.
/// </para>
/// <para>
/// Built once and lazily. Only the header is read to classify, and only classified documents are
/// hashed in full: the store holds several hundred megabytes of market-price objects that are not
/// candidates.
/// </para>
/// </remarks>
internal sealed class DurableCompanyFactsIndex
{
    private readonly Lazy<IReadOnlyDictionary<string, string>> _index;

    public DurableCompanyFactsIndex(ExternalRawEvidenceStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        _index = new Lazy<IReadOnlyDictionary<string, string>>(() => Build(store.Root()));
    }

    /// <summary>Every CIK a verified held document declares.</summary>
    public IReadOnlyDictionary<string, string> BySubject => _index.Value;

    /// <summary>Whether a verified CompanyFacts document is held for this CIK.</summary>
    public bool Holds(string cik) => _index.Value.ContainsKey(cik);

    /// <summary>The path of the held document for this CIK, or null.</summary>
    public string? PathFor(string cik) => _index.Value.TryGetValue(cik, out var path) ? path : null;

    private static IReadOnlyDictionary<string, string> Build(string root)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        var objects = Path.Combine(root, "sha256");

        if (!Directory.Exists(objects))
        {
            return index;
        }

        foreach (var file in Directory.EnumerateFiles(objects, "*.raw", SearchOption.AllDirectories))
        {
            if (DeclaredCik(file) is not { } cik)
            {
                continue;
            }

            var expected = Path.GetFileNameWithoutExtension(file);
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

            // An object that does not hash to its own address is not evidence of anything, and
            // counting it would let a corrupted file suppress a re-acquisition.
            if (string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                index[cik] = file;
            }
        }

        return index;
    }

    /// <summary>The CIK a CompanyFacts document declares, or null if it is not one.</summary>
    internal static string? DeclaredCik(string file)
    {
        Span<byte> head = stackalloc byte[256];

        using var stream = File.OpenRead(file);

        var read = stream.Read(head);

        if (read <= 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(head[..read]);

        const string Marker = "\"cik\":";

        var start = text.IndexOf(Marker, StringComparison.Ordinal);

        if (start < 0)
        {
            return null;
        }

        var digits = text[(start + Marker.Length)..].TrimStart();
        var end = 0;

        while (end < digits.Length && char.IsAsciiDigit(digits[end]))
        {
            end++;
        }

        return end == 0 ? null : digits[..end].PadLeft(10, '0');
    }
}
