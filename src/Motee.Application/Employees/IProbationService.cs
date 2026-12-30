using Motee.Domain.Authorization;
using Motee.Domain.Employees;

namespace Motee.Application.Employees;

// One person's probation: when it ends, and every time it has been moved.
public interface IProbationService
{
    // Null where the viewer's scope does not reach them, which the route answers as not
    // found — holding the employees key says the caller may read employees, not whose.
    Task<ProbationDto?> GetAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<ProbationResult> ExtendAsync(
        Viewer viewer,
        Guid employeeId,
        ExtendProbationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record ExtendProbationRequest
{
    public required DateOnly NewEndDate { get; init; }

    public required string Reason { get; init; }
}

public sealed record ProbationDto
{
    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public DateOnly? StartDate { get; init; }

    // What their employment type's own length comes to, before any extension. Sent
    // beside the date in force so a screen can say "extended from 30 June" without
    // working it out from the history.
    public DateOnly? BaselineEndDate { get; init; }

    // The date in force: the latest extension, or the baseline where there is none.
    public DateOnly? EndDate { get; init; }

    // Whether it is still running, against the company's own date. Their last day of
    // probation counts as on it.
    public required bool OnProbation { get; init; }

    // How many days to go, negative once it has passed. Null where there is no end date
    // at all. Sent rather than worked out in the browser, which would do it against the
    // reader's own clock rather than the company's.
    public int? DaysRemaining { get; init; }

    // Whether the company requires a review before somebody comes off it, from the
    // employment type. HR chases this and the screen shows it next to the date.
    public required bool ReviewRequired { get; init; }

    // Newest first.
    public required IReadOnlyList<ProbationExtensionDto> Extensions { get; init; }
}

public sealed record ProbationExtensionDto
{
    public required Guid Id { get; init; }

    public DateOnly? PreviousEndDate { get; init; }

    public required DateOnly NewEndDate { get; init; }

    public required string Reason { get; init; }

    public Guid? DecidedByUserId { get; init; }

    public string? DecidedBy { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ProbationResult
{
    public required ProbationRefusal Refusal { get; init; }

    public ProbationDto? Probation { get; init; }

    public bool Succeeded => Refusal == ProbationRefusal.None;

    public static ProbationResult Failed(ProbationRefusal refusal) => new() { Refusal = refusal };

    public static ProbationResult Ok(ProbationDto probation) =>
        new() { Refusal = ProbationRefusal.None, Probation = probation };
}
