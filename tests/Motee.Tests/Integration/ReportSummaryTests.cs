using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Reports;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Identity;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Finished totals per department, for the two report breakdowns the reports screen was
// adding up in the browser.
//
// Three things are being pinned here, and only the first is arithmetic.
//
// That the groups add up to the total — which is why people with no department are a
// group of their own rather than quietly dropped, and why a department with nobody left
// in it still appears at zero.
//
// That a summary narrows exactly as the rows do. A total is a far worse leak than a
// row: "Sales: average salary" over a department somebody cannot see tells them
// something they were not supposed to have, and no row ever appeared to give it away.
// So the scope and the filters come from the same resolution the run uses.
//
// And that the figures mean what the catalogue says they mean. Whether somebody on
// notice counts as employed, whether a rejected request counts as leave, and which
// month a fortnight over a month boundary lands in are all decisions, not details.
[Collection(PostgresCollection.Name)]
public class ReportSummaryTests(PostgresFixture fixture)
{
    // Mid-year and mid-month, for the same reason ReportServiceTests pins June: the
    // twelve-month joiner window and the month-split tests both need a date that is not
    // sitting on a boundary, and "the last twelve months" read from a real clock makes
    // a test that passes in June and fails in January.
    private static readonly DateOnly Pinned = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _engineeringId;
    private Guid _salesId;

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

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IReportService Reports(ServiceProvider provider) =>
        Resolve<IReportService>(provider);

    private static Task<ReportSummaryResult> SummariseAsync(
        ServiceProvider provider,
        string dataset,
        IReadOnlyDictionary<string, string?>? filters = null) =>
        Reports(provider).SummariseAsync(new ReportSummaryRequest
        {
            Dataset = dataset,
            Filters = filters,
        });

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid departmentId,
        EmployeeStatus status = EmployeeStatus.Active,
        EmploymentType employmentType = EmploymentType.FullTime,
        DateOnly? startDate = null,
        Guid? managerId = null,
        string jobTitle = "Engineer") =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = jobTitle,
            DepartmentId = departmentId,
            EmploymentType = employmentType,
            Status = status,
            ManagerId = managerId,
            StartDate = startDate ?? new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    // The group for one department, by name. Named rather than positional: the order
    // groups come back in is not what any of these tests are about, and a test that
    // breaks when a sort changes is a test about the sort.
    private static ReportSummaryGroupDto Group(ReportSummaryDto summary, string name) =>
        summary.Groups.Single(group => group.Name == name);

    private static decimal Measure(ReportSummaryGroupDto group, string key) =>
        group.Measures[key];

    private static decimal Point(
        ReportSummaryGroupDto group,
        string series,
        string pointKey) =>
        group.Series[series].SingleOrDefault(point => point.Key == pointKey)?.Value ?? 0m;

    private async Task<ReportSummaryDto> HeadcountAsync(
        ServiceProvider provider,
        IReadOnlyDictionary<string, string?>? filters = null)
    {
        ReportSummaryResult result = await SummariseAsync(provider, "employees", filters);

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Summary!;
    }

    private async Task<ReportSummaryDto> LeaveAsync(
        ServiceProvider provider,
        IReadOnlyDictionary<string, string?>? filters = null)
    {
        ReportSummaryResult result = await SummariseAsync(provider, "leave", filters);

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Summary!;
    }

    // ── what the catalogue advertises ───────────────────────────────────────

    // The screen has to know there are totals to fetch before it fetches them, or the
    // only way to find out is to ask and be refused.
    [SkippableFact]
    public async Task TheDatasetListSaysWhichFiguresItCanTotal()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<ReportDatasetDto> offered = await Reports(provider).DatasetsAsync();

        ReportDatasetDto employees = offered.First(dataset => dataset.Key == "employees");

        Assert.Contains(employees.Measures, figure => figure.Key == "inPost");
        Assert.Contains(employees.Series, figure => figure.Key == "joinedByMonth");

        // And a dataset with none says so by carrying none, rather than by being absent.
        ReportDatasetDto attendance = offered.First(dataset => dataset.Key == "attendance");

        Assert.Empty(attendance.Measures);
        Assert.Empty(attendance.Series);
    }

    [SkippableFact]
    public async Task ADatasetWithNoFiguresIsRefusedByNameRatherThanAnsweredEmpty()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportSummaryResult result = await SummariseAsync(provider, "attendance");

        // Not UnknownDataset: the dataset is real and its rows are readable, so saying
        // it does not exist would send somebody hunting for a typo.
        Assert.Equal(ReportOutcome.NotSummarised, result.Outcome);
        Assert.Null(result.Summary);
    }

    [SkippableFact]
    public async Task EveryDeclaredFigureIsPresentOnEveryGroup()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportSummaryDto summary = await HeadcountAsync(provider);

        ReportDataset declared = ReportCatalogue.Find("employees")!;

        foreach (ReportSummaryGroupDto group in summary.Groups.Append(summary.Total))
        {
            foreach (ReportFigure figure in declared.Measures)
            {
                // Present at zero, not absent. A client drawing "—" for a missing key
                // and "0" for a present one would show two different things for one
                // fact.
                Assert.True(
                    group.Measures.ContainsKey(figure.Key),
                    $"{group.Name} is missing the measure '{figure.Key}'.");
            }

            foreach (ReportFigure figure in declared.Series)
            {
                Assert.True(
                    group.Series.ContainsKey(figure.Key),
                    $"{group.Name} is missing the series '{figure.Key}'.");
            }
        }
    }

    // ── headcount by department ─────────────────────────────────────────────

    [SkippableFact]
    public async Task EachDepartmentIsCountedAndTheCompanyTotalIsTheSum()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _engineeringId);
        await HireAsync(provider, "Chidi", _salesId);

        ReportSummaryDto summary = await HeadcountAsync(provider);

        Assert.Equal(2m, Measure(Group(summary, "Engineering"), "inPost"));
        Assert.Equal(1m, Measure(Group(summary, "Sales"), "inPost"));
        Assert.Equal(3m, Measure(summary.Total, "inPost"));
    }

    // The reason the no-department group exists. Without it a company with anybody
    // unassigned has departments that do not add up to the total, and the first
    // question anybody asks of a breakdown is why the numbers are short.
    [SkippableFact]
    public async Task PeopleInNoDepartmentAreAGroupOfTheirOwnSoTheGroupsAddUp()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        // Hired into a department and then taken out of one. The register requires a
        // department at creation, so this is the only way somebody ends up in none —
        // and it is how it happens in practice too, when a department is retired.
        await UnassignAsync(await HireAsync(provider, "Ben", _salesId));
        await UnassignAsync(await HireAsync(provider, "Chidi", _salesId));

        ReportSummaryDto summary = await HeadcountAsync(provider);

        ReportSummaryGroupDto unassigned = summary.Groups.Single(
            group => group.DepartmentId is null);

        Assert.Equal(2m, Measure(unassigned, "inPost"));

        Assert.Equal(
            Measure(summary.Total, "inPost"),
            summary.Groups.Sum(group => Measure(group, "inPost")));
    }

    [SkippableFact]
    public async Task ADepartmentWithNobodyLeftInItIsStillListedAtZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportSummaryDto summary = await HeadcountAsync(provider);

        // Sales has nobody. Dropping it would read as a department that does not exist,
        // and an empty department is the one somebody is most likely to be looking for.
        Assert.Equal(0m, Measure(Group(summary, "Sales"), "inPost"));
    }

    // "People employed now" is a statement about four statuses, not about everyone on
    // the register. A joiner who has not started and a leaver who has gone are both on
    // the rows and in neither headcount.
    [SkippableFact]
    public async Task OnlyThePeopleEmployedNowAreCountedAsInPost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(
            provider, "Ben", _engineeringId, status: EmployeeStatus.Probation);
        await HireAsync(provider, "Chidi", _engineeringId, status: EmployeeStatus.OnLeave);
        await HireAsync(
            provider, "Dami", _engineeringId, status: EmployeeStatus.Offboarding);

        // Neither of these is employed now: one has not started, one has gone.
        //
        // Set after the fact rather than asked for at creation. The register promotes a
        // status from the start date as somebody is created — a joiner whose first day
        // has passed is not left Pending — which is the register's rule and not the one
        // this test is about.
        await SetStatusAsync(
            await HireAsync(provider, "Ife", _engineeringId), EmployeeStatus.Pending);
        await SetStatusAsync(
            await HireAsync(provider, "Kola", _engineeringId), EmployeeStatus.Inactive);

        ReportSummaryDto summary = await HeadcountAsync(provider);

        Assert.Equal(4m, Measure(Group(summary, "Engineering"), "inPost"));
    }

    [SkippableFact]
    public async Task SomebodyWorkingTheirNoticeIsCountedAsLeaving()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(
            provider, "Ben", _engineeringId, status: EmployeeStatus.Offboarding);

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        // Still employed, and on the way out. Both are true, and the two figures say so
        // rather than one of them quietly excluding the other.
        Assert.Equal(2m, Measure(engineering, "inPost"));
        Assert.Equal(1m, Measure(engineering, "leaving"));
    }

    [SkippableFact]
    public async Task EmploymentTypeIsBrokenDownForThePeopleEmployedNow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(
            provider,
            "Ben",
            _engineeringId,
            employmentType: EmploymentType.PartTime);
        await HireAsync(
            provider,
            "Chidi",
            _engineeringId,
            employmentType: EmploymentType.Contract,
            status: EmployeeStatus.Inactive);

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        Assert.Equal(1m, Point(engineering, "byEmploymentType", "FullTime"));
        Assert.Equal(1m, Point(engineering, "byEmploymentType", "PartTime"));

        // The contractor has left, so they are not one of "them".
        Assert.Equal(0m, Point(engineering, "byEmploymentType", "Contract"));
    }

    [SkippableFact]
    public async Task JoinersAreCountedInTheMonthTheyStarted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId, startDate: new DateOnly(2026, 4, 3));
        await HireAsync(
            provider, "Ben", _engineeringId, startDate: new DateOnly(2026, 4, 28));
        await HireAsync(
            provider, "Chidi", _engineeringId, startDate: new DateOnly(2026, 5, 6));

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        Assert.Equal(2m, Point(engineering, "joinedByMonth", "2026-04"));
        Assert.Equal(1m, Point(engineering, "joinedByMonth", "2026-05"));
    }

    // Twelve points whatever the hiring, so a chart of a quiet year is a flat line
    // rather than three bars and a gap where the client has to invent the months.
    [SkippableFact]
    public async Task TheJoinerMonthsAreAlwaysTheLastTwelveEndingThisMonth()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId, startDate: new DateOnly(2026, 5, 6));

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        IReadOnlyList<ReportSeriesPointDto> months = engineering.Series["joinedByMonth"];

        Assert.Equal(12, months.Count);
        Assert.Equal("2025-07", months[0].Key);
        Assert.Equal("2026-06", months[^1].Key);

        // Readable as well as sortable, so a chart's axis does not have to parse it.
        Assert.Equal("Jun 2026", months[^1].Label);
    }

    // A hire from three years ago is not a joiner. Counting them would make every
    // long-serving department look like it had just doubled.
    [SkippableFact]
    public async Task SomebodyWhoJoinedBeforeTheWindowIsNotCountedAsAJoiner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId, startDate: new DateOnly(2021, 1, 10));

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        Assert.All(
            engineering.Series["joinedByMonth"],
            point => Assert.Equal(0m, point.Value));
    }

    [SkippableFact]
    public async Task AverageLengthOfServiceSkipsPeopleWithNoStartDateOnFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Four years and six years to the pinned day: an average of five.
        await HireAsync(
            provider, "Ada", _engineeringId, startDate: new DateOnly(2022, 6, 15));
        await HireAsync(
            provider, "Ben", _engineeringId, startDate: new DateOnly(2020, 6, 15));

        Guid noStart = await HireAsync(provider, "Chidi", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee row = await seed.Employees.SingleAsync(
                employee => employee.Id == noStart);

            row.StartDate = null;

            await seed.SaveChangesAsync();
        }

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        // Three people, two dates. Counting the third as nought years would report four
        // years less one third of nothing — a figure about data entry, not about staff.
        Assert.Equal(5.0m, Measure(engineering, "averageTenureYears"));
        Assert.Equal(3m, Measure(engineering, "inPost"));
    }

    [SkippableFact]
    public async Task OnlyThePeopleWhoManageSomebodyAreCountedAsManagers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await HireAsync(provider, "Ben", _engineeringId, managerId: adaId);
        await HireAsync(provider, "Chidi", _engineeringId, managerId: adaId);

        ReportSummaryGroupDto engineering = Group(
            await HeadcountAsync(provider), "Engineering");

        // One manager, not two reports' worth of them.
        Assert.Equal(1m, Measure(engineering, "managers"));
    }

    // A manager is counted in their own department, not in their reports'. Otherwise a
    // department whose head sits elsewhere has a manager it does not have.
    [SkippableFact]
    public async Task AManagerIsCountedWhereTheySitNotWhereTheirReportsSit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _salesId);

        await HireAsync(provider, "Ben", _engineeringId, managerId: adaId);

        ReportSummaryDto summary = await HeadcountAsync(provider);

        Assert.Equal(1m, Measure(Group(summary, "Sales"), "managers"));
        Assert.Equal(0m, Measure(Group(summary, "Engineering"), "managers"));
    }

    // ── leave by department ─────────────────────────────────────────────────

    [SkippableFact]
    public async Task ApprovedDaysAreTotalledPerDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(benId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3), 2m);

        ReportSummaryDto summary = await LeaveAsync(provider);

        Assert.Equal(5m, Measure(Group(summary, "Engineering"), "approvedDays"));
        Assert.Equal(2m, Measure(Group(summary, "Sales"), "approvedDays"));
        Assert.Equal(7m, Measure(summary.Total, "approvedDays"));
    }

    // Stated outright by the frontend, and the figure that would quietly punish a
    // department for asking: a refused request is not leave anybody took.
    [SkippableFact]
    public async Task RejectedAndCancelledRequestsCountTowardsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(
            adaId,
            new DateOnly(2026, 4, 6),
            new DateOnly(2026, 4, 10),
            5m,
            LeaveRequestStatus.Rejected);
        await BookAsync(
            adaId,
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 8),
            5m,
            LeaveRequestStatus.Cancelled);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(5m, Measure(engineering, "approvedDays"));
        Assert.Equal(1m, Measure(engineering, "people"));
        Assert.Equal(0m, Point(engineering, "daysByMonth", "2026-04"));
        Assert.Equal(0m, Point(engineering, "daysByMonth", "2026-05"));
    }

    [SkippableFact]
    public async Task RequestsWaitingForADecisionAreCountedButNotAsDaysTaken()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(
            adaId,
            new DateOnly(2026, 7, 6),
            new DateOnly(2026, 7, 10),
            5m,
            LeaveRequestStatus.Pending);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(1m, Measure(engineering, "pendingRequests"));

        // Not taken yet, so not days taken and not a person who took leave.
        Assert.Equal(0m, Measure(engineering, "approvedDays"));
        Assert.Equal(0m, Measure(engineering, "people"));
    }

    [SkippableFact]
    public async Task SomebodyWithTwoRequestsIsStillOnePersonWhoTookLeave()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(adaId, new DateOnly(2026, 4, 6), new DateOnly(2026, 4, 8), 3m);
        await BookAsync(benId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 5), 4m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(2m, Measure(engineering, "people"));
        Assert.Equal(12m, Measure(engineering, "approvedDays"));
        Assert.Equal(6m, Measure(engineering, "averageDaysPerPerson"));
    }

    // An average of averages is not an average. Engineering takes 12 days between two
    // people and Sales 1 day for one: the company average is 13 ÷ 3, not (6 + 1) ÷ 2.
    [SkippableFact]
    public async Task TheCompanyAverageIsWorkedOutOverEverybodyNotByAveragingDepartments()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);
        Guid chidiId = await HireAsync(provider, "Chidi", _salesId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 6m);
        await BookAsync(benId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 6m);
        await BookAsync(chidiId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 2), 1m);

        ReportSummaryDto summary = await LeaveAsync(provider);

        Assert.Equal(3m, Measure(summary.Total, "people"));
        Assert.Equal(13m, Measure(summary.Total, "approvedDays"));

        // 13 ÷ 3, to one place. Averaging the two departments would give 3.5.
        Assert.Equal(4.3m, Measure(summary.Total, "averageDaysPerPerson"));
    }

    [SkippableFact]
    public async Task DaysAreBrokenDownByLeaveType()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(
            adaId,
            new DateOnly(2026, 4, 6),
            new DateOnly(2026, 4, 7),
            2m,
            type: "sick");

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(5m, Point(engineering, "daysByType", "Annual Leave"));
        Assert.Equal(2m, Point(engineering, "daysByType", "Sick Leave"));
    }

    // The question the frontend asked outright. A fortnight from 28 March to 10 April
    // is not April's absence, and putting all ten days in the month it started makes
    // one month look twice as quiet as it was.
    [SkippableFact]
    public async Task LeaveAcrossAMonthBoundaryIsSplitByTheDaysFallingInEachMonth()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        // Monday 30 March to Friday 10 April 2026: ten working days, two in March and
        // eight in April.
        await BookAsync(adaId, new DateOnly(2026, 3, 30), new DateOnly(2026, 4, 10), 10m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(2m, Point(engineering, "daysByMonth", "2026-03"));
        Assert.Equal(8m, Point(engineering, "daysByMonth", "2026-04"));
    }

    // Whatever the split, the parts have to come to the whole. The stored total is the
    // figure somebody's balance was charged, so a breakdown that adds up to something
    // else is the breakdown that is wrong.
    [SkippableFact]
    public async Task TheMonthsAlwaysAddUpToTheApprovedTotal()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 30), new DateOnly(2026, 4, 10), 10m);
        await BookAsync(adaId, new DateOnly(2026, 5, 4), new DateOnly(2026, 5, 4), 0.5m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(
            Measure(engineering, "approvedDays"),
            engineering.Series["daysByMonth"].Sum(point => point.Value));
    }

    // A chart wants a continuous axis. With March and June booked and nothing between,
    // the months between are nought rather than absent.
    [SkippableFact]
    public async Task TheMonthsRunWithoutGapsBetweenTheFirstAndTheLast()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3), 2m);
        await BookAsync(adaId, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2), 2m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(
            ["2026-03", "2026-04", "2026-05", "2026-06"],
            engineering.Series["daysByMonth"].Select(point => point.Key).ToArray());
    }

    [SkippableFact]
    public async Task PeopleOnLeaveTodayAreCountedAgainstToday()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);

        // Ada is away over the pinned day; Ben was away last month.
        await BookAsync(adaId, Pinned.AddDays(-2), Pinned.AddDays(2), 5m);
        await BookAsync(benId, new DateOnly(2026, 5, 4), new DateOnly(2026, 5, 8), 5m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(1m, Measure(engineering, "onLeaveToday"));
    }

    // Deliberate, and the one place the summary does not follow the report's filters.
    // "On leave today" is a question about right now; answering it inside a filter for
    // last March would report nobody away and look like a quiet week.
    [SkippableFact]
    public async Task OnLeaveTodaySurvivesADateFilterThatExcludesToday()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        // Ada is away over the pinned day, was away in March, and is away again in July.
        await BookAsync(adaId, Pinned.AddDays(-2), Pinned.AddDays(2), 5m);
        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3), 2m);
        await BookAsync(adaId, new DateOnly(2026, 7, 6), new DateOnly(2026, 7, 10), 5m);

        // The leave dataset's date filter is a lower bound — its column is headed "From"
        // — so asking for July leaves out both the March absence and the one covering
        // today.
        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(
                provider,
                new Dictionary<string, string?> { ["startDate"] = "2026-07-01" }),
            "Engineering");

        // The day count follows the filter: July's absence only.
        Assert.Equal(5m, Measure(engineering, "approvedDays"));

        // The count of who is away right now does not, even though the absence it is
        // counting was filtered out of every other figure here.
        Assert.Equal(1m, Measure(engineering, "onLeaveToday"));
    }

    [SkippableFact]
    public async Task HalfDaysCountAsHalfADay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(
            adaId,
            new DateOnly(2026, 3, 2),
            new DateOnly(2026, 3, 2),
            0.5m,
            halfDay: true);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(0.5m, Measure(engineering, "approvedDays"));
        Assert.Equal(0.5m, Point(engineering, "daysByMonth", "2026-03"));
    }

    // ── leave by person, and a year of it ───────────────────────────────────

    [SkippableFact]
    public async Task EachDepartmentsDaysAreBrokenDownByWhoTookThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);
        Guid chidiId = await HireAsync(provider, "Chidi", _salesId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(benId, new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 10), 2m);
        await BookAsync(chidiId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3), 2m);

        ReportSummaryDto summary = await LeaveAsync(provider);
        ReportSummaryGroupDto engineering = Group(summary, "Engineering");

        Assert.Equal(5m, Point(engineering, "daysByPerson", adaId.ToString()));
        Assert.Equal(2m, Point(engineering, "daysByPerson", benId.ToString()));

        // Sales is the other group: the breakdown is of that department's own days.
        Assert.DoesNotContain(
            engineering.Series["daysByPerson"],
            point => point.Key == chidiId.ToString());

        Assert.Equal(2m, Point(Group(summary, "Sales"), "daysByPerson", chidiId.ToString()));
    }

    [SkippableFact]
    public async Task ThePeopleAreRankedByTheDaysTheyTook()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);
        Guid chidiId = await HireAsync(provider, "Chidi", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3), 2m);
        await BookAsync(benId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 13), 10m);
        await BookAsync(chidiId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);

        IReadOnlyList<ReportSeriesPointDto> ranked =
            Group(await LeaveAsync(provider), "Engineering").Series["daysByPerson"];

        Assert.Equal(
            [benId.ToString(), chidiId.ToString(), adaId.ToString()],
            [.. ranked.Select(point => point.Key)]);
    }

    // Keyed by id, labelled by name: two people share a name often enough that a name is
    // not a key, and a screen wanting to open the person needs the id anyway.
    [SkippableFact]
    public async Task TwoPeopleWithTheSameNameAreStillTwoPeople()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // HireAsync gives everybody the same surname and builds the sign-in address from
        // the first name, so the second one is hired under another name and renamed. Two
        // rows, one name between them, two different people.
        Guid firstId = await HireAsync(provider, "Ada", _engineeringId);
        Guid secondId = await HireAsync(provider, "Ben", _engineeringId);

        await RenameAsync(secondId, "Ada");

        await BookAsync(firstId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(secondId, new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 11), 3m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(2, engineering.Series["daysByPerson"].Count);
        Assert.Equal(5m, Point(engineering, "daysByPerson", firstId.ToString()));
        Assert.Equal(3m, Point(engineering, "daysByPerson", secondId.ToString()));
    }

    // The breakdown is of the days in the measure above it, so the two cannot disagree.
    [SkippableFact]
    public async Task ThePeopleAddUpToTheDepartmentsApprovedDays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(adaId, new DateOnly(2026, 4, 6), new DateOnly(2026, 4, 8), 3m);
        await BookAsync(benId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3), 2m);

        // Refused, so it is not leave anybody took and belongs in neither figure.
        await BookAsync(
            benId,
            new DateOnly(2026, 5, 4),
            new DateOnly(2026, 5, 8),
            5m,
            LeaveRequestStatus.Rejected);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Equal(
            Measure(engineering, "approvedDays"),
            engineering.Series["daysByPerson"].Sum(point => point.Value));

        Assert.Equal(10m, Measure(engineering, "approvedDays"));
    }

    // Somebody who asked and was turned down is not a row in the breakdown: a department
    // that asks a lot and is refused is not one that is never at its desk.
    [SkippableFact]
    public async Task SomebodyWhoTookNothingIsNotARowInTheBreakdown()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(
            benId,
            new DateOnly(2026, 3, 2),
            new DateOnly(2026, 3, 6),
            5m,
            LeaveRequestStatus.Pending);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider), "Engineering");

        Assert.Single(engineering.Series["daysByPerson"]);
        Assert.Equal(1m, Measure(engineering, "pendingRequests"));
    }

    // A year, which needs both ends. With only a lower bound the narrowest question was
    // "from January onwards", which on a leave register takes next year's bookings with
    // it.
    [SkippableFact]
    public async Task AYearCanBeAskedForAndStopsAtItsEnd()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2025, 11, 3), new DateOnly(2025, 11, 7), 5m);
        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(adaId, new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 5), 5m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider, new Dictionary<string, string?>
            {
                ["startDate"] = "2026-01-01",
                ["endDate"] = "2026-12-31",
            }),
            "Engineering");

        Assert.Equal(5m, Measure(engineering, "approvedDays"));
        Assert.Equal(5m, Point(engineering, "daysByPerson", adaId.ToString()));
    }

    // Overlap at both ends, matching the register: absence that began before the window
    // and runs into it is absence inside it, and it is counted whole because half a
    // request is not a thing anybody took.
    [SkippableFact]
    public async Task AbsenceStraddlingTheStartOfTheWindowCountsWhole()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2025, 12, 29), new DateOnly(2026, 1, 2), 5m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider, new Dictionary<string, string?>
            {
                ["startDate"] = "2026-01-01",
                ["endDate"] = "2026-12-31",
            }),
            "Engineering");

        Assert.Equal(5m, Measure(engineering, "approvedDays"));

        // And the months still add up to it, which is why it is not clipped.
        Assert.Equal(
            5m,
            engineering.Series["daysByMonth"].Sum(point => point.Value));
    }

    [SkippableFact]
    public async Task AbsenceBeginningAfterTheWindowIsOutsideIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2027, 1, 4), new DateOnly(2027, 1, 8), 5m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider, new Dictionary<string, string?>
            {
                ["startDate"] = "2026-01-01",
                ["endDate"] = "2026-12-31",
            }),
            "Engineering");

        Assert.Equal(0m, Measure(engineering, "approvedDays"));
        Assert.Empty(engineering.Series["daysByPerson"]);
    }

    // The one figure that ignores the date filter ignores both ends of it, not just the
    // one that was there before.
    [SkippableFact]
    public async Task OnLeaveTodaySurvivesAWindowThatEndsBeforeToday()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        // Today is 15 June 2026.
        await BookAsync(adaId, new DateOnly(2026, 6, 15), new DateOnly(2026, 6, 19), 5m);
        await BookAsync(adaId, new DateOnly(2026, 2, 2), new DateOnly(2026, 2, 6), 5m);

        ReportSummaryGroupDto engineering = Group(
            await LeaveAsync(provider, new Dictionary<string, string?>
            {
                ["startDate"] = "2026-01-01",
                ["endDate"] = "2026-02-28",
            }),
            "Engineering");

        Assert.Equal(5m, Measure(engineering, "approvedDays"));
        Assert.Equal(1m, Measure(engineering, "onLeaveToday"));
    }

    [SkippableFact]
    public async Task AnEndDateThatIsNotADateGivesZeroesRatherThanEverything()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);

        ReportSummaryDto summary = await LeaveAsync(provider, new Dictionary<string, string?>
        {
            ["endDate"] = "last December",
        });

        Assert.Equal(0m, Measure(summary.Total, "approvedDays"));
        Assert.Empty(summary.Groups);
    }

    // The rows and the totals answer the same question, which is the promise the whole
    // endpoint rests on.
    [SkippableFact]
    public async Task TheWindowNarrowsTheRowsAndTheTotalsAlike()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await BookAsync(adaId, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 6), 5m);
        await BookAsync(adaId, new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 5), 5m);

        Dictionary<string, string?> filters = new()
        {
            ["startDate"] = "2026-01-01",
            ["endDate"] = "2026-12-31",
        };

        ReportRunResult run = await Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = "leave",
            Filters = filters,
            PageSize = 200,
        });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(1, run.Table!.Rows.TotalItems);

        Assert.Equal(
            5m, Measure((await LeaveAsync(provider, filters)).Total, "approvedDays"));
    }

    // ── the same gates as the rows ──────────────────────────────────────────

    [SkippableFact]
    public async Task TheSummaryHonoursTheSameFiltersAsTheReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportSummaryDto summary = await HeadcountAsync(
            provider,
            new Dictionary<string, string?> { ["department"] = "Engineering" });

        // One group, and a company total that is that department — because that is what
        // the report's own rows would be under the same filter.
        ReportSummaryGroupDto only = Assert.Single(summary.Groups);

        Assert.Equal("Engineering", only.Name);
        Assert.Equal(1m, Measure(only, "inPost"));
        Assert.Equal(1m, Measure(summary.Total, "inPost"));
    }

    // A bug found building this, and fixed in the rows rather than worked around in the
    // totals. The employees dataset declared startDate filterable and narrowed on it
    // nowhere, so a report filtered by start date came back as the whole roster. Both
    // halves are asserted here because the point is that they agree: a total that
    // narrowed on a date its own rows ignored would contradict the table under it.
    [SkippableFact]
    public async Task TheStartDateFilterNarrowsTheRowsAndTheTotalsAlike()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId, startDate: new DateOnly(2026, 4, 3));
        await HireAsync(
            provider, "Ben", _engineeringId, startDate: new DateOnly(2026, 5, 6));

        Dictionary<string, string?> filters = new() { ["startDate"] = "2026-04-03" };

        ReportRunResult run = await Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = "employees",
            Filters = filters,
            PageSize = 200,
        });

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["fullName"]);

        Assert.Equal(
            1m, Measure((await HeadcountAsync(provider, filters)).Total, "inPost"));
    }

    // The guard against the two halves drifting. Every filter the employees dataset
    // declares is applied to the rows by one mechanism and to the totals by another —
    // the rows go through the employee service and narrow grade and gender in memory,
    // the totals narrow everything in SQL — so "they agree" is a thing to assert rather
    // than assume. One row per filter, counted both ways.
    [SkippableTheory]
    [InlineData("fullName", "Ada")]
    [InlineData("department", "Engineering")]
    [InlineData("employmentType", "PartTime")]
    [InlineData("grade", "L5")]
    [InlineData("gender", "Female")]
    [InlineData("status", "Active")]
    [InlineData("startDate", "2026-04-03")]

    // Job title joined the list when it got its own exact filter. It was declared
    // filterable and fed to a name search that does not look at job titles, so both
    // halves ignored it — and agreed, at three, which is how this theory would have
    // passed on a filter that did nothing. Hence the assertion at the bottom that the
    // narrowing happened at all.
    [InlineData("jobTitle", "Site Engineer")]
    public async Task TheTotalsCountTheSamePeopleTheRowsShow(string column, string value)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Ada matches every one of the filters above; the other two match none of them.
        Guid adaId = await HireAsync(
            provider,
            "Ada",
            _engineeringId,
            employmentType: EmploymentType.PartTime,
            startDate: new DateOnly(2026, 4, 3),
            jobTitle: "Site Engineer");

        await DescribeAsync(adaId, grade: "L5", gender: "Female");

        // On probation rather than active, so that the status case narrows to Ada like
        // every other case here. Still in post, so an unfiltered total would be three.
        await SetStatusAsync(
            await HireAsync(
                provider, "Ben", _salesId, startDate: new DateOnly(2025, 2, 1)),
            EmployeeStatus.Probation);

        await SetStatusAsync(
            await HireAsync(
                provider, "Chidi", _salesId, startDate: new DateOnly(2025, 3, 1)),
            EmployeeStatus.Probation);

        Dictionary<string, string?> filters = new() { [column] = value };

        ReportRunResult run = await Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = "employees",
            Filters = filters,
            PageSize = 200,
        });

        Assert.True(run.Succeeded, run.Outcome.ToString());

        ReportSummaryDto summary = await HeadcountAsync(provider, filters);

        // The point of the test: the two halves count the same people.
        Assert.Equal(run.Table!.Rows.TotalItems, Measure(summary.Total, "inPost"));

        // And that the filter did narrow — without this, a filter ignored by both halves
        // would agree at three and pass.
        Assert.Equal(1m, Measure(summary.Total, "inPost"));
    }

    // The same promise on the leave side, where the date filter is the one that caught
    // this: the register matches on overlap, so a fortnight that began before the date
    // asked for is still absence inside it.
    [SkippableFact]
    public async Task ALeaveFilterCountsTheSameRequestsTheRowsShow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        // Begins in March and runs into April. Asked for from 1 April, the register
        // includes it — it is absence during April — so the total has to as well.
        await BookAsync(adaId, new DateOnly(2026, 3, 30), new DateOnly(2026, 4, 10), 10m);
        await BookAsync(adaId, new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9), 5m);

        Dictionary<string, string?> filters = new() { ["startDate"] = "2026-04-01" };

        ReportRunResult run = await Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = "leave",
            Filters = filters,
            PageSize = 200,
        });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(1, run.Table!.Rows.TotalItems);

        ReportSummaryDto summary = await LeaveAsync(provider, filters);

        // The whole ten days, including the two that fell in March: the filter chooses
        // which requests count, not which of their days do.
        Assert.Equal(10m, Measure(summary.Total, "approvedDays"));
        Assert.Equal(2m, Point(summary.Total, "daysByMonth", "2026-03"));
    }

    [SkippableFact]
    public async Task AFilterTheDatasetCannotHonourIsRefusedRatherThanIgnored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportSummaryResult result = await SummariseAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["age"] = "40" });

        Assert.Equal(ReportOutcome.NotFilterable, result.Outcome);
        Assert.Equal("age", result.Column);
    }

    [SkippableFact]
    public async Task AnUnknownDatasetIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ReportOutcome.UnknownDataset,
            (await SummariseAsync(provider, "nonsense")).Outcome);
    }

    // The leak a summary makes easy. A department-scoped manager has no rows for Sales
    // and must have no figures for it either — a total is a fact about people they
    // cannot see, arrived at without a single row appearing to give it away.
    [SkippableFact]
    public async Task ADepartmentScopedViewerGetsTotalsForTheirOwnDepartmentOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await HireAsync(provider, "Ben", _engineeringId);
        await HireAsync(provider, "Chidi", _salesId);

        await ScopeToEngineeringAsync(provider, adaId);

        ReportSummaryDto summary = await HeadcountAsync(provider);

        ReportSummaryGroupDto only = Assert.Single(summary.Groups);

        Assert.Equal("Engineering", only.Name);
        Assert.Equal(2m, Measure(only, "inPost"));

        // And the company total is their company, not the company.
        Assert.Equal(2m, Measure(summary.Total, "inPost"));
    }

    [SkippableFact]
    public async Task AnOrdinaryEmployeeCannotAskForTotalsAtAll()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ActAsync(provider, adaId, "ada");

        // The same answer the rows give them: as though the dataset were not there.
        Assert.Equal(
            ReportOutcome.UnknownDataset,
            (await SummariseAsync(provider, "employees")).Outcome);
    }

    [SkippableFact]
    public async Task TheDayTheFiguresWereReadIsOnTheAnswer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportSummaryDto summary = await HeadcountAsync(provider);

        Assert.Equal(
            TenantClock.DayOf(
                _clock.GetUtcNow(), TenantClock.DefaultFor(Domain.Common.CountryCode.Nigeria)),
            summary.AsOf);
    }

    // ── seeding ─────────────────────────────────────────────────────────────

    // Written straight to the register rather than submitted through the service.
    //
    // The service is the right way to make a request and the wrong way to arrange one:
    // submitting goes through notice periods, blackouts, balances and an approval chain,
    // none of which these tests are about, and every one of which can refuse a date a
    // test needs. The stored total is the figure that matters here, and it is stored
    // rather than recomputed — so writing it is writing what the service would have
    // written.
    private async Task BookAsync(
        Guid employeeId,
        DateOnly start,
        DateOnly end,
        decimal days,
        LeaveRequestStatus status = LeaveRequestStatus.Approved,
        string type = "annual",
        bool halfDay = false)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid leaveTypeId = await seed.LeaveTypes
            .Where(candidate => candidate.Code == type)
            .Select(candidate => candidate.Id)
            .FirstAsync();

        seed.LeaveRequests.Add(new LeaveRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            LeaveTypeId = leaveTypeId,
            StartDate = start,
            EndDate = end,
            IsHalfDay = halfDay,
            TotalDays = days,
            LeaveYearStart = new DateOnly(start.Year, 1, 1),
            Status = status,
            SubmittedAt = _clock.GetUtcNow(),
            DecidedAt = status == LeaveRequestStatus.Pending ? null : _clock.GetUtcNow(),
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();
    }

    private async Task RenameAsync(Guid employeeId, string firstName)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.SingleAsync(
            employee => employee.Id == employeeId);

        row.FirstName = firstName;

        await seed.SaveChangesAsync();
    }

    // Grade and gender, which the employee request does not carry.
    private async Task DescribeAsync(Guid employeeId, string grade, string gender)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.SingleAsync(
            employee => employee.Id == employeeId);

        row.Grade = grade;
        row.Gender = gender;

        await seed.SaveChangesAsync();
    }

    private async Task SetStatusAsync(Guid employeeId, EmployeeStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.SingleAsync(
            employee => employee.Id == employeeId);

        row.Status = status;

        await seed.SaveChangesAsync();
    }

    // Takes somebody out of every department, which the register will not do at
    // creation: a department is required there.
    private async Task UnassignAsync(Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.SingleAsync(
            employee => employee.Id == employeeId);

        row.DepartmentId = null;

        await seed.SaveChangesAsync();
    }

    // Narrows the signed-in caller to Engineering by rewriting the level they hold.
    //
    // The scope goes on the level rather than on each module permission: it is one
    // answer for the whole level, which is what makes intersecting scopes across several
    // levels well defined — see AccessLevelPermissions.
    private async Task ScopeToEngineeringAsync(ServiceProvider provider, Guid employeeId)
    {
        await ActAsync(provider, employeeId, "ada");

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = await seed.TenantMemberships
            .Where(membership => membership.EmployeeId == employeeId)
            .Select(membership => membership.UserId)
            .FirstAsync();

        AccessLevel level = await seed.AccessLevels.SingleAsync(
            candidate => candidate.TemplateSlug == Roles.ToSlug(Role.HrManager));

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = level.Id,
            AssignedAt = _clock.GetUtcNow(),
        });

        level.Scope = DataScope.Departments(_engineeringId);
        level.Status = AccessLevelStatus.Active;

        await seed.SaveChangesAsync();
    }

    private async Task ActAsync(ServiceProvider provider, Guid employeeId, string handle)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = handle,
                LastName = "Adeyemi",
                Email = $"{handle}@acme.com",
                NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = _clock.GetUtcNow(),
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = MembershipStatus.Active,
                CreatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }
}
