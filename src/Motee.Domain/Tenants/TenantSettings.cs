using Motee.Domain.Leave;

namespace Motee.Domain.Tenants;

// Defaults mirror the wizard's DEFAULT_COMPANY_SETUP, so a tenant that skips a step
// lands on the same values the form would have shown.
public sealed record TenantSettings
{
    public string ManagerTitle { get; init; } = "Line Manager";

    public string DepartmentLabel { get; init; } = "Department";

    public StructureType StructureType { get; init; } = StructureType.Hierarchical;

    // Which parts of the product this company has switched on, as
    // FeatureCatalogue ids. Written by the onboarding wizard's module picker
    // and by the settings panel, and — since the features work went in — read
    // by the permission check, so switching one off actually closes its
    // endpoints. Before that nothing read this at all.
    public IReadOnlyList<string> EnabledModules { get; init; } = [];

    // Enabled but kept out of the sidebar. Presentation, never a gate: a
    // feature can be switched on and tucked away, but one that is switched off
    // is always hidden, or the sidebar offers a link to endpoints that refuse.
    public IReadOnlyList<string> HiddenModules { get; init; } = [];

    // What this company requires of a password, and how long a session lasts.
    //
    // Per tenant rather than per deployment, which is what the security screen
    // has always implied. Identity's options are configured once at start-up for
    // the whole process, so the policy is applied by a validator that reads
    // this instead.
    public Settings.PasswordPolicy PasswordPolicy { get; init; } = new();

    // The registered name, where it differs from what the company trades as.
    // "Acme Technologies Limited" on the certificate, "Acme" everywhere else —
    // and the verification is against the registered one.
    public string? LegalName { get; init; }

    // The registered office, which is a different question from where people work.
    //
    // The profile screen's address is assembled from the branch marked Headquarters
    // and stays that way — one site, typed once, and a company address entered
    // separately would disagree with it. But a company with no branches yet has no
    // address at all, and in the UK a registered office is routinely the
    // accountant's, never a site the company occupies. That is what goes on a
    // contract, a payslip and an invoice, and it belongs on the company.
    //
    // One field rather than lines, city and region: it is printed as written and
    // never filtered or grouped by, so structure here would buy nothing.
    public string? RegisteredAddress { get; init; }

    public string? Website { get; init; }

    public string? ContactPhone { get; init; }

    // Where staff and candidates write in, as distinct from BillingEmail, which
    // is where invoices go. The company profile screen asks for one contact
    // address and the two are not the same thing.
    public string? SupportEmail { get; init; }

    // The company's own clock, as an IANA zone — "Africa/Lagos", "Europe/London".
    //
    // Attendance needs it and nothing else does yet. A punch belongs to a calendar
    // day, and which day that is only has an answer somewhere: at 00:30 in Lagos it is
    // already tomorrow, while UTC still says today. Deciding in UTC would file the
    // first half-hour of every night shift under the wrong date, and nothing about the
    // row would look wrong afterwards.
    //
    // Defaulted from the country at registration rather than left empty, because an
    // absent zone has no safe fallback — UTC is a guess that is wrong for one of the
    // two countries we serve, and silently.
    public string TimeZoneId { get; init; } = "Africa/Lagos";

    // When the company's leave year turns over, as a month and day rather than a date —
    // "1 April" means every April, not one specific one.
    //
    // Not always January. UK companies commonly run April to March to line up with the
    // tax year. Getting it wrong does not fail loudly: it files leave under the wrong
    // year, and the balance is quietly wrong with nothing to point at.
    public int LeaveYearStartMonth { get; init; } = 1;

    public int LeaveYearStartDay { get; init; } = 1;

    // The share of a department that has to stay at work, used to warn when approving a
    // request would leave too few people in.
    //
    // A warning and never a refusal: a department of three cannot keep three quarters of
    // itself at work while anybody is off, and that is a fact about small teams rather
    // than a reason to refuse their leave.
    //
    // The default is the figure the browser had hardcoded, so no company's warnings move
    // on the day this becomes settable.
    public decimal MinimumAtWorkRatio { get; init; } = LeaveCoverage.DefaultMinimumAtWorkRatio;

    // Which leavers have to hand over before they go.
    //
    // The browser decided this from words in the job title, against a regular expression
    // nobody could see or change. Read when an exit starts and stored on that exit, so
    // editing the rule governs the exits opened afterwards rather than reaching back into
    // one whose last day is Friday.
    public Offboarding.HandoverPolicy HandoverPolicy { get; init; } = new();
}
