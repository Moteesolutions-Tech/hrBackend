using Motee.Domain.Authorization;
using Motee.Domain.Branches;

namespace Motee.Application.Branches;

// The ten branch indicators, computed from the records the company already holds.
//
// This is the engine the frontend asked us to take over. Theirs runs in the browser and
// cannot run at seven in the morning with nobody signed in, which is when a scheduled
// branch report has to go out — devaycon's own words: "the report has to go out when
// nobody has the app open". So the figures move here and theirs stops being used, which
// leaves one engine rather than two.
//
// Separate from IBranchPerformanceService on purpose. That one owns the settings, the
// schedules and the delivery log — rows a company edits. This one owns arithmetic over
// everybody's records and holds no state at all, and the two have nothing to say to each
// other beyond the saved targets.
public interface IBranchFiguresService
{
    // Several periods in one call, because every screen that wants these wants a trend:
    // a dashboard asks for the current period and the one before it, and a chart asks
    // for twelve weeks. One request rather than thirteen means the records are loaded
    // once instead of thirteen times.
    Task<BranchFiguresResult> FiguresAsync(
        BranchFiguresRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // What somebody at one branch should chase: the work behind the indicators rather
    // than the indicators themselves.
    //
    // Its own call rather than part of the figures, because it is about one branch as it
    // stands today and not about a period — and because it carries titles and names,
    // which the ten figures never need and which would otherwise be loaded for every
    // branch of every period in a thirteen-period request.
    Task<OutstandingActionsResult> OutstandingAsync(
        Guid branchId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Which branches this caller may be told about at all.
    //
    // Exposed because asking the figures for a branch outside your reach is refused
    // rather than answered empty, which is right for a screen and wrong for a scheduled
    // report: a regional report naming five sites, sent to somebody who manages one,
    // should produce their one site rather than failing. The sender narrows the list
    // through this first.
    Task<IReadOnlyList<Guid>> ReachableAsync(
        Viewer viewer,
        CancellationToken cancellationToken = default);
}

public enum OutstandingActionKind
{
    OverdueTask,
    OpenTicket,

    // Never named to a branch manager. The kind says a case is open; who raised it is
    // HR's business and nobody else's.
    OpenGrievance,

    Document,

    // Assigned training whose deadline has passed and which has not been completed.
    Training,
}

public sealed record OutstandingActionDto
{
    public OutstandingActionKind Kind { get; init; }

    public required string Title { get; init; }

    // Whose it is to clear. "HR (confidential)" on a grievance, for the reason above.
    public required string Owner { get; init; }

    // What the date means depends on the kind: when a task was due, when a ticket was
    // raised, when a document expired. Null where there is none.
    public DateOnly? Date { get; init; }
}

public sealed record OutstandingActionsResult
{
    public required BranchFigureRefusal Refusal { get; init; }

    public IReadOnlyList<OutstandingActionDto>? Actions { get; init; }

    public bool Succeeded => Refusal == BranchFigureRefusal.None;

    public static OutstandingActionsResult Failed(BranchFigureRefusal refusal) =>
        new() { Refusal = refusal };

    public static OutstandingActionsResult Ok(IReadOnlyList<OutstandingActionDto> actions) =>
        new() { Refusal = BranchFigureRefusal.None, Actions = actions };
}

public sealed record BranchFiguresRequest
{
    public IReadOnlyList<FigureRangeRequest> Ranges { get; init; } = [];

    // Empty means every branch the caller reaches, which is what the dashboard wants
    // and is not the same as none.
    public IReadOnlyList<Guid> BranchIds { get; init; } = [];
}

public sealed record FigureRangeRequest
{
    public DateOnly Start { get; init; }

    public DateOnly End { get; init; }
}

public sealed record BranchFiguresDto
{
    public required IReadOnlyList<BranchFigurePeriodDto> Ranges { get; init; }

    // The targets in force and the indicators making up the score, so a caller rendering
    // these figures does not need a second call to know what counts as good.
    public required IReadOnlyDictionary<BranchKpi, decimal> Targets { get; init; }

    public required IReadOnlyList<BranchKpi> ScoreKpis { get; init; }
}

public sealed record BranchFigurePeriodDto
{
    public DateOnly Start { get; init; }

    public DateOnly End { get; init; }

    public required IReadOnlyList<BranchFigureRowDto> Branches { get; init; }

    // All the branches in this call taken together, worked out from everybody's records
    // rather than averaged across the rows above. A branch of two people and a branch of
    // two hundred do not contribute equally to the company's attendance rate, and the
    // mean of the two rates says they do.
    public required BranchFigureRowDto Together { get; init; }
}

public sealed record BranchFigureRowDto
{
    // Null on the together row.
    public Guid? BranchId { get; init; }

    public string? BranchName { get; init; }

    // People in post at the site, whether or not the caller reaches them. A fact about
    // the branch, like its headcount target, and the denominator staffing is measured
    // against — see B25 in response.md #37.
    public int Headcount { get; init; }

    // Tasks due in the period that were done by the end of it, as a count. The screens
    // show the number beside the percentage, and a percentage alone cannot say whether
    // ninety per cent was nine tasks or nine hundred.
    public int TasksCompleted { get; init; }

    // Null means no records behind the indicator, which is not nought. A branch with no
    // tasks has no completion rate, and reporting nought would rank it last for having
    // nothing to do.
    public required IReadOnlyDictionary<BranchKpi, decimal?> Values { get; init; }

    public decimal? Score { get; init; }
}

public enum BranchFigureRefusal
{
    None,
    NoRanges,
    TooManyRanges,
    RangeEndsBeforeItStarts,
    RangeTooLong,
    UnknownBranch,
}

public sealed record BranchFiguresResult
{
    public required BranchFigureRefusal Refusal { get; init; }

    public BranchFiguresDto? Figures { get; init; }

    public bool Succeeded => Refusal == BranchFigureRefusal.None;

    public static BranchFiguresResult Failed(BranchFigureRefusal refusal) =>
        new() { Refusal = refusal };

    public static BranchFiguresResult Ok(BranchFiguresDto figures) =>
        new() { Refusal = BranchFigureRefusal.None, Figures = figures };
}

public static class BranchFigureLimits
{
    // devaycon asked for thirteen: twelve weekly trend buckets plus the current period.
    public const int MostRanges = 13;

    // Two years. Long enough for any period a screen offers — year to date is the
    // widest — and short enough that one call cannot ask the database to synthesise a
    // decade of attendance days for every employee.
    public const int LongestRangeDays = 732;
}
