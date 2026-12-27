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

    Task<InternalApplicationResult> ApplyAsync(
        Guid vacancyId,
        Guid employeeId,
        string? statement,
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
}

public sealed record InternalApplicationResult
{
    public required InternalJobOutcome Outcome { get; init; }

    public InternalApplicationDto? Application { get; init; }

    public InternalApplicationRefusal Refusal { get; init; }

    public bool Succeeded => Outcome == InternalJobOutcome.Succeeded;

    public static InternalApplicationResult Failed(InternalJobOutcome outcome) =>
        new() { Outcome = outcome };

    public static InternalApplicationResult Refused(InternalApplicationRefusal refusal) =>
        new() { Outcome = InternalJobOutcome.Refused, Refusal = refusal };

    public static InternalApplicationResult Ok(InternalApplicationDto application) =>
        new() { Outcome = InternalJobOutcome.Succeeded, Application = application };
}
