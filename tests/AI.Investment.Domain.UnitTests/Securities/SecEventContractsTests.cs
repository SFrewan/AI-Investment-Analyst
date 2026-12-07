using AI.Investment.Domain.Securities;
using Xunit;

namespace AI.Investment.Domain.UnitTests.Securities;

/// <summary>SEC-EVENT-AND-STATUS-CONTRACTS-1: the corporate action, Form 25 and issuer-status contracts. Synthetic evidence only.</summary>
public sealed class SecEventContractsTests
{
    private const string Common = "Common Stock, par value $0.001 per share";
    private static readonly SecurityId Id = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly SecurityId Other = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    private static readonly DateTime Cutoff = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly AsOf = new(2026, 12, 7);

    private static SecEvidence Evidence(string reference = "a-1", int day = 1, char digest = 'a', bool verified = true) =>
        new(reference, new string(digest, 64), verified, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

    // ---- corporate actions ------------------------------------------------------------------------------

    private static CorporateActionStatement Action(CorporateActionKind kind, InstrumentEffect effect, CorporateActionStage stage = CorporateActionStage.Completed) =>
        new(Id, kind, stage, effect, Common, "Each share was ...", new DateOnly(2026, 1, 5), Evidence());

    private static CorporateActionAssessment Judge(CorporateActionStatement s, DateTime? cutoff = null) => CorporateActionContract.Assess(s, Id, Common, AsOf, cutoff ?? Cutoff);

    [Theory]
    [InlineData(CorporateActionKind.ShareCancellation, InstrumentEffect.Extinguished, CorporateActionOutcome.Terminated)]
    [InlineData(CorporateActionKind.MergerCompleted, InstrumentEffect.None, CorporateActionOutcome.InstrumentUnchanged)]
    [InlineData(CorporateActionKind.ChangeOfControl, InstrumentEffect.None, CorporateActionOutcome.InstrumentUnchanged)]
    [InlineData(CorporateActionKind.Acquisition, InstrumentEffect.None, CorporateActionOutcome.InstrumentUnchanged)]
    [InlineData(CorporateActionKind.MergerCompleted, InstrumentEffect.Extinguished, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.MergerCompleted, InstrumentEffect.Unresolved, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.MergerAnnounced, InstrumentEffect.None, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.MaterialRightsModification, InstrumentEffect.RightsChanged, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.SpinOff, InstrumentEffect.Unresolved, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.SpinOff, InstrumentEffect.None, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.ShareClassConversion, InstrumentEffect.QuantityOnly, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.TickerChange, InstrumentEffect.None, CorporateActionOutcome.BarrierRetained)]
    [InlineData(CorporateActionKind.Unresolved, InstrumentEffect.None, CorporateActionOutcome.BarrierRetained)]
    public void A_completed_event_means_only_what_the_issuer_says_happened_to_the_class(CorporateActionKind kind, InstrumentEffect effect, CorporateActionOutcome expected) =>
        Assert.Equal(expected, Judge(Action(kind, effect)).Outcome);

    [Fact]
    public void An_announcement_is_not_a_completion()
    {
        foreach (var stage in Enum.GetValues<CorporateActionStage>().Where(s => s != CorporateActionStage.Completed))
        {
            Assert.Equal(CorporateActionOutcome.BarrierRetained, Judge(Action(CorporateActionKind.ShareCancellation, InstrumentEffect.Extinguished, stage)).Outcome);
            Assert.Equal(CorporateActionOutcome.BarrierRetained, Judge(Action(CorporateActionKind.GovernanceAmendment, InstrumentEffect.None, stage)).Outcome);
        }
    }

    [Fact]
    public void A_split_keeps_identity_only_with_continuity_evidence()
    {
        var split = Action(CorporateActionKind.ReverseSplit, InstrumentEffect.QuantityOnly);
        Assert.Equal("ContinuityNotEstablished", Judge(split).Reason);
        Assert.Equal("ContinuityNotEstablished", Judge(split with { ContinuitySha256 = EvidenceQuarantine.Digests.First() }).Reason);
        Assert.Equal(CorporateActionOutcome.InstrumentUnchanged, Judge(split with { ContinuitySha256 = new string('b', 64) }).Outcome);
    }

    [Fact]
    public void Missing_or_wrong_evidence_never_terminates_a_security()
    {
        var good = Action(CorporateActionKind.ShareCancellation, InstrumentEffect.Extinguished);
        var cases = new (CorporateActionStatement Statement, string Reason)[]
        {
            (good with { SecurityId = Other }, "WrongSecurity"),
            (good with { IssuerStatement = " " }, "IssuerStatementMissing"),
            (good with { ClassTitle = null }, "ExactClassNotBound"),
            (good with { ClassTitle = "Class B Common Stock, par value $0.001 per share" }, "ExactClassNotBound"),
            (good with { EffectiveDate = null }, "EffectiveDateMissing"),
            (good with { EffectiveDate = AsOf.AddDays(1) }, "NotYetEffective"),
            (good with { Evidence = Evidence(verified: false) }, SecEvidence.Untrusted),
            (good with { Evidence = Evidence() with { Sha256 = EvidenceQuarantine.Digests.First() } }, SecEvidence.Untrusted),
            (good with { Evidence = Evidence() with { PublishedAtUtc = default } }, SecEvidence.Untimed),
        };
        Assert.All(cases, c => Assert.Equal(new CorporateActionAssessment(CorporateActionOutcome.BarrierRetained, c.Reason), Judge(c.Statement)));

        // Public in January, held from February: a January decision cannot use it.
        Assert.Equal(SecEvidence.NotYetKnowable, Judge(good, new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc)).Reason);
    }

    [Theory]
    [InlineData("5.03,5.07,9.01", "EX-3.1", "EX-3.1", null)]
    [InlineData("5.03,9.01", "EX-3.1,EX-3.2", "EX-3.1", "CharterExhibitsIncomplete")]
    [InlineData("5.03,9.01", "", "", "CharterExhibitsIncomplete")]
    [InlineData("1.01,3.02,5.03,9.01", "EX-3.1", "EX-3.1", "FilingBodyNotHeld")]
    [InlineData("2.01,5.03", "EX-3.1", "EX-3.1", "FilingBodyNotHeld")]
    [InlineData("3.03,5.03", "EX-3.1", "EX-3.1", "FilingBodyNotHeld")]
    [InlineData("3.02,5.03,9.01", "EX-3.1", "EX-3.1", "ItemNotInterpreted")]
    [InlineData("8.01,5.03", "EX-3.1", "EX-3.1", "ItemNotInterpreted")]
    [InlineData("9.01", "EX-3.1", "EX-3.1", "ItemNotInterpreted")]
    public void Charter_exhibits_explain_a_filing_only_when_item_503_is_all_there_is(string items, string listed, string held, string? expected) =>
        Assert.Equal(expected, CorporateActionContract.FilingRefusal(items.Split(','), listed.Split(',', StringSplitOptions.RemoveEmptyEntries), held.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData("AMENDMENT TO BYLAWS This Amendment is effective. 2.8 QUORUM.", CorporateActionKind.GovernanceAmendment)]
    [InlineData("CERTIFICATE OF AMENDMENT TO CERTIFICATE OF INCORPORATION The total number of shares of stock of all classes and series the Company shall have authority to issue is 10", CorporateActionKind.AuthorizedCapitalChange)]
    [InlineData("CERTIFICATE OF AMENDMENT TO CERTIFICATE OF INCORPORATION each ten shares shall be combined into one. The total number of shares of all classes the Company shall have authority to issue is 10", CorporateActionKind.Unresolved)]
    [InlineData("CERTIFICATE OF AMENDMENT TO CERTIFICATE OF INCORPORATION a one-for-ten reverse stock split", CorporateActionKind.Unresolved)]
    [InlineData("CERTIFICATE OF AMENDMENT TO CERTIFICATE OF INCORPORATION Class B shares are reclassified", CorporateActionKind.Unresolved)]
    [InlineData("CERTIFICATE OF AMENDMENT TO CERTIFICATE OF INCORPORATION something new", CorporateActionKind.Unresolved)]
    [InlineData("AMENDMENT TO BYLAWS effective as of the ____ day", CorporateActionKind.Unresolved)]
    [InlineData("CERTIFICATE OF DESIGNATION OF SERIES A PREFERRED STOCK", CorporateActionKind.Unresolved)]
    [InlineData("RESTATED CERTIFICATE OF INCORPORATION which merely restates and integrates and does not further amend", CorporateActionKind.GovernanceAmendment)]
    [InlineData("RESTATED CERTIFICATE OF INCORPORATION which restates and amends", CorporateActionKind.Unresolved)]
    public void Amendment_text_is_recognised_from_a_closed_list(string text, CorporateActionKind expected) => Assert.Equal(expected, CharterAmendmentReader.Read(text).Kind);

    // ---- Form 25 ----------------------------------------------------------------------------------------

    private static readonly DateOnly Filed = new(2026, 1, 1);

    private static Form25Filing Filing(string provision = "(c)", params string[] classes) =>
        new(Id, classes.Length == 0 ? [Common] : classes, "New York Stock Exchange", provision, Filed, "Issuer Inc.", "ISSUER INC.", Evidence("25-1"));

    private static Form25Assessment Judge(Form25Filing f, DateOnly? asOf = null, bool sole = true, Form25Notice[]? notices = null, params RegistrationCover[] covers) =>
        Form25Contract.Assess(f, Id, Common, sole, asOf ?? AsOf, Cutoff, notices ?? [], [Cover(Filed.AddDays(-5), "New York Stock Exchange"), .. covers]);

    private static Form25Notice Notice(Form25NoticeKind kind, DateOnly date) => new("25-1", kind, date, Evidence("n-1", digest: 'c'));

    private static RegistrationCover Cover(DateOnly on, params string[] exchanges) => new(Id, on, exchanges, Evidence("c-1", digest: 'd'));

    [Fact]
    public void Delisting_and_deregistration_are_separate_calendar_dates()
    {
        var pending = Judge(Filing(), Filed.AddDays(9));
        Assert.Equal((Form25Outcome.Pending, Filed.AddDays(10), Filed.AddDays(90)), (pending.Outcome, pending.ScheduledRemoval, pending.ScheduledDeregistration));

        // The date arriving proves nothing: the Commission postpones by private written notice.
        Assert.Equal((Form25Outcome.ScheduledUnconfirmed, "PostponementNotExcluded"), (Judge(Filing(), Filed.AddDays(10)).Outcome, Judge(Filing()).Reason));

        var early = Judge(Filing(), covers: Cover(Filed.AddDays(20), "The Nasdaq Stock Market LLC"));
        Assert.Equal((Form25Outcome.RemovedBy, Filed.AddDays(20), (DateOnly?)null), (early.Outcome, early.RemovedBy, early.DeregisteredBy));
        Assert.Equal(Filed.AddDays(90), Judge(Filing(), covers: Cover(Filed.AddDays(90))).DeregisteredBy);

        // A cover from before the ordinary date, or one that still names the exchange, confirms nothing.
        Assert.Equal(Form25Outcome.ScheduledUnconfirmed, Judge(Filing(), covers: Cover(Filed.AddDays(9), "NYSE American")).Outcome);
        Assert.Equal("LaterCoverStillNamesExchange", Judge(Filing(), covers: Cover(Filed.AddDays(20), "NYSE")).Reason);
        Assert.Equal(Form25Outcome.RemovedBy, Judge(Filing(), covers: Cover(Filed.AddDays(20), "NYSE American")).Outcome);
        Assert.Equal("ExchangeNotRecognised", Judge(Filing(), covers: Cover(Filed.AddDays(20), "Some Exchange")).Reason);
        Assert.Equal(Form25Outcome.ScheduledUnconfirmed, Judge(Filing(), covers: Cover(Filed.AddDays(20)) with { SecurityId = Other }).Outcome);

        // An issuer whose cover had dropped the exchange before the filing confirms nothing by omitting it later.
        Assert.Equal(Form25Outcome.ScheduledUnconfirmed, Judge(Filing(), covers: [Cover(Filed.AddDays(-1)), Cover(Filed.AddDays(20))]).Outcome);
    }

    [Fact]
    public void Commission_notices_amendments_and_exceptions_override_the_defaults()
    {
        var restarted = Judge(Filing(), Filed.AddDays(12), notices: [Notice(Form25NoticeKind.Amendment, Filed.AddDays(5))]);
        Assert.Equal((Form25Outcome.Pending, Filed.AddDays(15), Filed.AddDays(95)), (restarted.Outcome, restarted.ScheduledRemoval, restarted.ScheduledDeregistration));
        Assert.Equal("Postponed", Judge(Filing(), notices: [Notice(Form25NoticeKind.Postponement, Filed)]).Reason);
        Assert.Equal("Withdrawn", Judge(Filing(), notices: [Notice(Form25NoticeKind.Withdrawal, Filed)]).Reason);
        Assert.Equal("NoticeUnresolved", Judge(Filing(), notices: [Notice(Form25NoticeKind.Unknown, Filed)]).Reason);
        Assert.Null(Judge(Filing(), notices: [Notice(Form25NoticeKind.Proceeding, Filed)]).ScheduledDeregistration);
        Assert.Equal(Filed.AddDays(30), Judge(Filing(), notices: [Notice(Form25NoticeKind.ShorterDeregistration, Filed.AddDays(30))]).ScheduledDeregistration);
        Assert.Equal("SuccessorSecurityException", Judge(Filing("(a)(3)")).Reason);
        Assert.Equal("ProvisionNotRecognised", Judge(Filing("?")).Reason);
        Assert.Equal("CertificationNamesAnotherParty", Judge(Filing() with { CertifiedBy = "Another Inc." }).Reason);
        Assert.Equal("RuleVersionNotCovered", Judge(Filing() with { FiledOn = new DateOnly(2005, 9, 1) }).Reason);
    }

    [Theory]
    [InlineData("Warrant", true, Form25Outcome.OtherClass)]
    [InlineData("Redeemable warrants, each whole warrant exercisable for one share of Common Stock", true, Form25Outcome.OtherClass)]
    [InlineData("2.550% Notes due 2026", true, Form25Outcome.OtherClass)]
    [InlineData("Series A Preferred Stock", true, Form25Outcome.OtherClass)]
    [InlineData("Common Stock", true, Form25Outcome.ScheduledUnconfirmed)]
    [InlineData("Common Stock", false, Form25Outcome.Refused)]
    [InlineData("Common Stock, $0.01 par value", true, Form25Outcome.Refused)]
    [InlineData("Class B Common Stock, par value $0.001 per share", true, Form25Outcome.Refused)]
    public void A_removal_applies_to_the_class_it_names(string printed, bool sole, Form25Outcome expected) => Assert.Equal(expected, Judge(Filing("(b)", printed), sole: sole).Outcome);

    // ---- issuer status ----------------------------------------------------------------------------------

    private const string ReitText = "The Company has qualified, and expects to qualify in the current fiscal year, as a real estate investment trust";

    private static IssuerStatusStatement Says(IssuerStatus status, string wording, IssuerStatusBasis basis = IssuerStatusBasis.SelfDescription, string form = "10-K", int day = 1) =>
        new(status, basis, form, wording, Evidence("i-" + day, day));

    private static (bool? Pass, string Reason) Gate(params IssuerStatusStatement[] s) => IssuerStatusPolicy.Judge(IssuerStatusContract.Assess(s, Cutoff).Facts, Cutoff);

    [Fact]
    public void An_explicit_restricted_status_refuses_at_the_existing_gate()
    {
        Assert.Equal((false, "IssuerStatusUnsupportedReit"), Gate(Says(IssuerStatus.Reit, ReitText)));
        Assert.Equal((false, "IssuerStatusUnsupportedOther"), Gate(Says(IssuerStatus.Other, "As a bank holding company, we are subject to the supervision of the FRB")));
        Assert.Null(Gate().Pass);
    }

    [Theory]
    [InlineData(IssuerStatus.Reit, "We may elect to be taxed as a real estate investment trust", "10-K")]
    [InlineData(IssuerStatus.Reit, "Our tenant is a real estate investment trust", "10-K")]
    [InlineData(IssuerStatus.Reit, ReitText, "8-K")]
    [InlineData(IssuerStatus.Other, "City First Enterprises is a bank holding company", "10-K")]
    [InlineData(IssuerStatus.OperatingCompany, "We design and make switchgear", "10-K")]
    [InlineData(IssuerStatus.OperatingCompany, "We are an operating company", "10-K")]
    [InlineData(IssuerStatus.Fund, "We are a fund", "10-K")]
    public void Hedged_third_party_or_incomplete_wording_leaves_the_status_unknown(IssuerStatus status, string wording, string form) => Assert.Null(Gate(Says(status, wording, form: form)).Pass);

    [Fact]
    public void An_operating_company_must_also_exclude_every_restricted_status()
    {
        IssuerStatusStatement Not(IssuerStatus s, string what) => Says(s, "We are not a " + what, IssuerStatusBasis.ExplicitExclusion);
        IssuerStatusStatement[] all =
        [
            Says(IssuerStatus.OperatingCompany, "We are an operating company"), Not(IssuerStatus.Reit, "real estate investment trust"), Not(IssuerStatus.Fund, "registered investment company"),
            Not(IssuerStatus.BusinessDevelopmentCompany, "business development company"), Not(IssuerStatus.DepositaryVehicle, "depositary vehicle"), Not(IssuerStatus.Other, "bank holding company"),
        ];
        Assert.True(Gate(all).Pass);
        Assert.All(Enumerable.Range(0, all.Length), i => Assert.Null(Gate([.. all.Where((_, n) => n != i)]).Pass));
        Assert.Null(Gate([.. all[..5], Not(IssuerStatus.Other, "shell company")]).Pass);
        Assert.Equal((false, IssuerStatusPolicy.Contradictory), Gate([.. all, Says(IssuerStatus.Reit, ReitText)]));
        Assert.Equal((false, IssuerStatusPolicy.Contradictory), Gate(Says(IssuerStatus.Reit, ReitText), Not(IssuerStatus.Reit, "real estate investment trust")));
    }

    [Fact]
    public void A_withdrawn_election_is_unknown_and_never_an_operating_company()
    {
        var election = Says(IssuerStatus.BusinessDevelopmentCompany, "", IssuerStatusBasis.RegistrationRecord, "N-54A", 2);
        var withdrawal = Says(IssuerStatus.BusinessDevelopmentCompany, "", IssuerStatusBasis.RegistrationEnded, "N-54C", 3);
        Assert.Equal((false, "IssuerStatusUnsupportedBusinessDevelopmentCompany"), Gate(election));
        Assert.Null(Gate(election, withdrawal).Pass);
        Assert.Equal("RegistrationEndedStatusUnknown", IssuerStatusContract.Assess([election, withdrawal], Cutoff).Reason);

        // A later election counts again.
        Assert.False(Gate(election, withdrawal, election with { Evidence = Evidence("i-4", 4) }).Pass);

        // Evidence not yet held cannot decide an earlier question, and quarantined evidence never can.
        Assert.Empty(IssuerStatusContract.Assess([election], new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc)).Facts);
        Assert.Equal(SecEvidence.Untrusted, IssuerStatusContract.Assess([election with { Evidence = Evidence() with { Sha256 = EvidenceQuarantine.Digests.First() } }], Cutoff).Reason);
    }
}
