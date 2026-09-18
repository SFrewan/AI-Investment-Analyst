using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AI.Investment.Domain.Analytics;
using AI.Investment.Domain.Exceptions;

namespace AI.Investment.Domain.Research;

/// <summary>
/// Canonical text-to-digest, shared by all three research digests so they cannot drift apart.
/// </summary>
/// <remarks>
/// A schema literal, the line count, then the lines, joined by LF with no trailing newline - the same
/// shape every other digest rule in this repository uses. The count is included so that a truncated
/// list cannot hash equal to a shorter one that happens to share a prefix.
/// </remarks>
internal static class ResearchDigest
{
    internal static string Of(string schema, IReadOnlyList<string> lines)
    {
        var builder = new StringBuilder();

        builder.Append(schema).Append('\n');
        builder.Append(lines.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var line in lines)
        {
            builder.Append('\n').Append(line);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }
}

/// <summary>
/// What was asked: the question, not the answer and not the occasion of asking.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Everything here is semantic and nothing here is incidental.</strong> The digest of this
/// type must be identical in two databases, on two machines, in two decades - so it binds the cutoff,
/// the scope, the admissibility rulings and the algorithm versions, and it binds nothing about the
/// run that happens to be executing. No run id, no surrogate key, no execution timestamp, no path,
/// no machine name.
/// </para>
/// <para>
/// <strong>The selector and result versions are part of the question.</strong> Changing how selection
/// works changes what was asked, even if the words look the same, so a version bump produces a
/// different definition rather than silently different answers to an identical-looking one.
/// </para>
/// </remarks>
/// <param name="DefinitionId">A stable slug for this family of question.</param>
/// <param name="DefinitionVersion">Bumped when the meaning of the question changes.</param>
/// <param name="Cutoff">The knowledge cutoff.</param>
/// <param name="UniverseScope">Which universe, named stably rather than by surrogate.</param>
/// <param name="SelectorVersion">The version of the point-in-time rule.</param>
/// <param name="ResultVersion">The version of the derived output.</param>
/// <param name="Admissibility">Which evidence families this run is willing to rely on.</param>
/// <param name="Parameters">Any further deterministic parameters, canonicalised by key.</param>
public sealed record ResearchDefinition(
    string DefinitionId,
    string DefinitionVersion,
    KnowledgeCutoff Cutoff,
    string UniverseScope,
    string SelectorVersion,
    string ResultVersion,
    EvidenceAdmissibility Admissibility,
    IReadOnlyDictionary<string, string> Parameters)
{
    /// <summary>The canonical lines this definition hashes to.</summary>
    /// <remarks>
    /// Parameters are ordered by key so a caller's dictionary ordering cannot change the digest, and
    /// admissibility rulings arrive already ordered from <see cref="EvidenceAdmissibility"/>.
    /// </remarks>
    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"definition={DefinitionId}",
            $"definition-version={DefinitionVersion}",
            $"cutoff={Cutoff.ToString()}",
            $"universe={UniverseScope}",
            $"selector-version={SelectorVersion}",
            $"result-version={ResultVersion}",
        };

        lines.AddRange(Admissibility.Canonical().Select(ruling => $"admits={ruling}"));

        lines.AddRange(Parameters
            .OrderBy(parameter => parameter.Key, StringComparer.Ordinal)
            .Select(parameter => $"parameter={parameter.Key}={parameter.Value}"));

        return lines;
    }

    /// <summary>The semantic identity of the question.</summary>
    public string Digest() => ResearchDigest.Of("int1a-research-definition@1", Canonical());
}

/// <summary>
/// Exactly which evidence a run stood on, by portable identity.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A manifest, not a copy.</strong> The inputs are named by their semantic identities rather
/// than duplicated into a research table, which is the same choice the evidence spine already makes:
/// a million observations do not become two million because somebody asked a question about them.
/// What the manifest guarantees is that the set is stated exactly, so a later run can be shown to
/// have stood on the same ground.
/// </para>
/// <para>
/// <strong>Ordering is canonical, not incidental.</strong> The identities are sorted, so a database
/// that returns rows in a different order produces the same digest. That is the difference between a
/// reproducible manifest and one that merely looks stable on the machine it was written on.
/// </para>
/// </remarks>
public sealed record ResearchInputManifest
{
    private ResearchInputManifest(IReadOnlyList<string> identities) => Identities = identities;

    /// <summary>The included inputs' semantic identities, in canonical order.</summary>
    public IReadOnlyList<string> Identities { get; }

    /// <summary>How many inputs the run stood on.</summary>
    public int Count => Identities.Count;

    /// <summary>Builds a manifest from whatever the selector included.</summary>
    /// <remarks>
    /// Duplicate identities are a contradiction rather than something to tidy away: two inputs with
    /// one identity means the identity is not identifying, and continuing would hide that.
    /// </remarks>
    public static ResearchInputManifest From(IEnumerable<ResearchSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);

        var identities = selections
            .Where(selection => selection.IsIncluded)
            .Select(selection => selection.Candidate.SemanticIdentity)
            .OrderBy(identity => identity, StringComparer.Ordinal)
            .ToList();

        var duplicate = identities
            .GroupBy(identity => identity, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);

        if (duplicate is not null)
        {
            throw new DomainRuleViolationException(
                "Research.InputIdentityIsUnique",
                $"'{duplicate.Key}' appears {duplicate.Count()} times among the included inputs. "
                + "A semantic identity that does not identify cannot support a reproducible manifest.");
        }

        return new ResearchInputManifest(identities);
    }

    /// <summary>The content identity of the evidence set.</summary>
    public string Digest() => ResearchDigest.Of("int1a-research-input@1", Identities);
}

/// <summary>
/// What the run concluded: coverage and availability, and nothing that resembles a view.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Deliberately not an investment output.</strong> INT-1A establishes whether the system can
/// say what was knowable; it does not say whether anything was worth buying. There is no return here,
/// no ranking and no score, because the adjustment semantics those would need have not been
/// authorised and a number produced without them would be trusted anyway.
/// </para>
/// <para>
/// <strong>Every candidate is accounted for.</strong> The refusal counts are part of the result and
/// part of its digest, so a change that silently started dropping evidence would move the digest
/// rather than improving the coverage figure.
/// </para>
/// </remarks>
public sealed record ResearchCoverageResult
{
    private ResearchCoverageResult(
        int candidatesConsidered,
        IReadOnlyDictionary<PointInTimeDecision, int> byDecision,
        int subjectsConsidered,
        int subjectsWithIncludedEvidence,
        DateTime? latestKnowableAtCutoffUtc)
    {
        CandidatesConsidered = candidatesConsidered;
        ByDecision = byDecision;
        SubjectsConsidered = subjectsConsidered;
        SubjectsWithIncludedEvidence = subjectsWithIncludedEvidence;
        LatestKnowableAtCutoffUtc = latestKnowableAtCutoffUtc;
    }

    /// <summary>How many candidates were judged.</summary>
    public int CandidatesConsidered { get; }

    /// <summary>The count for every decision, including the zeroes.</summary>
    public IReadOnlyDictionary<PointInTimeDecision, int> ByDecision { get; }

    /// <summary>How many distinct subjects appeared among the candidates.</summary>
    public int SubjectsConsidered { get; }

    /// <summary>How many of those ended up with at least one included datum.</summary>
    public int SubjectsWithIncludedEvidence { get; }

    /// <summary>
    /// The most recent publication instant among the included evidence, or null when none was
    /// included. Never later than the cutoff, by construction.
    /// </summary>
    public DateTime? LatestKnowableAtCutoffUtc { get; }

    /// <summary>How many were included.</summary>
    public int Included => ByDecision.TryGetValue(PointInTimeDecision.Included, out var n) ? n : 0;

    /// <summary>Builds the result from the selector's verdicts.</summary>
    public static ResearchCoverageResult From(IReadOnlyList<ResearchSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);

        // Every decision appears, including the ones that did not happen, so a count of zero is a
        // measured zero rather than a missing key a reader has to interpret.
        var byDecision = Enum.GetValues<PointInTimeDecision>()
            .ToDictionary(
                decision => decision,
                decision => selections.Count(selection => selection.Decision == decision));

        var included = selections.Where(selection => selection.IsIncluded).ToList();

        return new ResearchCoverageResult(
            selections.Count,
            byDecision,
            selections.Select(s => s.Candidate.SubjectKey).Distinct(StringComparer.Ordinal).Count(),
            included.Select(s => s.Candidate.SubjectKey).Distinct(StringComparer.Ordinal).Count(),
            included.Count == 0 ? null : included.Max(s => s.Candidate.PublishedAtUtc));
    }

    /// <summary>The canonical lines this result hashes to.</summary>
    public IReadOnlyList<string> Canonical()
    {
        var lines = new List<string>
        {
            $"candidates={CandidatesConsidered.ToString(CultureInfo.InvariantCulture)}",
            $"subjects={SubjectsConsidered.ToString(CultureInfo.InvariantCulture)}",
            $"subjects-with-evidence={SubjectsWithIncludedEvidence.ToString(CultureInfo.InvariantCulture)}",
            "latest-knowable=" + (LatestKnowableAtCutoffUtc is { } latest
                ? latest.ToString("O", CultureInfo.InvariantCulture)
                : "(none)"),
        };

        lines.AddRange(ByDecision
            .OrderBy(entry => entry.Key.ToString(), StringComparer.Ordinal)
            .Select(entry => $"decision={entry.Key}={entry.Value.ToString(CultureInfo.InvariantCulture)}"));

        return lines;
    }

    /// <summary>The content identity of the answer.</summary>
    public string Digest() => ResearchDigest.Of("int1a-research-result@1", Canonical());
}

/// <summary>
/// One execution of one research definition, with its identity held apart from its meaning.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The separation is the point, and DOM-6A is why.</strong> That stage found a deduplication
/// fingerprint that mixed a surrogate key into what looked like a business identity, and the cost was
/// a digest nobody could compare across environments. The same mistake here would be worse, because a
/// research result that cannot be compared across environments cannot be reproduced at all.
/// </para>
/// <para>
/// So a run carries three things that are never conflated: <see cref="RunId"/> and
/// <see cref="ExecutedAtUtc"/>, which say which occasion this was and nothing about what it means;
/// the definition digest, which says what was asked; and the input and result digests, which say what
/// it stood on and what it found. Two runs with different ids and different execution instants that
/// agree on all three digests have reproduced each other.
/// </para>
/// </remarks>
public sealed record ResearchRun
{
    private ResearchRun(
        Guid runId,
        DateTime executedAtUtc,
        ResearchDefinition definition,
        ResearchInputManifest inputs,
        ResearchCoverageResult result)
    {
        RunId = runId;
        ExecutedAtUtc = executedAtUtc;
        Definition = definition;
        Inputs = inputs;
        Result = result;
    }

    /// <summary>Which occasion this was. Never part of any semantic digest.</summary>
    public Guid RunId { get; }

    /// <summary>When it ran. Never the knowledge cutoff, and never part of any semantic digest.</summary>
    public DateTime ExecutedAtUtc { get; }

    public ResearchDefinition Definition { get; }

    public ResearchInputManifest Inputs { get; }

    public ResearchCoverageResult Result { get; }

    /// <summary>What was asked.</summary>
    public string DefinitionDigest => Definition.Digest();

    /// <summary>What it stood on.</summary>
    public string InputDigest => Inputs.Digest();

    /// <summary>What it found.</summary>
    public string ResultDigest => Result.Digest();

    /// <summary>Executes a definition against a set of candidates.</summary>
    /// <param name="definition">The question.</param>
    /// <param name="universe">The membership windows.</param>
    /// <param name="candidates">Everything offered, in any order.</param>
    /// <param name="runId">This occasion's identity.</param>
    /// <param name="executedAtUtc">When it ran. Must be UTC, and is not a cutoff.</param>
    public static ResearchRun Execute(
        ResearchDefinition definition,
        IReadOnlyList<UniverseWindow> universe,
        IEnumerable<ResearchCandidate> candidates,
        Guid runId,
        DateTime executedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (executedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(
                nameof(executedAtUtc),
                $"An execution instant must be UTC. Received Kind={executedAtUtc.Kind}.");
        }

        var selections = PointInTimeSelector.Select(
            definition.Cutoff, definition.Admissibility, universe, candidates);

        return new ResearchRun(
            runId,
            executedAtUtc,
            definition,
            ResearchInputManifest.From(selections),
            ResearchCoverageResult.From(selections))
        {
            Selections = selections,
        };
    }

    /// <summary>Every verdict, so nothing is dropped silently.</summary>
    public IReadOnlyList<ResearchSelection> Selections { get; private init; } = [];

    /// <summary>
    /// Whether another run reproduced this one semantically, whatever its id or execution instant.
    /// </summary>
    public bool ReproducedBy(ResearchRun other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return string.Equals(DefinitionDigest, other.DefinitionDigest, StringComparison.Ordinal)
            && string.Equals(InputDigest, other.InputDigest, StringComparison.Ordinal)
            && string.Equals(ResultDigest, other.ResultDigest, StringComparison.Ordinal);
    }
}
