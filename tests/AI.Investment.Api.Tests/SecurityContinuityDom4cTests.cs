using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AI.Investment.Tests.Evidence;
using Xunit;

namespace AI.Investment.Api.Tests;

/// <summary>
/// That DOM-4C proved continuity where an issuer said so, and refused everywhere else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two of five, and the three refusals are each a different fact.</strong> LogicMark and Big
/// Digital Energy both told the SEC their ticker was changing and named both symbols; Datavault and
/// Sonida filed inside the same derived window and said no such thing; and Clearside never renamed at
/// all - its <c>Q</c> is a bankruptcy suffix the market applies, not anything the issuer stated, so
/// there was no filing to ask for and none was requested.
/// </para>
/// <para>
/// <strong>The acceptance rule is quotable, and the quotes are in the declaration.</strong> Both
/// identifiers were supplied in advance, so the only judgement left was whether the issuer described
/// a change between them - and the sentence that decided it is recorded verbatim for a reader to
/// disagree with.
/// </para>
/// </remarks>
public sealed class SecurityContinuityDom4cTests
{
    private const string EvidencePath = "declarations/security-identity-continuity-evidence-dom4c.json";
    private const string TargetPath = "declarations/security-identity-continuity-dom4c.json";
    private const string Dom4bEvidencePath = "declarations/security-identity-evidence-dom4b.json";
    private const string ManifestPath = "declarations/raw-evidence-manifest.json";
    private const string LedgerPath = "declarations/raw-evidence-loss-ledger.json";

    private static readonly string[] SecretMarkers =
        ["api_token", "apikey", "api_key", "password", "secret", "bearer", "authorization"];

    /// <summary>The closed outcome set DOM-4C §17 defines.</summary>
    private static readonly string[] Outcomes =
    [
        "ContinuityProven",
        "ContinuityExplicitButClassMismatch",
        "ContinuityAmbiguous",
        "NoContinuityStatement",
        "NoRelevantFiling",
        "RequestFailed",
        "InsufficientTemporalEvidence",
        "OtherExplicitRefusal",
    ];

    private static string Path_(string relative) =>
        Path.Combine(DurableSplitArchive.Anchor(), relative.Replace('/', Path.DirectorySeparatorChar));

    private static JsonElement Read(string relative)
    {
        var path = Path_(relative);

        Assert.True(File.Exists(path), relative);

        return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
    }

    private static List<JsonElement> Claims() => [.. Read(EvidencePath).GetProperty("Claims").EnumerateArray()];

    private static DateOnly Date(string value) => DateOnly.Parse(value, CultureInfo.InvariantCulture);

    // ---- population and authorisation ------------------------------------------------------------

    /// <summary>
    /// The five cases are the DOM-4B rename population, derived rather than copied from prose.
    /// </summary>
    /// <remarks>
    /// DOM-4B records zero cases under <c>SymbolChangedAcrossAnchors</c> - that label is for anchors
    /// that disagree with each other, and these five have anchors that agree with each other and
    /// disagree with the vendor key. They live under <c>OtherExplicitRefusal</c> with a refusal detail.
    /// The population is the same five either way, and this recomputes it rather than trusting the
    /// name.
    /// </remarks>
    [Fact]
    public void The_rename_population_is_exactly_what_dom4b_recorded()
    {
        var fromDom4b = Read(Dom4bEvidencePath).GetProperty("Claims").EnumerateArray()
            .Where(claim => claim.GetProperty("RefusalDetail").ValueKind != JsonValueKind.Null
                && claim.GetProperty("RefusalDetail").GetString() == "VendorSymbolNotIssuerStatedAtEvent")
            .ToDictionary(
                claim => claim.GetProperty("VendorSymbol").GetString()!,
                claim => claim.GetProperty("IssuerStatedSymbolAtAnchors").GetString()!,
                StringComparer.Ordinal);

        Assert.Equal(5, fromDom4b.Count);
        Assert.Equal(0, Read(Dom4bEvidencePath).GetProperty("SymbolChangedAcrossAnchorsSymbols").GetInt32());

        var claims = Claims();

        Assert.Equal(5, claims.Count);
        Assert.Equal(5, Read(EvidencePath).GetProperty("RenameCaseCount").GetInt32());
        Assert.Equal(10, Read(EvidencePath).GetProperty("RenameCandidateCount").GetInt32());

        foreach (var claim in claims)
        {
            var symbol = claim.GetProperty("VendorSymbol").GetString()!;

            Assert.True(fromDom4b.ContainsKey(symbol), symbol);

            // The old identifier is what DOM-4B's anchors stated; the new one is the vendor key.
            Assert.Equal(fromDom4b[symbol], claim.GetProperty("OldIdentifier").GetString());
            Assert.Equal(symbol[..^3], claim.GetProperty("NewIdentifier").GetString());
        }
    }

    /// <summary>Inside the sealed plan, inside the hard ceiling, nothing retried, nothing failed.</summary>
    [Fact]
    public void Dispatches_stayed_inside_the_sealed_plan()
    {
        var evidence = Read(EvidencePath);
        var target = Read(TargetPath);

        var ceiling = target.GetProperty("MaximumAuthorisedDispatches").GetInt32();

        Assert.Equal(15, ceiling);
        Assert.Equal(
            ceiling,
            target.GetProperty("Cases").EnumerateArray().Sum(entry => entry.GetProperty("MaxDispatchesForCase").GetInt32()));

        Assert.Equal(40, target.GetProperty("HardSafetyCeiling").GetInt32());
        Assert.True(ceiling <= 40);

        Assert.InRange(evidence.GetProperty("ActualDispatches").GetInt32(), 0, ceiling);
        Assert.Equal(0, evidence.GetProperty("RetryCount").GetInt32());
        Assert.Equal(0, evidence.GetProperty("FailedResponses").GetInt32());
        Assert.True(evidence.GetProperty("StoragePreflightPassed").GetBoolean());
    }

    /// <summary>Every request sat inside its own case's derived window.</summary>
    [Fact]
    public void Every_authorised_request_sits_inside_its_own_derived_window()
    {
        foreach (var entry in Read(TargetPath).GetProperty("Cases").EnumerateArray())
        {
            var boundary = entry.GetProperty("IssuerNameChangeBoundary");

            if (boundary.ValueKind == JsonValueKind.Null)
            {
                // No boundary means no window, and no window means no request.
                Assert.Empty(entry.GetProperty("AuthorisedRequests").EnumerateArray());

                continue;
            }

            var centre = Date(boundary.GetString()!);

            Assert.Equal(centre.AddDays(-21), Date(entry.GetProperty("ContinuitySearchFrom").GetString()!));
            Assert.Equal(centre.AddDays(21), Date(entry.GetProperty("ContinuitySearchTo").GetString()!));

            foreach (var request in entry.GetProperty("AuthorisedRequests").EnumerateArray())
            {
                var filed = Date(request.GetProperty("FilingDate").GetString()!);

                Assert.InRange(filed, centre.AddDays(-21), centre.AddDays(21));
                Assert.DoesNotContain("/", request.GetProperty("PrimaryDocument").GetString()!, StringComparison.Ordinal);
            }
        }
    }

    // ---- the continuity decision ------------------------------------------------------------------

    /// <summary>Two proven, three refused, every outcome in the closed set.</summary>
    [Fact]
    public void Every_outcome_is_in_the_closed_set_and_the_tally_reconciles()
    {
        var evidence = Read(EvidencePath);
        var claims = Claims();

        Assert.All(claims, claim => Assert.Contains(claim.GetProperty("Outcome").GetString(), Outcomes));

        Assert.Equal(2, evidence.GetProperty("ContinuityProvenCount").GetInt32());
        Assert.Equal(2, evidence.GetProperty("NoContinuityStatementCount").GetInt32());
        Assert.Equal(1, evidence.GetProperty("NoRelevantFilingCount").GetInt32());
        Assert.Equal(0, evidence.GetProperty("ContinuityExplicitButClassMismatchCount").GetInt32());
        Assert.Equal(0, evidence.GetProperty("ContinuityAmbiguousCount").GetInt32());
        Assert.Equal(0, evidence.GetProperty("RequestFailedCount").GetInt32());

        Assert.Equal(
            claims.Count,
            evidence.GetProperty("ContinuityProvenCount").GetInt32()
                + evidence.GetProperty("NoContinuityStatementCount").GetInt32()
                + evidence.GetProperty("NoRelevantFilingCount").GetInt32());

        Assert.Equal(6, evidence.GetProperty("ProvenCandidateCount").GetInt32());
    }

    /// <summary>
    /// A proven case carries the issuer's own sentence, naming both symbols and a change.
    /// </summary>
    [Fact]
    public void A_proven_case_quotes_the_issuer_naming_both_symbols()
    {
        var proven = Claims().Where(claim => claim.GetProperty("Outcome").GetString() == "ContinuityProven").ToList();

        Assert.Equal(2, proven.Count);

        foreach (var claim in proven)
        {
            var evidence = claim.GetProperty("ContinuityEvidence");

            Assert.NotEqual(JsonValueKind.Null, evidence.ValueKind);

            var quote = evidence.GetProperty("Quote").GetString()!;
            var old = claim.GetProperty("OldIdentifier").GetString()!;
            var renamed = claim.GetProperty("NewIdentifier").GetString()!;

            // Both identifiers really are in the sentence, as standalone tokens.
            Assert.Matches($@"(?<![A-Za-z0-9]){System.Text.RegularExpressions.Regex.Escape(old)}(?![A-Za-z0-9])", quote);
            Assert.Matches($@"(?<![A-Za-z0-9]){System.Text.RegularExpressions.Regex.Escape(renamed)}(?![A-Za-z0-9])", quote);

            // And the phrase that accepted it really is in the sentence.
            Assert.Contains(evidence.GetProperty("MatchedPhrase").GetString()!, quote, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("sec-edgar", evidence.GetProperty("Source").GetString());
            Assert.Equal("issuer-filing", evidence.GetProperty("SourceAuthority").GetString());
            Assert.NotEmpty(evidence.GetProperty("Accession").GetString()!);
            Assert.NotEmpty(evidence.GetProperty("SourceDocumentSha256").GetString()!);
        }
    }

    /// <summary>
    /// The transition date comes from the issuer's sentence, and never from the filing date.
    /// </summary>
    /// <remarks>
    /// Big Digital Energy filed on the 23rd and the symbol changed on the 30th; LogicMark filed on
    /// 2 March about a press release dated 1 March, and the symbol changed on the 2nd. Either
    /// substitution would move a boundary between two identifier intervals by days.
    /// </remarks>
    [Fact]
    public void The_transition_date_is_the_stated_one_and_bounds_both_intervals()
    {
        foreach (var claim in Claims().Where(claim => claim.GetProperty("Outcome").GetString() == "ContinuityProven"))
        {
            var transition = Date(claim.GetProperty("StatedTransitionDate").GetString()!);
            var quote = claim.GetProperty("ContinuityEvidence").GetProperty("Quote").GetString()!;

            // The date is one the issuer's own sentence contains.
            Assert.Contains(
                transition.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture),
                quote,
                StringComparison.Ordinal);

            // The two intervals are adjacent with no shared day.
            Assert.Equal(transition.AddDays(-1), Date(claim.GetProperty("OldIdentifierValidTo").GetString()!));
            Assert.Equal(transition, Date(claim.GetProperty("NewIdentifierValidFrom").GetString()!));

            Assert.True(Date(claim.GetProperty("OldIdentifierValidFrom").GetString()!) <= transition.AddDays(-1));
            Assert.True(Date(claim.GetProperty("NewIdentifierValidTo").GetString()!) >= transition);
        }

        // Neither proven case used its filing date as the transition.
        var bgde = Claims().Single(claim => claim.GetProperty("VendorSymbol").GetString() == "BGDE.US");

        Assert.NotEqual(
            bgde.GetProperty("ContinuityEvidence").GetProperty("FilingDate").GetString(),
            bgde.GetProperty("StatedTransitionDate").GetString());
    }

    /// <summary>A refusal asserts nothing at all, and says why.</summary>
    [Fact]
    public void A_refusal_asserts_nothing_and_names_its_reason()
    {
        foreach (var claim in Claims().Where(claim => claim.GetProperty("Outcome").GetString() != "ContinuityProven"))
        {
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("ContinuityEvidence").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("StatedTransitionDate").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("OldIdentifierValidFrom").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("OldIdentifierValidTo").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("NewIdentifierValidFrom").ValueKind);
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("NewIdentifierValidTo").ValueKind);
            Assert.NotEmpty(claim.GetProperty("Notes").EnumerateArray().ToList());
        }
    }

    /// <summary>
    /// CLSDQ is not a rename, and the absence of a filing is the finding rather than a gap.
    /// </summary>
    /// <remarks>
    /// The <c>Q</c> is a market convention for an issuer in bankruptcy, applied by the feed. Clearside
    /// reports no former name to the SEC at all, so no boundary existed, no window could be derived,
    /// and nothing was requested. Turning a suffix into a ticker rename is exactly the inference this
    /// stage refuses.
    /// </remarks>
    [Fact]
    public void The_bankruptcy_suffix_is_not_a_rename()
    {
        var clsdq = Claims().Single(claim => claim.GetProperty("VendorSymbol").GetString() == "CLSDQ.US");

        Assert.Equal("NoRelevantFiling", clsdq.GetProperty("Outcome").GetString());
        Assert.Equal("CLSD", clsdq.GetProperty("OldIdentifier").GetString());
        Assert.Equal("CLSDQ", clsdq.GetProperty("NewIdentifier").GetString());

        // No boundary, no window, no request, no document.
        Assert.Equal(JsonValueKind.Null, clsdq.GetProperty("IssuerNameChangeBoundary").ValueKind);
        Assert.Empty(clsdq.GetProperty("Documents").EnumerateArray());

        var target = Read(TargetPath).GetProperty("Cases").EnumerateArray()
            .Single(entry => entry.GetProperty("VendorSymbol").GetString() == "CLSDQ.US");

        Assert.Empty(target.GetProperty("AuthorisedRequests").EnumerateArray());
        Assert.Equal(0, target.GetProperty("MaxDispatchesForCase").GetInt32());

        // The suffix relationship is never treated as evidence: the new identifier is the old one plus
        // a letter, and that similarity proves nothing and is used for nothing.
        Assert.StartsWith(
            clsdq.GetProperty("OldIdentifier").GetString()!,
            clsdq.GetProperty("NewIdentifier").GetString()!,
            StringComparison.Ordinal);

        Assert.Equal(JsonValueKind.Null, clsdq.GetProperty("ContinuityEvidence").ValueKind);
    }

    /// <summary>
    /// A window that contained filings but no statement is refused, not inferred from the anchors.
    /// </summary>
    [Fact]
    public void Filings_without_a_statement_do_not_become_continuity()
    {
        var refused = Claims()
            .Where(claim => claim.GetProperty("Outcome").GetString() == "NoContinuityStatement")
            .ToList();

        Assert.Equal(2, refused.Count);

        foreach (var claim in refused)
        {
            // Documents were obtained - this is not a missing-evidence case.
            Assert.NotEmpty(claim.GetProperty("Documents").EnumerateArray().ToList());

            // And not one of them carried a statement.
            Assert.All(
                claim.GetProperty("Documents").EnumerateArray(),
                document => Assert.Equal(0, document.GetProperty("ContinuityStatementCount").GetInt32()));

            // Some of those filings show the old symbol on their cover and some the new one. That
            // juxtaposition is exactly what must NOT be read as a rename.
            Assert.Equal(JsonValueKind.Null, claim.GetProperty("ContinuityEvidence").ValueKind);
        }
    }

    // ---- storage, chain and leakage ----------------------------------------------------------------

    /// <summary>Every document is external-durable, manifest-bound once, and the chain holds.</summary>
    [Fact]
    public void Every_document_is_manifest_bound_and_the_chain_holds()
    {
        var manifest = Read(ManifestPath);

        var held = manifest.GetProperty("Objects").EnumerateArray()
            .GroupBy(entry => entry.GetProperty("Sha256").GetString()!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        var documents = 0;

        foreach (var claim in Claims())
        {
            foreach (var document in claim.GetProperty("Documents").EnumerateArray())
            {
                var hash = document.GetProperty("Sha256").GetString()!;
                var path = document.GetProperty("RelativeObjectPath").GetString()!;

                Assert.Equal("ExternalDurable", document.GetProperty("StorageClass").GetString());
                Assert.Equal($"sha256/{hash[..2]}/{hash[2..4]}/{hash}.raw", path);
                Assert.True(held.ContainsKey(hash), hash);
                Assert.Single(held[hash]);

                documents++;
            }
        }

        Assert.Equal(12, documents);
        Assert.Equal(12, Read(EvidencePath).GetProperty("ManifestObjectsAdded").GetInt32());

        // The link to the predecessor, and this stage's own recorded constants. The comparison
        // against the LIVE manifest deliberately does not live here: it belongs to the whole chain,
        // not to whichever stage happens to be last, and RawEvidenceManifestChainTests owns it.
        Assert.Equal(
            Read(Dom4bEvidencePath).GetProperty("MasterRawEvidenceManifestDigestAfter").GetString(),
            Read(EvidencePath).GetProperty("MasterRawEvidenceManifestDigestBefore").GetString());

        Assert.Equal(
            "79d8a4b97c5e0ec95cd4fc252d52f4fd8b9b6fd04cb5477b4b11c7cb45daa16b",
            Read(EvidencePath).GetProperty("MasterRawEvidenceManifestDigestAfter").GetString());

        Assert.Equal(118, manifest.GetProperty("TrackedRepositoryObjectCount").GetInt32());
    }

    /// <summary>The recovery campaign is untouched and nothing was credited.</summary>
    [Fact]
    public void The_recovery_campaign_is_untouched()
    {
        Assert.Equal("PAUSED", Read(EvidencePath).GetProperty("RecoveryCampaignStatus").GetString());
        Assert.Equal(0, Read(EvidencePath).GetProperty("IncidentallyHeldLostOriginalCount").GetInt32());

        Assert.Equal(
            "5db337b413fba750082d156f1bc450c8a4ef5cdc928cb308a5bbc03b8ac5f278",
            Read(LedgerPath).GetProperty("LossLedgerDigest").GetString());

        // None of the twelve is a lost original: the ledger records no filing documents at all.
        var lost = Read(LedgerPath).GetProperty("Entries").EnumerateArray()
            .Select(entry => entry.GetProperty("ContentHash").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var claim in Claims())
        {
            foreach (var document in claim.GetProperty("Documents").EnumerateArray())
            {
                Assert.DoesNotContain(document.GetProperty("Sha256").GetString()!, lost);
            }
        }

        var categories = Read("declarations/raw-evidence-recovery-dom3j-market-wide-disclosure.json")
            .GetProperty("StillMissingByCategory").EnumerateArray()
            .ToDictionary(row => row.GetProperty("Category").GetString()!, row => row.GetProperty("StillMissing").GetInt32(), StringComparer.Ordinal);

        Assert.Equal(1291, categories.Values.Sum());
    }

    /// <summary>The evidence digest reproduces, and nothing leaks.</summary>
    [Fact]
    public void The_evidence_digest_reproduces_and_nothing_leaks()
    {
        var evidence = Read(EvidencePath);

        var ordered = evidence.GetProperty("Claims").EnumerateArray()
            .OrderBy(claim => claim.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("dom4c-continuity-evidence@1").Append('\n');
        builder.Append(ordered.Count).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            var transition = ordered[index].GetProperty("StatedTransitionDate");

            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("OldIdentifier").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("NewIdentifier").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Outcome").GetString()).Append('\t')
                .Append(transition.ValueKind == JsonValueKind.Null ? string.Empty : transition.GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        Assert.Equal(
            evidence.GetProperty("DOM4CContinuityEvidenceDigest").GetString(),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant());

        foreach (var relative in new[] { EvidencePath, TargetPath, ManifestPath })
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
