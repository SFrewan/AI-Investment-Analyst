using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Capital;
using AI.Investment.Domain.Portfolio;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution.History;

/// <summary>
/// PAPER-HARDENING-1B: the exact lines of <c>paper-account-state@1</c> and <c>paper-account-audit@1</c>, shared by
/// <see cref="PaperAccount.StateDigest"/> / <see cref="PaperAccount.AuditDigest()"/> and by the chunked operator verifier
/// that reproduces them without holding the history in memory. One definition, so the two can never drift.
/// </summary>
public static class PaperV1Digests
{
    public const string StateSchema = "paper-account-state@1";
    public const string AuditSchema = "paper-account-audit@1";

    /// <summary>The seven header lines, in order.</summary>
    public static IReadOnlyList<string> HeaderLines(string accountId, AccountExecutionState state, bool reconciliationRequired, Money cash, Money positionsAtCost, Money fees, Money realised) =>
    [
        "account=" + accountId,
        "state=" + state,
        "reconciliationRequired=" + reconciliationRequired,
        "cash=" + Amount(cash),
        "positionsAtCost=" + Amount(positionsAtCost),
        "fees=" + Amount(fees),
        "realised=" + Amount(realised),
    ];

    public static string PositionLine(Position p) =>
        "position|" + p.SecurityId!.Value.Value.ToString("D") + "|" + Canonical(p.Quantity) + "|" + Amount(p.CostBasis) + "|" + Amount(p.RealisedPnL);

    public static string OrderLine(Guid orderIntentId, PaperOrderState state, decimal filledQuantity) =>
        "order|" + orderIntentId.ToString("D") + "|" + state + "|" + Canonical(filledQuantity);

    public static string FillLine(PaperFill f) =>
        "fill|" + f.FillId + "|" + Canonical(f.Quantity) + "|" + Amount(f.Price) + "|" + Amount(f.Fees) + "|" + Amount(f.ReferencePrice);

    public static string LedgerLine(LedgerEntry e) =>
        "ledger|" + e.Debit + "|" + e.Credit + "|" + Amount(e.Amount) + "|" + e.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture) + "|" + e.Description;

    public static string AuditLine(PaperAuditEntry a) =>
        string.Join('|', a.Sequence.ToString(CultureInfo.InvariantCulture), a.AtUtc.ToString("O", CultureInfo.InvariantCulture), a.Kind, a.Subject, a.Detail);

    public static string Amount(Money m) => m.Currency + ":" + Canonical(m.Amount);

    public static string Canonical(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}

/// <summary>
/// The one-pass digest of <c>SemanticDigest.Of(schema, lines)</c>, fed line by line: SHA-256 over
/// <c>schema \n count (\n line)*</c>. The line count is part of the digest, so it is declared up front and enforced.
/// </summary>
public sealed class SemanticDigestAccumulator : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly long _expected;
    private long _added;

    public SemanticDigestAccumulator(string schema, long lineCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        _expected = lineCount >= 0 ? lineCount : throw new ArgumentOutOfRangeException(nameof(lineCount));
        _hash.AppendData(Encoding.UTF8.GetBytes(schema + "\n" + lineCount.ToString(CultureInfo.InvariantCulture)));
    }

    public void Add(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (++_added > _expected)
        {
            throw new InvalidOperationException($"More than the declared {_expected} lines were digested.");
        }

        _hash.AppendData(Encoding.UTF8.GetBytes("\n" + line));
    }

    public string Finish() =>
        _added == _expected
            ? Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant()
            : throw new InvalidOperationException($"{_added} lines were digested; {_expected} were declared.");

    public void Dispose() => _hash.Dispose();
}
