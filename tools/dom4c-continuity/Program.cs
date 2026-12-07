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

namespace AI.Investment.Tools.Dom4cContinuity;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";

    public string ApplicationName { get; set; } = "dom4c-continuity";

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

/// <summary>One filing this stage is authorised to request, and why.</summary>
internal sealed record AuthorisedRequest(string Accession, string PrimaryDocument, DateOnly FilingDate, string Form, int DaysFromBoundary);

/// <summary>One rename whose continuity is in question.</summary>
internal sealed record ContinuityCase(
    string Cik,
    string VendorSymbol,
    string OldIdentifier,
    string NewIdentifier,
    string TitleAtAnchors,
    int UnresolvedCandidates,
    IReadOnlyList<DateOnly> EventDates,
    DateOnly? Boundary,
    IReadOnlyList<AuthorisedRequest> Requests,
    int MaxDispatches);

/// <summary>An issuer sentence that names both identifiers and a change between them.</summary>
internal sealed record ContinuityStatement(string Phrase, string Quote, int Offset);

internal static class Program
{
    private const string ApiUserSecretsId = "ai-investment-analyst-api-3d4afd62-d197-469b-b5f4-3d72f327e600";

    /// <summary>The identity this repository presents to SEC EDGAR. Not a secret.</summary>
    private const string SecApplicationName = "AI-Investment-Analyst";

    /// <summary>The scope, fixed by DOM-4C §3.</summary>
    private const int AuthorisedCases = 5;

    /// <summary>The independent stop, above whatever a declaration computes for itself.</summary>
    private const int HardDispatchCeiling = 40;

    /// <summary>64 MiB. Fifteen filing documents at the ~50 KB DOM-4B measured is nowhere near it.</summary>
    private const long OperationByteCeiling = 64L * 1024 * 1024;

    /// <summary>
    /// The fixed change phrases. A window must contain one of these, and nothing else counts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This list is the evidence contract, and it is deliberately short.</strong> The two
    /// identifiers are supplied, not discovered - the old one is what the DOM-4B anchors state and the
    /// new one is the vendor key - so the only judgement left is whether the issuer described a change
    /// between them. A longer list would start accepting sentences that merely mention both.
    /// </para>
    /// <para>
    /// Nothing here is a similarity measure and nothing is scored. A window either contains a listed
    /// phrase or it does not, and the sentence that matched is recorded verbatim so a reader can
    /// disagree with the machine.
    /// </para>
    /// </remarks>
    private static readonly string[] ChangePhrases =
    [
        "change",
        "changed",
        "will change",
        "begin trading",
        "commence trading",
        "commenced trading",
        "began trading",
        "under the symbol",
        "under the ticker symbol",
        "under the new symbol",
        "formerly",
        "in place of",
    ];

    /// <summary>How far either side of an identifier mention the window reaches.</summary>
    private const int WindowRadius = 320;

    private const string UnreachableDatabase =
        "Host=127.0.0.1;Port=1;Database=dom4c_no_database;Username=none;Password=none;Timeout=1;Pooling=false";

    private static async Task<int> Main(string[] args)
    {
        var repository = Argument(args, "--repository") ?? Directory.GetCurrentDirectory();
        var casesPath = Argument(args, "--cases") ?? throw new InvalidOperationException("--cases is required.");
        var externalRoot = Argument(args, "--external-root") ?? throw new InvalidOperationException("--external-root is required.");
        var outPath = Argument(args, "--out") ?? throw new InvalidOperationException("--out is required.");
        var execute = args.Contains("--execute", StringComparer.Ordinal);

        Console.WriteLine("DOM-4C security continuity evidence");
        Console.WriteLine("  mode          : " + (execute ? "EXECUTE (provider requests will be sent)" : "DRY RUN (no network)"));

        // ---- 1. the sealed declaration, re-verified from its own rule ------------------------------

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(casesPath));
        var root = document.RootElement;

        var cases = root.GetProperty("Cases").EnumerateArray()
            .Select(entry => new ContinuityCase(
                entry.GetProperty("Cik").GetString()!,
                entry.GetProperty("VendorSymbol").GetString()!,
                entry.GetProperty("OldIdentifier").GetString()!,
                entry.GetProperty("NewIdentifier").GetString()!,
                entry.GetProperty("Security12bTitleAtAnchors").GetString() ?? string.Empty,
                entry.GetProperty("UnresolvedSplitCandidateCount").GetInt32(),
                [.. entry.GetProperty("SplitEventDates").EnumerateArray()
                    .Select(value => DateOnly.Parse(value.GetString()!, CultureInfo.InvariantCulture))
                    .Order()],
                entry.GetProperty("IssuerNameChangeBoundary").ValueKind == JsonValueKind.Null
                    ? null
                    : DateOnly.Parse(entry.GetProperty("IssuerNameChangeBoundary").GetString()!, CultureInfo.InvariantCulture),
                [.. entry.GetProperty("AuthorisedRequests").EnumerateArray()
                    .Select(request => new AuthorisedRequest(
                        request.GetProperty("Accession").GetString()!,
                        request.GetProperty("PrimaryDocument").GetString()!,
                        DateOnly.Parse(request.GetProperty("FilingDate").GetString()!, CultureInfo.InvariantCulture),
                        request.GetProperty("Form").GetString()!,
                        request.GetProperty("DaysFromBoundary").GetInt32()))],
                entry.GetProperty("MaxDispatchesForCase").GetInt32()))
            .ToList();

        var declaredDigest = root.GetProperty("DOM4CContinuityTargetDigest").GetString()!;
        var recomputed = CaseDigest(root);
        var maxDispatches = root.GetProperty("MaximumAuthorisedDispatches").GetInt32();

        Console.WriteLine("  cases         : " + cases.Count);
        Console.WriteLine("  digest        : " + recomputed);
        Console.WriteLine("  max dispatches: " + maxDispatches + "   hard ceiling: " + HardDispatchCeiling);

        if (!string.Equals(declaredDigest, recomputed, StringComparison.Ordinal))
        {
            Console.WriteLine("STOPPING. The declaration does not hash to the digest it declares.");
            return 2;
        }

        if (cases.Count != AuthorisedCases)
        {
            Console.WriteLine($"STOPPING. DOM-4C authorises exactly {AuthorisedCases} cases; this declaration holds {cases.Count}.");
            return 3;
        }

        if (maxDispatches != cases.Sum(entry => entry.MaxDispatches))
        {
            Console.WriteLine("STOPPING. The declared ceiling is not the sum of its own per-case budgets.");
            return 4;
        }

        if (maxDispatches > HardDispatchCeiling)
        {
            Console.WriteLine($"STOPPING. The sealed plan needs {maxDispatches} dispatches against a hard ceiling of {HardDispatchCeiling}.");
            return 5;
        }

        // Every authorised request must sit inside the case's own derived window. A request outside it
        // would be a filing nobody bounded.
        var outside = cases
            .Where(entry => entry.Boundary is not null)
            .SelectMany(entry => entry.Requests.Select(request => (entry, request)))
            .Where(pair => Math.Abs(pair.request.FilingDate.DayNumber - pair.entry.Boundary!.Value.DayNumber) > 21)
            .ToList();

        if (outside.Count > 0)
        {
            Console.WriteLine($"STOPPING. {outside.Count} authorised request(s) fall outside their own derived window.");
            return 6;
        }

        var executionDigest = ExecutionDigest(cases, maxDispatches);

        Console.WriteLine("  execution digest : " + executionDigest);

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
            Console.WriteLine("STOPPING. An EODHD connector is registered and DOM-4C authorises no EODHD request.");
            return 7;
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
            return 8;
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
            return 9;
        }

        // ---- 4. one case at a time, only the sealed filings, no retry ------------------------------

        var results = new List<Dictionary<string, object?>>();
        var sent = 0;
        var acquired = 0L;

        foreach (var entry in cases)
        {
            var documents = new List<Dictionary<string, object?>>();
            var notes = new List<string>();
            var statements = new List<Dictionary<string, object?>>();

            DateOnly? newSymbolFirstObserved = null;
            string? acceptedQuote = null;
            string? acceptedPhrase = null;
            string? acceptedAccession = null;
            DateOnly? acceptedFilingDate = null;
            string? acceptedTitle = null;

            if (entry.Requests.Count == 0)
            {
                Record(results, entry, "NoRelevantFiling", documents, statements, null, null, null, null, null,
                    "the issuer reports no former name to the SEC, so no name-change boundary exists and no window could be derived; nothing was requested");
                Console.WriteLine($"    {entry.VendorSymbol,-10} no window - no request sent");
                continue;
            }

            foreach (var request in entry.Requests)
            {
                if (sent >= maxDispatches || acquired >= OperationByteCeiling)
                {
                    notes.Add("the sealed dispatch or byte budget stopped this case");
                    break;
                }

                if (!await WaitForPermitAsync(limiter, provider))
                {
                    notes.Add("a rate-limit permit could not be obtained");
                    break;
                }

                sent++;

                try
                {
                    var subject = $"{entry.Cik}|{request.Accession}|{request.PrimaryDocument}";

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

                    // Only now, with the bytes durable and verified, is anything read out of them.
                    var html = Encoding.UTF8.GetString(bytes);
                    var text = Flatten(html);
                    var found = FindContinuity(text, entry.OldIdentifier, entry.NewIdentifier);
                    var cover = CoverPageFacts(html);

                    var record = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["PayloadKind"] = "RegulatoryFilingDocuments",
                        ["Subject"] = subject,
                        ["Accession"] = request.Accession,
                        ["Form"] = request.Form,
                        ["FilingDate"] = request.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["DaysFromBoundary"] = request.DaysFromBoundary,
                        ["Sha256"] = stored.Address.ContentHash.Value,
                        ["ByteLength"] = bytes.Length,
                        ["StorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),
                        ["RelativeObjectPath"] = stored.Address.RelativeObjectPath,
                        ["CoverPageTradingSymbols"] = cover.Symbols,
                        ["CoverPageSecurity12bTitles"] = cover.Titles,
                        ["ContinuityStatements"] = found.Select(statement => new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["Phrase"] = statement.Phrase,
                            ["Quote"] = statement.Quote,
                        }).ToList(),
                    };

                    documents.Add(record);

                    // The first filing whose own cover page states the new symbol dates its first use.
                    if (cover.Symbols.Contains(entry.NewIdentifier, StringComparer.Ordinal)
                        && (newSymbolFirstObserved is null || request.FilingDate < newSymbolFirstObserved))
                    {
                        newSymbolFirstObserved = request.FilingDate;
                    }

                    foreach (var statement in found)
                    {
                        statements.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["Accession"] = request.Accession,
                            ["FilingDate"] = request.FilingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["Phrase"] = statement.Phrase,
                            ["Quote"] = statement.Quote,
                        });

                        if (acceptedQuote is null)
                        {
                            acceptedQuote = statement.Quote;
                            acceptedPhrase = statement.Phrase;
                            acceptedAccession = request.Accession;
                            acceptedFilingDate = request.FilingDate;
                            acceptedTitle = cover.Titles.FirstOrDefault();
                        }
                    }

                    // Stop as soon as one filing states the continuity. The remaining candidates are
                    // budget, not entitlement.
                    if (statements.Count > 0)
                    {
                        break;
                    }
                }
                catch (Exception exception)
                {
                    // Recorded, never repeated.
                    notes.Add("a request failed and was not repeated: " + exception.GetType().Name);
                    break;
                }
            }

            Classify(
                results,
                entry,
                documents,
                statements,
                notes,
                acceptedQuote,
                acceptedPhrase,
                acceptedAccession,
                acceptedFilingDate,
                acceptedTitle,
                newSymbolFirstObserved);

            Console.WriteLine(FormattableString.Invariant(
                $"    {entry.VendorSymbol,-10} {entry.OldIdentifier}->{entry.NewIdentifier} docs={documents.Count} statements={statements.Count} sent={sent}/{maxDispatches}"));
        }

        Console.WriteLine(FormattableString.Invariant($"  dispatches sent : {sent}   bytes {acquired:N0}"));
        Console.WriteLine(FormattableString.Invariant($"  http requests   : {counter.Count}"));

        await WriteAsync(outPath, declaredDigest, executionDigest, maxDispatches, results, storage, counter, executed: true);

        Console.WriteLine("  results       : " + outPath);

        return 0;
    }

    /// <summary>
    /// Decides one case's outcome from the statements found, and from nothing else.
    /// </summary>
    private static void Classify(
        List<Dictionary<string, object?>> results,
        ContinuityCase entry,
        List<Dictionary<string, object?>> documents,
        List<Dictionary<string, object?>> statements,
        List<string> notes,
        string? quote,
        string? phrase,
        string? accession,
        DateOnly? filingDate,
        string? title,
        DateOnly? newSymbolFirstObserved)
    {
        string outcome;

        if (documents.Count == 0)
        {
            outcome = "RequestFailed";
            notes.Add("no document was obtained for this case");
        }
        else if (statements.Count == 0)
        {
            outcome = "NoContinuityStatement";
            notes.Add($"the filings in the derived window name neither '{entry.OldIdentifier}' and '{entry.NewIdentifier}' together with a change described between them; nothing links the two identifiers and nothing is inferred from the fact that both exist");
        }
        else if (!ClassAgrees(entry.TitleAtAnchors, title))
        {
            outcome = "ContinuityExplicitButClassMismatch";
            notes.Add($"the continuity statement is explicit, but the class it concerns ('{title}') is not the class the anchors stated ('{entry.TitleAtAnchors}'), so it does not evidence continuity of this instrument");
        }
        else
        {
            outcome = "ContinuityProven";
        }

        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["VendorSymbol"] = entry.VendorSymbol,
            ["Cik"] = entry.Cik,
            ["OldIdentifier"] = entry.OldIdentifier,
            ["NewIdentifier"] = entry.NewIdentifier,
            ["IdentifierKind"] = "Ticker",
            ["UnresolvedSplitCandidateCount"] = entry.UnresolvedCandidates,
            ["SplitEventDates"] = entry.EventDates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
            ["Outcome"] = outcome,
            ["ContinuityQuote"] = outcome == "ContinuityProven" ? quote : null,
            ["ContinuityPhrase"] = outcome == "ContinuityProven" ? phrase : null,
            ["ContinuityAccession"] = outcome == "ContinuityProven" ? accession : null,
            ["ContinuityFilingDate"] = outcome == "ContinuityProven"
                ? filingDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null,
            ["StatedTransitionDate"] = outcome == "ContinuityProven" && quote is not null
                ? StatedTransitionDate(quote)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null,
            ["Security12bTitleInStatement"] = title,
            ["Security12bTitleAtAnchors"] = entry.TitleAtAnchors,
            ["NewSymbolFirstObservedDate"] = newSymbolFirstObserved?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["IssuerNameChangeBoundary"] = entry.Boundary?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["Documents"] = documents,
            ["AllStatements"] = statements,
            ["Notes"] = notes,
        });
    }

    /// <summary>
    /// Whether the class in the accepted statement is the class the anchors stated.
    /// </summary>
    /// <remarks>
    /// Compared on the class words that matter - common, preferred, warrant, unit, and the class
    /// letter - rather than on the whole title, because one issuer writes "Common Stock, $0.01 par
    /// value" and another "Common stock, par value $0.01 per share" for the same instrument. A title
    /// the filing does not carry at all is not evidence of a mismatch, and is not treated as one.
    /// </remarks>
    private static bool ClassAgrees(string anchors, string? statement)
    {
        if (string.IsNullOrWhiteSpace(statement) || string.IsNullOrWhiteSpace(anchors))
        {
            return true;
        }

        return ClassWords(anchors).SetEquals(ClassWords(statement));
    }

    private static HashSet<string> ClassWords(string title)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var lower = title.ToLowerInvariant();

        foreach (var word in new[] { "common", "preferred", "warrant", "unit", "depositary", "note", "right" })
        {
            if (lower.Contains(word, StringComparison.Ordinal))
            {
                words.Add(word);
            }
        }

        var letter = Regex.Match(lower, @"class\s+([a-z])\b", RegexOptions.None, TimeSpan.FromSeconds(10));

        if (letter.Success)
        {
            words.Add("class-" + letter.Groups[1].Value);
        }

        return words;
    }

    /// <summary>
    /// Every window that names both identifiers and describes a change between them.
    /// </summary>
    /// <remarks>
    /// Both identifiers are matched as standalone tokens, so "CSU" does not match inside "CSUITE" and
    /// "SNDA" does not match inside a filename. The window is anchored on the NEW identifier because
    /// that is the rarer token in a filing by the old issuer.
    /// </remarks>
    private static List<ContinuityStatement> FindContinuity(string text, string oldIdentifier, string newIdentifier)
    {
        var found = new List<ContinuityStatement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(
            text,
            $@"(?<![A-Za-z0-9]){Regex.Escape(newIdentifier)}(?![A-Za-z0-9])",
            RegexOptions.None,
            TimeSpan.FromSeconds(30)))
        {
            var start = Math.Max(0, match.Index - WindowRadius);
            var length = Math.Min(text.Length - start, WindowRadius * 2);
            var window = text.Substring(start, length);

            if (!Regex.IsMatch(
                window,
                $@"(?<![A-Za-z0-9]){Regex.Escape(oldIdentifier)}(?![A-Za-z0-9])",
                RegexOptions.None,
                TimeSpan.FromSeconds(30)))
            {
                continue;
            }

            var phrase = ChangePhrases.FirstOrDefault(candidate =>
                window.Contains(candidate, StringComparison.OrdinalIgnoreCase));

            if (phrase is null)
            {
                continue;
            }

            var quote = window.Trim();

            if (seen.Add(quote))
            {
                found.Add(new ContinuityStatement(phrase, quote, match.Index));
            }
        }

        return found;
    }

    /// <summary>The words that mark when the new symbol started being used.</summary>
    /// <remarks>
    /// "began on" and its siblings are here because the first draft did not have them and picked the
    /// wrong date. LogicMark's filing reads "On March 1, 2022, the Company issued a press release
    /// announcing ... Trading under the new ticker symbol began on March 2, 2022." With only
    /// "began trading" in the list nothing matched - the issuer wrote "Trading ... began" - so the
    /// rule fell back to the earliest date in the window and took the press-release date, one day
    /// before the symbol actually changed. The boundary between two identifier intervals is exactly
    /// the place where one day matters.
    /// </remarks>
    private static readonly string[] TransitionMarkers =
    [
        "commence trading",
        "commenced trading",
        "begin trading",
        "began trading",
        "began on",
        "begins on",
        "begin on",
        "commencing on",
        "commenced on",
        "will begin",
        "effective",
    ];

    /// <summary>
    /// The date the issuer states the new symbol started, taken from its own accepted sentence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Only dates the accepted quote itself contains.</strong> The filing date is never
    /// substituted: an 8-K filed on the 23rd routinely announces a change effective on the 30th, and
    /// using the filing date would move the boundary by a week in the issuer's own document.
    /// </para>
    /// <para>
    /// Where the quote carries several dates, the one nearest a transition marker wins - "began
    /// trading on March 2, 2022" beats a signature date elsewhere in the same window. Where it
    /// carries none, null is returned and the caller keeps an unknown boundary rather than inventing
    /// one.
    /// </para>
    /// </remarks>
    private static DateOnly? StatedTransitionDate(string quote)
    {
        var dates = Regex.Matches(
            quote,
            @"\b(January|February|March|April|May|June|July|August|September|October|November|December)\s+(\d{1,2}),\s*(\d{4})\b",
            RegexOptions.None,
            TimeSpan.FromSeconds(30));

        if (dates.Count == 0)
        {
            return null;
        }

        var markers = TransitionMarkers
            .SelectMany(marker => Regex.Matches(quote, Regex.Escape(marker), RegexOptions.IgnoreCase, TimeSpan.FromSeconds(30)).Select(match => match.Index))
            .ToList();

        Match? best = null;
        var bestDistance = int.MaxValue;

        foreach (Match candidate in dates)
        {
            var distance = markers.Count == 0
                ? candidate.Index
                : markers.Min(marker => Math.Abs(marker - candidate.Index));

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best is not null
            && DateOnly.TryParse(
                $"{best.Groups[1].Value} {best.Groups[2].Value}, {best.Groups[3].Value}",
                CultureInfo.InvariantCulture,
                out var parsed)
            ? parsed
            : null;
    }
    /// <summary>Readable text: tags out, entities resolved, whitespace collapsed.</summary>
    private static string Flatten(string html)
    {
        var text = Regex.Replace(html, "(?s)<(script|style).*?</\\1>", " ", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(30));

        text = Regex.Replace(text, "<[^>]+>", " ", RegexOptions.None, TimeSpan.FromSeconds(30));

        text = text
            .Replace("&#160;", " ", StringComparison.Ordinal)
            .Replace("&nbsp;", " ", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal)
            .Replace("&#8220;", "\"", StringComparison.Ordinal)
            .Replace("&#8221;", "\"", StringComparison.Ordinal)
            .Replace("&#8217;", "'", StringComparison.Ordinal)
            .Replace("&#146;", "'", StringComparison.Ordinal);

        return Regex.Replace(text, "\\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(30)).Trim();
    }

    /// <summary>The cover-page trading symbols and class titles, where the filing tags them.</summary>
    private static (List<string> Symbols, List<string> Titles) CoverPageFacts(string html)
    {
        var symbols = new List<string>();
        var titles = new List<string>();

        foreach (Match match in Regex.Matches(
            html,
            "<ix:nonNumeric\\s+([^>]*?)>(.*?)</ix:nonNumeric>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(30)))
        {
            var attributes = match.Groups[1].Value;
            var name = Regex.Match(attributes, "name=\"([^\"]*)\"", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10));

            if (!name.Success)
            {
                continue;
            }

            var value = Flatten(match.Groups[2].Value);

            if (name.Groups[1].Value == "dei:TradingSymbol" && value.Length > 0)
            {
                symbols.Add(value);
            }
            else if (name.Groups[1].Value == "dei:Security12bTitle" && value.Length > 0)
            {
                titles.Add(value);
            }
        }

        return (symbols.Distinct(StringComparer.Ordinal).ToList(), titles.Distinct(StringComparer.Ordinal).ToList());
    }

    private static void Record(
        List<Dictionary<string, object?>> results,
        ContinuityCase entry,
        string outcome,
        List<Dictionary<string, object?>> documents,
        List<Dictionary<string, object?>> statements,
        string? quote,
        string? phrase,
        string? accession,
        DateOnly? filingDate,
        string? title,
        string note) =>
        results.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["VendorSymbol"] = entry.VendorSymbol,
            ["Cik"] = entry.Cik,
            ["OldIdentifier"] = entry.OldIdentifier,
            ["NewIdentifier"] = entry.NewIdentifier,
            ["IdentifierKind"] = "Ticker",
            ["UnresolvedSplitCandidateCount"] = entry.UnresolvedCandidates,
            ["SplitEventDates"] = entry.EventDates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
            ["Outcome"] = outcome,
            ["ContinuityQuote"] = quote,
            ["ContinuityPhrase"] = phrase,
            ["ContinuityAccession"] = accession,
            ["ContinuityFilingDate"] = filingDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["Security12bTitleInStatement"] = title,
            ["Security12bTitleAtAnchors"] = entry.TitleAtAnchors,
            ["NewSymbolFirstObservedDate"] = null,
            ["IssuerNameChangeBoundary"] = entry.Boundary?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["Documents"] = documents,
            ["AllStatements"] = statements,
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
        string caseDigest,
        string executionDigest,
        int maxDispatches,
        List<Dictionary<string, object?>> results,
        StoragePreflightResult storage,
        DispatchCounter counter,
        bool executed)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Schema"] = "security-identity-continuity-result-dom4c@1",
            ["Stage"] = "DOM-4C",
            ["Executed"] = executed,
            ["CaseManifestDigest"] = caseDigest,
            ["ExecutionManifestDigest"] = executionDigest,
            ["MaximumAuthorisedDispatches"] = maxDispatches,
            ["HardSafetyCeiling"] = HardDispatchCeiling,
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

    private static string CaseDigest(JsonElement root)
    {
        var ordered = root.GetProperty("Cases").EnumerateArray()
            .OrderBy(entry => entry.GetProperty("VendorSymbol").GetString(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();

        builder.Append("dom4c-continuity-targets@1").Append('\n');
        builder.Append(ordered.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].GetProperty("VendorSymbol").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("Cik").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("OldIdentifier").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("NewIdentifier").GetString()).Append('\t')
                .Append(ordered[index].GetProperty("MaxDispatchesForCase").GetInt32().ToString(CultureInfo.InvariantCulture));

            if (index < ordered.Count - 1)
            {
                builder.Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string ExecutionDigest(List<ContinuityCase> cases, int maxDispatches)
    {
        var builder = new StringBuilder();

        builder.Append("dom4c-execution-manifest@1").Append('\n');
        builder.Append(cases.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append(maxDispatches.ToString(CultureInfo.InvariantCulture)).Append('\n');

        var ordered = cases.OrderBy(entry => entry.VendorSymbol, StringComparer.Ordinal).ToList();

        for (var index = 0; index < ordered.Count; index++)
        {
            builder
                .Append(ordered[index].VendorSymbol).Append('\t')
                .Append(ordered[index].Cik).Append('\t')
                .Append(ordered[index].OldIdentifier).Append("->").Append(ordered[index].NewIdentifier).Append('\t')
                .Append(string.Join(',', ordered[index].Requests.Select(request => request.Accession))).Append('\t')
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
