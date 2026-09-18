using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AI.Investment.Tools.Dom4fIdentity;

/// <summary>
/// Adds DOM-4F's acquired bytes to the master raw-evidence manifest, and closes the chain link.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The manifest's history is a chain, and a stage that acquires bytes has to extend it.</strong>
/// Each stage records the manifest digest as it found it and as it left it; the previous stage's
/// "after" is this one's "before", and only the last link is the live manifest. Skipping the link would
/// leave a manifest change nobody declared, which is exactly what the chain test exists to catch.
/// </para>
/// <para>
/// <strong>The digest is recomputed from the manifest's own stated rule</strong> - never patched, and
/// never carried over. The rule is checked against the manifest as it stands before anything is added,
/// so an implementation that could not reproduce the current digest refuses rather than writing a new
/// one nobody can verify.
/// </para>
/// </remarks>
internal static class Manifest
{
    internal const string Path = "declarations/raw-evidence-manifest.json";

    private const string Schema = "raw-evidence-manifest@2";

    internal static async Task<int> RunAsync(string repository, string externalRoot)
    {
        var manifestPath = System.IO.Path.Combine(repository, Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        var evidencePath = System.IO.Path.Combine(
            repository,
            Acquire.EvidenceDeclaration.Replace('/', System.IO.Path.DirectorySeparatorChar));

        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        var evidence = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!.AsObject();

        var declared = manifest["MasterRawEvidenceManifestDigest"]!.GetValue<string>();
        var recomputed = Digest(manifest);

        Console.WriteLine();
        Console.WriteLine("=== manifest chain ===");
        Console.WriteLine($"  declared before  : {declared}");
        Console.WriteLine($"  recomputed before: {recomputed}");

        if (!string.Equals(declared, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The manifest does not reproduce its own digest, so a new one would prove nothing.");

            return 4;
        }

        var held = manifest["Objects"]!.AsArray()
            .Select(entry => entry!["Sha256"]!.GetValue<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = 0;

        foreach (var claim in evidence["Claims"]!.AsArray())
        {
            var cik = claim!["Cik"]!.GetValue<string>();

            foreach (var document in claim["AcquiredDocuments"]!.AsArray())
            {
                var sha = document!["Sha256"]!.GetValue<string>();

                if (!held.Add(sha))
                {
                    continue;
                }

                var relative = document["RelativeObjectPath"]!.GetValue<string>();
                var file = System.IO.Path.Combine(externalRoot, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

                if (!File.Exists(file))
                {
                    Console.WriteLine($"STOPPING. {relative} is not in the durable store, so it cannot be listed.");

                    return 5;
                }

                var length = new FileInfo(file).Length;

                if (length != document["ByteLength"]!.GetValue<long>())
                {
                    Console.WriteLine($"STOPPING. {sha} is {length} bytes on disk and {document["ByteLength"]} in the declaration.");

                    return 6;
                }

                manifest["Objects"]!.AsArray().Add(new JsonObject
                {
                    ["LogicalIdentity"] = "sha256:" + sha,
                    ["ContentHash"] = sha,
                    ["Source"] = "sec-edgar",
                    ["PayloadType"] = "RegulatoryFilingDocuments",
                    ["PayloadKind"] = "RegulatoryFilingDocuments",
                    ["Subject"] = $"{cik}|{document["Accession"]!.GetValue<string>()}|{document["Document"]!.GetValue<string>()}",
                    ["StorageClass"] = "ExternalDurable",
                    ["RelativeObjectPath"] = relative,
                    ["DurableRelativePath"] = null,
                    ["ArchiveRelativePath"] = null,
                    ["SizeBytes"] = length,
                    ["Sha256"] = sha,
                    ["ReferencedByIngestionRun"] = false,
                    ["InSplitArchiveManifest"] = false,
                    ["AcquiredAtStage"] = "DOM-4F",
                });

                added++;
            }
        }

        var objects = manifest["Objects"]!.AsArray();
        var after = Digest(manifest);

        manifest["ObjectCount"] = objects.Count;
        manifest["TotalBytes"] = objects.Sum(entry => entry!["SizeBytes"]!.GetValue<long>());
        manifest["ExternalDurableObjectCount"] = objects
            .Count(entry => entry!["StorageClass"]!.GetValue<string>() == "ExternalDurable");
        manifest["MasterRawEvidenceManifestDigest"] = after;
        manifest["BoundDom4fIdentityEvidence"] = Acquire.EvidenceDeclaration;
        manifest["BoundDom4fIdentityEvidenceDigest"] = Gap.Digest(await File.ReadAllTextAsync(evidencePath));
        manifest["Dom4fNote"] = "DOM-4F objects are issuer instrument evidence for the Gate 6-relevant identity gap, "
            + "not loss recovery. The raw-evidence recovery campaign is paused and no recovery declaration was touched.";

        evidence["ManifestObjectsAdded"] = added;
        evidence["MasterRawEvidenceManifestDigestBefore"] = declared;
        evidence["MasterRawEvidenceManifestDigestAfter"] = after;
        evidence["ManifestNote"] = "DOM-4F acquired " + added.ToString(CultureInfo.InvariantCulture)
            + " filing documents, so the manifest moved and the chain link records both ends.";

        var options = new JsonSerializerOptions { WriteIndented = true };

        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(options) + Environment.NewLine);

        // The bound digest names the declaration as it will stand, so it is computed last and re-bound.
        var final = evidence.ToJsonString(options) + Environment.NewLine;

        await File.WriteAllTextAsync(evidencePath, final);

        manifest["BoundDom4fIdentityEvidenceDigest"] = Gap.Digest(final);

        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(options) + Environment.NewLine);

        Console.WriteLine($"  objects added    : {added}");
        Console.WriteLine($"  objects now      : {objects.Count}");
        Console.WriteLine($"  after            : {after}");

        return 0;
    }

    /// <summary>The manifest's own digest rule: schema line, count, then one line per object by hash.</summary>
    private static string Digest(JsonObject manifest)
    {
        var rows = manifest["Objects"]!.AsArray()
            .Select(entry => (
                Sha: entry!["Sha256"]!.GetValue<string>(),
                Path: entry["RelativeObjectPath"]!.GetValue<string>(),
                Size: entry["SizeBytes"]!.GetValue<long>()))
            .OrderBy(row => row.Sha, StringComparer.Ordinal)
            .ToList();

        var text = new StringBuilder();

        text.Append(Schema).Append('\n');
        text.Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append(string.Join('\n', rows.Select(row => string.Join(
            '\t',
            row.Path,
            row.Size.ToString(CultureInfo.InvariantCulture),
            row.Sha))));

        return Gap.Digest(text.ToString());
    }
}
