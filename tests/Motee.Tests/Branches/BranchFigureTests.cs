using Motee.Domain.Attendance;
using Motee.Domain.Branches;
using Motee.Domain.Learning;

namespace Motee.Tests.Branches;

// The ten indicators, as the frontend's own engine computes them.
//
// This is a port, not a reimplementation: src/lib/branches/performance.ts is the source
// of truth devaycon named, and the point of these tests is that the two agree. Where a
// case below cites a figure — 40% sickness, 17 October — it is a figure their own
// performance.test.ts asserts, so a divergence fails here rather than being discovered
// by somebody comparing a dashboard against an emailed spreadsheet.
//
// Pure domain throughout: no fixture, no database. The service's job is to load records
// and hand them over, and the arithmetic is decided here where it can be read.
public class BranchFigureTests
{
    private static readonly Guid Branch = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly Guid Person = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static readonly Guid Colleague = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static FigureRange Range(string start, string end) =>
        new() { Start = DateOnly.Parse(start), End = DateOnly.Parse(end) };

    private static BranchFigureInput Input(
        IEnumerable<FigurePerson>? people = null,
        IEnumerable<FigureBranch>? branches = null,
        IEnumerable<FigureTask>? tasks = null,
        IEnumerable<FigureDay>? days = null,
        IEnumerable<FigureEnrolment>? enrolments = null,
        IEnumerable<FigureDocument>? documents = null,
        IEnumerable<FigureSickness>? sickness = null,
        IEnumerable<FigureTicket>? tickets = null,
        IEnumerable<FigureGrievance>? grievances = null,
        IEnumerable<FigureReview>? reviews = null) =>
        new()
        {
            People = [.. people ?? [new FigurePerson { Id = Person, BranchId = Branch }]],
            Branches = [.. branches ?? [new FigureBranch { Id = Branch }]],
            Tasks = [.. tasks ?? []],
            Days = [.. days ?? []],
            Enrolments = [.. enrolments ?? []],
            Documents = [.. documents ?? []],
            Sickness = [.. sickness ?? []],
            Tickets = [.. tickets ?? []],
            Grievances = [.. grievances ?? []],
            Reviews = [.. reviews ?? []],
        };

    // ── Periods ──────────────────────────────────────────────────────────────

    // Their own assertion, verbatim: periodRange("30d", "2025-11-15") starts on the 17th
    // of October, and the previous window is the thirty days before that.
    [Fact]
    public void ThirtyDayPeriodEndsOnTheReferenceDate()
    {
        FigureRange range = BranchFigurePeriods.Of(FigurePeriod.Last30Days, new DateOnly(2025, 11, 15));

        Assert.Equal(new DateOnly(2025, 10, 17), range.Start);
        Assert.Equal(new DateOnly(2025, 11, 15), range.End);
        Assert.Equal(30, range.Days);
    }

    [Fact]
    public void PreviousPeriodSitsDirectlyBeforeTheCurrentOne()
    {
        FigureRange previous = BranchFigurePeriods.Previous(Range("2025-10-17", "2025-11-15"));

        Assert.Equal(new DateOnly(2025, 9, 17), previous.Start);
        Assert.Equal(new DateOnly(2025, 10, 16), previous.End);
    }

    [Theory]
    [InlineData(FigurePeriod.Last7Days, "2025-11-09")]
    [InlineData(FigurePeriod.Last30Days, "2025-10-17")]
    [InlineData(FigurePeriod.Last90Days, "2025-08-18")]
    [InlineData(FigurePeriod.QuarterToDate, "2025-10-01")]
    [InlineData(FigurePeriod.YearToDate, "2025-01-01")]
    public void EveryPresetStartsWhereTheFrontendStartsIt(FigurePeriod preset, string start)
    {
        FigureRange range = BranchFigurePeriods.Of(preset, new DateOnly(2025, 11, 15));

        Assert.Equal(DateOnly.Parse(start), range.Start);
    }

    [Fact]
    public void WeeklyTrendBucketsAreTwelveSevenDayWindowsEndingToday()
    {
        IReadOnlyList<FigureRange> buckets =
            BranchFigurePeriods.TrendBuckets(new DateOnly(2025, 11, 15), FigureGrain.Week);

        Assert.Equal(12, buckets.Count);
        Assert.All(buckets, bucket => Assert.Equal(7, bucket.Days));
        Assert.Equal(new DateOnly(2025, 11, 15), buckets[^1].End);
        Assert.Equal(new DateOnly(2025, 8, 30), buckets[0].End);
    }

    [Fact]
    public void MonthlyTrendBucketsAreSixThirtyDayWindows()
    {
        IReadOnlyList<FigureRange> buckets =
            BranchFigurePeriods.TrendBuckets(new DateOnly(2025, 11, 15), FigureGrain.Month);

        Assert.Equal(6, buckets.Count);
        Assert.All(buckets, bucket => Assert.Equal(30, bucket.Days));
        Assert.Equal(new DateOnly(2025, 11, 15), buckets[^1].End);
        Assert.Equal(new DateOnly(2025, 6, 15), buckets[0].End);
    }

    // ── Nothing is not nought ────────────────────────────────────────────────

    // devaycon's own rule, and the reason every indicator is nullable: a branch with no
    // tasks has no task completion, which is not the same as completing none of them.
    [Fact]
    public void AnIndicatorWithNoRecordsBehindItIsNull()
    {
        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(Input(), Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Null(values[BranchKpi.TaskCompletion]);
        Assert.Null(values[BranchKpi.Attendance]);
        Assert.Null(values[BranchKpi.Punctuality]);
        Assert.Null(values[BranchKpi.Training]);
        Assert.Null(values[BranchKpi.Compliance]);
        Assert.Null(values[BranchKpi.SicknessRate]);
        Assert.Null(values[BranchKpi.Staffing]);
        Assert.Null(values[BranchKpi.Rating]);
    }

    // The two counts are the exception: no open tickets is nought open tickets.
    [Fact]
    public void CountsAreNoughtRatherThanNullWhenThereIsNothingOutstanding()
    {
        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(Input(), Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(0m, values[BranchKpi.OverdueTasks]);
        Assert.Equal(0m, values[BranchKpi.Issues]);
    }

    [Fact]
    public void EveryIndicatorIsAnsweredExactlyOnce()
    {
        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(Input(), Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(Enum.GetValues<BranchKpi>().Length, values.Count);
        Assert.All(Enum.GetValues<BranchKpi>(), kpi => Assert.True(values.ContainsKey(kpi)));
    }

    // ── Task completion and overdue tasks ────────────────────────────────────

    [Fact]
    public void TaskCompletionIsTasksDueInThePeriodThatAreDone()
    {
        BranchFigureInput input = Input(tasks:
        [
            new FigureTask
            {
                AssigneeId = Person,
                DueOn = new DateOnly(2025, 11, 11),
                CompletedOn = new DateOnly(2025, 11, 11),
            },
            new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 11, 12) },
            new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 11, 13) },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(33.3m, values[BranchKpi.TaskCompletion]);
    }

    // A task with no due date is on somebody's list for ever and is due in no period.
    [Fact]
    public void ATaskWithNoDueDateCountsTowardsNothing()
    {
        BranchFigureInput input = Input(tasks:
            [new FigureTask { AssigneeId = Person, CompletedOn = null }]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Null(values[BranchKpi.TaskCompletion]);
        Assert.Equal(0m, values[BranchKpi.OverdueTasks]);
    }

    // A stock, not a flow: everything still open and past its date as at the period end,
    // however long ago it was raised. Their `t.dueDate < range.end`, strictly.
    [Fact]
    public void OverdueTasksCountEverythingStillOpenBeforeThePeriodEnd()
    {
        BranchFigureInput input = Input(tasks:
        [
            new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 1, 6) },
            new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 11, 13) },

            // Due on the closing day itself is not yet overdue.
            new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 11, 14) },

            // Done, so not overdue however late it was.
            new FigureTask
            {
                AssigneeId = Person,
                DueOn = new DateOnly(2025, 2, 3),
                CompletedOn = new DateOnly(2025, 3, 1),
            },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(2m, values[BranchKpi.OverdueTasks]);
    }

    // Read as at the period end, not as things stand now. A task due in March and
    // finished in November was not done in March, and counting it would have a closed
    // period's figures improve every time somebody clears old work — so a trend line
    // rewrites its own history. devaycon asked for this in #37.
    [Fact]
    public void ATaskFinishedAfterThePeriodWasNotDoneDuringIt()
    {
        BranchFigureInput input = Input(tasks:
        [
            new FigureTask
            {
                AssigneeId = Person,
                DueOn = new DateOnly(2025, 11, 11),
                CompletedOn = new DateOnly(2025, 12, 20),
            },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(0m, values[BranchKpi.TaskCompletion]);
        Assert.Equal(1m, values[BranchKpi.OverdueTasks]);
    }

    // Late but inside the period is still done. The two tests together are the whole
    // rule: the completion date is compared against the period's end, not against the
    // task's own due date.
    [Fact]
    public void ATaskFinishedLateButInsideThePeriodCounts()
    {
        BranchFigureInput input = Input(tasks:
        [
            new FigureTask
            {
                AssigneeId = Person,
                DueOn = new DateOnly(2025, 11, 11),
                CompletedOn = new DateOnly(2025, 11, 13),
            },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(100m, values[BranchKpi.TaskCompletion]);
        Assert.Equal(0m, values[BranchKpi.OverdueTasks]);
    }

    [Fact]
    public void CompletedTasksAreCountedAsWellAsRated()
    {
        BranchFigureInput input = Input(tasks:
        [
            new FigureTask
            {
                AssigneeId = Person,
                DueOn = new DateOnly(2025, 11, 11),
                CompletedOn = new DateOnly(2025, 11, 11),
            },
            new FigureTask
            {
                AssigneeId = Person,
                DueOn = new DateOnly(2025, 11, 12),
                CompletedOn = new DateOnly(2025, 11, 12),
            },
            new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 11, 13) },
        ]);

        FigureRange range = Range("2025-11-10", "2025-11-14");

        Assert.Equal(2, BranchFigures.Completed(input, Branch, range));
        Assert.Equal(66.7m, BranchFigures.Compute(input, Branch, range)[BranchKpi.TaskCompletion]);
    }

    [Fact]
    public void AnotherBranchesTasksAreNoneOfThisBranchesBusiness()
    {
        BranchFigureInput input = Input(
            people:
            [
                new FigurePerson { Id = Person, BranchId = Branch },
                new FigurePerson { Id = Colleague, BranchId = Other },
            ],
            branches: [new FigureBranch { Id = Branch }, new FigureBranch { Id = Other }],
            tasks:
            [
                new FigureTask
                {
                    AssigneeId = Person,
                    DueOn = new DateOnly(2025, 11, 11),
                    CompletedOn = new DateOnly(2025, 11, 11),
                },
                new FigureTask { AssigneeId = Colleague, DueOn = new DateOnly(2025, 11, 11) },
            ]);

        FigureRange range = Range("2025-11-10", "2025-11-14");

        Assert.Equal(100m, BranchFigures.Compute(input, Branch, range)[BranchKpi.TaskCompletion]);
        Assert.Equal(0m, BranchFigures.Compute(input, Other, range)[BranchKpi.TaskCompletion]);
    }

    // ── Attendance and punctuality ───────────────────────────────────────────

    // Leave is out of the denominator entirely — a booked day off is neither attended nor
    // missed. Absence is in it, which is the whole point of the indicator.
    [Fact]
    public void AttendanceIsAttendedDaysOverScheduledDaysWithLeaveExcluded()
    {
        BranchFigureInput input = Input(days:
        [
            Day("2025-11-10", AttendanceStatus.Present),
            Day("2025-11-11", AttendanceStatus.Late),
            Day("2025-11-12", AttendanceStatus.OnLeave),
            Day("2025-11-13", AttendanceStatus.Absent),
            Day("2025-11-14", AttendanceStatus.Present),
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        // Four days counted, three attended.
        Assert.Equal(75m, values[BranchKpi.Attendance]);
    }

    [Fact]
    public void PunctualityIsAttendedDaysWithoutALateArrival()
    {
        BranchFigureInput input = Input(days:
        [
            Day("2025-11-10", AttendanceStatus.Present),
            Day("2025-11-11", AttendanceStatus.Late),
            Day("2025-11-12", AttendanceStatus.EarlyDeparture),
            Day("2025-11-13", AttendanceStatus.Absent),
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        // Three attended, one of them late. An absence is not an attended day, so it is
        // outside punctuality altogether.
        Assert.Equal(66.7m, values[BranchKpi.Punctuality]);
    }

    // A day still running has nobody to judge: it is neither an absence nor an arrival.
    [Fact]
    public void ADayNotYetClockedIntoIsNotCountedEitherWay()
    {
        BranchFigureInput input = Input(days:
        [
            Day("2025-11-10", AttendanceStatus.Present),
            Day("2025-11-14", AttendanceStatus.NotClockedIn),
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(100m, values[BranchKpi.Attendance]);
        Assert.Equal(100m, values[BranchKpi.Punctuality]);
    }

    [Fact]
    public void OnlyDaysInsideThePeriodAreCounted()
    {
        BranchFigureInput input = Input(days:
        [
            Day("2025-11-07", AttendanceStatus.Absent),
            Day("2025-11-10", AttendanceStatus.Present),
            Day("2025-11-17", AttendanceStatus.Absent),
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(100m, values[BranchKpi.Attendance]);
    }

    // ── Training ─────────────────────────────────────────────────────────────

    // Enrolled on or before the period end, so a course somebody was put on afterwards
    // does not retrospectively drag an earlier month down.
    [Fact]
    public void TrainingIsCompletedEnrolmentsOverEnrolmentsOpenByThePeriodEnd()
    {
        BranchFigureInput input = Input(enrolments:
        [
            new FigureEnrolment
            {
                EmployeeId = Person,
                Status = EnrollmentStatus.Completed,
                EnrolledOn = new DateOnly(2025, 10, 1),
                CompletedOn = new DateOnly(2025, 11, 3),
            },
            new FigureEnrolment
            {
                EmployeeId = Person,
                Status = EnrollmentStatus.InProgress,
                EnrolledOn = new DateOnly(2025, 10, 1),
            },
            new FigureEnrolment
            {
                EmployeeId = Person,
                Status = EnrollmentStatus.Completed,
                EnrolledOn = new DateOnly(2025, 12, 1),
                CompletedOn = new DateOnly(2025, 12, 2),
            },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(50m, values[BranchKpi.Training]);
    }

    // The divergence from their engine, made deliberate and visible. Their current period
    // trusts the enrolment's status whatever the completion date says, to work around
    // seeded completions dated in the future. Against real records a completion dated
    // after the period has not happened yet, and counting it would report a course as
    // finished before anybody finished it.
    [Fact]
    public void ACompletionDatedAfterThePeriodHasNotHappenedYet()
    {
        BranchFigureInput input = Input(enrolments:
        [
            new FigureEnrolment
            {
                EmployeeId = Person,
                Status = EnrollmentStatus.Completed,
                EnrolledOn = new DateOnly(2025, 11, 1),
                CompletedOn = new DateOnly(2026, 1, 9),
            },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(0m, values[BranchKpi.Training]);
    }

    // ── Compliance ───────────────────────────────────────────────────────────

    [Fact]
    public void ComplianceCountsAcceptedDocumentsStillInDateAtThePeriodEnd()
    {
        BranchFigureInput input = Input(documents:
        [
            new FigureDocument { EmployeeId = Person, IsAccepted = true },
            new FigureDocument
            {
                EmployeeId = Person,
                IsAccepted = true,
                ExpiresOn = new DateOnly(2025, 11, 14),
            },
            new FigureDocument
            {
                EmployeeId = Person,
                IsAccepted = true,
                ExpiresOn = new DateOnly(2025, 11, 13),
            },
            new FigureDocument { EmployeeId = Person, IsAccepted = false },
        ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        // Four held: one with no expiry, one expiring on the closing day, one already
        // expired, one never accepted. Two of the four count.
        Assert.Equal(50m, values[BranchKpi.Compliance]);
    }

    // ── Sickness ─────────────────────────────────────────────────────────────

    // Their own fixture: a spell from Friday 7 to Tuesday 11 November against the week of
    // the 10th to the 14th. Five working days of capacity, two of them sick.
    [Fact]
    public void SicknessCountsOnlyWorkingDaysInsideThePeriod()
    {
        BranchFigureInput input = Input(
            days:
            [
                Day("2025-11-10", AttendanceStatus.Absent),
                Day("2025-11-11", AttendanceStatus.Absent),
                Day("2025-11-12", AttendanceStatus.Present),
                Day("2025-11-13", AttendanceStatus.Present),
                Day("2025-11-14", AttendanceStatus.Present),
            ],
            sickness:
            [
                new FigureSickness
                {
                    EmployeeId = Person,
                    Start = new DateOnly(2025, 11, 7),
                    End = new DateOnly(2025, 11, 11),
                },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(40m, values[BranchKpi.SicknessRate]);
    }

    // An open spell is still running, so it reaches the end of the period.
    [Fact]
    public void AnOpenEndedSpellRunsToThePeriodEnd()
    {
        BranchFigureInput input = Input(
            days:
            [
                Day("2025-11-10", AttendanceStatus.Present),
                Day("2025-11-11", AttendanceStatus.Present),
                Day("2025-11-12", AttendanceStatus.Absent),
                Day("2025-11-13", AttendanceStatus.Absent),
                Day("2025-11-14", AttendanceStatus.Absent),
            ],
            sickness:
            [
                new FigureSickness { EmployeeId = Person, Start = new DateOnly(2025, 11, 12) },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(60m, values[BranchKpi.SicknessRate]);
    }

    [Fact]
    public void ASpellWhollyOutsideThePeriodCountsForNothing()
    {
        BranchFigureInput input = Input(
            days: [Day("2025-11-10", AttendanceStatus.Present)],
            sickness:
            [
                new FigureSickness
                {
                    EmployeeId = Person,
                    Start = new DateOnly(2025, 9, 1),
                    End = new DateOnly(2025, 9, 5),
                },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(0m, values[BranchKpi.SicknessRate]);
    }

    // ── Issues ───────────────────────────────────────────────────────────────

    [Fact]
    public void IssuesAreOpenTicketsAndOpenGrievancesAsAtThePeriodEnd()
    {
        BranchFigureInput input = Input(
            tickets:
            [
                new FigureTicket
                {
                    EmployeeId = Person,
                    IsOpen = true,
                    OpenedOn = new DateOnly(2025, 11, 3),
                },

                // Raised after the period closed.
                new FigureTicket
                {
                    EmployeeId = Person,
                    IsOpen = true,
                    OpenedOn = new DateOnly(2025, 11, 20),
                },

                // Closed now, but still open when the period ended.
                new FigureTicket
                {
                    EmployeeId = Person,
                    IsOpen = false,
                    OpenedOn = new DateOnly(2025, 11, 3),
                    ResolvedOn = new DateOnly(2025, 11, 18),
                },

                // Closed before the period ended.
                new FigureTicket
                {
                    EmployeeId = Person,
                    IsOpen = false,
                    OpenedOn = new DateOnly(2025, 11, 3),
                    ResolvedOn = new DateOnly(2025, 11, 12),
                },
            ],
            grievances:
            [
                new FigureGrievance
                {
                    EmployeeId = Person,
                    IsOpen = true,
                    RaisedOn = new DateOnly(2025, 10, 1),
                },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(3m, values[BranchKpi.Issues]);
    }

    // ── Staffing ─────────────────────────────────────────────────────────────

    [Fact]
    public void StaffingIsPeoplePostedAgainstTheHeadcountTarget()
    {
        BranchFigureInput input = Input(
            branches: [new FigureBranch { Id = Branch, HeadcountTarget = 3, Posted = 2 }]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(66.7m, values[BranchKpi.Staffing]);
    }

    // Overstaffed is not better than fully staffed, so the figure stops at a hundred.
    [Fact]
    public void StaffingNeverExceedsAHundred()
    {
        BranchFigureInput input = Input(
            branches: [new FigureBranch { Id = Branch, HeadcountTarget = 1, Posted = 2 }]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(100m, values[BranchKpi.Staffing]);
    }

    // B25. Staffing is a fact about the site, so it is counted off the site and never
    // off the people the caller happens to reach. A department-scoped manager who sees
    // three of ten people at a fully staffed branch was being told it was 30% staffed —
    // a figure that would have had somebody recruiting against a vacancy that does not
    // exist.
    [Fact]
    public void StaffingIgnoresHowManyOfThePeopleTheCallerCanSee()
    {
        BranchFigureInput input = Input(
            people: [new FigurePerson { Id = Person, BranchId = Branch }],
            branches: [new FigureBranch { Id = Branch, HeadcountTarget = 10, Posted = 10 }]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(100m, values[BranchKpi.Staffing]);
        Assert.Equal(10, BranchFigures.Posted(input, Branch));
    }

    // The together-figure sums the sites, so two half-staffed branches are half staffed
    // between them rather than each dragging the other's target along.
    [Fact]
    public void StaffingAcrossBranchesSumsBothSides()
    {
        BranchFigureInput input = Input(
            branches:
            [
                new FigureBranch { Id = Branch, HeadcountTarget = 4, Posted = 3 },
                new FigureBranch { Id = Other, HeadcountTarget = 2, Posted = 2 },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, null, Range("2025-11-10", "2025-11-14"), [Branch, Other]);

        Assert.Equal(83.3m, values[BranchKpi.Staffing]);
    }

    [Fact]
    public void ABranchWithNoTargetHasNoStaffingFigure()
    {
        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(Input(), Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Null(values[BranchKpi.Staffing]);
    }

    // ── Rating ───────────────────────────────────────────────────────────────

    [Fact]
    public void RatingAveragesEachPersonsLatestReviewAtThePeriodEnd()
    {
        BranchFigureInput input = Input(
            people:
            [
                new FigurePerson { Id = Person, BranchId = Branch },
                new FigurePerson { Id = Colleague, BranchId = Branch },
            ],
            reviews:
            [
                new FigureReview
                {
                    EmployeeId = Person,
                    Rating = 2,
                    CompletedOn = new DateOnly(2025, 3, 1),
                },

                // Later, so this is the one that counts for them.
                new FigureReview
                {
                    EmployeeId = Person,
                    Rating = 4,
                    CompletedOn = new DateOnly(2025, 9, 1),
                },

                // After the period, so it has not happened yet.
                new FigureReview
                {
                    EmployeeId = Person,
                    Rating = 1,
                    CompletedOn = new DateOnly(2025, 12, 1),
                },
                new FigureReview
                {
                    EmployeeId = Colleague,
                    Rating = 5,
                    CompletedOn = new DateOnly(2025, 6, 1),
                },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Equal(4.5m, values[BranchKpi.Rating]);
    }

    [Fact]
    public void AnUnfinishedReviewHasNoRating()
    {
        BranchFigureInput input = Input(reviews:
            [new FigureReview { EmployeeId = Person, Rating = 5 }]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, Branch, Range("2025-11-10", "2025-11-14"));

        Assert.Null(values[BranchKpi.Rating]);
    }

    // ── Everybody together ───────────────────────────────────────────────────

    // devaycon's exact words: the all-branches figure is "worked out from everybody's
    // records, not as an average of the branch figures". Two branches of one person each,
    // one scoring a hundred and one nought, average fifty — but three tasks between them
    // with one done is 33.3%, and that is the figure the report has to carry.
    [Fact]
    public void TheAllBranchesFigureIsNotAnAverageOfTheBranchFigures()
    {
        BranchFigureInput input = Input(
            people:
            [
                new FigurePerson { Id = Person, BranchId = Branch },
                new FigurePerson { Id = Colleague, BranchId = Other },
            ],
            branches: [new FigureBranch { Id = Branch }, new FigureBranch { Id = Other }],
            tasks:
            [
                new FigureTask
                {
                    AssigneeId = Person,
                    DueOn = new DateOnly(2025, 11, 11),
                    CompletedOn = new DateOnly(2025, 11, 11),
                },
                new FigureTask { AssigneeId = Colleague, DueOn = new DateOnly(2025, 11, 11) },
                new FigureTask { AssigneeId = Colleague, DueOn = new DateOnly(2025, 11, 12) },
            ]);

        FigureRange range = Range("2025-11-10", "2025-11-14");

        Assert.Equal(100m, BranchFigures.Compute(input, Branch, range)[BranchKpi.TaskCompletion]);
        Assert.Equal(0m, BranchFigures.Compute(input, Other, range)[BranchKpi.TaskCompletion]);

        Assert.Equal(
            33.3m,
            BranchFigures.Compute(input, null, range, [Branch, Other])[BranchKpi.TaskCompletion]);
    }

    [Fact]
    public void TheAllBranchesFigureHonoursTheBranchesItWasGiven()
    {
        BranchFigureInput input = Input(
            people:
            [
                new FigurePerson { Id = Person, BranchId = Branch },
                new FigurePerson { Id = Colleague, BranchId = Other },
            ],
            branches: [new FigureBranch { Id = Branch }, new FigureBranch { Id = Other }],
            tasks:
            [
                new FigureTask
                {
                    AssigneeId = Person,
                    DueOn = new DateOnly(2025, 11, 11),
                    CompletedOn = new DateOnly(2025, 11, 11),
                },
                new FigureTask { AssigneeId = Colleague, DueOn = new DateOnly(2025, 11, 11) },
            ]);

        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, null, Range("2025-11-10", "2025-11-14"), [Branch]);

        Assert.Equal(100m, values[BranchKpi.TaskCompletion]);
    }

    // Somebody posted to no branch at all is in nobody's branch figure, and in the
    // company figure only when it is unscoped.
    [Fact]
    public void SomebodyWithNoBranchIsOutsideEveryBranchFigure()
    {
        BranchFigureInput input = Input(
            people: [new FigurePerson { Id = Person, BranchId = null }],
            tasks: [new FigureTask { AssigneeId = Person, DueOn = new DateOnly(2025, 11, 11) }]);

        FigureRange range = Range("2025-11-10", "2025-11-14");

        Assert.Null(BranchFigures.Compute(input, Branch, range)[BranchKpi.TaskCompletion]);
        Assert.Null(BranchFigures.Compute(input, null, range, [Branch])[BranchKpi.TaskCompletion]);
        Assert.Equal(0m, BranchFigures.Compute(input, null, range)[BranchKpi.TaskCompletion]);
    }

    // ── The headline score ───────────────────────────────────────────────────

    [Fact]
    public void TheScoreIsTheMeanAttainmentOfTheChosenIndicators()
    {
        Dictionary<BranchKpi, decimal?> values = new()
        {
            [BranchKpi.TaskCompletion] = 90m,
            [BranchKpi.Compliance] = 80m,
        };

        Assert.Equal(
            85m,
            BranchFigures.Score(values, [BranchKpi.TaskCompletion, BranchKpi.Compliance]));
    }

    // Counts have no 0–100 scale, so they are left out rather than folded in as a
    // percentage of nothing.
    [Fact]
    public void CountIndicatorsAreLeftOutOfTheScore()
    {
        Dictionary<BranchKpi, decimal?> values = new()
        {
            [BranchKpi.TaskCompletion] = 90m,
            [BranchKpi.OverdueTasks] = 40m,
        };

        Assert.Equal(
            90m,
            BranchFigures.Score(values, [BranchKpi.TaskCompletion, BranchKpi.OverdueTasks]));
    }

    // Sickness is the one percentage where lower is better, and the inversion is not
    // 100 − v: three per cent absence is not a score of ninety-seven.
    [Fact]
    public void LowerIsBetterPercentagesAreInvertedOnATenfoldScale()
    {
        Dictionary<BranchKpi, decimal?> values = new()
        {
            [BranchKpi.SicknessRate] = 3m,
        };

        Assert.Equal(70m, BranchFigures.Score(values, [BranchKpi.SicknessRate]));
    }

    [Fact]
    public void AnAbsurdlyHighSicknessRateFloorsTheScoreAtNought()
    {
        Dictionary<BranchKpi, decimal?> values = new()
        {
            [BranchKpi.SicknessRate] = 40m,
        };

        Assert.Equal(0m, BranchFigures.Score(values, [BranchKpi.SicknessRate]));
    }

    [Fact]
    public void ARatingIsScaledOutOfFive()
    {
        Dictionary<BranchKpi, decimal?> values = new()
        {
            [BranchKpi.Rating] = 4m,
        };

        Assert.Equal(80m, BranchFigures.Score(values, [BranchKpi.Rating]));
    }

    [Fact]
    public void AScoreWithNothingBehindItIsNull()
    {
        Dictionary<BranchKpi, decimal?> values = new()
        {
            [BranchKpi.TaskCompletion] = null,
            [BranchKpi.OverdueTasks] = 4m,
        };

        Assert.Null(BranchFigures.Score(values, [BranchKpi.TaskCompletion, BranchKpi.OverdueTasks]));
    }

    // ── Definitions and targets ──────────────────────────────────────────────

    [Fact]
    public void EveryIndicatorIsDefinedOnce()
    {
        Assert.Equal(Enum.GetValues<BranchKpi>().Length, BranchFigures.All.Count);
        Assert.All(
            Enum.GetValues<BranchKpi>(),
            kpi => Assert.Single(BranchFigures.All, definition => definition.Kpi == kpi));
    }

    // The defaults the frontend ships, so an unsaved company sees the same targets on
    // both sides.
    [Theory]
    [InlineData(BranchKpi.TaskCompletion, 90)]
    [InlineData(BranchKpi.Compliance, 90)]
    [InlineData(BranchKpi.OverdueTasks, 2)]
    [InlineData(BranchKpi.Training, 85)]
    [InlineData(BranchKpi.Issues, 2)]
    [InlineData(BranchKpi.Attendance, 95)]
    [InlineData(BranchKpi.Punctuality, 85)]
    [InlineData(BranchKpi.SicknessRate, 3)]
    [InlineData(BranchKpi.Staffing, 100)]
    public void DefaultTargetsMatchTheFrontendsOwn(BranchKpi kpi, int target)
    {
        Assert.Equal(target, BranchFigures.Definition(kpi).DefaultTarget);
    }

    [Fact]
    public void TheRatingTargetIsThreeAndAHalf()
    {
        Assert.Equal(3.5m, BranchFigures.Definition(BranchKpi.Rating).DefaultTarget);
    }

    [Fact]
    public void OnlySicknessAndTheTwoCountsAreLowerIsBetter()
    {
        List<BranchKpi> lower =
        [
            .. BranchFigures.All
                .Where(definition => !definition.HigherIsBetter)
                .Select(definition => definition.Kpi),
        ];

        Assert.Equal(
            [BranchKpi.OverdueTasks, BranchKpi.SicknessRate, BranchKpi.Issues],
            lower.Order().ToList());
    }

    [Fact]
    public void TheDefaultScoreIsTheFourTheFrontendChose()
    {
        Assert.Equal(
            [
                BranchKpi.TaskCompletion,
                BranchKpi.Compliance,
                BranchKpi.Training,
                BranchKpi.Attendance,
            ],
            BranchFigures.DefaultScoreKpis);
    }

    [Theory]
    [InlineData(BranchKpi.Attendance, 96, 95, true)]
    [InlineData(BranchKpi.Attendance, 95, 95, true)]
    [InlineData(BranchKpi.Attendance, 94, 95, false)]
    [InlineData(BranchKpi.SicknessRate, 2, 3, true)]
    [InlineData(BranchKpi.SicknessRate, 3, 3, true)]
    [InlineData(BranchKpi.SicknessRate, 4, 3, false)]
    public void MeetingATargetHonoursTheIndicatorsDirection(
        BranchKpi kpi,
        int value,
        int target,
        bool met)
    {
        Assert.Equal(met, BranchFigures.MeetsTarget(kpi, value, target));
    }

    [Fact]
    public void AnIndicatorWithNoFigureNeitherMeetsNorMissesItsTarget()
    {
        Assert.Null(BranchFigures.MeetsTarget(BranchKpi.Attendance, null, 95m));
    }

    private static FigureDay Day(string date, AttendanceStatus status) =>
        new()
        {
            EmployeeId = Person,
            Date = DateOnly.Parse(date),
            Status = status,
        };
}
