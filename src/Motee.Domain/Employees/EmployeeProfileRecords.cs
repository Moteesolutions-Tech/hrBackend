using Motee.Domain.Common;

namespace Motee.Domain.Employees;

// The record sets hanging off an employee's profile: what they have studied, what
// checks have been run on them, and how they prefer to be worked with.
//
// Rows rather than fields on the employee, because each is a list that grows and each
// carries its own dates. A degree awarded in 2012 and a DBS check expiring next March
// are not two columns, they are two records with different lifecycles — and the expiry
// is the whole reason the checks are tracked at all.

public enum QualificationKind
{
    Degree,
    Diploma,
    Certificate,
    ProfessionalMembership,
    Apprenticeship,
    SchoolLeaving,
    Other,
}

// Where the award came from. Self-declared until somebody has seen the certificate,
// which matters: a qualification nobody verified is a claim, and treating the two alike
// is how an unqualified hire passes an audit.
public enum QualificationVerification
{
    SelfDeclared,
    Verified,

    // Checked and found wanting. Kept rather than deleted so the finding survives.
    Rejected,
}

public class EmployeeQualification : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public QualificationKind Kind { get; set; } = QualificationKind.Degree;

    // "BSc Computer Science". The award, not the subject alone.
    public required string Title { get; set; }

    public string? Institution { get; set; }

    public string? FieldOfStudy { get; set; }

    public string? Grade { get; set; }

    // Nullable because somebody part-way through a course has no award date yet, and
    // refusing to record it would mean the profile cannot show what they are studying.
    public DateOnly? AwardedOn { get; set; }

    // Professional memberships lapse; degrees do not.
    public DateOnly? ExpiresOn { get; set; }

    public QualificationVerification Verification { get; set; } =
        QualificationVerification.SelfDeclared;

    public Guid? DocumentFileId { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum BackgroundCheckKind
{
    // UK Disclosure and Barring Service, at its three levels — the distinction matters
    // because only some roles may lawfully ask for the higher ones.
    DbsBasic,
    DbsStandard,
    DbsEnhanced,

    RightToWork,
    Reference,
    IdentityVerification,
    CreditCheck,

    // Nigerian equivalent of a police clearance.
    PoliceReport,

    MedicalScreening,
    QualificationCheck,
    Other,
}

public enum BackgroundCheckStatus
{
    // Asked for, nothing back yet.
    Requested,

    InProgress,

    // Came back with nothing to report.
    Cleared,

    // Came back with something on it. Not a decision about the person — that is a
    // conversation — but the check itself is concluded.
    Flagged,

    Expired,

    // Abandoned: the role changed, or the person withdrew.
    Withdrawn,
}

public class EmployeeBackgroundCheck : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public BackgroundCheckKind Kind { get; set; } = BackgroundCheckKind.RightToWork;

    // The certificate or case number, which is what anybody chasing it quotes.
    public string? Reference { get; set; }

    public string? Provider { get; set; }

    public DateOnly? RequestedOn { get; set; }

    public DateOnly? IssuedOn { get; set; }

    // The date the thing stops being evidence. A right-to-work check on a visa expires
    // with the visa, and an expired check is a compliance exposure rather than a
    // historical note — which is why the sweep below exists.
    public DateOnly? ExpiresOn { get; set; }

    public BackgroundCheckStatus Status { get; set; } = BackgroundCheckStatus.Requested;

    public Guid? DocumentFileId { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// How somebody prefers to be contacted and worked with. One row per employee.
//
// Separate from the employee record because these are theirs to change: self-service
// writes here without touching anything HR owns, so a preference edit needs no
// approval and cannot alter a name, a salary or a start date.
public class EmployeePreferences : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    // BCP 47, as the browser sends it: "en-GB", "en-NG".
    public string? Language { get; set; }

    // IANA, like the tenant's own.
    public string? TimeZoneId { get; set; }

    public bool EmailNotifications { get; set; } = true;

    public bool SmsNotifications { get; set; }

    public bool PushNotifications { get; set; } = true;

    // Opt-in rather than opt-out. Having a birthday read out is a preference, and
    // defaulting it on means publishing something nobody agreed to publish.
    public bool ShareBirthday { get; set; }

    public bool ShareWorkAnniversary { get; set; }

    // How they want to be addressed, where it differs from their recorded name.
    public string? Pronouns { get; set; }

    public string? DietaryRequirements { get; set; }

    public string? AccessibilityNeeds { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class ProfileRecords
{
    // Whether a dated record has lapsed as at a day.
    //
    // No expiry means it does not lapse, which is not the same as "expired long ago" —
    // reading a null expiry as the minimum date would mark every degree on file as out
    // of date.
    public static bool HasExpired(DateOnly? expiresOn, DateOnly asOf) =>
        expiresOn is DateOnly expiry && expiry < asOf;

    // Inside the window where somebody should be chasing it, and not already gone.
    public static bool ExpiresSoon(DateOnly? expiresOn, DateOnly asOf, int withinDays) =>
        expiresOn is DateOnly expiry
        && expiry >= asOf
        && expiry.DayNumber - asOf.DayNumber <= withinDays;

    // The status a check should read as at a day.
    //
    // Expiry is derived rather than stored: a check that was Cleared in March and
    // expired in June is expired today, and nothing in the product will go back and
    // rewrite the row. Storing it is how a compliance screen comes to show a green tick
    // against a lapsed visa.
    public static BackgroundCheckStatus StatusOn(
        BackgroundCheckStatus stored,
        DateOnly? expiresOn,
        DateOnly asOf)
    {
        // Only a concluded check can lapse. One still in progress has not expired, it is
        // late — a different problem with a different owner.
        if (stored is not (BackgroundCheckStatus.Cleared or BackgroundCheckStatus.Flagged))
        {
            return stored;
        }

        return HasExpired(expiresOn, asOf) ? BackgroundCheckStatus.Expired : stored;
    }

    // Whether a qualification claim has actually been checked.
    public static bool CountsAsEvidence(QualificationVerification verification) =>
        verification == QualificationVerification.Verified;
}

// How well somebody speaks a language.
//
// Deliberately not a number. A five-point scale reads as a score and invites
// comparison between people, which is not what the profile is for: a manager
// staffing a Lagos call line wants to know who can hold a conversation in
// Yoruba, not who ranks highest at it.
public enum LanguageProficiency
{
    Native,
    Fluent,
    Professional,
    Conversational,
    Basic,
}

// A language somebody speaks.
//
// Distinct from EmployeePreferences.Language, which is the language the app is
// shown in — one is a fact about the person, the other a setting on their
// account, and conflating them would mean changing your interface language
// claimed you had learnt one.
public class EmployeeLanguage : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    // Free text rather than a code list. ISO 639 has no entry for "Pidgin",
    // which a Nigerian workforce records constantly, and a list that refuses it
    // would be worked around in the proficiency field.
    public required string Language { get; set; }

    public LanguageProficiency Proficiency { get; set; } = LanguageProficiency.Conversational;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// When somebody wants their next move to happen.
public enum AspirationTimeframe
{
    WithinAYear,
    OneToTwoYears,
    TwoToThreeYears,
    ThreeToFiveYears,
}

// How far somebody is willing to move for it.
public enum AspirationMobility
{
    OpenToRelocation,
    CurrentLocationOnly,
    RemoteOrHybridOnly,
}

// Where somebody wants to get to, in their own words.
//
// Written by the employee rather than about them, which is what separates this
// from a performance record: a manager's view of somebody's potential belongs
// in a review, and putting both in one table would make it impossible to say
// which of the two a line came from.
public class EmployeeCareerAspiration : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public required string Aspiration { get; set; }

    // The job they are aiming at, where they can name one. Free text: it is
    // often a role the company does not have yet, which is the useful case.
    public string? TargetRole { get; set; }

    public AspirationTimeframe Timeframe { get; set; } = AspirationTimeframe.OneToTwoYears;

    public AspirationMobility Mobility { get; set; } = AspirationMobility.CurrentLocationOnly;

    // What they think they need to get there. The half a development plan is
    // built from, and the half nobody else can write for them.
    public string? DevelopmentNeeds { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
