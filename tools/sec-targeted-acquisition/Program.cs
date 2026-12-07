using System.Net;
using System.Text;
using System.Text.Json;
using AI.Investment.Application;
using AI.Investment.Application.Ingestion;
using AI.Investment.Domain.Common;
using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Ingestion;
using AI.Investment.Domain.Sources;
using AI.Investment.Infrastructure;
using AI.Investment.Infrastructure.Configuration;
using AI.Investment.Infrastructure.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// SEC-TARGETED-ACQUISITION-1 section 5. Usage: sec-targeted-acquisition <plan file> <ledger file>
// Plan lines: terms|<url>  or  submissions|<cik>  or  document|<cik>|<accession>|<file>
// One request at a time, over one second apart, never retried. The append-only ledger is written before each dispatch, so
// its budget holds across runs and crashes: 40 requests and 64 MiB since SEC-EVENT-AND-STATUS-CONTRACTS-1 (200 and 256 MiB
// before). A URL stored by this ledger, or listed in any declarations/reference/sec-acquisition-*.json, is not requested again. An access
// denial, a rate limit or an unexpected status closes the lane for good. The database is unreachable by construction.
const int MaxRequests = 40;
const long MaxBytes = 64L << 20;
const int MaxResponse = 16 << 20;
const long DiskReserve = 10L << 30;
const string EvidenceRoot = AcquisitionSourceGuard.DefaultEvidenceRoot;

var plan = File.ReadAllLines(args[0]).Where(l => l.Length > 0).ToList();
var ledger = args[1];
var declared = Directory.GetFiles(Path.Combine("declarations", "reference"), "sec-acquisition-*.json")
    .SelectMany(p => JsonDocument.Parse(File.ReadAllText(p)).RootElement.GetProperty("Documents").EnumerateArray().Select(d => d.GetString()!.Split('|')[^1])).ToHashSet(StringComparer.Ordinal);

var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Database=no_database;Username=none;Password=none;Timeout=1",
    ["RawEvidence:ExternalRootPath"] = EvidenceRoot,
    ["RawEvidence:DefaultStorageClass"] = nameof(RawEvidenceStorageClass.ExternalDurable),
    ["Providers:SecEdgar:Enabled"] = "true",
    ["Providers:SecEdgar:ApplicationName"] = ProjectContactPolicy.OwnerApprovedProjectName,
    ["Providers:SecEdgar:BaseAddress"] = "https://data.sec.gov/",
    ["Providers:SecEdgar:ArchiveBaseAddress"] = "https://www.sec.gov/",
    ["Providers:SecEdgar:MaxRequestsPerSecond"] = "1",
    ["Providers:Eodhd:Enabled"] = "false",
}).Build();

var services = new ServiceCollection();
services.AddSingleton<IConfiguration>(configuration);
services.AddSingleton<IHostEnvironment>(new ToolEnvironment());
services.AddLogging(b => b.SetMinimumLevel(LogLevel.Error));
services.AddApplication();
services.AddInfrastructure(configuration);
services.ConfigureHttpClientDefaults(b => b.ConfigureHttpClient(c => c.MaxResponseContentBufferSize = MaxResponse));
services.AddAcquisitionSourceGuard();
await using var root = services.BuildServiceProvider();
using var scope = root.CreateScope();

var providers = scope.ServiceProvider.GetServices<IDataProvider>().ToList();
var contact = root.GetRequiredService<IOptions<SecEdgarOptions>>().Value;
Console.WriteLine("contact gate: " + contact.Contact.Reason);
if (!contact.Contact.Configured || providers.Count != 1 || providers[0].SourceId.Value != "sec-edgar") { Console.WriteLine("STOPPED: exactly the SEC connector is required."); return 2; }
var store = scope.ServiceProvider.GetRequiredService<ExternalRawEvidenceStore>();

List<JsonElement> Read() => File.Exists(ledger) ? File.ReadAllLines(ledger).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToList() : [];
void Append(object entry) => File.AppendAllText(ledger, JsonSerializer.Serialize(entry) + "\n", new UTF8Encoding(false));
static string Outcome(JsonElement e) => e.GetProperty("Outcome").GetString()!;

foreach (var line in plan)
{
    var f = line.Split('|');
    var url = f[0] switch
    {
        "terms" => f[1],
        "submissions" => $"https://data.sec.gov/submissions/CIK{f[1]}.json",
        "document" => $"https://www.sec.gov/Archives/edgar/data/{f[1].TrimStart('0')}/{f[2].Replace("-", "")}/{f[3]}",
        _ => throw new InvalidOperationException("unknown plan line"),
    };
    var log = Read();
    if (log.Any(e => Outcome(e) == "LaneClosed")) { Console.WriteLine("STOPPED: the SEC lane is closed."); return 4; }
    if (declared.Contains(url) || log.Any(e => Outcome(e) == "Stored" && e.GetProperty("Url").GetString() == url)) { Console.WriteLine("HELD     " + url); continue; }
    var sent = log.Count(e => Outcome(e) == "Dispatched");
    var bytes = log.Where(e => Outcome(e) == "Stored").Sum(e => e.GetProperty("Bytes").GetInt64());
    if (sent >= MaxRequests || bytes + MaxResponse > MaxBytes) { Console.WriteLine("STOPPED: budget reached."); return 5; }
    if (new DriveInfo("C").AvailableFreeSpace < DiskReserve) { Console.WriteLine("STOPPED: disk reserve reached."); return 6; }
    if (AcquisitionSourceGuard.Refusal(new Uri(url), Path.Combine("declarations", "reference", "acquisition-source-approvals-1.json"), EvidenceRoot) is { } refusal) { Console.WriteLine($"REFUSED  {refusal} {url}"); return 3; }

    if (sent > 0) { await Task.Delay(1200); }
    Append(new { N = sent + 1, Outcome = "Dispatched", Plan = line, Url = url, AtUtc = DateTime.UtcNow.ToString("O") });
    try
    {
        byte[] payload;
        string media;
        if (f[0] == "terms")
        {
            using var m = new HttpRequestMessage(HttpMethod.Get, url);
            m.Headers.TryAddWithoutValidation("User-Agent", contact.UserAgent);
            using var r = await root.GetRequiredService<IHttpClientFactory>().CreateClient("sec-terms").SendAsync(m);
            if (r.StatusCode != HttpStatusCode.OK)
            {
                Append(new { N = sent + 1, Outcome = (int)r.StatusCode is 404 or (>= 300 and < 400) ? "Failed" : "LaneClosed", Url = url, Detail = $"status {(int)r.StatusCode} {r.Headers.Location}" });
                Console.WriteLine($"FAILED   {(int)r.StatusCode} {r.Headers.Location} {url}");
                continue;
            }
            payload = await r.Content.ReadAsByteArrayAsync();
            media = r.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        }
        else
        {
            var document = f[0] == "document";
            var response = await providers[0].FetchAsync(IngestionRequest.Create(SourceId.Create("sec-edgar"), document ? DataCategory.RegulatoryFilingDocuments : DataCategory.RegulatoryFilings, Region.UnitedStates,
                IngestionSubject.Create(document ? "FilingDocument" : "Company", string.Join('|', f[1..])), CorrelationId.New(), DateTime.UtcNow));
            (payload, media) = (response.Payload.ToArray(), response.MediaType);
        }

        var at = DateTime.UtcNow.ToString("O");
        var written = await store.WriteAsync(payload, "sec-edgar", f[0]);
        await store.ReadAsync(written.Address);
        var sha = written.Address.ContentHash.Value;
        var receipt = Path.Combine(EvidenceRoot, "sha256", sha[..2], sha[2..4], sha + ".json");
        if (!File.Exists(receipt))
        {
            await using var s = new FileStream(receipt, FileMode.CreateNew);
            await s.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { SourceId = "sec-edgar", MediaType = media, RetrievedAtUtc = at, ByteLength = payload.Length }));
        }

        Append(new { N = sent + 1, Outcome = "Stored", Plan = line, Url = url, RetrievedAtUtc = at, Bytes = payload.Length, Sha256 = sha, MediaType = media, Object = written.Outcome.ToString() });
        Console.WriteLine($"STORED   {sha[..12]} {payload.Length,9} {url}");
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
    {
        // A missing document is one failure. Anything else may be the SEC refusing us, so the lane closes.
        var missing = e is HttpRequestException { StatusCode: HttpStatusCode.NotFound } or HttpRequestException { InnerException: HttpRequestException { StatusCode: HttpStatusCode.NotFound } };
        var status = (e as HttpRequestException)?.StatusCode ?? (e.InnerException as HttpRequestException)?.StatusCode;
        Append(new { N = sent + 1, Outcome = missing ? "Failed" : "LaneClosed", Url = url, Detail = $"{e.GetType().Name} {(int?)status}" });
        Console.WriteLine($"{(missing ? "FAILED" : "CLOSED")}   {e.GetType().Name} {(int?)status} {url}");
    }
}

return 0;

internal sealed class ToolEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";
    public string ApplicationName { get; set; } = "sec-targeted-acquisition";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}
