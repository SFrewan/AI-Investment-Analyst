using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AI.Investment.Domain.Common;

/// <summary>
/// Canonical text-to-digest, shared by every bounded context that publishes a semantic identity.
/// </summary>
/// <remarks>
/// <para>
/// A schema literal, the line count, then the lines, joined by LF with no trailing newline - the
/// same shape every other digest rule in this repository uses. The count is included so a
/// truncated list cannot hash equal to a shorter one that happens to share a prefix.
/// </para>
/// <para>
/// <strong>Promoted here by SHAR-1A, unchanged.</strong> It began as <c>ResearchDigest</c> inside
/// the research context, and the compliance context needs the identical rule. Two copies would
/// eventually differ in some detail nobody noticed - a separator, whether the count is included -
/// and two digests that were supposed to be comparable would quietly stop being so. The research
/// helper now delegates here, so every digest sealed by INT-1A through INT-1D is byte-identical
/// to what it was.
/// </para>
/// </remarks>
internal static class SemanticDigest
{
    internal static string Of(string schema, IReadOnlyList<string> lines)
    {
        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines)
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }
}
