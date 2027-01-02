using Motee.Application.Assets;
using Motee.Application.Common;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;

namespace Motee.Application.Employees;

public interface IEmployeeService
{
    // The caller's scope narrows the rows: All returns the tenant, Department their
    // department, Team their direct reports, Self only themselves.
    Task<PagedResult<EmployeeListItemDto>> ListAsync(
        EmployeeQuery query,
        CancellationToken cancellationToken = default);

    // Same filters and the same scope narrowing, without paging: an export covers
    // what the user is looking at, not the page they happen to be on.
    Task<IReadOnlyList<EmployeeListItemDto>> ExportAsync(
        EmployeeQuery query,
        CancellationToken cancellationToken = default);

    // Counts behind the stat cards and the tab strip. Same filters and the same scope
    // narrowing as the list, so a card and the rows it drills into agree. Status is
    // ignored — it is what is being counted.
    Task<EmployeeStatsDto> StatsAsync(
        EmployeeQuery query,
        CancellationToken cancellationToken = default);

    // The staff directory, for everybody signed in. No Viewer and no scope: this is the
    // one read of the register that is deliberately company-wide, and what makes that
    // safe is the shape of what comes back rather than who asked.
    //
    // organization.employees sits on the self-service floor at Self scope, so an
    // ordinary employee's /employees returns themselves and nobody else. That is right
    // for the register — salaries, statuses, medical flags and account state are behind
    // it — and wrong for the thing a company needs every day: finding a colleague, or
    // naming cover on an approval. Widening the register to fix the directory would hand
    // every employee the whole personnel file. This route is the narrow alternative.
    //
    // Only people in post, because a directory is who works here now.
    Task<PagedResult<DirectoryEntryDto>> DirectoryAsync(
        DirectoryQuery query,
        CancellationToken cancellationToken = default);

    Task<EmployeeDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    // Whether this caller's grant reaches this one employee.
    //
    // For the by-id writes. The reads narrow by filtering the list this caller may
    // see, which works because they only ever touch the living — but Restore is only
    // ever called on a deleted record, and Delete on one about to be, so a check built
    // from the list of the living would refuse exactly the rows those two exist for.
    // This asks the question directly instead, archived rows included.
    //
    // It was missing, and every write by id was therefore unscoped: a Line Manager
    // granted Edit over their direct reports could PUT any employee in the company by
    // putting their id in the URL — a job title, a department, a manager, a status, or
    // the record itself. The permission said they may edit an employee; nothing said
    // which one.
    Task<bool> ReachesAsync(Guid id, Viewer viewer, CancellationToken cancellationToken = default);

    // Health data, so it is never part of the employee record. The endpoint that
    // exposes it sits behind employee.medical, which only SuperAdmin and HrAdmin hold.
    Task<MedicalDto?> GetMedicalAsync(Guid employeeId, CancellationToken cancellationToken = default);

    // Can this company still take somebody on without saying who they report to?
    //
    // It cannot, once anybody is in post: a manager is what every seeded approval chain
    // starts from — leave, expenses, the joiner's own pack review — so an employee
    // created without one needs the owner to stand in for all of it, and the owner
    // standing in for two hundred people is not a reporting line, it is a company with
    // no structure.
    //
    // In post, not merely on the books: a company whose other records are all future
    // hires has nobody who could manage anybody yet. The first joiners are the allowed
    // exception, and the owner stands in for them until somebody is recorded.
    //
    // Asked by the three routes a person is entered through — POST /employees, POST
    // /employees/invite and POST /employees/import — rather than inside CreateAsync.
    // It is a rule about what a form or a spreadsheet row may leave blank, and inside
    // the service it would also refuse the paths that read the manager from somewhere
    // else: a hired candidate takes theirs from the vacancy, and refusing the
    // conversion at the last step helps nobody.
    Task<bool> NeedsManagerAsync(CancellationToken cancellationToken = default);

    // How this person got here is the endpoint's fact, not the caller's. Accepting it
    // in the request let a client claim to be the invite route and corrupt the one
    // field that tells the three onboarding paths apart.
    Task<EmployeeResult> CreateAsync(
        EmployeeRequest request,
        OnboardingMethod via = OnboardingMethod.Manual,
        CancellationToken cancellationToken = default);

    Task<EmployeeResult> UpdateAsync(Guid id, EmployeeRequest request, CancellationToken cancellationToken = default);

    // Self-onboarding. Writes only what the person may say about themselves and
    // leaves every employment decision alone, so the same record cannot be used to
    // move someone into another department. Staged without saving — the caller owns
    // the transaction that also creates their account.
    Task StageSelfProfileAsync(
        Guid employeeId,
        SelfProfileRequest profile,
        CancellationToken cancellationToken = default);

    // Behind the row actions — Deactivate, Start Offboarding, Delete, Restore. A
    // separate call from Update so a status change is an intent, not a side effect
    // of saving a form.
    Task<EmployeeResult> ChangeStatusAsync(
        Guid id,
        EmployeeStatus status,
        CancellationToken cancellationToken = default);

    // Takes no status on purpose. What a deleted record should become is recorded on the
    // record, not chosen by the caller — see Employee.StatusBeforeDeletion.
    Task<EmployeeResult> RestoreAsync(Guid id, CancellationToken cancellationToken = default);

    // The profile photo, set by HR for somebody else.
    //
    // Apart from Update, because a photo arrives as an upload rather than as a field on
    // the form: the bytes go to POST /files with purpose employeeAvatar, and this records
    // which file is the photo. Until it existed, Employee.AvatarFileId was written in one
    // place only — a joiner completing their own profile — so changing a photo afterwards
    // stored the file and went on showing the old picture.
    //
    // Straight away rather than through an approval, which is the distinction the product
    // draws: HR holds the permission to edit that employee, so there is nobody for the
    // change to be approved by. An employee changing their own photo raises a change
    // request and it applies when somebody approves it.
    Task<EmployeeResult> SetAvatarAsync(
        Guid id,
        Guid fileId,
        CancellationToken cancellationToken = default);

    // Taking it down. Idempotent: the state it asks for is the state it finds.
    //
    // The file is left to the nightly sweep rather than deleted here, so a photo removed
    // by mistake is recoverable for thirty days and a file something else still cites
    // survives on that reference.
    Task<EmployeeResult> RemoveAvatarAsync(Guid id, CancellationToken cancellationToken = default);
}

public enum EmployeeOutcome
{
    Succeeded,
    NotFound,
    DuplicateEmail,
    DuplicateEmployeeNumber,
    UnknownDepartment,
    UnknownManager,

    // Created with nobody to report to, at a company that already has somebody who
    // could. Every seeded approval chain starts from the line manager, so a record with
    // none needs the owner to stand in for all of it — which is fine for the first few
    // people and is not a reporting structure for two hundred.
    //
    // The first joiners are the allowed exception: until somebody is in post there is
    // nobody who could manage anybody, and the owner covers them.
    ManagerRequired,

    // Someone cannot report to themselves, nor to one of their own reports.
    ManagerCycle,

    // A leaver cannot be quietly moved back to Active, and onboarding does not run
    // in reverse. Also covers leaving the Deleted tab for a status the record could not
    // have reached from what it was before it was deleted.
    InvalidStatusChange,

    // Restore, against a record that is not in the Deleted tab.
    NotDeleted,

    // An asset in the wizard's Assets step carries a tag another asset already has.
    DuplicateAssetTag,

    // A second reporting line was given for a company that does not run a matrix.
    // Refused rather than ignored: silently dropping it leaves an HR admin believing
    // they recorded a project manager, and nothing to show they did not.
    SecondaryReportingNotAllowed,

    // The dotted-line manager is not an employee here, or is the person themselves.
    UnknownDottedLineManager,

    // The access level the invitation would grant does not exist here, or is a draft
    // or deactivated one that cannot be held by anybody.
    //
    // Refused rather than dropped. An owner inviting the person who will run HR has
    // done the one thing that stops them being the only administrator, and letting
    // that fall on the floor would leave them believing it was handled.
    UnknownAccessLevel,

    // Somebody else saved this record after the form was opened. Applying it would
    // silently throw their change away, which is the whole reason the version exists.
    StaleVersion,

    // A photo id that is not a file of this company's. Same answer for another company's
    // file as for one that does not exist, so an id cannot be confirmed by probing.
    PhotoFileNotFound,

    // A file of this company's that was not uploaded as a photo. Refused because every
    // screen reading it puts the result in an <img> and mints a signed link to get there,
    // so a document assigned here is a broken picture with a live link beside it.
    NotAPhoto,
}

public sealed record EmployeeQuery : PagedQuery
{
    // The caller's reach, as the permission handler resolved it. A DataScope rather
    // than a breadth: "these named departments" cannot be expressed by breadth alone,
    // and until this carried the ids, a department-scoped level narrowed to nothing.
    public required DataScope Scope { get; init; }

    // The employee record of the person asking, needed for DirectReports and Self.
    public Guid? ViewerEmployeeId { get; init; }

    public string? Search { get; init; }

    public Guid? DepartmentId { get; init; }

    // Filter by site.
    public Guid? BranchId { get; init; }

    public EmployeeStatus? Status { get; init; }

    public EmploymentType? EmploymentType { get; init; }

    public WorkMode? WorkMode { get; init; }

    // Start date, inclusive at both ends. Either side may stand alone: "everyone who
    // joined since April" is a range with no upper bound.
    public DateOnly? StartedFrom { get; init; }

    public DateOnly? StartedTo { get; init; }

    // Whether they can sign in. Narrowed in the database rather than by reading a page
    // and discarding rows, because the question that makes this worth having —
    // "which of the two hundred we imported has still never signed in?" — is asked of
    // the whole company and answered with a list somebody then acts on.
    public AccountStatus? AccountStatus { get; init; }
}

// No Scope and no ViewerEmployeeId: the directory is not narrowed, so there is nothing
// for them to narrow. Keeping them off the type is what stops a later change quietly
// turning this into a second, unscoped copy of the register.
public sealed record DirectoryQuery : PagedQuery
{
    public string? Search { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? BranchId { get; init; }
}

// Pass-level facts about a colleague, and nothing else.
//
// Deliberately narrower than EmployeeListItemDto: no phone, no status, no start date,
// no employee number, no employment type, no work mode, no account state. What is left
// is what is printed on a staff pass and already visible to everybody on the org chart,
// on every announcement and on every approval they are named in.
//
// Adding a field here is the way this route stops being safe, which is the same rule
// SearchHitDto is held to. Anything beyond a pass belongs on the employee's own record,
// behind organization.employees.
public sealed record DirectoryEntryDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Initials { get; init; }

    public Guid? AvatarFileId { get; init; }

    public string? AvatarUrl { get; init; }

    // Kept, because contacting a colleague is what a directory is for. The work address
    // is already on every announcement, shared document and approval the person touches,
    // and a directory that cannot tell you how to reach somebody is a list of names.
    public required string Email { get; init; }

    public string? JobTitle { get; init; }

    public Guid? DepartmentId { get; init; }

    public string? Department { get; init; }

    public Guid? BranchId { get; init; }

    public string? BranchName { get; init; }

    public Guid? ManagerId { get; init; }

    public string? ManagerName { get; init; }
}

// The manual wizard: everything a person can say about themselves, plus the
// employment decisions only the employer makes.
public sealed record EmployeeRequest : SelfProfileRequest
{
    public required string FirstName { get; init; }

    public string? MiddleName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }

    public string? EmployeeNumber { get; init; }

    public required string JobTitle { get; init; }

    public required Guid DepartmentId { get; init; }

    // Where they are posted. Optional: a company that has not set up branches
    // must still be able to add people.
    public Guid? BranchId { get; init; }

    // The project manager, for matrix companies. Refused for any other structure.
    public Guid? DottedLineManagerId { get; init; }

    public required EmploymentType EmploymentType { get; init; }

    public Guid? ManagerId { get; init; }

    public DateOnly? StartDate { get; init; }

    public string? WorkLocation { get; init; }

    public WorkMode? WorkMode { get; init; }

    public string? Grade { get; init; }

    // Kit handed over at onboarding. Created in the assets module and assigned to
    // this person, in the same transaction as the employee. Admin-only: an employee
    // recording which laptop they were given is backwards.
    public IReadOnlyList<AssetRequest>? Assets { get; init; }

    public EmployeeStatus Status { get; init; } = EmployeeStatus.Pending;

    // What they are being hired on.
    //
    // All three optional and all three ignored unless the caller holds employee.pay,
    // which EmployeesController checks: this form is also the one a recruiter fills
    // in, and the salary box on it is drawn for them only when they may use it.
    //
    // The invitation path has carried these since recruitment started handing over
    // accepted offers; this is the other door into an employee record, and HR typing
    // somebody in by hand had nowhere to put the figure at all.
    public decimal? StartingSalary { get; init; }

    public string? Currency { get; init; }

    public Domain.Compensation.SalaryPeriod SalaryPeriod { get; init; } =
        Domain.Compensation.SalaryPeriod.Yearly;

    // When the figure above began, where that is not StartDate.
    //
    // Only the import sends one, and only for existing staff — somebody who joined in
    // 2022 and was last raised in 2026 has a current salary that did not start when
    // they did. Null falls back to StartDate, so the ordinary case carries one date and
    // one answer.
    public DateOnly? SalaryEffectiveDate { get; init; }

    // The version the form was opened at, from the DTO. Optional: a form that does not
    // send one is still saved, which is what lets the screens adopt this one at a time.
    //
    // Covers the medical block too, because that block is saved through this form and
    // the save touches the employee row either way.
    public string? RowVersion { get; init; }
}

public sealed record EmployeeResult
{
    public required EmployeeOutcome Outcome { get; init; }

    public EmployeeDto? Employee { get; init; }

    public bool Succeeded => Outcome == EmployeeOutcome.Succeeded;

    public static EmployeeResult Failed(EmployeeOutcome outcome) => new() { Outcome = outcome };

    public static EmployeeResult Ok(EmployeeDto employee) =>
        new() { Outcome = EmployeeOutcome.Succeeded, Employee = employee };
}

// What the employees table renders. Deliberately narrower than EmployeeDto so a
// list of 5,000 does not carry every personal field.
public sealed record EmployeeStatusCount
{
    public required EmployeeStatus Status { get; init; }

    public required int Count { get; init; }
}

public sealed record EmployeeStatsDto
{
    // Everyone on the books. Soft-deleted rows keep their own tab but must not
    // inflate headcount — they are a recycle bin, not people who work here.
    public required int Headcount { get; init; }

    // Every status, including the ones sitting at zero, in lifecycle order. Built
    // from the enum so a status added later cannot be forgotten here, and so the tab
    // strip does not have to know the list in advance.
    public required IReadOnlyList<EmployeeStatusCount> ByStatus { get; init; }
}

public sealed record EmployeeListItemDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Initials { get; init; }

    // Null when they have not uploaded one; the initials are the fallback.
    public Guid? AvatarFileId { get; init; }

    // A signed link minted when this record is read, not a stored URL. The bucket is
    // private, so the only URLs that work are signed ones, and those expire — one
    // saved in the database would render as a broken image a week later.
    public string? AvatarUrl { get; init; }

    public required string Email { get; init; }

    public string? Phone { get; init; }

    public string? JobTitle { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? BranchId { get; init; }

    public Guid? DottedLineManagerId { get; init; }

    public string? DottedLineManagerName { get; init; }

    public string? BranchName { get; init; }

    public string? Department { get; init; }

    public EmploymentType? EmploymentType { get; init; }

    public WorkMode? WorkMode { get; init; }

    public string? WorkLocation { get; init; }

    public string? Grade { get; init; }

    // ── What a screen grouping people needs ─────────────────────────────────
    //
    // On the list as well as the record, because the alternative is reading every
    // record one at a time: a screen that groups the company by gender or age band was
    // issuing one request per person to fill in fields that are four more columns on a
    // row it had already fetched.
    //
    // No new access. Every one of these is already on the record this same caller may
    // read, under the same reach rule and the same module permission — the list now
    // answers in one request what it used to answer in N.
    //
    // Stored verbatim: "male", not "Male". Canonical() decides what gets written and
    // this hands back what was written, so a client matching on a token does not have
    // to know about capitalisation as well. See Genders.
    public string? Gender { get; init; }

    public string? Nationality { get; init; }

    public string? CountryOfEmployment { get; init; }

    // The state or region of their home address. On the row rather than as a separate
    // count, because the Workforce Lens groups by it and a count cannot be filtered,
    // drilled into or exported beside the people it counted.
    public string? State { get; init; }

    // The date, not an age. An age is a figure that is wrong the day after it is read,
    // and the bands a screen draws are the screen's own question — sending the date
    // keeps one answer rather than two that drift apart on somebody's birthday.
    public DateOnly? DateOfBirth { get; init; }

    // Ethnicity is deliberately not here, and is the one grouping field that will never
    // be. It is special-category data: self-declared, counted only in aggregate and
    // suppressed below a threshold so a column can never be narrowed down to a person.
    // A list row carries a name, so putting it here would undo all of that. The
    // suppressed tally already has its own read.

    // Every skill recorded against them, by name, alphabetically. Retired skills
    // included: the record says they hold it, and the read on one person's skills says
    // the same, so the two cannot disagree.
    //
    // Empty rather than null when none are recorded, so a client never has to tell
    // "nothing recorded" from "not sent".
    public IReadOnlyList<string> Skills { get; init; } = [];

    public required EmployeeStatus Status { get; init; }

    public Guid? ManagerId { get; init; }

    public string? ManagerName { get; init; }

    // Nobody is recorded, so the account owner answers for them: every approval they
    // submit resolves to the owner until a manager is set. True only while ManagerId is
    // null, so it lapses on its own — a screen can prompt for a real one without
    // anything having to come back and clear a flag.
    //
    // The owner is not written into ManagerId and cannot be: an owner is an account
    // rather than a member of staff, and the database refuses the pairing. This is the
    // honest way to say the same thing.
    public bool ReportsToOwner => ManagerId is null;

    public required int DirectReportCount { get; init; }

    public DateOnly? StartDate { get; init; }

    public string? EmployeeNumber { get; init; }

    // Derived from the three facts below after the rows are read, by
    // AccountAccess.Status — whether a link has lapsed is a comparison against now, and
    // the rule that decides it belongs in the domain rather than restated as SQL here.
    // Not set by the projection, which is why this is not required.
    public AccountStatus AccountStatus { get; init; }

    // The most recent invitation, whatever became of it: used, withdrawn or still out.
    // Null when none was ever sent.
    public DateTimeOffset? InvitedAt { get; init; }

    // The outstanding link's expiry — the latest invitation neither used nor withdrawn.
    // Null when nothing is outstanding, which is both "never invited" and "already
    // signed in". Carried so a row can say "expires Friday" without a second call.
    public DateTimeOffset? InviteExpiresAt { get; init; }

    // When an account was first attached to this record here. Null until one is, and
    // the fact that decides Activated.
    public DateTimeOffset? ActivatedAt { get; init; }

    // On the row as well as the record, because a form opened from a directory row
    // without loading the profile again would otherwise have no version to send.
    public string? RowVersion { get; init; }
}

public sealed record EmployeeDto
{
    public required Guid Id { get; init; }

    public string? Title { get; init; }

    public required string FirstName { get; init; }

    public string? MiddleName { get; init; }

    public required string LastName { get; init; }

    public required string FullName { get; init; }

    public string? PreferredName { get; init; }

    public string? MaidenName { get; init; }

    public string? Initials { get; init; }

    public Guid? AvatarFileId { get; init; }

    public string? AvatarUrl { get; init; }

    public required string Email { get; init; }

    public string? Phone { get; init; }

    public string? PersonalEmail { get; init; }

    // Read-only, from whichever contract is in force. Notice is a contract term, so it
    // lives on the contract and is not stored a second time here: two columns meaning
    // the same thing drift, and nothing says which one a termination should honour.
    // Null where the person has no active contract in Motee.
    public int? NoticePeriodDays { get; init; }

    public DateOnly? DateOfBirth { get; init; }

    public string? Gender { get; init; }

    public string? Nationality { get; init; }

    public string? Ethnicity { get; init; }

    public string? MaritalStatus { get; init; }

    public string? Address { get; init; }

    public string? State { get; init; }

    public string? CountryOfEmployment { get; init; }

    public string? EmployeeNumber { get; init; }

    public string? JobTitle { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? BranchId { get; init; }

    public Guid? DottedLineManagerId { get; init; }

    // Resolved for display, like the manager's own name.
    public string? DottedLineManagerName { get; init; }

    public string? Department { get; init; }

    // Resolved alongside the department name, so a profile can show where somebody sits
    // and where they are without a second call.
    public string? BranchName { get; init; }

    public EmploymentType? EmploymentType { get; init; }

    public Guid? ManagerId { get; init; }

    public string? ManagerName { get; init; }

    // The same fact as on the list row: nobody is recorded, so the owner answers for
    // their approvals until somebody is. See the comment there.
    public bool ReportsToOwner => ManagerId is null;

    public required int DirectReportCount { get; init; }

    public required EmployeeStatus Status { get; init; }

    public DateOnly? StartDate { get; init; }

    public string? WorkLocation { get; init; }

    public WorkMode? WorkMode { get; init; }

    public string? Grade { get; init; }

    public string? EmergencyContactName { get; init; }

    public string? EmergencyContactRelationship { get; init; }

    public string? EmergencyContactPhone { get; init; }

    public string? EmergencyContactEmail { get; init; }

    // Null when nothing has been recorded. Medical is deliberately absent — it is
    // read through its own endpoint, behind its own permission.
    public BankDetailsDto? BankDetails { get; init; }

    public IdentityDocumentsDto? IdentityDocuments { get; init; }

    public required OnboardingMethod OnboardingMethod { get; init; }

    // The account side, the same four facts the list carries. On the profile too
    // because "resend their invitation" is an action taken from the person's own page
    // as often as from the directory, and the button cannot know whether to offer
    // itself without this.
    public AccountStatus AccountStatus { get; init; }

    public DateTimeOffset? InvitedAt { get; init; }

    public DateTimeOffset? InviteExpiresAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    // Which version of this record you are looking at. Send it back on a save and a
    // save against a version that has moved on is refused rather than silently
    // overwriting whoever got there first. Opaque: compare it, do not read it.
    public string? RowVersion { get; init; }
}
