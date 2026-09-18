using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That DOM-4A's identity evidence says what it claims, and stops where the evidence stops.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Eleven of twelve symbols resolved, and the twelfth is the one worth keeping.</strong>
/// AIMD.US has a perfectly good cover page from July 2025 naming AIMD as its common stock - and its
/// splits run from August 2022. The June 2022 filing on the other side of them carries no tagged
/// cover-page facts at all, so one side of the bracket is empty and the answer is
/// InsufficientHistoricalValidity rather than a symbol projected backwards three years.
/// </para>
/// <para>
/// <strong>SHPW.US is the case that justifies the whole two-anchor design.</strong> Five of its
/// filing documents were already held before this stage and they identify the instrument exactly -
/// common stock as SHPW, warrants as SHPWW, distinguished by XBRL class member. Every one of them is
/// dated 2024, the split is June 2023, and they say NASDAQ where the June 2023 filings say New York
/// Stock Exchange. Held evidence proved the instrument and could not have answered the question.
/// </para>
/// </remarks>
public sealed class SecurityIdentityEvidenceDom4aTests
{
    private const string EvidencePath = "declarations/security-identity-evidence-dom4a.json";
    private const string CanaryPath = "declarations/security-identity-acquisition-dom4a-canary.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";
    private const string IdentityPath = "declarations/security-identity-sample400-2021-2026-v2.json";

    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

    /// <summary>The outcomes DOM-4A §19 defines, and the only ones a claim may carry.</summary>
    private static readonly string[] Outcomes =
    [
        "IdentityProven",
        "IssuerOnly",
        "AmbiguousInstrument",
        "InsufficientHistoricalValidity",
        "NoEvidence",
        "RequestFailed",
    ];

    private static string Path_(string relative) =>
        Path.Combine(DurableSplitArchive.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

    private static JsonElement Read(string relative)
    {
        var path = Path_(relative);

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static List<JsonElement> Claims() =>
        [.. Read(EvidencePath).GetProperty("Claims").EnumerateArray()];

    private static List<JsonElement> Proven() =>
        [.. Claims().Where(claim => claim.GetProperty("Outcome").GetString() == "IdentityProven")];

    private static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    // ---- authorisation ------------------------------------------------------------------------

    /// <summary>Exactly the twelve sealed symbols were worked, and a thirteenth appears nowhere.</summary>
    [Fact]
    public void The_evidence_covers_exactly_the_twelve_sealed_symbols()
    {
        var sealedSymbols = Read(CanaryPath).GetProperty("Targets").EnumerateArray()
            .Select(target => target.GetProperty("VendorSymbol").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(12, sealedSymbols.Count);

        var claims = Claims();

        Assert.Equal(12, claims.Count);
        Assert.Equal(12, Read(EvidencePath).GetProperty("SelectedSymbols").GetInt32());

        Assert.Equal(
            sealedSymbols,
            claims.Select(claim => claim.GetProperty("VendorSymbol").GetString()!).ToHashSet(StringComparer.Ordinal));

        // Every sealed symbol is genuinely one of the unresolved population: a still-missing split
        // candidate exists in the ledger's own corporate-action source for it.
        Assert.All(claims, claim => Assert.True(claim.GetProperty("SplitCandidateCount").GetInt32() > 0));
    }

    /// <summary>
    /// The selection is reproducible, and the four symbols without a CIK were excluded by rule.
    /// </summary>
    [Fact]
    public void The_selection_is_deterministic_and_its_exclusions_are_principled()
    {
        var canary = Read(CanaryPath);

        foreach (var target in canary.GetProperty("Targets").EnumerateArray())
        {
            var identity = $"sec-edgar|SecurityIdentity|{target.GetProperty("Cik").GetString()}|{target.GetProperty("VendorSymbol").GetString()}";

            Assert.Equal(identity, target.GetProperty("UnresolvedIdentity").GetString());
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant(),
                target.GetProperty("SelectionHash").GetString());
        }

        // The excluded four have no CIK anywhere in the sealed identity declaration, so no request
        // could have been addressed for them without inventing a ticker-to-CIK mapping.
        var ineligible = canary.GetProperty("IneligibleSymbols").EnumerateArray()
            .Select(value => value.GetString()!)
            .ToList();

        Assert.Equal(4, ineligible.Count);

        var declared = Read(IdentityPath).GetProperty("Members").EnumerateArray()
            .Where(member => member.TryGetProperty("VendorSeriesEvidence", out var series)
                && series.ValueKind == JsonValueKind.Object
                && series.TryGetProperty("Value", out var value)
                && value.ValueKind == JsonValueKind.String)
            .Select(member => member.GetProperty("VendorSeriesEvidence").GetProperty("Value").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(ineligible, symbol => Assert.DoesNotContain(symbol, declared));
    }

    /// <summary>The sealed budget was respected and nothing retried.</summary>
    [Fact]
    public void Dispatches_stayed_inside_the_sealed_budget_and_nothing_was_retried()
    {
        var evidence = Read(EvidencePath);
        var canary = Read(CanaryPath);

        var ceiling = canary.GetProperty("MaximumDispatches").GetInt32();

        Assert.Equal(ceiling, evidence.GetProperty("MaximumDispatches").GetInt32());
        Assert.InRange(evidence.GetProperty("ActualDispatches").GetInt32(), 0, ceiling);
        Assert.Equal(0, evidence.GetProperty("RetryCount").GetInt32());
        Assert.True(evidence.GetProperty("StoragePreflightPassed").GetBoolean());

        // The ceiling is the sum of the per-symbol budgets, not a number written beside them.
        Assert.Equal(
            ceiling,
            canary.GetProperty("Targets").EnumerateArray().Sum(target => target.GetProperty("MaxDispatchesForSymbol").GetInt32()));
    }

    // ---- the identity standard ------------------------------------------------------------------

    /// <summary>An issuer is not a security: a CIK never appears as the thing identified.</summary>
    [Fact]
    public void A_cik_is_never_the_instrument_identity()
    {
        foreach (var claim in Proven())
        {
            var identity = claim.GetProperty("InstrumentIdentity");
            var cik = claim.GetProperty("Cik").GetString()!;

            // What identifies the instrument is a class title and a trading symbol, never the CIK.
            Assert.NotEqual(cik, identity.GetProperty("TradingSymbol").GetString());
            Assert.NotEmpty(identity.GetProperty("Security12bTitle").GetString()!);
            Assert.Equal("issuer-filing-cover-page", identity.GetProperty("SourceAuthority").GetString());
            Assert.Equal("sec-edgar", identity.GetProperty("Source").GetString());
            Assert.Equal("Ticker", identity.GetProperty("IdentifierKind").GetString());

            // And the CIK is a ten-digit issuer key that is carried, not concluded from.
            Assert.Equal(10, cik.Length);
            Assert.All(cik, character => Assert.True(char.IsAsciiDigit(character)));
        }
    }

    /// <summary>
    /// Where an issuer registered more than one class, the classes stay distinct.
    /// </summary>
    /// <remarks>
    /// The accepted class must be one the evidence names, and the other classes in the same document
    /// must carry different symbols - otherwise the acceptance would have been a choice between them.
    /// </remarks>
    [Fact]
    public void Multiple_classes_of_one_issuer_are_never_merged()
    {
        var multiClass = 0;

        foreach (var claim in Proven())
        {
            var accepted = claim.GetProperty("InstrumentIdentity").GetProperty("TradingSymbol").GetString()!;
            var member = claim.GetProperty("InstrumentIdentity").GetProperty("XbrlClassMember").GetString()!;

            foreach (var document in claim.GetProperty("EvidenceDocuments").EnumerateArray())
            {
                var classes = document.GetProperty("ClassesStated").EnumerateArray().ToList();

                if (classes.Count > 1)
                {
                    multiClass++;
                }

                var matching = classes
                    .Where(entry => entry.GetProperty("TradingSymbol").GetString() == accepted)
                    .ToList();

                // Exactly one class in any document carries the accepted symbol.
                Assert.True(matching.Count <= 1, claim.GetProperty("VendorSymbol").GetString());

                if (matching.Count == 1)
                {
                    Assert.Equal(member, matching[0].GetProperty("XbrlMember").GetString());
                }

                // Every other class is a different symbol - the distinction is in the evidence.
                foreach (var other in classes.Where(entry => entry.GetProperty("XbrlMember").GetString() != member))
                {
                    Assert.NotEqual(accepted, other.GetProperty("TradingSymbol").GetString());
                }
            }
        }

        // The multi-class branch is not vacuous: at least one issuer here registered two classes.
        Assert.True(multiClass > 0, "no document in the corpus registers more than one class");
    }

    /// <summary>Only byte-dated issuer statements bound validity, and both ends are required.</summary>
    [Fact]
    public void Validity_is_two_dated_statements_and_brackets_the_event()
    {
        foreach (var claim in Claims())
        {
            var outcome = claim.GetProperty("Outcome").GetString();
            var from = claim.GetProperty("IssuerStatedValidFrom");
            var to = claim.GetProperty("IssuerStatedValidTo");

            Assert.Contains(outcome, Outcomes);

            if (outcome != "IdentityProven")
            {
                // Unknown bounds stay unknown. Nothing is filled in to make a row look complete.
                Assert.Equal(JsonValueKind.Null, from.ValueKind);
                Assert.Equal(JsonValueKind.Null, to.ValueKind);

                continue;
            }

            var validFrom = Date(from.GetString()!);
            var validTo = Date(to.GetString()!);

            Assert.True(validFrom <= validTo);

            // Both bounds are the filing dates of the two anchors, and both anchors are real documents.
            var filingDates = claim.GetProperty("EvidenceDocuments").EnumerateArray()
                .Select(document => Date(document.GetProperty("FilingDate").GetString()!))
                .ToList();

            Assert.Contains(validFrom, filingDates);
            Assert.Contains(validTo, filingDates);

            // And every split event of this symbol lies inside them.
            foreach (var eventDate in claim.GetProperty("SplitEventDates").EnumerateArray())
            {
                Assert.InRange(Date(eventDate.GetString()!), validFrom, validTo);
            }
        }
    }

    /// <summary>A refusal states which side of the bracket is missing, and closes nothing.</summary>
    [Fact]
    public void A_refusal_names_what_is_missing_and_claims_nothing()
    {
        foreach (var claim in Claims().Where(claim => claim.GetProperty("Outcome").GetString() != "IdentityProven"))
        {
            Assert.NotEmpty(claim.GetProperty("Notes").EnumerateArray().ToList());
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("IssuerStatedValidFrom").ValueKind);

            // The evidence that does exist is still recorded: a refusal is not a discarded request.
            Assert.NotEmpty(claim.GetProperty("EvidenceDocuments").EnumerateArray().ToList());
        }
    }

    // ---- storage ------------------------------------------------------------------------------

    /// <summary>Every acquired document is external-durable, safely addressed and manifest-bound.</summary>
    [Fact]
    public void Every_acquired_document_is_external_durable_and_manifest_bound()
    {
        var manifest = Read(ManifestPath);

        var held = manifest.GetProperty("Objects").EnumerateArray()
            .GroupBy(entry => entry.GetProperty("Sha256").GetString()!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var acquired = 0;

        foreach (var claim in Claims())
        {
            foreach (var document in claim.GetProperty("EvidenceDocuments").EnumerateArray())
            {
                var hash = document.GetProperty("SourceDocumentSha256").GetString()!;
                var path = document.GetProperty("RelativeObjectPath").GetString()!;

                Assert.Equal("ExternalDurable", document.GetProperty("StorageClass").GetString());
                Assert.Equal($"sha256/{hash[..2]}/{hash[2..4]}/{hash}.raw", path);
                Assert.False(Path.IsPathRooted(path), path);
                Assert.DoesNotContain("..", path, StringComparison.Ordinal);

                Assert.True(held.ContainsKey(hash), hash);
                Assert.Single(held[hash]);
                Assert.Equal("ExternalDurable", held[hash][0].GetProperty("StorageClass").GetString());
                Assert.Equal("DOM-4A", held[hash][0].GetProperty("AcquiredAtStage").GetString());

                acquired++;
            }
        }

        Assert.True(acquired > 0);

        // Pinned to the value DOM-4A recorded, NOT the manifest's live digest. DOM-3I, DOM-3J and
        // now DOM-4A each made this assertion and each was broken by its successor - DOM-4A's own
        // report flagged the pattern as LOW 2 and then wrote it again here. The manifest advances
        // whenever evidence is acquired; what is invariant is the chain, and DOM-4B checks its own
        // "before" against this "after" from the successor side where a stage can know it.
        Assert.Equal(
            "6d4a593a5483fa03c1c0732ef20e10a73f66c5602ef80436f5f6351a13d71e55",
            Read(EvidencePath).GetProperty("MasterRawEvidenceManifestDigestAfter").GetString());

        // The chain from DOM-3J holds: that stage's "after" is this stage's "before".
        Assert.Equal(
            Read("declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json")
                .GetProperty("MasterRawEvidenceManifestDigestAfter").GetString(),
            Read(EvidencePath).GetProperty("MasterRawEvidenceManifestDigestBefore").GetString());

        // The tracked half is still exactly what every earlier stage verified.
        Assert.Equal(118, manifest.GetProperty("TrackedRepositoryObjectCount").GetInt32());
    }

    // ---- the paused recovery campaign ------------------------------------------------------------

    /// <summary>
    /// DOM-4A recovered nothing and pretended to recover nothing.
    /// </summary>
    /// <remarks>
    /// Eleven submissions documents were fetched for their filing pointers, and some of those CIKs do
    /// carry a lost CompanyProfile original. A document that happens to match one would be a recovery
    /// nobody authorised and would move a category remainder that this stage has no mandate over, so
    /// the recovery declarations are checked to be byte-for-byte what DOM-3J left.
    /// </remarks>
    [Fact]
    public void The_recovery_campaign_is_paused_and_its_declarations_are_untouched()
    {
        Assert.Equal("PAUSED", Read(EvidencePath).GetProperty("RecoveryCampaignStatus").GetString());

        var ledger = Read(LedgerPath);

        Assert.Equal(
            "5db337b413fba750082d156f1bc450c8a4ef5cdc928cb308a5bbc03b8ac5f278",
            ledger.GetProperty("LossLedgerDigest").GetString());

        Assert.Equal(1569, ledger.GetProperty("MissingCount").GetInt32());

        foreach (var (relative, declared) in new[]
        {
            ("declarations/raw-evidence-recovery-dom3e.json", "077476edf1376c796253034eb9d3c43e678f71ef315b083f509a582877062a7d"),
            ("declarations/raw-evidence-recovery-dom3g-eodhd.json", "cff501092c0eb7ce1b8a1eff102e268f02493ec1403e23fdec9942989b0a939b"),
            ("declarations/raw-evidence-recovery-dom3h-sec-companyprofile.json", "1cb5a6ba19aee64c6c852eeb101c6d32a5d5e9fd6d02f4d69d0e85119efa7800"),
            ("declarations/raw-evidence-recovery-dom3i-sec-financialstatements.json", "b6bd6028aa3085d0e87c6c08f6e168aacde065bb9d49d58ffcb755aa8549a3d6"),
            ("declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json", "fe8fdf012b3593d7404de15fb7b46efa2a0dcc0a6db8cce98e8af858abddbf7b"),
        })
        {
            var document = Read(relative);
            var property = document.EnumerateObject()
                .Single(member => member.Name.EndsWith("RecoveryDeclarationDigest", StringComparison.Ordinal));

            Assert.Equal(declared, property.Value.GetString());
        }

        // The category remainders DOM-3J left are still the remainders.
        var categories = Read("declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json")
            .GetProperty("StillMissingByCategory").EnumerateArray()
            .ToDictionary(row => row.GetProperty("Category").GetString()!, row => row.GetProperty("StillMissing").GetInt32(), StringComparer.Ordinal);

        Assert.Equal(755, categories["sec-edgar/CompanyProfile"]);
        Assert.Equal(379, categories["sec-edgar/FinancialStatements"]);
        Assert.Equal(155, categories["eodhd-eod/MarketPrices"]);
        Assert.Equal(2, categories["sec-edgar/MarketWideDisclosure"]);
        Assert.Equal(1291, categories.Values.Sum());
    }

    /// <summary>The evidence digest reproduces, and nothing leaks a secret or a machine path.</summary>
    [Fact]
    public void The_evidence_digest_reproduces_and_nothing_leaks()
    {
        var evidence = Read(EvidencePath);

        var ordered = evidence.GetProperty("Claims").EnumerateArray()
            .OrderBy(claim => claim.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("dom4a-identity-evidence@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var from = ordered[index].GetProperty("IssuerStatedValidFrom");
            var to = ordered[index].GetProperty("IssuerStatedValidTo");

            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Outcome").GetString()).Append('\t')
                .Append(from.ValueKind == JsonValueKind.Null ? string.Empty : from.GetString()).Append('\t')
                .Append(to.ValueKind == JsonValueKind.Null ? string.Empty : to.GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            evidence.GetProperty("DOM4AIdentityEvidenceDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());

        foreach (var relative in new[] { EvidencePath, CanaryPath, ManifestPath })
        {
            var text = File.ReadAllText(Path_(relative));

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
        }
    }
}
