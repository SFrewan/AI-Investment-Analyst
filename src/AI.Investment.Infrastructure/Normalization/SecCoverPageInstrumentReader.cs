using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AI.Investment.Application.Evidence;
using AI.Investment.Domain.Ingestion;

namespace AI.Investment.Infrastructure.Normalization;

/// <summary>
/// Reads the Section 12(b) instruments an SEC cover page states, by either deterministic contract.
/// </summary>
/// <remarks>
/// <para>
/// <strong>One entry point, two contracts, one claim shape.</strong> Inline XBRL remains primary: when
/// the filer tagged the cover facts, those are what is read. When the filer printed the standard
/// registration table and tagged nothing in it,
/// <see cref="SecCoverPageTableParser"/> reads the table instead. Either way the caller receives
/// <see cref="InstrumentEvidenceClaim"/>s and never has to know which ran.
/// </para>
/// <para>
/// <strong>Disagreement is a refusal, never a preference.</strong> If a document's tagged facts and
/// its printed table say different things about one symbol, no claim is produced and
/// <see cref="Reading.Conflicted"/> is set. Choosing the tagged one would be defensible and is exactly
/// what must not happen: the two are the same issuer's two statements on one page, and a contradiction
/// between them is a finding about the filing.
/// </para>
/// <para>
/// <strong>Form-agnostic on purpose.</strong> <see cref="SecFilingDocumentEvidenceParser"/> reads a
/// great deal more out of a document - items, event sentences, listing phrases - and is gated to
/// Form 8-K by <see cref="FilingPointer"/>'s eligibility rule. Identity evidence has to reach 10-K,
/// 10-Q and 20-F cover pages as well, and reads none of that other material, so it is a separate and
/// much smaller rule rather than a widening of the eligibility gate.
/// </para>
/// <para>
/// No network, no clock, no database. The filing identity is the caller's, from a held pointer.
/// </para>
/// </remarks>
public static partial class SecCoverPageInstrumentReader
{
    /// <summary>The inline-XBRL contract and its version.</summary>
    public const string InlineContractId = "InlineXbrlInstrumentClaim@1";

    /// <summary>What one document stated, and how it was read.</summary>
    /// <param name="Claims">The instruments, one per registered row. Empty on any refusal.</param>
    /// <param name="Contract">Which contract produced <paramref name="Claims"/>.</param>
    /// <param name="TableRefusal">Why the table contract produced nothing, when it did not.</param>
    /// <param name="Conflicted">The two contracts disagree about one symbol on this document.</param>
    /// <param name="Detail">An operator-facing explanation.</param>
    public sealed record Reading(
        IReadOnlyList<InstrumentEvidenceClaim> Claims,
        InstrumentExtractionContract Contract,
        CoverPageTableRefusal TableRefusal,
        bool Conflicted,
        string Detail)
    {
        public bool HasClaims => Claims.Count > 0;
    }

    /// <summary>Reads one archived filing document.</summary>
    /// <param name="bytes">The archived bytes.</param>
    /// <param name="expectedHash">The hash the bytes are named by. Verified before anything is read.</param>
    /// <param name="cik">The issuer, from the held pointer.</param>
    /// <param name="filingDate">The filing date, from the held pointer. This dates the statement.</param>
    /// <param name="accession">The accession, from the held pointer.</param>
    /// <param name="document">The primary document name, from the held pointer.</param>
    /// <param name="observedAtUtc">When this stage read it.</param>
    public static Reading Read(
        byte[] bytes,
        ContentHash expectedHash,
        string cik,
        DateOnly filingDate,
        string accession,
        string document,
        DateTime observedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(expectedHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(cik);

        if (bytes.Length == 0)
        {
            return new Reading([], InstrumentExtractionContract.None, CoverPageTableRefusal.EmptyPayload, false, "zero bytes");
        }

        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        if (!string.Equals(actual, expectedHash.Value, StringComparison.OrdinalIgnoreCase))
        {
            return new Reading(
                [],
                InstrumentExtractionContract.None,
                CoverPageTableRefusal.DocumentHashMismatch,
                false,
                "the bytes are not the document they were named by");
        }

        var text = Encoding.UTF8.GetString(bytes);

        var tagged = Inline(text, expectedHash, cik, filingDate, accession, document, observedAtUtc);
        var table = SecCoverPageTableParser.Parse(bytes, expectedHash);

        var printed = table.Rows
            .Select(row => new InstrumentEvidenceClaim(
                expectedHash,
                InstrumentEvidenceClaim.SecEdgarSource,
                cik,
                filingDate,
                accession,
                document,
                InstrumentExtractionContract.StructuredCoverPageTable,
                row.TradingSymbol,
                row.SecurityTitle,
                null,
                row.Exchange,
                observedAtUtc,
                SecCoverPageTableParser.ContractId))
            .ToList();

        // §24: one document, two contracts, one symbol - a difference is refused, not resolved.
        foreach (var left in tagged)
        {
            foreach (var right in printed)
            {
                if (InstrumentEvidenceClaim.ConflictsWithin(left, right))
                {
                    return new Reading(
                        [],
                        InstrumentExtractionContract.None,
                        table.Refusal,
                        true,
                        $"the tagged facts and the printed table disagree about {left.TradingSymbol}");
                }
            }
        }

        if (tagged.Count > 0)
        {
            var agreed = printed.Count > 0 ? "; the printed table agrees" : string.Empty;

            return new Reading(
                tagged,
                InstrumentExtractionContract.InlineXbrlInstrumentClaim,
                table.Refusal,
                false,
                $"{tagged.Count} tagged Section 12(b) row(s){agreed}");
        }

        if (printed.Count > 0)
        {
            return new Reading(
                printed,
                InstrumentExtractionContract.StructuredCoverPageTable,
                CoverPageTableRefusal.None,
                false,
                $"{printed.Count} printed Section 12(b) row(s); the filer tagged none of them");
        }

        return new Reading([], InstrumentExtractionContract.None, table.Refusal, false, table.Detail);
    }

    // ---- the inline-XBRL contract ---------------------------------------------------------------------------------

    [GeneratedRegex(
        """<ix:non(?:Numeric|Fraction)\b[^>]*?\bname\s*=\s*"(?<name>dei:(?:Security12bTitle|TradingSymbol|SecurityExchangeName))"[^>]*?>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverFactOpen();

    [GeneratedRegex(
        @"\bcontextRef\s*=\s*""(?<context>[^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextReference();

    [GeneratedRegex(
        """<xbrli:context\b[^>]*?\bid\s*=\s*"(?<id>[^"]*)"(?<body>.*?)</xbrli:context>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ContextBlock();

    [GeneratedRegex(
        """<xbrldi:explicitMember\b[^>]*>(?<member>.*?)</xbrldi:explicitMember>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ExplicitMember();

    private static List<InstrumentEvidenceClaim> Inline(
        string text,
        ContentHash hash,
        string cik,
        DateOnly filingDate,
        string accession,
        string document,
        DateTime observedAtUtc)
    {
        var byContext = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (Match match in CoverFactOpen().Matches(text))
        {
            var context = ContextReference().Match(match.Value);

            if (!context.Success)
            {
                continue;
            }

            var close = CloseOf(text, match.Index);

            if (close < 0)
            {
                continue;
            }

            var value = Flatten(text[(match.Index + match.Length)..close]);

            if (value.Length == 0)
            {
                continue;
            }

            var key = context.Groups["context"].Value;
            var name = match.Groups["name"].Value;

            if (!byContext.TryGetValue(key, out var facts))
            {
                facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                byContext[key] = facts;
            }

            // A fact repeated with a different value in one context is a contradiction; drop the context.
            if (facts.TryGetValue(name, out var held) && !string.Equals(held, value, StringComparison.Ordinal))
            {
                facts[name] = string.Empty;

                continue;
            }

            facts[name] = value;
        }

        var members = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match context in ContextBlock().Matches(text))
        {
            var member = ExplicitMember().Match(context.Groups["body"].Value);

            if (member.Success)
            {
                members[context.Groups["id"].Value] = Flatten(member.Groups["member"].Value);
            }
        }

        var claims = new List<InstrumentEvidenceClaim>();

        foreach (var (context, facts) in byContext.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!facts.TryGetValue("dei:Security12bTitle", out var title) || title.Length == 0)
            {
                continue;
            }

            if (!facts.TryGetValue("dei:TradingSymbol", out var symbol) || symbol.Length == 0)
            {
                continue;
            }

            facts.TryGetValue("dei:SecurityExchangeName", out var exchange);

            claims.Add(new InstrumentEvidenceClaim(
                hash,
                InstrumentEvidenceClaim.SecEdgarSource,
                cik,
                filingDate,
                accession,
                document,
                InstrumentExtractionContract.InlineXbrlInstrumentClaim,
                symbol,
                title,
                members.TryGetValue(context, out var member) ? member : null,
                string.IsNullOrWhiteSpace(exchange) ? null : exchange,
                observedAtUtc,
                InlineContractId));
        }

        return claims;
    }

    /// <summary>The index of the <c>&lt;/ix:…&gt;</c> that closes the fact opened at <paramref name="open"/>.</summary>
    private static int CloseOf(string text, int open)
    {
        var depth = 0;
        var index = open;

        while (index < text.Length)
        {
            var next = text.IndexOf("<ix:", index + 1, StringComparison.OrdinalIgnoreCase);
            var close = text.IndexOf("</ix:", index + 1, StringComparison.OrdinalIgnoreCase);

            if (close < 0)
            {
                return -1;
            }

            if (next >= 0 && next < close && text.Length > next + 4 && text[next + 4] != '/')
            {
                depth++;
                index = next;

                continue;
            }

            if (depth == 0)
            {
                return close;
            }

            depth--;
            index = close;
        }

        return -1;
    }

    private static string Flatten(string html)
    {
        var text = new StringBuilder(html.Length);
        var depth = 0;

        foreach (var character in html)
        {
            if (character == '<')
            {
                depth++;

                continue;
            }

            if (character == '>')
            {
                if (depth > 0)
                {
                    depth--;
                    text.Append(' ');
                }

                continue;
            }

            if (depth == 0)
            {
                text.Append(character);
            }
        }

        var decoded = WebUtility.HtmlDecode(text.ToString()).Replace(' ', ' ');
        var collapsed = new StringBuilder(decoded.Length);
        var whitespace = false;

        foreach (var character in decoded.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                whitespace = true;

                continue;
            }

            if (whitespace && collapsed.Length > 0)
            {
                collapsed.Append(' ');
            }

            whitespace = false;
            collapsed.Append(character);
        }

        return collapsed.ToString();
    }

    /// <summary>A stated date, formatted the one way every declaration formats dates.</summary>
    public static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
