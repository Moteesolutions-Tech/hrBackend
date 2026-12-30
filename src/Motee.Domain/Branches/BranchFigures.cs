using Motee.Domain.Attendance;
using Motee.Domain.Learning;

namespace Motee.Domain.Branches;

// What unit an indicator is expressed in. Decides how it is scored and how it reads:
// a percentage inverts, a rating scales out of five, and a count does neither.
public enum KpiUnit
{
    Percent,
    Count,
    Rating,
}

public sealed record BranchKpiDefinition
{
    public required BranchKpi Kpi { get; init; }

    public required string Label { get; init; }

    public required KpiUnit Unit { get; init; }

    public required bool HigherIsBetter { get; init; }

    // Where the figure comes from, in the words the dashboard and the printed report
    // both show. Carried here rather than on the frontend alone so a spreadsheet this
    // service generates can say what each column means.
    public required string Source { get; init; }

    public required decimal DefaultTarget { get; init; }
}

// The periods the screens offer. Named for what they are rather than for their length,
// because quarter- and year-to-date are not a number of days.
public enum FigurePeriod
{
    Last7Days,
    Last30Days,
    Last90Days,
    QuarterToDate,
    YearToDate,
}

public enum FigureGrain
{
    Week,
    Month,
}

// A closed range of company days, both ends included.
//
// DateOnly rather than an instant: a period is "the 10th to the 14th" wherever the
// company is, and storing it as a UTC instant shifts the boundary by an hour twice a
// year — which on a weekly report moves a Monday's records into the previous week.
public sealed record FigureRange
{
    public required DateOnly Start { get; init; }

    public required DateOnly End { get; init; }

    public int Days => (End.DayNumber - Start.DayNumber) + 1;

    public bool Covers(DateOnly day) => day >= Start && day <= End;
}

// The records the engine computes over, already narrowed to one company and flattened
// to the few fields each indicator needs.
//
// Deliberately not the entities. The engine is pure and the service is what knows about
// EF, and keeping the boundary here is what makes every rule below testable without a
// database — which is the same reason the frontend's own engine takes a PerfInput
// rather than reaching for its hooks.
public sealed record BranchFigureInput
{
    public required IReadOnlyList<FigurePerson> People { get; init; }

    public required IReadOnlyList<FigureBranch> Branches { get; init; }

    public required IReadOnlyList<FigureTask> Tasks { get; init; }

    // One per day each person was due to work, with the status that day amounted to.
    //
    // Synthesised by the service for every scheduled day in the span, exactly as the
    // attendance screen does, because the table only holds a row where somebody
    // punched. Without the empty days an absence is invisible and every branch reports
    // a hundred per cent attendance for ever.
    public required IReadOnlyList<FigureDay> Days { get; init; }

    public required IReadOnlyList<FigureEnrolment> Enrolments { get; init; }

    // Employee documents and background checks together: both are "a thing on their
    // file that is either in order or is not", and the frontend sums the two into one
    // percentage. Merging them at the boundary keeps one rule here instead of two.
    public required IReadOnlyList<FigureDocument> Documents { get; init; }

    public required IReadOnlyList<FigureSickness> Sickness { get; init; }

    public required IReadOnlyList<FigureTicket> Tickets { get; init; }

    public required IReadOnlyList<FigureGrievance> Grievances { get; init; }

    public required IReadOnlyList<FigureReview> Reviews { get; init; }
}

public sealed record FigurePerson
{
    public required Guid Id { get; init; }

    // Null for somebody not posted to a site. They are in the company figure and in no
    // branch's, which is the honest answer rather than quietly filing them somewhere.
    public Guid? BranchId { get; init; }
}

public sealed record FigureBranch
{
    public required Guid Id { get; init; }

    public int? HeadcountTarget { get; init; }

    // Everybody in post at this site, whether or not the caller reaches them.
    //
    // Counted apart from People on purpose. The other nine indicators are rates over
    // whoever the caller can see and are meaningful on a subset — a department-scoped
    // manager asking about attendance is asking about their own people's attendance.
    // Staffing is not like that: it is a fact about the site, and dividing the people
    // one caller happens to reach by the site's whole target reports a full branch as
    // a third staffed. That was B25.
    public int Posted { get; init; }
}

public sealed record FigureTask
{
    public required Guid AssigneeId { get; init; }

    // Null is ordinary — the form offers "No due date" — and a task due in no period
    // counts towards no period's completion and is never overdue.
    public DateOnly? DueOn { get; init; }

    public DateOnly? CompletedOn { get; init; }
}

public sealed record FigureDay
{
    public required Guid EmployeeId { get; init; }

    public required DateOnly Date { get; init; }

    public required AttendanceStatus Status { get; init; }
}

public sealed record FigureEnrolment
{
    public required Guid EmployeeId { get; init; }

    public required EnrollmentStatus Status { get; init; }

    public required DateOnly EnrolledOn { get; init; }

    public DateOnly? CompletedOn { get; init; }
}

public sealed record FigureDocument
{
    public required Guid EmployeeId { get; init; }

    // Verified by HR, or a check that came back clear. Anything still awaiting review,
    // rejected or flagged is held but not in order.
    public required bool IsAccepted { get; init; }

    public DateOnly? ExpiresOn { get; init; }
}

public sealed record FigureSickness
{
    public required Guid EmployeeId { get; init; }

    public required DateOnly Start { get; init; }

    // Null while somebody is still off, which runs the spell to the end of whatever
    // period is being measured rather than counting it as a single day.
    public DateOnly? End { get; init; }
}

public sealed record FigureTicket
{
    public required Guid EmployeeId { get; init; }

    public required bool IsOpen { get; init; }

    public required DateOnly OpenedOn { get; init; }

    public DateOnly? ResolvedOn { get; init; }
}

public sealed record FigureGrievance
{
    public required Guid EmployeeId { get; init; }

    public required bool IsOpen { get; init; }

    public required DateOnly RaisedOn { get; init; }
}

public sealed record FigureReview
{
    public required Guid EmployeeId { get; init; }

    // The calibrated rating where there is one, otherwise the manager's.
    public int? Rating { get; init; }

    // Null until the review is finished. An unfinished review has no rating to average.
    public DateOnly? CompletedOn { get; init; }
}

// The periods themselves.
//
// A port of periodRange, previousRange and trendBuckets in the frontend's
// src/lib/branches/performance.ts. The windows have to agree to the day: a dashboard
// and an emailed spreadsheet disagreeing by one day is a support ticket nobody can
// close, because both are right about a different fortnight.
public static class BranchFigurePeriods
{
    public const int WeeklyBuckets = 12;

    public const int MonthlyBuckets = 6;

    public static FigureRange Of(FigurePeriod period, DateOnly asOf) => new()
    {
        Start = period switch
        {
            // Inclusive of the reference day, so "last 7 days" is seven days and not
            // eight. Their subDays(end, 6), exactly.
            FigurePeriod.Last7Days => asOf.AddDays(-6),
            FigurePeriod.Last30Days => asOf.AddDays(-29),
            FigurePeriod.Last90Days => asOf.AddDays(-89),
            FigurePeriod.QuarterToDate => new DateOnly(asOf.Year, (((asOf.Month - 1) / 3) * 3) + 1, 1),
            _ => new DateOnly(asOf.Year, 1, 1),
        },
        End = asOf,
    };

    // The same-length window immediately before, for period-on-period change. Ends the
    // day before this one starts, so the two never share a day.
    public static FigureRange Previous(FigureRange range)
    {
        DateOnly end = range.Start.AddDays(-1);

        return new FigureRange { Start = end.AddDays(-(range.Days - 1)), End = end };
    }

    // Twelve weeks or six months ending on the reference day.
    //
    // The monthly grain steps back by calendar months and then takes the thirty days
    // before each step, which is what the frontend does. The buckets are therefore
    // thirty days long and not a calendar month — a trend line, not a ledger.
    public static IReadOnlyList<FigureRange> TrendBuckets(DateOnly asOf, FigureGrain grain)
    {
        List<FigureRange> buckets = [];

        if (grain == FigureGrain.Week)
        {
            for (int back = WeeklyBuckets - 1; back >= 0; back--)
            {
                DateOnly end = asOf.AddDays(-back * 7);

                buckets.Add(new FigureRange { Start = end.AddDays(-6), End = end });
            }

            return buckets;
        }

        for (int back = MonthlyBuckets - 1; back >= 0; back--)
        {
            DateOnly end = asOf.AddMonths(-back);

            buckets.Add(new FigureRange { Start = end.AddDays(-29), End = end });
        }

        return buckets;
    }
}

// The ten indicators.
//
// A port of computeKpis and performanceScore in src/lib/branches/performance.ts, which
// devaycon named as the source of truth. Every rule here is theirs unless a comment
// says otherwise, and the two places it knowingly differs are commented as such —
// those are the ones to ask about rather than to quietly resolve, because a number
// that disagrees with the screen it came from is worse than one that is merely
// debatable.
public static class BranchFigures
{
    public static readonly IReadOnlyList<BranchKpiDefinition> All =
    [
        new()
        {
            Kpi = BranchKpi.TaskCompletion,
            Label = "Task completion",
            Unit = KpiUnit.Percent,
            HigherIsBetter = true,
            Source = "Tasks due in the period that are done",
            DefaultTarget = 90m,
        },
        new()
        {
            Kpi = BranchKpi.OverdueTasks,
            Label = "Overdue tasks",
            Unit = KpiUnit.Count,
            HigherIsBetter = false,
            Source = "Tasks past their due date and not done",
            DefaultTarget = 2m,
        },
        new()
        {
            Kpi = BranchKpi.Attendance,
            Label = "Attendance rate",
            Unit = KpiUnit.Percent,
            HigherIsBetter = true,
            Source = "Days attended against days scheduled, leave excluded",
            DefaultTarget = 95m,
        },
        new()
        {
            Kpi = BranchKpi.Punctuality,
            Label = "Punctuality",
            Unit = KpiUnit.Percent,
            HigherIsBetter = true,
            Source = "Attended days without a late clock-in",
            DefaultTarget = 85m,
        },
        new()
        {
            Kpi = BranchKpi.Training,
            Label = "Employee training completion",
            Unit = KpiUnit.Percent,
            HigherIsBetter = true,
            Source = "Learning enrolments completed",
            DefaultTarget = 85m,
        },
        new()
        {
            Kpi = BranchKpi.Compliance,
            Label = "Compliance score",
            Unit = KpiUnit.Percent,
            HigherIsBetter = true,
            Source = "Verified, in-date employee documents and clear background checks",
            DefaultTarget = 90m,
        },
        new()
        {
            Kpi = BranchKpi.SicknessRate,
            Label = "Sickness absence rate",
            Unit = KpiUnit.Percent,
            HigherIsBetter = false,
            Source = "Sickness days as a share of working days",
            DefaultTarget = 3m,
        },
        new()
        {
            Kpi = BranchKpi.Issues,
            Label = "Outstanding issues",
            Unit = KpiUnit.Count,
            HigherIsBetter = false,
            Source = "Open helpdesk tickets and open grievances",
            DefaultTarget = 2m,
        },
        new()
        {
            Kpi = BranchKpi.Staffing,
            Label = "Staffing vs target",
            Unit = KpiUnit.Percent,
            HigherIsBetter = true,
            Source = "People posted against the branch headcount target",
            DefaultTarget = 100m,
        },
        new()
        {
            Kpi = BranchKpi.Rating,
            Label = "Average performance rating",
            Unit = KpiUnit.Rating,
            HigherIsBetter = true,
            Source = "Latest calibrated review rating (1–5)",
            DefaultTarget = 3.5m,
        },
    ];

    // The four that make up the headline score unless a company says otherwise. The
    // frontend's DEFAULT_SCORE_KPIS, in its order, because the order is what the
    // settings panel renders.
    public static readonly IReadOnlyList<BranchKpi> DefaultScoreKpis =
    [
        BranchKpi.TaskCompletion,
        BranchKpi.Compliance,
        BranchKpi.Training,
        BranchKpi.Attendance,
    ];

    private static readonly Dictionary<BranchKpi, BranchKpiDefinition> ByKpi =
        All.ToDictionary(definition => definition.Kpi);

    public static BranchKpiDefinition Definition(BranchKpi kpi) => ByKpi[kpi];

    public static IReadOnlyDictionary<BranchKpi, decimal> DefaultTargets() =>
        All.ToDictionary(definition => definition.Kpi, definition => definition.DefaultTarget);

    // The ten figures for one branch, or for several together when `branchId` is null.
    //
    // `scope` narrows the together-figure to a set of branches — the ones a caller
    // reaches. It is not an average of the branch figures and must not become one: the
    // numerator and denominator are summed across everybody in scope first, which is
    // the difference between "the company completed 33% of its tasks" and "the mean of
    // our branches' completion rates", and only the first survives a branch of two
    // people sitting beside a branch of two hundred.
    public static IReadOnlyDictionary<BranchKpi, decimal?> Compute(
        BranchFigureInput input,
        Guid? branchId,
        FigureRange range,
        IReadOnlyCollection<Guid>? scope = null)
    {
        HashSet<Guid> people = People(input, branchId, scope);

        return new Dictionary<BranchKpi, decimal?>
        {
            [BranchKpi.TaskCompletion] = TaskCompletion(input, people, range),
            [BranchKpi.OverdueTasks] = Overdue(input, people, range),
            [BranchKpi.Attendance] = Attendance(input, people, range),
            [BranchKpi.Punctuality] = Punctuality(input, people, range),
            [BranchKpi.Training] = Training(input, people, range),
            [BranchKpi.Compliance] = Compliance(input, people, range),
            [BranchKpi.SicknessRate] = SicknessRate(input, people, range),
            [BranchKpi.Issues] = Issues(input, people, range),
            [BranchKpi.Staffing] = Staffing(input, branchId, scope),
            [BranchKpi.Rating] = Rating(input, people, range),
        };
    }

    // Everybody in post at the branches in play, whether or not the caller reaches them.
    // A fact about the sites, which is what "staffing vs target" is asking about.
    public static int Posted(
        BranchFigureInput input,
        Guid? branchId,
        IReadOnlyCollection<Guid>? scope = null) =>
        Sites(input, branchId, scope).Sum(branch => branch.Posted);

    private static HashSet<Guid> People(
        BranchFigureInput input,
        Guid? branchId,
        IReadOnlyCollection<Guid>? scope) =>
        [
            .. input.People
                .Where(person => InScope(person.BranchId, branchId, scope))
                .Select(person => person.Id),
        ];

    private static IEnumerable<FigureBranch> Sites(
        BranchFigureInput input,
        Guid? branchId,
        IReadOnlyCollection<Guid>? scope) =>
        input.Branches.Where(branch => branchId is Guid only
            ? branch.Id == only
            : scope is null || scope.Contains(branch.Id));

    // The headline score: the mean attainment of the chosen indicators, 0–100.
    //
    // Counts are skipped because they have no natural ceiling — two overdue tasks is
    // not two per cent of anything — so a company whose score indicators are all counts
    // has no score, which is the honest answer.
    public static decimal? Score(
        IReadOnlyDictionary<BranchKpi, decimal?> values,
        IReadOnlyCollection<BranchKpi> kpis)
    {
        List<decimal> parts = [];

        foreach (BranchKpi kpi in kpis)
        {
            BranchKpiDefinition definition = Definition(kpi);

            if (definition.Unit == KpiUnit.Count
                || !values.TryGetValue(kpi, out decimal? value)
                || value is not decimal figure)
            {
                continue;
            }

            parts.Add(definition.Unit switch
            {
                KpiUnit.Rating => (figure / 5m) * 100m,

                // Lower-is-better percentages invert on a tenfold scale rather than as
                // 100 − v. Three per cent sickness absence is not a score of
                // ninety-seven: on a figure that is good at nought and alarming at ten,
                // subtracting it outright would make every branch look excellent.
                _ => definition.HigherIsBetter ? figure : Math.Max(0m, 100m - (figure * 10m)),
            });
        }

        return parts.Count == 0
            ? null
            : Math.Round(parts.Sum() / parts.Count, 1, MidpointRounding.AwayFromZero);
    }

    // Whether a figure meets its target, honouring the indicator's direction. Null when
    // there is no figure: an indicator with nothing behind it neither meets nor misses.
    public static bool? MeetsTarget(BranchKpi kpi, decimal? value, decimal target) =>
        value is not decimal figure
            ? null
            : Definition(kpi).HigherIsBetter ? figure >= target : figure <= target;

    // One decimal place, and null rather than nought when there is nothing to divide by.
    //
    // The null is the whole point and devaycon said so outright: a branch with no tasks
    // has no completion rate, and reporting nought would put it bottom of a ranking for
    // having nothing to do.
    public static decimal? Percent(int numerator, int denominator) =>
        denominator > 0
            ? Math.Round(numerator * 100m / denominator, 1, MidpointRounding.AwayFromZero)
            : null;

    private static bool InScope(Guid? branchId, Guid? wanted, IReadOnlyCollection<Guid>? scope)
    {
        if (wanted is Guid only)
        {
            return branchId == only;
        }

        // No scope at all is the whole company, posted or not. A scope is a list of
        // branches, so somebody posted to none of them is outside it.
        return scope is null || (branchId is Guid posted && scope.Contains(posted));
    }

    // Tasks due in the period that were done by the end of it.
    //
    // As at the period end, not as things stand now. Reading the current status would
    // let a task finished in November improve the figures for March, so a trend line
    // rewrites its own history every time somebody clears old work. devaycon asked for
    // this explicitly in #37 and it is the right answer: a closed period should not move.
    public static int Completed(
        BranchFigureInput input,
        Guid? branchId,
        FigureRange range,
        IReadOnlyCollection<Guid>? scope = null) =>
        Completed(input, People(input, branchId, scope), range);

    private static int Completed(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range) =>
        input.Tasks.Count(task => people.Contains(task.AssigneeId)
            && task.DueOn is DateOnly day
            && range.Covers(day)
            && DoneBy(task, range.End));

    private static decimal? TaskCompletion(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        int due = input.Tasks.Count(task => people.Contains(task.AssigneeId)
            && task.DueOn is DateOnly day
            && range.Covers(day));

        return Percent(Completed(input, people, range), due);
    }

    // A stock as at the period end, not a flow through it: everything past its date and
    // not yet done at that point, however long ago it was raised. Strictly before the
    // closing day, so a task due on the last day of the period is not yet late.
    private static decimal Overdue(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range) =>
        input.Tasks.Count(task => people.Contains(task.AssigneeId)
            && task.DueOn is DateOnly day
            && day < range.End
            && !DoneBy(task, range.End));

    private static bool DoneBy(FigureTask task, DateOnly end) =>
        task.CompletedOn is DateOnly done && done <= end;

    private static decimal? Attendance(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        List<FigureDay> counted = Counted(input, people, range);

        return Percent(counted.Count(day => Attended(day.Status)), counted.Count);
    }

    private static decimal? Punctuality(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        List<FigureDay> attended =
        [
            .. Counted(input, people, range).Where(day => Attended(day.Status)),
        ];

        return Percent(
            attended.Count(day => day.Status != AttendanceStatus.Late),
            attended.Count);
    }

    // Scheduled days that can be judged.
    //
    // Leave is out: a booked day off is neither attended nor missed, and counting it as
    // an absence is the bug that has people disciplined for taking their holiday.
    //
    // So is a day still running. Somebody who starts at ten is not absent at nine, and
    // including today's unpunched morning would drop every branch's attendance for the
    // first hours of every day.
    private static List<FigureDay> Counted(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range) =>
        [
            .. input.Days.Where(day => people.Contains(day.EmployeeId)
                && range.Covers(day.Date)
                && day.Status is not AttendanceStatus.OnLeave
                    and not AttendanceStatus.NotClockedIn),
        ];

    private static bool Attended(AttendanceStatus status) =>
        status is AttendanceStatus.Present
            or AttendanceStatus.Late
            or AttendanceStatus.EarlyDeparture;

    private static decimal? Training(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        List<FigureEnrolment> open =
        [
            .. input.Enrolments.Where(enrolment => people.Contains(enrolment.EmployeeId)
                && enrolment.EnrolledOn <= range.End),
        ];

        // Knowingly stricter than the frontend. Their current period trusts the status
        // whatever the completion date says, to work around seeded completions dated
        // after the bundle's reference date; against real records that would report a
        // course as finished before anybody finished it. Asked about in Response.md
        // rather than resolved here, because on their demo data the two differ.
        return Percent(
            open.Count(enrolment => enrolment.Status == EnrollmentStatus.Completed
                && enrolment.CompletedOn is DateOnly done
                && done <= range.End),
            open.Count);
    }

    private static decimal? Compliance(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        List<FigureDocument> held =
        [
            .. input.Documents.Where(document => people.Contains(document.EmployeeId)),
        ];

        return Percent(
            held.Count(document => document.IsAccepted
                && (document.ExpiresOn is not DateOnly expiry || expiry >= range.End)),
            held.Count);
    }

    private static decimal? SicknessRate(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        // Capacity is everybody's scheduled days, leave included — the frontend's
        // people × working days. Taken from the scheduled days rather than from
        // Monday-to-Friday, so a company on a compressed week is measured against the
        // week it actually works. For the standard schedule the two agree exactly.
        HashSet<(Guid Person, DateOnly Day)> working =
        [
            .. input.Days
                .Where(day => people.Contains(day.EmployeeId) && range.Covers(day.Date))
                .Select(day => (day.EmployeeId, day.Date)),
        ];

        int sick = input.Sickness
            .Where(spell => people.Contains(spell.EmployeeId))
            .Sum(spell => Sick(spell, range, working));

        return Percent(sick, working.Count);
    }

    // Working days of one spell that fall inside the period. An open spell is still
    // running, so it reaches the end of the period rather than counting as one day.
    private static int Sick(
        FigureSickness spell,
        FigureRange range,
        HashSet<(Guid Person, DateOnly Day)> working)
    {
        DateOnly from = spell.Start > range.Start ? spell.Start : range.Start;
        DateOnly to = spell.End is DateOnly ended && ended < range.End ? ended : range.End;

        if (from > to)
        {
            return 0;
        }

        int days = 0;

        for (DateOnly day = from; day <= to; day = day.AddDays(1))
        {
            if (working.Contains((spell.EmployeeId, day)))
            {
                days++;
            }
        }

        return days;
    }

    // Open tickets and open grievances as they stood at the period end.
    //
    // A ticket closed after the period was open during it, which is why the resolution
    // date is read rather than only the current status — otherwise last month's report
    // improves every time somebody clears a backlog.
    private static decimal Issues(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range) =>
        input.Tickets.Count(ticket => people.Contains(ticket.EmployeeId)
            && ticket.OpenedOn <= range.End
            && (ticket.IsOpen
                || (ticket.ResolvedOn is DateOnly resolved && resolved > range.End)))
        + input.Grievances.Count(grievance => people.Contains(grievance.EmployeeId)
            && grievance.RaisedOn <= range.End
            && grievance.IsOpen);

    private static decimal? Staffing(
        BranchFigureInput input,
        Guid? branchId,
        IReadOnlyCollection<Guid>? scope)
    {
        int target = Sites(input, branchId, scope).Sum(branch => branch.HeadcountTarget ?? 0);

        if (target <= 0)
        {
            return null;
        }

        // Both halves from the site, never a reach-filtered numerator over a whole-site
        // denominator. That mismatch was B25.
        int headcount = Posted(input, branchId, scope);

        // Capped: a branch of twelve against a target of ten is fully staffed, not
        // twenty per cent better than fully staffed, and letting it exceed a hundred
        // would let overstaffing pull a headline score above what any indicator means.
        return Math.Min(
            100m,
            Math.Round(headcount * 100m / target, 1, MidpointRounding.AwayFromZero));
    }

    private static decimal? Rating(
        BranchFigureInput input,
        HashSet<Guid> people,
        FigureRange range)
    {
        Dictionary<Guid, FigureReview> latest = [];

        foreach (FigureReview review in input.Reviews)
        {
            if (!people.Contains(review.EmployeeId)
                || review.CompletedOn is not DateOnly completed
                || completed > range.End)
            {
                continue;
            }

            if (!latest.TryGetValue(review.EmployeeId, out FigureReview? held)
                || held.CompletedOn < completed)
            {
                latest[review.EmployeeId] = review;
            }
        }

        List<int> ratings =
        [
            .. latest.Values
                .Where(review => review.Rating is not null)
                .Select(review => review.Rating!.Value),
        ];

        // Two decimals, not one: a rating runs one to five, so a tenth is a twentieth of
        // the scale and the difference between 3.7 and 3.75 is a conversation.
        return ratings.Count == 0
            ? null
            : Math.Round((decimal)ratings.Sum() / ratings.Count, 2, MidpointRounding.AwayFromZero);
    }
}
