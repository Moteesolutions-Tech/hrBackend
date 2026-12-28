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

    // An answer the company's own form refuses — a required question left blank, a choice
    // that is not one of the options, a number outside its limits.
    AnswerRefused,

    // A file id that is not theirs. Checked for the same reason the public link checks
    // its own: a file reference is a read grant, and accepting an id because the caller
    // named it would hand one out to anybody who could guess a guid. The public path
    // checks the file came from that link; a colleague has a session, so the question
    // here is whether they uploaded it themselves.
    UnknownFile,
}

public static class InternalApplications
{
    // Whether an application is still live. Rejected and withdrawn are finished;
    // appointed is finished too, and the happiest kind.
    public static bool IsOpen(InternalApplicationStatus status) =>
        status is InternalApplicationStatus.Submitted
            or InternalApplicationStatus.UnderReview
            or InternalApplicationStatus.Shortlisted;

    // What an applicant is told, given where their candidate record has got to.
    //
    // The candidate is the truth and this is a summary of it. Deliberately coarser:
    // staff see where they stand, not the hiring team's working. Offer and Interviewed
    // both read as shortlisted because the internal vocabulary has no offer state, and
    // inventing one would mean two funnels to keep in step.
    //
    // Withdrawn is the applicant's own act and no movement on the hiring side may
    // overwrite it — see Mirrors below. It is produced here only for the candidate status
    // of the same name, which withdrawing the application is what sets: the two sides
    // then agree instead of the shortlist keeping somebody who has already gone.
    public static InternalApplicationStatus StatusFor(
        CandidateStage stage,
        CandidateStatus status) =>
        status == CandidateStatus.Withdrawn
            ? InternalApplicationStatus.Withdrawn
            : status == CandidateStatus.Rejected
            ? InternalApplicationStatus.Rejected
            : stage switch
            {
                CandidateStage.Applicants => InternalApplicationStatus.Submitted,
                CandidateStage.Interview => InternalApplicationStatus.UnderReview,
                CandidateStage.Interviewed or CandidateStage.Offer =>
                    InternalApplicationStatus.Shortlisted,
                CandidateStage.Hired => InternalApplicationStatus.Appointed,
                _ => InternalApplicationStatus.Submitted,
            };

    // Whether the hiring side's view may be written over this application at all.
    //
    // A withdrawal is the applicant's decision and outranks everything after it: HR
    // tidying a shortlist a week later must not turn "I pulled out" into "they turned
    // me down", which is a different thing to have on your record.
    public static bool Mirrors(InternalApplicationStatus current) =>
        current != InternalApplicationStatus.Withdrawn;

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
