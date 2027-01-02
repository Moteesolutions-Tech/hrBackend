using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Leave;
using Motee.Application.Organisation;
using Motee.Application.Reports;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Contracts;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Learning;
using Motee.Domain.Offboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Performance;
using Motee.Domain.Relations;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Reporting over the declared datasets.
//
// Two things are being pinned. That a report carries the same narrowing as the screen
// it reports on — a report is the same data in a different shape, and the scope has to
// come from the dataset's own module rather than from the reports endpoint. And that a
// filter the dataset cannot honour is refused rather than ignored, because a report
// that quietly drops "department = Engineering" answers a different question and looks
// right doing it.
[Collection(PostgresCollection.Name)]
public class ReportServiceTests(PostgresFixture fixture)
{
    // Pinned, and mid-year on purpose.
    //
    // Several of these tests book or record something a few weeks out and then expect
    // to read it back. Measured from the real clock, that date crossed into the next
    // leave year once the calendar reached December — where the monthly-accruing annual
    // policy has nothing accrued yet, so the booking was refused for an insufficient
    // balance and a test about *reports* failed for a reason that had nothing to do
    // with them. The same hazard LeaveBlackoutTests already guards against.
    //
    // June keeps every window inside one leave year with most of the entitlement
    // accrued, and keeps "today" far from both a month boundary and midnight.
    private static readonly DateOnly Pinned = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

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

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid departmentId,
        Guid? managerId = null,
        DateOnly? dateOfBirth = null,
        string? gender = null,
        string? grade = null,
        Guid? branchId = null,
        string? workLocation = null,
        DateOnly? startDate = null,
        string jobTitle = "Engineer") =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = jobTitle,
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            ManagerId = managerId,
            DateOfBirth = dateOfBirth,
            Gender = gender,
            Grade = grade,
            BranchId = branchId,
            WorkLocation = workLocation,
            StartDate = startDate ?? new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    private static Task<ReportRunResult> RunAsync(
        ServiceProvider provider,
        string dataset,
        IReadOnlyDictionary<string, string?>? filters = null,
        IReadOnlyList<string>? columns = null) =>
        Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = dataset,
            Filters = filters,
            Columns = columns,
            PageSize = 200,
        });

    // ── the catalogue ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheOwnerIsOfferedEveryDatasetWithItsRealCount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        IReadOnlyList<ReportDatasetDto> offered = await Reports(provider).DatasetsAsync();

        Assert.Equal(ReportCatalogue.All.Count, offered.Count);

        ReportDatasetDto employees = offered.First(dataset => dataset.Key == "employees");

        // The count comes through the same provider the report runs through, so it is
        // the number of rows the caller would actually get — not the size of the table.
        Assert.Equal(2, employees.RecordCount);
        Assert.Equal("Employees / Headcount", employees.Label);
        Assert.NotEmpty(employees.Columns);
    }

    // The case that makes the Self rule necessary. SelfServicePolicy grants every
    // signed-in employee View at Self scope on these modules, so "any scope at all"
    // would list every dataset to everybody — and a report of yourself is what your
    // own screens are for.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeIsOfferedNoDatasets()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ActAsync(provider, adaId, "ada");

        Assert.Empty(await Reports(provider).DatasetsAsync());

        // And running one anyway comes back as though it did not exist, rather than
        // confirming that something they cannot read is there.
        Assert.Equal(
            ReportOutcome.UnknownDataset,
            (await RunAsync(provider, "employees")).Outcome);
    }

    // ── rows ────────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AReportReturnsTheColumnsAskedForInOrder()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportRunResult run = await RunAsync(
            provider, "employees", columns: ["department", "fullName"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());

        ReportTableDto table = run.Table!;

        Assert.Equal(["department", "fullName"], table.Columns.Select(c => c.Key).ToArray());

        IReadOnlyDictionary<string, string?> row = Assert.Single(table.Rows.Items);

        // Only what was asked for. Building every column and letting the client pick
        // would put a phone number in a payload somebody deliberately left out.
        Assert.Equal(["department", "fullName"], row.Keys.Order().ToArray().Order().ToArray());
        Assert.Equal("Engineering", row["department"]);
        Assert.Equal("Ada Adeyemi", row["fullName"]);
    }

    [SkippableFact]
    public async Task TheDayTheFiguresWereReadIsOnTheAnswer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportRunResult run = await RunAsync(provider, "employees");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        // The tenant's own day, not UTC's. This company is Nigerian, so for the hour
        // before midnight UTC it is already tomorrow in Lagos — and a report headed
        // with yesterday's date is wrong for everybody reading it. Read from the pinned
        // instant through the same clock the service uses, so neither the hour nor the
        // zone can make this disagree.
        Assert.Equal(
            TenantClock.DayOf(
                _clock.GetUtcNow(), TenantClock.DefaultFor(CountryCode.Nigeria)),
            run.Table!.AsOf);
    }

    // ── filters ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AFilterNarrowsByName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["department"] = "Engineering" });

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["fullName"]);
    }

    // Case-insensitive, because a filter carries what somebody typed.
    [SkippableFact]
    public async Task ADepartmentFilterIgnoresCase()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["department"] = "engineering" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Single(run.Table!.Rows.Items);
    }

    // No rows rather than every row. A filter naming a department that does not exist
    // has an answer, and it is not "here is the whole company".
    [SkippableFact]
    public async Task AFilterForSomethingThatDoesNotExistReturnsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["department"] = "Marketing" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Empty(run.Table!.Rows.Items);
        Assert.Equal(0, run.Table.Rows.TotalItems);
    }

    [SkippableFact]
    public async Task AStatusThatIsNotAStatusReturnsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["status"] = "Purple" });

        // Not the whole table, which would be the worst of the available answers.
        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Empty(run.Table!.Rows.Items);
    }

    // The refusal that matters. Ignoring it would answer a different question.
    [SkippableFact]
    public async Task AFilterOnAColumnThatCannotBeNarrowedIsRefusedByName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportRunResult refused = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["email"] = "ada@" });

        Assert.Equal(ReportOutcome.NotFilterable, refused.Outcome);
        Assert.Equal("email", refused.Column);
    }

    [SkippableFact]
    public async Task AnUnknownDatasetIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ReportOutcome.UnknownDataset,
            (await RunAsync(provider, "payroll")).Outcome);
    }

    // ── the leave dataset ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheLeaveReportReadsTheLeaveRegister()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        Guid annualTypeId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual")
                .Select(type => type.Id)
                .FirstAsync();
        }

        // Thirty days out from the pinned day: clear of the seeded 14-day notice rule,
        // and inside the same leave year so the entitlement has accrued.
        DateOnly start = Pinned.AddDays(30);

        Assert.True((await Resolve<ILeaveRequestService>(provider).SubmitAsync(
            new LeaveRequestSubmission
            {
                EmployeeId = adaId,
                LeaveTypeId = annualTypeId,
                StartDate = start,
                EndDate = start.AddDays(2),
                Reason = "Holiday",
            })).Succeeded);

        ReportRunResult run = await RunAsync(provider, "leave");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("Annual Leave", row["type"]);
        Assert.Equal("Engineering", row["department"]);

        // ISO on the wire, so the value means one day whatever the reader's locale.
        Assert.Equal(start.ToString("yyyy-MM-dd"), row["startDate"]);
        Assert.Equal("false", row["isHalfDay"]);
    }

    // ── signing in as somebody ──────────────────────────────────────────────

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
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    // ── the columns the reports screen reads ────────────────────────────────

    // Derived against the tenant's own today rather than stored, so a birthday does not
    // need a nightly job to become true. Pinned with dates relative to today so the
    // test does not quietly start failing next year.
    [SkippableFact]
    public async Task AgeAndTenureAreDerivedRatherThanStored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly today = Pinned;

        await HireAsync(
            provider,
            "Ada",
            _engineeringId,
            dateOfBirth: today.AddYears(-30),
            startDate: today.AddYears(-2));

        ReportRunResult run = await RunAsync(
            provider, "employees", columns: ["age", "tenureYears"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("30", row["age"]);
        Assert.Equal("2", row["tenureYears"]);
    }

    // Empty rather than "0". The age breakdown buckets this column, and a missing date
    // of birth landing in the under-twenties is a chart that is wrong rather than
    // incomplete.
    [SkippableFact]
    public async Task AMissingDateOfBirthGivesNoAgeRatherThanZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportRunResult run = await RunAsync(provider, "employees", columns: ["age"]);

        Assert.Equal(string.Empty, Assert.Single(run.Table!.Rows.Items)["age"]);
    }

    [SkippableFact]
    public async Task GenderAndGradeComeThrough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId, gender: "Female", grade: "G7");

        ReportRunResult run = await RunAsync(
            provider, "employees", columns: ["gender", "grade"]);

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        // The stored token, not a label. The reports screen names the vocabulary it
        // expects in its own row shape — female, male, non_binary, prefer_not_to_say —
        // and maps each to words itself, so a column that arrived capitalised would miss
        // every filter it was meant to feed. The one place the server labels a gender is
        // the demographics chart, whose figures are printed verbatim.
        Assert.Equal(Genders.Female, row["gender"]);
        Assert.Equal("G7", row["grade"]);
    }

    // Branch region, then branch city, then the employee's own work location — the
    // chain the reports screen uses, so a region chart drawn from this agrees with it.
    [SkippableFact]
    public async Task RegionPrefersTheBranchAndFallsBackToTheWorkLocation()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid lagos = (await Resolve<IBranchService>(provider).CreateAsync(new BranchRequest
        {
            Name = "Lagos Office",
            Code = "LAG",
            City = "Lagos",
            Region = "South West",
        })).Branch!.Id;

        // A branch with a city but no region, to prove the fallback rather than assume
        // it.
        Guid abuja = (await Resolve<IBranchService>(provider).CreateAsync(new BranchRequest
        {
            Name = "Abuja Office",
            Code = "ABJ",
            City = "Abuja",
        })).Branch!.Id;

        await HireAsync(provider, "Ada", _engineeringId, branchId: lagos);
        await HireAsync(provider, "Ben", _engineeringId, branchId: abuja);
        await HireAsync(provider, "Cara", _engineeringId, workLocation: "Remote — Kenya");
        await HireAsync(provider, "Dele", _engineeringId);

        ReportRunResult run = await RunAsync(
            provider, "employees", columns: ["fullName", "region"]);

        Dictionary<string, string?> byName = run.Table!.Rows.Items
            .ToDictionary(row => row["fullName"]!, row => row["region"]);

        Assert.Equal("South West", byName["Ada Adeyemi"]);
        Assert.Equal("Abuja", byName["Ben Adeyemi"]);
        Assert.Equal("Remote — Kenya", byName["Cara Adeyemi"]);

        // Honest bucket rather than a blank slice in a region chart.
        Assert.Equal("Unspecified", byName["Dele Adeyemi"]);
    }

    // ── the datasets added for the reports screen ───────────────────────────
    //
    // The catalogue tests pin the keys and the dataset probe proves each provider runs.
    // Neither catches a typo in a provider's switch, which returns null for that column
    // and draws an empty chart — so each dataset gets one row read back.

    [SkippableFact]
    public async Task TheAttendanceReportReadsTheDaysRegister()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        // The tenant's own day, because that is the day the report asks for. This
        // company is Nigerian, so for the hour before midnight UTC it is already
        // tomorrow in Lagos — and a record filed under the UTC day then falls outside
        // the report's window and the row is simply not there. Read from the pinned
        // instant through the same clock the service uses.
        DateOnly today = TenantClock.DayOf(
            _clock.GetUtcNow(), TenantClock.DefaultFor(CountryCode.Nigeria));

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.AttendanceRecords.Add(new AttendanceRecord
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = adaId,
                Date = today,

                // Status and hours are both derived from the clock rather than stored.
                ClockInAt = new DateTimeOffset(today, new TimeOnly(9, 0), TimeSpan.Zero),
                ClockOutAt = new DateTimeOffset(today, new TimeOnly(17, 30), TimeSpan.Zero),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(provider, "attendance");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("Engineering", row["department"]);
        Assert.Equal(today.ToString("yyyy-MM-dd"), row["date"]);

        // Wall clock, not an instant: a column headed "Clock In" wants 09:00.
        Assert.Equal("09:00", row["clockIn"]);
        Assert.Equal("17:30", row["clockOut"]);
        Assert.False(string.IsNullOrWhiteSpace(row["hours"]));
        Assert.False(string.IsNullOrWhiteSpace(row["status"]));
    }

    [SkippableFact]
    public async Task ThePerformanceReportReadsTheReviewRegister()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.PerformanceReviews.Add(new PerformanceReview
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = adaId,
                Period = "H1 2026",
                Status = ReviewStatus.Completed,
                DueDate = new DateOnly(2026, 6, 30),
                SelfRating = 4,
                ManagerRating = 3,
                CalibratedRating = 4,
                CompletedAt = new DateTimeOffset(2026, 6, 28, 10, 0, 0, TimeSpan.Zero),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(provider, "performance");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("H1 2026", row["cycle"]);
        Assert.Equal("4", row["self"]);
        Assert.Equal("3", row["manager"]);
        Assert.Equal("4", row["calibrated"]);
        Assert.Equal("2026-06-28", row["completedAt"]);
    }

    // Empty, not "0". A rating nobody has given, averaged as zero, would drag a
    // department's score down for being incomplete rather than poor.
    [SkippableFact]
    public async Task AnUngivenRatingIsEmptyRatherThanZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.PerformanceReviews.Add(new PerformanceReview
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = adaId,
                Period = "H1 2026",
                Status = ReviewStatus.InProgress,
                DueDate = new DateOnly(2026, 6, 30),
            });

            await seed.SaveChangesAsync();
        }

        IReadOnlyDictionary<string, string?> row =
            Assert.Single((await RunAsync(provider, "performance")).Table!.Rows.Items);

        Assert.Equal(string.Empty, row["self"]);
        Assert.Equal(string.Empty, row["manager"]);
        Assert.Equal(string.Empty, row["calibrated"]);
        Assert.Equal(string.Empty, row["completedAt"]);
    }

    [SkippableFact]
    public async Task TheLearningReportReadsTheEnrolmentRegister()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid courseId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Courses.Add(new Course
            {
                Id = courseId,
                TenantId = _tenantId,
                Title = "Fire safety",
                Category = CourseCategory.Compliance,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.CourseEnrollments.Add(new CourseEnrollment
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CourseId = courseId,
                EmployeeId = adaId,
                Status = EnrollmentStatus.InProgress,
                Progress = 40,
                EnrolledOn = new DateOnly(2026, 2, 1),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(provider, "learning");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("Fire safety", row["course"]);

        // The course's category, carried onto the enrolment so a completion-by-category
        // chart needs no second call.
        Assert.Equal("Compliance", row["category"]);
        Assert.Equal("40", row["progress"]);
        Assert.Equal("2026-02-01", row["enrolledAt"]);
    }

    // Three datasets read one ER register, and the two narrower ones use different
    // names for the same columns — the grievance report calls the case number "id", the
    // stage "status" and the priority "severity". Those aliases are the thing most
    // likely to be silently wrong: a bad one returns null and draws an empty chart, so
    // the grievance projection is read back in full.
    [SkippableFact]
    public async Task TheGrievanceReportReadsTheCaseRegisterUnderItsOwnColumnNames()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0007",
                ComplaintType = CaseComplaintType.Grievance,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 2, 10),
                Description = "Raised about shift allocation.",
                Stage = CaseStage.Investigation,
                Priority = CasePriority.High,
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(provider, "grievance");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("ER-0007", row["id"]);
        Assert.Equal("Grievance", row["category"]);
        Assert.Equal("High", row["severity"]);
        Assert.Equal("Investigation", row["status"]);
        Assert.Equal("2026-02-10", row["openedAt"]);
    }

    // The same row through the full dataset, under the names that report uses. If the
    // two disagreed, one of the three screens would be reading nulls.
    [SkippableFact]
    public async Task TheErCaseReportReadsTheSameRowUnderItsOwnNames()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0008",
                ComplaintType = CaseComplaintType.Grievance,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 2, 10),
                Description = "Raised about shift allocation.",
                Stage = CaseStage.Investigation,
                Priority = CasePriority.High,
            });

            await seed.SaveChangesAsync();
        }

        IReadOnlyDictionary<string, string?> row =
            Assert.Single((await RunAsync(provider, "er-cases")).Table!.Rows.Items);

        Assert.Equal("ER-0008", row["caseNumber"]);
        Assert.Equal("Grievance", row["type"]);
        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("Engineering", row["department"]);

        // No outcome recorded, so the case is open. Derived rather than stored.
        Assert.Equal("true", row["isOpen"]);
        Assert.Equal("false", row["hasAppeal"]);
    }

    // A grievance must not show up in the disciplinary report. The two narrower
    // datasets are the same register with CaseGroup fixed, and that split is the only
    // thing keeping them apart.
    [SkippableFact]
    public async Task AGrievanceDoesNotAppearInTheDisciplinaryReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0009",
                ComplaintType = CaseComplaintType.Grievance,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 2, 10),
                Description = "Raised about shift allocation.",
                Stage = CaseStage.Raised,
            });

            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0010",
                ComplaintType = CaseComplaintType.Misconduct,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 2, 11),
                Description = "Put to the employee.",
                Stage = CaseStage.Raised,
            });

            await seed.SaveChangesAsync();
        }

        // The disciplinary dataset carries no case number, so the type is what
        // identifies which of the two rows came through.
        Assert.Equal(
            "Misconduct",
            Assert.Single((await RunAsync(provider, "disciplinary")).Table!.Rows.Items)["type"]);

        // Both appear in the full register; one in each of the narrower two.
        Assert.Equal(2, (await RunAsync(provider, "er-cases")).Table!.Rows.TotalItems);
        Assert.Equal(1, (await RunAsync(provider, "disciplinary")).Table!.Rows.TotalItems);
        Assert.Equal(1, (await RunAsync(provider, "grievance")).Table!.Rows.TotalItems);

        Assert.Equal(
            "ER-0009",
            Assert.Single((await RunAsync(provider, "grievance")).Table!.Rows.Items)["id"]);
    }

    // The joiner window. A report of "new hires in the last 12 months" that quietly
    // included everybody would look right on a young company and wrong on an old one.
    [SkippableFact]
    public async Task TheOnboardingReportCoversOnlyTheLastTwelveMonths()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly today = Pinned;

        Guid ada = await HireAsync(
            provider, "Ada", _engineeringId, startDate: today.AddMonths(-3), grade: "G7");

        await HireAsync(provider, "Ben", _salesId, startDate: today.AddYears(-4),
            managerId: ada);

        ReportRunResult run = await RunAsync(provider, "onboarding");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("G7", row["grade"]);

        // Ben started four years ago, so he is not a joiner.
        Assert.Equal(1, run.Table!.Rows.TotalItems);
    }

    // Yes / No / empty rather than true / false. This column is read on screen as an
    // answer somebody gave, and an empty cell says "not asked" more clearly than
    // "false" — which would make every interview still to be held into a bad review.
    [SkippableFact]
    public async Task TheLeaversReportSeparatesNotAskedFromNo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);
        Guid caraId = await HireAsync(provider, "Cara", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Leaving(seed, adaId, wouldRecommend: true);
            Leaving(seed, benId, wouldRecommend: false);
            Leaving(seed, caraId, wouldRecommend: null);

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(
            provider, "offboarding", columns: ["employee", "recommend", "clearance"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());

        Dictionary<string, string?> byName = run.Table!.Rows.Items
            .ToDictionary(row => row["employee"]!, row => row["recommend"]);

        Assert.Equal("Yes", byName["Ada Adeyemi"]);
        Assert.Equal("No", byName["Ben Adeyemi"]);
        Assert.Equal(string.Empty, byName["Cara Adeyemi"]);

        // "0 of 0" rather than a bare count: the total is what makes the figure mean
        // anything, and a percentage hides how much is left to chase.
        Assert.Equal(
            "0 of 0",
            run.Table!.Rows.Items.First(row => row["employee"] == "Ada Adeyemi")["clearance"]);
    }

    private void Leaving(MoteeDbContext seed, Guid employeeId, bool? wouldRecommend) =>
        seed.OffboardingRecords.Add(new OffboardingRecord
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = OffboardingStatus.InProgress,
            ExitReason = ExitReason.Resignation,
            LastWorkingDate = new DateOnly(2026, 4, 30),
            ExitInterviewWouldRecommend = wouldRecommend,
            InitiatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    // ── filters that were declared and never applied ────────────────────────

    // Six columns across five datasets carried Filterable = true and no provider read
    // them. UnfilterableColumn let them through on the strength of that flag, the
    // provider ignored them, and the whole table came back — so filtering the roster by
    // gender answered a different question from the one asked and looked right doing it.
    //
    // That is the exact failure UnfilterableColumn exists to prevent, arriving by the
    // other door: the catalogue's promise and the provider's behaviour have to agree, and
    // only a test that watches a filter actually narrow can tell.
    //
    // Each of these sends a value that matches nothing. If the filter is ignored the rows
    // come back and the test fails; a refusal would fail too, and would at least have
    // been honest.

    [SkippableFact]
    public async Task AGenderFilterNarrowsTheRoster()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, gender: "Female");
        await HireAsync(provider, "Ben", _engineeringId, gender: "Male");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["gender"] = "Female" },
            ["fullName", "gender"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("Ada Adeyemi", Assert.Single(run.Table!.Rows.Items)["fullName"]);

        // TotalItems too, not only the page. A filter applied after paging would leave
        // one row on the page and a count of two above it.
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    [SkippableFact]
    public async Task AGenderNobodyRecordedReturnsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, gender: "Female");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["gender"] = "Nonbinary" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    // Case-insensitive, like every other filter here, because it carries what somebody
    // typed and gender is free text on the employee record.
    [SkippableFact]
    public async Task AGenderFilterIgnoresCase()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Two people, so a filter that is ignored comes back with both and the test
        // fails. One row would pass either way and pin nothing.
        await HireAsync(provider, "Ada", _engineeringId, gender: "Female");
        await HireAsync(provider, "Ben", _engineeringId, gender: "Male");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["gender"] = "female" });

        Assert.Equal(1, run.Table!.Rows.TotalItems);
    }

    [SkippableFact]
    public async Task AGradeFilterNarrowsTheRoster()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, grade: "L5");
        await HireAsync(provider, "Ben", _engineeringId, grade: "L3");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["grade"] = "L5" },
            ["fullName", "grade"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("Ada Adeyemi", Assert.Single(run.Table!.Rows.Items)["fullName"]);
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    // The joiner report declares grade too, and reads the same roster. Two datasets, one
    // omission each — fixing only the one somebody noticed would have left the other.
    [SkippableFact]
    public async Task AGradeFilterNarrowsTheJoinerReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId, grade: "L5", startDate: Pinned.AddMonths(-2));
        await HireAsync(
            provider, "Ben", _engineeringId, grade: "L3", startDate: Pinned.AddMonths(-2));

        ReportRunResult run = await RunAsync(
            provider,
            "onboarding",
            new Dictionary<string, string?> { ["grade"] = "L5" },
            ["employee", "grade"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("Ada Adeyemi", Assert.Single(run.Table!.Rows.Items)["employee"]);
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    // Job title, answering the question put to the frontend in #46: give the report its
    // own exact filter rather than widening the staff search, which every staff list
    // shares.
    //
    // It used to be handed to that search as a fallback for fullName, and the search
    // matches first name, last name, email and department — not job title. So filtering
    // the roster by a title returned every single person, which is the worst way to be
    // wrong: it looks like an answer.
    [SkippableFact]
    public async Task AJobTitleFilterNarrowsTheRoster()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, jobTitle: "Site Engineer");
        await HireAsync(provider, "Ben", _engineeringId, jobTitle: "Accountant");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["jobTitle"] = "Site Engineer" },
            ["fullName", "jobTitle"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("Ada Adeyemi", Assert.Single(run.Table!.Rows.Items)["fullName"]);
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    // Capitals ignored, as grade and gender are.
    [SkippableFact]
    public async Task AJobTitleFilterIgnoresCapitals()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, jobTitle: "Site Engineer");
        await HireAsync(provider, "Ben", _engineeringId, jobTitle: "Accountant");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["jobTitle"] = "site engineer" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(1, run.Table!.Rows.TotalItems);
    }

    // The whole title, not part of it. "Engineer" is not "Site Engineer": the screen
    // offers the titles it found, so the filter is a choice from a list.
    [SkippableFact]
    public async Task AJobTitleFilterMatchesTheWholeTitleRatherThanPartOfIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, jobTitle: "Site Engineer");
        await HireAsync(provider, "Ben", _engineeringId, jobTitle: "Accountant");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["jobTitle"] = "Engineer" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    // And the staff search is left exactly as it was: fullName still searches the fields
    // it always did, and widening it would have changed every staff list in the product.
    [SkippableFact]
    public async Task TheNameSearchStillWorksAndStillIgnoresJobTitle()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId, jobTitle: "Site Engineer");
        await HireAsync(provider, "Ben", _engineeringId, jobTitle: "Accountant");

        ReportRunResult byName = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["fullName"] = "Ada" });

        Assert.Equal(1, byName.Table!.Rows.TotalItems);

        ReportRunResult byTitleInTheNameBox = await RunAsync(
            provider,
            "employees",
            new Dictionary<string, string?> { ["fullName"] = "Site Engineer" });

        Assert.Equal(0, byTitleInTheNameBox.Table!.Rows.TotalItems);
    }

    // The joiner report declares job title too, over the same roster read.
    [SkippableFact]
    public async Task AJobTitleFilterNarrowsTheJoinerReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(
            provider, "Ada", _engineeringId,
            startDate: Pinned.AddMonths(-2), jobTitle: "Site Engineer");
        await HireAsync(
            provider, "Ben", _engineeringId,
            startDate: Pinned.AddMonths(-2), jobTitle: "Accountant");

        ReportRunResult run = await RunAsync(
            provider,
            "onboarding",
            new Dictionary<string, string?> { ["jobTitle"] = "Site Engineer" },
            ["employee", "jobTitle"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("Ada Adeyemi", Assert.Single(run.Table!.Rows.Items)["employee"]);
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    [SkippableFact]
    public async Task ACycleFilterNarrowsThePerformanceReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.PerformanceReviews.Add(new PerformanceReview
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = adaId,
                Period = "H1 2026",
                Status = ReviewStatus.Completed,
                DueDate = new DateOnly(2026, 6, 30),
            });

            seed.PerformanceReviews.Add(new PerformanceReview
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = adaId,
                Period = "H2 2025",
                Status = ReviewStatus.Completed,
                DueDate = new DateOnly(2025, 12, 31),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(
            provider,
            "performance",
            new Dictionary<string, string?> { ["cycle"] = "H1 2026" },
            ["employee", "cycle"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("H1 2026", Assert.Single(run.Table!.Rows.Items)["cycle"]);
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    [SkippableFact]
    public async Task ACycleNobodyRanReturnsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.PerformanceReviews.Add(new PerformanceReview
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = adaId,
                Period = "H1 2026",
                Status = ReviewStatus.Completed,
                DueDate = new DateOnly(2026, 6, 30),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(
            provider,
            "performance",
            new Dictionary<string, string?> { ["cycle"] = "H1 2030" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    // The case number, under both of the names the two reports give it: the ER register
    // calls it caseNumber and the grievance report calls it id. Same column, same
    // register, two keys — so both have to narrow or one of them lies.
    [SkippableTheory]
    [InlineData("er-cases", "caseNumber")]
    [InlineData("grievance", "id")]
    public async Task ACaseNumberFilterNarrowsTheCaseRegister(string dataset, string key)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0007",
                ComplaintType = CaseComplaintType.Grievance,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 2, 10),
                Description = "Raised about shift allocation.",
                Stage = CaseStage.Investigation,
                Priority = CasePriority.High,
            });

            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0008",
                ComplaintType = CaseComplaintType.Grievance,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 3, 1),
                Description = "Raised about rota notice.",
                Stage = CaseStage.Investigation,
                Priority = CasePriority.Low,
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(
            provider, dataset, new Dictionary<string, string?> { [key] = "ER-0007" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(1, run.Table!.Rows.TotalItems);
        Assert.Equal("ER-0007", Assert.Single(run.Table.Rows.Items)[key]);
    }

    [SkippableTheory]
    [InlineData("er-cases", "caseNumber")]
    [InlineData("grievance", "id")]
    public async Task ACaseNumberThatDoesNotExistReturnsNothing(string dataset, string key)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ErCases.Add(new ErCase
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                CaseNumber = "ER-0007",
                ComplaintType = CaseComplaintType.Grievance,
                SubjectEmployeeId = adaId,
                RaisedOn = new DateOnly(2026, 2, 10),
                Description = "Raised about shift allocation.",
                Stage = CaseStage.Investigation,
                Priority = CasePriority.High,
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(
            provider, dataset, new Dictionary<string, string?> { [key] = "ER-9999" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    // The exit-interview answer is three-state — Yes, No, and empty for an interview not
    // yet held — so it is parsed rather than matched against an enum. That left one
    // value meaning two things: null stood for both "nothing was asked" and "something
    // was asked that could not be read", so a filter of "Perhaps" came back as the whole
    // leaver register. It now gives no rows, like every other filter here.
    // Three leavers, one of each answer, so an ignored filter comes back with all three
    // and a refused one with none. With no leavers seeded this test would pass whatever
    // the provider did, which is the trap it is written to avoid.
    private async Task ThreeLeaversAsync(ServiceProvider provider)
    {
        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _engineeringId);
        Guid caraId = await HireAsync(provider, "Cara", _engineeringId);

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Leaving(seed, adaId, wouldRecommend: true);
        Leaving(seed, benId, wouldRecommend: false);
        Leaving(seed, caraId, wouldRecommend: null);

        await seed.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task AnUnreadableRecommendFilterReturnsNothingRatherThanEverything()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ThreeLeaversAsync(provider);

        // Three in the register, so "the whole thing came back" is distinguishable from
        // "the filter was honoured".
        Assert.Equal(3, (await RunAsync(provider, "offboarding")).Table!.Rows.TotalItems);

        ReportRunResult run = await RunAsync(
            provider,
            "offboarding",
            new Dictionary<string, string?> { ["recommend"] = "Perhaps" });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    // And the two it does understand still narrow, in either spelling and whatever the
    // case — the register writes "Yes" on screen and a client may well send "true". The
    // refusal above must not swallow these.
    [SkippableTheory]
    [InlineData("Yes", "Ada Adeyemi")]
    [InlineData("yes", "Ada Adeyemi")]
    [InlineData("true", "Ada Adeyemi")]
    [InlineData("No", "Ben Adeyemi")]
    [InlineData("false", "Ben Adeyemi")]
    public async Task ARecommendFilterTheProviderUnderstandsNarrows(
        string value,
        string expected)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ThreeLeaversAsync(provider);

        ReportRunResult run = await RunAsync(
            provider,
            "offboarding",
            new Dictionary<string, string?> { ["recommend"] = value },
            ["employee", "recommend"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());

        // One of the three, and the right one. Cara, who was never asked, is in neither
        // answer — "not asked" is not "no".
        Assert.Equal(1, run.Table!.Rows.TotalItems);
        Assert.Equal(expected, Assert.Single(run.Table.Rows.Items)["employee"]);
    }

    // ── pay ─────────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task PayComesFromTheActiveContract()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 4_200_000m, ContractStatus.Active, new DateOnly(2021, 1, 10));

        ReportRunResult run = await RunAsync(provider, "employees", columns: ["salary"]);

        Assert.Equal("4200000", Assert.Single(run.Table!.Rows.Items)["salary"]);
    }

    // Null rather than 0. Somebody whose pay is not recorded has not been recorded as
    // earning nothing, and an average that counts them as zero is wrong.
    [SkippableFact]
    public async Task SomebodyWithNoContractHasNoSalaryRatherThanZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportRunResult run = await RunAsync(provider, "employees", columns: ["salary"]);

        Assert.Null(Assert.Single(run.Table!.Rows.Items)["salary"]);
    }

    // A draft is a proposal. Reporting it as pay would put an unsigned offer into the
    // payroll column of a spreadsheet.
    [SkippableFact]
    public async Task ADraftContractIsNotPay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 9_000_000m, ContractStatus.Draft, new DateOnly(2026, 1, 1));

        ReportRunResult run = await RunAsync(provider, "employees", columns: ["salary"]);

        Assert.Null(Assert.Single(run.Table!.Rows.Items)["salary"]);
    }

    // The latest active one, because a renewal signed before the old contract ends is
    // the ordinary case and the new terms are the ones that answer "what do they earn".
    [SkippableFact]
    public async Task TheMostRecentActiveContractWins()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 3_000_000m, ContractStatus.Active, new DateOnly(2021, 1, 10));
        await ContractAsync(adaId, 5_500_000m, ContractStatus.Active, new DateOnly(2025, 4, 1));

        ReportRunResult run = await RunAsync(provider, "employees", columns: ["salary"]);

        Assert.Equal("5500000", Assert.Single(run.Table!.Rows.Items)["salary"]);
    }

    // The reason the per-column gate exists. The reports screen declares Annual Salary
    // on a report gated by organization.employees, so as specified anybody who can open
    // the staff list reads everyone's pay. The permission that governs it is
    // employee.pay, which exists for this and nothing else.
    //
    // The column goes and the rows stay: this manager still gets the roster.
    [SkippableFact]
    public async Task PayIsNotInTheTableForSomebodyWithoutThePayPermission()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 4_200_000m, ContractStatus.Active, new DateOnly(2021, 1, 10));

        await ActWithLevelAsync(provider, adaId, "ada", "organization.employees");

        ReportRunResult run = await RunAsync(provider, "employees");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        ReportTableDto table = run.Table!;

        Assert.DoesNotContain(
            "salary", table.Columns.Select(column => column.Key), StringComparer.Ordinal);

        // Not in the rows either, not merely absent from the column list.
        Assert.DoesNotContain(
            "salary", Assert.Single(table.Rows.Items).Keys, StringComparer.Ordinal);

        // And the report still works.
        Assert.Contains(
            "fullName", table.Columns.Select(column => column.Key), StringComparer.Ordinal);
    }

    // Named explicitly, to be sure the gate is not only a default.
    [SkippableFact]
    public async Task AskingForPayWithoutThePermissionDoesNotProduceIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 4_200_000m, ContractStatus.Active, new DateOnly(2021, 1, 10));

        await ActWithLevelAsync(provider, adaId, "ada", "organization.employees");

        ReportRunResult run = await RunAsync(
            provider, "employees", columns: ["fullName", "salary"]);

        Assert.Equal(["fullName"], run.Table!.Columns.Select(column => column.Key).ToArray());
    }

    // And a filter on it is refused rather than honoured, because filtering a hidden
    // column leaks it by halves: narrow above 5,000,000, count the rows, repeat.
    [SkippableFact]
    public async Task FilteringOnPayWithoutThePermissionIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ActWithLevelAsync(provider, adaId, "ada", "organization.employees");

        ReportRunResult run = await RunAsync(
            provider,
            "employees",
            filters: new Dictionary<string, string?> { ["salary"] = "4200000" });

        Assert.Equal(ReportOutcome.NotFilterable, run.Outcome);
        Assert.Equal("salary", run.Column);
    }

    [SkippableFact]
    public async Task PayIsInTheTableForSomebodyHoldingThePayPermission()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 4_200_000m, ContractStatus.Active, new DateOnly(2021, 1, 10));

        await ActWithLevelAsync(
            provider, adaId, "ada", "organization.employees", "employee.pay");

        ReportRunResult run = await RunAsync(provider, "employees", columns: ["salary"]);

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal("4200000", Assert.Single(run.Table!.Rows.Items)["salary"]);
    }

    // The gate this replaced, pinned end to end. Salary is recorded on the contract, so
    // the column used to ride on operations.contracts — the permission for managing
    // employment paperwork, which every HR Manager holds organisation-wide by default.
    //
    // Managing somebody's contract is not the same standing as reading the whole
    // company's pay, and while the two were the same key the pay-gap report was open to
    // anybody who could file a contract. Contract access is not enough any more.
    [SkippableFact]
    public async Task ContractAccessAloneDoesNotPutPayInTheTable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ContractAsync(adaId, 4_200_000m, ContractStatus.Active, new DateOnly(2021, 1, 10));

        await ActWithLevelAsync(
            provider, adaId, "ada", "organization.employees", "operations.contracts");

        ReportRunResult run = await RunAsync(provider, "employees");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        Assert.DoesNotContain(
            "salary",
            run.Table!.Columns.Select(column => column.Key),
            StringComparer.Ordinal);
    }

    private async Task ContractAsync(
        Guid employeeId,
        decimal salary,
        ContractStatus status,
        DateOnly startDate)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Contracts.Add(new Contract
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Title = "Employment contract",
            ContractType = ContractType.Employment,
            Status = status,
            StartDate = startDate,
            Salary = salary,
            Currency = "NGN",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    // A user holding one custom level at All scope over the named modules, so the gate
    // can be tested without the owner's blanket access.
    private async Task ActWithLevelAsync(
        ServiceProvider provider,
        Guid employeeId,
        string handle,
        params string[] modules)
    {
        Guid userId = Guid.NewGuid();
        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = handle,
                LastName = "Adeyemi",
                Email = $"{handle}-level@acme.com",
                NormalizedEmail = $"{handle.ToUpperInvariant()}-LEVEL@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = $"{handle} level",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = DataScope.Everything,
                Permissions =
                [
                    .. modules.Select(module => new ModulePermission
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

    // ── document acknowledgement ────────────────────────────────────────────
    //
    // The last dataset in the catalogue with no provider. Its own section because it
    // is the one report whose rows are not a register: there is no table of
    // "assignments" to page, so the rows are the cross product of a policy and the
    // people it is assigned to, and the acknowledgements are joined onto that.
    //
    // Which is the whole reason it exists. The screen's description is "who has read
    // and acknowledged assigned company policies — and who hasn't", and the second
    // half cannot be answered from the acknowledgement table: it holds only the
    // people who did.

    private async Task<Guid> PolicyAsync(
        AssignmentScope assignment,
        string name = "Code of Conduct",
        IReadOnlyList<Guid>? departmentIds = null,
        bool requiresAcknowledgement = true)
    {
        Guid documentId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid folderId = Guid.NewGuid();

        seed.DocumentFolders.Add(new DocumentFolder
        {
            Id = folderId,
            TenantId = _tenantId,
            Name = "Policies",
            CreatedAt = _clock.GetUtcNow(),
        });

        seed.HrDocuments.Add(new HrDocument
        {
            Id = documentId,
            TenantId = _tenantId,
            FolderId = folderId,
            Name = name,
            Category = DocumentCategory.Policy,
            Assignment = assignment,
            AssignedDepartmentIds = [.. departmentIds ?? []],
            RequiresAcknowledgement = requiresAcknowledgement,
            CreatedAt = _clock.GetUtcNow().AddDays(-30),
            UpdatedAt = _clock.GetUtcNow().AddDays(-30),
        });

        seed.DocumentVersions.Add(new DocumentVersion
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DocumentId = documentId,
            Version = 1,
            StoredFileId = Guid.NewGuid(),
            SizeBytes = 1024,
            UploadedAt = _clock.GetUtcNow().AddDays(-30),
        });

        await seed.SaveChangesAsync();

        return documentId;
    }

    private async Task AcknowledgeAsync(Guid documentId, Guid employeeId, int version = 1)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid versionId = await seed.DocumentVersions
            .Where(row => row.DocumentId == documentId && row.Version == version)
            .Select(row => row.Id)
            .FirstAsync();

        seed.DocumentAcknowledgements.Add(new DocumentAcknowledgement
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DocumentId = documentId,
            VersionId = versionId,
            EmployeeId = employeeId,
            AcknowledgedAt = _clock.GetUtcNow().AddDays(-27),
        });

        await seed.SaveChangesAsync();
    }

    // The row that cannot come from the acknowledgement table.
    [SkippableFact]
    public async Task AGlobalPolicyProducesARowForEverybodyIncludingWhoHasNotAgreed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Bem", _salesId);

        Guid policyId = await PolicyAsync(AssignmentScope.Global);

        await AcknowledgeAsync(policyId, ada);

        ReportRunResult run = await RunAsync(provider, "document-acknowledgement");

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(2, run.Table!.Rows.TotalItems);

        IReadOnlyDictionary<string, string?> agreed = run.Table.Rows.Items
            .Single(row => row["employee"] == "Ada Adeyemi");

        Assert.Equal("Acknowledged", agreed["status"]);
        Assert.Equal("2026-06-03", agreed["acknowledgedOn"]);
        Assert.Equal("Code of Conduct", agreed["document"]);
        Assert.Equal("Engineering", agreed["department"]);

        IReadOnlyDictionary<string, string?> outstanding = run.Table.Rows.Items
            .Single(row => row["employee"] == "Bem Adeyemi");

        Assert.Equal("Outstanding", outstanding["status"]);
        Assert.True(string.IsNullOrEmpty(outstanding["acknowledgedOn"]));

        // The policy's own date, there being no per-person assignment for a global one.
        Assert.Equal("2026-05-31", outstanding["assignedOn"]);
    }

    [SkippableFact]
    public async Task ADepartmentPolicyOnlyReachesThatDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Bem", _salesId);

        await PolicyAsync(
            AssignmentScope.Department,
            name: "Engineering Handbook",
            departmentIds: [_engineeringId]);

        ReportRunResult run = await RunAsync(provider, "document-acknowledgement");

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
    }

    // A share has a date of its own, unlike a global or departmental policy.
    [SkippableFact]
    public async Task ASpecificPolicyReachesWhoeverItWasSharedWith()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Bem", _salesId);

        Guid policyId = await PolicyAsync(AssignmentScope.Specific, name: "Contract Addendum");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.DocumentShares.Add(new DocumentShare
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                DocumentId = policyId,
                EmployeeId = ada,
                SharedAt = _clock.GetUtcNow().AddDays(-5),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult run = await RunAsync(provider, "document-acknowledgement");

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("2026-06-25", row["assignedOn"]);
    }

    // An acknowledgement is against a version, not the document — one that survived a
    // reupload would let a company claim their staff agreed to a policy none of them
    // has seen. So agreeing to version 1 and then having version 2 published reads as
    // outstanding, which is right: they have not seen what is in force.
    [SkippableFact]
    public async Task AgreeingToAnOlderVersionIsStillOutstanding()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _engineeringId);

        Guid policyId = await PolicyAsync(AssignmentScope.Global);

        await AcknowledgeAsync(policyId, ada);

        // Asserted before the reupload, so this cannot pass by the row having been
        // outstanding all along.
        ReportRunResult before = await RunAsync(provider, "document-acknowledgement");

        Assert.Equal("Acknowledged", Assert.Single(before.Table!.Rows.Items)["status"]);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.DocumentVersions.Add(new DocumentVersion
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                DocumentId = policyId,
                Version = 2,
                StoredFileId = Guid.NewGuid(),
                SizeBytes = 2048,
                UploadedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        ReportRunResult after = await RunAsync(provider, "document-acknowledgement");

        Assert.Equal("Outstanding", Assert.Single(after.Table!.Rows.Items)["status"]);
    }

    [SkippableFact]
    public async Task ADocumentThatNeedsNoAcknowledgementIsNotInTheReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        await PolicyAsync(AssignmentScope.Global, requiresAcknowledgement: false);

        ReportRunResult run = await RunAsync(provider, "document-acknowledgement");

        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    [SkippableFact]
    public async Task TheStatusFilterSeparatesTheChasedFromTheDone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Bem", _salesId);

        Guid policyId = await PolicyAsync(AssignmentScope.Global);

        await AcknowledgeAsync(policyId, ada);

        ReportRunResult outstanding = await RunAsync(
            provider,
            "document-acknowledgement",
            new Dictionary<string, string?> { ["status"] = "Outstanding" });

        Assert.Equal("Bem Adeyemi", Assert.Single(outstanding.Table!.Rows.Items)["employee"]);

        ReportRunResult done = await RunAsync(
            provider,
            "document-acknowledgement",
            new Dictionary<string, string?> { ["status"] = "Acknowledged" });

        Assert.Equal("Ada Adeyemi", Assert.Single(done.Table!.Rows.Items)["employee"]);
    }

    // The same narrowing as every other dataset: a report is the same data in a
    // different shape, so a department-scoped HR user chasing a company-wide policy
    // gets their own departments and not the company.
    [SkippableFact]
    public async Task ADepartmentScopedViewerSeesOnlyTheirOwnPeople()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Bem", _salesId);

        await PolicyAsync(AssignmentScope.Global);

        // Asserted as the owner first, so the narrowed count below is a narrowing
        // rather than an empty report.
        Assert.Equal(2, (await RunAsync(provider, "document-acknowledgement"))
            .Table!.Rows.TotalItems);

        await ActScopedToAsync(provider, _engineeringId);

        ReportRunResult run = await RunAsync(provider, "document-acknowledgement");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        Assert.Equal("Ada Adeyemi", Assert.Single(run.Table!.Rows.Items)["employee"]);
    }

    // Signs in as somebody holding the documents module scoped to one department.
    //
    // Distinct from ActWithLevelAsync above, which grants Everything: a narrowing test
    // needs a scope that actually narrows, and granting All and then asserting a
    // narrowed result would pass for the wrong reason.
    private async Task ActScopedToAsync(
        ServiceProvider provider,
        Guid departmentId,
        string module = "operations.documents")
    {
        Guid userId = Guid.NewGuid();
        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = "Scoped",
                LastName = "Hr",
                Email = "scoped-hr@acme.com",
                NormalizedEmail = "SCOPED-HR@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = "Department HR",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = DataScope.Departments(departmentId),
                Permissions =
                [
                    new ModulePermission
                    {
                        Module = module,
                        Access = true,
                        Actions = [PermissionAction.View],
                    },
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

    // ── expenses ────────────────────────────────────────────────────────────

    // B35. HR and Finance wanted to report on claims as they do on leave or assets, and
    // GET /reports/datasets offered thirteen datasets with expenses not among them.
    [SkippableFact]
    public async Task TheExpensesReportCarriesTheClaimAsTheScreenReadsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ClaimedAsync(
            adaId,
            title: "Taxi to the airport",
            category: ExpenseCategory.Travel,
            amount: 48.5m,
            merchant: "Uber",
            incurredOn: new DateOnly(2026, 6, 2),
            status: ExpenseStatus.Reimbursed,
            reference: "EXP-2026-00124",
            submittedAt: new DateTimeOffset(2026, 6, 3, 9, 0, 0, TimeSpan.Zero),
            reimbursedAt: new DateTimeOffset(2026, 6, 10, 9, 0, 0, TimeSpan.Zero));

        ReportRunResult run = await RunAsync(provider, "expenses");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
        Assert.Equal("Engineering", row["department"]);
        Assert.Equal("EXP-2026-00124", row["reference"]);
        Assert.Equal("Taxi to the airport", row["title"]);
        Assert.Equal("Travel", row["category"]);
        Assert.Equal("Uber", row["merchant"]);
        Assert.Equal("48.5", row["amount"]);
        Assert.Equal("GBP", row["currency"]);
        Assert.Equal("2026-06-02", row["incurredOn"]);
        Assert.Equal("Reimbursed", row["status"]);
        Assert.Equal("2026-06-03", row["submittedOn"]);
        Assert.Equal("2026-06-10", row["reimbursedOn"]);
    }

    // A draft has no reference, because the reference is issued at submission — the
    // first moment anybody else has something to quote.
    [SkippableFact]
    public async Task ADraftCarriesNoReferenceAndNoDates()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ClaimedAsync(adaId, status: ExpenseStatus.Draft);

        IReadOnlyDictionary<string, string?> row = Assert.Single(
            (await RunAsync(provider, "expenses")).Table!.Rows.Items);

        Assert.True(string.IsNullOrEmpty(row["reference"]));
        Assert.True(string.IsNullOrEmpty(row["submittedOn"]));
        Assert.True(string.IsNullOrEmpty(row["reimbursedOn"]));
    }

    [SkippableTheory]
    [InlineData("department", "Sales")]
    [InlineData("category", "Meals")]
    [InlineData("status", "Approved")]
    [InlineData("currency", "NGN")]
    [InlineData("employee", "Ben")]
    [InlineData("incurredOn", "2026-07-04")]

    // Either end of the range on its own is a question: "everything since July" and
    // "everything up to July" both pick Ben out and leave Ada's June claim behind.
    [InlineData("incurredFrom", "2026-07-01")]
    public async Task EveryFilterTheDatasetOffersNarrowsTheClaims(string key, string value)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        await ClaimedAsync(
            adaId,
            category: ExpenseCategory.Travel,
            status: ExpenseStatus.Submitted,
            currency: "GBP",
            incurredOn: new DateOnly(2026, 6, 2));

        await ClaimedAsync(
            benId,
            category: ExpenseCategory.Meals,
            status: ExpenseStatus.Approved,
            currency: "NGN",
            incurredOn: new DateOnly(2026, 7, 4));

        ReportRunResult run = await RunAsync(
            provider,
            "expenses",
            filters: new Dictionary<string, string?>(StringComparer.Ordinal) { [key] = value });

        Assert.True(run.Succeeded, run.Outcome.ToString());

        // Ben's, every time: each value above picks him out and leaves Ada's behind.
        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ben Adeyemi", row["employee"]);
        Assert.Equal(1, run.Table.Rows.TotalItems);
    }

    // The two ends together, which is the question the frontend asked for: a quarter.
    [SkippableFact]
    public async Task ADateRangeCoversBothEnds()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ClaimedAsync(adaId, incurredOn: new DateOnly(2026, 3, 31));
        await ClaimedAsync(adaId, incurredOn: new DateOnly(2026, 4, 1));
        await ClaimedAsync(adaId, incurredOn: new DateOnly(2026, 6, 30));
        await ClaimedAsync(adaId, incurredOn: new DateOnly(2026, 7, 1));

        ReportRunResult run = await RunAsync(
            provider,
            "expenses",
            filters: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["incurredFrom"] = "2026-04-01",
                ["incurredTo"] = "2026-06-30",
            });

        Assert.True(run.Succeeded, run.Outcome.ToString());

        // Both ends included — a quarter that excluded its own last day would be a
        // quarter nobody means.
        Assert.Equal(2, run.Table!.Rows.TotalItems);

        Assert.All(
            run.Table.Rows.Items,
            row => Assert.Contains(row["incurredOn"], new[] { "2026-04-01", "2026-06-30" }));
    }

    // Neither end is a column. A grid drawn from the dataset's columns must not gain two
    // empty ones headed "Incurred From" and "Incurred To".
    [SkippableFact]
    public async Task TheEndsOfTheRangeAreFiltersAndNotCells()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ClaimedAsync(adaId, incurredOn: new DateOnly(2026, 4, 1));

        ReportRunResult run = await RunAsync(provider, "expenses");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.DoesNotContain("incurredFrom", row.Keys);
        Assert.DoesNotContain("incurredTo", row.Keys);
        Assert.Equal("2026-04-01", row["incurredOn"]);
    }

    // A range with its ends the wrong way round empties the report rather than quietly
    // swapping them: "April to March" is a typo, and answering it as March to April
    // answers a question nobody asked.
    [SkippableFact]
    public async Task ABackwardsRangeEmptiesTheReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ClaimedAsync(adaId, incurredOn: new DateOnly(2026, 4, 1));

        ReportRunResult run = await RunAsync(
            provider,
            "expenses",
            filters: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["incurredFrom"] = "2026-06-30",
                ["incurredTo"] = "2026-04-01",
            });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.Equal(0, run.Table!.Rows.TotalItems);
    }

    // Case is not part of the question: a currency typed in lower case is the same
    // currency, and the claims service upper-cases both sides.
    [SkippableFact]
    public async Task ACurrencyFilterIgnoresCapitals()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ClaimedAsync(
            await HireAsync(provider, "Ada", _engineeringId), currency: "NGN");

        Assert.Single((await RunAsync(
                provider,
                "expenses",
                filters: new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["currency"] = "ngn",
                }))
            .Table!.Rows.Items);
    }

    // A value nothing could match is an empty report, not the whole register. The filter
    // the dataset declares has to be applied or refused, never ignored.
    [SkippableFact]
    public async Task AFilterNothingMatchesEmptiesTheReportRatherThanWideningIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ClaimedAsync(await HireAsync(provider, "Ada", _engineeringId));

        Assert.Empty((await RunAsync(
                provider,
                "expenses",
                filters: new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["department"] = "Fulfilment",
                }))
            .Table!.Rows.Items);
    }

    // The report is the same data in a different shape, so it carries the same narrowing
    // as GET /expenses/claims: somebody scoped to one department sees that department's
    // claims and nobody else's. The scope comes from the dataset's own module, which is
    // the rule the whole catalogue turns on.
    [SkippableFact]
    public async Task AScopedReportCoversThatDepartmentAndNoOther()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ClaimedAsync(await HireAsync(provider, "Ada", _engineeringId));
        await ClaimedAsync(await HireAsync(provider, "Ben", _salesId));

        await ActScopedToAsync(provider, _engineeringId, "time-payroll.expenses");

        ReportRunResult run = await RunAsync(provider, "expenses");

        Assert.True(run.Succeeded, run.Outcome.ToString());

        IReadOnlyDictionary<string, string?> row = Assert.Single(run.Table!.Rows.Items);

        Assert.Equal("Ada Adeyemi", row["employee"]);
    }

    // Money somebody spent and wants back, filed straight onto the table: going through
    // the claims service would file every one of them against the signed-in account,
    // and these need to belong to different people in different departments.
    private async Task ClaimedAsync(
        Guid employeeId,
        string title = "Taxi",
        ExpenseCategory category = ExpenseCategory.Travel,
        decimal amount = 20m,
        string currency = "GBP",
        string merchant = "Uber",
        DateOnly? incurredOn = null,
        ExpenseStatus status = ExpenseStatus.Submitted,

        // One per claim by default: a reference is quoted in emails and chased by it, so
        // two claims sharing one is refused by a unique index, as it should be.
        string? reference = null,
        DateTimeOffset? submittedAt = null,
        DateTimeOffset? reimbursedAt = null)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid id = Guid.NewGuid();

        seed.ExpenseClaims.Add(new ExpenseClaim
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Reference = status == ExpenseStatus.Draft
                ? null
                : reference ?? $"EXP-2026-{id.ToString("N")[..8]}",
            Title = title,
            Category = category,
            Amount = amount,
            Currency = currency,
            Merchant = merchant,
            IncurredOn = incurredOn ?? new DateOnly(2026, 6, 2),
            Status = status,
            SubmittedAt = status == ExpenseStatus.Draft ? null : submittedAt,
            ReimbursedAt = reimbursedAt,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }
}
