using Motee.Domain.Authorization;
using Motee.Domain.Employees;

namespace Motee.Application.Employees;

// The record sets on an employee's profile: qualifications, background checks,
// preferences, guarantors, and the dated timeline composed from all of it.
//
// One service for five screens because they share one rule that matters more than any
// of them: every read and write is narrowed to the viewer's reach. SelfServicePolicy
// grants every signed-in employee View on organization.employees at Self scope, so the
// permission attribute admits everybody and the narrowing has to happen here.
//
// Null means "not yours to see" and "does not exist" alike — telling somebody an id is
// real but none of their business is itself a fact about the directory.
public interface IEmployeeProfileRecordService
{
    Task<IReadOnlyList<QualificationDto>?> QualificationsAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordResult<QualificationDto>> SaveQualificationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        QualificationRequest request,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordOutcome> RemoveQualificationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default);

    // ── languages ───────────────────────────────────────────────────────────
    //
    // A language somebody speaks, not the one the app is shown in — that is a
    // preference on their account and lives with the other preferences.

    Task<IReadOnlyList<LanguageDto>?> LanguagesAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordResult<LanguageDto>> SaveLanguageAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        LanguageRequest request,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordOutcome> RemoveLanguageAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default);

    // ── career aspirations ──────────────────────────────────────────────────
    //
    // Written by the employee about themselves. The same reach as everything
    // else here, which is what lets one route serve both My Profile and the
    // manager reading it.

    Task<IReadOnlyList<CareerAspirationDto>?> CareerAspirationsAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordResult<CareerAspirationDto>> SaveCareerAspirationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        CareerAspirationRequest request,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordOutcome> RemoveCareerAspirationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BackgroundCheckDto>?> BackgroundChecksAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordResult<BackgroundCheckDto>> SaveBackgroundCheckAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        BackgroundCheckRequest request,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordOutcome> RemoveBackgroundCheckAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default);

    // Never null for a reachable employee: somebody who has never opened the screen has
    // defaults rather than nothing, and an empty response would make the form render
    // blank instead of showing what currently applies.
    Task<PreferencesDto?> PreferencesAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<ProfileRecordResult<PreferencesDto>> SavePreferencesAsync(
        Viewer viewer,
        Guid employeeId,
        PreferencesRequest request,
        CancellationToken cancellationToken = default);

    // Replaced wholesale rather than edited one at a time: there are at most two, their
    // ID documents are filed against the positions, and a partial update is how a
    // guarantor's name comes to sit against somebody else's passport.
    Task<ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>> SaveGuarantorsAsync(
        Viewer viewer,
        Guid employeeId,
        IReadOnlyList<GuarantorRecordRequest> guarantors,
        CancellationToken cancellationToken = default);

    // Composed from records that already exist rather than stored. A stored timeline is
    // a second copy of the truth that goes stale the first time anybody corrects a date.
    Task<IReadOnlyList<TimelineEntryDto>?> TimelineAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);
}

public enum ProfileRecordOutcome
{
    Succeeded,

    // The employee does not exist, or is out of the viewer's reach. Deliberately one
    // outcome for both.
    NotFound,

    // The record exists but belongs to another employee. Refused rather than moved: an
    // id arriving under the wrong employee is a bug in the caller, and quietly
    // reassigning somebody's DBS check would be worse than failing.
    WrongEmployee,

    TitleRequired,

    // An expiry before the award or issue date, which describes nothing real.
    DatesOutOfOrder,

    // More than two guarantors, or two at the same position.
    TooManyGuarantors,
    DuplicatePosition,

    GuarantorNameRequired,
}

public sealed record ProfileRecordResult<T>
{
    public required ProfileRecordOutcome Outcome { get; init; }

    public T? Record { get; init; }

    public bool Succeeded => Outcome == ProfileRecordOutcome.Succeeded;

    public static ProfileRecordResult<T> Failed(ProfileRecordOutcome outcome) =>
        new() { Outcome = outcome };

    public static ProfileRecordResult<T> Ok(T record) =>
        new() { Outcome = ProfileRecordOutcome.Succeeded, Record = record };
}

public sealed record QualificationRequest
{
    public QualificationKind Kind { get; init; } = QualificationKind.Degree;

    public required string Title { get; init; }

    public string? Institution { get; init; }

    public string? FieldOfStudy { get; init; }

    public string? Grade { get; init; }

    public DateOnly? AwardedOn { get; init; }

    public DateOnly? ExpiresOn { get; init; }

    public QualificationVerification Verification { get; init; } =
        QualificationVerification.SelfDeclared;

    public Guid? DocumentFileId { get; init; }

    public string? Notes { get; init; }
}

public sealed record QualificationDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required QualificationKind Kind { get; init; }

    public required string Title { get; init; }

    public string? Institution { get; init; }

    public string? FieldOfStudy { get; init; }

    public string? Grade { get; init; }

    public DateOnly? AwardedOn { get; init; }

    public DateOnly? ExpiresOn { get; init; }

    public required QualificationVerification Verification { get; init; }

    // Derived from the expiry and today, not stored: nothing in the product goes back
    // and rewrites a row when a date passes.
    public required bool Expired { get; init; }

    public required bool ExpiringSoon { get; init; }

    public Guid? DocumentFileId { get; init; }

    public string? Notes { get; init; }
}

public sealed record BackgroundCheckRequest
{
    public BackgroundCheckKind Kind { get; init; } = BackgroundCheckKind.RightToWork;

    public string? Reference { get; init; }

    public string? Provider { get; init; }

    public DateOnly? RequestedOn { get; init; }

    public DateOnly? IssuedOn { get; init; }

    public DateOnly? ExpiresOn { get; init; }

    public BackgroundCheckStatus Status { get; init; } = BackgroundCheckStatus.Requested;

    public Guid? DocumentFileId { get; init; }

    public string? Notes { get; init; }
}

public sealed record BackgroundCheckDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required BackgroundCheckKind Kind { get; init; }

    public string? Reference { get; init; }

    public string? Provider { get; init; }

    public DateOnly? RequestedOn { get; init; }

    public DateOnly? IssuedOn { get; init; }

    public DateOnly? ExpiresOn { get; init; }

    // What a screen should show: the stored status unless the expiry has passed, in
    // which case it reads Expired however it was left. A green tick against a lapsed
    // visa is the defect this prevents.
    public required BackgroundCheckStatus Status { get; init; }

    // What was actually written, so an edit form does not silently turn Cleared into
    // Expired the moment somebody saves it.
    public required BackgroundCheckStatus StoredStatus { get; init; }

    public required bool ExpiringSoon { get; init; }

    public Guid? DocumentFileId { get; init; }

    public string? Notes { get; init; }
}

public sealed record PreferencesRequest
{
    public string? Language { get; init; }

    public string? TimeZoneId { get; init; }

    public bool EmailNotifications { get; init; } = true;

    public bool SmsNotifications { get; init; }

    public bool PushNotifications { get; init; } = true;

    public bool ShareBirthday { get; init; }

    public bool ShareWorkAnniversary { get; init; }

    public string? Pronouns { get; init; }

    public string? DietaryRequirements { get; init; }

    public string? AccessibilityNeeds { get; init; }
}

public sealed record PreferencesDto
{
    public required Guid EmployeeId { get; init; }

    public string? Language { get; init; }

    public string? TimeZoneId { get; init; }

    public required bool EmailNotifications { get; init; }

    public required bool SmsNotifications { get; init; }

    public required bool PushNotifications { get; init; }

    public required bool ShareBirthday { get; init; }

    public required bool ShareWorkAnniversary { get; init; }

    public string? Pronouns { get; init; }

    public string? DietaryRequirements { get; init; }

    public string? AccessibilityNeeds { get; init; }

    // Whether anybody has actually set these, so the screen can say "defaults" rather
    // than implying somebody chose them.
    public required bool Saved { get; init; }
}

public sealed record GuarantorRecordRequest
{
    // 1 or 2. Ordered because their ID documents are filed against the same numbers.
    public required int Position { get; init; }

    public required string Name { get; init; }

    public required string Relationship { get; init; }

    public string? Occupation { get; init; }

    public string? Address { get; init; }

    public string? Phone { get; init; }
}

public sealed record GuarantorRecordDto
{
    public required Guid Id { get; init; }

    public required int Position { get; init; }

    public required string Name { get; init; }

    public required string Relationship { get; init; }

    public string? Occupation { get; init; }

    public string? Address { get; init; }

    public string? Phone { get; init; }
}

// What the timeline is made of. A declared catalogue rather than free text, so the
// client can colour and filter without parsing a sentence.
public enum TimelineEventKind
{
    Joined,
    Left,
    ContractStarted,
    ContractEnded,
    JobChanged,
    PerformanceReview,
    Leave,
    SicknessAbsence,
    Qualification,
    BackgroundCheck,
    Onboarding,
    Offboarding,
    Training,
}

public sealed record TimelineEntryDto
{
    public required DateOnly On { get; init; }

    public required TimelineEventKind Kind { get; init; }

    public required string Title { get; init; }

    // One line of context, and deliberately never a medical detail: a timeline is read
    // by managers, and "Sickness absence" is what every other screen shows on purpose.
    public string? Detail { get; init; }

    // The record behind the entry, so a client can link to it.
    public Guid? SubjectId { get; init; }
}


public sealed record LanguageRequest
{
    public required string Language { get; init; }

    public LanguageProficiency Proficiency { get; init; } = LanguageProficiency.Conversational;
}

public sealed record LanguageDto
{
    public required Guid Id { get; init; }

    public required string Language { get; init; }

    public required LanguageProficiency Proficiency { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record CareerAspirationRequest
{
    public required string Aspiration { get; init; }

    public string? TargetRole { get; init; }

    public AspirationTimeframe Timeframe { get; init; } = AspirationTimeframe.OneToTwoYears;

    public AspirationMobility Mobility { get; init; } = AspirationMobility.CurrentLocationOnly;

    public string? DevelopmentNeeds { get; init; }
}

public sealed record CareerAspirationDto
{
    public required Guid Id { get; init; }

    public required string Aspiration { get; init; }

    public string? TargetRole { get; init; }

    public required AspirationTimeframe Timeframe { get; init; }

    public required AspirationMobility Mobility { get; init; }

    public string? DevelopmentNeeds { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}
