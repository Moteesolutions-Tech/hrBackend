using Motee.Domain.Authorization;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

// Internal mobility: the open roles staff may apply for, and the applications they make.
//
// The postings are the company's own vacancies flagged as open internally, not a
// separate list — a second description of the same vacancy would be free to disagree
// with it about the title, the band or whether it is still open.
public interface IInternalJobService
{
    // What an employee may apply for. Approved vacancies flagged open internally,
    // with whether this employee has already applied, so the board can say "applied"
    // rather than offering a button that fails.
    Task<IReadOnlyList<InternalJobDto>> OpeningsAsync(
        Guid? employeeId = null,
        CancellationToken cancellationToken = default);

    // A null request is an application with nothing to say: no statement, no CV, no
    // answers. Allowed, and refused later only if the company's form asks for something.
    Task<InternalApplicationResult> ApplyAsync(
        Guid vacancyId,
        Guid employeeId,
        InternalApplicationRequest? request = null,
        CancellationToken cancellationToken = default);

    // An employee's own applications, narrowed to the viewer's reach: who has applied
    // for what is a fact about them, and one their current manager has no automatic
    // business knowing.
    Task<IReadOnlyList<InternalApplicationDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // Pulling an application. Theirs alone — a withdrawal somebody else made on their
    // behalf is not a withdrawal.
    Task<InternalApplicationResult> WithdrawAsync(
        Guid applicationId,
        Guid employeeId,
        CancellationToken cancellationToken = default);
}

public enum InternalJobOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,
    Refused,
}

public sealed record InternalJobDto
{
    public required Guid VacancyId { get; init; }

    public string? Reference { get; init; }

    public required string Title { get; init; }

    public Guid? DepartmentId { get; init; }

    public string? DepartmentName { get; init; }

    public required EmploymentType EmploymentType { get; init; }

    public string? Location { get; init; }

    public required int Openings { get; init; }

    public string? JobDescription { get; init; }

    public string? Qualifications { get; init; }

    public required IReadOnlyList<string> RequiredSkills { get; init; }

    public DateOnly? TargetStartDate { get; init; }

    public DateOnly? ExpiryDate { get; init; }

    // Deliberately no salary band. An internal jobs board is read by the colleagues of
    // whoever currently holds the role, and the band is close enough to their pay to be
    // a disclosure nobody authorised. HR sees it on the vacancy itself.

    // Whether the asking employee has a live application, so the board says "applied"
    // rather than offering a button that fails.
    public required bool AlreadyApplied { get; init; }

    public InternalApplicationStatus? MyStatus { get; init; }

    // The same questions an outside applicant is asked. Carried so staff answer the
    // company's own form rather than a shorter one — a shortlist where the external
    // applicants answered five questions and the internal ones answered none is a
    // shortlist nobody can compare.
    public IReadOnlyList<ApplicationFormField>? ApplicationForm { get; init; }
}

public sealed record InternalApplicationDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required Guid VacancyId { get; init; }

    public required string Title { get; init; }

    public string? Reference { get; init; }

    public string? DepartmentName { get; init; }

    public required InternalApplicationStatus Status { get; init; }

    // The candidate record this application created, which is where the hiring side
    // actually works. Carried so the app can open the applicant from the application
    // rather than matching on name and hoping.
    public Guid? CandidateId { get; init; }

    public string? Statement { get; init; }

    public string? DecisionNote { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    public required DateTimeOffset SubmittedAt { get; init; }

    public required bool IsOpen { get; init; }

    // How many times this person has applied to this vacancy, and when the latest went
    // in. One shortlist card can carry several applications — re-applying after pulling
    // out or being turned down reuses the candidate on purpose — so a hiring team looking
    // at the card could not tell a first application from a third.
    //
    // A count and a date rather than the history itself: the question on the screen is
    // "has this happened before", and the applications are already listable for anybody
    // who wants the detail.
    public int ApplicationCount { get; init; } = 1;

    public DateTimeOffset? LatestApplicationAt { get; init; }
}

// What staff send when they apply.
//
// The answers use the public form's request shape rather than a copy of it: the two paths
// answer the same questions, and a second type for the same payload is a second type to
// keep in step.
public sealed record InternalApplicationRequest
{
    public string? Statement { get; init; }

    // A CV, where the form asks for one. Uploaded through POST /files as any signed-in
    // employee would — they have a session, so this path needs no door of its own.
    public Guid? CvFileId { get; init; }

    public IReadOnlyList<PublicApplicationAnswerRequest> Answers { get; init; } = [];
}

public sealed record InternalApplicationResult
{
    public required InternalJobOutcome Outcome { get; init; }

    public InternalApplicationDto? Application { get; init; }

    public InternalApplicationRefusal Refusal { get; init; }

    // Which question was refused, where the form named it. "Please answer this" without
    // saying which one leaves somebody re-reading a form of twenty fields.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == InternalJobOutcome.Succeeded;

    public static InternalApplicationResult Failed(InternalJobOutcome outcome) =>
        new() { Outcome = outcome };

    public static InternalApplicationResult Refused(
        InternalApplicationRefusal refusal, string? reason = null) =>
        new() { Outcome = InternalJobOutcome.Refused, Refusal = refusal, Reason = reason };

    public static InternalApplicationResult Ok(InternalApplicationDto application) =>
        new() { Outcome = InternalJobOutcome.Succeeded, Application = application };
}
