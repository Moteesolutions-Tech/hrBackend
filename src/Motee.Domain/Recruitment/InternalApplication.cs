using Motee.Domain.Common;

namespace Motee.Domain.Recruitment;

// An employee putting themselves forward for an open role.
//
// A different fact from a candidate: the person is already here, their record already
// says what they do, and the only new thing is that they want the job. CandidateId is
// left for recruitment to fill when it takes the application into the pipeline, so an
// internal applicant can be interviewed like any other without this pretending to be a
// candidate record.
public enum InternalApplicationStatus
{
    Submitted,
    UnderReview,
    Shortlisted,
    Rejected,

    // Pulled by the applicant. Distinct from rejected: nobody turned them down.
    Withdrawn,

    Appointed,
}

public class InternalApplication : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid VacancyId { get; set; }

    public InternalApplicationStatus Status { get; set; } = InternalApplicationStatus.Submitted;

    // Why they want it, in their words — the one part of an internal application that
    // is theirs rather than already on their record.
    public string? Statement { get; set; }

    public Guid? CandidateId { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    // A rejection with no reason is what makes internal mobility a process people stop
    // trusting.
    public string? DecisionNote { get; set; }

    public DateTimeOffset SubmittedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum InternalApplicationRefusal
{
    None,

    // The role is not open to internal applicants, or is no longer open at all.
    NotOpen,

    // Applying twice is not two applications, and a second row would show the same
    // person twice on the shortlist.
    AlreadyApplied,

    // Deciding one that has already been decided, or withdrawing one that is finished.
    AlreadyClosed,

    // Somebody else's application.
    NotYours,
}

public static class InternalApplications
{
    // Whether an application is still live. Rejected and withdrawn are finished;
    // appointed is finished too, and the happiest kind.
    public static bool IsOpen(InternalApplicationStatus status) =>
        status is InternalApplicationStatus.Submitted
            or InternalApplicationStatus.UnderReview
            or InternalApplicationStatus.Shortlisted;

    // The statuses a role is open to staff in: approved but not yet advertised, plus
    // every recruiting state.
    //
    // Held as data rather than as a pattern match so a database query can narrow on the
    // same set. The board and the apply rule disagreeing is the failure to avoid here —
    // a board offering a button that the apply route then refuses.
    //
    // Approved alone was the original rule, and it emptied the board the moment a role
    // was advertised. That left staff no route in at all: applying externally means
    // being a Candidate with an email address rather than an employee.
    public static readonly IReadOnlyList<VacancyStatus> StatusesOpenToStaff =
    [
        VacancyStatus.Approved,
        VacancyStatus.Open,
        VacancyStatus.Interviewing,
        VacancyStatus.OfferStage,
    ];

    public static bool IsOpenToStaff(VacancyStatus status) =>
        StatusesOpenToStaff.Contains(status);

    // Whether a vacancy may be applied for. All three parts matter: a role can be
    // flagged for internal applicants and since closed, and showing it would invite
    // applications to a vacancy that has been filled.
    //
    // Takes the vacancy and the date rather than the flag and the status, because a
    // vacancy closes by its own expiry date and not by a status change. A caller handed
    // the status alone cannot see that, and both callers here had missed it — staff were
    // accepted after a closing date that already refused external candidates.
    public static bool AcceptsInternalApplications(Vacancy vacancy, DateOnly today) =>
        vacancy.OpenToInternalApplicants
        && IsOpenToStaff(vacancy.Status)
        && !Vacancies.HasExpired(vacancy, today);

    public static InternalApplicationRefusal CanWithdraw(
        InternalApplication application,
        Guid employeeId)
    {
        if (application.EmployeeId != employeeId)
        {
            return InternalApplicationRefusal.NotYours;
        }

        return IsOpen(application.Status)
            ? InternalApplicationRefusal.None
            : InternalApplicationRefusal.AlreadyClosed;
    }
}
