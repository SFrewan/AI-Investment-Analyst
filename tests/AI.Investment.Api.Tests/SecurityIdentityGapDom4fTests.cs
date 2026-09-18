using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// DOM-4F's three declarations: the gap, the sealed targets and the evidence.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Every digest recomputes from its own stated rule.</strong> A declaration that names a
/// digest it cannot reproduce is a declaration that bounds nothing, and the sealed target manifest in
/// particular is what stops the request set widening between planning and sending.
/// </para>
/// <para>
/// <strong>And the two coverage questions stay apart.</strong> The four candidates outside the sealed
/// universe are deferred, not retired: they cannot be counted into the Gate 6-relevant metric, and
/// they cannot be counted out of the global one.
/// </para>
/// </remarks>
public sealed class SecurityIdentityGapDom4fTests
{
    private const string GapPath = "declarations/security-identity-gap-dom4f-gate6.json";
    private const string TargetPath = "declarations/security-identity-acquisition-dom4f-gate6-gap.json";
    private const string EvidencePath = "declarations/security-identity-evidence-dom4f.json";

    /// <summary>The hard ceiling DOM-4F §18 sets, restated where a test can see it.</summary>
    private const int HardDispatchCeiling = 80;

    private static readonly string[] SecretMarkers =
    [
        "password", "api_token", "apikey", "api-key", "secret", "bearer ", "connectionstring",
    ];

    /// <summary>The three dispositions the held pass may assign a member.</summary>
    private static readonly string[] Dispositions =
    [
        "HeldEvidenceIdentityProven", "SettledRefusal", "NetworkEligible",
    ];

    /// <summary>The two extraction contracts a claim may name.</summary>
    private static readonly string[] Contracts =
    [
        "InlineXbrlInstrumentClaim", "StructuredCoverPageTable",
    ];

    /// <summary>The closed outcome set of DOM-4F §26. Nothing outside it may appear.</summary>
    private static readonly string[] Outcomes =
    [
        "IdentityProven",
        "PartiallyProvenSomeEvents",
        "InsufficientHistoricalValidity",
        "NoUsableStructuredCoverTable",
        "NoSecuritiesRegisteredUnderSection12b",
        "InstrumentEvidenceConflict",
        "AmbiguousInstrument",
        "SymbolChangedWithoutContinuity",
        "NoContinuityStatement",
        "MarketSuffixNotRename",
        "NoRelevantFiling",
        "RequestFailed",
        "OtherExplicitRefusal",
    ];

    private static JsonElement Read(string relative) => Dom4dLandingSet.Read(relative);

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // ---- the gap ---------------------------------------------------------------------------------

    /// <summary>The gap declaration separates the global corpus from the sealed-universe subset.</summary>
    [Fact]
    public void The_gap_declaration_keeps_the_two_coverage_questions_apart()
    {
        var gap = Read(GapPath);

        Assert.Equal(95, gap.GetProperty("TotalCandidates").GetInt32());
        Assert.Equal(65, gap.GetProperty("ResolvedGlobal").GetInt32());
        Assert.Equal(30, gap.GetProperty("UnresolvedGlobal").GetInt32());
        Assert.Equal(0, gap.GetProperty("AmbiguousGlobal").GetInt32());

        Assert.Equal(91, gap.GetProperty("SealedUniverseCandidates").GetInt32());
        Assert.Equal(65, gap.GetProperty("ResolvedInSealedUniverse").GetInt32());
        Assert.Equal(26, gap.GetProperty("UnresolvedInSealedUniverse").GetInt32());
        Assert.Equal(4, gap.GetProperty("UnresolvedOutsideSealedUniverse").GetInt32());
        Assert.Equal(16, gap.GetProperty("AffectedMembers").GetInt32());

        // The two subsets partition the corpus exactly.
        Assert.Equal(
            gap.GetProperty("TotalCandidates").GetInt32(),
            gap.GetProperty("SealedUniverseCandidates").GetInt32()
                + gap.GetProperty("UnresolvedOutsideSealedUniverse").GetInt32());
    }

    /// <summary>The four outside the sealed universe are named, deferred, and not resolved.</summary>
    [Fact]
    public void The_outside_universe_four_are_deferred_and_never_looked_up()
    {
        var deferred = Read(GapPath).GetProperty("OutsideUniverseDeferred").EnumerateArray()
            .Select(entry => entry.GetString())
            .ToList();

        Assert.Equal(["AMZN.US", "GOOGL.US", "NVDA.US", "TSLA.US"], deferred);

        // None of them is a target, and none appears in the evidence declaration at all.
        var targets = Read(TargetPath).GetProperty("Requests").EnumerateArray()
            .Select(request => request.GetProperty("VendorSymbol").GetString())
            .ToHashSet(StringComparer.Ordinal);

        var claimed = Read(EvidencePath).GetProperty("Claims").EnumerateArray()
            .Select(claim => claim.GetProperty("VendorSymbol").GetString())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var symbol in deferred)
        {
            Assert.DoesNotContain(symbol, targets);
            Assert.DoesNotContain(symbol, claimed);
        }
    }

    /// <summary>Both gap digests recompute from the rules the declaration states.</summary>
    [Fact]
    public void The_gap_digests_recompute()
    {
        var gap = Read(GapPath);
        var candidates = Dom4dLandingSet.Corpus();
        var universe = Dom4dLandingSet.SealedUniverse();
        var resolved = Resolved();

        var ordered = candidates
            .OrderBy(entry => entry.Symbol, StringComparer.Ordinal)
            .ThenBy(entry => entry.EventDate)
            .ToList();

        var baseline = new StringBuilder();

        baseline.Append("dom4f-global-identity-baseline@1").Append('\n');
        baseline.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        baseline.Append(string.Join('\n', ordered.Select(entry => string.Join(
            '\t',
            entry.Symbol,
            entry.EventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            resolved.Contains(Dom4dLandingSet.Key(entry.Symbol, entry.EventDate)) ? "resolved" : "unresolved"))));

        Assert.Equal(gap.GetProperty("DOM4FGlobalIdentityBaselineDigest").GetString(), Digest(baseline.ToString()));

        var inside = ordered.Where(entry => universe.ContainsKey(entry.Symbol)).ToList();
        var relevant = new StringBuilder();

        relevant.Append("dom4f-gate6-relevant-gap@1").Append('\n');
        relevant.Append(inside.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        relevant.Append(string.Join('\n', inside.Select(entry => string.Join(
            '\t',
            entry.Symbol,
            entry.EventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            universe[entry.Symbol],
            resolved.Contains(Dom4dLandingSet.Key(entry.Symbol, entry.EventDate)) ? "resolved" : "unresolved"))));

        Assert.Equal(gap.GetProperty("DOM4FGate6RelevantGapDigest").GetString(), Digest(relevant.ToString()));
    }

    /// <summary>Every unresolved member has a factual reason, not a generic "unresolved".</summary>
    [Fact]
    public void Every_refusal_has_a_named_reason()
    {
        var gap = Read(GapPath);

        var members = gap.GetProperty("Members").EnumerateArray().ToList();

        Assert.Equal(16, members.Count);

        foreach (var member in members)
        {
            Assert.Contains(member.GetProperty("Classification").GetString(), Outcomes, StringComparer.Ordinal);

            Assert.Contains(
                member.GetProperty("Disposition").GetString(),
                Dispositions,
                StringComparer.Ordinal);

            foreach (var verdict in member.GetProperty("EventVerdicts").EnumerateArray())
            {
                Assert.Contains(verdict.GetProperty("Outcome").GetString(), Outcomes, StringComparer.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(verdict.GetProperty("Detail").GetString()));
            }
        }

        // The reason distribution accounts for every member and every candidate.
        var distribution = gap.GetProperty("ReasonDistribution").EnumerateArray().ToList();

        Assert.Equal(16, distribution.Sum(entry => entry.GetProperty("Members").GetInt32()));
        Assert.Equal(26, distribution.Sum(entry => entry.GetProperty("Candidates").GetInt32()));
    }

    // ---- the sealed targets ----------------------------------------------------------------------

    /// <summary>The target manifest digest recomputes, and the plan stays inside its own ceilings.</summary>
    [Fact]
    public void The_sealed_target_manifest_recomputes_and_is_bounded()
    {
        var targets = Read(TargetPath);

        var requests = targets.GetProperty("Requests").EnumerateArray()
            .OrderBy(request => request.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ThenBy(request => request.GetProperty("FilingDate").GetString(), StringComparer.Ordinal)
            .ToList();

        var maximum = targets.GetProperty("MaximumAuthorisedDispatches").GetInt32();

        Assert.Equal(requests.Count, maximum);
        Assert.True(maximum <= HardDispatchCeiling, $"{maximum} dispatches against a ceiling of {HardDispatchCeiling}");
        Assert.Equal(HardDispatchCeiling, targets.GetProperty("HardDispatchCeiling").GetInt32());
        Assert.Equal(0, targets.GetProperty("Retries").GetInt32());

        var manifest = new StringBuilder();

        manifest.Append("dom4f-target-manifest@1").Append('\n');
        manifest.Append(maximum.ToString(CultureInfo.InvariantCulture)).Append('\n');
        manifest.Append(string.Join('\n', requests.Select(request => string.Join(
            '\t',
            request.GetProperty("VendorSymbol").GetString(),
            request.GetProperty("Cik").GetString(),
            "filing-document",
            request.GetProperty("Accession").GetString(),
            request.GetProperty("Document").GetString(),
            request.GetProperty("Form").GetString(),
            request.GetProperty("FilingDate").GetString(),
            request.GetProperty("Side").GetString(),
            request.GetProperty("ForEvent").GetString()))));

        Assert.Equal(targets.GetProperty("DOM4FTargetManifestDigest").GetString(), Digest(manifest.ToString()));
    }

    /// <summary>
    /// Only forms that carry the cover table are requested, and no vendor source is reachable.
    /// </summary>
    /// <remarks>
    /// Form 6-K is the case that matters: a foreign private issuer files them constantly and they fall
    /// close to every event, and none of them carries a Section 12(b) registration table. Requesting
    /// one would spend a dispatch on a question the form cannot answer.
    /// </remarks>
    [Fact]
    public void Only_cover_bearing_sec_forms_are_requested()
    {
        var targets = Read(TargetPath);

        var forms = targets.GetProperty("CoverBearingForms").EnumerateArray()
            .Select(form => form.GetString())
            .ToList();

        Assert.DoesNotContain("6-K", forms);
        Assert.Contains("20-F", forms);
        Assert.Contains("8-K", forms);

        foreach (var request in targets.GetProperty("Requests").EnumerateArray())
        {
            Assert.Contains(request.GetProperty("Form").GetString(), forms, StringComparer.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(request.GetProperty("Question").GetString()));
        }

        Assert.Equal("sec-edgar", targets.GetProperty("Source").GetString());

        var forbidden = targets.GetProperty("ForbiddenSources").EnumerateArray()
            .Select(source => source.GetString())
            .ToList();

        Assert.Contains("eodhd-eod", forbidden);
        Assert.Contains("company_tickers", forbidden);
    }

    /// <summary>Held-only, settled and network-eligible together account for all 16 members.</summary>
    [Fact]
    public void The_sixteen_members_are_accounted_for_exactly_once()
    {
        var targets = Read(TargetPath);

        var held = targets.GetProperty("HeldOnlyResolvedMembers").EnumerateArray().Select(entry => entry.GetString()!).ToList();
        var settled = targets.GetProperty("SettledRefusalMembers").EnumerateArray()
            .Select(entry => entry.GetProperty("VendorSymbol").GetString()!).ToList();
        var network = targets.GetProperty("NetworkEligibleMembers").EnumerateArray().Select(entry => entry.GetString()!).ToList();

        Assert.Equal(16, held.Count + settled.Count + network.Count);
        Assert.Equal(16, held.Concat(settled).Concat(network).Distinct(StringComparer.Ordinal).Count());

        // Every settled refusal names the reason it was settled on.
        foreach (var entry in targets.GetProperty("SettledRefusalMembers").EnumerateArray())
        {
            Assert.Contains(entry.GetProperty("Reason").GetString(), Outcomes, StringComparer.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("Detail").GetString()));
        }
    }

    // ---- the evidence ----------------------------------------------------------------------------

    /// <summary>The acquisition stayed inside the sealed plan: same digest, no extra dispatch, no retry.</summary>
    [Fact]
    public void The_acquisition_stayed_inside_the_sealed_plan()
    {
        var targets = Read(TargetPath);
        var evidence = Read(EvidencePath);

        Assert.Equal(
            targets.GetProperty("DOM4FTargetManifestDigest").GetString(),
            evidence.GetProperty("DOM4FTargetManifestDigest").GetString());

        var maximum = evidence.GetProperty("MaximumAuthorisedDispatches").GetInt32();

        Assert.Equal(targets.GetProperty("MaximumAuthorisedDispatches").GetInt32(), maximum);
        Assert.True(evidence.GetProperty("DispatchesSent").GetInt32() <= maximum);
        Assert.Equal(evidence.GetProperty("DispatchesSent").GetInt32(), evidence.GetProperty("HttpRequestsObserved").GetInt32());
        Assert.Equal(0, evidence.GetProperty("Retries").GetInt32());
        Assert.Equal(0, evidence.GetProperty("RequestFailures").GetInt32());
        Assert.True(evidence.GetProperty("StoragePreflightPassed").GetBoolean());
        Assert.Equal("sec-edgar", evidence.GetProperty("Source").GetString());

        // Every acquired document belongs to a sealed request.
        var sealedAccessions = targets.GetProperty("Requests").EnumerateArray()
            .Select(request => request.GetProperty("Accession").GetString())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var claim in evidence.GetProperty("Claims").EnumerateArray())
        {
            foreach (var document in claim.GetProperty("AcquiredDocuments").EnumerateArray())
            {
                Assert.Contains(document.GetProperty("Accession").GetString(), sealedAccessions);
                Assert.Equal("ExternalDurable", document.GetProperty("StorageClass").GetString());
                Assert.Equal(64, document.GetProperty("Sha256").GetString()!.Length);
            }
        }
    }

    /// <summary>Every outcome is in the closed set, and every proven event names two dated anchors.</summary>
    [Fact]
    public void Every_outcome_is_closed_and_every_proof_names_two_anchors()
    {
        var evidence = Read(EvidencePath);

        var claims = evidence.GetProperty("Claims").EnumerateArray().ToList();

        Assert.Equal(16, claims.Count);

        var proven = 0;

        foreach (var claim in claims)
        {
            Assert.Contains(claim.GetProperty("Outcome").GetString(), Outcomes, StringComparer.Ordinal);

            foreach (var verdict in claim.GetProperty("EventVerdicts").EnumerateArray())
            {
                Assert.Contains(verdict.GetProperty("Outcome").GetString(), Outcomes, StringComparer.Ordinal);

                if (!verdict.GetProperty("Proven").GetBoolean())
                {
                    continue;
                }

                proven++;

                var earlier = verdict.GetProperty("EarlierAnchor").GetString();
                var later = verdict.GetProperty("LaterAnchor").GetString();

                Assert.False(string.IsNullOrWhiteSpace(earlier));
                Assert.False(string.IsNullOrWhiteSpace(later));

                // Two anchors means two filings: one document cannot bound both sides of an event.
                Assert.NotEqual(earlier!.Split('|')[1], later!.Split('|')[1]);

                // And the event sits inside the dates they bound.
                var date = DateOnly.Parse(verdict.GetProperty("EventDate").GetString()!, CultureInfo.InvariantCulture);

                Assert.True(DateOnly.Parse(earlier.Split('|')[0], CultureInfo.InvariantCulture) <= date);
                Assert.True(DateOnly.Parse(later.Split('|')[0], CultureInfo.InvariantCulture) >= date);
            }
        }

        Assert.Equal(evidence.GetProperty("CandidatesNewlyProven").GetInt32(), proven);
    }

    /// <summary>Every instrument claim names its raw evidence, its source and the contract that read it.</summary>
    [Fact]
    public void Every_instrument_claim_is_bound_to_its_bytes()
    {
        foreach (var claim in Read(EvidencePath).GetProperty("Claims").EnumerateArray())
        {
            foreach (var instrument in claim.GetProperty("InstrumentClaims").EnumerateArray())
            {
                Assert.Equal(64, instrument.GetProperty("RawEvidenceHash").GetString()!.Length);
                Assert.Equal("sec-edgar", instrument.GetProperty("Source").GetString());
                Assert.False(string.IsNullOrWhiteSpace(instrument.GetProperty("Accession").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(instrument.GetProperty("Document").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(instrument.GetProperty("TradingSymbol").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(instrument.GetProperty("SecurityTitle").GetString()));

                Assert.Contains(
                    instrument.GetProperty("ExtractionContract").GetString(),
                    Contracts,
                    StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Nothing in any DOM-4F declaration leaks a secret or a machine path.</summary>
    [Fact]
    public void Nothing_leaks()
    {
        foreach (var relative in new[] { GapPath, TargetPath, EvidencePath })
        {
            var path = Path.Combine(
                DurableSplitArchive.Anchor(),
                relative.Replace('/', Path.DirectorySeparatorChar));

            var text = File.ReadAllText(path);

            foreach (var marker in SecretMarkers)
            {
                Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\\\", text, StringComparison.Ordinal);
            Assert.DoesNotContain("@gmail", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The corpus keys DOM-4D resolved, so the gap can be derived without a database.</summary>
    private static HashSet<string> Resolved() =>
        Read(Dom4dLandingSet.LandingDeclaration).GetProperty("Entries").EnumerateArray()
            .Select(entry => string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.GetProperty("VendorSymbol").GetString()}|{entry.GetProperty("EffectiveDate").GetString()}"))
            .ToHashSet(StringComparer.Ordinal);
}
