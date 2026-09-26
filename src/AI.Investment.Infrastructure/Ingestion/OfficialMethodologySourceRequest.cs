using System.Text.RegularExpressions;

namespace AI.Investment.Infrastructure.Ingestion;

/// <summary>
/// Builds requests for official AAOIFI methodology sources. Company data never goes through here.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A generic User-Agent, always.</strong> The owner's email, name, account details and every
/// other personal identifier stay out of every header, URL and query string. The SEC's contact-address
/// convention does not apply to this host and is never copied onto it.
/// </para>
/// </remarks>
public static class OfficialMethodologySourceRequest
{
    /// <summary>The only User-Agent sent for methodology sources.</summary>
    public const string UserAgent = "AI-Investment-Analyst-Research/1.0";

    private static readonly string[] Hosts = ["aaoifi.com", "www.aaoifi.com"];

    /// <summary>
    /// Creates a GET for an official AAOIFI source. Refuses any other host, any non-HTTPS scheme, and
    /// any URL that carries a query string or user information.
    /// </summary>
    public static HttpRequestMessage Create(Uri source)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (!source.IsAbsoluteUri || source.Scheme != Uri.UriSchemeHttps
            || !Hosts.Contains(source.Host, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("only https://aaoifi.com methodology sources are permitted", nameof(source));
        }

        if (source.Query.Length != 0 || source.UserInfo.Length != 0)
        {
            throw new ArgumentException("a methodology source URL carries no query string or user information", nameof(source));
        }

        var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        UserAgentPrivacyGuard.ThrowIfViolated(request, []);
        return request;
    }
}

/// <summary>Refuses outbound requests whose headers or URL carry a personal identifier.</summary>
public static partial class UserAgentPrivacyGuard
{
    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailAddress();

    /// <summary>
    /// The violations in one header value: any email address, and any of the supplied personal
    /// identifiers, matched case-insensitively.
    /// </summary>
    public static IReadOnlyList<string> Violations(string value, IEnumerable<string> personalIdentifiers)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(personalIdentifiers);

        var violations = new List<string>();

        if (EmailAddress().IsMatch(value))
        {
            violations.Add("an email address");
        }

        violations.AddRange(personalIdentifiers
            .Where(identifier => !string.IsNullOrWhiteSpace(identifier) && value.Contains(identifier, StringComparison.OrdinalIgnoreCase))
            .Select(_ => "a personal identifier"));

        return violations;
    }

    /// <summary>Throws if any header value or the request URL carries a personal identifier.</summary>
    public static void ThrowIfViolated(HttpRequestMessage request, IReadOnlyCollection<string> personalIdentifiers)
    {
        ArgumentNullException.ThrowIfNull(request);

        // One value per header: a parsed User-Agent splits into product tokens, and a two-word name
        // would otherwise slip through between them.
        var values = request.Headers.Select(header => string.Join(' ', header.Value))
            .Append(request.RequestUri?.OriginalString ?? string.Empty);

        if (values.Any(value => Violations(value, personalIdentifiers).Count > 0))
        {
            throw new InvalidOperationException("an outbound request would carry a personal identifier");
        }
    }
}
