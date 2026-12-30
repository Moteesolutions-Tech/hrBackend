using Motee.Domain.Attendance;
using Motee.Domain.Branches;
using Motee.Domain.Learning;

namespace Motee.Tests.Branches;

// The frontend's own fixture, with the figures their engine produces.
//
// Supplied in response.md #37 after we took the indicators over from the browser, and
// worked out by hand on their side before being checked against their code. It is the
// only test here that can catch the two engines drifting apart, because every other one
// asserts a rule we chose ourselves — and a rule we got wrong is a rule we would also
// write a passing test for.
//
// The records are made up, and deliberately so: two branches of different sizes, so the
// together-figure cannot be an average; a task completed after its due date and another
// completed before; a document expiring on the closing day and one the day before; a
// review completed the day after the period; and two scores landing exactly on a half,
// which pin the rounding.
//
// Nothing here is rewritten to make it pass. If this fails, one of the two engines is
// wrong and which one is a conversation, not an edit.
public class BranchFigureReconciliationTests
{
    private static readonly FigureRange Period = new()
    {
        Start = new DateOnly(2025, 10, 17),
        End = new DateOnly(2025, 11, 15),
    };

    private static readonly Guid BranchA = Guid.Parse("a0000000-0000-4000-8000-000000000001");

    private static readonly Guid BranchB = Guid.Parse("a0000000-0000-4000-8000-000000000002");

    private static Guid Person(int number) =>
        Guid.Parse($"e0000000-0000-4000-8000-{number:D12}");

    // Their expected figures, verbatim.
    public static TheoryData<string, BranchKpi, decimal?> Expected =>
        new()
        {
            { "A", BranchKpi.TaskCompletion, 50m },
            { "A", BranchKpi.OverdueTasks, 2m },
            { "A", BranchKpi.Attendance, 96.7m },
            { "A", BranchKpi.Punctuality, 96.6m },
            { "A", BranchKpi.Training, 66.7m },
            { "A", BranchKpi.Compliance, 60m },
            { "A", BranchKpi.SicknessRate, 4.8m },
            { "A", BranchKpi.Issues, 2m },
            { "A", BranchKpi.Staffing, 75m },
            { "A", BranchKpi.Rating, 3.5m },

            { "B", BranchKpi.TaskCompletion, 100m },
            { "B", BranchKpi.OverdueTasks, 0m },
            { "B", BranchKpi.Attendance, 97.6m },
            { "B", BranchKpi.Punctuality, 97.6m },
            { "B", BranchKpi.Training, 50m },
            { "B", BranchKpi.Compliance, 50m },
            { "B", BranchKpi.SicknessRate, 0m },
            { "B", BranchKpi.Issues, 1m },
            { "B", BranchKpi.Staffing, 100m },
            { "B", BranchKpi.Rating, 5m },

            { "together", BranchKpi.TaskCompletion, 60m },
            { "together", BranchKpi.OverdueTasks, 2m },
            { "together", BranchKpi.Attendance, 97.1m },
            { "together", BranchKpi.Punctuality, 97m },
            { "together", BranchKpi.Training, 60m },
            { "together", BranchKpi.Compliance, 57.1m },
            { "together", BranchKpi.SicknessRate, 2.9m },
            { "together", BranchKpi.Issues, 3m },
            { "together", BranchKpi.Staffing, 83.3m },
            { "together", BranchKpi.Rating, 4m },
        };

    [Theory]
    [MemberData(nameof(Expected))]
    public void OurFiguresMatchTheirs(string site, BranchKpi kpi, decimal? expected)
    {
        Assert.Equal(expected, Figures(site)[kpi]);
    }

    // The two halves they flagged as rounding checks: 68.35 and 68.55, both exactly on a
    // half. Decimal arithmetic rounds these away from zero; floating point would not
    // necessarily, which is why the score is computed in decimal throughout.
    [Theory]
    [InlineData("A", 68.4)]
    [InlineData("B", 74.4)]
    [InlineData("together", 68.6)]
    public void OurScoresMatchTheirs(string site, double expected)
    {
        Assert.Equal(
            (decimal)expected,
            BranchFigures.Score(Figures(site), BranchFigures.DefaultScoreKpis));
    }

    [Theory]
    [InlineData("A", 2)]
    [InlineData("B", 1)]
    [InlineData("together", 3)]
    public void OurCompletedTaskCountsMatchTheirs(string site, int expected)
    {
        Assert.Equal(
            expected,
            site == "together"
                ? BranchFigures.Completed(Input(), null, Period, [BranchA, BranchB])
                : BranchFigures.Completed(Input(), site == "A" ? BranchA : BranchB, Period));
    }

    private static IReadOnlyDictionary<BranchKpi, decimal?> Figures(string site) =>
        site == "together"
            ? BranchFigures.Compute(Input(), null, Period, [BranchA, BranchB])
            : BranchFigures.Compute(Input(), site == "A" ? BranchA : BranchB, Period);

    private static BranchFigureInput Input() => new()
    {
        People =
        [
            new FigurePerson { Id = Person(1), BranchId = BranchA },
            new FigurePerson { Id = Person(2), BranchId = BranchA },
            new FigurePerson { Id = Person(3), BranchId = BranchA },
            new FigurePerson { Id = Person(4), BranchId = BranchB },
            new FigurePerson { Id = Person(5), BranchId = BranchB },
        ],
        Branches =
        [
            new FigureBranch { Id = BranchA, HeadcountTarget = 4, Posted = 3 },
            new FigureBranch { Id = BranchB, HeadcountTarget = 2, Posted = 2 },
        ],
        Tasks =
        [
            Task(1, "2025-10-20", "2025-10-20"),

            // Done, but five days after it was due and still inside the period.
            Task(1, "2025-11-03", "2025-11-05"),
            Task(2, "2025-11-10", null),

            // Due before the period opened and never done: overdue, but outside the
            // completion rate, which only counts tasks due inside the period.
            Task(3, "2025-09-30", null),

            // Due on the closing day, so not yet late.
            Task(3, "2025-11-15", null),

            // Finished the day before it was due, on the day the period opens.
            Task(4, "2025-10-17", "2025-10-16"),
            Task(4, "2025-10-16", "2025-10-16"),
            Task(5, "2025-11-20", null),
        ],
        Days = [.. Days()],
        Enrolments =
        [
            Enrolment(1, "2025-08-01", "2025-09-01"),
            Enrolment(2, "2025-10-01", null),
            Enrolment(3, "2025-10-20", "2025-11-15"),
            Enrolment(4, "2025-11-01", null),
            Enrolment(5, "2025-07-01", "2025-07-20"),

            // Enrolled the day after the period closed, so it is not open yet.
            Enrolment(5, "2025-11-16", null),
        ],
        Documents =
        [
            Document(1, accepted: true, null),

            // Expired the day before the period closed.
            Document(1, accepted: true, "2025-11-14"),

            // Expires on the closing day itself, which still counts.
            Document(2, accepted: true, "2025-11-15"),
            Document(3, accepted: false, null),
            Document(4, accepted: true, "2027-01-01"),

            // Background checks, summed into the same percentage.
            Document(2, accepted: true, "2026-06-30"),
            Document(4, accepted: false, null),
        ],
        Sickness =
        [
            new FigureSickness
            {
                EmployeeId = Person(3),
                Start = new DateOnly(2025, 11, 6),
                End = new DateOnly(2025, 11, 10),
            },
        ],
        Tickets =
        [
            Ticket(1, "2025-10-01", open: true, null),

            // Closed inside the period, so it was not outstanding at the end of it.
            Ticket(2, "2025-10-25", open: false, "2025-11-01"),

            // Closed after the period: open as at the closing day.
            Ticket(2, "2025-11-10", open: false, "2025-11-18"),

            // Raised after the period closed.
            Ticket(5, "2025-11-16", open: true, null),
        ],
        Grievances =
        [
            Grievance(4, "2025-11-02", open: true),
            Grievance(3, "2025-10-05", open: false),
        ],
        Reviews =
        [
            Review(1, "2025-03-31", 3),

            // Later, so this is the one that counts for them.
            Review(1, "2025-09-30", 4),
            Review(2, "2025-09-30", 3),
            Review(4, "2025-09-30", 5),

            // Completed the day after the period closed.
            Review(5, "2025-11-16", 2),
        ],
    };

    // "Everybody is present on every weekday in the period, except on the days listed.
    // Weekends have no attendance." Their wording, and the Monday-to-Friday week their
    // engine assumes — which is also what a scheduled day resolves to here.
    private static IEnumerable<FigureDay> Days()
    {
        Dictionary<(int Person, DateOnly Day), AttendanceStatus> except = new()
        {
            [(1, new DateOnly(2025, 10, 21))] = AttendanceStatus.Late,
            [(1, new DateOnly(2025, 11, 4))] = AttendanceStatus.Late,
            [(2, new DateOnly(2025, 10, 28))] = AttendanceStatus.Absent,
            [(2, new DateOnly(2025, 10, 29))] = AttendanceStatus.Absent,
            [(3, new DateOnly(2025, 11, 6))] = AttendanceStatus.OnLeave,
            [(3, new DateOnly(2025, 11, 7))] = AttendanceStatus.OnLeave,
            [(3, new DateOnly(2025, 11, 10))] = AttendanceStatus.OnLeave,
            [(5, new DateOnly(2025, 10, 23))] = AttendanceStatus.Late,
            [(5, new DateOnly(2025, 11, 14))] = AttendanceStatus.Absent,
        };

        for (int person = 1; person <= 5; person++)
        {
            for (DateOnly day = Period.Start; day <= Period.End; day = day.AddDays(1))
            {
                if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                {
                    continue;
                }

                yield return new FigureDay
                {
                    EmployeeId = Person(person),
                    Date = day,
                    Status = except.GetValueOrDefault(
                        (person, day), AttendanceStatus.Present),
                };
            }
        }
    }

    private static FigureTask Task(int person, string dueOn, string? completedOn) => new()
    {
        AssigneeId = Person(person),
        DueOn = DateOnly.Parse(dueOn),
        CompletedOn = completedOn is null ? null : DateOnly.Parse(completedOn),
    };

    private static FigureEnrolment Enrolment(int person, string enrolledOn, string? completedOn) =>
        new()
        {
            EmployeeId = Person(person),
            Status = completedOn is null
                ? EnrollmentStatus.InProgress
                : EnrollmentStatus.Completed,
            EnrolledOn = DateOnly.Parse(enrolledOn),
            CompletedOn = completedOn is null ? null : DateOnly.Parse(completedOn),
        };

    private static FigureDocument Document(int person, bool accepted, string? expiresOn) => new()
    {
        EmployeeId = Person(person),
        IsAccepted = accepted,
        ExpiresOn = expiresOn is null ? null : DateOnly.Parse(expiresOn),
    };

    private static FigureTicket Ticket(int person, string openedOn, bool open, string? resolvedOn) =>
        new()
        {
            EmployeeId = Person(person),
            IsOpen = open,
            OpenedOn = DateOnly.Parse(openedOn),
            ResolvedOn = resolvedOn is null ? null : DateOnly.Parse(resolvedOn),
        };

    private static FigureGrievance Grievance(int person, string raisedOn, bool open) => new()
    {
        EmployeeId = Person(person),
        IsOpen = open,
        RaisedOn = DateOnly.Parse(raisedOn),
    };

    private static FigureReview Review(int person, string completedOn, int rating) => new()
    {
        EmployeeId = Person(person),
        Rating = rating,
        CompletedOn = DateOnly.Parse(completedOn),
    };
}
