using System.Reflection;
using System.Text.RegularExpressions;
using AI.Investment.Dashboard.Services;
using Xunit;

namespace AI.Investment.Dashboard.Tests;

/// <summary>
/// DASHBOARD-OPS-1 §1 and §27: the Dashboard's authority wall, proven twice - once over the real sources and
/// assembly, and once by injecting each forbidden construct into the same scanner and watching it fail.
/// </summary>
/// <remarks>
/// The Dashboard has zero project references and is WebAssembly, so it cannot even name a gateway, a venue,
/// a DbContext or a kill-switch administration type. These rules keep it that way and also forbid the
/// constructs that would not need a reference at all: a write verb, a second HTTP client, an external URL,
/// a socket, and a control on an operations page.
/// </remarks>
public sealed partial class DashboardAuthorityWallTests
{
    /// <summary>One forbidden construct: its failure-injection letter, its rule and where it is allowed.</summary>
    internal sealed record Rule(string Id, Regex Pattern, Func<string, bool>? AllowedIn = null);

    internal static readonly Rule[] Rules =
    [
        new("A-ActionGatewayCommand", ActionGateway()),
        new("B-ExecutionVenue", Venue()),
        new("C-DbContext", Database()),
        new("D-OrderIntent", OrderIntent()),
        new("E-KillSwitchMutation", KillSwitchMutation()),
        new("F-EnablePaper", EnablePaper()),
        new("G-EnableLive", EnableLive()),
        new("S-T-ExternalNetwork", Network()),
        new("S-T-SecondHttpClient", NewHttpClient(), file => file.EndsWith("Program.cs", StringComparison.Ordinal)),
        new("S-T-ExternalUrl", AbsoluteUrl()),
        new("U-WriteVerb", WriteVerb()),
        new("U-RawSend", RawSend(), file => file.EndsWith(Path.Combine("Services", "PlatformClient.cs"), StringComparison.Ordinal)
            || file.EndsWith(Path.Combine("Layout", "SignIn.razor"), StringComparison.Ordinal)),
        new("R-SecretField", SecretField()),
    ];

    /// <summary>Operations pages and components may hold no control at all; the shell's own controls live in Layout.</summary>
    internal static readonly Rule[] ControlRules =
    [
        new("NoButtonOnPages", Control(), file => file.EndsWith(Path.Combine("Components", "DataState.razor"), StringComparison.Ordinal)),
        new("SelectOnlyAsReadFilter", Select(), file => file.EndsWith(Path.Combine("Pages", "Opportunities.razor"), StringComparison.Ordinal)),
    ];

    internal static IEnumerable<string> Violations(string file, string source, IEnumerable<Rule> rules) =>
        rules.Where(r => r.AllowedIn?.Invoke(file) != true && r.Pattern.IsMatch(StripComments(source))).Select(r => r.Id);

    /// <summary>Comments explain what is forbidden, so they are not code that does it.</summary>
    private static string StripComments(string source) => Comments().Replace(source, string.Empty);

    private static string DashboardRoot() => Path.Combine(RepositoryRoot(), "src", "AI.Investment.Dashboard");

    private static IEnumerable<string> SourceFiles(params string[] folders) =>
        Directory.EnumerateFiles(DashboardRoot(), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => folders.Length == 0 || folders.Any(folder => f.Contains(Path.DirectorySeparatorChar + folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)));

    // ---- the real sources ------------------------------------------------------------------------------------

    [Fact]
    public void The_dashboard_sources_hold_no_command_venue_database_network_or_write_construct()
    {
        var files = SourceFiles().ToList();

        Assert.True(files.Count > 30, "the scanner found too few sources: " + files.Count);

        var violations = files.SelectMany(f => Violations(f, File.ReadAllText(f), Rules).Select(v => v + " in " + Path.GetFileName(f))).ToList();

        Assert.Empty(violations);
    }

    [Fact]
    public void Pages_and_components_hold_no_control()
    {
        var violations = SourceFiles("Pages", "Components")
            .SelectMany(f => Violations(f, File.ReadAllText(f), ControlRules).Select(v => v + " in " + Path.GetFileName(f)))
            .ToList();

        Assert.Empty(violations);
    }

    [Fact]
    public void Every_platform_path_the_dashboard_reads_is_a_read_route()
    {
        var paths = SourceFiles().SelectMany(f => PathLiteral().Matches(File.ReadAllText(f)).Select(m => m.Groups["path"].Value)).Distinct(StringComparer.Ordinal).ToList();

        Assert.Contains("api/observability/status", paths);
        Assert.Contains("api/observability/risk", paths);
        Assert.Contains("api/observability/paper", paths);
        // PAPER-REAL-READINESS-1: the strategy panel and the eligibility breakdown, both GET reads.
        Assert.Contains("api/observability/strategies", paths);
        Assert.Contains("api/observability/eligibility/", paths);
        Assert.All(paths, p => Assert.Matches(ReadRoute(), p));
    }

    [Fact]
    public void The_project_has_no_reference_that_could_reach_the_platform_a_database_or_a_broker()
    {
        var project = File.ReadAllText(Path.Combine(DashboardRoot(), "AI.Investment.Dashboard.csproj"));

        Assert.DoesNotContain("ProjectReference", project, StringComparison.Ordinal);
        Assert.DoesNotMatch(Database(), project);

        var references = typeof(PlatformClient).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith("AI.Investment.", StringComparison.Ordinal) && r != "AI.Investment.Dashboard");
        Assert.DoesNotContain(references, r => r.Contains("EntityFramework", StringComparison.Ordinal) || r.Contains("Npgsql", StringComparison.Ordinal));
    }

    /// <summary>The read client is the only HTTP surface, and it has no method that is not a read.</summary>
    [Fact]
    public void The_platform_client_exposes_reads_only()
    {
        var methods = typeof(PlatformClient).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.Name).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["GetAsync", "ProbeAsync"], methods);
    }

    /// <summary>R: no field of any transport DTO is named like a secret.</summary>
    [Fact]
    public void R_no_dashboard_dto_carries_a_secret_like_field()
    {
        var dtos = typeof(PlatformClient).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(PlatformClient).Namespace && t.IsClass && t.Name.EndsWith("Dto", StringComparison.Ordinal))
            .ToList();

        Assert.Contains(typeof(OperationalStatusDto), dtos);
        Assert.Contains(typeof(PaperOperationsDto), dtos);

        var offending = dtos
            .Where(t => t != typeof(OperatorIdentityDto)) // the signed-in identity, the one deliberate exception, read from whoami
            // A secret travels as text; an identifier such as ApprovalTokenId (a Guid naming a stored record) cannot carry one.
            .SelectMany(t => t.GetProperties().Where(p => p.PropertyType == typeof(string) && SecretName().IsMatch(p.Name)).Select(p => t.Name + "." + p.Name))
            .ToList();

        Assert.Empty(offending);
    }

    // ---- failure injections ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("A-ActionGatewayCommand", "@inject IActionGateway Gateway")]
    [InlineData("A-ActionGatewayCommand", "await _gateway.SubmitAsync(proposal);")]
    [InlineData("B-ExecutionVenue", "private readonly IExecutionVenue _venue;")]
    [InlineData("B-ExecutionVenue", "new SimulatedVenue(options)")]
    [InlineData("C-DbContext", "@inject AppDbContext Db")]
    [InlineData("C-DbContext", "using Microsoft.EntityFrameworkCore;")]
    [InlineData("D-OrderIntent", "var intent = OrderIntent.Create(account, proposal);")]
    [InlineData("D-OrderIntent", "await paperExecutionService.SubmitAsync(request);")]
    [InlineData("E-KillSwitchMutation", "await killSwitch.DisengageAsync();")]
    [InlineData("E-KillSwitchMutation", "@inject IKillSwitchAdministration Admin")]
    [InlineData("F-EnablePaper", "<button @onclick=\"EnablePaper\">Start</button>")]
    [InlineData("F-EnablePaper", "await Client.SetExecutionModeAsync(mode);")]
    [InlineData("G-EnableLive", "void EnableLive() { }")]
    [InlineData("G-EnableLive", "PromoteToLive(capability);")]
    [InlineData("S-T-ExternalNetwork", "using var socket = new TcpClient(host, 443);")]
    [InlineData("S-T-ExternalNetwork", "var ws = new ClientWebSocket();")]
    [InlineData("S-T-SecondHttpClient", "var http = new HttpClient();")]
    [InlineData("S-T-ExternalUrl", "await http.GetAsync(\"https://eodhd.com/api/eod\");")]
    [InlineData("S-T-ExternalUrl", "var broker = \"http://broker.example/orders\";")]
    [InlineData("U-WriteVerb", "new HttpRequestMessage(HttpMethod.Post, \"api/operator/kill-switch\")")]
    [InlineData("U-WriteVerb", "await http.PostAsJsonAsync(\"api/x\", body);")]
    [InlineData("U-WriteVerb", "await http.DeleteAsync(\"api/x\");")]
    [InlineData("U-RawSend", "await _http.SendAsync(request);")]
    [InlineData("R-SecretField", "public sealed record ProviderDto(string ApiKey);")]
    [InlineData("R-SecretField", "public string ConnectionString { get; init; }")]
    [InlineData("R-SecretField", "public sealed record ContactDto(string Email, string UserAgent);")]
    public void Each_forbidden_construct_is_detected(string expected, string injected)
    {
        var file = Path.Combine(DashboardRoot(), "Pages", "Injected.razor");

        Assert.Contains(expected, Violations(file, injected, Rules));
    }

    [Theory]
    [InlineData("NoButtonOnPages", "<button type=\"button\" @onclick=\"CancelOrder\">Cancel</button>")]
    [InlineData("NoButtonOnPages", "<form @onsubmit=\"SubmitOrder\"><input /></form>")]
    [InlineData("NoButtonOnPages", "<a @onclick=\"ResetAccount\">Reset</a>")]
    [InlineData("SelectOnlyAsReadFilter", "<select @onchange=\"ChangeLimit\"></select>")]
    public void Each_injected_control_is_detected(string expected, string injected)
    {
        var file = Path.Combine(DashboardRoot(), "Pages", "Paper.razor");

        Assert.Contains(expected, Violations(file, injected, ControlRules));
    }

    [Fact]
    public void A_command_route_is_not_a_read_route()
    {
        Assert.DoesNotMatch(ReadRoute(), "api/operator/kill-switch");
        Assert.DoesNotMatch(ReadRoute(), "https://broker.example/orders");
        Assert.Matches(ReadRoute(), "api/operator/whoami");
    }

    // ---- patterns -----------------------------------------------------------------------------------------

    [GeneratedRegex(@"\bI?ActionGateway\b|_gateway\.\w+Async")]
    private static partial Regex ActionGateway();

    [GeneratedRegex(@"\b(IExecutionVenue|IPaperVenue|SimulatedVenue|LiveVenueService|VenueOrder)\b")]
    private static partial Regex Venue();

    [GeneratedRegex(@"\b\w*DbContext\b|EntityFrameworkCore|\bNpgsql\b|\bIUnitOfWork\b|\bConnectionStrings?\b")]
    private static partial Regex Database();

    [GeneratedRegex(@"\b(OrderIntent|PaperOrder|PaperExecutionService|PaperAccount)\b|paperExecutionService")]
    private static partial Regex OrderIntent();

    [GeneratedRegex(@"\b(IKillSwitchAdministration|KillSwitchFlag|EngageAsync|DisengageAsync|SetKillSwitch\w*)\b")]
    private static partial Regex KillSwitchMutation();

    [GeneratedRegex(@"\b(EnablePaper|StartPaper|SetExecutionMode\w*|ChangeExecutionMode\w*)\b")]
    private static partial Regex EnablePaper();

    [GeneratedRegex(@"\b(EnableLive|ActivateLive|PromoteToLive|LiveVenue\w*)\b")]
    private static partial Regex EnableLive();

    [GeneratedRegex(@"\b(TcpClient|UdpClient|Socket|ClientWebSocket|WebSocket|HttpWebRequest|WebClient|HttpListener)\b")]
    private static partial Regex Network();

    [GeneratedRegex(@"new\s+HttpClient\b")]
    private static partial Regex NewHttpClient();

    [GeneratedRegex(@"""\s*(https?|wss?)://")]
    private static partial Regex AbsoluteUrl();

    [GeneratedRegex(@"HttpMethod\.(Post|Put|Patch|Delete)|\b(Post|Put|Patch|Delete)(AsJson)?Async\b")]
    private static partial Regex WriteVerb();

    [GeneratedRegex(@"\.SendAsync\(")]
    private static partial Regex RawSend();

    [GeneratedRegex(@"\b(string|string\?)\s+(\w*(Password|Secret|Token|ApiKey|ConnectionString|Credential|Email|UserAgent|PrivateKey|Bearer)\w*)\b")]
    private static partial Regex SecretField();

    [GeneratedRegex(@"(?i)password|secret|token|apikey|api_key|connectionstring|credential|email|useragent|privatekey|bearer|contact")]
    private static partial Regex SecretName();

    [GeneratedRegex(@"<button\b|<form\b|<input\b|<textarea\b|@onclick|@onsubmit")]
    private static partial Regex Control();

    [GeneratedRegex(@"<select\b|@onchange")]
    private static partial Regex Select();

    [GeneratedRegex(@"(GetAsync<[^()]+?>|ProbeAsync)\(\s*\$?""(?<path>[^""{]+)")]
    private static partial Regex PathLiteral();

    [GeneratedRegex(@"^(api/(observability/(status|risk|paper|strategies|eligibility)|portfolio|opportunities|operations/(cycles|escalations|shadow|grants)|data-plane/(freshness|runs)|sources|capital/ledger|validation/report|autonomy/promotion)([/?].*)?|api/operator/whoami|health/ready)$")]
    private static partial Regex ReadRoute();

    [GeneratedRegex(@"@\*.*?\*@|/\*.*?\*/|(?<=^|\s)//[^\n]*", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Comments();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AI-Investment-Analyst.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
