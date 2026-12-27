using Motee.Domain.Authorization;
using Motee.Application.Common;
using Motee.Domain.Performance;

namespace Motee.Application.Performance;

// Reviews: opened by HR, written by two people, signed off by one.
//
// The halves are deliberately separate calls. An employee saving their self-
// assessment and a manager recording a rating are different acts by different people
// on the same record, and one method taking everything would let either overwrite
// the other's half.
public interface IPerformanceReviewService
{
    // ── the employee's half ─────────────────────────────────────────────────

    Task<IReadOnlyList<PerformanceReviewDto>> MineAsync(
        CancellationToken cancellationToken = default);

    // Save and continue later. Leaves the review waiting on them rather than on
    // their manager, which is what the unset submission date means.
    Task<ReviewResult> SaveSelfAssessmentAsync(
        Guid id,
        SelfAssessmentRequest request,
        CancellationToken cancellationToken = default);

    // Hand it in. Needs a rating and something written, because a blank assessment
    // submitted is worse than one still open — the manager has nothing to read and
    // no prompt to chase.
    Task<ReviewResult> SubmitSelfAssessmentAsync(
        Guid id,
        SelfAssessmentRequest request,
        CancellationToken cancellationToken = default);

    // ── the manager's and HR's half ─────────────────────────────────────────

    Task<PagedResult<PerformanceReviewDto>> ListAsync(
        ReviewQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Narrowed to what the viewer reaches. See IContractService.GetAsync.
    Task<PerformanceReviewDto?> GetAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<ReviewResult> OpenAsync(
        OpenReviewRequest request,
        CancellationToken cancellationToken = default);

    Task<ReviewResult> RecordManagerReviewAsync(
        Guid id,
        ManagerReviewRequest request,
        CancellationToken cancellationToken = default);

    // Signs it off. Needs a manager rating — completing a review nobody rated
    // leaves a finished record that says nothing.
    Task<ReviewResult> CompleteAsync(Guid id, CancellationToken cancellationToken = default);

    // HR's adjustment after comparing managers against each other. Only on a
    // finished review: calibrating one still being written is calibrating nothing.
    Task<ReviewResult> CalibrateAsync(
        Guid id,
        int rating,
        CancellationToken cancellationToken = default);

    // Puts a review away rather than erasing it. What DELETE does now.
    //
    // A completed review is the evidence behind somebody's rating — both halves, the
    // manager's number and HR's calibration — and it used to go on one click with
    // nothing to undo it.
    Task<ReviewOutcome> ArchiveAsync(Guid id, CancellationToken cancellationToken = default);

    // Brings one back. HR Admin or the account owner only: archiving is an ordinary
    // delete-permission act, and undoing somebody else's is not.
    Task<ReviewOutcome> RestoreAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed record SelfAssessmentDto
{
    public string? Achievements { get; init; }

    public string? Challenges { get; init; }

    public string? DevelopmentAreas { get; init; }

    public string? ManagerFeedback { get; init; }
}

public sealed record PerformanceReviewDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? JobTitle { get; init; }

    public string? DepartmentName { get; init; }

    public Guid? ReviewerId { get; init; }

    public string? ReviewerName { get; init; }

    public required ReviewType ReviewType { get; init; }

    public required string Period { get; init; }

    public required ReviewStatus Status { get; init; }

    // Past its date and unfinished. Derived, so it becomes true at midnight and
    // stops the moment the review is signed off.
    public required bool IsOverdue { get; init; }

    public required DateOnly DueDate { get; init; }

    public SelfAssessmentDto? SelfAssessment { get; init; }

    public int? SelfRating { get; init; }

    public DateTimeOffset? SelfSubmittedAt { get; init; }

    public int? ManagerRating { get; init; }

    public string? Strengths { get; init; }

    public string? Improvements { get; init; }

    public string? Comments { get; init; }

    public int? CalibratedRating { get; init; }

    // The one that counts: the calibration when there is one, the manager's
    // otherwise. Served rather than left to the client, which would otherwise write
    // that rule four times and get it wrong somewhere.
    public int? Rating { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    // Set only on an archived review, so one list can show both and the archive can
    // say when each row left.
    public DateTimeOffset? ArchivedAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record OpenReviewRequest
{
    public required Guid EmployeeId { get; init; }

    public Guid? ReviewerId { get; init; }

    public required ReviewType ReviewType { get; init; }

    public required string Period { get; init; }

    public required DateOnly DueDate { get; init; }
}

public sealed record SelfAssessmentRequest
{
    public string? Achievements { get; init; }

    public string? Challenges { get; init; }

    public string? DevelopmentAreas { get; init; }

    public string? ManagerFeedback { get; init; }

    public int? SelfRating { get; init; }
}

public sealed record ManagerReviewRequest
{
    public int? ManagerRating { get; init; }

    public string? Strengths { get; init; }

    public string? Improvements { get; init; }

    public string? Comments { get; init; }
}

public sealed record ReviewQuery : PagedQuery
{
    public Guid? EmployeeId { get; init; }

    public Guid? ReviewerId { get; init; }

    public Guid? DepartmentId { get; init; }

    public ReviewStatus? Status { get; init; }

    public ReviewType? ReviewType { get; init; }

    // One cycle, matched exactly and case-insensitively against the review's own period
    // label — "H1 2026", "FY 2026". Exact rather than a contains, because "H1 2026" as a
    // contains would also match "H1 2026 probation" if a company ever labelled one that
    // way, and a cycle is a name somebody picks from a list.
    public string? Period { get; init; }

    public bool? OverdueOnly { get; init; }

    // Archived reviews are out of the way and hidden unless asked for. See
    // ArchiveFilter for why this is one field rather than two flags.
    public ArchiveFilter Archived { get; init; } = ArchiveFilter.Exclude;
}

public enum ReviewOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,
    ReviewerNotFound,

    // Outside one to five.
    RatingOutOfRange,

    // Already handed in. Letting it happen twice would move the submission date and
    // make a late assessment look punctual.
    AlreadySubmitted,

    // Nothing written, or no rating. A blank assessment handed in is worse than one
    // still open: the manager has nothing to read and no prompt to chase.
    AssessmentIncomplete,

    // Signing off a review nobody rated leaves a finished record saying nothing.
    RatingRequired,

    // Finished. Reopening would leave CompletedAt describing a completion that no
    // longer happened — the same rule goals follow.
    AlreadyCompleted,

    // Calibrating a review still being written is calibrating nothing.
    NotCompleted,

    PeriodRequired,

    // Already put away. Archiving twice would move the date and lose when it actually
    // left the list.
    AlreadyArchived,

    // Not archived, so there is nothing to bring back.
    NotArchived,

    // Restoring is HR Admin's, or the owner's. Archiving is not — anybody who may
    // delete may archive, which is the point.
    NotPermitted,
}

public sealed record ReviewResult
{
    public required ReviewOutcome Outcome { get; init; }

    public PerformanceReviewDto? Review { get; init; }

    public bool Succeeded => Outcome == ReviewOutcome.Succeeded;

    public static ReviewResult Failed(ReviewOutcome outcome) => new() { Outcome = outcome };

    public static ReviewResult Ok(PerformanceReviewDto review) =>
        new() { Outcome = ReviewOutcome.Succeeded, Review = review };
}
