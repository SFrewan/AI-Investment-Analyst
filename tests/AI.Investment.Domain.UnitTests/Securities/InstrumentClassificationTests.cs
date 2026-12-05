using AI.Investment.Domain.Enums;
using AI.Investment.Domain.Execution;
using AI.Investment.Domain.Risk;
using AI.Investment.Domain.Securities;
using AI.Investment.Domain.ValueObjects;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Securities;

/// <summary>INSTRUMENT-CLASS-FOUNDATION: grammar, decision rules (cases 29-37, 54, 74, 75) and the issuer-status gate (59-68).</summary>
public sealed class InstrumentClassificationTests
{
    private static readonly Guid Id = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly DateTime Cutoff = new(2026, 11, 24, 11, 54, 29, DateTimeKind.Utc);
    private static readonly Currency Usd = Currency.Create("USD");
    private const string Sha = "bd92f28321b21fb28028629e6f9fe3f21cd6c04b483c021f9667c5d2d72ecf91";

    // ---- grammar: every distinct raw title observed for the 55 (decision-close §3.7) ----
    [Theory]
    [InlineData("Class A Common Stock (Par Value $0.01)", IcfTitleRule.CommonStock, 'A', "0.01", "P4")]
    [InlineData("Class A common stock, $0.0001 par value per share", IcfTitleRule.CommonStock, 'A', "0.0001", "P2")]
    [InlineData("Class A common stock, $0.001 par value per share", IcfTitleRule.CommonStock, 'A', "0.001", "P2")]
    [InlineData("Class A common stock, par value $0.0001 per share", IcfTitleRule.CommonStock, 'A', "0.0001", "P1")]
    [InlineData("Class A Common Stock, Par Value $0.001 Per Share", IcfTitleRule.CommonStock, 'A', "0.001", "P1")]
    [InlineData("Class A Common Stock, par value $0.01 per share", IcfTitleRule.CommonStock, 'A', "0.01", "P1")]
    [InlineData("Common Shares, par value $0.00001", IcfTitleRule.CommonShares, null, "0.00001", "P1")]
    [InlineData("Common Shares, par value $0.00001 per share", IcfTitleRule.CommonShares, null, "0.00001", "P1")]
    [InlineData("Common Stock", IcfTitleRule.CommonStock, null, null, null)]
    [InlineData("Common Stock $.01 par value", IcfTitleRule.CommonStock, null, "0.01", "P3")]
    [InlineData("Common Stock, $0.00001 par value", IcfTitleRule.CommonStock, null, "0.00001", "P2")]
    [InlineData("Common Stock, $0.00001 Par Value Per Share", IcfTitleRule.CommonStock, null, "0.00001", "P2")]
    [InlineData("Common Stock, $0.0001 par value", IcfTitleRule.CommonStock, null, "0.0001", "P2")]
    [InlineData("Common Stock, $0.0001 par value per share", IcfTitleRule.CommonStock, null, "0.0001", "P2")]
    [InlineData("Common Stock, $0.001 Par Value", IcfTitleRule.CommonStock, null, "0.001", "P2")]
    [InlineData("Common Stock, $0.001 par value per share", IcfTitleRule.CommonStock, null, "0.001", "P2")]
    [InlineData("Common Stock, $0.01 par value", IcfTitleRule.CommonStock, null, "0.01", "P2")]
    [InlineData("Common Stock, $0.01 par value per share", IcfTitleRule.CommonStock, null, "0.01", "P2")]
    [InlineData("Common Stock, par value $0.00001", IcfTitleRule.CommonStock, null, "0.00001", "P1")]
    [InlineData("Common Stock, par value $0.00001 per share", IcfTitleRule.CommonStock, null, "0.00001", "P1")]
    [InlineData("Common Stock, par value $0.0001", IcfTitleRule.CommonStock, null, "0.0001", "P1")]
    [InlineData("Common Stock, par value $0.0001 per share", IcfTitleRule.CommonStock, null, "0.0001", "P1")]
    [InlineData("Common Stock, par value $0.001", IcfTitleRule.CommonStock, null, "0.001", "P1")]
    [InlineData("Common Stock, par value $0.001 per share", IcfTitleRule.CommonStock, null, "0.001", "P1")]
    [InlineData("Common Stock, par value $0.01 per share", IcfTitleRule.CommonStock, null, "0.01", "P1")]
    [InlineData("Common Stock, par value $0.10 per share", IcfTitleRule.CommonStock, null, "0.1", "P1")]
    [InlineData("Common Stock, par value $1", IcfTitleRule.CommonStock, null, "1", "P1")]
    [InlineData("  Common Stock,\tpar value   $0.01 per share ", IcfTitleRule.CommonStock, null, "0.01", "P1")]
    public void Grammar_accepts_the_observed_common_titles(string raw, IcfTitleRule rule, char? letter, string? par, string? form)
    {
        var p = IcfTitleGrammar.Parse(raw);
        Assert.Equal(rule, p.Rule);
        Assert.Equal(letter, p.ClassLetter);
        Assert.Equal(par is null ? null : decimal.Parse(par, System.Globalization.CultureInfo.InvariantCulture), p.ParValue);
        Assert.Equal(form, p.ParForm);
        Assert.Null(p.RefusalReason);
    }

    [Theory]
    [InlineData("Class A Common Stock, par value $0.01 per share (including attached preferred stock purchase rights)", IcfTitleGrammar.AttachedRights)]
    [InlineData("Common Stock, par value $0.01 per share (including attached preferred stock purchase rights)", IcfTitleGrammar.AttachedRights)]
    [InlineData("Common Stock, par value", IcfTitleGrammar.Unrecognised)]
    [InlineData("Ordinary Shares, par value ILS 3.00 per share", IcfTitleGrammar.Unrecognised)]
    [InlineData("Warrants, each exercisable for one share of Common Stock", IcfTitleGrammar.Unrecognised)]
    [InlineData("8.25% Series A Preferred Stock", IcfTitleGrammar.Unrecognised)]
    [InlineData("American Depositary Shares", IcfTitleGrammar.Unrecognised)]
    [InlineData("Units, each consisting of one share of Common Stock", IcfTitleGrammar.Unrecognised)]
    [InlineData("Class a Common Stock", IcfTitleGrammar.Unrecognised)]
    [InlineData("Class AB Common Stock", IcfTitleGrammar.Unrecognised)]
    [InlineData("Common Stock, par value €0.01", IcfTitleGrammar.Unrecognised)]
    [InlineData("Common Stock (no par value)", IcfTitleGrammar.Unrecognised)]
    [InlineData("Common Stocks", IcfTitleGrammar.Unrecognised)]
    [InlineData("Senior Notes due 2030", IcfTitleGrammar.Unrecognised)]
    [InlineData("", IcfTitleGrammar.Unrecognised)]
    public void Grammar_refuses_everything_else(string raw, string reason)
    {
        var p = IcfTitleGrammar.Parse(raw);
        Assert.Equal(IcfTitleRule.Refused, p.Rule);
        Assert.Equal(reason, p.RefusalReason);
    }

    // ---- decisions ----
    private static IcfTitleFact Fact(string title, DateTime? accepted, DateOnly filed, string symbol = "AIM", bool verified = true, int classes = 1, string acc = "0001641172-25-014899") =>
        new(symbol, title, accepted, filed, acc, Sha, verified, classes);

    private static IcfInput Input(IReadOnlyList<IcfTitleFact> facts, IReadOnlyList<IcfBoundIdentifier>? ids = null, IReadOnlyList<IcfIssuerStatement>? statements = null, DateTime? cutoff = null, bool supporting = false) =>
        new(Id, ids ?? [new IcfBoundIdentifier("AIM", new DateOnly(2025, 6, 12), new DateOnly(2026, 3, 6), true)], facts, statements ?? [], supporting, cutoff ?? Cutoff);

    private static readonly DateTime A1 = new(2025, 6, 12, 20, 15, 2, DateTimeKind.Utc);
    private static readonly DateTime A2 = new(2026, 3, 6, 21, 1, 0, DateTimeKind.Utc);

    [Fact]
    public void Clean_in_interval_evidence_persists_CommonEquity_structure_with_issuer_status_unknown()
    {
        var d = InstrumentClassificationEngine.Decide(Input([Fact("Common Stock, par value $0.001 per share", A1, new(2025, 6, 12)), Fact("Common Stock, $0.001 par value per share", A2, new(2026, 3, 6), acc: "0001493152-26-009190")]));
        Assert.Equal(InstrumentClass.CommonEquity, d.PersistedClass);
        Assert.Equal(IssuerStatus.Unknown, d.IssuerStatus);
        Assert.True(d.TitleFormattingDrift); // case 34: P1 vs P2 is formatting drift only
        Assert.Equal("0001493152-26-009190", d.DecidingAccession);
        Assert.Equal(InstrumentClassificationEngine.StructureCommonEquity, d.Reason);
    }

    [Fact] // case 36 / D-ICF-8
    public void Sample400_route_is_not_a_binding() =>
        Assert.Equal(InstrumentClassificationEngine.BindingRouteNotApproved,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12))], [new("AIM", new(2021, 1, 1), null, RouteApproved: false)])).Reason);

    [Fact] // case 29: outside the interval cannot decide
    public void Fact_outside_the_interval_cannot_decide() =>
        Assert.Equal(InstrumentClassificationEngine.NoInIntervalEvidence,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", new DateTime(2024, 1, 5, 21, 0, 0, DateTimeKind.Utc), new(2024, 1, 5))])).Reason);

    [Fact] // case 29: but it can refuse (FUBO shape, case 31)
    public void Out_of_interval_context_fact_can_refuse_with_class_conflict() =>
        Assert.Equal(InstrumentClassificationEngine.ClassDesignationConflict,
            InstrumentClassificationEngine.Decide(Input([Fact("Class A Common Stock", A1, new(2025, 6, 12)), Fact("Common Stock", new DateTime(2024, 1, 5, 21, 0, 0, DateTimeKind.Utc), new(2024, 1, 5), acc: "x")])).Reason);

    [Fact] // case 30 (COCP shape)
    public void Unparsed_context_fact_refuses() =>
        Assert.Equal(IcfTitleGrammar.Unrecognised,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12)), Fact("Common Stock, par value", new DateTime(2024, 1, 5, 21, 0, 0, DateTimeKind.Utc), new(2024, 1, 5), acc: "x")])).Reason);

    [Fact] // case 32 (UPXI shape)
    public void Par_conflict_refuses() =>
        Assert.Equal(InstrumentClassificationEngine.ParValueConflict,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock, par value $0.001", A1, new(2025, 6, 12)), Fact("Common Stock, par value $0.00001", A2, new(2026, 3, 6), acc: "y")])).Reason);

    [Fact] // case 33 (BYFC shape)
    public void Attached_rights_refuse() =>
        Assert.Equal(IcfTitleGrammar.AttachedRights,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock, par value $0.01 per share (including attached preferred stock purchase rights)", A1, new(2025, 6, 12))])).Reason);

    [Fact] // case 35
    public void Mixed_T1_T2_refuses() =>
        Assert.Equal(InstrumentClassificationEngine.BaseTermConflict,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12)), Fact("Common Shares", A2, new(2026, 3, 6), acc: "y")])).Reason);

    [Fact] // COCP shape: an admissible conflicted cover page refuses; a later one does not
    public void Conflicted_cover_page_refuses_only_when_admissible()
    {
        var facts = new[] { Fact("Common Stock, par value $0.001 per share", A1, new(2025, 6, 12)) };
        Assert.Equal(InstrumentClassificationEngine.CoverPageEvidenceConflicted, InstrumentClassificationEngine.Decide(Input(facts) with { ConflictedDocuments = [new(A1.AddDays(-30), new(2025, 5, 13), "c", Sha)] }).Reason);
        Assert.Equal(InstrumentClass.CommonEquity, InstrumentClassificationEngine.Decide(Input(facts) with { ConflictedDocuments = [new(Cutoff.AddDays(1), new(2026, 11, 25), "c", Sha)] }).PersistedClass);
    }

    [Fact] // case 74: date-only facts never decide
    public void Date_only_fact_gives_InsufficientlyTimestampedEvidence() =>
        Assert.Equal(InstrumentClassificationEngine.InsufficientlyTimestampedEvidence,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", null, new(2025, 6, 12))])).Reason);

    [Fact] // case 54 + 75: a fact accepted after the cut-off can neither accept nor refuse
    public void Facts_after_the_cutoff_are_not_admissible()
    {
        var early = new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        var accept = InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12)), Fact("Class B Common Stock", A2, new(2026, 3, 6), acc: "late")], cutoff: early));
        Assert.Equal(InstrumentClass.CommonEquity, accept.PersistedClass); // the later conflicting fact cannot refuse the earlier evaluation
        var none = InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A2, new(2026, 3, 6))], cutoff: early));
        Assert.Equal(InstrumentClass.Unknown, none.PersistedClass); // and a later fact cannot accept it
    }

    [Fact] // case 14/62 shape: tampered evidence
    public void Unverified_digest_refuses() =>
        Assert.Equal(InstrumentClassificationEngine.EvidenceDigestMismatch,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12), verified: false)])).Reason);

    [Fact] // case 7/8: ambiguous symbol / multiple classes carrying it
    public void Symbol_on_two_classes_refuses() =>
        Assert.Equal(InstrumentClassificationEngine.AmbiguousSymbolInDocument,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12), classes: 2)])).Reason);

    [Fact] // case 6: a fact for another ticker does not bind; ticker-name or CIK alone never decides
    public void Fact_for_another_symbol_does_not_bind() =>
        Assert.Equal(InstrumentClassificationEngine.NoInIntervalEvidence,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12), symbol: "aim")])).Reason);

    [Fact] // case 27 / C8 (SLG shape)
    public void Issuer_REIT_statement_leaves_the_class_unresolved() =>
        Assert.Equal(InstrumentClassificationEngine.IssuerStatusUnresolved,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock, $0.01 par value", A1, new(2025, 6, 12))], statements: [new(IssuerStatus.Reit, A1, Sha, true)])).Reason);

    [Fact]
    public void Supporting_source_disagreement_refuses() =>
        Assert.Equal(InstrumentClassificationEngine.SupportingSourceDisagreement,
            InstrumentClassificationEngine.Decide(Input([Fact("Common Stock", A1, new(2025, 6, 12))], supporting: true)).Reason);

    [Fact] // cases 18/19: deterministic and order-independent
    public void Decision_and_declaration_digest_are_order_independent()
    {
        var f1 = Fact("Common Stock, par value $0.001 per share", A1, new(2025, 6, 12));
        var f2 = Fact("Common Stock, $0.001 par value per share", A2, new(2026, 3, 6), acc: "0001493152-26-009190");
        var a = InstrumentClassificationEngine.Decide(Input([f1, f2]));
        var b = InstrumentClassificationEngine.Decide(Input([f2, f1]));
        Assert.Equal(a, b);
        var other = a with { SecurityId = Guid.Parse("99999999-2222-4333-8444-555555555555") };
        Assert.Equal(InstrumentClassificationEngine.DeclarationDigest(Cutoff, [a, other]), InstrumentClassificationEngine.DeclarationDigest(Cutoff, [other, a]));
        Assert.NotEqual(InstrumentClassificationEngine.DeclarationDigest(Cutoff, [a, other]), InstrumentClassificationEngine.DeclarationDigest(Cutoff, [a, other with { Reason = "x" }]));
        Assert.True(InstrumentClassificationEngine.SourceTag(new string('a', 64)).Length <= 120);
    }

    // ---- issuer-status gate (D-ICF-7A Option B) ----
    private static RealSecurityEligibilityFacts Eligible(bool? classSupported, ListingStatus? listing, IReadOnlyCollection<IssuerStatusFact>? status) =>
        new(new SecurityId(Id), Cutoff, true, "SecurityMaster", classSupported, listing,
            new RealSecurityMarketData(Money.Create(10m, Usd), Cutoff.AddMinutes(-1), "evidence", true), TimeSpan.FromMinutes(15),
            RiskDecision.Accepted, RiskDecision.Accepted, AccountExecutionState.Normal, false,
            new FinalShariahExecutionEligibilityGate().Evaluate(new SecurityId(Id)), RealSecurityPaperEnabled: true, LiveVenueEnabled: false,
            KillSwitchState.Disengaged, true, status);

    private static RealSecurityGateResult IssuerGate(RealSecurityEligibilityFacts f) =>
        RealSecurityEligibilityEvaluator.Evaluate(f).Gates.Single(g => g.Gate == RealSecurityGate.IssuerStatus);

    private static IssuerStatusFact S(IssuerStatus s, DateTime? at = null, bool ok = true, string sha = Sha) => new(s, at ?? A1, sha, ok);

    [Fact] // 59/60/61: null or empty -> NotEvaluable
    public void Unknown_or_missing_issuer_status_is_NotEvaluable()
    {
        Assert.Equal((RealSecurityGateStatus.NotEvaluable, IssuerStatusPolicy.NotEvidenced), (IssuerGate(Eligible(true, ListingStatus.Listed, null)).Status, IssuerGate(Eligible(true, ListingStatus.Listed, null)).Reason));
        Assert.Equal(RealSecurityGateStatus.NotEvaluable, IssuerGate(Eligible(true, ListingStatus.Listed, [])).Status);
        Assert.Equal(RealSecurityGateStatus.NotEvaluable, IssuerGate(Eligible(true, ListingStatus.Listed, [S(IssuerStatus.Unknown)])).Status);
    }

    [Theory] // 63
    [InlineData(IssuerStatus.Reit)]
    [InlineData(IssuerStatus.Fund)]
    [InlineData(IssuerStatus.BusinessDevelopmentCompany)]
    [InlineData(IssuerStatus.DepositaryVehicle)]
    [InlineData(IssuerStatus.Other)]
    public void Unsupported_issuer_status_is_refused(IssuerStatus status)
    {
        var f = Eligible(true, ListingStatus.Listed, [S(status)]);
        Assert.Equal(RealSecurityGateStatus.Fail, IssuerGate(f).Status);
        Assert.Equal(RealSecurityEligibilityDecision.Refused, RealSecurityEligibilityEvaluator.Evaluate(f).Decision);
    }

    [Fact] // 62: tampered / untrusted / untimed / contradictory evidence never passes
    public void Bad_issuer_evidence_is_refused()
    {
        Assert.Equal(IssuerStatusPolicy.Untrusted, IssuerGate(Eligible(true, ListingStatus.Listed, [S(IssuerStatus.OperatingCompany, ok: false)])).Reason);
        Assert.Equal(IssuerStatusPolicy.Untrusted, IssuerGate(Eligible(true, ListingStatus.Listed, [S(IssuerStatus.OperatingCompany, sha: "ABC")])).Reason);
        Assert.Equal(IssuerStatusPolicy.Untimed, IssuerGate(Eligible(true, ListingStatus.Listed, [new(IssuerStatus.OperatingCompany, default, Sha, true)])).Reason);
        Assert.Equal(IssuerStatusPolicy.Contradictory, IssuerGate(Eligible(true, ListingStatus.Listed, [S(IssuerStatus.OperatingCompany), S(IssuerStatus.Reit)])).Reason);
    }

    [Fact] // 67: evidence published after the cut-off cannot alter a historical decision
    public void Issuer_status_after_the_cutoff_is_ignored()
    {
        var later = Cutoff.AddDays(1);
        Assert.Equal(RealSecurityGateStatus.NotEvaluable, IssuerGate(Eligible(true, ListingStatus.Listed, [S(IssuerStatus.OperatingCompany, later)])).Status);
        Assert.Equal(RealSecurityGateStatus.Pass, IssuerGate(Eligible(true, ListingStatus.Listed, [S(IssuerStatus.OperatingCompany), S(IssuerStatus.Reit, later)])).Status);
    }

    [Fact] // 64: unsupported structure stays refused whatever the status
    public void Unsupported_structure_is_refused_regardless_of_status() =>
        Assert.Equal(RealSecurityEligibilityDecision.Refused, RealSecurityEligibilityEvaluator.Evaluate(Eligible(false, ListingStatus.Listed, [S(IssuerStatus.OperatingCompany)])).Decision);

    [Fact] // 65 / 38 reconciled: CommonEquity structure alone never reaches overall eligibility
    public void CommonEquity_structure_alone_never_implies_eligibility()
    {
        Assert.True(InstrumentClassPolicy.Supported(InstrumentClass.CommonEquity)); // structure-level mapping unchanged (case 39)
        foreach (var status in new IReadOnlyCollection<IssuerStatusFact>?[] { null, [], [S(IssuerStatus.Unknown)], [S(IssuerStatus.Reit)], [S(IssuerStatus.Fund)], [S(IssuerStatus.DepositaryVehicle)] })
        {
            Assert.NotEqual(RealSecurityEligibilityDecision.Eligible, RealSecurityEligibilityEvaluator.Evaluate(Eligible(true, ListingStatus.Listed, status)).Decision);
        }
    }

    [Fact] // 68: the gate is always present, exactly once, and there is no input that removes it
    public void Issuer_gate_is_mandatory()
    {
        var gates = RealSecurityEligibilityEvaluator.Evaluate(Eligible(true, ListingStatus.Listed, null)).Gates;
        Assert.Single(gates, g => g.Gate == RealSecurityGate.IssuerStatus);
        Assert.Equal(12, gates.Count);
        Assert.Equal(12, (int)RealSecurityGate.IssuerStatus);
    }
}
