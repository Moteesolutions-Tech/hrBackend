using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Branches;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Employees;
using Motee.Domain.Helpdesk;
using Motee.Domain.Learning;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Domain.Performance;
using Motee.Domain.Relations;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Domain.Work;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The figures endpoint, against real records.
//
// BranchFigureTests settles the arithmetic without a database. What is pinned here is
// everything between the records and that arithmetic, which is where this feature can go
// wrong invisibly:
//
//   - an absence is the absence of a row, so the attendance table has to be expanded to
//     one row per scheduled day before anything can be counted. Miss that and every
//     branch reports full attendance for ever, which looks like a working feature.
//   - a caller sees the branches they reach and no others, and asking for one they
//     cannot see is refused rather than answered with an empty row.
//   - the together-figure is worked out from everybody's records rather than averaged
//     across the branch rows, which only shows up when the branches are different sizes.
[Collection(PostgresCollection.Name)]
public class BranchFiguresServiceTests(PostgresFixture fixture)
{
    // A Friday. Picked so that the week under test — Monday the 8th to Friday the 12th —
    // is five whole working days with the reference day as its last, which is what every
    // figure below is counted against.
    private static readonly DateOnly Pinned = new(2026, 6, 12);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _departmentId;
    private Guid _lagosId;
    private Guid _abujaId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Operations", Code = "OPS" }))
            .Department!.Id;

        _lagosId = await BranchAsync(provider, "Lagos Island", "LGI", 4);
        _abujaId = await BranchAsync(provider, "Abuja Central", "ABJ", 2);

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IBranchFiguresService Figures(ServiceProvider provider) =>
        Resolve<IBranchFiguresService>(provider);

    private static async Task<Guid> BranchAsync(
        ServiceProvider provider,
        string name,
        string code,
        int? headcountTarget)
    {
        BranchResult result = await Resolve<IBranchService>(provider).CreateAsync(
            new BranchRequest { Name = name, Code = code, HeadcountTarget = headcountTarget });

        Assert.True(result.Succeeded);

        return result.Branch!.Id;
    }

    private async Task<Guid> HireAsync(ServiceProvider provider, string first, Guid branchId) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Branch Officer",
            DepartmentId = _departmentId,
            BranchId = branchId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    private static BranchFiguresRequest TheWeek(params Guid[] branchIds) => new()
    {
        Ranges = [new FigureRangeRequest { Start = new DateOnly(2026, 6, 8), End = Pinned }],
        BranchIds = branchIds,
    };

    private static async Task<BranchFiguresDto> AskAsync(
        ServiceProvider provider,
        BranchFiguresRequest request,
        Viewer? viewer = null)
    {
        BranchFiguresResult result = await Figures(provider).FiguresAsync(
            request, viewer ?? Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Figures!;
    }

    private static BranchFigureRowDto RowFor(BranchFiguresDto figures, Guid branchId) =>
        figures.Ranges[0].Branches.First(row => row.BranchId == branchId);

    // ── Attendance, the one that needs the empty days ────────────────────────

    // Three punches in a five-day week, one of them a Thursday that nobody clocked into.
    // The table holds three rows; the week holds five scheduled days. Anything that
    // counts rows instead of days reports a hundred per cent here.
    [SkippableFact]
    public async Task AnAbsenceWithNoRowAtAllStillCountsAgainstAttendance()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await PunchAsync(person, new DateOnly(2026, 6, 8), new TimeOnly(7, 55));
        await PunchAsync(person, new DateOnly(2026, 6, 9), new TimeOnly(7, 58));
        await PunchAsync(person, new DateOnly(2026, 6, 10), new TimeOnly(7, 50));

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        // Five scheduled days, three attended. Friday the 12th is the reference day and
        // still running, so it is neither attended nor missed — four days judged.
        Assert.Equal(75m, RowFor(figures, _lagosId).Values[BranchKpi.Attendance]);
    }

    [SkippableFact]
    public async Task ApprovedLeaveIsOutsideTheAttendanceDenominator()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await PunchAsync(person, new DateOnly(2026, 6, 8), new TimeOnly(7, 55));
        await LeaveAsync(person, new DateOnly(2026, 6, 9), new DateOnly(2026, 6, 11));

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        // Monday attended, three days booked off, Friday still running. One day judged
        // and one attended — not one in five.
        Assert.Equal(100m, RowFor(figures, _lagosId).Values[BranchKpi.Attendance]);
    }

    [SkippableFact]
    public async Task ALateArrivalCountsAsAttendedButNotAsPunctual()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await PunchAsync(person, new DateOnly(2026, 6, 8), new TimeOnly(7, 55));
        await PunchAsync(person, new DateOnly(2026, 6, 9), new TimeOnly(10, 30));

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));
        BranchFigureRowDto row = RowFor(figures, _lagosId);

        // Two of the four judged days attended, one of the two late.
        Assert.Equal(50m, row.Values[BranchKpi.Attendance]);
        Assert.Equal(50m, row.Values[BranchKpi.Punctuality]);
    }

    [SkippableFact]
    public async Task ABranchWithNobodyPostedToItHasNoAttendanceFigure()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId, _abujaId));

        Assert.Null(RowFor(figures, _abujaId).Values[BranchKpi.Attendance]);
        Assert.Equal(0, RowFor(figures, _abujaId).Headcount);
    }

    // ── Reach ────────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task NamingNoBranchesAnswersForEveryBranchTheCallerReaches()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        BranchFiguresDto figures = await AskAsync(
            provider,
            new BranchFiguresRequest
            {
                Ranges = [new FigureRangeRequest { Start = new DateOnly(2026, 6, 8), End = Pinned }],
            });

        Assert.Equal(2, figures.Ranges[0].Branches.Count);
    }

    [SkippableFact]
    public async Task ABranchScopedCallerIsAnsweredForTheirOwnSitesOnly()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);
        await HireAsync(provider, "Bisi", _abujaId);

        BranchFiguresDto figures = await AskAsync(
            provider,
            new BranchFiguresRequest
            {
                Ranges = [new FigureRangeRequest { Start = new DateOnly(2026, 6, 8), End = Pinned }],
            },
            Viewer.Of(DataScope.Branches(_lagosId), null));

        Assert.Single(figures.Ranges[0].Branches);
        Assert.Equal(_lagosId, figures.Ranges[0].Branches[0].BranchId);
    }

    // Asking for somebody else's branch is a 404, not an empty row. An empty row reads
    // as "that branch has no records", which is a different and misleading answer.
    [SkippableFact]
    public async Task AskingForABranchOutsideYourReachIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        BranchFiguresResult result = await Figures(provider).FiguresAsync(
            TheWeek(_abujaId),
            Viewer.Of(DataScope.Branches(_lagosId), null));

        Assert.False(result.Succeeded);
        Assert.Equal(BranchFigureRefusal.UnknownBranch, result.Refusal);
    }

    [SkippableFact]
    public async Task ACallerWhoReachesNobodyIsAnsweredForNoBranches()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        BranchFiguresDto figures = await AskAsync(
            provider,
            new BranchFiguresRequest
            {
                Ranges = [new FigureRangeRequest { Start = new DateOnly(2026, 6, 8), End = Pinned }],
            },
            Viewer.Nobody);

        Assert.Empty(figures.Ranges[0].Branches);
    }

    // ── Everybody together ───────────────────────────────────────────────────

    // Lagos has three people and one overdue task between them; Abuja has one person with
    // three. Averaging the two rates would say 50%; the records say one in four.
    [SkippableFact]
    public async Task TheTogetherFigureIsWorkedOutFromEverybodysRecords()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _lagosId);
        Guid bisi = await HireAsync(provider, "Bisi", _abujaId);

        await TaskAsync(ada, new DateOnly(2026, 6, 9), done: true);
        await TaskAsync(bisi, new DateOnly(2026, 6, 9), done: true);
        await TaskAsync(bisi, new DateOnly(2026, 6, 10), done: false);
        await TaskAsync(bisi, new DateOnly(2026, 6, 11), done: false);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId, _abujaId));

        Assert.Equal(100m, RowFor(figures, _lagosId).Values[BranchKpi.TaskCompletion]);
        Assert.Equal(33.3m, RowFor(figures, _abujaId).Values[BranchKpi.TaskCompletion]);

        // Four tasks due between them, two done. Not the mean of 100 and 33.3.
        Assert.Equal(50m, figures.Ranges[0].Together.Values[BranchKpi.TaskCompletion]);
        Assert.Null(figures.Ranges[0].Together.BranchId);
        Assert.Equal(2, figures.Ranges[0].Together.Headcount);
    }

    [SkippableFact]
    public async Task TheTogetherFigureCoversOnlyTheBranchesAskedFor()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _lagosId);
        Guid bisi = await HireAsync(provider, "Bisi", _abujaId);

        await TaskAsync(ada, new DateOnly(2026, 6, 9), done: true);
        await TaskAsync(bisi, new DateOnly(2026, 6, 9), done: false);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal(100m, figures.Ranges[0].Together.Values[BranchKpi.TaskCompletion]);
    }

    // ── The other indicators, end to end ─────────────────────────────────────

    [SkippableFact]
    public async Task OverdueTasksAreCountedAsAtThePeriodEnd()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 2, 3), done: false);
        await TaskAsync(person, new DateOnly(2026, 6, 10), done: false);
        await TaskAsync(person, new DateOnly(2026, 6, 12), done: false);
        await TaskAsync(person, new DateOnly(2026, 1, 5), done: true);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        // Two before the closing day and still open. The one due on the closing day is
        // not yet late; the finished one never was.
        Assert.Equal(2m, RowFor(figures, _lagosId).Values[BranchKpi.OverdueTasks]);
    }

    [SkippableFact]
    public async Task SicknessIsCountedAgainstScheduledWorkingDays()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        // Friday the 5th to Tuesday the 9th. Two of its working days — Monday the 8th
        // and Tuesday the 9th — fall inside the week under test.
        await SicknessAsync(person, new DateOnly(2026, 6, 5), new DateOnly(2026, 6, 9));

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        // Five days of capacity for one person, two of them sick.
        Assert.Equal(40m, RowFor(figures, _lagosId).Values[BranchKpi.SicknessRate]);
    }

    [SkippableFact]
    public async Task TrainingIsCompletedEnrolmentsOverThoseOpenByThePeriodEnd()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await EnrolAsync(person, new DateOnly(2026, 5, 1), new DateOnly(2026, 6, 2));
        await EnrolAsync(person, new DateOnly(2026, 5, 1), completedOn: null);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal(50m, RowFor(figures, _lagosId).Values[BranchKpi.Training]);
    }

    [SkippableFact]
    public async Task IssuesCountOpenTicketsAndOpenGrievancesTogether()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TicketAsync(person, new DateOnly(2026, 6, 1), TicketStatus.Open);
        await TicketAsync(person, new DateOnly(2026, 6, 2), TicketStatus.Resolved);
        await GrievanceAsync(person, new DateOnly(2026, 5, 20), CaseStage.Investigation);
        await GrievanceAsync(person, new DateOnly(2026, 4, 1), CaseStage.Closed);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal(2m, RowFor(figures, _lagosId).Values[BranchKpi.Issues]);
    }

    [SkippableFact]
    public async Task StaffingReadsTheBranchesOwnHeadcountTarget()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);
        await HireAsync(provider, "Bisi", _lagosId);
        await HireAsync(provider, "Chidi", _lagosId);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        // Three posted against a target of four.
        Assert.Equal(75m, RowFor(figures, _lagosId).Values[BranchKpi.Staffing]);
        Assert.Equal(3, RowFor(figures, _lagosId).Headcount);
    }

    [SkippableFact]
    public async Task RatingAveragesTheLatestFinishedReviewPerPerson()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _lagosId);
        Guid bisi = await HireAsync(provider, "Bisi", _lagosId);

        await ReviewAsync(ada, new DateOnly(2026, 1, 15), rating: 2);
        await ReviewAsync(ada, new DateOnly(2026, 5, 15), rating: 4);
        await ReviewAsync(bisi, new DateOnly(2026, 3, 1), rating: 5);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal(4.5m, RowFor(figures, _lagosId).Values[BranchKpi.Rating]);
    }

    // A leaver is not a vacancy and their old work is not the branch's backlog.
    [SkippableFact]
    public async Task SomebodyNoLongerInPostIsOutOfEveryFigure()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 2, 3), done: false);
        await StatusAsync(person, EmployeeStatus.Inactive);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal(0, RowFor(figures, _lagosId).Headcount);
        Assert.Equal(0m, RowFor(figures, _lagosId).Values[BranchKpi.OverdueTasks]);
    }

    // ── The request itself ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task EveryPeriodAskedForComesBackInOrder()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        BranchFiguresDto figures = await AskAsync(provider, new BranchFiguresRequest
        {
            Ranges =
            [
                new FigureRangeRequest { Start = new DateOnly(2026, 6, 1), End = new DateOnly(2026, 6, 5) },
                new FigureRangeRequest { Start = new DateOnly(2026, 6, 8), End = Pinned },
            ],
            BranchIds = [_lagosId],
        });

        Assert.Equal(2, figures.Ranges.Count);
        Assert.Equal(new DateOnly(2026, 6, 1), figures.Ranges[0].Start);
        Assert.Equal(new DateOnly(2026, 6, 8), figures.Ranges[1].Start);
    }

    [SkippableFact]
    public async Task AskingForNoPeriodsIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchFiguresResult result = await Figures(provider).FiguresAsync(
            new BranchFiguresRequest(), Viewer.Everything);

        Assert.Equal(BranchFigureRefusal.NoRanges, result.Refusal);
    }

    [SkippableFact]
    public async Task AskingForMorePeriodsThanTheCapIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchFiguresResult result = await Figures(provider).FiguresAsync(
            new BranchFiguresRequest
            {
                Ranges =
                [
                    .. Enumerable.Range(0, BranchFigureLimits.MostRanges + 1)
                        .Select(week => new FigureRangeRequest
                        {
                            Start = Pinned.AddDays(-7 * (week + 1)),
                            End = Pinned.AddDays(-7 * week),
                        }),
                ],
            },
            Viewer.Everything);

        Assert.Equal(BranchFigureRefusal.TooManyRanges, result.Refusal);
    }

    [SkippableFact]
    public async Task APeriodThatEndsBeforeItStartsIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchFiguresResult result = await Figures(provider).FiguresAsync(
            new BranchFiguresRequest
            {
                Ranges =
                [
                    new FigureRangeRequest
                    {
                        Start = new DateOnly(2026, 6, 12),
                        End = new DateOnly(2026, 6, 8),
                    },
                ],
            },
            Viewer.Everything);

        Assert.Equal(BranchFigureRefusal.RangeEndsBeforeItStarts, result.Refusal);
    }

    [SkippableFact]
    public async Task APeriodWiderThanTheCapIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchFiguresResult result = await Figures(provider).FiguresAsync(
            new BranchFiguresRequest
            {
                Ranges =
                [
                    new FigureRangeRequest
                    {
                        Start = Pinned.AddDays(-BranchFigureLimits.LongestRangeDays),
                        End = Pinned,
                    },
                ],
            },
            Viewer.Everything);

        Assert.Equal(BranchFigureRefusal.RangeTooLong, result.Refusal);
    }

    // The targets and the score selection travel with the figures, so a caller rendering
    // them needs no second call to know what counts as good.
    [SkippableFact]
    public async Task TheTargetsInForceComeBackWithTheFigures()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal(Enum.GetValues<BranchKpi>().Length, figures.Targets.Count);
        Assert.Equal(95m, figures.Targets[BranchKpi.Attendance]);
        Assert.Equal(BranchFigures.DefaultScoreKpis, figures.ScoreKpis);
    }

    [SkippableFact]
    public async Task TheScoreFollowsTheCompanysOwnChoiceOfIndicators()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 6, 9), done: true);

        BranchPerformanceResult saved = await Resolve<IBranchPerformanceService>(provider)
            .SaveSettingsAsync(new BranchPerformanceSettingsRequest
            {
                ScoreKpis = [BranchKpi.TaskCompletion],
            });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        BranchFiguresDto figures = await AskAsync(provider, TheWeek(_lagosId));

        Assert.Equal([BranchKpi.TaskCompletion], figures.ScoreKpis);
        Assert.Equal(100m, RowFor(figures, _lagosId).Score);
    }

    // ── Outstanding actions ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task OutstandingActionsGatherTheWorkBehindTheIndicators()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 6, 3), done: false);
        await TicketAsync(person, new DateOnly(2026, 6, 1), TicketStatus.Open);
        await GrievanceAsync(person, new DateOnly(2026, 5, 20), CaseStage.Investigation);

        IReadOnlyList<OutstandingActionDto> actions = await OutstandingAsync(provider, _lagosId);

        Assert.Equal(3, actions.Count);
        Assert.Contains(actions, action => action.Kind == OutstandingActionKind.OverdueTask);
        Assert.Contains(actions, action => action.Kind == OutstandingActionKind.OpenTicket);
        Assert.Contains(actions, action => action.Kind == OutstandingActionKind.OpenGrievance);
    }

    // The one rule that is not about accuracy. A branch manager is told a grievance is
    // open and never who raised it — the complainant's name reaching the person they may
    // be complaining about is the harm this endpoint could do.
    [SkippableFact]
    public async Task AGrievanceNeverNamesTheComplainant()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await GrievanceAsync(person, new DateOnly(2026, 5, 20), CaseStage.Investigation);

        OutstandingActionDto action = Assert.Single(
            await OutstandingAsync(provider, _lagosId));

        Assert.Equal(OutstandingActionKind.OpenGrievance, action.Kind);
        Assert.DoesNotContain("Ada", action.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Ada", action.Owner, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Adeyemi", action.Owner, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task AClosedGrievanceAndASettledTicketAreNotOutstanding()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TicketAsync(person, new DateOnly(2026, 6, 1), TicketStatus.Resolved);
        await GrievanceAsync(person, new DateOnly(2026, 5, 20), CaseStage.Closed);

        Assert.Empty(await OutstandingAsync(provider, _lagosId));
    }

    // A task due today is not yet late, and one already done never was.
    [SkippableFact]
    public async Task OnlyTasksPastTheirDateAndStillOpenAreListed()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 6, 3), done: false);
        await TaskAsync(person, new DateOnly(2026, 6, 12), done: false);
        await TaskAsync(person, new DateOnly(2026, 6, 1), done: true);

        OutstandingActionDto action = Assert.Single(
            await OutstandingAsync(provider, _lagosId));

        Assert.Equal(OutstandingActionKind.OverdueTask, action.Kind);
        Assert.Equal(new DateOnly(2026, 6, 3), action.Date);
        Assert.Contains("Ada", action.Owner, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task OldestFirstSoTheWorstArrearsReadFirst()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 6, 3), done: false);
        await TaskAsync(person, new DateOnly(2026, 1, 15), done: false);
        await TaskAsync(person, new DateOnly(2026, 4, 2), done: false);

        IReadOnlyList<OutstandingActionDto> actions = await OutstandingAsync(provider, _lagosId);

        Assert.Equal(
            [new DateOnly(2026, 1, 15), new DateOnly(2026, 4, 2), new DateOnly(2026, 6, 3)],
            actions.Select(action => action.Date).ToList());
    }

    [SkippableFact]
    public async Task AnotherBranchesArrearsAreNotListedHere()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _lagosId);
        Guid bisi = await HireAsync(provider, "Bisi", _abujaId);

        await TaskAsync(ada, new DateOnly(2026, 6, 3), done: false);
        await TaskAsync(bisi, new DateOnly(2026, 6, 3), done: false);

        OutstandingActionDto action = Assert.Single(
            await OutstandingAsync(provider, _lagosId));

        Assert.Contains("Ada", action.Owner, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AskingForABranchOutsideYourReachIsRefusedHereToo()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _lagosId);

        OutstandingActionsResult result = await Figures(provider).OutstandingAsync(
            _abujaId,
            Viewer.Of(DataScope.Branches(_lagosId), null));

        Assert.False(result.Succeeded);
        Assert.Equal(BranchFigureRefusal.UnknownBranch, result.Refusal);
    }

    [SkippableFact]
    public async Task TrainingPastItsDueDateIsOutstandingWork()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await AssignAsync(person, "Fire safety", new DateOnly(2026, 6, 5), EnrollmentStatus.Enrolled);

        OutstandingActionDto action = Assert.Single(
            await OutstandingAsync(provider, _lagosId));

        Assert.Equal(OutstandingActionKind.Training, action.Kind);
        Assert.Equal(new DateOnly(2026, 6, 5), action.Date);
        Assert.Contains("Fire safety", action.Title, StringComparison.Ordinal);
        Assert.Contains("Ada", action.Owner, StringComparison.Ordinal);
    }

    // The same three exemptions a task gets: not yet due, already done, and never given a
    // date at all. Training with no due date is not late — there is nothing to be late
    // against — which is the rule the ordering already assumes.
    [SkippableFact]
    public async Task TrainingDueLaterOrFinishedOrUndatedIsNotChased()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await AssignAsync(person, "Due later", new DateOnly(2026, 6, 20), EnrollmentStatus.Enrolled);
        await AssignAsync(person, "Due today", Pinned, EnrollmentStatus.InProgress);
        await AssignAsync(person, "Finished", new DateOnly(2026, 6, 1), EnrollmentStatus.Completed);
        await AssignAsync(person, "No date", null, EnrollmentStatus.NotAttempted);

        Assert.Empty(await OutstandingAsync(provider, _lagosId));
    }

    // A failed attempt is still owed — it has to be retaken, and the mandatory-training
    // engine counts it as overdue too. Somebody taken off the course is not owed: the
    // assignment was withdrawn, and chasing a branch manager for work nobody expects any
    // more is the noise that makes a list like this get ignored.
    [SkippableFact]
    public async Task AFailedCourseIsStillOwedAndADroppedOneIsNot()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await AssignAsync(person, "Failed it", new DateOnly(2026, 6, 2), EnrollmentStatus.Failed);
        await AssignAsync(person, "Taken off", new DateOnly(2026, 6, 3), EnrollmentStatus.Dropped);

        OutstandingActionDto action = Assert.Single(
            await OutstandingAsync(provider, _lagosId));

        Assert.Contains("Failed it", action.Title, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task OverdueTrainingSortsAmongTheOtherArrearsByDate()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid person = await HireAsync(provider, "Ada", _lagosId);

        await TaskAsync(person, new DateOnly(2026, 6, 9), done: false);
        await AssignAsync(person, "Fire safety", new DateOnly(2026, 6, 2), EnrollmentStatus.Enrolled);

        IReadOnlyList<OutstandingActionDto> actions = await OutstandingAsync(provider, _lagosId);

        Assert.Equal(2, actions.Count);
        Assert.Equal(OutstandingActionKind.Training, actions[0].Kind);
        Assert.Equal(OutstandingActionKind.OverdueTask, actions[1].Kind);
    }

    [SkippableFact]
    public async Task AnotherBranchesOverdueTrainingIsNotListedHere()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _lagosId);
        Guid bisi = await HireAsync(provider, "Bisi", _abujaId);

        await AssignAsync(ada, "Fire safety", new DateOnly(2026, 6, 2), EnrollmentStatus.Enrolled);
        await AssignAsync(bisi, "Fire safety", new DateOnly(2026, 6, 2), EnrollmentStatus.Enrolled);

        OutstandingActionDto action = Assert.Single(
            await OutstandingAsync(provider, _lagosId));

        Assert.Contains("Ada", action.Owner, StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<OutstandingActionDto>> OutstandingAsync(
        ServiceProvider provider,
        Guid branchId)
    {
        OutstandingActionsResult result = await Figures(provider).OutstandingAsync(
            branchId, Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Actions!;
    }

    // ── Seeding ──────────────────────────────────────────────────────────────

    // Lagos, an hour ahead of UTC and never on daylight saving, so the offset is exact.
    //
    // The times passed below are the times on the office wall, which is the only way to
    // write a readable test about lateness: storing 07:55 UTC would be 08:55 on the
    // premises, and against a Nigerian company's day the whole branch would be late.
    //
    // A Nigerian company's seeded week runs 08:00–17:00 with ten minutes' grace, so
    // anything from 08:11 is a late arrival. Not nine to five — that is the UK default.
    private static readonly TimeSpan Lagos = TimeSpan.FromHours(1);

    private async Task PunchAsync(Guid employeeId, DateOnly date, TimeOnly arrived)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.AttendanceRecords.Add(new AttendanceRecord
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Date = date,
            // Stored as the instant it was, because the column is a UTC timestamp and
            // Npgsql refuses anything else.
            ClockInAt = new DateTimeOffset(date.ToDateTime(arrived), Lagos).ToUniversalTime(),
            ClockOutAt = new DateTimeOffset(date.ToDateTime(new TimeOnly(17, 30)), Lagos)
                .ToUniversalTime(),
            Source = PunchSource.Web,
        });

        await seed.SaveChangesAsync();
    }

    private async Task LeaveAsync(Guid employeeId, DateOnly from, DateOnly to)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid typeId = await seed.LeaveTypes
            .Select(type => type.Id)
            .FirstAsync();

        seed.LeaveRequests.Add(new LeaveRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            LeaveTypeId = typeId,
            StartDate = from,
            EndDate = to,
            TotalDays = (to.DayNumber - from.DayNumber) + 1,
            LeaveYearStart = new DateOnly(2026, 1, 1),
            Status = LeaveRequestStatus.Approved,
        });

        await seed.SaveChangesAsync();
    }

    private async Task TaskAsync(Guid employeeId, DateOnly dueOn, bool done)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.TaskItems.Add(new TaskItem
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Title = "Stock count",
            AssigneeEmployeeId = employeeId,
            DueOn = dueOn,
            CompletedOn = done ? dueOn : null,
        });

        await seed.SaveChangesAsync();
    }

    private async Task SicknessAsync(Guid employeeId, DateOnly from, DateOnly to)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SicknessRecords.Add(new SicknessRecord
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            StartDate = from,
            EndDate = to,
            NotifiedAt = new DateTimeOffset(from.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero),
        });

        await seed.SaveChangesAsync();
    }

    // An enrolment with a deadline on it, which is what the outstanding list reads. The
    // course carries the title so the branch is told which training is late rather than
    // that some training is.
    private async Task AssignAsync(
        Guid employeeId,
        string title,
        DateOnly? dueOn,
        EnrollmentStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid courseId = Guid.NewGuid();

        seed.Courses.Add(new Course
        {
            Id = courseId,
            TenantId = _tenantId,
            Title = title,
            Category = CourseCategory.Compliance,
            IsMandatory = true,
        });

        seed.CourseEnrollments.Add(new CourseEnrollment
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CourseId = courseId,
            EmployeeId = employeeId,
            Status = status,
            Progress = status == EnrollmentStatus.Completed ? 100 : 20,
            EnrolledOn = new DateOnly(2026, 5, 1),
            DueOn = dueOn,
            CompletedOn = status == EnrollmentStatus.Completed ? dueOn : null,
        });

        await seed.SaveChangesAsync();
    }

    private async Task EnrolAsync(Guid employeeId, DateOnly enrolledOn, DateOnly? completedOn)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid courseId = Guid.NewGuid();

        seed.Courses.Add(new Course
        {
            Id = courseId,
            TenantId = _tenantId,
            Title = "Fire safety",
            Category = CourseCategory.Compliance,
        });

        seed.CourseEnrollments.Add(new CourseEnrollment
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CourseId = courseId,
            EmployeeId = employeeId,
            Status = completedOn is null
                ? EnrollmentStatus.InProgress
                : EnrollmentStatus.Completed,
            Progress = completedOn is null ? 40 : 100,
            EnrolledOn = enrolledOn,
            CompletedOn = completedOn,
        });

        await seed.SaveChangesAsync();
    }

    private async Task TicketAsync(Guid employeeId, DateOnly openedOn, TicketStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.HelpdeskTickets.Add(new HelpdeskTicket
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Reference = $"TKT-{Guid.NewGuid().ToString()[..6]}",
            Subject = "Payslip missing",
            Description = "Could not find last month's payslip.",
            SubmitterEmployeeId = employeeId,
            Status = status,
            CreatedAt = new DateTimeOffset(openedOn.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero),
            ResolvedAt = status is TicketStatus.Resolved or TicketStatus.Closed
                ? new DateTimeOffset(openedOn.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero)
                : null,
        });

        await seed.SaveChangesAsync();
    }

    private async Task GrievanceAsync(Guid employeeId, DateOnly raisedOn, CaseStage stage)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.ErCases.Add(new ErCase
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CaseNumber = $"ER-{Guid.NewGuid().ToString()[..6]}",
            ComplaintType = CaseComplaintType.Grievance,
            RaisedByEmployeeId = employeeId,
            RaisedOn = raisedOn,
            Description = "Raised with HR.",
            Stage = stage,
        });

        await seed.SaveChangesAsync();
    }

    private async Task ReviewAsync(Guid employeeId, DateOnly completedOn, int rating)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.PerformanceReviews.Add(new PerformanceReview
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Period = "2026 mid-year",
            Status = ReviewStatus.Completed,
            CalibratedRating = rating,
            CompletedAt = new DateTimeOffset(
                completedOn.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
        });

        await seed.SaveChangesAsync();
    }

    private async Task StatusAsync(Guid employeeId, EmployeeStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.FirstAsync(employee => employee.Id == employeeId);

        row.Status = status;

        await seed.SaveChangesAsync();
    }
}
