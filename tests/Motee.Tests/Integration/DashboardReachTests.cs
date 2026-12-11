using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Dashboard;
using Motee.Application.Employees;
using Motee.Application.Learning;
using Motee.Application.Organisation;
using Motee.Domain.Learning;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// How much of the company a dashboard panel counts.
//
// Every panel was gated and none was narrowed. The permission attribute asks whether the
// caller may open the employee list; it says nothing about *whose* records they may read,
// and the service then counted everybody. So a department-scoped HR user — a real
// configuration, and the whole reason DataScope exists — opened the front page and saw the
// company's headcount, the company's gender split, the company's absences, and named lists
// of people outside their department with things wrong on their records.
//
// Aggregates and named rows are not the same severity and both are wrong. A headcount is a
// number somebody should not have; the untaken-leave and HR-actions panels hand over names,
// departments and balances, which is the employee list arriving by another route.
//
// The scope cannot come from the endpoint. A controller's GrantedScope() returns what the
// handler resolved for the module named on *that* endpoint, and three of these panels span
// several modules — so it is resolved per panel, against that panel's own module, the way
// ReportService does it. These tests are written against that rule rather than against the
// implementation: each asks whether a department-scoped viewer sees the other department.
[Collection(PostgresCollection.Name)]
public class DashboardReachTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _engineeringId;
    private Guid _salesId;
    private Guid _annualTypeId;

    private Guid _adaId;
    private Guid _benId;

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

        // The owner by default, who reaches everything. Each test that cares about
        // narrowing swaps to the department-scoped user below — so a test that forgot to
        // would see the whole company and fail, rather than passing because nobody was
        // signed in.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        IDepartmentService departments = Resolve<IDepartmentService>(provider);

        _engineeringId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        // One person each side of the boundary, which is all it takes: the viewer below
        // reaches Engineering, so every panel must show Ada and must not show Ben.
        _adaId = await HireAsync(provider, "Ada", _engineeringId, gender: "female");
        _benId = await HireAsync(provider, "Ben", _salesId, gender: "male");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual").Select(type => type.Id).FirstAsync();
        }

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IDashboardService Dashboard(ServiceProvider provider) =>
        Resolve<IDashboardService>(provider);

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid departmentId,
        string? gender = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            Gender = gender,
            StartDate = new DateOnly(2020, 1, 10),
        })).Employee!.Id;

    // A user whose access level reaches Engineering and nothing else, holding every module
    // the dashboard panels are gated on. Holding the module is the point: this caller
    // passes every permission attribute on the controller, so anything they should not see
    // has to be kept from them by the scope rather than by the gate.
    private async Task ActAsEngineeringHrAsync(ServiceProvider provider)
    {
        Guid userId = Guid.NewGuid();
        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = "Ada",
                LastName = "Adeyemi",
                Email = "ada-hr@acme.com",
                NormalizedEmail = "ADA-HR@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = _adaId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = "Engineering HR",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = new DataScope
                {
                    Kind = DataScopeKind.Department,
                    DepartmentIds = [_engineeringId],
                },
                Permissions =
                [
                    .. new[]
                    {
                        "organization.employees",
                        "time-payroll.attendance",
                        "time-payroll.leave",
                        "talent.training",
                    }
                    .Select(module => new ModulePermission
                    {
                        Module = module,
                        Access = true,
                        Actions = [PermissionAction.View],
                    }),
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    // The scope the Engineering HR user resolves to, for a service that takes its viewer
    // as an argument rather than resolving one itself. The dashboard resolves its own
    // because its panels span modules; the learning summary is one module and its own
    // endpoint's scope is the right one, so the controller passes Caller().
    private Viewer ForEngineering() =>
        Viewer.Of(
            new DataScope
            {
                Kind = DataScopeKind.Department,
                DepartmentIds = [_engineeringId],
            },
            null);

    // Leave nobody has taken, so the untaken-leave panel has somebody to list. Carry-over
    // is set to zero so every available day is a day at risk.
    private async Task AtRiskAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        LeavePolicy policy = await seed.LeavePolicies
            .FirstAsync(candidate => candidate.LeaveTypeId == _annualTypeId);

        policy.CarryOverAllowed = false;
        policy.MaxCarryOverDays = 0m;

        await seed.SaveChangesAsync();
    }

    // ── the people panel ────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheHeadcountCountsOnlyTheDepartmentTheViewerReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsEngineeringHrAsync(provider);

        PeopleDashboardDto people = await Dashboard(provider).PeopleAsync();

        Assert.Equal(1, people.Headcount.Total);
    }

    // The splits too, not only the total. A department breakdown naming Sales tells this
    // viewer that Sales exists and how many people are in it, which is the same disclosure
    // in a different shape.
    [SkippableFact]
    public async Task TheDepartmentSplitShowsOnlyTheirOwnDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsEngineeringHrAsync(provider);

        PeopleDashboardDto people = await Dashboard(provider).PeopleAsync();

        Assert.Equal(
            ["Engineering"],
            people.ByDepartment.Select(row => row.Label).ToArray());
    }

    // Gender is the one that matters most on this panel: it is a special category, it is
    // not on the employee list screen, and a two-person split in a small department can
    // identify somebody.
    [SkippableFact]
    public async Task TheGenderSplitCountsOnlyTheirOwnDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsEngineeringHrAsync(provider);

        PeopleDashboardDto people = await Dashboard(provider).PeopleAsync();

        Assert.Equal(1, people.ByGender.Sum(row => row.Count));
    }

    // ── the attendance panel ────────────────────────────────────────────────

    // CompanyDayAsync returns everybody in post including those with nothing recorded, so
    // the total is the roster size — which makes this a clean test of reach without
    // seeding a single clock-in.
    [SkippableFact]
    public async Task TodaysAttendanceCoversOnlyTheDepartmentTheViewerReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsEngineeringHrAsync(provider);

        AttendanceDashboardDto attendance = await Dashboard(provider).AttendanceAsync();

        Assert.Equal(1, attendance.Today.Total);
    }

    // And the named lists under it, which carry a name and a department per row.
    //
    // Both directions in one test on purpose. "The scoped viewer cannot see Ben" passes
    // trivially when the lists are empty — and with no clock-ins seeded they could well
    // be — so the owner's view is asserted first. If Ben is not named for somebody who
    // reaches everyone, this fails and says the test was proving nothing.
    [SkippableFact]
    public async Task TheNamedAttendanceListsNameNobodyOutsideTheirDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Ben is off today, which is what puts him in a named list at all. Without this
        // nobody has a status the panel names — an employee with no record derives as
        // NotClockedIn, and that is a count rather than a list — so the assertion below
        // would pass against an empty collection and prove nothing.
        await OnLeaveTodayAsync(_benId);

        Assert.Contains(
            "Ben Adeyemi", await NamedAttendanceAsync(provider));

        await ActAsEngineeringHrAsync(provider);

        Assert.DoesNotContain(
            "Ben Adeyemi", await NamedAttendanceAsync(provider));
    }

    private async Task OnLeaveTodayAsync(Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.LeaveRequests.Add(new LeaveRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            LeaveTypeId = _annualTypeId,
            StartDate = Today,
            EndDate = Today,
            TotalDays = 1m,
            LeaveYearStart = new DateOnly(Today.Year, 1, 1),
            Status = LeaveRequestStatus.Approved,
            SubmittedAt = DateTimeOffset.UtcNow,
            DecidedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private static async Task<string[]> NamedAttendanceAsync(ServiceProvider provider)
    {
        AttendanceDashboardDto attendance = await Dashboard(provider).AttendanceAsync();

        return
        [
            .. attendance.Absent.Select(row => row.Name),
            .. attendance.Late.Select(row => row.Name),
            .. attendance.OnLeave.Select(row => row.Name),
        ];
    }

    // ── the untaken-leave panel ─────────────────────────────────────────────

    // The highest-severity of these: named people, their department and how many days of
    // leave they are carrying.
    [SkippableFact]
    public async Task UntakenLeaveListsNobodyOutsideTheDepartmentTheViewerReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AtRiskAsync();
        await ActAsEngineeringHrAsync(provider);

        UntakenLeaveDashboardDto untaken = await Dashboard(provider).UntakenLeaveAsync();

        Assert.DoesNotContain(
            _benId, untaken.AtRisk.Select(row => row.EmployeeId));
        Assert.DoesNotContain(
            "Ben Adeyemi", untaken.AtRisk.Select(row => row.EmployeeName));
    }

    // ── the HR actions panel ────────────────────────────────────────────────

    // Eleven categories of named rows — people with expiring documents, incomplete
    // records, overdue reviews, unreturned assets. Any one of them naming somebody outside
    // the viewer's reach is the employee list arriving by another route.
    [SkippableFact]
    public async Task HrActionsNameNobodyOutsideTheDepartmentTheViewerReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsEngineeringHrAsync(provider);

        HrActionsDashboardDto actions = await Dashboard(provider).HrActionsAsync();

        string[] named =
        [
            .. actions.Categories
                .SelectMany(category => category.Actions)
                .Select(action => action.Detail ?? string.Empty),
        ];

        Assert.DoesNotContain(named, detail => detail.Contains("Ben", StringComparison.Ordinal));

        // Ada's own incomplete record is still there, so this is narrowing rather than
        // emptying — a panel that returned nothing would pass the assertion above and be
        // useless.
        Assert.Contains(named, detail => detail.Contains("Ada", StringComparison.Ordinal));
    }

    // ── the lifecycle panel ─────────────────────────────────────────────────

    // Counts only, no names — the lower-severity half, and still a figure about people
    // this viewer does not reach.
    [SkippableFact]
    public async Task TheLifecycleRosterStageCountsOnlyTheirOwnDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsEngineeringHrAsync(provider);

        LifecycleDashboardDto lifecycle = await Dashboard(provider).LifecycleAsync();

        // The stage standing for people in post. Found by its count rather than asserted
        // positionally so a reordering of the stages does not rewrite this test.
        LifecycleStageDto? roster = lifecycle.Stages
            .FirstOrDefault(stage => stage.Key == "develop-perform-retain");

        Assert.NotNull(roster);
        Assert.Equal(1, roster.Count);
    }

    // ── the learning summary ────────────────────────────────────────────────

    // Not a dashboard panel, and here because it is the same gap: an aggregate gated at
    // DirectReports and counted over the whole company. Its own controller comment named
    // it as the lower-severity half of this one and said it was tracked with it, so it
    // is fixed and tested with it rather than left behind on its own.
    //
    // The catalogue figures stay whole — how many courses exist is not a fact about
    // anybody. The enrolment figures are about people and narrow.
    [SkippableFact]
    public async Task TheLearningSummaryCountsEnrolmentsOnlyForPeopleTheViewerReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid courseId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Courses.Add(new Course
            {
                Id = courseId,
                TenantId = _tenantId,
                Title = "Fire safety",
                Status = CourseStatus.Active,
                IsMandatory = true,
                DurationHours = 2m,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            foreach (Guid employeeId in new[] { _adaId, _benId })
            {
                seed.CourseEnrollments.Add(new CourseEnrollment
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantId,
                    CourseId = courseId,
                    EmployeeId = employeeId,
                    Status = EnrollmentStatus.Completed,
                    EnrolledOn = new DateOnly(2026, 1, 10),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            }

            await seed.SaveChangesAsync();
        }

        // The owner first, so the figures are known to be two before anything narrows.
        LearningSummaryDto everybody = await Resolve<ILearningService>(provider)
            .SummaryAsync(Viewer.Everything);

        Assert.Equal(2, everybody.Enrollments);

        LearningSummaryDto mine = await Resolve<ILearningService>(provider)
            .SummaryAsync(ForEngineering());

        Assert.Equal(1, mine.Enrollments);
        Assert.Equal(1, mine.Completed);

        // The catalogue is unchanged: the course still exists for everybody.
        Assert.Equal(1, mine.Courses);
        Assert.Equal(2m, mine.HoursDelivered);
    }

    // ── not over-narrowed ───────────────────────────────────────────────────

    // The other half of the rule, and the one a careless fix breaks: somebody whose scope
    // is the whole company must still see the whole company. A panel narrowed to the
    // caller's own record would pass every test above.
    [SkippableFact]
    public async Task AnOrganisationWideViewerStillSeesEverybody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // The owner, who has no access level and reaches everything.
        PeopleDashboardDto people = await Dashboard(provider).PeopleAsync();

        Assert.Equal(2, people.Headcount.Total);
        Assert.Equal(2, people.ByDepartment.Sum(row => row.Count));

        AttendanceDashboardDto attendance = await Dashboard(provider).AttendanceAsync();

        Assert.Equal(2, attendance.Today.Total);
    }
}
