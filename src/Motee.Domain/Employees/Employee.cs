using Motee.Domain.Common;
using Motee.Domain.Organisation;

namespace Motee.Domain.Employees;

public class Employee : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // The tenant's own identifier for this person, unique within the tenant. Distinct
    // from Id, which is ours.
    public string? EmployeeNumber { get; set; }

    public required string FirstName { get; set; }

    public string? MiddleName { get; set; }

    public required string LastName { get; set; }

    public string? Title { get; set; }

    // What they go by, when it differs from their legal first name.
    public string? PreferredName { get; set; }

    public string? MaidenName { get; set; }

    // Stored rather than derived. Three names give "JMD", and someone who signs
    // "A.O." is not going to accept what a substring would produce.
    public string? Initials { get; set; }

    // The stored file, not a URL. A URL would be stale the moment storage moves, and
    // a signed one expires — so the link is minted when the record is read.
    public Guid? AvatarFileId { get; set; }

    public required string Email { get; set; }

    public string? Phone { get; set; }

    public string? JobTitle { get; set; }

    public Guid? DepartmentId { get; set; }

    // Where they physically work. A separate axis from the department: Engineering spans
    // every office, and "everyone at the Lagos site" is a question neither department nor
    // business unit can answer.
    //
    // Nullable because branches arrived after the first employees did, and a company that
    // has not set any up must not find its directory broken.
    public Guid? BranchId { get; set; }

    // A fixed taxonomy rather than a reference — see EmploymentType. Null until the
    // Employment step is filled in; the create endpoint requires it.
    public EmploymentType? EmploymentType { get; set; }

    // Self-referencing: this is the org hierarchy that PermissionScope.Team narrows
    // against, and that approval routing walks to resolve LINE_MANAGER.
    //
    // The solid line — the functional manager, who owns the person. Everything that asks
    // "who manages them" means this one.
    public Guid? ManagerId { get; set; }

    // The dotted line: a project manager who owns the work rather than the person.
    //
    // Only meaningful in a matrix structure, and only accepted there — a company that has
    // not said it runs a matrix cannot set one, or the field becomes a second manager
    // nobody agreed to and nothing reads consistently.
    //
    // Deliberately does not affect approvals or record access. LINE_MANAGER keeps
    // resolving the solid line, because a project manager approving somebody's leave is
    // the functional manager's call; and DirectReports keeps meaning ManagerId, because a
    // working relationship is not grounds to read somebody's HR record. Both would be
    // real changes to who can do what, arriving as a side effect of a structure setting.
    public Guid? DottedLineManagerId { get; set; }

    // The hours this person is contracted to. Null means they follow the company's
    // default schedule, which is how nearly everybody is recorded — a four-day week or
    // a night shift is the exception worth writing down, and writing the standard
    // pattern onto eight hundred rows would make changing the office hours a migration.
    //
    // Resolved rather than read directly: attendance always asks for the effective
    // schedule, which is this one or the default.
    public Guid? WorkScheduleId { get; set; }

    // Which post on the establishment they hold.
    //
    // Explicit rather than matched on JobTitle, which is free text: "Backend
    // Engineer" and "Backend engineer" would be two posts, and renaming a
    // post would silently empty it. Null means nobody has placed them, which
    // is a visible gap rather than a guess.
    public Guid? PositionId { get; set; }

    public EmployeeStatus Status { get; set; } = EmployeeStatus.Pending;

    // What they were before the record went into the bin, so Restore puts them back
    // there rather than somewhere chosen by whichever button was pressed.
    //
    // The Deleted tab is the one place the lifecycle lets a record leave from freely —
    // it has to, or a mistaken delete would be permanent. That made it the way around
    // every other rule: a leaver deleted and restored came back Active, which is the
    // rehire the lifecycle refuses to do in one step, and their account reopened with
    // them. Restoring to the recorded status closes that, and the guard in
    // ChangeStatusAsync measures any other move out of the bin from here instead.
    //
    // Null on records deleted before this was written down. Nothing can recover what
    // they were, so Restore puts those back as Pending: harmless, visibly unfinished,
    // and a status somebody can move on from.
    public EmployeeStatus? StatusBeforeDeletion { get; set; }

    public DateOnly? StartDate { get; set; }

    public DateOnly? DateOfLeaving { get; set; }

    public DateOnly? DateOfBirth { get; set; }

    public string? Gender { get; set; }

    public string? Nationality { get; set; }

    public string? MaritalStatus { get; set; }

    public string? Ethnicity { get; set; }

    public string? Address { get; set; }

    public string? State { get; set; }

    // Free text like Nationality — people write "Nigeria", "NG" or "Republic of
    // Ireland", and none of it drives behaviour. The tenant's CountryCode is the one
    // that governs jurisdiction.
    public string? CountryOfEmployment { get; set; }

    public string? WorkLocation { get; set; }

    public WorkMode? WorkMode { get; set; }

    public string? Grade { get; set; }

    // What they were hired on, from the offer they accepted.
    //
    // Two plain columns, not a pay record. Payroll is a later phase and will
    // want effective dates, revisions and a history; this is the one figure
    // that exists before any of that, and it exists whether or not payroll ever
    // reads it. Without it the agreed salary lives only on a candidate offer
    // nobody opens again, and HR retypes it into whatever comes next.
    //
    // Deliberately not maintained afterwards: this is the opening figure, not
    // current pay. A raise does not belong here, and a column that sometimes
    // means "starting" and sometimes "current" answers neither question.
    public decimal? StartingSalary { get; set; }

    public string? StartingSalaryCurrency { get; set; }

    // The address the company issued them, where it issues one before day one.
    //
    // Never the address they sign in with. Email is the one they applied and
    // were invited with, and it is the only one that has been proved to reach
    // them — overwriting it with a mailbox that does not exist until their
    // first morning would send the invitation nowhere. This is recorded so a
    // directory and a handover can show it; nothing authenticates against it.
    public string? WorkEmail { get; set; }

    // The address that outlives the job. Email is whatever they were invited with -
    // for an imported person that is usually the company mailbox, which is closed on
    // their last day, so a P45, a reference or a pension letter has nowhere to go.
    // Kept apart from Email for the same reason WorkEmail is: nothing signs in with it.
    public string? PersonalEmail { get; set; }

    // Exactly one per employee and always read with them, so columns rather than a
    // table. The form requires all three.
    public string? EmergencyContactName { get; set; }

    public string? EmergencyContactRelationship { get; set; }

    public string? EmergencyContactPhone { get; set; }

    public string? EmergencyContactEmail { get; set; }

    public OnboardingMethod OnboardingMethod { get; set; } = OnboardingMethod.Manual;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string FullName => string.IsNullOrWhiteSpace(MiddleName)
        ? $"{FirstName} {LastName}"
        : $"{FirstName} {MiddleName} {LastName}";
}
