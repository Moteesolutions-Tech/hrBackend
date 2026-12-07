using Motee.Domain.Notifications;

namespace Motee.Tests.Unit;

// The recipient tokens a leave or sickness scheme stores.
//
// Both scheme builders offer a role picker — "Select the role, or roles, that you
// want to be notified when the employee is reported sick" — and save what was
// picked as a list of strings: line_manager, hr_contact, payroll, and so on. Four
// such lists exist across the two scheme types. All four were stored, returned on
// a read, and read by nothing at all.
//
// This is the translation step, and it is a catalogue rather than a switch
// statement in a service because the two vocabularies do not match. The frontend's
// list grew from its demo data and names nine roles for sickness and seven for
// leave; the backend has nine access-level templates and two of the tokens
// describe a person rather than a role. Declaring the mapping in one place means
// there is one answer to "who does hr_contact mean", and a token nobody has
// mapped resolves to nobody rather than to whoever the nearest match seemed to be.
public class NotifyAudienceTests
{
    // ── the two tokens that mean a person, not a role ──────────────────────

    [Fact]
    public void TheManagerTokenMeansTheirOwnManager()
    {
        // Not everybody holding the Line Manager access level, which is the
        // reading that would send one person's absence to every manager in the
        // company.
        Assert.Equal([NotifyParty.LineManager], NotifyAudience.Of(["line_manager"]));
    }

    [Fact]
    public void TheEmployeeTokenMeansTheSubject()
    {
        Assert.Equal([NotifyParty.Subject], NotifyAudience.Of(["employee"]));
    }

    // ── the role tokens ────────────────────────────────────────────────────

    [Theory]
    [InlineData("hr_contact", NotifyParty.HrManagers)]
    [InlineData("hr_admin", NotifyParty.HrAdmins)]
    [InlineData("payroll", NotifyParty.Payroll)]
    [InlineData("approver", NotifyParty.Approvers)]
    [InlineData("relief", NotifyParty.Relief)]
    public void EachRoleTokenNamesItsHolders(string token, NotifyParty expected)
    {
        Assert.Equal([expected], NotifyAudience.Of([token]));
    }

    // "Administrator" is the one token that reaches past the access levels. The
    // account owner holds no level at all since the owner separation, and is
    // exactly who a company means by it.
    [Fact]
    public void TheAdministratorTokenIncludesTheOwner()
    {
        IReadOnlySet<NotifyParty> parties = NotifyAudience.Of(["administrator"]);

        Assert.Contains(NotifyParty.Owner, parties);
        Assert.Contains(NotifyParty.HrAdmins, parties);
    }

    // The backend models no such level — it is a variant of HR Admin in the
    // frontend's demo data, distinguished by what it can see rather than by who
    // holds it. Resolving it to the HR admins over-notifies by exactly the
    // people who would hear anyway under hr_admin, which is the harmless
    // direction to be imprecise in.
    [Fact]
    public void TheHrAdminWithoutPayrollTokenFallsBackToTheHrAdmins()
    {
        Assert.Equal([NotifyParty.HrAdmins], NotifyAudience.Of(["hr_admin_no_payroll"]));
    }

    // ── tokens with nobody behind them ─────────────────────────────────────

    // An occupational health clinician is not a user of this product. The health
    // module says so structurally: OhNextAction names the owner of a waiting
    // stage in words rather than as a person, "because at some stages it is the
    // clinician, who is not in this system at all".
    //
    // So this resolves to nobody, deliberately. Mapping it to HR would send
    // somebody's sickness absence to a group the company did not pick.
    [Fact]
    public void TheOccupationalHealthTokenReachesNobody()
    {
        Assert.Empty(NotifyAudience.Of(["oh_provider"]));
    }

    [Fact]
    public void AnUnknownTokenIsIgnoredRatherThanGuessedAt()
    {
        Assert.Empty(NotifyAudience.Of(["chief_vibes_officer"]));

        // And it does not take the recognised ones down with it.
        Assert.Equal(
            [NotifyParty.Subject],
            NotifyAudience.Of(["chief_vibes_officer", "employee"]));
    }

    [Fact]
    public void AnEmptyListReachesNobody()
    {
        Assert.Empty(NotifyAudience.Of([]));
    }

    // ── shape ──────────────────────────────────────────────────────────────

    [Fact]
    public void TheSameTokenTwiceIsOnePartyAndTokensCombine()
    {
        Assert.Equal([NotifyParty.Subject], NotifyAudience.Of(["employee", "employee"]));

        Assert.Equal(
            [NotifyParty.Subject, NotifyParty.LineManager],
            NotifyAudience.Of(["employee", "line_manager"]));
    }

    // Stored by the client, so the casing and the spacing are not ours to rely
    // on. A scheme saved with "Line_Manager" means the same thing.
    [Fact]
    public void TokensAreReadLooselyBecauseAClientWroteThem()
    {
        Assert.Equal([NotifyParty.LineManager], NotifyAudience.Of([" Line_Manager "]));
    }

    [Fact]
    public void EveryTokenBothSchemeBuildersOfferIsAccountedFor()
    {
        // The frontend's NOTIFY_ROLES and LEAVE_NOTIFY_ROLES in full. Listed here
        // so that a token added to either picker fails this test rather than
        // silently notifying nobody — which is how all four of these lists came
        // to be dead in the first place.
        string[] offered =
        [
            "line_manager", "hr_contact", "hr_admin", "hr_admin_no_payroll",
            "payroll", "approver", "administrator", "employee", "oh_provider",
            "relief",
        ];

        foreach (string token in offered)
        {
            Assert.True(
                NotifyAudience.IsKnown(token),
                $"The scheme builders offer '{token}' and nothing maps it.");
        }
    }
}
