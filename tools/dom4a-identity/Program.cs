using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.Investment.Application;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AI.Investment.Tools.Dom4aIdentity;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom4a-identity";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}

/// <summary>Counts every outbound HTTP request the composition makes, on every client.</summary>
internal sealed class DispatchCounter
{
    private int _count;

    internal ConcurrentBag<string> Requests { get; } = [];

    internal int Count => Volatile.Read(ref _count);

    internal void Observe(HttpRequestMessage request)
    {
        Interlocked.Increment(ref _count);

        var uri = request.RequestUri;

        Requests.Add(uri is null
            ? request.Method + " (no uri)"
            : string.Create(CultureInfo.InvariantCulture, $"{request.Method} {uri.Scheme}://{uri.Host}{uri.AbsolutePath}"));
    }
}

/// <summary>The per-client link into the shared counter.</summary>
internal sealed class DispatchCounterHandler(DispatchCounter counter) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        counter.Observe(request);

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>One authorised symbol whose instrument identity is unresolved.</summary>
internal sealed record Target(
    string VendorSymbol,
    string Cik,
    int SplitCandidateCount,
    DateOnly EarliestEvent,
    DateOnly LatestEvent,
    bool PointersHeld,
    int MaxDispatches);

/// <summary>A filing pointer: the complete triple EDGAR needs to serve a document.</summary>
internal sealed record Pointer(string Accession, string PrimaryDocument, DateOnly FilingDate, string Form);

/// <summary>
/// One issuer statement about one registered class, read from inline-XBRL cover-page facts.
/// </summary>
/// <remarks>
/// The XBRL context member is what makes this an INSTRUMENT claim rather than an issuer claim. A
/// cover page that registers common stock and warrants carries two of these, under two contexts, and
/// merging them would be exactly the conflation this stage exists to prevent.
/// </remarks>
internal sealed record ClassClaim(string ContextId, string Member, string Title, string Symbol, string Exchange);

internal static class Program
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The identity this repository presents to SEC EDGAR. Not a secret.</summary>
    private const string SecApplicationName = "AI-Investment-Analyst";

    /// <summary>The scope, fixed by DOM-4A §11.</summary>
    private const int AuthorisedSymbols = 12;

    /// <summary>
    /// 128 MiB of returned bytes, total.
    /// </summary>
    /// <remarks>
    /// A filing document is small - the ten already held average 48 KB - but a submissions index is
    /// not: the four held for this population run to a thousand filings each. 128 MiB covers both
    /// generously at this target count and still stops a run that has gone wrong.
    /// </remarks>
    private const long OperationByteCeiling = 128L * 1024 * 1024;

    /// <summary>The forms that carry a Section 12(b) cover table.</summary>
    private static readonly string[] CoverPageForms = ["8-K", "10-K", "10-Q"];

    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom4a_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var candidatesPath = Argument(args, "--candidates") ?? throw new InvalidOperationException("--candidates is required.");
        var externalRoot = Argument(args, "--external-root") ?? throw new InvalidOperationException("--external-root is required.");
        var outPath = Argument(args, "--out") ?? throw new InvalidOperationException("--out is required.");
        var execute = args.Contains("--execute", StringComparer.Ordinal);

        Console.WriteLine("DOM-4A security identity evidence acquisition canary");
        Console.WriteLine("  mode          : " + (execute ? "EXECUTE (provider requests will be sent)" : "DRY RUN (no network)"));

        // ---- 1. the sealed candidate declaration, re-verified from its own rule -------------------

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(candidatesPath));
        var root = document.RootElement;

        var targets = root.GetProperty("Targets").EnumerateArray()
            .Select(entry => new Target(
                entry.GetProperty("VendorSymbol").GetString()!,
                entry.GetProperty("Cik").GetString()!,
                entry.GetProperty("SplitCandidateCount").GetInt32(),
                DateOnly.Parse(entry.GetProperty("EarliestEventDate").GetString()!, CultureInfo.InvariantCulture),
                DateOnly.Parse(entry.GetProperty("LatestEventDate").GetString()!, CultureInfo.InvariantCulture),
                entry.GetProperty("FilingPointersHeld").GetString() == "yes",
                entry.GetProperty("MaxDispatchesForSymbol").GetInt32()))
            .ToList();

        var declaredDigest = root.GetProperty("DOM4ACanaryManifestDigest").GetString()!;
        var recomputed = CandidateDigest(root);
        var maxDispatches = root.GetProperty("MaximumDispatches").GetInt32();

        Console.WriteLine("  symbols       : " + targets.Count);
        Console.WriteLine("  digest        : " + recomputed);
        Console.WriteLine("  max dispatches: " + maxDispatches);

        if (!string.Equals(declaredDigest, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The candidate declaration does not hash to the digest it declares.");
            return 2;
        }

        if (targets.Count != AuthorisedSymbols)
        {
            Console.WriteLine($"STOPPING. DOM-4A authorises exactly {AuthorisedSymbols} symbols; this declaration holds {targets.Count}.");
            return 3;
        }

        if (maxDispatches != targets.Sum(target => target.MaxDispatches))
        {
            Console.WriteLine("STOPPING. The declared dispatch ceiling is not the sum of its own per-symbol budgets.");
            return 4;
        }

        var malformed = targets
            .Where(target => target.Cik.Length != 10 || !target.Cik.All(char.IsAsciiDigit) || target.EarliestEvent > target.LatestEvent)
            .ToList();

        if (malformed.Count > 0)
        {
            Console.WriteLine($"STOPPING. {malformed.Count} target(s) carry no ten-digit CIK or an inverted event range.");
            return 5;
        }

        var executionDigest = ExecutionDigest(targets, maxDispatches);

        Console.WriteLine("  execution digest : " + executionDigest);
        Console.WriteLine("  byte ceiling     : " + OperationByteCeiling.ToString("N0", CultureInfo.InvariantCulture));

        // ---- 2. the real composition --------------------------------------------------------------

        var apiDirectory = Path.Combine(repository, "src", "AI.Investment.Api");

        var secrets = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "UserSecrets", ApiUserSecretsId, "secrets.json");

        var configuration = new ConfigurationBuilder()
            .SetBasePath(apiDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddJsonFile(secrets, optional: true)
            .AddEnvironmentVariables()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Unreachable: no production mutation is possible from a composition that cannot open
                // a connection. It also means production filing pointers are unreadable here, which is
                // why the pointer rule is "a held submissions document, or one request".
                ["Database:ConnectionString"] = UnreachableDatabase,

                ["RawEvidence:ExternalRootPath"] = externalRoot,
                ["RawEvidence:DefaultStorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),

                ["Providers:SecEdgar:Enabled"] = "true",
                ["Providers:SecEdgar:ApplicationName"] = SecApplicationName,
                ["Providers:Eodhd:Enabled"] = "false",
            })
            .Build();

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new ToolEnvironment { ContentRootPath = apiDirectory });
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddApplication();
        services.AddInfrastructure(configuration);
        AI.Investment.Infrastructure.Ingestion.AcquisitionSourceGuard.AddAcquisitionSourceGuard(services);

        var counter = new DispatchCounter();

        services.ConfigureHttpClientDefaults(builder => builder.AddHttpMessageHandler(() => new DispatchCounterHandler(counter)));

        await using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;

        var providers = sp.GetServices<IDataProvider>().ToList();
        var archive = sp.GetRequiredService<ExternalRawEvidenceStore>();
        var preflight = sp.GetRequiredService<AcquisitionStoragePreflight>();
        var limiter = sp.GetRequiredService<IProviderRateLimiter>();

        Console.WriteLine("  connectors    : " + string.Join(", ", providers.Select(p => p.SourceId.Value)));

        if (providers.Any(p => p.SourceId.Value.StartsWith("eodhd", StringComparison.Ordinal)))
        {
            Console.WriteLine("STOPPING. An EODHD connector is registered and DOM-4A authorises no EODHD request.");
            return 6;
        }

        // ---- 3. storage preflight, before any provider is dispatched -------------------------------

        var storage = await preflight.RunAsync(OperationByteCeiling);

        Console.WriteLine("  preflight     : " + (storage.Passed ? "PASS" : "FAIL"));

        foreach (var check in storage.Checks)
        {
            Console.WriteLine($"    [{(check.Passed ? "ok  " : "FAIL")}] {check.Name}: {check.Detail}");
        }

        if (!storage.Passed)
        {
            Console.WriteLine("STOPPING. Bytes acquired now could not be durably kept, so none are fetched.");
            await WriteAsync(outPath, declaredDigest, executionDigest, maxDispatches, [], storage, counter, executed: false);
            return 7;
        }

        if (!execute)
        {
            Console.WriteLine("DRY RUN complete. No provider was contacted. Re-run with --execute to send the plan.");
            await WriteAsync(outPath, declaredDigest, executionDigest, maxDispatches, [], storage, counter, executed: false);
            return 0;
        }

        var provider = providers.FirstOrDefault(p => p.SourceId.Value == "sec-edgar");

        if (provider is null)
        {
            Console.WriteLine("STOPPING. The sec-edgar connector is not registered.");
            return 8;
        }

        // ---- 4. one symbol at a time, sequential, no retry -------------------------------------------

        var results = new List<Dictionary<string, object?>>();
        var sent = 0;
        var acquired = 0L;

        foreach (var target in targets)
        {
            var documents = new List<Dictionary<string, object?>>();
            var notes = new List<string>();

            // ---- pointers: held, or exactly one submissions request ------------------------------
            List<Pointer> pointers;
            string pointerOrigin;

            var held = await HeldSubmissionsAsync(repository, externalRoot, target.Cik);

            if (held is not null)
            {
                pointers = ReadPointers(held.Value);
                pointerOrigin = "held submissions document; no request was spent";
            }
            else
            {
                if (sent >= maxDispatches || acquired >= OperationByteCeiling)
                {
                    Record(results, target, "RequestFailed", documents, null, "the sealed dispatch or byte budget was exhausted before pointers could be obtained");
                    continue;
                }

                if (!await WaitForPermitAsync(limiter, provider))
                {
                    Record(results, target, "RequestFailed", documents, null, "a rate-limit permit could not be obtained for the pointer request");
                    continue;
                }

                sent++;

                try
                {
                    var submissions = await provider.FetchAsync(IngestionRequest.Create(
                        SourceId.Create("sec-edgar"),
                        DataCategory.CompanyProfile,
                        Region.UnitedStates,
                        IngestionSubject.Create("Company", target.Cik),
                        CorrelationId.New(),
                        DateTime.UtcNow));

                    var stored = await archive.WriteAsync(submissions.Payload, "sec-edgar", "CompanyProfile");
                    var bytes = await archive.ReadAsync(stored.Address);

                    acquired += bytes.Length;

                    documents.Add(Document("CompanyProfile", $"submissions/CIK{target.Cik}.json", stored, bytes.Length));

                    using var parsed = JsonDocument.Parse(bytes);
                    pointers = ReadPointers(parsed.RootElement.Clone());
                    pointerOrigin = "one submissions request, spent on pointers and nothing else";
                }
                catch (Exception exception)
                {
                    // Recorded, never repeated.
                    Record(results, target, "RequestFailed", documents, null, "the pointer request failed: " + exception.GetType().Name);
                    continue;
                }
            }

            var eligible = pointers
                .Where(pointer => CoverPageForms.Contains(pointer.Form, StringComparer.Ordinal))
                .ToList();

            // ---- the two anchors, chosen deterministically ---------------------------------------
            var before = eligible
                .Where(pointer => pointer.FilingDate <= target.EarliestEvent)
                .OrderByDescending(pointer => pointer.FilingDate)
                .ThenBy(pointer => pointer.Accession, StringComparer.Ordinal)
                .FirstOrDefault();

            var after = eligible
                .Where(pointer => pointer.FilingDate >= target.LatestEvent)
                .OrderBy(pointer => pointer.FilingDate)
                .ThenBy(pointer => pointer.Accession, StringComparer.Ordinal)
                .FirstOrDefault();

            if (before is null)
            {
                notes.Add("no cover-page filing is held on or before the earliest split event, so no lower bound can be evidenced");
            }

            if (after is null)
            {
                notes.Add("no cover-page filing is held on or after the latest split event, so no upper bound can be evidenced");
            }

            var claims = new List<(DateOnly Date, string Accession, ClassClaim Claim)>();

            foreach (var anchor in new[] { before, after }.Where(a => a is not null).Select(a => a!).DistinctBy(a => a.Accession, StringComparer.Ordinal))
            {
                if (sent >= maxDispatches || acquired >= OperationByteCeiling)
                {
                    notes.Add("the sealed dispatch or byte budget stopped this anchor");
                    continue;
                }

                if (!await WaitForPermitAsync(limiter, provider))
                {
                    notes.Add("a rate-limit permit could not be obtained for an anchor");
                    continue;
                }

                sent++;

                try
                {
                    var subject = $"{target.Cik}|{anchor.Accession}|{anchor.PrimaryDocument}";

                    var response = await provider.FetchAsync(IngestionRequest.Create(
                        SourceId.Create("sec-edgar"),
                        DataCategory.RegulatoryFilingDocuments,
                        Region.UnitedStates,
                        IngestionSubject.Create("FilingDocument", subject),
                        CorrelationId.New(),
                        DateTime.UtcNow));

                    var stored = await archive.WriteAsync(response.Payload, "sec-edgar", "RegulatoryFilingDocuments");
                    var bytes = await archive.ReadAsync(stored.Address);

                    acquired += bytes.Length;

                    var text = Encoding.UTF8.GetString(bytes);
                    var extracted = ExtractClassClaims(text);

                    var record = Document("RegulatoryFilingDocuments", subject, stored, bytes.Length);

                    record["Accession"] = anchor.Accession;
                    record["Form"] = anchor.Form;
                    record["FilingDate"] = anchor.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    record["Anchor"] = anchor == before ? "before" : "after";
                    record["ClassClaims"] = extracted.Select(claim => new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["ContextId"] = claim.ContextId,
                        ["Member"] = claim.Member,
                        ["Security12bTitle"] = claim.Title,
                        ["TradingSymbol"] = claim.Symbol,
                        ["SecurityExchangeName"] = claim.Exchange,
                    }).ToList();

                    documents.Add(record);

                    foreach (var claim in extracted)
                    {
                        claims.Add((anchor.FilingDate, anchor.Accession, claim));
                    }
                }
                catch (Exception exception)
                {
                    notes.Add("an anchor request failed and was not repeated: " + exception.GetType().Name);
                }
            }

            Classify(results, target, documents, claims, notes, pointerOrigin, eligible.Count, before, after);

            Console.WriteLine(FormattableString.Invariant(
                $"    {target.VendorSymbol,-10} cik={target.Cik} docs={documents.Count} claims={claims.Count} sent={sent}/{maxDispatches}"));
        }

        Console.WriteLine(FormattableString.Invariant($"  dispatches sent : {sent}   bytes {acquired:N0}"));
        Console.WriteLine(FormattableString.Invariant($"  http requests   : {counter.Count}"));

        await WriteAsync(outPath, declaredDigest, executionDigest, maxDispatches, results, storage, counter, executed: true);

        Console.WriteLine("  results       : " + outPath);

        return 0;
    }

    /// <summary>
    /// Decides the outcome for one symbol from its claims alone.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Every branch is an equality test on evidence.</strong> No score, no threshold, no
    /// nearest match, no preference for the likelier instrument. A symbol resolves only when exactly
    /// one registered class in the evidence carries that trading symbol, and remains unresolved when
    /// two do - because "probably the common stock" is the judgement this stage exists to refuse.
    /// </para>
    /// <para>
    /// The trading symbol is compared against the vendor symbol with the vendor's market suffix
    /// removed. That is a notation difference in one feed's key, not an identity inference: the
    /// declaration already records <c>.US</c> as EODHD's exchange suffix.
    /// </para>
    /// </remarks>
    private static void Classify(
        List<Dictionary<string, object?>> results,
        Target target,
        List<Dictionary<string, object?>> documents,
        List<(DateOnly Date, string Accession, ClassClaim Claim)> claims,
        List<string> notes,
        string pointerOrigin,
        int eligiblePointers,
        Pointer? before,
        Pointer? after)
    {
        var bare = target.VendorSymbol.EndsWith(".US", StringComparison.Ordinal)
            ? target.VendorSymbol[..^3]
            : target.VendorSymbol;

        var matching = claims
            .Where(entry => string.Equals(entry.Claim.Symbol, bare, StringComparison.Ordinal))
            .ToList();

        string outcome;
        string? title = null;
        string? member = null;
        string? validFrom = null;
        string? validTo = null;

        if (claims.Count == 0)
        {
            outcome = documents.Count == 0 ? "RequestFailed" : "NoEvidence";
            notes.Add("no inline-XBRL cover-page class facts were present in the documents obtained");
        }
        else if (matching.Count == 0)
        {
            outcome = "IssuerOnly";
            notes.Add("the issuer's cover pages name registered classes, but none of them trades under this vendor symbol, so the evidence identifies the issuer and not this instrument");
        }
        else
        {
            var distinctClasses = matching
                .Select(entry => entry.Claim.Member + "|" + entry.Claim.Title)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (distinctClasses.Count > 1)
            {
                outcome = "AmbiguousInstrument";
                notes.Add("more than one registered class carries this trading symbol in the evidence, and choosing between them would be a guess");
            }
            else
            {
                title = matching[0].Claim.Title;
                member = matching[0].Claim.Member;

                var lower = matching.Where(entry => before is not null && entry.Accession == before.Accession).ToList();
                var upper = matching.Where(entry => after is not null && entry.Accession == after.Accession).ToList();

                if (lower.Count > 0 && upper.Count > 0)
                {
                    validFrom = before!.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    validTo = after!.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    outcome = "IdentityProven";
                }
                else
                {
                    outcome = "InsufficientHistoricalValidity";
                    notes.Add("the instrument is identified, but only one side of the split event is evidenced, so no interval brackets the event and none is invented");
                }
            }
        }

        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["VendorSymbol"] = target.VendorSymbol,
            ["Cik"] = target.Cik,
            ["SplitCandidateCount"] = target.SplitCandidateCount,
            ["EarliestEventDate"] = target.EarliestEvent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["LatestEventDate"] = target.LatestEvent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["PointerOrigin"] = pointerOrigin,
            ["EligibleCoverPagePointers"] = eligiblePointers,
            ["BeforeAnchor"] = before is null ? null : before.Accession + " " + before.Form + " " + before.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["AfterAnchor"] = after is null ? null : after.Accession + " " + after.Form + " " + after.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["Outcome"] = outcome,
            ["Security12bTitle"] = title,
            ["XbrlClassMember"] = member,
            ["ValidFrom"] = validFrom,
            ["ValidTo"] = validTo,
            ["ValidityBasis"] = validFrom is null
                ? "no interval is evidenced"
                : "the issuer stated this class and symbol on both the before and after anchor dates; the interval is its two endpoints and is not extrapolated beyond them",
            ["Documents"] = documents,
            ["Notes"] = notes,
        });
    }

    /// <summary>
    /// Reads the cover-page class facts out of an inline-XBRL document.
    /// </summary>
    /// <remarks>
    /// Facts are grouped by <c>contextRef</c>, because the context is what says which registered
    /// class a fact is about. A document whose contexts carry no explicit member states one class;
    /// one that carries <c>CommonStockMember</c> and <c>WarrantMember</c> states two, and they stay
    /// two.
    /// </remarks>
    private static List<ClassClaim> ExtractClassClaims(string html)
    {
        var facts = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(
            html,
            "<ix:nonNumeric\\s+([^>]*?)>(.*?)</ix:nonNumeric>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(30)))
        {
            var attributes = match.Groups[1].Value;
            var name = Attribute(attributes, "name");
            var context = Attribute(attributes, "contextRef");

            if (name.Length == 0 || context.Length == 0)
            {
                continue;
            }

            if (!facts.TryGetValue(context, out var bag))
            {
                bag = new Dictionary<string, string>(StringComparer.Ordinal);
                facts[context] = bag;
            }

            bag[name] = Clean(match.Groups[2].Value);
        }

        var members = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(
            html,
            "<xbrli:context id=\"([^\"]+)\"(.*?)</xbrli:context>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(30)))
        {
            var explicitMember = Regex.Match(
                match.Groups[2].Value,
                "<xbrldi:explicitMember[^>]*>([^<]+)<",
                RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(30));

            members[match.Groups[1].Value] = explicitMember.Success ? explicitMember.Groups[1].Value.Trim() : string.Empty;
        }

        var claims = new List<ClassClaim>();

        foreach (var (context, bag) in facts.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            bag.TryGetValue("dei:TradingSymbol", out var symbol);

            if (string.IsNullOrWhiteSpace(symbol))
            {
                continue;
            }

            bag.TryGetValue("dei:Security12bTitle", out var title);
            bag.TryGetValue("dei:SecurityExchangeName", out var exchange);

            claims.Add(new ClassClaim(
                context,
                members.GetValueOrDefault(context, string.Empty),
                title ?? string.Empty,
                symbol,
                exchange ?? string.Empty));
        }

        return claims;
    }

    private static string Attribute(string attributes, string name)
    {
        var match = Regex.Match(attributes, name + "=\"([^\"]*)\"", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(30));

        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static string Clean(string value) =>
        Regex.Replace(
            Regex.Replace(value, "<[^>]+>", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(30))
                .Replace("&#160;", " ", StringComparison.Ordinal)
                .Replace("&nbsp;", " ", StringComparison.Ordinal)
                .Replace("&amp;", "&", StringComparison.Ordinal),
            "\\s+",
            " ",
            RegexOptions.None,
            TimeSpan.FromSeconds(30)).Trim();

    /// <summary>The complete filing triples in a submissions document, in EDGAR's own order.</summary>
    private static List<Pointer> ReadPointers(JsonElement submissions)
    {
        var pointers = new List<Pointer>();

        if (!submissions.TryGetProperty("filings", out var filings)
            || !filings.TryGetProperty("recent", out var recent))
        {
            return pointers;
        }

        var accessions = recent.GetProperty("accessionNumber").EnumerateArray().ToList();
        var documents = recent.GetProperty("primaryDocument").EnumerateArray().ToList();
        var dates = recent.GetProperty("filingDate").EnumerateArray().ToList();
        var forms = recent.GetProperty("form").EnumerateArray().ToList();
        var inline = recent.GetProperty("isInlineXBRL").EnumerateArray().ToList();

        for (var index = 0; index < accessions.Count; index++)
        {
            var primary = documents[index].GetString();

            // A primary document carrying a path separator is an EDGAR viewer rendering rather than
            // the stored document - F3 recorded every 25-NSE doing exactly this. Skipped, not rewritten.
            if (string.IsNullOrWhiteSpace(primary) || primary.Contains('/', StringComparison.Ordinal))
            {
                continue;
            }

            // Cover-page facts are only machine-readable where the filing is inline XBRL. A document
            // without them would have to be read by scraping layout, which is not deterministic.
            if (inline[index].ValueKind == JsonValueKind.Number ? inline[index].GetInt32() != 1 : !inline[index].GetBoolean())
            {
                continue;
            }

            if (!DateOnly.TryParse(dates[index].GetString(), CultureInfo.InvariantCulture, out var filed))
            {
                continue;
            }

            pointers.Add(new Pointer(accessions[index].GetString()!, primary, filed, forms[index].GetString() ?? string.Empty));
        }

        return pointers;
    }

    /// <summary>A submissions document already in the external store for this CIK, if there is one.</summary>
    private static async Task<JsonElement?> HeldSubmissionsAsync(string repository, string externalRoot, string cik)
    {
        var manifestPath = Path.Combine(repository, "declarations", "raw-evidence-manifest.json");

        if (!File.Exists(manifestPath))
        {
            return null;
        }

        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath));

        var match = manifest.RootElement.GetProperty("Objects").EnumerateArray()
            .FirstOrDefault(entry =>
                entry.GetProperty("PayloadKind").GetString() == "CompanyProfile"
                && entry.GetProperty("Subject").GetString() == cik
                && entry.GetProperty("StorageClass").GetString() == "ExternalDurable");

        if (match.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var relative = match.GetProperty("RelativeObjectPath").GetString()!;
        var path = Path.Combine(externalRoot, relative.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(path))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(path);

        // Content addressing: the object verifies against its own name before it is trusted.
        if (!string.Equals(
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            match.GetProperty("Sha256").GetString(),
            StringComparison.Ordinal))
        {
            return null;
        }

        return JsonDocument.Parse(bytes).RootElement.Clone();
    }

    private static Dictionary<string, object?> Document(string kind, string subject, RawEvidenceWriteResult stored, int length) =>
        new(StringComparer.Ordinal)
        {
            ["PayloadKind"] = kind,
            ["Subject"] = subject,
            ["Sha256"] = stored.Address.ContentHash.Value,
            ["ByteLength"] = length,
            ["StorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),
            ["RelativeObjectPath"] = stored.Address.RelativeObjectPath,
            ["ObjectWasAlreadyHeld"] = stored.Outcome == RawEvidenceWriteOutcome.Reused,
            ["RetrievedAtUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };

    private static void Record(
        List<Dictionary<string, object?>> results,
        Target target,
        string outcome,
        List<Dictionary<string, object?>> documents,
        string? title,
        string note) =>
        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["VendorSymbol"] = target.VendorSymbol,
            ["Cik"] = target.Cik,
            ["SplitCandidateCount"] = target.SplitCandidateCount,
            ["EarliestEventDate"] = target.EarliestEvent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["LatestEventDate"] = target.LatestEvent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["Outcome"] = outcome,
            ["Security12bTitle"] = title,
            ["ValidFrom"] = null,
            ["ValidTo"] = null,
            ["Documents"] = documents,
            ["Notes"] = new List<string> { note },
        });

    private static async Task<bool> WaitForPermitAsync(IProviderRateLimiter limiter, IDataProvider provider)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (await limiter.TryAcquireAsync(provider.SourceId, provider.Capabilities.Quota, DateTime.UtcNow))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        return false;
    }

    private static async Task WriteAsync(
        string path,
        string candidateDigest,
        string executionDigest,
        int maxDispatches,
        List<Dictionary<string, object?>> results,
        StoragePreflightResult storage,
        DispatchCounter counter,
        bool executed)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "security-identity-acquisition-result-dom4a@1",
            ["Stage"] = "DOM-4A",
            ["Executed"] = executed,
            ["CandidateManifestDigest"] = candidateDigest,
            ["ExecutionManifestDigest"] = executionDigest,
            ["MaximumDispatches"] = maxDispatches,
            ["OperationByteCeiling"] = OperationByteCeiling,
            ["StoragePreflightPassed"] = storage.Passed,
            ["StoragePreflightChecks"] = storage.Checks.Select(check => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Name"] = check.Name,
                ["Passed"] = check.Passed,
                ["Detail"] = check.Detail,
            }).ToList(),
            ["HttpRequestCount"] = counter.Count,
            ["HttpRequestPaths"] = counter.Requests.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            ["Results"] = results,
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });

        await File.WriteAllTextAsync(path, json.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
    }

    private static string CandidateDigest(JsonElement root)
    {
        var ordered = root.GetProperty("Targets").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("dom4a-security-identity-canary@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("SplitCandidateCount").GetInt32().ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(ordered[index].GetProperty("MaxDispatchesForSymbol").GetInt32().ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(ordered[index].GetProperty("SelectionHash").GetString());

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string ExecutionDigest(List<Target> targets, int maxDispatches)
    {
        var ordered = targets.OrderBy(target => target.VendorSymbol, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();

        builder.Append("dom4a-execution-manifest@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append(maxDispatches.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].VendorSymbol).Append('\t')
                .Append(ordered[index].Cik).Append('\t')
                .Append("sec-edgar").Append('\t')
                .Append(ordered[index].PointersHeld ? "held-pointers" : "one-submissions-then-documents").Append('\t')
                .Append(ordered[index].EarliestEvent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\t')
                .Append(ordered[index].LatestEvent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\t')
                .Append("ExternalDurable");

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);

        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
